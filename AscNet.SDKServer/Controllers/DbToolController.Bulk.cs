using AscNet.Common.Database.Transfer;
using AscNet.GameServer.Game;

namespace AscNet.SDKServer.Controllers
{
    /// <summary>
    /// Bulk actions (<see cref="BulkActions"/>): the list with what each would change now, a preview of one action that
    /// changes nothing, and the action itself as one undoable step.
    /// </summary>
    public partial class DbToolController
    {
        private static void RegisterBulkApi(WebApplication app)
        {
            Api(app, "GET", "/bulk", async (ctx) =>
                await WriteJson(ctx, new { ok = true, actions = BulkActions.Overview(QueryUid(ctx)) }));
            Api(app, "GET", "/bulk/preview", async (ctx) =>
                await WriteJson(ctx, new { ok = true, report = BulkActions.Preview(QueryUid(ctx), BulkAction(ctx.Request.Query["action"].ToString())) }));
            Api(app, "POST", "/bulk", (ctx) => PlayerWrite(ctx, body =>
            {
                BulkActions.Applied applied = BulkActions.Apply(Uid(body), BulkAction(OptionalString(body, "action")));
                return new { changed = applied.Report.Changes, applied.Documents, applied.Report };
            }));
        }

        private static string BulkAction(string? value) =>
            string.IsNullOrWhiteSpace(value) ? throw Missing("action") : value.Trim();
    }
}
