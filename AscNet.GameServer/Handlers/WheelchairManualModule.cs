using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Game;
using AscNet.Table.V2.client.wheelchairmanual;
using AscNet.Table.V2.share.reward;
using AscNet.Table.V2.share.fuben;
using AscNet.Table.V2.share.wheelchairmanual;
using MessagePack;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;

namespace AscNet.GameServer.Handlers;

[MessagePackObject(true)]
public sealed class WheelchairManualPurchaseRequest
{
    public int? ManualId { get; set; }
}

[MessagePackObject(true)]
public sealed class WheelchairManualPurchaseResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class WheelchairManualGetPlanRewardResponse
{
    public int Code { get; set; }
    public List<RewardGoods> RewardList { get; set; } = [];
}

[MessagePackObject(true)]
public sealed class WheelchairManualGetManualRewardRequest
{
    public int? ManualId { get; set; }
}

[MessagePackObject(true)]
public sealed class WheelchairManualGetManualRewardResponse
{
    public int Code { get; set; }
    public List<RewardGoods> RewardList { get; set; } = [];
    public Dictionary<int, List<RewardGoods>> PastRewardList { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class WheelchairManualClickBluePointRequest
{
    public int? Type { get; set; }
}

[MessagePackObject(true)]
public sealed class WheelchairManualClickBluePointResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class WheelchairManualClickRedPointRequest
{
    public long? Id { get; set; }
}

[MessagePackObject(true)]
public sealed class WheelchairManualClickRedPointResponse
{
    public int Code { get; set; }
}

internal static class WheelchairManualModule
{
    private static readonly Lazy<int> ExperienceItem = new(() => int.Parse(
        TableReaderV2.Parse<WheelchairManualClientConfigTable>()
            .Single(row => row.Key == "WheelchairManualBpExp").Values[0],
        System.Globalization.CultureInfo.InvariantCulture));

    public static int ExperienceItemId => ExperienceItem.Value;

    private static WheelchairManualState State(Session session, int activityId) =>
        session.player.WheelchairManualStates.GetValueOrDefault(activityId) ?? new();

    private static string LevelReceipt(Session session, int activityId, int level) =>
        $"wheelchair-level:{session.player.PlayerData.Id}:{activityId}:{level}";

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, List<WheelchairManualBattlePassLevelTable>> CachedLevelsByActivityId = new();

    private static List<WheelchairManualBattlePassLevelTable> Levels(WheelchairManualActivityTable activity) =>
        CachedLevelsByActivityId.GetOrAdd(activity.Id, _ =>
            TableReaderV2.Parse<WheelchairManualBattlePassLevelTable>()
                .Where(row => row.Id >= activity.BpLevelConfig[0] && row.Id <= activity.BpLevelConfig[1])
                .OrderBy(row => row.Id).ToList());

    private static int LevelIndex(Session session, WheelchairManualActivityTable activity,
        IReadOnlyList<WheelchairManualBattlePassLevelTable> levels)
    {
        int index = 0;
        while (index + 1 < levels.Count && (Convert.ToInt32(levels[index].NeedExp) == 0
            || session.inventory.AppliedRewardClaims.Contains(
                LevelReceipt(session, activity.Id, Convert.ToInt32(levels[index + 1].Level)))))
            index++;
        return index;
    }

    // The client renders inventory EXP / the current level's NeedExp, not total earned EXP.
    // Each promotion debits that remainder and records its level in the SAME inventory document.
    // A player save failing after the inventory save therefore cannot consume EXP twice on relog.
    public static bool RefreshProgress(Session session)
    {
        if (Activity(out WheelchairManualActivityTable? activity) != 0 || activity is null)
            return false;
        List<WheelchairManualBattlePassLevelTable> levels = Levels(activity);
        int index = LevelIndex(session, activity, levels);
        long experience = session.inventory.Items.FirstOrDefault(item => item.Id == ExperienceItemId)?.Count ?? 0;
        List<RewardGrant> grants = [];
        while (index + 1 < levels.Count)
        {
            int needed = Convert.ToInt32(levels[index].NeedExp);
            if (needed <= 0 || experience < needed)
                break;
            experience -= needed;
            index++;
            grants.Add(new RewardGrant(LevelReceipt(session, activity.Id, Convert.ToInt32(levels[index].Level)),
                [], new Dictionary<int, int> { [ExperienceItemId] = needed }));
        }
        if (grants.Count == 0)
            return false;
        RewardHandler.ApplyRewardsOnceAndPersist(grants, session);
        return true;
    }
    public static bool IsActive(DateTimeOffset now) => Activity(out _, now) == 0;


    private static List<int> ReadIntList(object? raw)
    {
        if (raw is null)
            return [];
        if (raw is int single)
            return [single];
        if (raw is IEnumerable<int> list)
            return list.ToList();
        return [];
    }

    private static List<int> SeniorManualIds(WheelchairManualActivityTable activity)
    {
        List<int> ids = [];
        if (activity.SeniorBattlePassManualId > 0)
            ids.Add(activity.SeniorBattlePassManualId);
        foreach (int id in ReadIntList(activity.SeniorBattlePassManualIds))
        {
            if (id > 0 && !ids.Contains(id))
                ids.Add(id);
        }
        return ids;
    }

    private static bool IsManualUnlocked(WheelchairManualActivityTable activity, WheelchairManualState state, int manualId)
    {
        if (manualId <= 0)
            return false;
        if (manualId == activity.CommonBattlePassManualId)
            return true;
        if (manualId == activity.SeniorBattlePassManualId)
            return state.IsSeniorManualUnlock;
        return state.UnlockSeniorManualIds.Contains(manualId);
    }

    private static bool IsRewardTimeOpen(int timeId, DateTimeOffset now) =>
        timeId <= 0 || ActivityScheduleService.IsOpen(timeId, now);

    public static NotifyWheelchairManualActivity BuildPayload(Session session, DateTimeOffset now)
    {
        if (Activity(out WheelchairManualActivityTable? activity, now) != 0 || activity is null)
            return new();
        WheelchairManualState state = State(session, activity.Id);
        List<int> claimedPlans = session.player.WheelchairManualClaimedPlanIds.GetValueOrDefault(activity.Id) ?? [];
        List<WheelchairManualBattlePassLevelTable> levels = Levels(activity);
        NotifyWheelchairManualActivity payload = new()
        {
            ActivityId = activity.Id,
            PlanId = activity.PlanIds.FirstOrDefault(id => !claimedPlans.Contains(id), activity.PlanIds.Last()),
            GetRewardPlanIds = claimedPlans.ToList(),
            BpLevel = Convert.ToInt32(levels[LevelIndex(session, activity, levels)].Level),
            IsSeniorManualUnlock = state.IsSeniorManualUnlock,
            UnlockSeniorManualIds = state.UnlockSeniorManualIds.ToList(),
            GetRewardManualRewardIds = state.ClaimedRewardIds.ToList(),
            GetAdditionRewardInfos = state.ClaimedPlanAdditionRewardIds.ToDictionary(kv => kv.Key, kv => kv.Value.ToList()),
            ReissueExtRewardPlanIds = state.ReissueExtRewardPlanIds.ToList(),
            GetManualAdditionRewardIds = state.ClaimedManualAdditionRewardIds.ToDictionary(kv => kv.Key, kv => kv.Value.ToList()),
            FinishStageIds = activity.TeachCommonStageIds.Prepend(activity.TeachConnectivityStageId)
                .Where(id => session.stage is not null
                    && session.stage.Stages.TryGetValue(id, out StageDatum? data) && data.Passed).ToList(),
            BluePointSet = EligibleBluePointTypes(session).Distinct()
                .Where(id => !state.AcknowledgedBluePoints.Contains(id)).ToList(),
            RedPointSet = EligibleRedPointIds(session, activity, now)
                .Where(id => !state.AcknowledgedRedPoints.Contains(id)).Distinct().ToList(),
            CurrentGuildBossEndTime = AccountModule.GetCurrentGuildBossEndTime(now)
        };
        WheelchairManualGuideManager.PopulatePayload(session, now, payload);
        return payload;
    }

    private static int Activity(out WheelchairManualActivityTable? activity, DateTimeOffset? clock = null)
    {
        activity = TableReaderV2.Parse<WheelchairManualActivityTable>().SingleOrDefault();
        if (activity is null)
            return 20236004;
        // EN GetIsOpen uses the current ActivityId and optional CountDown, not TimeId.
        // The current authoritative manual has no countdown; an absent shared schedule is not closure.
        if (!ActivityScheduleService.TryGet(activity.TimeId, out ActivityScheduleEntry schedule))
            return 0;
        long now = (clock ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        if (schedule.StartTime != 0 && now < schedule.StartTime)
            return 20236001;
        return schedule.EndTime != 0 && now >= schedule.EndTime ? 20236002 : 0;
    }

    private static T? Request<T>(Packet.Request packet) where T : class
    {
        try { return packet.Deserialize<T>(); }
        catch (MessagePackSerializationException) { return null; }
    }

    private static void SaveState(Session session, int activityId, Action<WheelchairManualState> change)
    {
        WheelchairManualState? old = session.player.WheelchairManualStates.GetValueOrDefault(activityId);
        WheelchairManualState staged = old is null ? new() : BsonSerializer.Deserialize<WheelchairManualState>(old.ToBson());
        change(staged);
        session.player.WheelchairManualStates[activityId] = staged;
        try { session.player.SaveChecked(); }
        catch
        {
            if (old is null)
                session.player.WheelchairManualStates.Remove(activityId);
            else
                session.player.WheelchairManualStates[activityId] = old;
            throw;
        }
    }

    [RequestPacketHandler("WheelchairManualPurchaseRequest")]
    public static void WheelchairManualPurchaseRequestHandler(Session session, Packet.Request packet)
    {
        WheelchairManualPurchaseResponse response = new();
        response.Code = Activity(out WheelchairManualActivityTable? activity);
        if (response.Code == 0)
        {
            WheelchairManualPurchaseRequest? request = Request<WheelchairManualPurchaseRequest>(packet);
            if (request?.ManualId is not int manualId || !SeniorManualIds(activity!).Contains(manualId))
                response.Code = 20236013;
            else if (IsManualUnlocked(activity!, State(session, activity!.Id), manualId))
                response.Code = 20236011;
            else
            {
                WheelchairManualBattlePassManualTable? manual = TableReaderV2.Parse<WheelchairManualBattlePassManualTable>()
                    .SingleOrDefault(row => row.Id == manualId);
                if (manual is null)
                    response.Code = 20236006;
                else
                {
                    int itemId = Convert.ToInt32(manual.ConsumeItemId);
                    int cost = Convert.ToInt32(manual.ConsumeItemCount);
                    string receipt = $"wheelchair-purchase:{session.player.PlayerData.Id}:{activity.Id}:{manual.Id}";
                    if (!Inventory.IsValidClientItemId(itemId) || cost <= 0)
                        response.Code = 20236014;
                    else if (!session.inventory.AppliedRewardClaims.Contains(receipt)
                        && (session.inventory.Items.FirstOrDefault(item => item.Id == itemId)?.Count ?? 0) < cost)
                        response.Code = 20012004;
                    else
                    {
                        RewardApplicationResult application = RewardHandler.ApplyRewardsOnceAndPersist(
                            [new RewardGrant(receipt, [], new Dictionary<int, int> { [itemId] = cost })], session);
                        SaveState(session, activity.Id, state =>
                        {
                            if (manual.Id == activity.SeniorBattlePassManualId)
                                state.IsSeniorManualUnlock = true;
                            else if (!state.UnlockSeniorManualIds.Contains(manual.Id))
                                state.UnlockSeniorManualIds.Add(manual.Id);
                        });
                        application.SendPushes(session);
                        session.SendPush(BuildPayload(session, DateTimeOffset.UtcNow));
                    }
                }
            }
        }
        session.SendResponse(response, packet.Id);
    }

    [RequestPacketHandler("WheelchairManualGetPlanRewardRequest")]
    public static void WheelchairManualGetPlanRewardRequestHandler(Session session, Packet.Request packet)
    {
        WheelchairManualGetPlanRewardResponse response = new();
        response.Code = Activity(out WheelchairManualActivityTable? activity);
        if (response.Code != 0)
        {
            session.SendResponse(response, packet.Id);
            return;
        }
        DateTimeOffset now = DateTimeOffset.UtcNow;
        List<int>? claimedPlans = session.player.WheelchairManualClaimedPlanIds.GetValueOrDefault(activity!.Id);
        WheelchairManualState state = State(session, activity.Id);
        Dictionary<int, WheelchairManualBattlePassPlanTable> plansById = TableReaderV2.Parse<WheelchairManualBattlePassPlanTable>()
            .ToDictionary(row => row.Id);

        List<RewardGrant> grants = [];
        List<int> newlyClaimedPlanIds = [];
        List<(int PlanId, int RewardId)> newlyClaimedAdditionRewards = [];
        List<int> newlyClaimedExtPlanIds = [];
        bool anyPlanMissingConfig = false;
        bool anyPlanAlreadyFullyClaimed = false;
        bool anyPlanFinished = false;

        foreach (int planId in activity.PlanIds)
        {
            if (!plansById.TryGetValue(planId, out WheelchairManualBattlePassPlanTable? plan))
            {
                anyPlanMissingConfig = true;
                continue;
            }
            if (plan.TaskIds.Count == 0 || !plan.TaskIds.All(session.player.MissionProgress.ClaimedTaskIds.Contains))
                continue;

            anyPlanFinished = true;
            bool claimedNormal = claimedPlans?.Contains(plan.Id) == true;
            bool planHadEligible = false;

            if (plan.RewardId > 0 && IsRewardTimeOpen(plan.RewardTimeId, now) && !claimedNormal)
            {
                List<RewardGoodsTable> goods = RewardHandler.GetRewardGoods(plan.RewardId);
                if (goods.Count == 0)
                {
                    response.Code = 20236007;
                    session.SendResponse(response, packet.Id);
                    return;
                }
                grants.Add(new RewardGrant($"wheelchair-plan:{session.player.PlayerData.Id}:{activity.Id}:{plan.Id}", goods));
                newlyClaimedPlanIds.Add(plan.Id);
                planHadEligible = true;
            }

            List<int> claimedAdditions = state.ClaimedPlanAdditionRewardIds.GetValueOrDefault(plan.Id) ?? [];
            List<int> planAddIds = ReadIntList(plan.AdditionRewardIds);
            List<int> planAddTimeIds = ReadIntList(plan.AdditionRewardTimeIds);
            for (int index = 0; index < planAddIds.Count; index++)
            {
                int addRewardId = planAddIds[index];
                int addTimeId = index < planAddTimeIds.Count ? planAddTimeIds[index] : 0;
                if (addRewardId <= 0 || !IsRewardTimeOpen(addTimeId, now) || claimedAdditions.Contains(addRewardId))
                    continue;
                List<RewardGoodsTable> addGoods = RewardHandler.GetRewardGoods(addRewardId);
                if (addGoods.Count == 0)
                {
                    response.Code = 20236007;
                    session.SendResponse(response, packet.Id);
                    return;
                }
                grants.Add(new RewardGrant(
                    $"wheelchair-plan-add:{session.player.PlayerData.Id}:{activity.Id}:{plan.Id}:{addRewardId}",
                    addGoods));
                newlyClaimedAdditionRewards.Add((plan.Id, addRewardId));
                planHadEligible = true;
            }

            if (plan.ExtRewardId > 0 && !state.ReissueExtRewardPlanIds.Contains(plan.Id))
            {
                List<RewardGoodsTable> extGoods = RewardHandler.GetRewardGoods(plan.ExtRewardId);
                if (extGoods.Count == 0)
                {
                    response.Code = 20236007;
                    session.SendResponse(response, packet.Id);
                    return;
                }
                grants.Add(new RewardGrant(
                    $"wheelchair-plan-ext:{session.player.PlayerData.Id}:{activity.Id}:{plan.Id}",
                    extGoods));
                newlyClaimedExtPlanIds.Add(plan.Id);
                planHadEligible = true;
            }

            if (!planHadEligible && claimedNormal)
                anyPlanAlreadyFullyClaimed = true;
        }

        if (grants.Count == 0)
        {
            if (!anyPlanFinished)
                response.Code = anyPlanMissingConfig ? 20236005 : 20236010;
            else
                response.Code = anyPlanAlreadyFullyClaimed ? 20236009 : 20236010;
        }
        else
        {
            RewardApplicationResult application = RewardHandler.ApplyRewardsOnceAndPersist(grants, session);
            List<int>? oldClaimedPlans = claimedPlans;
            WheelchairManualState? oldState = session.player.WheelchairManualStates.GetValueOrDefault(activity.Id);
            WheelchairManualState staged = oldState is null
                ? new()
                : BsonSerializer.Deserialize<WheelchairManualState>(oldState.ToBson());

            if (newlyClaimedPlanIds.Count > 0)
                session.player.WheelchairManualClaimedPlanIds[activity.Id] = [.. oldClaimedPlans ?? [], .. newlyClaimedPlanIds];
            foreach ((int planId, int addRewardId) in newlyClaimedAdditionRewards)
            {
                if (!staged.ClaimedPlanAdditionRewardIds.TryGetValue(planId, out List<int>? list))
                {
                    list = [];
                    staged.ClaimedPlanAdditionRewardIds[planId] = list;
                }
                if (!list.Contains(addRewardId))
                    list.Add(addRewardId);
            }
            foreach (int extPlanId in newlyClaimedExtPlanIds)
            {
                if (!staged.ReissueExtRewardPlanIds.Contains(extPlanId))
                    staged.ReissueExtRewardPlanIds.Add(extPlanId);
            }
            bool stateMutated = newlyClaimedAdditionRewards.Count > 0 || newlyClaimedExtPlanIds.Count > 0;
            if (stateMutated)
                session.player.WheelchairManualStates[activity.Id] = staged;

            try { session.player.SaveChecked(); }
            catch
            {
                if (newlyClaimedPlanIds.Count > 0)
                {
                    if (oldClaimedPlans is null)
                        session.player.WheelchairManualClaimedPlanIds.Remove(activity.Id);
                    else
                        session.player.WheelchairManualClaimedPlanIds[activity.Id] = oldClaimedPlans;
                }
                if (stateMutated)
                {
                    if (oldState is null)
                        session.player.WheelchairManualStates.Remove(activity.Id);
                    else
                        session.player.WheelchairManualStates[activity.Id] = oldState;
                }
                throw;
            }
            application.SendPushes(session);
            session.SendPush(BuildPayload(session, now));
            response.RewardList = application.RewardGoods;
        }
        session.SendResponse(response, packet.Id);
    }

    [RequestPacketHandler("WheelchairManualGetManualRewardRequest")]
    public static void WheelchairManualGetManualRewardRequestHandler(Session session, Packet.Request packet)
    {
        WheelchairManualGetManualRewardResponse response = new();
        response.Code = Activity(out WheelchairManualActivityTable? activity);
        if (response.Code != 0)
        {
            session.SendResponse(response, packet.Id);
            return;
        }
        WheelchairManualGetManualRewardRequest? request = Request<WheelchairManualGetManualRewardRequest>(packet);
        WheelchairManualState state = State(session, activity!.Id);
        List<int> seniorIds = SeniorManualIds(activity);
        if (request?.ManualId is not int manualId || (manualId != 0
            && manualId != activity.CommonBattlePassManualId && !seniorIds.Contains(manualId)))
            response.Code = 20236006;
        else if (manualId != 0 && !IsManualUnlocked(activity, state, manualId))
            response.Code = 20236012;
        else
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            RefreshProgress(session);
            int level = BuildPayload(session, now).BpLevel;
            // Even a single grid click sends its MANUAL id; the client does not send a reward id.
            // ManualId=0 selects all unlocked tiers, otherwise claim every eligible reward in that tier.
            List<WheelchairManualBattlePassManualTable> manuals = TableReaderV2.Parse<WheelchairManualBattlePassManualTable>()
                .Where(row => IsManualUnlocked(activity, state, row.Id)
                    && (row.Id == activity.CommonBattlePassManualId || seniorIds.Contains(row.Id))
                    && (manualId == 0 || row.Id == manualId))
                .OrderBy(row => row.Id).ToList();

            List<WheelchairManualBattlePassRewardTable> allRewardRows = TableReaderV2.Parse<WheelchairManualBattlePassRewardTable>();
            List<(WheelchairManualBattlePassManualTable Manual, int RewardConfigId, int? AdditionRewardId, RewardGrant Grant)> planned = [];

            foreach (WheelchairManualBattlePassManualTable manual in manuals)
            {
                foreach (WheelchairManualBattlePassRewardTable row in allRewardRows
                    .Where(r => r.Id >= manual.BpRewardConfig[0] && r.Id <= manual.BpRewardConfig[1] && r.Level <= level)
                    .OrderBy(r => r.Id))
                {
                    if (row.RewardId > 0 && IsRewardTimeOpen(row.RewardTimeId, now) && !state.ClaimedRewardIds.Contains(row.Id))
                    {
                        List<RewardGoodsTable> normalGoods = RewardHandler.GetRewardGoods(row.RewardId);
                        if (normalGoods.Count == 0)
                        {
                            response.Code = 20236007;
                            session.SendResponse(response, packet.Id);
                            return;
                        }
                        planned.Add((manual, row.Id, null, new RewardGrant(
                            $"wheelchair-reward:{session.player.PlayerData.Id}:{activity.Id}:{row.Id}",
                            normalGoods)));
                    }

                    List<int> claimedAdditions = state.ClaimedManualAdditionRewardIds.GetValueOrDefault(row.Id) ?? [];
                    List<int> rowAddIds = ReadIntList(row.AdditionRewardIds);
                    List<int> rowAddTimeIds = ReadIntList(row.AdditionRewardTimeIds);
                    for (int index = 0; index < rowAddIds.Count; index++)
                    {
                        int addRewardId = rowAddIds[index];
                        int addTimeId = index < rowAddTimeIds.Count ? rowAddTimeIds[index] : 0;
                        if (addRewardId <= 0 || !IsRewardTimeOpen(addTimeId, now) || claimedAdditions.Contains(addRewardId))
                            continue;
                        List<RewardGoodsTable> addGoods = RewardHandler.GetRewardGoods(addRewardId);
                        if (addGoods.Count == 0)
                        {
                            response.Code = 20236007;
                            session.SendResponse(response, packet.Id);
                            return;
                        }
                        planned.Add((manual, row.Id, addRewardId, new RewardGrant(
                            $"wheelchair-reward-add:{session.player.PlayerData.Id}:{activity.Id}:{row.Id}:{addRewardId}",
                            addGoods)));
                    }
                }
            }

            if (manuals.Count == 0)
                response.Code = 20236006;
            else if (planned.Count == 0)
                response.Code = 20236015;
            else
            {
                RewardApplicationResult application = RewardHandler.ApplyRewardsOnceAndPersist(
                    planned.Select(entry => entry.Grant).ToList(), session);

                SaveState(session, activity.Id, updated =>
                {
                    foreach (var entry in planned)
                    {
                        if (entry.AdditionRewardId is int addRewardId)
                        {
                            if (!updated.ClaimedManualAdditionRewardIds.TryGetValue(entry.RewardConfigId, out List<int>? list))
                            {
                                list = [];
                                updated.ClaimedManualAdditionRewardIds[entry.RewardConfigId] = list;
                            }
                            if (!list.Contains(addRewardId))
                                list.Add(addRewardId);
                        }
                        else if (!updated.ClaimedRewardIds.Contains(entry.RewardConfigId))
                        {
                            updated.ClaimedRewardIds.Add(entry.RewardConfigId);
                        }
                    }
                });

                application.SendPushes(session);
                session.SendPush(BuildPayload(session, now));

                int offset = 0;
                foreach (var entry in planned)
                {
                    int sliceCount = entry.Grant.Goods.Count;
                    List<RewardGoods> slice = application.RewardGoods.Skip(offset).Take(sliceCount).ToList();
                    offset += sliceCount;

                    if (entry.Manual.IsPastBp == 1)
                    {
                        if (!response.PastRewardList.TryGetValue(entry.Manual.Id, out List<RewardGoods>? pastList))
                        {
                            pastList = [];
                            response.PastRewardList[entry.Manual.Id] = pastList;
                        }
                        pastList.AddRange(slice);
                    }
                    else
                    {
                        response.RewardList.AddRange(slice);
                    }
                }
            }
        }
        session.SendResponse(response, packet.Id);
    }

    [RequestPacketHandler("WheelchairManualClickBluePointRequest")]
    public static void WheelchairManualClickBluePointRequestHandler(Session session, Packet.Request packet)
    {
        WheelchairManualClickBluePointResponse response = new();
        response.Code = Activity(out WheelchairManualActivityTable? activity);
        if (response.Code == 0)
        {
            WheelchairManualClickBluePointRequest? request = Request<WheelchairManualClickBluePointRequest>(packet);
            if (request?.Type is not int type || !EligibleBluePointTypes(session).Contains(type))
                response.Code = 20236018;
            else
            {
                if (!State(session, activity!.Id).AcknowledgedBluePoints.Contains(type))
                    SaveState(session, activity.Id, state => state.AcknowledgedBluePoints.Add(type));
                session.SendPush(BuildPayload(session, DateTimeOffset.UtcNow));
            }
        }
        session.SendResponse(response, packet.Id);
    }

    [RequestPacketHandler("WheelchairManualClickRedPointRequest")]
    public static void WheelchairManualClickRedPointRequestHandler(Session session, Packet.Request packet)
    {
        WheelchairManualClickRedPointResponse response = new();
        response.Code = Activity(out WheelchairManualActivityTable? activity);
        if (response.Code == 0)
        {
            WheelchairManualClickRedPointRequest? request = Request<WheelchairManualClickRedPointRequest>(packet);
            if (request?.Id is not long id || !EligibleRedPointIds(session, activity!, DateTimeOffset.UtcNow).Contains(id))
                response.Code = 20236018;
            else
            {
                if (!State(session, activity!.Id).AcknowledgedRedPoints.Contains(id))
                    SaveState(session, activity.Id, state => state.AcknowledgedRedPoints.Add(id));
                session.SendPush(BuildPayload(session, DateTimeOffset.UtcNow));
            }
        }
        session.SendResponse(response, packet.Id);
    }

    private static IEnumerable<int> EligibleBluePointTypes(Session session) =>
        TableReaderV2.Parse<WheelchairManualTabsTable>()
            .Where(tab => tab.Condition is not > 0
                || PayModule.AreConditionsSatisfied(session, [tab.Condition.Value]))
            .Select(tab => tab.Type);

    private static bool IsTeachingStageUnlocked(Session session, int stageId)
    {
        StageTable? stage = TableReaderV2.GetOrBuildIndex<StageTable, int>("StageId", static row => row.StageId).GetValueOrDefault(stageId);
        if (stage is null || session.player.PlayerData.Level < Convert.ToInt32(stage.RequireLevel))
            return false;
        List<int> preStages = stage.PreStageId;
        for (int i = 0; i < preStages.Count; i++)
        {
            int preId = preStages[i];
            if (preId > 0 && (session.stage is null || !session.stage.Stages.TryGetValue(preId, out StageDatum? data) || !data.Passed))
                return false;
        }
        return true;
    }

    private static IEnumerable<long> EligibleRedPointIds(Session session,
        WheelchairManualActivityTable activity, DateTimeOffset now)
    {
        // XEnumConst.WheelchairManual.TabType; client packs the type into the upper 32 bits.
        foreach (int id in activity.ShowPackageIds.Where(id => PayModule.IsPurchaseUnlocked(session, id)))
            yield return ((long)5 << 32) | (uint)id;
        foreach (int id in activity.TeachCommonStageIds.Prepend(activity.TeachConnectivityStageId)
                     .Where(id => IsTeachingStageUnlocked(session, id)))
            yield return ((long)6 << 32) | (uint)id;
        foreach (long id in WheelchairManualGuideManager.GetEligibleRedPointIds(session, now))
            yield return id;
    }
}
