using System.Reflection;
using System.Text.Json.Nodes;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Game;
using AscNet.GameServer.Handlers;
using AscNet.SDKServer.Controllers;
using AscNet.Table.V2.share.equip;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AscNet.Test
{
    internal partial class Program
    {
        /// <summary>
        /// The missions screen's warm-up and the equipment list's table lookups change nothing that is shown or saved: the
        /// warm-up leaves the player's data as it was (the daily and weekly reset still happens when the screen opens, with
        /// the same result), and the list gives every piece the same values as the per-piece helpers.
        /// </summary>
        private static async Task ValidateDbToolLighter()
        {
            IMongoDatabase db = AscNet.Common.Common.db;
            long uid = 197_000_000 + Random.Shared.Next(1, 1_000_000);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Player player = CreateDrawCompatibilityPlayer(uid);
            // A new day and a new week began since the player last played, with activeness to clear.
            player.MissionProgress ??= new MissionProgressState();
            player.MissionProgress.ResetEpoch = 1;
            player.MissionProgress.DailyResetDay = TaskModule.CurrentDailyResetPeriod(now) - 1;
            player.MissionProgress.WeeklyResetWeek = TaskModule.CurrentWeeklyResetPeriod(now) - 1;
            player.PlayerData.DailyActivenessRewardStatus = 3;
            Character character = CreateDrawCompatibilityCharacter(uid);
            Inventory inventory = CreateDrawCompatibilityInventory(uid,
                [new Item { Id = Inventory.Coin, Count = 100 }, new Item { Id = Inventory.DailyActiveness, Count = 60 }, new Item { Id = Inventory.WeeklyActiveness, Count = 200 }]);
            await using DbToolProbe t = await DbToolProbe.Start(uid, "dbtool-lighter", player, character, inventory);

            string[] collections = ["players", "characters", "inventory", "stages"];
            BsonDocument? Saved(string collection) => db.GetCollection<BsonDocument>(collection)
                .Find(collection == "players" ? new BsonDocument("player_data._id", uid) : new BsonDocument("uid", uid)).FirstOrDefault();
            Dictionary<string, BsonDocument?> Snapshot() => collections.ToDictionary(c => c, Saved);
            void Restore(Dictionary<string, BsonDocument?> snapshot)
            {
                foreach ((string collection, BsonDocument? doc) in snapshot)
                {
                    BsonDocument? current = Saved(collection);
                    if (doc is null && current is not null)
                        db.GetCollection<BsonDocument>(collection).DeleteOne(new BsonDocument("_id", current["_id"]));
                    else if (doc is not null)
                        db.GetCollection<BsonDocument>(collection).ReplaceOne(new BsonDocument("_id", doc["_id"]), doc, new ReplaceOptions { IsUpsert = true });
                }
            }
            void AssertSame(Dictionary<string, BsonDocument?> expected, string name)
            {
                foreach (string collection in collections)
                    AssertEqual(expected[collection]?.ToJson(), Saved(collection)?.ToJson(), $"{name}: {collection}");
            }
            // This player's journaled actions (one action journals each document it changed, under one group).
            long HistoryCount() => db.GetCollection<BsonDocument>("dbtool_history").Find(new BsonDocument("note", new BsonRegularExpression($"^player {uid}:")))
                .ToList().Select(e => e.GetValue("group", BsonNull.Value).ToString()).Distinct().Count();

            // ---- missions: the screen without a warm-up ----
            Dictionary<string, BsonDocument?> before = Snapshot();
            long historyBefore = HistoryCount();
            JsonNode plain = (await t.Get($"/player/missions?uid={uid}&kind=daily"))["missions"]!;
            AssertEqual(true, plain["periodReset"]!.GetValue<bool>(), "opening the screen on a new day runs the reset");
            Dictionary<string, BsonDocument?> resetWithout = Snapshot();
            AssertEqual(historyBefore + 1, HistoryCount(), "the reset is journaled");
            AssertEqual(TaskModule.CurrentDailyResetPeriod(DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
                Player.collection.Find(x => x.PlayerData.Id == uid).First().MissionProgress.DailyResetDay, "the reset moved the player to today");

            // ---- the same day again, with the warm-up first ----
            Restore(before);
            db.GetCollection<BsonDocument>("dbtool_history").DeleteMany(new BsonDocument("note", new BsonRegularExpression($"^player {uid}:")));
            historyBefore = HistoryCount();
            OfflinePlayerRest.WarmMissions(uid);
            AssertSame(before, "the warm-up saves nothing");
            AssertEqual(historyBefore, HistoryCount(), "the warm-up journals nothing");
            // The first player screen starts it in the background.
            typeof(DbToolController).GetField("missionsWarmed", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, 0);
            await t.Get($"/player?uid={uid}&equips=0");
            Task? warmup = (Task?)typeof(DbToolController).GetProperty("MissionsWarmup", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null);
            AssertEqual(true, warmup is not null, "the player screen starts the warm-up");
            await warmup!;
            AssertSame(before, "the background warm-up saves nothing");
            AssertEqual(historyBefore, HistoryCount(), "the background warm-up journals nothing");
            await t.Get($"/player?uid={uid}&equips=0");
            AssertEqual(true, ReferenceEquals(warmup, typeof(DbToolController).GetProperty("MissionsWarmup", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)),
                "the warm-up runs once");
            JsonNode warmed = (await t.Get($"/player/missions?uid={uid}&kind=daily"))["missions"]!;
            AssertEqual(plain.ToJsonString(), warmed.ToJsonString(), "the screen shows the same after a warm-up");
            AssertEqual(historyBefore + 1, HistoryCount(), "the reset is journaled when the screen opens");
            Dictionary<string, BsonDocument?> resetWith = Snapshot();
            foreach (string collection in collections)
                AssertEqual(resetWithout[collection]?.ToJson(), resetWith[collection]?.ToJson(), $"the reset saves the same {collection}");

            // ---- equipment list: every piece, with the values the per-piece helpers give ----
            OfflinePlayerBuild.AddAllEquips(uid);
            Character owned = Character.collection.Find(x => x.Uid == uid).First();
            if (owned.Equips.FirstOrDefault(e => Character.ResolveEquipTemplate(e.TemplateId) is { Site: 0, WeaponSkillId: > 0 }) is { } weapon
                && owned.Characters.FirstOrDefault() is { } wearer)
            {
                weapon.CharacterId = (int)wearer.Id;
                Character.collection.ReplaceOne(x => x.Id == owned.Id, owned);
            }
            GearEditor.GearList list = GearEditor.List(uid);
            List<EquipData> known = owned.Equips.Where(e => Character.ResolveEquipTemplate(e.TemplateId) is not null).ToList();
            AssertEqual(true, known.Count > 500, "the player holds every piece");
            AssertEqual(known.Count, list.Items.Count, "the list holds every piece, so search and selection cover them all");
            int checkedRows = 0;
            foreach (GearEditor.GearRow row in list.Items)
            {
                EquipData equip = known.First(e => e.Id == row.Id);
                EquipTable table = Character.ResolveEquipTemplate(equip.TemplateId)!;
                bool weaponRow = table.Site == 0;
                AssertEqual(PlayerBuild.MaxBreakthrough(equip.TemplateId), row.MaxBreakthrough, $"#{row.Id} highest breakthrough");
                bool resonant = TableReaderV2.Parse<EquipResonanceTable>().Any(r => r.Id == equip.TemplateId);
                AssertEqual(resonant ? EquipBuild.ResonanceSlots(table) : 0, row.ResonanceSlots, $"#{row.Id} resonance slots");
                AssertEqual(EquipBuild.CanHypertune(equip), row.CanHypertune, $"#{row.Id} hypertune");
                AssertEqual(!weaponRow && table.SuitId > 0 ? CharacterEditor.SuitName(table.SuitId) : null, row.SuitName, $"#{row.Id} suit name");
                AssertEqual(weaponRow && table.WeaponSkillId > 0 ? PlayerBuild.MaxOverrunLevel(equip.TemplateId, equip.CharacterId) : null, row.OverrunMax,
                    $"#{row.Id} overclock ceiling");
                checkedRows++;
            }
            AssertEqual(true, list.Items.Any(r => r.CanHypertune) && list.Items.Any(r => r.ResonanceSlots > 0) && list.Items.Any(r => r.SuitName is not null)
                && list.Items.Any(r => r.OverrunMax > 0), "the list covers pieces of every kind");
            Console.WriteLine($"Database tool lighter-screen checks passed ({checkedRows} pieces).");
        }
    }
}
