from __future__ import annotations

import hashlib
import json
import os
import re
import sys
from functools import lru_cache
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from io import BytesIO
from threading import Thread
from urllib.parse import parse_qsl, urlsplit
from urllib.request import urlopen
from mitmproxy import http

# The region comes from the package id in the config path, not from a fixed package list: store builds of the same
# region (Google Play adds ".gplay.", JP's uses the herogame publisher) differ only in the id's prefix, and an
# exact match silently left those clients on the official servers. The host only has to be a Kuro CDN domain.
DOMAINS = ("pgr-game.com", "kurogame.com")
PACKAGE = (
    r"com\.(?:kurogame|herogame)\.(?:gplay\.)?"
    r"(?:punishing\.grayraven\.(?P<region>en|jp|tw|kr)|haru\.(?P<cn>kuro|hero))"
)
VERSION = r"\d+(?:\.\d+)+"
PATH = re.compile(
    rf"^/prod/client/config/(?:[A-Za-z0-9_-]+/)?(?P<package>{PACKAGE})/{VERSION}/android/config\.tab$"
)
# Same request shape with any package id: lets us report clients we did not recognise instead of ignoring them.
CONFIG_PATH = re.compile(
    rf"^/prod/client/config/(?:[A-Za-z0-9_-]+/)?(?P<package>[^/]+)/{VERSION}/android/config\.tab$"
)
JP_PRELOAD_CONFIG_PATH = re.compile(
    rf"^/prod/client/config/(?P<key>[A-Za-z0-9_-]+)/"
    rf"com\.(?:kurogame|herogame)\.(?:gplay\.)?punishing\.grayraven\.jp/"
    rf"(?P<version>{VERSION})/android/config\.tab$"
)
JP_CDN = "https://prod-jpcdn-ak.pgr-game.com"
JP_PATCH_PACKAGE = "com.kurogame.punishing.grayraven.jp"
PRELOAD_METADATA_LIMIT = 32 * 1024 * 1024
_preload_server: ThreadingHTTPServer | None = None
_preload_routes: dict[str, dict[str, bytes]] = {}
KEY = re.compile(r"^(?:Channel)?ServerListStr(?:[._-]\d+(?:[._]\d+)*)?$")
URL = re.compile(r"https?://[^\s#|;\t\r\n]+")
reported: set[str] = set()

SDK_PACKAGES = {
    "com.kurogame.haru.hero": ("cn", "and"),
    "com.kurogame.haru.kuro": ("cn", "and"),
    "com.kurogame.gplay.punishing.grayraven.en": ("global", "android"),
    "com.kurogame.punishing.grayraven.en": ("global", "android"),
    "com.herogame.gplay.punishing.grayraven.jp": ("global", "android"),
    "com.kurogame.punishing.grayraven.jp": ("global", "android"),
    "com.herogame.gplay.punishing.grayraven.tw": ("global", "android"),
    "com.kurogame.punishing.grayraven.tw": ("global", "android"),
    "com.herogame.gplay.punishing.grayraven.kr": ("global", "android"),
    "com.kurogame.punishing.grayraven.kr": ("global", "android"),
}
SDK_HOSTS = {
    "sdkapi.kurogame.com": "cn", "sdkapi.kurogame.xyz": "cn",
    "sdkapi.kurogame-service.com": "global", "sdkapi.kurogame-service.xyz": "global",
}
SDK_PATHS = {
    "/sdkcom/v2/sys/conf.lg",
    "/sdkcom/v2/login/accLogin.lg", "/sdkcom/v2/login/emailPwd.lg",
    "/sdkcom/v2/login/auto.lg", "/sdkcom/v2/auth/getToken.lg",
}


def https_enabled() -> bool:
    """Allow TLS interception for HTTPS config/SDK endpoints (requires root + system CA)."""
    return os.environ.get("CRADLE_RELAY_HTTPS", "") == "1"


def request(flow: http.HTTPFlow) -> None:
    req = flow.request
    if os.environ.get("CRADLE_RELAY_MODE") != "local" or os.environ.get("CRADLE_PUBLIC_SERVER", ""):
        return
    scheme = req.scheme.lower()
    allowed_schemes = ("http", "https") if https_enabled() else ("http",)
    if scheme not in allowed_schemes or req.host.lower() not in SDK_HOSTS:
        return
    path, _, query = req.path.partition("?")
    if path not in SDK_PATHS:
        return
    try:
        expected_port = 443 if scheme == "https" else 80
        if req.port != expected_port or req.method.upper() not in ("GET", "POST"):
            raise ValueError()
        if path != "/sdkcom/v2/sys/conf.lg" and req.method.upper() != "POST":
            raise ValueError()
        if any(re.search(r"authorization|cookie|token|secret|credential|api[-_]?key|session|password", key, re.I) for key in req.headers):
            raise ValueError()
        body = req.raw_content or b""
        if len(body) > 16384 or len(query) > 16384:
            raise ValueError()
        if req.method.upper() == "GET" and body:
            raise ValueError()
        content_type = req.headers.get("content-type", "")
        if req.method.upper() == "POST" and content_type.split(";", 1)[0].strip().lower() != "application/x-www-form-urlencoded":
            raise ValueError()
        encoded = [query, body.decode("utf-8", "strict")]
        values = {}
        for part in encoded:
            if re.search(r"%(?![0-9a-fA-F]{2})", part):
                raise ValueError()
            for key, value in parse_qsl(part, keep_blank_values=True, strict_parsing=True, encoding="utf-8", errors="strict", max_num_fields=128):
                if key in values or any(ord(ch) < 32 or ord(ch) == 127 for ch in key + value):
                    raise ValueError()
                values[key] = value
        client = SDK_PACKAGES.get(values.get("pkg"))
        if client is None or client[0] != SDK_HOSTS[req.host.lower()] or values.get("os", "").lower() != client[1]:
            raise ValueError()
        if (path.endswith("/accLogin.lg") and client[0] != "cn"
                or path.endswith("/emailPwd.lg") and client[0] != "global"):
            raise ValueError()
    except (ValueError, UnicodeError):
        return
    req.scheme = "http"
    req.host = "127.0.0.1"
    req.port = 8080
    req.headers["host"] = "127.0.0.1:8080"


def _config_request(request: http.Request) -> re.Match[str] | None:
    allowed_schemes = ("http", "https") if https_enabled() else ("http",)
    if request.scheme.lower() not in allowed_schemes or request.method.upper() != "GET":
        return None
    host = request.host.rstrip(".").lower()
    if not any(host == domain or host.endswith("." + domain) for domain in DOMAINS):
        return None
    return CONFIG_PATH.fullmatch(request.path.split("?", 1)[0])


def gate_base() -> str:
    return os.environ.get("CRADLE_PUBLIC_SERVER", "").rstrip("/") or "http://127.0.0.1:8080"


def region(request: http.Request) -> str | None:
    if _config_request(request) is None:
        return None
    match = PATH.fullmatch(request.path.split("?", 1)[0])
    if match is None:
        return None
    return match.group("region") or "cn"


def report_unrecognised(request: http.Request) -> None:
    """A PGR config request whose package id is not a known region: log it once so relay.log shows why nothing was redirected."""
    match = _config_request(request)
    if match is None or region(request) is not None or match.group("package") in reported:
        return
    reported.add(match.group("package"))
    print(f"relay: unrecognised client package {match.group('package')!r} on {request.host}; not redirected", file=sys.stderr, flush=True)


def _jp_preload_metadata(last: dict, cdn: dict, base: str, target: str,
                         patch_version: str, resource_versions: set[int]) -> tuple[dict, dict]:
    order = last["VersionOrder"]
    paths = last["VersionPath"]
    if not isinstance(order, list) or not isinstance(paths, dict) or base not in order:
        raise ValueError("Invalid JP patch version list")
    if not all(isinstance(v, str) and v.isascii() and v.isdecimal() for v in order):
        raise ValueError("Invalid JP patch version number")
    base_path = paths[base]
    base_cdn = cdn[base]
    if not isinstance(base_path, dict) or not isinstance(base_cdn, dict):
        raise ValueError("JP base patch metadata is missing")
    missing = {str(v) for v in resource_versions if v > 0} | {target}
    updated_paths = {**{v: dict(base_path) for v in missing}, **paths}
    updated_cdn = {
        **{v: {**base_cdn, "SvnVersion": v, "PatchVersion": patch_version} for v in missing},
        **cdn,
    }
    return ({**last, "LeastVersionFile": target,
             "VersionOrder": sorted(set(order) | missing, key=int),
             "VersionPath": updated_paths}, updated_cdn)


def _get_jp_cdn(path: str, limit: int) -> bytes:
    with urlopen(JP_CDN + path, timeout=8) as response:
        if urlsplit(response.geturl()).hostname != urlsplit(JP_CDN).hostname:
            raise ValueError("Unexpected JP CDN redirect")
        body = response.read(limit + 1)
    if len(body) > limit:
        raise ValueError("JP preload metadata exceeds its declared size")
    return body


def _preload_versions(index: bytes) -> set[int]:
    import msgpack
    import UnityPy

    assets = UnityPy.load(BytesIO(index)).container
    entry = next(iter(assets.values())).read()
    table = msgpack.unpackb(entry.m_Script.encode("utf-8", "surrogateescape"), strict_map_key=False)
    files = table[0]
    if not isinstance(files, dict) or not files:
        raise ValueError("Missing JP resource file table")
    revisions = {info[3] for info in files.values()}
    if not all(isinstance(revision, int) for revision in revisions):
        raise ValueError("Invalid JP resource file revision")
    return revisions


@lru_cache(maxsize=4)
def _load_jp_preload(release: str, base: str, target: str, patch_version: str,
                     size: int, sha: str) -> dict[str, bytes]:
    last = json.loads(_get_jp_cdn(release + "/LastBuildVersion.json", 1024 * 1024))
    if last["LeastVersionFile"] != base:
        raise ValueError("Official JP update metadata has changed")
    cdn = json.loads(_get_jp_cdn(release + "/Client2Cdn.json", 1024 * 1024))
    index = _get_jp_cdn(f"{release}/{target}/matrix/index", size)
    if len(index) != size or hashlib.sha1(index).hexdigest() != sha:
        raise ValueError("Official JP preload index failed integrity validation")
    last, cdn = _jp_preload_metadata(last, cdn, base, target, patch_version, _preload_versions(index))
    return {"LastBuildVersion.json": json.dumps(last).encode("utf-8"),
            "Client2Cdn.json": json.dumps(cdn).encode("utf-8")}


class _PreloadHandler(BaseHTTPRequestHandler):
    def log_message(self, *args) -> None:
        pass

    def do_HEAD(self) -> None:
        self.do_GET()

    def do_GET(self) -> None:
        path = urlsplit(self.path).path
        release, _, asset = path.rpartition("/")
        endpoints = _preload_routes.get(release)
        if endpoints is not None and asset in endpoints:
            body = endpoints[asset]
            self.send_response(200)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            if self.command == "GET":
                self.wfile.write(body)
            return
        if any(path.startswith(prefix + "/") for prefix in _preload_routes) \
                and re.fullmatch(r"/[A-Za-z0-9_./-]+", path) and ".." not in path.split("/"):
            self.send_response(302)
            self.send_header("Location", JP_CDN + path)
            self.send_header("Content-Length", "0")
            self.end_headers()
            return
        self.send_error(404)


def running() -> None:
    global _preload_server
    if os.environ.get("CRADLE_RELAY_MODE") == "local":
        _preload_server = ThreadingHTTPServer(("127.0.0.1", 0), _PreloadHandler)
        Thread(target=_preload_server.serve_forever, daemon=True).start()


def done() -> None:
    global _preload_server
    if _preload_server is not None:
        _preload_server.shutdown()
        _preload_server.server_close()
        _preload_server = None
    _preload_routes.clear()
    _load_jp_preload.cache_clear()


def _apply_jp_preload_config(lines: list[str], request: http.Request) -> tuple[list[str], bool]:
    match = JP_PRELOAD_CONFIG_PATH.fullmatch(request.path.split("?", 1)[0])
    if _preload_server is None or match is None:
        return lines, False

    values: dict[str, str] = {}
    for line in lines:
        cols = line.rstrip("\r\n").split("\t", 3)
        if len(cols) >= 3:
            values[cols[0]] = cols[2]
    base = values.get("LeastVersionFile", "")
    target = values.get("PreloadSvnVersion", "")
    preload_ver = values.get("PreloadVersion", "")
    preload_sha = values.get("PreloadSha", "").lower()
    preload_size = values.get("PreloadSize", "")
    move_count = values.get("PreloadMoveCount", "")
    if not (
        values.get("PreloadEnable") == "1"
        and re.fullmatch(r"[0-9]{1,10}", base)
        and re.fullmatch(r"[0-9]{1,10}", target)
        and int(target) > int(base)
        and re.fullmatch(VERSION, preload_ver)
        and re.fullmatch(r"[a-f0-9]{40}", preload_sha)
        and re.fullmatch(r"[0-9]{1,9}", preload_size)
        and 0 < int(preload_size) <= PRELOAD_METADATA_LIMIT
        and re.fullmatch(r"[0-9]{1,10}", move_count)
        and int(move_count) > 0
    ):
        return lines, False

    release = f"/prod/client/patch/{match['key']}/{JP_PATCH_PACKAGE}/{match['version']}/android/Release"
    try:
        endpoints = _load_jp_preload(release, base, target, preload_ver, int(preload_size), preload_sha)
    except (OSError, ValueError, LookupError, StopIteration, TypeError, ImportError) as error:
        print(f"relay: JP preload {target} declined: {error}", file=sys.stderr, flush=True)
        return lines, False
    _preload_routes[release] = endpoints
    overrides = {
        "DocumentVersion": preload_ver,
        "LeastVersionFile": target,
        "IndexSha1": preload_sha,
        "PrimaryCdns": f"http://127.0.0.1:{_preload_server.server_port}/prod",
        "IndexSize": preload_size,
    }
    seen: set[str] = set()
    output: list[str] = []
    eol = "\r\n" if any(line.endswith("\r\n") for line in lines) else "\n"
    for line in lines:
        content = line.rstrip("\r\n")
        suffix = line[len(content):]
        cols = content.split("\t", 3)
        if len(cols) >= 3 and cols[0] == "PreloadSha":
            continue
        if len(cols) >= 3 and cols[0] in overrides:
            cols[2] = overrides[cols[0]]
            seen.add(cols[0])
            line = "\t".join(cols) + suffix
        output.append(line)
    if "IndexSize" not in seen:
        if output and not output[-1].endswith(("\r", "\n")):
            output[-1] += eol
        output.append(f"IndexSize\tint\t{preload_size}{eol}")
    return output, True


def response(flow: http.HTTPFlow) -> None:
    if flow.response is None or not 200 <= flow.response.status_code < 300:
        return
    name = region(flow.request)
    if name is None:
        report_unrecognised(flow.request)
        return
    try:
        lines = flow.response.get_content(strict=True).decode("utf-8").splitlines(keepends=True)
    except UnicodeDecodeError:
        return
    gate = f"{gate_base()}/api/Login/Login-{name}-android"
    changed = False
    output: list[str] = []
    for line in lines:
        content = line.rstrip("\r\n")
        suffix = line[len(content):]
        columns = content.split("\t", 3)
        if len(columns) >= 3 and KEY.fullmatch(columns[0]) and URL.search(columns[2]):
            columns[2] = URL.sub(gate, columns[2])
            line = "\t".join(columns) + suffix
            changed = True
        output.append(line)
    if name == "jp":
        output, preload_changed = _apply_jp_preload_config(output, flow.request)
        changed = changed or preload_changed
    if changed:
        flow.response.content = "".join(output).encode("utf-8")
