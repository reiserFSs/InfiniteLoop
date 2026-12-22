#!/usr/bin/env python3
"""Build a tables-only stub install of a region's client from Kuro's CDN (no 60 GB install).

Reads the region's pinned launcher index (AscNet.Launcher/supported-client.json downloads.<region>) and its document patch
(documentPatch pin), resolves the effective matrix file table (package InPkgIndex + document index, sha1-pinned), reads the
client's own matrixmanifest and downloads only the bundles that hold `assets/temp/bytes/**` tables, verifying every file's
sha1/size against the indexes. Output is a directory shaped like an install (PGR_Data/StreamingAssets/{resource,document}/matrix)
that Scripts/scan_client_upgrade.py --extract (see extract_region_tables.py) can read.

  fetch_region_tables.py --region tw --out /Volumes/Miyu/tw49 [--build 1746911]
"""
from __future__ import annotations

import argparse
import gzip
import hashlib
import json
import shutil
import sys
import urllib.request
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import pgr_bundles as pb  # noqa: E402

CONFIG = Path(__file__).resolve().parent.parent / "AscNet.Launcher/supported-client.json"
TABLE_PREFIX = "assets/temp/bytes/"
DISCOVERY_50004 = {
    "en": "https://prod-alicdn-gamestarter.kurogame.com/launcher/game/50004_P7xcUZnEr1AXIGON25E6KjpOgTlVrg6e/G143/en/index.json",
    "tw": "https://prod-alicdn-gamestarter.kurogame.com/launcher/game/50004_P7xcUZnEr1AXIGON25E6KjpOgTlVrg6e/G279/tw/index.json",
    "kr": "https://prod-alicdn-gamestarter.kurogame.com/launcher/game/50004_P7xcUZnEr1AXIGON25E6KjpOgTlVrg6e/G286/kr/index.json",
    "jp": "https://prod-alicdn-gamestarter.kurogame.com/launcher/game/50004_P7xcUZnEr1AXIGON25E6KjpOgTlVrg6e/G282/jp/index.json",
    "cn": "https://prod-cn-alicdn-gamestarter.kurogame.com/launcher/game/10003_oLNgHF1CESo51DGHN2odtp40e3oI1HfZ/G148/official/index.json",
}
OVERLAY_ASSETS = (
    "assets/temp/bytes/share/task/task.tab.bytes",
    "assets/temp/bytes/share/item/item.tab.bytes",
    "assets/temp/bytes/share/bigworld/common/item/bigworlditem.tab.bytes",
    "assets/temp/bytes/share/mailcollectionbox/mailcollectionboxactivity.tab.bytes",
    "assets/temp/bytes/share/mailcollectionbox/mailcollectionboxfavoritemail.tab.bytes",
    "assets/temp/bytes/share/pay/pay.tab.bytes",
    "assets/temp/bytes/share/pay/accumulatedpayreward.tab.bytes",
    "assets/temp/bytes/share/pay/firstpayreward.tab.bytes",
    "assets/temp/bytes/client/purchase/purchasepackageykuiconfig.tab.bytes",
)


def fetch_json(url: str, timeout: int = 60) -> dict:
    req = urllib.request.Request(url, headers={"User-Agent": "KuroLauncher/3.2.0.1"})
    with urllib.request.urlopen(req, timeout=timeout) as r:
        raw = r.read()
    if raw[:2] == b"\x1f\x8b":
        raw = gzip.decompress(raw)
    return json.loads(raw)


def select_launcher_cdn(cdn_list: list[str], index_file: str) -> tuple[list[str], dict]:
    """Race CDN hosts with a short HEAD probe so unreachable mirrors (e.g. dead multi-IP DNS) don't stall failover."""
    def probe(cdn: str) -> str | None:
        try:
            req = urllib.request.Request(cdn + index_file, method="HEAD", headers={"User-Agent": "KuroLauncher/3.2.0.1"})
            with urllib.request.urlopen(req, timeout=5) as r:
                return cdn if r.status == 200 else None
        except OSError:
            return None

    ordered: list[str] = []
    if len(cdn_list) > 1:
        from concurrent.futures import as_completed
        pool = ThreadPoolExecutor(max_workers=len(cdn_list))
        try:
            futs = [pool.submit(probe, c) for c in cdn_list]
            try:
                for fut in as_completed(futs, timeout=6):
                    hit = fut.result()
                    if hit:
                        ordered.append(hit)
            except TimeoutError:
                pass
        finally:
            pool.shutdown(wait=False, cancel_futures=True)
    if not ordered:
        ordered = list(cdn_list)
    for cdn in ordered:
        try:
            launcher = {e["dest"]: e for e in fetch_json(cdn + index_file, timeout=30)["resource"]}
            return [cdn] + [x for x in ordered if x != cdn], launcher
        except OSError as e:
            print(f"launcher CDN {cdn}: {e}", flush=True)
    raise SystemExit("no launcher CDN served the index")


def get(urls: "str | list[str]", dest: Path, sha1: str | None = None, size: int | None = None) -> str | None:
    """Download from the first of `urls` that works (a CDN host can be unreachable), verify size/sha1, atomic rename."""
    urls = [urls] if isinstance(urls, str) else urls
    if dest.is_file() and (size is None or dest.stat().st_size == size) and (sha1 is None or hashlib.sha1(dest.read_bytes()).hexdigest() == sha1):
        return
    dest.parent.mkdir(parents=True, exist_ok=True)
    for attempt in range(4):
        url = urls[attempt % len(urls)]
        try:
            req = urllib.request.Request(url, headers={"User-Agent": "KuroLauncher/3.2.0.1"})
            with urllib.request.urlopen(req, timeout=30) as r, open(dest.with_name(dest.name + ".part"), "wb") as f:
                shutil.copyfileobj(r, f)
            data = dest.with_name(dest.name + ".part").read_bytes()
            if (size is not None and len(data) != size) or (sha1 and hashlib.sha1(data).hexdigest() != sha1):
                raise OSError(f"size/sha1 mismatch for {url}")
            dest.with_name(dest.name + ".part").replace(dest)
            return url
        except OSError:
            if attempt == 3:
                raise


def manifest_assets(path: Path) -> dict[str, list[str]]:
    """{physical bundle file: [lowercase assets]} from a 4.9/7.0 matrixmanifest bundle (see pgr_bundles.parse_manifest)."""
    return pb.parse_manifest(pb.payload(path))[1]


def resolve_50004(discovery_url: str, prefer_predownload: bool) -> tuple[list[str], str, str, str]:
    """Return (cdnList, indexFile, baseUrl, version) from a Kuro 50004 discovery index.json."""
    meta = fetch_json(discovery_url)
    cdns = [c["url"] for c in meta["cdnList"]]
    pre = (meta.get("predownload") or {}).get("resourcePacks", {}).get("default")
    live = (meta.get("resourcePacks") or {}).get("default")
    pack = pre if (prefer_predownload and pre) else (live or pre)
    if not pack:
        raise SystemExit(f"no resourcePacks.default in {discovery_url}")
    return cdns, pack["indexFile"], pack["baseUrl"], pack["version"]


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--region", required=True)
    ap.add_argument("--out", type=Path, required=True)
    ap.add_argument("--build", help="document build (default: documentPatch.defaultBuild)")
    ap.add_argument("--workers", type=int, default=8)
    ap.add_argument("--kuro-50004", action="store_true", help="resolve live/predownload package from Kuro's 50004 discovery CDN")
    ap.add_argument("--discovery-url", help="override discovery index.json URL (implies --kuro-50004)")
    ap.add_argument("--predownload", action="store_true", help="with --kuro-50004, pick predownload pack when staged")
    ap.add_argument("--no-document-patch", action="store_true", help="use package InPkgIndex only (e.g. fresh major release without document patch)")
    ap.add_argument("--only-overlay", action="store_true", help="download only bundles containing region overlay tables")
    args = ap.parse_args()

    streaming = args.out / "PGR_Data/StreamingAssets"
    use_50004 = args.kuro_50004 or bool(args.discovery_url)
    if use_50004:
        disc_url = args.discovery_url or DISCOVERY_50004.get(args.region)
        if not disc_url:
            raise SystemExit(f"no 50004 discovery URL known for region {args.region}")
        cdn_list, index_file, base_url, ver = resolve_50004(disc_url, args.predownload)
        dp = None
        build = ver
    else:
        dl = json.loads(CONFIG.read_text())["downloads"][args.region]
        cdn_list, index_file, base_url = dl["cdnList"], dl["indexFile"], dl["baseUrl"]
        dp = None if args.no_document_patch else dl.get("documentPatch")
        build = args.build or (dp["defaultBuild"] if dp else dl.get("version", "pkg"))

    ordered_cdns, launcher = select_launcher_cdn(cdn_list, index_file)
    pkg_urls = [c + base_url + "PGR_Data/StreamingAssets/resource/matrix/" for c in ordered_cdns]

    pkg_index = streaming / "resource/matrix/InPkgIndex"
    entry = launcher["PGR_Data/StreamingAssets/resource/matrix/InPkgIndex"]
    get([u + "InPkgIndex" for u in pkg_urls], pkg_index, None, entry["size"])
    assert hashlib.md5(pkg_index.read_bytes()).hexdigest() == entry["md5"], "InPkgIndex md5"
    pkg = pb.read_file_table(pkg_index)["files"]

    doc_urls: list[str] = []
    if dp and not args.no_document_patch:
        version = dp.get("versions", {}).get(build, dp["defaultVersion"])
        sums = dp["builds"][build]
        doc_urls = [f"{c}client/patch/{dp['key']}/{dp['identifier']}/{version}/standalone/Release/" for c in dp["cdns"]]
        doc_index = streaming / "document/matrix/index"
        served = get([f"{u}{build}/matrix/index" for u in doc_urls], doc_index, sums["matrixSha1"])
        if served:
            doc_urls.sort(key=lambda u: not served.startswith(u))
        doc = pb.read_file_table(doc_index)["files"]
    else:
        doc = {}

    def effective(name: str):
        """(scope, [logical, sha1, size, svn, ...]): package copy if the same sha1 ships in the package, else document."""
        p, d = pkg.get(name), doc.get(name)
        if d is None:
            return ("resource", p) if p else None
        return ("resource", p) if p and p[5] != 1 and p[1] == d[1] else ("document", d)

    def fetch(name: str):
        scope, e = effective(name)
        dest = streaming / scope / "matrix" / name
        if scope == "resource":
            get([u + name for u in pkg_urls], dest, e[1], e[2])
            assert hashlib.md5(dest.read_bytes()).hexdigest() == launcher[f"PGR_Data/StreamingAssets/resource/matrix/{name}"]["md5"], name
        else:
            get([f"{u}{e[3]}/matrix/{name}" for u in doc_urls], dest, e[1], e[2])
        return scope

    active_table = doc or pkg
    extensionless = [n for n in active_table if "." not in n]  # the one extensionless file of the matrix tree is matrixmanifest
    assert len(extensionless) == 1, extensionless
    manifest = extensionless[0]
    scope = fetch(manifest)
    overlay_set = set(OVERLAY_ASSETS)
    tables = [
        n for n, assets in manifest_assets(streaming / scope / "matrix" / manifest).items()
        if (any(a in overlay_set for a in assets) if args.only_overlay else any(a.startswith(TABLE_PREFIX) for a in assets))
    ]
    print(f"{args.region} build {build}: package {len(pkg)} / document {len(doc)} files; {len(tables)} table bundles", flush=True)
    with ThreadPoolExecutor(args.workers) as pool:
        counts = {}
        for s in pool.map(fetch, tables):
            counts[s] = counts.get(s, 0) + 1
    print("downloaded and verified:", counts)
    return 0


if __name__ == "__main__":
    sys.exit(main())
