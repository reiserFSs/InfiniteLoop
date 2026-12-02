# Purchase rule sources

## Server-owned supply-pack catalog

The maintainer explicitly authorized preserving the existing static package
definitions as local server configuration, removing inherited sales expiration
limits, and using authoritative reward-item icons if the original artwork is
missing. They confirmed that package listing, delisting and pricing must be
owned by the emulated server, as those definitions are not shipped in the client.

`client_purchases.json` now contains `SchemaVersion: 1` and a single `Purchases`
array (58 unique packages). Duplicate response records agreed on all static
fields; only player fields differed. The migration discarded those player
fields and set all three inherited sales timestamps to zero. It does not
introduce guessed v4.7 package definitions or renumber old artwork.

Edit a package in this file, then restart the server (no client update needed):

- `Id` is unique; `UiType` selects its store tab.
- `Enabled: false` removes it from lists and prevents direct purchases.
- `ConsumeId` and `ConsumeCount` define currency and base price.
- `NormalDiscounts` maps the one-based purchase number to basis points. The
  latest applicable tier is used, with integer rounding down, matching
  `XPurchaseManager.GetLBDiscountValue`. Keep the client's discount tag for
  discounted offers. Coupon and ownership-based price reductions are not enabled.
- `TimeToShelve`, `TimeToUnShelve`, `TimeToInvalid` are UTC Unix seconds;
  zero means unrestricted. Future packages retain the client's countdown;
  ended packages are omitted, and direct purchases are rejected at the same
  boundary. Setting a new schedule does not reset a player's purchase history.
- `BuyLimitTimes` and `ClientResetInfo` define limits; current usage is derived
  from persisted counts and purchase times. Monthly/sign-in reward duration is
  independent of these sales timestamps.
- `DailyRewardDays`, where present, defines the static daily-mail term. The
  10-day mail packs Pleasant Pond (`2062`) and Nudge and Poke (`2068`) say
  "Get 1 reward per day by mail over 10 days" and configure 10 days.
  This is not a captured remaining-day value. Other packages continue to use
  the existing duration table, monthly rules or sign-in reward sequence.

- `Regions` (optional allow-list of client regions, `en` = shared/EN) lists a package only to those regions and rejects direct purchases from others. The CN monthly passes 10000/201/202 mirror EN 83028/90291/90292: price and rewards follow the CN client's own `PurchasePackageYKUiConfig` totals (10000: 300 + 30x100 = 3300; 201: 680 + 30x50 = 2180 BC/R&D tickets, plus the daily serum; 202: 128 price, 1280 + 30x100 = 4280 + 30 shards) and the CN card tiers (30/68/128 Rainbow Cards). Monthly-pass ids for TW/KR/JP are not authored.

The loader rejects duplicate IDs, legacy response snapshots and player-state
fields. `ConvertSwitch` follows the current base price, so a price edit cannot
leave the old captured price on the client. No production code reads decoded
traffic, research dumps or installed client files.

## Client artwork compatibility and 4.9.0 Limited Supply Packs

AscNet policy (not retail behavior; issue #72). The 4.9 client resolves a
package's `Icon` through `XPurchaseConfigs.GetIconPathByIconName`, a plain
lookup in `PurchaseIconAssetPath` (imported verbatim into
`Resources/table/client/purchase/PurchaseIconAssetPath.tsv`; provenance in
`manifest.json`, `Scripts/import_purchase_icons_4_9.py`). Sixteen legacy icon
names the catalog originally used name artwork the 4.9 bundle registry no
longer holds: `UIv405_2`–`UIv405_15` (`UiPurchaseV405/IconEv58Pay001`–`014`),
`UIv405_1` (`IconLibaoFiveDay`, present only in a stale resource-scope bundle
copy the client does not use) and `UIMonthly1`/`UIMonthly2`
(`IconPayMonth001`/`002`). Passing an unresolvable path to the native loader
corrupts pooled RawImages and later cards render white.

Instead of keeping `Pay6` placeholders on supply packs, the server-owned
catalog in `Resources/Configs/client_purchases.json` now ships the official
4.9.0 EN Limited Supply Packs (derived from the official 4.9.0 EN Packs Info
notice `Resources/Configs/Notices/4.9.0/client/notice/html/6aeb01abf1b4a12e73c7b65c.html`
and `PurchaseIconAssetPath.tsv`, with reward item IDs verified against
`Resources/table/share/item/Item.tsv`):

- Version Resource Packs (`2063`–`2064`, `2069`–`2072`): Fortunaster R&D
  Ticket Special Offer / Discounted R&D Ticket (`UIv409_5`–`UIv409_6`,
  `IconEv62Pay005`–`006`), Deployment Support Black Box, Victory Support Black
  Box, Weapon Research Resonance Support Bundle, and Special Agent Support
  Black Box (`UIv409_11`–`UIv409_14`, `IconEv62Pay001`–`004`).
- Colors of Youth Packs (`2059`–`2062`): Faded Bracelet, Carbonated Afternoon,
  Bells and Breeze, and Pleasant Pond (`UIv409_1`–`UIv409_4`,
  `IconEv62Pay007`–`010`).
- Stay Connected Packs (`2065`–`2068`): Scratched Disk, Network Neighborhood,
  Oceanic Revel, and Nudge and Poke (`UIv409_7`–`UIv409_10`,
  `IconEv62Pay011`–`014`).
- Evergreen covers for the remaining non-versioned entries: `10007` (7-Day
  Boon) uses `UioWeek` (`IconLibaoWeek.png`); Serum Monthly Pass (`90291`/`201`)
  uses `Card` (`IconLibaoMonthcard.png`); Weapon R&D Monthly Pass
  (`90292`/`202`) uses `UioCDMouth2` (`IconConsumeMonth.png`).

`Scripts/patch_local_store.py --catalog` is not needed for these ids. Server
check `--store-purchases-only` fails if any catalog `Icon` is missing from
`PurchaseIconAssetPath.tsv`, names artwork absent from the 4.9 registry, or
uses a `Pay6` placeholder.

Server checks: `dotnet run --project AscNet.Test -- --store-purchases-only`.
Client checks (requires `lupa`, plus the patch script dependencies):
`python -m unittest Scripts.test_store_catalog_patch`. Set `PGR_RESEARCH_LUA`
to the exported `PGR_DATA/en/lua/matrix` directory to also run syntax checks
and real list timer/overlay tests against that client version.

## Total Recharge

The installed client's `AccumulatedPayReward.Money` values are rainbow-card
counts (5, 28, 100, …), the same unit as `Pay.MoneyCard`. A completed
`ShowUIType` 1 recharge adds that product's `MoneyCard` to the persisted
total and pushes `NotifyAccumulatedPayData`. `Pay.Amount` is the USD price
and is not this counter. Giving item 5 with `/item` does not count.
`GetAccumulatePayRequest` pays the tier's big, small, and extra reward rows
from those client tables. Earlier recharges were not recorded.

The top-up Popular tab is `PurchaseTabControl` group "Popular". The client
hides that button unless `NotifyPurchaseRecommendConfig` contains recommend
rows. Those rows are not in the client tables or the installed recommend
prefabs, so the push stays empty.

## Daily reward rules

`table/share/pay/PurchaseDailyDuration.tsv` is an explicit local-server
configuration, not a recovered retail table. On 2026-09-10 the maintainer
authorized the Construct 10x R&D Pack -10d (package 9) to last 10 days:
“同意，按 10 天配置”. Runtime resolves the duration by package ID and derives
the remaining days from persisted entitlement state and the server reset clock.
Unknown non-monthly daily packages still require a configured duration.

Companion monthly-pass grants bypass the direct renewal cap. This follows the
installed EN client's `Text.tab`, key `PurchaseMonthPlusDesc`: the beginner
combo remains purchasable with six active passes and extends their term.
The combo's own one-time purchase limit and mutually exclusive pass checks
still apply. Direct monthly renewals retain their existing cap.
