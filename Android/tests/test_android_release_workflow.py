import re
import unittest
from pathlib import Path

import yaml

ROOT = Path(__file__).parents[2]
WORKFLOW = ROOT / ".github/workflows/android-release.yml"
UPDATE_CHECKER = ROOT / "Android/launcher/app/src/main/java/jp/cradle/link/UpdateChecker.java"
GRADLE = ROOT / "Android/launcher/app/build.gradle.kts"


class AndroidReleaseWorkflowTests(unittest.TestCase):
    def setUp(self):
        self.text = WORKFLOW.read_text(encoding="utf-8")
        self.workflow = yaml.safe_load(self.text)

    def test_it_is_a_manual_dispatch_with_a_version_input(self):
        trigger = self.workflow.get("on", self.workflow.get(True))
        self.assertIn("version", trigger["workflow_dispatch"]["inputs"])

    def test_rolling_publisher_accepts_only_the_default_branch_tip_artifact(self):
        workflow = yaml.safe_load((WORKFLOW.parent / "android-server.yml").read_text(encoding="utf-8"))
        trigger = workflow.get("on", workflow.get(True))
        self.assertEqual(["main", "master"], trigger["push"]["branches"])
        self.assertIn("AscNet/**", trigger["push"]["paths"])
        self.assertIn("Resources/**", trigger["push"]["paths"])
        self.assertIn("workflow_dispatch", trigger)
        self.assertEqual({"contents": "read"}, workflow["permissions"])
        build = workflow["jobs"]["build"]
        self.assertEqual("ubuntu-24.04-arm", build["runs-on"])
        publish = workflow["jobs"]["publish"]
        self.assertEqual({"contents": "write"}, publish["permissions"])
        self.assertIn("github.event.repository.default_branch", publish["if"])
        download = next(step for step in publish["steps"] if "download-artifact" in step.get("uses", ""))
        self.assertEqual("android-server-${{ github.sha }}", download["with"]["name"])
        self.assertEqual('python3 Android/publish-server.py "dist/$GITHUB_SHA"', publish["steps"][-1]["run"])

    def test_the_tag_prefix_is_the_one_the_updater_looks_for(self):
        java = UPDATE_CHECKER.read_text(encoding="utf-8")
        prefix = re.search(r'TAG_PREFIX = "([^"]+)"', java).group(1)
        self.assertIn(f'"{prefix}$VERSION"', self.text)
        self.assertNotIn("android-v$VERSION", self.text.replace(f"{prefix}$VERSION", ""))

    def test_the_release_carries_the_assets_the_app_downloads(self):
        java = UPDATE_CHECKER.read_text(encoding="utf-8")
        for name in (re.search(r'APK = "([^"]+)"', java).group(1), re.search(r'SUMS = "([^"]+)"', java).group(1), "Infinite-Loop-Android.zip"):
            with self.subTest(name=name):
                self.assertIn(f"dist/{name}", self.text)

    def test_the_release_carries_the_split_archives_and_checks_them(self):
        for name in ("Infinite-Loop-Server.zip", "Infinite-Loop-Runtime.zip", "Infinite-Loop-Runtime.id"):
            with self.subTest(name=name):
                self.assertIn(f"dist/{name}", self.text)
                self.assertIn(name, self.text.split("gh release create")[0])
                self.assertIn(name, self.text.split("gh release create")[1].split("gh release create")[-1])

    def test_it_does_not_replace_the_latest_release(self):
        self.assertIn('--notes "$notes" --latest=false', self.text)

    def test_only_the_release_job_can_write_and_it_runs_on_windows(self):
        self.assertEqual({"contents": "read"}, self.workflow["permissions"])
        job = self.workflow["jobs"]["release"]
        self.assertEqual({"contents": "write"}, job["permissions"])
        self.assertEqual("windows-latest", job["runs-on"])

    def test_all_four_signing_secrets_are_required_and_the_keystore_is_deleted(self):
        for secret in ("ASCNET_KEYSTORE_BASE64", "ASCNET_KEYSTORE_PASSWORD", "ASCNET_KEY_PASSWORD"):
            self.assertIn(f"secrets.{secret}", self.text)
        self.assertIn("vars.ASCNET_KEY_ALIAS", self.text)
        self.assertNotIn("secrets.ASCNET_KEY_ALIAS", self.text)
        self.assertIn("Remove-Item -Force -ErrorAction SilentlyContinue $keystore", self.text)
        self.assertNotRegex(self.text, r"echo[^\n]*\$\{?KEYSTORE|echo[^\n]*PASSWORD")

    def test_the_version_check_reads_the_same_field_as_gradle(self):
        gradle = GRADLE.read_text(encoding="utf-8")
        self.assertRegex(gradle, r'(?m)^\s*versionName = "[0-9.]+"$', "build.gradle.kts must keep versionName on its own line")
        sed = re.search(r"sed -n '([^']+)' Android/launcher/app/build.gradle.kts", self.text).group(1)
        self.assertEqual("s/^ *versionName = \"\\(.*\\)\"$/\\1/p", sed)

    def test_the_updater_points_at_the_repository_that_publishes(self):
        self.assertEqual("${{ github.repository }}", self.workflow["env"]["ORG_GRADLE_PROJECT_updateRepository"])

    def test_runtime_cache_tracks_native_build_inputs(self):
        steps = self.workflow["jobs"]["arm-runtime"]["steps"]
        cache = next(step for step in steps if step.get("id") == "cache-arm-runtime")
        for path in ("Android/moddetect/Cargo.toml", "Android/moddetect/Cargo.lock", ".github/workflows/android-release.yml"):
            self.assertIn(f"'{path}'", cache["with"]["key"])

    def test_release_packaging_tests_can_read_previous_release_tags(self):
        steps = self.workflow["jobs"]["python-tests"]["steps"]
        checkout = next(step for step in steps if step.get("uses", "").startswith("actions/checkout@"))
        self.assertEqual(0, checkout["with"]["fetch-depth"])

    def test_release_job_runs_java_and_python_tests_before_packaging(self):
        job = self.workflow["jobs"]["release"]
        steps = job["steps"]
        names = [step.get("name", "") for step in steps]
        self.assertLess(names.index("Run Android Java tests"), names.index("Build, sign and package"))
        self.assertIn("python-tests", job["needs"])
        python_job = self.workflow["jobs"]["python-tests"]
        self.assertEqual("ubuntu-latest", python_job["runs-on"])
        self.assertTrue(any("python -m unittest discover -s Android/tests" in step.get("run", "") for step in python_job["steps"]))

    def test_packaging_uses_the_pinned_gradle_distribution(self):
        gradle = (ROOT / "Android/gradle.ps1").read_text(encoding="utf-8")
        self.assertIn("$version = '8.10.2'", gradle)
        self.assertRegex(gradle, r"\$expectedHash = '[0-9a-f]{64}'")


if __name__ == "__main__":
    unittest.main()
