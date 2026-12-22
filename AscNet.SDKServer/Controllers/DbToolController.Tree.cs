using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AscNet.Common.Database.Transfer;
using MongoDB.Bson;

namespace AscNet.SDKServer.Controllers
{
    /// <summary>"All data" on the player page: every document the server keeps for a player, field by field (see <see cref="DataTree"/>).</summary>
    public partial class DbToolController
    {
        /// <summary>The schema of the player document is large; leaving out empty parts keeps it a fraction of the size.</summary>
        private static readonly JsonSerializerOptions SchemaJson = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        };

        private static void RegisterTreeApi(WebApplication app)
        {
            Api(app, "GET", "/tree/documents", async ctx =>
            {
                if (!long.TryParse(RequiredQuery(ctx, "uid"), out long uid))
                    throw new EditRejected("bad-uid", "'uid' must be a number.");
                await WriteJson(ctx, new { ok = true, items = DataTree.Documents(uid) });
            });
            Api(app, "GET", "/tree/schema", async ctx =>
            {
                SchemaView schema = DataTree.Schema(RequiredQuery(ctx, "c"));
                ctx.Response.ContentType = "application/json; charset=utf-8";
                await ctx.Response.WriteAsync(JsonSerializer.Serialize(new { ok = true, schema }, SchemaJson));
            });
            Api(app, "GET", "/tree/doc", async ctx =>
            {
                (string json, string version, IReadOnlyList<string> hidden) = DataTree.Read(RequiredQuery(ctx, "c"), DocumentEditor.ParseValue(RequiredQuery(ctx, "id")));
                await WriteJson(ctx, new { ok = true, json, version, hidden });
            });
            Api(app, "GET", "/tree/names", async ctx =>
            {
                string kind = RequiredQuery(ctx, "kind");
                IEnumerable<long> ids = RequiredQuery(ctx, "ids").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(s => long.TryParse(s, out long id) ? id : throw new EditRejected("bad-number", "'ids' are numbers."));
                await WriteJson(ctx, new { ok = true, names = DataTree.Names(kind, ids).ToDictionary(p => p.Key.ToString(), p => p.Value) });
            });
            Api(app, "POST", "/tree/apply", async ctx =>
            {
                JsonObject body = await ReadBody(ctx);
                string collection = OptionalString(body, "c") ?? throw Missing("c");
                BsonValue id = DocumentEditor.ParseValue(OptionalString(body, "id") ?? throw Missing("id"));
                string? version = OptionalString(body, "version");
                List<DataTree.TreeOp> ops = DataTree.ParseOps(body["ops"] as JsonArray);
                await Write(ctx, async () =>
                {
                    DataTree.TreeSaved saved = DataTree.Apply(collection, id, version, ops);
                    await WriteJson(ctx, new { ok = true, json = saved.Json, version = saved.Version, hidden = saved.Hidden });
                });
            });
        }
    }
}
