using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using AscNet.Common.Database;
using AscNet.Common.Database.Transfer;
using AscNet.Common.MsgPack;
using AscNet.GameServer;
using AscNet.SDKServer.Controllers;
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
        /// The equipment screens: the list holds every piece, locks protect pieces from dismantling and removal, bulk steps
        /// refuse a batch with a worn, locked or team piece, hypertune follows the game's rule (resonance in the slot, the memory
        /// at its maximum), overrun suits can be taken off except the chosen one, a CUB wears skills within its quality's slots,
        /// history notes and refusals come back as kinds the page can translate, and every step undoes.
        /// </summary>
        private static async Task ValidateDbToolGear()
        {
            ValidateToolText();

            IMongoDatabase db = AscNet.Common.Common.db;
            long uid = 1_920_000_000 + Random.Shared.Next(1, 1_000_000);
            Player player = CreateDrawCompatibilityPlayer(uid);
            Character character = CreateDrawCompatibilityCharacter(uid);
            Inventory inventory = CreateDrawCompatibilityInventory(uid, [new Item { Id = Inventory.Coin, Count = 100 }]);
            await using DbToolProbe t = await DbToolProbe.Start(uid, "dbtool-gear", player, character, inventory);
            {
                HttpClient client = t.Client;
                Task<JsonNode> Get(string path) => t.Get(path);
                Task<JsonNode> Ok(string path, JsonObject body, string name) => t.Ok(path, body, name);
                Task<JsonNode> Refused(string path, JsonObject body, HttpStatusCode status, string code, string name, string? detailKind = null) => t.Refused(path, body, status, code, name, detailKind);
                Character Saved() => Character.collection.Find(x => x.Uid == uid).First();
                JsonArray Ids(params uint[] ids) => new(ids.Select(id => (JsonNode)JsonValue.Create(id)).ToArray());

                await Ok("/player/character/all", new JsonObject(), "every character is added");
                await Ok("/player/equip/all", new JsonObject(), "every piece of equipment is added");

                // ---- the list ----
                JsonNode list = (await Get($"/dbtool/api/gear?uid={uid}"))["gear"]!;
                JsonArray items = list["items"]!.AsArray();
                AssertEqual(Saved().Equips.Count(e => Character.ResolveEquipTemplate(e.TemplateId) is not null), items.Count, "the list holds every piece");
                AssertEqual(true, items.Any(x => x!["kind"]!.GetValue<string>() == "weapon") && items.Any(x => x!["kind"]!.GetValue<string>() == "memory"),
                    "weapons and memories are both listed");
                AssertEqual(true, list["wearers"]!.AsArray().Count > 0, "the characters who wear something are listed for the filter");
                JsonNode pistol = items.First(x => x!["templateId"]!.GetValue<uint>() == 2013001)!;
                AssertEqual("Dual Guns", pistol["weaponType"]?.GetValue<string>(), "weapon category comes from the equipment table");
                AssertEqual(Character.ResolveEquipTemplate(2013001)!.Star, pistol["star"]!.GetValue<int>(), "the list exposes the actual display stars");

                uint[] loose = items.Where(x => x!["characterId"]!.GetValue<int>() == 0 && x["kind"]!.GetValue<string>() == "memory"
                        && !x["inTeam"]!.GetValue<bool>())
                    .Select(x => x!["id"]!.GetValue<uint>()).Take(6).ToArray();
                AssertEqual(6, loose.Length, "there are unworn memories to work with");
                uint worn = items.First(x => x!["characterId"]!.GetValue<int>() != 0)!["id"]!.GetValue<uint>();

                // ---- lock ----
                await Ok("/gear/lock", new JsonObject { ["ids"] = Ids(loose[0], loose[1]), ["locked"] = true }, "two pieces are locked");
                AssertEqual(true, Saved().Equips.Where(e => e.Id == loose[0] || e.Id == loose[1]).All(e => e.IsLock), "both are locked");
                Character beforeBulk = Saved();
                await Refused("/gear/remove", new JsonObject { ["ids"] = Ids(loose[0], loose[2]) }, HttpStatusCode.BadRequest, "not-allowed",
                    "removing a batch with a locked piece", "err.locked");
                await Refused("/gear/dismantle", new JsonObject { ["ids"] = Ids(loose[1]) }, HttpStatusCode.BadRequest, "not-allowed",
                    "dismantling a locked piece", "err.locked");
                await Refused("/gear/remove", new JsonObject { ["ids"] = Ids(worn) }, HttpStatusCode.BadRequest, "not-allowed", "removing a worn piece", "err.worn");
                await Refused("/gear/remove", new JsonObject { ["ids"] = new JsonArray() }, HttpStatusCode.BadRequest, "missing", "an empty batch");
                AssertEqual(beforeBulk.ToBsonDocument().ToJson(), Saved().ToBsonDocument().ToJson(), "a refused batch changes nothing");

                // Undo of the lock puts both back.
                JsonArray history = (await Get("/dbtool/api/history"))["items"]!.AsArray();
                JsonNode lockEntry = history.First(x => x!["note"]?.GetValue<string>() == $"player {uid}: locked 2 equipment")!;
                AssertEqual("equips.lock", lockEntry["text"]!["kind"]!.GetValue<string>(), "the lock note carries its kind");
                AssertEqual("2", lockEntry["text"]!["args"]!["count"]!.GetValue<string>(), "and its count");
                AssertEqual(HttpStatusCode.OK, (await client.PostAsync("/dbtool/api/history/undo",
                    new StringContent(new JsonObject { ["id"] = lockEntry["id"]!.GetValue<string>() }.ToJsonString(), Encoding.UTF8, "application/json"))).StatusCode,
                    "the lock is undone");
                AssertEqual(false, Saved().Equips.Where(e => e.Id == loose[0] || e.Id == loose[1]).Any(e => e.IsLock), "both are unlocked again");

                // ---- bulk max, remove and dismantle ----
                await Ok("/gear/max", new JsonObject { ["ids"] = Ids(loose[2], loose[3]) }, "two pieces are maxed");
                JsonArray maxedRows = (await Get($"/dbtool/api/gear?uid={uid}"))["gear"]!["items"]!.AsArray();
                foreach (EquipData equip in Saved().Equips.Where(e => e.Id == loose[2] || e.Id == loose[3]))
                {
                    int top = AscNet.GameServer.Game.PlayerBuild.MaxBreakthrough(equip.TemplateId);
                    AssertEqual(top, equip.Breakthrough, "the breakthrough is the highest");
                    AssertEqual(Character.ResolveEquipBreakThrough(equip.TemplateId, top)!.LevelLimit, equip.Level, "the level is its limit");
                    JsonNode maxed = maxedRows.First(x => x!["id"]!.GetValue<uint>() == equip.Id)!;
                    int cumulative = equip.Level + Enumerable.Range(0, top).Sum(stage => Character.ResolveEquipBreakThrough(equip.TemplateId, stage)!.LevelLimit);
                    AssertEqual(cumulative, maxed["enhancementLevel"]!.GetValue<int>(), "the list includes completed breakthrough levels");
                    AssertEqual<string?>(null, maxed["weaponType"]?.GetValue<string>(), "memories have no weapon category");
                }
                await Ok("/gear/remove", new JsonObject { ["ids"] = Ids(loose[4]) }, "an unworn piece is removed");
                AssertEqual(false, Saved().Equips.Any(e => e.Id == loose[4]), "it is gone");
                long itemsBefore = Inventory.collection.Find(x => x.Uid == uid).First().Items.Sum(i => (long)i.Count);
                await Ok("/gear/dismantle", new JsonObject { ["ids"] = Ids(loose[5]) }, "an unworn piece is dismantled");
                AssertEqual(false, Saved().Equips.Any(e => e.Id == loose[5]), "the dismantled piece is gone");
                AssertEqual(true, Inventory.collection.Find(x => x.Uid == uid).First().Items.Sum(i => (long)i.Count) > itemsBefore,
                    "dismantling gives materials back, as in the game");

                // ---- hypertune: a worn memory with a resonance, at its maximum ----
                uint wearer = Saved().Characters.First().Id;
                EquipData tunable = Saved().Equips.First(e => e.CharacterId == 0 && Character.ResolveEquipTemplate(e.TemplateId) is { Site: > 0 }
                    && AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.equip.EquipAwakeTable>().Any(r => r.Id == e.TemplateId)
                    && !e.IsLock && e.Id != loose[2] && e.Id != loose[3]);
                await Ok("/character/gear", new JsonObject { ["id"] = wearer, ["equipId"] = tunable.Id }, "the memory is worn");
                await Ok("/equip/progress", new JsonObject { ["equipId"] = tunable.Id, ["breakthrough"] = 0, ["level"] = 1 }, "the memory starts low");
                JsonArray resonances = (await Get($"/dbtool/api/equip/resonance?uid={uid}&equipId={tunable.Id}&slot=1"))["items"]!.AsArray();
                JsonNode attrib = resonances.First(r => r!["kind"]!.GetValue<string>() == "attrib")!;
                await Ok("/equip/resonance", new JsonObject { ["equipId"] = tunable.Id, ["slot"] = 1, ["kind"] = "attrib", ["resonanceId"] = attrib["id"]!.GetValue<int>() },
                    "slot 1 gets a resonance");
                await Refused("/gear/hypertune", new JsonObject { ["equipId"] = tunable.Id, ["slot"] = 1, ["on"] = true }, HttpStatusCode.BadRequest, "not-allowed",
                    "hypertuning below the maximum", "err.awakeNotMax");
                await Ok("/player/equip/max", new JsonObject { ["equipId"] = tunable.Id }, "the memory is maxed");
                // Max hypertunes the resonated slot itself; take it back, then turn it on by hand.
                AssertEqual(true, Saved().Equips.First(e => e.Id == tunable.Id).AwakeSlotList.Any(v => Convert.ToInt32(v) == 1), "max hypertunes the slot with a resonance");
                await Ok("/gear/hypertune", new JsonObject { ["equipId"] = tunable.Id, ["slot"] = 1, ["on"] = false }, "the hypertune is taken back");
                AssertEqual(false, Saved().Equips.First(e => e.Id == tunable.Id).AwakeSlotList.Any(v => Convert.ToInt32(v) == 1), "slot 1 is not hypertuned");
                await Ok("/gear/hypertune", new JsonObject { ["equipId"] = tunable.Id, ["slot"] = 1, ["on"] = true }, "slot 1 is hypertuned");
                AssertEqual(true, Saved().Equips.First(e => e.Id == tunable.Id).AwakeSlotList.Any(v => Convert.ToInt32(v) == 1), "slot 1 is hypertuned again");
                await Refused("/gear/hypertune", new JsonObject { ["equipId"] = tunable.Id, ["slot"] = 2, ["on"] = true }, HttpStatusCode.BadRequest, "not-allowed",
                    "hypertuning a slot without resonance", "err.awakeNoResonance");
                await Refused("/gear/hypertune", new JsonObject { ["equipId"] = tunable.Id, ["slot"] = 3, ["on"] = true }, HttpStatusCode.BadRequest, "not-allowed",
                    "a slot that does not exist");
                JsonNode detail = (await Get($"/dbtool/api/gear/detail?uid={uid}&equipId={tunable.Id}"))["gear"]!;
                AssertEqual(true, detail["canHypertune"]!.GetValue<bool>(), "the detail says the memory can hypertune");
                AssertEqual(true, detail["hypertune"]!.AsArray().First(h => h!["slot"]!.GetValue<int>() == 1)!["on"]!.GetValue<bool>(), "and shows slot 1 on");
                AssertEqual(true, detail["suit"] is JsonObject, "a memory shows its set");
                AssertEqual(true, detail["suit"]!["worn"]!.GetValue<int>() >= 1, "the set counts the worn piece");

                // ---- overrun suits: activated ones come off, the chosen one stays ----
                uint weaponId = (await Get($"/dbtool/api/gear?uid={uid}"))["gear"]!["items"]!.AsArray()
                    .First(x => x!["kind"]!.GetValue<string>() == "weapon" && x["overrunMax"]?.GetValue<int>() > 0)!["id"]!.GetValue<uint>();
                EquipData weapon = Saved().Equips.First(e => e.Id == weaponId);
                JsonArray suits = (await Get("/dbtool/api/equip/suits"))["items"]!.AsArray();
                int suitA = suits[0]!["id"]!.GetValue<int>(), suitB = suits[1]!["id"]!.GetValue<int>();
                await Ok("/equip/overrun", new JsonObject { ["equipId"] = weapon.Id, ["level"] = 1 }, "the weapon's overrun is raised");
                await Ok("/equip/overrun/suit", new JsonObject { ["equipId"] = weapon.Id, ["suitId"] = suitA }, "suit A is chosen");
                await Ok("/equip/overrun/suit", new JsonObject { ["equipId"] = weapon.Id, ["suitId"] = suitB }, "suit B is chosen");
                AssertEqual(2, (await Get($"/dbtool/api/gear/detail?uid={uid}&equipId={weapon.Id}"))["gear"]!["activeSuits"]!.AsArray().Count, "both suits are activated");
                await Refused("/gear/suit/remove", new JsonObject { ["equipId"] = weapon.Id, ["suitId"] = suitB }, HttpStatusCode.BadRequest, "in-use", "removing the chosen suit");
                await Ok("/gear/suit/remove", new JsonObject { ["equipId"] = weapon.Id, ["suitId"] = suitA }, "suit A is removed");
                AssertEqual(false, Saved().Equips.First(e => e.Id == weapon.Id).WeaponOverrunData.ActiveSuits.Contains(suitA), "suit A is gone");

                // ---- a CUB's worn skills ----
                int template = (await Get("/dbtool/api/partners/catalog"))["items"]!.AsArray()[0]!["id"]!.GetValue<int>();
                await Ok("/partner", new JsonObject { ["templateId"] = template }, "a CUB is added");
                int cub = (await Get($"/dbtool/api/partners?uid={uid}"))["items"]!.AsArray()[0]!["id"]!.GetValue<int>();
                await Ok("/partner/max", new JsonObject { ["partnerId"] = cub }, "the CUB is maxed");
                // A middle quality: some support slots, fewer than the CUB's support skills.
                JsonArray qualities = (await Get($"/dbtool/api/partners?uid={uid}"))["items"]!.AsArray().First(p => p!["id"]!.GetValue<int>() == cub)!["qualities"]!.AsArray();
                await Ok("/partner/set", new JsonObject { ["partnerId"] = cub, ["quality"] = qualities[1]!.GetValue<int>() }, "the CUB goes to a middle quality");
                JsonNode skills = (await Get($"/dbtool/api/partner/skills?uid={uid}&partnerId={cub}"))["skills"]!;
                int slots = skills["supportSlots"]!.GetValue<int>();
                List<int> support = skills["support"]!.AsArray().Select(s => s!["id"]!.GetValue<int>()).ToList();
                AssertEqual(true, slots > 0 && support.Count > slots, $"the CUB has more support skills than slots ({slots} slots, {support.Count} skills, template {template})");
                await Ok("/partner/support", new JsonObject { ["partnerId"] = cub, ["skills"] = new JsonArray(support.Take(slots).Select(id => (JsonNode)JsonValue.Create(id)).ToArray()) },
                    "the CUB wears as many support skills as it can");
                AssertEqual(slots, Saved().Partners.First(p => p.Id == cub).SkillList.Count(s => s.Type == 2 && s.IsWear), "they are worn");
                await Refused("/partner/support", new JsonObject { ["partnerId"] = cub, ["skills"] = new JsonArray(support.Take(slots + 1).Select(id => (JsonNode)JsonValue.Create(id)).ToArray()) },
                    HttpStatusCode.BadRequest, "not-allowed", "more support skills than slots", "err.cubPassiveSlots");
                // Swapping within a full row works: take the last one off and put the next one on.
                List<int> swapped = support.Take(slots - 1).Append(support[slots]).ToList();
                await Ok("/partner/support", new JsonObject { ["partnerId"] = cub, ["skills"] = new JsonArray(swapped.Select(id => (JsonNode)JsonValue.Create(id)).ToArray()) },
                    "one worn support skill is swapped for another");
                AssertEqual(string.Join(",", swapped.Order()), string.Join(",", Saved().Partners.First(p => p.Id == cub).SkillList
                    .Where(s => s.Type == 2 && s.IsWear).Select(s => s.Id).Order()), "the swap is saved");
                JsonArray mains = skills["mainOptions"]!.AsArray();
                AssertEqual(true, mains.Count >= 1, "the CUB lists its main skills");
                int otherMain = mains.Select(m => m!["id"]!.GetValue<int>()).Last();
                await Ok("/partner/main", new JsonObject { ["partnerId"] = cub, ["skillId"] = otherMain }, "a main skill is chosen");
                AssertEqual(otherMain, Saved().Partners.First(p => p.Id == cub).SkillList.First(s => s.Type == 1).Id, "the main skill is saved");
                await Refused("/partner/main", new JsonObject { ["partnerId"] = cub, ["skillId"] = 999_999 }, HttpStatusCode.BadRequest, "not-allowed",
                    "a main skill the CUB does not have", "err.cubMainSkill");
                await Ok("/partner/lock", new JsonObject { ["partnerId"] = cub, ["locked"] = true }, "the CUB is locked");
                AssertEqual(true, Saved().Partners.First(p => p.Id == cub).IsLock, "the CUB lock is saved");

                // History entries carry names for the page.
                history = (await Get("/dbtool/api/history"))["items"]!.AsArray();
                JsonNode wearEntry = history.First(x => x!["text"]?["kind"]?.GetValue<string>() == "char.wear")!;
                AssertEqual(true, wearEntry["text"]!["names"]!["character"]?.GetValue<string>() is { Length: > 0 }, "the wearer's name comes with the note");
            }
        }

        /// <summary>History notes and refusal details are read back as kinds; unknown text stays as it is.</summary>
        private static void ValidateToolText()
        {
            static void Kind(string? expected, ToolTextInfo? info, string name) => AssertEqual(expected, info?.Kind, name);
            Kind("chars.max", ToolText.Note("player 12: max character 1021001"), "a max note");
            AssertEqual("1021001", ToolText.Note("player 12: max character 1021001")!.Args["character"], "its character");
            AssertEqual("12", ToolText.Note("player 12: max character 1021001")!.Args["uid"], "its uid");
            Kind("char.set", ToolText.Note("player 12: character 1021001"), "a bare character note");
            Kind("skill.level", ToolText.Note("player 12: character 1021001 skill 102 level 9"), "a skill note");
            Kind("item.set", ToolText.Note("player 12: item 1 → 500"), "an item count note");
            Kind("unlock", ToolText.Note("player 12: unlock chat board all"), "an unlock with a two-word kind");
            Kind("unlock", ToolText.Note("player 12: unlock furniture 1001 ×3"), "a furniture unlock");
            Kind("profile", ToolText.Note("player 12: name, level 40"), "a profile note");
            Kind("look", ToolText.Note("player 12: look (portrait 5, birthday)"), "a look note");
            Kind("stage.set", ToolText.Note("UID 12: 1-1 Wake (10010101): cleared, 3 stars"), "a stage note");
            Kind("equip.suitRemove", ToolText.Note("player 12: #5 overrun suit 7 removed"), "a suit removal");
            Kind("equip.suit", ToolText.Note("player 12: #5 overrun suit 7"), "a suit choice");
            Kind("tree", ToolText.Note("players: set player_data.Name"), "an all-data note");
            Kind("account.delete", ToolText.Note("UID 12 (abc) deleted; backup 20261221-before-delete-account.ildb"), "an account deletion");
            // Notes the missions, dorm, teams, friends, research, guild and game-mode screens write (rest and content).
            foreach ((string kind, string note) in new[]
            {
                ("mission.period", "mission period reset"), ("mission.claim", "claim mission 101"), ("mission.claimAll", "claim all daily missions"),
                ("mission.achieve", "achieve mission 101"), ("mission.marked", "mission 101 marked claimed"), ("mission.again", "mission 101 claimable again"),
                ("active.set", "weekly activeness 60"), ("active.claim", "claim daily activeness rewards"), ("active.again", "daily activeness rewards claimable again"),
                ("dorm.open", "open dorm room 2"), ("dorm.rename", "rename dorm room 2"), ("dorm.place", "dorm character 1021001 to room 0"),
                ("dorm.moodAll", "dorm all characters mood/vitality"), ("dorm.mood", "dorm character 1021001 mood/vitality"),
                ("team.set", "team 3"), ("team.delete", "delete saved team 3"), ("friend.remove", "remove friend 10002"),
                ("friend.remark", "remark for friend 10002"), ("friend.unblock", "unblock 10002"), ("friend.answer", "refuse friend request from 10002"),
                ("friend.request", "friend request to 10002"), ("draw.clear", "clear research history 1"), ("draw.today", "research 101 today count reset"),
                ("guild.wait", "guild join wait cleared"), ("wz.tier", "War Zone tier 3"), ("wz.zone", "War Zone zone auto"), ("wz.zone", "War Zone zone 12"),
                ("wz.fluctuation", "War Zone fluctuation 2"), ("wz.reset", "War Zone reset"), ("ppc.tier", "Pain Cage tier 2"),
                ("ppc.attempts", "Pain Cage attempts used 1"), ("ppc.codex", "Pain Cage codex scores reset"), ("ppc.boss", "Intensive Battle boss 5"),
                ("ppc.weakness", "Intensive Battle weakness 4"), ("ppc.default", "Intensive Battle back to the weekly default"),
                ("forge.clear", "Arena Forge personal bests cleared"), ("forge.remove", "Arena Forge personal best removed"),
            })
                Kind(kind, ToolText.Note("player 12: " + note), "note: " + note);
            Kind("err.teamPositions", ToolText.Error("A team has three positions."), "a team refusal");
            Kind("err.noTeam", ToolText.Error("There is no saved team 4."), "a missing saved team");
            Kind(null, ToolText.Note("player 12: something new"), "an unknown note stays unknown");
            Kind(null, ToolText.Note(null), "no note");
            Kind("err.gameRefused", ToolText.Error("The game refused this outfit (code 20021012)."), "a game refusal");
            AssertEqual("20021012", ToolText.Error("The game refused this outfit (code 20021012).")!.Args["code"], "its code");
            Kind("err.locked", ToolText.Error("#55 is locked; unlock it first."), "a locked piece");
            Kind("err.skillCap", ToolText.Error("Rejected: character 1 skill 2 is level 30; with this change the client allows at most level 25 (max 35 including resonance/overrun bonuses). Lower the skill level first."),
                "a skill cap refusal");
            Kind(null, ToolText.Error("Something else."), "an unknown refusal stays as it is");
        }
    }
}
