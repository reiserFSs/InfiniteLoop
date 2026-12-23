# Item IDs for `/item`

`/item add <id> <count>` grants a row from `Resources/table/share/item/Item.tsv`. `max` fills that row up to its cap. Money with no cap stops at 999,999,999. These are the IDs a shop or a handler actually spends. The player-facing name is listed when `Item.tsv` uses a different one.

Item **105** is the Simulation Score. `Item.tsv` names that row Creation Operator, and the client enum is `TransfiniteScore`. The Overclock Simulation screen and its shop both read 105. Cap is 1,500.

```text
/item add 105 max
```

The next login deletes 105 unless this rotation already has a settlement receipt (`transfinite-terminal`, `transfinite-reset`, or `transfinite-score` for the current activity and circle). The balance stays for the current session, including reward claims.

Item **62738** is also named Simulation Score in `Item.tsv`. That row is a Simulated Battlefield exchange token and one 6★ memory resonance option. It does not move the Simulation Score.

Main Story collectible rewards are not bag items. For example, **13019636 — Stars Ensnared** is a collectible granted by the corresponding MainLine2 achievement reward. All collectible definitions come from `Resources/table/share/scoretitle/ScoreTitle.tsv`; fixed-quality titles use their authored initial quality, and progressive titles use their authored quality conditions. Ownership, score, quality, and acquisition time persist in the character's score-title data.

## Currencies

| ID | Name | Cap | Spent by |
| --- | --- | --- | --- |
| 1 | Cogs | 999,999,999 | Upgrades, shops, hypertune |
| 2 | Black Card (free stack) | 999,999,999 | Pulls and premium shops. Spent before 3. The client shows 2 + 3 as one balance. |
| 3 | Black Card (paid stack) | 999,999,999 | Same balance. `/bc` grants this stack. |
| 4 | Serum | 5,000 | Stage entry |
| 5 | Rainbow Card | 999,999,999 | Coating, weapon, and scene Rainbow Card shops. Recharge grants this stack. |
| 12 | Skill Point | 99,999 | Skill levels |
| 23 | War Zone Influence | 99,999 | War Shop |
| 30 | Dorm Coin | 99,999 | Dorm Coin Shop |
| 31 | Decor Coin | 9,999,999 | Dorm decor placement |
| 32 | Coating Blueprint | 99,999 | Coating blueprint shop |
| 33 | Coating Sketch | 99,999 | Blueprint exchange |
| 34 | A-Class Inver Material | 99,999 | A-Rank Omniframe Shard shop 601 |
| 35 | S-Class Inver Material | 99,999 | S-Rank Omniframe Shard shop 602 (AscNet policy) |
| 39 | United Achievement Points | 99,999 | Point Shop. This is the guild coin stored on the player. |
| 45 | Weapon Coating Blueprint | 99,999 | Weapon coating shop |
| 47 | Special Support Token | 99,999 | Resource shop, and one 6★ memory resonance option (585 per roll) |
| 48 | S-Rank Uniframe Material | 99,999 | Uniframe Shard shop 603 (AscNet policy) |
| 49 | Scene Blueprint | 99,999 | Blueprint Shop - Scene |
| 60 | Intel Value | 999,999 | Farwatch File Passport level |
| 63 | Signal Diffuser | 99,999 | Circuit Connect shop 1291 |
| 102 | Trade Voucher | 999,999,999 | Voucher exchange, including S-Rank Inver-Shard shop 6001 |
| 103 | Dispatch Certificate | 9,999,999 | Dorm decor sets |
| 107 | Welcome Back Letter | 99,999 | Regression4 Homecoming Missions letter-record levels. New in 4.9; the server has no Regression4 handler yet (`Docs/closed.md`) |
| 200 | Phantom Pain Scar | 99,999 | A-Rank Omniframe, S-Rank Omniframe, Weapon Harmony |

Commandant level is `/level`. Item 7 is the Squad EXP counter, and `/item` does not apply it. Normal EXP grants to this counter are not subject to the generic 999-item stack fallback when its table row has no explicit cap; the server consumes the configured Commandant and Honor Level EXP thresholds, preserving any remainder.

Guild contribution (38), Command Bureau EXP (40), Beacon Amplifier Points (46), and Cooperation Merit (62723) live on the guild record, so `/item` does not fund them. `/guild add|set <contribution|exp|beacon|merit> <amount>` does, through the guild module's own grant path and pushes: contribution (38) also credits the caller's member totals, Cooperation Merit is capped at `GuildShopCoinLimit` (Config.tsv), the others only by the int range. `/guild level <n|max>` raises the guild level by granting the authored Build cost (`GuildLevel.tsv`) and running the real level-up, so talent points, capacity, portraits and the max-level Build conversion follow the tables. These values are guild-wide: every member sees the change. United Achievement Points (39) is the guild coin on the player and stays `/item add 39`.

## Draw tickets

| ID | Name | Notes |
| --- | --- | --- |
| 50000 | Basic Construct R&D Ticket | Standard construct banner. This exact ID. Also the authored reward of Operation Guardians supply crates and the abandoned warehouse (`BoxRewardIds` 40203/40204). |
| 50001 | Basic Weapon R&D Ticket | Standard weapon banner. This exact ID. |
| 50003 | Target Weapon R&D Ticket | Shares a balance with 50020. 50020 is spent first. |
| 50020 | Target Weapon R&D Ticket | Earned stack of the same banner. |
| 50005 | Event Construct R&D Ticket | Event construct banner. This exact ID. |
| 50009 | CUB R&D Ticket | CUB banner. This exact ID. |
| 50017 | Date A Live Character R&D Ticket | Shares a balance with 50021. 50021 is spent first. |
| 50021 | Date A Live Character R&D Ticket | Earned stack of the same banner. |
| 50018 | Date A Live Weapon R&D Ticket | Shares a balance with 50022. 50022 is spent first. |
| 50022 | Date A Live Weapon R&D Ticket | Earned stack of the same banner. |
| 50019 | Date A Live Armament R&D Ticket | Shares a balance with 50023. 50023 is spent first. |
| 50023 | Date A Live Armament R&D Ticket | Earned stack of the same banner. |
| 50179 | Expedition R&D Ticket | Timed event ticket (item rows: starts 2026/11/12 10:00, lasts 2,984,400 s, then recycles by mail into Reward 826). Not part of a banner the server serves yet |
| 50180 | Fleeting Leaf | Timed coating-research currency for Gacha 54 ("[The Sword's Reflection]", `TimeId` 52000; `TimelinessType = 1`, cap 99,999). New in 7.0 |

## Simulation Score and mode currencies

| ID | Name the player sees | Table name | Cap | Use |
| --- | --- | --- | --- | --- |
| 105 | Simulation Score | Creation Operator | 1,500 | Overclock Simulation score and that shop. See the note at the top. |
| 96101 | Marg | Marg | 999,999 | Recitativo di Fantasia run shop |
| 96102 | Inspiration | Inspiration | 999,999 | Recitativo decorations |
| 96103 | Cadenza | Cadenza | 999,999 | Recitativo power favor |
| 96104 | Neume | Neume | 999,999 | Recitativo shops 1193 and 1194 |
| 96117 | Downfall Crystal | Downfall Crystal | 999,999 | Cursed Waves reward level |
| 96118 | Curse-Dispelling Chapter | Curse-Dispelling Chapter | 999,999 | Cursed Waves permanent boosts |
| 96119 | Tinbread Cookie | Tinbread Cookie | 999,999 | Cursed Waves in-run shop |
| 96120 | Biomimetic Blood | Biomimetic Blood | 999,999 | Cursed Waves revive and restart |
| 96189 | Processing Unit | Processing Unit | 999,999 | Derived from Matrix shop, revive, and restart |
| 96200 | Supply Coupon | Supply Coupon | 9,999,999 | Awakening Tundra tech tree |
| 96002 | Tantalum Ore | Tantalum Ore | 999,999,999 | Norman Ore Shop. Daily mining adds `MinerEfficiency` per Autonomous Miner and stops at this cap. |
| 96003 | Autonomous Miner | Autonomous Miner | 999,999,999 | Norman Revival Plan daily mining; grows by `MinerGrowRate` each settled day and stops at this cap. |
| 96006 | Gift for Instructor - Memory | Gift for Instructor - Memory | 99 | Mentor System instructor gift. Granted to Instructors upon reaching 100 daily Mission Activity (3/day), spent via `MentorGiveEquipRequest` to gift students on completed weekly guide missions (grants reward `40802`), and cleared every Monday weekly reset. |
| 96207 | Expedition Loot X | Expedition Loot X | 999,999 | Guild Expedition Shop X |
| 97007 | Special "Honey Cake" | Special "Honey Cake" | 999,999 | The Meandering Three — Wanderer Record token; referenced shops 4008/4009 have no catalog and stay closed |
| 97008 | Movie Film: Cerberus | Movie Film: Cerberus | 999,999 | The Meandering Three — Wild Waste token; referenced shops 4008/4009 have no catalog and stay closed |
| 97074 | Service Certificate | Service Certificate | 999 | Service Shop 1460 |
| 97084 | Sealed Writs | Sealed Writs | 999,999 | Shrouded Requiem story rooms |
| 97086 | Retro Module | Retro Module | 999,999 | Retro Prize Counter 1468 |
| 97068 | Stellar Crankshaft | Stellar Crankshaft | 999,999 | Stellar Rush (Race) reward exchange (new in 7.0.0 build 1822881) |
| 50135 | Insatiable Chips | Insatiable Chips | 999,999 | Permanent shop 1436 |

62738 pays Simulated Battlefield shops 1421 Version Limited, 1422 Material Shop, and 1423 Memory Shop. It is not 105. Material Shop 1422 also sells four-item bundles of the Overclock alloys, weapon cores and Memory circuits (40100, 40103, 40104, 40110, 40113, 40114) for it: AscNet simulator policy, not retail prices.

Shrouded Requiem Discernment (97085) can sit in the bag. Talent level moves only when a settlement grants it. Mammon Platinum Coin (97054) is granted into the bag and no implemented shop spends it. Godfall's in-run gold is the run's `GoldNum`.

## Upgrade materials

| ID | Name | Cap | Use |
| --- | --- | --- | --- |
| 30011 | EXP Pod (S) | 9,999 | Character EXP |
| 30012 | EXP Pod (M) | 9,999 | Character EXP |
| 30013 | EXP Pod (L) | 9,999 | Character EXP |
| 30014 | EXP Pod (XL) | 9,999 | Character EXP |
| 31101 | Weapon Enhancer I | 999,999 | Weapon EXP |
| 31102 | Weapon Enhancer II | 999,999 | Weapon EXP |
| 31103 | Weapon Enhancer III | 999,999 | Weapon EXP |
| 31104 | Weapon Enhancer IV | 999,999 | Weapon EXP |
| 31105 | Weapon Enhancer V | 999,999 | Weapon EXP |
| 31106 | Weapon Enhancer VI | 999,999 | Weapon EXP |
| 31200 | Processor Shard | 99,999,999 | Memory EXP from recycled memory |
| 31201 | Memory Enhancer I | 999,999 | Memory EXP |
| 31202 | Memory Enhancer II | 999,999 | Memory EXP |
| 31203 | Memory Enhancer III | 999,999 | Memory EXP |
| 31204 | Memory Enhancer IV | 999,999 | Memory EXP |
| 31205 | Memory Enhancer V | 999,999 | Memory EXP |
| 31206 | Memory Enhancer VI | 999,999 | Memory EXP |
| 40100 | Minor Overclock Alloy | 99,999 | Low-rank level-cap break |
| 40103 | Weapon Overclock Core I | 99,999 | Low-rank weapon break |
| 40104 | Memory Overclock Circuit I | 99,999 | Low-rank memory break |
| 40110 | Major Overclock Alloy | 99,999 | High-rank level-cap break |
| 40113 | Weapon Overclock Core II | 99,999 | High-rank weapon break |
| 40114 | Memory Overclock Circuit II | 99,999 | High-rank memory break |
| 34000 | Harmony Accelerator | 999,999 | Weapon Harmony |
| 24 | 4★ Weapon Shard | 99,999 | Weapon exchange |
| 25 | 5★ Weapon Shard | 99,999 | Weapon exchange |
| 26 | 6★ Weapon Shard | 99,999 | Weapon exchange |
| 27 | 4★ Memory Shard | 99,999 | Memory exchange |
| 28 | 5★ Memory Shard | 99,999 | Memory exchange, and a 5★ memory resonance option |
| 29 | 6★ Memory Shard | 99,999 | Memory exchange, and a 6★ memory resonance option (150 per roll) |
| 96004 | 6★ Weapon Resonance Shard | 9,999 | Weapon Resonance Exchange Shop |
| 30113 | Integrated CUB EXP (L) | 9,999 | CUB level-up. 30111 is the small pod. |
| 40200 | Support Overclock Bundle (S) | 9,999 | Low-rank CUB level-cap break |
| 40201 | Support Overclock Bundle (L) | 9,999 | High-rank CUB level-cap break |
| 40301 | Support Skill Component | 9,999 | CUB skill levels |
| 32000 | Leap Wafer Chip | 999,999 | Leap Shop |
| 33000 | Uniframe Single Crystal | 999,999 | Uniframe Shop |

Named Leap Wafers (32002–32022) and named Uniframe Crystals (33002–33008) are not read by a handler. The shops spend 32000 and 33000.

## Resonance

A 6★ memory roll accepts one of these materials:

| ID | Name | Cost per roll |
| --- | --- | --- |
| 3004 | 6★ Memory Resonance Material | 1 |
| 29 | 6★ Memory Shard | 150 |
| 47 | Special Support Token | 585 |
| 62738 | Simulation Score (table name only) | 613 |
| 3005 | 6★ Memory Resonance Material Pick | 1, and the client may choose the skill |

Other resonance materials:

| ID | Name | Use |
| --- | --- | --- |
| 3001 | 5★ Weapon Resonance Material | 5★ weapon resonance |
| 3002 | 6★ Weapon Resonance Material | 6★ weapon resonance |
| 3003 | 5★ Memory Resonance Material | 5★ memory resonance |

## Hypertune

The normal bill on a memory is 50,000 Cogs, Hypertune Catalyst α (79991) ×9, Hypertune Catalyst β (79992) ×3, that set's α ×6, and that set's β ×1.

The crystal bill is 50,000 Cogs, Hypertune Crystal α (70001) ×480, and Hypertune Crystal β (70002) ×80.

| ID | Set |
| --- | --- |
| 70011 / 70012 | Condelina |
| 70021 / 70022 | Shakespeare |
| 70031 / 70032 | Heisen |
| 70041 / 70042 | Darwin |
| 70051 / 70052 | Hanna |
| 70061 / 70062 | Cottie |
| 70071 / 70072 | Da Vinci |
| 70081 / 70082 | Catherine |
| 70091 / 70092 | Einsteina |
| 70101 / 70102 | Philip II |
| 70111 / 70112 | Guinevere |
| 70121 / 70122 | Frederick |
| 70131 / 70132 | Bathlon |
| 70141 / 70142 | Patton |
| 70151 / 70152 | Chen Jiyuan |
| 70161 / 70162 | Koya |
| 70171 / 70172 | Leeuwenhoek |
| 70181 / 70182 | Wu'an |
| 70191 / 70192 | Flamel |
| 70201 / 70202 | Lucrezia |
| 70211 / 70212 | Exupery |
| 70221 / 70222 | Tifa |
| 70231 / 70232 | Jack |
| 70241 / 70242 | Elizabeth |
| 70251 / 70252 | Seraphine |
| 70261 / 70262 | Marco |
| 70271 / 70272 | Unimate |
| 70281 / 70282 | Isabel |
| 70291 / 70292 | Boone |
| 70301 / 70302 | Shelley |
| 70311 / 70312 | Charlotte |
| 70321 / 70322 | Turing |

## Consumables

The server opens fixed gifts (subtype 1 or 5) and choice packs (subtype 3). A choice pack needs `SelectRewardIds`: the `RewardGoods` ids of its reward. One id applies to every pack in the stack, or send one id per pack. Every authored choice pack asks for one reward. One copy uses `ItemUseRequest`. A stack of a one-choice pack is what the bag sends as `ItemUseMultipleRequest`: one entry per pack, each with that pack's `RewardGoods` id. Open the pack from Items after granting it. Direct Serum (4) and Cogs (1) remain direct grants. Random pools (subtype 2 or 6) open only for the two overclock material boxes. These packs do open:

| ID | Name | Opens into |
| --- | --- | --- |
| 90001 | Serum Bundle (S) | 30 Serum |
| 90002 | Serum Bundle (M) | 60 Serum |
| 90003 | Serum Bundle (L) | 120 Serum |
| 90030 | Serum Bundle β (M) | 60 Serum; 20d batch expiry (`TimelinessType = 3`, tracked in `ItemRecycleDict`, unsellable) |
| 90031 | Serum Bundle β (M) | 60 Serum; 14d batch expiry (`TimelinessType = 3`, tracked in `ItemRecycleDict`, unsellable) |
| 90032 | Serum Bundle β (S) | 30 Serum; 14d batch expiry (`TimelinessType = 3`, tracked in `ItemRecycleDict`, unsellable) |
| 90033 | Serum Bundle β (L) | 120 Serum; 14d batch expiry (`TimelinessType = 3`, tracked in `ItemRecycleDict`, unsellable) |
| 270002 | Serum Bundle (XS) | 10 Serum; 14d batch expiry (`TimelinessType = 3`, tracked in `ItemRecycleDict`, unsellable) |
| 90011 | Cog Pack (S) | 10,000 Cogs |
| 90012 | Cog Pack (M) | 20,000 Cogs |
| 90013 | Cog Pack (L) | 50,000 Cogs |
| 90014 | Cog Pack (XL) | 100,000 Cogs |
| 90015 | Cog Pack (XXL) | 200,000 Cogs |
| 60001 | Overclock Material Box (α) | Random low-grade overclock material |
| 60002 | Overclock Material Box (β) | Random high-grade overclock material |
| 400076, 400078–400082 | Tactical Assessment Manual Weapon Coating Choice I–VI | One weapon coating from that pack's reward. Unlocks the fashion. A coating item already at its bag cap of 1 does not block the unlock |
| 40913 | Accumulated Top-up Weapon Coating Choice | One weapon coating from reward 1306. Same unlock rule as the assessment manuals |
| 40905–40908, 40914–40916, 40918–40926 | Assessment Manual Shard Choice | One inver-shard from that pack's reward. Refuses with 20012005 when that shard is already at its cap |
| 400026 | S-Rank Inver-Shard Pack | Six of one S-rank inver-shard from reward 5000232. Same cap refusal as the assessment manuals |
| 94033 | Construct Research Surprise Fortune Bag | Event Construct R&D Tickets (50005). 10%×250, 15%×225, 20%×200, 25%×175, 30%×150, from `ConstructResearchFortuneBagPolicy.tsv` keyed on this item. Not Reward 1011 |
| 400031, 400060 | Flaming Egg | 30,000 Cogs (1) plus equal chance of 5, 10, or 15 Event Construct R&D Tickets (50005), from `EasterEggPolicy.tsv`. Not Rewards 370000011/370000030 |
| 400032, 400061 | Cobalt Egg | 30,000 Cogs (1) plus equal chance of 5, 10, or 15 Target Weapon R&D Tickets (50003), from `EasterEggPolicy.tsv`. Not Rewards 370000012/370000031 |
| 400033, 400062 | Green Egg | 30,000 Cogs (1) plus equal chance of 10 Target Weapon R&D Tickets (50003) or 10 Event Construct R&D Tickets (50005), from `EasterEggPolicy.tsv`. Not Rewards 370000013/370000032 |
| 40691 | Normal Gift Box | One random normal affection gift, equal chance: 40681 Best-Seller or 40682 Vinyl Record. Not Reward 1003 |
| 40692 | Fine Gift Box | One random fine affection gift, equal chance: 40683 Ration Chocolate or 40684 1 Day Tour Tickets x2. Not Reward 1004 |
| 40693 | Precious Gift Box | One random precious affection gift, equal chance among the character favorites below (40601–40647 on this patch). Each new construct adds their own gift; update this row and the Gifts table. Not Reward 1005. Quality 6 gifts 40800–40811 are not in this box |
| 40904 | Character Upgrade Material Pack | 6★ shards, overclock mats, enhancers, EXP Pod (XL), Skill Points, Cogs |
| 40909 | Memory Upgrade Material Pack | Memory upgrade set |
| 40910 | Weapon Upgrade Material Pack | Weapon upgrade set |
| 94008 | S-Rank Omniframe Choice | One of Luminance, Entropy, Ember, Tenebrion, Pulse |
| 94076 | S-Rank Omniframe Choice Pack | Choose 1 of 33 S-rank omniframes from reward 1485 (subtype `3 1485 1`). New in 4.9 |
| 94077 | S-Rank CUB Choice | Choose 1 of 23 S-rank CUBs from reward 1488 (subtype `3 1488 1`). New in 4.9 |
| 94078 | S-Rank Omniframe Choice Pack | Choose 1 of 6 S-rank omniframes from reward 92000 (subtype `3 92000 1`). New in 7.0 |
| 94079 | 6★ Weapon Choice Pack | Choose 1 of 6 6★ weapons from reward 92001 (subtype `3 92001 1`). New in 7.0 |
| 95007 | Pyroath Memory Pack | Full set of Heraclitus Memory from reward 70014 (subtype `1 70014`). New in 7.0 |
| 95008 | Geiravor Memory Pack | Full set of Hervor Memory from reward 70015 (subtype `1 70015`). New in 7.0 |
| 95501–95519 | `[Scene] Bundle` theme packs | Fixed subtype-5 packs granting the matching main scene (`Background` 14000001–14000019) and main interface coating (`MainUiSkin` 35000001–35000019). New in 7.0; opening requires `RewardType.MainUiSkin = 36` support |
| 97097 | S-Rank Omniframe Choice Pack | Choose 1 of 41 S-rank omniframes from reward 1496 (subtype `3 1496 1`). New in 7.0 |
| 97098 | Fledged Perfection Coating Choice | Choose 1 coating from reward 70013 (subtype `3 70013 1`). New in 7.0 |
| 94030 | S-Rank Omniframe Pick | One of nine S-rank omniframes |
| 40901 | S-Rank Character Inver-Shard Pick | One S-rank inver-shard from the pack's list |

These packs stay closed. Subtype 2 names a drop group, and those drop tables are absent from the installed client and from this repository. A `Reward.tsv` row with the same number is a different grant, so the pack does not pay it. Subtype 4 is a red-envelope share chest; the client ships `RedEnvelopeNpc` only. The same rule, and the other surfaces left closed for a missing catalog or pity law, is recorded in `Docs/closed.md`.

| ID | Name | Why it stays closed |
| --- | --- | --- |
| 60003 | Christmas Decor Blueprint Set | Reward 1006 is absent |
| 90101, 90110 | Equipment Overclock Black Box (S) and (M) | Reward 9011 is absent |
| 90104 | Minor HQ Black Box | Reward 9014 is absent |
| 90107 | HQ Black Box (M) | Reward 9017 is absent |
| 90108 | Memory EXP Set (S) | Reward 9018 is absent |
| 91000 | 2-4★ Memory Box | Reward 9100's only good is Serum Bundle β (L) (90033) x1 |
| 91006 | 6★ Memory Box | Reward 9106 is absent |
| 92000 | 2-4★ Weapon Box | Reward 9200 is absent |
| 93000 | 5★ Weapon Box | Reward 9300 is absent |
| 1050–1052 | New Year Present Test 1–3 | Subtype 4, params `4 1`. The red-envelope drop tables are absent |

## Gifts

Everyone accepts 40681 Best-Seller, 40682 Vinyl Record, 40683 Ration Chocolate, and 40684 1 Day Tour Tickets x2. Each construct has their own favorite in `CharacterTrustItem`. A client patch that adds a construct adds a row here and to Precious Gift Box 40693. The current ids are 40601–40647:

| ID | Gift | For |
| --- | --- | --- |
| 40601 | Frog Accessory | Lucia |
| 40602 | Biosphere | Liv |
| 40603 | Precision Toolkit | Lee |
| 40604 | Jack-in-the-box | Nanami |
| 40605 | Prototype Engine | Karenina |
| 40606 | Portable Game Console | Kamui |
| 40607 | MRE Rations | Watanabe |
| 40608 | Lily Brooch | Bianca |
| 40609 | Painting Kit | Ayla |
| 40610 | High-Power Batteries | Sophia |
| 40611 | R3 Cleaning Robot | Chrome |
| 40612 | Military-Grade Bionic Dog | Vera |
| 40613 | Media Player | Camu |
| 40614 | Weather Glass | Rosetta |
| 40615 | Antique Book | Qu |
| 40616 | Copper Coin | Changyu |
| 40617 | Night Light | Luna |
| 40618 | Lunar Tear | 2B, 9S, A2 |
| 40619 | Hugging Pillow | Wanshi |
| 40620 | Iris | Selena |
| 40621 | Audiovisual Terminal | No. 21 |
| 40622 | Marionette | Roland |
| 40623 | Panda Change Purse | Pulao |
| 40624 | Deluxe Picture Book | Haicma |
| 40625 | Notebook and Pen | Noan |
| 40626 | Music Box | Bambinata |
| 40627 | Cloud Comb | Hanying |
| 40628 | Ironclad Boxing Gloves | Noctis |
| 40629 | Gavel | Alisa |
| 40630 | Coffee Cup | Lamia |
| 40631 | Star Accessory | BLACK★ROCK SHOOTER |
| 40632 | "Teddy" | Teddy |
| 40633 | Tactical Sunglasses | Bridget |
| 40634 | Hydrangea Bouquet | Yata |
| 40635 | Copperwood Dice | Ishmael |
| 40636 | Cardistry Poker | Lilith |
| 40637 | "White Box" | Jetavie |
| 40638 | Poetry Collection | Vergil |
| 40639 | Pizza Combo | Dante |
| 40640 | Scissors | Discord |
| 40641 | Weapon Charm | Veronica |
| 40642 | "Morigan" Game Console | Nirvatia |
| 40643 | Vintage Notebook | Helentine |
| 40644 | Black Forest Cake | Kurumi Tokisaki |
| 40645 | A Testament to Triumph | Adelyde |
| 40646 | Pearl Hairpin | Leia |
| 40647 | "Fruit" | Chaos |

## Construct shards

Inver-Shards cap at 999. Extra shards recycle via `ItemSellRequest` (`Item.tsv` `SellForId`/`SellForCount`): A-rank into item 34 (spent in shop 601), S-rank Omniframe into item 35 (spent in AscNet-policy shop 602), and Uniframe into item 48 (spent in AscNet-policy shop 603). Shop 6001 spends Trade Vouchers (102); it is not an item-35 shop.

| ID | Frame | ID | Frame |
| --- | --- | --- | --- |
| 501 | Palefire | 549 | Empyrea |
| 502 | Lotus | 550 | Capriccio |
| 503 | Eclipse | 551 | Dragontoll |
| 504 | Zero | 552 | Starfarer |
| 505 | Storm | 553 | Starveil |
| 506 | Bastion | 554 | Scire |
| 507 | Blast | 555 | Arca |
| 508 | Nightblade | 556 | Stigmata |
| 509 | Brilliance | 557 | Vitrum |
| 512 | Dawn | 558 | Hyperreal |
| 513 | Lux | 559 | Kaleido |
| 514 | Veritas | 560 | Crimson Weave |
| 515 | Pulse | 561 | Zitherwoe |
| 516 | Tenebrion | 562 | Feral |
| 517 | Ember | 563 | Indomitus |
| 521 | Entropy | 564 | Echo |
| 522 | Crimson Abyss | 565 | Lost Lullaby |
| 523 | Luminance | 566 | BLACK★ROCK SHOOTER |
| 528 | Astral | 567 | Epitaph |
| 531 | Silverfang | 568 | Shukra |
| 532 | Plume | 569 | Decryptor |
| 533 | Rozen | 570 | Oblivion |
| 534 | Crocotta | 571 | Ardeo |
| 535 | Rigor | 572 | Solacetune |
| 536 | Pavo | 573 | Lucid Dreamer |
| 537 | Qilin | 574 | Pyroath |
| 538 | Laurel | 575 | Fulgor |
| 539 | Arclight | 576 | Startrail |
| 540 | 2B | 577 | Parhelion |
| 541 | 9S | 578 | Daemonissa |
| 542 | A2 | 579 | Pianissimo |
| 543 | Hypnos | 580 | Daybreak |
| 544 | Tempest | 581 | Geiravor |
| 545 | Glory | 582 | Vergil |
| 546 | XXI | 583 | Dante |
| 547 | Garnet | 584 | Crepuscule |
| 548 | Flambeau | 585 | Secator |
| 586 | Aegis | 587 | Limpidity |
| 588 | Spectre | 589 | Arete |
| 590 | Dirge | 591 | Aeternion |
| 592 | Inverse Crown | 593 | Lacrimosa |
| 594 | Effulgence | 595 | Kurumi Tokisaki |
| 596 | Anabasis | 597 | Fortunaster |
| 598 | Chaos | | |

## CUB parts

Booster Structural Parts cap at 9,999.

| ID | CUB | ID | CUB |
| --- | --- | --- | --- |
| 201 | Yuan Ye | 223 | Snowveil |
| 202 | Noctua | 224 | Corvus |
| 203 | Toniris | 225 | Bramble Angler |
| 204 | Frost Oath | 226 | Diamaton |
| 205 | Seeshell | 227 | Billie |
| 206 | Nitor | 228 | Snow Waltz |
| 207 | Lingya | 229 | Wrathfang |
| 208 | Boreas | 230 | Mirage Blades |
| 209 | Thorny | 231 | Cavaliere |
| 210 | Jet Jaeger | 232 | Noctiluca |
| 211 | Moonhopper | 233 | Scaled Rampart |
| 212 | Shimmer | 234 | Levvi |
| 213 | Punchy | 235 | Beep-Boop |
| 214 | Rainbow | 236 | Buzzling |
| 215 | Motorbolt | 237 | Morigan |
| 216 | Hades Fangs | 238 | Ignis |
| 217 | Dawn Chorus | 239 | Allos |
| 218 | Cetus | 240 | Grand Duke |
| 219 | Shadow Wing | 241 | Patrick |
| 220 | Huiyu | 242 | Zafkiel |
| 221 | Guardrake | 243 | Kelpie |
| 222 | Dreamwing | 244 | Vulpecula |
| 245 | Tyammat | | |

## Dreamhouse Tycoon items (38000001-38000003)

Not bag items: the client reads them from the SkyTower activity data (reward type 39), so `RewardHandler` credits `Player.SkyTower` and pushes `NotifySkyTowerData`. 38000001 Dream Funds (building upgrades; every credit counts for the "Obtain Dream Funds" task, only sales feed the promotion-merit conversion), 38000002 Promotion Merit (staff upgrades; converted from sales at `GoldTransCharaLvUpItemNum` per `GoldTransCharaLvUpItemBase` produced gold), 38000003 Dispatch Order (speed-up, cap 999999; 3 at first entry, `AccelerateDailyNum` per daily reset).

## Manual shop refresh costs

`RefreshShopRequest` spends the selected catalog's `RefreshCostId` and `RefreshCostCount`, using the same inventory spend path (including Black Card balance handling) as purchases. It grants no item. Existing curated shops do not enable manual refresh; no currency or price has been invented to enable them.
