import gzip
import hashlib
import importlib.util
import json
import subprocess
import sys
import tarfile
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

ANDROID = Path(__file__).resolve().parents[1]


def load(name):
    spec = importlib.util.spec_from_file_location(name.replace("-", "_"), ANDROID / (name + ".py"))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


parts = load("server_parts")
publisher = load("publish-server")


def build(root, notices=b"notice", code=b"code"):
    for path, data in (("Configs/Notices/4.9.0/a.json", notices), ("Configs/Notices/7.0.0/a.json", b"seven"),
                       ("Configs/client_shops.json", b"shops"), ("table/share/a.tsv", b"table"),
                       ("AscNet.dll", code), ("relay.py", b"relay")):
        (root / path).parent.mkdir(parents=True, exist_ok=True)
        (root / path).write_bytes(data)
    return root


class ServerPartsTests(unittest.TestCase):
    def pack(self, source, out):
        listed = parts.pack(source, out / "server.tar.gz", out / "parts", out / "server.parts")
        return [name for _, _, name in listed]

    def test_parts_add_up_to_the_archive_and_unpack_to_the_build(self):
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            source = build(root / "src")
            names = self.pack(source, root / "out")
            # Each notice version, the tables, then everything else.
            self.assertEqual(4, len(names))
            whole = b"".join((root / "out/parts" / name).read_bytes() for name in names)
            self.assertEqual(whole, (root / "out/server.tar.gz").read_bytes())
            for name in names:
                self.assertEqual(name, f"server-part-{hashlib.sha256((root / 'out/parts' / name).read_bytes()).hexdigest()}.tar.gz")
            self.assertEqual(gzip.decompress(whole)[-1024:], bytes(1024)[-1024:])
            with tarfile.open(root / "out/server.tar.gz") as archive:
                files = {member.name: archive.extractfile(member).read() for member in archive if member.isfile()}
                self.assertEqual(b"code", files["./AscNet.dll"])
                self.assertEqual(b"table", files["./table/share/a.tsv"])
                self.assertEqual(6, len(files))
                self.assertEqual("./", archive.getmembers()[0].name + ("/" if not archive.getmembers()[0].name.endswith("/") else ""))
            listing = (root / "out/server.parts").read_text(encoding="utf-8").splitlines()
            self.assertEqual(names, [line.split()[2] for line in listing])

    def test_unchanged_parts_keep_their_names_between_builds(self):
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            first = self.pack(build(root / "a"), root / "one")
            second = self.pack(build(root / "b", code=b"new code"), root / "two")
            self.assertEqual(first[:3], second[:3])
            self.assertNotEqual(first[3], second[3])
            third = self.pack(build(root / "c", notices=b"new notice", code=b"new code"), root / "three")
            self.assertEqual([second[1], second[2], second[3]], third[1:])
            self.assertNotEqual(second[0], third[0])

    def test_gnu_tar_reads_the_archive(self):
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            self.pack(build(root / "src"), root / "out")
            (root / "x").mkdir()
            subprocess.run(["tar", "-xzpf", str(root / "out/server.tar.gz"), "--no-same-owner", "-C", str(root / "x")], check=True)
            self.assertEqual(b"code", (root / "x/AscNet.dll").read_bytes())
            out = subprocess.run(["tar", "-xzOf", str(root / "out/server.tar.gz"), "./relay.py"], check=True, capture_output=True)
            self.assertEqual(b"relay", out.stdout)


class PublishPartsTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.files = {}
        self.counter = 0
        mock = patch.object(publisher, "gh", side_effect=self.github)
        mock.start()
        self.addCleanup(mock.stop)

    def github(self, *args):
        if args[:2] == ("release", "edit"):
            return ""
        if args[:2] == ("release", "upload"):
            path = Path(args[3])
            data = path.read_bytes()
            self.counter += 1
            self.files[path.name] = dict(id=self.counter, name=path.name, size=len(data), state="uploaded",
                                         digest="sha256:" + hashlib.sha256(data).hexdigest(), data=data)
            return ""
        endpoint = next(arg for arg in args if arg.startswith("repos/"))
        if "/actions/workflows/" in endpoint:
            return self.commit
        if "/compare/" in endpoint:
            return "identical"
        if "/git/ref/tags/" in endpoint:
            return self.commit
        if "/releases/tags/" in endpoint:
            return json.dumps([1, publisher.TITLE, publisher.NOTES])
        if "--paginate" in args:
            return "\n".join(json.dumps({k: v for k, v in item.items() if k != "data"}) for item in self.files.values())
        asset = next(item for item in self.files.values() if item["id"] == int(endpoint.rsplit("/", 1)[1]))
        if "Accept: application/octet-stream" in args:
            return asset["data"].decode()
        if "PATCH" in args:
            name = args[-1].split("=", 1)[1]
            del self.files[asset["name"]]
            asset["name"] = name
            self.files[name] = asset
        else:
            del self.files[asset["name"]]
        return ""

    def publish(self, n, code):
        self.commit = f"{n:040x}"
        out = self.root / self.commit
        out.mkdir()
        payload = out / f"server-{self.commit}.tar.gz"
        parts.pack(build(self.root / f"src{n}", code=code), payload, out, out / f"server-{self.commit}.parts")
        digest = hashlib.sha256(payload.read_bytes()).hexdigest()
        (out / publisher.POINTER).write_text(json.dumps({"commit": self.commit, "sha256": digest}))
        publisher.publish(out, "owner/repo", "main", self.commit)

    def test_parts_are_published_once_and_pruned_with_their_payloads(self):
        self.publish(1, b"one")
        self.assertIn(f"server-{1:040x}.parts", self.files)
        self.assertEqual(4, sum(1 for name in self.files if name.startswith("server-part-")))
        self.publish(2, b"two")
        # The notices and tables are shared: only the new code part is added.
        self.assertEqual(5, sum(1 for name in self.files if name.startswith("server-part-")))
        for n in range(3, 6):
            self.publish(n, f"code {n}".encode())
        payloads = {name for name in self.files if publisher.PAYLOAD.fullmatch(name)}
        self.assertEqual({f"server-{n:040x}.tar.gz" for n in (3, 4, 5)}, payloads)
        self.assertEqual({f"server-{n:040x}.parts" for n in (3, 4, 5)}, {name for name in self.files if name.endswith(".parts")})
        needed = set()
        for n in (3, 4, 5):
            needed.update(line.split()[2] for line in self.files[f"server-{n:040x}.parts"]["data"].decode().splitlines())
        self.assertEqual(needed, {name for name in self.files if name.startswith("server-part-")})
        self.assertEqual(f"{5:040x}", json.loads(self.files[publisher.POINTER]["data"])["commit"])


if __name__ == "__main__":
    unittest.main()
