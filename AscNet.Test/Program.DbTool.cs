using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using AscNet.Common.Database.Transfer;
using AscNet.Common.Util;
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
        private static void ValidateDbTool(string? part = null)
        {
            string scratch = Path.Combine(Path.GetTempPath(), "ascnet-dbtool-" + Guid.NewGuid().ToString("N"));
            string? previousToolDir = Environment.GetEnvironmentVariable("ASCNET_DB_TOOL_DIR");
            Environment.SetEnvironmentVariable("ASCNET_DB_TOOL_DIR", scratch);
            IMongoDatabase db = AscNet.Common.Common.db.Client.GetDatabase(AscNet.Common.Common.db.DatabaseNamespace.DatabaseName + "_dbtool");
            try
            {
                db.Client.DropDatabase(db.DatabaseNamespace.DatabaseName);
                (string Name, Func<Task> Run)[] steps =
                [
                    (nameof(ValidateDbToolWriteGate), () => ValidateDbToolWriteGate()),
                    (nameof(ValidateDbArchiveRoundTrip), () => ValidateDbArchiveRoundTrip(db, scratch)),
                    (nameof(ValidateDbArchiveRejectsDamage), () => ValidateDbArchiveRejectsDamage(db, scratch)),
                    (nameof(ValidateDbDocumentEditor), () => { ValidateDbDocumentEditor(db); return Task.CompletedTask; }),
                    (nameof(ValidateDbToolRecovery), () => ValidateDbToolRecovery(db, scratch)),
                    (nameof(ValidateDbToolGameCaches), () => ValidateDbToolGameCaches()),
                    (nameof(ValidateDbPlayerEditor), () => ValidateDbPlayerEditor()),
                    (nameof(ValidateDbPlayerBuild), () => ValidateDbPlayerBuild()),
                    (nameof(ValidateDbStagesAndAccounts), () => ValidateDbStagesAndAccounts()),
                    (nameof(ValidateDbToolTree), () => ValidateDbToolTree()),
                    (nameof(ValidateDbToolGrants), () => ValidateDbToolGrants()),
                    (nameof(ValidateDbToolCharacter), () => ValidateDbToolCharacter()),
                    (nameof(ValidateDbToolRecommend), () => ValidateDbToolRecommend()),
                    (nameof(ValidateDbToolBulk), () => ValidateDbToolBulk()),
                    (nameof(ValidateDbToolMore), () => ValidateDbToolMore()),
                    (nameof(ValidateDbToolGear), () => ValidateDbToolGear()),
                    (nameof(ValidateDbToolRest), () => ValidateDbToolRest()),
                    (nameof(ValidateDbToolLighter), () => ValidateDbToolLighter()),
                    (nameof(ValidateDbToolContent), () => ValidateDbToolContent()),
                    (nameof(ValidateDbToolModesA), () => ValidateDbToolModesA()),
                    (nameof(ValidateDbToolModesB), () => ValidateDbToolModesB()),
                    (nameof(ValidateDbToolReview), () => ValidateDbToolReview(scratch)),
                    (nameof(ValidateDbToolConveniences), () => ValidateDbToolConveniences(scratch)),
                    (nameof(ValidateDbToolAuditB), () => ValidateDbToolAuditB()),
                    (nameof(ValidateDbToolHttp), () => ValidateDbToolHttp(scratch)),
                ];
                // "--dbtool-only=2/3" runs the second of three shares of the steps, so CI can run the shares side by side.
                // No step uses what an earlier one left behind.
                int share = 1, shares = 1;
                if (part is not null)
                {
                    string[] numbers = part.Split('/');
                    share = int.Parse(numbers[0]);
                    shares = int.Parse(numbers[1]);
                    if (share < 1 || share > shares) throw new ArgumentException($"Invalid share {part}");
                }
                for (int i = share - 1; i < steps.Length; i += shares)
                {
                    var time = System.Diagnostics.Stopwatch.StartNew();
                    steps[i].Run().GetAwaiter().GetResult();
                    Console.WriteLine($"[step] {steps[i].Name} {time.Elapsed.TotalSeconds:0.0}s");
                }
                Console.WriteLine("Database tool checks passed.");
            }
            finally
            {
                db.Client.DropDatabase(db.DatabaseNamespace.DatabaseName);
                Environment.SetEnvironmentVariable("ASCNET_DB_TOOL_DIR", previousToolDir);
                try { Directory.Delete(scratch, recursive: true); } catch (IOException) { }
            }
        }

        private static readonly string[] DbToolSampleCollections = ["accounts", "players", "inventory"];

        private static void SeedDbToolSample(IMongoDatabase db, string tag)
        {
            db.GetCollection<BsonDocument>("accounts").InsertMany(new[]
            {
                new BsonDocument { { "_id", ObjectId.GenerateNewId() }, { "uid", 1000001L }, { "username", "alice-" + tag } },
                new BsonDocument { { "_id", ObjectId.GenerateNewId() }, { "uid", 1000002L }, { "username", "bob-" + tag } },
            });
            db.GetCollection<BsonDocument>("players").InsertOne(new BsonDocument
            {
                { "_id", ObjectId.GenerateNewId() },
                { "player_data", new BsonDocument { { "_id", 1000001L }, { "Name", "アリス" + tag }, { "Level", 42L } } },
                { "small", 7 }, { "big", 5L }, { "ratio", 0.5 }, { "money", new BsonDecimal128(12.34m) },
                { "when", new BsonDateTime(new DateTime(2026, 12, 18, 1, 2, 3, DateTimeKind.Utc)) },
                { "blob", new BsonBinaryData(new byte[] { 0, 1, 2, 255 }) },
                { "list", new BsonArray { 1L, 2L, 3L } },
                { "nested", new BsonDocument("deep", new BsonDocument("value", 9)) },
            });
            db.GetCollection<BsonDocument>("inventory").InsertMany(Enumerable.Range(0, 1500).Select(i => new BsonDocument
            {
                { "_id", i }, { "uid", 1000001L }, { "Id", i }, { "Count", (long)i * 3 }, { "tag", tag },
            }));
            db.GetCollection<BsonDocument>("inventory").Indexes.CreateOne(new CreateIndexModel<BsonDocument>(
                new BsonDocument("uid", 1), new CreateIndexOptions { Name = "uid_1", Unique = false }));
        }

        private static Dictionary<string, List<byte[]>> DbToolSnapshot(IMongoDatabase db)
        {
            Dictionary<string, List<byte[]>> snapshot = new();
            foreach (string name in DatabaseArchive.TransferableCollectionsAsync(db).GetAwaiter().GetResult())
                snapshot[name] = db.GetCollection<BsonDocument>(name).Find(new BsonDocument()).Sort(new BsonDocument("_id", 1)).ToList()
                    .Select(d => d.ToBson()).ToList();
            return snapshot;
        }

        private static void AssertSameSnapshot(Dictionary<string, List<byte[]>> expected, Dictionary<string, List<byte[]>> actual, string name)
        {
            AssertEqual(string.Join(",", expected.Keys.OrderBy(k => k, StringComparer.Ordinal)),
                string.Join(",", actual.Keys.OrderBy(k => k, StringComparer.Ordinal)), name + ": collections");
            foreach ((string collection, List<byte[]> docs) in expected)
            {
                AssertEqual(docs.Count, actual[collection].Count, $"{name}: {collection} count");
                for (int i = 0; i < docs.Count; i++)
                    AssertEqual(true, docs[i].AsSpan().SequenceEqual(actual[collection][i]), $"{name}: {collection}[{i}] bytes");
            }
        }

        private static async Task ValidateDbArchiveRoundTrip(IMongoDatabase db, string scratch)
        {
            SeedDbToolSample(db, "a");
            db.GetCollection<BsonDocument>(DocumentEditor.HistoryCollection).InsertOne(new BsonDocument("_id", "local-history"));
            Dictionary<string, List<byte[]>> original = DbToolSnapshot(db);

            string first = Path.Combine(scratch, "first.ildb");
            string second = Path.Combine(scratch, "second.ildb");
            ArchiveManifest manifest = await DatabaseArchive.ExportToFileAsync(db, first);
            ArchiveManifest again = await DatabaseArchive.ExportToFileAsync(db, second);
            AssertEqual(string.Join(",", DbToolSampleCollections.OrderBy(c => c, StringComparer.Ordinal)),
                string.Join(",", manifest.Collections.Select(c => c.Name)), "export names the save's collections, not local tooling");
            AssertEqual(1503L, manifest.DocumentCount, "export counts every document");
            AssertEqual(string.Join(",", manifest.Collections.Select(c => c.Sha256)), string.Join(",", again.Collections.Select(c => c.Sha256)),
                "two exports of the same data hash the same");
            AssertEqual(1, manifest.Collections.Single(c => c.Name == "inventory").Indexes.Count, "export keeps the secondary index");
            AssertEqual(1503L, DatabaseArchive.Verify(first).DocumentCount, "verify reads the export");

            // Change the save in every way an import has to undo.
            db.GetCollection<BsonDocument>("players").UpdateMany(new BsonDocument(), new BsonDocument("$set", new BsonDocument("big", 99L)));
            db.GetCollection<BsonDocument>("inventory").DeleteMany(new BsonDocument("_id", new BsonDocument("$lt", 700)));
            db.GetCollection<BsonDocument>("accounts").InsertOne(new BsonDocument("uid", 1000003L));
            db.GetCollection<BsonDocument>("stray_collection").InsertOne(new BsonDocument("x", 1));
            Dictionary<string, List<byte[]>> changed = DbToolSnapshot(db);

            string backups = Path.Combine(scratch, "backups");
            ImportResult result = await DatabaseArchive.ImportAsync(db, first, backups);
            AssertSameSnapshot(original, DbToolSnapshot(db), "import restores the archive exactly");
            AssertEqual("stray_collection", string.Join(",", result.DroppedCollections), "import drops collections the archive does not have");
            AssertEqual(1L, db.GetCollection<BsonDocument>(DocumentEditor.HistoryCollection).CountDocuments(new BsonDocument()),
                "import keeps this machine's tooling collections");
            List<string> indexNames = db.GetCollection<BsonDocument>("inventory").Indexes.List().ToList().Select(i => i["name"].AsString).ToList();
            AssertEqual(true, indexNames.Contains("uid_1"), "import recreates the secondary index");
            List<string> leftovers = db.ListCollectionNames().ToList().Where(n => n.StartsWith(DatabaseArchive.StagingPrefix, StringComparison.Ordinal)).ToList();
            AssertEqual(0, leftovers.Count, "import leaves no staging collections");

            AssertEqual(true, result.BackupPath is not null && File.Exists(result.BackupPath), "import backs the old data up first");
            List<BackupInfo> listed = DatabaseBackups.List(backups);
            AssertEqual(1, listed.Count, "the backup is listed");
            AssertEqual("before-import", listed[0].Reason, "the backup says why it was made");
            await DatabaseArchive.ImportAsync(db, result.BackupPath!, null);
            AssertSameSnapshot(changed, DbToolSnapshot(db), "the automatic backup undoes the import");

            // Empty collections survive the trip too.
            db.GetCollection<BsonDocument>("stray_collection").DeleteMany(new BsonDocument());
            string withEmpty = Path.Combine(scratch, "empty.ildb");
            await DatabaseArchive.ExportToFileAsync(db, withEmpty);
            db.DropCollection("stray_collection");
            await DatabaseArchive.ImportAsync(db, withEmpty, null);
            AssertEqual(true, db.ListCollectionNames().ToList().Contains("stray_collection"), "an empty collection is imported");

            db.Client.DropDatabase(db.DatabaseNamespace.DatabaseName);
        }

        private static async Task ValidateDbArchiveRejectsDamage(IMongoDatabase db, string scratch)
        {
            SeedDbToolSample(db, "b");
            string good = Path.Combine(scratch, "good.ildb");
            await DatabaseArchive.ExportToFileAsync(db, good);
            Dictionary<string, List<byte[]>> before = DbToolSnapshot(db);

            void Expect(string path, string name)
            {
                bool threw = false;
                try
                {
                    DatabaseArchive.ImportAsync(db, path, Path.Combine(scratch, "unused-backups")).GetAwaiter().GetResult();
                }
                catch (ArchiveException)
                {
                    threw = true;
                }
                AssertEqual(true, threw, name + " is refused");
                AssertSameSnapshot(before, DbToolSnapshot(db), name + " leaves the database alone");
                AssertEqual(false, Directory.Exists(Path.Combine(scratch, "unused-backups")), name + " is refused before any backup");
            }

            string notZip = Path.Combine(scratch, "not.ildb");
            File.WriteAllText(notZip, "hello");
            Expect(notZip, "a file that is not a zip");

            string tampered = Path.Combine(scratch, "tampered.ildb");
            RewriteArchive(good, tampered, (name, data) =>
            {
                if (name == "collections/players.bson")
                    data[^2] ^= 0x01;
                return data;
            });
            Expect(tampered, "a changed byte");

            string badName = Path.Combine(scratch, "badname.ildb");
            RewriteArchive(good, badName, (name, data) => name == DatabaseArchive.ManifestEntry
                ? Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(data).Replace("\"accounts\"", "\"system.users\""))
                : data);
            Expect(badName, "a manifest naming a system collection");

            string newer = Path.Combine(scratch, "newer.ildb");
            RewriteArchive(good, newer, (name, data) => name == DatabaseArchive.ManifestEntry
                ? Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(data).Replace("\"version\": 1", "\"version\": 99"))
                : data);
            Expect(newer, "a newer format");

            // Hashes that match but data the database refuses: staging fails and nothing is swapped in.
            IMongoDatabase other = db.Client.GetDatabase(db.DatabaseNamespace.DatabaseName + "_dup");
            try
            {
                other.GetCollection<BsonDocument>("accounts").InsertMany(new[] { new BsonDocument("_id", 1), new BsonDocument("_id", 2) });
                string dupSource = Path.Combine(scratch, "dup-source.ildb");
                await DatabaseArchive.ExportToFileAsync(other, dupSource);
                byte[] one = new BsonDocument("_id", 1).ToBson();
                string duplicate = Path.Combine(scratch, "dup.ildb");
                RewriteArchive(dupSource, duplicate, (name, data) => name == "collections/accounts.bson" ? one.Concat(one).ToArray() : data, fixManifest: true);
                bool threw = false;
                try
                {
                    await DatabaseArchive.ImportAsync(db, duplicate, null);
                }
                catch (MongoException)
                {
                    threw = true;
                }
                AssertEqual(true, threw, "duplicate ids fail while staging");
                AssertSameSnapshot(before, DbToolSnapshot(db), "a staging failure leaves the database alone");
                AssertEqual(0, db.ListCollectionNames().ToList().Count(n => n.StartsWith(DatabaseArchive.StagingPrefix, StringComparison.Ordinal)),
                    "a staging failure cleans up");
            }
            finally
            {
                db.Client.DropDatabase(other.DatabaseNamespace.DatabaseName);
            }
            db.Client.DropDatabase(db.DatabaseNamespace.DatabaseName);
        }

        private static void RewriteArchive(string source, string target, Func<string, byte[], byte[]> change, bool fixManifest = false)
        {
            Dictionary<string, byte[]> entries = new();
            using (ZipArchive input = ZipFile.OpenRead(source))
                foreach (ZipArchiveEntry entry in input.Entries)
                {
                    using MemoryStream copy = new();
                    using (Stream s = entry.Open())
                        s.CopyTo(copy);
                    entries[entry.FullName] = change(entry.FullName, copy.ToArray());
                }
            if (fixManifest)
            {
                JsonNode manifest = JsonNode.Parse(entries[DatabaseArchive.ManifestEntry])!;
                foreach (JsonNode? collection in manifest["collections"]!.AsArray())
                {
                    byte[] data = entries["collections/" + collection!["name"]!.GetValue<string>() + ".bson"];
                    collection["bytes"] = data.Length;
                    collection["sha256"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)).ToLowerInvariant();
                    int count = 0;
                    for (int at = 0; at < data.Length; at += BitConverter.ToInt32(data, at))
                        count++;
                    collection["count"] = count;
                }
                entries[DatabaseArchive.ManifestEntry] = Encoding.UTF8.GetBytes(manifest.ToJsonString());
            }
            using ZipArchive output = ZipFile.Open(target, ZipArchiveMode.Create);
            foreach ((string name, byte[] data) in entries)
            {
                using Stream s = output.CreateEntry(name).Open();
                s.Write(data);
            }
        }

        private static void ValidateDbDocumentEditor(IMongoDatabase db)
        {
            SeedDbToolSample(db, "c");
            BsonDocument player = db.GetCollection<BsonDocument>("players").Find(new BsonDocument()).First();
            string json = DocumentEditor.ToJson(player, indent: true);
            AssertEqual(true, json.Contains("\"big\" : 5,") || json.Contains("\"big\" : 5\n"), "relaxed JSON shows an Int64 as a plain number");

            BsonDocument edited = DocumentEditor.ParseDocument(json.Replace("\"big\" : 5", "\"big\" : 6").Replace("\"small\" : 7", "\"small\" : 8"));
            BsonDocument saved = DocumentEditor.Save(db, "players", player["_id"], edited);
            BsonDocument stored = db.GetCollection<BsonDocument>("players").Find(new BsonDocument("_id", player["_id"])).First();
            AssertEqual(BsonType.Int64, stored["big"].BsonType, "an edited Int64 stays Int64");
            AssertEqual(6L, stored["big"].AsInt64, "the edit is saved");
            AssertEqual(BsonType.Int32, stored["small"].BsonType, "an edited Int32 stays Int32");
            AssertEqual(BsonType.Int64, stored["player_data"]["Level"].BsonType, "nested Int64 fields keep their type");
            AssertEqual(BsonType.Int64, stored["list"][2].BsonType, "array items keep their type");
            AssertEqual(BsonType.Decimal128, stored["money"].BsonType, "Decimal128 keeps its type");
            AssertEqual(BsonType.DateTime, stored["when"].BsonType, "dates keep their type");
            AssertEqual(BsonType.Binary, stored["blob"].BsonType, "binary keeps its type");
            AssertEqual(true, stored.Equals(saved), "Save returns what was stored");

            BsonValue widened = DocumentEditor.PreserveTypes(new BsonInt32(1), new BsonInt64(5_000_000_000));
            AssertEqual(BsonType.Int64, widened.BsonType, "a number too big for Int32 is not truncated");
            AssertEqual(BsonType.String, DocumentEditor.PreserveTypes(new BsonInt32(1), new BsonString("x")).BsonType,
                "a value changed to another kind keeps the new kind");

            bool rejected = false;
            try
            {
                BsonDocument moved = stored.DeepClone().AsBsonDocument;
                moved["_id"] = ObjectId.GenerateNewId();
                DocumentEditor.Save(db, "players", player["_id"], moved);
            }
            catch (EditRejected ex) when (ex.Code == "id-changed")
            {
                rejected = true;
            }
            AssertEqual(true, rejected, "an edit cannot change _id");

            foreach (string forbidden in new[] { "system.users", "dbtool_access", "__import_players", "../x" })
            {
                bool refused = false;
                try
                {
                    DocumentEditor.Get(db, forbidden, 1);
                }
                catch (EditRejected)
                {
                    refused = true;
                }
                AssertEqual(true, refused, $"'{forbidden}' is not editable");
            }

            BsonDocument added = DocumentEditor.Save(db, "accounts", null, DocumentEditor.ParseDocument("{\"uid\": 1000009, \"username\": \"new\"}"));
            AssertEqual(BsonType.ObjectId, added["_id"].BsonType, "a new document gets an ObjectId");
            DocumentEditor.Delete(db, "inventory", 5);
            AssertEqual(0L, db.GetCollection<BsonDocument>("inventory").CountDocuments(new BsonDocument("_id", 5)), "delete removes the document");

            List<BsonDocument> history = DocumentEditor.History(db);
            AssertEqual("delete,insert,update", string.Join(",", history.Select(h => h["action"].AsString)), "each write is journaled, newest first");
            AssertEqual(false, history.Any(h => h.Contains("before") || h.Contains("after")), "the list is read without the documents kept for undo");

            DocumentEditor.Undo(db, history[0]["_id"].AsObjectId);
            AssertEqual(1L, db.GetCollection<BsonDocument>("inventory").CountDocuments(new BsonDocument("_id", 5)), "undo puts a deleted document back");
            DocumentEditor.Undo(db, history[1]["_id"].AsObjectId);
            AssertEqual(0L, db.GetCollection<BsonDocument>("accounts").CountDocuments(new BsonDocument("_id", added["_id"])), "undo removes an added document");

            // An undo must not silently throw away a later edit.
            DocumentEditor.Save(db, "players", player["_id"], DocumentEditor.ParseDocument(DocumentEditor.ToJson(stored).Replace("\"big\" : 6", "\"big\" : 7")));
            bool blocked = false;
            try
            {
                DocumentEditor.Undo(db, history[2]["_id"].AsObjectId);
            }
            catch (EditRejected ex) when (ex.Code == "changed-since")
            {
                blocked = true;
            }
            AssertEqual(true, blocked, "undo refuses when the document changed again");
            AssertEqual(7L, db.GetCollection<BsonDocument>("players").Find(new BsonDocument("_id", player["_id"])).First()["big"].AsInt64,
                "the later edit is kept");
            DocumentEditor.Undo(db, DocumentEditor.History(db)[0]["_id"].AsObjectId);
            DocumentEditor.Undo(db, history[2]["_id"].AsObjectId);
            AssertEqual(5L, db.GetCollection<BsonDocument>("players").Find(new BsonDocument("_id", player["_id"])).First()["big"].AsInt64,
                "undoing newest first gets back to the start");
            AssertEqual(BsonType.Int64, db.GetCollection<BsonDocument>("players").Find(new BsonDocument("_id", player["_id"])).First()["big"].BsonType,
                "undo restores the exact original");

            db.Client.DropDatabase(db.DatabaseNamespace.DatabaseName);
        }

        private static async Task ValidateDbToolHttp(string scratch)
        {
            IMongoDatabase db = AscNet.Common.Common.db;
            string collection = "dbtool_http_" + Guid.NewGuid().ToString("N")[..8];
            WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = ["--urls", "http://127.0.0.1:0"] });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            await using WebApplication app = builder.Build();
            app.Use(async (ctx, next) =>
            {
                if (ctx.Request.Headers.ContainsKey("X-Test-NonLoopback"))
                    ctx.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.1");
                await next(ctx);
            });
            DbToolController.Register(app);
            await app.StartAsync();
            try
            {
                string token = DbToolAccess.Start(db, 0);
                AssertEqual(true, File.Exists(Path.Combine(scratch, DbToolAccess.TokenFileName)), "the token file is written for the PC launcher");
                AssertEqual(token, db.GetCollection<BsonDocument>(DbToolAccess.Collection).Find(new BsonDocument("_id", DbToolAccess.RecordId)).First()["token"].AsString,
                    "the token is recorded for the Android launcher");
                using HttpClient anonymous = new() { BaseAddress = new Uri(BoundAddress(app)) };
                using HttpClient client = new() { BaseAddress = new Uri(BoundAddress(app)) };
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

                HttpResponseMessage page = await anonymous.GetAsync("/dbtool/");
                AssertEqual(HttpStatusCode.OK, page.StatusCode, "the page itself loads: " + await page.Content.ReadAsStringAsync());
                // Every file the page names is served, under the page's content security policy.
                string pageHtml = await page.Content.ReadAsStringAsync();
                var named = System.Text.RegularExpressions.Regex.Matches(pageHtml, "(?:src|href)=\"([a-z0-9]+\\.(?:js|css)(?:\\?v=[0-9a-f]+)?)\"").Select(m => m.Groups[1].Value).ToList();
                AssertEqual(2, named.Count, "the page names one script and its style sheet: " + string.Join(", ", named));
                AssertEqual(true, named.All(f => f.Contains("?v=")), "both by version");
                foreach (string file in named)
                {
                    HttpResponseMessage asset = await anonymous.GetAsync("/dbtool/" + file);
                    AssertEqual(HttpStatusCode.OK, asset.StatusCode, file + " loads");
                    AssertEqual(true, asset.Headers.TryGetValues("Content-Security-Policy", out var csp) && csp.First().Contains("script-src 'self'"), file + " carries the policy");
                    AssertEqual(true, asset.Headers.CacheControl?.ToString().Contains("immutable") == true, file + " is kept by the browser: " + asset.Headers.CacheControl);
                }
                await CheckPageCaching(anonymous, pageHtml, page);
                await CheckPageErrorTexts(anonymous);
                await CheckDbToolLocalSession(anonymous, scratch, token);
                AssertEqual(HttpStatusCode.Forbidden, (await anonymous.GetAsync("/dbtool/api/status")).StatusCode, "the API needs the token");
                using (HttpClient wrong = new() { BaseAddress = new Uri(BoundAddress(app)) })
                {
                    wrong.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new string('0', token.Length));
                    AssertEqual(HttpStatusCode.Forbidden, (await wrong.GetAsync("/dbtool/api/status")).StatusCode, "a wrong token is refused");
                }
                using (HttpRequestMessage rebound = new(HttpMethod.Get, "/dbtool/api/status"))
                {
                    rebound.Headers.Host = "attacker.example";
                    rebound.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    AssertEqual(HttpStatusCode.Forbidden, (await client.SendAsync(rebound)).StatusCode, "another host name is refused");
                }
                HttpResponseMessage statusResponse = await client.GetAsync("/dbtool/api/status");
                AssertEqual(HttpStatusCode.OK, statusResponse.StatusCode, "the API answers with the token");
                AssertEqual(false, statusResponse.Headers.Contains("Access-Control-Allow-Origin"), "no CORS header is sent");

                JsonNode saved = await PostJson(client, "/dbtool/api/doc", new JsonObject { ["c"] = collection, ["json"] = "{\"_id\": 1, \"n\": 1}" });
                AssertEqual("1", saved["id"]!.GetValue<string>(), "a document is added over HTTP");
                JsonNode listed = JsonNode.Parse(await client.GetStringAsync($"/dbtool/api/docs?c={collection}&filter={Uri.EscapeDataString("{\"n\":1}")}"))!;
                AssertEqual(1L, listed["total"]!.GetValue<long>(), "the filter finds it");
                HttpResponseMessage js = await client.GetAsync($"/dbtool/api/docs?c={collection}&filter={Uri.EscapeDataString("{\"$where\":\"1\"}")}");
                AssertEqual(HttpStatusCode.BadRequest, js.StatusCode, "server-side JavaScript in a filter is refused");

                HttpResponseMessage export = await client.GetAsync("/dbtool/api/export");
                AssertEqual(HttpStatusCode.OK, export.StatusCode, "export streams an archive");
                string exported = Path.Combine(scratch, "http.ildb");
                await File.WriteAllBytesAsync(exported, await export.Content.ReadAsByteArrayAsync());
                AssertEqual(true, DatabaseArchive.Verify(exported).Collections.Any(c => c.Name == collection), "the streamed archive verifies");

                HttpResponseMessage garbage = await client.PostAsync("/dbtool/api/import", new ByteArrayContent(Encoding.UTF8.GetBytes("nope")));
                AssertEqual(HttpStatusCode.BadRequest, garbage.StatusCode, "a broken upload is refused");
                AssertEqual(false, DbMaintenance.BlocksGame, "a refused upload never closes the game");

                // Importing the export puts the same data back, so the shared test database is unchanged by this step.
                HttpResponseMessage imported = await client.PostAsync("/dbtool/api/import", new ByteArrayContent(await File.ReadAllBytesAsync(exported)));
                AssertEqual(HttpStatusCode.OK, imported.StatusCode, "a valid upload is imported");
                AssertEqual(true, DbMaintenance.RestartRequired && DbMaintenance.BlocksGame, "after an import the game stays closed until restart");
                HttpResponseMessage afterImport = await client.PostAsync("/dbtool/api/doc",
                    new StringContent(new JsonObject { ["c"] = collection, ["json"] = "{\"_id\": 2}" }.ToJsonString(), Encoding.UTF8, "application/json"));
                AssertEqual(HttpStatusCode.Conflict, afterImport.StatusCode, "no more writes until the restart");
                HttpResponseMessage playerAfterImport = await client.PostAsync("/dbtool/api/player/item",
                    new StringContent(new JsonObject { ["uid"] = 1, ["id"] = 1, ["count"] = 1 }.ToJsonString(), Encoding.UTF8, "application/json"));
                AssertEqual(HttpStatusCode.Conflict, playerAfterImport.StatusCode, "the player page cannot write until the restart either");
                AssertEqual(true, (await playerAfterImport.Content.ReadAsStringAsync()).Contains("restart-required"), "and says why");
                HttpResponseMessage buildAfterImport = await client.PostAsync("/dbtool/api/player/character/max",
                    new StringContent(new JsonObject { ["uid"] = 1 }.ToJsonString(), Encoding.UTF8, "application/json"));
                AssertEqual(HttpStatusCode.Conflict, buildAfterImport.StatusCode, "the build-up steps wait for the restart too");
                AssertEqual(1, DatabaseBackups.List(DatabaseBackups.DefaultDirectory).Count(b => b.Reason == "before-import"), "the HTTP import made a backup");
                AssertEqual(0, Server.Instance.Sessions.Count, "no game session was involved");
            }
            finally
            {
                DbToolAccess.Stop(db);
                db.DropCollection(collection);
                await app.StopAsync();
            }
        }

        private static async Task CheckDbToolLocalSession(HttpClient client, string scratch, string token)
        {
            string localOrigin = client.BaseAddress!.GetLeftPart(UriPartial.Authority);
            async Task<HttpResponseMessage> Open(string? origin, bool sessionHeader = true, string? host = null,
                bool nonLoopback = false, bool forwarded = false)
            {
                using HttpRequestMessage request = new(HttpMethod.Post, "/dbtool/session");
                if (origin is not null) request.Headers.Add("Origin", origin);
                if (sessionHeader) request.Headers.Add("X-DbTool-Session", "1");
                if (nonLoopback) request.Headers.Add("X-Test-NonLoopback", "1");
                if (forwarded) request.Headers.Add("X-Forwarded-For", "192.0.2.1");
                request.Headers.Host = host;
                return await client.SendAsync(request);
            }

            using HttpResponseMessage accepted = await Open(localOrigin);
            AssertEqual(HttpStatusCode.OK, accepted.StatusCode, "a direct same-origin local POST signs in automatically");
            AssertEqual(true, accepted.Headers.CacheControl?.NoStore == true, "the local token response is not cached");
            AssertEqual(false, accepted.Headers.Contains("Access-Control-Allow-Origin"), "the local token response has no CORS header");
            AssertEqual(true, JsonNode.Parse(await accepted.Content.ReadAsStringAsync())?["token"]?.GetValue<string>() == token,
                "the local session hands off the current server token");

            async Task CheckRefused(Task<HttpResponseMessage> response, string reason, HttpStatusCode expected = HttpStatusCode.Forbidden)
            {
                using HttpResponseMessage refused = await response;
                AssertEqual(expected, refused.StatusCode, reason);
                AssertEqual("", await refused.Content.ReadAsStringAsync(), "refusal has no response body");
            }
            await CheckRefused(Open(null), "a missing Origin is refused");
            await CheckRefused(Open(localOrigin, sessionHeader: false), "a missing session header is refused");
            await CheckRefused(Open("https://127.0.0.1"), "a different origin is refused even on the same host");
            await CheckRefused(Open("http://other.example", host: "other.example"), "a different Host is refused");
            await CheckRefused(Open(localOrigin, nonLoopback: true), "a non-loopback peer is refused even with local headers");
            await CheckRefused(Open(localOrigin, forwarded: true), "a forwarded connection is refused");

            string? publicMode = Environment.GetEnvironmentVariable(PublicHostingPolicy.PublicModeEnv);
            try
            {
                Environment.SetEnvironmentVariable(PublicHostingPolicy.PublicModeEnv, "1");
                await CheckRefused(Open(localOrigin), "public mode hides the local session endpoint", HttpStatusCode.NotFound);
            }
            finally
            {
                Environment.SetEnvironmentVariable(PublicHostingPolicy.PublicModeEnv, publicMode);
            }

            string path = Path.Combine(scratch, DbToolAccess.TokenFileName);
            byte[] original = await File.ReadAllBytesAsync(path);
            try
            {
                File.Delete(path);
                await CheckRefused(Open(localOrigin), "a missing token file leaves manual sign-in available");
                await File.WriteAllTextAsync(path, $"{(token[0] == '0' ? '1' : '0')}{token[1..]}\n0\n");
                await CheckRefused(Open(localOrigin), "a stale token file is refused");
            }
            finally
            {
                await File.WriteAllBytesAsync(path, original);
            }
        }

        /// <summary>The player page: names from the tables, one player's data, and edits through the server's own helpers.</summary>
        private static async Task ValidateDbPlayerEditor()
        {
            IMongoDatabase db = AscNet.Common.Common.db;
            long uid = 1_900_000_000 + Random.Shared.Next(1, 1_000_000);
            AscNet.Common.Database.Player player = CreateDrawCompatibilityPlayer(uid);
            AscNet.Common.Database.Character character = CreateDrawCompatibilityCharacter(uid);
            AscNet.Common.Database.Inventory inventory = CreateDrawCompatibilityInventory(uid, [new AscNet.Common.MsgPack.Item { Id = AscNet.Common.Database.Inventory.Coin, Count = 100 }]);
            await using DbToolProbe t = await DbToolProbe.Start(uid, "dbtool-player", player, character, inventory);
            {
                HttpClient client = t.Client;
                Task<JsonNode> Get(string path) => t.Get(path);
                Task<(HttpStatusCode Status, JsonNode Body)> Post(string path, JsonObject body) => t.Post(path, body);
                Task Refused(string path, JsonObject body, string code, string name) => t.Refused(path, body, HttpStatusCode.BadRequest, code, name);
                Task Ok(string path, JsonObject body, string name) => t.Ok(path, body, name);
                BsonDocument Raw(string collection) => db.GetCollection<BsonDocument>(collection)
                    .Find(collection == "players" ? new BsonDocument("player_data._id", uid) : new BsonDocument("uid", uid)).First();
                BsonArray Stacks() => Raw("inventory")["items"].AsBsonArray;

                // Names for ids come from the game's tables.
                JsonArray items = (await Get("/dbtool/api/catalog?kind=item"))["items"]!.AsArray();
                JsonNode coin = items.First(x => x!["id"]!.GetValue<int>() == AscNet.Common.Database.Inventory.Coin)!;
                AssertEqual(true, coin["name"]!.GetValue<string>().Length > 0 && !coin["name"]!.GetValue<string>().StartsWith('#'), "items are listed by name");
                AssertEqual(true, items.Count > 100, "the whole item table is listed");
                JsonArray characters = (await Get("/dbtool/api/catalog?kind=character"))["items"]!.AsArray();
                JsonArray equips = (await Get("/dbtool/api/catalog?kind=equip"))["items"]!.AsArray();
                AssertEqual(true, characters.Count > 10 && equips.Count > 10 && (await Get("/dbtool/api/catalog?kind=fashion"))["items"]!.AsArray().Count > 10,
                    "characters, equipment and fashions are listed");
                AssertEqual(HttpStatusCode.BadRequest, (await client.GetAsync("/dbtool/api/catalog?kind=nope")).StatusCode, "an unknown list is refused");

                // One player's page.
                JsonNode page = (await Get($"/dbtool/api/player?uid={uid}"))["player"]!;
                AssertEqual(80L, page["profile"]!["level"]!.GetValue<long>(), "the profile shows the level");
                AssertEqual(true, page["profile"]!["maxLevel"]!.GetValue<long>() >= 80, "and the highest level the game has");
                AssertEqual(100L, page["currencies"]!.AsArray().First(x => x!["id"]!.GetValue<int>() == AscNet.Common.Database.Inventory.Coin)!["count"]!.GetValue<long>(),
                    "currencies show the balance");
                int[] descriptionIds = [AscNet.Common.Database.Inventory.Coin, AscNet.Common.Database.Inventory.ActionPoint];
                var descriptionRows = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.item.ItemTable>()
                    .Where(row => descriptionIds.Contains(row.Id)).GroupBy(row => row.Id).ToDictionary(g => g.Key, g => g.First());
                foreach (int id in descriptionIds)
                {
                    JsonNode currency = page["currencies"]!.AsArray().First(x => x!["id"]!.GetValue<int>() == id)!;
                    AssertEqual(descriptionRows[id].Description, currency["description"]?.GetValue<string>(), $"currency {id} uses its Item description");
                    AssertEqual(AscNet.Common.Database.Inventory.GetMaxCount(descriptionRows[id]), currency["max"]!.GetValue<long>(), $"currency {id} shows its effective cap");
                }
                AssertEqual(coin["name"]!.GetValue<string>(), page["items"]![0]!["name"]!.GetValue<string>(), "bag items carry their names");
                long missingUid = uid + 1;
                var players = db.GetCollection<BsonDocument>("players");
                while (players.Find(new BsonDocument("player_data._id", missingUid)).Any()) missingUid++;
                AssertEqual(HttpStatusCode.BadRequest, (await client.GetAsync($"/dbtool/api/player?uid={missingUid}")).StatusCode,
                    "an unknown player is refused");

                // Profile.
                await Ok("/dbtool/api/player/profile", new JsonObject { ["name"] = "  テスト  ", ["level"] = 10, ["sign"] = "hi" }, "the profile is changed");
                BsonDocument data = Raw("players")["player_data"].AsBsonDocument;
                AssertEqual("テスト", data["Name"].AsString, "the name is trimmed and saved");
                AssertEqual(BsonType.Int64, data["Level"].BsonType, "the level keeps the type the server reads");
                AssertEqual(10L, data["Level"].AsInt64, "the level is saved");
                await Refused("/dbtool/api/player/profile", new JsonObject { ["name"] = new string('x', 33) }, "bad-name", "a long name is refused");
                await Refused("/dbtool/api/player/profile", new JsonObject { ["level"] = 0 }, "bad-level", "level 0 is refused");
                await Refused("/dbtool/api/player/profile", new JsonObject { ["level"] = "ten" }, "bad-number", "a level that is not a number is refused");
                await Refused("/dbtool/api/player/profile", new JsonObject(), "missing", "an empty change is refused");

                // Items, through Inventory.Do and its limits.
                (HttpStatusCode _, JsonNode set) = await Post("/dbtool/api/player/item", new JsonObject { ["id"] = AscNet.Common.Database.Inventory.Coin, ["count"] = 5000 });
                AssertEqual(5000L, set["result"]!["count"]!.GetValue<long>(), "an item count is set");
                long coinMax = coin["max"]!.GetValue<long>();
                (HttpStatusCode _, JsonNode clamped) = await Post("/dbtool/api/player/item", new JsonObject { ["id"] = AscNet.Common.Database.Inventory.Coin, ["count"] = int.MaxValue });
                AssertEqual(coinMax, clamped["result"]!["count"]!.GetValue<long>(), "a count over the game's limit is kept at the limit");
                await Ok("/dbtool/api/player/item", new JsonObject { ["id"] = AscNet.Common.Database.Inventory.Coin, ["count"] = 10 }, "a count is lowered");
                AssertEqual(10L, Stacks().First(x => x["_id"].ToInt32() == AscNet.Common.Database.Inventory.Coin)["Count"].ToInt64(), "the bag holds the new count");
                AssertEqual(0, Raw("inventory").GetValue("spent_totals", new BsonDocument()).AsBsonDocument.ElementCount,
                    "lowering a count in the tool is not counted as spending");
                await Refused("/dbtool/api/player/item", new JsonObject { ["id"] = 999_999_999, ["count"] = 1 }, "bad-item", "an unknown item is refused");
                await Refused("/dbtool/api/player/item", new JsonObject { ["id"] = AscNet.Common.Database.Inventory.Coin, ["count"] = -1 }, "bad-count", "a negative count is refused");
                JsonNode? coating = items.FirstOrDefault(x => x!["coating"]!.GetValue<bool>());
                if (coating is not null)
                    await Refused("/dbtool/api/player/item", new JsonObject { ["id"] = coating["id"]!.GetValue<int>(), ["count"] = 0 }, "coating-item", "a weapon coating has no bag count to set");
                int material = items.Select(x => x!).First(x => x["id"]!.GetValue<int>() > 100 && !x["coating"]!.GetValue<bool>()
                    && AscNet.Common.Database.Inventory.IsValidClientItemId(x["id"]!.GetValue<int>()))["id"]!.GetValue<int>();
                await Ok("/dbtool/api/player/item", new JsonObject { ["id"] = material, ["count"] = 3 }, "a new item is added");
                var materialRow = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.item.ItemTable>().First(row => row.Id == material);
                JsonNode updated = (await Get($"/dbtool/api/player?uid={uid}&equips=0"))["player"]!;
                JsonNode ownedItem = updated["items"]!.AsArray().First(x => x!["id"]!.GetValue<int>() == material)!;
                AssertEqual(materialRow.Description, ownedItem["description"]?.GetValue<string>(), "bag items use their Item descriptions");
                await Ok("/dbtool/api/player/item/remove", new JsonObject { ["id"] = material }, "an item is removed");
                AssertEqual(false, Stacks().Any(x => x["_id"].ToInt32() == material), "the removed item is gone from the bag");
                await Refused("/dbtool/api/player/item/remove", new JsonObject { ["id"] = material }, "not-owned", "removing it twice is refused");

                // Characters, through Character.AddCharacter.
                int characterId = characters[0]!["id"]!.GetValue<int>();
                await Ok("/dbtool/api/player/character", new JsonObject { ["id"] = characterId }, "a character is added");
                BsonDocument owned = Raw("characters");
                AssertEqual(true, owned["characters"].AsBsonArray.Any(x => x["_id"].ToInt64() == characterId), "the character is in the player's list");
                AssertEqual(true, owned["characters"].AsBsonArray.First(x => x["_id"].ToInt64() == characterId)["SkillList"].AsBsonArray.Count > 0,
                    "the server's helper gave it its skills");
                await Refused("/dbtool/api/player/character", new JsonObject { ["id"] = characterId }, "already-owned", "the same character twice is refused");
                await Refused("/dbtool/api/player/character", new JsonObject { ["id"] = 1 }, "bad-character", "an unknown character is refused");
                JsonNode ownedView = (await Get($"/dbtool/api/player?uid={uid}"))["player"]!["characters"]![0]!;
                var gradeRows = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.character.grade.CharacterGradeTable>();
                int originalGrade = ownedView["grade"]!.GetValue<int>();
                AssertEqual(gradeRows.FirstOrDefault(x => x.CharacterId == characterId && x.Grade == originalGrade)?.GradeName,
                    ownedView["gradeName"]?.GetValue<string>(), "the character list labels the current promotion");
                var nextGrade = gradeRows.First(x => x.CharacterId == characterId && x.Grade != originalGrade);
                var characterFilter = new BsonDocument { ["uid"] = uid, ["characters._id"] = characterId };
                var characterCollection = db.GetCollection<BsonDocument>("characters");
                characterCollection.UpdateOne(characterFilter, new BsonDocument("$set", new BsonDocument
                    { ["characters.$.Star"] = 6L, ["characters.$.Grade"] = (long)nextGrade.Grade }));
                JsonNode progressed = (await Get($"/dbtool/api/player?uid={uid}&equips=0"))["player"]!["characters"]![0]!;
                AssertEqual(6, progressed["star"]!.GetValue<int>(), "the character list shows the stored evolution star");
                AssertEqual(nextGrade.GradeName, progressed["gradeName"]?.GetValue<string>(), "the promotion label follows the stored grade");
                characterCollection.UpdateOne(characterFilter, new BsonDocument("$set", new BsonDocument
                    { ["characters.$.Star"] = (long)ownedView["star"]!.GetValue<int>(), ["characters.$.Grade"] = (long)originalGrade }));
                int maxLevel = ownedView["maxLevel"]!.GetValue<int>();
                await Ok("/dbtool/api/player/character/set", new JsonObject { ["id"] = characterId, ["level"] = maxLevel }, "the level is raised to the cap");
                AssertEqual((long)maxLevel, Raw("characters")["characters"].AsBsonArray.First(x => x["_id"].ToInt64() == characterId)["Level"].ToInt64(), "the level is saved");
                await Refused("/dbtool/api/player/character/set", new JsonObject { ["id"] = characterId, ["level"] = maxLevel + 1 }, "bad-level", "a level over the cap is refused");
                await Refused("/dbtool/api/player/character/set", new JsonObject { ["id"] = characterId, ["grade"] = 999 }, "bad-grade", "a grade the tables lack is refused");

                // Equipment, through Character.AddEquip.
                int template = equips[0]!["id"]!.GetValue<int>();
                (HttpStatusCode addedStatus, JsonNode added) = await Post("/dbtool/api/player/equip", new JsonObject { ["id"] = template });
                AssertEqual(HttpStatusCode.OK, addedStatus, "equipment is added: " + added.ToJsonString());
                uint equipId = added["result"]!["equipId"]!.GetValue<uint>();
                JsonNode equipView = (await Get($"/dbtool/api/player?uid={uid}"))["player"]!["equips"]!.AsArray().First(x => x!["id"]!.GetValue<uint>() == equipId)!;
                int equipMax = equipView["maxLevel"]!.GetValue<int>();
                await Ok("/dbtool/api/player/equip/set", new JsonObject { ["equipId"] = equipId, ["level"] = equipMax }, "the equipment level is set");
                await Refused("/dbtool/api/player/equip/set", new JsonObject { ["equipId"] = equipId, ["level"] = equipMax + 1 }, "bad-level", "a level over the cap is refused");
                await Refused("/dbtool/api/player/equip/set", new JsonObject { ["equipId"] = equipId, ["breakthrough"] = 99 }, "bad-breakthrough", "an unknown breakthrough is refused");
                BsonDocument? worn = Raw("characters")["equips"].AsBsonArray.Select(x => x.AsBsonDocument).FirstOrDefault(x => x["CharacterId"].ToInt64() != 0);
                if (worn is not null)
                    await Refused("/dbtool/api/player/equip/remove", new JsonObject { ["equipId"] = worn["_id"].ToInt64() }, "equipped", "worn equipment is not removed");
                await Ok("/dbtool/api/player/equip/remove", new JsonObject { ["equipId"] = equipId }, "spare equipment is removed");
                AssertEqual(false, Raw("characters")["equips"].AsBsonArray.Any(x => x["_id"].ToInt64() == equipId), "the equipment is gone");

                // Every change is in the history and can be undone, newest first.
                JsonArray history = (await Get("/dbtool/api/history"))["items"]!.AsArray();
                AssertEqual(true, history[0]!["note"]!.GetValue<string>().Contains("removed"), "the history says what changed");
                // The player's own history (the hub's "recent changes") is the same entries, filtered on the server.
                JsonArray mine = (await Get($"/dbtool/api/history?uid={uid}"))["items"]!.AsArray();
                AssertEqual(history[0]!["id"]!.GetValue<string>(), mine[0]!["id"]!.GetValue<string>(), "the player's newest change heads their history");
                HashSet<string> ownDocs = (await Get($"/dbtool/api/tree/documents?uid={uid}"))["items"]!.AsArray().Select(d => d!["collection"]!.GetValue<string>() + "\n" + d!["id"]!.GetValue<string>()).ToHashSet();
                AssertEqual(true, mine.All(h => h!["note"]?.GetValue<string>().StartsWith($"player {uid}:") == true
                    || ownDocs.Contains(h!["collection"]!.GetValue<string>() + "\n" + h!["docId"]!.GetValue<string>())), "only entries about the player");
                AssertEqual(history.Count(h => h!["note"]?.GetValue<string>().StartsWith($"player {uid}:") == true
                    || ownDocs.Contains(h!["collection"]!.GetValue<string>() + "\n" + h!["docId"]!.GetValue<string>())), mine.Count, "and all of them");
                AssertEqual(0, (await Get($"/dbtool/api/history?uid={uid + 1}"))["items"]!.AsArray().Count, "another player's history is empty");
                AssertEqual(1, (await Get($"/dbtool/api/history?uid={uid}&limit=1"))["items"]!.AsArray().Count, "a limit is kept");
                await Ok("/dbtool/api/history/undo", new JsonObject { ["id"] = history[0]!["id"]!.GetValue<string>() }, "the removal is undone");
                AssertEqual(true, Raw("characters")["equips"].AsBsonArray.Any(x => x["_id"].ToInt64() == equipId), "the equipment is back");
                JsonArray afterUndo = (await Get($"/dbtool/api/history?uid={uid}&limit=3"))["items"]!.AsArray();
                AssertEqual("undo", afterUndo[0]!["action"]!.GetValue<string>(), "the undo is listed as soon as it is made");
                JsonNode lite = (await Get($"/dbtool/api/player?uid={uid}&equips=0"))["player"]!;
                JsonNode full = (await Get($"/dbtool/api/player?uid={uid}"))["player"]!;
                AssertEqual(0, lite["equips"]!.AsArray().Count, "the light player view leaves the equipment list out");
                AssertEqual(full["equips"]!.AsArray().Count, lite["equipCount"]!.GetValue<int>(), "but counts it");
                AssertEqual(full["equipCount"]!.GetValue<int>(), full["equips"]!.AsArray().Count, "the full view counts the same");
                AssertEqual(full["items"]!.ToJsonString() + full["characters"]!.ToJsonString(), lite["items"]!.ToJsonString() + lite["characters"]!.ToJsonString(),
                    "the rest of the view is the same");
                (HttpStatusCode _, JsonNode another) = await Post("/dbtool/api/player/equip", new JsonObject { ["id"] = template });
                AssertEqual(full["equips"]!.AsArray().Count + 1, (await Get($"/dbtool/api/player?uid={uid}&equips=0"))["player"]!["equipCount"]!.GetValue<int>(),
                    "the count follows a write at once");
                await Ok("/dbtool/api/player/equip/remove", new JsonObject { ["equipId"] = another["result"]!["equipId"]!.GetValue<uint>() }, "it is removed again");
                JsonNode stagesFull = (await Get($"/dbtool/api/player/stages?uid={uid}"))["stages"]!;
                JsonNode stagesShort = (await Get($"/dbtool/api/player/stages?uid={uid}&summary=1"))["stages"]!;
                AssertEqual(stagesFull["hasStages"]!.GetValue<bool>(), stagesShort["hasStages"]!.GetValue<bool>(), "the stage summary says whether there are stages");
                AssertEqual(stagesFull["chapters"]!.AsArray().Sum(c => c!["cleared"]!.GetValue<int>()), stagesShort["chapters"]!.AsArray().Sum(c => c!["cleared"]!.GetValue<int>()),
                    "and counts the same clears");
                AssertEqual(true, stagesShort["chapters"]!.AsArray().All(c => c!["stages"] is null), "without the stage lists");
            }
        }

        private static async Task ValidateDbPlayerBuild()
        {
            IMongoDatabase db = AscNet.Common.Common.db;
            long uid = 1_900_000_000 + Random.Shared.Next(1, 1_000_000);
            AscNet.Common.Database.Player player = CreateDrawCompatibilityPlayer(uid);
            AscNet.Common.Database.Character character = CreateDrawCompatibilityCharacter(uid);
            AscNet.Common.Database.Inventory inventory = CreateDrawCompatibilityInventory(uid, [new AscNet.Common.MsgPack.Item { Id = AscNet.Common.Database.Inventory.Coin, Count = 100 }]);
            await using DbToolProbe t = await DbToolProbe.Start(uid, "dbtool-build", player, character, inventory);
            {
                HttpClient client = t.Client;
                async Task<JsonNode> Page()
                {
                    HttpResponseMessage response = await client.GetAsync($"/dbtool/api/player?uid={uid}");
                    string text = await response.Content.ReadAsStringAsync();
                    AssertEqual(HttpStatusCode.OK, response.StatusCode, "player page: " + text);
                    return JsonNode.Parse(text)!["player"]!;
                }
                async Task<JsonArray> Catalog(string kind) =>
                    JsonNode.Parse(await client.GetStringAsync("/dbtool/api/catalog?kind=" + kind))!["items"]!.AsArray();
                Task<(HttpStatusCode Status, JsonNode Body)> Post(string path, JsonObject body) => t.Post("/player" + path, body);
                async Task<(int Changed, int Documents)> Step(string path, JsonObject body, string name)
                {
                    (HttpStatusCode status, JsonNode answer) = await Post(path, body);
                    AssertEqual(HttpStatusCode.OK, status, name + ": " + answer.ToJsonString());
                    return (answer["result"]!["changed"]!.GetValue<int>(), answer["result"]!["documents"]!.GetValue<int>());
                }
                BsonDocument Raw(string collection) => db.GetCollection<BsonDocument>(collection)
                    .Find(collection == "players" ? new BsonDocument("player_data._id", uid) : new BsonDocument("uid", uid)).First();
                long Count(int itemId) => Raw("inventory")["items"].AsBsonArray.Where(x => x["_id"].ToInt32() == itemId).Sum(x => x["Count"].ToInt64());

                // Every character the player can own, the same way the in-game "/character add all" grants them; a second run adds none.
                JsonArray ownable = await Catalog("character");
                (int addedCharacters, _) = await Step("/character/all", new JsonObject(), "every character is added");
                AssertEqual(true, addedCharacters > 0, "characters were added");
                JsonNode page = await Page();
                HashSet<int> owned = page["characters"]!.AsArray().Select(x => x!["id"]!.GetValue<int>()).ToHashSet();
                AssertEqual(true, ownable.All(x => owned.Contains(x!["id"]!.GetValue<int>())), "every ownable character is owned");
                AssertEqual((0, 0), await Step("/character/all", new JsonObject(), "adding every character again"), "a second run changes nothing");

                // One character to the table maximum.
                JsonNode first = page["characters"]![0]!;
                int firstId = first["id"]!.GetValue<int>();
                await Step("/character/max", new JsonObject { ["id"] = firstId }, "one character is maxed");
                JsonNode maxed = (await Page())["characters"]!.AsArray().First(x => x!["id"]!.GetValue<int>() == firstId)!;
                AssertEqual(maxed["maxLevel"]!.GetValue<int>(), maxed["level"]!.GetValue<int>(), "the level is the table maximum");
                AssertEqual(maxed["qualities"]!.AsArray().Max(x => x!.GetValue<int>()), maxed["quality"]!.GetValue<int>(), "the rank is the highest the tables have");
                AssertEqual(maxed["grades"]!.AsArray().Select(x => x!.GetValue<int>()).DefaultIfEmpty(maxed["grade"]!.GetValue<int>()).Max(),
                    maxed["grade"]!.GetValue<int>(), "the grade is the highest the tables have");
                (HttpStatusCode notOwnedStatus, JsonNode notOwned) = await Post("/character/max", new JsonObject { ["id"] = 1 });
                AssertEqual(HttpStatusCode.BadRequest, notOwnedStatus, "maxing a character the player lacks is refused: " + notOwned.ToJsonString());
                AssertEqual("not-owned", notOwned["error"]!.GetValue<string>(), "and says it is not owned");

                // Every owned character; running it again leaves the documents as they are.
                await Step("/character/max", new JsonObject(), "every character is maxed");
                AssertEqual(true, (await Page())["characters"]!.AsArray().All(x => x!["level"]!.GetValue<int>() == x["maxLevel"]!.GetValue<int>()),
                    "every owned character is at its level cap");
                AssertEqual(0, (await Step("/character/max", new JsonObject(), "maxing every character again")).Documents, "a second run changes nothing");

                // Equipment: one level-1 copy of each missing template, then to the table maximum.
                (int addedEquips, _) = await Step("/equip/all", new JsonObject(), "every equipment is added");
                AssertEqual(true, addedEquips > 0, "equipment was added");
                AssertEqual((0, 0), await Step("/equip/all", new JsonObject(), "adding every equipment again"), "a second run adds nothing");
                JsonNode spare = (await Page())["equips"]!.AsArray().First(x => x!["characterId"]!.GetValue<int>() == 0)!;
                uint spareId = spare["id"]!.GetValue<uint>();
                await Step("/equip/max", new JsonObject { ["equipId"] = spareId }, "one equipment is maxed");
                JsonNode spareMaxed = (await Page())["equips"]!.AsArray().First(x => x!["id"]!.GetValue<uint>() == spareId)!;
                AssertEqual(spareMaxed["breakthroughs"]!.AsArray().Select(x => x!.GetValue<int>()).DefaultIfEmpty(0).Max(),
                    spareMaxed["breakthrough"]!.GetValue<int>(), "the breakthrough is the highest the tables have");
                AssertEqual(spareMaxed["maxLevel"]!.GetValue<int>(), spareMaxed["level"]!.GetValue<int>(), "the level is the cap of that breakthrough");
                await Step("/equip/max", new JsonObject(), "every equipment is maxed");
                AssertEqual(0, (await Step("/equip/max", new JsonObject(), "maxing every equipment again")).Documents, "a second run changes nothing");

                // Items: every bag item up to its bulk target (999 or the game's lower limit); a higher balance is never lowered.
                JsonArray items = await Catalog("item");
                await Step("/item/all", new JsonObject(), "every item is filled");
                long coinMax = items.First(x => x!["id"]!.GetValue<int>() == AscNet.Common.Database.Inventory.Coin)!["max"]!.GetValue<long>();
                AssertEqual(Math.Min(coinMax, AscNet.Common.Database.Inventory.GlobalItemMaxCount), Count(AscNet.Common.Database.Inventory.Coin), "cogs are filled to the bulk target");
                AssertEqual(0, Raw("inventory").GetValue("spent_totals", new BsonDocument()).AsBsonDocument.ElementCount, "filling the bag is not spending");
                (HttpStatusCode _, JsonNode raised) = await Post("/item", new JsonObject { ["id"] = AscNet.Common.Database.Inventory.Coin, ["count"] = 5000 });
                AssertEqual(5000L, raised["result"]!["count"]!.GetValue<long>(), "a balance above the bulk target is set");
                AssertEqual(0, (await Step("/item/all", new JsonObject(), "filling every item again")).Documents, "a second run changes nothing");
                AssertEqual(5000L, Count(AscNet.Common.Database.Inventory.Coin), "and does not lower a higher balance");

                // A weapon coating unlocks its weapon fashion (filled already by "every item", so a coating is already unlocked here).
                JsonNode? coating = items.FirstOrDefault(x => x!["coating"]!.GetValue<bool>());
                if (coating is not null)
                {
                    (HttpStatusCode coatingStatus, JsonNode coatingAnswer) = await Post("/item", new JsonObject { ["id"] = coating["id"]!.GetValue<int>(), ["count"] = 1 });
                    AssertEqual(HttpStatusCode.OK, coatingStatus, "a coating is accepted: " + coatingAnswer.ToJsonString());
                    AssertEqual(true, coatingAnswer["result"]!["coating"]!.GetValue<bool>(), "and handled as a coating");
                    AssertEqual(false, Raw("inventory")["items"].AsBsonArray.Any(x => x["_id"].ToInt32() == coating["id"]!.GetValue<int>()), "the coating is not put in the bag");
                    AssertEqual(true, Raw("characters")["weaponFashions"].AsBsonArray.Count > 0, "weapon fashions were unlocked");
                }

                // A character fashion, as a reward unlocks one; a second unlock changes nothing.
                HashSet<long> ownedFashions = (await Page())["fashions"]!.AsArray().Select(x => x!.GetValue<long>()).ToHashSet();
                int fashionId = (await Catalog("fashion")).Select(x => x!["id"]!.GetValue<int>()).First(id => !ownedFashions.Contains(id));
                AssertEqual(1, (await Step("/fashion", new JsonObject { ["id"] = fashionId }, "a fashion is unlocked")).Changed, "the fashion is new");
                AssertEqual(true, (await Page())["fashions"]!.AsArray().Any(x => x!.GetValue<long>() == fashionId), "the player owns the fashion");
                AssertEqual(0, (await Step("/fashion", new JsonObject { ["id"] = fashionId }, "the same fashion again")).Changed, "a second unlock changes nothing");
                (HttpStatusCode badFashionStatus, JsonNode badFashion) = await Post("/fashion", new JsonObject { ["id"] = 999_999_999 });
                AssertEqual(HttpStatusCode.BadRequest, badFashionStatus, "an unknown fashion is refused");
                AssertEqual("bad-fashion", badFashion["error"]!.GetValue<string>(), "with its own code");

                // The build-up steps are in the history and undo document by document.
                JsonArray history = JsonNode.Parse(await client.GetStringAsync("/dbtool/api/history"))!["items"]!.AsArray();
                JsonNode fashionEntry = history.First(x => x!["note"]!.GetValue<string>().Contains($"fashion {fashionId}"))!;
                AssertEqual(HttpStatusCode.OK, (await client.PostAsync("/dbtool/api/history/undo",
                    new StringContent(new JsonObject { ["id"] = fashionEntry["id"]!.GetValue<string>() }.ToJsonString(), Encoding.UTF8, "application/json"))).StatusCode,
                    "the fashion unlock is undone");
                AssertEqual(false, (await Page())["fashions"]!.AsArray().Any(x => x!.GetValue<long>() == fashionId), "the fashion is gone again");
                AssertEqual(true, history.Any(x => x!["note"]!.GetValue<string>().Contains("max all characters")), "bulk steps are journaled with a note");
            }
        }

        private static async Task<JsonNode> PostJson(HttpClient client, string path, JsonObject body)
        {
            HttpResponseMessage response = await client.PostAsync(path, new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
            string text = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
                throw new InvalidDataException($"{path}: {(int)response.StatusCode} {text}");
            return JsonNode.Parse(text)!;
        }
    }
}
