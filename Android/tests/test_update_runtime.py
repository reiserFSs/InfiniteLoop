import hashlib
import importlib.util
import io
import tarfile
import os
import shutil
import stat
import subprocess
import sys
import tempfile
import time
import unittest
import zipfile
from pathlib import Path


SCRIPT = Path(__file__).parents[1] / "launcher/app/src/main/assets/update-runtime.sh"
PARTS_SCRIPT = Path(__file__).parents[1] / "server_parts.py"
REPO = "owner/repo"
TAG = "android-v0.3.0"
ARCHIVE = "Infinite-Loop-Android.zip"
SERVER_ARCHIVE = "Infinite-Loop-Server.zip"
SETUP_ARCHIVE = "Infinite-Loop-Setup.zip"
RUNTIME_ARCHIVE = "Infinite-Loop-Runtime.zip"
RUNTIME_ID = "Infinite-Loop-Runtime.id"

# A stand-in curl: serves files from $FAKE_RELEASE by the URL's last segment and logs every URL it is asked for.
FAKE_CURL = """#!/usr/bin/env bash
out=
url=
head=0
resume=0
while [[ $# -gt 0 ]]; do
    case $1 in
        --version) [[ -z ${FAKE_CURL_BROKEN:-} || -f $FAKE_REPAIRED ]] && exit 0; echo 'CANNOT LINK EXECUTABLE "curl"' >&2; exit 127 ;;
        -o) out=$2; shift 2 ;;
        -fsSLI) head=1; shift ;;
        -C) resume=1; shift 2 ;;
        --proto|--proto-redir|--max-redirs|--retry|--connect-timeout|--speed-limit|--speed-time|--max-time|--retry-max-time) shift 2 ;;
        -*) shift ;;
        *) url=$1; shift ;;
    esac
done
src="$FAKE_RELEASE/${url##*/}"
if [[ $head == 1 ]]; then
    [[ -f $src ]] || exit 22
    printf 'HTTP/2 200\\r\\ncontent-length: %s\\r\\n\\r\\n' "$(stat -c %s "$src")"
    exit 0
fi
printf '%s\\n' "$url" >> "$FAKE_LOG"
if [[ -n ${FAKE_STARTED:-} ]]; then
    : > "$FAKE_STARTED/${url##*/}"
    # Hold every other download until this one has started: only downloads that run side by side get through.
    if [[ -n ${FAKE_REQUIRE_STARTED:-} && ${url##*/} != "$FAKE_REQUIRE_STARTED" && ${url##*/} == *.@(zip|tar.gz) ]]; then
        for _ in {1..100}; do [[ -e $FAKE_STARTED/$FAKE_REQUIRE_STARTED ]] && break; sleep .05; done
        [[ -e $FAKE_STARTED/$FAKE_REQUIRE_STARTED ]] || exit 22
    fi
fi
[[ -f $src ]] || exit 22
# A download that never ends (a stalled connection): its process id is noted, and it lets go of the test's output.
if [[ -n ${FAKE_HANG:-} && ${url##*/} == "$FAKE_HANG" ]]; then
    printf '%s\n' "$$" > "$FAKE_HANG_PID"
    exec sleep 120 </dev/null >/dev/null 2>&1
fi
if [[ -n ${FAKE_DOWNLOAD_MARKER:-} && $url == */Infinite-Loop-Android.zip ]]; then
    : > "$FAKE_DOWNLOAD_MARKER"
    while [[ ! -e $FAKE_DOWNLOAD_CONTINUE ]]; do sleep .05; done
fi
# A connection that breaks once, after FAKE_CUT_BYTES bytes of FAKE_CUT.
if [[ -n ${FAKE_CUT:-} && ${url##*/} == "$FAKE_CUT" && ! -e $FAKE_CUT_DONE ]]; then
    : > "$FAKE_CUT_DONE"
    head -c "$FAKE_CUT_BYTES" "$src" > "$out"
    exit 18
fi
# -C -: the rest of a file already begun, as a server answering a range request does (or curl's "cannot resume").
if [[ $resume == 1 && -s $out && -n ${FAKE_NO_RANGES:-} ]]; then
    exit 33
fi
if [[ $resume == 1 && -s $out ]]; then
    have=$(stat -c %s "$out")
    printf '%s %s\n' "${url##*/}" "$have" >> "$FAKE_LOG.resumed"
    tail -c +$(( have + 1 )) "$src" >> "$out"
    exit 0
fi
cp "$src" "$out"
"""


class UpdateRuntimeScriptTests(unittest.TestCase):
    def setUp(self):
        for tool in ("bash", "unzip", "sha256sum", "awk"):
            if shutil.which(tool) is None:
                self.skipTest(f"{tool} is unavailable")
        self.root = Path(tempfile.mkdtemp())
        self.addCleanup(shutil.rmtree, self.root, ignore_errors=True)
        self.release = self.root / "release"
        self.bin = self.root / "bin"
        self.home = self.root / "home"
        self.marker = self.root / "setup-ran"
        for folder in (self.release, self.bin, self.home):
            folder.mkdir()
        curl = self.bin / "curl"
        curl.write_text(FAKE_CURL, encoding="utf-8")
        curl.chmod(curl.stat().st_mode | stat.S_IEXEC)
        # The tests run on any machine; the script is told it runs on a 64-bit ARM phone unless a test says otherwise.
        uname = self.bin / "uname"
        uname.write_text('#!/usr/bin/env bash\nif [[ $1 == -m ]]; then echo "${FAKE_MACHINE:-aarch64}"; else exec %s "$@"; fi\n'
                         % shutil.which("uname"), encoding="utf-8")
        uname.chmod(uname.stat().st_mode | stat.S_IEXEC)
        flock = self.bin / "flock"
        flock.write_text('#!/usr/bin/env bash\n[[ ${!#} != 8 || -z ${FAKE_LOCK_BUSY:-} ]]\n', encoding="utf-8")
        flock.chmod(flock.stat().st_mode | stat.S_IEXEC)

    def publish(self, sums_hash=None, with_sums=True, files=("setup.sh", "server-arm64.tar.gz"), newline="\n", setup_extra=""):
        archive = self.release / ARCHIVE
        with zipfile.ZipFile(archive, "w") as bundle:
            if "setup.sh" in files:
                bundle.writestr("setup.sh", f'#!/usr/bin/env bash\nprintf "%s\\n" "$*" > "{self.marker}"\n' + setup_extra)
            if "server-arm64.tar.gz" in files:
                bundle.writestr("server-arm64.tar.gz", "archive")
        digest = sums_hash or hashlib.sha256(archive.read_bytes()).hexdigest()
        if with_sums:
            (self.release / "SHA256SUMS").write_bytes(
                f"{'f' * 64}  Infinite-Loop.apk{newline}{digest.upper()}  {ARCHIVE}{newline}".encode("utf-8"))

    def start_script(self, repo=REPO, tag=TAG, operation="", rolling_args=(), **extra):
        environment = dict(os.environ, PATH=f"{self.bin}{os.pathsep}{os.environ['PATH']}", HOME=str(self.home),
                           FAKE_RELEASE=str(self.release), FAKE_LOG=str(self.root / "curl.log"),
                           FAKE_REPAIRED=str(self.root / "repaired"), **extra)
        # BASH_FOR_TESTS: on Windows a plain "bash" can be the WSL launcher; point it at Git Bash.
        script = SCRIPT.read_text(encoding="utf-8").replace(
            "/sdcard/Download/InfiniteLoop/update-progress.txt", (self.root / "progress.txt").as_posix())
        # Run from a file: on Windows a command line is cut at 8191 characters, which this script is longer than.
        path = self.root / f"update-runtime-{time.monotonic_ns()}.sh"
        path.write_text(script, encoding="utf-8", newline="\n")
        return subprocess.Popen([os.environ.get("BASH_FOR_TESTS", "bash"), path.as_posix(), repo, tag, operation, *rolling_args],
                                stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, env=environment)

    def run_script(self, repo=REPO, tag=TAG, operation="", rolling_args=(), **extra):
        with self.start_script(repo, tag, operation, rolling_args, **extra) as process:
            try:
                stdout, stderr = process.communicate(timeout=30)
            except subprocess.TimeoutExpired:
                process.kill()
                raise
            return subprocess.CompletedProcess(process.args, process.returncode, stdout, stderr)

    def urls(self):
        log = self.root / "curl.log"
        return log.read_text(encoding="utf-8").split() if log.exists() else []

    def test_verified_release_is_installed_with_the_manual_install_command(self):
        self.publish()
        result = self.run_script()
        self.assertEqual(0, result.returncode, result.stderr)
        base = f"https://github.com/{REPO}/releases/download/{TAG}"
        # The runtime id is asked for beside the checksums; this older release has none, and nothing waits for it.
        self.assertEqual(sorted([f"{base}/SHA256SUMS", f"{base}/{RUNTIME_ID}", f"{base}/{ARCHIVE}"]), sorted(self.urls()))
        ran = self.marker.read_text(encoding="utf-8").split()
        self.assertEqual("install", ran[0])
        self.assertTrue(ran[1].endswith("/package/server-arm64.tar.gz"))
        self.assertIn("/infinite-loop-update.", ran[1].replace("\\", "/"))
        self.assertEqual([], list((self.home / ".cache").glob("infinite-loop-update.*")))

    def publish_rolling(self, commit, marker=None):
        path = self.release / f"server-{commit}.tar.gz"
        with tarfile.open(path, "w:gz") as archive:
            for name, data in (("server-revision", (marker or commit).encode() + b"\n"),
                               ("AscNet.dll", b"rolling server")):
                info = tarfile.TarInfo(name)
                info.size = len(data)
                archive.addfile(info, io.BytesIO(data))
        return path, hashlib.sha256(path.read_bytes()).hexdigest()

    def test_rolling_server_replaces_base_payload_and_preserves_setup_arguments(self):
        commit = "a1" * 20
        captured = self.root / "installed.tar.gz"
        self.publish(setup_extra=f'cp -- "$2" "{captured.as_posix()}"\n')
        archive, digest = self.publish_rolling(commit)
        result = self.run_script(rolling_args=(commit, digest))
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn(f"https://github.com/{REPO}/releases/download/android-server-latest/server-{commit}.tar.gz", self.urls())
        self.assertEqual(archive.read_bytes(), captured.read_bytes())
        args = self.marker.read_text(encoding="utf-8").split()
        self.assertEqual(3, len(args))
        self.assertEqual("install", args[0])
        self.assertEqual(TAG.removeprefix("android-v"), args[2])

    def test_next_server_commit_reuses_verified_base_and_runtime(self):
        self.publish_split()
        for commit in ("a" * 40, "b" * 40):
            _, digest = self.publish_rolling(commit)
            result = self.run_script(rolling_args=(commit, digest))
            self.assertEqual(0, result.returncode, result.stderr)
        paths = [url.rsplit("/", 1)[-1] for url in self.urls()]
        self.assertEqual(1, paths.count(SERVER_ARCHIVE))
        self.assertEqual(1, paths.count(RUNTIME_ARCHIVE))
        self.assertIn("server-" + "b" * 40 + ".tar.gz", paths)

    def test_rolling_uses_verified_lightweight_setup_and_reuses_it(self):
        self.publish_split()
        with zipfile.ZipFile(self.release / SERVER_ARCHIVE) as source, zipfile.ZipFile(self.release / SETUP_ARCHIVE, "w") as target:
            for name in source.namelist():
                if name != "server-arm64.tar.gz":
                    target.writestr(name, source.read(name))
        digest = hashlib.sha256((self.release / SETUP_ARCHIVE).read_bytes()).hexdigest()
        with (self.release / "SHA256SUMS").open("a", encoding="utf-8") as sums:
            sums.write(f"{digest}  {SETUP_ARCHIVE}\n")
        for commit in ("c" * 40, "d" * 40):
            _, server_digest = self.publish_rolling(commit)
            result = self.run_script(rolling_args=(commit, server_digest))
            self.assertEqual(0, result.returncode, result.stderr)
        paths = [url.rsplit("/", 1)[-1] for url in self.urls()]
        self.assertNotIn(SERVER_ARCHIVE, paths)
        self.assertEqual(1, paths.count(SETUP_ARCHIVE))
        self.assertEqual(1, paths.count(RUNTIME_ARCHIVE))

    def test_bad_lightweight_setup_checksum_stops_install(self):
        self.publish_split()
        with zipfile.ZipFile(self.release / SETUP_ARCHIVE, "w") as target:
            target.writestr("setup.sh", "bad")
        with (self.release / "SHA256SUMS").open("a", encoding="utf-8") as sums:
            sums.write(f"{'0' * 64}  {SETUP_ARCHIVE}\n")
        commit = "e" * 40
        _, server_digest = self.publish_rolling(commit)
        result = self.run_script(rolling_args=(commit, server_digest))
        self.assertNotEqual(0, result.returncode)
        self.assertIn("Checksum mismatch", result.stderr)
        self.assertFalse(self.marker.exists())

    def test_rolling_checksum_and_revision_mismatches_do_not_install(self):
        commit = "a1" * 20
        for mismatch in ("checksum", "revision"):
            with self.subTest(mismatch=mismatch):
                self.publish()
                _, digest = self.publish_rolling(commit, "b" * 40 if mismatch == "revision" else None)
                result = self.run_script(rolling_args=(commit, "0" * 64 if mismatch == "checksum" else digest))
                self.assertNotEqual(0, result.returncode)
                self.assertFalse(self.marker.exists())

    def test_invalid_rolling_arguments_do_not_download_or_install(self):
        self.publish()
        commit, digest = "a" * 40, "b" * 64
        for args in ((commit,), ("", digest), (commit, ""), ("A" * 40, digest),
                     ("a" * 39, digest), (commit + "/x", digest), (commit, "B" * 64),
                     (commit, "b" * 63), (commit, digest + "/x")):
            with self.subTest(args=args):
                result = self.run_script(rolling_args=args)
                self.assertNotEqual(0, result.returncode)
                self.assertEqual([], self.urls())
                self.assertFalse(self.marker.exists())

    def test_exit_status_survives_a_missing_launcher_callback(self):
        operation = "e46e96b5-2f0a-4c1a-b2d6-50f73e172414"
        self.publish(sums_hash="0" * 64)
        result = self.run_script(operation=operation)
        self.assertNotEqual(0, result.returncode)
        status = self.home / ".cache" / "infinite-loop-updates" / operation
        first, reason = status.read_text(encoding="utf-8").splitlines()
        phase, seconds, code = first.split()
        self.assertEqual("finished", phase)
        self.assertGreater(int(seconds), 0)
        self.assertEqual(result.returncode, int(code))
        # The reason it stopped is kept beside the code, for a status probe that reads the journal before the result.
        self.assertIn(reason, result.stderr)
        self.assertIn("Checksum mismatch", reason)

    def test_busy_runtime_does_not_start_a_download(self):
        self.publish()
        operation = "e46e96b5-2f0a-4c1a-b2d6-50f73e172414"
        progress = self.root / "progress.txt"
        progress.write_text("Downloading 80%", encoding="utf-8")
        result = self.run_script(operation=operation, FAKE_LOCK_BUSY="1")
        self.assertNotEqual(0, result.returncode)
        self.assertIn("Another runtime operation is active", result.stderr)
        self.assertEqual([], self.urls())
        self.assertFalse(self.marker.exists())
        self.assertEqual("Downloading 80%", progress.read_text(encoding="utf-8"))
        first, reason = (self.home / ".cache/infinite-loop-updates" / operation).read_text(encoding="utf-8").splitlines()
        phase, _, status = first.split()
        self.assertEqual(("finished", str(result.returncode)), (phase, status))
        self.assertEqual("Another runtime operation is active.", reason)

    def test_an_update_waits_for_the_server_that_is_still_stopping(self):
        # The launcher starts the update once the server's ports have closed; the stopping server holds the runtime lock until
        # its last service ended. A 10-second wait ended the update with "Another runtime operation is active." when MongoDB
        # took longer than that.
        stop = self.home / ".local/share/infinite-loop/control/stop"
        stop.parent.mkdir(parents=True)
        stop.touch()
        calls = self.root / "lock-calls"
        flock = self.bin / "flock"
        # Busy for the runtime lock (fd 8) for 15 tries (seconds), and the stop request is gone 2 tries before it is free.
        flock.write_text('''#!/usr/bin/env bash
[[ ${!#} == 8 ]] || exit 0
n=$(( $(cat "$LOCK_CALLS" 2>/dev/null || echo 0) + 1 )); echo "$n" > "$LOCK_CALLS"
(( n < 13 )) || rm -f "$STOP_FILE"
(( n >= 15 ))
''', encoding="utf-8")
        self.publish()
        result = self.run_script(LOCK_CALLS=str(calls), STOP_FILE=str(stop))
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertTrue(self.marker.exists())
        self.assertEqual("15", calls.read_text(encoding="utf-8").strip())
        stop.touch()
        calls.unlink()
        self.marker.unlink()
        flock.write_text('#!/usr/bin/env bash\n[[ ${!#} != 8 ]]\n', encoding="utf-8")
        result = self.run_script()
        self.assertNotEqual(0, result.returncode, "a stop request that never ends does not hold the update forever")
        self.assertIn("Another runtime operation is active", result.stderr)
        self.assertFalse(self.marker.exists())

    def test_abandoned_work_is_removed_only_after_lock_acquisition(self):
        cache = self.home / ".cache"
        cache.mkdir()
        abandoned = [cache / "infinite-loop-update.a1B2c3D4", cache / "infinite-loop-runtime-cache.4D3c2B1a"]
        unrelated = [cache / "infinite-loop-update.backup", cache / "infinite-loop-runtime-cache"]
        for folder in abandoned + unrelated:
            folder.mkdir()
            (folder / "data").touch()
        self.publish()
        self.assertNotEqual(0, self.run_script(FAKE_LOCK_BUSY="1").returncode)
        self.assertTrue(all(folder.exists() for folder in abandoned))
        result = self.run_script()
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertFalse(any(folder.exists() for folder in abandoned))
        self.assertTrue(all((folder / "data").exists() for folder in unrelated))

    @unittest.skipUnless(shutil.which("flock"), "flock unavailable")
    def test_concurrent_update_waits_and_reuses_the_verified_install(self):
        flock = self.bin / "flock"
        flock.write_text('''#!/usr/bin/env bash
if [[ $1 == -w && ${!#} == 5 && -n ${WAITING_MARKER:-} ]]; then : > "$WAITING_MARKER"; fi
exec "$REAL_FLOCK" "$@"
''', encoding="utf-8")
        real_flock = shutil.which("flock")
        started = self.root / "downloading"
        waiting = self.root / "waiting"
        release = self.root / "continue-download"
        operation = "e46e96b5-2f0a-4c1a-b2d6-50f73e172414"
        self.publish(setup_extra='''root="$HOME/.local/share/infinite-loop"
mkdir -p "$root/releases/test/server"
printf verified > "$root/releases/test/server/.runtime-verified"
ln -s releases/test "$root/current"
''')
        with self.start_script(REAL_FLOCK=real_flock, FAKE_DOWNLOAD_MARKER=str(started), FAKE_DOWNLOAD_CONTINUE=str(release)) as first:
            second = None
            try:
                deadline = time.monotonic() + 10
                while first.poll() is None and not started.exists() and time.monotonic() < deadline:
                    time.sleep(.05)
                self.assertTrue(started.exists())
                second = self.start_script(operation=operation, REAL_FLOCK=real_flock, WAITING_MARKER=str(waiting))
                deadline = time.monotonic() + 10
                journal = self.home / ".cache/infinite-loop-updates" / operation
                while second.poll() is None and not waiting.exists() and time.monotonic() < deadline:
                    time.sleep(.05)
                self.assertTrue(waiting.exists())
                self.assertIn("running", journal.read_text(encoding="utf-8"))
                self.assertIsNone(second.poll())
                # SHA256SUMS, the (absent) runtime id and the archive: the waiting update downloads nothing.
                self.assertEqual(3, len(self.urls()))
                release.touch()
                for process in (first, second):
                    _, error = process.communicate(timeout=10)
                    self.assertEqual(0, process.returncode, error)
                self.assertEqual(3, len(self.urls()))
                self.assertEqual("0", journal.read_text(encoding="utf-8").split()[-1])
            finally:
                release.touch(exist_ok=True)
                for process in (first, second):
                    if process is not None:
                        if process.poll() is None:
                            process.kill()
                        process.communicate(timeout=10)

    def test_every_step_is_logged_to_its_own_file_and_nothing_more_reaches_the_launcher(self):
        import re
        line = re.compile(r"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}[+-]\d{4} \[update/[a-z0-9]+\] ")
        self.publish()
        result = self.run_script()
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual("", result.stdout)
        self.assertEqual("", result.stderr)
        log = (self.home / ".cache/infinite-loop-logs/update-runtime.log").read_text(encoding="utf-8")
        self.assertTrue(all(line.match(entry) for entry in log.splitlines()), log)
        for expected in ("[update/start] update-runtime.sh: repository owner/repo, release android-v0.3.0",
                         "[update/space] free space before the update:", "[update/lock] runtime lock taken in",
                         f"[update/fetch] {ARCHIVE}: starting from https://github.com/{REPO}/releases/download/{TAG}/{ARCHIVE}",
                         f"[update/fetch] {ARCHIVE}: exit 0 (ok) in", f"[update/sha256] {ARCHIVE}: ",
                         f"[update/verify] {ARCHIVE}: sha256 matches", f"[update/unpack] {ARCHIVE}: unzip exit 0 in",
                         "[update/install] setup.sh install exit 0 in", "[update/end] the update ended with exit 0 after",
                         "[update/space] free space at the end:"):
            self.assertIn(expected, log)
        self.assertNotIn("[update/fail]", log)
        self.assertNotIn("?", "".join(re.findall(r"https://\S+", log)))
        # Copied beside the progress file, where the launcher's log export reads it.
        self.assertEqual(log, (self.root / "update-runtime.log").read_text(encoding="utf-8"))
        # A failed update says why in the log; the launcher still sees only the message.
        self.publish(sums_hash="0" * 64)
        failed = self.run_script()
        self.assertNotEqual(0, failed.returncode)
        self.assertEqual("Checksum mismatch; the update was not installed.\n", failed.stderr)
        log = (self.home / ".cache/infinite-loop-logs/update-runtime.log").read_text(encoding="utf-8")
        self.assertIn(f"[update/verify] {ARCHIVE}: sha256 mismatch: expected {'0' * 64}", log)
        self.assertIn("[update/fail] stopped: Checksum mismatch; the update was not installed. (line", log)
        self.assertIn("[update/end] the update ended with exit 1 after", log)

    def test_the_update_log_moves_to_one_older_copy_past_2_mib(self):
        logs = self.home / ".cache/infinite-loop-logs"
        logs.mkdir(parents=True)
        (logs / "update-runtime.log").write_bytes(b"x" * (2 * 1024 * 1024 + 1))
        self.publish()
        self.assertEqual(0, self.run_script().returncode)
        self.assertEqual(2 * 1024 * 1024 + 1, (logs / "update-runtime.log.1").stat().st_size)
        self.assertLess((logs / "update-runtime.log").stat().st_size, 64 * 1024)

    def test_every_download_resumes_the_file_it_has_when_it_retries(self):
        script = SCRIPT.read_text(encoding="utf-8")
        fetch = script[script.index("fetch() {"):script.index("}", script.index("fetch() {"))]
        self.assertIn("--retry-all-errors", fetch)
        self.assertIn("-C -", fetch)

    def test_an_update_stops_before_downloading_when_the_phone_is_nearly_full(self):
        self.publish()
        result = self.run_script(INFINITE_LOOP_MIN_FREE_MB="999999999")
        self.assertNotEqual(0, result.returncode)
        self.assertIn("No space left on device", result.stderr)
        self.assertIn("MB needed for the update", result.stderr)
        self.assertEqual([], self.urls())
        self.assertFalse(self.marker.exists())
        self.assertEqual([], list((self.home / ".cache").glob("infinite-loop-update.*")))

    def fake_free_storage(self, free_mb):
        df = self.bin / "df"
        df.write_text(f"#!/usr/bin/env bash\nprintf 'Filesystem blocks used available capacity mount\\n/dev/test 0 0 {free_mb * 1024} 0%% /\\n'\n",
                      encoding="utf-8")
        df.chmod(stat.S_IRWXU)

    def test_unrelated_downloads_do_not_count_as_free_space(self):
        self.publish()
        self.fake_free_storage(100)
        cache = self.home / ".cache/infinite-loop-downloads"
        cache.mkdir(parents=True)
        (cache / ("a" * 64)).write_bytes(b"x" * (2 * 1024 * 1024))

        result = self.run_script(INFINITE_LOOP_MIN_FREE_MB="101")

        self.assertNotEqual(0, result.returncode)
        self.assertIn("No space left on device: 100 MB free, 101 MB needed", result.stderr)
        self.assertTrue(any(url.endswith("/SHA256SUMS") for url in self.urls()))
        self.assertFalse(any(url.endswith("/" + ARCHIVE) for url in self.urls()))
        self.assertFalse(self.marker.exists())

    def test_cached_bytes_of_the_planned_download_count_as_free_space(self):
        self.publish()
        self.fake_free_storage(100)
        archive = self.release / ARCHIVE
        with zipfile.ZipFile(archive, "a") as bundle:
            bundle.writestr("fixture-padding", b"x" * (3 * 1024 * 1024))
        data = archive.read_bytes()
        checksum = hashlib.sha256(data).hexdigest()
        (self.release / "SHA256SUMS").write_text(f"{checksum}  {ARCHIVE}\n", encoding="utf-8")
        cache = self.home / ".cache/infinite-loop-downloads"
        cache.mkdir(parents=True)
        offset = 2 * 1024 * 1024
        (cache / checksum).write_bytes(data[:offset])

        result = self.run_script(INFINITE_LOOP_MIN_FREE_MB="101")

        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(f"{ARCHIVE} {offset}\n", (self.root / "curl.log.resumed").read_text(encoding="utf-8"))
        self.assertTrue(self.marker.exists())

    def test_a_phone_that_cannot_run_the_server_downloads_nothing(self):
        self.publish()
        result = self.run_script(FAKE_MACHINE="x86_64")
        self.assertNotEqual(0, result.returncode)
        self.assertIn("Install requires an ARM64 device", result.stderr)
        self.assertIn("x86_64", result.stderr)
        self.assertEqual([], self.urls())
        self.assertFalse(self.marker.exists())

    def test_a_windows_made_manifest_with_crlf_line_ends_is_read(self):
        # pack.ps1 writes SHA256SUMS with the platform newline, which is CRLF when the release is built on Windows.
        self.publish(newline="\r\n")
        result = self.run_script()
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertTrue(self.marker.exists())

    def test_checksum_mismatch_installs_nothing(self):
        self.publish(sums_hash="0" * 64)
        result = self.run_script()
        self.assertNotEqual(0, result.returncode)
        self.assertIn("Checksum mismatch", result.stderr)
        self.assertFalse(self.marker.exists())

    def test_release_without_a_checksum_for_the_archive_installs_nothing(self):
        self.publish(with_sums=False)
        (self.release / "SHA256SUMS").write_text(f"{'a' * 64}  Infinite-Loop.apk\n", encoding="utf-8")
        result = self.run_script()
        self.assertNotEqual(0, result.returncode)
        self.assertIn("no checksum", result.stderr)
        self.assertFalse(self.marker.exists())

    def test_incomplete_archive_installs_nothing(self):
        self.publish(files=("server-arm64.tar.gz",))
        result = self.run_script()
        self.assertNotEqual(0, result.returncode)
        self.assertIn("incomplete", result.stderr)
        self.assertFalse(self.marker.exists())

    def publish_split(self, runtime_id="a" * 64, lock="lock-1", runtime_hash=None, termux=True):
        """The release as pack.ps1 writes it: the full zip is not what this script installs from when the split files are listed."""
        self.publish()
        record = self.root.joinpath("seen-runtime").as_posix()
        with zipfile.ZipFile(self.release / SERVER_ARCHIVE, "w") as bundle:
            bundle.writestr("setup.sh", f'#!/usr/bin/env bash\nprintf "%s\\n" "$*" > "{self.marker.as_posix()}"\n'
                            f'dir=$(cd "$(dirname "$0")" && pwd)\n'
                            f'{{ cat "$dir/runtime/requirements.lock"; ls "$dir/runtime/debs" "$dir/runtime/wheels"; '
                            f'ls "$dir/runtime/termux" 2>/dev/null | sed "s/^/termux-/"; }} > "{record}"\n')
            bundle.writestr("server-arm64.tar.gz", "archive")
            bundle.writestr("runtime/modctl.py", "# modctl")
        with zipfile.ZipFile(self.release / RUNTIME_ARCHIVE, "w") as bundle:
            bundle.writestr("runtime/debs/Packages", "packages")
            bundle.writestr("runtime/wheels/one.whl", "wheel")
            bundle.writestr("runtime/requirements.lock", lock + "\n")
            if termux:
                bundle.writestr("runtime/termux/Packages", "termux packages")
                bundle.writestr("runtime/termux/rootfs/ubuntu-24.04.oci.tar.gz", "image")
        (self.release / RUNTIME_ID).write_text(runtime_id + "\n", encoding="utf-8")
        rows = [f"{'f' * 64}  Infinite-Loop.apk"]
        for name in (ARCHIVE, SERVER_ARCHIVE, RUNTIME_ARCHIVE, RUNTIME_ID):
            digest = hashlib.sha256((self.release / name).read_bytes()).hexdigest()
            rows.append(f"{(runtime_hash or digest) if name == RUNTIME_ARCHIVE else digest}  {name}")
        (self.release / "SHA256SUMS").write_bytes(("\r\n".join(rows) + "\r\n").encode("utf-8"))

    def test_split_release_keeps_the_runtime_and_downloads_it_only_when_its_id_changes(self):
        base = f"https://github.com/{REPO}/releases/download/{TAG}"
        self.publish_split()
        result = self.run_script()
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(sorted([f"{base}/SHA256SUMS", f"{base}/{RUNTIME_ID}", f"{base}/{SERVER_ARCHIVE}", f"{base}/{RUNTIME_ARCHIVE}"]), sorted(self.urls()))
        self.assertEqual("lock-1", (self.root / "seen-runtime").read_text(encoding="utf-8").splitlines()[0])
        self.assertTrue((self.home / ".cache/infinite-loop-runtime-cache/complete").exists())
        # Same runtime id: only the server half is downloaded, and setup.sh still finds the runtime next to it.
        (self.root / "curl.log").unlink()
        (self.root / "seen-runtime").unlink()
        self.marker.unlink()
        result = self.run_script()
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(sorted([f"{base}/SHA256SUMS", f"{base}/{RUNTIME_ID}", f"{base}/{SERVER_ARCHIVE}"]), sorted(self.urls()))
        seen = (self.root / "seen-runtime").read_text(encoding="utf-8").split()
        self.assertEqual("lock-1", seen[0])
        self.assertIn("Packages", seen)
        self.assertIn("one.whl", seen)
        # The Termux packages and the Ubuntu image come from the kept runtime as well.
        self.assertIn("termux-Packages", seen)
        self.assertIn("termux-rootfs", seen)
        self.assertTrue(self.marker.exists())
        self.assertEqual([], list((self.home / ".cache").glob("infinite-loop-update.*")))
        # A new runtime id replaces the kept runtime.
        (self.root / "curl.log").unlink()
        self.publish_split(runtime_id="b" * 64, lock="lock-2")
        result = self.run_script()
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(sorted([f"{base}/SHA256SUMS", f"{base}/{RUNTIME_ID}", f"{base}/{SERVER_ARCHIVE}", f"{base}/{RUNTIME_ARCHIVE}"]), sorted(self.urls()))
        self.assertEqual("lock-2", (self.root / "seen-runtime").read_text(encoding="utf-8").splitlines()[0])
        self.assertEqual("b" * 64, (self.home / ".cache/infinite-loop-runtime-cache/id").read_text(encoding="utf-8").strip())

    def test_a_kept_runtime_without_the_termux_bundle_is_downloaded_once_more(self):
        base = f"https://github.com/{REPO}/releases/download/{TAG}"
        self.publish_split()
        self.assertEqual(0, self.run_script().returncode)
        # A cache kept before the Termux packages were: neither the packages nor the marker that the runtime had none.
        kept = self.home / ".cache/infinite-loop-runtime-cache"
        shutil.rmtree(kept / "runtime/termux")
        (self.root / "curl.log").unlink()
        result = self.run_script()
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn(f"{base}/{RUNTIME_ARCHIVE}", self.urls())
        self.assertIn("termux-Packages", (self.root / "seen-runtime").read_text(encoding="utf-8").split())
        self.assertTrue((kept / "runtime/termux/Packages").exists())

    def test_a_runtime_without_termux_packages_is_still_reused(self):
        base = f"https://github.com/{REPO}/releases/download/{TAG}"
        self.publish_split(termux=False)
        self.assertEqual(0, self.run_script().returncode)
        self.assertTrue((self.home / ".cache/infinite-loop-runtime-cache/no-termux").exists())
        (self.root / "curl.log").unlink()
        result = self.run_script()
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertNotIn(f"{base}/{RUNTIME_ARCHIVE}", self.urls())

    def pack_server(self, commit, notice=b"notice", code=b"code"):
        """A server build packed as server_parts.py packs it: the archive, its parts and their list, all in the release."""
        source = self.root / f"src-{commit}"
        shutil.rmtree(source, ignore_errors=True)
        (source / "Configs/Notices/7.0.0").mkdir(parents=True)
        (source / "table").mkdir()
        (source / "Configs/Notices/7.0.0/GameNotice.json").write_bytes(notice)
        (source / "table/a.tsv").write_bytes(b"table")
        (source / "AscNet.dll").write_bytes(code)
        (source / "server-revision").write_text(commit + "\n", encoding="utf-8")
        archive = self.release / f"server-{commit}.tar.gz"
        manifest = self.release / f"server-{commit}.parts"
        subprocess.run([sys.executable, "-I", str(PARTS_SCRIPT), "pack", str(source), str(archive),
                        "--parts-dir", str(self.release), "--manifest", str(manifest)], check=True, capture_output=True)
        names = [line.split()[2] for line in manifest.read_text(encoding="utf-8").splitlines()]
        return archive, hashlib.sha256(archive.read_bytes()).hexdigest(), names

    def pack_notice_server(self, commit, code=b"code", dedupe=True, seven=b"[49]"):
        """A server build whose 4.9.0 and 7.0.0 notice sets are identical (unless seven differs), packed by server_parts.py
        as builds before notice aliases did (dedupe=False: both folders) or as it does now."""
        source = self.root / f"src-{commit}"
        shutil.rmtree(source, ignore_errors=True)
        for version, notice in (("4.9.0", b"[49]"), ("7.0.0", seven)):
            (source / "Configs/Notices" / version / "client/notice/pic").mkdir(parents=True)
            (source / "Configs/Notices" / version / "GameNotice.json").write_bytes(notice)
            (source / "Configs/Notices" / version / "client/notice/pic/a.png").write_bytes(b"\x89PNG" + bytes(range(256)) * 64)
        (source / "table").mkdir()
        (source / "table/a.tsv").write_bytes(b"table")
        (source / "AscNet.dll").write_bytes(code)
        (source / "server-revision").write_text(commit + "\n", encoding="utf-8")
        spec = importlib.util.spec_from_file_location("server_parts_for_tests", PARTS_SCRIPT)
        packer = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(packer)
        archive = self.release / f"server-{commit}.tar.gz"
        listed = packer.pack(source, archive, self.release, self.release / f"server-{commit}.parts", dedupe_notices=dedupe)
        return archive, hashlib.sha256(archive.read_bytes()).hexdigest(), [name for _, _, name in listed]

    def test_an_update_from_both_notice_copies_downloads_no_notices_again(self):
        captured = self.root / "installed.tar.gz"
        self.publish(setup_extra=f'cp -- "$2" "{captured.as_posix()}"\n')
        first = "a" * 40
        _, digest, old = self.pack_notice_server(first, dedupe=False)
        self.assertEqual(4, len(old))
        self.assertEqual(0, self.run_script(rolling_args=(first, digest)).returncode)
        kept = self.home / ".cache/infinite-loop-server-parts"
        self.assertEqual(sorted(old), sorted(path.name for path in kept.iterdir()))
        # The first build that stores 7.0.0 as an alias of 4.9.0: the phone has the 4.9.0 and table parts already.
        (self.root / "curl.log").unlink()
        second = "b" * 40
        archive, digest, new = self.pack_notice_server(second, code=b"code 2")
        self.assertEqual([old[0], old[2]], new[:2])
        result = self.run_script(rolling_args=(second, digest))
        self.assertEqual(0, result.returncode, result.stderr)
        paths = [url.rsplit("/", 1)[-1] for url in self.urls()]
        self.assertEqual([new[2]], [name for name in paths if name.startswith("server-part-")])
        self.assertNotIn(archive.name, paths)
        self.assertEqual(archive.read_bytes(), captured.read_bytes())
        # The 7.0.0 part is no longer kept once the new archive is made.
        self.assertEqual(sorted(new), sorted(path.name for path in kept.iterdir()))
        with tarfile.open(captured) as installed:
            names = installed.getnames()
        self.assertIn("./Configs/Notices/aliases.json", names)
        self.assertFalse(any(name.startswith("./Configs/Notices/7.0.0") for name in names))

    def test_a_failed_install_keeps_the_parts_and_the_retry_downloads_nothing(self):
        captured = self.root / "installed.tar.gz"
        failing = self.root / "fail-install"
        self.publish(setup_extra=f'[[ ! -e "{failing.as_posix()}" ]] || exit 7\ncp -- "$2" "{captured.as_posix()}"\n')
        first = "c" * 40
        old_archive, digest, _ = self.pack_notice_server(first, dedupe=False)
        self.assertEqual(0, self.run_script(rolling_args=(first, digest)).returncode)
        second = "d" * 40
        archive, digest, new = self.pack_notice_server(second, code=b"code 2")
        failing.touch()
        self.assertEqual(7, self.run_script(rolling_args=(second, digest)).returncode)
        # setup.sh installs nothing then: the running release (with both copies) stays as it was.
        self.assertEqual(old_archive.read_bytes(), captured.read_bytes())
        failing.unlink()
        (self.root / "curl.log").unlink()
        result = self.run_script(rolling_args=(second, digest))
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual([], [url for url in self.urls() if "server-part-" in url or url.endswith(archive.name)])
        self.assertEqual(archive.read_bytes(), captured.read_bytes())

    def test_notice_sets_that_differ_again_download_only_the_new_set(self):
        captured = self.root / "installed.tar.gz"
        self.publish(setup_extra=f'cp -- "$2" "{captured.as_posix()}"\n')
        first = "e" * 40
        _, digest, aliased = self.pack_notice_server(first)
        self.assertEqual(3, len(aliased))
        self.assertEqual(0, self.run_script(rolling_args=(first, digest)).returncode)
        (self.root / "curl.log").unlink()
        second = "f" * 40
        archive, digest, both = self.pack_notice_server(second, code=b"code 2", seven=b"[70]")
        self.assertEqual(4, len(both))
        self.assertEqual(aliased[:1], both[:1])
        result = self.run_script(rolling_args=(second, digest))
        self.assertEqual(0, result.returncode, result.stderr)
        paths = [url.rsplit("/", 1)[-1] for url in self.urls()]
        self.assertEqual(sorted([both[1], both[3]]), sorted(name for name in paths if name.startswith("server-part-")))
        self.assertEqual(archive.read_bytes(), captured.read_bytes())
        with tarfile.open(captured) as installed:
            self.assertEqual(b"[70]", installed.extractfile("./Configs/Notices/7.0.0/GameNotice.json").read())
            self.assertNotIn("./Configs/Notices/aliases.json", installed.getnames())

    def test_rolling_server_downloads_only_the_parts_it_does_not_have(self):
        captured = self.root / "installed.tar.gz"
        self.publish(setup_extra=f'cp -- "$2" "{captured.as_posix()}"\n')
        first = "1" * 40
        archive, digest, names = self.pack_server(first)
        self.assertEqual(3, len(names))
        result = self.run_script(rolling_args=(first, digest))
        self.assertEqual(0, result.returncode, result.stderr)
        paths = [url.rsplit("/", 1)[-1] for url in self.urls()]
        self.assertNotIn(archive.name, paths)
        self.assertEqual(sorted(names), sorted(name for name in paths if name.startswith("server-part-")))
        self.assertEqual(archive.read_bytes(), captured.read_bytes())
        self.assertEqual(sorted(names), sorted(path.name for path in (self.home / ".cache/infinite-loop-server-parts").iterdir()))
        # The next build changed only the server code: only that part is downloaded.
        (self.root / "curl.log").unlink()
        second = "2" * 40
        archive, digest, new_names = self.pack_server(second, code=b"code 2")
        self.assertEqual(names[:2], new_names[:2])
        result = self.run_script(rolling_args=(second, digest))
        self.assertEqual(0, result.returncode, result.stderr)
        paths = [url.rsplit("/", 1)[-1] for url in self.urls()]
        self.assertEqual([new_names[2]], [name for name in paths if name.startswith("server-part-")])
        self.assertNotIn(archive.name, paths)
        self.assertEqual(archive.read_bytes(), captured.read_bytes())
        self.assertEqual(sorted(new_names), sorted(path.name for path in (self.home / ".cache/infinite-loop-server-parts").iterdir()))

    def test_damaged_kept_parts_fall_back_to_the_whole_archive(self):
        captured = self.root / "installed.tar.gz"
        self.publish(setup_extra=f'cp -- "$2" "{captured.as_posix()}"\n')
        first = "3" * 40
        _, digest, names = self.pack_server(first)
        self.assertEqual(0, self.run_script(rolling_args=(first, digest)).returncode)
        kept = self.home / ".cache/infinite-loop-server-parts" / names[0]
        kept.write_bytes(b"x" * kept.stat().st_size)
        (self.root / "curl.log").unlink()
        second = "4" * 40
        archive, digest, _ = self.pack_server(second, code=b"code 4")
        result = self.run_script(rolling_args=(second, digest))
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn(archive.name, [url.rsplit("/", 1)[-1] for url in self.urls()])
        self.assertEqual(archive.read_bytes(), captured.read_bytes())
        self.assertFalse((self.home / ".cache/infinite-loop-server-parts").exists())

    def test_a_missing_part_falls_back_to_the_whole_archive(self):
        captured = self.root / "installed.tar.gz"
        self.publish(setup_extra=f'cp -- "$2" "{captured.as_posix()}"\n')
        commit = "5" * 40
        archive, digest, names = self.pack_server(commit)
        (self.release / names[1]).unlink()
        result = self.run_script(rolling_args=(commit, digest))
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(archive.read_bytes(), captured.read_bytes())

    def test_parts_that_do_not_add_up_install_nothing_wrong(self):
        self.publish()
        commit = "6" * 40
        _, digest, names = self.pack_server(commit)
        (self.release / names[2]).write_bytes(b"tampered")
        (self.release / f"server-{commit}.tar.gz").write_bytes(b"tampered too")
        result = self.run_script(rolling_args=(commit, digest))
        self.assertNotEqual(0, result.returncode)
        self.assertIn("Checksum mismatch", result.stderr)
        self.assertFalse(self.marker.exists())

    def test_release_with_parts_installs_from_the_setup_files_and_the_parts(self):
        captured = self.root / "installed.tar.gz"
        self.publish_split()
        with zipfile.ZipFile(self.release / SETUP_ARCHIVE, "w") as bundle:
            bundle.writestr("setup.sh", f'#!/usr/bin/env bash\nprintf "%s\\n" "$*" > "{self.marker.as_posix()}"\n'
                            f'cp -- "$2" "{captured.as_posix()}"\n')
        archive, _, names = self.pack_server("7" * 40)
        (self.release / f"server-{'7' * 40}.parts").rename(self.release / "Infinite-Loop-Server.parts")
        with (self.release / "SHA256SUMS").open("a", encoding="utf-8") as sums:
            for name, path in ((SETUP_ARCHIVE, self.release / SETUP_ARCHIVE), ("server-arm64.tar.gz", archive),
                               ("Infinite-Loop-Server.parts", self.release / "Infinite-Loop-Server.parts")):
                sums.write(f"{hashlib.sha256(path.read_bytes()).hexdigest()}  {name}\n")
        result = self.run_script()
        self.assertEqual(0, result.returncode, result.stderr)
        paths = [url.rsplit("/", 1)[-1] for url in self.urls()]
        self.assertNotIn(SERVER_ARCHIVE, paths)
        self.assertIn(SETUP_ARCHIVE, paths)
        self.assertEqual(sorted(names), sorted(name for name in paths if name.startswith("server-part-")))
        self.assertEqual(archive.read_bytes(), captured.read_bytes())

    def test_server_and_runtime_archives_download_side_by_side(self):
        self.publish_split()
        started = self.root / "started"
        started.mkdir()
        result = self.run_script(FAKE_STARTED=str(started), FAKE_REQUIRE_STARTED=RUNTIME_ARCHIVE)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertTrue(self.marker.exists())
        self.assertTrue((self.home / ".cache/infinite-loop-runtime-cache/complete").exists())

    def test_rolling_server_downloads_beside_the_base_archive(self):
        self.publish_split()
        commit = "f" * 40
        _, digest = self.publish_rolling(commit)
        started = self.root / "started"
        started.mkdir()
        result = self.run_script(rolling_args=(commit, digest), FAKE_STARTED=str(started), FAKE_REQUIRE_STARTED=f"server-{commit}.tar.gz")
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertTrue(self.marker.exists())

    def test_a_failed_download_installs_nothing_and_leaves_no_work(self):
        self.publish_split()
        (self.release / RUNTIME_ARCHIVE).unlink()
        result = self.run_script()
        self.assertNotEqual(0, result.returncode)
        self.assertFalse(self.marker.exists())
        self.assertFalse((self.home / ".cache/infinite-loop-runtime-cache").exists())
        self.assertEqual([], list((self.home / ".cache").glob("infinite-loop-update.*")))

    def test_a_download_cut_off_continues_on_the_next_try(self):
        # A slow or broken connection ends the update part-way (each file has 15 minutes): the next try goes on from the
        # bytes it has, and a file that did arrive whole is not downloaded again.
        base = f"https://github.com/{REPO}/releases/download/{TAG}"
        self.publish_split()
        size = (self.release / RUNTIME_ARCHIVE).stat().st_size
        cut = size // 2
        result = self.run_script(FAKE_CUT=RUNTIME_ARCHIVE, FAKE_CUT_BYTES=str(cut), FAKE_CUT_DONE=str(self.root / "cut"))
        self.assertNotEqual(0, result.returncode)
        self.assertIn(f"Download failed: {RUNTIME_ARCHIVE}", result.stderr)
        self.assertFalse(self.marker.exists())
        (self.root / "curl.log").unlink()
        result = self.run_script()
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertTrue(self.marker.exists())
        self.assertEqual(f"{RUNTIME_ARCHIVE} {cut}\n", (self.root / "curl.log.resumed").read_text(encoding="utf-8"))
        self.assertNotIn(f"{base}/{SERVER_ARCHIVE}", self.urls())
        self.assertEqual("lock-1", (self.root / "seen-runtime").read_text(encoding="utf-8").splitlines()[0])
        # Nothing of the finished update stays behind.
        self.assertEqual([], list((self.home / ".cache").glob("infinite-loop-downloads*")))

    def test_a_kept_download_starts_over_where_ranges_are_refused(self):
        # A proxy on the way may not serve the rest of a file: the bytes kept must not stop every later try.
        self.publish_split()
        size = (self.release / RUNTIME_ARCHIVE).stat().st_size
        self.assertNotEqual(0, self.run_script(FAKE_CUT=RUNTIME_ARCHIVE, FAKE_CUT_BYTES=str(size // 2),
                                               FAKE_CUT_DONE=str(self.root / "cut")).returncode)
        result = self.run_script(FAKE_NO_RANGES="1")
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertTrue(self.marker.exists())
        self.assertEqual("lock-1", (self.root / "seen-runtime").read_text(encoding="utf-8").splitlines()[0])

    def test_a_whole_download_that_fails_its_checksum_is_downloaded_from_the_start_next_time(self):
        self.publish_split()
        good = (self.release / RUNTIME_ARCHIVE).read_bytes()
        (self.release / RUNTIME_ARCHIVE).write_bytes(bytes(len(good)))
        result = self.run_script()
        self.assertNotEqual(0, result.returncode)
        self.assertIn("Checksum mismatch", result.stderr)
        (self.release / RUNTIME_ARCHIVE).write_bytes(good)
        result = self.run_script()
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertFalse((self.root / "curl.log.resumed").exists())
        self.assertTrue(self.marker.exists())

    def test_a_kept_partial_download_of_another_file_is_not_used(self):
        self.publish_split()
        size = (self.release / RUNTIME_ARCHIVE).stat().st_size
        self.assertNotEqual(0, self.run_script(FAKE_CUT=RUNTIME_ARCHIVE, FAKE_CUT_BYTES=str(size // 2),
                                               FAKE_CUT_DONE=str(self.root / "cut")).returncode)
        # The release is published again with another runtime: the bytes kept belong to a file it no longer has.
        self.publish_split(runtime_id="b" * 64, lock="lock-2")
        result = self.run_script()
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertFalse((self.root / "curl.log.resumed").exists())
        self.assertEqual("lock-2", (self.root / "seen-runtime").read_text(encoding="utf-8").splitlines()[0])
        self.assertEqual([], list((self.home / ".cache").glob("infinite-loop-downloads*")))

    def test_a_failed_download_stops_the_downloads_still_running(self):
        # The server archive is missing while the runtime archive is still coming in: the update stops, and the runtime
        # download must stop with it rather than go on for up to 15 minutes, using data and space for nothing.
        self.publish_split()
        (self.release / SERVER_ARCHIVE).unlink()
        hung = self.root / "hung-download"
        with self.start_script(FAKE_HANG=RUNTIME_ARCHIVE, FAKE_HANG_PID=str(hung)) as process:
            try:
                # Not communicate(): a download left running keeps the output open, as it does Termux's.
                process.wait(timeout=30)
                self.assertTrue(hung.exists())
                pid = int(hung.read_text(encoding="utf-8"))
                deadline = time.monotonic() + 5
                while Path(f"/proc/{pid}").exists() and time.monotonic() < deadline:
                    time.sleep(.05)
                alive = Path(f"/proc/{pid}").exists()
            finally:
                if hung.exists():
                    try:
                        os.kill(int(hung.read_text(encoding="utf-8")), 9)
                    except (OSError, ValueError):
                        pass
                if process.poll() is None:
                    process.kill()
            _, stderr = process.communicate(timeout=10)
        self.assertFalse(alive, "the runtime download outlived the update")
        self.assertNotEqual(0, process.returncode)
        self.assertIn(f"Download failed: {SERVER_ARCHIVE}", stderr)
        self.assertFalse(self.marker.exists())

    def test_parallel_runtime_digest_matches_the_file_by_file_digest(self):
        script = SCRIPT.read_text(encoding="utf-8")
        start = script.index("runtime_digest() {")
        function = script[start:script.index("\n}\n", start) + 3]
        tree = self.root / "tree"
        for index in range(40):
            path = tree / ("debs" if index % 2 else "wheels") / f"part-{index:02d}.bin"
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(os.urandom(1024 * (index + 1)))
        (tree / "requirements.lock").write_text("lock", encoding="utf-8")
        digest = hashlib.sha256()
        for current, dirs, files in os.walk(tree):
            dirs.sort()
            files.sort()
            for name in files:
                path = Path(current) / name
                relative = path.relative_to(tree).as_posix().encode("utf-8")
                digest.update(len(relative).to_bytes(8, "big"))
                digest.update(relative)
                digest.update(hashlib.sha256(path.read_bytes()).digest())
        result = subprocess.run([os.environ.get("BASH_FOR_TESTS", "bash"), "-c", function + '\nruntime_digest "$1"', "digest", tree.as_posix()],
                                capture_output=True, text=True, check=True)
        self.assertEqual(digest.hexdigest(), result.stdout.strip())
        (tree / "debs/link").symlink_to(tree / "requirements.lock")
        self.assertNotEqual(0, subprocess.run([os.environ.get("BASH_FOR_TESTS", "bash"), "-c", function + '\nruntime_digest "$1"', "digest", tree.as_posix()],
                                              capture_output=True, text=True).returncode)

    def test_split_release_with_a_bad_runtime_checksum_installs_nothing_and_keeps_no_runtime(self):
        self.publish_split(runtime_hash="0" * 64)
        result = self.run_script()
        self.assertNotEqual(0, result.returncode)
        self.assertIn("Checksum mismatch", result.stderr)
        self.assertFalse(self.marker.exists())
        self.assertFalse((self.home / ".cache/infinite-loop-runtime-cache").exists())

    def test_damaged_runtime_cache_is_downloaded_again(self):
        base = f"https://github.com/{REPO}/releases/download/{TAG}"
        for damage in ("missing", "modified", "extra"):
            with self.subTest(damage=damage):
                self.publish_split()
                result = self.run_script()
                self.assertEqual(0, result.returncode, result.stderr)
                cache = self.home / ".cache/infinite-loop-runtime-cache/runtime"
                wheel = cache / "wheels/one.whl"
                if damage == "missing":
                    wheel.unlink()
                elif damage == "modified":
                    wheel.write_text("damaged", encoding="utf-8")
                else:
                    (cache / "debs/extra.deb").write_text("extra", encoding="utf-8")
                (self.root / "curl.log").unlink()
                result = self.run_script()
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertIn(f"{base}/{RUNTIME_ARCHIVE}", self.urls())
                self.assertEqual("wheel", (cache / "wheels/one.whl").read_text(encoding="utf-8"))
                self.assertFalse((cache / "debs/extra.deb").exists())

    def test_split_release_with_an_invalid_runtime_id_installs_nothing(self):
        self.publish_split(runtime_id="not-an-id")
        result = self.run_script()
        self.assertNotEqual(0, result.returncode)
        self.assertIn("runtime id is invalid", result.stderr)
        self.assertFalse(self.marker.exists())

    def stub_apt(self, body):
        apt = self.bin / "apt-get"
        apt.write_text("#!/usr/bin/env bash"+"\n"+ body, encoding="utf-8")
        apt.chmod(apt.stat().st_mode | stat.S_IEXEC)

    def test_a_broken_curl_is_repaired_with_apt_before_downloading(self):
        self.publish()
        log, repaired = self.root / "apt.log", self.root / "repaired"
        self.stub_apt('echo "$*" >> ' + f"'{log}'" + "\n" + f"touch '{repaired}'" + "\n")
        result = self.run_script(FAKE_CURL_BROKEN="1")
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn("full-upgrade", (self.root / "apt.log").read_text(encoding="utf-8"))
        self.assertTrue(self.marker.exists())

    def test_a_curl_that_stays_broken_says_what_to_run(self):
        self.publish()
        self.stub_apt("exit 0"+"\n")
        result = self.run_script(FAKE_CURL_BROKEN="1")
        self.assertNotEqual(0, result.returncode)
        self.assertIn("apt full-upgrade", result.stderr)
        self.assertEqual([], self.urls())

    def test_missing_release_fails(self):
        result = self.run_script()
        self.assertNotEqual(0, result.returncode)
        self.assertFalse(self.marker.exists())

    def test_bad_arguments_are_rejected_before_any_download(self):
        self.publish()
        for repo, tag in (
            ("../x", TAG), ("owner", TAG), ("owner/repo extra", TAG), ("owner/..", TAG), ("owner/repo;rm -rf ~", TAG),
            (REPO, "4.9.1"), (REPO, "android-v"), (REPO, "android-v0.3.0/../../x"), (REPO, "android-v0.3.0;id"), ("", ""),
        ):
            with self.subTest(repo=repo, tag=tag):
                result = self.run_script(repo, tag)
                self.assertNotEqual(0, result.returncode)
                self.assertEqual([], self.urls())
                self.assertFalse(self.marker.exists())


if __name__ == "__main__":
    unittest.main()
