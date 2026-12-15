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
import re
import struct
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
from decode_pgr_pcap import MessagePackReader  # noqa: E402

EN70_BYTES = Path("../PGR_DATA/en-7.0/bytes")
GAME_DLL = Path("/Volumes/Lucia/Steam Games/SteamLibrary/steamapps/common/Punishing Gray Raven/GameAssembly.dll")
TARGET = Path("Resources/table")


class Quest7Reader(MessagePackReader):
    UNION_KEYS = {"Params", "Condition", "TargetArgs", "RewardDistributionSourceParams"}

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
        if quest.get("BigWorldUniverseType") != 2:
            continue
        bt = quest.get("BtConfig")
        if not bt:
            continue
        walk(bt)
        bt_json = json.dumps(bt, separators=(",", ":"), ensure_ascii=False, default=bytes.hex)
        rows.append([quest["Id"], quest["BigWorldUniverseType"], quest.get("LevelId", 0), bt_json])

    rows.sort(key=lambda r: int(r[0]))
    out_path = TARGET / "share/statussyncfight/quest/DlcQuestBt.tsv"
    write_tsv(out_path, ["Id", "UniverseType", "LevelId", "BtConfig"], rows)
    print(f"{out_path}: {len(rows)} UniverseType=2 BtConfig quests")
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


def import_newscene0700() -> None:
    so_script = Path("Scripts/import_bigworld_scene_objects_4_7.py")
    g = {"__name__": "import_bigworld_scene_objects_4_7", "__file__": str(so_script)}
    exec(compile(so_script.read_text(encoding="utf-8").split("\ndef main")[0], str(so_script), "exec"), g)
    # Use Quest7Reader inside interact_options so 7.0 union keys decode cleanly.
    g["_g"]["QuestReader"] = Quest7Reader

    scene_objects = g["scene_objects"]
    collectable = g["collectable"]
    teleporter = g["teleporter"]
    layout = g["layout"]
    npc_layout = g["npc_layout"]
    spots = g["spots"]
    map_pins = g["map_pins"]
    scene_object_options = g["scene_object_options"]
    npc_options = g["npc_options"]
    npc_base_ids = g["NPC_BASE_IDS"]
    scene_obj_type = g["SCENE_OBJECT"]
    npc_type = g["NPC"]

    sdir = EN70_BYTES / "share/statussyncfight/level/sceneconfig/newscene0700"
    sector = "newscene0700"
    so_rows: list[list[object]] = []
    npc_rows: list[list[object]] = []
    spot_rows: list[list[object]] = []
    pin_rows: list[list[object]] = []
    opt_rows: list[list[object]] = []

    for p in sorted(sdir.glob("ConfigGroup_*")):
        if p.suffix == ".json":
            continue
        group_id = int(p.name.split("_")[1])
        data = p.read_bytes()

        objects = scene_objects(data, group_id)
        ends = [o for o, _, _ in objects[1:]] + [len(data)]
        for (o, place_id, base), end in zip(objects, ends):
            so_rows.append([sector, group_id, place_id, base, *collectable(data[o:end]), *teleporter(data[o:end]), *layout(data, o, end, group_id)])
            try:
                for opt in scene_object_options(data[o:end]):
                    opt_rows.append([sector, scene_obj_type, group_id, place_id, *opt[:7], json.dumps(opt[7], separators=(",", ":"), ensure_ascii=False) if opt[7] else ""])
            except Exception:
                pass

        for spot in spots(data, group_id):
            spot_rows.append([sector, group_id, *spot])

        for pin in map_pins(data, group_id):
            pin_rows.append([sector, group_id, *pin])

        npcs = scene_objects(data, group_id, npc_base_ids)
        npc_ends = [o for o, _, _ in npcs[1:]] + [len(data)]
        for (o, place_id, base), end in zip(npcs, npc_ends):
            npc_rows.append([sector, group_id, place_id, base, *npc_layout(data, o, end, group_id)])
            try:
                for opt in npc_options(data, o):
                    opt_rows.append([sector, npc_type, group_id, place_id, *opt[:7], json.dumps(opt[7], separators=(",", ":"), ensure_ascii=False) if opt[7] else ""])
            except Exception:
                pass

    _merge_sector_tsv(TARGET / "share/statussyncfight/level/sceneconfig/LevelNpc.tsv", sector, npc_rows)
    _merge_sector_tsv(TARGET / "share/statussyncfight/level/sceneconfig/LevelSceneObject.tsv", sector, so_rows)
    _merge_sector_tsv(TARGET / "share/statussyncfight/level/sceneconfig/LevelSpot.tsv", sector, spot_rows)
    _merge_sector_tsv(TARGET / "share/statussyncfight/level/sceneconfig/LevelMapPin.tsv", sector, pin_rows)
    _merge_sector_tsv(TARGET / "share/statussyncfight/level/sceneconfig/LevelInteractOption.tsv", sector, opt_rows)


def main() -> None:
    action_types = import_bt_quests()
    update_exec_modes(action_types)
    import_newscene0700()


if __name__ == "__main__":
    main()
