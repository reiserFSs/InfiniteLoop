using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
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
        /// "All data": every per-player collection is listed, the schema shows fields the sparse convention has not stored
        /// with their stored types, a change takes the field's type and must still load into the model, secrets and _id
        /// stay out of reach, and every save can be undone.
        /// </summary>
        private static async Task ValidateDbToolTree()
        {
            IMongoDatabase db = AscNet.Common.Common.db;
            long uid = 1_920_000_000 + Random.Shared.Next(1, 1_000_000);
            AscNet.Common.Database.Player player = CreateDrawCompatibilityPlayer(uid);
            AscNet.Common.Database.Character character = CreateDrawCompatibilityCharacter(uid);
            AscNet.Common.Database.Inventory inventory = CreateDrawCompatibilityInventory(uid, [new Item { Id = AscNet.Common.Database.Inventory.Coin, Count = 10 }]);
            await using DbToolProbe t = await DbToolProbe.Start(uid, "dbtool-tree-" + uid, player, character, inventory, stage: true);
            db.GetCollection<BsonDocument>("accounts").UpdateOne(new BsonDocument("uid", uid),
                new BsonDocument("$set", new BsonDocument { { "password", "do-not-show" }, { "token", "do-not-show-either" } }));
            db.GetCollection<BsonDocument>("commander_data").InsertOne(new BsonDocument { { "_id", uid }, { "base_level", 3 } });
            t.OnDispose(() => db.GetCollection<BsonDocument>("commander_data").DeleteMany(new BsonDocument("_id", uid)));
            ObjectId accountId = t.Raw("accounts")["_id"].AsObjectId;

            // The tree covers everything account deletion treats as the player's own.
            foreach (string field in new[] { "OwnedByUidField", "OwnedById", "Rankings" })
                foreach (string name in (string[])typeof(AccountEditor).GetField(field, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!)
                    AssertEqual(true, DataTree.Collections.Contains(name), $"'All data' lists {name}");

            // The schema comes from the models: absent sparse fields are described with their stored types.
            SchemaView players = DataTree.Schema("players");
            SchemaType root = players.Types[players.Root];
            SchemaField playerData = root.Fields.Single(f => f.Name == "player_data");
            AssertEqual("object", playerData.Node.Kind, "player_data is an object");
            SchemaType playerDataType = players.Types[playerData.Node.Type!];
            AssertEqual("int64", playerDataType.Fields.Single(f => f.Member == nameof(PlayerData.Level)).Node.Kind, "PlayerData.Level is stored as Int64");
            AssertEqual("_id", playerDataType.Fields.Single(f => f.Member == nameof(PlayerData.Id)).Name, "PlayerData.Id is stored as _id");
            BsonDocument stored = db.GetCollection<BsonDocument>("players").Find(new BsonDocument("player_data._id", uid)).First();
            SchemaField absentInt32 = root.Fields.First(f => f.Node.Kind == "int32" && !stored.Contains(f.Name) && !f.Id);
            SchemaField absentInt64 = playerDataType.Fields.First(f => f.Node.Kind == "int64" && !stored["player_data"].AsBsonDocument.Contains(f.Name));
            AssertEqual(true, absentInt32.Default is not null, "an absent field has its default for the page");
            SchemaView characters = DataTree.Schema("characters");
            SchemaField characterList = characters.Types[characters.Root].Fields.Single(f => f.Name == "characters");
            AssertEqual("array", characterList.Node.Kind, "the character list is an array");
            SchemaType characterData = characters.Types[characterList.Node.Item!.Type!];
            AssertEqual("character", characterData.Fields.Single(f => f.Member == nameof(CharacterData.Id)).Node.Label, "a character id is labelled with the character table");
            SchemaType equipData = characters.Types[characters.Types[characters.Root].Fields.Single(f => f.Name == "equips").Node.Item!.Type!];
            AssertEqual("equip", equipData.Fields.Single(f => f.Member == nameof(EquipData.TemplateId)).Node.Label, "an equip template id is labelled");
            SchemaView items = DataTree.Schema("inventory");
            SchemaType itemType = items.Types[items.Types[items.Root].Fields.Single(f => f.Name == "items").Node.Item!.Type!];
            AssertEqual("item", itemType.Fields.Single(f => f.Member == nameof(Item.Id)).Node.Label, "an item id is labelled with the item table");
            SchemaView stages = DataTree.Schema("stages");
            SchemaField stageMap = stages.Types[stages.Root].Fields.Single(f => f.Name == "stages");
            AssertEqual("map", stageMap.Node.Kind, "stage records are a map");
            AssertEqual("arrayOfDocuments", stageMap.Node.Rep, "stored as [{k, v}]");
            AssertEqual(true, DataTree.Schema("accounts").Types[DataTree.Schema("accounts").Root].Fields.Single(f => f.Name == "password").Secret,
                "the password field is marked secret");
            foreach (string name in DataTree.Collections)
                AssertEqual(true, DataTree.Schema(name).Types.Count > 0, $"{name} has a schema");

            {
                HttpClient client = t.Client;
                Task<JsonNode> Get(string path) => t.Get(path);
                async Task<(HttpStatusCode Status, JsonNode Body)> Apply(string collection, BsonValue id, string? version, params JsonObject[] ops)
                {
                    JsonObject body = new() { ["c"] = collection, ["id"] = DataTree.ToCanonical(id), ["ops"] = new JsonArray(ops) };
                    if (version is not null)
                        body["version"] = version;
                    HttpResponseMessage response = await client.PostAsync("/dbtool/api/tree/apply", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
                    return (response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync())!);
                }
                static JsonObject Op(string op, string? value, params object[] path)
                {
                    JsonArray segments = new();
                    foreach (object segment in path)
                        segments.Add(segment is int i ? JsonValue.Create(i) : JsonValue.Create((string)segment));
                    JsonObject result = new() { ["op"] = op, ["path"] = segments };
                    if (value is not null)
                        result["value"] = value;
                    return result;
                }
                async Task Refused(string collection, BsonValue id, JsonObject op, string code, string name)
                {
                    BsonDocument before = db.GetCollection<BsonDocument>(collection).Find(new BsonDocument("_id", id)).First();
                    (HttpStatusCode status, JsonNode answer) = await Apply(collection, id, DataTree.Version(before), op);
                    AssertEqual(HttpStatusCode.BadRequest, status, name + ": " + answer.ToJsonString());
                    AssertEqual(code, answer["error"]!.GetValue<string>(), name + " (code)");
                    AssertEqual(true, before.Equals(db.GetCollection<BsonDocument>(collection).Find(new BsonDocument("_id", id)).First()), name + ": nothing was written");
                }

                JsonArray listed = (await Get($"/dbtool/api/tree/documents?uid={uid}"))["items"]!.AsArray();
                string[] listedCollections = listed.Select(d => d!["collection"]!.GetValue<string>()).ToArray();
                foreach (string name in new[] { "players", "inventory", "characters", "stages", "commander_data", "accounts" })
                    AssertEqual(true, listedCollections.Contains(name), $"the player's {name} document is listed");
                AssertEqual(true, listed.All(d => d!["collection"]!.GetValue<string>() != "accounts" || !d["summary"]!.GetValue<string>().Contains("do-not-show")),
                    "the list never shows a password");
                JsonNode schema = await Get("/dbtool/api/tree/schema?c=players");
                AssertEqual(players.Root, schema["schema"]!["root"]!.GetValue<string>(), "the schema is served");

                // Secrets stay out: not shown, not changeable.
                JsonNode account = await Get($"/dbtool/api/tree/doc?c=accounts&id={Uri.EscapeDataString(DataTree.ToCanonical(accountId))}");
                AssertEqual(false, account["json"]!.GetValue<string>().Contains("do-not-show"), "the account document is shown without its password and token");
                AssertEqual(2, account["hidden"]!.AsArray().Count, "and says two fields are hidden");
                await Refused("accounts", accountId, Op("set", "\"new\"", "password"), "secret-field", "a password is not set here");

                ObjectId playerId = stored["_id"].AsObjectId;
                JsonNode doc = await Get($"/dbtool/api/tree/doc?c=players&id={Uri.EscapeDataString(DataTree.ToCanonical(playerId))}");
                string version = doc["version"]!.GetValue<string>();
                AssertEqual(true, doc["json"]!.GetValue<string>().Contains("$numberLong"), "values come as canonical Extended JSON");

                // Setting fields the sparse convention had left out creates them with the stored type.
                (HttpStatusCode setStatus, JsonNode setAnswer) = await Apply("players", playerId, version,
                    Op("set", "7", absentInt32.Name), Op("set", "{\"$numberInt\": \"9\"}", "player_data", absentInt64.Name), Op("set", "\"Tree\"", "player_data", "Name"));
                AssertEqual(HttpStatusCode.OK, setStatus, "absent fields are set: " + setAnswer.ToJsonString());
                BsonDocument afterSet = db.GetCollection<BsonDocument>("players").Find(new BsonDocument("_id", playerId)).First();
                AssertEqual(BsonType.Int32, afterSet[absentInt32.Name].BsonType, "an Int32 field is stored as Int32");
                AssertEqual(7, afterSet[absentInt32.Name].AsInt32, "with the value");
                AssertEqual(BsonType.Int64, afterSet["player_data"][absentInt64.Name].BsonType, "an Int64 field stays Int64 though the page sent an Int32");
                AssertEqual(9L, afterSet["player_data"][absentInt64.Name].AsInt64, "with the value");
                AssertEqual("Tree", afterSet["player_data"]["Name"].AsString, "a string field changes");
                AssertEqual(DataTree.Version(afterSet), setAnswer["version"]!.GetValue<string>(), "the answer carries the new version");
                AssertEqual(null, DataTree.LoadProblem(typeof(AscNet.Common.Database.Player), afterSet), "the server still loads the player");

                // A page that loaded the old version must reopen first.
                (HttpStatusCode staleStatus, JsonNode staleAnswer) = await Apply("players", playerId, version, Op("set", "1", absentInt32.Name));
                AssertEqual(HttpStatusCode.Conflict, staleStatus, "a save over a newer document is refused");
                AssertEqual("changed-since", staleAnswer["error"]!.GetValue<string>(), "and says why");

                await Refused("players", playerId, Op("set", "\"abc\"", "player_data", "Level"), "bad-value", "a word for a number is refused");
                await Refused("players", playerId, Op("set", "3000000000", absentInt32.Name), "bad-value", "a number too large for Int32 is refused");
                await Refused("players", playerId, Op("set", "{\"$oid\": \"0123456789abcdef01234567\"}", "_id"), "id-changed", "_id cannot change");
                await Refused("players", playerId, Op("unset", null, "nothing_here"), "bad-path", "an unknown field cannot be removed");

                // A save must name the document version the page loaded; without one a stale page would overwrite newer data.
                BsonDocument current = db.GetCollection<BsonDocument>("players").Find(new BsonDocument("_id", playerId)).First();
                (HttpStatusCode noVersionStatus, JsonNode noVersionAnswer) = await Apply("players", playerId, null, Op("set", "2", absentInt32.Name));
                AssertEqual(HttpStatusCode.BadRequest, noVersionStatus, "a save without a version is refused: " + noVersionAnswer.ToJsonString());
                AssertEqual("missing", noVersionAnswer["error"]!.GetValue<string>(), "and says the version is missing");
                AssertEqual(true, current.Equals(db.GetCollection<BsonDocument>("players").Find(new BsonDocument("_id", playerId)).First()),
                    "nothing was written without a version");

                // The field that says whose document it is stays: changing it would hand the data to another player (or to
                // nobody), and the game would then load a fresh or a doubled document at log-in.
                await Refused("players", playerId, Op("set", (uid + 1).ToString(), "player_data", "_id"), "owner-changed", "the player id cannot change");
                await Refused("players", playerId, Op("unset", null, "player_data"), "owner-changed", "the player data cannot be removed whole");
                BsonDocument ownedBag = db.GetCollection<BsonDocument>("inventory").Find(new BsonDocument("uid", uid)).First();
                await Refused("inventory", ownedBag["_id"], Op("set", (uid + 1).ToString(), "uid"), "owner-changed", "a bag cannot move to another player");
                await Refused("inventory", ownedBag["_id"], Op("unset", null, "uid"), "owner-changed", "a bag cannot lose its owner");
                await Refused("accounts", accountId, Op("set", (uid + 1).ToString(), "uid"), "owner-changed", "an account cannot point at another player");

                // A change that passes the types but leaves a document the server cannot read is refused.
                BsonDocument stageDoc = db.GetCollection<BsonDocument>("stages").Find(new BsonDocument("uid", uid)).First();
                await Refused("stages", stageDoc["_id"], Op("set", "[{\"k\": 10010101, \"v\": {}}, {\"k\": 10010101, \"v\": {}}]", "stages"), "not-loadable",
                    "two records for one stage are refused");

                // Lists: add, move, remove; each save goes into the history and undoes.
                BsonDocument inventoryDoc = db.GetCollection<BsonDocument>("inventory").Find(new BsonDocument("uid", uid)).First();
                JsonObject move = Op("move", null, "items", 1);
                move["to"] = 0;
                (HttpStatusCode insertStatus, JsonNode insertAnswer) = await Apply("inventory", inventoryDoc["_id"], DataTree.Version(inventoryDoc),
                    Op("insert", "{\"_id\": 2, \"Count\": 5}", "items", 1), move);
                AssertEqual(HttpStatusCode.OK, insertStatus, "an item is added and moved: " + insertAnswer.ToJsonString());
                BsonArray bag = db.GetCollection<BsonDocument>("inventory").Find(new BsonDocument("uid", uid)).First()["items"].AsBsonArray;
                AssertEqual(2, bag[0]["_id"].AsInt32, "the new item is first");
                AssertEqual(BsonType.Int64, bag[0]["Count"].BsonType, "its count is stored as Int64");
                AssertEqual(AscNet.Common.Database.Inventory.Coin, bag[1]["_id"].AsInt32, "the coin moved down");
                JsonNode names = await Get($"/dbtool/api/tree/names?kind=item&ids={AscNet.Common.Database.Inventory.Coin},999999999");
                AssertEqual(true, names["names"]![AscNet.Common.Database.Inventory.Coin.ToString()]!.GetValue<string>().Length > 0, "an item id has its name");
                AssertEqual(null, names["names"]!["999999999"], "an unknown id has none");

                BsonDocument entry = DocumentEditor.History(db, 1)[0];
                AssertEqual("inventory", entry["collection"].AsString, "the save is in the history");
                AssertEqual(true, entry["note"].AsString.Contains("insert items.1"), "with what changed");
                DocumentEditor.Undo(db, entry["_id"].AsObjectId);
                AssertEqual(true, inventoryDoc.Equals(db.GetCollection<BsonDocument>("inventory").Find(new BsonDocument("uid", uid)).First()), "undo puts the bag back");
                BsonDocument playerEntry = DocumentEditor.History(db, 10).First(e => e["collection"].AsString == "players" && e["action"].AsString == "update");
                DocumentEditor.Undo(db, playerEntry["_id"].AsObjectId);
                AssertEqual(true, stored.Equals(db.GetCollection<BsonDocument>("players").Find(new BsonDocument("_id", playerId)).First()), "undo puts the player back");
            }
        }
    }
}
