import re
import unittest
from pathlib import Path

ANDROID = Path(__file__).resolve().parents[1]
JAVA = ANDROID / "launcher/app/src/main/java/jp/cradle/link/ProgressSteps.java"

# Phases of the commands that are not the server install; the launcher does not show them as install progress.
OTHER_COMMANDS = {
    "Starting MongoDB", "MongoDB online", "Starting relay", "Relay online", "Starting AscNet", "AscNet online",
    "Detecting client Lua bundle", "Staging original Lua bundle", "Building selected MODs", "Installing selected MODs",
}
# Printed again inside other phases, so it must not move the install rows.
INSIDE_OTHER_PHASES = {"Checking network"}


def method_body(source: str, name: str) -> str:
    start = source.index(f"static int {name}(" if name == "installPhase" else f"static int {name}(")
    return source[start:source.index("\n    }\n", start)]


class InstallProgressPhaseTests(unittest.TestCase):
    def setUp(self):
        self.setup_phases = set(re.findall(r"phase '([^']+)'", (ANDROID / "setup.sh").read_text(encoding="utf-8")))
        self.java = JAVA.read_text(encoding="utf-8")
        self.install_phases = self.setup_phases - OTHER_COMMANDS

    def test_every_install_phase_has_a_translation(self):
        translated = method_body(self.java, "stringFor")
        for name in sorted(self.install_phases):
            self.assertIn(f'"{name}"', translated, f"{name!r} is printed by setup.sh but has no translation")

    def test_every_install_phase_moves_a_row_or_is_known_not_to(self):
        rows = method_body(self.java, "installPhase")
        for name in sorted(self.install_phases - INSIDE_OTHER_PHASES):
            self.assertIn(f'"{name}"', rows, f"{name!r} is printed by setup.sh but does not map to an install row")
        for name in INSIDE_OTHER_PHASES:
            self.assertNotIn(f'"{name}"', rows)

    def test_the_launcher_knows_no_install_phase_that_setup_does_not_print(self):
        rows = set(re.findall(r'case "([^"]+)"', method_body(self.java, "installPhase")))
        self.assertLessEqual(rows, self.setup_phases)


if __name__ == "__main__":
    unittest.main()
