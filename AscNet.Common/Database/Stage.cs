using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.Table.V2.share.guide;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Bson.Serialization.Options;
using MongoDB.Driver;

namespace AscNet.Common.Database
{
    #pragma warning disable CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider declaring as nullable.
    public class Stage
    {
        public static IMongoCollection<Stage> collection = Common.db.GetCollection<Stage>("stages");
        
        public static Stage FromUid(long uid)
        {
            Stage stage = collection.Find(Builders<Stage>.Filter.Eq(x => x.Uid, uid)).FirstOrDefault() ?? Create(uid);
            stage.Course ??= new();
            stage.FinishedTasks ??= new();
            stage.PrequelRewardedStages ??= new();
            stage.UnlockEvents ??= new();
            return stage;
        }

        private static Stage Create(long uid)
        {
            Stage stage = new()
            {
                Uid = uid,
                Stages = new(),
                Course = new(),
            };
            foreach (var guideFight in TableReaderV2.Parse<GuideFightTable>())
            {
                stage.AddStage(new StageDatum()
                {
                    StageId = guideFight.StageId,
                    StarsMark = 7,
                    Passed = true,
                    PassTimesToday = 0,
                    PassTimesTotal = 1,
                    BuyCount = 0,
                    Score = 0,
                    LastPassTime = DateTimeOffset.Now.ToUnixTimeSeconds(),
                    RefreshTime = DateTimeOffset.Now.ToUnixTimeSeconds(),
                    CreateTime = DateTimeOffset.Now.ToUnixTimeSeconds(),
                    BestRecordTime = guideFight.DefaultRecordTime,
                    LastRecordTime = guideFight.DefaultRecordTime,
                    BestCardIds = new List<long>() { 1021001 },
                    LastCardIds = new List<long>() { 1021001 }
                });
            }

            try
            {
                collection.InsertOne(stage);
                return stage;
            }
            catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
                Stage? existing = collection.Find(x => x.Uid == uid).FirstOrDefault();
                if (existing is not null)
                    return existing;
                throw;
            }
        }

        public void AddStage(StageDatum stageData)
        {
            if (Stages.ContainsKey(stageData.StageId))
                Stages[stageData.StageId] = stageData;
            else
                Stages.Add(stageData.StageId, stageData);
        }

        public bool AddCourse(uint stageId)
        {
            if (Course.Contains(stageId))
            {
                return false;
            }

            Course.Add(stageId);
            return true;
        }

        public bool AddPrequelRewardedStage(int stageId)
        {
            PrequelRewardedStages ??= new();
            if (PrequelRewardedStages.Contains(stageId))
            {
                return false;
            }

            PrequelRewardedStages.Add(stageId);
            return true;
        }

        public bool AddFinishedTask(int taskId)
        {
            if (FinishedTasks.Contains(taskId))
            {
                return false;
            }

            FinishedTasks.Add(taskId);
            return true;
        }

        public void Save()
        {
            if (DryRun.Active)
                return;
            collection.ReplaceOne(Builders<Stage>.Filter.Eq(x => x.Id, Id), this);
        }

        public void SaveChecked()
        {
            if (DryRun.Active)
                return;
            ReplaceOneResult result = collection.ReplaceOne(Builders<Stage>.Filter.Eq(x => x.Id, Id), this);
            if (!result.IsAcknowledged || result.MatchedCount != 1)
            {
                string matchCount = result.IsAcknowledged ? result.MatchedCount.ToString() : "unacknowledged";
                throw new MongoException($"Stage save for uid {Uid} matched {matchCount} documents.");
            }
        }

        [BsonElement("boss_single_activity_no")]
        public int? BossSingleActivityNo { get; set; }

        [BsonId]
        public ObjectId Id { get; set; }

        [BsonElement("uid")]
        [BsonRequired]
        public long Uid { get; set; }

        [BsonElement("stages")]
        [BsonRequired]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<long, StageDatum> Stages { get; set; }

        public static Stage Reload(ObjectId id, long uid)
        {
            Stage stage = collection.Find(Builders<Stage>.Filter.Eq(x => x.Id, id)).FirstOrDefault()
                ?? throw new InvalidOperationException($"Stage document for uid {uid} disappeared during reconciliation.");
            stage.Course ??= new();
            stage.FinishedTasks ??= new();
            stage.PrequelRewardedStages ??= new();
            stage.UnlockEvents ??= new();
            return stage;
        }

        // List of claimed StageIds
        [BsonElement("course")]
        public List<uint> Course { get; set; } = new();

        [BsonElement("prequel_rewarded_stages")]
        public List<int> PrequelRewardedStages { get; set; } = new();

        [BsonElement("experiment_star_claims")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, List<int>> ExperimentStarClaims { get; set; } = new();

        [BsonElement("finished_tasks")]
        public List<int> FinishedTasks { get; set; } = new();
        [BsonElement("unlock_events")]
        public HashSet<int> UnlockEvents { get; set; } = new();

        [BsonElement("stage_bookmark_data")]
        public StageBookmarkData? StageBookmarkData { get; set; }
    }
}
