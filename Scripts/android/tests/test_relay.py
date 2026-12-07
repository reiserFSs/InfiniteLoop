import contextlib
import os
import importlib.util
import io
import sys
import types
import unittest
import unittest.mock
from pathlib import Path
from types import SimpleNamespace


RELAY = Path(__file__).parents[1] / "relay.py"


def load_relay():
    # relay.py only needs mitmproxy's types for annotations, so tests run without mitmproxy installed.
    if "mitmproxy" not in sys.modules:
        try:
            import mitmproxy.http  # noqa: F401
        except ImportError:
            package = types.ModuleType("mitmproxy")
            package.http = types.ModuleType("mitmproxy.http")
            sys.modules["mitmproxy"] = package
            sys.modules["mitmproxy.http"] = package.http
    spec = importlib.util.spec_from_file_location("relay_under_test", RELAY)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


relay = load_relay()


def request(package, host="prod-encdn-ak.pgr-game.com", version="4.9.0", cdn_key="abc123", scheme="http", method="GET", query=""):
    middle = f"{cdn_key}/" if cdn_key else ""
    path = f"/prod/client/config/{middle}{package}/{version}/android/config.tab{query}"
    return SimpleNamespace(scheme=scheme, method=method, host=host, path=path)


# (package id, CDN host, region). Store-build ids other than EN-gplay and JP-gplay are presumed from the
# naming pattern, not captured from a device.
CLIENTS = [
    ("com.kurogame.punishing.grayraven.en", "prod-encdn-ak.pgr-game.com", "en"),
    ("com.kurogame.gplay.punishing.grayraven.en", "prod-encdn-ak.pgr-game.com", "en"),
    ("com.kurogame.punishing.grayraven.jp", "prod-jpcdn-ak.pgr-game.com", "jp"),
    ("com.herogame.gplay.punishing.grayraven.jp", "prod-jpcdn-ak.pgr-game.com", "jp"),
    ("com.kurogame.gplay.punishing.grayraven.jp", "prod-jpcdn-ak.pgr-game.com", "jp"),
    ("com.kurogame.punishing.grayraven.tw", "prod-twcdn-ak.pgr-game.com", "tw"),
    ("com.kurogame.gplay.punishing.grayraven.tw", "prod-twcdn-ak.pgr-game.com", "tw"),
    ("com.kurogame.punishing.grayraven.kr", "prod-krcdn-ak.pgr-game.com", "kr"),
    ("com.kurogame.gplay.punishing.grayraven.kr", "prod-krcdn-ak.pgr-game.com", "kr"),
    ("com.kurogame.haru.kuro", "prod-zspns-txcdn.kurogame.com", "cn"),
    ("com.kurogame.haru.hero", "prod-zspns-txcdn.kurogame.com", "cn"),
]


class RegionTests(unittest.TestCase):
    def test_every_region_and_store_build_is_recognised(self):
        for package, host, expected in CLIENTS:
            for version in ("4.9.0", "4.9.1", "4.10.0"):
                for cdn_key in ("abc123", ""):
                    with self.subTest(package=package, version=version, cdn_key=cdn_key):
                        self.assertEqual(expected, relay.region(request(package, host, version, cdn_key)))

    def test_query_string_and_host_forms_are_accepted(self):
        self.assertEqual("en", relay.region(request("com.kurogame.gplay.punishing.grayraven.en", query="?t=1")))
        self.assertEqual("en", relay.region(request("com.kurogame.punishing.grayraven.en", host="PROD-ENCDN-AK.PGR-GAME.COM.")))

    def test_non_matching_requests_are_ignored(self):
        package = "com.kurogame.punishing.grayraven.en"
        cases = {
            "https": request(package, scheme="https"),
            "post": request(package, method="POST"),
            "lookalike host": request(package, host="prod-encdn-ak.pgr-game.com.evil.example"),
            "other host": request(package, host="example.com"),
            "other game": request("com.kurogame.wutheringwaves.global"),
            "suffix smuggling": request(package + ".evil"),
            "prefix smuggling": request("evil." + package),
            "unknown region": request("com.kurogame.punishing.grayraven.xx"),
            "bad version": request(package, version="latest"),
        }
        for name, case in cases.items():
            with self.subTest(name):
                self.assertIsNone(relay.region(case))


class ReportTests(unittest.TestCase):
    def setUp(self):
        relay.reported.clear()

    def report(self, case):
        stderr = io.StringIO()
        with contextlib.redirect_stderr(stderr):
            relay.report_unrecognised(case)
        return stderr.getvalue()

    def test_unknown_package_on_a_kuro_host_is_reported_once(self):
        case = request("com.kurogame.punishing.grayraven.xx")
        first = self.report(case)
        self.assertIn("com.kurogame.punishing.grayraven.xx", first)
        self.assertIn("not redirected", first)
        self.assertEqual("", self.report(case))

    def test_known_clients_and_foreign_hosts_are_not_reported(self):
        self.assertEqual("", self.report(request("com.kurogame.gplay.punishing.grayraven.en")))
        self.assertEqual("", self.report(request("com.example.game", host="example.com")))


class RewriteTests(unittest.TestCase):
    def test_gplay_en_server_list_is_pointed_at_the_local_gate(self):
        body = b"ServerListStr\t1\thttps://official.example/api/Login/Login\nOther\t1\thttps://keep.example/x\n"
        case = request("com.kurogame.gplay.punishing.grayraven.en")
        response = SimpleNamespace(status_code=200, content=body, get_content=lambda strict=True: body)
        relay.response(SimpleNamespace(request=case, response=response))
        text = response.content.decode("utf-8")
        self.assertIn("http://127.0.0.1:8080/api/Login/Login-en-android", text)
        self.assertIn("https://keep.example/x", text)

    def test_public_server_address_replaces_the_local_gate(self):
        body = b"ServerListStr\t1\thttps://official.example/api/Login/Login\n"
        case = request("com.kurogame.gplay.punishing.grayraven.en")
        response = SimpleNamespace(status_code=200, content=body, get_content=lambda strict=True: body)
        with unittest.mock.patch.dict(os.environ, {"CRADLE_PUBLIC_SERVER": "http://203.0.113.5:8080/"}):
            relay.response(SimpleNamespace(request=case, response=response))
        self.assertIn("http://203.0.113.5:8080/api/Login/Login-en-android", response.content.decode("utf-8"))

    def test_unmatched_and_failed_responses_are_left_alone(self):
        body = b"ServerListStr\t1\thttps://official.example/api/Login/Login\n"
        for case, status in (
            (request("com.example.game", host="example.com"), 200),
            (request("com.kurogame.gplay.punishing.grayraven.en"), 404),
        ):
            with self.subTest(status=status):
                response = SimpleNamespace(status_code=status, content=body, get_content=lambda strict=True: body)
                with contextlib.redirect_stderr(io.StringIO()):
                    relay.response(SimpleNamespace(request=case, response=response))
                self.assertEqual(body, response.content)


class SdkForwardTests(unittest.TestCase):
    def make_flow(self, package="com.kurogame.haru.hero", host="sdkapi.kurogame.com", os_name="AND",
                  path="/sdkcom/v2/sys/conf.lg", scheme="http", method="POST", body=None, headers=None):
        if body is None:
            body = f"pkg={package}&os={os_name}".encode()
        req = SimpleNamespace(scheme=scheme, method=method, host=host, port=80, path=path,
                              raw_content=body, headers=headers if headers is not None else {
                                  "content-type": "application/x-www-form-urlencoded", "kr-projectid": "G148",
                                  "x-unrecognized-extension": "preserve"})
        return SimpleNamespace(request=req, response=None)

    def run_local(self, flow):
        with unittest.mock.patch.dict(os.environ, {"CRADLE_RELAY_MODE": "local", "CRADLE_PUBLIC_SERVER": ""}), \
             unittest.mock.patch.object(relay.http, "Response", SimpleNamespace(make=lambda *args: args), create=True):
            relay.request(flow)

    def test_captured_packages_and_hosts_preserve_sdk_headers(self):
        for package, (family, os_name) in relay.SDK_PACKAGES.items():
            for host, host_family in relay.SDK_HOSTS.items():
                if family != host_family:
                    continue
                with self.subTest(package=package, host=host):
                    flow = self.make_flow(package, host, os_name)
                    self.run_local(flow)
                    self.assertIsNone(flow.response)
                    self.assertEqual(("127.0.0.1", 8080), (flow.request.host, flow.request.port))
                    self.assertEqual({"host": "127.0.0.1:8080", "content-type": "application/x-www-form-urlencoded",
                                      "kr-projectid": "G148", "x-unrecognized-extension": "preserve"}, flow.request.headers)

    def test_bad_identity_duplicate_parameters_and_invalid_body_are_untouched(self):
        for flow in (
            self.make_flow(os_name="Windows"),
            self.make_flow(package="com.example.game"),
            self.make_flow(host="sdkapi.kurogame-service.com"),
            self.make_flow(body=b"pkg=com.kurogame.haru.hero&os=AND&os=AND"),
            self.make_flow(body=b"pkg=com.kurogame.haru.hero&os=%ZZ"),
            self.make_flow(body=b"x=" + b"a" * 17000),
            self.make_flow(headers={"content-type": "application/json"}),
            self.make_flow(headers={"content-type": "application/x-www-form-urlencoded", "authorization": "secret"}),
            self.make_flow(headers={"content-type": "application/x-www-form-urlencoded", "cookie": "secret"}),
            self.make_flow(headers={"content-type": "application/x-www-form-urlencoded", "x-api-key": "secret"}),
            self.make_flow(headers={"content-type": "application/x-www-form-urlencoded", "x-session": "secret"}),
            self.make_flow(headers={"content-type": "application/x-www-form-urlencoded", "x-password": "secret"}),
            self.make_flow(path="/sdkcom/v2/login/emailPwd.lg"),
        ):
            with self.subTest(body=flow.request.raw_content[:100]):
                original_host = flow.request.host
                original_headers = flow.request.headers.copy()
                original_body = flow.request.raw_content
                self.run_local(flow)
                self.assertIsNone(flow.response)
                self.assertEqual(original_host, flow.request.host)
                self.assertEqual(original_headers, flow.request.headers)
                self.assertEqual(original_body, flow.request.raw_content)

    def test_https_third_party_payment_and_remote_are_untouched(self):
        for flow in (
            self.make_flow(scheme="https"),
            self.make_flow(host="example.com"),
            self.make_flow(path="/sdkcom/v2/pay/order.lg"),
            self.make_flow(path="/sdk/trade/v1/receipt/google/receive"),
            self.make_flow(path="/sdkpay/api/v1/order.lg"),
            self.make_flow(path="/sdkcom/v2/login/third/steam.lg"),
            self.make_flow(path="/sdkcom/v2/sys/europe/config.lg"),
            self.make_flow(path="/sdkcom/v2/auth/getToken.lg", method="GET"),
            self.make_flow(path="/sdkcom/v2/auth/getToken.lg/extra"),
            self.make_flow(method="CONNECT"),
            self.make_flow(method="PUT"),
            self.make_flow(host="sdkapi.kurogame.com.evil.example"),
        ):
            with self.subTest(host=flow.request.host, path=flow.request.path):
                host = flow.request.host
                headers = flow.request.headers.copy()
                body = flow.request.raw_content
                self.run_local(flow)
                self.assertIsNone(flow.response)
                self.assertEqual(host, flow.request.host)
                self.assertEqual(headers, flow.request.headers)
                self.assertEqual(body, flow.request.raw_content)
        for mode, public in (("remote", ""), ("local", "http://remote:8080"), ("", "")):
            flow = self.make_flow()
            with unittest.mock.patch.dict(os.environ, {"CRADLE_RELAY_MODE": mode, "CRADLE_PUBLIC_SERVER": public}):
                relay.request(flow)
            self.assertEqual("sdkapi.kurogame.com", flow.request.host)


if __name__ == "__main__":
    unittest.main()
