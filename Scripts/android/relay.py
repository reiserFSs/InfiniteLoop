from __future__ import annotations

import os
import re
import sys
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
KEY = re.compile(r"^(?:Channel)?ServerListStr(?:[._-]\d+(?:[._]\d+)*)?$")
URL = re.compile(r"https?://[^\s#|;\t\r\n]+")
reported: set[str] = set()


def _config_request(request: http.Request) -> re.Match[str] | None:
    if request.scheme.lower() != "http" or request.method.upper() != "GET":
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


def response(flow: http.HTTPFlow) -> None:
    name = region(flow.request)
    if name is None:
        report_unrecognised(flow.request)
        return
    if flow.response is None or not 200 <= flow.response.status_code < 300:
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
    if changed:
        flow.response.content = "".join(output).encode("utf-8")
