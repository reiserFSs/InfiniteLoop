"""The launcher APK keeps its dex compressed and does not ship native libraries."""

import re
import unittest
from pathlib import Path

LAUNCHER = Path(__file__).resolve().parents[1] / "launcher"
GRADLE = LAUNCHER / "app" / "build.gradle.kts"
SOURCES = LAUNCHER / "app" / "src"


def packaging_block(text):
    match = re.search(r"(?m)^    packaging \{\n(.*?)^    \}\n", text, re.S)
    return match.group(1) if match else ""


class LauncherApkSizeTest(unittest.TestCase):
    def setUp(self):
        self.gradle = GRADLE.read_text(encoding="utf-8")
        self.packaging = packaging_block(self.gradle)

    def test_dex_is_compressed(self):
        # minSdk 29 would otherwise store classes.dex uncompressed: most of the APK's download size.
        self.assertRegex(self.packaging, r"dex \{\s*useLegacyPackaging = true\s*\}")

    def test_assets_are_read_as_streams(self):
        # A compressed asset cannot be opened as a file descriptor: AssetManager.openFd and openNonAssetFd would fail.
        for path in sorted(SOURCES.rglob("*.java")):
            text = path.read_text(encoding="utf-8")
            with self.subTest(path=path.name):
                self.assertNotRegex(text, r"\.openFd\(|\.openNonAssetFd\(")

    def test_the_app_ships_no_native_libraries_of_its_own(self):
        # Legacy packaging would also compress real lib/ libraries and have them extracted on install: decide again first.
        self.assertEqual([], sorted(str(p) for p in SOURCES.rglob("jniLibs")))
        self.assertNotIn("jniLibs.srcDir", self.gradle)
        self.assertNotRegex(self.gradle, r"(?m)^\s*ndk \{")


if __name__ == "__main__":
    unittest.main()
