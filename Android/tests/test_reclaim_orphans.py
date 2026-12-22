import os
import re
import subprocess
import sys
import tempfile
import time
import unittest
from pathlib import Path

from setup_snippets import diagnostics

ANDROID = Path(__file__).resolve().parents[1]


@unittest.skipUnless(Path("/proc/self/cmdline").exists(), "needs /proc")
class ReclaimOrphansTests(unittest.TestCase):
    def test_only_this_runtimes_services_are_stopped(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        function = re.search(r"^reclaim_orphans\(\) \{\n.*?^\}\n", setup, re.S | re.M).group(0)
        sleeper = "import time; time.sleep(60)"
        with tempfile.TemporaryDirectory() as base:
            def spawn(*args, env=None):
                return subprocess.Popen([sys.executable, "-c", sleeper, *args], env=env,
                                        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            local = dict(os.environ, ASCNET_ANDROID_LOCAL_MODE="1")
            stopped = [
                spawn("--dbpath", f"{base}/db", "--nounixsocket"),
                spawn("--quiet", "--listen-port", "18084", "--scripts", f"{base}/relay.py"),
                spawn("outbound_proxy.py", "http://proxy:1", "18087"),
                spawn("./AscNet.dll", "--urls", "http://127.0.0.1:8080", env=local),
                spawn("runtime/ascnet-p2p-aarch64", "--port", "2336", "--data-dir", f"{base}/p2p"),
            ]
            kept = [
                spawn("--dbpath", f"{base}/other", "--nounixsocket"),
                spawn("./AscNet.dll", "--urls", "http://127.0.0.1:8080"),
                spawn("runtime/ascnet-p2p-aarch64", "--port", "2336", "--data-dir", f"{base}/other"),
            ]
            try:
                time.sleep(0.3)
                result = subprocess.run(["bash", "-c", diagnostics(setup) + function + "reclaim_orphans"], env=dict(os.environ, base=base),
                                        capture_output=True, text=True, timeout=30)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertIn("Stopping 5 service process(es)", result.stderr)
                for process in stopped:
                    self.assertIsNotNone(process.wait(timeout=5))
                for process in kept:
                    self.assertIsNone(process.poll())
            finally:
                for process in stopped + kept:
                    process.kill()
                    process.wait()


if __name__ == "__main__":
    unittest.main()
