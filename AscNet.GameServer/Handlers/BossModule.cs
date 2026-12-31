using System.Globalization;
using System.Text;
using AscNet.Common;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Commands;
using AscNet.GameServer.Game;
using AscNet.Table.V2.share.fuben.bosssingle;
using AscNet.Table.V2.share.fuben.bossactivity;
using AscNet.Table.V2.share.reward;
using MessagePack;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using Newtonsoft.Json.Linq;

namespace AscNet.GameServer.Handlers
{
    #region MsgPackScheme
#pragma warning disable CS8618
    [MessagePackObject(true)]
    public class BossSingleRankInfoRequest
    {
        public int SectionId { get; set; }
    }

    [MessagePackObject(true)]
    public class BossSingleRankInfoResponse
    {
        public int Code { get; set; }
        public int Rank { get; set; }
        public int TotalRank { get; set; }
    }

    [MessagePackObject(true)]
    public class BossSingleSelectLevelTypeRequest
    {
        public int LevelId { get; set; }
    }

    [MessagePackObject(true)]
    public class BossSingleSelectLevelTypeResponse
    {
        public int Code { get; set; }
        public NotifyFubenBossSingleData.NotifyFubenBossSingleDataFubenBossSingleData FubenBossSingleData { get; set; }
    }

    [MessagePackObject(true)]
    public class BossSingleSaveScoreRequest
    {
        public int StageId { get; set; }
    }

    [MessagePackObject(true)]
    public class BossSingleSaveScoreResponse
    {
        public int Code { get; set; }
        public int Supply { get; set; }
    }

    [MessagePackObject(true)]
    public class BossSingleAutoFightRequest
    {
        public int StageId { get; set; }
    }

    [MessagePackObject(true)]
    public class BossSingleAutoFightResponse
    {
        public int Code { get; set; }
        public int Supply { get; set; }
    }

    [MessagePackObject(true)]
    public class BossSingleResetStageRequest
    {
        public int StageId { get; set; }
    }

    [MessagePackObject(true)]
    public class BossSingleResetStageResponse
    {
        public int Code { get; set; }
    }

    [MessagePackObject(true)]
    public class BossSingleGetRewardRequest
    {
        public int Id { get; set; }
    }

    [MessagePackObject(true)]
    public class BossSingleGetRewardResponse
    {
        public int Code { get; set; }
        public List<RewardGoods> RewardGoodsList { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class BossSingleGetAllRewardRequest
    {
    }

    [MessagePackObject(true)]
    public class BossSingleGetAllRewardResponse
    {
        public int Code { get; set; }
        public List<RewardGoods> RewardGoodsList { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class BossSingleGetRankRequest
    {
        public int Level { get; set; }
        public int SectionId { get; set; }
    }

    [MessagePackObject(true)]
    public class BossSingleGetChallengeRankRequest
    {
        public int StageId { get; set; }
    }

    [MessagePackObject(true)]
    public class BossSingleGetRankResponse
    {
        public int Code { get; set; }
        public int LeftTime { get; set; }
        public int RankNum { get; set; }
        public int Score { get; set; }
        public int HistoryNum { get; set; }
        public int TotalCount { get; set; }
        public List<dynamic> RankList { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class BossSingleGetChallengeRankResponse
    {
        public int Code { get; set; }
        public int LeftTime { get; set; }
        public int RankNum { get; set; }
        public int Score { get; set; }
        public int HistoryNum { get; set; }
        public int TotalCount { get; set; }
        public List<dynamic> RankList { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class BossSingleChallengeRankInfoRequest
    {
        public int StageId { get; set; }
    }

    [MessagePackObject(true)]
    public class BossSingleChallengeRankInfoResponse
    {
        public int Code { get; set; }
        public int Rank { get; set; }
        public int TotalRank { get; set; }
    }

    [MessagePackObject(true)]
    public class NotifyBossSingleRankInfo
    {
        public int RankType { get; set; }
        public int Rank { get; set; }
        public int TotalRank { get; set; }
    }

    [MessagePackObject(true)]
    public class NotifyBossSingleChallengeCount
    {
        public int ChallengeCount { get; set; }
    }

    [MessagePackObject(true)]
    public class GetActivityBossDataRequest
    {
    }

    [MessagePackObject(true)]
    public class GetActivityBossDataResponse
    {
        public int Code { get; set; }
    }

    [MessagePackObject(true)]
    public class BossActivityStarRewardRequest
    {
        public int Id { get; set; }
    }

    [MessagePackObject(true)]
    public class BossActivityStarRewardResponse
    {
        public int Code { get; set; }
        public List<RewardGoods> RewardGoodsList { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class BossActivityPassStoryRequest
    {
        public int StoryId { get; set; }
    }

    [MessagePackObject(true)]
    public class BossActivityPassStoryResponse
    {
        public int Code { get; set; }
        public List<int> PassStoryIds { get; set; } = new();
    }
#pragma warning restore CS8618
    #endregion

    internal partial class BossModule
    {
        private const int FightFramesPerSecond = 20;
        private static int CurrentAfreshId => Grades.Value.Max(row => row.AfreshId);

        private static readonly Lazy<List<BossSingleGradeTable>> Grades = new(() =>
            TableReaderV2.Parse<BossSingleGradeTable>().OrderBy(row => row.LevelType).ToList());
        private static readonly Lazy<Dictionary<int, BossSingleGroupTable>> Groups = new(() =>
            TableReaderV2.Parse<BossSingleGroupTable>().ToDictionary(row => row.Id));
        private static readonly Lazy<List<BossSingleSectionTable>> Sections = new(() =>
            TableReaderV2.Parse<BossSingleSectionTable>());
        private static readonly Lazy<HashSet<int>> CycleStageIds = new(() =>
            Sections.Value.SelectMany(row => row.StageId).Where(stageId => stageId > 0).ToHashSet());
        private static readonly Lazy<List<BossSingleChallengeGradeTable>> ChallengeGrades = new(() =>
            TableReaderV2.Parse<BossSingleChallengeGradeTable>());
        private static readonly Lazy<HashSet<int>> ChallengeStageIds = new(() =>
            ChallengeGrades.Value
                .Where(row => Groups.Value.ContainsKey(row.BossGroupId))
                .SelectMany(row => Groups.Value[row.BossGroupId].SectionId)
                .Where(HasCurrentSection)
                .SelectMany(sectionId => ResolveSection(sectionId).StageId)
                .Where(stageId => stageId > 0)
                .ToHashSet());
        private static readonly Lazy<List<BossSingleChallengeFeatureGroupTable>> UsableFeatureGroups = new(() =>
        {
            List<BossSingleChallengeFeatureTable> features = TableReaderV2.Parse<BossSingleChallengeFeatureTable>();
            List<BossSingleChallengeBuffGroupTable> buffs = TableReaderV2.Parse<BossSingleChallengeBuffGroupTable>();
            return TableReaderV2.Parse<BossSingleChallengeFeatureGroupTable>()
                .Where(row => row.FeatureIds.Count > 0
                    && row.FeatureIds.Count == row.BuffGroupIds.Count
                    // The client indexes these two columns by card position, then resolves each
                    // BuffGroupId through its BuffGroupIndex table.
                    && row.FeatureIds.Zip(row.BuffGroupIds).All(pair =>
                        features.Any(feature => feature.Id == pair.First)
                        && buffs.Any(buff => buff.BuffGroupId == pair.Second && buff.Index > 0)))
                .OrderBy(row => row.Id)
                .ToList();
        });

        // AscNet policy (player report 2026-11-18, CN 4.9): retail never offers a weakness whose
        // Module I is not that weakness's own "except <element>" module. FeatureGroup 4 pairs
        // Brutal Crash III (Physical) with the Ignition module and Flare Burst I (Raydiance) with
        // the Fire module, while every other group pairs those weaknesses with their own element.
        // No table says which groups retail rotates, so a group is offered only when each of its
        // weaknesses gets the Module I that the weakness has in the majority of usable groups.
        private static readonly Lazy<List<BossSingleChallengeFeatureGroupTable>> ChallengeFeatureGroups = new(() =>
        {
            Dictionary<int, int> moduleOne = TableReaderV2.Parse<BossSingleChallengeBuffGroupTable>()
                .Where(row => row.Index == 1 && row.Buff.Count > 0)
                .GroupBy(row => row.BuffGroupId)
                .ToDictionary(group => group.Key, group => group.First().Buff[0]);
            List<(int Feature, int Module)> pairings = UsableFeatureGroups.Value
                .SelectMany(row => row.FeatureIds.Zip(row.BuffGroupIds,
                    (feature, buffGroup) => (feature, moduleOne.GetValueOrDefault(buffGroup))))
                .ToList();
            Dictionary<int, int?> usualModule = pairings
                .GroupBy(pair => pair.Feature)
                .ToDictionary(group => group.Key, group =>
                {
                    var counts = group.GroupBy(pair => pair.Module)
                        .Select(module => (module.Key, Count: module.Count()))
                        .OrderByDescending(module => module.Count)
                        .ToList();
                    // A tie has no usual module; every pairing of that weakness stays allowed.
                    return counts.Count > 1 && counts[0].Count == counts[1].Count ? (int?)null : counts[0].Key;
                });
            return UsableFeatureGroups.Value
                .Where(row => row.FeatureIds.Zip(row.BuffGroupIds).All(pair =>
                    usualModule[pair.First] is not int usual || moduleOne.GetValueOrDefault(pair.Second) == usual))
                .ToList();
        });
        private static readonly Lazy<Dictionary<int, BossSingleChallengeFeatureTable>> ChallengeFeatures = new(() =>
            TableReaderV2.Parse<BossSingleChallengeFeatureTable>().ToDictionary(row => row.Id));
        private static readonly Lazy<Dictionary<int, BossSingleStageTable>> Stages = new(() =>
            TableReaderV2.Parse<BossSingleStageTable>().ToDictionary(row => row.StageId));
        private static readonly Lazy<Dictionary<int, BossSingleScoreRuleTable>> ScoreRules = new(() =>
            TableReaderV2.Parse<BossSingleScoreRuleTable>().ToDictionary(row => row.Id));
        private static readonly Lazy<List<BossSingleScoreRewardTable>> ScoreRewards = new(() =>
            TableReaderV2.Parse<BossSingleScoreRewardTable>()
                .OrderBy(row => row.Score)
                .ThenBy(row => row.Id)
                .ToList());
        private static readonly Lazy<List<BossSingleTrialGradeTable>> TrialGrades = new(() =>
            TableReaderV2.Parse<BossSingleTrialGradeTable>());
        private static readonly Lazy<List<BossSingleRewardGoodsTable>> ScoreRewardGoods = new(() =>
            TableReaderV2.Parse<BossSingleRewardGoodsTable>());
        private static readonly Lazy<BossSingleConfigTable> RuntimeConfig = new(() =>
            TableReaderV2.Parse<BossSingleConfigTable>().Single(row => row.Id == 1));
        private static readonly Lazy<List<BossActivityTable>> ActivityBossActivities = new(() =>
            TableReaderV2.Parse<BossActivityTable>());
        private static readonly Lazy<List<BossSectionTable>> ActivityBossSections = new(() =>
            TableReaderV2.Parse<BossSectionTable>());
        private static readonly Lazy<Dictionary<int, BossChallengeTable>> ActivityBossChallenges = new(() =>
            TableReaderV2.Parse<BossChallengeTable>().ToDictionary(row => row.Id));
        private static readonly Lazy<Dictionary<int, BossStarRewardTable>> ActivityBossStarRewards = new(() =>
            TableReaderV2.Parse<BossStarRewardTable>().ToDictionary(row => row.Id));
        private static readonly Lazy<Dictionary<int, BossActivityStoryTable>> ActivityBossStories = new(() =>
            TableReaderV2.Parse<BossActivityStoryTable>().ToDictionary(row => row.Id));
        private static readonly IMongoCollection<BossActivityStoryRecord> ActivityBossStoryCollection =
            Common.Common.db.GetCollection<BossActivityStoryRecord>("boss_activity_stories");

        [BsonIgnoreExtraElements]
        private sealed class BossActivityStoryRecord
        {
            [BsonId]
            public string Id { get; set; } = string.Empty;

            [BsonElement("uid")]
            public long Uid { get; set; }

            [BsonElement("activity_id")]
            public int ActivityId { get; set; }

            [BsonElement("section_id")]
            public int SectionId { get; set; }

            [BsonElement("pass_story_ids")]
            public List<int> PassStoryIds { get; set; } = new();
        }

        private static string PpcBoard(int activityNo) => $"ppc:{activityNo}";
        private static string PpcChallengeBoard(int activityNo) => $"ppc_challenge:{activityNo}";
        private static int ChallengeLevelType => ChallengeGrades.Value.FirstOrDefault()?.LevelType ?? 9;

        [RequestPacketHandler("BossSingleRankInfoRequest")]
        public static void BossSingleRankInfoRequestHandler(Session session, Packet.Request packet)
        {
            ReconcileLive(session);
            BossSingleRankInfoRequest request = packet.Deserialize<BossSingleRankInfoRequest>();
            SimulatedBattlefieldState state = session.player.SimulatedBattlefield;
            if (request.SectionId != 0 && !state.BossList.Contains(request.SectionId))
            {
                session.SendResponse(new BossSingleRankInfoResponse { Code = 1 }, packet.Id);
                return;
            }

            (int rank, int total) = BuildCombinedNormalRank(session.player, request.SectionId);
            session.SendResponse(new BossSingleRankInfoResponse
            {
                Code = 0,
                Rank = rank,
                TotalRank = total
            }, packet.Id);
        }

        [RequestPacketHandler("BossSingleSelectLevelTypeRequest")]
        public static void BossSingleSelectLevelTypeRequestHandler(Session session, Packet.Request packet)
        {
            long reconcileNow = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            ReconcileLive(session, reconcileNow, includeOwnershipSnapshot: false);
            BossSingleSelectLevelTypeRequest request = packet.Deserialize<BossSingleSelectLevelTypeRequest>();
            SimulatedBattlefieldState state = session.player.SimulatedBattlefield;
            if (!state.BossListOptions.TryGetValue(request.LevelId, out List<int>? bossList)
                || (state.BossLevelType != 0 && state.BossLevelType != request.LevelId))
            {
                session.SendResponse(new BossSingleSelectLevelTypeResponse { Code = 1 }, packet.Id);
                return;
            }

            state.BossLevelType = request.LevelId;
            state.BossList = bossList.ToList();
            session.player.Save();

            HydrateBossStages(session, sendPushes: true);
            WheelchairManualGuideManager.SendUpdate(session);

            session.SendResponse(new BossSingleSelectLevelTypeResponse
            {
                Code = 0,
                FubenBossSingleData = BuildLoginData(session.player, reconcileNow).FubenBossSingleData
            }, packet.Id);
        }

        [RequestPacketHandler("BossSingleSaveScoreRequest")]
        public static void BossSingleSaveScoreRequestHandler(Session session, Packet.Request packet)
        {
            BossSingleSaveScoreRequest request = packet.Deserialize<BossSingleSaveScoreRequest>();
            long reconcileNow = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            ReconcileLive(session, reconcileNow, includeOwnershipSnapshot: false);
            BossSinglePendingScore? pending = session.PendingBossSingleScore;
            if (pending is null || pending.StageId != request.StageId)
            {
                session.SendResponse(new BossSingleSaveScoreResponse { Code = 1 }, packet.Id);
                return;
            }
            bool previousStagePassed = session.stage.Stages.TryGetValue((uint)pending.StageId, out StageDatum? previousStageData)
                && previousStageData.Passed;
            bool codexStageSeen = pending.StageType is 2 or 4
                && (session.player.SimulatedBattlefield.BossTrialScores.ContainsKey(pending.StageId)
                    || session.player.SimulatedBattlefield.BossBestiaryScores.ContainsKey(pending.StageId));
            bool isFirstClear = !previousStagePassed && !codexStageSeen;
            if (!TryCommitScore(session, pending, false, out StageDatum? stageData))
            {
                session.SendResponse(new BossSingleSaveScoreResponse { Code = 1 }, packet.Id);
                return;
            }

            session.PendingBossSingleScore = null;
            SendRankPush(session);
            PublishP2PScores(session, pending.StageType, pending.SectionId, pending.StageId, pending.Characters);
            TaskModule.RecordStageClear(session, pending.StageId, 1, 0, isFirstClear);
            if (pending.IsWin)
                TaskModule.RecordStageParticipation(session, pending.StageId, pending.Characters);
            if (stageData is not null)
                session.SendPush(new NotifyStageData { StageList = [stageData] });
            session.SendPush(BuildLoginData(session.player, reconcileNow));
            session.SendResponse(new BossSingleSaveScoreResponse { Code = 0, Supply = 0 }, packet.Id);
        }

        [RequestPacketHandler("BossSingleAutoFightRequest")]
        public static void BossSingleAutoFightRequestHandler(Session session, Packet.Request packet)
        {
            long reconcileNow = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            ReconcileLive(session, reconcileNow, includeOwnershipSnapshot: false);
            BossSingleAutoFightRequest request = packet.Deserialize<BossSingleAutoFightRequest>();
            SimulatedBattlefieldState state = session.player.SimulatedBattlefield;
            if (!TryResolveNormalStage(state, request.StageId, out int sectionId, out BossSingleStageTable? stage)
                || stage is null
                || stage.AutoFight == 0
                || state.BossAutoFightCount >= RuntimeConfig.Value.AutoFightCount)
            {
                session.SendResponse(new BossSingleAutoFightResponse { Code = 1 }, packet.Id);
                return;
            }

            BossSingleHistoryRecordState? history = state.BossHistory.Find(record => record.StageId == request.StageId);
            BossSingleStageRecordState? current = state.BossStageRecords.Find(record => record.StageId == request.StageId);
            int score = checked((int)Math.Floor((history?.Score ?? 0) * RuntimeConfig.Value.AutoFightRebate / 100d));
            if (history is null || score <= (current?.Score ?? 0))
            {
                session.SendResponse(new BossSingleAutoFightResponse { Code = 1 }, packet.Id);
                return;
            }

            int stageStatus = DetermineStageStatus(state, request.StageId, history.Characters);
            if (!CanConsumeAttempt(state, ResolveGrade(state.BossLevelType), history.Characters, stageStatus))
            {
                session.SendResponse(new BossSingleAutoFightResponse { Code = 1 }, packet.Id);
                return;
            }

            BossSinglePendingScore pending = new()
            {
                StageId = request.StageId,
                StageType = 1,
                IsWin = true,
                SectionId = sectionId,
                Characters = history.Characters.ToList(),
                Partners = history.Partners.ToList(),
                Result = new BossSingleFightResult
                {
                    TotalScore = score,
                    StageStatus = stageStatus
                }
            };
            bool isFirstClear = !session.stage.Stages.TryGetValue((uint)request.StageId, out StageDatum? previousStageData)
                || !previousStageData.Passed;
            if (!TryCommitScore(session, pending, true, out StageDatum? stageData, history.IsTainted))
            {
                session.SendResponse(new BossSingleAutoFightResponse { Code = 1 }, packet.Id);
                return;
            }

            state.BossAutoFightCount++;
            TaskModule.RecordStageClear(session, request.StageId, 1, 0, isFirstClear);
            TaskModule.RecordStageParticipation(session, pending.StageId, pending.Characters);
            SendRankPush(session);
            PublishP2PScores(session, 1, sectionId, request.StageId, history.Characters);
            session.SendPush(BuildLoginData(session.player, reconcileNow));
            if (stageData is not null)
                session.SendPush(new NotifyStageData { StageList = [stageData] });
            session.SendResponse(new BossSingleAutoFightResponse { Code = 0, Supply = 0 }, packet.Id);
        }

        [RequestPacketHandler("BossSingleGetRewardRequest")]
        public static void BossSingleGetRewardRequestHandler(Session session, Packet.Request packet)
        {
            BossSingleGetRewardRequest request = packet.Deserialize<BossSingleGetRewardRequest>();
            ClaimRewards(session, packet.Id, request.Id);
        }

        [RequestPacketHandler("BossSingleGetAllRewardRequest")]
        public static void BossSingleGetAllRewardRequestHandler(Session session, Packet.Request packet) =>
            ClaimRewards(session, packet.Id, null);

        [RequestPacketHandler("BossSingleResetStageRequest")]
        public static void BossSingleResetStageRequestHandler(Session session, Packet.Request packet)
        {
            long reconcileNow = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            ReconcileLive(session, reconcileNow, includeOwnershipSnapshot: false);
            BossSingleResetStageRequest request = packet.Deserialize<BossSingleResetStageRequest>();
            SimulatedBattlefieldState state = session.player.SimulatedBattlefield;
            BossSingleStageRecordState? record = state.BossStageRecords.Find(value => value.StageId == request.StageId);
            if (record is null
                || state.BossResetStageIds.Contains(request.StageId)
                || !TryResolveNormalStage(state, request.StageId, out _, out _))
            {
                session.SendResponse(new BossSingleResetStageResponse { Code = 1 }, packet.Id);
                return;
            }

            foreach (int characterId in record.Characters.Distinct())
            {
                int points = state.BossCharacterPoints.GetValueOrDefault(characterId);
                if (points <= 1)
                    state.BossCharacterPoints.Remove(characterId);
                else
                    state.BossCharacterPoints[characterId] = points - 1;
            }
            record.Score = 0;
            record.Characters.Clear();
            record.IsUseAutoFight = false;
            state.BossResetStageIds.Add(request.StageId);
            RecalculateNormalTotals(state);
            session.PendingBossSingleScore = null;
            session.player.Save();
            session.SendPush(BuildLoginData(session.player, reconcileNow));
            if (session.stage is not null
                && SyncCycleStageScores(state, session.stage) is { Count: > 0 } resetStages)
            {
                session.stage.Save();
                session.SendPush(new NotifyStageData { StageList = resetStages });
            }
            session.SendResponse(new BossSingleResetStageResponse { Code = 0 }, packet.Id);
        }

        [RequestPacketHandler("BossSingleGetRankRequest")]
        public static void BossSingleGetRankRequestHandler(Session session, Packet.Request packet)
        {
            ReconcileLive(session);
            BossSingleGetRankRequest request = packet.Deserialize<BossSingleGetRankRequest>();
            session.SendResponse(BuildRankListResponse(session.player, request.Level, request.SectionId), packet.Id);
        }

        [RequestPacketHandler("BossSingleChallengeRankInfoRequest")]
        public static void BossSingleChallengeRankInfoRequestHandler(Session session, Packet.Request packet)
        {
            ReconcileLive(session);
            BossSingleChallengeRankInfoRequest request = packet.Deserialize<BossSingleChallengeRankInfoRequest>();
            (int rank, int total, _, _) = BuildCombinedChallengeRank(session.player, request.StageId);
            session.SendResponse(new BossSingleChallengeRankInfoResponse { Code = 0, Rank = rank, TotalRank = total }, packet.Id);
        }

        [RequestPacketHandler("BossSingleGetChallengeRankRequest")]
        public static void BossSingleGetChallengeRankRequestHandler(Session session, Packet.Request packet)
        {
            ReconcileLive(session);
            BossSingleGetChallengeRankRequest request = packet.Deserialize<BossSingleGetChallengeRankRequest>();
            (int rank, int total, int score, List<ChallengeRankEntry> entries) = BuildCombinedChallengeRank(session.player, request.StageId);
            session.SendResponse(new BossSingleGetChallengeRankResponse
            {
                Code = 0, LeftTime = checked((int)RemainingTime(null)), RankNum = rank,
                Score = score, TotalCount = total,
                RankList = entries.Take(99).Select((entry, index) => (dynamic)new Dictionary<string, object>
                {
                    ["Id"] = entry.Id,
                    ["Name"] = entry.Name,
                    ["HeadPortraitId"] = entry.HeadPortraitId,
                    ["HeadFrameId"] = entry.HeadFrameId,
                    ["RankNum"] = index + 1,
                    ["Score"] = entry.Score,
                    ["CharacterList"] = entry.CharacterIds
                        .Where(id => id > 0)
                        .Distinct()
                        .Take(3)
                        .Select(characterId => (dynamic)new Dictionary<string, object>
                        {
                            ["Id"] = characterId,
                            ["LiberateLv"] = 0
                        })
                        .ToList()
                }).ToList()
            }, packet.Id);
        }

        [RequestPacketHandler("GetActivityBossDataRequest")]
        public static void GetActivityBossDataRequestHandler(Session session, Packet.Request packet)
        {
            NotifyBossActivityData? data = BuildActivityLoginData(session);
            if (data is not null)
                session.SendPush(data);

            session.SendResponse(new GetActivityBossDataResponse { Code = data is null ? 1 : 0 }, packet.Id);
        }

        [RequestPacketHandler("BossActivityStarRewardRequest")]
        public static void BossActivityStarRewardRequestHandler(Session session, Packet.Request packet)
        {
            BossActivityStarRewardRequest request = packet.Deserialize<BossActivityStarRewardRequest>();
            NotifyBossActivityData? data = BuildActivityLoginData(session);
            BossSectionTable? section = data is null ? null : ActivityBossSections.Value
                .FirstOrDefault(row => row.Id == data.SectionId && row.ActivityId == data.ActivityId);
            if (section is null
                || !section.StarRewardId.Contains(request.Id)
                || !ActivityBossStarRewards.Value.TryGetValue(request.Id, out BossStarRewardTable? reward)
                || IsActivityRewardClaimed(session, data!.ActivityId, section.Id, request.Id))
            {
                session.SendResponse(new BossActivityStarRewardResponse { Code = 1 }, packet.Id);
                return;
            }

            int stars = 0;
            foreach (int challengeId in section.ChallengeId.Where(id => id > 0))
            {
                int stageId = ActivityBossChallenges.Value[challengeId].StageId;
                if (session.stage.Stages.TryGetValue(stageId, out StageDatum? stage))
                    stars += System.Numerics.BitOperations.PopCount((uint)(stage.StarsMark & 7));
            }
            if (stars < reward.RequireStar)
            {
                session.SendResponse(new BossActivityStarRewardResponse { Code = 1 }, packet.Id);
                return;
            }

            List<RewardGoodsTable> goods = RewardHandler.GetRewardGoods(reward.RewardId);
            if (goods.Count == 0)
            {
                session.SendResponse(new BossActivityStarRewardResponse { Code = 1 }, packet.Id);
                return;
            }

            RewardApplicationResult application = RewardHandler.ApplyRewardsOnceAndPersist(
                [new RewardGrant(ActivityRewardClaimKey(session, data!.ActivityId, section.Id, reward.Id), goods)], session);
            application.SendPushes(session);
            session.SendResponse(new BossActivityStarRewardResponse
            {
                Code = 0,
                RewardGoodsList = application.RewardGoods
            }, packet.Id);
        }

        [RequestPacketHandler("BossActivityPassStoryRequest")]
        public static void BossActivityPassStoryRequestHandler(Session session, Packet.Request packet)
        {
            BossActivityPassStoryRequest request = packet.Deserialize<BossActivityPassStoryRequest>();
            NotifyBossActivityData? data = BuildActivityLoginData(session);
            if (data is null
                || !ActivityBossStories.Value.TryGetValue(request.StoryId, out BossActivityStoryTable? story))
            {
                session.SendResponse(new BossActivityPassStoryResponse { Code = 1 }, packet.Id);
                return;
            }

            if (story.Type != 1 && story.PreStageId is > 0
                && (!session.stage.Stages.TryGetValue(story.PreStageId.Value, out StageDatum? preStage) || !preStage.Passed))
            {
                session.SendResponse(new BossActivityPassStoryResponse { Code = 1 }, packet.Id);
                return;
            }

            List<int> passedStoryIds = RecordPassedActivityStory(session.player.PlayerData.Id, data.ActivityId, data.SectionId, request.StoryId);
            session.SendResponse(new BossActivityPassStoryResponse
            {
                Code = 0,
                PassStoryIds = passedStoryIds
            }, packet.Id);
        }

        private static string ActivityStoryRecordKey(long uid, int activityId, int sectionId) =>
            $"{uid}:{activityId}:{sectionId}";

        private static List<int> GetPassedActivityStoryIds(long uid, int activityId, int sectionId)
        {
            string id = ActivityStoryRecordKey(uid, activityId, sectionId);
            BossActivityStoryRecord? record = ActivityBossStoryCollection.Find(row => row.Id == id).FirstOrDefault();
            return record?.PassStoryIds?.OrderBy(storyId => storyId).ToList() ?? new List<int>();
        }

        private static List<int> RecordPassedActivityStory(long uid, int activityId, int sectionId, int storyId)
        {
            string id = ActivityStoryRecordKey(uid, activityId, sectionId);
            BossActivityStoryRecord record = ActivityBossStoryCollection.Find(row => row.Id == id).FirstOrDefault()
                ?? new BossActivityStoryRecord
                {
                    Id = id,
                    Uid = uid,
                    ActivityId = activityId,
                    SectionId = sectionId,
                    PassStoryIds = new List<int>()
                };
            record.PassStoryIds ??= new List<int>();
            if (!record.PassStoryIds.Contains(storyId))
            {
                record.PassStoryIds.Add(storyId);
                record.PassStoryIds.Sort();
                ActivityBossStoryCollection.ReplaceOne(
                    Builders<BossActivityStoryRecord>.Filter.Eq(row => row.Id, id),
                    record,
                    new ReplaceOptions { IsUpsert = true });
            }
            return record.PassStoryIds.ToList();
        }

        private static string ActivityRewardClaimKey(Session session, int activityId, int sectionId, int rewardId) =>
            $"boss-activity:{activityId}:{sectionId}:{session.player.PlayerData.Id}:{rewardId}";

        private static bool IsActivityRewardClaimed(Session session, int activityId, int sectionId, int rewardId)
        {
            string key = ActivityRewardClaimKey(session, activityId, sectionId, rewardId);
            return session.inventory.AppliedRewardClaims?.Contains(key, StringComparer.Ordinal) == true
                && session.character.AppliedRewardClaims?.Contains(key, StringComparer.Ordinal) == true;
        }

        internal static void PushActivityProgress(Session session, long completedStageId)
        {
            NotifyBossActivityData? data = BuildActivityLoginData(session);
            if (data is null)
                return;

            BossSectionTable? section = ActivityBossSections.Value
                .FirstOrDefault(row => row.Id == data.SectionId && row.ActivityId == data.ActivityId);
            if (section is not null && section.ChallengeId.Any(id => id > 0
                && ActivityBossChallenges.Value.TryGetValue(id, out BossChallengeTable? challenge)
                && challenge.StageId == completedStageId))
                session.SendPush(data);
        }

        internal static bool IsStage(uint stageId) => Stages.Value.ContainsKey(checked((int)stageId));

        internal static bool ApplyPreFight(
            Session session,
            PreFightRequest.PreFightRequestPreFightData request,
            PreFightResponse response)
        {
            int stageId = checked((int)request.StageId);
            int stageType = request.BossSingleStageType == 0 ? 1 : request.BossSingleStageType;
            if (!TryResolveFightStage(session.player.SimulatedBattlefield, stageId, stageType, out int sectionId, out BossSingleStageTable? stage)
                || stage is null)
                return false;

            List<int> characters = request.CardIds?
                .Where(id => id > 0)
                .Select(checkedId => checked((int)checkedId))
                .Distinct()
                .ToList() ?? [];
            if (stageType == 1)
            {
                if (characters.Count == 0
                    || characters.Any(characterId => session.character.Characters.All(character => character.Id != characterId)))
                    return false;

                SimulatedBattlefieldState state = session.player.SimulatedBattlefield;
                int stageStatus = DetermineStageStatus(state, stageId, characters);
                if (!CanConsumeAttempt(state, ResolveGrade(state.BossLevelType), characters, stageStatus))
                    return false;

                state.BossNormalStageTeams[sectionId] = characters.ToList();
                session.player.Save();
            }
            else if (stageType == 3)
            {
                int ignoredBuffGroup;
                List<int> ignoredFeatureIds;
                Dictionary<int, int> ignoredBuffChoices;
                if (!TryGetChallengeBuffGroup(request.BossSingleChallengeBuffGroup,
                    session.player.SimulatedBattlefield, out ignoredBuffGroup, out ignoredFeatureIds, out ignoredBuffChoices))
                    return false;
            }
            ApplyChallengeFeatureEvents(request, response.FightData, session.player.SimulatedBattlefield);

            session.PendingBossSingleScore = null;
            response.FightData.FightCheckType = 1;
            response.FightData.PassTimeLimit = stage.PassTimeLimit;
            return true;
        }

        internal static bool TryBuildFightSettle(
            Session session,
            FightSettleResult settle,
            out BossSingleFightResult? bossResult)
        {
            bossResult = null;
            Fight? fight = session.fight;
            if (fight is null || !IsStage(settle.StageId))
                return false;

            int stageId = checked((int)settle.StageId);
            int stageType = fight.PreFight.PreFightData.BossSingleStageType == 0
                ? 1
                : fight.PreFight.PreFightData.BossSingleStageType;
            if (!TryResolveFightStage(
                    session.player.SimulatedBattlefield,
                    stageId,
                    stageType,
                    out int sectionId,
                    out BossSingleStageTable? stage)
                || stage is null)
            {
                return false;
            }

            List<int> characters = fight.PreFight.PreFightData.CardIds?
                .Where(id => id > 0)
                .Select(id => checked((int)id))
                .Distinct()
                .ToList() ?? [];
            List<int> partners = characters
                .Select(characterId => session.character.Partners
                    .FirstOrDefault(partner => partner.CharacterId == characterId)?.Id ?? 0)
                .ToList();
            int levelType = stageType switch
            {
                2 => 4,
                3 => 9,
                4 => 8,
                _ => session.player.SimulatedBattlefield.BossLevelType
            };
            bossResult = CalculateFightResult(
                settle,
                stage,
                ResolveScoreRule(stageId),
                levelType,
                DetermineStageStatus(session.player.SimulatedBattlefield, stageId, characters));
            int pendingBuffGroup;
            List<int> pendingFeatureIds;
            Dictionary<int, int> pendingBuffChoices;
            _ = TryGetChallengeBuffGroup(fight.PreFight.PreFightData.BossSingleChallengeBuffGroup,
                session.player.SimulatedBattlefield, out pendingBuffGroup, out pendingFeatureIds, out pendingBuffChoices);
            int buffGroup = pendingBuffGroup;
            // "Current Progress +x%" in the client settlement: ScoreRate (1/100 %) of each selected Type 2 feature,
            // summed (XUiPanelFubenBossSingleChallengeModePreview / Settlement:_RefreshTotalScoreRate), applies to
            // the total Progress. The client does no rounding or score math; flooring is AscNet policy.
            long scoreRate = TableReaderV2.Parse<BossSingleChallengeFeatureTable>()
                .Where(row => row.Type == 2 && pendingFeatureIds.Contains(row.Id))
                .Sum(row => (long)(row.ScoreRate ?? 0));
            bossResult.TotalScore = checked((int)(bossResult.TotalScore + bossResult.TotalScore * scoreRate / 10000));
            session.CompleteBossSingleFight(new BossSinglePendingScore
            {
                StageId = stageId,
                StageType = stageType,
                IsWin = settle.IsWin && !settle.IsForceExit,
                SectionId = sectionId,
                BuffGroup = buffGroup,
                BuffChoices = pendingBuffChoices,
                Result = bossResult,
                Characters = characters,
                Partners = partners
            });
            return true;
        }

        internal static void CancelFight(Session session) => session.PendingBossSingleScore = null;

        // The client resolves a stage's current score from the record list first and only falls back to the generic
        // stage datum (XFubenBossSingleControl:GetBossStageScore), and that datum is shared with the codex lists.
        // Project a zero-valued entry for every current rotation stage without a genuine non-reset record, so the
        // rotation cards, the reset gating and the auto-fight preview read the period value directly instead of the
        // shared datum, without waiting for the datum to be restored.
        // Wire projection only: no record is persisted, StageDatum.Passed / BossHistory are untouched, genuine
        // records are preserved as-is, a reset stage keeps its retained best in BossStageRecords but is projected
        // like any other stage without a current record, and no stage id appears twice.
        // The synthetic entries are inert for the client: IsResetBtnEnable needs a positive current score, the
        // settlement's fallback returns once the current score is non-positive, and empty Characters/Partners keep
        // the team-change warning away.
        private static List<dynamic> BuildStageRecordList(SimulatedBattlefieldState state)
        {
            SortedDictionary<int, dynamic> entries = new();
            foreach (BossSingleStageRecordState record in state.BossStageRecords)
            {
                if (state.BossResetStageIds.Contains(record.StageId))
                    continue;
                entries[record.StageId] = (dynamic)new Dictionary<string, object>
                {
                    ["StageId"] = record.StageId,
                    ["Score"] = record.Score,
                    ["Characters"] = record.Characters.ToArray(),
                    ["IsUseAutoFight"] = record.IsUseAutoFight,
                    ["MaxScore"] = record.MaxScore,
                    ["MaxCharacters"] = record.MaxCharacters.ToArray(),
                    ["MaxPartners"] = record.MaxPartners.ToArray()
                };
            }

            foreach (int sectionId in state.BossList)
            {
                if (!HasCurrentSection(sectionId))
                    continue;
                foreach (int stageId in ResolveSection(sectionId).StageId)
                {
                    if (stageId <= 0 || entries.ContainsKey(stageId))
                        continue;
                    entries[stageId] = (dynamic)new Dictionary<string, object>
                    {
                        ["StageId"] = stageId,
                        ["Score"] = 0,
                        ["Characters"] = Array.Empty<int>(),
                        ["Partners"] = Array.Empty<int>(),
                        ["IsUseAutoFight"] = false,
                        ["MaxScore"] = 0,
                        ["MaxCharacters"] = Array.Empty<int>(),
                        ["MaxPartners"] = Array.Empty<int>()
                    };
                }
            }

            return entries.Values.ToList();
        }

        internal static NotifyFubenBossSingleData BuildLoginData(Player player, long? now = null)
        {
            if (Reconcile(player, now))
                player.Save();

            SimulatedBattlefieldState state = player.SimulatedBattlefield;
            BossSingleGradeTable? grade = state.BossLevelType > 0 ? ResolveGrade(state.BossLevelType) : null;
            (int LevelType, int SectionId, int FeatureGroupId)? challenge = ResolveChallengeData(state, grade);
            return new NotifyFubenBossSingleData
            {
                FubenBossSingleData = new()
                {
                    ActivityNo = state.BossActivityNo,
                    TotalScore = state.BossTotalScore,
                    MaxScore = state.BossMaxScore,
                    OldLevelType = state.BossOldLevelType,
                    LevelType = state.BossLevelType,
                    ChallengeCount = state.BossChallengeCount,
                    RemainTime = checked((uint)RemainingTime(now)),
                    AutoFightCount = state.BossAutoFightCount,
                    CharacterPoints = new Dictionary<int, int>(state.BossCharacterPoints),
                    HistoryList = state.BossHistory
                        .OrderBy(record => record.StageId)
                        .Select(record => (dynamic)new Dictionary<string, object>
                        {
                            ["StageId"] = record.StageId,
                            ["Score"] = record.Score,
                            ["Characters"] = record.Characters.ToArray(),
                            ["Partners"] = record.Partners.ToArray()
                        })
                        .ToList(),
                    RewardIds = state.BossClaimedRewardIds.OrderBy(id => id).Cast<dynamic>().ToList(),
                    RewardGroupId = grade?.RewardGroupId ?? 0,
                    RankPlatform = state.BossRankPlatform,
                    BossList = state.BossList.ToList(),
                    TrialStageInfoList = BuildStageScoreList(state.BossTrialScores),
                    BestiraryStageInfoList = BuildStageScoreList(state.BossBestiaryScores),
                    AfreshId = CurrentAfreshId,
                    ChallengeLevelType = challenge?.LevelType ?? 0,
                    ChallengeSectionId = challenge?.SectionId ?? 0,
                    ChallengeFeatureGroupId = challenge?.FeatureGroupId ?? 0,
                    ChallengeTotalScore = ChallengeDisplayTotal(state, challenge?.SectionId ?? 0),
                    ChallengeStageHistoryList = state.BossChallengeHistory
                        .OrderBy(record => record.StageId)
                        .Select(record => new NotifyFubenBossSingleData.NotifyFubenBossSingleDataChallengeStageHistory
                        {
                            StageId = record.StageId, Score = record.Score,
                            Characters = record.Characters.ToList(), Partners = record.Partners.ToList(),
                            BuffGroup = record.BuffGroup > 0
                                ? new Dictionary<string, object>
                                {
                                    ["BuffGroupId"] = record.BuffGroup,
                                    ["BuffChoices"] = new Dictionary<int, int>(record.BuffChoices)
                                }
                                : null
                        }).ToList(),
                    ChallengeDeleteRecordTime = checked((int)state.BossChallengeDeleteRecordTime),
                    IsResetOpen = true,
                    StageRecordList = BuildStageRecordList(state),
                    CurTotalScore = state.BossCurrentTotalScore,
                    NormalStageTeamInfos = state.BossNormalStageTeams
                        .OrderBy(entry => entry.Key)
                        .Select(entry => (dynamic)new Dictionary<string, object>
                        {
                            ["SectionId"] = entry.Key,
                            ["CharacterIds"] = entry.Value.ToArray()
                        })
                        .ToList()
                },
                BossListDict = state.BossLevelType == 0
                    ? state.BossListOptions.ToDictionary(entry => entry.Key, entry => entry.Value.ToList())
                    : null
            };
        }
        internal static IReadOnlyList<int> GetTierTypesForCommand(Session session)
        {
            int playerLevel = checked((int)session.player.PlayerData.Level);
            return Grades.Value
                .Where(row => row.AfreshId == CurrentAfreshId
                    && playerLevel >= row.MinPlayerLevel
                    && playerLevel <= row.MaxPlayerLevel)
                .Select(row => row.LevelType)
                .Distinct()
                .OrderBy(levelType => levelType)
                .ToArray();
        }

        // /ppc tier: switch the weekly tier (and with it the normal boss list) without the PreGradeType/score gate.
        internal static void SetTierFromCommand(Session session, int levelType)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            ReconcileLive(session, now, includeOwnershipSnapshot: false);
            Player player = session.player;
            SimulatedBattlefieldState state = player.SimulatedBattlefield;
            int playerLevel = checked((int)player.PlayerData.Level);
            BossSingleGradeTable? grade = Grades.Value.FirstOrDefault(row => row.LevelType == levelType
                && row.AfreshId == CurrentAfreshId
                && playerLevel >= row.MinPlayerLevel
                && playerLevel <= row.MaxPlayerLevel);
            if (grade is null)
                throw new CommandMessageCallbackException("That PPC LevelType is not valid for this activity and Commandant level. Use /ppc tiers to list valid IDs.");

            bool authorizedP2PGm = P2P.P2PBridge.IsEnabled && P2P.P2PBridge.IsLocalVerifiedGm;
            if (!authorizedP2PGm)
                SnapshotCleanBossTierIfNeeded(state, playerLevel);

            Dictionary<int, List<int>> options = BuildBossListOptions(state, playerLevel, state.BossActivityNo, levelType);
            if (!options.TryGetValue(levelType, out List<int>? bossList))
                throw new CommandMessageCallbackException($"PPC LevelType {levelType} has no available bosses in the current activity.");

            bool tierChanged = state.BossLevelType != levelType;
            state.BossListOptions = options;
            state.BossLevelType = levelType;
            state.BossList = bossList.ToList();
            if (tierChanged)
            {
                CarryOverClaimedScoreRewards(state, [levelType]);
                ArchiveCurrentRecords(state);
                state.BossStageRecords.Clear();
                state.BossResetStageIds.Clear();
                state.BossCharacterPoints.Clear();
                state.BossLastScoreTime = 0;
                session.PendingBossSingleScore = null;
            }
            if (state.BossActivityNo > 0)
            {
                state.BossNormalTaintedActivityNo = state.BossActivityNo;
                state.BossChallengeTaintedActivityNo = state.BossActivityNo;
            }
            if (authorizedP2PGm)
            {
                state.BossTierOverridden = false;
                if (grade.PreGradeType > 0)
                {
                    int currentOldGrade = state.BossOldLevelType > 0 ? ResolveGrade(state.BossOldLevelType).GradeType : 0;
                    if (currentOldGrade < grade.PreGradeType)
                    {
                        BossSingleGradeTable? prereq = Grades.Value
                            .Where(row => row.AfreshId == CurrentAfreshId
                                && playerLevel >= row.MinPlayerLevel
                                && playerLevel <= row.MaxPlayerLevel
                                && row.GradeType >= grade.PreGradeType)
                            .OrderBy(row => row.GradeType)
                            .FirstOrDefault();
                        if (prereq is not null)
                            state.BossOldLevelType = prereq.LevelType;
                    }
                    state.BossMaxScore = Math.Max(state.BossMaxScore, grade.NeedScore);
                }
                state.BossCleanActivityNo = state.BossActivityNo;
                state.BossCleanLevelType = state.BossLevelType;
                state.BossCleanOldLevelType = state.BossOldLevelType;
                state.BossCleanMaxScore = state.BossMaxScore;
            }
            else
            {
                state.BossTierOverridden = true;
            }
            RecalculateNormalTotals(state);
            player.Save();
            if (tierChanged
                && session.stage is not null
                && SyncCycleStageScores(state, session.stage) is { Count: > 0 } syncedStages)
            {
                session.stage.Save();
                session.SendPush(new NotifyStageData { StageList = syncedStages });
            }
            HydrateBossStages(session, sendPushes: true);
            session.SendPush(BuildLoginData(player, now));
        }

        // /ppc attempts <count|reset>, /ppc reset: set today's used challenge attempts (0 = all attempts available).
        internal static void SetChallengeAttemptsFromCommand(Session session, int attempts)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            ReconcileLive(session, now, includeOwnershipSnapshot: false);
            SimulatedBattlefieldState state = session.player.SimulatedBattlefield;
            if (state.BossLevelType <= 0)
                throw new CommandMessageCallbackException("PPC tier is not initialized. Use /ppc tiers and /ppc tier <LevelType> first.");

            BossSingleGradeTable grade = ResolveGrade(state.BossLevelType);
            int limit = CurrentChallengeLimit(grade, now);
            if (attempts < 0 || attempts > grade.WeekChallengeCount)
                throw new CommandMessageCallbackException($"PPC attempts must be between 0 and {grade.WeekChallengeCount} for this tier.");

            state.BossChallengeCount = attempts;
            state.BossChallengeResetDay = CurrentResetDay(now);
            if (state.BossActivityNo > 0)
            {
                state.BossNormalTaintedActivityNo = state.BossActivityNo;
                state.BossChallengeTaintedActivityNo = state.BossActivityNo;
            }
            session.player.Save();
            session.SendPush(BuildLoginData(session.player, now));
            throw new CommandMessageCallbackException($"PPC attempts used set to {attempts}/{limit} (today's limit).");
        }

        // /ppc codex reset: clear the Codex (Ultimate Zone / Current Threats) bests and restore the stage scores.
        internal static void ResetCodexScoresFromCommand(Session session)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            ReconcileLive(session, now, includeOwnershipSnapshot: false);
            SimulatedBattlefieldState state = session.player.SimulatedBattlefield;
            int[] stageIds = state.BossTrialScores.Keys.Concat(state.BossBestiaryScores.Keys).Distinct().ToArray();
            state.BossTrialScores.Clear();
            state.BossBestiaryScores.Clear();

            List<StageDatum> changedStages = [];
            foreach (int stageId in stageIds)
            {
                if (!session.stage.Stages.TryGetValue((uint)stageId, out StageDatum? datum))
                    continue;
                long expectedScore = ExpectedCycleStageScore(state, stageId);
                if (datum.Score == expectedScore)
                    continue;
                datum.Score = expectedScore;
                changedStages.Add(datum);
            }

            session.player.Save();
            if (changedStages.Count > 0)
            {
                session.stage.Save();
                session.SendPush(new NotifyStageData { StageList = changedStages });
            }
            session.SendPush(BuildLoginData(session.player, now));
            throw new CommandMessageCallbackException(
                $"PPC Codex boss scores reset: {stageIds.Length} stage record(s) cleared from Current Threats and Ultimate Zone.");
        }

        // Command view of the challenge grade: the one the current tier qualifies for (score not required,
        // so a selection can be made before the weekly score gate opens), else the lowest-requirement row.
        private static BossSingleChallengeGradeTable CommandIntensiveGrade(SimulatedBattlefieldState state)
        {
            BossSingleGradeTable? grade = state.BossLevelType > 0 ? ResolveGrade(state.BossLevelType) : null;
            return ChallengeGrades.Value
                    .Where(row => grade is not null && grade.GradeType >= row.NeedGradeType)
                    .OrderByDescending(row => row.LevelType)
                    .FirstOrDefault()
                ?? ChallengeGrades.Value
                    .OrderBy(row => row.NeedGradeType)
                    .ThenBy(row => row.LevelType)
                    .FirstOrDefault()
                ?? throw new CommandMessageCallbackException("No Intensive Battle grade exists in BossSingleChallengeGrade.");
        }

        private static string IntensiveBossName(int logicalSectionId) =>
            ResolveSection(logicalSectionId).StageId
                .Select(stageId => Stages.Value.GetValueOrDefault(stageId)?.BossName)
                .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name))
            ?? $"SectionId {logicalSectionId}";

        private static string ChallengeFeatureName(int featureId) =>
            ChallengeFeatures.Value.GetValueOrDefault(featureId)?.Name is { Length: > 0 } name ? name : $"Feature {featureId}";

        private static string DescribeFeatureGroup(BossSingleChallengeFeatureGroupTable group) =>
            string.Join(" / ", group.FeatureIds.Select(ChallengeFeatureName));

        private static string IntensiveLockStatus(SimulatedBattlefieldState state, BossSingleChallengeGradeTable challengeGrade)
        {
            string need = challengeGrade.NeedScore.ToString("N0", CultureInfo.InvariantCulture);
            if (state.BossLevelType <= 0)
                return $"Intensive Battle is locked: select a PPC tier first (/ppc tiers); it needs GradeType {challengeGrade.NeedGradeType} and a weekly total of {need}.";
            BossSingleGradeTable grade = ResolveGrade(state.BossLevelType);
            if (grade.GradeType < challengeGrade.NeedGradeType)
                return $"Intensive Battle is locked: tier LevelType {grade.LevelType} is GradeType {grade.GradeType}, it needs GradeType {challengeGrade.NeedGradeType}.";
            if (state.BossTotalScore < challengeGrade.NeedScore)
                return $"Intensive Battle is locked this week: PPC total {state.BossTotalScore.ToString("N0", CultureInfo.InvariantCulture)} / {need}. "
                    + "The selection is saved and appears once the total is reached.";
            return "Intensive Battle is unlocked.";
        }

        // Pins the weekly default into the selection fields when Intensive Battle is unlocked, exactly as
        // BuildLoginData does, so the command views report what the client is shown.
        private static SimulatedBattlefieldState ReconcileIntensiveView(Session session)
        {
            ReconcileLive(session);
            SimulatedBattlefieldState state = session.player.SimulatedBattlefield;
            _ = ResolveChallengeData(state, state.BossLevelType > 0 ? ResolveGrade(state.BossLevelType) : null);
            return state;
        }

        internal static string DescribeIntensiveForCommand(Session session)
        {
            SimulatedBattlefieldState state = ReconcileIntensiveView(session);
            BossSingleChallengeGradeTable challengeGrade = CommandIntensiveGrade(state);
            (int LogicalId, int TableId) section = IntensiveSections(challengeGrade).FirstOrDefault(candidate =>
                candidate.TableId == state.BossChallengeSelectedSection
                || candidate.LogicalId == state.BossChallengeSelectedSection);
            BossSingleChallengeFeatureGroupTable? featureGroup = ChallengeFeatureGroups.Value
                .FirstOrDefault(row => row.Id == state.BossChallengeSelectedFeatureGroup);

            StringBuilder text = new();
            text.AppendLine(section == default
                ? "Intensive boss: weekly default (picked when Intensive Battle unlocks)."
                : $"Intensive boss: {IntensiveBossName(section.LogicalId)} (SectionId {section.LogicalId}).");
            if (featureGroup is null)
                text.AppendLine("Weakness: weekly default (picked when Intensive Battle unlocks).");
            else
            {
                text.AppendLine($"Weakness: group {featureGroup.Id}");
                for (int index = 0; index < featureGroup.FeatureIds.Count; index++)
                {
                    string? desc = ChallengeFeatures.Value.GetValueOrDefault(featureGroup.FeatureIds[index])?.Desc;
                    text.AppendLine($"  Stage {index + 1}: {ChallengeFeatureName(featureGroup.FeatureIds[index])}"
                        + (string.IsNullOrWhiteSpace(desc) ? string.Empty : $" - {desc}"));
                }
            }
            text.Append(IntensiveLockStatus(state, challengeGrade));
            return text.ToString();
        }

        internal static string ListIntensiveBossesForCommand(Session session)
        {
            SimulatedBattlefieldState state = ReconcileIntensiveView(session);
            BossSingleChallengeGradeTable challengeGrade = CommandIntensiveGrade(state);
            List<(int LogicalId, int TableId)> sections = IntensiveSections(challengeGrade);
            if (sections.Count == 0)
                throw new CommandMessageCallbackException($"BossSingleGroup {challengeGrade.BossGroupId} has no current Intensive Battle sections.");
            StringBuilder text = new("Intensive Battle bosses (SectionId: name, * = selected):\n");
            foreach ((int logicalId, int tableId) in sections)
            {
                bool selected = state.BossChallengeSelectedSection == tableId || state.BossChallengeSelectedSection == logicalId;
                text.AppendLine($"{(selected ? "* " : "  ")}{logicalId}: {IntensiveBossName(logicalId)}");
            }
            text.Append("Use /ppc intensive boss <name|SectionId>.");
            return text.ToString();
        }

        internal static string ListIntensiveWeaknessesForCommand(Session session)
        {
            SimulatedBattlefieldState state = ReconcileIntensiveView(session);
            if (ChallengeFeatureGroups.Value.Count == 0)
                throw new CommandMessageCallbackException("BossSingleChallengeFeatureGroup has no usable weakness groups.");
            StringBuilder text = new("Intensive weaknesses (group: stage 1 / stage 2 / stage 3, * = selected):\n");
            foreach (BossSingleChallengeFeatureGroupTable group in ChallengeFeatureGroups.Value)
                text.AppendLine($"{(group.Id == state.BossChallengeSelectedFeatureGroup ? "* " : "  ")}{group.Id}: {DescribeFeatureGroup(group)}");
            text.Append("Use /ppc intensive weakness <group> (/ppc intensive shows the selected weakness details).");
            return text.ToString();
        }

        internal static void SetIntensiveBossFromCommand(Session session, string query)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            ReconcileLive(session, now, includeOwnershipSnapshot: false);
            SimulatedBattlefieldState state = session.player.SimulatedBattlefield;
            BossSingleChallengeGradeTable challengeGrade = CommandIntensiveGrade(state);
            (int LogicalId, int TableId) section = ResolveIntensiveBossQuery(IntensiveSections(challengeGrade), query);
            state.BossChallengeSelectedSection = section.TableId;
            if (state.BossActivityNo > 0)
                state.BossChallengeTaintedActivityNo = state.BossActivityNo;
            PushIntensiveSelection(session, now);
            throw new CommandMessageCallbackException(
                $"Intensive boss set to {IntensiveBossName(section.LogicalId)} (SectionId {section.LogicalId}). "
                + IntensiveLockStatus(state, challengeGrade));
        }

        internal static void SetIntensiveWeaknessFromCommand(Session session, int featureGroupId)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            ReconcileLive(session, now, includeOwnershipSnapshot: false);
            SimulatedBattlefieldState state = session.player.SimulatedBattlefield;
            BossSingleChallengeFeatureGroupTable group = ChallengeFeatureGroups.Value.FirstOrDefault(row => row.Id == featureGroupId)
                ?? throw new CommandMessageCallbackException(
                    $"Weakness group {featureGroupId} is not usable for Intensive Battle. Use /ppc intensive weaknesses.");
            state.BossChallengeSelectedFeatureGroup = group.Id;
            if (state.BossActivityNo > 0)
                state.BossChallengeTaintedActivityNo = state.BossActivityNo;
            PushIntensiveSelection(session, now);
            throw new CommandMessageCallbackException(
                $"Intensive weakness set to group {group.Id}: {DescribeFeatureGroup(group)}. "
                + IntensiveLockStatus(state, CommandIntensiveGrade(state)));
        }

        internal static void ResetIntensiveFromCommand(Session session)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            ReconcileLive(session, now, includeOwnershipSnapshot: false);
            SimulatedBattlefieldState state = session.player.SimulatedBattlefield;
            state.BossChallengeSelectedSection = 0;
            state.BossChallengeSelectedFeatureGroup = 0;
            PushIntensiveSelection(session, now);
            throw new CommandMessageCallbackException(
                "Intensive boss and weakness reset to the weekly default. " + IntensiveLockStatus(state, CommandIntensiveGrade(state)));
        }

        private static (int LogicalId, int TableId) ResolveIntensiveBossQuery(
            List<(int LogicalId, int TableId)> sections,
            string query)
        {
            string trimmed = query.Trim();
            if (int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out int sectionId))
            {
                (int LogicalId, int TableId) byId = sections.FirstOrDefault(candidate => candidate.LogicalId == sectionId);
                return byId != default
                    ? byId
                    : throw new CommandMessageCallbackException($"SectionId {sectionId} is not an Intensive Battle boss. Use /ppc intensive bosses.");
            }

            static string Key(string value) => new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
            string key = Key(trimmed);
            var named = sections.Select(section => (Section: section, Key: Key(IntensiveBossName(section.LogicalId)))).ToList();
            var matches = named.Where(entry => entry.Key == key).ToList();
            if (matches.Count == 0 && key.Length > 0)
                matches = named.Where(entry => entry.Key.Contains(key, StringComparison.Ordinal)).ToList();
            if (matches.Count == 1)
                return matches[0].Section;
            if (matches.Count == 0)
                throw new CommandMessageCallbackException($"No Intensive Battle boss matches \"{trimmed}\". Use /ppc intensive bosses.");
            throw new CommandMessageCallbackException($"\"{trimmed}\" matches several bosses: "
                + string.Join(", ", matches.Select(entry => $"{IntensiveBossName(entry.Section.LogicalId)} ({entry.Section.LogicalId})"))
                + ". Use the SectionId.");
        }

        // Persist the selection, add StageDatum rows for a newly selected section and push the boss data so an open
        // client refreshes XBossSingleChallenge (XFubenBossSingleAgency:OnNotifyFubenBossSingleData) without relogin.
        private static void PushIntensiveSelection(Session session, long now)
        {
            HydrateBossStages(session, sendPushes: true);
            session.player.Save();
            session.SendPush(BuildLoginData(session.player, now));
        }

        private static (int LevelType, int SectionId, int FeatureGroupId)? ResolveChallengeData(
            SimulatedBattlefieldState state,
            BossSingleGradeTable? normalGrade)
        {
            if (normalGrade is null || state.BossActivityNo <= 0)
                return null;

            BossSingleChallengeGradeTable? challengeGrade = ChallengeGrades.Value
                .Where(row => normalGrade.GradeType >= row.NeedGradeType
                    && state.BossTotalScore >= row.NeedScore)
                .OrderByDescending(row => row.LevelType)
                .FirstOrDefault();
            if (challengeGrade is null)
                return null;

            List<(int LogicalId, int TableId)> sections = IntensiveSections(challengeGrade);
            if (sections.Count == 0 || ChallengeFeatureGroups.Value.Count == 0)
                return null;

            // BossChallengeSelectedSection / BossChallengeSelectedFeatureGroup hold either a /ppc intensive
            // selection or the pinned weekly default; zero or a value outside the current tables means the
            // weekly StableHash default. ResetCycle clears the section at rollover.
            (int LogicalId, int TableId) weeklySection = WeeklyIntensiveSection(state, challengeGrade, sections);
            int weeklyFeatureGroup = WeeklyIntensiveFeatureGroup(state, challengeGrade);
            (int LogicalId, int TableId) selectedSection;
            int featureGroupId;
            if (P2P.P2PBridge.IsRestrictedCompetitiveCommandBlocked)
            {
                if (string.IsNullOrEmpty(P2P.P2PBridge.NodeId))
                    return (challengeGrade.LevelType, weeklySection.TableId, weeklyFeatureGroup);
                selectedSection = weeklySection;
                featureGroupId = weeklyFeatureGroup;
            }
            else
            {
                selectedSection = sections.FirstOrDefault(candidate =>
                    candidate.TableId == state.BossChallengeSelectedSection
                    || candidate.LogicalId == state.BossChallengeSelectedSection);
                if (selectedSection == default)
                    selectedSection = weeklySection;
                featureGroupId = ChallengeFeatureGroups.Value.Any(row => row.Id == state.BossChallengeSelectedFeatureGroup)
                    ? state.BossChallengeSelectedFeatureGroup : weeklyFeatureGroup;
            }
            state.BossChallengeSelectedSection = selectedSection.TableId;
            state.BossChallengeSelectedFeatureGroup = featureGroupId;
            return (challengeGrade.LevelType, selectedSection.TableId, featureGroupId);
        }

        private static List<(int LogicalId, int TableId)> IntensiveSections(BossSingleChallengeGradeTable challengeGrade) =>
            Groups.Value.TryGetValue(challengeGrade.BossGroupId, out BossSingleGroupTable? group)
                ? group.SectionId
                    .Where(HasCurrentSection)
                    .Select(logicalId => (logicalId, ResolveSection(logicalId).Id))
                    .ToList()
                : [];

        private static (int LogicalId, int TableId) WeeklyIntensiveSection(
            SimulatedBattlefieldState state,
            BossSingleChallengeGradeTable challengeGrade,
            List<(int LogicalId, int TableId)> sections) =>
            sections[checked((int)(StableHash(
                $"{state.BossActivityNo}:{challengeGrade.LevelType}:{challengeGrade.BossGroupId}") % (uint)sections.Count))];

        // The weekly hash still runs over every usable group, so excluding a group only moves the
        // players who landed on it (to the next offered group); everyone else keeps this week's pick.
        private static int WeeklyIntensiveFeatureGroup(
            SimulatedBattlefieldState state,
            BossSingleChallengeGradeTable challengeGrade)
        {
            List<BossSingleChallengeFeatureGroupTable> usable = UsableFeatureGroups.Value;
            HashSet<int> offered = ChallengeFeatureGroups.Value.Select(row => row.Id).ToHashSet();
            int start = checked((int)(StableHash(
                $"{state.BossActivityNo}:{challengeGrade.LevelType}:feature") % (uint)usable.Count));
            for (int step = 0; step < usable.Count; step++)
            {
                int id = usable[(start + step) % usable.Count].Id;
                if (offered.Contains(id))
                    return id;
            }
            throw new InvalidDataException("BossSingleChallengeFeatureGroup has no consistent weakness group.");
        }

        private static int ChallengeDisplayTotal(SimulatedBattlefieldState state, int sectionId)
        {
            if (sectionId <= 0) return 0;
            HashSet<int> stageIds = ResolveChallengeSection(sectionId).StageId.ToHashSet();
            return state.BossChallengeHistory
                .Where(record => stageIds.Contains(record.StageId))
                .Sum(record => record.Score);
        }

        private static int ChallengeRankTotal(SimulatedBattlefieldState state, int levelType)
        {
            if (levelType <= 0) return 0;
            int take = ChallengeGrades.Value.FirstOrDefault(row => row.LevelType == levelType)?.RankStageNum ?? 0;
            // Records of another boss (kept after a /ppc intensive boss switch) do not count toward the current one.
            HashSet<int>? stageIds = Sections.Value
                .FirstOrDefault(row => row.Id == state.BossChallengeSelectedSection && row.AfreshId == CurrentAfreshId)?
                .StageId.Where(stageId => stageId > 0).ToHashSet();
            if (stageIds is not null && !stageIds.IsSubsetOf(ChallengeStageIds.Value))
                stageIds = null;
            return state.BossChallengeHistory
                .Where(record => stageIds is null || stageIds.Contains(record.StageId))
                .OrderByDescending(record => record.Score).Take(take).Sum(record => record.Score);
        }

        private static bool TryGetChallengeBuffGroup(
            object? value,
            SimulatedBattlefieldState state,
            out int buffGroup,
            out List<int> featureIds,
            out Dictionary<int, int> buffChoices)
        {
            buffGroup = 0;
            featureIds = [];
            buffChoices = new();
            if (value is null) return false;

            object? raw = value is int direct ? direct
                : value is IDictionary<string, object> strings
                    ? strings.FirstOrDefault(entry => string.Equals(entry.Key, "BuffGroup", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(entry.Key, "BuffGroupId", StringComparison.OrdinalIgnoreCase)).Value
                    : value is IDictionary<object, object> map
                        ? map.FirstOrDefault(entry => string.Equals(Convert.ToString(entry.Key), "BuffGroup", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(Convert.ToString(entry.Key), "BuffGroupId", StringComparison.OrdinalIgnoreCase)).Value
                        : null;
            try { buffGroup = Convert.ToInt32(raw, CultureInfo.InvariantCulture); }
            catch { return false; }

            var challenge = ResolveChallengeData(state, state.BossLevelType > 0 ? ResolveGrade(state.BossLevelType) : null);
            if (challenge is null || challenge.Value.FeatureGroupId <= 0) return false;
            BossSingleChallengeFeatureGroupTable? group = ChallengeFeatureGroups.Value
                .SingleOrDefault(row => row.Id == challenge.Value.FeatureGroupId);
            int pairingIndex = group?.BuffGroupIds.IndexOf(buffGroup) ?? -1;
            if (group is null || pairingIndex < 0 || pairingIndex >= group.FeatureIds.Count)
                return false;
            featureIds.Add(group.FeatureIds[pairingIndex]);

            object? choices = value switch
            {
                IDictionary<string, object> stringChoices => stringChoices.FirstOrDefault(entry =>
                    string.Equals(entry.Key, "BuffChoices", StringComparison.OrdinalIgnoreCase)).Value,
                IDictionary<object, object> objectChoices => objectChoices.FirstOrDefault(entry =>
                    string.Equals(Convert.ToString(entry.Key), "BuffChoices", StringComparison.OrdinalIgnoreCase)).Value,
                _ => null
            };
            if (choices is null) return true;
            if (choices is not System.Collections.IDictionary choiceMap)
                return false;
            IEnumerable<KeyValuePair<object, object>> choiceEntries = choiceMap.Keys
                .Cast<object>()
                .Select(key => new KeyValuePair<object, object>(key, choiceMap[key]!));
            int selectedBuffGroup = buffGroup;
            List<BossSingleChallengeBuffGroupTable> buffRows = TableReaderV2
                .Parse<BossSingleChallengeBuffGroupTable>()
                .Where(row => row.BuffGroupId == selectedBuffGroup)
                .ToList();
            foreach ((object key, object selectedIndexValue) in choiceEntries)
            {
                if (!int.TryParse(Convert.ToString(key, CultureInfo.InvariantCulture), out int index)
                    || !int.TryParse(Convert.ToString(selectedIndexValue, CultureInfo.InvariantCulture), out int selectedIndex))
                    return false;
                BossSingleChallengeBuffGroupTable? row = buffRows.SingleOrDefault(candidate => candidate.Index == index);
                if (row is null || selectedIndex <= 0 || selectedIndex > row.Buff.Count)
                    return false;
                int selectedFeatureId = row.Buff[selectedIndex - 1];
                if (selectedFeatureId <= 0) return false;
                buffChoices[index] = selectedIndex;
                featureIds.Add(selectedFeatureId);
            }
            return true;
        }

        private static void ApplyChallengeFeatureEvents(
            PreFightRequest.PreFightRequestPreFightData request,
            PreFightResponse.PreFightResponseFightData fightData,
            SimulatedBattlefieldState state)
        {
            if (request.BossSingleStageType != 3) return;
            if (!TryGetChallengeBuffGroup(request.BossSingleChallengeBuffGroup, state,
                out int selectedBuffGroup, out List<int> featureIds, out Dictionary<int, int> _))
                return;
            foreach (int featureId in featureIds)
            {
                BossSingleChallengeFeatureTable? feature = TableReaderV2.Parse<BossSingleChallengeFeatureTable>()
                    .FirstOrDefault(row => row.Id == featureId);
                if (feature?.FightEventIds > 0) fightData.EventIds.Add(feature.FightEventIds);
            }
        }

        internal static NotifyBossActivityData? BuildActivityLoginData(Session session, DateTimeOffset? now = null)
        {
            DateTimeOffset effectiveNow = now ?? DateTimeOffset.UtcNow;
            BossActivityTable? activity = ActivityBossActivities.Value
                .Where(candidate => candidate.ActivityTimeId is > 0
                    && ActivityScheduleService.IsOpen(candidate.ActivityTimeId.Value, effectiveNow))
                .OrderByDescending(candidate => candidate.Id)
                .FirstOrDefault();
            if (activity is null)
                return null;

            long playerLevel = session.player.PlayerData.Level;
            BossSectionTable? section = ActivityBossSections.Value
                .Where(candidate => candidate.ActivityId == activity.Id
 
                    && candidate.MinLevel <= playerLevel
                    && candidate.MaxLevel >= playerLevel)
                .OrderBy(candidate => candidate.OrderId)
                .ThenBy(candidate => candidate.Id)
                .FirstOrDefault();
            if (section is null)
                return null;

            List<int> stageIds = new();
            foreach (int challengeId in section.ChallengeId.Where(id => id > 0))
            {
                if (!ActivityBossChallenges.Value.TryGetValue(challengeId, out BossChallengeTable? challenge)
                    || challenge.StageId <= 0)
                    return null;

                stageIds.Add(challenge.StageId);
            }

            Dictionary<long, StageDatum> persistedStages = session.stage.Stages;
            int schedule = 0;
            foreach (int stageId in stageIds)
            {
                if (!persistedStages.TryGetValue(stageId, out StageDatum? stage) || !stage.Passed)
                    break;

                schedule++;
            }

            return new NotifyBossActivityData
            {
                ActivityId = activity.Id,
                SectionId = section.Id,
                Schedule = schedule,
                PassStoryIds = GetPassedActivityStoryIds(session.player.PlayerData.Id, activity.Id, section.Id),
                StarRewardIds = section.StarRewardId
                    .Where(id => id > 0 && IsActivityRewardClaimed(session, activity.Id, section.Id, id))
                    .Select(id => (dynamic)id).ToList(),
                StageStarInfos = stageIds.Select(stageId =>
                {
                    persistedStages.TryGetValue(stageId, out StageDatum? stage);
                    return (dynamic)new Dictionary<string, object>
                    {
                        ["StageId"] = stageId,
                        ["StarsMark"] = checked((int)(stage?.StarsMark ?? 0))
                    };
                }).ToList(),
                DifficultyScoreRecord = stageIds
                    .Where(stageId => persistedStages.TryGetValue(stageId, out _))
                    .ToDictionary(stageId => stageId, stageId => checked((int)persistedStages[stageId].Score))
            };
        }

        internal static void PrepareLogin(Session session) =>
            PrepareLoginAt(session, DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        internal static void PrepareLoginAt(Session session, long reconcileNow)
        {
            int previousActivity = session.player.SimulatedBattlefield?.BossActivityNo ?? 0;
            int currentActivity = CurrentActivity(reconcileNow);
            PersistStageOwnershipReconciliation(session, currentActivity, reconcileNow);
            bool rolledOver = previousActivity != 0 && previousActivity != currentActivity;
            if (rolledOver)
                session.PendingBossSingleScore = null;
            if (Reconcile(session.player, reconcileNow))
                session.player.Save();
            SimulatedBattlefieldState state = session.player.SimulatedBattlefield
                ?? throw new InvalidOperationException("Boss Single state missing after login reconciliation.");
            if (SyncCycleStageScores(state, session.stage).Count > 0)
                session.stage.Save();
            HydrateBossStages(session, sendPushes: false);
        }

        private static void ClaimRewards(Session session, int packetId, int? requestedId)
        {
            long reconcileNow = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            ReconcileLive(session, reconcileNow, includeOwnershipSnapshot: false);
            SimulatedBattlefieldState state = session.player.SimulatedBattlefield;
            BossSingleGradeTable grade = ResolveGrade(state.BossLevelType);
            List<BossSingleScoreRewardTable> eligible = ScoreRewards.Value
                .Where(row => row.LevelType == state.BossLevelType
                    && row.RewardGroupId == grade.RewardGroupId
                    && row.Score <= state.BossTotalScore
                    && !state.BossClaimedRewardIds.Contains(row.Id)
                    && (requestedId is null || row.Id == requestedId.Value))
                .ToList();
            if (requestedId is not null && eligible.Count != 1)
            {
                session.SendResponse(new BossSingleGetRewardResponse { Code = 1 }, packetId);
                return;
            }

            HashSet<int> rewardIds = eligible.Select(row => row.Id).ToHashSet();
            List<RewardGoodsTable> goods = ScoreRewardGoods.Value
                .Where(row => rewardIds.Contains(row.ScoreRewardId))
                .Select(row => new RewardGoodsTable
                {
                    Id = row.GoodsId,
                    TemplateId = row.TemplateId,
                    Count = row.Count
                })
                .ToList();
            if (eligible.Count > 0 && goods.Count == 0)
                throw new InvalidDataException($"Pain Cage reward rows {string.Join(",", rewardIds)} resolve to no goods.");

            RewardApplicationResult rewardResult = RewardHandler.ApplyRewards(goods, session);
            state.BossClaimedRewardIds.AddRange(eligible.Select(row => row.Id));
            state.BossClaimedRewardIds = state.BossClaimedRewardIds.Distinct().OrderBy(id => id).ToList();
            session.inventory.Save();
            session.character.Save();
            session.player.Save();
            rewardResult.SendPushes(session);
            session.SendPush(BuildLoginData(session.player, reconcileNow));
            if (requestedId is null)
            {
                session.SendResponse(new BossSingleGetAllRewardResponse
                {
                    Code = 0,
                    RewardGoodsList = rewardResult.RewardGoods
                }, packetId);
            }
            else
            {
                session.SendResponse(new BossSingleGetRewardResponse
                {
                    Code = 0,
                    RewardGoodsList = rewardResult.RewardGoods
                }, packetId);
            }
        }

        private static bool TryCommitScore(
            Session session,
            BossSinglePendingScore pending,
            bool isAutoFight,
            out StageDatum? stageData) =>
            TryCommitScore(session, pending, isAutoFight, out stageData, historyTainted: false);

        private static bool TryCommitScore(
            Session session,
            BossSinglePendingScore pending,
            bool isAutoFight,
            out StageDatum? stageData,
            bool historyTainted)
        {
            stageData = null;
            SimulatedBattlefieldState state = session.player.SimulatedBattlefield;
            if (!TryResolveFightStage(state, pending.StageId, pending.StageType, out int sectionId, out _))
                return false;
            if (pending.StageType == 2 || pending.StageType == 4)
            {
                Dictionary<int, int> scores = pending.StageType == 2 ? state.BossTrialScores : state.BossBestiaryScores;
                scores[pending.StageId] = Math.Max(scores.GetValueOrDefault(pending.StageId), pending.Result.TotalScore);
                TaskModule.RecordBossSectionScore(session, sectionId,
                    ResolveSection(sectionId, currentOnly: false).StageId
                        .Where(stageId => stageId > 0).Distinct()
                        .Sum(stageId => scores.GetValueOrDefault(stageId)));
                // Codex clears are recorded in BossTrialScores/BossBestiaryScores: stageType 2 is the codex
                // "Ultimate Zone" list, stageType 4 the codex "Current Threats" list, whose stage ids are the same
                // as the current Ultimate rotation's. Each mode's best is also what the client's non-Trial
                // settlement compares against, because XUiFubenBossSingleSettlement:GetMyTotalHistory only
                // special-cases Trial and otherwise reads the generic stage datum. Expose the mode best here so a
                // lower run cannot look like a new record; the period sync restores the cycle value on the next
                // rotation request and the cycle totals stay record-based.
                stageData = UpdateStageDatumScore(session, pending.StageId, scores[pending.StageId]);
                session.stage.Save();
                session.player.Save();
                return true;
            }
            if (pending.StageType == 3)
            {
                BossSingleChallengeHistoryRecordState? challengeRecord = state.BossChallengeHistory.Find(value => value.StageId == pending.StageId);
                if (challengeRecord is null)
                {
                    challengeRecord = new BossSingleChallengeHistoryRecordState { StageId = pending.StageId };
                    state.BossChallengeHistory.Add(challengeRecord);
                }
                if (pending.Result.TotalScore > challengeRecord.Score)
                {
                    challengeRecord.Score = pending.Result.TotalScore;
                    challengeRecord.Characters = pending.Characters.ToList();
                    challengeRecord.Partners = pending.Partners.ToList();
                    challengeRecord.BuffGroup = pending.BuffGroup;
                    challengeRecord.BuffChoices = new(pending.BuffChoices);
                    state.BossLastScoreTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                }
                List<string> challengeViolations = CompetitiveLegitimacy.ValidateDeployedTeam(
                    session, pending.Characters.Where(id => id > 0).Select(id => (uint)id));
                if (!P2P.P2PBridge.IsEnabled || !IsUsingWeeklyDefaultIntensive(state) || challengeViolations.Count > 0)
                {
                    if (challengeViolations.Count > 0)
                        session.log.Warn($"Intensive PPC P2P publish suppressed (over-cap build; run /p2p check or /p2p sanitize): {challengeViolations[0]}");
                    state.BossChallengeTaintedActivityNo = state.BossActivityNo;
                }
                stageData = UpdateStageDatum(session, pending, challengeRecord.Score);
                session.player.Save();
                return true;
            }
            if (pending.StageType != 1)
                return false;
            BossSingleGradeTable grade = ResolveGrade(state.BossLevelType);
            bool wasChallengeUnlocked = ResolveChallengeData(state, grade) is not null;
            int stageStatus = DetermineStageStatus(state, pending.StageId, pending.Characters);
            if (!CanConsumeAttempt(state, grade, pending.Characters, stageStatus))
                return false;
            ConsumeAttempt(state, pending.Characters, stageStatus);

            BossSingleStageRecordState? record = state.BossStageRecords.Find(value => value.StageId == pending.StageId);
            if (record is null)
            {
                record = new BossSingleStageRecordState { StageId = pending.StageId };
                state.BossStageRecords.Add(record);
            }
            record.Score = pending.Result.TotalScore;
            record.Characters = pending.Characters.ToList();
            record.IsUseAutoFight = isAutoFight;
            if (pending.Result.TotalScore > record.MaxScore)
            {
                record.MaxScore = pending.Result.TotalScore;
                record.MaxCharacters = pending.Characters.ToList();
                record.MaxPartners = pending.Partners.ToList();
            }
            // BossHistory is the prior-period Auto Clear source; current scores become history only at rollover.

            state.BossResetStageIds.Remove(pending.StageId);
            state.BossNormalStageTeams[pending.SectionId] = pending.Characters.ToList();
            List<string> normalViolations = CompetitiveLegitimacy.ValidateDeployedTeam(
                session, pending.Characters.Where(id => id > 0).Select(id => (uint)id));
            if (!P2P.P2PBridge.IsEnabled || historyTainted || normalViolations.Count > 0)
            {
                if (normalViolations.Count > 0)
                    session.log.Warn($"Normal PPC P2P publish suppressed (over-cap build; run /p2p check or /p2p sanitize): {normalViolations[0]}");
                state.BossNormalTaintedActivityNo = state.BossActivityNo;
                if (!wasChallengeUnlocked || !P2P.P2PBridge.IsEnabled)
                    state.BossChallengeTaintedActivityNo = state.BossActivityNo;
            }
            RecalculateNormalTotals(state);
            TaskModule.RecordBossSectionScore(session, sectionId,
                ResolveSection(sectionId).StageId.Where(stageId => stageId > 0).Distinct().Sum(stageId =>
                    state.BossStageRecords.Find(value => value.StageId == stageId)?.Score ?? 0));
            state.BossLastScoreTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            stageData = UpdateStageDatum(session, pending, record.MaxScore);
            session.stage.Save();
            return true;
        }

        private static bool RecalculateNormalTotals(SimulatedBattlefieldState state)
        {
            IEnumerable<BossSingleStageRecordState> activeRecords = state.BossStageRecords;
            if (state.BossList is { Count: > 0 })
            {
                HashSet<int> activeStages = new();
                foreach (int sectionId in state.BossList)
                {
                    if (sectionId <= 0)
                        continue;
                    try
                    {
                        activeStages.UnionWith(ResolveSection(sectionId, false).StageId.Where(id => id > 0));
                    }
                    catch (InvalidDataException)
                    {
                    }
                }
                if (activeStages.Count > 0)
                    activeRecords = activeRecords.Where(value => activeStages.Contains(value.StageId));
            }
            long currentTotalLong = activeRecords.Sum(value => (long)Math.Max(0, value.Score));
            long totalLong = activeRecords.Sum(value => (long)Math.Max(0, value.MaxScore));
            int currentTotal = (int)Math.Min(int.MaxValue, currentTotalLong);
            int total = (int)Math.Min(int.MaxValue, totalLong);
            bool changed = state.BossCurrentTotalScore != currentTotal
                || state.BossTotalScore != total;
            state.BossCurrentTotalScore = currentTotal;
            state.BossTotalScore = total;
            return changed;
        }

        // The persisted stage datum is the stage's own best score, not a period value: the settlement history
        // (XUiFubenBossSingleSettlement:GetMyTotalHistory reads it for every non-Trial mode, and the codex catalogs
        // share the rotation's stage ids) and the challenge feature panel read that field directly, and a period-only
        // value would blank the history a codex save just published - the new-record prompt the review flagged.
        // The rotation cards, the reset gating and the auto-fight preview read StageRecordList instead
        // (BuildStageRecordList), so a codex best parked here cannot surface as a period score.
        // The reset mark clears the period part only; the codex/challenge bests survive it.
        private static int ExpectedCycleStageScore(SimulatedBattlefieldState state, int stageId)
        {
            int period = state.BossResetStageIds.Contains(stageId)
                ? 0
                : state.BossStageRecords.Find(record => record.StageId == stageId)?.MaxScore ?? 0;
            int codex = Math.Max(
                state.BossTrialScores.GetValueOrDefault(stageId),
                state.BossBestiaryScores.GetValueOrDefault(stageId));
            int challenge = state.BossChallengeHistory.Find(record => record.StageId == stageId)?.Score ?? 0;
            return Math.Max(period, Math.Max(codex, challenge));
        }

        private static List<StageDatum> SyncCycleStageScores(SimulatedBattlefieldState state, Stage persistedStages)
        {
            List<StageDatum>? changed = null;
            foreach (int stageId in CycleStageIds.Value)
            {
                if (!persistedStages.Stages.TryGetValue(stageId, out StageDatum? datum) || datum is null)
                    continue;

                int expected = ExpectedCycleStageScore(state, stageId);
                if (datum.Score == expected)
                    continue;

                datum.Score = expected;
                (changed ??= new()).Add(datum);
            }

            return changed ?? new();
        }


        private static StageDatum UpdateStageDatumScore(Session session, int stageId, int bestScore)
        {
            uint key = checked((uint)stageId);
            bool exists = session.stage.Stages.TryGetValue(key, out StageDatum? stage);
            stage ??= NewStageDatum(stageId);
            stage.Score = Math.Max(stage.Score, bestScore);
            if (!exists)
                session.stage.AddStage(stage);
            return stage;
        }
        private static StageDatum UpdateStageDatum(Session session, BossSinglePendingScore pending, int bestScore)
        {
            uint stageId = checked((uint)pending.StageId);
            bool exists = session.stage.Stages.TryGetValue(stageId, out StageDatum? stage);
            stage ??= NewStageDatum(pending.StageId);
            bool newBest = bestScore > stage.Score;
            stage.Passed = true;
            stage.Score = Math.Max(stage.Score, bestScore);
            stage.PassTimesTotal = Math.Max(1, stage.PassTimesTotal);
            stage.LastPassTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            stage.LastRecordTime = pending.Result.FightTime;
            stage.LastCardIds = pending.Characters.Select(id => (long)id).ToList();
            if (newBest)
            {
                stage.BestRecordTime = pending.Result.FightTime;
                stage.BestCardIds = pending.Characters.Select(id => (long)id).ToList();
            }
            if (!exists)
                session.stage.AddStage(stage);
            return stage;
        }

        private static BossSingleFightResult CalculateFightResult(
            FightSettleResult settle,
            BossSingleStageTable stage,
            BossSingleScoreRuleTable rule,
            int levelType,
            int stageStatus)
        {
            int coefficientIndex = Math.Clamp(levelType - 1, 0, rule.BossLoseHp.Count - 1);
            double bossStep = Coefficient(rule.BossLoseHp, coefficientIndex);
            double bossPoints = rule.BossLoseHpScore[coefficientIndex];
            double timeCoefficient = Coefficient(rule.LeftTimeScore, coefficientIndex);
            double hpCoefficient = Coefficient(rule.CharLeftHpSocre, coefficientIndex);

            NpcHp? boss = settle.NpcHpInfo?.Values
                .Where(npc => npc.Type == 2)
                .OrderByDescending(npc => AttributeValue(npc, "MaxValue"))
                .FirstOrDefault()
                ?? settle.NpcHpInfo?.Values
                    .Where(npc => npc.Type == 3)
                    .OrderByDescending(npc => AttributeValue(npc, "MaxValue"))
                    .FirstOrDefault();
            double bossMaximumHp = boss is null ? 0 : AttributeValue(boss, "MaxValue");
            double bossCurrentHp = boss is null ? 0 : AttributeValue(boss, "Value");
            double bossLostHp = Math.Max(0, bossMaximumHp - bossCurrentHp);
            double bossLostRatio = bossMaximumHp <= 0
                ? (settle.IsWin ? 1d : 0d)
                : Math.Clamp(bossLostHp / bossMaximumHp, 0d, 1d);
            int bossDamagePer = checked((int)Math.Floor(bossLostRatio * 100d));
            int bossScore = ScoreBySteps(bossLostRatio, bossStep, bossPoints, stage.BossLoseHpScore);
            int passTime = Math.Max(1, stage.PassTimeLimit);
            int timeLeft = Math.Clamp(checked((int)settle.LeftTime), 0, passTime);
            // Retail: Chiko Chaos (coefficient 1.0, cap 90000, limit 300) with 288 s left scored 82944 = 288² × 1.0.
            // In the 4.8 tables every stage's LeftTimeScore cap equals either limit² × coefficient (tiers 4, 8, 9) or
            // limit × coefficient (the other tiers). The squared law is retail-observed; using the linear law where
            // the cap fits it is AscNet policy until a retail result for those tiers is available.
            bool squaredLaw = Math.Abs((double)passTime * passTime * timeCoefficient - stage.LeftTimeScore) < 0.5;
            double timeUnits = squaredLaw ? (double)timeLeft * timeLeft : timeLeft;
            int timeScore = Math.Min(stage.LeftTimeScore, checked((int)Math.Floor(timeUnits * timeCoefficient)));

            List<double> characterHp = settle.NpcHpInfo?.Values
                .Where(npc => npc.Type == 1)
                .Select(npc =>
                {
                    double maximum = AttributeValue(npc, "MaxValue");
                    return maximum > 0 ? Math.Clamp(AttributeValue(npc, "Value") * 100d / maximum, 0, 100) : 0;
                })
                .ToList() ?? [];
            int hpLeftPer = characterHp.Count == 0 ? 0 : checked((int)Math.Floor(characterHp.Average()));
            int hpVariableScore = Math.Min(stage.LeftHpScore, checked((int)Math.Floor(hpLeftPer * hpCoefficient)));
            int maxHpScore = checked(rule.BaseScore + stage.LeftHpScore);
            int hpScore = checked(rule.BaseScore + hpVariableScore);
            int totalScore = Math.Min(
                checked(stage.Score + rule.BaseScore),
                checked(bossScore + timeScore + hpScore));
            int activeFrames = checked((int)Math.Max(
                0,
                settle.SettleFrame - settle.StartFrame - settle.PauseFrame));

            return new BossSingleFightResult
            {
                FightTime = Math.Clamp(activeFrames / FightFramesPerSecond, 0, passTime),
                BossDamagePer = bossDamagePer,
                BossDamageScore = bossScore,
                MaxBossDamageScore = stage.BossLoseHpScore,
                TimeLeft = timeLeft,
                TimeScore = timeScore,
                MaxTimeScore = stage.LeftTimeScore,
                HpLeftPer = hpLeftPer,
                HpScore = hpScore,
                MaxHpScore = maxHpScore,
                TotalScore = totalScore,
                StageStatus = stageStatus
            };
        }

        private static void SnapshotCleanBossTierIfNeeded(SimulatedBattlefieldState state, int playerLevel)
        {
            if (state.BossTierOverridden)
                return;
            Dictionary<int, List<int>> legitimateOptions = state.BossActivityNo > 0
                ? BuildBossListOptions(state, playerLevel, state.BossActivityNo)
                : new();
            state.BossCleanActivityNo = state.BossActivityNo;
            state.BossCleanOldLevelType = state.BossOldLevelType > 0 ? state.BossOldLevelType : ResolveInitialLevelType(playerLevel);
            state.BossCleanMaxScore = Math.Max(0, state.BossMaxScore);
            state.BossCleanLevelType = state.BossLevelType > 0 && legitimateOptions.ContainsKey(state.BossLevelType)
                ? state.BossLevelType
                : 0;
        }

        internal static void MarkRawOfflineEdit(Player referencePlayer, SimulatedBattlefieldState? before, SimulatedBattlefieldState after)
        {
            int playerLevel = checked((int)referencePlayer.PlayerData.Level);
            if (before is not null && !before.BossTierOverridden)
            {
                Dictionary<int, List<int>> legitimate = before.BossActivityNo > 0
                    ? BuildBossListOptions(before, playerLevel, before.BossActivityNo)
                    : new();
                after.BossCleanActivityNo = before.BossActivityNo;
                after.BossCleanOldLevelType = before.BossOldLevelType > 0 ? before.BossOldLevelType : ResolveInitialLevelType(playerLevel);
                after.BossCleanMaxScore = Math.Max(0, before.BossMaxScore);
                after.BossCleanLevelType = before.BossLevelType > 0 && legitimate.ContainsKey(before.BossLevelType)
                    ? before.BossLevelType
                    : 0;
            }
            else if (before is not null && before.BossTierOverridden)
            {
                after.BossCleanActivityNo = before.BossCleanActivityNo;
                after.BossCleanOldLevelType = before.BossCleanOldLevelType;
                after.BossCleanMaxScore = before.BossCleanMaxScore;
                after.BossCleanLevelType = before.BossCleanLevelType;
            }
            else
            {
                after.BossCleanActivityNo = 0;
                after.BossCleanOldLevelType = ResolveInitialLevelType(playerLevel);
                after.BossCleanMaxScore = 0;
                after.BossCleanLevelType = 0;
            }

            if (after.BossHistory is { Count: > 0 })
            {
                foreach (BossSingleHistoryRecordState record in after.BossHistory)
                {
                    BossSingleHistoryRecordState? prev = before?.BossHistory?.Find(r => r.StageId == record.StageId);
                    if (prev is null || prev.IsTainted || record.Score > prev.Score)
                        record.IsTainted = true;
                }
            }

            after.BossTierOverridden = true;
            if (after.BossActivityNo > 0)
            {
                after.BossNormalTaintedActivityNo = after.BossActivityNo;
                after.BossChallengeTaintedActivityNo = after.BossActivityNo;
            }
        }

        private static bool IsLegitimateP2PBossTier(SimulatedBattlefieldState state, int playerLevel)
        {
            if (state.BossTierOverridden || state.BossActivityNo <= 0)
                return false;
            Dictionary<int, List<int>> legitimateOptions = BuildBossListOptions(state, playerLevel, state.BossActivityNo);
            return (state.BossLevelType == 0 || legitimateOptions.ContainsKey(state.BossLevelType))
                && state.BossListOptions.Keys.All(legitimateOptions.ContainsKey);
        }

        private static bool HasAnyNormalBossCycleScore(SimulatedBattlefieldState state) =>
            state.BossTotalScore > 0
            || state.BossCurrentTotalScore > 0
            || (state.BossStageRecords is { Count: > 0 }
                && state.BossStageRecords.Any(record => record.Score > 0 || record.MaxScore > 0));

        private static bool HasAnyChallengeBossCycleScore(SimulatedBattlefieldState state) =>
            state.BossChallengeHistory is { Count: > 0 }
            && state.BossChallengeHistory.Any(record => record.Score > 0);

        private static bool IsUpwardLevelBracketSync(SimulatedBattlefieldState state, int playerLevel)
        {
            if (state.BossTierOverridden || state.BossLevelType <= 0)
                return false;
            BossSingleGradeTable? activeGrade = Grades.Value.FirstOrDefault(row => row.LevelType == state.BossLevelType);
            if (activeGrade is null
                || activeGrade.AfreshId != CurrentAfreshId
                || activeGrade.PreGradeType != 0
                || playerLevel <= activeGrade.MaxPlayerLevel)
                return false;

            // Accounts that already reached a higher Commandant-level PPC bracket cannot smurf lower brackets
            // after an offline /level downgrade before rollover and migrate back up untainted.
            int priorMaxLevel = 0;
            if (state.BossOldLevelType > 0
                && Grades.Value.FirstOrDefault(row => row.LevelType == state.BossOldLevelType) is { } oldGrade)
                priorMaxLevel = Math.Max(priorMaxLevel, oldGrade.MaxPlayerLevel);
            if (state.BossCleanOldLevelType > 0
                && Grades.Value.FirstOrDefault(row => row.LevelType == state.BossCleanOldLevelType) is { } cleanOldGrade)
                priorMaxLevel = Math.Max(priorMaxLevel, cleanOldGrade.MaxPlayerLevel);
            return priorMaxLevel <= activeGrade.MaxPlayerLevel;
        }

        private static void CarryOverClaimedScoreRewards(
            SimulatedBattlefieldState state,
            IEnumerable<int> targetLevelTypes)
        {
            if (state.BossClaimedRewardIds is not { Count: > 0 })
                return;

            HashSet<int> claimedSlots = [];
            foreach (BossSingleGradeTable grade in Grades.Value)
            {
                List<BossSingleScoreRewardTable> gradeRewards = ScoreRewards.Value
                    .Where(row => row.LevelType == grade.LevelType && row.RewardGroupId == grade.RewardGroupId)
                    .ToList();
                for (int i = 0; i < gradeRewards.Count; i++)
                {
                    if (state.BossClaimedRewardIds.Contains(gradeRewards[i].Id))
                        claimedSlots.Add(i);
                }
            }
            if (claimedSlots.Count == 0)
                return;

            bool added = false;
            foreach (int targetLevelType in targetLevelTypes.Where(lt => lt > 0).Distinct())
            {
                BossSingleGradeTable? targetGrade = Grades.Value.FirstOrDefault(row => row.LevelType == targetLevelType);
                if (targetGrade is null)
                    continue;
                List<BossSingleScoreRewardTable> targetRewards = ScoreRewards.Value
                    .Where(row => row.LevelType == targetLevelType && row.RewardGroupId == targetGrade.RewardGroupId)
                    .ToList();
                foreach (int slot in claimedSlots)
                {
                    if (slot < targetRewards.Count && !state.BossClaimedRewardIds.Contains(targetRewards[slot].Id))
                    {
                        state.BossClaimedRewardIds.Add(targetRewards[slot].Id);
                        added = true;
                    }
                }
            }
            if (added)
                state.BossClaimedRewardIds = state.BossClaimedRewardIds.Distinct().OrderBy(id => id).ToList();
        }

        private static bool SyncUnscoredUpwardBossBracket(SimulatedBattlefieldState state, int playerLevel)
        {
            if (state.BossActivityNo <= 0
                || state.BossTierOverridden
                || !IsUpwardLevelBracketSync(state, playerLevel)
                || HasAnyNormalBossCycleScore(state)
                || HasAnyChallengeBossCycleScore(state)
                || state.BossStageRecords.Count > 0
                || state.BossResetStageIds.Count > 0
                || state.BossCharacterPoints.Count > 0
                || state.BossChallengeCount > 0
                || state.BossAutoFightCount > 0)
                return false;

            Dictionary<int, List<int>> legitimate = BuildBossListOptions(state, playerLevel, state.BossActivityNo);
            if (legitimate.ContainsKey(state.BossLevelType))
                return false;

            state.BossListOptions = legitimate;
            CarryOverClaimedScoreRewards(state, legitimate.Keys);
            state.BossStageRecords.Clear();
            state.BossCharacterPoints.Clear();
            state.BossChallengeHistory.Clear();
            state.BossTotalScore = 0;
            state.BossCurrentTotalScore = 0;
            state.BossLastScoreTime = 0;
            state.BossLevelType = 0;
            state.BossList = [];
            TrySelectOnlyOption(state);
            return true;
        }

        private static bool EnforceP2PTierLegitimacy(SimulatedBattlefieldState state, int playerLevel) =>
            EnforceP2PTierLegitimacy(state, playerLevel, out _);

        private static bool EnforceP2PTierLegitimacy(SimulatedBattlefieldState state, int playerLevel, out bool activeReset)
        {
            activeReset = false;
            if (!P2P.P2PBridge.IsRestrictedCompetitiveCommandBlocked || state.BossActivityNo == 0)
                return false;

            if (!state.BossTierOverridden)
            {
                Dictionary<int, List<int>> legitimate = BuildBossListOptions(state, playerLevel, state.BossActivityNo);
                bool activeInvalid = state.BossLevelType > 0 && !legitimate.ContainsKey(state.BossLevelType);
                bool extraOptions = state.BossListOptions.Keys.Any(k => !legitimate.ContainsKey(k));
                if (!activeInvalid && !extraOptions)
                    return false;

                bool upwardBracketSync = activeInvalid && IsUpwardLevelBracketSync(state, playerLevel);
                state.BossListOptions = legitimate;
                if (activeInvalid)
                {
                    activeReset = true;
                    CarryOverClaimedScoreRewards(state, legitimate.Keys);
                    state.BossStageRecords.Clear();
                    state.BossResetStageIds.Clear();
                    state.BossCharacterPoints.Clear();
                    state.BossChallengeHistory.Clear();
                    state.BossTotalScore = 0;
                    state.BossCurrentTotalScore = 0;
                    state.BossLastScoreTime = 0;
                    state.BossChallengeSelectedSection = 0;
                    state.BossChallengeSelectedFeatureGroup = 0;
                    // Moving upward out of a lower Commandant-level bracket (e.g. Lv 1 Basic -> Lv 80+ Advanced)
                    // is legitimate progression, not a tier override; preserve existing taint instead of stamping it.
                    if (!upwardBracketSync)
                    {
                        state.BossNormalTaintedActivityNo = state.BossActivityNo;
                        state.BossChallengeTaintedActivityNo = state.BossActivityNo;
                    }
                    state.BossLevelType = 0;
                    state.BossList = [];
                    TrySelectOnlyOption(state);
                }
                else if (state.BossLevelType == 0)
                {
                    activeReset = TrySelectOnlyOption(state);
                }
                return true;
            }

            activeReset = true;
            int preservedNormalTaint = state.BossNormalTaintedActivityNo;
            int preservedChallengeTaint = state.BossChallengeTaintedActivityNo;
            state.BossOldLevelType = state.BossCleanOldLevelType > 0 ? state.BossCleanOldLevelType : ResolveInitialLevelType(playerLevel);
            state.BossMaxScore = Math.Max(0, state.BossCleanMaxScore);
            state.BossListOptions = BuildBossListOptions(state, playerLevel, state.BossActivityNo);
            CarryOverClaimedScoreRewards(state, state.BossListOptions.Keys);
            state.BossStageRecords.Clear();
            state.BossResetStageIds.Clear();
            state.BossCharacterPoints.Clear();
            state.BossChallengeHistory.Clear();
            state.BossTotalScore = 0;
            state.BossCurrentTotalScore = 0;
            state.BossLastScoreTime = 0;
            state.BossChallengeSelectedSection = 0;
            state.BossChallengeSelectedFeatureGroup = 0;
            if (state.BossCleanActivityNo == state.BossActivityNo
                && state.BossCleanLevelType > 0
                && state.BossListOptions.TryGetValue(state.BossCleanLevelType, out List<int>? cleanList))
            {
                state.BossLevelType = state.BossCleanLevelType;
                state.BossList = cleanList.ToList();
            }
            else
            {
                state.BossLevelType = 0;
                state.BossList = [];
                TrySelectOnlyOption(state);
            }
            if (preservedNormalTaint == state.BossActivityNo)
                state.BossNormalTaintedActivityNo = preservedNormalTaint;
            if (preservedChallengeTaint == state.BossActivityNo)
                state.BossChallengeTaintedActivityNo = preservedChallengeTaint;
            state.BossTierOverridden = false;
            return true;
        }

        private static bool Reconcile(Player player, long? now) =>
            Reconcile(player, now, out _);

        private static bool Reconcile(Player player, long? now, out bool tierRestored)
        {
            player.SimulatedBattlefield ??= new SimulatedBattlefieldState();
            SimulatedBattlefieldState state = player.SimulatedBattlefield;
            Normalize(state);
            int playerLevel = checked((int)player.PlayerData.Level);
            int activity = CurrentActivity(now);
            tierRestored = false;
            bool sameActivity = state.BossActivityNo == activity;
            // Skip upward bracket sync on an expired cycle so rollover archives prior-week records and BossOldLevelType intact.
            bool deferUpwardSyncToRollover = state.BossActivityNo != 0 && !sameActivity && IsUpwardLevelBracketSync(state, playerLevel);
            if (state.BossActivityNo != 0 && !deferUpwardSyncToRollover)
                tierRestored = EnforceP2PTierLegitimacy(state, playerLevel);
            if (sameActivity && !tierRestored && SyncUnscoredUpwardBossBracket(state, playerLevel))
                tierRestored = true;
            bool changed = tierRestored;
            if (state.BossActivityNo == 0)
            {
                state.BossActivityNo = activity;
                state.BossTierOverridden = false;
                state.BossCleanOldLevelType = 0;
                state.BossCleanMaxScore = 0;
                state.BossCleanActivityNo = 0;
                state.BossCleanLevelType = 0;
                state.BossOldLevelType = state.BossOldLevelType > 0 ? state.BossOldLevelType : ResolveInitialLevelType(playerLevel);
                ResetCycle(state, playerLevel, activity);
                changed = true;
            }
            else if (state.BossActivityNo != activity)
            {
                bool cycleTainted = state.BossNormalTaintedActivityNo == state.BossActivityNo || state.BossTierOverridden;
                ArchiveCurrentRecords(state);
                if (!P2P.P2PBridge.IsRestrictedCompetitiveCommandBlocked || !cycleTainted)
                {
                    if (!P2P.P2PBridge.IsEnabled && cycleTainted)
                    {
                        SnapshotCleanBossTierIfNeeded(state, playerLevel);
                        state.BossCleanActivityNo = 0;
                        state.BossCleanLevelType = 0;
                        state.BossTierOverridden = true;
                    }
                    state.BossMaxScore = Math.Max(state.BossMaxScore, state.BossTotalScore);
                    if (state.BossLevelType > 0)
                        state.BossOldLevelType = state.BossLevelType;
                }
                state.BossActivityNo = activity;
                ResetCycle(state, playerLevel, activity);
                if (EnforceP2PTierLegitimacy(state, playerLevel))
                    tierRestored = true;
                changed = true;
            }

            long dailyReset = CurrentResetDay(now);
            if (state.BossChallengeResetDay != dailyReset)
            {
                state.BossChallengeResetDay = dailyReset;
                state.BossChallengeCount = 0;
                changed = true;
            }


            if (state.BossListOptions.Count == 0)
            {
                state.BossListOptions = BuildBossListOptions(state, checked((int)player.PlayerData.Level), state.BossActivityNo);
                changed = true;
            }

            if (TrySelectOnlyOption(state))
                changed = true;
            if (RecalculateNormalTotals(state))
                changed = true;

            return changed;
        }

        private static bool IsActiveBossSingleFight(Session session) =>
            session.fight is { PreFight.PreFightData.StageId: > 0 } activeFight
            && IsStage(activeFight.PreFight.PreFightData.StageId);

        internal static void OnPlayerLevelChanged(Session session)
        {
            if (session.player?.SimulatedBattlefield is not { BossActivityNo: > 0 }
                || session.stage is null
                || IsActiveBossSingleFight(session))
                return;
            ReconcileLive(session, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), includeOwnershipSnapshot: false);
        }

        internal static void ReconcileReconnect(Session session)
        {
            long reconcileNow = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            ReconcileLive(session, reconcileNow, includeOwnershipSnapshot: true);
        }

        private static void ReconcileLive(Session session) =>
            ReconcileLive(session, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), includeOwnershipSnapshot: false);

        private static void ReconcileLive(Session session, bool includeOwnershipSnapshot) =>
            ReconcileLive(session, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), includeOwnershipSnapshot);

        private static void ReconcileLive(Session session, long reconcileNow, bool includeOwnershipSnapshot)
        {
            int previousActivity = session.player.SimulatedBattlefield?.BossActivityNo ?? 0;
            int currentActivity = CurrentActivity(reconcileNow);
            List<StageDatum> changedStages = PersistStageOwnershipReconciliation(session, currentActivity, reconcileNow);
            bool rolledOver = previousActivity != 0 && previousActivity != currentActivity;
            if (rolledOver)
                session.PendingBossSingleScore = null;
            bool reconciled = Reconcile(session.player, reconcileNow, out bool tierRestored);
            if (tierRestored)
                session.PendingBossSingleScore = null;
            if (reconciled)
                session.player.Save();
            if (tierRestored)
                HydrateBossStages(session, sendPushes: !includeOwnershipSnapshot);
            if (rolledOver || tierRestored)
                WheelchairManualGuideManager.SendUpdate(session);

            List<StageDatum> syncedStages = SyncCycleStageScores(session.player.SimulatedBattlefield!, session.stage);
            foreach (StageDatum synced in syncedStages)
                if (!changedStages.Any(stage => stage.StageId == synced.StageId))
                    changedStages.Add(synced);
            foreach (int stageId in session.PendingBossSingleRolloverStageIds)
            {
                if (!session.stage.Stages.TryGetValue(checked((uint)stageId), out StageDatum? pendingStage))
                    continue;
                if (!changedStages.Any(stage => stage.StageId == pendingStage.StageId))
                    changedStages.Add(pendingStage);
            }
            if (includeOwnershipSnapshot)
            {
                foreach (int stageId in Stages.Value.Keys)
                {
                    if (session.stage.Stages.TryGetValue(stageId, out StageDatum? ownedStage)
                        && !changedStages.Any(stage => stage.StageId == ownedStage.StageId))
                        changedStages.Add(ownedStage);
                }
            }
            if (syncedStages.Count > 0)
                session.stage.Save();
            if (changedStages.Count > 0)
            {
                session.SendPush(new NotifyStageData { StageList = changedStages });
                foreach (StageDatum notifiedStage in changedStages)
                    session.PendingBossSingleRolloverStageIds.Remove(checked((int)notifiedStage.StageId));
            }
            if (includeOwnershipSnapshot || tierRestored)
                session.SendPush(BuildLoginData(session.player, reconcileNow));
        }

        private static List<StageDatum> PersistStageOwnershipReconciliation(
            Session session,
            int currentActivity,
            long now)
        {
            Stage stage = session.stage
                ?? throw new InvalidOperationException("Cannot reconcile Boss Single Stage ownership without persisted stage state.");
            if (stage.BossSingleActivityNo == currentActivity)
                return [];

            SimulatedBattlefieldState state = session.player.SimulatedBattlefield ?? new();
            Normalize(state);
            HashSet<int> ownedStageIds = BossSingleOwnershipStageIds(
                state,
                checked((int)session.player.PlayerData.Level),
                stage.BossSingleActivityNo ?? currentActivity);
            bool legacy = stage.BossSingleActivityNo is null;
            List<StageDatum> changedStages = [];
            foreach (int stageId in ownedStageIds)
            {
                if (!stage.Stages.TryGetValue(stageId, out StageDatum? datum) || !datum.Passed)
                    continue;

                // TaskModule maps Unix seconds to the weekly period via Config.tsv DailyResetTimestamp/DayOfWeeklyReset.
                // Zero, future, or non-current timestamps are ambiguous and cannot prove a legacy pass.
                bool provenCurrentLegacyPass = legacy
                    && datum.LastPassTime > 0
                    && datum.LastPassTime <= now
                    && TaskModule.CurrentWeeklyResetPeriod(datum.LastPassTime) == currentActivity;
                if (provenCurrentLegacyPass)
                    continue;

                datum.Passed = false;
                changedStages.Add(datum);
                session.PendingBossSingleRolloverStageIds.Add(stageId);
            }

            stage.BossSingleActivityNo = currentActivity;
            try
            {
                stage.SaveChecked();
                return changedStages;
            }
            catch (Exception saveException)
            {
                // SaveChecked may throw after Mongo committed. Re-read durable state before any retry can
                // replace it; never restore a stale in-memory copy over an ambiguous commit.
                try
                {
                    session.stage = Stage.Reload(stage.Id, stage.Uid);
                }
                catch (Exception reloadException)
                {
                    session.AbortAfterUnresolvedWrite();
                    throw new AggregateException(
                        "Boss Single Stage save failed and durable state could not be reloaded.",
                        saveException,
                        reloadException);
                }

                throw;
            }
        }

        private static HashSet<int> BossSingleOwnershipStageIds(
            SimulatedBattlefieldState state,
            int playerLevel,
            int activity)
        {
            HashSet<int> stageIds = new();
            AddSectionStageIds(stageIds, state.BossList);
            foreach (List<int> options in state.BossListOptions.Values)
                AddSectionStageIds(stageIds, options);
            foreach (List<int> options in BuildBossListOptions(state, playerLevel, activity).Values)
                AddSectionStageIds(stageIds, options);
            if (state.BossOldLevelType > 0)
            {
                BossSingleGradeTable previousGrade = ResolveGrade(state.BossOldLevelType);
                if (BuildBossListOptions(state, previousGrade.MinPlayerLevel, activity)
                    .TryGetValue(previousGrade.LevelType, out List<int>? previousSections))
                    AddSectionStageIds(stageIds, previousSections);
            }
            stageIds.UnionWith(ChallengeStageIds.Value);
            stageIds.UnionWith(IntensiveStageIds(state));
            return stageIds;
        }

        private static void AddSectionStageIds(HashSet<int> stageIds, IEnumerable<int> sectionIds)
        {
            foreach (int sectionId in sectionIds.Where(id => id > 0))
                stageIds.UnionWith(ResolveSection(sectionId, false).StageId.Where(id => id > 0));
        }

        private static HashSet<int> IntensiveStageIds(SimulatedBattlefieldState state)
        {
            HashSet<int> stageIds = new();
            foreach (BossSingleTrialGradeTable catalog in TrialGrades.Value)
            {
                if (catalog.LevelType is not (4 or 8)
                    || (catalog.IsBestiaryCfg != 0) != (catalog.LevelType == 8))
                    continue;
                AddSectionStageIds(stageIds, catalog.SectionId);
            }

            BossSingleGradeTable? grade = state.BossLevelType > 0 ? ResolveGrade(state.BossLevelType) : null;
            var challenge = ResolveChallengeData(state, grade);
            if (challenge is not null)
                stageIds.UnionWith(ResolveChallengeSection(challenge.Value.SectionId).StageId.Where(id => id > 0));
            return stageIds;
        }


        private static void Normalize(SimulatedBattlefieldState state)
        {
            state.BossListOptions ??= new();
            state.BossList ??= new();
            state.BossCharacterPoints ??= new();
            state.BossHistory ??= new();
            state.BossStageRecords ??= new();
            state.BossResetStageIds ??= new();
            state.BossNormalStageTeams ??= new();
            state.BossTrialScores ??= new();
            state.BossBestiaryScores ??= new();
            state.BossChallengeHistory ??= new();
            state.BossClaimedRewardIds ??= new();
        }

        private static void ResetCycle(SimulatedBattlefieldState state, int playerLevel, int activity)
        {
            state.BossLevelType = 0;
            state.BossList = [];
            state.BossListOptions = BuildBossListOptions(state, playerLevel, activity);
            TrySelectOnlyOption(state);
            state.BossTotalScore = 0;
            state.BossCurrentTotalScore = 0;
            state.BossChallengeCount = 0;
            state.BossAutoFightCount = 0;
            state.BossCharacterPoints.Clear();
            state.BossStageRecords.Clear();
            state.BossResetStageIds.Clear();
            state.BossClaimedRewardIds.Clear();
            state.BossChallengeHistory.Clear();
            state.BossChallengeSelectedSection = 0;
            state.BossChallengeSelectedFeatureGroup = 0;
            state.BossNormalTaintedActivityNo = 0;
            state.BossChallengeTaintedActivityNo = 0;
            state.BossChallengeDeleteRecordTime = 0;
            state.BossLastScoreTime = 0;
        }


        private static bool TrySelectOnlyOption(SimulatedBattlefieldState state)
        {
            if (state.BossLevelType != 0 || state.BossListOptions.Count != 1)
                return false;

            KeyValuePair<int, List<int>> option = state.BossListOptions.Single();
            state.BossLevelType = option.Key;
            state.BossList = option.Value.ToList();
            return true;
        }

        private static bool HydrateBossStages(Session session, bool sendPushes)
        {
            bool changed = HydrateNormalStages(session, sendPushes);
            SimulatedBattlefieldState state = session.player.SimulatedBattlefield;
            HashSet<int> stageIds = IntensiveStageIds(state);

            List<StageDatum>? addedStages = sendPushes ? new() : null;
            foreach (int stageId in stageIds)
            {
                if (session.stage.Stages.ContainsKey((uint)stageId))
                    continue;
                StageDatum stage = NewStageDatum(stageId);
                session.stage.AddStage(stage);
                addedStages?.Add(stage);
                changed = true;
            }

            if (addedStages?.Count > 0)
                session.SendPush(new NotifyStageData { StageList = addedStages });
            if (changed)
                session.stage.Save();
            return changed;
        }

        private static bool HydrateNormalStages(Session session, bool sendPushes)
        {
            if (session.player.SimulatedBattlefield.BossLevelType == 0)
                return false;

            bool changed = false;
            foreach (int sectionId in session.player.SimulatedBattlefield.BossList)
            {
                List<StageDatum>? addedStages = sendPushes ? new() : null;
                foreach (int stageId in ResolveSection(sectionId).StageId)
                {
                    if (session.stage.Stages.ContainsKey((uint)stageId))
                        continue;

                    StageDatum stage = NewStageDatum(stageId);
                    session.stage.AddStage(stage);
                    addedStages?.Add(stage);
                    changed = true;
                }

                if (addedStages?.Count > 0)
                    session.SendPush(new NotifyStageData { StageList = addedStages });
            }

            if (changed)
                session.stage.Save();
            return changed;
        }

        private static void ArchiveCurrentRecords(SimulatedBattlefieldState state)
        {
            foreach (BossSingleStageRecordState record in state.BossStageRecords)
                ArchiveRecord(state, record);
        }

        private static void ArchiveRecord(
            SimulatedBattlefieldState state,
            BossSingleStageRecordState record)
        {
            BossSingleHistoryRecordState? history = state.BossHistory.Find(value => value.StageId == record.StageId);
            if (history is not null && history.Score >= record.MaxScore)
                return;
            if (history is null)
            {
                history = new BossSingleHistoryRecordState { StageId = record.StageId };
                state.BossHistory.Add(history);
            }
            history.Score = record.MaxScore;
            history.Characters = record.MaxCharacters.ToList();
            history.Partners = record.MaxPartners.ToList();
            history.IsTainted = (state.BossActivityNo > 0 && state.BossNormalTaintedActivityNo == state.BossActivityNo)
                || state.BossTierOverridden;
        }

        private static Dictionary<int, List<int>> BuildBossListOptions(
            SimulatedBattlefieldState state,
            int playerLevel,
            int activity) => BuildBossListOptions(state, playerLevel, activity, null);

        private static Dictionary<int, List<int>> BuildBossListOptions(
            SimulatedBattlefieldState state,
            int playerLevel,
            int activity,
            int? forcedLevelType)
        {
            Dictionary<int, List<int>> result = new();
            int previousGrade = state.BossOldLevelType > 0
                ? ResolveGrade(state.BossOldLevelType).GradeType
                : 0;
            // forcedLevelType (/ppc tier) bypasses the PreGradeType/score gate for that one tier.
            foreach (BossSingleGradeTable grade in Grades.Value.Where(row =>
                         row.AfreshId == CurrentAfreshId
                         && playerLevel >= row.MinPlayerLevel
                         && playerLevel <= row.MaxPlayerLevel
                         && (row.LevelType == forcedLevelType
                             || row.PreGradeType == 0
                             || (previousGrade >= row.PreGradeType && state.BossMaxScore >= row.NeedScore))))
            {
                HashSet<int> selected = new();
                List<int> bossList = new();
                foreach (int groupId in grade.GroupId)
                {
                    if (!Groups.Value.TryGetValue(groupId, out BossSingleGroupTable? group))
                        throw new InvalidDataException($"Pain Cage grade {grade.LevelType} references missing group {groupId}.");
                    List<int> candidates = group.SectionId
                        .Where(sectionId => HasCurrentSection(sectionId))
                        .ToList();
                    if (candidates.Count == 0)
                        throw new InvalidDataException($"Pain Cage group {groupId} has no current sections.");

                    int start = checked((int)(StableHash($"{activity}:{grade.LevelType}:{groupId}") % (uint)candidates.Count));
                    int choice = Enumerable.Range(0, candidates.Count)
                        .Select(offset => candidates[(start + offset) % candidates.Count])
                        .FirstOrDefault(sectionId => !selected.Contains(sectionId));
                    if (choice == 0)
                        throw new InvalidDataException($"Pain Cage grade {grade.LevelType} cannot choose unique section for group {groupId}.");
                    selected.Add(choice);
                    bossList.Add(choice);
                }
                result[grade.LevelType] = bossList;
            }
            return result;
        }

        private static bool TryResolveFightStage(
            SimulatedBattlefieldState state,
            int stageId,
            int stageType,
            out int sectionId,
            out BossSingleStageTable? stage)
        {
            sectionId = 0;
            stage = null;
            if (!Stages.Value.TryGetValue(stageId, out stage))
                return false;
            if (stageType == 1)
                return TryResolveNormalStage(state, stageId, out sectionId, out stage);
            if (stageType == 2)
                return TryResolveCatalogStage(4, stageId, false, out sectionId);
            if (stageType == 3)
            {
                var challenge = ResolveChallengeData(state, state.BossLevelType > 0 ? ResolveGrade(state.BossLevelType) : null);
                if (challenge is not null && challenge.Value.LevelType == 9
                    && ResolveChallengeSection(challenge.Value.SectionId).StageId.Contains(stageId))
                {
                    sectionId = challenge.Value.SectionId;
                    return true;
                }
                return false;
            }
            if (stageType == 4)
                return TryResolveCatalogStage(8, stageId, true, out sectionId);
            return false;
        }

        private static bool TryResolveNormalStage(
            SimulatedBattlefieldState state,
            int stageId,
            out int sectionId,
            out BossSingleStageTable? stage)
        {
            stage = Stages.Value.GetValueOrDefault(stageId);
            foreach (int selectedSection in state.BossList)
            {
                if (ResolveSection(selectedSection).StageId.Contains(stageId))
                {
                    sectionId = selectedSection;
                    return stage is not null;
                }
            }
            sectionId = 0;
            return false;
        }

        private static bool TryResolveCatalogStage(int levelType, int stageId, bool bestiary, out int sectionId)
        {
            BossSingleTrialGradeTable? catalog = TrialGrades.Value.FirstOrDefault(row =>
                row.LevelType == levelType && (row.IsBestiaryCfg != 0) == bestiary);
            if (catalog is not null)
            {
                foreach (int candidateSection in catalog.SectionId)
                {
                    if (ResolveSection(candidateSection, false).StageId.Contains(stageId))
                    {
                        sectionId = candidateSection;
                        return true;
                    }
                }
            }
            sectionId = 0;
            return false;
        }

        private static BossSingleSectionTable ResolveSection(int sectionId, bool currentOnly = true)
        {
            BossSingleSectionTable? current = Sections.Value.FirstOrDefault(row =>
                row.SectionId == sectionId && row.AfreshId == CurrentAfreshId);
            if (current is not null)
                return current;
            if (!currentOnly)
            {
                BossSingleSectionTable? legacy = Sections.Value.FirstOrDefault(row => row.SectionId == sectionId);
                if (legacy is not null)
                    return legacy;
            }
            throw new InvalidDataException($"No Pain Cage section {sectionId} for AfreshId {CurrentAfreshId}.");
        }
        private static BossSingleSectionTable ResolveChallengeSection(int tableId) =>
            Sections.Value.FirstOrDefault(row =>
                row.Id == tableId && row.AfreshId == CurrentAfreshId)
            ?? throw new InvalidDataException($"No Pain Cage challenge section table row {tableId} for AfreshId {CurrentAfreshId}.");


        private static bool HasCurrentSection(int sectionId) => Sections.Value.Any(row =>
            row.SectionId == sectionId && row.AfreshId == CurrentAfreshId);

        private static BossSingleGradeTable ResolveGrade(int levelType) =>
            Grades.Value.SingleOrDefault(row => row.LevelType == levelType)
            ?? throw new InvalidDataException($"No Pain Cage grade {levelType}.");

        private static BossSingleScoreRuleTable ResolveScoreRule(int stageId) =>
            ScoreRules.Value.GetValueOrDefault(stageId)
            ?? throw new InvalidDataException($"No Pain Cage score rule for stage {stageId}.");

        private static int ResolveInitialLevelType(int playerLevel) =>
            Grades.Value
                .Where(row => row.AfreshId == CurrentAfreshId
                    && row.PreGradeType == 0
                    && playerLevel >= row.MinPlayerLevel
                    && playerLevel <= row.MaxPlayerLevel)
                .Select(row => row.LevelType)
                .DefaultIfEmpty(5)
                .Max();

        private static int DetermineStageStatus(
            SimulatedBattlefieldState state,
            int stageId,
            IReadOnlyCollection<int> characters)
        {
            if (state.BossResetStageIds.Contains(stageId))
                return 1;
            BossSingleStageRecordState? record = state.BossStageRecords.Find(value => value.StageId == stageId);
            if (record is null)
                return 0;
            return record.Characters.SequenceEqual(characters) ? 2 : 3;
        }

        private static bool CanConsumeAttempt(
            SimulatedBattlefieldState state,
            BossSingleGradeTable grade,
            IReadOnlyCollection<int> characters,
            int stageStatus)
        {
            if (stageStatus == 0
                && state.BossChallengeCount >= CurrentChallengeLimit(grade, null))
            {
                return false;
            }
            if (stageStatus is 0 or 1 or 3)
            {
                return characters.All(characterId =>
                    state.BossCharacterPoints.GetValueOrDefault(characterId) < grade.StaminaCount);
            }
            return true;
        }

        private static void ConsumeAttempt(
            SimulatedBattlefieldState state,
            IReadOnlyCollection<int> characters,
            int stageStatus)
        {
            if (stageStatus == 0)
                state.BossChallengeCount++;
            if (stageStatus is 0 or 1 or 3)
            {
                foreach (int characterId in characters)
                    state.BossCharacterPoints[characterId] = state.BossCharacterPoints.GetValueOrDefault(characterId) + 1;
            }
        }

        private static int CurrentChallengeLimit(BossSingleGradeTable grade, long? now)
        {
            long timestamp = now ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            int resetDayIndex = TaskModule.WeeklyResetDayIndex(timestamp);
            return resetDayIndex >= 5 ? grade.WeekChallengeCount : grade.ChallengeCount;
        }

        private static StageDatum NewStageDatum(int stageId) => new()
        {
            StageId = stageId,
            CreateTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };

        private static List<dynamic> BuildStageScoreList(Dictionary<int, int> scores) =>
            scores.OrderBy(entry => entry.Key)
                .Select(entry => (dynamic)new Dictionary<string, object>
                {
                    ["StageId"] = entry.Key,
                    ["Score"] = entry.Value
                })
                .ToList();

        private static bool IsUsingWeeklyDefaultIntensive(SimulatedBattlefieldState state)
        {
            BossSingleGradeTable? normalGrade = state.BossLevelType > 0 ? ResolveGrade(state.BossLevelType) : null;
            if (normalGrade is null || state.BossActivityNo <= 0)
                return false;
            BossSingleChallengeGradeTable? challengeGrade = ChallengeGrades.Value
                .Where(row => normalGrade.GradeType >= row.NeedGradeType
                    && state.BossTotalScore >= row.NeedScore)
                .OrderByDescending(row => row.LevelType)
                .FirstOrDefault();
            if (challengeGrade is null)
                return false;
            List<(int LogicalId, int TableId)> sections = IntensiveSections(challengeGrade);
            if (sections.Count == 0 || ChallengeFeatureGroups.Value.Count == 0)
                return false;
            return state.BossChallengeSelectedSection == WeeklyIntensiveSection(state, challengeGrade, sections).TableId
                && state.BossChallengeSelectedFeatureGroup == WeeklyIntensiveFeatureGroup(state, challengeGrade);
        }

        private static readonly Lazy<long> MaxChallengeScoreRate = new(() =>
        {
            Dictionary<int, BossSingleChallengeFeatureTable> features = ChallengeFeatures.Value;
            HashSet<int> referencedBuffGroups = ChallengeFeatureGroups.Value
                .SelectMany(row => row.BuffGroupIds)
                .Where(id => id > 0)
                .ToHashSet();
            long maxRate = 0;
            foreach (IGrouping<int, BossSingleChallengeBuffGroupTable> byGroup in
                TableReaderV2.Parse<BossSingleChallengeBuffGroupTable>()
                    .Where(row => referencedBuffGroups.Contains(row.BuffGroupId))
                    .GroupBy(row => row.BuffGroupId))
            {
                List<List<int>> choicesPerIndex = byGroup
                    .GroupBy(row => row.Index)
                    .Select(byIndex => byIndex
                        .SelectMany(row => row.Buff)
                        .Where(id => id > 0)
                        .Distinct()
                        .Prepend(0)
                        .ToList())
                    .ToList();
                long bestGroupRate = 0;
                HashSet<int> picked = [];
                void Search(int idx)
                {
                    if (idx == choicesPerIndex.Count)
                    {
                        long rate = 0;
                        foreach (int id in picked)
                        {
                            if (features.TryGetValue(id, out BossSingleChallengeFeatureTable? f) && f.Type == 2)
                                rate += f.ScoreRate ?? 0;
                        }
                        if (rate > bestGroupRate)
                            bestGroupRate = rate;
                        return;
                    }
                    foreach (int buffId in choicesPerIndex[idx])
                    {
                        bool added = buffId > 0 && picked.Add(buffId);
                        Search(idx + 1);
                        if (added)
                            picked.Remove(buffId);
                    }
                }
                Search(0);
                maxRate = Math.Max(maxRate, bestGroupRate);
            }
            return maxRate;
        });

        private static long MaxNormalSectionScore(int sectionId, int afreshId)
        {
            BossSingleSectionTable? section = Sections.Value.FirstOrDefault(row =>
                row.SectionId == sectionId && row.AfreshId == afreshId);
            if (section is null)
                return 0;
            long sum = 0;
            foreach (int stageId in section.StageId.Where(id => id > 0).Distinct())
            {
                if (Stages.Value.TryGetValue(stageId, out BossSingleStageTable? stage)
                    && ScoreRules.Value.TryGetValue(stageId, out BossSingleScoreRuleTable? rule))
                    sum += (long)stage.Score + rule.BaseScore;
            }
            return sum;
        }

        private static long MaxChallengeStageScore(int stageId)
        {
            if (!ChallengeStageIds.Value.Contains(stageId)
                || !Stages.Value.TryGetValue(stageId, out BossSingleStageTable? stage)
                || !ScoreRules.Value.TryGetValue(stageId, out BossSingleScoreRuleTable? rule))
                return 0;
            long baseMax = (long)stage.Score + rule.BaseScore;
            return baseMax + baseMax * MaxChallengeScoreRate.Value / 10000L;
        }

        internal static bool IsValidP2PNormalScore(int levelType, int sectionId, long score)
        {
            if (score <= 0 || score > int.MaxValue || sectionId < 0)
                return false;
            BossSingleGradeTable? grade = Grades.Value.SingleOrDefault(row =>
                row.LevelType == levelType && row.AfreshId == CurrentAfreshId);
            if (grade is null)
                return false;
            if (sectionId > 0)
            {
                bool inGrade = grade.GroupId.Any(groupId =>
                    Groups.Value.TryGetValue(groupId, out BossSingleGroupTable? group)
                    && group.SectionId.Contains(sectionId));
                if (!inGrade)
                    return false;
                long maxSection = MaxNormalSectionScore(sectionId, grade.AfreshId);
                return maxSection > 0 && score <= maxSection;
            }
            long maxTotal = 0;
            foreach (int groupId in grade.GroupId.Where(id => id > 0))
            {
                if (!Groups.Value.TryGetValue(groupId, out BossSingleGroupTable? group))
                    return false;
                long groupMax = group.SectionId
                    .Where(id => id > 0)
                    .Select(id => MaxNormalSectionScore(id, grade.AfreshId))
                    .DefaultIfEmpty(0L)
                    .Max();
                if (groupMax <= 0)
                    return false;
                maxTotal += groupMax;
            }
            return maxTotal > 0 && score <= maxTotal;
        }

        internal static bool IsValidP2PChallengeScore(int levelType, int stageId, long score)
        {
            if (score <= 0 || score > int.MaxValue || stageId < 0)
                return false;
            BossSingleChallengeGradeTable? challengeGrade = ChallengeGrades.Value.SingleOrDefault(row => row.LevelType == levelType);
            if (challengeGrade is null
                || !Groups.Value.TryGetValue(challengeGrade.BossGroupId, out BossSingleGroupTable? group))
                return false;
            if (stageId > 0)
            {
                bool inGroup = group.SectionId.Where(id => id > 0).Any(sectionId =>
                    Sections.Value.FirstOrDefault(row => row.SectionId == sectionId && row.AfreshId == CurrentAfreshId)?
                        .StageId.Contains(stageId) == true);
                if (!inGroup)
                    return false;
                long maxStage = MaxChallengeStageScore(stageId);
                return maxStage > 0 && score <= maxStage;
            }
            if (challengeGrade.RankStageNum <= 0)
                return false;
            long maxTotal = 0;
            foreach (int sectionId in group.SectionId.Where(id => id > 0).Distinct())
            {
                BossSingleSectionTable? section = Sections.Value.FirstOrDefault(row =>
                    row.SectionId == sectionId && row.AfreshId == CurrentAfreshId);
                if (section is null)
                    continue;
                long sectionTop = section.StageId
                    .Where(id => id > 0)
                    .Distinct()
                    .Select(MaxChallengeStageScore)
                    .OrderByDescending(s => s)
                    .Take(challengeGrade.RankStageNum)
                    .Sum();
                maxTotal = Math.Max(maxTotal, sectionTop);
            }
            return maxTotal > 0 && score <= maxTotal;
        }

        private static long ActiveNormalListTotal(SimulatedBattlefieldState state)
        {
            if (state.BossList is not { Count: > 0 })
                return state.BossTotalScore;
            long sum = 0;
            foreach (int sectionId in state.BossList.Where(id => id > 0).Distinct())
                sum += RankScore(state, sectionId);
            return sum;
        }

        private static void PublishP2PScores(Session session, int stageType, int sectionId, int stageId, IReadOnlyList<int> characters)
        {
            SimulatedBattlefieldState state = session.player.SimulatedBattlefield;
            if (state.BossActivityNo <= 0)
                return;
            if (P2P.P2PBridge.IsRestrictedCompetitiveCommandBlocked
                && !IsLegitimateP2PBossTier(state, checked((int)session.player.PlayerData.Level)))
            {
                session.log.Warn(
                    $"PPC P2P publish suppressed for activity {state.BossActivityNo} " +
                    $"(invalid tier: levelType={state.BossLevelType}, tierOverridden={state.BossTierOverridden}).");
                return;
            }
            long? timestamp = state.BossLastScoreTime > 0 ? state.BossLastScoreTime : null;
            if (stageType == 1)
            {
                if (state.BossNormalTaintedActivityNo == state.BossActivityNo)
                {
                    if (P2P.P2PBridge.IsEnabled
                        && (characters.Count == 0
                            || CompetitiveLegitimacy.ValidateDeployedTeam(session, characters.Where(id => id > 0).Select(id => (uint)id)).Count == 0))
                        session.log.Warn(
                            $"Normal PPC P2P publish suppressed for activity {state.BossActivityNo} " +
                            $"(levelType={state.BossLevelType}, tainted={state.BossNormalTaintedActivityNo}, tierOverridden={state.BossTierOverridden}).");
                    return;
                }
                List<uint> allTotalChars = CollectAllRankCharacterIds(state, 0);
                if (allTotalChars.Count > 0)
                {
                    List<string> totalViolations = CompetitiveLegitimacy.ValidateDeployedTeam(session, allTotalChars);
                    if (totalViolations.Count > 0)
                    {
                        if (P2P.P2PBridge.IsEnabled)
                            session.log.Warn($"Normal PPC P2P publish suppressed (over-cap build; run /p2p check or /p2p sanitize): {totalViolations[0]}");
                        return;
                    }
                }
                List<int> totalChars = BuildRankCharacterIds(state, 0);
                long activeTotal = ActiveNormalListTotal(state);
                if (IsValidP2PNormalScore(state.BossLevelType, 0, activeTotal))
                    P2P.P2PBridge.PublishScore(PpcBoard(state.BossActivityNo), state.BossLevelType, 0, activeTotal, totalChars, session, timestamp);
                if (sectionId > 0)
                {
                    int sectionTotal = RankScore(state, sectionId);
                    List<uint> allSectionChars = CollectAllRankCharacterIds(state, sectionId);
                    List<int> sectionChars = BuildRankCharacterIds(state, sectionId);
                    if (IsValidP2PNormalScore(state.BossLevelType, sectionId, sectionTotal)
                        && (allSectionChars.Count == 0
                            || CompetitiveLegitimacy.ValidateDeployedTeam(session, allSectionChars).Count == 0))
                        P2P.P2PBridge.PublishScore(PpcBoard(state.BossActivityNo), state.BossLevelType, sectionId, sectionTotal, sectionChars, session, timestamp);
                }
            }
            else if (stageType == 3)
            {
                if (state.BossChallengeTaintedActivityNo == state.BossActivityNo || !IsUsingWeeklyDefaultIntensive(state))
                {
                    if (P2P.P2PBridge.IsEnabled
                        && (characters.Count == 0
                            || CompetitiveLegitimacy.ValidateDeployedTeam(session, characters.Where(id => id > 0).Select(id => (uint)id)).Count == 0))
                        session.log.Warn(
                            $"Intensive PPC P2P publish suppressed for activity {state.BossActivityNo} " +
                            $"(tainted={state.BossChallengeTaintedActivityNo}, defaultIntensive={IsUsingWeeklyDefaultIntensive(state)}, tierOverridden={state.BossTierOverridden}).");
                    return;
                }
                int challengeLevelType = ChallengeLevelType;
                List<uint> allChallengeChars = CollectAllChallengeCharacterIds(state, 0);
                if (allChallengeChars.Count > 0)
                {
                    List<string> challengeViolations = CompetitiveLegitimacy.ValidateDeployedTeam(session, allChallengeChars);
                    if (challengeViolations.Count > 0)
                    {
                        if (P2P.P2PBridge.IsEnabled)
                            session.log.Warn($"Intensive PPC P2P publish suppressed (over-cap build; run /p2p check or /p2p sanitize): {challengeViolations[0]}");
                        return;
                    }
                }
                List<int> bestTotalTeam = BuildChallengeCharacterIds(state, 0);
                int total = ChallengeRankTotal(state, challengeLevelType);
                if (IsValidP2PChallengeScore(challengeLevelType, 0, total))
                    P2P.P2PBridge.PublishScore(PpcChallengeBoard(state.BossActivityNo), challengeLevelType, 0, total, bestTotalTeam, session, timestamp);
                BossSingleChallengeHistoryRecordState? bestStageRecord = state.BossChallengeHistory.FirstOrDefault(r => r.StageId == stageId);
                int stageScore = bestStageRecord?.Score ?? 0;
                List<uint> allStageChars = CollectAllChallengeCharacterIds(state, stageId);
                List<int> bestStageTeam = (bestStageRecord?.Characters ?? []).Where(id => id > 0).Distinct().Take(3).ToList();
                if (stageId > 0
                    && IsValidP2PChallengeScore(challengeLevelType, stageId, stageScore)
                    && (allStageChars.Count == 0
                        || CompetitiveLegitimacy.ValidateDeployedTeam(session, allStageChars).Count == 0))
                    P2P.P2PBridge.PublishScore(PpcChallengeBoard(state.BossActivityNo), challengeLevelType, stageId, stageScore, bestStageTeam, session, timestamp);
            }
        }

        internal static void PublishCurrentScoresIfEligible(Session session)
        {
            if (!P2P.P2PBridge.IsEnabled || !P2P.P2PBridge.IsConnected)
                return;
            Player? player = session.player;
            SimulatedBattlefieldState? state = player?.SimulatedBattlefield;
            if (player is null
                || state is null
                || state.BossActivityNo <= 0
                || state.BossActivityNo != CurrentActivity(null)
                || IsActiveBossSingleFight(session))
                return;
            Normalize(state);
            if (EnforceP2PTierLegitimacy(state, checked((int)player.PlayerData.Level), out bool activeReset))
            {
                if (activeReset)
                    session.PendingBossSingleScore = null;
                player.Save();
                if (session.stage is not null)
                {
                    if (SyncCycleStageScores(state, session.stage) is { Count: > 0 } synced)
                    {
                        session.stage.Save();
                        session.SendPush(new NotifyStageData { StageList = synced });
                    }
                    HydrateBossStages(session, sendPushes: true);
                    WheelchairManualGuideManager.SendUpdate(session);
                }
                session.SendPush(BuildLoginData(player, null));
                if (activeReset)
                    return;
            }
            if (P2P.P2PBridge.IsRestrictedCompetitiveCommandBlocked
                && !IsLegitimateP2PBossTier(state, checked((int)player.PlayerData.Level)))
            {
                if (state.BossTotalScore > 0 || HasAnyChallengeBossCycleScore(state))
                    session.log.Warn(
                        $"PPC P2P republish suppressed for activity {state.BossActivityNo} " +
                        $"(invalid tier: levelType={state.BossLevelType}, tierOverridden={state.BossTierOverridden}).");
                return;
            }

            long? timestamp = state.BossLastScoreTime > 0 ? state.BossLastScoreTime : null;
            bool hasKnownGrade = state.BossLevelType > 0 && Grades.Value.Any(row => row.LevelType == state.BossLevelType);
            if (hasKnownGrade && state.BossNormalTaintedActivityNo != state.BossActivityNo)
            {
                List<uint> allTotalChars = CollectAllRankCharacterIds(state, 0);
                List<string> normalViolations = allTotalChars.Count > 0
                    ? CompetitiveLegitimacy.ValidateDeployedTeam(session, allTotalChars)
                    : [];
                if (normalViolations.Count == 0)
                {
                    List<int> totalChars = BuildRankCharacterIds(state, 0);
                    long activeTotal = ActiveNormalListTotal(state);
                    if (IsValidP2PNormalScore(state.BossLevelType, 0, activeTotal))
                        P2P.P2PBridge.PublishScore(PpcBoard(state.BossActivityNo), state.BossLevelType, 0, activeTotal, totalChars, session, timestamp);
                    foreach (int sectionId in (state.BossList ?? []).Where(id => id > 0).Distinct())
                    {
                        int sectionTotal = RankScore(state, sectionId);
                        List<uint> allSectionChars = CollectAllRankCharacterIds(state, sectionId);
                        List<int> sectionChars = BuildRankCharacterIds(state, sectionId);
                        if (IsValidP2PNormalScore(state.BossLevelType, sectionId, sectionTotal)
                            && (allSectionChars.Count == 0
                                || CompetitiveLegitimacy.ValidateDeployedTeam(session, allSectionChars).Count == 0))
                            P2P.P2PBridge.PublishScore(PpcBoard(state.BossActivityNo), state.BossLevelType, sectionId, sectionTotal, sectionChars, session, timestamp);
                    }
                }
                else if (state.BossTotalScore > 0)
                {
                    session.log.Warn($"Normal PPC P2P republish suppressed (over-cap build; run /p2p check or /p2p sanitize): {normalViolations[0]}");
                }
            }
            else if (hasKnownGrade && state.BossTotalScore > 0 && state.BossNormalTaintedActivityNo == state.BossActivityNo)
            {
                session.log.Warn(
                    $"Normal PPC P2P republish suppressed for activity {state.BossActivityNo} " +
                    $"(levelType={state.BossLevelType}, tainted={state.BossNormalTaintedActivityNo}, tierOverridden={state.BossTierOverridden}).");
            }

            if (hasKnownGrade
                && state.BossChallengeTaintedActivityNo != state.BossActivityNo
                && IsUsingWeeklyDefaultIntensive(state))
            {
                int challengeLevelType = ChallengeLevelType;
                List<uint> allChallengeChars = CollectAllChallengeCharacterIds(state, 0);
                List<string> challengeViolations = allChallengeChars.Count > 0
                    ? CompetitiveLegitimacy.ValidateDeployedTeam(session, allChallengeChars)
                    : [];
                if (challengeViolations.Count > 0)
                {
                    if (HasAnyChallengeBossCycleScore(state))
                        session.log.Warn($"Intensive PPC P2P republish suppressed (over-cap build; run /p2p check or /p2p sanitize): {challengeViolations[0]}");
                    return;
                }
                List<int> bestTotalTeam = BuildChallengeCharacterIds(state, 0);
                int total = ChallengeRankTotal(state, challengeLevelType);
                if (IsValidP2PChallengeScore(challengeLevelType, 0, total))
                    P2P.P2PBridge.PublishScore(PpcChallengeBoard(state.BossActivityNo), challengeLevelType, 0, total, bestTotalTeam, session, timestamp);
                HashSet<int>? activeChallengeStages = Sections.Value
                    .FirstOrDefault(row => row.Id == state.BossChallengeSelectedSection && row.AfreshId == CurrentAfreshId)?
                    .StageId.Where(id => id > 0).ToHashSet();
                if (activeChallengeStages is not null && !activeChallengeStages.IsSubsetOf(ChallengeStageIds.Value))
                    activeChallengeStages = null;
                foreach (BossSingleChallengeHistoryRecordState record in state.BossChallengeHistory ?? [])
                {
                    if (record.StageId <= 0 || !IsValidP2PChallengeScore(challengeLevelType, record.StageId, record.Score))
                        continue;
                    if (activeChallengeStages is null || !activeChallengeStages.Contains(record.StageId))
                        continue;
                    List<uint> allStageChars = (record.Characters ?? []).Where(id => id > 0).Distinct().Select(id => (uint)id).ToList();
                    if (allStageChars.Count > 0
                        && CompetitiveLegitimacy.ValidateDeployedTeam(session, allStageChars).Count > 0)
                        continue;
                    List<int> bestStageTeam = (record.Characters ?? []).Where(id => id > 0).Distinct().Take(3).ToList();
                    P2P.P2PBridge.PublishScore(PpcChallengeBoard(state.BossActivityNo), challengeLevelType, record.StageId, record.Score, bestStageTeam, session, timestamp);
                }
            }
            else if (hasKnownGrade && HasAnyChallengeBossCycleScore(state)
                && (state.BossChallengeTaintedActivityNo == state.BossActivityNo || !IsUsingWeeklyDefaultIntensive(state)))
            {
                session.log.Warn(
                    $"Intensive PPC P2P republish suppressed for activity {state.BossActivityNo} " +
                    $"(tainted={state.BossChallengeTaintedActivityNo}, defaultIntensive={IsUsingWeeklyDefaultIntensive(state)}, tierOverridden={state.BossTierOverridden}).");
            }
        }

        private static List<uint> CollectAllChallengeCharacterIds(SimulatedBattlefieldState state, int stageId)
        {
            IEnumerable<BossSingleChallengeHistoryRecordState> records = state.BossChallengeHistory ?? [];
            if (stageId != 0)
            {
                records = records.Where(record => record.StageId == stageId);
            }
            else
            {
                HashSet<int>? activeChallengeStages = Sections.Value
                    .FirstOrDefault(row => row.Id == state.BossChallengeSelectedSection && row.AfreshId == CurrentAfreshId)?
                    .StageId.Where(id => id > 0).ToHashSet();
                if (activeChallengeStages is not null && activeChallengeStages.Count > 0)
                    records = records.Where(record => activeChallengeStages.Contains(record.StageId));
            }
            return records
                .SelectMany(record => record.Characters ?? [])
                .Where(id => id > 0)
                .Distinct()
                .Select(id => (uint)id)
                .ToList();
        }

        private static List<int> BuildChallengeCharacterIds(SimulatedBattlefieldState state, int stageId)
        {
            IEnumerable<BossSingleChallengeHistoryRecordState> records = state.BossChallengeHistory;
            if (stageId != 0)
                records = records.Where(record => record.StageId == stageId);
            return records
                .OrderByDescending(record => record.Score)
                .SelectMany(record => record.Characters)
                .Where(id => id > 0)
                .Distinct()
                .Take(3)
                .ToList();
        }

        private static (int Rank, int Total) BuildCombinedNormalRank(Player player, int sectionId)
        {
            SimulatedBattlefieldState state = player.SimulatedBattlefield;
            RankSnapshot snapshot = BuildRankSnapshot(player, sectionId);
            IReadOnlyList<P2P.P2PScoreRecord> remote = P2P.P2PBridge.GetLeaderboardScores(PpcBoard(state.BossActivityNo), state.BossLevelType, sectionId);
            if (remote.Count == 0)
                return (snapshot.Rank, snapshot.Total);

            HashSet<long> localIds = snapshot.Standings.Select(entry => entry.Player.PlayerData.Id).ToHashSet();
            List<(long Id, long Score, long Time)> merged = snapshot.Standings
                .Select(entry => (entry.Player.PlayerData.Id, (long)entry.Score, entry.Player.SimulatedBattlefield.BossLastScoreTime))
                .ToList();
            foreach (P2P.P2PScoreRecord entry in remote)
            {
                if (IsValidP2PNormalScore(state.BossLevelType, sectionId, entry.Score)
                    && localIds.Add(entry.Uid))
                    merged.Add((entry.Uid, entry.Score, entry.Timestamp));
            }

            merged.Sort((a, b) =>
            {
                int cmp = b.Score.CompareTo(a.Score);
                if (cmp != 0) return cmp;
                cmp = a.Time.CompareTo(b.Time);
                return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
            });
            int rank = snapshot.Score <= 0 ? 0 : merged.FindIndex(entry => entry.Id == player.PlayerData.Id) + 1;
            return (rank, merged.Count);
        }

        private static (int Rank, int Total, int Score, List<ChallengeRankEntry> Entries) BuildCombinedChallengeRank(Player player, int stageId)
        {
            SimulatedBattlefieldState state = player.SimulatedBattlefield;
            RankSnapshot snapshot = BuildChallengeRankSnapshot(player, stageId);
            int activityNo = state.BossActivityNo > 0 ? state.BossActivityNo : CurrentActivity(null);
            IReadOnlyList<P2P.P2PScoreRecord> remote = P2P.P2PBridge.GetLeaderboardScores(PpcChallengeBoard(activityNo), ChallengeLevelType, stageId);
            List<ChallengeRankEntry> merged = snapshot.Standings
                .Select(entry => new ChallengeRankEntry(
                    entry.Player.PlayerData.Id,
                    entry.Player.PlayerData.Name ?? string.Empty,
                    entry.Player.PlayerData.CurrHeadPortraitId,
                    entry.Player.PlayerData.CurrHeadFrameId,
                    entry.Score,
                    entry.Player.SimulatedBattlefield.BossLastScoreTime,
                    BuildChallengeCharacterIds(entry.Player.SimulatedBattlefield, stageId)))
                .ToList();
            if (remote.Count == 0)
                return (snapshot.Rank, snapshot.Total, snapshot.Score, merged);

            HashSet<long> localIds = merged.Select(entry => entry.Id).ToHashSet();
            foreach (P2P.P2PScoreRecord entry in remote)
            {
                if (!IsValidP2PChallengeScore(ChallengeLevelType, stageId, entry.Score)
                    || !localIds.Add(entry.Uid))
                    continue;
                P2P.P2PPeerProfile? prof = entry.Profile;
                merged.Add(new ChallengeRankEntry(
                    entry.Uid,
                    P2P.P2PBridge.DisplayName(entry.PeerId, prof),
                    (long)(prof?.HeadPortraitId > 0 ? prof.HeadPortraitId : P2P.P2PBridge.DefaultHeadPortraitId),
                    (long)(prof?.HeadFrameId > 0 ? prof.HeadFrameId : (uint)P2P.P2PBridge.DefaultHeadFrameId),
                    (int)Math.Min(int.MaxValue, entry.Score),
                    entry.Timestamp,
                    entry.CharacterIds.Where(id => id > 0).Distinct().Take(3).ToList()));
            }
            merged.Sort((a, b) =>
            {
                int cmp = b.Score.CompareTo(a.Score);
                if (cmp != 0) return cmp;
                cmp = a.Time.CompareTo(b.Time);
                return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
            });
            int rank = snapshot.Score <= 0 ? 0 : merged.FindIndex(entry => entry.Id == player.PlayerData.Id) + 1;
            return (rank, merged.Count, snapshot.Score, merged);
        }

        private static void SendRankPush(Session session)
        {
            (int rank, int total) = BuildCombinedNormalRank(session.player, 0);
            session.SendPush(new NotifyBossSingleRankInfo
            {
                RankType = 1,
                Rank = rank,
                TotalRank = total
            });
        }

        private static RankSnapshot BuildRankSnapshot(Player player, int sectionId)
        {
            SimulatedBattlefieldState state = player.SimulatedBattlefield;
            List<Player> participants;
            try
            {
                participants = Player.collection.Find(candidate =>
                    candidate.SimulatedBattlefield.BossActivityNo == state.BossActivityNo
                    && candidate.SimulatedBattlefield.BossLevelType == state.BossLevelType).ToList();
            }

            catch
            {
                participants = [player];
            }
            if (participants.All(candidate => candidate.PlayerData.Id != player.PlayerData.Id))
                participants.Add(player);

            List<(Player Player, int Score)> standings = participants
                .Where(candidate => !P2P.P2PBridge.IsRestrictedCompetitiveCommandBlocked
                    || (candidate.SimulatedBattlefield.BossNormalTaintedActivityNo != state.BossActivityNo
                        && !candidate.SimulatedBattlefield.BossTierOverridden))
                .Select(candidate => (candidate, RankScore(candidate.SimulatedBattlefield, sectionId)))
                .OrderByDescending(entry => entry.Item2)
                .ThenBy(entry => entry.candidate.SimulatedBattlefield.BossLastScoreTime)
                .ThenBy(entry => entry.candidate.PlayerData.Id)
                .Select(entry => (entry.candidate, entry.Item2))
                .ToList();
            bool selfTainted = P2P.P2PBridge.IsRestrictedCompetitiveCommandBlocked
                && (state.BossNormalTaintedActivityNo == state.BossActivityNo || state.BossTierOverridden);
            int score = selfTainted ? 0 : RankScore(state, sectionId);
            int selfIdx = standings.FindIndex(entry => entry.Player.PlayerData.Id == player.PlayerData.Id);
            int rank = score <= 0 || selfIdx < 0
                ? 0
                : selfIdx + 1;
            return new RankSnapshot(rank, standings.Count, score, standings);
        }
        private static RankSnapshot BuildChallengeRankSnapshot(Player player, int stageId)
        {
            int challengeLevelType = ChallengeLevelType;
            int Score(SimulatedBattlefieldState value) => stageId == 0 ? ChallengeRankTotal(value, challengeLevelType) : value.BossChallengeHistory.FirstOrDefault(record => record.StageId == stageId)?.Score ?? 0;
            SimulatedBattlefieldState state = player.SimulatedBattlefield;
            List<Player> participants;
            try { participants = Player.collection.Find(candidate => candidate.SimulatedBattlefield.BossActivityNo == state.BossActivityNo).ToList(); }
            catch { participants = [player]; }
            if (participants.All(candidate => candidate.PlayerData.Id != player.PlayerData.Id)) participants.Add(player);
            List<(Player Player, int Score)> standings = participants
                .Where(candidate => !P2P.P2PBridge.IsRestrictedCompetitiveCommandBlocked
                    || (candidate.SimulatedBattlefield.BossChallengeTaintedActivityNo != state.BossActivityNo
                        && !candidate.SimulatedBattlefield.BossTierOverridden))
                .Select(candidate => (candidate, Score(candidate.SimulatedBattlefield)))
                .Where(entry => entry.Item2 > 0).OrderByDescending(entry => entry.Item2)
                .ThenBy(entry => entry.candidate.SimulatedBattlefield.BossLastScoreTime).ThenBy(entry => entry.candidate.PlayerData.Id).ToList();
            bool selfTainted = P2P.P2PBridge.IsRestrictedCompetitiveCommandBlocked
                && (state.BossChallengeTaintedActivityNo == state.BossActivityNo || state.BossTierOverridden);
            int score = selfTainted ? 0 : Score(state);
            int selfIdx = standings.FindIndex(entry => entry.Player.PlayerData.Id == player.PlayerData.Id);
            int rank = score <= 0 || selfIdx < 0 ? 0 : selfIdx + 1;
            return new RankSnapshot(rank, standings.Count, score, standings);
        }

        private static int RankScore(SimulatedBattlefieldState state, int sectionId)
        {
            if (sectionId == 0)
                return state.BossTotalScore;
            HashSet<int> stageIds;
            try
            {
                stageIds = ResolveSection(sectionId).StageId.ToHashSet();
            }
            catch (InvalidDataException)
            {
                return 0;
            }
            return state.BossStageRecords
                .Where(record => stageIds.Contains(record.StageId))
                .Sum(record => record.MaxScore);
        }

        private static BossSingleGetRankResponse BuildRankListResponse(Player player, int level, int sectionId)
        {
            SimulatedBattlefieldState state = player.SimulatedBattlefield;
            if (level != 0 && level != state.BossLevelType)
                return new BossSingleGetRankResponse { Code = 1 };
            RankSnapshot snapshot = BuildRankSnapshot(player, sectionId);
            IReadOnlyList<P2P.P2PScoreRecord> remote = P2P.P2PBridge.GetLeaderboardScores(PpcBoard(state.BossActivityNo), state.BossLevelType, sectionId);
            if (remote.Count == 0)
            {
                return new BossSingleGetRankResponse
                {
                    Code = 0,
                    LeftTime = checked((int)RemainingTime(null)),
                    RankNum = snapshot.Rank,
                    Score = snapshot.Score,
                    HistoryNum = 0,
                    TotalCount = snapshot.Total,
                    RankList = snapshot.Standings
                        .Take(99)
                        .Select((entry, index) => (dynamic)new Dictionary<string, object>
                        {
                            ["Id"] = entry.Player.PlayerData.Id,
                            ["Name"] = entry.Player.PlayerData.Name,
                            ["HeadPortraitId"] = entry.Player.PlayerData.CurrHeadPortraitId,
                            ["HeadFrameId"] = entry.Player.PlayerData.CurrHeadFrameId,
                            ["RankNum"] = index + 1,
                            ["Score"] = entry.Score,
                            ["CharacterList"] = BuildRankCharacters(entry.Player.SimulatedBattlefield, sectionId)
                        })
                        .ToList()
                };
            }

            List<(long Id, long Score, long Time, Dictionary<string, object> Row)> merged = snapshot.Standings
                .Select(entry => (
                    entry.Player.PlayerData.Id,
                    (long)entry.Score,
                    entry.Player.SimulatedBattlefield.BossLastScoreTime,
                    new Dictionary<string, object>
                    {
                        ["Id"] = entry.Player.PlayerData.Id,
                        ["Name"] = entry.Player.PlayerData.Name,
                        ["HeadPortraitId"] = entry.Player.PlayerData.CurrHeadPortraitId,
                        ["HeadFrameId"] = entry.Player.PlayerData.CurrHeadFrameId,
                        ["Score"] = entry.Score,
                        ["CharacterList"] = BuildRankCharacters(entry.Player.SimulatedBattlefield, sectionId)
                    }))
                .ToList();
            HashSet<long> localIds = merged.Select(entry => entry.Id).ToHashSet();
            foreach (P2P.P2PScoreRecord entry in remote)
            {
                if (!IsValidP2PNormalScore(state.BossLevelType, sectionId, entry.Score)
                    || !localIds.Add(entry.Uid))
                    continue;
                P2P.P2PPeerProfile? prof = entry.Profile;
                merged.Add((
                    entry.Uid,
                    entry.Score,
                    entry.Timestamp,
                    new Dictionary<string, object>
                    {
                        ["Id"] = (long)entry.Uid,
                        ["Name"] = P2P.P2PBridge.DisplayName(entry.PeerId, prof),
                        ["HeadPortraitId"] = (long)(prof?.HeadPortraitId > 0 ? prof.HeadPortraitId : P2P.P2PBridge.DefaultHeadPortraitId),
                        ["HeadFrameId"] = (long)(prof?.HeadFrameId > 0 ? prof.HeadFrameId : (uint)P2P.P2PBridge.DefaultHeadFrameId),
                        ["Score"] = (int)Math.Min(int.MaxValue, entry.Score),
                        ["CharacterList"] = entry.CharacterIds
                            .Where(id => id > 0)
                            .Distinct()
                            .Take(3)
                            .Select(id => (dynamic)new Dictionary<string, object> { ["Id"] = id, ["LiberateLv"] = 0 })
                            .ToList()
                    }));
            }
            merged.Sort((a, b) =>
            {
                int cmp = b.Score.CompareTo(a.Score);
                if (cmp != 0) return cmp;
                cmp = a.Time.CompareTo(b.Time);
                return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
            });
            int rankNum = snapshot.Score <= 0 ? 0 : merged.FindIndex(x => x.Id == player.PlayerData.Id) + 1;
            List<dynamic> rankList = merged.Take(99).Select((entry, idx) =>
            {
                entry.Row["RankNum"] = idx + 1;
                return (dynamic)entry.Row;
            }).ToList();
            return new BossSingleGetRankResponse
            {
                Code = 0,
                LeftTime = checked((int)RemainingTime(null)),
                RankNum = rankNum,
                Score = snapshot.Score,
                HistoryNum = 0,
                TotalCount = merged.Count,
                RankList = rankList
            };
        }

        private static IEnumerable<BossSingleStageRecordState> ActiveRankStageRecords(SimulatedBattlefieldState state, int sectionId)
        {
            IEnumerable<BossSingleStageRecordState> records = state.BossStageRecords;
            if (sectionId != 0)
            {
                HashSet<int> sectionStages = ResolveSection(sectionId).StageId.ToHashSet();
                records = records.Where(record => sectionStages.Contains(record.StageId));
            }
            else if (state.BossList is { Count: > 0 })
            {
                HashSet<int> activeStages = new();
                foreach (int activeSection in state.BossList)
                {
                    if (activeSection <= 0)
                        continue;
                    try
                    {
                        activeStages.UnionWith(ResolveSection(activeSection, false).StageId.Where(id => id > 0));
                    }
                    catch (InvalidDataException)
                    {
                    }
                }
                if (activeStages.Count > 0)
                    records = records.Where(record => activeStages.Contains(record.StageId));
            }
            return records;
        }

        private static List<uint> CollectAllRankCharacterIds(SimulatedBattlefieldState state, int sectionId) =>
            ActiveRankStageRecords(state, sectionId)
                .SelectMany(record => (record.MaxCharacters ?? []).Concat(record.Characters ?? []))
                .Where(id => id > 0)
                .Distinct()
                .Select(id => (uint)id)
                .ToList();

        private static List<int> BuildRankCharacterIds(SimulatedBattlefieldState state, int sectionId) =>
            ActiveRankStageRecords(state, sectionId)
                .OrderByDescending(record => record.MaxScore)
                .SelectMany(record => record.MaxCharacters)
                .Distinct()
                .Take(3)
                .ToList();

        private static List<dynamic> BuildRankCharacters(SimulatedBattlefieldState state, int sectionId) =>
            BuildRankCharacterIds(state, sectionId)
                .Select(characterId => (dynamic)new Dictionary<string, object>
                {
                    ["Id"] = characterId,
                    ["LiberateLv"] = 0
                })
                .ToList();

        private static double AttributeValue(NpcHp npc, string key)
        {
            if (npc.AttrTable is null || !npc.AttrTable.TryGetValue(1, out dynamic? attribute))
                return 0;
            if (attribute is IDictionary<object, object> primitive)
            {
                KeyValuePair<object, object> entry = primitive.FirstOrDefault(value =>
                    string.Equals(Convert.ToString(value.Key), key, StringComparison.Ordinal));
                return entry.Key is null ? 0 : Convert.ToDouble(entry.Value, CultureInfo.InvariantCulture);
            }
            if (attribute is IDictionary<string, object> objects && objects.TryGetValue(key, out object? member))
                return Convert.ToDouble(member, CultureInfo.InvariantCulture);
            if (attribute is JObject json && json.TryGetValue(key, out JToken? token))
                return token.Value<double>();
            return 0;
        }

        private static int ScoreBySteps(double value, double step, double points, int maximum)
        {
            if (step <= 0 || points <= 0 || value <= 0)
                return 0;
            return Math.Min(maximum, checked((int)Math.Floor(value / step * points)));
        }

        private static double Coefficient(IReadOnlyList<double> values, int index)
        {
            if (index < 0 || index >= values.Count || !double.IsFinite(values[index]))
            {
                throw new InvalidDataException($"Pain Cage score coefficient index {index} is invalid.");
            }
            return values[index];
        }


        private static int CurrentActivity(long? now)
        {
            long timestamp = now ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return checked((int)TaskModule.CurrentWeeklyResetPeriod(timestamp));
        }

        private static long CurrentResetDay(long? now)
        {
            long timestamp = now ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return TaskModule.CurrentDailyResetPeriod(timestamp);
        }

        private static long RemainingTime(long? now)
        {
            long timestamp = now ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return TaskModule.RemainingSecondsInWeeklyResetPeriod(timestamp);
        }

        private static uint StableHash(string value)
        {
            uint hash = 2_166_136_261;
            foreach (char character in value)
                hash = (hash ^ character) * 16_777_619;
            return hash;
        }

        private sealed record RankSnapshot(
            int Rank,
            int Total,
            int Score,
            List<(Player Player, int Score)> Standings);

        private sealed record ChallengeRankEntry(
            long Id,
            string Name,
            long HeadPortraitId,
            long HeadFrameId,
            int Score,
            long Time,
            IReadOnlyList<int> CharacterIds);
    }
}
