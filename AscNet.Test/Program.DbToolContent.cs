using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using AscNet.Common.Database;
using AscNet.Common.Database.Transfer;
using AscNet.Common.MsgPack;
using AscNet.GameServer;
using AscNet.SDKServer.Controllers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AscNet.Test
{
    internal partial class Program
    {
        /// <summary>The database tool's game mode editors (War Zone, Phantom Pain Cage, Arena Forge) and mode list, through its HTTP API.</summary>
        private static async Task ValidateDbToolContent()
        {
            IMongoDatabase db = AscNet.Common.Common.db;
            long uid = 1_940_000_000 + Random.Shared.Next(1, 1_000_000);
            const string forgeA = "AF1:content-test-a";
            const string forgeB = "AF1:content-test-b";

            Player player = CreateDrawCompatibilityPlayer(uid);
            player.PlayerData.Level = 80;
            player.ArenaForgePbs = new Dictionary<string, ArenaForgePbRecord>
            {
                [forgeA] = new() { BestTimeMs = 61_000, BestPoint = 900, Clears = 2, LastClearUnix = 1_700_000_000 },
                [forgeB] = new() { BestTimeMs = 75_500, BestPoint = 800, Clears = 1, LastClearUnix = 1_700_000_100 },
            };
            Character character = CreateDrawCompatibilityCharacter(uid);
            Inventory inventory = CreateDrawCompatibilityInventory(uid, [new Item { Id = Inventory.Coin, Count = 100 }]);
            await using DbToolProbe t = await DbToolProbe.Start(uid, "dbtool-content", player, character, inventory, stage: true);
            {
                HttpClient client = t.Client;
                Task<JsonNode> Get(string path) => t.Get(path);
                async Task<JsonNode> Ok(string path, JsonObject body, string name) => (await t.Ok(path, body, name))["result"]!;
                Task Refused(string path, JsonObject body, HttpStatusCode expected, string code, string name) => t.Refused(path, body, expected, code, name);
                async Task<JsonNode> Content() => await Get($"/dbtool/api/player/content?uid={uid}");
                Player Saved() => Player.collection.Find(x => x.PlayerData.Id == uid).First();
                BsonDocument Raw() => db.GetCollection<BsonDocument>("players").Find(new BsonDocument("player_data._id", uid)).First();

                // ---- reading changes nothing ----
                BsonDocument untouched = Raw();
                JsonNode read = await Content();
                AssertEqual(untouched, Raw(), "reading the modes saves nothing");
                JsonNode warzone = read["content"]!["warzone"]!;
                JsonNode ppc = read["content"]!["ppc"]!;
                JsonArray tiers = warzone["tiers"]!.AsArray();
                AssertEqual(true, tiers.Count > 0, "War Zone tiers are offered at level 80");
                AssertEqual(true, ppc["tiers"]!.AsArray().Count > 0, "Pain Cage tiers are offered at level 80");
                AssertEqual(2, read["content"]!["forge"]!.AsArray().Count, "both Arena Forge records are listed");
                AssertEqual(forgeA, read["content"]!["forge"]![0]!["code"]!.GetValue<string>(), "the fastest record comes first");
                JsonArray modes = read["modes"]!.AsArray();
                AssertEqual(true, modes.Any(m => m!["key"]!.GetValue<string>() == "awareness"), "Border Pact is in the mode list");
                AssertEqual(true, modes.Any(m => m!["key"]!.GetValue<string>() == "arena_forge_pbs" && m!["stored"]!.GetValue<bool>()),
                    "a stored mode is marked as stored");

                // ---- War Zone: the /warzone steps ----
                int tier = tiers[0]!["id"]!.GetValue<int>();
                await Refused("/player/warzone/tier", new JsonObject { ["id"] = 999 }, HttpStatusCode.BadRequest, "bad-mode-tier", "an unknown tier");
                await Ok("/player/warzone/tier", new JsonObject { ["id"] = tier }, "a tier");
                AssertEqual(tier, Saved().SimulatedBattlefield!.ArenaLevel, "the tier is saved");
                warzone = (await Content())["content"]!["warzone"]!;
                AssertEqual(true, warzone["tierAvailable"]!.GetValue<bool>(), "the tier has its zones");
                JsonArray zones = warzone["zones"]!.AsArray();
                AssertEqual(true, zones.Count > 0, "the tier offers zones");
                int area = zones[0]!["areaId"]!.GetValue<int>();
                await Refused("/player/warzone/zone", new JsonObject { ["id"] = 99_999_999 }, HttpStatusCode.BadRequest, "bad-wz-zone", "a zone of no tier");
                await Ok("/player/warzone/zone", new JsonObject { ["id"] = area }, "a zone");
                AssertEqual(area, Saved().SimulatedBattlefield!.ArenaZoneOverrideAreaId, "the zone is saved");
                await Ok("/player/warzone/zone", new JsonObject { ["id"] = 0 }, "auto zone");
                AssertEqual(0, Saved().SimulatedBattlefield!.ArenaZoneOverrideAreaId, "the zone is auto again");
                await Refused("/player/warzone/fluctuation", new JsonObject { ["level"] = 99_999 }, HttpStatusCode.BadRequest, "bad-number", "a fluctuation past the limit");
                await Ok("/player/warzone/fluctuation", new JsonObject { ["level"] = 770 }, "fluctuation 770");
                AssertEqual(770, Saved().SimulatedBattlefield!.ArenaFluctuationLevel, "the fluctuation is saved");
                JsonObject? same = (await Ok("/player/warzone/fluctuation", new JsonObject { ["level"] = 770 }, "the same fluctuation")).AsObject();
                AssertEqual(0, same!["documents"]!.GetValue<int>(), "the same value changes nothing");

                // The fluctuation change undoes from the history.
                JsonNode entry = (await Get("/dbtool/api/history"))["items"]!.AsArray()
                    .First(x => x!["note"]!.GetValue<string>() == $"player {uid}: War Zone fluctuation 770")!;
                AssertEqual(HttpStatusCode.OK, (await client.PostAsync("/dbtool/api/history/undo",
                    new StringContent(new JsonObject { ["id"] = entry["id"]!.GetValue<string>() }.ToJsonString(), Encoding.UTF8, "application/json"))).StatusCode,
                    "the fluctuation change is undone");
                AssertEqual(0, Saved().SimulatedBattlefield!.ArenaFluctuationLevel, "the fluctuation is back to off");

                await Ok("/player/warzone/fluctuation", new JsonObject { ["level"] = 385 }, "fluctuation 385");
                await Ok("/player/warzone/reset", new JsonObject(), "a reset");
                AssertEqual(0, Saved().SimulatedBattlefield!.ArenaFluctuationLevel, "the reset turns fluctuation off");
                AssertEqual(0, Saved().SimulatedBattlefield!.ArenaZoneOverrideAreaId, "the reset sets the zone to auto");

                // ---- Phantom Pain Cage: the /ppc steps ----
                await Refused("/player/ppc/attempts", new JsonObject { ["count"] = 1 }, HttpStatusCode.BadRequest, "no-mode-tier", "attempts before a tier");
                int levelType = ppc["tiers"]![0]!["levelType"]!.GetValue<int>();
                int week = ppc["tiers"]![0]!["weekChallengeCount"]!.GetValue<int>();
                await Refused("/player/ppc/tier", new JsonObject { ["id"] = 999 }, HttpStatusCode.BadRequest, "bad-mode-tier", "an unknown Pain Cage tier");
                await Ok("/player/ppc/tier", new JsonObject { ["id"] = levelType }, "a Pain Cage tier");
                AssertEqual(levelType, Saved().SimulatedBattlefield!.BossLevelType, "the Pain Cage tier is saved");
                await Refused("/player/ppc/attempts", new JsonObject { ["count"] = week + 1 }, HttpStatusCode.BadRequest, "bad-number", "attempts past the week");
                JsonNode attempts = await Ok("/player/ppc/attempts", new JsonObject { ["count"] = 2 }, "two attempts used");
                AssertEqual(true, attempts["message"] is not null, "the game's own report comes back");
                ppc = (await Content())["content"]!["ppc"]!;
                AssertEqual(2, ppc["attemptsUsed"]!.GetValue<int>(), "two attempts are used today");
                JsonArray bosses = ppc["bosses"]!.AsArray();
                if (bosses.Count > 0)
                {
                    int section = bosses[^1]!["id"]!.GetValue<int>();
                    await Refused("/player/ppc/intensive/boss", new JsonObject { ["id"] = 1 }, HttpStatusCode.BadRequest, "bad-ppc-boss", "a boss not this week");
                    await Ok("/player/ppc/intensive/boss", new JsonObject { ["id"] = section }, "an Intensive Battle boss");
                    AssertEqual(section, (await Content())["content"]!["ppc"]!["selectedBoss"]!.GetValue<int>(), "the boss is selected");
                }
                int weakness = ppc["weaknesses"]![0]!["id"]!.GetValue<int>();
                await Refused("/player/ppc/intensive/weakness", new JsonObject { ["id"] = -5 }, HttpStatusCode.BadRequest, "bad-ppc-weakness", "an unknown weakness");
                await Ok("/player/ppc/intensive/weakness", new JsonObject { ["id"] = weakness }, "a weakness");
                AssertEqual(weakness, Saved().SimulatedBattlefield!.BossChallengeSelectedFeatureGroup, "the weakness is saved");
                await Ok("/player/ppc/intensive/reset", new JsonObject(), "the weekly default");
                AssertEqual((0, 0), (Saved().SimulatedBattlefield!.BossChallengeSelectedSection, Saved().SimulatedBattlefield!.BossChallengeSelectedFeatureGroup),
                    "boss and weakness are back to the weekly default");
                await Ok("/player/ppc/codex/reset", new JsonObject(), "the codex reset");

                // ---- Arena Forge personal bests ----
                await Refused("/player/forge/remove", new JsonObject { ["code"] = "AF1:nothing" }, HttpStatusCode.BadRequest, "forge-missing", "a record that is not there");
                await Ok("/player/forge/remove", new JsonObject { ["code"] = forgeA }, "one record");
                AssertEqual(false, Saved().ArenaForgePbs.ContainsKey(forgeA), "that record is gone");
                AssertEqual(true, Saved().ArenaForgePbs.ContainsKey(forgeB), "the other one stays");
                await Ok("/player/forge/remove", new JsonObject { ["all"] = true }, "every record");
                AssertEqual(0, Saved().ArenaForgePbs.Count, "no records are left");

                // ---- Online (P2P) mode blocks War Zone and Pain Cage DbTool overrides (including raw tree/doc/undo) for non-GMs ----
                string? origP2PEnv = Environment.GetEnvironmentVariable("ASCNET_P2P_ENABLED");
                try
                {
                    static JsonObject TreeOp(string op, string? value, params object[] path)
                    {
                        JsonArray segments = new();
                        foreach (object segment in path)
                            segments.Add(segment is int i ? JsonValue.Create(i) : JsonValue.Create((string)segment));
                        JsonObject o = new() { ["op"] = op, ["path"] = segments };
                        if (value is not null)
                            o["value"] = value;
                        return o;
                    }

                    // Offline raw tree edit ("War Zone and Pain Cage (raw)") marks ArenaTierOverridden=true so turning P2P on cannot trust it.
                    Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "0");
                    await Ok("/player/warzone/reset", new JsonObject(), "clean reset before raw tree test");
                    AssertEqual(false, Saved().SimulatedBattlefield!.ArenaTierOverridden, "reset starts with ArenaTierOverridden=false");
                    BsonDocument beforeOfflineTree = Raw();
                    string offlineTreeVer = DataTree.Version(beforeOfflineTree);
                    await t.Ok("/tree/apply", new JsonObject
                    {
                        ["c"] = "players",
                        ["id"] = DataTree.ToCanonical(beforeOfflineTree["_id"]),
                        ["version"] = offlineTreeVer,
                        ["ops"] = new JsonArray(
                            TreeOp("set", "7", "simulated_battlefield", "arena_level"),
                            TreeOp("set", "16", "simulated_battlefield", "arena_challenge_id"),
                            TreeOp("set", "25", "simulated_battlefield", "arena_contribute_score"))
                    }, "offline raw tree edit to Legend");
                    AssertEqual(true, Saved().SimulatedBattlefield!.ArenaTierOverridden, "offline raw tree edit automatically stamps ArenaTierOverridden=true");
                    string rawLegendHistoryId = (await Get("/dbtool/api/history"))["items"]!.AsArray()[0]!["id"]!.GetValue<string>();

                    Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
                    await Refused("/player/warzone/tier", new JsonObject { ["id"] = tier }, HttpStatusCode.BadRequest, "p2p-restricted", "War Zone tier while P2P active");
                    await Refused("/player/warzone/zone", new JsonObject { ["id"] = 0 }, HttpStatusCode.BadRequest, "p2p-restricted", "War Zone zone while P2P active");
                    await Refused("/player/warzone/fluctuation", new JsonObject { ["level"] = 0 }, HttpStatusCode.BadRequest, "p2p-restricted", "War Zone fluctuation while P2P active");
                    await Refused("/player/warzone/reset", new JsonObject(), HttpStatusCode.BadRequest, "p2p-restricted", "War Zone reset while P2P active");
                    await Refused("/player/ppc/tier", new JsonObject { ["id"] = levelType }, HttpStatusCode.BadRequest, "p2p-restricted", "Pain Cage tier while P2P active");
                    await Refused("/player/ppc/attempts", new JsonObject { ["count"] = 0 }, HttpStatusCode.BadRequest, "p2p-restricted", "Pain Cage attempts while P2P active");
                    await Refused("/player/ppc/codex/reset", new JsonObject(), HttpStatusCode.BadRequest, "p2p-restricted", "Pain Cage codex reset while P2P active");
                    if (bosses.Count > 0)
                        await Refused("/player/ppc/intensive/boss", new JsonObject { ["id"] = bosses[0]!["id"]!.GetValue<int>() }, HttpStatusCode.BadRequest, "p2p-restricted", "Intensive boss while P2P active");
                    await Refused("/player/ppc/intensive/weakness", new JsonObject { ["id"] = weakness }, HttpStatusCode.BadRequest, "p2p-restricted", "Intensive weakness while P2P active");
                    await Refused("/player/ppc/intensive/reset", new JsonObject(), HttpStatusCode.BadRequest, "p2p-restricted", "Intensive reset while P2P active");

                    // Raw tree, raw doc, and history undo touching simulated_battlefield arena_/boss_ fields are also blocked while P2P is active.
                    BsonDocument onlineRaw = Raw();
                    string onlineVer = DataTree.Version(onlineRaw);
                    string idCanon = DataTree.ToCanonical(onlineRaw["_id"]);
                    await Refused("/tree/apply", new JsonObject
                    {
                        ["c"] = "players",
                        ["id"] = idCanon,
                        ["version"] = onlineVer,
                        ["ops"] = new JsonArray(TreeOp("set", "4", "simulated_battlefield", "arena_level"))
                    }, HttpStatusCode.BadRequest, "p2p-restricted", "raw tree arena_level edit while P2P active");

                    (BsonDocument tamperedDoc, _) = DataTree.Redact("players", onlineRaw);
                    tamperedDoc["simulated_battlefield"].AsBsonDocument["boss_challenge_count"] = 0;
                    await Refused("/doc", new JsonObject
                    {
                        ["c"] = "players",
                        ["id"] = DocumentEditor.ToJson(onlineRaw["_id"]),
                        ["version"] = onlineVer,
                        ["json"] = DocumentEditor.ToJson(tamperedDoc)
                    }, HttpStatusCode.BadRequest, "p2p-restricted", "raw doc boss_challenge_count edit while P2P active");

                    await Refused("/history/undo", new JsonObject { ["id"] = rawLegendHistoryId }, HttpStatusCode.BadRequest, "p2p-restricted",
                        "history undo of simulated_battlefield edit while P2P active");

                    // Non-competitive simulated_battlefield fields (repeat_challenge_level) remain editable even while P2P is active.
                    await t.Ok("/tree/apply", new JsonObject
                    {
                        ["c"] = "players",
                        ["id"] = idCanon,
                        ["version"] = onlineVer,
                        ["ops"] = new JsonArray(TreeOp("set", "2", "simulated_battlefield", "repeat_challenge_level"))
                    }, "non-competitive repeat_challenge_level edit while P2P active");
                    AssertEqual(2, Saved().SimulatedBattlefield!.RepeatChallengeLevel, "repeat_challenge_level saved while P2P active");
                }
                finally
                {
                    Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", origP2PEnv);
                }
            }
        }
    }
}
