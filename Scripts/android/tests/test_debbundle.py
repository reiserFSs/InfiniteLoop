import hashlib
import json
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import debbundle  # noqa: E402


def stanza(name, version, depends="", provides="", **extra):
    lines = [f"Package: {name}", f"Version: {version}", "Architecture: arm64"]
    if depends:
        lines.append(f"Depends: {depends}")
    if provides:
        lines.append(f"Provides: {provides}")
    lines += [f"{k}: {v}" for k, v in extra.items()]
    return "\n".join(lines)


class DebianVersionTests(unittest.TestCase):
    def test_ordering_follows_dpkg(self):
        compare = debbundle.compare_versions
        self.assertLess(compare("1.0~rc1", "1.0"), 0)
        self.assertLess(compare("1.0", "1.0+b1"), 0)
        self.assertLess(compare("1.9", "1.10"), 0)
        self.assertLess(compare("2.39-0ubuntu8", "2.39-0ubuntu8.1"), 0)
        self.assertGreater(compare("1:0.1", "9.9"), 0)
        self.assertEqual(0, compare("3.12.3-1", "3.12.3-1"))

    def test_constraints(self):
        self.assertTrue(debbundle.version_ok("2.39", ">=", "2.38"))
        self.assertFalse(debbundle.version_ok("2.37", ">=", "2.38"))
        self.assertTrue(debbundle.version_ok("1", None, None))


class ResolverTests(unittest.TestCase):
    def index(self, *stanzas):
        return debbundle.Index(debbundle.parse_packages("\n\n".join(stanzas), "http://x/"))

    def test_dependency_versions_preserve_comparison_operators(self):
        operators = ("<<", "<=", ">=", ">>", "=")
        for operator in operators:
            with self.subTest(operator=operator):
                self.assertEqual([[('x', operator, '2')]], debbundle.parse_depends(f"x ({operator} 2)"))

    def test_dependency_profiles_do_not_remove_version_constraints(self):
        self.assertEqual([[('x', '<<', '2'), ('y', '>=', '3')]],
                         debbundle.parse_depends("x (<< 2) <!nocheck> | y (>= 3)"))

    def test_dependencies_met_by_the_base_are_not_bundled(self):
        index = self.index(stanza("app", "1", "libc6 (>= 2.38), lib | other"), stanza("libc6", "2.39"), stanza("lib", "1"),
                           stanza("other", "1"))
        base = debbundle.State()
        base.add("libc6", "2.39", [])
        chosen = debbundle.resolve(index, ["app"], base)
        self.assertEqual({"app", "lib"}, set(chosen))

    def test_a_base_package_too_old_for_the_requirement_is_bundled_newer(self):
        index = self.index(stanza("app", "1", "libx (>= 2)"), stanza("libx", "1"), stanza("libx", "3"))
        base = debbundle.State()
        base.add("libx", "1", [])
        self.assertEqual("3", debbundle.resolve(index, ["app"], base)["libx"].version)

    def test_virtual_packages_resolve_to_a_provider(self):
        index = self.index(stanza("app", "1", "libcurl4"), stanza("libcurl4t64", "8", provides="libcurl4 (= 8)"))
        self.assertEqual({"app", "libcurl4t64"}, set(debbundle.resolve(index, ["app"], debbundle.State())))

    def test_constraints_can_reselect_an_already_chosen_package(self):
        index = self.index(stanza("app", "1", "libx (>= 1), helper"),
                           stanza("helper", "1", "libx (<< 2)"),
                           stanza("libx", "1"), stanza("libx", "2"))
        self.assertEqual("1", debbundle.resolve(index, ["app"], debbundle.State())["libx"].version)

    def test_an_unavailable_dependency_is_an_error(self):
        index = self.index(stanza("app", "1", "ghost (>= 1)"))
        with self.assertRaisesRegex(debbundle.BundleError, "nothing provides ghost"):
            debbundle.resolve(index, ["app"], debbundle.State())

    def test_pre_depends_are_followed(self):
        index = self.index(stanza("app", "1", **{"Pre-Depends": "first"}), stanza("first", "1"))
        self.assertEqual({"app", "first"}, set(debbundle.resolve(index, ["app"], debbundle.State())))


class CheckTests(unittest.TestCase):
    def make(self, depends="", tamper=False):
        out = Path(tempfile.mkdtemp())
        self.addCleanup(lambda: __import__("shutil").rmtree(out, ignore_errors=True))
        deb = out / "app_1_arm64.deb"
        deb.write_bytes(b"deb")
        server = out / "mongodb-org-server_7.0.1_arm64.deb"
        server.write_bytes(b"server")
        sha = hashlib.sha256(b"deb").hexdigest()
        manifest = {"base": [{"name": "libc6", "version": "2.39", "provides": []}],
                    "packages": [{"name": "app", "version": "1", "file": deb.name, "sha256": sha, "depends": depends, "provides": ""}],
                    "mongodb": {"file": server.name, "sha256": hashlib.sha256(b"server").hexdigest(), "version": "7.0.1"},
                    "roots": ["app"]}
        (out / "MANIFEST.json").write_text(json.dumps(manifest), encoding="utf-8")
        (out / "Packages").write_text("Package: app\nVersion: 1\n", encoding="utf-8")
        if tamper:
            deb.write_bytes(b"changed")
        return out

    def test_a_complete_set_passes(self):
        debbundle.check(self.make(depends="libc6 (>= 2.38)"))

    def test_an_unmet_dependency_fails(self):
        with self.assertRaisesRegex(debbundle.BundleError, "needs ghost"):
            debbundle.check(self.make(depends="ghost"))

    def test_a_modified_package_fails(self):
        with self.assertRaisesRegex(debbundle.BundleError, "does not match its hash"):
            debbundle.check(self.make(tamper=True))


if __name__ == "__main__":
    unittest.main()
