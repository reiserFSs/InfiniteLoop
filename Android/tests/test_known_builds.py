import ast
import re
import subprocess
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
        self.assertRegex((ANDROID / "relay.py").read_text(encoding="utf-8"), r"kurogame\|herogame")
        for build in known_builds():
            with self.subTest(build=build):
                self.assertRegex(build, CLIENT)

    def test_known_builds_use_the_same_region_for_sdk_and_gate(self):
        assignments = ast.parse((ANDROID / "relay.py").read_text()).body
        packages = next(ast.literal_eval(node.value) for node in assignments
                        if isinstance(node, ast.Assign) and any(
                            isinstance(name, ast.Name) and name.id == "SDK_PACKAGES" for name in node.targets))
        setup = (ANDROID / "setup.sh").read_text()
        case = re.search(r'    case "\$package" in(.*?)    esac', setup.split('apply_mods() {', 1)[1], re.S).group()
        for package in known_builds():
            region = "cn" if ".haru." in package else package.rsplit(".", 1)[1]
            with self.subTest(package=package):
                result = subprocess.run(["bash", "-c", 'package=$1; ' + case + '\nprintf %s "$gate_region"', "_", package],
                                        capture_output=True, text=True, check=True)
                self.assertEqual(region, result.stdout)
                self.assertEqual(("cn", "and") if region == "cn" else ("global", "android"), packages.get(package))

    def test_the_confirmed_google_play_en_build_is_known(self):
        self.assertIn("com.kurogame.gplay.punishing.grayraven.en", known_builds())


if __name__ == "__main__":
    unittest.main()
