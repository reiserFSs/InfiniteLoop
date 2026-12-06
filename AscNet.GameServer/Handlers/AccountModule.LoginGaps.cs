using System.Globalization;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Game;
using AscNet.Table.V2.share.draw;
using AscNet.Table.V2.share.fuben;
using AscNet.Table.V2.share.task;

namespace AscNet.GameServer.Handlers
{
    internal partial class AccountModule
    {
        private const int ItemRestrictTypeDrawCanLiver = 1; // XEnumConst.ItemRestrict.Type.DrawCanLiver

        private static class LoginGapTables
        {
            public static readonly Lazy<IReadOnlyList<DrawCanLiverActivityTable>> DrawCanLiverActivities = new(() =>
                TableReaderV2.Parse<DrawCanLiverActivityTable>().OrderBy(row => row.Id).ToArray());
            public static readonly Lazy<IReadOnlyList<TaskTimeLimitTable>> TimeLimitTaskGroups = new(() =>
                TableReaderV2.Parse<TaskTimeLimitTable>().OrderBy(row => row.Id).ToArray());
            public static readonly Lazy<IReadOnlyDictionary<int, TaskTable>> TasksById = new(() =>
                TableReaderV2.Parse<TaskTable>().ToDictionary(row => row.Id));
            public static readonly Lazy<IReadOnlyDictionary<int, StageTable>> StagesById = new(() =>
                TableReaderV2.Parse<StageTable>().ToDictionary(row => row.StageId));
        }

        internal readonly record struct ArchiveStoryPvMailUnlocks(
            List<dynamic> UnlockStoryDetails,
            List<uint> UnlockPvDetails,
            List<int> UnlockMails);

        internal static Dictionary<string, object?> BuildItemRestrictLoginData(Session session) =>
            BuildItemRestrictLoginData(session, DateTimeOffset.UtcNow);

        internal static Dictionary<string, object?> BuildItemRestrictLoginData(Session session, DateTimeOffset now)
        {
            DrawCanLiverActivityTable? activeActivity = LoginGapTables.DrawCanLiverActivities.Value
                .FirstOrDefault(activity => ActivityScheduleService.IsOpen(activity.TimeId, now));
            if (activeActivity is null)
                return new() { ["Data"] = Array.Empty<object>() };

            List<TaskTimeLimitTable> groups = LoginGapTables.TimeLimitTaskGroups.Value
                .Where(group => group.TimeId == activeActivity.TimeId)
                .ToList();
            if (groups.Count == 0)
                return new() { ["Data"] = Array.Empty<object>() };

            HashSet<int> groupTaskIds = [];
            foreach (TaskTimeLimitTable group in groups)
            {
                AddPositiveIds(groupTaskIds, group.TaskId);
                AddPositiveIds(groupTaskIds, group.DayTaskId);
                AddPositiveIds(groupTaskIds, group.WeekTaskId);
            }

            Dictionary<int, int> maxByItem = [];
            Dictionary<int, int> gainByItem = [];
            MissionProgressState progress = session.player.MissionProgress;

            foreach (int taskId in groupTaskIds)
            {
                if (!LoginGapTables.TasksById.Value.TryGetValue(taskId, out TaskTable? task) || task.RewardId is not > 0)
                    continue;
                bool claimed = progress.ClaimedTaskIds.Contains(taskId)
                    || session.stage.FinishedTasks.Contains(taskId);
                foreach (var goods in RewardHandler.GetRewardGoods(task.RewardId.Value))
                {
                    if (goods.TemplateId <= 0 || goods.Count <= 0)
                        continue;
                    maxByItem[goods.TemplateId] = checked(maxByItem.GetValueOrDefault(goods.TemplateId) + goods.Count);
                    if (claimed)
                        gainByItem[goods.TemplateId] = checked(gainByItem.GetValueOrDefault(goods.TemplateId) + goods.Count);
                }
            }

            int[] orderedItemIds = maxByItem.Keys.OrderBy(id => id).ToArray();
            return new()
            {
                ["Data"] = new object[]
                {
                    new Dictionary<string, object?>
                    {
                        ["Type"] = ItemRestrictTypeDrawCanLiver,
                        ["Id"] = activeActivity.Id,
                        ["TaskGroupId"] = groups.Select(group => group.Id).ToArray(),
                        ["ItemId"] = orderedItemIds,
                        ["ItemMaxCount"] = orderedItemIds.Select(id => maxByItem[id]).ToArray(),
                        ["GainItemCount"] = orderedItemIds.Select(id => gainByItem.GetValueOrDefault(id)).ToArray(),
                        ["IsChangeTrigger"] = false
                    }
                }
            };
        }

        internal static List<NotifyDailyFubenLoginData.NotifyDailyFubenLoginDataRecord> BuildDailyFubenRecords(Session session) =>
            BuildDailyFubenRecords(session, ResolveResourcePath("Resources", "table", "share", "fuben", "daily", "DailyDungeonData.tsv"));

        internal static List<NotifyDailyFubenLoginData.NotifyDailyFubenLoginDataRecord> BuildDailyFubenRecords(
            Session session,
            string? dailyDungeonDataTsvPath)
        {
            if (string.IsNullOrWhiteSpace(dailyDungeonDataTsvPath) || !File.Exists(dailyDungeonDataTsvPath))
                return [];

            List<NotifyDailyFubenLoginData.NotifyDailyFubenLoginDataRecord> records = [];
            foreach (Dictionary<string, string> row in ParseTsvRows(dailyDungeonDataTsvPath))
            {
                if (!TryParsePositiveInt(row.GetValueOrDefault("Id"), out int chapterId))
                    continue;

                StageDatum? latest = null;
                foreach (int stageId in ParseIndexedPositiveInts(row, "StageId"))
                {
                    if (!session.stage.Stages.TryGetValue(stageId, out StageDatum? datum))
                        continue;
                    if (!datum.Passed && datum.PassTimesTotal <= 0 && datum.LastPassTime <= 0)
                        continue;
                    if (latest is null
                        || datum.LastPassTime > latest.LastPassTime
                        || (datum.LastPassTime == latest.LastPassTime && datum.StageId > latest.StageId))
                    {
                        latest = datum;
                    }
                }

                if (latest is not null)
                {
                    records.Add(new NotifyDailyFubenLoginData.NotifyDailyFubenLoginDataRecord
                    {
                        ChapterId = checked((uint)chapterId),
                        StageId = checked((uint)latest.StageId)
                    });
                }
            }

            records.Sort((a, b) => a.ChapterId.CompareTo(b.ChapterId));
            return records;
        }

        internal static ArchiveStoryPvMailUnlocks BuildArchiveStoryPvMailUnlocks(Session session) =>
            BuildArchiveStoryPvMailUnlocks(
                session,
                DateTimeOffset.UtcNow,
                ResolveResourcePath("Resources", "table", "share", "archive"));

        internal static ArchiveStoryPvMailUnlocks BuildArchiveStoryPvMailUnlocks(
            Session session,
            DateTimeOffset now,
            string? archiveTableDirectory)
        {
            List<dynamic> storyDetails = [];
            List<uint> pvDetails = [];
            List<int> mails = [];

            if (string.IsNullOrWhiteSpace(archiveTableDirectory) || !Directory.Exists(archiveTableDirectory))
                return new(storyDetails, pvDetails, mails);

            HashSet<string> passedStoryIds = CollectPassedStoryIds(session.stage);
            HashSet<int> persistedStoryUnlocks = CollectPersistedArchiveUnlocks(session.player, "StoryDetail");
            HashSet<int> persistedPvUnlocks = CollectPersistedArchiveUnlocks(session.player, "PvDetail");
            HashSet<int> persistedMailUnlocks = CollectPersistedArchiveUnlocks(session.player, "Mail");

            string storyDetailPath = Path.Combine(archiveTableDirectory, "StoryDetail.tsv");
            if (File.Exists(storyDetailPath))
            {
                SortedSet<int> unlocked = [];
                foreach (Dictionary<string, string> row in ParseTsvRows(storyDetailPath))
                {
                    if (!TryParsePositiveInt(row.GetValueOrDefault("Id"), out int id))
                        continue;
                    if (!IsArchiveUnlockTimeReached(row.GetValueOrDefault("UnLockTime"), now))
                        continue;

                    bool byCondition = TryParsePositiveInt(row.GetValueOrDefault("Condition"), out int conditionId)
                        && PayModule.AreConditionsSatisfied(session, [conditionId]);
                    bool byStageStory = ParseIndexedStrings(row, "StoryId").Any(passedStoryIds.Contains);
                    if (byCondition || byStageStory || persistedStoryUnlocks.Contains(id))
                        unlocked.Add(id);
                }

                foreach (int id in unlocked)
                    storyDetails.Add(id);
            }

            string pvDetailPath = Path.Combine(archiveTableDirectory, "PVDetail.tsv");
            if (File.Exists(pvDetailPath))
            {
                SortedSet<uint> unlocked = [];
                foreach (Dictionary<string, string> row in ParseTsvRows(pvDetailPath))
                {
                    if (!TryParsePositiveInt(row.GetValueOrDefault("Id"), out int id))
                        continue;
                    if (!IsArchiveUnlockTimeReached(row.GetValueOrDefault("UnLockTime"), now))
                        continue;

                    bool byStage = TryParsePositiveInt(row.GetValueOrDefault("StageId"), out int stageId)
                        && session.stage.Stages.TryGetValue(stageId, out StageDatum? stageDatum)
                        && stageDatum.Passed;
                    bool byCondition = TryParsePositiveInt(row.GetValueOrDefault("Condition"), out int conditionId)
                        && PayModule.AreConditionsSatisfied(session, [conditionId]);
                    if (byStage || byCondition || persistedPvUnlocks.Contains(id))
                        unlocked.Add(checked((uint)id));
                }

                pvDetails.AddRange(unlocked);
            }

            string archiveMailPath = Path.Combine(archiveTableDirectory, "ArchiveMail.tsv");
            if (File.Exists(archiveMailPath))
            {
                SortedSet<int> unlocked = [];
                HashSet<int> ownedMailGroupIds = session.player.Mails
                    .Where(mail => mail.GroupId > 0)
                    .Select(mail => mail.GroupId)
                    .ToHashSet();
                HashSet<string> ownedMailIds = session.player.Mails
                    .Where(mail => !string.IsNullOrWhiteSpace(mail.Id))
                    .Select(mail => mail.Id)
                    .ToHashSet(StringComparer.Ordinal);

                foreach (Dictionary<string, string> row in ParseTsvRows(archiveMailPath))
                {
                    if (!TryParsePositiveInt(row.GetValueOrDefault("Id"), out int id))
                        continue;
                    if (!IsArchiveUnlockTimeReached(row.GetValueOrDefault("UnLockTime"), now))
                        continue;

                    bool byCondition = TryParsePositiveInt(row.GetValueOrDefault("Condition"), out int conditionId)
                        && PayModule.AreConditionsSatisfied(session, [conditionId]);
                    bool byMail = ownedMailGroupIds.Contains(id) || ownedMailIds.Contains(id.ToString(CultureInfo.InvariantCulture));
                    if (byCondition || byMail || persistedMailUnlocks.Contains(id))
                        unlocked.Add(id);
                }

                mails.AddRange(unlocked);
            }

            return new(storyDetails, pvDetails, mails);
        }

        private static void AddPositiveIds(HashSet<int> destination, IReadOnlyList<int>? ids)
        {
            if (ids is null)
                return;
            foreach (int id in ids)
            {
                if (id > 0)
                    destination.Add(id);
            }
        }

        private static HashSet<string> CollectPassedStoryIds(Stage stage)
        {
            HashSet<string> storyIds = new(StringComparer.Ordinal);
            foreach ((long stageId, StageDatum datum) in stage.Stages)
            {
                if (!datum.Passed || stageId is <= 0 or > int.MaxValue)
                    continue;
                if (!LoginGapTables.StagesById.Value.TryGetValue((int)stageId, out StageTable? row))
                    continue;
                if (!string.IsNullOrWhiteSpace(row.BeginStoryId))
                    storyIds.Add(row.BeginStoryId);
                if (!string.IsNullOrWhiteSpace(row.EndStoryId))
                    storyIds.Add(row.EndStoryId);
            }
            return storyIds;
        }

        private static HashSet<int> CollectPersistedArchiveUnlocks(Player player, string kind) =>
            (player.ArchiveUnlocks ?? [])
                .Where(row => row.Kind == kind && row.Id > 0)
                .Select(row => row.Id)
                .ToHashSet();

        private static bool IsArchiveUnlockTimeReached(string? unlockTimeText, DateTimeOffset now)
        {
            if (string.IsNullOrWhiteSpace(unlockTimeText))
                return true;
            if (!DateTime.TryParse(unlockTimeText.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime parsed))
                return true;
            return new DateTimeOffset(parsed, TimeSpan.Zero) <= now.ToUniversalTime();
        }

        private static string? ResolveResourcePath(params string[] segments)
        {
            string relative = Path.Combine(segments);
            if (File.Exists(relative) || Directory.Exists(relative))
                return Path.GetFullPath(relative);
            string baseRelative = Path.Combine([AppContext.BaseDirectory, .. segments]);
            if (File.Exists(baseRelative) || Directory.Exists(baseRelative))
                return Path.GetFullPath(baseRelative);
            return null;
        }

        private static IEnumerable<Dictionary<string, string>> ParseTsvRows(string path)
        {
            string[] lines = File.ReadAllLines(path);
            if (lines.Length <= 1)
                yield break;

            string[] headers = lines[0].Split('\t');
            for (int lineIndex = 1; lineIndex < lines.Length; lineIndex++)
            {
                string line = lines[lineIndex];
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                string[] cells = line.Split('\t');
                Dictionary<string, string> row = new(StringComparer.Ordinal);
                for (int col = 0; col < headers.Length; col++)
                {
                    string header = headers[col].Trim();
                    if (header.Length == 0)
                        continue;
                    row[header] = col < cells.Length ? cells[col].Trim() : string.Empty;
                }
                yield return row;
            }
        }

        private static IEnumerable<int> ParseIndexedPositiveInts(Dictionary<string, string> row, string prefix)
        {
            foreach ((string key, string value) in row)
            {
                if ((key == prefix || (key.StartsWith(prefix, StringComparison.Ordinal) && key.Length > prefix.Length && key[prefix.Length] == '['))
                    && TryParsePositiveInt(value, out int parsed))
                {
                    yield return parsed;
                }
            }
        }

        private static IEnumerable<string> ParseIndexedStrings(Dictionary<string, string> row, string prefix)
        {
            foreach ((string key, string value) in row)
            {
                if ((key == prefix || (key.StartsWith(prefix, StringComparison.Ordinal) && key.Length > prefix.Length && key[prefix.Length] == '['))
                    && !string.IsNullOrWhiteSpace(value))
                {
                    yield return value;
                }
            }
        }

        private static bool TryParsePositiveInt(string? raw, out int value)
        {
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value > 0)
                return true;
            value = 0;
            return false;
        }
    }
}
