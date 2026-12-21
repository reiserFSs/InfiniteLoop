#!/usr/bin/env python3
"""Import curated GrayRavens meta builds into Resources/Configs/meta_builds.json.

Fetches all `Build:*` pages (namespace 3004, following redirects) from grayravens.com's
MediaWiki API and maps every character, weapon, weapon resonance, memory, harmony 2pc,
memory resonance, and recommended CUB to authoritative table IDs from Resources/table/
and en-7.0 JSON exports (for localized display names absent from TSVs).

Usage:
  python3 Scripts/import_grayravens_builds.py [--en-data /Volumes/Lucia/PGR-native-research/PGR_DATA/en-7.0/bytes] [--out Resources/Configs/meta_builds.json]
"""
from __future__ import annotations

import argparse
import csv
import json
import re
import sys
import urllib.parse
import urllib.request
from collections import defaultdict
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
DEFAULT_EN_DATA = Path("/Volumes/Lucia/PGR-native-research/PGR_DATA/en-7.0/bytes")
DEFAULT_OUT = ROOT / "Resources/Configs/meta_builds.json"
WIKI_API = "https://grayravens.com/w/api.php"

PRESET_ORDER = ("endgame", "ppc", "wz", "support", "affix", "highdiff")

# Explicit wiki-title / Frame -> Character.tsv TradeName aliases (lowercase keys).
FRAME_ALIASES = {
    "brs": "BLACK★ROCK SHOOTER",
    "black rock shooter": "BLACK★ROCK SHOOTER",
    "black★rock shooter": "BLACK★ROCK SHOOTER",
    "2b": "2B",
    "9s": "9S",
    "a2": "A2",
    "xxi": "XXI",
    "no. 21: xxi": "XXI",
    "no.21: xxi": "XXI",
    "feral scent": "Feral",
    "empyreus": "Empyrea",
    "abystigma": "Stigmata",
    "veiled star": "Starveil",
    "auberge": "Pianissimo",
    "solaeter": "Solacetune",
    "radiant daybreak": "Startrail",
    "remote star": "Hyperreal",
    "ornate bell": "Pianissimo",
    "theatrical flame": "Pyroath",
    "flare": "Pyroath",
}

# Explicit memory suit name aliases (lowercase wiki -> lowercase EquipSuit.Name).
SUIT_ALIASES = {
    "heisen": "heisen",
    "darwin": "darwin",
    "cottie": "cottie",
    "da vinci": "da vinci",
    "catherine": "catherine",
    "einsteina": "einsteina",
    "guinevere": "guinevere",
    "gloria": "gloria",
    "philip ii": "philip ii",
    "philip": "philip ii",
    "samantha": "samantha",
    "patton": "patton",
    "hannah": "hannah",
    "shakespeare": "shakespeare",
    "flamel": "flamel",
    "frederick": "frederick",
    "chen jiyuan": "chen jiyuan",
    "zu wenyuan": "zu wenyuan",
    "zuwen yuan": "zu wenyuan",
    "bathlon": "bathlon",
    "tifa": "tifa",
    "condelina": "condelina",
    "erwin": "erwin",
    "aife": "aife",
    "ike": "ike",
    "richelieu": "richelieu",
    "mozart": "mozart",
    "voltaire": "voltaire",
    "lanchester": "lanchester",
    "barton": "patton",
    "batten": "patton",
    "marcco": "marco",
    "alphons": "alphonse",
    "irene": "aline",
    "aisha": "isabel",
    "koya": "koya",
    "wu'an": "wu'an",
    "wuan": "wu'an",
    "alisa": "alisa",
    "signa": "signa",
    "seraphine": "seraphine",
    "liston": "liston",
    "turing": "turing",
    "bohr": "bohr",
    "charlotte": "charlotte",
    "dante": "dante",
    "vergil": "vergil",
    "klein": "klein",
    "diesel": "diesel",
    "jiyuan": "chen jiyuan",
    "heraclitus": "heraclitus",
    "wilde": "wilde",
    "jeanne": "jeanne",
    "barcel": "barcel",
    "alphonse": "alphonse",
    "francesca": "francesca",
    "cleopatra": "cleopatra",
    "patsy": "patsy",
    "nina": "nina",
    "kaine": "kainé",
    "kainé": "kainé",
    "emil": "emil",
    "jean": "jean",
    "natasha": "natasha",
    "alice": "alice",
    "evelyn": "evelyn",
    "elizabeth": "elizabeth",
    "adolf": "cottie",
    "adolph": "cottie",
    "litvin": "litvin",
    "li shu": "li shu",
    "huxley": "huxley",
}

AFFIX_KEYWORDS = (
    "plasma beam", "ultima slash", "glaciation", "ignition", "raydiance",
    "darkflow", "true slash", "ionization", "disruption", "electro",
    "nihil", "affix", "burn", "freeze", "frost", "bleed", "slash",
    "combustion", "disintegration", "umbra", "void",
)

# AttribPool.tsv IDs for 6-star memory resonances (PoolId 7).
ATTRIB_HP_ATK = 30    # Ex - Tactical Adjustment (HP +75, ATK +15)
ATTRIB_HP_CRIT = 31   # Ex - Precision Action (HP +75, CRIT +15)
ATTRIB_ATK_DEF = 32   # Ex - Enhanced Power (ATK +15, DEF +23)
ATTRIB_ATK_CRIT = 33  # Ex - Precision Attack (ATK +15, CRIT +15)

# CharacterSkillType.json Type IDs.
SKILL_TYPE_MAP = [
    ("red orb", 1),
    ("yellow orb", 2),
    ("blue orb", 3),
    ("basic attack", 4),
    ("basic atk", 4),
    ("signature move", 5),
    ("signature", 5),
    ("ult", 5),
    ("qte", 6),
    ("core passive", 7),
    ("core", 7),
    ("leader", 8),
    ("class skill", 9),
    ("class passive", 9),
    ("class", 9),
]


def load_tsv(rel_path: str) -> list[dict[str, str]]:
    with open(ROOT / rel_path, encoding="utf-8", newline="") as f:
        return list(csv.DictReader(f, delimiter="\t"))


def norm(s: str) -> str:
    s = s.lower().strip()
    s = re.sub(r"[`'’]", "'", s)
    s = re.sub(r"\s+", " ", s)
    return s


def norm_compact(s: str) -> str:
    s = norm(s)
    s = re.sub(r"[\s_\-'\(\):·—]+", "", s)
    return s


def strip_wiki_markup(s: str) -> str:
    s = re.sub(r"<!--.*?-->", "", s, flags=re.S)
    s = re.sub(r"<ref[^>]*>.*?</ref>", "", s, flags=re.S | re.I)
    s = re.sub(r"<[^>]+>", " ", s)
    s = re.sub(r"\{\{[^|{}]+\|([^{}|]+)\}\}", r"\1", s)
    s = re.sub(r"\[\[(?:[^|\]]*\|)?([^\]]+)\]\]", r"\1", s)
    s = s.replace("'''", "").replace("''", "")
    s = re.sub(r"\s+", " ", s).strip()
    return s


def wiki_api(params: dict) -> dict:
    url = WIKI_API + "?" + urllib.parse.urlencode({**params, "format": "json"})
    req = urllib.request.Request(url, headers={"User-Agent": "AscNet-BuildImporter/1.0"})
    with urllib.request.urlopen(req, timeout=30) as r:
        return json.loads(r.read().decode("utf-8"))


def fetch_all_build_pages() -> dict[str, str]:
    titles: list[str] = []
    cont: dict = {}
    while True:
        params = {"action": "query", "list": "allpages", "apnamespace": 3004, "aplimit": 200, "apfilterredir": "nonredirects", **cont}
        res = wiki_api(params)
        titles.extend(p["title"] for p in res["query"]["allpages"])
        if "continue" in res:
            cont = res["continue"]
        else:
            break

    contents: dict[str, str] = {}
    for i in range(0, len(titles), 35):
        batch = "|".join(titles[i:i + 35])
        res = wiki_api({"action": "query", "titles": batch, "prop": "revisions", "rvprop": "content", "redirects": 1})
        for p in res["query"]["pages"].values():
            revs = p.get("revisions")
            if revs and "{{memory build" in revs[0]["*"].lower():
                contents[p["title"]] = revs[0]["*"]
    return contents


def parse_memory_build_block(wikitext: str) -> tuple[str, list[dict]]:
    text = re.sub(r"<!--.*?-->", "", wikitext, flags=re.S)
    m = re.search(r"\{\{\s*Memory Build\b(.*?)\n\}\}", text, flags=re.S | re.I)
    if not m:
        return "", []
    body = m.group(1)

    fields: dict[str, str] = {}
    # Split on leading | key = value lines inside template.
    cur_key = None
    cur_val: list[str] = []
    for line in body.splitlines():
        km = re.match(r"^\|\s*([^=]+?)\s*=\s*(.*)$", line)
        if km and km.group(1).strip() != "-":
            if cur_key is not None:
                fields[norm(cur_key)] = "\n".join(cur_val).strip()
            cur_key = km.group(1).strip()
            cur_val = [km.group(2)]
        elif line.strip().startswith("|-"):
            if cur_key is not None:
                fields[norm(cur_key)] = "\n".join(cur_val).strip()
                cur_key = None
                cur_val = []
        elif cur_key is not None:
            cur_val.append(line)
    if cur_key is not None:
        fields[norm(cur_key)] = "\n".join(cur_val).strip()

    frame = strip_wiki_markup(fields.get("frame", ""))
    # Find all build indices present.
    indices: set[int] = set()
    for k in fields:
        bm = re.match(r"build\s*(\d+)\s*(?:name|_memory1|_memory\s*1)", k)
        if bm:
            indices.add(int(bm.group(1)))

    builds: list[dict] = []
    for idx in sorted(indices):
        def fget(*keys: str) -> str:
            for k in keys:
                if k in fields and fields[k].strip():
                    return fields[k].strip()
            return ""

        name = strip_wiki_markup(fget(f"build {idx} name", f"build{idx} name"))
        mems: list[str] = []
        for slot in range(1, 7):
            raw_m = fget(f"build{idx}_memory{slot}", f"build {idx}_memory{slot}", f"build{idx} memory{slot}", f"build {idx} memory{slot}")
            mems.append(strip_wiki_markup(raw_m))
        if not any(mems):
            continue

        details_raw = fget(f"build{idx}_memory_details", f"build {idx}_memory_details", f"build{idx} memory details", f"build {idx} memory details")
        harmony = ""
        # Match [[Suit]] {{o|x2}} or [[Suit]] x2 with orange/harmony marker
        hm = re.search(r"\[\[(?:[^|\]]*\|)?([^\]]+)\]\]\s*\{\{\s*[a-z]\s*\|\s*x?\s*2\s*\}\}", details_raw, flags=re.I)
        if hm:
            harmony = hm.group(1).strip()
        else:
            # Fallback: last [[Suit]] x2 after a second slash
            parts = [p for p in details_raw.split("/") if p.strip()]
            if len(parts) >= 3:
                pm = re.search(r"\[\[(?:[^|\]]*\|)?([^\]]+)\]\]", parts[-1])
                if pm:
                    harmony = pm.group(1).strip()

        top_name = strip_wiki_markup(fget(f"build {idx} top resonance name", f"build{idx} top resonance name"))
        top_eff = strip_wiki_markup(fget(f"build {idx} top resonance effect", f"build{idx} top resonance effect"))
        bot_name = strip_wiki_markup(fget(f"build {idx} bottom resonance name", f"build{idx} bottom resonance name"))
        bot_eff = strip_wiki_markup(fget(f"build {idx} bottom resonance effect", f"build{idx} bottom resonance effect"))
        notes = strip_wiki_markup(fget(f"build {idx} key notes", f"build{idx} key notes"))
        usage = strip_wiki_markup(fget(f"build {idx} usage", f"build{idx} usage"))
        details = strip_wiki_markup(fget(f"build {idx} details", f"build{idx} details"))

        builds.append({
            "index": idx,
            "name": name or f"Build {idx}",
            "memories": mems,
            "harmony": harmony,
            "top_name": top_name,
            "top_eff": top_eff,
            "bot_name": bot_name,
            "bot_eff": bot_eff,
            "hypertune": "hypertune" in notes.lower() or "hypertune" in details.lower(),
            "usage": usage,
            "notes": notes,
        })
    return frame, builds


def parse_weapon_resonances(wikitext: str) -> list[str]:
    text = re.sub(r"<!--.*?-->", "", wikitext, flags=re.S)
    m = re.search(r"Weapon Resonance.*$", text, flags=re.S | re.I)
    if not m:
        return []
    sec = m.group(0)
    items: list[tuple[int, str]] = []
    for tm in re.finditer(r"\|\s*Title\s*=\s*(\d+)\.\s*([^\n|]+)", sec):
        items.append((int(tm.group(1)), strip_wiki_markup(tm.group(2))))
    if not items:
        return []
    items.sort(key=lambda x: x[0])
    return [name for _, name in items]


def classify_preset_tags(build: dict, all_builds: list[dict]) -> list[str]:
    tags: list[str] = []
    n = build["name"].lower()
    u = build["usage"].lower()
    d = build["notes"].lower()
    combined = f"{n} {d}"

    if any(k in n for k in AFFIX_KEYWORDS):
        tags.append("affix")
    if "pain cage" in n or "ppc" in n:
        tags.append("ppc")
    if "war zone" in n or re.search(r"\bwz\b", n):
        tags.append("wz")
    if any(k in n for k in ("support", "qte", "sub-dps", "sub dps", "da vinci", "dv")):
        tags.append("support")
    if any(k in n for k in ("high difficulty", "norman", "babel", "stronghold")) or "high difficulty" in u:
        tags.append("highdiff")

    # Prefer non-affix "main build" / "dps set" / "main dps" as primary endgame tag.
    return tags


def pick_endgame_index(builds: list[dict]) -> int:
    # Priority: exact "main build", then contains "main build", then "dps set"/"main dps", else first.
    for i, b in enumerate(builds):
        n = b["name"].lower().strip()
        if n in ("main build", "main dps"):
            return i
    for i, b in enumerate(builds):
        n = b["name"].lower()
        if "main build" in n and "affix" not in n:
            return i
    for i, b in enumerate(builds):
        n = b["name"].lower()
        if n in ("dps set", "dps", "support", "support build"):
            return i
    return 0


def parse_csv_ints(row: dict[str, str], prefix: str, count: int) -> list[int]:
    out: list[int] = []
    for i in range(1, count + 1):
        val = row.get(f"{prefix}[{i}]", "").strip()
        if val:
            out.append(int(val))
    return out


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--en-data", type=Path, default=DEFAULT_EN_DATA)
    ap.add_argument("--out", type=Path, default=DEFAULT_OUT)
    args = ap.parse_args()

    # --- Load authoritative game tables ---
    characters = load_tsv("Resources/table/share/character/Character.tsv")
    char_by_id = {int(r["Id"]): r for r in characters}
    ownable_ids = {
        int(r["Id"]) for r in characters
        if r.get("Type") in ("1", "2") and int(r["Id"]) > 0
    }
    # Index characters by trade name & log name.
    char_by_trade: dict[str, list[int]] = defaultdict(list)
    char_by_log: dict[str, int] = {}
    for r in characters:
        cid = int(r["Id"])
        if cid not in ownable_ids:
            continue
        trade = norm(r["TradeName"])
        log = norm(r["LogName"])
        char_by_trade[trade].append(cid)
        char_by_log[log] = cid

    equips = load_tsv("Resources/table/share/equip/Equip.tsv")
    equip_by_id = {int(r["Id"]): r for r in equips}
    suit_site_to_equip: dict[tuple[int, int], int] = {}
    six_star_suits: set[int] = set()
    weapons_by_char: dict[int, list[dict[str, str]]] = defaultdict(list)
    weapons_by_type: dict[int, list[dict[str, str]]] = defaultdict(list)
    for r in equips:
        eid = int(r["Id"])
        site = int(r["Site"] or 0)
        qual = int(r["Quality"] or 0)
        suit = int(r["SuitId"] or 0)
        if site == 0:
            if r["CharacterId"] and int(r["CharacterId"]) > 0:
                weapons_by_char[int(r["CharacterId"])].append(r)
            weapons_by_type[int(r["Type"] or 0)].append(r)
        elif suit > 0 and 1 <= site <= 6:
            if qual == 6:
                six_star_suits.add(suit)
            prev = suit_site_to_equip.get((suit, site))
            if prev is None or qual > int(equip_by_id[prev]["Quality"] or 0) or (
                qual == int(equip_by_id[prev]["Quality"] or 0) and eid > prev
            ):
                suit_site_to_equip[(suit, site)] = eid

    equip_res_by_id = {int(r["Id"]): r for r in load_tsv("Resources/table/share/equip/EquipResonance.tsv")}
    attrib_pool_entries: dict[int, set[int]] = defaultdict(set)
    for r in load_tsv("Resources/table/share/attrib/AttribPool.tsv"):
        attrib_pool_entries[int(r["PoolId"])].add(int(r["Id"]))

    overrun_weapons: set[int] = {int(r["WeaponId"]) for r in load_tsv("Resources/table/share/equip/WeaponOverrun.tsv")}
    awake_equips: set[int] = {int(r["Id"]) for r in load_tsv("Resources/table/share/equip/EquipAwake.tsv")}

    # WeaponSkillPool: (poolId, charId) -> [skillId...]
    wskill_pool: dict[tuple[int, int], list[int]] = defaultdict(list)
    for r in load_tsv("Resources/table/share/equip/WeaponSkillPool.tsv"):
        key = (int(r["PoolId"]), int(r["CharacterId"]))
        for i in range(1, 17):
            v = r.get(f"SkillId[{i}]", "").strip()
            if v and int(v) > 0:
                wskill_pool[key].append(int(v))

    # CharacterSkill / Group / Pool / Type
    char_skill_groups: dict[int, list[int]] = {}
    for r in load_tsv("Resources/table/share/character/skill/CharacterSkill.tsv"):
        cid = int(r["CharacterId"])
        char_skill_groups[cid] = [int(r[f"SkillGroupId[{i}]"]) for i in range(1, 17) if r.get(f"SkillGroupId[{i}]", "").strip()]

    group_to_skills: dict[int, list[int]] = {}
    for r in load_tsv("Resources/table/share/character/skill/CharacterSkillGroup.tsv"):
        gid = int(r["Id"])
        group_to_skills[gid] = [int(r[f"SkillId[{i}]"]) for i in range(0, 3) if r.get(f"SkillId[{i}]", "").strip()]

    char_skill_pool: dict[int, list[int]] = defaultdict(list)
    for r in load_tsv("Resources/table/share/character/skill/CharacterSkillPool.tsv"):
        char_skill_pool[int(r["PoolId"])].append(int(r["SkillId"]))

    # TeamRecommendBaseCharacter: highest investment row per character
    tr_by_char: dict[int, dict[str, str]] = {}
    for r in load_tsv("Resources/table/share/teamrecommend/TeamRecommendBaseCharacter.tsv"):
        cid = int(r["CharacterId"])
        prev = tr_by_char.get(cid)
        if prev is None or (int(r["CharacterQualityStar"] or 0), int(r["Id"])) > (int(prev["CharacterQualityStar"] or 0), int(prev["Id"])):
            tr_by_char[cid] = r

    # Partner.tsv recommended CUB
    partner_by_char: dict[int, int] = {}
    partner_skills: set[int] = {int(r["PartnerId"]) for r in load_tsv("Resources/table/share/partner/PartnerSkill.tsv")}
    for r in load_tsv("Resources/table/share/partner/Partner.tsv"):
        pid = int(r["Id"])
        rcid = int(r["RecommendCharacterId"] or 0)
        if rcid > 0 and pid in partner_skills:
            # Keep newest/highest id if multiple exist
            partner_by_char[rcid] = max(partner_by_char.get(rcid, 0), pid)

    # en-7.0 JSON localized lookup tables
    ws_json = json.loads((args.en_data / "share/equip/WeaponSkill.json").read_text(encoding="utf-8"))
    wskill_name_to_ids: dict[str, list[int]] = defaultdict(list)
    wskill_id_to_name: dict[int, str] = {}
    for r in ws_json:
        nm = norm(r.get("Name", ""))
        sid = int(r["Id"])
        wskill_id_to_name[sid] = r.get("Name", "")
        if nm:
            wskill_name_to_ids[nm].append(sid)

    suit_json = json.loads((args.en_data / "share/equip/EquipSuit.json").read_text(encoding="utf-8"))
    suit_name_to_id: dict[str, int] = {}
    suit_compact_to_id: dict[str, int] = {}
    suit_id_to_name: dict[int, str] = {}
    for r in suit_json:
        sid = int(r["Id"])
        nm = norm(r.get("Name", ""))
        suit_id_to_name[sid] = r.get("Name", "")
        if sid > 0 and nm and nm != "n/a":
            # Prefer 6-star suit if duplicate names exist
            prev = suit_name_to_id.get(nm)
            if prev is None or (sid in six_star_suits and prev not in six_star_suits) or (
                (sid in six_star_suits) == (prev in six_star_suits) and sid > prev
            ):
                suit_name_to_id[nm] = sid
            cnm = norm_compact(nm)
            cprev = suit_compact_to_id.get(cnm)
            if cprev is None or (sid in six_star_suits and cprev not in six_star_suits) or (
                (sid in six_star_suits) == (cprev in six_star_suits) and sid > cprev
            ):
                suit_compact_to_id[cnm] = sid

    skill_type_json = json.loads((args.en_data / "share/character/skill/CharacterSkillType.json").read_text(encoding="utf-8"))
    skill_id_to_type: dict[int, int] = {int(r["Id"]): int(r["Type"]) for r in skill_type_json}

    # --- Helpers ---
    def resolve_char_id(frame_name: str, page_title: str) -> int | None:
        raw_title = page_title.split(":", 1)[1].strip() if ":" in page_title else page_title
        candidates = [frame_name, raw_title]
        for c in candidates:
            nc = norm(c)
            if nc in FRAME_ALIASES:
                nc = norm(FRAME_ALIASES[nc])
            if nc in char_by_log:
                return char_by_log[nc]
            ids = char_by_trade.get(nc)
            if ids:
                return max(ids)
            # Check substring match if exact trade name differs slightly
            for trade, tids in char_by_trade.items():
                if trade and (nc == trade or nc.endswith(": " + trade)):
                    return max(tids)
        return None

    def resolve_suit_id(name: str) -> int | None:
        if not name:
            return None
        cleaned = re.sub(r"\s*[\(_]\s*memory\s*\)?$", "", name.strip(), flags=re.I)
        cleaned = cleaned.replace("_", " ").strip()
        n = norm(cleaned)
        n = SUIT_ALIASES.get(n, n)
        if n in suit_name_to_id:
            return suit_name_to_id[n]
        cn = norm_compact(n)
        if cn in suit_compact_to_id:
            return suit_compact_to_id[cn]
        return None

    def resolve_weapon_id(cid: int) -> int:
        tr = tr_by_char.get(cid)
        if tr and int(tr.get("WeaponId") or 0) > 0:
            wid = int(tr["WeaponId"])
            eq = equip_by_id.get(wid)
            if eq and int(eq["Site"] or 0) == 0 and int(eq["Type"] or 0) == int(char_by_id[cid]["EquipType"] or 0):
                return wid
        # Signature 6* weapon matching CharacterId
        sig = [r for r in weapons_by_char.get(cid, []) if int(r["Quality"] or 0) == 6]
        if sig:
            return max(int(r["Id"]) for r in sig)
        # Fallback: highest-quality weapon matching EquipType & usable by character
        etype = int(char_by_id[cid]["EquipType"] or 0)
        cands = [
            r for r in weapons_by_type.get(etype, [])
            if int(r["CharacterId"] or 0) in (0, cid)
        ]
        # Prefer weapon with WeaponOverrun and 6*
        cands.sort(key=lambda r: (
            int(r["Id"]) in overrun_weapons,
            int(r["Quality"] or 0),
            int(r["CharacterId"] or 0) == cid,
            int(r["Id"]),
        ), reverse=True)
        return int(cands[0]["Id"]) if cands else 0

    def resolve_weapon_resonances(cid: int, wid: int, wiki_titles: list[str]) -> list[int]:
        er = equip_res_by_id.get(wid)
        if not er:
            return []
        result: list[int] = []
        used: set[int] = set()
        for slot_idx in range(1, 4):
            pool_id_s = er.get(f"WeaponSkillPoolId[{slot_idx}]", "").strip()
            if not pool_id_s:
                continue
            pool_id = int(pool_id_s)
            allowed = wskill_pool.get((pool_id, cid), [])
            if not allowed:
                continue
            allowed_set = set(allowed)
            chosen = 0
            for title in wiki_titles:
                nt = norm(title)
                for cand in wskill_name_to_ids.get(nt, []):
                    if cand in allowed_set and cand not in used:
                        chosen = cand
                        break
                if chosen:
                    break
            if not chosen:
                # Pad with first unused valid skill in pool
                chosen = next((s for s in allowed if s not in used), allowed[0])
            result.append(chosen)
            used.add(chosen)
        return result

    def character_owned_pool_skills(cid: int, pool_id: int) -> list[int]:
        owned: set[int] = set()
        for gid in char_skill_groups.get(cid, []):
            owned.update(group_to_skills.get(gid, []))
        return [s for s in char_skill_pool.get(pool_id, []) if s in owned]

    def resolve_memory_resonance(cid: int, mem_id: int, slot: int, eff_text: str, name_text: str, is_phys: bool) -> dict | None:
        er = equip_res_by_id.get(mem_id)
        if not er:
            return None
        attrib_pool_s = er.get(f"AttribPoolId[{slot}]", "").strip()
        skill_pool_s = er.get(f"CharacterSkillPoolId[{slot}]", "").strip()
        attrib_pool = int(attrib_pool_s) if attrib_pool_s else 0
        skill_pool = int(skill_pool_s) if skill_pool_s else 0
        valid_attribs = attrib_pool_entries.get(attrib_pool, set())
        valid_skills = character_owned_pool_skills(cid, skill_pool) if skill_pool > 0 else []

        combined = norm(f"{eff_text} {name_text}")
        # Check for skill resonance keywords first when skill pool exists.
        if valid_skills:
            # Handle multi-option like "Core Passive +1 / Signature Move Level +1" by picking first listed.
            first_part = norm(eff_text.split("/")[0]) if eff_text else combined
            for label, stype in SKILL_TYPE_MAP:
                if label in first_part:
                    match = next((s for s in valid_skills if skill_id_to_type.get(s) == stype), 0)
                    if match:
                        return {"type": 2, "id": match}
            # Fallback to whole combined text if first_part didn't match
            for label, stype in SKILL_TYPE_MAP:
                if label in combined:
                    match = next((s for s in valid_skills if skill_id_to_type.get(s) == stype), 0)
                    if match:
                        return {"type": 2, "id": match}

        # Check for stat resonance (AttribPool).
        if valid_attribs:
            if "crit" in combined and "atk" in combined and ATTRIB_ATK_CRIT in valid_attribs:
                return {"type": 1, "id": ATTRIB_ATK_CRIT}
            if "def" in combined and "atk" in combined and ATTRIB_ATK_DEF in valid_attribs:
                return {"type": 1, "id": ATTRIB_ATK_DEF}
            if "hp" in combined and "atk" in combined and ATTRIB_HP_ATK in valid_attribs:
                return {"type": 1, "id": ATTRIB_HP_ATK}
            if "crit" in combined and "hp" in combined and ATTRIB_HP_CRIT in valid_attribs:
                return {"type": 1, "id": ATTRIB_HP_CRIT}
            if "any atk" in combined or "atk" in combined:
                pref = ATTRIB_ATK_CRIT if is_phys else ATTRIB_HP_ATK
                if pref in valid_attribs:
                    return {"type": 1, "id": pref}
            # Default valid stat in pool
            for pref in (ATTRIB_ATK_CRIT if is_phys else ATTRIB_HP_ATK, ATTRIB_HP_ATK, ATTRIB_ATK_CRIT):
                if pref in valid_attribs:
                    return {"type": 1, "id": pref}
            return {"type": 1, "id": min(valid_attribs)}

        if valid_skills:
            return {"type": 2, "id": valid_skills[0]}
        return None

    # --- Fetch & parse GrayRavens ---
    print("Fetching GrayRavens Build:* pages...", flush=True)
    pages = fetch_all_build_pages()
    print(f"Fetched {len(pages)} Build:* pages with {{Memory Build}}.", flush=True)

    output_chars: dict[str, dict] = {}
    unmatched_pages: list[str] = []
    skipped_builds: list[str] = []

    for title in sorted(pages):
        wikitext = pages[title]
        frame, raw_builds = parse_memory_build_block(wikitext)
        cid = resolve_char_id(frame, title)
        if cid is None:
            unmatched_pages.append(f"{title} (Frame={frame!r})")
            continue
        if not raw_builds:
            continue

        crow = char_by_id[cid]
        is_phys = int(crow.get("Element") or 0) == 1
        wid = resolve_weapon_id(cid)
        wres_titles = parse_weapon_resonances(wikitext)
        wres_ids = resolve_weapon_resonances(cid, wid, wres_titles)
        has_overrun = wid in overrun_weapons
        partner_id = partner_by_char.get(cid, 0)

        resolved_builds: list[dict] = []
        for b in raw_builds:
            mem_ids: list[int] = []
            ok = True
            for site, mname in enumerate(b["memories"], start=1):
                sid = resolve_suit_id(mname)
                eid = suit_site_to_equip.get((sid, site)) if sid else None
                if not eid:
                    skipped_builds.append(f"{title} / {b['name']}: unknown memory slot {site} {mname!r}")
                    ok = False
                    break
                mem_ids.append(eid)
            if not ok:
                continue

            harmony_suit = 0
            if b["harmony"] and has_overrun:
                hsid = resolve_suit_id(b["harmony"])
                if hsid and hsid in six_star_suits:
                    harmony_suit = hsid

            top_res_list: list[dict | None] = []
            bot_res_list: list[dict | None] = []
            for mid in mem_ids:
                top_res_list.append(resolve_memory_resonance(cid, mid, 1, b["top_eff"], b["top_name"], is_phys))
                bot_res_list.append(resolve_memory_resonance(cid, mid, 2, b["bot_eff"], b["bot_name"], is_phys))

            # Build summary string for /account presets
            suit_counts: dict[str, int] = defaultdict(int)
            for mid in mem_ids:
                sname = suit_id_to_name.get(int(equip_by_id[mid]["SuitId"]), str(mid))
                suit_counts[sname] += 1
            mem_summary = " / ".join(f"{k} x{v}" for k, v in sorted(suit_counts.items(), key=lambda x: (-x[1], x[0])))
            if harmony_suit:
                mem_summary += f" + {suit_id_to_name.get(harmony_suit, str(harmony_suit))} x2 (Harmony)"

            resolved_builds.append({
                "raw": b,
                "preset": {
                    "name": b["name"],
                    "source": "grayravens",
                    "weaponId": wid,
                    "weaponResonanceIds": wres_ids,
                    "overrunSuitId": harmony_suit,
                    "memoryIds": mem_ids,
                    "topResonances": [r for r in top_res_list if r],
                    "bottomResonances": [r for r in bot_res_list if r],
                    "hypertune": all(mid in awake_equips for mid in mem_ids),
                    "partnerTemplateId": partner_id,
                    "summary": mem_summary,
                },
            })

        if not resolved_builds:
            continue

        # Assign preset tags
        presets_map: dict[str, dict] = {}
        endgame_idx = pick_endgame_index([rb["raw"] for rb in resolved_builds])
        presets_map["endgame"] = resolved_builds[endgame_idx]["preset"]

        for rb in resolved_builds:
            tags = classify_preset_tags(rb["raw"], [x["raw"] for x in resolved_builds])
            for tag in tags:
                presets_map.setdefault(tag, rb["preset"])

        output_chars[str(cid)] = {
            "name": crow["LogName"],
            "wikiPage": title,
            "presets": {k: presets_map[k] for k in PRESET_ORDER if k in presets_map},
        }

    # --- Report coverage ---
    missing_ownable = sorted(cid for cid in ownable_ids if str(cid) not in output_chars)
    print(f"\nMatched {len(output_chars)}/{len(ownable_ids)} ownable characters to GrayRavens.")
    if unmatched_pages:
        print(f"Unmatched wiki pages ({len(unmatched_pages)}):")
        for u in unmatched_pages:
            print("  -", u)
    if skipped_builds:
        print(f"Skipped builds ({len(skipped_builds)}):")
        for s in skipped_builds[:20]:
            print("  -", s)
        if len(skipped_builds) > 20:
            print(f"  ... (+{len(skipped_builds)-20} more)")
    if missing_ownable:
        print(f"Ownable characters falling back to TeamRecommendBaseCharacter ({len(missing_ownable)}):")
        for cid in missing_ownable:
            print(f"  - {cid}: {char_by_id[cid]['LogName']}")

    payload = {
        "schemaVersion": 1,
        "source": "grayravens.com (Build:* namespace 3004)",
        "presetTags": list(PRESET_ORDER),
        "characters": {k: output_chars[k] for k in sorted(output_chars, key=lambda x: int(x))},
    }
    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text(json.dumps(payload, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print(f"\nWrote {args.out}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
