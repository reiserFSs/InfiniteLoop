import re
import unittest
from pathlib import Path

ANDROID = Path(__file__).parents[1]
LAUNCHER = ANDROID / "launcher/app/src/main"
CLIENT = re.compile(r"com\.(?:kurogame|herogame)\.(?:gplay\.)?(?:punishing\.grayraven\.(?:en|jp|tw|kr)|haru\.(?:kuro|hero))")


def known_builds():
    java = (LAUNCHER / "java/jp/cradle/link/ClientPackages.java").read_text(encoding="utf-8")
    block = re.search(r"KNOWN_BUILDS = \{(.*?)\};", java, re.S).group(1)
    return set(re.findall(r'"([^"]+)"', block))


class KnownBuildsTests(unittest.TestCase):
    def test_every_known_build_is_declared_in_the_manifest_queries(self):
        manifest = (LAUNCHER / "AndroidManifest.xml").read_text(encoding="utf-8")
        queried = {name for name in re.findall(r'<package android:name="([^"]+)"', manifest) if name.startswith("com.") and name != "com.termux"}
        self.assertEqual(known_builds(), queried, "Android 11+ hides undeclared apps: keep KNOWN_BUILDS and <queries> in step")

    def test_every_known_build_is_accepted_by_the_client_patterns(self):
        for build in known_builds():
            with self.subTest(build=build):
                self.assertRegex(build, CLIENT)
                self.assertRegex((ANDROID / "relay.py").read_text(encoding="utf-8"), r"kurogame\|herogame")

    def test_the_confirmed_google_play_en_build_is_known(self):
        self.assertIn("com.kurogame.gplay.punishing.grayraven.en", known_builds())


if __name__ == "__main__":
    unittest.main()
