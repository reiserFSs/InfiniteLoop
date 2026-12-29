import contextlib
import hashlib
import io
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import unittest
import time
from pathlib import Path
from unittest.mock import Mock, patch

sys.path.insert(0, str(Path(__file__).parents[1] / "runtime"))

import modctl
from modctl import (
    RishClient,
    ShizukuUnavailable,
    bundle_target,
    install_bundle_script,
    install_script,
    logcat_script,
    prune_captures,
    redact_client_log,
    probe_script,
    remove_bundle_script,
    remove_script,
    detected_bundle,
    detector_script,
    stage_bundle_script,
    stop_package_script,
    target_root,
)


@contextlib.contextmanager
def stamped(root: Path, bundle: str, index: bytes = b"index v1"):
    """A game folder whose index matches the staged original's stamp, as after a successful stage."""
    (root / "index").write_bytes(index)
    source = root / "source"
    source.mkdir(exist_ok=True)
    (source / f"{bundle}.index-sha1").write_text(hashlib.sha1(index).hexdigest() + "\n")
    with patch.object(modctl, "SOURCE_STAGING", str(source)):
        yield source


class ModControlTests(unittest.TestCase):
    def test_mod_list_names_every_choosable_mod_once(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            bundled, own = root / "bundled", root / "own"

            def mod(base, name, metadata):
                (base / name).mkdir(parents=True)
                (base / name / "mod.json").write_text(metadata if isinstance(metadata, str) else json.dumps(metadata), encoding="utf-8")

            mod(bundled, "core", {"name": "Core", "core": True})
            mod(bundled, "gm-menu", {"name": "GM Menu", "description": "The game's own GM menu."})
            mod(own, "gm-menu", {"name": "Player copy"})
            mod(own, "my-mod", {"name": "My\tMOD\n", "description": "Line one\nline two"})
            mod(own, "_disabled", {"name": "Hidden"})
            mod(own, "bad name", {"name": "Bad"})
            mod(own, "broken", "{not json")
            (own / "no-metadata").mkdir()
            listing = modctl.mod_list(bundled, own).splitlines()
            self.assertEqual("cradle-mod-list 1", listing[0])
            self.assertEqual([
                "mod\tgm-menu\tbundled\tGM Menu\tThe game's own GM menu.",
                "mod\tmy-mod\town\tMy MOD\tLine one line two",
                "skip\tbad name\tname",
                "skip\tbroken\tmod.json",
            ], [line for line in listing[1:] if not line.startswith("fp")])
            # Content fingerprints follow the MODs (the bundled gm-menu wins over the player's copy, as in the build).
            fingerprints = dict(line.split("\t")[-2:] for line in listing if line.startswith("fp"))
            self.assertEqual({"gm-menu", "my-mod", "fp-core"}, set(fingerprints))
            self.assertEqual(modctl.folder_fingerprint(bundled / "gm-menu"), fingerprints["gm-menu"])
            self.assertEqual(modctl.folder_fingerprint(bundled / "core"), fingerprints["fp-core"])
            # Nothing installed yet: an empty list, not a failure.
            self.assertEqual("cradle-mod-list 1\n", modctl.mod_list(None, root / "missing"))

    def test_a_mod_fingerprint_follows_every_file_it_holds(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            mod = root / "Mods/my-mod"
            (mod / "Lua").mkdir(parents=True)
            (mod / "mod.json").write_text('{"name": "Mine"}')
            (mod / "Lua/main.lua").write_text("return 1\n")
            first = modctl.folder_fingerprint(mod)
            self.assertRegex(first, r"^[0-9a-f]{24}$")
            self.assertEqual(first, modctl.folder_fingerprint(mod))
            # The same content elsewhere has the same fingerprint: nothing about where it lies or when it was written.
            shutil.copytree(mod, root / "copy")
            self.assertEqual(first, modctl.folder_fingerprint(root / "copy"))
            (mod / "Lua/main.lua").write_text("return 2\n")
            changed = modctl.folder_fingerprint(mod)
            self.assertNotEqual(first, changed)
            (mod / "Lua/extra.lua").write_text("")
            self.assertNotEqual(changed, modctl.folder_fingerprint(mod))
            (mod / "Lua/extra.lua").unlink()
            (mod / "Lua/main.lua").rename(mod / "Lua/renamed.lua")
            self.assertNotEqual(changed, modctl.folder_fingerprint(mod))

    def test_the_builder_fingerprint_covers_the_scripts_that_shape_a_build(self):
        with tempfile.TemporaryDirectory() as directory:
            builder = Path(directory)
            self.assertIsNone(modctl.builder_fingerprint(builder))
            for name in modctl.BUILDER_FILES:
                (builder / name).write_text(f"# {name}\n")
            (builder / "pgr_prerelease.py").write_text("# not part of a MOD build\n")
            first = modctl.builder_fingerprint(builder)
            self.assertRegex(first, r"^[0-9a-f]{24}$")
            (builder / "pgr_prerelease.py").write_text("# changed\n")
            self.assertEqual(first, modctl.builder_fingerprint(builder))
            (builder / "pgr_bundles.py").write_text("# changed\n")
            self.assertNotEqual(first, modctl.builder_fingerprint(builder))
            listing = modctl.mod_list(None, None, builder).splitlines()
            self.assertEqual(["cradle-mod-list 1", "fp-builder\t" + modctl.builder_fingerprint(builder)], listing)

    def test_every_layer_accepts_the_same_mod_ids(self):
        # A MOD id goes from this list through the launcher (ModCatalog), setup.sh and the builder: one pattern for all.
        android = Path(__file__).parents[1]
        java = (android / "launcher/app/src/main/java/jp/cradle/link/ModCatalog.java").read_text(encoding="utf-8")
        java_pattern = re.search(r'ID = Pattern\.compile\("([^"]+)"\)', java).group(1).replace("\\\\", "\\")
        self.assertEqual(modctl.MOD_ID.pattern, java_pattern)
        sys.path.insert(0, str(android.parent))
        from Scripts.pgr_gm_bundle import MOD_ID as builder_id
        self.assertEqual(modctl.MOD_ID.pattern, builder_id.pattern)
        setup = (android / "setup.sh").read_text(encoding="utf-8")
        self.assertIn("[[ $selected =~ ^" + modctl.MOD_ID.pattern + "(," + modctl.MOD_ID.pattern + ")*$ ]]", setup)

    def test_mod_list_runs_without_shizuku(self):
        with tempfile.TemporaryDirectory() as directory:
            result = subprocess.run([sys.executable, str(Path(modctl.__file__)), "--rish", "/nonexistent", "mod-list",
                                     "--bundled", str(Path(__file__).parents[2] / "Mods"), "--own", directory],
                                    capture_output=True, text=True, timeout=30)
            self.assertEqual(0, result.returncode, result.stderr)
            ids = [line.split("\t")[1] for line in result.stdout.splitlines() if line.startswith("mod\t")]
            self.assertEqual(["arena-forge", "ascnet-menu", "babylonia-social", "classic-lobby", "gm-menu", "hidden-coatings", "language"], ids)

    def test_rish_returns_when_descendant_keeps_output_open(self):
        with tempfile.TemporaryDirectory() as directory:
            rish = Path(directory) / "rish"
            rish.write_text('#!/bin/sh\n(sleep 8) &\nif [ "$2" = id ]; then echo "uid=2000(shell)"; else echo done; fi\n')
            rish.chmod(0o755)
            client = RishClient(str(rish))
            start = time.monotonic()
            client.connect(attempts=1)
            self.assertEqual("done", client.run("test", timeout=4))
            self.assertLess(time.monotonic() - start, 5)

    def test_rish_reassembles_marker_split_between_output_descriptors(self):
        with tempfile.TemporaryDirectory() as directory:
            rish = Path(directory) / "rish"
            rish.write_text('''#!/usr/bin/env python3
import re, sys
marker = re.search(r"__ASCNET_EXIT_[0-9a-f]+__", sys.argv[2]).group()
sys.stdout.write("result\\n" + marker[:12]); sys.stdout.flush()
sys.stderr.write(marker[12:30]); sys.stderr.flush()
sys.stdout.write(marker[30:] + ":0\\n"); sys.stdout.flush()
''')
            rish.chmod(0o755)
            self.assertEqual("result", RishClient(str(rish)).run("ignored", verify_exit=True))

    def test_rish_split_marker_keeps_real_failure(self):
        with tempfile.TemporaryDirectory() as directory:
            rish = Path(directory) / "rish"
            rish.write_text('''#!/usr/bin/env python3
import re, sys
marker = re.search(r"__ASCNET_EXIT_[0-9a-f]+__", sys.argv[2]).group()
sys.stderr.write("detector failed\\n" + marker[:15]); sys.stderr.flush()
sys.stdout.write(marker[15:] + ":7\\n"); sys.stdout.flush()
''')
            rish.chmod(0o755)
            with self.assertRaisesRegex(RuntimeError, "exit 7"):
                RishClient(str(rish)).run("ignored", verify_exit=True)

    def test_rish_timeout_preserves_partial_file_output(self):
        with tempfile.TemporaryDirectory() as directory:
            rish = Path(directory) / "rish"
            rish.write_text('#!/bin/sh\nprintf before; printf problem >&2; exec sleep 3\n')
            rish.chmod(0o755)
            with self.assertRaises(RuntimeError) as failure:
                RishClient(str(rish)).run("test", timeout=0.2)
            self.assertIn("before", str(failure.exception))
            self.assertIn("problem", str(failure.exception))

    def test_rish_timeout_stops_the_rish_client_it_started(self):
        # rish runs app_process as a child of its shell script: killing only that script left the client (and with it the
        # command Shizuku runs for it) going, so a timed-out step kept changing the game's files under the next attempt.
        with tempfile.TemporaryDirectory() as directory:
            mark = Path(directory) / "still-running"
            rish = Path(directory) / "rish"
            rish.write_text(f'#!/bin/sh\nsh -c \'sleep 1.5; touch "{mark}"\'\n')
            rish.chmod(0o755)
            with self.assertRaisesRegex(RuntimeError, "timed out"):
                RishClient(str(rish)).run("test", timeout=0.3)
            time.sleep(2.5)
            self.assertFalse(mark.exists())

    def test_classic_selection_keeps_regular_mods_available(self):
        setup = (Path(__file__).parents[1] / "setup.sh").read_text()
        apply = setup[setup.index("apply_mods() {"):setup.index("\nprune_releases() {")]
        shell = r'''
phase() { :; }
mkdir() { :; }
python3() {
    if [[ $1 == -c ]]; then command python3 "$@"; return; fi
    printf '%s\n' "$*" >> "$TRACE"
    case " $* " in
        *" discover "*) printf '%s\n' e6b53fac297abd1a.uab ;;
        *" classic-lobby "*)
            case "$CLASSIC_RESULT" in
                success) printf '%s\n' '{"available":true}' ;;
                mismatch) printf '%s\n' '{"available":false}' ;;
                failure) return 1 ;;
            esac ;;
    esac
}
proot-distro() { printf 'proot %s\n' "$*" >> "$TRACE"; }
# The build's time limit (timeout -k G N command...): timeout(1) cannot start the proot-distro function above.
timeout() { [[ $1 != -k ]] || shift 2; shift; "$@"; }
active=/test/runtime
termux_dir=/test/runtime
guest_app=/test/app
release_bind=()
system_bind=()
''' + apply + '\napply_mods "$TEST_PACKAGE" 1 1 off\n'
        jp = modctl.CLASSIC_PACKAGE
        for package, outcome, selected in (
            (jp, "success", True), (jp, "failure", False),
            (jp, "mismatch", False), ("com.kurogame.gplay.punishing.grayraven.en", "success", False),
        ):
            with self.subTest(package=package, outcome=outcome), tempfile.TemporaryDirectory() as directory:
                trace = Path(directory) / "trace"
                env = dict(os.environ, TRACE=str(trace), TEST_PACKAGE=package, CLASSIC_RESULT=outcome)
                result = subprocess.run(["bash", "-c", shell], env=env, capture_output=True, text=True)
                self.assertEqual(0, result.returncode, result.stderr)
                calls = trace.read_text()
                self.assertIn(" stage --package ", calls)
                self.assertIn(" install --package ", calls)
                self.assertIn(f"ASCNET_CLASSIC={int(selected)}", calls)
                self.assertEqual(selected, "--classic-verified" in calls)
                self.assertEqual(package == jp, " classic-lobby --package " in calls)

    def test_classic_lobby_rejects_matrix_mismatch_before_asset_access(self):
        partner = Mock()
        partner.run.return_value = "0000000000000000000000000000000000000000"
        self.assertFalse(modctl.prepare_classic_lobby(partner, modctl.CLASSIC_PACKAGE))
        self.assertEqual(1, partner.run.call_count)

    def test_classic_lobby_rechecks_matrix_after_cached_asset_verification(self):
        class Partner:
            def __init__(self):
                self.calls = 0

            def run(self, script, **kwargs):
                self.calls += 1
                return (modctl.CLASSIC_MATRIX, "ready", "changed")[self.calls - 1]

        self.assertFalse(modctl.prepare_classic_lobby(Partner(), modctl.CLASSIC_PACKAGE))

    def test_classic_lobby_rejects_other_packages_without_access(self):
        self.assertFalse(modctl.prepare_classic_lobby(None, "com.example.game"))

    def test_classic_install_rechecks_matrix_and_keeps_normal_backup(self):
        script = modctl.install_bundle_script(modctl.CLASSIC_PACKAGE, "e6b53fac297abd1a.uab", classic_verified=True)
        self.assertEqual(2, script.count(modctl.CLASSIC_MATRIX))
        self.assertIn("--prepare-backup", script)

    def test_client_audit_requires_live_shizuku_before_staging_the_detector(self):
        argv = ["modctl", "--verified", "cdn-audit", "com.herogame.gplay.punishing.grayraven.jp", "jp", "4.9.1"]
        with patch.object(sys, "argv", argv), \
                patch.object(modctl, "connected_client", side_effect=ShizukuUnavailable("unavailable")) as connect, \
                patch.object(modctl.shutil, "copyfile") as copyfile, contextlib.redirect_stdout(io.StringIO()) as output:
            self.assertEqual(1, modctl.main())
        connect.assert_called_once_with(os.path.expanduser("~/.local/share/infinite-loop/rish/rish"))
        copyfile.assert_not_called()
        self.assertIn("CRADLE_AUDIT_SHIZUKU_UNAVAILABLE", output.getvalue())

    def test_locked_commands_clear_what_a_killed_run_left_in_the_cdn_stage(self):
        # A run killed with Termux never leaves its TemporaryDirectory: a client-files download batch stayed for good.
        with tempfile.TemporaryDirectory() as temporary:
            share = Path(temporary) / "cdn-stage"
            batch = share / "jp-1829549-abc" / "batch"
            batch.mkdir(parents=True)
            (batch / "0123456789abcdef.uab").write_bytes(b"x" * 4096)
            (share / "classic-lobby-xyz").mkdir()
            (share / "stray.tmp").write_bytes(b"x")
            outside = Path(temporary) / "keep"
            outside.mkdir()
            (share / "link").symlink_to(outside)
            argv = ["modctl", "--verified", "cdn-audit", "com.herogame.gplay.punishing.grayraven.jp", "jp", "4.9.1"]
            import clientcdn
            with patch.object(sys, "argv", argv), patch.object(clientcdn, "SHARE", share), \
                    patch.object(modctl, "connected_client", side_effect=ShizukuUnavailable("unavailable")), \
                    contextlib.redirect_stdout(io.StringIO()):
                modctl.main()
            self.assertEqual([], list(share.iterdir()))
            self.assertTrue(outside.is_dir())
            # Commands that run without the MOD lock never touch it.
            (share / "live").mkdir()
            with patch.object(sys, "argv", ["modctl", "mod-list"]), patch.object(clientcdn, "SHARE", share), \
                    contextlib.redirect_stdout(io.StringIO()):
                modctl.main()
            self.assertTrue((share / "live").is_dir())

    def test_logcat_follows_the_game_process_or_filters_by_package(self):
        script = logcat_script("com.kurogame.punishing.grayraven.en")
        self.assertIn('package=com.kurogame.punishing.grayraven.en', script)
        self.assertIn('$package:WebView', script)
        self.assertIn('$package:KrIndependent', script)
        self.assertIn('--pid="$pid"', script)
        self.assertIn("Game process not found", script)
        self.assertIn('logcat -d', script)

    def test_client_logs_survive_a_stopped_process(self):
        package = "com.kurogame.punishing.grayraven.en"
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            logs = root / "files" / "PGR" / "log"
            logs.mkdir(parents=True)
            (logs / "client.log").write_text("login failure\n", encoding="utf-8")
            script = logcat_script(package).replace(
                f"/sdcard/Android/data/{package}/files", str(root / "files"))
            result = subprocess.run(["bash", "-c", "pidof() { return 1; }; " + script], capture_output=True, text=True)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertIn("login failure", result.stdout)
            self.assertIn("Game process not found", result.stderr)

    def test_client_log_rejects_an_unknown_package(self):
        with self.assertRaises(ValueError):
            logcat_script("example.invalid")

    def test_empty_logcat_does_not_report_success(self):
        script = logcat_script("com.kurogame.punishing.grayraven.en")
        functions = "pidof() { echo 42; }; logcat() { echo '--------- beginning of main'; }; "
        result = subprocess.run(["bash", "-c", functions + script], capture_output=True, text=True)
        self.assertNotEqual(0, result.returncode)
        self.assertIn("No client logs available", result.stderr)

    def test_empty_game_log_does_not_report_success(self):
        package = "com.kurogame.punishing.grayraven.en"
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary) / "files"
            logs = root / "PGR" / "log"
            logs.mkdir(parents=True)
            (logs / "empty.log").touch()
            script = logcat_script(package).replace(f"/sdcard/Android/data/{package}/files", str(root))
            result = subprocess.run(["bash", "-c", "pidof() { return 1; }; " + script], capture_output=True, text=True)
            self.assertNotEqual(0, result.returncode)
            self.assertIn("No client logs available", result.stderr)

    def test_large_client_logs_work_with_external_printf(self):
        package = "com.kurogame.punishing.grayraven.en"
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary) / "files"
            logs = root / "PGR" / "log"
            logs.mkdir(parents=True)
            (logs / "first.log").write_text("file-first\n" + "a" * 150000 + "\nfile-last\n")
            (logs / "second.log").write_text("second log\n" + "b" * 80000 + "\n")
            logcat = Path(temporary) / "logcat.log"
            logcat.write_text("12-07 03:22:00.000 42 7 I Unity: " + "z" * 150000 + "\n"
                              "12-07 03:22:00.000 42 7 I Unity: logcat-last\n")
            script = logcat_script(package).replace(f"/sdcard/Android/data/{package}/files", str(root))
            functions = ('printf() { env printf "$@"; }; pidof() { echo 42; }; '
                         'logcat() { cat "$LOGCAT_FIXTURE"; }; ')
            result = subprocess.run(["bash", "-c", functions + script], capture_output=True, text=True,
                                    env=dict(os.environ, LOGCAT_FIXTURE=str(logcat)))
            self.assertNotIn("Argument list too long", result.stderr)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertEqual(1, result.stdout.count("file-first\n" + "a" * 150000 + "\nfile-last"))
            self.assertIn("second log\n", result.stdout)
            self.assertEqual(1, result.stdout.count("z" * 150000))
            self.assertIn("logcat-last", result.stdout)
            self.assertNotIn("file unreadable", result.stderr)

    def test_unreadable_client_log_does_not_block_other_files(self):
        package = "com.kurogame.punishing.grayraven.en"
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary) / "files"
            logs = root / "log"
            logs.mkdir(parents=True)
            (logs / "good.log").write_text("readable line\n")
            bad = logs / "bad.log"
            bad.write_text("unreadable line\n")
            os.utime(bad, (2000000000, 2000000000))
            script = logcat_script(package).replace(f"/sdcard/Android/data/{package}/files", str(root))
            functions = ('pidof() { return 1; }; '
                         'tail() { command tail "$@"; [ "${file##*/}" != bad.log ]; }; ')
            result = subprocess.run(["bash", "-c", functions + script], capture_output=True, text=True)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertIn("file unreadable", result.stderr)
            self.assertIn("readable line\n", result.stdout)
            self.assertNotIn("unreadable line", result.stdout)

    def test_blank_client_logs_do_not_use_capture_slots(self):
        package = "com.kurogame.punishing.grayraven.en"
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary) / "files"
            logs = root / "log"
            logs.mkdir(parents=True)
            readable = logs / "client.log"
            readable.write_text("useful log line\n")
            os.utime(readable, (1000, 1000))
            for i in range(8):
                (logs / f"blank-{i}.log").write_text("\n\r\n")
            script = logcat_script(package).replace(f"/sdcard/Android/data/{package}/files", str(root))
            result = subprocess.run(["sh", "-c", "pidof() { return 1; }; " + script], capture_output=True, text=True)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertIn("useful log line", result.stdout)
            self.assertNotIn("blank-", result.stdout)

    def test_sdk_processes_and_recent_files_are_collected(self):
        package = "com.kurogame.punishing.grayraven.en"
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary) / "files"
            logs = root / "PGR" / "log"
            logs.mkdir(parents=True)
            for i in range(10):
                path = logs / f"file {9 - i}.log"
                path.write_text(f"file-{i}\n", encoding="utf-8")
                timestamp = 1_700_000_000_000_000_000 + i * 10_000_000
                os.utime(path, ns=(timestamp, timestamp))
            script = logcat_script(package).replace(f"/sdcard/Android/data/{package}/files", str(root))
            functions = "pidof() { case \"$1\" in *:WebView) echo 42;; *:KrIndependent) echo 43;; *) return 1;; esac; }; logcat() { case \"$*\" in *--pid=42*) echo '12-04 12:00:00.000 42 7 I SDK: web';; *--pid=43*) echo '12-04 12:00:00.000 43 7 I SDK: independent';; esac; }; "
            result = subprocess.run(["bash", "-c", functions + script], capture_output=True, text=True)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertIn("SDK: web", result.stdout)
            self.assertIn("SDK: independent", result.stdout)
            self.assertIn("file-9", result.stdout)
            self.assertIn("file-2", result.stdout)
            self.assertNotIn("file-1\n", result.stdout)
            self.assertNotIn("file-0\n", result.stdout)

    def test_truncated_game_log_drops_partial_first_line(self):
        package = "com.kurogame.punishing.grayraven.en"
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary) / "files"
            logs = root / "log"
            logs.mkdir(parents=True)
            (logs / "client.log").write_text("token=" + "x" * 270000 + "\ncontinuation-secret\nmore-secret\n12-07 03:22:00.000 7 7 I Unity: safe line\n", encoding="utf-8")
            script = logcat_script(package).replace(f"/sdcard/Android/data/{package}/files", str(root))
            result = subprocess.run(["bash", "-c", "pidof() { return 1; }; " + script], capture_output=True, text=True)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertNotIn("x" * 100, result.stdout)
            self.assertNotIn("continuation-secret", result.stdout)
            self.assertNotIn("more-secret", result.stdout)
            self.assertIn("safe line", result.stdout)

    def test_truncated_game_log_without_record_boundary_is_not_exported(self):
        package = "com.kurogame.punishing.grayraven.en"
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary) / "files"
            logs = root / "log"
            logs.mkdir(parents=True)
            (logs / "client.log").write_text("token=" + "x" * 270000 + "\ncontinuation-secret\n", encoding="utf-8")
            script = logcat_script(package).replace(f"/sdcard/Android/data/{package}/files", str(root))
            result = subprocess.run(["bash", "-c", "pidof() { return 1; }; " + script], capture_output=True, text=True)
            self.assertNotEqual(0, result.returncode)
            self.assertNotIn("continuation-secret", result.stdout)
            self.assertIn("No complete log record after truncation", result.stderr)

    def test_logcat_keeps_requested_process_and_redacts_shared_output(self):
        script = logcat_script("com.kurogame.punishing.grayraven.en")
        functions = "pidof() { echo 42; }; logcat() { printf '%s\\n' '12-04 12:00:00.000 42 7 I Unity: token=secretvalue' '12-04 12:00:00.000 43 7 I other: noise'; }; "
        result = subprocess.run(["bash", "-c", functions + script], capture_output=True, text=True)
        self.assertEqual(0, result.returncode, result.stderr)
        safe = redact_client_log(result.stdout)
        self.assertIn("token=[redacted]", safe)
        self.assertNotIn("secretvalue", safe)
        self.assertNotIn("noise", safe)

    def test_redact_client_log_masks_sdk_credentials_before_shared_storage(self):
        raw = 'Authorization: Bearer secret\n12-07 03:22:00.000 7 7 I Unity: {"autoToken":"abc", "client_secret":"def", "cuid":"123", "code":"oauth1234567890abcdef"} https://alice:pw@example.org/?token=xyz&region=tw code=123456 status=71001'
        safe = redact_client_log(raw)
        for secret in ("secret\n", "abc", "def", "123", "alice", "pw@", "xyz", "oauth1234567890abcdef", "code=123456"):
            self.assertNotIn(secret, safe)
        self.assertIn("region=tw", safe)
        self.assertIn("status=71001", safe)

    def test_escaped_nested_and_device_identifiers_are_masked(self):
        boundary = '12-07 03:22:00.000 7 7 I Unity: '
        raw = boundary + r'{"message":"{\"token\":\"nested-secret\"}"}' + '\n' + boundary + r'{"password":"first\"second-secret"}' + '\n' + boundary + 'krToken=third-secret deviceNum=device-secret androidId=id-secret devId=dev-secret jyDid=jy-secret kuroDataDeviceId=kuro-secret code=12345678901234567890 code=abc123\n' + boundary + 'token=\nnext-line-secret\n'
        safe = redact_client_log(raw)
        for secret in ("nested-secret", "first", "second-secret", "third-secret", "device-secret", "id-secret", "dev-secret", "jy-secret", "kuro-secret", "12345678901234567890", "abc123", "next-line-secret"):
            self.assertNotIn(secret, safe)

    def test_multiline_and_unknown_token_notations_do_not_leak(self):
        boundary = '12-07 03:22:00.000 7 7 I Unity: '
        cases = [
            '{"token"\n : "part-one"\npart-two\npart-three\n',
            'token=\npart-one\npart-two\npart-three\n',
            'm_accessToken=part-one\n part-two\n part-three\n',
            'customAuthToken=part-one\npart-two\npart-three\n',
            'oauth_token_secret=part-one\npart-two\npart-three\n',
            'Authorization: Bearer\n part-one\n part-two\npart-three\n',
            '"token": {\n  "value": "part-one"\n  "extra": "part-two"\n}\n',
            '<customToken>part-one\npart-two\npart-three</customToken>\n',
            'token part-one\npart-two\npart-three\n',
        ]
        for case in cases:
            with self.subTest(case=case):
                safe = redact_client_log(boundary + case + boundary.replace('Unity:', 'Other:') + 'resumed status=71001\n')
                for secret in ('part-one', 'part-two', 'part-three'):
                    self.assertNotIn(secret, safe)
                self.assertIn('resumed status=71001', safe)

    def test_unicode_keys_and_prefixed_multiline_secrets_are_masked(self):
        header = '12-07 03:22:00.000 7 7 I Unity: '
        raw = header + r'{"\u0074oken":"unicode-secret"}' + '\n'
        raw += header.replace('00.000', '00.001') + 'continuation-secret\n' + header.replace('00.000', '00.002') + 'another-secret\n'
        raw += header.replace('Unity:', 'Other:') + 'normal status=71001\n'
        safe = redact_client_log(raw)
        for value in ('unicode-secret', 'continuation-secret', 'another-secret'):
            self.assertNotIn(value, safe)
        self.assertIn('normal status=71001', safe)
        self.assertIn('ordinary log', redact_client_log(header + 'ordinary log\n'))

    def test_cr_only_sensitive_continuation_is_masked(self):
        safe = redact_client_log('token=\rfirst-secret\rsecond-secret\rthird-secret\r')
        for secret in ('first-secret', 'second-secret', 'third-secret'):
            self.assertNotIn(secret, safe)

    def test_otp_codes_are_masked_while_status_is_retained(self):
        raw = 'verificationCode=123456 smsCode=234567 verify_code=345678 otp=456789 oneTimeCode=567890 phoneCode=678901 status=71001'
        safe = redact_client_log(raw)
        for secret in ('123456', '234567', '345678', '456789', '567890', '678901'):
            self.assertNotIn(secret, safe)
        self.assertIn('status=71001', safe)
        self.assertIn('<httpStatusCode>71001</httpStatusCode>', redact_client_log('<httpStatusCode>71001</httpStatusCode>'))
        self.assertNotIn('123456', redact_client_log('<verificationCode>123456</verificationCode>'))

    def test_expired_capture_cleanup_preserves_recent_current_and_unrelated_files(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            now = 2_000_000.0
            old = root / ('client-' + 'a' * 32 + '.log')
            recent = root / ('client-' + 'b' * 32 + '.log')
            current = root / ('client-' + 'c' * 32 + '.log')
            unrelated = root / 'client.log'
            target = root / 'target'
            link = root / ('client-' + 'd' * 32 + '.log')
            for path in (old, recent, current, unrelated, target):
                path.write_text('fixture', encoding='utf-8')
            link.symlink_to(target)
            for path in (old, current, unrelated, target):
                os.utime(path, (now - 8 * 86400, now - 8 * 86400))
            os.utime(recent, (now - 86400, now - 86400))
            prune_captures(root, current, now)
            self.assertFalse(old.exists())
            for path in (recent, current, unrelated, target, link):
                self.assertTrue(path.exists())

    def test_old_capture_cannot_overwrite_a_new_capture(self):
        package = "com.kurogame.punishing.grayraven.en"
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            rish = root / "rish"
            rish.write_text('#!/bin/sh\nif [ "$2" = id ]; then echo "uid=2000(shell) gid=2000(shell)"; exit 0; fi\nif [ "$VALUE" = old ]; then touch "$STARTED"; while [ ! -e "$RELEASE" ]; do sleep 0.02; done; fi\nprintf "=== logcat pid 42 ===\\n%s\\n" "$VALUE"\nprintf "%s:0\\n" "$(printf "%s" "$2" | grep -o "__ASCNET_EXIT_[0-9a-f]*__" | tail -1)"\n', encoding="utf-8")
            rish.chmod(0o700)
            source = Path(__file__).parents[1] / "runtime" / "modctl.py"
            old_id, new_id = "a" * 32, "b" * 32
            env = os.environ.copy()
            env["VALUE"] = "old"
            env["STARTED"] = str(root / "started")
            env["RELEASE"] = str(root / "release")
            runner = root / "run.py"
            runner.write_text("import modctl,sys\nmodctl.CLIENT_LOG=sys.argv.pop(1)\nsys.argv[0]=modctl.__file__\nraise SystemExit(modctl.main())\n", encoding="utf-8")
            env["PYTHONPATH"] = str(source.parent)
            command = [sys.executable, str(runner), str(root / "client.log"), "--rish", str(rish), "logcat", "--package", package]
            old = subprocess.Popen(command + ["--capture-id", old_id], env=env, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
            try:
                deadline = time.monotonic() + 5
                while not (root / "started").exists() and time.monotonic() < deadline:
                    time.sleep(0.01)
                self.assertTrue((root / "started").exists())
                env["VALUE"] = "new"
                new = subprocess.run(command + ["--capture-id", new_id], env=env, capture_output=True, text=True)
                self.assertEqual(0, new.returncode, new.stderr)
                (root / "release").touch()
                _, error = old.communicate(timeout=10)
                self.assertEqual(0, old.returncode, error)
            finally:
                if old.poll() is None:
                    (root / "release").touch()
                    old.kill()
                    old.communicate()
            self.assertEqual("=== logcat pid 42 ===\nnew\n", (root / f"client-{new_id}.log").read_text())
            self.assertEqual("=== logcat pid 42 ===\nold\n", (root / f"client-{old_id}.log").read_text())
            self.assertFalse((root / "client.log").exists())

    def test_invalid_capture_id_rejected_before_running_rish(self):
        source = Path(__file__).parents[1] / "runtime" / "modctl.py"
        result = subprocess.run([sys.executable, str(source), "--rish", "/not/executed", "logcat", "--package", "com.kurogame.punishing.grayraven.en", "--capture-id", "../client"], capture_output=True, text=True)
        self.assertNotEqual(0, result.returncode)
        self.assertIn("invalid capture id", result.stdout)

    def test_empty_capture_is_not_reported_as_success(self):
        with tempfile.TemporaryDirectory() as temporary:
            target = Path(temporary) / "client.log"
            args = ["modctl", "logcat", "--package", "com.kurogame.punishing.grayraven.en"]
            with patch.object(sys, "argv", args), patch.object(modctl, "CLIENT_LOG", str(target)), \
                 patch.object(RishClient, "connect"), patch.object(RishClient, "run", return_value="") as run:
                self.assertNotEqual(0, modctl.main())
                self.assertTrue(run.call_args.kwargs["verify_exit"])
            self.assertFalse(target.exists())

    def test_rish_timeout_does_not_expose_client_credentials(self):
        with patch("modctl.subprocess.run", side_effect=subprocess.TimeoutExpired("rish", 1, output=b"token=secretvalue", stderr=b"deviceNum=uniqueid")):
            with self.assertRaises(RuntimeError) as failure:
                RishClient("rish").run("ignored", redact=True)
        self.assertNotIn("secretvalue", str(failure.exception))
        self.assertNotIn("uniqueid", str(failure.exception))

    def test_probe_uses_fixed_target_and_removes_marker(self):
        script = probe_script("com.herogame.gplay.punishing.grayraven.jp")
        self.assertIn("/files/Lua/Matrix/.ascnet-shizuku-probe", script)
        self.assertIn("rm -f", script)
        self.assertNotIn("../", script)

    def test_rish_client_passes_command_without_shell_expansion(self):
        client = RishClient("/data/data/com.termux/files/home/rish/rish")
        with patch("modctl.subprocess.run") as run:
            run.return_value.returncode = 0
            run.return_value.stdout = "ok\n"
            run.return_value.stderr = ""
            result = client.run("id")

        self.assertEqual(result, "ok")
        args, kwargs = run.call_args
        self.assertEqual(args[0], [client.executable, "-c", "id"])
        self.assertEqual(kwargs["env"]["RISH_APPLICATION_ID"], "com.termux")

    def test_rish_failure_keeps_exit_stdout_and_stderr(self):
        client = RishClient("rish")
        with patch("modctl.subprocess.run") as run:
            run.return_value.returncode = 20
            run.return_value.stdout = "phase=stage status=running\n"
            run.return_value.stderr = "Close PGR before changing MODs.\n"
            with self.assertRaises(RuntimeError) as raised:
                client.run("id")
        message = str(raised.exception)
        self.assertIn("exit 20", message)
        self.assertIn("phase=stage", message)
        self.assertIn("Close PGR", message)

    def test_verified_rish_completion_rejects_missing_forged_duplicate_and_failure(self):
        marker = "__ASCNET_EXIT_" + "a" * 32 + "__:"
        cases = ("", "__ASCNET_EXIT_" + "b" * 32 + "__:0\n", marker + "0\n" + marker + "0\n", marker + "1\n", marker + "999\n", marker + "0\ntrailing\n")
        with patch("modctl.secrets.token_hex", return_value="a" * 32), patch("modctl.subprocess.run") as run:
            run.return_value.returncode = 0
            run.return_value.stderr = ""
            for output in cases:
                with self.subTest(output=output):
                    run.return_value.stdout = output
                    with self.assertRaises(RuntimeError):
                        RishClient("rish").run("false", verify_exit=True)
            run.return_value.stdout = "message\n" + marker + "0\n"
            self.assertEqual("message", RishClient("rish").run("true", verify_exit=True))

    def test_verified_rish_wrapper_captures_child_exit(self):
        real_run = subprocess.run
        def local_rish(args, **kwargs):
            return real_run(["sh", "-c", args[2]], **kwargs)
        with patch("modctl.subprocess.run", side_effect=local_rish):
            self.assertEqual("done", RishClient("rish").run("printf done", verify_exit=True))
            with self.assertRaisesRegex(RuntimeError, "exit 7"):
                RishClient("rish").run("exit 7", verify_exit=True)

    def test_verified_rish_failure_keeps_redacted_child_stdout(self):
        marker = "__ASCNET_EXIT_" + "a" * 32 + "__:"
        with patch("modctl.secrets.token_hex", return_value="a" * 32), patch("modctl.subprocess.run") as run:
            run.return_value.returncode = 0
            run.return_value.stdout = "detector unavailable\ntoken=secret-value\n" + marker + "1\n"
            run.return_value.stderr = ""
            captured = io.StringIO()
            with contextlib.redirect_stderr(captured), self.assertRaisesRegex(RuntimeError, "exit 1"):
                RishClient("rish").run("false", verify_exit=True)
            self.assertIn("detector unavailable", captured.getvalue())
            self.assertNotIn("secret-value", captured.getvalue())
            self.assertNotIn("__ASCNET_EXIT_", captured.getvalue())

    def test_verified_rish_failure_preserves_stderr_and_redacts(self):
        marker = "__ASCNET_EXIT_" + "a" * 32 + "__:"
        cases = (
            ("", "Close PGR before changing MODs.\n" + marker + "20\n", False, "Close PGR before changing MODs."),
            (marker + "20\n", "Close PGR before changing MODs.", False, "Close PGR before changing MODs."),
            ("", "Game process not found\ntoken=secret\n" + marker + "1\n", True, "Game process not found"),
            ("", "verification diagnostic\n", False, "verification diagnostic"),
            ("", "verification diagnostic\n" + marker + "bad\n", False, "verification diagnostic"),
        )
        with patch("modctl.secrets.token_hex", return_value="a" * 32), patch("modctl.subprocess.run") as run:
            run.return_value.returncode = 0
            for stdout, stderr, redact, expected in cases:
                with self.subTest(stderr=stderr):
                    run.return_value.stdout, run.return_value.stderr = stdout, stderr
                    captured = io.StringIO()
                    with contextlib.redirect_stderr(captured), self.assertRaises(RuntimeError):
                        RishClient("rish").run("false", redact=redact, verify_exit=True)
                    self.assertIn(expected, captured.getvalue())
                    self.assertTrue(captured.getvalue().endswith("\n"))
                    self.assertNotIn("__ASCNET_EXIT_", captured.getvalue())
                    self.assertNotIn("secret", captured.getvalue())

    def test_verified_rish_success_separates_stderr_from_following_output(self):
        marker = "__ASCNET_EXIT_" + "a" * 32 + "__:"
        with patch("modctl.secrets.token_hex", return_value="a" * 32), patch("modctl.subprocess.run") as run:
            run.return_value.returncode = 0
            run.return_value.stdout = marker + "0\n"
            run.return_value.stderr = "warning\n"
            captured = io.StringIO()
            with contextlib.redirect_stderr(captured):
                RishClient("rish").run("true", verify_exit=True)
            self.assertEqual("warning\n", captured.getvalue())

    def test_verified_stop_failure_keeps_error_and_json_on_separate_lines(self):
        marker = "__ASCNET_EXIT_" + "a" * 32 + "__:"
        combined = io.StringIO()
        args = ["modctl", "--rish", "rish", "stop", "--package", "com.kurogame.punishing.grayraven.en"]
        with patch.object(sys, "argv", args), patch.object(RishClient, "connect"), \
             patch("modctl.secrets.token_hex", return_value="a" * 32), patch("modctl.subprocess.run") as run, \
             contextlib.redirect_stdout(combined), contextlib.redirect_stderr(combined):
            run.return_value.returncode = 0
            run.return_value.stdout = marker + "20\n"
            run.return_value.stderr = "Close PGR before changing MODs."
            self.assertEqual(1, modctl.main())
        lines = combined.getvalue().splitlines()
        self.assertEqual("Close PGR before changing MODs.", lines[0])
        self.assertEqual("Close PGR before changing MODs. (rish command failed with exit 20)", json.loads(lines[1])["error"])

    def test_verified_rish_completion_on_stderr(self):
        marker = "__ASCNET_EXIT_" + "a" * 32 + "__:"
        with patch("modctl.secrets.token_hex", return_value="a" * 32), patch("modctl.subprocess.run") as run:
            run.return_value.returncode = 0
            run.return_value.stdout = ""
            run.return_value.stderr = "=== logcat pid 42 ===\ntoken=secret\n" + marker + "0\n"
            with contextlib.redirect_stderr(io.StringIO()):
                output = RishClient("rish").run("true", redact=True, verify_exit=True)
            self.assertIn("=== logcat pid 42 ===", output)
            self.assertNotIn("secret", output)
            self.assertNotIn(marker, output)
            run.return_value.stdout = marker + "0\n"
            with contextlib.redirect_stderr(io.StringIO()), self.assertRaises(RuntimeError):
                RishClient("rish").run("true", verify_exit=True)
            run.return_value.stdout = ""
            run.return_value.stderr = marker + "7\n"
            with contextlib.redirect_stderr(io.StringIO()), self.assertRaisesRegex(RuntimeError, "exit 7"):
                RishClient("rish").run("false", verify_exit=True)

    def test_install_and_remove_use_one_generation_backup(self):
        package_name = "com.herogame.gplay.punishing.grayraven.jp"
        install = install_script(package_name)
        remove = remove_script(package_name)
        self.assertIn("/sdcard/Download/InfiniteLoop/mod-staging/Lua/Matrix", install)
        self.assertIn("Matrix.ascnet-backup", install)
        self.assertIn("Matrix.ascnet-backup", remove)
        self.assertIn("mv", remove)
        self.assertNotIn("rm -rf '/sdcard/Android/data/com.herogame.gplay.punishing.grayraven.jp/files/Lua/Matrix.ascnet-backup'", install)

    def test_bundle_install_preserves_original_until_remove(self):
        package_name = "com.herogame.gplay.punishing.grayraven.jp"
        bundle_name = "e6b53fac297abd1a.uab"
        target = bundle_target(package_name, bundle_name)
        install = install_bundle_script(package_name, bundle_name)
        remove = remove_bundle_script(package_name, bundle_name)
        self.assertIn(f"/mod-staging/bundles/{bundle_name}", install)
        self.assertIn(f"pidof '{package_name}'", install)
        self.assertIn("--prepare-backup", install)
        self.assertIn("--restore-backup", remove)
        self.assertIn(f"pidof '{package_name}'", remove)
        with self.assertRaises(ValueError):
            bundle_target(package_name, "../bad.uab")

    def test_bundle_stage_prefers_original_backup(self):
        package_name = "com.herogame.gplay.punishing.grayraven.jp"
        bundle_name = "e6b53fac297abd1a.uab"
        script = stage_bundle_script(package_name, bundle_name)
        self.assertIn(f"pidof '{package_name}'", script)
        self.assertIn("--stage-original", script)
        self.assertIn("mod-staging/source/e6b53fac297abd1a.uab", script)

    def test_detector_uses_selected_package_and_validates_output(self):
        package_name = "com.herogame.gplay.punishing.grayraven.jp"
        script = detector_script(package_name, "a" * 64)
        self.assertIn(f"/Android/data/{package_name}/files/document/matrix", script)
        self.assertIn("/data/local/tmp/infinite-loop-moddetect", script)
        self.assertEqual("e6b53fac297abd1a.uab", detected_bundle("e6b53fac297abd1a.uab\n"))
        self.assertEqual(
            "e6b53fac297abd1a.uab",
            detected_bundle(
                "On Android 14+, app_process cannot load writable dex.\n"
                "Attempting to remove the write permission...\n"
                "e6b53fac297abd1a.uab\n"
            ),
        )
        with self.assertRaises(ValueError):
            detected_bundle("../bad.uab\n")

    @unittest.skipUnless(os.name == "posix" and Path("/bin/sleep").is_file() and Path("/proc/self/exe").exists(), "Requires Linux process inspection")
    def test_detector_replaces_a_running_binary_without_truncating_it(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            matrix = root / "matrix"
            matrix.mkdir()
            (matrix / "index").write_bytes(b"index")
            shared = root / "detector-source"
            shared.write_text("#!/bin/sh\nprintf 'e6b53fac297abd1a.uab\\n'\n")
            executable = root / "sleep"
            executable.write_bytes(Path("/bin/sleep").read_bytes())
            executable.chmod(0o755)
            process = subprocess.Popen(["sleep", "30"], executable=str(executable))
            try:
                deadline = time.monotonic() + 3
                while time.monotonic() < deadline:
                    try:
                        if os.path.samefile(f"/proc/{process.pid}/exe", executable):
                            break
                    except OSError:
                        pass
                    time.sleep(0.01)
                else:
                    self.fail("Detector process did not start")
                package = "com.herogame.gplay.punishing.grayraven.jp"
                with patch.object(modctl, "DETECTOR_SHARED", str(shared)), \
                        patch.object(modctl, "DETECTOR_EXECUTABLE", str(executable)):
                    script = detector_script(package, hashlib.sha256(shared.read_bytes()).hexdigest())
                script = script.replace(f"/sdcard/Android/data/{package}/files/document/matrix", str(matrix))
                result = subprocess.run(["sh", "-c", script], capture_output=True, text=True, check=False)
                self.assertEqual(0, result.returncode)
                self.assertEqual("e6b53fac297abd1a.uab", detected_bundle(result.stdout))
                self.assertIsNone(process.poll())
            finally:
                process.terminate()
                process.wait()

    def test_detector_failure_reports_stderr_and_exit(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            matrix = root / "matrix"
            matrix.mkdir()
            (matrix / "index").write_bytes(b"index")
            shared = root / "detector-source"
            shared.write_text("#!/bin/sh\nprintf 'index scan denied\\n' >&2\nexit 42\n")
            executable = root / "detector"
            package = "com.herogame.gplay.punishing.grayraven.jp"
            with patch.object(modctl, "DETECTOR_SHARED", str(shared)), \
                    patch.object(modctl, "DETECTOR_EXECUTABLE", str(executable)):
                script = detector_script(package, hashlib.sha256(shared.read_bytes()).hexdigest())
            script = script.replace(f"/sdcard/Android/data/{package}/files/document/matrix", str(matrix))
            result = subprocess.run(["sh", "-c", script], capture_output=True, text=True, check=False)
            self.assertEqual(0, result.returncode)
            with self.assertRaisesRegex(RuntimeError, r"exit 42[\s\S]*index scan denied"):
                detected_bundle(result.stdout)
            self.assertEqual([], list(root.glob("detector.*")))

    def test_detector_script_removes_scratch_files_a_killed_detector_left(self):
        # The detector's copy (mktemp) and its head copies of bundles inside the game app are removed by the detector itself;
        # one killed meanwhile (a reboot, Shizuku stopped) left them in /data/local/tmp for good.
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            matrix = root / "matrix"
            matrix.mkdir()
            (matrix / "index").write_bytes(b"index")
            shared = root / "detector-source"
            shared.write_text("#!/bin/sh\necho e6b53fac297abd1a.uab\n")
            executable = root / "infinite-loop-moddetect"
            leftovers = [root / "infinite-loop-moddetect.Ab3dE6gH", root / "cradle-detect-head-6f1c0d3e-2a4b-4c5d-8e9f-0a1b2c3d4e5f"]
            for leftover in leftovers:
                leftover.write_bytes(b"x")
            kept = root / "cradle-other"
            kept.write_bytes(b"x")
            package = "com.herogame.gplay.punishing.grayraven.jp"
            with patch.object(modctl, "DETECTOR_SHARED", str(shared)), \
                    patch.object(modctl, "DETECTOR_EXECUTABLE", str(executable)):
                script = detector_script(package, hashlib.sha256(shared.read_bytes()).hexdigest())
            script = script.replace(f"/sdcard/Android/data/{package}/files/document/matrix", str(matrix))
            result = subprocess.run(["sh", "-c", script], capture_output=True, text=True, check=False)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertEqual("e6b53fac297abd1a.uab", detected_bundle(result.stdout))
            self.assertEqual([], [leftover for leftover in leftovers if leftover.exists()])
            self.assertTrue(kept.exists())

    def test_detector_failure_survives_verified_rish_transport(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            matrix = root / "matrix"
            matrix.mkdir()
            (matrix / "index").write_bytes(b"index")
            shared = root / "detector-source"
            shared.write_text("#!/bin/sh\nprintf 'bad index\\n' >&2\nexit 42\n")
            executable = root / "detector"
            rish = root / "rish"
            rish.write_text("#!/bin/sh\nexec sh -c \"$2\"\n")
            rish.chmod(0o755)
            package = "com.herogame.gplay.punishing.grayraven.jp"
            with patch.object(modctl, "DETECTOR_SHARED", str(shared)), \
                    patch.object(modctl, "DETECTOR_EXECUTABLE", str(executable)):
                script = detector_script(package, hashlib.sha256(shared.read_bytes()).hexdigest())
            script = script.replace(f"/sdcard/Android/data/{package}/files/document/matrix", str(matrix))
            with self.assertRaisesRegex(RuntimeError, r"exit 42[\s\S]*bad index"):
                modctl.discover_bundle(RishClient(str(rish)), script)

    def test_detector_reports_missing_game_index(self):
        with tempfile.TemporaryDirectory() as directory:
            package = "com.herogame.gplay.punishing.grayraven.jp"
            script = detector_script(package, "a" * 64)
            script = script.replace(f"/sdcard/Android/data/{package}/files/document/matrix", directory)
            result = subprocess.run(["sh", "-c", script], capture_output=True, text=True, check=False)
            self.assertEqual(0, result.returncode)
            with self.assertRaisesRegex(RuntimeError, "game resource index is missing"):
                detected_bundle(result.stdout)

    def test_detector_accepts_in_package_index_without_downloaded_index(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            matrix = root / "matrix"
            matrix.mkdir()
            (matrix / "InPkgIndex").write_bytes(b"index")
            shared = root / "detector-source"
            shared.write_text("#!/bin/sh\nprintf 'e6b53fac297abd1a.uab\\n'\n")
            executable = root / "detector"
            package = "com.herogame.gplay.punishing.grayraven.jp"
            with (patch.object(modctl, "DETECTOR_SHARED", str(shared)),
                  patch.object(modctl, "DETECTOR_EXECUTABLE", str(executable))):
                script = detector_script(package, hashlib.sha256(shared.read_bytes()).hexdigest())
            script = script.replace(f"/sdcard/Android/data/{package}/files/document/matrix", str(matrix))
            result = subprocess.run(["sh", "-c", script], capture_output=True, text=True, check=False)
            self.assertEqual(0, result.returncode)
            self.assertEqual("e6b53fac297abd1a.uab", detected_bundle(result.stdout))

    def test_detector_accepts_the_48_and_49_bundle_name_forms_only(self):
        sha1_name = "0123456789abcdef0123456789abcdef01234567.uab"
        self.assertEqual(sha1_name, detected_bundle(f"Scanning 3 bundle candidates\n{sha1_name}\n"))
        self.assertTrue(bundle_target(PACKAGE, sha1_name).endswith("/document/matrix/" + sha1_name))
        for name in ("0123456789ABCDEF.uab", "0123456789abcdef0.uab", "0123456789abcdef.ab", "0123456789abcdef.uab.ascnet-backup"):
            with self.assertRaises(ValueError):
                bundle_target(PACKAGE, name)
            with self.assertRaises(ValueError):
                detected_bundle(name + "\n")

    def test_detector_reason_survives_a_long_scan(self):
        progress = "".join(f"Scanning {n}/90000\n" for n in range(1, 90000, 1000)) * 3
        output = ("DETECTOR_ERROR: detector failed (exit 1)\nScanning 90000 bundle candidates\n" + progress
                  + "moddetect: the Lua bundle is only inside the game app (in-package, no copy in its data folder); "
                  + "open the game once and try again, and export the logs if this stays (84873 game files are only in the app)\n")
        with self.assertRaises(RuntimeError) as raised:
            detected_bundle(output)
        message = str(raised.exception)
        self.assertTrue(message.startswith("DETECTOR_ERROR: detector failed (exit 1)"))
        self.assertIn("only inside the game app", message)
        self.assertNotIn("Scanning", message)
        self.assertLessEqual(len(message), 4096)
        long_reason = "DETECTOR_ERROR: detector failed (exit 1)\n" + "moddetect: " + "x" * 6000 + " the end\n"
        with self.assertRaises(RuntimeError) as raised:
            detected_bundle(long_reason)
        self.assertTrue(str(raised.exception).startswith("DETECTOR_ERROR"))
        self.assertTrue(str(raised.exception).endswith("the end"))
        self.assertLessEqual(len(str(raised.exception)), 4096)

    def test_detector_is_given_the_game_app_files(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            matrix = root / "matrix"
            matrix.mkdir()
            (matrix / "index").write_bytes(b"index")
            tools = root / "bin"
            tools.mkdir()
            (tools / "pm").write_text("#!/bin/sh\n[ \"$1 $2\" = 'path com.herogame.gplay.punishing.grayraven.jp' ] || exit 1\n"
                                      "printf 'package:/data/app/~~a==/game-b==/base.apk\\npackage:/data/app/~~a==/game-b==/split_config.arm64_v8a.apk\\n"
                                      "WARNING: linker noise\\n'\n")
            (tools / "pm").chmod(0o755)
            shared = root / "detector-source"
            shared.write_text("#!/bin/sh\necho \"CRADLE_DIAG args $*\" >&2\nprintf 'e6b53fac297abd1a.uab\\n'\n")
            executable = root / "detector"
            with (patch.object(modctl, "DETECTOR_SHARED", str(shared)),
                  patch.object(modctl, "DETECTOR_EXECUTABLE", str(executable))):
                script = detector_script(PACKAGE, hashlib.sha256(shared.read_bytes()).hexdigest())
            script = script.replace(f"/sdcard/Android/data/{PACKAGE}/files/document/matrix", str(matrix))
            env = dict(os.environ, PATH=f"{tools}:{os.environ.get('PATH', '/usr/bin:/bin')}")
            result = subprocess.run(["sh", "-c", script], capture_output=True, text=True, check=False, env=env)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertIn(f"CRADLE_DIAG args {matrix} /sdcard/Download/InfiniteLoop/moddetect-{PACKAGE}.txt "
                          "/data/app/~~a==/game-b==/base.apk /data/app/~~a==/game-b==/split_config.arm64_v8a.apk\n", result.stdout)
            self.assertNotIn("linker", result.stdout)
            self.assertEqual("e6b53fac297abd1a.uab", detected_bundle(result.stdout))
            # Without pm (or when it fails) the detector still runs, only without the app's files.
            (tools / "pm").write_text("#!/bin/sh\nexit 1\n")
            result = subprocess.run(["sh", "-c", script], capture_output=True, text=True, check=False, env=env)
            self.assertIn(f"CRADLE_DIAG args {matrix} /sdcard/Download/InfiniteLoop/moddetect-{PACKAGE}.txt\n", result.stdout)
            self.assertEqual("e6b53fac297abd1a.uab", detected_bundle(result.stdout))

    def test_detector_retries_completed_empty_output_once(self):
        name = "e6b53fac297abd1a.uab"
        client = Mock()
        client.run.side_effect = ["", name]
        self.assertEqual(name, modctl.discover_bundle(client, "detect"))
        client.connect.assert_called_once_with()
        self.assertEqual(2, client.run.call_count)
        self.assertTrue(all(call.kwargs["verify_exit"] for call in client.run.call_args_list))

    def test_detector_does_not_repeat_an_unverified_command(self):
        client = Mock()
        client.run.side_effect = RuntimeError("rish command completion could not be verified")
        with self.assertRaisesRegex(RuntimeError, "completion could not be verified"):
            modctl.discover_bundle(client, "detect")
        self.assertEqual(1, client.run.call_count)
        client.connect.assert_not_called()

    def test_detector_fails_clearly_after_two_empty_replies(self):
        client = Mock()
        client.run.return_value = ""
        with self.assertRaisesRegex(RuntimeError, "MOD detector returned no result"):
            modctl.discover_bundle(client, "detect")
        self.assertEqual(2, client.run.call_count)
        client.connect.assert_called_once_with()

    def test_discover_checks_shizuku_before_publishing_detector(self):
        args = ["modctl.py", "discover", "--plain", "--package", "com.herogame.gplay.punishing.grayraven.jp"]
        with patch.object(sys, "argv", args), patch.object(Path, "is_file", return_value=True), \
                patch.object(modctl, "connected_client", side_effect=ShizukuUnavailable("unavailable")), \
                patch.object(modctl, "publish_detector") as publish, contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(1, modctl.main())
        publish.assert_not_called()

    def test_discover_command_runs_detector_and_formats_results(self):
        package = "com.herogame.gplay.punishing.grayraven.jp"
        name = "e6b53fac297abd1a.uab"
        for flags, detector_output, expected in (
            (["--plain"], name, name),
            ([], name, {"ok": True, "package": package, "bundle": name}),
            (["--plain", "--allow-in-package"], "in-package " + name, "in-package " + name),
            (["--allow-in-package"], "in-package " + name,
             {"ok": True, "package": package, "bundle": name, "inPackage": True}),
        ):
            with self.subTest(flags=flags):
                client = Mock()
                client.run.return_value = detector_output
                output = io.StringIO()
                with (patch.object(sys, "argv", ["modctl.py", "discover", "--package", package, *flags]),
                      patch.object(Path, "is_file", return_value=True),
                      patch.object(modctl, "connected_client", return_value=client),
                      patch.object(modctl, "publish_detector", return_value="0" * 64),
                      patch.object(modctl, "detector_script", return_value="detector"),
                      contextlib.redirect_stdout(output)):
                    self.assertEqual(0, modctl.main())
                actual = output.getvalue().strip()
                self.assertEqual(expected, actual if "--plain" in flags else json.loads(actual))
                client.run.assert_called_once()

    def test_detector_publishes_complete_binary_atomically(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source = root / "source"
            destination = root / "shared" / "detector"
            destination.parent.mkdir()
            source.write_bytes(b"new binary")
            destination.write_bytes(b"old binary")
            self.assertEqual(hashlib.sha256(b"new binary").hexdigest(), modctl.publish_detector(source, destination))
            self.assertEqual(b"new binary", destination.read_bytes())
            self.assertEqual(["detector"], [p.name for p in destination.parent.iterdir()])

    @unittest.skipUnless(os.name == "posix", "Requires symbolic links")
    def test_detector_refuses_a_symbolic_link_destination(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source = root / "source"
            protected = root / "protected"
            destination = root / "detector"
            source.write_bytes(b"new")
            protected.write_bytes(b"keep")
            destination.symlink_to(protected)
            with self.assertRaisesRegex(ValueError, "symbolic link"):
                modctl.publish_detector(source, destination)
            self.assertEqual(b"keep", protected.read_bytes())

    def test_detector_publication_failure_keeps_existing_binary(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source = root / "source"
            destination = root / "shared" / "detector"
            destination.parent.mkdir()
            source.write_bytes(b"new binary")
            destination.write_bytes(b"old binary")
            with patch.object(modctl.os, "replace", side_effect=PermissionError("denied")):
                with self.assertRaises(PermissionError):
                    modctl.publish_detector(source, destination)
            self.assertEqual(b"old binary", destination.read_bytes())
            self.assertEqual(["detector"], [p.name for p in destination.parent.iterdir()])

    def test_stop_package_script_checks_pidof_and_force_stops(self):
        package_name = "com.herogame.gplay.punishing.grayraven.jp"
        script = stop_package_script(package_name)
        self.assertIn(f"pidof '{package_name}'", script)
        self.assertIn(f"am force-stop '{package_name}'", script)
        with self.assertRaises(ValueError):
            stop_package_script("com.example.unknown")

    def test_stop_cli_verifies_rish_and_runs_stop_script(self):
        package_name = "com.herogame.gplay.punishing.grayraven.jp"
        calls = []
        with patch.object(modctl.RishClient, "connect", lambda self: calls.append("connect")), \
             patch.object(modctl.RishClient, "run", lambda self, script, verify_exit=False, label="command": calls.append(("run", script, verify_exit)) or ""), \
             patch.object(sys, "argv", ["modctl.py", "--rish", "/tmp/rish", "stop", "--package", package_name]):
            buf = io.StringIO()
            with contextlib.redirect_stdout(buf):
                code = modctl.main()
        self.assertEqual(0, code)
        self.assertEqual("connect", calls[0])
        self.assertIn(f"am force-stop '{package_name}'", calls[1][1])
        self.assertTrue(calls[1][2])
        self.assertTrue(json.loads(buf.getvalue())["stopped"])

    def test_running_game_is_reported_on_stdout_not_by_exit_code(self):
        script = detector_script("com.herogame.gplay.punishing.grayraven.jp", "a" * 64)
        self.assertIn("echo 'PGR_RUNNING'; exit 0", script)
        with self.assertRaisesRegex(RuntimeError, "Close PGR before changing MODs."):
            detected_bundle("PGR_RUNNING\n")

    def test_detector_hash_failure_is_reported_and_invalid_hash_rejected(self):
        package = "com.kurogame.punishing.grayraven.en"
        script = detector_script(package, "a" * 64)
        self.assertLess(script.index("sha256sum \"$tmp\""), script.index("chmod 0755"))
        self.assertIn("DETECTOR_ERROR: detector SHA-256 mismatch", script)
        self.assertIn("DETECTOR_ERROR: sha256sum unavailable", script)
        with self.assertRaisesRegex(RuntimeError, "SHA-256 mismatch"):
            detected_bundle("DETECTOR_ERROR: detector SHA-256 mismatch\n")
        with self.assertRaises(ValueError):
            detector_script(package, "bad")

    def test_every_region_and_store_build_is_supported(self):
        for package in (
            "com.kurogame.punishing.grayraven.en",
            "com.herogame.gplay.punishing.grayraven.jp",
            "com.kurogame.punishing.grayraven.tw",
            "com.kurogame.punishing.grayraven.kr",
            "com.kurogame.haru.kuro",
            "com.kurogame.gplay.punishing.grayraven.en",
            "com.kurogame.gplay.punishing.grayraven.jp",
            "com.kurogame.gplay.punishing.grayraven.tw",
            "com.kurogame.gplay.punishing.grayraven.kr",
            "com.kurogame.haru.hero",
        ):
            with self.subTest(package=package):
                self.assertEqual(f"/sdcard/Android/data/{package}/files/Lua/Matrix", target_root(package))
                self.assertIn(f"/Android/data/{package}/files/document/matrix", detector_script(package, "a" * 64))

    def test_package_ids_that_could_reach_the_shell_are_rejected(self):
        for package in (
            "com.kurogame.punishing.grayraven.en\n",
            "com.kurogame.punishing.grayraven.en'; rm -rf /sdcard; '",
            "com.kurogame.punishing.grayraven.en/../../x",
            "com.kurogame.punishing.grayraven.en.evil",
            "evil.com.kurogame.punishing.grayraven.en",
            "com.kurogame.punishing.grayraven.EN",
            "com.kurogame.punishing.grayraven.xx",
            "com.kurogame.wutheringwaves.global",
            "example.invalid",
            "",
        ):
            with self.subTest(package=package):
                with self.assertRaises(ValueError):
                    target_root(package)

    def test_connect_succeeds_when_id_reports_the_shell_user(self):
        with patch("modctl.subprocess.run") as run, patch("modctl.time.sleep") as sleep:
            run.return_value.returncode = 0
            run.return_value.stdout = "uid=2000(shell) gid=2000(shell)\n"
            run.return_value.stderr = ""
            RishClient("rish").connect()
        self.assertEqual(["rish", "-c", "id"], run.call_args[0][0])
        self.assertEqual("com.termux", run.call_args[1]["env"]["RISH_APPLICATION_ID"])
        self.assertEqual(1, run.call_count)
        sleep.assert_not_called()

    def test_connect_retries_then_succeeds(self):
        answers = [("", "Server is not running"), ("uid=2000(shell)\n", "")]
        def fake(*args, **kwargs):
            stdout, stderr = answers.pop(0)
            return subprocess.CompletedProcess(args[0], 0 if stdout else 1, stdout, stderr)
        with patch("modctl.subprocess.run", side_effect=fake) as run, patch("modctl.time.sleep") as sleep:
            RishClient("rish").connect(attempts=3, delay=0.5)
        self.assertEqual(2, run.call_count)
        sleep.assert_called_once_with(0.5)

    def test_connect_names_why_shizuku_is_unavailable(self):
        for stderr, expected in (
            ("Server is not running", "not running"),
            ("java.lang.SecurityException: permission denied", "authorize Termux"),
            ("something else", "did not answer"),
        ):
            with self.subTest(stderr=stderr):
                with patch("modctl.subprocess.run") as run, patch("modctl.time.sleep"):
                    run.return_value.returncode = 1
                    run.return_value.stdout = ""
                    run.return_value.stderr = stderr
                    with self.assertRaisesRegex(ShizukuUnavailable, expected):
                        RishClient("rish").connect(attempts=2, delay=0)
                self.assertEqual(2, run.call_count)

    def test_connect_gives_up_on_timeout_and_missing_rish(self):
        with patch("modctl.subprocess.run", side_effect=subprocess.TimeoutExpired("rish", 20)) as run, patch("modctl.time.sleep"):
            with self.assertRaisesRegex(ShizukuUnavailable, "in time"):
                RishClient("rish").connect(attempts=2, delay=0)
        self.assertEqual(2, run.call_count)
        with patch("modctl.subprocess.run", side_effect=FileNotFoundError(2, "No such file")) as run:
            with self.assertRaisesRegex(ShizukuUnavailable, "cannot run"):
                RishClient("rish").connect()
        self.assertEqual(1, run.call_count)

    def test_commands_do_not_run_when_shizuku_is_unavailable(self):
        for command in (["ping"], ["probe", "--package", "com.kurogame.punishing.grayraven.en"], ["logcat", "--package", "com.kurogame.punishing.grayraven.en"]):
            with self.subTest(command=command):
                with patch("modctl.subprocess.run") as run, patch("modctl.time.sleep"), patch.object(sys, "argv", ["modctl", "--rish", "rish", *command]):
                    run.return_value.returncode = 1
                    run.return_value.stdout = ""
                    run.return_value.stderr = "Server is not running"
                    out = io.StringIO()
                    with contextlib.redirect_stdout(out):
                        code = modctl.main()
                self.assertEqual(1, code)
                payload = json.loads(out.getvalue())
                self.assertTrue(payload["unavailable"])
                self.assertFalse(payload["ok"])
                self.assertEqual(3, run.call_count)
                self.assertTrue(all(call[0][0] == ["rish", "-c", "id"] for call in run.call_args_list))

    def test_verified_commands_do_not_start_rish_a_second_time_for_the_check(self):
        package = "com.kurogame.punishing.grayraven.en"
        for verb in ("stage", "remove"):
            for verified, expected in ((True, ["exec 2>&1; cradle_busy="]), (False, ["id", "exec 2>&1; cradle_busy="])):
                with self.subTest(command=verb, verified=verified):
                    argv = ["modctl", "--rish", "rish"] + (["--verified"] if verified else []) + [verb, "--package", package, "--bundle", "e6b53fac297abd1a.uab"]
                    with patch("modctl.subprocess.run") as run, patch.object(sys, "argv", argv):
                        run.return_value.returncode = 0
                        run.return_value.stderr = ""
                        run.return_value.stdout = "uid=2000(shell)\n__ASCNET_EXIT_" + "a" * 32 + "__:0\n"
                        with patch("modctl.secrets.token_hex", return_value="a" * 32), contextlib.redirect_stdout(io.StringIO()):
                            self.assertEqual(0, modctl.main())
                    commands = [call[0][0][2] for call in run.call_args_list]
                    self.assertEqual(len(expected), len(commands))
                    for part, sent in zip(expected, commands):
                        self.assertTrue(sent.startswith(part), (part, sent))

    def test_ping_succeeds_when_shizuku_answers(self):
        with patch("modctl.subprocess.run") as run, patch.object(sys, "argv", ["modctl", "--rish", "rish", "ping"]):
            run.return_value.returncode = 0
            run.return_value.stdout = "uid=2000(shell)\n"
            run.return_value.stderr = ""
            out = io.StringIO()
            with contextlib.redirect_stdout(out):
                code = modctl.main()
        self.assertEqual(0, code)
        self.assertEqual({"ok": True}, json.loads(out.getvalue()))

    def test_rish_timeout_has_context(self):
        with patch("modctl.subprocess.run", side_effect=subprocess.TimeoutExpired("rish", 300)):
            with self.assertRaisesRegex(RuntimeError, "timed out"):
                RishClient("rish").run("id")

    def test_rish_success_combines_android_warning_and_child_output(self):
        client = RishClient("rish")
        with patch("modctl.subprocess.run") as run:
            run.return_value.returncode = 0
            run.return_value.stdout = "Android 14 dex warning\n"
            run.return_value.stderr = "e6b53fac297abd1a.uab\n"
            output = client.run("id")
        self.assertIn("Android 14 dex warning", output)
        self.assertIn("e6b53fac297abd1a.uab", output)

    def test_rish_replaces_invalid_utf8_in_client_log(self):
        with tempfile.TemporaryDirectory() as directory:
            rish = Path(directory) / "rish"
            rish.write_bytes(b"#!/bin/sh\nprintf 'log\\377line\\n'\n")
            rish.chmod(0o755)
            self.assertEqual("log\ufffdline", RishClient(str(rish)).run("ignored", redact=True))

    def test_mod_source_uses_only_the_compatibility_profile_for_the_installed_build(self):
        package = "com.herogame.gplay.punishing.grayraven.jp"
        bundle = "e6b53fac297abd1a.uab"
        matrix = "a" * 40
        content = b"compatible bundle"
        digest = hashlib.sha1(content).hexdigest()
        with tempfile.TemporaryDirectory() as directory:
            entry = Path(directory) / "preload-compatibility" / package / "55"
            payload = entry / "matrix" / bundle
            payload.parent.mkdir(parents=True)
            payload.write_bytes(content)
            (entry / "profile.json").write_text(json.dumps({
                "apkVersionCode": "101",
                "matrixIndex": matrix,
                "files": {f"matrix/{bundle}": {"patched": digest, "originals": ["b" * 40]}},
            }), encoding="utf-8")
            partner = Mock()
            with patch.dict(os.environ, {"CRADLE_CLIENT_RUNTIME": directory}):
                partner.run.side_effect = [f"{matrix}  index\n", "102\n"]
                self.assertIsNone(modctl.preload_mod_source(partner, package, bundle))
                partner.run.side_effect = [f"{matrix}  index\n", "", "101\n"]
                self.assertEqual((payload, matrix), modctl.preload_mod_source(partner, package, bundle))

    def test_install_validates_temporary_bundle_before_rename(self):
        script = install_bundle_script("com.herogame.gplay.punishing.grayraven.jp", "e6b53fac297abd1a.uab")
        self.assertIn("--verify", script)
        self.assertIn(".ascnet-tmp", script)
        self.assertIn(".ascnet-rollback", script)
        self.assertIn("code=\\$?", script)
        self.assertIn("mv -f", script)
        self.assertLess(script.index("chmod o+r"), script.index("--verify"))
        self.assertLess(script.index("stat -c %a"), script.index("--verify"))
        self.assertLess(script.index("--verify"), script.rindex("mv "))

    def test_remove_restores_backup_with_one_atomic_rename(self):
        package = "com.herogame.gplay.punishing.grayraven.jp"
        bundle = "e6b53fac297abd1a.uab"
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            target = root / bundle
            target.write_text("installed")
            Path(str(target) + ".ascnet-rollback").write_text("installed")
            Path(str(target) + ".ascnet-tmp").write_text("incomplete")
            backup = root / "backup"
            backup.write_text("original")
            detector = root / "detector"
            detector.write_text(f"#!/bin/sh\nset -eu\n[ \"$(cat '{target}')\" = installed ]\n"
                                f"if [ \"$1\" = --restore-backup ]; then mv '{backup}' '{target}'; fi\n")
            detector.chmod(0o700)
            with patch.object(modctl, "bundle_target", return_value=str(target)), patch.object(modctl, "DETECTOR_EXECUTABLE", str(detector)):
                result = subprocess.run(["sh", "-c", remove_bundle_script(package, bundle)], capture_output=True, text=True)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertEqual("original", target.read_text())
            self.assertFalse(Path(str(target) + ".ascnet-rollback").exists())

    def test_interrupted_install_preserves_rollback_and_resumes(self):
        package = "com.herogame.gplay.punishing.grayraven.jp"
        bundle = "e6b53fac297abd1a.uab"
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            staging = root / "staging"
            staging.mkdir()
            (staging / bundle).write_text("new")
            target = root / bundle
            target.write_text("installed")
            rollback = root / (bundle + ".ascnet-rollback")
            rollback.write_text("previous")
            detector = root / "detector"
            detector.write_text("#!/bin/sh\nexit 0\n")
            detector.chmod(0o755)
            with patch.object(modctl, "BUNDLE_STAGING", str(staging)), patch.object(modctl, "DETECTOR_EXECUTABLE", str(detector)), patch.object(modctl, "bundle_target", return_value=str(target)), stamped(root, bundle):
                result = subprocess.run(["sh", "-c", install_bundle_script(package, bundle)], capture_output=True, text=True)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertEqual("new", target.read_text())
                self.assertEqual("previous", Path(str(rollback) + ".ascnet-preserved.0").read_text())
                self.assertFalse(rollback.exists())

    def test_interrupted_install_with_unverifiable_target_preserves_everything(self):
        package = "com.herogame.gplay.punishing.grayraven.jp"
        bundle = "e6b53fac297abd1a.uab"
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            target = root / bundle
            target.write_text("installed")
            rollback = root / (bundle + ".ascnet-rollback")
            rollback.write_text("previous")
            detector = root / "detector"
            detector.write_text('#!/bin/sh\n[ "$1" != --record ]\n')
            detector.chmod(0o755)
            with patch.object(modctl, "DETECTOR_EXECUTABLE", str(detector)), patch.object(modctl, "bundle_target", return_value=str(target)):
                result = subprocess.run(["sh", "-c", remove_bundle_script(package, bundle)], capture_output=True, text=True)
            self.assertNotEqual(0, result.returncode)
            self.assertEqual("installed", target.read_text())
            self.assertEqual("previous", rollback.read_text())

    def test_partial_rollback_copy_does_not_replace_target_and_can_be_retried(self):
        package = "com.herogame.gplay.punishing.grayraven.jp"
        bundle = "e6b53fac297abd1a.uab"
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            staging = root / "staging"
            staging.mkdir()
            (staging / bundle).write_text("new")
            target = root / bundle
            target.write_text("previous")
            detector = root / "detector"
            detector.write_text("#!/bin/sh\nexit 0\n")
            detector.chmod(0o755)
            with patch.object(modctl, "BUNDLE_STAGING", str(staging)), patch.object(modctl, "DETECTOR_EXECUTABLE", str(detector)), patch.object(modctl, "bundle_target", return_value=str(target)), stamped(root, bundle):
                script = install_bundle_script(package, bundle)
                broken_copy = 'cp() { case "$*" in *ascnet-rollback.tmp*) printf partial > "${3}"; return 1;; esac; command cp "$@"; }; '
                result = subprocess.run(["sh", "-c", broken_copy + script], capture_output=True, text=True)
                self.assertNotEqual(0, result.returncode)
                self.assertEqual("previous", target.read_text())
                result = subprocess.run(["sh", "-c", script], capture_output=True, text=True)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertEqual("new", target.read_text())
                self.assertFalse(Path(str(target) + ".ascnet-rollback.tmp").exists())

    def test_install_record_failure_restores_previous_bundle(self):
        package = "com.herogame.gplay.punishing.grayraven.jp"
        bundle = "e6b53fac297abd1a.uab"
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            staging = root / "staging"
            staging.mkdir()
            (staging / bundle).write_text("new")
            target = root / bundle
            target.write_text("previous")
            detector = root / "detector"
            detector.write_text('#!/bin/sh\n[ "$1" != --record ]\n')
            detector.chmod(0o755)
            with patch.object(modctl, "BUNDLE_STAGING", str(staging)), patch.object(modctl, "DETECTOR_EXECUTABLE", str(detector)), patch.object(modctl, "bundle_target", return_value=str(target)), stamped(root, bundle):
                result = subprocess.run(["sh", "-c", install_bundle_script(package, bundle)], capture_output=True, text=True)
            self.assertNotEqual(0, result.returncode)
            self.assertEqual("previous", target.read_text())
            self.assertFalse((root / (bundle + ".ascnet-rollback")).exists())


PACKAGE = "com.herogame.gplay.punishing.grayraven.jp"
BUNDLE = "e6b53fac297abd1a.uab"
# A detector stand-in: --prepare-backup keeps the first original, --restore-backup puts it back, everything else passes.
FAKE_DETECTOR = """#!/bin/sh
set -eu
case "$1" in
--prepare-backup) [ -f "$2/$3.ascnet-backup" ] || cp "$2/$3" "$2/$3.ascnet-backup" ;;
--restore-backup) if [ -f "$2/$3.ascnet-backup" ]; then mv "$2/$3.ascnet-backup" "$2/$3"; elif [ "$(cat "$2/$3")" != original ]; then echo 'moddetect: backup does not match current index' >&2; exit 1; fi ;;
--stage-original) if [ -f "$2/$3.ascnet-backup" ]; then cp "$2/$3.ascnet-backup" "$4"; else cp "$2/$3" "$4"; fi ;;
--prune-preserved) if [ "$(cat "$2/$3")" = original ] || { [ -f "$2/$3.ascnet-backup" ] && [ "$(cat "$2/$3.ascnet-backup")" = original ]; }; then
    for copy in "$2/$3.ascnet-rollback.ascnet-preserved."*; do [ -f "$copy" ] || continue
        echo "CRADLE_DIAG prune removed ${copy##*/} ($(wc -c < "$copy") bytes)" >&2; rm -f "$copy"; done
  else echo "CRADLE_DIAG prune kept preserved copies of $3: no other copy matches the game index" >&2; fi ;;
esac
"""


class ModFailureRouteTests(unittest.TestCase):
    """Applying or restoring MODs must leave the game whole on every failure, and a re-run must recover."""

    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        self.matrix = self.root / "matrix"
        self.matrix.mkdir()
        self.target = self.matrix / BUNDLE
        self.target.write_text("original")
        (self.matrix / "index").write_text("index v1")
        self.source = self.root / "source"
        self.bundles = self.root / "bundles"
        self.source.mkdir()
        self.bundles.mkdir()
        self.detector = self.root / "detector"
        self.detector.write_text(FAKE_DETECTOR)
        self.detector.chmod(0o755)
        for patcher in (patch.object(modctl, "bundle_target", return_value=str(self.target)),
                        patch.object(modctl, "SOURCE_STAGING", str(self.source)),
                        patch.object(modctl, "BUNDLE_STAGING", str(self.bundles)),
                        patch.object(modctl, "DETECTOR_EXECUTABLE", str(self.detector))):
            patcher.start()
            self.addCleanup(patcher.stop)

    def sh(self, script, prefix=""):
        return subprocess.run(["sh", "-c", prefix + script], capture_output=True, text=True)

    def stage(self):
        result = self.sh(stage_bundle_script(PACKAGE, BUNDLE))
        self.assertEqual(0, result.returncode, result.stderr)

    def build(self, content="modded"):
        (self.bundles / BUNDLE).write_text(content)

    def leftovers(self):
        return sorted(p.name for p in self.matrix.iterdir() if p.name not in (BUNDLE, "index", BUNDLE + ".ascnet-backup"))

    def test_stage_build_install_and_restore_round_trip(self):
        self.stage()
        self.assertEqual("original", (self.source / BUNDLE).read_text())
        self.build()
        result = self.sh(install_bundle_script(PACKAGE, BUNDLE))
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual("modded", self.target.read_text())
        self.assertEqual([], self.leftovers())
        result = self.sh(remove_bundle_script(PACKAGE, BUNDLE))
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual("original", self.target.read_text())

    def test_build_from_before_a_game_update_is_refused(self):
        self.stage()
        self.build()
        (self.matrix / "index").write_text("index v2")
        result = self.sh(install_bundle_script(PACKAGE, BUNDLE))
        self.assertEqual(1, result.returncode)
        self.assertIn(modctl.STALE_BUILD, result.stderr)
        self.assertEqual("original", self.target.read_text())
        self.assertEqual([], self.leftovers())

    def test_build_without_a_stage_record_is_refused(self):
        self.build()
        result = self.sh(install_bundle_script(PACKAGE, BUNDLE))
        self.assertEqual(1, result.returncode)
        self.assertIn(modctl.STALE_BUILD, result.stderr)
        self.assertEqual("original", self.target.read_text())

    def test_stage_discards_the_previous_build_and_leftovers(self):
        self.build("stale build")
        (self.bundles / f".{BUNDLE}.abc.tmp").write_text("partial build")
        (self.source / ".ascnet-copy-1.tmp").write_text("partial copy")
        self.stage()
        self.assertEqual([], sorted(p.name for p in self.bundles.iterdir()))
        self.assertEqual(sorted([BUNDLE, BUNDLE + ".index-sha1"]), sorted(p.name for p in self.source.iterdir()))
        result = self.sh(install_bundle_script(PACKAGE, BUNDLE))
        self.assertEqual(1, result.returncode)
        self.assertIn(modctl.MISSING_BUILD, result.stderr)
        self.assertEqual("original", self.target.read_text())

    def test_missing_or_empty_build_is_refused(self):
        self.stage()
        for content in (None, ""):
            with self.subTest(content=content):
                if content is not None:
                    self.build(content)
                result = self.sh(install_bundle_script(PACKAGE, BUNDLE))
                self.assertEqual(1, result.returncode)
                self.assertIn(modctl.MISSING_BUILD, result.stderr)
                self.assertEqual("original", self.target.read_text())

    def test_missing_game_file_and_detector_have_their_own_messages(self):
        self.stage()
        self.build()
        self.detector.unlink()
        result = self.sh(install_bundle_script(PACKAGE, BUNDLE))
        self.assertIn(modctl.MISSING_DETECTOR, result.stderr)
        self.target.unlink()
        for script in (install_bundle_script(PACKAGE, BUNDLE), stage_bundle_script(PACKAGE, BUNDLE)):
            result = self.sh(script)
            self.assertEqual(1, result.returncode)
            self.assertIn(modctl.MISSING_GAME_FILE, result.stderr)

    def test_low_storage_stops_before_anything_is_written(self):
        self.stage()
        self.build()
        tight = "stat() { if [ \"$1\" = -f ]; then echo '10 4096'; else command stat \"$@\"; fi; }; "
        result = self.sh(install_bundle_script(PACKAGE, BUNDLE), tight)
        self.assertEqual(28, result.returncode)
        self.assertRegex(result.stderr, r"No space left for MODs: free up at least [0-9]+ MB of storage and try again\.")
        self.assertEqual("original", self.target.read_text())
        self.assertEqual([], self.leftovers())
        result = self.sh(remove_bundle_script(PACKAGE, BUNDLE), tight)
        self.assertEqual(28, result.returncode)
        (self.bundles / BUNDLE).unlink()
        result = self.sh(stage_bundle_script(PACKAGE, BUNDLE), tight)
        self.assertEqual(28, result.returncode)
        self.assertIn("No space left for MODs", result.stderr)
        self.assertFalse((self.source / (BUNDLE + ".index-sha1")).exists())

    def test_free_space_is_counted_without_overflow_and_unknown_space_does_not_block(self):
        self.stage()
        self.build()
        for answer in ("999999999 4096", "4000000000 512", "268000000 4096", "60000000 512", "", "unknown output"):
            with self.subTest(answer=answer):
                plenty = f"stat() {{ if [ \"$1\" = -f ]; then echo '{answer}'; else command stat \"$@\"; fi; }}; "
                result = self.sh(install_bundle_script(PACKAGE, BUNDLE), plenty)
                self.assertEqual(0, result.returncode, result.stderr)

    def test_free_space_boundary(self):
        self.stage()
        self.build()
        # modded (1 KiB counted) + 2 x original (1 KiB each) + 64 MiB margin = 65539 KiB.
        for blocks, size, code in (("16385", "4096", 0), ("16384", "4096", 28), ("131078", "512", 0), ("131077", "512", 28)):
            with self.subTest(blocks=blocks, size=size):
                answer = f"stat() {{ if [ \"$1\" = -f ]; then echo '{blocks} {size}'; else command stat \"$@\"; fi; }}; "
                self.target.write_text("original")
                result = self.sh(install_bundle_script(PACKAGE, BUNDLE), answer)
                self.assertEqual(code, result.returncode, result.stderr)
                self.assertEqual("original" if code else "modded", self.target.read_text())
                if code:
                    self.assertIn("free up at least 1 MB", result.stderr)

    def test_failed_copy_leaves_no_partial_file_and_the_game_file_untouched(self):
        self.stage()
        self.build()
        full = 'cp() { case "$*" in *ascnet-tmp*) printf partial > "$3"; echo "cp: No space left on device" >&2; return 1;; esac; command cp "$@"; }; '
        result = self.sh(install_bundle_script(PACKAGE, BUNDLE), full)
        self.assertNotEqual(0, result.returncode)
        self.assertEqual("original", self.target.read_text())
        self.assertEqual([], self.leftovers())

    def test_short_copy_is_caught_before_it_can_replace_the_game_file(self):
        self.stage()
        self.build()
        short = 'cp() { case "$*" in *ascnet-tmp*) printf mod > "$3"; return 0;; esac; command cp "$@"; }; '
        result = self.sh(install_bundle_script(PACKAGE, BUNDLE), short)
        self.assertEqual(1, result.returncode)
        self.assertIn(modctl.COPY_FAILED, result.stderr)
        self.assertEqual("original", self.target.read_text())
        self.assertEqual([], self.leftovers())

    def test_rerun_after_a_kill_cleans_every_temporary_file(self):
        self.stage()
        self.build()
        for name in (BUNDLE + ".ascnet-tmp", BUNDLE + ".ascnet-rollback.tmp", ".ascnet-copy-0f.tmp", BUNDLE + ".ascnet-backup.meta.0f.tmp"):
            (self.matrix / name).write_text("partial")
        result = self.sh(install_bundle_script(PACKAGE, BUNDLE))
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual("modded", self.target.read_text())
        self.assertEqual([], self.leftovers())
        for name in (BUNDLE + ".ascnet-tmp", ".ascnet-copy-0f.tmp"):
            (self.matrix / name).write_text("partial")
        result = self.sh(remove_bundle_script(PACKAGE, BUNDLE))
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual("original", self.target.read_text())
        self.assertEqual([], self.leftovers())

    def test_restore_without_any_applied_mod_succeeds(self):
        result = self.sh(remove_bundle_script(PACKAGE, BUNDLE))
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual("original", self.target.read_text())

    def test_restore_without_a_usable_backup_says_what_to_do(self):
        self.target.write_text("modded")
        result = self.sh(remove_bundle_script(PACKAGE, BUNDLE))
        self.assertEqual(1, result.returncode)
        self.assertEqual(modctl.RESTORE_FAILED, result.stderr.strip().splitlines()[-1])
        self.assertEqual("modded", self.target.read_text())


    def preserved(self, number):
        return self.matrix / f"{BUNDLE}.ascnet-rollback.ascnet-preserved.{number}"

    def test_repeated_kills_at_the_end_of_an_install_do_not_pile_up_copies(self):
        self.stage()
        self.build()
        result = self.sh(install_bundle_script(PACKAGE, BUNDLE))
        self.assertEqual(0, result.returncode, result.stderr)
        # Two earlier kills each kept a full copy; a third one left its rollback copy behind.
        for number in (0, 1):
            self.preserved(number).write_text("an older MOD build")
        (self.matrix / (BUNDLE + ".ascnet-rollback")).write_text("the previous MOD build")
        self.build("modded again")
        result = self.sh(install_bundle_script(PACKAGE, BUNDLE))
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual("modded again", self.target.read_text())
        self.assertEqual([], self.leftovers())
        self.assertEqual("original", (self.matrix / (BUNDLE + ".ascnet-backup")).read_text())
        self.assertEqual(3, result.stderr.count("CRADLE_DIAG prune removed"))
        self.assertIn("ascnet-preserved.2 (22 bytes)", result.stderr)

    def test_restore_also_drops_copies_once_the_original_is_safe(self):
        self.stage()
        self.build()
        self.assertEqual(0, self.sh(install_bundle_script(PACKAGE, BUNDLE)).returncode)
        self.preserved(0).write_text("an older MOD build")
        result = self.sh(remove_bundle_script(PACKAGE, BUNDLE))
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual("original", self.target.read_text())
        self.assertEqual([], self.leftovers())

    def test_a_preserved_copy_that_may_be_the_only_original_stays(self):
        self.target.write_text("modded")
        self.preserved(0).write_text("original")
        result = self.sh(remove_bundle_script(PACKAGE, BUNDLE))
        self.assertEqual(1, result.returncode)
        self.assertEqual(modctl.RESTORE_FAILED, result.stderr.strip().splitlines()[-1])
        self.assertEqual("original", self.preserved(0).read_text())
        self.assertIn("prune kept", result.stderr)

    def test_pruning_runs_before_the_space_check_and_never_fails_the_operation(self):
        for script in (install_bundle_script(PACKAGE, BUNDLE), remove_bundle_script(PACKAGE, BUNDLE)):
            self.assertLess(script.index("--prune-preserved"), script.index("mod_space $(("))
            self.assertIn("--prune-preserved '" + str(self.matrix) + "' '" + BUNDLE + "' || true", script)
        self.stage()
        self.build()
        self.detector.write_text(FAKE_DETECTOR.replace("case \"$1\" in", "case \"$1\" in\n--prune-preserved) echo 'moddetect: broken' >&2; exit 1 ;;", 1))
        self.preserved(0).write_text("an older MOD build")
        result = self.sh(install_bundle_script(PACKAGE, BUNDLE))
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual("modded", self.target.read_text())
        self.assertTrue(self.preserved(0).exists())


# The detector stand-in for a game folder whose Lua bundle is only inside the game app: the absent marker stands for the
# backup, and an original is copied out of the app's files (a "SHA-1 check": only the content "original" passes).
FAKE_PACKAGED_DETECTOR = """#!/bin/sh
set -eu
action=$1; root=${2:-}; name=${3:-}; file=$root/$name; marker=$file.ascnet-absent
case "$action" in
--entry-size) echo 8 ;;
--mark-absent) if [ -n "${APPEAR:-}" ]; then printf original > "$file"; fi
    if [ -e "$file" ]; then echo 'moddetect: the game folder already has it' >&2; exit 1; fi
    printf 'cradle-absent 1\\n' > "$marker" ;;
--record) if [ -n "${FAIL_RECORD:-}" ]; then echo 'moddetect: record failed' >&2; exit 1; fi ;;
--prepare-backup) if [ -e "$marker" ] && [ ! -f "$file.ascnet-backup" ]; then :; elif [ ! -f "$file.ascnet-backup" ]; then cp "$file" "$file.ascnet-backup"; fi ;;
--restore-backup) if [ -e "$marker" ] && [ ! -f "$file.ascnet-backup" ]; then
        if [ -e "$file" ] && [ "$(cat "$file")" != original ]; then rm -f "$file"; fi; rm -f "$marker"
    elif [ -f "$file.ascnet-backup" ]; then mv "$file.ascnet-backup" "$file"
    elif [ "$(cat "$file")" != original ]; then echo 'moddetect: backup does not match current index' >&2; exit 1; fi ;;
--stage-original) destination=$4; shift 4
    echo "CRADLE_DIAG stage-original apks: $*" >&2
    if [ -f "$file" ] && [ "$(cat "$file")" = original ]; then cp "$file" "$destination"; exit 0; fi
    if [ -f "$file.ascnet-backup" ]; then cp "$file.ascnet-backup" "$destination"; exit 0; fi
    [ "$#" -gt 0 ] || { echo 'moddetect: the original Lua file is inside the game app, but the game app files could not be read' >&2; exit 1; }
    for apk; do
        if unzip -p "$apk" "assets/resource/matrix/$name" > "$destination.part" 2>/dev/null && [ "$(cat "$destination.part")" = original ]; then
            mv "$destination.part" "$destination"; exit 0; fi
    done
    rm -f "$destination.part"
    echo 'moddetect: the copy of the Lua file inside the game app does not match the game index' >&2; exit 1 ;;
--prune-preserved) if [ -e "$marker" ]; then for copy in "$file.ascnet-rollback.ascnet-preserved."*; do rm -f "$copy"; done; fi ;;
esac
"""


class InPackageRouteTests(unittest.TestCase):
    """The game folder has no Lua bundle (the game app holds it): the original comes out of the app, the MOD build goes where
    the folder had no file, and restoring removes it again."""

    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        self.matrix = self.root / "matrix"
        self.matrix.mkdir()
        self.target = self.matrix / BUNDLE
        self.marker = self.matrix / (BUNDLE + ".ascnet-absent")
        (self.matrix / "index").write_text("index v1")
        self.source = self.root / "source"
        self.bundles = self.root / "bundles"
        self.source.mkdir()
        self.bundles.mkdir()
        self.detector = self.root / "detector"
        self.detector.write_text(FAKE_PACKAGED_DETECTOR)
        self.detector.chmod(0o755)
        self.apk = self.root / "app" / "base.apk"
        self.apk.parent.mkdir()
        self.write_apk("original")
        tools = self.root / "bin"
        tools.mkdir()
        (tools / "pm").write_text(f"#!/bin/sh\n[ \"$1 $2\" = 'path {PACKAGE}' ] || exit 1\nprintf 'package:{self.apk}\\n'\n")
        (tools / "pm").chmod(0o755)
        self.env = dict(os.environ, PATH=f"{tools}:{os.environ.get('PATH', '/usr/bin:/bin')}")
        for patcher in (patch.object(modctl, "bundle_target", return_value=str(self.target)),
                        patch.object(modctl, "SOURCE_STAGING", str(self.source)),
                        patch.object(modctl, "BUNDLE_STAGING", str(self.bundles)),
                        patch.object(modctl, "DETECTOR_EXECUTABLE", str(self.detector))):
            patcher.start()
            self.addCleanup(patcher.stop)

    def write_apk(self, content):
        import zipfile
        with zipfile.ZipFile(self.apk, "w", zipfile.ZIP_DEFLATED) as archive:
            archive.writestr(f"assets/resource/matrix/{BUNDLE}", content)

    def sh(self, script, prefix="", **env):
        return subprocess.run(["sh", "-c", prefix + script], capture_output=True, text=True, env=dict(self.env, **env))

    def ok(self, script, **env):
        result = self.sh(script, **env)
        self.assertEqual(0, result.returncode, result.stderr)
        return result

    def build(self, content="modded"):
        (self.bundles / BUNDLE).write_text(content)

    def leftovers(self):
        return sorted(p.name for p in self.matrix.iterdir() if p.name not in (BUNDLE, "index", BUNDLE + ".ascnet-absent"))

    def test_stage_from_the_app_install_and_restore_round_trip(self):
        result = self.ok(stage_bundle_script(PACKAGE, BUNDLE, in_package=True))
        self.assertEqual("original", (self.source / BUNDLE).read_text())
        self.assertEqual(hashlib.sha1(b"index v1").hexdigest() + "\n", (self.source / (BUNDLE + ".index-sha1")).read_text())
        self.assertIn(f"stage-original apks: {self.apk}", result.stderr)
        self.build()
        result = self.ok(install_bundle_script(PACKAGE, BUNDLE, in_package=True))
        self.assertIn("absent marker", result.stdout)
        self.assertEqual("modded", self.target.read_text())
        self.assertTrue(self.marker.exists())
        self.assertFalse((self.matrix / (BUNDLE + ".ascnet-backup")).exists())
        self.assertEqual([], self.leftovers())
        # The next apply finds the MOD build in the folder (a plain name): the original still comes out of the app.
        (self.matrix / (BUNDLE + ".ascnet-rollback.ascnet-preserved.0")).write_text("an older MOD build")
        result = self.ok(stage_bundle_script(PACKAGE, BUNDLE))
        self.assertIn(f"stage-original apks: {self.apk}", result.stderr)
        self.assertEqual("original", (self.source / BUNDLE).read_text())
        self.build("modded again")
        self.ok(install_bundle_script(PACKAGE, BUNDLE))
        self.assertEqual("modded again", self.target.read_text())
        self.assertTrue(self.marker.exists())
        self.assertEqual([], self.leftovers())
        # Restoring removes the installed file and the marker: the folder is as the game left it.
        self.ok(remove_bundle_script(PACKAGE, BUNDLE))
        self.assertEqual(["index"], sorted(p.name for p in self.matrix.iterdir()))
        # A restore when nothing is installed and the detector says the original is only in the app: nothing to do.
        result = self.ok(remove_bundle_script(PACKAGE, BUNDLE, in_package=True))
        self.assertIn("no MOD installed", result.stdout)
        self.assertEqual(["index"], sorted(p.name for p in self.matrix.iterdir()))

    def test_a_copy_in_the_app_that_does_not_match_is_refused(self):
        self.write_apk("tampered")
        result = self.sh(stage_bundle_script(PACKAGE, BUNDLE, in_package=True))
        self.assertEqual(1, result.returncode)
        self.assertIn("does not match the game index", result.stderr)
        self.assertEqual([], sorted(p.name for p in self.source.iterdir()))
        self.assertEqual(["index"], sorted(p.name for p in self.matrix.iterdir()))

    def test_without_the_flag_a_missing_game_file_is_still_refused(self):
        self.build()
        for script in (stage_bundle_script(PACKAGE, BUNDLE), install_bundle_script(PACKAGE, BUNDLE)):
            result = self.sh(script)
            self.assertEqual(1, result.returncode)
            self.assertIn(modctl.MISSING_GAME_FILE, result.stderr)
        self.assertEqual(["index"], sorted(p.name for p in self.matrix.iterdir()))

    def test_unreadable_game_app_files_have_their_own_message(self):
        (self.root / "bin" / "pm").write_text("#!/bin/sh\nexit 1\n")
        result = self.sh(stage_bundle_script(PACKAGE, BUNDLE, in_package=True))
        self.assertEqual(1, result.returncode)
        self.assertIn("the game app files could not be read", result.stderr)
        self.assertNotIn("Lua bundle is only inside the game app", result.stderr)

    def test_a_failed_install_takes_the_marker_and_the_file_back(self):
        self.ok(stage_bundle_script(PACKAGE, BUNDLE, in_package=True))
        self.build()
        result = self.sh(install_bundle_script(PACKAGE, BUNDLE, in_package=True), FAIL_RECORD="1")
        self.assertEqual(1, result.returncode)
        self.assertEqual(["index"], sorted(p.name for p in self.matrix.iterdir()))

    def test_an_install_killed_before_its_file_was_moved_in_is_recovered(self):
        self.ok(stage_bundle_script(PACKAGE, BUNDLE, in_package=True))
        self.build()
        # Killed after the marker was written: the marker, the temporary copy and a marker's temporary file are left.
        self.marker.write_text("cradle-absent 1\n")
        (self.matrix / (BUNDLE + ".ascnet-tmp")).write_text("partial")
        (self.matrix / (BUNDLE + ".ascnet-absent.1234.tmp")).write_text("partial marker")
        restored = self.root / "restored"
        shutil_copy = ["cp", "-R", str(self.matrix), str(restored)]
        subprocess.run(shutil_copy, check=True)
        # Restoring drops all of it.
        self.ok(remove_bundle_script(PACKAGE, BUNDLE, in_package=True))
        self.assertEqual(["index"], sorted(p.name for p in self.matrix.iterdir()))
        # Applying again over the same leftovers installs normally.
        for item in restored.iterdir():
            (self.matrix / item.name).write_bytes(item.read_bytes())
        self.ok(install_bundle_script(PACKAGE, BUNDLE, in_package=True))
        self.assertEqual("modded", self.target.read_text())
        self.assertEqual([], self.leftovers())
        self.assertTrue(self.marker.exists())

    def test_low_storage_stops_before_the_marker_is_written(self):
        self.ok(stage_bundle_script(PACKAGE, BUNDLE, in_package=True))
        self.build()
        tight = "stat() { if [ \"$1\" = -f ]; then echo '10 4096'; else command stat \"$@\"; fi; }; "
        for script in (install_bundle_script(PACKAGE, BUNDLE, in_package=True), stage_bundle_script(PACKAGE, BUNDLE, in_package=True)):
            result = self.sh(script, tight)
            self.assertEqual(28, result.returncode, result.stderr)
            self.assertRegex(result.stderr, r"No space left for MODs: free up at least [0-9]+ MB")
        self.assertEqual(["index"], sorted(p.name for p in self.matrix.iterdir()))

    def test_a_refused_marker_leaves_a_file_that_appeared_meanwhile(self):
        self.ok(stage_bundle_script(PACKAGE, BUNDLE, in_package=True))
        self.build()
        # The game put its file there after the install looked: --mark-absent refuses, and that file must stay.
        result = self.sh(install_bundle_script(PACKAGE, BUNDLE, in_package=True), APPEAR="1")
        self.assertEqual(1, result.returncode)
        self.assertEqual("original", self.target.read_text())
        self.assertFalse(self.marker.exists())
        self.assertEqual([], self.leftovers())

    def test_an_in_package_remove_never_puts_a_preload_original_in(self):
        partner = Mock()
        argv = ["modctl", "--rish", "rish", "--verified", "remove", "--package", PACKAGE, "--bundle", BUNDLE, "--in-package"]
        with patch.object(modctl, "connected_client", return_value=partner), \
                patch.object(modctl, "preload_mod_source", return_value=(Path("/preload") / BUNDLE, "a" * 40)) as preload, \
                patch.object(modctl, "stage_preload_mod_source") as staged, patch.object(sys, "argv", argv), \
                contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(0, modctl.main())
        preload.assert_not_called()
        staged.assert_not_called()
        script = partner.run.call_args[0][0]
        self.assertEqual(remove_bundle_script(PACKAGE, BUNDLE, in_package=True), script)

    def test_the_in_package_answer_is_parsed_only_when_allowed(self):
        self.assertEqual((BUNDLE, True), modctl.detected(f"CRADLE_DIAG x\nin-package {BUNDLE}\n", allow_in_package=True))
        self.assertEqual((BUNDLE, False), modctl.detected(f"{BUNDLE}\n", allow_in_package=True))
        with self.assertRaises(ValueError):
            detected_bundle(f"in-package {BUNDLE}\n")
        for output in (f"in-package {BUNDLE}\n{BUNDLE}\n", "in-package ../x.uab\n", f"in-package  {BUNDLE} extra\n"):
            with self.subTest(output=output), self.assertRaises(ValueError):
                modctl.detected(output, allow_in_package=True)
        script = detector_script(PACKAGE, "a" * 64, allow_in_package=True)
        self.assertIn("' --allow-in-package '/sdcard/Android/data/", script)
        self.assertNotIn("--allow-in-package", detector_script(PACKAGE, "a" * 64))

    def test_apply_mods_passes_the_in_package_answer_through(self):
        setup = (Path(__file__).parents[1] / "setup.sh").read_text()
        body = setup[setup.index("apply_mods() {"):setup.index("prune_releases() {")]
        self.assertIn("discover --plain --allow-in-package --package", body)
        self.assertLess(body.index("bundle=${bundle#in-package }"), body.index("[[ $bundle =~ ^[A-Za-z0-9_-]"))
        for command in ("remove --package \"$package\" --bundle \"$bundle\" \"${in_package[@]}\"",
                        "stage --package \"$package\" --bundle \"$bundle\" \"${in_package[@]}\"",
                        "\"${classic_install[@]}\" \"${in_package[@]}\""):
            self.assertIn(command, body)


class LegacyLuaFolderTests(unittest.TestCase):
    def test_second_install_never_takes_the_mod_for_the_original(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            staging = root / "staging"
            staging.mkdir()
            (staging / "a.lua").write_text("mod")
            game = root / "Matrix"
            with patch.object(modctl, "STAGING", str(staging)), patch.object(modctl, "target_root", return_value=str(game)):
                for _ in range(2):
                    result = subprocess.run(["sh", "-c", install_script(PACKAGE)], capture_output=True, text=True)
                    self.assertEqual(0, result.returncode, result.stderr)
                self.assertEqual("mod", (game / "a.lua").read_text())
                self.assertFalse(Path(str(game) + ".ascnet-backup").exists())
                result = subprocess.run(["sh", "-c", remove_script(PACKAGE)], capture_output=True, text=True)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertFalse(game.exists())
                self.assertEqual(["staging"], sorted(p.name for p in root.iterdir()))

    def test_original_folder_comes_back_after_repeated_installs(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            staging = root / "staging"
            staging.mkdir()
            (staging / "a.lua").write_text("mod")
            game = root / "Matrix"
            game.mkdir()
            (game / "a.lua").write_text("original")
            with patch.object(modctl, "STAGING", str(staging)), patch.object(modctl, "target_root", return_value=str(game)):
                for _ in range(2):
                    subprocess.run(["sh", "-c", install_script(PACKAGE)], check=True)
                subprocess.run(["sh", "-c", remove_script(PACKAGE)], check=True)
            self.assertEqual("original", (game / "a.lua").read_text())


class StopAndShizukuTests(unittest.TestCase):
    def test_stop_waits_for_a_slow_game_and_asks_again(self):
        with tempfile.TemporaryDirectory() as directory:
            count = Path(directory) / "count"
            count.write_text("0")
            fakes = (f"pidof() {{ n=$(cat '{count}'); echo $((n + 1)) > '{count}'; [ \"$n\" -lt 35 ]; }}; "
                     f"am() {{ echo \"$*\" >> '{directory}/am'; }}; sleep() {{ :; }}; ")
            result = subprocess.run(["sh", "-c", fakes + stop_package_script(PACKAGE)], capture_output=True, text=True)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertEqual(2, len((Path(directory) / "am").read_text().splitlines()))
            count.write_text("-1000")
            result = subprocess.run(["sh", "-c", fakes + stop_package_script(PACKAGE)], capture_output=True, text=True)
            self.assertEqual(20, result.returncode)
            self.assertIn("Close PGR before changing MODs.", result.stderr)

    def test_shizuku_refusal_before_the_command_started_is_retried_once(self):
        marker = "__ASCNET_EXIT_" + "a" * 32 + "__:"
        refused = subprocess.CompletedProcess([], 1, "", "Server is not running\n")
        done = subprocess.CompletedProcess([], 0, "ok\n" + marker + "0\n", "")
        client = RishClient("rish")
        with patch("modctl.secrets.token_hex", return_value="a" * 32), \
             patch.object(RishClient, "_invoke", side_effect=[refused, done]) as invoke, \
             patch.object(RishClient, "connect") as connect:
            self.assertEqual("ok", client.run("install", verify_exit=True))
        self.assertEqual(1, connect.call_count)
        self.assertEqual(2, invoke.call_count)

    def test_shizuku_gone_mid_command_names_shizuku_and_does_not_repeat_the_command(self):
        lost = subprocess.CompletedProcess([], 1, "partial output\n", "binder died\n")
        client = RishClient("rish")
        with patch.object(RishClient, "_invoke", return_value=lost) as invoke, \
             patch.object(RishClient, "connect", side_effect=ShizukuUnavailable("Shizuku is not running; open Shizuku and start it")):
            with self.assertRaisesRegex(ShizukuUnavailable, "Shizuku is not running"):
                client.run("install", verify_exit=True)
        self.assertEqual(1, invoke.call_count)
        with patch.object(RishClient, "_invoke", return_value=lost) as invoke, patch.object(RishClient, "connect"), \
             contextlib.redirect_stderr(io.StringIO()):
            with self.assertRaisesRegex(RuntimeError, "rish exit 1"):
                client.run("install", verify_exit=True)
        self.assertEqual(1, invoke.call_count)

    def test_script_failure_reason_reaches_the_error(self):
        marker = "__ASCNET_EXIT_" + "a" * 32 + "__:"
        failed = subprocess.CompletedProcess([], 0, marker + "28\n", "detail\n" + modctl.NO_SPACE.format(12) + "\n")
        with patch("modctl.secrets.token_hex", return_value="a" * 32), patch.object(RishClient, "_invoke", return_value=failed), \
             contextlib.redirect_stderr(io.StringIO()):
            with self.assertRaises(RuntimeError) as raised:
                RishClient("rish").run("install", verify_exit=True)
        self.assertEqual(modctl.NO_SPACE.format(12) + " (rish command failed with exit 28)", str(raised.exception))

    def test_preload_stage_checks_space_discards_the_old_build_and_records_the_index(self):
        matrix = "b" * 40
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            official = root / "preload" / BUNDLE
            official.parent.mkdir()
            official.write_bytes(b"official")
            staging = root / "source"
            partner = Mock()
            with patch.object(modctl, "SOURCE_STAGING", str(staging)):
                with patch("modctl.shutil.disk_usage", return_value=Mock(free=1024)):
                    with self.assertRaisesRegex(RuntimeError, "No space left for MODs"):
                        modctl.stage_preload_mod_source(partner, PACKAGE, official, matrix)
                self.assertIn(f"/bundles/{BUNDLE}'", partner.run.call_args[0][0])
                self.assertFalse((staging / BUNDLE).exists())
                staged = modctl.stage_preload_mod_source(partner, PACKAGE, official, matrix)
                self.assertEqual(b"official", Path(staged).read_bytes())
                self.assertEqual(matrix + "\n", (staging / (BUNDLE + ".index-sha1")).read_text())
                self.assertEqual(sorted([BUNDLE, BUNDLE + ".index-sha1"]), sorted(p.name for p in staging.iterdir()))
                with self.assertRaises(ValueError):
                    modctl.stage_preload_mod_source(partner, PACKAGE, official, "not-a-sha")

    def test_damaged_classic_lobby_copy_is_removed_and_rebuilt(self):
        partner = Mock()
        partner.run.side_effect = [modctl.CLASSIC_MATRIX, "", RuntimeError("stop here")]
        with patch.dict(os.environ, {"CRADLE_CLIENT_SETUP": ""}):
            with self.assertRaisesRegex(RuntimeError, "launcher runtime"):
                modctl.prepare_classic_lobby(partner, modctl.CLASSIC_PACKAGE)
        status = partner.run.call_args_list[1][0][0]
        self.assertIn("else rm -rf", status)
        self.assertIn("/.classic-lobby-*", status)



class RealDeviceRouteTests(unittest.TestCase):
    """The plain apply path as a phone runs it: rish's own notices, root-run Shizuku, and the diagnostics in the logs."""

    setUp = ModFailureRouteTests.setUp
    sh = ModFailureRouteTests.sh
    stage = ModFailureRouteTests.stage
    build = ModFailureRouteTests.build
    leftovers = ModFailureRouteTests.leftovers

    def test_rish_runs_through_android_shell_without_input_or_termux_preload(self):
        client = RishClient("/data/data/com.termux/files/usr/var/rish/rish")
        with patch("modctl.os.path.isfile", side_effect=lambda path: path == modctl.SYSTEM_SHELL), \
             patch.dict(os.environ, {"LD_PRELOAD": "/data/data/com.termux/files/usr/lib/libtermux-exec.so",
                                     "RISH_PRESERVE_ENV": "1"}), \
             patch("modctl.subprocess.run") as run:
            run.return_value.returncode = 0
            run.return_value.stdout = "ok\n"
            run.return_value.stderr = ""
            self.assertEqual("ok", client.run("id"))
        args, kwargs = run.call_args
        self.assertEqual([modctl.SYSTEM_SHELL, client.executable, "-c", "id"], args[0])
        self.assertIs(subprocess.DEVNULL, kwargs["stdin"])
        self.assertNotIn("LD_PRELOAD", kwargs["env"])
        self.assertEqual("0", kwargs["env"]["RISH_PRESERVE_ENV"])
        self.assertEqual("com.termux", kwargs["env"]["RISH_APPLICATION_ID"])

    def test_writable_dex_is_made_read_only_before_rish_runs(self):
        folder = self.root / "rish"
        folder.mkdir()
        dex = folder / "rish_shizuku.dex"
        dex.write_bytes(b"dex")
        dex.chmod(0o600)
        RishClient(str(folder / "rish"))
        self.assertEqual(0o400, dex.stat().st_mode & 0o777)

    def test_rish_refusing_its_dex_is_reported_as_incomplete_files_not_shizuku(self):
        self.assertEqual("rish cannot run: rish_shizuku.dex is missing",
                         modctl.shizuku_reason("Cannot find /x/rish_shizuku.dex, please check the tutorial in Shizuku app"))
        self.assertEqual("rish cannot run: rish_shizuku.dex is writable",
                         modctl.shizuku_reason("On Android 14+, app_process cannot load writable dex.\nCannot remove the write permission of x."))
        self.assertEqual("Shizuku is not running; open Shizuku and start it", modctl.shizuku_reason("Server is not running"))

    def test_sha1_is_found_after_a_notice_rish_printed_first(self):
        sha = "7e5a9a41ff89fb348c6af6b6fb2b98e98fee3159"
        self.assertEqual(sha, modctl.device_sha1(f"On Android 14+, app_process cannot load writable dex.\n{sha}  /sdcard/index\n"))
        self.assertIsNone(modctl.device_sha1("sha1sum: /sdcard/index: No such file or directory"))

    def test_device_diagnostics_go_to_the_log_not_into_the_result(self):
        marker = "__ASCNET_EXIT_" + "a" * 32 + "__:"
        log = io.StringIO()
        with patch("modctl.secrets.token_hex", return_value="a" * 32), patch("modctl.subprocess.run") as run, \
             patch.dict(os.environ, {"CRADLE_MODCTL_TRACE": "1"}), contextlib.redirect_stderr(log):
            run.return_value.returncode = 0
            run.return_value.stdout = "CRADLE_DIAG discover: shell uid 2000\ne6b53fac297abd1a.uab\n" + marker + "0\n"
            run.return_value.stderr = "CRADLE_DIAG note on stderr\n"
            output = RishClient("rish").run("ignored", verify_exit=True, label="discover")
        self.assertEqual("e6b53fac297abd1a.uab", output)
        lines = log.getvalue().splitlines()
        trace = r"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{3}[^ ]* \[[A-Za-z0-9._:/-]+\] "
        self.assertTrue(lines and all(re.match(trace, line) for line in lines), lines)
        self.assertTrue(any("[modctl/device] discover: shell uid 2000" in line for line in lines), lines)
        self.assertTrue(any("[modctl/rish] discover: rish exit 0" in line for line in lines), lines)

    def test_no_trace_lines_outside_a_logged_command(self):
        log = io.StringIO()
        with patch.dict(os.environ, {"CRADLE_MODCTL_TRACE": "0"}), contextlib.redirect_stderr(log):
            modctl.trace("rish", "hidden")
        self.assertEqual("", log.getvalue())

    def test_install_keeps_working_when_cp_cannot_keep_the_owner(self):
        # toybox cp -p run as root fails where the owner cannot be kept (shared storage): the rollback copy goes without it.
        self.stage()
        self.build()
        fake_cp = 'cp() { if [ "$1" = -p ]; then echo "cp: chown: Operation not permitted" >&2; return 1; fi; command cp "$@"; }; '
        result = self.sh(install_bundle_script(PACKAGE, BUNDLE), prefix=fake_cp)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual("modded", self.target.read_text())
        self.assertEqual([], self.leftovers())

    def test_install_names_a_file_the_game_could_not_read(self):
        self.stage()
        self.build()
        fake_stat = 'stat() { if [ "$1" = -c ] && [ "$2" = %a ]; then echo 660; else command stat "$@"; fi; }; '
        result = self.sh(install_bundle_script(PACKAGE, BUNDLE), prefix=fake_stat)
        self.assertEqual(1, result.returncode)
        self.assertIn(modctl.UNREADABLE + " (mode 660)", result.stderr)
        self.assertEqual("original", self.target.read_text())

    def test_scripts_print_one_diagnostic_line_per_step(self):
        self.assertIn(modctl.DIAG + "discover:", detector_script(PACKAGE, "0" * 64))
        self.assertIn(modctl.DIAG + "stage:", stage_bundle_script(PACKAGE, BUNDLE))
        self.assertEqual(2, install_bundle_script(PACKAGE, BUNDLE).count(modctl.DIAG + "install:"))
        result = self.sh(modctl.shell_diag("step", str(self.target), str(self.root / "missing")))
        self.assertEqual(0, result.returncode)
        self.assertRegex(result.stdout, r"^CRADLE_DIAG step: shell uid [0-9]+ .*" + str(self.target) + r"=[0-9]+:[0-9]+/[0-7]+/8 .*missing=absent")

    def test_discover_names_a_scan_that_outlasts_rish_and_bounds_the_detector(self):
        client = Mock()
        client.run.side_effect = RuntimeError("rish timed out after 900s; stdout: ''; stderr: ''")
        with self.assertRaises(RuntimeError) as raised:
            modctl.discover_bundle(client, "script")
        # Not "rish timed out", which the launcher reads as Shizuku not running.
        self.assertEqual(modctl.SCAN_TIMEOUT, str(raised.exception))
        self.assertNotIn("rish", str(raised.exception))
        self.assertIn("apply MODs again", str(raised.exception))
        script = detector_script(PACKAGE, "0" * 64)
        self.assertIn(f"CRADLE_DETECT_BUDGET={modctl.DETECT_BUDGET} '", script)
        self.assertLess(modctl.DETECT_BUDGET + 120, modctl.DISCOVER_TIMEOUT)

    def missing_index(self, package: str, *, data: dict | None = None, pm: str | None = None, ls: str | None = None) -> str:
        """Runs the detector script for `package` against a fake shared storage with no index for it: `data` names the other
        builds that have one; `pm` and `ls` replace those commands. Returns the detector's reason."""
        with tempfile.TemporaryDirectory() as directory:
            storage = Path(directory) / "data"
            for build in data or ():
                matrix = storage / build / "files" / "document" / "matrix"
                matrix.mkdir(parents=True)
                (matrix / "index").write_bytes(b"index")
            tools = Path(directory) / "bin"
            tools.mkdir()
            for name, body in (("pm", pm), ("ls", ls)):
                if body is not None:
                    (tools / name).write_text("#!/bin/sh\n" + body)
                    (tools / name).chmod(0o755)
            script = detector_script(package, "0" * 64).replace("/sdcard/Android/data/", f"{storage}/")
            env = dict(os.environ, PATH=f"{tools}:{os.environ.get('PATH', '/usr/bin:/bin')}")
            result = subprocess.run(["sh", "-c", script], capture_output=True, text=True, check=False, env=env)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertIn(modctl.DIAG + "discover: ", result.stdout)
            with self.assertRaises(RuntimeError) as raised:
                detected_bundle(result.stdout)
            return str(raised.exception)

    def test_a_missing_index_says_where_the_game_data_is(self):
        jp, play_jp, en = "com.kurogame.punishing.grayraven.jp", "com.herogame.gplay.punishing.grayraven.jp", "com.kurogame.punishing.grayraven.en"
        self.assertIn(modctl.NO_INDEX, self.missing_index(jp))
        # Another build of the same region holds the data: name it.
        reason = self.missing_index(jp, data={play_jp, en})
        self.assertIn(modctl.NO_INDEX_OTHER_COPY + ": " + play_jp, reason)
        # Only another region's game has data.
        self.assertIn(modctl.NO_INDEX_OTHER_REGION + ": " + en, self.missing_index(jp, data={en}))
        # The game is installed for another Android user (work profile, second space, app clone), which this shell cannot see.
        users = ("if [ \"$1 $2\" = 'list users' ]; then printf 'Users:\\n\\tUserInfo{0:Owner:c13} running\\n"
                 "\\tUserInfo{999:XSpace:801010}\\n'; exit 0; fi\n"
                 f"if [ \"$1 $2 $3 $4\" = 'path --user 999 {jp}' ]; then echo package:/data/app/x/base.apk; exit 0; fi\nexit 1\n")
        reason = self.missing_index(jp, data={en}, pm=users)
        self.assertIn(modctl.NO_INDEX_OTHER_USER + " (user 999)", reason)
        # Every one of them still starts with the reason the launcher already knows (nothing changed in the game).
        for text in (modctl.NO_INDEX_OTHER_COPY, modctl.NO_INDEX_OTHER_USER, modctl.NO_INDEX_OTHER_REGION):
            self.assertTrue(text.startswith("game resource index is missing; "), text)
        self.assertTrue(all(modctl.PACKAGE.fullmatch(build) for build in modctl.GAME_BUILDS))
        self.assertEqual(24, len(set(modctl.GAME_BUILDS)))

    def test_a_refused_game_folder_is_not_called_a_missing_download(self):
        reason = self.missing_index(PACKAGE, ls="echo \"ls: $3: Permission denied\" >&2; exit 1\n")
        self.assertIn(modctl.NO_INDEX_ACCESS, reason)
        self.assertNotIn("finish the game download", reason)

    def test_discover_allows_a_slow_first_scan(self):
        client = Mock()
        client.run.return_value = "e6b53fac297abd1a.uab"
        self.assertEqual("e6b53fac297abd1a.uab", modctl.discover_bundle(client, "script"))
        self.assertGreaterEqual(client.run.call_args.kwargs["timeout"], 900)
# A rish that behaves like Shizuku: the command runs on the phone's side, in a session of its own that the local rish client
# does not reach (stopping the client, as a timeout does, leaves it running as the shell user), and its output comes back
# through pipes. DEVICE_SH is the shell the phone runs it with (Android's sh is mksh).
SHIZUKU_LIKE_RISH = r"""#!/bin/sh
if [ "$2" = id ]; then echo "uid=2000(shell)"; exit 0; fi
pipes=$(mktemp -d)
mkfifo "$pipes/out" "$pipes/err"
setsid "$DEVICE_SH" -c "$2" > "$pipes/out" 2> "$pipes/err" &
remote=$!
cat "$pipes/err" >&2 &
err_reader=$!
cat "$pipes/out"
wait "$remote"; status=$?
wait "$err_reader" || true
rm -rf "$pipes"
exit $status
"""


@unittest.skipUnless(shutil.which("setsid") and shutil.which("mkfifo") and Path("/proc/self/fd").is_dir(),
                     "needs setsid, mkfifo and /proc")
class DeviceGuardTests(unittest.TestCase):
    """A command Shizuku runs outlives a rish timeout; the next one must not run over what it left running."""

    SHELLS = [name for name in ("mksh", "dash", "bash") if shutil.which(name)]

    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.root = Path(self.directory.name)
        self.rish = self.root / "rish"
        self.rish.write_text(SHIZUKU_LIKE_RISH)
        self.rish.chmod(0o755)
        self.log = self.root / "log"
        self.leftover = self.root / "leftover"
        patcher = patch.object(modctl, "DEVICE_RUN_DIR", str(self.root / "device"))
        patcher.start()
        self.addCleanup(patcher.stop)
        self.addCleanup(self.directory.cleanup)
        self.addCleanup(self.stop_leftover)

    def stop_leftover(self):
        try:
            os.kill(int(self.leftover.read_text()), 9)
        except (OSError, ValueError):
            pass

    def client(self, shell):
        os.environ["DEVICE_SH"] = shutil.which(shell)
        self.addCleanup(os.environ.pop, "DEVICE_SH", None)
        return RishClient(str(self.rish))

    def time_out(self, client, seconds):
        """A step that outlives rish's limit: it logs 'start', keeps running, then logs 'first-end'."""
        script = (f"echo start >> '{self.log}'; sleep {seconds} & echo $! > '{self.leftover}'; wait; "
                  f"echo first-end >> '{self.log}'")
        with contextlib.redirect_stderr(io.StringIO()), self.assertRaisesRegex(RuntimeError, "rish timed out"):
            client.run(script, verify_exit=True, timeout=0.5)
        self.assertEqual(["start"], self.log.read_text().split())

    def test_the_next_command_waits_for_what_a_timed_out_one_left_running(self):
        for shell in self.SHELLS:
            with self.subTest(shell=shell):
                self.log.unlink(missing_ok=True)
                client = self.client(shell)
                self.time_out(client, 2)
                began = time.monotonic()
                with contextlib.redirect_stderr(io.StringIO()):
                    self.assertEqual("second", client.run(f"echo second >> '{self.log}'; echo second", verify_exit=True,
                                                          timeout=30))
                self.assertEqual(["start", "first-end", "second"], self.log.read_text().split())
                self.assertLess(time.monotonic() - began, 10)

    def test_a_leftover_that_outlasts_the_wait_refuses_the_next_command_with_a_reason(self):
        for shell in self.SHELLS:
            with self.subTest(shell=shell):
                self.log.unlink(missing_ok=True)
                client = self.client(shell)
                self.time_out(client, 6)
                began = time.monotonic()
                with contextlib.redirect_stderr(io.StringIO()), self.assertRaises(RuntimeError) as refused:
                    client.run(f"echo second >> '{self.log}'", verify_exit=True, timeout=3)
                self.assertEqual(f"{modctl.DEVICE_BUSY} (rish command failed with exit {modctl.DEVICE_BUSY_STATUS})",
                                 str(refused.exception))
                self.assertLess(time.monotonic() - began, 3)
                self.assertEqual(["start"], self.log.read_text().split())
                # The earlier step is left to finish: it is never stopped half-way.
                os.kill(int(self.leftover.read_text()), 0)
                self.stop_leftover()
                for _ in range(100):
                    if "first-end" in self.log.read_text():
                        break
                    time.sleep(0.05)
                self.assertEqual(["start", "first-end"], self.log.read_text().split())
                time.sleep(0.3)

    def test_a_hung_leftover_is_stopped_and_the_next_command_runs(self):
        for shell in self.SHELLS:
            with self.subTest(shell=shell), patch.object(modctl, "DEVICE_HUNG_SECONDS", 1):
                self.log.unlink(missing_ok=True)
                client = self.client(shell)
                self.time_out(client, 60)
                with contextlib.redirect_stderr(io.StringIO()):
                    self.assertEqual("second", client.run(f"echo second >> '{self.log}'; echo second", verify_exit=True,
                                                          timeout=30))
                self.assertEqual(["start", "second"], self.log.read_text().split())
                pid = int(self.leftover.read_text())
                for _ in range(20):
                    try:
                        os.kill(pid, 0)
                    except OSError:
                        break
                    stat = Path(f"/proc/{pid}/stat")
                    if stat.exists() and stat.read_text().split(") ", 1)[1].startswith("Z "):
                        break
                    time.sleep(0.1)
                else:
                    self.fail("the timed-out device command is still running")

    def test_a_read_only_command_does_not_wait(self):
        client = self.client(self.SHELLS[0])
        self.time_out(client, 6)
        with contextlib.redirect_stderr(io.StringIO()):
            self.assertEqual("log", client.run("echo log", verify_exit=True, timeout=30, exclusive=False))
        self.assertEqual(["start"], self.log.read_text().split())

    def test_the_launcher_says_to_wait_for_the_refusal(self):
        hints = (Path(__file__).parents[1] / "launcher/app/src/main/java/jp/cradle/link/ErrorHints.java").read_text()
        self.assertIn('detail.contains("still running on the phone")) return R.string.err_mod_busy;', hints)
        self.assertIn("still running on the phone", modctl.DEVICE_BUSY)

    def test_a_phone_without_the_guard_folder_still_runs_the_command(self):
        (self.root / "device").write_text("not a folder")
        client = self.client(self.SHELLS[0])
        with contextlib.redirect_stderr(io.StringIO()):
            self.assertEqual("ran", client.run("echo ran", verify_exit=True, timeout=30))


if __name__ == "__main__":
    unittest.main()
