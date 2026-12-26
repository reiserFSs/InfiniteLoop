import ast
import hashlib
import os
import io
import struct
import tempfile
import unittest
import subprocess
import shutil
import re
import shlex
from pathlib import Path
from unittest import mock

from setup_snippets import POLL_PORTS_BY_LISTENING, diagnostics


ANDROID = Path(__file__).parents[1]


class DistributionTests(unittest.TestCase):
    def test_runtime_state_refreshes_the_visible_stop_action(self):
        activity = (ANDROID / 'launcher/app/src/main/java/jp/cradle/link/MainActivity.java').read_text(encoding='utf-8')
        home = activity[activity.index('    private void renderMain()'):activity.index('    private View thinBar(')]
        self.assertIn('runtimeState.canStop(', home)
        self.assertIn('getString(R.string.stop_server), this::stopServerByUser)', home)
        # The Stop button asks before it closes a running game, then stops the server.
        stop = activity[activity.index('    private void stopServerByUser()'):]
        stop = stop[:stop.index('\n    }\n')]
        self.assertIn('askBeforeClosingGame(GameGuard.Action.STOP_SERVER', stop)
        self.assertIn('runTermuxStack(true)', stop)
        callback = activity[activity.index('        if (RUNTIME_STATE_ACTION.equals(intent.getAction()))'):]
        callback = callback[:callback.index('        if (ACCOUNT_CREATE_ACTION.equals(intent.getAction()))')]
        self.assertIn('refreshServerButton()', callback)

    def test_mod_operation_lock_rejects_overlap_and_releases(self):
        try:
            import fcntl
        except ImportError:
            self.skipTest("flock is unavailable")
        if not shutil.which("flock"):
            self.skipTest("flock is unavailable")
        with tempfile.TemporaryDirectory() as directory:
            lock = Path(directory) / "mod.lock"
            with lock.open("w") as held:
                fcntl.flock(held, fcntl.LOCK_EX | fcntl.LOCK_NB)
                result = self.run_setup_helper("mod_operation_lock", f"die() {{ exit 77; }}\nmod_operation_lock {shlex.quote(str(lock))}")
                self.assertEqual(77, result.returncode, result.stderr)
            result = self.run_setup_helper("mod_operation_lock", f"die() {{ exit 77; }}\nmod_operation_lock {shlex.quote(str(lock))}")
            self.assertEqual(0, result.returncode, result.stderr)
            result = self.run_setup_helper("mod_operation_lock", f'''die() {{ exit 77; }}
mod_operation_lock {shlex.quote(str(lock))}
export -f die mod_operation_lock
bash -c 'mod_operation_lock "$1"' _ {shlex.quote(str(lock))}
''')
            self.assertEqual(0, result.returncode, result.stderr)

    def run_mongo_bootstrap(self, transport, clock):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        code = re.search(r"(?s)<<'MONGO_BOOTSTRAP'\n(.*?)\nMONGO_BOOTSTRAP\n", setup).group(1)
        with tempfile.TemporaryDirectory() as directory:
            password = Path(directory) / "password"
            password.write_text("a" * 64, encoding="utf-8")
            with mock.patch("sys.argv", ["-", "bootstrap.sock", str(password), "42"]), \
                 mock.patch("socket.AF_UNIX", mock.sentinel.unix_family, create=True), \
                 mock.patch("socket.socket", return_value=transport), mock.patch("os.kill"), \
                 mock.patch("time.monotonic", side_effect=clock), mock.patch("time.sleep"):
                exec(compile(code, "MongoDB bootstrap", "exec"), {})

    def test_mongodb_bootstrap_retries_before_the_socket_is_listening(self):
        transport = mock.MagicMock()
        transport.__enter__.return_value = transport
        transport.connect.side_effect = [FileNotFoundError(), ConnectionRefusedError(), None]
        field = b"\x01ok\x00" + struct.pack("<d", 1.0) + b"\0"
        reply = bytes(5) + struct.pack("<i", len(field) + 4) + field
        transport.makefile.return_value = io.BytesIO(struct.pack("<4i", len(reply) + 16, 1, 1, 2013) + reply)

        self.run_mongo_bootstrap(transport, [100, 100, 101, 102])

        self.assertEqual(3, transport.connect.call_count)
        transport.sendall.assert_called_once()
        self.assertIn(b"updateUser", transport.sendall.call_args.args[0])

    def test_mongodb_bootstrap_stops_retrying_at_the_deadline(self):
        transport = mock.MagicMock()
        transport.__enter__.return_value = transport
        transport.connect.side_effect = ConnectionRefusedError()

        with self.assertRaisesRegex(SystemExit, "Timed out waiting for the private MongoDB socket"):
            self.run_mongo_bootstrap(transport, [100, 100, 130])

        transport.sendall.assert_not_called()

    def run_setup_helper(self, name, body):
        bash = str(Path("C:/Program Files/Git/bin/bash.exe")) if Path("C:/Program Files/Git/bin/bash.exe").exists() else shutil.which("bash")
        if not bash:
            self.skipTest("bash is unavailable")
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        delimiters = r"\(\n.*?^\)" if name in ("guest_install", "install_guest_packages", "activate_release", "guest_relay_only") else r"\{\n.*?^\}"
        match = re.search(r"(?ms)^" + name + r"\(\) " + delimiters, setup)
        self.assertIsNotNone(match, f"missing {name} helper")
        helpers = match.group()
        if name in ("wait_listening", "poll_ports"):
            for helper in ("nap", "open_nap", "poll_ports"):
                if helper != name:
                    helpers += "\n" + re.search(r"(?ms)^" + helper + r"\(\) \{\n.*?^\}", setup).group()
        if name == "mod_operation_lock":
            for helper in ("mod_lock_record", "mod_lock_overdue", "mod_lock_takeable", "mod_lock_holders"):
                helpers += "\n" + re.search(r"(?ms)^" + helper + r"\(\) \{\n.*?^\}", setup).group()
        if name in ("guest_install", "runtime_control"):
            helpers += "\n" + re.search(r"(?ms)^take_over_run_lock\(\) \{\n.*?^\}", setup).group()
            helpers = helpers.replace("/mnt/", "$root/mnt/")
        if name == "install_guest_packages":
            helpers = helpers.replace("/mnt/", "$root/mnt/").replace("/var/lib/", "$root/var/lib/")
        return subprocess.run([bash, "-c", "set -e\n" + diagnostics(setup) + helpers + "\n" + body], capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=15)

    def test_a_dead_child_is_not_alive_without_ps(self):
        result = self.run_setup_helper("process_alive", """
ps() { echo "ps is not installed in the guest" >&2; return 127; }
sleep 5 >/dev/null 2>&1 &
live=$!
( exit 3 ) &
dead=$!
sleep .5
process_alive "$live" && echo live-alive
process_alive "$dead" || echo dead-gone
kill "$live"
""")
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn("live-alive", result.stdout)
        self.assertIn("dead-gone", result.stdout)
        self.assertNotIn("not installed", result.stderr)

    def test_the_supervisor_waits_without_starting_processes(self):
        # Under proot every new process is slow and costs the phone CPU time; the supervisor waits twice a second for hours.
        result = self.run_setup_helper("open_nap", r"""
base=$(mktemp -d)
""" + re.search(r"(?ms)^nap\(\) \{\n.*?^\}", (ANDROID / "setup.sh").read_text(encoding="utf-8")).group() + r"""
sleep() { echo "sleep started" >&2; command sleep "$@"; }
open_nap
[[ -n $nap_fd ]] && echo opened
start=$EPOCHREALTIME
nap .3; nap .3
awk -v a="$start" -v b="$EPOCHREALTIME" 'BEGIN { exit !(b - a >= 0.55 && b - a < 2) }' && echo waited
[[ -z $(ls -A "$base") ]] && echo clean
""")
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn("opened", result.stdout)
        self.assertIn("waited", result.stdout)
        self.assertIn("clean", result.stdout)
        self.assertNotIn("sleep started", result.stderr)
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        for loop in ("guest_start", "guest_relay_only", "guest_maintenance", "wait_listening"):
            body = re.search(r"(?ms)^" + loop + r"\(\) [({]\n.*?^[)}]", setup).group()
            self.assertNotRegex(body, r"\bsleep\b", loop)
        self.assertIn("open_nap", re.search(r"(?ms)^supervise_services\(\) \{\n.*?^\}", setup).group())

    def test_a_slow_service_is_waited_for_while_it_lives(self):
        prelude = """
die() { echo "$*" >&2; exit 1; }
process_alive() { kill -0 "$1" 2>/dev/null; }
service_exited() { local code=0; wait "$2" || code=$?; die "$1 exited unexpectedly (exit $code)."; }
flag=$(mktemp -u)
listening() { [[ -e $flag.$1 ]]; }
""" + POLL_PORTS_BY_LISTENING
        # Up after 2 s, far past the old 20-poll budget per check in a slow phone's terms, and both ports are needed.
        slow = self.run_setup_helper("wait_listening", prelude + """
( sleep 1; : > "$flag.8080"; sleep 1; : > "$flag.2335"; exec sleep 30 ) >/dev/null 2>&1 &
pid=$!
wait_listening AscNet $pid 10 8080 2335 && echo online
kill $pid
rm -f "$flag".*
""")
        self.assertEqual(0, slow.returncode, slow.stderr)
        self.assertIn("online", slow.stdout)
        died = self.run_setup_helper("wait_listening", prelude + "( exit 3 ) &\nwait_listening Relay $! 10 18084 || echo gave-up\n")
        self.assertNotEqual(0, died.returncode)
        self.assertIn("Relay exited unexpectedly (exit 3).", died.stderr)
        hung = self.run_setup_helper("wait_listening", prelude + "sleep 30 &\nwait_listening MongoDB $! 1 27017 || echo gave-up\nkill $!\n")
        self.assertEqual(0, hung.returncode, hung.stderr)
        self.assertIn("gave-up", hung.stdout)

    def test_the_supervisor_checks_all_its_ports_in_one_program_start(self):
        # Under proot every program start is slow and costs the phone CPU time; the loops check their ports for hours.
        import socket
        import time

        def listener(backlog=8):
            server = socket.socket()
            server.bind(("127.0.0.1", 0))
            server.listen(backlog)
            return server

        def free_port():
            probe = socket.socket()
            probe.bind(("127.0.0.1", 0))
            port = probe.getsockname()[1]
            probe.close()
            return port

        def silent_port(*ports):
            started = time.monotonic()
            result = self.run_setup_helper("find_silent_port", "set -u\nfind_silent_port " + " ".join(map(str, ports))
                                           + "\nprintf 'silent=%s\\n' \"$silent_port\"\n")
            self.assertEqual(0, result.returncode, result.stderr)
            return result.stdout.strip(), time.monotonic() - started

        servers = [listener(), listener()]
        clients = []
        try:
            first, second = (server.getsockname()[1] for server in servers)
            closed = free_port()
            self.assertEqual("silent=", silent_port(first, second)[0])
            self.assertEqual(f"silent={closed}", silent_port(first, closed, second)[0])
            self.assertEqual(f"silent={closed}", silent_port(closed, first)[0])
            # A listener whose backlog is full and that never accepts: Linux drops the new handshake, so the connect hangs.
            full = listener(0)
            servers.append(full)
            for _ in range(4):
                client = socket.socket()
                client.setblocking(False)
                client.connect_ex(full.getsockname())
                clients.append(client)
            time.sleep(0.2)
            hung_port = full.getsockname()[1]
            output, elapsed = silent_port(first, hung_port, second)
            self.assertEqual(f"silent={hung_port}", output)
            self.assertLess(elapsed, 4.5)
        finally:
            for item in clients + servers:
                item.close()

        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        for name in ("guest_start", "guest_relay_only"):
            function = re.search(r"(?ms)^" + name + r"\(\) [({]\n.*?^[)}]", setup).group()
            loop = function[function.rindex("while [[ ! -e $control/stop ]]"):]
            self.assertEqual(1, loop.count("find_silent_port"), name)
            self.assertNotRegex(loop, r"\blistening [\"$\d]|\btimeout \d", name)
        relay_check = re.search(r"(?ms)^relay_check\(\) \{\n.*?^\}", setup).group()
        self.assertNotRegex(relay_check, r"\blistening [\"$\d]")
        for message in ('"$name port $port stopped listening."', "'AscNet port 2335 stopped listening.'",
                        "'Outbound proxy stopped listening.'"):
            self.assertIn(message, setup)

    def test_a_starting_service_is_awaited_by_one_program_per_second(self):
        # Under proot every program start is slow and takes CPU time from the services that are starting: a wait checked
        # its port by starting two programs every 0.2 s. One program now checks every 0.05 s for up to a second.
        import socket
        import time

        def poll(*lines):
            with tempfile.TemporaryDirectory() as base:
                script = f"base={base}\ntimeout() {{ echo started >> {base}/programs; command timeout \"$@\"; }}\n" + "\n".join(lines) + \
                    f"\nprintf 'up=%s programs=%s\\n' \"$ports_up\" \"$(wc -l < {base}/programs)\"\n"
                started = time.monotonic()
                result = self.run_setup_helper("poll_ports", "set -u\n" + script)
                self.assertEqual(0, result.returncode, result.stderr)
                return result.stdout.strip().splitlines()[-1], time.monotonic() - started

        def free_port():
            probe = socket.socket()
            probe.bind(("127.0.0.1", 0))
            port = probe.getsockname()[1]
            probe.close()
            return port

        port, other = free_port(), free_port()
        late = f"python3 -c 'import socket, time; time.sleep(0.4); s = socket.socket(); s.bind((\"127.0.0.1\", {port})); s.listen(); time.sleep(3)' &"
        # The port opens 0.4 s in: seen by the same program, well before its 2 s are up.
        output, elapsed = poll("open_nap", late, "service=$!", f"poll_ports 2 $service {port}", "kill $service")
        self.assertEqual("up=1 programs=1", output)
        self.assertLess(elapsed, 1.8)
        # Ports count from the first on: the second, closed, ends the count.
        output, _ = poll("open_nap", late, "service=$!", "sleep 0.6", f"poll_ports 1 $service {port} {other}", "kill $service")
        self.assertEqual("up=1 programs=1", output)
        # The service ends, or a stop is asked for: the check ends at once instead of after its window.
        output, elapsed = poll("open_nap", "sleep 0.3 & service=$!", f"poll_ports 5 $service {other}")
        self.assertEqual("up=0 programs=1", output)
        self.assertLess(elapsed, 2.5)
        output, elapsed = poll("open_nap", "control=$base", "( sleep 0.3; : > $base/stop ) &", "sleep 30 & service=$!",
                               f"poll_ports 5 $service {other}", "kill $service")
        self.assertEqual("up=0 programs=1", output)
        self.assertLess(elapsed, 2.5)
        # Without the nap pipe there is no way to wait without a program: one check.
        output, elapsed = poll("sleep 30 & service=$!", f"poll_ports 5 $service {other}", "kill $service")
        self.assertEqual("up=0 programs=1", output)
        self.assertLess(elapsed, 1.5)
        # A connect that hangs (a listener whose backlog is full) cannot hold it past its timeout.
        full = socket.socket()
        full.bind(("127.0.0.1", 0))
        full.listen(0)
        clients = []
        try:
            for _ in range(4):
                client = socket.socket()
                client.setblocking(False)
                client.connect_ex(full.getsockname())
                clients.append(client)
            time.sleep(0.2)
            output, elapsed = poll("open_nap", "sleep 30 & service=$!", f"poll_ports 1 $service {full.getsockname()[1]}", "kill $service")
            self.assertEqual("up=0 programs=1", output)
            self.assertLess(elapsed, 4.5)
        finally:
            for item in clients + [full]:
                item.close()

        # wait_listening itself, with the real check: a service up after 1.2 s takes two or three programs, not a dozen.
        port = free_port()
        with tempfile.TemporaryDirectory() as base:
            result = self.run_setup_helper("wait_listening", f"""
base={base}
die() {{ echo "$*" >&2; exit 1; }}
process_alive() {{ kill -0 "$1" 2>/dev/null; }}
timeout() {{ echo started >> {base}/programs; command timeout "$@"; }}
open_nap
python3 -c 'import socket, time; time.sleep(1.2); s = socket.socket(); s.bind(("127.0.0.1", {port})); s.listen(); time.sleep(5)' &
wait_listening Test $! 10 {port} && echo online
kill $!
echo "programs=$(wc -l < {base}/programs)"
""")
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertIn("online", result.stdout)
            programs = int(result.stdout.split("programs=")[1])
            self.assertLessEqual(programs, 3)

    def test_ports_in_use_before_a_start_are_found_by_one_program(self):
        import socket
        import time

        def free_port():
            probe = socket.socket()
            probe.bind(("127.0.0.1", 0))
            port = probe.getsockname()[1]
            probe.close()
            return port

        def busy(*ports, prelude=""):
            with tempfile.TemporaryDirectory() as base:
                body = (f"base={base}\ntimeout() {{ echo started >> {base}/programs; command timeout \"$@\"; }}\n"
                        "listening() { timeout 1 bash -c ': </dev/tcp/127.0.0.1/$1' _ \"$1\" 2>/dev/null; }\n" + prelude
                        + "find_busy_port " + " ".join(map(str, ports))
                        + f"\nprintf 'busy=%s programs=%s\\n' \"$busy_port\" \"$(wc -l < {base}/programs)\"\n")
                result = self.run_setup_helper("find_busy_port", "set -u\n" + body)
                self.assertEqual(0, result.returncode, result.stderr)
                return result.stdout.strip()

        server = socket.socket()
        server.bind(("127.0.0.1", 0))
        server.listen()
        try:
            open_port, closed, other = server.getsockname()[1], free_port(), free_port()
            self.assertEqual("busy= programs=1", busy(closed, other))
            self.assertEqual(f"busy={open_port} programs=1", busy(closed, open_port, other))
            self.assertEqual(f"busy={open_port} programs=1", busy(open_port, closed))
            # A check that runs out of time (here: bash too slow to start) goes on port by port, and still finds it.
            slow = "timeout() { echo started >> $base/programs; if [[ $1 == 3 ]]; then return 124; fi; command timeout \"$@\"; }\n"
            self.assertEqual(f"busy={open_port} programs=3", busy(closed, open_port, prelude=slow))
            self.assertEqual("busy= programs=3", busy(closed, other, prelude=slow))
        finally:
            server.close()

    def test_a_stopped_service_is_noticed_at_once(self):
        # A stop waits for each service in turn (AscNet, the relay, MongoDB), and a restart or an update waits for the stop.
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        functions = "\n".join(re.search(r"(?ms)^" + name + r"\(\) \{\n.*?^\}", setup).group()
                              for name in ("process_alive", "nap", "open_nap", "wait_until_stopped", "stop_child"))
        with tempfile.TemporaryDirectory() as base:
            script = "set -Eeuo pipefail\n" + diagnostics(setup) + functions + f"""
base={base}
sleep() {{ echo sleep >> {base}/programs; command sleep "$@"; }}
service_line() {{ :; }}
open_nap
python3 -c 'import signal, sys, time; signal.signal(signal.SIGTERM, lambda *a: sys.exit(0)); time.sleep(30)' &
service=$!
command sleep 0.5
began=$EPOCHREALTIME
stop_child Test "$service"
echo "took=$(( (${{EPOCHREALTIME/./}} - ${{began/./}}) / 1000 )) code=$stopped_code"
"""
            result = subprocess.run(["bash", "-c", script], capture_output=True, text=True, timeout=30)
            self.assertEqual(0, result.returncode, result.stderr)
            took, code = re.search(r"took=(\d+) code=(\S+)", result.stdout).groups()
            self.assertEqual("0", code)
            self.assertLess(int(took), 150)
            self.assertFalse(Path(base, "programs").exists())

    def test_a_silent_relay_port_restarts_the_relay(self):
        stubs = """
die() { echo "$*" >&2; exit 1; }
process_alive() { kill -0 "$1" 2>/dev/null; }
stop_child() { kill "$2"; wait "$2" 2>/dev/null || true; echo "stopped:$1"; }
relay_launch() { sleep 30 & relay_pid=$!; echo launched; }
relay_wait() { echo waited; }
sleep 30 &
relay_pid=$! relay_restarts=0 relay_restarted_at=0 logs=/tmp
"""
        quiet = self.run_setup_helper("relay_check", stubs + "silent_port=27017\nrelay_check 0\nsilent_port=\nrelay_check 0\nkill $relay_pid\n")
        self.assertEqual(0, quiet.returncode, quiet.stderr)
        self.assertNotIn("launched", quiet.stdout)
        silent = self.run_setup_helper("relay_check", stubs + "silent_port=18084\nrelay_check 0\nkill $relay_pid\n")
        self.assertEqual(0, silent.returncode, silent.stderr)
        self.assertEqual(["stopped:Relay", "launched", "waited"], silent.stdout.split())
        self.assertIn("starting it again (1 of 3)", silent.stderr)

    def test_a_start_takes_over_from_a_server_whose_termux_session_was_closed(self):
        with tempfile.TemporaryDirectory() as root:
            body = f"""
root={root}
die() {{ echo "$*" >&2; exit 1; }}
verify_runtime() {{ :; }}
base=$root/base app=$root/app
mkdir -p "$root/mnt/infinite-loop-control" "$base"
# The server left running: it holds run.lock until it sees the stop request, and removes the request as it exits.
( exec 9>"$base/run.lock"; flock 9; while [[ ! -e $root/mnt/infinite-loop-control/stop ]]; do sleep .1; done; rm -f "$root/mnt/infinite-loop-control/stop" ) &
orphan=$!
sleep .3
runtime_control
echo "took over"
kill -0 "$orphan" 2>/dev/null && echo "orphan still running" || true
[[ ! -e $root/mnt/infinite-loop-control/stop ]] && echo "stop request cleared"
"""
            result = self.run_setup_helper("runtime_control", "trap 'echo failed at $LINENO >&2' ERR\n" + body)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertIn("took over", result.stdout)
            self.assertNotIn("orphan still running", result.stdout)
            self.assertIn("stop request cleared", result.stdout)
            self.assertIn("closed Termux session", result.stderr)
            # A stop the player asks for while the start waits is kept for the new start.
            asked = f"""
root={root}/asked
die() {{ echo "$*" >&2; exit 1; }}
verify_runtime() {{ :; }}
base=$root/base app=$root/app
mkdir -p "$root/mnt/infinite-loop-control" "$base"
( exec 9>"$base/run.lock"; flock 9; while [[ ! -e $root/mnt/infinite-loop-control/stop ]]; do sleep .1; done; : > "$root/mnt/infinite-loop-control/stop"; sleep .2 ) &
sleep .3
runtime_control
[[ -e $root/mnt/infinite-loop-control/stop ]] && echo "stop kept"
"""
            asked_result = self.run_setup_helper("runtime_control", asked)
            self.assertEqual(0, asked_result.returncode, asked_result.stderr)
            self.assertIn("stop kept", asked_result.stdout)
            # A server that never lets go is still reported, not fought over.
            stuck = f"""
root={root}/stuck
die() {{ echo "$*" >&2; exit 1; }}
base=$root/base app=$root/app
mkdir -p "$root/mnt/infinite-loop-control" "$base"
( exec 9>"$base/run.lock"; flock 9; sleep 5 ) &
sleep .3
INFINITE_LOOP_TAKEOVER_SECONDS=1 runtime_control
"""
            stuck_result = self.run_setup_helper("runtime_control", stuck)
            self.assertNotEqual(0, stuck_result.returncode)
            self.assertIn("Already running.", stuck_result.stderr)

    def run_status_json(self, verify, install_running=False):
        """setup.sh status --json against an installed release, with the guest check ending as `verify` says."""
        with tempfile.TemporaryDirectory() as root:
            root = Path(root)
            release = root / "home/.local/share/infinite-loop/releases/runtime.a1b2c3d4"
            (release / "server").mkdir(parents=True)
            (release / "server/.runtime-verified").write_text("verified\n", encoding="utf-8")
            (release / "version").write_text("1.8.5\n", encoding="utf-8")
            (root / "home/.local/share/infinite-loop/current").symlink_to("releases/runtime.a1b2c3d4")
            tools = root / "bin"
            tools.mkdir()
            # timeout stands in for the whole guest check: 124 is what it returns when the check ran out of time.
            (tools / "timeout").write_text(f"#!/usr/bin/env bash\nexit {verify}\n", encoding="utf-8")
            (tools / "proot-distro").write_text("#!/usr/bin/env bash\nexit 0\n", encoding="utf-8")
            for tool in tools.iterdir():
                tool.chmod(0o755)
            env = dict(os.environ, HOME=str(root / "home"), PATH=f"{tools}{os.pathsep}{os.environ['PATH']}")
            command = ["bash", str(ANDROID / "setup.sh"), "status", "--json"]
            if not install_running:
                return subprocess.run(command, env=env, capture_output=True, text=True, timeout=60)
            # An install holds the runtime files (the components lock) for as long as it runs.
            import fcntl
            (root / "home/.cache").mkdir(parents=True)
            with open(root / "home/.cache/infinite-loop-components.lock", "w") as lock:
                fcntl.flock(lock, fcntl.LOCK_EX)
                return subprocess.run(command, env=env, capture_output=True, text=True, timeout=60)

    def test_a_server_check_that_runs_out_of_time_does_not_call_the_server_missing(self):
        # The launcher asks this every time it comes to the front. On a busy phone (the game running) the guest check can
        # take longer than its 25 seconds: "not installed" then put the setup screen with "Install server" back up.
        self.assertEqual('{"installed":true,"version":"1.8.5"}', self.run_status_json(0).stdout.strip())
        for ran_out in (124, 137):
            result = self.run_status_json(ran_out)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertEqual('{"installed":true,"version":"1.8.5","verified":false}', result.stdout.strip())
        # A check that ran and failed still says so.
        self.assertEqual('{"installed":false}', self.run_status_json(1).stdout.strip())

    @unittest.skipUnless(shutil.which("flock"), "flock unavailable")
    def test_the_server_status_during_an_install_answers_with_the_release_in_place(self):
        # Asked while an update installs (the launcher restarted meanwhile): no answer made the launcher show its first
        # Termux steps again, as if Termux had been reset.
        result = self.run_status_json(1, install_running=True)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual('{"installed":true,"version":"1.8.5","verified":false}', result.stdout.strip())

    def test_a_passed_server_check_is_remembered_until_the_runtime_changes(self):
        # status --json is asked every time the launcher comes to the front; its guest check (a proot login running MongoDB,
        # Python with its packages, pip and .NET) costs seconds of the phone's CPU each time.
        import time
        with tempfile.TemporaryDirectory() as root:
            root = Path(root)
            home = root / "home"
            termux = home / ".local/share/infinite-loop"
            release = termux / "releases/runtime.a1b2c3d4"
            server = release / "server"
            for folder in ("Configs", "table", "mongo/usr/bin"):
                (server / folder).mkdir(parents=True)
            (termux / "control").mkdir()
            (server / ".runtime-verified").write_text("verified\n", encoding="utf-8")
            (server / "AscNet.dll").write_text("x", encoding="utf-8")
            (server / "relay.py").write_text("", encoding="utf-8")
            (server / "mongo/usr/bin/mongod").write_text("", encoding="utf-8")
            (release / "version").write_text("1.8.5\n", encoding="utf-8")
            script = root / "setup.sh"
            script.write_text((ANDROID / "setup.sh").read_text(encoding="utf-8").replace("/sdcard/Download", (root / "shared").as_posix()),
                              encoding="utf-8")
            (release / "setup.sh").symlink_to(script)
            (termux / "current").symlink_to("releases/runtime.a1b2c3d4")
            rootfs = root / "usr/var/lib/proot-distro/containers/infinite-loop/rootfs"
            venv = rootfs / "root/.local/share/infinite-loop/venvs/runtime.x1"
            for folder in ("bin", "lib", "usr/bin", "usr/lib", "usr/share"):
                (venv / folder if folder in ("bin", "lib") else rootfs / folder).mkdir(parents=True, exist_ok=True)
            (venv / "bin/python").symlink_to("/usr/bin/python3.12")
            (server / ".venv").symlink_to("/root/.local/share/infinite-loop/venvs/runtime.x1")
            nested_dependencies = (venv / "lib/python3.12/site-packages/UnityPy/__init__.py",
                                   rootfs / "usr/share/dotnet/shared/Microsoft.AspNetCore.App/8.0.0/Microsoft.AspNetCore.dll")
            for dependency in nested_dependencies:
                dependency.parent.mkdir(parents=True)
                dependency.write_text("dependency", encoding="utf-8")
            tools = root / "bin"
            tools.mkdir()
            # timeout stands in for the whole guest check, as in run_status_json; each run is counted.
            (tools / "timeout").write_text(f"#!/usr/bin/env bash\necho run >> {root}/checks\nexit $(cat {root}/verify)\n", encoding="utf-8")
            (tools / "proot-distro").write_text("#!/usr/bin/env bash\nexit 1\n", encoding="utf-8")
            for tool in tools.iterdir():
                tool.chmod(0o755)
            env = dict(os.environ, HOME=str(home), PREFIX=str(root / "usr"), PATH=f"{tools}{os.pathsep}{os.environ['PATH']}")
            cache = termux / "control/status-verified"

            def status(verify=0):
                (root / "verify").write_text(str(verify), encoding="utf-8")
                before = len((root / "checks").read_text().split()) if (root / "checks").exists() else 0
                result = subprocess.run(["bash", str(script), "status", "--json"], env=env, capture_output=True, text=True, timeout=60)
                self.assertEqual(0, result.returncode, result.stderr)
                after = len((root / "checks").read_text().split()) if (root / "checks").exists() else 0
                return result.stdout.strip(), after - before

            installed = '{"installed":true,"version":"1.8.5"}'
            self.assertEqual((installed, 1), status())
            self.assertTrue(cache.is_file())
            self.assertEqual((installed, 0), status())
            self.assertEqual((installed, 0), status())
            # A changed server file, Python runtime, or guest system: checked again.
            for changed in (server / "AscNet.dll", venv / "lib", rootfs / "usr/lib"):
                with self.subTest(changed=changed.name):
                    stamp = changed.stat().st_mtime + 5
                    os.utime(changed, (stamp, stamp))
                    self.assertEqual((installed, 1), status())
                    self.assertEqual((installed, 0), status())
            for dependency in nested_dependencies:
                with self.subTest(missing=dependency.name):
                    dependency.unlink()
                    self.assertEqual(('{"installed":false}', 1), status(1))
                    self.assertFalse(cache.exists())
                    dependency.write_text("dependency", encoding="utf-8")
                    self.assertEqual((installed, 1), status())
                    self.assertEqual((installed, 0), status())
            # A check that failed is not remembered, and forgets the one before it.
            os.utime(server / "AscNet.dll", (time.time() + 20, time.time() + 20))
            self.assertEqual(('{"installed":false}', 1), status(1))
            self.assertFalse(cache.exists())
            self.assertEqual((installed, 1), status())
            # One that ran out of time is not remembered either.
            cache.unlink()
            self.assertEqual(('{"installed":true,"version":"1.8.5","verified":false}', 1), status(124))
            self.assertEqual((installed, 1), status())
            self.assertEqual((installed, 0), status())
            # After 12 hours the check runs again.
            lines = cache.read_text().splitlines()
            cache.write_text("\n".join([f"checked {int(time.time()) - 43201}"] + lines[1:]) + "\n")
            self.assertEqual((installed, 1), status())
            self.assertEqual((installed, 0), status())
            # A start that failed: the next status check runs in full.
            started = subprocess.run(["bash", str(script), "start"], env=env, capture_output=True, text=True, timeout=60)
            self.assertNotEqual(0, started.returncode)
            self.assertFalse(cache.exists())
            self.assertEqual((installed, 1), status())
            # Without a guest system to describe (proot-distro's folder elsewhere), every status check runs in full.
            env["PREFIX"] = str(root / "elsewhere")
            self.assertEqual((installed, 1), status())
            self.assertEqual((installed, 1), status())

    def test_an_install_takes_over_from_a_server_whose_termux_session_was_closed(self):
        # The update and the first install hold the Termux-side runtime lock, so a run.lock holder is a server left behind
        # by a closed Termux session: without a takeover every update ended as "busy" until the phone restarted.
        with tempfile.TemporaryDirectory() as root:
            prelude = """
die() { echo "$*" >&2; exit 1; }
install_guest_packages() { echo installing; exit 0; }
base=$root/base
mkdir -p "$root/mnt/infinite-loop-control" "$base"
"""
            body = f"root={root}" + prelude + """
printf 'local\\n' > "$root/mnt/infinite-loop-control/runtime-state"
( exec 9>"$base/run.lock"; flock 9; while [[ ! -e $root/mnt/infinite-loop-control/stop ]]; do sleep .1; done; rm -f "$root/mnt/infinite-loop-control/stop" ) &
orphan=$!
sleep .3
guest_install /tmp/payload "$base/app"
kill -0 "$orphan" 2>/dev/null && echo "orphan still running" || true
[[ ! -e $root/mnt/infinite-loop-control/stop ]] && echo "stop request cleared"
[[ ! -e $root/mnt/infinite-loop-control/runtime-state ]] && echo "runtime state cleared"
"""
            result = self.run_setup_helper("guest_install", body)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertIn("installing", result.stdout)
            self.assertNotIn("orphan still running", result.stdout)
            self.assertIn("stop request cleared", result.stdout)
            self.assertIn("runtime state cleared", result.stdout)
            self.assertIn("closed Termux session", result.stderr)
            # A holder that never lets go is still refused with the busy message, after a bounded wait.
            stuck = f"root={root}/stuck" + prelude + """
( exec 9>"$base/run.lock"; flock 9; sleep 5 ) &
sleep .3
INFINITE_LOOP_TAKEOVER_SECONDS=1 guest_install /tmp/payload "$base/app"
"""
            stuck_result = self.run_setup_helper("guest_install", stuck)
            self.assertNotEqual(0, stuck_result.returncode)
            self.assertIn("The server is running or being installed.", stuck_result.stderr)
            self.assertNotIn("installing", stuck_result.stdout)
            # A free run.lock installs at once, with no stop request written.
            free = f"root={root}/free" + prelude + """
guest_install /tmp/payload "$base/app"
[[ -e $root/mnt/infinite-loop-control/stop ]] && echo "stop requested" || true
"""
            free_result = self.run_setup_helper("guest_install", free)
            self.assertEqual(0, free_result.returncode, free_result.stderr)
            self.assertIn("installing", free_result.stdout)
            self.assertNotIn("stop requested", free_result.stdout)
            self.assertNotIn("closed Termux session", free_result.stderr)

    def test_the_guest_never_runs_termux_programs(self):
        # proot-distro puts Termux's bin directory on the guest PATH; a Termux python3 there cannot run in Ubuntu.
        with tempfile.TemporaryDirectory() as termux:
            fake = Path(termux) / "python3"
            fake.write_text("#!/bin/sh\necho termux >&2\nexit 127\n", encoding="utf-8")
            fake.chmod(0o755)
            setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
            entry = setup.index("if [[ ${1:-} == --guest ]]; then")
            prefix = setup[entry:setup.index("\n    base=", entry)]
            script = prefix.replace("if [[ ${1:-} == --guest ]]; then\n    shift", "", 1) + '\ncommand -v python3\n'
            result = subprocess.run(["bash", "-c", script], capture_output=True, text=True,
                                    env={**os.environ, "PATH": f"{termux}:{os.environ['PATH']}"})
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertNotIn(termux, result.stdout)
        self.assertIn("hash -r", setup[setup.index("install_guest_packages() ("):setup.index('rows=$(python3 - "$repo"')])

    def test_starting_needs_free_storage_and_says_how_much(self):
        prelude = 'die() { echo "$*" >&2; exit 1; }\nbase=/data\n'
        fake_df = 'df() {{ printf "%s\\n" "Filesystem 1024-blocks Used Available Capacity Mounted" "/dev/x 9999999 1 {kb} 1% /data"; }}\n'
        low = self.run_setup_helper("need_free_space", prelude + fake_df.format(kb=100 * 1024) + "need_free_space\necho started")
        self.assertNotEqual(0, low.returncode)
        self.assertIn("No space left on device: 100 MB free, 256 MB needed to start the server.", low.stderr)
        self.assertNotIn("started", low.stdout)
        enough = self.run_setup_helper("need_free_space", prelude + fake_df.format(kb=300 * 1024) + "need_free_space\necho started")
        self.assertEqual(0, enough.returncode, enough.stderr)
        # Not knowing is no reason to refuse.
        unknown = self.run_setup_helper("need_free_space", prelude + "df() { return 1; }\nneed_free_space\necho started")
        self.assertEqual(0, unknown.returncode, unknown.stderr)
        self.assertIn("started", unknown.stdout)
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        for name in ("guest_start() {", "guest_maintenance() ("):
            body = setup[setup.index(name):]
            self.assertLess(body.index("need_free_space"), body.index("start_database"))

    def test_relay_only_rejects_empty_server_before_starting(self):
        result = self.run_setup_helper("guest_relay_only", "die() { echo \"$*\" >&2; exit 1; }\nruntime_control() { echo started; }\nguest_relay_only ''")
        self.assertNotEqual(0, result.returncode)
        self.assertIn("Invalid public server address", result.stderr)
        self.assertNotIn("started", result.stdout)

    def test_existing_proot_is_reused_or_reported_broken(self):
        for scenario in ("usable", "broken", "missing"):
            with self.subTest(scenario=scenario):
                result = self.run_setup_helper("ensure_distro", f'''distro=infinite-loop
script_dir=$(mktemp -d)
{re.search(r"(?ms)^install_ubuntu\(\) \{\n.*?^\}\n", (ANDROID / "setup.sh").read_text(encoding="utf-8")).group(0)}
phase() {{ :; }}
need_network() {{ :; }}
termux_install() {{ echo "UPGRADE:$*"; }}
proot-distro() {{
  case "$1" in
    login) [[ {scenario} == usable ]] || {{ echo original-login-error >&2; return 1; }} ;;
    list) [[ {scenario} == missing ]] || printf ' * infinite-loop\\n * ubuntu\\n' ;;
    install) echo "INSTALL:$2:$4" ;;
  esac
}}
ensure_distro
''')
                if scenario == "broken":
                    self.assertNotEqual(result.returncode, 0)
                    self.assertIn("original-login-error", result.stderr)
                    self.assertNotIn("INSTALL:", result.stdout)
                else:
                    self.assertEqual(result.returncode, 0, result.stderr)
                    self.assertEqual("INSTALL:ubuntu:24.04:infinite-loop" in result.stdout, scenario == "missing")
                    # A proot-distro that is not the Python one (version 4) is upgraded before a first install only.
                    self.assertEqual("UPGRADE:proot-distro" in result.stdout, scenario == "missing")

    def test_runtime_replacement_and_failed_build(self):
        self.require_real_symlinks()
        for scenario in ("success", "failed"):
            with self.subTest(scenario=scenario):
                result = self.run_setup_helper("guest_install", f'''root=$(mktemp -d)
trap 'rm -rf -- "$root"' EXIT
base=$root/base; app=$base/app
mkdir -p "$app/mongo/usr/bin" "$base/venvs/runtime.old" "$base/venvs/runtime.stale" "$base/db" "$base/Mods"
printf old > "$base/venvs/runtime.old/marker"
touch "$app/AscNet.dll" "$base/db/save" "$base/Mods/custom"
printf x > "$app/AscNet.dll"
touch "$app/mongo/usr/bin/mongod"; chmod +x "$app/mongo/usr/bin/mongod"
ln -s "$base/venvs/runtime.old" "$app/.venv"
mkdir -p "$root/src/Configs" "$root/src/table"
printf new > "$root/src/AscNet.dll"; touch "$root/src/relay.py"
tar -czf "$root/payload.tgz" -C "$root/src" .
mkdir -p "$root/mnt/guest-debs" "$root/mnt/mod-builder" "$root/mnt/infinite-loop-stage"
fixture_package=mongodb-org-server_7.0_arm64.deb
printf bundled > "$root/mnt/guest-debs/$fixture_package"
touch "$root/mnt/mod-builder/requirements.lock"
fixture_hash=$(sha256sum < "$root/mnt/guest-debs/$fixture_package" | cut -d' ' -f1)
python3() {{ printf '%s\\t%s\\t7.0\\n' "$fixture_package" "$fixture_hash"; }}
dpkg-deb() {{
  if [[ $1 == -f ]]; then echo 7.0; return; fi
  mkdir -p "$3/usr/bin"
  cp "$2" "$3/usr/bin/mongod"
}}
flock() {{ :; }}
install_guest_packages() {{ :; }}
phase() {{ printf '%s\\n' "$1"; }}
die() {{ echo "$*" >&2; exit 1; }}
install_python_runtime() {{ [[ {scenario} != failed ]]; }}
verify_runtime() {{ :; }}
set +e
(set -e; guest_install "$root/payload.tgz" "$app")
status=$?
set -e
test -f "$base/db/save"
test -f "$base/Mods/custom"
if [[ {scenario} == success ]]; then
  test "$status" = 0
  candidate=$root/mnt/infinite-loop-stage/server
  test -e "$base/venvs/runtime.old/marker"
  test -d "$(readlink -f "$candidate/.venv")"
  test "$(cat "$app/AscNet.dll")" = x
  test "$(cat "$candidate/AscNet.dll")" = new
  test "$(cat "$candidate/mongo/usr/bin/mongod")" = bundled
  test -s "$candidate/.runtime-verified"
else
  test "$status" != 0
  test ! -e "$root/mnt/infinite-loop-stage/server/.runtime-verified"
  test -f "$app/.venv/marker"
  test "$(readlink -f "$app/.venv")" = "$base/venvs/runtime.old"
  test "$(cat "$app/AscNet.dll")" = x
fi
''')
                self.assertEqual(result.returncode, 0, result.stderr)

    def test_system_packages_are_verified_even_with_a_matching_stamp(self):
        prelude = r'''root=$(mktemp -d)
trap 'rm -rf -- "$root"' EXIT
mkdir -p "$root/mnt/guest-debs" "$root/var/lib"
for f in Packages install-roots.txt; do printf x > "$root/mnt/guest-debs/$f"; done
printf '{}' > "$root/mnt/guest-debs/MANIFEST.json"
manifest_id=$(sha256sum < "$root/mnt/guest-debs/MANIFEST.json" | cut -d' ' -f1)
python3() { if [[ $1 == -c ]]; then return 0; fi; echo python3 >> "$root/called"; printf 'pkg\t1\tpkg.deb\n'; }
dpkg-query() { printf 'install ok installed 1'; }
dpkg() { echo dpkg >> "$root/called"; [[ -e $root/healthy ]] || echo '??5.... /usr/bin/example'; }
apt-get() { echo apt-get >> "$root/called"; [[ " $* " == *" install "* ]] && touch "$root/healthy"; return 0; }
phase() { printf '%s\n' "$1"; }
die() { echo "$*" >&2; exit 1; }
dpkg_finish() { :; }
'''
        stamped = self.run_setup_helper("install_guest_packages", prelude + '''printf '%s\\n' "$manifest_id" > "$root/var/lib/infinite-loop-packages.id"
set +e
(install_guest_packages 1)
status=$?
set -e
test "$status" = 42
grep -q dpkg "$root/called"
install_guest_packages
grep -q apt-get "$root/called"
test -e "$root/healthy"
''')
        self.assertEqual(stamped.returncode, 0, stamped.stderr)
        missing_documentation = self.run_setup_helper("install_guest_packages", prelude + '''dpkg() { printf 'missing     /usr/share/doc/adduser/NEWS.Debian.gz\\nmissing     /usr/share/man/man8/adduser.8.gz\\n'; }
install_guest_packages 1
! grep -q apt-get "$root/called"
''')
        self.assertEqual(missing_documentation.returncode, 0, missing_documentation.stderr)
        repaired_with_missing_documentation = self.run_setup_helper("install_guest_packages", prelude + '''dpkg() { if [[ -e $root/healthy ]]; then echo 'missing     /usr/share/doc/adduser/NEWS.Debian.gz'; else echo 'missing     /usr/bin/example'; fi; }
install_guest_packages
test -e "$root/healthy"
''')
        self.assertEqual(repaired_with_missing_documentation.returncode, 0, repaired_with_missing_documentation.stderr)
        for difference in ('missing     /usr/bin/example', '??5??????  /usr/share/doc/adduser/NEWS.Debian.gz'):
            damaged = self.run_setup_helper("install_guest_packages", prelude + f'''dpkg() {{ echo '{difference}'; }}
apt-get() {{ return 0; }}
install_guest_packages
''')
            self.assertNotEqual(damaged.returncode, 0)
            self.assertIn(difference, damaged.stderr)
        remaining_difference = self.run_setup_helper("install_guest_packages", prelude + '''apt-get() { return 0; }
install_guest_packages
''')
        self.assertNotEqual(remaining_difference.returncode, 0)
        self.assertIn("??5.... /usr/bin/example", remaining_difference.stderr)
        failed_verification = self.run_setup_helper("install_guest_packages", prelude + '''dpkg() { echo 'verification command failed'; return 1; }
install_guest_packages
''')
        self.assertNotEqual(failed_verification.returncode, 0)
        self.assertIn("verification command failed", failed_verification.stderr)
        bad_version = self.run_setup_helper("install_guest_packages", prelude + '''dpkg-query() { printf 'install ok installed wrong'; }
install_guest_packages
''')
        self.assertNotEqual(bad_version.returncode, 0)
        self.assertIn("Package was not installed at the release version", bad_version.stderr)
        fresh = self.run_setup_helper("install_guest_packages", prelude + '''printf stale > "$root/var/lib/infinite-loop-packages.id"
touch "$root/healthy"
install_guest_packages
grep -q python3 "$root/called"
grep -q dpkg "$root/called"
! grep -q apt-get "$root/called"
''')
        self.assertEqual(fresh.returncode, 0, fresh.stderr)

    def test_install_unpacks_from_termux_and_the_guest_unpacks_only_as_a_fallback(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        host = setup[setup.index("unpack_payloads() {"):setup.index("debs=(--bind")]
        self.assertIn('dpkg-deb -x "$deb" "$stage/mongo"', host)
        self.assertIn('tar -xzpf "$payload" --no-same-owner -C "$stage/server"', host)
        self.assertIn('[[ -f $deb && $(sha256sum < "$deb" | cut -d\' \' -f1) == "$expected" ]] || return 1', host)
        self.assertIn(': > "$stage/.unpacked"', host)
        self.assertIn('if ! unpack_payloads 2>/dev/null; then rm -rf -- "$stage/server" "$stage/mongo" "$stage/.unpacked"; fi', host)
        guest = setup[setup.index("guest_install() ("):setup.index("enable_client_debug() {")]
        self.assertIn("if [[ -e $stage/.unpacked && -s $stage/server/AscNet.dll ]]; then", guest)
        self.assertIn('tar -xzf "$payload" --no-same-owner -C "$stage/server"', guest)

    def test_system_view_is_copied_natively_with_the_guest_snapshot_as_fallback(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        snapshot = setup[setup.index('rootfs=${PREFIX:-/data/data/com.termux/files/usr}'):setup.index("system_bind=()\n        bind_system")]
        self.assertIn('cp -a -- "$rootfs/usr" "$rootfs/etc" "$rootfs/var" "$stage/system/"', snapshot)
        self.assertIn("snapshot-system", snapshot)
        self.assertLess(snapshot.index("cp -a --"), snapshot.index("snapshot-system"))

    def test_start_skips_the_full_runtime_check_only_for_an_install_that_verified_itself(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        control = setup[setup.index("runtime_control() {"):setup.index("publish_runtime() {")]
        self.assertIn("if [[ -s $app/.runtime-verified ]]; then", control)
        self.assertIn("-x $app/.venv/bin/python", control)
        self.assertIn('verify_runtime "$app"', control)
        self.assertLess(control.index("-x $app/.venv/bin/python"), control.index('verify_runtime "$app"'))

    def require_real_symlinks(self):
        bash = str(Path("C:/Program Files/Git/bin/bash.exe")) if Path("C:/Program Files/Git/bin/bash.exe").exists() else shutil.which("bash")
        if not bash:
            self.skipTest("bash is unavailable")
        probe = subprocess.run([bash, "-c", 'd=$(mktemp -d); mkdir "$d/target"; ln -s "$d/target" "$d/link"; test -L "$d/link"; result=$?; rm -rf "$d"; exit "$result"'], capture_output=True)
        if probe.returncode:
            self.skipTest("bash does not provide real symlinks")

    def test_install_always_replaces_the_server_payload(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        install = setup[setup.index("guest_install() ("):setup.index("enable_client_debug() {")]
        self.assertNotIn("if [[ -s $app/AscNet.dll && -x $app/mongo/usr/bin/mongod ]]", install)
        self.assertIn('tar -xzf "$payload" --no-same-owner -C "$stage/server"', install)
        self.assertIn('["mongodb"]', install)
        self.assertIn('$(sha256sum < "$deb" | cut -d\' \' -f1) == "$expected" && $(dpkg-deb -f "$deb" Version) == "$version"', install)
        self.assertIn('dpkg-deb -x "$deb" "$stage/mongo"', install)
        self.assertIn('mv "$stage/mongo" "$stage/server/mongo"', install)
        self.assertIn('> "$stage/server/.runtime-verified"', install)
        self.assertIn('mv -Tf -- "$next" "$release"', setup)

    def test_mod_application_checks_shizuku_once_not_before_every_command(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        body = setup[setup.index("apply_mods() {"):setup.index("\nprune_releases() {")]
        self.assertRegex(body, r'rish/rish" \\\n\s+stop ')
        for verb in ("discover", "remove", "stage", "install"):
            with self.subTest(command=verb):
                self.assertRegex(body, rf'rish/rish" --verified \\\n\s+{verb} ')

    def test_the_database_keeps_a_small_cache_and_no_diagnostic_collector(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        body = setup[setup.index("start_database() {"):setup.index("# The relay does not need MongoDB")]
        start = body[body.index('"$mongod" --auth'):]
        start = start[:start.index("&\n")]
        self.assertIn("--wiredTigerCacheSizeGB 0.25", start)
        self.assertIn("--setParameter diagnosticDataCollectionEnabled=false", start)

    def test_shizuku_status_tells_stopped_from_unknown(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        body = setup[setup.index("shizuku-status)"):]
        body = body[:body.index(";;")]
        self.assertIn('-c id', body)
        self.assertIn("uid=2000(", body)
        self.assertIn("for attempt in 1 2 3", body)
        self.assertIn("Server is not running", body)
        self.assertIn("state=unknown", body)
        self.assertIn("state=running", body)

    def test_shizuku_status_finishes_when_a_rish_child_keeps_the_output_open(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            rish = root / ".local/share/infinite-loop/rish/rish"
            rish.parent.mkdir(parents=True)
            rish.write_text("#!/bin/sh\n"
                            "[ \"$RISH_APPLICATION_ID\" = com.termux ] && [ \"$1 $2\" = '-c id' ] || exit 1\n"
                            "sleep 10 &\necho $! > \"$HOME/child\"\n"
                            "echo 'uid=2000(shell)' >&2\nexit 0\n")
            rish.chmod(0o700)
            tmp = root / "tmp"
            tmp.mkdir()
            try:
                result = subprocess.run(["bash", str(ANDROID / "setup.sh"), "shizuku-status"],
                                        env=dict(os.environ, HOME=directory, TMPDIR=str(tmp)),
                                        capture_output=True, text=True, timeout=3)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertEqual("running", result.stdout.strip())
                self.assertEqual([], list(tmp.iterdir()))
            finally:
                if (root / "child").is_file():
                    try:
                        os.kill(int((root / "child").read_text()), 15)
                    except ProcessLookupError:
                        pass

    def test_shizuku_status_uses_the_last_retry_result(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            rish = root / ".local/share/infinite-loop/rish/rish"
            rish.parent.mkdir(parents=True)
            rish.write_text("#!/bin/sh\nsed -n '1p' \"$HOME/replies\" >&2\nsed -i '1d' \"$HOME/replies\"\nexit \"$PROBE_EXIT\"\n")
            rish.chmod(0o700)
            sleep = root / "sleep"
            sleep.write_text("#!/bin/sh\nexit 0\n")
            sleep.chmod(0o700)
            for last, code, expected in (("uid=0(root)", 0, "running"), ("uid=0(root)", 1, "unknown"),
                                         ("Server is not running", 1, "stopped"), ("permission denied", 1, "unknown")):
                with self.subTest(expected=expected):
                    replies = root / "replies"
                    replies.write_text("Server is not running\npermission denied\n" + last + "\n")
                    result = subprocess.run(["bash", str(ANDROID / "setup.sh"), "shizuku-status"], check=True,
                                            env=dict(os.environ, HOME=directory, PROBE_EXIT=str(code),
                                                     PATH=directory + os.pathsep + os.environ["PATH"]),
                                            capture_output=True, text=True, timeout=5)
                    self.assertEqual(expected, result.stdout.strip())
                    self.assertEqual("", replies.read_text())

    def test_mod_application_does_not_need_running_services(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        body = setup[setup.index("apply_mods() {"):setup.index("\nprune_releases() {")]
        self.assertNotIn("listening ", body)
        self.assertIn('"$python" -c "import UnityPy, Crypto"', body)
        self.assertIn("stage --package", body)
        self.assertIn("install --package", body)
        launcher = (ANDROID / "launcher/app/src/main/java/jp/cradle/link/MainActivity.java").read_text(encoding="utf-8")
        mod_entry = launcher[launcher.index("private void runTermuxMods("):launcher.index("private void", launcher.index("private void runTermuxMods(") + 1)]
        self.assertNotIn("onlineServices", mod_entry)
        self.assertNotIn("prepareVpn", mod_entry)
        self.assertIn("termuxReadyForCommand()", mod_entry)
        self.assertIn("TERMUX_RUN_PERMISSION", mod_entry)

    def test_no_game_server_connection_mod_is_built(self):
        # The relay points the game at the server; the MOD builder no longer rewrites the game's login address.
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        builder = (ANDROID.parent / "Scripts/pgr_gm_bundle.py").read_text(encoding="utf-8")
        for text in (setup, builder):
            self.assertNotIn("--gate-origin", text)
            self.assertNotIn("GATE_URL_CHECK", text)
        self.assertNotIn("GetLoginUrl", builder)

    def test_setup_installs_and_runs_modctl(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        self.assertIn('runtime/modctl.py', setup)
        self.assertIn('runtime/rish/rish_shizuku.dex', setup)
        self.assertIn('mod-probe)', setup)
        self.assertIn('mod-install|mod-remove)', setup)
        self.assertIn('mod-apply)', setup)
        self.assertIn('bundle_args=(--bundle "$3")', setup)
        self.assertIn('pgr_gm_bundle.py', setup)
        self.assertIn('"$termux_dir/Mods"', setup)
        self.assertIn("ASCNET_GATE_FALLBACK_USERNAME='player' ASCNET_ANDROID_LOCAL_MODE=1", setup)
        self.assertIn("unitypy-1.25.2-cp312-cp312-linux_aarch64.whl", setup)
        self.assertIn("requirements.lock", setup)
        self.assertIn("--require-hashes", setup)
        self.assertIn("pip check", setup)
        self.assertNotIn("pip install --upgrade pip", setup)
        self.assertIn("moddetect-aarch64", setup)
        self.assertNotIn("build-essential", setup)
        self.assertNotIn("python3-dev", setup)
        self.assertNotIn("e6b53fac297abd1a.uab", setup)

    def test_pack_includes_runtime(self):
        pack = (ANDROID / "pack.ps1").read_text(encoding="utf-8")
        self.assertIn("runtime", pack)
        self.assertIn("pgr_gm_bundle.py", pack)
        self.assertIn("'Mods'", pack)
        self.assertIn("runtime", pack)

    def test_setup_phase_order_is_stable(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        for phases in (("Dependencies installed", "Runtime verified"), ("MongoDB online", "Relay online", "AscNet online")):
            positions = [setup.index(phase) for phase in phases]
            self.assertEqual(sorted(positions), positions)
        self.assertLess(setup.index('mv -Tf -- "$next" "$release"'), setup.index("phase 'Setup complete'"))


    def test_setup_and_start_failures_are_logged(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        self.assertNotIn("local control=/mnt/infinite-loop-control", setup)
        self.assertIn("status=failed", setup)
        self.assertIn("line=%s", setup)
        self.assertIn("command=%s", setup)
        self.assertIn('MongoDB:$db_pid:27017', setup)
        self.assertIn('relay_check "$tick"', setup)
        self.assertIn('did not stay up after 3 restarts', setup)
        self.assertIn('AscNet:$game_pid:8080', setup)
        self.assertIn('$name exited unexpectedly (exit $code)', setup)
        self.assertIn('install|start|relay-only|maintenance|client-log|mod-probe|mod-install|mod-remove|mod-apply|cdn-audit|cdn-apply)', setup)
        self.assertIn('rm -f -- "$work_log" "$share/$log_name.log"', setup)
        self.assertIn('| tee -a "$work_log" | trace_filter', setup)
        self.assertIn('cp -f -- "$work_log" "$share/$1" 2>/dev/null || true', setup)
        self.assertIn('[[ $log_name != start-cradle && $log_name != cdn-audit && $log_name != cdn-apply ]]', setup)
        self.assertIn('--bind "$log_dir:/mnt/infinite-loop-logs"', setup)
        self.assertIn('> "$logs/relay.log"', setup)
        self.assertIn('> "$logs/mongodb.log"', setup)
        self.assertIn('client-log)', setup)
        self.assertIn('publish "$log_name.log"', setup)
        self.assertIn('if ! detect_output=$(python3', setup)
        self.assertIn('printf \'%s\\n\' "$detect_output" >&2', setup)

    def test_install_needs_nothing_from_the_network_inside_the_guest(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        guest = setup[setup.index("install_python_runtime() {"):setup.index("enable_client_debug() {")]
        # Python wheels and Ubuntu packages come from the release, never from PyPI or the Ubuntu mirrors.
        self.assertIn("--no-index --find-links /mnt/mod-builder/wheels", guest)
        self.assertIn("--require-hashes", guest)
        self.assertIn("Dir::Etc::sourcelist", guest)
        self.assertIn("file:%s ./", guest)
        for network in ("curl", "wget", "apt-cache", "pgp.mongodb.com", "repo.mongodb.org", "ports.ubuntu.com", "pypi.org",
                        "gpg --", "apt-get download", "apt-get satisfy"):
            self.assertNotIn(network, guest)
        self.assertNotIn("apt-get install -y --no-install-recommends curl", setup)
        # What still needs Termux's network is checked first, in seconds, with a message that names the host.
        self.assertIn("--connect-timeout 5 --max-time 10", setup)
        self.assertIn("Network check failed: could not resolve host", setup)
        self.assertIn("need_network 'Ubuntu image'", setup)
        # Termux packages and the Ubuntu image come from the release first; pkg and the download are only the fallback.
        self.assertIn('if (( ${#packages[@]} )); then termux_install "${packages[@]}"; fi', setup)
        self.assertIn("printf 'deb [trusted=yes] file:%s ./\\n' \"$repo\" > \"$state/sources.list\"", setup)
        self.assertIn('pkg install -y "$@" || status=$?', setup)
        self.assertIn('proot-distro install "$image" --name "$distro" && return 0', setup)
        self.assertIn("command -v flock >/dev/null || termux_install util-linux", setup)
        self.assertNotIn('> "$sources"', setup)
        self.assertIn('debs=(--bind "$script_dir/runtime/debs:/mnt/guest-debs")', setup)
        self.assertIn('install -m 0600 "$script_dir"/runtime/wheels/*.whl', setup)
        bundle = ast.parse((ANDROID / "debbundle.py").read_text(encoding="utf-8"))
        roots = next(ast.literal_eval(node.value) for node in bundle.body
                     if isinstance(node, ast.Assign) and any(isinstance(target, ast.Name) and target.id == "ROOTS"
                                                            for target in node.targets))
        self.assertIn("aspnetcore-runtime-8.0", roots)
        self.assertNotIn("aspnetcore-runtime-10.0", roots)
        self.assertIn('read -r -a roots < "$repo/install-roots.txt"', guest)
        self.assertIn('manifest["packages"]', guest)
        self.assertIn('apt-get "${apt[@]}" install -y --reinstall --allow-downgrades --no-install-recommends "${repairs[@]}"', guest)
        self.assertNotIn("aspnetcore-runtime-10.0", setup)

    def test_the_bundled_ubuntu_image_is_installed_only_when_its_checksum_matches(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        function = diagnostics(setup) + re.search(r"(?ms)^install_ubuntu\(\) \{\n.*?^\}\n", setup).group(0)
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            rootfs = root / "runtime/termux/rootfs"
            rootfs.mkdir(parents=True)
            image = rootfs / "ubuntu-24.04.oci.tar.gz"
            image.write_bytes(b"image")
            (rootfs / "ubuntu-24.04.oci.tar.gz.sha256").write_text(hashlib.sha256(b"image").hexdigest() + "  x\n")
            script = function + """
proot-distro() { printf '%s\\n' "$*" >> "$script_dir/calls"; [[ $2 == ubuntu:24.04 || -z ${refuse:-} ]]; }
need_network() { :; }
install_ubuntu
"""
            for content, refuse, expected in ((b"image", "", [f"install {image} --name il"]),
                                              (b"image", "1", [f"install {image} --name il", "install ubuntu:24.04 --name il"]),
                                              (b"other", "", ["install ubuntu:24.04 --name il"])):
                with self.subTest(content=content, refuse=refuse):
                    image.write_bytes(content)
                    (root / "calls").unlink(missing_ok=True)
                    result = subprocess.run(["bash", "-c", script], capture_output=True, text=True, timeout=10,
                                            env=dict(os.environ, script_dir=str(root), distro="il", refuse=refuse))
                    self.assertEqual(0, result.returncode, result.stderr)
                    self.assertEqual(expected, (root / "calls").read_text().splitlines())

    def test_an_interrupted_package_install_is_finished_before_apt_runs(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        function = diagnostics(setup) + re.search(r"(?ms)^dpkg_finish\(\) \{\n.*?^\}\n", setup).group(0)
        for audit, expected in (("", []), ("The following packages are only half configured", ["--force-confdef --force-confold --configure -a"])):
            with self.subTest(audit=audit):
                script = function + f"""
calls=()
dpkg() {{ if [[ $1 == --audit ]]; then printf '%s' '{audit}'; else calls+=("$*"); fi; }}
dpkg_finish
printf '%s\\n' "${{calls[@]}}"
"""
                result = subprocess.run(["bash", "-c", script], capture_output=True, text=True, timeout=10)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertEqual(expected, [line for line in result.stdout.splitlines() if line])
        # In Termux before the bundled packages, and in the guest before each package install.
        self.assertLess(setup.index("        dpkg_finish\n        if apt-get"), setup.index('pkg install -y "$@"'))
        self.assertEqual(2, setup[setup.index("install_guest_packages() ("):setup.index("guest_install() (")].count("dpkg_finish"))

    def test_one_database_folder_is_never_created_or_removed_by_install(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        self.assertEqual(4, setup.count('"$base/db"'),
                         "only mkdir, both mongod modes and the leftover-process match name the database folder")
        self.assertNotIn('"$base/db"', setup[setup.index("guest_install()"):setup.index("enable_client_debug()")])
        self.assertNotRegex(setup, r"rm[^\n]*\bdb\b")
        self.assertNotRegex(setup, r"mv[^\n]*/db\b")

    def test_runtime_recovery_contract(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        self.assertNotIn('rm -rf "$termux_dir/Mods"', setup)
        self.assertIn('for managed_mod in "$script_dir"/Mods/*', setup)
        self.assertIn('cp -R -- "$managed_mod" "$stage/Mods/"', setup)
        self.assertNotIn('Incomplete runtime exists at $app', setup)
        self.assertIn('snapshot-system', setup)
        self.assertIn('mv -Tf -- "$next" "$release"', setup)
        self.assertIn('new_venv=', setup)
        self.assertIn('sys.version_info[:2] == (3, 12)', setup)
        self.assertIn('platform.machine() in ("aarch64", "arm64")', setup)
        self.assertIn('verify_runtime "$app"', setup[setup.index('runtime_control()'):])
        self.assertNotIn('mongodb.log.tmp', setup)
        self.assertNotIn('relay.log.tmp', setup)
        self.assertIn('[[ -d $logs ]] || logs=$base', setup)
        self.assertIn('BASH_LINENO[0]', setup)
        self.assertNotIn('login "$distro" -- /usr/bin/true 2>/dev/null', setup)

    def test_service_exit_reports_status(self):
        git_bash = Path("C:/Program Files/Git/bin/bash.exe")
        bash = str(git_bash) if git_bash.exists() else shutil.which("bash")
        if not bash:
            self.skipTest("bash is unavailable")
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        helpers = setup[setup.index("failure() {"):setup.index("phase() {")]
        script = "current_phase=test\n" + helpers + "\nbash -c 'exit 7' & pid=$!\nwaited=0\nwhile process_alive $pid; do sleep 0.01; done\nservice_exited TestService $pid\n"
        result = subprocess.run([bash, "-c", script], text=True, encoding="utf-8", errors="replace", capture_output=True, timeout=10)
        self.assertEqual(1, result.returncode)
        self.assertIn("TestService exited unexpectedly (exit 7)", result.stderr)

    def test_start_enables_client_debug_for_mods(self):
        import json, sys, tempfile
        with tempfile.TemporaryDirectory() as directory:
            app = Path(directory)
            (app / ".venv" / "bin").mkdir(parents=True)
            (app / "Configs").mkdir()
            python = app / ".venv" / "bin" / "python"
            python.write_text('#!/bin/sh\nexec "' + Path(sys.executable).as_posix() + '" "$@"\n', encoding="utf-8", newline="\n")
            python.chmod(0o755)
            config = app / "Configs" / "config.json"
            config.write_bytes(b'{\r\n  "SkipCommonGuides": true,\r\n  "VerboseLevel": 1\r\n}\r\n')
            call = 'enable_client_debug "' + config.as_posix() + '"\n'
            result = self.run_setup_helper("enable_client_debug", 'app="' + app.as_posix() + '"\n' + call + call)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertEqual({"SkipCommonGuides": True, "VerboseLevel": 1, "Client": {"Debug": True}}, json.loads(config.read_text(encoding="utf-8")))
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        self.assertLess(setup.index('enable_client_debug "$app/Configs/config.json"'), setup.index("phase 'Starting AscNet' running"))

    def test_failed_config_write_leaves_original_intact(self):
        import errno, json, sys
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        script = re.search(r"(?s)enable_client_debug\(\) \{.*?<<'PY'\n(.*?)\nPY\n", setup).group(1)
        def no_space(value, target, **kwargs):
            target.write('{"partial":')
            raise OSError(errno.ENOSPC, "No space left on device")
        with tempfile.TemporaryDirectory() as temporary:
            config = Path(temporary) / "config.json"
            original = b'{"Client":{"Debug":false},"custom":1}'
            config.write_bytes(original)
            with mock.patch.object(sys, "argv", ["-", str(config)]), mock.patch.object(json, "dump", no_space), self.assertRaises(OSError):
                exec(compile(script, "enable_client_debug", "exec"), {})
            self.assertEqual(original, config.read_bytes())
            self.assertEqual([config], list(config.parent.iterdir()))

    @unittest.skipUnless(shutil.which("flock"), "needs flock")
    def test_start_binds_private_log_directory_when_downloads_unavailable(self):
        import os
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            shared = root / "shared"
            shared.touch()
            setup = root / "setup.sh"
            setup.write_text((ANDROID / "setup.sh").read_text(encoding="utf-8").replace("/sdcard/Download", shared.as_posix()))
            proot = root / "proot-distro"
            proot.write_text('#!/bin/sh\nprintf "%s\\n" "$@"\n')
            proot.chmod(0o755)
            env = dict(os.environ, HOME=str(root), PATH=str(root) + os.pathsep + os.environ["PATH"])
            result = subprocess.run(["bash", str(setup), "start"], env=env, capture_output=True, text=True, timeout=10)
            self.assertEqual(0, result.returncode, result.stderr)
            log_dir = root / ".cache/infinite-loop-logs"
            self.assertIn(str(log_dir) + ":/mnt/infinite-loop-logs", result.stdout)
            self.assertTrue((log_dir / "start-cradle.log").is_file())


if __name__ == "__main__":
    unittest.main()
