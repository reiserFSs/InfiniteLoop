using System.Text.Json.Nodes;
using AscNet.Common.Database.Transfer;
using AscNet.GameServer.Game;

namespace AscNet.SDKServer.Controllers
{
    /// <summary>The player page's missions, dormitory, teams, friends, research records and guild screens.</summary>
    public partial class DbToolController
    {
        private static int missionsWarmed;

        /// <summary>The background build of the missions screen started by the first player screen, if any (tests wait on it).</summary>
        internal static Task? MissionsWarmup { get; private set; }

        /// <summary>
        /// The first build of the missions screen after a start reads the game's task tables and compiles their code, most of
        /// a second, longer on a phone. The first player screen starts it in the background on a copy of that player's data
        /// that is never saved, so the missions screen opens at its usual speed. Not while someone plays: the game is busy
        /// then, and the missions screen cannot open anyway.
        /// </summary>
        private static void WarmMissions(long uid)
        {
            if (ActiveSessions() > 0 || DbMaintenance.RestartRequired || Interlocked.Exchange(ref missionsWarmed, 1) == 1)
                return;
            using (ExecutionContext.SuppressFlow())
                MissionsWarmup = Task.Run(() =>
                {
                    try
                    {
                        OfflinePlayerRest.WarmMissions(uid);
                    }
                    catch (Exception ex)
                    {
                        // Only a head start: the screen builds everything itself when it opens.
                        SDKServer.log.Warn($"Database tool: missions warm-up failed: {ex.GetType().Name}: {ex.Message}");
                    }
                });
        }

        private static void RegisterRestApi(WebApplication app)
        {
            // Reading missions runs the game's own daily and weekly reset, which saves, so it goes through the write gate.
            Api(app, "GET", "/player/missions", (ctx) => Write(ctx, async () =>
                await WriteJson(ctx, new
                {
                    ok = true,
                    missions = OfflinePlayerRest.Missions(QueryUid(ctx), ctx.Request.Query["kind"].FirstOrDefault() ?? "daily",
                        ctx.Request.Query["filter"].FirstOrDefault(), ctx.Request.Query["q"].FirstOrDefault()),
                })));
            Api(app, "POST", "/player/missions/claim", (ctx) => PlayerWrite(ctx, body => OfflinePlayerRest.ClaimMission(Uid(body), RequiredInt(body, "id"))));
            Api(app, "POST", "/player/missions/claim-all", (ctx) => PlayerWrite(ctx, body =>
                OfflinePlayerRest.ClaimAllMissions(Uid(body), OptionalString(body, "kind") ?? throw Missing("kind"))));
            Api(app, "POST", "/player/missions/achieve", (ctx) => PlayerWrite(ctx, body => OfflinePlayerRest.AchieveMission(Uid(body), RequiredInt(body, "id"))));
            Api(app, "POST", "/player/missions/mark-claimed", (ctx) => PlayerWrite(ctx, body => OfflinePlayerRest.MarkMissionClaimed(Uid(body), RequiredInt(body, "id"))));
            Api(app, "POST", "/player/missions/unclaim", (ctx) => PlayerWrite(ctx, body => OfflinePlayerRest.UnclaimMission(Uid(body), RequiredInt(body, "id"))));
            Api(app, "POST", "/player/activeness", (ctx) => PlayerWrite(ctx, body =>
                OfflinePlayerRest.SetActiveness(Uid(body), RequiredInt(body, "type"), RequiredInt(body, "value"))));
            Api(app, "POST", "/player/activeness/claim", (ctx) => PlayerWrite(ctx, body => OfflinePlayerRest.ClaimActiveness(Uid(body), RequiredInt(body, "type"))));
            Api(app, "POST", "/player/activeness/reset", (ctx) => PlayerWrite(ctx, body => OfflinePlayerRest.ResetActivenessClaims(Uid(body), RequiredInt(body, "type"))));

            Api(app, "GET", "/player/dorm", async (ctx) => await WriteJson(ctx, new { ok = true, dorm = OfflinePlayerRest.Dorm(QueryUid(ctx)) }));
            Api(app, "POST", "/player/dorm/room", (ctx) => PlayerWrite(ctx, body => OfflinePlayerRest.UnlockDormRoom(Uid(body), RequiredInt(body, "id"))));
            Api(app, "POST", "/player/dorm/rename", (ctx) => PlayerWrite(ctx, body =>
                OfflinePlayerRest.RenameDormRoom(Uid(body), RequiredInt(body, "id"), OptionalString(body, "name") ?? throw Missing("name"))));
            Api(app, "POST", "/player/dorm/place", (ctx) => PlayerWrite(ctx, body =>
                OfflinePlayerRest.PlaceDormCharacter(Uid(body), RequiredInt(body, "characterId"), RequiredInt(body, "roomId"))));
            Api(app, "POST", "/player/dorm/character", (ctx) => PlayerWrite(ctx, body =>
                OfflinePlayerRest.SetDormCharacter(Uid(body), OptionalInt(body, "characterId"), OptionalInt(body, "mood"), OptionalInt(body, "vitality"))));

            Api(app, "GET", "/player/teams", async (ctx) => await WriteJson(ctx, new { ok = true, teams = OfflinePlayerRest.Teams(QueryUid(ctx)) }));
            Api(app, "POST", "/player/team", (ctx) => PlayerWrite(ctx, body => OfflinePlayerRest.SetTeam(Uid(body), RequiredInt(body, "id"),
                IntList(body, "members"), RequiredInt(body, "captainPos"), RequiredInt(body, "firstFightPos"), OptionalString(body, "name"))));
            Api(app, "POST", "/player/team/prefab/delete", (ctx) => PlayerWrite(ctx, body => OfflinePlayerRest.DeleteTeamPrefab(Uid(body), RequiredInt(body, "id"))));

            Api(app, "GET", "/player/social", async (ctx) => await WriteJson(ctx, new { ok = true, social = OfflinePlayerRest.Social(QueryUid(ctx)) }));
            Api(app, "POST", "/player/friend/remove", (ctx) => PlayerWrite(ctx, body => OfflinePlayerRest.RemoveFriend(Uid(body), PlayerIdOf(body, "id"))));
            Api(app, "POST", "/player/friend/remark", (ctx) => PlayerWrite(ctx, body =>
                OfflinePlayerRest.SetFriendRemark(Uid(body), PlayerIdOf(body, "id"), OptionalString(body, "remark") ?? "")));
            Api(app, "POST", "/player/friend/unblock", (ctx) => PlayerWrite(ctx, body => OfflinePlayerRest.Unblock(Uid(body), PlayerIdOf(body, "id"))));
            Api(app, "POST", "/player/friend/answer", (ctx) => PlayerWrite(ctx, body =>
                OfflinePlayerRest.AnswerApplication(Uid(body), PlayerIdOf(body, "id"), OptionalBool(body, "accept") ?? throw Missing("accept"))));
            Api(app, "POST", "/player/friend/apply", (ctx) => PlayerWrite(ctx, body => OfflinePlayerRest.SendApplication(Uid(body), PlayerIdOf(body, "id"))));

            Api(app, "GET", "/player/draws", async (ctx) => await WriteJson(ctx, new { ok = true, draws = OfflinePlayerRest.Draws(QueryUid(ctx)) }));
            Api(app, "POST", "/player/draws/clear", (ctx) => PlayerWrite(ctx, body => OfflinePlayerRest.ClearDrawHistory(Uid(body), RequiredInt(body, "id"))));
            Api(app, "POST", "/player/draws/today", (ctx) => PlayerWrite(ctx, body => OfflinePlayerRest.ResetDrawToday(Uid(body), RequiredInt(body, "id"))));

            Api(app, "GET", "/player/guild", async (ctx) => await WriteJson(ctx, new { ok = true, guild = OfflinePlayerRest.Guild(QueryUid(ctx)) }));
            Api(app, "POST", "/player/guild/cooldown", (ctx) => PlayerWrite(ctx, body => OfflinePlayerRest.ClearGuildCooldown(Uid(body))));
        }

        private static uint PlayerIdOf(JsonObject body, string name) =>
            OptionalLong(body, name) is long id && id is > 0 and <= uint.MaxValue ? (uint)id : throw new EditRejected("bad-player", $"'{name}' must be a player id.");

        private static List<int> IntList(JsonObject body, string name)
        {
            if (body[name] is not JsonArray array)
                throw Missing(name);
            List<int> values = [];
            foreach (JsonNode? node in array)
            {
                if (node is JsonValue value && value.TryGetValue(out int number))
                    values.Add(number);
                else
                    throw new EditRejected("bad-number", $"'{name}' must be a list of whole numbers.");
            }
            return values;
        }
    }
}
