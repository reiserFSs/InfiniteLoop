#!/usr/bin/env python3
from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import struct
import tempfile
from pathlib import Path


def _transform_lz4(data: bytes, context: list[int], initial: int) -> bytes:
    try:
        from Scripts.pgr_bundles import _transform_tables
    except ModuleNotFoundError:
        from pgr_bundles import _transform_tables

    inverse = []
    for table in _transform_tables(context):
        values = [0] * 256
        for encoded, plain in enumerate(table):
            values[plain] = encoded
        inverse.append(values)
    output = bytearray(data)
    size = len(output)
    offset = 0
    sequence = initial
    while offset < size:
        token = output[offset]
        output[offset] = inverse[sequence & 255][token]
        offset += 1
        sequence += 1
        control = sequence
        literals = token >> 4
        if literals == 15:
            while True:
                if offset >= size:
                    raise ValueError("truncated LZ4 literal length")
                value = output[offset]
                output[offset] = inverse[control & 255][value]
                offset += 1
                control += 1
                literals += value
                if value != 255:
                    break
        offset += literals
        if offset > size:
            raise ValueError("LZ4 literal overruns block")
        if offset == size:
            break
        if offset + 2 > size:
            raise ValueError("truncated LZ4 match offset")
        for _ in range(2):
            output[offset] = inverse[control & 255][output[offset]]
            offset += 1
            control += 1
        if token & 15 == 15:
            while True:
                if offset >= size:
                    raise ValueError("truncated LZ4 match length")
                value = output[offset]
                output[offset] = inverse[control & 255][value]
                offset += 1
                control += 1
                if value != 255:
                    break
    return bytes(output)


def _protected_bundle(original: bytes, serialized: bytes) -> bytes:
    import lz4.block

    try:
        from Scripts.pgr_bundles import Bundle, payload
    except ModuleNotFoundError:
        from pgr_bundles import Bundle, payload

    parsed = Bundle(original)
    try:
        if parsed.context is None:
            raise ValueError("only PGR-protected bundles can be rebuilt")
        if len(parsed.nodes) != 1 or not parsed.blocks:
            raise ValueError("expected one serialized file in the Lua bundle")
        base = parsed.base
        fields = parsed.header_fields
        flags = parsed.flags
        info_offset = parsed.info_offset
        context = parsed.context
        block_flags = parsed.blocks[0][2]
        _, _, node_flags, node_name = parsed.nodes[0]
    finally:
        parsed.close()

    packed = lz4.block.compress(serialized, mode="high_compression", compression=9, store_size=False)
    protected = _transform_lz4(packed, context, 0)
    directory = bytearray(16)
    directory.extend(struct.pack(">I", 1))
    directory.extend(struct.pack(">IIH", len(serialized), len(protected), block_flags))
    directory.extend(struct.pack(">I", 1))
    directory.extend(struct.pack(">QQI", 0, len(serialized), node_flags))
    directory.extend(node_name.encode("utf-8") + b"\0")
    info = lz4.block.compress(bytes(directory), mode="high_compression", compression=9, store_size=False)

    unity = bytearray(original[base:base + info_offset])
    unity.extend(info)
    unity.extend(b"\0" * ((-len(unity)) & 15))
    unity.extend(protected)
    unity[fields:fields + 8] = len(unity).to_bytes(8, "big")
    unity[fields + 8:fields + 12] = len(info).to_bytes(4, "big")
    unity[fields + 12:fields + 16] = len(directory).to_bytes(4, "big")
    unity[fields + 16:fields + 20] = flags.to_bytes(4, "big")
    result = original[:base] + bytes(unity)
    if payload(result) != serialized:
        raise ValueError("generated protected bundle failed verification")
    return result


def apply_diff(original: str, patch: str) -> str:
    source = original.splitlines(keepends=True)
    lines = patch.splitlines(keepends=True)
    index = 0
    while index < len(lines):
        if lines[index].startswith("\\ No newline at end of file"):
            if index == 0 or not lines[index - 1].startswith((" ", "+", "-")):
                raise ValueError("misplaced newline marker")
            lines[index - 1] = lines[index - 1].removesuffix("\n")
            lines.pop(index)
        else:
            index += 1
    if len(lines) < 3 or not lines[0].startswith("--- ") or not lines[1].startswith("+++ "):
        raise ValueError("expected unified diff headers")

    output: list[str] = []
    cursor = 0
    position = 2
    hunks = 0
    while position < len(lines):
        match = re.match(r"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@", lines[position])
        if not match:
            raise ValueError("invalid hunk header")
        old_line, old_count, new_line, new_count = (
            int(match.group(1)),
            int(match.group(2) or 1),
            int(match.group(3)),
            int(match.group(4) or 1),
        )
        source_at = old_line if old_count == 0 else old_line - 1
        output_at = new_line if new_count == 0 else new_line - 1
        if source_at < cursor or source_at > len(source):
            raise ValueError("overlapping or out-of-range hunk")
        output.extend(source[cursor:source_at])
        cursor = source_at
        if output_at != len(output):
            raise ValueError("new hunk position mismatch")

        position += 1
        removed = 0
        added = 0
        while position < len(lines) and not lines[position].startswith("@@"):
            line = lines[position]
            if not line or line[0] not in " +-":
                raise ValueError("invalid patch line or multiple-file diff")
            kind, body = line[0], line[1:]
            if kind != "+":
                if cursor >= len(source) or source[cursor] != body:
                    raise ValueError(f"diff does not match shipped module at line {cursor + 1}")
                cursor += 1
                removed += 1
            if kind != "-":
                output.append(body)
                added += 1
            position += 1
        if removed != old_count or added != new_count:
            raise ValueError("hunk line counts differ")
        hunks += 1
    if not hunks:
        raise ValueError("diff has no hunks")
    output.extend(source[cursor:])
    return "".join(output)


def selected_mod_ids(mods: Path, gm: bool, lua: bool) -> list[str]:
    if not (gm or lua):
        return []
    selected = {"core"}
    if gm:
        selected.add("gm-menu")
    if lua:
        selected.update(
            path.name
            for path in mods.iterdir()
            if path.is_dir() and (path / "mod.json").is_file() and path.name not in {"core", "gm-menu"}
        )
    return sorted(selected)


def _lua_string(value: str) -> str:
    return json.dumps(value, ensure_ascii=False)


def _catalog(mods: Path, selected: list[str], modules: dict[str, str]) -> str:
    lines = ["-- Generated by the AscNet Android bundle builder; do not edit.", "return {"]
    for mod_id in selected:
        metadata = json.loads((mods / mod_id / "mod.json").read_text(encoding="utf-8"))
        prefix = mod_id + "/"
        mod_modules = sorted(name for key, name in modules.items() if key.startswith(prefix))
        rendered = ", ".join(_lua_string(name) for name in mod_modules)
        lines.append(
            "  { id = %s, name = %s, description = %s, core = %s, modules = {%s}, tables = {} },"
            % (
                _lua_string(mod_id),
                _lua_string(metadata.get("name", mod_id)),
                _lua_string(metadata.get("description", "")),
                "true" if metadata.get("core", False) else "false",
                rendered,
            )
        )
    lines.extend(("}", ""))
    return "\n".join(lines)


def build_preload_runtime(mods: Path, gm: bool, lua: bool) -> str:
    selected = selected_mod_ids(mods, gm=gm, lua=lua)
    if not selected:
        return ""
    sources: dict[str, str] = {}
    module_names: dict[str, str] = {}
    for mod_id in selected:
        root = mods / mod_id
        for path in sorted(root.rglob("*.lua")):
            module = path.relative_to(root).with_suffix("").as_posix()
            source = path.read_text(encoding="utf-8")
            if module in sources and sources[module] != source:
                raise ValueError(f"conflicting Lua module: {module}")
            sources[module] = source
            module_names[f"{mod_id}/{module}"] = module
    sources["XAscNet/XAscNetModCatalog"] = _catalog(mods, selected, module_names)

    lines = ["-- AscNet embedded modules", "local __ascnetPreload = package.preload"]
    for module, source in sorted(sources.items()):
        lines.append(f"__ascnetPreload[{_lua_string(module)}] = function(...)\n{source}\nend")
    if lua:
        lines.extend(
            (
                'local __ascnetOk, __ascnetError = pcall(require, "XAscNet/XAscNetModList")',
                'if not __ascnetOk then XLog.Error("AscNet MOD bootstrap failed: " .. tostring(__ascnetError)) end',
                'if __ascnetOk then XLog.Debug("AscNet Lua MODs loaded") end',
                "",
            )
        )
    return "\n".join(lines)


def _write_verified(output: Path, data: bytes, verify) -> None:
    output.parent.mkdir(parents=True, exist_ok=True)
    name = None
    try:
        with tempfile.NamedTemporaryFile(dir=output.parent, prefix=f".{output.name}.", suffix=".tmp", delete=False) as stream:
            name = Path(stream.name)
            stream.write(data)
            stream.flush()
            os.fsync(stream.fileno())
        reread = name.read_bytes()
        if len(reread) != len(data) or hashlib.sha256(reread).digest() != hashlib.sha256(data).digest():
            raise ValueError("rebuilt bundle size or hash mismatch")
        verify(name)
        os.replace(name, output)
    finally:
        if name is not None:
            name.unlink(missing_ok=True)


def build(source: Path, output: Path, mods: Path, gm: bool = True, lua: bool = False) -> None:
    import UnityPy

    try:
        from Scripts.pgr_bundles import payload
    except ModuleNotFoundError:
        from pgr_bundles import payload

    original = source.read_bytes()
    env = UnityPy.load(payload(source))
    assets = {}
    for reader in env.file.objects.values():
        if reader.type.name != "TextAsset":
            continue
        asset = reader.parse_as_object()
        if asset.m_Name in {"XLoginManager.lua", "XGmTestManager.lua"}:
            assets[asset.m_Name] = asset
    if assets.keys() != {"XLoginManager.lua", "XGmTestManager.lua"}:
        raise ValueError("Lua bundle is missing XLoginManager.lua or XGmTestManager.lua")

    login = assets["XLoginManager.lua"].m_Script
    runtime = build_preload_runtime(mods, gm=gm, lua=lua)
    gm_manager = ""
    if gm:
        gm_manager = apply_diff(
            assets["XGmTestManager.lua"].m_Script,
            (mods / "gm-menu/XManager/XGmTestManager.diff").read_text(encoding="utf-8"),
        )
    assets["XLoginManager.lua"].m_Script = login + ("\n" + runtime if runtime else "") + ("\n" + gm_manager if gm_manager else "")
    assets["XLoginManager.lua"].save()
    if gm:
        assets["XGmTestManager.lua"].m_Script = "return XGmTestManager\n"
        assets["XGmTestManager.lua"].save()

    serialized = env.file.save()
    rebuilt = _protected_bundle(original, serialized)
    expected = {name: asset.m_Script for name, asset in assets.items()}

    def verify(path: Path) -> None:
        decoded = payload(path)
        if decoded != serialized:
            raise ValueError("rebuilt bundle payload mismatch")
        check = UnityPy.load(decoded)
        found = {}
        for obj in check.objects:
            if obj.type.name == "TextAsset":
                asset = obj.parse_as_object()
                if asset.m_Name in expected:
                    if asset.m_Name in found:
                        raise ValueError("duplicate Lua asset in rebuilt bundle")
                    found[asset.m_Name] = asset.m_Script
        if found != expected:
            raise ValueError("rebuilt bundle MOD selection mismatch")

    _write_verified(output, rebuilt, verify)


def main() -> None:
    parser = argparse.ArgumentParser(description="Embed the AscNet GM menu into a PGR Android Lua AssetBundle.")
    parser.add_argument("source", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--mods", type=Path, default=Path(__file__).parents[1] / "Mods")
    parser.add_argument("--gm", choices=("0", "1"), default="1")
    parser.add_argument("--lua", choices=("0", "1"), default="0")
    args = parser.parse_args()
    build(args.source, args.output, args.mods, gm=args.gm == "1", lua=args.lua == "1")
    print(args.output)


if __name__ == "__main__":
    main()
