#!/usr/bin/env python3
from __future__ import annotations

import argparse
import json
import os
import subprocess


PACKAGES = {
    "com.kurogame.punishing.grayraven.en",
    "com.herogame.gplay.punishing.grayraven.jp",
    "com.kurogame.punishing.grayraven.tw",
    "com.kurogame.punishing.grayraven.kr",
    "com.kurogame.haru.kuro",
}
STAGING = "/sdcard/Download/InfiniteLoop/mod-staging/Lua/Matrix"


def target_root(package_name: str) -> str:
    if package_name not in PACKAGES:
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
        f"rm -rf '{backup}'; "
        f"if [ -d '{root}' ]; then mv '{root}' '{backup}'; fi; "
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


class RishClient:
    def __init__(self, executable: str):
        self.executable = executable

    def run(self, script: str) -> str:
        env = os.environ.copy()
        env["RISH_APPLICATION_ID"] = "com.termux"
        result = subprocess.run(
            [self.executable, "-c", script],
            check=False,
            capture_output=True,
            text=True,
            env=env,
        )
        if result.returncode != 0:
            raise RuntimeError(result.stderr.strip() or f"rish exited with {result.returncode}")
        return result.stdout.strip()


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--rish", default=os.path.expanduser("~/.local/share/infinite-loop/rish/rish"))
    subcommands = parser.add_subparsers(dest="command", required=True)
    probe = subcommands.add_parser("probe")
    probe.add_argument("--package", required=True)
    install = subcommands.add_parser("install")
    install.add_argument("--package", required=True)
    remove = subcommands.add_parser("remove")
    remove.add_argument("--package", required=True)
    args = parser.parse_args()

    try:
        if args.command == "probe":
            output = RishClient(args.rish).run(probe_script(args.package))
            print(json.dumps({"ok": True, "package": args.package, "output": output}))
            return 0
        if args.command == "install":
            RishClient(args.rish).run(install_script(args.package))
            print(json.dumps({"ok": True, "package": args.package, "installed": True}))
            return 0
        if args.command == "remove":
            RishClient(args.rish).run(remove_script(args.package))
            print(json.dumps({"ok": True, "package": args.package, "installed": False}))
            return 0
    except (OSError, RuntimeError, ValueError) as error:
        print(json.dumps({"ok": False, "error": str(error)}))
        return 1
    return 1


if __name__ == "__main__":
    raise SystemExit(main())
