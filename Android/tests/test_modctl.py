import contextlib
import io
import json
import os
import subprocess
import sys
import tempfile
import unittest
import time
from pathlib import Path
from unittest.mock import patch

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


class ModControlTests(unittest.TestCase):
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

    def test_sdk_processes_and_recent_files_are_collected(self):
        package = "com.kurogame.punishing.grayraven.en"
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary) / "files"
            logs = root / "PGR" / "log"
            logs.mkdir(parents=True)
            for i in range(10):
                path = logs / f"file {i}.log"
                path.write_text(f"file-{i}\n", encoding="utf-8")
                os.utime(path, (1000 + i, 1000 + i))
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
        self.assertEqual("rish command failed with exit 20", json.loads(lines[1])["error"])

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
             patch.object(modctl.RishClient, "run", lambda self, script, verify_exit=False: calls.append(("run", script, verify_exit)) or ""), \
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
        self.assertLess(script.index("sha256sum '"), script.index("chmod 0755"))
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
            for verified, expected in ((True, ["sh -c"]), (False, ["id", "sh -c"])):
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

    def test_install_validates_temporary_bundle_before_rename(self):
        script = install_bundle_script("com.herogame.gplay.punishing.grayraven.jp", "e6b53fac297abd1a.uab")
        self.assertIn("--verify", script)
        self.assertIn(".ascnet-tmp", script)
        self.assertIn(".ascnet-rollback", script)
        self.assertIn("code=\\$?", script)
        self.assertIn("mv -f", script)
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
            with patch.object(modctl, "BUNDLE_STAGING", str(staging)), patch.object(modctl, "DETECTOR_EXECUTABLE", str(detector)), patch.object(modctl, "bundle_target", return_value=str(target)):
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
            with patch.object(modctl, "BUNDLE_STAGING", str(staging)), patch.object(modctl, "DETECTOR_EXECUTABLE", str(detector)), patch.object(modctl, "bundle_target", return_value=str(target)):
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
            with patch.object(modctl, "BUNDLE_STAGING", str(staging)), patch.object(modctl, "DETECTOR_EXECUTABLE", str(detector)), patch.object(modctl, "bundle_target", return_value=str(target)):
                result = subprocess.run(["sh", "-c", install_bundle_script(package, bundle)], capture_output=True, text=True)
            self.assertNotEqual(0, result.returncode)
            self.assertEqual("previous", target.read_text())
            self.assertFalse((root / (bundle + ".ascnet-rollback")).exists())


if __name__ == "__main__":
    unittest.main()
