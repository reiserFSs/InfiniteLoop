#!/usr/bin/env python3
"""Build the Language mod's official text (Mods/language/XAscNet/Lang) from another region's client tables.

One run adds or refreshes one language; the mod offers every language built so far. The source is either decoded tables
in the PGR_Data layout, or a client install / the tables-only stub that fetch_region_tables.py downloads (needs UnityPy):

  build_region_language.py --language cn --tables ../PGR_Data/ZH/bytes
  fetch_region_tables.py --region jp --out /path/jp && build_region_language.py --language jp --install /path/jp
  build_region_language.py --remove cn

--mod FOLDER writes a separate data MOD instead, to copy beside the installed Language MOD (the Android app reads the
player's own MODs from Termux's Mods folder, so its bundled Language MOD needs no rebuild):

  build_region_language.py --language cn --tables ../PGR_Data/ZH/bytes --mod language-data

The output is extracted game text: it is ignored by git and must not be committed.
"""
from __future__ import annotations

import argparse
import ast
import fnmatch
import json
import re
import shutil
import struct
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
OUTPUT = ROOT / "Mods/language/XAscNet/Lang"
LANGUAGES = {"en": "English", "jp": "日本語", "kr": "한국어", "tw": "繁體中文", "cn": "简体中文"}
# group -> {table path (lower case, as the client requests it): (primary key, translated columns)}
GROUPS = {
    "ui": {
        "client/text/text.tab": ("Key", ("Text",)),
        "client/text/luatext.tab": ("Key", ("Text",)),
        "share/text/codetext.tab": ("Id", ("Text",)),
        "share/text/rpcexceptioncodetext.tab": ("Id", ("Text",)),
        "client/functional/functionalcontents.tab": ("Id", ("NpcName", "Contents")),
    },
    "items": {
        "share/item/item.tab": ("Id", ("Name", "Description", "WorldDesc")),
        "share/equip/equip.tab": ("Id", ("Name", "Description")),
        "share/equip/equipsuit.tab": ("Id", ("Name", "Description", "SkillDescription")),
        "share/partner/partner.tab": ("Id", ("Name", "Desc")),
    },
    "characters": {
        "share/character/character.tab": ("Id", ("Name", "TradeName", "LogName", "Intro", "MissionInfo")),
    },
    "stages": {"share/fuben/stage.tab": ("StageId", ("Name", "Description", "StarDesc"))},
    "tasks": {"share/task/task.tab": ("Id", ("Title", "Desc", "Suffix"))},
    "skills": {
        "client/character/skill/characterskillupgradedetail.tab":
            ("RefId", ("Desc", "TypeDes", "Title", "BriefDes", "SpecificDes", "WeaponSkillDes", "Tag")),
        "client/character/skill/characterskillupgradedes.tab": ("Id", ("Name",)),
    },
}
DEFAULT_GROUPS = ("ui", "items", "characters", "stages", "tasks")
MOVIES = "client/movie/movies"
# Movie action type -> positions of `Params` that hold shown text (the others are ids, positions and asset paths).
MOVIE_TEXT = {301: (2, 3), 302: (2, 4, 6, 8, 10), 304: (1,), 307: (1,), 309: (1, 2, 3), 310: (1,)}


class TableError(ValueError):
    pass


class _Reader:
    def __init__(self, data: bytes, at: int, end: int, table: "BinaryTable"):
        if not 0 <= at <= end <= len(data):
            raise TableError("block outside the table")
        self.data, self.at, self.end, self.table = data, at, end, table

    def byte(self) -> int:
        if self.at >= self.end:
            raise TableError("read past the end of a block")
        self.at += 1
        return self.data[self.at - 1]

    def uint(self) -> int:
        value = shift = 0
        while True:
            part = self.byte()
            value |= (part & 0x7F) << shift
            if part < 0x80:
                return value
            shift += 7
            if shift > 63:
                raise TableError("integer is too long")

    def signed(self) -> int:
        value = self.uint()
        return value - (1 << 32) if value & (1 << 31) else value

    def raw_text(self) -> str:
        end = self.data.find(b"\0", self.at, self.end)
        if end < 0:
            raise TableError("unterminated string")
        value = self.data[self.at:end].decode("utf-8")
        self.at = end + 1
        return value

    def text(self, column: int) -> str:
        return self.table.pooled(self.uint()) if column in self.table.pool_columns else self.raw_text()

    def fixed(self) -> None:
        if self.uint():
            self.byte()

    def value(self, kind: int, column: int):
        """The value of a text or integer column; None for the types that never hold text (they are only skipped)."""
        if kind == 2:
            return self.text(column)
        if kind == 4:
            return [self.text(column) for _ in range(self.uint())]
        if kind == 11:
            return {self.signed(): self.text(column) for _ in range(self.uint())}
        if kind == 14:
            return self.signed()
        single = {1: self.byte, 3: self.fixed, 15: self.uint, 23: self.byte}
        repeated = {5: self.byte, 6: self.uint, 7: self.uint, 8: self.fixed, 24: self.byte}
        pairs = {10: (self.uint, self.uint), 13: (self.uint, self.uint),
                 9: (lambda: self.text(column), lambda: self.text(column)), 12: (lambda: self.text(column), self.uint)}
        if kind in single:
            single[kind]()
        elif kind in repeated:
            for _ in range(self.uint()):
                repeated[kind]()
        elif kind in pairs:
            for _ in range(self.uint()):
                pairs[kind][0]()
                pairs[kind][1]()
        elif kind == 17:
            for _ in range(3):
                self.fixed()
        elif kind == 20:
            for _ in range(self.uint() * 3):
                self.fixed()
        else:
            raise TableError(f"unknown column type {kind}")
        return None


class BinaryTable:
    """The client's .tab.bytes format, as Lua Binary/BinaryTable reads it."""

    def __init__(self, data: bytes):
        self.data, self.pool_columns, self.pool_ends = data, set(), ()
        if len(data) < 4:
            raise TableError("the table is empty")
        head = 4 + self._int32(0)
        reader = _Reader(data, 4, head, self)
        self.columns = [(reader.uint(), reader.raw_text()) for _ in range(reader.uint())]
        key_length = 0
        if reader.byte():
            reader.uint()
            key_length = reader.uint()
        row_length, self.count, content_length = reader.uint(), reader.uint(), reader.uint()
        self.content = head + key_length + row_length
        self.content_end = self.content + content_length
        if self.content_end < len(data):
            self._read_pool(self.content_end)

    def _int32(self, at: int) -> int:
        if at < 0 or at + 4 > len(self.data):
            raise TableError("offset outside the table")
        return struct.unpack_from("<i", self.data, at)[0]

    def _read_pool(self, at: int) -> None:
        length = self._int32(at)
        if length <= 0:
            return
        head = _Reader(self.data, at + 4, at + 4 + length, self)
        columns = head.uint()
        if not columns:
            return
        head.uint()
        column_length, offsets_length = head.uint(), head.uint()
        start = at + 4 + length
        reader = _Reader(self.data, start, start + column_length, self)
        self.pool_columns = {reader.uint() for _ in range(columns)}
        start += column_length
        if start + offsets_length > len(self.data):
            raise TableError("string pool outside the table")
        self.pool_ends = struct.unpack_from(f"<{offsets_length // 4}i", self.data, start)
        self.pool_start = start + offsets_length

    def pooled(self, index: int) -> str:
        if index >= len(self.pool_ends):
            raise TableError("string pool index out of range")
        begin = self.pool_ends[index - 1] if index else 0
        return _Reader(self.data, self.pool_start + begin, self.pool_start + self.pool_ends[index], self).raw_text()

    def rows(self) -> list[dict]:
        reader = _Reader(self.data, self.content, self.content_end, self)
        rows = [{name: reader.value(kind, i) for i, (kind, name) in enumerate(self.columns)} for _ in range(self.count)]
        if reader.at != reader.end:
            raise TableError("unread bytes after the last row")
        return rows


class JsonSource:
    """Decoded tables: <dir>/client/text/Text.json, matched without regard to case."""

    def __init__(self, root: Path):
        self.files = {p.relative_to(root).with_suffix(".tab").as_posix().lower(): p for p in root.rglob("*.json")}
        if not self.files:
            raise SystemExit(f"no JSON tables in {root}")

    def paths(self):
        return self.files

    def rows(self, path: str):
        source = self.files.get(path)
        return None if source is None else json.loads(source.read_text(encoding="utf-8-sig"))


class InstallSource:
    """A client install (or fetch_region_tables.py stub), read through its bundles."""
    PREFIX = "assets/temp/bytes/"

    def __init__(self, install: Path, cache: Path):
        sys.path.insert(0, str(Path(__file__).resolve().parent))
        import pgr_bundles
        try:
            import UnityPy
        except ModuleNotFoundError:
            raise SystemExit("--install needs UnityPy: pip install UnityPy") from None
        self.bundles, self.unity = pgr_bundles, UnityPy
        self.resolver = pgr_bundles.Resolver(install, cache_path=cache)

    def paths(self):
        for record in self.resolver.files.values():
            for asset in record.get("assets") or ():
                if asset.startswith(self.PREFIX) and asset.endswith(".tab.bytes"):
                    yield asset[len(self.PREFIX):-len(".bytes")]

    def rows(self, path: str):
        found = self.resolver.find_asset(self.PREFIX + path + ".bytes")
        if found is None:
            return None
        wanted = path.rsplit("/", 1)[-1]
        for item in self.unity.load(self.bundles.payload(found[0])).objects:
            if item.type.name == "TextAsset":
                asset = item.parse_as_object()
                if asset.m_Name.lower().removesuffix(".bytes") == wanted:
                    script = asset.m_Script
                    return BinaryTable(script if isinstance(script, bytes)
                                       else script.encode("utf-8", "surrogateescape")).rows()
        raise TableError(f"no text asset named {wanted} in {found[0].name}")


def _container(value):
    """PGR_Data writes list and dictionary cells as Python literals inside a string."""
    if isinstance(value, str) and value[:1] in ("[", "{"):
        try:
            parsed = ast.literal_eval(value)
        except (ValueError, SyntaxError):
            return value
        if isinstance(parsed, (list, dict)):
            return parsed
    return value


def _shown(value) -> bool:
    return isinstance(value, str) and value.strip() != "" and not value.startswith("Assets/")


def _cell(value):
    """What the mod stores for one cell: a text, {position: text, "n": list length}, or None when nothing is shown."""
    value = _container(value)
    if isinstance(value, list):
        # The client's list reader drops empty entries, so positions count the filled ones only.
        filled = [part for part in value if part not in (None, "")]
        texts = {i: part for i, part in enumerate(filled, 1) if _shown(part)}
        return {**texts, "n": len(filled)} if texts else None
    if isinstance(value, dict):
        return {int(i): part for i, part in value.items() if _shown(part)} or None
    return value if _shown(value) else None


def _id(value):
    if isinstance(value, float) and value.is_integer():
        return int(value)
    return 0 if value is None else value


def extract(rows, key: str, columns) -> dict:
    result = {}
    for row in rows:
        for column in columns:
            cell = _cell(row.get(column))
            if cell is not None:
                result.setdefault(column, {})[_id(row.get(key))] = cell
    return result


def extract_movie(rows) -> dict:
    texts = {}
    for row in rows:
        params = _container(row.get("Params"))
        if isinstance(params, list):
            params = dict(enumerate(params, 1))
        if isinstance(params, dict):
            wanted = MOVIE_TEXT.get(_id(row.get("Type")), ())
            cell = _cell({i: v for i, v in params.items() if int(i) in wanted})
            if cell:
                texts[_id(row.get("Id"))] = cell
    return {"Params": texts} if texts else {}


_ESCAPES = {"\\": "\\\\", '"': '\\"', "\n": "\\n", "\r": "\\r", "\0": "\\0"}


def lua(value) -> str:
    if isinstance(value, str):
        return '"' + re.sub(r'[\\"\n\r\0]', lambda m: _ESCAPES[m.group()], value) + '"'
    if isinstance(value, bool) or not isinstance(value, (int, dict)):
        raise TypeError(f"no Lua form for {value!r}")
    if isinstance(value, int):
        return str(value)
    return "{" + ",".join(f"[{lua(k)}]={lua(v)}" for k, v in value.items()) + "}"


def render(key: str, columns: dict) -> str:
    lines = ["-- Generated by Scripts/build_region_language.py; do not edit or commit.", f"return {{key={lua(key)},columns={{"]
    for column, cells in columns.items():
        lines.append(f"[{lua(column)}]={{")
        lines.extend(f"[{lua(k)}]={lua(v)}," for k, v in cells.items())
        lines.append("},")
    lines.append("}}")
    return "\n".join(lines) + "\n"


def write(path: Path, text: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(text, encoding="utf-8", newline="\n")


def write_index(output: Path) -> list[str]:
    built = [name for name in LANGUAGES if (output / name / "tables.json").is_file()]
    lines = ["-- Generated by Scripts/build_region_language.py; do not edit or commit.", "return {languages={"]
    for name in built:
        tables = json.loads((output / name / "tables.json").read_text(encoding="utf-8"))
        lines.append(f"{{id={lua(name)},name={lua(LANGUAGES[name])},tables={lua(tables)}}},")
    lines.append("}}")
    write(output / "Index.lua", "\n".join(lines) + "\n")
    return built


def build(source, language: str, output: Path, groups, story=()) -> dict[str, int]:
    """Writes one language's modules, replacing its old ones only when everything was read. Returns {table: texts}."""
    counts, modules, tables = {}, {}, {}

    def add(path, key, columns):
        total = sum(len(cells) for cells in columns.values())
        if total:
            module = re.sub(r"[^a-z0-9]+", "_", path.removesuffix(".tab"))
            if module in modules:
                raise ValueError(f"two tables share the module name {module}")
            modules[module] = render(key, columns)
            tables[path] = f"XAscNet/Lang/{language}/{module}"
            counts[path] = total

    for group in groups:
        for path, (key, columns) in GROUPS[group].items():
            rows = source.rows(path)
            if rows is None:
                print(f"  not in this source: {path}", file=sys.stderr)
            else:
                add(path, key, extract(rows, key, columns))
    if story:
        for path in sorted(set(source.paths())):
            folder, _, name = path.rpartition("/")
            if folder == MOVIES and any(fnmatch.fnmatchcase(name.removesuffix(".tab"), p.lower()) for p in story):
                add(path, "Id", extract_movie(source.rows(path)))
    if not modules:
        raise SystemExit("no text found: is this the right source folder?")
    output.mkdir(parents=True, exist_ok=True)
    stage = Path(tempfile.mkdtemp(prefix="_stage-", dir=output))
    try:
        for module, text in modules.items():
            write(stage / f"{module}.lua", text)
        write(stage / "tables.json", json.dumps(tables, indent=1) + "\n")
        shutil.rmtree(output / language, ignore_errors=True)
        stage.replace(output / language)
        (output / language).chmod(0o755)
    finally:
        shutil.rmtree(stage, ignore_errors=True)
    return counts


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--language", choices=LANGUAGES)
    source = parser.add_mutually_exclusive_group()
    source.add_argument("--tables", type=Path, help="decoded JSON tables (a PGR_Data <region>/bytes folder)")
    source.add_argument("--install", type=Path, help="client install or fetch_region_tables.py output")
    parser.add_argument("--groups", default=",".join(DEFAULT_GROUPS), help=f"comma-separated, of: {', '.join(GROUPS)}")
    parser.add_argument("--story", action="append", default=[], metavar="PATTERN",
                        help="also story scenes whose table name matches, e.g. 'movie001*' (large; repeatable)")
    parser.add_argument("--remove", choices=LANGUAGES)
    where = parser.add_mutually_exclusive_group()
    where.add_argument("--output", type=Path, default=OUTPUT)
    where.add_argument("--mod", type=Path, help="write the data as a MOD of its own in this folder")
    parser.add_argument("--cache", type=Path, help="bundle scan cache of --install (default: next to the install's data)")
    args = parser.parse_args()
    if args.mod:
        args.output = args.mod / "XAscNet/Lang"
    groups = [g for g in args.groups.split(",") if g]
    if unknown := [g for g in groups if g not in GROUPS]:
        parser.error(f"unknown group: {', '.join(unknown)}")
    if bool(args.language) != bool(args.tables or args.install):
        parser.error("--language goes with --tables or --install")
    if not (args.language or args.remove):
        parser.error("nothing to do: give --language or --remove")
    if args.remove:
        shutil.rmtree(args.output / args.remove, ignore_errors=True)
    if args.language:
        origin = args.tables or args.install
        if not origin.is_dir():
            parser.error(f"no such folder: {origin}")
        reader = JsonSource(origin) if args.tables else InstallSource(
            origin, args.cache or origin / "region-language-bundles.json")
        counts = build(reader, args.language, args.output, groups, args.story)
        for path, count in counts.items():
            print(f"  {count:6} {path}")
        print(f"{LANGUAGES[args.language]}: {sum(counts.values())} texts in {len(counts)} tables")
    print(f"installed: {', '.join(write_index(args.output)) or 'none'}")
    if args.mod:
        write(args.mod / "mod.json", json.dumps({
            "name": "Language data",
            "description": "Official text for the Language mod, built on this computer. Turn it on together with Language.",
        }, indent=1) + "\n")
    return 0


if __name__ == "__main__":
    sys.exit(main())
