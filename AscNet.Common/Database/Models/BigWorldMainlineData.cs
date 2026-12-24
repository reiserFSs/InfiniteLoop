using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Bson.Serialization.Options;
using MongoDB.Driver;

namespace AscNet.Common.Database
{
    [BsonIgnoreExtraElements]
    public sealed class BigWorldMainlineData
    {
        public static IMongoCollection<BigWorldMainlineData> collection =
            Common.db.GetCollection<BigWorldMainlineData>("big_world_mainline_data");

        [BsonId]
        public long PlayerId { get; set; }

        [BsonElement("stages")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, BigWorldMainlineStageRecord> Stages { get; set; } = new();

        [BsonElement("mains")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, BigWorldMainlineMainRecord> Mains { get; set; } = new();

        [BsonElement("message_states")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, int> MessageStates { get; set; } = new();

        [BsonElement("last_world_id")]
        public int LastWorldId { get; set; }

        [BsonElement("last_level_id")]
        public int LastLevelId { get; set; }

        [BsonElement("active_stage_id")]
        public int ActiveStageId { get; set; }

        [BsonElement("active_main_id")]
        public int ActiveMainId { get; set; }

        [BsonElement("temp_items")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, BigWorldMainlineTempItemRecord> TempItems { get; set; } = new();

        [BsonElement("has_active_temp_bag")]
        public bool HasActiveTempBag { get; set; }

        [BsonElement("album_photo_id_sequence")]
        public int AlbumPhotoIdSequence { get; set; }

        [BsonElement("album_photos")]
        public List<BigWorldAlbumPhoto> AlbumPhotos { get; set; } = new();

        [BsonElement("fov_type")]
        public int FovType { get; set; }

        [BsonElement("level_fov_datas")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, int> LevelFovDatas { get; set; } = new();

        [BsonElement("guide_data")]
        public List<int> GuideData { get; set; } = new();

        [BsonElement("custom_param_mark_data")]
        public List<int> CustomParamMarkData { get; set; } = new();

        [BsonElement("finished_bt_nodes")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, List<int>> FinishedBtNodes { get; set; } = new();

        [BsonElement("claimed_bigworld_reward_groups")]
        public List<int> ClaimedBigWorldRewardGroups { get; set; } = new();

        public static BigWorldMainlineData LoadOrCreate(long playerId)
        {
            BigWorldMainlineData? existing = collection
                .Find(Builders<BigWorldMainlineData>.Filter.Eq(x => x.PlayerId, playerId))
                .FirstOrDefault();
            if (existing is not null)
            {
                existing.Normalize();
                return existing;
            }

            BigWorldMainlineData created = new() { PlayerId = playerId };
            try
            {
                collection.InsertOne(created);
                return created;
            }
            catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
                BigWorldMainlineData loaded = collection
                    .Find(Builders<BigWorldMainlineData>.Filter.Eq(x => x.PlayerId, playerId))
                    .First();
                loaded.Normalize();
                return loaded;
            }
        }

        public static BigWorldMainlineData? FindByPlayerId(long playerId)
        {
            BigWorldMainlineData? existing = collection
                .Find(Builders<BigWorldMainlineData>.Filter.Eq(x => x.PlayerId, playerId))
                .FirstOrDefault();
            existing?.Normalize();
            return existing;
        }

        public void Save()
        {
            if (DryRun.Active)
                return;
            Normalize();
            collection.ReplaceOne(
                Builders<BigWorldMainlineData>.Filter.Eq(x => x.PlayerId, PlayerId),
                this,
                new ReplaceOptions { IsUpsert = true });
        }

        public void Normalize()
        {
            Stages ??= new();
            Mains ??= new();
            MessageStates ??= new();
            TempItems ??= new();
            AlbumPhotos ??= new();
            LevelFovDatas ??= new();
            GuideData ??= new();
            CustomParamMarkData ??= new();
            FinishedBtNodes ??= new();
            ClaimedBigWorldRewardGroups ??= new();

            foreach (BigWorldMainlineStageRecord stage in Stages.Values)
            {
                stage.CompletedAchievementIds ??= new();
                stage.PendingCompletedAchievementIds ??= new();
                stage.CompletedChallengeTaskIds ??= new();
                stage.ClaimedChallengeRewardIndices ??= new();
            }

            foreach (BigWorldMainlineMainRecord main in Mains.Values)
            {
                main.ItemBag ??= new();
                main.ConsumablesSlots ??= new();
            }
        }
    }

    [BsonIgnoreExtraElements]
    public sealed class BigWorldMainlineStageRecord
    {
        [BsonElement("stage_id")]
        public int StageId { get; set; }

        [BsonElement("passed")]
        public bool Passed { get; set; }

        [BsonElement("completed_achievement_ids")]
        public List<int> CompletedAchievementIds { get; set; } = new();

        [BsonElement("pending_completed_achievement_ids")]
        public List<int> PendingCompletedAchievementIds { get; set; } = new();

        [BsonElement("lowest_pass_time")]
        public long LowestPassTime { get; set; }

        [BsonElement("completed_challenge_task_ids")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, List<int>> CompletedChallengeTaskIds { get; set; } = new();

        [BsonElement("first_pass_reward_claimed")]
        public bool FirstPassRewardClaimed { get; set; }

        [BsonElement("claimed_challenge_reward_indices")]
        public List<int> ClaimedChallengeRewardIndices { get; set; } = new();
    }

    [BsonIgnoreExtraElements]
    public sealed class BigWorldMainlineMainRecord
    {
        [BsonElement("id")]
        public int Id { get; set; }

        [BsonElement("is_achievement_get")]
        public bool IsAchievementGet { get; set; }

        [BsonElement("treasure_idx")]
        public int TreasureIdx { get; set; }

        [BsonElement("saved_stage_id")]
        public int SavedStageId { get; set; }

        [BsonElement("saved_level_id")]
        public int SavedLevelId { get; set; }

        [BsonElement("item_bag")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, int> ItemBag { get; set; } = new();

        [BsonElement("consumables_slots")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, int> ConsumablesSlots { get; set; } = new();
    }

    [BsonIgnoreExtraElements]
    public sealed class BigWorldMainlineTempItemRecord
    {
        [BsonElement("id")]
        public int Id { get; set; }

        [BsonElement("count")]
        public int Count { get; set; }

        [BsonElement("base_count")]
        public int BaseCount { get; set; }

        [BsonElement("extra_temp_count")]
        public int ExtraTempCount { get; set; }
    }
}
