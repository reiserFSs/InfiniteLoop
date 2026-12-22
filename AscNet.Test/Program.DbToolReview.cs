using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AscNet.Common.Database.Transfer;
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
        /// Regression checks for the database tool review (main 782c461): one write at a time, the raw editor's version and
        /// load checks, hidden account secrets, grouped undo, history from before an import, damaged archives, archive
        /// indexes, large uploads and the game staying closed while an export or backup reads.
        /// </summary>
        private static async Task ValidateDbToolReview(string scratch)
        {
            ValidateDbArchiveHardening(scratch).GetAwaiter().GetResult();
            ValidateDbGroupedUndo();
            await ValidateDbToolReviewHttp(scratch);
        }

        private static async Task ValidateDbArchiveHardening(string scratch)
        {
            IMongoDatabase db = AscNet.Common.Common.db.Client.GetDatabase(AscNet.Common.Common.db.DatabaseNamespace.DatabaseName + "_review");
            db.Client.DropDatabase(db.DatabaseNamespace.DatabaseName);
            try
            {
                SeedDbToolSample(db, "r");
                // A TTL index in the source would empty the collection after an import; the archive's index is kept without it.
                db.GetCollection<BsonDocument>("players").Indexes.CreateOne(new CreateIndexModel<BsonDocument>(
                    new BsonDocument("when", 1), new CreateIndexOptions { Name = "when_ttl", ExpireAfter = TimeSpan.FromSeconds(1) }));
                string source = Path.Combine(scratch, "review-source.ildb");
                await DatabaseArchive.ExportToFileAsync(db, source);
                if (!OperatingSystem.IsWindows())
                    AssertEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(source), "an archive is readable by its owner only");
                string target = Path.Combine(scratch, "review-target.ildb");
                IMongoDatabase into = db.Client.GetDatabase(db.DatabaseNamespace.DatabaseName + "_into");
                db.Client.DropDatabase(into.DatabaseNamespace.DatabaseName);
                try
                {
                    await DatabaseArchive.ImportAsync(into, source, null);
                    BsonDocument ttl = into.GetCollection<BsonDocument>("players").Indexes.List().ToList().First(i => i["name"] == "when_ttl");
                    AssertEqual(false, ttl.Contains("expireAfterSeconds"), "an archive cannot add a TTL index that deletes data");
                    AssertEqual(true, into.GetCollection<BsonDocument>("inventory").Indexes.List().ToList().Any(i => i["name"] == "uid_1"),
                        "ordinary indexes still come along");
                }
                finally
                {
                    db.Client.DropDatabase(into.DatabaseNamespace.DatabaseName);
                }

                // A key that is not an index specification is refused before anything is written.
                File.Delete(target);
                RewriteArchive(source, target, (name, data) =>
                {
                    if (name != DatabaseArchive.ManifestEntry)
                        return data;
                    JsonNode manifest = JsonNode.Parse(data)!;
                    JsonNode inventoryEntry = manifest["collections"]!.AsArray().First(c => c!["name"]!.GetValue<string>() == "inventory")!;
                    inventoryEntry["indexes"] = new JsonArray("{ \"key\" : { \"uid\" : \"$where\" }, \"name\" : \"bad\" }");
                    return Encoding.UTF8.GetBytes(manifest.ToJsonString());
                });
                ExpectArchiveRefused(target, "an index key that is not an index specification");

                // A manifest with holes is a damaged archive (400), not a server error.
                File.Delete(target);
                RewriteArchive(source, target, (name, data) => name == DatabaseArchive.ManifestEntry
                    ? Encoding.UTF8.GetBytes("{\"format\":\"cradle-db-archive\",\"version\":1,\"collections\":[null]}")
                    : data);
                ExpectArchiveRefused(target, "a manifest with an empty collection");
                File.Delete(target);
                RewriteArchive(source, target, (name, data) => name == DatabaseArchive.ManifestEntry
                    ? Encoding.UTF8.GetBytes("{\"format\":\"cradle-db-archive\",\"version\":1,\"collections\":[{\"name\":\"players\",\"count\":1,\"bytes\":1}]}")
                    : data);
                ExpectArchiveRefused(target, "a manifest without a checksum");

                // Any changed byte gives a refusal the page can explain, never another kind of error.
                byte[] bytes = await File.ReadAllBytesAsync(source);
                for (int at = 0; at < bytes.Length; at += Math.Max(1, bytes.Length / 40))
                {
                    byte[] copy = (byte[])bytes.Clone();
                    copy[at] ^= 0x5A;
                    await File.WriteAllBytesAsync(target, copy);
                    try
                    {
                        DatabaseArchive.Verify(target);
                    }
                    catch (ArchiveException)
                    {
                    }
                    catch (Exception ex)
                    {
                        throw new InvalidDataException($"a changed byte at {at} gave {ex.GetType().Name} instead of a refusal: {ex.Message}");
                    }
                }
            }
            finally
            {
                db.Client.DropDatabase(db.DatabaseNamespace.DatabaseName);
            }

            static void ExpectArchiveRefused(string path, string name)
            {
                try
                {
                    DatabaseArchive.Verify(path);
                }
                catch (ArchiveException)
                {
                    return;
                }
                throw new InvalidDataException(name + " was accepted.");
            }
        }

        /// <summary>One action's documents are undone together, or not at all; history from before an import is not undone.</summary>
        private static void ValidateDbGroupedUndo()
        {
            IMongoDatabase db = AscNet.Common.Common.db;
            string a = "dbtool_group_a_" + Guid.NewGuid().ToString("N")[..8];
            string b = "dbtool_group_b_" + Guid.NewGuid().ToString("N")[..8];
            try
            {
                BsonDocument Doc(string c) => db.GetCollection<BsonDocument>(c).Find(new BsonDocument("_id", 1)).First();
                void Put(string c, int n) => db.GetCollection<BsonDocument>(c).ReplaceOne(new BsonDocument("_id", 1),
                    new BsonDocument { { "_id", 1 }, { "n", n } }, new ReplaceOptions { IsUpsert = true });
                Put(a, 1);
                Put(b, 1);
                ObjectId first;
                using (DocumentEditor.BeginGroup())
                {
                    BsonDocument beforeA = Doc(a), beforeB = Doc(b);
                    Put(a, 2);
                    DocumentEditor.Record(db, "update", a, 1, beforeA, Doc(a), "group test a");
                    BsonDocument middleA = Doc(a);
                    Put(a, 3);
                    DocumentEditor.Record(db, "update", a, 1, middleA, Doc(a), "group test a again");
                    Put(b, 2);
                    DocumentEditor.Record(db, "update", b, 1, beforeB, Doc(b), "group test b");
                }
                List<BsonDocument> entries = DocumentEditor.History(db, 3);
                first = entries[^1]["_id"].AsObjectId;
                AssertEqual(1, entries.Select(e => e["group"]).Distinct().Count(), "one action's entries share a group");

                // A later change to one of the documents stops the whole group.
                Put(b, 9);
                ExpectUndoRefused(db, first, "changed-since", "a group whose document changed since");
                AssertEqual(3, Doc(a)["n"].ToInt32(), "a refused group undo changes nothing");
                Put(b, 2);

                DocumentEditor.Undo(db, first);
                AssertEqual(1, Doc(a)["n"].ToInt32(), "undoing one entry of a group puts every document back (changed twice)");
                AssertEqual(1, Doc(b)["n"].ToInt32(), "and the other document too");
                ExpectUndoRefused(db, first, "already-undone", "a group undone twice");

                // The undo itself is one group, so undoing it brings the action back.
                ObjectId undo = DocumentEditor.History(db, 1)[0]["_id"].AsObjectId;
                DocumentEditor.Undo(db, undo);
                AssertEqual(3, Doc(a)["n"].ToInt32(), "undoing the undo redoes the action");
                AssertEqual(2, Doc(b)["n"].ToInt32(), "for every document");

                // After an import the history describes another database.
                ObjectId redo = DocumentEditor.History(db, 1)[0]["_id"].AsObjectId;
                DocumentEditor.MarkHistoryForeign(db);
                ExpectUndoRefused(db, redo, "before-import", "a change made before an import");
            }
            finally
            {
                db.DropCollection(a);
                db.DropCollection(b);
            }

            static void ExpectUndoRefused(IMongoDatabase db, ObjectId entry, string code, string name)
            {
                try
                {
                    DocumentEditor.Undo(db, entry);
                }
                catch (EditRejected ex)
                {
                    AssertEqual(code, ex.Code, name + " (code)");
                    return;
                }
                throw new InvalidDataException(name + " was undone.");
            }
        }

        private static async Task ValidateDbToolReviewHttp(string scratch)
        {
            IMongoDatabase db = AscNet.Common.Common.db;
            long uid = 1_900_000_000 + Random.Shared.Next(1, 1_000_000);
            AscNet.Common.Database.Player player = CreateDrawCompatibilityPlayer(uid);
            AscNet.Common.Database.Character character = CreateDrawCompatibilityCharacter(uid);
            AscNet.Common.Database.Inventory inventory = CreateDrawCompatibilityInventory(uid, [new AscNet.Common.MsgPack.Item { Id = AscNet.Common.Database.Inventory.Coin, Count = 100 }]);
            string big = "dbtool_big_" + Guid.NewGuid().ToString("N")[..8];
            await using DbToolProbe t = await DbToolProbe.Start(uid, "dbtool-review", player, character, inventory);
            t.Client.Timeout = TimeSpan.FromMinutes(5);
            db.GetCollection<BsonDocument>("accounts").UpdateOne(new BsonDocument("uid", uid),
                new BsonDocument("$set", new BsonDocument { { "password", "hash-not-shown" }, { "token", "token-not-shown" } }));
            ObjectId accountId = t.Raw("accounts")["_id"].AsObjectId;
            t.OnDispose(() =>
            {
                SetRestartRequired(false);
                // The backups these imports took hold a copy of the large collection; the later HTTP test counts its own.
                foreach (BackupInfo backup in DatabaseBackups.List(DatabaseBackups.DefaultDirectory).Where(b => b.Reason == "before-import"))
                    File.Delete(backup.Path);
                db.DropCollection(big);
            });
            {
                HttpClient client = t.Client;
                Task<(HttpStatusCode Status, JsonNode Body)> Send(HttpMethod method, string path, JsonObject? body = null) => t.Send(method, path, body, addUid: false);
                void Expect(HttpStatusCode status, string code, (HttpStatusCode Status, JsonNode Body) answer, string name)
                {
                    AssertEqual(status, answer.Status, name + ": " + answer.Body.ToJsonString());
                    AssertEqual(code, answer.Body["error"]?.GetValue<string>(), name + " (code)");
                }

                // ---- the raw editor (#5) ----
                string accountJsonId = DocumentEditor.ToJson(accountId);
                (HttpStatusCode, JsonNode) account = await Send(HttpMethod.Get, $"/dbtool/api/doc?c=accounts&id={Uri.EscapeDataString(accountJsonId)}");
                string accountJson = account.Item2["json"]!.GetValue<string>();
                AssertEqual(false, accountJson.Contains("hash-not-shown") || accountJson.Contains("token-not-shown"), "the raw editor never shows a password or sign-in token");
                string accountVersion = account.Item2["version"]!.GetValue<string>();
                Expect(HttpStatusCode.BadRequest, "secret-field", await Send(HttpMethod.Post, "/dbtool/api/doc", new JsonObject
                {
                    ["c"] = "accounts", ["id"] = accountJsonId, ["version"] = accountVersion, ["json"] = accountJson.Replace("\"dbtool-review\"", "\"dbtool-review\", \"password\": \"x\""),
                }), "a password cannot be set in the raw editor");
                Expect(HttpStatusCode.BadRequest, "missing", await Send(HttpMethod.Post, "/dbtool/api/doc", new JsonObject
                {
                    ["c"] = "accounts", ["id"] = accountJsonId, ["json"] = accountJson,
                }), "a raw save without the version it was loaded at");
                var renamed = await Send(HttpMethod.Post, "/dbtool/api/doc", new JsonObject
                {
                    ["c"] = "accounts", ["id"] = accountJsonId, ["version"] = accountVersion, ["json"] = accountJson.Replace("\"dbtool-review\"", "\"dbtool-review-2\""),
                });
                AssertEqual(HttpStatusCode.OK, renamed.Status, "a raw save at the current version: " + renamed.Body.ToJsonString());
                BsonDocument storedAccount = db.GetCollection<BsonDocument>("accounts").Find(new BsonDocument("_id", accountId)).First();
                AssertEqual("hash-not-shown", storedAccount["password"].AsString, "the hidden password stays as stored");
                AssertEqual("dbtool-review-2", storedAccount["username"].AsString, "the visible change is saved");
                Expect(HttpStatusCode.Conflict, "changed-since", await Send(HttpMethod.Post, "/dbtool/api/doc", new JsonObject
                {
                    ["c"] = "accounts", ["id"] = accountJsonId, ["version"] = accountVersion, ["json"] = accountJson,
                }), "a raw save of an outdated copy (a game played in between)");
                // A shape the server cannot read is refused, so a player can always still log in.
                BsonDocument playerDoc = db.GetCollection<BsonDocument>("players").Find(new BsonDocument("player_data._id", uid)).First();
                var loaded = await Send(HttpMethod.Get, $"/dbtool/api/doc?c=players&id={Uri.EscapeDataString(DocumentEditor.ToJson(playerDoc["_id"]))}");
                Expect(HttpStatusCode.BadRequest, "not-loadable", await Send(HttpMethod.Post, "/dbtool/api/doc", new JsonObject
                {
                    ["c"] = "players", ["id"] = DocumentEditor.ToJson(playerDoc["_id"]), ["version"] = loaded.Body["version"]!.GetValue<string>(),
                    ["json"] = new BsonDocument { { "_id", playerDoc["_id"] }, { "player_data", "not a profile" } }.ToJson(DocumentEditor.Relaxed),
                }), "a raw save the server could not load");
                AssertEqual(true, db.GetCollection<BsonDocument>("players").Find(new BsonDocument("player_data._id", uid)).Any(), "the player is unchanged");

                // ---- one write at a time (#3) ----
                int[] ids = AscNet.Common.Database.Inventory.FilterClientItems(Enumerable.Range(1, 400)
                        .Select(i => new AscNet.Common.MsgPack.Item { Id = i, Count = 1 }).ToList())
                    .Select(i => i.Id).Where(i => i != AscNet.Common.Database.Inventory.Coin).Take(12).ToArray();
                var parallel = await Task.WhenAll(ids.Select(id => Send(HttpMethod.Post, "/dbtool/api/player/item", new JsonObject { ["uid"] = uid, ["id"] = id, ["count"] = 3 })));
                AssertEqual(true, parallel.All(p => p.Status == HttpStatusCode.OK), "parallel writes all succeed: " + string.Join(" | ", parallel.Select(p => p.Body.ToJsonString())));
                BsonArray stacks = db.GetCollection<BsonDocument>("inventory").Find(new BsonDocument("uid", uid)).First()["items"].AsBsonArray;
                AssertEqual(ids.Length, ids.Count(id => stacks.Any(s => s["_id"].ToInt32() == id)), "no parallel write is lost");

                // ---- a failed import that changed nothing leaves the server usable ----
                IMongoDatabase dupDb = db.Client.GetDatabase(db.DatabaseNamespace.DatabaseName + "_review_dup");
                string dupArchive = Path.Combine(scratch, "review-dup.ildb");
                try
                {
                    dupDb.GetCollection<BsonDocument>("accounts").InsertMany(new[] { new BsonDocument("_id", 1), new BsonDocument("_id", 2) });
                    string dupSource = Path.Combine(scratch, "review-dup-source.ildb");
                    await DatabaseArchive.ExportToFileAsync(dupDb, dupSource);
                    byte[] one = new BsonDocument("_id", 1).ToBson();
                    RewriteArchive(dupSource, dupArchive, (name, data) => name == "collections/accounts.bson" ? one.Concat(one).ToArray() : data, fixManifest: true);
                }
                finally
                {
                    db.Client.DropDatabase(dupDb.DatabaseNamespace.DatabaseName);
                }
                HttpResponseMessage failed = await client.PostAsync("/dbtool/api/import", new ByteArrayContent(await File.ReadAllBytesAsync(dupArchive)));
                AssertEqual(false, failed.IsSuccessStatusCode, "an archive the database refuses fails");
                AssertEqual(false, DbMaintenance.RestartRequired, "a failure before any collection changed does not need a restart");

                // ---- a large upload (#2): Kestrel's default body limit is about 28.6 MB ----
                db.GetCollection<BsonDocument>(big).InsertMany(Enumerable.Range(0, 32).Select(i =>
                    new BsonDocument { { "_id", i }, { "data", new BsonBinaryData(RandomNumberGenerator.GetBytes(1_000_000)) } }));
                HttpResponseMessage export = await client.GetAsync("/dbtool/api/export");
                AssertEqual(HttpStatusCode.OK, export.StatusCode, "the export streams an archive");
                byte[] archive = await export.Content.ReadAsByteArrayAsync();
                AssertEqual(true, archive.Length > 31_000_000, "the archive is larger than Kestrel's default limit");
                HttpResponseMessage imported = await client.PostAsync("/dbtool/api/import", new ByteArrayContent(archive));
                AssertEqual(HttpStatusCode.OK, imported.StatusCode, "a large archive is imported: " + await imported.Content.ReadAsStringAsync());
                AssertEqual(32L, db.GetCollection<BsonDocument>(big).CountDocuments(new BsonDocument()), "all of it arrived");
                AssertEqual(true, DbMaintenance.RestartRequired, "an import needs a restart");
                // The history from before the import is not undone into the new data.
                JsonArray history = (await Send(HttpMethod.Get, "/dbtool/api/history")).Body["items"]!.AsArray();
                AssertEqual(true, history.Count > 0 && history.All(h => h!["foreign"]!.GetValue<bool>()), "history from before the import is marked");
                SetRestartRequired(false);
                Expect(HttpStatusCode.Conflict, "before-import", await Send(HttpMethod.Post, "/dbtool/api/history/undo",
                    new JsonObject { ["id"] = history[0]!["id"]!.GetValue<string>() }), "a change from before the import");
            }
        }
    }
}
