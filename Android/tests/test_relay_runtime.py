import os
import re
import shutil
import socket
import subprocess
import sys
import tempfile
import time
import unittest
from pathlib import Path

from setup_snippets import POLL_PORTS_BY_LISTENING, diagnostics


class RelayRuntimeTests(unittest.TestCase):
    def test_an_unrelated_listener_does_not_hide_an_exited_relay(self):
        setup = (Path(__file__).parents[1] / "setup.sh").read_text(encoding="utf-8")
        relay = "\n".join(re.search(r"(?ms)^" + name + r"\(\) \{\n.*?^\}", setup).group() for name in ("relay_spawn", "relay_launch", "relay_wait", "relay_start", "wait_listening", "nap"))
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
            script = "set -e\n" + diagnostics(setup) + relay + "\n" + alive + '''
listening() { sleep .1; timeout 1 bash -c ': </dev/tcp/127.0.0.1/$1' _ "$1"; }
''' + POLL_PORTS_BY_LISTENING + '''service_exited() { wait "$2" || exit "$?"; exit 1; }
die() { exit 1; }
phase() { echo "$1"; }
relay_start "" local
'''
            result = subprocess.run([bash, "-c", script], env=dict(os.environ, app=directory, logs=directory), capture_output=True, text=True, timeout=10)
            self.assertEqual(9, result.returncode)
            self.assertNotIn("Relay online", result.stdout)

    def test_outbound_relay_can_start_with_the_account_maintenance_port_reserved(self):
        android = Path(__file__).parents[1]
        setup = (android / "setup.sh").read_text()
        functions = "\n".join(re.search(r"(?ms)^" + name + r"\(\) \{\n.*?^\}", setup).group()
                              for name in ("relay_spawn", "relay_launch", "process_alive", "wait_listening", "nap"))
        with socket.socket() as guard, tempfile.TemporaryDirectory() as directory:
            guard.bind(("127.0.0.1", 18085))
            guard.listen()
            root = Path(directory)
            app = root / "server"
            tools = app / ".venv/bin"
            tools.mkdir(parents=True)
            (tools / "python").symlink_to(sys.executable)
            helper = app / "outbound_proxy.py"
            helper.symlink_to(android / "outbound_proxy.py")
            mitm = tools / "mitmdump"
            mitm.write_text("#!/bin/sh\nprintf '%s\\n' \"$@\" > \"$logs/arguments\"\n")
            mitm.chmod(0o755)
            script = diagnostics(setup) + functions + '''
set -eu
listening() { timeout 1 bash -c ': </dev/tcp/127.0.0.1/$1' _ "$1" 2>/dev/null; }
''' + POLL_PORTS_BY_LISTENING + '''die() { echo "$1" >&2; exit 1; }
service_exited() { die "$1 exited"; }
trap 'if [[ -n ${outbound_pid:-} ]]; then kill "$outbound_pid"; wait "$outbound_pid" || :; fi' EXIT
relay_spawn "" local
wait "$relay_pid"
target=$(sed -n 's,^upstream:http://127.0.0.1:,,p' "$logs/arguments")
listening "$target"
'''
            for legacy_payload in (False, True):
                with self.subTest(legacy_payload=legacy_payload):
                    if legacy_payload:
                        (root / "runtime").mkdir()
                        (root / "runtime/outbound_proxy.py").symlink_to(android / "outbound_proxy.py")
                        helper.unlink()
                        helper.write_text("import socket\ns = socket.socket()\ns.bind(('127.0.0.1', 18085))\n")
                    result = subprocess.run(["bash", "-c", script], env=dict(os.environ, app=str(app), logs=directory,
                                            outbound_proxy="http://127.0.0.1:3128"), capture_output=True, text=True, timeout=25)
                    self.assertEqual(0, result.returncode, result.stderr)

    def test_the_relay_starts_beside_the_database_and_is_awaited_after_the_account_check(self):
        setup = (Path(__file__).parents[1] / "setup.sh").read_text(encoding="utf-8").replace("\r\n", "\n")
        start = setup[setup.index("guest_start() {"):setup.index("guest_relay_only() (")]
        self.assertLess(start.index('relay_spawn "" local'), start.index("start_database\n"))
        self.assertLess(start.index("--android-check-account-deletions"), start.index("relay_wait"))
        self.assertLess(start.index("relay_wait"), start.index("phase 'Starting AscNet' running"))
        self.assertNotIn("sleep 1\n", setup[setup.index("start_database() {"):setup.index("cleanup_services() {")])
        self.assertNotIn("sleep 1\n", start[:start.index("local tick=0")])

    def test_idle_supervision_forks_no_ps_on_every_tick(self):
        setup = (Path(__file__).parents[1] / "setup.sh").read_text(encoding="utf-8").replace("\r\n", "\n")
        loops = {
            "start": setup[setup.index("guest_start() {"):setup.index("guest_relay_only() (")],
            "relay-only": setup[setup.index("guest_relay_only() ("):setup.index("guest_maintenance() (")],
            "maintenance": setup[setup.index("guest_maintenance() ("):setup.index("if [[ ${1:-} == --guest ]]")],
        }
        for name, body in loops.items():
            with self.subTest(loop=name):
                loop = body[body.index("local tick=0"):]
                # process_alive runs ps, a process of its own: only every 10th tick, after the builtin kill -0 check.
                self.assertRegex(loop, r'kill -0 "\$\w+" 2>/dev/null \|\| service_exited')
                self.assertRegex(loop, r'\(\( tick % 10 \)\) \|\| process_alive')
                self.assertNotRegex(loop, r'(?m)^\s+process_alive "\$\w+" \|\| service_exited')

    def test_a_service_that_exited_is_seen_by_kill_0_and_keeps_its_exit_status(self):
        bash = shutil.which("bash")
        if bash is None:
            self.skipTest("bash unavailable")
        script = '(exit 7) & pid=$!; sleep 1; if kill -0 "$pid" 2>/dev/null; then echo alive; else wait "$pid"; echo "exit=$?"; fi'
        result = subprocess.run([bash, "-c", script], capture_output=True, text=True, timeout=10)
        self.assertEqual("exit=7", result.stdout.strip())

    def test_the_log_is_copied_to_shared_storage_only_when_it_changed(self):
        setup = (Path(__file__).parents[1] / "setup.sh").read_text(encoding="utf-8").replace("\r\n", "\n")
        loop = re.search(r"\( while sleep 15; do (.*); done \)", setup).group(1)
        self.assertTrue(loop.endswith('; [[ $work_log -nt $share/$log_name.log.tmp ]] && publish "$log_name.log.tmp"'), loop)

    def test_the_log_syncer_ends_when_its_wrapper_is_killed(self):
        # Android can SIGKILL the logged wrapper on its own (its children live on): the background loop then copied the log
        # to shared storage every 15 seconds for as long as the phone stayed on.
        setup = (Path(__file__).parents[1] / "setup.sh").read_text(encoding="utf-8").replace("\r\n", "\n")
        line = re.search(r"(?m)^\s*(\( .*?while sleep 15; do .*; done \).*&)$", setup).group(1)
        bash = shutil.which("bash")
        if bash is None:
            self.skipTest("bash unavailable")
        script = (
            'work_log=$1/work.log; share=$1/share; log_name=start-cradle\n'
            'mkdir -p "$share"; : > "$work_log"\n'
            'publish() { : > "$share/$1"; }\n'
            + line.replace("sleep 15", "sleep .1") + '\n'
            'echo "$!"\n'
            'exec sleep 30\n'
        )
        with tempfile.TemporaryDirectory() as directory:
            wrapper = subprocess.Popen([bash, "-c", script, "_", directory], stdout=subprocess.PIPE, text=True)
            try:
                syncer = int(wrapper.stdout.readline())
                time.sleep(.3)
                self.assertTrue(self._running(syncer), "the syncer runs while its wrapper does")
                wrapper.kill()
                wrapper.wait(5)
                deadline = time.monotonic() + 3
                while self._running(syncer) and time.monotonic() < deadline:
                    time.sleep(.05)
                outlived = self._running(syncer)
                if outlived:
                    os.kill(syncer, 9)
                self.assertFalse(outlived, "the syncer outlived its wrapper")
            finally:
                if wrapper.poll() is None:
                    wrapper.kill()
                wrapper.stdout.close()

    @staticmethod
    def _running(pid):
        try:
            stat = Path(f"/proc/{pid}/stat").read_text()
        except OSError:
            return False
        return stat.rsplit(")", 1)[1].split()[0] != "Z"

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
            script = "set -e\n" + diagnostics(setup) + function + '''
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

    def test_a_stop_request_ends_a_service_wait_at_once(self):
        # The launcher asks a start that did not come up in time to stop, so that Try again finds the runtime free. A start
        # still waiting for a port (up to 180 s for MongoDB) did not see the request until its wait ran out, and the next
        # start then failed with "Another runtime operation is active."
        setup = (Path(__file__).parents[1] / "setup.sh").read_text(encoding="utf-8")
        functions = "\n".join(re.search(r"(?ms)^" + name + r"\(\) \{\n.*?^\}", setup).group()
                              for name in ("wait_listening", "process_alive", "nap"))
        bash = shutil.which("bash")
        if bash is None:
            self.skipTest("bash unavailable")
        with tempfile.TemporaryDirectory() as directory:
            script = "set -Eeuo pipefail\n" + diagnostics(setup) + functions + '''
control=$1
listening() { return 1; }
''' + POLL_PORTS_BY_LISTENING + '''service_exited() { echo "exited:$1"; exit 3; }
die() { echo "died:$*"; exit 1; }
sleep 30 >/dev/null 2>&1 & service=$!
trap 'echo cleanup; kill "$service" 2>/dev/null || true' EXIT
( sleep .5; : > "$control/stop" ) >/dev/null 2>&1 &
wait_listening MongoDB "$service" 20 27017 || die 'MongoDB did not start.'
echo "carried on"
'''
            started = time.monotonic()
            result = subprocess.run([bash, "-c", script, "_", directory], capture_output=True, text=True, timeout=30)
            elapsed = time.monotonic() - started
            self.assertEqual(0, result.returncode, result.stdout + result.stderr)
            self.assertLess(elapsed, 5)
            self.assertNotIn("died:", result.stdout)
            self.assertNotIn("carried on", result.stdout)
            self.assertIn("cleanup", result.stdout)
            # The request stays for the supervisor's exit trap, which reads it to log why it stopped and then removes it.
            self.assertTrue((Path(directory) / "stop").exists())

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
            script = "set -e\n" + diagnostics(setup) + function + '''
die() { echo "$*" >&2; exit 1; }
runtime_control() { :; }
reclaim_orphans() { :; }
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
                    env = dict(os.environ, app=str(root), control=str(root), logs=str(root))
                    result = subprocess.run([bash, "-c", script, "_", address], env=env, capture_output=True, text=True, timeout=10)
                    if valid:
                        self.assertEqual(0, result.returncode, result.stderr)
                        self.assertIn("target=" + address.removesuffix("/") + " mode=remote", result.stdout)
                    else:
                        self.assertNotEqual(0, result.returncode)
                        self.assertNotIn("target=", result.stdout)


if __name__ == "__main__":
    unittest.main()
