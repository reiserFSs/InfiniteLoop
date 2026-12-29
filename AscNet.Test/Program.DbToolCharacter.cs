using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using AscNet.Common.Database;
using AscNet.Common.Database.Transfer;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer;
using AscNet.SDKServer.Controllers;
using AscNet.Table.V2.share.partner;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AscNet.Test
{
    internal partial class Program
    {
        /// <summary>
        /// The character screen of the database tool: skill levels stay under the game's cap, the skill in use switches the way
        /// the game switches it, gear moves between characters as the game moves it, resonance takes only what the slot's pool
        /// holds, CUBs follow their tables, and every step undoes (the write gate is checked once for every route).
        /// </summary>
        private static async Task ValidateDbToolCharacter()
        {
            IMongoDatabase db = AscNet.Common.Common.db;
            long uid = 1_910_000_000 + Random.Shared.Next(1, 1_000_000);
            Player player = CreateDrawCompatibilityPlayer(uid);
            Character character = CreateDrawCompatibilityCharacter(uid);
            Inventory inventory = CreateDrawCompatibilityInventory(uid, [new Item { Id = Inventory.Coin, Count = 100 }]);
            await using DbToolProbe t = await DbToolProbe.Start(uid, "dbtool-character", player, character, inventory);
            {
                HttpClient client = t.Client;
                Task<JsonNode> Get(string path) => t.Get(path);
                Task Ok(string path, JsonObject body, string name) => t.Ok(path, body, name);
                Task Refused(string path, JsonObject body, HttpStatusCode expected, string code, string name) => t.Refused(path, body, expected, code, name);
                async Task<JsonNode> Detail(uint id) => (await Get($"/dbtool/api/character?uid={uid}&id={id}"))["character"]!;
                Character Saved() => Character.collection.Find(x => x.Uid == uid).First();

                // A full roster and every piece of equipment, through the build-up steps the player page already has.
                await Ok("/player/character/all", new JsonObject(), "every character is added");
                await Ok("/player/equip/all", new JsonObject(), "every equipment is added");
                Character roster = Saved();

                // ---- skills ----
                // A character whose skill groups include a choice, and one with awaken skills, picked from the real tables.
                CharacterData chooser = roster.Characters.First(c => c.SkillList.Any(skill =>
                    Character.ResolveCharacterSkillIdsForGroupId(GroupOfSkill(skill.Id)).Count > 1));
                await Ok("/player/character/max", new JsonObject { ["id"] = chooser.Id }, "the character is maxed first");
                JsonNode view = await Detail(chooser.Id);
                JsonArray skills = view["skills"]!.AsArray();
                AssertEqual(true, skills.Count > 0, "the screen lists the character's skill groups");
                JsonNode plain = skills.First(s => s!["unlocked"]!.GetValue<bool>() && s["cap"]!.GetValue<int>() >= 2)!;
                int plainSkill = plain["skillId"]!.GetValue<int>();
                int cap = plain["cap"]!.GetValue<int>();
                AssertEqual(true, cap <= Character.SkillEffectMaxLevel(plainSkill) || Character.SkillEffectMaxLevel(plainSkill) == 0,
                    "the cap shown never passes the client's skill effect table");
                await Refused("/character/skill", new JsonObject { ["id"] = chooser.Id, ["skillId"] = plainSkill, ["level"] = cap + 1 },
                    HttpStatusCode.BadRequest, "not-allowed", "a level above the cap");
                await Refused("/character/skill", new JsonObject { ["id"] = chooser.Id, ["skillId"] = plainSkill, ["level"] = 0 },
                    HttpStatusCode.BadRequest, "not-allowed", "level 0");
                await Ok("/character/skill", new JsonObject { ["id"] = chooser.Id, ["skillId"] = plainSkill, ["level"] = 1 }, "a skill is set to 1");
                AssertEqual(1, Saved().Characters.First(c => c.Id == chooser.Id).SkillList.First(s => s.Id == (uint)plainSkill).Level, "the level is saved");

                // Undo puts the level back.
                JsonArray history = (await Get("/dbtool/api/history"))["items"]!.AsArray();
                JsonNode skillEntry = history.First(x => x!["collection"]!.GetValue<string>() == "characters"
                    && x["note"]!.GetValue<string>().Contains($"skill {plainSkill} level 1"))!;
                AssertEqual(HttpStatusCode.OK, (await client.PostAsync("/dbtool/api/history/undo",
                    new StringContent(new JsonObject { ["id"] = skillEntry["id"]!.GetValue<string>() }.ToJsonString(), Encoding.UTF8, "application/json"))).StatusCode,
                    "the skill change is undone");
                AssertEqual(plain["level"]!.GetValue<int>(), Saved().Characters.First(c => c.Id == chooser.Id).SkillList.First(s => s.Id == (uint)plainSkill).Level,
                    "the level is back");

                // The skill in use switches inside its group and keeps the level, as CharacterSwitchSkillRequest does.
                JsonNode choice = (await Detail(chooser.Id))["skills"]!.AsArray()
                    .First(s => s!["unlocked"]!.GetValue<bool>() && s["options"]!.AsArray().Count > 1)!;
                int current = choice["skillId"]!.GetValue<int>();
                int other = choice["options"]!.AsArray().Select(o => o!["id"]!.GetValue<int>()).First(id => id != current);
                await Ok("/character/skill/switch", new JsonObject { ["id"] = chooser.Id, ["skillId"] = other }, "the other skill of the group is chosen");
                CharacterSkill switched = Saved().Characters.First(c => c.Id == chooser.Id).SkillList.Single(s =>
                    choice["options"]!.AsArray().Any(o => o!["id"]!.GetValue<int>() == (int)s.Id));
                AssertEqual((uint)other, switched.Id, "the group now uses the other skill");
                AssertEqual(choice["level"]!.GetValue<int>(), switched.Level, "the level stays");
                await Refused("/character/skill/switch", new JsonObject { ["id"] = chooser.Id, ["skillId"] = 999_999 },
                    HttpStatusCode.BadRequest, "not-allowed", "a skill that is no option");

                // ---- skill ceiling: past normal play's 18 up to 35 with bonuses counted ----
                {
                    JsonNode deep = (await Detail(chooser.Id))["skills"]!.AsArray().First(s => s!["unlocked"]!.GetValue<bool>()
                        && s["ceiling"]!.GetValue<int>() == 35 && s["cap"]!.GetValue<int>() >= 2)!;
                    int deepSkill = deep["skillId"]!.GetValue<int>();
                    int deepCap = deep["cap"]!.GetValue<int>();
                    int deepBonus = deep["bonus"]!.GetValue<int>();
                    AssertEqual(deepBonus, deep["bonusResonance"]!.GetValue<int>() + deep["bonusOverrun"]!.GetValue<int>() + deep["bonusBorderPact"]!.GetValue<int>(),
                        "the bonus is the sum of its sources");
                    AssertEqual(35 - deepBonus, deepCap, "the base cap is 35 minus the bonuses");
                    AssertEqual(true, deepCap > Character.SkillUpgradeTerminalLevel(deepSkill) || deepBonus > 35 - Character.SkillUpgradeTerminalLevel(deepSkill) - 1,
                        "the cap goes past normal play's upgrade terminal");
                    await Ok("/character/skill", new JsonObject { ["id"] = chooser.Id, ["skillId"] = deepSkill, ["level"] = deepCap }, "a skill goes to its cap");
                    JsonNode atCap = (await Detail(chooser.Id))["skills"]!.AsArray().First(s => s!["skillId"]?.GetValue<int>() == deepSkill)!;
                    AssertEqual(35, atCap["level"]!.GetValue<int>() + atCap["bonus"]!.GetValue<int>(), "base + bonuses reach 35 exactly");
                    await Refused("/character/skill", new JsonObject { ["id"] = chooser.Id, ["skillId"] = deepSkill, ["level"] = deepCap + 1 },
                        HttpStatusCode.BadRequest, "not-allowed", "one past 35 with bonuses");

                    // The login path keeps a level above 18 (it only clamps to the client's last effect row).
                    Character reloaded = Character.FromUid(uid, Player.collection.Find(x => x.PlayerData.Id == uid).First().GatherRewards);
                    AssertEqual(deepCap, reloaded.Characters.First(c => c.Id == chooser.Id).SkillList.First(s => s.Id == (uint)deepSkill).Level,
                        "the edited level survives the login normalization");

                    // Max all skills: every unlocked skill ends at its ceiling with the bonuses counted, never above it.
                    await Ok("/character/skill/max", new JsonObject { ["id"] = chooser.Id }, "all skills are maxed");
                    foreach (JsonNode s in (await Detail(chooser.Id))["skills"]!.AsArray().Where(s => s!["unlocked"]!.GetValue<bool>()).Select(s => s!))
                    {
                        int ceil = s["ceiling"]!.GetValue<int>();
                        if (ceil <= 0)
                            continue;
                        int total = s["level"]!.GetValue<int>() + s["bonus"]!.GetValue<int>();
                        AssertEqual(true, total <= Math.Max(ceil, 1 + s["bonus"]!.GetValue<int>()), $"skill {s["skillId"]}: {total} within ceiling {ceil}");
                        if (ceil - s["bonus"]!.GetValue<int>() >= 1)
                            AssertEqual(ceil, total, $"skill {s["skillId"]}: max reaches the ceiling {ceil}");
                    }
                }

                // ---- the rule itself: each bonus source, a table ending below 35, and Border Pact raised later ----
                {
                    List<AscNet.Table.V2.share.character.skill.CharacterSkillLevelEffectTable> effects =
                        AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.character.skill.CharacterSkillLevelEffectTable>();
                    int shortSkill = effects.GroupBy(r => r.SkillId).First(g => g.Max(r => r.Level) is > 1 and < 35).Key;
                    int shortMax = Character.SkillEffectMaxLevel(shortSkill);
                    AssertEqual(shortMax, Character.SkillLevelCeiling(shortSkill), "a table ending below 35 is that skill's ceiling");
                    CharacterData bare = new() { Id = 1, SkillList = [new CharacterSkill { Id = (uint)shortSkill, Level = 1 }] };
                    AssertEqual(shortMax, Character.EditingSkillCap([], bare, shortSkill), "with no bonus the cap is the table's end");

                    AscNet.Table.V2.share.equip.WeaponOverrunTable lift = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.equip.WeaponOverrunTable>()
                        .First(r => r.UpSkillGroupId > 0 && r.UpSkillGroupLevel > 0 && Character.ResolveCharacterSkillIdsForGroupId(r.UpSkillGroupId).Count > 0
                            && Character.SkillLevelCeiling((int)Character.ResolveCharacterSkillIdsForGroupId(r.UpSkillGroupId)[0]) == 35);
                    int liftSkill = (int)Character.ResolveCharacterSkillIdsForGroupId(lift.UpSkillGroupId)[0];
                    uint holder = lift.CharacterId > 0 ? (uint)lift.CharacterId : 1;
                    CharacterData probe = new() { Id = holder, SkillList = [new CharacterSkill { Id = (uint)liftSkill, Level = 20 }] };
                    List<EquipData> gear =
                    [
                        new EquipData { Id = 1, TemplateId = (uint)lift.WeaponId, CharacterId = (int)holder, Level = 1,
                            WeaponOverrunData = new WeaponOverrunData { Level = lift.Level, ActiveSuits = [] } },
                        new EquipData { Id = 2, TemplateId = 1, CharacterId = (int)holder, Level = 1, ResonanceInfo =
                            [new ResonanceInfo { Slot = 1, Type = EquipResonanceType.CharacterSkill, CharacterId = (int)holder, TemplateId = liftSkill }] },
                    ];
                    Character.SkillBonus parts = Character.SkillBonusParts(gear, probe, liftSkill, new Dictionary<int, int> { [liftSkill] = 2 });
                    AssertEqual(1, parts.Resonance, "a character-skill resonance adds 1");
                    AssertEqual(true, parts.Overrun >= lift.UpSkillGroupLevel, "the weapon overclock adds its UpSkillGroupLevel");
                    AssertEqual(2, parts.BorderPact, "Border Pact adds its CharacterSkillPlus");
                    AssertEqual(35 - parts.Total, Character.EditingSkillCap(gear, probe, liftSkill, new Dictionary<int, int> { [liftSkill] = 2 }),
                        "the cap is 35 minus every source");

                    // A Border Pact garrison made after the skill was raised: battle gets only what still fits under 35.
                    int gearBonus = Character.SkillBonusLevels(gear, probe, liftSkill);
                    probe.SkillList[0].Level = 35 - gearBonus - 1;
                    Dictionary<int, int> battle = Character.ClampSkillPlus(gear, probe, new Dictionary<int, int> { [liftSkill] = 3 });
                    AssertEqual(1, battle.GetValueOrDefault(liftSkill), "Border Pact is lowered to the room left under 35");
                    probe.SkillList[0].Level = 35 - gearBonus;
                    AssertEqual(0, Character.ClampSkillPlus(gear, probe, new Dictionary<int, int> { [liftSkill] = 3 }).GetValueOrDefault(liftSkill),
                        "no Border Pact level when the skill is already at 35");
                }

                // Awakening: a group goes to a level within its own maximum; max opens what it can.
                CharacterData awakener = roster.Characters.First(c =>
                    AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.character.enhanceskill.EnhanceSkillTable>().Any(row => row.CharacterId == c.Id));
                {
                    await Ok("/player/character/max", new JsonObject { ["id"] = awakener.Id }, "the awakening character is maxed");
                    JsonNode awaken = (await Detail(awakener.Id))["awaken"]!.AsArray().First(g => g!["unlocked"]!.GetValue<bool>())!;
                    int groupId = awaken["groupId"]!.GetValue<int>();
                    int max = awaken["max"]!.GetValue<int>();
                    await Refused("/character/awaken", new JsonObject { ["id"] = awakener.Id, ["groupId"] = groupId, ["level"] = max + 1 },
                        HttpStatusCode.BadRequest, "not-allowed", "an awaken level above its maximum");
                    await Ok("/character/awaken", new JsonObject { ["id"] = awakener.Id, ["groupId"] = groupId, ["level"] = 1 }, "an awaken group is set to 1");
                    AssertEqual(1, (await Detail(awakener.Id))["awaken"]!.AsArray().First(g => g!["groupId"]!.GetValue<int>() == groupId)!["level"]!.GetValue<int>(),
                        "the awaken level is saved");
                    await Ok("/character/awaken/max", new JsonObject { ["id"] = awakener.Id }, "awakening is maxed");
                    AssertEqual(max, (await Detail(awakener.Id))["awaken"]!.AsArray().First(g => g!["groupId"]!.GetValue<int>() == groupId)!["level"]!.GetValue<int>(),
                        "max puts it back at its maximum");
                }

                // ---- gear ----
                uint wearer = chooser.Id;
                JsonArray memories = (await Get($"/dbtool/api/character/gear/candidates?uid={uid}&id={wearer}&site=1"))["items"]!.AsArray();
                AssertEqual(true, memories.Count >= 2, "the slot lists memories the character can wear");
                // Two memories that share a slot in the game's sense (same site and type), so the second displaces the first.
                IGrouping<int, JsonNode> sameSlot = memories.Select(m => m!)
                    .GroupBy(m => Character.ResolveEquipTemplate(m["templateId"]!.GetValue<uint>())!.Type).First(g => g.Count() >= 2);
                uint memoryA = sameSlot.ElementAt(0)["id"]!.GetValue<uint>();
                uint memoryB = sameSlot.ElementAt(1)["id"]!.GetValue<uint>();
                await Ok("/character/gear", new JsonObject { ["id"] = wearer, ["equipId"] = memoryA }, "a memory is worn");
                AssertEqual((int)wearer, Saved().Equips.First(e => e.Id == memoryA).CharacterId, "the memory is on the character");
                await Ok("/character/gear", new JsonObject { ["id"] = wearer, ["equipId"] = memoryB }, "another memory replaces it");
                AssertEqual(0, Saved().Equips.First(e => e.Id == memoryA).CharacterId, "the first memory comes off");
                AssertEqual((int)wearer, Saved().Equips.First(e => e.Id == memoryB).CharacterId, "the second memory is on");
                await Ok("/character/gear/off", new JsonObject { ["equipId"] = memoryB }, "the memory is taken off");
                AssertEqual(0, Saved().Equips.First(e => e.Id == memoryB).CharacterId, "and is no longer worn");

                // A weapon cannot come off, only swap; taking another character's weapon gives them this one.
                EquipData myWeapon = Saved().Equips.First(e => e.CharacterId == (int)wearer && Character.ResolveEquipTemplate(e.TemplateId)?.Site == 0);
                await Refused("/character/gear/off", new JsonObject { ["equipId"] = myWeapon.Id }, HttpStatusCode.BadRequest, "not-allowed", "taking a weapon off");
                // Two characters of one weapon type, each holding a weapon either could wear: taking the other's weapon hands them this one.
                List<AscNet.Table.V2.share.character.CharacterTable> characterRows = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.character.CharacterTable>();
                Character gearNow = Saved();
                EquipData? SharedWeapon(uint characterId) => gearNow.Equips.FirstOrDefault(e => e.CharacterId == (int)characterId
                    && Character.ResolveEquipTemplate(e.TemplateId) is { Site: 0, CharacterId: 0 });
                (uint Taker, uint Giver) pair = gearNow.Characters.Where(c => SharedWeapon(c.Id) is not null)
                    .GroupBy(c => characterRows.First(r => r.Id == c.Id).EquipType).Where(g => g.Count() >= 2)
                    .Select(g => (g.ElementAt(0).Id, g.ElementAt(1).Id)).FirstOrDefault();
                AssertEqual(true, pair.Taker != 0, "two characters wear weapons of the same type");
                EquipData takerWeapon = SharedWeapon(pair.Taker)!;
                EquipData giverWeapon = SharedWeapon(pair.Giver)!;
                await Ok("/character/gear", new JsonObject { ["id"] = pair.Taker, ["equipId"] = giverWeapon.Id }, "another character's weapon is taken");
                AssertEqual((int)pair.Taker, Saved().Equips.First(e => e.Id == giverWeapon.Id).CharacterId, "the weapon moved");
                AssertEqual((int)pair.Giver, Saved().Equips.First(e => e.Id == takerWeapon.Id).CharacterId, "the other character got the replaced weapon");

                // Level and breakthrough stay inside the tables.
                EquipData weapon = Saved().Equips.First(e => e.CharacterId == (int)wearer && Character.ResolveEquipTemplate(e.TemplateId)?.Site == 0);
                await Refused("/equip/progress", new JsonObject { ["equipId"] = weapon.Id, ["breakthrough"] = 99 }, HttpStatusCode.BadRequest, "not-allowed", "an unknown breakthrough");
                await Ok("/equip/progress", new JsonObject { ["equipId"] = weapon.Id, ["breakthrough"] = 0, ["level"] = 1 }, "the weapon is reset");
                AssertEqual(1, Saved().Equips.First(e => e.Id == weapon.Id).Level, "the weapon level is saved");

                // Resonance takes only what the slot's pool holds for the wearer.
                EquipData resonant = Saved().Equips.First(e => e.CharacterId == (int)wearer && Character.ResolveEquipTemplate(e.TemplateId)?.Site == 0);
                JsonArray choices = (await Get($"/dbtool/api/equip/resonance?uid={uid}&equipId={resonant.Id}&slot=1"))["items"]!.AsArray();
                AssertEqual(true, choices.Count > 0, "the weapon's first resonance slot has choices");
                {
                    JsonNode pick = choices[0]!;
                    await Ok("/equip/resonance", new JsonObject { ["equipId"] = resonant.Id, ["slot"] = 1, ["kind"] = pick["kind"]!.GetValue<string>(),
                        ["resonanceId"] = pick["id"]!.GetValue<int>() }, "a pool entry is set");
                    AssertEqual(pick["id"]!.GetValue<int>(), Saved().Equips.First(e => e.Id == resonant.Id).ResonanceInfo.Single(r => r.Slot == 1).TemplateId,
                        "the resonance is saved");
                    await Refused("/equip/resonance", new JsonObject { ["equipId"] = resonant.Id, ["slot"] = 1, ["kind"] = pick["kind"]!.GetValue<string>(),
                        ["resonanceId"] = 987_654 }, HttpStatusCode.BadRequest, "not-allowed", "an entry outside the pool");
                    await Ok("/equip/resonance", new JsonObject { ["equipId"] = resonant.Id, ["slot"] = 1, ["kind"] = "clear" }, "the slot is emptied");
                    AssertEqual(false, Saved().Equips.First(e => e.Id == resonant.Id).ResonanceInfo.Any(r => r.Slot == 1), "the slot is empty");
                }
                await Refused("/equip/resonance", new JsonObject { ["equipId"] = resonant.Id, ["slot"] = 9, ["kind"] = "clear" },
                    HttpStatusCode.BadRequest, "not-allowed", "a slot the equipment does not have");

                // Outfits: the character's own unlocked outfit is worn; another character's is refused.
                long ownOutfit = (await Detail(wearer))["fashions"]!.AsArray().Select(f => f!["id"]!.GetValue<long>()).First();
                await Ok("/character/fashion", new JsonObject { ["id"] = wearer, ["fashionId"] = ownOutfit }, "an unlocked outfit is worn");
                AssertEqual((uint)ownOutfit, Saved().Characters.First(c => c.Id == wearer).FashionId, "the outfit is saved");
                long foreign = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.fashion.FashionTable>().First(f => f.CharacterId != (int)wearer && f.CharacterId > 0).Id;
                await Refused("/character/fashion", new JsonObject { ["id"] = wearer, ["fashionId"] = foreign }, HttpStatusCode.BadRequest, "not-allowed", "another character's outfit");

                // ---- CUBs ----
                int template = (await Get("/dbtool/api/partners/catalog"))["items"]!.AsArray()[0]!["id"]!.GetValue<int>();
                await Ok("/partner", new JsonObject { ["templateId"] = template }, "a CUB is added");
                await Ok("/partner", new JsonObject { ["templateId"] = template }, "a second CUB is added");
                await Refused("/partner", new JsonObject { ["templateId"] = 1 }, HttpStatusCode.BadRequest, "bad-partner", "an unknown CUB");
                JsonArray partners = (await Get($"/dbtool/api/partners?uid={uid}"))["items"]!.AsArray();
                AssertEqual(2, partners.Count, "both CUBs are listed");
                int cubA = partners[0]!["id"]!.GetValue<int>();
                int cubB = partners[1]!["id"]!.GetValue<int>();
                int limit = partners[0]!["levelLimit"]!.GetValue<int>();
                await Refused("/partner/set", new JsonObject { ["partnerId"] = cubA, ["level"] = limit + 1 }, HttpStatusCode.BadRequest, "not-allowed", "a CUB level above its overclock limit");
                await Ok("/partner/max", new JsonObject { ["partnerId"] = cubA }, "a CUB is maxed");
                JsonNode maxedCub = (await Get($"/dbtool/api/partners?uid={uid}"))["items"]!.AsArray().First(p => p!["id"]!.GetValue<int>() == cubA)!;
                AssertEqual(maxedCub["breakthroughs"]!.AsArray().Max(x => x!.GetValue<int>()), maxedCub["breakthrough"]!.GetValue<int>(), "the overclock is the highest");
                AssertEqual(maxedCub["levelLimit"]!.GetValue<int>(), maxedCub["level"]!.GetValue<int>(), "the level is that overclock's limit");
                int maxBreakthrough = maxedCub["breakthrough"]!.GetValue<int>();
                int previousCaps = TableReaderV2.Parse<PartnerBreakThroughTable>()
                    .Where(row => row.PartnerId == template && row.BreakTimes < maxBreakthrough).Sum(row => row.LevelLimit);
                AssertEqual(0, partners[0]!["star"]!.GetValue<int>(), "a new CUB has no evolution stars");
                AssertEqual(partners[0]!["level"]!.GetValue<int>(), partners[0]!["enhancementLevel"]!.GetValue<int>(), "a new CUB has only its current level");
                AssertEqual(previousCaps + maxedCub["level"]!.GetValue<int>(), maxedCub["enhancementLevel"]!.GetValue<int>(), "maxed CUB includes the past overclock caps");
                Character withProgress = Saved();
                PartnerData partlyEvolved = withProgress.Partners.First(p => p.Id == cubB);
                PartnerQualityTable midQuality = TableReaderV2.Parse<PartnerQualityTable>()
                    .First(row => row.PartnerId == template && row.Quality < 6 && row.StarCostChipCount.Count(cost => cost > 0) >= 2);
                partlyEvolved.Quality = midQuality.Quality;
                partlyEvolved.StarSchedule = midQuality.StarCostChipCount.First(cost => cost > 0);
                withProgress.SaveChecked();
                JsonNode progressed = (await Get($"/dbtool/api/partners?uid={uid}"))["items"]!.AsArray().Single(p => p!["id"]!.GetValue<int>() == cubB)!;
                AssertEqual(1, progressed["star"]!.GetValue<int>(), "the first authored threshold displays one star");
                AssertEqual(true, maxedCub["skills"]!.AsArray().All(s => s!["level"]!.GetValue<int>() == s["max"]!.GetValue<int>()), "every CUB skill is at its maximum");
                JsonNode cubSkill = maxedCub["skills"]!.AsArray()[0]!;
                await Refused("/partner/skill", new JsonObject { ["partnerId"] = cubA, ["skillId"] = cubSkill["id"]!.GetValue<int>(), ["level"] = cubSkill["max"]!.GetValue<int>() + 1 },
                    HttpStatusCode.BadRequest, "not-allowed", "a CUB skill above its maximum");
                await Ok("/partner/carry", new JsonObject { ["partnerId"] = cubA, ["id"] = wearer }, "a CUB goes with the character");
                AssertEqual((int)wearer, Saved().Partners.First(p => p.Id == cubA).CharacterId, "the CUB is with the character");
                await Ok("/partner/carry", new JsonObject { ["partnerId"] = cubB, ["id"] = wearer }, "the other CUB takes its place");
                AssertEqual((int)wearer, Saved().Partners.First(p => p.Id == cubB).CharacterId, "the second CUB is with the character");
                AssertEqual(0, Saved().Partners.First(p => p.Id == cubA).CharacterId, "the first CUB went back");
                AssertEqual(cubB, (await Detail(wearer))["partner"]!["id"]!.GetValue<int>(), "the character screen shows the CUB");
                JsonObject removeA = new() { ["partnerId"] = cubA };
                await Refused("/partner/remove", new JsonObject { ["partnerId"] = cubB }, HttpStatusCode.BadRequest, "not-allowed", "a worn CUB cannot be removed");
                await Ok("/partner/lock", new JsonObject { ["partnerId"] = cubA, ["locked"] = true }, "a CUB is locked");
                await Refused("/partner/remove", removeA, HttpStatusCode.BadRequest, "not-allowed", "a locked CUB cannot be removed");
                await Ok("/partner/lock", new JsonObject { ["partnerId"] = cubA, ["locked"] = false }, "a CUB is unlocked");
                Player savedPlayer = Player.TryFromPlayerId(uid)!;
                savedPlayer.TeamPrefabs.Add(new TeamPrefabData { PartnerData = new() { [0] = new TeamPrefabPartnerData { PartnerId = cubA } } });
                savedPlayer.SaveChecked();
                await Refused("/partner/remove", removeA, HttpStatusCode.BadRequest, "not-allowed", "a saved team's CUB cannot be removed");
                savedPlayer.TeamPrefabs.Clear();
                savedPlayer.SaveChecked();
                await Ok("/partner/remove", removeA, "an unworn CUB is removed");
                AssertEqual(cubB, Saved().Partners.Single().Id, "only the selected CUB is removed");
                JsonNode removedEntry = (await Get("/dbtool/api/history"))["items"]!.AsArray().First(x =>
                    x!["collection"]!.GetValue<string>() == "characters" && x["note"]!.GetValue<string>().Contains($"CUB #{cubA} removed"))!;
                await t.Undo(removedEntry, "removing a CUB can be undone");
                AssertEqual(true, Saved().Partners.Any(p => p.Id == cubA), "undo restores the removed CUB");
            }
        }

        private static int GroupOfSkill(uint skillId) =>
            AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.character.skill.CharacterSkillGroupTable>()
                .Find(group => group.SkillId.Contains((int)skillId))?.Id ?? 0;
    }
}
