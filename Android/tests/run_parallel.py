"""Runs every Android/tests module in its own process, several at a time, and fails if any of them fails.

Same tests as ``python -m unittest discover -s Android/tests`` (each module is discovered on its own, from the
same folder), but the slow script tests no longer wait for each other.

    python Android/tests/run_parallel.py [--jobs N] [-v]
"""

from __future__ import annotations

import argparse
import concurrent.futures
import os
import re
import subprocess
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
SUMMARY = re.compile(r"^Ran (\d+) tests? in ", re.MULTILINE)


def run_module(path: Path, verbose: bool) -> tuple[str, int, int, float, str]:
    start = time.monotonic()
    command = [sys.executable, "-m", "unittest", "discover", "-s", str(HERE), "-t", str(HERE), "-p", path.name]
    if verbose:
        command.append("-v")
    result = subprocess.run(command, cwd=Path.cwd(), stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    match = SUMMARY.search(result.stdout)
    ran = int(match.group(1)) if match else 0
    return path.stem, result.returncode, ran, time.monotonic() - start, result.stdout


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--jobs", type=int, default=os.cpu_count() or 2)
    parser.add_argument("-v", "--verbose", action="store_true")
    args = parser.parse_args()

    modules = sorted(HERE.glob("test*.py"))
    started = time.monotonic()
    with concurrent.futures.ThreadPoolExecutor(max_workers=max(1, args.jobs)) as pool:
        results = list(pool.map(lambda path: run_module(path, args.verbose), modules))

    github = bool(os.environ.get("GITHUB_ACTIONS"))
    failed = []
    for name, code, _, _, output in results:
        if github:
            print(f"::group::{name}")
        else:
            print(f"=== {name}")
        print(output, end="" if output.endswith("\n") else "\n")
        if github:
            print("::endgroup::")
        if code != 0:
            failed.append(name)

    total = sum(ran for _, _, ran, _, _ in results)
    print(f"--- {len(modules)} modules, {total} tests, {args.jobs} at a time, {time.monotonic() - started:.1f}s")
    for name, code, ran, seconds, _ in sorted(results, key=lambda r: -r[3]):
        print(f"{name:40} rc={code} tests={ran} {seconds:.1f}s")
    if failed:
        print("failed: " + ", ".join(failed), file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
