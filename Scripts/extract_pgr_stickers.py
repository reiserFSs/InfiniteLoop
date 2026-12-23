#!/usr/bin/env python3
"""Extract PGR chat stickers (Emoji.tsv) as PNGs from an installed client for AscNet.DiscordBridge.

Usage:
  python3 Scripts/extract_pgr_stickers.py --install "<PGR game dir>" --out .runtime/pgr-stickers
"""
from __future__ import annotations

import argparse
import csv
import io
import sys
from collections import defaultdict
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import pgr_bundles  # noqa: E402


def extract_stickers(install: Path, emoji_tsv: Path, out_dir: Path, max_size: int, force: bool) -> int:
    import UnityPy

    UnityPy.set_assetbundle_decrypt_key(pgr_bundles.KEY.decode())
    out_dir.mkdir(parents=True, exist_ok=True)

    resolver = pgr_bundles.Resolver(install)
    rows: list[tuple[int, str]] = []
    with emoji_tsv.open("r", encoding="utf-8-sig", newline="") as f:
        for r in csv.DictReader(f, delimiter="\t", quoting=csv.QUOTE_NONE):
            raw_id = (r.get("Id") or "").strip()
            asset = (r.get("BigIcon") or r.get("Path") or "").strip()
            if not raw_id.isdigit() or not asset:
                continue
            rows.append((int(raw_id), asset.lower()))

    # Group by physical bundle path so each UnityFS bundle is loaded only once.
    by_bundle: dict[Path, list[tuple[int, str]]] = defaultdict(list)
    missing_assets: list[tuple[int, str]] = []
    skipped = 0
    for emoji_id, asset in rows:
        dest = out_dir / f"{emoji_id}.png"
        if dest.exists() and not force:
            skipped += 1
            continue
        found = resolver.find_asset(asset)
        if not found:
            missing_assets.append((emoji_id, asset))
            continue
        by_bundle[found[0]].append((emoji_id, asset))

    extracted = 0
    for bundle_path, items in by_bundle.items():
        env = UnityPy.load(io.BytesIO(pgr_bundles.strip_prefix(bundle_path.read_bytes())))
        # Map lowercased container path -> preferred object (Sprite > Texture2D).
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

        for emoji_id, asset in items:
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
                missing_assets.append((emoji_id, asset))
                continue
            if max_size > 0 and (img.width > max_size or img.height > max_size):
                img.thumbnail((max_size, max_size))
            img.save(out_dir / f"{emoji_id}.png", format="PNG", optimize=True)
            extracted += 1

    print(
        f"Stickers extracted: {extracted}, already present: {skipped}, missing: {len(missing_assets)} (total rows: {len(rows)})"
    )
    if missing_assets:
        for eid, a in missing_assets[:10]:
            print(f"  missing {eid}: {a}")
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description="Extract PGR chat sticker PNGs from an installed client.")
    parser.add_argument("--install", type=Path, required=True, help="Path to installed PGR game directory")
    parser.add_argument(
        "--emoji-tsv",
        type=Path,
        default=HERE.parent / "Resources/table/share/chat/Emoji.tsv",
        help="Path to Emoji.tsv",
    )
    parser.add_argument("--out", type=Path, default=HERE.parent / ".runtime/pgr-stickers", help="Output directory")
    parser.add_argument("--max-size", type=int, default=192, help="Max width/height in pixels (0 = original)")
    parser.add_argument("--force", action="store_true", help="Re-extract existing PNGs")
    args = parser.parse_args()
    return extract_stickers(args.install, args.emoji_tsv, args.out, args.max_size, args.force)


if __name__ == "__main__":
    raise SystemExit(main())
