from __future__ import annotations

import re
from mitmproxy import http

REGIONS = {
    "en": ("prod-encdn-ak.pgr-game.com", "com.kurogame.punishing.grayraven.en"),
    "jp": ("prod-jpcdn-ak.pgr-game.com", "com.kurogame.punishing.grayraven.jp"),
    "tw": ("prod-twcdn-ak.pgr-game.com", "com.kurogame.punishing.grayraven.tw"),
    "kr": ("prod-krcdn-ak.pgr-game.com", "com.kurogame.punishing.grayraven.kr"),
    "cn": ("prod-zspns-txcdn.kurogame.com", "com.kurogame.haru.kuro"),
}
PATH = re.compile(
    r"^/prod/client/config/[A-Za-z0-9_-]+/"
    r"(?P<package>com\.kurogame\.(?:punishing\.grayraven\.(?:en|jp|tw|kr)|haru\.kuro))/"
    r"4\.9\.0/android/config\.tab$"
)
KEY = re.compile(r"^(?:Channel)?ServerListStr(?:[._-]\d+(?:[._]\d+)*)?$")
URL = re.compile(r"https?://[^\s#|;\t\r\n]+")


def region(request: http.Request) -> str | None:
    if request.scheme.lower() != "http" or request.method.upper() != "GET":
        return None
    match = PATH.fullmatch(request.path.split("?", 1)[0])
    if match is None:
        return None
    for name, (host, package) in REGIONS.items():
        if request.host.rstrip(".").lower() == host and match.group("package") == package:
            return name
    return None


def response(flow: http.HTTPFlow) -> None:
    name = region(flow.request)
    if name is None or flow.response is None or not 200 <= flow.response.status_code < 300:
        return
    try:
        lines = flow.response.get_content(strict=True).decode("utf-8").splitlines(keepends=True)
    except UnicodeDecodeError:
        return
    gate = f"http://127.0.0.1:8080/api/Login/Login-{name}-android"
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
