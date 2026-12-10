import hashlib
import io
import tarfile
import os
import shutil
import stat
import subprocess
import tempfile
import time
import unittest
import zipfile
from pathlib import Path


SCRIPT = Path(__file__).parents[1] / "launcher/app/src/main/assets/update-runtime.sh"
REPO = "owner/repo"
TAG = "android-v0.3.0"
ARCHIVE = "Infinite-Loop-Android.zip"
SERVER_ARCHIVE = "Infinite-Loop-Server.zip"
RUNTIME_ARCHIVE = "Infinite-Loop-Runtime.zip"
RUNTIME_ID = "Infinite-Loop-Runtime.id"

# A stand-in curl: serves files from $FAKE_RELEASE by the URL's last segment and logs every URL it is asked for.
FAKE_CURL = """#!/usr/bin/env bash
out=
url=
head=0
while [[ $# -gt 0 ]]; do
    case $1 in
        --version) [[ -z ${FAKE_CURL_BROKEN:-} || -f $FAKE_REPAIRED ]] && exit 0; echo 'CANNOT LINK EXECUTABLE "curl"' >&2; exit 127 ;;
        -o) out=$2; shift 2 ;;
        -fsSLI) head=1; shift ;;
        -C) shift 2 ;;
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
[[ -f $src ]] || exit 22
if [[ -n ${FAKE_DOWNLOAD_MARKER:-} && $url == */Infinite-Loop-Android.zip ]]; then
    : > "$FAKE_DOWNLOAD_MARKER"
    while [[ ! -e $FAKE_DOWNLOAD_CONTINUE ]]; do sleep .05; done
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
        self.assertEqual([f"{base}/SHA256SUMS", f"{base}/{ARCHIVE}"], self.urls())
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
        phase, seconds, code = status.read_text(encoding="utf-8").split()
        self.assertEqual("finished", phase)
        self.assertGreater(int(seconds), 0)
        self.assertEqual(result.returncode, int(code))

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
        phase, _, status = (self.home / ".cache/infinite-loop-updates" / operation).read_text(encoding="utf-8").split()
        self.assertEqual(("finished", str(result.returncode)), (phase, status))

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
                self.assertEqual(2, len(self.urls()))
                release.touch()
                for process in (first, second):
                    _, error = process.communicate(timeout=10)
                    self.assertEqual(0, process.returncode, error)
                self.assertEqual(2, len(self.urls()))
                self.assertEqual("0", journal.read_text(encoding="utf-8").split()[-1])
            finally:
                release.touch(exist_ok=True)
                for process in (first, second):
                    if process is not None:
                        if process.poll() is None:
                            process.kill()
                        process.communicate(timeout=10)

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

    def publish_split(self, runtime_id="a" * 64, lock="lock-1", runtime_hash=None):
        """The release as pack.ps1 writes it: the full zip is not what this script installs from when the split files are listed."""
        self.publish()
        record = self.root.joinpath("seen-runtime").as_posix()
        with zipfile.ZipFile(self.release / SERVER_ARCHIVE, "w") as bundle:
            bundle.writestr("setup.sh", f'#!/usr/bin/env bash\nprintf "%s\\n" "$*" > "{self.marker.as_posix()}"\n'
                            f'dir=$(cd "$(dirname "$0")" && pwd)\n'
                            f'{{ cat "$dir/runtime/requirements.lock"; ls "$dir/runtime/debs" "$dir/runtime/wheels"; }} > "{record}"\n')
            bundle.writestr("server-arm64.tar.gz", "archive")
            bundle.writestr("runtime/modctl.py", "# modctl")
        with zipfile.ZipFile(self.release / RUNTIME_ARCHIVE, "w") as bundle:
            bundle.writestr("runtime/debs/Packages", "packages")
            bundle.writestr("runtime/wheels/one.whl", "wheel")
            bundle.writestr("runtime/requirements.lock", lock + "\n")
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
        self.assertEqual([f"{base}/SHA256SUMS", f"{base}/{RUNTIME_ID}", f"{base}/{SERVER_ARCHIVE}", f"{base}/{RUNTIME_ARCHIVE}"], self.urls())
        self.assertEqual("lock-1", (self.root / "seen-runtime").read_text(encoding="utf-8").splitlines()[0])
        self.assertTrue((self.home / ".cache/infinite-loop-runtime-cache/complete").exists())
        # Same runtime id: only the server half is downloaded, and setup.sh still finds the runtime next to it.
        (self.root / "curl.log").unlink()
        (self.root / "seen-runtime").unlink()
        self.marker.unlink()
        result = self.run_script()
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual([f"{base}/SHA256SUMS", f"{base}/{RUNTIME_ID}", f"{base}/{SERVER_ARCHIVE}"], self.urls())
        seen = (self.root / "seen-runtime").read_text(encoding="utf-8").split()
        self.assertEqual("lock-1", seen[0])
        self.assertIn("Packages", seen)
        self.assertIn("one.whl", seen)
        self.assertTrue(self.marker.exists())
        self.assertEqual([], list((self.home / ".cache").glob("infinite-loop-update.*")))
        # A new runtime id replaces the kept runtime.
        (self.root / "curl.log").unlink()
        self.publish_split(runtime_id="b" * 64, lock="lock-2")
        result = self.run_script()
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual([f"{base}/SHA256SUMS", f"{base}/{RUNTIME_ID}", f"{base}/{SERVER_ARCHIVE}", f"{base}/{RUNTIME_ARCHIVE}"], self.urls())
        self.assertEqual("lock-2", (self.root / "seen-runtime").read_text(encoding="utf-8").splitlines()[0])
        self.assertEqual("b" * 64, (self.home / ".cache/infinite-loop-runtime-cache/id").read_text(encoding="utf-8").strip())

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
