import argparse
import hashlib
import json
import re
import struct
from pathlib import Path

if __package__:
    from .pgr_bundles import Bundle, payload, read_file_table
    from .pgr_gm_bundle import _protected_bundle, _write_verified, object_fingerprints, verify_object_integrity
else:
    from pgr_bundles import Bundle, payload, read_file_table
    from pgr_gm_bundle import _protected_bundle, _write_verified, object_fingerprints, verify_object_integrity


JP_PACKAGE = "com.herogame.gplay.punishing.grayraven.jp"
JP_APK = "1792678401"
JP_PRERELEASE = "1829549"
JP_MATRIX = "7e5a9a41ff89fb348c6af6b6fb2b98e98fee3159"
MATRIX_LUA = "e6b53fac297abd1a.uab"
STARTUP_LUA = "59507b0cd8f6e42f.uab"
STARTUP_INDEX = "4bb1025bc051ff6108636a630fc4612f20fb3484"
H_GAME_PREFS = "CS.Haru.Sqlite.Storage.PlayerPrefs"
UNITY_PREFS = "CS.UnityEngine.PlayerPrefs"


def patch_matrix_lua(name: str, script: str) -> str:
    script = script.replace(H_GAME_PREFS, UNITY_PREFS)

    def replace(before: str, after: str, count: int = 1) -> None:
        nonlocal script
        if script.count(before) != count and "\n" in before:
            before = before.replace("\n", "\r\n")
        if script.count(before) != count:
            raise ValueError(f"Unsupported startup layout in {name}")
        if "\r\n" in before or ("\n" not in before and "\r\n" in script):
            after = after.replace("\n", "\r\n")
        script = script.replace(before, after)

    if name == "XTaskConfig.lua":
        replace(
            "if XMVCA.XBigWorldGamePlay:IsBigWorldOpen() then",
            "if XMVCA.XBigWorldGamePlay and XMVCA.XBigWorldService and XMVCA.XBigWorldGamePlay:IsBigWorldOpen() then",
            2,
        )
    elif name == "XTheatreManager.lua":
        replace(
            "    adventureManager:ClearTeam()\n"
            "    data.LastChapteEndStoryId = adventureManager:GetCurrentChapter(false):GetEndStoryId()",
            "    local chapter = adventureManager and adventureManager:GetCurrentChapter(false)\n"
            "    if not chapter then return end\n"
            "    adventureManager:ClearTeam()\n"
            "    data.LastChapteEndStoryId = chapter:GetEndStoryId()",
        )
    elif name == "XUiHelper.lua":
        replace(
            "function XUiHelper.CalcTextWidth(textObj)\n",
            "function XUiHelper.CalcTextWidth(textObj)\n"
            "    if not textObj.GetGenerationSettings then return mathCeil(textObj.preferredWidth) end\n",
        )
    elif name == "XTheatreDecorationManager.lua" and "XTheatreConfigs.GetDecorationId" in script:
        replace("in ipairs(decorations) do", "in ipairs(decorations or {}) do")
        replace(
            "    self._Decorations[theatreDecorationId] = true\n"
            "    local decorationId = XTheatreConfigs.GetDecorationId(theatreDecorationId)\n"
            "    local lv = XTheatreConfigs.GetDecorationLv(theatreDecorationId)",
            "    local config = XTheatreConfigs.GetTheatreDecoration(theatreDecorationId)\n"
            "    if not config then return end\n"
            "    self._Decorations[theatreDecorationId] = true\n"
            "    local decorationId, lv = config.DecorationId, config.Lv",
        )
    elif name == "XLuaAudioManager.lua":
        replace(
            "local ok, realCueId = XAudioManager.TryGetCueIdByCvId(cvId, cvType)",
            "local resolveCue = XAudioManager.TryGetCueIdByCvId or XAudioManager.GetCueId\n"
            "    local ok, realCueId = resolveCue(cvId, cvType)",
        )
    elif name == "XDlcWorldAgency.lua":
        for value in ("Handler(self, self.OnGetDlcAttribById)", "nil"):
            assignment = f"CS.StatusSyncFight.XFightDelegate.GetDlcAttribById = {value}"
            replace(
                f"    {assignment}\n",
                "    do\n"
                f"        local ok, err = pcall(function() {assignment} end)\n"
                "        if not ok and not string.find(tostring(err), "
                '"no static field GetDlcAttribById", 1, true) then error(err) end\n'
                "    end\n",
            )
    return script


def rewrite_lua_bundle(original: bytes, output: Path, transform) -> int:
    import UnityPy

    environment = UnityPy.load(payload(original))
    before = object_fingerprints(environment.objects)
    changed = set()
    for obj in environment.objects:
        if obj.type.name != "TextAsset":
            continue
        asset = obj.parse_as_object()
        script = transform(asset.m_Name, asset.m_Script)
        if script != asset.m_Script:
            asset.m_Script = script
            asset.save()
            changed.add(obj.path_id)
    if not changed:
        raise ValueError("Official Lua bundle did not require the expected compatibility changes")
    serialized = environment.file.save()
    rebuilt = _protected_bundle(original, serialized)

    def verify(candidate: Path) -> None:
        decoded = payload(candidate)
        if decoded != serialized:
            raise ValueError("Modified startup bundle failed container verification")
        after = object_fingerprints(UnityPy.load(decoded).objects)
        verify_object_integrity(before, after, changed)

    _write_verified(output, rebuilt, verify)
    return len(changed)


def prepare_startup(output: Path, metadata: dict, release: str, hosts: tuple) -> dict:
    import msgpack
    import UnityPy
    from clientcdn import Row, build_path, fetch

    build = str(metadata["LeastLaunchVersion"])
    if build != JP_PRERELEASE:
        raise ValueError("Unsupported JP prerelease startup revision")
    index = fetch(hosts, f"{release}/{build}/launch/index", 1024 * 1024, sha=STARTUP_INDEX)
    environment = UnityPy.load(index)
    serialized = [obj for obj in environment.objects if obj.type.name == "TextAsset"]
    if len(serialized) != 1:
        raise ValueError("Official startup index has an unexpected object layout")
    index_asset = serialized[0].parse_as_object()
    index_data = index_asset.m_Script.encode("utf-8", "surrogateescape")
    from_path = output / ".official-startup-index"
    from_path.write_bytes(index)
    try:
        table = read_file_table(from_path)
    finally:
        from_path.unlink()
    if not table or STARTUP_LUA not in table["files"]:
        raise ValueError("Official startup index is missing its Lua bundle")
    _, sha, size, revision, _, flag = table["files"][STARTUP_LUA]
    row = Row(STARTUP_LUA, sha, size, str(revision), flag)
    original = fetch(hosts, build_path(release, metadata["VersionPath"], row, "launch"), row.size, sha=row.sha)
    bundle_path = output / "launch" / STARTUP_LUA
    rewrite_lua_bundle(original, bundle_path, lambda _, script: script.replace(H_GAME_PREFS, UNITY_PREFS))
    bundle_data = bundle_path.read_bytes()
    adapted_sha = hashlib.sha1(bundle_data).hexdigest()
    old_fields = msgpack.packb(sha) + msgpack.packb(size)
    new_fields = msgpack.packb(adapted_sha) + msgpack.packb(len(bundle_data))
    if index_data.count(old_fields) != 1:
        raise ValueError("Could not identify the official startup index row")
    index_asset.m_Script = index_data.replace(old_fields, new_fields, 1).decode("utf-8", "surrogateescape")
    index_asset.save()
    (serialized_file,) = environment.file.files.values()
    rebuilt = standard_asset_bundle(index, serialized_file.save(), resize_serialized=True)

    def verify(path: Path) -> None:
        from_bytes = path.read_bytes()
        adapted = read_file_table(from_bytes)
        expected = table["files"]
        expected[STARTUP_LUA][1:3] = [adapted_sha, len(bundle_data)]
        if adapted is None or adapted["files"] != expected:
            raise ValueError("Generated startup index failed integrity verification")

    _write_verified(output / "launch" / "index", rebuilt, verify)
    return {
        "launchBuild": build,
        "officialIndex": STARTUP_INDEX,
        "installedIndex": hashlib.sha1(rebuilt).hexdigest(),
        "officialBundle": sha,
        "files": {name: record[1] for name, record in table["files"].items()},
    }


def prepare_profile(output: Path, building: str, matrix_sha: str, installed_source: Path | None = None) -> None:
    from clientcdn import REGIONS, Row, build_path, fetch, sha_matches

    if building != JP_PRERELEASE or matrix_sha != JP_MATRIX:
        raise ValueError("Unsupported JP prerelease for the installed APK")
    config_package, key, *hosts = REGIONS["jp"]
    hosts = tuple(hosts)
    release = f"client/patch/{key}/{config_package}/4.9.0/android/Release"
    index = fetch(hosts, f"{release}/{building}/matrix/index", 32 * 1024 * 1024, sha=matrix_sha)
    output.mkdir(parents=True, exist_ok=True)
    staged_index = output / ".official-index"
    _write_verified(staged_index, index, lambda p: None)
    try:
        table = read_file_table(staged_index)
        if table is None:
            raise ValueError("Invalid official JP resource index")
        metadata = json.loads(fetch(hosts, f"{release}/{building}/LastBuildVersion.json", 256 * 1024))
        if str(metadata["LeastVersionFile"]) != building:
            raise ValueError("Invalid official JP build metadata")

        _, digest, size, revision, _, flag = table["files"][MATRIX_LUA]
        row = Row(MATRIX_LUA, digest, size, str(revision), flag)
        if installed_source is not None and sha_matches(installed_source, row.size, row.sha):
            original = installed_source.read_bytes()
        else:
            original = fetch(hosts, build_path(release, metadata["VersionPath"], row, "matrix"),
                             row.size, sha=row.sha)
        relative = f"matrix/{MATRIX_LUA}"
        compatible = output / relative
        count = rewrite_lua_bundle(original, compatible, patch_matrix_lua)
        if count != 25:
            raise ValueError(f"Expected 25 compatibility edits but found {count}")
        profile = {
            "apkVersionCode": JP_APK,
            "matrixIndex": matrix_sha,
            "files": {relative: {"originals": [row.sha], "patched": hashlib.sha1(compatible.read_bytes()).hexdigest()}},
            "startup": prepare_startup(output, metadata, release, hosts),
        }
        _write_verified(output / "profile.json", json.dumps(profile, sort_keys=True).encode(), lambda p: None)
        print(f"Generated compatibility for {building}: {count} Lua modules", flush=True)
    finally:
        staged_index.unlink(missing_ok=True)


def standard_asset_bundle(original: bytes, decoded: bytes, *, resize_serialized: bool = False,
                          namespace: dict[bytes, bytes] | None = None) -> bytes:
    import lz4.block

    source = Bundle(original)
    try:
        if not source.nodes:
            raise ValueError("Official resource bundle is missing its directory")
        header = original[source.base:source.base + source.header_fields]
        ordered_nodes = source.nodes
        if resize_serialized:
            ((offset, _, flags, name),) = ordered_nodes
            if offset != 0 or not flags & 4:
                raise ValueError("Expected only one serialized startup index")
            ordered_nodes = [(0, len(decoded), flags, name)]
    finally:
        source.close()
    if not header.startswith(b"UnityFS\0"):
        raise ValueError("Unsupported official resource bundle header")

    if namespace:
        rename = lambda match: namespace.get(match[0], match[0])
        decoded = CAB_NAME.sub(rename, decoded)
        ordered_nodes = [
            (offset, size, flags, CAB_NAME.sub(rename, name.encode()).decode())
            for offset, size, flags, name in ordered_nodes
        ]
    compressed = lz4.block.compress(decoded, store_size=False)
    directory = bytearray(16)
    directory.extend(struct.pack(">IIIHI", 1, len(decoded), len(compressed), 2, len(ordered_nodes)))
    for offset, size, flags, name in ordered_nodes:
        if offset + size > len(decoded):
            raise ValueError("Official resource bundle directory is out of range")
        directory.extend(struct.pack(">QQI", offset, size, flags))
        directory.extend(name.encode("utf-8") + b"\0")
    header_size = len(header) + struct.calcsize(">QIII")
    header_padding = b"\0" * ((-header_size) & 15)
    block_padding = b"\0" * ((-len(directory)) & 15)
    total = header_size + len(header_padding) + len(directory) + len(block_padding) + len(compressed)
    result = (
        header + struct.pack(">QIII", total, len(directory), len(directory), 0x240)
        + header_padding + directory + block_padding + compressed
    )
    if payload(result) != decoded:
        raise ValueError("Classic lobby bundle failed standard UnityFS verification")
    return result


CAB_NAME = re.compile(rb"CAB-[0-9a-fA-F]{32}")


def namespace_classic_assets(directory: Path, ordered: list[str]) -> None:
    names = set()
    for file in ordered:
        source = Bundle(directory / file)
        try:
            for _, _, _, name in source.nodes:
                names.update(CAB_NAME.findall(name.encode()))
        finally:
            source.close()
    namespace = {
        name: b"CAB-" + hashlib.sha256(b"CradleClassicLobby:1824259:" + name).hexdigest()[:32].encode()
        for name in names
    }
    if len(namespace) < len(ordered) or len(set(namespace.values())) != len(namespace) or names.intersection(namespace.values()):
        raise ValueError("The official classic lobby resource identities could not be isolated")

    for file in ordered:
        path = directory / file
        original = path.read_bytes()
        separated = standard_asset_bundle(original, payload(original), namespace=namespace)
        _write_verified(path, separated, lambda verified: None)


def prepare_classic_lobby(output: Path) -> None:
    import UnityPy
    from clientcdn import REGIONS, Row, build_path, fetch

    config_package, key, *hosts = REGIONS["jp"]
    hosts = tuple(hosts)
    release = f"client/patch/{key}/{config_package}/4.9.0/android/Release"
    index = fetch(hosts, f"{release}/1824259/matrix/index", 8 * 1024 * 1024,
                  sha="80503b156e065b7d04baf39f206e62f2900cac23")
    metadata = json.loads(fetch(hosts, f"{release}/{JP_PRERELEASE}/LastBuildVersion.json", 256 * 1024))
    output.mkdir(parents=True, exist_ok=True)
    index_path = output / ".official-index"
    index_path.write_bytes(index)
    try:
        rows = read_file_table(index_path)
    finally:
        index_path.unlink()
    if rows is None:
        raise ValueError("Invalid official 4.9 resource index")

    root = "825ed38c271a1c9d.uab"
    processed = set()
    ordered = []
    total = 0

    def visit(name: str) -> None:
        nonlocal total
        if name in processed:
            return
        processed.add(name)
        _, digest, size, revision, _, flag = rows["files"][name]
        total += size
        if len(processed) > 100 or total > 96 * 1024 * 1024:
            raise ValueError("Classic lobby dependencies exceed their expected size")
        row = Row(name, digest, size, str(revision), flag)
        source = fetch(hosts, build_path(release, metadata["VersionPath"], row, "matrix"),
                       row.size, sha=row.sha)
        data = standard_asset_bundle(source, payload(source))
        environment = UnityPy.load(data)
        if name == root and "assets/product/ui/prefab/uimain.prefab" not in environment.container:
            raise ValueError("Official 4.9 bundle is missing the lobby prefab")
        for obj in environment.objects:
            if obj.type.name == "AssetBundle":
                for dependency in sorted(set(obj.parse_as_object().m_Dependencies)):
                    file = hashlib.sha1(dependency.lower().encode()).hexdigest()[:16] + ".uab"
                    visit(file)
        (output / name).write_bytes(data)
        ordered.append(name)


    visit(root)
    if ordered[-1] != root or len(ordered) != 59:
        raise ValueError("Official classic lobby has an incomplete dependency graph")
    namespace_classic_assets(output, ordered)
    order = ("\n".join(ordered) + "\n").encode()
    (output / "bundles.txt").write_bytes(order)
    checksums = [f"{hashlib.sha256((output / name).read_bytes()).hexdigest()}  {name}"
                 for name in (*ordered, "bundles.txt")]
    (output / "SHA256SUMS").write_text("\n".join(checksums) + "\n", encoding="ascii")
    print(f"Verified the official 4.9 lobby and {len(ordered) - 1} dependencies", flush=True)


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("output", type=Path)
    parser.add_argument("build")
    parser.add_argument("matrix_sha")
    parser.add_argument("--original", type=Path)
    parser.add_argument("--classic", action="store_true")
    options = parser.parse_args()
    if options.classic:
        prepare_classic_lobby(options.output)
    else:
        prepare_profile(options.output, options.build, options.matrix_sha, options.original)


if __name__ == "__main__":
    main()
