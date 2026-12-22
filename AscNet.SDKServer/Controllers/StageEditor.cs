using AscNet.Common.Database;
using AscNet.Common.Database.Transfer;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.fuben;
using AscNet.Table.V2.share.fuben.extrachapter;
using AscNet.Table.V2.share.fuben.mainline;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AscNet.SDKServer.Controllers
{
    /// <summary>One stage as the stage editor shows it. <c>Stars</c> counts the record's star bits (0-3).</summary>
    public sealed record StageView(long Id, string Name, bool Cleared, int Stars);

    /// <summary>
    /// A chapter of the story or of the side stories. <c>Kind</c> is <c>main</c> or <c>extra</c>; <c>Number</c> is the
    /// chapter's number in the game's chapter list (main 0 is the prologue); <c>Difficulty</c> 1 normal, 2 hard, 3 variation.
    /// </summary>
    public sealed record StageChapterView(string Key, string Kind, int Number, int Difficulty, int Total, int Cleared, IReadOnlyList<StageView> Stages);

    public sealed record PlayerStagesView(long Uid, bool HasStages, int Records, IReadOnlyList<StageChapterView> Chapters, IReadOnlyList<StageView> Others);

    /// <summary>
    /// The stage page of the database tool: a player's raw stage completion records, by chapter. Writes go through
    /// <see cref="StageClears"/>, the same code as the in-game <c>stage</c> command, and are journaled so they can be undone.
    /// Only completion records and the hidden-stage unlocks that clearing grants change; rewards, treasures and activity
    /// state are not replayed. Callers run writes only while nobody is playing.
    /// </summary>
    public static class StageEditor
    {
        private sealed record Chapter(string Key, string Kind, int Number, int Difficulty, int[] StageIds);

        private static readonly Lazy<List<Chapter>> Chapters = new(BuildChapters);

        private static List<Chapter> BuildChapters()
        {
            List<Chapter> chapters = new();
            HashSet<string> seen = new();
            Dictionary<int, ChapterTable> main = TableReaderV2.Parse<ChapterTable>().GroupBy(x => x.ChapterId).ToDictionary(g => g.Key, g => g.First());
            foreach (ChapterMainTable row in TableReaderV2.Parse<ChapterMainTable>().OrderBy(x => x.Id))
                for (int i = 0; i < row.ChapterId.Count; i++)
                    if (main.TryGetValue(row.ChapterId[i], out ChapterTable? chapter) && seen.Add("main:" + chapter.ChapterId))
                        chapters.Add(new Chapter("main:" + chapter.ChapterId, "main", row.Id - 1000, i + 1, Stages(chapter.StageId)));
            Dictionary<int, ChapterExtraDetailsTable> extra = TableReaderV2.Parse<ChapterExtraDetailsTable>().GroupBy(x => x.ChapterId)
                .ToDictionary(g => g.Key, g => g.First());
            int number = 0;
            foreach (ChapterExtraTable row in TableReaderV2.Parse<ChapterExtraTable>().OrderBy(x => x.Id))
            {
                number++;
                foreach (int id in row.ChapterId)
                    if (extra.TryGetValue(id, out ChapterExtraDetailsTable? chapter) && seen.Add("extra:" + id))
                        chapters.Add(new Chapter("extra:" + id, "extra", number, chapter.Difficult, Stages(chapter.StageId)));
            }
            return chapters;
        }

        private static int[] Stages(IEnumerable<int> ids) => ids.Where(id => id > 0 && StageClears.Find(id) is not null).Distinct().ToArray();

        private static string Name(long id) => StageClears.Find(id) is { } row && !string.IsNullOrWhiteSpace(row.Name) ? row.Name.Trim() : "#" + id;

        private static int StarCount(long mark) => System.Numerics.BitOperations.PopCount((ulong)(mark & StageClears.AllStars));

        private static StageView View(long id, StageDatum? record) => new(id, Name(id), record?.Passed == true, record is null ? 0 : StarCount(record.StarsMark));

        public static PlayerStagesView Read(long uid)
        {
            CheckPlayer(uid);
            Stage? stage = Find(uid);
            Dictionary<long, StageDatum> records = stage?.Stages ?? new();
            HashSet<long> inChapters = new();
            List<StageChapterView> chapters = new();
            foreach (Chapter chapter in Chapters.Value)
            {
                List<StageView> stages = chapter.StageIds.Select(id => View(id, records.GetValueOrDefault(id))).ToList();
                inChapters.UnionWith(chapter.StageIds.Select(id => (long)id));
                chapters.Add(new StageChapterView(chapter.Key, chapter.Kind, chapter.Number, chapter.Difficulty, stages.Count, stages.Count(s => s.Cleared), stages));
            }
            List<StageView> others = records.Where(r => !inChapters.Contains(r.Key)).OrderBy(r => r.Key).Select(r => View(r.Key, r.Value)).ToList();
            return new PlayerStagesView(uid, stage is not null, records.Count, chapters, others);
        }

        /// <summary>Stages by name or id, for adding one that is in no chapter.</summary>
        public static IReadOnlyList<StageView> Search(string query, int limit = 40)
        {
            string q = query.Trim();
            if (q.Length == 0)
                return [];
            bool numeric = long.TryParse(q, out long id);
            return StageClears.All
                .Where(row => numeric ? row.StageId == id || row.StageId.ToString().StartsWith(q, StringComparison.Ordinal)
                    : (row.Name ?? "").Contains(q, StringComparison.OrdinalIgnoreCase))
                .OrderBy(row => row.StageId).Take(Math.Clamp(limit, 1, 100))
                .Select(row => new StageView(row.StageId, Name(row.StageId), false, 0)).ToList();
        }

        /// <summary>
        /// <paramref name="cleared"/> true: the stage is cleared with <paramref name="stars"/> stars (all three when not
        /// given); an existing record keeps its counts and times. False: the record is removed.
        /// </summary>
        public static void SetStage(long uid, long stageId, bool cleared, int? stars)
        {
            StageTable row = StageClears.Find(stageId) ?? throw new EditRejected("bad-stage", $"There is no stage {stageId}.");
            if (stars is < 0 or > 3)
                throw new EditRejected("bad-stars", "Stars are 0 to 3.");
            long mark = stars is null ? StageClears.AllStars : (1L << stars.Value) - 1;
            Change(uid, $"{Name(stageId)} ({stageId}): " + (cleared ? $"cleared, {stars ?? 3} stars" : "record removed"), stage =>
            {
                if (!cleared)
                {
                    if (!stage.Stages.Remove(stageId))
                        throw new EditRejected("missing", "The player has no record of that stage.");
                    return;
                }
                if (stage.Stages.TryGetValue(stageId, out StageDatum? record))
                {
                    record.Passed = true;
                    record.StarsMark = mark;
                    if (record.PassTimesTotal < 1)
                        record.PassTimesTotal = 1;
                    if (record.LastPassTime == 0)
                        record.LastPassTime = DateTimeOffset.Now.ToUnixTimeSeconds();
                }
                else
                {
                    stage.Stages.Add(stageId, StageClears.NewRecord(stageId, mark));
                }
                StageClears.GrantUnlockEvents(stage, [row]);
            });
        }

        /// <summary>Every stage of one chapter cleared with three stars.</summary>
        public static int ClearChapter(long uid, string key)
        {
            Chapter chapter = Chapters.Value.FirstOrDefault(c => c.Key == key) ?? throw new EditRejected("bad-chapter", $"There is no chapter '{key}'.");
            int changed = 0;
            Change(uid, $"chapter {chapter.Kind} {chapter.Number} (difficulty {chapter.Difficulty}): all stages cleared", stage =>
            {
                List<StageTable> rows = chapter.StageIds.Select(id => StageClears.Find(id)!).ToList();
                foreach (StageTable row in rows)
                {
                    if (stage.Stages.TryGetValue(row.StageId, out StageDatum? record))
                    {
                        if (record.Passed && record.StarsMark == StageClears.AllStars)
                            continue;
                        record.Passed = true;
                        record.StarsMark = StageClears.AllStars;
                        if (record.PassTimesTotal < 1)
                            record.PassTimesTotal = 1;
                    }
                    else
                    {
                        stage.Stages.Add(row.StageId, StageClears.NewRecord(row.StageId));
                    }
                    changed++;
                }
                StageClears.GrantUnlockEvents(stage, rows);
            });
            return changed;
        }

        /// <summary>The in-game <c>stage all</c>: every record replaced by a three-star clear of each ordinary stage.</summary>
        public static int ClearAll(long uid)
        {
            int count = 0;
            Change(uid, "all ordinary stages cleared (stage all)", stage =>
            {
                StageClears.ClearAll(stage);
                count = stage.Stages.Count;
            });
            return count;
        }

        private static void CheckPlayer(long uid)
        {
            FilterDefinition<BsonDocument> filter = Builders<BsonDocument>.Filter.Or(
                Builders<BsonDocument>.Filter.Eq("player_data._id", uid), Builders<BsonDocument>.Filter.Eq("player_data.Id", uid));
            if (!Common.Common.db.GetCollection<BsonDocument>("players").Find(filter).Any())
                throw new EditRejected("no-player", $"There is no player {uid}.");
        }

        private static Stage? Find(long uid)
        {
            Stage? stage = Stage.collection.Find(Builders<Stage>.Filter.Eq(x => x.Uid, uid)).FirstOrDefault();
            if (stage is not null)
            {
                // As Stage.FromUid normalizes a loaded document, without creating one for a player who never played.
                stage.Stages ??= new();
                stage.Course ??= new();
                stage.FinishedTasks ??= new();
                stage.PrequelRewardedStages ??= new();
                stage.UnlockEvents ??= new();
            }
            return stage;
        }

        /// <summary>Changes the player's stage document and journals it as it was before and after.</summary>
        private static void Change(long uid, string note, Action<Stage> change)
        {
            CheckPlayer(uid);
            Stage stage = Find(uid) ?? throw new EditRejected("no-game-data", "This player has not entered the game yet, so there are no stage records.");
            IMongoCollection<BsonDocument> raw = Common.Common.db.GetCollection<BsonDocument>("stages");
            BsonDocument before = raw.Find(new BsonDocument("_id", stage.Id)).FirstOrDefault()
                ?? throw new EditRejected("not-found", "The document no longer exists.");
            change(stage);
            stage.SaveChecked();
            BsonDocument after = raw.Find(new BsonDocument("_id", stage.Id)).FirstOrDefault()
                ?? throw new EditRejected("not-found", "The document no longer exists.");
            if (!after.Equals(before))
                DocumentEditor.Record(Common.Common.db, "update", "stages", stage.Id, before, after, "UID " + uid + ": " + note);
        }
    }
}
