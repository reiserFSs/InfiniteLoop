"""Online play in setup.sh: the AscNet.P2P program beside the server, which must never stop the server."""

import os
import re
import stat
import subprocess
import tempfile
import unittest
from pathlib import Path

from setup_snippets import diagnostics

SETUP = (Path(__file__).resolve().parents[1] / "setup.sh").read_text(encoding="utf-8").replace("\r\n", "\n")


def function(name):
    return re.search(r"(?ms)^" + name + r"\(\) \{\n.*?^\}", SETUP).group() + "\n"


FUNCTIONS = "".join(map(function, ("p2p_spawn", "p2p_launch", "p2p_check", "process_alive", "nap", "wait_until_stopped", "stop_child")))
DEFAULTS = '''
set -Eeuo pipefail
trap 'echo "failed at $LINENO: $BASH_COMMAND"; exit 9' ERR
p2p_port=2336
p2p_pid= p2p_wanted=0 p2p_failures=0 p2p_started_at=0 p2p_retry_at=0
die() { echo "die: $1"; exit 8; }
listening() { return 1; }
port_owner() { :; }
'''


class OnlinePlayTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        for name in ("control", "logs", "base", "release/server", "release/runtime"):
            (self.root / name).mkdir(parents=True)

    def helper(self, body):
        path = self.root / "release/runtime/ascnet-p2p-aarch64"
        path.write_text("#!/bin/bash\n" + body, encoding="utf-8")
        path.chmod(0o755)

    def run_script(self, script):
        env = dict(os.environ, control=str(self.root / "control"), logs=str(self.root / "logs"), base=str(self.root / "base"),
                   app=str(self.root / "release/server"))
        result = subprocess.run(["bash", "-c", diagnostics(SETUP) + FUNCTIONS + DEFAULTS + script], env=env, capture_output=True,
                                text=True, timeout=30)
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        return result.stdout

    def test_a_runtime_without_it_plays_offline(self):
        self.assertEqual("wanted=0 pid=\n", self.run_script('p2p_spawn 2>/dev/null; p2p_check 0; echo "wanted=$p2p_wanted pid=$p2p_pid"'))

    def test_a_port_in_use_plays_offline(self):
        self.helper("sleep 30\n")
        self.assertEqual("wanted=0 pid=\n", self.run_script(
            'listening() { return 0; }; p2p_spawn 2>/dev/null; echo "wanted=$p2p_wanted pid=$p2p_pid"'))

    def test_rolling_server_binary_takes_precedence_over_runtime(self):
        self.helper('echo old\n')
        path = self.root / "release/server/ascnet-p2p-aarch64"
        path.write_text('#!/bin/bash\necho updated\n', encoding="utf-8")
        path.chmod(0o755)
        self.run_script('p2p_spawn; wait "$p2p_pid"')
        self.assertEqual("updated\n", (self.root / "logs/p2p.log").read_text())

    def test_the_identity_is_kept_beside_the_database_and_private(self):
        self.helper('printf "%s\\n" "$@"\n')
        self.run_script('p2p_spawn; wait "$p2p_pid"')
        self.assertEqual(["--port", "2336", "--data-dir", str(self.root / "base/p2p")],
                         (self.root / "logs/p2p.log").read_text().splitlines())
        self.assertEqual(0o700, stat.S_IMODE((self.root / "base/p2p").stat().st_mode))

    def test_a_program_that_keeps_failing_is_started_less_often_and_never_stops_the_server(self):
        self.helper("exit 3\n")
        output = self.run_script('''
p2p_spawn
for round in 1 2 3 4 5; do
    sleep .1
    p2p_check 0
    echo "failures=$p2p_failures wait=$(( p2p_retry_at - SECONDS )) pid=${p2p_pid:-none}"
    p2p_retry_at=0
    p2p_check 1
done
''')
        rows = re.findall(r"failures=(\d+) wait=(\d+) pid=none", output)
        self.assertEqual(["1", "2", "3", "4", "5"], [row[0] for row in rows])
        self.assertTrue(all(int(row[1]) <= 5 for row in rows[:3]), rows)
        self.assertTrue(all(int(row[1]) >= 598 for row in rows[3:]), rows)

    def test_switching_off_ends_it_at_once_and_for_good(self):
        self.helper("exec sleep 30\n")
        output = self.run_script('''
p2p_spawn
first=$p2p_pid
p2p_check 0
[[ $p2p_pid == "$first" ]] || die restarted
: > "$control/offline"
p2p_check 1
process_alive "$first" && die 'still running'
p2p_check 2
echo "wanted=$p2p_wanted pid=${p2p_pid:-none} file=$([[ -e $control/offline ]] && echo left || echo gone)"
''')
        self.assertEqual("wanted=0 pid=none file=gone\n", output)

    def test_the_server_only_looks_for_players_while_it_runs(self):
        start = SETUP[SETUP.index("guest_start() {"):SETUP.index("guest_relay_only() (")]
        self.assertIn("if [[ $online == 1 ]]; then p2p_spawn; fi", start)
        self.assertIn("export ASCNET_P2P_ENABLED=$p2p_wanted", start)
        self.assertLess(start.index("p2p_spawn"), start.index("dotnet ./AscNet.dll --urls"))
        # Off unless the launcher asks, and only the exact value asks.
        self.assertIn("online=0\n        [[ ${INFINITE_LOOP_ONLINE:-} != 1 ]] || online=1", SETUP)
        for name in ("p2p_spawn", "p2p_launch", "p2p_check"):
            self.assertNotRegex(function(name), r"\bdie\b|service_exited")


if __name__ == "__main__":
    unittest.main()
