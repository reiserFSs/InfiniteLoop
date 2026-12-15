"""Re-import 7.0 client tables onto the existing server TSV schemas.

Compares the staged 4.9 install tables (../PGR_DATA/en-4.9/bytes) with the staged 7.0 install
tables (../PGR_DATA/en-7.0/bytes) and, for every runtime TSV that has a same-path source in both,
applies only the 4.9->7.0 retail delta with import_client_tables.project(baseline_rows=...):
changed retail cells overwrite, new rows are appended, local-only cells/rows (including rows retail
removed) are kept. Derived/policy tables (no same-path source) are not touched here.

    import_tables_7_0.py            dry run, prints per-table delta
    import_tables_7_0.py --apply    write TSVs, manifest entries and .runtime/upgrade-7.0/import-report.json
    import_tables_7_0.py --old <previous 7.0 corpus> --new <newer 7.0 corpus> [--apply]
                                    same projection for a later in-game patch: only that patch's retail delta,
                                    local-only cells/rows kept
"""
from __future__ import annotations

import argparse
import hashlib
import importlib.util
import json
from pathlib import Path

from import_client_tables import parse, project, render
from import_theatre6_4_8 import widen

ROOT = Path(__file__).resolve().parents[1]
TARGET = Path('Resources/table')
MANIFEST = TARGET / 'manifest.json'
OLD = Path('../PGR_DATA/en-4.9/bytes')
NEW = Path('../PGR_DATA/en-7.0/bytes')
REPORT = Path('.runtime/upgrade-7.0/import-report.json')
DEFAULT_DECODER = ROOT.parent / 'tools/decode_binary_table.py'
# Filtered local subsets: only rows already present locally are refreshed (manifest filter says so).
EXISTING_ONLY = {'client/config/ClientConfig', 'client/text/Text', 'share/chat/Emoji',
                 'share/task/CurrentTask', 'share/task/CurrentCondition', 'share/task/CurrentReward',
                 'share/task/CurrentRewardGoods', 'share/task/StoryTask', 'share/task/StoryTaskCondition'}
# Alias subset tables fed by a differently named retail table (rows keyed by the same Id).
ALIAS = {
    'share/task/CurrentTask': 'share/task/Task', 'share/task/StoryTask': 'share/task/Task',
    'share/character/skill/CharacterSkillUpgrade': 'client/character/skill/CharacterSkillUpgradeIdOptimize',
    'share/character/skill/CharacterGeneralSkill': 'share/character/CharacterGeneralSkill',
    'share/task/CurrentCondition': 'share/task/Condition', 'share/task/StoryTaskCondition': 'share/task/Condition',
    'share/task/CurrentReward': 'share/reward/Reward', 'share/task/CurrentRewardGoods': 'share/reward/RewardGoods',
}
# Natural keys where retail ordinals can be renumbered across versions or where the first column is not unique.
KEYS = {'share/equip/EquipBreakThrough': ('EquipId', 'Times'),
        'share/character/skill/CharacterSkillLevelEffect': ('SkillId', 'Level'),
        'share/character/skill/CharacterSkillUpgrade': ('SkillId', 'Level'),
        'share/equip/EquipConfig': ('SuitId', 'ItemId'),
        'share/statussyncfight/part/Part': ('Npc', 'PartId')}


def split_skill_level(rows):
    """Runtime TSV carries SkillId/Level; retail packs them as SkillLevelId = SkillId*100 + Level (Level 0 allowed)."""
    return [{**r, 'SkillId': r['SkillLevelId'] // 100, 'Level': r['SkillLevelId'] % 100} for r in rows]


def zip_discounts(rows):
    """Retail ships three parallel Config arrays; the runtime table is one row per (suit, item) discount."""
    values = {r['Key']: r['Values'] for r in rows}
    suits, items, counts = (values[f'ChipResonanceUseItemDiscount{k}'] for k in ('SuitId', 'ItemId', 'ItemCount'))
    assert len(suits) == len(items) == len(counts)
    return [{'SuitId': a, 'ItemId': b, 'DiscountCount': c} for a, b, c in zip(suits, items, counts)]


def filter_fight_magic(rows):
    """Magic.tsv stores only AddBuff and HideJoint rows used for BigWorld hidden-joint resolution (scalar Level)."""
    return [r for r in rows if r.get('Name') in ('AddBuff', 'HideJoint')]


def rename_columns(mapping):
    """Map renamed 7.0 retail columns back onto the current server TSV column names."""
    def transform(rows):
        out = []
        for r in rows:
            copy = dict(r)
            for new_col, old_col in mapping.items():
                if new_col in copy and old_col not in copy:
                    copy[old_col] = copy[new_col]
            out.append(copy)
        return out
    return transform


def map_accumulated_pay_reward(rows):
    """7.0 widened ExtraPayRewardId (int) -> ExtraPayRewardIds (list); keep the primary id until server schema updates."""
    out = []
    for r in rows:
        copy = dict(r)
        if 'ExtraPayRewardIds' in copy and 'ExtraPayRewardId' not in copy:
            ids = copy['ExtraPayRewardIds'] or []
            copy['ExtraPayRewardId'] = ids[0] if ids else 0
        out.append(copy)
    return out


TRANSFORMS = {'share/character/skill/CharacterSkillLevelEffect': split_skill_level,
              'share/character/skill/CharacterSkillUpgrade': split_skill_level,
              'share/equip/EquipConfig': zip_discounts,
              'share/statussyncfight/Magic': filter_fight_magic,
              'share/dlcworld/DlcWorld': rename_columns({'ReviveId': 'RebootId'}),
              'share/dlcworld/DlcWorldAttrib': rename_columns({'ReviveValue': 'RebootValue'}),
              'share/statussyncfight/npc/Npc': rename_columns({'ReviveId': 'RebootId', 'ReviveType': 'RebootType'}),
              'share/bigworld/common/BigWorldOpenGuide': rename_columns({'UniverseType': 'SysModuleId'}),
              'share/pay/AccumulatedPayReward': map_accumulated_pay_reward}
# Tables whose retail column type changed incompatibly with existing server TSV columns (skipped until GameServer updates).
SKIP_TABLES = {'share/bigworld/common/helpcourse/BigWorldHelpCourseUnlockTrigger'}
# Additive 7.0 columns appended to existing server TSV headers (list columns auto-widen via widen()).
EXTRA_COLUMNS = {
    'share/photomode/Background': ['LinkMainUiSkin'],
    'share/wheelchairmanual/WheelchairManualActivity': ['LottoIdTime[1]', 'LottoIds[1]', 'SeniorBattlePassManualIds[1]', 'ExtRewardMailId'],
    'share/wheelchairmanual/WheelchairManualBattlePassManual': ['IsPastBp', 'Priority'],
    'share/wheelchairmanual/WheelchairManualBattlePassPlan': ['RewardTimeId', 'ExtRewardId', 'AdditionRewardIds[1]', 'AdditionRewardTimeIds[1]'],
    'share/wheelchairmanual/WheelchairManualBattlePassReward': ['RewardTimeId', 'AdditionRewardIds[1]', 'AdditionRewardTimeIds[1]'],
    'share/pay/AccumulatedPayReward': ['ExtraPayRewardIds[1]'],
}
# New 7.0 runtime tables imported directly from the 7.0 corpus (header, naturalKey).
NEW_TABLES = {
    'share/photomode/MainUiSkin': (
        ['Id', 'Name', 'Quality', 'Priority', 'IsFree', 'IsMainScene', 'LinkBackground',
         'ConvertItemId', 'ConvertItemCount', 'LinkMainUiSkin', 'SkipId', 'StyleId'],
        'Id',
    ),
    'share/headportrait/EvolutionHeadPortraitLink': (
        ['CharacterId', 'HeadPortraitId', 'RewardId'],
        'CharacterId',
    ),
    'client/activitycenter/ActivityCenter': (
        ['Id', 'Name', 'Sort', 'Title', 'TimeType', 'TemporaryShowTime', 'OpenCondition',
         'CompleteCondition', 'CompleteShowType', 'SubTablePath', 'SubTableKey', 'SkipTo', 'EntryClassName'],
        'Id',
    ),
}
# New 7.0 mode table prefixes imported automatically (all non-empty tables under each prefix;
# scalar columns stay scalar, list/indexed-dict columns expand to 1-based [1..N]).
NEW_MODE_PREFIXES = (
    'share/bigworld/fuben/bigworldmainline/',
    'client/bigworld/fuben/bigworldmainline/',
    'share/bigworld/common/BigWorldUniverseType',
    'share/bigworld/common/reward/BigWorldRewardGroup',
    'share/commander/',
    'client/commander/',
    'share/dlcworld/dlcrelink/',
    'client/dlcworld/dlcrelink/',
    'share/race/',
    'client/race/',
    'share/chat/ChatActivityChannel',
)
ASSIGN_ID = {'share/character/skill/CharacterSkillLevelEffect', 'share/character/skill/CharacterSkillUpgrade'}


def index(root):
    return {str(p.relative_to(root).with_suffix('')).lower(): p for p in root.rglob('*.json') if p.parent != root}


def index_tabs(root):
    return {str(p.relative_to(root).with_suffix('')).lower(): p for p in root.rglob('*.tab') if p.parent != root}


def load_decoder(path: Path | None):
    if path is None or not path.is_file():
        return None
    spec = importlib.util.spec_from_file_location('pgr_table_decoder', path)
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


def load_rows(json_map, tab_map, src, decoder):
    if src in json_map:
        return json.loads(json_map[src].read_text())
    if decoder is not None and src in tab_map:
        tbl = decoder.BinaryTable(src, tab_map[src].read_bytes())
        return [tbl.decode_row(i) for i in range(tbl.row_count)]
    return None


def derive_header(rows):
    """Derive a TSV header directly from decoded retail rows (lists/indexed-dicts become 1-based [1..N])."""
    cols = []
    seen = set()
    for r in rows:
        for k in r:
            if k not in seen:
                seen.add(k)
                cols.append(k)
    header = []
    for k in cols:
        max_len = -1
        for r in rows:
            v = r.get(k)
            if isinstance(v, dict) and v and all(i.isdigit() for i in v):
                max_len = max(max_len, max(map(int, v)) + 1)
            elif isinstance(v, list):
                max_len = max(max_len, len(v))
        if max_len >= 0:
            header.extend(f'{k}[{i}]' for i in range(1, max(max_len, 1) + 1))
        else:
            header.append(k)
    return header


def unwrap(rows, header):
    """Scalar TSV column over a one-element source list (4.8 runtime convention): take the element."""
    scalar = {c for c in header if '[' not in c}

    def cell(k, v):
        if isinstance(v, dict) and v and all(i.isdigit() for i in v):  # typed arrays decoded as {"0": .., "1": ..}
            v = [v.get(str(i)) for i in range(max(map(int, v)) + 1)]
        return (v[0] if v else None) if k in scalar and isinstance(v, list) and len(v) <= 1 else v

    return [{k: cell(k, v) for k, v in r.items()} for r in rows]


def raw_tab(json_path):
    tabs = [p for p in json_path.parent.glob('*.tab') if p.stem.lower() == json_path.stem.lower()]
    return tabs[0] if tabs else None  # a few typed tables (e.g. Attrib) are staged JSON-only


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('--apply', action='store_true')
    parser.add_argument('--old', type=Path, default=OLD, help='baseline corpus (default: ../PGR_DATA/en-4.9/bytes)')
    parser.add_argument('--new', type=Path, default=NEW, help='corpus to import (default: ../PGR_DATA/en-7.0/bytes)')
    parser.add_argument('--report', type=Path, default=REPORT, help='path for JSON import report')
    parser.add_argument('--decoder', type=Path, default=DEFAULT_DECODER, help='optional decode_binary_table.py for .tab-only baseline tables')
    parser.add_argument('--install', type=Path, help='optional installed 7.0 game dir to read tables absent from --new (e.g. BigWorldUniverseTypeNpc)')
    args = parser.parse_args()
    apply, baseline_root, new_root, report_path = args.apply, args.old, args.new, args.report
    old, old_tabs, new, new_tabs = index(baseline_root), index_tabs(baseline_root), index(new_root), index_tabs(new_root)
    decoder = load_decoder(args.decoder)
    universe_npc_rows = load_rows(new, new_tabs, 'share/bigworld/common/character/bigworlduniversetypenpc', decoder)
    universe_npc_tab_sha = None
    if universe_npc_rows is None and args.install and decoder is not None:
        import pgr_bundles as pb
        from UnityPy.files import SerializedFile
        from UnityPy.streams import EndianBinaryReader
        mat = pb.matrix_dir(args.install, 'resource', 'matrix')
        mf = next(p for p in mat.iterdir() if '.' not in p.name and p.name not in pb.INDEX_FILES)
        _, mf_assets = pb.parse_manifest(pb.payload(mf))
        target_asset = 'assets/temp/bytes/share/bigworld/common/character/bigworlduniversetypenpc.tab.bytes'
        for fname, alist in mf_assets.items():
            if target_asset not in alist:
                continue
            b = pb.Bundle(mat / fname)
            try:
                full = b.prefix(sum(blk[0] for blk in b.blocks))
                node = next(n for n in b.nodes if n[2] & 4)
                sf = SerializedFile(EndianBinaryReader(full[node[0]:node[0] + node[1]]), name=node[3])
                ab = pb._assetbundle(sf.assetbundle)
                for cp, info in ab.m_Container:
                    if cp.lower() == target_asset:
                        ta = sf.objects[info.asset.m_PathID].read()
                        raw = ta.m_Script.encode('utf-8', 'surrogateescape') if isinstance(ta.m_Script, str) else bytes(ta.m_Script)
                        universe_npc_tab_sha = hashlib.sha256(raw).hexdigest()
                        tbl = decoder.BinaryTable('BigWorldUniverseTypeNpc', raw)
                        universe_npc_rows = [tbl.decode_row(i) for i in range(tbl.row_count)]
                        break
            finally:
                b.close()
            if universe_npc_rows is not None:
                break
    skygarden_npc_by_char = {
        r['CharacterId']: r['NpcId'] for r in (universe_npc_rows or []) if r.get('UniverseType') == 1 and r.get('NpcId')
    }
    mode_new_tables = {}
    for p in sorted(set(new.values()) | set(new_tabs.values())):
        rel = str(p.relative_to(new_root).with_suffix(''))
        if any(rel == pref or rel.startswith(pref) for pref in NEW_MODE_PREFIXES):
            mode_new_tables.setdefault(rel.lower(), rel)
    patch = args.old != OLD and '4.9' not in str(args.old)  # later in-game patch of 7.0
    index_sha1 = json.loads((new_root / 'index-delta.json').read_text())['index_sha1']
    index_scope = 'document/matrix' if 'document/matrix' in index_sha1 else 'resource/matrix'
    index_label = 'document' if index_scope == 'document/matrix' else 'resource'
    index_hash = index_sha1[index_scope]
    report = json.loads(report_path.read_text()) if apply and report_path.exists() else {}
    touched = set()
    for tsv in sorted(TARGET.rglob('*.tsv')):
        name = str(tsv.relative_to(TARGET).with_suffix(''))
        if name in SKIP_TABLES or name in NEW_TABLES or name.lower() in mode_new_tables:
            continue
        src_name = ALIAS.get(name, name)
        src = src_name.lower()
        if src not in new:
            continue
        before = load_rows(old, old_tabs, src, decoder)
        if before is None:
            continue
        after = json.loads(new[src].read_text())
        if before == after and name not in EXTRA_COLUMNS:
            continue
        before, after = [TRANSFORMS.get(name, list)(rows) for rows in (before, after)]
        if name == 'share/fuben/bosssingle/BossSingleStage':
            # BossSingleStage.tsv joins RebootId and PassTimeLimit from share/fuben/Stage.json by StageId.
            for root_map, rows in ((old, before), (new, after)):
                stage_path = root_map.get('share/fuben/stage')
                if not stage_path:
                    continue
                stages = {r['StageId']: r for r in json.loads(stage_path.read_text())}
                for r in rows:
                    st = stages.get(r['StageId'])
                    if st:
                        r['RebootId'] = st.get('RebootId', 0)
                        r['PassTimeLimit'] = st.get('PassTimeLimit', 0)
        if name == 'share/bigworld/common/character/BigWorldCharacter':
            # 7.0 moved BigWorldCharacter.NpcId to BigWorldUniverseTypeNpc (zeroing BigWorldCharacter.tab NpcId).
            # Populate SkyGarden (UniverseType=1) NpcId authoritatively from BigWorldUniverseTypeNpc, falling back to 4.9 NpcId.
            before_npc = {r['Id']: r.get('NpcId', 0) for r in before if r.get('NpcId')}
            for r in after:
                if not r.get('NpcId'):
                    r['NpcId'] = skygarden_npc_by_char.get(r['Id']) or before_npc.get(r['Id'], 0)
        old_text = tsv.read_text(encoding='utf-8-sig')
        header, current = parse(old_text)
        old_header = list(header)
        added_extra_fields = set()
        for col in EXTRA_COLUMNS.get(name, ()):
            if col not in header:
                header.append(col)
                added_extra_fields.add(col.split('[')[0])
        if added_extra_fields:
            before = [{k: v for k, v in r.items() if k not in added_extra_fields} for r in before]
        key = KEYS.get(name, header[0])
        ident = (lambda r: tuple(str(r[k]) for k in key)) if isinstance(key, tuple) else (lambda r: str(r[key]))
        for rows in (before, after, current):
            assert len({ident(r) for r in rows}) == len(rows), f'{name}: {key} not unique'
        after, before = unwrap(after, header), unwrap(before, header)
        in_current = {ident(r) for r in current}
        retail_added = {ident(r) for r in after} - {ident(r) for r in before}
        removed_ids = {ident(r) for r in before} - {ident(r) for r in after}
        # Local TSVs are often scoped subsets of retail: refresh existing rows, take only rows retail added in 7.0
        # (EXISTING_ONLY tables take no new rows at all).
        in_current |= set() if name in EXISTING_ONLY else retail_added
        after = [r for r in after if ident(r) in in_current]
        before = [r for r in before if ident(r) in in_current]
        header = widen(header, after)
        try:
            projected = project(after, header, current, baseline_rows=before, key=key)
        except ValueError as error:
            print(f'{name}: FAILED {error}')
            report[name] = {'failed': str(error)}
            continue
        if name in EXTRA_COLUMNS:
            # Explicit 0 values in newly added indexed/scalar 7.0 columns (e.g. LottoIdTime=[913,0],
            # AdditionRewardTimeIds=[0]) must stay "0" rather than blank so list lengths and int types stay intact.
            extra_fields = {c.split('[')[0] for c in EXTRA_COLUMNS[name]}
            after_by_id = {ident(r): r for r in after}
            for row in projected:
                src_row = after_by_id.get(ident(row))
                if not src_row:
                    continue
                for col in header:
                    field = col.split('[')[0]
                    if field not in extra_fields or row.get(col, '') != '':
                        continue
                    val = src_row.get(field)
                    if '[' in col:
                        idx = int(col[col.index('[') + 1:-1]) - 1
                        if isinstance(val, list) and 0 <= idx < len(val) and val[idx] is not None:
                            row[col] = '1' if val[idx] is True else ('0' if val[idx] is False else str(val[idx]))
                    elif val is not None:
                        row[col] = '1' if val is True else ('0' if val is False else str(val))
        removed_in_retail = sorted(map(str, removed_ids))
        by_ident = {ident(r): r for r in projected}  # keep the local row order; new retail rows follow
        projected = [by_ident.pop(ident(r), None) or {c: r.get(c, '') for c in header} for r in current] + list(by_ident.values())
        if name in ASSIGN_ID:
            top = max(int(r['Id']) for r in projected if r['Id'] != '')
            for r in projected:
                if r['Id'] == '':
                    top += 1
                    r['Id'] = str(top)
        text = render(header, projected)
        assert len(projected) - len(current) <= len(retail_added), name
        widened_cols = [c for c in header if c not in old_header]
        entry = report[name] = {
            'rows_before': len(current), 'rows_after': len(projected),
            'added': len(projected) - len(current), 'text_changed': text != old_text,
            'retail_removed_kept_local': removed_in_retail, 'columns_widened': len(widened_cols),
            'widened_columns': widened_cols,
        }
        print(f'{name}: {len(current)} -> {len(projected)}' + (' CHANGED' if text != old_text else ' (no text change)')
              + (f' widened:+{len(widened_cols)} {widened_cols}' if widened_cols else '')
              + (f' retail-removed kept: {len(removed_in_retail)}' if removed_in_retail else ''))
        if not apply or text == old_text:
            continue
        tsv.write_text(text)
        touched.add(name)
        source = new[src]
        entry['tsv_sha256'] = hashlib.sha256(text.encode()).hexdigest()
        entry['source'] = f'7.0 installed {index_label} index sha1:{index_hash}; PGR_DATA/en-7.0/bytes/{src_name}.tab'
        entry['source_json_sha256'] = sha(source)
        tab = raw_tab(source)
        entry['source_tab_sha256'] = sha(tab) if tab else None
        entry['columns'] = len(header)
        entry['key'] = key if isinstance(key, str) else ','.join(key)

    for name, (base_header, key) in sorted(NEW_TABLES.items()):
        src = name.lower()
        if src not in new:
            continue
        after = json.loads(new[src].read_text())
        after = unwrap(after, base_header)
        header = widen(base_header, after)
        projected = project(after, header, [], key=key)
        text = render(header, projected)
        tsv = TARGET / f'{name}.tsv'
        old_text = tsv.read_text(encoding='utf-8-sig') if tsv.exists() else ''
        entry = report[name] = {
            'rows_before': 0 if not old_text else len(old_text.splitlines()) - 1,
            'rows_after': len(projected), 'added': len(projected),
            'text_changed': text != old_text, 'retail_removed_kept_local': [],
            'columns_widened': 0, 'widened_columns': [],
        }
        print(f'{name} (new 7.0): {entry["rows_before"]} -> {len(projected)}' + (' CHANGED' if text != old_text else ' (no text change)'))
        if not apply or text == old_text:
            continue
        tsv.parent.mkdir(parents=True, exist_ok=True)
        tsv.write_text(text)
        touched.add(name)
        source = new[src]
        entry['tsv_sha256'] = hashlib.sha256(text.encode()).hexdigest()
        entry['source'] = f'7.0 installed {index_label} index sha1:{index_hash}; PGR_DATA/en-7.0/bytes/{name}.tab'
        entry['source_json_sha256'] = sha(source)
        tab = raw_tab(source)
        entry['source_tab_sha256'] = sha(tab) if tab else None
        entry['columns'] = len(header)
        entry['key'] = key if isinstance(key, str) else ','.join(key)

    for src, name in sorted(mode_new_tables.items()):
        after = load_rows(new, new_tabs, src, decoder)
        if not after:
            continue
        header = derive_header(after)
        key = header[0]
        after = unwrap(after, header)
        projected = project(after, header, [], key=key)
        text = render(header, projected)
        tsv = TARGET / f'{name}.tsv'
        old_text = tsv.read_text(encoding='utf-8-sig') if tsv.exists() else ''
        entry = report[name] = {
            'rows_before': 0 if not old_text else len(old_text.splitlines()) - 1,
            'rows_after': len(projected), 'added': len(projected),
            'text_changed': text != old_text, 'retail_removed_kept_local': [],
            'columns_widened': 0, 'widened_columns': [],
        }
        print(f'{name} (7.0 mode): {entry["rows_before"]} -> {len(projected)}' + (' CHANGED' if text != old_text else ' (no text change)'))
        if not apply or text == old_text:
            continue
        tsv.parent.mkdir(parents=True, exist_ok=True)
        tsv.write_text(text)
        touched.add(name)
        source = new.get(src)
        tab = raw_tab(source) if source else new_tabs.get(src)
        entry['tsv_sha256'] = hashlib.sha256(text.encode()).hexdigest()
        entry['source'] = f'7.0 installed {index_label} index sha1:{index_hash}; PGR_DATA/en-7.0/bytes/{name}.tab'
        entry['source_json_sha256'] = sha(source) if source else 'tab-only'
        entry['source_tab_sha256'] = sha(tab) if tab else None
        entry['columns'] = len(header)
        entry['key'] = key

    if universe_npc_rows:
        uname = 'share/bigworld/common/character/BigWorldUniverseTypeNpc'
        uheader = ['Id', 'UniverseType', 'CharacterId', 'NpcId']
        uprojected = project(universe_npc_rows, uheader, [], key='Id')
        utext = render(uheader, uprojected)
        utsv = TARGET / f'{uname}.tsv'
        uold = utsv.read_text(encoding='utf-8-sig') if utsv.exists() else ''
        uentry = report[uname] = {
            'rows_before': 0 if not uold else len(uold.splitlines()) - 1,
            'rows_after': len(uprojected), 'added': len(uprojected),
            'text_changed': utext != uold, 'retail_removed_kept_local': [],
            'columns_widened': 0, 'widened_columns': [],
        }
        print(f'{uname} (7.0 mode): {uentry["rows_before"]} -> {len(uprojected)}' + (' CHANGED' if utext != uold else ' (no text change)'))
        if apply and utext != uold:
            utsv.parent.mkdir(parents=True, exist_ok=True)
            utsv.write_text(utext)
            touched.add(uname)
            uentry['tsv_sha256'] = hashlib.sha256(utext.encode()).hexdigest()
            uentry['source'] = f'7.0 installed {index_label} index sha1:{index_hash}; {uname}.tab'
            uentry['source_json_sha256'] = 'bundle-tab'
            uentry['source_tab_sha256'] = universe_npc_tab_sha
            uentry['columns'] = len(uheader)
            uentry['key'] = 'Id'
    if apply:
        report_path.parent.mkdir(parents=True, exist_ok=True)
        report_path.write_text(json.dumps(report, indent=1) + '\n')
        manifest = json.loads(MANIFEST.read_text())
        by_path = {t['path']: t for t in manifest['tables']}
        for name, entry in report.items():
            if 'tsv_sha256' not in entry or (patch and name not in touched):
                continue
            row = by_path.setdefault(f'{name}.tsv', {'path': f'{name}.tsv', 'naturalKey': entry['key'], 'filter': 'all',
                                                       'source': [], 'transformation': []})
            if row not in manifest['tables']:
                manifest['tables'].append(row)
            stale = {k: row.pop(k) for k in ('sourceSha256', 'sourceSha1', 'indexSha1', 'sourceTableSha1', 'sourceBundleSha1', 'sourceScope') if k in row}
            if stale and not patch:
                row.setdefault('baseline', stale)
            row['rows'], row['columns'], row['contentSha256'] = entry['rows_after'], entry['columns'], entry['tsv_sha256']
            row['source'] = [s for s in row['source'] if not str(s).startswith('7.0 ')] + [
                f"{entry['source']} (json sha256:{entry['source_json_sha256']}; tab sha256:{entry['source_tab_sha256'] or 'staged JSON only'})"]
            note = ('import_tables_7_0 --old: previous 7.0 patch -> current 7.0 patch retail delta via project(baseline_rows); local-only cells/rows kept' if patch
                    else 'import_tables_7_0: 4.9->7.0 retail delta via project(baseline_rows); local-only cells/rows kept')
            if isinstance(row.get('transformation'), list):
                if note not in row['transformation']:
                    row['transformation'].append(note)
            else:
                row['transformation'] = [t for t in [row.get('transformation'), note] if t]
        MANIFEST.write_text(json.dumps(manifest, indent=2, ensure_ascii=False) + '\n')


if __name__ == '__main__':
    main()
