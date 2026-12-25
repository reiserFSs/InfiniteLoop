using System.Text.Json.Nodes;
using AscNet.Common.Database.Transfer;
using AscNet.GameServer.Game;

namespace AscNet.SDKServer.Controllers
{
    /// <summary>The player page: table names for ids, one player's data, and edits made through the server's own helpers.</summary>
    public partial class DbToolController
    {
        private static void RegisterPlayerApi(WebApplication app)
        {
            Api(app, "GET", "/catalog", Catalog);
            Api(app, "GET", "/player", Player);
            Api(app, "POST", "/player/profile", (ctx) => PlayerWrite(ctx, body =>
            {
                PlayerEditor.SetProfile(Uid(body), OptionalString(body, "name"), OptionalString(body, "sign"),
                    OptionalLong(body, "level"), OptionalLong(body, "honorLevel"));
                return null;
            }));
            Api(app, "POST", "/player/item", (ctx) => PlayerWrite(ctx, body =>
            {
                long uid = Uid(body);
                int id = RequiredInt(body, "id");
                long count = OptionalLong(body, "count") ?? throw Missing("count");
                // A coating is a ticket for a weapon fashion: a positive count unlocks the fashion, as a reward does.
                if (PlayerEditor.IsCoatingItem(id) && count > 0)
                    return new { coating = true, unlocked = OfflinePlayerBuild.UnlockCoating(uid, id).Changed > 0 };
                return new { count = PlayerEditor.SetItemCount(uid, id, count) };
            }));
            Api(app, "POST", "/player/item/remove", (ctx) => PlayerWrite(ctx, body =>
            {
                PlayerEditor.RemoveItem(Uid(body), RequiredInt(body, "id"));
                return null;
            }));
            Api(app, "POST", "/player/character", (ctx) => PlayerWrite(ctx, body =>
            {
                PlayerEditor.AddCharacter(Uid(body), RequiredInt(body, "id"));
                return null;
            }));
            Api(app, "POST", "/player/character/set", (ctx) => PlayerWrite(ctx, body =>
            {
                PlayerEditor.SetCharacter(Uid(body), RequiredInt(body, "id"), OptionalInt(body, "level"), OptionalInt(body, "quality"),
                    OptionalInt(body, "grade"));
                return null;
            }));
            Api(app, "POST", "/player/equip", (ctx) => PlayerWrite(ctx, body =>
                new { equipId = PlayerEditor.AddEquip(Uid(body), RequiredInt(body, "id")) }));
            Api(app, "POST", "/player/equip/set", (ctx) => PlayerWrite(ctx, body =>
            {
                PlayerEditor.SetEquip(Uid(body), (uint)RequiredInt(body, "equipId"), OptionalInt(body, "level"), OptionalInt(body, "breakthrough"));
                return null;
            }));
            Api(app, "POST", "/player/equip/remove", (ctx) => PlayerWrite(ctx, body =>
            {
                PlayerEditor.RemoveEquip(Uid(body), (uint)RequiredInt(body, "equipId"));
                return null;
            }));

            // Build-up steps: the same steps as the in-game /character, /equip and /item commands.
            Api(app, "POST", "/player/character/max", (ctx) => PlayerWrite(ctx, body =>
                OfflinePlayerBuild.MaxCharacters(Uid(body), OptionalId(body, "id"))));
            Api(app, "POST", "/player/character/all", (ctx) => PlayerWrite(ctx, body => OfflinePlayerBuild.AddAllCharacters(Uid(body))));
            Api(app, "POST", "/player/equip/max", (ctx) => PlayerWrite(ctx, body =>
                OfflinePlayerBuild.MaxEquips(Uid(body), OptionalId(body, "equipId"))));
            Api(app, "POST", "/player/equip/all", (ctx) => PlayerWrite(ctx, body => OfflinePlayerBuild.AddAllEquips(Uid(body))));
            Api(app, "POST", "/player/item/all", (ctx) => PlayerWrite(ctx, body => OfflinePlayerBuild.AddAllItems(Uid(body))));
            Api(app, "POST", "/player/fashion", (ctx) => PlayerWrite(ctx, body =>
                OfflinePlayerBuild.UnlockFashion(Uid(body), RequiredInt(body, "id"))));
        }

        private static async Task Catalog(HttpContext ctx)
        {
            string kind = RequiredQuery(ctx, "kind");
            await WriteJson(ctx, new { ok = true, kind, items = PlayerEditor.Catalog(kind) });
        }

        private static async Task Player(HttpContext ctx)
        {
            if (!long.TryParse(RequiredQuery(ctx, "uid"), out long uid))
                throw new EditRejected("bad-uid", "'uid' must be a number.");
            await WriteJson(ctx, new { ok = true, player = PlayerEditor.Read(uid, withEquips: ctx.Request.Query["equips"] != "0") });
            WarmMissions(uid);
        }

        /// <summary>Reads the body first, so a malformed request is refused without closing the game.</summary>
        private static async Task PlayerWrite(HttpContext ctx, Func<JsonObject, object?> change)
        {
            JsonObject body = await ReadBody(ctx);
            await Write(ctx, async () =>
            {
                object? result = change(body);
                await WriteJson(ctx, new { ok = true, result });
            });
        }

        private static EditRejected Missing(string name) => new("missing", $"'{name}' is required.");

        private static long Uid(JsonObject body) => OptionalLong(body, "uid") ?? throw Missing("uid");

        private static uint? OptionalId(JsonObject body, string name) =>
            OptionalInt(body, name) is not int id ? null : id > 0 ? (uint)id : throw new EditRejected("bad-number", $"'{name}' must be a positive id.");

        private static int RequiredInt(JsonObject body, string name) => OptionalInt(body, name) ?? throw Missing(name);

        private static int? OptionalInt(JsonObject body, string name)
        {
            long? value = OptionalLong(body, name);
            return value is null ? null : value is >= int.MinValue and <= int.MaxValue ? (int)value : throw new EditRejected("bad-number", $"'{name}' is out of range.");
        }

        private static long? OptionalLong(JsonObject body, string name)
        {
            if (body[name] is not JsonValue value)
                return null;
            if (value.TryGetValue(out long number))
                return number;
            if (value.TryGetValue(out double real) && Math.Floor(real) == real && real is >= long.MinValue and <= long.MaxValue)
                return (long)real;
            if (value.TryGetValue(out string? text) && long.TryParse(text.Trim(), out long parsed))
                return parsed;
            throw new EditRejected("bad-number", $"'{name}' must be a whole number.");
        }

        private static string? OptionalString(JsonObject body, string name)
        {
            if (body[name] is not JsonValue value)
                return null;
            return value.TryGetValue(out string? text) ? text : throw new EditRejected("bad-text", $"'{name}' must be text.");
        }
    }
}
