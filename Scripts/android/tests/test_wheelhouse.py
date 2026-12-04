import hashlib
import sys
import tempfile
import unittest
import zipfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import wheelhouse  # noqa: E402


def make_wheel(directory, name, version, tag="py3-none-any", requires=()):
    path = Path(directory) / f"{name}-{version}-{tag}.whl"
    metadata = f"Metadata-Version: 2.1\nName: {name}\nVersion: {version}\n" + "".join(f"Requires-Dist: {r}\n" for r in requires)
    with zipfile.ZipFile(path, "w") as bundle:
        bundle.writestr(f"{name}-{version}.dist-info/METADATA", metadata)
    return path


class WheelhouseTests(unittest.TestCase):
    def setUp(self):
        self.root = Path(tempfile.mkdtemp())
        self.addCleanup(lambda: __import__("shutil").rmtree(self.root, ignore_errors=True))
        self.pins = self.root / "pins.txt"

    def pin(self, *lines):
        self.pins.write_text("# pins\n" + "\n".join(lines) + "\n", encoding="utf-8")
        return wheelhouse.read_pins(self.pins)

    def test_lock_is_written_from_the_wheels_that_are_bundled(self):
        wheel = make_wheel(self.root, "demo_pkg", "1.0")
        pins = self.pin("demo-pkg==1.0")
        lock = self.root / "lock"
        wheelhouse.write_lock(pins, self.root, lock)
        digest = hashlib.sha256(wheel.read_bytes()).hexdigest()
        self.assertIn(f"demo-pkg==1.0 --hash=sha256:{digest}", lock.read_text(encoding="utf-8"))

    def test_missing_wrong_or_extra_wheels_fail(self):
        make_wheel(self.root, "demo", "1.0")
        make_wheel(self.root, "stray", "2.0")
        with self.assertRaisesRegex(wheelhouse.WheelhouseError, "not in the pins"):
            wheelhouse.write_lock(self.pin("demo==1.0"), self.root, self.root / "lock")
        with self.assertRaisesRegex(wheelhouse.WheelhouseError, "no wheel"):
            wheelhouse.write_lock(self.pin("demo==1.0", "stray==2.0", "absent==3.0"), self.root, self.root / "lock")
        with self.assertRaisesRegex(wheelhouse.WheelhouseError, "pinned 9.9"):
            wheelhouse.write_lock(self.pin("demo==9.9", "stray==2.0"), self.root, self.root / "lock")

    def test_a_dependency_missing_from_the_wheelhouse_fails_the_check(self):
        make_wheel(self.root, "app", "1", requires=["lib>=1"])
        with self.assertRaisesRegex(wheelhouse.WheelhouseError, "lib>=1, which is not in the wheelhouse"):
            wheelhouse.check_closure(self.root)
        make_wheel(self.root, "lib", "1")
        wheelhouse.check_closure(self.root)

    def test_dependency_markers_are_judged_for_linux_arm64_not_for_this_host(self):
        make_wheel(self.root, "app", "1", requires=['pydivert>=2; sys_platform == "win32"', 'cffi; platform_python_implementation != "PyPy"',
                                                    'extra-only; extra == "dev"'])
        make_wheel(self.root, "cffi", "1", tag="cp312-cp312-manylinux_2_17_aarch64")
        wheelhouse.check_closure(self.root)

    def test_a_dependency_at_a_version_the_requirement_forbids_fails(self):
        make_wheel(self.root, "app", "1", requires=["lib<2"])
        make_wheel(self.root, "lib", "2")
        with self.assertRaisesRegex(wheelhouse.WheelhouseError, "needs lib<2"):
            wheelhouse.check_closure(self.root)

    def test_pins_must_be_exact(self):
        self.pins.write_text("demo>=1\n", encoding="utf-8")
        with self.assertRaises(wheelhouse.WheelhouseError):
            wheelhouse.read_pins(self.pins)
        self.pins.write_text("demo==1\nDemo==2\n", encoding="utf-8")
        with self.assertRaisesRegex(wheelhouse.WheelhouseError, "twice"):
            wheelhouse.read_pins(self.pins)

    def test_repository_pins_are_exact_and_cover_the_unitypy_wheel(self):
        pins = wheelhouse.read_pins(Path(__file__).resolve().parents[1] / "runtime/requirements.txt")
        self.assertEqual(("UnityPy", "1.25.2"), pins["unitypy"])
        self.assertGreater(len(pins), 40)


if __name__ == "__main__":
    unittest.main()
