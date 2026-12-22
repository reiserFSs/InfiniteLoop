using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using AscNet.Common.Database.Transfer;
using AscNet.GameServer;
using AscNet.GameServer.Handlers;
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
        /// The tool's stage records, account deletion and server settings: stage edits match the tables and the in-game
        /// <c>stage all</c>, a deletion takes a backup and removes only that player, settings keep the rest of the file.
        /// </summary>
        private static async Task ValidateDbStagesAndAccounts()
        {
            ValidateDbServerSettingsFile();

            IMongoDatabase db = AscNet.Common.Common.db;
            long uid = 1_910_000_000 + Random.Shared.Next(1, 1_000_000);
            long other = uid + 1;
            AscNet.Common.Database.Player player = CreateDrawCompatibilityPlayer(uid);
            AscNet.Common.Database.Player otherPlayer = CreateDrawCompatibilityPlayer(other);
            string username = "dbtool-stages-" + uid;
            db.GetCollection<BsonDocument>("accounts").InsertOne(new BsonDocument { { "_id", ObjectId.GenerateNewId() }, { "uid", other }, { "username", "dbtool-stages-other-" + other } });
            AscNet.Common.Database.Player.collection.InsertOne(otherPlayer);
            AscNet.Common.Database.Character.collection.InsertOne(CreateDrawCompatibilityCharacter(other));
            AscNet.Common.Database.Inventory.collection.InsertOne(CreateDrawCompatibilityInventory(other, []));
            // The other player has the deleted one as a friend; that mention must go, the rest of their data must stay.
            db.GetCollection<BsonDocument>("players").UpdateOne(new BsonDocument("player_data._id", other),
                new BsonDocument("$push", new BsonDocument("social.Friends", new BsonDocument { { "k", uid }, { "v", 1 } })));
            await using DbToolProbe t = await DbToolProbe.Start(uid, username, player, CreateDrawCompatibilityCharacter(uid), CreateDrawCompatibilityInventory(uid, []));
            t.OnDispose(() =>
            {
                db.GetCollection<BsonDocument>("accounts").DeleteMany(new BsonDocument("uid", other));
                db.GetCollection<BsonDocument>("players").DeleteMany(new BsonDocument("player_data._id", other));
                foreach (string collection in new[] { "accounts", "characters", "inventory", "stages" })
                    db.GetCollection<BsonDocument>(collection).DeleteMany(new BsonDocument("uid", other));
            });
            {
                HttpClient client = t.Client;
                Task<JsonNode> Get(string path) => t.Get(path);
                Task<JsonNode> Ok(string path, JsonObject body, string name) => t.Ok(path, body, name);
                Task Refused(string path, JsonObject body, string code, string name) => t.Refused(path, body, HttpStatusCode.BadRequest, code, name);
                // Stage.Stages is stored as an array of { k, v } documents.
                Dictionary<long, BsonDocument> Records() => db.GetCollection<BsonDocument>("stages").Find(new BsonDocument("uid", uid)).First()["stages"]
                    .AsBsonArray.Select(e => e.AsBsonDocument).ToDictionary(e => e["k"].ToInt64(), e => e["v"].AsBsonDocument);

                // A player who never entered the game has no stage document; the page says so and nothing is created.
                JsonNode none = (await Get($"/dbtool/api/player/stages?uid={uid}"))["stages"]!;
                AssertEqual(false, none["hasStages"]!.GetValue<bool>(), "no stage records before the first game");
                await Refused("/dbtool/api/player/stage", new JsonObject { ["id"] = StageClears.Ordinary.Value[0].StageId, ["cleared"] = true }, "no-game-data",
                    "a stage edit is refused until the player has played");
                AssertEqual(0L, db.GetCollection<BsonDocument>("stages").CountDocuments(new BsonDocument("uid", uid)), "and no stage document is created");

                AscNet.Common.Database.Stage.FromUid(uid);
                JsonNode view = (await Get($"/dbtool/api/player/stages?uid={uid}"))["stages"]!;
                JsonArray chapters = view["chapters"]!.AsArray();
                AssertEqual(true, chapters.Count > 10, "story and side-story chapters are listed");
                JsonNode chapter = chapters.First(c => c!["kind"]!.GetValue<string>() == "main" && c["number"]!.GetValue<int>() == 1 && c["difficulty"]!.GetValue<int>() == 1)!;
                JsonArray chapterStages = chapter["stages"]!.AsArray();
                AssertEqual(true, chapterStages.Count > 3, "chapter 1 lists its stages");
                AssertEqual(true, chapterStages.All(s => !s!["name"]!.GetValue<string>().StartsWith('#')), "stages are named from the tables");
                long stageId = chapterStages[0]!["id"]!.GetValue<long>();

                await Ok("/dbtool/api/player/stage", new JsonObject { ["id"] = stageId, ["cleared"] = true, ["stars"] = 2 }, "a stage is cleared with two stars");
                BsonDocument record = Records()[stageId];
                AssertEqual(true, record["Passed"].AsBoolean, "the record is a clear");
                AssertEqual(3L, record["StarsMark"].ToInt64(), "two stars are the two low star bits");
                await Ok("/dbtool/api/player/stage", new JsonObject { ["id"] = stageId, ["cleared"] = false }, "the record is removed");
                AssertEqual(false, Records().ContainsKey(stageId), "the record is gone");
                await Refused("/dbtool/api/player/stage", new JsonObject { ["id"] = stageId, ["cleared"] = false }, "missing", "removing it twice is refused");
                await Refused("/dbtool/api/player/stage", new JsonObject { ["id"] = 999_999_999, ["cleared"] = true }, "bad-stage", "an unknown stage is refused");
                await Refused("/dbtool/api/player/stage", new JsonObject { ["id"] = stageId, ["cleared"] = true, ["stars"] = 4 }, "bad-stars", "four stars are refused");
                await Refused("/dbtool/api/player/stages/chapter", new JsonObject { ["chapter"] = "main:0" }, "bad-chapter", "an unknown chapter is refused");

                JsonNode cleared = await Ok("/dbtool/api/player/stages/chapter", new JsonObject { ["chapter"] = chapter["key"]!.GetValue<string>() }, "a chapter is cleared");
                AssertEqual(chapterStages.Count, cleared["result"]!["changed"]!.GetValue<int>(), "every stage of the chapter changed");
                Dictionary<long, BsonDocument> afterChapter = Records();
                AssertEqual(true, chapterStages.All(s => afterChapter.TryGetValue(s!["id"]!.GetValue<long>(), out BsonDocument? r)
                    && r["Passed"].AsBoolean && r["StarsMark"].ToInt64() == StageClears.AllStars), "each with three stars");
                JsonNode again = await Ok("/dbtool/api/player/stages/chapter", new JsonObject { ["chapter"] = chapter["key"]!.GetValue<string>() }, "clearing it again");
                AssertEqual(0, again["result"]!["changed"]!.GetValue<int>(), "changes nothing");
                AssertEqual(chapterStages.Count, (await Get($"/dbtool/api/player/stages?uid={uid}"))["stages"]!["chapters"]!.AsArray()
                    .First(c => c!["key"]!.GetValue<string>() == chapter["key"]!.GetValue<string>())!["cleared"]!.GetValue<int>(), "the page counts the chapter cleared");

                JsonNode all = await Ok("/dbtool/api/player/stages/all", new JsonObject(), "everything is cleared");
                Dictionary<long, BsonDocument> afterAll = Records();
                AssertEqual(StageClears.Ordinary.Value.Count, afterAll.Count, "the same records as the in-game stage all");
                AssertEqual(true, StageClears.Ordinary.Value.All(row => afterAll.ContainsKey(row.StageId)), "one per ordinary stage");
                AssertEqual(afterAll.Count, all["result"]!["records"]!.GetValue<int>(), "and the answer counts them");

                JsonArray history = (await Get("/dbtool/api/history"))["items"]!.AsArray();
                AssertEqual(true, history[0]!["note"]!.GetValue<string>().Contains("stage all"), "the history says what changed");
                await Ok("/dbtool/api/history/undo", new JsonObject { ["id"] = history[0]!["id"]!.GetValue<string>() }, "clearing everything is undone");
                AssertEqual(afterChapter.Count, Records().Count, "the records are back as they were");

                // Account deletion: typed confirmation, never the phone's account, a backup first, only this player's data.
                int backupsBefore = DatabaseBackups.List(DatabaseBackups.DefaultDirectory).Count(b => b.Reason == AccountEditor.BackupReason);
                await Refused("/dbtool/api/accounts/delete", new JsonObject { ["confirm"] = username + "x" }, "confirm-mismatch", "a wrong confirmation is refused");
                await Refused("/dbtool/api/accounts/delete", new JsonObject { ["uid"] = 1, ["confirm"] = username }, "no-account", "an unknown account is refused");
                IMongoCollection<BsonDocument> settings = db.GetCollection<BsonDocument>("android_settings");
                BsonDocument? selectedBefore = settings.Find(new BsonDocument("_id", "selected_account")).FirstOrDefault();
                settings.ReplaceOne(new BsonDocument("_id", "selected_account"), new BsonDocument { { "_id", "selected_account" }, { "uid", uid } }, new ReplaceOptions { IsUpsert = true });
                try
                {
                    await Refused("/dbtool/api/accounts/delete", new JsonObject { ["confirm"] = username }, "selected-account", "the phone's own account is refused");
                }
                finally
                {
                    if (selectedBefore is null) settings.DeleteOne(new BsonDocument("_id", "selected_account"));
                    else settings.ReplaceOne(new BsonDocument("_id", "selected_account"), selectedBefore);
                }
                AssertEqual(backupsBefore, DatabaseBackups.List(DatabaseBackups.DefaultDirectory).Count(b => b.Reason == AccountEditor.BackupReason),
                    "a refused deletion takes no backup");

                JsonNode deleted = (await Ok("/dbtool/api/accounts/delete", new JsonObject { ["confirm"] = username }, "the account is deleted"))["result"]!;
                string backupName = deleted["backup"]!.GetValue<string>();
                AssertEqual(true, DatabaseBackups.List(DatabaseBackups.DefaultDirectory).Any(b => b.Name == backupName && b.Reason == AccountEditor.BackupReason),
                    "a backup was taken first");
                AssertEqual(true, DatabaseArchive.Verify(DatabaseBackups.Resolve(DatabaseBackups.DefaultDirectory, backupName)).Collections.Any(c => c.Name == "accounts"),
                    "and it verifies");
                foreach (string collection in new[] { "accounts", "characters", "inventory", "stages" })
                    AssertEqual(0L, db.GetCollection<BsonDocument>(collection).CountDocuments(new BsonDocument("uid", uid)), $"{collection} of the player are gone");
                AssertEqual(0L, db.GetCollection<BsonDocument>("players").CountDocuments(new BsonDocument("player_data._id", uid)), "the player document is gone");
                AssertEqual(1L, db.GetCollection<BsonDocument>("accounts").CountDocuments(new BsonDocument("uid", other)), "the other account stays");
                AssertEqual(1L, db.GetCollection<BsonDocument>("inventory").CountDocuments(new BsonDocument("uid", other)), "and its data");
                BsonDocument otherData = db.GetCollection<BsonDocument>("players").Find(new BsonDocument("player_data._id", other)).First();
                AssertEqual(0, otherData["social"]["Friends"].AsBsonArray.Count, "the other player no longer lists the deleted one as a friend");

                JsonNode entry = (await Get("/dbtool/api/history"))["items"]!.AsArray()[0]!;
                AssertEqual(AccountEditor.HistoryAction, entry["action"]!.GetValue<string>(), "the deletion is in the history");
                AssertEqual(true, entry["note"]!.GetValue<string>().Contains(backupName), "with the backup's name");
                await Refused("/dbtool/api/history/undo", new JsonObject { ["id"] = entry["id"]!.GetValue<string>() }, "use-backup", "it is undone from the backup, not from the history");

                // Settings: what the running server reads is shown; a key the page does not offer is refused untouched.
                JsonNode shown = (await Get("/dbtool/api/settings"))["settings"]!;
                AssertEqual(true, shown["files"]!.AsArray().Count >= 1, "the settings page names the file it writes");
                string configBefore = File.ReadAllText(ServerSettings.RuntimeFile);
                await Refused("/dbtool/api/settings", new JsonObject { ["Database"] = new JsonObject { ["Port"] = 1 } }, "setting-not-editable", "a database setting is refused");
                await Refused("/dbtool/api/settings", new JsonObject { ["VerboseLevel"] = "Loud" }, "bad-setting", "an unknown log level is refused");
                AssertEqual(configBefore, File.ReadAllText(ServerSettings.RuntimeFile), "a refused change leaves the file as it was");
            }
        }

        /// <summary>The settings file is changed in place: offered keys only, every other key and both copies kept.</summary>
        private static void ValidateDbServerSettingsFile()
        {
            string dir = Path.Combine(Path.GetTempPath(), "ascnet-settings-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string runtime = Path.Combine(dir, "runtime.json"), persistent = Path.Combine(dir, "persistent.json");
            string? previous = Environment.GetEnvironmentVariable(ServerSettings.PersistentEnv);
            try
            {
                const string original = "{\n  // kept\n  \"VerboseLevel\": \"Normal\",\n  \"Database\": { \"Name\": \"keep_me\", \"Port\": 27017 },\n  \"Client\": { \"Debug\": true },\n  \"Custom\": [1, 2]\n}";
                File.WriteAllText(runtime, original);
                File.WriteAllText(persistent, original);
                Environment.SetEnvironmentVariable(ServerSettings.PersistentEnv, persistent);

                ServerSettingsView view = ServerSettings.Read(runtime);
                AssertEqual("Normal", view.VerboseLevel, "the log level is read");
                AssertEqual(2, view.Files.Count, "both the server's file and the launcher's copy are written");

                ServerSettingsView changed = ServerSettings.Update(new JsonObject { ["VerboseLevel"] = "debug", ["SkipCommonGuides"] = true }, runtime);
                AssertEqual("Debug", changed.VerboseLevel, "the new log level is saved in its usual spelling");
                AssertEqual(true, changed.SkipCommonGuides, "the tutorial switch is saved");
                foreach (string file in new[] { runtime, persistent })
                {
                    JsonObject root = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
                    AssertEqual("keep_me", root["Database"]!["Name"]!.GetValue<string>(), $"{Path.GetFileName(file)}: other settings are kept");
                    AssertEqual(true, root["Client"]!["Debug"]!.GetValue<bool>(), $"{Path.GetFileName(file)}: the mod switch is untouched");
                    AssertEqual(2, root["Custom"]!.AsArray().Count, $"{Path.GetFileName(file)}: keys the tool does not know are kept");
                    AssertEqual("Debug", root["VerboseLevel"]!.GetValue<string>(), $"{Path.GetFileName(file)}: the change is in both copies");
                }
                AssertEqual(false, Directory.GetFiles(dir).Any(f => f.EndsWith(".tmp")), "no temporary file is left");

                foreach ((JsonObject change, string code) in new (JsonObject, string)[]
                {
                    (new JsonObject { ["Database"] = new JsonObject { ["Port"] = 1 } }, "setting-not-editable"),
                    (new JsonObject { ["GameServer"] = new JsonObject { ["Host"] = "0.0.0.0" } }, "setting-not-editable"),
                    (new JsonObject { ["Client"] = new JsonObject { ["Debug"] = false } }, "setting-not-editable"),
                    (new JsonObject { ["VerboseLevel"] = "7" }, "bad-setting"),
                    (new JsonObject { ["SaveClientLogs"] = "yes" }, "bad-setting"),
                    (new JsonObject(), "missing"),
                })
                {
                    string before = File.ReadAllText(runtime);
                    try
                    {
                        ServerSettings.Update(change, runtime);
                        throw new InvalidDataException("settings change was accepted: " + change.ToJsonString());
                    }
                    catch (EditRejected rejected)
                    {
                        AssertEqual(code, rejected.Code, "refused settings change " + change.ToJsonString());
                    }
                    AssertEqual(before, File.ReadAllText(runtime), "a refused settings change writes nothing");
                }

                File.WriteAllText(runtime, "{ not json");
                try
                {
                    ServerSettings.Update(new JsonObject { ["SaveClientLogs"] = true }, runtime);
                    throw new InvalidDataException("a broken settings file was overwritten");
                }
                catch (EditRejected rejected)
                {
                    AssertEqual("bad-config", rejected.Code, "a broken settings file is reported, not replaced");
                }
                AssertEqual("{ not json", File.ReadAllText(runtime), "and left as it was");
            }
            finally
            {
                Environment.SetEnvironmentVariable(ServerSettings.PersistentEnv, previous);
                try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
            }
        }
    }
}
