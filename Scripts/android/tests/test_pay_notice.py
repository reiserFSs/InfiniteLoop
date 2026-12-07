import tempfile
import unittest
from pathlib import Path

from Scripts.pgr_gm_bundle import build, cn_local_pay_notice, verify_payment_calls

DECLARATIONS = "local Application = CS.UnityEngine.Application\nlocal Platform = Application.platform\nlocal RuntimePlatform = CS.UnityEngine.RuntimePlatform\n"


class PayNoticeTests(unittest.TestCase):
    def test_unexpected_payment_call_sites_are_rejected(self):
        for script in ("CS.XHeroSdkAgent.Pay(", "XHeroSdkManager.Pay(", "XHeroSdkManager.NewPay(", "PayInitiatedRequest"):
            with self.subTest(script=script), self.assertRaises(ValueError):
                verify_payment_calls("Unrelated.lua", script)
        verify_payment_calls("XPayHeroAgent.lua", "XHeroSdkManager.Pay(")
        verify_payment_calls("XHeroSdkManager.lua", "CS.XHeroSdkAgent.Pay(")

    def test_payment_entry_displays_notice_before_network_and_returns(self):
        original = DECLARATIONS + "    function XPayManager.Pay(productKey)\n        XNetwork.Call()\n        DoPay(productKey, res.GameOrder, template.GoodsId)\n    end\n"
        patched = cn_local_pay_notice("XPayManager.lua", original)
        self.assertIn('CS.XTextManager.GetText("PaySuccess")', patched)
        self.assertIn("XEventManager.DispatchEvent(XEventId.EVENT_SUCCESS_PAY)", patched)
        self.assertIn("if Platform == RuntimePlatform.Android then", patched)
        self.assertIn("        XNetwork.Call()", patched)
        self.assertLess(patched.index("return"), patched.index("XNetwork.Call()"))
        self.assertNotIn("AddOrder", patched)

    def test_both_sdk_entries_return_before_external_payment(self):
        original = DECLARATIONS + "function XHeroSdkManager.NewPay(productKey, cpOrderId, goodsId, cb)\n    CS.XHeroSdkAgent.Pay(order, GetRoleInfo())\nend\nfunction XHeroSdkManager.Pay(productKey, cpOrderId, goodsId, cb)\n    CS.XHeroSdkAgent.Pay(order, GetRoleInfo())\nend\n"
        patched = cn_local_pay_notice("XHeroSdkManager.lua", original)
        self.assertEqual(2, patched.count("Platform == RuntimePlatform.Android"))
        for section in patched.split("function XHeroSdkManager.")[1:]:
            self.assertLess(section.index("return"), section.index("CS.XHeroSdkAgent.Pay(order, GetRoleInfo())"))
            self.assertIn('cb("Payment unavailable")', section)

    def test_modified_or_duplicate_script_is_rejected(self):
        for script in ("", "    function XPayManager.Pay(productKey)\n" * 2):
            with self.assertRaises(ValueError):
                cn_local_pay_notice("XPayManager.lua", script)
        with self.assertRaises(ValueError):
            cn_local_pay_notice("XHeroSdkManager.lua", "function XHeroSdkManager.Pay(productKey, cpOrderId, goodsId, cb)")
        with self.assertRaises(ValueError):
            cn_local_pay_notice("XPayManager.lua", DECLARATIONS + "    function XPayManager.Pay(productKey)\n        DoPay(productKey, res.GameOrder, template.GoodsId)\n        DoPay(productKey, res.GameOrder, template.GoodsId)\n    end\n")

    def test_unknown_bundle_leaves_source_and_existing_output_unchanged(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source, output = root / "source", root / "output"
            source.write_bytes(b"unknown")
            output.write_bytes(b"previous")
            with self.assertRaises(ValueError):
                build(source, output, root, gm=False, lua=False, pay_notice_region="unknown")
            self.assertEqual(b"previous", output.read_bytes())
            self.assertEqual(b"unknown", source.read_bytes())

    def test_launcher_passes_notice_flag_only_for_checked_packages_after_remove_case(self):
        source = (Path(__file__).parents[1] / "setup.sh").read_text()
        section = source[source.index("apply_mods() {"):source.index("\nprune_releases() {")]
        for name in ("com.kurogame.haru.hero", "com.herogame.gplay.punishing.grayraven.tw", "com.herogame.gplay.punishing.grayraven.kr", "com.herogame.gplay.punishing.grayraven.jp", "com.kurogame.gplay.punishing.grayraven.en"):
            self.assertIn(name + ") pay_notice_region=", section)
        self.assertNotIn("com.example.game) pay_notice_region=", section)
        self.assertIn('ASCNET_PAY_NOTICE_REGION="$pay_notice_region"', section)
        self.assertIn('[[ -z $ASCNET_PAY_NOTICE_REGION || $ASCNET_MOD_GM == 0 && $ASCNET_MOD_LUA == 0 ]] || options+=(--pay-notice-region "$ASCNET_PAY_NOTICE_REGION")', section)
        self.assertLess(section.index('if [[ $gm == 0 && $lua == 0 && $gate_mode == off ]]'), section.index('--pay-notice-region'))


if __name__ == "__main__":
    unittest.main()
