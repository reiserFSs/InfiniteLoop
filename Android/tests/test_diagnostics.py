import os
import re
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

from setup_snippets import diagnostics

ANDROID = Path(__file__).resolve().parents[1]
SETUP = (ANDROID / "setup.sh").read_text(encoding="utf-8")
LINE = re.compile(r"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}[+-]\d{4} \[(termux|guest)/[a-z]+\] ")


def function(name):
    return re.search(r"(?ms)^" + name + r"\(\) \{\n.*?^\}", SETUP).group()


@unittest.skipUnless(shutil.which("bash") and Path("/proc/self/stat").exists(), "needs bash and /proc")
class DiagnosticsTests(unittest.TestCase):
    def run_bash(self, body, env=None, prefix=""):
        script = "set -Eeuo pipefail\n" + prefix + diagnostics(SETUP) + body
        return subprocess.run(["bash", "-c", script], capture_output=True, text=True, timeout=30,
                              env=dict(os.environ, **(env or {})))

    def test_a_trace_line_has_a_millisecond_timestamp_with_its_zone_and_one_line(self):
        result = self.run_bash("trace_on=1\ntrace step $'first\\nsecond'\ntrace_on=0\ntrace step hidden\n"
                               "trace_on=1 trace_side=guest\ntrace port ok\n")
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual("", result.stdout)
        lines = result.stderr.splitlines()
        self.assertEqual(2, len(lines), result.stderr)
        self.assertRegex(lines[0], LINE.pattern + r"first \| second$")
        self.assertIn("[termux/step]", lines[0])
        self.assertIn("[guest/port] ok", lines[1])
        # The pattern the wrapper filters with matches every line, and no ordinary output.
        check = self.run_bash('for line in "$@"; do [[ $line =~ $trace_pattern ]] && echo match || echo plain; done',
                              prefix="set -- " + " ".join("'%s'" % l for l in lines + ["phase=x status=running", '{"a":1}']) + "\n")
        self.assertEqual(["match", "match", "plain", "plain"], check.stdout.split())

    def test_trace_is_off_unless_the_logged_run_turns_it_on(self):
        self.assertEqual("", self.run_bash("trace step quiet\n").stderr)
        self.assertIn("[termux/step] loud", self.run_bash("trace step loud\n", env={"INFINITE_LOOP_TRACE": "1"}).stderr)
        self.assertEqual("", self.run_bash("trace step quiet\n", env={"INFINITE_LOOP_TRACE": "0"}).stderr)

    def test_exit_codes_are_named(self):
        result = self.run_bash("for code in 0 1 124 127 137 143 139; do describe_exit $code; echo \"$exit_text\"; done\n")
        self.assertEqual(["exit 0", "exit 1", "exit 124 (timed out)",
                          "exit 127 (program not found, or the process was already reaped)",
                          "exit 137 (SIGKILL: often Android killing it for memory, or for the phantom process limit)",
                          "exit 143 (killed by SIGTERM)", "exit 139 (killed by SIGSEGV)"], result.stdout.splitlines())

    def test_urls_lose_their_password_query_and_fragment(self):
        result = self.run_bash("redact_url 'http://user:secret@proxy.example:3128/path?token=abc#frag'; echo \"$redacted\"\n"
                               "redact_url plain; echo \"$redacted\"\n")
        self.assertEqual(["http://<user>@proxy.example:3128/path?<removed>", "plain"], result.stdout.splitlines())

    def test_timed_logs_the_command_its_exit_and_duration_and_keeps_the_status(self):
        result = self.run_bash("trace_on=1\ntimed 'work' bash -c 'exit 3' || echo \"status=$? failed=$timed_failed\"\n")
        self.assertIn("status=3 failed=work: bash -c exit 3", result.stdout)
        self.assertRegex(result.stderr, r"\[termux/run\] work: exit 3 after \d+ ms")

    def test_a_log_over_its_limit_moves_to_one_older_copy(self):
        with tempfile.TemporaryDirectory() as directory:
            log = Path(directory) / "relay.log"
            older = Path(directory) / "relay.log.1"
            older.write_text("oldest")
            log.write_bytes(b"x" * 2048)
            result = self.run_bash(f"trace_on=1\nrotate_log '{log}' 4096\n")
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertEqual(2048, log.stat().st_size)
            self.assertEqual("oldest", older.read_text())
            result = self.run_bash(f"trace_on=1\nrotate_log '{log}' 1024\nrotate_log '{log}.missing'\n")
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertFalse(log.exists())
            self.assertEqual(2048, older.stat().st_size)
            self.assertIn("relay.log had grown to 2 KiB: moved to relay.log.1", result.stderr)
        # The services' logs are rotated at 5 MiB before every start, on the Termux side, and in the guest when it keeps them.
        self.assertIn("limit=${2:-5242880}", function("rotate_log"))
        self.assertIn('for service_log in mongodb.log relay.log outbound-proxy.log p2p.log; do rotate_log "$log_dir/$service_log"', SETUP)

    def test_a_service_log_that_grows_past_its_cap_while_running_starts_again(self):
        with tempfile.TemporaryDirectory() as directory:
            log = Path(directory) / "relay.log"
            result = self.run_bash(f"""
trace_on=1 logs='{directory}' service_log_cap=1000
( exec >> "$logs/relay.log"; head -c 5000 /dev/zero; exec sleep 30 ) &
relay_pid=$!
for _ in $(seq 50); do [[ -s $logs/relay.log ]] && break; sleep .1; done
cap_service_logs
cap_service_logs
kill $relay_pid
""")
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertEqual(0, log.stat().st_size)
            self.assertEqual(5000, (Path(directory) / "relay.log.1").stat().st_size)
            # Once only: a service that wrote nothing since still shows the old offset.
            self.assertEqual(1, result.stderr.count("started again"), result.stderr)

    def test_the_supervisor_health_check_starts_no_process(self):
        idle = ["supervisor_tick", "health_report", "mem_info", "count_processes", "services_snapshot", "service_line",
                "proc_info", "trace", "trace_clock", "cap_service_logs"]
        diag = diagnostics(SETUP)
        for name in idle:
            body = re.search(r"(?ms)^" + name + r"\(\) \{.*?^\}", diag).group()
            with self.subTest(function=name):
                # No command substitution, process substitution or pipe ($(( )) is arithmetic, "||" a list).
                self.assertNotRegex(body, r"\$\((?!\()|<\(|`|(?<!\|)\|(?!\|)\s*[A-Za-z]")
        # Run with no PATH: any program it started would fail as not found.
        result = self.run_bash("""
trace_on=1 logs=/nonexistent
sleep 30 & db_pid=$! relay_pid=$!
PATH=
tick_seen=$SECONDS health_due=0
supervisor_tick
SECONDS=4000
supervisor_tick
kill $db_pid
""")
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertNotIn("not found", result.stderr)
        self.assertRegex(result.stderr, r"\[termux/health\] supervisor up \d+s; load ")
        self.assertRegex(result.stderr, r"\[termux/health\] MongoDB pid \d+: state [RSD], up \d+s, cpu [\d.]+s, rss \d+ kB")
        self.assertIn("the supervisor did not run for", result.stderr)
        self.assertEqual(2, result.stderr.count("supervisor up"))
        strace = shutil.which("strace")
        if strace:
            with tempfile.TemporaryDirectory() as directory:
                trace_file = Path(directory) / "calls"
                script = "set -Eeuo pipefail\n" + diagnostics(SETUP) + """
trace_on=1 logs=/nonexistent
sleep 30 & db_pid=$!
tick_seen=$SECONDS health_due=0
read -r _ < /proc/uptime
for _ in 1 2 3; do supervisor_tick; SECONDS=$(( SECONDS + 700 )); done
kill $db_pid
"""
                # Only the process traced from the read on: the background sleep is started before it.
                run = subprocess.run([strace, "-f", "-qq", "-e", "trace=execve,clone,clone3,fork,vfork", "-o", str(trace_file),
                                      "bash", "-c", script], capture_output=True, text=True, timeout=30)
                if run.returncode != 0 and "ptrace" in run.stderr:
                    return
                calls = trace_file.read_text().splitlines()
                # bash itself and the one background sleep; nothing for the three ticks.
                self.assertEqual(1, sum("clone" in line or "fork" in line for line in calls), "\n".join(calls))

    def test_the_health_lines_are_written_only_on_a_change_or_once_an_hour(self):
        with tempfile.TemporaryDirectory() as directory:
            result = self.run_bash(f"""
trace_on=1 logs='{directory}'
sleep 30 & db_pid=$! relay_pid=$!
health_due=0 tick_seen=$SECONDS
supervisor_tick                       # the first check writes
SECONDS=600; supervisor_tick          # nothing changed: quiet
SECONDS=1200; supervisor_tick         # still quiet
relay_restarts_total=1
SECONDS=1800; supervisor_tick         # a relay restart: written
SECONDS=2400; supervisor_tick         # quiet again
kill $db_pid; wait $db_pid || true
SECONDS=3000; supervisor_tick         # MongoDB is gone: written
SECONDS=3600; supervisor_tick         # quiet
SECONDS=6000; supervisor_tick         # quiet: the last lines were written at 3000
SECONDS=6600; supervisor_tick         # an hour after the last lines: written
SECONDS=6700; supervisor_tick         # not due yet: nothing is even checked
""")
            self.assertEqual(0, result.returncode, result.stderr)
            ups = [int(m) for m in re.findall(r"\[termux/health\] supervisor up (\d+)s", result.stderr)]
            self.assertEqual(4, len(ups), result.stderr)
            self.assertGreaterEqual(ups[0], 0, result.stderr)
            self.assertLess(ups[0], 1800, result.stderr)
            self.assertEqual([1800, 3000, 6600], ups[1:], result.stderr)
            self.assertIn("relay restarts 1", result.stderr)
            self.assertRegex(result.stderr, r"MongoDB pid \d+: state gone")
        # The service logs are still checked against their cap on every check, written or not.
        body = function("health_report")
        self.assertLess(body.index("cap_service_logs"), body.index("health_signature=$signature"))

    def test_addresses_are_logged_only_as_their_kind_and_port(self):
        cases = {
            "http://127.0.0.1:18087": "http://loopback:18087",
            "socks5://user:secret@192.168.1.20:1080": "socks5://private:1080",
            "http://10.0.0.5:3128/": "http://private:3128",
            "http://172.20.1.1:8080": "http://private:8080",
            "http://172.32.1.1:8080": "http://public:8080",
            "socks5://100.72.3.4:1080": "socks5://private:1080",
            "https://203.0.113.9:8443/path?token=abc#frag": "https://public:8443",
            "https://game.example.com": "https://hostname",
            "http://localhost:3128": "http://loopback:3128",
            "http://[::1]:3128": "http://loopback:3128",
            "http://[fd12:3456::1]:3128": "http://private:3128",
            "http://[fe80::1]:3128": "http://private:3128",
            "http://[2001:db8::1]:3128": "http://public:3128",
            "http://[::ffff:192.168.0.2]:80": "http://private:80",
            "192.168.0.1": "private",
            "8.8.8.8": "public",
            "proxy.lan:3128": "hostname:3128",
            "0.0.0.0:80": "any:80",
            "": "none",
            "evil$(x)://h": "?://hostname",
        }
        body = "".join("describe_address '%s'; printf '%%s\\n' \"$described\"\n" % value for value in cases)
        result = self.run_bash(body)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(list(cases.values()), result.stdout.splitlines())
        sockets = {
            "0100007F:4E21": "loopback:20001",
            "00000000:0050": "any:80",
            "0101A8C0:1F90": "private:8080",
            "08080808:0035": "public:53",
            "00000000000000000000000001000000:0CA7": "loopback:3239",
            "00000000000000000000000000000000:4E24": "any:20004",
            "0000000000000000FFFF00000100007F:4E21": "loopback:20001",
            "0000000000000000FFFF00000202A8C0:0050": "private:80",
            "000080FE00000000FF0000003412CDAB:0050": "private:80",
            "B80D0120000000000000000001000000:01BB": "public:443",
        }
        body = "".join("describe_proc_address '%s'; printf '%%s\\n' \"$described\"\n" % value for value in sockets)
        result = self.run_bash(body)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(list(sockets.values()), result.stdout.splitlines())
        # The port owner report and the outbound proxy line go through them, not raw.
        self.assertIn("describe_proc_address \"$local_address\"", function("port_owner"))
        self.assertNotIn("$local_address state", function("port_owner"))
        relay_spawn = function("relay_spawn")
        self.assertIn('describe_address "$outbound_proxy"', relay_spawn)
        self.assertIn("upstream $described", relay_spawn)
        # Nothing in them starts a process: port_owner runs while a start is failing, the banners on every start.
        for name in ("address_category", "describe_address", "describe_proc_address"):
            self.assertNotRegex(function(name), r"\$\((?!\()|<\(|`")

    def test_a_failure_logs_where_it_happened_and_ends_with_the_lines_the_launcher_reads(self):
        with tempfile.TemporaryDirectory() as directory:
            Path(directory, "relay.log").write_text(
                "ok line\nfetch https://cdn.example/a?token=abc123 done\npassword=hunter2 cookie: c=1\n"
                "proxy http://bob:pw@proxy:3128\n")
            prefix = "current_phase=starting\n" + SETUP[SETUP.index("failure() {"):SETUP.index("# --- diagnostics: begin ---")]
            result = self.run_bash(f"""
trace_on=1 logs='{directory}'
sleep 30 & relay_pid=$!
trap 'kill $relay_pid' EXIT
inner() {{ die 'Relay exited unexpectedly (exit 3).'; }}
outer() {{ inner; }}
outer
""", prefix=prefix)
            self.assertEqual(1, result.returncode)
            lines = result.stderr.splitlines()
            # The launcher's error hint reads the last lines: they stay the message and the phase line.
            self.assertEqual("Relay exited unexpectedly (exit 3).", lines[-2])
            self.assertTrue(lines[-1].startswith("phase=starting status=failed exit=1 line="), lines[-1])
            report = "\n".join(lines[:-2])
            self.assertTrue(all(LINE.match(line) for line in lines[:-2]), report)
            self.assertIn("functions: < die (called at line", report)
            self.assertIn("< inner (called at line", report)
            self.assertIn("< outer (called at line", report)
            self.assertRegex(report, r"Relay pid \d+: state [RSD]")
            self.assertIn("ports on 127.0.0.1:", report)
            self.assertIn("relay.log| ok line", report)
            for secret in ("abc123", "hunter2", "c=1", "bob:pw", ":pw@"):
                self.assertNotIn(secret, report)
            self.assertEqual(1, report.count("[termux/fail] exit 1 at line"))

    def test_the_launcher_output_has_no_diagnostic_lines_and_the_log_keeps_them(self):
        filter_ = "trace_pattern=" + re.search(r"(?m)^trace_pattern=(.*)$", SETUP).group(1) + "\n" + function("trace_filter")
        text = ('phase=Starting status=running\n2026-01-31T12:34:56.789+0900 [termux/step] begins\n{"json": 1}\n'
                '2026-01-31T12:34:56.790-0130 [guest/fail] exit 1\nRelay exited unexpectedly (exit 3).\n')
        kept = subprocess.run(["bash", "-c", filter_ + "\ntrace_filter"], input=text, capture_output=True, text=True, timeout=10)
        self.assertEqual('phase=Starting status=running\n{"json": 1}\nRelay exited unexpectedly (exit 3).\n', kept.stdout)
        # Without a working grep every line is passed on rather than lost.
        with tempfile.TemporaryDirectory() as directory:
            Path(directory, "grep").write_text("#!/bin/sh\nexit 2\n")
            Path(directory, "grep").chmod(0o755)
            passed = subprocess.run(["bash", "-c", filter_ + "\ntrace_filter"], input=text, capture_output=True, text=True,
                                    timeout=10, env=dict(os.environ, PATH=directory + os.pathsep + os.environ["PATH"]))
        self.assertEqual(text, passed.stdout)
        wrapper = SETUP[SETUP.index('if [[ ${INFINITE_LOOP_LOGGED:-0} != 1 ]]; then'):SETUP.index("apply_mods() {")]
        self.assertIn('INFINITE_LOOP_TRACE=${trace_requested:-1} bash "$0" "$@" 2>&1 | tee -a "$work_log" | trace_filter 6>&- 7>&- 8>&-',
                      wrapper)
        self.assertIn('termux_banner "$@" 2>> "$work_log" || true', wrapper)
        self.assertIn('publish() { cap_command_log; cp -f -- "$work_log" "$share/$1" 2>/dev/null || true; }', wrapper)

    def test_a_long_command_log_keeps_its_beginning_and_moves_the_rest_aside(self):
        with tempfile.TemporaryDirectory() as directory:
            log = Path(directory) / "start-cradle.log"
            log.write_bytes(b"banner\n" + b"y" * 200_000)
            result = self.run_bash(function("cap_command_log") + f"\nwork_log='{log}' command_log_cap=100000\ncap_command_log\n")
            self.assertEqual(0, result.returncode, result.stderr)
            kept = log.read_bytes()
            self.assertTrue(kept.startswith(b"banner\n"))
            self.assertLess(len(kept), 66_000)
            self.assertIn(b"[termux/log] this log reached 195 KiB and was trimmed", kept)
            self.assertEqual(200_007, (Path(directory) / "start-cradle.log.1").stat().st_size)
            # Under the cap nothing changes.
            before = log.read_bytes()
            self.run_bash(function("cap_command_log") + f"\nwork_log='{log}' command_log_cap=100000\ncap_command_log\n")
            self.assertEqual(before, log.read_bytes())

    def test_a_command_log_cut_while_tee_appends_keeps_growing_in_the_same_file(self):
        with tempfile.TemporaryDirectory() as directory:
            log = Path(directory) / "start-cradle.log"
            log.write_bytes(b"banner\n" + b"y" * 200_000 + b"\n")
            result = self.run_bash(function("cap_command_log") + f"""
work_log='{log}' command_log_cap=100000
# What the wrapper does: tee -a keeps one descriptor, opened with O_APPEND, for the whole command.
( for i in $(seq 1 400); do echo "line $i"; sleep .005; done ) | tee -a "$work_log" > /dev/null &
writer=$!
sleep .3
cap_command_log
wait $writer
""")
            self.assertEqual(0, result.returncode, result.stderr)
            kept = log.read_bytes()
            older = (Path(directory) / "start-cradle.log.1").read_bytes()
            # Cut in place: the same file, short again, with no hole of zeros where the old end was, and tee's later lines
            # are in it.
            self.assertLess(len(kept), 80_000)
            self.assertNotIn(b"\0", kept)
            self.assertIn(b"line 400\n", kept)
            self.assertIn(b"[termux/log] this log reached", kept)
            self.assertTrue(older.startswith(b"banner\n"))
            numbers = {int(n) for n in re.findall(rb"line (\d+)\n", older + kept)}
            # At most the line or two written in the moment between the copy and the cut can be missing.
            self.assertGreaterEqual(len(numbers), 398)
        self.assertNotIn("mv ", function("cap_command_log"))

    def test_the_environment_banners_run_anywhere_and_hide_credentials(self):
        body = (function("termux_banner") + "\n" + function("guest_banner") + "\n"
                + "trace_on=1 active=/nonexistent script_dir=/nonexistent app=/nonexistent\n"
                + "termux_banner relay-only 'https://user:pw@example.com/?key=secret'\n"
                + "guest_banner start 'socks5://bob:pw@192.168.1.5:1080'\n")
        result = self.run_bash(body)
        self.assertEqual(0, result.returncode, result.stderr)
        lines = result.stderr.splitlines()
        self.assertTrue(all(LINE.match(line) for line in lines), result.stderr)
        for expected in ("[termux/env] setup.sh relay-only https://hostname", "[termux/env] Android:",
                         "[termux/env] kernel:", "[termux/env] CPU:", "[termux/env] memory:", "[termux/env] storage:",
                         "[termux/env] limits:", "[termux/env] PATH=", "[termux/env] guest command: start"):
            self.assertIn(expected, result.stderr)
        self.assertNotIn("pw@", result.stderr)
        self.assertNotIn("secret", result.stderr)
        self.assertNotIn("example.com", result.stderr)
        self.assertIn("[termux/env] guest command: start socks5://private:1080", result.stderr)
        # A stuck shared storage cannot hold a start up for long.
        banner = function("termux_banner")
        self.assertNotRegex(banner, r"timeout ([3-9]|\d\d)")
        self.assertEqual(2, banner.count("timeout 2 df"))
        # The guest banner reads files only: under proot every program start is slow.
        self.assertNotRegex(function("guest_banner"), r"\$\((?!\s*\[\[)(?!ulimit)(?!umask)")


if __name__ == "__main__":
    unittest.main()
