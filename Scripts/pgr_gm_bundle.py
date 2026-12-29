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
    patch_delta = 0
    nominal_end = 0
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
        if source_at < nominal_end:
            raise ValueError("overlapping hunk positions")
        if output_at != source_at + patch_delta:
            raise ValueError("new hunk position mismatch")

        position += 1
        old_lines = []
        new_lines = []
        while position < len(lines) and not lines[position].startswith("@@"):
            line = lines[position]
            if not line or line[0] not in " +-":
                raise ValueError("invalid patch line or multiple-file diff")
            kind, body = line[0], line[1:]
            if kind != "+":
                old_lines.append(body)
            if kind != "-":
                new_lines.append(body)
            position += 1
        if len(old_lines) != old_count or len(new_lines) != new_count:
            raise ValueError("hunk line counts differ")
        if old_lines:
            matches = [i for i in range(cursor, len(source) - len(old_lines) + 1)
                       if source[i:i + len(old_lines)] == old_lines]
            if len(matches) != 1:
                raise ValueError("diff does not match uniquely")
            actual_at = matches[0]
        else:
            raise ValueError("hunk has no original context")
        output.extend(source[cursor:actual_at])
        output.extend(new_lines)
        cursor = actual_at + len(old_lines)
        nominal_end = source_at + old_count
        patch_delta += new_count - old_count
        hunks += 1
    if not hunks:
        raise ValueError("diff has no hunks")
    output.extend(source[cursor:])
    return "".join(output)


# A MOD id is its folder name; keep it identical to modctl.MOD_ID and setup.sh's mod_id_pattern.
MOD_ID = re.compile(r"[A-Za-z0-9][A-Za-z0-9._-]{0,63}")


def chosen_mods(mods: Path, select: list[str], *, exclude_classic_lobby: bool = False) -> list[str]:
    """The MODs chosen one by one, checked: each is a MOD folder of `mods` and not the always-installed core."""
    chosen = []
    for mod_id in select:
        if not MOD_ID.fullmatch(mod_id) or mod_id == "core" or mod_id in chosen:
            raise ValueError(f"Invalid MOD selection: {mod_id!r}")
        if not (mods / mod_id / "mod.json").is_file():
            raise ValueError(f"A chosen MOD is no longer on the phone: {mod_id}.")
        if not (exclude_classic_lobby and mod_id == "classic-lobby"):
            chosen.append(mod_id)
    return chosen


def selected_mod_ids(mods: Path, gm: bool, lua: bool, *, exclude_classic_lobby: bool = False,
                     select: list[str] | None = None) -> list[str]:
    if select is not None:
        chosen = chosen_mods(mods, select, exclude_classic_lobby=exclude_classic_lobby)
        return sorted({"core", *chosen}) if chosen else []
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
    if exclude_classic_lobby:
        selected.discard("classic-lobby")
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


LUA_MOD_ACTIVATION = (
    'local __ascnetOk, __ascnetError = pcall(require, "XAscNet/XAscNetModList")\n'
    'if not __ascnetOk then XLog.Error("AscNet MOD bootstrap failed: " .. tostring(__ascnetError)) end\n'
    'if __ascnetOk then XLog.Debug("AscNet Lua MODs loaded") end\n'
)


def _valid_early_module(mod_dir: Path, module: object) -> bool:
    if not isinstance(module, str) or not module or module.startswith("/") or "\\" in module:
        return False
    parts = module.split("/")
    if any(part in ("", ".", "..") for part in parts):
        return False
    root = mod_dir.resolve()
    target = (mod_dir / f"{module}.lua").resolve()
    try:
        target.relative_to(root)
    except ValueError:
        return False
    return target.is_file()


def early_modules(mods: Path, selected: list[str]) -> str:
    """Lua that requires the chosen MODs' `early` modules (mod.json) at the end of XMain.lua, before the game loads any of
    its own modules; on PC the same MODs do this with an XMain.diff. A failing one is logged and skipped."""
    lines = []
    for mod_id in selected:
        mod_dir = mods / mod_id
        module = json.loads((mod_dir / "mod.json").read_text(encoding="utf-8")).get("early")
        if module is None:
            continue
        if not _valid_early_module(mod_dir, module):
            raise ValueError(f"MOD {mod_id} names a missing or invalid early module: {module!r}")
        lines.append(
            f"do local ok, err = pcall(require, {_lua_string(module)}) "
            f'if not ok then CS.UnityEngine.Debug.LogError("AscNet early module failed: " .. tostring(err)) end end'
        )
    return "\n".join(lines)


def build_preload_runtime(mods: Path, gm: bool, lua: bool, *, activate: bool = True, exclude_classic_lobby: bool = False,
                          select: list[str] | None = None) -> str:
    selected = selected_mod_ids(mods, gm=gm, lua=lua, exclude_classic_lobby=exclude_classic_lobby, select=select)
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
    if lua and activate:
        lines.append(LUA_MOD_ACTIVATION)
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


def object_fingerprints(objects) -> dict[int, tuple[str, str]]:
    result = {}
    for obj in objects:
        if obj.path_id in result:
            raise ValueError("Duplicate bundle object id")
        result[obj.path_id] = (obj.type.name, hashlib.sha256(obj.get_raw_data()).hexdigest())
    return result


def verify_object_integrity(before, after, changed) -> None:
    if before.keys() != after.keys():
        raise ValueError("Bundle object set changed")
    for key, (kind, digest) in before.items():
        if kind != after[key][0] or (key not in changed and digest != after[key][1]):
            raise ValueError("Unexpected bundle object change")


def build(source: Path, output: Path, mods: Path, gm: bool = True, lua: bool = False, *,
          exclude_classic_lobby: bool = False, select: list[str] | None = None) -> None:
    """Builds the Lua bundle with the GM menu (`gm`) and the other MODs (`lua`: all of them), or with the MODs `select`
    names one by one: then the GM menu is built in when "gm-menu" is chosen, and the Lua loader when any other MOD is."""
    if source.resolve() == output.resolve() or (output.exists() and os.path.samefile(source, output)):
        raise ValueError("Output must not replace the source bundle")
    if select is not None:
        select = chosen_mods(mods, select, exclude_classic_lobby=exclude_classic_lobby)
        gm = "gm-menu" in select
        lua = any(mod_id != "gm-menu" for mod_id in select)
    original = source.read_bytes()
    import UnityPy

    try:
        from Scripts.pgr_bundles import payload
    except ModuleNotFoundError:
        from pgr_bundles import payload

    env = UnityPy.load(payload(original))
    before = object_fingerprints(env.objects)
    assets = {}
    asset_ids = {}
    names = {"XLoginManager.lua"}
    if gm:
        names.add("XGmTestManager.lua")
    for reader in env.file.objects.values():
        if reader.type.name != "TextAsset":
            continue
        asset = reader.parse_as_object()
        if asset.m_Name in names or (lua and asset.m_Name in {"XMain.lua", "XScenePanelSkin.lua"}):
            if asset.m_Name in assets:
                raise ValueError("Duplicate target Lua asset")
            assets[asset.m_Name] = asset
            asset_ids[asset.m_Name] = reader.path_id
    if not names.issubset(assets):
        raise ValueError("Lua bundle is missing a required MOD asset")

    login = assets["XLoginManager.lua"].m_Script
    boot = assets.get("XMain.lua")
    load_from_main = (
        lua and boot is not None and "XMain.Step2 = function()" in boot.m_Script
        and "XMVCA:InitAllAgencyRpc()" in boot.m_Script
    )
    runtime = build_preload_runtime(mods, gm=gm, lua=lua, activate=not load_from_main,
                                    exclude_classic_lobby=exclude_classic_lobby, select=select)
    if load_from_main:
        boot.m_Script += (
            "\n" + runtime + "\n"
            + early_modules(mods, selected_mod_ids(mods, gm=gm, lua=lua, exclude_classic_lobby=exclude_classic_lobby,
                                                   select=select))
            + "\nlocal __ascnetOriginalStep2 = XMain.Step2\n"
            "local __ascnetStarted = false\n"
            "XMain.Step2 = function(...)\n"
            "    __ascnetOriginalStep2(...)\n"
            "    if __ascnetStarted then return end\n"
            "    __ascnetStarted = true\n"
            + LUA_MOD_ACTIVATION + "end\n"
        )
        boot.save()
        runtime = ""
    picker = assets.get("XScenePanelSkin.lua")
    picker_changed = (
        load_from_main and not exclude_classic_lobby and picker is not None
        and "return XScenePanelSkin" in picker.m_Script
        and (mods / "classic-lobby" / "mod.json").is_file()
        and (select is None or "classic-lobby" in select)
    )
    if picker_changed:
        hook = (
            "local __ascnetPickerStart = XScenePanelSkin.OnStart\n"
            "XScenePanelSkin.OnStart = function(self, ...)\n"
            '    local ok, classic = pcall(require, "XAscNet/XAscNetLegacyLobbyBoot")\n'
            '    if ok and type(classic) == "table" then classic.InstallPicker(XScenePanelSkin) end\n'
            "    return __ascnetPickerStart(self, ...)\n"
            "end\n"
        )
        position = picker.m_Script.rindex("return XScenePanelSkin")
        picker.m_Script = picker.m_Script[:position] + hook + picker.m_Script[position:]
        picker.save()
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
    changed = {asset_ids["XLoginManager.lua"]}
    if load_from_main:
        changed.add(asset_ids["XMain.lua"])
    if picker_changed:
        changed.add(asset_ids["XScenePanelSkin.lua"])
    if gm:
        changed.add(asset_ids["XGmTestManager.lua"])

    def verify(path: Path) -> None:
        decoded = payload(path)
        if decoded != serialized:
            raise ValueError("rebuilt bundle payload mismatch")
        check = UnityPy.load(decoded)
        verify_object_integrity(before, object_fingerprints(check.objects), changed)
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
    parser.add_argument("--exclude-classic-lobby", action="store_true")
    # The MODs chosen one by one, comma-separated (the launcher's MOD list); replaces --gm and --lua.
    parser.add_argument("--select")
    args = parser.parse_args()
    select = None if args.select is None else [mod_id for mod_id in args.select.split(",") if mod_id]
    build(args.source, args.output, args.mods, gm=args.gm == "1", lua=args.lua == "1",
          exclude_classic_lobby=args.exclude_classic_lobby, select=select)
    print(args.output)


if __name__ == "__main__":
    main()
