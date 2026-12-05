import unittest
import os
import tempfile
from unittest.mock import patch
from pathlib import Path

from Scripts.pgr_gm_bundle import _transform_lz4, _write_verified, apply_diff, build, build_preload_runtime, selected_mod_ids
from Scripts.pgr_bundles import _untransform_lz4, payload


MODS = Path(__file__).parents[3] / "Mods"


class GmBundleTests(unittest.TestCase):
    @unittest.skipUnless(os.environ.get("PGR_TEST_BUNDLE"), "requires original PGR bundle")
    def test_build_all_four_selections_from_original(self):
        import UnityPy

        with tempfile.TemporaryDirectory(dir=os.environ.get("PGR_TEST_TEMP")) as directory:
            for gm in (False, True):
                for lua in (False, True):
                    with self.subTest(gm=gm, lua=lua):
                        output = Path(directory) / f"{int(gm)}-{int(lua)}.uab"
                        build(Path(os.environ["PGR_TEST_BUNDLE"]), output, MODS, gm=gm, lua=lua)
                        assets = {}
                        for obj in UnityPy.load(payload(output)).objects:
                            if obj.type.name == "TextAsset":
                                asset = obj.parse_as_object()
                                if asset.m_Name in ("XLoginManager.lua", "XGmTestManager.lua"):
                                    assets[asset.m_Name] = asset.m_Script
                        login = assets["XLoginManager.lua"]
                        self.assertEqual(gm, '__ascnetPreload["XAscNet/XAscNetGmPanel"]' in login)
                        self.assertEqual(lua, 'pcall(require, "XAscNet/XAscNetModList")' in login)
                        self.assertEqual(gm, assets["XGmTestManager.lua"] == "return XGmTestManager\n")

    def test_verified_write_preserves_existing_output_on_failure(self):
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / "output.uab"
            output.write_bytes(b"original")
            def reject(path):
                self.assertEqual(b"candidate", path.read_bytes())
                raise ValueError("verification failed")
            with self.assertRaisesRegex(ValueError, "verification failed"):
                _write_verified(output, b"candidate", reject)
            self.assertEqual(b"original", output.read_bytes())
            self.assertEqual([output], list(output.parent.iterdir()))

    def test_verified_write_replaces_after_readback(self):
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / "output.uab"
            output.write_bytes(b"original")
            _write_verified(output, b"candidate", lambda path: self.assertEqual(b"candidate", path.read_bytes()))
            self.assertEqual(b"candidate", output.read_bytes())
            self.assertEqual([output], list(output.parent.iterdir()))

    def test_failed_replace_keeps_output_and_removes_temporary_file(self):
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / "output.uab"
            output.write_bytes(b"original")
            with patch("Scripts.pgr_gm_bundle.os.replace", side_effect=OSError("replace failed")):
                with self.assertRaisesRegex(OSError, "replace failed"):
                    _write_verified(output, b"candidate", lambda path: None)
            self.assertEqual(b"original", output.read_bytes())
            self.assertEqual([output], list(output.parent.iterdir()))

    def test_unified_diff_is_strict(self):
        original = "one\ntwo\nthree\n"
        patch = "--- a.lua\n+++ b.lua\n@@ -2,1 +2,2 @@\n-two\n+second\n+extra\n"
        self.assertEqual("one\nsecond\nextra\nthree\n", apply_diff(original, patch))
        with self.assertRaisesRegex(ValueError, "does not match"):
            apply_diff("one\nwrong\nthree\n", patch)

    def test_four_mod_selections_are_independent(self):
        self.assertEqual([], selected_mod_ids(MODS, gm=False, lua=False))
        self.assertEqual(["core", "gm-menu"], selected_mod_ids(MODS, gm=True, lua=False))
        self.assertEqual(["arena-forge", "ascnet-menu", "core"], selected_mod_ids(MODS, gm=False, lua=True))
        self.assertEqual(["arena-forge", "ascnet-menu", "core", "gm-menu"], selected_mod_ids(MODS, gm=True, lua=True))

    def test_preload_runtime_contains_only_selected_modules(self):
        gm = build_preload_runtime(MODS, gm=True, lua=False)
        lua = build_preload_runtime(MODS, gm=False, lua=True)
        both = build_preload_runtime(MODS, gm=True, lua=True)
        self.assertIn('__ascnetPreload["XAscNet/XAscNetGmPanel"]', gm)
        self.assertNotIn('__ascnetPreload["XAscNet/XAscNetMenuBoot"]', gm)
        self.assertNotIn('pcall(require, "XAscNet/XAscNetGmMenuBoot")', gm)
        self.assertIn('__ascnetPreload["XAscNet/XAscNetMenuBoot"]', lua)
        self.assertNotIn('__ascnetPreload["XAscNet/XAscNetGmPanel"]', lua)
        self.assertIn('pcall(require, "XAscNet/XAscNetModList")', lua)
        self.assertIn('XLog.Debug("AscNet Lua MODs loaded")', lua)
        self.assertIn('__ascnetPreload["XAscNet/XAscNetGmPanel"]', both)
        self.assertIn('__ascnetPreload["XAscNet/XAscNetMenuBoot"]', both)

    def test_protected_lz4_transform_round_trips(self):
        import lz4.block

        packed = lz4.block.compress((b"matrix-lua-" * 1000), store_size=False)
        context = list(range(16)) + [7] * 16
        protected = _transform_lz4(packed, context, 0)
        self.assertNotEqual(packed, protected)
        self.assertEqual(packed, _untransform_lz4(protected, context, 0))


if __name__ == "__main__":
    unittest.main()
