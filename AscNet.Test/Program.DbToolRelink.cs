using System.Net;
using System.Text.Json.Nodes;
using AscNet.Common.Database;
using AscNet.Common.Database.Transfer;
using AscNet.Common.Util;
using AscNet.Table.V2.share.dlcworld.dlcrelink;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AscNet.Test
{
    internal partial class Program
    {
        /// <summary>
        /// The database tool's DLC Relink screen through its HTTP API: reading saves nothing; levels bring their talent points;
        /// talents keep the tree's prerequisites and point budget; the game's own requests decide form, battle character and
        /// gear slots; items, gear traits, stage records and the final ranking stay within the tables; undo takes a change back.
        /// </summary>
        private static async Task ValidateDbToolRelink()
        {
            long uid = 1_960_000_000 + Random.Shared.Next(1, 1_000_000);
            const int lucia = 1021005, other = 1051005, gated = 1041005;
            List<DlcRelinkCharacterLevelTable> levelRows = TableReaderV2.Parse<DlcRelinkCharacterLevelTable>().Where(r => r.CharacterId == lucia).ToList();
            int maxLevel = levelRows.Max(r => r.Level);
            int PointsAt(int level) => levelRows.Where(r => r.Level <= level).Sum(r => r.TalentPoint);
            int someLevel = levelRows.Where(r => PointsAt(r.Level) > 0 && r.Level < maxLevel).Min(r => r.Level);
            List<DlcRelinkItemTable> items = TableReaderV2.Parse<DlcRelinkItemTable>().ToList();
            DlcRelinkEquipTable gear = TableReaderV2.Parse<DlcRelinkEquipTable>()
                .First(e => e.Type == 1 && e.MainFactorId > 0 && e.MainFactorLevel.Where(l => l > 0).Distinct().Count() >= 2);
            int lowTrait = gear.MainFactorLevel.Where(l => l > 0).Min(), highTrait = gear.MainFactorLevel.Max();
            List<int> stageIds = TableReaderV2.Parse<DlcRelinkChapterTable>().SelectMany(c => c.LevelIds.Where(id => id > 0)).Distinct().ToList();
            List<DlcRelinkFinalRankingTable> ranks = TableReaderV2.Parse<DlcRelinkFinalRankingTable>().OrderBy(r => r.RankId).ToList();

            await using DbToolProbe t = await DbToolProbe.Start(uid, "dbtool-relink", CreateDrawCompatibilityPlayer(uid), stage: true);
            Player Saved() => Player.collection.Find(x => x.PlayerData.Id == uid).First();
            async Task<JsonNode> View() => (await t.Get($"/player/relink?uid={uid}"))["relink"]!;
            Task<JsonNode> Ok(string path, JsonObject body, string name) => t.Ok(path, body, name);
            Task Refused(string path, JsonObject body, string code, string name) => t.Refused(path, body, HttpStatusCode.BadRequest, code, name);

            // ---- reading changes nothing ----
            BsonDocument untouched = t.Raw();
            JsonNode view = await View();
            AssertEqual(untouched, t.Raw(), "reading Relink saves nothing");
            AssertEqual(false, view["stored"]!.GetValue<bool>(), "the player has not played Relink yet");
            AssertEqual(5, view["characters"]!.AsArray().Count, "the activity's five characters are listed");
            AssertEqual(items.Count, view["items"]!.AsArray().Count, "every Relink item is listed");
            AssertEqual(stageIds.Count, view["chapters"]!.AsArray().Sum(c => c!["levels"]!.AsArray().Count), "every stage of the chapters is listed");
            JsonArray links = (await t.Get($"/player/content?uid={uid}"))["modes"]!.AsArray();
            AssertEqual(true, links.Any(m => m!["key"]!.GetValue<string>() == "dlc_relink"), "Relink is in the game modes list");
            AssertEqual(true, (await t.Get("/relink/equips/catalog"))["items"]!.AsArray().Any(x => x!["id"]!.GetValue<int>() == gear.Id), "the gear catalog lists the template");

            // ---- levels bring the talent points of every level up to them ----
            await Refused("/player/relink/level", new JsonObject { ["id"] = lucia, ["level"] = 0 }, "bad-number", "level 0");
            await Refused("/player/relink/level", new JsonObject { ["id"] = lucia, ["level"] = maxLevel + 1 }, "bad-number", "a level past the table");
            await Refused("/player/relink/level", new JsonObject { ["id"] = 999, ["level"] = 2 }, "bad-character", "a character that is not Relink's");
            await Ok("/player/relink/level", new JsonObject { ["id"] = lucia, ["level"] = someLevel }, "a level with talent points");
            AssertEqual(someLevel, Saved().DlcRelink.Characters[lucia].Level, "the level is saved");
            AssertEqual(PointsAt(someLevel), Saved().DlcRelink.Characters[lucia].TotalTalentPoint, "the talent points are those of the levels");
            await Ok("/player/relink/level", new JsonObject { ["id"] = lucia, ["level"] = maxLevel }, "the last level");
            AssertEqual(PointsAt(maxLevel), Saved().DlcRelink.Characters[lucia].TotalTalentPoint, "the last level's points");
            AssertEqual(0L, Saved().DlcRelink.Characters[lucia].Exp, "no experience is left at the last level");

            // ---- talents ----
            JsonNode tree = (await t.Get($"/player/relink/character?uid={uid}&id={lucia}"))["character"]!["trees"]![0]!;
            int style = tree["style"]!.GetValue<int>();
            JsonArray talents = tree["talents"]!.AsArray();
            JsonNode root = talents.First(x => x!["pre"]!.GetValue<int>() == 0 && x["max"]!.GetValue<int>() >= 1 && x["costs"]![0]!.GetValue<int>() > 0)!;
            int rootId = root["id"]!.GetValue<int>(), rootCost = root["costs"]![0]!.GetValue<int>();
            JsonNode? child = talents.FirstOrDefault(x => x!["pre"]!.GetValue<int>() == rootId);
            JsonObject Talent(int talent, int level) => new() { ["id"] = lucia, ["style"] = style, ["talent"] = talent, ["level"] = level };
            DlcRelinkTalentTreeRecord SavedTree() => Saved().DlcRelink.Characters[lucia].TalentTrees[style];
            if (child is not null)
                await Refused("/player/relink/talent", Talent(child["id"]!.GetValue<int>(), 1), "talent-pre", "a talent whose prerequisite is off");
            await Refused("/player/relink/talent", Talent(rootId, root["max"]!.GetValue<int>() + 1), "bad-number", "a talent past its maximum");
            await Refused("/player/relink/talent", Talent(1, 1), "bad-talent", "a talent of another tree");
            await Ok("/player/relink/talent", Talent(rootId, 1), "one talent on");
            AssertEqual(1, SavedTree().Talents[rootId].Level, "the talent is at level 1");
            AssertEqual(rootCost, SavedTree().UsedTalentPoints, "its points are used");
            if (child is not null)
            {
                int childId = child["id"]!.GetValue<int>();
                await Ok("/player/relink/talent", Talent(childId, 1), "the talent after it on");
                await Ok("/player/relink/talent", Talent(rootId, 0), "the first talent off");
                AssertEqual(2, SavedTree().Talents[childId].State, "a talent whose prerequisite went off is suspended, as in the game");
                await Ok("/player/relink/talent", Talent(rootId, 1), "the first talent on again");
                AssertEqual(1, SavedTree().Talents[childId].State, "the suspended talent is active again");
            }
            if (PointsAt(1) < SavedTree().UsedTalentPoints)
                await Refused("/player/relink/level", new JsonObject { ["id"] = lucia, ["level"] = 1 }, "talents-over", "a level that cannot pay the talents");
            int usedBefore = SavedTree().UsedTalentPoints;
            await Ok("/player/relink/talent/max", new JsonObject { ["id"] = lucia, ["style"] = style }, "the form's talents raised");
            AssertEqual(true, SavedTree().UsedTalentPoints > usedBefore, "more points are used");
            AssertEqual(true, SavedTree().UsedTalentPoints <= Saved().DlcRelink.Characters[lucia].TotalTalentPoint, "never more than the character has");
            await Ok("/player/relink/talent/reset", new JsonObject { ["id"] = lucia, ["style"] = style }, "the form's talents reset by the game");
            AssertEqual(0, SavedTree().UsedTalentPoints, "the points are back");
            AssertEqual(true, SavedTree().Talents.Values.All(x => x.Level == 0), "every talent is off");
            await Refused("/player/relink/talent/reset", new JsonObject { ["id"] = lucia, ["style"] = style }, "unchanged", "a reset with nothing on");
            await Ok("/player/relink/level", new JsonObject { ["id"] = lucia, ["level"] = 1 }, "back to level 1");
            if (PointsAt(1) < rootCost)
                await Refused("/player/relink/talent", Talent(rootId, 1), "talent-points", "a talent the points cannot pay");

            // ---- form and battle character: the game's own requests ----
            await Refused("/player/relink/style", new JsonObject { ["id"] = lucia, ["style"] = Saved().DlcRelink.Characters[lucia].StyleType }, "not-allowed",
                "the form the character already has");
            await Refused("/player/relink/style", new JsonObject { ["id"] = lucia, ["style"] = 9 }, "not-allowed", "a form that does not exist");
            await Ok("/player/relink/fight", new JsonObject { ["id"] = other }, "another battle character");
            AssertEqual(other, Saved().DlcRelink.FightCharacterId, "the battle character is saved");
            await Refused("/player/relink/fight", new JsonObject { ["id"] = other }, "unchanged", "the same battle character");
            await Refused("/player/relink/fight", new JsonObject { ["id"] = gated }, "not-allowed", "a character whose condition is not met");

            // ---- items ----
            DlcRelinkItemTable item = items[0];
            await Refused("/player/relink/item", new JsonObject { ["id"] = item.Id, ["count"] = item.MaxCount + 1 }, "bad-count", "a count past the limit");
            await Refused("/player/relink/item", new JsonObject { ["id"] = 1, ["count"] = 1 }, "bad-item", "an item that is not Relink's");
            await Ok("/player/relink/item", new JsonObject { ["id"] = item.Id, ["count"] = 5 }, "five of an item");
            AssertEqual(5, Saved().DlcRelink.RelinkItems[item.Id], "the count is saved");
            await Ok("/player/relink/item", new JsonObject { ["id"] = item.Id, ["count"] = 7 }, "seven of the item");
            AssertEqual(7, Saved().DlcRelink.RelinkItems[item.Id], "the new count is saved");
            await Ok("/player/relink/items/fill", new JsonObject(), "every item to its limit");
            AssertEqual(true, items.All(i => Saved().DlcRelink.RelinkItems.GetValueOrDefault(i.Id) == i.MaxCount), "every item is at its limit");
            AssertEqual(0, (await Ok("/player/relink/items/fill", new JsonObject(), "filling again"))["result"]!["documents"]!.GetValue<int>(), "a second fill changes nothing");

            // ---- gear ----
            await Refused("/player/relink/equip/add", new JsonObject { ["templateId"] = 1 }, "bad-equip", "a gear template that does not exist");
            await Refused("/player/relink/equip/add", new JsonObject { ["templateId"] = gear.Id, ["level"] = highTrait + 1 }, "bad-level", "a trait level the template lacks");
            await Refused("/player/relink/equip/add", new JsonObject { ["templateId"] = gear.Id, ["count"] = 0 }, "bad-count", "no copies");
            await Ok("/player/relink/equip/add", new JsonObject { ["templateId"] = gear.Id, ["count"] = 2, ["level"] = lowTrait }, "two copies at the lowest trait level");
            List<DlcRelinkEquipRecord> equips = Saved().DlcRelink.Equips;
            AssertEqual(2, equips.Count, "two pieces are added");
            AssertEqual(true, equips.All(e => e.MainFactors.Single().Level == lowTrait), "at the trait level asked for");
            long a = equips[0].Uid, b = equips[1].Uid;
            await Ok("/player/relink/equip/level", new JsonObject { ["equipUid"] = a, ["level"] = highTrait }, "one piece at the highest trait level");
            AssertEqual(true, Saved().DlcRelink.Equips.First(e => e.Uid == a).EquipAbility > Saved().DlcRelink.Equips.First(e => e.Uid == b).EquipAbility,
                "the higher trait gives more power");
            await Ok("/player/relink/wear", new JsonObject { ["id"] = lucia, ["slot"] = gear.Type, ["equipUid"] = a }, "the piece worn");
            AssertEqual(a, Saved().DlcRelink.Characters[lucia].Equip[gear.Type], "the slot holds the piece");
            int wrongSlot = gear.Type == 1 ? 2 : 1;
            await Refused("/player/relink/wear", new JsonObject { ["id"] = lucia, ["slot"] = wrongSlot, ["equipUid"] = b }, "not-allowed", "a slot of another type");
            await Refused("/player/relink/equip/remove", new JsonObject { ["uids"] = new JsonArray(a) }, "equipped", "deleting worn gear");
            await Ok("/player/relink/equip/lock", new JsonObject { ["uids"] = new JsonArray(b), ["locked"] = true }, "the other piece locked");
            AssertEqual(true, Saved().DlcRelink.Equips.First(e => e.Uid == b).IsLocked, "the piece is locked");
            await Refused("/player/relink/equip/remove", new JsonObject { ["uids"] = new JsonArray(b) }, "locked", "deleting locked gear");
            await Ok("/player/relink/equip/discard", new JsonObject { ["uids"] = new JsonArray(b), ["on"] = true }, "the piece marked for disposal");
            AssertEqual(false, Saved().DlcRelink.Equips.First(e => e.Uid == b).IsLocked, "a marked piece is unlocked, as in the game");
            await Ok("/player/relink/equip/max", new JsonObject { ["all"] = true }, "every trait maxed");
            AssertEqual(highTrait, Saved().DlcRelink.Equips.First(e => e.Uid == b).MainFactors.Single().Level, "the other piece's trait is at the top");
            await Ok("/player/relink/unwear", new JsonObject { ["id"] = lucia, ["slot"] = gear.Type }, "the slot emptied");
            AssertEqual(false, Saved().DlcRelink.Characters[lucia].Equip.ContainsKey(gear.Type), "the slot is empty");
            await Refused("/player/relink/unwear", new JsonObject { ["id"] = lucia, ["slot"] = gear.Type }, "not-allowed", "emptying an empty slot");
            await Ok("/player/relink/equip/remove", new JsonObject { ["uids"] = new JsonArray(a, b) }, "both pieces deleted");
            AssertEqual(0, Saved().DlcRelink.Equips.Count, "the bag is empty");

            // ---- stages ----
            await Refused("/player/relink/stage", new JsonObject { ["level"] = 1, ["cleared"] = true }, "bad-stage", "a stage that does not exist");
            await Ok("/player/relink/stage", new JsonObject { ["level"] = stageIds[0], ["cleared"] = true }, "one stage cleared");
            AssertEqual(true, Saved().DlcRelink.Levels[stageIds[0]].FirstPass && Saved().DlcRelink.Levels[stageIds[0]].PassCount == 1, "the stage counts its first clear");
            await Ok("/player/relink/stage", new JsonObject { ["level"] = stageIds[0], ["cleared"] = false }, "the stage record removed");
            AssertEqual(false, Saved().DlcRelink.Levels.ContainsKey(stageIds[0]), "the record is gone");
            await Ok("/player/relink/stages/all", new JsonObject(), "every stage cleared");
            AssertEqual(stageIds.Count, Saved().DlcRelink.Levels.Values.Count(l => l.FirstPass), "every stage counts a first clear");

            // ---- final ranking ----
            DlcRelinkFinalRankingTable high = ranks[^2], low = ranks[1];
            await Refused("/player/relink/ranking", new JsonObject(), "missing", "neither rank nor score");
            await Refused("/player/relink/ranking", new JsonObject { ["rank"] = 99 }, "bad-rank", "a rank that does not exist");
            await Refused("/player/relink/ranking", new JsonObject { ["score"] = -1 }, "bad-number", "a negative score");
            await Ok("/player/relink/ranking", new JsonObject { ["rank"] = high.RankId }, "a higher rank");
            PlayerDlcRelinkState state = Saved().DlcRelink;
            AssertEqual(high.RankId, state.FinalRankingId, "the rank is saved");
            AssertEqual(high.RankScore, state.FinalRankingScore, "the score is the rank's threshold");
            AssertEqual(high.ProtectNum, state.FinalRankingProtectNum, "the rank brings its protections");
            await Ok("/player/relink/ranking", new JsonObject { ["score"] = low.RankScore }, "a score of a lower rank");
            state = Saved().DlcRelink;
            AssertEqual(low.RankId, state.FinalRankingId, "the rank follows the score");
            AssertEqual(high.RankId, state.FinalRankingHistoryMaxRankId, "the best rank reached stays");

            // ---- tutorial, everything at once, undo ----
            await Ok("/player/relink/tutorial", new JsonObject { ["finished"] = true }, "the tutorial finished");
            AssertEqual(true, Saved().DlcRelink.FinishedTutorial, "the tutorial is saved as finished");
            await Ok("/player/relink/max", new JsonObject(), "everything maxed");
            state = Saved().DlcRelink;
            AssertEqual(true, state.Characters.Values.All(c => c.Level == levelRowsMax(c.CharacterId)), "every character is at the last level");
            AssertEqual(true, state.Characters.Values.All(c => c.TalentTrees.Values.All(tr => tr.UsedTalentPoints <= c.TotalTalentPoint)), "talents stay within the points");
            AssertEqual(true, state.Characters.Values.Any(c => c.TalentTrees.Values.Any(tr => tr.UsedTalentPoints > 0)), "talents are raised");
            JsonNode entry = await t.HistoryEntry($"player {uid}: Relink everything maxed");
            AssertEqual("relink.max", ToolText.Note(entry["note"]!.GetValue<string>())?.Kind, "the note has its kind");
            await t.Undo(entry, "everything maxed is undone");
            AssertEqual(1, Saved().DlcRelink.Characters[other].Level, "the other character is back at level 1");

            foreach ((string note, string kind) in new[]
            {
                ($"player {uid}: Relink character {lucia} style 1 talent 1001 level 2", "relink.talent"),
                ($"player {uid}: Relink character {lucia} style 2", "relink.style"),
                ($"player {uid}: Relink character {lucia} level 30", "relink.level"),
                ($"player {uid}: Relink character {lucia} slot 1 equip #4", "relink.wear"),
                ($"player {uid}: Relink equips locked (2)", "relink.equipLock"),
                ($"player {uid}: Relink equips marked for disposal (1)", "relink.equipDiscard"),
                ($"player {uid}: Relink equip {gear.Id} added ×3", "relink.equipAdd"),
                ($"player {uid}: Relink rank auto score 300", "relink.rank"),
                ($"player {uid}: Relink stage {stageIds[0]} record removed", "relink.stageOff"),
            })
                AssertEqual(kind, ToolText.Note(note)?.Kind, "note kind of " + note);

            static int levelRowsMax(int characterId) =>
                TableReaderV2.Parse<DlcRelinkCharacterLevelTable>().Where(r => r.CharacterId == characterId).Max(r => r.Level);
        }
    }
}
