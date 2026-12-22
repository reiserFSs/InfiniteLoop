using System.Net;
using System.Text.Json.Nodes;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Game;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.character;
using AscNet.Table.V2.share.fashion;
using AscNet.Table.V2.share.fuben;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AscNet.Test
{
    internal partial class Program
    {
        /// <summary>
        /// The database tool's bulk actions (まとめて操作): for every action the preview changes nothing and lists exactly what
        /// applying changes (same report, same count), a second run changes nothing, one undo puts every document back, only
        /// rows of the master tables are added, and skills stay within their cap. The list answers for every action, an
        /// unknown action is refused, and applying is gated like every other write.
        /// </summary>
        private static async Task ValidateDbToolBulk()
        {
            long uid = 1_940_000_000 + Random.Shared.Next(1, 1_000_000);
            await using DbToolProbe t = await DbToolProbe.Start(uid, "dbtool-bulk", stage: true);
            string[] documents = ["players", "characters", "inventory", "stages"];
            Dictionary<string, BsonDocument> Snapshot() => documents.ToDictionary(name => name, name => t.Raw(name));
            Character Saved() => Character.collection.Find(x => x.Uid == uid).First();
            async Task<JsonNode> Preview(string action) => (await t.Get($"/bulk/preview?uid={uid}&action={action}"))["report"]!;

            // ---- the list: every action, with what it would change now ----
            JsonArray listed = (await t.Get($"/bulk?uid={uid}"))["actions"]!.AsArray();
            AssertEqual(BulkActions.Keys.Count, listed.Count, "the list has every action");
            AssertEqual(string.Join(",", BulkActions.Keys), string.Join(",", listed.Select(a => a!["action"]!.GetValue<string>())), "in a fixed order");
            int listedAdd = listed.First(a => a!["action"]!.GetValue<string>() == "characters.add")!["changes"]!.GetValue<int>();
            AssertEqual((await Preview("characters.add"))["changes"]!.GetValue<int>(), listedAdd, "the list counts what the preview shows");
            (HttpStatusCode unknownStatus, JsonNode unknown) = await t.Send(HttpMethod.Get, $"/bulk/preview?uid={uid}&action=characters.delete");
            AssertEqual(HttpStatusCode.BadRequest, unknownStatus, "an unknown action is refused");
            AssertEqual("bad-action", unknown["error"]!.GetValue<string>(), "and says why");
            await t.Refused("/bulk", new JsonObject { ["action"] = "nothing.here" }, HttpStatusCode.BadRequest, "bad-action", "applying an unknown action");

            // One action from start to end; keep = leave it applied for the actions after it.
            async Task<JsonNode> Check(string action, bool keep)
            {
                Dictionary<string, BsonDocument> before = Snapshot();
                JsonNode preview = await Preview(action);
                AssertEqual(true, Snapshot().All(pair => pair.Value.Equals(before[pair.Key])), $"{action}: the preview saves nothing");
                int changes = preview["changes"]!.GetValue<int>();
                AssertEqual(true, changes > 0, $"{action}: the fixture leaves something to change");
                AssertEqual(changes, preview["lines"]!.AsArray().Sum(line => line!["count"]!.GetValue<int>()), $"{action}: the count is the sum of its lines");

                (HttpStatusCode status, JsonNode body) = await t.Post("/bulk", new JsonObject { ["action"] = action });
                AssertEqual(HttpStatusCode.OK, status, $"{action}: applies: {body.ToJsonString()}");
                JsonNode result = body["result"]!;
                AssertEqual(changes, result["changed"]!.GetValue<int>(), $"{action}: applying changes what the preview counted");
                AssertEqual(preview.ToJsonString(), result["report"]!.ToJsonString(), $"{action}: applying is exactly its preview");
                AssertEqual(true, result["documents"]!.GetValue<int>() > 0, $"{action}: the changed documents are journaled");

                AssertEqual(0, (await Preview(action))["changes"]!.GetValue<int>(), $"{action}: after it, nothing is left to change");
                Dictionary<string, BsonDocument> applied = Snapshot();
                JsonNode again = await t.Ok("/bulk", new JsonObject { ["action"] = action }, $"{action} again");
                AssertEqual(0, again["result"]!["changed"]!.GetValue<int>(), $"{action}: a second run changes nothing");
                AssertEqual(true, Snapshot().All(pair => pair.Value.Equals(applied[pair.Key])), $"{action}: a second run adds no duplicates");

                JsonNode entry = await t.HistoryEntry($"player {uid}: bulk {action}");
                AssertEqual("bulk", AscNet.Common.Database.Transfer.ToolText.Note(entry["note"]!.GetValue<string>())?.Kind, $"{action}: the page can say the note");
                if (!keep)
                {
                    await t.Ok("/history/undo", new JsonObject { ["group"] = entry["group"]!.GetValue<string>() }, $"{action}: one undo");
                    Dictionary<string, BsonDocument> undone = Snapshot();
                    foreach (string name in documents)
                        AssertEqual(before[name], undone[name], $"{action}: one undo puts {name} back");
                }
                Console.WriteLine($"Bulk {action}: {changes} changes ({string.Join(", ", preview["lines"]!.AsArray().Select(l => $"{l!["kind"]} {l["count"]}"))}).");
                return preview;
            }

            // ---- adding: only what the tables hold and the client loads ----
            await Check("characters.add", keep: true);
            HashSet<int> characterRows = TableReaderV2.Parse<CharacterTable>().Select(row => row.Id).ToHashSet();
            AssertEqual(true, Saved().Characters.All(c => characterRows.Contains((int)c.Id) && Character.IsOwnableCharacter(c.Id)), "only ownable characters of the table");
            HashSet<uint> equipsBefore = Saved().Equips.Select(e => e.Id).ToHashSet();
            await Check("equipment.add", keep: true);
            AssertEqual(true, Saved().Equips.All(e => Character.ResolveEquipTemplate(e.TemplateId) is not null), "only equipment of the table");
            List<EquipData> addedEquips = Saved().Equips.Where(e => !equipsBefore.Contains(e.Id)).ToList();
            AssertEqual(addedEquips.Count, addedEquips.Select(e => e.TemplateId).Distinct().Count(), "one piece of each");
            await Check("cubs.add", keep: true);
            HashSet<int> cubRows = PartnerBuild.AddableTemplates();
            AssertEqual(true, Saved().Partners.All(p => cubRows.Contains(p.TemplateId)), "only CUBs the tables can make");
            AssertEqual(Saved().Partners.Count, Saved().Partners.Select(p => p.TemplateId).Distinct().Count(), "one CUB of each");

            // ---- maxing out: each alone (then undone), then everything at once ----
            await Check("characters.max", keep: false);
            await Check("equipment.max", keep: false);
            await Check("cubs.max", keep: false);
            JsonNode build = await Check("build.all", keep: true);
            AssertEqual(true, build["lines"]!.AsArray().Any(l => l!["kind"]!.GetValue<string>() == "character.maxed"), "everything includes the characters");
            Character built = Saved();
            int atCap = 0;
            foreach (CharacterData data in built.Characters)
            {
                foreach (CharacterSkill skill in data.SkillList)
                {
                    int ceiling = Character.SkillLevelCeiling((int)skill.Id);
                    if (ceiling <= 0)
                        continue;
                    int cap = Character.EffectiveSkillCap(built.Equips, data, (int)skill.Id);
                    AssertEqual(true, skill.Level <= Math.Max(cap, 1), $"character {data.Id} skill {skill.Id} level {skill.Level} within its cap {cap}");
                    if (skill.Level == Math.Max(cap, 1)) atCap++;
                }
            }
            AssertEqual(true, atCap > 0, "skills are raised to their cap");
            foreach (string action in new[] { "characters.max", "equipment.max", "cubs.max" })
                AssertEqual(0, (await Preview(action))["changes"]!.GetValue<int>(), $"after everything, {action} has nothing left");

            // ---- items and looks ----
            await Check("items.fill", keep: false);
            foreach (string kind in new[] { "fashion", "portrait", "medal", "nameplate", "title", "chatboard", "emoji" })
                await Check("looks." + kind, keep: false);
            await Check("looks.coating", keep: false);
            await Check("looks.all", keep: true);
            HashSet<int> fashionRows = TableReaderV2.Parse<FashionTable>().Select(row => row.Id).ToHashSet();
            AssertEqual(true, Saved().Fashions.All(f => fashionRows.Contains((int)f.Id)), "only outfits of the table");
            HashSet<long> grantableTitles = OfflineGrants.CosmeticCatalog("title").Select(entry => (long)entry.Id).ToHashSet();
            AssertEqual(true, (Saved().ScoreTitles ?? []).All(title => grantableTitles.Contains(title.Id)), "only titles of the table");
            foreach (string kind in new[] { "fashion", "portrait", "medal", "nameplate", "title", "chatboard", "emoji", "coating" })
                AssertEqual(0, (await Preview("looks." + kind))["changes"]!.GetValue<int>(), $"after every look, {kind} has nothing left");

            // ---- progress ----
            await Check("stages.all", keep: true);
            Stage stage = Stage.collection.Find(x => x.Uid == uid).First();
            AssertEqual(true, stage.Stages.Keys.All(id => StageClears.Find(id) is not null), "only stages of the table");
            AssertEqual(true, StageClears.Ordinary.Value.All(row => stage.Stages.TryGetValue(row.StageId, out StageDatum? record)
                && record.Passed && (record.StarsMark & StageClears.AllStars) == StageClears.AllStars), "every ordinary stage is a three-star clear");
            await Check("awareness.clear", keep: true);

            // A stage record the player already has keeps its history: only the clear and stars are raised.
            StageTable sample = StageClears.Ordinary.Value[0];
            Stage lowered = Stage.collection.Find(x => x.Uid == uid).First();
            lowered.Stages[sample.StageId].StarsMark = 1;
            lowered.Stages[sample.StageId].PassTimesTotal = 9;
            Stage.collection.ReplaceOne(x => x.Id == lowered.Id, lowered);
            JsonNode raise = await Preview("stages.all");
            AssertEqual(1, raise["changes"]!.GetValue<int>(), "one stage below three stars is raised");
            await t.Ok("/bulk", new JsonObject { ["action"] = "stages.all" }, "raising one stage");
            StageDatum raised = Stage.collection.Find(x => x.Uid == uid).First().Stages[sample.StageId];
            AssertEqual((long)StageClears.AllStars, raised.StarsMark & StageClears.AllStars, "it has three stars");
            AssertEqual(9L, raised.PassTimesTotal, "and keeps its clear count");

            // ---- the gate: refused while the game is connected or a restart is pending; the preview and list still answer ----
            using (t.Online())
            {
                await t.Refused("/bulk", new JsonObject { ["action"] = "characters.add" }, HttpStatusCode.Conflict, "game-online", "a bulk action while the game is connected");
                await Preview("characters.add");
                await t.Get($"/bulk?uid={uid}");
            }
            using (DbToolProbe.RestartPending())
                await t.Refused("/bulk", new JsonObject { ["action"] = "characters.add" }, HttpStatusCode.Conflict, "restart-required", "a bulk action before the restart");
            Console.WriteLine("Database tool bulk action checks passed.");
        }
    }
}
