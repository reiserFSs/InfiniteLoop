using AscNet.Common.Database;
using AscNet.Common.Database.Transfer;
using AscNet.GameServer.Game;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AscNet.SDKServer.Controllers
{
    /// <summary>
    /// Game modes and events: War Zone, Phantom Pain Cage and Arena Forge have their own editors; every other mode the
    /// player has data for is listed with a link into the "All data" editor at that mode's part of the document.
    /// </summary>
    public partial class DbToolController
    {
        /// <summary>A mode without its own editor: where its data lives in the player's documents.</summary>
        public sealed record ModeLink(string Key, string Collection, string DocId, string? Field, bool Stored, bool Screen = false);

        // Player-document fields of game modes and events, in the order the list shows them. Mode names are in the page.
        private static readonly string[] ModeFields =
        [
            "dlc_relink", "awareness", "stronghold", "transfinite", "transfinite_tower", "boss_inshot", "character_tower", "trpg", "trpg_maze",
            "trpg_shop_boss", "theatre", "theatre3", "theatre4", "theatre5", "theatre6", "bianca_theatre", "cerberus_game",
            "maintainer_action", "sky_tower", "reform", "pacman2", "anniversary_preheating", "course", "trial", "explore", "assign",
            "bfrt", "punishaar", "fang_kuai", "hit_mouse", "mine_sweeping", "same_color_game", "lotto", "dye_merge",
            "version47_envelope", "version47_pbr", "version47_concert_preheating", "bounty_challenge", "guild_war", "simulated_battlefield",
            "arena_forge_pbs",
        ];

        // Documents of other collections that belong to game modes (the core ones have their own screens).
        private static readonly HashSet<string> CoreCollections = ["players", "inventory", "characters", "stages", "accounts"];

        private static void RegisterContentApi(WebApplication app)
        {
            Api(app, "GET", "/player/content", async (ctx) =>
            {
                long uid = QueryUid(ctx);
                await WriteJson(ctx, new { ok = true, content = OfflineContent.Read(uid), modes = ModeLinks(uid) });
            });
            Api(app, "POST", "/player/warzone/tier", (ctx) => PlayerWrite(ctx, body => OfflineContent.SetWarzoneTier(Uid(body), RequiredInt(body, "id"))));
            Api(app, "POST", "/player/warzone/zone", (ctx) => PlayerWrite(ctx, body => OfflineContent.SetWarzoneZone(Uid(body), RequiredInt(body, "id"))));
            Api(app, "POST", "/player/warzone/fluctuation", (ctx) => PlayerWrite(ctx, body =>
                OfflineContent.SetWarzoneFluctuation(Uid(body), RequiredInt(body, "level"))));
            Api(app, "POST", "/player/warzone/reset", (ctx) => PlayerWrite(ctx, body => OfflineContent.ResetWarzone(Uid(body))));
            Api(app, "POST", "/player/ppc/tier", (ctx) => PlayerWrite(ctx, body => OfflineContent.SetPpcTier(Uid(body), RequiredInt(body, "id"))));
            Api(app, "POST", "/player/ppc/attempts", (ctx) => PlayerWrite(ctx, body => OfflineContent.SetPpcAttempts(Uid(body), RequiredInt(body, "count"))));
            Api(app, "POST", "/player/ppc/codex/reset", (ctx) => PlayerWrite(ctx, body => OfflineContent.ResetPpcCodex(Uid(body))));
            Api(app, "POST", "/player/ppc/intensive/boss", (ctx) => PlayerWrite(ctx, body =>
                OfflineContent.SetPpcIntensiveBoss(Uid(body), RequiredInt(body, "id"))));
            Api(app, "POST", "/player/ppc/intensive/weakness", (ctx) => PlayerWrite(ctx, body =>
                OfflineContent.SetPpcIntensiveWeakness(Uid(body), RequiredInt(body, "id"))));
            Api(app, "POST", "/player/ppc/intensive/reset", (ctx) => PlayerWrite(ctx, body => OfflineContent.ResetPpcIntensive(Uid(body))));
            Api(app, "POST", "/player/forge/remove", (ctx) => PlayerWrite(ctx, body =>
                OfflineContent.RemoveForgeRecord(Uid(body), body["all"] is not null && OptionalBool(body, "all") == true ? null
                    : OptionalString(body, "code") ?? throw Missing("code"))));
        }

        /// <summary>Every mode field of the player's document, stored or not, then the player's mode documents in other collections.</summary>
        public static IReadOnlyList<ModeLink> ModeLinks(long uid)
        {
            List<ModeLink> links = new();
            IReadOnlyList<TreeDocument> documents = DataTree.Documents(uid);
            TreeDocument? playerDoc = documents.FirstOrDefault(d => d.Collection == "players");
            if (playerDoc is not null)
            {
                AscNet.Common.Database.Player? player = AscNet.Common.Database.Player.TryFromPlayerId(uid);
                BsonDocument? raw = player is null ? null
                    : Common.Common.db.GetCollection<BsonDocument>("players").Find(new BsonDocument("_id", player.Id)).FirstOrDefault();
                foreach (string field in ModeFields)
                {
                    bool stored = raw is not null && raw.TryGetValue(field, out BsonValue value) && (value.IsBsonDocument || value.IsBsonArray);
                    links.Add(new ModeLink(field, "players", playerDoc.Id, field, stored, OfflineModes.Has(field)));
                }
            }
            foreach (TreeDocument doc in documents.Where(d => !CoreCollections.Contains(d.Collection)))
                links.Add(new ModeLink(doc.Collection, doc.Collection, doc.Id, null, true));
            return links;
        }
    }
}
