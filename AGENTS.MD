# AscNet Agent Guide

AscNet is a research/private-server emulator for Punishing: Gray Raven. The runtime projects target .NET 8 and expect a local MongoDB instance; the legacy `AscNet.PcapParser` utility targets .NET Framework 4.8.1 and uses `packages.config`. Keep changes narrow and preserve existing behavior unless the task requires otherwise.

## Non-negotiable protocol rule

**Nothing should be hardcoded into the server.** This is normative: server implementations **MUST NOT** hardcode protocol data or behavior. Never embed captured request or response payloads, IDs, balances, standings, timestamps, stage data, NPC waves, or other retail values in server code or runtime resources.

**Maintainer-authorized shop exception:** Curated retail `GetShopInfoResponse` catalogs MAY be stored in `Resources/Configs/client_shops.json` when the corresponding server-owned Shop/ShopGoods source is unavailable. This exception applies only to static shop catalog fields. Player purchase counts, refresh timestamps, reset periods, availability, and all other dynamic state MUST still be derived at runtime from persisted state and authoritative clock/table data; production MUST NOT read captures or decoded dump files.

**Maintainer-authorized purchase catalog exception:** The existing static supply-pack catalog MAY be curated into the server-owned `Resources/Configs/client_purchases.json`. The maintainer authorized retaining its static package definitions, removing inherited retail sales deadlines, and using authoritative reward-item icons when original artwork is unavailable. A single neutral cover from the client's purchase icon table may replace artwork the client no longer has. Prices, enabled state, and optional sales schedules belong to this catalog; player counts, purchase timestamps, entitlement durations/remaining days and claim state MUST remain derived from persisted player state and authoritative rules. Do not restore captured response envelopes or player-state fields. See `Resources/Configs/purchase-rules-source.md`.

**Maintainer-authorized Simulated Battlefield exception:** Curated retail `PreFightResponse.FightData.NpcGroupList` compositions and per-clear `FightSettleResponse.Settle.MultiRewardGoodsList` goods for Simulated Battlefield MAY be stored in `Resources/Configs/simulated_battlefield.json` when no server-owned encounter or drop source exists. This exception applies only to ordered static wave fields `NpcId` and `BufferIds`, plus static per-clear settlement fields `RewardType`, `TemplateId`, and `Count`. NPC levels, attributes, magic data, challenge counts, progression effects, timestamps, reward multiplicity, and all other dynamic state MUST still be derived at runtime from player/request state and authoritative table data; production MUST NOT read captures or decoded dump files.

**Maintainer-authorized War Zone NPC level policy:** War Zone (Arena) MAY derive per-tier NPC levels from the curated retail encounter levels in `Resources/Configs/arena_stage_data.json`, scaled by the authoritative `ChallengeArea` `MinWaveRate`/`MaxWaveRate` midpoint ratio between the current challenge and that file's captured reference challenge (`LevelReferenceChallengeId`), because no table maps War Zone tiers to monster levels. This is AscNet policy, not recovered retail behavior, and MUST be labelled as such in code. It covers only NPC levels in that file; every other encounter field keeps the Simulated Battlefield exception's limits, and production MUST NOT read captures or decoded dump files. Replace it with authoritative or retail-confirmed per-tier levels when they become available.

**Maintainer-authorized Awakening Tundra policy:** Theatre4 MAY use explicitly AscNet-designed map generation, offer generation, effect resolution, progression rules, and battle scaling where retail server datasets or rules are unavailable. This authorizes a complete client-compatible mode, not a claim of retail gameplay parity. Existing authoritative tables and client wire contracts MUST still be used wherever available. Local rules MUST be identified as AscNet policy; maps, offers, balances, rewards, and progression MUST be computed for the current run from persisted state, validated requests, and server algorithms. This does NOT authorize captured payloads as runtime sources, silent no-op effects, or weakened validation and persistence guarantees.

**Maintainer-authorized Circuit Connect policy:** SameColorGame/Circuit Connect MAY use explicitly AscNet-designed board generation, match/cascade resolution, role/boss effect ordering, score accumulation, run completion and task accumulation rules, and permanent mode availability where the proprietary server algorithms are unavailable. All seven authored bosses, roles, skills, summons, effects, conditions and rewards from the mode tables MUST stay in scope; a reduced or no-op subset is not authorized. Existing authoritative `Resources/table/share/samecolorgame` tables and the client wire contract MUST be used; shop `1291`'s catalog is explicitly local AscNet policy stored in `Resources/Configs/client_shops.json` (not a retail extract) because no server-owned SameColorGame offer source exists, and its purchase counts/availability still come from persisted state at runtime. These local rules are AscNet policy, not recovered retail server behavior or a claim of retail parity, and they do not authorize captured payloads as runtime sources or weakened validation/persistence.

**Maintainer-authorized Material Shop overclock-exchange policy:** Shop `1422` goods `147066`–`147071` (Overclock alloys, weapon cores, Memory circuits named by the client's `ItemAutoExchange`) are explicitly local AscNet simulator policy stored in `Resources/Configs/client_shops.json`, not a retail extract: a bundle of 4 for 30–90 of item 62738, unlimited and always on. Retail quantities, prices, limits and schedule are unverified. Replace the six goods with a 4.9 EN `GetShopInfoResponse` for shop 1422 when one is available. Purchase counts and refresh state MUST stay runtime-derived; this authorizes no other offer.

**Maintainer-authorized missing-retail policy (Fate draws excluded):** For features without established retail-backed behavior, AscNet-designed server rules are authorized, including collab paid-ticket mappings, mode generation/progression/scoring, local rankings, reward catch-up/reissue, and availability where authoritative calendars are missing. Existing authoritative tables, established behavior, and client wire contracts MUST still be used wherever available. Local choices MUST be identified as AscNet policy, not recovered retail behavior; dynamic outputs MUST come from persisted state, validated requests, authoritative tables/clocks, and server algorithms. This does NOT authorize captured payloads as runtime sources, silent no-op features, invented client contracts, or weakened validation/persistence. Fate draws are excluded: do not invent their odds, threshold laws, or pity behavior; an unsupported Fate draw remains unavailable.

**Maintainer-authorized BigWorld engine-default exception:** When AscNet replicates BigWorld (Babylonia) actors to the StatusSync client, component snapshots MAY use engine start-up constants observed in retail replication (for example initial FSM/animator state, time scale, empty collections) where no authoritative table or native source exposes them. This applies only to values identical for every fresh spawn of that actor type; it MUST NOT cover player/account data, positions, stats, parts, scripts, quest/world progress, or any value derivable from tables, persisted state, or validated requests, which MUST still come from those sources. Narrow stat carve-out: in the `XAttribComponent` snapshot, attribute records whose table-to-wire conversion is proven MUST be written from the authoritative attribute row; records whose engine conversion is not yet recovered (scaled/clamped values, per-record flags, and the trailing block), and which retail sends identically for every NPC type, MAY use the retail-observed values as a labelled engine template until the conversion is recovered. Such constants MUST be labelled as engine defaults in code, and production MUST NOT read captures or decoded dump files.

For all game-protocol work:

- Treat packet captures and decoded traffic as behavioral test oracles only, except for the narrow curated shop-catalog and Simulated Battlefield encounter exceptions above. Use them to learn field semantics, ordering, invariants, state transitions, and validation rules; never use other captured values as runtime response sources.
- Derive runtime responses from authoritative game tables, persisted player/session state, deterministic algorithms, validated client-selected inputs, or an explicitly authorized data/rules exception above, as appropriate to the field.
- Moving captured constants into JSON, configuration, fixtures, generated source, or another resource is still hardcoding unless covered by an explicit curated exception above. A value is otherwise data-driven only when it comes from an authoritative source and is selected or computed for the current request/state.
- If required authoritative source data is absent, report the missing source explicitly. Do not ship captured snapshots, speculative substitutes, stage-specific special cases, silent defaults, or fallback payloads outside the explicitly authorized exceptions above.
- Before delivery, search every changed runtime file for capture-specific constants outside the curated exceptions above. Verify dynamic outputs with at least two distinct inputs or states.
- Tests may preserve captured observations as expected behavior. Production code and runtime configuration must not depend on captured observations except under the explicit curated exceptions above.

## Repository map

- `AscNet/`: host process; starts the TCP game server and ASP.NET SDK server.
- `AscNet.GameServer/`: TCP protocol, request handlers, commands, combat, and settlement logic.
- `AscNet.SDKServer/`: HTTP SDK, config, login, and KRSDK endpoints.
- `AscNet.Common/`: shared database models, MessagePack schemas, configuration, and utilities.
- `AscNet.Table/`: source generator for typed rows from authoritative `Resources/table/**/*.tsv` data.
- `AscNet.Test/`: focused compatibility and regression harness.
- `AscNet.Logging/`: shared logging support.
- `AscNet.PcapParser/`: legacy .NET Framework 4.8.1 packet-capture parsing utility.
- `Resources/`: runtime configuration, authoritative client table TSVs, data fixtures, and notices.
- `run_steam.py` and `proxy.py`: local Steam/PC bridge and mitmproxy routing.

## Tables and protocol mechanics

- Treat `Resources/table/**/*.tsv` as authoritative table input. `AscNet.Table` generates typed row classes from those files; consume them at runtime with `TableReaderV2.Parse<T>()`. Never hand-edit source-generator output or other generated table rows—change the authoritative TSV or generator instead.
- Define protocol DTOs using the existing named-key `[MessagePackObject(true)]` pattern in `AscNet.Common/MsgPack`.
- Register request handlers with `[RequestPacketHandler("...Request")]`, deserialize the request DTO from the packet, and send the matching response with the request's `packet.Id`.
- Use `session.SendPush(...)` for server-initiated notifications. After state mutation, call the relevant persisted model's `Save()` method (for example, player, inventory, character, or stage as applicable).

## Build, run, and test

When `nix` is available on x86_64-linux, use `nix develop` in this repo for server builds, tests, and the Windows launcher. The flake has no shell for other systems, including aarch64-darwin; use the prerequisites below there. Do not wrap those commands in `nix shell`. `.envrc` loads that shell through direnv and does not pass `--accept-flake-config`. The shell is nixos-unstable and provides the .NET 8 SDK, Python 3, mitmproxy, MongoDB, Rust 1.92, and the MinGW linker for `x86_64-pc-windows-gnu`.

Without Nix, the prerequisites are the .NET 8 SDK, MongoDB at `127.0.0.1:27017` (or `mongod` for the runner), Python 3.10+, and mitmproxy/mitmdump for bridge mode.

The launcher is a Windows program. `nix build` produces `result/AscNetLauncher.zip` (the seven-file archive the updater accepts). `nix build .#ascnet-launcher` produces `result/bin/ascnet-launcher.exe`. There is no Linux launcher build. From the dev shell, pass the Windows target explicitly. The shell does not set `CARGO_BUILD_TARGET`.

On Apple Silicon the launcher also builds natively: `cargo test --manifest-path AscNet.Launcher/Cargo.toml --offline`, and `AscNet.Launcher/packaging/macos/package.sh` makes `AscNet Launcher.app` and `AscNetLauncher-macOS.zip` (see `AscNet.Launcher/docs/macos-port.md`, `Docs/development.md`).

The zip's `background.bmp`, `background.mp4`, and `background.wav` are the only files this tree cannot generate. `AscNet.Launcher/media.json` pins them (media release tag + SHA-256 per file) and both `flake.nix` and the release workflow read it; the zip build is `nix build --impure` (only `ASCNET_ZIP_LICENSE` needs impure). `nix develop` stays pure. The executable, `launcher.json`, `setup-local.ps1`, and `supported-client.json` come from this tree.

Those three files come from the client's login screen. `python3 Scripts/extract_launcher_background.py --install <game dir> --out <dir> all` rebuilds them from an installed client: the `UiLoginSpineAnimPath` Spine rigs rendered in headless Chrome and encoded to H.264 (`background.mp4`, loop = the rigs' `idle` length; **no B-frames**: `encode.swift` sets `AVVideoAllowFrameReorderingKey = false`, because the launcher decodes in pure Rust with OpenH264, which cannot reorder frames and makes `media::Video::start` reject such a file with a clear error. Check with `ffprobe -show_streams` that `has_b_frames=0`; a different encoder needs the equivalent, e.g. x264 `-bf 0`), frame 0 as `background.bmp`, and the UiLogin `XPlayMusic` BGM cue decoded to a 48 kHz PCM16 stereo WAV with the HCA loop as a `smpl` chunk (`background.wav`). Needs UnityPy (shared vendor dir), `vgmstream-cli`, node, swift and Pillow. The launcher plays them with `src/media/` (`mp4` demuxer + `openh264` built from source for the video, `cpal` for the WAV `smpl` loop; no Media Foundation or AVFoundation), so the same files serve Windows, Wine and macOS. Tests that need the real files read `.runtime/launcher-media/` (or `ASCNET_LAUNCHER_MEDIA`) and skip when it is absent. To ship new media, replace the three files in a new `AscNetLauncher.zip` GitHub release (flake takes them from the latest published zip); the script publishes nothing.

```bash
cargo build --manifest-path AscNet.Launcher/Cargo.toml --target x86_64-pc-windows-gnu --release
cargo build --manifest-path AscNet.Patch/Cargo.toml --target x86_64-pc-windows-gnu --release
```

```bash
# Run the server after MongoDB is available
dotnet run --project AscNet/AscNet.csproj -- --urls http://127.0.0.1:8080

# Build the main projects
dotnet build AscNet.Common/AscNet.Common.csproj
dotnet build AscNet.GameServer/AscNet.GameServer.csproj
dotnet build AscNet.SDKServer/AscNet.SDKServer.csproj
dotnet build AscNet.Test/AscNet.Test.csproj
dotnet build AscNet/AscNet.csproj

# Run the compatibility harness
dotnet run --project AscNet.Test/AscNet.Test.csproj

# List bridge options or run with a managed local MongoDB
python3 run_steam.py --help
python3 run_steam.py --with-mongo

# Run Python bridge/proxy tests after Python changes
python3 -m unittest test_run_steam.py test_proxy.py
```

Focused harness switches are defined in `AscNet.Test/Program.cs`; `Docs/development.md` contains examples only. Prefer the narrow `--...-only` switch covering the changed behavior, then run the full harness when warranted.

## Change discipline

- Comment sparingly: only where the why isn't obvious from the code, in a line or two. Evidence, history and policy detail go in the commit message or `Docs/`.
- Put game TCP behavior in `AscNet.GameServer/`, HTTP-facing behavior in `AscNet.SDKServer/`, and shared schemas/state/database concerns in `AscNet.Common/`; follow the existing module near the behavior being changed.
- When a change affects an item id — what the bag does with it, what spends it, its stack cap, a gift subtype, a shop consume, a mode currency, or the name the player sees — update `Docs/items.md` in the same change. Use the player-facing name when it differs from `Item.tsv`. Item 105 is Simulation Score; item 62738 is not that score.
- Each construct has their own precious affection gift. Precious Gift Box 40693 includes every quality-5 `FavorGift` that is also a `CharacterTrustItem` row. On each client patch, account for every new gift id in the 40693 row and the Gifts table in `Docs/items.md`, in `Docs/closed.md`, and in the expected pool in `AscNet.Test/Program.AutoUseGift.cs`. The current ids are 40601–40646, and that range does not stay valid just because it is contiguous. Quality 6 gifts 40800–40811 are not this box. Normal and Fine boxes stay the shared gifts 40681–40684.
- Surfaces left closed because a drop table, pity law, shop catalog, or mode table is missing are listed in `Docs/closed.md`. A `Reward.tsv` row that only shares an id is not that surface's contents. Do not invent members or rates the client does not describe. A labelled AscNet policy may open a pack when the item text already names the grant: printed chances stay as printed, and a tier with no published rates is an equal chance among the members that text describes. Put that policy in a TSV and record it in `Docs/closed.md`.
- Keep nullable-reference handling compatible with the .NET 8 runtime projects, which enable nullable references and implicit usings; do not assume the legacy parser shares their framework or project conventions.
- For protocol changes, test observable request/state-to-response behavior rather than implementation details. Include distinct-input coverage for any derived fields.
- Do not commit packet captures of any kind. Also do not commit `.runtime/`, MongoDB files, proxy flow logs, `bin/`, `obj/`, client binaries, runtime logs, or captured credentials.
- `launch-pgr-ascnet.sh` contains workstation-specific macOS/CrossOver paths; treat it as an example, not a portable default.

## Client dump and native research
An authoritative client source of the 4.9 update (4.9.1 EN, extracted from the installed client) is available at /PGR-native-research/PGR_DATA/en-4.9/ (`lua/`, `bytes/`). The 4.8 update (4.8.10 EN and CN live) remains at /PGR-native-research/PGR_DATA/en/ and /cn/; use /cn/ if it has data /en/ lacks. Additional tooling is available in the root directory /PGR-native-research.

## Agent skills
Task-specific procedures live in `.claude/skills/<name>/SKILL.md`; the index is `.claude/skills/README.md`. Read the matching skill before starting: `ascnet-handler-checklist` (implementing or fixing a request handler and its test), `ascnet-player-report-triage` (player bug reports), `ascnet-differential-full-harness` (full-suite regression check with `--keep-going`), `ascnet-parallel-agent-work` (several agents on one checkout), `pgr-packet-contract-reconstruction` (rebuilding a flow from client Lua and captures), `ascnet-installed-client-upgrade` (moving to a new client version), `pgr-lua-mods` (client mods and live probes via `Scripts/pgr.py`), plus the BigWorld, benchmark and Lua-replay skills listed in the index.

# Agent responses
Keep your responses brief, terse  
