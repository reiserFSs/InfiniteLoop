using System.Text.Json.Nodes;
using AscNet.Common.Database.Transfer;
using AscNet.GameServer.Game;
using MongoDB.Bson;

namespace AscNet.SDKServer.Controllers
{
    /// <summary>Story, theatre, event and minigame modes with their own editor screens (see <see cref="OfflineModes"/>).</summary>
    public partial class DbToolController
    {
        private static void RegisterEventModesApi(WebApplication app)
        {
            Api(app, "GET", "/player/mode", async (ctx) =>
                await WriteJson(ctx, new { ok = true, mode = OfflineModes.Read(QueryUid(ctx), RequiredQuery(ctx, "mode")) }));
            Api(app, "POST", "/player/mode/set", (ctx) => PlayerWrite(ctx, body =>
                OfflineModes.Set(Uid(body), ModeKey(body), OptionalString(body, "field") ?? throw Missing("field"), Bson(body["value"]))));
            Api(app, "POST", "/player/mode/entry", (ctx) => PlayerWrite(ctx, body =>
            {
                string id = body["id"] is JsonValue v && (v.TryGetValue(out long n) ? n.ToString() : v.TryGetValue(out string? s) ? s : null) is string text
                    ? text : throw Missing("id");
                bool remove = body["remove"] is JsonValue r && r.TryGetValue(out bool b) && b;
                BsonDocument? values = body["values"] is JsonObject o ? BsonDocument.Parse(o.ToJsonString()) : null;
                return OfflineModes.SetEntry(Uid(body), ModeKey(body), OptionalString(body, "field") ?? throw Missing("field"), id, values, remove);
            }));
            Api(app, "POST", "/player/mode/reset", (ctx) => PlayerWrite(ctx, body => OfflineModes.Reset(Uid(body), ModeKey(body))));
        }

        private static string ModeKey(JsonObject body) => OptionalString(body, "mode") ?? throw Missing("mode");

        /// <summary>A JSON value from the page as a BSON value (numbers, yes/no, lists of numbers).</summary>
        private static BsonValue Bson(JsonNode? node)
        {
            if (node is null)
                throw Missing("value");
            return BsonDocument.Parse("{\"v\":" + node.ToJsonString() + "}")["v"];
        }
    }
}
