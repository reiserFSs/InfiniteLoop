import fcntl
import os
import shutil
import subprocess
import tempfile
import time
import unittest
from pathlib import Path

ANDROID = Path(__file__).resolve().parents[1]

# Stands in for proot-distro: the first guest is a server that, once asked to stop, closes its ports at once and then takes
# $SHUTDOWN seconds to end (MongoDB finishing after its port closed: SIGTERM, 5 s, then SIGKILL); any later guest ends at once.
FAKE_GUEST = r'''#!/bin/bash
control=$HOME/.local/share/infinite-loop/control
if mkdir "$HARNESS/first" 2>/dev/null; then
    : > "$HARNESS/ports"
    until [[ -e $control/stop ]]; do sleep .05; done
    rm -f "$HARNESS/ports"
    sleep "$SHUTDOWN"
    rm -f "$control/stop"
    exit 0
fi
echo "second guest entered"
'''


@unittest.skipUnless(shutil.which("flock") and shutil.which("bash"), "needs flock and bash")
class RuntimeLockTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        root = Path(directory.name)
        self.home, self.harness, tools = root / "home", root / "harness", root / "bin"
        for folder in (self.home, self.harness, tools):
            folder.mkdir()
        guest = tools / "proot-distro"
        guest.write_text(FAKE_GUEST)
        guest.chmod(0o755)
        self.env = dict(os.environ, HOME=str(self.home), HARNESS=str(self.harness), PATH=f"{tools}:{os.environ['PATH']}")
        self.env.pop("INFINITE_LOOP_RUNTIME_LOCK_SECONDS", None)

    def setup(self, *args, env=None, **kwargs):
        return subprocess.run(["bash", str(ANDROID / "setup.sh"), *args], env=env or self.env, capture_output=True,
                              text=True, **kwargs)

    def test_a_restart_waits_for_the_server_that_is_still_stopping(self):
        # The launcher's restart sends start once every port is closed (it looks every 0.5 s). The stopping server lets go of
        # the runtime lock only once its last service ended: a MongoDB that took more than 10 s after its port closed (stuck
        # past SIGKILL, or a slow phone) made the start fail with "Another runtime operation is active."
        env = dict(self.env, SHUTDOWN="11")
        server = subprocess.Popen(["bash", str(ANDROID / "setup.sh"), "start"], env=env, stdout=subprocess.DEVNULL,
                                  stderr=subprocess.DEVNULL)
        try:
            deadline = time.monotonic() + 20
            while not (self.harness / "ports").exists():
                self.assertLess(time.monotonic(), deadline, "the first server never came up")
                time.sleep(.05)
            self.assertEqual(0, self.setup("stop", env=env, timeout=10).returncode)
            while (self.harness / "ports").exists():
                self.assertLess(time.monotonic(), deadline, "the first server never closed its ports")
                time.sleep(.5)
            result = self.setup("start", env=env, timeout=90)
            self.assertEqual(0, result.returncode, result.stdout + result.stderr)
            self.assertIn("second guest entered", result.stdout)
        finally:
            server.wait(60)

    def test_a_held_lock_with_no_stop_under_way_is_still_refused(self):
        lock = self.home / ".cache/infinite-loop-runtime.lock"
        lock.parent.mkdir(parents=True)
        with open(lock, "w") as holder:
            fcntl.flock(holder, fcntl.LOCK_EX)
            started = time.monotonic()
            result = self.setup("start", env=dict(self.env, INFINITE_LOOP_RUNTIME_LOCK_SECONDS="2"), timeout=30)
            self.assertNotEqual(0, result.returncode)
            self.assertIn("Another runtime operation is active.", result.stdout + result.stderr)
            self.assertLess(time.monotonic() - started, 8)
            self.assertFalse((self.harness / "first").exists(), "nothing entered the guest")


if __name__ == "__main__":
    unittest.main()
