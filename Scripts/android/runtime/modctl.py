#!/usr/bin/env python3
from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import shlex
import shutil
import subprocess
import sys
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


def install_bundle_script(package_name: str, bundle_name: str) -> str:
    source = f"{BUNDLE_STAGING}/{bundle_name}"
    target = bundle_target(package_name, bundle_name)
    temporary = target + ".ascnet-tmp"
    rollback = target + ".ascnet-rollback"
    root = f"/sdcard/Android/data/{package_name}/files/document/matrix"
    cache = f"/sdcard/Download/InfiniteLoop/moddetect-{package_name}.txt"
    return (
        "set -eu; " + stopped_script(package_name)
        + f"test -f '{source}'; "
        f"test -f '{target}'; "
        f"test -x '{DETECTOR_EXECUTABLE}'; "
        f"rm -f '{temporary}' '{rollback}'; "
        f"cp -f '{source}' '{temporary}'; "
        f"'{DETECTOR_EXECUTABLE}' --verify '{temporary}'; "
        f"cp -p '{target}' '{rollback}'; "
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
    bundle_target(package_name, bundle_name)
    root = f"/sdcard/Android/data/{package_name}/files/document/matrix"
    return (
        "set -eu; " + stopped_script(package_name)
        + f"'{DETECTOR_EXECUTABLE}' --restore-backup '{root}' '{bundle_name}'"
    )


CLIENT_LOG = "/sdcard/Download/InfiniteLoop/client.log"


def logcat_script(package_name: str) -> str:
    package = shlex.quote(package_name)
    return (
        f"pid=$(pidof {package} | cut -d' ' -f1); "
        "if [ -n \"$pid\" ]; then logcat -d -v threadtime --pid=\"$pid\" -t 5000; "
        "else echo 'Game process not found' >&2; exit 1; fi"
    )


class RishClient:
    def __init__(self, executable: str):
        self.executable = executable

    def run(self, script: str) -> str:
        env = os.environ.copy()
        env["RISH_APPLICATION_ID"] = "com.termux"
        try:
            result = subprocess.run(
                [self.executable, "-c", script],
                check=False,
                capture_output=True,
                text=True,
                env=env,
                timeout=300,
            )
        except subprocess.TimeoutExpired as error:
            raise RuntimeError(f"rish timed out after {error.timeout}s; stdout: {error.stdout!r}; stderr: {error.stderr!r}") from error
        if result.stderr:
            print(result.stderr, file=sys.stderr, end="")
        if result.returncode != 0:
            details = [f"rish exit {result.returncode}"]
            if result.stdout.strip():
                details.append("stdout:\n" + result.stdout.strip())
            if result.stderr.strip():
                details.append("stderr:\n" + result.stderr.strip())
            raise RuntimeError("\n".join(details))
        return "\n".join(part for part in (result.stdout.strip(), result.stderr.strip()) if part)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--rish", default=os.path.expanduser("~/.local/share/infinite-loop/rish/rish"))
    subcommands = parser.add_subparsers(dest="command", required=True)
    probe = subcommands.add_parser("probe")
    probe.add_argument("--package", required=True)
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
    discover = subcommands.add_parser("discover")
    discover.add_argument("--package", required=True)
    discover.add_argument("--plain", action="store_true")
    args = parser.parse_args()

    try:
        if args.command == "probe":
            output = RishClient(args.rish).run(probe_script(args.package))
            print(json.dumps({"ok": True, "package": args.package, "output": output}))
            return 0
        if args.command == "install":
            script = install_bundle_script(args.package, args.bundle) if args.bundle else install_script(args.package)
            RishClient(args.rish).run(script)
            print(json.dumps({"ok": True, "package": args.package, "bundle": args.bundle, "installed": True}))
            return 0
        if args.command == "remove":
            script = remove_bundle_script(args.package, args.bundle) if args.bundle else remove_script(args.package)
            RishClient(args.rish).run(script)
            print(json.dumps({"ok": True, "package": args.package, "bundle": args.bundle, "installed": False}))
            return 0
        if args.command == "stage":
            RishClient(args.rish).run(stage_bundle_script(args.package, args.bundle))
            print(json.dumps({"ok": True, "package": args.package, "bundle": args.bundle, "staged": True}))
            return 0
        if args.command == "logcat":
            output = RishClient(args.rish).run(logcat_script(args.package))
            Path(CLIENT_LOG).parent.mkdir(parents=True, exist_ok=True)
            Path(CLIENT_LOG).write_text(output + "\n", encoding="utf-8")
            print(json.dumps({"ok": True, "package": args.package, "lines": output.count("\n") + 1}))
            return 0
        if args.command == "discover":
            detector = Path(__file__).with_name("moddetect-aarch64")
            if not detector.is_file():
                raise ValueError(f"MOD detector missing: {detector}")
            expected_hash = hashlib.sha256(detector.read_bytes()).hexdigest()
            Path(DETECTOR_SHARED).parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(detector, DETECTOR_SHARED)
            bundle_name = detected_bundle(RishClient(args.rish).run(detector_script(args.package, expected_hash)))
            if args.plain:
                print(bundle_name)
            else:
                print(json.dumps({"ok": True, "package": args.package, "bundle": bundle_name}))
            return 0
    except (OSError, RuntimeError, ValueError) as error:
        print(json.dumps({"ok": False, "error": str(error)}))
        return 1
    return 1


if __name__ == "__main__":
    raise SystemExit(main())
