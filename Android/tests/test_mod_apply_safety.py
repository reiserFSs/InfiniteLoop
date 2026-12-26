"""Ways applying or restoring client MODs can fail, and what setup.sh does about each before the game is touched."""
import os
import re
import shlex
import shutil
import signal
import subprocess
import tempfile
import time
import unittest
from pathlib import Path

from setup_snippets import diagnostics


ANDROID = Path(__file__).parents[1]
SETUP = (ANDROID / "setup.sh").read_text(encoding="utf-8")
BASH = shutil.which("bash")


def function(name):
    return re.search(r"(?ms)^" + name + r"\(\) \{\n.*?^\}", SETUP).group()


def functions(*names):
    return "\n".join(function(name) for name in names) + "\n"


def running(pid):
    try:
        state = Path(f"/proc/{pid}/stat").read_text().rsplit(")", 1)[1].split()[0]
    except (FileNotFoundError, ProcessLookupError, IndexError):
        return False
    return state not in ("Z", "X")


PRELUDE = ("set -Eeuo pipefail\ncurrent_phase=initializing\n" + diagnostics(SETUP) + functions("failure")
           + re.search(r"(?m)^die\(\) \{.*\}$", SETUP).group() + "\n")


@unittest.skipUnless(BASH and shutil.which("flock") and Path("/proc/self/stat").exists(), "needs bash, flock and /proc")
class ModLockTests(unittest.TestCase):
    """One MOD operation at a time, and a run that was killed never blocks the next one."""

    LOCK = functions("mod_lock_record", "mod_lock_overdue", "mod_lock_takeable", "mod_lock_holders", "mod_operation_lock")

    def run_lock(self, lock, extra="", env=None, timeout=30):
        script = PRELUDE + self.LOCK + f"mod_operation_lock {shlex.quote(str(lock))}\necho acquired\n" + extra
        return subprocess.run([BASH, "-c", script], capture_output=True, text=True, timeout=timeout,
                              env=dict(os.environ, **(env or {})))

    def start_holder(self, lock, body):
        script = PRELUDE + self.LOCK + f"mod_operation_lock {shlex.quote(str(lock))}\necho held\n" + body
        holder = subprocess.Popen([BASH, "-c", script], stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True)
        self.assertEqual("held", holder.stdout.readline().strip())
        return holder

    def test_a_second_run_is_refused_at_once_while_the_first_still_runs(self):
        with tempfile.TemporaryDirectory() as directory:
            lock = Path(directory) / "mod.lock"
            holder = self.start_holder(lock, "sleep 30\n")
            try:
                began = time.monotonic()
                result = self.run_lock(lock)
                self.assertEqual(1, result.returncode, result.stderr)
                self.assertIn("Another MOD operation is active.", result.stderr)
                self.assertLess(time.monotonic() - began, 3)
                self.assertIsNone(holder.poll(), "the running operation must not be touched")
                self.assertEqual(str(holder.pid), lock.read_text().split()[0])
            finally:
                holder.kill()
                holder.wait()
                holder.stdout.close()

    def leave_orphan(self, lock, directory):
        """A run that started a program (which inherits the lock) and was then killed, as when Termux closes its session."""
        orphan_pid = Path(directory) / "orphan"
        holder = self.start_holder(lock, f"sleep 60 & echo $! > {shlex.quote(str(orphan_pid))}\nsleep 60\n")
        for _ in range(100):
            if orphan_pid.exists() and orphan_pid.read_text().strip():
                break
            time.sleep(0.05)
        orphan = int(orphan_pid.read_text())
        holder.send_signal(signal.SIGKILL)
        holder.wait()
        holder.stdout.close()
        self.addCleanup(self.kill_quietly, orphan)
        return holder.pid, orphan

    @staticmethod
    def kill_quietly(pid):
        try:
            os.kill(pid, signal.SIGKILL)
        except ProcessLookupError:
            pass

    def test_programs_left_by_a_killed_run_are_stopped_and_the_lock_taken_over(self):
        with tempfile.TemporaryDirectory() as directory:
            lock = Path(directory) / "mod.lock"
            holder, orphan = self.leave_orphan(lock, directory)
            self.assertTrue(running(orphan))
            result = self.run_lock(lock, env={"INFINITE_LOOP_MOD_LOCK_GRACE": "1"}, extra="cat " + shlex.quote(str(lock)) + "\n")
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertIn("Stopping the MOD change left behind by a closed Termux session.", result.stderr)
            self.assertFalse(running(orphan), "the program left behind still runs")
            # The lock now names the run that took it over.
            self.assertNotEqual(str(holder), result.stdout.split("acquired\n", 1)[1].split()[0])

    def test_a_process_waiting_for_the_lock_is_never_stopped_by_a_takeover(self):
        with tempfile.TemporaryDirectory() as directory:
            lock = Path(directory) / "mod.lock"
            _, orphan = self.leave_orphan(lock, directory)
            # A client-files job queued meanwhile: it has the lock open too, and empties the record once it holds it.
            quoted = shlex.quote(str(lock))
            waiter = subprocess.Popen([BASH, "-c", f'exec 8>>{quoted}; echo open; flock -w 30 8; : > {quoted}; sleep 30'],
                                      stdout=subprocess.PIPE, text=True)
            try:
                self.assertEqual("open", waiter.stdout.readline().strip())
                result = self.run_lock(lock, env={"INFINITE_LOOP_MOD_LOCK_GRACE": "1"}, extra="sleep 0.5\n")
                self.assertIn("Stopping the MOD change left behind by a closed Termux session.", result.stderr)
                self.assertFalse(running(orphan), "the program left behind still runs")
                self.assertTrue(running(waiter.pid), "a process waiting for the lock was stopped")
                # Either this run got the lock, or the waiter got it first once the leftover was gone: then this run is
                # refused like any second operation, and the waiter keeps it.
                if result.returncode == 0:
                    self.assertIn("acquired", result.stdout)
                else:
                    self.assertIn("Another MOD operation is active.", result.stderr)
            finally:
                waiter.kill()
                waiter.wait()
                waiter.stdout.close()

    def test_a_lock_held_by_something_that_does_not_record_itself_is_never_taken_over(self):
        # The client-files job and the uninstall steps empty the record once they hold the lock.
        with tempfile.TemporaryDirectory() as directory:
            lock = Path(directory) / "mod.lock"
            lock.write_text("1 1\n")
            quoted = shlex.quote(str(lock))
            other = subprocess.Popen([BASH, "-c", f'exec 6>>{quoted}; flock -n 6; : > {quoted}; echo held; sleep 30'],
                                     stdout=subprocess.PIPE, text=True)
            try:
                self.assertEqual("held", other.stdout.readline().strip())
                result = self.run_lock(lock)
                self.assertEqual(1, result.returncode, result.stderr)
                self.assertIn("Another MOD operation is active.", result.stderr)
                self.assertNotIn("Stopping", result.stderr)
                self.assertIsNone(other.poll())
            finally:
                other.kill()
                other.wait()
                other.stdout.close()

    def test_a_record_left_by_an_ended_run_does_not_matter_once_the_lock_is_free(self):
        with tempfile.TemporaryDirectory() as directory:
            lock = Path(directory) / "mod.lock"
            lock.write_text("999999999 1\n")
            result = self.run_lock(lock, extra="cat " + shlex.quote(str(lock)) + "\n")
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertNotIn("Stopping", result.stderr)
            record = result.stdout.split("acquired\n", 1)[1].split()
            self.assertEqual(2, len(record))
            self.assertTrue(all(part.isdigit() for part in record))

    def start_mod_apply(self, lock):
        """A mod-apply that holds the lock and records itself, as the logged wrapper does, then hangs."""
        script = PRELUDE + self.LOCK + f"mod_operation_lock {shlex.quote(str(lock))}\necho held\nsleep 60 & wait\n"
        holder = subprocess.Popen([BASH, "-c", script, "setup.sh", "mod-apply", "com.kurogame.gplay.punishing.grayraven.en",
                                   "mods", "gm-menu"], stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True)
        self.addCleanup(holder.stdout.close)
        self.addCleanup(self.kill_quietly, holder.pid)
        self.assertEqual("held", holder.stdout.readline().strip())
        return holder

    def mod_alive(self, lock):
        script = functions("mod_lock_alive") + f"mod_lock_alive {shlex.quote(str(lock))} /nonexistent\n"
        return subprocess.run([BASH, "-c", script], capture_output=True, text=True, timeout=10).stdout

    def test_a_hung_mod_apply_past_the_launchers_deadline_is_stopped_and_taken_over(self):
        # A build that hangs keeps the lock while its process lives: without this every retry was refused until Termux
        # restarted. Once the launcher has given up on it (BusyDeadline.MOD_MS), its result reaches no one.
        with tempfile.TemporaryDirectory() as directory:
            lock = Path(directory) / "mod.lock"
            holder = self.start_mod_apply(lock)
            self.assertIn("mod-run=running", self.mod_alive(lock))
            time.sleep(2.1)
            result = self.run_lock(lock, env={"INFINITE_LOOP_MOD_LOCK_GRACE": "1", "INFINITE_LOOP_MOD_HUNG_SECONDS": "2"},
                                   extra="cat " + shlex.quote(str(lock)) + "\n")
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertIn("Stopping an earlier MOD change that stopped responding.", result.stderr)
            holder.wait(timeout=10)
            # The hung run's own wrapper is left to end by itself (closing its log) once what it ran was stopped.
            self.assertNotEqual(-signal.SIGTERM, holder.returncode)
            self.assertNotEqual(str(holder.pid), result.stdout.split("acquired\n", 1)[1].split()[0])

    def test_a_mod_apply_within_the_launchers_deadline_is_never_taken_over(self):
        with tempfile.TemporaryDirectory() as directory:
            lock = Path(directory) / "mod.lock"
            holder = self.start_mod_apply(lock)
            result = self.run_lock(lock, env={"INFINITE_LOOP_MOD_LOCK_GRACE": "1"})
            self.assertEqual(1, result.returncode, result.stderr)
            self.assertIn("Another MOD operation is active.", result.stderr)
            self.assertNotIn("Stopping", result.stderr)
            self.assertIsNone(holder.poll(), "a MOD change the launcher still waits for was stopped")
            # The launcher's liveness question still sees it running.
            self.assertIn("mod-run=running", self.mod_alive(lock))

    def test_only_a_mod_apply_is_taken_over_by_age(self):
        # Another MOD-lock command (an older launcher's mod-install, a client-files check) is never stopped for its age.
        with tempfile.TemporaryDirectory() as directory:
            lock = Path(directory) / "mod.lock"
            script = PRELUDE + self.LOCK + f"mod_operation_lock {shlex.quote(str(lock))}\necho held\nsleep 60 & wait\n"
            holder = subprocess.Popen([BASH, "-c", script, "setup.sh", "cdn-audit"], stdout=subprocess.PIPE,
                                      stderr=subprocess.DEVNULL, text=True)
            self.addCleanup(holder.stdout.close)
            self.addCleanup(self.kill_quietly, holder.pid)
            self.assertEqual("held", holder.stdout.readline().strip())
            time.sleep(2.1)
            result = self.run_lock(lock, env={"INFINITE_LOOP_MOD_LOCK_GRACE": "1", "INFINITE_LOOP_MOD_HUNG_SECONDS": "2"})
            self.assertEqual(1, result.returncode, result.stderr)
            self.assertIn("Another MOD operation is active.", result.stderr)
            self.assertIsNone(holder.poll())

    def test_the_takeover_age_is_past_the_launchers_deadline_and_the_build_limit_within_it(self):
        deadline = (ANDROID / "launcher/app/src/main/java/jp/cradle/link/BusyDeadline.java").read_text(encoding="utf-8")
        minutes = int(re.search(r"static final long MOD_MS = (\d+) \* 60_000L;", deadline).group(1))
        hung = int(re.search(r"hung=\$\{INFINITE_LOOP_MOD_HUNG_SECONDS:-(\d+)\}", function("mod_lock_overdue")).group(1))
        build = int(re.search(r"local build_seconds=\$\{INFINITE_LOOP_MOD_BUILD_SECONDS:-(\d+)\}", SETUP).group(1))
        self.assertGreater(hung, minutes * 60)
        self.assertLess(build, minutes * 60)

    def test_a_mod_change_waits_for_no_update_and_an_update_waits_for_it(self):
        guard = function("mod_update_guard") + "\n"
        with tempfile.TemporaryDirectory() as directory:
            update_lock = Path(directory) / "update-serial.lock"
            update = subprocess.Popen([BASH, "-c", f'exec 5>{shlex.quote(str(update_lock))}; flock -n 5; echo held; sleep 30'],
                                      stdout=subprocess.PIPE, text=True)
            try:
                self.assertEqual("held", update.stdout.readline().strip())
                result = subprocess.run([BASH, "-c", PRELUDE + guard + f"mod_update_guard {shlex.quote(str(update_lock))}"],
                                        capture_output=True, text=True, timeout=10)
                self.assertEqual(1, result.returncode)
                self.assertIn("Another runtime update is still active.", result.stderr)
            finally:
                update.kill()
                update.wait()
                update.stdout.close()
            # While a MOD change holds it, update-runtime.sh's own exclusive attempt (flock -n 5) does not get it.
            result = subprocess.run([BASH, "-c", PRELUDE + guard + f"mod_update_guard {shlex.quote(str(update_lock))}\n"
                                     f"bash -c 'exec 5>{shlex.quote(str(update_lock))}; flock -n 5' 5>&- && echo update-ran || echo update-waits"],
                                    capture_output=True, text=True, timeout=10)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertEqual("update-waits", result.stdout.strip())

    def test_the_mod_commands_take_both_locks_before_the_logged_run_starts(self):
        dispatch = SETUP[SETUP.index("    mod-probe|mod-install|mod-remove|mod-apply|cdn-audit|cdn-apply)\n        mod_operation_lock"):]
        dispatch = dispatch[:dispatch.index("\nesac\n")]
        self.assertIn('mod-install|mod-remove|mod-apply) mod_update_guard "$HOME/.cache/infinite-loop-update-serial.lock"', dispatch)
        self.assertLess(SETUP.index('mod_update_guard "$HOME/.cache'), SETUP.index("if [[ ${INFINITE_LOOP_LOGGED:-0} != 1 ]]; then"))
        update = (ANDROID / "launcher/app/src/main/assets/update-runtime.sh").read_text(encoding="utf-8")
        self.assertIn('exec 5>"$cache/infinite-loop-update-serial.lock"', update)
        # The uninstall steps that delete what a MOD change uses take its lock too.
        activity = (ANDROID / "launcher/app/src/main/java/jp/cradle/link/MainActivity.java").read_text(encoding="utf-8")
        uninstall = (ANDROID / "launcher/app/src/main/java/jp/cradle/link/UninstallState.java").read_text(encoding="utf-8")
        self.assertIn("UninstallState.sharedFilesScript(UninstallState.SHARED_FOLDER)", activity)
        for source, method in ((activity, "private void deleteServerData()"), (uninstall, "static String sharedFilesScript(")):
            body = source[source.index(method):]
            body = body[:body.index("\n    }\n")]
            self.assertIn('exec 6>>\\"$HOME/.cache/infinite-loop-mod.lock\\"', body, method)
            self.assertIn("flock -n 6 || { echo 'Another MOD operation is active.' >&2; exit 1; }; : > ", body, method)
        cdn = (ANDROID / "launcher/app/src/main/java/jp/cradle/link/ClientCdnCommand.java").read_text(encoding="utf-8")
        self.assertIn('exec 8>>\\"$HOME/.cache/infinite-loop-mod.lock\\"; flock -w 10 8; : > ', cdn)


@unittest.skipUnless(BASH, "needs bash")
class ModApplyTests(unittest.TestCase):
    """apply_mods with Shizuku (modctl) and the guest (proot) replaced by recorders."""

    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.root = Path(self.directory.name)
        self.trace = self.root / "trace"
        self.staging = self.root / "share/mod-staging"
        self.release = self.root / "termux/releases/runtime.1"
        for path in ("runtime/modctl.py", "runtime/moddetect-aarch64", "rish/rish", "rish/rish_shizuku.dex", "builder/pgr_gm_bundle.py",
                     "builder/pgr_bundles.py", "server/.runtime-verified"):
            (self.release / path).parent.mkdir(parents=True, exist_ok=True)
            (self.release / path).write_text("x\n")
        (self.release / "server/.venv").mkdir()

    def tearDown(self):
        self.directory.cleanup()

    def run_apply(self, arguments, build="ok", env=None, before=""):
        stubs = r'''
phase() { current_phase=$1; printf 'phase=%s status=%s\n' "$1" "${2:-ok}"; }
python3() {
    if [[ $1 == - || $1 == -c ]]; then command python3 "$@"; return; fi
    printf 'modctl %s\n' "$*" >> "$TRACE"
    case " $* " in
        *" discover "*) printf '%s\n' e6b53fac297abd1a.uab ;;
        *" stage "*) printf 'original\n' > "$mod_staging/source/e6b53fac297abd1a.uab" ;;
        *" install "*) [[ -s $mod_staging/bundles/e6b53fac297abd1a.uab ]] || return 1
            printf 'installed %s\n' "$(cat "$mod_staging/bundles/e6b53fac297abd1a.uab")" >> "$TRACE" ;;
    esac
}
# The build's time limit (timeout -k G N command...): the guest stubs here are shell functions, which timeout(1) cannot start.
timeout() { [[ $1 != -k ]] || shift 2; shift; "$@"; }
proot-distro() {
    printf 'proot\n' >> "$TRACE"
    case $BUILD in
        ok) printf 'built\n' > "$mod_staging/bundles/e6b53fac297abd1a.uab" ;;
        killed) printf 'partial' > "$mod_staging/bundles/e6b53fac297abd1a.uab"; return 137 ;;
        nothing) ;;
    esac
}
'''
        setup = f'''
release={shlex.quote(str(self.root / "termux/current"))}
active={shlex.quote(str(self.release))}
termux_dir={shlex.quote(str(self.root / "termux"))}
mod_staging={shlex.quote(str(self.staging))}
guest_app=/mnt/infinite-loop-release/server
distro=infinite-loop
release_bind=()
system_bind=()
'''
        script = (PRELUDE + functions("mod_free_space", "mod_preflight", "mod_finish", "mod_folder", "apply_mods") + stubs + setup + before
                  + "trap mod_finish EXIT\ntrap 'exit 143' TERM\n"
                  + "apply_mods " + " ".join(shlex.quote(argument) for argument in arguments) + "\n")
        (self.root / "termux/current").parent.mkdir(parents=True, exist_ok=True)
        if not (self.root / "termux/current").is_symlink():
            (self.root / "termux/current").symlink_to(self.release)
        environment = dict(os.environ, TRACE=str(self.trace), BUILD=build, HOME=str(self.root), **(env or {}))
        environment.pop("INFINITE_LOOP_MOD_FREE_MB", None)
        environment.update(env or {})
        result = subprocess.run([BASH, "-c", script], capture_output=True, text=True, timeout=60, env=environment)
        calls = self.trace.read_text() if self.trace.exists() else ""
        return result, calls

    def assertFailedWith(self, result, reason):
        self.assertNotEqual(0, result.returncode, result.stdout + result.stderr)
        lines = [line for line in result.stderr.splitlines() if line.strip()]
        # The reason is the last readable line, just above the phase trailer the launcher parses.
        self.assertEqual(reason, lines[-2], result.stderr)
        self.assertRegex(lines[-1], r"^phase=.* status=failed exit=[1-9]")

    def test_invalid_requests_are_refused_before_the_game_is_stopped(self):
        en = "com.kurogame.gplay.punishing.grayraven.en"
        for arguments, reason in (
            ([en, "2", "0"], "Invalid MOD selection."),
            ([en, "1", "yes"], "Invalid MOD selection."),
            (["bad package; reboot", "1", "0"], "Invalid game package name."),
        ):
            with self.subTest(arguments=arguments):
                self.trace.unlink(missing_ok=True)
                result, calls = self.run_apply(arguments)
                self.assertFailedWith(result, reason)
                self.assertEqual("", calls)
                self.assertFalse(self.staging.exists())
        # A refused request leaves the last good bundle (shown in the MOD screen's folder) alone.
        (self.staging / "bundles").mkdir(parents=True)
        (self.staging / "bundles/e6b53fac297abd1a.uab").write_text("last good\n")
        result, calls = self.run_apply([en, "0", "2"])
        self.assertTrue((self.staging / "bundles/e6b53fac297abd1a.uab").exists())
        self.assertNotEqual(0, result.returncode)
        self.assertIn("Invalid MOD selection.", result.stderr)
        self.assertEqual("", calls)

    def test_a_missing_runtime_is_reported_before_the_game_is_stopped(self):
        en = "com.kurogame.gplay.punishing.grayraven.en"
        cases = (
            ("builder/pgr_gm_bundle.py", ["1", "0"], "Server runtime is incomplete."),
            ("server/.runtime-verified", ["1", "0"], "Server runtime is incomplete."),
            ("server/.venv", ["0", "1"], "Server runtime is incomplete."),
            ("runtime/modctl.py", ["0", "0"], "Server runtime is incomplete."),
            ("rish/rish", ["0", "0"], "Server runtime is incomplete."),
            # Without its dex, rish says so and stops: that is missing files, not Shizuku.
            ("rish/rish_shizuku.dex", ["1", "0"], "Server runtime is incomplete."),
        )
        for missing, flags, reason in cases:
            with self.subTest(missing=missing):
                self.tearDown()
                self.setUp()
                target = self.release / missing
                shutil.rmtree(target) if target.is_dir() else target.unlink()
                result, calls = self.run_apply([en, *flags], env={"PATH": self.fake_proot_path()})
                self.assertFailedWith(result, reason)
                self.assertEqual("", calls)
        # Nothing installed at all (or the server files deleted).
        shutil.rmtree(self.release)
        result, calls = self.run_apply([en, "1", "0"])
        self.assertFailedWith(result, "Run install first.")
        self.assertEqual("", calls)

    def test_termux_in_another_android_user_is_refused_before_the_game_is_stopped(self):
        en = "com.kurogame.gplay.punishing.grayraven.en"
        result, calls = self.run_apply([en, "1", "0"], env={"PATH": self.fake_proot_path()},
                                       before='id() { [ "$1" = -u ] && echo 1010123; }\n')
        self.assertFailedWith(result, "MODs can only be changed when Termux runs in the phone's main user "
                                      "(not a work profile, second space or dual app).")
        self.assertEqual("", calls)

    def test_a_writable_rish_dex_is_made_read_only_before_rish_runs(self):
        dex = self.release / "rish/rish_shizuku.dex"
        dex.chmod(0o600)
        result, calls = self.run_apply(["com.kurogame.gplay.punishing.grayraven.en", "1", "0"],
                                       env={"PATH": self.fake_proot_path()})
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(0o400, dex.stat().st_mode & 0o777)

    def fake_proot_path(self):
        bin_dir = self.root / "bin"
        bin_dir.mkdir(exist_ok=True)
        (bin_dir / "proot-distro").write_text("#!/bin/sh\nexit 0\n")
        (bin_dir / "proot-distro").chmod(0o755)
        return str(bin_dir) + os.pathsep + os.environ["PATH"]

    def test_too_little_storage_is_reported_before_the_game_is_stopped(self):
        result, calls = self.run_apply(["com.kurogame.gplay.punishing.grayraven.en", "1", "0"],
                                       env={"INFINITE_LOOP_MOD_FREE_MB": "999999999", "PATH": self.fake_proot_path()})
        self.assertEqual("", calls)
        self.assertNotEqual(0, result.returncode)
        reason = [line for line in result.stderr.splitlines() if line.strip()][-2]
        self.assertRegex(reason, r"^No space left on device: [0-9]+ MB free in .*mod-staging, 999999999 MB needed to change MODs\.$")

    @unittest.skipIf(hasattr(os, "geteuid") and os.geteuid() == 0, "root can write to a read-only folder")
    def test_a_shared_folder_termux_cannot_write_is_reported_before_the_game_is_stopped(self):
        self.staging.parent.mkdir(parents=True)
        self.staging.parent.chmod(0o500)
        try:
            result, calls = self.run_apply(["com.kurogame.gplay.punishing.grayraven.en", "1", "0"], env={"PATH": self.fake_proot_path()})
        finally:
            self.staging.parent.chmod(0o700)
        self.assertFailedWith(result, f"Cannot write to {self.staging.parent}. Allow Termux to use storage, then try again.")
        self.assertEqual("", calls)

    def test_a_stale_bundle_is_never_installed_and_a_good_run_leaves_only_its_own_bundle(self):
        (self.staging / "bundles").mkdir(parents=True)
        (self.staging / "source").mkdir()
        (self.staging / "bundles/e6b53fac297abd1a.uab").write_text("stale from an older game version\n")
        (self.staging / "bundles/0000000000000000.uab").write_text("stale\n")
        (self.staging / "source/0000000000000000.uab").write_text("stale\n")
        result, calls = self.run_apply(["com.kurogame.gplay.punishing.grayraven.en", "1", "0"], env={"PATH": self.fake_proot_path()})
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn("installed built", calls)
        self.assertNotIn("stale", calls)
        self.assertEqual(["e6b53fac297abd1a.uab"], sorted(path.name for path in (self.staging / "bundles").iterdir()))
        # The copy of the original game file is not kept.
        self.assertFalse((self.staging / "source").exists())

    def test_a_build_killed_half_way_leaves_no_partial_bundle_and_installs_nothing(self):
        result, calls = self.run_apply(["com.kurogame.gplay.punishing.grayraven.en", "1", "0"], build="killed",
                                       env={"PATH": self.fake_proot_path()})
        self.assertFailedWith(result, "Building the selected MODs failed (exit 137 (SIGKILL: often Android killing it for "
                                      "memory, or for the phantom process limit)).")
        self.assertIn("phase=Building selected MODs status=failed", result.stderr)
        self.assertNotIn(" install ", calls)
        self.assertFalse((self.staging / "bundles").exists())
        self.assertFalse((self.staging / "source").exists())

    def test_a_build_that_hangs_is_stopped_at_its_time_limit_and_leaves_nothing(self):
        # Without a limit a hung build kept the MOD lock (and the launcher's "Building") until Termux was restarted.
        bin_dir = self.root / "bin"
        bin_dir.mkdir()
        guest = self.root / "guest-pid"
        (bin_dir / "proot-distro").write_text('#!/bin/sh\nprintf partial > "$MOD_STAGING/bundles/e6b53fac297abd1a.uab"\n'
                                              f'sleep 30 & echo $! > {shlex.quote(str(guest))}\nwait\n')
        (bin_dir / "proot-distro").chmod(0o755)
        began = time.monotonic()
        result, calls = self.run_apply(["com.kurogame.gplay.punishing.grayraven.en", "1", "0"], before="unset -f timeout proot-distro\n",
                                       env={"PATH": str(bin_dir) + os.pathsep + os.environ["PATH"], "MOD_STAGING": str(self.staging),
                                            "INFINITE_LOOP_MOD_BUILD_SECONDS": "1"})
        self.assertLess(time.monotonic() - began, 20)
        self.assertFailedWith(result, "Building the selected MODs failed (exit 124 (timed out)).")
        self.assertIn("phase=Building selected MODs status=failed", result.stderr)
        self.assertNotIn(" install ", calls)
        self.assertFalse((self.staging / "bundles").exists())
        self.assertFalse(running(int(guest.read_text())), "the hung guest process still runs")

    def test_a_build_that_writes_nothing_installs_nothing(self):
        result, calls = self.run_apply(["com.kurogame.gplay.punishing.grayraven.en", "1", "0"], build="nothing",
                                       env={"PATH": self.fake_proot_path()})
        self.assertFailedWith(result, "Building the selected MODs produced no bundle.")
        self.assertNotIn(" install ", calls)

    RECORDING_PROOT = ('proot-distro() { printf "proot %s\\n" "$*" >> "$TRACE"; '
                       'printf "built\\n" > "$mod_staging/bundles/e6b53fac297abd1a.uab"; }\n')

    def mods(self, base, *names):
        for name in names:
            (base / name).mkdir(parents=True, exist_ok=True)
            (base / name / "mod.json").write_text('{"name": "x"}\n')

    def test_mods_chosen_one_by_one_are_passed_to_the_builder(self):
        self.mods(self.release / "Mods", "core", "gm-menu", "arena-forge")
        self.mods(self.root / "termux/Mods", "my-mod")
        result, calls = self.run_apply(["com.kurogame.gplay.punishing.grayraven.en", "mods", "gm-menu,my-mod"],
                                       before=self.RECORDING_PROOT)
        self.assertEqual(0, result.returncode, result.stderr)
        proot = next(line for line in calls.splitlines() if line.startswith("proot "))
        self.assertIn("ASCNET_MOD_SELECTION=chosen ASCNET_MOD_SELECT=gm-menu,my-mod", proot)
        self.assertIn('options+=(--select "$ASCNET_MOD_SELECT")', calls)
        self.assertIn("installed built", calls)

    def test_an_update_the_launcher_starts_by_itself_never_closes_the_game(self):
        # After a server update the launcher re-applies the MODs on its own ("keep-game"): the stop step only checks that
        # the game is closed (modctl stop --keep-running refuses while it runs), it never closes it.
        self.mods(self.release / "Mods", "core", "gm-menu")
        result, calls = self.run_apply(["com.kurogame.gplay.punishing.grayraven.en", "mods", "gm-menu", "keep-game"],
                                       before=self.RECORDING_PROOT)
        self.assertEqual(0, result.returncode, result.stderr)
        stop = next(line for line in calls.splitlines() if " stop " in line)
        self.assertTrue(stop.endswith("stop --package com.kurogame.gplay.punishing.grayraven.en --keep-running"), stop)
        self.assertIn("installed built", calls)
        # A tap on Apply still closes the game first, as before.
        self.trace.unlink()
        result, calls = self.run_apply(["com.kurogame.gplay.punishing.grayraven.en", "mods", "gm-menu"], before=self.RECORDING_PROOT)
        self.assertEqual(0, result.returncode, result.stderr)
        stop = next(line for line in calls.splitlines() if " stop " in line)
        self.assertNotIn("--keep-running", stop)

    def test_a_running_game_stops_the_launchers_own_update_before_any_file_changes(self):
        self.mods(self.release / "Mods", "core", "gm-menu")
        refusing = ('python3() { if [[ $1 == - || $1 == -c ]]; then command python3 "$@"; return; fi\n'
                    '    printf "modctl %s\\n" "$*" >> "$TRACE"\n'
                    '    case " $* " in *" stop "*"--keep-running"*) echo "Close PGR before changing MODs." >&2; return 1 ;; esac; }\n')
        result, calls = self.run_apply(["com.kurogame.gplay.punishing.grayraven.en", "mods", "gm-menu", "keep-game"],
                                       before=refusing)
        self.assertNotEqual(0, result.returncode)
        self.assertIn("Close PGR before changing MODs.", result.stderr)
        self.assertEqual(1, len(calls.splitlines()), calls)
        self.assertFalse((self.staging / "bundles/e6b53fac297abd1a.uab").exists())

    def test_an_older_launchers_two_switches_still_build(self):
        result, calls = self.run_apply(["com.kurogame.gplay.punishing.grayraven.en", "1", "1"], before=self.RECORDING_PROOT)
        self.assertEqual(0, result.returncode, result.stderr)
        proot = next(line for line in calls.splitlines() if line.startswith("proot "))
        self.assertIn("ASCNET_MOD_GM=1 ASCNET_MOD_LUA=1 ASCNET_MOD_SELECTION=legacy", proot)

    def test_no_mod_chosen_restores_the_original_game(self):
        (self.release / "builder/pgr_gm_bundle.py").unlink()
        result, calls = self.run_apply(["com.kurogame.gplay.punishing.grayraven.en", "mods", "-"])
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(["stop", "discover", "remove"],
                         [re.search(r" (stop|discover|remove) ", line).group(1) for line in calls.splitlines()])

    def test_a_bad_or_missing_choice_is_refused_before_the_game_is_stopped(self):
        en = "com.kurogame.gplay.punishing.grayraven.en"
        self.mods(self.release / "Mods", "core", "gm-menu")
        for selection, reason in (
            ("gone-mod", "A chosen MOD is no longer on the phone: gone-mod."),
            ("gm-menu,gone-mod", "A chosen MOD is no longer on the phone: gone-mod."),
            ("core", "Invalid MOD selection."), ("gm-menu,gm-menu", "Invalid MOD selection."),
            ("gm-menu,,x", "Invalid MOD selection."), ("*", "Invalid MOD selection."), ("../x", "Invalid MOD selection."),
            ("_hidden", "Invalid MOD selection."), ("", "Invalid MOD selection."), ("a b", "Invalid MOD selection."),
        ):
            with self.subTest(selection=selection):
                self.trace.unlink(missing_ok=True)
                result, calls = self.run_apply([en, "mods", selection])
                self.assertFailedWith(result, reason)
                self.assertEqual("", calls)

    def test_the_classic_lobby_is_left_out_of_another_game(self):
        self.mods(self.release / "Mods", "core", "classic-lobby", "arena-forge")
        result, calls = self.run_apply(["com.kurogame.gplay.punishing.grayraven.en", "mods", "arena-forge,classic-lobby"],
                                       before=self.RECORDING_PROOT)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertNotIn("classic-lobby --package", calls)
        proot = next(line for line in calls.splitlines() if line.startswith("proot "))
        self.assertIn("ASCNET_CLASSIC=0", proot)
        self.assertIn("[[ $ASCNET_CLASSIC == 1 ]] || options+=(--exclude-classic-lobby)", calls)

    def test_restoring_needs_no_builder_and_stops_the_game_only_after_the_checks(self):
        (self.release / "builder/pgr_gm_bundle.py").unlink()
        result, calls = self.run_apply(["com.kurogame.gplay.punishing.grayraven.en", "0", "0"])
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(["stop", "discover", "remove"],
                         [re.search(r" (stop|discover|remove) ", line).group(1) for line in calls.splitlines()])

    def test_a_run_stopped_by_a_signal_ends_with_a_reason_and_cleans_up(self):
        before = 'proot-distro() { printf "partial" > "$mod_staging/bundles/e6b53fac297abd1a.uab"; kill -TERM $$; }\n'
        result, calls = self.run_apply(["com.kurogame.gplay.punishing.grayraven.en", "1", "0"], before=before,
                                       env={"PATH": self.fake_proot_path()})
        self.assertEqual(143, result.returncode, result.stderr)
        self.assertFailedWith(result, "The MOD change was interrupted (exit 143 (killed by SIGTERM)).")
        self.assertIn("phase=Building selected MODs status=failed exit=143", result.stderr)
        self.assertNotIn(" install ", calls)
        self.assertFalse((self.staging / "bundles").exists())


@unittest.skipUnless(BASH and shutil.which("flock"), "needs bash and flock")
class ModCommandTests(unittest.TestCase):
    """The whole command as the launcher runs it: a failure always exits non-zero with its reason on the last lines."""

    def run_setup(self, home, *arguments):
        return subprocess.run([BASH, str(ANDROID / "setup.sh"), *arguments], capture_output=True, text=True, timeout=60,
                              env=dict(os.environ, HOME=str(home)))

    def test_without_an_installed_server_nothing_is_touched(self):
        with tempfile.TemporaryDirectory() as directory:
            result = self.run_setup(directory, "mod-apply", "com.kurogame.gplay.punishing.grayraven.en", "1", "0")
            self.assertEqual(1, result.returncode, result.stdout + result.stderr)
            output = [line for line in (result.stdout + result.stderr).splitlines() if line.strip()]
            self.assertIn("Run install first.", output)
            self.assertRegex(output[-1], r"^phase=initializing status=failed exit=1 ")

    def test_an_older_launchers_server_connection_mod_is_refused_before_anything_runs(self):
        # The game server connection MOD was removed: an older launcher's request for it is refused with what to do,
        # before any lock, log or game file, so that launcher never records a MOD that is not there.
        with tempfile.TemporaryDirectory() as directory:
            result = self.run_setup(directory, "mod-apply", "com.kurogame.gplay.punishing.grayraven.en", "1", "0",
                                    "local", "http://127.0.0.1:8080")
            self.assertEqual(1, result.returncode, result.stdout + result.stderr)
            output = [line for line in (result.stdout + result.stderr).splitlines() if line.strip()]
            self.assertIn("The game server connection MOD was removed. Update the launcher, then apply the MODs again.", output)
            self.assertRegex(output[-1], r"^phase=initializing status=failed exit=1 ")
            self.assertNotIn("Run install first.", result.stdout + result.stderr)

    def test_the_mod_list_reads_the_release_and_the_players_folder(self):
        with tempfile.TemporaryDirectory() as directory:
            home = Path(directory)
            root = home / ".local/share/infinite-loop"
            release = root / "releases/runtime.1"
            (release / "server").mkdir(parents=True)
            (release / "runtime").mkdir()
            shutil.copy(ANDROID / "runtime/modctl.py", release / "runtime/modctl.py")
            (root / "current").symlink_to(release)
            for base, name in ((release / "Mods", "gm-menu"), (release / "Mods", "core"), (root / "Mods", "my-mod")):
                (base / name).mkdir(parents=True)
                (base / name / "mod.json").write_text('{"name": "%s", "core": %s}' % (name, "true" if name == "core" else "false"))
            (release / "builder").mkdir()
            for name in ("pgr_gm_bundle.py", "pgr_bundles.py"):
                (release / "builder" / name).write_text("# builder\n")
            result = self.run_setup(home, "mod-list")
            self.assertEqual(0, result.returncode, result.stdout + result.stderr)
            lines = result.stdout.splitlines()
            self.assertEqual(["cradle-mod-list 1", "mod\tgm-menu\tbundled\tgm-menu\t", "mod\tmy-mod\town\tmy-mod\t"],
                             [line for line in lines if not line.startswith("fp")])
            # What each MOD, the core and the installed builder hold, so the launcher sees MODs older than these files.
            self.assertEqual(["fp\tgm-menu", "fp\tmy-mod", "fp-core", "fp-builder"],
                             [line.rsplit("\t", 1)[0] for line in lines if line.startswith("fp")])
            # An older runtime does not know the command: the launcher reads its usage line as "update the server".
            self.assertNotEqual(0, self.run_setup(home, "mod-list", "extra").returncode)

    def test_a_second_command_is_refused_while_one_runs(self):
        with tempfile.TemporaryDirectory() as directory:
            lock = Path(directory) / ".cache/infinite-loop-mod.lock"
            lock.parent.mkdir(parents=True)
            holder = subprocess.Popen([BASH, "-c", PRELUDE + functions("mod_lock_record", "mod_lock_holders", "mod_operation_lock")
                                       + f"mod_operation_lock {shlex.quote(str(lock))}\necho held\nsleep 30"],
                                      stdout=subprocess.PIPE, text=True)
            try:
                self.assertEqual("held", holder.stdout.readline().strip())
                result = self.run_setup(directory, "mod-apply", "com.kurogame.gplay.punishing.grayraven.en", "0", "0")
                self.assertEqual(1, result.returncode)
                self.assertIn("Another MOD operation is active.", result.stderr)
            finally:
                holder.kill()
                holder.wait()
                holder.stdout.close()



@unittest.skipUnless(BASH and shutil.which("flock") and Path("/proc/self/stat").exists(), "needs bash, flock and /proc")
class ModAliveTests(unittest.TestCase):
    """`setup.sh mod-alive`: what the launcher asks when a MOD command's answer is overdue (Termux closed under the run)."""

    PACKAGE = "com.kurogame.gplay.punishing.grayraven.en"

    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.home = Path(directory.name)
        self.lock = self.home / ".cache/infinite-loop-mod.lock"
        self.lock.parent.mkdir(parents=True)
        self.log = self.home / ".cache/infinite-loop-logs/mod-apply.log"

    def ask(self, *extra):
        began = time.monotonic()
        result = subprocess.run([BASH, str(ANDROID / "setup.sh"), "mod-alive", *extra], capture_output=True, text=True,
                                timeout=30, env=dict(os.environ, HOME=str(self.home)))
        self.assertLess(time.monotonic() - began, 10, "the check must answer at once")
        return result

    def answer(self):
        result = self.ask()
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        return dict(line.split("=", 1) for line in result.stdout.splitlines() if "=" in line)

    def start_run(self, command="mod-apply"):
        """A MOD command as Termux runs it: `bash setup.sh <command> ...`, which takes and records the MOD lock (the trailing
        command keeps bash from replacing itself with sleep, as the real wrapper, with work after its pipeline, never does)."""
        script = (PRELUDE + functions("mod_lock_record", "mod_lock_holders", "mod_operation_lock")
                  + f"mod_operation_lock {shlex.quote(str(self.lock))}\necho held\nsleep 30\ntrue\n")
        arguments = [] if command is None else ["setup.sh", command, self.PACKAGE, "1", "0"]
        run = subprocess.Popen([BASH, "-c", script, *arguments], stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True)
        self.addCleanup(self.stop, run)
        self.assertEqual("held", run.stdout.readline().strip())
        return run

    @staticmethod
    def stop(run):
        if run.poll() is None:
            run.kill()
        run.wait()
        run.stdout.close()

    def test_nothing_recorded_means_no_run_is_alive(self):
        self.assertEqual("none", self.answer()["mod-run"])
        self.lock.write_text("")
        self.assertEqual("none", self.answer()["mod-run"])

    def test_a_running_mod_apply_is_reported_alive_and_left_alone(self):
        run = self.start_run()
        self.log.parent.mkdir(parents=True)
        self.log.write_text("phase=Detecting client Lua bundle status=ok\n2026-01-31T12:34:56.789+0900 [mod] x\n"
                            "phase=Building selected MODs status=ok\n")
        answer = self.answer()
        self.assertEqual("running", answer["mod-run"])
        self.assertEqual("mod-apply", answer["command"])
        self.assertEqual("Building selected MODs", answer["phase"])
        self.assertRegex(answer["log-age"], r"^-?[0-9]+$")
        # Read only: the run keeps its lock and its record.
        self.assertIsNone(run.poll())
        self.assertEqual(str(run.pid), self.lock.read_text().split()[0])
        busy = subprocess.run([BASH, "-c", f"exec 6>>{shlex.quote(str(self.lock))}; flock -n 6"], timeout=10)
        self.assertEqual(1, busy.returncode, "the check must not have released or taken the run's lock")

    def test_a_run_killed_with_termux_is_reported_over(self):
        run = self.start_run()
        run.send_signal(signal.SIGKILL)
        run.wait()
        self.assertEqual("ended", self.answer()["mod-run"])

    def test_a_reused_pid_is_not_the_recorded_run(self):
        # Our own PID with another start time: the recorded run ended and something else got its number.
        self.lock.write_text(f"{os.getpid()} 1\n")
        self.assertEqual("ended", self.answer()["mod-run"])

    def test_another_kind_of_job_holding_the_lock_is_not_the_awaited_mod_change(self):
        self.start_run("cdn-audit")
        answer = self.answer()
        self.assertEqual("ended", answer["mod-run"])
        self.assertEqual("cdn-audit", answer["command"])

    def test_a_live_run_whose_command_line_names_no_command_is_never_called_over(self):
        # Ending the wait on a run that still works would only make the user apply twice: when in doubt, it runs.
        self.start_run(None)
        answer = self.answer()
        self.assertEqual("running", answer["mod-run"])
        self.assertEqual("unknown", answer["command"])

    def test_a_malformed_request_is_refused(self):
        result = self.ask("extra")
        self.assertEqual(1, result.returncode)
        self.assertIn("Usage: bash setup.sh mod-alive", result.stderr)

    def test_the_check_takes_no_lock_and_writes_no_log(self):
        dispatch = SETUP[SETUP.index("    mod-alive)\n"):]
        dispatch = dispatch[:dispatch.index(";;")]
        self.assertNotIn("flock", dispatch)
        # It answers before the locks of the MOD commands and before the logged run (which would truncate mod-apply.log).
        self.assertLess(SETUP.index("    mod-alive)\n"), SETUP.index("if [[ ${INFINITE_LOOP_LOGGED:-0} != 1 ]]; then"))
        for line in SETUP.splitlines():
            if "mod_operation_lock" in line or "component_lock" in line or line.lstrip().startswith(("mod-probe|", "install|")):
                self.assertNotIn("mod-alive", line)
        self.assertFalse(self.log.exists())
        self.answer()
        self.assertFalse(self.log.exists())

    def test_the_launcher_asks_it_and_reads_the_answer_it_prints(self):
        java = (ANDROID / "launcher/app/src/main/java/jp/cradle/link")
        activity = (java / "MainActivity.java").read_text(encoding="utf-8")
        liveness = (java / "ModLiveness.java").read_text(encoding="utf-8")
        self.assertIn('new String[] {SETUP_PATH, "mod-alive"}', activity)
        for key in ('"mod-run"', '"command"', '"phase"', '"log-age"', '"running"', '"ended"', '"none"'):
            self.assertIn(key, liveness)


if __name__ == "__main__":
    unittest.main()
