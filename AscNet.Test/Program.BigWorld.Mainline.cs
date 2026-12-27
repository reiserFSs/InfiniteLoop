using AscNet.Common.Database;
using AscNet.Common.Database.Models;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer;
using AscNet.GameServer.Handlers;
using AscNet.GameServer.Handlers.BigWorld;
using MessagePack;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace AscNet.Test
{
    internal partial class Program
    {
        // --big-world-mainline-only: PGR 7.0.0 BigWorld Mainline (UniverseType = 2) 14 requests,
        // pushes, RewardType.BigWorldMainlineItem (37), isolated album, login helpers, and MongoDB/BSON persistence.
        private static void ValidateBigWorldMainline()
        {
            const long playerId = 99_970;
            const int mainId = 1045;
            const int storyChapterId = 1045;
            const int challengeChapterId = 1145;
            const int mainlineWorldId = 500;

            // Clean any leftover document for this isolated test player before & after.
            FilterDefinition<BigWorldMainlineData> cleanupFilter =
                Builders<BigWorldMainlineData>.Filter.Eq(x => x.PlayerId, playerId);
            BigWorldMainlineData.collection.DeleteOne(cleanupFilter);
            CommanderData.DeleteForPlayerId(playerId);

            string? originalEngine = Environment.GetEnvironmentVariable("ASCNET_BIGWORLD_ENGINE");
            try
            {
                Environment.SetEnvironmentVariable("ASCNET_BIGWORLD_ENGINE", "offline");
                using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForDailySignInCompatibility(out _, out _, out _);
                Player player = CreateDrawCompatibilityPlayer(playerId);
                player.PlayerData.Level = 120;
                player.BigWorldState.LastWorldId = 400;
                player.BigWorldState.LastLevelId = 4001;
                Character character = CreateDrawCompatibilityCharacter(playerId);
                Inventory inventory = CreateDrawCompatibilityInventory(playerId, []);

                using LoopbackSessionHarness harness = new(character, player, inventory, "big-world-mainline", startClientLoop: false);
                BigWorldCoreClient client = new(harness);

                // ---- 1. UniverseType = 2 entry validation & world enter / refetch / save / leave.
                AssertEqual(4, client.Call<BigWorldEnterWorldResponse>("BigWorldEnterWorldRequest",
                    new BigWorldEnterWorldRequest { WorldId = 400, UniverseType = 2 }).Code, "mismatched SkyGarden world rejected for Mainline");
                AssertEqual(0, client.Pushes.Count, "rejected Mainline enter sends no pushes");
                AssertEqual(20290019, client.Call<BigWorldEnterWorldResponse>("BigWorldEnterWorldRequest",
                    new BigWorldEnterWorldRequest { WorldId = mainlineWorldId, LevelId = 999999, UniverseType = 2 }).Code, "unknown level rejected for Mainline");

                BigWorldEnterWorldResponse enterDefault = client.Call<BigWorldEnterWorldResponse>("BigWorldEnterWorldRequest",
                    new BigWorldEnterWorldRequest { WorldId = mainlineWorldId, LevelId = 0, UniverseType = 2 });
                AssertEqual((0, 2, mainlineWorldId, 70101),
                    (enterDefault.Code, enterDefault.UniverseType, enterDefault.EnterResultData!.WorldData.WorldId, enterDefault.EnterResultData.WorldData.LevelId),
                    "Mainline enter default level 70101");
                AssertEqual((true, true, true),
                    (enterDefault.MainlinePlayerData is not null, enterDefault.SkyGardenPlayerData is null, enterDefault.PlayerData is null),
                    "Mainline enter populates only MainlinePlayerData");
                AssertEqual(2, enterDefault.MainlinePlayerData!.FovData.FovType, "MainlinePlayerData default FovType");
                AssertEqual(true, enterDefault.MainlinePlayerData.TraceQuestData.IsEnabled, "MainlinePlayerData TraceQuestData");
                AssertEqual(2, client.Pushed<NotifyBigWorldAlbumUpdate>(nameof(NotifyBigWorldAlbumUpdate)).UniverseType, "Mainline enter album notify UniverseType=2");
                AssertEqual(true, client.HasPush(nameof(NotifyBigWorldMainlineTempItemBagUpdate)), "Mainline enter temp bag push");
                AssertEqual(mainlineWorldId, client.Pushed<NotifyNewEnteredBigWorldId>(nameof(NotifyNewEnteredBigWorldId)).WorldId, "first Mainline enter pushes new world id");
                // SkyGarden LastWorldId/LastLevelId preserved.
                AssertEqual((400, 4001), (player.BigWorldState.LastWorldId, player.BigWorldState.LastLevelId), "SkyGarden world location untouched");

                // Re-enter with explicit level 100101 -> no duplicate NotifyNewEnteredBigWorldId.
                BigWorldEnterWorldResponse enterExplicit = client.Call<BigWorldEnterWorldResponse>("BigWorldEnterWorldRequest",
                    new BigWorldEnterWorldRequest { WorldId = mainlineWorldId, LevelId = 100101, UniverseType = 2 });
                AssertEqual((0, 2, 100101), (enterExplicit.Code, enterExplicit.UniverseType, enterExplicit.EnterResultData!.WorldData.LevelId), "Mainline explicit level enter");
                AssertEqual(false, client.HasPush(nameof(NotifyNewEnteredBigWorldId)), "no duplicate new world push");

                // BigWorldGetEnterWorldDataRequest while in Mainline world returns UniverseType=2 + MainlinePlayerData.
                BigWorldGetEnterWorldDataResponse refetch = client.Call<BigWorldGetEnterWorldDataResponse>("BigWorldGetEnterWorldDataRequest", null);
                AssertEqual((0, 2, 100101, true, true),
                    (refetch.Code, refetch.UniverseType, refetch.EnterResultData!.WorldData.LevelId, refetch.MainlinePlayerData is not null, refetch.SkyGardenPlayerData is null),
                    "GetEnterWorldData routes to Mainline");

                // DlcWorldSaveDataRequest uses Mainline's active level 100101.
                DlcWorldSaveDataResponse worldSave = client.Call<DlcWorldSaveDataResponse>("DlcWorldSaveDataRequest",
                    new DlcWorldSaveDataRequest { WorldId = mainlineWorldId });
                AssertEqual((0, true), (worldSave.Code, worldSave.WorldSaveData!.LevelDataDict.ContainsKey(100101)), "DlcWorldSaveData reflects Mainline level 100101");

                // Mainline FOV, guide, and custom-param settings persist in BigWorldMainlineData (not player.BigWorldState).
                int skyFovBefore = player.BigWorldState.FovType;
                AssertEqual(0, client.Call<BigWorldSaveFovDataResponse>("BigWorldSaveFovDataRequest",
                    new BigWorldSaveFovDataRequest { FovGroupId = 0, FovType = 1 }).Code, "Mainline default FOV saved");
                AssertEqual(0, client.Call<BigWorldSaveFovDataResponse>("BigWorldSaveFovDataRequest",
                    new BigWorldSaveFovDataRequest { FovGroupId = 1, FovType = 2 }).Code, "Mainline level FOV group 1 saved");
                AssertEqual((skyFovBefore, false),
                    (player.BigWorldState.FovType, player.BigWorldState.LevelFovDatas.ContainsKey(1)),
                    "Mainline FOV writes leave SkyGarden BigWorldState untouched");

                AssertEqual(20292002, client.Call<BigWorldGuideOpenResponse>("BigWorldGuideOpenRequest",
                    new BigWorldGuideOpenRequest { GuideId = 101 }).Code, "SkyGarden guide rejected while in Mainline world");
                AssertEqual(0, client.Call<BigWorldMarkCustomParamResponse>("BigWorldMarkCustomParamRequest",
                    new BigWorldMarkCustomParamRequest { Id = 1001, IsUnmark = false }).Code, "Mainline single custom param mark");
                AssertEqual(0, client.Call<BigWorldMultiMarkCustomParamResponse>("BigWorldMultiMarkCustomParamRequest",
                    new BigWorldMultiMarkCustomParamRequest
                    {
                        ChangedCustomParamMarks = new Dictionary<int, bool> { [1001] = false, [1002] = true, [1003] = true }
                    }).Code, "Mainline multi custom param mark");
                AssertEqual(0, player.BigWorldState.CustomParamMarkData.Count, "Mainline custom param writes leave SkyGarden BigWorldState untouched");

                BigWorldGetEnterWorldDataResponse refetchAfterSettings = client.Call<BigWorldGetEnterWorldDataResponse>("BigWorldGetEnterWorldDataRequest", null);
                AssertEqual((0, 1, 2),
                    (refetchAfterSettings.Code, refetchAfterSettings.MainlinePlayerData!.FovData.FovType, refetchAfterSettings.MainlinePlayerData.FovData.LevelFovDatas[1]),
                    "GetEnterWorldData reflects Mainline FOV settings");
                AssertEqual((false, true, true),
                    (refetchAfterSettings.MainlinePlayerData.CustomParamMarkData.Contains(1001),
                     refetchAfterSettings.MainlinePlayerData.CustomParamMarkData.Contains(1002),
                     refetchAfterSettings.MainlinePlayerData.CustomParamMarkData.Contains(1003)),
                    "GetEnterWorldData reflects Mainline custom param marks");

                // Leave world detaches session and clears active temp bag.
                InvokeRegisteredRequestHandler("LeaveWorldRequest", harness.Session, 49_001, new Dictionary<string, object>());
                Packet leavePkt;
                do leavePkt = harness.ReadPacket("leave Mainline world"); while (leavePkt.Type != Packet.ContentType.Response);
                AssertEqual(0, harness.Session.BigWorldWorldId, "Mainline leave detaches session");

                // Re-entering Mainline preserves FOV and custom param marks across leave/re-entry.
                BigWorldEnterWorldResponse reenterAfterSettings = client.Call<BigWorldEnterWorldResponse>("BigWorldEnterWorldRequest",
                    new BigWorldEnterWorldRequest { WorldId = mainlineWorldId, LevelId = 100101, UniverseType = 2 });
                AssertEqual((0, 1, 2, true, true),
                    (reenterAfterSettings.Code,
                     reenterAfterSettings.MainlinePlayerData!.FovData.FovType,
                     reenterAfterSettings.MainlinePlayerData.FovData.LevelFovDatas[1],
                     reenterAfterSettings.MainlinePlayerData.CustomParamMarkData.Contains(1002),
                     reenterAfterSettings.MainlinePlayerData.CustomParamMarkData.Contains(1003)),
                    "Mainline FOV and custom param marks survive leave and re-entry");
                InvokeRegisteredRequestHandler("LeaveWorldRequest", harness.Session, 49_002, new Dictionary<string, object>());
                do leavePkt = harness.ReadPacket("leave Mainline world after settings check"); while (leavePkt.Type != Packet.ContentType.Response);
                AssertEqual(0, harness.Session.BigWorldWorldId, "Mainline leave after settings check");

                // ---- 2. Stage entry, pure AVG story clear, and stage save management.
                AssertEqual(25212004, client.Call<BigWorldEnterStageResponse>("BigWorldEnterStageRequest",
                    new BigWorldEnterStageRequest { ChapterId = storyChapterId, StageId = 99999999 }).Code, "unknown stage rejected");
                AssertEqual(25212002, client.Call<BigWorldEnterStageResponse>("BigWorldEnterStageRequest",
                    new BigWorldEnterStageRequest { ChapterId = challengeChapterId, StageId = 10450101 }).Code, "mismatched chapter rejected");
                AssertEqual(25212007, client.Call<BigWorldEnterStoryResponse>("BigWorldEnterStoryRequest",
                    new BigWorldEnterStoryRequest { StageId = 10450101 }).Code, "battle stage rejected by EnterStory");
                AssertEqual(25212017, client.Call<BigWorldMainlineGetStageSaveResponse>("BigWorldMainlineGetStageSaveRequest",
                    new BigWorldMainlineGetStageSaveRequest { ChapterId = 9999 }).Code, "unknown MainId rejected by GetStageSave");
                AssertEqual(25212017, client.Call<BigWorldMainlineDeleteStageSaveResponse>("BigWorldMainlineDeleteStageSaveRequest",
                    new BigWorldMainlineDeleteStageSaveRequest { ChapterId = 9999 }).Code, "unknown MainId rejected by DeleteStageSave");

                // Chapter OpenCondition 770400 (Normal Story 1-12 stage 10010304): locked until cleared.
                AssertEqual(25212003, client.Call<BigWorldEnterStoryResponse>("BigWorldEnterStoryRequest",
                    new BigWorldEnterStoryRequest { StageId = 10450102 }).Code, "story stage rejected while OpenCondition 770400 unmet");
                AssertEqual(25212003, client.Call<BigWorldEnterStageResponse>("BigWorldEnterStageRequest",
                    new BigWorldEnterStageRequest { ChapterId = storyChapterId, StageId = 10450101 }).Code, "battle stage rejected while OpenCondition 770400 unmet");
                harness.Session.stage.AddStage(new StageDatum { StageId = 10010304, Passed = true });

                // Story clear on two distinct story stages (10450102 & 10450103).
                foreach (int storyStageId in new[] { 10450102, 10450103 })
                {
                    BigWorldEnterStoryResponse storyRes = client.Call<BigWorldEnterStoryResponse>("BigWorldEnterStoryRequest",
                        new BigWorldEnterStoryRequest { StageId = storyStageId });
                    AssertEqual(0, storyRes.Code, $"story stage {storyStageId} cleared");
                    NotifyBigWorldStageData storyPush = client.Pushed<NotifyBigWorldStageData>(nameof(NotifyBigWorldStageData));
                    AssertEqual((1, storyStageId, true),
                        (storyPush.StageList.Count, storyPush.StageList[0].StageId, storyPush.StageList[0].Passed),
                        $"story stage {storyStageId} push payload");
                }

                // Enter saveable stage 10450101 -> creates save, returns LevelId=0.
                AssertEqual((0, 0),
                    (client.Call<BigWorldMainlineGetStageSaveResponse>("BigWorldMainlineGetStageSaveRequest",
                        new BigWorldMainlineGetStageSaveRequest { ChapterId = mainId }).Code,
                     client.Call<BigWorldMainlineGetStageSaveResponse>("BigWorldMainlineGetStageSaveRequest",
                        new BigWorldMainlineGetStageSaveRequest { ChapterId = mainId }).StageId),
                    "no stage save initially");

                BigWorldEnterStageResponse enterStage1 = client.Call<BigWorldEnterStageResponse>("BigWorldEnterStageRequest",
                    new BigWorldEnterStageRequest { ChapterId = storyChapterId, StageId = 10450101 });
                AssertEqual((0, 0), (enterStage1.Code, enterStage1.LevelId), "fresh stage entry returns LevelId=0");
                AssertEqual(10450101, client.Call<BigWorldMainlineGetStageSaveResponse>("BigWorldMainlineGetStageSaveRequest",
                    new BigWorldMainlineGetStageSaveRequest { ChapterId = mainId }).StageId, "stage save recorded for MainId 1045");

                // Entering another saveable stage while 10450101 is saved fails with 25212001.
                AssertEqual(25212001, client.Call<BigWorldEnterStageResponse>("BigWorldEnterStageRequest",
                    new BigWorldEnterStageRequest { ChapterId = storyChapterId, StageId = 10450104 }).Code, "conflicting stage save rejected");

                // Mid-stage pending achievement + failure boundaries + delete save clears pending.
                AssertEqual(false, BigWorldMainlineModule.CompleteStageAchievement(harness.Session, 10450101, 1045010401, out int wrongAchCode), "wrong stage achievement rejected");
                AssertEqual(25212015, wrongAchCode, "wrong stage achievement code");
                client.Pushes.Clear();
                AssertEqual(true, BigWorldMainlineModule.CompleteStageAchievement(harness.Session, 10450101, 1045010101, out int achCode), "pending achievement recorded");
                AssertEqual(0, achCode, "pending achievement code 0");
                Packet achPacket = harness.ReadPacket("pending achievement push");
                NotifyBigWorldMainlineCompleteAchievement achPush = MessagePackSerializer.Deserialize<NotifyBigWorldMainlineCompleteAchievement>(
                    MessagePackSerializer.Deserialize<Packet.Push>(achPacket.Content).Content);
                AssertEqual((10450101, 1045010101), (achPush.StageId, achPush.AchievementId), "pending achievement push payload");
                AssertEqual(false, BigWorldMainlineModule.CompleteStageAchievement(harness.Session, 10450101, 1045010101, out int dupAchCode), "duplicate achievement rejected");
                AssertEqual(25212016, dupAchCode, "duplicate achievement code");

                // Delete stage save clears both saved stage and pending achievements on 10450101; repeat delete is idempotent.
                AssertEqual(0, client.Call<BigWorldMainlineDeleteStageSaveResponse>("BigWorldMainlineDeleteStageSaveRequest",
                    new BigWorldMainlineDeleteStageSaveRequest { ChapterId = mainId }).Code, "delete stage save");
                AssertEqual(0, client.Call<BigWorldMainlineDeleteStageSaveResponse>("BigWorldMainlineDeleteStageSaveRequest",
                    new BigWorldMainlineDeleteStageSaveRequest { ChapterId = mainId }).Code, "repeat delete stage save idempotent");
                AssertEqual(0, client.Call<BigWorldMainlineGetStageSaveResponse>("BigWorldMainlineGetStageSaveRequest",
                    new BigWorldMainlineGetStageSaveRequest { ChapterId = mainId }).StageId, "stage save cleared");
                AssertEqual(true, BigWorldMainlineModule.BuildLoginStageDataList(player).Single(s => s.StageId == 10450101).PendingCompletedAchievementIds is null,
                    "delete save cleared pending achievements");

                // Resume saved level: enter 10450127, enter world 500 level 70102, re-enter 10450127 -> returns LevelId 70102.
                AssertEqual(0, client.Call<BigWorldEnterStageResponse>("BigWorldEnterStageRequest",
                    new BigWorldEnterStageRequest { ChapterId = storyChapterId, StageId = 10450127 }).Code, "enter 10450127");
                AssertEqual(0, client.Call<BigWorldEnterWorldResponse>("BigWorldEnterWorldRequest",
                    new BigWorldEnterWorldRequest { WorldId = mainlineWorldId, LevelId = 70102, UniverseType = 2 }).Code, "enter level 70102");
                AssertEqual(70102, client.Call<BigWorldEnterStageResponse>("BigWorldEnterStageRequest",
                    new BigWorldEnterStageRequest { ChapterId = storyChapterId, StageId = 10450127 }).LevelId, "resuming saved stage returns SavedLevelId");
                AssertEqual(0, client.Call<BigWorldMainlineDeleteStageSaveResponse>("BigWorldMainlineDeleteStageSaveRequest",
                    new BigWorldMainlineDeleteStageSaveRequest { ChapterId = mainId }).Code, "clear 10450127 save");

                // Training stage 10450301: no stage save, FinishStage pushes NotifyBigWorldStageFinish without Passed=true.
                AssertEqual(0, client.Call<BigWorldEnterStageResponse>("BigWorldEnterStageRequest",
                    new BigWorldEnterStageRequest { ChapterId = challengeChapterId, StageId = 10450301 }).Code, "enter training stage");
                AssertEqual(0, client.Call<BigWorldMainlineGetStageSaveResponse>("BigWorldMainlineGetStageSaveRequest",
                    new BigWorldMainlineGetStageSaveRequest { ChapterId = mainId }).StageId, "training stage does not create save");
                AssertEqual(true, BigWorldMainlineModule.FinishStage(harness.Session, 10450301, out int trainFinishCode), "finish training stage");
                AssertEqual(0, trainFinishCode, "training stage finish code");
                Packet trainFinishPkt = harness.ReadPacket("training stage finish push");
                NotifyBigWorldStageFinish trainFinishPush = MessagePackSerializer.Deserialize<NotifyBigWorldStageFinish>(
                    MessagePackSerializer.Deserialize<Packet.Push>(trainFinishPkt.Content).Content);
                AssertEqual((0, 10450301), (trainFinishPush.Code, trainFinishPush.StageId), "training stage finish push");
                AssertEqual(false, BigWorldMainlineModule.BuildLoginStageDataList(player).Single(s => s.StageId == 10450301).Passed, "training stage never marks passed");

                // ---- 3. Achievements across stages + ReceiveAchievement + ReceiveTreasure.
                AssertEqual(25212020, client.Call<BigWorldMainlineReceiveAchievementResponse>("BigWorldMainlineReceiveAchievementRequest",
                    new BigWorldMainlineReceiveAchievementRequest { MainId = mainId }).Code, "achievement reward blocked before 13/13");
                AssertEqual(25212017, client.Call<BigWorldMainlineReceiveAchievementResponse>("BigWorldMainlineReceiveAchievementRequest",
                    new BigWorldMainlineReceiveAchievementRequest { MainId = 9999 }).Code, "unknown MainId rejected for achievement");
                AssertEqual(25212017, client.Call<BigWorldMainlineReceiveTreasureResponse>("BigWorldMainlineReceiveTreasureRequest",
                    new BigWorldMainlineReceiveTreasureRequest { MainId = 9999 }).Code, "unknown MainId rejected for treasure");
                AssertEqual(25212021, client.Call<BigWorldMainlineReceiveTreasureResponse>("BigWorldMainlineReceiveTreasureRequest",
                    new BigWorldMainlineReceiveTreasureRequest { MainId = mainId }).Code, "unconfigured treasure returns 25212021");

                (int StageId, int[] Achievements)[] stageAchievements =
                [
                    (10450101, [1045010101, 1045010102]),
                    (10450104, [1045010401, 1045010402, 1045010403]),
                    (10450113, [1045011301]),
                    (10450118, [1045011801]),
                    (10450127, [1045012701, 1045012702, 1045012703]),
                    (10450128, [1045012801, 1045012802, 1045012803])
                ];
                foreach ((int stageId, int[] achIds) in stageAchievements)
                {
                    foreach (int achId in achIds)
                    {
                        AssertEqual(true, BigWorldMainlineModule.CompleteStageAchievement(harness.Session, stageId, achId, out int code) && code == 0,
                            $"complete achievement {achId}");
                        _ = harness.ReadPacket($"ach push {achId}");
                    }
                    AssertEqual(true, BigWorldMainlineModule.FinishStage(harness.Session, stageId, out int finishCode) && finishCode == 0,
                        $"finish normal stage {stageId}");
                    Packet p1 = harness.ReadPacket($"stage data push {stageId}");
                    Packet p2 = harness.ReadPacket($"stage finish push {stageId}");
                    Packet p3 = harness.ReadPacket($"story task push {stageId}");
                    AssertEqual(nameof(NotifyBigWorldStageData), MessagePackSerializer.Deserialize<Packet.Push>(p1.Content).Name, "stage data push order");
                    AssertEqual(nameof(NotifyBigWorldStageFinish), MessagePackSerializer.Deserialize<Packet.Push>(p2.Content).Name, "stage finish push order");
                    AssertEqual(nameof(NotifyTask), MessagePackSerializer.Deserialize<Packet.Push>(p3.Content).Name, "story task sync push order");
                }
                // Chapter 45 story tasks (140623..140629) must now be achieved (state 3) after clearing all 6 milestone stages.
                var ch45Tasks = AscNet.GameServer.Handlers.TaskModule.BuildStoryTaskData(harness.Session).ToDictionary(t => (int)t.Id);
                AssertEqual((3, 1), (ch45Tasks[140623].State, ch45Tasks[140623].Schedule[0].Value),
                    "Chapter 45 task 140623 achieved after clearing 10450101");
                AssertEqual((3, 6), (ch45Tasks[140629].State, ch45Tasks[140629].Schedule[0].Value),
                    "Chapter 45 meta-task 140629 achieved (6/6) after clearing all 6 milestone stages");

                BigWorldMainlineReceiveAchievementResponse achClaim = client.Call<BigWorldMainlineReceiveAchievementResponse>(
                    "BigWorldMainlineReceiveAchievementRequest",
                    new BigWorldMainlineReceiveAchievementRequest { MainId = mainId });
                AssertEqual((0, 1, 13019745),
                    (achClaim.Code, achClaim.RewardGoodsList.Count, achClaim.RewardGoodsList[0].TemplateId),
                    "Main achievement reward grants 13019745");
                AssertEqual(true, client.HasPush(nameof(NotifyScoreTitleInfo)), "ScoreTitle push sent before achievement response");
                AssertEqual(25212019, client.Call<BigWorldMainlineReceiveAchievementResponse>(
                    "BigWorldMainlineReceiveAchievementRequest",
                    new BigWorldMainlineReceiveAchievementRequest { MainId = mainId }).Code, "repeat achievement claim rejected");

                // ---- 4. HardMode Challenge settlement (two distinct challenge stages: 10450201 & 10450202).
                AssertEqual(false, BigWorldMainlineModule.FinishHardModeStage(harness.Session, 10450101, true, 10000, null, out _, out int notHardCode),
                    "non-HardMode stage rejected by FinishHardModeStage");
                AssertEqual(25212014, notHardCode, "non-HardMode error code");

                // Defeat on 10450201: no pass, no rewards.
                AssertEqual(true, BigWorldMainlineModule.FinishHardModeStage(harness.Session, 10450201, false, 45_000, null, out List<RewardGoods> defeatRewards, out int defeatCode),
                    "HardMode defeat");
                AssertEqual((0, 0), (defeatCode, defeatRewards.Count), "HardMode defeat grants no rewards");
                NotifyBigWorldMainlineHardModeStageFinish defeatPush = MessagePackSerializer.Deserialize<NotifyBigWorldMainlineHardModeStageFinish>(
                    MessagePackSerializer.Deserialize<Packet.Push>(harness.ReadPacket("hard mode defeat push").Content).Content);
                AssertEqual((10450201, false, 45_000L), (defeatPush.StageId, defeatPush.IsWin, defeatPush.PassTime), "HardMode defeat push");

                // Win #1 on 10450201 (55s, no challenge task) -> FirstPassRewardId 70446 (50005x100, 102x100).
                AssertEqual(true, BigWorldMainlineModule.FinishHardModeStage(harness.Session, 10450201, true, 55_000, null, out List<RewardGoods> win1Rewards, out int win1Code),
                    "HardMode win #1");
                AssertEqual((0, "102:100,50005:100"),
                    (win1Code, string.Join(",", win1Rewards.OrderBy(g => g.TemplateId).Select(g => $"{g.TemplateId}:{g.Count}"))),
                    "HardMode 10450201 first pass rewards");
                DrainExpectedPush(harness, nameof(NotifyBigWorldMainlineHardModeStageFinish), out byte[] win1PushBytes);
                NotifyBigWorldMainlineHardModeStageFinish win1Push = MessagePackSerializer.Deserialize<NotifyBigWorldMainlineHardModeStageFinish>(win1PushBytes);
                AssertEqual((10450201, true, 55_000L, 2), (win1Push.StageId, win1Push.IsWin, win1Push.PassTime, win1Push.RewardGoodsList!.Count), "HardMode win #1 push");

                // Win #2 on 10450201 (28s, completes configured challenge task) -> ChallengeRewardId 70452 (31204x10) only, LowestPassTime improves to 28000.
                var challenge10450201 = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.bigworld.fuben.bigworldmainline.stage.BigWorldMainlineChallengeRewardTable>()
                    .Single(row => row.StageId == 10450201);
                int challengeQuestId = challenge10450201.ChallengeQuestIds;
                int challengeObjectiveId = challenge10450201.ChallengeQuestObjectiveIds;
                AssertEqual(true, BigWorldMainlineModule.FinishHardModeStage(harness.Session, 10450201, true, 28_000,
                    new Dictionary<int, List<int>> { [challengeQuestId] = [challengeObjectiveId] }, out List<RewardGoods> win2Rewards, out int win2Code),
                    "HardMode win #2");
                AssertEqual((0, "31204:10"),
                    (win2Code, string.Join(",", win2Rewards.Select(g => $"{g.TemplateId}:{g.Count}"))),
                    "HardMode 10450201 challenge task reward only");
                DrainExpectedPush(harness, nameof(NotifyBigWorldMainlineHardModeStageFinish), out _);

                // Win #3 on 10450201 (90s, slower) -> LowestPassTime stays 28000, no duplicate rewards.
                AssertEqual(true, BigWorldMainlineModule.FinishHardModeStage(harness.Session, 10450201, true, 90_000,
                    new Dictionary<int, List<int>> { [challengeQuestId] = [challengeObjectiveId] }, out List<RewardGoods> win3Rewards, out int win3Code),
                    "HardMode win #3");
                AssertEqual((0, 0), (win3Code, win3Rewards.Count), "HardMode repeat win grants no duplicate rewards");
                DrainExpectedPush(harness, nameof(NotifyBigWorldMainlineHardModeStageFinish), out _);

                // Distinct challenge stage 10450202 -> FirstPassRewardId 70447 (50005x50, 102x50) + ChallengeRewardId 70453 (13019749x1).
                var challenge10450202 = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.bigworld.fuben.bigworldmainline.stage.BigWorldMainlineChallengeRewardTable>()
                    .Single(row => row.StageId == 10450202);
                AssertEqual(true, BigWorldMainlineModule.FinishHardModeStage(harness.Session, 10450202, true, 31_000,
                    new Dictionary<int, List<int>> { [challenge10450202.ChallengeQuestIds] = [challenge10450202.ChallengeQuestObjectiveIds] }, out List<RewardGoods> stage2Rewards, out int stage2Code),
                    "HardMode 10450202 win");
                AssertEqual((0, "102:50,50005:50,13019749:1"),
                    (stage2Code, string.Join(",", stage2Rewards.OrderBy(g => g.TemplateId).Select(g => $"{g.TemplateId}:{g.Count}"))),
                    "HardMode 10450202 distinct table-driven rewards");
                DrainExpectedPush(harness, nameof(NotifyBigWorldMainlineHardModeStageFinish), out _);

                // ---- 5. Message read states (monotonic 0 -> 1 -> 2).
                AssertEqual(20219016, client.Call<BigWorldMainlineMessageStateUpdateResponse>("BigWorldMainlineMessageStateUpdateRequest",
                    new BigWorldMainlineMessageStateUpdateRequest { Id = 999999, State = 1 }).Code, "unknown message posId rejected");
                AssertEqual(20219020, client.Call<BigWorldMainlineMessageStateUpdateResponse>("BigWorldMainlineMessageStateUpdateRequest",
                    new BigWorldMainlineMessageStateUpdateRequest { Id = 104501, State = 0 }).Code, "state 0 rejected");
                AssertEqual(20219020, client.Call<BigWorldMainlineMessageStateUpdateResponse>("BigWorldMainlineMessageStateUpdateRequest",
                    new BigWorldMainlineMessageStateUpdateRequest { Id = 104501, State = 3 }).Code, "state 3 rejected");
                AssertEqual(0, client.Call<BigWorldMainlineMessageStateUpdateResponse>("BigWorldMainlineMessageStateUpdateRequest",
                    new BigWorldMainlineMessageStateUpdateRequest { Id = 104501, State = 1 }).Code, "message 104501 -> READ");
                AssertEqual(20219019, client.Call<BigWorldMainlineMessageStateUpdateResponse>("BigWorldMainlineMessageStateUpdateRequest",
                    new BigWorldMainlineMessageStateUpdateRequest { Id = 104501, State = 1 }).Code, "repeat READ rejected");
                AssertEqual(0, client.Call<BigWorldMainlineMessageStateUpdateResponse>("BigWorldMainlineMessageStateUpdateRequest",
                    new BigWorldMainlineMessageStateUpdateRequest { Id = 104501, State = 2 }).Code, "message 104501 -> ALL_READ");
                AssertEqual(20219020, client.Call<BigWorldMainlineMessageStateUpdateResponse>("BigWorldMainlineMessageStateUpdateRequest",
                    new BigWorldMainlineMessageStateUpdateRequest { Id = 104501, State = 1 }).Code, "downgrade ALL_READ -> READ rejected");

                // ---- 6. RewardType=37 GrantMainlineItem, ItemBagData, TempItems, and 5 Consumable Slots.
                AssertEqual(false, BigWorldMainlineModule.GrantMainlineItem(player, 36000100, 0), "zero count rejected");
                AssertEqual(false, BigWorldMainlineModule.GrantMainlineItem(player, 102, 5), "non-Mainline item rejected");
                AssertEqual(true, BigWorldMainlineModule.GrantMainlineItem(player, 36000100, 3), "grant Mainline item 36000100 x3");
                AssertEqual(true, BigWorldMainlineModule.GrantMainlineItem(player, 36000500, 2), "grant Mainline item 36000500 x2");
                AssertEqual(true, BigWorldMainlineModule.GrantMainlineItem(player, 36000100, 4), "stack Mainline item 36000100 +4");

                // Currently in world 500 level 70102 (from section 2) -> leave first to verify TempItems == null out of stage.
                InvokeRegisteredRequestHandler("LeaveWorldRequest", harness.Session, 49_002, new Dictionary<string, object>());
                do leavePkt = harness.ReadPacket("leave Mainline before bag check"); while (leavePkt.Type != Packet.ContentType.Response);

                AssertEqual(25210002, client.Call<BigWorldMainlineItemBagDataResponse>("BigWorldMainlineItemBagDataRequest",
                    new BigWorldMainlineItemBagDataRequest { MainlineId = 9999 }).Code, "unknown MainlineId rejected by ItemBagData");
                BigWorldMainlineItemBagDataResponse bagOut = client.Call<BigWorldMainlineItemBagDataResponse>("BigWorldMainlineItemBagDataRequest",
                    new BigWorldMainlineItemBagDataRequest { MainlineId = mainId });
                AssertEqual((0, 7, 2, true),
                    (bagOut.Code, bagOut.ItemDict[36000100].Count, bagOut.ItemDict[36000500].Count, bagOut.TempItems is null),
                    "ItemBagData outside stage has persistent items and nil TempItems");

                // Re-enter Mainline level 100101 and grant DlcMainlineQuestItemRewardGroup 100002 -> TempItems populated & pushed.
                AssertEqual(0, client.Call<BigWorldEnterWorldResponse>("BigWorldEnterWorldRequest",
                    new BigWorldEnterWorldRequest { WorldId = mainlineWorldId, LevelId = 100101, UniverseType = 2 }).Code, "enter 100101 for bag test");
                AssertEqual(false, BigWorldMainlineModule.GrantTempQuestItemRewardGroup(harness.Session, 999999, out int badGroupCode), "unknown item reward group rejected");
                AssertEqual(25210006, badGroupCode, "unknown item reward group code");
                AssertEqual(true, BigWorldMainlineModule.GrantTempQuestItemRewardGroup(harness.Session, 100002, out int groupCode) && groupCode == 0,
                    "grant temp quest item reward group 100002");
                NotifyBigWorldMainlineTempItemBagUpdate tempPush = MessagePackSerializer.Deserialize<NotifyBigWorldMainlineTempItemBagUpdate>(
                    MessagePackSerializer.Deserialize<Packet.Push>(harness.ReadPacket("temp item push").Content).Content);
                AssertEqual(true, tempPush.TempItems is not null && tempPush.TempItems.Count > 0, "temp item push carries granted items");

                BigWorldMainlineItemBagDataResponse bagIn = client.Call<BigWorldMainlineItemBagDataResponse>("BigWorldMainlineItemBagDataRequest",
                    new BigWorldMainlineItemBagDataRequest { MainlineId = mainId });
                AssertEqual((0, true), (bagIn.Code, bagIn.TempItems is not null && bagIn.TempItems.Count > 0), "ItemBagData inside stage returns active TempItems");

                // Consumable slot single-change validation & operations.
                AssertEqual(25211001, client.Call<BigWorldMainlineConsumablesSlotChangeResponse>("BigWorldMainlineConsumablesSlotChangeRequest",
                    new BigWorldMainlineConsumablesSlotChangeRequest { LevelId = 100101, SlotId = 0, ItemId = 36000100 }).Code, "slot 0 rejected");
                AssertEqual(25211001, client.Call<BigWorldMainlineConsumablesSlotChangeResponse>("BigWorldMainlineConsumablesSlotChangeRequest",
                    new BigWorldMainlineConsumablesSlotChangeRequest { LevelId = 100101, SlotId = 6, ItemId = 36000100 }).Code, "slot 6 rejected");
                AssertEqual(25210013, client.Call<BigWorldMainlineConsumablesSlotChangeResponse>("BigWorldMainlineConsumablesSlotChangeRequest",
                    new BigWorldMainlineConsumablesSlotChangeRequest { LevelId = 70101, SlotId = 1, ItemId = 36000100 }).Code, "mismatched level rejected");
                AssertEqual(25210005, client.Call<BigWorldMainlineConsumablesSlotChangeResponse>("BigWorldMainlineConsumablesSlotChangeRequest",
                    new BigWorldMainlineConsumablesSlotChangeRequest { LevelId = 100101, SlotId = 1, ItemId = 36000103 }).Code, "unowned item rejected");
                AssertEqual(25210003, client.Call<BigWorldMainlineConsumablesSlotChangeResponse>("BigWorldMainlineConsumablesSlotChangeRequest",
                    new BigWorldMainlineConsumablesSlotChangeRequest { LevelId = 100101, SlotId = 1, ItemId = 102 }).Code, "non-Mainline item template rejected");

                BigWorldMainlineConsumablesSlotChangeResponse eq1 = client.Call<BigWorldMainlineConsumablesSlotChangeResponse>("BigWorldMainlineConsumablesSlotChangeRequest",
                    new BigWorldMainlineConsumablesSlotChangeRequest { LevelId = 100101, SlotId = 1, ItemId = 36000100 });
                AssertEqual((0, 36000100), (eq1.Code, eq1.ConsumablesSlots[1]), "equip 36000100 in slot 1");
                BigWorldMainlineConsumablesSlotChangeResponse eqMove = client.Call<BigWorldMainlineConsumablesSlotChangeResponse>("BigWorldMainlineConsumablesSlotChangeRequest",
                    new BigWorldMainlineConsumablesSlotChangeRequest { LevelId = 100101, SlotId = 3, ItemId = 36000100 });
                AssertEqual((0, false, 36000100), (eqMove.Code, eqMove.ConsumablesSlots.ContainsKey(1), eqMove.ConsumablesSlots[3]), "moving item clears old slot");
                BigWorldMainlineConsumablesSlotChangeResponse uneq = client.Call<BigWorldMainlineConsumablesSlotChangeResponse>("BigWorldMainlineConsumablesSlotChangeRequest",
                    new BigWorldMainlineConsumablesSlotChangeRequest { LevelId = 100101, SlotId = 3, ItemId = -1 });
                AssertEqual((0, 0), (uneq.Code, uneq.ConsumablesSlots.Count), "unequip with -1 clears slot");

                // Consumable slot batch change (atomic validation + multi-slot update).
                AssertEqual(25211002, client.Call<BigWorldMainlineConsumablesSlotBatchChangeResponse>("BigWorldMainlineConsumablesSlotBatchChangeRequest",
                    new BigWorldMainlineConsumablesSlotBatchChangeRequest { LevelId = 100101, ConsumablesSlotChanges = null }).Code, "null batch rejected");
                AssertEqual(25211002, client.Call<BigWorldMainlineConsumablesSlotBatchChangeResponse>("BigWorldMainlineConsumablesSlotBatchChangeRequest",
                    new BigWorldMainlineConsumablesSlotBatchChangeRequest
                    {
                        LevelId = 100101,
                        ConsumablesSlotChanges = new() { [1] = 36000100, [2] = 36000100 }
                    }).Code, "duplicate item in batch rejected atomically");
                BigWorldMainlineConsumablesSlotBatchChangeResponse batch1 = client.Call<BigWorldMainlineConsumablesSlotBatchChangeResponse>("BigWorldMainlineConsumablesSlotBatchChangeRequest",
                    new BigWorldMainlineConsumablesSlotBatchChangeRequest
                    {
                        LevelId = 100101,
                        ConsumablesSlotChanges = new() { [1] = 36000100, [5] = 36000500 }
                    });
                AssertEqual((0, 36000100, 36000500), (batch1.Code, batch1.ConsumablesSlots[1], batch1.ConsumablesSlots[5]), "batch equip slots 1 and 5");
                BigWorldMainlineConsumablesSlotBatchChangeResponse batch2 = client.Call<BigWorldMainlineConsumablesSlotBatchChangeResponse>("BigWorldMainlineConsumablesSlotBatchChangeRequest",
                    new BigWorldMainlineConsumablesSlotBatchChangeRequest
                    {
                        LevelId = 100101,
                        ConsumablesSlotChanges = new() { [1] = -1, [2] = 36000100 }
                    });
                AssertEqual((0, false, 36000100, 36000500),
                    (batch2.Code, batch2.ConsumablesSlots.ContainsKey(1), batch2.ConsumablesSlots[2], batch2.ConsumablesSlots[5]),
                    "batch unequip + move");

                // ---- 7. Mainline Album (isolated from SkyGarden).
                BigWorldMainlineAlbumAddPhotoResponse addVis = client.Call<BigWorldMainlineAlbumAddPhotoResponse>("BigWorldMainlineAlbumAddPhotoRequest",
                    new BigWorldMainlineAlbumAddPhotoRequest { IsTaskHidePhoto = false, PhotoRefId = 0 });
                BigWorldMainlineAlbumAddPhotoResponse addTask = client.Call<BigWorldMainlineAlbumAddPhotoResponse>("BigWorldMainlineAlbumAddPhotoRequest",
                    new BigWorldMainlineAlbumAddPhotoRequest { IsTaskHidePhoto = true, PhotoRefId = 7701 });
                AssertEqual((0, 1, false, 0), (addVis.Code, addVis.PhotoData!.Id, addVis.PhotoData.IsTaskHidePhoto, addVis.PhotoData.PhotoRefId), "Mainline album visible photo");
                AssertEqual((0, 2, true, 7701), (addTask.Code, addTask.PhotoData!.Id, addTask.PhotoData.IsTaskHidePhoto, addTask.PhotoData.PhotoRefId), "Mainline album task photo");
                AssertEqual(0, player.BigWorldState.AlbumPhotos.Count, "SkyGarden album untouched by Mainline album");

                AssertEqual(25200099, client.Call<BigWorldMainlineAlbumUpdatePhotoResponse>("BigWorldMainlineAlbumUpdatePhotoRequest",
                    new BigWorldMainlineAlbumUpdatePhotoRequest { PhotoId = 999, Remark = "hello" }).Code, "missing photo remark rejected");
                AssertEqual(25200096, client.Call<BigWorldMainlineAlbumUpdatePhotoResponse>("BigWorldMainlineAlbumUpdatePhotoRequest",
                    new BigWorldMainlineAlbumUpdatePhotoRequest { PhotoId = addVis.PhotoData.Id, Remark = "   " }).Code, "empty remark rejected");
                AssertEqual(25200097, client.Call<BigWorldMainlineAlbumUpdatePhotoResponse>("BigWorldMainlineAlbumUpdatePhotoRequest",
                    new BigWorldMainlineAlbumUpdatePhotoRequest { PhotoId = addVis.PhotoData.Id, Remark = "bad\nline" }).Code, "control char remark rejected");
                AssertEqual(25200098, client.Call<BigWorldMainlineAlbumUpdatePhotoResponse>("BigWorldMainlineAlbumUpdatePhotoRequest",
                    new BigWorldMainlineAlbumUpdatePhotoRequest { PhotoId = addVis.PhotoData.Id, Remark = "Exceeds12Char" }).Code, "too long remark rejected");
                AssertEqual(0, client.Call<BigWorldMainlineAlbumUpdatePhotoResponse>("BigWorldMainlineAlbumUpdatePhotoRequest",
                    new BigWorldMainlineAlbumUpdatePhotoRequest { PhotoId = addVis.PhotoData.Id, Remark = "Mainline01" }).Code, "valid remark saved");

                BigWorldMainlineAlbumDataResponse albumData = client.Call<BigWorldMainlineAlbumDataResponse>("BigWorldMainlineAlbumDataRequest",
                    new BigWorldMainlineAlbumDataRequest());
                AssertEqual((0, 1, "Mainline01", 1, 7701),
                    (albumData.Code, albumData.PhotoDatas.Count, albumData.PhotoDatas[0].Remark, albumData.TaskPhotoData.Count, albumData.TaskPhotoData[addTask.PhotoData.Id].PhotoRefId),
                    "Mainline album data query");

                AssertEqual(25200095, client.Call<BigWorldMainlineAlbumDeletePhotoResponse>("BigWorldMainlineAlbumDeletePhotoRequest",
                    new BigWorldMainlineAlbumDeletePhotoRequest { PhotoIds = [999] }).Code, "delete unknown photo rejected");
                AssertEqual(0, client.Call<BigWorldMainlineAlbumDeletePhotoResponse>("BigWorldMainlineAlbumDeletePhotoRequest",
                    new BigWorldMainlineAlbumDeletePhotoRequest { PhotoIds = [addVis.PhotoData.Id] }).Code, "delete visible photo");
                AssertEqual(0, client.Call<BigWorldMainlineAlbumDataResponse>("BigWorldMainlineAlbumDataRequest",
                    new BigWorldMainlineAlbumDataRequest()).PhotoDatas.Count, "visible photo deleted");

                // ---- 8. Persistence across MongoDB reload, raw BSON round-trip, and login helper verification.
                BigWorldMainlineData reloadedDb = BigWorldMainlineData.FindByPlayerId(playerId)
                    ?? throw new Exception("BigWorldMainlineData missing from MongoDB");
                BigWorldMainlineData reloadedBson = BsonSerializer.Deserialize<BigWorldMainlineData>(reloadedDb.ToBson());
                AssertEqual((playerId, true, 7, 2),
                    (reloadedBson.PlayerId, reloadedBson.Mains[mainId].IsAchievementGet, reloadedBson.Mains[mainId].ItemBag[36000100], reloadedBson.MessageStates[104501]),
                    "BSON reload preserves main claim, items, and message states");
                AssertEqual((36000100, 36000500),
                    (reloadedBson.Mains[mainId].ConsumablesSlots[2], reloadedBson.Mains[mainId].ConsumablesSlots[5]),
                    "BSON reload preserves consumable slots");
                AssertEqual((28_000L, 31_000L),
                    (reloadedBson.Stages[10450201].LowestPassTime, reloadedBson.Stages[10450202].LowestPassTime),
                    "BSON reload preserves LowestPassTime across distinct stages");
                AssertEqual((1, 7701),
                    (reloadedBson.AlbumPhotos.Count, reloadedBson.AlbumPhotos[0].MessageRefId),
                    "BSON reload preserves Mainline album");
                AssertEqual((1, 2, false, true, true),
                    (reloadedBson.FovType,
                     reloadedBson.LevelFovDatas[1],
                     reloadedBson.CustomParamMarkData.Contains(1001),
                     reloadedBson.CustomParamMarkData.Contains(1002),
                     reloadedBson.CustomParamMarkData.Contains(1003)),
                    "BSON reload preserves Mainline FOV and custom param marks");

                List<BigWorldStageData> loginStages = BigWorldMainlineModule.BuildLoginStageDataList(player);
                BigWorldStageData loginHard1 = loginStages.Single(s => s.StageId == 10450201);
                AssertEqual((true, 28_000L, true),
                    (loginHard1.Passed, loginHard1.LowestPassTime, loginHard1.CompletedChallengeTaskIds![challengeQuestId].Contains(challengeObjectiveId)),
                    "BuildLoginStageDataList reflects challenge stage progress");
                AssertEqual(3, loginStages.Single(s => s.StageId == 10450128).CompletedAchievementIds.Count,
                    "BuildLoginStageDataList reflects promoted achievements");

                List<BigWorldMainlineMainData> loginMains = BigWorldMainlineModule.BuildLoginMainDataList(player);
                AssertEqual((1, mainId, true, 0),
                    (loginMains.Count, loginMains[0].Id, loginMains[0].IsAchievementGet, loginMains[0].TreasureIdx),
                    "BuildLoginMainDataList reflects claimed achievement");

                Dictionary<int, int> loginMsgStates = BigWorldMainlineModule.BuildLoginMessageState(player);
                AssertEqual((1, 2), (loginMsgStates.Count, loginMsgStates[104501]),
                    "BuildLoginMessageState returns direct posId->state map for XMainLineBWAgency:OnLoginMessageState");

                // Online-min Mainline entry (WorldId=500, UniverseType=2): must isolate from SkyGarden pose, team, CurNpcPos, and quests.
                Environment.SetEnvironmentVariable("ASCNET_BIGWORLD_ENGINE", "online-min");
                player.BigWorldState.LastWorldId = 400;
                player.BigWorldState.LastLevelId = 4001;
                player.BigWorldState.LastPosition = new BigWorldVector3 { X = 543.5, Y = 170.2, Z = 1176.58 };
                player.BigWorldState.CurNpcPos = 1;
                player.BigWorldState.Teams[player.BigWorldState.CurrentTeamId] =
                [
                    new BigWorldTeamMemberState { CharacterId = 2011001, Pos = 0 },
                    new BigWorldTeamMemberState { CharacterId = 1321003, Pos = 1 },
                    new BigWorldTeamMemberState { CharacterId = 1031004, Pos = 2 }
                ];
                BigWorldQuestModule.BuildWorldQuestData(harness.Session);
                AssertEqual(true, player.BigWorldState.QuestData.ActiveQuests.Count > 0, "SkyGarden player has active quests before Mainline enter");

                foreach ((int gender, int expectedNpcId, int targetLevelId) in new[] { (1, 7000, 100101), (2, 7101, 70101) })
                {
                    player.BigWorldState.CommanderGender = gender;
                    BigWorldEnterWorldResponse onlineEnter = client.Call<BigWorldEnterWorldResponse>("BigWorldEnterWorldRequest",
                        new BigWorldEnterWorldRequest { WorldId = mainlineWorldId, LevelId = targetLevelId, UniverseType = 2 });
                    AssertEqual((0, 2, mainlineWorldId, targetLevelId),
                        (onlineEnter.Code, onlineEnter.UniverseType, onlineEnter.EnterResultData!.WorldData.WorldId, onlineEnter.EnterResultData.WorldData.LevelId),
                        $"online Mainline enter level {targetLevelId} gender {gender}");

                    Theatre5WorldData wd = onlineEnter.EnterResultData.WorldData;
                    AssertEqual((true, 0, 1, expectedNpcId, true, 0),
                        (wd.Online, wd.Players[0].CurNpcPos, wd.Players[0].NpcList.Count, wd.Players[0].NpcList[0].Id, wd.Players[0].NpcList[0].IsPlayerSelf, wd.QuestData!.ActiveQuests.Count),
                        $"Mainline level {targetLevelId}: combat commandant {expectedNpcId} only, CurNpcPos=0, no SkyGarden team/quests");
                    AssertEqual((mainlineWorldId, targetLevelId, true),
                        (wd.Players[0].BornData!.LastWorldId, wd.Players[0].BornData!.LastLevelId, wd.Players[0].BornData!.Position is null),
                        $"Mainline level {targetLevelId}: BornData does not leak SkyGarden location");

                    object?[] repFight = MessagePackSerializer.Deserialize<object?[]>(onlineEnter.EnterResultData.FightData!);
                    object?[] initialQuests = (object?[])repFight[8]!;
                    AssertEqual((0, 0), (((object?[])initialQuests[0]!).Length, ((object?[])initialQuests[1]!).Length),
                        $"Mainline level {targetLevelId}: RepFight InitialQuests empty (no SkyGarden quests)");

                    object?[] repLevel = MessagePackSerializer.Deserialize<object?[]>(onlineEnter.EnterResultData.LevelData!);
                    AssertEqual((long)targetLevelId, BwInt(repLevel[0]), $"Mainline RepLevel.LevelId = {targetLevelId}");
                    object?[] replicates = (object?[])((object?[])repLevel[2]!)[0]!;
                    List<object?[]> playerReps = replicates.Cast<object?[]>().Where(r => (string)r[0]! == "XNpc" && BwInt(r[9]) == playerId).ToList();
                    AssertEqual(1, playerReps.Count, $"Mainline level {targetLevelId}: single player XNpc replicate");
                    object?[] playerRep = playerReps[0];
                    AssertEqual((10, (long)targetLevelId, false), (playerRep.Length, BwInt(playerRep[3]), (bool)playerRep[4]!),
                        $"Mainline XRpcActorReplicate 7.0 shape for level {targetLevelId}");
                    object?[] repNpc = MessagePackSerializer.Deserialize<object?[]>((byte[])playerRep[1]!);
                    AssertEqual((expectedNpcId, false, 0L), ((int)BwInt(repNpc[1]), (bool)repNpc[6]!, BwInt(repNpc[12])),
                        $"Mainline level {targetLevelId}: active (not backstage) combat commandant {expectedNpcId}");

                    var levelCfg = BigWorldModule.Levels.Value[targetLevelId];
                    byte[] moveSnap = (byte[])MessagePackSerializer.Deserialize<object?[]>((byte[])playerRep[7]!)
                        .Cast<object?[]>().Single(c => (string)c[1]! == "XNpcMoveComponent")[0]!;
                    object?[] movePos = (object?[])MessagePackSerializer.Deserialize<object?[]>(moveSnap)[0]!;
                    AssertEqual(((float)levelCfg.PositionX, (float)levelCfg.PositionY, (float)levelCfg.PositionZ),
                        (Convert.ToSingle(movePos[0]), Convert.ToSingle(movePos[1]), Convert.ToSingle(movePos[2])),
                        $"Mainline level {targetLevelId}: XNpcMoveComponent uses Level.tsv start pose, not SkyGarden LastPosition");

                    DlcWorldSaveDataResponse onlineSave = client.Call<DlcWorldSaveDataResponse>("DlcWorldSaveDataRequest",
                        new DlcWorldSaveDataRequest { WorldId = mainlineWorldId });
                    AssertEqual((0, true, true),
                        (onlineSave.Code, onlineSave.WorldSaveData!.LevelDataDict.ContainsKey(targetLevelId), onlineSave.WorldSaveData.LevelDataDict[targetLevelId].ReliablePos is null),
                        $"Mainline level {targetLevelId}: DlcWorldSaveData does not leak SkyGarden ReliablePos");

                    // LoadCompleteRequest triggers StartFightNotify + SendPendingLoadCompleteXRpc targeting Mainline levelId.
                    client.Call<object?>("LoadCompleteRequest", new Dictionary<string, object>());
                    List<object?[]> bootPushes = client.XRpcPushes("XRpcCommon");
                    AssertEqual((long)targetLevelId, BwInt(bootPushes.Single(e => (string)e[0]! == "RpcBeginUpdateLevel")[3]),
                        $"Mainline level {targetLevelId}: RpcBeginUpdateLevel carries Mainline levelId");
                    AssertEqual((long)targetLevelId, BwInt(bootPushes.Single(e => (string)e[0]! == "RpcBeginCheckRLObjectCompleted")[3]),
                        $"Mainline level {targetLevelId}: RpcBeginCheckRLObjectCompleted carries Mainline levelId");

                    AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon",
                        new object[] { "RpcPlayerEnterLevelComplete", BigWorldXRpc.Args(), (byte)1, targetLevelId, (byte)15 }).Code,
                        $"Mainline level {targetLevelId}: RpcPlayerEnterLevelComplete acknowledged");
                    List<object?[]> enterPushes = client.XRpcPushes("XRpcCommon");
                    AssertEqual(false, enterPushes.Any(e => ((string)e[0]!).StartsWith("RpcAddQuestNavPoint", StringComparison.Ordinal)),
                        $"Mainline level {targetLevelId}: no SkyGarden quest nav points pushed");

                    // Story 45 BehaviorTree (QuestData_10010101) end-to-end verification on level 100101 (FlyCombat).
                    if (targetLevelId == 100101)
                    {
                        BigWorldMainlineData activeData = BigWorldMainlineData.LoadOrCreate(playerId);
                        activeData.ActiveStageId = 10450101;
                        activeData.Save();

                        AssertEqual(true, enterPushes.Any(e => (string)e[0]! == "RpcActivateQuests"), "100101: RpcActivateQuests pushed on enter");
                        AssertEqual(true, enterPushes.Any(e => (string)e[0]! == "RpcQuestUpdate"), "100101: RpcQuestUpdate(InProgress) pushed on enter");
                        AssertEqual(true, enterPushes.Any(e => (string)e[0]! == "RpcUpdateBtState"), "100101: RpcUpdateBtState(Running) pushed on enter");
                        AssertEqual(true, enterPushes.Any(e => (string)e[0]! == "RpcBtStart"), "100101: RpcBtStart pushed on enter");
                        int idxAct = enterPushes.FindIndex(e => (string)e[0]! == "RpcActivateQuests");
                        int idxQUpd = enterPushes.FindIndex(e => (string)e[0]! == "RpcQuestUpdate");
                        int idxBtState = enterPushes.FindIndex(e => (string)e[0]! == "RpcUpdateBtState");
                        int idxBtStart = enterPushes.FindIndex(e => (string)e[0]! == "RpcBtStart");
                        AssertEqual(true, idxAct >= 0 && idxAct < idxQUpd && idxQUpd < idxBtState && idxBtState < idxBtStart,
                            "100101: RpcActivateQuests -> RpcQuestUpdate -> RpcUpdateBtState(Running) -> RpcBtStart ordering");
                        AssertEqual(true, enterPushes.Any(e => (string)e[0]! == "RpcSetSystemFuncEntryEnableBatchRequest"),
                            "100101: Node 5 enteac disables system funcs");
                        AssertEqual(true, enterPushes.Any(e => (string)e[0]! == "RpcBtObjectiveStartUpComplete"),
                            "100101: Node 5 StartUpComplete pushed");

                        byte[] BtComplete(int nodeId) => MessagePackSerializer.Serialize(new Dictionary<string, object>
                        {
                            ["k"] = new Dictionary<string, object> { ["i"] = 1, ["hi"] = 10010101, ["t"] = 0 },
                            ["oi"] = nodeId,
                        });

                        // Complete Node 5 (Drama_100101_003) via client RpcDramaFinishNotify -> enters Node 3 (Drama_100101_001):
                        // LoadNpc 140000014, PlayBGM, AddTrialNpcToTeam [3508], AddBuff 3508012/3510001.
                        AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon",
                            new object[] { "RpcDramaFinishNotify", BigWorldXRpc.Args("Drama_100101_003", 0, new Dictionary<int, List<int>>()), (byte)1, 0, (byte)15 }).Code,
                            "100101: complete Node 5 via RpcDramaFinishNotify");
                        List<object?[]> node3Pushes = client.XRpcPushes("XRpcCommon");
                        List<object?[]> node3CompPushes = client.XRpcPushes("XRpcComponentAction");
                        AssertEqual(true, node3Pushes.Any(e => (string)e[0]! == "RpcLevelActionClientExecute"),
                            "100101: Node 3 PlayBGM dispatched via RpcLevelActionClientExecute");
                        object?[] trialPush = node3Pushes.Single(e => (string)e[0]! == "RpcAddTrialNpcToTeam");
                        object?[] trialArgs = MessagePackSerializer.Deserialize<object?[]>((byte[])trialPush[1]!);
                        AssertEqual((100101L, 1L), (BwInt(trialArgs[0]), BwInt(trialArgs[1])),
                            "100101: RpcAddTrialNpcToTeam targets level 100101 with AddMode=1 (Cover)");
                        AssertEqual(false, node3CompPushes.Any(e => (string)e[0]! == "RepBuff"),
                            "100101: Node 3 sends zero legacy RepBuff pushes");
                        List<object?[]> buffPushes = node3CompPushes.Where(e => (string)e[0]! == "RpcRequestAddBuff").ToList();
                        AssertEqual(2, buffPushes.Count, "100101: Node 3 pushes both FlyCombat buffs (3508012, 3510001) via RpcRequestAddBuff");
                        int activeNpcUuid101 = BigWorldActors.TeamNpcUuid(harness.Session, 100101, BigWorldBtRuntime.GetMainlineCurNpcPos(harness.Session));
                        AssertEqual(true, BigWorldActors.TryGetUuid(harness.Session, 100101, BigWorldActors.NpcType, 140000014, out int npc140000014Uuid),
                            "100101: Node 3 loads NPC 140000014");
                        Dictionary<long, (long TargetUuid, long LauncherUuid)> buffsByTid101 = buffPushes.ToDictionary(
                            e => BwInt(MessagePackSerializer.Deserialize<object?[]>((byte[])e[1]!)[0]),
                            e => (BwInt(e[5]), BwInt(MessagePackSerializer.Deserialize<object?[]>((byte[])e[1]!)[3])));
                        AssertEqual(((long)activeNpcUuid101, (long)activeNpcUuid101), buffsByTid101[3508012L],
                            "100101: buff 3508012 targets activeNpcUuid with LauncherUUID == activeNpcUuid");
                        AssertEqual(((long)npc140000014Uuid, 0L), buffsByTid101[3510001L],
                            "100101: buff 3510001 targets NPC 140000014 with LauncherUUID == 0");

                        // Acknowledge Node 3 PlayBGM client execute (ActionListId = 2, range 1..1) -> StartUpComplete for Node 3.
                        byte[] finishPlayBgm = BigWorldLevelActions.BuildFinishMessage(2, 1, 1,
                            new BtObjectiveActionContext(1, 10010101, 0, 3, 2, 100101));
                        AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon",
                            new object[] { "RpcLevelActionClientExecuteFinish", finishPlayBgm, (byte)1, 0, (byte)15 }).Code,
                            "100101: Node 3 PlayBGM client finish accepted");
                        AssertEqual(true, client.XRpcPushes("XRpcCommon").Any(e => (string)e[0]! == "RpcBtObjectiveStartUpComplete"),
                            "100101: Node 3 StartUpComplete pushed after PlayBGM finish");

                        // Complete Node 3 -> Node 4 (StopBgm exitac) -> Node 6 (AchievementComplete 1045010101) -> Node 7 (RequestEnterInstLevel 100102).
                        AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon",
                            new object[] { "RpcBtObjectiveCompleteRequest", BtComplete(3), (byte)1, 0, (byte)15 }).Code,
                            "100101: complete Node 3");
                        client.XRpcPushes("XRpcCommon");
                        AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon",
                            new object[] { "RpcBtObjectiveCompleteRequest", BtComplete(4), (byte)1, 0, (byte)15 }).Code,
                            "100101: complete Node 4");
                        object?[] stopBgmPush = client.XRpcPushes("XRpcCommon").Single(e => (string)e[0]! == "RpcLevelActionClientExecute");
                        var stopBgmMap = MessagePackSerializer.Deserialize<Dictionary<object, object?>>((byte[])stopBgmPush[1]!);
                        int stopBgmListId = (int)BwInt(stopBgmMap["ActionListId"]);
                        byte[] finishStopBgm = BigWorldLevelActions.BuildFinishMessage(stopBgmListId, 0, 0,
                            new BtObjectiveActionContext(1, 10010101, 0, 4, 5, 100101));
                        AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon",
                            new object[] { "RpcLevelActionClientExecuteFinish", finishStopBgm, (byte)1, 0, (byte)15 }).Code,
                            "100101: Node 4 StopBgm finish accepted");
                        AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon",
                            new object[] { "RpcBtObjectiveCompleteRequest", BtComplete(6), (byte)1, 0, (byte)15 }).Code,
                            "100101: complete Node 6");
                        BigWorldMainlineData afterNode6 = BigWorldMainlineData.LoadOrCreate(playerId);
                        AssertEqual(true, afterNode6.Stages.TryGetValue(10450101, out var stRec)
                            && (stRec.PendingCompletedAchievementIds.Contains(1045010101) || stRec.CompletedAchievementIds.Contains(1045010101)),
                            "100101: Node 6 AchievementComplete persisted 1045010101 on stage 10450101");

                        AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon",
                            new object[] { "RpcBtObjectiveCompleteRequest", BtComplete(7), (byte)1, 0, (byte)15 }).Code,
                            "100101: complete Node 7 (DlcAvgFinish)");
                        List<object?[]> node7Pushes = client.XRpcPushes("XRpcCommon");
                        AssertEqual(true, node7Pushes.Any(e => (string)e[0]! == "RpcPlayerSwitchLevelNotify"),
                            "100101: Node 7 transitions to level 100102 via RpcPlayerSwitchLevelNotify");
                        AssertEqual(true, node7Pushes.Any(e => (string)e[0]! == "RpcDestroyBt"),
                            "100101: completed QuestData_10010101 BT destroyed");
                        AssertEqual(true, node7Pushes.Any(e => (string)e[0]! == "RpcRemoveQuest"
                            && (int)BwInt(MessagePackSerializer.Deserialize<object?[]>((byte[])e[1]!)[0]) == 10010101),
                            "100101: completed QuestData_10010101 removed from XQuestManager");
                        AssertEqual(100102, BigWorldMainlineData.LoadOrCreate(playerId).LastLevelId,
                            "100101: MainlineData.LastLevelId updated to 100102");
                        AssertEqual(0, player.BigWorldState.TrialNpcIds.Count,
                            "100101: SkyGarden TrialNpcIds untouched by Mainline trial team");
                    }

                    // Client-spawned combat actor replicate for active Mainline level accepted.
                    int activeMainlineLevel = BigWorldMainlineData.LoadOrCreate(playerId).LastLevelId;
                    AssertEqual(0, client.Call<XRpcActorReplicateResponse>("XRpcActorReplicate",
                        new object?[] { "XMissile", Array.Empty<byte>(), 1, activeMainlineLevel, false, 9001, 0, Array.Empty<byte>(), 1, (int)playerId }).Code,
                        $"Mainline level {activeMainlineLevel}: XRpcActorReplicate accepted for active Mainline levelId");

                    // 45-4 (Stage 10450104 / Level 100103 / QuestData_10010301): verify 70000004 is replicated and interactable,
                    // Node 3 completes Caption10010301, RpcPlayerInteractRequest on 70000004 plays Drama_100103_006, and Node 4 advances to Node 5.
                    if (targetLevelId == 100101)
                    {
                        BigWorldMainlineData d45 = BigWorldMainlineData.LoadOrCreate(playerId);
                        d45.ActiveStageId = 10450104;
                        d45.LastLevelId = 100103;
                        d45.Save();
                        BigWorldBtRuntime.Reset(harness.Session);
                        BigWorldLevelActions.Reset(harness.Session);
                        BigWorldEnterWorldResponse enter45 = client.Call<BigWorldEnterWorldResponse>("BigWorldEnterWorldRequest",
                            new BigWorldEnterWorldRequest { WorldId = mainlineWorldId, LevelId = 100103, UniverseType = 2 });
                        AssertEqual(0, enter45.Code, "100103: BigWorldEnterWorldRequest succeeds");
                        object?[] repLevel45 = MessagePackSerializer.Deserialize<object?[]>(enter45.EnterResultData!.LevelData!);
                        object?[] reps45 = (object?[])((object?[])repLevel45[2]!)[0]!;
                        AssertEqual(1, reps45.Cast<object?[]>().Count(r => (string)r[0]! == "XPlayer" && BwInt(r[9]) == playerId),
                            "100103: XPlayer replicated for player controller");
                        client.XRpcPushes("XRpcCommon");
                        client.Call<object?>("LoadCompleteRequest", new Dictionary<string, object>());
                        client.XRpcPushes("XRpcCommon");
                        AssertEqual(true, BigWorldActors.TryGetUuid(harness.Session, 100103, BigWorldActors.SceneObjectType, 70000004, out int watchUuid),
                            "100103: scene object 70000004 replicated on level enter");
                        AssertEqual(true, BigWorldActors.IsInteractable(harness.Session, BigWorldActors.SceneObjectType, 70000004),
                            "100103: scene object 70000004 is interactable on Mainline level");

                        AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon",
                            new object[] { "RpcPlayerEnterLevelComplete", BigWorldXRpc.Args(), (byte)1, 100103, (byte)15 }).Code,
                            "100103: RpcPlayerEnterLevelComplete starts QuestData_10010301");
                        // Finish Node 3 enteac[0..0] (ScreenFadeIn) and enteac[2..2] (ScreenFadeOut).
                        List<object?[]> p0 = client.XRpcPushes("XRpcCommon");
                        var exec0 = MessagePackSerializer.Deserialize<Dictionary<object, object?>>(
                            (byte[])p0.Single(e => (string)e[0]! == "RpcLevelActionClientExecute")[1]!);
                        int listId3Enter = (int)BwInt(exec0["ActionListId"]);
                        AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon",
                            new object[] { "RpcLevelActionClientExecuteFinish",
                                BigWorldLevelActions.BuildFinishMessage(listId3Enter, 0, 0, new BtObjectiveActionContext(1, 10010301, 0, 3, 2, 100103)),
                                (byte)1, 0, (byte)15 }).Code,
                            "100103: Node 3 ScreenFadeIn finish accepted");
                        client.XRpcPushes("XRpcCommon");
                        AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon",
                            new object[] { "RpcLevelActionClientExecuteFinish",
                                BigWorldLevelActions.BuildFinishMessage(listId3Enter, 2, 2, new BtObjectiveActionContext(1, 10010301, 0, 3, 2, 100103)),
                                (byte)1, 0, (byte)15 }).Code,
                            "100103: Node 3 ScreenFadeOut finish accepted");
                        // UseCommonPlaceIdParam loaded 70000008 during Node 3 enteac[3].
                        AssertEqual(true, BigWorldActors.TryGetUuid(harness.Session, 100103, BigWorldActors.SceneObjectType, 70000008, out _),
                            "100103: Node 3 LoadSceneObject (UseCommonPlaceIdParam) loaded 70000008");

                        // Finish Node 3 exitac[0..0] (PlayDramaCaption Caption10010301) -> Node 4 starts with Progress + NavPoint.
                        List<object?[]> p1 = client.XRpcPushes("XRpcCommon");
                        var execCaption = MessagePackSerializer.Deserialize<Dictionary<object, object?>>(
                            (byte[])p1.Single(e => (string)e[0]! == "RpcLevelActionClientExecute")[1]!);
                        int listId3Exit = (int)BwInt(execCaption["ActionListId"]);
                        AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon",
                            new object[] { "RpcLevelActionClientExecuteFinish",
                                BigWorldLevelActions.BuildFinishMessage(listId3Exit, 0, 0, new BtObjectiveActionContext(1, 10010301, 0, 3, 5, 100103)),
                                (byte)1, 0, (byte)15 }).Code,
                            "100103: Node 3 Caption10010301 finish accepted");
                        List<object?[]> node4StartPushes = client.XRpcPushes("XRpcCommon");
                        var createNode4 = MessagePackSerializer.Deserialize<Dictionary<object, object?>>(
                            (byte[])node4StartPushes.Single(e => (string)e[0]! == "RpcCreateBtNode")[1]!);
                        var node4Obj = (Dictionary<object, object?>)((Dictionary<object, object?>)createNode4["n"]!)["obj"]!;
                        byte[]? node4ProgressBytes = node4Obj["p"] as byte[];
                        AssertEqual(true, node4ProgressBytes is { Length: > 0 }, "100103: Node 4 RepBtObjective.Progress is non-null");
                        object?[] node4Progress = MessagePackSerializer.Deserialize<object?[]>(node4ProgressBytes!);
                        AssertEqual((1, 0L), (node4Progress.Length, BwInt(node4Progress[0])), "100103: Node 4 InteractCompleteProgress = [0]");
                        object?[] addNavPush = node4StartPushes.Single(e => (string)e[0]! == "RpcAddQuestNavPointForLevelSceneObject");
                        object?[] addNavArgs = MessagePackSerializer.Deserialize<object?[]>((byte[])addNavPush[1]!);
                        int node4NavId = (int)BwInt(addNavArgs[0]);
                        AssertEqual((18, 100103L, 10010301L, 4L, 4L, 1L, 4L, 70000004L),
                            (addNavArgs.Length, BwInt(addNavArgs[1]), BwInt(addNavArgs[2]), BwInt(addNavArgs[3]), BwInt(addNavArgs[7]), BwInt(addNavArgs[14]), BwInt(addNavArgs[16]), BwInt(addNavArgs[17])),
                            "100103: Node 4 spawns nav point for scene object 70000004 with authoritative QuestType=4 and BtId=1");
                        var btAddNavs = MessagePackSerializer.Deserialize<Dictionary<object, object?>>(
                            (byte[])node4StartPushes.Single(e => (string)e[0]! == "RpcBtObjectiveAddNavPoints")[1]!);
                        var npim = (Dictionary<object, object?>)btAddNavs["npim"]!;
                        AssertEqual((4L, (long)node4NavId), (BwInt(btAddNavs["oi"]), BwInt(npim.Single(kv => BwInt(kv.Key) == 3).Value)),
                            "100103: Node 4 RpcBtObjectiveAddNavPoints maps configId 3 -> navId");

                        // Interact with 70000004 (OptionId = 1 -> Drama_100103_006).
                        int launcherUuid = BigWorldActors.TeamNpcUuid(harness.Session, 100103, 0);
                        AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon",
                            new object[] { "RpcPlayerInteractRequest",
                                BigWorldXRpc.Args((int)playerId, 1, launcherUuid, watchUuid, 70000004, BigWorldActors.SceneObjectType, 100103, 1),
                                (byte)1, 100103, (byte)15 }).Code,
                            "100103: RpcPlayerInteractRequest on 70000004 succeeds");
                        List<object?[]> interactPushes = client.XRpcPushes("XRpcCommon");
                        var execDrama = MessagePackSerializer.Deserialize<Dictionary<object, object?>>(
                            (byte[])interactPushes.Single(e => (string)e[0]! == "RpcLevelActionClientExecute")[1]!);
                        int dramaListId = (int)BwInt(execDrama["ActionListId"]);
                        AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon",
                            new object[] { "RpcLevelActionClientExecuteFinish",
                                BigWorldLevelActions.BuildFinishMessage(dramaListId, 0, 0,
                                    new ActorInteractActionContext(launcherUuid, 1, BigWorldActors.SceneObjectType, 70000004, 100103, 1)),
                                (byte)1, 0, (byte)15 }).Code,
                            "100103: Drama_100103_006 finish completes Node 4");
                        List<object?[]> afterNode4 = client.XRpcPushes("XRpcCommon");
                        object?[] finishInteractPush = afterNode4.Single(e => (string)e[0]! == "RpcNpcInteractFinishNotify");
                        object?[] finishInteractArgs = MessagePackSerializer.Deserialize<object?[]>((byte[])finishInteractPush[1]!);
                        AssertEqual((1, 0L), (finishInteractArgs.Length, BwInt(finishInteractArgs[0])),
                            "100103: RpcNpcInteractFinishNotify carries 7.0 EInteractFinishKind.Completed (0)");
                        AssertEqual(true, afterNode4.Any(e => (string)e[0]! == "RpcRemoveNavPoint"
                            && (int)BwInt(MessagePackSerializer.Deserialize<object?[]>((byte[])e[1]!)[0]) == node4NavId),
                            "100103: Node 4 completion removes its nav point");
                        AssertEqual(true, afterNode4.Any(e => (string)e[0]! == "RpcCreateBtNode"
                            && BwInt(((Dictionary<object, object?>)MessagePackSerializer.Deserialize<Dictionary<object, object?>>((byte[])e[1]!)["n"]!)["i"]) == 5),
                            "100103: Node 4 completion creates Node 5");
                        AssertEqual(false, BigWorldActors.IsInteractable(harness.Session, BigWorldActors.SceneObjectType, 70000004),
                            "100103: Node 4 exitac disabled 70000004 interactable");

                        // Complete Node 5 (ReachTargetPosition) -> exitac runs [0..2] (Drama_100103_002 + ScreenFadeIn),
                        // then server loads enemies 70000002..70000010, then [4..4] TeleportPlayer, then [7..7] ScreenFadeOut -> Node 6 (KillEnemy).
                        AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                            "RpcBtObjectiveCompleteRequest",
                            MessagePackSerializer.Serialize(new Dictionary<string, object>
                            {
                                ["k"] = new Dictionary<string, int> { ["i"] = 1, ["hi"] = 10010301, ["t"] = 0 },
                                ["oi"] = 5,
                            }),
                            (byte)1, 100103, (byte)15 }).Code,
                            "100103: Node 5 ReachTargetPosition complete accepted");
                        List<object?[]> node5Step1 = client.XRpcPushes("XRpcCommon");
                        var exec5a = MessagePackSerializer.Deserialize<Dictionary<object, object?>>(
                            (byte[])node5Step1.Single(e => (string)e[0]! == "RpcLevelActionClientExecute")[1]!);
                        int listId5 = (int)BwInt(exec5a["ActionListId"]);
                        // Finish [0..2] -> triggers server LoadNpc [70000002..70000010] + RpcSetCombatState(true) + TeleportPlayer [4..4].
                        AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                            "RpcLevelActionClientExecuteFinish",
                            BigWorldLevelActions.BuildFinishMessage(listId5, 0, 2, new BtObjectiveActionContext(1, 10010301, 0, 5, 5, 100103)),
                            (byte)1, 100103, (byte)15 }).Code,
                            "100103: Node 5 exitac [0..2] finish accepted");
                        List<object?[]> node5LoadPushes = client.XRpcPushes("XRpcCommon");
                        AssertEqual(true, node5LoadPushes.Any(e => (string)e[0]! == "RpcSetCombatState"
                            && (bool)MessagePackSerializer.Deserialize<Dictionary<object, object?>>((byte[])e[1]!)["IsInCombat"]!),
                            "100103: spawning combat enemies 70000002..70000010 switches client to IsInCombat=true");
                        // Verify enemy 70000002 replicate carries Camp=2, XAIComponent, XStateTreeComponent, XNpcDecisionClusterComponent, XLevelPlayStateTreeComponent.
                        object?[] enemyRep = MessagePackSerializer.Deserialize<object?[]>(
                            BigWorldModule.BuildLevelNpcReplicate(player, 100103, BigWorldModule.LevelNpcOf(100103, 70000002)!, 0x9F, 15, 1));
                        object?[] enemyRepNpc = MessagePackSerializer.Deserialize<object?[]>((byte[])enemyRep[1]!);
                        AssertEqual(2L, BwInt(enemyRepNpc[4]), "100103: combat enemy 70000002 Camp = EnemyCamp (2)");
                        object?[][] enemyCompEntries = MessagePackSerializer.Deserialize<object?[]>((byte[])enemyRep[7]!).Cast<object?[]>().ToArray();
                        string[] enemyComps = enemyCompEntries.Select(c => (string)c[1]!).ToArray();
                        AssertEqual((true, true, true, true),
                            (enemyComps.Contains("XAIComponent"), enemyComps.Contains("XStateTreeComponent"),
                             enemyComps.Contains("XNpcDecisionClusterComponent"), enemyComps.Contains("XLevelPlayStateTreeComponent")),
                            "100103: combat enemy carries 7.0 AI & StateTree components");
                        // XNpcDecisionClusterComponent must carry RepNpcDecisionClusterComponent [ClusterId=1003] from LevelNpc.tsv.
                        object?[] dcEntry = enemyCompEntries.Single(c => (string)c[1]! == "XNpcDecisionClusterComponent");
                        object?[] dcRep = MessagePackSerializer.Deserialize<object?[]>((byte[])dcEntry[0]!);
                        AssertEqual((1, 1003L), (dcRep.Length, BwInt(dcRep[0])),
                            "100103: combat enemy 70000002 XNpcDecisionClusterComponent carries ClusterId=1003");
                        // Player NPC 7009 (SkillBallLayerCount=1) gets XSkillBallChargeComponent [1, nil]; 3004 (0) does not.
                        object?[][] npc7009Comps = MessagePackSerializer.Deserialize<object?[]>(
                            BigWorldModule.BuildNpcComponents(player, new Theatre5WorldNpcData { Id = 7009 }, 0x1F, isBackstage: false)).Cast<object?[]>().ToArray();
                        object?[] sbcEntry = npc7009Comps.Single(c => (string)c[1]! == "XSkillBallChargeComponent");
                        object?[] sbcRep = MessagePackSerializer.Deserialize<object?[]>((byte[])sbcEntry[0]!);
                        AssertEqual((2, 1L, true, true),
                            (sbcRep.Length, BwInt(sbcRep[0]), sbcRep[1] is null,
                             !MessagePackSerializer.Deserialize<object?[]>(
                                 BigWorldModule.BuildNpcComponents(player, new Theatre5WorldNpcData { Id = 3004 }, 0x1F, isBackstage: false))
                                 .Cast<object?[]>().Any(c => (string)c[1]! == "XSkillBallChargeComponent")),
                            "7.0 XSkillBallChargeComponent emitted with [LayerCount, nil] iff SkillBallLayerCount >= 1");
                        // SendNpcScriptInit replays Lua ScriptInit(false) magics/additives for distinct combat characters (7009 & 7000).
                        BigWorldModule.SendNpcScriptInit(harness.Session, 100103, 0x32F, 7009);
                        List<int> init7009Magics = [];
                        for (int i = 0; i < 18; i++)
                        {
                            Packet.Push p = MessagePackSerializer.Deserialize<Packet.Push>(harness.ReadPacket($"7009 init push {i}").Content);
                            AssertEqual("XRpcCommon", p.Name, "7009 init push is XRpcCommon");
                            object?[] env = MessagePackSerializer.Deserialize<object?[]>(p.Content);
                            AssertEqual("RpcMagic", (string)env[0]!, "7009 init push is RpcMagic");
                            object?[] mArgs = MessagePackSerializer.Deserialize<object?[]>((byte[])env[1]!);
                            AssertEqual(13, mArgs.Length, "7.0 RpcMagic has 13 keys");
                            init7009Magics.Add((int)BwInt(mArgs[6]));
                        }
                        AssertEqual((true, 4, 4),
                            (init7009Magics.Contains(7009502), init7009Magics.Count(m => m == 7009514), init7009Magics.Count(m => m == 7009515)),
                            "SendNpcScriptInit 7009 replays HeavyEnergy magic 7009502 and 4x ball magics 7009514/7009515");
                        BigWorldModule.SendNpcScriptInit(harness.Session, 100103, 0x33F, 7000);
                        int init7000Additives = 0;
                        List<int> init7000Magics = [];
                        for (int i = 0; i < 9; i++)
                        {
                            Packet.Push p = MessagePackSerializer.Deserialize<Packet.Push>(harness.ReadPacket($"7000 init push {i}").Content);
                            object?[] env = MessagePackSerializer.Deserialize<object?[]>(p.Content);
                            if (p.Name == "XRpcComponentAction" && (string)env[0]! == "RpcAddAttribAdditive")
                                init7000Additives++;
                            else if (p.Name == "XRpcCommon" && (string)env[0]! == "RpcMagic")
                                init7000Magics.Add((int)BwInt(MessagePackSerializer.Deserialize<object?[]>((byte[])env[1]!)[6]));
                        }
                        AssertEqual((4, true), (init7000Additives, init7000Magics.Contains(7000036)),
                            "SendNpcScriptInit 7000 replays 4 RpcAddAttribAdditive pushes and RpcMagic 7000036");
                        // WeaponEquipId replication: 7009 has [700901, 700902], 5001 (single-weapon) has 1, 3004 has none;
                        // XRepEquip has 7 keys (IsHide from Equip.tsv DefaultHide) + 5 components incl. XEquipTimeComponent.
                        AssertEqual("700901,700902", string.Join(",", BigWorldModule.NpcWeaponEquipIds(7009)), "Npc 7009 WeaponEquipIds");
                        AssertEqual(1, BigWorldModule.NpcWeaponEquipIds(5001).Count, "single-weapon Npc 5001 has exactly 1 WeaponEquipId");
                        AssertEqual(0, BigWorldModule.NpcWeaponEquipIds(3004).Count, "Npc 3004 has no WeaponEquipIds");
                        object?[] eqRep = MessagePackSerializer.Deserialize<object?[]>(
                            BigWorldModule.BuildEquipReplicate(100103, 700901, 0x32F, 0x34F, 1, 0, checked((int)player.PlayerData.Id)));
                        object?[] eqContent = MessagePackSerializer.Deserialize<object?[]>((byte[])eqRep[1]!);
                        object?[][] eqComps = MessagePackSerializer.Deserialize<object?[]>((byte[])eqRep[7]!).Cast<object?[]>().ToArray();
                        AssertEqual(("XEquip", 7, 700901L, (long)0x32F, false, 5, true, true),
                            ((string)eqRep[0]!, eqContent.Length, BwInt(eqContent[0]), BwInt(eqContent[1]), (bool)eqContent[2]!, eqComps.Length,
                             eqComps.Any(c => (string)c[1]! == "XEquipTimeComponent" && c[0] is byte[] { Length: > 0 }),
                             eqComps.Any(c => (string)c[1]! == "XEquipAnimatorComponent" && c[0] is byte[] { Length: > 0 })),
                            "7.0 XEquip replicate carries XRepEquip (7 keys, IsHide=false) and 5 components incl. non-null Animator & Time");
                        object?[] hiddenEq = MessagePackSerializer.Deserialize<object?[]>(
                            BigWorldModule.BuildEquipReplicate(100103, 700001, 0x32F, 0x35F, 1, 0, checked((int)player.PlayerData.Id)));
                        AssertEqual(true, (bool)MessagePackSerializer.Deserialize<object?[]>((byte[])hiddenEq[1]!)[2]!,
                            "7.0 XEquip 700001 carries DefaultHide=true in XRepEquip.IsHide");
                        // Finish [4..4] TeleportPlayer and [7..7] ScreenFadeOut -> Node 6 (KillEnemy) opens.
                        AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                            "RpcLevelActionClientExecuteFinish",
                            BigWorldLevelActions.BuildFinishMessage(listId5, 4, 4, new BtObjectiveActionContext(1, 10010301, 0, 5, 5, 100103)),
                            (byte)1, 100103, (byte)15 }).Code,
                            "100103: Node 5 exitac [4..4] finish accepted");
                        client.XRpcPushes("XRpcCommon");
                        AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                            "RpcLevelActionClientExecuteFinish",
                            BigWorldLevelActions.BuildFinishMessage(listId5, 7, 7, new BtObjectiveActionContext(1, 10010301, 0, 5, 5, 100103)),
                            (byte)1, 100103, (byte)15 }).Code,
                            "100103: Node 5 exitac [7..7] finish accepted");
                        List<object?[]> afterNode5 = client.XRpcPushes("XRpcCommon");
                        AssertEqual(true, afterNode5.Any(e => (string)e[0]! == "RpcCreateBtNode"
                            && BwInt(((Dictionary<object, object?>)MessagePackSerializer.Deserialize<Dictionary<object, object?>>((byte[])e[1]!)["n"]!)["i"]) == 6),
                            "100103: Node 5 completion creates Node 6 (KillEnemy)");
                        // Kill all 9 enemies 70000002..70000010 -> RpcSetCombatState(false) + Node 6 completes + Node 8 opens.
                        List<object?[]> lastKillPushes = [];
                        for (int pid = 70000002; pid <= 70000010; pid++)
                        {
                            AssertEqual(true, BigWorldActors.TryGetUuid(harness.Session, 100103, BigWorldActors.NpcType, pid, out int enemyUuid),
                                $"100103: enemy {pid} has tracked UUID");
                            AssertEqual(0, client.Call<XRpcActorActionResponse>("XRpcActorAction", new object[] {
                                "XRpcNpcDieRequest", BigWorldXRpc.Args(enemyUuid, 0, 0), (byte)1, 100103, (byte)15, 0 }).Code,
                                $"100103: kill enemy {pid}");
                            lastKillPushes = client.XRpcPushes("XRpcCommon");
                        }
                        AssertEqual(true, lastKillPushes.Any(e => (string)e[0]! == "RpcSetCombatState"
                            && !(bool)MessagePackSerializer.Deserialize<Dictionary<object, object?>>((byte[])e[1]!)["IsInCombat"]!),
                            "100103: killing last enemy switches client back to IsInCombat=false");
                        // Finish Node 6 exitac [0..0] (SetMusicSourceSelector) -> unloads 70000013 and advances to Node 8.
                        var exec6 = MessagePackSerializer.Deserialize<Dictionary<object, object?>>(
                            (byte[])lastKillPushes.Single(e => (string)e[0]! == "RpcLevelActionClientExecute")[1]!);
                        int listId6 = (int)BwInt(exec6["ActionListId"]);
                        AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                            "RpcLevelActionClientExecuteFinish",
                            BigWorldLevelActions.BuildFinishMessage(listId6, 0, 0, new BtObjectiveActionContext(1, 10010301, 0, 6, 5, 100103)),
                            (byte)1, 100103, (byte)15 }).Code,
                            "100103: Node 6 exitac [0..0] finish accepted");
                        List<object?[]> afterNode6 = client.XRpcPushes("XRpcCommon");
                        AssertEqual(true, afterNode6.Any(e => (string)e[0]! == "RpcCreateBtNode"
                            && BwInt(((Dictionary<object, object?>)MessagePackSerializer.Deserialize<Dictionary<object, object?>>((byte[])e[1]!)["n"]!)["i"]) == 8),
                            "100103: Node 6 completion advances to Node 8");

                        // Re-entering 100103 (ShouldSaveInstLevelProgress=0) must clear prior ActorOverrides so 70000004 is interactable again.
                        BigWorldEnterWorldResponse reenter45 = client.Call<BigWorldEnterWorldResponse>("BigWorldEnterWorldRequest",
                            new BigWorldEnterWorldRequest { WorldId = mainlineWorldId, LevelId = 100103, UniverseType = 2 });
                        AssertEqual(0, reenter45.Code, "100103: re-enter succeeds");
                        client.XRpcPushes("XRpcCommon");
                        AssertEqual(true, BigWorldActors.IsInteractable(harness.Session, BigWorldActors.SceneObjectType, 70000004),
                            "100103: re-enter resets 70000004 interactable override");

                        // 3009 ControlMobSpawner (70000005 in 100103): Activate spawns 5 looping mobs (ClusterId=3005), killing all 5 respawns, Complete removes them.
                        AssertEqual(true, BigWorldMobSpawner.HasConfig(100103, 70000005), "100103 MobSpawner 70000005 imported");
                        BigWorldMobSpawner.Control(harness.Session, 100103, 70000005, 0);
                        List<int> spawnerUuids = [];
                        // 5 mobs x (XRpcActorReplicate + RpcActorChangeController) + 1 RpcSetCombatState(true) = 11 pushes.
                        for (int i = 0; i < 11; i++)
                        {
                            Packet.Push push = MessagePackSerializer.Deserialize<Packet.Push>(harness.ReadPacket($"MobSpawner activate push {i}").Content);
                            if (push.Name == "XRpcActorReplicate")
                            {
                                object?[] rep = MessagePackSerializer.Deserialize<object?[]>(push.Content);
                                if ((string)rep[0]! == "XNpc")
                                {
                                    spawnerUuids.Add((int)BwInt(rep[5]));
                                    object?[][] comps = MessagePackSerializer.Deserialize<object?[]>((byte[])rep[7]!).Cast<object?[]>().ToArray();
                                    object?[] dc = MessagePackSerializer.Deserialize<object?[]>((byte[])comps.Single(c => (string)c[1]! == "XNpcDecisionClusterComponent")[0]!);
                                    AssertEqual(3005L, BwInt(dc[0]), "MobSpawner 70000005 enemy carries DecisionClusterId=3005");
                                }
                            }
                        }
                        AssertEqual(5, spawnerUuids.Count, "MobSpawner 70000005 Activate spawns 5 enemies");
                        int respawned = 0;
                        foreach (int u in spawnerUuids)
                        {
                            AssertEqual(0, client.Call<XRpcActorActionResponse>("XRpcActorAction", new object[] {
                                "XRpcNpcDieRequest", BigWorldXRpc.Args(u, 0, 0), (byte)1, 100103, (byte)15, 0 }).Code,
                                $"MobSpawner kill enemy {u}");
                            respawned += client.XRpcPushes("XRpcActorReplicate").Count(r => (string)r[0]! == "XNpc");
                            client.XRpcPushes("XRpcCommon");
                        }
                        AssertEqual(5, respawned, "MobSpawner 70000005 (IsLoop=true) respawns next wave of 5 on wipe");
                        BigWorldMobSpawner.Control(harness.Session, 100103, 70000005, 5);
                        int removed = 0;
                        bool combatCleared = false;
                        // 5 XRpcRemoveActor + 1 RpcSetCombatState(false) on final mob removal = 6 pushes.
                        for (int i = 0; i < 6; i++)
                        {
                            Packet.Push push = MessagePackSerializer.Deserialize<Packet.Push>(harness.ReadPacket($"MobSpawner despawn push {i}").Content);
                            if (push.Name == "XRpcCommon")
                            {
                                object?[] env = MessagePackSerializer.Deserialize<object?[]>(push.Content);
                                if ((string)env[0]! == "XRpcRemoveActor")
                                    removed++;
                                else if ((string)env[0]! == "RpcSetCombatState"
                                    && !(bool)MessagePackSerializer.Deserialize<Dictionary<object, object?>>((byte[])env[1]!)["IsInCombat"]!)
                                    combatCleared = true;
                            }
                        }
                        AssertEqual((5, true), (removed, combatCleared), "MobSpawner 70000005 Complete despawns all 5 enemies and clears combat state");
                        // Verify BuildMobSpawnerNpcReplicate normalizes camp=0 to EnemyCamp (2) and applies wave AttribId override (10010306 vs default 8508).
                        object?[] campNormRep = MessagePackSerializer.Deserialize<object?[]>(
                            BigWorldModule.BuildMobSpawnerNpcReplicate(100103, 85081, 10010306, camp: 0, decisionClusterId: 3005, (0, 0, 0), 0, 0x99F, 1));
                        object?[] defaultAttribRep = MessagePackSerializer.Deserialize<object?[]>(
                            BigWorldModule.BuildMobSpawnerNpcReplicate(100103, 85081, 0, camp: 2, decisionClusterId: 3005, (0, 0, 0), 0, 0x9AF, 2));
                        AssertEqual(2L, BwInt(MessagePackSerializer.Deserialize<object?[]>((byte[])campNormRep[1]!)[4]),
                            "BuildMobSpawnerNpcReplicate normalizes camp=0 to EnemyCamp (2)");
                        byte[] overrideAttribBytes = (byte[])MessagePackSerializer.Deserialize<object?[]>((byte[])campNormRep[7]!)
                            .Cast<object?[]>().Single(c => (string)c[1]! == "XAttribComponent")[0]!;
                        byte[] defaultAttribBytes = (byte[])MessagePackSerializer.Deserialize<object?[]>((byte[])defaultAttribRep[7]!)
                            .Cast<object?[]>().Single(c => (string)c[1]! == "XAttribComponent")[0]!;
                        AssertEqual(false, overrideAttribBytes.SequenceEqual(defaultAttribBytes),
                            "BuildMobSpawnerNpcReplicate applies wave AttribId override 10010306 (differs from default Npc AttribId 8508)");

                        // 5002 EnableLevelPlay -> RpcLevelPlaySetEnableNotify (string-keyed map) & 19018 SetSceneObjectCustomState -> RpcSetSceneObjectSetCustomState.
                        BigWorldActionHandlers.Table[5002](new ActionEnv(harness.Session, 5002,
                            Newtonsoft.Json.Linq.JObject.Parse("{\"LevelPlayId\":701020202,\"Enable\":true}"),
                            new BtObjectiveActionContext(1, 10010301, 0, 12, 2, 100103), 100103));
                        Packet.Push lpPkt = MessagePackSerializer.Deserialize<Packet.Push>(harness.ReadPacket("5002 push").Content);
                        object?[] lpEnv = MessagePackSerializer.Deserialize<object?[]>(lpPkt.Content);
                        AssertEqual("RpcLevelPlaySetEnableNotify", (string)lpEnv[0]!, "5002 EnableLevelPlay RPC name");
                        var lpMap = MessagePackSerializer.Deserialize<Dictionary<object, object?>>((byte[])lpEnv[1]!);
                        AssertEqual((701020202L, 70102L, true), (BwInt(lpMap["LevelPlayId"]), BwInt(lpMap["LevelId"]), (bool)lpMap["Enabled"]!),
                            "5002 EnableLevelPlay sends string-keyed RpcLevelPlaySetEnableNotify with authoritative LevelPlay LevelId");
                        BigWorldActionHandlers.Table[19018](new ActionEnv(harness.Session, 19018,
                            Newtonsoft.Json.Linq.JObject.Parse("{\"PlaceId\":70000004,\"State\":2}"),
                            new BtObjectiveActionContext(1, 10010301, 0, 12, 2, 100103), 100103));
                        Packet.Push csPkt = MessagePackSerializer.Deserialize<Packet.Push>(harness.ReadPacket("19018 push").Content);
                        object?[] csEnv = MessagePackSerializer.Deserialize<object?[]>(csPkt.Content);
                        AssertEqual("RpcSetSceneObjectSetCustomState", (string)csEnv[0]!, "19018 SetSceneObjectCustomState RPC name");
                        object?[] csArgs = MessagePackSerializer.Deserialize<object?[]>((byte[])csEnv[1]!);
                        AssertEqual((0L, 2L, 2L), (BwInt(csArgs[0]), BwInt(csArgs[1]), BwInt(csArgs[2])),
                            "19018 SetSceneObjectCustomState sends [PrevState=0, NewState=2, Reason=LevelAction(2)]");
                        // 100105 record player 130000013 has InitialCustomState=1 -> XSceneObjectCustomStateComponent [1] in replicate;
                        // track objects 140000003/140000017/140000018 have InitialCustomState=0 (no CustomState component) and SpaceAudio=1 (XSpaceAudioComponent).
                        var so13 = BigWorldModule.SceneObjectsOf(100105)[130000013];
                        var soTrack1 = BigWorldModule.SceneObjectsOf(100105)[140000003];
                        AssertEqual((1, 0, 1), (so13.InitialCustomState, soTrack1.InitialCustomState, soTrack1.SpaceAudio),
                            "100105 SceneObject 130000013 InitialCustomState=1; track 140000003 InitialCustomState=0, SpaceAudio=1");
                        object?[] so13Rep = MessagePackSerializer.Deserialize<object?[]>(
                            BigWorldModule.BuildSceneObjectReplicate(player, 100105, so13, 0x18F, 15, 1));
                        object?[][] so13Comps = MessagePackSerializer.Deserialize<object?[]>((byte[])so13Rep[7]!).Cast<object?[]>().ToArray();
                        object?[] so13Cs = MessagePackSerializer.Deserialize<object?[]>((byte[])so13Comps.Single(c => (string)c[1]! == "XSceneObjectCustomStateComponent")[0]!);
                        AssertEqual((1, 1L), (so13Cs.Length, BwInt(so13Cs[0])),
                            "100105 SceneObject 130000013 replicates XSceneObjectCustomStateComponent with RepSceneObjectCustomStateComponent [1]");
                        object?[] track1Rep = MessagePackSerializer.Deserialize<object?[]>(
                            BigWorldModule.BuildSceneObjectReplicate(player, 100105, soTrack1, 0x19F, 15, 2));
                        object?[][] track1Comps = MessagePackSerializer.Deserialize<object?[]>((byte[])track1Rep[7]!).Cast<object?[]>().ToArray();
                        AssertEqual((false, true),
                            (track1Comps.Any(c => (string)c[1]! == "XSceneObjectCustomStateComponent"),
                             track1Comps.Any(c => (string)c[1]! == "XSpaceAudioComponent")),
                            "100105 track 140000003 omits XSceneObjectCustomStateComponent and includes XSpaceAudioComponent");

                        // All 16 interactive Story 45 levels (incl. newly extracted 100104 / QuestData_10010401) must enter cleanly,
                        // have their BT in DlcQuestBt.tsv, and start their BT on RpcPlayerEnterLevelComplete.
                        int[] allStory45Levels = [70101, 70102, 70103, 100101, 100102, 100103, 100104, 100105, 100108, 207000, 207001, 207002, 207003, 207004, 207005, 207006];
                        foreach (int lvl in allStory45Levels)
                        {
                            BigWorldEnterWorldResponse ew = client.Call<BigWorldEnterWorldResponse>("BigWorldEnterWorldRequest",
                                new BigWorldEnterWorldRequest { WorldId = mainlineWorldId, LevelId = lvl, UniverseType = 2 });
                            AssertEqual(0, ew.Code, $"Story 45 level {lvl}: BigWorldEnterWorldRequest succeeds");
                            AssertEqual(true, ew.EnterResultData?.LevelData is { Length: > 0 }, $"Story 45 level {lvl}: non-empty LevelData");
                            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                "RpcPlayerEnterLevelComplete", BigWorldXRpc.Args(), (byte)1, lvl, (byte)15 }).Code,
                                $"Story 45 level {lvl}: RpcPlayerEnterLevelComplete succeeds");
                            List<object?[]> startPushes = client.XRpcPushes("XRpcCommon");
                            AssertEqual(true, startPushes.Any(e => (string)e[0]! == "RpcBtStart"),
                                $"Story 45 level {lvl}: BT starts cleanly (RpcBtStart emitted)");

                            if (lvl == 70101)
                            {
                                // 45-27 (70101 / 700101): Condition 50020007 (Type 10105, stage 10450127) and 50020001 (Type 23104, [10450201, 20700101, 10])
                                // respond dynamically to persisted Mainline stage & challenge-task state.
                                BigWorldMainlineData condData = BigWorldMainlineData.LoadOrCreate(playerId);
                                bool had127 = condData.Stages.TryGetValue(10450127, out var s127) && s127.Passed;
                                if (s127 is not null) { s127.Passed = false; condData.Save(); }
                                AssertEqual(false, BigWorldConditionService.Check(player, 50020007),
                                    "70101: Condition 50020007 (10105) is false when 10450127 is not passed");
                                if (s127 is not null) { s127.Passed = had127; condData.Save(); }
                                AssertEqual(had127, BigWorldConditionService.Check(player, 50020007),
                                    "70101: Condition 50020007 (10105) reflects restored 10450127 passed state");
                                bool had201 = condData.Stages.TryGetValue(10450201, out var s201)
                                    && s201.CompletedChallengeTaskIds.TryGetValue(20700101, out var c201) && c201.Remove(10);
                                if (had201) condData.Save();
                                AssertEqual(false, BigWorldConditionService.Check(player, 50020001),
                                    "70101: Condition 50020001 (23104) is false when challenge objective [20700101, 10] is missing");
                                if (had201) { s201!.CompletedChallengeTaskIds[20700101].Add(10); condData.Save(); }
                                AssertEqual(had201, BigWorldConditionService.Check(player, 50020001),
                                    "70101: Condition 50020001 (23104) is true when challenge objective [20700101, 10] is recorded");
                                BigWorldActors.LoadSceneObjects(harness.Session, 70101, [80000047]);
                                // Redundant OpActivate while already Active must be a no-op (no despawn/respawn).
                                BigWorldMobSpawner.Control(harness.Session, 70101, 80000047, 0);
                                AssertEqual(true, BigWorldMobSpawner.TryGetState(harness.Session, 70101, 80000047, out int spState0)
                                    && spState0 == BigWorldMobSpawner.StateActive,
                                    "70101: LoadSceneObject 80000047 auto-activates immediate MobSpawner");
                                List<int> w1Uuids = [];
                                // 2 (LoadSceneObject 80000047) + 1 (RpcSetCombatState) + 5 x 2 (Wave 1 mobs) = 13 pushes.
                                for (int p = 0; p < 13; p++)
                                {
                                    Packet.Push push = MessagePackSerializer.Deserialize<Packet.Push>(harness.ReadPacket($"70101 spawner w1 push {p}").Content);
                                    if (push.Name == "XRpcActorReplicate")
                                    {
                                        object?[] rep = MessagePackSerializer.Deserialize<object?[]>(push.Content);
                                        if ((string)rep[0]! == "XNpc")
                                            w1Uuids.Add((int)BwInt(rep[5]));
                                    }
                                }
                                AssertEqual(5, w1Uuids.Count, "70101: MobSpawner 80000047 Wave 1 spawns 5 enemies");
                                List<int> w2Uuids = [];
                                bool sawWave1CommanderExp = false;
                                int wave1EnergyDrops = 0;
                                float wave1EnergyTotal = 0f;
                                int wave1PickupBuffCount = 0;
                                foreach (int u in w1Uuids)
                                {
                                    AssertEqual(0, client.Call<XRpcActorActionResponse>("XRpcActorAction", new object[] {
                                        "XRpcNpcDieRequest", BigWorldXRpc.Args(u, 0, 0), (byte)1, 70101, (byte)15, 0 }).Code,
                                        $"70101: kill 80000047 Wave 1 enemy {u}");
                                    foreach (object?[] rep in client.XRpcPushes("XRpcActorReplicate"))
                                        if ((string)rep[0]! == "XNpc")
                                            w2Uuids.Add((int)BwInt(rep[5]));
                                    foreach (object?[] comp in client.XRpcPushes("XRpcComponentAction"))
                                    {
                                        string rn = (string)comp[0]!;
                                        if (rn == "RpcChangeEnergyFloatRequest")
                                        {
                                            object?[] ca = MessagePackSerializer.Deserialize<object?[]>((byte[])comp[1]!);
                                            if (BwInt(ca[0]) == 48)
                                            {
                                                wave1EnergyDrops++;
                                                wave1EnergyTotal += Convert.ToSingle(ca[1]);
                                            }
                                        }
                                        else if (rn == "RpcRequestAddBuff")
                                        {
                                            object?[] ba = MessagePackSerializer.Deserialize<object?[]>((byte[])comp[1]!);
                                            if (BwInt(ba[0]) == 7100547) wave1PickupBuffCount++;
                                        }
                                    }
                                    if (client.HasPush(nameof(NotifyCommanderLevelUpdate)))
                                        sawWave1CommanderExp = true;
                                    client.XRpcPushes("XRpcCommon");
                                }
                                AssertEqual((4, true, true, 1, 1, 60000f),
                                    (w2Uuids.Count,
                                     BigWorldMobSpawner.TryGetWaveState(harness.Session, 70101, 80000047, 1, out int w1State) && w1State == BigWorldMobSpawner.WaveFinish,
                                     sawWave1CommanderExp, wave1EnergyDrops, wave1PickupBuffCount, wave1EnergyTotal),
                                    "70101: clearing Wave 1 marks Finish, spawns Wave 2 (4 enemies), grants Field EXP + aggregated PT energy 60000 (1 push) + deduplicated VFX buff 7100547 (1 push)");
                                foreach (int u in w2Uuids)
                                {
                                    AssertEqual(0, client.Call<XRpcActorActionResponse>("XRpcActorAction", new object[] {
                                        "XRpcNpcDieRequest", BigWorldXRpc.Args(u, 0, 0), (byte)1, 70101, (byte)15, 0 }).Code,
                                        $"70101: kill 80000047 Wave 2 enemy {u}");
                                    client.XRpcPushes("XRpcCommon");
                                    client.XRpcPushes("XRpcComponentAction");
                                }
                                AssertEqual((true, BigWorldMobSpawner.StateCompleted, true, BigWorldMobSpawner.WaveFinish),
                                    (BigWorldMobSpawner.TryGetState(harness.Session, 70101, 80000047, out int spStateDone), spStateDone,
                                     BigWorldMobSpawner.TryGetWaveState(harness.Session, 70101, 80000047, 2, out int w2State), w2State),
                                    "70101: clearing Wave 2 completes MobSpawner 80000047 (StateCompleted=4, Wave 2 Finish=2)");
                                AssertEqual(20L, CommanderModule.LoadOrCreateData(player).BaseExp,
                                    "70101: 80000047 Waves 1+2 grant 10+10=20 Field Experience via RewardDistribution");

                                // 70101 SceneObject Trigger (80000066 迷宫机关隧道3): entering Trigger 1 runs DoSceneObjectAction(80000066, 9040) + 19022
                                // under XLevelLogicLaunchActorTriggerContext, and disables subsequent re-triggers; Exit trigger on 80000088 runs 19037 StopBgm.
                                BigWorldActors.LoadSceneObjects(harness.Session, 70101, [80000066, 80000088]);
                                AssertEqual((true, true),
                                    (BigWorldActors.TryGetUuid(harness.Session, 70101, BigWorldActors.SceneObjectType, 80000066, out int tunnelUuid),
                                     BigWorldActors.TryGetUuid(harness.Session, 70101, BigWorldActors.SceneObjectType, 80000088, out int bgmUuid)),
                                    "70101: LoadSceneObjects replicates server-owned trigger SOs 80000066 and 80000088");
                                // Drain the 4 load pushes (2 per SO).
                                for (int p = 0; p < 4; p++) harness.ReadPacket($"70101 trigger so load {p}");
                                int skkUuid = BigWorldActors.TeamNpcUuid(harness.Session, 70101, BigWorldBtRuntime.GetMainlineCurNpcPos(harness.Session));
                                AssertEqual(0, client.Call<XRpcComponentActionResponse>("XRpcComponentAction", new object[] {
                                    "RpcTriggerInteractNotify", BigWorldXRpc.Args(2, skkUuid, 1, 1, 1), (byte)1, 70101, (byte)15, tunnelUuid }).Code,
                                    "70101: RpcTriggerInteractNotify Enter on 80000066 succeeds");
                                List<object?[]> trigPushes = client.XRpcPushes("XRpcCommon");
                                object?[] execPush = trigPushes.Single(e => (string)e[0]! == "RpcLevelActionClientExecute");
                                int execListId = 0;
                                {
                                    MessagePackReader mr = new((byte[])execPush[1]!);
                                    int mapLen = mr.ReadMapHeader();
                                    string? ctxName = null;
                                    int startIdx = -1, endIdx = -1, ctxPlaceId = 0, ctxTrigId = 0, ctxState = 0;
                                    for (int m = 0; m < mapLen; m++)
                                    {
                                        switch (mr.ReadString())
                                        {
                                            case "ActionListId": execListId = mr.ReadInt32(); break;
                                            case "StartIndex": startIdx = mr.ReadInt32(); break;
                                            case "EndIndex": endIdx = mr.ReadInt32(); break;
                                            case "LaunchContext":
                                                ctxName = mr.ReadString();
                                                for (int cm = mr.ReadMapHeader(); cm > 0; cm--)
                                                {
                                                    switch (mr.ReadString())
                                                    {
                                                        case "ActorPlaceId": ctxPlaceId = mr.ReadInt32(); break;
                                                        case "TriggerId": ctxTrigId = mr.ReadInt32(); break;
                                                        case "TriggerState": ctxState = mr.ReadInt32(); break;
                                                        default: mr.Skip(); break;
                                                    }
                                                }
                                                break;
                                            default: mr.Skip(); break;
                                        }
                                    }
                                    AssertEqual(("XLevelLogicLaunchActorTriggerContext", 0, 1, 80000066, 1, 1),
                                        (ctxName, startIdx, endIdx, ctxPlaceId, ctxTrigId, ctxState),
                                        "70101: 80000066 Enter trigger dispatches [0..1] (DoSceneObjectAction 9040 + 19022) under XLevelLogicLaunchActorTriggerContext");
                                }
                                // Round-trip RpcLevelActionClientExecuteFinish with XLevelLogicLaunchActorTriggerContext succeeds.
                                {
                                    byte[] finishMsg = BigWorldLevelActions.BuildExecuteMessage(execListId, 0, 1,
                                        new ActorTriggerActionContext(skkUuid, BigWorldActors.SceneObjectType, 80000066, 70101, 1, 1));
                                    AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                        "RpcLevelActionClientExecuteFinish", finishMsg, (byte)1, 70101, (byte)15 }).Code,
                                        "70101: RpcLevelActionClientExecuteFinish round-trip for XLevelLogicLaunchActorTriggerContext succeeds");
                                }
                                // Second trigger enter on 80000066 is suppressed because 19022 disabled its triggers.
                                AssertEqual(0, client.Call<XRpcComponentActionResponse>("XRpcComponentAction", new object[] {
                                    "RpcTriggerInteractNotify", BigWorldXRpc.Args(2, skkUuid, 1, 1, 1), (byte)1, 70101, (byte)15, tunnelUuid }).Code,
                                    "70101: repeat Enter on disabled 80000066 returns 0");
                                AssertEqual(false, client.XRpcPushes("XRpcCommon").Any(e => (string)e[0]! == "RpcLevelActionClientExecute"),
                                    "70101: disabled 80000066 trigger does not re-fire");
                                // OnceInLevel (EnterLogicType = 2) trigger without 19022 (80000041 PlaySound): fires once, suppressed on repeat, and rejects mismatched TouchType.
                                BigWorldActors.LoadSceneObjects(harness.Session, 70101, [80000041]);
                                AssertEqual(true, BigWorldActors.TryGetUuid(harness.Session, 70101, BigWorldActors.SceneObjectType, 80000041, out int onceUuid),
                                    "70101: LoadSceneObjects replicates OnceInLevel trigger SO 80000041");
                                for (int p = 0; p < 2; p++) harness.ReadPacket($"70101 80000041 load {p}");
                                AssertEqual(0, client.Call<XRpcComponentActionResponse>("XRpcComponentAction", new object[] {
                                    "RpcTriggerInteractNotify", BigWorldXRpc.Args(1, skkUuid, 1, 1, 1), (byte)1, 70101, (byte)15, onceUuid }).Code,
                                    "70101: mismatched TouchType on 80000041 ignored");
                                AssertEqual(false, client.XRpcPushes("XRpcCommon").Any(e => (string)e[0]! == "RpcLevelActionClientExecute"),
                                    "70101: mismatched TouchType does not fire 80000041 trigger");
                                AssertEqual(0, client.Call<XRpcComponentActionResponse>("XRpcComponentAction", new object[] {
                                    "RpcTriggerInteractNotify", BigWorldXRpc.Args(2, skkUuid, 1, 1, 1), (byte)1, 70101, (byte)15, onceUuid }).Code,
                                    "70101: first Enter on OnceInLevel 80000041 succeeds");
                                AssertEqual(true, client.XRpcPushes("XRpcCommon").Any(e => (string)e[0]! == "RpcLevelActionClientExecute"),
                                    "70101: OnceInLevel 80000041 fires on first Enter");
                                AssertEqual(0, client.Call<XRpcComponentActionResponse>("XRpcComponentAction", new object[] {
                                    "RpcTriggerInteractNotify", BigWorldXRpc.Args(2, skkUuid, 1, 1, 1), (byte)1, 70101, (byte)15, onceUuid }).Code,
                                    "70101: second Enter on OnceInLevel 80000041 succeeds");
                                AssertEqual(false, client.XRpcPushes("XRpcCommon").Any(e => (string)e[0]! == "RpcLevelActionClientExecute"),
                                    "70101: OnceInLevel 80000041 does not re-fire on second Enter");
                                // CondType 15 (CheckSceneObjectCustomState) evaluates against LevelSceneObject.InitialCustomState (70102 place 160000022 has InitialCustomState=1).
                                AssertEqual(1, BigWorldActionHandlers.SceneObjectCustomState(harness.Session, 70102, 160000022),
                                    "SceneObjectCustomState falls back to LevelSceneObject.InitialCustomState=1 for 70102 place 160000022");
                                // Exit trigger (TriggerState = 2) on 80000088 dispatches StopBgm (19037).
                                AssertEqual(0, client.Call<XRpcComponentActionResponse>("XRpcComponentAction", new object[] {
                                    "RpcTriggerInteractNotify", BigWorldXRpc.Args(2, skkUuid, 1, 2, 1), (byte)1, 70101, (byte)15, bgmUuid }).Code,
                                    "70101: RpcTriggerInteractNotify Exit on 80000088 succeeds");
                                AssertEqual(true, client.XRpcPushes("XRpcCommon").Any(e => (string)e[0]! == "RpcLevelActionClientExecute"),
                                    "70101: 80000088 Exit trigger dispatches StopBgm client action");
                                // 19033 SetSceneObjectMovePauseState pushes RpcSceneObjectSetMovePaused [false, 0].
                                BigWorldActionHandlers.Table[19033](new ActionEnv(harness.Session, 19033,
                                    Newtonsoft.Json.Linq.JObject.Parse("{\"SceneObjectPlaceId\":80000066,\"IsPaused\":false,\"PauseType\":0}"),
                                    new ActorTriggerActionContext(skkUuid, BigWorldActors.SceneObjectType, 80000066, 70101, 1, 1), 70101));
                                Packet.Push pausePkt = MessagePackSerializer.Deserialize<Packet.Push>(harness.ReadPacket("19033 push").Content);
                                object?[] pauseEnv = MessagePackSerializer.Deserialize<object?[]>(pausePkt.Content);
                                object?[] pauseArgs = MessagePackSerializer.Deserialize<object?[]>((byte[])pauseEnv[1]!);
                                AssertEqual(("RpcSceneObjectSetMovePaused", false, 0L), ((string)pauseEnv[0]!, (bool)pauseArgs[0]!, BwInt(pauseArgs[1])),
                                    "19033 SetSceneObjectMovePauseState sends RpcSceneObjectSetMovePaused [false, 0]");

                                // 70101 SKK Level-Up (Node 4 -> Key 1: 7000289 +80 EXP -> Lv 1->2; Key 2: DlcMainlineQuestItemRewardGroup 100003 -> TempItems 36000100/36000500 without polluting main inventory)
                                // and Overload Protocol (Node 19 -> Condition 861141 -> Skill 8 -> Magic 7000214).
                                AssertEqual(false, CommanderModule.LoadOrCreateData(player).UnlockedSkills.Contains(8),
                                    "70101: CommanderSkill 8 (Overload Protocol) starts locked before Node 19");
                                int mainInvCountBefore = inventory.Items.Count;
                                int temp36000100Before = BigWorldMainlineData.LoadOrCreate(playerId).TempItems.GetValueOrDefault(36000100)?.Count ?? 0;
                                BigWorldRewardDistribution.OnBtNodeCompleted(harness.Session, 700101, 4);
                                CommanderDataResponse cmdAfterNode4 = client.Call<CommanderDataResponse>("CommanderDataRequest", new CommanderDataRequest());
                                NotifyCommanderLevelUpdate lvUpNotify = client.Pushed<NotifyCommanderLevelUpdate>(nameof(NotifyCommanderLevelUpdate));
                                bool sawTempBagNotify = client.HasPush(nameof(NotifyBigWorldMainlineTempItemBagUpdate));
                                bool sawLv2Attrib = client.XRpcPushes("XRpcComponentAction").Any(e => (string)e[0]! == "RpcAddAttribAdditive");
                                BigWorldMainlineData mainlineAfterNode4 = BigWorldMainlineData.LoadOrCreate(playerId);
                                int temp36000100After4 = mainlineAfterNode4.TempItems.GetValueOrDefault(36000100)?.Count ?? 0;
                                AssertEqual((0, 2, 100L, true, true, true, mainInvCountBefore, true, true),
                                    (cmdAfterNode4.Code, lvUpNotify.BaseLevel, lvUpNotify.BaseExp, lvUpNotify.BaseLevelUp,
                                     sawLv2Attrib, sawTempBagNotify, inventory.Items.Count,
                                     temp36000100After4 > temp36000100Before,
                                     mainlineAfterNode4.ClaimedBigWorldRewardGroups.Contains(7000289)),
                                    "70101: Node 4 grants Field EXP (+80 -> Lv 2), Mainline TempItems (100003 -> 36000100/36000500) without touching main inventory, and persists both without lost update");
                                // Sibling replay Node 35 shares BigWorldRewardGroup 7000289 (IsRepeatedReward=0): must NOT double-grant EXP,
                                // while Key 2 TempItems consumable drop (100003) still grants on replay.
                                BigWorldRewardDistribution.OnBtNodeCompleted(harness.Session, 700101, 35);
                                CommanderDataResponse cmdAfterNode35 = client.Call<CommanderDataResponse>("CommanderDataRequest", new CommanderDataRequest());
                                int temp36000100After35 = BigWorldMainlineData.LoadOrCreate(playerId).TempItems.GetValueOrDefault(36000100)?.Count ?? 0;
                                AssertEqual((100L, false, true),
                                    (cmdAfterNode35.CommanderData!.BaseExp, client.HasPush(nameof(NotifyCommanderLevelUpdate)), temp36000100After35 > temp36000100After4),
                                    "70101: sibling Node 35 skips non-repeatable 7000289 EXP while still granting TempItems consumable drop 100003");
                                // EnableDeathDrop=0 (70102 place 110000006) does NOT fire FightItem drop on death.
                                BigWorldRewardDistribution.OnLevelNpcDied(harness.Session, 70102, 110000006);
                                _ = client.Call<CommanderDataResponse>("CommanderDataRequest", new CommanderDataRequest());
                                AssertEqual(false, client.XRpcPushes("XRpcComponentAction").Any(e => (string)e[0]! == "RpcChangeEnergyFloatRequest"),
                                    "70102: EnableDeathDrop=0 NPC 110000006 does not emit death FightItem energy drop");

                                // Persist Node 19 completion and run TryAutoUnlockSkills -> unlocks Skill 8 + pushes NotifyCommanderSkillUnlocked + RpcMagic 7000214!
                                {
                                    BigWorldMainlineData md = BigWorldMainlineData.LoadOrCreate(playerId);
                                    md.FinishedBtNodes[700101] = [19];
                                    md.Save();
                                    List<int> unlocked = CommanderModule.TryAutoUnlockSkills(harness.Session);
                                    AssertEqual((1, 8), (unlocked.Count, unlocked[0]),
                                        "70101: finishing Node 19 satisfies Condition 861141 and auto-unlocks CommanderSkill 8 (Overload Protocol)");
                                    CommanderDataResponse cmdAfterSkill8 = client.Call<CommanderDataResponse>("CommanderDataRequest", new CommanderDataRequest());
                                    NotifyCommanderSkillUnlocked skillNotify = client.Pushed<NotifyCommanderSkillUnlocked>(nameof(NotifyCommanderSkillUnlocked));
                                    bool sawOverloadMagic = client.XRpcPushes("XRpcCommon").Any(e => (string)e[0]! == "RpcMagic"
                                        && BwInt(MessagePackSerializer.Deserialize<object?[]>((byte[])e[1]!)[6]) == 7000214);
                                    AssertEqual((8, true, true, true),
                                        (skillNotify.SkillId, skillNotify.UnlockedSkills.Contains(8),
                                         cmdAfterSkill8.CommanderData!.UnlockedSkills.Contains(8), sawOverloadMagic),
                                        "70101: Skill 8 unlock pushes NotifyCommanderSkillUnlocked and RpcMagic 7000214 (removes Buff 7000207)");
                                }
                                // Re-entering 70101 replays Lv 2 attribs + Skill 8 Magic 7000214 on Commandant NPC via SendNpcScriptInit.
                                {
                                    AssertEqual(0, client.Call<BigWorldEnterWorldResponse>("BigWorldEnterWorldRequest",
                                        new BigWorldEnterWorldRequest { WorldId = mainlineWorldId, LevelId = 70101, UniverseType = 2 }).Code,
                                        "70101: re-enter after Skill 8 unlock succeeds");
                                    AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                        "RpcPlayerEnterLevelComplete", BigWorldXRpc.Args(), (byte)1, 70101, (byte)15 }).Code,
                                        "70101: re-enter RpcPlayerEnterLevelComplete succeeds");
                                    List<object?[]> reCommon = client.XRpcPushes("XRpcCommon");
                                    List<object?[]> reComp = client.XRpcPushes("XRpcComponentAction");
                                    bool replayed7000214 = reCommon.Any(e => (string)e[0]! == "RpcMagic"
                                        && BwInt(MessagePackSerializer.Deserialize<object?[]>((byte[])e[1]!)[6]) == 7000214);
                                    bool replayedLv2Life = reComp.Any(e => (string)e[0]! == "RpcAddAttribAdditive"
                                        && BwInt(MessagePackSerializer.Deserialize<object?[]>((byte[])e[1]!)[0]) == 0
                                        && BwInt(MessagePackSerializer.Deserialize<object?[]>((byte[])e[1]!)[1]) == 900);
                                    AssertEqual((true, true), (replayed7000214, replayedLv2Life),
                                        "70101: re-entering replays Skill 8 Magic 7000214 and Lv 2 Life (+900) RpcAddAttribAdditive on Commandant NPC");
                                    // Same-level respawn / trial-team rebuild with a new Commandant UUID targets ONLY the new UUID (never stale).
                                    const int respawnUuid = 0x777F;
                                    CommanderModule.ApplyCultivationToNpc(harness.Session, 70101, respawnUuid, 7101);
                                    _ = client.Call<CommanderDataResponse>("CommanderDataRequest", new CommanderDataRequest());
                                    List<object?[]> respawnMagics = client.XRpcPushes("XRpcCommon").Where(e => (string)e[0]! == "RpcMagic").ToList();
                                    AssertEqual((true, true),
                                        (respawnMagics.Count > 0,
                                         respawnMagics.All(e => BwInt(MessagePackSerializer.Deserialize<object?[]>((byte[])e[1]!)[2]) == respawnUuid)),
                                        "70101: ApplyCultivationToNpc on same-level respawn targets only the new ActorUuid");
                                    // Peak module upgrade applies module magic (7100801), and Peak module reset removes it via RpcRequestRemoveBuffByTemplateId (7100801).
                                    AssertEqual(true, CommanderModule.GrantCommanderItem(harness.Session, 37000002, 500),
                                        "70101: granting Peak EXP succeeds");
                                    _ = client.Call<CommanderDataResponse>("CommanderDataRequest", new CommanderDataRequest());
                                    CommanderModuleUpResponse modUp = client.Call<CommanderModuleUpResponse>("CommanderModuleUpRequest",
                                        new CommanderModuleUpRequest { VersionId = 700, ModuleId = 7001, TargetLevel = 1 });
                                    AssertEqual(0, modUp.Code, "70101: Peak module 7001 Lv 1 upgrade succeeds");
                                    bool appliedPeakMagic = client.XRpcPushes("XRpcCommon").Any(e => (string)e[0]! == "RpcMagic"
                                        && BwInt(MessagePackSerializer.Deserialize<object?[]>((byte[])e[1]!)[6]) == 7100801);
                                    AssertEqual(true, appliedPeakMagic, "70101: Peak module 7001 Lv 1 applies Magic 7100801 to active Commandant");
                                    CommanderModuleResetResponse modReset = client.Call<CommanderModuleResetResponse>("CommanderModuleResetRequest",
                                        new CommanderModuleResetRequest { VersionId = 700 });
                                    AssertEqual(0, modReset.Code, "70101: Peak module reset succeeds");
                                    bool removedPeakBuff = client.XRpcPushes("XRpcComponentAction").Any(e => (string)e[0]! == "RpcRequestRemoveBuffByTemplateId"
                                        && BwInt(MessagePackSerializer.Deserialize<object?[]>((byte[])e[1]!)[0]) == 7100801);
                                    AssertEqual(true, removedPeakBuff, "70101: Peak module reset removes Buff 7100801 via RpcRequestRemoveBuffByTemplateId");
                                }

                                // 70101 present-script server mirror (level_70101_present.lua -> LevelPresentScriptFlow.tsv) driven over wire RPCs:
                                // RpcDramaFinishNotify(Drama_100106_004) -> Wave 1 -> Wave 2 -> Wave 3 -> Final 80000018 -> unloads 80000021;
                                // IsOnlyClient=1 SceneObjects (80000001, 80000003, 80000096, 80000053) are skipped so client Lua owns them; Drama_100106_005 cleans up 80000010.
                                BigWorldActors.LoadLevelNpcs(harness.Session, 70101, [80000021]);
                                AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                    "RpcDramaFinishNotify", BigWorldXRpc.Args("Drama_100106_004"), (byte)1, 70101, (byte)15 }).Code,
                                    "70101: RpcDramaFinishNotify Drama_100106_004 succeeds");
                                client.XRpcPushes("XRpcCommon"); client.XRpcPushes("XRpcActorReplicate");
                                AssertEqual((true, true, false, false),
                                    (BigWorldActors.TryGetUuid(harness.Session, 70101, BigWorldActors.NpcType, 80000002, out int t1a),
                                     BigWorldActors.TryGetUuid(harness.Session, 70101, BigWorldActors.NpcType, 80000003, out int t1b),
                                     BigWorldActors.TryGetUuid(harness.Session, 70101, BigWorldActors.SceneObjectType, 80000001, out _),
                                     BigWorldActors.TryGetUuid(harness.Session, 70101, BigWorldActors.SceneObjectType, 80000096, out _)),
                                    "70101: Drama_100106_004 loads Wave 1 (80000002, 80000003), skipping IsOnlyClient 80000001 and 80000096");
                                void Kill70101(int u)
                                {
                                    AssertEqual(0, client.Call<XRpcActorActionResponse>("XRpcActorAction", new object[] {
                                        "XRpcNpcDieRequest", BigWorldXRpc.Args(u, 0, 0), (byte)1, 70101, (byte)15, 0 }).Code, $"70101: kill {u}");
                                    client.XRpcPushes("XRpcCommon"); client.XRpcPushes("XRpcActorReplicate");
                                }
                                Kill70101(t1a); Kill70101(t1b);
                                AssertEqual((true, true, true),
                                    (BigWorldActors.TryGetUuid(harness.Session, 70101, BigWorldActors.NpcType, 80000004, out int t2a),
                                     BigWorldActors.TryGetUuid(harness.Session, 70101, BigWorldActors.NpcType, 80000005, out int t2b),
                                     BigWorldActors.TryGetUuid(harness.Session, 70101, BigWorldActors.NpcType, 80000014, out int t2c)),
                                    "70101: clearing Wave 1 loads tutorial Wave 2 (80000004, 80000005, 80000014)");
                                Kill70101(t2a); Kill70101(t2b); Kill70101(t2c);
                                AssertEqual((true, true, true, false),
                                    (BigWorldActors.TryGetUuid(harness.Session, 70101, BigWorldActors.NpcType, 80000013, out int t3a),
                                     BigWorldActors.TryGetUuid(harness.Session, 70101, BigWorldActors.NpcType, 80000007, out int t3b),
                                     BigWorldActors.TryGetUuid(harness.Session, 70101, BigWorldActors.NpcType, 80000017, out int t3c),
                                     BigWorldActors.TryGetUuid(harness.Session, 70101, BigWorldActors.SceneObjectType, 80000001, out _)),
                                    "70101: clearing Wave 2 unloads 80000001 and loads Wave 3 (80000013, 80000007, 80000017)");
                                Kill70101(t3a); Kill70101(t3b); Kill70101(t3c);
                                AssertEqual(true, BigWorldActors.TryGetUuid(harness.Session, 70101, BigWorldActors.NpcType, 80000018, out int tFinal),
                                    "70101: clearing Wave 3 loads final tutorial enemy 80000018");
                                Kill70101(tFinal);
                                AssertEqual(false, BigWorldActors.TryGetUuid(harness.Session, 70101, BigWorldActors.NpcType, 80000021, out _),
                                    "70101: killing final enemy 80000018 kills/unloads marker NPC 80000021");
                                AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                    "RpcDramaFinishNotify", BigWorldXRpc.Args("Drama_100106_008"), (byte)1, 70101, (byte)15 }).Code,
                                    "70101: RpcDramaFinishNotify Drama_100106_008 succeeds");
                                client.XRpcPushes("XRpcCommon"); client.XRpcPushes("XRpcActorReplicate");
                                AssertEqual((true, false),
                                    (BigWorldActors.TryGetUuid(harness.Session, 70101, BigWorldActors.NpcType, 80000012, out _),
                                     BigWorldActors.TryGetUuid(harness.Session, 70101, BigWorldActors.SceneObjectType, 80000053, out _)),
                                    "70101: Drama_100106_008 loads Boss 80000012 and skips IsOnlyClient MoveTrigger 80000053");
                                // Replay branch: when 80000010 is loaded, Drama_100106_004 skips tutorial, and Drama_100106_005 cleans up 80000010.
                                BigWorldPresentScriptFlow.Reset(harness.Session);
                                BigWorldActors.UnloadLevelNpcs(harness.Session, 70101, [80000002, 80000003]);
                                BigWorldActors.LoadLevelNpcs(harness.Session, 70101, [80000010]);
                                AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                    "RpcDramaFinishNotify", BigWorldXRpc.Args("Drama_100106_004"), (byte)1, 70101, (byte)15 }).Code,
                                    "70101: replay RpcDramaFinishNotify Drama_100106_004 succeeds");
                                client.XRpcPushes("XRpcCommon"); client.XRpcPushes("XRpcActorReplicate");
                                AssertEqual(false, BigWorldActors.TryGetUuid(harness.Session, 70101, BigWorldActors.NpcType, 80000002, out _),
                                    "70101: replay branch with 80000010 skips tutorial Wave 1");
                                AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                    "RpcDramaFinishNotify", BigWorldXRpc.Args("Drama_100106_005"), (byte)1, 70101, (byte)15 }).Code,
                                    "70101: replay RpcDramaFinishNotify Drama_100106_005 succeeds");
                                client.XRpcPushes("XRpcCommon"); client.XRpcPushes("XRpcActorReplicate");
                                AssertEqual(false, BigWorldActors.TryGetUuid(harness.Session, 70101, BigWorldActors.NpcType, 80000010, out _),
                                    "70101: Drama_100106_005 cleans up replay marker NPC 80000010");

                                // 70101 RepLevelPlayModule + LevelPlay_701010101 (trivial Succeed BT completes immediately) + XCombatZoneComponent on 80000101.
                                AssertEqual(true, startPushes.Any(e => (string)e[0]! == "RepLevelPlayModule"),
                                    "70101: RpcPlayerEnterLevelComplete emits RepLevelPlayModule");
                                AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                    "RpcLevelPlayActivateRequest",
                                    MessagePackSerializer.Serialize(new Dictionary<string, object> { ["LevelPlayId"] = 701010101, ["LevelId"] = 70101 }),
                                    (byte)1, 70101, (byte)15 }).Code,
                                    "70101: RpcLevelPlayActivateRequest 701010101 succeeds");
                                List<object?[]> lp70101Pushes = client.XRpcPushes("XRpcCommon");
                                AssertEqual((true, true, true),
                                    (lp70101Pushes.Any(e => (string)e[0]! == "RepBt"),
                                     lp70101Pushes.Any(e => (string)e[0]! == "RpcLevelPlaySetStateNotify"
                                         && BwInt(MessagePackSerializer.Deserialize<Dictionary<object, object?>>((byte[])e[1]!)["State"]) == BigWorldBtRuntime.LevelPlayRunning),
                                     lp70101Pushes.Any(e => (string)e[0]! == "RpcLevelPlaySetStateNotify"
                                         && BwInt(MessagePackSerializer.Deserialize<Dictionary<object, object?>>((byte[])e[1]!)["State"]) == BigWorldBtRuntime.LevelPlayCompleted)),
                                    "70101: LevelPlay 701010101 replicates RepBt, transitions to Running (3), and auto-completes to Completed (5)");
                                object?[][] cz70101Comps = MessagePackSerializer.Deserialize<object?[]>(
                                    (byte[])MessagePackSerializer.Deserialize<object?[]>(
                                        BigWorldModule.BuildSceneObjectReplicate(player, 70101, BigWorldModule.SceneObjectsOf(70101)[80000101], 0x21F, 15, 1))[7]!).Cast<object?[]>().ToArray();
                                AssertEqual(true, cz70101Comps.Any(c => (string)c[1]! == "XCombatZoneComponent"),
                                    "70101: SceneObject 80000101 replicates XCombatZoneComponent");
                            }
                            if (lvl == 70102)
                            {
                                // 70102 RepLevelPlayModule: 701020101 (enabled), 701020202 (InitialDisable=true), 701020203 (enabled).
                                object?[] lpModPush = startPushes.Single(e => (string)e[0]! == "RepLevelPlayModule");
                                var lpMod = MessagePackSerializer.Deserialize<Dictionary<object, object?>>((byte[])lpModPush[1]!);
                                AssertEqual(70102L, BwInt(lpMod["LevelId"]), "70102: RepLevelPlayModule LevelId = 70102");
                                var lpEntries = ((object?[])lpMod["RepLevelPlays"]!).Cast<Dictionary<object, object?>>().ToDictionary(d => (int)BwInt(d["Id"]));
                                AssertEqual((true, false, true),
                                    ((bool)lpEntries[701020101]["Enabled"]!, (bool)lpEntries[701020202]["Enabled"]!, (bool)lpEntries[701020203]["Enabled"]!),
                                    "70102: RepLevelPlayModule reports authoritative InitialDisable flags for 701020101/701020202/701020203");

                                // XLevelProcess in 70102 LevelData carries SyncNoteKeys=[7010249] from LevelLogicScriptFlow.tsv.
                                object?[] repLevel70102 = MessagePackSerializer.Deserialize<object?[]>(ew.EnterResultData!.LevelData);
                                object?[] repActors70102 = (object?[])((object?[])repLevel70102[2]!)[0]!;
                                object?[] levelProc70102 = repActors70102.Cast<object?[]>().Single(a => (string)a[0]! == "XLevelProcess");
                                object?[][] lpProcComps = MessagePackSerializer.Deserialize<object?[]>((byte[])levelProc70102[7]!).Cast<object?[]>().ToArray();
                                object?[] varComp = MessagePackSerializer.Deserialize<object?[]>((byte[])lpProcComps.Single(c => (string)c[1]! == "XVarComponent")[0]!);
                                AssertEqual(7010249L, BwInt(((object?[])varComp[0]!)[0]),
                                    "70102: XLevelProcess XVarComponent carries SyncNoteKeys=[7010249] for CommanderReturnReady");

                                // 70102 XLevelEffectWordsComponent (100000022) and XCombatZoneComponent (110000044).
                                object?[][] ewComps = MessagePackSerializer.Deserialize<object?[]>(
                                    (byte[])MessagePackSerializer.Deserialize<object?[]>(
                                        BigWorldModule.BuildSceneObjectReplicate(player, 70102, BigWorldModule.SceneObjectsOf(70102)[100000022], 0x22F, 15, 1))[7]!).Cast<object?[]>().ToArray();
                                object?[] ewRep = MessagePackSerializer.Deserialize<object?[]>((byte[])ewComps.Single(c => (string)c[1]! == "XLevelEffectWordsComponent")[0]!);
                                AssertEqual((1, 0L), (ewRep.Length, BwInt(ewRep[0])),
                                    "70102: SceneObject 100000022 replicates XLevelEffectWordsComponent [0]");
                                object?[][] czComps = MessagePackSerializer.Deserialize<object?[]>(
                                    (byte[])MessagePackSerializer.Deserialize<object?[]>(
                                        BigWorldModule.BuildSceneObjectReplicate(player, 70102, BigWorldModule.SceneObjectsOf(70102)[110000044], 0x23F, 15, 2))[7]!).Cast<object?[]>().ToArray();
                                AssertEqual(true, czComps.Any(c => (string)c[1]! == "XCombatZoneComponent"),
                                    "70102: SceneObject 110000044 replicates XCombatZoneComponent");

                                // 70102 LevelPlay 701020202: Activate ignored while disabled; 5002 Enable -> Activate starts BtType=1 -> Deactivate resets to Ready.
                                AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                    "RpcLevelPlayActivateRequest",
                                    MessagePackSerializer.Serialize(new Dictionary<string, object> { ["LevelPlayId"] = 701020202, ["LevelId"] = 70102 }),
                                    (byte)1, 70102, (byte)15 }).Code,
                                    "70102: Activate while disabled returns 0");
                                AssertEqual(false, client.XRpcPushes("XRpcCommon").Any(e => (string)e[0]! == "RepBt"),
                                    "70102: disabled LevelPlay 701020202 does not start BT");
                                BigWorldActionHandlers.Table[5002](new ActionEnv(harness.Session, 5002,
                                    Newtonsoft.Json.Linq.JObject.Parse("{\"LevelPlayId\":701020202,\"Enable\":true}"),
                                    new BtActionNodeContext(1, 70102, 0, 1, 70102), 70102));
                                {
                                    Packet.Push enPush = MessagePackSerializer.Deserialize<Packet.Push>(harness.ReadPacket("70102 EnableLevelPlay push").Content);
                                    object?[] env = MessagePackSerializer.Deserialize<object?[]>(enPush.Content);
                                    AssertEqual("RpcLevelPlaySetEnableNotify", (string)env[0]!, "70102: 5002 emits RpcLevelPlaySetEnableNotify");
                                }
                                AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                    "RpcLevelPlayActivateRequest",
                                    MessagePackSerializer.Serialize(new Dictionary<string, object> { ["LevelPlayId"] = 701020202, ["LevelId"] = 70102 }),
                                    (byte)1, 70102, (byte)15 }).Code,
                                    "70102: Activate enabled LevelPlay 701020202 succeeds");
                                List<object?[]> lp202Start = client.XRpcPushes("XRpcCommon");
                                AssertEqual((true, true, true),
                                    (lp202Start.Any(e => (string)e[0]! == "RepBt"),
                                     lp202Start.Any(e => (string)e[0]! == "RpcLevelPlaySetStateNotify"
                                         && BwInt(MessagePackSerializer.Deserialize<Dictionary<object, object?>>((byte[])e[1]!)["State"]) == BigWorldBtRuntime.LevelPlayRunning),
                                     lp202Start.Any(e => (string)e[0]! == "RpcBtStart")),
                                    "70102: LevelPlay 701020202 emits RepBt + Running(3) + RpcBtStart");
                                // Mismatched LevelId on Deactivate is rejected with CodeInvalidRequest.
                                AssertEqual(BigWorldModule.CodeInvalidRequest, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                    "RpcLevelPlayDeactivateRequest",
                                    MessagePackSerializer.Serialize(new Dictionary<string, object> { ["LevelPlayId"] = 701020202, ["LevelId"] = 70101 }),
                                    (byte)1, 70102, (byte)15 }).Code,
                                    "70102: Deactivate with mismatched LevelId returns CodeInvalidRequest");
                                AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                    "RpcLevelPlayDeactivateRequest",
                                    MessagePackSerializer.Serialize(new Dictionary<string, object> { ["LevelPlayId"] = 701020202, ["LevelId"] = 70102 }),
                                    (byte)1, 70102, (byte)15 }).Code,
                                    "70102: Deactivate LevelPlay 701020202 succeeds");
                                List<object?[]> lp202Stop = client.XRpcPushes("XRpcCommon");
                                AssertEqual((true, true),
                                    (lp202Stop.Any(e => (string)e[0]! == "RpcDestroyBt"),
                                     lp202Stop.Any(e => (string)e[0]! == "RpcLevelPlaySetStateNotify"
                                         && BwInt(MessagePackSerializer.Deserialize<Dictionary<object, object?>>((byte[])e[1]!)["State"]) == BigWorldBtRuntime.LevelPlayReady)),
                                    "70102: Deactivate destroys LevelPlay BT and transitions state back to Ready (1)");

                                // Action 18009 (ReplaceNpcAnim, ExecMode 3) handler registered and Boss 110000006 MaxLife/MaxOverDrive resolved from DlcAttribs.
                                int mosaMaxLife = BigWorldModule.LevelNpcMaxLife(70102, 110000006);
                                int mosaMaxOverDrive = BigWorldModule.LevelNpcAttribMax(70102, 110000006, 89);
                                AssertEqual((true, true, true),
                                    (BigWorldActionHandlers.Table.ContainsKey(18009), mosaMaxLife > 0, mosaMaxOverDrive > 0),
                                    "70102: 18009 registered and Mosasaurus 110000006 MaxLife & MaxOverDrive (at=89) resolved");

                                // Full Q70102 E2E walkthrough: N18 -> N9 (HashObjCheckLevelPlayState via LevelPlay 701020101) ->
                                // N26 (Parallel ncc=1 with opt N30 OverDrive & opt N29 Life + required N24 MosaFinishReady) ->
                                // N44 -> N49 (RpcVarNoteSetRequest CommanderReturnReady).
                                Action<TimeSpan, Action> prevSchedule = BigWorldLevelActions.Schedule;
                                BigWorldLevelActions.Schedule = (_, cb) => cb();
                                try
                                {
                                List<int> lastSpawnedNpcUuids70102 = [];
                                List<object?[]> lastActorActionPushes70102 = [];
                                List<(int ListId, int Start, int End, string? Ctx, int NodeId, int ObjState)> lastClientExecs70102 = [];
                                List<object?[]> DrainAndFinishClientActions70102(List<object?[]> initialPushes)
                                {
                                    List<object?[]> all = [.. initialPushes];
                                    Queue<object?[]> pending = new(initialPushes);
                                    while (pending.Count > 0)
                                    {
                                        object?[] env = pending.Dequeue();
                                        if ((string)env[0]! != "RpcLevelActionClientExecute")
                                            continue;
                                        byte[] execBytes = (byte[])env[1]!;
                                        MessagePackReader mr = new(execBytes);
                                        int mapLen = mr.ReadMapHeader();
                                        int lid = 0, sIdx = 0, eIdx = 0;
                                        string? cName = null;
                                        Dictionary<string, object> cFields = new();
                                        for (int m = 0; m < mapLen; m++)
                                        {
                                            switch (mr.ReadString())
                                            {
                                                case "ActionListId": lid = mr.ReadInt32(); break;
                                                case "StartIndex": sIdx = mr.ReadInt32(); break;
                                                case "EndIndex": eIdx = mr.ReadInt32(); break;
                                                case "LaunchContext":
                                                    cName = mr.ReadString();
                                                    for (int cm = mr.ReadMapHeader(); cm > 0; cm--)
                                                    {
                                                        string fk = mr.ReadString()!;
                                                        cFields[fk] = mr.NextMessagePackType == MessagePackType.Boolean
                                                            ? mr.ReadBoolean()
                                                            : mr.ReadInt32();
                                                    }
                                                    break;
                                                default: mr.Skip(); break;
                                            }
                                        }
                                        lastClientExecs70102.Add((lid, sIdx, eIdx, cName,
                                            cFields.TryGetValue("NodeId", out object? nObj) && nObj is int nId ? nId : 0,
                                            cFields.TryGetValue("ObjectiveState", out object? sObj) && sObj is int oSt ? oSt : 0));
                                        byte[] finishArgs = BigWorldModule.Pack((ref MessagePackWriter w) =>
                                        {
                                            w.WriteMapHeader(4);
                                            w.Write("ActionListId"); BigWorldXRpc.WriteInt(ref w, lid);
                                            w.Write("StartIndex"); BigWorldXRpc.WriteInt(ref w, sIdx);
                                            w.Write("EndIndex"); BigWorldXRpc.WriteInt(ref w, eIdx);
                                            w.Write("Context");
                                            w.Write(cName!);
                                            w.WriteMapHeader(cFields.Count);
                                            foreach ((string fk, object fv) in cFields)
                                            {
                                                w.Write(fk);
                                                if (fv is bool b) w.Write(b);
                                                else BigWorldXRpc.WriteInt(ref w, (int)fv);
                                            }
                                        });
                                        AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                            "RpcLevelActionClientExecuteFinish", finishArgs, (byte)1, 70102, (byte)15 }).Code,
                                            $"70102: Finish client action list {lid} [{sIdx}..{eIdx}]");
                                        List<object?[]> next = client.XRpcPushes("XRpcCommon");
                                        foreach (object?[] rep in client.XRpcPushes("XRpcActorReplicate"))
                                        {
                                            if ((string)rep[0]! == "XNpc")
                                                lastSpawnedNpcUuids70102.Add((int)BwInt(rep[5]));
                                        }
                                        client.XRpcPushes("XRpcComponentAction");
                                        lastActorActionPushes70102.AddRange(client.XRpcPushes("XRpcActorAction"));
                                        all.AddRange(next);
                                        foreach (object?[] ne in next)
                                            pending.Enqueue(ne);
                                    }
                                    return all;
                                }
                                List<object?[]> CompleteBtObj70102(int btId, int hostId, int btType, int nodeId)
                                {
                                    lastSpawnedNpcUuids70102.Clear();
                                    lastActorActionPushes70102.Clear();
                                    lastClientExecs70102.Clear();
                                    AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                        "RpcBtObjectiveCompleteRequest",
                                        MessagePackSerializer.Serialize(new Dictionary<string, object>
                                        {
                                            ["k"] = new Dictionary<string, int> { ["i"] = btId, ["hi"] = hostId, ["t"] = btType },
                                            ["oi"] = nodeId,
                                        }),
                                        (byte)1, 70102, (byte)15 }).Code,
                                        $"70102: complete BT({btId}/{hostId}) node {nodeId}");
                                    foreach (object?[] rep in client.XRpcPushes("XRpcActorReplicate"))
                                    {
                                        if ((string)rep[0]! == "XNpc")
                                            lastSpawnedNpcUuids70102.Add((int)BwInt(rep[5]));
                                    }
                                    client.XRpcPushes("XRpcComponentAction");
                                    lastActorActionPushes70102.AddRange(client.XRpcPushes("XRpcActorAction"));
                                    return DrainAndFinishClientActions70102(client.XRpcPushes("XRpcCommon"));
                                }
                                // Drain initial Q70102 start actions, then step N18 -> N2 -> fight MobSpawner 110000015 Waves 1..5 (completes N3 & N8) -> N17 -> N21 -> N23 -> N5 -> N9.
                                DrainAndFinishClientActions70102(startPushes);
                                CompleteBtObj70102(1, 70102, 0, 18);
                                CompleteBtObj70102(1, 70102, 0, 2);
                                AssertEqual(true, BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [3]),
                                    "70102: Q70102 reached N3 (MobSpawner 110000015 Wave 2 Finish)");
                                ((double X, double Y, double Z) Pos, float[] Rot) ReadNpcSpawnTransform(object?[] rep)
                                {
                                    object?[][] comps = MessagePackSerializer.Deserialize<object?[]>((byte[])rep[7]!).Cast<object?[]>().ToArray();
                                    object?[] moveComp = comps.Single(c => (string)c[1]! == "XNpcMoveComponent");
                                    object?[] move = MessagePackSerializer.Deserialize<object?[]>((byte[])moveComp[0]!);
                                    object?[] posArr = (object?[])move[0]!;
                                    object?[] rotArr = (object?[])move[1]!;
                                    return (
                                        (Convert.ToDouble(posArr[0]), Convert.ToDouble(posArr[1]), Convert.ToDouble(posArr[2])),
                                        [Convert.ToSingle(rotArr[0]), Convert.ToSingle(rotArr[1]), Convert.ToSingle(rotArr[2]), Convert.ToSingle(rotArr[3])]);
                                }
                                void ReportPlayerPos70102(float px, float py, float pz, int? uuidOverride = null)
                                {
                                    int activeUuid = uuidOverride ?? BigWorldActors.TeamNpcUuid(harness.Session, 70102, BigWorldBtRuntime.GetMainlineCurNpcPos(harness.Session));
                                    byte[] posArgs = BigWorldModule.BuildNpcPositionAndRotationArgs(px, py, pz, 0f, 0f, 0f, 1f, 0, 0, 0, 0, false, 0);
                                    AssertEqual(0, client.Call<XRpcComponentActionResponse>("XRpcComponentAction", new object[] {
                                        "XRpcNpcPositionAndRotation", posArgs, (byte)1, 70102, (byte)15, activeUuid }).Code,
                                        $"70102: report mainline player position ({px},{py},{pz})");
                                }
                                List<(int Uuid, double X, double Y, double Z, float[] Rot)> KillWave70102(List<int> uuids, string label)
                                {
                                    List<(int Uuid, double X, double Y, double Z, float[] Rot)> nextWave = [];
                                    foreach (int mobUuid in uuids)
                                    {
                                        AssertEqual(0, client.Call<XRpcActorActionResponse>("XRpcActorAction", new object[] {
                                            "XRpcNpcDieRequest", BigWorldXRpc.Args(mobUuid, 0, 0), (byte)1, 70102, (byte)15, 0 }).Code,
                                            $"70102: kill {label} mob {mobUuid}");
                                        foreach (object?[] rep in client.XRpcPushes("XRpcActorReplicate"))
                                        {
                                            if ((string)rep[0]! == "XNpc")
                                            {
                                                var (p, r) = ReadNpcSpawnTransform(rep);
                                                nextWave.Add(((int)BwInt(rep[5]), p.X, p.Y, p.Z, r));
                                            }
                                        }
                                        DrainAndFinishClientActions70102(client.XRpcPushes("XRpcCommon"));
                                        client.XRpcPushes("XRpcComponentAction");
                                    }
                                    return nextWave;
                                }
                                // Move active mainline avatar inside 110000015 airwall arena near spot 2 (185.17, 107.77, 157.0); verify backstage/non-active UUID pose updates are ignored and SkyGarden LastPosition stays untouched.
                                ReportPlayerPos70102(185.0f, 107.8f, 157.0f);
                                ReportPlayerPos70102(175.69f, 107.88f, 175.69f, uuidOverride: 999999);
                                AssertEqual((true, 185.0, 157.0, 543.5),
                                    (BigWorldActors.TryGetPlayerPosition(harness.Session, 70102, out var livePos1), livePos1.X, livePos1.Z, player.BigWorldState.LastPosition!.X),
                                    "70102: active player pose tracked in memory, non-active UUID ignored, SkyGarden LastPosition untouched");
                                List<int> w1Uuids15 = [.. lastSpawnedNpcUuids70102];
                                AssertEqual(5, w1Uuids15.Count, "70102: MobSpawner 110000015 Wave 1 spawns 5 mobs");
                                var w2Mobs15 = KillWave70102(w1Uuids15, "110000015 w1");
                                AssertEqual(4, w2Mobs15.Count, "70102: MobSpawner 110000015 Wave 2 spawns 4 mobs");
                                var w3Mobs15 = KillWave70102([.. w2Mobs15.Select(m => m.Uuid)], "110000015 w2");
                                AssertEqual((5, false, true),
                                    (w3Mobs15.Count,
                                     BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [3]),
                                     BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [8])),
                                    "70102: clearing 110000015 Wave 2 completes N3, opens N8, and spawns Wave 3 (5 mobs)");
                                var w4Mobs15 = KillWave70102([.. w3Mobs15.Select(m => m.Uuid)], "110000015 w3");
                                AssertEqual(4, w4Mobs15.Count, "70102: MobSpawner 110000015 Wave 4 spawns 4 mobs");
                                // Every Wave 4 mob must pick spot 2 (185.17, 107.77, 157.0) nearest to player (185.0, 107.8, 157.0) and face toward the player (sfm=1 FacePlayer -> -X, yaw ~ -90 deg).
                                float[] expectedW4Rot1 = BigWorldModule.EulerToQuaternion(0, Math.Atan2(185.0 - 185.17, 157.0 - 157.0) * (180D / Math.PI), 0);
                                AssertEqual((true, true),
                                    (w4Mobs15.All(m => Math.Abs(m.X - 185.17) < 0.01 && Math.Abs(m.Z - 157.0) < 0.01),
                                     w4Mobs15.All(m => Math.Abs(m.Rot[1] - expectedW4Rot1[1]) < 0.01f && Math.Abs(m.Rot[3] - expectedW4Rot1[3]) < 0.01f)),
                                    "70102: 110000015 Wave 4 (spm=1 NearPlayer, sfm=1 FacePlayer) spawns at nearest in-arena spot (185.17, 157.0) facing player");
                                // Second distinct NearPlayer input via TeleportPlayer (20000): moves live player position near spot 0 (178.35, 107.88, 150.16) without mutating SkyGarden LastPosition.
                                BigWorldActionHandlers.Table[20000](new ActionEnv(harness.Session, 20000,
                                    Newtonsoft.Json.Linq.JObject.Parse("{\"Position\":[178.35,107.88,151.16]}"),
                                    new BtActionNodeContext(1, 70102, 0, 1, 70102), 70102));
                                AssertEqual(543.5, player.BigWorldState.LastPosition!.X, "70102: TeleportPlayer leaves SkyGarden LastPosition untouched");
                                BigWorldMobSpawner.Control(harness.Session, 70102, 110000015, 4); // OpReset
                                List<int> w1ResetUuids = [];
                                for (int idle = 0; idle < 2; idle++)
                                {
                                    while (harness.TryReadAvailablePacket("70102 110000015 reset drain", out Packet rp))
                                    {
                                        idle = 0;
                                        if (rp.Type != Packet.ContentType.Push) continue;
                                        Packet.Push push = MessagePackSerializer.Deserialize<Packet.Push>(rp.Content);
                                        if (push.Name == "XRpcActorReplicate")
                                        {
                                            object?[] rep = MessagePackSerializer.Deserialize<object?[]>(push.Content);
                                            if ((string)rep[0]! == "XNpc")
                                                w1ResetUuids.Add((int)BwInt(rep[5]));
                                        }
                                    }
                                    Thread.Sleep(10);
                                }
                                AssertEqual(5, w1ResetUuids.Count, "70102: 110000015 reset spawns Wave 1 (5 mobs)");
                                var w2Reset = KillWave70102(w1ResetUuids, "110000015 reset w1");
                                var w3Reset = KillWave70102([.. w2Reset.Select(m => m.Uuid)], "110000015 reset w2");
                                var w4Reset = KillWave70102([.. w3Reset.Select(m => m.Uuid)], "110000015 reset w3");
                                float[] expectedW4Rot2 = BigWorldModule.EulerToQuaternion(0, Math.Atan2(178.35 - 178.35, 151.16 - 150.16) * (180D / Math.PI), 0);
                                AssertEqual((4, true, true),
                                    (w4Reset.Count,
                                     w4Reset.All(m => Math.Abs(m.X - 178.35) < 0.01 && Math.Abs(m.Z - 150.16) < 0.01),
                                     w4Reset.All(m => Math.Abs(m.Rot[1] - expectedW4Rot2[1]) < 0.01f && Math.Abs(m.Rot[3] - expectedW4Rot2[3]) < 0.01f)),
                                    "70102: 110000015 Wave 4 shifts to distinct nearest spot (178.35, 150.16) facing +Z after TeleportPlayer");
                                var w5Reset = KillWave70102([.. w4Reset.Select(m => m.Uuid)], "110000015 reset w4");
                                AssertEqual(5, w5Reset.Count, "70102: 110000015 Wave 5 spawns 5 mobs after Wave 4 dies");
                                KillWave70102([.. w5Reset.Select(m => m.Uuid)], "110000015 reset w5");
                                AssertEqual((false, true),
                                    (BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [8]),
                                     BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [17])),
                                    "70102: clearing 110000015 Wave 5 completes N8 and advances Q70102 to N17");
                                CompleteBtObj70102(1, 70102, 0, 17);
                                CompleteBtObj70102(1, 70102, 0, 21);
                                CompleteBtObj70102(1, 70102, 0, 23);
                                CompleteBtObj70102(1, 70102, 0, 5);
                                AssertEqual(true, BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [9]),
                                    "70102: Q70102 reached Node 9 (CheckLevelPlayState 701020101 == Completed)");
                                // Activate & complete LevelPlay 701020101 (exercises 18009 ReplaceNpcAnim + BtType=1 -> completes Q70102 N9).
                                AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                    "RpcLevelPlayActivateRequest",
                                    MessagePackSerializer.Serialize(new Dictionary<string, object> { ["LevelPlayId"] = 701020101, ["LevelId"] = 70102 }),
                                    (byte)1, 70102, (byte)15 }).Code,
                                    "70102: Activate LevelPlay 701020101 succeeds");
                                List<object?[]> lp101Start = DrainAndFinishClientActions70102(client.XRpcPushes("XRpcCommon"));
                                int lp101BtId = (int)BwInt(MessagePackSerializer.Deserialize<Dictionary<object, object?>>(
                                    (byte[])lp101Start.Single(e => (string)e[0]! == "RepBt")[1]!)["i"]);
                                CompleteBtObj70102(lp101BtId, 701020101, 1, 3);
                                CompleteBtObj70102(lp101BtId, 701020101, 1, 8);
                                CompleteBtObj70102(lp101BtId, 701020101, 1, 4);
                                CompleteBtObj70102(lp101BtId, 701020101, 1, 7);
                                // Completing LevelPlay 701020101 final objective N10 runs N6 Succeed -> LevelPlayCompleted(5) -> completes Q70102 N9 -> opens N10!
                                AssertEqual(true, BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [9]),
                                    "70102: Q70102 N9 still waiting before LevelPlay 701020101 completes");
                                CompleteBtObj70102(lp101BtId, 701020101, 1, 10);
                                AssertEqual((false, true),
                                    (BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [9]),
                                     BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [10])),
                                    "70102: completing LevelPlay 701020101 completes Q70102 N9 (HashObjCheckLevelPlayState) and opens N10");

                                // Advance from N10 through N12, then play LevelPlay 701020202 ("Tree of Life") E2E to satisfy Q70102 N13!
                                foreach (int nid in new[] { 10, 1, 6, 7, 19, 11, 12 })
                                    CompleteBtObj70102(1, 70102, 0, nid);
                                AssertEqual(true, BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [13]),
                                    "70102: Q70102 reached N13 (CheckLevelPlayState 701020202 == Completed)");
                                AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                    "RpcLevelPlayActivateRequest",
                                    MessagePackSerializer.Serialize(new Dictionary<string, object> { ["LevelPlayId"] = 701020202, ["LevelId"] = 70102 }),
                                    (byte)1, 70102, (byte)15 }).Code,
                                    "70102: Activate LevelPlay 701020202 succeeds");
                                List<object?[]> lp202WalkStart = DrainAndFinishClientActions70102(client.XRpcPushes("XRpcCommon"));
                                int lp202WalkBtId = (int)BwInt(MessagePackSerializer.Deserialize<Dictionary<object, object?>>(
                                    (byte[])lp202WalkStart.Single(e => (string)e[0]! == "RepBt")[1]!)["i"]);
                                // LP701020202 N12 -> N2 -> N3 (MobSpawner 410001: Wave 1 = 4 mobs, Wave 2 = 3 mobs).
                                CompleteBtObj70102(lp202WalkBtId, 701020202, 1, 12);
                                CompleteBtObj70102(lp202WalkBtId, 701020202, 1, 2);
                                AssertEqual(true, BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 701020202, [3]),
                                    "70102: LP701020202 reached N3 (MobSpawner 410001 Wave 2 Finish)");
                                List<int> wave1Uuids410001 = [.. lastSpawnedNpcUuids70102];
                                AssertEqual(4, wave1Uuids410001.Count, "70102: MobSpawner 410001 Wave 1 spawns 4 mobs");
                                List<int> wave2Uuids410001 = [];
                                foreach (int mobUuid in wave1Uuids410001)
                                {
                                    AssertEqual(0, client.Call<XRpcActorActionResponse>("XRpcActorAction", new object[] {
                                        "XRpcNpcDieRequest", BigWorldXRpc.Args(mobUuid, 0, 0), (byte)1, 70102, (byte)15, 0 }).Code,
                                        $"70102: kill 410001 wave 1 mob {mobUuid}");
                                    foreach (object?[] rep in client.XRpcPushes("XRpcActorReplicate"))
                                    {
                                        if ((string)rep[0]! == "XNpc")
                                            wave2Uuids410001.Add((int)BwInt(rep[5]));
                                    }
                                    client.XRpcPushes("XRpcCommon"); client.XRpcPushes("XRpcComponentAction");
                                }
                                AssertEqual(3, wave2Uuids410001.Count, "70102: MobSpawner 410001 Wave 2 spawns 3 mobs");
                                AssertEqual(true, BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 701020202, [3]),
                                    "70102: LP701020202 N3 still active until Wave 2 dies");
                                foreach (int mobUuid in wave2Uuids410001)
                                {
                                    AssertEqual(0, client.Call<XRpcActorActionResponse>("XRpcActorAction", new object[] {
                                        "XRpcNpcDieRequest", BigWorldXRpc.Args(mobUuid, 0, 0), (byte)1, 70102, (byte)15, 0 }).Code,
                                        $"70102: kill 410001 wave 2 mob {mobUuid}");
                                    DrainAndFinishClientActions70102(client.XRpcPushes("XRpcCommon"));
                                    client.XRpcPushes("XRpcActorReplicate"); client.XRpcPushes("XRpcComponentAction");
                                }
                                AssertEqual((false, true),
                                    (BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 701020202, [3]),
                                     BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 701020202, [26])),
                                    "70102: clearing MobSpawner 410001 Wave 2 completes LP701020202 N3 and opens N26");

                                // Step LP701020202 through N26..N23 into N15 (SavePoint Parallel [N20 (N16..N24), N21 (HashFail fopet 160000036)]).
                                foreach (int nid in new[] { 26, 1, 4, 5, 6, 7, 8, 9, 22, 25, 10, 23 })
                                    CompleteBtObj70102(lp202WalkBtId, 701020202, 1, nid);
                                AssertEqual(true, BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 701020202, [16]),
                                    "70102: LP701020202 N15 stays active (N21 fopet HashFail waits, N16 is in progress)");
                                AssertEqual(true, BigWorldActors.TryGetUuid(harness.Session, 70102, BigWorldActors.SceneObjectType, 160000036, out int chaseUuid),
                                    "70102: LP701020202 N16 loaded chase hazard 160000036");
                                // Advance to N17, then touch chase trigger 160000036 (ti=1) -> N21 fires fopet, rolls back SavePoint N15 to N16, reloads 160000036!
                                CompleteBtObj70102(lp202WalkBtId, 701020202, 1, 16);
                                AssertEqual(true, BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 701020202, [17]),
                                    "70102: LP701020202 advanced to N17 before trigger fail test");
                                int activePlayerUuid70102 = BigWorldActors.TeamNpcUuid(harness.Session, 70102, BigWorldBtRuntime.GetMainlineCurNpcPos(harness.Session));
                                AssertEqual(0, client.Call<XRpcComponentActionResponse>("XRpcComponentAction", new object[] {
                                    "RpcTriggerInteractNotify", BigWorldXRpc.Args(1, activePlayerUuid70102, 1, 1, 1), (byte)1, 70102, (byte)15, chaseUuid }).Code,
                                    "70102: RpcTriggerInteractNotify on chase hazard 160000036 succeeds");
                                List<object?[]> rollbackPushes = DrainAndFinishClientActions70102(client.XRpcPushes("XRpcCommon"));
                                client.XRpcPushes("XRpcActorReplicate"); client.XRpcPushes("XRpcComponentAction");
                                List<string> rollbackSeq = rollbackPushes
                                    .Select(e => (string)e[0]!)
                                    .Where(n => n is "RpcBtRollbackBegin" or "RpcDestroyBt" or "RpcBtRollbackEnd" or "RpcBtStart")
                                    .ToList();
                                AssertEqual("RpcBtRollbackBegin,RpcDestroyBt,RpcBtRollbackEnd,RpcBtStart", string.Join(",", rollbackSeq),
                                    "70102: SavePoint N15 rollback sends RpcBtRollbackBegin -> RpcDestroyBt -> RpcBtRollbackEnd -> RpcBtStart");
                                Dictionary<object, object?> rbEndRep = (Dictionary<object, object?>)MessagePackSerializer.Deserialize<Dictionary<object, object?>>(
                                    (byte[])rollbackPushes.Single(e => (string)e[0]! == "RpcBtRollbackEnd")[1]!)["TreeRep"]!;
                                Dictionary<object, object?> rbNodes = (Dictionary<object, object?>)rbEndRep["nrs"]!;
                                object[] rbFinished = (object[])rbEndRep["fnis"]!;
                                AssertEqual((2, true, true, false),
                                    (rbNodes.Count,
                                     rbNodes.Keys.Any(k => BwInt(k) == 13) && rbNodes.Keys.Any(k => BwInt(k) == 701020201),
                                     rbFinished.Any(k => BwInt(k) == 23),
                                     rbFinished.Any(k => BwInt(k) is 15 or 16 or 17 or 20 or 21)),
                                    "70102: RpcBtRollbackEnd restores ancestors {13, 701020201} and excludes rolled-back N15 subtree from fnis");
                                AssertEqual((true, false, true, false),
                                    (BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 701020202, [16]),
                                     BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 701020202, [17]),
                                     BigWorldActors.TryGetUuid(harness.Session, 70102, BigWorldActors.SceneObjectType, 160000036, out _),
                                     BigWorldActionHandlers.AreActorTriggersDisabled(harness.Session, 70102, BigWorldActors.SceneObjectType, 160000036)),
                                    "70102: fopet trigger 160000036 rolls back SavePoint N15 to N16 and reloads 160000036 with triggers enabled");
                                // Complete escape sequence N16 -> N17 -> N18 -> N11 -> N24 -> N15 succeeds -> LP701020202 completes -> Q70102 N13 completes -> N27 opens!
                                foreach (int nid in new[] { 16, 17, 18, 11, 24 })
                                    CompleteBtObj70102(lp202WalkBtId, 701020202, 1, nid);
                                AssertEqual((false, true),
                                    (BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [13]),
                                     BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [27])),
                                    "70102: completing LP701020202 completes Q70102 N13 and opens N27");

                                // Advance from N27 to N26 (Mosasaurus Parallel [N24 MosaFinishReady, opt N30 OverDrive, opt N29 Life]).
                                int chaosUuidBeforeN16 = BigWorldActors.TeamNpcUuid(harness.Session, 70102, 0);
                                foreach (int nid in new[] { 27, 14, 15 })
                                    CompleteBtObj70102(1, 70102, 0, nid);
                                List<object?[]> n16Pushes = CompleteBtObj70102(1, 70102, 0, 16);
                                // Verify Q70102 N16 exitac AddTrialNpcToTeam (AddMode=Append, CurNpcPos=2, TrialNpcIds=[3026]):
                                // MUST replace prior Cover [3026] with [Chaos(Pos=0), Commandant(Pos=1)], CurNpcPos=1 (Commandant active),
                                // zero duplicate 1441003 keys, and zero new replicates (both Chaos and Commandant already live on client).
                                object?[] n16AddTrial = n16Pushes.Single(e => (string)e[0]! == "RpcAddTrialNpcToTeam");
                                object?[] n16Args = MessagePackSerializer.Deserialize<object?[]>((byte[])n16AddTrial[1]!);
                                object?[] n16FightTeam = (object?[])n16Args[2]!;
                                object?[] n16TeamNpcs = (object?[])n16FightTeam[1]!;
                                object?[] n16Reps = (object?[])((object?[])n16FightTeam[2]!)[0]!;
                                IDictionary<object, object> n16Slot0 = (IDictionary<object, object>)n16TeamNpcs[0]!;
                                IDictionary<object, object> n16Slot1 = (IDictionary<object, object>)n16TeamNpcs[1]!;
                                AssertEqual((70102L, 2L, 1L, 2, 0),
                                    (BwInt(n16Args[0]), BwInt(n16Args[1]), BwInt(n16FightTeam[0]), n16TeamNpcs.Length, n16Reps.Length),
                                    "70102 N16: Append [3026] sends AddMode=2, CurNpcPos=1 (Commandant), 2 members, 0 duplicate replicates");
                                AssertEqual((0L, 3026L, 1441003L, false),
                                    (BwInt(n16Slot0["Pos"]), BwInt(n16Slot0["TrialId"]), BwInt(((IDictionary<object, object>)n16Slot0["Character"]!)["Id"]), (bool)n16Slot0["IsPlayerSelf"]!),
                                    "70102 N16: Pos 0 is trial Chaos (3026 / 1441003)");
                                AssertEqual((1L, 0L, true),
                                    (BwInt(n16Slot1["Pos"]), BwInt(n16Slot1["TrialId"]), (bool)n16Slot1["IsPlayerSelf"]!),
                                    "70102 N16: Pos 1 is non-trial Commandant (IsPlayerSelf=true)");
                                AssertEqual((chaosUuidBeforeN16, BigWorldModule.PlayerNpcUuid(0)),
                                    (BigWorldActors.TeamNpcUuid(harness.Session, 70102, 0), BigWorldActors.TeamNpcUuid(harness.Session, 70102, 1)),
                                    "70102 N16: TeamUuids preserve Chaos and original PlayerSelfNpc UUIDs");
                                AssertEqual((true, true, true),
                                    (BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [24]),
                                     BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [29]),
                                     BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [30])),
                                    "70102: Q70102 N26 Parallel opens N24 (MosaFinishReady), opt N29 (Life<=25%), opt N30 (OverDrive==100%)");
                                AssertEqual(true, BigWorldActors.TryGetUuid(harness.Session, 70102, BigWorldActors.NpcType, 110000006, out int mosaUuid),
                                    "70102: Mosasaurus 110000006 is live at N26");
                                // 1) OverDrive (at=89) == 100% via local RpcSetEnergy completes optional N30 WITHOUT finishing N26/N24.
                                AssertEqual(0, client.Call<XRpcComponentActionResponse>("XRpcComponentAction", new object[] {
                                    "RpcSetEnergy", BigWorldXRpc.Args(89, mosaMaxOverDrive, 0), (byte)1, 70102, (byte)15, mosaUuid }).Code,
                                    "70102: RpcSetEnergy OverDrive=100% succeeds");
                                DrainAndFinishClientActions70102(client.XRpcPushes("XRpcCommon"));
                                AssertEqual((false, true, true),
                                    (BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [30]),
                                     BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [24]),
                                     BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [29])),
                                    "70102: completing optional N30 (OverDrive==100%) does NOT finish Parallel N26; N24 and N29 stay active");
                                // 2) Live damage path: XAttribComponent.ChangeEnergy sends RpcChangeAttrib (Life delta) + NotifyDamage sends RpcDamageNotify.
                                //    50% damage via RpcChangeAttrib followed by RpcDamageNotify must NOT double-subtract to 0%.
                                int halfLifeDmg = mosaMaxLife / 2;
                                AssertEqual(0, client.Call<XRpcComponentActionResponse>("XRpcComponentAction", new object[] {
                                    "RpcChangeAttrib", BigWorldXRpc.Args(0, -halfLifeDmg, BigWorldModule.PlayerNpcUuid(0)), (byte)1, 70102, (byte)15, mosaUuid }).Code,
                                    "70102: RpcChangeAttrib -50% Life succeeds");
                                AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                    "RpcDamageNotify", BigWorldXRpc.Args(70102, BigWorldModule.PlayerNpcUuid(0), mosaUuid, 0, halfLifeDmg, 1, 0, 0, halfLifeDmg), (byte)1, 70102, (byte)15 }).Code,
                                    "70102: RpcDamageNotify ack succeeds without double-subtracting Life");
                                AssertEqual((true, true),
                                    (BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [24]),
                                     BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [29])),
                                    "70102: Mosasaurus at 50% Life via RpcChangeAttrib+RpcDamageNotify completes neither N24 nor N29");
                                // Redundant LoadLevelNpcs on an already-live boss must NOT reset tracked HP back to 100%.
                                BigWorldActors.LoadLevelNpcs(harness.Session, 70102, [110000006]);
                                // 3) Replicate a boss-launched XMissile (9000101) and an unrelated player-launched XMissile (9000102);
                                //    further delta down to 2% (<= 3%) triggers N24 -> N26 finishes -> N44 enteac runs 21001 UnloadNpc [110000006],
                                //    which must remove 9000101 BEFORE mosaUuid and leave 9000102 untouched.
                                object[] BuildMissileReplicate70102(int uuid, int launcherId) => new object[]
                                {
                                    "XMissile",
                                    MessagePackSerializer.Serialize(new object[] { 1001, launcherId }),
                                    BigWorldXRpc.PlayerControllerId,
                                    70102,
                                    false,
                                    uuid,
                                    0,
                                    MessagePackSerializer.Serialize(Array.Empty<object>()),
                                    2,
                                    0,
                                };
                                AssertEqual(0, client.Call<XRpcActorReplicateResponse>("XRpcActorReplicate",
                                    BuildMissileReplicate70102(9000101, mosaUuid)).Code,
                                    "70102: replicate boss-launched XMissile 9000101");
                                AssertEqual(0, client.Call<XRpcActorReplicateResponse>("XRpcActorReplicate",
                                    BuildMissileReplicate70102(9000102, BigWorldModule.PlayerNpcUuid(0))).Code,
                                    "70102: replicate player-launched XMissile 9000102");
                                AssertEqual(0, client.Call<XRpcActorReplicateResponse>("XRpcActorReplicate",
                                    BuildMissileReplicate70102(9000103, mosaUuid)).Code,
                                    "70102: replicate boss-launched XMissile 9000103 before RpcMissileDestroy");
                                AssertEqual(0, client.Call<XRpcActorActionResponse>("XRpcActorAction", new object[] {
                                    "RpcMissileDestroy", BigWorldXRpc.Args(true), (byte)1, 70102, (byte)15, 9000103 }).Code,
                                    "70102: RpcMissileDestroy untracks XMissile 9000103");
                                int twoPctLife = Math.Max(1, (int)((long)mosaMaxLife * 2L / 100L));
                                int toTwoPctDmg = (mosaMaxLife - halfLifeDmg) - twoPctLife;
                                AssertEqual(0, client.Call<XRpcComponentActionResponse>("XRpcComponentAction", new object[] {
                                    "RpcChangeAttrib", BigWorldXRpc.Args(0, -toTwoPctDmg, BigWorldModule.PlayerNpcUuid(0)), (byte)1, 70102, (byte)15, mosaUuid }).Code,
                                    "70102: RpcChangeAttrib to 2% Life succeeds");
                                List<object?[]> n44Pushes = DrainAndFinishClientActions70102(client.XRpcPushes("XRpcCommon"));
                                List<int> n44RemovedUuids = n44Pushes
                                    .Where(e => (string)e[0]! == "XRpcRemoveActor")
                                    .Select(e => (int)BwInt(MessagePackSerializer.Deserialize<object?[]>((byte[])e[1]!)[1]))
                                    .ToList();
                                int bossMissileRemoveIdx = n44RemovedUuids.IndexOf(9000101);
                                int bossRemoveIdx = n44RemovedUuids.IndexOf(mosaUuid);
                                AssertEqual((true, true, true, false, false),
                                    (bossMissileRemoveIdx >= 0, bossRemoveIdx >= 0, bossMissileRemoveIdx < bossRemoveIdx,
                                     n44RemovedUuids.Contains(9000102), n44RemovedUuids.Contains(9000103)),
                                    "70102 N44: UnloadNpc removes live boss XMissile 9000101 before Mosasaurus, skips player 9000102 and already-destroyed 9000103");
                                AssertEqual((false, false, true),
                                    (BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [24]),
                                     BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [29]),
                                     BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [44])),
                                    "70102: Mosasaurus <= 3% HP via RpcChangeAttrib triggers MosaFinishReady=1, finishes N26, cancels sibling N29, and opens N44");

                                // Advance N44 -> N49 (CommanderReturnReady): reject wrong actor/key/type/zero value, accept MsgPack int != 0 on XLevelProcess.
                                CompleteBtObj70102(1, 70102, 0, 44);
                                AssertEqual(true, BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [49]),
                                    "70102: Q70102 reached N49 (CommanderReturnReady)");
                                int skkUuid70102 = BigWorldActors.TeamNpcUuid(harness.Session, 70102, BigWorldBtRuntime.GetMainlineCurNpcPos(harness.Session));
                                AssertEqual(BigWorldModule.PlayerNpcUuid(0), skkUuid70102,
                                    "70102: active CurNpcPos points to Commandant UUID");
                                byte[] skkBytes = MessagePackSerializer.Serialize(skkUuid70102);
                                byte[] zeroBytes = MessagePackSerializer.Serialize(0);
                                // Negative cases: wrong actor UUID, wrong key, wrong EVarType (Float=2), zero value.
                                client.Call<XRpcComponentActionResponse>("XRpcComponentAction", new object[] {
                                    "RpcVarNoteSetRequest", BigWorldXRpc.Args(7010249, 1, skkBytes), (byte)1, 70102, (byte)15, mosaUuid });
                                client.Call<XRpcComponentActionResponse>("XRpcComponentAction", new object[] {
                                    "RpcVarNoteSetRequest", BigWorldXRpc.Args(999999, 1, skkBytes), (byte)1, 70102, (byte)15, BigWorldModule.LevelProcessUuid });
                                client.Call<XRpcComponentActionResponse>("XRpcComponentAction", new object[] {
                                    "RpcVarNoteSetRequest", BigWorldXRpc.Args(7010249, 2, skkBytes), (byte)1, 70102, (byte)15, BigWorldModule.LevelProcessUuid });
                                client.Call<XRpcComponentActionResponse>("XRpcComponentAction", new object[] {
                                    "RpcVarNoteSetRequest", BigWorldXRpc.Args(7010249, 1, zeroBytes), (byte)1, 70102, (byte)15, BigWorldModule.LevelProcessUuid });
                                AssertEqual(true, BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [49]),
                                    "70102: invalid RpcVarNoteSetRequest variants do not prematurely complete N49");
                                // Valid case: XLevelProcess, Key=7010249, Type=1 (Int), Value=MsgPack(skkUuid) -> CommanderReturnReady=1 -> opens N45!
                                AssertEqual(0, client.Call<XRpcComponentActionResponse>("XRpcComponentAction", new object[] {
                                    "RpcVarNoteSetRequest", BigWorldXRpc.Args(7010249, 1, skkBytes), (byte)1, 70102, (byte)15, BigWorldModule.LevelProcessUuid }).Code,
                                    "70102: valid RpcVarNoteSetRequest on XLevelProcess succeeds");
                                List<object?[]> n45Pushes = DrainAndFinishClientActions70102(client.XRpcPushes("XRpcCommon"));
                                // N45 enteac runs RemoveTrialNpcFromTeam: returns [Commandant(Pos=0)], CurNpcPos=0, 0 replicates (reuses live PlayerSelfNpc).
                                object?[] n45Remove = n45Pushes.Single(e => (string)e[0]! == "RpcRemoveTrialNpcFromTeam");
                                object?[] n45RemoveArgs = MessagePackSerializer.Deserialize<object?[]>((byte[])n45Remove[1]!);
                                object?[] n45FightTeam = (object?[])n45RemoveArgs[1]!;
                                AssertEqual((0L, 1, 0, BigWorldModule.PlayerNpcUuid(0)),
                                    (BwInt(n45FightTeam[0]), ((object?[])n45FightTeam[1]!).Length, ((object?[])((object?[])n45FightTeam[2]!)[0]!).Length,
                                     BigWorldActors.TeamNpcUuid(harness.Session, 70102, 0)),
                                    "70102 N45: RemoveTrialNpcFromTeam restores Commandant at Pos 0 with 0 new replicates");
                                AssertEqual((false, true),
                                    (BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [49]),
                                     BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [45])),
                                    "70102: RpcVarNoteSetRequest(7010249, Int, skkUuid) triggers CommanderReturnReady=1, completing N49 and opening N45");

                                // Full post-boss completion: N45 -> N25 -> N28 -> N46 -> N4 -> N47 -> N48 (stage 10450127).
                                BigWorldMainlineData d127 = BigWorldMainlineData.LoadOrCreate(player.PlayerData.Id);
                                d127.ActiveStageId = 10450127;
                                if (d127.Stages.TryGetValue(10450127, out BigWorldMainlineStageRecord? s127Init))
                                {
                                    s127Init.Passed = false;
                                    s127Init.CompletedAchievementIds.Remove(1045012703);
                                    s127Init.PendingCompletedAchievementIds.Remove(1045012703);
                                }
                                d127.Save();

                                CompleteBtObj70102(1, 70102, 0, 45);
                                AssertEqual(true, BigWorldActors.TryGetUuid(harness.Session, 70102, BigWorldActors.NpcType, 110000008, out int chaosUuid),
                                    "70102 N45: Chaos 110000008 loaded on exitac");
                                AssertEqual(true,
                                    lastClientExecs70102.Any(x => x.Ctx == "XLevelBtObjectiveContext" && x.NodeId == 45 && x.ObjState == BigWorldBtRuntime.ObjScriptExit && x.Start == 1 && x.End == 1),
                                    "70102 N45: ScriptExit pushes RpcLevelActionClientExecute [1..1] for 14001 NpcRelativeFollowMove");
                                BigWorldMainlineStageRecord? stage127AfterN45 = BigWorldMainlineData.LoadOrCreate(player.PlayerData.Id).Stages.GetValueOrDefault(10450127);
                                AssertEqual(true, stage127AfterN45 is not null && stage127AfterN45.PendingCompletedAchievementIds.Contains(1045012703),
                                    "70102 N45: AchievementComplete records 1045012703 on stage 10450127");
                                AssertEqual((false, true),
                                    (BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [45]),
                                     BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [25])),
                                    "70102 N45: completes N45 and opens N25");

                                CompleteBtObj70102(1, 70102, 0, 25);
                                AssertEqual(true, BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [28]),
                                    "70102 N25: advances to N28");

                                CompleteBtObj70102(1, 70102, 0, 28);
                                AssertEqual(true, BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [46]),
                                    "70102 N28: advances to N46 (Drama_100107_009)");

                                CompleteBtObj70102(1, 70102, 0, 46);
                                AssertEqual(true,
                                    lastActorActionPushes70102.Any(e => (string)e[0]! == "RpcLevelSetNpcPoseRequest"
                                        && BwInt(MessagePackSerializer.Deserialize<object?[]>((byte[])e[1]!)[0]) == chaosUuid),
                                    "70102 N46: pushes RpcLevelSetNpcPoseRequest for Chaos 110000008");
                                AssertEqual((true, true),
                                    (BigWorldActors.TryGetUuid(harness.Session, 70102, BigWorldActors.SceneObjectType, 110000004, out _),
                                     BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [4])),
                                    "70102 N46: loads SceneObject 110000004 and opens N4");

                                CompleteBtObj70102(1, 70102, 0, 4);
                                AssertEqual(true, BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [47]),
                                    "70102 N4: advances to N47 (interact 110000004)");

                                CompleteBtObj70102(1, 70102, 0, 47);
                                BigWorldMainlineStageRecord? stage127AfterN47 = BigWorldMainlineData.LoadOrCreate(player.PlayerData.Id).Stages.GetValueOrDefault(10450127);
                                AssertEqual((true, true, false, false),
                                    (stage127AfterN47?.Passed ?? false,
                                     stage127AfterN47?.CompletedAchievementIds.Contains(1045012703) ?? false,
                                     stage127AfterN47?.PendingCompletedAchievementIds.Contains(1045012703) ?? true,
                                     BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 70102, [44, 49, 45, 25, 28, 46, 4, 47, 48])),
                                    "70102 N47: FinishMainlineInstLevel passes stage 10450127, promotes achievement 1045012703, and completes N48 / Q70102");
                                }
                                finally
                                {
                                    BigWorldLevelActions.Schedule = prevSchedule;
                                }
                            }
                            if (lvl == 70103)
                            {
                                // 70103 Chaos golden stairs (100000050, 100000051, 100000052): must replicate XRoadDynamicAppearComponent [Completed, IsActive].
                                foreach (int stairPid in new[] { 100000050, 100000051, 100000052 })
                                {
                                    object?[][] stairComps = MessagePackSerializer.Deserialize<object?[]>(
                                        (byte[])MessagePackSerializer.Deserialize<object?[]>(
                                            BigWorldModule.BuildSceneObjectReplicate(player, 70103, BigWorldModule.SceneObjectsOf(70103)[stairPid], 0x24F, 15, 1))[7]!).Cast<object?[]>().ToArray();
                                    object?[] roadRep = MessagePackSerializer.Deserialize<object?[]>((byte[])stairComps.Single(c => (string)c[1]! == "XRoadDynamicAppearComponent")[0]!);
                                    AssertEqual((2, false, false), (roadRep.Length, (bool)roadRep[0]!, (bool)roadRep[1]!),
                                        $"70103: stair {stairPid} replicates XRoadDynamicAppearComponent [false, false]");
                                }
                                // Activate 100000050 via 19029 and report completion via RpcRoadDynamicAppearCompletedRequest -> [true, true]; 100000051 stays [false, false].
                                AssertEqual(true, BigWorldActors.TryGetUuid(harness.Session, 70103, BigWorldActors.SceneObjectType, 100000050, out int stair50Uuid),
                                    "70103: stair 100000050 initially replicated");
                                BigWorldActionHandlers.Table[19029](new ActionEnv(harness.Session, 19029,
                                    Newtonsoft.Json.Linq.JObject.Parse("{\"p\":[100000050],\"a\":true}"),
                                    new BtObjectiveActionContext(1, 70103, 0, 8, 2, 70103), 70103));
                                AssertEqual(0, client.Call<XRpcComponentActionResponse>("XRpcComponentAction", new object[] {
                                    "RpcRoadDynamicAppearCompletedRequest", BigWorldXRpc.Args(), (byte)1, 70103, (byte)15, stair50Uuid }).Code,
                                    "70103: RpcRoadDynamicAppearCompletedRequest on 100000050 succeeds");
                                AssertEqual(((true, true), (false, false)),
                                    (BigWorldActionHandlers.GetRoadDynamicAppearState(harness.Session, 70103, 100000050),
                                     BigWorldActionHandlers.GetRoadDynamicAppearState(harness.Session, 70103, 100000051)),
                                    "70103: 100000050 tracks Completed=true, IsActive=true while 100000051 stays [false, false]");
                                // AirWall 110000006 replicates XSceneObjectAirWallComponent (null snapshot) + XSceneObjectBaseInfoComponent;
                                // Stair ramp colliders 100000123, 100000053, 100000054 (BaseId=414, Scale=1,3.5,1.1) replicate XSceneObjectBaseInfoComponent
                                // so XSceneObjectMoveComponent.OnLoadComplete applies BaseInfoCompTable.Scale; unscaled stair visual 100000050 does not.
                                object?[][] awComps = MessagePackSerializer.Deserialize<object?[]>(
                                    (byte[])MessagePackSerializer.Deserialize<object?[]>(
                                        BigWorldModule.BuildSceneObjectReplicate(player, 70103, BigWorldModule.SceneObjectsOf(70103)[110000006], 0x25F, 15, 2))[7]!).Cast<object?[]>().ToArray();
                                AssertEqual((true, true, true),
                                    (awComps.Any(c => (string)c[1]! == "XSceneObjectAirWallComponent"),
                                     awComps.Single(c => (string)c[1]! == "XSceneObjectAirWallComponent")[0] is null,
                                     awComps.Any(c => (string)c[1]! == "XSceneObjectBaseInfoComponent")),
                                    "70103: SceneObject 110000006 replicates XSceneObjectAirWallComponent + XSceneObjectBaseInfoComponent");
                                foreach (int rampPid in new[] { 100000123, 100000053, 100000054 })
                                {
                                    object?[][] rampComps = MessagePackSerializer.Deserialize<object?[]>(
                                        (byte[])MessagePackSerializer.Deserialize<object?[]>(
                                            BigWorldModule.BuildSceneObjectReplicate(player, 70103, BigWorldModule.SceneObjectsOf(70103)[rampPid], 0x26F, 15, 3))[7]!).Cast<object?[]>().ToArray();
                                    AssertEqual((true, true),
                                        (rampComps.Any(c => (string)c[1]! == "XSceneObjectBaseInfoComponent"),
                                         rampComps.Single(c => (string)c[1]! == "XSceneObjectBaseInfoComponent")[0] is null),
                                        $"70103: stair ramp {rampPid} replicates XSceneObjectBaseInfoComponent (null snapshot) so Scale=(1,3.5,1.1) applies");
                                }
                                object?[][] stair50Comps = MessagePackSerializer.Deserialize<object?[]>(
                                    (byte[])MessagePackSerializer.Deserialize<object?[]>(
                                        BigWorldModule.BuildSceneObjectReplicate(player, 70103, BigWorldModule.SceneObjectsOf(70103)[100000050], 0x27F, 15, 4))[7]!).Cast<object?[]>().ToArray();
                                AssertEqual((false, false),
                                    (stair50Comps.Any(c => (string)c[1]! == "XSceneObjectBaseInfoComponent"),
                                     stair50Comps.Any(c => (string)c[1]! == "XSceneObjectTrajectoryComponent")),
                                    "70103: unscaled non-trajectory stair visual 100000050 omits BaseInfo and Trajectory");
                                // Trajectory guide line (70102/410003 FxV70KejiyindaoxianPurple2) replicates XSceneObjectTrajectoryComponent [nil] (91c0).
                                object?[][] trajComps = MessagePackSerializer.Deserialize<object?[]>(
                                    (byte[])MessagePackSerializer.Deserialize<object?[]>(
                                        BigWorldModule.BuildSceneObjectReplicate(player, 70102, BigWorldModule.SceneObjectsOf(70102)[410003], 0x285, 15, 5))[7]!).Cast<object?[]>().ToArray();
                                AssertEqual("91c0",
                                    Convert.ToHexString((byte[])trajComps.Single(c => (string)c[1]! == "XSceneObjectTrajectoryComponent")[0]!).ToLowerInvariant(),
                                    "70102: Trajectory SceneObject 410003 replicates XSceneObjectTrajectoryComponent [nil] (91c0)");
                                // Older 10-key BaseInfoComp (no PrefabModel) in SkyGarden 4044/4100016 still replicates XSceneObjectBaseInfoComponent.
                                object?[][] olderBaseInfoComps = MessagePackSerializer.Deserialize<object?[]>(
                                    (byte[])MessagePackSerializer.Deserialize<object?[]>(
                                        BigWorldModule.BuildSceneObjectReplicate(player, 4044, BigWorldModule.SceneObjectsOf(4044)[4100016], 0x28F, 15, 5))[7]!).Cast<object?[]>().ToArray();
                                AssertEqual((true, true),
                                    (olderBaseInfoComps.Any(c => (string)c[1]! == "XSceneObjectBaseInfoComponent"),
                                     olderBaseInfoComps.Single(c => (string)c[1]! == "XSceneObjectBaseInfoComponent")[0] is null),
                                    "4044: 10-key BaseInfoComp SceneObject 4100016 replicates XSceneObjectBaseInfoComponent (null snapshot)");
                                // Last-in-group boundary regression: trailing Npcs must never spill BaseInfoComp/Var flags onto the last SceneObject.
                                foreach ((int checkLvl, int checkPid) in new[] { (100108, 90000005), (100103, 70000038), (70102, 110000046), (5001, 1100095) })
                                {
                                    object?[][] lastComps = MessagePackSerializer.Deserialize<object?[]>(
                                        (byte[])MessagePackSerializer.Deserialize<object?[]>(
                                            BigWorldModule.BuildSceneObjectReplicate(player, checkLvl, BigWorldModule.SceneObjectsOf(checkLvl)[checkPid], 0x29F, 15, 6))[7]!).Cast<object?[]>().ToArray();
                                    AssertEqual((false, false),
                                        (lastComps.Any(c => (string)c[1]! == "XSceneObjectBaseInfoComponent"),
                                         lastComps.Any(c => (string)c[1]! == "XVarComponent")),
                                        $"{checkLvl}: last-in-group SceneObject {checkPid} does not get spilled BaseInfo or XVarComponent");
                                }
                            }
                            if (lvl == 100108)
                            {
                                // XGameplayFlyCombat must be replicated in BuildRepLevel for Stage 10450128 / Level 100108.
                                object?[] repLevel108 = MessagePackSerializer.Deserialize<object?[]>(ew.EnterResultData!.LevelData);
                                object?[] repActors108 = (object?[])((object?[])repLevel108[2]!)[0]!;
                                AssertEqual(true, repActors108.Cast<object?[]>().Any(a => (string)a[0]! == "XGameplayFlyCombat"),
                                    "100108: XGameplayFlyCombat replicated in BuildRepLevel");

                                // Capture pushes emitted during RpcPlayerEnterLevelComplete (Node 14 enteac) before any further calls.
                                List<object?[]> enter108Common = client.XRpcPushes("XRpcCommon");
                                List<object?[]> enter108Comp = client.XRpcPushes("XRpcComponentAction");
                                client.Call<object?>("LoadCompleteRequest", new Dictionary<string, object>());
                                AssertEqual(true, BigWorldActors.TryGetUuid(harness.Session, 100108, BigWorldActors.NpcType, 90000001, out int arius1Uuid),
                                    "100108 N14: Arius Phase 1 (90000001) loaded");
                                int commandantUuid108 = BigWorldModule.PlayerNpcUuid(0);
                                object?[] p108Append = MessagePackSerializer.Deserialize<object?[]>(
                                    (byte[])enter108Common.Single(e => (string)e[0]! == "RpcAddTrialNpcToTeam")[1]!);
                                object?[] ft108Append = (object?[])p108Append[2]!;
                                AssertEqual((2L, 1L, 2, 1, commandantUuid108),
                                    (BwInt(p108Append[1]), BwInt(ft108Append[0]), ((object?[])ft108Append[1]!).Length,
                                     ((object?[])((object?[])ft108Append[2]!)[0]!).Length, BigWorldActors.TeamNpcUuid(harness.Session, 100108, 1)),
                                    "100108 N14: Append [3026] CurNpcPos=2 puts Chaos at Pos 0 (1 new replicate) and Commandant active at Pos 1");

                                bool HasAddBuff(List<object?[]> comp, int templateId, int targetUuid, int? launcherUuid = null) =>
                                    comp.Any(e =>
                                    {
                                        if ((string)e[0]! != "RpcRequestAddBuff" || (int)BwInt(e[5]) != targetUuid)
                                            return false;
                                        object?[] a = MessagePackSerializer.Deserialize<object?[]>((byte[])e[1]!);
                                        return a.Length == 7 && BwInt(a[0]) == templateId
                                            && (launcherUuid is null || BwInt(a[3]) == launcherUuid.Value);
                                    });
                                bool HasRemoveBuff(List<object?[]> comp, int templateId, int targetUuid) =>
                                    comp.Any(e =>
                                    {
                                        if ((string)e[0]! != "RpcRequestRemoveBuffByTemplateId" || (int)BwInt(e[5]) != targetUuid)
                                            return false;
                                        object?[] a = MessagePackSerializer.Deserialize<object?[]>((byte[])e[1]!);
                                        return a.Length == 1 && BwInt(a[0]) == templateId;
                                    });
                                bool HasCombatSignalPush(List<object?[]> common, int levelId, int signalId, int placeId, int actorType) =>
                                    common.Any(e =>
                                    {
                                        if ((string)e[0]! != "RpcCombatSignalNotify")
                                            return false;
                                        Dictionary<object, object?> m = MessagePackSerializer.Deserialize<Dictionary<object, object?>>((byte[])e[1]!);
                                        if (!m.TryGetValue("LevelId", out object? lv) || BwInt(lv) != levelId) return false;
                                        if (!m.TryGetValue("SignalId", out object? si) || BwInt(si) != signalId) return false;
                                        if (!m.TryGetValue("ActorPlaceId", out object? apiObj) || apiObj is not Dictionary<object, object?> api) return false;
                                        return BwInt(api["PlaceId"]) == placeId && BwInt(api["ActorType"]) == actorType;
                                    });
                                byte[] CombatSignalPayload(int levelId, int signalId, int placeId, int actorType) =>
                                    MessagePackSerializer.Serialize(new Dictionary<string, object>
                                    {
                                        ["LevelId"] = levelId,
                                        ["SignalId"] = signalId,
                                        ["ActorPlaceId"] = new Dictionary<string, int>
                                        {
                                            ["PlaceId"] = placeId,
                                            ["ActorType"] = actorType,
                                        },
                                    });

                                AssertEqual(false, enter108Comp.Any(e => (string)e[0]! == "RepBuff"),
                                    "100108 N14: zero legacy RepBuff pushes");
                                AssertEqual((true, true, true),
                                    (HasAddBuff(enter108Comp, 8005976, arius1Uuid, commandantUuid108),
                                     HasAddBuff(enter108Comp, 1000520, arius1Uuid, commandantUuid108),
                                     HasAddBuff(enter108Comp, 1000446, commandantUuid108, commandantUuid108)),
                                    "100108 N14: enteac pushes RpcRequestAddBuff for 8005976/1000520 on 90000001 and 1000446 on Commandant");

                                // Prepare stage 10450128 for achievement & finish assertions.
                                BigWorldMainlineData d128 = BigWorldMainlineData.LoadOrCreate(player.PlayerData.Id);
                                d128.ActiveStageId = 10450128;
                                if (d128.Stages.TryGetValue(10450128, out BigWorldMainlineStageRecord? s128Init))
                                {
                                    s128Init.Passed = false;
                                    foreach (int ach in new[] { 1045012801, 1045012802, 1045012803 })
                                    {
                                        s128Init.CompletedAchievementIds.Remove(ach);
                                        s128Init.PendingCompletedAchievementIds.Remove(ach);
                                    }
                                }
                                d128.Save();

                                Action<TimeSpan, Action> prevSchedule108 = BigWorldLevelActions.Schedule;
                                BigWorldLevelActions.Schedule = (_, cb) => cb();
                                try
                                {
                                    (List<object?[]> Common, List<object?[]> Comp, List<object?[]> Actor) DrainClientActions108(List<object?[]>? seedCommon = null)
                                    {
                                        List<object?[]> allCommon = seedCommon is null ? [] : [.. seedCommon];
                                        allCommon.AddRange(client.XRpcPushes("XRpcCommon"));
                                        List<object?[]> allComp = client.XRpcPushes("XRpcComponentAction");
                                        List<object?[]> allActor = client.XRpcPushes("XRpcActorAction");
                                        Queue<object?[]> pending = new(allCommon);
                                        while (pending.Count > 0)
                                        {
                                            object?[] env = pending.Dequeue();
                                            if ((string)env[0]! != "RpcLevelActionClientExecute")
                                                continue;
                                            byte[] execBytes = (byte[])env[1]!;
                                            MessagePackReader mr = new(execBytes);
                                            int lid = 0, sIdx = 0, eIdx = 0;
                                            string? cName = null;
                                            Dictionary<string, object> cFields = new();
                                            for (int m = mr.ReadMapHeader(); m > 0; m--)
                                            {
                                                switch (mr.ReadString())
                                                {
                                                    case "ActionListId": lid = mr.ReadInt32(); break;
                                                    case "StartIndex": sIdx = mr.ReadInt32(); break;
                                                    case "EndIndex": eIdx = mr.ReadInt32(); break;
                                                    case "LaunchContext":
                                                        cName = mr.ReadString();
                                                        for (int cm = mr.ReadMapHeader(); cm > 0; cm--)
                                                        {
                                                            string fk = mr.ReadString()!;
                                                            cFields[fk] = mr.NextMessagePackType == MessagePackType.Boolean
                                                                ? mr.ReadBoolean()
                                                                : mr.ReadInt32();
                                                        }
                                                        break;
                                                    default: mr.Skip(); break;
                                                }
                                            }
                                            byte[] finishArgs = BigWorldModule.Pack((ref MessagePackWriter w) =>
                                            {
                                                w.WriteMapHeader(4);
                                                w.Write("ActionListId"); BigWorldXRpc.WriteInt(ref w, lid);
                                                w.Write("StartIndex"); BigWorldXRpc.WriteInt(ref w, sIdx);
                                                w.Write("EndIndex"); BigWorldXRpc.WriteInt(ref w, eIdx);
                                                w.Write("Context");
                                                w.Write(cName!);
                                                w.WriteMapHeader(cFields.Count);
                                                foreach ((string fk, object fv) in cFields)
                                                {
                                                    w.Write(fk);
                                                    if (fv is bool b) w.Write(b);
                                                    else BigWorldXRpc.WriteInt(ref w, (int)fv);
                                                }
                                            });
                                            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                                "RpcLevelActionClientExecuteFinish", finishArgs, (byte)1, 100108, (byte)15 }).Code,
                                                $"100108: Finish client action list {lid} [{sIdx}..{eIdx}]");
                                            List<object?[]> nextCommon = client.XRpcPushes("XRpcCommon");
                                            allComp.AddRange(client.XRpcPushes("XRpcComponentAction"));
                                            allActor.AddRange(client.XRpcPushes("XRpcActorAction"));
                                            allCommon.AddRange(nextCommon);
                                            foreach (object?[] ne in nextCommon)
                                                pending.Enqueue(ne);
                                        }
                                        return (allCommon, allComp, allActor);
                                    }
                                    (List<object?[]> Common, List<object?[]> Comp, List<object?[]> Actor) FinishDrama108(string dramaName)
                                    {
                                        AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                            "RpcDramaFinishNotify", BigWorldXRpc.Args(dramaName, 0, new Dictionary<int, List<int>>()), (byte)1, 100108, (byte)15 }).Code,
                                            $"100108: RpcDramaFinishNotify {dramaName}");
                                        return DrainClientActions108();
                                    }
                                    (List<object?[]> Common, List<object?[]> Comp, List<object?[]> Actor) SendSignal108(int signalId, int placeId, int actorType = 1)
                                    {
                                        AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                            "RpcCombatSignalNotify", CombatSignalPayload(100108, signalId, placeId, actorType), (byte)1, 100108, (byte)15 }).Code,
                                            $"100108: RpcCombatSignalNotify si={signalId} pid={placeId}");
                                        return DrainClientActions108();
                                    }

                                    // Complete N14 ScriptEnter (ScreenFadeOut) so N14 enters InProgress before drama finish.
                                    DrainClientActions108(enter108Common);
                                    AssertEqual(true, BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 100108, [14]),
                                        "100108: Q100108 starts at Node 14 (7_0_Boss_0)");

                                    // Finish N14 (7_0_Boss_0) -> exitac removes 1000520, adds 8031089 -> N30 obstacles off -> N12 WaitCombatSignal.
                                    var n14Exit = FinishDrama108("7_0_Boss_0");
                                    AssertEqual((true, true, false, true),
                                        (HasRemoveBuff(n14Exit.Comp, 1000520, arius1Uuid),
                                         HasAddBuff(n14Exit.Comp, 8031089, arius1Uuid, commandantUuid108),
                                         BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 100108, [14, 30]),
                                         BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 100108, [12])),
                                        "100108 N14->N30->N12: removes 1000520, adds 8031089, clears obstacles, enters N12");

                                    // N12 signal filtering: wrong SignalId or wrong PlaceId must NOT complete N12.
                                    SendSignal108(2, 90000001);
                                    SendSignal108(1, 90000002);
                                    AssertEqual(true, BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 100108, [12]),
                                        "100108 N12: mismatched SignalId or PlaceId does not complete N12");

                                    // Valid N12 signal (si=1, pid=90000001) enters N40 (7_0_Boss_1).
                                    var n40Enter = SendSignal108(1, 90000001);
                                    AssertEqual((false, true, true),
                                        (BigWorldActors.TryGetUuid(harness.Session, 100108, BigWorldActors.NpcType, 90000001, out _),
                                         BigWorldActors.TryGetUuid(harness.Session, 100108, BigWorldActors.NpcType, 90000002, out int arius2Uuid),
                                         BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 100108, [40])),
                                        "100108 N40: 90000001 unloaded, 90000002 loaded, N40 active");
                                    AssertEqual((true, true, true, true),
                                        (HasAddBuff(n40Enter.Comp, 8005976, arius2Uuid, commandantUuid108),
                                         HasAddBuff(n40Enter.Comp, 8032204, commandantUuid108, commandantUuid108),
                                         HasAddBuff(n40Enter.Comp, 1000520, arius2Uuid, commandantUuid108),
                                         HasAddBuff(n40Enter.Comp, 1000446, commandantUuid108, commandantUuid108)),
                                        "100108 N40: enteac pushes RpcRequestAddBuff for 8005976/8032204/1000520/1000446");
                                    AssertEqual(true,
                                        BigWorldMainlineData.LoadOrCreate(player.PlayerData.Id).Stages.GetValueOrDefault(10450128)?.PendingCompletedAchievementIds.Contains(1045012801) ?? false,
                                        "100108 N40: achievement 1045012801 recorded");

                                    // Finish N40 -> N34 (N2 obstacles + N35 caption finish) -> N18.
                                    var n40Exit = FinishDrama108("7_0_Boss_1");
                                    AssertEqual((true, true, true),
                                        (HasAddBuff(n40Exit.Comp, 8032202, commandantUuid108, commandantUuid108),
                                         HasRemoveBuff(n40Exit.Comp, 1000520, arius2Uuid),
                                         BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 100108, [18])),
                                        "100108 N40->N34->N18: adds 8032202, removes 1000520, advances to N18");

                                    // N18 (si=2) + caption -> N15 (si=3) -> N25 parallel (N26, N28, N31 drama 7_0_Boss_2_3).
                                    SendSignal108(2, 90000002);
                                    AssertEqual(true, BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 100108, [15]),
                                        "100108 N18: advances to N15");
                                    var n25Enter = SendSignal108(3, 90000002);
                                    AssertEqual((true, true),
                                        (BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 100108, [31]),
                                         n25Enter.Actor.Any(e => (string)e[0]! == "RpcLevelSetNpcPoseRequest"
                                             && BwInt(MessagePackSerializer.Deserialize<object?[]>((byte[])e[1]!)[0]) == arius2Uuid)),
                                        "100108 N25: N26 repositions 90000002 and N31 (7_0_Boss_2_3) is active");

                                    // Finish N31 -> N29 -> N41 (server pushes RpcCombatSignalNotify si=4 for 90000002) -> N42.
                                    var n41 = FinishDrama108("7_0_Boss_2_3");
                                    AssertEqual((true, true),
                                        (HasCombatSignalPush(n41.Common, 100108, 4, 90000002, 1),
                                         BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 100108, [42])),
                                        "100108 N41: server pushes RpcCombatSignalNotify si=4 for 90000002 and enters N42");

                                    // N42 (si=5) -> N39 (7_0_Boss_2_4_1 finish -> server pushes si=6 for 90000002) -> N47.
                                    SendSignal108(5, 90000002);
                                    AssertEqual(true, BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 100108, [39]),
                                        "100108 N42: advances to N39 (7_0_Boss_2_4_1)");
                                    var n39Exit = FinishDrama108("7_0_Boss_2_4_1");
                                    AssertEqual((true, true),
                                        (HasCombatSignalPush(n39Exit.Common, 100108, 6, 90000002, 1),
                                         BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 100108, [47])),
                                        "100108 N39: server pushes RpcCombatSignalNotify si=6 for 90000002 and enters N47");

                                    // N47 (si=7) -> N16 (7_0_Boss_2_4_2 finish) -> N49 (7_0_Boss_2_5 enteac pushes si=8 for 90000002).
                                    SendSignal108(7, 90000002);
                                    AssertEqual(true, BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 100108, [16]),
                                        "100108 N47: advances to N16 (7_0_Boss_2_4_2)");
                                    var n49Enter = FinishDrama108("7_0_Boss_2_4_2");
                                    AssertEqual((true, true),
                                        (HasCombatSignalPush(n49Enter.Common, 100108, 8, 90000002, 1),
                                         BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 100108, [49])),
                                        "100108 N49: server pushes RpcCombatSignalNotify si=8 for 90000002 and enters N49 (7_0_Boss_2_5)");

                                    // Finish N49 -> exitac removes 8005976 on 90000002 -> N21 KillEnemy [90000002].
                                    var n49Exit = FinishDrama108("7_0_Boss_2_5");
                                    AssertEqual((true, true),
                                        (HasRemoveBuff(n49Exit.Comp, 8005976, arius2Uuid),
                                         BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 100108, [21])),
                                        "100108 N49: exitac removes 8005976 on 90000002 and enters N21");

                                    // N21: kill Arius Phase 2 (90000002) via XRpcNpcDieRequest -> achievement 1045012802 -> N22 (7_0_Boss_3_1).
                                    AssertEqual(0, client.Call<XRpcActorActionResponse>("XRpcActorAction", new object[] {
                                        "XRpcNpcDieRequest", BigWorldXRpc.Args(arius2Uuid, 0, 0), (byte)1, 100108, (byte)15, 0 }).Code,
                                        "100108 N21: kill Arius Phase 2 (90000002)");
                                    var n22Enter = DrainClientActions108();
                                    object?[] p108Cover = MessagePackSerializer.Deserialize<object?[]>(
                                        (byte[])n22Enter.Common.Single(e => (string)e[0]! == "RpcAddTrialNpcToTeam")[1]!);
                                    object?[] ft108Cover = (object?[])p108Cover[2]!;
                                    AssertEqual((1L, 0L, 1, 1),
                                        (BwInt(p108Cover[1]), BwInt(ft108Cover[0]), ((object?[])ft108Cover[1]!).Length,
                                         ((object?[])((object?[])ft108Cover[2]!)[0]!).Length),
                                        "100108 N22: Cover [3508] CurNpcPos=1 puts 3508 at Pos 0 (1 new replicate)");
                                    int npc3508Uuid = BigWorldActors.TeamNpcUuid(harness.Session, 100108, 0);
                                    AssertEqual((true, true, true, true),
                                        (npc3508Uuid > 0 && npc3508Uuid != commandantUuid108,
                                         BigWorldActors.TryGetUuid(harness.Session, 100108, BigWorldActors.NpcType, 90000003, out int arius3Uuid),
                                         HasAddBuff(n22Enter.Comp, 3508001, npc3508Uuid, npc3508Uuid),
                                         BigWorldMainlineData.LoadOrCreate(player.PlayerData.Id).Stages.GetValueOrDefault(10450128)?.PendingCompletedAchievementIds.Contains(1045012802) ?? false),
                                        "100108 N21->N22: achievement 1045012802, 90000003 loaded, buff 3508001 targets 3508's new UUID");

                                    // Finish N22 -> exitac adds 3510001 on 90000003 -> N10 (si=9, pid=90000003).
                                    var n22Exit = FinishDrama108("7_0_Boss_3_1");
                                    AssertEqual((true, true),
                                        (HasAddBuff(n22Exit.Comp, 3510001, arius3Uuid, npc3508Uuid),
                                         BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 100108, [10])),
                                        "100108 N22->N10: adds 3510001 on 90000003 and enters N10");

                                    // N10 (si=9) -> N11 (7_0_Boss_4_1QTE): removes 3510005 even though never added, adds 3508002 on 3508.
                                    var n11Enter = SendSignal108(9, 90000003);
                                    AssertEqual((true, true, true),
                                        (HasRemoveBuff(n11Enter.Comp, 3510005, arius3Uuid),
                                         HasAddBuff(n11Enter.Comp, 3508002, npc3508Uuid, npc3508Uuid),
                                         BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 100108, [11])),
                                        "100108 N11: removes untracked buff 3510005 on 90000003 and adds 3508002 on 3508");

                                    // Finish N11 -> exitac adds 3510002 on 90000003 -> N43 (si=10, pid=90000003).
                                    var n11Exit = FinishDrama108("7_0_Boss_4_1QTE");
                                    AssertEqual((true, true),
                                        (HasAddBuff(n11Exit.Comp, 3510002, arius3Uuid, npc3508Uuid),
                                         BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 100108, [43])),
                                        "100108 N11->N43: adds 3510002 on 90000003 and enters N43");

                                    // N43 (si=10) -> N36 (7_0_Boss_4_2QTE finish) -> achievement 1045012803 + FinishMainlineInstLevel stage 10450128.
                                    SendSignal108(10, 90000003);
                                    AssertEqual(true, BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 100108, [36]),
                                        "100108 N43: enters N36 (7_0_Boss_4_2QTE)");
                                    FinishDrama108("7_0_Boss_4_2QTE");
                                    BigWorldMainlineStageRecord? stage128Done = BigWorldMainlineData.LoadOrCreate(player.PlayerData.Id).Stages.GetValueOrDefault(10450128);
                                    AssertEqual((true, true, true, true, false),
                                        (stage128Done?.Passed ?? false,
                                         stage128Done?.CompletedAchievementIds.Contains(1045012801) ?? false,
                                         stage128Done?.CompletedAchievementIds.Contains(1045012802) ?? false,
                                         stage128Done?.CompletedAchievementIds.Contains(1045012803) ?? false,
                                         stage128Done?.PendingCompletedAchievementIds.Count > 0),
                                        "100108 N36: stage 10450128 passed and achievements 1045012801/02/03 promoted");

                                    List<object?[]> DrainRawCommon108()
                                    {
                                        List<object?[]> res = [];
                                        for (int idle = 0; idle < 3; idle++)
                                        {
                                            while (harness.TryReadAvailablePacket("100108 raw drain", out Packet pkt))
                                            {
                                                idle = 0;
                                                if (pkt.Type != Packet.ContentType.Push) continue;
                                                Packet.Push push = MessagePackSerializer.Deserialize<Packet.Push>(pkt.Content);
                                                if (push.Name == "XRpcCommon")
                                                    res.Add(MessagePackSerializer.Deserialize<object?[]>(push.Content));
                                            }
                                            Thread.Sleep(20);
                                        }
                                        return res;
                                    }

                                    // RemoveTrialNpcFromTeam after Cover: reuses surviving PlayerSelfNpc with 0 new replicates.
                                    BigWorldTrialTeam.Remove(harness.Session, 100108);
                                    List<object?[]> removePushes108 = DrainRawCommon108();
                                    object?[] p108Remove = MessagePackSerializer.Deserialize<object?[]>(
                                        (byte[])removePushes108.Single(e => (string)e[0]! == "RpcRemoveTrialNpcFromTeam")[1]!);
                                    object?[] ft108Remove = (object?[])p108Remove[1]!;
                                    AssertEqual((0L, 1, 0, commandantUuid108),
                                        (BwInt(ft108Remove[0]), ((object?[])ft108Remove[1]!).Length,
                                         ((object?[])((object?[])ft108Remove[2]!)[0]!).Length, BigWorldActors.TeamNpcUuid(harness.Session, 100108, 0)),
                                        "100108: Remove after Cover reuses surviving PlayerSelfNpc with 0 new replicates");

                                    // Spot resolution: TryGetSpot (100103/70000003 & 100108/90000005) + 20000 TeleportPlayer IsUseSpot=true.
                                    AssertEqual(true, BigWorldMobSpawner.TryGetSpot(100103, 70000003, out float[] spot103Pos, out float[] spot103Rot),
                                        "Spot resolution: TryGetSpot(100103, 70000003) succeeds");
                                    AssertEqual((3, 3, true), (spot103Pos.Length, spot103Rot.Length, spot103Pos[0] != 0f || spot103Pos[1] != 0f || spot103Pos[2] != 0f),
                                        "Spot resolution: spot 70000003 returns non-zero 3D coordinates");
                                    AssertEqual(true, BigWorldMobSpawner.TryGetSpot(100108, 90000005, out float[] spot108Pos, out _),
                                        "Spot resolution: TryGetSpot(100108, 90000005) succeeds");
                                    BigWorldActionHandlers.Table[20000](new ActionEnv(harness.Session, 20000,
                                        Newtonsoft.Json.Linq.JObject.Parse("{\"CoordMode\":0,\"Position\":[0,0,0],\"Rotation\":[0,0,0],\"IsUseSpot\":true,\"SpotId\":90000005}"),
                                        new BtObjectiveActionContext(1, 100108, 0, 1, 2, 100108), 100108));
                                    AssertEqual(true, BigWorldActors.TryGetPlayerPosition(harness.Session, 100108, out var tpPos)
                                        && Math.Abs(tpPos.X - spot108Pos[0]) < 1e-3
                                        && Math.Abs(tpPos.Y - spot108Pos[1]) < 1e-3
                                        && Math.Abs(tpPos.Z - spot108Pos[2]) < 1e-3,
                                        "TeleportPlayer IsUseSpot=true records LevelSpot 90000005 coordinates instead of (0,0,0)");
                                    // Missing SpotId with IsUseSpot=true must not overwrite player position with placeholder (0,0,0).
                                    BigWorldActionHandlers.Table[20000](new ActionEnv(harness.Session, 20000,
                                        Newtonsoft.Json.Linq.JObject.Parse("{\"CoordMode\":0,\"Position\":[0,0,0],\"Rotation\":[0,0,0],\"IsUseSpot\":true,\"SpotId\":9999999}"),
                                        new BtObjectiveActionContext(1, 100108, 0, 1, 2, 100108), 100108));
                                    AssertEqual(true, BigWorldActors.TryGetPlayerPosition(harness.Session, 100108, out var tpPosAfterMissing)
                                        && Math.Abs(tpPosAfterMissing.X - spot108Pos[0]) < 1e-3
                                        && Math.Abs(tpPosAfterMissing.Y - spot108Pos[1]) < 1e-3
                                        && Math.Abs(tpPosAfterMissing.Z - spot108Pos[2]) < 1e-3,
                                        "TeleportPlayer IsUseSpot=true with missing SpotId preserves previous position");

                                    // Malformed/truncated RpcCombatSignalNotify must be ignored without throwing.
                                    AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                        "RpcCombatSignalNotify", new byte[] { 0x83 }, (byte)1, 100108, (byte)15 }).Code,
                                        "RpcCombatSignalNotify: truncated payload safely returns 0");

                                    // WaitCombatSignal CompleteMode: cm=0 (All) requires all entries; cm=1 (Any) completes on first match.
                                    string BuildSignalBt(int hostId, int cm) =>
                                        $"{{\"t\":0,\"hi\":{hostId},\"rni\":1,\"n\":{{\"1\":{{\"$btHash\":-134369758,\"i\":1,\"pi\":0,\"li\":100108,\"cm\":{cm},\"we\":[{{\"id\":1,\"si\":101,\"api\":{{\"PlaceId\":90000002,\"ActorType\":1}}}},{{\"id\":2,\"si\":102,\"api\":{{\"PlaceId\":90000002,\"ActorType\":1}}}}]}}}}}}";
                                    BigWorldBtRuntime.StartQuestBt(harness.Session, new AscNet.Table.V2.share.statussyncfight.quest.DlcQuestBtTable
                                    {
                                        Id = 99999001, UniverseType = 2, LevelId = 100108, QuestType = 6,
                                        BtConfig = BuildSignalBt(99999001, cm: 0),
                                    });
                                    DrainRawCommon108();
                                    // Wrong ActorType (0 or 2 when waiter requires 1) must not match.
                                    SendSignal108(101, 90000002, actorType: 0);
                                    SendSignal108(101, 90000002, actorType: 2);
                                    AssertEqual(true, BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 99999001, [1]),
                                        "WaitCombatSignal: missing/mismatched ActorType does not match");
                                    SendSignal108(101, 90000002);
                                    AssertEqual(true, BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 99999001, [1]),
                                        "WaitCombatSignal cm=0 (All): first of two entries keeps objective in progress");
                                    SendSignal108(102, 90000002);
                                    AssertEqual(false, BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 99999001, [1]),
                                        "WaitCombatSignal cm=0 (All): second entry completes objective");

                                    BigWorldBtRuntime.StartQuestBt(harness.Session, new AscNet.Table.V2.share.statussyncfight.quest.DlcQuestBtTable
                                    {
                                        Id = 99999002, UniverseType = 2, LevelId = 100108, QuestType = 6,
                                        BtConfig = BuildSignalBt(99999002, cm: 1),
                                    });
                                    DrainRawCommon108();
                                    AssertEqual(true, BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 99999002, [1]),
                                        "WaitCombatSignal cm=1 (Any): objective starts in progress");
                                    SendSignal108(101, 90000002);
                                    AssertEqual(false, BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 99999002, [1]),
                                        "WaitCombatSignal cm=1 (Any): first matching entry completes objective immediately");

                                    // Chaos (NpcId 7013, StateTreeId=7013) replicates XAIComponent/XStateTreeComponent/XNpcDecisionClusterComponent;
                                    // Commandant (NpcId 7000, StateTreeId=0) omits them.
                                    object?[][] chaosComps = MessagePackSerializer.Deserialize<object?[]>(
                                        BigWorldModule.BuildNpcComponents(player, new Theatre5WorldNpcData { Id = 7013, TrialId = 3026 }, 0x20, isBackstage: true))
                                        .Cast<object?[]>().ToArray();
                                    string[] chaosCompNames = chaosComps.Select(c => (string)c[1]!).ToArray();
                                    int varIdx = Array.IndexOf(chaosCompNames, "XVarComponent");
                                    AssertEqual("XAIComponent", chaosCompNames[varIdx + 1], "7013: XAIComponent follows XVarComponent");
                                    var aiSnap = (IDictionary<object, object>)MessagePackSerializer.Deserialize<object>((byte[])chaosComps[varIdx + 1][0]!);
                                    AssertEqual((true, true, true), ((bool)aiSnap["AIEnabled"], (bool)aiSnap["FightStateTreeEnabled"], (bool)aiSnap["LevelPlayStateTreeEnabled"]),
                                        "7013: XAIComponent enables AI + FightStateTree + LevelPlayStateTree");
                                    AssertEqual((true, true), (chaosCompNames.Contains("XStateTreeComponent"), chaosCompNames.Contains("XNpcDecisionClusterComponent")),
                                        "7013: XStateTreeComponent + XNpcDecisionClusterComponent replicated");
                                    string[] cmdrCompNames = MessagePackSerializer.Deserialize<object?[]>(
                                        BigWorldModule.BuildNpcComponents(player, new Theatre5WorldNpcData { Id = 7000, IsPlayerSelf = true }, 0x21, isBackstage: false))
                                        .Cast<object?[]>().Select(c => (string)c[1]!).ToArray();
                                    AssertEqual((false, false, false),
                                        (cmdrCompNames.Contains("XAIComponent"), cmdrCompNames.Contains("XStateTreeComponent"), cmdrCompNames.Contains("XNpcDecisionClusterComponent")),
                                        "7000: StateTreeId=0 omits AI/StateTree/DecisionCluster components");

                                    // RpcChangeCharStayStateRequest + RpcSwitchCharRequest (bare 3-float Vector3 + lock-release echoes).
                                    BigWorldTrialTeam.Add(harness.Session, 100108, [3026], BigWorldTrialTeam.Append, 2, null);
                                    DrainRawCommon108();
                                    client.XRpcPushes("XRpcCommon");
                                    byte[] stayReq = BigWorldModule.Pack((ref MessagePackWriter w) =>
                                    {
                                        w.WriteArrayHeader(7);
                                        BigWorldXRpc.WriteInt(ref w, 100108);
                                        BigWorldXRpc.WriteInt(ref w, 1441003);
                                        BigWorldXRpc.WriteInt(ref w, 7013);
                                        w.Write(true);
                                        BigWorldXRpc.WriteInt(ref w, 1); // ECharState.Stay
                                        w.Write(1681.5f); w.Write(507.25f); w.Write(1694.75f); // Vector3 bare 3 floats
                                        BigWorldXRpc.WriteInt(ref w, 42); // RequestId
                                    });
                                    AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                        "RpcChangeCharStayStateRequest", stayReq, (byte)1, 100108, (byte)15 }).Code,
                                        "RpcChangeCharStayStateRequest accepted");
                                    byte[] stayRespPayload = (byte[])client.XRpcPushes("XRpcCommon").Single(x => (string)x[0]! == "RpcChangeCharStayStateResponse")[1]!;
                                    {
                                        MessagePackReader r = new(stayRespPayload);
                                        AssertEqual(6, r.ReadArrayHeader(), "RpcChangeCharStayStateResponse 6 keys");
                                        AssertEqual((100108, 0, 1), (r.ReadInt32(), r.ReadInt32(), r.ReadInt32()), "stay resp LevelId/Pos=0/Stay");
                                        AssertEqual((1681.5f, 507.25f, 1694.75f), (r.ReadSingle(), r.ReadSingle(), r.ReadSingle()), "stay resp Vector3 bare floats");
                                        AssertEqual((42, true), (r.ReadInt32(), r.ReadBoolean()), "stay resp RequestId echoed + Success=true");
                                    }

                                    byte[] badStayReq = BigWorldModule.Pack((ref MessagePackWriter w) =>
                                    {
                                        w.WriteArrayHeader(7);
                                        BigWorldXRpc.WriteInt(ref w, 100108);
                                        BigWorldXRpc.WriteInt(ref w, 9999999);
                                        BigWorldXRpc.WriteInt(ref w, 9999);
                                        w.Write(true);
                                        BigWorldXRpc.WriteInt(ref w, 2);
                                        w.Write(0f); w.Write(0f); w.Write(0f);
                                        BigWorldXRpc.WriteInt(ref w, 43);
                                    });
                                    AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                        "RpcChangeCharStayStateRequest", badStayReq, (byte)1, 100108, (byte)15 }).Code,
                                        "unknown RpcChangeCharStayStateRequest still echoes Response with Success=false");
                                    byte[] badStayRespPayload = (byte[])client.XRpcPushes("XRpcCommon").Single(x => (string)x[0]! == "RpcChangeCharStayStateResponse")[1]!;
                                    {
                                        MessagePackReader r = new(badStayRespPayload);
                                        AssertEqual(6, r.ReadArrayHeader(), "bad stay resp 6 keys");
                                        AssertEqual((100108, -1, 2), (r.ReadInt32(), r.ReadInt32(), r.ReadInt32()), "bad stay resp Pos=-1");
                                        _ = r.ReadSingle(); _ = r.ReadSingle(); _ = r.ReadSingle();
                                        AssertEqual((43, false), (r.ReadInt32(), r.ReadBoolean()), "bad stay resp RequestId echoed + Success=false");
                                    }

                                    byte[] switchReq = BigWorldModule.Pack((ref MessagePackWriter w) =>
                                    {
                                        w.WriteArrayHeader(23);
                                        BigWorldXRpc.WriteInt(ref w, 100108);
                                        BigWorldXRpc.WriteInt(ref w, 77); // ContextId
                                        BigWorldXRpc.WriteInt(ref w, 58); // SwitchNpc1
                                        BigWorldXRpc.WriteInt(ref w, 2011001);
                                        BigWorldXRpc.WriteInt(ref w, 7000);
                                        w.Write(false);
                                        BigWorldXRpc.WriteInt(ref w, 1441003);
                                        BigWorldXRpc.WriteInt(ref w, 7013);
                                        w.Write(true);
                                        BigWorldXRpc.WriteInt(ref w, 1); // OutState=Stay
                                        w.Write(1690.0f); w.Write(507.5f); w.Write(1700.25f); // Vector3 bare 3 floats
                                        w.Write(0.1f); // CamBlendTime
                                        for (int k = 12; k < 23; k++) w.Write(0);
                                    });
                                    AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                        "RpcSwitchCharRequest", switchReq, (byte)1, 100108, (byte)15 }).Code,
                                        "RpcSwitchCharRequest accepted");
                                    byte[] switchRespPayload = (byte[])client.XRpcPushes("XRpcCommon").Single(x => (string)x[0]! == "RpcSwitchCharResponse")[1]!;
                                    {
                                        MessagePackReader r = new(switchRespPayload);
                                        AssertEqual(9, r.ReadArrayHeader(), "RpcSwitchCharResponse 9 keys");
                                        AssertEqual((100108, 77, 58, 1, 0, 1),
                                            (r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32()),
                                            "switch resp LevelId/ContextId/KeyId/OutPos/InPos/OutState");
                                        AssertEqual((1690.0f, 507.5f, 1700.25f, 0.1f, true),
                                            (r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadBoolean()),
                                            "switch resp Vector3 bare floats + CamBlendTime + Success=true");
                                    }
                                    AssertEqual(0, BigWorldBtRuntime.GetMainlineCurNpcPos(harness.Session), "RpcSwitchCharRequest updates Mainline CurNpcPos to Chaos (0)");
                                    AssertEqual((true, 1690.0, 1700.25),
                                        (BigWorldActors.TryGetPlayerPosition(harness.Session, 100108, out var swPos), swPos.X, swPos.Z),
                                        "RpcSwitchCharRequest updates live PlayerPosition");

                                    // Stale levelId rejected by both RpcChangeCharStayStateRequest and RpcSwitchCharRequest.
                                    byte[] staleStayReq = BigWorldModule.Pack((ref MessagePackWriter w) =>
                                    {
                                        w.WriteArrayHeader(7);
                                        BigWorldXRpc.WriteInt(ref w, 999999);
                                        BigWorldXRpc.WriteInt(ref w, 1441003);
                                        BigWorldXRpc.WriteInt(ref w, 7013);
                                        w.Write(true);
                                        BigWorldXRpc.WriteInt(ref w, 1);
                                        w.Write(0f); w.Write(0f); w.Write(0f);
                                        BigWorldXRpc.WriteInt(ref w, 44);
                                    });
                                    AssertEqual(true, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                        "RpcChangeCharStayStateRequest", staleStayReq, (byte)1, 100108, (byte)15 }).Code != 0,
                                        "stale levelId rejected on RpcChangeCharStayStateRequest");
                                    byte[] staleSwitchReq = BigWorldModule.Pack((ref MessagePackWriter w) =>
                                    {
                                        w.WriteArrayHeader(12);
                                        BigWorldXRpc.WriteInt(ref w, 999999);
                                        BigWorldXRpc.WriteInt(ref w, 78);
                                        BigWorldXRpc.WriteInt(ref w, 58);
                                        BigWorldXRpc.WriteInt(ref w, 2011001);
                                        BigWorldXRpc.WriteInt(ref w, 7000);
                                        w.Write(false);
                                        BigWorldXRpc.WriteInt(ref w, 1441003);
                                        BigWorldXRpc.WriteInt(ref w, 7013);
                                        w.Write(true);
                                        BigWorldXRpc.WriteInt(ref w, 1);
                                        w.Write(0f); w.Write(0f); w.Write(0f);
                                        w.Write(0.1f);
                                    });
                                    AssertEqual(true, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                        "RpcSwitchCharRequest", staleSwitchReq, (byte)1, 100108, (byte)15 }).Code != 0,
                                        "stale levelId rejected on RpcSwitchCharRequest");

                                    // Commandant Tactical Uniform (Outfit 2, suit 29990001) expands suit subparts and resolves FashionId 9999103/9999203 (never headless).
                                    BigWorldPlayerState suitState = new()
                                    {
                                        CommanderGender = 1,
                                        CurCommanderOutfitType = 2,
                                        CommanderFashionOutfits = new() { [2] = [new BigWorldCommanderPartState { TypeId = 99, PartId = 29990001 }] }
                                    };
                                    var maleSuit = BigWorldCharacterModule.ResolveCommandantAppearance(suitState, 9999102);
                                    AssertEqual((9999103, 0, "29002101,29003101,29004101"),
                                        (maleSuit.FashionId, maleSuit.FashionColorId, string.Join(",", maleSuit.PartList.Select(p => p.PartId))),
                                        "Tactical Uniform male resolves 9999103 + face/hair/armband");
                                    suitState.CommanderGender = 2;
                                    var femaleSuit = BigWorldCharacterModule.ResolveCommandantAppearance(suitState, 9999202);
                                    AssertEqual((9999203, 0, "29002101,29003101,29004101"),
                                        (femaleSuit.FashionId, femaleSuit.FashionColorId, string.Join(",", femaleSuit.PartList.Select(p => p.PartId))),
                                        "Tactical Uniform female resolves 9999203 + face/hair/armband");
                                    suitState.CommanderGender = 1;
                                    suitState.CommanderFashionOutfits[2].Add(new BigWorldCommanderPartState { TypeId = 4, PartId = 29004002 });
                                    suitState.CommanderFashionOutfits[2].Add(new BigWorldCommanderPartState { TypeId = 2, PartId = 29002001 }); // IncompatibleType ignored
                                    var suitOverride = BigWorldCharacterModule.ResolveCommandantAppearance(suitState, 9999102);
                                    AssertEqual((9999103, "29002101,29003101,29004002"),
                                        (suitOverride.FashionId, string.Join(",", suitOverride.PartList.Select(p => p.PartId))),
                                        "Tactical Uniform respects compatible Type 4 override and ignores IncompatibleType 2");

                                    BigWorldTrialTeam.Remove(harness.Session, 100108);
                                    DrainRawCommon108();
                                }
                                finally
                                {
                                    BigWorldLevelActions.Schedule = prevSchedule108;
                                }
                            }
                            if (lvl == 100105)
                            {
                                // 45-18 vinyl player 130000013: StateEnterActions / StateExitActions load & unload SpaceAudio tracks 140000003, 140000018, 140000017.
                                BigWorldActors.LoadSceneObjects(harness.Session, 100105, [130000013]);
                                var ctx105 = new BtObjectiveActionContext(1, 10010501, 0, 1, 2, 100105);
                                // Transition 1 -> 4: EnterActions[4] loads track 140000003.
                                BigWorldActionHandlers.Table[19018](new ActionEnv(harness.Session, 19018,
                                    Newtonsoft.Json.Linq.JObject.Parse("{\"PlaceId\":130000013,\"State\":4}"), ctx105, 100105));
                                AssertEqual(true, BigWorldActors.TryGetUuid(harness.Session, 100105, BigWorldActors.SceneObjectType, 140000003, out _),
                                    "100105 vinyl 130000013 1->4 EnterActions loads SpaceAudio track 140000003");
                                // Transition 4 -> 7: ExitActions[4] unloads 140000003, EnterActions[7] loads 140000018.
                                BigWorldActionHandlers.Table[19018](new ActionEnv(harness.Session, 19018,
                                    Newtonsoft.Json.Linq.JObject.Parse("{\"PlaceId\":130000013,\"State\":7}"), ctx105, 100105));
                                AssertEqual((false, true),
                                    (BigWorldActors.TryGetUuid(harness.Session, 100105, BigWorldActors.SceneObjectType, 140000003, out _),
                                     BigWorldActors.TryGetUuid(harness.Session, 100105, BigWorldActors.SceneObjectType, 140000018, out _)),
                                    "100105 vinyl 130000013 4->7 ExitActions unloads 140000003 and EnterActions loads 140000018");
                                // Transition 7 -> 6 -> 8 (Option 5/6): EnterActions[6] unloads 140000018, EnterActions[8] loads 140000017; 8 -> 8 is a no-op.
                                BigWorldActionHandlers.Table[19018](new ActionEnv(harness.Session, 19018,
                                    Newtonsoft.Json.Linq.JObject.Parse("{\"PlaceId\":130000013,\"State\":6}"), ctx105, 100105));
                                AssertEqual(false, BigWorldActors.TryGetUuid(harness.Session, 100105, BigWorldActors.SceneObjectType, 140000018, out _),
                                    "100105 vinyl 130000013 7->6 EnterActions unloads 140000018");
                                BigWorldActionHandlers.Table[19018](new ActionEnv(harness.Session, 19018,
                                    Newtonsoft.Json.Linq.JObject.Parse("{\"PlaceId\":130000013,\"State\":8}"), ctx105, 100105));
                                AssertEqual(true, BigWorldActors.TryGetUuid(harness.Session, 100105, BigWorldActors.SceneObjectType, 140000017, out _),
                                    "100105 vinyl 130000013 6->8 EnterActions loads SpaceAudio track 140000017");
                                BigWorldActionHandlers.Table[19018](new ActionEnv(harness.Session, 19018,
                                    Newtonsoft.Json.Linq.JObject.Parse("{\"PlaceId\":130000013,\"State\":8}"), ctx105, 100105));
                                // Drain the 14 direct pushes (Load 130000013: 2, 1->4: 3, 4->7: 4, 7->6: 2, 6->8: 3, 8->8: 0).
                                int csRpcCount = 0;
                                for (int p = 0; p < 14; p++)
                                {
                                    Packet.Push push = MessagePackSerializer.Deserialize<Packet.Push>(harness.ReadPacket($"100105 vinyl push {p}").Content);
                                    if (push.Name == "XRpcComponentAction"
                                        && (string)MessagePackSerializer.Deserialize<object?[]>(push.Content)[0]! == "RpcSetSceneObjectSetCustomState")
                                        csRpcCount++;
                                }
                                AssertEqual(4, csRpcCount, "100105 vinyl 130000013 emitted exactly 4 RpcSetSceneObjectSetCustomState pushes (8->8 no-op)");

                                // 100105 ConditionActionComp (140000005): replicates XSceneObjectConditionActionComponent and runs ActionGroupList[0/1] on RPC.
                                object?[][] caComps = MessagePackSerializer.Deserialize<object?[]>(
                                    (byte[])MessagePackSerializer.Deserialize<object?[]>(
                                        BigWorldModule.BuildSceneObjectReplicate(player, 100105, BigWorldModule.SceneObjectsOf(100105)[140000005], 0x26F, 15, 1))[7]!).Cast<object?[]>().ToArray();
                                AssertEqual((true, true),
                                    (caComps.Any(c => (string)c[1]! == "XSceneObjectConditionActionComponent"),
                                     caComps.Any(c => (string)c[1]! == "XSceneObjectCustomStateComponent")),
                                    "100105: SceneObject 140000005 replicates XSceneObjectConditionActionComponent + XSceneObjectCustomStateComponent");
                                BigWorldActors.LoadSceneObjects(harness.Session, 100105, [140000005]);
                                AssertEqual(true, BigWorldActors.TryGetUuid(harness.Session, 100105, BigWorldActors.SceneObjectType, 140000005, out int caUuid),
                                    "100105: 140000005 live");
                                BigWorldActionHandlers.Table[19018](new ActionEnv(harness.Session, 19018,
                                    Newtonsoft.Json.Linq.JObject.Parse("{\"PlaceId\":140000005,\"State\":2}"), ctx105, 100105));
                                // Drain SetCustomState 1->2 (140000005 is already live on enter so LoadSceneObjects is a no-op).
                                harness.ReadPacket("100105 140000005 setup push");
                                AssertEqual(0, client.Call<XRpcComponentActionResponse>("XRpcComponentAction", new object[] {
                                    "RpcSceneObjectConditionActionExecuteRequest", BigWorldXRpc.Args(0), (byte)1, 100105, (byte)15, caUuid }).Code,
                                    "100105: RpcSceneObjectConditionActionExecuteRequest group 0 succeeds");
                                AssertEqual(3, BigWorldActionHandlers.SceneObjectCustomState(harness.Session, 100105, 140000005),
                                    "100105: ConditionAction group 0 sets 140000005 custom state to 3");
                                client.XRpcPushes("XRpcComponentAction");
                                AssertEqual(0, client.Call<XRpcComponentActionResponse>("XRpcComponentAction", new object[] {
                                    "RpcSceneObjectConditionActionExecuteRequest", BigWorldXRpc.Args(1), (byte)1, 100105, (byte)15, caUuid }).Code,
                                    "100105: RpcSceneObjectConditionActionExecuteRequest group 1 succeeds");
                                AssertEqual(2, BigWorldActionHandlers.SceneObjectCustomState(harness.Session, 100105, 140000005),
                                    "100105: ConditionAction group 1 sets 140000005 custom state back to 2");
                                client.XRpcPushes("XRpcComponentAction");
                            }
                            if (lvl == 207000)
                            {
                                // Training Field (10450301 / 207000 / skygarden_scene00001exb / ConfigGroup_20700001):
                                // Kuroro NPC 140000008 (101037) + switch SO 140000019 (InitialCustomState=1, Interactable=1, SpaceAudio=0) must load,
                                // Quest 20700001 finishes its entry init node without RpcQuestUpdate(QuestFinished) popup, and Option 1/2 + Trigger cycle dummies.
                                AssertEqual((true, true, false, false),
                                    (BigWorldActors.TryGetUuid(harness.Session, 207000, BigWorldActors.NpcType, 140000008, out _),
                                     BigWorldActors.TryGetUuid(harness.Session, 207000, BigWorldActors.SceneObjectType, 140000019, out int switchUuid),
                                     BigWorldActors.TryGetUuid(harness.Session, 207000, BigWorldActors.SceneObjectType, 140000008, out _),
                                     BigWorldActors.TryGetUuid(harness.Session, 207000, BigWorldActors.SceneObjectType, 140000009, out _)),
                                    "207000: Kuroro NPC 140000008 and switch SO 140000019 initially loaded; MobSpawners 140000008/140000009 deferred");
                                AssertEqual((1, 0, 1),
                                    (BigWorldModule.SceneObjectsOf(207000)[140000019].Interactable,
                                     BigWorldModule.SceneObjectsOf(207000)[140000019].SpaceAudio,
                                     BigWorldActionHandlers.SceneObjectCustomState(harness.Session, 207000, 140000019)),
                                    "207000: SO 140000019 Interactable=1, SpaceAudio=0, InitialCustomState=1");

                                List<object?[]> DrainClientActionsFor(int targetLvl, List<object?[]> initial, List<int>? spawnedNpcUuids = null)
                                {
                                    List<object?[]> all = [.. initial];
                                    var q = new Queue<object?[]>(initial);
                                    while (q.Count > 0)
                                    {
                                        object?[] ev = q.Dequeue();
                                        if ((string)ev[0]! != "RpcLevelActionClientExecute")
                                            continue;
                                        MessagePackReader mr = new((byte[])ev[1]!);
                                        int mapLen = mr.ReadMapHeader();
                                        int lid = 0, sIdx = 0, eIdx = 0;
                                        string? cName = null;
                                        Dictionary<string, object> cFields = new();
                                        for (int m = 0; m < mapLen; m++)
                                        {
                                            switch (mr.ReadString())
                                            {
                                                case "ActionListId": lid = mr.ReadInt32(); break;
                                                case "StartIndex": sIdx = mr.ReadInt32(); break;
                                                case "EndIndex": eIdx = mr.ReadInt32(); break;
                                                case "LaunchContext":
                                                    cName = mr.ReadString();
                                                    for (int cm = mr.ReadMapHeader(); cm > 0; cm--)
                                                    {
                                                        string fk = mr.ReadString()!;
                                                        cFields[fk] = mr.NextMessagePackType == MessagePackType.Boolean
                                                            ? mr.ReadBoolean()
                                                            : mr.ReadInt32();
                                                    }
                                                    break;
                                                default: mr.Skip(); break;
                                            }
                                        }
                                        byte[] finishArgs = BigWorldModule.Pack((ref MessagePackWriter w) =>
                                        {
                                            w.WriteMapHeader(4);
                                            w.Write("ActionListId"); BigWorldXRpc.WriteInt(ref w, lid);
                                            w.Write("StartIndex"); BigWorldXRpc.WriteInt(ref w, sIdx);
                                            w.Write("EndIndex"); BigWorldXRpc.WriteInt(ref w, eIdx);
                                            w.Write("Context");
                                            w.Write(cName!);
                                            w.WriteMapHeader(cFields.Count);
                                            foreach ((string fk, object fv) in cFields)
                                            {
                                                w.Write(fk);
                                                if (fv is bool b) w.Write(b);
                                                else BigWorldXRpc.WriteInt(ref w, (int)fv);
                                            }
                                        });
                                        AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                            "RpcLevelActionClientExecuteFinish", finishArgs, (byte)1, targetLvl, (byte)15 }).Code,
                                            $"{targetLvl}: finish client action list {lid} [{sIdx}..{eIdx}]");
                                        if (spawnedNpcUuids is not null)
                                        {
                                            foreach (object?[] r in client.XRpcPushes("XRpcActorReplicate"))
                                                if ((string)r[0]! == "XNpc")
                                                    spawnedNpcUuids.Add((int)BwInt(r[5]));
                                        }
                                        else
                                        {
                                            client.XRpcPushes("XRpcActorReplicate");
                                        }
                                        client.XRpcPushes("XRpcComponentAction");
                                        foreach (object?[] ne in client.XRpcPushes("XRpcCommon"))
                                        {
                                            all.Add(ne);
                                            q.Enqueue(ne);
                                        }
                                    }
                                    if (spawnedNpcUuids is not null)
                                    {
                                        foreach (object?[] r in client.XRpcPushes("XRpcActorReplicate"))
                                            if ((string)r[0]! == "XNpc")
                                                spawnedNpcUuids.Add((int)BwInt(r[5]));
                                    }
                                    return all;
                                }

                                // Finish Quest 20700001 N3 client action segment (TeleportPlayer + ResetCamera) and verify no QuestFinished popup is pushed.
                                List<object?[]> q207000Pushes = DrainClientActionsFor(207000, startPushes);
                                AssertEqual((true, true, false),
                                    (q207000Pushes.Any(e => (string)e[0]! == "RpcDestroyBt"),
                                     q207000Pushes.Any(e => (string)e[0]! == "RpcRemoveQuest"),
                                     q207000Pushes.Any(e => (string)e[0]! == "RpcQuestUpdate"
                                         && BwInt(MessagePackSerializer.Deserialize<object?[]>((byte[])e[1]!)[1]) == BigWorldQuestRuntime.QuestFinished)),
                                    "207000: Quest 20700001 cleans up via RpcDestroyBt + RpcRemoveQuest without RpcQuestUpdate(QuestFinished)");
                                client.XRpcPushes("XRpcActorReplicate"); client.XRpcPushes("XRpcComponentAction");

                                // Option 1 (Summon stationary enemies): state 1 -> 2 loads MobSpawner 140000008 and spawns 8510.
                                int playerUuid207000 = BigWorldActors.TeamNpcUuid(harness.Session, 207000, BigWorldBtRuntime.GetMainlineCurNpcPos(harness.Session));
                                AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                    "RpcPlayerInteractRequest", BigWorldXRpc.Args(playerId, 1, playerUuid207000, switchUuid, 140000019, BigWorldActors.SceneObjectType, 207000, 1), (byte)1, 207000, (byte)15 }).Code,
                                    "207000: interact SO 140000019 Option 1 succeeds");
                                List<object?[]> opt1Reps = client.XRpcPushes("XRpcActorReplicate");
                                client.XRpcPushes("XRpcCommon"); client.XRpcPushes("XRpcComponentAction");
                                AssertEqual((2, true, false, true),
                                    (BigWorldActionHandlers.SceneObjectCustomState(harness.Session, 207000, 140000019),
                                     BigWorldActors.TryGetUuid(harness.Session, 207000, BigWorldActors.SceneObjectType, 140000008, out _),
                                     BigWorldActors.TryGetUuid(harness.Session, 207000, BigWorldActors.SceneObjectType, 140000009, out _),
                                     opt1Reps.Any(r => (string)r[0]! == "XNpc"
                                         && BwInt(MessagePackSerializer.Deserialize<object?[]>((byte[])r[1]!)[1]) == 8510)),
                                    "207000: Option 1 sets state 2, loads 140000008, and spawns stationary dummy 8510");

                                // Option 2 (Summon enemies that fight back): state 2 -> 1 -> 3 unloads 140000008, loads 140000009, spawns 85081.
                                AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                    "RpcPlayerInteractRequest", BigWorldXRpc.Args(playerId, 1, playerUuid207000, switchUuid, 140000019, BigWorldActors.SceneObjectType, 207000, 2), (byte)1, 207000, (byte)15 }).Code,
                                    "207000: interact SO 140000019 Option 2 succeeds");
                                List<object?[]> opt2Reps = client.XRpcPushes("XRpcActorReplicate");
                                client.XRpcPushes("XRpcCommon"); client.XRpcPushes("XRpcComponentAction");
                                AssertEqual((3, false, true, true),
                                    (BigWorldActionHandlers.SceneObjectCustomState(harness.Session, 207000, 140000019),
                                     BigWorldActors.TryGetUuid(harness.Session, 207000, BigWorldActors.SceneObjectType, 140000008, out _),
                                     BigWorldActors.TryGetUuid(harness.Session, 207000, BigWorldActors.SceneObjectType, 140000009, out _),
                                     opt2Reps.Any(r => (string)r[0]! == "XNpc"
                                         && BwInt(MessagePackSerializer.Deserialize<object?[]>((byte[])r[1]!)[1]) == 85081)),
                                    "207000: Option 2 sets state 3, unloads 140000008, loads 140000009, and spawns mobile enemy 85081");

                                // Entering SO 140000019 Trigger 1 (TouchType 2, Enter): state 3 -> 4 -> 1 unloads 140000009 and clears active dummy.
                                AssertEqual(0, client.Call<XRpcComponentActionResponse>("XRpcComponentAction", new object[] {
                                    "RpcTriggerInteractNotify", BigWorldXRpc.Args(2, playerUuid207000, 1, 1, 1), (byte)1, 207000, (byte)15, switchUuid }).Code,
                                    "207000: SO 140000019 trigger enter succeeds");
                                client.XRpcPushes("XRpcCommon"); client.XRpcPushes("XRpcComponentAction");
                                AssertEqual((1, false, false),
                                    (BigWorldActionHandlers.SceneObjectCustomState(harness.Session, 207000, 140000019),
                                     BigWorldActors.TryGetUuid(harness.Session, 207000, BigWorldActors.SceneObjectType, 140000008, out _),
                                     BigWorldActors.TryGetUuid(harness.Session, 207000, BigWorldActors.SceneObjectType, 140000009, out _)),
                                    "207000: SO 140000019 trigger enter resets state to 1 and unloads active dummy spawner");
                            }
                            if (lvl == 207001)
                            {
                                // Challenge Mode Stage 1 (10450201 / Level 207001 / Quest 20700101):
                                // Verify CastSkill statistic (技能释放次数), RpcBtSyncVars, 6007 SettleParams.ObjectiveIds=[10],
                                // replay after 50020001 is complete (Parallel N6 must NOT abort when N8 fails via plcg), and foptd player death!
                                Action<TimeSpan, Action> prevSchedule207001 = BigWorldLevelActions.Schedule;
                                BigWorldLevelActions.Schedule = (_, cb) => cb();
                                try
                                {
                                    BigWorldMainlineData d207001 = BigWorldMainlineData.LoadOrCreate(playerId);
                                    d207001.ActiveStageId = 10450201;
                                    d207001.Stages.Remove(10450201);
                                    d207001.Save();

                                    // Re-enter 207001 cleanly with uncompleted 50020001 so N7/N10 are active.
                                    while (harness.TryReadAvailablePacket("207001 pre-drain", out _)) { }
                                    AssertEqual(0, client.Call<BigWorldEnterWorldResponse>("BigWorldEnterWorldRequest",
                                        new BigWorldEnterWorldRequest { WorldId = 500, LevelId = 207001, UniverseType = 2 }).Code, "207001 fresh enter");
                                    client.XRpcPushes("XRpcCommon");
                                    AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                        "RpcPlayerEnterLevelComplete", BigWorldXRpc.Args(), (byte)1, 207001, (byte)15 }).Code, "207001 enter complete");

                                    List<int> spawnedMobs207001 = [];
                                    void Drain207001(List<object?[]> initial)
                                    {
                                        var q = new Queue<object?[]>(initial);
                                        while (q.Count > 0)
                                        {
                                            object?[] ev = q.Dequeue();
                                            if ((string)ev[0]! != "RpcLevelActionClientExecute")
                                                continue;
                                            MessagePackReader mr = new((byte[])ev[1]!);
                                            int mapLen = mr.ReadMapHeader();
                                            int lid = 0, sIdx = 0, eIdx = 0;
                                            string? cName = null;
                                            Dictionary<string, object> cFields = new();
                                            for (int m = 0; m < mapLen; m++)
                                            {
                                                switch (mr.ReadString())
                                                {
                                                    case "ActionListId": lid = mr.ReadInt32(); break;
                                                    case "StartIndex": sIdx = mr.ReadInt32(); break;
                                                    case "EndIndex": eIdx = mr.ReadInt32(); break;
                                                    case "LaunchContext":
                                                        cName = mr.ReadString();
                                                        for (int cm = mr.ReadMapHeader(); cm > 0; cm--)
                                                        {
                                                            string fk = mr.ReadString()!;
                                                            cFields[fk] = mr.NextMessagePackType == MessagePackType.Boolean ? mr.ReadBoolean() : mr.ReadInt32();
                                                        }
                                                        break;
                                                    default: mr.Skip(); break;
                                                }
                                            }
                                            byte[] finishArgs = BigWorldModule.Pack((ref MessagePackWriter w) =>
                                            {
                                                w.WriteMapHeader(4);
                                                w.Write("ActionListId"); BigWorldXRpc.WriteInt(ref w, lid);
                                                w.Write("StartIndex"); BigWorldXRpc.WriteInt(ref w, sIdx);
                                                w.Write("EndIndex"); BigWorldXRpc.WriteInt(ref w, eIdx);
                                                w.Write("Context"); w.Write(cName!);
                                                w.WriteMapHeader(cFields.Count);
                                                foreach ((string fk, object fv) in cFields)
                                                {
                                                    w.Write(fk);
                                                    if (fv is bool b) w.Write(b);
                                                    else BigWorldXRpc.WriteInt(ref w, (int)fv);
                                                }
                                            });
                                            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                                "RpcLevelActionClientExecuteFinish", finishArgs, (byte)1, 207001, (byte)15 }).Code,
                                                "207001 client action finish");
                                            foreach (object?[] r in client.XRpcPushes("XRpcActorReplicate"))
                                                if ((string)r[0]! == "XNpc")
                                                    spawnedMobs207001.Add((int)BwInt(r[5]));
                                            client.XRpcPushes("XRpcComponentAction");
                                            foreach (object?[] ne in client.XRpcPushes("XRpcCommon"))
                                                q.Enqueue(ne);
                                        }
                                        foreach (object?[] r in client.XRpcPushes("XRpcActorReplicate"))
                                            if ((string)r[0]! == "XNpc")
                                                spawnedMobs207001.Add((int)BwInt(r[5]));
                                    }

                                    Drain207001(client.XRpcPushes("XRpcCommon"));
                                    AssertEqual((true, true),
                                        (BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 20700101, [10]),
                                         spawnedMobs207001.Count > 0),
                                        "207001: N10 (CastSkill x5) in progress and MobSpawner 1500008 Wave 1 spawned");

                                    // Cast Red Orb SkillAction 7000008 x5 -> RpcBtSyncVars pushed each time, N10 completes on 5th cast.
                                    int playerUuid207001 = BigWorldActors.TeamNpcUuid(harness.Session, 207001, BigWorldBtRuntime.GetMainlineCurNpcPos(harness.Session));
                                    int syncVarPushes = 0;
                                    for (int c = 1; c <= 5; c++)
                                    {
                                        AssertEqual(0, client.Call<XRpcComponentActionResponse>("XRpcComponentAction", new object[] {
                                            "XRpcSkillActionCastSkillAction", BigWorldXRpc.Args(7000008, 0, -1, 0f, 0f, 0, 1f, 1f, null), (byte)1, 207001, (byte)15, playerUuid207001 }).Code,
                                            $"207001: cast Red Orb 7000008 #{c}");
                                        List<object?[]> castCommon = client.XRpcPushes("XRpcCommon");
                                        if (castCommon.Any(e => (string)e[0]! == "RpcBtSyncVars"))
                                            syncVarPushes++;
                                    }
                                    AssertEqual((5, false),
                                        (syncVarPushes, BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 20700101, [10])),
                                        "207001: 5 Red Orb casts emit 5 RpcBtSyncVars pushes and complete N10");

                                    // Kill all waves of MobSpawner 1500008 -> N4 finishes -> N5 runs 6007 (SettleType=1, ObjectiveIds=[10]).
                                    int guard207001 = 0;
                                    while (spawnedMobs207001.Count > 0 && guard207001++ < 32)
                                    {
                                        int mobUuid = spawnedMobs207001[0];
                                        spawnedMobs207001.RemoveAt(0);
                                        AssertEqual(0, client.Call<XRpcActorActionResponse>("XRpcActorAction", new object[] {
                                            "XRpcNpcDieRequest", BigWorldXRpc.Args(mobUuid, 0, 0), (byte)1, 207001, (byte)15, 0 }).Code,
                                            $"207001: kill mob {mobUuid}");
                                        Drain207001(client.XRpcPushes("XRpcCommon"));
                                    }
                                    while (harness.TryReadAvailablePacket("207001 settle drain", out _)) { }
                                    BigWorldMainlineStageRecord? s201 = BigWorldMainlineData.LoadOrCreate(playerId).Stages.GetValueOrDefault(10450201);
                                    AssertEqual((true, true, true),
                                        (s201?.Passed ?? false,
                                         s201?.CompletedChallengeTaskIds.TryGetValue(20700101, out var obj201) == true && obj201.Contains(10),
                                         s201?.ClaimedChallengeRewardIndices.Contains(0) ?? false),
                                        "207001: 6007 SettleParams.ObjectiveIds=[10] persists challenge task completion and claims reward");

                                    // Replay 207001 now that 50020001 is TRUE: N7 fails via plcg -> N8 fails, Parallel N6 MUST keep N9/MobSpawner running!
                                    spawnedMobs207001.Clear();
                                    AssertEqual(0, client.Call<BigWorldEnterWorldResponse>("BigWorldEnterWorldRequest",
                                        new BigWorldEnterWorldRequest { WorldId = 500, LevelId = 207001, UniverseType = 2 }).Code, "207001 replay enter");
                                    client.XRpcPushes("XRpcCommon");
                                    AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                        "RpcPlayerEnterLevelComplete", BigWorldXRpc.Args(), (byte)1, 207001, (byte)15 }).Code, "207001 replay enter complete");
                                    Drain207001(client.XRpcPushes("XRpcCommon"));
                                    AssertEqual((false, true, true),
                                        (BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 20700101, [10]),
                                         BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 20700101, [4]),
                                         spawnedMobs207001.Count > 0),
                                        "207001 replay: plcg skips N10 without aborting Parallel N6; N4 & MobSpawner 1500008 run normally");

                                    // Player team death (XRpcNpcDieRequest on player UUID) triggers foptd HashFail N12 -> 6007 IsWin=false!
                                    int replayPlayerUuid = BigWorldActors.TeamNpcUuid(harness.Session, 207001, BigWorldBtRuntime.GetMainlineCurNpcPos(harness.Session));
                                    AssertEqual(0, client.Call<XRpcActorActionResponse>("XRpcActorAction", new object[] {
                                        "XRpcNpcDieRequest", BigWorldXRpc.Args(replayPlayerUuid, 0, 0), (byte)1, 207001, (byte)15, 0 }).Code,
                                        "207001 replay: player death XRpcNpcDieRequest succeeds");
                                    NotifyBigWorldMainlineHardModeStageFinish defeatPush207001 = client.Pushed<NotifyBigWorldMainlineHardModeStageFinish>(
                                        nameof(NotifyBigWorldMainlineHardModeStageFinish));
                                    AssertEqual((10450201, false), (defeatPush207001.StageId, defeatPush207001.IsWin),
                                        "207001 replay: foptd HashFail pushes NotifyBigWorldMainlineHardModeStageFinish(IsWin=false)");
                                    while (harness.TryReadAvailablePacket("207001 defeat drain", out _)) { }
                                }
                                finally
                                {
                                    BigWorldLevelActions.Schedule = prevSchedule207001;
                                }
                            }
                            if (lvl == 207005)
                            {
                                // Challenge Mode Stage 5 (10450205 / Level 207005 / Quest 20700501):
                                // Negative CheckIntVar N7 (受击次数 < 6, in=true, intu=true): stays running under 6 hits (earns challenge reward),
                                // trips on 6th hit (does NOT earn challenge reward).
                                Action<TimeSpan, Action> prevSchedule207005 = BigWorldLevelActions.Schedule;
                                BigWorldLevelActions.Schedule = (_, cb) => cb();
                                try
                                {
                                    void Run207005(int hitCount, bool expectChallengeTaskCompleted, string label)
                                    {
                                        BigWorldMainlineData d207005 = BigWorldMainlineData.LoadOrCreate(playerId);
                                        d207005.ActiveStageId = 10450205;
                                        d207005.Stages.Remove(10450205);
                                        d207005.Save();

                                        while (harness.TryReadAvailablePacket($"207005 {label} pre-drain", out _)) { }
                                        AssertEqual(0, client.Call<BigWorldEnterWorldResponse>("BigWorldEnterWorldRequest",
                                            new BigWorldEnterWorldRequest { WorldId = 500, LevelId = 207005, UniverseType = 2 }).Code, $"207005 {label} enter");
                                        client.XRpcPushes("XRpcCommon");
                                        AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                            "RpcPlayerEnterLevelComplete", BigWorldXRpc.Args(), (byte)1, 207005, (byte)15 }).Code, $"207005 {label} enter complete");

                                        List<int> mobs = [];
                                        void Drain207005(List<object?[]> initial)
                                        {
                                            var q = new Queue<object?[]>(initial);
                                            while (q.Count > 0)
                                            {
                                                object?[] ev = q.Dequeue();
                                                if ((string)ev[0]! != "RpcLevelActionClientExecute")
                                                    continue;
                                                MessagePackReader mr = new((byte[])ev[1]!);
                                                int mapLen = mr.ReadMapHeader();
                                                int lid = 0, sIdx = 0, eIdx = 0;
                                                string? cName = null;
                                                Dictionary<string, object> cFields = new();
                                                for (int m = 0; m < mapLen; m++)
                                                {
                                                    switch (mr.ReadString())
                                                    {
                                                        case "ActionListId": lid = mr.ReadInt32(); break;
                                                        case "StartIndex": sIdx = mr.ReadInt32(); break;
                                                        case "EndIndex": eIdx = mr.ReadInt32(); break;
                                                        case "LaunchContext":
                                                            cName = mr.ReadString();
                                                            for (int cm = mr.ReadMapHeader(); cm > 0; cm--)
                                                            {
                                                                string fk = mr.ReadString()!;
                                                                cFields[fk] = mr.NextMessagePackType == MessagePackType.Boolean ? mr.ReadBoolean() : mr.ReadInt32();
                                                            }
                                                            break;
                                                        default: mr.Skip(); break;
                                                    }
                                                }
                                                byte[] finishArgs = BigWorldModule.Pack((ref MessagePackWriter w) =>
                                                {
                                                    w.WriteMapHeader(4);
                                                    w.Write("ActionListId"); BigWorldXRpc.WriteInt(ref w, lid);
                                                    w.Write("StartIndex"); BigWorldXRpc.WriteInt(ref w, sIdx);
                                                    w.Write("EndIndex"); BigWorldXRpc.WriteInt(ref w, eIdx);
                                                    w.Write("Context"); w.Write(cName!);
                                                    w.WriteMapHeader(cFields.Count);
                                                    foreach ((string fk, object fv) in cFields)
                                                    {
                                                        w.Write(fk);
                                                        if (fv is bool b) w.Write(b);
                                                        else BigWorldXRpc.WriteInt(ref w, (int)fv);
                                                    }
                                                });
                                                AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                                    "RpcLevelActionClientExecuteFinish", finishArgs, (byte)1, 207005, (byte)15 }).Code,
                                                    $"207005 {label} client action finish");
                                                foreach (object?[] r in client.XRpcPushes("XRpcActorReplicate"))
                                                    if ((string)r[0]! == "XNpc")
                                                        mobs.Add((int)BwInt(r[5]));
                                                client.XRpcPushes("XRpcComponentAction");
                                                foreach (object?[] ne in client.XRpcPushes("XRpcCommon"))
                                                    q.Enqueue(ne);
                                            }
                                            foreach (object?[] r in client.XRpcPushes("XRpcActorReplicate"))
                                                if ((string)r[0]! == "XNpc")
                                                    mobs.Add((int)BwInt(r[5]));
                                        }

                                        Drain207005(client.XRpcPushes("XRpcCommon"));
                                        AssertEqual((true, true),
                                            (BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 20700501, [7]),
                                             mobs.Count > 0),
                                            $"207005 {label}: negative N7 (受击次数 < 6) starts InProgress (does NOT complete at 0)");

                                        int pUuid = BigWorldActors.TeamNpcUuid(harness.Session, 207005, BigWorldBtRuntime.GetMainlineCurNpcPos(harness.Session));
                                        int attackerUuid = mobs[0];
                                        // Non-skill damage (SkillActionId=0) and self/team damage must NOT increment 受击次数 (HitBySkill).
                                        AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                            "RpcDamageNotify",
                                            BigWorldXRpc.Args(207005, attackerUuid, pUuid, 0, 50, 1, 0, 0, 50, false, 0),
                                            (byte)1, 207005, (byte)15 }).Code, $"207005 {label}: non-skill tick ignored");
                                        AssertEqual(false, client.XRpcPushes("XRpcCommon").Any(e => (string)e[0]! == "RpcBtSyncVars"),
                                            $"207005 {label}: non-skill damage does not push RpcBtSyncVars");
                                        for (int h = 1; h <= hitCount; h++)
                                        {
                                            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                                                "RpcDamageNotify",
                                                BigWorldXRpc.Args(207005, attackerUuid, pUuid, 0, 100, 1, 0, 0, 100, false, 8502001),
                                                (byte)1, 207005, (byte)15 }).Code,
                                                $"207005 {label}: hit #{h}");
                                            client.XRpcPushes("XRpcCommon");
                                        }
                                        AssertEqual(expectChallengeTaskCompleted,
                                            BigWorldBtRuntime.IsAnyObjectiveInProgress(harness.Session, 20700501, [7]),
                                            $"207005 {label}: N7 InProgress={expectChallengeTaskCompleted} after {hitCount} hits");

                                        int guard = 0;
                                        while (mobs.Count > 0 && guard++ < 32)
                                        {
                                            int mobUuid = mobs[0];
                                            mobs.RemoveAt(0);
                                            AssertEqual(0, client.Call<XRpcActorActionResponse>("XRpcActorAction", new object[] {
                                                "XRpcNpcDieRequest", BigWorldXRpc.Args(mobUuid, 0, 0), (byte)1, 207005, (byte)15, 0 }).Code,
                                                $"207005 {label}: kill mob {mobUuid}");
                                            Drain207005(client.XRpcPushes("XRpcCommon"));
                                        }
                                        while (harness.TryReadAvailablePacket($"207005 {label} settle drain", out _)) { }
                                        BigWorldMainlineStageRecord? s205 = BigWorldMainlineData.LoadOrCreate(playerId).Stages.GetValueOrDefault(10450205);
                                        AssertEqual((true, expectChallengeTaskCompleted),
                                            (s205?.Passed ?? false,
                                             s205?.CompletedChallengeTaskIds.TryGetValue(20700501, out var obj205) == true && obj205.Contains(7)),
                                            $"207005 {label}: Passed=true, ChallengeTaskCompleted={expectChallengeTaskCompleted}");
                                    }

                                    Run207005(hitCount: 6, expectChallengeTaskCompleted: false, "6-hits-fail-bonus");
                                    Run207005(hitCount: 2, expectChallengeTaskCompleted: true, "2-hits-pass-bonus");
                                }
                                finally
                                {
                                    BigWorldLevelActions.Schedule = prevSchedule207005;
                                }
                            }
                        }
                    }

                    // Chapter 45 final story stages 45-30 (10450130) & 45-31 (10450131) clear via BigWorldEnterStoryRequest,
                    // push NotifyBigWorldStageData(Passed=true) + story task sync, and Chapter 1145 Challenge Mode 10450201 enters cleanly.
                    foreach (int finalStoryStageId in new[] { 10450130, 10450131 })
                    {
                        BigWorldEnterStoryResponse finalStoryRes = client.Call<BigWorldEnterStoryResponse>("BigWorldEnterStoryRequest",
                            new BigWorldEnterStoryRequest { StageId = finalStoryStageId });
                        AssertEqual(0, finalStoryRes.Code, $"story stage {finalStoryStageId} clears");
                        NotifyBigWorldStageData finalPush = client.Pushed<NotifyBigWorldStageData>(nameof(NotifyBigWorldStageData));
                        AssertEqual((finalStoryStageId, true), (finalPush.StageList[0].StageId, finalPush.StageList[0].Passed),
                            $"story stage {finalStoryStageId} NotifyBigWorldStageData Passed=true");
                        while (harness.TryReadAvailablePacket("drain story pushes", out _)) { }
                    }
                    BigWorldEnterStageResponse challengeEnter = client.Call<BigWorldEnterStageResponse>("BigWorldEnterStageRequest",
                        new BigWorldEnterStageRequest { ChapterId = 1145, StageId = 10450201 });
                    AssertEqual(0, challengeEnter.Code, "Challenge Mode 1145 stage 10450201 enters cleanly");
                    while (harness.TryReadAvailablePacket("drain challenge enter pushes", out _)) { }
                }
                // SkyGarden LastPosition and CurNpcPos stay completely untouched by Mainline entry.
                AssertEqual((543.5, 170.2, 1176.58, 1),
                    (player.BigWorldState.LastPosition!.X, player.BigWorldState.LastPosition.Y, player.BigWorldState.LastPosition.Z, player.BigWorldState.CurNpcPos),
                    "SkyGarden LastPosition and CurNpcPos preserved across Mainline online entry");

                ValidateChaosAffectionStory();
            }
            finally
            {
                Environment.SetEnvironmentVariable("ASCNET_BIGWORLD_ENGINE", originalEngine);
                BigWorldMainlineData.collection.DeleteOne(cleanupFilter);
                CommanderData.DeleteForPlayerId(playerId);
            }

            Console.WriteLine("BigWorld Mainline validation passed.");
        }

        // Chaos (1441003) Affection Story ("Dream Ferrier's Wish", BigWorldStage 13021701..13021706,
        // instance stage 13021705 -> World 500 Levels 1101/1102, and Type 94 tasks 99054 & 99055).
        private static void ValidateChaosAffectionStory()
        {
            var bwStages = TableReaderV2.Parse<AscNet.Table.V2.share.bigworld.fuben.StageTable>().ToDictionary(r => r.StageId);
            var bwStageLevels = TableReaderV2.Parse<AscNet.Table.V2.share.statussyncfight.level.BigWorldStageLevelTable>().ToDictionary(r => r.StageId);
            var teamPresets = TableReaderV2.Parse<AscNet.Table.V2.share.bigworld.fuben.bigworldmainline.teamsyspreset.BigWorldStageTeamPresetConfigTable>().ToDictionary(r => r.StageId);

            foreach (int sid in new[] { 13021701, 13021702, 13021703, 13021704, 13021705, 13021706 })
            {
                AssertEqual(true, bwStages.ContainsKey(sid), $"Chaos affection BigWorldStage {sid} exists");
                AssertEqual(95, bwStages[sid].Type, $"Chaos affection BigWorldStage {sid} Type=95");
                AssertEqual(sid == 13021705 ? 0 : 1, bwStages[sid].IsStory, $"Chaos affection BigWorldStage {sid} IsStory");
            }
            AssertEqual((500, 1101, "1101,1102"),
                (bwStageLevels[13021705].WorldId, bwStageLevels[13021705].StartLevelId, string.Join(",", bwStageLevels[13021705].LevelIds)),
                "Chaos affection stage 13021705 BigWorldStageLevel mapping");
            AssertEqual(4, teamPresets[13021705].TeamSysPresetId, "Chaos affection stage 13021705 TeamSysPresetId");

            const long playerId = 99_441_003L;
            var cleanupFilter = Builders<BigWorldMainlineData>.Filter.Eq(d => d.PlayerId, playerId);
            BigWorldMainlineData.collection.DeleteOne(cleanupFilter);
            CommanderData.DeleteForPlayerId(playerId);

            Player player = CreateDrawCompatibilityPlayer(playerId);
            player.PlayerData.Level = 120;
            Character character = CreateDrawCompatibilityCharacter(playerId);
            Inventory inventory = CreateDrawCompatibilityInventory(playerId, []);
            Stage stage = CreateLoginAccountCompatibilityStage(playerId);
            using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForDailySignInCompatibility(
                out _, out _, out _);
            using LoopbackSessionHarness harness = new(character, player, inventory, "chaos-affection-story", startClientLoop: false);
            harness.Session.stage = stage;

            string? originalEngine = Environment.GetEnvironmentVariable("ASCNET_BIGWORLD_ENGINE");
            Environment.SetEnvironmentVariable("ASCNET_BIGWORLD_ENGINE", "online-min");
            var prevSchedule = BigWorldLevelActions.Schedule;
            BigWorldLevelActions.Schedule = static (_, action) => action();
            try
            {
                BigWorldCoreClient client = new(harness);
                // Seed LastSentTasks baseline as login does: untouched Active/0 Type 94 tasks are omitted at login.
                var initialLoginTasks = TaskModule.BuildLoginTasks(harness.Session);
                AssertEqual(false, initialLoginTasks.Any(t => t.Id is 99054 or 99055 or 99052),
                    "filtered login payload omits untouched Active/0 Type 94 affection tasks");

                // Prerequisite & validation checks.
                AssertEqual(25212009, client.Call<BigWorldEnterStoryResponse>("BigWorldEnterStoryRequest",
                    new BigWorldEnterStoryRequest { StageId = 13021702 }).Code, "13021702 rejected before 13021701");
                AssertEqual(25212007, client.Call<BigWorldEnterStoryResponse>("BigWorldEnterStoryRequest",
                    new BigWorldEnterStoryRequest { StageId = 13021705 }).Code, "13021705 rejected by EnterStory");
                AssertEqual(25212002, client.Call<BigWorldEnterStageResponse>("BigWorldEnterStageRequest",
                    new BigWorldEnterStageRequest { ChapterId = 1045, StageId = 13021705 }).Code, "13021705 rejects non-zero ChapterId");
                AssertEqual(25212009, client.Call<BigWorldEnterStageResponse>("BigWorldEnterStageRequest",
                    new BigWorldEnterStageRequest { ChapterId = 0, StageId = 13021705 }).Code, "13021705 rejected before 13021704");
                AssertEqual(25212014, client.Call<BigWorldEnterStageResponse>("BigWorldEnterStageRequest",
                    new BigWorldEnterStageRequest { ChapterId = 0, StageId = 13021701 }).Code, "story stage 13021701 rejected by EnterStage (BigWorldMainlineStageTypeNotMatch=25212014)");

                // Clear AVG story stages 1..4 sequentially.
                foreach (int sid in new[] { 13021701, 13021702, 13021703, 13021704 })
                {
                    client.Pushes.Clear();
                    BigWorldEnterStoryResponse res = client.Call<BigWorldEnterStoryResponse>("BigWorldEnterStoryRequest",
                        new BigWorldEnterStoryRequest { StageId = sid });
                    AssertEqual(0, res.Code, $"Chaos story {sid} clears");
                    NotifyBigWorldStageData stPush = client.Pushed<NotifyBigWorldStageData>(nameof(NotifyBigWorldStageData));
                    AssertEqual((sid, true), (stPush.StageList[0].StageId, stPush.StageList[0].Passed),
                        $"Chaos story {sid} pushes NotifyBigWorldStageData(Passed=true)");
                    if (sid == 13021703)
                    {
                        var taskPushes = client.Pushes
                            .Where(p => p.Name == nameof(NotifyTask))
                            .Select(p => MessagePackSerializer.Deserialize<NotifyTask>(p.Content))
                            .SelectMany(n => n.Tasks.Tasks)
                            .ToList();
                        AssertEqual(true, taskPushes.Any(t => t.Id == 99054 && t.State == 3),
                            "clearing 13021703 pushes Type 94 task 99054 as Achieved (3)");
                    }
                }

                // Claim Type 94 task 99054 (Chaos Major Affection Story 1 -> 50 Black Cards).
                FinishTaskResponse claim1 = client.Call<FinishTaskResponse>("FinishTaskRequest", new FinishTaskRequest { TaskId = 99054 });
                AssertEqual((0, 1, 3, 50),
                    (claim1.Code, claim1.RewardGoodsList.Count, claim1.RewardGoodsList[0].TemplateId, claim1.RewardGoodsList[0].Count),
                    "task 99054 claim grants 50 Black Cards");
                AssertEqual(20026006, client.Call<FinishTaskResponse>("FinishTaskRequest", new FinishTaskRequest { TaskId = 99054 }).Code,
                    "task 99054 rejects duplicate claim");
                AssertEqual(20026007, client.Call<FinishTaskResponse>("FinishTaskRequest", new FinishTaskRequest { TaskId = 99055 }).Code,
                    "task 99055 rejects claim before 13021706");

                // Enter playable instance stage 13021705 -> World 500, Level 1101 -> Level 1102 -> settle.
                client.Pushes.Clear();
                BigWorldEnterStageResponse enter1705 = client.Call<BigWorldEnterStageResponse>("BigWorldEnterStageRequest",
                    new BigWorldEnterStageRequest { ChapterId = 0, StageId = 13021705 });
                AssertEqual((0, 0), (enter1705.Code, enter1705.LevelId), "13021705 EnterStage accepted with LevelId=0");

                BigWorldEnterWorldResponse enter1101 = client.Call<BigWorldEnterWorldResponse>("BigWorldEnterWorldRequest",
                    new BigWorldEnterWorldRequest { WorldId = 500, LevelId = 1101, UniverseType = 2 });
                AssertEqual((0, 500, 1101), (enter1101.Code, enter1101.EnterResultData!.WorldData!.WorldId, enter1101.EnterResultData.WorldData.LevelId),
                    "13021705 enters World 500 Level 1101");
                List<Theatre5WorldNpcData> npcs1101 = enter1101.EnterResultData.WorldData.Players[0].NpcList;
                AssertEqual((1, 3004, 3032, true, 9999102),
                    (npcs1101.Count, npcs1101[0].Id, npcs1101[0].TrialId, npcs1101[0].IsPlayerSelf, npcs1101[0].Character!.FashionId),
                    "13021705 Level 1101 spawns TrialPlayerSelfNpc 3032 (NpcId=3004, FashionId=9999102)");

                // Load Level 1101 -> starts BT 1101.
                AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                    "RpcPlayerEnterLevelComplete", BigWorldXRpc.Args(1101), (byte)1, 1101, (byte)15 }).Code,
                    "Level 1101 enter complete starts BT 1101");
                List<object?[]> start1101 = client.XRpcPushes("XRpcCommon");
                AssertEqual(true, start1101.Any(e => (string)e[0]! == "RpcBtStart"), "BT 1101 started");

                static byte[] BtComplete(int btId, int hostId, int nodeId) =>
                    MessagePackSerializer.Serialize(new Dictionary<string, object>
                    {
                        ["k"] = new Dictionary<string, int> { ["i"] = btId, ["hi"] = hostId, ["t"] = 0 },
                        ["oi"] = nodeId,
                    });

                void FinishClientActionLists(List<object?[]> initialPushes, int levelId,
                    List<object?[]>? allXRpcPushes = null, List<(string Name, byte[] Content)>? allNamedPushes = null)
                {
                    if (allNamedPushes is not null)
                        allNamedPushes.AddRange(client.Pushes);
                    Queue<object?[]> queue = new(initialPushes);
                    int guard = 0;
                    while (queue.Count > 0 && guard++ < 64)
                    {
                        object?[] entry = queue.Dequeue();
                        allXRpcPushes?.Add(entry);
                        if ((string)entry[0]! != "RpcLevelActionClientExecute")
                            continue;
                        MessagePackReader reader = new((byte[])entry[1]!);
                        int listId = 0, startIdx = 0, endIdx = 0;
                        string? ctxName = null;
                        Dictionary<string, int> ctxFields = new();
                        for (int n = reader.ReadMapHeader(); n > 0; n--)
                        {
                            switch (reader.ReadString())
                            {
                                case "ActionListId": listId = reader.ReadInt32(); break;
                                case "StartIndex": startIdx = reader.ReadInt32(); break;
                                case "EndIndex": endIdx = reader.ReadInt32(); break;
                                case "LaunchContext":
                                    ctxName = reader.ReadString();
                                    for (int f = reader.ReadMapHeader(); f > 0; f--)
                                        ctxFields[reader.ReadString()!] = reader.ReadInt32();
                                    break;
                                default: reader.Skip(); break;
                            }
                        }
                        LevelActionContext ctx = ctxName switch
                        {
                            "XLevelBtObjectiveContext" => new BtObjectiveActionContext(
                                ctxFields["BtId"], ctxFields["BtHostId"], ctxFields["BtType"], ctxFields["NodeId"], ctxFields["ObjectiveState"], levelId),
                            "XLevelBtSucceedContext" => new BtSucceedActionContext(
                                ctxFields["BtId"], ctxFields["BtHostId"], ctxFields["BtType"], ctxFields["NodeId"], levelId),
                            "XLevelBtActionNodeContext" => new BtActionNodeContext(
                                ctxFields["BtId"], ctxFields["BtHostId"], ctxFields["BtType"], ctxFields["NodeId"], levelId),
                            _ => throw new InvalidOperationException($"Unexpected context {ctxName}")
                        };
                        AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                            "RpcLevelActionClientExecuteFinish",
                            BigWorldLevelActions.BuildFinishMessage(listId, startIdx, endIdx, ctx),
                            (byte)1, levelId, (byte)15 }).Code,
                            $"Level {levelId} client action list {listId} [{startIdx}..{endIdx}] finish");
                        if (allNamedPushes is not null)
                            allNamedPushes.AddRange(client.Pushes);
                        foreach (object?[] follow in client.XRpcPushes("XRpcCommon"))
                            queue.Enqueue(follow);
                    }
                }

                List<object?[]> DrainXRpcPushes()
                {
                    client.Pushes.Clear();
                    while (harness.TryReadAvailablePacket("chaos interact push", out Packet packet))
                    {
                        AssertEqual(Packet.ContentType.Push, packet.Type, "expected push from BT interact");
                        Packet.Push push = MessagePackSerializer.Deserialize<Packet.Push>(packet.Content);
                        client.Pushes.Add((push.Name, push.Content));
                    }
                    return client.XRpcPushes("XRpcCommon");
                }

                // Drive BT 1101 to completion:
                // Node 3 (Drama_1101_01) -> Node 23 (Interact NPC 170000003) -> Node 6 (Drama_1101_03)
                // -> Node 7, 8, 10 (ReachTargetPosition) -> Node 12 parallel (Interact SO 170000001..170000004)
                // -> Node 18 (Interact SO 170000028 -> FinishMainlineInstLevel(IsLastLevelInStage=false))
                // -> Node 19 (RequestEnterInstLevel 1102).
                FinishClientActionLists(start1101, 1101);
                AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                    "RpcDramaFinishNotify", BigWorldXRpc.Args("Drama_1101_01", 0, new Dictionary<int, List<int>>()), (byte)1, 1101, (byte)15 }).Code, "1101 N3 Drama_1101_01");
                FinishClientActionLists(client.XRpcPushes("XRpcCommon"), 1101);

                BigWorldBtRuntime.OnInteract(harness.Session, BigWorldActors.NpcType, 170000003, 1);
                FinishClientActionLists(DrainXRpcPushes(), 1101);

                AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                    "RpcDramaFinishNotify", BigWorldXRpc.Args("Drama_1101_03", 0, new Dictionary<int, List<int>>()), (byte)1, 1101, (byte)15 }).Code, "1101 N6 Drama_1101_03");
                FinishClientActionLists(client.XRpcPushes("XRpcCommon"), 1101);

                foreach (int reachNode in new[] { 7, 8, 10 })
                {
                    AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                        "RpcBtObjectiveCompleteRequest", BtComplete(1, 1101, reachNode), (byte)1, 1101, (byte)15 }).Code,
                        $"1101 ReachTargetPosition N{reachNode}");
                    FinishClientActionLists(client.XRpcPushes("XRpcCommon"), 1101);
                }

                foreach (int soPlaceId in new[] { 170000001, 170000002, 170000003, 170000004 })
                {
                    BigWorldBtRuntime.OnInteract(harness.Session, BigWorldActors.SceneObjectType, soPlaceId, 1);
                    FinishClientActionLists(DrainXRpcPushes(), 1101);
                }

                // Node 18 exitac fires FinishMainlineInstLevel(IsLastLevelInStage=false) then Node 19 switches to Level 1102.
                BigWorldBtRuntime.OnInteract(harness.Session, BigWorldActors.SceneObjectType, 170000028, 1);
                List<object?[]> switch1102Pushes = [];
                FinishClientActionLists(DrainXRpcPushes(), 1101, switch1102Pushes);
                AssertEqual(false, BigWorldMainlineModule.HasPassedStage(player, 13021705),
                    "1101 FinishMainlineInstLevel(IsLastLevelInStage=false) does not settle 13021705 early");
                AssertEqual(true, switch1102Pushes.Any(e => (string)e[0]! == "RpcPlayerSwitchLevelNotify"),
                    "1101 Node 19 pushes RpcPlayerSwitchLevelNotify to Level 1102");
                AssertEqual(1102, BigWorldMainlineData.LoadOrCreate(playerId).LastLevelId,
                    "1101 Node 19 transfers LastLevelId to 1102");
                object?[] switch1102Notify = switch1102Pushes.Single(e => (string)e[0]! == "RpcPlayerSwitchLevelNotify");
                object?[] switch1102Level = MessagePackSerializer.Deserialize<object?[]>(
                    (byte[])MessagePackSerializer.Deserialize<object?[]>((byte[])switch1102Notify[1]!)[3]!);
                object?[][] switch1102PlayerNpcs = ((object?[])((object?[])switch1102Level[2]!)[0]!).Cast<object?[]>()
                    .Where(r => (string)r[0]! == "XNpc" && BwInt(r[9]) != 0).ToArray();
                AssertEqual((1, 3004L),
                    (switch1102PlayerNpcs.Length, BwInt(MessagePackSerializer.Deserialize<object?[]>((byte[])switch1102PlayerNpcs[0][1]!)[1])),
                    "1101 -> 1102 switch replicates TrialPlayerSelfNpc 3032 (NpcId=3004)");

                // Load Level 1102 -> starts BT 1102 -> complete N19, N20, N2 -> settles 13021705.
                AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                    "RpcPlayerEnterLevelComplete", BigWorldXRpc.Args(1102), (byte)1, 1102, (byte)15 }).Code,
                    "Level 1102 enter complete starts BT 1102");
                List<object?[]> start1102 = client.XRpcPushes("XRpcCommon");
                AssertEqual(true, start1102.Any(e => (string)e[0]! == "RpcBtStart"), "BT 1102 started");
                FinishClientActionLists(start1102, 1102);

                // BT 1102 gets BtId=2 (since BT 1101 was BtId=1).
                List<(string Name, byte[] Content)> settle1102Pushes = [];
                foreach (int reachNode in new[] { 19, 20, 2 })
                {
                    client.Pushes.Clear();
                    AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] {
                        "RpcBtObjectiveCompleteRequest", BtComplete(2, 1102, reachNode), (byte)1, 1102, (byte)15 }).Code,
                        $"1102 ReachTargetPosition N{reachNode}");
                    FinishClientActionLists(client.XRpcPushes("XRpcCommon"), 1102, allNamedPushes: settle1102Pushes);
                }

                // Drain and verify NotifyBigWorldStageData + NotifyBigWorldStageFinish for 13021705.
                List<NotifyBigWorldStageFinish> finishes = settle1102Pushes
                    .Where(p => p.Name == nameof(NotifyBigWorldStageFinish))
                    .Select(p => MessagePackSerializer.Deserialize<NotifyBigWorldStageFinish>(p.Content))
                    .ToList();
                AssertEqual(true, finishes.Any(f => f.Code == 0 && f.StageId == 13021705),
                    "1102 completion pushes NotifyBigWorldStageFinish(13021705)");
                List<NotifyBigWorldStageData> stageDataPushes = settle1102Pushes
                    .Where(p => p.Name == nameof(NotifyBigWorldStageData))
                    .Select(p => MessagePackSerializer.Deserialize<NotifyBigWorldStageData>(p.Content))
                    .ToList();
                AssertEqual(true, stageDataPushes.Any(d => d.StageList.Any(s => s.StageId == 13021705 && s.Passed)),
                    "1102 completion pushes NotifyBigWorldStageData(13021705, Passed=true)");
                AssertEqual(true, BigWorldMainlineModule.HasPassedStage(player, 13021705),
                    "13021705 persisted as Passed=true");

                // Clear final story stage 13021706 -> unlocks Condition 84602913 and task 99055.
                var cond84602913 = TableReaderV2.Parse<AscNet.Table.V2.share.condition.ConditionTable>().Single(c => c.Id == 84602913);
                AssertEqual(false, LifeTreeModule.ConditionSatisfied(harness.Session, cond84602913),
                    "Condition 84602913 unmet before 13021706");

                // Warm ArchiveCgModule fingerprint cache, then verify in-session BigWorld stage clear (10450102 -> Condition 84103536 -> CG 101358)
                // invalidates the fingerprint via BigWorldStagePassVersion and pushes NotifyArchiveCgs immediately.
                ArchiveCgModule.Reconcile(harness.Session, notify: false);
                AssertEqual(true, harness.Session.ArchiveCgFingerprintValid, "ArchiveCg fingerprint cached before BigWorld clear");
                AssertEqual((false, false),
                    (ArchiveCgModule.ConditionSatisfied(harness.Session, 84103536, DateTimeOffset.UtcNow), player.ArchiveUnlockedCgs.Contains(101358)),
                    "CG 101358 and Condition 84103536 locked before 10450102");
                harness.Session.stage.AddStage(new StageDatum { StageId = 10010304, Passed = true });
                client.Pushes.Clear();
                AssertEqual(0, client.Call<BigWorldEnterStoryResponse>("BigWorldEnterStoryRequest",
                    new BigWorldEnterStoryRequest { StageId = 10450102 }).Code, "10450102 clears in-session");
                AssertEqual(true, ArchiveCgModule.ConditionSatisfied(harness.Session, 84103536, DateTimeOffset.UtcNow),
                    "ArchiveCgModule Condition 84103536 satisfied after 10450102");
                ArchiveCgModule.Reconcile(harness.Session, notify: true);
                Packet cgPkt = harness.ReadPacket("archive cg reconcile push");
                AssertEqual(Packet.ContentType.Push, cgPkt.Type, "archive cg reconcile emits push");
                Packet.Push cgPush = MessagePackSerializer.Deserialize<Packet.Push>(cgPkt.Content);
                AssertEqual(nameof(NotifyArchiveCgs), cgPush.Name, "archive cg reconcile emits NotifyArchiveCgs");
                NotifyArchiveCgs cgNotify = MessagePackSerializer.Deserialize<NotifyArchiveCgs>(cgPush.Content);
                AssertEqual((true, true),
                    (player.ArchiveUnlockedCgs.Contains(101358), cgNotify.UnlockCgs.Contains(101358u)),
                    "in-session BigWorld clear invalidates CG fingerprint and pushes NotifyArchiveCgs(101358)");

                client.Pushes.Clear();
                AssertEqual(0, client.Call<BigWorldEnterStoryResponse>("BigWorldEnterStoryRequest",
                    new BigWorldEnterStoryRequest { StageId = 13021706 }).Code, "Chaos story 13021706 clears");
                AssertEqual(true, LifeTreeModule.ConditionSatisfied(harness.Session, cond84602913),
                    "Condition 84602913 satisfied after 13021706");

                // Also verify a distinct non-BigWorld Type 94 affection task (Leia 99052 -> stage 13021603) via RecordStageClear,
                // and batch-claim both 99055 + 99052 through FinishMultiTaskRequest.
                harness.Session.stage.AddStage(new StageDatum { StageId = 13021603, Passed = true });
                TaskModule.RecordStageClear(harness.Session, 13021603, 1, 0);
                while (harness.TryReadAvailablePacket("drain Leia stage clear sync", out _)) { }
                AssertEqual(3, TaskModule.BuildTaskData(harness.Session).Single(t => t.Id == 99052).State,
                    "non-BigWorld Type 94 task 99052 achieved after clearing 13021603");

                client.Pushes.Clear();
                FinishMultiTaskResponse multiClaim = client.Call<FinishMultiTaskResponse>("FinishMultiTaskRequest",
                    new FinishMultiTaskRequest { TaskIds = [99055, 99052] });
                AssertEqual((0, 2, 0),
                    (multiClaim.Code, multiClaim.SuccessTaskIds.Count, multiClaim.NotDealTaskIds.Count),
                    "FinishMultiTaskRequest claims both Type 94 tasks 99055 & 99052");
                AssertEqual(100, multiClaim.RewardGoodsList.Where(g => g.TemplateId == 3).Sum(g => g.Count),
                    "FinishMultiTaskRequest grants 100 Black Cards total for 99055 & 99052");
                var multiTaskPushes = client.Pushes
                    .Where(p => p.Name == nameof(NotifyTask))
                    .Select(p => MessagePackSerializer.Deserialize<NotifyTask>(p.Content))
                    .SelectMany(n => n.Tasks.Tasks)
                    .ToList();
                AssertEqual((true, true),
                    (multiTaskPushes.Any(t => t.Id == 99055 && t.State == 4), multiTaskPushes.Any(t => t.Id == 99052 && t.State == 4)),
                    "FinishMultiTaskRequest pushes NotifyTask(Finish) for both 99055 & 99052");

                // Relog persistence check: all 6 stages in BuildLoginStageDataList, claimed tasks present in filtered BuildLoginTasks.
                Dictionary<int, bool> loginStages = BigWorldMainlineModule.BuildLoginStageDataList(player)
                    .ToDictionary(s => s.StageId, s => s.Passed);
                foreach (int sid in new[] { 13021701, 13021702, 13021703, 13021704, 13021705, 13021706 })
                    AssertEqual(true, loginStages.GetValueOrDefault(sid), $"relog login stage {sid} Passed=true");

                var loginTasksAfter = TaskModule.BuildLoginTasks(harness.Session).ToDictionary(t => t.Id, t => t.State);
                AssertEqual((4, 4, 4), (loginTasksAfter[99054], loginTasksAfter[99055], loginTasksAfter[99052]),
                    "filtered relog BuildLoginTasks keeps finished Type 94 tasks 99054, 99055, 99052");
                AssertEqual(false, loginTasksAfter.ContainsKey(99053),
                    "filtered relog BuildLoginTasks still omits untouched Active/0 Type 94 task 99053");
            }
            finally
            {
                BigWorldLevelActions.Schedule = prevSchedule;
                Environment.SetEnvironmentVariable("ASCNET_BIGWORLD_ENGINE", originalEngine);
                BigWorldMainlineData.collection.DeleteOne(cleanupFilter);
                CommanderData.DeleteForPlayerId(playerId);
            }

            Console.WriteLine("Chaos affection story validation passed.");
        }

        private static void DrainExpectedPush(LoopbackSessionHarness harness, string expectedPushName, out byte[] payload)
        {
            for (int i = 0; i < 16; i++)
            {
                Packet packet = harness.ReadPacket($"wait for {expectedPushName}");
                AssertEqual(Packet.ContentType.Push, packet.Type, $"expected push while waiting for {expectedPushName}");
                Packet.Push push = MessagePackSerializer.Deserialize<Packet.Push>(packet.Content);
                if (push.Name == expectedPushName)
                {
                    payload = push.Content;
                    return;
                }
            }
            throw new Exception($"Did not receive expected push {expectedPushName}.");
        }
    }
}
