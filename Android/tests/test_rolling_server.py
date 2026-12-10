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
planner = load("server-build-matrix")


class RollingPackageTests(unittest.TestCase):
    def test_plans_each_commit_and_keeps_only_tip_in_publishable_batch(self):
        commits = [f"{n:040x}" for n in range(260)]
        head = commits[-1]
        for before in (commits[0], "0" * 40):
            groups = planner.batches({"before": before, "commits": [{"id": sha} for sha in commits + [head]]}, head)
            self.assertLessEqual(len(groups), 256)
            self.assertEqual([head], groups[-1])
            self.assertEqual(commits, [sha for group in groups for sha in group])
        self.assertEqual([[head]], planner.batches({}, head))
        self.assertEqual([[head]], planner.batches({"before": "0" * 40, "commits": []}, head))

    def test_package_uses_selected_source_and_records_its_revision(self):
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            relay = root / "Scripts/android/relay.py"
            relay.parent.mkdir(parents=True)
            relay.write_bytes(b"selected commit relay")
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
                & $env:PACK_SCRIPT -Revision $env:REVISION -Archive (Join-Path $env:FIXTURE 'server.tar.gz') -SourceDirectory $env:FIXTURE
            """
            env = dict(os.environ, FIXTURE=str(root), PACK_SCRIPT=str(ANDROID / "pack-server.ps1"), REVISION="a" * 40)
            command = ["pwsh", "-NoProfile", "-Command", script]
            subprocess.run(command, env=env, check=True, capture_output=True)
            with tarfile.open(root / "server.tar.gz") as archive:
                self.assertEqual(b"a" * 40 + b"\n", archive.extractfile("./server-revision").read())
                self.assertEqual(relay.read_bytes(), archive.extractfile("./relay.py").read())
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
        self.fail_promotion = False
        self.new_head_during_upload = None
        self.counter = 0
        self.calls = []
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
            return ""
        endpoint = next(arg for arg in args if arg.startswith("repos/"))
        if "/git/ref/heads/" in endpoint:
            return self.head
        if "/git/ref/tags/" in endpoint:
            return self.tag
        if "/git/refs/tags/" in endpoint:
            self.assertEqual(endpoint, f"repos/owner/repo/git/refs/tags/{publisher.TAG}")
            self.tag = next(arg[4:] for arg in args if arg.startswith("sha="))
            return ""
        if "/releases/tags/" in endpoint:
            if self.tag is None:
                raise subprocess.CalledProcessError(1, args, output="HTTP/2.0 404 Not Found\n")
            return "1"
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

    def publish(self, n, data=b"server", set_head=True):
        commit = f"{n:040x}"
        if set_head:
            self.head = commit
        (self.directory / f"server-{commit}.tar.gz").write_bytes(data)
        (self.directory / publisher.POINTER).write_text(json.dumps({"commit": commit, "sha256": hashlib.sha256(data).hexdigest()}))
        publisher.publish(self.directory, "owner/repo", "main", commit)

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
