"""Language mod, official text: table decoding, data generation, and the mod's Lua hooks run against stand-ins for the client.

The Lua part needs Lua 5.3 ($LUA, lua5.3 or texlua) and is skipped without it. With PGR_LUA=<PGR_Data>/EN/lua/matrix the
client's own table readers are used too."""
import json
import os
import shutil
import struct
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import build_region_language as brl  # noqa: E402

LUA = os.environ.get("LUA") or shutil.which("lua5.3") or shutil.which("texlua")
MOD = brl.ROOT / "Mods/language"
HARNESS = Path(__file__).resolve().parent / "region_language_test/harness.lua"


def uint(value):
    value &= 0xFFFFFFFF
    out = bytearray()
    while True:
        part, value = value & 0x7F, value >> 7
        out.append(part | (0x80 if value else 0))
        if not value:
            return bytes(out)


def text(value):
    return value.encode() + b"\0"


def encode(columns, rows, key, pooled=()):
    """A .tab.bytes table. columns: [(name, type)], types 2 text, 4 text list, 11 {int: text}, 14 int."""
    pool, offsets = bytearray(), []

    def string(value, column):
        if column not in pooled:
            return text(value)
        pool.extend(text(value))
        offsets.append(len(pool))
        return uint(len(offsets) - 1)

    def cell(value, kind, column):
        if kind == 14:
            return uint(value)
        if kind == 2:
            return string(value, column)
        if kind == 4:
            return uint(len(value)) + b"".join(string(v, column) for v in value)
        return uint(len(value)) + b"".join(uint(k) + string(v, column) for k, v in value.items())

    names = [name for name, _ in columns]
    content, ends, keys = b"", b"", b""
    for row in rows:
        content += b"".join(cell(row[name], kind, i) for i, (name, kind) in enumerate(columns))
        ends += uint(len(content))
        at = names.index(key)
        keys += cell(row[key], columns[at][1], -1)
    info = uint(len(columns)) + b"".join(uint(kind) + text(name) for name, kind in columns)
    info += b"\1" + uint(names.index(key)) + uint(len(keys)) + uint(len(ends)) + uint(len(rows)) + uint(len(content))
    data = struct.pack("<i", len(info)) + info + keys + ends + content
    if pooled:
        listed = b"".join(uint(i) for i in pooled)
        table = b"".join(struct.pack("<i", o) for o in offsets)
        head = uint(len(pooled)) + uint(len(offsets)) + uint(len(listed)) + uint(len(table))
        data += struct.pack("<i", len(head)) + head + listed + table + bytes(pool)
    else:
        data += struct.pack("<i", 0)
    return data


COLUMNS = [("Id", 14), ("Name", 2), ("Icon", 2), ("StarDesc", 4), ("Params", 11)]
ROWS = [
    {"Id": 1, "Name": "Sword", "Icon": "Assets/a.png", "StarDesc": ["Win", "Fast"], "Params": {1: "7", 3: "Hello"}},
    {"Id": 200, "Name": "Shield", "Icon": "Assets/b.png", "StarDesc": ["Win"], "Params": {2: "Lee", 3: "Bye"}},
    {"Id": 3, "Name": "Only here", "Icon": "Assets/c.png", "StarDesc": [], "Params": {}},
]


class DecodeTests(unittest.TestCase):
    def test_reads_plain_and_pooled_tables(self):
        for pooled in ((), (1, 3), (1, 2, 3, 4)):
            self.assertEqual(ROWS, brl.BinaryTable(encode(COLUMNS, ROWS, "Id", pooled)).rows(), pooled)

    def test_a_damaged_table_is_refused(self):
        data = encode(COLUMNS, ROWS, "Id")
        for damaged in (b"", data[:3], data[:40], data[:-20]):
            with self.assertRaises((brl.TableError, struct.error)):
                brl.BinaryTable(damaged).rows()

    def test_cells(self):
        self.assertIsNone(brl._cell("Assets/x.png"))
        self.assertIsNone(brl._cell(""))
        self.assertEqual({1: "a", 2: "b", "n": 2}, brl._cell("['a', '', 'b']"))
        self.assertEqual({3: "it's"}, brl._cell('{1: \'Assets/x\', 3: "it\'s"}'))
        self.assertEqual("[not a list", brl._cell("[not a list"))

    def test_story_keeps_only_shown_text(self):
        rows = [{"Id": 1.0, "Type": 301.0, "Params": "{1: '1', 2: 'Lee', 3: 'Hi', 18: '99'}"},
                {"Id": 2, "Type": 201, "Params": "{1: '1', 2: '500336'}"},
                {"Id": 3, "Type": 302, "Params": "{2: 'A', 4: 'B', 6: 'C', 8: '1', 10: '2', 15: 'D', 17: '3'}"},
                {"Id": 4, "Type": 309, "Params": "{1: 'Lucia', 2: 'Ready', 3: '9001'}"}]
        self.assertEqual(
            {"Params": {1: {2: "Lee", 3: "Hi"}, 3: {2: "A", 4: "B", 6: "C", 15: "D"}, 4: {1: "Lucia", 2: "Ready"}}},
            brl.extract_movie(rows),
        )


class BuildTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)

    def source(self, name, tables):
        for path, rows in tables.items():
            target = self.root / name / path
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_text(json.dumps(rows, ensure_ascii=False), encoding="utf-8")
        return brl.JsonSource(self.root / name)

    def test_languages_accumulate_and_can_be_removed(self):
        out = self.root / "Lang"
        source = self.source("cn", {"client/text/Text.json": [{"Key": "A", "Text": "甲"}]})
        for name in ("cn", "jp"):
            brl.build(source, name, out, ["ui"])
        self.assertEqual(["jp", "cn"], brl.write_index(out))
        shutil.rmtree(out / "cn")
        self.assertEqual(["jp"], brl.write_index(out))
        self.assertEqual([], list(out.glob("_stage-*")))

    def test_a_failed_build_keeps_the_previous_data(self):
        out = self.root / "Lang"
        source = self.source("cn", {"client/text/Text.json": [{"Key": "A", "Text": "甲"}]})
        brl.build(source, "cn", out, ["ui"])
        before = (out / "cn/client_text_text.lua").read_bytes()
        with self.assertRaises(SystemExit):
            brl.build(source, "cn", out, ["items"])
        self.assertEqual(before, (out / "cn/client_text_text.lua").read_bytes())

    @unittest.skipUnless(LUA, "no Lua 5.3")
    def test_the_mod_replaces_text_in_the_running_client(self):
        out = self.root / "XAscNet/Lang"
        source = self.source("jp", {
            "client/text/Text.json": [
                {"Key": "Plain", "Text": "決定"}, {"Key": "Args", "Text": "{1}の{0}"}, {"Key": "BadArgs", "Text": "{0}{5}"},
                {"Key": "Lines", "Text": "一\\n二"}, {"Key": "Quote", "Text": 'a"b\\c'}],
            "share/text/CodeText.json": [{"Id": 7.0, "Key": "X", "Text": "エラー"}],
            "share/item/Item.json": [{"Id": 1, "Name": "剣"}, {"Id": 200, "Name": "盾"}, {"Id": 999, "Name": "無い"}],
            "share/fuben/Stage.json": [
                {"StageId": 1, "Name": "剣", "StarDesc": "['勝つ', '速い']"},
                {"StageId": 200, "Name": "盾", "StarDesc": "['数が', '違う']"}],
            "client/movie/movies/MovieX.json": [
                {"Id": 1, "Type": 301, "Params": "{1: '7', 3: 'こんにちは'}"},
                {"Id": 200, "Type": 301, "Params": "{2: 'リー', 3: 'さらば'}"}],
        })
        brl.build(source, "jp", out, ["ui", "items", "stages"], ["moviex"])
        brl.write_index(out)
        stage = [("StageId", 14)] + COLUMNS[1:]
        stage_rows = [{"StageId": r["Id"], **{k: v for k, v in r.items() if k != "Id"}} for r in ROWS]
        for name, data in (("item", encode(COLUMNS, ROWS, "Id")), ("item_pool", encode(COLUMNS, ROWS, "Id", (1, 3, 4))),
                           ("stage", encode(stage, stage_rows, "StageId", (1, 3)))):
            (self.root / f"{name}.bytes").write_bytes(data)
        lua_root = os.environ.get("PGR_LUA", "")
        for mode in ("run", "off", "nodata"):
            done = subprocess.run([LUA, str(HARNESS), mode, str(MOD), str(self.root), lua_root], capture_output=True, text=True)
            self.assertEqual((0, f"ok {mode}"), (done.returncode, done.stdout.strip()), done.stdout + done.stderr)


if __name__ == "__main__":
    unittest.main()
