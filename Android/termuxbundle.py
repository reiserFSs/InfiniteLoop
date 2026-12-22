#!/usr/bin/env python3
"""Builds the Termux packages and the Ubuntu image that a first install would otherwise download, so setup.sh needs no network.

On a fresh Termux, setup.sh installs proot-distro, python and util-linux with `pkg install`, and proot-distro pulls the
Ubuntu 24.04 image from Docker Hub. Both reach the internet from the phone, which fails behind a broken mirror, a captive
portal, Docker Hub's pull limit or no connection at all. The release carries them instead:

    termuxbundle.py build --out DIR --image FILE   download the packages (with every dependency), add the image, index
    termuxbundle.py check --out DIR                offline: does every file still match MANIFEST.json?

FILE is the Ubuntu 24.04 ARM64 image as an OCI image-layout archive (`docker save`, gzip-compressed), the same image the
guest packages are resolved against. proot-distro 5 installs such an archive from a local path with no network.

What lands in DIR:
    *.deb               the Termux aarch64 packages, checked against the repository's index
    Packages, Release   a flat apt repository index, installed with `apt-get` from a file: source (no network)
    install-roots.txt   the package names setup.sh may need
    rootfs/ubuntu-24.04.oci.tar.gz          the Ubuntu image, with its SHA-256 beside it (.sha256) for setup.sh
    MANIFEST.json       versions and hashes

Integrity: the repository's InRelease lists the SHA-256 of the package index and the index lists each package's SHA-256;
the image's SHA-256 is recorded here and checked by setup.sh before it is installed. The whole release zip is checked again by the app before it is unpacked.
apt itself checks each .deb against the Packages file on the phone.
"""
import argparse
import hashlib
import io
import json
import lzma
import re
import sys
import tarfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from debbundle import BundleError, Index, download, fetch_bytes, file_sha256, parse_packages  # noqa: E402

TERMUX = "https://packages-cf.termux.dev/apt/termux-main/"
SUITE = "stable"
INDEX = "main/binary-aarch64/Packages"
ROOTS = ("proot-distro", "python", "util-linux")
IMAGE = "rootfs/ubuntu-24.04.oci.tar.gz"


def release_hashes(text):
    rows = {}
    in_hashes = False
    for line in text.splitlines():
        if not line.startswith((" ", "\t")):
            in_hashes = line.strip() == "SHA256:"
        elif in_hashes:
            digest, size, relative = line.split()
            rows[relative] = (digest, int(size))
    if not rows:
        raise BundleError("The Termux release lists no SHA-256 indexes")
    return rows


def load_index():
    hashes = release_hashes(fetch_bytes(f"{TERMUX}dists/{SUITE}/InRelease").decode("utf-8"))
    for path, unpack in ((INDEX + ".xz", lzma.decompress), (INDEX, lambda data: data)):
        if path not in hashes:
            continue
        digest, size = hashes[path]
        data = fetch_bytes(f"{TERMUX}dists/{SUITE}/{path}")
        if len(data) != size or hashlib.sha256(data).hexdigest() != digest:
            raise BundleError(f"{path} does not match the Termux release")
        return parse_packages(unpack(data).decode("utf-8"), TERMUX)
    raise BundleError("The Termux release does not list the aarch64 package index")


def closure(index, roots):
    """Every package the roots need, by name (Termux keeps one version of each, so versions are not compared)."""
    chosen = {}
    queue = list(roots)
    while queue:
        name = queue.pop()
        if name in chosen:
            continue
        package = index.best(name) or index.provider(name)
        if package is None:
            raise BundleError(f"Termux has no package for {name}")
        if package.name in chosen:
            continue
        chosen[package.name] = package
        for group in package.depends():
            if any(alternative[0] in chosen for alternative in group):
                continue
            for alternative in group:
                if index.best(alternative[0]) or index.provider(alternative[0]):
                    queue.append(alternative[0])
                    break
            else:
                raise BundleError(f"{package.name} needs {group[0][0]}, which Termux does not have")
    return chosen


def deb_member(path, suffix):
    """The bytes of the ar member of a .deb whose name starts with {suffix} (e.g. data.tar)."""
    with open(path, "rb") as deb:
        if deb.read(8) != b"!<arch>\n":
            raise BundleError(f"{path} is not a .deb")
        while True:
            header = deb.read(60)
            if len(header) < 60:
                raise BundleError(f"{path} has no {suffix} member")
            name = header[:16].decode().strip().rstrip("/")
            size = int(header[48:58])
            data = deb.read(size)
            if size % 2:
                deb.read(1)
            if name.startswith(suffix):
                return name, data


def installs_local_archives(proot_distro_deb):
    """Whether this proot-distro installs an OCI image-layout archive from a local path (proot-distro 5)."""
    name, data = deb_member(proot_distro_deb, "data.tar")
    with tarfile.open(fileobj=io.BytesIO(data), mode="r:*") as archive:
        for member in archive.getmembers():
            if member.isfile() and "/proot_distro/" in member.name and member.name.endswith(".py"):
                if b"oci-layout" in archive.extractfile(member).read():
                    return True
    return False


def oci_archive(path):
    """The architecture and layer count of an OCI image-layout archive, or BundleError."""
    with tarfile.open(path, mode="r:*") as archive:
        names = {member.name.lstrip("./"): member for member in archive.getmembers()}

        def read(name):
            member = names.get(name)
            if member is None or not member.isfile():
                raise BundleError(f"The Ubuntu image archive has no {name}")
            return archive.extractfile(member).read()

        read("oci-layout")
        index = json.loads(read("index.json"))
        manifests = index.get("manifests") or []
        if len(manifests) != 1:
            raise BundleError("The Ubuntu image archive must hold exactly one image")

        def blob(descriptor):
            algorithm, digest = descriptor["digest"].split(":", 1)
            if algorithm != "sha256" or not re.fullmatch(r"[0-9a-f]{64}", digest):
                raise BundleError("The Ubuntu image archive has an unexpected digest")
            content = read(f"blobs/sha256/{digest}")
            if hashlib.sha256(content).hexdigest() != digest:
                raise BundleError("The Ubuntu image archive is damaged")
            return json.loads(content)

        manifest = blob(manifests[0])
        if "manifests" in manifest:
            arm = [item for item in manifest["manifests"] if item.get("platform", {}).get("architecture") == "arm64"]
            if len(arm) != 1:
                raise BundleError("The Ubuntu image archive has no single ARM64 image")
            manifest = blob(arm[0])
        config = blob(manifest["config"])
        if config.get("architecture") != "arm64" or config.get("os") != "linux":
            raise BundleError("The Ubuntu image is not linux/arm64")
        return config["architecture"], len(manifest.get("layers") or [])


def build(out, image_source):
    out = Path(out)
    out.mkdir(parents=True, exist_ok=True)
    index = Index(load_index())
    packages = closure(index, ROOTS)
    files = {}
    stanzas = []
    for name in sorted(packages):
        package = packages[name]
        # An epoch puts ":" in Termux's file names, which shared storage, Windows and upload tools refuse; apt goes by
        # the Filename in the index, so the local name only has to be safe.
        file = download(package, out, Path(package.get("Filename")).name.replace(":", "_"))
        files[file] = {"package": name, "version": package.version, "sha256": package.get("SHA256")}
        raw = re.sub(r"(?m)^Filename:.*$", f"Filename: ./{file}", package.raw.strip())
        stanzas.append(raw)
    (out / "Packages").write_text("\n\n".join(stanzas) + "\n", encoding="utf-8")
    packages_hash = file_sha256(out / "Packages")
    (out / "Release").write_text(
        f"Suite: infinite-loop\nSHA256:\n {packages_hash} {(out / 'Packages').stat().st_size} Packages\n", encoding="utf-8")
    (out / "install-roots.txt").write_text(" ".join(ROOTS) + "\n", encoding="utf-8")

    proot_distro = next(file for file, item in files.items() if item["package"] == "proot-distro")
    if not installs_local_archives(out / proot_distro):
        raise BundleError("The bundled proot-distro cannot install an image from a local archive")
    oci_archive(image_source)
    image = out / IMAGE
    image.parent.mkdir(exist_ok=True)
    if Path(image_source).resolve() != image.resolve():
        image.write_bytes(Path(image_source).read_bytes())
    digest = file_sha256(image)
    image.with_name(image.name + ".sha256").write_text(f"{digest}  {image.name}\n", encoding="utf-8")
    manifest = {"repository": TERMUX, "roots": list(ROOTS), "packages": files,
                "rootfs": {"file": IMAGE, "sha256": digest}}
    (out / "MANIFEST.json").write_text(json.dumps(manifest, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    total = sum(path.stat().st_size for path in out.rglob("*") if path.is_file())
    print(f"termux bundle: {len(files)} packages + Ubuntu image, {total / 1e6:.1f} MB")


def check(out):
    out = Path(out)
    manifest = json.loads((out / "MANIFEST.json").read_text(encoding="utf-8"))
    names = {item["package"] for item in manifest["packages"].values()}
    missing = [root for root in manifest["roots"] if root not in names]
    if missing:
        raise BundleError(f"Termux bundle lacks {', '.join(missing)}")
    expected = dict((file, item["sha256"]) for file, item in manifest["packages"].items())
    expected[manifest["rootfs"]["file"]] = manifest["rootfs"]["sha256"]
    for file, digest in expected.items():
        path = out / file
        if not path.is_file() or file_sha256(path) != digest:
            raise BundleError(f"Termux bundle file {file} is missing or damaged")
    sidecar = out / (manifest["rootfs"]["file"] + ".sha256")
    if not sidecar.is_file() or sidecar.read_text(encoding="utf-8").split()[0] != manifest["rootfs"]["sha256"]:
        raise BundleError("Termux bundle image checksum file is missing or wrong")
    if any(":" in file for file in manifest["packages"]):
        raise BundleError("Termux bundle file names must not contain ':'")
    listed = set(re.findall(r"(?m)^Filename: \./(\S+)$", (out / "Packages").read_text(encoding="utf-8")))
    if listed != set(manifest["packages"]):
        raise BundleError("Termux bundle index does not match its packages")


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("command", choices=("build", "check"))
    parser.add_argument("--out", required=True)
    parser.add_argument("--image", help="the Ubuntu 24.04 ARM64 image as an OCI image-layout archive (build only)")
    args = parser.parse_args(argv)
    if args.command == "build" and not args.image:
        parser.error("build needs --image")
    try:
        if args.command == "build":
            build(args.out, args.image)
        else:
            check(args.out)
    except BundleError as error:
        print(f"error: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
