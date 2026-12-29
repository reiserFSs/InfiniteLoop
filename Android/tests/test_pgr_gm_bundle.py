import unittest
import os
import tempfile
import sys
import types
from unittest.mock import patch
from pathlib import Path

from Scripts.pgr_gm_bundle import _protected_bundle, _transform_lz4, _write_verified, apply_diff, build, build_preload_runtime, early_modules, object_fingerprints, selected_mod_ids, verify_object_integrity
from Scripts.pgr_bundles import _untransform_lz4, payload


MODS = Path(__file__).parents[2] / "Mods"


class GmBundleTests(unittest.TestCase):
    def test_jp_preload_rewrites_the_preferences_backend_and_checks_startup_anchors(self):
        from Scripts.pgr_prerelease import patch_matrix_lua

        original = 'local preferences = CS.Haru.Sqlite.Storage.PlayerPrefs'
        self.assertEqual(
            'local preferences = CS.UnityEngine.PlayerPrefs',
            patch_matrix_lua('UnmodifiedModule.lua', original),
        )
        with self.assertRaisesRegex(ValueError, 'XTaskConfig'):
            patch_matrix_lua('XTaskConfig.lua', 'the startup layout has changed')
        base = '    if XMVCA.XBigWorldGamePlay:IsBigWorldOpen() then\n    end\n' * 2
        self.assertEqual(
            2, patch_matrix_lua('XTaskConfig.lua', base).count('and XMVCA.XBigWorldService')
        )

    def test_deferred_classic_lobby_does_not_boot_even_if_it_is_installed(self):
        selected = selected_mod_ids(MODS, gm=True, lua=True, exclude_classic_lobby=True)
        self.assertIn("gm-menu", selected)
        self.assertIn("ascnet-menu", selected)
        self.assertNotIn("classic-lobby", selected)
        runtime = build_preload_runtime(MODS, gm=True, lua=True, exclude_classic_lobby=True)
        self.assertNotIn("XAscNetLegacyLobbyBoot", runtime)

    def test_mods_chosen_one_by_one_build_only_those_and_core(self):
        self.assertEqual(["core", "gm-menu"], selected_mod_ids(MODS, gm=False, lua=False, select=["gm-menu"]))
        self.assertEqual(["arena-forge", "core"], selected_mod_ids(MODS, gm=True, lua=True, select=["arena-forge"]))
        self.assertEqual([], selected_mod_ids(MODS, gm=True, lua=True, select=[]))
        # The classic lobby is left out when it is not available for this game; nothing else is then built in.
        self.assertEqual([], selected_mod_ids(MODS, gm=False, lua=False, select=["classic-lobby"], exclude_classic_lobby=True))
        runtime = build_preload_runtime(MODS, gm=False, lua=True, select=["ascnet-menu"])
        self.assertIn('"ascnet-menu"', runtime)
        self.assertNotIn('"arena-forge"', runtime)
        self.assertNotIn('"gm-menu"', runtime)
        self.assertIn("XAscNetModList", runtime)
        self.assertNotIn("XAscNetHiddenCoatingsBoot", runtime)
        # Hidden Coatings boots from core's MOD list, so it is built in (with the Lua loader) only when chosen.
        coatings = build_preload_runtime(MODS, gm=False, lua=True, select=["hidden-coatings"])
        self.assertEqual(["core", "hidden-coatings"], selected_mod_ids(MODS, gm=False, lua=False, select=["hidden-coatings"]))
        self.assertIn('__ascnetPreload["XAscNet/XAscNetHiddenCoatingsBoot"]', coatings)
        self.assertIn('__ascnetPreload["XAscNet/XAscNetSubMenu"]', coatings)
        self.assertNotIn('__ascnetPreload["XAscNet/XAscNetMenuBoot"]', coatings)
        self.assertIn('pcall(require, "XAscNet/XAscNetModList")', coatings)

    def test_an_invalid_or_missing_choice_is_refused(self):
        for select in (["core"], ["../etc"], ["a,b"], ["gm-menu", "gm-menu"], [""], ["_hidden"]):
            with self.subTest(select=select), self.assertRaisesRegex(ValueError, "Invalid MOD selection"):
                selected_mod_ids(MODS, gm=False, lua=False, select=select)
        with self.assertRaisesRegex(ValueError, "A chosen MOD is no longer on the phone: gone-mod."):
            selected_mod_ids(MODS, gm=False, lua=False, select=["gone-mod"])

    def test_the_builder_takes_the_choice_from_its_command_line(self):
        calls = []
        with patch("Scripts.pgr_gm_bundle.build", side_effect=lambda *args, **kwargs: calls.append(kwargs)), \
             patch.object(sys, "argv", ["pgr_gm_bundle.py", "in.uab", "out.uab", "--select", "gm-menu,arena-forge"]), \
             patch("builtins.print"):
            from Scripts import pgr_gm_bundle
            pgr_gm_bundle.main()
        self.assertEqual(["gm-menu", "arena-forge"], calls[0]["select"])
        with patch("Scripts.pgr_gm_bundle.build", side_effect=lambda *args, **kwargs: calls.append(kwargs)), \
             patch.object(sys, "argv", ["pgr_gm_bundle.py", "in.uab", "out.uab", "--gm", "1", "--lua", "1"]), \
             patch("builtins.print"):
            pgr_gm_bundle.main()
        self.assertIsNone(calls[1]["select"])

    def test_bundle_integrity_rejects_unexpected_changes(self):
        before = {1: ("TextAsset", "a"), 2: ("TextAsset", "b")}
        verify_object_integrity(before, {1: ("TextAsset", "changed"), 2: ("TextAsset", "b")}, {1})
        for after in ({1: ("TextAsset", "a")}, {1: ("TextAsset", "a"), 2: ("TextAsset", "changed")},
                      {1: ("Other", "a"), 2: ("TextAsset", "b")}):
            with self.assertRaises(ValueError):
                verify_object_integrity(before, after, {1})

    def test_duplicate_object_ids_are_rejected(self):
        class Obj:
            path_id = 1
            type = type("ObjectType", (), {"name": "TextAsset"})()
            def get_raw_data(self): return b"content"
        with self.assertRaises(ValueError):
            object_fingerprints([Obj(), Obj()])

    def test_source_bundle_cannot_be_replaced(self):
        with tempfile.TemporaryDirectory() as directory:
            source = Path(directory) / "source.uab"
            source.write_bytes(b"original")
            alias = Path(directory) / "alias.uab"
            os.link(source, alias)
            for output in (source, alias):
                with self.subTest(output=output), self.assertRaises(ValueError):
                    build(source, output, MODS)
                self.assertEqual(b"original", source.read_bytes())

    def test_decode_uses_the_verified_source_snapshot(self):
        with tempfile.TemporaryDirectory() as directory:
            source = Path(directory) / "source.uab"
            source.write_bytes(b"original")
            def decode(data):
                source.write_bytes(b"changed")
                self.assertEqual(b"original", data)
                raise RuntimeError("snapshot checked")
            with patch.dict(sys.modules, {"UnityPy": types.SimpleNamespace(load=lambda data: data)}), \
                 patch("Scripts.pgr_bundles.payload", side_effect=decode):
                with self.assertRaisesRegex(RuntimeError, "snapshot checked"):
                    build(source, Path(directory) / "output.uab", MODS)

    @unittest.skipUnless(os.environ.get("PGR_TEST_BUNDLE"), "requires original PGR bundle")
    def test_repacked_input_with_different_hash_preserves_compatible_structure(self):
        source = Path(os.environ["PGR_TEST_BUNDLE"])
        original = source.read_bytes()
        repacked = _protected_bundle(original, payload(original))
        self.assertNotEqual(original, repacked)
        with tempfile.TemporaryDirectory(dir=os.environ.get("PGR_TEST_TEMP")) as directory:
            alternate = Path(directory) / "alternate.uab"
            output = Path(directory) / "output.uab"
            alternate.write_bytes(repacked)
            build(alternate, output, MODS, gm=False, lua=False)
            self.assertEqual(repacked, alternate.read_bytes())
            self.assertEqual(original, source.read_bytes())
            self.assertTrue(output.is_file())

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

    def test_shifted_unique_context_is_applied(self):
        patch = "--- a.lua\n+++ b.lua\n@@ -2,1 +2,1 @@\n-two\n+second\n"
        self.assertEqual("extra\none\nsecond\nthree\n", apply_diff("extra\none\ntwo\nthree\n", patch))
        multiple = "--- a.lua\n+++ b.lua\n@@ -1,1 +1,1 @@\n-one\n+ONE\n@@ -3,1 +3,1 @@\n-three\n+THREE\n"
        self.assertEqual("one extra\nONE\ntwo\ninserted\nTHREE\n", apply_diff("one extra\none\ntwo\ninserted\nthree\n", multiple))

    def test_ambiguous_context_and_contextless_insert_are_rejected(self):
        ambiguous = "--- a.lua\n+++ b.lua\n@@ -2,1 +2,1 @@\n-two\n+second\n"
        with self.assertRaisesRegex(ValueError, "uniquely"):
            apply_diff("one\ntwo\nthree\ntwo\n", ambiguous)
        with self.assertRaisesRegex(ValueError, "no original context"):
            apply_diff("one\n", "--- a.lua\n+++ b.lua\n@@ -1,0 +2,1 @@\n+extra\n")

    def test_four_mod_selections_are_independent(self):
        self.assertEqual([], selected_mod_ids(MODS, gm=False, lua=False))
        self.assertEqual(["core", "gm-menu"], selected_mod_ids(MODS, gm=True, lua=False))
        self.assertEqual(["arena-forge", "ascnet-menu", "babylonia-social", "classic-lobby", "core", "hidden-coatings", "language"], selected_mod_ids(MODS, gm=False, lua=True))
        self.assertEqual(["arena-forge", "ascnet-menu", "babylonia-social", "classic-lobby", "core", "gm-menu", "hidden-coatings", "language"], selected_mod_ids(MODS, gm=True, lua=True))

    def test_preload_runtime_contains_only_selected_modules(self):
        gm = build_preload_runtime(MODS, gm=True, lua=False)
        lua = build_preload_runtime(MODS, gm=False, lua=True)
        both = build_preload_runtime(MODS, gm=True, lua=True)
        self.assertIn('__ascnetPreload["XAscNet/XAscNetGmPanel"]', gm)
        self.assertNotIn('__ascnetPreload["XAscNet/XAscNetMenuBoot"]', gm)
        self.assertNotIn('pcall(require, "XAscNet/XAscNetGmMenuBoot")', gm)
        self.assertIn('__ascnetPreload["XAscNet/XAscNetMenuBoot"]', lua)
        self.assertIn('__ascnetPreload["XAscNet/XAscNetHiddenCoatingsBoot"]', lua)
        self.assertNotIn('__ascnetPreload["XAscNet/XAscNetHiddenCoatingsBoot"]', gm)
        self.assertNotIn('__ascnetPreload["XAscNet/XAscNetGmPanel"]', lua)
        self.assertIn('pcall(require, "XAscNet/XAscNetModList")', lua)
        self.assertIn('XLog.Debug("AscNet Lua MODs loaded")', lua)
        self.assertIn('__ascnetPreload["XAscNet/XAscNetGmPanel"]', both)
        self.assertIn('__ascnetPreload["XAscNet/XAscNetMenuBoot"]', both)
        self.assertIn('__ascnetPreload["XAscNet/XAscNetI18n"]', both)
        self.assertIn('__ascnetPreload["XAscNet/XAscNetArenaForgeBoot"]', both)
        self.assertIn('__ascnetPreload["XAscNet/XAscNetLegacyLobbyBoot"]', lua)
        self.assertNotIn('__ascnetPreload["XAscNet/XAscNetLegacyLobbyBoot"]', gm)

    def test_early_modules_emits_selected_and_rejects_invalid_paths(self):
        emitted = early_modules(MODS, ["language"])
        self.assertIn('pcall(require, "XAscNet/XAscNetRegionLang")', emitted)
        self.assertEqual("", early_modules(MODS, ["gm-menu"]))

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            mod_dir = root / "bad"
            (mod_dir / "XAscNet").mkdir(parents=True)
            (mod_dir / "XAscNet" / "Ok.lua").write_text("return {}\n", encoding="utf-8")
            (root / "outside.lua").write_text("return {}\n", encoding="utf-8")

            for bad in ("../outside", "/etc/passwd", "./XAscNet/Ok", "XAscNet//Ok", "XAscNet\\Ok", "XAscNet/Missing"):
                (mod_dir / "mod.json").write_text(f'{{"early": "{bad}"}}', encoding="utf-8")
                with self.assertRaises(ValueError, msg=bad):
                    early_modules(root, ["bad"])

    def test_protected_lz4_transform_round_trips(self):
        import lz4.block

        packed = lz4.block.compress((b"matrix-lua-" * 1000), store_size=False)
        context = list(range(16)) + [7] * 16
        protected = _transform_lz4(packed, context, 0)
        self.assertNotEqual(packed, protected)
        self.assertEqual(packed, _untransform_lz4(protected, context, 0))


if __name__ == "__main__":
    unittest.main()
