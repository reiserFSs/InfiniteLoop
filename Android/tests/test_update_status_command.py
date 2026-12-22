import os
import re
import subprocess
import tempfile
import time
import unittest
from pathlib import Path

SOURCE = Path(__file__).resolve().parents[1] / "launcher/app/src/main/java/jp/cradle/link/RuntimeUpdate.java"


def status_script(shared: Path) -> str:
    """The shell text of RuntimeUpdate.statusCommand(), with the shared folder moved into the test's directory."""
    text = SOURCE.read_text(encoding="utf-8")
    block = text[text.index('String script = "cache'):text.index('return new String[] {"-c", script, "update-status"')]
    script = "".join(bytes(part, "utf-8").decode("unicode_escape") for part in re.findall(r'"((?:[^"\\]|\\.)*)"', block))
    return script.replace("/sdcard/Download/InfiniteLoop", str(shared))


class UpdateStatusCommandTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        root = Path(self.tmp.name)
        self.home = root / "home"
        self.shared = root / "shared"
        (self.home / ".cache/infinite-loop-updates").mkdir(parents=True)
        (self.home / ".cache/infinite-loop-logs").mkdir(parents=True)
        self.shared.mkdir()
        self.script = status_script(self.shared)
        self.journal = self.home / ".cache/infinite-loop-updates/op"
        self.log = self.home / ".cache/infinite-loop-logs/install.log"
        self.progress = self.shared / "update-progress.txt"

    def tearDown(self):
        self.tmp.cleanup()

    def run_status(self, hold_lock=True):
        lock = self.home / ".cache/infinite-loop-runtime.lock"
        command = ["bash", "-c", self.script, "update-status", "op"]
        if hold_lock:
            command = ["flock", str(lock)] + command
        env = dict(os.environ, HOME=str(self.home))
        return subprocess.run(command, env=env, capture_output=True, text=True, check=True).stdout

    def test_a_running_update_prints_its_step_and_only_this_installs_phases(self):
        self.journal.write_text(f"running {int(time.time())} -\n")
        self.log.write_text("phase=old status=failed\n")
        old = time.time() - 60
        os.utime(self.log, (old, old))
        self.progress.write_text("Downloading Infinite-Loop-Server.zip\nInstalling\n")
        self.assertEqual("step=Installing\n", self.run_status())
        self.log.write_text("apt noise\nphase=prepare status=ok\nphase=ubuntu status=running\n")
        self.assertEqual("step=Installing\nphase=prepare status=ok\nphase=ubuntu status=running\n", self.run_status())

    def test_an_ended_or_abandoned_update_prints_only_its_result(self):
        self.progress.write_text("Installing\n")
        self.journal.write_text(f"finished {int(time.time())} 0\n")
        self.assertEqual("0", self.run_status())
        self.journal.write_text(f"running {int(time.time()) - 60} -\n")
        self.assertEqual("interrupted", self.run_status(hold_lock=False))

    def test_a_failed_update_prints_the_reason_it_gave_after_its_code(self):
        self.journal.write_text(f"finished {int(time.time())} 1\nNo space left on device: 900 MB free, 1536 MB needed.\n")
        self.assertEqual("1\nreason=No space left on device: 900 MB free, 1536 MB needed.", self.run_status())
        # A journal written by an older script has no reason line: the code alone, as before.
        self.journal.write_text(f"finished {int(time.time())} 1\n")
        self.assertEqual("1", self.run_status())

    def test_nothing_is_printed_before_the_update_has_written_its_journal(self):
        self.assertEqual("", self.run_status())


if __name__ == "__main__":
    unittest.main()
