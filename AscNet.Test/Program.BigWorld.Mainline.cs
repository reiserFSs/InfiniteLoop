using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.GameServer;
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
                    AssertEqual(nameof(NotifyBigWorldStageData), MessagePackSerializer.Deserialize<Packet.Push>(p1.Content).Name, "stage data push order");
                    AssertEqual(nameof(NotifyBigWorldStageFinish), MessagePackSerializer.Deserialize<Packet.Push>(p2.Content).Name, "stage finish push order");
                }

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

                        AssertEqual(true, enterPushes.Any(e => (string)e[0]! == "RepBt"), "100101: RepBt pushed on enter");
                        AssertEqual(true, enterPushes.Any(e => (string)e[0]! == "RpcBtStart"), "100101: RpcBtStart pushed on enter");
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
