from __future__ import annotations

import argparse
from pathlib import Path

import UnityPy

from pgr_bundles import payload
from pgr_gm_bundle import _protected_bundle, _write_verified, object_fingerprints, verify_object_integrity


ASSET_PATH = "assets/temp/lua/matrix/xentity/xtheatre/decoration/xtheatredecorationmanager.lua.bytes"
HANDLER = "function XTheatreDecorationManager:UpdateDecoration(theatreDecorationId)"
COMPATIBILITY = """    if not XTheatreConfigs.GetTheatreDecoration()[theatreDecorationId] then
        local groupId = theatreDecorationId
        theatreDecorationId = XTheatreConfigs.GetTheatreDecorationIdAndLvToId(groupId, 0)
        if not theatreDecorationId or self._DecorationLvDic[groupId] ~= nil then
            return
        end
    end"""


def adapt_decoration_ids(script: str) -> str:
    newline = "\r\n" if HANDLER + "\r\n" in script else "\n"
    anchor = HANDLER + newline
    replacement = anchor + COMPATIBILITY.replace("\n", newline) + newline
    if replacement in script:
        return script
    if script.count(anchor) != 1:
        raise ValueError("Expected one Theatre decoration handler")
    return script.replace(anchor, replacement, 1)


def build(source: Path, output: Path) -> None:
    if source.resolve() == output.resolve() or (output.exists() and source.samefile(output)):
        raise ValueError("Output must not replace the source bundle")
    original = source.read_bytes()
    environment = UnityPy.load(payload(original))
    reader = environment.container[ASSET_PATH]
    before = object_fingerprints(environment.objects)
    asset = reader.deref_parse_as_object()
    asset.m_Script = adapt_decoration_ids(asset.m_Script)
    asset.save()
    serialized = environment.file.save()

    def verify(path: Path) -> None:
        decoded = payload(path)
        if decoded != serialized:
            raise ValueError("Rebuilt Theatre bundle payload mismatch")
        check = UnityPy.load(decoded)
        verify_object_integrity(before, object_fingerprints(check.objects), {reader.path_id})
        if check.container[ASSET_PATH].deref_parse_as_object().m_Script != asset.m_Script:
            raise ValueError("Rebuilt Theatre Lua script mismatch")

    _write_verified(output, _protected_bundle(original, serialized), verify)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("source", type=Path)
    parser.add_argument("output", type=Path)
    arguments = parser.parse_args()
    build(arguments.source, arguments.output)
