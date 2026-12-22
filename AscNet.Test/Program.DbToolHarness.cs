using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using AscNet.Common.Database;
using AscNet.Common.Database.Transfer;
using AscNet.Common.MsgPack;
using AscNet.GameServer;
using AscNet.SDKServer.Controllers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AscNet.Test
{
    internal partial class Program
    {
        /// <summary>
        /// One player and the database tool's HTTP API for the area checks: seeds the player's account, player, character and
        /// inventory documents (and optionally the stage document), starts the tool on a free loopback port with a fresh token,
        /// and removes all of it again. The request helpers are the ones every area used to define for itself.
        /// </summary>
        private sealed class DbToolProbe : IAsyncDisposable
        {
            private readonly WebApplication app;
            private readonly ObjectId accountId;
            private readonly List<Action> cleanup = [];

            public IMongoDatabase Db { get; }
            public long Uid { get; }
            public HttpClient Client { get; }

            private DbToolProbe(WebApplication app, IMongoDatabase db, long uid, ObjectId accountId, HttpClient client)
            {
                this.app = app;
                Db = db;
                Uid = uid;
                this.accountId = accountId;
                Client = client;
            }

            /// <summary>Seeds <paramref name="player"/> and friends (the usual draw-test player when null) and starts the tool.</summary>
            public static async Task<DbToolProbe> Start(long uid, string username, Player? player = null, Character? character = null,
                Inventory? inventory = null, bool stage = false, bool seed = true)
            {
                IMongoDatabase db = AscNet.Common.Common.db;
                ObjectId accountId = ObjectId.GenerateNewId();
                if (seed)
                {
                    db.GetCollection<BsonDocument>("accounts").InsertOne(new BsonDocument { { "_id", accountId }, { "uid", uid }, { "username", username } });
                    Player.collection.InsertOne(player ?? CreateDrawCompatibilityPlayer(uid));
                    Character.collection.InsertOne(character ?? CreateDrawCompatibilityCharacter(uid));
                    Inventory.collection.InsertOne(inventory ?? CreateDrawCompatibilityInventory(uid, [new Item { Id = Inventory.Coin, Count = 100 }]));
                    if (stage)
                        Stage.FromUid(uid);
                }
                WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = ["--urls", "http://127.0.0.1:0"] });
                builder.Logging.ClearProviders();
                builder.WebHost.UseUrls("http://127.0.0.1:0");
                WebApplication app = builder.Build();
                DbToolController.Register(app);
                await app.StartAsync();
                string token = DbToolAccess.Start(db, 0);
                HttpClient client = new() { BaseAddress = new Uri(BoundAddress(app)) };
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                return new DbToolProbe(app, db, uid, accountId, client);
            }

            public IEnumerable<RouteEndpoint> Routes => app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>();

            /// <summary>Runs <paramref name="action"/> when the probe is disposed (other players or documents a check created).</summary>
            public void OnDispose(Action action) => cleanup.Add(action);

            private static string ApiPath(string path) => path.StartsWith("/dbtool", StringComparison.Ordinal) ? path : "/dbtool/api" + path;

            /// <summary>GET that must answer 200; the whole answer.</summary>
            public async Task<JsonNode> Get(string path)
            {
                HttpResponseMessage response = await Client.GetAsync(ApiPath(path));
                string text = await response.Content.ReadAsStringAsync();
                AssertEqual(HttpStatusCode.OK, response.StatusCode, path + ": " + text);
                return JsonNode.Parse(text)!;
            }

            /// <summary>Any method; a body gets this player's uid unless it names one.</summary>
            public async Task<(HttpStatusCode Status, JsonNode Body)> Send(HttpMethod method, string path, JsonObject? body = null, bool addUid = true)
            {
                using HttpRequestMessage request = new(method, ApiPath(path));
                if (body is not null)
                {
                    if (addUid)
                        body["uid"] ??= Uid;
                    request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
                }
                HttpResponseMessage response = await Client.SendAsync(request);
                string text = await response.Content.ReadAsStringAsync();
                return (response.StatusCode, text.Length == 0 ? new JsonObject() : JsonNode.Parse(text)!);
            }

            public Task<(HttpStatusCode Status, JsonNode Body)> Post(string path, JsonObject body) => Send(HttpMethod.Post, path, body);

            /// <summary>POST that must answer 200; the whole answer.</summary>
            public async Task<JsonNode> Ok(string path, JsonObject body, string name)
            {
                (HttpStatusCode status, JsonNode answer) = await Post(path, body);
                AssertEqual(HttpStatusCode.OK, status, name + ": " + answer.ToJsonString());
                return answer;
            }

            /// <summary>POST that must be refused with <paramref name="status"/> and <paramref name="code"/> (and the detail kind).</summary>
            public async Task<JsonNode> Refused(string path, JsonObject body, HttpStatusCode status, string code, string name, string? detailKind = null)
            {
                (HttpStatusCode actual, JsonNode answer) = await Post(path, body);
                AssertEqual(status, actual, name + " is refused: " + answer.ToJsonString());
                AssertEqual(code, answer["error"]!.GetValue<string>(), name + " says why");
                if (detailKind is not null)
                    AssertEqual(detailKind, answer["detail"]?["kind"]?.GetValue<string>(), name + " comes back as a kind the page translates: " + answer.ToJsonString());
                return answer;
            }

            /// <summary>The newest history entry whose note contains <paramref name="noteContains"/> (and collection, when given).</summary>
            public async Task<JsonNode> HistoryEntry(string noteContains, string? collection = null) =>
                (await Get("/history"))["items"]!.AsArray().First(x => x!["note"]!.GetValue<string>().Contains(noteContains, StringComparison.Ordinal)
                    && (collection is null || x["collection"]!.GetValue<string>() == collection))!;

            /// <summary>Undoes one history entry; it must succeed.</summary>
            public async Task Undo(JsonNode entry, string name) =>
                await Ok("/history/undo", new JsonObject { ["id"] = entry["id"]!.GetValue<string>() }, name);

            /// <summary>The raw document of this player in <paramref name="collection"/> (players are keyed by player_data._id).</summary>
            public BsonDocument Raw(string collection = "players") => Db.GetCollection<BsonDocument>(collection)
                .Find(collection == "players" ? new BsonDocument("player_data._id", Uid) : new BsonDocument("uid", Uid)).First();

            /// <summary>A game session for this player is registered while the returned value lives.</summary>
            public IDisposable Online()
            {
                LoopbackSessionHarness harness = new(Character.collection.Find(x => x.Uid == Uid).First(),
                    Player.collection.Find(x => x.PlayerData.Id == Uid).First(), Inventory.collection.Find(x => x.Uid == Uid).First(),
                    "dbtool-online-" + Uid + "-" + Guid.NewGuid().ToString("N")[..6], startClientLoop: false);
                Server.Instance.Sessions.TryAdd(harness.Session.id, harness.Session);
                return new Releaser(() =>
                {
                    Server.Instance.Sessions.TryRemove(harness.Session.id, out _);
                    harness.Dispose();
                });
            }

            /// <summary>The tool behaves as after an import (restart required) while the returned value lives.</summary>
            public static IDisposable RestartPending()
            {
                bool before = DbMaintenance.RestartRequired;
                SetRestartRequired(true);
                return new Releaser(() => SetRestartRequired(before));
            }

            public async ValueTask DisposeAsync()
            {
                foreach (Action action in cleanup)
                    action();
                DbToolAccess.Stop(Db);
                Db.GetCollection<BsonDocument>("accounts").DeleteOne(new BsonDocument("_id", accountId));
                Player.collection.DeleteMany(x => x.PlayerData.Id == Uid);
                Character.collection.DeleteMany(x => x.Uid == Uid);
                Inventory.collection.DeleteMany(x => x.Uid == Uid);
                Stage.collection.DeleteMany(x => x.Uid == Uid);
                Client.Dispose();
                await app.StopAsync();
                await app.DisposeAsync();
            }

            private sealed class Releaser(Action release) : IDisposable
            {
                private Action? release = release;
                public void Dispose() { Interlocked.Exchange(ref release, null)?.Invoke(); }
            }
        }

        /// <summary>Sets the tool's "restart required" flag, which only an import or restore sets in the server.</summary>
        private static void SetRestartRequired(bool value) =>
            typeof(DbMaintenance).GetField("restartRequired", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, value);

        /// <summary>Every document of the test database except the tool's token record, for "nothing changed" checks.</summary>
        private static Dictionary<string, List<BsonDocument>> DbToolDatabaseSnapshot(IMongoDatabase db) =>
            db.ListCollectionNames().ToList().Where(name => name != "dbtool_access" && !name.StartsWith("system.", StringComparison.Ordinal))
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToDictionary(name => name, name => db.GetCollection<BsonDocument>(name).Find(FilterDefinition<BsonDocument>.Empty)
                    .Sort(Builders<BsonDocument>.Sort.Ascending("_id")).ToList());

        /// <summary>
        /// The write gate, for every route the tool registers (one table-driven check instead of a copy per screen): while a
        /// game session is connected each write route answers 409 game-online, and before a restart (after an import) each one
        /// answers 409 restart-required; reads still answer; nothing in the database changes. The routes that refuse are
        /// compared with the lists below, so a new route that forgets the gate, or a read that starts writing, fails here.
        /// </summary>
        private static async Task ValidateDbToolWriteGate()
        {
            long uid = 1_990_000_000 + Random.Shared.Next(1, 1_000_000);
            await using DbToolProbe t = await DbToolProbe.Start(uid, "dbtool-gate", stage: true);
            // GET routes that write: the missions screen runs the game's daily/weekly reset, an export reads one consistent state.
            HashSet<string> gatedReads = ["/dbtool/api/player/missions", "/dbtool/api/export", "/dbtool/api/player/export"];
            // Read-only work that may run while a restart is pending (it changes nothing the restart would reload).
            HashSet<string> allowedBeforeRestart = ["GET /dbtool/api/export", "GET /dbtool/api/player/export", "POST /dbtool/api/backups"];
            // Not database writes: the settings editor writes the server's config file (applied after a restart), and deleting
            // a backup removes a file under the archive lock, not anything the game reads. Item sets and the automatic backup's
            // settings are the tool's own data (a local-only collection and a file in the tool folder), not game data.
            HashSet<string> notGated = ["POST /dbtool/api/settings", "DELETE /dbtool/api/backups", "POST /dbtool/api/presets/items",
                "DELETE /dbtool/api/presets/items", "POST /dbtool/api/backups/auto"];
            List<(string Method, string Path)> routes = t.Routes
                .Select(route => (Method: route.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.FirstOrDefault() ?? "GET",
                    Path: "/" + (route.RoutePattern.RawText ?? "").TrimStart('/')))
                .Where(route => route.Path.StartsWith("/dbtool/api/", StringComparison.Ordinal))
                .Where(route => !notGated.Contains(route.Method + " " + route.Path))
                .Distinct().OrderBy(route => route.Path, StringComparer.Ordinal).ToList();
            AssertEqual(true, routes.Count(r => r.Method != "GET") > 50, "the write routes are found (" + routes.Count + " routes)");

            // Routes that check their input before the gate get a valid request, so the gate itself is what answers.
            string idJson = t.Raw()["_id"].ToJson(new MongoDB.Bson.IO.JsonWriterSettings { OutputMode = MongoDB.Bson.IO.JsonOutputMode.RelaxedExtendedJson });
            string idQuery = "c=players&id=" + Uri.EscapeDataString(idJson);
            JsonNode loaded = await t.Get("/doc?" + idQuery);
            await t.Ok("/player/item", new JsonObject { ["id"] = Inventory.Coin, ["count"] = 101 }, "a write to undo later");
            string entry = (await t.HistoryEntry("", "inventory"))["id"]!.GetValue<string>();
            string backup = (await t.Send(HttpMethod.Post, "/backups")).Body["name"]!.GetValue<string>();
            HttpResponseMessage exported = await t.Client.GetAsync("/dbtool/api/export");
            AssertEqual(HttpStatusCode.OK, exported.StatusCode, "an archive to import");
            byte[] archive = await exported.Content.ReadAsByteArrayAsync();
            HttpResponseMessage playerExported = await t.Client.GetAsync("/dbtool/api/player/export?uid=" + uid);
            AssertEqual(HttpStatusCode.OK, playerExported.StatusCode, "a player file to load");
            byte[] playerFile = await playerExported.Content.ReadAsByteArrayAsync();
            async Task<(HttpStatusCode, JsonNode)> Call((string Method, string Path) route)
            {
                switch (route.Method + " " + route.Path)
                {
                    case "POST /dbtool/api/doc":
                        return await t.Send(HttpMethod.Post, route.Path, new JsonObject { ["c"] = "players", ["id"] = idJson,
                            ["json"] = loaded["json"]!.GetValue<string>(), ["version"] = loaded["version"]?.GetValue<string>() }, addUid: false);
                    case "DELETE /dbtool/api/doc":
                        return await t.Send(HttpMethod.Delete, route.Path + "?" + idQuery);
                    case "POST /dbtool/api/history/undo":
                        return await t.Send(HttpMethod.Post, route.Path, new JsonObject { ["id"] = entry }, addUid: false);
                    case "POST /dbtool/api/backups/restore":
                        return await t.Send(HttpMethod.Post, route.Path + "?name=" + Uri.EscapeDataString(backup));
                    case "POST /dbtool/api/tree/apply":
                        return await t.Send(HttpMethod.Post, route.Path, new JsonObject { ["c"] = "players", ["id"] = idJson,
                            ["version"] = loaded["version"]?.GetValue<string>(),
                            ["ops"] = new JsonArray(new JsonObject { ["op"] = "set", ["path"] = new JsonArray("x"), ["value"] = "1" }) }, addUid: false);
                    case "POST /dbtool/api/player/import":
                    {
                        using ByteArrayContent content = new(playerFile);
                        HttpResponseMessage response = await t.Client.PostAsync(route.Path + "?mode=new&username=gate-" + uid, content);
                        return (response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync())!);
                    }
                    case "POST /dbtool/api/import":
                    {
                        using ByteArrayContent content = new(archive);
                        HttpResponseMessage response = await t.Client.PostAsync(route.Path, content);
                        string text = await response.Content.ReadAsStringAsync();
                        return (response.StatusCode, JsonNode.Parse(text)!);
                    }
                }
                return route.Method == "GET"
                    ? await t.Send(HttpMethod.Get, route.Path + "?uid=" + uid + "&" + idQuery)
                    : await t.Send(new HttpMethod(route.Method), route.Path, new JsonObject());
            }

            Dictionary<string, List<BsonDocument>> before = DbToolDatabaseSnapshot(t.Db);
            using (t.Online())
            {
                foreach ((string Method, string Path) route in routes)
                {
                    (HttpStatusCode status, JsonNode answer) = await Call(route);
                    string name = route.Method + " " + route.Path + " while the game is connected";
                    bool gated = route.Method != "GET" || gatedReads.Contains(route.Path);
                    if (gated)
                    {
                        AssertEqual(HttpStatusCode.Conflict, status, name + ": " + answer.ToJsonString());
                        AssertEqual("game-online", answer["error"]?.GetValue<string>(), name + " says why");
                    }
                    else
                        AssertEqual(false, status == HttpStatusCode.Conflict && answer["error"]?.GetValue<string>() == "game-online",
                            name + " is a read and still answers");
                }
            }
            using (DbToolProbe.RestartPending())
            {
                foreach ((string Method, string Path) route in routes.Where(r => r.Method != "GET" || gatedReads.Contains(r.Path)))
                {
                    if (allowedBeforeRestart.Contains(route.Method + " " + route.Path))
                        continue;
                    (HttpStatusCode status, JsonNode answer) = await Call(route);
                    string name = route.Method + " " + route.Path + " before the restart";
                    AssertEqual(HttpStatusCode.Conflict, status, name + ": " + answer.ToJsonString());
                    AssertEqual("restart-required", answer["error"]?.GetValue<string>(), name + " says why");
                }
            }
            AssertEqual(false, DbMaintenance.BlocksGame, "the refusals do not keep the game closed");
            Dictionary<string, List<BsonDocument>> after = DbToolDatabaseSnapshot(t.Db);
            AssertEqual(string.Join(",", before.Keys), string.Join(",", after.Keys), "no collection appears or goes while refused");
            foreach ((string collection, List<BsonDocument> documents) in before)
                AssertEqual(new BsonArray(documents), new BsonArray(after[collection]), "a refused request leaves " + collection + " as it was");
        }
    }
}
