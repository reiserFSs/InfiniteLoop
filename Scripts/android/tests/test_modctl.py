import os
import sys
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).parents[1] / "runtime"))

from modctl import RishClient, install_script, probe_script, remove_script, target_root


class ModControlTests(unittest.TestCase):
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

    def test_install_and_remove_use_one_generation_backup(self):
        package_name = "com.herogame.gplay.punishing.grayraven.jp"
        install = install_script(package_name)
        remove = remove_script(package_name)
        self.assertIn("/sdcard/Download/InfiniteLoop/mod-staging/Lua/Matrix", install)
        self.assertIn("Matrix.ascnet-backup", install)
        self.assertIn("Matrix.ascnet-backup", remove)
        self.assertIn("mv", remove)


if __name__ == "__main__":
    unittest.main()
