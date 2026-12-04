#!/usr/bin/env python3
"""Builds, locks and checks the Python wheelhouse that ships inside the Android release.

The phone installs the server's Python runtime with `pip install --no-index --find-links <wheels> --require-hashes`, so
nothing is downloaded on the device. The wheelhouse targets what the proot guest runs: Ubuntu 24.04, ARM64, CPython 3.12.

    wheelhouse.py build   --pins runtime/requirements.txt --wheels DIR --lock FILE
    wheelhouse.py verify  --wheels DIR --lock FILE
    wheelhouse.py native  --wheels DIR --lock FILE        (only on Linux ARM64 + CPython 3.12: a real install)

`build` fetches every pinned project that is not in DIR yet (wheels only; a project that ships only a source archive is
built here, which must give a pure-Python wheel unless this host is the target), writes the lock from the files that are
really in DIR, then runs `verify`. The lock therefore always matches what is bundled.
"""
import argparse
import hashlib
import os
import platform
import re
import subprocess
import sys
import tempfile
from pathlib import Path

PYTHON = "3.12"
GLIBC_MINORS = range(17, 40)  # Ubuntu 24.04 has glibc 2.39; every manylinux_2_<=39 wheel runs there.
PLATFORMS = ["linux_aarch64", "manylinux2014_aarch64", *(f"manylinux_2_{minor}_aarch64" for minor in GLIBC_MINORS)]
TARGET = ["--python-version", PYTHON, "--implementation", "cp", "--abi", "cp312", "--abi", "abi3", "--abi", "none"]


class WheelhouseError(Exception):
    pass


def normalize(name):
    return re.sub(r"[-_.]+", "-", name).lower()


def read_pins(path):
    """Returns {normalized name: (name as written, version)} from `name==version` lines."""
    pins = {}
    for number, raw in enumerate(Path(path).read_text(encoding="utf-8").splitlines(), 1):
        line = raw.split("#", 1)[0].strip()
        if not line:
            continue
        match = re.fullmatch(r"([A-Za-z0-9][A-Za-z0-9._-]*)==([A-Za-z0-9._+!-]+)", line)
        if not match:
            raise WheelhouseError(f"{path}:{number}: expected 'name==version', got {raw!r}")
        key = normalize(match.group(1))
        if key in pins:
            raise WheelhouseError(f"{path}:{number}: {match.group(1)} is pinned twice")
        pins[key] = (match.group(1), match.group(2))
    return pins


def wheel_identity(path):
    """(normalized name, version, platform tag) from a wheel file name."""
    parts = Path(path).name[: -len(".whl")].split("-")
    if len(parts) < 5:
        raise WheelhouseError(f"{Path(path).name} is not a wheel file name")
    return normalize(parts[0]), parts[1], parts[-1]


def wheels_in(directory):
    found = {}
    for path in sorted(Path(directory).glob("*.whl")):
        name, version, _ = wheel_identity(path)
        found.setdefault(name, []).append((version, path))
    return found


def sha256(path):
    digest = hashlib.sha256()
    with open(path, "rb") as source:
        for block in iter(lambda: source.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


def is_target_host():
    return sys.platform == "linux" and platform.machine() in ("aarch64", "arm64") and sys.version_info[:2] == (3, 12)


def pip(*arguments, check=True):
    command = [sys.executable, "-m", "pip", "--disable-pip-version-check", "--no-input", *arguments]
    result = subprocess.run(command, capture_output=True, text=True, encoding="utf-8", errors="replace")
    if check and result.returncode != 0:
        raise WheelhouseError(f"{' '.join(command[3:6])} failed:\n{result.stdout}\n{result.stderr}".strip())
    return result


def platform_flags():
    flags = []
    for tag in PLATFORMS:
        flags += ["--platform", tag]
    return flags + TARGET


def fetch(name, version, destination):
    """Gets one wheel into destination; builds it from source when PyPI has no wheel for the target."""
    spec = f"{name}=={version}"
    with tempfile.TemporaryDirectory() as scratch:
        result = pip("download", "--no-deps", "--only-binary=:all:", *platform_flags(), "-d", scratch, spec, check=False)
        if result.returncode != 0:
            pip("wheel", "--no-deps", "--no-binary", ":all:", "-w", scratch, spec)
            for built in Path(scratch).glob("*.whl"):
                if not built.name.endswith("-none-any.whl") and not is_target_host():
                    raise WheelhouseError(
                        f"{spec} has no wheel for Linux ARM64 / Python {PYTHON} and building it here would not give "
                        "one. Build the wheelhouse on the ARM64 runner (see android-release.yml).")
        produced = list(Path(scratch).glob("*.whl"))
        if len(produced) != 1:
            raise WheelhouseError(f"{spec}: expected one wheel, got {[p.name for p in produced]}")
        target = Path(destination) / produced[0].name
        target.write_bytes(produced[0].read_bytes())
        return target


def write_lock(pins, wheels, lock):
    """Writes the lock from the wheel files in `wheels`; every pin needs exactly one wheel and no wheel may be extra."""
    found = wheels_in(wheels)
    problems = []
    for key, (name, version) in pins.items():
        candidates = found.get(key, [])
        if not candidates:
            problems.append(f"{name}=={version}: no wheel in {wheels}")
        elif len(candidates) > 1:
            problems.append(f"{name}: more than one wheel ({', '.join(p.name for _, p in candidates)})")
        elif candidates[0][0] != version:
            problems.append(f"{name}: pinned {version} but the wheel is {candidates[0][1].name}")
    for key in found:
        if key not in pins:
            problems.append(f"{found[key][0][1].name}: not in the pins (stale file?)")
    if problems:
        raise WheelhouseError("\n".join(problems))
    lines = ["# CPython 3.12 on Linux ARM64 (Ubuntu 24.04). Generated by wheelhouse.py from the wheels in wheels/.",
             "# Install with: pip install --no-index --find-links wheels --require-hashes -r requirements.lock"]
    for key in sorted(pins):
        name, version = pins[key]
        wheel = found[key][0][1]
        lines.append(f"{name}=={version} --hash=sha256:{sha256(wheel)}")
    Path(lock).write_text("\n".join(lines) + "\n", encoding="utf-8", newline="\n")


def build(pins_path, wheels, lock):
    pins = read_pins(pins_path)
    Path(wheels).mkdir(parents=True, exist_ok=True)
    have = wheels_in(wheels)
    for key, (name, version) in pins.items():
        if any(v == version for v, _ in have.get(key, [])):
            continue
        print(f"fetching {name}=={version}", flush=True)
        fetch(name, version, wheels)
    write_lock(pins, wheels, lock)
    verify(wheels, lock)


TARGET_ENVIRONMENT = {
    "os_name": "posix", "sys_platform": "linux", "platform_system": "Linux", "platform_machine": "aarch64",
    "platform_python_implementation": "CPython", "implementation_name": "cpython", "python_version": PYTHON,
    "python_full_version": PYTHON + ".0", "platform_release": "", "platform_version": "", "extra": "",
}


def markers():
    try:
        from packaging import markers, requirements
    except ImportError:  # pip carries its own copy
        from pip._vendor.packaging import markers, requirements
    return markers, requirements


def requirements_of(wheel):
    """Requires-Dist lines of a wheel that apply on the target (markers are judged for Linux ARM64, not this host)."""
    import email
    import zipfile
    _, requirements = markers()
    with zipfile.ZipFile(wheel) as archive:
        name = next((n for n in archive.namelist() if n.endswith(".dist-info/METADATA")), None)
        if name is None:
            raise WheelhouseError(f"{Path(wheel).name} has no METADATA")
        metadata = email.message_from_bytes(archive.read(name))
    for line in metadata.get_all("Requires-Dist") or []:
        requirement = requirements.Requirement(line)
        if requirement.marker is None or requirement.marker.evaluate(TARGET_ENVIRONMENT):
            yield requirement


def check_closure(wheels):
    """Every dependency a wheel needs on the target must itself be in the wheelhouse, at an allowed version."""
    found = wheels_in(wheels)
    problems = []
    for key, entries in found.items():
        version, wheel = entries[0]
        for requirement in requirements_of(wheel):
            dependency = normalize(requirement.name)
            if dependency not in found:
                problems.append(f"{wheel.name} needs {requirement}, which is not in the wheelhouse")
            elif not requirement.specifier.contains(found[dependency][0][0], prereleases=True):
                problems.append(f"{wheel.name} needs {requirement} but the wheelhouse has {found[dependency][0][1].name}")
    if problems:
        raise WheelhouseError(chr(10).join(problems))


def verify(wheels, lock):
    """The lock must be satisfiable from the wheels alone: no network, hashes match, tags fit the target, deps present."""
    check_closure(wheels)
    pip("install", "--dry-run", "--ignore-installed", "--no-deps", "--no-index", "--find-links", str(wheels),
        "--require-hashes", "--only-binary=:all:", "--target", tempfile.mkdtemp(prefix="wheelhouse-check-"),
        *platform_flags(), "-r", str(lock))


def native(wheels, lock):
    """A real install into a fresh venv, the same steps the phone runs, then the checks setup.sh makes."""
    if not is_target_host():
        raise WheelhouseError("native needs Linux ARM64 and CPython 3.12.")
    with tempfile.TemporaryDirectory() as scratch:
        venv = Path(scratch) / "venv"
        subprocess.run([sys.executable, "-m", "venv", str(venv)], check=True)
        python = str(venv / "bin" / "python")
        subprocess.run([python, "-m", "pip", "--disable-pip-version-check", "install", "--no-index", "--find-links",
                        str(wheels), "--require-hashes", "-r", str(lock)], check=True)
        subprocess.run([python, "-m", "pip", "check"], check=True)
        subprocess.run([python, "-c", "import Crypto, UnityPy, mitmproxy"], check=True)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest="command", required=True)
    for command in ("build", "verify", "native"):
        p = sub.add_parser(command)
        p.add_argument("--wheels", required=True)
        p.add_argument("--lock", required=True)
        if command == "build":
            p.add_argument("--pins", required=True)
    args = parser.parse_args(argv)
    try:
        if args.command == "build":
            build(args.pins, args.wheels, args.lock)
        elif args.command == "verify":
            verify(args.wheels, args.lock)
        else:
            native(args.wheels, args.lock)
    except WheelhouseError as error:
        print(f"wheelhouse: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
