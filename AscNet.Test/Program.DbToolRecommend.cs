using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Game;
using AscNet.Table.V2.share.teamrecommend;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AscNet.Test
{
    internal partial class Program
    {
        /// <summary>
        /// The recommended-gear step of the database tool: the preview changes nothing and is exactly what the change does;
        /// missing pieces are added, a piece another character wears is left alone unless moving it is asked for, several
        /// recommendations can be picked and a character with none is skipped, running it twice adds nothing, the skill cap
        /// holds, and one undo puts every character back. (The write gate is checked for the route with every other route.)
        /// </summary>
        private static async Task ValidateDbToolRecommend()
        {
            long uid = 1_930_000_000 + Random.Shared.Next(1, 1_000_000);
            Player player = CreateDrawCompatibilityPlayer(uid);
            Character character = CreateDrawCompatibilityCharacter(uid);
            Inventory inventory = CreateDrawCompatibilityInventory(uid, [new Item { Id = Inventory.Coin, Count = 100 }]);
            await using DbToolProbe t = await DbToolProbe.Start(uid, "dbtool-recommend", player, character, inventory);
            Character Saved() => Character.collection.Find(x => x.Uid == uid).First();
            async Task<JsonNode> Preview(string query) => (await t.Get($"/character/recommend?uid={uid}&{query}"))["plan"]!;
            async Task<(string Group, JsonNode Result)> Apply(JsonObject body, string name)
            {
                body["uid"] = uid;
                using HttpRequestMessage request = new(HttpMethod.Post, "/dbtool/api/character/recommend")
                {
                    Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
                };
                HttpResponseMessage response = await t.Client.SendAsync(request);
                string text = await response.Content.ReadAsStringAsync();
                AssertEqual(HttpStatusCode.OK, response.StatusCode, name + ": " + text);
                string group = response.Headers.TryGetValues("X-DbTool-Group", out IEnumerable<string>? values) ? values.Single() : "";
                return (group, JsonNode.Parse(text)!["result"]!);
            }
            Dictionary<int, TeamRecommendBaseCharacterTable> rows = TableReaderV2.Parse<TeamRecommendBaseCharacterTable>()
                .GroupBy(row => row.Id).ToDictionary(group => group.Key, group => group.First());
            TeamRecommendBaseCharacterTable First(uint id) => rows[RecommendedGear.Targets(id)[0].Id];
            int SiteOf(EquipData equip) => Character.ResolveEquipTemplate(equip.TemplateId)?.Site ?? -1;
            EquipData? Worn(Character saved, uint id, int site) => saved.Equips.Find(e => e.CharacterId == (int)id && SiteOf(e) == site);
            JsonNode Piece(JsonNode plan, int site) => plan["characters"]![0]!["pieces"]!.AsArray().First(p => p!["site"]!.GetValue<int>() == site)!;

            await t.Ok("/player/character/all", new JsonObject(), "every character is added");
            Character roster = Saved();
            AssertEqual(0, roster.Equips.Count(e => SiteOf(e) > 0), "the new roster owns no memories, so recommended ones are missing");

            // The subjects, from the real tables: A has several recommendations with a CUB; X and Y share a memory A does not use.
            List<CharacterData> withRec = roster.Characters.Where(c => RecommendedGear.Targets(c.Id).Count > 0).OrderBy(c => c.Id).ToList();
            CharacterData a = withRec.First(c => RecommendedGear.Targets(c.Id).Count > 1 && First(c.Id) is { PartnerId: > 0 } row
                && row.EquipIds.Count(id => id > 0) == 6 && Worn(roster, c.Id, 0)?.TemplateId != (uint)row.WeaponId);
            TeamRecommendBaseCharacterTable aRow = First(a.Id);
            (CharacterData x, CharacterData y, int shared) = withRec.Where(c => c.Id != a.Id)
                .SelectMany(cx => withRec.Where(cy => cy.Id != a.Id && cy.Id > cx.Id).Select(cy => (cx, cy)))
                .Select(pair => (pair.cx, pair.cy, First(pair.cx.Id).EquipIds.Where(id => id > 0 && !aRow.EquipIds.Contains(id))
                    .Intersect(First(pair.cy.Id).EquipIds).FirstOrDefault()))
                .First(pair => pair.Item3 > 0);
            int sharedSite = Character.ResolveEquipTemplate((uint)shared)!.Site;

            // ---- one character: the preview writes nothing and is what the change does ----
            Dictionary<string, List<BsonDocument>> untouched = DbToolDatabaseSnapshot(t.Db);
            JsonNode plan = await Preview($"id={a.Id}");
            Dictionary<string, List<BsonDocument>> afterPreview = DbToolDatabaseSnapshot(t.Db);
            foreach ((string collection, List<BsonDocument> documents) in untouched)
                AssertEqual(new BsonArray(documents), new BsonArray(afterPreview[collection]), "the preview leaves " + collection + " as it was");
            JsonNode one = plan["characters"]![0]!;
            AssertEqual(RecommendedGear.Targets(a.Id)[0].Id, one["target"]!["id"]!.GetValue<int>(), "the first (most general) recommendation is the default");
            AssertEqual(RecommendedGear.Targets(a.Id).Count, one["targets"]!.AsArray().Count, "every recommendation is offered");
            AssertEqual("add", Piece(plan, 0)["action"]!.GetValue<string>(), "the recommended weapon is not owned, so it is added");
            for (int site = 1; site <= 6; site++)
            {
                JsonNode piece = Piece(plan, site);
                AssertEqual("add", piece["action"]!.GetValue<string>(), $"memory {site} is missing, so it is added");
                AssertEqual(piece["levelMax"]!.GetValue<int>(), piece["levelAfter"]!.GetValue<int>(), $"memory {site} is raised to its highest level");
            }

            (string groupA, JsonNode applied) = await Apply(new JsonObject { ["id"] = a.Id }, "the recommended gear is applied to one character");
            AssertEqual(true, ObjectId.TryParse(groupA, out _), "the change is one history group");
            AssertEqual(plan.ToJsonString(), applied["plan"]!.ToJsonString(), "the change does exactly what the preview showed");
            Character saved = Saved();
            AssertEqual((uint)aRow.WeaponId, Worn(saved, a.Id, 0)?.TemplateId ?? 0, "the recommended weapon is worn");
            for (int site = 1; site <= 6; site++)
                AssertEqual((uint)aRow.EquipIds[site - 1], Worn(saved, a.Id, site)?.TemplateId ?? 0, $"the recommended memory {site} is worn");
            AssertEqual(aRow.PartnerId, saved.Partners.Find(p => p.CharacterId == (int)a.Id)?.TemplateId ?? 0, "the recommended CUB goes with the character");
            foreach (JsonNode step in one["resonances"]!.AsArray().Select(s => s!).Where(s => s["status"]!.GetValue<string>() == "set"))
            {
                EquipData equip = Worn(saved, a.Id, step["site"]!.GetValue<int>())!;
                ResonanceInfo? info = equip.ResonanceInfo.Find(r => r.Slot == step["slot"]!.GetValue<int>());
                AssertEqual(step["id"]!.GetValue<int>(), info?.TemplateId ?? 0, "a resonance the preview set is saved");
                AssertEqual((int)a.Id, info?.CharacterId ?? 0, "and bound to the character");
            }
            if (aRow.WeaponOverrunChoseSuit > 0 && one["overrun"]!["status"]!.GetValue<string>() == "set")
                AssertEqual(aRow.WeaponOverrunChoseSuit, Worn(saved, a.Id, 0)!.WeaponOverrunData?.ChoseSuit ?? 0, "the overrun memory set is chosen");

            // Twice: nothing more to do and nothing added.
            JsonNode again = await Preview($"id={a.Id}");
            AssertEqual(0, again["changes"]!.GetValue<int>(), "a second preview has nothing to change: " + again.ToJsonString());
            AssertEqual(true, again["characters"]![0]!["pieces"]!.AsArray().All(p => p!["action"]!.GetValue<string>() == "keep"), "every piece is kept");
            int equips = saved.Equips.Count, partners = saved.Partners.Count;
            (_, JsonNode second) = await Apply(new JsonObject { ["id"] = a.Id }, "applying again");
            AssertEqual(0, second["documents"]!.GetValue<int>(), "applying again changes no document");
            AssertEqual(equips, Saved().Equips.Count, "applying again adds no equipment");
            AssertEqual(partners, Saved().Partners.Count, "applying again adds no CUB");

            // The skill cap holds for every skill of the character.
            void SkillsWithinCap(uint id, string who)
            {
                Character now = Saved();
                CharacterData data = now.Characters.First(c => c.Id == id);
                foreach (CharacterSkill skill in data.SkillList)
                {
                    int ceiling = Character.SkillLevelCeiling((int)skill.Id);
                    if (ceiling <= 0)
                        continue;
                    int cap = Character.EffectiveSkillCap(now.Equips, data, (int)skill.Id);
                    AssertEqual(true, skill.Level <= Math.Max(cap, 1), $"{who}: skill {skill.Id} level {skill.Level} within its cap {cap}");
                }
            }
            SkillsWithinCap(a.Id, "after the recommended gear");

            // ---- several recommendations: another one can be picked; one that is not the character's is refused ----
            int secondTarget = RecommendedGear.Targets(a.Id)[1].Id;
            JsonNode picked = await Preview($"id={a.Id}&targets={a.Id}:{secondTarget}");
            AssertEqual(secondTarget, picked["characters"]![0]!["target"]!["id"]!.GetValue<int>(), "the picked recommendation is used");
            await t.Refused("/character/recommend", new JsonObject { ["id"] = a.Id, ["targets"] = $"{a.Id}:999999" }, HttpStatusCode.BadRequest,
                "bad-target", "a recommendation that is not the character's", "err.noRecommendation");
            (HttpStatusCode badStatus, _) = await t.Send(HttpMethod.Get, $"/character/recommend?uid={uid}&id={a.Id}&worn=steal");
            AssertEqual(HttpStatusCode.BadRequest, badStatus, "an unknown choice for worn gear is refused");

            // ---- the skill cap: with every skill already at its limit, a skill resonance would pass it ----
            CharacterData b = withRec.First(c => c.Id != a.Id && c.Id != x.Id && c.Id != y.Id
                && First(c.Id).EquipResonanceTypes.Contains(2));
            await t.Ok("/character/skill/max", new JsonObject { ["id"] = b.Id }, "every skill of B is at its limit first");
            // Kept base levels: that resonance is left out.
            JsonNode kept = await Preview($"id={b.Id}&skills=keep");
            AssertEqual(true, kept["characters"]![0]!["resonances"]!.AsArray().Any(s => s!["reason"]?.GetValue<string>() == "skill-cap"),
                "with base levels kept, a skill resonance that would pass the limit is left out: " + kept["characters"]![0]!["resonances"]!.ToJsonString());
            AssertEqual(false, kept["characters"]![0]!["resonances"]!.AsArray().Any(s => s!["reason"]?.GetValue<string>() == "lowered"),
                "and no resonance lowers a base level");
            // By default: the base level comes down by what the resonance adds, so the level in battle stays at the limit.
            JsonNode capped = await Preview($"id={b.Id}");
            JsonNode bPlan = capped["characters"]![0]!;
            AssertEqual(true, bPlan["resonances"]!.AsArray().Any(s => s!["reason"]?.GetValue<string>() == "lowered"),
                "by default the resonance is set and the base level lowered: " + bPlan["resonances"]!.ToJsonString());
            AssertEqual(false, bPlan["resonances"]!.AsArray().Any(s => s!["reason"]?.GetValue<string>() == "skill-cap"), "and none is left out for the cap");
            AssertEqual(true, bPlan["clamped"]!.AsArray().Count > 0, "the lowered base levels are listed");
            (_, JsonNode bApplied) = await Apply(new JsonObject { ["id"] = b.Id }, "B gets the recommended gear");
            AssertEqual(capped.ToJsonString(), bApplied["plan"]!.ToJsonString(), "B's change is its preview");
            SkillsWithinCap(b.Id, "B after the recommended gear");
            {
                Character now = Saved();
                CharacterData data = now.Characters.First(c => c.Id == b.Id);
                foreach (JsonNode clamp in bPlan["clamped"]!.AsArray().Select(c => c!))
                {
                    int skillId = clamp["skillId"]!.GetValue<int>();
                    int level = data.SkillList.First(s => s.Id == (uint)skillId).Level;
                    AssertEqual(clamp["to"]!.GetValue<int>(), level, $"skill {skillId} is saved at the lowered level");
                    AssertEqual(Character.EffectiveSkillCap(now.Equips, data, skillId), level, $"skill {skillId}: base + bonuses is exactly its limit, so battle level is unchanged");
                }
            }
            (HttpStatusCode badSkills, _) = await t.Send(HttpMethod.Get, $"/character/recommend?uid={uid}&id={b.Id}&skills=more");
            AssertEqual(HttpStatusCode.BadRequest, badSkills, "an unknown choice for skill limits is refused");

            // ---- a piece another character wears: skipped by default, moved when asked ----
            await Apply(new JsonObject { ["id"] = x.Id, ["cub"] = 0 }, "X gets the recommended gear");
            EquipData xPiece = Worn(Saved(), x.Id, sharedSite)!;
            AssertEqual((uint)shared, xPiece.TemplateId, "X wears the shared memory");
            JsonNode yPlan = await Preview($"id={y.Id}&cub=0");
            JsonNode ySlot = Piece(yPlan, sharedSite);
            AssertEqual("skip-worn", ySlot["action"]!.GetValue<string>(), "Y's shared memory is worn by X, so the slot is skipped by default");
            AssertEqual((int)x.Id, ySlot["fromCharacter"]!.GetValue<int>(), "and the preview names X");
            await Apply(new JsonObject { ["id"] = y.Id, ["cub"] = 0 }, "Y gets the recommended gear, skipping worn pieces");
            AssertEqual(xPiece.Id, Worn(Saved(), x.Id, sharedSite)?.Id ?? 0, "X still wears the shared memory");
            AssertEqual(false, Worn(Saved(), y.Id, sharedSite)?.TemplateId == (uint)shared, "Y did not take it");
            JsonNode moving = await Preview($"id={y.Id}&cub=0&worn=move");
            AssertEqual("move", Piece(moving, sharedSite)["action"]!.GetValue<string>(), "with \"move\" the preview takes it from X");
            int beforeMove = Saved().Equips.Count;
            await Apply(new JsonObject { ["id"] = y.Id, ["cub"] = 0, ["worn"] = "move" }, "Y takes the shared memory from X");
            AssertEqual(xPiece.Id, Worn(Saved(), y.Id, sharedSite)?.Id ?? 0, "Y now wears X's piece");
            AssertEqual(false, Worn(Saved(), x.Id, sharedSite)?.Id == xPiece.Id, "X no longer wears it");
            AssertEqual(beforeMove, Saved().Equips.Count, "moving adds no equipment");
            JsonNode copying = await Preview($"id={x.Id}&cub=0&worn=copy");
            AssertEqual("copy", Piece(copying, sharedSite)["action"]!.GetValue<string>(), "with \"copy\" X would get another piece instead");

            // ---- every owned character: none skipped silently, one group, one undo ----
            // Every character the tables can add has a recommendation, so a character with none is made up from a copy.
            const uint bareId = 1_999_001;
            AssertEqual(0, RecommendedGear.Targets(bareId).Count, "the made-up character has no recommendation");
            CharacterData bareCopy = MongoDB.Bson.Serialization.BsonSerializer.Deserialize<CharacterData>(Saved().Characters[0].ToBsonDocument());
            bareCopy.Id = bareId;
            Character.collection.UpdateOne(c => c.Uid == uid, Builders<Character>.Update.Push(c => c.Characters, bareCopy));
            JsonNode all = await Preview("");
            JsonArray chars = all["characters"]!.AsArray();
            AssertEqual(Saved().Characters.Count, chars.Count, "every owned character is in the bulk preview");
            foreach (JsonNode c in chars.Select(c => c!))
            {
                uint id = c["id"]!.GetValue<uint>();
                bool none = RecommendedGear.Targets(id).Count == 0;
                AssertEqual(none ? "no-recommendation" : null, c["skipped"]?.GetValue<string>(), $"character {id} is skipped only without a recommendation");
                if (none)
                    AssertEqual(0, c["changes"]!.GetValue<int>(), $"character {id} without a recommendation is not changed");
            }
            AssertEqual(chars.Count(c => c!["skipped"] is not null), all["noRecommendation"]!.GetValue<int>(), "the count of skipped characters");
            Console.WriteLine($"Recommended gear: {chars.Count} characters, {all["noRecommendation"]} without a recommendation, {all["changes"]} changes.");
            AssertEqual(1, all["noRecommendation"]!.GetValue<int>(), "the character without a recommendation is skipped and counted");
            AssertEqual("no-recommendation", (await Preview($"id={bareId}"))["characters"]![0]!["skipped"]!.GetValue<string>(),
                "one character without a recommendation says so");

            BsonDocument charactersBefore = t.Raw("characters"), playersBefore = t.Raw();
            (string groupAll, JsonNode allApplied) = await Apply(new JsonObject(), "every character gets the recommended gear");
            AssertEqual(all.ToJsonString(), allApplied["plan"]!.ToJsonString(), "the bulk change is its preview");
            AssertEqual(true, all["changes"]!.GetValue<int>() > 0, "the bulk change changes something");
            AssertEqual(0, (await Preview(""))["changes"]!.GetValue<int>(), "after it, nothing is left to change");
            List<JsonNode> entries = (await t.Get("/history"))["items"]!.AsArray().Select(e => e!)
                .Where(e => e["note"]!.GetValue<string>() == $"player {uid}: recommended gear for all characters").ToList();
            AssertEqual(true, entries.Count >= 1, "the history names the step");
            AssertEqual("recommend.all", AscNet.Common.Database.Transfer.ToolText.Note(entries[0]["note"]!.GetValue<string>())?.Kind, "the page can say the note in its language");
            AssertEqual("recommend.one", AscNet.Common.Database.Transfer.ToolText.Note($"player {uid}: recommended gear for character {a.Id}")?.Kind, "and the one-character note");
            await t.Ok("/history/undo", new JsonObject { ["group"] = groupAll }, "one undo for every character");
            AssertEqual(charactersBefore, t.Raw("characters"), "every character's gear is back");
            AssertEqual(playersBefore, t.Raw(), "the CUB archive is back");

            // ---- the gate: refused while the game is connected or a restart is pending; the preview still answers ----
            using (t.Online())
            {
                await t.Refused("/character/recommend", new JsonObject { ["id"] = a.Id }, HttpStatusCode.Conflict, "game-online", "applying while the game is connected");
                await Preview($"id={a.Id}");
            }
            using (DbToolProbe.RestartPending())
                await t.Refused("/character/recommend", new JsonObject(), HttpStatusCode.Conflict, "restart-required", "applying before the restart");
            Console.WriteLine("Database tool recommended gear checks passed.");
        }
    }
}
