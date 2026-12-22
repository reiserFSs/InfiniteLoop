#!/usr/bin/env python3
"""Builds the offline package set the proot guest installs from, so the phone needs no network inside the guest.

The guest is Ubuntu 24.04 ARM64 (proot-distro's `ubuntu:24.04`). The server needs its .NET runtime, Python 3.12 with venv
and MongoDB's libraries. Instead of `apt-get install` over the network (which fails wherever the guest cannot resolve
names), the release carries those packages and the guest installs them from a local apt repository.

    debbundle.py build --out DIR          download the packages and write the repository index
    debbundle.py check --out DIR          offline: is the set complete for a minimal Ubuntu 24.04 ARM64 root file system?

What lands in DIR:
    *.deb               the packages (and mongodb-org-server, which the guest only unpacks)
    Packages, Release   a flat apt repository index for the packages the guest installs
    install-roots.txt   the package names to give `apt-get install`
    MANIFEST.json       versions, hashes, and the minimal base the set was resolved against

"Minimal base" is what `debootstrap --variant=minbase` gives: Essential and Priority: required packages plus apt, with the
versions of the plain `noble` pocket. A dependency the base already meets is not bundled, unless the bundled package needs a
newer version than the base certainly has; then the updated package is bundled too.
"""
import argparse
import gzip
import hashlib
import json
import lzma
import os
import re
import sys
import subprocess
import tempfile
import time
import urllib.request
from pathlib import Path

UBUNTU = "https://ports.ubuntu.com/ubuntu-ports/"
MONGODB = "https://repo.mongodb.org/apt/ubuntu/"
SUITES = ("noble", "noble-updates", "noble-security")
COMPONENTS = ("main", "universe", "restricted", "multiverse")
MONGODB_SUITE = "jammy/mongodb-org/7.0"
MONGODB_INDEX = "multiverse/binary-arm64/Packages.gz"
MONGODB_KEY = "https://pgp.mongodb.com/server-7.0.asc"
MONGODB_FINGERPRINT = "E58830201F7DD82CD808AA84160D26BB1785BA38"
UBUNTU_KEYRING = Path(os.environ.get("ASCNET_UBUNTU_KEYRING", "/usr/share/keyrings/ubuntu-archive-keyring.gpg"))
ROOTS = ("aspnetcore-runtime-8.0", "python3", "python3-venv")
MONGODB_SERVER = "mongodb-org-server"
ARCH = "arm64"


class BundleError(Exception):
    pass


# --- Debian versions -------------------------------------------------------------------------------------------------

def _order(char):
    if char == "~":
        return -1
    return ord(char) if char.isalpha() else ord(char) + 256


def _compare_part(a, b):
    while a or b:
        ia = 0
        while ia < len(a) and not a[ia].isdigit():
            ia += 1
        ib = 0
        while ib < len(b) and not b[ib].isdigit():
            ib += 1
        for k in range(max(ia, ib)):
            ca = _order(a[k]) if k < ia else 0
            cb = _order(b[k]) if k < ib else 0
            if ca != cb:
                return -1 if ca < cb else 1
        a, b = a[ia:], b[ib:]
        ia = 0
        while ia < len(a) and a[ia].isdigit():
            ia += 1
        ib = 0
        while ib < len(b) and b[ib].isdigit():
            ib += 1
        na, nb = int(a[:ia] or 0), int(b[:ib] or 0)
        if na != nb:
            return -1 if na < nb else 1
        a, b = a[ia:], b[ib:]
    return 0


def _split_version(version):
    epoch, _, rest = version.rpartition(":") if ":" in version else ("0", "", version)
    upstream, _, revision = rest.rpartition("-") if "-" in rest else (rest, "", "")
    return int(epoch or 0), upstream, revision


def compare_versions(a, b):
    ea, ua, ra = _split_version(a)
    eb, ub, rb = _split_version(b)
    if ea != eb:
        return -1 if ea < eb else 1
    return _compare_part(ua, ub) or _compare_part(ra, rb)


def version_ok(version, operator, wanted):
    if operator is None:
        return True
    order = compare_versions(version, wanted)
    return {"<<": order < 0, "<": order < 0, "<=": order <= 0, "=": order == 0, ">=": order >= 0,
            ">>": order > 0, ">": order > 0}[operator]


# --- Package indexes -------------------------------------------------------------------------------------------------

class Package:
    def __init__(self, raw, source):
        self.raw = raw
        self.source = source
        self.fields = {}
        key = None
        for line in raw.splitlines():
            if line[:1] in (" ", "\t"):
                if key:
                    self.fields[key] += "\n" + line
            elif ":" in line:
                key, _, value = line.partition(":")
                self.fields[key] = value.strip()
        self.name = self.fields["Package"]
        self.version = self.fields["Version"]

    def get(self, key, default=""):
        return self.fields.get(key, default)

    def depends(self):
        return parse_depends(", ".join(filter(None, (self.get("Pre-Depends"), self.get("Depends")))))

    def provides(self):
        result = []
        for item in self.get("Provides").split(","):
            match = re.fullmatch(r"\s*([^\s(:]+)(?::\S+)?\s*(?:\(=\s*([^)\s]+)\))?\s*", item)
            if match:
                result.append((match.group(1), match.group(2)))
        return result


def parse_depends(text):
    """[[ (name, operator, version), ... one OR group ], ...]"""
    groups = []
    for chunk in text.split(","):
        chunk = re.sub(r"\[[^\]]*\]|(?<![<])<(?![<=])!?[A-Za-z0-9][A-Za-z0-9+.-]*(?:\s+!?[A-Za-z0-9][A-Za-z0-9+.-]*)*\s*>(?![=>])", "", chunk).strip()
        if not chunk:
            continue
        group = []
        for alternative in chunk.split("|"):
            match = re.fullmatch(r"\s*([^\s(:]+)(?::\S+)?\s*(?:\(\s*(<<|<=|=|>=|>>|<|>)\s*([^)\s]+)\s*\))?\s*", alternative)
            if not match:
                raise BundleError(f"cannot read dependency {alternative!r}")
            group.append((match.group(1), match.group(2), match.group(3)))
        groups.append(group)
    return groups


def parse_packages(text, source):
    return [Package(block, source) for block in re.split(r"\n\s*\n", text.strip()) if block.strip()]


class Index:
    def __init__(self, packages):
        self.by_name = {}
        self.providers = {}
        for package in packages:
            self.by_name.setdefault(package.name, []).append(package)
            for name, version in package.provides():
                self.providers.setdefault(name, []).append((package, version))

    def best(self, name, operator=None, wanted=None):
        candidates = [p for p in self.by_name.get(name, []) if version_ok(p.version, operator, wanted)]
        return max(candidates, key=lambda p: _key(p.version), default=None)

    def provider(self, name, operator=None, wanted=None, prefer=()):
        options = [p for p, version in self.providers.get(name, [])
                   if operator is None or (version is not None and version_ok(version, operator, wanted))]
        if not options:
            return None
        for package in options:
            if package.name in prefer:
                return package
        newest = {}
        for package in options:
            if package.name not in newest or compare_versions(package.version, newest[package.name].version) > 0:
                newest[package.name] = package
        return newest[sorted(newest)[0]]


class _key:
    def __init__(self, version):
        self.version = version

    def __lt__(self, other):
        return compare_versions(self.version, other.version) < 0


class State:
    """What is installed or will be: name -> version, plus what each package provides."""

    def __init__(self):
        self.versions = {}
        self.provides = {}

    def add(self, name, version, provides):
        self.versions[name] = version
        for provided, provided_version in provides:
            self.provides.setdefault(provided, []).append((name, provided_version))

    def satisfies(self, name, operator, wanted):
        version = self.versions.get(name)
        if version is not None and version_ok(version, operator, wanted):
            return True
        return any(operator is None or (v is not None and version_ok(v, operator, wanted))
                   for _, v in self.provides.get(name, []))


def resolve(index, roots, base, extra_groups=()):
    """Packages (name -> Package) needed on top of `base` (a State) so that roots and extra_groups can be installed."""
    chosen = {}
    state = State()
    for name, version in base.versions.items():
        state.versions[name] = version
    for name, entries in base.provides.items():
        state.provides[name] = list(entries)
    queue = []
    constraints = {}

    def pick(group):
        if len(group) == 1 and group[0][0] in index.by_name:
            name, operator, wanted = group[0]
            requirements = constraints.setdefault(name, set())
            requirements.add((operator, wanted))
            candidates = [package for package in index.by_name[name]
                          if all(version_ok(package.version, *constraint) for constraint in requirements)]
            if not candidates:
                raise BundleError(f"no version of {name} satisfies all dependency constraints")
            current = state.versions.get(name)
            if current is None or not all(version_ok(current, *constraint) for constraint in requirements):
                return max(candidates, key=lambda package: _key(package.version))
            return None
        if any(state.satisfies(*alternative) for alternative in group):
            return None
        for name, operator, wanted in group:
            package = index.best(name, operator, wanted) or index.provider(name, operator, wanted, prefer=tuple(chosen))
            if package is not None:
                return package
        raise BundleError("nothing provides " + " | ".join(a[0] + (f" ({a[1]} {a[2]})" if a[1] else "") for a in group))

    def take(package):
        if chosen.get(package.name) is package:
            return
        chosen[package.name] = package
        state.versions[package.name] = package.version
        for name, providers in state.provides.items():
            state.provides[name] = [(owner, version) for owner, version in providers if owner != package.name]
        state.add(package.name, package.version, package.provides())
        queue.append(package)

    for root in roots:
        package = index.best(root)
        if package is None:
            raise BundleError(f"{root} is not in the Ubuntu 24.04 ARM64 archive")
        take(package)
    for group in extra_groups:
        package = pick(group)
        if package is not None:
            take(package)
    while queue:
        selected = queue.pop()
        if chosen.get(selected.name) is not selected:
            continue
        for group in selected.depends():
            package = pick(group)
            if package is not None:
                take(package)
    return chosen


def minimal_base(release):
    """Essential + Priority: required packages plus apt, and everything they need, at the plain `noble` versions."""
    roots = [p.name for packages in release.by_name.values() for p in packages
             if p.get("Essential") == "yes" or p.get("Priority") == "required"]
    roots.append("apt")
    chosen = resolve(release, sorted(set(roots)), State())
    base = State()
    for package in chosen.values():
        base.add(package.name, package.version, package.provides())
    return base


# --- Download --------------------------------------------------------------------------------------------------------

def fetch_bytes(url, attempts=3):
    for attempt in range(attempts):
        try:
            with urllib.request.urlopen(urllib.request.Request(url, headers={"User-Agent": "infinite-loop-release"}), timeout=60) as response:
                return response.read()
        except Exception as error:  # noqa: BLE001 - report the last one
            if attempt == attempts - 1:
                raise BundleError(f"download failed: {url}: {error}") from error
            time.sleep(2 * (attempt + 1))


def gpg(*args):
    try:
        return subprocess.run(["gpg", "--batch", *map(str, args)], check=True, capture_output=True).stdout
    except (OSError, subprocess.CalledProcessError) as error:
        raise BundleError("OpenPGP repository verification failed") from error


def signed_release(base_url, suite, mongo=False):
    with tempfile.TemporaryDirectory(prefix="android-deb-signatures-") as directory:
        home = Path(directory)
        signed = home / "InRelease"
        verified = home / "Release"
        signed.write_bytes(fetch_bytes(f"{base_url}dists/{suite}/InRelease"))
        if mongo:
            key = home / "mongo.asc"
            key.write_bytes(fetch_bytes(MONGODB_KEY))
            fields = gpg("--homedir", home, "--with-colons", "--show-keys", key).decode().splitlines()
            fingerprints = [field.split(":")[9] for field in fields if field.startswith("fpr:")]
            if fingerprints != [MONGODB_FINGERPRINT]:
                raise BundleError("MongoDB repository key fingerprint does not match")
            keyring = home / "mongo.gpg"
            gpg("--homedir", home, "--output", keyring, "--dearmor", key)
            key_args = ("--no-default-keyring", "--keyring", keyring)
        else:
            if not UBUNTU_KEYRING.is_file():
                raise BundleError("Ubuntu archive keyring is required to build the offline DEB bundle")
            key_args = ("--no-default-keyring", "--keyring", UBUNTU_KEYRING.resolve())
        gpg("--homedir", home, *key_args, "--output", verified, "--decrypt", signed)
        rows = []
        in_hashes = False
        for line in verified.read_text(encoding="utf-8").splitlines():
            if not line.startswith((" ", "\t")):
                in_hashes = line == "SHA256:"
            elif in_hashes:
                digest, size, relative = line.split()
                rows.append((relative, (digest, int(size))))
        if not rows:
            raise BundleError(f"The signed {suite} release contains no SHA-256 indexes")
        return dict(rows)


def load_index(base_url, suite, path, hashes):
    if path not in hashes:
        raise BundleError(f"The signed {suite} release does not list {path}")
    digest, size = hashes[path]
    data = fetch_bytes(f"{base_url}dists/{suite}/{path}")
    if len(data) != size or hashlib.sha256(data).hexdigest() != digest:
        raise BundleError(f"{suite}/{path} does not match the signed repository index")
    return (gzip.decompress(data) if path.endswith(".gz") else lzma.decompress(data)).decode("utf-8")


def load_ubuntu():
    release = []
    everything = []
    for suite in SUITES:
        hashes = signed_release(UBUNTU, suite)
        for component in COMPONENTS:
            text = load_index(UBUNTU, suite, f"{component}/binary-{ARCH}/Packages.xz", hashes)
            packages = parse_packages(text, UBUNTU)
            everything += packages
            if suite == "noble":
                release += packages
    return Index(release), Index(everything)


def file_sha256(path):
    digest = hashlib.sha256()
    with open(path, "rb") as source:
        for block in iter(lambda: source.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


def download(package, out, name=None):
    name = name or Path(package.get("Filename")).name
    target = Path(out) / name
    if not (target.exists() and file_sha256(target) == package.get("SHA256")):
        target.write_bytes(fetch_bytes(package.source + package.get("Filename")))
    if target.stat().st_size != int(package.get("Size")) or file_sha256(target) != package.get("SHA256"):
        target.unlink(missing_ok=True)
        raise BundleError(f"{name} does not match the archive's size and SHA-256")
    return name


# --- Build and check -------------------------------------------------------------------------------------------------

def build(out):
    out = Path(out)
    out.mkdir(parents=True, exist_ok=True)
    release, everything = load_ubuntu()
    base = minimal_base(release)
    mongo_hashes = signed_release(MONGODB, MONGODB_SUITE, mongo=True)
    mongodb = Index(parse_packages(load_index(MONGODB, MONGODB_SUITE, MONGODB_INDEX, mongo_hashes), MONGODB))
    server = mongodb.best(MONGODB_SERVER)
    if server is None or not server.version.startswith("7.0."):
        raise BundleError("MongoDB 7.0 server package not found")
    # The server package is only unpacked on the phone; what it links against is installed like the other packages.
    chosen = resolve(everything, ROOTS, base, extra_groups=server.depends())
    for stale in out.glob("*.deb"):
        stale.unlink()
    manifest = {"base": [], "packages": [], "mongodb": None}
    base_provides = {}
    for provided, entries in base.provides.items():
        for owner, version in entries:
            base_provides.setdefault(owner, []).append([provided, version])
    manifest["base"] = [{"name": n, "version": v, "provides": base_provides.get(n, [])}
                        for n, v in sorted(base.versions.items())]
    stanzas = []
    for name in sorted(chosen):
        package = chosen[name]
        filename = download(package, out)
        manifest["packages"].append({"name": name, "version": package.version, "file": filename,
                                     "sha256": package.get("SHA256"), "depends": package.get("Pre-Depends") + (", " if package.get("Pre-Depends") and package.get("Depends") else "") + package.get("Depends"),
                                     "provides": package.get("Provides")})
        stanza = re.sub(r"(?m)^Filename:.*$", f"Filename: ./{filename}", package.raw.strip())
        stanzas.append(stanza)
    server_file = download(server, out)
    manifest["mongodb"] = {"file": server_file, "sha256": server.get("SHA256"), "version": server.version}
    (out / "Packages").write_text("\n\n".join(stanzas) + "\n", encoding="utf-8", newline="\n")
    packages_hash = file_sha256(out / "Packages")
    (out / "Release").write_text(
        f"Origin: infinite-loop\nLabel: infinite-loop\nSuite: local\nCodename: local\nArchitectures: {ARCH}\nSHA256:\n"
        f" {packages_hash} {(out / 'Packages').stat().st_size} Packages\n", encoding="utf-8", newline="\n")
    roots = list(ROOTS)
    for group in server.depends():
        for name, operator, wanted in group:
            if name in chosen:
                roots.append(name)
                break
            provider = next((c for c in chosen.values() if any(p == name for p, _ in c.provides())), None)
            if provider is not None:
                roots.append(provider.name)
                break
    (out / "install-roots.txt").write_text(" ".join(dict.fromkeys(roots)) + "\n", encoding="utf-8", newline="\n")
    manifest["roots"] = list(dict.fromkeys(roots))
    (out / "MANIFEST.json").write_text(json.dumps(manifest, indent=1) + "\n", encoding="utf-8", newline="\n")
    check(out)
    total = sum(f.stat().st_size for f in out.iterdir() if f.is_file())
    print(f"{len(chosen)} packages + {MONGODB_SERVER}, {total / 1048576:.1f} MiB")


def check(out):
    """Offline: every file is intact and every dependency is met by the bundle or the minimal base."""
    out = Path(out)
    manifest = json.loads((out / "MANIFEST.json").read_text(encoding="utf-8"))
    problems = []
    state = State()
    for entry in manifest["base"]:
        state.add(entry["name"], entry["version"], [tuple(p) for p in entry["provides"]])
    bundled = {}
    for entry in manifest["packages"]:
        path = out / entry["file"]
        if not path.is_file() or file_sha256(path) != entry["sha256"]:
            problems.append(f"{entry['file']} is missing or does not match its hash")
        bundled[entry["name"]] = entry
        provides = Package(f"Package: x\nVersion: 0\nProvides: {entry['provides']}\n", "").provides()
        state.add(entry["name"], entry["version"], provides)
    mongodb = manifest["mongodb"]
    if not (out / mongodb["file"]).is_file() or file_sha256(out / mongodb["file"]) != mongodb["sha256"]:
        problems.append(f"{mongodb['file']} is missing or does not match its hash")
    for entry in manifest["packages"]:
        for group in parse_depends(entry["depends"]):
            if not any(state.satisfies(*alternative) for alternative in group):
                problems.append(f"{entry['name']} needs {' | '.join(a[0] for a in group)}, which the set does not provide")
    index_text = (out / "Packages").read_text(encoding="utf-8")
    listed = {p.name for p in parse_packages(index_text, "")}
    if listed != set(bundled):
        problems.append("Packages does not list exactly the bundled packages")
    for root in manifest["roots"]:
        if root not in bundled and root not in state.versions:
            problems.append(f"install root {root} is not in the set")
    if problems:
        raise BundleError("\n".join(problems))


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("command", choices=("build", "check"))
    parser.add_argument("--out", required=True)
    args = parser.parse_args(argv)
    try:
        (build if args.command == "build" else check)(args.out)
    except BundleError as error:
        print(f"debbundle: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
