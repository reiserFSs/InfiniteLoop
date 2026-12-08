import unittest

from Scripts.pgr_gm_bundle import gate_origin, patch_gate_login


class GateModTests(unittest.TestCase):
    def test_region_and_origin_are_scoped_to_android_gate(self):
        source = '    local loginUrl = XServerManager.GetLoginUrl() ..\n    "?token=" .. token\n'
        for region in ("cn", "tw", "kr", "jp", "en"):
            with self.subTest(region=region):
                patched = patch_gate_login(source, "http://127.0.0.1:8080", region)
                self.assertIn('CS.UnityEngine.RuntimePlatform.Android and "http://127.0.0.1:8080/api/Login/Login-' + region + '-android"', patched)
                self.assertIn('or XServerManager.GetLoginUrl()) ..', patched)
                self.assertIn('"?token=" .. token', patched)

    def test_remote_ipv6_and_https_origins(self):
        for origin in ("https://example.test:443", "http://[::1]:8080"):
            with self.subTest(origin=origin):
                self.assertEqual(origin, gate_origin(origin))

    def test_unrelated_login_url_read_does_not_block_patch(self):
        source = '    local previous = XServerManager.GetLoginUrl()\n    local loginUrl = XServerManager.GetLoginUrl() ..\n    "?token=" .. token\n'
        patched = patch_gate_login(source, "http://127.0.0.1:8080", "jp")
        self.assertIn('local previous = XServerManager.GetLoginUrl()', patched)
        self.assertIn('/api/Login/Login-jp-android', patched)

    def test_invalid_origins_are_rejected(self):
        for origin in ("http://user@example.test", "http://example.test/path", "http://example.test?x=1", "http://example.test#x", "http://example.test:0", "http://example.test:65536", "http://example.test\n", "file:///tmp/a", "http://[bad]:80"):
            with self.subTest(origin=origin), self.assertRaises(ValueError):
                gate_origin(origin)

    def test_changed_or_ambiguous_target_is_rejected(self):
        line = '    local loginUrl = XServerManager.GetLoginUrl() ..\n'
        for script in ("", line + line, '    local loginUrl = Other() ..\n'):
            with self.subTest(script=script), self.assertRaises(ValueError):
                patch_gate_login(script, "http://127.0.0.1:8080", "cn")
        with self.assertRaises(ValueError):
            patch_gate_login(line, "http://127.0.0.1:8080", "xx")


if __name__ == "__main__":
    unittest.main()
