using System.Text.Json.Nodes;
using AscNet.Common.Database.Transfer;
using AscNet.GameServer.Game;

namespace AscNet.SDKServer.Controllers
{
    /// <summary>Items added one by one, mail with attachments, and cosmetics (medals, nameplates, portraits, outfits…).</summary>
    public partial class DbToolController
    {
        private static void RegisterGrantApi(WebApplication app)
        {
            Api(app, "POST", "/player/items/add", (ctx) => PlayerWrite(ctx, body =>
                OfflineGrants.AddItems(Uid(body), Goods(body, "items"))));

            Api(app, "GET", "/player/mails", async (ctx) =>
                await WriteJson(ctx, new { ok = true, mails = OfflineGrants.Mails(QueryUid(ctx)) }));
            Api(app, "POST", "/player/mail", (ctx) => PlayerWrite(ctx, body => new
            {
                id = OfflineGrants.SendMail(Uid(body), OptionalString(body, "sender"), OptionalString(body, "title") ?? throw Missing("title"),
                    OptionalString(body, "content") ?? "", OptionalInt(body, "days") ?? 0, Goods(body, "goods", allowEmpty: true)),
            }));
            Api(app, "POST", "/player/mail/delete", (ctx) => PlayerWrite(ctx, body =>
            {
                OfflineGrants.DeleteMail(Uid(body), OptionalString(body, "id") ?? throw Missing("id"));
                return null;
            }));

            Api(app, "GET", "/cosmetics/catalog", async (ctx) =>
                await WriteJson(ctx, new { ok = true, items = OfflineGrants.CosmeticCatalog(RequiredQuery(ctx, "kind")) }));
            Api(app, "GET", "/player/cosmetics", async (ctx) =>
                await WriteJson(ctx, new { ok = true, owned = OfflineGrants.OwnedCosmetics(QueryUid(ctx)) }));
            Api(app, "POST", "/player/cosmetic", (ctx) => PlayerWrite(ctx, body =>
                OfflineGrants.Unlock(Uid(body), OptionalString(body, "kind") ?? throw Missing("kind"), All(body) ? null : RequiredInt(body, "id"),
                    OptionalInt(body, "count") ?? 1)));
            Api(app, "POST", "/player/cosmetic/remove", (ctx) => PlayerWrite(ctx, body =>
            {
                OfflineGrants.RemoveCosmetic(Uid(body), OptionalString(body, "kind") ?? throw Missing("kind"), RequiredInt(body, "id"));
                return null;
            }));
        }

        private static long QueryUid(HttpContext ctx) => long.TryParse(RequiredQuery(ctx, "uid"), out long uid)
            ? uid
            : throw new EditRejected("bad-uid", "'uid' must be a number.");

        private static bool All(JsonObject body) => body["all"] is JsonValue value && value.TryGetValue(out bool all) && all;

        /// <summary>A list of <c>{ id, count }</c>, as the add-items form and the mail form send it.</summary>
        private static List<(int Id, int Count)> Goods(JsonObject body, string name, bool allowEmpty = false)
        {
            if (body[name] is not JsonArray array)
                return allowEmpty ? [] : throw Missing(name);
            List<(int Id, int Count)> goods = [];
            foreach (JsonNode? node in array)
            {
                if (node is not JsonObject entry)
                    throw new EditRejected("bad-number", $"Each entry of '{name}' is an id and a count.");
                goods.Add((RequiredInt(entry, "id"), OptionalInt(entry, "count") ?? 1));
            }
            return goods;
        }
    }
}
