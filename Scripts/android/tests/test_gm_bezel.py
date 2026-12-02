import unittest
from pathlib import Path


ROOT = Path(__file__).parents[3]


class GmBezelTests(unittest.TestCase):
    def test_shared_panel_has_optional_bezel_handle(self):
        panel = (ROOT / "Mods/core/XAscNet/XAscNetPanel.lua").read_text(encoding="utf-8")
        self.assertIn("opts.edgeLabel", panel)
        self.assertIn("function Panel.ShowHandle()", panel)
        self.assertIn("handle:SetActive(true)", panel)
        self.assertIn("handle:SetActive(false)", panel)

    def test_gm_menu_enables_right_edge_handle(self):
        gm = (ROOT / "Mods/gm-menu/XAscNet/XAscNetGmPanel.lua").read_text(encoding="utf-8")
        self.assertIn('edgeLabel = "GM"', gm)
        self.assertIn('edge = "right"', gm)
        self.assertIn("Panel.ShowHandle()", gm)


if __name__ == "__main__":
    unittest.main()
