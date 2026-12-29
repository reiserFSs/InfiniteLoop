# Database tool, export and import

The server carries its own database tool. It works the same on the PC and Android servers, because both run `AscNet.dll`.

## Archive format (`.ildb`)

A zip file:

- `collections/<name>.bson`: the collection's documents as raw BSON, one after another (the mongodump layout), sorted by `_id`.
- `manifest.json`, written last: `format` (`cradle-db-archive`), `version` (1), `createdUtc`, `database`, `platform`
  (`android`, `windows`, `macos`, `linux`), `reason`, and per collection its `count`, `bytes`, `sha256` and secondary
  index specifications (canonical Extended JSON).

`system.*`, the staging prefix `__import_` and this machine's tooling collections (`dbtool_access`, `dbtool_history`, `dbtool_presets`)
are never exported or replaced. Two exports of the same data have the same hashes.

## Import

`DatabaseArchive.ImportAsync` (`AscNet.Common/Database/Transfer/`):

1. Verifies the whole file without touching the database: manifest, names, sizes, counts, SHA-256 and each document's
   BSON. A newer format version is refused.
2. Exports the current database to the backup folder (`before-import`). The newest 20 automatic backups are kept;
   manual ones stay until deleted.
3. Loads every collection into `__import_<name>`, with its indexes. Only plain index options are taken from the file
   (`key`, `name`, `unique`, `sparse`, `partialFilterExpression`, text `weights`/languages); anything else, such as a TTL
   that would delete documents after the import, is dropped. Any failure drops the staging collections and leaves the
   database as it was.
4. Renames each staging collection over its target and drops collections the archive does not have. A failure here
   imports the backup back.

A damaged file (broken zip or deflate data, unreadable BSON, a manifest with missing parts) is always refused as
`invalid-archive` (400). Backups and uploads are created mode 600 on Unix, since they hold every player's save.

The backup folder is `<tool dir>/db-backups`. The tool dir is `ASCNET_DB_TOOL_DIR` (Android sets it to
`~/.local/share/infinite-loop/dbtool` in the guest, beside the database; the PC launcher sets it to
`<launcher local root>/data/dbtool` for every server it starts) or the user's local application data `AscNet`
folder.

## Command line

Each prints one JSON object. Exit codes: 0 done, 1 failed, 2 bad arguments, 3 not a valid archive, 4 server running.

```
dotnet AscNet.dll --db-export <file>
dotnet AscNet.dll --db-verify <file>
dotnet AscNet.dll --db-import <file> [--no-backup]
dotnet AscNet.dll --db-backup [reason]
dotnet AscNet.dll --db-list-backups
```

`--db-import` refuses while a live AscNet process on this machine serves the database.

## The editor (`/dbtool/`)

Served by the SDK server at `http://127.0.0.1:<http port>/dbtool/`. Off in public hosting mode. The API answers only:

- to loopback connections with a `127.0.0.1`/`localhost` Host header (no DNS rebinding);
- with `Authorization: Bearer <token>`. The token is new at every server start. It is written to
  `<tool dir>/dbtool-token` (line 1 token, line 2 HTTP port; mode 600) for the PC launcher and to the `dbtool_access`
  record for the Android launcher, which already signs in to MongoDB. The launcher opens `/dbtool/#t=<token>`.

PC launcher: while the local server runs, Home shows **Data management** next to Game files. It reads the token file
(only one written after it started that server, for that server's port; 64 lowercase hex characters), opens the
address in the default browser and logs only the outcome, never the address. The server deletes the file when it
stops cleanly. Code and tests: `AscNet.Launcher/src/dbtool.rs`.

No CORS headers are sent, and the page has a strict Content-Security-Policy.

Writes:

- run one at a time (a single server-side lock), so two requests never interleave their read and save, and nothing
  edits while an import or restore replaces the database;
- run only while no game session is connected; the game's listener refuses connections for the length of the write
  (`DbMaintenance`), since a live session would save its in-memory copy over the change. The listener adds a session
  first and then checks, so a connection that arrives as a write starts is either seen by the write or removed;
- keep each number's BSON type (an Int64 edited from 5 to 6 stays Int64), and cannot change `_id`;
- are journaled in `dbtool_history` (newest 500) and can be undone; an undo is refused if the document changed again.
  Everything one request journals shares a `group`: undoing any of its entries undoes them all together, or none of
  them (`changed-since`), so documents changed by one action never disagree. An undo of an undo redoes the action.
  Entries from before an import or restore are marked `foreign` and refused (`before-import`).

The raw document editor (`/api/doc`) sends the document's version with the load and must send it back with the save
(`changed-since` if it changed, for example because a game was played in between). A save the server's model could not
load is refused (`not-loadable`). An account's `password` and `token`, and a player's `token`, are never shown and cannot be set
(`secret-field`); a save keeps the stored ones.

Export and manual backup also wait for no game session and hold the game closed while they read, so every collection
comes from the same moment (`game-online` otherwise). Uploads may be up to 4 GiB (Kestrel's own ~28.6 MB body limit is
lifted for `/api/import`); a larger one is `too-large` (413).

After an import or restore through the editor the game stays closed until the server restarts, because the running
server's caches no longer match the database. A failure before any collection changed (a damaged file, a staging
error) does not need the restart.

### Page layout

The page is built for the phone launcher's WebView (360-412 px wide) and nothing else: one column, no hover, no wide
tables, no sideways scroll. Text is 16 px, touch targets are at least 48 px, and the one main action of a screen sits in
a bar at the bottom, where the thumb is.

- A bottom bar switches between Players, History, Backups and Settings. Everything else is a stack of screens with a
  back arrow; Android's back button walks the same stack (`history.pushState`), and closes an open sheet first.
- Players -> a player's hub (level, last login, then the sections 編集する (items, characters, equipment, mail),
  進み具合・見た目 (looks, stages, profile and currencies, modes and events), 暮らしと記録 (missions, dorm, teams,
  friends, research records, guild), そのほかの設定 (profile display, sign-ins, research pity, battle pass), 最近の変更
  (the player's last three changes, one line per write) and 詳しい操作 (All data, Delete account)). `player.js` owns
  that order: other screen files add rows to a slot with `App.hubAdd({ slot, order, title, rows })` and search entries
  with `App.searchAdd`, so the hub reads the same whichever file loads first. Each opens a searchable list; tapping a row opens a bottom sheet with a
  stepper or choice chips and one save button. Bulk actions ("everything to the maximum", "unlock all") are in the
  screen's menu and in the hub's "まとめて操作" list; each shows its preview first (see Bulk actions).
- Adding items: search by name or id, tap a result, pick a count (10 / 100 / 1,000 / up to the limit), then add it now
  or collect several and add them together.
- All data: the player's documents as a drill-down list (one level per screen, breadcrumbs, search). Changes collect
  as "unsaved" in the bottom bar until Save; number fields get a +/- button because phone number pads have none.
- Settings hold the server settings and "Look at the database directly" (every collection, JSON filter, a document as
  JSON in a full-screen sheet).
- Colours follow the launcher: it passes `&theme=dark|light|asc` after the token; without it the page follows the
  system light/dark setting. Icons are drawn inline as SVG; there are no game images and no web fonts.
- Files: `index.html`, `app.css`, `i18n.js` (Japanese and English strings, picked from the WebView's language),
  `app.js` (API, router, sheets, list parts), `player.js`, `extras.js` (mail, looks, stages, account deletion),
  `tree.js` (All data), `admin.js` (history, backups, settings, raw data).

### Player page

Opening a player shows profile (name, sign, level, honor level), currencies, bag, characters and equipment, with names
from the game's tables (`Resources/table/share`). Search for something to add by name or id. There are no icons.

| Route | Does |
| --- | --- |
| `GET /dbtool/api/catalog?kind=item\|character\|equip\|fashion` | id, name, type, quality (and max count for items) |
| `GET /dbtool/api/player?uid=` | the player's page; reading changes nothing |
| `POST /dbtool/api/player/profile` | `{uid, name?, sign?, level?, honorLevel?}` |
| `POST /dbtool/api/player/item` | `{uid, id, count}`: sets the count, capped at the item's max; returns the stored count |
| `POST /dbtool/api/player/item/remove` | `{uid, id}` |
| `POST /dbtool/api/player/character` | `{uid, id}`: adds through `Character.AddCharacter` |
| `POST /dbtool/api/player/character/set` | `{uid, id, level?, quality?, grade?}` |
| `POST /dbtool/api/player/equip` | `{uid, id}`: adds through `Character.AddEquip`; returns `equipId` |
| `POST /dbtool/api/player/equip/set` | `{uid, equipId, level?, breakthrough?}` |
| `POST /dbtool/api/player/equip/remove` | `{uid, equipId}`; worn equipment is refused |
| `POST /dbtool/api/player/character/max` | `{uid, id?}`: one character, or every owned one without `id`, to the table maximum |
| `POST /dbtool/api/player/character/all` | `{uid}`: every ownable character the player lacks, granted as a reward grants one |
| `POST /dbtool/api/player/equip/max` | `{uid, equipId?}`: one equipment, or all of it, to the highest breakthrough and level, weapon overrun, and awakening of the resonance slots it already has |
| `POST /dbtool/api/player/equip/all` | `{uid}`: one level-1 copy of every equipment template the player lacks |
| `POST /dbtool/api/player/item/all` | `{uid}`: every bag item up to the bulk target; higher balances stay; coatings unlock |
| `POST /dbtool/api/player/fashion` | `{uid, id}`: unlocks a character outfit (and its portrait), as a reward does |

These use the server's own helpers (`PlayerEditor` in `AscNet.Common/Database/Transfer/`), pass the same write gate as
raw edits, and are journaled with a note, so the history page can undo them. Lowering a count is not recorded as
spending. A weapon coating is not a bag item: a positive count unlocks its weapon outfit instead, and setting a count
of 0 is refused (`coating-item`). Adding a single character does not give the rewards a GM command would (gather
rewards, head portraits).

The build-up routes (`max`, `all`, `fashion`) run the same steps as the in-game `/character`, `/equip` and `/item`
commands (`AscNet.GameServer/Game/PlayerBuild.cs`) on the player's saved data through an unconnected session
(`OfflinePlayerBuild.cs`), so nothing is pushed to a client. Each journals every document it changed once, so the
history page undoes it document by document; a second run changes nothing. "Max" never changes worn gear (the
in-game `max ... gear` does); awakening groups each go to their own table maximum. Errors are `400` with a code the page
translates (`no-player`, `no-game-data`, `bad-item`, `bad-count`, `bad-level`, `already-owned`, `equipped`, ...).

### Adding items, mail and cosmetics

The Items, Mail and Looks screens (medals, nameplates, emojis, titles, chat boards, portraits and frames, furniture,
outfits) use these routes.

| Route | Does |
| --- | --- |
| `POST /dbtool/api/player/items/add` | `{uid, items: [{id, count}]}` (1-100 entries, count 1-999,999,999): each item is granted through the reward path, as a pick-up from a reward; per item the answer gives `before`, `after`, `max`, `clamped` and what it `became` |
| `GET /dbtool/api/player/mails?uid=` | the stored mails, newest first, with attachments |
| `POST /dbtool/api/player/mail` | `{uid, title, content?, sender?, days?, goods?: [{id, count}]}`: stores a mail as the game does; it arrives at the next login |
| `POST /dbtool/api/player/mail/delete` | `{uid, id}`; a notice the game restores at login (`is_forbid_delete`) is refused (`mail-protected`) |
| `GET /dbtool/api/cosmetics/catalog?kind=` | `medal`, `nameplate`, `emoji`, `title`, `chatboard`, `portrait`, `furniture` (outfits use `/catalog?kind=fashion`) |
| `GET /dbtool/api/player/cosmetics?uid=` | what the player owns of each kind, and what is in use |
| `POST /dbtool/api/player/cosmetic` | `{uid, kind, id \| all: true, count?}`: unlocks with the `/unlock` rules; furniture takes a count, outfits unlock as a reward does |
| `POST /dbtool/api/player/cosmetic/remove` | `{uid, kind, id}` |

- Adding goes through `RewardHandler` on an unconnected session (`OfflineGrants.cs`, next to `OfflinePlayerBuild.cs`):
  counts add to the balance and stop at the item's limit (the answer says when), a weapon coating unlocks its weapon
  outfit, and a hidden item with a drop handler becomes what it stands for. A batch is all or nothing. Only the player,
  character and bag documents a grant changed are saved, so each is journaled once and undoes from the history; rewards
  that write elsewhere (Big World or commander items) are not journaled.
- Mail attachments are items (up to the item's limit), characters, equipment and outfits (one each), checked with the
  same rule the mail box uses when the player collects (`MailModule.TryProjectReward`). Collecting still fails in the
  game if an item would pass its limit then.
- The unlock rules live in `AscNet.GameServer/Game/Cosmetics.cs`, shared with the in-game `/unlock` command, which
  behaves as before. Removing is refused for what is in use (current medal, nameplate, chat board, portrait or frame, a
  worn outfit: `in-use`), for a character's default outfit (`default-outfit`) and for furniture whose copies are all
  placed or locked; furniture removes one stored copy.
- All writes pass the same gate as the rest (no game connected, no restart pending) and are journaled with a note.

### Character screen and CUBs

Tapping a character on the player page opens its own screen (`#/p/<uid>/c/<id>`, `DbTool/character.js`): skills by
slot, awakening, what each liberation step opens, the weapon and six memory slots, outfit and weapon coating, and the
CUB the character takes. A gear slot opens the equipment piece screen (see the next section) for what is in that slot,
with "change" and "take off" added (`#/p/<uid>/c/<id>/s/<site>`). `#/p/<uid>/cubs` lists the player's CUBs; a CUB's sheet
has overclock (breakthrough) first, then level, quality and skill levels, and opens the CUB's worn skills.

| Route | Does |
| --- | --- |
| `GET /dbtool/api/character?uid=&id=` | the character screen: skill groups (options, skill in use, level, cap, locked or not), awakening, liberation steps, gear slots, outfits, CUB |
| `GET /dbtool/api/character/gear/candidates?uid=&id=&site=` | equipment the character can wear in that slot, with who wears it now |
| `GET /dbtool/api/equip/resonance?uid=&equipId=&slot=` | what that resonance slot can hold (stat pool, and skills of the bound character) |
| `GET /dbtool/api/equip/suits` | memory sets a weapon overrun can pick |
| `GET /dbtool/api/partners?uid=` / `GET /dbtool/api/partners/catalog` | the player's CUBs / every CUB that can be added |
| `POST /dbtool/api/character/skill` | `{uid, id, skillId, level}`: 1 to the cap (see below) |
| `POST /dbtool/api/character/skill/switch` | `{uid, id, skillId}`: the skill a group uses, through `CharacterSwitchSkillRequest`; the level stays |
| `POST /dbtool/api/character/skill/unlock` / `.../skill/max` | `{uid, id}`: opens every skill group the rank, liberation and level allow / does that and puts every open skill at its cap |
| `POST /dbtool/api/character/awaken` | `{uid, id, groupId, level}`: opens a group only when its condition is met; 1 to the group's maximum |
| `POST /dbtool/api/character/awaken/switch` / `.../awaken/max` | `{uid, id, skillId}` through `CharacterSwitchEnhanceSkillRequest` / `{uid, id}` |
| `POST /dbtool/api/character/gear` | `{uid, id, equipId}`: through `EquipPutOnRequest`; what was in that slot comes off, a weapon taken from another character gives them this one |
| `POST /dbtool/api/character/gear/off` | `{uid, equipId}`: through `EquipTakeOffRequest`; a weapon is refused |
| `POST /dbtool/api/character/fashion` / `.../weaponfashion` | `{uid, id, fashionId}` / `{uid, id, weaponFashionId}`: through the game's use requests; only what is unlocked and fits |
| `POST /dbtool/api/equip/progress` | `{uid, equipId, breakthrough?, level?}`: within the breakthrough table |
| `POST /dbtool/api/equip/resonance` | `{uid, equipId, slot, kind: attrib\|skill\|weaponskill\|clear, resonanceId?}` |
| `POST /dbtool/api/equip/overrun` / `.../overrun/suit` | `{uid, equipId, level}` / `{uid, equipId, suitId}` (weapons only) |
| `POST /dbtool/api/partner` | `{uid, templateId}`: adds a CUB as `/cub add` does |
| `POST /dbtool/api/partner/set` / `.../partner/skill` / `.../partner/max` | `{uid, partnerId, level?, breakthrough?, quality?}` / `{uid, partnerId, skillId, level}` / `{uid, partnerId}` |
| `POST /dbtool/api/partner/carry` | `{uid, partnerId, id}` (`id` 0 sends it back): through `PartnerCarryRequest`; the CUB the character had goes back |

- The rules are the in-game commands' rules, now kept in shared code: skill levels in `PlayerBuild.SetSkillLevel`
  (the in-game `/character ... skill`), equipment in `Game/EquipBuild.cs` (`/equip level`, `breakthrough`, `resonance`,
  `overrun`), CUBs in `Game/PartnerBuild.cs` (`/cub`). The commands answer as before.
- A skill's level in battle is its base level plus what memory resonance, weapon overrun (`UpSkillGroupLevel`) and
  Border Pact (`CharacterSkillPlus`) add, as the client's `GetCharSkillLevelMap` counts it. The ceiling for that total
  is `Character.SkillLevelCeiling`: 35 (`Character.SkillLevelLimit`), or the last row of `CharacterSkillLevelEffect`
  when the skill's table ends sooner (1, 2 or 3 for some skills). The base level's cap is that ceiling minus the
  bonuses (`Character.EditingSkillCap`, parts from `Character.SkillBonusParts`). The tool is not held to the upgrade
  table's last level (18 for most skills); the in-game commands (`Character.EffectiveSkillCap`) and normal upgrades are.
  `/character ... max`, `/account` and `/equip max` therefore lower a skill the tool took past 18. Breaking a rule is
  `400` with `not-allowed` and the rule's message (`err.skillLevel`).
- The character screen gets, per skill group, `ceiling` and `bonusResonance`, `bonusOverrun`, `bonusBorderPact`; the
  skill sheet shows the base level, each bonus, the total against the ceiling, and a stepper that stops at the cap.
- A bonus raised later is checked where it is added: a resonance or overrun that would push a skill past its ceiling
  is refused (`err.skillCap`). Border Pact comes from Uniframe data the tool does not own, so battle data is clamped
  instead: `FightModule.BuildBattleSkillPlus` (through `Character.ClampSkillPlus`) lowers the Border Pact levels sent
  to the client so base plus all bonuses stays at or under the ceiling, in pre-fight and the theatre and guild
  battle paths. Login keeps levels up to the effect table's maximum, so a level past 18 loads as saved.
- Swaps, take-off, outfit use and CUB carry run the game's own request handlers on the unconnected session
  (`Game/OfflineRequests.cs` reads their response code); a refusal is `not-allowed` with the game's code.
- Each change is journaled with a note, one entry per document it changed (usually the player and characters
  documents), so the history page undoes it. Writes pass the same gate as the rest (`game-online`, `restart-required`).
- The server's tables have no names for character or weapon skills, so the screen shows slot, place and skill id; CUB
  skills use the client's `PartnerSkillInfo` names.

### Equipment, hypertune, overclock and CUB skills

`#/p/<uid>/equips` lists every weapon and memory (`DbTool/gear.js`): search by name, id or wearer; weapons or memories;
a filter sheet (rarity, worn or not, by character, locked only, memories that can hypertune, not at max only). "Select"
turns the rows into checkboxes; the chosen pieces can be maxed, locked, unlocked, dismantled or deleted, each after a
confirmation. Tapping a piece opens `#/p/<uid>/e/<equipId>`: who wears it (change or take off), the lock, level and
breakthrough, resonance slots, hypertune slots with their effect, weapon overclock (overrun level, the memory set it
uses, the sets it has opened, removable when not in use) and the set bonus of a memory with how many pieces are worn.

| Route | Does |
| --- | --- |
| `GET /dbtool/api/gear?uid=` | every piece with kind, rarity, level, breakthrough, wearer, lock, saved-team use, resonance, hypertune and overrun counts |
| `GET /dbtool/api/gear/detail?uid=&equipId=` | one piece: hypertune slots, its set and bonuses, overrun sets, wearers to choose from |
| `POST /dbtool/api/gear/lock` | `{uid, ids, locked}`: through `EquipUpdateLockRequest` |
| `POST /dbtool/api/gear/max` | `{uid, ids}`: each piece as `/equip max` maxes one |
| `POST /dbtool/api/gear/dismantle` | `{uid, ids}`: through `EquipDecomposeRequest` (the game's materials come back) |
| `POST /dbtool/api/gear/remove` | `{uid, ids}`: deletes; worn, locked and saved-team pieces are refused |
| `POST /dbtool/api/gear/hypertune` | `{uid, equipId, slot, on}`: slot 1 or 2, with the game's rule (`EquipModule.CanAwakeEquipSlot`: resonance in the slot, highest level and breakthrough); no materials are taken |
| `POST /dbtool/api/gear/suit/remove` | `{uid, equipId, suitId}`: an opened overrun set; the chosen one is refused (`in-use`) |
| `GET /dbtool/api/partner/skills?uid=&partnerId=` | the CUB's main skill choices and support skills, with how many support slots its quality gives |
| `POST /dbtool/api/partner/main` / `.../partner/support` | `{uid, partnerId, skillId}` / `{uid, partnerId, skills}`: through `PartnerSkillWearRequest`, so the slot count and skill rules are the game's |
| `POST /dbtool/api/partner/lock` | `{uid, partnerId, locked}`: through `PartnerUpdateLockRequest` |

Batches take up to 500 ids, are checked before anything changes, and are journaled like the rest (one history entry,
undone document by document). Refusals are `400`/`409` with a code and the rule's message.

### Recommended gear

The character screen's gear section ends with "推奨装備を適用" (`#/p/<uid>/c/<cid>/recommend`), and the characters
list's menu has "全キャラに推奨装備を適用" (`#/p/<uid>/recommend`). Both show a preview first (pieces, resonances,
overclock, CUB and any skill-level adjustment), then apply everything in one history group, so the toast's undo takes
it all back (`DbTool/recommend.js`, `AscNet.GameServer/Game/RecommendedGear.cs`).

The recommendations come from `TeamRecommendCharacterTarget` and `TeamRecommendBaseCharacter`, the game's per-character
builds: weapon, six memories, weapon and memory resonances, overclock set and CUB. `EquipTarget`/`EquipRecommend` (the
equipment guide) only name a weapon and memory set, so they are not used. A character with several builds (for example
"For Advanced Player") uses the first unless another is picked in the preview; a character with none is listed and left
alone.

| Choice | Default | Other values |
| --- | --- | --- |
| A piece the player does not have (`add`) | added, like the add-item screen | `add=0`: slot skipped |
| A piece another character wears (`worn`) | `skip`: slot left as it is, counted in the preview | `move`: taken off the other character; `copy`: a new copy is added |
| Level, breakthrough of the worn pieces (`max`) | maxed | `max=0`: left |
| CUB (`cub`) | carried and maxed | `cub=0`: left |
| A resonance that would pass the skill-level cap (`skills`) | `fit`: the skill's base level is lowered so the effective level stays at the cap | `keep`: that resonance is skipped |

Pieces are worn through the same code as `EquipPutOnRequest`, resonances through the game's resonance rules and the
skill-level cap (see the skill section), the overclock set through `EquipBuild.ChooseOverrunSuit` and the CUB through
`PartnerCarryRequest`'s code. A second run finds nothing to change and adds nothing.

| Route | Does |
| --- | --- |
| `GET /dbtool/api/character/recommend?uid=&id=&targets=&add=&worn=&max=&cub=&skills=` | the plan, without writing: per character the build used, every slot's action, resonance, overclock and CUB steps, skill adjustments, and totals (changes, added, moved, skipped, without a recommendation). No `id` means every owned character |
| `POST /dbtool/api/character/recommend` | the same fields in the body; applies the plan through the write gate, one history entry (`X-DbTool-Group`) |

`targets` is `characterId:targetId,…`. Refusals: `bad-target` (malformed, or a build that is not the character's;
its message is shown in the page's language as `err.noRecommendation`), `bad-choice`, `bad-flag`, `bad-number`,
`not-owned`, and the usual `409` game-online and restart-required.

### Bulk actions (まとめて操作)

The player hub's first section has "まとめて操作" (`#/p/<uid>/bulk`): every bulk step in one list, grouped (build
everything, characters, equipment, CUBs, items, looks, progress), each with the number of changes it would make right now
("済み" when nothing is left). Tapping one opens its preview (`#/p/<uid>/bulk/<action>`): what changes, how many, the
first few names of each kind, and what is left out; "N 件を適用" applies it in one history group, so the toast's undo
(or one undo in the history) takes all of it back. The same preview opens from each screen's own menu (items, characters,
equipment, CUBs, looks and each look kind, stages, Border Pact), so there is one way to run a bulk step everywhere
(`DbTool/bulk.js`, `AscNet.GameServer/Game/BulkActions.cs`).

| Action | Does |
| --- | --- |
| `build.all` | every owned piece of equipment, CUB and character to the top, in that order, so skills reach the cap the maxed gear leaves |
| `characters.add` | every ownable character not owned, granted as a reward grants one |
| `characters.max` | level, breakthrough, grade, quality, trust and every skill (to its cap) of every owned character |
| `equipment.add` | one of each weapon and memory not owned, at level 1 |
| `equipment.max` | breakthrough, level, resonance and overrun of every owned piece; a skill a resonance would push past its cap has its base level lowered (listed) |
| `cubs.add` | one of each CUB the partner tables can make and the player lacks |
| `cubs.max` | level, overclock, quality and skills of every owned CUB; a CUB whose tables are incomplete is left (listed) |
| `items.fill` | every item up to the bulk target; higher balances stay; coatings unlock |
| `looks.<kind>` | `fashion`, `portrait`, `medal`, `nameplate`, `title`, `chatboard`, `emoji`: the `/unlock` rules (titles the server cannot award are left out and counted; nameplates go to the top tier of their group; outfits bring their portrait) |
| `looks.coating` | every weapon coating's weapon fashion (a timed one becomes permanent) |
| `looks.all` | every look kind above, plus coatings |
| `stages.all` | every ordinary stage (10000000-20000000) a passed three-star clear: missing records are added and records below three stars are raised, keeping their history (unlike `stage all`, nothing is replaced); hidden stages that clearing unlocks open |
| `awareness.clear` | every Border Pact chapter not cleared yet, as a finished challenge leaves it |

The preview runs the very step that applying runs, on a session whose saves are switched off (`DryRun`), so the list,
the preview and the change always agree. Each step only adds what is missing or raises what is below the top, so a
second run changes nothing. Furniture is not in the list: it is counted and placed, and the dormitory has one storage
limit, so it stays a per-piece add on the furniture screen. Mission rewards stay on the missions screen ("claim all" per
kind), which replays the game's reward handler. There is no bulk reset or remove: removal is per entry with its own
checks, and every bulk step is undone as one group.

| Route | Does |
| --- | --- |
| `GET /dbtool/api/bulk?uid=` | every action with its group and the number of changes it would make (`blocked` names why one cannot run, e.g. `no-game-data`) |
| `GET /dbtool/api/bulk/preview?uid=&action=` | the report, without writing: `changes`, `lines` (`kind`, `count`, first `samples`) and `notes` (what is left out) |
| `POST /dbtool/api/bulk` | `{uid, action}`: applies it through the write gate, one history entry (`X-DbTool-Group`), note `player <uid>: bulk <action>` |

Refusals: `bad-action`, `missing`, `no-game-data` (a player who never entered the game; for `stages.all`, no stage
records yet), and the usual `409` game-online and restart-required.

### History notes and refusal text in the page's language

Each history entry keeps its English note and, from now on, `note_kind` and `note_args` (`ToolText.Note` in
`AscNet.Common/Database/Transfer/ToolText.cs`). `GET /dbtool/api/history` adds `text: {kind, args, names}`; older entries
without the fields are classified from the note when read, and a note that matches nothing is shown as written. Refusals
add `detail: {kind, args, names}` (`ToolText.Error`). `DbTool/notes.js` turns both into Japanese or English, with names
looked up from the tables for character, item, outfit and equipment ids, and for missions, dorm rooms and other players (friends, requests). Specific notes are matched before the generic ones ("remove friend 5" is not a cosmetic removal). Reading the missions screen runs the game's own daily and weekly reset; it is journaled (任務の日付更新) only when a new period actually changed something. The in-game commands' messages are unchanged.
### Profile display, sign-ins, research pity and battle pass

The player hub's "More settings" section (`more.js`, `DbToolController.More.cs`, logic in
`AscNet.GameServer/Game/OfflinePlayerMore.cs`) edits game state that the game itself changes through one request handler,
with that handler's own checks, on the player's saved data through `OfflinePlayerBuild.Run` (journaled, undoable):

| Route | What it does | Same rule as |
|---|---|---|
| `GET /api/player/more?uid=` | Look (worn portrait/frame/medal/chat board, support character, birthday, gender, scene, interface coating, with the choices the player owns), sign-in states, pity rounds, battle pass | — |
| `POST /api/player/look` | Any of `headPortraitId`, `headFrameId`, `medalId` (0 = none), `chatBoardId` (0 = none), `assistCharacterId`, `birthdayMonth`/`birthdayDay`, `gender` (1-3), `backgroundId`, `mainUiSkinId` | `SetHeadPortrait`/`SetHeadFrame` (owned, right type, not expired), `ChangeAssistCharId` (owned), `ChangePlayerGender` (1-3; `ChangeGenderTime` and the first-setup reward are left alone), `SwitchRandomBackground` (owned scene), `ChangeMainUiSkin` |
| `POST /api/player/signin/reopen` `{id}` | Today's claim of a sign-in can be made again (`last_sign_in_time` = 0); claimed days and reward receipts stay, so the next claim is the next day | `SignInModule.HasSignedToday` |
| `POST /api/player/pity` `{id, misses?, lowerMisses?, guaranteed?}` | A drawn pool's pity counts; the rolled limit stays; `guaranteed` only where the pool can miss its target | `DrawServerRule` (`PityGroupId`, `LowerPity`, `TargetPercent`) |
| `POST /api/player/passport/level` `{level}` | Pass experience set to that level's `TotalExp` | `PassportModule.ResolveLevel` |
| `POST /api/player/passport/tier` `{id}` | A paid tier opened without its cost; its reward goes through the purchase's own receipt (`passport-tier:{season}:{tier}`) | `PassportBuyPassportRequest` |
| `POST /api/player/passport/reset` `{id}` | A tier's level rewards claimable again: `got_reward_list` and the `passport-reward:{season}:{tier}:*` receipts are cleared | `PassportRecvReward` |

The battle pass needs an open season that is the player's current one (`no-season` otherwise). Rewards are never replayed
by these edits. The hub also lists the player's last three changes from the history, and its search button
(`/p/:uid/search`) finds screens, owned items, characters and equipment by name or id.

### Modes and events

The hub's "Modes and events" entry (`content.js`, `DbToolController.Content.cs`, logic in
`AscNet.GameServer/Game/OfflineContent.cs`) gives War Zone, Phantom Pain Cage and Arena Forge their own screens. Each
write runs the in-game command's own step (`ArenaModule.*FromCommand`, `BossModule.*FromCommand`) on the saved data
through `OfflinePlayerBuild.Run`, after checking the input against the same lists the command offers; Pain Cage steps
also journal the stage document, which they can rewrite. Reads (`ArenaModule.ToolRead`, `BossModule.ToolRead`) show the
saved state without login reconciliation, so opening a screen saves nothing.

| Route | What it does | Same step as |
|---|---|---|
| `GET /api/player/content?uid=` | War Zone (tier, tiers at this level, zones with elements/type/active, fluctuation, points), Pain Cage (tier, tiers, attempts used today and limits, scores, Intensive Battle bosses/weaknesses and lock state, codex record count), Arena Forge personal bests, and the mode list | — |
| `POST /api/player/warzone/tier` `{id}` | Tier; this week's points and progress are cleared | `/warzone tier` |
| `POST /api/player/warzone/zone` `{id}` | Zone override (`0` = auto) | `/warzone zone` |
| `POST /api/player/warzone/fluctuation` `{level}` | Enemy level fluctuation, 0 (off) to 10× the base | `/warzone fluctuation` |
| `POST /api/player/warzone/reset` | First tier, progress cleared, zone auto, fluctuation off | `/warzone reset` |
| `POST /api/player/ppc/tier` `{id}` | Weekly tier and boss list | `/ppc tier` |
| `POST /api/player/ppc/attempts` `{count}` | Attempts used today (0 = all available) | `/ppc attempts` |
| `POST /api/player/ppc/codex/reset` | Codex (Current Threats, Ultimate Zone) bests cleared, stage scores restored | `/ppc codex reset` |
| `POST /api/player/ppc/intensive/boss` `{id}`, `.../weakness` `{id}`, `.../reset` | Intensive Battle selection | `/ppc intensive boss/weakness/reset` |
| `POST /api/player/forge/remove` `{code}` or `{all: true}` | Removes Arena Forge personal bests | — |

Writes answer `{changed, documents, message}`; `message` is the command's own report, if it gave one. Border Pact,
Norman Revival Plan, Clash Reflection, Overclock Simulation and Boss Inshot have their own screens (next section), and so
does DLC Relink (after it). Every
other mode the player document has a field for (the Theatre modes, Chapter 13
exploration, Dreamhouse Tycoon and the other events) is listed with whether it is stored, and opens "All data" at that
field; mode documents kept in other collections (Big World, rankings) are listed the same way. Their rules (TRPG targets
derived from stages, War Zone areas keeping separate bests, settlements and rewards) are server-owned and not replayed.

### Border Pact, Norman, Clash Reflection, Overclock Simulation and Boss Inshot

`modes.js`, `DbToolController.Modes.cs` and `AscNet.GameServer/Game/OfflineContentModes.cs` give these modes their own
screens under `/p/:uid/content/awareness|norman|clash|overclock|inshot`. `content.js` lists them under "own screens"
through `A.modeScreens` (mode key to sub-route), so the generic field row is no longer shown for them. Reads use
`OfflinePlayerBuild.Read` and save nothing. Writes go through the write gate (game online / restart required), are
journalled with one history group each, and wherever the game has a request for the step they run that request's own
handler on the saved data (`OfflineRequests.Call`), so the game's checks and side effects apply unchanged.

| Route | What it does | Refusals |
|---|---|---|
| `GET /api/player/modes?uid=` | Border Pact chapters (cleared, garrison, stage resets), Norman (period, endurance/power with caps, ore, groups and finished stages), Clash Reflection (period, run in progress, best times), Overclock Simulation (open activity, chapters, what each step allows), Boss Inshot (tutorial, bosses) | — |
| `POST /api/player/awareness/clear` `{chapter}` or `{all: true}` | Marks a chapter (or every chapter) cleared, as `AwarenessModule.ClearAll` does | `bad-chapter` |
| `POST /api/player/awareness/reset` `{chapter}` | Removes the chapter's challenge, chapter and team rows | `bad-chapter`, `unchanged` |
| `POST /api/player/awareness/garrison` `{chapter, character}` | Garrison (0 removes it); game handler `AwarenessSetCharacterRequest` | `not-cleared`, `garrison-taken`, game code |
| `POST /api/player/awareness/stage/reset` `{chapter, stage}` | Game handler `AwarenessResetStageRequest` | game code |
| `POST /api/player/stronghold/set` `{field: endurance\|power, value}` | Up to the cap for the current period: initial value plus the per-level rows of `StrongholdEndurance` / `StrongholdElectricEnerge`, or the current value if higher | `mode-not-started`, `bad-field`, `bad-number` |
| `POST /api/player/stronghold/reset` `{group, stage?}` | Game handlers `ResetStrongholdGroupRequest` / `ResetStrongholdStageRequest` | game code |
| `POST /api/player/transfinite/end` | Ends the run in progress the way giving up in the game does (score paid by the game handler) | `no-run`, `mode-closed` |
| `POST /api/player/transfinite/best/remove` `{group}` | Removes one best time | `unchanged` |
| `POST /api/player/tower/step` `{chapter, step: rollback\|record reset}` | Game handlers for rollback and chapter record reset | `mode-closed`, `not-allowed`, `bad-field` |
| `POST /api/player/inshot/teach` `{passed}` | Boss Inshot tutorial passed or not | `mode-not-started`, `unchanged` |

Daily settlements, mining, rewards, rankings and score projections are not replayed. Boss Inshot scores and rankings stay
in "All data" because the ranking projection is not rebuilt from them.

Left in "All data" on purpose: Character Tower (its stage progress is stage records, edited on the Stages screen; the
mode's own data is reward-claim receipts), Guild War personal data (only the list of popup actions already shown) and the
Big World mainline (a separate world-state collection that no game handler edits safely).
#### DLC Relink (Hyperlink Array)

`relink.js`, `DbToolController.Relink.cs` and `AscNet.GameServer/Game/OfflineRelink.cs` give the player document's
`dlc_relink` its own screen (`#/p/<uid>/content/relink`, with `/c/<id>`, `/items`, `/gear`, `/gear/add` and `/stages` under
it); the modes list opens it instead of "All data". Reads build the state the game builds at login (`EnsureState`) without
saving it. Writes go through the write gate, one history group each, with `relink.*` note kinds. Form switches, the
battle character, wearing and taking off gear and the talent reset run the game's own request handlers
(`OfflineRequests.Call`), so their checks (locked forms, conditions, slot type) are the game's. The other steps write
directly and keep what the game checks: table ranges, the talent tree's prerequisites and exclusions, and the point budget.
They never spend coins, give first-clear drops or touch the shared ranking entries.

| Route | What it does | Refusals |
|---|---|---|
| `GET /api/player/relink?uid=` | Characters (level, form, talent points, gear power, slots), Relink items, gear (trait level, extra traits, lock, disposal mark, wearer), chapters and stage records, final ranking, this week's drop boosts, tutorial | — |
| `GET /api/player/relink/character?uid=&id=` | One character's talent tree per form: every talent with level, maximum, state, prerequisite and per-level point cost | `bad-character` |
| `GET /api/relink/equips/catalog` | Every gear template with its type, quality and trait levels | — |
| `POST /api/player/relink/level` `{id, level}` / `.../level/max` `{id?}` | Level within `DlcRelinkCharacterLevel`; talent points become the sum of `TalentPoint` up to that level (the final-ranking legitimacy check's cap) | `bad-number`, `talents-over` (a form's talents use more than the level gives) |
| `POST /api/player/relink/style` `{id, style}` | `DlcRelinkSwitchStyleTypeRequest` | `not-allowed` + game code |
| `POST /api/player/relink/fight` `{id}` | `DlcRelinkSwitchBattleCharacterRequest` | `unchanged`, `not-allowed` |
| `POST /api/player/relink/talent` `{id, style, talent, level}` | 0 to `DlcRelinkTalentMaxLevel`; the prerequisite must be on, an exclusive talent off, and `UsePoint` of levels 1..level must fit; dependents are suspended or resumed as the game does; coin-cost levels are marked paid | `bad-talent`, `talent-pre`, `talent-exclusive`, `talent-points` |
| `POST /api/player/relink/talent/max` `{id?, style?}` | Raises talents along `DlcRelinkTalentTemplate` (the game's one-key order; tree order without one) as far as the points go | — |
| `POST /api/player/relink/talent/reset` `{id, style}` | `DlcRelinkOneKeyResetTalentRequest` | `unchanged` |
| `POST /api/player/relink/item` `{id, count}` / `.../items/fill` | 0 to `DlcRelinkItem.MaxCount` / every item to it (higher counts stay) | `bad-item`, `bad-count` |
| `POST /api/player/relink/equip/add` `{templateId, count?, level?}` | 1-100 copies made as composing makes one, trait at one of `MainFactorLevel` (the highest by default), no disposal mark; the bag stays within `EquipMaxNum` | `bad-equip`, `bad-count`, `bad-level`, `bag-full` |
| `POST /api/player/relink/equip/level` `{equipUid, level}` | The piece's own trait level, one of `MainFactorLevel`; power is recalculated | `bad-equip`, `bad-level` |
| `POST /api/player/relink/equip/max` `{uids}` or `{all: true}` | Every trait, own and absorbed, to the highest level of the template it came from | — |
| `POST /api/player/relink/equip/lock` `{uids, locked}` / `.../equip/discard` `{uids, on}` | As the game's lock and disposal mark (each clears the other) | `bad-equip` |
| `POST /api/player/relink/equip/remove` `{uids}` | Deletes; worn and locked gear is refused; presets forget the pieces | `equipped`, `locked` |
| `POST /api/player/relink/wear` `{id, slot, equipUid}` / `.../unwear` `{id, slot}` | `DlcRelinkWearEquipRequest` / `DlcRelinkUnwearEquipRequest` | `unchanged`, `not-allowed` |
| `POST /api/player/relink/stage` `{level, cleared}` / `.../stages/all` | First clear and one clear recorded, or the record removed / every chapter stage cleared | `bad-stage` |
| `POST /api/player/relink/ranking` `{rank}` or `{score}` | A rank sets the score to its `RankScore` unless the score is already in it; a score sets the rank it falls in (as settlement resolves it). A new rank brings its `ProtectNum`; the best rank reached never drops; the score stays within `FinalRankingScoreUpperLimit` | `missing`, `bad-rank`, `bad-number` |
| `POST /api/player/relink/weekly/reset`, `.../tutorial` `{finished}` | This week's drop-boost counts to 0; tutorial flag | — |
| `POST /api/player/relink/max` | Items filled, every character at the last level, every gear trait maxed, then every form's talents raised; one history group | — |

Left in "All data": equipment presets and auto-mark rules (the game's own screens set them), the emoji wheel, the pending
solo fight and the cached top teams. The shared `dlc_relink_final_ranking_entries` stay on the Data tab.

#### Story, theatre, event and minigame mode screens

`events.js`, `DbToolController.Events.cs` and `AscNet.GameServer/Game/OfflineModes.cs` give 30 more modes a screen of their
own (`#/p/<uid>/content/m/<mode>`); the mode list shows them under "own screens", and the rest keep the "All data" link.
Each mode is a list of the fields of its saved state a player can sensibly change, with names from its tables:

| Kind | Shown as | Write |
|---|---|---|
| `num` | a number with its range | `POST /api/player/mode/set {uid, mode, field, value}` |
| `flag` | yes/no, tap to switch | same |
| `ids` | "n / all", a checklist sheet (all/none, search) | same, `value` is the whole set; every id must be in the table |
| `map`, `records` | a list screen; each entry opens a sheet (numbers, yes/no, id sets) | `POST /api/player/mode/entry {uid, mode, field, id, values}` or `{..., remove: true}`; a new entry's id must be in the table, and lists without a table can only be edited |
| `count` | read only | — |

`GET /api/player/mode?uid=&mode=` returns the fields with their values, ranges and table choices. `POST /api/player/mode/reset
{uid, mode}` gives the mode the state of a player who never played; it is offered only for modes without run, receipt or
reward-claim counters (Chapter 13 maze, Cerberus Game, Dreamscape Disequilibrium, Munchy Pixels, Time Trace, Course, Trial,
Explore, Assign, Bfrt, Block puzzle, Whack-a-mole, Minesweeper, Dye Merge, 4.7 concert pre-heating, Rapid Pursuit), because
restarting those counters would let later runs reuse claim keys the inventory already holds.

What is covered: Theatre (best score, coins, cleared chapters), Theatre 3 (pass exp, cleared chapters, unlocked
difficulties), Theatre 4 (pass exp, tech points, best score, techs), Theatre 5 (PvP results), Theatre 6 (stage and
difficulty clear counts, which the game reads as unlock conditions), Bianca Theatre (best score, completions, exp,
chapters, difficulties), Chapter 13 (endurance up to the game's maximum, memoirs; targets are shown but not changed,
because the server derives them from cleared stages), the maze cards, shop and boss (damage, attempts, phase rewards),
Cerberus Game (story points, which are saved apart from stage records, and existing stage records), Operation Guardians
(action counters), Dreamhouse Tycoon (floor, event gold and items, which are activity state and not the bag), and the
stage/score/claim records of the other events and minigames. Run state (current runs, fights, pending mutations, request
receipts, seeds, boards) is never shown or written, so an edit cannot leave a run the server cannot resume. Lotto and
Theatre 4/5 run data stay in "All data". Every write goes through the write gate, is journaled (`mode.set`, `mode.entry`,
`mode.entryRemove`, `mode.reset` note kinds) and can be undone.

### Stages, account deletion and server settings

The Stages and Delete account screens and Settings use these routes.

| Route | Does |
| --- | --- |
| `GET /dbtool/api/player/stages?uid=` | the player's stage records by chapter (story and side stories, per difficulty), names from the tables; records outside the chapters listed apart |
| `GET /dbtool/api/stages/search?q=` | stages by name or id |
| `POST /dbtool/api/player/stage` | `{uid, id, cleared, stars?}`: `cleared: true` writes a clear (3 stars unless `stars` 0-3 is given, an existing record keeps its counts); `false` removes the record |
| `POST /dbtool/api/player/stages/chapter` | `{uid, chapter}` (`main:<id>` / `extra:<id>`): every stage of the chapter cleared with 3 stars |
| `POST /dbtool/api/player/stages/all` | `{uid}`: the in-game `stage all` (replaces every record; the page uses the bulk `stages.all`, which keeps records) |
| `POST /dbtool/api/accounts/delete` | `{uid, confirm}`: `confirm` must be the account's user name |
| `GET`/`POST /dbtool/api/settings` | `VerboseLevel`, `SkipCommonGuides`, `SaveClientLogs` |

- Stage writes share `StageClears` (`AscNet.GameServer/Handlers/`) with the in-game `stage` command. Only completion
  records and the hidden-stage unlocks that clearing grants change; rewards, treasures, chapter star rewards and activity
  state are not replayed. A player who has never entered the game has no stage document and none is created.
- Account deletion follows the Android launcher's (`PlayerAccounts.java`): it is refused for the account the phone plays
  with and for a player in a guild (leave it in the game first), then takes a whole-database backup (`before-delete-account`),
  marks the account `deletion_pending`, removes everything keyed by the uid and other players' friend, gift and dorm
  mentions of it. The history records the deletion and the backup's name; it is undone by restoring that backup, not
  from the history (`use-backup`). There is no password reset.
- Settings change the server's `Configs/config.json` (and, under the PC launcher, its persistent copy named by
  `ASCNET_PERSISTENT_CONFIG`, which the launcher installs over the server's before each start). Only the three keys
  above are accepted; network, database, hosting and `Client.Debug` (the launcher's mod switch) are refused with
  `setting-not-editable`. Every copy is read before any is written, every other key is kept (comments are not), files
  are replaced atomically, and a broken file is reported (`bad-config`) rather than overwritten. The server reads its
  settings at start, so a change applies after a restart. This is a file, not the database, so it is not in the history.

### Missions, dormitory, teams, friends, research records and guild

The hub's "暮らしと記録" (Daily life and records) section (`rest.js`, `DbToolController.Rest.cs`, logic in
`AscNet.GameServer/Game/OfflinePlayerRest.cs`) has six screens: 任務, 寮, 編成, フレンド, 研究の記録 and 指揮局.
Every write passes through the same gate as other player writes (409 `game-online` / `restart-required`). Each one runs
through `OfflinePlayerBuild.Run`, so it is journaled and can be undone from the history. Where the game has a request
handler, the write runs that handler offline (`OfflineRequests.Call`), so the game's own checks and side effects apply.
Names come from the tables.

| Route | Does | Same rule as |
|---|---|---|
| `GET /api/player/missions?uid&kind&filter&q` | Current missions of one kind (`daily`, `weekly`, `achievement`, `story`, `dorm`, `other`), with state (active / waiting / claimed), progress and waiting counts per kind, plus daily and weekly activeness. It runs inside the write gate because loading applies the game's daily and weekly resets, which save | `TaskModule.BuildTaskData` |
| `POST /api/player/missions/claim` `{id}` / `claim-all` `{kind}` | Claim with rewards | `FinishTaskRequest` |
| `POST /api/player/missions/achieve` `{id}` | Progress counters raised to the goal and the mission re-checked; `derived` when its state comes from other data and a counter cannot achieve it | task condition evaluation |
| `POST /api/player/missions/mark-claimed` / `unclaim` `{id}` | Marked claimed without rewards / made claimable again, so the next claim pays again (the reward receipt is cleared). Story missions keep their claims with the stage records, as the game does; the stage document is journaled with the rest | the claim's own receipt key (`TaskModule.TaskClaimKeyFor`) |
| `POST /api/player/activeness` `{type, value}`, `/claim` `{type}`, `/reset` `{type}` | Daily (1) or weekly (2) activeness points, claim every reachable milestone, make claimed milestones claimable again | `GetActivenessRewardRequest` |
| `GET /api/player/dorm` | Rooms (open or not, furniture count), every owned character with room, mood and vitality | — |
| `POST /api/player/dorm/room` `{id}` | A room opened without spending its cost (the cost is granted then spent by the game's handler) | `ActiveDormItemRequest` |
| `POST /api/player/dorm/rename` `{id, name}` | Room name, length from `DormReNameLen` | `DormRenameRequest` |
| `POST /api/player/dorm/place` `{characterId, roomId}` | Character moved into a room (0 = out) | `DormPutCharacter` / `DormRemoveCharacter` |
| `POST /api/player/dorm/character` `{characterId?, mood?, vitality?}` | Mood and vitality 0-100 (stored ×100); no `characterId` means every character. Recovery up to now is settled first | `DormModule.SettleRecovery` |
| `GET /api/player/teams`, `POST /api/player/team` `{id, members[3], captainPos, firstFightPos, name?}`, `POST /api/player/team/prefab/delete` `{id}` | Teams and saved presets; a team takes owned, distinct characters with the leader and first-in positions filled | `TeamSetTeamRequest`, `TeamPrefabDelRequest` |
| `GET /api/player/social` | Friends with remarks, requests both ways, blocked players | — |
| `POST /api/player/friend/remove` / `remark` / `unblock` / `answer` `{accept}` / `apply` `{id}` | The other player's document is journaled too, so undo restores both sides | the `SocialModule` handlers |
| `GET /api/player/draws` | Research groups with their latest 30 records (named) and per-pool counts | — |
| `POST /api/player/draws/clear` `{id}` (group) / `today` `{id}` (pool) | Record list cleared (pity is on the "More settings" screen) / today's count reset; the total stays | — |
| `GET /api/player/guild`, `POST /api/player/guild/cooldown` | The player's guild, rank and join wait; clears the wait to join again (`no-cooldown` when there is none) | — |

These stay in "All data", because the editor cannot set them correctly here:
- Furniture placement and room layouts: positions depend on the dorm scene.
- Dorm quests, the terminal, pending dorm rewards and the work list: their states hang off timers and event data that
  have no request handler to reuse.
- Free research tickets: they are bag items, edited under Items.
- Guild documents: they are shared by every member, so the screen shows only the player's own part.
- Event and activity progress: it has its own screens.

### Conveniences: one player's file, item sets, automatic backup, undo from the toast

| Route | Does |
| --- | --- |
| `GET /dbtool/api/player/export?uid=` | one player's file (`.ilplayer`, below); gated like a whole export (the game must be closed), allowed while a restart is pending |
| `POST /dbtool/api/player/import?mode=new&username=` | the raw file as the body: load it as a new player (new uid and account; `username` optional, the file's by default) |
| `POST /dbtool/api/player/import?mode=replace&target=` | load it in place of player `target`, who keeps their uid, account and sign-in |
| `GET`/`POST`/`DELETE /dbtool/api/presets/items` | saved item sets: list; `{id?, name, items:[{id,count}]}` creates or (with `id`) replaces one; `?id=` deletes one |
| `GET`/`POST /dbtool/api/backups/auto` | the automatic backup: `{settings:{enabled,hours,keep}, last, next, autoCount}`; post any of `enabled`, `hours` (1-720), `keep` (1-50) |
| `POST /dbtool/api/history/undo` | also takes `{group}`: undoes the change group a write's answer named |

**One player's file.** `PlayerArchive` (`AscNet.SDKServer/Controllers/`): a zip with `manifest.json` (`format`
`cradle-player-archive`, `version` 1, the source `uid`, `username`, name, level, platform, time, and per collection its
count and SHA-256) and `collections/<name>.bson` for every collection that holds the player's documents (`DataTree.Owned`:
the account, player, inventory, characters, stages, mode documents keyed by uid). Sign-in tokens are not written.
Leaderboard rows are left out: they belong to the boards of the install they were earned on, and a replaced player's
rows stay as they are. Loading checks the whole file first (names, counts, checksums, exactly one account, at most one
player, every document belongs to the file's uid; a damaged or foreign file is `invalid-archive`), then, under the
archive lock and the write gate (game closed, no restart pending), rewrites it to the uid it lands on: fresh `_id`s,
`_id` = uid where the collection keys by it, `{uid}:...` story keys, and every `uid`/`player_id`/`owner_id`-style field
equal to the old uid. Links to other players of the old install (friends, requests, remarks, blocks, gifts, dorm visits,
a mentor) are cleared, because those uids mean other people here. Every document must load as the server's model
(`not-loadable`). A whole-database backup is taken first (`before-player-import`); a replace removes the target's
documents and writes the file's, keeping the target's account document; everything is journaled as one change group, so
History (or the toast) undoes the whole load. A new player gets a new random token and keeps the file's password;
`username-taken` (409) when the name is used here. On Android the page calls `CradleHost.exportPlayer(uid)` /
`CradleHost.importPlayer(mode, target, username)`; `DbToolActivity` picks the file with the system picker and streams
it (`DbToolLink.playerImportUrl` builds the address), then reports the server's answer to `cradlePlayerResult(json)`.

**Item sets.** Named lists of items and counts (1-200 items, names 1-32 characters, at most 100 sets) in
`dbtool_presets`, which belongs to this install and is not exported or replaced. Saving or deleting a set is the tool's
own data, so it works while the game is connected. Adding a set to a player is the ordinary
`POST /dbtool/api/player/items/add` (gated, journaled, undoable). On the add-items screen: the sets above the
currencies, a set's sheet (add it now, move it to the picks to change counts, rename, delete), and "Save as a set" in the
picks sheet.

**Automatic backup.** On by default: when the newest backup of any kind is older than `hours` (24), the server takes one
(reason `auto`) and deletes automatic backups beyond the newest `keep` (5); manual and before-load backups are never
pruned by it. It checks five seconds after start and then every 15 minutes, and skips a check (it tries again at the
next) while a game session is connected, a restart is pending, or another write or archive job runs. The settings are
`auto-backup.json` in the tool folder, so they belong to the install. Lowering `keep` prunes at once. The settings sheet
is on the Backups tab and the Settings tab.

**Undo from the toast.** Every write that the history journaled answers with `X-DbTool-Group: <change group>`. The
page's success toast that follows such a write within a few seconds gets an Undo button, which posts
`/history/undo {group}` (the same check as History: refused when something in the group changed again since).

**Home-screen shortcuts (Android).** Long-pressing the app icon offers Data tool and Export logs
(`res/xml/shortcuts.xml`, labels from the existing strings in all five languages). `LauncherShortcuts` accepts only those
two names from the launch intent. Export logs opens the export screen. Data tool opens the editor once this phone's
server answers, waiting up to eight seconds for the service check after a cold start; if the server is not up the main
screen says so, as its Data tool row does. Starting or stopping the server is not offered as a shortcut: starting goes
through Termux and the setup checks on the main screen.

### All data

"All data" on the player hub (`DbTool/tree.js`) shows every document the server keeps for the player, edited field by
field (`DataTree` in `AscNet.SDKServer/Controllers/`). The player's collections are `players`, `inventory`,
`characters`, `stages`, `commander_data`, `big_world_mainline_data`, `race_data`, `boss_activity_stories`, the
personal ranking rows (`boss_inshot_rank_entries`, `transfinite_tower_rank_entries`, `same_color_game_rank_entries`)
and `accounts`; the test checks that this covers everything account deletion treats as the player's own. Guilds, DLC
Relink team rankings and vote records are shared, so they stay on the Data tab.

| Route | Does |
| --- | --- |
| `GET /dbtool/api/tree/documents?uid=` | the player's documents: collection, `_id` (canonical Extended JSON), a summary |
| `GET /dbtool/api/tree/schema?c=` | the collection's shape from the server's C# models (cached) |
| `GET /dbtool/api/tree/doc?c=&id=` | the document as canonical Extended JSON, its `version`, and the names of hidden fields |
| `GET /dbtool/api/tree/names?kind=&ids=` | table names for ids (`item`, `character`, `equip`, `fashion`, `stage`) |
| `POST /dbtool/api/tree/apply` | `{c, id, version, ops}`: applies the page's changes in order |

- The schema walks the driver's class maps (`BsonClassMap`) and each member's serializer: element names, the stored
  BSON type (found by serializing a sample, so `[BsonRepresentation]` and custom serializers count), list items, map
  keys and values with their representation (`document`, `arrayOfDocuments` = `[{k, v}]`, `arrayOfArrays`), enum names,
  and each field's default from a new instance. The models use the sparse convention, so most fields are absent until
  set; the page shows them greyed and can set them. Item, character, equipment, outfit and stage ids get their names.
- Values travel as canonical Extended JSON, so an Int64 stays an Int64 and large numbers never pass through a
  JavaScript number. An op is `set` (a value, or the field's default), `unset` (a field or a list entry), `insert`
  (into a list) or `move` (`to`); paths are field names and list positions. Each value is turned into its field's
  stored type (an Int32 sent for an Int64 field is stored as Int64; a word for a number, or a number out of range, is
  `bad-value`); fields the models do not describe keep the types they had, as raw edits do.
- A save is refused when the document changed since the page loaded it (`version`, `409 changed-since`), when it
  touches `_id` (`id-changed`) or an account's `password`/`token` (`secret-field`; they are never sent to the page), and
  when the result would not load into the server's model (`not-loadable`, checked with `BsonSerializer.Deserialize`;
  e.g. two `{k, v}` entries with one key). A document that already failed to load may still be fixed.
- Saves pass the same write gate as every other write (game closed, no restart pending) and are journaled with the ops
  as the note, so the history page undoes them. A raw JSON edit of one value saves at once with the pending changes.

Server-side JavaScript (`$where`, `$function`, `$accumulator`) is refused in filters.

Tests: `dotnet AscNet.Test.dll --dbtool-only`. `--dbtool-demo-seed` fills the configured database with four demo
players (two built up, one with items only, one account that never entered the game) for trying the page.

The design took ideas from what [pgr-gm-tool](https://github.com/wacmkxiaoyi/pgr-gm-tool) offers; no code was taken from
it (it is under the PolyForm Noncommercial license).
