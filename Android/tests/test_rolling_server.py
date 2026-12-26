import hashlib
import importlib.util
import json
import os
import subprocess
import tarfile
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

ANDROID = Path(__file__).resolve().parents[1]


def load(name):
    spec = importlib.util.spec_from_file_location(name, ANDROID / (name + ".py"))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


publisher = load("publish-server")


class RollingPackageTests(unittest.TestCase):
    def test_package_uses_selected_source_and_records_its_revision(self):
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            relay = root / "Scripts/android/relay.py"
            relay.parent.mkdir(parents=True)
            relay.write_bytes(b"selected commit relay")
            outbound = root / "Android/outbound_proxy.py"
            outbound.parent.mkdir(parents=True)
            outbound.write_bytes(b"selected commit outbound proxy")
            p2p = root / "ascnet-p2p"
            p2p.write_bytes(b"new p2p binary")
            script = r"""
                function dotnet {
                    if ($args[0] -ne 'publish' -or $args[1] -ne (Join-Path $env:FIXTURE 'AscNet/AscNet.csproj') -or
                        $args[$args.IndexOf('-r') + 1] -ne 'linux-arm64' -or
                        $args[$args.IndexOf('--self-contained') + 1] -ne 'false') { throw 'Wrong publish arguments' }
                    $out = $args[$args.IndexOf('-o') + 1]
                    foreach ($name in 'AscNet.dll','AscNet.runtimeconfig.json','AscNet.deps.json') {
                        [IO.File]::WriteAllText((Join-Path $out $name), $name)
                    }
                    foreach ($name in 'Configs','table') { $null = New-Item -ItemType Directory (Join-Path $out $name) }
                    if ($env:INVALID_FILE) { [IO.File]::WriteAllText((Join-Path $out 'player.wt'), 'fixture') }
                    $global:LASTEXITCODE = 0
                }
                & $env:PACK_SCRIPT -Revision $env:REVISION -Archive (Join-Path $env:FIXTURE 'server.tar.gz') -SourceDirectory $env:FIXTURE -P2pBinary (Join-Path $env:FIXTURE 'ascnet-p2p')
            """
            env = dict(os.environ, FIXTURE=str(root), PACK_SCRIPT=str(ANDROID / "pack-server.ps1"), REVISION="a" * 40)
            command = ["pwsh", "-NoProfile", "-Command", script]
            subprocess.run(command, env=env, check=True, capture_output=True)
            with tarfile.open(root / "server.tar.gz") as archive:
                self.assertEqual(b"a" * 40 + b"\n", archive.extractfile("./server-revision").read())
                self.assertEqual(relay.read_bytes(), archive.extractfile("./relay.py").read())
                self.assertEqual(outbound.read_bytes(), archive.extractfile("./outbound_proxy.py").read())
                self.assertEqual(p2p.read_bytes(), archive.extractfile("./ascnet-p2p-aarch64").read())
                licenses = Path(__file__).resolve().parents[2] / "AscNet.P2P/vendor/netwatch"
                for name in ("LICENSE-APACHE", "LICENSE-MIT"):
                    self.assertEqual((licenses / name).read_bytes(), archive.extractfile(f"./licenses/netwatch/{name}").read())
                if os.name != "nt":
                    self.assertTrue(archive.getmember("./ascnet-p2p-aarch64").mode & 0o111)
                self.assertTrue(archive.getmember("./table").isdir())
            result = subprocess.run(command, env=dict(env, INVALID_FILE="yes"), capture_output=True, text=True)
            self.assertNotEqual(0, result.returncode)
            self.assertIn("Unexpected runtime material", result.stderr)


class RollingPublishTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.directory = Path(tmp.name)
        self.files = {}
        self.tag = None
        self.head = None
        self.latest_build = None
        self.detached = False
        self.unrelated_push_during_upload = False
        self.fail_promotion = False
        self.new_head_during_upload = None
        self.counter = 0
        self.calls = []
        self.title = None
        self.notes = None
        mock = patch.object(publisher, "gh", side_effect=self.github)
        mock.start()
        self.addCleanup(mock.stop)

    def github(self, *args):
        self.calls.append(args)
        if args[0] == "release":
            if args[1] == "create":
                self.assertIn("--latest=false", args)
                self.assertIn("--prerelease", args)
                self.tag = args[args.index("--target") + 1]
                self.title = args[args.index("--title") + 1]
                self.notes = args[args.index("--notes") + 1]
            elif args[1] == "edit":
                self.title = args[args.index("--title") + 1]
                self.notes = args[args.index("--notes") + 1]
            else:
                path = Path(args[3])
                if path.name in self.files:
                    self.assertIn("--clobber", args)
                data = path.read_bytes()
                self.counter += 1
                self.files[path.name] = dict(id=self.counter, name=path.name, size=len(data), state="uploaded",
                                             digest="sha256:" + hashlib.sha256(data).hexdigest(), data=data)
                if path.name == publisher.NEXT and self.new_head_during_upload:
                    self.head = self.new_head_during_upload
                    if not self.unrelated_push_during_upload:
                        self.latest_build = self.head
            return ""
        endpoint = next(arg for arg in args if arg.startswith("repos/"))
        if "/actions/workflows/" in endpoint:
            self.assertIn("android-server.yml/runs?branch=main&per_page=1", endpoint)
            return self.latest_build
        if "/compare/" in endpoint:
            self.assertEqual(f"repos/owner/repo/compare/{self.latest_build}...main?per_page=1", endpoint)
            if self.latest_build == self.head:
                return "identical"
            return "diverged" if self.detached else "ahead"
        if "/git/ref/tags/" in endpoint:
            return self.tag
        if "/git/refs/tags/" in endpoint:
            self.assertEqual(endpoint, f"repos/owner/repo/git/refs/tags/{publisher.TAG}")
            self.tag = next(arg[4:] for arg in args if arg.startswith("sha="))
            return ""
        if "/releases/tags/" in endpoint:
            if self.tag is None:
                raise subprocess.CalledProcessError(1, args, output="HTTP/2.0 404 Not Found\n")
            return "HTTP/2.0 200 OK\n\n" + json.dumps([1, self.title, self.notes])
        if "--paginate" in args:
            return "\n".join(json.dumps({k: v for k, v in item.items() if k != "data"}) for item in self.files.values())
        asset_id = int(endpoint.rsplit("/", 1)[1])
        asset = next(item for item in self.files.values() if item["id"] == asset_id)
        if "Accept: application/octet-stream" in args:
            return asset["data"].decode()
        if "PATCH" in args:
            name = args[-1].split("=", 1)[1]
            if self.fail_promotion and asset["name"] == publisher.NEXT and name == publisher.POINTER:
                raise subprocess.CalledProcessError(1, args)
            self.assertNotIn(name, self.files)
            del self.files[asset["name"]]
            asset["name"] = name
            self.files[name] = asset
        else:
            self.assertIn("DELETE", args)
            del self.files[asset["name"]]
        return ""

    def publish(self, n, data=b"server", set_head=True, source=None, force=False):
        commit = f"{n:040x}"
        if set_head:
            self.head = commit
            self.latest_build = commit
        (self.directory / f"server-{commit}.tar.gz").write_bytes(data)
        built = {"commit": commit, "sha256": hashlib.sha256(data).hexdigest()}
        if source is not None:
            built["source"] = source
        (self.directory / publisher.POINTER).write_text(json.dumps(built))
        publisher.publish(self.directory, "owner/repo", "main", commit, force=force)

    def pointer(self):
        return json.loads(self.files[publisher.POINTER]["data"])

    def test_publish_is_ordered_reuses_immutable_payload_and_bounds_retention(self):
        self.publish(1)
        uploads = [Path(args[3]).name for args in self.calls if args[:2] == ("release", "upload")]
        self.assertEqual([f"server-{self.head}.tar.gz", publisher.NEXT], uploads)
        expected = self.pointer()
        self.assertEqual("0.0.1", expected["version"])
        old_id = self.files[f"server-{self.head}.tar.gz"]["id"]
        self.tag = "f" * 40
        self.publish(1, b"rebuilt with later timestamp")
        self.assertEqual(self.head, self.tag)
        self.assertEqual(expected, self.pointer())
        self.assertEqual(old_id, self.files[f"server-{self.head}.tar.gz"]["id"])
        for n in range(2, 7):
            self.publish(n)
            self.assertEqual(f"0.0.{n}", self.pointer()["version"])
        self.assertEqual({f"server-{n:040x}.tar.gz" for n in (4, 5, 6)}, {n for n in self.files if publisher.PAYLOAD.fullmatch(n)})

    def test_failed_promotion_restores_pointer_and_stale_runs_cannot_rewind_tag(self):
        self.publish(1)
        old = self.pointer()
        self.fail_promotion = True
        with self.assertRaises(subprocess.CalledProcessError):
            self.publish(2)
        self.assertEqual(old, self.pointer())
        self.assertEqual(old["commit"], self.tag)
        self.fail_promotion = False
        self.new_head_during_upload = "f" * 40
        self.publish(2)
        self.assertEqual(old, self.pointer())
        self.assertEqual(old["commit"], self.tag)
        self.calls.clear()
        self.publish(1, set_head=False)
        self.assertEqual(1, len(self.calls))

    def test_unrelated_push_before_and_during_publish_keeps_the_build_eligible(self):
        self.latest_build = f"{1:040x}"
        self.head = "b" * 40
        self.new_head_during_upload = "c" * 40
        self.unrelated_push_during_upload = True
        self.publish(1, set_head=False)
        self.assertEqual(self.latest_build, self.pointer()["commit"])
        self.assertEqual(self.latest_build, self.tag)

    def test_the_release_page_says_it_is_the_server_only_and_always_the_latest(self):
        self.tag = "e" * 40
        self.title, self.notes = "Android server", ""
        self.publish(1)
        self.assertEqual(publisher.TITLE, self.title)
        self.assertEqual(publisher.NOTES, self.notes)
        for words in ("サーバーのみ", "always the latest"):
            self.assertIn(words, self.title)
        for words in ("これはアプリではありません", "This is not the app", "android-v", "Infinite-Loop.apk"):
            self.assertIn(words, self.notes)
        self.calls.clear()
        self.publish(2)
        self.assertFalse([args for args in self.calls if args[:2] == ("release", "edit")])

    def test_a_build_of_the_same_server_sources_is_not_offered_again(self):
        same, other = "a" * 64, "b" * 64
        self.publish(1, source=same)
        first = self.pointer()
        self.assertEqual(same, first["source"])
        self.calls.clear()
        self.publish(2, b"server rebuilt", source=same)
        self.assertEqual(first, self.pointer())
        self.assertFalse([args for args in self.calls if args[:2] == ("release", "upload")])
        self.assertNotIn(f"server-{2:040x}.tar.gz", self.files)
        self.assertEqual(first["commit"], self.tag)
        # Publishing again for the same commit still repairs it, a forced run publishes anyway, and new sources publish.
        self.publish(2, b"server rebuilt", source=same, force=True)
        self.assertEqual((f"{2:040x}", "0.0.2"), (self.pointer()["commit"], self.pointer()["version"]))
        self.publish(3, b"new server", source=other)
        self.assertEqual((f"{3:040x}", other), (self.pointer()["commit"], self.pointer()["source"]))
        # A pointer without a recorded source (published before this check) never blocks a build.
        self.files[publisher.POINTER]["data"] = json.dumps({k: v for k, v in self.pointer().items() if k != "source"}).encode()
        self.publish(4, b"same again", source=other)
        self.assertEqual(f"{4:040x}", self.pointer()["commit"])

    def test_a_malformed_source_in_the_build_is_refused(self):
        with self.assertRaises(ValueError):
            self.publish(1, source="not a digest")

    def test_force_push_removing_the_last_build_prevents_publication(self):
        self.latest_build = f"{1:040x}"
        self.head = "b" * 40
        self.detached = True
        self.publish(1, set_head=False)
        self.assertIsNone(self.tag)
