import unittest
from pathlib import Path


ROOT = Path(__file__).parents[2]


class GmBezelTests(unittest.TestCase):
    def test_shared_panel_has_optional_bezel_handle(self):
        panel = (ROOT / "Mods/core/XAscNet/XAscNetPanel.lua").read_text(encoding="utf-8")
        self.assertIn("opts.edgeLabel", panel)
        self.assertIn("function Panel.ShowHandle()", panel)
        self.assertIn("handle:SetActive(true)", panel)
        self.assertIn("handle:SetActive(false)", panel)
        self.assertIn('object("Grip", handleRect)', panel)
        self.assertIn("local side = left and 0 or 1", panel)
        self.assertIn("handleRect.anchorMin = U.Vector2(side, 1)", panel)
        self.assertIn("scaler.matchWidthOrHeight = opts.edge and 1 or 0.5", panel)
        self.assertIn("background.color = U.Color(0.025, 0.027, 0.032, 0.97)", panel)
        self.assertIn("ES.EventTriggerType.Drag", panel)
        self.assertIn("U.PlayerPrefs.SetFloat", panel)
        self.assertIn("AscNet panel handle failed", panel)

    def test_gm_menu_enables_upper_right_bezel_handle(self):
        gm = (ROOT / "Mods/gm-menu/XAscNet/XAscNetGmPanel.lua").read_text(encoding="utf-8")
        self.assertIn('edgeLabel = "GM"', gm)
        self.assertIn('edge = "right"', gm)
        self.assertIn("Panel.ShowHandle()", gm)

    def test_gm_diff_hides_unavailable_svn_reload(self):
        patch = (ROOT / "Mods/gm-menu/XManager/XGmTestManager.diff").read_text(encoding="utf-8")
        self.assertIn('type(CS.XDebugManager.ReloadLuaTable) == "function"', patch)

    def test_gm_menu_has_catalog_boot_module(self):
        boot = (ROOT / "Mods/gm-menu/XAscNet/XAscNetGmMenuBoot.lua").read_text(encoding="utf-8")
        self.assertIn('pcall(require, "XManager/XGmTestManager")', boot)


if __name__ == "__main__":
    unittest.main()
