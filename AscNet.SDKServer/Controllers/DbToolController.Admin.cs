using System.Text.Json.Nodes;
using AscNet.Common.Database.Transfer;

namespace AscNet.SDKServer.Controllers
{
    /// <summary>Stage records, account deletion and the server's own settings.</summary>
    public partial class DbToolController
    {
        private static void RegisterAdminApi(WebApplication app)
        {
            Api(app, "GET", "/player/stages", PlayerStages);
            Api(app, "GET", "/stages/search", (ctx) => WriteJson(ctx, new { ok = true, items = StageEditor.Search(ctx.Request.Query["q"].FirstOrDefault() ?? "") }));
            Api(app, "POST", "/player/stage", (ctx) => PlayerWrite(ctx, body =>
            {
                bool cleared = body["cleared"] is JsonValue value && value.TryGetValue(out bool flag) ? flag : throw Missing("cleared");
                StageEditor.SetStage(Uid(body), OptionalLong(body, "id") ?? throw Missing("id"), cleared, OptionalInt(body, "stars"));
                return null;
            }));
            Api(app, "POST", "/player/stages/chapter", (ctx) => PlayerWrite(ctx, body =>
                new { changed = StageEditor.ClearChapter(Uid(body), OptionalString(body, "chapter") ?? throw Missing("chapter")) }));
            Api(app, "POST", "/player/stages/all", (ctx) => PlayerWrite(ctx, body => new { records = StageEditor.ClearAll(Uid(body)) }));

            Api(app, "POST", "/accounts/delete", DeleteAccount);

            Api(app, "GET", "/settings", (ctx) => WriteJson(ctx, new { ok = true, settings = ServerSettings.Read() }));
            Api(app, "POST", "/settings", async (ctx) =>
            {
                JsonObject body = await ReadBody(ctx);
                await WriteJson(ctx, new { ok = true, restartNeeded = true, settings = ServerSettings.Update(body) });
            });
        }

        private static async Task PlayerStages(HttpContext ctx)
        {
            if (!long.TryParse(RequiredQuery(ctx, "uid"), out long uid))
                throw new EditRejected("bad-uid", "'uid' must be a number.");
            PlayerStagesView stages = StageEditor.Read(uid);
            // The player's screen shows one number (stages cleared); it asks without the stage lists.
            if (ctx.Request.Query["summary"] == "1")
                await WriteJson(ctx, new { ok = true, stages = new { stages.Uid, stages.HasStages, stages.Records, chapters = stages.Chapters.Select(c => new { c.Total, c.Cleared }) } });
            else
                await WriteJson(ctx, new { ok = true, stages });
        }

        private static async Task DeleteAccount(HttpContext ctx)
        {
            JsonObject body = await ReadBody(ctx);
            long uid = Uid(body);
            string? confirm = OptionalString(body, "confirm");
            await ArchiveGate.WaitAsync(ctx.RequestAborted);
            try
            {
                await Write(ctx, async () =>
                {
                    AccountDeletion result = await AccountEditor.DeleteAsync(Common.Common.db, uid, confirm, DatabaseBackups.DefaultDirectory, CancellationToken.None);
                    SDKServer.log.Info($"Database tool: account {uid} deleted (backup {result.Backup}).");
                    await WriteJson(ctx, new { ok = true, result });
                });
            }
            finally
            {
                ArchiveGate.Release();
            }
        }
    }
}
