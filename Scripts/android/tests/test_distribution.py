import unittest
from pathlib import Path


ANDROID = Path(__file__).parents[1]


class DistributionTests(unittest.TestCase):
    def test_setup_installs_and_runs_modctl(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        self.assertIn('runtime/modctl.py', setup)
        self.assertIn('runtime/rish/rish_shizuku.dex', setup)
        self.assertIn('mod-probe)', setup)
        self.assertIn('mod-install)', setup)
        self.assertIn('mod-remove)', setup)

    def test_pack_includes_runtime(self):
        pack = (ANDROID / "pack.ps1").read_text(encoding="utf-8")
        self.assertIn("runtime", pack)


if __name__ == "__main__":
    unittest.main()
