using System.Net;
using Microsoft.AspNetCore.Http.Features;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using AscNet.Common.Database.Transfer;
using AscNet.Common.Util;
using AscNet.GameServer;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AscNet.SDKServer.Controllers
{
    /// <summary>
    /// The database tool: a page at <c>/dbtool/</c> and its API. It answers only on the local server (never in public
    /// hosting mode), only to this machine, and only with the token made at start-up (see <see cref="DbToolAccess"/>).
    /// No CORS headers are sent, so another site open in the same browser cannot read or call it.
    /// </summary>
    public partial class DbToolController : IRegisterable
    {
        public const long MaxImportBytes = 4L * 1024 * 1024 * 1024;
        private const string Prefix = "/dbtool";
        private static readonly string[] PageScripts = ["i18n.js", "app.js", "player.js", "character.js", "recommend.js", "bulk.js", "gear.js", "notes.js", "extras.js", "more.js", "content.js", "events.js", "modes.js", "rest.js", "tree.js", "handy.js", "admin.js"];
        private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        private static readonly SemaphoreSlim ArchiveGate = new(1, 1);

        /// <summary>Makes the token and says where the tool is. Called once the HTTP server is up.</summary>
        public static void Announce(string[] args)
        {
            if (PublicHostingPolicy.IsPublicMode)
                return;
            try
            {
                int port = HttpPort(args);
                DbToolAccess.Start(Common.Common.db, port);
                SDKServer.log.Info($"Database tool: http://127.0.0.1:{port}{Prefix}/ (token in {Path.Combine(DatabaseBackups.ToolDirectory, DbToolAccess.TokenFileName)})");
                StartAutoBackups();
                // The page's files are compressed once; do it now rather than while the first visit waits.
                _ = Task.Run(() => PageFiles.Value);
            }
            catch (Exception ex)
            {
                SDKServer.log.Warn($"Database tool is unavailable: {ex.GetType().Name}: {ex.Message}");
            }
        }

        internal static int HttpPort(string[] args)
        {
            for (int i = 0; i < args.Length; i++)
            {
                string? urls = args[i] == "--urls" && i + 1 < args.Length ? args[i + 1]
                    : args[i].StartsWith("--urls=", StringComparison.Ordinal) ? args[i]["--urls=".Length..] : null;
                if (urls is null)
                    continue;
                foreach (string url in urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    string normalized = url.Replace("://*", "://localhost").Replace("://+", "://localhost").Replace("://0.0.0.0", "://localhost");
                    if (Uri.TryCreate(normalized, UriKind.Absolute, out Uri? uri) && uri.Scheme == "http")
                        return uri.Port;
                }
            }
            return 80;
        }

        public static void Register(WebApplication app)
        {
            // Routing treats /dbtool and /dbtool/ alike; the page's relative links need the slash.
            app.MapGet(Prefix + "/", (HttpContext ctx) =>
            {
                if (!LocalOnly(ctx, out int status))
                {
                    ctx.Response.StatusCode = status;
                    return Task.CompletedTask;
                }
                if (!ctx.Request.Path.Value!.EndsWith('/'))
                {
                    ctx.Response.Redirect(Prefix + "/");
                    return Task.CompletedTask;
                }
                return Asset(ctx, "index.html");
            });
            // The page's own files, embedded in this assembly; nothing else is served from here.
            foreach (string script in PageScripts.Append("bundle.js").Append("app.css"))
                app.MapGet(Prefix + "/" + script, (HttpContext ctx) => Asset(ctx, script));

            app.MapPost(Prefix + "/session", OpenLocalSession);
            Api(app, "GET", "/status", Status);
            Api(app, "GET", "/docs", ListDocuments);
            Api(app, "GET", "/doc", GetDocument);
            Api(app, "POST", "/doc", SaveDocument);
            Api(app, "DELETE", "/doc", DeleteDocument);
            Api(app, "GET", "/history", History);
            Api(app, "POST", "/history/undo", Undo);
            Api(app, "GET", "/players", Players);
            Api(app, "GET", "/export", Export);
            Api(app, "POST", "/import", Import);
            Api(app, "GET", "/backups", Backups);
            Api(app, "POST", "/backups", CreateBackup);
            Api(app, "POST", "/backups/restore", RestoreBackup);
            Api(app, "DELETE", "/backups", DeleteBackup);
            RegisterPlayerApi(app);
            RegisterAdminApi(app);
            RegisterTreeApi(app);
            RegisterGrantApi(app);
            RegisterCharacterApi(app);
            RegisterRecommendApi(app);
            RegisterBulkApi(app);
            RegisterMoreApi(app);
            RegisterGearApi(app);
            RegisterRestApi(app);
            RegisterContentApi(app);
            RegisterModesApi(app);
            RegisterEventModesApi(app);
            RegisterConvenienceApi(app);
            DocumentEditor.ValidateUndoTransition = (collection, from, to) =>
            {
                if (collection == "players")
                    AscNet.GameServer.Game.OfflineContent.GuardRawPlayerUndo(from, to);
            };
        }

        private static async Task OpenLocalSession(HttpContext ctx)
        {
            ctx.Response.Headers.CacheControl = "no-store";
            if (!LocalOnly(ctx, out int status))
            {
                ctx.Response.StatusCode = status;
                return;
            }

            var headers = ctx.Request.Headers;
            // A cross-origin page cannot send this header without a CORS preflight.
            if (headers["X-DbTool-Session"] != "1"
                || headers.ContainsKey("Forwarded") || headers.ContainsKey("X-Forwarded-For")
                || !Uri.TryCreate($"{ctx.Request.Scheme}://{ctx.Request.Host.ToUriComponent()}", UriKind.Absolute, out Uri? address)
                || headers.Origin != address.GetLeftPart(UriPartial.Authority))
            {
                ctx.Response.StatusCode = 403;
                return;
            }

            string? token = null;
            try
            {
                string path = Path.Combine(DatabaseBackups.ToolDirectory, DbToolAccess.TokenFileName);
                using FileStream file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (file.Length <= 128)
                {
                    using StreamReader reader = new(file);
                    token = await reader.ReadLineAsync(ctx.RequestAborted);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The browser can still use a launcher-provided or manually entered token.
            }

            if (!DbToolAccess.IsValid(token))
            {
                ctx.Response.StatusCode = 403;
                return;
            }
            await WriteJson(ctx, new { token });
        }

        private static void Api(WebApplication app, string method, string path, Func<HttpContext, Task> handler)
        {
            app.MapMethods(Prefix + "/api" + path, new[] { method }, async (HttpContext ctx) =>
            {
                ctx.Response.Headers.CacheControl = "no-store";
                if (!Allowed(ctx, out int status))
                {
                    ctx.Response.StatusCode = status;
                    await WriteJson(ctx, new { ok = false, error = status == 404 ? "disabled" : "forbidden" });
                    return;
                }
                try
                {
                    await handler(ctx);
                }
                catch (EditRejected ex)
                {
                    ctx.Response.StatusCode = ex.Code switch
                    {
                        "not-found" => 404,
                        "changed-since" or "duplicate-id" or "before-import" or "group-changed" or "username-taken" => 409,
                        "too-large" => 413,
                        _ => 400,
                    };
                    await WriteJson(ctx, new { ok = false, error = ex.Code, message = ex.Message, detail = ErrorDetail(ex.Message) });
                }
                catch (ArchiveException ex)
                {
                    ctx.Response.StatusCode = 400;
                    await WriteJson(ctx, new { ok = false, error = "invalid-archive", message = ex.Message });
                }
                catch (BadHttpRequestException ex) when (!ctx.Response.HasStarted)
                {
                    // Kestrel's own limits (body size, a broken upload).
                    ctx.Response.StatusCode = ex.StatusCode;
                    await WriteJson(ctx, new { ok = false, error = ex.StatusCode == 413 ? "too-large" : "bad-request", message = ex.Message });
                }
                catch (MongoException ex)
                {
                    SDKServer.log.Warn($"Database tool {method} {path}: {ex.GetType().Name}: {ex.Message}");
                    ctx.Response.StatusCode = 500;
                    await WriteJson(ctx, new { ok = false, error = "database", message = ex.Message });
                }
            });
        }

        internal static bool Allowed(HttpContext ctx, out int status)
        {
            if (!LocalOnly(ctx, out status) || DbToolAccess.CurrentToken is null)
                return false;
            status = 403;
            string? header = ctx.Request.Headers.Authorization;
            const string Bearer = "Bearer ";
            string? token = header is not null && header.StartsWith(Bearer, StringComparison.Ordinal) ? header[Bearer.Length..].Trim() : null;
            return DbToolAccess.IsValid(token);
        }

        private static bool LocalOnly(HttpContext ctx, out int status)
        {
            status = 404;
            if (PublicHostingPolicy.IsPublicMode)
                return false;
            status = 403;
            IPAddress? remote = ctx.Connection.RemoteIpAddress;
            if (remote is null || !IPAddress.IsLoopback(remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote))
                return false;
            string host = ctx.Request.Host.Host;
            return host is "127.0.0.1" or "localhost" or "[::1]" or "::1";
        }

        private static int ActiveSessions() => Server.Instance.Sessions.Count;

        private static async Task WriteJson(HttpContext ctx, object value)
        {
            ctx.Response.ContentType = "application/json; charset=utf-8";
            await ctx.Response.WriteAsync(JsonSerializer.Serialize(value, Json));
        }

        private static JsonNode? Node(BsonValue value) => JsonNode.Parse(DocumentEditor.ToJson(value));

        private static async Task<JsonObject> ReadBody(HttpContext ctx)
        {
            if (ctx.Request.ContentLength is > 32 * 1024 * 1024)
                throw new EditRejected("too-large", "The request is too large.");
            try
            {
                return await JsonNode.ParseAsync(ctx.Request.Body) as JsonObject ?? throw new EditRejected("bad-json", "Expected a JSON object.");
            }
            catch (JsonException ex)
            {
                throw new EditRejected("bad-json", ex.Message);
            }
        }

        private static string RequiredQuery(HttpContext ctx, string name) =>
            ctx.Request.Query[name].FirstOrDefault() is { Length: > 0 } value ? value : throw new EditRejected("missing", $"'{name}' is required.");

        /// <summary>One write at a time: two edits never interleave their read and save, and nothing edits during an import.</summary>
        private static readonly SemaphoreSlim WriteGate = new(1, 1);

        /// <summary>Runs a write with the game closed; answers 409 when someone is playing.</summary>
        private static Task Write(HttpContext ctx, Func<Task> write) => Exclusive(ctx, refuseAfterImport: true, write);

        /// <summary>
        /// Runs <paramref name="work"/> alone (no other write runs) with the game closed, so what it reads is one consistent
        /// state. <paramref name="refuseAfterImport"/>: a write waits for the restart that follows an import; a read-only
        /// export or backup may still run then.
        /// </summary>
        private static async Task Exclusive(HttpContext ctx, bool refuseAfterImport, Func<Task> work)
        {
            if (refuseAfterImport && DbMaintenance.RestartRequired)
            {
                await RestartRequiredAnswer(ctx);
                return;
            }
            await WriteGate.WaitAsync(ctx.RequestAborted);
            try
            {
                // Checked again under the gate: an import that finished while this request waited changed the database.
                if (refuseAfterImport && DbMaintenance.RestartRequired)
                {
                    await RestartRequiredAnswer(ctx);
                    return;
                }
                using IDisposable? closed = DbMaintenance.TryBegin(ActiveSessions);
                if (closed is null)
                {
                    ctx.Response.StatusCode = 409;
                    await WriteJson(ctx, new { ok = false, error = "game-online", message = "Close the game first: a running game would overwrite the change." });
                    return;
                }
                // Everything this request journals is one change group: undoing it puts all its documents back together.
                using IDisposable group = DocumentEditor.BeginGroup();
                ReportGroup(ctx);
                try
                {
                    await work();
                }
                finally
                {
                    // Still under the gate with the game closed: the next login reads what the tool wrote.
                    if (refuseAfterImport)
                        AscNet.GameServer.Game.DatabaseToolCaches.Forget();
                }
            }
            finally
            {
                WriteGate.Release();
            }
        }

        private static async Task RestartRequiredAnswer(HttpContext ctx)
        {
            ctx.Response.StatusCode = 409;
            await WriteJson(ctx, new { ok = false, error = "restart-required", message = "Restart the server before changing more data." });
        }

        private static async Task Status(HttpContext ctx)
        {
            IMongoDatabase db = Common.Common.db;
            JsonArray collections = new();
            foreach (string name in await DatabaseArchive.TransferableCollectionsAsync(db))
                collections.Add(new JsonObject
                {
                    ["name"] = name,
                    ["count"] = await db.GetCollection<BsonDocument>(name).EstimatedDocumentCountAsync(),
                });
            await WriteJson(ctx, new
            {
                ok = true,
                database = db.DatabaseNamespace.DatabaseName,
                platform = DatabaseArchive.CurrentPlatform,
                sessions = ActiveSessions(),
                restartRequired = DbMaintenance.RestartRequired,
                backupDirectory = DatabaseBackups.DefaultDirectory,
                collections,
            });
        }

        private static async Task ListDocuments(HttpContext ctx)
        {
            string collection = RequiredQuery(ctx, "c");
            DocumentEditor.CheckCollection(collection);
            int skip = int.TryParse(ctx.Request.Query["skip"], out int s) ? Math.Max(0, s) : 0;
            int limit = int.TryParse(ctx.Request.Query["limit"], out int l) ? Math.Clamp(l, 1, 200) : 50;
            BsonDocument filter = ctx.Request.Query["filter"].FirstOrDefault() is { Length: > 0 } f ? DocumentEditor.ParseDocument(f) : new BsonDocument();
            if (ContainsOperator(filter, "$where") || ContainsOperator(filter, "$function") || ContainsOperator(filter, "$accumulator"))
                throw new EditRejected("bad-filter", "Server-side JavaScript is not allowed in a filter.");
            IMongoCollection<BsonDocument> target = Common.Common.db.GetCollection<BsonDocument>(collection);
            long total = await target.CountDocumentsAsync(filter);
            List<BsonDocument> docs = await target.Find(filter).Sort(new BsonDocument("_id", 1)).Skip(skip).Limit(limit).ToListAsync();
            JsonArray items = new();
            foreach (BsonDocument doc in docs)
                items.Add(new JsonObject
                {
                    ["id"] = DocumentEditor.ToJson(doc.GetValue("_id", BsonNull.Value)),
                    ["summary"] = Summary(doc),
                    ["bytes"] = doc.ToBson().Length,
                });
            await WriteJson(ctx, new { ok = true, total, skip, limit, items });
        }

        private static bool ContainsOperator(BsonValue value, string op) => value switch
        {
            BsonDocument d => d.Any(e => e.Name == op || ContainsOperator(e.Value, op)),
            BsonArray a => a.Any(v => ContainsOperator(v, op)),
            _ => false,
        };

        /// <summary>A one-line description of a document for the list: its identifying fields.</summary>
        private static string Summary(BsonDocument doc)
        {
            List<string> parts = new();
            foreach (string key in new[] { "uid", "username", "name", "Name", "Id" })
                if (doc.TryGetValue(key, out BsonValue v) && !v.IsBsonDocument && !v.IsBsonArray)
                    parts.Add($"{key}={DocumentEditor.ToJson(v)}");
            if (doc.TryGetValue("player_data", out BsonValue pd) && pd.IsBsonDocument)
            {
                if (pd.AsBsonDocument.TryGetValue("_id", out BsonValue id) || pd.AsBsonDocument.TryGetValue("Id", out id))
                    parts.Add($"uid={DocumentEditor.ToJson(id)}");
                if (pd.AsBsonDocument.TryGetValue("Name", out BsonValue name) && name.IsString)
                    parts.Add($"name={name.AsString}");
                if (pd.AsBsonDocument.TryGetValue("Level", out BsonValue level))
                    parts.Add($"Lv{DocumentEditor.ToJson(level)}");
            }
            if (parts.Count == 0)
                parts.Add(string.Join(", ", doc.Names.Where(n => n != "_id").Take(4)));
            string text = string.Join("  ", parts);
            return text.Length > 160 ? text[..160] + "…" : text;
        }

        private static async Task GetDocument(HttpContext ctx)
        {
            string collection = RequiredQuery(ctx, "c");
            BsonValue id = DocumentEditor.ParseValue(RequiredQuery(ctx, "id"));
            BsonDocument doc = DocumentEditor.Get(Common.Common.db, collection, id) ?? throw new EditRejected("not-found", "The document no longer exists.");
            // An account's password and sign-in token are never shown, here as in "All data".
            (BsonDocument shown, List<string> hidden) = DataTree.Redact(collection, doc);
            await WriteJson(ctx, new
            {
                ok = true,
                id = DocumentEditor.ToJson(doc["_id"]),
                json = DocumentEditor.ToJson(shown, indent: true),
                version = DataTree.Version(doc),
                hidden,
            });
        }

        private static async Task SaveDocument(HttpContext ctx)
        {
            JsonObject body = await ReadBody(ctx);
            string collection = body["c"]?.GetValue<string>() ?? throw new EditRejected("missing", "'c' is required.");
            string json = body["json"]?.GetValue<string>() ?? throw new EditRejected("missing", "'json' is required.");
            BsonValue? id = body["id"]?.GetValue<string>() is { Length: > 0 } idJson ? DocumentEditor.ParseValue(idJson) : null;
            string? version = OptionalString(body, "version");
            BsonDocument edited = DocumentEditor.ParseDocument(json);
            DocumentEditor.CheckCollection(collection);
            foreach (BsonElement element in edited)
                if (DataTree.IsSecretField(collection, element.Name))
                    throw new EditRejected("secret-field", "Passwords and sign-in tokens are not changed here.");
            await Write(ctx, async () =>
            {
                BsonDocument? before = null;
                if (id is not null)
                {
                    before = DocumentEditor.Get(Common.Common.db, collection, id) ?? throw new EditRejected("not-found", "The document no longer exists.");
                    // The page must have the document as it is now: a game played in between would otherwise be overwritten.
                    if (version is null)
                        throw new EditRejected("missing", "'version' is required: open the document again.");
                    if (version != DataTree.Version(before))
                        throw new EditRejected("changed-since", "The document changed after the page loaded it; open it again.");
                    // The hidden secrets are kept as stored.
                    foreach (BsonElement element in before)
                        if (DataTree.IsSecretField(collection, element.Name))
                            edited[element.Name] = element.Value;
                }
                if (DataTree.KnownModel(collection) is { } model)
                {
                    BsonDocument candidate = before is null ? edited : DocumentEditor.PreserveTypes(before, edited).AsBsonDocument;
                    if (!candidate.Contains("_id") && before is not null)
                        candidate.InsertAt(0, new BsonElement("_id", before["_id"]));
                    DataTree.CheckLoads(model, before, candidate);
                    if (collection == "players")
                    {
                        AscNet.GameServer.Game.OfflineContent.SanitizeRawPlayerWrite(before, candidate);
                        edited = candidate;
                    }
                }
                BsonDocument saved = DocumentEditor.Save(Common.Common.db, collection, id, edited);
                (BsonDocument shown, List<string> hidden) = DataTree.Redact(collection, saved);
                await WriteJson(ctx, new
                {
                    ok = true,
                    id = DocumentEditor.ToJson(saved["_id"]),
                    json = DocumentEditor.ToJson(shown, indent: true),
                    version = DataTree.Version(saved),
                    hidden,
                });
            });
        }

        private static async Task DeleteDocument(HttpContext ctx)
        {
            string collection = RequiredQuery(ctx, "c");
            BsonValue id = DocumentEditor.ParseValue(RequiredQuery(ctx, "id"));
            await Write(ctx, async () =>
            {
                DocumentEditor.Delete(Common.Common.db, collection, id);
                await WriteJson(ctx, new { ok = true });
            });
        }

        private static async Task History(HttpContext ctx)
        {
            // With a uid: only the entries about that player (a "player N:" note, or a change to one of their documents),
            // so the player's screen does not fetch the whole list to show its last few.
            Func<BsonDocument, bool> shown = _ => true;
            if (ctx.Request.Query["uid"].FirstOrDefault() is { Length: > 0 } uidText)
            {
                if (!long.TryParse(uidText, out long uid))
                    throw new EditRejected("bad-uid", "'uid' must be a number.");
                HashSet<(string, BsonValue)> own = DataTree.DocumentIds(uid).ToHashSet();
                string prefix = $"player {uid}:";
                shown = entry => entry.GetValue("note", BsonNull.Value) is { IsString: true } note && note.AsString.StartsWith(prefix, StringComparison.Ordinal)
                    || own.Contains((entry["collection"].AsString, entry["doc_id"]));
            }
            IEnumerable<BsonDocument> entries = DocumentEditor.History(Common.Common.db).Where(shown);
            // ...and with a limit, one line per action (an action journals each document it changed under one note).
            if (int.TryParse(ctx.Request.Query["limit"], out int limit))
            {
                static string Key(BsonDocument e) => e.GetValue("note", BsonNull.Value).ToString() + "\n" + e["action"].AsString;
                List<BsonDocument> all = entries.ToList();
                entries = all.Where((e, i) => i == 0 || Key(all[i - 1]) != Key(e)).Take(Math.Max(limit, 1));
            }
            JsonArray items = new();
            foreach (BsonDocument entry in entries)
                items.Add(new JsonObject
                {
                    ["id"] = entry["_id"].AsObjectId.ToString(),
                    ["at"] = entry["at"].ToUniversalTime().ToString("O"),
                    ["action"] = entry["action"].AsString,
                    ["collection"] = entry["collection"].AsString,
                    ["docId"] = DocumentEditor.ToJson(entry["doc_id"]),
                    ["undone"] = entry.GetValue("undone", false).ToBoolean(),
                    // Entries of one action share a group; undoing one undoes the group. Foreign entries predate an import.
                    ["group"] = entry.GetValue("group", BsonNull.Value) is { IsObjectId: true } g ? g.AsObjectId.ToString() : null,
                    ["foreign"] = entry.GetValue("foreign", false).ToBoolean(),
                    ["note"] = entry.GetValue("note", BsonNull.Value) is { IsString: true } note ? note.AsString : null,
                    ["text"] = NoteDetail(entry),
                });
            await WriteJson(ctx, new { ok = true, items });
        }

        private static async Task Undo(HttpContext ctx)
        {
            JsonObject body = await ReadBody(ctx);
            // By entry (the history screen) or by change group (the toast right after a write).
            ObjectId? group = ObjectId.TryParse(OptionalString(body, "group"), out ObjectId g) ? g : null;
            ObjectId? entry = ObjectId.TryParse(OptionalString(body, "id"), out ObjectId e) ? e : null;
            if (entry is null && group is null)
                throw new EditRejected("missing", "'id' is required.");
            await Write(ctx, async () =>
            {
                ObjectId target = entry ?? DocumentEditor.EntryOfGroup(Common.Common.db, group!.Value)
                    ?? throw new EditRejected("not-found", "That change is no longer in the history.");
                DocumentEditor.Undo(Common.Common.db, target);
                await WriteJson(ctx, new { ok = true });
            });
        }

        private static async Task Players(HttpContext ctx)
        {
            IMongoDatabase db = Common.Common.db;
            Dictionary<long, BsonDocument> players = new();
            var projection = Builders<BsonDocument>.Projection.Include("player_data._id").Include("player_data.Id").Include("player_data.Name")
                .Include("player_data.Level").Include("player_data.HonorLevel")
                .Include("player_data.CreateTime").Include("player_data.LastLoginTime");
            foreach (BsonDocument player in await db.GetCollection<BsonDocument>("players").Find(new BsonDocument()).Project(projection).ToListAsync())
                if (player.GetValue("player_data", BsonNull.Value) is BsonDocument data
                    && (data.GetValue("_id", BsonNull.Value).IsNumeric || data.GetValue("Id", BsonNull.Value).IsNumeric))
                    players[PlayerEditor.IdOf(data)] = data;
            JsonArray items = new();
            var accountProjection = Builders<BsonDocument>.Projection.Include("uid").Include("username").Include("deletion_pending");
            foreach (BsonDocument account in await db.GetCollection<BsonDocument>("accounts").Find(new BsonDocument())
                         .Project(accountProjection).Sort(new BsonDocument("uid", 1)).ToListAsync())
            {
                long uid = account.GetValue("uid", 0).ToInt64();
                players.TryGetValue(uid, out BsonDocument? data);
                items.Add(new JsonObject
                {
                    ["uid"] = uid,
                    ["username"] = account.GetValue("username", "").ToString(),
                    ["deletionPending"] = account.GetValue("deletion_pending", false).ToBoolean(),
                    ["name"] = data?.GetValue("Name", BsonNull.Value) is { IsString: true } name ? name.AsString : null,
                    ["level"] = data?.GetValue("Level", BsonNull.Value) is { IsNumeric: true } level ? level.ToInt64() : null,
                    ["honorLevel"] = data?.GetValue("HonorLevel", BsonNull.Value) is { IsNumeric: true } honor ? honor.ToInt64() : null,
                    ["created"] = data?.GetValue("CreateTime", BsonNull.Value) is { IsNumeric: true } created && created.ToInt64() > 0 ? created.ToInt64() : null,
                    ["lastLogin"] = data?.GetValue("LastLoginTime", BsonNull.Value) is { IsNumeric: true } login && login.ToInt64() > 0 ? login.ToInt64() : null,
                });
            }
            await WriteJson(ctx, new { ok = true, items });
        }

        private static async Task Export(HttpContext ctx)
        {
            await ArchiveGate.WaitAsync(ctx.RequestAborted);
            try
            {
                string name = $"cradle-{DatabaseArchive.CurrentPlatform}-{DateTime.Now:yyyyMMdd-HHmmss}{DatabaseArchive.Extension}";
                // ZipArchive writes synchronously, which Kestrel refuses; a finished file also gets a Content-Length.
                string temporary = Path.Combine(DatabaseBackups.ToolDirectory, "outgoing-" + Guid.NewGuid().ToString("N") + DatabaseArchive.Extension);
                try
                {
                    bool exported = false;
                    // Read with the game closed and no edit running, so every collection comes from the same moment. The
                    // download itself streams the finished file afterwards, with the game open again.
                    await Exclusive(ctx, refuseAfterImport: false, async () =>
                    {
                        await DatabaseArchive.ExportToFileAsync(Common.Common.db, temporary, "export", ctx.RequestAborted);
                        exported = true;
                    });
                    if (!exported)
                        return;
                    ctx.Response.ContentType = "application/octet-stream";
                    ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"{name}\"";
                    ctx.Response.ContentLength = new FileInfo(temporary).Length;
                    await using FileStream file = new(temporary, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
                    await file.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
                }
                finally
                {
                    try { File.Delete(temporary); } catch (IOException) { }
                }
            }
            finally
            {
                ArchiveGate.Release();
            }
        }

        private static async Task Import(HttpContext ctx)
        {
            if (ctx.Request.ContentLength is > MaxImportBytes)
                throw new EditRejected("too-large", "The archive is too large.");
            // Kestrel stops a request body at about 28.6 MB unless the route says otherwise; a save is often larger.
            if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = MaxImportBytes;
            string temporary = Path.Combine(DatabaseBackups.ToolDirectory, "incoming-" + Guid.NewGuid().ToString("N") + DatabaseArchive.Extension);
            Directory.CreateDirectory(DatabaseBackups.ToolDirectory);
            try
            {
                await using (FileStream file = DatabaseBackups.CreatePrivateFile(temporary))
                {
                    byte[] buffer = new byte[1 << 16];
                    long total = 0;
                    int read;
                    while ((read = await ctx.Request.Body.ReadAsync(buffer, ctx.RequestAborted)) > 0)
                    {
                        total += read;
                        if (total > MaxImportBytes)
                            throw new EditRejected("too-large", "The archive is too large.");
                        await file.WriteAsync(buffer.AsMemory(0, read), ctx.RequestAborted);
                    }
                }
                // Checked before the game is closed, so a wrong file never interrupts anyone.
                DatabaseArchive.Verify(temporary, ctx.RequestAborted);
                await ReplaceDatabase(ctx, temporary);
            }
            finally
            {
                try { File.Delete(temporary); } catch (IOException) { }
            }
        }

        private static async Task ReplaceDatabase(HttpContext ctx, string archive)
        {
            await ArchiveGate.WaitAsync();
            try
            {
                await Write(ctx, async () =>
                {
                    ImportResult result;
                    bool swapping = false;
                    try
                    {
                        result = await DatabaseArchive.ImportAsync(Common.Common.db, archive, DatabaseBackups.DefaultDirectory, CancellationToken.None,
                            onSwap: () => swapping = true);
                    }
                    finally
                    {
                        // Once collections started to change, the server's caches are not to be trusted, even if the swap
                        // failed and the backup was put back. A failure before that changed nothing.
                        if (swapping)
                            DbMaintenance.RequireRestart();
                    }
                    // The history now describes another database's documents; its entries can no longer be undone.
                    DocumentEditor.MarkHistoryForeign(Common.Common.db);
                    await WriteJson(ctx, new
                    {
                        ok = true,
                        restartRequired = true,
                        backup = result.BackupPath is null ? null : Path.GetFileName(result.BackupPath),
                        collections = result.Imported.Collections.Count,
                        documents = result.Imported.DocumentCount,
                        platform = result.Imported.Platform,
                        created = result.Imported.CreatedUtc,
                    });
                });
            }
            finally
            {
                ArchiveGate.Release();
            }
        }

        private static async Task Backups(HttpContext ctx)
        {
            await WriteJson(ctx, new
            {
                ok = true,
                directory = DatabaseBackups.DefaultDirectory,
                items = DatabaseBackups.List(DatabaseBackups.DefaultDirectory).Select(b => new { name = b.Name, created = b.CreatedUtc, reason = b.Reason, bytes = b.Bytes }),
            });
        }

        private static async Task CreateBackup(HttpContext ctx)
        {
            await ArchiveGate.WaitAsync(ctx.RequestAborted);
            try
            {
                // Like an export: one consistent moment, so the game is closed while it is taken.
                await Exclusive(ctx, refuseAfterImport: false, async () =>
                {
                    BackupInfo backup = await DatabaseBackups.CreateAsync(Common.Common.db, DatabaseBackups.DefaultDirectory, "manual", ctx.RequestAborted);
                    await WriteJson(ctx, new { ok = true, name = backup.Name });
                });
            }
            finally
            {
                ArchiveGate.Release();
            }
        }

        private static async Task RestoreBackup(HttpContext ctx)
        {
            string path = DatabaseBackups.Resolve(DatabaseBackups.DefaultDirectory, RequiredQuery(ctx, "name"))
                ?? throw new EditRejected("not-found", "That backup does not exist.");
            DatabaseArchive.Verify(path, ctx.RequestAborted);
            await ReplaceDatabase(ctx, path);
        }

        private static async Task DeleteBackup(HttpContext ctx)
        {
            // Not while a restore or backup is using the files.
            await ArchiveGate.WaitAsync(ctx.RequestAborted);
            try
            {
                string path = DatabaseBackups.Resolve(DatabaseBackups.DefaultDirectory, RequiredQuery(ctx, "name"))
                    ?? throw new EditRejected("not-found", "That backup does not exist.");
                File.Delete(path);
                await WriteJson(ctx, new { ok = true });
            }
            finally
            {
                ArchiveGate.Release();
            }
        }
    }
}
