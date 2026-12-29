# PGR client mods

Pure Lua/table overrides loaded through PGR's own external loaders: no injected native code or `matrix.ab` changes. The client needs remote-config `Debug = 1`; turn on **Client mods (game debug mode)** under **SETTINGS → CLIENT MODS** and restart the server and game. The server defaults remain off. Debug enables extra client checks and is intended for local research, not normal play.

## Launcher workflow

Setup retains a source checkout under the launcher's local runtime root. **SETTINGS → CLIENT MODS** reads `<local runtime root>/checkout/Mods` directly, not a copied build snapshot. Setup refreshes that checkout even when it can reuse cached server binaries. Repository `Mods/` is the source of truth; no mods are embedded in the launcher executable.

Close the game before changing installed overrides. Turn on **Client mods (game debug mode)**, then switch each mod ON in its own row. Switch changes save and apply immediately—there is no Apply button. Restart the server and game afterward. Applying builds overrides from the selected client's shipped modules and installs them under that client's persistent data directory. If a shipped-module diff does not match the installed client, the whole affected mod is skipped with a compatibility reason; other compatible selected mods can still apply. A switch that is ON is not evidence that a skipped mod was installed. Errors appear in the status and activity log. The master switch must also be enabled for the client to load overrides; it does not enable the Proxima inspector.

The installed-file manifest is `Lua/Matrix/.ascnet-mods.json`, containing paths relative to the persistent data directory. Removal touches only tracked mod outputs, not unrelated Lua/table files. Existing untracked overrides are never overwritten: an output collision stops application rather than backing up or replacing the user's file. See [player diagnostics](../AscNet.Launcher/docs/player-diagnostics.md) for reporting apply errors.

Setup and Play reapply the saved master switch and mod selections before starting the server. **Restore** removes only tracked overrides and sets server Debug off; it retains the saved mod preferences, so the next Play reapplies them.

The target is resolved from the selected client's `PGR_Data/app.info` company/product values and Windows' LocalLow known folder, including folder redirection; it is not hardcoded to the EN `kurogame/PGR` directory. On macOS the LocalLow folder is `drive_c/users/<wine user>/AppData/LocalLow` inside the active CrossOver bottle or adopted prefix; the Wine user is found per prefix (the single non-`Public` profile folder, else `user.reg`), never assumed.

## Included mods

`core/` is installed whenever client mods are installed (the launcher never shows a switch for it; the research builder always installs it). It has `"core": true` in `mod.json` and provides:

- `XAscNet/XAscNetSubMenu`: the only code that wraps `XUiConfigs.GetSystemSubMenuList`, `XDataCenter.NoticeManager.GetMainUiSubMenu` (7.0+ `XUiMainSubMenuList`), `XDataCenter.InitDependency`, and `XFunctionManager.SkipInterface`. Mods add main-screen second-menu entries with `XAscNetSubMenu.Add{ key, skipId, title, subtitle, icon, open }`; re-adding a key replaces it, and the wraps survive hot reload and relog. Entries are appended in Lua after the game's time filter (a table row would be hidden without an open server-sent TimeId) with the full `UiMainSubMenu` row shape (`SubMenuType = System`, list columns are empty tables), and a skip ID that must not exist in the shipped `SkipFunctional.tab` (4.8: highest 11080106). IDs in use: `990001` GM Menu, `990002` Mod List, `990003` AscNet Menu, `990004` Arena Forge, `990005` Language.
- `XAscNet/XAscNetPanel`: the runtime-built UGUI overlay panel (`XAscNetPanel.New{...}`), shared by the GM menu, the Mod List and the AscNet Menu. Esc or Close hides it.
- `XAscNet/XAscNetModList`: the **Mod List** entry in the main screen's second menu. It lists each installed mod (name, description, `[core]` marker, module and table counts, modules) with a **Reload** button that calls `XHotReload.Reload` for each of the mod's modules that is already loaded. At game start it also requires every installed module named `XAscNet/<Name>Boot` (from the generated catalog): that is how a mod without a hook into a shipped manager (the AscNet Menu) registers its second-menu entry and hotkey. A failing boot module is logged and skipped.
- `XManager/XLoginManager.diff`: appends a guarded `require` of `XAscNet/XAscNetModList`, so the entry exists before the main screen builds its grid.

Both builders also write `Lua/Matrix/XAscNet/XAscNetModCatalog.lua`, the generated list of installed mods (id, name, description, `core`, installed `modules` and `tables`; core first, then by id) that the Mod List reads. It is tracked in the manifest and removed with the other outputs; do not edit it.

`gm-menu/` revives the built-in `XManager/XGmTestManager` menu. A Lua UGUI panel (`XAscNet/XAscNetGmPanel`, built on core's panel) replaces the stripped C# panel, with English labels in `XAscNet/XAscNetGmLabels`. **Ctrl+Shift+D** toggles it; menus are built on first open. The main screen's second menu also has **GM Menu** (registered through `XAscNetSubMenu`). The extra **AscNet** submenu hot-reloads a module by name.

Commands needing stripped C# debug APIs or unsupported server GM requests report errors in the panel; installing the menu does not implement those commands.

`ascnet-menu/` is the player-facing **AscNet Menu**: forms and buttons for AscNet's server chat commands, independent of `gm-menu` (works with or without it; `990003`, hotkey **Ctrl+Shift+M**, second-menu entry **AscNet Menu**). It is a screen in the game's own style: `XAscNetMenu` registers `UiAscNetMenu` at run time (`XUiManager.Register`) on the client's Settings prefab (`UiSet.prefab`) and repurposes its parts, so it has the Settings left tab rail (one tab per command group: Items & currency, Characters & equipment, Progress & unlocks, Game modes, Tools), its Back/Main buttons and open animation; the selected tab shows one black-headed card per command with a row per sub-action (name, fields, **Run**), built from the Settings component prefabs (header, scroll view, the graphics panel's dropdown for choices, the number dialog's input field, the Save button art for every Run button). Running an action sends the existing chat command (`/item add 1 100`, ...) through `XDataCenter.ChatManager.SendChat` on the World channel, exactly like typing it, so the server's validation, permissions and replies are unchanged; the server's reply (a chat message from "System - Lucia") is shown as the game's toast and in a three-line reply log under the cards. Destructive actions (clear/reset, level, stage all, War Zone/PPC resets, install-wide `/warzone dmg`) are labelled **Run...** and first open the game's own confirm dialog with the warning and the exact line. Text is in English, Traditional Chinese, Korean, Japanese and Simplified Chinese, picked from the client language (`XOverseaManager`), English otherwise.

- `XAscNet/XAscNetMenuSpec`: the single command spec (JSON in a Lua long string): groups, commands, sub-actions, fields (kind number/text/choice, the server's regex, choices, optional), how the fields join into the chat line, confirm warnings and all texts. The cards are generated from it.
- `XAscNet/XAscNetMenuCmd` builds and validates the line, sends it and catches the reply; `XAscNetMenu` builds the screen; `XAscNetMenuBoot` is the boot entry.
- Keep the spec in sync with the server: `AscNet.Test` `--gm-panel-spec-only` fails when a command, sub-action, argument name/position/pattern/optionality no longer matches `AscNet.GameServer/Commands`, when a line the menu builds is rejected by the server's validation, when a text is missing in a language, or when a player-facing command is neither in the spec nor on the test's skip list (`GmPanelSkippedCommands`, currently `/wz`, an alias of `/warzone`). The full suite runs it too.
- `XAscNet/XAscNetMenuLookup`: the id search. An id field with a `lookup` kind in the spec (or `lookupBy`, the kind taken from a sibling choice field: `/unlock`) filters by case-insensitive substring of the localized name as you type and lists up to 8 matches (name, `#id`, type or owner hint) under the row; picking one fills the field with the plain id, so the line sent is unchanged (typing an id still works). Each kind's list is built on first use after the menu opens (`Lookup.Reset()`), not per keystroke. Names come from the client's own tables and getters, so they follow the game language on every region. Fields that take a skill/pool/area number stay plain (listed in the test's `GmPanelPlainIdFields`).

  | Kind | Fields | Name source (4.9 Lua) |
  | --- | --- | --- |
  | `item` | `/item` target | `XItemConfigs.GetItemTemplates()` (`Share/Item/Item.tab`), `Name` |
  | `equip` | `/equip add` template | `XMVCA.XEquip:GetConfigEquip()` (`Share/Equip/Equip.tab`) `Name`; `Site == 0` is a weapon, else a memory (hint adds `XMVCA.XEquip:GetSuitName(SuitId)`) |
  | `equip-suit` | `/equip overrunsuit` suit | `XMVCA.XEquip:GetConfigEquipSuit()` (`Share/Equip/EquipSuit.tab`), `Name` |
  | `owned-equip` | `/equip` record ids | `XMVCA.XEquip:GetEquipDic()` (`XEquip`: `Id`, `TemplateId`, `Level`, `CharacterId`) with the template's name; the wearer's name is searchable too |
  | `character` | `/character add`, `/coating unlock` | `XMVCA.XCharacter:GetCharacterTemplates()`, name `GetCharacterFullNameStr` (`Share/Character/Character.tab` `Name`/`TradeName`); lists only characters the client can show |
  | `owned-character` | `/character max\|maxgear\|set\|setskill`, equip resonance character | `XMVCA.XCharacter:GetOwnCharacterList()` with the same names, plus level |
  | `cub` | `/cub add` template | `XPartnerConfigs.GetPartnerTemplateCfg()` (`Share/Partner/Partner.tab`), `Name` |
  | `owned-cub` | `/cub` record ids | `XDataCenter.PartnerManager.GetPartnerOverviewDataList(nil, nil, false)` entities: `Id`, `GetName()`, `Level`, `CharacterId` (carrier) |
  | `stage` | `/stage clear` | `XMVCA.XFuben:GetStageCfgs()` (`Share/Fuben/Stage.tab`), `Name` |
  | `medal` | `/unlock` kind medal | `XMedalConfigs.GetMeadalConfigs()` (`Share/Medal/Medal.tab`), `Name` |
  | `nameplate` | `/unlock` kind nameplate | `Share/Nameplate/Nameplate.tab` rows read with `XTableManager.ReadByIntKey`, name from `XMedalConfigs.GetNameplateName(id)` (content map) |
  | `emoji` | `/unlock` kind emoji | `Share/Chat/Emoji.tab` read with `XTableManager.ReadByIntKey` (`XChatConfigs` keeps no list getter), `Name` |
  | `title` | `/unlock` kind title | `XMedalConfigs.GetScoreTitlesConfigs()` (`Share/ScoreTitle/ScoreTitle.tab`), `Name` |
  | `chatboard` | `/unlock` kind chatboard | `XChatConfigs.GetChatBoardCfg()` (`Share/Chat/ChatBoard.tab`), `Name` |
  | `portrait` | `/unlock` kind portrait | `XHeadPortraitConfigs.GetHeadPortraitsCfg()` (`Share/HeadPortrait/HeadPortrait.tab`), `Name` |
  | `furniture` | `/unlock furniture` | `XFurnitureConfigs.GetAllFurnitures()` (`Share/Dormitory/Furniture/Furniture.tab`), `Name` |

  `/coating unlock` takes a character id (the server unlocks that character's coatings), so it uses `character`. The spec test fails on an unknown kind, a missing text, or an id argument (label ending in Id/Record/Template/Target) with neither a `lookup` nor a plain-list entry.

`language/` plays the game in another language, chosen in the second menu's **Language** entry (`990005`). It has two halves on one setting:

- **Official text** (`XAscNetRegionLang`): another region's own wording (EN, JP, KR, TW, CN), matched by table, id and column. It is optional data that the mod ships without; a change applies at the next start. It works best when loaded before the game's modules, which keep local copies of the text functions: `XMain.diff` does that on PC and `"early"` in `mod.json` on Android.
- **Machine translation** (`XAscNetAutoTranslate`): what is still in another language on screen goes to Google Cloud Translation (the default), DeepL or an OpenAI-compatible chat API (a local one such as Ollama works too), and the answers are appended to `<persistentDataPath>/cradle/auto-translate/<language>.txt` as `source=translation` lines that can be edited by hand. A free-form style and a custom language are possible with AI. Off until switched on. Numbers and the player's name are masked before anything is sent; chat, input fields and AscNet's own menus are skipped. Every service needs its own API key (a local AI does not); keys are stored unencrypted in the client's PlayerPrefs.

Build the official text one language at a time, then apply the mods again (`--help` lists skills and story scenes):

```sh
python3 Scripts/fetch_region_tables.py --region jp --out /path/jp
python3 Scripts/build_region_language.py --language jp --install /path/jp      # needs UnityPy
python3 Scripts/build_region_language.py --language cn --tables ../PGR_Data/ZH/bytes
```

On Android, add `--mod language-data` to write the data as a MOD of its own, copy that folder into Termux's `~/.local/share/infinite-loop/Mods` (for example `cp -r /sdcard/Download/language-data ~/.local/share/infinite-loop/Mods/`), then turn on both **Language** and **Language data** and tap **Apply Mods**.

The output, `XAscNet/Lang/`, is extracted game text and is ignored by git: do not commit it. Text in images and videos stays as it is. The screen (`XAscNetLanguageScreen`) is built from plain UGUI parts, without game prefabs. Tests: `Scripts/test_build_region_language.py`, `Scripts/test_auto_translate.py`.

## Authoring

Each direct child directory is a mod; its directory basename is its stable ID. `mod.json` supplies display metadata:

```json
{"name": "GM Menu", "description": "The game's own GM menu. Ctrl+Shift+D or the second menu."}
```

The launcher shows the description under the mod's switch; keep it to one line (about 60 characters).

- `<name>/<Module/Path>.lua`: a new module, copied unchanged.
- `<name>/<Module/Path>.diff`: a unified diff against the shipped module. The launcher requires exact context, with no fuzz or offset. Generate with `diff -u --label X.lua --label X.lua original modified`.
- `<name>/Table/<path>.tab`: a whole replacement table at the exact requested path; header row, tab-separated, CRLF. Keep EN text ASCII (the client decodes GBK). Tables are indexed at game start, so restart after changes.

Directories beginning with `_` are ignored. Set `"core": true` only for always-installed foundations (hidden from the launcher's switches, listed first in the Mod List). `"early"` names a module of the mod that the Android builder requires at the end of `XMain.lua`, before the game loads any module of its own; on PC use an `XMain.diff`. Two selected mods cannot own the same output; core owns `XManager/XLoginManager`. Do not commit extracted shipped originals here.

## Research tools

From the parent research root (the directory containing `AscNet/`):

```sh
python3 tools/pgr_lua_mods.py extract XManager/XGmTestManager
python3 tools/pgr_lua_mods.py build
python3 tools/pgr_lua_mods.py clean
```

The tools read this repository's `AscNet/Mods/`; extraction still writes to research `mods/_original/`, which is never installed. Research `mods/login-marker/` remains a separate example, not part of the launcher catalogue. The Python builder applies every mod in this directory, rather than the launcher's per-mod switches.

The research builder syntax-checks Lua with `$LUAC`, `luac5.3`/`luac5.4`, or Homebrew `lua@5.4`; if unavailable it warns and skips that check. Lua 5.5 is unsuitable because it rejects valid shipped 5.3 code. Its default target is the Sikarugir Steam-AscNet prefix's `AppData/LocalLow/kurogame/PGR/Lua/Matrix`; use `--game-dir /path/to/game --target /path/to/Lua/Matrix` for another install. It replaces only the previously tracked set after building successfully. Do not use the research installer and launcher against the same live game simultaneously.

## Hot reload and live probes

With Debug enabled, use the overlay Lua console or the GM menu's AscNet submenu:

```lua
XHotReload.Reload("XManager/XGmTestManager")
```

Reload copies new functions into loaded modules while preserving class identities. UI changes appear the next time the screen opens; stored direct function references keep the old body. A load error is logged and the old module stays. Table changes still require restart.

The parent research tool `tools/pgr.py` can run Lua and hot-reload through Proxima. It also requires `Client.ShowInspector` and the inspector open (tap the player-info like count five times):

```sh
python3 tools/pgr.py lua 'return XMain.IsDebug'
python3 tools/pgr.py lua -f probe.lua
python3 tools/pgr.py reload XManager/XGmTestManager
python3 tools/pgr.py watch
python3 tools/pgr.py cmd '?'
```

`watch` observes `AscNet/Mods/`, rebuilds with the research installer, and hot-reloads changed modules. Proxima uses `ws://<host>:7378/api` and password `HaruGames`; it listens on **all interfaces**, so enable it only on a trusted network. Game Lua failures appear in the latest `PGR/log/` log with tracebacks.
