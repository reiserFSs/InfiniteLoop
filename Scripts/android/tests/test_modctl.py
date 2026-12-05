import os
import subprocess
import sys
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).parents[1] / "runtime"))

from modctl import (
    RishClient,
    bundle_target,
    install_bundle_script,
    install_script,
    logcat_script,
    probe_script,
    remove_bundle_script,
    remove_script,
    detected_bundle,
    detector_script,
    stage_bundle_script,
    target_root,
)


class ModControlTests(unittest.TestCase):
    def test_logcat_follows_the_game_process_or_filters_by_package(self):
        script = logcat_script("com.kurogame.punishing.grayraven.en")
        self.assertIn('pidof com.kurogame.punishing.grayraven.en', script)
        self.assertIn('--pid="$pid"', script)
        self.assertIn("Game process not found", script)
        self.assertIn('logcat -d', script)

    def test_target_root_supports_five_regions(self):
        packages = (
            "com.kurogame.punishing.grayraven.en",
            "com.herogame.gplay.punishing.grayraven.jp",
            "com.kurogame.punishing.grayraven.tw",
            "com.kurogame.punishing.grayraven.kr",
            "com.kurogame.haru.kuro",
        )
        for package_name in packages:
            self.assertEqual(
                target_root(package_name),
                f"/sdcard/Android/data/{package_name}/files/Lua/Matrix",
            )

    def test_target_root_rejects_unknown_package(self):
        with self.assertRaises(ValueError):
            target_root("example.invalid")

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

    def test_store_builds_of_every_region_are_supported(self):
        for package in (
            "com.kurogame.gplay.punishing.grayraven.en",
            "com.kurogame.gplay.punishing.grayraven.jp",
            "com.kurogame.gplay.punishing.grayraven.tw",
            "com.kurogame.gplay.punishing.grayraven.kr",
            "com.kurogame.haru.hero",
        ):
            with self.subTest(package=package):
                self.assertEqual(f"/sdcard/Android/data/{package}/files/Lua/Matrix", target_root(package))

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
            "",
        ):
            with self.subTest(package=package):
                with self.assertRaises(ValueError):
                    target_root(package)

    def test_detector_covers_each_region(self):
        for package in ("com.kurogame.punishing.grayraven.en", "com.herogame.gplay.punishing.grayraven.jp", "com.kurogame.punishing.grayraven.tw", "com.kurogame.punishing.grayraven.kr", "com.kurogame.haru.kuro"):
            with self.subTest(package=package):
                self.assertIn(f"/Android/data/{package}/files/document/matrix", detector_script(package, "a" * 64))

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

    def test_install_validates_temporary_bundle_before_rename(self):
        script = install_bundle_script("com.herogame.gplay.punishing.grayraven.jp", "e6b53fac297abd1a.uab")
        self.assertIn("--verify", script)
        self.assertIn(".ascnet-tmp", script)
        self.assertIn(".ascnet-rollback", script)
        self.assertIn("code=\\$?", script)
        self.assertIn("mv -f", script)
        self.assertLess(script.index("--verify"), script.rindex("mv "))

    def test_remove_restores_backup_with_one_atomic_rename(self):
        script = remove_bundle_script("com.herogame.gplay.punishing.grayraven.jp", "e6b53fac297abd1a.uab")
        self.assertNotIn("rm -f '/sdcard/Android/data", script)
        self.assertIn("--restore-backup", script)


if __name__ == "__main__":
    unittest.main()
