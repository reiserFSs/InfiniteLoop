#!/usr/bin/env python3
from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import secrets
import shlex
import shutil
import signal
import subprocess
import sys
import tempfile
import time
from pathlib import Path


# Full match only: the package id is interpolated into shell commands (including rm -rf), so it must stay a
# closed pattern. Keep it identical to launcher ClientPackages.java and relay.py.
PACKAGE = re.compile(
    r"com\.(?:kurogame|herogame)\.(?:gplay\.)?(?:punishing\.grayraven\.(?:en|jp|tw|kr)|haru\.(?:kuro|hero))"
)
STAGING = "/sdcard/Download/InfiniteLoop/mod-staging/Lua/Matrix"
BUNDLE_STAGING = "/sdcard/Download/InfiniteLoop/mod-staging/bundles"
CLASSIC_PACKAGE = "com.herogame.gplay.punishing.grayraven.jp"
CLASSIC_MATRIX = "7e5a9a41ff89fb348c6af6b6fb2b98e98fee3159"
SOURCE_STAGING = "/sdcard/Download/InfiniteLoop/mod-staging/source"
DETECTOR_SHARED = "/sdcard/Download/InfiniteLoop/moddetect-aarch64"
DETECTOR_EXECUTABLE = "/data/local/tmp/infinite-loop-moddetect"
PGR_RUNNING = "PGR_RUNNING"
# The game's physical bundle names, as moddetect's safe_name accepts them: `<16 hex>.uab` (4.9) or `<sha1>.uab` (4.8).
# Only such a name is ever put into a device script.
BUNDLE_NAME = re.compile(r"(?:[0-9a-f]{16}|[0-9a-f]{40})\.uab")

# User-facing failures of the MOD scripts (the launcher maps them by substring: keep them stable).
NO_SPACE = "No space left for MODs: free up at least {} MB of storage and try again."
MISSING_BUILD = "The prepared MOD file is missing or empty; apply MODs again."
STALE_BUILD = "The prepared MOD files are for another game version; apply MODs again."
MISSING_GAME_FILE = "The game Lua file is missing; open the game and finish its data download, then try again."
MISSING_DETECTOR = "The MOD checker is missing; apply MODs again."
COPY_FAILED = "Copying the MOD file failed; check free storage and try again."
UNREADABLE = "The game could not be given read access to the MOD file"
RESTORE_FAILED = ("Could not restore the original game file: its saved copy is missing, damaged or from another game version. "
                  "Repair the game files, then try again.")
SPACE_MARGIN_KIB = 64 * 1024

# Shell helpers for the device scripts. Android's sh (mksh) has 32-bit arithmetic, so sizes are counted in KiB.
# mod_space fails with NO_SPACE when a folder's file system has less than $1 KiB free; it never blocks when stat cannot tell.
SHELL_HELPERS = (
    "mod_space() { want=$1; free=$(stat -f -c '%a %S' \"$2\" 2>/dev/null) || return 0; set -- $free; "
    "[ \"$#\" -eq 2 ] || return 0; case \"$1$2\" in ''|*[!0-9]*) return 0;; esac; "
    # 10 or more digits of free blocks is far more than any MOD needs, and would not fit the arithmetic.
    "case \"$1\" in ??????????*) return 0;; esac; case \"$2\" in ??????*) return 0;; esac; [ \"$2\" -gt 0 ] || return 0; "
    "if [ \"$2\" -ge 1024 ]; then unit=$(( $2 / 1024 )); [ \"$1\" -ge $(( (want + unit - 1) / unit )) ] && return 0; have=$(( $1 * unit )); "
    "else per=$(( 1024 / $2 )); [ \"$1\" -ge $(( want * per )) ] && return 0; have=$(( $1 / per )); fi; "
    "echo \"" + NO_SPACE.format("$(( (want - have) / 1024 + 1 ))") + "\" >&2; exit 28; }; "
    "mod_kib() { size=$(stat -c %s \"$1\") || return 1; echo $(( size / 1024 + 1 )); }; "
    "mod_index() { if [ -f \"$1/index\" ]; then file=\"$1/index\"; else file=\"$1/InPkgIndex\"; fi; "
    "sum=$(sha1sum \"$file\") || return 1; echo \"${sum%% *}\"; }; "
)


# Lines a device script prints with this prefix are diagnostics for the exported logs, never part of a command's result:
# RishClient.run takes them out of the output and writes them as trace lines.
DIAG = "CRADLE_DIAG "


def trace(topic: str, message: str) -> None:
    """One diagnostic line on stderr, in setup.sh's trace format (its output filter keeps it out of what the launcher reads).

    Written only while setup.sh runs a logged command (CRADLE_MODCTL_TRACE=1); never fails the caller."""
    if os.environ.get("CRADLE_MODCTL_TRACE") != "1":
        return
    now = time.time()
    local = time.localtime(now)
    stamp = time.strftime("%Y-%m-%dT%H:%M:%S", local) + f".{int(now * 1000) % 1000:03d}" + time.strftime("%z", local)
    text = " | ".join(line for line in str(message).splitlines() if line.strip())[:2000]
    try:
        print(f"{stamp} [modctl/{topic}] {text}", file=sys.stderr, flush=True)
    except (OSError, ValueError):
        pass


def take_diagnostics(text: str) -> str:
    """Traces the CRADLE_DIAG lines of a device script's output and returns the rest."""
    kept = []
    for line in text.splitlines(keepends=True):
        if line.startswith(DIAG):
            trace("device", line[len(DIAG):].strip())
        else:
            kept.append(line)
    return "".join(kept)


def device_sha1(output: str) -> str | None:
    """The SHA-1 a `sha1sum` printed: the first line that starts with one, so a notice printed before it cannot be taken for it."""
    for line in output.splitlines():
        match = re.match(r"([0-9a-f]{40})(?:\s|$)", line.strip())
        if match:
            return match.group(1)
    return None


def shell_diag(step: str, *paths: str) -> str:
    """A device-script fragment that prints one diagnostic line: the shell's uid, SELinux context and Android SDK, and the owner,
    mode and size of each path (a FUSE mount or a root-run Shizuku can leave files the game cannot read). Never fails the script."""
    stats = " ".join(f"{path}=$(stat -c '%u:%g/%a/%s' {shlex.quote(path)} 2>/dev/null || echo absent)" for path in paths)
    return (f"echo \"{DIAG}{step}: shell uid $(id -u 2>/dev/null) context $(id -Z 2>/dev/null) "
            f"sdk $(getprop ro.build.version.sdk 2>/dev/null) {stats}\" || true; ")


def shell_fail(message: str) -> str:
    return "{ echo " + shlex.quote(message) + " >&2; exit 1; }"


def index_stamp(bundle_name: str) -> str:
    """SHA-1 of the game index the staged original came from: an install refuses a build made for another index."""
    return f"{SOURCE_STAGING}/{bundle_name}.index-sha1"


def target_root(package_name: str) -> str:
    if not PACKAGE.fullmatch(package_name):
        raise ValueError(f"unsupported package: {package_name}")
    return f"/sdcard/Android/data/{package_name}/files/Lua/Matrix"


def probe_script(package_name: str) -> str:
    root = target_root(package_name)
    marker = f"{root}/.ascnet-shizuku-probe"
    return (
        "set -eu; "
        f"mkdir -p '{root}'; "
        f"printf '%s\\n' ascnet-shizuku > '{marker}'; "
        f"cat '{marker}'; "
        f"rm -f '{marker}'"
    )


def install_script(package_name: str) -> str:
    root = target_root(package_name)
    backup = root + ".ascnet-backup"
    # The game ships without this folder. The marker remembers that, so a second install never takes the MOD for the original.
    absent = root + ".ascnet-absent"
    incoming = root + ".ascnet-tmp"
    return (
        "set -eu; "
        f"test -d '{STAGING}'; "
        f"if [ ! -d '{backup}' ] && [ ! -e '{absent}' ]; then "
        f"if [ -d '{root}' ]; then mv '{root}' '{backup}'; else : > '{absent}'; fi; fi; "
        f"rm -rf '{incoming}'; mkdir -p '{incoming}'; "
        f"cp -R '{STAGING}/.' '{incoming}/'; "
        f"rm -rf '{root}'; mv '{incoming}' '{root}'"
    )


def remove_script(package_name: str) -> str:
    root = target_root(package_name)
    backup = root + ".ascnet-backup"
    return (
        "set -eu; "
        f"rm -rf '{root}.ascnet-tmp'; "
        f"rm -rf '{root}'; "
        f"if [ -d '{backup}' ]; then mv '{backup}' '{root}'; fi; "
        f"rm -f '{root}.ascnet-absent'"
    )


def bundle_target(package_name: str, bundle_name: str) -> str:
    if not PACKAGE.fullmatch(package_name):
        raise ValueError(f"unsupported package: {package_name}")
    if not BUNDLE_NAME.fullmatch(bundle_name):
        raise ValueError(f"invalid bundle name: {bundle_name}")
    return f"/sdcard/Android/data/{package_name}/files/document/matrix/{bundle_name}"


def stopped_script(package_name: str) -> str:
    if not PACKAGE.fullmatch(package_name):
        raise ValueError(f"unsupported package: {package_name}")
    return (
        f"if pidof '{package_name}' >/dev/null 2>&1; then "
        "echo 'Close PGR before changing MODs.' >&2; exit 20; fi; "
    )


def stop_package_script(package_name: str) -> str:
    if not PACKAGE.fullmatch(package_name):
        raise ValueError(f"unsupported package: {package_name}")
    return (
        f"if pidof '{package_name}' >/dev/null 2>&1; then "
        f"am force-stop '{package_name}'; "
        # A slow phone can take a few seconds to end the game: wait up to 5 s and ask once more halfway.
        'i=0; while [ "$i" -lt 50 ]; do '
        f"if ! pidof '{package_name}' >/dev/null 2>&1; then exit 0; fi; "
        f'if [ "$i" -eq 20 ]; then am force-stop \'{package_name}\'; fi; '
        "sleep 0.1; i=$((i + 1)); "
        "done; "
        "echo 'Close PGR before changing MODs.' >&2; exit 20; fi"
    )


# Every game build the launcher may select (PACKAGE): another copy of the game installed beside the selected one.
GAME_BUILDS = tuple(f"com.{vendor}.{store}{app}" for vendor in ("kurogame", "herogame") for store in ("", "gplay.")
                    for app in ("punishing.grayraven.en", "punishing.grayraven.jp", "punishing.grayraven.tw",
                                "punishing.grayraven.kr", "haru.kuro", "haru.hero"))
# Why no index was found, each with the step that helps (the launcher maps them by substring: keep them stable).
NO_INDEX = "game resource index is missing; finish the game download"
NO_INDEX_ACCESS = "the game folder cannot be read by Shizuku (permission denied)"
NO_INDEX_OTHER_COPY = "game resource index is missing; another copy of the game for this region has its game data"
NO_INDEX_OTHER_USER = "game resource index is missing; the game is also installed in another user or app clone"
NO_INDEX_OTHER_REGION = "game resource index is missing; the game of another region has its game data"


def game_region(package_name: str) -> str:
    return "cn" if ".haru." in package_name else package_name.rsplit(".", 1)[1]


def missing_index_script(package_name: str, root: str) -> str:
    """The device-script branch for a game folder with no index: says whether Shizuku's shell is refused the folder,
    whether another copy of the game holds the game data (another build of this region, the same game in a work profile,
    second space or app clone, whose data this shell does not see, or the game of another region), or else that the
    download is not finished. Always exits."""
    data = f"/sdcard/Android/data/{package_name}"
    region = game_region(package_name)
    same = " ".join(name for name in GAME_BUILDS if name != package_name and game_region(name) == region)
    other = " ".join(name for name in GAME_BUILDS if game_region(name) != region)
    has_index = ("[ -s \"/sdcard/Android/data/$build/files/document/matrix/index\" ] "
                 "|| [ -s \"/sdcard/Android/data/$build/files/document/matrix/InPkgIndex\" ]")
    return (
        # ls names a refused path "Permission denied" (a missing one "No such file"), where test -s only says false.
        f"refused=$(ls -d '{root}/index' '{root}/InPkgIndex' '{root}' '{data}' 2>&1 >/dev/null | grep -i 'permission denied' | head -n 1); "
        f"if [ -n \"$refused\" ]; then echo \"{DIAG}discover: $refused\"; echo 'DETECTOR_ERROR: {NO_INDEX_ACCESS}'; exit 0; fi; "
        f"copies=''; for build in {same}; do if {has_index}; then copies=\"$copies $build\"; fi; done; "
        f"regions=''; for build in {other}; do if {has_index}; then regions=\"$regions $build\"; fi; done; "
        "users=''; if command -v timeout >/dev/null 2>&1; then wait_for='timeout 20'; else wait_for=''; fi; "
        "for user in $($wait_for pm list users 2>/dev/null | sed -n 's/.*UserInfo{\\([0-9][0-9]*\\):.*/\\1/p'); do "
        "[ \"$user\" != 0 ] || continue; "
        f"case \"$($wait_for pm path --user \"$user\" '{package_name}' 2>/dev/null)\" in *package:*) users=\"$users $user\" ;; esac; done; "
        f"echo \"{DIAG}discover: no game index; game data in other builds of this region:${{copies:- none}}, "
        "of other regions:${regions:- none}; installed for other users:${users:- none}\"; "
        f"if [ -n \"$copies\" ]; then echo \"DETECTOR_ERROR: {NO_INDEX_OTHER_COPY}:$copies\"; exit 0; fi; "
        f"if [ -n \"$users\" ]; then echo \"DETECTOR_ERROR: {NO_INDEX_OTHER_USER} (user$users)\"; exit 0; fi; "
        f"if [ -n \"$regions\" ]; then echo \"DETECTOR_ERROR: {NO_INDEX_OTHER_REGION}:$regions\"; exit 0; fi; "
        f"echo 'DETECTOR_ERROR: {NO_INDEX}'; exit 0; "
    )


def game_apks_script(package_name: str) -> str:
    """A device-script fragment that sets $apks to the game app's files (`pm path`: base APK, splits, asset packs), or to
    nothing when pm fails or hangs. The detector validates every path again before reading one."""
    if not PACKAGE.fullmatch(package_name):
        raise ValueError(f"unsupported package: {package_name}")
    return (
        "if command -v timeout >/dev/null 2>&1; then listing=$(timeout 30 pm path '" + package_name + "' 2>/dev/null) || true; "
        + "else listing=$(pm path '" + package_name + "' 2>/dev/null) || true; fi; apks=''; "
        + "for candidate in $listing; do case \"$candidate\" in package:/*.apk) apks=\"$apks ${candidate#package:}\" ;; esac; done; "
    )


def detector_script(package_name: str, expected_hash: str, allow_in_package: bool = False) -> str:
    """allow_in_package: the caller copies an original that is only inside the game app out of it, so the detector reports
    such a Lua bundle (when it identifies it with certainty) as `in-package <name>` instead of failing."""
    if not PACKAGE.fullmatch(package_name):
        raise ValueError(f"unsupported package: {package_name}")
    if not re.fullmatch(r"[0-9a-f]{64}", expected_hash):
        raise ValueError("invalid detector SHA-256")
    root = f"/sdcard/Android/data/{package_name}/files/document/matrix"
    cache = f"/sdcard/Download/InfiniteLoop/moddetect-{package_name}.txt"
    return (
        "set -u; "
        + shell_diag("discover", f"/sdcard/Android/data/{package_name}", root, f"{root}/index", DETECTOR_SHARED)
        + f"if pidof '{package_name}' >/dev/null 2>&1; then echo '{PGR_RUNNING}'; exit 0; fi; "
        + f"if [ ! -s '{root}/index' ] && [ ! -s '{root}/InPkgIndex' ]; then " + missing_index_script(package_name, root) + "fi; "
        + f"if [ ! -f '{DETECTOR_SHARED}' ]; then echo 'DETECTOR_ERROR: detector file is missing'; exit 0; fi; "
        + "if ! command -v sha256sum >/dev/null 2>&1; then echo 'DETECTOR_ERROR: sha256sum unavailable'; exit 0; fi; "
        # Scratch files of a detector that was killed (a reboot, Shizuku stopped): its own copy, and the head copies of
        # bundles inside the game app (moddetect's scratch_dir, beside the executable). MOD runs come one at a time.
        + f"rm -f '{DETECTOR_EXECUTABLE}'.???????? '{os.path.dirname(DETECTOR_EXECUTABLE)}'/cradle-detect-head-* 2>/dev/null || true; "
        + f"tmp=$(mktemp '{DETECTOR_EXECUTABLE}.XXXXXXXX') || {{ echo 'DETECTOR_ERROR: cannot create detector file'; exit 0; }}; "
        + "trap 'rm -f \"$tmp\"' EXIT; "
        + f"if ! cp -f '{DETECTOR_SHARED}' \"$tmp\" 2>/dev/null; then echo 'DETECTOR_ERROR: cannot copy detector'; exit 0; fi; "
        + "actual=$(sha256sum \"$tmp\" 2>/dev/null) || { echo 'DETECTOR_ERROR: sha256sum failed'; exit 0; }; "
        + f"if [ \"${{actual%% *}}\" != '{expected_hash}' ]; then echo 'DETECTOR_ERROR: detector SHA-256 mismatch'; exit 0; fi; "
        + "if ! chmod 0755 \"$tmp\" 2>/dev/null; then echo 'DETECTOR_ERROR: cannot make detector executable'; exit 0; fi; "
        + f"if ! mv -f \"$tmp\" '{DETECTOR_EXECUTABLE}' 2>/dev/null; then echo 'DETECTOR_ERROR: cannot install detector'; exit 0; fi; "
        + "trap - EXIT; status=0; "
        # The game app's own files: when no Lua bundle is in the data folder, the detector reads the app's packaged index
        # to tell a bundle that is only inside the app from a download that has not finished.
        + game_apks_script(package_name)
        + f"echo \"{DIAG}discover: game app files:$apks\"; "
        # The detector stops scanning after DETECT_BUDGET seconds and keeps what it checked, well before rish's own limit.
        + f"output=$(CRADLE_DETECT_BUDGET={DETECT_BUDGET} '{DETECTOR_EXECUTABLE}' {'--allow-in-package ' if allow_in_package else ''}"
        + f"'{root}' '{cache}' $apks 2>&1) || status=$?; "
        + "if [ \"$status\" -ne 0 ]; then printf 'DETECTOR_ERROR: detector failed (exit %s)\\n%s\\n' \"$status\" \"$output\"; exit 0; fi; "
        + "printf '%s\\n' \"$output\""
    )


# The detector's answer for a Lua bundle that is not in the game folder but identified inside the game app (only when the
# caller allowed it): the original is copied out of the app, and the MOD build goes where the folder had no file.
IN_PACKAGE_PREFIX = "in-package "


def detected_bundle(output: str) -> str:
    return detected(output)[0]


def detected(output: str, allow_in_package: bool = False) -> tuple[str, bool]:
    """The Lua bundle's name and whether its original is only inside the game app."""
    lines = output.splitlines()
    for index, line in enumerate(lines):
        if line.startswith("DETECTOR_ERROR: "):
            # Progress lines of a long scan would push the detector's reason past the length kept: drop them.
            kept = [text for text in lines[index:] if text.strip() and not re.match(r"Scanning \d", text)]
            text = "\n".join(kept)
            if len(text) > 4096:
                # The first line says that the detector failed, the last ones why.
                head = kept[0][:200]
                text = head + "\n...\n" + text[-(4096 - len(head) - 5):]
            raise RuntimeError(text)
    if PGR_RUNNING in lines:
        raise RuntimeError("Close PGR before changing MODs.")
    matches = [
        (line.strip(), False)
        for line in output.splitlines()
        if BUNDLE_NAME.fullmatch(line.strip())
    ]
    if allow_in_package:
        matches += [(line.strip()[len(IN_PACKAGE_PREFIX):], True) for line in lines
                    if line.strip().startswith(IN_PACKAGE_PREFIX)
                    and BUNDLE_NAME.fullmatch(line.strip()[len(IN_PACKAGE_PREFIX):])]
    if len(matches) != 1:
        raise ValueError(f"invalid detector output: {output.strip()!r}")
    return matches[0]


def publish_detector(source: Path, destination: Path) -> str:
    data = source.read_bytes()
    digest = hashlib.sha256(data).hexdigest()
    destination.parent.mkdir(parents=True, exist_ok=True)
    if destination.is_symlink():
        raise ValueError("MOD detector path is a symbolic link")
    try:
        if destination.is_file() and hashlib.sha256(destination.read_bytes()).hexdigest() == digest:
            return digest
    except OSError:
        pass
    descriptor, temporary = tempfile.mkstemp(prefix=".moddetect-", dir=destination.parent)
    try:
        with os.fdopen(descriptor, "wb") as output:
            output.write(data)
        os.replace(temporary, destination)
    finally:
        try:
            os.unlink(temporary)
        except FileNotFoundError:
            pass
    return digest


# The first detection reads the header of every game file (tens of thousands) through the shared-storage mount: on a slow
# phone that takes minutes, and running out of time there would be reported as Shizuku not answering.
DISCOVER_TIMEOUT = 900
# What the detector itself may spend scanning before it keeps its progress and stops (the next attempt goes on from there),
# leaving the rest of DISCOVER_TIMEOUT for finding the game's app files, the chosen file's checksums and a slow shell start.
DETECT_BUDGET = 600
SCAN_TIMEOUT = ("Checking the game files took longer than {} minutes on this phone; apply MODs again to continue checking."
                .format(DISCOVER_TIMEOUT // 60))


def discover_bundle(client: RishClient, script: str, allow_in_package: bool = False) -> str:
    return discover(client, script, allow_in_package)[0]


def discover(client: RishClient, script: str, allow_in_package: bool = False) -> tuple[str, bool]:
    for attempt in range(2):
        try:
            output = client.run(script, verify_exit=True, timeout=DISCOVER_TIMEOUT, label="discover")
        except RuntimeError as error:
            # Shizuku answered all along (connect() checked it); the scan itself was too slow. Not a Shizuku failure.
            if str(error).startswith("rish timed out"):
                trace("discover", f"no answer within {DISCOVER_TIMEOUT} s: {str(error)[:500]}")
                raise RuntimeError(SCAN_TIMEOUT) from None
            raise
        if output.strip():
            return detected(output, allow_in_package)
        if attempt == 0:
            client.connect()
            continue
        raise RuntimeError("MOD detector returned no result; check Shizuku and game data")
    raise RuntimeError("MOD detector returned no result; check Shizuku and game data")


def missing_lua_backup(error: str) -> str | None:
    # Only a single, unambiguous Lua candidate identified by moddetect is eligible.
    reason = "the game Lua bundle does not match the game index and no saved original matches it:"
    tail = next((line.split(reason, 1)[1].strip() for line in reversed(error.splitlines()) if reason in line), "")
    if not tail or "; " in tail:
        return None
    filename = r"((?:[0-9a-f]{16}|[0-9a-f]{40})\.uab)"
    missing = re.fullmatch(r"(?:" + filename + r": )?verify original backup [^\n]+/" + filename
                           + r"\.ascnet-backup: No such file or directory \(os error 2\)", tail)
    if missing and (missing[1] is None or missing[1] == missing[2]):
        return missing[2]
    damaged = re.fullmatch(r"(?:" + filename + r": )?bundle and backup do not match index: [^\n]+/" + filename, tail)
    if damaged and (damaged[1] is None or damaged[1] == damaged[2]):
        return damaged[2]
    return None


def recover_lua(client, package: str, bundle: str, *, repair_target: bool = False) -> None:
    import clientcdn
    text = client.run(f"dumpsys package {shlex.quote(package)} | grep -m 1 versionName=", verify_exit=True)
    match = re.search(r"(?m)^\s*versionName=([0-9]{1,3}(?:\.[0-9]{1,3}){2})(?:\.[0-9]+)?\s*$", text)
    if not match:
        raise ValueError("MOD_CLIENT_VERSION: Could not identify the installed Android application version")
    version = match.group(1)
    region = "cn" if package.endswith((".haru.kuro", ".haru.hero")) else package.rsplit(".", 1)[-1]
    trace("discover", f"recovering verified Lua original {bundle}")
    clientcdn.recover_missing_lua_backup(client, DETECTOR_EXECUTABLE, package, region, version, bundle,
                                        repair_target=repair_target)


def discover_with_recovery(client, package: str, script: str, allow_in_package: bool) -> tuple[str, bool]:
    try:
        return discover(client, script, allow_in_package)
    except RuntimeError as original:
        bundle = missing_lua_backup(str(original))
        repair_target = False
        # If the Lua header itself is unreadable, detector's previously verified name is a hint only.
        # Recovery must independently find that same name in the current index and verify its Lua logical name.
        if bundle is None and "no Lua bundle in the game folder" in str(original):
            cache = f"/sdcard/Download/InfiniteLoop/moddetect-{package}.txt"
            previous = client.run(f"if [ -f {shlex.quote(cache)} ]; then head -n 1 {shlex.quote(cache)}; fi", verify_exit=True).strip()
            if BUNDLE_NAME.fullmatch(previous):
                bundle, repair_target = previous, True
        if bundle is None:
            raise
        try:
            recover_lua(client, package, bundle, repair_target=repair_target)
        except (OSError, ValueError, RuntimeError) as repair:
            trace("discover", f"original recovery refused or failed: {repair}")
            raise RuntimeError(f"{original}\nOriginal recovery failed: {repair}") from original
        import clientcdn
        clientcdn.recovery_phase("Rechecking repaired Lua bundle")
        return discover(client, script, allow_in_package)


def stage_with_recovery(partner, package: str, bundle: str, in_package: bool) -> None:
    """A corrupt sidecar or its metadata may be noticed only by --stage-original."""
    import clientcdn
    script = stage_bundle_script(package, bundle, in_package=in_package)
    try:
        partner.run(script, verify_exit=True, label="stage")
    except RuntimeError as error:
        message = str(error)
        if "backup does not match current index" not in message and not (".ascnet-backup" in message and "No such file" in message):
            raise
        recover_lua(partner, package, bundle)
        clientcdn.recovery_phase("Staging original Lua bundle")
        partner.run(script, verify_exit=True, label="stage")
    try:
        clientcdn.cache_original(package, bundle, Path(SOURCE_STAGING) / bundle)
    except (OSError, ValueError) as error:
        trace("stage", f"independent original cache could not be saved: {error}")



def recover_bundle_script(target: str, root: str, cache: str, bundle_name: str) -> str:
    rollback = target + ".ascnet-rollback"
    rollback_temp = rollback + ".tmp"
    temporary = target + ".ascnet-tmp"
    return (
        f"rm -f '{rollback_temp}' '{temporary}'; "
        # Copies the detector was writing when it was killed (backup and restore write a temporary file, then rename it).
        f"rm -f '{root}'/.ascnet-copy-*.tmp '{target}'.ascnet-backup.meta.*.tmp '{target}'.ascnet-absent.*.tmp; "
        f"if [ -e '{rollback}' ] || [ -L '{rollback}' ]; then "
        f"'{DETECTOR_EXECUTABLE}' --record '{root}' '{cache}' '{bundle_name}'; "
        f"if [ -f '{rollback}' ] && [ ! -L '{rollback}' ] && cmp -s '{target}' '{rollback}'; then "
        f"rm -f '{rollback}'; else "
        f"i=0; while [ -e '{rollback}.ascnet-preserved.'$i ] || [ -L '{rollback}.ascnet-preserved.'$i ]; do i=$((i + 1)); done; "
        f"mv '{rollback}' '{rollback}.ascnet-preserved.'$i; fi; fi; "
        # Copies kept by earlier killed installs are full-size: they go once the game file or the saved original matches
        # the current index (the detector checks that and keeps them otherwise, and logs what it removed). Freeing space
        # never fails the operation.
        f"'{DETECTOR_EXECUTABLE}' --prune-preserved '{root}' '{bundle_name}' || true; "
    )


def absent_marker(target: str) -> str:
    """Written by the detector (--mark-absent) before a MOD build goes where the game folder had no file, because the original
    is only inside the game app: restoring then removes the installed file (like install_script's `.ascnet-absent`)."""
    return target + ".ascnet-absent"


def install_bundle_script(package_name: str, bundle_name: str, *, source: str | None = None, matrix_sha: str | None = None,
                          classic_verified: bool = False, in_package: bool = False) -> str:
    """in_package: the detector found the Lua bundle's original only inside the game app; when the game folder still has no
    file, the build is put there with an absent marker instead of a backup."""
    built = source is None
    source = source or f"{BUNDLE_STAGING}/{bundle_name}"
    target = bundle_target(package_name, bundle_name)
    temporary = target + ".ascnet-tmp"
    rollback = target + ".ascnet-rollback"
    rollback_temp = rollback + ".tmp"
    marker = absent_marker(target)
    root = os.path.dirname(target)
    cache = f"/sdcard/Download/InfiniteLoop/moddetect-{package_name}.txt"
    stamp = index_stamp(bundle_name)
    present = f"[ -e '{target}' ] || [ -L '{target}' ]"
    classic_check = f"""test "$(sha1sum '{root}/index' | cut -d ' ' -f1)" = '{CLASSIC_MATRIX}'; """ if classic_verified else ""
    replace = (
        # (Checked up front unless in_package, where only this branch needs a file.)
        (f"test -f '{target}' || {shell_fail(MISSING_GAME_FILE)}; " if in_package else "")
        + f"cp -p '{target}' '{rollback_temp}' 2>/dev/null || cp -f '{target}' '{rollback_temp}'; "
        f"chmod o+r '{rollback_temp}' 2>/dev/null || true; "
        f"cmp -s '{target}' '{rollback_temp}'; "
        f"mv '{rollback_temp}' '{rollback}'; "
        f"trap \"code=\\$?; rm -f '{temporary}'; "
        f"if [ \\$code -ne 0 ] && [ -f '{rollback}' ]; then mv -f '{rollback}' '{target}'; "
        f"else rm -f '{rollback}'; fi; exit \\$code\" EXIT; "
        + (f"'{DETECTOR_EXECUTABLE}' --prepare-backup '{root}' '{bundle_name}'; " if matrix_sha is None else "")
        + classic_check
        + f"mv -f '{temporary}' '{target}'; "
        f"'{DETECTOR_EXECUTABLE}' --record '{root}' '{cache}' '{bundle_name}'; "
        f"rm -f '{rollback}'; trap - EXIT; "
    )
    # The folder has no file: the marker is written first, and a failure before the end takes both away again. The trap
    # is set only once the marker is written: a --mark-absent refused because a file appeared must not remove that file.
    add = (
        f"echo \"{DIAG}install: {bundle_name} is not in the game folder (original only inside the game app); "
        "adding the MOD build with an absent marker\"; "
        f"'{DETECTOR_EXECUTABLE}' --mark-absent '{root}' '{bundle_name}'; "
        f"trap \"code=\\$?; rm -f '{temporary}'; "
        f"if [ \\$code -ne 0 ]; then rm -f '{target}' '{marker}'; fi; exit \\$code\" EXIT; "
        + classic_check
        + f"mv -f '{temporary}' '{target}'; "
        f"'{DETECTOR_EXECUTABLE}' --record '{root}' '{cache}' '{bundle_name}'; "
        "trap - EXIT; "
    )
    return (
        "set -eu; " + SHELL_HELPERS + stopped_script(package_name) + shell_diag("install", root, source, target)
        + f"test -s '{source}' || {shell_fail(MISSING_BUILD)}; "
        + ("" if in_package else f"test -f '{target}' || {shell_fail(MISSING_GAME_FILE)}; ")
        + f"test -x '{DETECTOR_EXECUTABLE}' || {shell_fail(MISSING_DETECTOR)}; "
        # A build made before the game updated its files must never replace the new ones.
        + (f"expected=$(cat '{stamp}' 2>/dev/null || true); actual=$(mod_index '{root}' || true); "
           f"if [ -z \"$expected\" ] || [ \"$expected\" != \"$actual\" ]; then {shell_fail(STALE_BUILD)}; fi; " if built else "")
        + (f"""test "$(sha1sum '{root}/index' | cut -d ' ' -f1)" = '{CLASSIC_MATRIX if classic_verified else matrix_sha}'; """ if matrix_sha or classic_verified else "")
        + recover_bundle_script(target, root, cache, bundle_name)
        # Room for the new file, the rollback copy and the detector's backup of the original (neither when there is no file).
        + f"source_kib=$(mod_kib '{source}'); "
        + (f"if {present}; then target_kib=$(mod_kib '{target}'); else target_kib=0; fi; " if in_package
           else f"target_kib=$(mod_kib '{target}'); ")
        + f"mod_space $((source_kib + 2 * target_kib + {SPACE_MARGIN_KIB})) '{root}'; "
        f"trap \"rm -f '{temporary}' '{rollback_temp}'\" EXIT; "
        f"cp -f '{source}' '{temporary}'; "
        f"cmp -s '{source}' '{temporary}' || {shell_fail(COPY_FAILED)}; "
        f"chmod o+r '{temporary}'; "
        f"mode=$(stat -c %a '{temporary}'); "
        f"case \"$mode\" in *[4567]) ;; *) echo \"{UNREADABLE} (mode $mode)\" >&2; exit 1 ;; esac; "
        f"'{DETECTOR_EXECUTABLE}' --verify '{temporary}'; "
        + (f"if {present}; then {replace}else {add}fi; " if in_package else replace)
        + shell_diag("install", source, target)
    )


def preload_mod_source(partner, package_name: str, bundle_name: str) -> tuple[Path, str] | None:
    import clientcdn

    index = Path(bundle_target(package_name, bundle_name)).with_name("index")
    profiles = clientcdn.preload_compatibility_profiles(package_name).values()
    if not profiles:
        return None
    matrix_sha = device_sha1(partner.run(f"sha1sum {shlex.quote(str(index))}", verify_exit=True))
    if not matrix_sha:
        raise RuntimeError("Could not identify the installed preload build")
    apk_version = clientcdn.installed_apk_version(partner, package_name)
    relative = f"matrix/{bundle_name}"
    matches = []
    for manifest in profiles:
        if manifest.stat().st_size > 65536:
            raise ValueError("Preload compatibility profile is too large")
        profile = json.loads(manifest.read_text(encoding="utf-8"))
        if profile.get("matrixIndex") == matrix_sha and profile.get("apkVersionCode") == apk_version and relative in profile.get("files", {}):
            matches.append(manifest.parent.name)
    if not matches:
        return None
    if len(matches) != 1 or not re.fullmatch(r"[0-9]+", matches[0]):
        raise ValueError("Ambiguous preload compatibility profile for this MOD")
    folder, _ = clientcdn.preload_compatibility(partner, package_name, matches[0], matrix_sha, apk_version=apk_version)
    return folder / relative, matrix_sha


def stage_preload_mod_source(partner, package_name: str, source: Path, matrix_sha: str) -> str:
    if not re.fullmatch(r"[0-9a-f]{40}", matrix_sha):
        raise ValueError("invalid matrix index SHA-1")
    bundle_target(package_name, source.name)
    partner.run("set -eu; " + stopped_script(package_name) + discard_staged_script(source.name), verify_exit=True)
    target = Path(SOURCE_STAGING) / source.name
    target.parent.mkdir(parents=True, exist_ok=True)
    size = source.stat().st_size
    if size <= 0:
        raise RuntimeError(MISSING_BUILD)
    free = shutil.disk_usage(target.parent).free
    needed = 3 * size + SPACE_MARGIN_KIB * 1024
    if free < needed:
        raise RuntimeError(NO_SPACE.format((needed - free) // (1024 * 1024) + 1))
    write_staged(target, lambda temporary: shutil.copyfile(source, temporary))
    write_staged(Path(index_stamp(source.name)), lambda temporary: temporary.write_text(matrix_sha + "\n", encoding="ascii"))
    return str(target)


def write_staged(target: Path, fill) -> None:
    with tempfile.NamedTemporaryFile(dir=target.parent, prefix=".cradle-stage-", delete=False) as staging:
        temporary = Path(staging.name)
    try:
        fill(temporary)
        temporary.chmod(0o660)
        os.replace(temporary, target)
    finally:
        temporary.unlink(missing_ok=True)


def prepare_classic_lobby(partner, package_name: str) -> bool:
    import clientcdn

    if package_name != CLASSIC_PACKAGE:
        return False
    game = f"/sdcard/Android/data/{package_name}/files"
    matrix = CLASSIC_MATRIX
    if device_sha1(partner.run(f"sha1sum '{game}/document/matrix/index'", verify_exit=True)) != matrix:
        return False

    root = f"{game}/cradle"
    target = f"{root}/classic-lobby-1824259-isolated"
    status = partner.run(
        f"set -eu; test ! -L '{root}'; test ! -L '{target}'; "
        # A copy damaged by a kill or a full disk is removed here and prepared again below, instead of failing every time.
        f"if [ -e '{target}' ]; then if (cd '{target}' && sha256sum -c SHA256SUMS >/dev/null 2>&1); then printf ready; "
        f"else rm -rf '{target}'; fi; fi; rm -rf '{root}'/.classic-lobby-*",
        verify_exit=True,
    ).strip()
    if status == "ready":
        return device_sha1(partner.run(f"sha1sum '{game}/document/matrix/index'", verify_exit=True)) == matrix

    setup = os.environ.get("CRADLE_CLIENT_SETUP")
    if not setup:
        raise RuntimeError("Classic lobby preparation must run through the launcher runtime")
    clientcdn.SHARE.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=clientcdn.SHARE, prefix="classic-lobby-") as temporary:
        stage = Path(temporary)
        subprocess.run(["bash", setup, "prepare-jp-classic", str(stage)], check=True, stdout=sys.stderr)
        entries = (stage / "bundles.txt").read_text(encoding="ascii").splitlines()
        if (len(entries) != 59 or len(set(entries)) != 59 or entries[-1] != "825ed38c271a1c9d.uab"
                or any(not re.fullmatch(r"[0-9a-f]{16}\.uab", name) for name in entries)):
            raise ValueError("Invalid official classic lobby file list")
        incoming = f"{root}/.{stage.name}"
        q = shlex.quote
        names = entries + ["bundles.txt", "SHA256SUMS"]
        sources = " ".join(q(str(stage / name)) for name in names)
        cleanup = "rm -f " + " ".join(q(f"{incoming}/{name}") for name in names)
        incoming_files = " ".join(q(f"{incoming}/{name}") for name in names)
        script = (
            f"set -eu; test ! -L {q(root)}; test ! -e {q(target)}; test ! -L {q(target)}; "
            f"mkdir -p {q(root)}; mkdir {q(incoming)}; "
            f"trap {q(cleanup + '; rmdir ' + q(incoming))} EXIT; "
            f"cp {sources} {q(incoming + '/')}; chmod o+rx {q(root)} {q(incoming)}; "
            f"chmod o+r {incoming_files}; (cd {q(incoming)} && sha256sum -c SHA256SUMS); "
            f"test ! -e {q(target)}; mv {q(incoming)} {q(target)}; trap - EXIT"
        )
        partner.run(script, verify_exit=True, timeout=120)
    return device_sha1(partner.run(f"sha1sum '{game}/document/matrix/index'", verify_exit=True)) == matrix


def discard_staged_script(bundle_name: str) -> str:
    """Drops the last build, its index stamp and temporary files left by a killed stage or build of this bundle."""
    stamp = index_stamp(bundle_name)
    return (
        f"rm -f '{BUNDLE_STAGING}/{bundle_name}' '{stamp}' '{stamp}.tmp' "
        f"'{BUNDLE_STAGING}'/.{bundle_name}.*.tmp '{SOURCE_STAGING}'/.ascnet-copy-*.tmp '{SOURCE_STAGING}'/.cradle-stage-*; "
    )


def stage_bundle_script(package_name: str, bundle_name: str, in_package: bool = False) -> str:
    """in_package: the detector found the original only inside the game app, so the game folder need not have the file.
    Whenever the folder has no original (no file, or a MOD build put there with an absent marker) the detector copies it
    out of the game app's files and verifies it against the index row."""
    target = bundle_target(package_name, bundle_name)
    staged = f"{SOURCE_STAGING}/{bundle_name}"
    root = os.path.dirname(target)
    stamp = index_stamp(bundle_name)
    marker = absent_marker(target)
    if in_package:
        # No file to measure: the index row says how large the original is.
        size = (f"if [ -f '{target}' ]; then target_kib=$(mod_kib '{target}'); else "
                f"size=$('{DETECTOR_EXECUTABLE}' --entry-size '{root}' '{bundle_name}'); "
                f"case \"$size\" in ''|*[!0-9]*) {shell_fail(MISSING_GAME_FILE)} ;; esac; target_kib=$((size / 1024 + 1)); fi; ")
    else:
        size = f"target_kib=$(mod_kib '{target}'); "
    return (
        "set -eu; " + SHELL_HELPERS + stopped_script(package_name)
        + ("" if in_package else f"test -f '{target}' || {shell_fail(MISSING_GAME_FILE)}; ")
        + f"test -x '{DETECTOR_EXECUTABLE}' || {shell_fail(MISSING_DETECTOR)}; "
        + discard_staged_script(bundle_name)
        + f"mkdir -p '{SOURCE_STAGING}'; "
        # Room for the original copy, the build and the builder's temporary file.
        + size + f"mod_space $((3 * target_kib + {SPACE_MARGIN_KIB})) '{SOURCE_STAGING}'; "
        f"index=$(mod_index '{root}'); "
        f"apks=''; if [ ! -f '{target}' ] || [ -e '{marker}' ]; then " + game_apks_script(package_name)
        + f"echo \"{DIAG}stage: the original is not in the game folder; game app files:$apks\"; fi; "
        f"'{DETECTOR_EXECUTABLE}' --stage-original '{root}' '{bundle_name}' '{staged}' $apks; "
        f"test -s '{staged}' || {shell_fail(COPY_FAILED)}; "
        f"printf '%s\\n' \"$index\" > '{stamp}.tmp'; mv -f '{stamp}.tmp' '{stamp}'; "
        + shell_diag("stage", target, staged)
    )


def remove_bundle_script(package_name: str, bundle_name: str, in_package: bool = False) -> str:
    """in_package: the detector found no file in the game folder (the original is only inside the game app), so with no
    absent marker left either, no MOD is installed and there is nothing to restore."""
    target = bundle_target(package_name, bundle_name)
    root = os.path.dirname(target)
    cache = f"/sdcard/Download/InfiniteLoop/moddetect-{package_name}.txt"
    marker = absent_marker(target)
    nothing = (f"if [ ! -e '{target}' ] && [ ! -L '{target}' ] && [ ! -e '{marker}' ]; then "
               f"echo \"{DIAG}restore: no MOD installed for {bundle_name} (the original is only inside the game app)\"; exit 0; fi; ")
    return (
        "set -eu; " + SHELL_HELPERS + stopped_script(package_name)
        + f"test -x '{DETECTOR_EXECUTABLE}' || {shell_fail(MISSING_DETECTOR)}; "
        + recover_bundle_script(target, root, cache, bundle_name)
        + f"if [ -f '{target}' ]; then target_kib=$(mod_kib '{target}'); mod_space $((target_kib + {SPACE_MARGIN_KIB})) '{root}'; fi; "
        + (nothing if in_package else "")
        # The detector restores only a saved copy that matches the current game index, never an older game version's file.
        # A MOD build put where the folder had no file (absent marker) is removed instead.
        + f"'{DETECTOR_EXECUTABLE}' --restore-backup '{root}' '{bundle_name}' || {shell_fail(RESTORE_FAILED)}"
    )


CLIENT_LOG = "/sdcard/Download/InfiniteLoop/client.log"


_AUTH_HEADER = re.compile(r"(?im)(\b(?:authorization|proxy-authorization|cookie|set-cookie)\b[\"']?[ \t]*:[ \t]*)[^\r\n]+")
_URL_CREDENTIAL = re.compile(r"(?i)(\b[a-z][a-z0-9+.-]*://)[^\s/@]+:[^\s/@]+@")
_SECRET_FIELD = re.compile(
    r"(?i)(\b(?:[A-Za-z0-9_.-]*token[A-Za-z0-9_.-]*|[A-Za-z0-9_.-]*password[A-Za-z0-9_.-]*|[A-Za-z0-9_.-]*credential[A-Za-z0-9_.-]*|[A-Za-z0-9_.-]*secret[A-Za-z0-9_.-]*|(?:verification|verify|sms|otp|one[-_]?time|auth|authorization|phone|email|security|challenge)[-_]?code|otp|pin(?:[-_]?code)?|tk|jwt|geetestCaptchaOutput|session[-_]?id|api[-_]?key|pwd|user[-_]?id|sdkuser[-_]?id|player[-_]?id|cuid|uid|username|login[-_]?name|player[-_]?name|e-?mail|phone|idcard|realname|device[-_]?(?:id|num)|dev[-_]?id|android[-_]?id|kuroDataDeviceId|jyDid|ssDid|did|uuid|guid|oaid|adid|gaid|idfa|imei|imsi|mac|mac[-_]?address|serial)\b[\"']?[ \t]*[:=][ \t]*)(?:\"[^\"\r\n]*\"|'[^'\r\n]*'|[^\s&,;#}\]]+)"
)
_AUTH_CODE = re.compile(r"(?i)(\bcode\b[\"']?[ \t]*[:=][ \t]*)(?:\"[^\"\r\n]*\"|'[^'\r\n]*'|[^\s&,;#}\]]+)")
_BEARER = re.compile(r"(?i)(\bbearer[ \t]+)[^\r\n]+")
_BARE_TOKEN = re.compile(r"(?i)(\b(?:[A-Za-z0-9_.-]*token[A-Za-z0-9_.-]*|jwt)\b[ \t]+)[^\r\n]+")
_COMPOUND_SECRET = re.compile(r"(?i)\b(?:[A-Za-z0-9_.-]*token[A-Za-z0-9_.-]*|[A-Za-z0-9_.-]*password[A-Za-z0-9_.-]*|[A-Za-z0-9_.-]*credential[A-Za-z0-9_.-]*|[A-Za-z0-9_.-]*secret[A-Za-z0-9_.-]*|(?:verification|verify|sms|otp|one[-_]?time|auth|authorization|phone|email|security|challenge)[-_]?code|otp|pin(?:[-_]?code)?|jwt|code)\b[\"']?[ \t]*[:=][ \t]*[\[{]")
_XML_SECRET = re.compile(r"(?i)<(?:[A-Za-z0-9_.:-]*(?:token|password|credential|secret|jwt|otp|pin)[A-Za-z0-9_.:-]*|(?:[A-Za-z0-9_.-]+:)?(?:code|(?:verification|verify|sms|one[-_]?time|auth|authorization|phone|email|security|challenge)[-_]?code))(?:[ \t][^>]*)?>")
_LOGCAT_HEADER = re.compile(r"^\s*\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d+\s+(\d+\s+\d+\s+[VDIWEF]\s+[^:\r\n]+:)")
_UNICODE_ESCAPE = re.compile(r"\\+u([0-9a-fA-F]{4})")
_LOG_BOUNDARY = re.compile(r"^\s*(?:\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d+\s+\d+\s+\d+\s+[VDIWEF]\s+[^:\r\n]+:|\[\d{2}:\d{2}:\d{2}(?:\.\d+)?\]\[(?:DEBUG|INFO|WARN|ERROR|TRACE|FATAL)\])")
_EMAIL = re.compile(r"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b")
_DISPLAY_UID = re.compile(r"(?i)(\bUID[ \t]+)\d+\b")
_ACCOUNT_EVENT = re.compile(r"(?im)(\bAccount(?: added| deleted)?:[ \t]*)[^\r\n]+")


def redact_client_log(text: str) -> str:
    lines = []
    redact_next = False
    sensitive_header = None
    for line in text.splitlines(keepends=True):
        normalized = re.sub(r"\\+([\"'])", r"\1", line)
        normalized = _UNICODE_ESCAPE.sub(lambda m: chr(int(m.group(1), 16)), normalized)
        header = _LOGCAT_HEADER.match(normalized)
        if redact_next and _LOG_BOUNDARY.match(normalized) and (not header or header.group(1) != sensitive_header):
            redact_next = False
            sensitive_header = None
        unfinished = re.search(r"[:=][ \t]*[\"']?[ \t]*[\r\n]*$", normalized) and (
            _SECRET_FIELD.search(normalized.rstrip("\r\n") + "sensitive")
            or _AUTH_CODE.search(normalized.rstrip("\r\n") + "sensitive_value_123456")
            or _AUTH_HEADER.search(normalized.rstrip("\r\n") + "sensitive"))
        key_probe = normalized.rstrip("\r\n \t") + ":sensitive"
        key_only = any(m.end(1) == len(key_probe) - len("sensitive")
            for pattern in (_SECRET_FIELD, _AUTH_CODE, _AUTH_HEADER) for m in pattern.finditer(key_probe))
        unfinished = unfinished or key_only
        compound = _COMPOUND_SECRET.search(normalized) or _XML_SECRET.search(normalized)
        sensitive = (_SECRET_FIELD.search(normalized) or _AUTH_CODE.search(normalized)
            or _AUTH_HEADER.search(normalized) or _BEARER.search(normalized)
            or _BARE_TOKEN.search(normalized) or _URL_CREDENTIAL.search(normalized)
            or _DISPLAY_UID.search(normalized) or _ACCOUNT_EVENT.search(normalized)
            or _EMAIL.search(normalized) or unfinished or compound)
        if redact_next or unfinished or compound or (normalized != line and sensitive):
            ending = "\r\n" if line.endswith("\r\n") else "\n" if line.endswith("\n") else "\r" if line.endswith("\r") else ""
            lines.append("[redacted sensitive line]" + ending)
        else:
            lines.append(line)
        if sensitive and header:
            sensitive_header = header.group(1)
        redact_next = bool(redact_next or sensitive)
    text = "".join(lines)
    text = _AUTH_HEADER.sub(r"\1[redacted]", text)
    text = _URL_CREDENTIAL.sub(r"\1[redacted]@", text)
    text = _SECRET_FIELD.sub(r"\1[redacted]", text)
    text = _AUTH_CODE.sub(r"\1[redacted]", text)
    text = _BEARER.sub(r"\1[redacted]", text)
    text = _BARE_TOKEN.sub(r"\1[redacted]", text)
    text = _DISPLAY_UID.sub(r"\1[redacted]", text)
    text = _ACCOUNT_EVENT.sub(r"\1[redacted]", text)
    return _EMAIL.sub("[redacted]", text)


def logcat_script(package_name: str) -> str:
    target_root(package_name)
    package = shlex.quote(package_name)
    root = shlex.quote(f"/sdcard/Android/data/{package_name}/files")
    return f"root={root}; package={package}\n" + r"""
safe_tail() {
    limit=$1
    { tail -c "$((limit + 1))"; printf '\n%s\n' "$?"; } |
        LC_ALL=C ASCNET_LOG_LABEL="$2" awk -v limit="$limit" '
            { lines[NR] = $0; size += length($0) + 1 }
            END {
                if (lines[NR] != "0") exit 2
                size -= length(lines[NR]) + 2
                if (size == 0) exit 1
                last = NR - 1
                if (lines[last] == "") last--
                first = 1
                if (size > limit) {
                    for (first = 2; first <= last; first++) {
                        if (lines[first] ~ /^[[:space:]]*[0-9][0-9]-[0-9][0-9] [0-9][0-9]:[0-9][0-9]:[0-9][0-9][.][0-9]+[[:space:]]+[0-9]+[[:space:]]+[0-9]+[[:space:]]+[VDIWEF][[:space:]]+[^:]+:/ ||
                            lines[first] ~ /^[[:space:]]*\[[0-9][0-9]:[0-9][0-9]:[0-9][0-9]([.][0-9]+)?\]\[(DEBUG|INFO|WARN|ERROR|TRACE|FATAL)\]/)
                            break
                    }
                    if (first > last) exit 3
                }
                for (i = first; i <= last && lines[i] ~ /^\r?$/; i++) {}
                if (i > last) exit 1
                printf "\n=== %s ===\n", ENVIRON["ASCNET_LOG_LABEL"]
                for (i = first; i <= last; i++) print lines[i]
            }'
}
found=0
pids=$(for name in "$package" "$package:WebView" "$package:KrIndependent"; do
    pidof "$name" 2>/dev/null
done | tr ' ' '\n' | awk '/^[0-9]+$/ && !seen[$0]++')
if [ -n "$pids" ]; then
    for pid in $pids; do
        if logcat -d -v threadtime --pid="$pid" -t 20000 | awk -v pid="$pid" '$3 == pid' |
            safe_tail 2097152 "logcat pid $pid"; then
            found=1
        else
            echo 'logcat unavailable or empty' >&2
        fi
    done
else
    echo 'Game process not found' >&2
fi
if TZ=UTC0 LC_ALL=C find "$root/PGR/log" "$root/log" -maxdepth 1 -type f -name '*.log' -exec stat -c '%y|%n' {} + 2>/dev/null |
    LC_ALL=C sort -r | {
        count=0
        while IFS= read -r entry; do
            file=${entry#*|}
            case "$file" in "$root/PGR/log/"*|"$root/log/"*) ;; *) continue;; esac
            [ -f "$file" ] && [ ! -L "$file" ] || continue
            if safe_tail 262144 "$file" 2>/dev/null < "$file"; then
                count=$((count + 1))
                [ "$count" -lt 8 ] || break
            else
                case $? in
                    1) ;;
                    3) echo 'No complete log record after truncation' >&2 ;;
                    *) echo 'file unreadable' >&2 ;;
                esac
            fi
        done
        [ "$count" -gt 0 ]
    }; then
    found=1
fi
[ "$found" = 1 ] || { echo 'No client logs available' >&2; exit 1; }
"""


def prune_captures(folder: Path, current: Path, now: float | None = None) -> None:
    cutoff = (time.time() if now is None else now) - 7 * 24 * 60 * 60
    for entry in folder.glob("client-*.log"):
        if entry == current or not re.fullmatch(r"client-[0-9a-f]{32}\.log", entry.name):
            continue
        try:
            if not entry.is_symlink() and entry.is_file() and entry.stat().st_mtime < cutoff:
                entry.unlink()
        except OSError:
            continue


class ShizukuUnavailable(RuntimeError):
    """rish could not reach Shizuku (stopped, not authorized for Termux, or not answering)."""


def shizuku_reason(output: str) -> str:
    # rish's own refusals, before Shizuku is asked anything: its dex is missing, or writable where Android 14+ refuses it.
    if "rish_shizuku.dex" in output and "Cannot find" in output:
        return "rish cannot run: rish_shizuku.dex is missing"
    if "cannot load writable dex" in output or "Cannot remove the write permission" in output:
        return "rish cannot run: rish_shizuku.dex is writable"
    if "Server is not running" in output:
        return "Shizuku is not running; open Shizuku and start it"
    if re.search(r"(?i)permission|not authorized|denied|securityexception", output):
        return "Termux is not allowed in Shizuku; authorize Termux in the Shizuku app"
    return "Shizuku did not answer"


SYSTEM_SHELL = "/system/bin/sh"


def stop_output_holders(*files) -> list[int]:
    """Kills the processes, other than this one, that still have one of these open files: what a timed-out rish started
    and that writes its output there. Only this user's processes can be seen; never fails."""
    try:
        wanted = {(stat.st_dev, stat.st_ino) for stat in (os.fstat(file.fileno()) for file in files)}
        entries = [entry.name for entry in os.scandir("/proc") if entry.name.isdigit()]
    except OSError:
        return []
    stopped = []
    for pid in entries:
        if int(pid) == os.getpid():
            continue
        try:
            descriptors = os.listdir(f"/proc/{pid}/fd")
        except OSError:
            continue
        for descriptor in descriptors:
            try:
                stat = os.stat(f"/proc/{pid}/fd/{descriptor}")
            except OSError:
                continue
            if (stat.st_dev, stat.st_ino) in wanted:
                try:
                    os.kill(int(pid), signal.SIGKILL)
                    stopped.append(int(pid))
                except OSError:
                    pass
                break
    return stopped


# One device-side MOD step at a time, also across a rish timeout. A timeout stops only the local rish client
# (stop_output_holders): the shell Shizuku started on the phone, and the cp, detector or unzip it runs, go on as the shell
# user, out of Termux's reach, and the next attempt (an install's rollback included) would run over them. So a guarded step
# runs with DEVICE_RUN_DIR/busy open as fd 9, which everything it starts inherits, and the next one first waits while any
# process still has that file open. It waits at most a third of its own rish limit (never past it: an unwatched step must not
# start after the launcher gave up), then refuses with DEVICE_BUSY; a holder that started more than DEVICE_HUNG_SECONDS ago
# (longer than any step's limit) is hung and is stopped. Holders are found through /proc/<pid>/fd with one `ls`, which
# needs no process group (Shizuku's own children share Shizuku's), no setsid and nothing mksh or toybox may lack. A phone
# where the folder cannot be written runs the step unguarded, as before.
DEVICE_RUN_DIR = "/data/local/tmp/infinite-loop-mod"
DEVICE_WAIT_SECONDS = 120
DEVICE_HUNG_SECONDS = 3600
DEVICE_BUSY_STATUS = 75
DEVICE_BUSY = "An earlier MOD step is still running on the phone; wait a minute, then try again."


def guarded_script(script: str, wait: int) -> str:
    """A device-script fragment that runs `script` in `sh -c` under the device guard (see DEVICE_RUN_DIR) and leaves its exit
    status, or DEVICE_BUSY_STATUS when it was refused, in $status."""
    folder = shlex.quote(DEVICE_RUN_DIR)
    return (
        f"cradle_busy={shlex.quote(DEVICE_RUN_DIR + '/busy')}; cradle_held=/dev/null; "
        # The processes with the busy file open: `ls -l` names each /proc/<pid>/fd folder before its entries. grep keeps only
        # those names and the busy file's entries (a root Shizuku sees every process's descriptors: tens of thousands of lines).
        "cradle_holders() { ls -l /proc/[0-9]*/fd 2>/dev/null | grep -F -e /fd: -e \" -> $cradle_busy\" | "
        "while read -r line; do case \"$line\" in "
        "/proc/*/fd:) pid=${line#/proc/}; pid=${pid%/fd:} ;; "
        "*\" -> $cradle_busy\"|*\" -> $cradle_busy (deleted)\") echo \"$pid\" ;; esac; done; }; "
        "cradle_guard() { "
        # Only the last folder is made: /data/local/tmp is the shell user's own and always there on a phone.
        f"if ! {{ mkdir {folder} 2>/dev/null || [ -d {folder} ]; }} || ! : >> \"$cradle_busy\" 2>/dev/null; then "
        f"echo \"{DIAG}guard: {DEVICE_RUN_DIR} cannot be written; running without waiting for earlier steps\"; return 0; fi; "
        "waited=0; while holders=$(cradle_holders); [ -n \"$holders\" ]; do "
        "holders=$(echo $holders); started=$(cat \"$cradle_busy\" 2>/dev/null); now=$(date +%s 2>/dev/null); age=0; "
        "case \"$started\" in ''|*[!0-9]*) ;; *) case \"$now\" in ''|*[!0-9]*) ;; *) age=$((now - started)) ;; esac ;; esac; "
        f"if [ \"$age\" -ge {int(DEVICE_HUNG_SECONDS)} ]; then "
        f"echo \"{DIAG}guard: stopping what an earlier MOD step left running for $age s (pids $holders)\"; kill -9 $holders 2>/dev/null; "
        f"elif [ \"$waited\" -eq 0 ]; then echo \"{DIAG}guard: waiting for what an earlier MOD step left running for $age s (pids $holders)\"; fi; "
        f"if [ \"$waited\" -ge {int(wait)} ]; then "
        f"echo \"{DIAG}guard: an earlier MOD step still runs after $waited s (pids $holders)\"; "
        f"echo {shlex.quote(DEVICE_BUSY)} >&2; return {DEVICE_BUSY_STATUS}; fi; "
        "sleep 1; waited=$((waited + 1)); done; "
        "date +%s > \"$cradle_busy\" 2>/dev/null || :; cradle_held=$cradle_busy; }; "
        f"if cradle_guard; then sh -c {shlex.quote(script)} 9<\"$cradle_held\"; status=$?; else status=$?; fi"
    )


def rish_environment() -> dict:
    """Termux's environment for rish, without what must not reach Android's own programs or the shell Shizuku starts."""
    env = os.environ.copy()
    env["RISH_APPLICATION_ID"] = "com.termux"
    # The Shizuku shell keeps its own PATH (Termux's is unreadable to it), whatever a Termux profile exported.
    env["RISH_PRESERVE_ENV"] = "0"
    # Termux's exec helper library is not meant for app_process (a system program).
    env.pop("LD_PRELOAD", None)
    return env


class RishClient:
    def __init__(self, executable: str):
        self.executable = executable
        dex = os.path.join(os.path.dirname(executable), "rish_shizuku.dex")
        try:
            mode = os.stat(dex).st_mode & 0o777
            if mode & 0o222:
                # Android 14+ refuses a writable dex, and rish then prints a notice where a command's output is read.
                os.chmod(dex, 0o400)
                trace("rish", f"rish_shizuku.dex was mode {mode:o}; made it read-only")
            trace("rish", f"termux uid {os.getuid()} (Android user {os.getuid() // 100000}); rish {executable}; "
                          f"dex mode {os.stat(dex).st_mode & 0o777:o}")
        except OSError as error:
            trace("rish", f"rish_shizuku.dex beside {executable}: {error.strerror or error}")

    def _command(self, script: str) -> list:
        # Through Android's shell, rish (a script in Termux's private folder) never needs to be executable itself, which a
        # Termux built for a newer Android cannot do with files there.
        if os.path.isfile(SYSTEM_SHELL) and os.path.isabs(self.executable):
            return [SYSTEM_SHELL, self.executable, "-c", script]
        return [self.executable, "-c", script]

    def _invoke(self, script: str, env: dict, timeout: int):
        # Some rish builds split even a single remote write across their two local descriptors.
        # One shared open file preserves the chunks' arrival order, including completion markers.
        with tempfile.TemporaryFile() as stdout:
            def read_output(file):
                file.seek(0)
                return file.read().decode("utf-8", errors="replace")
            try:
                # No input: a terminal inherited here would make rish join the command's error output into its output.
                result = subprocess.run(self._command(script), check=False, stdin=subprocess.DEVNULL,
                                        stdout=stdout, stderr=stdout, env=env, timeout=timeout)
            except subprocess.TimeoutExpired as error:
                # The timeout ends only rish's own script; its app_process child (the Shizuku client) would go on, and
                # with it the command Shizuku runs for it, overlapping the next attempt.
                stopped = stop_output_holders(stdout)
                if stopped:
                    trace("rish", f"timed out: stopped {len(stopped)} leftover rish process(es)")
                raise subprocess.TimeoutExpired(error.cmd, error.timeout,
                                                output=read_output(stdout) or error.stdout,
                                                stderr=error.stderr) from None
            return subprocess.CompletedProcess(result.args, result.returncode,
                                               read_output(stdout) or result.stdout or "",
                                               result.stderr or "")

    def connect(self, attempts: int = 3, delay: float = 1.5) -> None:
        """Checks that rish reaches Shizuku (`id` must report the shell user) before any real command is sent.

        Only this check is retried, never a command that changes something: a failure here happens before anything ran.
        """
        env = rish_environment()
        reason = "Shizuku did not answer"
        for attempt in range(attempts):
            began = time.monotonic()
            try:
                result = self._invoke("id", env, 20)
            except subprocess.TimeoutExpired:
                reason = "Shizuku did not answer in time"
            except OSError as error:
                trace("rish", f"connect: rish cannot run: {error.strerror or error}")
                raise ShizukuUnavailable(f"rish cannot run: {error.strerror or error}") from None
            else:
                stdout = result.stdout or ""
                if result.returncode == 0 and re.search(r"\buid=(?:0|2000)\(", stdout):
                    # uid 2000 (adb) or 0 (root) Shizuku: files it writes into the game's folder differ in owner.
                    shown = next((line for line in stdout.splitlines() if "uid=" in line), "")
                    trace("rish", f"connect: attempt {attempt + 1} ok after {int((time.monotonic() - began) * 1000)} ms; {shown[:300]}")
                    return
                reason = shizuku_reason(stdout + "\n" + (result.stderr or ""))
            trace("rish", f"connect: attempt {attempt + 1} failed after {int((time.monotonic() - began) * 1000)} ms: {reason}")
            if attempt + 1 < attempts:
                time.sleep(delay)
        raise ShizukuUnavailable(reason)

    def run(self, script: str, redact: bool = False, verify_exit: bool = False, timeout: int = 300, *, _retried: bool = False,
            label: str = "command", exclusive: bool = True) -> str:
        """exclusive=False: a step that only reads (the client log) neither waits for an earlier step nor makes the next one
        wait; every other verified step runs under the device guard (see DEVICE_RUN_DIR)."""
        env = rish_environment()
        original = script
        nonce = secrets.token_hex(16) if verify_exit else None
        if nonce:
            if exclusive:
                started = guarded_script(script, max(0, min(DEVICE_WAIT_SECONDS, int(timeout) // 3)))
            else:
                started = f"sh -c {shlex.quote(script)}; status=$?"
            script = f"exec 2>&1; {started}; printf '\\n__ASCNET_EXIT_{nonce}__:%s\\n' \"$status\""
        def safe(value: str | bytes | None) -> str:
            value = value.decode("utf-8", errors="replace") if isinstance(value, bytes) else value or ""
            return redact_client_log(value) if redact else value
        began = time.monotonic()
        try:
            result = self._invoke(script, env, timeout)
        except subprocess.TimeoutExpired as error:
            trace("rish", f"{label}: timed out after {error.timeout} s")
            raise RuntimeError(f"rish timed out after {error.timeout}s; stdout: {safe(error.stdout)!r}; stderr: {safe(error.stderr)!r}") from None
        stdout, stderr = take_diagnostics(result.stdout or ""), take_diagnostics(result.stderr or "")
        trace("rish", f"{label}: rish exit {result.returncode} after {int((time.monotonic() - began) * 1000)} ms "
                      f"(output {len(stdout)} chars, errors {len(stderr)} chars)")
        if result.returncode != 0 and nonce and "__ASCNET_EXIT_" not in stdout + stderr:
            # rish ended before the command reported completion (Shizuku stopped or lost Termux's permission, often
            # during a long MOD build). Name that cause instead of a bare exit code: connect() raises ShizukuUnavailable
            # when Shizuku still does not answer. Shizuku refusing the call means the command never started, so it is
            # safe to send it once more.
            refused = re.search(r"(?i)server is not running|not authorized|securityexception", stdout + "\n" + stderr)
            self.connect()
            if refused and not _retried:
                return self.run(original, redact, verify_exit, timeout, _retried=True, label=label, exclusive=exclusive)
        if result.returncode != 0:
            stderr = safe(stderr)
            if stderr:
                print(stderr, file=sys.stderr, end="" if stderr.endswith("\n") else "\n")
            details = [f"rish exit {result.returncode}"]
            if stdout.strip():
                details.append("stdout:\n" + safe(stdout).strip())
            if stderr.strip():
                details.append("stderr:\n" + stderr.strip())
            raise RuntimeError("\n".join(details))
        if nonce:
            def fail(message: str) -> None:
                diagnostic = safe("\n".join(line for line in stderr.splitlines() if not line.startswith("__ASCNET_EXIT_")))
                output = redact_client_log("\n".join(line for line in stdout.splitlines() if not line.startswith("__ASCNET_EXIT_")))
                if output.strip():
                    print("rish stdout:\n" + output[-8192:], file=sys.stderr)
                if diagnostic:
                    print(diagnostic, file=sys.stderr)
                raise RuntimeError(message)
            streams = [stdout.splitlines(), stderr.splitlines()]
            markers = [(index, line) for index, lines in enumerate(streams) for line in lines if line.startswith("__ASCNET_EXIT_")]
            expected = f"__ASCNET_EXIT_{nonce}__:"
            if len(markers) != 1:
                fail("rish command completion could not be verified")
            index, marker = markers[0]
            if streams[index][-1] != marker or not marker.startswith(expected):
                fail("rish command completion could not be verified")
            streams[index].pop()
            stdout, stderr = ("\n".join(lines) for lines in streams)
            status = marker[len(expected):]
            if not re.fullmatch(r"(?:0|[1-9][0-9]{0,2})", status) or int(status) > 255:
                fail("rish command completion status is invalid")
            if status != "0":
                # The command's last error line says why (scripts print a plain reason before exiting).
                reasons = [line.strip() for line in safe(stderr or stdout).splitlines() if line.strip()]
                reason = reasons[-1][:500] if reasons else ""
                fail(f"{reason} (rish command failed with exit {status})" if reason else f"rish command failed with exit {status}")
        stderr = safe(stderr)
        if stderr and not redact:
            print(stderr, file=sys.stderr, end="" if stderr.endswith("\n") else "\n")
        return "\n".join(part for part in (safe(stdout).strip(), stderr.strip()) if part)


# A MOD id is its folder name and travels in the launcher's Termux arguments (comma-separated): one closed pattern.
# Keep it identical to setup.sh's mod_id_pattern and the launcher's ModCatalog.
MOD_ID = re.compile(r"[A-Za-z0-9][A-Za-z0-9._-]{0,63}")
MOD_LIST_HEADER = "cradle-mod-list 1"


def _mod_text(value: object, limit: int) -> str:
    text = value if isinstance(value, str) else ""
    text = " ".join("".join(ch if ch.isprintable() else " " for ch in text).split())
    return text[:limit]


# The builder files whose code decides what a MOD build writes into the game (setup.sh apply_mods runs them).
BUILDER_FILES = ("pgr_gm_bundle.py", "pgr_bundles.py")
FINGERPRINT_CHARS = 24
FINGERPRINT_CHUNK = 1 << 20


def _hash_file(digest, path: Path) -> None:
    with path.open("rb") as stream:
        while chunk := stream.read(FINGERPRINT_CHUNK):
            digest.update(chunk)


def folder_fingerprint(folder: Path) -> str | None:
    """What a MOD folder holds: a short hash over every file's relative path and bytes. None when it cannot be read."""
    digest = hashlib.sha256(b"cradle-mod-folder 1\0")
    try:
        files = sorted((path.relative_to(folder).as_posix(), path) for path in folder.rglob("*") if path.is_file())
        for name, path in files:
            digest.update(name.encode("utf-8", "surrogateescape") + b"\0")
            _hash_file(digest, path)
            digest.update(b"\0")
    except (OSError, ValueError):
        return None
    return digest.hexdigest()[:FINGERPRINT_CHARS]


def builder_fingerprint(builder: Path) -> str | None:
    """The builder scripts' code (BUILDER_FILES), hashed the same way; None when one is missing or unreadable."""
    digest = hashlib.sha256(b"cradle-mod-builder 1\0")
    try:
        for name in BUILDER_FILES:
            digest.update(name.encode("utf-8") + b"\0")
            _hash_file(digest, builder / name)
            digest.update(b"\0")
    except OSError:
        return None
    return digest.hexdigest()[:FINGERPRINT_CHARS]


def mod_list(bundled: Path | None, own: Path | None, builder: Path | None = None) -> str:
    """The MODs a player can choose, one per line: `mod<TAB>id<TAB>bundled|own<TAB>name<TAB>description`.

    Core MODs (`"core": true`) are always installed and not listed; folders starting with "_" are not MODs. A folder whose
    name or mod.json cannot be used is listed as `skip<TAB>name<TAB>reason`, so the launcher's log says why it is missing.
    A bundled MOD wins over a player's folder of the same name, as in the build (it is bound over it).

    What a build would be made of follows, so the launcher can tell when the MODs in the game are older than these files
    (after a server update, or when a player edits their own MOD): `fp<TAB>id<TAB>hash` for each listed MOD,
    `fp-core<TAB>hash` for the always-built core folder and `fp-builder<TAB>hash` for the builder (`builder`). A line is
    left out when its files cannot be read. Earlier launchers skip these lines.
    """
    found: dict[str, tuple[str, str, str]] = {}
    paths: dict[str, Path] = {}
    core: Path | None = None
    skipped: dict[str, str] = {}
    for source, root in (("own", own), ("bundled", bundled)):
        if root is None or not root.is_dir():
            continue
        for path in sorted(root.iterdir()):
            name = path.name
            if name.startswith("_") or not path.is_dir() or not (path / "mod.json").is_file():
                continue
            if not MOD_ID.fullmatch(name):
                skipped[name] = "name"
                continue
            try:
                metadata = json.loads((path / "mod.json").read_text(encoding="utf-8"))
                if not isinstance(metadata, dict):
                    raise ValueError("mod.json is not an object")
            except (OSError, ValueError, UnicodeError):
                skipped[name] = "mod.json"
                found.pop(name, None)
                continue
            skipped.pop(name, None)
            if name == "core":
                # The build always takes the folder named core (the bundled one wins), whatever its mod.json says.
                core = path
            if metadata.get("core") is True:
                found.pop(name, None)
                paths.pop(name, None)
                continue
            found[name] = (source, _mod_text(metadata.get("name"), 80) or name, _mod_text(metadata.get("description"), 240))
            paths[name] = path
    lines = [MOD_LIST_HEADER]
    lines.extend("\t".join(("mod", mod_id, *found[mod_id])) for mod_id in sorted(found))
    for mod_id in sorted(found):
        fingerprint = folder_fingerprint(paths[mod_id])
        if fingerprint:
            lines.append("\t".join(("fp", mod_id, fingerprint)))
    core_fingerprint = folder_fingerprint(core) if core is not None else None
    if core_fingerprint:
        lines.append("fp-core\t" + core_fingerprint)
    builder_hash = builder_fingerprint(builder) if builder is not None else None
    if builder_hash:
        lines.append("fp-builder\t" + builder_hash)
    lines.extend("\t".join(("skip", _mod_text(name, 80), reason)) for name, reason in sorted(skipped.items()))
    return "\n".join(lines) + "\n"


# The commands setup.sh runs under its MOD lock that may use clientcdn.SHARE (directly or through a preload or the classic lobby).
STAGE_USERS = ("install", "remove", "stage", "classic-lobby", "cdn-apply", "cdn-audit")


def clear_stale_stage() -> None:
    """Removes what earlier runs left in clientcdn.SHARE. Its only users run one at a time under setup.sh's MOD lock and
    remove their own folder when they end, so anything there now was left by a run that was killed (with Termux): a
    client-files download batch can be hundreds of MB. Never fails the command; links are removed, never followed."""
    import clientcdn

    try:
        entries = list(clientcdn.SHARE.iterdir())
    except OSError:
        return
    for entry in entries:
        try:
            if entry.is_dir() and not entry.is_symlink():
                shutil.rmtree(entry)
            else:
                entry.unlink()
            trace("stage", f"removed {entry.name}, left in {clientcdn.SHARE} by an earlier run that was stopped")
        except OSError as error:
            trace("stage", f"could not remove {entry.name}: {error.strerror or error}")


def connected_client(executable: str, verified: bool = False) -> RishClient:
    """The check costs a rish start (over a second): a caller that has just run one passes verified=True to skip it."""
    client = RishClient(executable)
    if not verified:
        client.connect()
    return client


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--rish", default=os.path.expanduser("~/.local/share/infinite-loop/rish/rish"))
    parser.add_argument("--verified", action="store_true", help="Shizuku answered a moment ago in this operation; do not check again")
    subcommands = parser.add_subparsers(dest="command", required=True)
    probe = subcommands.add_parser("probe")
    probe.add_argument("--package", required=True)
    stop = subcommands.add_parser("stop")
    stop.add_argument("--package", required=True)
    # Never closes the game: refuses while it runs (a MOD update the launcher starts by itself after a server update).
    stop.add_argument("--keep-running", action="store_true")
    install = subcommands.add_parser("install")
    install.add_argument("--package", required=True)
    install.add_argument("--bundle")
    install.add_argument("--classic-verified", action="store_true")
    # The detector reported the bundle as only inside the game app (discover --allow-in-package).
    install.add_argument("--in-package", action="store_true")
    remove = subcommands.add_parser("remove")
    remove.add_argument("--package", required=True)
    remove.add_argument("--bundle")
    remove.add_argument("--in-package", action="store_true")
    classic = subcommands.add_parser("classic-lobby")
    classic.add_argument("--package", required=True)
    stage = subcommands.add_parser("stage")
    stage.add_argument("--package", required=True)
    stage.add_argument("--bundle", required=True)
    stage.add_argument("--in-package", action="store_true")
    logcat = subcommands.add_parser("logcat")
    logcat.add_argument("--package", required=True)
    logcat.add_argument("--capture-id")
    cdn = subcommands.add_parser("cdn-apply")
    cdn.add_argument("package")
    cdn.add_argument("region")
    cdn.add_argument("version")
    cdn.add_argument("build")
    cdn.add_argument("matrix_sha")
    audit = subcommands.add_parser("cdn-audit")
    audit.add_argument("package")
    audit.add_argument("region")
    audit.add_argument("version")
    audit.add_argument("plan", nargs="?")
    audit.add_argument("selected", nargs="?")
    audit.add_argument("--missing-only", action="store_true")
    audit.add_argument("--close-game", action="store_true")
    subcommands.add_parser("ping")
    listing = subcommands.add_parser("mod-list")
    listing.add_argument("--bundled", type=Path)
    listing.add_argument("--own", type=Path)
    listing.add_argument("--builder", type=Path)
    discover_parser = subcommands.add_parser("discover")
    discover_parser.add_argument("--package", required=True)
    discover_parser.add_argument("--plain", action="store_true")
    # The caller can copy an original that is only inside the game app out of it: such a bundle is then printed as
    # `in-package <name>` (--plain) or with "inPackage": true, instead of failing.
    discover_parser.add_argument("--allow-in-package", action="store_true")
    args = parser.parse_args()

    if args.command == "mod-list":
        # Reads folders only: no Shizuku, and nothing it prints is a failure of the game's files.
        sys.stdout.write(mod_list(args.bundled, args.own, args.builder))
        return 0
    try:
        if args.command in STAGE_USERS:
            clear_stale_stage()
        if args.command == "ping":
            connected_client(args.rish)
            print(json.dumps({"ok": True}))
            return 0
        if args.command == "probe":
            output = connected_client(args.rish).run(probe_script(args.package))
            print(json.dumps({"ok": True, "package": args.package, "output": output}))
            return 0
        if args.command == "stop":
            script = stopped_script(args.package) + "exit 0" if args.keep_running else stop_package_script(args.package)
            connected_client(args.rish, args.verified).run(script, verify_exit=True, label="stop")
            print(json.dumps({"ok": True, "package": args.package, "stopped": True}))
            return 0
        if args.command == "install":
            if args.classic_verified and (args.package != CLASSIC_PACKAGE or not args.bundle):
                raise ValueError("Invalid classic lobby target")
            if args.in_package and not args.bundle:
                raise ValueError("An in-package install needs the bundle name")
            partner = connected_client(args.rish, args.verified)
            if args.bundle:
                compatible = preload_mod_source(partner, args.package, args.bundle)
                script = install_bundle_script(args.package, args.bundle, matrix_sha=compatible[1] if compatible else None,
                                               classic_verified=args.classic_verified, in_package=args.in_package)
            else:
                script = install_script(args.package)
            partner.run(script, verify_exit=True, label="install")
            print(json.dumps({"ok": True, "package": args.package, "bundle": args.bundle, "installed": True}))
            return 0
        if args.command == "remove":
            partner = connected_client(args.rish, args.verified)
            if args.bundle:
                # In-package: the folder has no file to put an original back into; only a MOD build with an absent marker
                # can be there, and remove_bundle_script removes it.
                compatible = None if args.in_package else preload_mod_source(partner, args.package, args.bundle)
                if compatible:
                    base, matrix = compatible
                    staged = stage_preload_mod_source(partner, args.package, base, matrix)
                    script = install_bundle_script(args.package, args.bundle, source=staged, matrix_sha=matrix)
                else:
                    script = remove_bundle_script(args.package, args.bundle, in_package=args.in_package)
            else:
                script = remove_script(args.package)
            try:
                partner.run(script, verify_exit=True, label="restore")
            except RuntimeError as error:
                if not args.bundle or args.in_package or compatible or RESTORE_FAILED not in str(error):
                    raise
                recover_lua(partner, args.package, args.bundle)
                import clientcdn
                clientcdn.recovery_phase("Restoring original Lua bundle")
                partner.run(script, verify_exit=True, label="restore")
            print(json.dumps({"ok": True, "package": args.package, "bundle": args.bundle, "installed": False}))
            return 0
        if args.command == "classic-lobby":
            if not PACKAGE.fullmatch(args.package):
                raise ValueError("Invalid game package name")
            partner = connected_client(args.rish, args.verified)
            print(json.dumps({"ok": True, "available": prepare_classic_lobby(partner, args.package)}))
            return 0
        if args.command == "stage":
            partner = connected_client(args.rish, args.verified)
            compatible = preload_mod_source(partner, args.package, args.bundle)
            if compatible:
                stage_preload_mod_source(partner, args.package, compatible[0], compatible[1])
            else:
                stage_with_recovery(partner, args.package, args.bundle, args.in_package)
            print(json.dumps({"ok": True, "package": args.package, "bundle": args.bundle, "staged": True}))
            return 0
        if args.command == "logcat":
            if args.capture_id is not None and not re.fullmatch(r"[0-9a-f]{32}", args.capture_id):
                raise ValueError("invalid capture id")
            output = connected_client(args.rish).run(logcat_script(args.package), redact=True, verify_exit=True,
                                                     label="logcat", exclusive=False)
            if not re.search(r"(?m)^=== (?:logcat pid [0-9]+|/sdcard/Android/data/[^\r\n]+) ===$", output):
                raise RuntimeError("No client logs available")
            target = Path(CLIENT_LOG) if args.capture_id is None else Path(CLIENT_LOG).with_name(f"client-{args.capture_id}.log")
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_text(redact_client_log(output) + "\n", encoding="utf-8")
            if args.capture_id is not None:
                prune_captures(target.parent, target)
            print(json.dumps({"ok": True, "package": args.package, "lines": output.count("\n") + 1}))
            return 0
        if args.command in ("cdn-apply", "cdn-audit"):
            import clientcdn

            if not PACKAGE.fullmatch(args.package) or args.region not in clientcdn.REGIONS:
                raise ValueError("Unsupported client region or package")
            canonical = clientcdn.REGIONS[args.region][0]
            if args.region == "cn":
                compatible = args.package in ("com.kurogame.haru.hero", "com.kurogame.haru.kuro")
            else:
                compatible = canonical.rsplit(".", 1)[1] == args.package.rsplit(".", 1)[1]
            if not compatible or not re.fullmatch(r"[0-9]{1,3}(\.[0-9]{1,3}){2}", args.version):
                raise ValueError("Invalid official CDN request")
            if args.command == "cdn-apply":
                if not re.fullmatch(r"[0-9]{1,10}", args.build) or not clientcdn.SHA1.fullmatch(args.matrix_sha):
                    raise ValueError("Invalid official CDN preload request")
            elif args.plan is not None and (args.missing_only or not re.fullmatch(r"[0-9a-f]{64}", args.plan)):
                raise ValueError("Invalid repair plan")
            elif args.close_game and args.plan is None:
                raise ValueError("Closing the game requires an explicit repair plan")
            elif args.selected is not None and not clientcdn.FILE.fullmatch(args.selected):
                raise ValueError("Invalid selected resource name")
            client = connected_client(args.rish)
            detector = Path(__file__).with_name("moddetect-aarch64")
            digest = hashlib.sha256(detector.read_bytes()).hexdigest()
            Path(DETECTOR_SHARED).parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(detector, DETECTOR_SHARED)
            client.run(f"set -eu; cp -f '{DETECTOR_SHARED}' '{DETECTOR_EXECUTABLE}'; "
                       f"test \"$(sha256sum '{DETECTOR_EXECUTABLE}' | cut -d ' ' -f1)\" = '{digest}'; "
                       f"chmod 0755 '{DETECTOR_EXECUTABLE}'", verify_exit=True)
            keys = clientcdn.installed_config_keys(client, args.package, args.region, args.version)
            if args.command == "cdn-apply":
                clientcdn.apply(client, DETECTOR_EXECUTABLE, args.package, args.region, args.version,
                                args.build, args.matrix_sha.lower(), keys=keys)
            else:
                clientcdn.audit(client, DETECTOR_EXECUTABLE, args.package, args.region, args.version, args.plan, args.selected, args.missing_only, args.close_game, keys=keys)
            return 0
        if args.command == "discover":
            detector = Path(__file__).with_name("moddetect-aarch64")
            if not detector.is_file():
                raise ValueError(f"MOD detector missing: {detector}")
            client = connected_client(args.rish, args.verified)
            expected_hash = publish_detector(detector, Path(DETECTOR_SHARED))
            bundle_name, in_package = discover_with_recovery(client, args.package,
                detector_script(args.package, expected_hash, args.allow_in_package), args.allow_in_package)
            if in_package:
                trace("discover", f"{bundle_name}: the original is only inside the game app; it is copied out of the app")
            if args.plain:
                print(IN_PACKAGE_PREFIX + bundle_name if in_package else bundle_name)
            else:
                result = {"ok": True, "package": args.package, "bundle": bundle_name}
                if args.allow_in_package:
                    result["inPackage"] = in_package
                print(json.dumps(result))
            return 0
    except ShizukuUnavailable as error:
        if args.command == "cdn-audit":
            print("CRADLE_AUDIT_SHIZUKU_UNAVAILABLE", flush=True)
        print(json.dumps({"ok": False, "unavailable": True, "error": str(error)}))
        return 1
    except (OSError, RuntimeError, ValueError) as error:
        print(json.dumps({"ok": False, "error": str(error)}))
        return 1
    return 1


if __name__ == "__main__":
    raise SystemExit(main())
