using System.Text.Json.Nodes;
using AscNet.Common.Database.Transfer;
using AscNet.GameServer.Game;

namespace AscNet.SDKServer.Controllers
{
    /// <summary>DLC Relink (DbTool/relink.js). Every write goes through the tool's write gate and is journaled; the steps live in <see cref="OfflineRelink"/>.</summary>
    public partial class DbToolController
    {
        private static void RegisterRelinkApi(WebApplication app)
        {
            Api(app, "GET", "/player/relink", async (ctx) =>
                await WriteJson(ctx, new { ok = true, relink = OfflineRelink.Read(QueryUid(ctx)) }));
            Api(app, "GET", "/player/relink/character", async (ctx) =>
            {
                int id = int.TryParse(RequiredQuery(ctx, "id"), out int value) ? value : throw new EditRejected("bad-number", "'id' must be a number.");
                await WriteJson(ctx, new { ok = true, character = OfflineRelink.ReadCharacter(QueryUid(ctx), id) });
            });
            Api(app, "GET", "/relink/equips/catalog", async (ctx) =>
                await WriteJson(ctx, new { ok = true, items = OfflineRelink.EquipCatalog() }));

            Api(app, "POST", "/player/relink/level", (ctx) => PlayerWrite(ctx, body =>
                OfflineRelink.SetLevel(Uid(body), RequiredInt(body, "id"), RequiredInt(body, "level"))));
            Api(app, "POST", "/player/relink/level/max", (ctx) => PlayerWrite(ctx, body =>
                OfflineRelink.MaxLevels(Uid(body), OptionalInt(body, "id"))));
            Api(app, "POST", "/player/relink/style", (ctx) => PlayerWrite(ctx, body =>
                OfflineRelink.SetStyle(Uid(body), RequiredInt(body, "id"), RequiredInt(body, "style"))));
            Api(app, "POST", "/player/relink/fight", (ctx) => PlayerWrite(ctx, body =>
                OfflineRelink.SetFightCharacter(Uid(body), RequiredInt(body, "id"))));
            Api(app, "POST", "/player/relink/talent", (ctx) => PlayerWrite(ctx, body =>
                OfflineRelink.SetTalent(Uid(body), RequiredInt(body, "id"), RequiredInt(body, "style"), RequiredInt(body, "talent"), RequiredInt(body, "level"))));
            Api(app, "POST", "/player/relink/talent/max", (ctx) => PlayerWrite(ctx, body =>
                OfflineRelink.MaxTalents(Uid(body), OptionalInt(body, "id"), OptionalInt(body, "style"))));
            Api(app, "POST", "/player/relink/talent/reset", (ctx) => PlayerWrite(ctx, body =>
                OfflineRelink.ResetTalents(Uid(body), RequiredInt(body, "id"), RequiredInt(body, "style"))));
            Api(app, "POST", "/player/relink/item", (ctx) => PlayerWrite(ctx, body =>
                OfflineRelink.SetItem(Uid(body), RequiredInt(body, "id"), RequiredInt(body, "count"))));
            Api(app, "POST", "/player/relink/items/fill", (ctx) => PlayerWrite(ctx, body => OfflineRelink.FillItems(Uid(body))));
            Api(app, "POST", "/player/relink/equip/add", (ctx) => PlayerWrite(ctx, body =>
                OfflineRelink.AddEquip(Uid(body), RequiredInt(body, "templateId"), OptionalInt(body, "count") ?? 1, OptionalInt(body, "level"))));
            Api(app, "POST", "/player/relink/equip/level", (ctx) => PlayerWrite(ctx, body =>
                OfflineRelink.SetEquipLevel(Uid(body), OptionalLong(body, "equipUid") ?? throw Missing("equipUid"), RequiredInt(body, "level"))));
            Api(app, "POST", "/player/relink/equip/max", (ctx) => PlayerWrite(ctx, body =>
                OfflineRelink.MaxEquips(Uid(body), OptionalBool(body, "all") == true ? null : EquipUids(body))));
            Api(app, "POST", "/player/relink/equip/lock", (ctx) => PlayerWrite(ctx, body =>
                OfflineRelink.LockEquips(Uid(body), EquipUids(body), OptionalBool(body, "locked") ?? throw Missing("locked"))));
            Api(app, "POST", "/player/relink/equip/discard", (ctx) => PlayerWrite(ctx, body =>
                OfflineRelink.DiscardEquips(Uid(body), EquipUids(body), OptionalBool(body, "on") ?? throw Missing("on"))));
            Api(app, "POST", "/player/relink/equip/remove", (ctx) => PlayerWrite(ctx, body =>
                OfflineRelink.RemoveEquips(Uid(body), EquipUids(body))));
            Api(app, "POST", "/player/relink/wear", (ctx) => PlayerWrite(ctx, body =>
                OfflineRelink.Wear(Uid(body), RequiredInt(body, "id"), RequiredInt(body, "slot"), OptionalLong(body, "equipUid") ?? throw Missing("equipUid"))));
            Api(app, "POST", "/player/relink/unwear", (ctx) => PlayerWrite(ctx, body =>
                OfflineRelink.Unwear(Uid(body), RequiredInt(body, "id"), RequiredInt(body, "slot"))));
            Api(app, "POST", "/player/relink/stage", (ctx) => PlayerWrite(ctx, body =>
                OfflineRelink.SetStage(Uid(body), RequiredInt(body, "level"), OptionalBool(body, "cleared") ?? throw Missing("cleared"))));
            Api(app, "POST", "/player/relink/stages/all", (ctx) => PlayerWrite(ctx, body => OfflineRelink.ClearAllStages(Uid(body))));
            Api(app, "POST", "/player/relink/ranking", (ctx) => PlayerWrite(ctx, body =>
                OfflineRelink.SetRanking(Uid(body), OptionalInt(body, "rank"), OptionalInt(body, "score"))));
            Api(app, "POST", "/player/relink/weekly/reset", (ctx) => PlayerWrite(ctx, body => OfflineRelink.ResetWeekly(Uid(body))));
            Api(app, "POST", "/player/relink/tutorial", (ctx) => PlayerWrite(ctx, body =>
                OfflineRelink.SetTutorial(Uid(body), OptionalBool(body, "finished") ?? throw Missing("finished"))));
            Api(app, "POST", "/player/relink/max", (ctx) => PlayerWrite(ctx, body => OfflineRelink.MaxEverything(Uid(body))));
        }

        /// <summary>Relink gear uids (64-bit), 1 to <see cref="GearEditor.MaxBatch"/> of them.</summary>
        private static List<long> EquipUids(JsonObject body)
        {
            if (body["uids"] is not JsonArray array)
                throw Missing("uids");
            if (array.Count > GearEditor.MaxBatch)
                throw new EditRejected("too-many", $"At most {GearEditor.MaxBatch} at once.");
            List<long> uids = new(array.Count);
            foreach (JsonNode? node in array)
            {
                if (node is JsonValue value && value.TryGetValue(out long id) && id > 0)
                    uids.Add(id);
                else
                    throw new EditRejected("bad-number", "'uids' must be positive gear numbers.");
            }
            return uids;
        }
    }
}
