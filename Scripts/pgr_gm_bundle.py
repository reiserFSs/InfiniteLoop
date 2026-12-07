#!/usr/bin/env python3
from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import struct
import tempfile
import ipaddress
from urllib.parse import urlsplit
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


def cn_local_pay_notice(name: str, script: str) -> str:
    lines = script.splitlines()
    declarations = ("local Application = CS.UnityEngine.Application", "local Platform = Application.platform",
                    "local RuntimePlatform = CS.UnityEngine.RuntimePlatform")
    if any(sum(line.strip() == declaration for line in lines) != 1 for declaration in declarations):
        raise ValueError("Payment platform declarations changed")
    guard = ('if Platform == RuntimePlatform.Android then\n'
        '    XUiManager.TipMsg(CS.XTextManager.GetText("PaySuccess"), XUiManager.UiTipType.Success, function()\n'
        '        XEventManager.DispatchEvent(XEventId.EVENT_SUCCESS_PAY)\n'
        '    end)\n'
        '    return\n'
        'end')
    if name == "XPayManager.lua":
        anchors = ["    function XPayManager.Pay(productKey)"]
        indent = "        "
        if sum(line.strip() == "DoPay(productKey, res.GameOrder, template.GoodsId)" for line in lines) != 1:
            raise ValueError("Payment entry changed")
    elif name == "XHeroSdkManager.lua":
        anchors = [f"function XHeroSdkManager.{method}(productKey, cpOrderId, goodsId, cb)" for method in ("NewPay", "Pay")]
        indent = "    "
        if sum(line.strip() == "CS.XHeroSdkAgent.Pay(order, GetRoleInfo())" for line in lines) != 2:
            raise ValueError("SDK payment entry changed")
        guard = ('if Platform == RuntimePlatform.Android then\n'
            '    if cb then cb("Payment unavailable") end\n'
            '    return\n'
            'end')
    else:
        raise ValueError("Unsupported payment notice asset")
    newline = "\r\n" if "\r\n" in script else "\n"
    insertion = newline.join(indent + line if line else line for line in guard.split("\n"))
    for anchor in anchors:
        if lines.count(anchor) != 1:
            raise ValueError("Payment notice target changed")
        script = script.replace(anchor, anchor + newline + insertion, 1)
    return script


PAY_NOTICE_REGIONS = ("cn", "tw", "kr", "jp", "en")


def gate_origin(value: str) -> str:
    if not re.fullmatch(r"https?://(?:[A-Za-z0-9.-]+|\[[0-9A-Fa-f:.]+\])(?::[0-9]{1,5})?", value):
        raise ValueError("Invalid gate address")
    try:
        parsed = urlsplit(value)
        if not parsed.hostname or parsed.username is not None or parsed.path or parsed.query or parsed.fragment:
            raise ValueError("Invalid gate address")
        if parsed.port is not None and not 1 <= parsed.port <= 65535:
            raise ValueError("Invalid gate port")
        if ":" in parsed.hostname:
            ipaddress.IPv6Address(parsed.hostname)
    except ValueError as error:
        raise ValueError("Invalid gate address") from error
    return value


def patch_gate_login(script: str, origin: str, region: str) -> str:
    if region not in PAY_NOTICE_REGIONS:
        raise ValueError("Invalid gate region")
    address = gate_origin(origin) + "/api/Login/Login-" + region + "-android"
    anchor = "XServerManager.GetLoginUrl()"
    pattern = r"(?m)^([ \t]*local loginUrl = )XServerManager\.GetLoginUrl\(\)([ \t]*\.\.)"
    matches = list(re.finditer(pattern, script))
    if len(matches) != 1:
        raise ValueError("Login gate target changed")
    expression = '(CS.UnityEngine.Application.platform == CS.UnityEngine.RuntimePlatform.Android and ' + _lua_string(address) + ' or ' + anchor + ')'
    return re.sub(pattern, lambda match: match.group(1) + expression + match.group(2), script, count=1)


def verify_payment_calls(name: str, script: str) -> None:
    if "CS.XHeroSdkAgent.Pay(" in script and name != "XHeroSdkManager.lua":
        raise ValueError("Unexpected SDK payment call")
    if any(call in script for call in ("XHeroSdkManager.Pay(", "XHeroSdkManager.NewPay(")) and name not in {"XHeroSdkManager.lua", "XPayHeroAgent.lua"}:
        raise ValueError("Unexpected payment entry call")
    if "PayInitiatedRequest" in script and name != "XPayManager.lua":
        raise ValueError("Unexpected payment request")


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


def build(source: Path, output: Path, mods: Path, gm: bool = True, lua: bool = False, pay_notice_region: str | None = None, gate_origin_value: str | None = None, gate_region: str | None = None) -> None:
    if source.resolve() == output.resolve() or (output.exists() and os.path.samefile(source, output)):
        raise ValueError("Output must not replace the source bundle")
    original = source.read_bytes()
    if pay_notice_region is not None and pay_notice_region not in PAY_NOTICE_REGIONS:
        raise ValueError("Unsupported payment notice region")
    if (gate_origin_value is None) != (gate_region is None):
        raise ValueError("Gate address and region are required together")
    if gate_origin_value is not None:
        gate_origin(gate_origin_value)
        if gate_region not in PAY_NOTICE_REGIONS:
            raise ValueError("Invalid gate region")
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
    if pay_notice_region is not None:
        names.update({"XPayManager.lua", "XHeroSdkManager.lua"})
    for reader in env.file.objects.values():
        if reader.type.name != "TextAsset":
            continue
        asset = reader.parse_as_object()
        if pay_notice_region is not None:
            verify_payment_calls(asset.m_Name, asset.m_Script)
        if asset.m_Name in names:
            if asset.m_Name in assets:
                raise ValueError("Duplicate target Lua asset")
            assets[asset.m_Name] = asset
            asset_ids[asset.m_Name] = reader.path_id
    if assets.keys() != names:
        raise ValueError("Lua bundle is missing a required MOD asset")

    if pay_notice_region is not None:
        for name in ("XPayManager.lua", "XHeroSdkManager.lua"):
            assets[name].m_Script = cn_local_pay_notice(name, assets[name].m_Script)
            assets[name].save()

    login = assets["XLoginManager.lua"].m_Script
    if gate_origin_value is not None:
        login = patch_gate_login(login, gate_origin_value, gate_region)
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
    changed = {asset_ids["XLoginManager.lua"]}
    if gm:
        changed.add(asset_ids["XGmTestManager.lua"])
    if pay_notice_region is not None:
        changed.update(asset_ids[name] for name in ("XPayManager.lua", "XHeroSdkManager.lua"))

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
    parser.add_argument("--pay-notice-region", choices=PAY_NOTICE_REGIONS)
    parser.add_argument("--gate-origin")
    parser.add_argument("--gate-region", choices=PAY_NOTICE_REGIONS)
    args = parser.parse_args()
    build(args.source, args.output, args.mods, gm=args.gm == "1", lua=args.lua == "1", pay_notice_region=args.pay_notice_region, gate_origin_value=args.gate_origin, gate_region=args.gate_region)
    print(args.output)


if __name__ == "__main__":
    main()
