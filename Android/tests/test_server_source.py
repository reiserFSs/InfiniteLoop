import importlib.util
import json
import subprocess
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


source = load("server_source")


class ServerSourceTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.git("init", "-q")
        self.git("config", "user.email", "test@example.invalid")
        self.git("config", "user.name", "test")
        self.write("AscNet/AscNet.csproj", "project")
        self.write("AscNet.SDKServer/DbTool/app.js", "page")
        self.write("Resources/Configs/rules.md", "copied into the server")
        self.write("AscNet.Test/Program.cs", "tests")
        self.write("Docs/server.md", "docs")
        self.commit()

    def git(self, *args):
        subprocess.run(["git", "-C", str(self.root), *args], check=True, capture_output=True)

    def write(self, path, text):
        target = self.root / path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(text, encoding="utf-8")

    def commit(self):
        self.git("add", "-A")
        self.git("commit", "-q", "-m", "change", "--allow-empty")

    def current(self):
        return source.fingerprint(source.tree_lines(self.root))

    def test_only_changes_that_go_into_the_server_change_the_fingerprint(self):
        first = self.current()
        self.assertRegex(first, r"\A[0-9a-f]{64}\Z")
        for path in ("AscNet.Test/Program.cs", "Docs/server.md", "AscNet.SDKServer/README.md", ".github/workflows/x.yml"):
            self.write(path, "changed " + path)
            self.commit()
            self.assertEqual(first, self.current(), path)
        self.commit()
        self.assertEqual(first, self.current(), "an empty commit")
        for path in ("AscNet.SDKServer/DbTool/app.js", "Resources/Configs/rules.md", "Android/relay.py", "Android/ci/build-p2p.sh", "Android/server_parts.py", "AscNet.P2P/src/node.rs"):
            self.write(path, "changed " + path)
            self.commit()
            changed = self.current()
            self.assertNotEqual(first, changed, path)
            first = changed

    def test_a_tree_without_the_server_project_is_refused(self):
        self.git("rm", "-q", "AscNet/AscNet.csproj")
        self.commit()
        with self.assertRaises(ValueError):
            source.tree_lines(self.root)

    def test_plan_builds_unless_the_published_build_has_the_same_sources(self):
        self.assertEqual(False, source.plan("a" * 64, "a" * 64, False)[0])
        self.assertEqual(True, source.plan("a" * 64, "b" * 64, False)[0])
        self.assertEqual(True, source.plan("a" * 64, None, False)[0])
        self.assertEqual(True, source.plan("a" * 64, "a" * 64, True)[0])

    def test_published_source_reads_the_pointer_of_the_rolling_release(self):
        answers = {}

        def gh(*args):
            if args[1].endswith(f"/releases/tags/{source.TAG}"):
                if "missing" in answers:
                    raise subprocess.CalledProcessError(1, args)
                return answers.get("id", "7")
            self.assertIn("Accept: application/octet-stream", args)
            self.assertEqual("repos/owner/repo/releases/assets/7", args[-1])
            return json.dumps(answers["pointer"])

        with patch.object(source, "gh", side_effect=gh):
            answers["pointer"] = {"commit": "c" * 40, "sha256": "d" * 64, "version": "0.0.3", "source": "e" * 64}
            self.assertEqual("e" * 64, source.published_source("owner/repo"))
            answers["pointer"] = {"commit": "c" * 40, "sha256": "d" * 64, "version": "0.0.3"}
            self.assertIsNone(source.published_source("owner/repo"))
            answers["pointer"] = {"source": "not hex"}
            self.assertIsNone(source.published_source("owner/repo"))
            answers["id"] = ""
            self.assertIsNone(source.published_source("owner/repo"))
            answers["missing"] = True
            self.assertIsNone(source.published_source("owner/repo"))


if __name__ == "__main__":
    unittest.main()
