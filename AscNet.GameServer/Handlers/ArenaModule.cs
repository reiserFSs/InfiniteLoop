using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Commands;
using AscNet.GameServer.Game;
using AscNet.Table.V2.client.fuben.arena;
using AscNet.Table.V2.share.fuben;
using AscNet.Table.V2.share.fuben.arena;
using MessagePack;
using Newtonsoft.Json.Linq;

namespace AscNet.GameServer.Handlers
{
    #region MsgPackScheme
#pragma warning disable CS8618
    [MessagePackObject(true)]
    public class JoinActivityResponse { public int Code { get; set; } public int ChallengeId { get; set; } }
    [MessagePackObject(true)]
    public class ScoreQueryResponse
    {
        public int Code { get; set; }
        public double WaveRate { get; set; }
        public List<dynamic> GroupPlayerList { get; set; } = new();
        public List<dynamic> TeamPlayerList { get; set; } = new();
        public int ChallengeId { get; set; }
        public int ActivityNo { get; set; }
        public int ArenaLevel { get; set; }
        public int ContributeScore { get; set; }
    }
    [MessagePackObject(true)]
    public class AreaDataResponse
    {
        public int Code { get; set; }
        public int TotalPoint { get; set; }
        public List<dynamic>? AreaList { get; set; }
        public Dictionary<int, int>? AreaDistributeMaxPointDict { get; set; }
        public List<int>? GroupFightEvents { get; set; }
    }
    [MessagePackObject(true)]
    public class GroupMemberResponse
    {
        public int Code { get; set; }
        public double WaveRate { get; set; }
        public List<dynamic> GroupPlayerList { get; set; } = new();
        public dynamic PlayerInfo { get; set; }
    }

    [MessagePackObject(true)]
    public class ArenaChallengeGetRankRequest
    {
        public int ChallengeId { get; set; }
    }

    [MessagePackObject(true)]
    public class ArenaChallengeGetRankResponse
    {
        public int Code { get; set; }
        public int ChallengeId { get; set; }
        public int Ranking { get; set; }
        public int MemberCount { get; set; }
        public ArenaChallengeRank Rank { get; set; } = new();
        public long CacheGetRankResponseTime { get; set; }
        public long BeginTime { get; set; }
        public long EndTime { get; set; }
    }

    [MessagePackObject(true)]
    public class ArenaChallengeRank
    {
        public int Id { get; set; }
        public int ActivityId { get; set; }
        public int ChallengeId { get; set; }
        public List<ArenaChallengeRankPlayer> RankPlayer { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class ArenaChallengeRankPlayer
    {
        public long PlayerId { get; set; }
        public string Name { get; set; } = string.Empty;
        public long Head { get; set; }
        public long Frame { get; set; }
        public long Level { get; set; }
        public string Sign { get; set; } = string.Empty;
        public int Score { get; set; }
        public int WinCount { get; set; }
        public int RoleId { get; set; }
        public string GuildName { get; set; } = string.Empty;
        public List<ArenaChallengeCharacterRecord> CharacterRecords { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class ArenaChallengeCharacterRecord
    {
        public int AreaId { get; set; }
        public List<int> CharacterList { get; set; } = new();
        public List<ArenaChallengeCharacterHeadInfo> CharacterHeadInfoList { get; set; } = new();
        public List<int> AbilityList { get; set; } = new();
        public List<int> PartnerList { get; set; } = new();
        public List<int> QualityList { get; set; } = new();
        public int Point { get; set; }
        public int SelectEnvironment { get; set; }
    }

    [MessagePackObject(true)]
    public class ArenaChallengeCharacterHeadInfo
    {
        public int HeadFashionId { get; set; }
        public int HeadFashionType { get; set; }
    }
#pragma warning restore CS8618
    #endregion

    internal partial class ArenaModule
    {
        private const string ConfigPath = "Configs/simulated_battlefield.json";
        private const int FightFramesPerSecond = 20;
        private static readonly string[] StageParamRecordKeys = ["WaveCostTimes", "TimePointScore"];
        private static readonly Lazy<JObject> Config = new(() => JsonSnapshot.LoadObject(ConfigPath));
        private static readonly Lazy<List<ChallengeAreaTable>> Challenges = new(() => TableReaderV2.Parse<ChallengeAreaTable>());
        private static readonly Lazy<Dictionary<int, AreaStageTable>> AreaStages = new(() => TableReaderV2.Parse<AreaStageTable>().ToDictionary(x => x.Id));
        private static readonly Lazy<Dictionary<int, MarkTable>> Marks = new(() => TableReaderV2.Parse<MarkTable>().ToDictionary(x => x.MarkId));
        private static readonly Lazy<List<ArenaGroupFightEventTable>> FightEventGroups = new(() =>
            TableReaderV2.Parse<ArenaGroupFightEventTable>()
                .OrderBy(group => group.Id)
                .ToList());

        [RequestPacketHandler("JoinActivityRequest")]
        public static void JoinActivityRequestHandler(Session session, Packet.Request packet)
        {
            ReconcileLive(session);
            var state = session.player.SimulatedBattlefield!;
            state.ArenaJoined = true;
            state.ArenaJoinActivity = state.ArenaActivityNo;
            session.player.Save();
            session.SendResponse(new JoinActivityResponse { Code = 0, ChallengeId = state.ArenaChallengeId }, packet.Id);
        }

        [RequestPacketHandler("ScoreQueryRequest")]
        public static void ScoreQueryRequestHandler(Session session, Packet.Request packet)
        {
            ReconcileLive(session);
            var state = session.player.SimulatedBattlefield!;
            List<dynamic> groupPlayers = BuildGroupPlayerList(session);
            session.SendResponse(new ScoreQueryResponse
            {
                Code = 0, WaveRate = 0, GroupPlayerList = groupPlayers, TeamPlayerList = [],
                ChallengeId = state.ArenaChallengeId, ActivityNo = state.ArenaActivityNo,
                ArenaLevel = state.ArenaLevel, ContributeScore = state.ArenaContributeScore
            }, packet.Id);
        }

        [RequestPacketHandler("AreaDataRequest")]
        public static void AreaDataRequestHandler(Session session, Packet.Request packet) =>
            session.SendResponse(BuildAreaData(session), packet.Id);

        [RequestPacketHandler("GroupMemberRequest")]
        public static void GroupMemberRequestHandler(Session session, Packet.Request packet)
        {
            ReconcileLive(session);
            Dictionary<string, object> info = BuildPlayerInfo(session);
            List<dynamic> groupPlayers = BuildGroupPlayerList(session);
            session.SendResponse(new GroupMemberResponse { Code = 0, WaveRate = 0, GroupPlayerList = groupPlayers, PlayerInfo = info }, packet.Id);
        }

        [RequestPacketHandler("ArenaChallengeGetRankRequest")]
        public static void ArenaChallengeGetRankRequestHandler(Session session, Packet.Request packet)
        {
            ArenaChallengeGetRankRequest request = packet.Deserialize<ArenaChallengeGetRankRequest>();
            session.SendResponse(BuildChallengeRankResponse(session, request.ChallengeId), packet.Id);
        }

        internal static (ActivityResultNotify? Result, NotifyArenaActivity Activity) ReconcileLogin(Session session, long? now = null) =>
            ReconcileLoginCore(session, now, out _);

        private static bool IsActiveArenaFight(Session session) =>
            session.fight is { PreFight.PreFightData.SelectAreaId: > 0 } activeFight
            && IsArenaStage(activeFight.PreFight.PreFightData.StageId);

        private static (ActivityResultNotify? Result, NotifyArenaActivity Activity) ReconcileLoginCore(Session session, long? now, out bool notifyChanged)
        {
            Player player = session.player;
            player.SimulatedBattlefield ??= new();
            var state = player.SimulatedBattlefield;
            bool tierRestored = EnforceP2PTierLegitimacy(player, state);
            int activity = CurrentActivity(now);
            ActivityResultNotify? result = null;
            bool bracketUpdated = false;
            if (state.ArenaActivityNo == 0)
            {
                ChallengeAreaTable initial = ResolveInitialChallenge((int)player.PlayerData.Level);
                state.ArenaLevel = initial.ArenaLv;
                state.ArenaChallengeId = initial.ChallengeId;
                state.ArenaContributeScore = 0;
                state.ArenaProtectedScore = 0;
                state.ArenaTierOverridden = false;
                state.ArenaCleanLevel = initial.ArenaLv;
                state.ArenaCleanContributeScore = 0;
                state.ArenaCleanProtectedScore = 0;
                state.ArenaCleanTierSuspended = false;
                state.ArenaActivityNo = activity;
                state.ArenaJoined = false;
                state.ArenaJoinActivity = 0;
                ResetPoints(state);
                TaskModule.ResetArenaTasks(session);
                player.Save();
            }
            else if (state.ArenaActivityNo != activity)
            {
                result = SettleCycle(session, state);
                state.ArenaActivityNo = activity;
                state.ArenaJoined = false;
                state.ArenaJoinActivity = 0;
                ResetPoints(state);
                if (state.ArenaCleanTierSuspended)
                    _ = SyncChallengeBracketForPlayerLevel(player, state);
                TaskModule.ResetArenaTasks(session);
                player.Save();
            }
            else
            {
                if (!IsActiveArenaFight(session))
                    bracketUpdated = SyncChallengeBracketForPlayerLevel(player, state);
                bool taintCleared = ClearZeroPointP2PTaint(player, state);
                if (tierRestored || bracketUpdated || taintCleared)
                    player.Save();
            }
            notifyChanged = tierRestored || bracketUpdated;
            return (result, BuildActivity(player, now));
        }

        internal static void ReconcileReconnect(Session session) => _ = ReconcileLive(session);

        internal static void OnPlayerLevelChanged(Session session)
        {
            if (session.player?.SimulatedBattlefield is null || IsActiveArenaFight(session))
                return;
            SimulatedBattlefieldState state = session.player.SimulatedBattlefield;
            int beforeChallengeId = state.ArenaChallengeId;
            _ = ReconcileLive(session);
            if (state.ArenaChallengeId != beforeChallengeId && state.ArenaPoint > 0)
                PublishCurrentScoreIfEligible(session);
        }

        private static bool ReconcileLive(Session session)
        {
            (ActivityResultNotify? result, NotifyArenaActivity activity) = ReconcileLoginCore(session, null, out bool notifyChanged);
            if (result is null && !notifyChanged)
                return false;
            if (result is not null)
                session.SendPush(result);
            session.SendPush(activity);
            TaskModule.SendCurrentTaskBatch(session, CurrentTaskIds(session.player));
            return result is not null;
        }

        internal static NotifyArenaActivity BuildLoginData(Player player, long? now = null)
        {
            EnsureCurrent(player, now);
            SimulatedBattlefieldState state = player.SimulatedBattlefield!;
            bool changed = EnforceP2PTierLegitimacy(player, state);
            if (state.ArenaActivityNo == CurrentActivity(now))
            {
                if (SyncChallengeBracketForPlayerLevel(player, state))
                    changed = true;
                if (ClearZeroPointP2PTaint(player, state))
                    changed = true;
            }
            if (changed)
            {
                try { player.Save(); } catch { }
            }
            return BuildActivity(player, now);
        }

        internal static int[] CurrentTaskIds(Player player)
        {
            EnsureCurrent(player);
            SimulatedBattlefieldState state = player.SimulatedBattlefield!;
            int playerLevel = checked((int)player.PlayerData.Level);
            ChallengeAreaTable challenge = P2P.P2PBridge.IsRestrictedCompetitiveCommandBlocked && !HasEarnedArenaTier(state, playerLevel)
                ? ResolveLegitimateP2PTarget(playerLevel, state).Challenge
                : Challenges.Value.SingleOrDefault(row => row.ChallengeId == state.ArenaChallengeId)
                    ?? throw new InvalidDataException($"No Arena challenge {state.ArenaChallengeId} for current activity.");
            return challenge.TaskId.Where(taskId => taskId > 0).ToArray();
        }

        internal static bool IsCurrentTask(SimulatedBattlefieldState? state, int taskId, long now) =>
            state is not null && state.ArenaActivityNo == CurrentActivity(now)
            && Challenges.Value.Any(challenge => challenge.ChallengeId == state.ArenaChallengeId
                && challenge.TaskId.Contains(taskId));

        public static bool IsArenaStage(uint stageId) => AreaStages.Value.Values
            .Any(area => IsSupportedArea(area) && ResolveConfiguredStageId(area) == checked((int)stageId));

        public static ArenaResult? RecordFightResult(Session session, FightSettleResult result)
        {
            bool isDeath = !result.IsWin && IsAllTeamDead(result);
            Fight? activeFight = session.fight;
            if ((!result.IsWin && !isDeath) || result.IsForceExit || !IsArenaStage(result.StageId)
                || activeFight is null
                || activeFight.PreFight.PreFightData.StageId != result.StageId)
                return null;
            if (ReconcileLive(session))
                return null;
            var state = session.player.SimulatedBattlefield!;
            if (!state.ArenaJoined || state.ArenaJoinActivity != state.ArenaActivityNo)
                return null;
            if (activeFight.ArenaChallengeId > 0
                && (activeFight.ArenaChallengeId != state.ArenaChallengeId
                    || activeFight.ArenaActivityNo != state.ArenaActivityNo))
                return null;
            int selectedAreaId = activeFight.PreFight.PreFightData.SelectAreaId;
            List<int> activeAreas = SelectedAreas(state.ArenaActivityNo, session.player.PlayerData.Id,
                ResolveActiveChallenge(state, (int)session.player.PlayerData.Level), EffectiveZoneOverride(state));
            if (!activeAreas.Contains(selectedAreaId)
                || !AreaStages.Value.TryGetValue(selectedAreaId, out AreaStageTable? areaStage)
                || ResolveConfiguredStageId(areaStage) != checked((int)result.StageId)
                || !Marks.Value.TryGetValue(areaStage.MarkId, out MarkTable? mark))
                return null;
            int areaId = selectedAreaId;

            int passTimeLimit = ArenaStageDataset.PassTimeLimit(areaId, result.StageId, areaStage.MarkId, areaStage.Desc) ?? 0;
            long activeFrames = Math.Max(0, result.SettleFrame - result.StartFrame - result.PauseFrame);
            int fightTime = checked((int)Math.Min(int.MaxValue, activeFrames / FightFramesPerSecond));
            int timeLeft = isDeath ? 0 : Math.Max(0, passTimeLimit - fightTime);

            Dictionary<string, double> metrics = Metrics(result);
            metrics["LeftTime"] = timeLeft;
            int enemyPoint = Evaluate(MarkExpression(mark.MarkId, "EnemyHpPoint", mark.EnemyHpPoint), metrics, mark.MaxEnemyHpPoint);
            int myHpPoint = Evaluate(MarkExpression(mark.MarkId, "MyHpPoint", mark.MyHpPoint), metrics, mark.MaxMyHpPoint);
            int timePoint = Evaluate(MarkExpression(mark.MarkId, "TimePoint", mark.TimePoint), metrics, mark.MaxTimePoint);
            int npcPoint = Evaluate(MarkExpression(mark.MarkId, "NpcGroupPoint", mark.NpcGroupPoint), metrics, mark.MaxNpcGroupPoint);
            int point = Math.Clamp(enemyPoint + myHpPoint + timePoint + npcPoint, mark.MinPoint, mark.MaxPoint);
            // Several areas (e.g. Nihil and an Entropic Distortion tab) share one StageId, so the best is tracked per area only.
            int oldArea = state.ArenaAreaMaxPoints.GetValueOrDefault(areaId);
            int oldStage = oldArea;
            if (point > oldArea)
            {
                RecordStageBestRecords(state, areaId, result);
                RecordAreaLineup(session, state, areaId, point, activeFight.PreFight.PreFightData);
                state.ArenaStageMaxPoints[result.StageId] = Math.Max(point, state.ArenaStageMaxPoints.GetValueOrDefault(result.StageId));
                state.ArenaAreaMaxPoints[areaId] = point;
                List<string> teamViolations = CompetitiveLegitimacy.ValidateDeployedTeam(session, activeFight.PreFight.PreFightData.CardIds);
                if (!P2P.P2PBridge.IsEnabled || HasActiveScoreModifier(state, mark.MarkId) || teamViolations.Count > 0)
                {
                    if (teamViolations.Count > 0)
                        session.log.Warn($"War Zone P2P publish suppressed (over-cap build; run /p2p check or /p2p sanitize): {teamViolations[0]}");
                    state.ArenaTaintedActivityNo = state.ArenaActivityNo;
                }
                state.ArenaPoint = activeAreas.Sum(activeAreaId => state.ArenaAreaMaxPoints.GetValueOrDefault(activeAreaId));
                foreach (int type in activeAreas.SelectMany(activeAreaId => AreaStages.Value[activeAreaId].DistributeTypes).Distinct())
                    state.ArenaDistributeMaxPoints[type] = activeAreas
                        .Where(activeAreaId => AreaStages.Value[activeAreaId].DistributeTypes.Contains(type))
                        .Sum(activeAreaId => state.ArenaAreaMaxPoints.GetValueOrDefault(activeAreaId));
                state.ArenaLastPointTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                session.player.Save();
                if (CanPublishP2PScore(state, mark.MarkId))
                {
                    List<P2P.P2PArenaAreaRecord> arenaRecords = BuildP2PArenaRecords(state, activeAreas);
                    if (IsValidP2PScore(state.ArenaChallengeId, state.ArenaActivityNo, state.ArenaPoint, arenaRecords))
                    {
                        List<int> deployedIds = arenaRecords
                            .SelectMany(r => r.CharacterList)
                            .Where(id => id > 0)
                            .Distinct()
                            .Take(12)
                            .ToList();
                        P2P.P2PBridge.PublishScore("warzone", state.ArenaChallengeId, state.ArenaActivityNo, state.ArenaPoint, deployedIds, session, state.ArenaLastPointTime, arenaRecords);
                    }
                }
                else if (P2P.P2PBridge.IsEnabled && teamViolations.Count == 0)
                {
                    session.log.Warn(
                        $"War Zone P2P publish suppressed for activity {state.ArenaActivityNo} " +
                        $"(challenge={state.ArenaChallengeId}, tainted={state.ArenaTaintedActivityNo}, tierOverridden={state.ArenaTierOverridden}).");
                }
            }
            int areaPoint = state.ArenaAreaMaxPoints.GetValueOrDefault(areaId);
            return new ArenaResult
            {
                FightTime = fightTime, TimeLeft = timeLeft,
                KillEnemy = checked((int)metrics["KillNum"]), TimePoint = timePoint,
                Point = point, OldPoint = oldStage,
                EnemyHurt = mark.EnemyHpPoint.Contains("EnemyHp", StringComparison.Ordinal) ? checked((int)Math.Min(int.MaxValue, metrics["EnemyHp"])) : checked((int)metrics["KillNum"]),
                EnemyPoint = enemyPoint, MyHpLeft = checked((int)metrics["Hp"]), MyHpPoint = myHpPoint,
                NpcGroup = checked((int)metrics["NpcGroup"]), NpcGroupPoint = npcPoint,
                OldArenaMaxPoint = oldArea, ArenaMaxPoint = areaPoint
            };
        }

        private static ActivityResultNotify SettleCycle(Session session, SimulatedBattlefieldState state)
        {
            ChallengeAreaTable old = Challenges.Value.SingleOrDefault(row => row.ChallengeId == state.ArenaChallengeId)
                ?? throw new InvalidDataException($"No Arena challenge {state.ArenaChallengeId} for settled activity.");
            bool cycleTainted = state.ArenaTaintedActivityNo == state.ArenaActivityNo;
            bool hasScore = state.ArenaPoint > 0 && !(P2P.P2PBridge.IsRestrictedCompetitiveCommandBlocked && cycleTainted);
            if (!P2P.P2PBridge.IsEnabled && cycleTainted && hasScore)
            {
                SnapshotCleanArenaTierIfNeeded(session.player, state);
                state.ArenaTierOverridden = true;
            }
            int rank = hasScore ? 1 : old.JoinNum;
            int maxContributeScore = RequiredInt(ActivityConfig, "MaxContributeScore");
            int maxProtectedScore = RequiredInt(ActivityConfig, "MaxProtectedScore");
            int currentContributeScore = Math.Clamp(state.ArenaContributeScore, 0, maxContributeScore);
            int currentProtectedScore = Math.Clamp(state.ArenaProtectedScore, 0, maxProtectedScore);
            List<int> arenaLevels = TableReaderV2.Parse<ArenaLevelTable>().Select(x => x.Id).Distinct().OrderBy(x => x).ToList();
            int oldLevelIndex = arenaLevels.IndexOf(old.ArenaLv);
            int highestArenaLevel = arenaLevels[^1];
            int promotionCost = Math.Max(0, old.DanUpRankCostContributeScore);
            bool promote = hasScore
                && old.DanUpRank > 0
                && rank <= old.DanUpRank
                && currentContributeScore >= promotionCost;
            bool canDemote = oldLevelIndex > 0 && old.DownRewardId > 0;
            bool keep = hasScore && rank <= old.DanKeepRank || !canDemote;
            bool demotionPending = !promote && !keep && canDemote;
            if (hasScore)
                currentProtectedScore = Math.Min(maxProtectedScore, checked(currentProtectedScore + Math.Max(0, old.ProtectScore)));
            bool protectedDemotion = demotionPending
                && old.ArenaLv < highestArenaLevel
                && currentProtectedScore >= maxProtectedScore;
            if (protectedDemotion)
                currentProtectedScore -= maxProtectedScore;
            bool demote = demotionPending && !protectedDemotion;
            int newLevelIndex = Math.Clamp(oldLevelIndex + (promote ? 1 : demote ? -1 : 0), 0, arenaLevels.Count - 1);
            int newLevel = arenaLevels[newLevelIndex];
            int rewardId = promote ? old.UpRewardId : demote ? old.DownRewardId : old.KeepRewardId;
            int earnedMerit = hasScore && rank <= old.ContributeScore.Count ? Math.Max(0, old.ContributeScore[rank - 1]) : 0;
            state.ArenaContributeScore = Math.Min(
                maxContributeScore,
                checked(currentContributeScore - (promote ? promotionCost : 0) + earnedMerit));
            state.ArenaProtectedScore = currentProtectedScore;
            ChallengeAreaTable next = ResolveChallenge(newLevel, (int)session.player.PlayerData.Level);
            state.ArenaLevel = newLevel;
            state.ArenaChallengeId = next.ChallengeId;
            if (!state.ArenaTierOverridden && !state.ArenaCleanTierSuspended)
            {
                state.ArenaCleanLevel = newLevel;
                state.ArenaCleanContributeScore = state.ArenaContributeScore;
                state.ArenaCleanProtectedScore = state.ArenaProtectedScore;
            }
            var goods = RewardHandler.GetRewardGoods(rewardId);
            long rewardTime = DateTimeOffset.Now.ToUnixTimeSeconds();
            bool inventoryChanged = false;
            foreach (var good in goods)
            {
                RewardType? rewardType = RewardHandler.GetRewardType(good);
                if (rewardType == RewardType.Item)
                {
                    session.inventory.Do(good.TemplateId, good.Count);
                    inventoryChanged = true;
                }
                else if (rewardType == RewardType.Medal)
                {
                    int medalId = good.Params.FirstOrDefault();
                    if (medalId <= 0)
                        throw new InvalidDataException($"Arena reward {rewardId} contains malformed medal goods {good.Id}.");
                    if (!session.player.UnlockedMedals.Any(medal => medal.Id == medalId))
                    {
                        session.player.UnlockedMedals.Add(new MedalUnlockState
                        {
                            Id = medalId,
                            Time = rewardTime,
                            KeepTime = 0
                        });
                    }
                }
                else if (rewardType == RewardType.ChatBoard)
                {
                    RewardHandler.UnlockChatBoardReward(good.TemplateId, session.player, rewardTime);
                }
                else
                {
                    throw new InvalidDataException($"Arena reward {rewardId} contains unsupported goods {good.Id} of type {rewardType?.ToString() ?? "<unknown>"}.");
                }
            }
            if (inventoryChanged)
                session.inventory.Save();
            return new ActivityResultNotify
            {
                ChallengeId = old.ChallengeId, GroupRank = rank, Point = state.ArenaPoint,
                OldArenaLevel = old.ArenaLv, NewArenaLevel = newLevel, IsProtected = protectedDemotion,
                ContributeScore = state.ArenaContributeScore,
                RewardGoodsList = goods.Select(x => new ActivityResultNotify.ActivityResultNotifyRewardGoods
                {
                    RewardType = (int)(RewardHandler.GetRewardType(x) ?? RewardType.Item),
                    TemplateId = RewardHandler.GetRewardType(x) == RewardType.Medal
                        ? x.Params.FirstOrDefault()
                        : x.TemplateId,
                    Count = x.Count,
                    Id = checked((uint)x.Id),
                    IsGift = false,
                    RewardMulti = 0
                }).ToList()
            };
        }

        internal static bool ApplyPreFight(
            Session session,
            PreFightRequest.PreFightRequestPreFightData request,
            PreFightResponse response) =>
            ApplyPreFight(session, request, response, out _, out _);

        internal static bool ApplyPreFight(
            Session session,
            PreFightRequest.PreFightRequestPreFightData request,
            PreFightResponse response,
            out int hydratedChallengeId,
            out int hydratedActivityNo)
        {
            hydratedChallengeId = 0;
            hydratedActivityNo = 0;
            if (ReconcileLive(session))
                return false;
            SimulatedBattlefieldState state = session.player.SimulatedBattlefield!;
            if (!state.ArenaJoined || state.ArenaJoinActivity != state.ArenaActivityNo)
                return false;

            if (!AreaStages.Value.TryGetValue(request.SelectAreaId, out AreaStageTable? area)
                || ResolveConfiguredStageId(area) != checked((int)request.StageId))
            {
                return false;
            }

            ChallengeAreaTable challenge = ResolveActiveChallenge(state, (int)session.player.PlayerData.Level);
            List<int> selectedAreas = SelectedAreas(state.ArenaActivityNo, session.player.PlayerData.Id, challenge, EffectiveZoneOverride(state));
            int selectedAreaIndex = selectedAreas.IndexOf(request.SelectAreaId);
            if (selectedAreaIndex < 0)
                return false;

            List<int> groupIds = SelectedGroupFightEventIds(
                state.ArenaActivityNo,
                session.player.PlayerData.Id,
                selectedAreas);
            ArenaGroupFightEventTable? group = selectedAreaIndex < groupIds.Count
                ? FightEventGroups.Value.FirstOrDefault(candidate => candidate.Id == groupIds[selectedAreaIndex])
                : null;
            // Client XArenaAgency: ArenaSelectIndex = SelectBuffIndex-1 indexes AreaStage.BuffIds/DistributeTypes (zone tab); each tab carries its own support event.
            int zoneIndex = request.ArenaSelectIndex;
            if (group is null
                || zoneIndex < 0
                || zoneIndex >= area.BuffIds.Count
                || zoneIndex >= area.DistributeTypes.Count
                || area.BuffIds[zoneIndex] <= 0)
            {
                return false;
            }

            int supportEvent = TabSupportEvent(area, group, zoneIndex);
            response.FightData.EventIds = new List<dynamic> { area.BuffIds[zoneIndex] }
                .Concat(supportEvent > 0 ? [supportEvent] : Array.Empty<dynamic>())
                .ToList();
            response.FightData.FightEventsWithLevel = new List<dynamic>();
            if (!ArenaStageDataset.TryHydrate(request.SelectAreaId, request.StageId, area.MarkId, area.Desc, response.FightData))
                return false;
            ChallengeAreaTable reference = Challenges.Value.Single(row => row.ChallengeId == ArenaStageDataset.LevelReferenceChallengeId(
                request.SelectAreaId, request.StageId, area.MarkId, area.Desc));
            // AscNet policy (no retail tier->level source exists): NPC levels are the captured ones scaled by ChallengeArea
            // MinWaveRate/MaxWaveRate midpoint ratio (current / captured challenge), amplified by (AvgScore / refAvgScore)^1.75
            // for tiers above the captured reference (Hero/Legend, accounting for ReviseId 209 3x HP), plus /warzone fluctuation.
            ArenaStageDataset.ScaleLevels(response.FightData, TierLevelScale(challenge, reference) * FluctuationFactor(state));
            int distributionType = area.DistributeTypes[zoneIndex];
            int distributionMaximum = state.ArenaDistributeMaxPoints.GetValueOrDefault(distributionType);
            Dictionary<string, object?> stageParams = response.FightData.StageParams as Dictionary<string, object?>
                ?? new Dictionary<string, object?>();
            stageParams["DistributeMaxScore"] = distributionMaximum.ToString();
            stageParams["MarkId"] = area.MarkId.ToString();
            // The capture's first run carries "[]" for both keys and the fight returns them as settle list records.
            // AscNet policy (retail echo not captured): send the best-point run's lists back in the same "[a,b]" form,
            // so the fight shows the per-wave timer/score of the best run.
            // Keyed by area and stage: several areas share one StageId (e.g. an Entropic Distortion tab and Nihil Floating Platform).
            if (state.ArenaAreaStageBestRecords?.TryGetValue(BestRecordKey(request.SelectAreaId, request.StageId), out Dictionary<string, List<int>>? bestRecords) == true)
                foreach ((string key, List<int> values) in bestRecords.Where(entry => StageParamRecordKeys.Contains(entry.Key)))
                    stageParams[key] = "[" + string.Join(",", values) + "]";
            response.FightData.StageParams = stageParams;
            hydratedChallengeId = challenge.ChallengeId;
            hydratedActivityNo = state.ArenaActivityNo;
            return true;
        }

        // Called when a run beats the area's best: its per-wave lists replace that area/stage's echoed records.
        private static void RecordStageBestRecords(SimulatedBattlefieldState state, int areaId, FightSettleResult result)
        {
            state.ArenaAreaStageBestRecords ??= new();
            string key = BestRecordKey(areaId, result.StageId);
            Dictionary<string, List<int>> bestRecords = StageParamRecordKeys
                .Where(recordKey => result.StringToListIntRecord?.GetValueOrDefault(recordKey) is { Count: > 0 })
                .ToDictionary(recordKey => recordKey, recordKey => result.StringToListIntRecord![recordKey].ToList());
            if (bestRecords.Count > 0)
                state.ArenaAreaStageBestRecords[key] = bestRecords;
            else
                state.ArenaAreaStageBestRecords.Remove(key);
        }

        private static string BestRecordKey(int areaId, uint stageId) =>
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{areaId}:{stageId}");

        private static AreaDataResponse BuildAreaData(Session session)
        {
            ReconcileLive(session);
            var state = session.player.SimulatedBattlefield!;
            if (!state.ArenaJoined || state.ArenaJoinActivity != state.ArenaActivityNo)
                return new AreaDataResponse { Code = 20044029, TotalPoint = 0, AreaList = null, AreaDistributeMaxPointDict = null, GroupFightEvents = null };
            ChallengeAreaTable challenge = ResolveActiveChallenge(state, (int)session.player.PlayerData.Level);
            List<int> selected = SelectedAreas(state.ArenaActivityNo, session.player.PlayerData.Id, challenge, EffectiveZoneOverride(state));
            List<dynamic> areas = selected.Select(areaId => (dynamic)new Dictionary<string, object?>
            {
                ["AreaId"] = areaId, ["Lock"] = 0, ["Point"] = state.ArenaAreaMaxPoints.GetValueOrDefault(areaId),
                ["LordList"] = new[] { BuildAreaLeader(session, state.ArenaAreaMaxPoints.GetValueOrDefault(areaId)) },
                ["StageInfos"] = ResolveConfiguredStageId(AreaStages.Value.GetValueOrDefault(areaId)) is { } configuredStageId
                    && state.ArenaAreaMaxPoints.TryGetValue(areaId, out int stagePoint)
                        ? new List<Dictionary<string, object>> { new() { ["StageId"] = (uint)configuredStageId, ["Point"] = stagePoint } }
                        : null,
            }).ToList();
            Dictionary<int, int> maxima = AreaStages.Value.Values
                .Where(candidate => candidate.IsAbandoned == 0)
                .SelectMany(candidate => candidate.DistributeTypes)
                .Where(type => type > 0)
                .Distinct()
                .ToDictionary(type => type, type => state.ArenaDistributeMaxPoints.GetValueOrDefault(type));
            List<int> events = SelectedGroupFightEventIds(
                state.ArenaActivityNo,
                session.player.PlayerData.Id,
                selected);
            return new AreaDataResponse { Code = 0, TotalPoint = state.ArenaPoint, AreaList = areas, AreaDistributeMaxPointDict = maxima, GroupFightEvents = events };
        }
        // Retail pairs each zone with support buffs of its element (capture: Laser Alloy -> 4174 Thunderstrike,
        // Nihil Floating Platform -> 4185 Raven's Dirge), one buff per zone tab: an effect zone's two tabs each get
        // their own. No table links them, so as AscNet policy a group is eligible when it has one event per tab and
        // each tab (AreaDistributeType) has an event whose ArenaAreaBuffDetails affix icon is that tab's element; a
        // Chaos tab (no Chaos support buff exists) accepts any event. When no group matches, any group with one event
        // per tab is used. The key names below translate AreaDistributeType.Desc into those icon names.
        private static readonly Dictionary<int, string> DistributeTypeAffix = new()
        {
            [1] = "Wuli", [2] = "Bingshuang", [3] = "Huoyan", [4] = "LeiDian", [5] = "Anneng", [6] = "Nihility",
            [7] = "Dianshu", [8] = "Zhanji", [9] = "Fubing", [10] = "Fenshao", [11] = "Anyan"
        };
        private static readonly Lazy<Dictionary<int, string>> SupportBuffAffix = new(() =>
            TableReaderV2.Parse<ArenaAreaBuffDetailsTable>().ToDictionary(row => row.Id,
                row => Path.GetFileNameWithoutExtension(row.Icon ?? string.Empty).Replace("IconAffix", "").Replace("Up", "")));

        private static bool MatchesTab(int distributeType, int eventId) =>
            !DistributeTypeAffix.TryGetValue(distributeType, out string? element)
            || (SupportBuffAffix.Value.TryGetValue(eventId, out string? affix) && affix == element);

        // Assigns each tab a distinct event that matches it, or null when the group cannot cover every tab.
        private static int[]? AssignTabEvents(IReadOnlyList<int> tabs, IReadOnlyList<int> events)
        {
            if (events.Count != tabs.Count) return null;
            IEnumerable<IReadOnlyList<int>> orders = events.Count == 2 ? [events, [events[1], events[0]]] : [events];
            return orders.FirstOrDefault(order => tabs.Select((tab, index) => MatchesTab(tab, order[index])).All(ok => ok))?.ToArray();
        }

        private static List<int> GroupEvents(ArenaGroupFightEventTable group) => group.FightEvents.Where(eventId => eventId > 0).ToList();

        private static List<ArenaGroupFightEventTable> SupportGroupsFor(int areaId)
        {
            List<int> tabs = AreaStages.Value.GetValueOrDefault(areaId)?.DistributeTypes.Where(type => type > 0).ToList() ?? [];
            List<ArenaGroupFightEventTable> sized = FightEventGroups.Value.Where(group => GroupEvents(group).Count == tabs.Count).ToList();
            List<ArenaGroupFightEventTable> eligible = sized.Where(group => AssignTabEvents(tabs, GroupEvents(group)) is not null).ToList();
            return eligible.Count > 0 ? eligible : sized.Count > 0 ? sized : FightEventGroups.Value;
        }

        // The support event applied in a fight for the selected tab: the group event matched to that tab.
        private static int TabSupportEvent(AreaStageTable area, ArenaGroupFightEventTable group, int tabIndex)
        {
            List<int> events = GroupEvents(group);
            int[]? assigned = AssignTabEvents(area.DistributeTypes.Where(type => type > 0).ToList(), events);
            return assigned is not null ? assigned[tabIndex] : events.ElementAtOrDefault(tabIndex);
        }

        private static List<int> SelectedGroupFightEventIds(int activityNo, long playerId, IReadOnlyList<int> selectedAreas)
        {
            playerId = EffectiveRotationSeed(playerId);
            if (FightEventGroups.Value.Count == 0)
                return [];

            return selectedAreas.Select(areaId =>
            {
                List<ArenaGroupFightEventTable> groups = SupportGroupsFor(areaId);
                return groups[(int)(StableAreaHash(activityNo, playerId, areaId) % (uint)groups.Count)].Id;
            }).ToList();
        }


        private static int? ResolveConfiguredStageId(AreaStageTable? area)
        {
            if (area is null)
                return null;

            int arenaIndex = ActivityConfig.Value<int>("ArenaIndex");
            int stageIndex = arenaIndex - 1;
            if (stageIndex < 0 || stageIndex >= area.StageId.Count)
                throw new InvalidDataException($"{ConfigPath}: ArenaIndex {arenaIndex} is invalid for AreaStage {area.Id}.");

            int stageId = area.StageId[stageIndex];
            if (stageId <= 0)
                throw new InvalidDataException($"AreaStage {area.Id} has invalid StageId {stageId} at ArenaIndex {arenaIndex}.");
            return stageId;
        }

        private static NotifyArenaActivity BuildActivity(Player player, long? now)
        {
            var state = player.SimulatedBattlefield!;
            long team = CycleTeamTime(now);
            long end = team + RequiredLong(ActivityConfig, "FightDurationSeconds");
            ChallengeAreaTable challenge = ResolveActiveChallenge(state, (int)player.PlayerData.Level);
            return new NotifyArenaActivity
            {
                ActivityNo = state.ArenaActivityNo, ChallengeId = state.ArenaChallengeId,
                Status = ActivityConfig.Value<int>("Status"), NextStatusTime = checked((uint)end),
                ArenaLevel = state.ArenaLevel, JoinActivity = state.ArenaJoined ? 1 : 0,
                UnlockCount = challenge.DayUnlockNum,
                TeamTime = checked((uint)team), FightTime = checked((uint)team),
                ResultTime = checked((uint)end), MaxPointStageList = state.ArenaStageMaxPoints.Keys.Where(IsArenaStage).ToList(),
                ContributeScore = state.ArenaContributeScore, ProtectedScore = state.ArenaProtectedScore,
                ArenaIndex = ActivityConfig.Value<int>("ArenaIndex")
            };
        }

        private static Dictionary<string, object> BuildAreaLeader(Session session, int point)
        {
            Dictionary<string, object> info = BuildPlayerInfo(session);
            info["Point"] = point;
            return info;
        }

        internal static bool IsValidP2PScore(
            int challengeId,
            int activityNo,
            long score,
            IReadOnlyList<P2P.P2PArenaAreaRecord>? arenaRecords)
        {
            ChallengeAreaTable? challenge = Challenges.Value.SingleOrDefault(row => row.ChallengeId == challengeId);
            return challenge is not null && IsValidP2PScore(challenge, activityNo, score, arenaRecords);
        }

        private static bool IsValidP2PScore(
            ChallengeAreaTable challenge,
            int activityNo,
            long score,
            IReadOnlyList<P2P.P2PArenaAreaRecord>? arenaRecords)
        {
            if (activityNo <= 0 || score <= 0 || score > int.MaxValue)
                return false;

            List<int> activeAreas;
            try
            {
                activeAreas = SelectedAreas(activityNo, SharedP2PRotationSeed, challenge, 0);
            }
            catch (InvalidDataException)
            {
                return false;
            }

            Dictionary<int, (int MinPoint, int MaxPoint)> areaBounds = new();
            long maxTotal = 0;
            foreach (int areaId in activeAreas)
            {
                if (!AreaStages.Value.TryGetValue(areaId, out AreaStageTable? areaStage)
                    || !Marks.Value.TryGetValue(areaStage.MarkId, out MarkTable? mark))
                    return false;
                areaBounds[areaId] = (mark.MinPoint, mark.MaxPoint);
                maxTotal += mark.MaxPoint;
            }

            if (maxTotal <= 0 || score > maxTotal)
                return false;

            if (arenaRecords is null || arenaRecords.Count == 0)
                return true;

            HashSet<int> seenAreas = [];
            long recordedSum = 0;
            foreach (P2P.P2PArenaAreaRecord rec in arenaRecords)
            {
                if (rec.AreaId <= 0
                    || !areaBounds.TryGetValue(rec.AreaId, out (int MinPoint, int MaxPoint) bounds)
                    || !seenAreas.Add(rec.AreaId))
                    return false;
                if (rec.Point <= 0 || rec.Point < bounds.MinPoint || rec.Point > bounds.MaxPoint)
                    return false;
                if (!CompetitiveLegitimacy.IsValidRemoteLineup(rec))
                    return false;
                recordedSum += rec.Point;
            }

            long unrecordedMax = 0;
            foreach (KeyValuePair<int, (int MinPoint, int MaxPoint)> kvp in areaBounds)
            {
                if (!seenAreas.Contains(kvp.Key))
                    unrecordedMax += kvp.Value.MaxPoint;
            }

            return recordedSum <= score && (score - recordedSum) <= unrecordedMax;
        }

        private static List<dynamic> BuildGroupPlayerList(Session session)
        {
            var state = session.player.SimulatedBattlefield!;
            Dictionary<string, object> self = BuildPlayerInfo(session);
            ChallengeAreaTable? challenge = Challenges.Value.SingleOrDefault(row => row.ChallengeId == state.ArenaChallengeId);
            if (challenge is null)
                return [self];
            IReadOnlyList<P2P.P2PScoreRecord> remote = P2P.P2PBridge.GetLeaderboardScores("warzone", state.ArenaChallengeId, state.ArenaActivityNo);
            if (remote.Count == 0)
                return [self];

            long selfId = session.player.PlayerData.Id;
            List<(long Id, long Point, long Time, Dictionary<string, object> Entry)> combined =
            [
                (selfId, state.ArenaPoint, state.ArenaLastPointTime, self)
            ];
            foreach (P2P.P2PScoreRecord entry in remote)
            {
                if (entry.Uid == selfId
                    || !IsValidP2PScore(challenge, state.ArenaActivityNo, entry.Score, entry.ArenaRecords))
                    continue;
                P2P.P2PPeerProfile? prof = entry.Profile;
                combined.Add((entry.Uid, entry.Score, entry.Timestamp, new Dictionary<string, object>
                {
                    ["Id"] = (long)entry.Uid,
                    ["Name"] = P2P.P2PBridge.DisplayName(entry.PeerId, prof),
                    ["CurrHeadPortraitId"] = (long)(prof?.HeadPortraitId > 0 ? prof.HeadPortraitId : P2P.P2PBridge.DefaultHeadPortraitId),
                    ["CurrHeadFrameId"] = (long)(prof?.HeadFrameId > 0 ? prof.HeadFrameId : (uint)P2P.P2PBridge.DefaultHeadFrameId),
                    ["Point"] = (int)Math.Min(int.MaxValue, entry.Score),
                    ["ContributeScore"] = 0,
                    ["LastPointTime"] = entry.Timestamp,
                    ["CurrMedalId"] = (long)(prof?.MedalId ?? 0)
                }));
            }
            return combined
                .OrderByDescending(x => x.Point)
                .ThenBy(x => x.Time)
                .ThenBy(x => x.Id)
                .Select(x => (dynamic)x.Entry)
                .ToList();
        }

        private static Dictionary<string, object> BuildPlayerInfo(Session session)
        {
            var p = session.player.PlayerData;
            var s = session.player.SimulatedBattlefield!;
            return new Dictionary<string, object>
            {
                ["Id"] = p.Id, ["Name"] = p.Name, ["CurrHeadPortraitId"] = p.CurrHeadPortraitId,
                ["CurrHeadFrameId"] = p.CurrHeadFrameId, ["Point"] = s.ArenaPoint,
                ["ContributeScore"] = s.ArenaContributeScore, ["LastPointTime"] = s.ArenaLastPointTime,
                ["CurrMedalId"] = p.CurrMedalId
            };
        }

        private static ArenaChallengeGetRankResponse BuildChallengeRankResponse(Session session, int challengeId)
        {
            ReconcileLive(session);
            SimulatedBattlefieldState state = session.player.SimulatedBattlefield!;
            ChallengeAreaTable? challenge = Challenges.Value.SingleOrDefault(row => row.ChallengeId == challengeId);
            bool knownChallenge = challenge is not null;
            long beginTime = CycleTeamTime(null);
            ArenaChallengeGetRankResponse response = new()
            {
                Code = knownChallenge ? 0 : 20044036,
                ChallengeId = challengeId,
                Rank = new ArenaChallengeRank
                {
                    Id = knownChallenge ? checked(state.ArenaActivityNo * 10_000 + challengeId) : 0,
                    ActivityId = state.ArenaActivityNo,
                    ChallengeId = challengeId
                },
                CacheGetRankResponseTime = 0,
                BeginTime = beginTime,
                EndTime = checked(beginTime + RequiredLong(Config.Value, "CycleSeconds"))
            };
            if (challenge is null)
                return response;

            List<(long Time, ArenaChallengeRankPlayer Row)> players = [];
            long selfId = session.player.PlayerData.Id;
            HashSet<long> seenIds = [];
            int selfPlayerLevel = checked((int)session.player.PlayerData.Level);
            bool localRankSuppressed = P2P.P2PBridge.IsRestrictedCompetitiveCommandBlocked
                && (state.ArenaTaintedActivityNo == state.ArenaActivityNo || !HasEarnedArenaTier(state, selfPlayerLevel));
            if (challengeId == state.ArenaChallengeId && state.ArenaPoint > 0 && !localRankSuppressed)
            {
                PlayerData player = session.player.PlayerData;
                seenIds.Add(player.Id);
                List<int> activeAreas = SelectedAreas(state.ArenaActivityNo, player.Id,
                    ResolveActiveChallenge(state, selfPlayerLevel), EffectiveZoneOverride(state));
                players.Add((state.ArenaLastPointTime, new ArenaChallengeRankPlayer
                {
                    PlayerId = player.Id,
                    Name = player.Name ?? string.Empty,
                    Head = player.CurrHeadPortraitId,
                    Frame = player.CurrHeadFrameId,
                    Level = player.Level,
                    Sign = player.Sign ?? string.Empty,
                    GuildName = GuildModule.FindMembership(player.Id)?.Name ?? string.Empty,
                    Score = state.ArenaPoint,
                    CharacterRecords = BuildLocalCharacterRecords(state, activeAreas)
                }));
            }
            foreach (P2P.P2PScoreRecord entry in P2P.P2PBridge.GetLeaderboardScores("warzone", challengeId, state.ArenaActivityNo))
            {
                if (!IsValidP2PScore(challenge, state.ArenaActivityNo, entry.Score, entry.ArenaRecords)
                    || !seenIds.Add(entry.Uid))
                    continue;
                P2P.P2PPeerProfile? prof = entry.Profile;
                players.Add((entry.Timestamp, new ArenaChallengeRankPlayer
                {
                    PlayerId = entry.Uid,
                    Name = P2P.P2PBridge.DisplayName(entry.PeerId, prof),
                    Head = prof?.HeadPortraitId > 0 ? prof.HeadPortraitId : P2P.P2PBridge.DefaultHeadPortraitId,
                    Frame = prof?.HeadFrameId > 0 ? prof.HeadFrameId : P2P.P2PBridge.DefaultHeadFrameId,
                    Level = Math.Max(1, prof?.Level ?? 1),
                    Sign = prof?.Sign ?? string.Empty,
                    GuildName = prof?.GuildName ?? string.Empty,
                    Score = (int)Math.Min(int.MaxValue, entry.Score),
                    CharacterRecords = BuildRemoteCharacterRecords(entry.ArenaRecords)
                }));
            }
            if (players.Count == 0)
                return response;

            players.Sort((a, b) =>
            {
                int cmp = b.Row.Score.CompareTo(a.Row.Score);
                if (cmp != 0) return cmp;
                cmp = a.Time.CompareTo(b.Time);
                return cmp != 0 ? cmp : a.Row.PlayerId.CompareTo(b.Row.PlayerId);
            });
            response.MemberCount = players.Count;
            int selfIdx = players.FindIndex(p => p.Row.PlayerId == selfId);
            response.Ranking = selfIdx >= 0 ? selfIdx + 1 : 0;
            response.Rank.RankPlayer.AddRange(players.Take(100).Select(p => p.Row));
            return response;
        }

        private static void EnsureCurrent(Player player, long? now = null)
        {
            player.SimulatedBattlefield ??= new();
            var s = player.SimulatedBattlefield;
            s.ArenaAreaMaxPoints ??= new();
            s.ArenaStageMaxPoints ??= new();
            s.ArenaDistributeMaxPoints ??= new();
            if (s.ArenaActivityNo != 0)
                return;
            ChallengeAreaTable initial = ResolveInitialChallenge((int)player.PlayerData.Level);
            s.ArenaActivityNo = CurrentActivity(now);
            s.ArenaLevel = initial.ArenaLv;
            s.ArenaChallengeId = initial.ChallengeId;
            s.ArenaContributeScore = 0;
            s.ArenaProtectedScore = 0;
            s.ArenaTierOverridden = false;
            s.ArenaCleanLevel = initial.ArenaLv;
            s.ArenaCleanContributeScore = 0;
            s.ArenaCleanProtectedScore = 0;
            s.ArenaCleanTierSuspended = false;
        }

        private static readonly Lazy<Dictionary<int, int>> MinReachableContributeScores = new(() =>
        {
            string initialName = ActivityConfig.Value<string>("InitialArenaLevelName")
                ?? throw new InvalidDataException($"{ConfigPath}: InitialArenaLevelName missing.");
            int initialLevel = TableReaderV2.Parse<ArenaLevelTable>().Single(x => x.Name == initialName).Id;
            int maxContribute = RequiredInt(ActivityConfig, "MaxContributeScore");
            List<int> levels = TableReaderV2.Parse<ArenaLevelTable>().Select(x => x.Id).Distinct().OrderBy(x => x).ToList();
            Dictionary<int, int> minScores = levels.ToDictionary(lv => lv, lv => lv <= initialLevel ? 0 : int.MaxValue);
            bool updated = true;
            while (updated)
            {
                updated = false;
                foreach (ChallengeAreaTable row in Challenges.Value)
                {
                    int idx = levels.IndexOf(row.ArenaLv);
                    if (idx < 0 || minScores[row.ArenaLv] == int.MaxValue)
                        continue;
                    if (row.DanUpRank > 0 && idx + 1 < levels.Count)
                    {
                        int cost = Math.Max(0, row.DanUpRankCostContributeScore);
                        int pre = Math.Clamp(Math.Max(minScores[row.ArenaLv], cost), 0, maxContribute);
                        if (pre >= cost)
                        {
                            int earned = Enumerable.Range(0, Math.Min(row.DanUpRank, row.ContributeScore.Count))
                                .Select(i => Math.Max(0, row.ContributeScore[i]))
                                .DefaultIfEmpty(0)
                                .Min();
                            int post = Math.Min(maxContribute, pre - cost + earned);
                            int nextLv = levels[idx + 1];
                            if (post < minScores[nextLv])
                            {
                                minScores[nextLv] = post;
                                updated = true;
                            }
                        }
                    }
                    if (idx > 0 && row.DownRewardId > 0)
                    {
                        int prevLv = levels[idx - 1];
                        if (minScores[row.ArenaLv] < minScores[prevLv])
                        {
                            minScores[prevLv] = minScores[row.ArenaLv];
                            updated = true;
                        }
                    }
                }
            }
            return minScores;
        });

        internal static int MinimumReachableContributeScore(int arenaLevel) =>
            MinReachableContributeScores.Value.TryGetValue(arenaLevel, out int min) ? min : int.MaxValue;

        private static bool HasEarnedArenaTierShape(SimulatedBattlefieldState state) =>
            !state.ArenaTierOverridden
            && state.ArenaLevel > 0
            && state.ArenaContributeScore >= MinimumReachableContributeScore(state.ArenaLevel)
            && Challenges.Value.Any(c => c.ChallengeId == state.ArenaChallengeId && c.ArenaLv == state.ArenaLevel);

        private static bool HasEarnedArenaTier(SimulatedBattlefieldState state, int playerLevel) =>
            HasEarnedArenaTierShape(state)
            && Challenges.Value.Any(c => c.ArenaLv == state.ArenaLevel && playerLevel >= c.MinLv && playerLevel <= c.MaxLv);

        private static void SnapshotCleanArenaTierIfNeeded(Player player, SimulatedBattlefieldState state)
        {
            if (state.ArenaTierOverridden || state.ArenaCleanTierSuspended)
                return;
            if (HasEarnedArenaTierShape(state))
            {
                state.ArenaCleanLevel = state.ArenaLevel;
                state.ArenaCleanContributeScore = state.ArenaContributeScore;
                state.ArenaCleanProtectedScore = state.ArenaProtectedScore;
                return;
            }
            int playerLevel = checked((int)player.PlayerData.Level);
            ChallengeAreaTable initial = ResolveInitialChallenge(playerLevel);
            state.ArenaCleanLevel = initial.ArenaLv;
            state.ArenaCleanContributeScore = 0;
            state.ArenaCleanProtectedScore = 0;
        }

        internal static void MarkRawOfflineEdit(Player referencePlayer, SimulatedBattlefieldState? before, SimulatedBattlefieldState after)
        {
            int playerLevel = checked((int)referencePlayer.PlayerData.Level);
            if (before is not null && !before.ArenaTierOverridden && !before.ArenaCleanTierSuspended && HasEarnedArenaTierShape(before))
            {
                after.ArenaCleanLevel = before.ArenaLevel;
                after.ArenaCleanContributeScore = before.ArenaContributeScore;
                after.ArenaCleanProtectedScore = before.ArenaProtectedScore;
                after.ArenaCleanTierSuspended = false;
            }
            else if (before is not null && (before.ArenaTierOverridden || before.ArenaCleanTierSuspended))
            {
                after.ArenaCleanLevel = before.ArenaCleanLevel;
                after.ArenaCleanContributeScore = before.ArenaCleanContributeScore;
                after.ArenaCleanProtectedScore = before.ArenaCleanProtectedScore;
                after.ArenaCleanTierSuspended = before.ArenaCleanTierSuspended;
            }
            else
            {
                ChallengeAreaTable initial = ResolveInitialChallenge(playerLevel);
                after.ArenaCleanLevel = initial.ArenaLv;
                after.ArenaCleanContributeScore = 0;
                after.ArenaCleanProtectedScore = 0;
                after.ArenaCleanTierSuspended = false;
            }
            after.ArenaTierOverridden = true;
            if (after.ArenaActivityNo > 0)
                after.ArenaTaintedActivityNo = after.ArenaActivityNo;
        }

        private static (ChallengeAreaTable Challenge, int ContributeScore, int ProtectedScore) ResolveLegitimateP2PTarget(
            int playerLevel,
            SimulatedBattlefieldState state)
        {
            if (state.ArenaTierOverridden
                && state.ArenaCleanLevel > 0
                && state.ArenaCleanContributeScore >= MinimumReachableContributeScore(state.ArenaCleanLevel)
                && Challenges.Value.Any(c => c.ArenaLv == state.ArenaCleanLevel && playerLevel >= c.MinLv && playerLevel <= c.MaxLv))
            {
                return (ResolveChallenge(state.ArenaCleanLevel, playerLevel), state.ArenaCleanContributeScore, state.ArenaCleanProtectedScore);
            }
            return (ResolveInitialChallenge(playerLevel), 0, 0);
        }

        private static void CarryOverClaimedArenaTasks(Player player, ChallengeAreaTable? oldChallenge, ChallengeAreaTable newChallenge)
        {
            if (oldChallenge is null || oldChallenge.ChallengeId == newChallenge.ChallengeId)
                return;
            List<int>? claimed = player.MissionProgress?.ClaimedTaskIds;
            if (claimed is null || claimed.Count == 0)
                return;
            int sharedSlots = Math.Min(oldChallenge.TaskId.Count, newChallenge.TaskId.Count);
            for (int i = 0; i < sharedSlots; i++)
            {
                int oldTaskId = oldChallenge.TaskId[i];
                int newTaskId = newChallenge.TaskId[i];
                if (oldTaskId > 0 && newTaskId > 0 && oldTaskId != newTaskId
                    && claimed.Contains(oldTaskId) && !claimed.Contains(newTaskId))
                    claimed.Add(newTaskId);
            }
        }

        private static bool HasAnyCycleScore(SimulatedBattlefieldState state) =>
            state.ArenaPoint > 0
            || (state.ArenaAreaMaxPoints is { Count: > 0 } && state.ArenaAreaMaxPoints.Values.Any(v => v > 0))
            || (state.ArenaStageMaxPoints is { Count: > 0 } && state.ArenaStageMaxPoints.Values.Any(v => v > 0))
            || (state.ArenaDistributeMaxPoints is { Count: > 0 } && state.ArenaDistributeMaxPoints.Values.Any(v => v > 0))
            || (state.ArenaAreaStageBestRecords is { Count: > 0 })
            || (state.ArenaAreaLineups is { Count: > 0 } && state.ArenaAreaLineups.Values.Any(v => v?.Point > 0));

        private static bool ClearZeroPointP2PTaint(Player player, SimulatedBattlefieldState state)
        {
            if (!P2P.P2PBridge.IsRestrictedCompetitiveCommandBlocked
                || state.ArenaActivityNo <= 0
                || state.ArenaTaintedActivityNo != state.ArenaActivityNo
                || !HasEarnedArenaTier(state, checked((int)player.PlayerData.Level))
                || HasAnyCycleScore(state))
                return false;

            state.ArenaTaintedActivityNo = 0;
            return true;
        }

        private static bool SyncChallengeBracketForPlayerLevel(Player player, SimulatedBattlefieldState state)
        {
            if (state.ArenaActivityNo <= 0 || state.ArenaLevel <= 0)
                return false;

            int playerLevel = checked((int)player.PlayerData.Level);
            ChallengeAreaTable? current = Challenges.Value.SingleOrDefault(row => row.ChallengeId == state.ArenaChallengeId);

            // If an earned higher tier was previously forced down solely because Commandant level dropped below its MinLv,
            // restore that earned tier once Commandant level qualifies again so offline level-down cannot smurf lower tiers.
            if (P2P.P2PBridge.IsRestrictedCompetitiveCommandBlocked
                && !state.ArenaTierOverridden
                && state.ArenaCleanTierSuspended
                && state.ArenaCleanLevel > state.ArenaLevel
                && state.ArenaCleanContributeScore >= MinimumReachableContributeScore(state.ArenaCleanLevel))
            {
                ChallengeAreaTable? restoredHigher = Challenges.Value
                    .Where(x => x.ArenaLv == state.ArenaCleanLevel && x.Ignore != 1 && playerLevel >= x.MinLv && playerLevel <= x.MaxLv)
                    .OrderBy(x => x.ChallengeId)
                    .FirstOrDefault();
                if (restoredHigher is not null)
                {
                    CarryOverClaimedArenaTasks(player, current, restoredHigher);
                    state.ArenaLevel = restoredHigher.ArenaLv;
                    state.ArenaChallengeId = restoredHigher.ChallengeId;
                    state.ArenaContributeScore = Math.Max(state.ArenaContributeScore, state.ArenaCleanContributeScore);
                    state.ArenaProtectedScore = Math.Max(state.ArenaProtectedScore, state.ArenaCleanProtectedScore);
                    state.ArenaCleanTierSuspended = false;
                    state.ArenaJoined = false;
                    state.ArenaJoinActivity = 0;
                    ResetPoints(state);
                    return true;
                }
            }

            bool hasAnyScore = HasAnyCycleScore(state);
            ChallengeAreaTable? expected = Challenges.Value
                .Where(x => x.ArenaLv == state.ArenaLevel && x.Ignore != 1 && playerLevel >= x.MinLv && playerLevel <= x.MaxLv)
                .OrderBy(x => x.ChallengeId)
                .FirstOrDefault();
            if (expected is null)
            {
                if (hasAnyScore)
                    return false;
                // Lower tiers (Backup/Recon/Vanguard) are marked Ignore=1 at higher Commandant levels; align unscored
                // upward level-ups to the lowest active tier for the player's current level.
                expected = Challenges.Value
                    .Where(x => x.Ignore != 1 && x.ArenaLv >= state.ArenaLevel && playerLevel >= x.MinLv && playerLevel <= x.MaxLv)
                    .OrderBy(x => x.ArenaLv)
                    .ThenBy(x => x.ChallengeId)
                    .FirstOrDefault();
                if (expected is null)
                    return false;
            }
            if (state.ArenaChallengeId == expected.ChallengeId && state.ArenaLevel == expected.ArenaLv)
                return false;

            if (!hasAnyScore)
            {
                CarryOverClaimedArenaTasks(player, current, expected);
                state.ArenaLevel = expected.ArenaLv;
                state.ArenaChallengeId = expected.ChallengeId;
                return true;
            }

            if (current is null || current.ArenaLv != state.ArenaLevel || current.ArenaLv != expected.ArenaLv)
                return false;

            // Migrate a scored cycle strictly upward into the player's current Commandant-level bracket within the same
            // tier only when the previous bracket was at least as difficult and selects the identical active areas
            // (e.g. Lv 1->120 accounts initialized into Elite 1-54 Challenge 10 moving cleanly into Elite 80-120 Challenge 12).
            if (expected.MinLv <= current.MinLv)
                return false;
            int currentWaveSum = current.MinWaveRate + current.MaxWaveRate;
            int expectedWaveSum = expected.MinWaveRate + expected.MaxWaveRate;
            if (currentWaveSum < expectedWaveSum || current.AvgScore < expected.AvgScore)
                return false;

            try
            {
                int zoneOverride = EffectiveZoneOverride(state);
                List<int> currentAreas = SelectedAreas(state.ArenaActivityNo, player.PlayerData.Id, current, zoneOverride);
                List<int> expectedAreas = SelectedAreas(state.ArenaActivityNo, player.PlayerData.Id, expected, zoneOverride);
                if (!currentAreas.SequenceEqual(expectedAreas))
                    return false;
            }
            catch (InvalidDataException)
            {
                return false;
            }

            CarryOverClaimedArenaTasks(player, current, expected);
            state.ArenaChallengeId = expected.ChallengeId;
            return true;
        }

        private static bool EnforceP2PTierLegitimacy(Player player, SimulatedBattlefieldState state)
        {
            int playerLevel = checked((int)player.PlayerData.Level);
            if (!P2P.P2PBridge.IsRestrictedCompetitiveCommandBlocked
                || state.ArenaActivityNo == 0
                || HasEarnedArenaTier(state, playerLevel))
                return false;

            ChallengeAreaTable? previous = Challenges.Value.SingleOrDefault(row => row.ChallengeId == state.ArenaChallengeId);
            bool demotedForLowLevel = !state.ArenaTierOverridden && !state.ArenaCleanTierSuspended && HasEarnedArenaTierShape(state);
            if (demotedForLowLevel)
            {
                state.ArenaCleanLevel = state.ArenaLevel;
                state.ArenaCleanContributeScore = state.ArenaContributeScore;
                state.ArenaCleanProtectedScore = state.ArenaProtectedScore;
            }

            (ChallengeAreaTable target, int targetContribute, int targetProtected) = ResolveLegitimateP2PTarget(playerLevel, state);
            CarryOverClaimedArenaTasks(player, previous, target);

            bool suspendedForLowLevel = demotedForLowLevel
                || ((state.ArenaTierOverridden || state.ArenaCleanTierSuspended)
                    && state.ArenaCleanLevel > target.ArenaLv
                    && state.ArenaCleanContributeScore >= MinimumReachableContributeScore(state.ArenaCleanLevel)
                    && !Challenges.Value.Any(c => c.ArenaLv == state.ArenaCleanLevel && c.Ignore != 1 && playerLevel >= c.MinLv && playerLevel <= c.MaxLv));

            state.ArenaLevel = target.ArenaLv;
            state.ArenaChallengeId = target.ChallengeId;
            state.ArenaContributeScore = targetContribute;
            state.ArenaProtectedScore = targetProtected;
            if (suspendedForLowLevel)
            {
                state.ArenaCleanTierSuspended = true;
            }
            else
            {
                state.ArenaCleanLevel = target.ArenaLv;
                state.ArenaCleanContributeScore = targetContribute;
                state.ArenaCleanProtectedScore = targetProtected;
                state.ArenaCleanTierSuspended = false;
            }
            state.ArenaTierOverridden = false;
            state.ArenaJoined = false;
            state.ArenaJoinActivity = 0;
            // Wiping offline scores and restoring the clean tier leaves a clean 0-point cycle for P2P.
            ResetPoints(state);
            return true;
        }

        // AscNet policy (/warzone fluctuation): a difficulty knob on top of the tier level scaling. 0 (default) leaves
        // levels unchanged; 1..MaxFluctuationLevel scales NPC levels by level / BaselineFluctuationLevel (up to x10).
        internal const int BaselineFluctuationLevel = 385;
        internal const int MaxFluctuationLevel = BaselineFluctuationLevel * 10;

        private static double TierLevelScale(ChallengeAreaTable challenge, ChallengeAreaTable reference)
        {
            double currentWaveSum = challenge.MinWaveRate + challenge.MaxWaveRate;
            double referenceWaveSum = reference.MinWaveRate + reference.MaxWaveRate;
            double scoreRatio = (double)challenge.AvgScore / reference.AvgScore;
            double waveRatio = currentWaveSum > 0 && referenceWaveSum > 0
                ? currentWaveSum / referenceWaveSum
                : scoreRatio;
            return scoreRatio > 1.0
                ? Math.Pow(scoreRatio, 1.75) * waveRatio
                : waveRatio;
        }

        // AscNet P2P policy: when P2P is enabled, all peers share one deterministic weekly zone/buff rotation seed (1)
        // regardless of local database UID so leaderboard scores are directly comparable.
        private const long SharedP2PRotationSeed = 1L;
        private static long EffectiveRotationSeed(long playerId) => P2P.P2PBridge.IsEnabled ? SharedP2PRotationSeed : playerId;
        private static int EffectiveZoneOverride(SimulatedBattlefieldState state) =>
            P2P.P2PBridge.IsRestrictedCompetitiveCommandBlocked ? 0 : state.ArenaZoneOverrideAreaId;
        private static bool HasActiveScoreModifier(SimulatedBattlefieldState state, int markId) =>
            EffectiveZoneOverride(state) != 0
            || FluctuationFactor(state) != 1.0
            || (!P2P.P2PBridge.IsRestrictedCompetitiveCommandBlocked
                && ArenaLocalScoreSettings.DamagePercent(markId) is int percent && percent != 100);
        private static bool CanPublishP2PScore(SimulatedBattlefieldState state, int markId) =>
            state.ArenaActivityNo > 0
            && state.ArenaTaintedActivityNo != state.ArenaActivityNo
            && (!P2P.P2PBridge.IsRestrictedCompetitiveCommandBlocked
                || ((state.ArenaLevel == 0 && state.ArenaChallengeId == 0) ? !state.ArenaTierOverridden : HasEarnedArenaTierShape(state)))
            && !HasActiveScoreModifier(state, markId);

        internal static void PublishCurrentScoreIfEligible(Session session)
        {
            if (!P2P.P2PBridge.IsEnabled || !P2P.P2PBridge.IsConnected)
                return;
            Player? player = session.player;
            SimulatedBattlefieldState? state = player?.SimulatedBattlefield;
            if (player is not null && state is not null && EnforceP2PTierLegitimacy(player, state))
            {
                player.Save();
                session.SendPush(BuildActivity(player, null));
                TaskModule.SendCurrentTaskBatch(session, CurrentTaskIds(player));
                return;
            }
            if (player is not null && state is not null && state.ArenaActivityNo > 0 && state.ArenaActivityNo == CurrentActivity(null))
            {
                bool bracketUpdated = !IsActiveArenaFight(session) && SyncChallengeBracketForPlayerLevel(player, state);
                bool taintCleared = ClearZeroPointP2PTaint(player, state);
                if (bracketUpdated || taintCleared)
                {
                    player.Save();
                    if (bracketUpdated)
                    {
                        session.SendPush(BuildActivity(player, null));
                        TaskModule.SendCurrentTaskBatch(session, CurrentTaskIds(player));
                    }
                }
            }
            if (player is null
                || state is null
                || state.ArenaPoint <= 0
                || state.ArenaActivityNo <= 0
                || state.ArenaActivityNo != CurrentActivity(null)
                || state.ArenaChallengeId <= 0)
                return;
            if (state.ArenaTaintedActivityNo == state.ArenaActivityNo
                || (P2P.P2PBridge.IsRestrictedCompetitiveCommandBlocked && !HasEarnedArenaTier(state, checked((int)player.PlayerData.Level)))
                || EffectiveZoneOverride(state) != 0
                || FluctuationFactor(state) != 1.0)
            {
                session.log.Warn(
                    $"War Zone P2P republish suppressed for activity {state.ArenaActivityNo} " +
                    $"(challenge={state.ArenaChallengeId}, tainted={state.ArenaTaintedActivityNo}, " +
                    $"tierOverridden={state.ArenaTierOverridden}, zoneOverride={EffectiveZoneOverride(state)}, " +
                    $"fluctuation={FluctuationFactor(state):0.###}).");
                return;
            }

            ChallengeAreaTable? challenge = Challenges.Value.SingleOrDefault(row => row.ChallengeId == state.ArenaChallengeId);
            if (challenge is null)
                return;

            List<int> activeAreas;
            try
            {
                activeAreas = SelectedAreas(
                    state.ArenaActivityNo,
                    player.PlayerData.Id,
                    challenge,
                    0);
            }
            catch (InvalidDataException)
            {
                return;
            }
            long expectedPoint = 0;
            foreach (int areaId in activeAreas)
            {
                if (!AreaStages.Value.TryGetValue(areaId, out AreaStageTable? areaStage)
                    || !Marks.Value.TryGetValue(areaStage.MarkId, out MarkTable? mark))
                    return;
                if (HasActiveScoreModifier(state, areaStage.MarkId))
                {
                    session.log.Warn(
                        $"War Zone P2P republish suppressed for activity {state.ArenaActivityNo} " +
                        $"(active score modifier on mark={areaStage.MarkId}, challenge={state.ArenaChallengeId}).");
                    return;
                }
                int areaPoint = state.ArenaAreaMaxPoints?.GetValueOrDefault(areaId) ?? 0;
                expectedPoint += Math.Clamp(areaPoint, 0, mark.MaxPoint);
            }
            if (expectedPoint <= 0 || state.ArenaPoint != expectedPoint)
                return;

            List<P2P.P2PArenaAreaRecord> arenaRecords = BuildP2PArenaRecords(state, activeAreas);
            List<uint> deployedCardIds = arenaRecords
                .SelectMany(r => r.CharacterList)
                .Where(id => id > 0)
                .Select(id => (uint)id)
                .Distinct()
                .ToList();
            if (deployedCardIds.Count > 0)
            {
                List<string> teamViolations = CompetitiveLegitimacy.ValidateDeployedTeam(session, deployedCardIds);
                if (teamViolations.Count > 0)
                {
                    session.log.Warn($"War Zone P2P republish suppressed (over-cap build; run /p2p check or /p2p sanitize): {teamViolations[0]}");
                    return;
                }
            }
            if (!IsValidP2PScore(challenge, state.ArenaActivityNo, state.ArenaPoint, arenaRecords))
                return;
            List<int> deployedIds = arenaRecords
                .SelectMany(r => r.CharacterList)
                .Where(id => id > 0)
                .Distinct()
                .Take(12)
                .ToList();
            long? timestamp = state.ArenaLastPointTime > 0 ? state.ArenaLastPointTime : null;
            P2P.P2PBridge.PublishScore(
                "warzone",
                state.ArenaChallengeId,
                state.ArenaActivityNo,
                state.ArenaPoint,
                deployedIds,
                session,
                timestamp,
                arenaRecords);
        }

        private static double FluctuationFactor(SimulatedBattlefieldState state) =>
            !P2P.P2PBridge.IsRestrictedCompetitiveCommandBlocked
            && state.ArenaFluctuationLevel is > 0 and <= MaxFluctuationLevel
                ? state.ArenaFluctuationLevel / (double)BaselineFluctuationLevel
                : 1;

        internal static void SetTierFromCommand(Session session, string tierName)
        {
            ReconcileLive(session);
            Player player = session.player;
            SimulatedBattlefieldState state = player.SimulatedBattlefield!;
            bool parsedId = int.TryParse(tierName, out int levelId);
            ArenaLevelTable? level = TableReaderV2.Parse<ArenaLevelTable>()
                .FirstOrDefault(row => parsedId
                    ? row.Id == levelId
                    : string.Equals(row.Name, tierName, StringComparison.OrdinalIgnoreCase));
            if (level is null)
                throw new CommandMessageCallbackException("Unknown Warzone tier. Use /warzone tiers for the available tier names.");

            ChallengeAreaTable challenge;
            try
            {
                challenge = ResolveChallenge(level.Id, checked((int)player.PlayerData.Level));
            }
            catch (InvalidDataException)
            {
                throw new CommandMessageCallbackException($"Warzone tier {level.Name} is not available at your Commandant level.");
            }

            bool authorizedP2PGm = P2P.P2PBridge.IsEnabled && P2P.P2PBridge.IsLocalVerifiedGm;
            if (!authorizedP2PGm)
                SnapshotCleanArenaTierIfNeeded(player, state);

            state.ArenaLevel = level.Id;
            state.ArenaChallengeId = challenge.ChallengeId;
            state.ArenaZoneOverrideAreaId = 0;
            ResetForCommand(state);
            if (authorizedP2PGm)
            {
                state.ArenaTierOverridden = false;
                state.ArenaCleanTierSuspended = false;
                int minContribute = MinimumReachableContributeScore(level.Id);
                if (minContribute is > 0 and < int.MaxValue)
                    state.ArenaContributeScore = Math.Max(state.ArenaContributeScore, minContribute);
                state.ArenaCleanLevel = state.ArenaLevel;
                state.ArenaCleanContributeScore = state.ArenaContributeScore;
                state.ArenaCleanProtectedScore = state.ArenaProtectedScore;
            }
            else
            {
                state.ArenaTierOverridden = true;
            }
            player.Save();
            session.SendPush(BuildActivity(player, null));
        }

        internal static IReadOnlyList<(int Id, string Name)> GetTiersForCommand(Session session)
        {
            int playerLevel = checked((int)session.player.PlayerData.Level);
            return TableReaderV2.Parse<ArenaLevelTable>()
                .Where(level => Challenges.Value.Any(challenge => challenge.ArenaLv == level.Id
                    && playerLevel >= challenge.MinLv && playerLevel <= challenge.MaxLv))
                .Select(level => (level.Id, level.Name))
                .OrderBy(level => level.Id)
                .ToArray();
        }

        internal static void SetZoneFromCommand(Session session, int areaId)
        {
            ReconcileLive(session);
            Player player = session.player;
            SimulatedBattlefieldState state = player.SimulatedBattlefield!;
            ChallengeAreaTable challenge = ResolveActiveChallenge(state, checked((int)player.PlayerData.Level));
            if (areaId != 0 && !GetZoneCandidates(challenge).Contains(areaId))
                throw new CommandMessageCallbackException("That zone ID is not available for your current Warzone tier. Use /warzone zones.");

            state.ArenaZoneOverrideAreaId = areaId;
            ResetCycleRoomForCommand(state);
            player.Save();
            session.SendPush(BuildActivity(player, null));
        }

        internal static void SetFluctuationFromCommand(Session session, int level)
        {
            if (level is < 0 or > MaxFluctuationLevel)
                throw new CommandMessageCallbackException(
                    $"Fluctuation level must be 0 (off) or 1-{MaxFluctuationLevel} ({BaselineFluctuationLevel} = the tier's base enemy level).");

            ReconcileLive(session);
            SimulatedBattlefieldState state = session.player.SimulatedBattlefield!;
            state.ArenaFluctuationLevel = level;
            if (level != 0 && state.ArenaActivityNo > 0)
                state.ArenaTaintedActivityNo = state.ArenaActivityNo;
            session.player.Save();
        }

        internal static void ResetFromCommand(Session session)
        {
            ReconcileLive(session);
            Player player = session.player;
            SimulatedBattlefieldState state = player.SimulatedBattlefield!;
            ChallengeAreaTable initial = ResolveInitialChallenge(checked((int)player.PlayerData.Level));
            bool authorizedP2PGm = P2P.P2PBridge.IsEnabled && P2P.P2PBridge.IsLocalVerifiedGm;
            bool preservesCleanTier = !authorizedP2PGm
                && (state.ArenaCleanTierSuspended
                    || (state.ArenaTierOverridden
                        ? state.ArenaCleanLevel > 0
                            && (state.ArenaCleanLevel != initial.ArenaLv
                                || state.ArenaCleanContributeScore > 0
                                || state.ArenaCleanProtectedScore > 0)
                        : state.ArenaLevel != initial.ArenaLv
                            || state.ArenaContributeScore > 0
                            || state.ArenaProtectedScore > 0));
            if (preservesCleanTier)
                SnapshotCleanArenaTierIfNeeded(player, state);

            state.ArenaLevel = initial.ArenaLv;
            state.ArenaChallengeId = initial.ChallengeId;
            state.ArenaZoneOverrideAreaId = 0;
            state.ArenaFluctuationLevel = 0;
            if (preservesCleanTier)
            {
                state.ArenaTierOverridden = true;
            }
            else
            {
                state.ArenaTierOverridden = false;
                state.ArenaCleanTierSuspended = false;
                state.ArenaCleanLevel = initial.ArenaLv;
                state.ArenaCleanContributeScore = 0;
                state.ArenaCleanProtectedScore = 0;
            }
            ResetForCommand(state);
            player.Save();
            session.SendPush(BuildActivity(player, null));
            throw new CommandMessageCallbackException("Warzone reset: tier restored to your initial tier, score/progress cleared, zone set to auto, and fluctuation turned off.");
        }

        // A tier/reset command resets contribute/protection progress, invalidates the current room, and taints the cycle for P2P.
        private static void ResetForCommand(SimulatedBattlefieldState state)
        {
            state.ArenaContributeScore = 0;
            state.ArenaProtectedScore = 0;
            ResetCycleRoomForCommand(state);
        }

        private static void ResetCycleRoomForCommand(SimulatedBattlefieldState state)
        {
            state.ArenaJoined = false;
            state.ArenaJoinActivity = 0;
            ResetPoints(state);
            if (state.ArenaActivityNo > 0)
                state.ArenaTaintedActivityNo = state.ArenaActivityNo;
        }

        // Every zone a command may select: supported zones from the tier's AreaIdGroup slots, plus (Hero+) any supported
        // ungrouped AreaStage for the Entropic Distortion slot. AscNet policy: retail rotates that slot per activity, and
        // ChallengeArea lists only one, so commands may pick any hydratable ungrouped zone.
        private static HashSet<int> GetZoneCandidates(ChallengeAreaTable challenge)
        {
            HashSet<int> groupedAreaIds = GroupedAreaIds(challenge);
            HashSet<int> candidates = groupedAreaIds
                .Where(id => AreaStages.Value.TryGetValue(id, out AreaStageTable? area) && IsSupportedArea(area))
                .ToHashSet();
            if (IsHeroOrHigher(challenge.ArenaLv))
                candidates.UnionWith(AreaStages.Value.Values
                    .Where(area => !groupedAreaIds.Contains(area.Id) && IsSupportedArea(area))
                    .Select(area => area.Id));
            return candidates;
        }

        private static ChallengeAreaTable ResolveInitialChallenge(int playerLevel)
        {
            string initialName = ActivityConfig.Value<string>("InitialArenaLevelName")
                ?? throw new InvalidDataException($"{ConfigPath}: InitialArenaLevelName missing.");
            ArenaLevelTable level = TableReaderV2.Parse<ArenaLevelTable>().Single(x => x.Name == initialName);
            return ResolveChallenge(level.Id, playerLevel);
        }

        private static ChallengeAreaTable ResolveChallenge(int arenaLevel, int playerLevel) => Challenges.Value
            .Where(x => x.ArenaLv == arenaLevel && playerLevel >= x.MinLv && playerLevel <= x.MaxLv)
            .OrderBy(x => x.ChallengeId).FirstOrDefault()
            ?? throw new InvalidDataException($"No Arena challenge for tier {arenaLevel}, player level {playerLevel}.");

        private static ChallengeAreaTable ResolveActiveChallenge(SimulatedBattlefieldState state, int playerLevel) =>
            Challenges.Value.SingleOrDefault(row => row.ChallengeId == state.ArenaChallengeId && row.ArenaLv == state.ArenaLevel)
            ?? ResolveChallenge(state.ArenaLevel, playerLevel);

        private static List<int> SelectedAreas(int activityNo, long playerId, ChallengeAreaTable challenge) =>
            SelectedAreas(activityNo, playerId, challenge, 0);

        internal static List<int> SelectedAreas(int activityNo, long playerId, ChallengeAreaTable challenge, int preferredAreaId)
        {
            playerId = EffectiveRotationSeed(playerId);
            HashSet<int> groupedAreaIds = GroupedAreaIds(challenge);
            List<(string Key, List<int> Areas)> allGroups = challenge.AreaIdGroup
                .Where(group => !string.IsNullOrWhiteSpace(group))
                .Distinct()
                .Select(group =>
                {
                    List<int> supported = group.Split('|', StringSplitOptions.RemoveEmptyEntries)
                        .Select(value => int.TryParse(value, out int areaId) ? areaId : 0)
                        .Where(areaId => areaId > 0 && AreaStages.Value.TryGetValue(areaId, out AreaStageTable? area) && IsSupportedArea(area))
                        .Distinct()
                        .ToList();
                    return (Key: group, Areas: supported);
                })
                .ToList();
            // A /warzone zone|set override takes its element group's slot; the other slots keep the automatic pick.
            string? preferredGroup = preferredAreaId > 0
                ? allGroups.FirstOrDefault(group => group.Areas.Contains(preferredAreaId)).Key
                : null;
            List<(string Key, List<int> Areas)> groups = allGroups
                .Where(group => group.Areas.Count > 0 && group.Key != preferredGroup)
                .OrderBy(group => StableGroupHash(activityNo, playerId, group.Key))
                .ToList();
            int autoCount = preferredGroup is null ? challenge.DayUnlockNum : Math.Max(0, challenge.DayUnlockNum - 1);
            List<int> selected = preferredGroup is null ? [] : [preferredAreaId];
            selected.AddRange((activityNo >= NewRotationFromActivity
                    ? RotatedGroups(groups, activityNo, playerId, autoCount)
                        .Select(group => group.Areas.OrderBy(areaId => Mix64((ulong)activityNo, (ulong)playerId, (ulong)areaId)).First())
                    : groups.Select(group => group.Areas.OrderBy(areaId => StableAreaHash(activityNo, playerId, areaId) ^ StableStringHash(group.Key)).First()))
                .Distinct()
                .Take(autoCount));
            if (selected.Count != challenge.DayUnlockNum)
                throw new InvalidDataException(
                    $"Arena challenge {challenge.ChallengeId} requires {challenge.DayUnlockNum} distinct supported area groups, found {selected.Count}.");


            if (IsHeroOrHigher(challenge.ArenaLv))
            {
                // A /warzone command may put any supported ungrouped zone into the Entropic Distortion slot.
                if (preferredAreaId > 0 && !groupedAreaIds.Contains(preferredAreaId)
                    && AreaStages.Value.TryGetValue(preferredAreaId, out AreaStageTable? preferredArea)
                    && IsSupportedArea(preferredArea))
                {
                    selected.Add(preferredAreaId);
                    return selected;
                }
                List<int> specialAreas = challenge.AreaId
                    .Where(areaId => areaId > 0 && !groupedAreaIds.Contains(areaId))
                    .Distinct()
                    .Where(areaId => AreaStages.Value.TryGetValue(areaId, out AreaStageTable? area)
                        && IsSupportedArea(area))
                    .ToList();
                if (specialAreas.Count != 1)
                    throw new InvalidDataException(
                        $"Arena challenge {challenge.ChallengeId} requires exactly one supported ungrouped Entropic Distortion area, found {specialAreas.Count}.");
                selected.Add(specialAreas[0]);
            }
            return selected;
        }

        // AscNet policy (no retail table defines the weekly zone rotation). The first deploy had activity 484 live, so
        // activities before NewRotationFromActivity keep the legacy FNV selection (live week and persisted state unchanged).
        private const int NewRotationFromActivity = 485;

        // Each player gets a fixed pseudo-random permutation of the element groups; week N offers the next DayUnlockNum of
        // them cyclically, so every element appears equally often within ceil(groups/DayUnlockNum) weeks.
        private static IEnumerable<(string Key, List<int> Areas)> RotatedGroups(
            List<(string Key, List<int> Areas)> groups, int activityNo, long playerId, int count)
        {
            var order = groups.OrderBy(group => Mix64((ulong)playerId, StableStringHash(group.Key), 0)).ThenBy(group => group.Key, StringComparer.Ordinal).ToList();
            int week = activityNo / ActivityConfig.Value<int>("ActivityStep");
            return Enumerable.Range(0, Math.Min(count, order.Count)).Select(i => order[(int)((long)week * count % order.Count + i) % order.Count]);
        }

        private static ulong Mix64(ulong a, ulong b, ulong c)
        {
            ulong z = a * 0x9E3779B97F4A7C15UL + 0x9E3779B97F4A7C15UL;
            foreach (ulong v in new[] { b, c })
            {
                z ^= v + 0x9E3779B97F4A7C15UL;
                z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                z ^= z >> 31;
            }
            return z;
        }

        private static bool IsHeroOrHigher(int arenaLevel) =>
            arenaLevel >= RequiredInt(ActivityConfig, "HeroArenaLevel");

        private static bool IsSupportedArea(AreaStageTable area) =>
            area.IsAbandoned == 0
            && ResolveConfiguredStageId(area) is { } stageId
            && ArenaStageDataset.Supports(area.Id, checked((uint)stageId), area.MarkId, area.Desc);

        private static HashSet<int> GroupedAreaIds(ChallengeAreaTable challenge) => challenge.AreaIdGroup
            .Where(group => !string.IsNullOrWhiteSpace(group))
            .SelectMany(group => group.Split('|', StringSplitOptions.RemoveEmptyEntries))
            .Select(value => int.TryParse(value, out int areaId) ? areaId : 0)
            .Where(areaId => areaId > 0)
            .ToHashSet();

        private static uint StableAreaHash(int activityNo, long playerId, int areaId) =>
            StablePlayerHash(activityNo, playerId) * 16777619u ^ (uint)areaId;
        private static uint StablePlayerHash(int activityNo, long playerId) =>
            (((uint)activityNo * 16777619u ^ (uint)playerId) * 16777619u) ^ (uint)((ulong)playerId >> 32);
        private static uint StableGroupHash(int activityNo, long playerId, string group) =>
            StablePlayerHash(activityNo, playerId) * 16777619u ^ StableStringHash(group);
        private static uint StableStringHash(string value)
        {
            uint hash = 2166136261u;
            foreach (char character in value)
                hash = (hash ^ character) * 16777619u;
            return hash;
        }

        private static bool IsAllTeamDead(FightSettleResult result)
        {
            NpcHp[] team = result.NpcHpInfo?.Values.Where(npc => npc.Type == 1).ToArray() ?? [];
            return team.Length > 0 && team.All(IsZeroHp);
        }

        private static bool IsZeroHp(NpcHp npc)
        {
            if (npc.AttrTable is null || !npc.AttrTable.TryGetValue(1, out dynamic? hp))
                return false;
            return HasDynamicMember(hp, "Value") && ReadDynamicNumber(hp, "Value") <= 0;
        }

        private static Dictionary<string, double> Metrics(FightSettleResult r)
        {
            double total = Math.Max(1, r.NpcHpInfo?.Values.Count(npc => npc.Type == 3) ?? 0);
            List<double> hpRatios = new();
            if (r.NpcHpInfo is not null)
            {
                foreach (NpcHp npc in r.NpcHpInfo.Values.Where(npc => npc.Type == 1))
                {
                    if (npc.AttrTable is not IDictionary<int, dynamic> attributes || !attributes.TryGetValue(1, out dynamic? hpAttribute))
                        continue;
                    double maximum = ReadDynamicNumber(hpAttribute, "MaxValue");
                    if (maximum > 0)
                        hpRatios.Add(Math.Max(0, ReadDynamicNumber(hpAttribute, "Value") * 100d / maximum));
                }
            }
            double hp = hpRatios.Count == 0 ? 0 : hpRatios.Average();
            double npcGroup = ReadStringMetric(r.StringToIntRecord, "NpcGroup");
            return new() { ["KillNum"] = r.DeathTotalEnemy, ["TotalNum"] = total, ["Hp"] = hp,
                ["LeftTime"] = Math.Max(0, r.LeftTime), ["EnemyHp"] = Math.Max(0, r.TotalDamage), ["NpcGroup"] = Math.Max(0, npcGroup) };
        }

        private static bool HasDynamicMember(object? value, string key) =>
            value is IDictionary<object, object> primitive
                ? primitive.Keys.Any(member => string.Equals(Convert.ToString(member), key, StringComparison.Ordinal))
                : value is IDictionary<string, object> objects
                    ? objects.ContainsKey(key)
                    : value is JObject json && json.ContainsKey(key);

        private static double ReadDynamicNumber(object? value, string key)
        {
            if (value is IDictionary<object, object> primitive
                && primitive.FirstOrDefault(entry => string.Equals(Convert.ToString(entry.Key), key, StringComparison.Ordinal)) is var entry
                && entry.Key is not null)
                return Convert.ToDouble(entry.Value);
            if (value is IDictionary<string, object> objects && objects.TryGetValue(key, out object? member))
                return Convert.ToDouble(member);
            if (value is JObject json && json.TryGetValue(key, out JToken? token))
                return token.Value<double>();
            return 0;
        }

        private static double ReadStringMetric(dynamic? record, string key)
        {
            if (record is IDictionary<string, int> ints && ints.TryGetValue(key, out int intValue))
                return intValue;
            if (record is IDictionary<string, long> longs && longs.TryGetValue(key, out long longValue))
                return longValue;
            if (record is IDictionary<string, object> objects && objects.TryGetValue(key, out object? value))
                return Convert.ToDouble(value);
            if (record is IDictionary<object, object> primitive)
            {
                KeyValuePair<object, object> entry = primitive.FirstOrDefault(candidate =>
                    string.Equals(Convert.ToString(candidate.Key), key, StringComparison.Ordinal));
                if (entry.Key is not null)
                    return Convert.ToDouble(entry.Value);
            }
            if (record is JObject json && json.TryGetValue(key, out JToken? token))
                return token.Value<double>();
            return 0;
        }

        // Effective score expression: the Mark.tsv expression, then the install-wide /warzone dmg percent on the damage part.
        // The percent is appended as integer "*P/100": Evaluate runs strictly left to right (so it scales the whole
        // expression) and parses numbers with the current culture, so decimals like 1.2 are avoided.
        private static string? MarkExpression(int markId, string field, string? tableExpression)
        {
            if (field == "EnemyHpPoint" && !string.IsNullOrWhiteSpace(tableExpression)
                && !P2P.P2PBridge.IsRestrictedCompetitiveCommandBlocked
                && ArenaLocalScoreSettings.DamagePercent(markId) is int percent && percent != 100)
                return $"{tableExpression}*{percent}/100";
            return tableExpression;
        }

        private static int Evaluate(string? expression, Dictionary<string, double> values, int maximum)
        {
            if (string.IsNullOrWhiteSpace(expression)) return 0;
            string normalized = expression.Replace("+", " + ").Replace("-", " - ").Replace("*", " * ").Replace("/", " / ");
            string[] tokens = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            double value = Term(tokens[0]);
            for (int i = 1; i + 1 < tokens.Length; i += 2)
            {
                double rhs = Term(tokens[i + 1]);
                value = tokens[i] switch { "+" => value + rhs, "-" => value - rhs, "*" => value * rhs, "/" => rhs == 0 ? 0 : value / rhs, _ => value };
            }
            int evaluated = value >= int.MaxValue ? int.MaxValue : (int)Math.Floor(value);
            return maximum > 0 ? Math.Clamp(evaluated, 0, maximum) : Math.Max(0, evaluated);
            double Term(string token) => values.TryGetValue(token, out double found) ? found : double.TryParse(token, out double number) ? number : 0;
        }

        internal static void RecordAreaLineup(
            Session session,
            SimulatedBattlefieldState state,
            int areaId,
            int point,
            PreFightRequest.PreFightRequestPreFightData preFightData)
        {
            state.ArenaAreaLineups ??= new();
            List<uint> cards = preFightData.CardIds ?? [];
            ArenaAreaLineupRecord record = new()
            {
                AreaId = areaId,
                Point = point,
                SelectEnvironment = Math.Max(0, preFightData.ArenaSelectIndex)
            };
            for (int slot = 0; slot < 3; slot++)
            {
                uint cardId = slot < cards.Count ? cards[slot] : 0u;
                CharacterData? ch = cardId > 0
                    ? session.character?.Characters.FirstOrDefault(c => c.Id == cardId)
                    : null;
                record.CharacterList.Add(cardId > 0 ? checked((int)cardId) : 0);
                record.AbilityList.Add(ch is not null && session.character is not null
                    ? (int)Math.Clamp(CharacterPower.Calculate(session, ch), 0, int.MaxValue)
                    : 0);
                record.QualityList.Add(ch?.Quality ?? 0);
                record.HeadFashionIds.Add(ch is not null
                    ? (int)(ch.CharacterHeadInfo?.HeadFashionId > 0 ? ch.CharacterHeadInfo.HeadFashionId : ch.FashionId)
                    : 0);
                record.HeadFashionTypes.Add(ch?.CharacterHeadInfo?.HeadFashionType ?? 0);
                record.PartnerList.Add(cardId > 0
                    ? session.character?.Partners.FirstOrDefault(p => p.CharacterId == checked((int)cardId))?.TemplateId ?? 0
                    : 0);
            }
            state.ArenaAreaLineups[areaId] = record;
        }

        internal static List<P2P.P2PArenaAreaRecord> BuildP2PArenaRecords(
            SimulatedBattlefieldState state,
            IReadOnlyList<int> activeAreas)
        {
            if (state.ArenaAreaLineups is null || state.ArenaAreaLineups.Count == 0)
                return [];
            List<P2P.P2PArenaAreaRecord> list = [];
            foreach (int areaId in activeAreas)
            {
                if (!state.ArenaAreaLineups.TryGetValue(areaId, out ArenaAreaLineupRecord? rec) || rec.Point <= 0)
                    continue;
                list.Add(new P2P.P2PArenaAreaRecord
                {
                    AreaId = rec.AreaId,
                    Point = rec.Point,
                    SelectEnvironment = rec.SelectEnvironment,
                    CharacterList = rec.CharacterList.ToList(),
                    HeadFashionIds = rec.HeadFashionIds.ToList(),
                    HeadFashionTypes = rec.HeadFashionTypes.ToList(),
                    AbilityList = rec.AbilityList.ToList(),
                    PartnerList = rec.PartnerList.ToList(),
                    QualityList = rec.QualityList.ToList()
                });
            }
            return list;
        }

        private static List<ArenaChallengeCharacterRecord> BuildLocalCharacterRecords(
            SimulatedBattlefieldState state,
            IReadOnlyList<int> activeAreas)
        {
            if (state.ArenaAreaLineups is null || state.ArenaAreaLineups.Count == 0)
                return [];
            List<ArenaChallengeCharacterRecord> records = [];
            foreach (int areaId in activeAreas)
            {
                if (!state.ArenaAreaLineups.TryGetValue(areaId, out ArenaAreaLineupRecord? rec) || rec.Point <= 0)
                    continue;
                records.Add(ToWireRecord(rec.AreaId, rec.Point, rec.SelectEnvironment, rec.CharacterList,
                    rec.HeadFashionIds, rec.HeadFashionTypes, rec.AbilityList, rec.PartnerList, rec.QualityList));
            }
            return records;
        }

        private static List<ArenaChallengeCharacterRecord> BuildRemoteCharacterRecords(
            IReadOnlyList<P2P.P2PArenaAreaRecord>? remote)
        {
            if (remote is null || remote.Count == 0)
                return [];
            List<ArenaChallengeCharacterRecord> records = [];
            foreach (P2P.P2PArenaAreaRecord rec in remote)
            {
                if (rec.AreaId <= 0)
                    continue;
                records.Add(ToWireRecord(rec.AreaId, rec.Point, rec.SelectEnvironment, rec.CharacterList,
                    rec.HeadFashionIds, rec.HeadFashionTypes, rec.AbilityList, rec.PartnerList, rec.QualityList));
            }
            return records;
        }

        private static ArenaChallengeCharacterRecord ToWireRecord(
            int areaId,
            int point,
            int selectEnvironment,
            IReadOnlyList<int> characterList,
            IReadOnlyList<int> headFashionIds,
            IReadOnlyList<int> headFashionTypes,
            IReadOnlyList<int> abilityList,
            IReadOnlyList<int> partnerList,
            IReadOnlyList<int> qualityList)
        {
            ArenaChallengeCharacterRecord wire = new()
            {
                AreaId = areaId,
                Point = Math.Max(0, point),
                SelectEnvironment = Math.Max(0, selectEnvironment)
            };
            for (int i = 0; i < 3; i++)
            {
                int charId = i < characterList.Count && characterList[i] > 0 ? characterList[i] : 0;
                wire.CharacterList.Add(charId);
                wire.CharacterHeadInfoList.Add(new ArenaChallengeCharacterHeadInfo
                {
                    HeadFashionId = charId > 0 && i < headFashionIds.Count && headFashionIds[i] > 0 ? headFashionIds[i] : 0,
                    HeadFashionType = charId > 0 && i < headFashionTypes.Count && headFashionTypes[i] > 0 ? headFashionTypes[i] : 0
                });
                wire.AbilityList.Add(charId > 0 && i < abilityList.Count && abilityList[i] > 0 ? abilityList[i] : 0);
                wire.PartnerList.Add(charId > 0 && i < partnerList.Count && partnerList[i] > 0 ? partnerList[i] : 0);
                wire.QualityList.Add(charId > 0 && i < qualityList.Count && qualityList[i] > 0 ? qualityList[i] : 0);
            }
            return wire;
        }

        private static void ResetPoints(SimulatedBattlefieldState s)
        {
            s.ArenaPoint = 0; s.ArenaLastPointTime = 0; s.ArenaTaintedActivityNo = 0; s.ArenaAreaMaxPoints.Clear(); s.ArenaStageMaxPoints.Clear(); s.ArenaDistributeMaxPoints.Clear();
            s.ArenaAreaStageBestRecords?.Clear();
            s.ArenaAreaLineups?.Clear();
        }
        private static JObject ActivityConfig => Config.Value["ArenaActivity"] as JObject ?? throw new InvalidDataException($"{ConfigPath}: ArenaActivity missing.");
        private static int CurrentActivity(long? now) => ActivityConfig.Value<int>("BaseActivityNo")
            + checked((int)CycleIndex(now)) * ActivityConfig.Value<int>("ActivityStep");
        private static long CycleTeamTime(long? now) =>
            RequiredLong(ActivityConfig, "BaseTeamTime") + CycleIndex(now) * RequiredLong(Config.Value, "CycleSeconds");
        private static long CycleIndex(long? now)
        {
            long cycle = RequiredLong(Config.Value, "CycleSeconds");
            long fightDuration = RequiredLong(ActivityConfig, "FightDurationSeconds");
            long announcementGap = cycle - fightDuration;
            long elapsed = (now ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds()) - RequiredLong(ActivityConfig, "BaseTeamTime") + announcementGap;
            return Math.Max(0, elapsed / cycle);
        }
        private static int RequiredInt(JObject o, string key) { int value = o.Value<int>(key); return value > 0 ? value : throw new InvalidDataException($"{ConfigPath}: {key} must be positive."); }
        private static long RequiredLong(JObject o, string key) { long value = o.Value<long>(key); return value > 0 ? value : throw new InvalidDataException($"{ConfigPath}: {key} must be positive."); }
    }
}
