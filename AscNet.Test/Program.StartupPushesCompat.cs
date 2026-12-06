using System.Runtime.CompilerServices;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer;
using AscNet.GameServer.Game;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.draw;
using AscNet.Table.V2.share.fuben;
using AscNet.Table.V2.share.newactivitycalendar;
using AscNet.Table.V2.share.task;
using MessagePack;
using Newtonsoft.Json.Linq;

namespace AscNet.Test;

internal partial class Program
{
    private static void ValidateStartupPushesCompatibility()
    {
        ValidateGame2048AndGoldenMinerCleanPayloads();
        ValidateNewActivityCalendarRuntimeBuilder();
        ValidateItemRestrictLoginDataBuilder();
        ValidateDailyFubenRecordsBuilder();
        ValidateArchiveStoryPvMailUnlocksBuilder();
        Console.WriteLine("Startup pushes compatibility checks passed.");
    }

    private static Session CreateInMemoryStartupSession(long uid = 510_001)
    {
        Session session = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session));
        AscNet.Common.Database.Player player = new()
        {
            PlayerData = new PlayerData { Id = uid, Level = 85 },
            MissionProgress = new MissionProgressState(),
            SimulatedBattlefield = new SimulatedBattlefieldState(),
            Stronghold = new StrongholdState(),
            Transfinite = new TransfiniteState(),
            WheelchairManualGuideRewardReceipts = [],
            ArchiveUnlocks = [],
            Mails = []
        };
        Stage stage = new()
        {
            Uid = uid,
            Stages = new(),
            Course = new(),
            FinishedTasks = []
        };
        AscNet.Common.Database.Character character = new()
        {
            Uid = uid,
            Characters = []
        };
        AscNet.Common.Database.Inventory inventory = new()
        {
            Uid = uid,
            Items = []
        };
        session.Authenticate(player, character, stage, inventory);
        return session;
    }

    private static JObject RoundTripMsgPackMap(Dictionary<string, object?> payload) =>
        JObject.Parse(MessagePackSerializer.ConvertToJson(MessagePackPayloads.Serialize(payload)));

    private static void AssertEmptyArray(JObject obj, string key, string context)
    {
        if (obj[key] is not JArray arr)
            throw new InvalidDataException($"{context}: expected JSON array for '{key}'.");
        AssertEqual(0, arr.Count, $"{context}.{key} empty");
    }

    private static void ValidateGame2048AndGoldenMinerCleanPayloads()
    {
        JObject game2048 = RoundTripMsgPackMap(AccountModule.BuildGame2048Payload());
        JObject game2048Db = RequiredObject(game2048, "Game2048DataDb", "Game2048 payload");
        AssertEqual(0L, RequiredValue<long>(game2048Db, "ActivityId", JTokenType.Integer, "Game2048DataDb"), "Game2048 clean ActivityId");
        AssertEqual(JTokenType.Null, game2048Db["StageContext"]?.Type ?? JTokenType.None, "Game2048 StageContext is null");
        AssertEmptyArray(game2048Db, "StageFinish", "Game2048DataDb");

        JObject miner = RoundTripMsgPackMap(AccountModule.BuildGoldenMinerPayload());
        JObject minerDb = RequiredObject(miner, "StageDataDb", "GoldenMiner payload");
        AssertEqual(0L, RequiredValue<long>(minerDb, "ActivityId", JTokenType.Integer, "GoldenMiner StageDataDb"), "GoldenMiner clean ActivityId");
        AssertEqual(0L, RequiredValue<long>(minerDb, "StageScores", JTokenType.Integer, "GoldenMiner StageDataDb"), "GoldenMiner StageScores");
        AssertEqual(0L, RequiredValue<long>(minerDb, "TotalPlayCount", JTokenType.Integer, "GoldenMiner StageDataDb"), "GoldenMiner TotalPlayCount");
        AssertEmptyArray(minerDb, "CharacterDbs", "GoldenMiner StageDataDb");
        AssertEmptyArray(minerDb, "FinishStageId", "GoldenMiner StageDataDb");
        AssertEmptyArray(minerDb, "StageMapInfos", "GoldenMiner StageDataDb");
        AssertEmptyArray(minerDb, "RandMapIds", "GoldenMiner StageDataDb");
        AssertEmptyArray(minerDb, "HideTaskInfo", "GoldenMiner StageDataDb");
        AssertEmptyArray(minerDb, "HexRecords", "GoldenMiner StageDataDb");
        AssertEqual(JTokenType.Object, minerDb["RedEnvelopeProgress"]?.Type ?? JTokenType.None, "GoldenMiner RedEnvelopeProgress map");
        AssertEqual(JTokenType.Object, minerDb["ItemColumns"]?.Type ?? JTokenType.None, "GoldenMiner ItemColumns map");
        AssertEqual(JTokenType.Object, minerDb["BuffColumns"]?.Type ?? JTokenType.None, "GoldenMiner BuffColumns map");
        AssertEqual(JTokenType.Object, minerDb["ItemBuyRecord"]?.Type ?? JTokenType.None, "GoldenMiner ItemBuyRecord map");
        AssertEqual(JTokenType.Object, minerDb["HexUpgradeRecord"]?.Type ?? JTokenType.None, "GoldenMiner HexUpgradeRecord map");
    }

    private static void ValidateNewActivityCalendarRuntimeBuilder()
    {
        List<NewActivityCalendarActivityTable> activities = TableReaderV2.Parse<NewActivityCalendarActivityTable>().ToList();
        Dictionary<int, NewActivityCalendarPeriodTable> periods = TableReaderV2.Parse<NewActivityCalendarPeriodTable>()
            .ToDictionary(row => row.PeriodId);
        NewActivityCalendarActivityTable taskBackedActivity = activities.First(activity =>
            activity.TaskSourceGroupId > 0
            && periods.ContainsKey(activity.PeriodId)
            && ActivityScheduleService.TryGet(activity.MainTimeId, out _)
            && ActivityScheduleService.TryGet(periods[activity.PeriodId].TimeId, out _));
        ActivityScheduleEntry openSchedule = ActivityScheduleService.All.Single(entry => entry.Id == taskBackedActivity.MainTimeId);
        DateTimeOffset activeNow = DateTimeOffset.FromUnixTimeSeconds(openSchedule.StartTime + 60);
        long activeUnix = activeNow.ToUnixTimeSeconds();

        // State 1: fresh session.
        Session fresh = CreateInMemoryStartupSession(510_101);
        JObject freshPayload = RoundTripMsgPackMap(AccountModule.BuildNewActivityCalendarPayload(fresh, activeNow));
        JArray openIds = (JArray)freshPayload["OpenActivityIds"]!;
        AssertEqual(true, openIds.Values<int>().Contains(taskBackedActivity.ActivityId), "Calendar OpenActivityIds includes open 4.9 activity");

        JObject freshData = RequiredObject(freshPayload, "NewActivityCalendarData", "Calendar payload");
        JArray freshTimed = (JArray)freshData["TimeLimitActivityInfos"]!;
        JObject? freshTimedEntry = freshTimed.OfType<JObject>()
            .FirstOrDefault(item => item.Value<int>("ActivityId") == taskBackedActivity.ActivityId);
        AssertEqual(true, freshTimedEntry is not null, "Fresh calendar emits TimeLimitActivityInfos for open activity");
        JArray freshPeriods = (JArray)freshTimedEntry!["PeriodInfos"]!;
        AssertEqual(1, freshPeriods.Count, "Fresh calendar period count");
        AssertEqual(taskBackedActivity.PeriodId, freshPeriods[0]!.Value<int>("PeriodId"), "Fresh calendar period id");
        AssertEmptyArray((JObject)freshPeriods[0]!, "GotRewards", "Fresh calendar period GotRewards");

        JArray freshWeeks = (JArray)freshData["WeekActivityInfos"]!;
        int[] freshWeekMainIds = freshWeeks.OfType<JObject>().Select(item => item.Value<int>("MainId")).OrderBy(id => id).ToArray();
        // Only single-SubId weekly modes (1002 War Zone, 1005 Simulated Siege) are active before Pain Cage/Norman/Clash tiers are selected.
        AssertEqual("1002,1005", string.Join(',', freshWeekMainIds), "Fresh calendar emits single-SubId weekly modes only");

        // State 2: progressed session with weekly tiers + claimed tasks + event-cause receipt.
        Session progressed = CreateInMemoryStartupSession(510_102);
        progressed.player.MissionProgress.DailyResetDay = TaskModule.CurrentDailyResetPeriod(activeUnix);
        progressed.player.MissionProgress.WeeklyResetWeek = TaskModule.CurrentWeeklyResetPeriod(activeUnix);
        progressed.player.SimulatedBattlefield.BossLevelType = 3; // GradeType 3
        progressed.player.Stronghold.LevelId = 2;
        progressed.player.Stronghold.BeginTime = checked((uint)(activeUnix - 3600));
        progressed.player.Transfinite = new TransfiniteState { RegionId = 2, BeginTime = activeUnix - 3600 };

        // Claim one task from the timed activity's SourceGroupId that grants a main template item.
        NewActivityCalendarPeriodTable activePeriod = periods[taskBackedActivity.PeriodId];
        TaskTable? timedTask = TableReaderV2.Parse<TaskTable>()
            .FirstOrDefault(task => task.SourceGroupId == taskBackedActivity.TaskSourceGroupId
                && task.RewardId is > 0
                && RewardHandler.GetRewardGoods(task.RewardId.Value).Any(g => activePeriod.MainTemplateId.Contains(g.TemplateId)));
        AssertEqual(true, timedTask is not null, "Found timed calendar task granting tracked reward");
        progressed.player.MissionProgress.ClaimedTaskIds.Add(timedTask!.Id);
        var timedGood = RewardHandler.GetRewardGoods(timedTask.RewardId!.Value)
            .First(g => activePeriod.MainTemplateId.Contains(g.TemplateId));

        // Record a Norman (1003, EventCause 65007) receipt for Black Card (3).
        progressed.player.WheelchairManualGuideRewardReceipts.Add(new WheelchairManualGuideRewardReceipt
        {
            ClaimKey = "test-norman-calendar",
            EventCause = 65007,
            GrantedAt = activeUnix - 60,
            Goods = [new WheelchairManualGuideRewardCount { TemplateId = 3, Count = 200 }]
        });

        JObject progPayload = RoundTripMsgPackMap(AccountModule.BuildNewActivityCalendarPayload(progressed, activeNow));
        JObject progData = RequiredObject(progPayload, "NewActivityCalendarData", "Progressed calendar payload");
        JObject progTimedEntry = ((JArray)progData["TimeLimitActivityInfos"]!).OfType<JObject>()
            .Single(item => item.Value<int>("ActivityId") == taskBackedActivity.ActivityId);
        JArray progTimedRewards = (JArray)((JArray)progTimedEntry["PeriodInfos"]!)[0]!["GotRewards"]!;
        JObject? matchedTimedGood = progTimedRewards.OfType<JObject>()
            .FirstOrDefault(item => item.Value<int>("TemplateId") == timedGood.TemplateId);
        AssertEqual(true, matchedTimedGood is not null && matchedTimedGood.Value<int>("Count") >= timedGood.Count,
            "Progressed calendar TimeLimitActivityInfos aggregates claimed task rewards");

        JArray progWeeks = (JArray)progData["WeekActivityInfos"]!;
        Dictionary<int, JObject> weekByMain = progWeeks.OfType<JObject>().ToDictionary(item => item.Value<int>("MainId"));
        AssertEqual("1001,1002,1003,1004,1005", string.Join(',', weekByMain.Keys.OrderBy(id => id)),
            "Progressed calendar emits all five weekly modes");
        AssertEqual(3, weekByMain[1001].Value<int>("SubId"), "Pain Cage SubId derived from BossLevelType grade");
        AssertEqual(2, weekByMain[1003].Value<int>("SubId"), "Norman SubId derived from Stronghold.LevelId");
        AssertEqual(2, weekByMain[1004].Value<int>("SubId"), "Clash Reflection SubId derived from Transfinite.RegionId");

        JArray normanRewards = (JArray)weekByMain[1003]["GotRewards"]!;
        AssertEqual(1, normanRewards.Count, "Norman GotRewards count from receipt");
        AssertEqual(3, normanRewards[0]!.Value<int>("TemplateId"), "Norman GotRewards TemplateId");
        AssertEqual(200, normanRewards[0]!.Value<int>("Count"), "Norman GotRewards Count");
    }

    private static void ValidateItemRestrictLoginDataBuilder()
    {
        DrawCanLiverActivityTable activity = TableReaderV2.Parse<DrawCanLiverActivityTable>()
            .First(row => TableReaderV2.Parse<TaskTimeLimitTable>().Any(group => group.TimeId == row.TimeId)
                && ActivityScheduleService.TryGet(row.TimeId, out _));
        ActivityScheduleEntry schedule = ActivityScheduleService.All.Single(entry => entry.Id == activity.TimeId);
        TaskTimeLimitTable group = TableReaderV2.Parse<TaskTimeLimitTable>().First(g => g.TimeId == activity.TimeId);

        // State 1: outside all DrawCanLiver schedules -> empty Data.
        long afterAll = ActivityScheduleService.All
            .Where(entry => TableReaderV2.Parse<DrawCanLiverActivityTable>().Any(row => row.TimeId == entry.Id))
            .Max(entry => entry.EndTime);
        Session closedSession = CreateInMemoryStartupSession(510_201);
        JObject closedPayload = RoundTripMsgPackMap(
            AccountModule.BuildItemRestrictLoginData(closedSession, DateTimeOffset.FromUnixTimeSeconds(afterAll + 60)));
        AssertEmptyArray(closedPayload, "Data", "Closed DrawCanLiver ItemRestrict Data");

        // State 2: active window, fresh session -> full ItemMaxCount, zero GainItemCount.
        DateTimeOffset openNow = DateTimeOffset.FromUnixTimeSeconds(schedule.StartTime + 60);
        Session freshSession = CreateInMemoryStartupSession(510_202);
        JObject freshPayload = RoundTripMsgPackMap(AccountModule.BuildItemRestrictLoginData(freshSession, openNow));
        JArray freshList = (JArray)freshPayload["Data"]!;
        AssertEqual(1, freshList.Count, "Active DrawCanLiver ItemRestrict entry count");
        JObject freshEntry = (JObject)freshList[0]!;
        AssertEqual(1, freshEntry.Value<int>("Type"), "ItemRestrict Type == DrawCanLiver (1)");
        AssertEqual(activity.Id, freshEntry.Value<int>("Id"), "ItemRestrict Id matches active DrawCanLiverActivity");
        AssertEqual(true, ((JArray)freshEntry["TaskGroupId"]!).Values<int>().Contains(group.Id), "ItemRestrict TaskGroupId includes matching group");
        int[] itemIds = ((JArray)freshEntry["ItemId"]!).Values<int>().ToArray();
        int[] maxCounts = ((JArray)freshEntry["ItemMaxCount"]!).Values<int>().ToArray();
        int[] freshGains = ((JArray)freshEntry["GainItemCount"]!).Values<int>().ToArray();
        AssertEqual(true, itemIds.Length > 0 && itemIds.Length == maxCounts.Length && itemIds.Length == freshGains.Length,
            "ItemRestrict parallel arrays aligned and non-empty");
        AssertEqual(true, maxCounts.All(count => count > 0), "ItemRestrict ItemMaxCount positive");
        AssertEqual(true, freshGains.All(count => count == 0), "ItemRestrict fresh GainItemCount all zero");

        // State 3: active window, two claimed tasks -> GainItemCount reflects claimed reward totals.
        Session claimedSession = CreateInMemoryStartupSession(510_203);
        int[] firstTwoTasks = group.TaskId.Where(id => id > 0).Take(2).ToArray();
        AssertEqual(2, firstTwoTasks.Length, "Group has at least two tasks");
        Dictionary<int, TaskTable> tasksById = TableReaderV2.Parse<TaskTable>().ToDictionary(t => t.Id);
        int expectedGain = 0;
        foreach (int taskId in firstTwoTasks)
        {
            claimedSession.player.MissionProgress.ClaimedTaskIds.Add(taskId);
            expectedGain += RewardHandler.GetRewardGoods(tasksById[taskId].RewardId ?? 0)
                .Where(g => g.TemplateId == itemIds[0])
                .Sum(g => g.Count);
        }
        JObject claimedPayload = RoundTripMsgPackMap(AccountModule.BuildItemRestrictLoginData(claimedSession, openNow));
        JObject claimedEntry = (JObject)((JArray)claimedPayload["Data"]!)[0]!;
        int[] claimedGains = ((JArray)claimedEntry["GainItemCount"]!).Values<int>().ToArray();
        AssertEqual(expectedGain, claimedGains[0], "ItemRestrict GainItemCount sums claimed task rewards");
        AssertEqual(maxCounts[0], ((JArray)claimedEntry["ItemMaxCount"]!).Values<int>().First(), "ItemRestrict ItemMaxCount unchanged after claims");
    }

    private static void ValidateDailyFubenRecordsBuilder()
    {
        Session session = CreateInMemoryStartupSession(510_301);

        // Missing TSV returns empty list cleanly without hardcoded fallbacks.
        List<NotifyDailyFubenLoginData.NotifyDailyFubenLoginDataRecord> missing =
            AccountModule.BuildDailyFubenRecords(session, Path.Combine(Path.GetTempPath(), $"missing-daily-{Guid.NewGuid():N}.tsv"));
        AssertEqual(0, missing.Count, "DailyFubenRecords empty when DailyDungeonData.tsv is absent");

        string tempTsv = Path.Combine(Path.GetTempPath(), $"ascnet-daily-{Guid.NewGuid():N}.tsv");
        try
        {
            File.WriteAllText(tempTsv,
                "Id\tStageId[1]\tStageId[2]\tStageId[3]\n" +
                "1000\t30010301\t30010302\t30010303\n" +
                "1001\t30010401\t30010402\t\n");

            // Fresh session -> no played stages -> empty records.
            AssertEqual(0, AccountModule.BuildDailyFubenRecords(session, tempTsv).Count,
                "DailyFubenRecords empty for fresh session");

            // Played stages across two chapters: pick latest LastPassTime per chapter.
            session.stage.AddStage(new StageDatum { StageId = 30010301, Passed = true, PassTimesTotal = 1, LastPassTime = 1_700_000_100 });
            session.stage.AddStage(new StageDatum { StageId = 30010303, Passed = true, PassTimesTotal = 2, LastPassTime = 1_700_000_500 });
            session.stage.AddStage(new StageDatum { StageId = 30010302, Passed = true, PassTimesTotal = 1, LastPassTime = 1_700_000_200 });
            session.stage.AddStage(new StageDatum { StageId = 30010401, Passed = true, PassTimesTotal = 1, LastPassTime = 1_700_000_300 });
            session.stage.AddStage(new StageDatum { StageId = 30010402, Passed = true, PassTimesTotal = 1, LastPassTime = 1_700_000_300 });

            List<NotifyDailyFubenLoginData.NotifyDailyFubenLoginDataRecord> records =
                AccountModule.BuildDailyFubenRecords(session, tempTsv);
            AssertEqual(2, records.Count, "DailyFubenRecords emits one record per played chapter");
            AssertEqual(1000u, records[0].ChapterId, "First chapter id sorted");
            AssertEqual(30010303u, records[0].StageId, "Chapter 1000 selects highest LastPassTime stage");
            AssertEqual(1001u, records[1].ChapterId, "Second chapter id sorted");
            AssertEqual(30010402u, records[1].StageId, "Chapter 1001 breaks timestamp tie by higher StageId");
        }
        finally
        {
            if (File.Exists(tempTsv))
                File.Delete(tempTsv);
        }
    }

    private static void ValidateArchiveStoryPvMailUnlocksBuilder()
    {
        Session fresh = CreateInMemoryStartupSession(510_401);

        // Current Resources/table/share/archive lacks StoryDetail/PVDetail/ArchiveMail TSVs -> empty unlocks.
        var defaultUnlocks = AccountModule.BuildArchiveStoryPvMailUnlocks(fresh);
        AssertEqual(0, defaultUnlocks.UnlockStoryDetails.Count, "Default archive story unlocks empty when StoryDetail.tsv absent");
        AssertEqual(0, defaultUnlocks.UnlockPvDetails.Count, "Default archive PV unlocks empty when PVDetail.tsv absent");
        AssertEqual(0, defaultUnlocks.UnlockMails.Count, "Default archive mail unlocks empty when ArchiveMail.tsv absent");

        StageTable stageWithStory = TableReaderV2.Parse<StageTable>()
            .First(row => !string.IsNullOrWhiteSpace(row.BeginStoryId));

        string tempDir = Path.Combine(Path.GetTempPath(), $"ascnet-archive-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "StoryDetail.tsv"),
                "Id\tCondition\tUnLockTime\tStoryId[1]\n" +
                $"100001\t0\t\t{stageWithStory.BeginStoryId}\n" +
                $"100002\t0\t2099/1/1 0:00\t{stageWithStory.BeginStoryId}\n");
            File.WriteAllText(Path.Combine(tempDir, "PVDetail.tsv"),
                "Id\tStageId\tCondition\tUnLockTime\n" +
                $"102001\t{stageWithStory.StageId}\t0\t\n" +
                "102002\t99999999\t0\t\n");
            File.WriteAllText(Path.Combine(tempDir, "ArchiveMail.tsv"),
                "Id\tCondition\tUnLockTime\n" +
                "113\t0\t\n" +
                "114\t0\t\n");

            DateTimeOffset now = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);

            // Fresh session -> nothing unlocked.
            var emptyFromTables = AccountModule.BuildArchiveStoryPvMailUnlocks(fresh, now, tempDir);
            AssertEqual(0, emptyFromTables.UnlockStoryDetails.Count, "Fresh session has no story detail unlocks");
            AssertEqual(0, emptyFromTables.UnlockPvDetails.Count, "Fresh session has no PV detail unlocks");
            AssertEqual(0, emptyFromTables.UnlockMails.Count, "Fresh session has no archive mail unlocks");

            // Progressed session -> passed stage unlocks story + PV, owned mail unlocks archive mail, future unlock stays locked.
            Session progressed = CreateInMemoryStartupSession(510_402);
            progressed.stage.AddStage(new StageDatum { StageId = stageWithStory.StageId, Passed = true, PassTimesTotal = 1 });
            progressed.player.Mails.Add(new PlayerMail { Id = "mail-1", GroupId = 113 });

            var unlocks = AccountModule.BuildArchiveStoryPvMailUnlocks(progressed, now, tempDir);
            AssertEqual(1, unlocks.UnlockStoryDetails.Count, "Progressed session unlocks matching StoryDetail only");
            AssertEqual(100001, (int)unlocks.UnlockStoryDetails[0], "Unlocked StoryDetail Id");
            AssertEqual(1, unlocks.UnlockPvDetails.Count, "Progressed session unlocks matching PVDetail only");
            AssertEqual(102001u, unlocks.UnlockPvDetails[0], "Unlocked PVDetail Id");
            AssertEqual(1, unlocks.UnlockMails.Count, "Progressed session unlocks matching ArchiveMail only");
            AssertEqual(113, unlocks.UnlockMails[0], "Unlocked ArchiveMail Id");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}
