using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Game;
using AscNet.Table.V2.share.character.skill;
using AscNet.Table.V2.share.fuben.transfinite;
using AscNet.Table.V2.share.reward;
using AscNet.Table.V2.share.item;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MessagePack;

namespace AscNet.GameServer.Handlers;

[MessagePackObject(true)] public sealed class TransfiniteGetRotateSettleInfoRequest { }
[MessagePackObject(true)] public sealed class TransfiniteGetRotateSettleInfoResponse { public int Code { get; set; } public int MaxStageProgressIndex { get; set; } public int SettleTransfiniteScore { get; set; } public int UnSettleTransfiniteScore { get; set; } public List<RewardGoods> RewardGoodsList { get; set; } = new(); }
[MessagePackObject(true)] public sealed class NotifyTransfiniteData { public TransfiniteData? TransfiniteData { get; set; } }
[MessagePackObject(true)] public sealed class TransfiniteData { public int ActivityId { get; set; } public int CircleId { get; set; } public long BeginTime { get; set; } public int RegionId { get; set; } public int StageGroupIndex { get; set; } public List<TransfiniteBattleInfo> BattleInfo { get; set; } = new(); public List<TransfiniteBestSpendTime> BestSpendTime { get; set; } = new(); public List<int> GotScoreRewardIndex { get; set; } = new(); public bool SendActivityStartMail { get; set; } public int MaxRotateStageProgressIndex { get; set; } public TransfiniteRotateSettleInfo? RotateSettleInfo { get; set; } public int StageGroupId { get; set; } public long LastModifyTime { get; set; } public int ScoreRewardGroupId { get; set; } }
[MessagePackObject(true)] public sealed class TransfiniteBattleInfo { public int StageGroupId { get; set; } public int StageProgressIndex { get; set; } public int StartStageProgress { get; set; } public TransfiniteTeamInfo? TeamInfo { get; set; } public List<TransfiniteStageInfo> StageInfo { get; set; } = new(); public TransfiniteBattleResult? Result { get; set; } public TransfiniteBattleResult? LastResult { get; set; } public List<TransfiniteBattleResult> HistoryResults { get; set; } = new(); }
[MessagePackObject(true)] public sealed class TransfiniteTeamInfo { public List<long> CharacterIdList { get; set; } = new(); public int CaptainPos { get; set; } public int FirstFightPos { get; set; } public int SelectedGeneralSkill { get; set; } public int EnterCgIndex { get; set; } public int SettleCgIndex { get; set; } }
[MessagePackObject(true)] public sealed class TransfiniteStageInfo { public int StageId { get; set; } public bool IsWin { get; set; } public int SpendTime { get; set; } public int Score { get; set; } }
[MessagePackObject(true)] public sealed class TransfiniteBattleResult { public int LastWinStageId { get; set; } public List<TransfiniteCharacterResult> CharacterResultList { get; set; } = new(); public int StageSpendTime { get; set; } }
[MessagePackObject(true)] public sealed class TransfiniteCharacterResult { public long CharacterId { get; set; } public int HpPercent { get; set; } public int Energy { get; set; } }
[MessagePackObject(true)] public sealed class TransfiniteBestSpendTime { public int StageGroupId { get; set; } public int BestSpendTime { get; set; } }
[MessagePackObject(true)] public sealed class TransfiniteRotateSettleInfo { public int MaxStageProgressIndex { get; set; } public int ScoreRewardGroupId { get; set; } public int SettleTransfiniteScore { get; set; } public int UnSettleTransfiniteScore { get; set; } public List<int> GotScoreRewardIndex { get; set; } = new(); }
[MessagePackObject(true)] public sealed class TransfiniteSetTeamRequest { public int StageGroupId { get; set; } public TransfiniteTeamInfo? TeamInfo { get; set; } public bool ResetStageIndex { get; set; } }
[MessagePackObject(true)] public sealed class TransfiniteSetTeamResponse { public int Code { get; set; } public TransfiniteBattleInfo? BattleInfo { get; set; } }
[MessagePackObject(true)] public sealed class TransfiniteConfirmBattleResultRequest { public int StageGroupId { get; set; } public bool IsGiveUp { get; set; } }
[MessagePackObject(true)] public sealed class TransfiniteConfirmBattleResultResponse { public int Code { get; set; } public List<RewardGoods>? RewardGoodsList { get; set; } public TransfiniteBattleInfo? BattleInfo { get; set; } }
[MessagePackObject(true)] public sealed class TransfiniteResetStageGroupRequest { public int StageGroupId { get; set; } }
[MessagePackObject(true)] public sealed class TransfiniteResetStageGroupResponse { public int Code { get; set; } public List<RewardGoods> RewardGoodsList { get; set; } = new(); public TransfiniteBattleInfo? BattleInfo { get; set; } }
[MessagePackObject(true)] public sealed class TransfiniteGetScoreRewardRequest { public List<int> ScoreRewardIndex { get; set; } = new(); }
[MessagePackObject(true)] public sealed class TransfiniteGetScoreRewardResponse { public int Code { get; set; } public List<RewardGoods> RewardGoodsList { get; set; } = new(); public List<int> GotScoreRewardIndex { get; set; } = new(); }

internal static class TransfiniteModule
{
    internal const int ActivityNotOpen = 20201001, StageGroupCfgNotFound = 20201006, NoRotateSettlement = 20201023;
    // XItemManager.ItemId.TransfiniteScore = 105 in the authoritative client enum.
    private const int TransfiniteScoreItemId = 105;
    private static readonly Lazy<Dictionary<int, TransfiniteActivityTable>> Activities = new(() => TableReaderV2.Parse<TransfiniteActivityTable>().ToDictionary(x => x.Id));
    private static readonly Lazy<IReadOnlyList<(TransfiniteActivityTable Activity, ActivityScheduleEntry Schedule, long EndTime)>> AnchoredActivities = new(() =>
    {
        (TransfiniteActivityTable Activity, ActivityScheduleEntry Schedule)[] anchors = Activities.Value.Values
            .Select(activity => (Activity: activity, Schedule: ActivityScheduleService.TryGet(activity.TimeId, out ActivityScheduleEntry schedule) ? schedule : default))
            .Where(anchor => anchor.Schedule.Id != 0 && anchor.Schedule.Source.StartsWith("version-history:", StringComparison.Ordinal))
            .OrderBy(anchor => anchor.Schedule.StartTime)
            .ThenBy(anchor => anchor.Schedule.Id)
            .ToArray();
        return anchors.Select((anchor, index) => (anchor.Activity, anchor.Schedule,
            EndTime: index + 1 < anchors.Length ? anchors[index + 1].Schedule.StartTime : long.MaxValue)).ToArray();
    });
    private static readonly Lazy<List<TransfiniteRegionTable>> Regions = new(() => TableReaderV2.Parse<TransfiniteRegionTable>());
    private static readonly Lazy<Dictionary<int, TransfiniteRotateGroupTable>> Rotates = new(() => TableReaderV2.Parse<TransfiniteRotateGroupTable>().ToDictionary(x => x.RotateGroupId));
    private static readonly Lazy<Dictionary<int, TransfiniteStageGroupTable>> Groups = new(() => TableReaderV2.Parse<TransfiniteStageGroupTable>().ToDictionary(x => x.StageGroupId));
    private static readonly Lazy<Dictionary<int, TransfiniteStageTable>> Stages = new(() => TableReaderV2.Parse<TransfiniteStageTable>().ToDictionary(x => x.StageId));
    private static readonly Lazy<Dictionary<int, TransfiniteStrengthenTable>> Strengthens = new(() => TableReaderV2.Parse<TransfiniteStrengthenTable>().ToDictionary(x => x.StrengthenId));
    private static readonly Lazy<List<TransfiniteIslandTable>> Islands = new(() => TableReaderV2.Parse<TransfiniteIslandTable>());
    private static readonly Lazy<List<TransfiniteScoreRewardGroupTable>> Rewards = new(() => TableReaderV2.Parse<TransfiniteScoreRewardGroupTable>());
    private static readonly Lazy<List<TransfiniteStartStageProgressTable>> StartProgress = new(() => TableReaderV2.Parse<TransfiniteStartStageProgressTable>());
    private static readonly Lazy<HashSet<int>> GeneralSkills = new(() => TableReaderV2.Parse<CharacterGeneralSkillTable>().Select(x => x.Id).ToHashSet());
    private static readonly Lazy<Dictionary<int, ItemTable>> Items = new(() => TableReaderV2.Parse<ItemTable>().ToDictionary(x => x.Id));
    internal static bool IsStage(uint id) => id <= int.MaxValue && Stages.Value.ContainsKey((int)id);
    /// <summary>Whether the saved Clash Reflection state belongs to an activity that is open (the database tool reads this).</summary>
    internal static bool ToolAuthorized([NotNullWhen(true)] TransfiniteState? x) => Authorized(x);
    private static bool Authorized([NotNullWhen(true)] TransfiniteState? x) => x is not null && x.ActivityAuthorizedUntil > DateTimeOffset.UtcNow.ToUnixTimeSeconds() && Activities.Value.ContainsKey(x.ActivityId);

    internal static void PrepareLogin(Session session, long now)
    {
        TransfiniteState? previous = session.player.Transfinite;
        int previousActivity = previous?.ActivityId ?? 0;
        int previousCircle = previous?.CircleId ?? 0;
        PrepareLogin(session.player, now);
        if (session.player.Transfinite is not { } current)
            return;

        int score = Score(session);
        bool newRotation = previousActivity != current.ActivityId || previousCircle != current.CircleId;
        string terminalPrefix = $"transfinite-terminal:{current.ActivityId}:{current.CircleId}:";
        string resetPrefix = $"transfinite-reset:{current.ActivityId}:{current.CircleId}:";
        string legacyPrefix = $"transfinite-score:{current.ActivityId}:{current.CircleId}:";
        bool backedByCurrentRotation = session.inventory.AppliedRewardClaims.Any(claim =>
            claim.StartsWith(terminalPrefix, StringComparison.Ordinal)
            || claim.StartsWith(resetPrefix, StringComparison.Ordinal)
            || claim.StartsWith(legacyPrefix, StringComparison.Ordinal));
        if (score > 0 && (newRotation || !backedByCurrentRotation))
        {
            session.inventory.Do(TransfiniteScoreItemId, -score);
            session.inventory.SaveChecked();
        }
        RepairLegacyAnchoredTerminal(session, current);
    }

    // Runs paid before AnchorSkippedScore existed missed the skipped stages' base score. The run's anchor was never stored,
    // but it is the one PrepareLogin derived from the outgoing progress, which the rotate-settle state/receipt still holds.
    // Grant that shortfall once. Untraceable: a SetTeam ResetStageIndex restart with no won stage (leaves no claim), and
    // runs paid after the fix but before TerminalPaidGroupId existed (indistinguishable, so they would be over-granted).
    // One-time migration cutoff (commit d6364b4 time, 2026-10-27T15:19:54Z): before it no server contained the anchor fix. Not gameplay data.
    private const long AnchorFixCutoff = 1793114394;
    private static void RepairLegacyAnchoredTerminal(Session session, TransfiniteState state)
    {
        string prefix = $"{state.ActivityId}:{state.CircleId}:";
        List<string> claims = session.inventory.AppliedRewardClaims;
        string repairKey = $"transfinite-terminal-anchor-repair:{prefix}{state.StageGroupId}";
        int outgoing = state.RotateSettleInfo?.MaxStageProgressIndex ?? state.LastRotateReceipt?.MaxStageProgressIndex ?? 0;
        long rotation = state.RotateSettleInfo?.RotationId ?? state.LastRotateReceipt?.RotationId ?? 0;
        var schedule = GetAnchoredActivities().FirstOrDefault(x => x.Activity.Id == state.ActivityId);
        if (state.TerminalPaidGroupId != 0 || state.LastModifyTime <= 0 || state.LastModifyTime >= AnchorFixCutoff || schedule.Activity is null || rotation <= 0 || rotation >= state.CircleId
            // The outgoing circle must belong to this activity's schedule, else PrepareLogin never applied an anchor.
            || rotation - schedule.Schedule.StartTime / schedule.Activity.CycleSeconds - 1 < 0
            || !claims.Contains($"transfinite-terminal:{prefix}{state.StageGroupId}")
            || claims.Contains(repairKey)
            || claims.Any(c => c.StartsWith($"transfinite-reset:{prefix}{state.StageGroupId}:", StringComparison.Ordinal)
                || c.StartsWith($"transfinite-score:{prefix}", StringComparison.Ordinal))
            || session.inventory.Items.All(x => x.Id != TransfiniteScoreItemId))
            return;
        int anchor = StartProgressFor(outgoing);
        if (anchor <= 1 || !Groups.Value.TryGetValue(state.StageGroupId, out var group)) return;
        int skipped = group.StageId.Take(Math.Min(anchor - 1, group.StageId.Count))
            .Sum(id => Stages.Value.TryGetValue(id, out var stage) ? stage.Score ?? 0 : 0);
        if (skipped <= 0) return;
        RewardHandler.ApplyRewardsOnceAndPersist(
            [new RewardGrant(repairKey, [new RewardGoodsTable { Id = TransfiniteScoreItemId, TemplateId = TransfiniteScoreItemId, Count = skipped }], EventCause: WheelchairManualGuideManager.GetUniqueWeeklyEventCause(91))], session);
    }
    private static int StartProgressFor(int outgoing) =>
        StartProgress.Value.Where(x => x.LastProgress <= outgoing).OrderByDescending(x => x.LastProgress).Select(x => x.StartProgress).FirstOrDefault();

    internal static void PrepareLogin(Player player, long now)
    {
        var anchor = GetAnchoredActivities().LastOrDefault(x => x.Schedule.StartTime <= now);
        if (anchor.Activity is null || !Select(anchor.Activity, anchor.Schedule, (int)player.PlayerData.Level, now, out TransfiniteState? next))
        {
            if (player.Transfinite is { ActivityAuthorizedUntil: not 0 } inactive)
            {
                inactive.ActivityAuthorizedUntil = 0;
                player.Save();
            }
            return;
        }
        next!.ActivityAuthorizedUntil = anchor.EndTime;
        if (player.Transfinite is { } old)
        {
            if (old.ActivityId == next.ActivityId && old.CircleId == next.CircleId)
            {
                bool metadataMatches = old.ActivityAuthorizedUntil == next.ActivityAuthorizedUntil
                    && old.BeginTime == next.BeginTime
                    && old.RegionId == next.RegionId
                    && old.StageGroupIndex == next.StageGroupIndex
                    && old.StageGroupId == next.StageGroupId
                    && old.ScoreRewardGroupId == next.ScoreRewardGroupId;
                if (metadataMatches && (old.BattleInfo is not { } battle || IsAllowedGroup(next, battle.StageGroupId)))
                    return;
                old.ActivityAuthorizedUntil = next.ActivityAuthorizedUntil;
                old.BeginTime = next.BeginTime;
                old.RegionId = next.RegionId;
                old.StageGroupIndex = next.StageGroupIndex;
                old.StageGroupId = next.StageGroupId;
                old.ScoreRewardGroupId = next.ScoreRewardGroupId;
                if (old.BattleInfo is { } staleBattle && !IsAllowedGroup(next, staleBattle.StageGroupId))
                    old.BattleInfo = null;
                player.Save();
                return;
            }
            int outgoing = old.MaxRotateStageProgressIndex;
            if (old.BattleInfo?.StageGroupId == old.StageGroupId)
                outgoing = Math.Max(outgoing, old.BattleInfo.StageProgressIndex);
            if (old.ActivityId == next.ActivityId)
            {
                int progressAnchor = StartProgressFor(outgoing);
                if (progressAnchor > 0)
                    next.BattleInfo = new() { StageGroupId = next.StageGroupId, StageProgressIndex = progressAnchor - 1, StartStageProgress = progressAnchor };
                next.MaxRotateStageProgressIndex = outgoing;
            }
            next.RotateSettleInfo = new() { RotationId = old.CircleId, RegionId = old.RegionId, MaxStageProgressIndex = outgoing, ScoreRewardGroupId = 0 };
        }
        player.Transfinite = next; player.Save();
    }
    private static bool Select(TransfiniteActivityTable activity, ActivityScheduleEntry schedule, int level, long now, out TransfiniteState? state)
    {
        state = null;
        if (activity.CycleSeconds <= 0 || now < schedule.StartTime)
            return false;
        TransfiniteRegionTable? region = Regions.Value.SingleOrDefault(x => level >= x.MinLv && level <= x.MaxLv);
        if (region is null || !Rotates.Value.TryGetValue(region.RotateGroupId, out var rotate) || rotate.StageGroupId.Count == 0)
            return false;
        long cycleOffset = (now - schedule.StartTime) / activity.CycleSeconds;
        long begin = schedule.StartTime + cycleOffset * activity.CycleSeconds;
        long circle = schedule.StartTime / activity.CycleSeconds + cycleOffset + 1;
        if (circle > int.MaxValue)
            return false;
        int index = (int)((circle - 1) % rotate.StageGroupId.Count);
        int group = rotate.StageGroupId[index];
        if (!Groups.Value.ContainsKey(group) || !Rewards.Value.Any(x => x.RegionId == region.RegionId && x.ScoreRewardGroupId == region.ScoreRewardGroupId))
            return false;
        state = new() { ActivityId = activity.Id, CircleId = (int)circle, BeginTime = begin, RegionId = region.RegionId, StageGroupIndex = index, StageGroupId = group, ScoreRewardGroupId = region.ScoreRewardGroupId };
        return true;
    }
    internal static IReadOnlyList<(TransfiniteActivityTable Activity, ActivityScheduleEntry Schedule, long EndTime)> GetAnchoredActivities() => AnchoredActivities.Value;
    internal static NotifyTransfiniteData BuildNotify(Player player) => Authorized(player.Transfinite) ? new() { TransfiniteData = ToWire(player.Transfinite!) } : new();

    [RequestPacketHandler("TransfiniteSetTeamRequest")]
    public static void SetTeam(Session s, Packet.Request p)
    {
        TransfiniteSetTeamRequest r = p.Deserialize<TransfiniteSetTeamRequest>();
        TransfiniteState? state = s.player.Transfinite;
        if (!Authorized(state))
        {
            s.SendResponse(new TransfiniteSetTeamResponse { Code = ActivityNotOpen }, p.Id);
            return;
        }
        if (r.TeamInfo is null || !IsAllowedGroup(state!, r.StageGroupId) || !ValidTeam(s, r.TeamInfo)
            || s.fight is not null || state.BattleInfo?.LastResult is not null)
        {
            s.SendResponse(new TransfiniteSetTeamResponse { Code = StageGroupCfgNotFound }, p.Id);
            return;
        }

        TransfiniteBattleState? battle = state.BattleInfo;
        if (battle is null || r.ResetStageIndex)
            battle = new() { StageGroupId = r.StageGroupId, StartStageProgress = 1 };
        else if (battle.StageGroupId != r.StageGroupId)
        {
            s.SendResponse(new TransfiniteSetTeamResponse { Code = StageGroupCfgNotFound }, p.Id);
            return;
        }
        battle.TeamInfo = ToState(r.TeamInfo);
        battle.Result ??= new();
        state.BattleInfo = battle;
        state.LastModifyTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        s.player.Save();
        s.SendResponse(new TransfiniteSetTeamResponse { BattleInfo = ToWire(battle) }, p.Id);
    }
    [RequestPacketHandler("TransfiniteConfirmBattleResultRequest")]
    public static void Confirm(Session s, Packet.Request p)
    {
        var r = p.Deserialize<TransfiniteConfirmBattleResultRequest>();
        var state = s.player.Transfinite;
        var battle = state?.BattleInfo;
        if (!Authorized(state)) { s.SendResponse(new TransfiniteConfirmBattleResultResponse { Code = ActivityNotOpen }, p.Id); return; }
        if (!IsAllowedGroup(state!, r.StageGroupId) || battle?.LastResult is null || battle.StageGroupId != r.StageGroupId) { s.SendResponse(new TransfiniteConfirmBattleResultResponse { Code = StageGroupCfgNotFound }, p.Id); return; }

        TransfiniteState stateSnapshot = BsonSerializer.Deserialize<TransfiniteState>(state.ToBson());
        MissionProgressState progressSnapshot = BsonSerializer.Deserialize<MissionProgressState>(s.player.MissionProgress.ToBson());
        if (r.IsGiveUp)
        {
            battle.LastResult = null;
            try { s.player.Save(); }
            catch { s.player.Transfinite = stateSnapshot; s.SendResponse(new TransfiniteConfirmBattleResultResponse { Code = StageGroupCfgNotFound }, p.Id); return; }
            s.SendResponse(new TransfiniteConfirmBattleResultResponse { BattleInfo = ToWire(battle) }, p.Id);
            return;
        }

        int stageId = battle.LastResult.LastWinStageId;
        if (!Expected(battle, stageId) || !Stages.Value.TryGetValue(stageId, out var row)) { s.SendResponse(new TransfiniteConfirmBattleResultResponse { Code = StageGroupCfgNotFound }, p.Id); return; }
        int score = row.Score ?? 0;
        int extra = row.ExtraScore ?? 0;
        if (score < 0 || extra < 0 || (extra > 0 && (row.ExtraTimeLimit is null || row.ExtraTimeLimit <= 0))) { s.SendResponse(new TransfiniteConfirmBattleResultResponse { Code = StageGroupCfgNotFound }, p.Id); return; }
        if (extra > 0 && battle.LastResult.StageSpendTime < row.ExtraTimeLimit) score = checked(score + extra);

        battle.StageInfo.Add(new() { StageId = stageId, IsWin = true, SpendTime = battle.LastResult.StageSpendTime, Score = score });
        battle.HistoryResults.Add(battle.LastResult);
        battle.Result = battle.LastResult;
        battle.LastResult = null;
        battle.StageProgressIndex++;
        if (battle.StageGroupId == state.StageGroupId) state.MaxRotateStageProgressIndex = Math.Max(state.MaxRotateStageProgressIndex, battle.StageProgressIndex);
        bool terminal = battle.StageProgressIndex >= Groups.Value[battle.StageGroupId].StageId.Count;
        if (terminal)
        {
            int total = battle.StageInfo.Sum(x => x.Score);
            state.TerminalPaidGroupId = battle.StageGroupId;
            state.TerminalSkippedScore = AnchorSkippedScore(battle);
            int spend = battle.StageInfo.Sum(x => x.SpendTime);
            if (!state.BestSpendTime.TryGetValue(battle.StageGroupId, out int best) || spend < best) state.BestSpendTime[battle.StageGroupId] = spend;
            state.BattleInfo = null;
        }

        NotifyTask? taskUpdate = TaskModule.RecordTransfiniteConfirmedProgress(s, battle.StageGroupId, stageId, battle.Result!.StageSpendTime, row.ExtraTimeLimit, battle.StageProgressIndex);
        try
        {
            RewardApplicationResult? applied = null;
            if (terminal)
            {
                int total = checked(battle.StageInfo.Sum(x => x.Score) + AnchorSkippedScore(battle));
                applied = RewardHandler.ApplyRewardsOnceAndPersist(
                    [new RewardGrant($"transfinite-terminal:{state.ActivityId}:{state.CircleId}:{battle.StageGroupId}", [new RewardGoodsTable { Id = TransfiniteScoreItemId, TemplateId = TransfiniteScoreItemId, Count = total }], EventCause: WheelchairManualGuideManager.GetUniqueWeeklyEventCause(91))], s);
            }
            s.player.SaveChecked();
            if (taskUpdate is not null) s.SendPush(taskUpdate);
            if (applied is not null) applied.SendPushes(s);
            s.SendResponse(terminal
                ? new TransfiniteConfirmBattleResultResponse { RewardGoodsList = applied!.RewardGoods }
                : new TransfiniteConfirmBattleResultResponse { BattleInfo = ToWire(battle) }, p.Id);
        }
        catch
        {
            s.player.Transfinite = stateSnapshot;
            s.player.MissionProgress = progressSnapshot;
            s.SendResponse(new TransfiniteConfirmBattleResultResponse { Code = StageGroupCfgNotFound }, p.Id);
        }
    }
    [RequestPacketHandler("TransfiniteResetStageGroupRequest")]
    public static void Reset(Session s, Packet.Request p)
    {
        var r = p.Deserialize<TransfiniteResetStageGroupRequest>();
        TransfiniteState? state = s.player.Transfinite;
        TransfiniteBattleState? battle = state?.BattleInfo;
        if (!Authorized(state)) { s.SendResponse(new TransfiniteResetStageGroupResponse { Code = ActivityNotOpen }, p.Id); return; }
        if (battle is null
            || battle.StageGroupId != r.StageGroupId
            || !IsAllowedGroup(state!, r.StageGroupId)
            || !TryTally(battle, out int score)
            || s.fight is { } fight
                && (fight.PreFight.PreFightData.StageId > int.MaxValue || !Expected(battle, (int)fight.PreFight.PreFightData.StageId)))
        {
            s.SendResponse(new TransfiniteResetStageGroupResponse { Code = StageGroupCfgNotFound }, p.Id);
            return;
        }

        TransfiniteState snapshot = BsonSerializer.Deserialize<TransfiniteState>(state!.ToBson());
        Inventory inventorySnapshot = BsonSerializer.Deserialize<Inventory>(s.inventory.ToBson());
        var guideReceiptsSnapshot = s.player.WheelchairManualGuideRewardReceipts;
        Fight? fightSnapshot = s.fight;
        state.BattleInfo = null;
        state.LastModifyTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        s.fight = null;
        RewardApplicationResult? applied = null;
        try
        {
            if (score > 0)
                applied = RewardHandler.ApplyRewardsOnceAndPersist(
                    [new RewardGrant($"transfinite-reset:{state.ActivityId}:{state.CircleId}:{battle.StageGroupId}:{battle.StageProgressIndex}",
                        [new RewardGoodsTable { Id = TransfiniteScoreItemId, TemplateId = TransfiniteScoreItemId, Count = score }], EventCause: WheelchairManualGuideManager.GetUniqueWeeklyEventCause(91))], s);
            s.player.Save();
        }
        catch
        {
            s.player.Transfinite = snapshot;
            s.fight = fightSnapshot;
            // The grant can throw after mutating the inventory (applied stays null), so roll back whenever it ran.
            if (score > 0)
            {
                s.inventory = inventorySnapshot;
                try { s.inventory.SaveChecked(); } catch { }
                s.player.WheelchairManualGuideRewardReceipts = guideReceiptsSnapshot;
                try { s.player.SaveChecked(); } catch { }
            }
            s.SendResponse(new TransfiniteResetStageGroupResponse { Code = StageGroupCfgNotFound }, p.Id);
            return;
        }
        applied?.SendPushes(s);
        s.SendResponse(new TransfiniteResetStageGroupResponse { RewardGoodsList = applied?.RewardGoods ?? [] }, p.Id);
    }
    [RequestPacketHandler("TransfiniteGetScoreRewardRequest")] public static void GetScoreReward(Session s, Packet.Request p) { var r = p.Deserialize<TransfiniteGetScoreRewardRequest>(); var state = s.player.Transfinite; if (!Authorized(state)) { s.SendResponse(new TransfiniteGetScoreRewardResponse { Code = ActivityNotOpen }, p.Id); return; } var group = Rewards.Value.SingleOrDefault(x => x.RegionId == state!.RegionId && x.ScoreRewardGroupId == state.ScoreRewardGroupId); if (group is null || r.ScoreRewardIndex.Count == 0 || r.ScoreRewardIndex.Distinct().Count() != r.ScoreRewardIndex.Count || r.ScoreRewardIndex.Any(i => i < 0 || i >= group.Score.Count || i >= group.RewardId.Count || state.GotScoreRewardIndex.Contains(i) || group.Score[i] > Score(s) || group.RewardId[i] <= 0)) { s.SendResponse(new TransfiniteGetScoreRewardResponse { Code = StageGroupCfgNotFound }, p.Id); return; } try { var applied = RewardHandler.ApplyRewardsOnceAndPersist(r.ScoreRewardIndex.Select(i => new RewardGrant($"transfinite-score:{state.ActivityId}:{state.CircleId}:{i}", RewardHandler.GetRewardGoods(group.RewardId[i]), EventCause: WheelchairManualGuideManager.GetUniqueWeeklyEventCause(91))).ToList(), s); int before = state.GotScoreRewardIndex.Count; state.GotScoreRewardIndex.AddRange(r.ScoreRewardIndex); try { s.player.Save(); } catch { state.GotScoreRewardIndex.RemoveRange(before, r.ScoreRewardIndex.Count); throw; } applied.SendPushes(s); s.SendResponse(new TransfiniteGetScoreRewardResponse { RewardGoodsList = applied.RewardGoods, GotScoreRewardIndex = state.GotScoreRewardIndex.ToList() }, p.Id); } catch { s.SendResponse(new TransfiniteGetScoreRewardResponse { Code = StageGroupCfgNotFound }, p.Id); } }
    [RequestPacketHandler("TransfiniteGetRotateSettleInfoRequest")]
    public static void GetRotateSettleInfo(Session s, Packet.Request p)
    {
        _ = p.Deserialize<TransfiniteGetRotateSettleInfoRequest>(); var state = s.player.Transfinite;
        if (!Authorized(state)) { s.SendResponse(new TransfiniteGetRotateSettleInfoResponse { Code = ActivityNotOpen }, p.Id); return; }
        if (state!.RotateSettleInfo is not { } pending) { if (state.LastRotateReceipt is { } completed) { s.SendResponse(ToResponse(completed), p.Id); return; } s.SendResponse(new TransfiniteGetRotateSettleInfoResponse { Code = NoRotateSettlement }, p.Id); return; }
        if (pending.ScoreRewardGroupId == 0) { var sentinelReceipt = new TransfiniteRotateSettleReceipt { RotationId = pending.RotationId, MaxStageProgressIndex = pending.MaxStageProgressIndex, SettleTransfiniteScore = 0, UnSettleTransfiniteScore = 0 }; if (!CommitRotateReceipt(s, state, sentinelReceipt)) { s.SendResponse(new TransfiniteGetRotateSettleInfoResponse { Code = StageGroupCfgNotFound }, p.Id); return; } s.SendResponse(ToResponse(sentinelReceipt), p.Id); return; }
        TransfiniteScoreRewardGroupTable? group = Rewards.Value.SingleOrDefault(x => x.RegionId == pending.RegionId && x.ScoreRewardGroupId == pending.ScoreRewardGroupId);
        if (group is null || !TryResolveRotateRewards(pending, group, out List<RewardGoodsTable> rows)) { s.SendResponse(new TransfiniteGetRotateSettleInfoResponse { Code = StageGroupCfgNotFound }, p.Id); return; }
        List<TransfiniteInventoryReceipt> matches = s.inventory.TransfiniteReceipts.Where(x => x.ActivityId == state.ActivityId && x.RotationId == pending.RotationId).Take(2).ToList();
        if (matches.Count > 1) { s.SendResponse(new TransfiniteGetRotateSettleInfoResponse { Code = StageGroupCfgNotFound }, p.Id); return; }
        if (matches.SingleOrDefault() is { } saved) { if (!ReceiptMatches(saved, pending, rows) || !CommitRotateReceipt(s, state, ToPlayerReceipt(saved), rows)) { s.SendResponse(new TransfiniteGetRotateSettleInfoResponse { Code = StageGroupCfgNotFound }, p.Id); return; } SendReceiptPush(s, saved); WheelchairManualGuideManager.SendUpdate(s); s.SendResponse(ToResponse(saved), p.Id); return; }
        if (!CanApplyItems(rows, s.inventory)) { s.SendResponse(new TransfiniteGetRotateSettleInfoResponse { Code = StageGroupCfgNotFound }, p.Id); return; }
        List<RewardGoods> goods = rows.Select(x => new RewardGoods { Id = x.Id, TemplateId = x.TemplateId, Count = x.Count, RewardType = (int)RewardType.Item }).ToList();
        TransfiniteInventoryReceipt receipt = new() { ActivityId = state.ActivityId, RotationId = pending.RotationId, RegionId = pending.RegionId, ScoreRewardGroupId = pending.ScoreRewardGroupId, MaxStageProgressIndex = pending.MaxStageProgressIndex, SettleTransfiniteScore = pending.SettleTransfiniteScore, UnSettleTransfiniteScore = pending.UnSettleTransfiniteScore, RewardGoods = goods.Select(ToReceipt).ToList() };
        Inventory snapshot = BsonSerializer.Deserialize<Inventory>(s.inventory.ToBson()); List<Item> changed = rows.GroupBy(x => x.TemplateId).Select(x => s.inventory.Do(x.Key, checked(x.Sum(y => y.Count)))).ToList(); s.inventory.TransfiniteReceipts.Add(receipt);
        string claimKey = $"transfinite-rotate:{state.ActivityId}:{pending.RotationId}";
        if (rows.Count > 0 && WheelchairManualGuideManager.GetUniqueWeeklyEventCause(91).HasValue)
            s.inventory.RewardClaimTimes[claimKey] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        try { s.inventory.Save(); } catch { s.inventory.Items = snapshot.Items; s.inventory.ItemRecycleBatches = snapshot.ItemRecycleBatches; s.inventory.TransfiniteReceipts = snapshot.TransfiniteReceipts; s.inventory.RewardClaimTimes = snapshot.RewardClaimTimes; s.SendResponse(new TransfiniteGetRotateSettleInfoResponse { Code = StageGroupCfgNotFound }, p.Id); return; }
        if (!CommitRotateReceipt(s, state, ToPlayerReceipt(receipt), rows)) { s.SendResponse(new TransfiniteGetRotateSettleInfoResponse { Code = StageGroupCfgNotFound }, p.Id); return; }
        if (changed.Count > 0) s.SendPush(new NotifyItemDataList { ItemDataList = changed });
        WheelchairManualGuideManager.SendUpdate(s);
        s.SendResponse(ToResponse(receipt), p.Id);
    }
    private static bool IsAllowedGroup(TransfiniteState state, int groupId) => state.StageGroupId == groupId || Regions.Value.SingleOrDefault(x => x.RegionId == state.RegionId) is { } region && Islands.Value.Any(x => x.Id == region.IslandId && x.StageGroupId.Contains(groupId));
    internal static bool IsRetryPreFight(Session s, uint stageId) =>
        stageId <= int.MaxValue
        && s.player.Transfinite?.BattleInfo?.LastResult?.LastWinStageId == (int)stageId;
    internal static bool ApplyPreFight(Session s, PreFightRequest.PreFightRequestPreFightData r, out int code)
    {
        if (!IsStage(r.StageId)) { code = 0; return false; }
        TransfiniteState? state = s.player.Transfinite;
        TransfiniteBattleState? battle = state?.BattleInfo;
        bool valid = Authorized(state)
            && s.fight is null
            && battle is not null
            && IsAllowedGroup(state!, battle.StageGroupId)
            && Expected(battle, (int)r.StageId)
            && (battle.LastResult is null || battle.LastResult.LastWinStageId == (int)r.StageId);
        code = valid ? 0 : (Authorized(state) ? StageGroupCfgNotFound : ActivityNotOpen);
        return !valid;
    }
    internal static bool TryCommitPreFight(Session s, uint stageId, PreFightResponse.PreFightResponseFightData fightData, out int code)
    {
        code = 0;
        if (!IsStage(stageId)) return true;
        TransfiniteState? state = s.player.Transfinite;
        TransfiniteBattleState? battle = state?.BattleInfo;
        if (!Authorized(state)
            || s.fight is not null
            || battle is null
            || !IsAllowedGroup(state!, battle.StageGroupId)
            || !Expected(battle, (int)stageId)
            || battle.LastResult is { } pending && pending.LastWinStageId != (int)stageId)
        {
            code = Authorized(state) ? StageGroupCfgNotFound : ActivityNotOpen;
            return false;
        }
        if (battle.LastResult is { } retry)
        {
            battle.LastResult = null;
            try { s.player.Save(); }
            catch { battle.LastResult = retry; code = StageGroupCfgNotFound; return false; }
        }
        ApplyFightData(s, battle, (int)stageId, fightData);
        return true;
    }
    private static void ApplyFightData(Session s, TransfiniteBattleState battle, int stageId, PreFightResponse.PreFightResponseFightData fightData)
    {
        // Zone and stage strengthen events carry EnemyBornMagic 764367/764492 (DEF/RES normalization)
        // and BornMagic 764325 (slot energy carryover via FightData.Records["0".."2"]).
        List<dynamic> mergedEvents = [];
        HashSet<int> seenEvents = [];
        void AddStrengthenEvent(int strengthenId)
        {
            if (Strengthens.Value.TryGetValue(strengthenId, out TransfiniteStrengthenTable? strengthen)
                && strengthen.EventId > 0
                && seenEvents.Add(strengthen.EventId))
            {
                mergedEvents.Add(strengthen.EventId);
            }
        }
        if (Groups.Value.TryGetValue(battle.StageGroupId, out TransfiniteStageGroupTable? group))
            AddStrengthenEvent(group.StrengthenId);
        if (Stages.Value.TryGetValue(stageId, out TransfiniteStageTable? stage) && stage.StrengthenId is not null)
            foreach (int strengthenId in stage.StrengthenId)
                AddStrengthenEvent(strengthenId);
        foreach (dynamic existing in fightData.EventIds)
        {
            int eventId = Convert.ToInt32((object)existing);
            if (eventId > 0 && seenEvents.Add(eventId))
                mergedEvents.Add(existing);
        }
        fightData.EventIds = mergedEvents;

        Dictionary<int, dynamic>? npcMap = fightData.RoleData
            .FirstOrDefault(role => role.Id == s.player.PlayerData.Id)?.NpcData;
        IReadOnlyList<TransfiniteCharacterResultState>? priorResults = battle.Result?.CharacterResultList;
        if (priorResults is null || priorResults.Count == 0)
        {
            fightData.Records = new Dictionary<string, int>();
            if (npcMap is not null)
                foreach (int slot in npcMap.Keys.ToList())
                    npcMap[slot] = WithAttrRateTable(npcMap[slot], new Dictionary<int, int>());
            return;
        }

        Dictionary<long, TransfiniteCharacterResultState> byChar = [];
        foreach (TransfiniteCharacterResultState entry in priorResults)
            byChar[entry.CharacterId] = entry;

        Dictionary<string, int> records = new() { ["0"] = 0, ["1"] = 0, ["2"] = 0 };
        if (npcMap is not null && npcMap.Count > 0)
        {
            foreach (int slot in npcMap.Keys.ToList())
            {
                dynamic npc = npcMap[slot];
                long charId = ExtractCharacterId(npc);
                if (byChar.TryGetValue(charId, out TransfiniteCharacterResultState? prior))
                {
                    if (slot is >= 0 and <= 2)
                        records[slot.ToString(CultureInfo.InvariantCulture)] = Math.Max(0, prior.Energy);
                    int hpRate = Math.Clamp(prior.HpPercent, 0, 100) * 100;
                    npcMap[slot] = WithAttrRateTable(npc, new Dictionary<int, int> { [1] = hpRate });
                }
                else
                {
                    npcMap[slot] = WithAttrRateTable(npc, new Dictionary<int, int> { [1] = 10000 });
                }
            }
        }
        else if (battle.TeamInfo is { CharacterIdList: { } teamIds })
        {
            for (int slot = 0; slot < Math.Min(3, teamIds.Count); slot++)
            {
                if (teamIds[slot] > 0 && byChar.TryGetValue(teamIds[slot], out TransfiniteCharacterResultState? prior))
                    records[slot.ToString(CultureInfo.InvariantCulture)] = Math.Max(0, prior.Energy);
            }
        }
        fightData.Records = records;
    }
    private static long ExtractCharacterId(object npc)
    {
        object? characterObj = npc is IDictionary<string, object?> dict
            ? (dict.TryGetValue("Character", out object? value) ? value : null)
            : npc.GetType().GetProperty("Character")?.GetValue(npc);
        return characterObj is CharacterData character ? character.Id : 0;
    }
    private static Dictionary<string, object?> WithAttrRateTable(object npc, Dictionary<int, int> attrRateTable)
    {
        Dictionary<string, object?> augmented = npc is IDictionary<string, object?> dict
            ? new Dictionary<string, object?>(dict)
            : npc.GetType().GetProperties().ToDictionary(p => p.Name, p => p.GetValue(npc));
        augmented["AttrRateTable"] = attrRateTable;
        return augmented;
    }
    internal static bool TrySettle(Session s, FightSettleResult r, out FightSettleResponse response)
    {
        if (!IsStage(r.StageId)) { response = null!; return false; }
        TransfiniteBattleState? battle = s.player.Transfinite?.BattleInfo;
        if (!Authorized(s.player.Transfinite) || battle is null || battle.LastResult is not null
            || !IsAllowedGroup(s.player.Transfinite!, battle.StageGroupId) || !Expected(battle, (int)r.StageId))
        {
            response = new() { Code = StageGroupCfgNotFound };
            return true;
        }
        if (!r.IsWin || r.IsForceExit)
        {
            response = new()
            {
                Code = 0,
                Settle = new()
                {
                    IsWin = false,
                    StageId = r.StageId,
                    LeftTime = (int)Math.Clamp(r.LeftTime, int.MinValue, int.MaxValue),
                    NpcHpInfo = r.NpcHpInfo,
                    RewardGoodsList = null!,
                    MultiRewardGoodsList = null!,
                    ChallengeCount = 0
                }
            };
            return true;
        }
        battle.LastResult = new() { LastWinStageId = (int)r.StageId, StageSpendTime = SafeTime(r.LeftTime), CharacterResultList = Results(s, r) };
        s.player.Save();
        response = new() { Code = 0, Settle = new() { IsWin = true, StageId = r.StageId, LeftTime = (int)Math.Clamp(r.LeftTime, int.MinValue, int.MaxValue), NpcHpInfo = r.NpcHpInfo, TransfiniteBattleResult = Wire(battle.LastResult) } };
        return true;
    }
    private static int SafeTime(long left) => left == long.MinValue ? int.MaxValue : (int)Math.Min(int.MaxValue, Math.Abs(left));
    private static bool Expected(TransfiniteBattleState b, int stage) => Groups.Value.TryGetValue(b.StageGroupId, out var g) && b.StageProgressIndex >= 0 && b.StageProgressIndex < g.StageId.Count && g.StageId[b.StageProgressIndex] == stage;
    private static bool TryTally(TransfiniteBattleState battle, out int total)
    {
        total = 0;
        if (!Groups.Value.TryGetValue(battle.StageGroupId, out var group)
            || battle.StageProgressIndex < 0 || battle.StageProgressIndex > group.StageId.Count
            || battle.StageInfo.Count > battle.StageProgressIndex)
            return false;
        try
        {
            int first = battle.StageProgressIndex - battle.StageInfo.Count;
            for (int index = 0; index < battle.StageInfo.Count; index++)
            {
                TransfiniteStageState settled = battle.StageInfo[index];
                if (!settled.IsWin || settled.SpendTime < 0 || group.StageId[first + index] != settled.StageId
                    || !Stages.Value.TryGetValue(settled.StageId, out var stage))
                    return false;
                int score = stage.Score ?? 0, extra = stage.ExtraScore ?? 0;
                if (score < 0 || extra < 0 || (extra > 0 && stage.ExtraTimeLimit is not > 0))
                    return false;
                if (extra > 0 && settled.SpendTime < stage.ExtraTimeLimit)
                    score = checked(score + extra);
                if (settled.Score != score)
                    return false;
                total = checked(total + score);
            }
            // The client only offers Reset once a stage past the anchor is won (IsHideBtnReset).
            if (battle.StageInfo.Count > 0) total = checked(total + AnchorSkippedScore(battle));
            return true;
        }
        catch (OverflowException) { total = 0; return false; }
    }
    // A run started at an anchor (TransfiniteStartStageProgress) skips the stages before it, but they still count:
    // the score-reward ladder runs to 1500 (TransfiniteScoreRewardGroup), which a 15-stage group only reaches with
    // them included. Anchors stop at stage 8 and no earlier stage has a time bonus, so only base Score is credited.
    // The skipped stages are the ones before the run's first won stage (StageProgressIndex - StageInfo.Count).
    private static int AnchorSkippedScore(TransfiniteBattleState battle) =>
        Groups.Value.TryGetValue(battle.StageGroupId, out var group)
            ? group.StageId.Take(Math.Clamp(battle.StageProgressIndex - battle.StageInfo.Count, 0, group.StageId.Count))
                .Sum(id => Stages.Value.TryGetValue(id, out var stage) ? stage.Score ?? 0 : 0)
            : 0;
    private static int Score(Session s) => checked((int)Math.Min(int.MaxValue, s.inventory.Items.Where(x => x.Id == TransfiniteScoreItemId).Sum(x => (long)x.Count)));
    private static bool ValidTeam(Session s, TransfiniteTeamInfo t) { if (t.CharacterIdList.Count != 3 || t.CaptainPos < 1 || t.CaptainPos > 3 || t.FirstFightPos < 1 || t.FirstFightPos > 3 || t.EnterCgIndex < 0 || t.SettleCgIndex < 0 || t.SelectedGeneralSkill < 0 || (t.SelectedGeneralSkill > 0 && !GeneralSkills.Value.Contains(t.SelectedGeneralSkill)) || t.CharacterIdList[t.CaptainPos - 1] <= 0 || t.CharacterIdList[t.FirstFightPos - 1] <= 0) return false; var ids = t.CharacterIdList.Where(x => x > 0).ToList(); return ids.Count is >= 1 and <= 3 && ids.All(id => id <= uint.MaxValue) && ids.Distinct().Count() == ids.Count && ids.All(id => s.character.Characters.Any(c => c.Id == (uint)id)); }
    private static List<TransfiniteCharacterResultState> Results(Session s, FightSettleResult r)
    {
        TransfiniteBattleState battle = s.player.Transfinite!.BattleInfo!;
        Dictionary<long, TransfiniteCharacterResultState> previous = battle.Result?.CharacterResultList.ToDictionary(x => x.CharacterId) ?? new();
        return battle.TeamInfo!.CharacterIdList.Where(x => x > 0).Select(id =>
        {
            List<NpcHp> matches = r.NpcHpInfo?.Values.Where(x => x.Type == 1 && x.CharacterId == id).Take(2).ToList() ?? [];
            NpcHp? npc = matches.Count == 1 ? matches[0] : null;
            TransfiniteCharacterResultState fallback = previous.GetValueOrDefault(id) ?? new() { CharacterId = id, HpPercent = 100, Energy = 0 };
            double max = Attribute(npc, 1, "MaxValue"), value = Attribute(npc, 1, "Value");
            int hpPercent = max > 0
                ? (value > 0 ? Math.Clamp((int)Math.Floor(value * 100 / max), 1, 100) : 0)
                : fallback.HpPercent;
            return new TransfiniteCharacterResultState { CharacterId = id, HpPercent = hpPercent, Energy = npc is null ? fallback.Energy : (int)Math.Clamp(Math.Floor(Attribute(npc, 2, "Value")), 0, int.MaxValue) };
        }).ToList();
    }
    private static double Attribute(NpcHp? npc, int index, string member)
    {
        if (npc?.AttrTable is null || !npc.AttrTable.TryGetValue(index, out dynamic? value)) return 0;
        if (value is IDictionary<object, object> objects)
        {
            object? entry = objects.FirstOrDefault(x => string.Equals(Convert.ToString(x.Key), member, StringComparison.Ordinal)).Value;
            return double.TryParse(Convert.ToString(entry, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) ? parsed : 0;
        }
        if (value is IDictionary<string, object> strings && strings.TryGetValue(member, out object? stringRaw))
            return double.TryParse(Convert.ToString(stringRaw, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed2) ? parsed2 : 0;
        return 0;
    }
    private static TransfiniteTeamState ToState(TransfiniteTeamInfo x) => new() { CharacterIdList = x.CharacterIdList.ToList(), CaptainPos = x.CaptainPos, FirstFightPos = x.FirstFightPos, SelectedGeneralSkill = x.SelectedGeneralSkill, EnterCgIndex = x.EnterCgIndex, SettleCgIndex = x.SettleCgIndex };
    private static TransfiniteBattleResult? Wire(TransfiniteBattleResultState? x) => x is null ? null : new() { LastWinStageId = x.LastWinStageId, StageSpendTime = x.StageSpendTime, CharacterResultList = x.CharacterResultList.Select(y => new TransfiniteCharacterResult { CharacterId = y.CharacterId, HpPercent = y.HpPercent, Energy = y.Energy }).ToList() };
    private static TransfiniteBattleInfo ToWire(TransfiniteBattleState x) => new() { StageGroupId = x.StageGroupId, StageProgressIndex = x.StageProgressIndex, StartStageProgress = x.StartStageProgress, TeamInfo = x.TeamInfo is null ? null : new() { CharacterIdList = x.TeamInfo.CharacterIdList.ToList(), CaptainPos = x.TeamInfo.CaptainPos, FirstFightPos = x.TeamInfo.FirstFightPos, SelectedGeneralSkill = x.TeamInfo.SelectedGeneralSkill, EnterCgIndex = x.TeamInfo.EnterCgIndex, SettleCgIndex = x.TeamInfo.SettleCgIndex }, StageInfo = x.StageInfo.Select(y => new TransfiniteStageInfo { StageId = y.StageId, IsWin = y.IsWin, SpendTime = y.SpendTime, Score = y.Score }).ToList(), Result = Wire(x.Result) ?? (x.TeamInfo is null ? null : new()), LastResult = Wire(x.LastResult), HistoryResults = x.HistoryResults.Select(Wire).Where(y => y is not null).Cast<TransfiniteBattleResult>().ToList() };
    private static TransfiniteData ToWire(TransfiniteState x) => new()
    {
        ActivityId = x.ActivityId,
        CircleId = x.CircleId,
        BeginTime = x.BeginTime,
        RegionId = x.RegionId,
        StageGroupIndex = x.StageGroupIndex,
        StageGroupId = x.StageGroupId,
        ScoreRewardGroupId = x.ScoreRewardGroupId,
        LastModifyTime = x.LastModifyTime,
        GotScoreRewardIndex = x.GotScoreRewardIndex.ToList(),
        MaxRotateStageProgressIndex = x.MaxRotateStageProgressIndex,
        BestSpendTime = x.BestSpendTime.OrderBy(y => y.Key).Select(y => new TransfiniteBestSpendTime { StageGroupId = y.Key, BestSpendTime = y.Value }).ToList(),
        BattleInfo = x.BattleInfo is null ? [] : [ToWire(x.BattleInfo)],
        RotateSettleInfo = x.RotateSettleInfo is null ? null : new()
        {
            MaxStageProgressIndex = x.RotateSettleInfo.MaxStageProgressIndex,
            ScoreRewardGroupId = x.RotateSettleInfo.ScoreRewardGroupId,
            SettleTransfiniteScore = x.RotateSettleInfo.SettleTransfiniteScore,
            UnSettleTransfiniteScore = x.RotateSettleInfo.UnSettleTransfiniteScore,
            GotScoreRewardIndex = x.RotateSettleInfo.GotScoreRewardIndex.ToList()
        }
    };
    private static bool TryResolveRotateRewards(TransfiniteRotateSettleState p, TransfiniteScoreRewardGroupTable g, out List<RewardGoodsTable> rows)
    {
        rows = []; if (p.MaxStageProgressIndex < 0 || p.SettleTransfiniteScore < 0 || p.UnSettleTransfiniteScore < 0 || p.GotScoreRewardIndex.Distinct().Count() != p.GotScoreRewardIndex.Count) return false;
        foreach (int i in p.GotScoreRewardIndex) { int index = i - 1; if (index < 0 || index >= g.Score.Count || index >= g.RewardId.Count || p.SettleTransfiniteScore < g.Score[index] || g.RewardId[index] <= 0) return false; List<RewardGoodsTable> r = RewardHandler.GetRewardGoods(g.RewardId[index]); if (r.Count == 0) return false; rows.AddRange(r); }
        return true;
    }
    private static bool CanApplyItems(IReadOnlyList<RewardGoodsTable> rows, Inventory inventory)
    {
        try { foreach (var g in rows.GroupBy(x => x.TemplateId)) { if (g.Any(x => x.Count <= 0 || RewardHandler.GetRewardType(x) != RewardType.Item) || !Items.Value.TryGetValue(g.Key, out ItemTable? item)) return false; List<Item> have = inventory.Items.Where(x => x.Id == g.Key).ToList(); if (have.Count > 1) return false; long now = have.SingleOrDefault()?.Count ?? 0, add = g.Sum(x => (long)x.Count), max = Inventory.GetMaxCount(item); if (now < 0 || add > max - now) return false; } return true; } catch (OverflowException) { return false; }
    }
    private static bool ReceiptMatches(TransfiniteInventoryReceipt r, TransfiniteRotateSettleState p, IReadOnlyList<RewardGoodsTable> rows) => r.RegionId == p.RegionId && r.ScoreRewardGroupId == p.ScoreRewardGroupId && r.MaxStageProgressIndex == p.MaxStageProgressIndex && r.SettleTransfiniteScore == p.SettleTransfiniteScore && r.UnSettleTransfiniteScore == p.UnSettleTransfiniteScore && r.RewardGoods.Count == rows.Count && r.RewardGoods.Zip(rows).All(x => x.First.Id == x.Second.Id && x.First.TemplateId == x.Second.TemplateId && x.First.Count == x.Second.Count && x.First.RewardType == (int)RewardType.Item);
    private static bool CommitRotateReceipt(Session s, TransfiniteState state, TransfiniteRotateSettleReceipt receipt, IReadOnlyList<RewardGoodsTable>? goods = null)
    {
        var pending = state.RotateSettleInfo;
        var old = state.LastRotateReceipt;
        var guideReceipts = s.player.WheelchairManualGuideRewardReceipts;
        long time = state.LastModifyTime;
        state.LastRotateReceipt = receipt;
        state.RotateSettleInfo = null;
        state.LastModifyTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        try
        {
            string claimKey = $"transfinite-rotate:{state.ActivityId}:{receipt.RotationId}";
            if (goods is { Count: > 0 }
                && WheelchairManualGuideManager.GetUniqueWeeklyEventCause(91) is int eventCause
                && s.inventory.RewardClaimTimes.TryGetValue(claimKey, out long grantedAt))
                WheelchairManualGuideManager.RecordReward(s, claimKey, eventCause, goods, DateTimeOffset.FromUnixTimeSeconds(grantedAt));
            s.player.Save();
            return true;
        }
        catch
        {
            state.RotateSettleInfo = pending;
            state.LastRotateReceipt = old;
            state.LastModifyTime = time;
            s.player.WheelchairManualGuideRewardReceipts = guideReceipts;
            return false;
        }
    }
    private static TransfiniteRotateSettleReceipt ToPlayerReceipt(TransfiniteInventoryReceipt x) => new() { RotationId = x.RotationId, MaxStageProgressIndex = x.MaxStageProgressIndex, SettleTransfiniteScore = x.SettleTransfiniteScore, UnSettleTransfiniteScore = x.UnSettleTransfiniteScore, RewardGoods = x.RewardGoods.ToList() };
    private static TransfiniteGetRotateSettleInfoResponse ToResponse(TransfiniteRotateSettleReceipt x) => new() { MaxStageProgressIndex = x.MaxStageProgressIndex, SettleTransfiniteScore = x.SettleTransfiniteScore, UnSettleTransfiniteScore = x.UnSettleTransfiniteScore, RewardGoodsList = x.RewardGoods.Select(ToWireReward).ToList() };
    private static TransfiniteGetRotateSettleInfoResponse ToResponse(TransfiniteInventoryReceipt x) => ToResponse(ToPlayerReceipt(x));
    private static void SendReceiptPush(Session s, TransfiniteInventoryReceipt r) { HashSet<int> ids = r.RewardGoods.Select(x => x.TemplateId).ToHashSet(); List<Item> items = s.inventory.Items.Where(x => ids.Contains(x.Id)).ToList(); if (items.Count > 0) s.SendPush(new NotifyItemDataList { ItemDataList = items }); }
    private static TransfiniteRewardReceipt ToReceipt(RewardGoods x) => new() { RewardType = x.RewardType, TemplateId = x.TemplateId, Count = x.Count, Level = x.Level, Quality = x.Quality, Grade = x.Grade, Breakthrough = x.Breakthrough, ConvertFrom = x.ConvertFrom, ShowQuality = x.ShowQuality, Id = x.Id, IsGift = x.IsGift, RewardMulti = x.RewardMulti };
    private static RewardGoods ToWireReward(TransfiniteRewardReceipt x) => new() { RewardType = x.RewardType, TemplateId = x.TemplateId, Count = x.Count, Level = x.Level, Quality = x.Quality, Grade = x.Grade, Breakthrough = x.Breakthrough, ConvertFrom = x.ConvertFrom, ShowQuality = x.ShowQuality, Id = x.Id, IsGift = x.IsGift, RewardMulti = x.RewardMulti };
}
