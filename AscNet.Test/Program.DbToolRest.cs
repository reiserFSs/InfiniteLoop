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
using AscNet.Table.V2.share.dormitory;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AscNet.Test
{
    internal partial class Program
    {
        /// <summary>The missions, dormitory, teams, friends, research records and guild editors of the database tool, through its HTTP API.</summary>
        private static async Task ValidateDbToolRest()
        {
            IMongoDatabase db = AscNet.Common.Common.db;
            long uid = 194_000_000 + Random.Shared.Next(1, 1_000_000);
            long friendUid = uid + 1, strangerUid = uid + 2;
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            List<int> ownable = PlayerEditor.Catalog("character").Select(row => row.Id).Take(4).ToList();
            AssertEqual(4, ownable.Count, "the table has ownable characters");
            DormitoryTable paidRoom = TableReaderV2.Parse<DormitoryTable>().First(row => (row.IsFree ?? 0) == 0);

            Player NewPlayer(long id)
            {
                Player created = CreateDrawCompatibilityPlayer(id);
                created.PlayerData.HonorLevel = 0;
                return created;
            }
            Player player = NewPlayer(uid);
            player.TeamGroups[1] = new TeamGroupDatum { TeamId = 1, TeamType = 1, CaptainPos = 1, FirstFightPos = 1, TeamData = new() { [1] = ownable[0], [2] = 0, [3] = 0 } };
            player.Social.Blocked[(uint)strangerUid] = (uint)now;
            player.DrawState.HistoryByGroup[1] = new PlayerDrawHistoryGroupState
            {
                HistoryBySubType = { [1] = [new PlayerDrawHistoryRecord { RewardGoods = new RewardGoods { RewardType = 1, TemplateId = Inventory.Coin, Count = 1 }, DrawTime = now }] },
            };
            player.DrawState.ProgressByDrawId[101] = new PlayerDrawProgress { TodayCount = 5, TotalCount = 50 };
            player.GuildState.JoinCdEnd = now + 3600;
            Character character = CreateDrawCompatibilityCharacter(uid);
            foreach (int id in ownable.Take(3))
                character.AddCharacter((uint)id);
            Inventory inventory = CreateDrawCompatibilityInventory(uid, [new Item { Id = Inventory.Coin, Count = 100 }]);
            Player friend = NewPlayer(friendUid);
            Player stranger = NewPlayer(strangerUid);
            Player.collection.InsertMany([friend, stranger]);
            Character.collection.InsertMany([CreateDrawCompatibilityCharacter(friendUid), CreateDrawCompatibilityCharacter(strangerUid)]);
            Inventory.collection.InsertMany([CreateDrawCompatibilityInventory(friendUid, []), CreateDrawCompatibilityInventory(strangerUid, [])]);
            await using DbToolProbe t = await DbToolProbe.Start(uid, "dbtool-rest", player, character, inventory);
            t.OnDispose(() =>
            {
                foreach (long id in new[] { friendUid, strangerUid })
                {
                    Player.collection.DeleteMany(x => x.PlayerData.Id == id);
                    Character.collection.DeleteMany(x => x.Uid == id);
                    Inventory.collection.DeleteMany(x => x.Uid == id);
                }
            });
            {
                HttpClient client = t.Client;
                Task<(HttpStatusCode Status, JsonNode Body)> Send(HttpMethod method, string path, JsonObject? body = null) => t.Send(method, path, body);
                Task<JsonNode> Get(string path) => t.Get(path);
                Task<JsonNode> Ok(string path, JsonObject body, string name) => t.Ok(path, body, name);
                Task Refused(string path, JsonObject body, HttpStatusCode expected, string code, string name) => t.Refused(path, body, expected, code, name);
                Player Saved(long id = 0) => Player.collection.Find(x => x.PlayerData.Id == (id == 0 ? uid : id)).First();
                Inventory SavedBag() => Inventory.collection.Find(x => x.Uid == uid).First();
                async Task Undo(string noteContains, string name) => await t.Undo(await t.HistoryEntry(noteContains), name);

                // ---- missions: listed as the game sends them; achieve and claim the game's way ----
                JsonNode missions = (await Get($"/player/missions?uid={uid}&kind=daily"))["missions"]!;
                JsonArray daily = missions["tasks"]!.AsArray();
                // Reading again in the same period changes nothing, so it adds no history entry.
                int historyBefore = (await Get("/history"))["items"]!.AsArray().Count;
                await Get($"/player/missions?uid={uid}&kind=daily");
                AssertEqual(historyBefore, (await Get("/history"))["items"]!.AsArray().Count, "reading missions again journals nothing");
                AssertEqual(true, daily.Count > 0, "daily missions are listed");
                AssertEqual(true, daily.All(x => x!["kind"]!.GetValue<string>() == "daily"), "only daily missions are listed");
                await Refused("/player/missions/achieve", new JsonObject { ["id"] = 999_999_999 }, HttpStatusCode.BadRequest, "bad-task", "an unknown mission");
                int achievedId = 0;
                foreach (JsonNode? task in daily.Where(x => x!["state"]!.GetValue<int>() == 1))
                {
                    (HttpStatusCode status, JsonNode answer) = await Send(HttpMethod.Post, "/player/missions/achieve", new JsonObject { ["id"] = task!["id"]!.GetValue<int>() });
                    if (status == HttpStatusCode.OK) { achievedId = task["id"]!.GetValue<int>(); break; }
                    AssertEqual("derived", answer["error"]!.GetValue<string>(), "a mission that cannot be achieved here says why");
                }
                AssertEqual(true, achievedId > 0, "some daily mission can be achieved");
                JsonNode Find(JsonNode list, int id) => list["missions"]!["tasks"]!.AsArray().First(x => x!["id"]!.GetValue<int>() == id)!;
                AssertEqual(3, Find(await Get($"/player/missions?uid={uid}&kind=daily"), achievedId)["state"]!.GetValue<int>(), "the mission is achieved");
                await Ok("/player/missions/claim", new JsonObject { ["id"] = achievedId }, "claiming through the game's request");
                AssertEqual(true, Saved().MissionProgress.ClaimedTaskIds.Contains(achievedId), "the claim is recorded");
                await Refused("/player/missions/claim", new JsonObject { ["id"] = achievedId }, HttpStatusCode.BadRequest, "already", "a second claim");
                int receiptsClaimed = SavedBag().AppliedRewardClaims.Count;
                await Ok("/player/missions/unclaim", new JsonObject { ["id"] = achievedId }, "claimable again");
                AssertEqual(false, Saved().MissionProgress.ClaimedTaskIds.Contains(achievedId), "the claim is taken back");
                AssertEqual(receiptsClaimed - 1, SavedBag().AppliedRewardClaims.Count, "the reward receipt goes with the claim");
                long coins = SavedBag().CombinedCount(Inventory.Coin, DateTimeOffset.UtcNow);
                await Ok("/player/missions/mark-claimed", new JsonObject { ["id"] = achievedId }, "claimed without the reward");
                AssertEqual(true, Saved().MissionProgress.ClaimedTaskIds.Contains(achievedId), "marked claimed");
                AssertEqual(coins, SavedBag().CombinedCount(Inventory.Coin, DateTimeOffset.UtcNow), "marking claimed gives nothing");
                await Undo($"mission {achievedId} marked claimed", "the mark undoes");
                AssertEqual(false, Saved().MissionProgress.ClaimedTaskIds.Contains(achievedId), "the undo takes the mark back");
                long itemsBefore = SavedBag().Items.Sum(item => (long)item.Count);
                await Ok("/player/missions/claim", new JsonObject { ["id"] = achievedId }, "claiming again after the unclaim");
                AssertEqual(receiptsClaimed, SavedBag().AppliedRewardClaims.Count, "the second claim writes the receipt again");
                AssertEqual(true, SavedBag().Items.Sum(item => (long)item.Count) > itemsBefore, "the second claim pays the reward again");

                // ---- activeness ----
                JsonNode activeness = missions["activeness"]!.AsArray().First(x => x!["type"]!.GetValue<int>() == 1)!;
                int top = activeness["max"]!.GetValue<int>();
                await Refused("/player/activeness", new JsonObject { ["type"] = 1, ["value"] = top + 1 }, HttpStatusCode.BadRequest, "bad-number", "activeness past the last milestone");
                await Ok("/player/activeness", new JsonObject { ["type"] = 1, ["value"] = top }, "activeness to the top");
                AssertEqual((long)top, SavedBag().Items.First(x => x.Id == Inventory.DailyActiveness).Count, "the activeness is in the bag");
                await Ok("/player/activeness/claim", new JsonObject { ["type"] = 1 }, "activeness rewards through the game's request");
                AssertEqual(true, Saved().PlayerData.DailyActivenessRewardStatus != 0, "the rewards are claimed");
                await Ok("/player/activeness/reset", new JsonObject { ["type"] = 1 }, "activeness rewards claimable again");
                AssertEqual(0L, Saved().PlayerData.DailyActivenessRewardStatus, "the claims are cleared");

                // ---- dormitory ----
                Dictionary<int, long> bagBefore = SavedBag().Items.GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.Sum(x => x.Count));
                await Ok("/player/dorm/room", new JsonObject { ["id"] = paidRoom.Id }, "a paid room opens at no cost");
                AssertEqual(true, Saved().Dorm.Rooms.Any(x => x.Id == paidRoom.Id), "the room is open");
                AssertEqual(true, Saved().Dorm.Furniture.Any(x => x.DormitoryId == paidRoom.Id) || (paidRoom.InitFurniture?.Count ?? 0) == 0,
                    "its starting furniture comes with it");
                Dictionary<int, long> bagAfter = SavedBag().Items.GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.Sum(x => x.Count));
                AssertEqual(true, bagBefore.All(pair => bagAfter.GetValueOrDefault(pair.Key) == pair.Value), "opening the room took nothing from the bag");
                await Refused("/player/dorm/room", new JsonObject { ["id"] = paidRoom.Id }, HttpStatusCode.BadRequest, "already", "opening it twice");
                await Ok("/player/dorm/place", new JsonObject { ["characterId"] = ownable[0], ["roomId"] = paidRoom.Id }, "a character moves in");
                AssertEqual(paidRoom.Id, Saved().Dorm.Characters.First(x => x.CharacterId == ownable[0]).DormitoryId, "the character lives there");
                // A step the game refuses half-way leaves nothing behind: moving out of the room ran (and saved) before the
                // closed target room was refused, and the refusal must put the character back.
                int closedRoom = TableReaderV2.Parse<DormitoryTable>().First(row => Saved().Dorm.Rooms.All(x => x.Id != row.Id)).Id;
                BsonDocument beforeRefusal = db.GetCollection<BsonDocument>("players").Find(new BsonDocument("player_data._id", uid)).First();
                int historyBeforeRefusal = (await Get("/history"))["items"]!.AsArray().Count;
                await Refused("/player/dorm/place", new JsonObject { ["characterId"] = ownable[0], ["roomId"] = closedRoom }, HttpStatusCode.BadRequest, "not-owned",
                    "moving to a room that is not open");
                AssertEqual(paidRoom.Id, Saved().Dorm.Characters.First(x => x.CharacterId == ownable[0]).DormitoryId, "a refused move leaves the character where it was");
                AssertEqual(true, beforeRefusal.Equals(db.GetCollection<BsonDocument>("players").Find(new BsonDocument("player_data._id", uid)).First()),
                    "a refused step leaves the player document as it was");
                AssertEqual(historyBeforeRefusal, (await Get("/history"))["items"]!.AsArray().Count, "a refused step journals nothing");
                await Refused("/player/dorm/place", new JsonObject { ["characterId"] = ownable[3], ["roomId"] = paidRoom.Id }, HttpStatusCode.BadRequest, "not-owned",
                    "a character the player lacks");
                await Ok("/player/dorm/character", new JsonObject { ["characterId"] = ownable[0], ["mood"] = 42 }, "mood set");
                AssertEqual(4200, Saved().Dorm.Characters.First(x => x.CharacterId == ownable[0]).Mood, "mood is stored the game's way (x100)");
                await Refused("/player/dorm/character", new JsonObject { ["characterId"] = ownable[0], ["mood"] = 101 }, HttpStatusCode.BadRequest, "bad-number", "mood past 100");
                await Ok("/player/dorm/place", new JsonObject { ["characterId"] = ownable[0], ["roomId"] = 0 }, "the character moves out");
                AssertEqual(-1, Saved().Dorm.Characters.First(x => x.CharacterId == ownable[0]).DormitoryId, "the character left");
                await Ok("/player/dorm/rename", new JsonObject { ["id"] = paidRoom.Id, ["name"] = "Home" }, "a room is renamed");
                AssertEqual("Home", Saved().Dorm.Rooms.First(x => x.Id == paidRoom.Id).Name, "the name is saved");
                JsonNode dorm = (await Get($"/player/dorm?uid={uid}"))["dorm"]!;
                AssertEqual(3, dorm["characters"]!.AsArray().Count, "every owned character is listed");

                // ---- teams ----
                await Ok("/player/team", new JsonObject { ["id"] = 1, ["members"] = new JsonArray(ownable[1], ownable[0], 0), ["captainPos"] = 2, ["firstFightPos"] = 1, ["name"] = "A" }, "a team set");
                TeamGroupDatum team = Saved().TeamGroups[1];
                AssertEqual((long)ownable[1], team.TeamData[1], "position 1");
                AssertEqual(2L, team.CaptainPos, "the leader");
                AssertEqual("A", team.TeamName, "the name");
                await Refused("/player/team", new JsonObject { ["id"] = 1, ["members"] = new JsonArray(ownable[3], 0, 0), ["captainPos"] = 1, ["firstFightPos"] = 1 },
                    HttpStatusCode.BadRequest, "not-owned", "a character the player lacks");
                await Refused("/player/team", new JsonObject { ["id"] = 1, ["members"] = new JsonArray(ownable[0], ownable[0], 0), ["captainPos"] = 1, ["firstFightPos"] = 1 },
                    HttpStatusCode.BadRequest, "bad-team", "the same character twice");
                await Refused("/player/team", new JsonObject { ["id"] = 1, ["members"] = new JsonArray(ownable[0], 0, 0), ["captainPos"] = 2, ["firstFightPos"] = 1 },
                    HttpStatusCode.BadRequest, "bad-team", "an empty leader position");

                // ---- friends: both sides change, through the game's requests ----
                await Ok("/player/friend/apply", new JsonObject { ["uid"] = friendUid, ["id"] = uid }, "a friend request arrives");
                AssertEqual(true, Saved().Social.Applications.ContainsKey((uint)friendUid), "the request is waiting");
                await Ok("/player/friend/answer", new JsonObject { ["id"] = friendUid, ["accept"] = true }, "the request accepted");
                AssertEqual(true, Saved().Social.Friends.ContainsKey((uint)friendUid) && Saved(friendUid).Social.Friends.ContainsKey((uint)uid), "friends on both sides");
                await Ok("/player/friend/remark", new JsonObject { ["id"] = friendUid, ["remark"] = "mate" }, "a note");
                AssertEqual("mate", Saved().Social.Remarks[(uint)friendUid], "the note is saved");
                JsonNode social = (await Get($"/player/social?uid={uid}"))["social"]!;
                AssertEqual(1, social["friends"]!.AsArray().Count, "the friend is listed");
                await Ok("/player/friend/remove", new JsonObject { ["id"] = friendUid }, "a friend removed");
                AssertEqual(false, Saved().Social.Friends.ContainsKey((uint)friendUid) || Saved(friendUid).Social.Friends.ContainsKey((uint)uid), "removed on both sides");
                await Undo($"remove friend {friendUid}", "the removal undoes for this player");
                await Refused("/player/friend/remove", new JsonObject { ["id"] = strangerUid }, HttpStatusCode.BadRequest, "not-friend", "removing a stranger");
                await Ok("/player/friend/unblock", new JsonObject { ["id"] = strangerUid }, "unblocked");
                AssertEqual(false, Saved().Social.Blocked.ContainsKey((uint)strangerUid), "the block is gone");

                // ---- research records and guild ----
                JsonNode draws = (await Get($"/player/draws?uid={uid}"))["draws"]!;
                AssertEqual(1, draws["groups"]!.AsArray().Count, "the history is listed");
                AssertEqual(PlayerEditor.Catalog("item").First(x => x.Id == Inventory.Coin).Name, draws["groups"]![0]!["latest"]![0]!["name"]!.GetValue<string>(), "records carry names");
                await Ok("/player/draws/today", new JsonObject { ["id"] = 101 }, "today's count reset");
                AssertEqual(0, Saved().DrawState.ProgressByDrawId[101].TodayCount, "today is 0");
                AssertEqual(50, Saved().DrawState.ProgressByDrawId[101].TotalCount, "the total stays");
                await Ok("/player/draws/clear", new JsonObject { ["id"] = 1 }, "history cleared");
                AssertEqual(false, Saved().DrawState.HistoryByGroup.ContainsKey(1), "the history is gone");
                JsonNode guild = (await Get($"/player/guild?uid={uid}"))["guild"]!;
                AssertEqual(true, guild["guildId"] is null, "no guild");
                await Ok("/player/guild/cooldown", new JsonObject(), "the wait cleared");
                AssertEqual(0L, Saved().GuildState.JoinCdEnd, "can join now");
                await Refused("/player/guild/cooldown", new JsonObject(), HttpStatusCode.BadRequest, "no-cooldown", "clearing it twice");
            }
        }
    }
}
