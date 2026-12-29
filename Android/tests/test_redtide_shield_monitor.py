import unittest
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]
SHIELD = ROOT / "Android/redtide/src/shield.cpp"


class RedTideShieldMonitorTests(unittest.TestCase):
    def test_shield_preserves_initialization_without_stopping_threads(self):
        source = SHIELD.read_text(encoding="utf-8")
        self.assertIn("skipped libanort signal registration call", source)
        self.assertIn("watch_thread", source)
        self.assertIn("hook_pcreate", source)


if __name__ == "__main__":
    unittest.main()
