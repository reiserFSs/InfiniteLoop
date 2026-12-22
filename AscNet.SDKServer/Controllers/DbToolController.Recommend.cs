using System.Text.Json.Nodes;
using AscNet.Common.Database.Transfer;
using AscNet.GameServer.Game;

namespace AscNet.SDKServer.Controllers
{
    /// <summary>
    /// The master tables' recommended loadouts (<see cref="RecommendedGear"/>) for one character (id) or every owned
    /// character (no id): a preview that changes nothing, and the change itself as one undoable step.
    /// </summary>
    public partial class DbToolController
    {
        private static void RegisterRecommendApi(WebApplication app)
        {
            Api(app, "GET", "/character/recommend", async (ctx) =>
            {
                Func<string, string?> query = name => ctx.Request.Query.TryGetValue(name, out var value) ? value.ToString() : null;
                RecommendedGear.Plan plan = RecommendedGear.Preview(QueryUid(ctx), RecommendCharacter(query), RecommendTargets(query),
                    RecommendOptions(query));
                await WriteJson(ctx, new { ok = true, plan });
            });
            Api(app, "POST", "/character/recommend", (ctx) => PlayerWrite(ctx, body =>
            {
                Func<string, string?> value = name => body[name] is JsonValue node ? node.ToString() : null;
                (OfflinePlayerBuild.Outcome outcome, RecommendedGear.Plan plan) = RecommendedGear.Apply(Uid(body), RecommendCharacter(value),
                    RecommendTargets(value), RecommendOptions(value));
                return new { outcome.Changed, outcome.Documents, plan };
            }));
        }

        private static uint? RecommendCharacter(Func<string, string?> value) =>
            string.IsNullOrWhiteSpace(value("id")) ? null
                : uint.TryParse(value("id")!.Trim(), out uint id) && id > 0 ? id
                : throw new EditRejected("bad-number", "'id' must be a positive id.");

        /// <summary>"characterId:targetId,…": the recommendation picked for each character (the first one otherwise).</summary>
        private static Dictionary<uint, int> RecommendTargets(Func<string, string?> value)
        {
            Dictionary<uint, int> targets = [];
            foreach (string pair in (value("targets") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string[] parts = pair.Split(':');
                if (parts.Length != 2 || !uint.TryParse(parts[0], out uint characterId) || characterId == 0
                    || !int.TryParse(parts[1], out int targetId) || targetId <= 0)
                    throw new EditRejected("bad-target", "'targets' must be characterId:recommendationId pairs separated by commas.");
                targets[characterId] = targetId;
            }
            return targets;
        }

        private static RecommendedGear.Options RecommendOptions(Func<string, string?> value)
        {
            bool Flag(string name, bool fallback) => value(name)?.Trim().ToLowerInvariant() switch
            {
                null or "" => fallback,
                "1" or "true" => true,
                "0" or "false" => false,
                _ => throw new EditRejected("bad-flag", $"'{name}' must be 1 or 0."),
            };
            RecommendedGear.WornByOther worn = value("worn")?.Trim().ToLowerInvariant() switch
            {
                null or "" or "skip" => RecommendedGear.WornByOther.Skip,
                "move" => RecommendedGear.WornByOther.Move,
                "copy" => RecommendedGear.WornByOther.Copy,
                _ => throw new EditRejected("bad-choice", "'worn' must be skip, move or copy."),
            };
            bool keepBase = value("skills")?.Trim().ToLowerInvariant() switch
            {
                null or "" or "fit" => false,
                "keep" => true,
                _ => throw new EditRejected("bad-choice", "'skills' must be fit or keep."),
            };
            return new RecommendedGear.Options(Flag("add", true), worn, Flag("max", true), Flag("cub", true), keepBase);
        }
    }
}
