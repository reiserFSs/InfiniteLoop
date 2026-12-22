using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Features;
using AscNet.Common.Database;
using AscNet.Common.Database.Transfer;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AscNet.SDKServer.Controllers
{
    /// <summary>
    /// Conveniences: one player's save as a file (to move it between phone and PC), saved item sets, the automatic backup,
    /// and undoing the last write from the page's toast (the change group each write reports in <c>X-DbTool-Group</c>).
    /// </summary>
    public partial class DbToolController
    {
        public const string PresetCollection = "dbtool_presets";
        public const int MaxPresetItems = 200;
        public const int MaxPresets = 100;
        private const string GroupHeader = "X-DbTool-Group";

        private static void RegisterConvenienceApi(WebApplication app)
        {
            Api(app, "GET", "/player/export", ExportPlayer);
            Api(app, "POST", "/player/import", ImportPlayer);
            Api(app, "GET", "/presets/items", ListItemSets);
            Api(app, "POST", "/presets/items", SaveItemSet);
            Api(app, "DELETE", "/presets/items", DeleteItemSet);
            Api(app, "GET", "/backups/auto", AutoBackupStatus);
            Api(app, "POST", "/backups/auto", SaveAutoBackup);
        }

        /// <summary>Tells the page which change group a write recorded, once the reply starts, so its toast can undo it.</summary>
        private static void ReportGroup(HttpContext ctx)
        {
            if (DocumentEditor.CurrentGroupId is not ObjectId group)
                return;
            ctx.Response.OnStarting(() =>
            {
                if (ctx.Response.StatusCode == 200 && DocumentEditor.EntryOfGroup(Common.Common.db, group) is not null)
                    ctx.Response.Headers[GroupHeader] = group.ToString();
                return Task.CompletedTask;
            });
        }

        // ---- one player's save as a file ----

        private static async Task ExportPlayer(HttpContext ctx)
        {
            long uid = QueryUid(ctx);
            byte[]? bytes = null;
            string? file = null;
            // One consistent moment, like a whole-database export: the game is closed while it is read.
            await Exclusive(ctx, refuseAfterImport: false, () =>
            {
                (bytes, file) = PlayerArchive.Export(Common.Common.db, uid);
                return Task.CompletedTask;
            });
            if (bytes is null)
                return;
            ctx.Response.ContentType = "application/octet-stream";
            ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"{file}\"";
            ctx.Response.ContentLength = bytes.Length;
            await ctx.Response.Body.WriteAsync(bytes, ctx.RequestAborted);
        }

        private static async Task ImportPlayer(HttpContext ctx)
        {
            if (ctx.Request.ContentLength is > PlayerArchive.MaxBytes)
                throw new EditRejected("too-large", "The player file is too large.");
            if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = PlayerArchive.MaxBytes;
            string mode = ctx.Request.Query["mode"].FirstOrDefault() ?? "new";
            long? target = ctx.Request.Query["target"].FirstOrDefault() is { Length: > 0 } t
                ? long.TryParse(t, out long parsed) ? parsed : throw new EditRejected("bad-uid", "'target' must be a number.")
                : null;
            string? username = ctx.Request.Query["username"].FirstOrDefault() is { Length: > 0 } u ? u : null;
            using MemoryStream body = new();
            byte[] buffer = new byte[1 << 16];
            int read;
            while ((read = await ctx.Request.Body.ReadAsync(buffer, ctx.RequestAborted)) > 0)
            {
                if (body.Length + read > PlayerArchive.MaxBytes)
                    throw new EditRejected("too-large", "The player file is too large.");
                body.Write(buffer, 0, read);
            }
            byte[] archive = body.ToArray();
            // Checked before the game is closed, so a wrong file never interrupts anyone.
            PlayerArchive.Read(archive);
            await ArchiveGate.WaitAsync(ctx.RequestAborted);
            try
            {
                await Write(ctx, async () =>
                {
                    PlayerImportResult result = await PlayerArchive.ImportAsync(Common.Common.db, archive, mode, target, username,
                        DatabaseBackups.DefaultDirectory, ctx.RequestAborted);
                    await WriteJson(ctx, new { ok = true, imported = result });
                });
            }
            finally
            {
                ArchiveGate.Release();
            }
        }

        // ---- item sets ----

        private static async Task ListItemSets(HttpContext ctx)
        {
            JsonArray items = new();
            foreach (BsonDocument set in Common.Common.db.GetCollection<BsonDocument>(PresetCollection)
                         .Find(new BsonDocument("kind", "items")).Sort(new BsonDocument("name", 1)).ToList())
            {
                JsonArray goods = new();
                foreach (BsonValue item in set.GetValue("items", new BsonArray()).AsBsonArray)
                    if (item is BsonDocument d)
                        goods.Add(new JsonObject { ["id"] = d.GetValue("id", 0).ToInt32(), ["count"] = d.GetValue("count", 1).ToInt32() });
                items.Add(new JsonObject { ["id"] = set["_id"].ToString(), ["name"] = set.GetValue("name", "").ToString(), ["items"] = goods });
            }
            await WriteJson(ctx, new { ok = true, items });
        }

        private static async Task SaveItemSet(HttpContext ctx)
        {
            JsonObject body = await ReadBody(ctx);
            string name = (OptionalString(body, "name") ?? throw Missing("name")).Trim();
            if (name.Length is < 1 or > 32 || name.Any(char.IsControl))
                throw new EditRejected("bad-name", "A set's name is 1 to 32 characters.");
            List<(int Id, int Count)> goods = Goods(body, "items");
            if (goods.Count is < 1 or > MaxPresetItems)
                throw new EditRejected("bad-number", $"A set holds 1 to {MaxPresetItems} items.");
            BsonArray items = new();
            foreach ((int id, int count) in goods.GroupBy(g => g.Id).Select(g => (g.Key, g.Last().Count)))
            {
                if (!Inventory.IsValidClientItemId(id))
                    throw new EditRejected("bad-item", $"There is no item {id}.");
                if (count is < 1 or > 999_999_999)
                    throw new EditRejected("bad-number", "A count is 1 to 999,999,999.");
                items.Add(new BsonDocument { { "id", id }, { "count", count } });
            }
            IMongoCollection<BsonDocument> sets = Common.Common.db.GetCollection<BsonDocument>(PresetCollection);
            ObjectId setId;
            if (OptionalString(body, "id") is { Length: > 0 } existing)
            {
                if (!ObjectId.TryParse(existing, out setId) || sets.ReplaceOne(new BsonDocument { { "_id", setId }, { "kind", "items" } },
                        new BsonDocument { { "_id", setId }, { "kind", "items" }, { "name", name }, { "items", items } }).MatchedCount == 0)
                    throw new EditRejected("not-found", "That set no longer exists.");
            }
            else
            {
                if (sets.CountDocuments(new BsonDocument("kind", "items")) >= MaxPresets)
                    throw new EditRejected("too-many", $"Keep at most {MaxPresets} sets; delete one first.");
                setId = ObjectId.GenerateNewId();
                sets.InsertOne(new BsonDocument { { "_id", setId }, { "kind", "items" }, { "name", name }, { "items", items } });
            }
            await WriteJson(ctx, new { ok = true, id = setId.ToString() });
        }

        private static async Task DeleteItemSet(HttpContext ctx)
        {
            if (!ObjectId.TryParse(RequiredQuery(ctx, "id"), out ObjectId id))
                throw new EditRejected("not-found", "That set no longer exists.");
            Common.Common.db.GetCollection<BsonDocument>(PresetCollection).DeleteOne(new BsonDocument { { "_id", id }, { "kind", "items" } });
            await WriteJson(ctx, new { ok = true });
        }

        // ---- automatic backup ----

        private static async Task AutoBackupStatus(HttpContext ctx)
        {
            AutoBackupSettings settings = AutoBackup.Load();
            DateTime? last = AutoBackup.LastBackupUtc(DatabaseBackups.DefaultDirectory);
            await WriteJson(ctx, new
            {
                ok = true,
                settings,
                last,
                next = AutoBackup.NextUtc(settings, last, DateTime.UtcNow),
                autoCount = DatabaseBackups.List(DatabaseBackups.DefaultDirectory).Count(b => b.Reason == AutoBackup.Reason),
            });
        }

        private static async Task SaveAutoBackup(HttpContext ctx)
        {
            JsonObject body = await ReadBody(ctx);
            AutoBackupSettings current = AutoBackup.Load();
            bool enabled = body["enabled"] is JsonValue e && e.TryGetValue(out bool on) ? on : current.Enabled;
            AutoBackupSettings settings = AutoBackup.Save(new AutoBackupSettings(enabled, OptionalInt(body, "hours") ?? current.Hours,
                OptionalInt(body, "keep") ?? current.Keep));
            // Fewer to keep takes effect at once, under the archive lock like any change to the backup files.
            await ArchiveGate.WaitAsync(ctx.RequestAborted);
            try
            {
                DatabaseBackups.PruneReason(DatabaseBackups.DefaultDirectory, AutoBackup.Reason, settings.Keep);
            }
            finally
            {
                ArchiveGate.Release();
            }
            await WriteJson(ctx, new { ok = true, settings });
        }

        /// <summary>
        /// Takes the automatic backup when one is due and nothing stands in the way: no other write or archive work running,
        /// nobody playing (a backup is one consistent moment) and no restart pending. Returns the backup's name, or null.
        /// </summary>
        public static async Task<string?> TryAutoBackupAsync(DateTime nowUtc, CancellationToken ct = default)
        {
            AutoBackupSettings settings = AutoBackup.Load();
            if (!AutoBackup.Due(settings, AutoBackup.LastBackupUtc(DatabaseBackups.DefaultDirectory), nowUtc) || DbMaintenance.RestartRequired)
                return null;
            if (!await ArchiveGate.WaitAsync(0, ct))
                return null;
            try
            {
                if (!await WriteGate.WaitAsync(0, ct))
                    return null;
                try
                {
                    using IDisposable? closed = DbMaintenance.TryBegin(ActiveSessions);
                    if (closed is null)
                        return null;
                    BackupInfo backup = await DatabaseBackups.CreateAsync(Common.Common.db, DatabaseBackups.DefaultDirectory, AutoBackup.Reason, ct);
                    DatabaseBackups.PruneReason(DatabaseBackups.DefaultDirectory, AutoBackup.Reason, settings.Keep);
                    return backup.Name;
                }
                finally
                {
                    WriteGate.Release();
                }
            }
            finally
            {
                ArchiveGate.Release();
            }
        }

        /// <summary>Checks soon after start, then every quarter of an hour, for as long as the server runs.</summary>
        private static void StartAutoBackups()
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5));
                while (true)
                {
                    try
                    {
                        if (await TryAutoBackupAsync(DateTime.UtcNow) is { } name)
                            SDKServer.log.Info($"Database tool: automatic backup {name}");
                    }
                    catch (Exception ex)
                    {
                        SDKServer.log.Warn($"Database tool: automatic backup failed: {ex.GetType().Name}: {ex.Message}");
                    }
                    await Task.Delay(TimeSpan.FromMinutes(15));
                }
            });
        }
    }
}
