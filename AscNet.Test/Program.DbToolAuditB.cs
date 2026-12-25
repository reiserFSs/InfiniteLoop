using System.Net;
using System.Text.Json.Nodes;
using AscNet.Common.Database;
using AscNet.Common.Database.Transfer;
using AscNet.Common.MsgPack;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AscNet.Test
{
    internal partial class Program
    {
        /// <summary>
        /// Breakage the player edits must not cause: a step that fails after saving leaves nothing half-written, gear worn
        /// from the tool never takes a skill past the client's last effect row, and a removed piece never leaves a saved
        /// team or chip group pointing at nothing.
        /// </summary>
        private static async Task ValidateDbToolAuditB()
        {
            long uid = 1_930_000_000 + Random.Shared.Next(1, 1_000_000);
            await using DbToolProbe t = await DbToolProbe.Start(uid, "dbtool-audit-b");
            Character Saved() => Character.collection.Find(x => x.Uid == uid).First();
            async Task<JsonNode> Detail(uint id) => (await t.Get($"/character?uid={uid}&id={id}"))["character"]!;

            // ---- a failed step puts back what it already saved ----
            {
                BsonDocument before = t.Raw("inventory");
                int entries = (int)t.Db.GetCollection<BsonDocument>(DocumentEditor.HistoryCollection).CountDocuments(FilterDefinition<BsonDocument>.Empty);
                bool threw = false;
                try
                {
                    PlayerEditor.JournalDocuments($"player {uid}: half a step", [("inventory", before["_id"].AsObjectId)], () =>
                    {
                        t.Db.GetCollection<BsonDocument>("inventory").UpdateOne(new BsonDocument("_id", before["_id"]),
                            new BsonDocument("$set", new BsonDocument("half_written", true)));
                        throw new InvalidOperationException("a later save failed");
                    });
                }
                catch (InvalidOperationException)
                {
                    threw = true;
                }
                AssertEqual(true, threw, "the failure still reaches the caller");
                AssertEqual(true, before.Equals(t.Raw("inventory")), "the document saved before the failure is put back");
                AssertEqual(entries, (int)t.Db.GetCollection<BsonDocument>(DocumentEditor.HistoryCollection).CountDocuments(FilterDefinition<BsonDocument>.Empty),
                    "nothing is journaled for a step that failed");
            }

            await t.Ok("/player/character/all", new JsonObject(), "every character is added");
            await t.Ok("/player/equip/all", new JsonObject(), "every equipment is added");

            // ---- wearing a memory that resonates a skill already at the cap ----
            // A memory in the bag whose first slot can resonate a skill of the character it is worn by.
            uint holder = 0, memory = 0;
            int resonance = 0;
            foreach (CharacterData c in Saved().Characters.Take(40))
            {
                EquipData? piece = Saved().Equips.FirstOrDefault(e => e.CharacterId == 0 && Character.ResolveEquipTemplate(e.TemplateId)?.Site == 1
                    && AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.equip.EquipResonanceTable>()
                        .Find(r => r.Id == e.TemplateId)?.CharacterSkillPoolId.FirstOrDefault() > 0);
                if (piece is null)
                    break;
                await t.Ok("/character/gear", new JsonObject { ["id"] = c.Id, ["equipId"] = piece.Id }, "a memory is worn to look at its resonance");
                JsonNode? skill = (await t.Get($"/equip/resonance?uid={uid}&equipId={piece.Id}&slot=1"))["items"]!.AsArray()
                    .FirstOrDefault(x => x!["kind"]!.GetValue<string>() == "skill");
                if (skill is not null)
                {
                    (holder, memory, resonance) = (c.Id, piece.Id, skill["id"]!.GetValue<int>());
                    break;
                }
                await t.Ok("/character/gear/off", new JsonObject { ["equipId"] = piece.Id }, "the memory comes off again");
            }
            AssertEqual(true, holder != 0, "a memory can resonate a skill of its wearer");
            await t.Ok("/equip/resonance", new JsonObject { ["equipId"] = memory, ["slot"] = 1, ["kind"] = "skill", ["resonanceId"] = resonance },
                "the memory resonates the skill");
            JsonNode raised = (await Detail(holder))["skills"]!.AsArray().First(s => s!["bonusResonance"]!.GetValue<int>() > 0)!;
            int raisedSkill = raised["skillId"]!.GetValue<int>();
            await t.Ok("/character/gear/off", new JsonObject { ["equipId"] = memory }, "the resonant memory goes back to the bag");
            await t.Ok("/player/character/max", new JsonObject { ["id"] = holder }, "the character is maxed with nothing on");
            JsonNode atTop = (await Detail(holder))["skills"]!.AsArray().First(s => s!["skillId"]!.GetValue<int>() == raisedSkill)!;
            int ceiling = atTop["ceiling"]!.GetValue<int>();
            AssertEqual(ceiling, atTop["level"]!.GetValue<int>() + atTop["bonus"]!.GetValue<int>(), "the skill sits at its ceiling");
            int historyBefore = (int)t.Db.GetCollection<BsonDocument>(DocumentEditor.HistoryCollection).CountDocuments(FilterDefinition<BsonDocument>.Empty);
            await t.Refused("/character/gear", new JsonObject { ["id"] = holder, ["equipId"] = memory }, HttpStatusCode.BadRequest, "not-allowed",
                "wearing the memory would take the skill past its ceiling");
            AssertEqual(0, Saved().Equips.First(e => e.Id == memory).CharacterId, "the refused memory stays in the bag (the game's save is put back)");
            AssertEqual(historyBefore, (int)t.Db.GetCollection<BsonDocument>(DocumentEditor.HistoryCollection).CountDocuments(FilterDefinition<BsonDocument>.Empty),
                "the refused wear leaves no history entry");
            JsonNode still = (await Detail(holder))["skills"]!.AsArray().First(s => s!["skillId"]!.GetValue<int>() == raisedSkill)!;
            AssertEqual(true, still["level"]!.GetValue<int>() + still["bonus"]!.GetValue<int>() <= ceiling, "the skill stays within its ceiling");
            // With the level lowered by one the same memory goes on.
            await t.Ok("/character/skill", new JsonObject { ["id"] = holder, ["skillId"] = raisedSkill, ["level"] = atTop["level"]!.GetValue<int>() - 1 },
                "the skill is lowered by one");
            await t.Ok("/character/gear", new JsonObject { ["id"] = holder, ["equipId"] = memory }, "now the memory goes on");
            JsonNode worn = (await Detail(holder))["skills"]!.AsArray().First(s => s!["skillId"]!.GetValue<int>() == raisedSkill)!;
            AssertEqual(ceiling, worn["level"]!.GetValue<int>() + worn["bonus"]!.GetValue<int>(), "base and resonance reach the ceiling exactly");

            // The recommended-gear path lowers such a level instead (and reports it): the shared clamp it uses.
            await t.Ok("/character/gear/off", new JsonObject { ["equipId"] = memory }, "the memory comes off");
            await t.Ok("/player/character/max", new JsonObject { ["id"] = holder }, "the skill is back at its ceiling");
            AscNet.GameServer.Game.OfflinePlayerBuild.Read(uid, session =>
            {
                Dictionary<uint, int> wearers = AscNet.GameServer.Game.EquipBuild.Wearers(session);
                session.character.Equips.First(e => e.Id == memory).CharacterId = (int)holder;
                HashSet<int> touched = AscNet.GameServer.Game.EquipBuild.Rewore(session, wearers);
                AssertEqual(true, touched.SetEquals([(int)holder]), "the wearer is the one character whose gear changed");
                CharacterData c = session.character.Characters.First(x => x.Id == holder);
                AssertEqual(1, AscNet.GameServer.Game.EquipBuild.ClampSkillsToCap(session, touched).Count, "the wearer's skill is lowered");
                int level = c.SkillList.First(s => s.Id == (uint)raisedSkill).Level;
                AssertEqual(ceiling, level + Character.SkillBonusLevels(session.character.Equips, c, raisedSkill), "to exactly its ceiling with the resonance");
                return 0;
            });

            // ---- a piece in a saved chip group is not removed from the player page ----
            {
                EquipData spare = Saved().Equips.First(e => e.CharacterId == 0 && e.Id != memory && !e.IsLock);
                Player.collection.UpdateOne(x => x.PlayerData.Id == uid, Builders<Player>.Update.Set(x => x.EquipChipGroups,
                    new List<EquipChipGroupData> { new() { GroupId = 1, Name = "audit", ChipIdList = [(int)spare.Id] } }));
                await t.Refused("/player/equip/remove", new JsonObject { ["equipId"] = spare.Id }, HttpStatusCode.BadRequest, "in-team",
                    "removing a piece a chip group names");
                AssertEqual(true, Saved().Equips.Any(e => e.Id == spare.Id), "the piece is still there");
                Player.collection.UpdateOne(x => x.PlayerData.Id == uid, Builders<Player>.Update.Set(x => x.EquipChipGroups, new List<EquipChipGroupData>()));
                await t.Ok("/player/equip/remove", new JsonObject { ["equipId"] = spare.Id }, "out of the chip group it can be removed");
            }
        }
    }
}
