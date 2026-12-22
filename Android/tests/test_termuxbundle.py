import hashlib
import io
import json
import sys
import tarfile
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import termuxbundle  # noqa: E402
from debbundle import BundleError, Index, parse_packages  # noqa: E402

INDEX = """Package: python
Version: 3.12.8
Depends: libandroid-support, libffi | libffi-static, openssl (>= 3)
Filename: pool/main/p/python/python.deb

Package: libandroid-support
Version: 29
Filename: pool/a.deb

Package: libffi
Version: 3.4
Filename: pool/b.deb

Package: openssl
Version: 3.3
Depends: ca-certificates
Filename: pool/c.deb

Package: ca-certificates
Version: 1
Filename: pool/d.deb
"""


def add(tar, name, content):
    info = tarfile.TarInfo(name)
    info.size = len(content)
    tar.addfile(info, io.BytesIO(content))


def write_oci(path, architecture):
    layer = b"layer"
    config = json.dumps({"architecture": architecture, "os": "linux"}).encode()
    manifest = json.dumps({"config": {"digest": "sha256:" + hashlib.sha256(config).hexdigest()},
                           "layers": [{"digest": "sha256:" + hashlib.sha256(layer).hexdigest()}]}).encode()
    index = json.dumps({"manifests": [{"digest": "sha256:" + hashlib.sha256(manifest).hexdigest()}]}).encode()
    with tarfile.open(path, "w:gz") as tar:
        add(tar, "oci-layout", b'{"imageLayoutVersion": "1.0.0"}')
        add(tar, "index.json", index)
        for blob in (layer, config, manifest):
            add(tar, "blobs/sha256/" + hashlib.sha256(blob).hexdigest(), blob)


class TermuxBundleTests(unittest.TestCase):
    def test_closure_takes_every_dependency_and_the_first_available_alternative(self):
        chosen = termuxbundle.closure(Index(parse_packages(INDEX, termuxbundle.TERMUX)), ["python"])
        self.assertEqual(sorted(chosen), ["ca-certificates", "libandroid-support", "libffi", "openssl", "python"])
        with self.assertRaises(BundleError):
            termuxbundle.closure(Index(parse_packages(INDEX, termuxbundle.TERMUX)), ["nonexistent"])

    def test_the_image_must_be_one_linux_arm64_oci_image(self):
        with tempfile.TemporaryDirectory() as directory:
            for architecture, valid in (("arm64", True), ("amd64", False)):
                archive = Path(directory) / f"{architecture}.oci.tar.gz"
                write_oci(archive, architecture)
                if valid:
                    self.assertEqual(("arm64", 1), termuxbundle.oci_archive(archive))
                else:
                    with self.assertRaises(BundleError):
                        termuxbundle.oci_archive(archive)
            plain = Path(directory) / "rootfs.tar.gz"
            with tarfile.open(plain, "w:gz") as tar:
                add(tar, "etc/os-release", b"ID=ubuntu\n")
            with self.assertRaises(BundleError):
                termuxbundle.oci_archive(plain)

    def test_check_finds_a_damaged_file(self):
        with tempfile.TemporaryDirectory() as directory:
            out = Path(directory)
            (out / "rootfs").mkdir()
            (out / "python.deb").write_bytes(b"deb")
            (out / "rootfs/ubuntu.tar.xz").write_bytes(b"image")
            (out / "rootfs/ubuntu.tar.xz.sha256").write_text(hashlib.sha256(b"image").hexdigest() + "  ubuntu.tar.xz\n")
            (out / "Packages").write_text("Package: python\nFilename: ./python.deb\n", encoding="utf-8")
            manifest = {"roots": ["python"],
                        "packages": {"python.deb": {"package": "python", "version": "1", "sha256": hashlib.sha256(b"deb").hexdigest()}},
                        "rootfs": {"file": "rootfs/ubuntu.tar.xz", "sha256": hashlib.sha256(b"image").hexdigest()}}
            (out / "MANIFEST.json").write_text(json.dumps(manifest), encoding="utf-8")
            termuxbundle.check(out)
            (out / "rootfs/ubuntu.tar.xz").write_bytes(b"other")
            with self.assertRaises(BundleError):
                termuxbundle.check(out)


if __name__ == "__main__":
    unittest.main()
