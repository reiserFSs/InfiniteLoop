using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using AscNet.Common.Database;
using AscNet.Common.Database.Transfer;
using AscNet.Common.MsgPack;
using AscNet.GameServer;
using AscNet.GameServer.Game;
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
        /// <summary>The database tool's story, theatre, event and minigame mode screens (OfflineModes), through its HTTP API.</summary>
        private static async Task ValidateDbToolModesB()
        {
            IMongoDatabase db = AscNet.Common.Common.db;
            long uid = 1_950_000_000 + Random.Shared.Next(1, 1_000_000);

            Player player = CreateDrawCompatibilityPlayer(uid);
            player.PlayerData.Level = 80;
            player.Explore = [];
            Character character = CreateDrawCompatibilityCharacter(uid);
            Inventory inventory = CreateDrawCompatibilityInventory(uid, [new Item { Id = Inventory.Coin, Count = 100 }]);
            await using DbToolProbe t = await DbToolProbe.Start(uid, "dbtool-modes", player, character, inventory, stage: true);
            {
                HttpClient client = t.Client;
                Task<JsonNode> Get(string path) => t.Get(path);
                async Task<JsonNode> Ok(string path, JsonObject body, string name) => (await t.Ok(path, body, name))["result"]!;
                Task Refused(string path, JsonObject body, HttpStatusCode expected, string code, string name) => t.Refused(path, body, expected, code, name);
                Player Saved() => Player.collection.Find(x => x.PlayerData.Id == uid).First();
                async Task<JsonNode> Mode(string key) => (await Get($"/dbtool/api/player/mode?uid={uid}&mode={key}"))["mode"]!;
                JsonNode Field(JsonNode mode, string key) => mode["fields"]!.AsArray().First(f => f!["key"]!.GetValue<string>() == key)!;
                long FirstChoice(JsonNode field, int index = 0) => field["choices"]!.AsArray()[index]!["id"]!.GetValue<long>();

                // ---- every mode reads, every catalog has names, and the mode list points at the screens ----
                foreach (OfflineModes.ModeSpec spec in OfflineModes.Modes)
                {
                    JsonNode mode = await Mode(spec.Key);
                    AssertEqual(spec.Fields.Length, mode["fields"]!.AsArray().Count, spec.Key + " shows every field");
                    foreach (OfflineModes.FieldSpec f in spec.Fields.Where(f => f.Catalog is not null))
                        AssertEqual(true, Field(mode, f.Key)["choices"]!.AsArray().Count > 0, $"{spec.Key}.{f.Key} has table entries");
                }
                JsonArray links = (await Get($"/dbtool/api/player/content?uid={uid}"))["modes"]!.AsArray();
                AssertEqual(true, links.Any(m => m!["key"]!.GetValue<string>() == "theatre3" && m["screen"]!.GetValue<bool>()), "theatre3 links to its screen");
                AssertEqual(true, links.Any(m => m!["key"]!.GetValue<string>() == "bounty_challenge"), "Rapid Pursuit is listed");
                AssertEqual(false, links.First(m => m!["key"]!.GetValue<string>() == "stronghold")!["screen"]!.GetValue<bool>(), "other modes keep All data");

                // ---- numbers ----
                await Refused("/player/mode/set", new JsonObject { ["mode"] = "nope", ["field"] = "x", ["value"] = 1 }, HttpStatusCode.BadRequest, "bad-mode", "an unknown mode");
                await Refused("/player/mode/set", new JsonObject { ["mode"] = "theatre3", ["field"] = "nope", ["value"] = 1 }, HttpStatusCode.BadRequest, "bad-field", "an unknown field");
                await Refused("/player/mode/set", new JsonObject { ["mode"] = "theatre3", ["field"] = "bpExp", ["value"] = 100_000_000 }, HttpStatusCode.BadRequest, "bad-number", "exp past the limit");
                await Refused("/player/mode/set", new JsonObject { ["mode"] = "theatre3", ["field"] = "bpExp", ["value"] = "a lot" }, HttpStatusCode.BadRequest, "bad-number", "text as a number");
                await Ok("/player/mode/set", new JsonObject { ["mode"] = "theatre3", ["field"] = "bpExp", ["value"] = 12_345 }, "theatre3 exp");
                AssertEqual(12_345, Saved().Theatre3.Data.TotalBattlePassExp, "the exp is saved");
                JsonObject same = (await Ok("/player/mode/set", new JsonObject { ["mode"] = "theatre3", ["field"] = "bpExp", ["value"] = 12_345 }, "the same exp")).AsObject();
                AssertEqual(0, same["documents"]!.GetValue<int>(), "the same value changes nothing");
                long endMax = Field(await Mode("trpg"), "endurance")["max"]!.GetValue<long>();
                await Refused("/player/mode/set", new JsonObject { ["mode"] = "trpg", ["field"] = "endurance", ["value"] = endMax + 1 }, HttpStatusCode.BadRequest, "bad-number", "endurance past the game's maximum");
                await Refused("/player/mode/set", new JsonObject { ["mode"] = "trpg", ["field"] = "targets", ["value"] = 1 }, HttpStatusCode.BadRequest, "bad-field", "targets are not editable");

                // the exp change undoes from the history
                JsonNode entry = (await Get("/dbtool/api/history"))["items"]!.AsArray()
                    .First(x => x!["note"]!.GetValue<string>() == $"player {uid}: mode theatre3 bpExp")!;
                AssertEqual("mode.set", entry["text"]?["kind"]?.GetValue<string>(), "the note has its kind for the page");
                HttpResponseMessage undo = await client.PostAsync("/dbtool/api/history/undo",
                    new StringContent(new JsonObject { ["id"] = entry["id"]!.GetValue<string>() }.ToJsonString(), Encoding.UTF8, "application/json"));
                AssertEqual(HttpStatusCode.OK, undo.StatusCode, "the exp change is undone: " + await undo.Content.ReadAsStringAsync());
                AssertEqual(0, Saved().Theatre3.Data.TotalBattlePassExp, "the exp is back");

                // ---- yes/no ----
                await Ok("/player/mode/set", new JsonObject { ["mode"] = "maintainer_action", ["field"] = "startBonus", ["value"] = true }, "start bonus claimed");
                AssertEqual(true, Saved().MaintainerAction.StartBonusClaimed, "the mark is saved");
                await Refused("/player/mode/set", new JsonObject { ["mode"] = "maintainer_action", ["field"] = "startBonus", ["value"] = 1 }, HttpStatusCode.BadRequest, "bad-value", "a number as yes/no");

                // ---- id sets ----
                JsonNode diffs = Field(await Mode("theatre3"), "unlockDifficulties");
                long d1 = FirstChoice(diffs), d2 = FirstChoice(diffs, diffs["choices"]!.AsArray().Count - 1);
                await Refused("/player/mode/set", new JsonObject { ["mode"] = "theatre3", ["field"] = "unlockDifficulties", ["value"] = new JsonArray(d1, 987_654) },
                    HttpStatusCode.BadRequest, "bad-id", "an id that is not in the table");
                await Ok("/player/mode/set", new JsonObject { ["mode"] = "theatre3", ["field"] = "unlockDifficulties", ["value"] = new JsonArray(d2, d1, d1) }, "two difficulties");
                AssertEqual(string.Join(",", new[] { d1, d2 }.Distinct().Order()), string.Join(",", Saved().Theatre3.Data.UnlockDifficultyId), "the set is saved once each, in order");
                await Ok("/player/mode/set", new JsonObject { ["mode"] = "hit_mouse", ["field"] = "claimedRewards", ["value"] = new JsonArray(0, 3) }, "numbered rewards");
                await Refused("/player/mode/set", new JsonObject { ["mode"] = "hit_mouse", ["field"] = "claimedRewards", ["value"] = new JsonArray(100) },
                    HttpStatusCode.BadRequest, "bad-id", "a number past the range");
                AssertEqual("0,3", string.Join(",", Saved().HitMouse!.ClaimedRewardIndices), "a state that was missing is created");

                // ---- record lists ----
                JsonNode reformStages = Field(await Mode("reform"), "stages");
                long stageId = FirstChoice(reformStages);
                await Refused("/player/mode/entry", new JsonObject { ["mode"] = "reform", ["field"] = "stages", ["id"] = 7_777_777, ["values"] = new JsonObject { ["passed"] = true } },
                    HttpStatusCode.BadRequest, "bad-id", "a stage not in the table");
                await Ok("/player/mode/entry", new JsonObject { ["mode"] = "reform", ["field"] = "stages", ["id"] = stageId, ["values"] = new JsonObject { ["passed"] = true, ["wishQuality"] = 3 } }, "a reform stage");
                ReformStageRecord record = Saved().Reform!.Stages.Single(s => s.StageId == stageId);
                AssertEqual((true, 3), (record.Passed, record.MaxWishQuality), "the stage record is saved");
                await Refused("/player/mode/entry", new JsonObject { ["mode"] = "reform", ["field"] = "stages", ["id"] = stageId, ["values"] = new JsonObject { ["wishQuality"] = 11 } },
                    HttpStatusCode.BadRequest, "bad-number", "a quality past the limit");
                await Ok("/player/mode/entry", new JsonObject { ["mode"] = "reform", ["field"] = "stages", ["id"] = stageId, ["values"] = new JsonObject { ["wishQuality"] = 5 } }, "one value of the stage");
                record = Saved().Reform!.Stages.Single(s => s.StageId == stageId);
                AssertEqual((true, 5), (record.Passed, record.MaxWishQuality), "only the sent value changes");
                await Ok("/player/mode/entry", new JsonObject { ["mode"] = "reform", ["field"] = "stages", ["id"] = stageId, ["remove"] = true }, "the stage removed");
                AssertEqual(0, Saved().Reform!.Stages.Count, "the record is gone");
                await Refused("/player/mode/entry", new JsonObject { ["mode"] = "reform", ["field"] = "stages", ["id"] = stageId, ["remove"] = true },
                    HttpStatusCode.NotFound, "not-found", "removing it twice");
                await Refused("/player/mode/entry", new JsonObject { ["mode"] = "cerberus_game", ["field"] = "stages", ["id"] = 5, ["values"] = new JsonObject { ["passed"] = true } },
                    HttpStatusCode.BadRequest, "no-add", "adding where only the game adds");

                // the root of a mode can be a list (Explore)
                long chapter = FirstChoice(Field(await Mode("explore"), "chapters"));
                await Ok("/player/mode/entry", new JsonObject { ["mode"] = "explore", ["field"] = "chapters", ["id"] = chapter, ["values"] = new JsonObject { ["rewardStatus"] = 2 } }, "an explore chapter");
                AssertEqual(2, Saved().Explore.Single(c => c.Id == chapter).RewardStatus, "the chapter is saved");

                // a dictionary keyed by text, with an id set inside each entry (Rapid Pursuit)
                long monster = FirstChoice(Field(await Mode("bounty_challenge"), "monsters"));
                await Ok("/player/mode/entry", new JsonObject { ["mode"] = "bounty_challenge", ["field"] = "monsters", ["id"] = monster,
                    ["values"] = new JsonObject { ["passedDifficulties"] = new JsonArray(2, 1), ["bestTime"] = 54_321 } }, "a monster");
                BountyChallengeMonsterProgress progress = Saved().BountyChallenge!.Monsters[monster.ToString()];
                AssertEqual(("1,2", 54_321), (string.Join(",", progress.PassedDifficulties), progress.BestTimeCost), "the monster's progress is saved");

                // a map of counts (Theatre 6 stage clears)
                long t6Stage = FirstChoice(Field(await Mode("theatre6"), "passStages"));
                await Ok("/player/mode/entry", new JsonObject { ["mode"] = "theatre6", ["field"] = "passStages", ["id"] = t6Stage, ["values"] = new JsonObject { ["value"] = 2 } }, "a Theatre 6 stage cleared twice");
                AssertEqual(2, Saved().Theatre6.PassStageRecords[(int)t6Stage], "the clear count is saved");
                JsonNode t6 = Field(await Mode("theatre6"), "passStages");
                AssertEqual(2L, t6["value"]!.AsArray().Single(e => e!["id"]!.GetValue<string>() == t6Stage.ToString())!["values"]!["value"]!.GetValue<long>(), "the screen shows it");

                // ---- starting over ----
                await Refused("/player/mode/reset", new JsonObject { ["mode"] = "theatre3" }, HttpStatusCode.BadRequest, "not-allowed", "a mode with run records");
                await Ok("/player/mode/set", new JsonObject { ["mode"] = "trpg_maze", ["field"] = "finishedCards", ["value"] = new JsonArray(FirstChoice(Field(await Mode("trpg_maze"), "finishedCards"))) }, "a maze card");
                await Ok("/player/mode/reset", new JsonObject { ["mode"] = "trpg_maze" }, "the maze starts over");
                AssertEqual(0, Saved().TrpgMaze.FinishedCards.Count, "the maze is empty again");
                await Ok("/player/mode/reset", new JsonObject { ["mode"] = "hit_mouse" }, "a nullable mode starts over");
                AssertEqual(true, Saved().HitMouse is null, "the nullable state is removed");
                AssertEqual(false, (await Mode("hit_mouse"))["stored"]!.GetValue<bool>(), "the screen says there is no data");
            }
        }
    }
}
