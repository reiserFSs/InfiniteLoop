using AscNet.Common.Database;
using AscNet.Common.Database.Models;
using AscNet.Common.MsgPack;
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
                AssertEqual(25212015, client.Call<BigWorldMainlineGetStageSaveResponse>("BigWorldMainlineGetStageSaveRequest",
                    new BigWorldMainlineGetStageSaveRequest { ChapterId = 9999 }).Code, "unknown MainId rejected by GetStageSave");
                AssertEqual(25212015, client.Call<BigWorldMainlineDeleteStageSaveResponse>("BigWorldMainlineDeleteStageSaveRequest",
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
                AssertEqual(25212013, wrongAchCode, "wrong stage achievement code");
                client.Pushes.Clear();
                AssertEqual(true, BigWorldMainlineModule.CompleteStageAchievement(harness.Session, 10450101, 1045010101, out int achCode), "pending achievement recorded");
                AssertEqual(0, achCode, "pending achievement code 0");
                Packet achPacket = harness.ReadPacket("pending achievement push");
                NotifyBigWorldMainlineCompleteAchievement achPush = MessagePackSerializer.Deserialize<NotifyBigWorldMainlineCompleteAchievement>(
                    MessagePackSerializer.Deserialize<Packet.Push>(achPacket.Content).Content);
                AssertEqual((10450101, 1045010101), (achPush.StageId, achPush.AchievementId), "pending achievement push payload");
                AssertEqual(false, BigWorldMainlineModule.CompleteStageAchievement(harness.Session, 10450101, 1045010101, out int dupAchCode), "duplicate achievement rejected");
                AssertEqual(25212014, dupAchCode, "duplicate achievement code");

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
                AssertEqual(25212018, client.Call<BigWorldMainlineReceiveAchievementResponse>("BigWorldMainlineReceiveAchievementRequest",
                    new BigWorldMainlineReceiveAchievementRequest { MainId = mainId }).Code, "achievement reward blocked before 13/13");
                AssertEqual(25212015, client.Call<BigWorldMainlineReceiveAchievementResponse>("BigWorldMainlineReceiveAchievementRequest",
                    new BigWorldMainlineReceiveAchievementRequest { MainId = 9999 }).Code, "unknown MainId rejected for achievement");
                AssertEqual(25212015, client.Call<BigWorldMainlineReceiveTreasureResponse>("BigWorldMainlineReceiveTreasureRequest",
                    new BigWorldMainlineReceiveTreasureRequest { MainId = 9999 }).Code, "unknown MainId rejected for treasure");
                AssertEqual(25212019, client.Call<BigWorldMainlineReceiveTreasureResponse>("BigWorldMainlineReceiveTreasureRequest",
                    new BigWorldMainlineReceiveTreasureRequest { MainId = mainId }).Code, "unconfigured treasure returns 25212019");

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
                AssertEqual(25212017, client.Call<BigWorldMainlineReceiveAchievementResponse>(
                    "BigWorldMainlineReceiveAchievementRequest",
                    new BigWorldMainlineReceiveAchievementRequest { MainId = mainId }).Code, "repeat achievement claim rejected");

                // ---- 4. HardMode Challenge settlement (two distinct challenge stages: 10450201 & 10450202).
                AssertEqual(false, BigWorldMainlineModule.FinishHardModeStage(harness.Session, 10450101, true, 10000, null, out _, out int notHardCode),
                    "non-HardMode stage rejected by FinishHardModeStage");
                AssertEqual(25212012, notHardCode, "non-HardMode error code");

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
                        List<object?[]> buffPushes = node3CompPushes.Where(e => (string)e[0]! == "RepBuff").ToList();
                        AssertEqual(2, buffPushes.Count, "100101: Node 3 pushes both FlyCombat buffs (3508012, 3510001) via RepBuff");
                        List<long> buffTemplates = buffPushes
                            .Select(e => BwInt(MessagePackSerializer.Deserialize<object?[]>((byte[])e[1]!)[1]))
                            .OrderBy(x => x).ToList();
                        AssertEqual((3508012L, 3510001L), (buffTemplates[0], buffTemplates[1]),
                            "100101: FlyCombat buff template IDs match QuestData_10010101");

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
                        AssertEqual((701020202L, 100103L, true), (BwInt(lpMap["LevelPlayId"]), BwInt(lpMap["LevelId"]), (bool)lpMap["Enabled"]!),
                            "5002 EnableLevelPlay sends string-keyed RpcLevelPlaySetEnableNotify");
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
                                bool sawWave1EnergyDrop = false;
                                bool sawWave1PickupBuff = false;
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
                                            if (BwInt(ca[0]) == 48) sawWave1EnergyDrop = true;
                                        }
                                        else if (rn == "RepBuff")
                                        {
                                            object?[] ba = MessagePackSerializer.Deserialize<object?[]>((byte[])comp[1]!);
                                            if (BwInt(ba[1]) == 7100547) sawWave1PickupBuff = true;
                                        }
                                    }
                                    if (client.HasPush(nameof(NotifyCommanderLevelUpdate)))
                                        sawWave1CommanderExp = true;
                                    client.XRpcPushes("XRpcCommon");
                                }
                                AssertEqual((4, true, true, true, true),
                                    (w2Uuids.Count,
                                     BigWorldMobSpawner.TryGetWaveState(harness.Session, 70101, 80000047, 1, out int w1State) && w1State == BigWorldMobSpawner.WaveFinish,
                                     sawWave1CommanderExp, sawWave1EnergyDrop, sawWave1PickupBuff),
                                    "70101: clearing Wave 1 marks Finish, spawns Wave 2 (4 enemies), and grants RewardDistribution Field EXP + FightItem PT energy + VFX");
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
                                    // Peak module upgrade applies module magic (7100801), and Peak module reset removes it via RpcRemoveBuff (7100801).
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
                                    bool removedPeakBuff = client.XRpcPushes("XRpcComponentAction").Any(e => (string)e[0]! == "RpcRemoveBuff"
                                        && BwInt(MessagePackSerializer.Deserialize<object?[]>((byte[])e[1]!)[1]) == 7100801);
                                    AssertEqual(true, removedPeakBuff, "70101: Peak module reset removes Buff 7100801 via RpcRemoveBuff");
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
                            }
                        }
                    }
                }
                // SkyGarden LastPosition and CurNpcPos stay completely untouched by Mainline entry.
                AssertEqual((543.5, 170.2, 1176.58, 1),
                    (player.BigWorldState.LastPosition!.X, player.BigWorldState.LastPosition.Y, player.BigWorldState.LastPosition.Z, player.BigWorldState.CurNpcPos),
                    "SkyGarden LastPosition and CurNpcPos preserved across Mainline online entry");
            }
            finally
            {
                Environment.SetEnvironmentVariable("ASCNET_BIGWORLD_ENGINE", originalEngine);
                BigWorldMainlineData.collection.DeleteOne(cleanupFilter);
                CommanderData.DeleteForPlayerId(playerId);
            }

            Console.WriteLine("BigWorld Mainline validation passed.");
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
