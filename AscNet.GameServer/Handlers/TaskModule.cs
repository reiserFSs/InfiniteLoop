using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Game;
using AscNet.Table.V2.share.task;
using AscNet.Table.V2.share.dormitory;
using AscNet.Table.V2.share.dormitory.furniture;
using AscNet.Table.V2.share.fuben.transfinite;
using AscNet.Table.V2.share.reward;
using AscNet.Table.V2.share.passport;
using AscNet.Table.V2.share.equip;
using MessagePack;
using LoginTask = AscNet.Common.MsgPack.NotifyTaskData.NotifyTaskDataTaskData.NotifyTaskDataTaskDataTask;
using LoginTaskSchedule = AscNet.Common.MsgPack.NotifyTaskData.NotifyTaskDataTaskData.NotifyTaskDataTaskDataTask.NotifyTaskDataTaskDataTaskSchedule;
using SyncTask = AscNet.Common.MsgPack.NotifyTask.NotifyTaskTasks.NotifyTaskTasksTask;
using SyncTaskSchedule = AscNet.Common.MsgPack.NotifyTask.NotifyTaskTasks.NotifyTaskTasksTask.NotifyTaskTasksTaskSchedule;
using LifeTreeTask = AscNet.Table.V2.share.task.TaskTable;
using LifeTreeTaskCondition = AscNet.Table.V2.share.task.ConditionTable;
using AscNet.Table.V2.share.guild.boss;
using AscNet.Table.V2.share.fuben.mainline;
using AscNet.Table.V2.share.fuben.extrachapter;
using AscNet.Table.V2.share.fuben.shortstory;
using AscNet.Table.V2.share.fuben;
using AscNet.Table.V2.share.equip.equipguide;
using AscNet.Table.V2.share.miniactivity.accumulateexpend;

namespace AscNet.GameServer.Handlers
{

    #region MsgPackScheme
#pragma warning disable CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider declaring as nullable.
    [MessagePackObject(true)]
    public class GetCourseRewardRequest
    {
        public int StageId;
    }
    
    [MessagePackObject(true)]
    public class GetCourseRewardResponse
    {
        public int Code;
        public List<RewardGoods> RewardGoodsList { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class GetNewPlayerRewardResponse
    {
        public int Code { get; set; }
        public List<RewardGoods> RewardGoodsList { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class GetNewbieRewardResponse
    {
        public int Code { get; set; }
        public List<RewardGoods> RewardGoodsList { get; set; } = new();
        public List<int> NewbieRecvProgress { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class GetNewbieHonorRewardResponse
    {
        public int Code { get; set; }
        public List<RewardGoods> RewardGoodsList { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class GetActivenessRewardRequest
    {
        public int StageIndex { get; set; }
        public int RewardId { get; set; }
        public int RewardType { get; set; }
    }

    [MessagePackObject(true)]
    public class GetActivenessRewardResponse
    {
        public int Code { get; set; }
        public List<RewardGoods> RewardGoodsList { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class FinishTaskRequest
    {
        public int TaskId { get; set; }
    }

    [MessagePackObject(true)]
    public class FinishTaskResponse : GuildResponse
    {
        public List<RewardGoods> RewardGoodsList { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class FinishMultiTaskRequest
    {
        public List<int> TaskIds { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class FinishMultiTaskResponse
    {
        public int Code { get; set; }
        public List<RewardGoods> RewardGoodsList { get; set; } = new();
        public List<int> SuccessTaskIds { get; set; } = new();
        public List<int> NotDealTaskIds { get; set; } = new();
    }
#pragma warning restore CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider declaring as nullable.
    #endregion

    internal static partial class TaskModule
    {
        private const string CurrentTaskTimeFormat = "yyyy/M/d H:mm";
        private const int WarZoneTaskType = 10;
        private const int DormNormalTaskType = 12;
        private const int DormDailyTaskType = 13;
        private const int AffectionStoryTaskType = 94;
        internal const int DormEventCompletionConditionType = 29005;
        private static readonly HashSet<int> SnapshotConditionTypes =
            [10101, 10102, 10117, 10202, 11201, 12201, 12208, 12209, 12211, 13101, 13102, 13104, 13105, 13106, 13107, 13213, 13214, 15101, 15201, 15207, 15220, 15225, 15226, 15227, 19002, 35002, 76100, 76101, 76102, 76103, 89001];
        private static readonly HashSet<int> StageSnapshotConditionTypes =
            [15101, 15201, 15207, 15220, 15225, 15226, 15227, 25001];
        private static readonly HashSet<int> StageClearConditionTypes =
            [15101, 15201, 15202, 15217, 15220, 15221, 15222, 15225, 15227];

        private static IReadOnlyDictionary<int, ConditionTable> ConditionsById =>
            TableReaderV2.GetOrBuildIndex<ConditionTable, int>("Id", static condition => condition.Id);
        private static IReadOnlyDictionary<int, IReadOnlyList<ConditionTable>> ConditionsByType =>
            TableReaderV2.GetOrBuildLookup<ConditionTable, int>("Type", static condition => condition.Type ?? 0);
        private static IReadOnlyDictionary<int, IReadOnlyList<TaskTable>> TasksByType =>
            TableReaderV2.GetOrBuildLookup<TaskTable, int>("Type", static task => task.Type);
        private static IReadOnlyDictionary<int, IReadOnlyList<TaskTable>> TasksByCondition =>
            TableReaderV2.GetOrBuildLookup<TaskTable, int>("Condition", static task => task.Condition);
        private static IReadOnlyDictionary<int, IReadOnlyList<CurrentConditionTable>> CurrentConditionsByType =>
            TableReaderV2.GetOrBuildLookup<CurrentConditionTable, int>("Type", static condition => condition.Type);
        private static IReadOnlyDictionary<int, StoryTaskTable> StoryTasksById =>
            TableReaderV2.GetOrBuildIndex<StoryTaskTable, int>("Id", static row => row.Id);
        private static IReadOnlyDictionary<int, StoryTaskConditionTable> StoryConditionsById =>
            TableReaderV2.GetOrBuildIndex<StoryTaskConditionTable, int>("Id", static row => row.Id);
        private static IReadOnlyDictionary<int, CurrentRewardTable> CurrentRewardsById =>
            TableReaderV2.GetOrBuildIndex<CurrentRewardTable, int>("Id", static row => row.Id);
        private static IReadOnlyDictionary<int, CurrentRewardGoodsTable> CurrentRewardGoodsById =>
            TableReaderV2.GetOrBuildIndex<CurrentRewardGoodsTable, int>("Id", static row => row.Id);
        private static IReadOnlyDictionary<int, CourseTable> CoursesByStageId =>
            TableReaderV2.GetOrBuildIndex<CourseTable, int>("StageId", static row => row.StageId);
        private static IReadOnlyDictionary<int, TransfiniteActivityTable> TransfiniteActivitiesById =>
            TableReaderV2.GetOrBuildIndex<TransfiniteActivityTable, int>("Id", static row => row.Id);
        private static IReadOnlyDictionary<int, TransfiniteRegionTable> TransfiniteRegionsById =>
            TableReaderV2.GetOrBuildIndex<TransfiniteRegionTable, int>("RegionId", static row => row.RegionId);
        private static IReadOnlyDictionary<int, IReadOnlyList<TransfiniteIslandTable>> TransfiniteIslandsById =>
            TableReaderV2.GetOrBuildLookup<TransfiniteIslandTable, int>("Id", static row => row.Id);
        private static IReadOnlyDictionary<int, TransfiniteTaskGroupTable> TransfiniteTaskGroupsById =>
            TableReaderV2.GetOrBuildIndex<TransfiniteTaskGroupTable, int>("Id", static row => row.Id);
        private static readonly Lazy<IReadOnlyDictionary<int, CurrentTaskActivenessTable>> CurrentActivenessByType = new(() =>
            TableReaderV2.GetOrBuildIndex<CurrentTaskActivenessTable, int>("Type", static row => row.Type));
        private static readonly Lazy<IReadOnlySet<int>> WeeklyTaggedTaskIds = new(() =>
            TableReaderV2.Parse<TaskTable>().Where(row => row.Tag == 1).Select(row => row.Id).ToHashSet());
        private static readonly Lazy<IReadOnlySet<int>> ClientDefaultEligibleTaskIds = new(() =>
            TableReaderV2.Parse<TaskTable>().Where(row => row.Type is not (2 or 3 or 22)).Select(row => row.Id).ToHashSet());
        private static readonly Lazy<int[]> NoviceCurrentTaskIds = new(() =>
            TableReaderV2.Parse<CurrentTaskTable>().Where(task => task.Type == 71).Select(task => task.Id).ToArray());
        private static readonly Lazy<IReadOnlySet<int>> NoviceCurrentTaskIdSet = new(() =>
            NoviceCurrentTaskIds.Value.ToHashSet());
        private static readonly Lazy<StoryTaskTable[]> StoryTasksByPriority = new(() =>
            TableReaderV2.Parse<StoryTaskTable>().OrderByDescending(x => x.Priority).ToArray());
        private static readonly Lazy<StoryTaskTable[]> SnapshotStoryTasksByPriority = new(() =>
        {
            IReadOnlyDictionary<int, StoryTaskConditionTable> conditions = StoryConditionsById;
            return StoryTasksByPriority.Value
                .Where(task => conditions.TryGetValue(task.Condition, out StoryTaskConditionTable? c)
                    && c.Type is 12102 or 12201 or 13102 or 13207 or 17203)
                .ToArray();
        });
        private static readonly Lazy<TaskTable[]> MentorTasks = new(() =>
            TableReaderV2.Parse<TaskTable>().Where(MentorModule.IsMentorTask).ToArray());
        private static readonly Lazy<TaskTable[]> LifeTreeTasks = new(() =>
        {
            if (!ConditionsByType.TryGetValue(137001, out IReadOnlyList<ConditionTable>? conditions))
                return [];
            HashSet<int> conditionIds = new(conditions.Count);
            for (int i = 0; i < conditions.Count; i++)
                conditionIds.Add(conditions[i].Id);
            List<TaskTable> result = [];
            IReadOnlyDictionary<int, IReadOnlyList<TaskTable>> byCondition = TasksByCondition;
            foreach (int conditionId in conditionIds)
            {
                if (byCondition.TryGetValue(conditionId, out IReadOnlyList<TaskTable>? matching))
                    result.AddRange(matching);
            }
            return result.ToArray();
        });
        private static readonly Lazy<IReadOnlyDictionary<int, TaskTable>> LifeTreeTasksById = new(() =>
            LifeTreeTasks.Value.ToDictionary(task => task.Id));
        private static readonly Lazy<TaskTable[]> DormTasks = new(() =>
        {
            IReadOnlyDictionary<int, ConditionTable> conditions = ConditionsById;
            return TableReaderV2.Parse<TaskTable>()
                .Where(task => IsDormTask(task)
                    && conditions.TryGetValue(task.Condition, out ConditionTable? condition)
                    && (condition.Type is >= 29000 and < 29100 || condition.Type == 17203))
                .ToArray();
        });
        private static readonly Lazy<TaskTable[]> GuildAchievementTaskList = new(() =>
        {
            IReadOnlyDictionary<int, ConditionTable> conditions = ConditionsById;
            return TableReaderV2.Parse<TaskTable>()
                .Where(task => task.Type is 6 or 23
                    && conditions.TryGetValue(task.Condition, out ConditionTable? condition)
                    && (condition.Type is >= 35000 and <= 35003
                        || condition.Type == 15216 && condition.Params.Count > 1 && condition.Params[0] == 28))
                .ToArray();
        });
        private static readonly Lazy<IReadOnlyDictionary<int, TaskTable>> GuildAchievementTasksById = new(() =>
            GuildAchievementTaskList.Value.ToDictionary(task => task.Id));
        private static readonly Lazy<TaskTable[]> AffectionStoryTaskList = new(() =>
            TableReaderV2.Parse<TaskTable>()
                .Where(task => task.Type == AffectionStoryTaskType)
                .OrderByDescending(task => task.Priority)
                .ThenBy(task => task.Id)
                .ToArray());
        private static readonly Lazy<IReadOnlyDictionary<int, TaskTable>> AffectionStoryTasksById = new(() =>
            AffectionStoryTaskList.Value.ToDictionary(task => task.Id));
        private static readonly Lazy<CurrentConditionTable[]> CurrentStageClearConditions = new(() =>
        {
            List<CurrentConditionTable> result = [];
            IReadOnlyDictionary<int, IReadOnlyList<CurrentConditionTable>> byType = CurrentConditionsByType;
            foreach (int type in StageClearConditionTypes)
            {
                if (byType.TryGetValue(type, out IReadOnlyList<CurrentConditionTable>? rows))
                    result.AddRange(rows);
            }
            return result.ToArray();
        });
        private static readonly Lazy<CurrentConditionTable[]> CurrentFirstClearConditions = new(() =>
        {
            List<CurrentConditionTable> result = [];
            IReadOnlyDictionary<int, IReadOnlyList<CurrentConditionTable>> byType = CurrentConditionsByType;
            if (byType.TryGetValue(15216, out IReadOnlyList<CurrentConditionTable>? gbRows))
                result.AddRange(gbRows);
            if (byType.TryGetValue(25005, out IReadOnlyList<CurrentConditionTable>? bossRows))
                result.AddRange(bossRows);
            return result.ToArray();
        });

        private readonly record struct CurrentTaskEntry(
            CurrentTaskTable Task,
            CurrentConditionTable? Condition,
            TaskTimeWindow TimeWindow,
            int[]? TimeIds,
            bool LoginVisibleFlag,
            bool HasPreTaskInCurrent,
            bool IsClientDefaultEligible)
        {
            public bool IsActiveAt(DateTimeOffset now) => IsActiveAt(now.ToUnixTimeSeconds());

            public bool IsActiveAt(long nowUnix)
            {
                if (!TimeWindow.IsActiveAt(nowUnix))
                    return false;
                if (TimeIds is null)
                    return true;
                for (int i = 0; i < TimeIds.Length; i++)
                {
                    if (ActivityScheduleService.IsOpen(TimeIds[i], nowUnix))
                        return true;
                }
                return false;
            }

            public bool IsVisibleAtLogin(DateTimeOffset now) =>
                LoginVisibleFlag && IsActiveAt(now.ToUnixTimeSeconds());

            public bool IsVisibleAtLogin(long nowUnix) =>
                LoginVisibleFlag && IsActiveAt(nowUnix);
        }

        private static readonly Lazy<IReadOnlyDictionary<int, CurrentConditionTable>> CurrentConditionsById = new(() =>
            TableReaderV2.GetOrBuildIndex<CurrentConditionTable, int>("Id", static condition => condition.Id));
        private static readonly Lazy<IReadOnlyList<CurrentTaskTable>> CurrentTasksByPriority = new(() =>
            TableReaderV2.Parse<CurrentTaskTable>()
                .Where(task => !Theatre6Module.IsMetaTask(task.Id))
                .OrderByDescending(task => task.Priority).ToArray());
        private static readonly Lazy<IReadOnlyDictionary<int, CurrentTaskTable>> CurrentTasksById = new(() =>
            CurrentTasksByPriority.Value.ToDictionary(task => task.Id));
        private static readonly Lazy<IReadOnlyDictionary<int, TaskTimeWindow>> CurrentTaskTimeWindows = new(() =>
            CurrentTasksByPriority.Value.ToDictionary(task => task.Id, task => ParseTaskTimeWindow(task.StartTime, task.EndTime)));
        private static readonly Lazy<IReadOnlyDictionary<int, TaskTimeWindow>> TaskTimeWindows = new(() =>
            TableReaderV2.Parse<TaskTable>().ToDictionary(task => task.Id, task => ParseTaskTimeWindow(task.StartTime, task.EndTime)));
        private static readonly Lazy<IReadOnlySet<int>> CurrentTaskIds = new(() =>
            CurrentTasksByPriority.Value.Select(task => task.Id).ToHashSet());
        // TaskTimeLimit-grouped rows (e.g. 4.8 activity panels 768..779) follow their group TimeId window.
        private static readonly Lazy<IReadOnlyDictionary<int, int[]>> CurrentTaskTimeIds = new(() =>
            TableReaderV2.Parse<TaskTimeLimitTable>().Where(limit => limit.TimeId is > 0)
                .SelectMany(limit => limit.TaskId.Concat(limit.DayTaskId).Concat(limit.WeekTaskId).Select(id => (id, TimeId: limit.TimeId!.Value)))
                .Where(entry => CurrentTaskIds.Value.Contains(entry.id))
                .GroupBy(entry => entry.id)
                .ToDictionary(group => group.Key, group => group.Select(entry => entry.TimeId).Distinct().ToArray()));
        private static readonly Lazy<CurrentTaskEntry[]> CurrentTaskEntries = new(() =>
        {
            IReadOnlyList<CurrentTaskTable> tasks = CurrentTasksByPriority.Value;
            IReadOnlyDictionary<int, CurrentConditionTable> conditions = CurrentConditionsById.Value;
            IReadOnlyDictionary<int, TaskTimeWindow> windows = CurrentTaskTimeWindows.Value;
            IReadOnlyDictionary<int, int[]> timeIdsByTask = CurrentTaskTimeIds.Value;
            IReadOnlySet<int> currentIds = CurrentTaskIds.Value;
            IReadOnlySet<int> defaultEligible = ClientDefaultEligibleTaskIds.Value;
            CurrentTaskEntry[] entries = new CurrentTaskEntry[tasks.Count];
            for (int i = 0; i < tasks.Count; i++)
            {
                CurrentTaskTable task = tasks[i];
                conditions.TryGetValue(task.Condition, out CurrentConditionTable? condition);
                TaskTimeWindow window = windows.TryGetValue(task.Id, out TaskTimeWindow cached)
                    ? cached
                    : ParseTaskTimeWindow(task.StartTime, task.EndTime);
                timeIdsByTask.TryGetValue(task.Id, out int[]? timeIds);
                bool loginVisibleFlag = task.LoginVisible == 1 || task.Type is 4 or 5 or 6 or 7 or 71 or 91 || window.HasBounds;
                bool hasPreTaskInCurrent = task.PreTaskId != 0 && currentIds.Contains(task.PreTaskId);
                entries[i] = new CurrentTaskEntry(
                    task,
                    condition,
                    window,
                    timeIds,
                    loginVisibleFlag,
                    hasPreTaskInCurrent,
                    defaultEligible.Contains(task.Id));
            }
            return entries;
        });
        private static readonly Lazy<IReadOnlyDictionary<int, CurrentTaskEntry>> CurrentTaskEntriesById = new(() =>
            CurrentTaskEntries.Value.ToDictionary(entry => entry.Task.Id));
        private static readonly Lazy<IReadOnlyDictionary<int, CurrentTaskEntry[]>> CurrentTaskEntriesByCondition = new(() =>
            CurrentTaskEntries.Value.GroupBy(entry => entry.Task.Condition).ToDictionary(group => group.Key, group => group.ToArray()));
        private static readonly Lazy<CurrentTaskEntry[]> SnapshotTaskEntries = new(() =>
            CurrentTaskEntries.Value.Where(entry => entry.Condition is CurrentConditionTable condition
                && SnapshotConditionTypes.Contains(condition.Type)
                && (condition.Type != 15201 || condition.Params.Count > 1 && condition.Params[0] == 1)).ToArray());
        private sealed class SnapshotPartitionIndex
        {
            public readonly CurrentTaskEntry[] OtherEntries;
            public readonly CurrentTaskEntry[] TimeBoundedEntries;
            public readonly Dictionary<int, CurrentTaskEntry[]> ByCharacterId;
            public readonly Dictionary<int, CurrentTaskEntry[]> ByPartnerId;

            public SnapshotPartitionIndex(CurrentTaskEntry[] all)
            {
                List<CurrentTaskEntry> other = new(384);
                List<CurrentTaskEntry> timeBounded = new(32);
                Dictionary<int, List<CurrentTaskEntry>> byChar = new(160);
                Dictionary<int, List<CurrentTaskEntry>> byPartner = new(64);
                for (int i = 0; i < all.Length; i++)
                {
                    CurrentTaskEntry entry = all[i];
                    if (entry.TimeWindow.HasBounds || entry.TimeIds is not null)
                        timeBounded.Add(entry);
                    CurrentConditionTable? c = entry.Condition;
                    if (c is not null && entry.LoginVisibleFlag && !entry.TimeWindow.HasBounds && entry.TimeIds is null && entry.Task.Result > 0)
                    {
                        List<int> p = c.Params;
                        int charKey = c.Type switch
                        {
                            13101 when p.Count >= 3 => p[0],
                            13104 when p.Count >= 2 => p[0],
                            13106 when p.Count >= 2 => p[1],
                            13107 when p.Count >= 2 => p[1],
                            _ => 0
                        };
                        if (charKey > 0)
                        {
                            if (!byChar.TryGetValue(charKey, out List<CurrentTaskEntry>? list))
                                byChar[charKey] = list = new List<CurrentTaskEntry>(8);
                            list.Add(entry);
                            continue;
                        }
                        int partnerKey = c.Type switch
                        {
                            76100 when p.Count >= 3 => p[2],
                            76102 when p.Count >= 2 => p[1],
                            _ => 0
                        };
                        if (partnerKey > 0)
                        {
                            if (!byPartner.TryGetValue(partnerKey, out List<CurrentTaskEntry>? list))
                                byPartner[partnerKey] = list = new List<CurrentTaskEntry>(6);
                            list.Add(entry);
                            continue;
                        }
                    }
                    other.Add(entry);
                }
                OtherEntries = other.ToArray();
                TimeBoundedEntries = timeBounded.ToArray();
                ByCharacterId = new Dictionary<int, CurrentTaskEntry[]>(byChar.Count);
                foreach (var kv in byChar) ByCharacterId[kv.Key] = kv.Value.ToArray();
                ByPartnerId = new Dictionary<int, CurrentTaskEntry[]>(byPartner.Count);
                foreach (var kv in byPartner) ByPartnerId[kv.Key] = kv.Value.ToArray();
            }
        }

        private static readonly Lazy<SnapshotPartitionIndex> SnapshotPartitions = new(() => new SnapshotPartitionIndex(SnapshotTaskEntries.Value));

        private static readonly Lazy<CurrentTaskEntry[]> StageSnapshotTaskEntries = new(() =>
            CurrentTaskEntries.Value.Where(entry => entry.Condition is CurrentConditionTable condition
                && StageSnapshotConditionTypes.Contains(condition.Type)).ToArray());
        private static readonly Lazy<IReadOnlyList<CurrentTaskTable>> SnapshotTasksByPriority = new(() =>
            SnapshotTaskEntries.Value.Select(entry => entry.Task).ToArray());
        private static readonly Lazy<IReadOnlySet<int>> SnapshotTaskIds = new(() =>
            SnapshotTaskEntries.Value.Select(entry => entry.Task.Id).ToHashSet());
        private static readonly Lazy<IReadOnlyList<TaskTable>> LinkageDrawTasks = new(() =>
            TableReaderV2.Parse<TaskTable>().Where(IsLinkageDrawTask).ToArray());
        private static readonly Lazy<IReadOnlyDictionary<int, ConditionTable>> LinkageDrawConditions = new(() =>
        {
            HashSet<int> ids = LinkageDrawTasks.Value.Select(task => task.Condition).ToHashSet();
            return TableReaderV2.Parse<ConditionTable>()
                .Where(condition => ids.Contains(condition.Id) && condition.Type == 27002
                    && condition.Params.Count >= 3 && condition.Params[1] > 0)
                .ToDictionary(condition => condition.Id);
        });
        private static readonly Lazy<IReadOnlyDictionary<uint, EquipTable>> EquipRowsById = new(() =>
            TableReaderV2.Parse<EquipTable>().ToDictionary(equip => (uint)equip.Id));
        private static readonly Lazy<IReadOnlyDictionary<int, EquipTargetTable>> EquipGuideTargetsById = new(() =>
            TableReaderV2.Parse<EquipTargetTable>().ToDictionary(target => target.Id));
        private static readonly Lazy<IReadOnlyDictionary<int, List<List<int>>>> StoryChapterStages = new(BuildStoryChapterStages);
        private static readonly Lazy<IReadOnlyDictionary<int, int>> StageTypesById = new(() =>
        {
            Dictionary<int, int> types = new();
            foreach (StageTable stage in TableReaderV2.Parse<StageTable>())
                if (stage.Type is int type and > 0)
                    types.Add(stage.StageId, type);
            return types;
        });
        private static readonly Lazy<IReadOnlyDictionary<int, int>> GuildBossStageTypes = new(() =>
            TableReaderV2.Parse<GuildBossStageCatalogTable>().ToDictionary(stage => stage.StageId, stage => stage.StageType));

        [RequestPacketHandler("DoClientTaskEventRequest")]
        public static void DoClientTaskEventRequestHandler(Session session, Packet.Request packet)
        {
            DoClientTaskEventRequest request = packet.Deserialize<DoClientTaskEventRequest>();
            EnsureMissionResets(session);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            List<CurrentTaskTable> tasks = CurrentTasksByPriority.Value.Where(task =>
                request.ClientTaskType > 0 && task.Result == 1 && IsCurrentTaskVisibleAtLogin(task, now)
                && (task.PreTaskId == 0 || session.player.MissionProgress.ClaimedTaskIds.Contains(task.PreTaskId))
                && CurrentConditionsById.Value.TryGetValue(task.Condition, out CurrentConditionTable? condition)
                && condition.Type == 45000 && condition.Params.Count == 2
                && condition.Params[0] == 1 && condition.Params[1] == request.ClientTaskType).ToList();
            if (tasks.Count == 0)
            {
                session.SendResponse(new DoClientTaskEventResponse { Code = 20026007 }, packet.Id);
                return;
            }
            Dictionary<int, int> counters = session.player.MissionProgress.ConditionCounters;
            Dictionary<int, int?> previous = tasks
                .Where(task => !session.player.MissionProgress.ClaimedTaskIds.Contains(task.Id))
                .Select(task => task.Condition).Distinct()
                .Where(conditionId => counters.GetValueOrDefault(conditionId) != 1)
                .ToDictionary(conditionId => conditionId, conditionId =>
                    counters.TryGetValue(conditionId, out int value) ? (int?)value : null);
            if (previous.Count > 0)
            {
                foreach (int conditionId in previous.Keys)
                    counters[conditionId] = 1;
                try
                {
                    session.player.SaveChecked();
                }
                catch (Exception exception)
                {
                    foreach ((int conditionId, int? value) in previous)
                    {
                        if (value.HasValue)
                            counters[conditionId] = value.Value;
                        else
                            counters.Remove(conditionId);
                    }
                    session.log.Error($"Failed to persist client task event: {exception}");
                    session.SendResponse(new DoClientTaskEventResponse { Code = 2 }, packet.Id);
                    return;
                }
            }
            session.SendResponse(new DoClientTaskEventResponse(), packet.Id);
            SendCurrentTaskBatch(session, tasks.Select(task => task.Id).ToArray());
        }

        [RequestPacketHandler("FinishTaskRequest")]
        public static void FinishTaskRequestHandler(Session session, Packet.Request packet)
        {
            if ((session.player.Theatre5.PendingMutation is { } pending
                    && pending.ResponseName is not (nameof(FinishTaskResponse) or nameof(FinishMultiTaskResponse))
                    && !Theatre5Module.CanDispatchPendingRequest(session, packet))
                || (session.player.Theatre4.PendingMutation is { } tundraPending
                    && tundraPending.ResponseName is not (nameof(FinishTaskResponse) or nameof(FinishMultiTaskResponse))
                    && !Theatre4Module.CanDispatchPendingRequest(session, packet))
                || (session.player.Theatre6.PendingMutation is not null
                    && !Theatre6Module.CanDispatchPendingRequest(session, packet)))
            {
                session.SendResponse(new FinishTaskResponse { Code = 1 }, packet.Id);
                return;
            }
            FinishTaskRequest request = packet.Deserialize<FinishTaskRequest>();
            if (BigWorld.BigWorldTaskModule.IsTask(request.TaskId))
            {
                FinishTaskResponse bigWorldResponse = new();
                bigWorldResponse.Code = BigWorld.BigWorldTaskModule.Claim(session, [request.TaskId], bigWorldResponse.RewardGoodsList);
                session.SendResponse(bigWorldResponse, packet.Id);
                return;
            }
            bool theatre5 = Theatre5Module.IsMetaTask(request.TaskId);
            bool theatre4 = Theatre4Module.IsMetaTask(request.TaskId);
            bool theatre = TheatreModule.IsMetaTask(request.TaskId);
            bool theatre3 = Theatre3Module.IsMetaTask(request.TaskId);
            bool theatre6 = Theatre6Module.IsMetaTask(request.TaskId);
            bool bianca = !theatre && !theatre3 && BiancaTheatreModule.MetaTasks().Any(task => task.Id == request.TaskId);
            PrepareTaskRequest(session, bianca, theatre, theatre5, theatre4, theatre6);
            if (theatre6)
            {
                Theatre6Module.Handle<FinishTaskRequest, FinishTaskResponse>(session, packet,
                    (mutation, body, result) => result.RewardGoodsList = Theatre6Module.ClaimMetaTask(mutation, body.TaskId),
                    static (result, code) => result.Code = code);
                return;
            }
            if (theatre5)
            {
                Theatre5Module.Handle<FinishTaskRequest, FinishTaskResponse>(session, packet,
                    (mutation, body, result) => result.RewardGoodsList = Theatre5Module.ClaimMetaTask(mutation, body.TaskId),
                    static (result, code) => result.Code = code);
                return;
            }
            if (theatre4)
            {
                Theatre4Module.Handle<FinishTaskRequest, FinishTaskResponse>(session, packet,
                    (mutation, body, result) => result.RewardGoodsList = Theatre4Module.ClaimMetaTask(mutation, body.TaskId),
                    static (result, code) => result.Code = code,
                    afterCommit: static committed => PushSyncTasksDelta(committed, Theatre4Module.BuildTaskUpdates(new Theatre4Module.Mutation(committed, newOperation: false))));
                return;
            }
            if (theatre)
            {
                TheatreModule.Handle<FinishTaskRequest, FinishTaskResponse>(session, packet,
                    (mutation, body, result) => result.RewardGoodsList = TheatreModule.Claim(mutation, body.TaskId),
                    static (result, code) => result.Code = code,
                    afterCommit: static committed => PushLoginTasksDelta(committed, TheatreModule.BuildTasks(committed)));
                return;
            }
            if (theatre3)
            {
                Theatre3Module.Handle<FinishTaskRequest, FinishTaskResponse>(session, packet,
                    (mutation, body, result) => result.RewardGoodsList = Theatre3Module.Claim(mutation, body.TaskId),
                    static (result, code) => result.Code = code,
                    afterCommit: static committed => PushLoginTasksDelta(committed, Theatre3Module.BuildTasks(committed)));
                return;
            }
            if (GuildWarModule.TryGetTaskProgress(session, request.TaskId, out _, out _))
            {
                GuildModule.Handle<FinishTaskRequest, FinishTaskResponse>(session, packet, (mutation, body, result) =>
                {
                    result.RewardGoodsList = GuildWarModule.ClaimTask(mutation, body.TaskId);
                    mutation.Push(session.player.PlayerData.Id, new NotifyTask { Tasks = new() { Tasks = GuildWarModule.BuildTaskData(mutation) } });
                });
                return;
            }
            if (bianca)
            {
                BiancaTheatreModule.Handle<FinishTaskRequest, FinishTaskResponse>(session, packet, (mutation, body, result) =>
                {
                    FinishTaskResponse claim = BiancaTheatreModule.ClaimMetaTask(mutation, body.TaskId);
                    if (claim.Code != 0)
                        throw new AscNet.Common.ServerCodeException("Bianca task claim rejected.", claim.Code);
                    result.RewardGoodsList = claim.RewardGoodsList;
                }, static (result, code) => result.Code = code, committed => SendBiancaTaskClaimUpdates(committed, [request.TaskId]));
                return;
            }
            FinishTaskResponse response = ClaimTaskReward(session, request.TaskId, pushSync: false,
                out RewardApplicationResult? transfiniteApplication, out RewardApplicationResult? passportApplication, out TaskClaimKind? claimedKind);
            if (claimedKind == TaskClaimKind.Transfinite)
            {
                SendTransfiniteTaskSync(session, TransfiniteTasks(session).Where(task => task.Id == request.TaskId));
                transfiniteApplication?.SendPushes(session);
            }
            else if (claimedKind == TaskClaimKind.Current)
            {
                SendCurrentTaskBatch(session, [request.TaskId]);
                SendPassportConditionTypeSync(session, 11203);
            }
            else if (claimedKind == TaskClaimKind.Dorm)
            {
                SendDormTaskBatch(session, [request.TaskId]);
            }
            else if (claimedKind is { } kind)
            {
                SendClaimedKindTaskSync(session, kind, [request.TaskId]);
            }
            passportApplication?.SendPushes(session);
            if (response.Code == 0)
                WheelchairManualGuideManager.SendUpdate(session);
            session.SendResponse(response, packet.Id);
        }

        [RequestPacketHandler("FinishMultiTaskRequest")]
        public static void FinishMultiTaskRequestHandler(Session session, Packet.Request packet)
        {
            if ((session.player.Theatre5.PendingMutation is { } pending
                    && pending.ResponseName is not (nameof(FinishTaskResponse) or nameof(FinishMultiTaskResponse))
                    && !Theatre5Module.CanDispatchPendingRequest(session, packet))
                || (session.player.Theatre4.PendingMutation is { } tundraPending
                    && tundraPending.ResponseName is not (nameof(FinishTaskResponse) or nameof(FinishMultiTaskResponse))
                    && !Theatre4Module.CanDispatchPendingRequest(session, packet))
                || (session.player.Theatre6.PendingMutation is not null
                    && !Theatre6Module.CanDispatchPendingRequest(session, packet)))
            {
                session.SendResponse(new FinishMultiTaskResponse { Code = 1 }, packet.Id);
                return;
            }
            FinishMultiTaskRequest request = packet.Deserialize<FinishMultiTaskRequest>();
            request.TaskIds ??= [];
            if (request.TaskIds.Count == 0)
            {
                session.SendResponse(new FinishMultiTaskResponse(), packet.Id);
                return;
            }
            if (request.TaskIds.Any(BigWorld.BigWorldTaskModule.IsTask))
            {
                FinishMultiTaskResponse bigWorldResponse = new();
                bigWorldResponse.Code = BigWorld.BigWorldTaskModule.Claim(session, request.TaskIds, bigWorldResponse.RewardGoodsList);
                if (bigWorldResponse.Code == 0)
                    bigWorldResponse.SuccessTaskIds.AddRange(request.TaskIds.Distinct());
                session.SendResponse(bigWorldResponse, packet.Id);
                return;
            }
            bool theatre5 = request.TaskIds.Any(Theatre5Module.IsMetaTask);
            bool theatre4 = request.TaskIds.Any(Theatre4Module.IsMetaTask);
            bool theatre = request.TaskIds.Any(TheatreModule.IsMetaTask);
            bool theatre3 = request.TaskIds.Any(Theatre3Module.IsMetaTask);
            bool theatre6 = request.TaskIds.Any(Theatre6Module.IsMetaTask);
            bool bianca = !theatre && !theatre3 && request.TaskIds.Any(taskId => BiancaTheatreModule.MetaTasks().Any(task => task.Id == taskId));
            PrepareTaskRequest(session, bianca, theatre, theatre5, theatre4, theatre6);
            if (theatre6)
            {
                Theatre6Module.Handle<FinishMultiTaskRequest, FinishMultiTaskResponse>(session, packet, (mutation, body, result) =>
                {
                    foreach (int taskId in body.TaskIds.Distinct())
                    {
                        if (!Theatre6Module.CanClaimMetaTask(mutation, taskId))
                        {
                            result.NotDealTaskIds.Add(taskId);
                            continue;
                        }
                        result.RewardGoodsList.AddRange(Theatre6Module.ClaimMetaTask(mutation, taskId));
                        result.SuccessTaskIds.Add(taskId);
                    }
                }, static (result, code) => result.Code = code);
                return;
            }
            if (theatre5)
            {
                Theatre5Module.Handle<FinishMultiTaskRequest, FinishMultiTaskResponse>(session, packet, (mutation, body, result) =>
                {
                    foreach (int taskId in body.TaskIds.Distinct())
                    {
                        if (!Theatre5Module.CanClaimMetaTask(mutation, taskId))
                        {
                            result.NotDealTaskIds.Add(taskId);
                            continue;
                        }
                        result.RewardGoodsList.AddRange(Theatre5Module.ClaimMetaTask(mutation, taskId));
                        result.SuccessTaskIds.Add(taskId);
                    }
                }, static (result, code) => result.Code = code);
                return;
            }
            if (theatre4)
            {
                Theatre4Module.Handle<FinishMultiTaskRequest, FinishMultiTaskResponse>(session, packet, (mutation, body, result) =>
                {
                    foreach (int taskId in body.TaskIds.Distinct())
                    {
                        if (!Theatre4Module.CanClaimMetaTask(mutation, taskId))
                        {
                            result.NotDealTaskIds.Add(taskId);
                            continue;
                        }
                        result.RewardGoodsList.AddRange(Theatre4Module.ClaimMetaTask(mutation, taskId));
                        result.SuccessTaskIds.Add(taskId);
                    }
                }, static (result, code) => result.Code = code,
                afterCommit: static committed => PushSyncTasksDelta(committed, Theatre4Module.BuildTaskUpdates(new Theatre4Module.Mutation(committed, newOperation: false))));
                return;
            }
            if (theatre)
            {
                TheatreModule.Handle<FinishMultiTaskRequest, FinishMultiTaskResponse>(session, packet, (mutation, body, result) =>
                {
                    foreach (int taskId in body.TaskIds.Distinct())
                    {
                        if (!TheatreModule.IsMetaTask(taskId) || !TheatreModule.CanClaim(mutation, taskId))
                        {
                            result.NotDealTaskIds.Add(taskId);
                            continue;
                        }
                        result.RewardGoodsList.AddRange(TheatreModule.Claim(mutation, taskId));
                        result.SuccessTaskIds.Add(taskId);
                    }
                }, static (result, code) => result.Code = code,
                afterCommit: static committed => PushLoginTasksDelta(committed, TheatreModule.BuildTasks(committed)));
                return;
            }
            if (theatre3)
            {
                HandleTheatre3MultiTaskRequest(session, packet, request.TaskIds);
                return;
            }
            if (bianca)
            {
                HandleBiancaMultiTaskRequest(session, packet, request.TaskIds);
                return;
            }
            FinishMultiTaskResponse response = new()
            {
                Code = 0
            };

            List<RewardApplicationResult> transfiniteApplications = [];
            List<RewardApplicationResult> passportApplications = [];
            Dictionary<TaskClaimKind, List<int>> claimedByKind = [];
            foreach (int taskId in request.TaskIds.Distinct())
            {
                FinishTaskResponse taskResponse = ClaimTaskReward(session, taskId, pushSync: false,
                    out RewardApplicationResult? transfiniteApplication, out RewardApplicationResult? passportApplication, out TaskClaimKind? claimedKind);
                if (transfiniteApplication is not null)
                {
                    transfiniteApplications.Add(transfiniteApplication);
                }
                if (passportApplication is not null)
                {
                    passportApplications.Add(passportApplication);
                }
                if (taskResponse.Code == 0)
                {
                    response.RewardGoodsList.AddRange(taskResponse.RewardGoodsList);
                    response.SuccessTaskIds.Add(taskId);
                    if (claimedKind is { } kind)
                    {
                        if (!claimedByKind.TryGetValue(kind, out List<int>? list))
                            claimedByKind[kind] = list = [];
                        list.Add(taskId);
                    }
                }
                else
                {
                    response.NotDealTaskIds.Add(taskId);
                }
            }

            if (claimedByKind.TryGetValue(TaskClaimKind.Current, out List<int>? claimedCurrentIds))
            {
                SendCurrentTaskBatch(session, claimedCurrentIds);
                SendPassportConditionTypeSync(session, 11203);
            }
            if (claimedByKind.TryGetValue(TaskClaimKind.Dorm, out List<int>? claimedDormIds))
            {
                SendDormTaskBatch(session, claimedDormIds);
            }
            if (claimedByKind.TryGetValue(TaskClaimKind.Transfinite, out List<int>? claimedTransfiniteIds))
            {
                HashSet<int> transfiniteSet = claimedTransfiniteIds.ToHashSet();
                SendTransfiniteTaskSync(session, TransfiniteTasks(session).Where(task => transfiniteSet.Contains(task.Id)));
                foreach (RewardApplicationResult application in transfiniteApplications)
                {
                    application.SendPushes(session);
                }
            }
            foreach ((TaskClaimKind kind, List<int> ids) in claimedByKind)
            {
                if (kind is TaskClaimKind.Current or TaskClaimKind.Dorm or TaskClaimKind.Transfinite)
                    continue;
                SendClaimedKindTaskSync(session, kind, ids);
            }
            foreach (RewardApplicationResult application in passportApplications)
            {
                application.SendPushes(session);
            }
            if (response.SuccessTaskIds.Count > 0)
                WheelchairManualGuideManager.SendUpdate(session);
            session.SendResponse(response, packet.Id);
        }

        [RequestPacketHandler("GetActivenessRewardRequest")]
        public static void GetActivenessRewardRequestHandler(Session session, Packet.Request packet)
        {
            GetActivenessRewardRequest request = packet.Deserialize<GetActivenessRewardRequest>();
            GetActivenessRewardResponse response = ClaimActivenessRewards(session, request.RewardType);
            if (response.Code == 0)
            {
                session.SendPush(BuildActivenessStatus(session));
            }
            session.SendResponse(response, packet.Id);
        }

        [RequestPacketHandler("GetNewbieRewardRequest")]
        public static void GetNewbieRewardRequestHandler(Session session, Packet.Request packet)
        {
            session.SendResponse(ClaimNewbieRewards(session), packet.Id);
        }

        [RequestPacketHandler("GetNewbieHonorRewardRequest")]
        public static void GetNewbieHonorRewardRequestHandler(Session session, Packet.Request packet)
        {
            session.SendResponse(ClaimNewbieHonorReward(session), packet.Id);
        }

        [RequestPacketHandler("GetNewPlayerRewardRequest")]
        public static void GetNewPlayerRewardRequestHandler(Session session, Packet.Request packet)
        {
            Dictionary<string, int>? request = packet.Deserialize<Dictionary<string, int>?>();
            int requestedValue = request?.Values.FirstOrDefault(value => value > 0) ?? 0;
            GetNewPlayerRewardResponse response = ClaimNewPlayerReward(session, requestedValue);
            session.SendResponse(response, packet.Id);
        }

        public static NotifyActivenessStatus BuildActivenessStatus(Session session)
        {
            return new NotifyActivenessStatus
            {
                DailyActivenessRewardStatus = (int)session.player.PlayerData.DailyActivenessRewardStatus,
                WeeklyActivenessRewardStatus = (int)session.player.PlayerData.WeeklyActivenessRewardStatus
            };
        }

        private static GetActivenessRewardResponse ClaimActivenessRewards(Session session, int rewardType)
        {
            if (rewardType is not 1 and not 2)
            {
                return new GetActivenessRewardResponse { Code = 20026011 };
            }

            EnsureMissionResets(session);
            if (!CurrentActivenessByType.Value.TryGetValue(rewardType, out CurrentTaskActivenessTable? rewards))
            {
                return new GetActivenessRewardResponse { Code = 20026010 };
            }

            int itemId = rewardType == 1 ? Inventory.DailyActiveness : Inventory.WeeklyActiveness;
            long activeness = session.inventory.Items.FirstOrDefault(item => item.Id == itemId)?.Count ?? 0;
            long claimedStatus = rewardType == 1
                ? session.player.PlayerData.DailyActivenessRewardStatus
                : session.player.PlayerData.WeeklyActivenessRewardStatus;
            List<int> rewardIndexes = rewards.Activeness
                .Select((milestone, index) => (milestone, index))
                .Where(entry => entry.milestone <= activeness && (claimedStatus & (1L << entry.index)) == 0)
                .Select(entry => entry.index)
                .ToList();
            if (rewardIndexes.Count == 0)
            {
                bool hasReachedMilestone = rewards.Activeness.Any(milestone => milestone <= activeness);
                return new GetActivenessRewardResponse { Code = hasReachedMilestone ? 20026012 : 20026010 };
            }
            if (rewardIndexes.Any(index => index >= rewards.RewardId.Count))
            {
                return new GetActivenessRewardResponse { Code = 20026010 };
            }

            List<List<RewardGoodsTable>> configuredRewards = rewardIndexes
                .Select(index => GetCurrentRewardGoods(rewards.RewardId[index]))
                .ToList();
            if (configuredRewards.Any(rewardGoods => rewardGoods.Count == 0))
            {
                return new GetActivenessRewardResponse { Code = 20026010 };
            }

            List<RewardApplicationResult> applications = new();
            foreach ((int rewardIndex, List<RewardGoodsTable> rewardGoods) in rewardIndexes.Zip(configuredRewards))
            {
                claimedStatus |= 1L << rewardIndex;
                applications.Add(RewardHandler.ApplyRewards(rewardGoods, session));
            }
            if (rewardType == 1)
            {
                session.player.PlayerData.DailyActivenessRewardStatus = claimedStatus;
            }
            else
            {
                session.player.PlayerData.WeeklyActivenessRewardStatus = claimedStatus;
            }
            Session.SaveAllParallel(
                session.inventory.Save,
                session.character.Save,
                session.player.Save);
            foreach (RewardApplicationResult application in applications)
                application.SendPushes(session);
            return new GetActivenessRewardResponse
            {
                Code = 0,
                RewardGoodsList = applications.SelectMany(application => application.RewardGoods).ToList()
            };
        }

        private static GetNewPlayerRewardResponse ClaimNewPlayerReward(Session session, int requestedValue)
        {
            if (!CurrentActivenessByType.Value.TryGetValue(3, out CurrentTaskActivenessTable? rewards))
            {
                return new GetNewPlayerRewardResponse { Code = 20026003 };
            }

            session.player.MissionProgress ??= new MissionProgressState();
            long activeness = session.inventory.Items.FirstOrDefault(item => item.Id == NewPlayerActivenessItemId)?.Count ?? 0;
            List<int> rewardIndexes;
            if (requestedValue <= 0)
            {
                int rewardIndex = rewards.Activeness
                    .Select((milestone, index) => (milestone, index))
                    .Where(entry =>
                        entry.milestone <= activeness
                        && !session.player.MissionProgress.NewPlayerRewardRecords.Contains(entry.milestone))
                    .Select(entry => entry.index)
                    .LastOrDefault(-1);
                rewardIndexes = rewardIndex < 0 ? [] : [rewardIndex];
                if (rewardIndexes.Count == 0)
                {
                    bool hasReachedMilestone = rewards.Activeness.Any(milestone => milestone <= activeness);
                    return new GetNewPlayerRewardResponse { Code = hasReachedMilestone ? 20026006 : 20026007 };
                }
            }
            else
            {
                int rewardIndex = rewards.Activeness.IndexOf(requestedValue);
                if (rewardIndex < 0)
                {
                    rewardIndex = rewards.RewardId.IndexOf(requestedValue);
                }
                if (rewardIndex < 0 && requestedValue <= rewards.Activeness.Count)
                {
                    rewardIndex = requestedValue - 1;
                }
                if (rewardIndex < 0 || rewardIndex >= rewards.RewardId.Count)
                {
                    return new GetNewPlayerRewardResponse { Code = 20026003 };
                }

                int milestone = rewards.Activeness[rewardIndex];
                if (session.player.MissionProgress.NewPlayerRewardRecords.Contains(milestone))
                {
                    return new GetNewPlayerRewardResponse { Code = 20026006 };
                }
                if (activeness < milestone)
                {
                    return new GetNewPlayerRewardResponse { Code = 20026007 };
                }
                rewardIndexes = [rewardIndex];
            }

            List<List<RewardGoodsTable>> configuredRewards = rewardIndexes
                .Select(index => GetCurrentRewardGoods(rewards.RewardId[index]))
                .ToList();
            if (configuredRewards.Any(rewardGoods => rewardGoods.Count == 0))
            {
                return new GetNewPlayerRewardResponse { Code = 20026003 };
            }

            List<RewardApplicationResult> applications = new();
            for (int index = 0; index < rewardIndexes.Count; index++)
            {
                int rewardIndex = rewardIndexes[index];
                session.player.MissionProgress.NewPlayerRewardRecords.Add(rewards.Activeness[rewardIndex]);
                applications.Add(RewardHandler.ApplyRewards(configuredRewards[index], session));
            }
            session.player.MissionProgress.NewPlayerRewardRecords.Sort();
            Session.SaveAllParallel(
                session.inventory.Save,
                session.character.Save,
                session.player.Save);
            foreach (RewardApplicationResult application in applications)
                application.SendPushes(session);
            return new GetNewPlayerRewardResponse
            {
                Code = 0,
                RewardGoodsList = applications.SelectMany(application => application.RewardGoods).ToList()
            };
        }

        private static GetNewbieRewardResponse ClaimNewbieRewards(Session session)
        {
            if (!CurrentActivenessByType.Value.TryGetValue(4, out CurrentTaskActivenessTable? rewards))
            {
                return new GetNewbieRewardResponse { Code = 20026025 };
            }

            session.player.MissionProgress ??= new MissionProgressState();
            session.player.MissionProgress.NewbieRewardRecords ??= new();
            IReadOnlySet<int> noviceTaskIds = NoviceCurrentTaskIdSet.Value;
            int completedTaskCount = session.player.MissionProgress.ClaimedTaskIds
                .Concat(session.stage.FinishedTasks)
                .Where(noviceTaskIds.Contains)
                .Distinct()
                .Count();
            List<int> rewardIndexes = rewards.Activeness
                .Select((milestone, index) => (milestone, index))
                .Where(entry =>
                    entry.milestone <= completedTaskCount
                    && !session.player.MissionProgress.NewbieRewardRecords.Contains(entry.milestone))
                .Select(entry => entry.index)
                .ToList();
            if (rewardIndexes.Count == 0)
            {
                bool hasReachedMilestone = rewards.Activeness.Any(milestone => milestone <= completedTaskCount);
                return new GetNewbieRewardResponse { Code = hasReachedMilestone ? 20026024 : 20026027 };
            }
            if (rewardIndexes.Any(index => index >= rewards.RewardId.Count))
            {
                return new GetNewbieRewardResponse { Code = 20026025 };
            }

            List<List<RewardGoodsTable>> configuredRewards = rewardIndexes
                .Select(index => GetCurrentRewardGoods(rewards.RewardId[index]))
                .ToList();
            if (configuredRewards.Any(rewardGoods => rewardGoods.Count == 0))
            {
                return new GetNewbieRewardResponse { Code = 20026026 };
            }

            List<int> claimedMilestones = rewardIndexes.Select(index => rewards.Activeness[index]).ToList();
            List<RewardApplicationResult> applications = new();
            for (int index = 0; index < rewardIndexes.Count; index++)
            {
                session.player.MissionProgress.NewbieRewardRecords.Add(claimedMilestones[index]);
                applications.Add(RewardHandler.ApplyRewards(configuredRewards[index], session));
            }
            session.player.MissionProgress.NewbieRewardRecords.Sort();
            Session.SaveAllParallel(
                session.inventory.Save,
                session.character.Save,
                session.player.Save);
            foreach (RewardApplicationResult application in applications)
                application.SendPushes(session);
            return new GetNewbieRewardResponse
            {
                Code = 0,
                RewardGoodsList = applications.SelectMany(application => application.RewardGoods).ToList(),
                NewbieRecvProgress = claimedMilestones
            };
        }

        private static GetNewbieHonorRewardResponse ClaimNewbieHonorReward(Session session)
        {
            session.player.MissionProgress ??= new MissionProgressState();
            if (session.player.MissionProgress.NewbieHonorReward)
            {
                return new GetNewbieHonorRewardResponse { Code = 20026028 };
            }

            if (!CurrentActivenessByType.Value.TryGetValue(4, out CurrentTaskActivenessTable? rewards) || rewards.HonorRewardId <= 0)
            {
                return new GetNewbieHonorRewardResponse { Code = 20026026 };
            }

            HashSet<int> finishedTaskIds = session.player.MissionProgress.ClaimedTaskIds
                .Concat(session.stage.FinishedTasks)
                .ToHashSet();
            int[] noviceTaskIds = NoviceCurrentTaskIds.Value;
            bool allTasksFinished = noviceTaskIds.Length > 0 && noviceTaskIds.All(finishedTaskIds.Contains);
            bool allProgressRewardsClaimed = rewards.Activeness.All(session.player.MissionProgress.NewbieRewardRecords.Contains);
            if (!allTasksFinished || !allProgressRewardsClaimed)
            {
                return new GetNewbieHonorRewardResponse { Code = 20026029 };
            }

            List<RewardGoodsTable> configuredRewards = GetCurrentRewardGoods(rewards.HonorRewardId);
            if (configuredRewards.Count == 0)
            {
                return new GetNewbieHonorRewardResponse { Code = 20026026 };
            }

            session.player.MissionProgress.NewbieHonorReward = true;
            RewardApplicationResult application = RewardHandler.ApplyRewards(configuredRewards, session);
            Session.SaveAllParallel(
                session.inventory.Save,
                session.character.Save,
                session.player.Save);
            application.SendPushes(session);
            return new GetNewbieHonorRewardResponse
            {
                Code = 0,
                RewardGoodsList = application.RewardGoods
            };
        }

        [RequestPacketHandler("GetCourseRewardRequest")]
        public static void GetCourseRewardRequestHandler(Session session, Packet.Request packet)
        {
            var request = packet.Deserialize<GetCourseRewardRequest>();
            GetCourseRewardResponse response = ClaimCourseReward(session, request.StageId);
            session.SendResponse(response, packet.Id);
            if (response.Code is 0 or 20026014)
                GuideModule.CompleteOpenedGuideOnCourseClaim(session, checked((uint)request.StageId));
        }

        private static GetCourseRewardResponse ClaimCourseReward(Session session, int stageId)
        {
            if (!session.stage.Stages.TryGetValue(stageId, out StageDatum? stageData) || !stageData.Passed)
            {
                return new GetCourseRewardResponse { Code = 20026013 };
            }

            if (!CoursesByStageId.TryGetValue(stageId, out CourseTable? courseTable) || courseTable.RewardId <= 0)
            {
                return new GetCourseRewardResponse { Code = 20026013 };
            }

            List<RewardGoodsTable> rewardGoods = RewardHandler.GetRewardGoods(courseTable.RewardId);
            if (rewardGoods.Count == 0)
            {
                return new GetCourseRewardResponse { Code = 20026013 };
            }

            if (!session.stage.AddCourse((uint)stageId))
            {
                return new GetCourseRewardResponse { Code = 20026014 };
            }

            RewardApplicationResult application = RewardHandler.ApplyRewards(rewardGoods, session);
            Session.SaveAllParallel(
                session.inventory.Save,
                session.character.Save,
                session.stage.Save,
                application.DormFurnitureChanged || application.GatherRewardIds.Count > 0 || application.HeadPortraitData.Heads.Count > 0
                    ? session.player.Save
                    : null);
            application.SendPushes(session);

            return new GetCourseRewardResponse
            {
                Code = 0,
                RewardGoodsList = application.RewardGoods
            };
        }

        public static List<LoginTask> BuildStoryTaskData(Session session)
        {
            return BuildStoryTaskProgress(session).Select(ToLoginTask).ToList();
        }

        public static void SendStoryTaskSync(Session session)
        {
            List<SyncTask> tasks = BuildStoryTaskProgress(session).Select(ToSyncTask).ToList();
            session.SendPush(new NotifyTask
            {
                Tasks = new()
                {
                    Tasks = tasks
                }
            });
            RememberSentTasks(session, tasks);
        }

        public static void SendAffectionStoryTaskSync(Session session)
        {
            uint recordTime = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Dictionary<uint, Session.TaskSyncState>? lastSent = session.LastSentTasks;
            List<SyncTask> tasks = [];
            foreach (MissionTaskProgress p in BuildAffectionStoryTaskProgress(session))
            {
                var state = new Session.TaskSyncState(p.State, (uint)p.ConditionId, p.Value);
                if (lastSent is not null)
                {
                    if (lastSent.TryGetValue((uint)p.TaskId, out Session.TaskSyncState prev) && prev.Equals(state))
                        continue;
                    lastSent[(uint)p.TaskId] = state;
                }
                else if (p.State == TaskStateActive && p.Value == 0)
                {
                    continue;
                }
                tasks.Add(ToSyncTask(p, recordTime));
            }
            if (tasks.Count > 0)
                session.SendPush(new NotifyTask { Tasks = new() { Tasks = tasks } });
        }

        public static List<LoginTask> BuildTaskData(Session session) =>
            BuildTaskDataCore(session, filterClientDefaults: false);

        // The client's InitTaskData fills every Task.tab row absent from NotifyTaskData as Active/0 (Daily, Weekly and
        // InfestorWeekly excluded), so those rows carry no information: ~2,300 of 3,126 rows (~250 of 356 KB) for a level-4 account.
        // Anything with progress, a non-default state, a time stamp, or outside Task.tab (BigWorld, ...) is kept.
        internal static List<LoginTask> BuildLoginTasks(Session session) =>
            BuildTaskDataCore(session, filterClientDefaults: true);

        [ThreadStatic]
        private static HashSet<uint>? ScratchLoginExistingIds;

        private static List<LoginTask> BuildTaskDataCore(Session session, bool filterClientDefaults)
        {
            EnsureMissionResets(session);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            long nowUnix = now.ToUnixTimeSeconds();
            uint recordTime = (uint)nowUnix;
            IReadOnlySet<int> snapshotIds = SnapshotTaskIds.Value;
            IReadOnlySet<int> defaultEligible = ClientDefaultEligibleTaskIds.Value;
            HashSet<int> claimedSet = session.GetClaimedTaskIds();

            List<LoginTask> tasks = new(filterClientDefaults ? 900 : 3200);
            HashSet<uint> existingIds = ScratchLoginExistingIds ?? new HashSet<uint>(3200);
            ScratchLoginExistingIds = null;
            existingIds.Clear();
            Dictionary<uint, Session.TaskSyncState> lastSent = new(3200);
            Dictionary<int, (int Value, int State)> snapshot = new(1700);
            CurrentEvalContext ctx = CurrentEvalContext.Create();
            try
            {

            void AddStory(List<StoryTaskProgress> list)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    StoryTaskProgress p = list[i];
                    uint id = (uint)p.TaskId;
                    if (!existingIds.Add(id))
                        continue;
                    lastSent[id] = new Session.TaskSyncState(p.State, (uint)p.ConditionId, p.Value);
                    if (snapshotIds.Contains(p.TaskId))
                        snapshot[p.TaskId] = (p.Value, p.State);
                    if (!filterClientDefaults || !(p.State == TaskStateActive && p.Value == 0 && defaultEligible.Contains(p.TaskId)))
                        tasks.Add(ToLoginTask(p));
                }
            }

            void AddMission(IEnumerable<MissionTaskProgress> list)
            {
                foreach (MissionTaskProgress p in list)
                {
                    uint id = (uint)p.TaskId;
                    if (!existingIds.Add(id))
                        continue;
                    lastSent[id] = new Session.TaskSyncState(p.State, (uint)p.ConditionId, p.Value);
                    if (snapshotIds.Contains(p.TaskId))
                        snapshot[p.TaskId] = (p.Value, p.State);
                    if (!filterClientDefaults || !(p.State == TaskStateActive && p.Value == 0 && defaultEligible.Contains(p.TaskId)))
                        tasks.Add(ToLoginTask(p, recordTime));
                }
            }

            void AddLogin(IEnumerable<LoginTask> list)
            {
                foreach (LoginTask task in list)
                {
                    if (!existingIds.Add(task.Id))
                        continue;
                    lastSent[task.Id] = Session.TaskSyncState.FromLoginTask(task);
                    if (snapshotIds.Contains((int)task.Id) && task.Schedule.Count > 0)
                        snapshot[(int)task.Id] = (task.Schedule[0].Value, task.State);
                    if (!filterClientDefaults || !IsClientDefaultTask(task, defaultEligible))
                        tasks.Add(task);
                }
            }

            void AddSyncAsLogin(IEnumerable<SyncTask> list)
            {
                foreach (SyncTask task in list)
                {
                    if (!existingIds.Add(task.Id))
                        continue;
                    lastSent[task.Id] = Session.TaskSyncState.FromSyncTask(task);
                    if (snapshotIds.Contains((int)task.Id) && task.Schedule.Count > 0)
                        snapshot[(int)task.Id] = (task.Schedule[0].Value, task.State);
                    if (!filterClientDefaults || !IsClientDefaultSyncTask(task, defaultEligible))
                        tasks.Add(ConvertSyncToLoginTask(task));
                }
            }

            AddStory(BuildStoryTaskProgressCore(session, null, snapshotOnly: false, ref ctx));

            // Inline CurrentTask evaluation to avoid intermediate list and LoginTask allocations for client-default rows.
            CurrentTaskEntry[] currentEntries = CurrentTaskEntries.Value;
            for (int i = 0; i < currentEntries.Length; i++)
            {
                ref readonly CurrentTaskEntry entry = ref currentEntries[i];
                if (entry.Task.Type == WarZoneTaskType)
                {
                    if (!entry.IsActiveAt(nowUnix) || !ArenaModule.IsCurrentTask(session.player.SimulatedBattlefield, entry.Task.Id, nowUnix))
                        continue;
                }
                else if (!entry.IsVisibleAtLogin(nowUnix))
                {
                    continue;
                }
                uint id = (uint)entry.Task.Id;
                if (!existingIds.Add(id))
                    continue;
                (int conditionId, int value, int state) = EvaluateCurrentTask(session, in entry, now, nowUnix, claimedSet, ref ctx, knownActive: true);
                lastSent[id] = new Session.TaskSyncState(state, (uint)conditionId, value);
                if (snapshotIds.Contains(entry.Task.Id))
                    snapshot[entry.Task.Id] = (value, state);
                if (!filterClientDefaults || !(state == TaskStateActive && value == 0 && entry.IsClientDefaultEligible))
                    tasks.Add(ToLoginTask(new MissionTaskProgress(entry.Task.Id, conditionId, value, state), recordTime));
            }

            Func<int, bool> claimedLookup = claimedSet.Contains;
            AddMission(BuildLinkageDrawTaskProgress(session, claimedLookup));
            AddMission(BuildEnvelopeTaskProgress(session, claimedLookup));
            AddMission(BuildFangKuaiTaskProgress(session, claimedLookup));
            AddMission(BuildTransfiniteTowerTaskProgress(session, claimedLookup));
            AddMission(BuildCerberusGameTaskProgress(session, claimedLookup));
            AddMission(BuildSkyTowerLoginTasks(session));
            AddMission(BuildPunishaarTaskProgress(session, claimedLookup));
            AddMission(BuildReformTaskProgress(session, claimedLookup));
            AddMission(BuildEventTaskProgress(session, claimedLookup));
            AddMission(BuildDayTaskProgress(session, claimedLookup));
            AddMission(BuildLifeTreeTaskProgress(session));
            AddMission(BuildDormTaskProgress(session));
            AddMission(BuildTransfiniteTaskProgress(session));
            AddMission(BuildPassportTaskProgress(session));
            AddMission(BuildAccumulateExpendTaskProgress(session));
            AddMission(BuildGuildAchievementProgress(session, claimedLookup));
            AddMission(BuildAffectionStoryTaskProgress(session, claimedLookup));
            AddSyncAsLogin(GuildWarModule.BuildTaskData(session));
            AddMission(BuildBiancaTaskProgress(session.player.BiancaTheatre, claimedLookup));
            AddLogin(Theatre3Module.BuildTasks(session));
            AddLogin(TheatreModule.BuildTasks(session));
            AddLogin(Theatre4Module.BuildTasks(session));
            AddLogin(Theatre5Module.BuildTasks(session));
            AddLogin(Theatre6Module.BuildTasks(session));
            AddMission(BuildSameColorTaskProgress(session));
            AddMission(BuildMentorTaskProgress(session));
            AddSyncAsLogin(BigWorld.BigWorldTaskModule.BuildTasks(session));

            session.TaskSnapshotProgress = snapshot;
            session.LastSentTasks = lastSent;
            ComputeRosterHashes(session, out int charCount, out ulong charHash, out int partnerCount, out ulong partnerHash);
            session.MarkSnapshotTaskSyncInitialized(charCount, charHash, partnerCount, partnerHash, claimedSet.Count);
            return tasks;
            }
            finally
            {
                ctx.Release();
                existingIds.Clear();
                ScratchLoginExistingIds = existingIds;
            }
        }

        private static bool IsClientDefaultTask(LoginTask task, IReadOnlySet<int> defaultEligible)
        {
            if (task.State != TaskStateActive || task.ActivityId != 0 || task.ActivateTime != 0
                || !defaultEligible.Contains((int)task.Id))
                return false;
            List<LoginTaskSchedule> schedule = task.Schedule;
            for (int i = 0; i < schedule.Count; i++)
            {
                if (schedule[i].Value != 0)
                    return false;
            }
            return true;
        }

        private static bool IsClientDefaultSyncTask(SyncTask task, IReadOnlySet<int> defaultEligible)
        {
            if (task.State != TaskStateActive || task.ActivityId != 0 || task.ActivateTime != 0
                || !defaultEligible.Contains((int)task.Id))
                return false;
            List<SyncTaskSchedule> schedule = task.Schedule;
            for (int i = 0; i < schedule.Count; i++)
            {
                if (schedule[i].Value != 0)
                    return false;
            }
            return true;
        }

        private static LoginTask ConvertSyncToLoginTask(SyncTask task)
        {
            List<LoginTaskSchedule> schedule = new(task.Schedule.Count);
            for (int i = 0; i < task.Schedule.Count; i++)
                schedule.Add(new LoginTaskSchedule { Id = task.Schedule[i].Id, Value = task.Schedule[i].Value });
            return new LoginTask
            {
                Id = task.Id,
                State = task.State,
                RecordTime = task.RecordTime,
                ActivityId = task.ActivityId,
                ActivateTime = task.ActivateTime,
                Schedule = schedule
            };
        }

        private static SyncTask ConvertLoginToSyncTask(LoginTask task)
        {
            List<SyncTaskSchedule> schedule = new(task.Schedule.Count);
            for (int i = 0; i < task.Schedule.Count; i++)
                schedule.Add(new SyncTaskSchedule { Id = task.Schedule[i].Id, Value = task.Schedule[i].Value });
            return new SyncTask
            {
                Id = task.Id,
                State = task.State,
                RecordTime = task.RecordTime,
                ActivityId = task.ActivityId,
                ActivateTime = task.ActivateTime,
                Schedule = schedule
            };
        }

        // A reconnect keeps the client's task model (XLoginManager only re-handshakes), so the new session just rebuilds
        // its delta baselines instead of re-pushing the whole list.
        internal static void SeedTaskSnapshot(Session session) =>
            CollectTaskSyncDelta(session, seedOnly: true);

        public static void SendTaskSync(Session session)
        {
            List<SyncTask>? changed = CollectTaskSyncDelta(session, seedOnly: false);
            if (changed is { Count: > 0 })
                session.SendPush(new NotifyTask { Tasks = new() { Tasks = changed } });
        }

        private static List<SyncTask>? CollectTaskSyncDelta(Session session, bool seedOnly)
        {
            EnsureMissionResets(session);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            long nowUnix = now.ToUnixTimeSeconds();
            uint recordTime = (uint)nowUnix;
            IReadOnlySet<int> snapshotIds = SnapshotTaskIds.Value;
            HashSet<int> claimedSet = session.GetClaimedTaskIds();

            bool hasBaseline = !seedOnly && session.LastSentTasks is not null;
            Dictionary<uint, Session.TaskSyncState> lastSent = session.LastSentTasks ??= new Dictionary<uint, Session.TaskSyncState>(3200);
            Dictionary<int, (int Value, int State)> snapshot = session.TaskSnapshotProgress ??= new Dictionary<int, (int Value, int State)>(1200);
            HashSet<uint> seenIds = new(3200);
            List<SyncTask>? changed = seedOnly ? null : new List<SyncTask>(hasBaseline ? 16 : 3200);

            void ProcessStory(List<StoryTaskProgress> list)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    StoryTaskProgress p = list[i];
                    uint id = (uint)p.TaskId;
                    if (!seenIds.Add(id))
                        continue;
                    if (snapshotIds.Contains(p.TaskId))
                        snapshot[p.TaskId] = (p.Value, p.State);
                    var state = new Session.TaskSyncState(p.State, (uint)p.ConditionId, p.Value);
                    if (seedOnly)
                    {
                        lastSent[id] = state;
                        continue;
                    }
                    if (hasBaseline && lastSent.TryGetValue(id, out Session.TaskSyncState prev) && prev.Equals(state))
                        continue;
                    lastSent[id] = state;
                    changed!.Add(ToSyncTask(p));
                }
            }

            void ProcessMission(IEnumerable<MissionTaskProgress> list)
            {
                foreach (MissionTaskProgress p in list)
                {
                    uint id = (uint)p.TaskId;
                    if (!seenIds.Add(id))
                        continue;
                    if (snapshotIds.Contains(p.TaskId))
                        snapshot[p.TaskId] = (p.Value, p.State);
                    var state = new Session.TaskSyncState(p.State, (uint)p.ConditionId, p.Value);
                    if (seedOnly)
                    {
                        lastSent[id] = state;
                        continue;
                    }
                    if (hasBaseline && lastSent.TryGetValue(id, out Session.TaskSyncState prev) && prev.Equals(state))
                        continue;
                    lastSent[id] = state;
                    changed!.Add(ToSyncTask(p, recordTime));
                }
            }

            void ProcessSync(IEnumerable<SyncTask> list)
            {
                foreach (SyncTask task in list)
                {
                    if (!seenIds.Add(task.Id))
                        continue;
                    if (snapshotIds.Contains((int)task.Id) && task.Schedule.Count > 0)
                        snapshot[(int)task.Id] = (task.Schedule[0].Value, task.State);
                    var state = Session.TaskSyncState.FromSyncTask(task);
                    if (seedOnly)
                    {
                        lastSent[task.Id] = state;
                        continue;
                    }
                    if (hasBaseline && lastSent.TryGetValue(task.Id, out Session.TaskSyncState prev) && prev.Equals(state))
                        continue;
                    lastSent[task.Id] = state;
                    changed!.Add(task);
                }
            }

            void ProcessLogin(IEnumerable<LoginTask> list)
            {
                foreach (LoginTask task in list)
                {
                    if (!seenIds.Add(task.Id))
                        continue;
                    if (snapshotIds.Contains((int)task.Id) && task.Schedule.Count > 0)
                        snapshot[(int)task.Id] = (task.Schedule[0].Value, task.State);
                    var state = Session.TaskSyncState.FromLoginTask(task);
                    if (seedOnly)
                    {
                        lastSent[task.Id] = state;
                        continue;
                    }
                    if (hasBaseline && lastSent.TryGetValue(task.Id, out Session.TaskSyncState prev) && prev.Equals(state))
                        continue;
                    lastSent[task.Id] = state;
                    changed!.Add(ConvertLoginToSyncTask(task));
                }
            }

            ProcessStory(BuildStoryTaskProgress(session));
            ProcessMission(BuildDormTaskProgress(session, includeResets: !seedOnly));
            ProcessMission(BuildLifeTreeTaskProgress(session));

            CurrentTaskEntry[] currentEntries = CurrentTaskEntries.Value;
            CurrentEvalContext ctx = CurrentEvalContext.Create();
            try
            {
                for (int i = 0; i < currentEntries.Length; i++)
                {
                    ref readonly CurrentTaskEntry entry = ref currentEntries[i];
                    if (entry.Task.Type == WarZoneTaskType)
                    {
                        if (!entry.IsActiveAt(now) || !ArenaModule.IsCurrentTask(session.player.SimulatedBattlefield, entry.Task.Id, nowUnix))
                            continue;
                    }
                    else if (!entry.IsVisibleAtLogin(now))
                    {
                        continue;
                    }
                    uint id = (uint)entry.Task.Id;
                    if (!seenIds.Add(id))
                        continue;
                    (int conditionId, int value, int taskState) = EvaluateCurrentTask(session, in entry, now, nowUnix, claimedSet, ref ctx, knownActive: true);
                    if (snapshotIds.Contains(entry.Task.Id))
                        snapshot[entry.Task.Id] = (value, taskState);
                    var syncState = new Session.TaskSyncState(taskState, (uint)conditionId, value);
                    if (seedOnly)
                    {
                        lastSent[id] = syncState;
                        continue;
                    }
                    if (hasBaseline && lastSent.TryGetValue(id, out Session.TaskSyncState prev) && prev.Equals(syncState))
                        continue;
                    lastSent[id] = syncState;
                    changed!.Add(ToSyncTask(new MissionTaskProgress(entry.Task.Id, conditionId, value, taskState), recordTime));
                }
            }
            finally
            {
                ctx.Release();
            }

            Func<int, bool> claimedLookup = claimedSet.Contains;
            ProcessMission(BuildLinkageDrawTaskProgress(session, claimedLookup));
            ProcessMission(BuildEnvelopeTaskProgress(session, claimedLookup));
            ProcessMission(BuildFangKuaiTaskProgress(session, claimedLookup));
            ProcessMission(BuildTransfiniteTowerTaskProgress(session, claimedLookup));
            ProcessMission(BuildCerberusGameTaskProgress(session, claimedLookup));
            ProcessMission(BuildSkyTowerTaskProgress(session, claimedLookup));
            ProcessMission(BuildPunishaarTaskProgress(session, claimedLookup));
            ProcessMission(BuildReformTaskProgress(session, claimedLookup));
            ProcessMission(BuildEventTaskProgress(session, claimedLookup));
            ProcessMission(BuildDayTaskProgress(session, claimedLookup));
            ProcessMission(BuildPassportTaskProgress(session));
            ProcessMission(BuildAccumulateExpendTaskProgress(session));
            ProcessMission(BuildTransfiniteTaskProgress(session));
            ProcessMission(BuildGuildAchievementProgress(session, claimedLookup));
            ProcessMission(BuildAffectionStoryTaskProgress(session, claimedLookup));
            ProcessSync(GuildWarModule.BuildTaskData(session));
            ProcessMission(BuildBiancaTaskProgress(session.player.BiancaTheatre, claimedLookup));
            ProcessLogin(Theatre3Module.BuildTasks(session));
            ProcessLogin(TheatreModule.BuildTasks(session));
            ProcessSync(Theatre5Module.BuildTaskUpdates(new Theatre5Module.Mutation(session, newOperation: false)));
            ProcessSync(Theatre4Module.BuildTaskUpdates(new Theatre4Module.Mutation(session, newOperation: false)));
            ProcessSync(Theatre6Module.BuildTaskUpdates(new Theatre6Module.Mutation(session, newOperation: false)));
            ProcessMission(BuildSameColorTaskProgress(session));
            ProcessMission(BuildMentorTaskProgress(session));
            ProcessSync(BigWorld.BigWorldTaskModule.BuildTasks(session));

            return changed;
        }

        private static void RememberSentTasks(Session session, IReadOnlyList<SyncTask> tasks)
        {
            if (session.LastSentTasks is null)
                return;
            for (int i = 0; i < tasks.Count; i++)
            {
                SyncTask task = tasks[i];
                session.LastSentTasks[task.Id] = Session.TaskSyncState.FromSyncTask(task);
            }
        }

        private static void PushSyncTasksDelta(Session session, IEnumerable<SyncTask> tasks)
        {
            Dictionary<uint, Session.TaskSyncState>? lastSent = session.LastSentTasks;
            Dictionary<int, (int Value, int State)>? snapshot = session.TaskSnapshotProgress;
            IReadOnlySet<int> snapshotIds = SnapshotTaskIds.Value;
            List<SyncTask>? changed = null;
            foreach (SyncTask task in tasks)
            {
                if (snapshot is not null && snapshotIds.Contains((int)task.Id) && task.Schedule.Count > 0)
                    snapshot[(int)task.Id] = (task.Schedule[0].Value, task.State);
                var state = Session.TaskSyncState.FromSyncTask(task);
                if (lastSent is not null)
                {
                    if (lastSent.TryGetValue(task.Id, out Session.TaskSyncState prev) && prev.Equals(state))
                        continue;
                    lastSent[task.Id] = state;
                }
                (changed ??= []).Add(task);
            }
            if (changed is { Count: > 0 })
                session.SendPush(new NotifyTask { Tasks = new() { Tasks = changed } });
        }

        private static void PushLoginTasksDelta(Session session, IEnumerable<LoginTask> tasks)
        {
            Dictionary<uint, Session.TaskSyncState>? lastSent = session.LastSentTasks;
            Dictionary<int, (int Value, int State)>? snapshot = session.TaskSnapshotProgress;
            IReadOnlySet<int> snapshotIds = SnapshotTaskIds.Value;
            List<SyncTask>? changed = null;
            foreach (LoginTask task in tasks)
            {
                if (snapshot is not null && snapshotIds.Contains((int)task.Id) && task.Schedule.Count > 0)
                    snapshot[(int)task.Id] = (task.Schedule[0].Value, task.State);
                var state = Session.TaskSyncState.FromLoginTask(task);
                if (lastSent is not null)
                {
                    if (lastSent.TryGetValue(task.Id, out Session.TaskSyncState prev) && prev.Equals(state))
                        continue;
                    lastSent[task.Id] = state;
                }
                (changed ??= []).Add(ConvertLoginToSyncTask(task));
            }
            if (changed is { Count: > 0 })
                session.SendPush(new NotifyTask { Tasks = new() { Tasks = changed } });
        }

        private static void ComputeRosterHashes(Session session, out int charCount, out ulong charHash, out int partnerCount, out ulong partnerHash)
        {
            List<CharacterData> chars = session.character.Characters;
            charCount = chars.Count;
            ulong ch = 0;
            for (int i = 0; i < charCount; i++)
                ch += (ulong)chars[i].Id * 2654435761UL;
            charHash = ch;

            List<PartnerData> partners = session.character.Partners;
            partnerCount = partners.Count;
            ulong ph = 0;
            for (int i = 0; i < partnerCount; i++)
                ph += (ulong)partners[i].TemplateId * 2654435761UL;
            partnerHash = ph;
        }

        private static void EvaluateSnapshotEntry(
            Session session,
            in CurrentTaskEntry entry,
            DateTimeOffset now,
            long nowUnix,
            uint recordTime,
            HashSet<int> claimedSet,
            Dictionary<int, (int Value, int State)> snapshot,
            Dictionary<uint, Session.TaskSyncState>? lastSent,
            ref List<SyncTask>? changed,
            ref CurrentEvalContext ctx,
            bool skipVisibilityCheck)
        {
            int taskId = entry.Task.Id;
            bool hasPrev = snapshot.TryGetValue(taskId, out var previous);
            if (hasPrev && previous.State == TaskStateFinish && claimedSet.Contains(taskId))
                return;
            if (!skipVisibilityCheck && !entry.IsVisibleAtLogin(nowUnix))
                return;
            (int conditionId, int count, int state) = EvaluateCurrentTask(session, in entry, now, nowUnix, claimedSet, ref ctx, knownActive: true);
            (int Value, int State) value = (count, state);
            if (hasPrev && previous == value)
                return;
            snapshot[taskId] = value;
            if (lastSent is not null)
                lastSent[(uint)taskId] = new Session.TaskSyncState(state, (uint)conditionId, count);
            (changed ??= []).Add(ToSyncTask(new MissionTaskProgress(taskId, conditionId, count, state), recordTime));
        }

        private static ulong Mix64(ulong acc, ulong v)
        {
            acc ^= v + 0x9E3779B97F4A7C15UL + (acc << 6) + (acc >> 2);
            return acc;
        }

        private static (ulong H1, ulong H2) ComputeSnapshotStateFingerprint(Session session, DateTimeOffset now, out int guildLevel, out long coinBalance)
        {
            ulong h1 = 0xCBF29CE484222325UL;
            ulong h2 = 0x84222325CBF29CE4UL;

            Player player = session.player;
            PlayerData pd = player.PlayerData;
            h1 = Mix64(h1, (ulong)pd.Level);
            h2 = Mix64(h2, (ulong)pd.NewPlayerTaskActiveDay);

            // Claimed tasks & condition counters
            MissionProgressState mp = player.MissionProgress;
            List<int> claimed = mp.ClaimedTaskIds;
            h1 = Mix64(h1, (ulong)claimed.Count);
            ulong claimedSum = 0, claimedXor = 0;
            for (int i = 0; i < claimed.Count; i++)
            {
                ulong v = (ulong)(uint)claimed[i] * 0xBF58476D1CE4E5B9UL;
                claimedSum += v;
                claimedXor ^= v;
            }
            h1 = Mix64(h1, claimedSum);
            h2 = Mix64(h2, claimedXor);

            Dictionary<int, int> counters = mp.ConditionCounters;
            h2 = Mix64(h2, (ulong)counters.Count);
            if (counters.Count > 0)
            {
                ulong cSum = 0, cXor = 0;
                foreach (var kv in counters)
                {
                    ulong v = ((ulong)(uint)kv.Key << 32 | (uint)kv.Value) * 0x94D049BB133111EBUL;
                    cSum += v;
                    cXor ^= v;
                }
                h1 = Mix64(h1, cSum);
                h2 = Mix64(h2, cXor);
            }

            // Battlefield state
            SimulatedBattlefieldState? bf = player.SimulatedBattlefield;
            if (bf is not null)
            {
                h1 = Mix64(h1, (bf.ArenaJoined ? 1UL : 0UL) | ((ulong)(uint)bf.ArenaJoinActivity << 1) | ((ulong)(uint)bf.ArenaActivityNo << 33));
                h2 = Mix64(h2, (ulong)bf.ArenaPoint ^ ((ulong)(uint)bf.BossActivityNo << 32) ^ (ulong)bf.BossTotalScore);
            }

            // EquipGuide, Assign, Course, FangKuai
            EquipGuideData eg = player.EquipGuideData;
            if (eg is not null)
            {
                h1 = Mix64(h1, ((ulong)(uint)eg.TargetId << 32) | (uint)eg.CharacterId);
                List<int> ft = eg.FinishedTargets;
                h2 = Mix64(h2, (ulong)ft.Count);
                for (int i = 0; i < ft.Count; i++)
                    h2 = Mix64(h2, (ulong)(uint)ft[i]);
            }
            List<AssignChapterState>? assignChapters = player.Assign?.Chapters;
            if (assignChapters is { Count: > 0 })
            {
                h1 = Mix64(h1, (ulong)assignChapters.Count);
                for (int i = 0; i < assignChapters.Count; i++)
                    h1 = Mix64(h1, ((ulong)(uint)assignChapters[i].ChapterId << 32) | (uint)assignChapters[i].CharacterId);
            }
            List<CourseStageState>? courseStages = player.Course?.Stages;
            if (courseStages is { Count: > 0 })
            {
                h2 = Mix64(h2, (ulong)courseStages.Count);
                for (int i = 0; i < courseStages.Count; i++)
                    h2 = Mix64(h2, ((ulong)(uint)courseStages[i].Id << 32) | (uint)courseStages[i].StarsFlag);
            }
            List<int>? fangKuaiStages = player.FangKuai?.PlayedStageIds;
            if (fangKuaiStages is { Count: > 0 })
            {
                h1 = Mix64(h1, (ulong)fangKuaiStages.Count);
                for (int i = 0; i < fangKuaiStages.Count; i++)
                    h1 = Mix64(h1, (ulong)(uint)fangKuaiStages[i]);
            }

            // Coin balance (O(1) via inventory index)
            coinBalance = session.inventory.CombinedCount(Inventory.Coin, now);
            h1 = Mix64(h1, (ulong)coinBalance);

            // Stage progress & finished story tasks
            Stage stage = session.stage;
            h2 = Mix64(h2, (ulong)stage.Stages.Count);
            if (stage.Stages.Count > 0)
            {
                ulong sSum = 0, sXor = 0;
                foreach (StageDatum sd in stage.Stages.Values)
                {
                    ulong v = (((ulong)sd.StageId << 16) | (sd.Passed ? 0x8000UL : 0UL) | ((ulong)sd.StarsMark & 0x7FFFUL)) * 0xBF58476D1CE4E5B9UL;
                    sSum += v;
                    sXor ^= v;
                }
                h1 = Mix64(h1, sSum);
                h2 = Mix64(h2, sXor);
            }
            List<int> finishedStory = stage.FinishedTasks;
            h1 = Mix64(h1, (ulong)finishedStory.Count);
            for (int i = 0; i < finishedStory.Count; i++)
                h2 = Mix64(h2, (ulong)(uint)finishedStory[i]);

            // Characters, Equips, Partners, Fashions
            Character chState = session.character;
            h2 = Mix64(h2, (ulong)chState.Fashions.Count);

            List<CharacterData> chars = chState.Characters;
            h1 = Mix64(h1, (ulong)chars.Count);
            for (int i = 0; i < chars.Count; i++)
            {
                CharacterData c = chars[i];
                ulong cf = ((ulong)c.Id << 32) | ((ulong)(uint)c.Level << 20) | ((ulong)(uint)c.Quality << 16)
                    | ((ulong)(uint)c.Grade << 12) | ((ulong)(uint)c.TrustLv << 6) | ((ulong)(uint)c.LiberateLv & 0x3FUL);
                h1 = Mix64(h1, cf);
                h2 = Mix64(h2, (ulong)(uint)c.Star);
                List<CharacterSkill> skills = c.SkillList;
                for (int j = 0; j < skills.Count; j++)
                    h2 = Mix64(h2, ((ulong)skills[j].Id << 16) | (uint)skills[j].Level);
                List<CharacterSkill> enhSkills = c.EnhanceSkillList;
                for (int j = 0; j < enhSkills.Count; j++)
                    h1 = Mix64(h1, ((ulong)enhSkills[j].Id << 16) | (uint)enhSkills[j].Level);
            }

            List<EquipData> equips = chState.Equips;
            h2 = Mix64(h2, (ulong)equips.Count);
            for (int i = 0; i < equips.Count; i++)
            {
                EquipData e = equips[i];
                h1 = Mix64(h1, ((ulong)e.TemplateId << 32) | (uint)e.CharacterId);
                h2 = Mix64(h2, ((ulong)(uint)e.Level << 16) | ((ulong)(uint)e.Breakthrough << 1) | (e.IsRecycle ? 1UL : 0UL));
                if (e.ResonanceInfo is { Count: > 0 } resList)
                {
                    for (int r = 0; r < resList.Count; r++)
                    {
                        ResonanceInfo ri = resList[r];
                        h2 = Mix64(h2, ((ulong)(uint)ri.TemplateId << 32) | (uint)ri.CharacterId);
                        h1 = Mix64(h1, ((ulong)(uint)ri.Type << 8) | (uint)ri.Slot);
                    }
                }
                if (e.AwakeSlotList is { Count: > 0 } awakes)
                {
                    h2 = Mix64(h2, (ulong)awakes.Count * 0x9E37UL);
                    for (int a = 0; a < awakes.Count; a++)
                        h1 = Mix64(h1, (ulong)(uint)Convert.ToInt32((object)awakes[a], System.Globalization.CultureInfo.InvariantCulture));
                }
                if (e.WeaponOverrunData is { } ov)
                    h2 = Mix64(h2, ((ulong)(uint)ov.Level << 32) | (uint)ov.ChoseSuit);
            }

            List<PartnerData> partners = chState.Partners;
            h1 = Mix64(h1, (ulong)partners.Count);
            for (int i = 0; i < partners.Count; i++)
            {
                PartnerData p = partners[i];
                h2 = Mix64(h2, ((ulong)p.TemplateId << 32) | (uint)p.CharacterId);
                h1 = Mix64(h1, ((ulong)(uint)p.Quality << 24) | ((ulong)(uint)p.BreakThrough << 16) | (uint)p.Level);
                var pSkills = p.SkillList;
                for (int s = 0; s < pSkills.Count; s++)
                    h1 = Mix64(h1, ((ulong)(uint)pSkills[s].Type << 16) | (uint)pSkills[s].Level);
            }

            // Guild level (O(1) via GuildModule membership cache)
            guildLevel = GuildModule.FindMembership(pd.Id) is { } guild
                && GuildModule.Rank(guild, pd.Id) is >= 1 and <= 4
                ? guild.Level
                : 0;
            h2 = Mix64(h2, (ulong)(uint)guildLevel);

            return (h1, h2);
        }

        internal static void SendSnapshotTaskSync(Session session)
        {
            if (session.player is null || session.character is null || session.inventory is null || session.stage is null
                || session.TaskSnapshotProgress is null)
                return;
            // A rejected task intent must not consume its owner's pending claim in the post-request snapshot pass.
            if (session.player.BiancaTheatre.PendingMutation?.ResponseName is nameof(FinishTaskResponse) or nameof(FinishMultiTaskResponse)
                || session.player.Theatre3.PendingMutation?.ResponseName is nameof(FinishTaskResponse) or nameof(FinishMultiTaskResponse)
                || session.player.Theatre5.PendingMutation is not null
                || session.player.Theatre.PendingMutation?.ResponseName is nameof(FinishTaskResponse) or nameof(FinishMultiTaskResponse) or nameof(BuyResponse))
                return;
            EnsureMissionResets(session);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            long nowUnix = now.ToUnixTimeSeconds();
            uint recordTime = (uint)nowUnix;
            Dictionary<int, (int Value, int State)> snapshot = session.TaskSnapshotProgress;
            Dictionary<uint, Session.TaskSyncState>? lastSent = session.LastSentTasks;

            // Exact state fingerprint fast path: skip evaluating unchanged snapshot tasks when all backing inputs match.
            (ulong fp1, ulong fp2) = ComputeSnapshotStateFingerprint(session, now, out int guildLevel, out long coinBalance);
            if (session.SnapshotSyncReady && session.SnapshotFingerprintValid
                && session.SnapshotFingerprint1 == fp1 && session.SnapshotFingerprint2 == fp2
                && ActivityScheduleService.TestEntries.Count == 0)
            {
                if (nowUnix == session.SnapshotFingerprintNowUnix)
                    return;

                // Only time-bounded snapshot entries can change when state is identical and clock advanced.
                CurrentTaskEntry[] timeBounded = SnapshotPartitions.Value.TimeBoundedEntries;
                if (timeBounded.Length > 0)
                {
                    HashSet<int> tbClaimed = session.GetClaimedTaskIds();
                    List<SyncTask>? tbChanged = null;
                    CurrentEvalContext tbCtx = CurrentEvalContext.Create();
                    tbCtx.GuildLevel = guildLevel;
                    tbCtx.CoinBalance = coinBalance;
                    try
                    {
                        for (int i = 0; i < timeBounded.Length; i++)
                            EvaluateSnapshotEntry(session, in timeBounded[i], now, nowUnix, recordTime, tbClaimed, snapshot, lastSent, ref tbChanged, ref tbCtx, skipVisibilityCheck: false);
                    }
                    finally
                    {
                        tbCtx.Release();
                    }
                    if (tbChanged is not null)
                        session.SendPush(new NotifyTask { Tasks = new() { Tasks = tbChanged } });
                }
                session.SnapshotFingerprintNowUnix = nowUnix;
                return;
            }

            List<SyncTask>? changed = null;
            HashSet<int> claimedSet = session.GetClaimedTaskIds();
            ComputeRosterHashes(session, out int charCount, out ulong charHash, out int partnerCount, out ulong partnerHash);
            bool canUsePartitioned = session.SnapshotSyncReady
                && claimedSet.Count == session.SnapshotSyncClaimedCount
                && charCount == session.SnapshotSyncOwnedCharCount && charHash == session.SnapshotSyncCharHash
                && partnerCount == session.SnapshotSyncOwnedPartnerCount && partnerHash == session.SnapshotSyncPartnerHash;

            CurrentEvalContext ctx = CurrentEvalContext.Create();
            ctx.GuildLevel = guildLevel;
            ctx.CoinBalance = coinBalance;
            try
            {
                if (canUsePartitioned)
                {
                    SnapshotPartitionIndex partitions = SnapshotPartitions.Value;
                    CurrentTaskEntry[] other = partitions.OtherEntries;
                    for (int i = 0; i < other.Length; i++)
                        EvaluateSnapshotEntry(session, in other[i], now, nowUnix, recordTime, claimedSet, snapshot, lastSent, ref changed, ref ctx, skipVisibilityCheck: false);

                    List<CharacterData> chars = session.character.Characters;
                    Dictionary<int, CurrentTaskEntry[]> byChar = partitions.ByCharacterId;
                    for (int c = 0; c < chars.Count; c++)
                    {
                        CharacterData ch = chars[c];
                        if (!byChar.TryGetValue((int)ch.Id, out CurrentTaskEntry[]? charEntries))
                            continue;
                        for (int i = 0; i < charEntries.Length; i++)
                        {
                            ref readonly CurrentTaskEntry entry = ref charEntries[i];
                            int taskId = entry.Task.Id;
                            bool hasPrev = snapshot.TryGetValue(taskId, out var previous);
                            if (hasPrev && previous.State == TaskStateFinish && claimedSet.Contains(taskId))
                                continue;
                            CurrentConditionTable cond = entry.Condition!;
                            List<int> p = cond.Params;
                            int count = cond.Type switch
                            {
                                13101 => ch.Quality >= p[1] && ch.Level >= p[2]
                                    && (p.Count < 4 || ch.Grade >= p[3])
                                    && (p.Count < 5 || p[4] <= 0 || ctx.GetCharacterPower(session, ch) >= p[4]) ? 1 : 0,
                                13104 => ch.TrustLv >= p[1] ? 1 : 0,
                                13106 => ch.Quality >= p[0] ? 1 : 0,
                                13107 => ch.LiberateLv >= p[0] ? 1 : 0,
                                _ => 0
                            };
                            count = Math.Min(count, entry.Task.Result);
                            bool prereq = !entry.HasPreTaskInCurrent || claimedSet.Contains(entry.Task.PreTaskId);
                            int state = claimedSet.Contains(taskId)
                                ? TaskStateFinish
                                : prereq && count >= entry.Task.Result ? TaskStateAchieved : TaskStateActive;
                            (int Value, int State) value = (count, state);
                            if (hasPrev && previous == value)
                                continue;
                            snapshot[taskId] = value;
                            if (lastSent is not null)
                                lastSent[(uint)taskId] = new Session.TaskSyncState(state, (uint)cond.Id, count);
                            (changed ??= []).Add(ToSyncTask(new MissionTaskProgress(taskId, cond.Id, count, state), recordTime));
                        }
                    }

                    List<PartnerData> partners = session.character.Partners;
                    if (partners.Count > 0)
                    {
                        Dictionary<int, CurrentTaskEntry[]> byPartner = partitions.ByPartnerId;
                        for (int pIdx = 0; pIdx < partners.Count; pIdx++)
                        {
                            int tid = (int)partners[pIdx].TemplateId;
                            if (!byPartner.TryGetValue(tid, out CurrentTaskEntry[]? partnerEntries))
                                continue;
                            for (int i = 0; i < partnerEntries.Length; i++)
                                EvaluateSnapshotEntry(session, in partnerEntries[i], now, nowUnix, recordTime, claimedSet, snapshot, lastSent, ref changed, ref ctx, skipVisibilityCheck: true);
                        }
                    }

                    session.MarkSnapshotTaskSyncInitialized(charCount, charHash, partnerCount, partnerHash, claimedSet.Count);
                }
                else
                {
                    CurrentTaskEntry[] entries = SnapshotTaskEntries.Value;
                    for (int i = 0; i < entries.Length; i++)
                        EvaluateSnapshotEntry(session, in entries[i], now, nowUnix, recordTime, claimedSet, snapshot, lastSent, ref changed, ref ctx, skipVisibilityCheck: false);
                    session.MarkSnapshotTaskSyncInitialized(charCount, charHash, partnerCount, partnerHash, claimedSet.Count);
                }

                if (lastSent is not null)
                    SyncSnapshotStoryTasks(session, lastSent, ref changed, ref ctx);
                session.RecordSnapshotFingerprint(fp1, fp2, nowUnix);
            }
            finally
            {
                ctx.Release();
            }
            if (changed is not null)
                session.SendPush(new NotifyTask { Tasks = new() { Tasks = changed } });
        }

        private static void RememberSnapshotTaskProgress(Session session, IEnumerable<MissionTaskProgress> progress)
        {
            if (session.TaskSnapshotProgress is null)
                return;
            IReadOnlySet<int> snapshotIds = SnapshotTaskIds.Value;
            foreach (MissionTaskProgress task in progress)
                if (snapshotIds.Contains(task.TaskId))
                    session.TaskSnapshotProgress[task.TaskId] = (task.Value, task.State);
        }

        public static void SendCurrentTaskBatch(Session session, IReadOnlyCollection<int> taskIds)
        {
            EnsureMissionResets(session);
            HashSet<int> selectedIds = taskIds.ToHashSet();
            IReadOnlyDictionary<int, CurrentTaskEntry> entriesById = CurrentTaskEntriesById.Value;
            List<CurrentTaskEntry> matchedTasks = new(selectedIds.Count);
            foreach (int taskId in selectedIds)
            {
                if (entriesById.TryGetValue(taskId, out CurrentTaskEntry entry))
                    matchedTasks.Add(entry);
            }
            if (matchedTasks.Count > 1)
                matchedTasks.Sort(static (a, b) => b.Task.Priority.CompareTo(a.Task.Priority));

            DateTimeOffset now = DateTimeOffset.UtcNow;
            long nowUnix = now.ToUnixTimeSeconds();
            uint recordTime = (uint)nowUnix;
            HashSet<int> claimedSet = session.GetClaimedTaskIds();
            CurrentEvalContext ctx = CurrentEvalContext.Create();
            List<MissionTaskProgress> progress = new(selectedIds.Count);
            HashSet<int> catalogIds = new(matchedTasks.Count);
            try
            {
                for (int i = 0; i < matchedTasks.Count; i++)
                {
                    CurrentTaskEntry entry = matchedTasks[i];
                    (int conditionId, int value, int state) = EvaluateCurrentTask(session, in entry, now, nowUnix, claimedSet, ref ctx);
                    progress.Add(new MissionTaskProgress(entry.Task.Id, conditionId, value, state));
                    catalogIds.Add(entry.Task.Id);
                }
            }
            finally
            {
                ctx.Release();
            }
            foreach (int taskId in taskIds)
            {
                if (!catalogIds.Contains(taskId) && !Theatre6Module.IsMetaTask(taskId) && !BigWorld.BigWorldTaskModule.IsTask(taskId))
                    progress.Add(new MissionTaskProgress(taskId, taskId, 0, TaskStateActive));
            }
            List<SyncTask> syncTasks = new(progress.Count);
            for (int i = 0; i < progress.Count; i++)
                syncTasks.Add(ToSyncTask(progress[i], recordTime));
            syncTasks.AddRange(BigWorld.BigWorldTaskModule.BuildTasks(session, taskIds));
            session.SendPush(new NotifyTask
            {
                Tasks = new()
                {
                    Tasks = syncTasks
                }
            });
            RememberSnapshotTaskProgress(session, progress);
            RememberSentTasks(session, syncTasks);
        }
        private static List<MissionTaskProgress> BuildBiancaTaskProgress(BiancaTheatreState state, Func<int, bool> claimed) =>
            BiancaTheatreModule.MetaTasks().Select(task =>
            {
                int target = task.Result ?? 1;
                int value = Math.Min(state.TaskProgress.GetValueOrDefault(task.Condition), target);
                return new MissionTaskProgress(task.Id, task.Condition, value,
                    claimed(task.Id) ? TaskStateFinish : value >= target ? TaskStateAchieved : TaskStateActive);
            }).ToList();

        internal static NotifyTask BuildBiancaTaskSync(BiancaTheatreState state, Func<int, bool> claimed) =>
            new() { Tasks = new() { Tasks = BuildBiancaTaskProgress(state, claimed).Select(ToSyncTask).ToList() } };

        private static bool IsDormTask(int taskId) =>
            TaskRowsById.Value.TryGetValue(taskId, out TaskTable? task) && IsDormTask(task);
        private static bool IsDormTask(TaskTable task) =>
            task.Type is DormNormalTaskType or DormDailyTaskType || task.Suffix == "Dormitory";

        private static void AddDependentDormParentTaskIds(HashSet<int> taskIds)
        {
            if (taskIds.Count == 0)
                return;
            IReadOnlyDictionary<int, ConditionTable> conditions = ConditionsById;
            TaskTable[] dormTasks = DormTasks.Value;
            for (int i = 0; i < dormTasks.Length; i++)
            {
                TaskTable parent = dormTasks[i];
                if (!conditions.TryGetValue(parent.Condition, out ConditionTable? condition) || condition.Type != 17203)
                    continue;
                for (int j = 1; j < condition.Params.Count; j++)
                {
                    if (taskIds.Contains(condition.Params[j]))
                    {
                        taskIds.Add(parent.Id);
                        break;
                    }
                }
            }
        }

        private static void SendDormTaskBatch(Session session, IReadOnlyCollection<int> taskIds)
        {
            HashSet<int> selectedIds = taskIds.ToHashSet();
            AddDependentDormParentTaskIds(selectedIds);
            List<SyncTask> tasks = BuildDormTaskProgress(session)
                .Where(task => selectedIds.Contains(task.TaskId))
                .Select(ToSyncTask)
                .ToList();
            session.SendPush(new NotifyTask
            {
                Tasks = new()
                {
                    Tasks = tasks
                }
            });
            RememberSentTasks(session, tasks);
        }
        // Circuit Connect (SameColorGame) tasks: authored rows 90970-90990. The mode module owns
        // activity availability, run totals and claim keys; this only projects them onto the shared
        // task wire. Claimed rows stay finished and are not touched by mission-period rollovers.
        private static readonly Lazy<IReadOnlyDictionary<int, TaskTable>> TaskRowsById = new(() =>
            TableReaderV2.Parse<TaskTable>().ToDictionary(task => task.Id));

        // Authored Circuit condition 69005 stores [bossId, grade]: its target is the grade parameter
        // and the published value is the achieved grade (the observed wire row published Value 11 for
        // S, not a boolean). Score condition 69002 publishes the accumulated total against Task.Result.
        private const int SameColorGradeConditionType = 69005;

        private static TaskTable? SameColorTaskRow(int taskId) =>
            SameColorGameModule.GetTaskIds().Contains(taskId)
                && TaskRowsById.Value.TryGetValue(taskId, out TaskTable? task)
                ? task
                : null;

        private static long SameColorTaskTarget(TaskTable task, ConditionTable? condition) =>
            condition is { Type: int conditionType } && conditionType == SameColorGradeConditionType
                && condition.Params.Count > 1
                ? condition.Params[1]
                : task.Result ?? 1;

        private static ConditionTable? SameColorTaskCondition(TaskTable task) =>
            ConditionsById.GetValueOrDefault(task.Condition);

        private static int SameColorTaskValue(Player player, ConditionTable? condition) =>
            condition is { Type: int conditionType }
                ? checked((int)Math.Clamp(
                    SameColorGameModule.GetConditionProgress(player, conditionType, condition.Params),
                    0, int.MaxValue))
                : 0;

        private static List<MissionTaskProgress> BuildMentorTaskProgress(Session session)
        {
            TaskTable[] mentorTasks = MentorTasks.Value;
            List<MissionTaskProgress> progress = new(mentorTasks.Length);
            for (int i = 0; i < mentorTasks.Length; i++)
            {
                TaskTable task = mentorTasks[i];
                (int condId, int value, int state) = MentorModule.EvaluateMentorTaskForPlayer(session.player, task.Id);
                progress.Add(new MissionTaskProgress(task.Id, condId, value, state));
            }
            return progress;
        }

        private static List<MissionTaskProgress> BuildSameColorTaskProgress(Session session)
        {
            HashSet<int> claimed = session.GetClaimedTaskIds();
            List<MissionTaskProgress> progress = [];
            foreach (int taskId in SameColorGameModule.GetTaskIds().OrderBy(taskId => taskId))
            {
                TaskTable? task = SameColorTaskRow(taskId);
                if (task is null || !SameColorGameModule.IsTaskAvailable(session.player, taskId))
                    continue;
                ConditionTable? condition = SameColorTaskCondition(task);
                int value = SameColorTaskValue(session.player, condition);
                int state = claimed.Contains(taskId)
                    ? TaskStateFinish
                    : value >= SameColorTaskTarget(task, condition) ? TaskStateAchieved : TaskStateActive;
                progress.Add(new MissionTaskProgress(taskId, task.Condition, value, state));
            }
            return progress;
        }

        internal static NotifyTask? RecordTransfiniteConfirmedProgress(Session session, int stageGroupId, int stageId, int spendTime, int? timeLimit, int winStreak)
        {
            List<TaskTable> tasks = TransfiniteTasks(session);
            HashSet<int> changedConditions = [];
            foreach (CurrentConditionTable condition in CurrentConditionsById.Value.Values
                .Where(condition => condition.Type == 103002 && condition.Params.Count == 1))
            {
                int current = session.player.MissionProgress.ConditionCounters.GetValueOrDefault(condition.Id);
                int value = Math.Max(current, Math.Min(winStreak, condition.Params[0]));
                if (value == current)
                    continue;
                session.player.MissionProgress.ConditionCounters[condition.Id] = value;
                changedConditions.Add(condition.Id);
            }
            // Challenge tasks are typed by their condition, not their target: 103003 counts rounds cleared within the
            // stage time limit, 103002 is the win streak (Eternal Observation targets 14, Eternal Observation II 15).
            Dictionary<int, int> conditionTypes = TableReaderV2.Parse<AscNet.Table.V2.share.task.ConditionTable>()
                .GroupBy(condition => condition.Id).ToDictionary(group => group.Key, group => group.First().Type ?? 0);
            foreach (TaskTable task in tasks.Where(task => task.Type == 79))
            {
                int target = task.Result ?? 1;
                int current = session.player.MissionProgress.ConditionCounters.GetValueOrDefault(task.Condition);
                int value = conditionTypes.GetValueOrDefault(task.Condition) switch
                {
                    103003 when timeLimit is > 0 && spendTime < timeLimit => Math.Min(target, checked(current + 1)),
                    103002 => Math.Max(current, Math.Min(winStreak, target)),
                    _ => current
                };
                if (value != current)
                {
                    session.player.MissionProgress.ConditionCounters[task.Condition] = value;
                    changedConditions.Add(task.Condition);
                }
            }
            HashSet<int> achievementTaskGroupIds = TransfiniteAchievements(session.player.Transfinite?.RegionId ?? 0, new HashSet<int> { stageGroupId })
                .Select(achievement => achievement.Id)
                .ToHashSet();
            HashSet<int> achievementTaskIds = TableReaderV2.Parse<TransfiniteTaskGroupTable>()
                .Where(group => achievementTaskGroupIds.Contains(group.Id))
                .SelectMany(group => group.TaskIds)
                .ToHashSet();
            HashSet<int> taskConditions = tasks
                .Where(task => achievementTaskIds.Contains(task.Id))
                .Select(task => task.Condition)
                .ToHashSet();
            foreach (ConditionTable condition in TableReaderV2.Parse<ConditionTable>()
                         .Where(condition => taskConditions.Contains(condition.Id)
                             && condition.Type == 103000
                             && condition.Params.Skip(1).Contains(stageId)))
            {
                session.player.MissionProgress.ConditionCounters[condition.Id] =
                    checked(session.player.MissionProgress.ConditionCounters.GetValueOrDefault(condition.Id) + 1);
                changedConditions.Add(condition.Id);
            }
            return changedConditions.Count == 0 ? null : new NotifyTask
            {
                Tasks = new()
                {
                    Tasks = BuildTransfiniteTaskProgress(session)
                        .Concat(BuildCurrentTaskProgress(session, loginOnly: true, conditionTypes: new HashSet<int> { 103002 }))
                        .Where(task => changedConditions.Contains(task.ConditionId))
                        .Select(ToSyncTask)
                        .ToList()
                }
            };
        }
        private static readonly Lazy<List<AccumulateExpendActivityTable>> AccumulateExpendActivities = new(() =>
            TableReaderV2.Parse<AccumulateExpendActivityTable>());
        private static readonly Lazy<IReadOnlyDictionary<int, int[]>> AccumulateExpendTaskIdsByActivity = new(() =>
            TableReaderV2.Parse<AccumulateExpendRewardTable>()
                .GroupBy(row => row.ActivityId)
                .ToDictionary(group => group.Key, group => group.Select(row => row.TaskId).Distinct().ToArray()));

        private static int GetActiveAccumulateExpendActivityId(DateTimeOffset now) =>
            AccumulateExpendActivities.Value
                .Where(row => row.TimeId > 0 && ActivityScheduleService.IsOpen(row.TimeId, now))
                .OrderByDescending(row => row.Id)
                .FirstOrDefault()?.Id ?? 0;

        private static bool IsActiveAccumulateExpendTask(int taskId, DateTimeOffset now)
        {
            int activityId = GetActiveAccumulateExpendActivityId(now);
            return activityId > 0
                && AccumulateExpendTaskIdsByActivity.Value.TryGetValue(activityId, out int[]? taskIds)
                && Array.IndexOf(taskIds, taskId) >= 0;
        }

        private static List<MissionTaskProgress> BuildAccumulateExpendTaskProgress(Session session)
        {
            int activityId = GetActiveAccumulateExpendActivityId(ProgressClock());
            if (activityId <= 0
                || !AccumulateExpendTaskIdsByActivity.Value.TryGetValue(activityId, out int[]? taskIds)
                || taskIds.Length == 0
                || !TasksByType.TryGetValue(84, out IReadOnlyList<TaskTable>? expendTasks))
                return [];
            HashSet<int> activeIds = taskIds.ToHashSet();
            HashSet<int> claimed = session.GetClaimedTaskIds();
            Dictionary<int, int> counters = session.player.MissionProgress.ConditionCounters;
            List<MissionTaskProgress> result = new(activeIds.Count);
            for (int i = 0; i < expendTasks.Count; i++)
            {
                TaskTable task = expendTasks[i];
                if (!activeIds.Contains(task.Id))
                    continue;
                int target = Math.Max(1, task.Result ?? 1);
                int value = Math.Min(target, counters.GetValueOrDefault(task.Condition));
                int state = claimed.Contains(task.Id)
                    ? TaskStateFinish
                    : value >= target ? TaskStateAchieved : TaskStateActive;
                result.Add(new MissionTaskProgress(task.Id, task.Condition, value, state));
            }
            return result;
        }

        private static List<MissionTaskProgress> BuildPassportTaskProgress(Session session)
        {
            HashSet<int>? activeTaskIds = PassportModule.TryGetActivePassportTaskIds(session, DateTimeOffset.UtcNow);
            if (activeTaskIds is null || activeTaskIds.Count == 0
                || !TasksByType.TryGetValue(51, out IReadOnlyList<TaskTable>? passportTasks))
                return [];
            HashSet<int> claimed = session.GetClaimedTaskIds();
            List<MissionTaskProgress> result = new(activeTaskIds.Count);
            for (int i = 0; i < passportTasks.Count; i++)
            {
                TaskTable task = passportTasks[i];
                if (!activeTaskIds.Contains(task.Id))
                    continue;
                int value = PassportTaskValue(session, task);
                int state = claimed.Contains(task.Id)
                    ? TaskStateFinish
                    : value >= (task.Result ?? 1) ? TaskStateAchieved : TaskStateActive;
                result.Add(new MissionTaskProgress(task.Id, task.Condition, value, state));
            }
            return result;
        }

        private static int PassportTaskValue(Session session, TaskTable task, Func<int, long>? balance = null)
        {
            ConditionTable? condition = ConditionsById.GetValueOrDefault(task.Condition);
            return condition?.Type switch
            {
                10101 => 1,
                10202 => session.player.Passport.LoginDays,
                123002 when condition!.Params.Count >= 3 => PacMan2Module.PassedStageCount(session.player, condition.Params[2], condition.Params[1]),
                11203 => checked((int)Math.Min(int.MaxValue, balance?.Invoke(Inventory.DailyActiveness)
                    ?? session.inventory.Items.FirstOrDefault(item => item.Id == Inventory.DailyActiveness)?.Count ?? 0)),
                _ => session.player.MissionProgress.ConditionCounters.GetValueOrDefault(task.Condition)
            };
        }


        private static bool IsLinkageDrawTask(TaskTable task) => task.Type is 102 or 114;

        private static List<MissionTaskProgress> BuildLinkageDrawTaskProgress(Session session, Func<int, bool>? claimed = null)
        {
            claimed ??= session.player.MissionProgress.ClaimedTaskIds.Contains;
            IReadOnlyDictionary<int, ConditionTable> conditions = LinkageDrawConditions.Value;
            return LinkageDrawTasks.Value
                .Where(task => conditions.ContainsKey(task.Condition))
                .Select(task =>
                {
                    ConditionTable condition = conditions[task.Condition];
                    int target = task.Result ?? 1;
                    int acquired = session.player.MissionProgress.ConditionCounters.GetValueOrDefault(condition.Id);
                    int value = Math.Min(target, acquired / condition.Params[1]);
                    return new MissionTaskProgress(task.Id, condition.Id, value,
                        claimed(task.Id) ? TaskStateFinish
                        : IsTaskActive(task, DateTimeOffset.UtcNow) && value >= target ? TaskStateAchieved : TaskStateActive);
                }).ToList();
        }

        private static List<MissionTaskProgress> BuildTransfiniteTaskProgress(Session session)
        {
            List<TaskTable> tasks = TransfiniteTasks(session);
            if (tasks.Count == 0)
                return [];
            HashSet<int> claimed = session.GetClaimedTaskIds();
            Dictionary<int, int> counters = session.player.MissionProgress.ConditionCounters;
            List<MissionTaskProgress> result = new(tasks.Count);
            for (int i = 0; i < tasks.Count; i++)
            {
                TaskTable task = tasks[i];
                int target = task.Result ?? 1;
                int value = Math.Min(counters.GetValueOrDefault(task.Condition), target);
                int state = claimed.Contains(task.Id)
                    ? TaskStateFinish
                    : value >= target ? TaskStateAchieved : TaskStateActive;
                result.Add(new MissionTaskProgress(task.Id, task.Condition, value, state));
            }
            return result;
        }

        private static List<TaskTable> TransfiniteTasks(Session session)
        {
            TransfiniteState? state = session.player.Transfinite;
            if (state is null
                || state.ActivityAuthorizedUntil < DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                || !TransfiniteActivitiesById.ContainsKey(state.ActivityId))
                return [];

            if (!TransfiniteRegionsById.TryGetValue(state.RegionId, out TransfiniteRegionTable? region))
                return [];

            HashSet<int> stageGroups = [state.StageGroupId];
            if (TransfiniteIslandsById.TryGetValue(region.IslandId, out IReadOnlyList<TransfiniteIslandTable>? islands))
            {
                for (int i = 0; i < islands.Count; i++)
                    stageGroups.UnionWith(islands[i].StageGroupId);
            }
            HashSet<int> taskGroups = [region.TaskGroupId];
            foreach (TransfiniteAchievementTable achievement in TransfiniteAchievements(region.RegionId, stageGroups))
                taskGroups.Add(achievement.Id);
            IReadOnlyDictionary<int, TransfiniteTaskGroupTable> groupsById = TransfiniteTaskGroupsById;
            HashSet<int> taskIds = [];
            TransfiniteTaskGroupTable? regionGroup = null;
            foreach (int groupId in taskGroups)
            {
                if (groupsById.TryGetValue(groupId, out TransfiniteTaskGroupTable? group))
                {
                    if (group.Id == region.TaskGroupId)
                        regionGroup = group;
                    taskIds.UnionWith(group.TaskIds);
                }
            }
            DateTimeOffset now = DateTimeOffset.UtcNow;
            TransfiniteTaskGroupSpecialTreatmentTable? special = TableReaderV2.Parse<TransfiniteTaskGroupSpecialTreatmentTable>()
                .FirstOrDefault(row => row.TaskGroup == region.TaskGroupId
                    && ActivityScheduleService.TryGet(row.TimeId, out ActivityScheduleEntry schedule)
                    && schedule.IsOpen(now));
            if (special is not null)
            {
                if (regionGroup is not null)
                    taskIds.ExceptWith(regionGroup.TaskIds);
                taskIds.UnionWith(special.TaskIds);
            }
            IReadOnlyDictionary<int, TaskTable> rowsById = TaskRowsById.Value;
            List<TaskTable> result = new(taskIds.Count);
            foreach (int taskId in taskIds)
            {
                if (rowsById.TryGetValue(taskId, out TaskTable? task) && task.Type is 79 or 80)
                    result.Add(task);
            }
            return result;
        }

        // XViewModelTransfiniteAchievement: a stage group's Normal (Low Power Zone) achievement row is open to every
        // player, and its Senior (High Power Zone) row only when XTransfiniteRegion:GetIsSeniorRegion (RegionId == 2).
        // Achievement Type is XTransfiniteConfigs.TaskTypeEnum (Normal 1, Senior 2), unrelated to the stage group's
        // Type (Normal 1, Island 2). Normal rows' conditions also list the high group's stages, so high clears count.
        private const int TransfiniteNormalAchievement = 1, TransfiniteSeniorAchievement = 2, TransfiniteSeniorRegion = 2;
        private static IEnumerable<TransfiniteAchievementTable> TransfiniteAchievements(int regionId, IReadOnlySet<int> stageGroupIds) =>
            TableReaderV2.Parse<TransfiniteAchievementTable>()
                .Where(achievement => achievement.StageGroupId.Any(stageGroupIds.Contains)
                    && (achievement.Type == TransfiniteNormalAchievement
                        || achievement.Type == TransfiniteSeniorAchievement && regionId == TransfiniteSeniorRegion));
        private static bool IsTransfiniteTask(Session session, int taskId) =>
            TransfiniteTasks(session).Any(task => task.Id == taskId);


        private static void SendTransfiniteTaskSync(Session session, IEnumerable<TaskTable>? tasks = null)
        {
            HashSet<int>? taskIds = tasks?.Select(task => task.Id).ToHashSet();
            List<SyncTask> syncTasks = BuildTransfiniteTaskProgress(session)
                .Where(task => taskIds is null || taskIds.Contains(task.TaskId))
                .Select(ToSyncTask)
                .ToList();
            session.SendPush(new NotifyTask
            {
                Tasks = new()
                {
                    Tasks = syncTasks
                }
            });
            RememberSentTasks(session, syncTasks);
        }





        internal static NotifyTask? ApplyLifeTreeUnlockProgress(Player player, int characterId, int status)
        {
            if (!ConditionsByType.TryGetValue(137001, out IReadOnlyList<ConditionTable>? typeConditions))
                return null;
            List<LifeTreeTask> tasks = [];
            IReadOnlyDictionary<int, IReadOnlyList<TaskTable>> byCondition = TasksByCondition;
            for (int i = 0; i < typeConditions.Count; i++)
            {
                ConditionTable condition = typeConditions[i];
                if (condition.Params.Count >= 2 && condition.Params[0] == characterId && condition.Params[1] == status
                    && byCondition.TryGetValue(condition.Id, out IReadOnlyList<TaskTable>? matching))
                {
                    tasks.AddRange(matching);
                }
            }
            if (tasks.Count == 0)
                return null;

            uint now = checked((uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            foreach (LifeTreeTask task in tasks)
                player.MissionProgress.ConditionCounters[task.Condition] = Math.Max(1, task.Result ?? 1);
            return new NotifyTask
            {
                Tasks = new()
                {
                    Tasks = tasks.Select(task => new SyncTask
                    {
                        Id = (uint)task.Id,
                        Schedule = [new SyncTaskSchedule { Id = (uint)task.Condition, Value = task.Result ?? 1 }],
                        State = TaskStateAchieved,
                        RecordTime = now,
                        ActivityId = 0,
                        ActivateTime = 0
                    }).ToList()
                }
            };
        }

        private static List<MissionTaskProgress> BuildLifeTreeTaskProgress(Session session)
        {
            TaskTable[] tasks = LifeTreeTasks.Value;
            if (tasks.Length == 0)
                return [];
            HashSet<int> claimed = session.GetClaimedTaskIds();
            Dictionary<int, int> counters = session.player.MissionProgress.ConditionCounters;
            List<MissionTaskProgress> result = new(tasks.Length);
            for (int i = 0; i < tasks.Length; i++)
            {
                TaskTable task = tasks[i];
                int resultTarget = Math.Max(1, task.Result ?? 1);
                int value = Math.Min(counters.GetValueOrDefault(task.Condition), resultTarget);
                int state = claimed.Contains(task.Id)
                    ? TaskStateFinish
                    : value >= resultTarget ? TaskStateAchieved : TaskStateActive;
                result.Add(new MissionTaskProgress(task.Id, task.Condition, value, state));
            }
            return result;
        }
        private static readonly Lazy<Dictionary<uint, int>> DormFurnitureSuits = new(() =>
            TableReaderV2.Parse<FurnitureTable>().ToDictionary(row => (uint)row.Id, row => row.SuitId is int suitId ? suitId : 0));

        private static readonly Lazy<Dictionary<int, Dictionary<uint, int>>> DormTemplateRequirements = new(() =>
            TableReaderV2.Parse<DormTemplateTable>().ToDictionary(row => row.Id, row => row.FurnitureId
                .Where(id => id > 0).GroupBy(id => (uint)id).ToDictionary(group => group.Key, group => group.Count())));

        private static int CountPlacedDecor(Dictionary<uint, int>[] rooms, int templateId)
        {
            if (!DormTemplateRequirements.Value.TryGetValue(templateId, out var required))
                return 0;

            return rooms.Select(room => required.Sum(item => Math.Min(item.Value, room.GetValueOrDefault(item.Key))))
                .DefaultIfEmpty().Max();
        }

        private static List<MissionTaskProgress> BuildDormTaskProgress(Session session, bool includeResets = false)
        {
            TaskTable[] dormTasks = DormTasks.Value;
            if (dormTasks.Length == 0)
                return [];
            HashSet<int> claimed = session.GetClaimedTaskIds();
            Dictionary<int, int> counters = session.player.MissionProgress.ConditionCounters;
            IReadOnlyDictionary<int, ConditionTable> conditions = ConditionsById;
            PlayerDormState dorm = session.player.Dorm;
            var unlocked = dorm.FurnitureUnlocks.Concat(dorm.Furniture.Select(furniture => furniture.ConfigId))
                .Distinct().ToLookup(id => DormFurnitureSuits.Value.GetValueOrDefault(id));
            var placed = dorm.Furniture.Where(furniture => furniture.DormitoryId > 0)
                .GroupBy(furniture => furniture.DormitoryId)
                .Select(room => room.GroupBy(furniture => furniture.ConfigId)
                    .ToDictionary(group => group.Key, group => group.Count())).ToArray();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            List<MissionTaskProgress> result = [];
            HashSet<int> completedIds = [];
            List<(TaskTable Task, ConditionTable Condition, bool IsClaimed, bool PrerequisiteSatisfied)> compositeParents = [];
            for (int i = 0; i < dormTasks.Length; i++)
            {
                TaskTable task = dormTasks[i];
                if (!IsTaskActive(task, now))
                    continue;
                bool isClaimed = claimed.Contains(task.Id);
                bool prerequisiteSatisfied = task.ShowAfterTaskId is not > 0 || claimed.Contains(task.ShowAfterTaskId.Value);
                if (!isClaimed && !prerequisiteSatisfied)
                    continue;
                if (conditions.TryGetValue(task.Condition, out ConditionTable? condition) && condition.Type == 17203)
                {
                    compositeParents.Add((task, condition, isClaimed, prerequisiteSatisfied));
                    continue;
                }
                int target = task.Result ?? 1;
                bool isDecorTask = condition?.Type is 29011 or 29020;
                int value = condition is { Params.Count: >= 2 } ? condition.Type switch
                {
                    29011 => unlocked[condition.Params[1]].Count(),
                    29020 => CountPlacedDecor(placed, condition.Params[1]),
                    _ => counters.GetValueOrDefault(task.Condition)
                } : counters.GetValueOrDefault(task.Condition);
                value = Math.Min(value, target);
                int state = isClaimed ? TaskStateFinish : prerequisiteSatisfied && value >= target ? TaskStateAchieved : TaskStateActive;
                if (isClaimed || value >= target)
                    completedIds.Add(task.Id);
                bool canReset = isDecorTask || (task.Type == DormDailyTaskType && condition?.Type == DormEventCompletionConditionType);
                if (state != TaskStateActive || value > 0
                    || includeResets && canReset && session.LastSentTasks?.ContainsKey((uint)task.Id) == true)
                    result.Add(new MissionTaskProgress(task.Id, task.Condition, value, state));
            }
            for (int i = 0; i < compositeParents.Count; i++)
            {
                (TaskTable task, ConditionTable condition, bool isClaimed, bool prerequisiteSatisfied) = compositeParents[i];
                int target = task.Result ?? 1;
                int completedChildren = 0;
                for (int j = 1; j < condition.Params.Count; j++)
                {
                    int childId = condition.Params[j];
                    if (completedIds.Contains(childId) || claimed.Contains(childId))
                        completedChildren++;
                }
                int value = Math.Min(completedChildren, target);
                int state = isClaimed ? TaskStateFinish : prerequisiteSatisfied && value >= target ? TaskStateAchieved : TaskStateActive;
                if (state != TaskStateActive || value > 0)
                    result.Add(new MissionTaskProgress(task.Id, task.Condition, value, state));
            }
            return result;
        }


        public static void ResetArenaTasks(Session session)
        {
            session.player.MissionProgress ??= new MissionProgressState();
            ResetMissionType(session, 10);
        }

        public static void RecordStageClear(Session session, int stageId, int count = 1, int actionPointCost = 0) =>
            RecordStageClear(session, stageId, count, actionPointCost, true);

        public static void RecordStageClear(Session session, int stageId, int count, int actionPointCost, bool isFirstClear)
        {
            EnsureMissionResets(session);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            HashSet<int> credited = [];
            CurrentConditionTable[] stageClearConditions = CurrentStageClearConditions.Value;
            IReadOnlyDictionary<int, CurrentTaskEntry[]> entriesByCondition = CurrentTaskEntriesByCondition.Value;
            for (int i = 0; i < stageClearConditions.Length; i++)
            {
                CurrentConditionTable condition = stageClearConditions[i];
                if (!MatchesStageClearCondition(condition.Type, condition.Params, stageId))
                    continue;
                if (condition.Type == 15222)
                {
                    if (!entriesByCondition.TryGetValue(condition.Id, out CurrentTaskEntry[]? condEntries))
                        continue;
                    bool anyActive = false;
                    for (int j = 0; j < condEntries.Length; j++)
                    {
                        if (condEntries[j].IsActiveAt(now))
                        {
                            anyActive = true;
                            break;
                        }
                    }
                    if (!anyActive)
                        continue;
                }
                AddConditionProgress(session, condition.Id, count);
                credited.Add(condition.Id);
            }
            // Event-page stage tasks; a condition id shared with CurrentCondition was credited above.
            foreach (int conditionId in EventConditionIds(ProgressClock(), condition => MatchesStageClearCondition(condition.Type, condition.Params, stageId)))
            {
                if (credited.Add(conditionId))
                    AddConditionProgress(session, conditionId, count);
            }
            HashSet<int> passportConditionIds = CollectActivePassportConditionIds(session);
            if (passportConditionIds.Count > 0)
            {
                IReadOnlyDictionary<int, ConditionTable> conditionsById = ConditionsById;
                foreach (int conditionId in passportConditionIds)
                {
                    if (conditionsById.TryGetValue(conditionId, out ConditionTable? condition)
                        && MatchesStageClearCondition(condition.Type, condition.Params, stageId))
                    {
                        AddConditionProgress(session, conditionId, count);
                    }
                }
            }
            if (isFirstClear)
                RecordFirstClearProgress(session, stageId, passportConditionIds, credited);
            if (actionPointCost > 0)
                AddConditionTypeProgress(session, 11202, actionPointCost, Inventory.ActionPoint);
            session.player.Save();
            SendStageClearTaskDelta(session, credited, actionPointCost > 0);
        }

        private static HashSet<int> CollectActivePassportConditionIds(Session session)
        {
            HashSet<int> conditionIds = [];
            if (!TasksByType.TryGetValue(51, out IReadOnlyList<TaskTable>? passportTasks))
                return conditionIds;
            for (int i = 0; i < passportTasks.Count; i++)
            {
                TaskTable task = passportTasks[i];
                if (PassportModule.IsActivePassportTask(session, task.Id))
                    conditionIds.Add(task.Condition);
            }
            return conditionIds;
        }

        private static void SendStageClearTaskDelta(Session session, HashSet<int> creditedConditionIds, bool includeActionPointSources)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            long nowUnix = now.ToUnixTimeSeconds();
            uint recordTime = (uint)nowUnix;
            HashSet<int> claimedSet = session.GetClaimedTaskIds();
            Func<int, bool> claimedLookup = claimedSet.Contains;
            IReadOnlySet<int> snapshotIds = SnapshotTaskIds.Value;
            Dictionary<uint, Session.TaskSyncState>? lastSent = session.LastSentTasks;
            Dictionary<int, (int Value, int State)>? snapshot = session.TaskSnapshotProgress;
            bool hasBaseline = lastSent is not null;

            HashSet<uint> seenIds = new(256);
            List<SyncTask> changed = new(16);

            void ConsiderStory(List<StoryTaskProgress> list)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    StoryTaskProgress p = list[i];
                    uint id = (uint)p.TaskId;
                    if (!seenIds.Add(id))
                        continue;
                    if (snapshot is not null && snapshotIds.Contains(p.TaskId))
                        snapshot[p.TaskId] = (p.Value, p.State);
                    var state = new Session.TaskSyncState(p.State, (uint)p.ConditionId, p.Value);
                    if (hasBaseline)
                    {
                        if (lastSent!.TryGetValue(id, out Session.TaskSyncState prev) && prev.Equals(state))
                            continue;
                        lastSent[id] = state;
                    }
                    changed.Add(ToSyncTask(p));
                }
            }

            void ConsiderMission(IEnumerable<MissionTaskProgress> list)
            {
                foreach (MissionTaskProgress p in list)
                {
                    uint id = (uint)p.TaskId;
                    if (!seenIds.Add(id))
                        continue;
                    if (snapshot is not null && snapshotIds.Contains(p.TaskId))
                        snapshot[p.TaskId] = (p.Value, p.State);
                    var state = new Session.TaskSyncState(p.State, (uint)p.ConditionId, p.Value);
                    bool forceInclude = creditedConditionIds.Contains(p.ConditionId);
                    if (hasBaseline)
                    {
                        bool same = lastSent!.TryGetValue(id, out Session.TaskSyncState prev) && prev.Equals(state);
                        if (same && !forceInclude)
                            continue;
                        lastSent[id] = state;
                    }
                    changed.Add(ToSyncTask(p, recordTime));
                }
            }

            ConsiderStory(BuildStoryTaskProgress(session));
            ConsiderMission(BuildAffectionStoryTaskProgress(session, claimedSet.Contains));
            if (includeActionPointSources)
                ConsiderMission(BuildDormTaskProgress(session));

            // Evaluate only CurrentTasks whose condition was credited or is a stage-snapshot condition.
            CurrentEvalContext ctx = CurrentEvalContext.Create();
            try
            {
                void ConsiderCurrentEntry(in CurrentTaskEntry entry)
                {
                    if (entry.Task.Type == WarZoneTaskType)
                    {
                        if (!entry.IsActiveAt(now) || !ArenaModule.IsCurrentTask(session.player.SimulatedBattlefield, entry.Task.Id, nowUnix))
                            return;
                    }
                    else if (!entry.IsVisibleAtLogin(now))
                    {
                        return;
                    }
                    uint id = (uint)entry.Task.Id;
                    if (!seenIds.Add(id))
                        return;
                    (int conditionId, int value, int taskState) = EvaluateCurrentTask(session, in entry, now, nowUnix, claimedSet, ref ctx, knownActive: true);
                    if (snapshot is not null && snapshotIds.Contains(entry.Task.Id))
                        snapshot[entry.Task.Id] = (value, taskState);
                    var syncState = new Session.TaskSyncState(taskState, (uint)conditionId, value);
                    bool forceInclude = creditedConditionIds.Contains(conditionId);
                    if (hasBaseline)
                    {
                        bool same = lastSent!.TryGetValue(id, out Session.TaskSyncState prev) && prev.Equals(syncState);
                        if (same && !forceInclude)
                            return;
                        lastSent[id] = syncState;
                    }
                    changed.Add(ToSyncTask(new MissionTaskProgress(entry.Task.Id, conditionId, value, taskState), recordTime));
                }

                IReadOnlyDictionary<int, CurrentTaskEntry[]> entriesByCondition = CurrentTaskEntriesByCondition.Value;
                foreach (int conditionId in creditedConditionIds)
                {
                    if (entriesByCondition.TryGetValue(conditionId, out CurrentTaskEntry[]? condEntries))
                    {
                        for (int i = 0; i < condEntries.Length; i++)
                            ConsiderCurrentEntry(in condEntries[i]);
                    }
                }
                if (includeActionPointSources && CurrentConditionsByType.TryGetValue(11202, out IReadOnlyList<CurrentConditionTable>? apConditions))
                {
                    for (int i = 0; i < apConditions.Count; i++)
                    {
                        if (entriesByCondition.TryGetValue(apConditions[i].Id, out CurrentTaskEntry[]? condEntries))
                        {
                            for (int j = 0; j < condEntries.Length; j++)
                                ConsiderCurrentEntry(in condEntries[j]);
                        }
                    }
                }
                CurrentTaskEntry[] stageSnapshots = StageSnapshotTaskEntries.Value;
                for (int i = 0; i < stageSnapshots.Length; i++)
                    ConsiderCurrentEntry(in stageSnapshots[i]);
            }
            finally
            {
                ctx.Release();
            }

            ConsiderMission(BuildEnvelopeTaskProgress(session, claimedLookup));
            ConsiderMission(BuildFangKuaiTaskProgress(session, claimedLookup));
            ConsiderMission(BuildTransfiniteTowerTaskProgress(session, claimedLookup));
            ConsiderMission(BuildCerberusGameTaskProgress(session, claimedLookup));
            ConsiderMission(BuildSkyTowerTaskProgress(session, claimedLookup));
            ConsiderMission(BuildPunishaarTaskProgress(session, claimedLookup));
            ConsiderMission(BuildReformTaskProgress(session, claimedLookup));
            ConsiderMission(BuildEventTaskProgress(session, claimedLookup));
            if (includeActionPointSources)
                ConsiderMission(BuildDayTaskProgress(session, claimedLookup));
            ConsiderMission(BuildPassportTaskProgress(session));
            ConsiderMission(BuildAccumulateExpendTaskProgress(session));

            if (changed.Count > 0)
                session.SendPush(new NotifyTask { Tasks = new() { Tasks = changed } });
        }

        // Call only for a committed clear, with the server's accepted deployment (never settlement-uploaded DPS data).
        internal static void RecordStageParticipation(Session session, int stageId, IReadOnlyCollection<int> characterIds, int count = 1)
        {
            if (count <= 0 || characterIds.Count == 0)
                return;
            bool Matches(int? type, IReadOnlyList<int> parameters) => type switch
            {
                15210 => parameters.Count == 3 && characterIds.Contains(parameters[1])
                    && StageTypesById.Value.TryGetValue(stageId, out int stageType) && stageType == parameters[2],
                // The available PPC row has unrestricted middle filters; never silently discard a nonzero filter.
                25007 => parameters.Count == 5 && parameters[1] == 0 && parameters[2] == 0 && parameters[3] == 0
                    && BossModule.IsStage((uint)stageId) && characterIds.Contains(parameters[4]),
                _ => false
            };
            RecordConditionAmounts(session,
                TableReaderV2.Parse<ConditionTable>().Where(condition => Matches(condition.Type, condition.Params))
                    .ToDictionary(condition => condition.Id, _ => count),
                CurrentConditionsById.Value.Values.Where(condition => Matches(condition.Type, condition.Params))
                    .ToDictionary(condition => condition.Id, _ => count));
        }

        private static bool MatchesStageClearCondition(int? type, IReadOnlyList<int> parameters, int stageId) => type switch
        {
            15101 or 15220 or 15225 => parameters.Contains(stageId),
            15201 when parameters.Count > 1 => parameters.Skip(1).Contains(stageId),
            // Celica's Class member tutorials (PracticeChapters 3..7: Member Battle / Omniframe / Uniframe / Collab).
            15221 => CurrentClientStudyTables.TryGetPracticeChapterId(stageId, out int chapterId)
                && chapterId is >= 3 and <= 7,
            // [count, stageIds...] cleared during the event (4.8 Adelyde affection task 99051).
            15222 when parameters.Count > 1 => parameters.Skip(1).Contains(stageId),
            15201 or 15217 or 15227 => true,
            15202 => parameters.Count <= 1 || StageTypesById.Value.TryGetValue(stageId, out int stageType)
                && parameters.Skip(1).Contains(stageType),
            _ => false
        };

        private static void RecordFirstClearProgress(Session session, int stageId, HashSet<int> passportConditionIds, HashSet<int> credited)
        {
            bool isGuildBossStage = GuildBossStageTypes.Value.TryGetValue(stageId, out int guildBossStageType);
            bool isBossStage = BossModule.IsStage((uint)stageId);
            HashSet<int> conditionIds = [];
            CurrentConditionTable[] firstClearConditions = CurrentFirstClearConditions.Value;
            for (int i = 0; i < firstClearConditions.Length; i++)
            {
                CurrentConditionTable condition = firstClearConditions[i];
                bool matches = condition.Type == 25005
                    ? isBossStage
                    : isGuildBossStage && condition.Params.Count > 0 && guildBossStageType == condition.Params[0];
                if (matches)
                {
                    conditionIds.Add(condition.Id);
                    credited.Add(condition.Id);
                }
            }
            if (passportConditionIds.Count > 0)
            {
                IReadOnlyDictionary<int, ConditionTable> conditionsById = ConditionsById;
                foreach (int conditionId in passportConditionIds)
                {
                    if (!conditionsById.TryGetValue(conditionId, out ConditionTable? condition)
                        || condition.Type is not (15216 or 25005))
                        continue;
                    bool matches = condition.Type == 25005
                        ? isBossStage
                        : isGuildBossStage && condition.Params.Count > 0 && guildBossStageType == condition.Params[0];
                    if (matches)
                        conditionIds.Add(condition.Id);
                }
            }
            foreach (int conditionId in conditionIds)
                AddConditionProgress(session, conditionId, 1);
        }
        public static void RecordArenaResult(Session session, int point) =>
            RecordArenaResult(session, point, false);

        public static void RecordArenaResult(Session session, int point, bool isFirstClear)
        {
            EnsureMissionResets(session);
            HashSet<int> currentArenaTaskIds = ArenaModule.CurrentTaskIds(session.player).ToHashSet();
            List<CurrentTaskTable> currentTasks = TableReaderV2.Parse<CurrentTaskTable>();
            HashSet<int> currentArenaConditionIds = currentTasks
                .Where(task => currentArenaTaskIds.Contains(task.Id))
                .Select(task => task.Condition)
                .ToHashSet();
            HashSet<int> countTypes = [28001, 28005];
            List<CurrentConditionTable> conditions = TableReaderV2.Parse<CurrentConditionTable>()
                .Where(condition =>
                    condition.Type is 28005 or 28006
                    || (condition.Type is 28001 or 28003 && currentArenaConditionIds.Contains(condition.Id)))
                .ToList();
            if (isFirstClear)
            {
                HashSet<int> passportTaskIds = BuildPassportTaskProgress(session).Select(task => task.TaskId).ToHashSet();
                foreach (int conditionId in TableReaderV2.Parse<TaskTable>()
                    .Where(task => passportTaskIds.Contains(task.Id))
                    .Join(TableReaderV2.Parse<ConditionTable>(),
                        task => task.Condition, condition => condition.Id,
                        (_, condition) => condition)
                    .Where(condition => condition.Type == 28005)
                    .Select(condition => condition.Id))
                    AddConditionProgress(session, conditionId, 1);
            }
            foreach (CurrentConditionTable condition in conditions)
            {
                if (countTypes.Contains(condition.Type))
                {
                    AddConditionProgress(session, condition.Id, 1);
                }
                else if (condition.Type == 28006)
                {
                    int current = session.player.MissionProgress.ConditionCounters.GetValueOrDefault(condition.Id);
                    session.player.MissionProgress.ConditionCounters[condition.Id] = Math.Max(current, point);
                }
            }
            if (conditions.Count == 0 && !isFirstClear)
                return;

            HashSet<int> affectedConditionIds = conditions.Select(condition => condition.Id).ToHashSet();
            int[] affectedTaskIds = currentTasks
                .Where(task => affectedConditionIds.Contains(task.Condition))
                .Select(task => task.Id)
                .ToArray();
            session.player.Save();
            SendCurrentTaskBatch(session, affectedTaskIds);
            if (isFirstClear)
                SendPassportConditionTypeSync(session, 28005);
        }


        public static void RecordConditionType(Session session, int conditionType, int amount = 1)
        {
            EnsureMissionResets(session);
            if (!AddConditionTypeProgress(session, conditionType, amount))
            {
                return;
            }

            session.player.Save();
            SendConditionTypeSync(session, conditionType);
        }

        internal static bool RecordQualifiedDrawCharacterProgress(Session session, int drawId, IEnumerable<int> characterIds, bool persist = true)
        {
            if (!LinkageDrawConditions.Value.Values.Any(condition => condition.Params.Skip(2).Contains(drawId)))
                return false;
            int[] acquired = characterIds.ToArray();
            if (acquired.Length == 0) return false;
            if (persist) EnsureMissionResets(session);
            Dictionary<int, int> counters = session.player.MissionProgress.ConditionCounters;
            Dictionary<int, int?> previous = new();
            foreach (ConditionTable condition in LinkageDrawConditions.Value.Values
                .Where(condition => condition.Params.Skip(2).Contains(drawId)))
            {
                int count = acquired.Count(id => id == condition.Params[0]);
                int old = counters.GetValueOrDefault(condition.Id);
                if (count == 0 || old >= condition.Params[1]) continue;
                previous[condition.Id] = counters.TryGetValue(condition.Id, out int value) ? value : null;
                counters[condition.Id] = (int)Math.Min(condition.Params[1], (long)old + count);
            }
            if (previous.Count == 0) return false;
            if (!persist) return true;
            try { session.player.SaveChecked(); }
            catch
            {
                foreach ((int id, int? old) in previous)
                    if (old is int value) counters[id] = value;
                    else counters.Remove(id);
                throw;
            }
            HashSet<int> changed = previous.Keys.ToHashSet();
            session.SendPush(new NotifyTask
            {
                Tasks = new()
                {
                    Tasks = BuildLinkageDrawTaskProgress(session).Where(task => changed.Contains(task.ConditionId))
                        .Select(ToSyncTask).ToList()
                }
            });
            return true;
        }

        internal static void RecordTableDrivenProgress(Session session, int taskTimeLimitId, int conditionType, int parameter)
        {
            EnsureMissionResets(session);
            HashSet<int> allowedTaskIds = TableReaderV2.Parse<TaskTimeLimitTable>()
                .FirstOrDefault(limit => limit.Id == taskTimeLimitId)?.TaskId.ToHashSet() ?? new();
            Dictionary<int, ConditionTable> conditions = TableReaderV2.Parse<ConditionTable>()
                .Where(condition => condition.Type == conditionType && condition.Params.Contains(parameter))
                .ToDictionary(condition => condition.Id);
            if (conditions.Count == 0)
            {
                return;
            }

            List<TaskTable> tasks = TableReaderV2.Parse<TaskTable>()
                .Where(task => allowedTaskIds.Contains(task.Id) && conditions.ContainsKey(task.Condition))
                .ToList();
            if (tasks.Count == 0)
            {
                return;
            }
            foreach (ConditionTable condition in tasks.Select(task => conditions[task.Condition]).DistinctBy(condition => condition.Id))
            {
                int target = tasks.Where(task => task.Condition == condition.Id)
                    .Select(task => (int)(task.Result ?? 0))
                    .DefaultIfEmpty(1)
                    .Max();
                session.player.MissionProgress.ConditionCounters[condition.Id] = Math.Max(
                    session.player.MissionProgress.ConditionCounters.GetValueOrDefault(condition.Id),
                    target);
            }

            session.player.Save();
            session.SendPush(new NotifyTask
            {
                Tasks = new()
                {
                    Tasks = tasks.Select(task =>
                    {
                        int result = task.Result ?? 0;
                        int value = Math.Min(
                            session.player.MissionProgress.ConditionCounters.GetValueOrDefault(task.Condition),
                            result);
                        int state = session.player.MissionProgress.ClaimedTaskIds.Contains(task.Id)
                            ? TaskStateFinish
                            : value >= result ? TaskStateAchieved : TaskStateActive;
                        return ToSyncTask(new MissionTaskProgress(task.Id, task.Condition, value, state));
                    }).ToList()
                }
            });
        }
        // Test seam: task windows gate progress crediting; tests pin it so assertions don't depend on the wall clock.
        internal static Func<DateTimeOffset> ProgressClock = () => DateTimeOffset.UtcNow;
        internal static void RecordTableDrivenProgress(GuildMutation mutation, int conditionType, int amount, int? parameter = null)
        {
            if (amount <= 0) return;
            Session session = mutation.ActorSession;
            DateTimeOffset now = ProgressClock();
            HashSet<int> active = TableReaderV2.Parse<TaskTable>().Where(task => IsTaskActive(task, now)
                    && (task.Type != 51 || PassportModule.IsActivePassportTask(session, task.Id))
                    && (task.Type != 84 || IsActiveAccumulateExpendTask(task.Id, now)))
                .Select(task => task.Condition)
                .Concat(CurrentTasksByPriority.Value.Where(task => IsCurrentTaskVisibleAtLogin(task, now)).Select(task => task.Condition))
                .ToHashSet();
            IEnumerable<int> conditions = TableReaderV2.Parse<ConditionTable>()
                .Where(condition => condition.Type == conditionType
                    && (parameter is null || (condition.Params.Count > 1 && condition.Params.Skip(1).Contains(parameter.Value))))
                .Select(condition => condition.Id)
                .Concat(CurrentConditionsById.Value.Values.Where(condition => condition.Type == conditionType
                    && (parameter is null || (condition.Params.Count > 1 && condition.Params.Skip(1).Contains(parameter.Value))))
                    .Select(condition => condition.Id));
            HashSet<int> changed = conditions.Where(active.Contains).ToHashSet();
            foreach (int condition in changed)
                mutation.AddTaskConditionProgress(session.player.PlayerData.Id, condition, amount);
            if (changed.Count == 0) return;
            SyncTask Progress(int id, int condition, int target)
            {
                int value = Math.Min(target, checked(session.player.MissionProgress.ConditionCounters.GetValueOrDefault(condition)
                    + mutation.Participant(session.player.PlayerData.Id).ConditionCounters.GetValueOrDefault(condition)));
                return ToSyncTask(new MissionTaskProgress(id, condition, value,
                    mutation.IsTaskClaimed(session.player.PlayerData.Id, id) ? TaskStateFinish : value >= target ? TaskStateAchieved : TaskStateActive));
            }
            mutation.Push(session.player.PlayerData.Id, new NotifyTask
            {
                Tasks = new()
                {
                    Tasks = TableReaderV2.Parse<TaskTable>().Where(task => changed.Contains(task.Condition) && IsTaskActive(task, now)
                            && (task.Type != 51 || PassportModule.IsActivePassportTask(session, task.Id))
                            && (task.Type != 84 || IsActiveAccumulateExpendTask(task.Id, now)))
                        .Select(task => Progress(task.Id, task.Condition, task.Result ?? 1))
                        .Concat(CurrentTasksByPriority.Value.Where(task => changed.Contains(task.Condition) && IsCurrentTaskVisibleAtLogin(task, now))
                            .Select(task => Progress(task.Id, task.Condition, task.Result)))
                        .DistinctBy(task => task.Id).ToList()
                }
            });
        }

        internal static void RecordTableDrivenProgress(Session session, IEnumerable<(int ConditionType, int? Parameter, int Amount)> increments, bool sendNotification = true, TheatreModule.Mutation? theatre = null, Theatre5Module.Mutation? theatre5 = null, Theatre4Module.Mutation? theatre4 = null, Theatre6Module.Mutation? theatre6 = null, bool includeDormDecor = false)
        {
            if (ResolveTableDrivenAmounts(increments) is not { } resolved) return;
            (Dictionary<int, int> conditionAmounts, Dictionary<int, int> currentAmounts) = resolved;
            RecordConditionAmounts(session, conditionAmounts, currentAmounts, sendNotification, theatre, theatre5, theatre4, theatre6, includeDormDecor);
        }

        // No save, push or reset: the caller owns recovery/EnsureMissionResets, the snapshot and the checked save.
        // Business-day counters are credited only when occurredAt (unix seconds) falls on the stored DailyResetDay.
        internal static bool ApplyTableDrivenProgressUnsaved(Session session, IEnumerable<(int Type, int? Param, int Amount)> changes, long occurredAt)
        {
            if (ResolveTableDrivenAmounts(changes) is not { } resolved) return false;
            (Dictionary<int, int> conditionAmounts, Dictionary<int, int> currentAmounts) = resolved;
            DateTimeOffset now = ProgressClock();
            HashSet<int> legacyConditions = TableReaderV2.Parse<TaskTable>()
                .Where(task => conditionAmounts.ContainsKey(task.Condition)
                    && IsTaskActive(task, now) && !IsDayTask(task.Id)
                    && (task.Type != 51 || PassportModule.IsActivePassportTask(session, task.Id))
                    && (task.Type != 84 || IsActiveAccumulateExpendTask(task.Id, now)))
                .Select(task => task.Condition).ToHashSet();
            HashSet<int> currentConditions = CurrentTasksByPriority.Value
                .Where(task => currentAmounts.ContainsKey(task.Condition) && IsCurrentTaskVisibleAtLogin(task, now))
                .Select(task => task.Condition).Where(id => !legacyConditions.Contains(id)).ToHashSet();
            foreach (int conditionId in legacyConditions)
                AddConditionProgress(session, conditionId, conditionAmounts[conditionId]);
            foreach (int conditionId in currentConditions)
                AddConditionProgress(session, conditionId, currentAmounts[conditionId]);
            bool daily = CurrentDailyResetPeriod(occurredAt) == session.player.MissionProgress.DailyResetDay
                && AddDayTaskSpend(session, condition => conditionAmounts.GetValueOrDefault(condition.Id)).Count > 0;
            return legacyConditions.Count > 0 || currentConditions.Count > 0 || daily;
        }

        private static (Dictionary<int, int> ConditionAmounts, Dictionary<int, int> CurrentAmounts)? ResolveTableDrivenAmounts(
            IEnumerable<(int ConditionType, int? Parameter, int Amount)> increments)
        {
            Dictionary<(int ConditionType, int? Parameter), int> amounts = increments
                .Where(increment => increment.Amount > 0)
                .GroupBy(increment => (increment.ConditionType, increment.Parameter))
                .ToDictionary(group => group.Key, group => group.Sum(increment => increment.Amount));
            if (amounts.Count == 0) return null;

            int Amount(int? type, IReadOnlyList<int> parameters)
            {
                if (type is not int conditionType)
                    return 0;
                // Family rows list the target first and accept spending of any sibling id
                // (e.g. 140375 "Event/Date A Live tickets" = 50005/50017/50021, 98072 Rainbow Cards = 5/10).
                if (parameters.Count > 2)
                    return amounts.Where(increment => increment.Key.ConditionType == conditionType
                            && increment.Key.Parameter is int id && parameters.Skip(1).Distinct().Contains(id))
                        .Sum(increment => increment.Value);
                if (parameters.Count >= 2)
                    return amounts.GetValueOrDefault((conditionType, parameters[1]));
                // Dorm producers supply an overall amount plus per-furniture-type subtotals.
                return amounts.TryGetValue((conditionType, null), out int total)
                    ? total
                    : amounts.Where(increment => increment.Key.ConditionType == conditionType).Sum(increment => increment.Value);
            }
            Dictionary<int, int> conditionAmounts = TableReaderV2.Parse<ConditionTable>()
                .Select(condition => (condition.Id, Amount: Amount(condition.Type, condition.Params)))
                .Where(condition => condition.Amount > 0)
                .ToDictionary(condition => condition.Id, condition => condition.Amount);
            Dictionary<int, int> currentAmounts = CurrentConditionsById.Value.Values
                .Select(condition => (condition.Id, Amount: Amount(condition.Type, condition.Params)))
                .Where(condition => condition.Amount > 0)
                .ToDictionary(condition => condition.Id, condition => condition.Amount);
            return (conditionAmounts, currentAmounts);
        }

        private static void RecordConditionAmounts(Session session, Dictionary<int, int> conditionAmounts, Dictionary<int, int> currentAmounts, bool sendNotification = true, TheatreModule.Mutation? theatre = null, Theatre5Module.Mutation? theatre5 = null, Theatre4Module.Mutation? theatre4 = null, Theatre6Module.Mutation? theatre6 = null, bool includeDormDecor = false)
        {
            if (conditionAmounts.Count == 0 && currentAmounts.Count == 0)
                return;
            if (theatre is null && theatre5 is null && theatre4 is null && theatre6 is null) EnsureMissionResets(session);
            DateTimeOffset now = ProgressClock();
            List<TaskTable> tasks = TableReaderV2.Parse<TaskTable>()
                .Where(task => conditionAmounts.ContainsKey(task.Condition)
                    && IsTaskActive(task, now) && !IsDayTask(task.Id)
                    && (task.Type != 51 || PassportModule.IsActivePassportTask(session, task.Id))
                    && (task.Type != 84 || IsActiveAccumulateExpendTask(task.Id, now)))
                .ToList();
            List<CurrentTaskTable> currentTasks = CurrentTasksByPriority.Value
                .Where(task => currentAmounts.ContainsKey(task.Condition) && IsCurrentTaskVisibleAtLogin(task, now)).ToList();
            HashSet<int> visibleCurrentConditions = currentTasks.Select(task => task.Condition).ToHashSet();
            foreach (int conditionId in currentAmounts.Keys.Where(id => !visibleCurrentConditions.Contains(id)).ToArray())
                currentAmounts.Remove(conditionId);
            bool theatreScoped = theatre is not null || theatre5 is not null || theatre4 is not null || theatre6 is not null;
            if (tasks.Count == 0 && currentAmounts.Count == 0
                && (theatreScoped || !DayTasks.Value.Values.Any(day => conditionAmounts.ContainsKey(day.Condition.Id)))) return;

            HashSet<int> legacyConditions = tasks.Select(task => task.Condition).ToHashSet();
            if (theatre is not null || theatre5 is not null || theatre4 is not null || theatre6 is not null)
            {
                Action<int, int> add = theatre is not null ? theatre.AddTaskConditionProgress
                    : theatre5 is not null ? theatre5.AddTaskConditionProgress
                    : theatre4 is not null ? theatre4.AddTaskConditionProgress : theatre6!.AddTaskConditionProgress;
                Func<int, int> get = theatre is not null ? theatre.GetTaskConditionProgress
                    : theatre5 is not null ? theatre5.GetTaskConditionProgress
                    : theatre4 is not null ? theatre4.GetTaskConditionProgress : theatre6!.GetTaskConditionProgress;
                Action<NotifyTask> push = theatre is not null ? theatre.Push
                    : theatre5 is not null ? theatre5.Push
                    : theatre4 is not null ? theatre4.Push : value => theatre6!.Push(value);
                foreach (int conditionId in legacyConditions)
                    add(conditionId, conditionAmounts[conditionId]);
                foreach ((int conditionId, int amount) in currentAmounts)
                    if (!legacyConditions.Contains(conditionId))
                        add(conditionId, amount);
                SyncTask Progress(int id, int condition, int target)
                {
                    int value = Math.Min(get(condition), target);
                    int state = session.player.MissionProgress.ClaimedTaskIds.Contains(id)
                        ? TaskStateFinish : value >= target ? TaskStateAchieved : TaskStateActive;
                    return ToSyncTask(new MissionTaskProgress(id, condition, value, state));
                }
                push(new NotifyTask
                {
                    Tasks = new()
                    {
                        Tasks = tasks.Select(task => Progress(task.Id, task.Condition, task.Result ?? 1))
                            .Concat(currentTasks.Select(task => Progress(task.Id, task.Condition, task.Result)))
                            .DistinctBy(task => task.Id).ToList()
                    }
                });
                return;
            }
            Dictionary<int, int> counters = session.player.MissionProgress.ConditionCounters;
            Dictionary<int, int?> previous = legacyConditions.Concat(currentAmounts.Keys).Distinct()
                .ToDictionary(id => id, id => counters.TryGetValue(id, out int value) ? (int?)value : null);
            Dictionary<int, int?> previousDay = [];
            try
            {
                foreach (int conditionId in legacyConditions)
                    AddConditionProgress(session, conditionId, conditionAmounts[conditionId]);
                foreach ((int conditionId, int amount) in currentAmounts)
                    if (!legacyConditions.Contains(conditionId))
                        AddConditionProgress(session, conditionId, amount);
                previousDay = AddDayTaskSpend(session, condition => conditionAmounts.GetValueOrDefault(condition.Id));
                session.player.SaveChecked();
            }
            catch
            {
                foreach ((int conditionId, int? value) in previous)
                    if (value.HasValue)
                        counters[conditionId] = value.Value;
                    else
                        counters.Remove(conditionId);
                RestoreDayTaskCounters(session, previousDay);
                throw;
            }
            if (!sendNotification) return;
            List<SyncTask> decorTasks = includeDormDecor ? BuildDormTaskProgress(session, includeResets: true)
                .Where(task => ConditionsById.GetValueOrDefault(task.ConditionId)?.Type is 29011 or 29020)
                .Select(ToSyncTask).Where(task => session.LastSentTasks is null
                    || !session.LastSentTasks.TryGetValue(task.Id, out var previousTask)
                    || !previousTask.Equals(Session.TaskSyncState.FromSyncTask(task))).ToList() : [];
            RememberSentTasks(session, decorTasks);
            session.SendPush(new NotifyTask
            {
                Tasks = new()
                {
                    Tasks = tasks.Select(task =>
                    {
                        int result = task.Result ?? 1;
                        int value = Math.Min(session.player.MissionProgress.ConditionCounters.GetValueOrDefault(task.Condition), result);
                        int state = session.player.MissionProgress.ClaimedTaskIds.Contains(task.Id)
                            ? TaskStateFinish
                            : value >= result ? TaskStateAchieved : TaskStateActive;
                        return ToSyncTask(new MissionTaskProgress(task.Id, task.Condition, value, state));
                    }).Concat(currentTasks.Select(task =>
                    {
                        (int conditionId, int value, int state) = EvaluateCurrentTask(session, task, now);
                        return ToSyncTask(new MissionTaskProgress(task.Id, conditionId, value, state));
                    })).Concat(BuildDayTaskProgress(session).Where(task => previousDay.ContainsKey(task.ConditionId)).Select(ToSyncTask))
                    .Concat(decorTasks).DistinctBy(task => task.Id).ToList()
                }
            });
        }

        internal static void RecordEquipmentProgress(Session session, int conditionType, IReadOnlyCollection<EquipData> equipment)
        {
            if (equipment.Count == 0)
                return;
            int Count(IReadOnlyList<int> parameters) => equipment.Count(equip =>
                EquipRowsById.Value.TryGetValue(equip.TemplateId, out EquipTable? row)
                && (parameters.Count < 2 || parameters[1] <= 0 || equip.TemplateId == parameters[1])
                && (parameters.Count < 3 || parameters[2] < 0 || parameters[2] == 0 && row.Site is >= 1 and <= 6)
                && (parameters.Count < 4 || parameters[3] < 0 || parameters[3] == 0 && row.Site == 0));
            Dictionary<int, int> conditionAmounts = TableReaderV2.Parse<ConditionTable>()
                .Where(condition => condition.Type == conditionType)
                .Select(condition => (condition.Id, Amount: Count(condition.Params)))
                .Where(condition => condition.Amount > 0)
                .ToDictionary(condition => condition.Id, condition => condition.Amount);
            Dictionary<int, int> currentAmounts = CurrentConditionsById.Value.Values
                .Where(condition => condition.Type == conditionType)
                .Select(condition => (condition.Id, Amount: Count(condition.Params)))
                .Where(condition => condition.Amount > 0)
                .ToDictionary(condition => condition.Id, condition => condition.Amount);
            RecordConditionAmounts(session, conditionAmounts, currentAmounts);
        }
        private static bool IsTaskActive(TaskTable task, DateTimeOffset now)
        {
            TaskTimeWindow window = TaskTimeWindows.Value.TryGetValue(task.Id, out TaskTimeWindow cached)
                ? cached
                : ParseTaskTimeWindow(task.StartTime, task.EndTime);
            return window.IsActiveAt(now);
        }

        private static void SendPassportConditionTypeSync(Session session, int conditionType)
        {
            if (!ConditionsByType.TryGetValue(conditionType, out IReadOnlyList<ConditionTable>? matching) || matching.Count == 0)
                return;
            HashSet<int> conditionIds = new(matching.Count);
            for (int i = 0; i < matching.Count; i++)
                conditionIds.Add(matching[i].Id);
            List<SyncTask> tasks = BuildPassportTaskProgress(session)
                .Concat(BuildDayTaskProgress(session))
                .Where(task => conditionIds.Contains(task.ConditionId))
                .Select(ToSyncTask)
                .ToList();
            if (tasks.Count > 0)
            {
                session.SendPush(new NotifyTask { Tasks = new() { Tasks = tasks } });
                RememberSentTasks(session, tasks);
            }
        }

        internal static bool EnsureFlagConditionType(Session session, int conditionType)
        {
            if (!CurrentConditionsByType.TryGetValue(conditionType, out IReadOnlyList<CurrentConditionTable>? currentMatches)
                || currentMatches.Count == 0)
                return false;
            session.player.MissionProgress ??= new MissionProgressState();
            Dictionary<int, int> counters = session.player.MissionProgress.ConditionCounters;
            Dictionary<int, int?> previous = [];
            for (int i = 0; i < currentMatches.Count; i++)
            {
                int id = currentMatches[i].Id;
                if (counters.GetValueOrDefault(id) < 1)
                    previous[id] = counters.TryGetValue(id, out int value) ? value : null;
            }
            if (previous.Count == 0)
                return false;
            foreach (int id in previous.Keys)
                counters[id] = 1;
            try
            {
                session.player.SaveChecked();
            }
            catch
            {
                foreach ((int id, int? old) in previous)
                {
                    if (old is int v) counters[id] = v;
                    else counters.Remove(id);
                }
                throw;
            }
            return true;
        }

        internal static bool AddConditionTypeProgress(Session session, int conditionType, int amount, int? parameter = null)
        {
            HashSet<int> conditionIds = [];
            if (CurrentConditionsByType.TryGetValue(conditionType, out IReadOnlyList<CurrentConditionTable>? currentMatches))
            {
                for (int i = 0; i < currentMatches.Count; i++)
                {
                    CurrentConditionTable x = currentMatches[i];
                    if (parameter is null || x.Params.Count > 1 && x.Params[1] == parameter)
                        conditionIds.Add(x.Id);
                }
            }
            if (ConditionsByType.TryGetValue(conditionType, out IReadOnlyList<ConditionTable>? legacyMatches) && legacyMatches.Count > 0)
            {
                HashSet<int> activePassportConditions = [];
                List<MissionTaskProgress> passport = BuildPassportTaskProgress(session);
                for (int i = 0; i < passport.Count; i++)
                    activePassportConditions.Add(passport[i].ConditionId);
                List<MissionTaskProgress> expend = BuildAccumulateExpendTaskProgress(session);
                for (int i = 0; i < expend.Count; i++)
                    activePassportConditions.Add(expend[i].ConditionId);
                DateTimeOffset now = ProgressClock();
                TaskTable[] dormTasks = DormTasks.Value;
                for (int i = 0; i < dormTasks.Length; i++)
                {
                    if (IsTaskActive(dormTasks[i], now))
                        activePassportConditions.Add(dormTasks[i].Condition);
                }
                for (int i = 0; i < legacyMatches.Count; i++)
                {
                    ConditionTable condition = legacyMatches[i];
                    if (activePassportConditions.Contains(condition.Id)
                        && (parameter is null || (condition.Params.Count > 1 && condition.Params.Skip(1).Contains(parameter.Value))))
                    {
                        conditionIds.Add(condition.Id);
                    }
                }
            }
            bool daySpend = conditionType == 11202 && AddDayTaskSpend(session, condition =>
                parameter is null || condition.Params.Count > 1 && condition.Params[1] == parameter ? amount : 0).Count > 0;
            foreach (int conditionId in conditionIds)
            {
                AddConditionProgress(session, conditionId, amount);
            }
            return conditionIds.Count > 0 || daySpend;
        }
        internal static void SendConditionTypeSync(Session session, int conditionType)
        {
            SendConditionTypesSync(session, [conditionType]);
        }
        private static void SendConditionTypesSync(Session session, IEnumerable<int> conditionTypes)
        {
            HashSet<int> selectedTypes = conditionTypes.ToHashSet();
            IReadOnlyDictionary<int, CurrentConditionTable> conditions = CurrentConditionsById.Value;
            HashSet<int> passportConditionIds = [];
            IReadOnlyDictionary<int, IReadOnlyList<ConditionTable>> byType = ConditionsByType;
            foreach (int type in selectedTypes)
            {
                if (byType.TryGetValue(type, out IReadOnlyList<ConditionTable>? rows))
                {
                    for (int i = 0; i < rows.Count; i++)
                        passportConditionIds.Add(rows[i].Id);
                }
            }
            List<MissionTaskProgress> dormProgress = BuildDormTaskProgress(session);
            HashSet<int> matchedDormIds = dormProgress
                .Where(task => passportConditionIds.Contains(task.ConditionId))
                .Select(task => task.TaskId)
                .ToHashSet();
            AddDependentDormParentTaskIds(matchedDormIds);
            List<MissionTaskProgress> progress = BuildCurrentTaskProgress(session, loginOnly: true, conditionTypes: selectedTypes)
                .Where(task => conditions.TryGetValue(task.ConditionId, out CurrentConditionTable? condition)
                    && selectedTypes.Contains(condition.Type))
                .Concat(BuildPassportTaskProgress(session)
                    .Where(task => passportConditionIds.Contains(task.ConditionId)))
                .Concat(BuildAccumulateExpendTaskProgress(session)
                    .Where(task => passportConditionIds.Contains(task.ConditionId)))
                .Concat(dormProgress
                    .Where(task => matchedDormIds.Contains(task.TaskId)))
                .DistinctBy(task => task.TaskId)
                .ToList();
            List<SyncTask> syncTasks = progress.Select(ToSyncTask).ToList();
            if (syncTasks.Count == 0)
                return;
            session.SendPush(new NotifyTask
            {
                Tasks = new()
                {
                    Tasks = syncTasks
                }
            });
            RememberSnapshotTaskProgress(session, progress);
            RememberSentTasks(session, syncTasks);
        }

        private static IEnumerable<TaskTable> GuildAchievementTasks() => GuildAchievementTaskList.Value;

        private static IEnumerable<MissionTaskProgress> BuildGuildAchievementProgress(Session session, Func<int, bool>? claimed = null)
        {
            HashSet<int>? claimedSet = claimed is null ? session.GetClaimedTaskIds() : null;
            bool IsClaimed(int id) => claimedSet is not null ? claimedSet.Contains(id) : claimed!(id);
            Guild? guild = GuildModule.FindMembership(session.player.PlayerData.Id);
            bool member = guild is not null && GuildModule.Rank(guild, session.player.PlayerData.Id) is >= 1 and <= 4;
            IReadOnlyDictionary<int, ConditionTable> conditions = ConditionsById;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            TaskTable[] tasks = GuildAchievementTaskList.Value;
            List<MissionTaskProgress> result = new(tasks.Length);
            for (int i = 0; i < tasks.Length; i++)
            {
                TaskTable task = tasks[i];
                if (!IsTaskActive(task, now))
                    continue;
                int value = !member ? 0 : conditions[task.Condition].Type switch
                {
                    35000 => 1,
                    35001 => checked((int)Math.Max(0, GuildModule.DailyPeriod(now)
                        - GuildModule.DailyPeriod(DateTimeOffset.FromUnixTimeSeconds(guild!.Members[session.player.PlayerData.Id].JoinedAt)) + 1)),
                    35002 => guild!.Level,
                    35003 => guild!.MemberIds.Count(uid => GuildModule.Rank(guild, uid) is >= 1 and <= 4),
                    _ => session.player.MissionProgress.ConditionCounters.GetValueOrDefault(task.Condition)
                };
                int target = task.Result ?? 1;
                value = Math.Min(value, target);
                bool prerequisite = task.ShowAfterTaskId is not > 0 || IsClaimed(task.ShowAfterTaskId.Value);
                result.Add(new MissionTaskProgress(task.Id, task.Condition, value,
                    IsClaimed(task.Id) ? TaskStateFinish : member && prerequisite && value >= target ? TaskStateAchieved : TaskStateActive));
            }
            return result;
        }

        private static IEnumerable<MissionTaskProgress> BuildAffectionStoryTaskProgress(Session session, Func<int, bool>? claimed = null)
        {
            HashSet<int>? claimedSet = claimed is null ? session.GetClaimedTaskIds() : null;
            bool IsClaimed(int id) => claimedSet is not null ? claimedSet.Contains(id) : claimed!(id);
            IReadOnlyDictionary<int, ConditionTable> conditions = ConditionsById;
            TaskTable[] tasks = AffectionStoryTaskList.Value;
            List<MissionTaskProgress> result = new(tasks.Length);
            for (int i = 0; i < tasks.Length; i++)
            {
                TaskTable task = tasks[i];
                bool passed = conditions.TryGetValue(task.Condition, out ConditionTable? condition)
                    && condition.Type is 15201 or 15222
                    && condition.Params.Count > 1
                    && condition.Params.Skip(1).All(stageId => HasPassedStage(session, stageId));
                int target = Math.Max(1, task.Result ?? 1);
                int value = passed ? target : 0;
                int state = IsClaimed(task.Id) ? TaskStateFinish : passed ? TaskStateAchieved : TaskStateActive;
                result.Add(new MissionTaskProgress(task.Id, task.Condition, value, state));
            }
            return result;
        }

        private enum TaskClaimKind { Current, Transfinite, Passport, AccumulateExpend, Dorm, Story, LifeTree, GuildAchievement, AffectionStory, SameColorGame, LinkageDraw, Envelope, FangKuai, DayTask, TransfiniteTower, Punishaar, CerberusGame, Reform, SkyTower, Event, Mentor }

        private sealed record PreparedTaskClaim(int TaskId, TaskClaimKind Kind, string ClaimKey, List<RewardGoodsTable> Goods);

        // Preparation is read-only. Ordinary claims and mixed mode batches share this validation order.
        private static PreparedTaskClaim? PrepareTaskClaim(Session session, int taskId, out int code,
            Func<int, bool>? claimed = null, Func<int, bool>? storyClaimed = null, Func<int, long>? balance = null)
        {
            claimed ??= session.GetClaimedTaskIds().Contains;
            storyClaimed ??= session.stage.FinishedTasks.Contains;
            balance ??= itemId => session.inventory.Items.Where(item => item.Id == itemId).Sum(item => (long)item.Count);
            code = 0;
            TaskClaimKind kind;
            string key;
            bool achieved;
            List<RewardGoodsTable> goods;
            TaskTable? taskRow = TaskRowsById.Value.GetValueOrDefault(taskId);
            TaskTable? task = TransfiniteTasks(session).FirstOrDefault(row => row.Id == taskId);
            TaskTable? guildTask = GuildAchievementTasksById.Value.GetValueOrDefault(taskId);
            if (guildTask is not null)
            {
                kind = TaskClaimKind.GuildAchievement;
                key = $"guild-achievement:{taskId}";
                achieved = BuildGuildAchievementProgress(session, claimed).Any(row => row.TaskId == taskId && row.State == TaskStateAchieved);
                goods = RewardHandler.GetRewardGoods(guildTask.RewardId ?? 0);
            }
            else if (task is not null)
            {
                kind = TaskClaimKind.Transfinite;
                key = $"transfinite-task:{taskId}";
                achieved = session.player.MissionProgress.ConditionCounters.GetValueOrDefault(task.Condition) >= (task.Result ?? 1);
                goods = RewardHandler.GetRewardGoods(task.RewardId ?? 0);
            }
            else if (PassportModule.IsActivePassportTask(session, taskId))
            {
                task = taskRow is { Type: 51 } ? taskRow : null;
                if (task is null) { code = 20026007; return null; }
                kind = TaskClaimKind.Passport;
                key = PassportModule.PassportTaskClaimKey(session, taskId);
                achieved = PassportTaskValue(session, task, balance) >= (task.Result ?? 1);
                goods = RewardHandler.GetRewardGoods(task.RewardId ?? 0);
            }
            else if (taskRow is { Type: 84 } && IsActiveAccumulateExpendTask(taskId, ProgressClock()))
            {
                kind = TaskClaimKind.AccumulateExpend;
                key = $"accumulate-expend-task:{taskId}";
                achieved = BuildAccumulateExpendTaskProgress(session).Any(row => row.TaskId == taskId && row.State == TaskStateAchieved);
                goods = RewardHandler.GetRewardGoods(taskRow.RewardId ?? 0);
            }
            else if (taskRow is not null && IsLinkageDrawTask(taskRow))
            {
                kind = TaskClaimKind.LinkageDraw;
                key = $"linkage-draw-task:{taskId}";
                achieved = BuildLinkageDrawTaskProgress(session, claimed).Any(row => row.TaskId == taskId && row.State == TaskStateAchieved);
                goods = RewardHandler.GetRewardGoods(taskRow.RewardId ?? 0);
            }
            else if (taskRow is not null && IsEnvelopeTask(taskRow))
            {
                kind = TaskClaimKind.Envelope;
                key = EnvelopeTaskClaimKey(taskRow, session.player.MissionProgress.DailyResetDay);
                achieved = BuildEnvelopeTaskProgress(session, claimed, balance).Any(row => row.TaskId == taskId && row.State == TaskStateAchieved);
                goods = RewardHandler.GetRewardGoods(taskRow.RewardId ?? 0);
            }
            else if (taskRow is not null && IsFangKuaiTask(taskRow))
            {
                kind = TaskClaimKind.FangKuai;
                key = $"fangkuai-task:{taskId}";
                achieved = BuildFangKuaiTaskProgress(session, claimed).Any(row => row.TaskId == taskId && row.State == TaskStateAchieved);
                goods = RewardHandler.GetRewardGoods(taskRow.RewardId ?? 0);
            }
            else if (taskRow is not null && IsPunishaarTask(taskRow))
            {
                kind = TaskClaimKind.Punishaar;
                key = $"punishaar-task:{taskId}";
                achieved = BuildPunishaarTaskProgress(session, claimed).Any(row => row.TaskId == taskId && row.State == TaskStateAchieved);
                goods = RewardHandler.GetRewardGoods(taskRow.RewardId ?? 0);
            }
            else if (taskRow is not null && IsReformTask(taskRow))
            {
                kind = TaskClaimKind.Reform;
                key = $"reform-task:{taskId}";
                achieved = BuildReformTaskProgress(session, claimed).Any(row => row.TaskId == taskId && row.State == TaskStateAchieved);
                goods = RewardHandler.GetRewardGoods(taskRow.RewardId ?? 0);
            }
            else if (taskRow is not null && IsTransfiniteTowerTask(taskRow))
            {
                kind = TaskClaimKind.TransfiniteTower;
                key = $"transfinite-tower-task:{taskId}";
                achieved = BuildTransfiniteTowerTaskProgress(session, claimed).Any(row => row.TaskId == taskId && row.State == TaskStateAchieved);
                goods = RewardHandler.GetRewardGoods(taskRow.RewardId ?? 0);
            }
            else if (taskRow is not null && IsCerberusGameTask(taskRow))
            {
                kind = TaskClaimKind.CerberusGame;
                key = $"cerberus-game-task:{taskId}";
                achieved = BuildCerberusGameTaskProgress(session, claimed).Any(row => row.TaskId == taskId && row.State == TaskStateAchieved);
                goods = RewardHandler.GetRewardGoods(taskRow.RewardId ?? 0);
            }
            else if (IsSkyTowerActivityTask(taskId) && SkyTowerModule.Catalog.Value[taskId] is { } skyTower)
            {
                kind = TaskClaimKind.SkyTower;
                key = SkyTowerClaimKey(session, taskId);
                achieved = BuildSkyTowerTaskProgress(session, claimed).Any(row => row.TaskId == taskId && row.State == TaskStateAchieved);
                goods = RewardHandler.GetRewardGoods(skyTower.Row.RewardId ?? 0);
            }
            else if (EventTasks.Value.GetValueOrDefault(taskId) is { } eventTask)
            {
                kind = TaskClaimKind.Event;
                key = $"event-task:{taskId}";
                achieved = BuildEventTaskProgress(session, claimed).Any(row => row.TaskId == taskId && row.State == TaskStateAchieved);
                goods = RewardHandler.GetRewardGoods(eventTask.Task.RewardId ?? 0);
            }
            else if (DayTasks.Value.GetValueOrDefault(taskId) is { } dayTask)
            {
                kind = TaskClaimKind.DayTask;
                key = DayTaskClaimKey(taskId, session.player.MissionProgress.DailyResetDay);
                achieved = BuildDayTaskProgress(session, claimed, balance).Any(row => row.TaskId == taskId && row.State == TaskStateAchieved);
                goods = RewardHandler.GetRewardGoods(dayTask.Task.RewardId ?? 0);
            }
            else if (CurrentTasksById.Value.GetValueOrDefault(taskId) is { } current)
            {
                kind = TaskClaimKind.Current;
                key = current.Type switch
                {
                    2 => $"current-task:{taskId}:{session.player.MissionProgress.DailyResetDay}",
                    3 => $"current-task:{taskId}:{session.player.MissionProgress.WeeklyResetWeek}",
                    10 => $"current-task:{taskId}:{session.player.SimulatedBattlefield.ArenaActivityNo}",
                    _ => $"current-task:{taskId}"
                };
                achieved = EvaluateCurrentTask(session, current, DateTimeOffset.UtcNow, claimed, balance).State == TaskStateAchieved;
                goods = GetCurrentRewardGoods(current.RewardId);
            }
            else if (taskRow is not null && IsDormTask(taskRow))
            {
                kind = TaskClaimKind.Dorm;
                key = taskRow.Type == DormDailyTaskType ? $"dorm-task:{taskId}:{session.player.MissionProgress.DailyResetDay}" : $"dorm-task:{taskId}";
                achieved = BuildDormTaskProgress(session).Any(row => row.TaskId == taskId && row.State == TaskStateAchieved);
                goods = RewardHandler.GetRewardGoods(taskRow.RewardId ?? 0);
            }
            else if (StoryTasksById.GetValueOrDefault(taskId) is { } story)
            {
                kind = TaskClaimKind.Story;
                key = $"story-task:{taskId}";
                achieved = BuildStoryTaskProgress(session, storyClaimed).Any(row => row.TaskId == taskId && row.State == TaskStateAchieved);
                goods = RewardHandler.GetRewardGoods(story.RewardId);
            }
            else if (AffectionStoryTasksById.Value.GetValueOrDefault(taskId) is { } affectionStory)
            {
                kind = TaskClaimKind.AffectionStory;
                key = $"affection-story-task:{taskId}";
                achieved = BuildAffectionStoryTaskProgress(session, claimed).Any(row => row.TaskId == taskId && row.State == TaskStateAchieved);
                goods = RewardHandler.GetRewardGoods(affectionStory.RewardId ?? 0);
            }
            else if (SameColorTaskRow(taskId) is { } sameColor)
            {
                kind = TaskClaimKind.SameColorGame;
                key = SameColorGameModule.GetTaskClaimKey(session.player, taskId);
                ConditionTable? sameColorCondition = SameColorTaskCondition(sameColor);
                achieved = SameColorGameModule.IsTaskAvailable(session.player, taskId)
                    && sameColorCondition is { Type: int sameColorConditionType }
                    && SameColorGameModule.GetConditionProgress(session.player, sameColorConditionType, sameColorCondition.Params)
                        >= SameColorTaskTarget(sameColor, sameColorCondition);
                goods = RewardHandler.GetRewardGoods(sameColor.RewardId ?? 0);
            }
            else if (taskRow is not null && MentorModule.IsMentorTask(taskRow))
            {
                kind = TaskClaimKind.Mentor;
                key = taskRow.Type == MentorModule.TaskTypeWeekly
                    ? $"mentor-task:{taskId}:{MentorModule.EnsureState(session.player).WeeklyResetKey}"
                    : $"mentor-task:{taskId}";
                (int _, int _, int mentorTaskState) = MentorModule.EvaluateMentorTaskForPlayer(session.player, taskId);
                achieved = mentorTaskState == TaskStateAchieved;
                goods = taskRow.RewardId is > 0 ? RewardHandler.GetRewardGoods(taskRow.RewardId.Value) : [];
            }
            else
            {
                task = LifeTreeTasksById.Value.GetValueOrDefault(taskId);
                if (task is null) { code = 20026005; return null; }
                kind = TaskClaimKind.LifeTree;
                key = $"lifetree-task:{taskId}";
                achieved = session.player.MissionProgress.ConditionCounters.GetValueOrDefault(task.Condition) >= Math.Max(1, task.Result ?? 1);
                goods = RewardHandler.GetRewardGoods(task.RewardId ?? 0);
            }
            if (kind == TaskClaimKind.Story ? storyClaimed(taskId) : claimed(taskId)) code = 20026006;
            else if (!achieved) code = 20026007;
            else if (goods.Count == 0 && !(kind == TaskClaimKind.Mentor && taskRow?.Type == MentorModule.TaskTypeWeekly)) code = 20026003;
            return code == 0 ? new(taskId, kind, key, goods) : null;
        }

        /// <summary>
        /// The receipt key that claiming the mission writes, and whether the claim is kept with the story records
        /// (<c>stage.FinishedTasks</c>) rather than the player's claimed missions. The key is null when the mission
        /// has no reward to claim or is not achieved. Used by the database tool to make a claim undone.
        /// </summary>
        internal static string? TaskClaimKeyFor(Session session, int taskId, out bool story)
        {
            PreparedTaskClaim? plan = PrepareTaskClaim(session, taskId, out _, _ => false, _ => false);
            story = plan?.Kind == TaskClaimKind.Story || StoryTasksById.ContainsKey(taskId);
            return plan?.ClaimKey;
        }

        private static FinishTaskResponse ClaimTaskReward(Session session, int taskId, bool pushSync,
            out RewardApplicationResult? transfiniteApplication, out RewardApplicationResult? passportApplication, out TaskClaimKind? claimedKind)
        {
            transfiniteApplication = null;
            passportApplication = null;
            claimedKind = null;
            EnsureMissionResets(session);
            if (GuildWarModule.TryGetTaskProgress(session, taskId, out _, out _))
            {
                try
                {
                    List<RewardGoods> rewards = [];
                    GuildModule.Commit(session, GuildModule.RequireMembership(session), mutation =>
                        rewards = GuildWarModule.ClaimTask(mutation, taskId));
                    return new() { RewardGoodsList = rewards };
                }
                catch (AscNet.Common.ServerCodeException exception) { return new() { Code = exception.Code }; }
            }
            PreparedTaskClaim? plan = PrepareTaskClaim(session, taskId, out int code);
            if (plan is null) return new() { Code = code };
            RewardApplicationResult application;
            try
            {
                application = plan.Goods.Count > 0
                    ? RewardHandler.ApplyRewardsOnceAndPersist([new RewardGrant(plan.ClaimKey, plan.Goods)], session)
                    : new RewardApplicationResult();
                if (plan.Kind == TaskClaimKind.Story)
                {
                    session.stage.FinishedTasks.Add(taskId);
                    try { session.stage.SaveChecked(); }
                    catch { session.stage.FinishedTasks.Remove(taskId); throw; }
                }
                else
                {
                    session.player.MissionProgress.ClaimedTaskIds.Add(taskId);
                    try { session.player.SaveChecked(); }
                    catch
                    {
                        session.player.MissionProgress.ClaimedTaskIds.Remove(taskId);
                        session.InvalidateClaimedTaskIdsCache();
                        throw;
                    }
                }
            }
            catch (Exception exception)
            {
                session.log.Error($"Failed to persist task reward {taskId}: {exception}");
                return new() { Code = 20026003 };
            }
            if (plan.Kind == TaskClaimKind.Mentor)
                MentorModule.OnStudentWeeklyTaskCompleted(session, taskId);
            if (plan.Goods.Any(good => good.TemplateId == Inventory.DailyActiveness))
                MentorModule.CheckTeacherDailyActivation(session);
            claimedKind = plan.Kind;
            if (plan.Kind == TaskClaimKind.Transfinite) transfiniteApplication = application;
            else if (plan.Kind == TaskClaimKind.Passport)
            {
                passportApplication = application;
                if (plan.Goods.Any(good => good.TemplateId == Inventory.PassportExp))
                    session.SendPush(new NotifyPassportBaseInfo { BaseInfo = PassportModule.ReadBaseInfo(session, session.player.Passport.ActivityId) });
            }
            else
            {
                application.SendPushes(session);
                if (pushSync) SendClaimedKindTaskSync(session, plan.Kind, [taskId]);
            }
            // Linkage-draw rewards feed the client's draw-show UI, which needs retail draw shape (Id 0, resolved template).
            return new() { RewardGoodsList = plan.Kind == TaskClaimKind.LinkageDraw
                ? application.ResolvedRewards.Select(DrawModule.ToDrawRewardGoods).ToList()
                : application.RewardGoods };
        }

        private static void SendClaimedKindTaskSync(Session session, TaskClaimKind kind, IReadOnlyCollection<int> claimedTaskIds)
        {
            HashSet<int> selected = claimedTaskIds.ToHashSet();
            uint recordTime = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            HashSet<int> claimedSet = session.GetClaimedTaskIds();
            Func<int, bool> claimedLookup = claimedSet.Contains;
            Dictionary<uint, Session.TaskSyncState>? lastSent = session.LastSentTasks;
            List<SyncTask> tasks = [];

            void CollectMission(IEnumerable<MissionTaskProgress> source, bool includeChangedInSource = false)
            {
                foreach (MissionTaskProgress p in source)
                {
                    bool isSelected = selected.Contains(p.TaskId);
                    var state = new Session.TaskSyncState(p.State, (uint)p.ConditionId, p.Value);
                    bool changedFromBaseline = lastSent is not null
                        && (!lastSent.TryGetValue((uint)p.TaskId, out Session.TaskSyncState prev) || !prev.Equals(state));
                    if (!isSelected && !(includeChangedInSource && changedFromBaseline))
                        continue;
                    if (lastSent is not null)
                        lastSent[(uint)p.TaskId] = state;
                    tasks.Add(ToSyncTask(p, recordTime));
                }
            }

            switch (kind)
            {
                case TaskClaimKind.Story:
                    foreach (StoryTaskProgress p in BuildStoryTaskProgress(session))
                    {
                        var state = new Session.TaskSyncState(p.State, (uint)p.ConditionId, p.Value);
                        bool isSelected = selected.Contains(p.TaskId);
                        bool changedFromBaseline = lastSent is not null
                            && (!lastSent.TryGetValue((uint)p.TaskId, out Session.TaskSyncState prev) || !prev.Equals(state));
                        if (!isSelected && !changedFromBaseline)
                            continue;
                        if (lastSent is not null)
                            lastSent[(uint)p.TaskId] = state;
                        tasks.Add(ToSyncTask(p));
                    }
                    break;
                case TaskClaimKind.Passport:
                    CollectMission(BuildPassportTaskProgress(session));
                    break;
                case TaskClaimKind.AccumulateExpend:
                    CollectMission(BuildAccumulateExpendTaskProgress(session));
                    break;
                case TaskClaimKind.LinkageDraw:
                    CollectMission(BuildLinkageDrawTaskProgress(session, claimedLookup));
                    break;
                case TaskClaimKind.Envelope:
                    CollectMission(BuildEnvelopeTaskProgress(session, claimedLookup));
                    break;
                case TaskClaimKind.FangKuai:
                    CollectMission(BuildFangKuaiTaskProgress(session, claimedLookup));
                    break;
                case TaskClaimKind.Punishaar:
                    CollectMission(BuildPunishaarTaskProgress(session, claimedLookup));
                    break;
                case TaskClaimKind.Reform:
                    CollectMission(BuildReformTaskProgress(session, claimedLookup));
                    break;
                case TaskClaimKind.TransfiniteTower:
                    CollectMission(BuildTransfiniteTowerTaskProgress(session, claimedLookup));
                    break;
                case TaskClaimKind.CerberusGame:
                    CollectMission(BuildCerberusGameTaskProgress(session, claimedLookup));
                    break;
                case TaskClaimKind.SkyTower:
                    CollectMission(BuildSkyTowerTaskProgress(session, claimedLookup));
                    break;
                case TaskClaimKind.Event:
                    CollectMission(BuildEventTaskProgress(session, claimedLookup));
                    break;
                case TaskClaimKind.DayTask:
                    CollectMission(BuildDayTaskProgress(session, claimedLookup));
                    break;
                case TaskClaimKind.LifeTree:
                    CollectMission(BuildLifeTreeTaskProgress(session));
                    break;
                case TaskClaimKind.SameColorGame:
                    CollectMission(BuildSameColorTaskProgress(session));
                    break;
                case TaskClaimKind.GuildAchievement:
                    CollectMission(BuildGuildAchievementProgress(session, claimedLookup), includeChangedInSource: true);
                    break;
                case TaskClaimKind.AffectionStory:
                    CollectMission(BuildAffectionStoryTaskProgress(session, claimedLookup));
                    break;
                case TaskClaimKind.Mentor:
                    CollectMission(BuildMentorTaskProgress(session));
                    break;
                default:
                    SendTaskSync(session);
                    return;
            }

            if (tasks.Count > 0)
                session.SendPush(new NotifyTask { Tasks = new() { Tasks = tasks } });
        }

        private static void HandleTheatre3MultiTaskRequest(Session session, Packet.Request packet, IReadOnlyCollection<int> taskIds)
        {
            Theatre3Module.Handle<FinishMultiTaskRequest, FinishMultiTaskResponse>(session, packet, (mutation, body, result) =>
            {
                // Guild War claims need their own seasonal journal; never partially commit a cross-journal batch.
                if (body.TaskIds.Any(taskId => GuildWarModule.TryGetTaskProgress(session, taskId, out _, out _)))
                {
                    result.NotDealTaskIds.AddRange(body.TaskIds.Distinct());
                    return;
                }
                HashSet<int> biancaIds = BiancaTheatreModule.MetaTasks().Select(task => task.Id).ToHashSet();
                foreach (int taskId in body.TaskIds.Distinct())
                {
                    if (Theatre3Module.IsMetaTask(taskId))
                    {
                        if (!Theatre3Module.CanClaim(mutation, taskId)) { result.NotDealTaskIds.Add(taskId); continue; }
                        result.RewardGoodsList.AddRange(Theatre3Module.Claim(mutation, taskId));
                        result.SuccessTaskIds.Add(taskId);
                        continue;
                    }
                    if (biancaIds.Contains(taskId))
                    {
                        BiancaTheatreModule.Mutation bianca = new(session);
                        FinishTaskResponse claim = BiancaTheatreModule.ClaimMetaTask(bianca, taskId);
                        if (claim.Code != 0) { result.NotDealTaskIds.Add(taskId); continue; }
                        if (bianca.Goods.Count > 0) mutation.Grant(new RewardGrant($"bianca-task:{taskId}", bianca.Goods));
                        mutation.MarkTaskClaimed(taskId);
                        mutation.RecordBiancaTaskProgress(bianca.State.TaskProgress, bianca.State.ReachedChapterIds);
                        mutation.Push(BuildBiancaTaskSync(bianca.State, mutation.IsTaskClaimed));
                        result.SuccessTaskIds.Add(taskId);
                        result.RewardGoodsList.AddRange(claim.RewardGoodsList);
                        continue;
                    }
                    PreparedTaskClaim? plan = PrepareTaskClaim(session, taskId, out _, mutation.IsTaskClaimed, mutation.IsStoryTaskClaimed, mutation.Balance);
                    if (plan is null) { result.NotDealTaskIds.Add(taskId); continue; }
                    mutation.Grant(new RewardGrant(plan.ClaimKey, plan.Goods));
                    if (plan.Kind == TaskClaimKind.Story) mutation.MarkStoryTaskClaimed(taskId);
                    else mutation.MarkTaskClaimed(taskId);
                    result.SuccessTaskIds.Add(taskId);
                    result.RewardGoodsList.AddRange(plan.Goods.Select(row => new RewardGoods
                    {
                        Id = row.Id, TemplateId = row.TemplateId, Count = row.Count,
                        RewardType = (int)(RewardHandler.GetRewardType(row) ?? throw new InvalidOperationException($"Unsupported task reward {row.Id}."))
                    }));
                }
            }, static (result, code) => result.Code = code, afterCommit: committed => SendBiancaTaskClaimUpdates(committed, taskIds));
        }

        private static void HandleBiancaMultiTaskRequest(Session session, Packet.Request packet, IReadOnlyCollection<int> taskIds)
        {
            BiancaTheatreModule.Handle<FinishMultiTaskRequest, FinishMultiTaskResponse>(session, packet, (mutation, body, result) =>
            {
                HashSet<int> biancaIds = BiancaTheatreModule.MetaTasks().Select(task => task.Id).ToHashSet();
                foreach (int taskId in body.TaskIds.Distinct())
                {
                    if (biancaIds.Contains(taskId))
                    {
                        FinishTaskResponse claim = BiancaTheatreModule.ClaimMetaTask(mutation, taskId);
                        if (claim.Code != 0) { result.NotDealTaskIds.Add(taskId); continue; }
                        result.SuccessTaskIds.Add(taskId);
                        result.RewardGoodsList.AddRange(claim.RewardGoodsList);
                        continue;
                    }
                    if (GuildWarModule.TryGetTaskProgress(session, taskId, out _, out _))
                    {
                        FinishTaskResponse claim = ClaimTaskReward(session, taskId, false, out _, out _, out _);
                        if (claim.Code != 0) { result.NotDealTaskIds.Add(taskId); continue; }
                        result.SuccessTaskIds.Add(taskId);
                        result.RewardGoodsList.AddRange(claim.RewardGoodsList);
                        continue;
                    }
                    PreparedTaskClaim? plan = PrepareTaskClaim(session, taskId, out _, mutation.IsTaskClaimed, mutation.IsStoryTaskClaimed, mutation.Balance);
                    if (plan is null) { result.NotDealTaskIds.Add(taskId); continue; }
                    List<RewardGoods> goods = plan.Goods.Select(row => new RewardGoods
                    {
                        Id = row.Id, TemplateId = row.TemplateId, Count = row.Count,
                        RewardType = (int)(RewardHandler.GetRewardType(row) ?? throw new InvalidOperationException($"Unsupported task reward {row.Id}."))
                    }).ToList();
                    mutation.AddRewardGrant(plan.ClaimKey, plan.Goods);
                    if (plan.Kind == TaskClaimKind.Story) mutation.MarkStoryTaskClaimed(taskId);
                    else mutation.MarkTaskClaimed(taskId);
                    result.SuccessTaskIds.Add(taskId);
                    result.RewardGoodsList.AddRange(goods);
                }
            }, static (result, code) => result.Code = code, committed => SendBiancaTaskClaimUpdates(committed, taskIds));
        }

        private static void SendBiancaTaskClaimUpdates(Session session, IReadOnlyCollection<int> taskIds)
        {
            SendTaskSync(session);
            if (taskIds.Any(id => session.player.MissionProgress.ClaimedTaskIds.Contains(id) || session.stage.FinishedTasks.Contains(id)))
                WheelchairManualGuideManager.SendUpdate(session);
            if (taskIds.Any(id => PassportModule.IsActivePassportTask(session, id)))
                session.SendPush(new NotifyPassportBaseInfo { BaseInfo = PassportModule.ReadBaseInfo(session, session.player.Passport.ActivityId) });
        }

        private static List<StoryTaskProgress> BuildStoryTaskProgress(Session session, Func<int, bool>? claimed = null, bool snapshotOnly = false)
        {
            CurrentEvalContext context = CurrentEvalContext.Create();
            try
            {
                return BuildStoryTaskProgressCore(session, claimed, snapshotOnly, ref context);
            }
            finally
            {
                context.Release();
            }
        }

        [ThreadStatic]
        private static Dictionary<int, int>? ScratchStoryProgressCache;

        private static Dictionary<int, int> RentStoryProgressCache(int capacity)
        {
            Dictionary<int, int>? cache = ScratchStoryProgressCache;
            if (cache is not null)
            {
                ScratchStoryProgressCache = null;
                cache.Clear();
                return cache;
            }
            return new Dictionary<int, int>(capacity);
        }

        private static void ReturnStoryProgressCache(Dictionary<int, int> cache)
        {
            cache.Clear();
            ScratchStoryProgressCache = cache;
        }

        private static void SyncSnapshotStoryTasks(
            Session session,
            Dictionary<uint, Session.TaskSyncState> lastSent,
            ref List<SyncTask>? changed,
            ref CurrentEvalContext context)
        {
            StoryTaskTable[] ordered = SnapshotStoryTasksByPriority.Value;
            if (ordered.Length == 0)
                return;
            IReadOnlyDictionary<int, StoryTaskTable> tasks = StoryTasksById;
            IReadOnlyDictionary<int, StoryTaskConditionTable> conditions = StoryConditionsById;
            HashSet<int>? finishedSet = session.GetFinishedStoryTaskIds();
            Dictionary<int, int> progressCache = RentStoryProgressCache(ordered.Length);
            int? skillUpgradeCount = null;
            try
            {
                for (int i = 0; i < ordered.Length; i++)
                {
                    StoryTaskTable task = ordered[i];
                    uint id = (uint)task.Id;
                    bool isClaimed = finishedSet is not null && finishedSet.Contains(task.Id);
                    if (isClaimed && lastSent.TryGetValue(id, out var prevFinished)
                        && prevFinished.State == TaskStateFinish && prevFinished.ScheduleValue == task.Result
                        && prevFinished.ScheduleId == (uint)task.Condition)
                    {
                        continue;
                    }
                    int progress = isClaimed
                        ? task.Result
                        : EvaluateStoryTaskProgressCached(session, task, tasks, conditions, finishedSet, null, progressCache, ref context, ref skillUpgradeCount);
                    int taskState = isClaimed
                        ? TaskStateFinish
                        : progress >= task.Result ? TaskStateAchieved : TaskStateActive;
                    var state = new Session.TaskSyncState(taskState, (uint)task.Condition, progress);
                    if (lastSent.TryGetValue(id, out var previous) && previous.Equals(state))
                        continue;
                    lastSent[id] = state;
                    (changed ??= []).Add(ToSyncTask(new StoryTaskProgress(task.Id, task.Condition, progress, taskState)));
                }
            }
            finally
            {
                ReturnStoryProgressCache(progressCache);
            }
        }

        private static int EvaluateStoryTaskProgressCached(
            Session session,
            StoryTaskTable task,
            IReadOnlyDictionary<int, StoryTaskTable> tasks,
            IReadOnlyDictionary<int, StoryTaskConditionTable> conditions,
            HashSet<int>? finishedSet,
            Func<int, bool>? claimed,
            Dictionary<int, int> progressCache,
            ref CurrentEvalContext evalCtx,
            ref int? skillUpgradeCount)
        {
            if (claimed is not null ? claimed(task.Id) : finishedSet is not null && finishedSet.Contains(task.Id))
                return task.Result;

            if (progressCache.TryGetValue(task.Id, out int cachedProgress))
                return cachedProgress;

            int conditionId = task.Condition;
            int progress = 0;
            if (conditionId != 0 && conditions.TryGetValue(conditionId, out StoryTaskConditionTable? condition))
            {
                progress = EvaluateStoryTaskCondition(session, condition, tasks, conditions, finishedSet, claimed, progressCache, ref evalCtx, ref skillUpgradeCount);
            }

            progress = Math.Min(progress, task.Result);
            progressCache[task.Id] = progress;
            return progress;
        }

        private static List<StoryTaskProgress> BuildStoryTaskProgressCore(Session session, Func<int, bool>? claimed, bool snapshotOnly, ref CurrentEvalContext context)
        {
            IReadOnlyDictionary<int, StoryTaskTable> tasks = StoryTasksById;
            IReadOnlyDictionary<int, StoryTaskConditionTable> conditions = StoryConditionsById;
            StoryTaskTable[] ordered = snapshotOnly ? SnapshotStoryTasksByPriority.Value : StoryTasksByPriority.Value;
            HashSet<int>? finishedSet = claimed is null ? session.GetFinishedStoryTaskIds() : null;
            Dictionary<int, int> progressCache = RentStoryProgressCache(ordered.Length);
            int? skillUpgradeCount = null;
            List<StoryTaskProgress> result = new(ordered.Length);
            try
            {
                for (int i = 0; i < ordered.Length; i++)
                {
                    StoryTaskTable task = ordered[i];
                    bool isClaimed = claimed is not null ? claimed(task.Id) : finishedSet is not null && finishedSet.Contains(task.Id);
                    int progress = isClaimed
                        ? task.Result
                        : EvaluateStoryTaskProgressCached(session, task, tasks, conditions, finishedSet, claimed, progressCache, ref context, ref skillUpgradeCount);
                    int state = isClaimed
                        ? TaskStateFinish
                        : progress >= task.Result ? TaskStateAchieved : TaskStateActive;
                    result.Add(new StoryTaskProgress(task.Id, task.Condition, progress, state));
                }
            }
            finally
            {
                ReturnStoryProgressCache(progressCache);
            }
            return result;
        }

        private static int EvaluateStoryTaskCondition(Session session, StoryTaskConditionTable condition,
            IReadOnlyDictionary<int, StoryTaskTable> tasks,
            IReadOnlyDictionary<int, StoryTaskConditionTable> conditions,
            HashSet<int>? finishedSet,
            Func<int, bool>? claimed,
            Dictionary<int, int> progressCache,
            ref CurrentEvalContext context, ref int? skillUpgradeCount)
        {
            switch (condition.Type)
            {
                case 10202:
                    return HasCompletedPrologue(session) ? 1 : 0;
                case 12102:
                    return context.CountEquippedStoryGear(session, condition.Params);
                case 12201:
                    return context.CountQualifyingEquipment(session, condition.Params);
                case 13102:
                    return CountCharactersAtQuality(session, condition.Params, ref context);
                case 13207:
                    if (skillUpgradeCount is null)
                    {
                        int sum = 0;
                        List<CharacterData> chars = session.character.Characters;
                        for (int i = 0; i < chars.Count; i++)
                        {
                            List<CharacterSkill> skills = chars[i].SkillList;
                            for (int j = 0; j < skills.Count; j++)
                            {
                                int diff = skills[j].Level - 1;
                                if (diff > 0) sum += diff;
                            }
                        }
                        skillUpgradeCount = sum;
                    }
                    return skillUpgradeCount.Value;
                case 15201:
                case 15220:
                case 15222:
                case 15219:
                    return HasPassedEveryStageParam(session, condition) ? 1 : 0;
                case 17203:
                {
                    int count = 0;
                    List<int> parameters = condition.Params;
                    for (int i = 1; i < parameters.Count; i++)
                    {
                        if (tasks.TryGetValue(parameters[i], out StoryTaskTable? child)
                            && EvaluateStoryTaskProgressCached(session, child, tasks, conditions, finishedSet, claimed, progressCache, ref context, ref skillUpgradeCount) >= child.Result)
                        {
                            count++;
                        }
                    }
                    return count;
                }
                default:
                    return 0;
            }
        }

        private static int CountEquippedStoryGear(Session session, List<int> parameters)
        {
            int requiredQuality = parameters.Count > 5 ? parameters[5] : 0;
            List<EquipData> equips = session.character.Equips;
            if (equips.Count == 0)
                return 0;
            IReadOnlyDictionary<uint, EquipTable> equipRows = EquipRowsById.Value;
            int count = 0;
            for (int i = 0; i < equips.Count; i++)
            {
                EquipData equip = equips[i];
                if (equip.CharacterId > 0 && !equip.IsRecycle
                    && equipRows.TryGetValue(equip.TemplateId, out EquipTable? row)
                    && row.Quality >= requiredQuality)
                {
                    count++;
                }
            }
            return count;
        }

        private static bool HasCompletedPrologue(Session session)
        {
            foreach (StageDatum stage in session.stage.Stages.Values)
            {
                if (stage.Passed)
                    return true;
            }
            return false;
        }

        private static bool HasPassedEveryStageParam(Session session, StoryTaskConditionTable condition)
        {
            List<int> parameters = condition.Params;
            bool found = false;
            for (int i = 0; i < parameters.Count; i++)
            {
                int stageId = parameters[i];
                if (stageId < 10_000_000)
                    continue;
                found = true;
                if (!HasPassedStage(session, stageId))
                    return false;
            }
            return found;
        }

        private static int CountCompletedChildTasks(StoryTaskConditionTable condition, IReadOnlyDictionary<int, StoryTaskTable> tasks, Func<StoryTaskTable, int> getProgress)
        {
            int count = 0;
            List<int> parameters = condition.Params;
            for (int i = 1; i < parameters.Count; i++)
            {
                if (tasks.TryGetValue(parameters[i], out StoryTaskTable? task) && getProgress(task) >= task.Result)
                    count++;
            }
            return count;
        }

        private readonly record struct TaskTimeWindow(DateTimeOffset? Start, DateTimeOffset? End, bool StartValid, bool EndValid, bool HasBounds)
        {
            public readonly long StartUnix = Start?.ToUnixTimeSeconds() ?? long.MinValue;
            public readonly long EndUnix = End?.ToUnixTimeSeconds() ?? long.MaxValue;

            public bool IsActiveAt(DateTimeOffset now) => IsActiveAt(now.ToUnixTimeSeconds());

            public bool IsActiveAt(long nowUnix) =>
                StartValid && EndValid && nowUnix >= StartUnix && nowUnix < EndUnix;
        }

        private static TaskTimeWindow ParseTaskTimeWindow(string? startTime, string? endTime)
        {
            bool hasStart = !string.IsNullOrWhiteSpace(startTime);
            bool hasEnd = !string.IsNullOrWhiteSpace(endTime);
            DateTimeOffset? start = null;
            bool startValid = true;
            if (hasStart)
            {
                startValid = TryParseCurrentTaskTime(startTime!, out DateTimeOffset parsedStart);
                if (startValid)
                    start = parsedStart;
            }
            DateTimeOffset? end = null;
            bool endValid = true;
            if (hasEnd)
            {
                endValid = TryParseCurrentTaskTime(endTime!, out DateTimeOffset parsedEnd);
                if (endValid)
                    end = parsedEnd;
            }
            return new TaskTimeWindow(start, end, startValid, endValid, hasStart || hasEnd);
        }

        private static TaskTimeWindow GetCurrentTaskTimeWindow(CurrentTaskTable task) =>
            CurrentTaskTimeWindows.Value.TryGetValue(task.Id, out TaskTimeWindow cached)
                ? cached
                : ParseTaskTimeWindow(task.StartTime, task.EndTime);

        private static Func<int> CreateGuildLevelResolver(Session session)
        {
            int? cachedGuildLevel = null;
            return () => cachedGuildLevel ??=
                GuildModule.FindMembership(session.player.PlayerData.Id) is { } guild
                    && GuildModule.Rank(guild, session.player.PlayerData.Id) is >= 1 and <= 4
                    ? guild.Level
                    : 0;
        }

        private static bool IsCurrentTaskVisibleAtLogin(CurrentTaskTable task, DateTimeOffset now)
        {
            TaskTimeWindow window = GetCurrentTaskTimeWindow(task);
            return window.IsActiveAt(now)
                && (!CurrentTaskTimeIds.Value.TryGetValue(task.Id, out int[]? timeIds) || timeIds.Any(timeId => ActivityScheduleService.IsOpen(timeId, now)))
                && (task.LoginVisible == 1 || task.Type is 4 or 5 or 6 or 7 or 71 or 91 || window.HasBounds);
        }

        private static bool IsTaskActive(CurrentTaskTable task, DateTimeOffset now) =>
            GetCurrentTaskTimeWindow(task).IsActiveAt(now)
            && (!CurrentTaskTimeIds.Value.TryGetValue(task.Id, out int[]? timeIds) || timeIds.Any(timeId => ActivityScheduleService.IsOpen(timeId, now)));

        private static bool TryParseCurrentTaskTime(string value, out DateTimeOffset result)
        {
            return DateTimeOffset.TryParseExact(
                value,
                CurrentTaskTimeFormat,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out result);
        }

        private readonly record struct EquipSummary(uint TemplateId, uint CharacterId, int Quality, int Site, int Breakthrough, int Level);

        [ThreadStatic]
        private static Dictionary<uint, long>? ScratchCharacterPowers;
        [ThreadStatic]
        private static Dictionary<int, CharacterData>? ScratchCharactersById;
        [ThreadStatic]
        private static List<EquipSummary>? ScratchEquipSummaries;
        [ThreadStatic]
        private static int[]? ScratchEquippedByQuality;

        private struct CurrentEvalContext
        {
            public int GuildLevel;
            public long CoinBalance;
            public byte EquipGuideHasFinishedTarget;
            public byte EquipGuideCurrentGoalComplete;
            public Dictionary<uint, long>? CharacterPowers;
            private Dictionary<int, CharacterData>? _charactersById;
            private List<EquipSummary>? _equipSummaries;
            private int[]? _equippedByQuality;
            private int _equippedOverflowQualityCount;

            public static CurrentEvalContext Create() => new()
            {
                GuildLevel = -1,
                CoinBalance = -1,
            };

            public void Release()
            {
                if (CharacterPowers is not null)
                {
                    CharacterPowers.Clear();
                    ScratchCharacterPowers = CharacterPowers;
                    CharacterPowers = null;
                }
                if (_charactersById is not null)
                {
                    _charactersById.Clear();
                    ScratchCharactersById = _charactersById;
                    _charactersById = null;
                }
                if (_equipSummaries is not null)
                {
                    _equipSummaries.Clear();
                    ScratchEquipSummaries = _equipSummaries;
                    _equipSummaries = null;
                }
                if (_equippedByQuality is not null)
                {
                    ScratchEquippedByQuality = _equippedByQuality;
                    _equippedByQuality = null;
                }
            }

            public CharacterData? FindCharacter(Session session, int characterId)
            {
                List<CharacterData> chars = session.character.Characters;
                if (chars.Count == 0)
                    return null;
                if (_charactersById is null)
                {
                    Dictionary<int, CharacterData> map = ScratchCharactersById ?? new Dictionary<int, CharacterData>(Math.Max(chars.Count, 32));
                    ScratchCharactersById = null;
                    map.Clear();
                    for (int i = 0; i < chars.Count; i++)
                        map[(int)chars[i].Id] = chars[i];
                    _charactersById = map;
                }
                return _charactersById.TryGetValue(characterId, out CharacterData? found) ? found : null;
            }

            private void EnsureEquipSummaries(Session session)
            {
                if (_equipSummaries is not null)
                    return;
                List<EquipData> equips = session.character.Equips;
                List<EquipSummary> list = ScratchEquipSummaries ?? new List<EquipSummary>(Math.Max(equips.Count, 128));
                ScratchEquipSummaries = null;
                list.Clear();
                int[] byQual = ScratchEquippedByQuality ?? new int[10];
                ScratchEquippedByQuality = null;
                Array.Clear(byQual, 0, byQual.Length);
                int overflow = 0;

                IReadOnlyDictionary<uint, EquipTable> equipRows = EquipRowsById.Value;
                for (int i = 0; i < equips.Count; i++)
                {
                    EquipData eq = equips[i];
                    if (eq.IsRecycle)
                        continue;
                    if (!equipRows.TryGetValue(eq.TemplateId, out EquipTable? row))
                        continue;
                    int q = row.Quality;
                    list.Add(new EquipSummary(eq.TemplateId, (uint)eq.CharacterId, q, row.Site, eq.Breakthrough, eq.Level));
                    if (eq.CharacterId > 0)
                    {
                        if ((uint)q < (uint)byQual.Length) byQual[q]++;
                        else if (q >= byQual.Length) overflow++;
                    }
                }
                _equipSummaries = list;
                _equippedByQuality = byQual;
                _equippedOverflowQualityCount = overflow;
            }

            public int CountEquippedStoryGear(Session session, List<int> parameters)
            {
                if (session.character.Equips.Count == 0)
                    return 0;
                EnsureEquipSummaries(session);
                int requiredQuality = parameters.Count > 5 ? parameters[5] : 0;
                int[] byQual = _equippedByQuality!;
                if (requiredQuality >= byQual.Length)
                    return _equippedOverflowQualityCount;
                int start = Math.Max(0, requiredQuality);
                int count = _equippedOverflowQualityCount;
                for (int q = start; q < byQual.Length; q++)
                    count += byQual[q];
                return count;
            }

            public int CountQualifyingEquipment(Session session, List<int> parameters)
            {
                if (parameters.Count < 7 || session.character.Equips.Count == 0)
                    return 0;
                EnsureEquipSummaries(session);
                int templateFilter = parameters[1];
                int memoryTypeFilter = parameters[2];
                int weaponTypeFilter = parameters[3];
                int requiredQuality = parameters[4];
                int requiredBreakthrough = parameters[5];
                int requiredLevel = parameters[6];
                List<EquipSummary> list = _equipSummaries!;
                int count = 0;
                for (int i = 0; i < list.Count; i++)
                {
                    EquipSummary eq = list[i];
                    if (templateFilter > 0 && eq.TemplateId != templateFilter)
                        continue;
                    if (eq.Quality < requiredQuality)
                        continue;
                    if (eq.Breakthrough < requiredBreakthrough
                        || (eq.Breakthrough == requiredBreakthrough && eq.Level < requiredLevel))
                        continue;
                    if (memoryTypeFilter >= 0 && !(memoryTypeFilter == 0 && eq.Site is >= 1 and <= 6))
                        continue;
                    if (weaponTypeFilter >= 0 && !(weaponTypeFilter == 0 && eq.Site == 0))
                        continue;
                    count++;
                }
                return count;
            }

            public int GetGuildLevel(Session session)
            {
                if (GuildLevel >= 0)
                    return GuildLevel;
                GuildLevel = GuildModule.FindMembership(session.player.PlayerData.Id) is { } guild
                    && GuildModule.Rank(guild, session.player.PlayerData.Id) is >= 1 and <= 4
                    ? guild.Level
                    : 0;
                return GuildLevel;
            }

            public long GetCoinBalance(Session session)
            {
                if (CoinBalance >= 0)
                    return CoinBalance;
                long total = 0;
                List<Item> items = session.inventory.Items;
                for (int i = 0; i < items.Count; i++)
                {
                    if (items[i].Id == Inventory.Coin)
                    {
                        total = items[i].Count;
                        break;
                    }
                }
                CoinBalance = total;
                return total;
            }

            public long GetCharacterPower(Session session, CharacterData character)
            {
                if (CharacterPowers is null)
                {
                    CharacterPowers = ScratchCharacterPowers ?? new Dictionary<uint, long>(Math.Max(session.character.Characters.Count, 32));
                    ScratchCharacterPowers = null;
                    CharacterPowers.Clear();
                }
                if (!CharacterPowers.TryGetValue(character.Id, out long power))
                {
                    try
                    {
                        power = CharacterPower.Calculate(session, character);
                    }
                    catch (KeyNotFoundException)
                    {
                        // A legacy character or equip can reference a row absent from the current tables.
                        power = 0;
                    }
                    CharacterPowers[character.Id] = power;
                }
                return power;
            }

            public bool HasFinishedEquipGuideTarget(Session session)
            {
                if (EquipGuideHasFinishedTarget != 0)
                    return EquipGuideHasFinishedTarget == 2;
                IReadOnlyDictionary<int, EquipTargetTable> targets = EquipGuideTargetsById.Value;
                List<int> finished = session.player.EquipGuideData.FinishedTargets;
                bool found = false;
                for (int i = 0; i < finished.Count; i++)
                {
                    if (targets.ContainsKey(finished[i]))
                    {
                        found = true;
                        break;
                    }
                }
                EquipGuideHasFinishedTarget = found ? (byte)2 : (byte)1;
                return found;
            }

            public bool IsEquipGuideGoalComplete(Session session)
            {
                if (EquipGuideCurrentGoalComplete != 0)
                    return EquipGuideCurrentGoalComplete == 2;
                bool complete = EquipModule.IsCurrentGoalComplete(session);
                EquipGuideCurrentGoalComplete = complete ? (byte)2 : (byte)1;
                return complete;
            }
        }

        private static List<MissionTaskProgress> BuildCurrentTaskProgress(Session session, bool loginOnly, IReadOnlySet<int>? conditionTypes = null)
        {
            CurrentTaskEntry[] entries = CurrentTaskEntries.Value;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            long nowUnix = now.ToUnixTimeSeconds();
            HashSet<int> claimedSet = session.GetClaimedTaskIds();
            CurrentEvalContext ctx = CurrentEvalContext.Create();
            List<MissionTaskProgress> result = new(conditionTypes is null ? 512 : 16);
            try
            {
                for (int i = 0; i < entries.Length; i++)
                {
                    ref readonly CurrentTaskEntry entry = ref entries[i];
                    if (conditionTypes is not null && (entry.Condition is null || !conditionTypes.Contains(entry.Condition.Type)))
                        continue;
                    bool knownActive = false;
                    if (loginOnly)
                    {
                        if (entry.Task.Type == WarZoneTaskType)
                        {
                            if (!entry.IsActiveAt(nowUnix) || !ArenaModule.IsCurrentTask(session.player.SimulatedBattlefield, entry.Task.Id, nowUnix))
                                continue;
                        }
                        else if (!entry.IsVisibleAtLogin(nowUnix))
                        {
                            continue;
                        }
                        knownActive = true;
                    }
                    (int conditionId, int value, int state) = EvaluateCurrentTask(session, in entry, now, nowUnix, claimedSet, ref ctx, knownActive);
                    result.Add(new MissionTaskProgress(entry.Task.Id, conditionId, value, state));
                }
                return result;
            }
            finally
            {
                ctx.Release();
            }
        }

        private static (int ConditionId, int Value, int State) EvaluateCurrentTask(
            Session session,
            in CurrentTaskEntry entry,
            DateTimeOffset now,
            long nowUnix,
            HashSet<int> claimedSet,
            ref CurrentEvalContext ctx,
            bool knownActive = false)
        {
            CurrentTaskTable task = entry.Task;
            CurrentConditionTable? condition = entry.Condition;
            int conditionId = condition?.Id ?? task.Id;
            SimulatedBattlefieldState? battlefield = session.player.SimulatedBattlefield;
            int value = condition switch
            {
                null => 0,
                { Type: 28003 } when task.Type == WarZoneTaskType =>
                    battlefield is { ArenaJoined: true } && battlefield.ArenaJoinActivity == battlefield.ArenaActivityNo
                    && ArenaModule.IsCurrentTask(battlefield, task.Id, nowUnix) ? battlefield.ArenaPoint : 0,
                { Type: 25006, Params: [_, 0] } when task.Type == 3 =>
                    battlefield is not null && battlefield.BossActivityNo == CurrentWeeklyResetPeriod(nowUnix)
                        ? battlefield.BossTotalScore : 0,
                _ => EvaluateCurrentConditionCore(session, condition, ref ctx, balance: null)
            };
            if (condition?.Type is not (28003 or 28006))
                value = Math.Min(value, task.Result);
            bool prerequisiteSatisfied = !entry.HasPreTaskInCurrent || claimedSet.Contains(task.PreTaskId);
            int state = claimedSet.Contains(task.Id)
                ? TaskStateFinish
                : (knownActive || entry.IsActiveAt(now)) && prerequisiteSatisfied && value >= task.Result ? TaskStateAchieved : TaskStateActive;
            return (conditionId, value, state);
        }

        private static (int ConditionId, int Value, int State) EvaluateCurrentTask(Session session, CurrentTaskTable task, DateTimeOffset now,
            Func<int, bool>? claimed = null, Func<int, long>? balance = null, Func<int>? guildLevel = null)
        {
            CurrentConditionTable? condition = CurrentConditionsById.Value.GetValueOrDefault(task.Condition);
            int conditionId = condition?.Id ?? task.Id;
            SimulatedBattlefieldState? battlefield = session.player.SimulatedBattlefield;
            CurrentEvalContext ctx = CurrentEvalContext.Create();
            int value;
            try
            {
                if (guildLevel is not null)
                    ctx.GuildLevel = -1;
                value = condition switch
                {
                    null => 0,
                    { Type: 28003 } when task.Type == WarZoneTaskType =>
                        battlefield is { ArenaJoined: true } && battlefield.ArenaJoinActivity == battlefield.ArenaActivityNo
                        && ArenaModule.IsCurrentTask(battlefield, task.Id, now.ToUnixTimeSeconds()) ? battlefield.ArenaPoint : 0,
                    { Type: 25006, Params: [_, 0] } when task.Type == 3 =>
                        battlefield is not null && battlefield.BossActivityNo == CurrentWeeklyResetPeriod(now.ToUnixTimeSeconds())
                            ? battlefield.BossTotalScore : 0,
                    { Type: 35002 } when guildLevel is not null => guildLevel(),
                    _ => EvaluateCurrentConditionCore(session, condition, ref ctx, balance)
                };
            }
            finally
            {
                ctx.Release();
            }
            if (condition?.Type is not (28003 or 28006))
                value = Math.Min(value, task.Result);
            HashSet<int>? claimedSet = claimed is null ? session.GetClaimedTaskIds() : null;
            bool IsClaimed(int id) => claimedSet is not null ? claimedSet.Contains(id) : claimed!(id);
            bool prerequisiteSatisfied = task.PreTaskId == 0
                || IsClaimed(task.PreTaskId)
                || !CurrentTaskIds.Value.Contains(task.PreTaskId);
            int state = IsClaimed(task.Id)
                ? TaskStateFinish
                : IsTaskActive(task, now) && prerequisiteSatisfied && value >= task.Result ? TaskStateAchieved : TaskStateActive;
            return (conditionId, value, state);
        }

        private static int EvaluateCurrentCondition(Session session, CurrentConditionTable condition, Func<int, long>? balance = null)
        {
            CurrentEvalContext ctx = CurrentEvalContext.Create();
            try
            {
                return EvaluateCurrentConditionCore(session, condition, ref ctx, balance);
            }
            finally
            {
                ctx.Release();
            }
        }

        private static int EvaluateCurrentConditionCore(Session session, CurrentConditionTable condition, ref CurrentEvalContext ctx, Func<int, long>? balance)
        {
            List<int> parameters = condition.Params;
            int stored = session.player.MissionProgress.ConditionCounters.GetValueOrDefault(condition.Id);
            switch (condition.Type)
            {
                case 10101:
                    return (int)session.player.PlayerData.Level;
                case 10117:
                    return SessionExtensions.IsHonorLevelOpen(session.player)
                        ? (int)Math.Max(1, session.player.PlayerData.HonorLevel)
                        : 0;
                case 10102:
                    return 1;
                case 10202:
                    return Math.Max(0, session.player.PlayerData.NewPlayerTaskActiveDay);
                case 35002:
                    return ctx.GetGuildLevel(session);
                case 11201:
                    return (int)Math.Min(int.MaxValue, balance is not null ? balance(Inventory.Coin) : ctx.GetCoinBalance(session));
                case 12201:
                    return ctx.CountQualifyingEquipment(session, parameters);
                case 12208:
                {
                    int v = ctx.HasFinishedEquipGuideTarget(session)
                        || EquipGuideTargetsById.Value.TryGetValue(session.player.EquipGuideData.TargetId, out EquipTargetTable? target)
                            && target.CharacterId == session.player.EquipGuideData.CharacterId
                        || session.character.TeamRecommendTargets.Count > 0
                        || session.character.TeamRecommendFinishEvents.Count > 0 ? 1 : 0;
                    return Math.Max(stored, v) > 0 ? 1 : 0;
                }
                case 12209:
                {
                    int v = ctx.HasFinishedEquipGuideTarget(session)
                        || ctx.IsEquipGuideGoalComplete(session)
                        || TeamRecommendProgress.HasAnyTargetMeetingFinishThreshold(session) ? 1 : 0;
                    return Math.Max(stored, v) > 0 ? 1 : 0;
                }
                case 12211 when parameters.Count >= 3:
                {
                    ConditionTable? taskCondition = ConditionsById.GetValueOrDefault(condition.Id);
                    if (taskCondition?.Type == condition.Type && taskCondition.Params.Count >= 2
                        && taskCondition.Params[0] == parameters[1] && taskCondition.Params[1] > 0)
                    {
                        return TeamRecommendProgress.MeetsFinishThresholdForBaseCharacter(session, parameters[1], taskCondition.Params[1]) ? 1 : 0;
                    }

                    List<int> finished = session.player.EquipGuideData.FinishedTargets;
                    if (finished.Count == 0)
                        return 0;
                    IReadOnlyDictionary<int, EquipTargetTable> targets = EquipGuideTargetsById.Value;
                    int charId = parameters[1];
                    for (int i = 0; i < finished.Count; i++)
                    {
                        int targetId = finished[i];
                        if (!ContainsParam(parameters, 2, targetId))
                            continue;
                        if (targets.TryGetValue(targetId, out EquipTargetTable? goal) && goal.CharacterId == charId)
                            return 1;
                    }
                    return 0;
                }
                case 13101 when parameters.Count >= 3:
                {
                    CharacterData? ch = ctx.FindCharacter(session, parameters[0]);
                    if (ch is null || ch.Quality < parameters[1] || ch.Level < parameters[2])
                        return 0;
                    if (parameters.Count >= 4 && ch.Grade < parameters[3])
                        return 0;
                    if (parameters.Count >= 5 && parameters[4] > 0 && ctx.GetCharacterPower(session, ch) < parameters[4])
                        return 0;
                    return 1;
                }
                case 13102:
                    return CountCharactersAtQuality(session, parameters, ref ctx);
                case 13104:
                {
                    CharacterData? ch = ctx.FindCharacter(session, parameters[0]);
                    return ch is not null && ch.TrustLv >= parameters[1] ? 1 : 0;
                }
                case 13105:
                    return CountCharactersAtTrust(session, parameters);
                case 13106:
                {
                    CharacterData? ch = ctx.FindCharacter(session, parameters[1]);
                    return ch is not null && ch.Quality >= parameters[0] ? 1 : 0;
                }
                case 13107:
                {
                    CharacterData? ch = ctx.FindCharacter(session, parameters[1]);
                    return ch is not null && ch.LiberateLv >= parameters[0] ? 1 : 0;
                }
                case 13213 when parameters.Count > 1:
                {
                    int minLevel = parameters[1];
                    int total = 0;
                    List<CharacterData> chars = session.character.Characters;
                    for (int i = 0; i < chars.Count; i++)
                    {
                        List<CharacterSkill> skills = chars[i].SkillList;
                        for (int j = 0; j < skills.Count; j++)
                        {
                            if (skills[j].Level >= minLevel)
                                total++;
                        }
                    }
                    return total;
                }
                case 13214 when parameters.Count > 1:
                {
                    int minLevel = parameters[0];
                    List<CharacterData> chars = session.character.Characters;
                    for (int i = 0; i < chars.Count; i++)
                    {
                        List<CharacterSkill> skills = chars[i].EnhanceSkillList;
                        for (int j = 0; j < skills.Count; j++)
                        {
                            if (skills[j].Level >= minLevel && ContainsParam(parameters, 1, (int)skills[j].Id))
                                return 1;
                        }
                    }
                    return 0;
                }
                case 15101 or 15220 or 15225:
                {
                    for (int i = 0; i < parameters.Count; i++)
                    {
                        if (HasPassedStage(session, parameters[i]))
                            return 1;
                    }
                    return stored;
                }
                case 15201 when parameters.Count > 1 && parameters[0] == 1:
                {
                    if (stored >= 1 || session.stage.Stages.Count == 0)
                        return stored;
                    for (int i = 1; i < parameters.Count; i++)
                    {
                        if (HasPassedStage(session, parameters[i]))
                            return 1;
                    }
                    return stored;
                }
                case 15207:
                {
                    if (session.stage.Stages.Count == 0)
                        return 0;
                    int stars = 0;
                    for (int i = 1; i < parameters.Count; i++)
                    {
                        if (session.stage.Stages.TryGetValue(parameters[i], out StageDatum? stage))
                            stars += System.Numerics.BitOperations.PopCount((ulong)stage.StarsMark);
                    }
                    return stars;
                }
                case 15226:
                {
                    if (session.stage.Stages.Count == 0)
                        return 0;
                    return CountPassedStoryChapters(session, parameters);
                }
                case 15227:
                {
                    if (session.stage.Stages.Count == 0)
                        return 0;
                    IReadOnlyDictionary<int, int> stageTypes = StageTypesById.Value;
                    int count = 0;
                    foreach (StageDatum stage in session.stage.Stages.Values)
                    {
                        if (stage.Passed
                            && stageTypes.TryGetValue((int)stage.StageId, out int stageType)
                            && ContainsParam(parameters, 1, stageType))
                        {
                            count++;
                        }
                    }
                    return count;
                }
                case 19002 when parameters.Count > 1:
                    return 0;
                case 19002:
                    return session.character.Fashions.Count;
                case 76100 when parameters.Count >= 3:
                {
                    List<PartnerData> partners = session.character.Partners;
                    for (int i = 0; i < partners.Count; i++)
                    {
                        PartnerData partner = partners[i];
                        if (partner.TemplateId == parameters[2]
                            && (partner.BreakThrough > parameters[0]
                                || partner.BreakThrough == parameters[0] && partner.Level >= parameters[1]))
                            return 1;
                    }
                    return 0;
                }
                case 76101 when parameters.Count >= 2:
                {
                    List<PartnerData> partners = session.character.Partners;
                    int count = 0;
                    int minQuality = parameters[0];
                    for (int i = 0; i < partners.Count; i++)
                    {
                        if (partners[i].Quality >= minQuality)
                            count++;
                    }
                    return count;
                }
                case 76102 when parameters.Count >= 2:
                {
                    List<PartnerData> partners = session.character.Partners;
                    for (int i = 0; i < partners.Count; i++)
                    {
                        if (partners[i].TemplateId == parameters[1] && partners[i].Quality >= parameters[0])
                            return 1;
                    }
                    return 0;
                }
                case 76103:
                {
                    List<PartnerData> partners = session.character.Partners;
                    int sum = 0;
                    for (int i = 0; i < partners.Count; i++)
                    {
                        var skills = partners[i].SkillList;
                        bool foundType1 = false;
                        for (int j = 0; j < skills.Count; j++)
                        {
                            var skill = skills[j];
                            if (skill.Type == 1 && !foundType1)
                            {
                                sum += skill.Level;
                                foundType1 = true;
                            }
                            else if (skill.Type == 2)
                            {
                                sum += skill.Level;
                            }
                        }
                    }
                    return sum;
                }
                case 89001:
                    return parameters.Count > 0
                        && CourseModule.TryGetChapterComplete(session.player, parameters[0], out bool complete)
                        && complete ? 1 : 0;
                case 107001 when parameters.Count == 2 && parameters[0] == 1:
                    return session.player.FangKuai.PlayedStageIds.Contains(parameters[1]) ? 1 : 0;
                default:
                    return stored;
            }
        }

        private static bool ContainsParam(List<int> parameters, int startIndex, int target)
        {
            for (int i = startIndex; i < parameters.Count; i++)
            {
                if (parameters[i] == target)
                    return true;
            }
            return false;
        }

        private static CharacterData? FindCharacter(Session session, int characterId)
        {
            List<CharacterData> chars = session.character.Characters;
            for (int i = 0; i < chars.Count; i++)
            {
                if (chars[i].Id == characterId)
                    return chars[i];
            }
            return null;
        }

        private static int CountPassedStoryChapters(Session session, List<int> parameters)
        {
            IReadOnlyDictionary<int, List<List<int>>> byType = StoryChapterStages.Value;
            int count = 0;
            for (int i = 1; i < parameters.Count; i++)
            {
                int type = parameters[i];
                bool duplicate = false;
                for (int prev = 1; prev < i; prev++)
                {
                    if (parameters[prev] == type)
                    {
                        duplicate = true;
                        break;
                    }
                }
                if (duplicate || !byType.TryGetValue(type, out List<List<int>>? chapters))
                    continue;
                for (int c = 0; c < chapters.Count; c++)
                {
                    List<int> stages = chapters[c];
                    if (stages.Count == 0)
                        continue;
                    bool allPassed = true;
                    for (int s = 0; s < stages.Count; s++)
                    {
                        if (!HasPassedStage(session, stages[s]))
                        {
                            allPassed = false;
                            break;
                        }
                    }
                    if (allPassed)
                        count++;
                }
            }
            return count;
        }

        private static int CountQualifyingEquipment(Session session, List<int> parameters)
        {
            List<EquipData> equips = session.character.Equips;
            if (parameters.Count < 7 || equips.Count == 0)
                return 0;

            int templateFilter = parameters[1];
            int memoryTypeFilter = parameters[2];
            int weaponTypeFilter = parameters[3];
            int requiredQuality = parameters[4];
            int requiredBreakthrough = parameters[5];
            int requiredLevel = parameters[6];
            IReadOnlyDictionary<uint, EquipTable> equipment = EquipRowsById.Value;
            int count = 0;
            for (int i = 0; i < equips.Count; i++)
            {
                EquipData equip = equips[i];
                if (equip.IsRecycle)
                    continue;
                if (templateFilter > 0 && equip.TemplateId != templateFilter)
                    continue;
                if (equip.Breakthrough < requiredBreakthrough
                    || (equip.Breakthrough == requiredBreakthrough && equip.Level < requiredLevel))
                    continue;
                if (!equipment.TryGetValue(equip.TemplateId, out EquipTable? row))
                    continue;
                if (row.Quality < requiredQuality)
                    continue;
                if (memoryTypeFilter >= 0 && !(memoryTypeFilter == 0 && row.Site is >= 1 and <= 6))
                    continue;
                if (weaponTypeFilter >= 0 && !(weaponTypeFilter == 0 && row.Site == 0))
                    continue;
                count++;
            }
            return count;
        }

        private static int CountCharactersAtQuality(Session session, List<int> parameters, ref CurrentEvalContext ctx)
        {
            List<CharacterData> chars = session.character.Characters;
            if (parameters.Count < 3 || chars.Count == 0)
                return 0;

            int requiredQuality = parameters[1];
            int requiredLevel = parameters[2];
            int requiredGrade = parameters.Count >= 4 ? parameters[3] : -1;
            int requiredPower = parameters.Count >= 5 ? parameters[4] : 0;
            int count = 0;
            for (int i = 0; i < chars.Count; i++)
            {
                CharacterData ch = chars[i];
                if (ch.Quality < requiredQuality || ch.Level < requiredLevel)
                    continue;
                if (requiredGrade >= 0 && ch.Grade < requiredGrade)
                    continue;
                if (requiredPower > 0 && ctx.GetCharacterPower(session, ch) < requiredPower)
                    continue;
                count++;
            }
            return count;
        }

        private static int CountCharactersAtTrust(Session session, List<int> parameters)
        {
            List<CharacterData> chars = session.character.Characters;
            if (parameters.Count < 2 || chars.Count == 0)
                return 0;

            int requiredTrust = parameters[1];
            int count = 0;
            for (int i = 0; i < chars.Count; i++)
            {
                if (chars[i].TrustLv >= requiredTrust)
                    count++;
            }
            return count;
        }

        private static IReadOnlyDictionary<int, List<List<int>>> BuildStoryChapterStages()
        {
            Dictionary<int, ChapterTable> main = TableReaderV2.Parse<ChapterTable>().ToDictionary(chapter => chapter.ChapterId);
            Dictionary<int, ChapterExtraDetailsTable> extra = TableReaderV2.Parse<ChapterExtraDetailsTable>().ToDictionary(chapter => chapter.ChapterId);
            Dictionary<int, ShortStoryDetailsTable> shortStory = TableReaderV2.Parse<ShortStoryDetailsTable>().ToDictionary(chapter => chapter.ChapterId);
            return new Dictionary<int, List<List<int>>>
            {
                [1] = TableReaderV2.Parse<ChapterMainTable>().Select(chapter => chapter.ChapterId.FirstOrDefault())
                    .Where(main.ContainsKey).Select(chapterId => main[chapterId].StageId).ToList(),
                [25] = TableReaderV2.Parse<ChapterExtraTable>().Select(chapter => chapter.ChapterId.FirstOrDefault())
                    .Where(extra.ContainsKey).Select(chapterId => extra[chapterId].StageId).ToList(),
                [57] = TableReaderV2.Parse<ShortStoryChapterTable>().Select(chapter => chapter.ChapterId)
                    .Where(shortStory.ContainsKey).Select(chapterId => shortStory[chapterId].StageId).ToList()
            };
        }

        private static IEnumerable<List<int>> StoryChapters(IReadOnlyList<int> parameters) =>
            parameters.Skip(1).Distinct().Where(StoryChapterStages.Value.ContainsKey)
                .SelectMany(type => StoryChapterStages.Value[type]);

        private static bool HasPassedStage(Session session, int stageId)
        {
            return (session.stage.Stages.TryGetValue((uint)stageId, out StageDatum? stage) && stage.Passed)
                || BigWorld.BigWorldMainlineModule.HasPassedStage(session, stageId);
        }

        internal static void RecordBossSectionScore(Session session, int sectionId, int sectionTotal)
        {
            foreach (CurrentConditionTable condition in CurrentConditionsById.Value.Values
                .Where(condition => condition.Type == 25001
                    && condition.Params.Count > 1 && condition.Params[1] == sectionId))
            {
                int current = session.player.MissionProgress.ConditionCounters.GetValueOrDefault(condition.Id);
                session.player.MissionProgress.ConditionCounters[condition.Id] = Math.Max(current, sectionTotal);
            }
        }

        private static void AddConditionProgress(Session session, int conditionId, int increment)
        {
            int current = session.player.MissionProgress.ConditionCounters.GetValueOrDefault(conditionId);
            session.player.MissionProgress.ConditionCounters[conditionId] = checked(current + Math.Max(0, increment));
        }

        // One implementation (Config.tsv DailyResetTimestamp/DayOfWeeklyReset), shared with GuildModule.
        internal static long CurrentDailyResetPeriod(long timestamp) =>
            GuildModule.DailyPeriod(DateTimeOffset.FromUnixTimeSeconds(timestamp));

        internal static long CurrentWeeklyResetPeriod(long timestamp) =>
            GuildModule.WeeklyPeriod(DateTimeOffset.FromUnixTimeSeconds(timestamp));

        // Days elapsed since the latest weekly reset day (0 on the reset day itself).
        internal static int WeeklyResetDayIndex(long timestamp) =>
            checked((int)(CurrentDailyResetPeriod(timestamp) - (CurrentDailyResetPeriod(NextWeeklyResetTime(timestamp)) - 7)));

        private static long NextWeeklyResetTime(long timestamp) =>
            GuildModule.NextWeeklyReset(DateTimeOffset.FromUnixTimeSeconds(timestamp)).ToUnixTimeSeconds();

        internal static long RemainingSecondsInWeeklyResetPeriod(long timestamp) =>
            NextWeeklyResetTime(timestamp) - timestamp;

        internal static void RecordLoginDay(Session session, long? timestamp = null)
        {
            long now = timestamp ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long previousLogin = session.player.PlayerData.LastLoginTime;
            int previousCount = session.player.PlayerData.NewPlayerTaskActiveDay;
            int count = previousCount <= 0 ? 1 : previousCount;
            if (previousCount > 0 && previousLogin > 0
                && CurrentDailyResetPeriod(now) > CurrentDailyResetPeriod(previousLogin))
                count = checked(previousCount + 1);
            long lastLogin = Math.Max(previousLogin, now);
            if (count == previousCount && lastLogin == previousLogin)
                return;
            session.player.PlayerData.NewPlayerTaskActiveDay = count;
            session.player.PlayerData.LastLoginTime = lastLogin;
            try
            {
                session.player.SaveChecked();
            }
            catch
            {
                session.player.PlayerData.NewPlayerTaskActiveDay = previousCount;
                session.player.PlayerData.LastLoginTime = previousLogin;
                throw;
            }
        }

        private static void PrepareTaskRequest(Session session, bool bianca, bool theatre, bool theatre5 = false, bool theatre4 = false, bool theatre6 = false)
        {
            // A foreign task journal must commit before cloning this mode; the owning handler keeps its intent check.
            if (!theatre && session.player.Theatre.PendingMutation?.ResponseName is nameof(FinishTaskResponse) or nameof(FinishMultiTaskResponse) or nameof(BuyResponse))
                TheatreModule.ReplayPending(session);
            if (!bianca && session.player.BiancaTheatre.PendingMutation?.ResponseName is nameof(FinishTaskResponse) or nameof(FinishMultiTaskResponse))
                BiancaTheatreModule.ReplayPending(session);
            if (session.player.Theatre3.PendingMutation?.ResponseName is nameof(FinishTaskResponse) or nameof(FinishMultiTaskResponse))
                Theatre3Module.ReplayPending(session);
            if (!theatre5 && session.player.Theatre5.PendingMutation is not null)
                Theatre5Module.ReplayPending(session);
            if (!theatre4 && session.player.Theatre4.PendingMutation?.ResponseName is nameof(FinishTaskResponse) or nameof(FinishMultiTaskResponse))
                Theatre4Module.ReplayPending(session);
            if (!theatre6 && session.player.Theatre6.PendingMutation?.ResponseName is nameof(FinishTaskResponse) or nameof(FinishMultiTaskResponse))
                Theatre6Module.ResumePending(session);
            if (!(bianca && session.player.BiancaTheatre.PendingMutation is not null)
                && !(theatre && session.player.Theatre.PendingMutation is not null)
                && !(theatre5 && session.player.Theatre5.PendingMutation is not null)
                && !(theatre4 && session.player.Theatre4.PendingMutation is not null)
                && !(theatre6 && session.player.Theatre6.PendingMutation is not null))
                EnsureMissionResets(session);
        }

        internal static void EnsureMissionResets(Session session) =>
            EnsureMissionResets(session, DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        internal static void EnsureMissionResets(Session session, long timestamp)
        {
            // The owner must match/recover its pending intent before shared resets can mutate it.
            if (session.player.Theatre5.PendingMutation is not null || session.player.Theatre4.PendingMutation is not null
                || session.player.Theatre6.PendingMutation is not null)
                return;
            // Restore old-period claims before clearing them and recording new-period progress.
            if (session.player.Theatre.PendingMutation?.ResponseName is nameof(FinishTaskResponse) or nameof(FinishMultiTaskResponse) or nameof(BuyResponse))
                TheatreModule.ReplayPending(session);
            if (session.player.BiancaTheatre.PendingMutation?.ResponseName is nameof(FinishTaskResponse) or nameof(FinishMultiTaskResponse))
                BiancaTheatreModule.ReplayPending(session);
            if (session.player.Theatre3.PendingMutation?.ResponseName is nameof(FinishTaskResponse) or nameof(FinishMultiTaskResponse))
                Theatre3Module.ReplayPending(session);
            session.player.MissionProgress ??= new MissionProgressState();
            long day = CurrentDailyResetPeriod(timestamp);
            long week = CurrentWeeklyResetPeriod(timestamp);
            bool changed = false;
            bool inventoryChanged = false;
            bool characterChanged = false;
            bool stageChanged = false;

            // One-time cutover: periods persisted before ResetEpoch 1 were UTC-midnight based (ts / 86400,
            // (ts / 86400 + 3) / 7). A value that is still "today/this week" under that scheme is the same
            // authored period now, so rebase it instead of firing a spurious reset in the 00:00-DailyResetTimestamp window.
            if (session.player.MissionProgress.ResetEpoch < 1)
            {
                long legacyDay = timestamp / 86_400;
                if (session.player.MissionProgress.DailyResetDay == legacyDay && legacyDay != day)
                {
                    session.player.MissionProgress.DailyResetDay = day;
                    changed = true;
                }
                if (session.player.MissionProgress.WeeklyResetWeek == (legacyDay + 3) / 7 && (legacyDay + 3) / 7 != week)
                {
                    session.player.MissionProgress.WeeklyResetWeek = week;
                    changed = true;
                }
                // Only persisted together with a rebase or later saves; an unchanged document needs no write.
                session.player.MissionProgress.ResetEpoch = 1;
            }

            if (session.player.MissionProgress.DailyResetDay < 0)
            {
                session.player.MissionProgress.DailyResetDay = day;
                changed = true;
            }
            else if (session.player.MissionProgress.DailyResetDay != day)
            {
                ResetMissionType(session, 2);
                ResetEnvelopeDailyTasks(session);
                ResetDayTasks(session);
                ResetPassportTaskType(session, 1);
                (bool dormInventoryChanged, bool dormCharacterChanged) = ResetDormMissionType(session, DormDailyTaskType);
                inventoryChanged |= dormInventoryChanged;
                characterChanged |= dormCharacterChanged;
                session.player.PlayerData.DailyActivenessRewardStatus = 0;
                Item? dailyActiveness = session.inventory.Items.FirstOrDefault(item => item.Id == Inventory.DailyActiveness);
                if (dailyActiveness is not null && dailyActiveness.Count != 0)
                {
                    dailyActiveness.Count = 0;
                    inventoryChanged = true;
                }
                session.player.MissionProgress.DailyResetDay = day;
                changed = true;
            }

            if (session.player.MissionProgress.WeeklyResetWeek < 0)
            {
                session.player.MissionProgress.WeeklyResetWeek = week;
                changed = true;
            }
            else if (session.player.MissionProgress.WeeklyResetWeek != week)
            {
                ResetMissionType(session, 3);
                ResetPassportTaskType(session, 2);
                session.player.PlayerData.WeeklyActivenessRewardStatus = 0;
                session.player.MissionProgress.WeeklyTaskActivenessProgress.Clear();
                IReadOnlySet<int> weeklyTaggedIds = WeeklyTaggedTaskIds.Value;
                if (session.player.MissionProgress.ClaimedTaskIds.RemoveAll(weeklyTaggedIds.Contains) > 0)
                    session.InvalidateClaimedTaskIdsCache();
                if (session.stage.FinishedTasks.RemoveAll(weeklyTaggedIds.Contains) > 0)
                    stageChanged = true;
                Item? weeklyActiveness = session.inventory.Items.FirstOrDefault(item => item.Id == Inventory.WeeklyActiveness);
                if (weeklyActiveness is not null && weeklyActiveness.Count != 0)
                {
                    weeklyActiveness.Count = 0;
                    inventoryChanged = true;
                }
                session.player.MissionProgress.WeeklyResetWeek = week;
                changed = true;
            }

            if (changed || inventoryChanged || characterChanged || stageChanged)
            {
                Session.SaveAllParallel(
                    changed ? session.player.Save : null,
                    inventoryChanged ? session.inventory.Save : null,
                    characterChanged ? session.character.Save : null,
                    stageChanged ? session.stage.Save : null);
            }
        }

        private static void ResetMissionType(Session session, int taskType)
        {
            List<CurrentTaskTable> tasks = TableReaderV2.Parse<CurrentTaskTable>().Where(x => x.Type == taskType).ToList();
            HashSet<int> taskIds = tasks.Select(x => x.Id).ToHashSet();
            HashSet<int> conditionIds = tasks.Select(x => x.Condition).ToHashSet();
            if (session.player.MissionProgress.ClaimedTaskIds.RemoveAll(taskIds.Contains) > 0)
                session.InvalidateClaimedTaskIdsCache();
            foreach (int conditionId in conditionIds)
            {
                session.player.MissionProgress.ConditionCounters.Remove(conditionId);
            }
        }
        private static void ResetEnvelopeDailyTasks(Session session)
        {
            CaptureEnvelopeTaskReissues(session, session.player.MissionProgress.DailyResetDay);
            if (!TasksByType.TryGetValue(112, out IReadOnlyList<TaskTable>? type112))
                return;
            HashSet<int> taskIds = type112.Where(IsEnvelopeTask).Select(task => task.Id).ToHashSet();
            if (session.player.MissionProgress.ClaimedTaskIds.RemoveAll(taskIds.Contains) > 0)
                session.InvalidateClaimedTaskIdsCache();
        }

        private static void ResetPassportTaskType(Session session, int groupType)
        {
            IReadOnlySet<int> taskIds = PassportModule.PassportTaskIdsByType(session, groupType);
            if (taskIds.Count == 0) return;
            IReadOnlyDictionary<int, TaskTable> rowsById = TaskRowsById.Value;
            if (session.player.MissionProgress.ClaimedTaskIds.RemoveAll(taskIds.Contains) > 0)
                session.InvalidateClaimedTaskIdsCache();
            foreach (int taskId in taskIds)
            {
                if (rowsById.TryGetValue(taskId, out TaskTable? task))
                    session.player.MissionProgress.ConditionCounters.Remove(task.Condition);
            }
        }

        // Season rollover: every Passport activity task (type 51) is season-scoped; rewards are claim-keyed per activity.
        internal static void ResetPassportSeasonTasks(Session session)
        {
            if (!TasksByType.TryGetValue(51, out IReadOnlyList<TaskTable>? tasks))
                return;
            HashSet<int> taskIds = tasks.Select(task => task.Id).ToHashSet();
            if (session.player.MissionProgress.ClaimedTaskIds.RemoveAll(taskIds.Contains) > 0)
                session.InvalidateClaimedTaskIdsCache();
            foreach (int conditionId in tasks.Select(task => task.Condition).Distinct())
                session.player.MissionProgress.ConditionCounters.Remove(conditionId);
        }

        // Committed gameplay event: credit active Passport conditions of one type, persist, then push the changed tasks.
        internal static void AddPassportConditionProgress(Session session, int conditionType, int amount, Func<ConditionTable, bool>? filter = null)
        {
            if (amount <= 0) return;
            EnsureMissionResets(session);
            if (!ConditionsByType.TryGetValue(conditionType, out IReadOnlyList<ConditionTable>? matching) || matching.Count == 0)
                return;
            HashSet<int> active = BuildPassportTaskProgress(session).Select(task => task.ConditionId).ToHashSet();
            List<int> ids = [];
            for (int i = 0; i < matching.Count; i++)
            {
                ConditionTable condition = matching[i];
                if (active.Contains(condition.Id) && (filter?.Invoke(condition) ?? true))
                    ids.Add(condition.Id);
            }
            if (ids.Count == 0) return;
            Dictionary<int, int> counters = session.player.MissionProgress.ConditionCounters;
            Dictionary<int, int> previous = ids.ToDictionary(id => id, id => counters.GetValueOrDefault(id));
            try
            {
                foreach (int id in ids) counters[id] = checked(previous[id] + amount);
                session.player.SaveChecked();
            }
            catch
            {
                foreach ((int id, int value) in previous) counters[id] = value;
                throw;
            }
            SendPassportConditionTypeSync(session, conditionType);
        }

        private static (bool Inventory, bool Character) ResetDormMissionType(Session session, int taskType)
        {
            if (!TasksByType.TryGetValue(taskType, out IReadOnlyList<TaskTable>? tasks))
                return (false, false);
            HashSet<int> taskIds = tasks.Select(task => task.Id).ToHashSet();
            if (session.player.MissionProgress.ClaimedTaskIds.RemoveAll(taskIds.Contains) > 0)
                session.InvalidateClaimedTaskIdsCache();
            foreach (int conditionId in tasks.Select(task => task.Condition).Distinct())
            {
                session.player.MissionProgress.ConditionCounters.Remove(conditionId);
            }

            HashSet<string> legacyKeys = taskIds.Select(taskId => $"dorm-task:{taskId}").ToHashSet(StringComparer.Ordinal);
            string[] prefixes = legacyKeys.Select(key => key + ":").ToArray();
            bool IsDailyClaim(string claim) => legacyKeys.Contains(claim)
                || prefixes.Any(prefix => claim.StartsWith(prefix, StringComparison.Ordinal));
            bool inventoryChanged = session.inventory.AppliedRewardClaims.RemoveAll(IsDailyClaim) > 0;
            bool characterChanged = session.character.AppliedRewardClaims.RemoveAll(IsDailyClaim) > 0;
            return (inventoryChanged, characterChanged);
        }


        private static LoginTask ToLoginTask(MissionTaskProgress progress) =>
            ToLoginTask(progress, (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        private static LoginTask ToLoginTask(MissionTaskProgress progress, uint recordTime)
        {
            return new LoginTask
            {
                Id = (uint)progress.TaskId,
                State = progress.State,
                RecordTime = recordTime,
                ActivityId = 0,
                Schedule =
                [
                    new LoginTaskSchedule
                    {
                        Id = (uint)progress.ConditionId,
                        Value = progress.Value
                    }
                ]
            };
        }

        private static SyncTask ToSyncTask(MissionTaskProgress progress) =>
            ToSyncTask(progress, (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        private static SyncTask ToSyncTask(MissionTaskProgress progress, uint recordTime)
        {
            return new SyncTask
            {
                Id = (uint)progress.TaskId,
                State = progress.State,
                RecordTime = recordTime,
                ActivityId = 0,
                Schedule =
                [
                    new SyncTaskSchedule
                    {
                        Id = (uint)progress.ConditionId,
                        Value = progress.Value
                    }
                ]
            };
        }

        private static List<RewardGoodsTable> GetCurrentRewardGoods(int rewardId)
        {
            if (!CurrentRewardsById.TryGetValue(rewardId, out CurrentRewardTable? reward))
            {
                return [];
            }

            IReadOnlyDictionary<int, CurrentRewardGoodsTable> goodsById = CurrentRewardGoodsById;
            List<int> subIds = reward.SubIds;
            List<RewardGoodsTable> result = new(subIds.Count);
            HashSet<int>? seen = subIds.Count > 1 ? new HashSet<int>(subIds.Count) : null;
            for (int i = 0; i < subIds.Count; i++)
            {
                int subId = subIds[i];
                if (seen is not null && !seen.Add(subId))
                    continue;
                if (goodsById.TryGetValue(subId, out CurrentRewardGoodsTable? x))
                {
                    result.Add(new RewardGoodsTable
                    {
                        Id = x.Id,
                        TemplateId = x.TemplateId,
                        Count = x.Count,
                        Params = x.Params
                    });
                }
            }
            return result;
        }

        private static LoginTask ToLoginTask(StoryTaskProgress progress)
        {
            return new LoginTask
            {
                Id = (uint)progress.TaskId,
                State = progress.State,
                RecordTime = 0,
                ActivityId = 0,
                Schedule =
                [
                    new LoginTaskSchedule
                    {
                        Id = (uint)progress.ConditionId,
                        Value = progress.Value
                    }
                ]
            };
        }

        private static SyncTask ToSyncTask(StoryTaskProgress progress)
        {
            return new SyncTask
            {
                Id = (uint)progress.TaskId,
                State = progress.State,
                RecordTime = 0,
                ActivityId = 0,
                Schedule =
                [
                    new SyncTaskSchedule
                    {
                        Id = (uint)progress.ConditionId,
                        Value = progress.Value
                    }
                ]
            };
        }


        private const int NewPlayerActivenessItemId = 20;

        private const int TaskStateActive = 1;
        private const int TaskStateAchieved = 3;
        private const int TaskStateFinish = 4;

        private readonly record struct StoryTaskProgress(int TaskId, int ConditionId, int Value, int State);
        private readonly record struct MissionTaskProgress(int TaskId, int ConditionId, int Value, int State);


    }
}
