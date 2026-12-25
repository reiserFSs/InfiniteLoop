#!/usr/bin/env python3
"""Import 7.0 BigWorldMainline (UniverseType = 2) quest BtConfig, LevelActionExecMode deltas,
and newscene0700 ConfigGroup_* scene configs from PGR_DATA/en-7.0 and installed 7.0 GameAssembly.dll.

Outputs:
- Resources/table/share/statussyncfight/quest/DlcQuestBt.tsv (new table for 7.0 BtConfig quests)
- Resources/table/share/statussyncfight/quest/LevelActionExecMode.tsv (merged with 7.0 action types)
- Resources/table/share/statussyncfight/level/sceneconfig/Level{Npc,SceneObject,Spot,MapPin,InteractOption}.tsv
  (newscene0700 rows merged cleanly alongside existing skygarden rows)
"""
from __future__ import annotations

import json
import os
import re
import struct
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
from decode_pgr_pcap import MessagePackReader  # noqa: E402

EN70_BYTES = Path("../PGR_DATA/en-7.0/bytes")
GAME_DLL = Path(os.environ.get("PGR_GAME_DLL") or (Path(os.environ["PGR_CLIENT_DIR"]) / "GameAssembly.dll" if os.environ.get("PGR_CLIENT_DIR") else "../PGR_DATA/en-7.0/GameAssembly.dll"))
TARGET = Path("Resources/table")


class Quest7Reader(MessagePackReader):
    UNION_KEYS = {"Params", "Condition", "TargetArgs", "RewardDistributionSourceParams", "Literal"}

    def _is_map(self) -> bool:
        return self.offset < len(self.data) and (
            0x80 <= self.data[self.offset] <= 0x8F or self.data[self.offset] in (0xDE, 0xDF)
        )

    def _count(self, c: int) -> int:
        if 0x80 <= c <= 0x8F:
            return c & 0x0F
        if 0x90 <= c <= 0x9F:
            return c & 0x0F
        if c in (0xDC, 0xDE):
            return int.from_bytes(self.read(2), "big")
        if c in (0xDD, 0xDF):
            return int.from_bytes(self.read(4), "big")
        raise ValueError(f"bad count byte {c:#x} at {self.offset}")

    def _glue(self, name: str):
        return {"$type": name, **self.unpack()} if self._is_map() else name

    def _glue_hash(self, h: int):
        return {"$btHash": h, **self.unpack()} if self._is_map() else h

    def unpack(self):
        code = self.data[self.offset]
        if 0x80 <= code <= 0x8F or code in (0xDE, 0xDF):
            self.offset += 1
            out = {}
            for _ in range(self._count(code)):
                key = self.unpack()
                if key == "ObjectiveList":
                    inner = self.u8()
                    value = [
                        {"$tag": MessagePackReader.unpack(self), **self.unpack()}
                        for _ in range(self._count(inner))
                    ]
                elif key == "n" and self._is_map():
                    inner = self.u8()
                    nodes = {}
                    for _ in range(self._count(inner)):
                        nid = MessagePackReader.unpack(self)
                        tag = MessagePackReader.unpack(self)
                        body = self.unpack()
                        nodes[str(nid)] = {"$btHash": tag, **body}
                    value = nodes
                elif key in ("tude", "list") and self.data[self.offset] != 0xC0:
                    inner = self.u8()
                    value = [
                        self._glue_hash(MessagePackReader.unpack(self))
                        for _ in range(self._count(inner))
                    ]
                elif key == "PathPtList" and self.data[self.offset] != 0xC0:
                    inner = self.u8()
                    value = [
                        [
                            MessagePackReader.unpack(self),
                            MessagePackReader.unpack(self),
                            MessagePackReader.unpack(self),
                        ]
                        for _ in range(self._count(inner))
                    ]
                elif key in ("sr", "Config") and self.data[self.offset] in (0xCE, 0xD2):
                    value = self._glue_hash(MessagePackReader.unpack(self))
                else:
                    value = self.unpack()
                    if (
                        isinstance(value, float)
                        and self.offset < len(self.data)
                        and self.data[self.offset] in (0xCA, 0xCB)
                    ):
                        value = [value]
                        while self.offset < len(self.data) and self.data[self.offset] in (0xCA, 0xCB):
                            value.append(MessagePackReader.unpack(self))
                    elif isinstance(value, str) and (key in self.UNION_KEYS or value.startswith("XConfig")):
                        value = self._glue(value)
                out[key] = value
            return out
        if 0x90 <= code <= 0x9F or code in (0xDC, 0xDD):
            self.offset += 1
            items = []
            for _ in range(self._count(code)):
                value = self.unpack()
                items.append(self._glue(value) if isinstance(value, str) and value.startswith("XConfig") else value)
            return items
        return MessagePackReader.unpack(self)


def write_tsv(path: Path, header: list[str], rows: list[list[object]]) -> None:
    lines = ["\t".join(header)]
    for r in rows:
        lines.append("\t".join(str(x).replace("\t", " ").replace("\r", " ").replace("\n", " ") for x in r))
    path.write_text("\n".join(lines) + "\n", encoding="utf-8")


def import_bt_quests() -> dict[int, str]:
    qdir = EN70_BYTES / "share/statussyncfight/quest"
    rows = []
    action_types: dict[int, str] = {}

    def walk(x):
        if isinstance(x, dict):
            if "ActionType" in x and isinstance(x.get("Params"), dict) and "$type" in x["Params"]:
                action_types[int(x["ActionType"])] = str(x["Params"]["$type"])
            for v in x.values():
                walk(v)
        elif isinstance(x, list):
            for v in x:
                walk(v)

    for p in sorted(qdir.glob("QuestData_*")):
        if p.suffix == ".json":
            continue
        raw = p.read_bytes()
        try:
            reader = Quest7Reader(raw)
            quest = reader.unpack()
        except Exception:
            continue
        if reader.offset != len(raw):
            continue
        bt = quest.get("BtConfig")
        if not bt:
            continue
        walk(bt)
        bt_json = json.dumps(bt, separators=(",", ":"), ensure_ascii=False, default=bytes.hex)
        rows.append([quest["Id"], quest["BigWorldUniverseType"], quest.get("LevelId", 0), quest.get("Type", 0), bt_json])

    rows.sort(key=lambda r: int(r[0]))
    out_path = TARGET / "share/statussyncfight/quest/DlcQuestBt.tsv"
    write_tsv(out_path, ["Id", "UniverseType", "LevelId", "QuestType", "BtConfig"], rows)
    print(f"{out_path}: {len(rows)} BtConfig quests")
    return action_types


_GETTER = re.compile(rb"\x84\xC0\x75.(?:\xB8(....)|\x33\xC0)\x48\x83\xC4\x20\x5B\xC3", re.S)


def update_exec_modes(action_types: dict[int, str]) -> None:
    path = TARGET / "share/statussyncfight/quest/LevelActionExecMode.tsv"
    existing: dict[int, tuple[int, str]] = {}
    for line in path.read_text(encoding="utf-8-sig").splitlines()[1:]:
        if not line.strip():
            continue
        at, mode, pn = line.split("\t")
        existing[int(at)] = (int(mode), pn)

    missing = {k: v for k, v in sorted(action_types.items()) if k not in existing}
    if not missing:
        print(f"{path}: already complete ({len(existing)} rows)")
        return

    dll = GAME_DLL.read_bytes()
    for at, pn in missing.items():
        modes = set()
        pattern = rb"\x84\xC0\x75.\xB8" + re.escape(at.to_bytes(4, "little")) + rb"\x48\x83\xC4\x20\x5B\xC3"
        for hit in re.finditer(pattern, dll, re.S):
            start = hit.start()
            while start > 0 and not (start % 16 == 0 and dll[start - 1] == 0xCC):
                start -= 1
            m = _GETTER.search(dll, start + 0x50, start + 0xA0)
            if m and m.start() - (start + 0x50) < 0x20:
                val = int.from_bytes(m.group(1), "little") if m.group(1) else 0
                if val <= 4:
                    modes.add(val)
        if len(modes) != 1:
            raise ValueError(f"ActionType {at} ({pn}): ExecMode candidates {sorted(modes)}")
        existing[at] = (modes.pop(), pn)

    rows = [[at, mode, pn] for at, (mode, pn) in sorted(existing.items())]
    write_tsv(path, ["ActionType", "ExecMode", "Params"], rows)
    print(f"{path}: {len(rows)} rows (+{len(missing)} from 7.0)")


def _read_vec3(r: MessagePackReader) -> tuple[float, float, float]:
    return (float(r.unpack()), float(r.unpack()), float(r.unpack()))


def _merge_sector_tsv(path: Path, sector: str, new_rows: list[list[object]]) -> None:
    lines = path.read_text(encoding="utf-8-sig").splitlines()
    header = lines[0].split("\t")
    kept = [line.split("\t") for line in lines[1:] if line.strip() and line.split("\t")[0] != sector]
    all_rows = kept + new_rows
    write_tsv(path, header, all_rows)
    print(f"{path}: {len(kept)} existing + {len(new_rows)} {sector} rows")


def _merge_sector_groups_tsv(path: Path, sector: str, replace_groups: set[int], new_rows: list[list[object]], group_col: int = 1) -> None:
    lines = path.read_text(encoding="utf-8-sig").splitlines()
    header = lines[0].split("\t")
    kept = [
        line.split("\t") for line in lines[1:]
        if line.strip() and not (line.split("\t")[0] == sector and int(line.split("\t")[group_col]) in replace_groups)
    ]
    all_rows = kept + new_rows
    write_tsv(path, header, all_rows)
    print(f"{path}: {len(kept)} existing + {len(new_rows)} {sector} v70 group rows")


def _append_missing_rows_tsv(path: Path, key_cols: tuple[int, ...], candidate_rows: list[list[object]]) -> None:
    lines = path.read_text(encoding="utf-8-sig").splitlines()
    header = lines[0].split("\t")
    existing = [line.split("\t") for line in lines[1:] if line.strip()]
    seen = {tuple(row[i] for i in key_cols) for row in existing}
    added = []
    for row in candidate_rows:
        key = tuple(str(row[i]) for i in key_cols)
        if key not in seen:
            seen.add(key)
            added.append(row)
    if added:
        write_tsv(path, header, existing + added)
    print(f"{path}: {len(existing)} existing + {len(added)} appended rows")


def import_v70_sceneconfigs() -> None:
    so_script = Path("Scripts/import_bigworld_scene_objects_4_7.py")
    g = {"__name__": "import_bigworld_scene_objects_4_7", "__file__": str(so_script)}
    exec(compile(so_script.read_text(encoding="utf-8").split("\ndef main")[0], str(so_script), "exec"), g)
    # Use Quest7Reader inside interact_options so 7.0 union keys decode cleanly,
    # and match both 4.7 (18-field) and 7.0 (24-field) XTableSceneObjectInteractableCompNew layouts.
    g["_g"]["QuestReader"] = Quest7Reader
    g["INTERACTABLE"] = re.compile(rb"\xdc\x00[\x12\x18][\xc2\xc3][\x90-\x9f\xdc]")

    scene_objects = g["scene_objects"]
    collectable = g["collectable"]
    teleporter = g["teleporter"]
    read_int = g["read_int"]
    array_header = g["array_header"]
    record_end = g["record_end"]
    tail_start = g["tail_start"]
    be_scanned = g["be_scanned"]
    skip = g["skip"]
    spots = g["spots"]
    map_pins = g["map_pins"]
    scene_object_options = g["scene_object_options"]
    npc_options = g["npc_options"]
    npc_base_ids = g["NPC_BASE_IDS"]
    scene_obj_type = g["SCENE_OBJECT"]
    npc_type = g["NPC"]
    interactable_re = g["INTERACTABLE"]

    def skip_bescanned(buf: bytes, offset: int) -> int:
        if buf[offset] == 0xC0:
            return offset + 1
        bcnt, bp = array_header(buf, offset)
        # XTableBeScannedComp Key 2 is Vector3 NavigationPointOffset (3 bare float32s with no array header).
        for k in range(bcnt):
            if k == 2 and bp + 15 <= len(buf) and buf[bp] == 0xCA and buf[bp + 5] == 0xCA and buf[bp + 10] == 0xCA:
                bp += 15
            else:
                bp = skip(buf, bp)
        return bp

    def is_only_client_70(buf: bytes) -> int:
        # Exact XTableSceneObjectNew keys 17..27 structural signature:
        # [17:bool ShowName][18:f32 Height][19:str/nil BubbleName][20:int BubbleDialogTriggerId]
        # [21:nil/arr BeScanned][22:bool DefaultLocked][23:str/nil LockedEffectName]
        # [24:nil/11-arr Teleporter][25:bool IsOnlyClient][26:int 0..10 CameraBlockHandleTag][27:bool NotSaveData]
        n = len(buf)
        hits: set[int] = set()
        for o in range(30, n - 10):
            if buf[o] not in (0xC2, 0xC3) or buf[o + 1] != 0xCA:
                continue
            try:
                p = o + 6
                if buf[p] != 0xC0 and not (0xA0 <= buf[p] <= 0xBF or buf[p] in (0xD9, 0xDA)):
                    continue
                p = skip(buf, p)
                v20, p = read_int(buf, p)
                if v20 is None:
                    continue
                if buf[p] != 0xC0 and not (0x90 <= buf[p] <= 0x9F or buf[p] == 0xDC):
                    continue
                p = skip_bescanned(buf, p)
                if buf[p] not in (0xC2, 0xC3):
                    continue
                p += 1
                if buf[p] != 0xC0 and not (0xA0 <= buf[p] <= 0xBF or buf[p] in (0xD9, 0xDA)):
                    continue
                p = skip(buf, p)
                if buf[p] == 0xC0:
                    p += 1
                elif buf[p] == 0x9B:
                    p = skip(buf, p)
                else:
                    continue
                if buf[p] not in (0xC2, 0xC3):
                    continue
                ioc = int(buf[p] == 0xC3)
                p += 1
                v26, p = read_int(buf, p)
                if v26 is None or not (0 <= v26 <= 10):
                    continue
                if buf[p] not in (0xC2, 0xC3):
                    continue
                hits.add(ioc)
            except Exception:
                continue
        return next(iter(hits)) if len(hits) == 1 else -1

    def layout_v70(data: bytes, key_offset: int, end: int, group_id: int) -> list[object]:
        _, start = read_int(data, key_offset)
        cnt, p = array_header(data, start)
        for _ in range(3):
            _, p = read_int(data, p)
        floats = [struct.unpack_from(">f", data, p + 5 * i + 1)[0] for i in range(6)]
        defer = data[p + 30] == 0xC3
        tail = cnt - 25
        s = None
        rec = None
        if tail > 0:
            for vectors in (False, True):
                r_end = record_end(data, start, end, group_id, count=tail, vectors=vectors)
                if r_end is not None:
                    rec = data[start:r_end]
                    s = tail_start(rec, count=tail, vectors=vectors)
                    if s is not None:
                        break
        def has_space_audio_70(buf: bytes, offset: int) -> int:
            try:
                qr = Quest7Reader(buf)
                qr.offset = offset
                qv = qr.unpack()
                if isinstance(qv, list) and len(qv) > 33:
                    sa = qv[33]
                    # XTableSpaceAudioComp: [SpaceAudioList] where each XTableSpaceAudioData starts with bool IsDefaultHide.
                    if (isinstance(sa, list) and len(sa) == 1 and isinstance(sa[0], list) and sa[0]
                            and isinstance(sa[0][0], list) and sa[0][0] and isinstance(sa[0][0][0], bool)):
                        return 1
            except Exception:
                pass
            return 0

        span = rec if rec is not None else data[start:end]
        inter = int(bool(interactable_re.search(span, 30)))
        exact_ioc = is_only_client_70(data[start:end])
        if s is None:
            return [*floats, int(defer), exact_ioc, inter, has_space_audio_70(data, start), 0]
        # In 7.0 XTableSceneObjectNew: [s]=IsOnlyClient, +1=CameraBlockHandleTag, +2=NotSaveData, +3=Sittable, +4=SpaceAudio
        o = s
        for _ in range(4):
            o = skip(rec, o)
        space_audio = has_space_audio_70(data, start) if exact_ioc != -1 else int(o < len(rec) and (0x90 <= rec[o] <= 0x9F or rec[o] == 0xDC))
        ioc_val = exact_ioc if exact_ioc != -1 else int(rec[s] == 0xC3)
        return [*floats, int(defer), ioc_val, inter, space_audio, be_scanned(rec[:s])]

    def npc_layout_v70(data: bytes, key_offset: int, end: int, group_id: int) -> list[object]:
        _, start = read_int(data, key_offset)
        p = start + (3 if data[start] == 0xDC else 1)
        for _ in range(3):
            _, p = read_int(data, p)
        floats = [struct.unpack_from(">f", data, p + 5 * i + 1)[0] for i in range(6)]
        p += 30
        head = []
        for _ in range(9):
            c = data[p]
            if c in (0xC2, 0xC3):
                head.append(int(c == 0xC3))
            elif c == 0xC0:
                head.append("")
            elif 0xA0 <= c <= 0xBF or c in (0xD9, 0xDA):
                head.append(data[p + (1 if c <= 0xBF else 2 if c == 0xD9 else 3):skip(data, p)].decode("utf-8"))
            else:
                head.append(read_int(data, p)[0])
            p = skip(data, p)
        defer, script_id, default_action, can_interact = head[0], head[1], head[2], head[8]
        fields = None
        rec = None
        for count in (28, 29, 25):
            r_end = record_end(data, start, end, group_id, count=count)
            if r_end is None:
                continue
            cand = data[start:r_end]
            s = tail_start(cand, count=count)
            if s is None:
                continue
            fl, o, prev_f = [], s, False
            while o < len(cand):
                is_f = cand[o] == 0xCA
                nxt = skip(cand, o)
                if is_f and prev_f:
                    fl[-1] = (fl[-1][0], nxt)
                else:
                    fl.append((o, nxt))
                prev_f, o = is_f, nxt
            fields, rec = fl, cand
            break
        if fields is None or len(fields) < 17:
            return [*floats, defer, script_id, default_action, can_interact, -1, 0, 0]
        # In 7.0 XTableLevelNpcInstNew (merged two float32s at [14]): [0]=IsOnlyClient, [15]=DisableGravity, [16]=ActorSignificance
        dg_idx = 15 if fields[15][0] < len(rec) and rec[fields[15][0]] in (0xC2, 0xC3) else 17
        sig_idx = dg_idx + 1
        sig = read_int(rec, fields[sig_idx][0])[0] if sig_idx < len(fields) else 0
        return [*floats, defer, script_id, default_action, can_interact,
                int(rec[fields[0][0]] == 0xC3), int(rec[fields[dg_idx][0]] == 0xC3), sig or 0]

    sdir = EN70_BYTES / "share/statussyncfight/level/sceneconfig/newscene0700"
    sector = "newscene0700"
    so_rows: list[list[object]] = []
    npc_rows: list[list[object]] = []
    spot_rows: list[list[object]] = []
    pin_rows: list[list[object]] = []
    opt_rows: list[list[object]] = []
    group_rows: list[list[object]] = []
    actor_group_re = re.compile(rb"\x87\xa2Id")

    for p in sorted(sdir.glob("ConfigGroup_*")):
        if p.suffix == ".json":
            continue
        group_id = int(p.name.split("_")[1])
        data = p.read_bytes()

        objects = scene_objects(data, group_id)
        ends = [o for o, _, _ in objects[1:]] + [len(data)]
        for (o, place_id, base), end in zip(objects, ends):
            so_rows.append([sector, group_id, place_id, base, *collectable(data[o:end]), *teleporter(data[o:end]), *layout_v70(data, o, end, group_id)])
            for opt in scene_object_options(data[o:end]):
                opt_rows.append([sector, scene_obj_type, group_id, place_id, *opt[:7], json.dumps(opt[7], separators=(",", ":"), ensure_ascii=False) if opt[7] else ""])

        for spot in spots(data, group_id):
            spot_rows.append([sector, group_id, *spot])

        for pin in map_pins(data, group_id):
            pin_rows.append([sector, group_id, *pin])

        npcs = scene_objects(data, group_id, npc_base_ids)
        npc_ends = [o for o, _, _ in npcs[1:]] + [len(data)]
        for (o, place_id, base), end in zip(npcs, npc_ends):
            npc_rows.append([sector, group_id, place_id, base, *npc_layout_v70(data, o, end, group_id)])
            for opt in npc_options(data, o):
                opt_rows.append([sector, npc_type, group_id, place_id, *opt[:7], json.dumps(opt[7], separators=(",", ":"), ensure_ascii=False) if opt[7] else ""])

        for m in actor_group_re.finditer(data):
            r = MessagePackReader(data)
            r.offset = m.start()
            try:
                obj = r.unpack()
            except Exception:
                continue
            if isinstance(obj, dict) and "ObjectIds" in obj and obj.get("GroupId") == group_id:
                ids_str = ",".join(str(int(x)) for x in obj["ObjectIds"])
                group_rows.append([sector, group_id, int(obj["Id"]), int(obj.get("ObjectType", 0)), ids_str])

    _merge_sector_tsv(TARGET / "share/statussyncfight/level/sceneconfig/LevelNpc.tsv", sector, npc_rows)
    _merge_sector_tsv(TARGET / "share/statussyncfight/level/sceneconfig/LevelSceneObject.tsv", sector, so_rows)
    _merge_sector_tsv(TARGET / "share/statussyncfight/level/sceneconfig/LevelSpot.tsv", sector, spot_rows)
    _merge_sector_tsv(TARGET / "share/statussyncfight/level/sceneconfig/LevelMapPin.tsv", sector, pin_rows)
    _merge_sector_tsv(TARGET / "share/statussyncfight/level/sceneconfig/LevelInteractOption.tsv", sector, opt_rows)

    # Also import the 6 new 7.0 skygarden ConfigGroups (100104, 1101, 110101, 1102, 4045, 4046)
    # and append missing 7.0 rows from updated skygarden groups (2012, 2017, 500106, 600105).
    sg_dir = EN70_BYTES / "share/statussyncfight/level/sceneconfig/skygarden"
    sg_sector = "skygarden"
    sg_new_groups = {100104, 1101, 110101, 1102, 4045, 4046}
    sg_delta_groups = {2012, 2017, 500106, 600105}
    sg_so_rows: list[list[object]] = []
    sg_npc_rows: list[list[object]] = []
    sg_spot_rows: list[list[object]] = []
    sg_pin_rows: list[list[object]] = []
    sg_opt_rows: list[list[object]] = []
    sg_delta_so: list[list[object]] = []
    sg_delta_pin: list[list[object]] = []
    sg_delta_opt: list[list[object]] = []

    for group_id in sorted(sg_new_groups | sg_delta_groups):
        p = sg_dir / f"ConfigGroup_{group_id}"
        if not p.exists():
            continue
        data = p.read_bytes()
        is_new = group_id in sg_new_groups

        objects = scene_objects(data, group_id)
        ends = [o for o, _, _ in objects[1:]] + [len(data)]
        for (o, place_id, base), end in zip(objects, ends):
            row = [sg_sector, group_id, place_id, base, *collectable(data[o:end]), *teleporter(data[o:end]), *layout_v70(data, o, end, group_id)]
            (sg_so_rows if is_new else sg_delta_so).append(row)
            for opt in scene_object_options(data[o:end]):
                opt_row = [sg_sector, scene_obj_type, group_id, place_id, *opt[:7], json.dumps(opt[7], separators=(",", ":"), ensure_ascii=False) if opt[7] else ""]
                (sg_opt_rows if is_new else sg_delta_opt).append(opt_row)

        if is_new:
            for spot in spots(data, group_id):
                sg_spot_rows.append([sg_sector, group_id, *spot])

        for pin in map_pins(data, group_id):
            (sg_pin_rows if is_new else sg_delta_pin).append([sg_sector, group_id, *pin])

        if is_new:
            npcs = scene_objects(data, group_id, npc_base_ids)
            npc_ends = [o for o, _, _ in npcs[1:]] + [len(data)]
            for (o, place_id, base), end in zip(npcs, npc_ends):
                sg_npc_rows.append([sg_sector, group_id, place_id, base, *npc_layout_v70(data, o, end, group_id)])
                for opt in npc_options(data, o):
                    sg_opt_rows.append([sg_sector, npc_type, group_id, place_id, *opt[:7], json.dumps(opt[7], separators=(",", ":"), ensure_ascii=False) if opt[7] else ""])

        for m in actor_group_re.finditer(data):
            r = MessagePackReader(data)
            r.offset = m.start()
            try:
                obj = r.unpack()
            except Exception:
                continue
            if isinstance(obj, dict) and "ObjectIds" in obj and obj.get("GroupId") == group_id:
                ids_str = ",".join(str(int(x)) for x in obj["ObjectIds"])
                group_rows.append([sg_sector, group_id, int(obj["Id"]), int(obj.get("ObjectType", 0)), ids_str])

    _merge_sector_groups_tsv(TARGET / "share/statussyncfight/level/sceneconfig/LevelNpc.tsv", sg_sector, sg_new_groups, sg_npc_rows, group_col=1)
    _merge_sector_groups_tsv(TARGET / "share/statussyncfight/level/sceneconfig/LevelSceneObject.tsv", sg_sector, sg_new_groups, sg_so_rows, group_col=1)
    _merge_sector_groups_tsv(TARGET / "share/statussyncfight/level/sceneconfig/LevelSpot.tsv", sg_sector, sg_new_groups, sg_spot_rows, group_col=1)
    _merge_sector_groups_tsv(TARGET / "share/statussyncfight/level/sceneconfig/LevelMapPin.tsv", sg_sector, sg_new_groups, sg_pin_rows, group_col=1)
    _merge_sector_groups_tsv(TARGET / "share/statussyncfight/level/sceneconfig/LevelInteractOption.tsv", sg_sector, sg_new_groups, sg_opt_rows, group_col=2)
    _append_missing_rows_tsv(TARGET / "share/statussyncfight/level/sceneconfig/LevelSceneObject.tsv", (0, 1, 2), sg_delta_so)
    # Refresh IsOnlyClient on existing skygarden rows (e.g. 500101 / 500106) from en-7.0 ConfigGroup_* using exact keys 17..27.
    so_path = TARGET / "share/statussyncfight/level/sceneconfig/LevelSceneObject.tsv"
    so_lines = so_path.read_text(encoding="utf-8-sig").splitlines()
    so_hdr = so_lines[0].split("\t")
    ioc_col = so_hdr.index("IsOnlyClient")
    sg_exact_ioc: dict[tuple[int, int], int] = {}
    for p in sorted(sg_dir.glob("ConfigGroup_*")):
        if p.suffix:
            continue
        gid = int(p.name.split("_")[1])
        data = p.read_bytes()
        objs = scene_objects(data, gid)
        ends = [o for o, _, _ in objs[1:]] + [len(data)]
        for (o, pid, _), end in zip(objs, ends):
            _, start = read_int(data, o)
            v = is_only_client_70(data[start:end])
            if v != -1:
                sg_exact_ioc[(gid, pid)] = v
    refreshed_rows = []
    ioc_updated = 0
    for line in so_lines[1:]:
        if not line.strip():
            continue
        cols = line.split("\t")
        if cols[0] == sg_sector:
            v = sg_exact_ioc.get((int(cols[1]), int(cols[2])), -1)
            if v != -1 and cols[ioc_col] != str(v):
                cols[ioc_col] = str(v)
                ioc_updated += 1
        refreshed_rows.append(cols)
    if ioc_updated:
        write_tsv(so_path, so_hdr, refreshed_rows)
        print(f"{so_path}: refreshed IsOnlyClient on {ioc_updated} {sg_sector} rows from en-7.0")
    _append_missing_rows_tsv(TARGET / "share/statussyncfight/level/sceneconfig/LevelMapPin.tsv", (0, 1, 2), sg_delta_pin)
    _append_missing_rows_tsv(TARGET / "share/statussyncfight/level/sceneconfig/LevelInteractOption.tsv", (0, 1, 2, 3, 4), sg_delta_opt)

    # Also import v70 training-field group 20700001 from skygarden_scene00001exb without disturbing other groups.
    exb_sector = "skygarden_scene00001exb"
    exb_groups = {20700001}
    exb_dir = EN70_BYTES / "share/statussyncfight/level/sceneconfig" / exb_sector
    exb_so_rows: list[list[object]] = []
    exb_npc_rows: list[list[object]] = []
    exb_spot_rows: list[list[object]] = []
    exb_pin_rows: list[list[object]] = []
    exb_opt_rows: list[list[object]] = []
    for group_id in sorted(exb_groups):
        p = exb_dir / f"ConfigGroup_{group_id}"
        if not p.exists():
            continue
        data = p.read_bytes()

        objects = scene_objects(data, group_id)
        ends = [o for o, _, _ in objects[1:]] + [len(data)]
        for (o, place_id, base), end in zip(objects, ends):
            exb_so_rows.append([exb_sector, group_id, place_id, base, *collectable(data[o:end]), *teleporter(data[o:end]), *layout_v70(data, o, end, group_id)])
            for opt in scene_object_options(data[o:end]):
                exb_opt_rows.append([exb_sector, scene_obj_type, group_id, place_id, *opt[:7], json.dumps(opt[7], separators=(",", ":"), ensure_ascii=False) if opt[7] else ""])

        for spot in spots(data, group_id):
            exb_spot_rows.append([exb_sector, group_id, *spot])

        for pin in map_pins(data, group_id):
            exb_pin_rows.append([exb_sector, group_id, *pin])

        npcs = scene_objects(data, group_id, npc_base_ids)
        npc_ends = [o for o, _, _ in npcs[1:]] + [len(data)]
        for (o, place_id, base), end in zip(npcs, npc_ends):
            exb_npc_rows.append([exb_sector, group_id, place_id, base, *npc_layout_v70(data, o, end, group_id)])
            for opt in npc_options(data, o):
                exb_opt_rows.append([exb_sector, npc_type, group_id, place_id, *opt[:7], json.dumps(opt[7], separators=(",", ":"), ensure_ascii=False) if opt[7] else ""])

        for m in actor_group_re.finditer(data):
            r = MessagePackReader(data)
            r.offset = m.start()
            try:
                obj = r.unpack()
            except Exception:
                continue
            if isinstance(obj, dict) and "ObjectIds" in obj and obj.get("GroupId") == group_id:
                ids_str = ",".join(str(int(x)) for x in obj["ObjectIds"])
                group_rows.append([exb_sector, group_id, int(obj["Id"]), int(obj.get("ObjectType", 0)), ids_str])

    _merge_sector_groups_tsv(TARGET / "share/statussyncfight/level/sceneconfig/LevelNpc.tsv", exb_sector, exb_groups, exb_npc_rows, group_col=1)
    _merge_sector_groups_tsv(TARGET / "share/statussyncfight/level/sceneconfig/LevelSceneObject.tsv", exb_sector, exb_groups, exb_so_rows, group_col=1)
    _merge_sector_groups_tsv(TARGET / "share/statussyncfight/level/sceneconfig/LevelSpot.tsv", exb_sector, exb_groups, exb_spot_rows, group_col=1)
    _merge_sector_groups_tsv(TARGET / "share/statussyncfight/level/sceneconfig/LevelMapPin.tsv", exb_sector, exb_groups, exb_pin_rows, group_col=1)
    _merge_sector_groups_tsv(TARGET / "share/statussyncfight/level/sceneconfig/LevelInteractOption.tsv", exb_sector, exb_groups, exb_opt_rows, group_col=2)

    group_path = TARGET / "share/statussyncfight/level/sceneconfig/LevelActorGroup.tsv"
    write_tsv(group_path, ["Sector", "ConfigGroupId", "ActorGroupId", "ObjectType", "ObjectIds"], group_rows)
    print(f"{group_path}: {len(group_rows)} actor groups")


def update_npc_skill_ball_layers() -> None:
    """Add/refresh SkillBallLayerCount, StateTreeId, and WeaponEquipId[1..9] on Npc.tsv from authoritative en-7.0 Npc.json."""
    npc_json = EN70_BYTES / "share/statussyncfight/npc/Npc.json"
    npc_tsv = TARGET / "share/statussyncfight/npc/Npc.tsv"
    data = json.loads(npc_json.read_text(encoding="utf-8"))
    rows_json = data if isinstance(data, list) else list(data.values())
    layers = {str(r["Id"]): str(int(r.get("SkillBallLayerCount") or 0)) for r in rows_json if "Id" in r}
    state_trees = {str(r["Id"]): str(int(r.get("StateTreeId") or 0)) for r in rows_json if "Id" in r}
    equips = {
        str(r["Id"]): [str(int(e)) for e in (r.get("WeaponEquipId") or []) if int(e) > 0]
        for r in rows_json if "Id" in r
    }

    lines = npc_tsv.read_text(encoding="utf-8").splitlines()
    header = lines[0].split("\t")
    # Drop any bogus bare WeaponEquipId column (Npc.tsv already has WeaponEquipId[1]..WeaponEquipId[9]).
    drop_col = header.index("WeaponEquipId") if "WeaponEquipId" in header else -1
    if drop_col != -1:
        header.pop(drop_col)
    if "SkillBallLayerCount" in header:
        col_layer = header.index("SkillBallLayerCount")
    else:
        col_layer = len(header)
        header.append("SkillBallLayerCount")
    if "StateTreeId" in header:
        col_state_tree = header.index("StateTreeId")
    else:
        col_state_tree = len(header)
        header.append("StateTreeId")
    weapon_cols = [header.index(f"WeaponEquipId[{i}]") for i in range(1, 10) if f"WeaponEquipId[{i}]" in header]

    out = ["\t".join(header)]
    updated_layers = 0
    updated_state_trees = 0
    updated_equips = 0
    for line in lines[1:]:
        parts = line.split("\t")
        if drop_col != -1 and drop_col < len(parts):
            parts.pop(drop_col)
        while len(parts) < len(header):
            parts.append("")
        val_layer = layers.get(parts[0], "0")
        if val_layer != "0":
            updated_layers += 1
        parts[col_layer] = val_layer
        val_state_tree = state_trees.get(parts[0], "0")
        if val_state_tree != "0":
            updated_state_trees += 1
        parts[col_state_tree] = val_state_tree
        eq_list = equips.get(parts[0], [])
        if eq_list:
            updated_equips += 1
        for slot, col_idx in enumerate(weapon_cols):
            parts[col_idx] = eq_list[slot] if slot < len(eq_list) else ""
        out.append("\t".join(parts))
    npc_tsv.write_text("\n".join(out) + "\n", encoding="utf-8")
    print(f"{npc_tsv}: SkillBallLayerCount ({updated_layers} non-zero), StateTreeId ({updated_state_trees} non-zero), WeaponEquipId[1..9] ({updated_equips} non-empty)")


def import_equip_table() -> None:
    """Import Id and DefaultHide from authoritative en-7.0 Equip.json into Equip.tsv."""
    equip_json = EN70_BYTES / "share/statussyncfight/equip/Equip.json"
    data = json.loads(equip_json.read_text(encoding="utf-8"))
    rows_json = data if isinstance(data, list) else list(data.values())
    rows = [[int(r["Id"]), 1 if r.get("DefaultHide") else 0] for r in rows_json if "Id" in r]
    rows.sort(key=lambda r: r[0])
    out_path = TARGET / "share/statussyncfight/equip/Equip.tsv"
    out_path.parent.mkdir(parents=True, exist_ok=True)
    write_tsv(out_path, ["Id", "DefaultHide"], rows)
    print(f"{out_path}: {len(rows)} equips ({sum(r[1] for r in rows)} DefaultHide=1)")


def update_level_npc_decision_clusters() -> None:
    """Add/refresh DecisionClusterId on LevelNpc.tsv from authoritative en-7.0 ConfigGroup_* binaries."""
    level_npc_tsv = TARGET / "share/statussyncfight/level/sceneconfig/LevelNpc.tsv"
    sceneconfig_root = EN70_BYTES / "share/statussyncfight/level/sceneconfig"
    cluster_marker = b"\xafDecisionCluster\x81\xa9ClusterId"

    # Parse (sector, group_id, place_id) -> cluster_id from every ConfigGroup_* referenced in LevelNpc.tsv.
    lines = level_npc_tsv.read_text(encoding="utf-8").splitlines()
    header = lines[0].split("\t")
    if "DecisionClusterId" in header:
        col = header.index("DecisionClusterId")
    else:
        col = len(header)
        header.append("DecisionClusterId")

    groups_needed: set[tuple[str, int]] = set()
    for line in lines[1:]:
        parts = line.split("\t")
        if len(parts) >= 3:
            groups_needed.add((parts[0], int(parts[1])))

    clusters: dict[tuple[str, int, int], int] = {}
    for sector, group_id in sorted(groups_needed):
        cg_path = sceneconfig_root / sector / f"ConfigGroup_{group_id}"
        if not cg_path.exists():
            continue
        data = cg_path.read_bytes()
        # Find every NPC record (array of 56 items starting with PlaceId) that contains DecisionCluster.ClusterId.
        pos = 0
        while True:
            idx = data.find(cluster_marker, pos)
            if idx == -1:
                break
            pos = idx + len(cluster_marker)
            r = MessagePackReader(data)
            r.offset = pos
            try:
                cid = int(r.unpack())
            except Exception:
                continue
            # Scan backwards up to 220 bytes for the enclosing 56-element (0xdc 0x00 0x38) NPC record header.
            search_start = max(0, idx - 220)
            rec_hdr = data.rfind(b"\xdc\x00\x38", search_start, idx)
            if rec_hdr == -1:
                continue
            r2 = MessagePackReader(data)
            r2.offset = rec_hdr + 3
            try:
                place_id = int(r2.unpack())
            except Exception:
                continue
            clusters[(sector, group_id, place_id)] = cid

    out = ["\t".join(header)]
    nonzero = 0
    for line in lines[1:]:
        parts = line.split("\t")
        while len(parts) < len(header):
            parts.append("0")
        cid = clusters.get((parts[0], int(parts[1]), int(parts[2])), 0)
        if cid > 0:
            nonzero += 1
        parts[col] = str(cid)
        out.append("\t".join(parts))
    level_npc_tsv.write_text("\n".join(out) + "\n", encoding="utf-8")
    print(f"{level_npc_tsv}: DecisionClusterId populated ({nonzero} non-zero NPCs)")


def import_npc_script_init() -> None:
    """Extract ScriptInit(isGainControl == false) attrib additives and magics from en-7.0 char_*.lua."""
    char_dir = EN70_BYTES.parent / "lua/dlcfight/character"
    # Map ENpcAttrib names used in char_*.lua AddNpcAttribAdditiveOptimise to enum indices (from DlcWorldAttrib.tsv).
    attrib_cols = (TARGET / "share/dlcworld/DlcWorldAttrib.tsv").read_text(encoding="utf-8").splitlines()[0].split("\t")[1:]
    attrib_index = {name: i for i, name in enumerate(attrib_cols)}

    add_attrib_re = re.compile(
        r"self\._proxy:AddNpcAttribAdditiveOptimise\(\s*self\._uuid\s*,\s*([A-Za-z0-9_]+)\s*,\s*(-?\d+)\s*,\s*(-?\d+)\s*\)"
    )
    apply_magic_re = re.compile(
        r"self\._proxy:ApplyMagic\(\s*self\._uuid\s*,\s*self\._uuid\s*,\s*(\d+)\s*(?:,\s*(-?\d+))?\s*(?:,\s*(-?\d+))?\s*(?:,\s*(-?\d+))?\s*\)"
    )
    helper_call_re = re.compile(r"self:([A-Za-z0-9_]+)\(\s*\)")

    def extract_if_not_gain_control(src: str) -> str:
        # Locate ScriptInit(...) body and extract its `if not isGainControl then ... end` block (respecting nested if/end).
        m = re.search(r"function\s+\w+:ScriptInit\([^)]*\)", src)
        if not m:
            return ""
        body_start = m.end()
        m_if = re.search(r"\bif\s+not\s+isGainControl\s+then\b", src[body_start:])
        if not m_if:
            return ""
        pos = body_start + m_if.end()
        depth = 1
        out_lines: list[str] = []
        for line in src[pos:].splitlines():
            code = line.split("--", 1)[0]
            if re.search(r"\b(if|for|while|function)\b", code):
                depth += len(re.findall(r"\b(if|for|while|function)\b", code))
            if re.search(r"\belseif\b", code):
                # elseif does not open a new block; undo the `if` substring match if any (word boundary prevents it anyway)
                pass
            if re.search(r"\belse\b", code) and depth == 1:
                break
            ends = len(re.findall(r"\bend\b", code))
            depth -= ends
            if depth <= 0:
                break
            out_lines.append(code)
        return "\n".join(out_lines)

    def extract_helper(src: str, fn_name: str) -> str:
        m = re.search(rf"function\s+\w+:{re.escape(fn_name)}\([^)]*\)", src)
        if not m:
            return ""
        depth = 1
        out_lines: list[str] = []
        for line in src[m.end():].splitlines():
            code = line.split("--", 1)[0]
            depth += len(re.findall(r"\b(if|for|while|function)\b", code))
            depth -= len(re.findall(r"\bend\b", code))
            if depth <= 0:
                break
            out_lines.append(code)
        return "\n".join(out_lines)

    rows: list[list[object]] = []
    for p in sorted(char_dir.glob("char_*.lua")):
        m_id = re.fullmatch(r"char_(\d+)\.lua", p.name)
        if not m_id:
            continue
        script_id = int(m_id.group(1))
        src = p.read_text(encoding="utf-8", errors="replace")
        block = extract_if_not_gain_control(src)
        if not block:
            continue
        # Expand any zero-arg self:Helper() calls in order.
        expanded_lines: list[str] = []
        for line in block.splitlines():
            hm = helper_call_re.search(line)
            if hm:
                expanded_lines.extend(extract_helper(src, hm.group(1)).splitlines())
            else:
                expanded_lines.append(line)
        expanded = "\n".join(expanded_lines)

        att_parts: list[str] = []
        for am in add_attrib_re.finditer(expanded):
            key, val, pct = am.group(1), int(am.group(2)), int(am.group(3))
            idx = int(key) if key.isdigit() else attrib_index.get(key)
            if idx is not None:
                att_parts.append(f"{idx}:{val}:{pct}")
        mag_parts: list[str] = []
        for mm in apply_magic_re.finditer(expanded):
            mid = int(mm.group(1))
            lv = int(mm.group(2)) if mm.group(2) is not None else 1
            cnt = int(mm.group(4)) if mm.group(4) is not None else 1
            if cnt <= 0:
                cnt = 1
            mag_parts.append(f"{mid}:{lv}:{cnt}")
        if att_parts or mag_parts:
            rows.append([script_id, "|".join(att_parts), "|".join(mag_parts)])

    out_path = TARGET / "share/statussyncfight/npc/NpcScriptInit.tsv"
    write_tsv(out_path, ["Id", "AttribAdditives", "Magics"], rows)
    print(f"{out_path}: {len(rows)} character ScriptInit rows")


def import_mob_spawners() -> None:
    """Extract XTableMobSpawnerComp scene-object components from en-7.0 ConfigGroup_* files into LevelMobSpawner.tsv."""
    class SpawnerReader(MessagePackReader):
        def read_vec3(self) -> list[float]:
            return [round(float(self.unpack()), 4), round(float(self.unpack()), 4), round(float(self.unpack()), 4)]

        def unpack_map(self, n: int) -> dict[object, object]:
            out: dict[object, object] = {}
            for _ in range(n):
                k = self.unpack()
                if k in ("p", "ea"):
                    out[k] = self.read_vec3()
                elif k in ("st", "wsr"):
                    h = self.unpack()
                    body = self.unpack_spawner()
                    out[k] = {"hash": h, "body": body}
                elif k == "Vector2Value":
                    out[k] = [float(self.unpack()), float(self.unpack())]
                elif k == "Vector3Value":
                    out[k] = self.read_vec3()
                else:
                    out[k] = self.unpack_spawner()
            return out

        def unpack_spawner(self) -> object:
            b = self.data[self.offset]
            if 0x80 <= b <= 0x8F:
                self.offset += 1
                return self.unpack_map(b & 0x0F)
            if b == 0xDE:
                self.offset += 1
                return self.unpack_map(int.from_bytes(self.read(2), "big"))
            if 0x90 <= b <= 0x9F:
                self.offset += 1
                return [self.unpack_spawner() for _ in range(b & 0x0F)]
            if b == 0xDC:
                self.offset += 1
                return [self.unpack_spawner() for _ in range(int.from_bytes(self.read(2), "big"))]
            return self.unpack()

    so_script = Path("Scripts/import_bigworld_scene_objects_4_7.py")
    g = {"__name__": "import_bigworld_scene_objects_4_7", "__file__": str(so_script)}
    exec(compile(so_script.read_text(encoding="utf-8").split("\ndef main")[0], str(so_script), "exec"), g)

    scene_root = EN70_BYTES / "share/statussyncfight/level/sceneconfig"
    rows: list[list[object]] = []
    seen: set[tuple[str, int, int]] = set()
    markers = (b"\x83\xa1c\x84\xa2st", b"\x83\xa1c\x83\xa2st", b"\x82\xa1c\x84\xa2st", b"\x82\xa1c\x83\xa2st")

    for cg_path in sorted(scene_root.rglob("ConfigGroup_*")):
        if cg_path.suffix:
            continue
        m_id = re.match(r"ConfigGroup_(\d+)$", cg_path.name)
        if not m_id:
            continue
        sector = cg_path.parent.name
        group_id = int(m_id.group(1))
        data = cg_path.read_bytes()

        # Find all XTableMobSpawnerComp occurrences.
        hits: list[int] = []
        for marker in markers:
            pos = 0
            while True:
                idx = data.find(marker, pos)
                if idx == -1:
                    break
                hits.append(idx)
                pos = idx + len(marker)
        if not hits:
            continue
        hits.sort()
        spans = _scene_object_spans(data, group_id, g)

        for idx in hits:
            place_id = 0
            for start, end, pid in spans:
                if start <= idx < end:
                    place_id = pid
                    break
            if place_id == 0:
                continue
            key = (sector, group_id, place_id)
            if key in seen:
                continue
            r = SpawnerReader(data)
            r.offset = idx
            try:
                obj = r.unpack_spawner()
            except Exception:
                continue
            if not isinstance(obj, dict) or not isinstance(obj.get("w"), list):
                continue
            common = obj.get("c") if isinstance(obj.get("c"), dict) else {}
            is_loop = 1 if common.get("il") else 0
            ai = obj.get("ai") if isinstance(obj.get("ai"), dict) else {}
            dc = ai.get("DecisionCluster") if isinstance(ai.get("DecisionCluster"), dict) else {}
            cluster_id = int(dc.get("ClusterId") or 0)
            waves_out = []
            for w in obj["w"]:
                if not isinstance(w, dict):
                    continue
                mc = int(w.get("mc") or 0)
                kp = w.get("kp") if isinstance(w.get("kp"), dict) else {}
                kinds = [int(k["nti"]) for k in (kp.get("k") or []) if isinstance(k, dict) and int(k.get("nti") or 0) > 0]
                ap = w.get("ap") if isinstance(w.get("ap"), dict) else {}
                ai_list = [int(x or 0) for x in (ap.get("ai") or [])]
                fai = int(ap.get("fai") or 0)
                cm = int(w.get("cm") or 0)
                spm = int(w.get("spm") or 0)
                sfm = int(w.get("sfm") or 0)
                fsi = int(w.get("fsi") or 0)
                camp = int(w.get("c") if w.get("c") is not None else 2)
                buffs = [int(b) for b in (w.get("bi") or []) if int(b or 0) > 0]
                spots = []
                for s in (w.get("sp") or []):
                    if isinstance(s, dict) and isinstance(s.get("p"), list) and len(s["p"]) == 3:
                        ea = s.get("ea") if isinstance(s.get("ea"), list) and len(s["ea"]) == 3 else [0.0, 0.0, 0.0]
                        spots.append([s["p"][0], s["p"][1], s["p"][2], ea[1]])
                if mc > 0 and kinds and spots:
                    wave_entry: dict[str, object] = {
                        "mc": mc,
                        "kinds": kinds,
                        "attribId": fai,
                        "camp": camp,
                        "buffs": buffs,
                        "spots": spots,
                    }
                    if ai_list:
                        wave_entry["attribIds"] = ai_list
                    if cm:
                        wave_entry["cm"] = cm
                    if spm:
                        wave_entry["spm"] = spm
                    if sfm:
                        wave_entry["sfm"] = sfm
                    if fsi:
                        wave_entry["fsi"] = fsi
                    waves_out.append(wave_entry)
            if not waves_out:
                continue
            seen.add(key)
            rows.append([
                sector,
                group_id,
                place_id,
                is_loop,
                cluster_id,
                json.dumps(waves_out, separators=(",", ":")),
            ])

    out_path = TARGET / "share/statussyncfight/level/sceneconfig/LevelMobSpawner.tsv"
    write_tsv(out_path, ["Sector", "ConfigGroupId", "SceneObjectPlaceId", "IsLoop", "DecisionClusterId", "WavesJson"], rows)
    print(f"{out_path}: {len(rows)} mob spawners")


def update_scene_object_custom_states() -> None:
    """Populate InitialCustomState column in LevelSceneObject.tsv from en-7.0 ConfigGroup_* XTableSceneObjectCustomStateComp."""
    scene_root = EN70_BYTES / "share/statussyncfight/level/sceneconfig"
    so_tsv = TARGET / "share/statussyncfight/level/sceneconfig/LevelSceneObject.tsv"
    lines = so_tsv.read_text(encoding="utf-8").splitlines()
    header = lines[0].split("\t")
    if "InitialCustomState" not in header:
        header.append("InitialCustomState")
    col = header.index("InitialCustomState")

    # Known PlaceIds per (sector, group_id) from LevelSceneObject.tsv so we match the exact enclosing SceneObject.
    known_pids: dict[tuple[str, int], set[int]] = {}
    for line in lines[1:]:
        parts = line.split("\t")
        known_pids.setdefault((parts[0].lower(), int(parts[1])), set()).add(int(parts[2]))

    marker = b"CustomStateType"
    states: dict[tuple[str, int, int], int] = {}
    action_rows: list[list[object]] = []
    seen_action_keys: set[tuple[str, int, int]] = set()
    matched = 0
    total = 0
    for cg_path in sorted(scene_root.rglob("ConfigGroup_*")):
        if cg_path.suffix:
            continue
        m_id = re.match(r"ConfigGroup_(\d+)$", cg_path.name)
        if not m_id:
            continue
        sector = cg_path.parent.name.lower()
        group_id = int(m_id.group(1))
        valid_pids = known_pids.get((sector, group_id), set())
        if not valid_pids:
            continue
        data = cg_path.read_bytes()
        pos = 0
        while True:
            idx = data.find(marker, pos)
            if idx == -1:
                break
            pos = idx + len(marker)
            start = idx - 2
            if start < 0 or not (0x80 <= data[start] <= 0x8F):
                continue
            total += 1
            r = Quest7Reader(data)
            r.offset = start
            try:
                comp = r.unpack()
            except Exception:
                continue
            if not isinstance(comp, dict) or "InitialCustomState" not in comp:
                continue
            init_state = int(comp["InitialCustomState"])
            # Scan backwards up to 16KB for the nearest repeated uint32 PlaceId (dict key + record[0]) in valid_pids.
            chunk_start = max(0, idx - 16384)
            chunk = data[chunk_start:idx]
            place_id = 0
            for j in range(len(chunk) - 13, -1, -1):
                if chunk[j] == 0xCE:
                    v = int.from_bytes(chunk[j + 1 : j + 5], "big")
                    if v in valid_pids:
                        for d in range(5, 12):
                            if j + d + 5 <= len(chunk) and chunk[j + d] == 0xCE:
                                if int.from_bytes(chunk[j + d + 1 : j + d + 5], "big") == v:
                                    place_id = v
                                    break
                        if place_id:
                            break
            if place_id:
                key = (sector, group_id, place_id)
                states[key] = init_state
                matched += 1
                if key not in seen_action_keys:
                    enter_raw = comp.get("StateEnterActions")
                    exit_raw = comp.get("StateExitActions")
                    enter_map = {str(k): v for k, v in enter_raw.items() if isinstance(v, list) and v} if isinstance(enter_raw, dict) else {}
                    exit_map = {str(k): v for k, v in exit_raw.items() if isinstance(v, list) and v} if isinstance(exit_raw, dict) else {}
                    if enter_map or exit_map:
                        seen_action_keys.add(key)
                        action_rows.append([
                            sector,
                            group_id,
                            place_id,
                            init_state,
                            json.dumps(enter_map, separators=(",", ":")),
                            json.dumps(exit_map, separators=(",", ":")),
                        ])

    out = ["\t".join(header)]
    nonzero = 0
    for line in lines[1:]:
        parts = line.split("\t")
        while len(parts) < len(header):
            parts.append("0")
        st = states.get((parts[0].lower(), int(parts[1]), int(parts[2])), 0)
        if st > 0:
            nonzero += 1
        parts[col] = str(st)
        out.append("\t".join(parts))
    so_tsv.write_text("\n".join(out) + "\n", encoding="utf-8")
    cs_tsv = TARGET / "share/statussyncfight/level/sceneconfig/LevelSceneObjectCustomState.tsv"
    write_tsv(cs_tsv, ["Sector", "ConfigGroupId", "PlaceId", "InitialState", "EnterActionsJson", "ExitActionsJson"], action_rows)
    print(f"{so_tsv}: InitialCustomState populated ({nonzero} non-zero, matched {matched}/{total}); {cs_tsv}: {len(action_rows)} stateful action rows")


def import_level_present_flows() -> None:
    """Extract server-side LoadLevelNpc/LoadSceneObject/NpcDie wave & boss flows from en-7.0 level_*_present.lua scripts."""
    lua_path = EN70_BYTES.parent / "lua/dlcfight/level/level_70101_present.lua"
    rows: list[list[object]] = []
    if lua_path.exists():
        src = lua_path.read_text(encoding="utf-8", errors="replace")
        fields: dict[str, int] = {}
        for m in re.finditer(r"self\.(_\w+)\s*=\s*(\d+)", src):
            fields[m.group(1)] = int(m.group(2))
        def f(name: str) -> int:
            return fields.get(name, 0)
        def ids(*names: str) -> str:
            return ",".join(str(f(n)) for n in names if f(n) > 0)
        m_start = re.search(r'eventArgs\.DramaName\s*==\s*"([^"]+)"[\s\S]{0,160}?LoadTeachNpcAfterDrama', src)
        m_stop = re.search(r'eventArgs\.DramaName\s*==\s*"([^"]+)"[\s\S]{0,160}?KillTeachStopNpc', src)
        m_boss = re.search(r'eventArgs\.DramaName\s*==\s*"([^"]+)"[\s\S]{0,160}?StartBossMissileFlow', src)
        if m_start and f("_TeachEndNpc"):
            rows.append([
                70101,
                m_start.group(1),
                m_stop.group(1) if m_stop else "",
                f("_TeachStopNpc"),
                f("_TeachEndNpc"),
                ids("_TeachSceneObject", "_TeachSceneObject1", "_TeachSceneObject2", "_TeachSceneObject3", "_TeachEndSceneObject"),
                ids("_Teach1Npc1", "_Teach1Npc2"),
                ids("_Teach2Npc1", "_Teach2Npc2", "_Teach2Npc3"),
                ids("_TeachSceneObject", "_TeachSceneObject1"),
                ids("_Teach3Npc1", "_Teach3Npc3", "_Teach3Npc2"),
                f("_TeachFinalNpc"),
                ids("_TeachEndSceneObject", "_TeachSceneObject2", "_TeachSceneObject3"),
                m_boss.group(1) if m_boss else "",
                f("_BossNpc"),
                f("_MoveTrigger"),
            ])
    out_path = TARGET / "share/statussyncfight/level/LevelPresentScriptFlow.tsv"
    write_tsv(out_path, [
        "LevelId", "TeachStartDrama", "TeachStopDrama", "TeachStopNpc", "TeachEndNpc", "TeachInitSceneObjects",
        "Wave1Npcs", "Wave2Npcs", "Wave3UnloadSceneObjects", "Wave3Npcs", "FinalNpc",
        "EndUnloadSceneObjects", "BossStartDrama", "BossNpc", "BossSceneObject",
    ], rows)
    print(f"{out_path}: {len(rows)} present-script server flows")


def import_scene_object_triggers() -> dict[int, str]:
    """Extract XTableSceneObjectTriggerCompNew trigger enter/exit action lists from en-7.0 ConfigGroup_*."""
    so_script = Path("Scripts/import_bigworld_scene_objects_4_7.py")
    g = {"__name__": "import_bigworld_scene_objects_4_7", "__file__": str(so_script)}
    exec(compile(so_script.read_text(encoding="utf-8").split("\ndef main")[0], str(so_script), "exec"), g)
    g["_g"]["QuestReader"] = Quest7Reader
    scene_objects, read_int, array_header = g["scene_objects"], g["read_int"], g["array_header"]

    scene_root = EN70_BYTES / "share/statussyncfight/level/sceneconfig"
    rows: list[list[object]] = []
    action_types: dict[int, str] = {}

    def collect_types(actions: list) -> None:
        for act in actions:
            if isinstance(act, dict) and "ActionType" in act:
                p = act.get("Params")
                if isinstance(p, dict) and "$type" in p:
                    action_types[int(act["ActionType"])] = str(p["$type"])

    for sector in ("newscene0700", "skygarden_scene00001exb"):
        sdir = scene_root / sector
        if not sdir.exists():
            continue
        for cg_path in sorted(sdir.glob("ConfigGroup_*")):
            if cg_path.suffix:
                continue
            group_id = int(cg_path.name.split("_")[1])
            if sector == "skygarden_scene00001exb" and group_id != 20700001:
                continue
            data = cg_path.read_bytes()
            for o, place_id, _ in scene_objects(data, group_id):
                _, start = read_int(data, o)
                _, pos = array_header(data, start)
                r = Quest7Reader(data)
                r.offset = pos
                for _ in range(3):
                    MessagePackReader.unpack(r)
                for _ in range(6):
                    MessagePackReader.unpack(r)
                for _ in range(3):
                    MessagePackReader.unpack(r)
                if r.offset >= len(data) or data[r.offset] == 0xC0:
                    continue
                tc_cnt, r.offset = array_header(data, r.offset)
                if tc_cnt < 1 or data[r.offset] == 0xC0:
                    continue
                t_cnt, r.offset = array_header(data, r.offset)
                for tidx in range(t_cnt):
                    if data[r.offset] == 0xC0:
                        r.offset += 1
                        continue
                    f_cnt, r.offset = array_header(data, r.offset)
                    touch_type = 0
                    enter_grp = None
                    exit_grp = None
                    for k in range(f_cnt):
                        if k == 2:
                            touch_type = int(MessagePackReader.unpack(r) or 0)
                        elif k in (3, 4, 5):
                            for _ in range(3):
                                MessagePackReader.unpack(r)
                        elif k == 7:
                            enter_grp = r.unpack()
                        elif k == 8:
                            exit_grp = r.unpack()
                        elif k == 9:
                            if data[r.offset] == 0xC0:
                                r.offset += 1
                            else:
                                mv_cnt, r.offset = array_header(data, r.offset)
                                for _ in range(mv_cnt * 3):
                                    MessagePackReader.unpack(r)
                        else:
                            MessagePackReader.unpack(r)
                    enter_actions = enter_grp.get("ActionList") if isinstance(enter_grp, dict) else None
                    exit_actions = exit_grp.get("ActionList") if isinstance(exit_grp, dict) else None
                    if not enter_actions and not exit_actions:
                        continue
                    if enter_actions:
                        collect_types(enter_actions)
                    if exit_actions:
                        collect_types(exit_actions)
                    enter_logic = int(enter_grp.get("LogicType") or 0) if isinstance(enter_grp, dict) else 0
                    exit_logic = int(exit_grp.get("LogicType") or 0) if isinstance(exit_grp, dict) else 0
                    enter_cond = enter_grp.get("TriggerCondition") if isinstance(enter_grp, dict) else None
                    exit_cond = exit_grp.get("TriggerCondition") if isinstance(exit_grp, dict) else None
                    rows.append([
                        sector,
                        group_id,
                        place_id,
                        tidx + 1,
                        touch_type,
                        enter_logic,
                        json.dumps(enter_cond, separators=(",", ":"), ensure_ascii=False) if enter_cond else "",
                        json.dumps(enter_actions, separators=(",", ":"), ensure_ascii=False) if enter_actions else "",
                        exit_logic,
                        json.dumps(exit_cond, separators=(",", ":"), ensure_ascii=False) if exit_cond else "",
                        json.dumps(exit_actions, separators=(",", ":"), ensure_ascii=False) if exit_actions else "",
                    ])

    out_path = TARGET / "share/statussyncfight/level/sceneconfig/LevelSceneObjectTrigger.tsv"
    write_tsv(out_path, [
        "Sector", "ConfigGroupId", "PlaceId", "TriggerId", "TouchType",
        "EnterLogicType", "EnterConditionJson", "EnterActionsJson",
        "ExitLogicType", "ExitConditionJson", "ExitActionsJson",
    ], rows)
    print(f"{out_path}: {len(rows)} scene object triggers")
    return action_types


def import_reward_distributions() -> None:
    """Import en-7.0 RewardDistributionGroup_* and FightItem.json into authoritative TSVs."""
    class RdReader(Quest7Reader):
        def unpack(self):
            code = self.data[self.offset]
            if 0x80 <= code <= 0x8F or code in (0xDE, 0xDF):
                self.offset += 1
                out = {}
                for _ in range(self._count(code)):
                    key = self.unpack()
                    if key in ("Params", "MethodParams") and self.data[self.offset] in (0xCE, 0xD2):
                        h = MessagePackReader.unpack(self)
                        body = self.unpack()
                        out[key] = {"$hash": h, "body": body}
                    else:
                        value = self.unpack()
                        if isinstance(value, str) and (key in self.UNION_KEYS or value.startswith("XConfig")):
                            value = self._glue(value)
                        out[key] = value
                return out
            return super().unpack()

    rd_dir = EN70_BYTES / "share/statussyncfight/rewarddistribution/groups"
    rows: list[list[object]] = []
    if rd_dir.exists():
        for p in sorted(rd_dir.glob("RewardDistributionGroup_*")):
            if p.suffix == ".json":
                continue
            raw = p.read_bytes()
            r = RdReader(raw)
            obj = r.unpack()
            if r.offset != len(raw):
                raise ValueError(f"{p.name}: unread bytes {r.offset}/{len(raw)}")
            group_key = str(obj.get("GroupKey") or p.name.replace("RewardDistributionGroup_", ""))
            for idx, pr in enumerate(obj.get("Processes") or []):
                if not isinstance(pr, dict):
                    continue
                st = int(pr.get("SourceType") or 0)
                params = pr.get("Params")
                body = params.get("body") if isinstance(params, dict) else params
                level_id = 0
                target_id = 0
                sub_id = 0
                enable_death = 1
                enable_frame = 0
                if st == 2 and isinstance(body, dict):
                    target_id = int(body.get("BtHostId") or 0)
                    sub_id = int(body.get("BtNodeId") or 0)
                elif st in (1, 4) and isinstance(body, dict):
                    level_id = int(body.get("LevelId") or 0)
                    target_id = int(body.get("PlaceId") or 0)
                    enable_death = 1 if body.get("EnableDeathDrop", True) else 0
                    enable_frame = 1 if body.get("EnableFrameDrop", False) else 0
                elif st in (5, 6) and isinstance(body, list) and len(body) >= 3:
                    level_id = int(body[0] or 0)
                    target_id = int(body[1] or 0)
                    sub_id = int(body[2] or 0)
                    enable_death = 1 if (len(body) > 3 and body[3]) else 0
                    enable_frame = 1 if (len(body) > 4 and body[4]) else 0
                drop_dict = pr.get("DropContentDict") or {}
                drop_clean = {str(k): int(v) for k, v in drop_dict.items() if int(v or 0) > 0} if isinstance(drop_dict, dict) else {}
                fight_list = [int(x) for x in (pr.get("FightRewardContentList") or []) if int(x or 0) > 0]
                if not drop_clean and not fight_list:
                    continue
                rows.append([
                    group_key,
                    idx,
                    st,
                    level_id,
                    target_id,
                    sub_id,
                    int(pr.get("RewardStage") or 0),
                    json.dumps(drop_clean, separators=(",", ":")) if drop_clean else "",
                    ",".join(str(x) for x in fight_list),
                    enable_death,
                    enable_frame,
                ])

    out_rd = TARGET / "share/statussyncfight/rewarddistribution/LevelRewardDistribution.tsv"
    out_rd.parent.mkdir(parents=True, exist_ok=True)
    write_tsv(out_rd, [
        "GroupKey", "ProcessIndex", "SourceType", "LevelId", "TargetId", "SubId",
        "RewardStage", "DropContentJson", "FightRewardIds", "EnableDeathDrop", "EnableFrameDrop",
    ], rows)
    print(f"{out_rd}: {len(rows)} reward distribution processes")

    fi_json = EN70_BYTES / "share/statussyncfight/fightreward/FightItem.json"
    fi_rows: list[list[object]] = []
    if fi_json.exists():
        data = json.loads(fi_json.read_text(encoding="utf-8"))
        items = data.values() if isinstance(data, dict) else data
        for item in sorted((x for x in items if isinstance(x, dict) and int(x.get("Id") or 0) > 0), key=lambda x: int(x["Id"])):
            fi_rows.append([
                int(item["Id"]),
                int(item.get("BuffId") or 0),
                int(item.get("EnergyType") or 0),
                int(item.get("EnergyAmount") or 0),
                int(item.get("DropCount") or 0),
                int(item.get("DropVisualSectionGroupId") or 0),
            ])
    out_fi = TARGET / "share/statussyncfight/fightreward/FightItem.tsv"
    out_fi.parent.mkdir(parents=True, exist_ok=True)
    write_tsv(out_fi, ["Id", "BuffId", "EnergyType", "EnergyAmount", "DropCount", "DropVisualSectionGroupId"], fi_rows)
    print(f"{out_fi}: {len(fi_rows)} fight items")


def import_level_plays() -> dict[int, str]:
    lp_dir = EN70_BYTES / "share/statussyncfight/levelplay"
    rows = []
    action_types: dict[int, str] = {}

    def walk(x):
        if isinstance(x, dict):
            if "ActionType" in x and isinstance(x.get("Params"), dict) and "$type" in x["Params"]:
                action_types[int(x["ActionType"])] = str(x["Params"]["$type"])
            for v in x.values():
                walk(v)
        elif isinstance(x, list):
            for v in x:
                walk(v)

    if lp_dir.exists():
        for p in sorted(lp_dir.glob("LevelPlay_*")):
            if p.suffix:
                continue
            raw = p.read_bytes()
            try:
                reader = Quest7Reader(raw)
                lp = reader.unpack()
            except Exception:
                continue
            if reader.offset != len(raw) or not isinstance(lp, dict) or not lp.get("Id"):
                continue
            bt = lp.get("BtConfig")
            start_acts = lp.get("StartActionList") or []
            stop_acts = lp.get("StopActionList") or []
            complete_acts = lp.get("CompleteActionList") or []
            walk(bt)
            walk(start_acts)
            walk(stop_acts)
            walk(complete_acts)
            rows.append([
                int(lp["Id"]),
                int(lp.get("LevelId") or 0),
                int(lp.get("Type") or 0),
                int(lp.get("QuestId") or 0),
                int(lp.get("QuestType") or 0),
                int(lp.get("NavPointStyleId") or 0),
                int(lp.get("ActorPlaceId") or 0),
                1 if lp.get("InitialDisable") else 0,
                json.dumps(start_acts, separators=(",", ":"), ensure_ascii=False, default=bytes.hex),
                json.dumps(stop_acts, separators=(",", ":"), ensure_ascii=False, default=bytes.hex),
                json.dumps(complete_acts, separators=(",", ":"), ensure_ascii=False, default=bytes.hex),
                json.dumps(bt, separators=(",", ":"), ensure_ascii=False, default=bytes.hex) if bt else "",
            ])

    rows.sort(key=lambda r: int(r[0]))
    out_path = TARGET / "share/statussyncfight/levelplay/DlcLevelPlayBt.tsv"
    out_path.parent.mkdir(parents=True, exist_ok=True)
    write_tsv(out_path, [
        "Id", "LevelId", "Type", "QuestId", "QuestType", "NavPointStyleId", "ActorPlaceId", "InitialDisable",
        "StartActionsJson", "StopActionsJson", "CompleteActionsJson", "BtConfig",
    ], rows)
    print(f"{out_path}: {len(rows)} LevelPlay configs")
    return action_types


def _scene_object_spans(data: bytes, group_id: int, g: dict) -> list[tuple[int, int, int]]:
    """Return [(start, end, place_id), ...] tightly bounded to each XTableSceneObjectNew record."""
    scene_objects, read_int, array_header, record_end, npc_base_ids = (
        g["scene_objects"], g["read_int"], g["array_header"], g["record_end"], g["NPC_BASE_IDS"],
    )
    objs = scene_objects(data, group_id)
    if not objs:
        return []
    npcs = scene_objects(data, group_id, npc_base_ids)
    last_cap = npcs[0][0] if npcs and npcs[0][0] > objs[-1][0] else len(data)
    ends = [o for o, _, _ in objs[1:]] + [last_cap]
    spans: list[tuple[int, int, int]] = []
    for i, ((o, place_id, _), end) in enumerate(zip(objs, ends)):
        _, start = read_int(data, o)
        if i == len(objs) - 1:
            cnt, _ = array_header(data, start)
            tail = cnt - 25
            if tail > 0:
                for vectors in (False, True):
                    r_end = record_end(data, start, end, group_id, count=tail, vectors=vectors)
                    if r_end is not None:
                        end = r_end
                        break
        spans.append((start, end, place_id))
    return spans


def import_scene_object_condition_actions() -> tuple[dict[int, str], set[tuple[str, int, int]]]:
    """Extract XTableSceneObjectConditionActionComp ActionGroupList from en-7.0 ConfigGroup_*."""
    so_script = Path("Scripts/import_bigworld_scene_objects_4_7.py")
    g = {"__name__": "import_bigworld_scene_objects_4_7", "__file__": str(so_script)}
    exec(compile(so_script.read_text(encoding="utf-8").split("\ndef main")[0], str(so_script), "exec"), g)

    scene_root = EN70_BYTES / "share/statussyncfight/level/sceneconfig"
    rows: list[list[object]] = []
    action_types: dict[int, str] = {}
    matched_keys: set[tuple[str, int, int]] = set()

    for sector in ("newscene0700", "skygarden", "skygarden_scene00001exb"):
        sdir = scene_root / sector
        if not sdir.exists():
            continue
        for cg_path in sorted(sdir.glob("ConfigGroup_*")):
            if cg_path.suffix:
                continue
            group_id = int(cg_path.name.split("_")[1])
            data = cg_path.read_bytes()
            for start, end, place_id in _scene_object_spans(data, group_id, g):
                idx = data.find(b"ActionGroupList", start, end)
                if idx == -1 or idx < 2 or not (0x80 <= data[idx - 2] <= 0x8F):
                    continue
                qr = Quest7Reader(data)
                qr.offset = idx - 2
                try:
                    comp = qr.unpack()
                except Exception:
                    continue
                groups = comp.get("ActionGroupList") if isinstance(comp, dict) else None
                if not isinstance(groups, list) or not groups:
                    continue
                if not any(isinstance(grp, dict) and "Condition" in grp and "ActionList" in grp for grp in groups):
                    continue
                matched_keys.add((sector, group_id, place_id))
                for gidx, grp in enumerate(groups):
                    if not isinstance(grp, dict):
                        continue
                    acts = grp.get("ActionList")
                    if not isinstance(acts, list) or not acts:
                        continue
                    for act in acts:
                        if isinstance(act, dict) and "ActionType" in act:
                            p = act.get("Params")
                            if isinstance(p, dict) and "$type" in p:
                                action_types[int(act["ActionType"])] = str(p["$type"])
                    rows.append([
                        sector,
                        group_id,
                        place_id,
                        gidx,
                        json.dumps(acts, separators=(",", ":"), ensure_ascii=False),
                    ])

    out_path = TARGET / "share/statussyncfight/level/sceneconfig/LevelSceneObjectConditionAction.tsv"
    write_tsv(out_path, ["Sector", "ConfigGroupId", "PlaceId", "ActionGroupIndex", "ActionsJson"], rows)
    print(f"{out_path}: {len(rows)} condition action groups")
    return action_types, matched_keys


def update_scene_object_v70_components(condition_action_keys: set[tuple[str, int, int]]) -> None:
    """Populate ComponentFlags bitmask column in LevelSceneObject.tsv from en-7.0 ConfigGroup_*."""
    so_script = Path("Scripts/import_bigworld_scene_objects_4_7.py")
    g = {"__name__": "import_bigworld_scene_objects_4_7", "__file__": str(so_script)}
    exec(compile(so_script.read_text(encoding="utf-8").split("\ndef main")[0], str(so_script), "exec"), g)

    flag_custom_state = 1
    flag_road_dynamic_appear = 2
    flag_air_wall = 4
    flag_level_effect_words = 8
    flag_condition_action = 16
    flag_combat_zone = 32
    flag_base_info = 64
    flag_trajectory = 128
    airwall_re = re.compile(rb"\x9a\xca....\xca....[\xc2\xc3]", re.S)
    traj_re = re.compile(rb"\x9a(?:[\x91-\x9f]|\xdc..)\x93(?:\xca.{4}){9}", re.S)

    scene_root = EN70_BYTES / "share/statussyncfight/level/sceneconfig"
    flags_map: dict[tuple[str, int, int], int] = {}

    for sector in ("newscene0700", "skygarden", "skygarden_scene00001exb"):
        sdir = scene_root / sector
        if not sdir.exists():
            continue
        for cg_path in sorted(sdir.glob("ConfigGroup_*")):
            if cg_path.suffix:
                continue
            group_id = int(cg_path.name.split("_")[1])
            data = cg_path.read_bytes()
            for start, end, place_id in _scene_object_spans(data, group_id, g):
                chunk = data[start:end]
                fl = 0
                if b"CustomStateType" in chunk:
                    fl |= flag_custom_state
                if b"GenerateMode" in chunk:
                    fl |= flag_road_dynamic_appear
                if airwall_re.search(chunk):
                    fl |= flag_air_wall
                if b"EffectWordID" in chunk:
                    fl |= flag_level_effect_words
                if (sector, group_id, place_id) in condition_action_keys:
                    fl |= flag_condition_action
                if b"\x81\xa9TriggerId" in chunk:
                    fl |= flag_combat_zone
                if b"\xb0LoadPlatformFlag" in chunk and b"\xa8InitHide" in chunk:
                    fl |= flag_base_info
                if traj_re.search(chunk):
                    fl |= flag_trajectory
                if fl:
                    flags_map[(sector, group_id, place_id)] = fl

    so_tsv = TARGET / "share/statussyncfight/level/sceneconfig/LevelSceneObject.tsv"
    lines = so_tsv.read_text(encoding="utf-8").splitlines()
    header = lines[0].split("\t")
    if "ComponentFlags" not in header:
        header.append("ComponentFlags")
    fl_col = header.index("ComponentFlags")

    out = ["\t".join(header)]
    fl_count = 0
    for line in lines[1:]:
        if not line.strip():
            continue
        parts = line.split("\t")
        while len(parts) < len(header):
            parts.append("0")
        fl = flags_map.get((parts[0].lower(), int(parts[1]), int(parts[2])), 0)
        if fl:
            fl_count += 1
        parts[fl_col] = str(fl)
        out.append("\t".join(parts))
    so_tsv.write_text("\n".join(out) + "\n", encoding="utf-8")
    print(f"{so_tsv}: ComponentFlags populated ({fl_count} flagged)")


def import_level_logic_flows() -> None:
    """Extract server-side level logic rules from en-7.0 level_*_logic.lua scripts (e.g. level_70102_logic.lua)."""
    lua_dir = EN70_BYTES.parent / "lua/dlcfight/level"
    rows: list[list[object]] = []
    if lua_dir.exists():
        for lua_path in sorted(lua_dir.glob("level_*_logic.lua")):
            m_lid = re.match(r"level_(\d+)_logic\.lua$", lua_path.name)
            if not m_lid:
                continue
            level_id = int(m_lid.group(1))
            src = lua_path.read_text(encoding="utf-8", errors="replace")
            consts_int: dict[str, int] = {}
            consts_str: dict[str, str] = {}
            for m in re.finditer(r"local\s+([A-Z0-9_]+)\s*=\s*(\d+)\b", src):
                consts_int[m.group(1)] = int(m.group(2))
            for m in re.finditer(r'local\s+([A-Z0-9_]+)\s*=\s*"([^"]+)"', src):
                consts_str[m.group(1)] = m.group(2)
            if "QUEST_ID" in consts_int and "MOSASAURUS_NODE_ID" in consts_int:
                rows.append([
                    level_id,
                    consts_int["QUEST_ID"],
                    consts_int["MOSASAURUS_NODE_ID"],
                    consts_int.get("MOSASAURUS_PLACE_ID", 0),
                    consts_int.get("MOSASAURUS_FINISH_PERCENT", 0),
                    consts_str.get("MOSASAURUS_FINISH_VAR_KEY", ""),
                    consts_int.get("COMMANDER_RETURN_NODE_ID", 0),
                    consts_int.get("COMMANDER_RETURN_BB_KEY", 0),
                    consts_str.get("COMMANDER_RETURN_VAR_KEY", ""),
                ])
    out_path = TARGET / "share/statussyncfight/level/LevelLogicScriptFlow.tsv"
    write_tsv(out_path, [
        "LevelId", "QuestId", "BattleNodeId", "BossPlaceId", "FinishPercent", "FinishVarKey",
        "ReturnNodeId", "ReturnBbKey", "ReturnVarKey",
    ], rows)
    print(f"{out_path}: {len(rows)} logic-script server flows")


def main() -> None:
    action_types = import_bt_quests()
    action_types.update(import_level_plays())
    action_types.update(import_scene_object_triggers())
    ca_action_types, ca_keys = import_scene_object_condition_actions()
    action_types.update(ca_action_types)
    update_exec_modes(action_types)
    import_v70_sceneconfigs()
    update_npc_skill_ball_layers()
    import_equip_table()
    update_level_npc_decision_clusters()
    import_npc_script_init()
    import_mob_spawners()
    update_scene_object_custom_states()
    update_scene_object_v70_components(ca_keys)
    import_level_present_flows()
    import_level_logic_flows()
    import_reward_distributions()


if __name__ == "__main__":
    main()
