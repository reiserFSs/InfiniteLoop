import os
import re
import shutil
import socket
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


class RelayRuntimeTests(unittest.TestCase):
    def test_an_unrelated_listener_does_not_hide_an_exited_relay(self):
        setup = (Path(__file__).parents[1] / "setup.sh").read_text(encoding="utf-8")
        relay = re.search(r"(?ms)^relay_start\(\) \{\n.*?^\}", setup).group()
        alive = re.search(r"(?ms)^process_alive\(\) \{\n.*?^\}", setup).group()
        bash = shutil.which("bash")
        if bash is None:
            self.skipTest("bash unavailable")
        with tempfile.TemporaryDirectory() as directory, socket.socket() as sock:
            try:
                sock.bind(("127.0.0.1", 18084))
            except OSError:
                self.skipTest("relay port unavailable")
            sock.listen()
            root = Path(directory)
            executable = root / ".venv" / "bin" / "mitmdump"
            executable.parent.mkdir(parents=True)
            executable.write_text("#!/bin/sh\nexit 9\n", encoding="utf-8")
            executable.chmod(0o755)
            script = "set -e\n" + relay + "\n" + alive + '''
listening() { sleep .1; timeout 1 bash -c ': </dev/tcp/127.0.0.1/$1' _ "$1"; }
service_exited() { wait "$2" || exit "$?"; exit 1; }
die() { exit 1; }
phase() { echo "$1"; }
relay_start "" local
'''
            result = subprocess.run([bash, "-c", script], env=dict(os.environ, app=directory, logs=directory), capture_output=True, text=True, timeout=10)
            self.assertEqual(9, result.returncode)
            self.assertNotIn("Relay online", result.stdout)

    def test_stop_request_survives_guest_startup(self):
        setup = (Path(__file__).parents[1] / "setup.sh").read_text(encoding="utf-8")
        function = re.search(r"(?ms)^runtime_control\(\) \{\n.*?^\}", setup).group()
        bash = shutil.which("bash")
        if bash is None:
            self.skipTest("bash unavailable")
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            control = root / "control"
            control.mkdir()
            (control / "stop").touch()
            function = function.replace("/mnt/infinite-loop-control", str(control)).replace("/mnt/infinite-loop-logs", str(root / "logs"))
            script = "set -e\n" + function + '''
flock() { :; }
verify_runtime() { :; }
base="$1/base"; app="$1/app"
runtime_control
test -f "$1/control/stop"
'''
            result = subprocess.run([bash, "-c", script, "_", directory], capture_output=True, text=True, timeout=10)
            self.assertEqual(0, result.returncode, result.stderr)
            section = setup[setup.index("    start|relay-only|maintenance)\n        command -v proot-distro"):]
            self.assertLess(section.index('rm -f -- "$control/stop"'), section.index('proot-distro login'))

    def test_remote_origin_is_normalized_and_paths_are_rejected(self):
        setup = (Path(__file__).parents[1] / "setup.sh").read_text(encoding="utf-8")
        function = re.search(r"(?ms)^guest_relay_only\(\) \(\n.*?^\)", setup).group()
        bash = shutil.which("bash")
        if bash is None:
            self.skipTest("bash unavailable")
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            python = root / ".venv" / "bin" / "python"
            python.parent.mkdir(parents=True)
            python.symlink_to(sys.executable)
            script = "set -e\n" + function + '''
die() { echo "$*" >&2; exit 1; }
runtime_control() { :; }
listening() { return 1; }
supervise_services() { :; }
relay_start() { printf 'target=%s mode=%s\\n' "$1" "$2"; : > "$control/stop"; }
publish_runtime() { :; }
guest_relay_only "$1"
'''
            for address, valid in (("https://example.com/", True), ("http://127.0.0.1:8080/", True), ("https://example.com/path", False), ("https://example.com//", False), ("https://user@example.com/", False)):
                with self.subTest(address=address):
                    stop = root / "stop"
                    stop.unlink(missing_ok=True)
                    env = dict(os.environ, app=str(root), control=str(root))
                    result = subprocess.run([bash, "-c", script, "_", address], env=env, capture_output=True, text=True, timeout=10)
                    if valid:
                        self.assertEqual(0, result.returncode, result.stderr)
                        self.assertIn("target=" + address.removesuffix("/") + " mode=remote", result.stdout)
                    else:
                        self.assertNotEqual(0, result.returncode)
                        self.assertNotIn("target=", result.stdout)


if __name__ == "__main__":
    unittest.main()
