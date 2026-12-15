using AscNet.Common.MsgPack;
using AscNet.Common.Database;
using AscNet.Common.Util;
using AscNet.GameServer.Game;
using AscNet.Table.V2.share.newactivitycalendar;
using AscNet.Table.V2.share.fuben.bosssingle;
using AscNet.Table.V2.share.fuben.festival;
using AscNet.Table.V2.share.fuben.experiment;
using AscNet.Table.V2.share.miniactivity.accumulateexpend;
using TaskTable = AscNet.Table.V2.share.task.TaskTable;

namespace AscNet.GameServer.Handlers
{
    internal partial class AccountModule
    {
        private static class CalendarTables
        {
            public static readonly Lazy<IReadOnlyList<NewActivityCalendarActivityTable>> Activities = new(() =>
                TableReaderV2.Parse<NewActivityCalendarActivityTable>().OrderBy(row => row.ActivityId).ToArray());
            public static readonly Lazy<IReadOnlyDictionary<int, NewActivityCalendarPeriodTable>> Periods = new(() =>
                TableReaderV2.Parse<NewActivityCalendarPeriodTable>().ToDictionary(row => row.PeriodId));
            public static readonly Lazy<IReadOnlyList<NewActivityCalendarWeekActivityTable>> Weeks = new(() =>
                TableReaderV2.Parse<NewActivityCalendarWeekActivityTable>().OrderBy(row => row.MainId).ToArray());
            public static readonly Lazy<IReadOnlyDictionary<int, NewActivityCalendarWeekRewardTable[]>> WeekRewards = new(() =>
                TableReaderV2.Parse<NewActivityCalendarWeekRewardTable>().GroupBy(row => row.MainId)
                    .ToDictionary(group => group.Key, group => group.ToArray()));
            public static readonly Lazy<IReadOnlyDictionary<int, TaskTable[]>> SourceTasks = new(() =>
                TableReaderV2.Parse<TaskTable>().Where(row => row.SourceGroupId is > 0)
                    .GroupBy(row => row.SourceGroupId!.Value)
                    .ToDictionary(group => group.Key, group => group.ToArray()));
            public static readonly Lazy<IReadOnlyDictionary<int, BossSingleGradeTable>> BossGrades = new(() =>
                TableReaderV2.Parse<BossSingleGradeTable>().ToDictionary(row => row.LevelType));
        }

        private static Dictionary<string, object?> BuildNewActivityCalendarPayload() =>
            BuildNewActivityCalendarPayload(DateTimeOffset.UtcNow);

        internal static Dictionary<string, object?> BuildNewActivityCalendarPayload(DateTimeOffset now)
        {
            List<NewActivityCalendarActivityTable> openActivities = CalendarTables.Activities.Value
                .Where(activity => ActivityScheduleService.IsOpen(activity.MainTimeId, now))
                .ToList();
            return new()
            {
                ["OpenActivityIds"] = openActivities.Select(activity => activity.ActivityId).ToArray(),
                ["NewActivityCalendarData"] = new Dictionary<string, object?>
                {
                    ["TimeLimitActivityInfos"] = Array.Empty<object>(),
                    ["WeekActivityInfos"] = Array.Empty<object>()
                },
                ["CurrentGuildBossEndTime"] = GetCurrentGuildBossEndTime(now)
            };
        }

        internal static Dictionary<string, object?> BuildNewActivityCalendarPayload(Session session) =>
            BuildNewActivityCalendarPayload(session, DateTimeOffset.UtcNow);

        internal static Dictionary<string, object?> BuildNewActivityCalendarPayload(Session session, DateTimeOffset now)
        {
            List<NewActivityCalendarActivityTable> openActivities = CalendarTables.Activities.Value
                .Where(activity => ActivityScheduleService.IsOpen(activity.MainTimeId, now))
                .ToList();
            return new()
            {
                ["OpenActivityIds"] = openActivities.Select(activity => activity.ActivityId).ToArray(),
                ["NewActivityCalendarData"] = new Dictionary<string, object?>
                {
                    ["TimeLimitActivityInfos"] = BuildCalendarTimeLimitInfos(session, now, openActivities),
                    ["WeekActivityInfos"] = BuildCalendarWeekInfos(session, now)
                },
                ["CurrentGuildBossEndTime"] = GetCurrentGuildBossEndTime(now)
            };
        }

        private static List<object> BuildCalendarTimeLimitInfos(
            Session session,
            DateTimeOffset now,
            IReadOnlyList<NewActivityCalendarActivityTable> openActivities)
        {
            List<object> result = [];
            foreach (NewActivityCalendarActivityTable activity in openActivities)
            {
                if (!CalendarTables.Periods.Value.TryGetValue(activity.PeriodId, out NewActivityCalendarPeriodTable? period)
                    || !ActivityScheduleService.IsOpen(period.TimeId, now))
                    continue;
                int[] eventCauses = activity.EventCause is > 0 ? [activity.EventCause.Value] : [];
                long beginTime = ActivityScheduleService.TryGet(period.TimeId, out ActivityScheduleEntry schedule)
                    ? schedule.StartTime
                    : 0;
                result.Add(new Dictionary<string, object?>
                {
                    ["ActivityId"] = activity.ActivityId,
                    ["PeriodInfos"] = new object[]
                    {
                        new Dictionary<string, object?>
                        {
                            ["PeriodId"] = period.PeriodId,
                            ["GotRewards"] = CollectClaimedCalendarRewards(
                                session,
                                now,
                                activity.TaskSourceGroupId,
                                period.MainTemplateId,
                                eventCauses,
                                beginTime)
                        }
                    }
                });
            }
            return result;
        }

        private static List<object> BuildCalendarWeekInfos(Session session, DateTimeOffset now)
        {
            List<object> result = [];
            long unixNow = now.ToUnixTimeSeconds();
            long defaultWeekBegin = unixNow + TaskModule.RemainingSecondsInWeeklyResetPeriod(unixNow)
                - (long)TimeSpan.FromDays(7).TotalSeconds;

            foreach (NewActivityCalendarWeekActivityTable activity in CalendarTables.Weeks.Value)
            {
                if (!CalendarTables.WeekRewards.Value.TryGetValue(activity.MainId, out NewActivityCalendarWeekRewardTable[]? rewards))
                    continue;

                int subId = ResolveCalendarWeekSubId(session, activity.MainId, rewards);
                NewActivityCalendarWeekRewardTable? reward = rewards.FirstOrDefault(row => row.SubId == subId);
                if (reward is null)
                    continue;

                long beginTime = activity.MainId switch
                {
                    1003 => session.player.Stronghold.BeginTime,
                    1004 => session.player.Transfinite?.BeginTime ?? 0,
                    1005 => GetCurrentGuildBossEndTime(now) - (long)TimeSpan.FromDays(7).TotalSeconds,
                    _ => defaultWeekBegin
                };

                result.Add(new Dictionary<string, object?>
                {
                    ["MainId"] = activity.MainId,
                    ["SubId"] = reward.SubId,
                    ["GotRewards"] = CollectClaimedCalendarRewards(
                        session,
                        now,
                        reward.TaskSourceGroupId,
                        reward.MainTemplateId,
                        reward.EventCause,
                        beginTime)
                });
            }
            return result;
        }

        private static int ResolveCalendarWeekSubId(
            Session session,
            int mainId,
            NewActivityCalendarWeekRewardTable[] rewards)
        {
            if (rewards.Length == 1)
                return rewards[0].SubId;

            return mainId switch
            {
                1001 => ResolvePainCageCalendarSubId(session.player),
                1003 => session.player.Stronghold.LevelId,
                1004 => session.player.Transfinite?.RegionId ?? 0,
                _ => 0
            };
        }

        private static int ResolvePainCageCalendarSubId(Player player)
        {
            int levelType = player.SimulatedBattlefield.BossLevelType > 0
                ? player.SimulatedBattlefield.BossLevelType
                : player.SimulatedBattlefield.BossOldLevelType;
            return CalendarTables.BossGrades.Value.TryGetValue(levelType, out BossSingleGradeTable? grade)
                ? grade.GradeType
                : 0;
        }

        private static List<object> CollectClaimedCalendarRewards(
            Session session,
            DateTimeOffset now,
            int? sourceGroupId,
            IReadOnlyList<int> templateIds,
            IReadOnlyList<int> eventCauses,
            long beginTime)
        {
            Dictionary<int, int> counts = [];
            long timestamp = now.ToUnixTimeSeconds();
            if (sourceGroupId is > 0 && CalendarTables.SourceTasks.Value.TryGetValue(sourceGroupId.Value, out TaskTable[]? tasks))
            {
                MissionProgressState state = session.player.MissionProgress;
                foreach (TaskTable task in tasks)
                {
                    if (!state.ClaimedTaskIds.Contains(task.Id) && !session.stage.FinishedTasks.Contains(task.Id))
                        continue;
                    if (task.Type == 2 && state.DailyResetDay != TaskModule.CurrentDailyResetPeriod(timestamp)
                        || task.Type == 3 && state.WeeklyResetWeek != TaskModule.CurrentWeeklyResetPeriod(timestamp))
                        continue;
                    foreach (var goods in RewardHandler.GetRewardGoods(task.RewardId ?? 0))
                    {
                        if (templateIds.Contains(goods.TemplateId))
                            counts[goods.TemplateId] = checked(counts.GetValueOrDefault(goods.TemplateId) + goods.Count);
                    }
                }
            }

            if (eventCauses.Count > 0)
            {
                foreach (WheelchairManualGuideRewardReceipt receipt in session.player.WheelchairManualGuideRewardReceipts)
                {
                    if (receipt.GrantedAt >= beginTime && receipt.GrantedAt <= timestamp
                        && eventCauses.Contains(receipt.EventCause))
                    {
                        foreach (WheelchairManualGuideRewardCount goods in receipt.Goods)
                        {
                            if (templateIds.Contains(goods.TemplateId))
                                counts[goods.TemplateId] = checked(counts.GetValueOrDefault(goods.TemplateId) + goods.Count);
                        }
                    }
                }
            }

            return counts.OrderBy(entry => entry.Key).Select(entry => (object)new Dictionary<string, object?>
            {
                ["TemplateId"] = entry.Key,
                ["Count"] = entry.Value
            }).ToList();
        }

        internal static long GetCurrentGuildBossEndTime(DateTimeOffset now)
        {
            DateTimeOffset utcNow = now.ToUniversalTime();
            int daysUntilMonday = ((int)DayOfWeek.Monday - (int)utcNow.DayOfWeek + 7) % 7;
            DateTimeOffset nextBoundary = new DateTimeOffset(
                utcNow.Year, utcNow.Month, utcNow.Day, 5, 0, 0, TimeSpan.Zero).AddDays(daysUntilMonday);
            if (nextBoundary <= utcNow)
                nextBoundary = nextBoundary.AddDays(7);
            return nextBoundary.ToUnixTimeSeconds();
        }


        private static NotifyActivityDrawList BuildActivityDrawListPayload(Player player)
        {
            return new()
            {
                DrawIdList = DrawManager.GetDrawGroupInfos(player)
                    .Where(group => group.Type == 2)
                    .SelectMany(group => group.OptionalDrawIdList)
                    .Select(id => checked((uint)id))
                    .ToList()
            };
        }

        private static NotifyActivityDrawGroupCount BuildActivityDrawGroupCountPayload(Player player)
        {
            return new()
            {
                Count = DrawManager.GetDrawGroupInfos(player).Count(group => group.Type == 2)
            };
        }

        private static readonly Lazy<List<AccumulateExpendActivityTable>> AccumulateExpendActivities = new(() =>
            TableReaderV2.Parse<AccumulateExpendActivityTable>());

        private static Dictionary<string, object?> BuildAccumulateExpendPayload() =>
            BuildAccumulateExpendPayload(DateTimeOffset.UtcNow);

        internal static Dictionary<string, object?> BuildAccumulateExpendPayload(DateTimeOffset now)
        {
            AccumulateExpendActivityTable? active = AccumulateExpendActivities.Value
                .Where(row => row.TimeId > 0 && ActivityScheduleService.IsOpen(row.TimeId, now))
                .OrderByDescending(row => row.Id)
                .FirstOrDefault();
            return new() { ["ActivityId"] = active?.Id ?? 0 };
        }
        private static Dictionary<string, object?> BuildTurntablePayload() => PayloadFromJson("""{"TurntableData":{"ActivityId":4,"AccumulateDrawNum":0,"GainRewardInfos":[],"GainRecords":[],"GainAccumulateRewardIndexs":[]}}""");
        private static readonly Lazy<List<FestivalActivityTable>> FestivalActivities = new(() => TableReaderV2.Parse<FestivalActivityTable>());

        // Client marks every listed stage Passed (xfubenfestivalactivitymanager.RefreshStagePassed), so only persisted clears are sent;
        // closed/historical festivals keep their clears since the client only renders open chapters.
        internal static Dictionary<string, object?> BuildFestivalPayload(Stage stage) => new()
        {
            ["FestivalInfos"] = FestivalActivities.Value
                .Select(festival => (festival.Id, Stages: festival.StageId
                    .Where(stageId => stageId > 0 && stage.Stages.TryGetValue(stageId, out StageDatum? datum) && datum.Passed)
                    .Select(stageId => new Dictionary<string, object?> { ["Id"] = stageId, ["ChallengeCount"] = stage.Stages[stageId].PassTimesTotal })
                    .ToList()))
                .Where(festival => festival.Stages.Count > 0)
                .Select(festival => new Dictionary<string, object?> { ["Id"] = festival.Id, ["StageInfos"] = festival.Stages, ["FubenEventInfos"] = null })
                .ToList()
        };

        private static readonly Lazy<List<ExperimentLevelTable>> ExperimentLevels = new(() => TableReaderV2.Parse<ExperimentLevelTable>());

        // FinishIds feeds CheckExperimentIsFinish (condition 11107, SkinTrial red dot): a level is finished once any authored stage is passed.
        internal static Dictionary<string, object?> BuildExperimentPayload(Stage stage) => new()
        {
            ["FinishIds"] = ExperimentLevels.Value
                .Where(level => new[] { level.SingStageId, level.MultStageId }
                    .Any(stageId => stageId > 0 && stage.Stages.TryGetValue(stageId, out StageDatum? datum) && datum.Passed))
                .Select(level => level.Id)
                .ToList(),
            ["ExperimentInfos"] = ExperimentLevels.Value
                .Where(level => TableReaderV2.Parse<AscNet.Table.V2.share.fuben.experiment.ExperimentClaimTable>()
                    .Any(claim => claim.LevelId == level.Id && stage.Stages.TryGetValue(claim.StageId, out StageDatum? datum) && datum.Passed))
                .Select(level => BuildExperimentInfo(stage, level.Id)).ToList()
        };

        private static Dictionary<string, object?> BuildExperimentInfo(Stage stage, int levelId)
        {
            int stageId = TableReaderV2.Parse<AscNet.Table.V2.share.fuben.experiment.ExperimentClaimTable>()
                .First(claim => claim.LevelId == levelId).StageId;
            return new()
            {
                ["Id"] = levelId,
                ["StarsMark"] = stage.Stages.TryGetValue(stageId, out StageDatum? datum) && datum.Passed ? datum.StarsMark : 0L,
                ["StarList"] = stage.ExperimentStarClaims.GetValueOrDefault(levelId) ?? new List<int>()
            };
        }

        // Every star-bearing clear refreshes Info; other trial levels only append their initial FinishIds entry.
        internal static void PushNewlyFinishedExperiments(Session session, long clearedStageId)
        {
            foreach (ExperimentLevelTable level in ExperimentLevels.Value.Where(level => level.SingStageId == clearedStageId || level.MultStageId == clearedStageId))
            {
                bool finishedBefore = new[] { level.SingStageId, level.MultStageId }.Any(stageId => stageId > 0 && stageId != clearedStageId
                    && session.stage.Stages.TryGetValue(stageId, out StageDatum? datum) && datum.Passed);
                bool hasStarRewards = TableReaderV2.Parse<AscNet.Table.V2.share.fuben.experiment.ExperimentClaimTable>().Any(claim => claim.LevelId == level.Id);
                if (hasStarRewards || !finishedBefore)
                    session.SendPush("NotifyUpdateExperimentId", MessagePackPayloads.Serialize(new Dictionary<string, object?>
                    {
                        ["Id"] = level.Id,
                        ["Info"] = hasStarRewards ? BuildExperimentInfo(session.stage, level.Id) : null
                    }));
            }
        }
        // Minimal inactive initial payloads: no Game2048/GoldenMiner activity tables exist in Resources/table/,
        // and all list/map fields stay non-null so Lua pairs()/ipairs() loops in XGame2048Agency and XGoldenMinerDataDb never fault.
        internal static Dictionary<string, object?> BuildGame2048Payload() => new()
        {
            ["Game2048DataDb"] = new Dictionary<string, object?>
            {
                ["ActivityId"] = 0,
                ["StageContext"] = null,
                ["StageFinish"] = Array.Empty<object>()
            }
        };

        internal static Dictionary<string, object?> BuildGoldenMinerPayload() => new()
        {
            ["StageDataDb"] = new Dictionary<string, object?>
            {
                ["ActivityId"] = 0,
                ["StageScores"] = 0,
                ["TotalMaxScores"] = 0,
                ["TotalMaxScoresCharacter"] = 0,
                ["TotalMaxScoresHexes"] = Array.Empty<object>(),
                ["TodayPlayGame"] = 0,
                ["TotalPlayCount"] = 0,
                ["CurrentPlayStage"] = 0,
                ["CurrentState"] = 0,
                ["RedEnvelopeProgress"] = new Dictionary<string, object?>(),
                ["CharacterId"] = 0,
                ["CharacterDbs"] = Array.Empty<object>(),
                ["FinishStageId"] = Array.Empty<object>(),
                ["ItemColumns"] = new Dictionary<string, object?>(),
                ["BuffColumns"] = new Dictionary<string, object?>(),
                ["UpgradeStrengthens"] = Array.Empty<object>(),
                ["MinerShopDbs"] = Array.Empty<object>(),
                ["ItemBuyRecord"] = new Dictionary<string, object?>(),
                ["StageMapInfos"] = Array.Empty<object>(),
                ["HideTaskInfo"] = Array.Empty<object>(),
                ["HideStageCount"] = 0,
                ["TotalScore"] = 0,
                ["IsSaveFailed"] = false,
                ["HexRecords"] = Array.Empty<object>(),
                ["HexUpgradeRecord"] = new Dictionary<string, object?>(),
                ["HexHistory"] = Array.Empty<object>(),
                ["TotalHexCount"] = 0,
                ["FinishTeachMap"] = Array.Empty<object>(),
                ["IsFinishAllTeach"] = false,
                ["RandMapIds"] = Array.Empty<object>(),
                ["CoreGenerateResults"] = Array.Empty<object>(),
                ["CommonGenerateResults"] = Array.Empty<object>(),
                ["CommonHexSelectCount"] = 0,
                ["CommonHexRefreshCount"] = 0
            }
        };
        private static Dictionary<string, object?> BuildTaikoMasterPayload() => PayloadFromJson("""{"TaikoMasterData":{"ActivityId":0,"StageDataList":[],"Setting":{"AppearOffset":0,"JudgeOffset":0}}}""");
        private static Dictionary<string, object?> BuildSelfChoiceLottoPayload(Player player) => LottoManager.BuildSelfChoicePayload(player);

        private static readonly int[] CurrentEventTaskBatchBounty = [15001, 15002];
        private static readonly int[] RetroArcadeTaskBatchEntry = [78020, 78021, 78022, 78023, 78024, 78025, 78026, 78027, 78028, 78029, 78030, 97625, 97626, 97627, 97628, 97629, 97630, 97631, 97632, 97633, 97634, 97635, 97645, 97646, 90933, 99928, 99929, 99930];
        private static readonly int[] RetroArcadeTaskBatchPostTaikoA = [86513, 86514, 86515, 86516];
        private static readonly int[] RetroArcadeTaskBatchPostTaikoB = [85951, 85965, 86023, 86024, 86025, 86026, 86027, 86028, 86029, 86030, 86031, 86032, 86033, 86034, 86035, 86036, 86037, 86038, 86052, 86053, 86054, 86055, 86056, 86057, 86058, 86059, 86060, 86061, 86062, 86063, 86064, 86065, 86066, 86078, 86079, 86080, 86092, 86093, 86094, 86214, 86228, 86326, 86340];
        private static readonly int[] RetroArcadeTaskBatchPostSubModesA = [990000, 990001, 990002, 990003, 990004, 990005, 990006, 990011, 990012, 990013, 990014, 990015, 990016, 990017, 990018, 990019, 990020, 990021, 990022, 990023, 990024, 990025, 990026, 990027, 990028, 990029, 990030, 990031, 990032, 990033, 990034, 990035, 990036, 990037, 990046, 990047, 990048, 990049];
        private static readonly int[] RetroArcadeTaskBatchPostSubModesB = [990050, 990051, 990052, 990053, 990054, 990055, 990056, 990057, 990058, 990059, 990060, 990061, 990062, 990063, 990064, 990065, 990066, 990067, 990068, 990069, 990070, 990071, 990072, 990073, 990074, 990075, 990076, 990077, 990078, 990079, 990080, 990081, 990082, 990083, 990084];
        private static readonly int[] RetroArcadeTaskBatchPostSubModesC = [990101, 990102, 990103, 990104, 990105, 990106, 990107, 990108, 990109, 990110, 990111, 990112, 990113, 990114, 990115, 990116, 990117, 990118, 990119];

        private static void SendCurrentEventTaskBatch(Session session, int[] taskIds)
        {
            TaskModule.SendCurrentTaskBatch(session, taskIds);
        }

        private static Dictionary<string, object?> PayloadFromJson(string json)
        {
            return MessagePackPayloads.PayloadFromJson(json);
        }
    }
}
