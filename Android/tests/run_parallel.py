"""Runs every Android/tests module in its own process, several at a time, and fails if any of them fails.

Same tests as ``python -m unittest discover -s Android/tests`` (each module is discovered on its own, from the
same folder), but the slow script tests no longer wait for each other. The slowest modules are shared out over
several processes.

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
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
SUMMARY = re.compile(r"^Ran (\d+) tests? in ", re.MULTILINE)
# Modules whose tests each work in a temporary folder of their own, and how many processes share them.
SHARES = {"test_update_runtime": 4, "test_distribution": 4, "test_mod_apply_safety": 2}


def test_ids(suite: unittest.TestSuite) -> list[str]:
    return [name for item in suite for name in (test_ids(item) if isinstance(item, unittest.TestSuite) else [item.id()])]


def jobs_for(path: Path) -> list[tuple[str, list[str], int | None]]:
    """What to run for a module: (name, unittest arguments, how many tests that must be, when known)."""
    shares = SHARES.get(path.stem, 1)
    whole = [(path.stem, ["discover", "-s", str(HERE), "-t", str(HERE), "-p", path.name], None)]
    if shares == 1:
        return whole
    names = test_ids(unittest.defaultTestLoader.loadTestsFromName(path.stem))
    if any(not name.startswith(f"{path.stem}.") for name in names):
        return whole  # The module does not load: discovery says why.
    parts = [names[index::shares] for index in range(shares)]
    return [(f"{path.stem} {index + 1}/{shares}", part, len(part)) for index, part in enumerate(parts) if part]


def run_job(job: tuple[str, list[str], int | None], verbose: bool) -> tuple[str, int, int, float, str]:
    name, arguments, expected = job
    start = time.monotonic()
    command = [sys.executable, "-m", "unittest", *(["-v"] if verbose else []), *arguments]
    if arguments[0] == "discover" and verbose:
        command = [sys.executable, "-m", "unittest", *arguments, "-v"]
    environment = dict(os.environ, PYTHONPATH=os.pathsep.join(filter(None, [str(HERE), os.environ.get("PYTHONPATH")])))
    result = subprocess.run(command, cwd=Path.cwd(), env=environment, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    match = SUMMARY.search(result.stdout)
    ran = int(match.group(1)) if match else 0
    code = result.returncode
    if expected is not None and ran != expected and code == 0:
        code, result.stdout = 1, result.stdout + f"ran {ran} tests instead of {expected}\n"
    return name, code, ran, time.monotonic() - start, result.stdout


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--jobs", type=int, default=os.cpu_count() or 2)
    parser.add_argument("-v", "--verbose", action="store_true")
    args = parser.parse_args()

    modules = sorted(HERE.glob("test*.py"))
    sys.path.insert(0, str(HERE))
    # The shared modules are the longest ones, so their shares start first.
    jobs = sorted((job for path in modules for job in jobs_for(path)), key=lambda job: job[2] is None)
    started = time.monotonic()
    with concurrent.futures.ThreadPoolExecutor(max_workers=max(1, args.jobs)) as pool:
        results = list(pool.map(lambda job: run_job(job, args.verbose), jobs))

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
