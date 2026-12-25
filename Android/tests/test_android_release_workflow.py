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

    def test_device_candidate_can_be_built_without_publishing(self):
        trigger = self.workflow.get("on", self.workflow.get(True))
        option = trigger["workflow_dispatch"]["inputs"]["prepare_only"]
        self.assertEqual("boolean", option["type"])
        self.assertFalse(option["default"])
        steps = self.workflow["jobs"]["release"]["steps"]
        upload = next(step for step in steps if step.get("with", {}).get("name") == "android-release-candidate")
        self.assertIn("inputs.prepare_only", upload["if"])
        self.assertEqual(9, len(upload["with"]["path"].splitlines()))
        publish = self.workflow["jobs"]["publish"]
        self.assertIn("!inputs.prepare_only", publish["if"])
        for name in ("Create the release", "Verify the release is what the updater expects"):
            self.assertFalse(any(step.get("name") == name for step in steps), f"{name} belongs to the publish job")
            step = next(step for step in publish["steps"] if step.get("name") == name)
            self.assertIn("!inputs.prepare_only", step["if"])

    def test_publish_gets_exactly_the_signed_files(self):
        steps = self.workflow["jobs"]["release"]["steps"]
        keep = next(step for step in steps if step.get("with", {}).get("name") == "android-release-files")
        candidate = next(step for step in steps if step.get("with", {}).get("name") == "android-release-candidate")
        self.assertIn("!inputs.prepare_only", keep["if"])
        self.assertEqual(candidate["with"]["path"], keep["with"]["path"])
        publish = self.workflow["jobs"]["publish"]["steps"]
        download = next(step for step in publish if "download-artifact" in step.get("uses", ""))
        self.assertEqual({"name": "android-release-files", "path": "dist"}, download["with"])
        names = [step.get("name") for step in publish]
        self.assertLess(names.index("Check the files are the ones the release job signed"), names.index("Create the release"))

    def test_it_is_a_manual_dispatch_with_a_version_input(self):
        trigger = self.workflow.get("on", self.workflow.get(True))
        self.assertIn("version", trigger["workflow_dispatch"]["inputs"])

    def test_rolling_publisher_checks_default_branch_workflow_runs(self):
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
        self.assertEqual({"actions": "read", "contents": "write"}, publish["permissions"])
        self.assertIn("github.event.repository.default_branch", publish["if"])
        download = next(step for step in publish["steps"] if "download-artifact" in step.get("uses", ""))
        self.assertEqual("android-server-${{ github.sha }}", download["with"]["name"])
        self.assertEqual('python3 Android/publish-server.py "dist/$GITHUB_SHA"', publish["steps"][-1]["run"])

    def test_rolling_server_builds_only_when_the_server_sources_changed(self):
        workflow = yaml.safe_load((WORKFLOW.parent / "android-server.yml").read_text(encoding="utf-8"))
        trigger = workflow.get("on", workflow.get(True))
        paths = trigger["push"]["paths"]
        self.assertFalse([path for path in paths if "tests/" in path or path.startswith("Docs")])
        self.assertIn("!AscNet*/**/*.md", paths)
        self.assertEqual("boolean", trigger["workflow_dispatch"]["inputs"]["force"]["type"])
        plan = workflow["jobs"]["plan"]
        self.assertEqual({"contents": "read"}, plan["permissions"])
        self.assertIn("github.event_name == 'workflow_dispatch'", plan["if"])
        self.assertIn("server_source.py", plan["steps"][-1]["run"])
        build = workflow["jobs"]["build"]
        self.assertEqual({"plan", "p2p"}, set(build["needs"]))
        self.assertEqual("needs.plan.outputs.build == 'true'", build["if"])
        record = next(step for step in build["steps"] if step.get("name") == "Record the server sources")
        package = next(step for step in build["steps"] if step.get("name") == "Package Android server")
        self.assertLess(build["steps"].index(record), build["steps"].index(package))
        self.assertIn("source:$source", package["run"])
        self.assertEqual({"build", "p2p-tests", "packaging-tests"}, set(workflow["jobs"]["publish"]["needs"]))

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
        for name in ("Infinite-Loop-Server.zip", "Infinite-Loop-Setup.zip", "Infinite-Loop-Runtime.zip", "Infinite-Loop-Runtime.id", "Infinite-Loop-Server.parts"):
            with self.subTest(name=name):
                self.assertIn(f"dist/{name}", self.text)
                self.assertIn(name, self.text.split("gh release create")[0])
                self.assertIn(name, self.text.split("gh release create")[1].split("gh release create")[-1])

    def test_only_this_fork_marks_the_release_latest(self):
        self.assertIn("--notes \"$notes\" --latest=false", self.text)

    def test_only_the_publish_job_can_write_and_signing_runs_on_windows(self):
        self.assertEqual({"contents": "read"}, self.workflow["permissions"])
        job = self.workflow["jobs"]["release"]
        self.assertEqual({"contents": "read"}, job["permissions"])
        self.assertEqual("windows-latest", job["runs-on"])
        self.assertEqual({"contents": "write"}, self.workflow["jobs"]["publish"]["permissions"])
        writers = {name for name, job in self.workflow["jobs"].items() if "write" in str(job.get("permissions", {}))}
        self.assertEqual({"publish"}, writers)
        self.assertNotIn("secrets.", yaml.safe_dump(self.workflow["jobs"]["publish"]))

    def test_all_four_signing_secrets_are_required_and_the_keystore_is_deleted(self):
        for secret in ("ASCNET_KEYSTORE_BASE64", "ASCNET_KEYSTORE_PASSWORD", "ASCNET_KEY_PASSWORD"):
            self.assertIn(f"secrets.{secret}", self.text)
        self.assertIn("vars.ASCNET_KEY_ALIAS", self.text)
        self.assertNotIn("secrets.ASCNET_KEY_ALIAS", self.text)
        self.assertIn("Remove-Item -Force -ErrorAction SilentlyContinue $keystore", self.text)
        self.assertNotRegex(self.text, r"echo[^\n]*\$\{?KEYSTORE|echo[^\n]*PASSWORD")

    def test_the_version_check_reads_the_same_field_as_gradle(self):
        gradle = GRADLE.read_text(encoding="utf-8")
        self.assertRegex(gradle, r'(?m)^\s*versionName = "(?:[A-Za-z]{1,16})?[0-9]{1,6}(?:\.[0-9]{1,6}){0,3}(?:-[0-9]{1,6}|-[A-Za-z]{1,16}(?:[.-]?[0-9]{1,6})?)?"$', "build.gradle.kts must keep versionName on its own line")
        sed = re.search(r"sed -n '([^']+)' Android/launcher/app/build.gradle.kts", self.text).group(1)
        self.assertEqual("s/^ *versionName = \"\\(.*\\)\"$/\\1/p", sed)

    def test_the_updater_points_at_the_repository_that_publishes(self):
        self.assertEqual("${{ github.repository }}", self.workflow["env"]["ORG_GRADLE_PROJECT_updateRepository"])

    def test_runtime_cache_tracks_native_build_inputs(self):
        steps = self.workflow["jobs"]["arm-runtime"]["steps"]
        cache = next(step for step in steps if step.get("id") == "cache-arm-runtime")
        for path in ("Android/moddetect/Cargo.toml", "Android/moddetect/Cargo.lock", "Android/ci/build-runtime.sh"):
            self.assertIn(f"'{path}'", cache["with"]["key"])

    def test_online_play_is_built_apart_from_the_runtime_phones_keep(self):
        # Rebuilding the runtime changes its id, and then every phone downloads all of it again.
        jobs = self.workflow["jobs"]
        runtime = next(step for step in jobs["arm-runtime"]["steps"] if step.get("id") == "cache-arm-runtime")
        self.assertNotIn("AscNet.P2P", runtime["with"]["key"])
        cache = next(step for step in jobs["p2p-runtime"]["steps"] if step.get("id") == "cache-p2p")
        for path in ("Android/ci/build-p2p.sh", "AscNet.P2P/**"):
            self.assertIn(f"'{path}'", cache["with"]["key"])
        pack = (ROOT / "Android/pack.ps1").read_text(encoding="utf-8")
        parts = re.search(r"\$runtimeParts = @\((.*)\)", pack).group(1)
        self.assertNotIn("p2p", parts)
        self.assertIn("ascnet-p2p-aarch64", pack)

    def test_release_uses_shared_android_tests_in_parallel_with_runtime_build(self):
        jobs = self.workflow["jobs"]
        self.assertEqual("./.github/workflows/android-ci.yml", jobs["tests"]["uses"])
        self.assertEqual("check", jobs["tests"]["needs"])
        self.assertEqual("check", jobs["arm-runtime"]["needs"])
        self.assertNotIn("if", jobs["tests"])
        # Signing runs beside the tests; publishing waits for the signed files and for the tests.
        self.assertEqual({"check", "arm-runtime", "p2p-runtime"}, set(jobs["release"]["needs"]))
        self.assertEqual({"check", "release", "tests", "p2p-tests"}, set(jobs["publish"]["needs"]))
        self.assertIn("needs.check.outputs.should_release == 'true'", jobs["publish"]["if"])

        ci = yaml.safe_load((WORKFLOW.parent / "android-ci.yml").read_text(encoding="utf-8"))
        ci_trigger = ci.get("on", ci.get(True))
        release_trigger = self.workflow.get("on", self.workflow.get(True))
        self.assertIn("workflow_call", ci_trigger)
        self.assertNotIn("push", ci_trigger)
        self.assertEqual(ci_trigger["pull_request"]["paths"], release_trigger["push"]["paths"])
        self.assertEqual({"jvm", "apk", "python", "rust"}, set(ci["jobs"]))
        checkout = next(step for step in ci["jobs"]["python"]["steps"] if step.get("uses", "").startswith("actions/checkout@"))
        self.assertEqual(0, checkout["with"]["fetch-depth"])

    def test_packaging_uses_the_pinned_gradle_distribution(self):
        gradle = (ROOT / "Android/gradle.ps1").read_text(encoding="utf-8")
        self.assertIn("$version = '8.10.2'", gradle)
        self.assertRegex(gradle, r"\$expectedHash = '[0-9a-f]{64}'")


if __name__ == "__main__":
    unittest.main()
