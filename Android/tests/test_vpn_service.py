import re
import unittest
import xml.etree.ElementTree as ET
from pathlib import Path

ANDROID_NS = "{http://schemas.android.com/apk/res/android}"
MANIFEST = Path(__file__).parents[1] / "launcher/app/src/main/AndroidManifest.xml"
MAIN_ACTIVITY = Path(__file__).parents[1] / "launcher/app/src/main/java/jp/cradle/link/MainActivity.java"


class VpnServiceManifestTests(unittest.TestCase):
    def test_the_game_connection_cannot_be_set_as_the_always_on_vpn(self):
        # Android starts an always-on VPN's service at boot with no game named, and its lockdown blocks every app the
        # tunnel does not carry: only the game. The service declares that it does not support always-on.
        services = [service for service in ET.parse(MANIFEST).getroot().iter("service")
                    if service.get(ANDROID_NS + "name") == ".GameProxyVpnService"]
        self.assertEqual(1, len(services))
        values = {item.get(ANDROID_NS + "name"): item.get(ANDROID_NS + "value") for item in services[0].iter("meta-data")}
        self.assertEqual("false", values.get("android.net.VpnService.SUPPORTS_ALWAYS_ON"))



class PlayStateRestoreTests(unittest.TestCase):
    def test_a_relay_start_waiting_for_the_launcher_survives_process_death(self):
        # Android refuses the relay start while the launcher is in the background; PLAY (step 2) then waits for the launcher
        # to come back and starts it there. When Android also ended the launcher's process meanwhile, step 2 came back
        # without that mark: nothing started the relay and PLAY stayed on Cancel for good.
        source = MAIN_ACTIVITY.read_text(encoding="utf-8")
        saved = set(re.findall(r'outState\.put\w+\("(\w+)"', source))
        restored = set(re.findall(r'savedInstanceState\.get\w+\("(\w+)"', source))
        for key in ("playStep", "vpnStartDeadline", "relayStartPending"):
            with self.subTest(key=key):
                self.assertIn(key, saved)
                self.assertIn(key, restored)
        self.assertRegex(source, r'relayStartPending = savedInstanceState\.getBoolean\("relayStartPending"\)')


if __name__ == "__main__":
    unittest.main()
