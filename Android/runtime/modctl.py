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
import subprocess
import sys
import time
from pathlib import Path


# Full match only: the package id is interpolated into shell commands (including rm -rf), so it must stay a
# closed pattern. Keep it identical to launcher ClientPackages.java and relay.py.
PACKAGE = re.compile(
    r"com\.(?:kurogame|herogame)\.(?:gplay\.)?(?:punishing\.grayraven\.(?:en|jp|tw|kr)|haru\.(?:kuro|hero))"
)
STAGING = "/sdcard/Download/InfiniteLoop/mod-staging/Lua/Matrix"
BUNDLE_STAGING = "/sdcard/Download/InfiniteLoop/mod-staging/bundles"
SOURCE_STAGING = "/sdcard/Download/InfiniteLoop/mod-staging/source"
DETECTOR_SHARED = "/sdcard/Download/InfiniteLoop/moddetect-aarch64"
DETECTOR_EXECUTABLE = "/data/local/tmp/infinite-loop-moddetect"
PGR_RUNNING = "PGR_RUNNING"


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
    return (
        "set -eu; "
        f"test -d '{STAGING}'; "
        f"if [ ! -d '{backup}' ] && [ -d '{root}' ]; then mv '{root}' '{backup}'; else rm -rf '{root}'; fi; "
        f"mkdir -p '{root}'; "
        f"cp -R '{STAGING}/.' '{root}/'"
    )


def remove_script(package_name: str) -> str:
    root = target_root(package_name)
    backup = root + ".ascnet-backup"
    return (
        "set -eu; "
        f"rm -rf '{root}'; "
        f"if [ -d '{backup}' ]; then mv '{backup}' '{root}'; fi"
    )


def bundle_target(package_name: str, bundle_name: str) -> str:
    if not PACKAGE.fullmatch(package_name):
        raise ValueError(f"unsupported package: {package_name}")
    if not re.fullmatch(r"[0-9a-f]{16}\.uab", bundle_name):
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
        'i=0; while [ "$i" -lt 20 ]; do '
        f"if ! pidof '{package_name}' >/dev/null 2>&1; then exit 0; fi; "
        "sleep 0.1; i=$((i + 1)); "
        "done; "
        "echo 'Close PGR before changing MODs.' >&2; exit 20; fi"
    )


def detector_script(package_name: str, expected_hash: str) -> str:
    if not PACKAGE.fullmatch(package_name):
        raise ValueError(f"unsupported package: {package_name}")
    if not re.fullmatch(r"[0-9a-f]{64}", expected_hash):
        raise ValueError("invalid detector SHA-256")
    root = f"/sdcard/Android/data/{package_name}/files/document/matrix"
    cache = f"/sdcard/Download/InfiniteLoop/moddetect-{package_name}.txt"
    # rish does not reliably pass the exit code or stderr back, so the running game is reported on stdout.
    return (
        "set -eu; "
        + f"if pidof '{package_name}' >/dev/null 2>&1; then echo '{PGR_RUNNING}'; exit 0; fi; "
        + f"test -f '{DETECTOR_SHARED}'; "
        + f"cp -f '{DETECTOR_SHARED}' '{DETECTOR_EXECUTABLE}'; "
        + "if ! command -v sha256sum >/dev/null 2>&1; then echo 'DETECTOR_ERROR: sha256sum unavailable'; exit 1; fi; "
        + f"actual=$(sha256sum '{DETECTOR_EXECUTABLE}') || {{ echo 'DETECTOR_ERROR: sha256sum failed'; exit 1; }}; "
        + f"if [ \"${{actual%% *}}\" != '{expected_hash}' ]; then echo 'DETECTOR_ERROR: detector SHA-256 mismatch'; exit 1; fi; "
        + f"chmod 0755 '{DETECTOR_EXECUTABLE}'; "
        + f"'{DETECTOR_EXECUTABLE}' '{root}' '{cache}'"
    )


def detected_bundle(output: str) -> str:
    for line in output.splitlines():
        if line.startswith("DETECTOR_ERROR: "):
            raise RuntimeError(line)
    if PGR_RUNNING in output.splitlines():
        raise RuntimeError("Close PGR before changing MODs.")
    matches = [
        line.strip()
        for line in output.splitlines()
        if re.fullmatch(r"[0-9a-f]{16}\.uab", line.strip())
    ]
    if len(matches) != 1:
        raise ValueError(f"invalid detector output: {output.strip()!r}")
    return matches[0]


def recover_bundle_script(target: str, root: str, cache: str, bundle_name: str) -> str:
    rollback = target + ".ascnet-rollback"
    rollback_temp = rollback + ".tmp"
    temporary = target + ".ascnet-tmp"
    return (
        f"rm -f '{rollback_temp}' '{temporary}'; "
        f"if [ -e '{rollback}' ] || [ -L '{rollback}' ]; then "
        f"'{DETECTOR_EXECUTABLE}' --record '{root}' '{cache}' '{bundle_name}'; "
        f"if [ -f '{rollback}' ] && [ ! -L '{rollback}' ] && cmp -s '{target}' '{rollback}'; then "
        f"rm -f '{rollback}'; else "
        f"i=0; while [ -e '{rollback}.ascnet-preserved.'$i ] || [ -L '{rollback}.ascnet-preserved.'$i ]; do i=$((i + 1)); done; "
        f"mv '{rollback}' '{rollback}.ascnet-preserved.'$i; fi; fi; "
    )


def install_bundle_script(package_name: str, bundle_name: str) -> str:
    source = f"{BUNDLE_STAGING}/{bundle_name}"
    target = bundle_target(package_name, bundle_name)
    temporary = target + ".ascnet-tmp"
    rollback = target + ".ascnet-rollback"
    rollback_temp = rollback + ".tmp"
    root = f"/sdcard/Android/data/{package_name}/files/document/matrix"
    cache = f"/sdcard/Download/InfiniteLoop/moddetect-{package_name}.txt"
    return (
        "set -eu; " + stopped_script(package_name)
        + f"test -f '{source}'; "
        f"test -f '{target}'; "
        f"test -x '{DETECTOR_EXECUTABLE}'; "
        + recover_bundle_script(target, root, cache, bundle_name)
        + f"cp -f '{source}' '{temporary}'; "
        f"'{DETECTOR_EXECUTABLE}' --verify '{temporary}'; "
        f"cp -p '{target}' '{rollback_temp}'; "
        f"cmp -s '{target}' '{rollback_temp}'; "
        f"mv '{rollback_temp}' '{rollback}'; "
        f"trap \"code=\\$?; rm -f '{temporary}'; "
        f"if [ \\$code -ne 0 ] && [ -f '{rollback}' ]; then mv -f '{rollback}' '{target}'; "
        f"else rm -f '{rollback}'; fi; exit \\$code\" EXIT; "
        f"'{DETECTOR_EXECUTABLE}' --prepare-backup '{root}' '{bundle_name}'; "
        f"mv -f '{temporary}' '{target}'; "
        f"'{DETECTOR_EXECUTABLE}' --record '{root}' '{cache}' '{bundle_name}'; "
        f"rm -f '{rollback}'; trap - EXIT"
    )


def stage_bundle_script(package_name: str, bundle_name: str) -> str:
    target = bundle_target(package_name, bundle_name)
    staged = f"{SOURCE_STAGING}/{bundle_name}"
    root = f"/sdcard/Android/data/{package_name}/files/document/matrix"
    return (
        "set -eu; " + stopped_script(package_name)
        + f"test -f '{target}'; "
        f"mkdir -p '{SOURCE_STAGING}'; "
        f"'{DETECTOR_EXECUTABLE}' --stage-original '{root}' '{bundle_name}' '{staged}'"
    )


def remove_bundle_script(package_name: str, bundle_name: str) -> str:
    target = bundle_target(package_name, bundle_name)
    root = f"/sdcard/Android/data/{package_name}/files/document/matrix"
    cache = f"/sdcard/Download/InfiniteLoop/moddetect-{package_name}.txt"
    return (
        "set -eu; " + stopped_script(package_name)
        + recover_bundle_script(target, root, cache, bundle_name)
        + f"'{DETECTOR_EXECUTABLE}' --restore-backup '{root}' '{bundle_name}'"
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
    return (
        "safe_tail() { limit=$1; captured=$(tail -c \"$((limit + 1))\" || exit 1; printf '.'); "
        "[ \"$?\" -eq 0 ] || return 1; captured=${captured%.}; "
        "if [ \"$(printf '%s' \"$captured\" | wc -c)\" -gt \"$limit\" ]; then "
        "captured=$(printf '%s' \"$captured\" | tail -c \"$limit\" | awk 'NR == 1 {next} !seen && "
        "($0 ~ /^[[:space:]]*[0-9][0-9]-[0-9][0-9] [0-9][0-9]:[0-9][0-9]:[0-9][0-9][.][0-9]+[[:space:]]+[0-9]+[[:space:]]+[0-9]+[[:space:]]+[VDIWEF][[:space:]]+[^:]+:/ "
        "|| $0 ~ /^[[:space:]]*\\[[0-9][0-9]:[0-9][0-9]:[0-9][0-9]([.][0-9]+)?\\]\\[(DEBUG|INFO|WARN|ERROR|TRACE|FATAL)\\]/) {seen=1} seen {print}'); fi; "
        "printf '%s' \"$captured\"; }; "
        f"root={root}; package={package}; found=0; "
        "pids=$(for name in \"$package\" \"$package:WebView\" \"$package:KrIndependent\"; do pidof \"$name\" 2>/dev/null; done | tr ' ' '\\n' | awk '/^[0-9]+$/ && !seen[$0]++'); "
        "if [ -n \"$pids\" ]; then for pid in $pids; do "
        "captured=$(logcat -d -v threadtime --pid=\"$pid\" -t 20000 | awk -v pid=\"$pid\" '$3 == pid' | safe_tail 2097152); "
        "if [ -n \"$captured\" ]; then printf '\\n=== logcat pid %s ===\\n%s\\n' \"$pid\" \"$captured\"; found=1; "
        "else echo 'logcat unavailable or empty' >&2; fi; done; "
        "else echo 'Game process not found' >&2; fi; "
        "files=$(ls -1t \"$root/PGR/log/\"*.log \"$root/log/\"*.log 2>/dev/null | "
        "{ count=0; while IFS= read -r file; do "
        "case \"$file\" in \"$root/PGR/log/\"*|\"$root/log/\"*) ;; *) continue;; esac; "
        "[ -f \"$file\" ] && [ ! -L \"$file\" ] || continue; "
        "data=$(safe_tail 262144 < \"$file\") || { echo 'file unreadable' >&2; continue; }; "
        "if [ -z \"$data\" ]; then [ ! -s \"$file\" ] || echo 'No complete log record after truncation' >&2; continue; fi; "
        "count=$((count + 1)); printf '\\n=== %s ===\\n%s\\n' \"$file\" \"$data\"; "
        "[ \"$count\" -lt 8 ] || break; "
        "done; }); "
        "if [ -n \"$files\" ]; then printf '%s\\n' \"$files\"; found=1; fi; "
        "[ \"$found\" = 1 ] || { echo 'No client logs available' >&2; exit 1; }"
    )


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
    if "Server is not running" in output:
        return "Shizuku is not running; open Shizuku and start it"
    if re.search(r"(?i)permission|not authorized|denied|securityexception", output):
        return "Termux is not allowed in Shizuku; authorize Termux in the Shizuku app"
    return "Shizuku did not answer"


class RishClient:
    def __init__(self, executable: str):
        self.executable = executable

    def connect(self, attempts: int = 3, delay: float = 1.5) -> None:
        """Checks that rish reaches Shizuku (`id` must report the shell user) before any real command is sent.

        Only this check is retried, never a command that changes something: a failure here happens before anything ran.
        """
        env = os.environ.copy()
        env["RISH_APPLICATION_ID"] = "com.termux"
        reason = "Shizuku did not answer"
        for attempt in range(attempts):
            try:
                result = subprocess.run([self.executable, "-c", "id"], check=False, capture_output=True, text=True, encoding="utf-8", errors="replace", env=env, timeout=20)
            except subprocess.TimeoutExpired:
                reason = "Shizuku did not answer in time"
            except OSError as error:
                raise ShizukuUnavailable(f"rish cannot run: {error.strerror or error}") from None
            else:
                stdout = result.stdout or ""
                if result.returncode == 0 and re.search(r"\buid=(?:0|2000)\(", stdout):
                    return
                reason = shizuku_reason(stdout + "\n" + (result.stderr or ""))
            if attempt + 1 < attempts:
                time.sleep(delay)
        raise ShizukuUnavailable(reason)

    def run(self, script: str, redact: bool = False, verify_exit: bool = False) -> str:
        env = os.environ.copy()
        env["RISH_APPLICATION_ID"] = "com.termux"
        nonce = secrets.token_hex(16) if verify_exit else None
        if nonce:
            script = f"sh -c {shlex.quote(script)}; status=$?; printf '\\n__ASCNET_EXIT_{nonce}__:%s\\n' \"$status\""
        def safe(value: str | bytes | None) -> str:
            value = value.decode("utf-8", errors="replace") if isinstance(value, bytes) else value or ""
            return redact_client_log(value) if redact else value
        try:
            result = subprocess.run(
                [self.executable, "-c", script],
                check=False,
                capture_output=True,
                text=True,
                encoding="utf-8",
                errors="replace",
                env=env,
                timeout=300,
            )
        except subprocess.TimeoutExpired as error:
            raise RuntimeError(f"rish timed out after {error.timeout}s; stdout: {safe(error.stdout)!r}; stderr: {safe(error.stderr)!r}") from None
        stdout, stderr = result.stdout or "", result.stderr or ""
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
                fail(f"rish command failed with exit {status}")
        stderr = safe(stderr)
        if stderr and not redact:
            print(stderr, file=sys.stderr, end="" if stderr.endswith("\n") else "\n")
        return "\n".join(part for part in (safe(stdout).strip(), stderr.strip()) if part)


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
    install = subcommands.add_parser("install")
    install.add_argument("--package", required=True)
    install.add_argument("--bundle")
    remove = subcommands.add_parser("remove")
    remove.add_argument("--package", required=True)
    remove.add_argument("--bundle")
    stage = subcommands.add_parser("stage")
    stage.add_argument("--package", required=True)
    stage.add_argument("--bundle", required=True)
    logcat = subcommands.add_parser("logcat")
    logcat.add_argument("--package", required=True)
    logcat.add_argument("--capture-id")
    subcommands.add_parser("ping")
    discover = subcommands.add_parser("discover")
    discover.add_argument("--package", required=True)
    discover.add_argument("--plain", action="store_true")
    args = parser.parse_args()

    try:
        if args.command == "ping":
            connected_client(args.rish)
            print(json.dumps({"ok": True}))
            return 0
        if args.command == "probe":
            output = connected_client(args.rish).run(probe_script(args.package))
            print(json.dumps({"ok": True, "package": args.package, "output": output}))
            return 0
        if args.command == "stop":
            connected_client(args.rish, args.verified).run(stop_package_script(args.package), verify_exit=True)
            print(json.dumps({"ok": True, "package": args.package, "stopped": True}))
            return 0
        if args.command == "install":
            script = install_bundle_script(args.package, args.bundle) if args.bundle else install_script(args.package)
            connected_client(args.rish, args.verified).run(script, verify_exit=True)
            print(json.dumps({"ok": True, "package": args.package, "bundle": args.bundle, "installed": True}))
            return 0
        if args.command == "remove":
            script = remove_bundle_script(args.package, args.bundle) if args.bundle else remove_script(args.package)
            connected_client(args.rish, args.verified).run(script, verify_exit=True)
            print(json.dumps({"ok": True, "package": args.package, "bundle": args.bundle, "installed": False}))
            return 0
        if args.command == "stage":
            connected_client(args.rish, args.verified).run(stage_bundle_script(args.package, args.bundle), verify_exit=True)
            print(json.dumps({"ok": True, "package": args.package, "bundle": args.bundle, "staged": True}))
            return 0
        if args.command == "logcat":
            if args.capture_id is not None and not re.fullmatch(r"[0-9a-f]{32}", args.capture_id):
                raise ValueError("invalid capture id")
            output = connected_client(args.rish).run(logcat_script(args.package), redact=True, verify_exit=True)
            if not re.search(r"(?m)^=== (?:logcat pid [0-9]+|/sdcard/Android/data/[^\r\n]+) ===$", output):
                raise RuntimeError("No client logs available")
            target = Path(CLIENT_LOG) if args.capture_id is None else Path(CLIENT_LOG).with_name(f"client-{args.capture_id}.log")
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_text(redact_client_log(output) + "\n", encoding="utf-8")
            if args.capture_id is not None:
                prune_captures(target.parent, target)
            print(json.dumps({"ok": True, "package": args.package, "lines": output.count("\n") + 1}))
            return 0
        if args.command == "discover":
            detector = Path(__file__).with_name("moddetect-aarch64")
            if not detector.is_file():
                raise ValueError(f"MOD detector missing: {detector}")
            expected_hash = hashlib.sha256(detector.read_bytes()).hexdigest()
            Path(DETECTOR_SHARED).parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(detector, DETECTOR_SHARED)
            bundle_name = detected_bundle(connected_client(args.rish, args.verified).run(detector_script(args.package, expected_hash)))
            if args.plain:
                print(bundle_name)
            else:
                print(json.dumps({"ok": True, "package": args.package, "bundle": bundle_name}))
            return 0
    except ShizukuUnavailable as error:
        print(json.dumps({"ok": False, "unavailable": True, "error": str(error)}))
        return 1
    except (OSError, RuntimeError, ValueError) as error:
        print(json.dumps({"ok": False, "error": str(error)}))
        return 1
    return 1


if __name__ == "__main__":
    raise SystemExit(main())
