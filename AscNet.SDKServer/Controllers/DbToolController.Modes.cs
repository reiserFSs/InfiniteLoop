using AscNet.GameServer.Game;

namespace AscNet.SDKServer.Controllers
{
    /// <summary>
    /// Border Pact, Norman Revival Plan, Clash Reflection, Overclock Simulation and Boss Inshot (DbTool/modes.js). Every write
    /// goes through the tool's write gate and is journaled; the steps themselves live in <see cref="OfflineContentModes"/>.
    /// </summary>
    public partial class DbToolController
    {
        private static void RegisterModesApi(WebApplication app)
        {
            Api(app, "GET", "/player/modes", async (ctx) =>
                await WriteJson(ctx, new { ok = true, modes = OfflineContentModes.Read(QueryUid(ctx)) }));
            Api(app, "POST", "/player/awareness/clear", (ctx) => PlayerWrite(ctx, body =>
                OfflineContentModes.AwarenessClear(Uid(body), OptionalBool(body, "all") == true ? null : RequiredInt(body, "chapter"))));
            Api(app, "POST", "/player/awareness/reset", (ctx) => PlayerWrite(ctx, body =>
                OfflineContentModes.AwarenessReset(Uid(body), RequiredInt(body, "chapter"))));
            Api(app, "POST", "/player/awareness/garrison", (ctx) => PlayerWrite(ctx, body =>
                OfflineContentModes.AwarenessGarrison(Uid(body), RequiredInt(body, "chapter"), OptionalLong(body, "character") ?? throw Missing("character"))));
            Api(app, "POST", "/player/awareness/stage/reset", (ctx) => PlayerWrite(ctx, body =>
                OfflineContentModes.AwarenessResetStage(Uid(body), RequiredInt(body, "chapter"), RequiredInt(body, "stage"))));
            Api(app, "POST", "/player/stronghold/set", (ctx) => PlayerWrite(ctx, body =>
                OfflineContentModes.StrongholdSet(Uid(body), OptionalString(body, "field") ?? throw Missing("field"), RequiredInt(body, "value"))));
            Api(app, "POST", "/player/stronghold/reset", (ctx) => PlayerWrite(ctx, body =>
                OfflineContentModes.StrongholdReset(Uid(body), RequiredInt(body, "group"), OptionalInt(body, "stage"))));
            Api(app, "POST", "/player/transfinite/end", (ctx) => PlayerWrite(ctx, body => OfflineContentModes.TransfiniteEndRun(Uid(body))));
            Api(app, "POST", "/player/transfinite/best/remove", (ctx) => PlayerWrite(ctx, body =>
                OfflineContentModes.TransfiniteRemoveBest(Uid(body), RequiredInt(body, "group"))));
            Api(app, "POST", "/player/tower/step", (ctx) => PlayerWrite(ctx, body =>
                OfflineContentModes.TowerStep(Uid(body), RequiredInt(body, "chapter"), OptionalString(body, "step") ?? throw Missing("step"))));
            Api(app, "POST", "/player/inshot/teach", (ctx) => PlayerWrite(ctx, body =>
                OfflineContentModes.InshotTeach(Uid(body), OptionalBool(body, "passed") ?? throw Missing("passed"))));
        }
    }
}
