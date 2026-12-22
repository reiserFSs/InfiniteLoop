using System.Net;
using System.Text.Json.Nodes;
using AscNet.Common.Database;
using AscNet.Common.Database.Transfer;
using AscNet.SDKServer.Controllers;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AscNet.Test
{
    internal partial class Program
    {
        /// <summary>
        /// The tool's conveniences end to end over HTTP: undoing a write by the change group its answer names, one player's
        /// file (export, load as a new player, load in place of a player, refusals, undo), saved item sets, and the
        /// automatic backup (settings, when it is due, never while the game is connected, how many it keeps).
        /// </summary>
        private static async Task ValidateDbToolConveniences(string scratch)
        {
            long uid = 1_980_000_000 + Random.Shared.Next(1, 1_000_000);
            await using DbToolProbe t = await DbToolProbe.Start(uid, "conv-" + uid, stage: true);
            IMongoCollection<BsonDocument> accounts = t.Db.GetCollection<BsonDocument>("accounts");
            accounts.UpdateOne(new BsonDocument("uid", uid), new BsonDocument("$set", new BsonDocument { { "token", $"draw-compat-{uid}" }, { "password", "conv-test" } }));

            // ---- a write names its change group, and undo takes that group ----
            async Task<(HttpResponseMessage Response, JsonNode Body)> Raw(HttpMethod method, string path, JsonObject? body = null)
            {
                using HttpRequestMessage request = new(method, "/dbtool/api" + path);
                if (body is not null)
                    request.Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
                HttpResponseMessage response = await t.Client.SendAsync(request);
                string text = await response.Content.ReadAsStringAsync();
                return (response, text.Length == 0 ? new JsonObject() : JsonNode.Parse(text)!);
            }
            string Group(HttpResponseMessage response) =>
                response.Headers.TryGetValues("X-DbTool-Group", out IEnumerable<string>? values) ? values.Single() : "";
            long Coins(long who) => Inventory.collection.Find(x => x.Uid == who).First().Items.First(i => i.Id == Inventory.Coin).Count;

            (HttpResponseMessage written, JsonNode writtenBody) = await Raw(HttpMethod.Post, "/player/item",
                new JsonObject { ["uid"] = uid, ["id"] = Inventory.Coin, ["count"] = 4321 });
            AssertEqual(HttpStatusCode.OK, written.StatusCode, "a write: " + writtenBody.ToJsonString());
            string group = Group(written);
            AssertEqual(true, ObjectId.TryParse(group, out _), "a journaled write names its change group");
            AssertEqual(4321L, Coins(uid), "the write landed");
            (HttpResponseMessage refused, _) = await Raw(HttpMethod.Post, "/player/item", new JsonObject { ["uid"] = uid, ["id"] = Inventory.Coin, ["count"] = -1 });
            AssertEqual(false, refused.IsSuccessStatusCode, "a refused write");
            AssertEqual("", Group(refused), "a refused write names no group");
            (HttpResponseMessage read, _) = await Raw(HttpMethod.Get, "/history");
            AssertEqual("", Group(read), "a read names no group");
            await t.Ok("/history/undo", new JsonObject { ["group"] = group }, "undo by the group the toast holds");
            AssertEqual(100L, Coins(uid), "undoing the group puts the count back");
            await t.Refused("/history/undo", new JsonObject { ["group"] = group }, HttpStatusCode.BadRequest, "already-undone", "the same group again");
            await t.Refused("/history/undo", new JsonObject { ["group"] = ObjectId.GenerateNewId().ToString() }, HttpStatusCode.NotFound, "not-found", "an unknown group");

            // ---- one player's file ----
            await t.Ok("/player/item", new JsonObject { ["id"] = Inventory.Coin, ["count"] = 777 }, "progress to carry over");
            Player.collection.UpdateOne(x => x.PlayerData.Id == uid, Builders<Player>.Update.Set(x => x.PlayerData.Name, "ConvSource"));
            HttpResponseMessage exported = await t.Client.GetAsync($"/dbtool/api/player/export?uid={uid}");
            AssertEqual(HttpStatusCode.OK, exported.StatusCode, "a player exports");
            AssertEqual(true, exported.Content.Headers.ContentDisposition?.FileName?.Trim('"').EndsWith(".ilplayer") == true, "named as a player file");
            byte[] file = await exported.Content.ReadAsByteArrayAsync();
            (PlayerArchiveManifest manifest, Dictionary<string, List<BsonDocument>> docs) = PlayerArchive.Read(file);
            AssertEqual(uid, manifest.Uid, "the file names its player");
            AssertEqual(false, docs["accounts"][0].Contains("token") || docs["players"][0].Contains("token"), "sign-in tokens stay behind");
            AssertEqual(1, docs["inventory"].Count, "the inventory is in the file");

            async Task<(HttpStatusCode Status, JsonNode Body, string Group)> Load(byte[] bytes, string query)
            {
                using ByteArrayContent content = new(bytes);
                HttpResponseMessage response = await t.Client.PostAsync("/dbtool/api/player/import?" + query, content);
                string text = await response.Content.ReadAsStringAsync();
                return (response.StatusCode, JsonNode.Parse(text)!, Group(response));
            }
            List<long> made = [];
            t.OnDispose(() =>
            {
                foreach (long other in made)
                    foreach ((string name, _, FilterDefinition<BsonDocument> filter) in DataTree.Owned(other))
                        t.Db.GetCollection<BsonDocument>(name).DeleteMany(filter);
            });
            string newName = "conv-new-" + uid;
            (HttpStatusCode status, JsonNode answer, string newGroup) = await Load(file, "mode=new&username=" + newName);
            AssertEqual(HttpStatusCode.OK, status, "loads as a new player: " + answer.ToJsonString());
            long fresh = answer["imported"]!["uid"]!.GetValue<long>();
            made.Add(fresh);
            AssertEqual(true, fresh != uid && fresh > 0, "a new uid");
            AssertEqual(uid, answer["imported"]!["sourceUid"]!.GetValue<long>(), "names where it came from");
            BsonDocument newAccount = accounts.Find(new BsonDocument("uid", fresh)).First();
            AssertEqual(newName, newAccount["username"].AsString, "under the chosen account name");
            string newToken = newAccount["token"].AsString;
            AssertEqual(true, newToken.Length == 64 && newToken != $"draw-compat-{uid}", "with a sign-in token of its own");
            Player loaded = Player.collection.Find(x => x.PlayerData.Id == fresh).First();
            AssertEqual(newToken, loaded.Token, "the player document carries the new token");
            AssertEqual("ConvSource", loaded.PlayerData.Name, "the progress came along");
            AssertEqual(777L, Coins(fresh), "the items came along");
            AssertEqual(1L, Character.collection.CountDocuments(x => x.Uid == fresh), "the characters came along");
            AssertEqual(777L, Coins(uid), "the source player is untouched");
            AssertEqual(true, ObjectId.TryParse(newGroup, out _), "the load names its change group");
            AssertEqual(true, (await t.Get("/history"))["items"]!.AsArray().Any(x => x!["text"]?["kind"]?.GetValue<string>() == "player.importNew"),
                "the history note has a kind the page translates");

            (status, answer, _) = await Load(file, "mode=new&username=" + newName);
            AssertEqual(HttpStatusCode.Conflict, status, "the same account name twice: " + answer.ToJsonString());
            AssertEqual("username-taken", answer["error"]!.GetValue<string>(), "says the name is taken");
            (status, answer, _) = await Load(file, "mode=sideways");
            AssertEqual("bad-import-mode", answer["error"]?.GetValue<string>(), "an unknown mode: " + answer.ToJsonString());
            byte[] damaged = (byte[])file.Clone();
            damaged[damaged.Length / 2] ^= 0x5A;
            (status, answer, _) = await Load(damaged, "mode=new&username=conv-bad-" + uid);
            AssertEqual(HttpStatusCode.BadRequest, status, "a damaged file is refused");
            AssertEqual("invalid-archive", answer["error"]!.GetValue<string>(), "as a file that cannot be loaded: " + answer.ToJsonString());
            (status, answer, _) = await Load([1, 2, 3, 4], "mode=new");
            AssertEqual("invalid-archive", answer["error"]!.GetValue<string>(), "a file that is not a player file");
            (status, answer, _) = await Load(file, "mode=replace&target=" + (fresh + 7_000_000));
            AssertEqual("no-account", answer["error"]?.GetValue<string>(), "replacing a player that is not here: " + answer.ToJsonString());

            // In place of a player: the target keeps its uid and account; the history can take it back.
            await t.Ok("/player/item", new JsonObject { ["id"] = Inventory.Coin, ["count"] = 9999 }, "the source moves on");
            byte[] later = await (await t.Client.GetAsync($"/dbtool/api/player/export?uid={uid}")).Content.ReadAsByteArrayAsync();
            (status, answer, string replaceGroup) = await Load(later, "mode=replace&target=" + fresh);
            AssertEqual(HttpStatusCode.OK, status, "replaces a player: " + answer.ToJsonString());
            AssertEqual(fresh, answer["imported"]!["uid"]!.GetValue<long>(), "in place");
            AssertEqual(9999L, Coins(fresh), "with the file's progress");
            AssertEqual(newToken, accounts.Find(new BsonDocument("uid", fresh)).First()["token"].AsString, "the account and its sign-in stay");
            AssertEqual(newToken, Player.collection.Find(x => x.PlayerData.Id == fresh).First().Token, "the player keeps signing in with it");
            AssertEqual(1L, Inventory.collection.CountDocuments(x => x.Uid == fresh), "one inventory, not two");
            await t.Ok("/history/undo", new JsonObject { ["group"] = replaceGroup }, "undo the replacement");
            AssertEqual(777L, Coins(fresh), "the player is as before the replacement");
            AssertEqual(1L, Inventory.collection.CountDocuments(x => x.Uid == fresh), "still one inventory after the undo");
            await t.Ok("/history/undo", new JsonObject { ["group"] = newGroup }, "undo the new player");
            AssertEqual(0L, Player.collection.CountDocuments(x => x.PlayerData.Id == fresh), "the loaded player is gone again");
            AssertEqual(0L, accounts.CountDocuments(new BsonDocument("uid", fresh)), "and its account");
            AssertEqual(true, DatabaseBackups.List(DatabaseBackups.DefaultDirectory).Any(b => b.Reason == PlayerArchive.BackupReason),
                "a backup was taken before loading");

            // ---- item sets ----
            IMongoCollection<BsonDocument> presets = t.Db.GetCollection<BsonDocument>(DbToolController.PresetCollection);
            string setName = "毎日の素材 " + uid;
            t.OnDispose(() => presets.DeleteMany(new BsonDocument("name", new BsonRegularExpression(uid.ToString()))));
            JsonArray goods = new(new JsonObject { ["id"] = Inventory.Coin, ["count"] = 5 }, new JsonObject { ["id"] = Inventory.Coin, ["count"] = 6 });
            string setId = (await t.Ok("/presets/items", new JsonObject { ["name"] = setName, ["items"] = goods }, "save a set"))["id"]!.GetValue<string>();
            JsonNode set = (await t.Get("/presets/items"))["items"]!.AsArray().First(x => x!["id"]!.GetValue<string>() == setId)!;
            AssertEqual(setName, set["name"]!.GetValue<string>(), "the set is listed by name");
            AssertEqual("[{\"id\":" + Inventory.Coin + ",\"count\":6}]", set["items"]!.ToJsonString(), "one line per item, the last count kept");
            await t.Ok("/presets/items", new JsonObject { ["id"] = setId, ["name"] = setName + " b", ["items"] = set["items"]!.DeepClone() }, "rename a set");
            AssertEqual(setName + " b", presets.Find(new BsonDocument("_id", ObjectId.Parse(setId))).First()["name"].AsString, "renamed in place");
            await t.Refused("/presets/items", new JsonObject { ["name"] = "x" + uid, ["items"] = new JsonArray(new JsonObject { ["id"] = 999_999_999, ["count"] = 1 }) },
                HttpStatusCode.BadRequest, "bad-item", "an item that does not exist");
            await t.Refused("/presets/items", new JsonObject { ["name"] = new string('n', 33), ["items"] = goods.DeepClone() }, HttpStatusCode.BadRequest, "bad-name", "a long name");
            await t.Refused("/presets/items", new JsonObject { ["name"] = "e" + uid, ["items"] = new JsonArray() }, HttpStatusCode.BadRequest, "bad-number", "an empty set");
            await t.Refused("/presets/items", new JsonObject { ["id"] = ObjectId.GenerateNewId().ToString(), ["name"] = "g" + uid, ["items"] = goods.DeepClone() },
                HttpStatusCode.NotFound, "not-found", "a set that is gone");
            // Adding a set to a player is the ordinary multi-item add (journaled, undoable).
            await t.Ok("/player/items/add", new JsonObject { ["items"] = set["items"]!.DeepClone() }, "add the set to the player");
            AssertEqual(10005L, Coins(uid), "the set's items arrived");
            AssertEqual(HttpStatusCode.OK, (await t.Send(HttpMethod.Delete, "/presets/items?id=" + setId)).Status, "delete a set");
            AssertEqual(0L, presets.CountDocuments(new BsonDocument("_id", ObjectId.Parse(setId))), "the set is gone");
            AssertEqual(true, DatabaseArchive.LocalOnlyCollections.Contains(DbToolController.PresetCollection),
                "sets belong to this install, not to an exported database");

            // ---- automatic backup ----
            DateTime now = DateTime.UtcNow;
            AutoBackupSettings daily = new(true, 24, 2);
            AssertEqual(true, AutoBackup.Due(daily, null, now), "due when there has never been a backup");
            AssertEqual(false, AutoBackup.Due(daily, now.AddHours(-23), now), "not due within the interval");
            AssertEqual(true, AutoBackup.Due(daily, now.AddHours(-24), now), "due once the interval has passed");
            AssertEqual(false, AutoBackup.Due(daily with { Enabled = false }, null, now), "never when off");
            AssertEqual(now.AddHours(1), AutoBackup.NextUtc(daily, now.AddHours(-23), now), "the next one is the last plus the interval");
            await t.Refused("/backups/auto", new JsonObject { ["hours"] = 0 }, HttpStatusCode.BadRequest, "bad-number", "an interval under an hour");
            await t.Refused("/backups/auto", new JsonObject { ["keep"] = 51 }, HttpStatusCode.BadRequest, "bad-number", "keeping too many");
            await t.Ok("/backups/auto", new JsonObject { ["enabled"] = true, ["hours"] = 24, ["keep"] = 2 }, "save the settings");
            JsonNode auto = await t.Get("/backups/auto");
            AssertEqual(2, auto["settings"]!["keep"]!.GetValue<int>(), "the settings read back");
            AssertEqual(true, File.Exists(Path.Combine(scratch, AutoBackup.FileName)), "kept in this install's tool folder");
            DateTime farAhead = now.AddDays(60);
            using (t.Online())
                AssertEqual(null, await DbToolController.TryAutoBackupAsync(farAhead), "never while the game is connected");
            using (DbToolProbe.RestartPending())
                AssertEqual(null, await DbToolController.TryAutoBackupAsync(farAhead), "never while a restart is pending");
            AssertEqual(null, await DbToolController.TryAutoBackupAsync(DateTime.UtcNow), "not when a backup was just taken");
            string? first = await DbToolController.TryAutoBackupAsync(farAhead);
            AssertEqual(true, first is not null, "taken once due");
            AssertEqual(AutoBackup.Reason, DatabaseBackups.List(DatabaseBackups.DefaultDirectory).First(b => b.Name == first).Reason, "marked as automatic");
            for (int i = 0; i < 2; i++)
            {
                await Task.Delay(1100); // backup names carry the second they were taken
                AssertEqual(true, await DbToolController.TryAutoBackupAsync(farAhead) is not null, "another automatic backup");
            }
            List<BackupInfo> autos = DatabaseBackups.List(DatabaseBackups.DefaultDirectory).Where(b => b.Reason == AutoBackup.Reason).ToList();
            AssertEqual(2, autos.Count, "only the newest two automatic backups are kept");
            AssertEqual(false, autos.Any(b => b.Name == first), "the oldest went first");
            AssertEqual(true, DatabaseBackups.List(DatabaseBackups.DefaultDirectory).Any(b => b.Reason == PlayerArchive.BackupReason),
                "other backups are not pruned with them");
            await t.Ok("/backups/auto", new JsonObject { ["keep"] = 1 }, "keep fewer");
            AssertEqual(1, DatabaseBackups.List(DatabaseBackups.DefaultDirectory).Count(b => b.Reason == AutoBackup.Reason), "fewer kept at once");
            await t.Ok("/backups/auto", new JsonObject { ["enabled"] = false }, "turn it off");
            AssertEqual(null, await DbToolController.TryAutoBackupAsync(farAhead), "off means none");
            AssertEqual(1, (await t.Get("/backups/auto"))["settings"]!["keep"]!.GetValue<int>(), "turning it off keeps the other settings");
            File.Delete(AutoBackup.SettingsPath);
        }
    }
}
