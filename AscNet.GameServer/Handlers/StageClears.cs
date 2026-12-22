using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.Table.V2.share.fuben;

namespace AscNet.GameServer.Handlers
{
    /// <summary>
    /// Marks stages cleared without playing them: the records the in-game <c>stage</c> command and the database tool's
    /// stage editor write. Only the completion records and the hidden-stage unlock events that clearing grants change;
    /// rewards, treasures and activity state are not replayed.
    /// </summary>
    public static class StageClears
    {
        /// <summary>All three stars (the record's star bits).</summary>
        public const int AllStars = 7;

        /// <summary>The ordinary story and side stages (ids 10000000-20000000): what <c>stage all</c> clears.</summary>
        public static readonly Lazy<List<StageTable>> Ordinary = new(() =>
            TableReaderV2.Parse<StageTable>().Where(x => x.StageId >= 10000000 && x.StageId <= 20000000).ToList());

        private static readonly Lazy<Dictionary<int, StageTable>> ById = new(() =>
            TableReaderV2.Parse<StageTable>().GroupBy(x => x.StageId).ToDictionary(g => g.Key, g => g.First()));

        public static StageTable? Find(long stageId) =>
            stageId is > 0 and <= int.MaxValue && ById.Value.TryGetValue((int)stageId, out StageTable? row) ? row : null;

        public static IEnumerable<StageTable> All => ById.Value.Values;

        /// <summary>A first clear with the given star bits, as if the stage had been passed once just now.</summary>
        public static StageDatum NewRecord(long stageId, long starsMark = AllStars)
        {
            long now = DateTimeOffset.Now.ToUnixTimeSeconds();
            return new StageDatum
            {
                StageId = stageId,
                StarsMark = starsMark,
                Passed = true,
                PassTimesToday = 0,
                PassTimesTotal = 1,
                BuyCount = 0,
                Score = 0,
                LastPassTime = now,
                RefreshTime = now,
                CreateTime = now,
                BestRecordTime = 0,
                LastRecordTime = 0,
                BestCardIds = new List<long> { 1021001 },
                LastCardIds = new List<long> { 1021001 },
            };
        }

        /// <summary>
        /// <c>stage all</c>: replaces every record with a three-star clear of each ordinary stage. Returns the hidden
        /// stages this newly unlocks.
        /// </summary>
        public static List<int> ClearAll(Stage stage)
        {
            List<StageTable> stages = Ordinary.Value;
            stage.Stages.Clear();
            foreach (StageTable row in stages)
                stage.Stages.Add(row.StageId, NewRecord(row.StageId));
            return GrantUnlockEvents(stage, stages);
        }

        /// <summary>Adds a three-star clear of <paramref name="row"/> unless the player already has a record of it.</summary>
        public static StageDatum? AddIfMissing(Stage stage, StageTable row)
        {
            if (stage.Stages.ContainsKey(row.StageId))
                return null;
            StageDatum record = NewRecord(row.StageId);
            stage.Stages.Add(row.StageId, record);
            return record;
        }

        /// <summary>The hidden-stage unlock events clearing <paramref name="stages"/> grants; returns the newly unlocked hidden stages.</summary>
        public static List<int> GrantUnlockEvents(Stage stage, IEnumerable<StageTable> stages) =>
            FightModule.GrantUnlockEventsForStages(stage, stages);
    }
}
