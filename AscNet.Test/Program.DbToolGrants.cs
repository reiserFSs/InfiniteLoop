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
using AscNet.GameServer.Handlers;
using AscNet.GameServer.Handlers.Drops;
using AscNet.SDKServer.Controllers;
using AscNet.Table.V2.share.character;
using AscNet.Table.V2.share.dormitory.furniture;
using AscNet.Table.V2.share.medal;
using AscNet.Table.V2.share.nameplate;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace AscNet.Test
{
    internal partial class Program
    {
        /// <summary>Items added one by one, mail with attachments and cosmetics, through the database tool's HTTP API.</summary>
        private static async Task ValidateDbToolGrants()
        {
            IMongoDatabase db = AscNet.Common.Common.db;
            long uid = 1_920_000_000 + Random.Shared.Next(1, 1_000_000);
            Player player = CreateDrawCompatibilityPlayer(uid);
            Character character = CreateDrawCompatibilityCharacter(uid);
            Inventory inventory = CreateDrawCompatibilityInventory(uid, [new Item { Id = Inventory.Coin, Count = 100 }]);
            await using DbToolProbe t = await DbToolProbe.Start(uid, "dbtool-grants", player, character, inventory);
            {
                HttpClient client = t.Client;
                Task<JsonNode> Get(string path) => t.Get(path);
                async Task<JsonNode> Ok(string path, JsonObject body, string name) => (await t.Ok(path, body, name))["result"]!;
                Task Refused(string path, JsonObject body, HttpStatusCode expected, string code, string name) => t.Refused(path, body, expected, code, name);
                BsonDocument Raw(string collection) => db.GetCollection<BsonDocument>(collection)
                    .Find(collection == "players" ? new BsonDocument("player_data._id", uid) : new BsonDocument("uid", uid)).First();
                long Count(int itemId) => Raw("inventory")["items"].AsBsonArray.Where(x => x["_id"].ToInt32() == itemId).Sum(x => x["Count"].ToInt64());
                JsonObject Items(params (int Id, int Count)[] entries) => new()
                {
                    ["items"] = new JsonArray(entries.Select(e => (JsonNode)new JsonObject { ["id"] = e.Id, ["count"] = e.Count }).ToArray()),
                };

                // Plain materials the bag keeps as they are (no conversion), none of them owned yet.
                JsonArray catalog = (await Get("/dbtool/api/catalog?kind=item"))["items"]!.AsArray();
                List<JsonNode> plain = catalog.Select(x => x!).Where(x => x["type"]!.GetValue<int>() == (int)AscNet.Common.ItemType.Material
                    && !x["coating"]!.GetValue<bool>() && x["max"]!.GetValue<long>() >= 50 && x["id"]!.GetValue<int>() != Inventory.Coin
                    && DropsHandlerFactory.GetDropHandler(x["id"]!.GetValue<int>()) is null).Take(4).ToList();
                AssertEqual(4, plain.Count, "the item table has plain materials to add");
                int first = plain[0]["id"]!.GetValue<int>();

                // One item the player does not own yet: it is created with the count asked for.
                AssertEqual(0L, Count(first), "the item starts unowned");
                JsonNode one = await Ok("/player/items/add", Items((first, 7)), "one unowned item is added");
                JsonNode line = one["lines"]![0]!;
                AssertEqual(7L, Count(first), "the bag now holds 7");
                AssertEqual((0L, 7L, false), (line["before"]!.GetValue<long>(), line["after"]!.GetValue<long>(), line["clamped"]!.GetValue<bool>()),
                    "the answer says 0 → 7, not cut");
                await Ok("/player/items/add", Items((first, 3)), "the same item again");
                AssertEqual(10L, Count(first), "a second add adds to the balance");

                // The add is in the history and undoes.
                JsonArray history = (await Get("/dbtool/api/history"))["items"]!.AsArray();
                JsonNode added = history.First(x => x!["note"]!.GetValue<string>().Contains($"added item {first} ×3"))!;
                AssertEqual(HttpStatusCode.OK, (await client.PostAsync("/dbtool/api/history/undo",
                    new StringContent(new JsonObject { ["id"] = added["id"]!.GetValue<string>() }.ToJsonString(), Encoding.UTF8, "application/json"))).StatusCode,
                    "the last add of the first item is undone");
                AssertEqual(7L, Count(first), "the balance is back to 7");

                // Past the limit: the count stops at the game's limit and the answer says so.
                long max = plain[1]["max"]!.GetValue<long>();
                int capped = plain[1]["id"]!.GetValue<int>();
                JsonNode cut = (await Ok("/player/items/add", Items((capped, (int)Math.Min(max + 25, int.MaxValue))), "an item past its limit"))["lines"]![0]!;
                AssertEqual((max, true, max), (Count(capped), cut["clamped"]!.GetValue<bool>(), cut["max"]!.GetValue<long>()), "it stops at the limit and says it was cut");

                // Several at once, in one change.
                JsonNode batch = await Ok("/player/items/add", Items((plain[2]["id"]!.GetValue<int>(), 2), (plain[3]["id"]!.GetValue<int>(), 4)), "a batch");
                AssertEqual(2, batch["lines"]!.AsArray().Count, "the batch answers each item");
                AssertEqual((2L, 4L), (Count(plain[2]["id"]!.GetValue<int>()), Count(plain[3]["id"]!.GetValue<int>())), "the batch added both");

                // Refusals leave the bag alone, and a refused batch adds nothing at all.
                BsonDocument bagBefore = Raw("inventory");
                await Refused("/player/items/add", Items((first, 1), (999_999_999, 1)), HttpStatusCode.BadRequest, "bad-item", "a batch with an unknown item");
                await Refused("/player/items/add", Items((first, 0)), HttpStatusCode.BadRequest, "bad-count", "a zero count");
                await Refused("/player/items/add", new JsonObject { ["items"] = new JsonArray() }, HttpStatusCode.BadRequest, "missing", "an empty batch");
                AssertEqual(bagBefore, Raw("inventory"), "refused adds change nothing");

                // A weapon coating becomes its weapon outfit, as a reward does; the bag never holds it.
                JsonNode? coating = catalog.FirstOrDefault(x => x!["coating"]!.GetValue<bool>());
                if (coating is not null)
                {
                    int coatingId = coating["id"]!.GetValue<int>();
                    JsonNode became = (await Ok("/player/items/add", Items((coatingId, 1)), "a coating"))["lines"]![0]!;
                    AssertEqual(true, became["became"]!.AsArray().Any(x => x!["type"]!.GetValue<string>() == nameof(RewardType.WeaponFashion)),
                        "the coating became a weapon outfit");
                    AssertEqual(0L, Count(coatingId), "the coating is not in the bag");
                    AssertEqual(true, Raw("characters")["weaponFashions"].AsBsonArray.Count > 0, "the weapon outfit is unlocked");
                }


                // ---- mail ----
                int characterId = TableReaderV2.Parse<CharacterTable>().Select(row => row.Id).First(id => Character.IsOwnableCharacter((uint)id));
                JsonObject mailBody = new()
                {
                    ["title"] = "Welcome back", ["content"] = "From the tool", ["days"] = 7,
                    ["goods"] = new JsonArray(new JsonObject { ["id"] = first, ["count"] = 3 }, new JsonObject { ["id"] = characterId, ["count"] = 1 }),
                };
                string mailId = (await Ok("/player/mail", mailBody, "a mail with attachments"))["id"]!.GetValue<string>();
                Player stored = BsonSerializer.Deserialize<Player>(Raw("players"));
                PlayerMail mail = stored.Mails.Single(m => m.Id == mailId);
                AssertEqual(("Cradle", "Welcome back", 0), (mail.SendName, mail.Title, mail.Status), "the mail is stored unread from Cradle");
                AssertEqual(true, mail.ExpireTime > mail.SendTime + 6 * 86400, "it keeps for 7 days");
                AssertEqual(2, mail.RewardGoodsList!.Count, "both attachments are stored");
                AssertEqual(true, mail.RewardGoodsList.All(goods => MailModule.TryProjectReward(goods, out _)), "the mail box can hand out every attachment");
                AssertEqual(((int)RewardType.Item, (uint)first, 3), (mail.RewardGoodsList[0].RewardType, mail.RewardGoodsList[0].TemplateId, mail.RewardGoodsList[0].Count),
                    "the item attachment has the reward type, id and count");
                AssertEqual((int)RewardType.Character, mail.RewardGoodsList[1].RewardType, "the character attachment is a character reward");
                NotifyMails login = MailModule.BuildNotifyMails(stored, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                AssertEqual(true, login.NewMailList.Any(m => m.Id == mailId && m.RewardGoodsList!.Count == 2), "the next login shows the mail with its attachments");
                AssertEqual(true, (await Get($"/dbtool/api/player/mails?uid={uid}"))["mails"]!.AsArray().Any(m => m!["id"]!.GetValue<string>() == mailId),
                    "the mail list shows it");
                await Refused("/player/mail", new JsonObject { ["title"] = "x", ["goods"] = new JsonArray(new JsonObject { ["id"] = capped, ["count"] = (int)Math.Min(max + 1, int.MaxValue) }) },
                    HttpStatusCode.BadRequest, "over-limit", "an attachment over the item's limit");
                await Refused("/player/mail", new JsonObject { ["title"] = "x", ["goods"] = new JsonArray(new JsonObject { ["id"] = characterId, ["count"] = 2 }) },
                    HttpStatusCode.BadRequest, "bad-attachment", "two copies of a character");
                await Refused("/player/mail", new JsonObject { ["title"] = " " }, HttpStatusCode.BadRequest, "bad-title", "an empty title");
                await Ok("/player/mail/delete", new JsonObject { ["id"] = mailId }, "the mail is deleted");
                AssertEqual(false, BsonSerializer.Deserialize<Player>(Raw("players")).Mails.Any(m => m.Id == mailId), "the mail is gone");
                db.GetCollection<BsonDocument>("players").UpdateOne(new BsonDocument("player_data._id", uid), new BsonDocument("$push",
                    new BsonDocument("mails", new PlayerMail { Id = "notice", Title = "Notice", IsForbidDelete = true }.ToBsonDocument())));
                await Refused("/player/mail/delete", new JsonObject { ["id"] = "notice" }, HttpStatusCode.BadRequest, "mail-protected", "a notice the game restores");

                // ---- cosmetics: the same rules as /unlock ----
                async Task<JsonNode> Unlock(string kind, int? id, string name, int count = 1)
                {
                    JsonObject body = new() { ["kind"] = kind, ["count"] = count };
                    if (id is null) body["all"] = true; else body["id"] = id;
                    return await Ok("/player/cosmetic", body, name);
                }
                List<MedalTable> medals = TableReaderV2.Parse<MedalTable>().ToList();
                JsonNode allMedals = await Unlock("medal", null, "every medal");
                AssertEqual((medals.Count, medals.Count), (allMedals["granted"]!.GetValue<int>(), allMedals["total"]!.GetValue<int>()), "every medal of the table is unlocked");
                AssertEqual(medals.Count, Raw("players")["unlocked_medals"].AsBsonArray.Count, "the player holds every medal");
                AssertEqual((0, medals.Count), ((await Unlock("medal", null, "every medal again"))["granted"]!.GetValue<int>(),
                    (await Unlock("medal", medals[0].Id, "one medal again"))["already"]!.GetValue<int>() + medals.Count - 1), "a second run unlocks nothing");

                // Nameplates: one per group at its top tier, as /unlock nameplate all does.
                int groups = TableReaderV2.Parse<NameplateTable>().Where(row => Character.IsGrantableNameplate(row)).Select(row => row.Group).Distinct().Count();
                await Unlock("nameplate", null, "every nameplate");
                AssertEqual(groups, BsonSerializer.Deserialize<Character>(Raw("characters")).Nameplates.Count, "one nameplate per group");

                // A portrait, an outfit and furniture.
                int portrait = (await Get("/dbtool/api/cosmetics/catalog?kind=portrait"))["items"]!.AsArray()
                    .Select(x => x!["id"]!.GetValue<int>()).First(id => !player.HeadPortraits.Any(head => head.Id == id));
                AssertEqual(1, (await Unlock("portrait", portrait, "a portrait"))["granted"]!.GetValue<int>(), "the portrait is new");
                AssertEqual(true, BsonSerializer.Deserialize<Player>(Raw("players")).HeadPortraits.Any(head => head.Id == portrait), "the player has the portrait");
                HashSet<long> defaults = TableReaderV2.Parse<CharacterTable>().Select(row => (long)row.DefaultNpcFashtionId).ToHashSet();
                int outfit = (await Get("/dbtool/api/catalog?kind=fashion"))["items"]!.AsArray().Select(x => x!["id"]!.GetValue<int>())
                    .First(id => !defaults.Contains(id) && !character.Fashions.Any(f => f.Id == id));
                AssertEqual(1, (await Unlock("fashion", outfit, "an outfit"))["granted"]!.GetValue<int>(), "the outfit is new");
                int furniture = TableReaderV2.Parse<FurnitureRewardTable>().Select(row => row.FurnitureId)
                    .First(id => TableReaderV2.Parse<FurnitureTable>().Any(row => row.Id == id));
                int storedFurniture = BsonSerializer.Deserialize<Player>(Raw("players")).Dorm.Furniture.Count;
                await Unlock("furniture", furniture, "two pieces of furniture", count: 2);
                AssertEqual(storedFurniture + 2, BsonSerializer.Deserialize<Player>(Raw("players")).Dorm.Furniture.Count, "two copies are in the dorm storage");

                JsonNode owned = (await Get($"/dbtool/api/player/cosmetics?uid={uid}"))["owned"]!;
                AssertEqual(true, owned["fashion"]!.AsArray().Any(x => x!["id"]!.GetValue<int>() == outfit), "the owned list shows the outfit");
                AssertEqual(2, owned["furniture"]!.AsArray().First(x => x!["id"]!.GetValue<int>() == furniture)!["count"]!.GetValue<int>(),
                    "the owned list counts the furniture");

                // Removing: what is in use stays, a default outfit stays, the rest goes.
                Player.collection.UpdateOne(Builders<Player>.Filter.Eq(x => x.PlayerData.Id, uid),
                    Builders<Player>.Update.Set(x => x.PlayerData.CurrMedalId, medals[0].Id));
                await Refused("/player/cosmetic/remove", new JsonObject { ["kind"] = "medal", ["id"] = medals[0].Id }, HttpStatusCode.BadRequest, "in-use", "the worn medal");
                await Ok("/player/cosmetic/remove", new JsonObject { ["kind"] = "medal", ["id"] = medals[1].Id }, "another medal");
                AssertEqual(false, BsonSerializer.Deserialize<Player>(Raw("players")).UnlockedMedals.Any(x => x.Id == medals[1].Id), "that medal is gone");
                long defaultOutfit = BsonSerializer.Deserialize<Character>(Raw("characters")).Fashions.Select(f => f.Id).FirstOrDefault(defaults.Contains);
                if (defaultOutfit != 0 && !BsonSerializer.Deserialize<Character>(Raw("characters")).Characters.Any(c => c.FashionId == defaultOutfit))
                    await Refused("/player/cosmetic/remove", new JsonObject { ["kind"] = "fashion", ["id"] = defaultOutfit }, HttpStatusCode.BadRequest,
                        "default-outfit", "a default outfit");
                await Ok("/player/cosmetic/remove", new JsonObject { ["kind"] = "fashion", ["id"] = outfit }, "the new outfit");
                await Ok("/player/cosmetic/remove", new JsonObject { ["kind"] = "furniture", ["id"] = furniture }, "one piece of furniture");
                AssertEqual(storedFurniture + 1, BsonSerializer.Deserialize<Player>(Raw("players")).Dorm.Furniture.Count, "one copy is left");
                await Refused("/player/cosmetic/remove", new JsonObject { ["kind"] = "fashion", ["id"] = outfit }, HttpStatusCode.BadRequest, "not-owned", "an outfit already gone");

                // The outfit unlock undoes from the history like any change.
                JsonNode outfitEntry = (await Get("/dbtool/api/history"))["items"]!.AsArray().First(x => x!["note"]!.GetValue<string>().Contains($"unlock fashion {outfit}"))!;
                AssertEqual(true, outfitEntry is not null, "the outfit unlock is journaled");
            }
        }
    }
}
