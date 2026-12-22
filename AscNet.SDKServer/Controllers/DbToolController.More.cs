using System.Text.Json.Nodes;
using AscNet.Common.Database.Transfer;
using AscNet.GameServer.Game;

namespace AscNet.SDKServer.Controllers
{
    /// <summary>The player page's look, sign-in, research pity and battle pass editors.</summary>
    public partial class DbToolController
    {
        private static void RegisterMoreApi(WebApplication app)
        {
            Api(app, "GET", "/player/more", async (ctx) =>
                await WriteJson(ctx, new { ok = true, more = OfflinePlayerMore.Read(QueryUid(ctx)) }));
            Api(app, "POST", "/player/look", (ctx) => PlayerWrite(ctx, body => OfflinePlayerMore.SetLook(Uid(body), new OfflinePlayerMore.LookChange(
                OptionalLong(body, "headPortraitId"), OptionalLong(body, "headFrameId"), OptionalLong(body, "medalId"), OptionalLong(body, "chatBoardId"),
                OptionalInt(body, "assistCharacterId"), OptionalInt(body, "birthdayMonth"), OptionalInt(body, "birthdayDay"), OptionalLong(body, "gender"),
                OptionalInt(body, "backgroundId"), OptionalInt(body, "mainUiSkinId")))));
            Api(app, "POST", "/player/signin/reopen", (ctx) => PlayerWrite(ctx, body =>
                OfflinePlayerMore.ReopenSignIn(Uid(body), RequiredInt(body, "id"))));
            Api(app, "POST", "/player/pity", (ctx) => PlayerWrite(ctx, body =>
                OfflinePlayerMore.SetPity(Uid(body), RequiredInt(body, "id"), OptionalInt(body, "misses"), OptionalInt(body, "lowerMisses"),
                    OptionalBool(body, "guaranteed"))));
            Api(app, "POST", "/player/passport/level", (ctx) => PlayerWrite(ctx, body =>
                OfflinePlayerMore.SetPassportLevel(Uid(body), RequiredInt(body, "level"))));
            Api(app, "POST", "/player/passport/tier", (ctx) => PlayerWrite(ctx, body =>
                OfflinePlayerMore.UnlockPassportTier(Uid(body), RequiredInt(body, "id"))));
            Api(app, "POST", "/player/passport/reset", (ctx) => PlayerWrite(ctx, body =>
                OfflinePlayerMore.ResetPassportClaims(Uid(body), RequiredInt(body, "id"))));
        }

        private static bool? OptionalBool(JsonObject body, string name)
        {
            if (body[name] is not JsonValue value)
                return null;
            return value.TryGetValue(out bool flag) ? flag : throw new EditRejected("bad-flag", $"'{name}' must be true or false.");
        }
    }
}
