#!/usr/bin/env python3
"""Extract PGR head portraits, portrait frames, and nameplate titles for AscNet.DiscordBridge.

Usage:
  python3 Scripts/extract_pgr_avatars.py --install "<PGR game dir>" --out .runtime/pgr-avatars
"""
from __future__ import annotations

import argparse
import csv
import io
import json
import sys
from collections import defaultdict
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent
sys.path.insert(0, str(HERE))
import pgr_bundles  # noqa: E402


def _default_content_map() -> Path | None:
    for rel in (
        "../PGR_DATA/en-7.0/bytes/client/nameplate/NameplateContentMap.json",
        "../PGR_DATA/en-4.9/bytes/client/nameplate/NameplateContentMap.json",
    ):
        cand = (ROOT / rel).resolve()
        if cand.is_file():
            return cand
    return None


def extract_head_portraits(
    install: Path, head_portrait_tsv: Path, out_dir: Path, size: int, force: bool
) -> tuple[int, int]:
    import UnityPy
    from PIL import Image

    UnityPy.set_assetbundle_decrypt_key(pgr_bundles.KEY.decode())
    portraits_dir = out_dir / "portraits"
    frames_dir = out_dir / "frames"
    portraits_dir.mkdir(parents=True, exist_ok=True)
    frames_dir.mkdir(parents=True, exist_ok=True)
    if force:
        cache_dir = out_dir / "cache"
        if cache_dir.is_dir():
            for p in cache_dir.glob("*.png"):
                p.unlink(missing_ok=True)

    resolver = pgr_bundles.Resolver(install)
    rows: list[tuple[int, int, str]] = []
    with head_portrait_tsv.open("r", encoding="utf-8-sig", newline="") as f:
        for r in csv.DictReader(f, delimiter="\t", quoting=csv.QUOTE_NONE):
            raw_id = (r.get("Id") or "").strip()
            raw_type = (r.get("Type") or "").strip()
            asset = (r.get("ImgSrc") or "").strip()
            if not raw_id.isdigit() or raw_type not in ("1", "2") or not asset:
                continue
            rows.append((int(raw_id), int(raw_type), asset.lower()))

    by_bundle: dict[Path, list[tuple[int, int, str, Path]]] = defaultdict(list)
    missing_assets: list[tuple[int, int, str]] = []
    skipped = 0
    for item_id, item_type, asset in rows:
        dest = (portraits_dir if item_type == 1 else frames_dir) / f"{item_id}.png"
        if dest.exists() and not force:
            skipped += 1
            continue
        found = resolver.find_asset(asset)
        if not found:
            missing_assets.append((item_id, item_type, asset))
            continue
        by_bundle[found[0]].append((item_id, item_type, asset, dest))

    extracted_portraits = 0
    extracted_frames = 0
    for bundle_path, items in by_bundle.items():
        env = UnityPy.load(io.BytesIO(pgr_bundles.strip_prefix(bundle_path.read_bytes())))
        by_container: dict[str, object] = {}
        by_name: dict[str, object] = {}
        for path, obj in env.container.items():
            key = path.lower()
            tname = obj.type.name
            if tname == "Sprite" or (tname == "Texture2D" and key not in by_container):
                by_container[key] = obj
        for obj in env.objects:
            tname = obj.type.name
            if tname not in ("Sprite", "Texture2D"):
                continue
            try:
                data = obj.read()
                name = getattr(data, "m_Name", "").lower()
                if name and (tname == "Sprite" or name not in by_name):
                    by_name[name] = data
            except Exception:
                continue

        for item_id, item_type, asset, dest in items:
            img = None
            obj = by_container.get(asset)
            if obj is not None:
                try:
                    img = obj.read().image
                except Exception:
                    img = None
            if img is None:
                stem = Path(asset).stem.lower()
                data = by_name.get(stem)
                if data is not None:
                    try:
                        img = data.image
                    except Exception:
                        img = None
            if img is None:
                missing_assets.append((item_id, item_type, asset))
                continue
            rgba = img.convert("RGBA")
            if size > 0 and rgba.size != (size, size):
                rgba = rgba.resize((size, size), Image.Resampling.LANCZOS)
            rgba.save(dest, format="PNG", optimize=True)
            if item_type == 1:
                extracted_portraits += 1
            else:
                extracted_frames += 1

    print(
        f"HeadPortraits extracted: {extracted_portraits} portraits, {extracted_frames} frames, "
        f"already present: {skipped}, missing: {len(missing_assets)} (total rows: {len(rows)})"
    )
    for iid, itype, a in missing_assets[:10]:
        print(f"  missing id={iid} type={itype}: {a}")
    return extracted_portraits, extracted_frames


def extract_titles(nameplate_tsv: Path, content_map_path: Path | None, out_dir: Path) -> int:
    if content_map_path is None or not content_map_path.is_file():
        print("Skipping titles.json: NameplateContentMap.json not found (pass --nameplate-content-map)")
        return 0

    raw_map = json.loads(content_map_path.read_text(encoding="utf-8"))
    content_by_id: dict[int, str] = {}
    for row in raw_map:
        rid = row.get("Id")
        text = (row.get("Text") or "").strip()
        if isinstance(rid, int) and text:
            content_by_id[rid] = text

    titles: dict[str, str] = {}
    with nameplate_tsv.open("r", encoding="utf-8-sig", newline="") as f:
        for r in csv.DictReader(f, delimiter="\t", quoting=csv.QUOTE_NONE):
            raw_id = (r.get("Id") or "").strip()
            if not raw_id.isdigit():
                continue
            raw_name_ref = (r.get("Name") or "").strip()
            name_text = content_by_id.get(int(raw_name_ref), "") if raw_name_ref.isdigit() else ""
            if "{0}" in name_text:
                continue
            title_text = ""
            for col in ("Title", "Name"):
                raw_ref = (r.get(col) or "").strip()
                if raw_ref.isdigit():
                    resolved = content_by_id.get(int(raw_ref), "")
                    if resolved and "{0}" not in resolved:
                        title_text = resolved
                        break
            if title_text:
                titles[raw_id] = title_text

    out_dir.mkdir(parents=True, exist_ok=True)
    dest = out_dir / "titles.json"
    dest.write_text(json.dumps(titles, ensure_ascii=False, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    print(f"Titles written: {len(titles)} -> {dest}")
    return len(titles)


def main() -> int:
    parser = argparse.ArgumentParser(
        description="Extract PGR head portraits, frames, and nameplate titles for AscNet.DiscordBridge."
    )
    parser.add_argument("--install", type=Path, required=True, help="Path to installed PGR game directory")
    parser.add_argument(
        "--head-portrait-tsv",
        type=Path,
        default=ROOT / "Resources/table/share/headportrait/HeadPortrait.tsv",
        help="Path to HeadPortrait.tsv",
    )
    parser.add_argument(
        "--nameplate-tsv",
        type=Path,
        default=ROOT / "Resources/table/share/nameplate/Nameplate.tsv",
        help="Path to Nameplate.tsv",
    )
    parser.add_argument(
        "--nameplate-content-map",
        type=Path,
        default=_default_content_map(),
        help="Path to NameplateContentMap.json",
    )
    parser.add_argument("--out", type=Path, default=ROOT / ".runtime/pgr-avatars", help="Output directory")
    parser.add_argument("--size", type=int, default=128, help="Output PNG width/height in pixels (0 = original)")
    parser.add_argument("--force", action="store_true", help="Re-extract existing PNGs")
    args = parser.parse_args()

    extract_head_portraits(args.install, args.head_portrait_tsv, args.out, args.size, args.force)
    extract_titles(args.nameplate_tsv, args.nameplate_content_map, args.out)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
