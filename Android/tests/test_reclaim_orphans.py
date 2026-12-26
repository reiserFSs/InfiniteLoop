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

    def test_the_scan_starts_no_program(self):
        # It runs before every start, through every process the app can see, and under proot each program start is slow.
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        function = re.search(r"^reclaim_orphans\(\) \{\n.*?^\}\n", setup, re.S | re.M).group(0)
        with tempfile.TemporaryDirectory() as base:
            spies = "".join(f"{name}() {{ echo {name} >> \"$base/started\"; command {name} \"$@\"; }}\n" for name in ("tr", "cat", "sleep"))
            ascnet = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(60)", "./AscNet.dll", "--urls",
                                       "http://127.0.0.1:8080"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            try:
                time.sleep(0.3)
                result = subprocess.run(["bash", "-c", "set -euo pipefail\n" + diagnostics(setup) + spies + function + "reclaim_orphans\necho scanned"],
                                        env=dict(os.environ, base=base), capture_output=True, text=True, timeout=30)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertIn("scanned", result.stdout)
                self.assertFalse(Path(base, "started").exists(), Path(base, "started").read_text() if Path(base, "started").exists() else "")
                # Not this runtime's server (no ASCNET_ANDROID_LOCAL_MODE): read, and left alone.
                self.assertIsNone(ascnet.poll())
            finally:
                ascnet.kill()
                ascnet.wait()



class StaleCommandPipeTests(unittest.TestCase):
    def test_a_start_removes_the_command_pipes_of_killed_supervisors(self):
        # A supervisor killed by Android runs no EXIT trap, so the folder of its command pipe ($base/.run.XXXXXXXX) stayed,
        # one more after every such kill.
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8").replace("\r\n", "\n")
        start = setup[setup.index("guest_start() {"):setup.index("guest_relay_only() (")]
        self.assertIn("remove_stale_fifos\n", start)
        self.assertLess(start.index("runtime_control\n"), start.index("remove_stale_fifos\n"))
        self.assertLess(start.index("remove_stale_fifos\n"), start.index('fifo=$(mktemp -d "$base/.run.XXXXXXXX")'))
        function = re.search(r"^remove_stale_fifos\(\) \{\n.*?^\}\n", setup, re.S | re.M).group(0)
        with tempfile.TemporaryDirectory() as base:
            root = Path(base)
            for name in (".run.Ab3dE6gH", ".run.zz9yy8xx"):
                (root / name).mkdir()
                os.mkfifo(root / name / "commands", 0o600)
            kept = [root / "run.lock", root / "db" / "WiredTiger", root / ".running"]
            for path in kept:
                path.parent.mkdir(exist_ok=True)
                path.write_text("x")
            (root / "elsewhere").mkdir()
            (root / ".run.LinkLink").symlink_to(root / "elsewhere")
            result = subprocess.run(["bash", "-c", "set -Eeuo pipefail\n" + function + "remove_stale_fifos"],
                                    env=dict(os.environ, base=base), capture_output=True, text=True, timeout=10)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertEqual([], sorted(path.name for path in root.glob(".run.????????") if not path.is_symlink()))
            for path in kept:
                self.assertTrue(path.is_file(), path)
            self.assertTrue((root / "elsewhere").is_dir())
            result = subprocess.run(["bash", "-c", "set -Eeuo pipefail\n" + function + "remove_stale_fifos"],
                                    env=dict(os.environ, base=base), capture_output=True, text=True, timeout=10)
            self.assertEqual(0, result.returncode, "nothing left to remove: " + result.stderr)


class LeftoverReleaseTests(unittest.TestCase):
    def _function(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8").replace("\r\n", "\n")
        return setup, re.search(r"^prune_releases_later\(\) \{\n.*?^\}\n", setup, re.S | re.M).group(0)

    def test_a_start_removes_the_stage_of_an_install_that_was_cut_off(self):
        # An install killed half-way runs no cleanup: its stage (a copy of the guest system, about 1 GB) stayed in releases/
        # until the next install, which may never come.
        setup, function = self._function()
        branch = setup[setup.index("    start|relay-only|maintenance)\n        command -v proot-distro"):]
        branch = branch[:branch.index("\n        ;;\n")]
        self.assertLess(branch.index("prune_releases_later\n"), branch.index("proot-distro login"))
        lock = setup[setup.index("lock_waits=\ncase ${1:-} in"):]
        self.assertIn("    install|start|relay-only|maintenance)\n", lock[:lock.index("esac")])
        self.assertIn("wait_for_runtime_lock ||", lock[:lock.index("esac")])
        with tempfile.TemporaryDirectory() as directory:
            termux = Path(directory) / "infinite-loop"
            releases = termux / "releases"
            current, dead, old = releases / "runtime.Cur12345", releases / "runtime.Dead1234", releases / "runtime.Old12345"
            for release in (current, dead, old):
                for part in ("server/AscNet.dll", "runtime/modctl.py", "setup.sh", "version"):
                    (release / part).parent.mkdir(parents=True, exist_ok=True)
                    (release / part).write_text("x")
            # The current release reuses the system of the one before it (an install that found the system current).
            for name in ("usr/bin/sh", "etc/passwd"):
                (old / "system" / name).parent.mkdir(parents=True, exist_ok=True)
                (old / "system" / name).write_text("x")
            (current / "system").symlink_to(old / "system")
            readonly = dead / "system/usr/share/doc"
            readonly.mkdir(parents=True)
            (readonly / "copyright").write_text("x")
            readonly.chmod(0o555)
            (termux / "current").symlink_to("releases/runtime.Cur12345")
            (termux / ".next.Dead1234").symlink_to("releases/runtime.Dead1234")
            (termux / "Mods").mkdir()
            script = "set -Eeuo pipefail\n" + diagnostics(setup) + function + 'release=$termux_dir/current\nprune_releases_later\n'
            started = time.monotonic()
            result = subprocess.run(["bash", "-c", script], env=dict(os.environ, termux_dir=str(termux)),
                                    capture_output=True, text=True, timeout=20)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertLess(time.monotonic() - started, 5, "the deletion does not hold the start up")
            # Out of releases/ at once, so no install takes it for a release.
            self.assertEqual(["runtime.Cur12345", "runtime.Old12345"], sorted(p.name for p in releases.glob("runtime.*")))
            deadline = time.monotonic() + 10
            while list(releases.glob(".trash.????????")) and time.monotonic() < deadline:
                time.sleep(.05)
            self.assertEqual([], [p.name for p in releases.glob(".trash.????????")])
            self.assertFalse(dead.exists())
            self.assertFalse((termux / ".next.Dead1234").is_symlink())
            self.assertEqual(["system"], sorted(p.name for p in old.iterdir()), "the system the current release uses stays")
            self.assertTrue((current / "system/usr/bin/sh").is_file())
            self.assertTrue((current / "server/AscNet.dll").is_file())
            self.assertTrue((termux / "Mods").is_dir())
            result = subprocess.run(["bash", "-c", script], env=dict(os.environ, termux_dir=str(termux)),
                                    capture_output=True, text=True, timeout=20)
            self.assertEqual(0, result.returncode, "nothing left to do: " + result.stderr)
            self.assertTrue((current / "server/AscNet.dll").is_file())

    def test_what_an_interrupted_deletion_left_is_deleted_the_next_time(self):
        setup, function = self._function()
        with tempfile.TemporaryDirectory() as directory:
            termux = Path(directory) / "infinite-loop"
            left = termux / "releases/.trash.Ab12Cd34/release/system/usr"
            left.mkdir(parents=True)
            (left / "file").write_text("x")
            script = "set -Eeuo pipefail\n" + diagnostics(setup) + function + 'release=$termux_dir/current\nprune_releases_later\n'
            result = subprocess.run(["bash", "-c", script], env=dict(os.environ, termux_dir=str(termux)),
                                    capture_output=True, text=True, timeout=20)
            self.assertEqual(0, result.returncode, result.stderr)
            deadline = time.monotonic() + 10
            while (termux / "releases/.trash.Ab12Cd34").exists() and time.monotonic() < deadline:
                time.sleep(.05)
            self.assertFalse((termux / "releases/.trash.Ab12Cd34").exists())


if __name__ == "__main__":
    unittest.main()
