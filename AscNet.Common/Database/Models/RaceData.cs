using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Bson.Serialization.Options;
using MongoDB.Driver;

namespace AscNet.Common.Database.Models
{
    [BsonIgnoreExtraElements]
    public sealed class RaceData
    {
        public static IMongoCollection<RaceData> collection =
            Common.db.GetCollection<RaceData>("race_data");

        [BsonId]
        [BsonElement("player_id")]
        public long PlayerId { get; set; }

        [BsonElement("activity_id")]
        public int ActivityId { get; set; }

        [BsonElement("season_index")]
        public long SeasonIndex { get; set; }

        [BsonElement("season_start")]
        public long SeasonStart { get; set; }

        [BsonElement("score")]
        public long Score { get; set; }

        [BsonElement("round_guesses")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, RaceStoredRoundGuess> RoundGuesses { get; set; } = new();

        [BsonElement("global_guesses")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, RaceStoredGuessInfo> GlobalGuesses { get; set; } = new();

        [BsonElement("is_see_global")]
        public bool IsSeeGlobal { get; set; }

        [BsonElement("is_gain_skin_reward")]
        public bool IsGainSkinReward { get; set; }

        [BsonElement("titles")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, RaceStoredTitleInfo> Titles { get; set; } = new();

        [BsonElement("wear_team_title_id")]
        public int WearTeamTitleId { get; set; }

        [BsonElement("guess_title_id")]
        public int GuessTitleId { get; set; }

        [BsonElement("wear_title_ids")]
        public List<int> WearTitleIds { get; set; } = new();

        [BsonElement("updated_at")]
        public long UpdatedAt { get; set; }

        public static RaceData FromPlayerId(long playerId, int defaultActivityId)
        {
            RaceData? existing = collection.Find(Builders<RaceData>.Filter.Eq(x => x.PlayerId, playerId)).FirstOrDefault();
            if (existing is not null)
            {
                Normalize(existing, defaultActivityId);
                return existing;
            }

            RaceData created = new()
            {
                PlayerId = playerId,
                ActivityId = defaultActivityId,
                UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            };

            try
            {
                collection.InsertOne(created);
                return created;
            }
            catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
                RaceData loaded = collection.Find(Builders<RaceData>.Filter.Eq(x => x.PlayerId, playerId)).First();
                Normalize(loaded, defaultActivityId);
                return loaded;
            }
        }

        public static RaceData? Reload(long playerId)
        {
            RaceData? loaded = collection.Find(Builders<RaceData>.Filter.Eq(x => x.PlayerId, playerId)).FirstOrDefault();
            if (loaded is not null)
                Normalize(loaded, loaded.ActivityId);
            return loaded;
        }

        public static List<RaceData> FindAllByActivityAndSeason(int activityId, long seasonIndex)
        {
            FilterDefinition<RaceData> filter = Builders<RaceData>.Filter.And(
                Builders<RaceData>.Filter.Eq(x => x.ActivityId, activityId),
                Builders<RaceData>.Filter.Eq(x => x.SeasonIndex, seasonIndex));
            List<RaceData> rows = collection.Find(filter).ToList();
            foreach (RaceData row in rows)
                Normalize(row, activityId);
            return rows;
        }

        public static List<RaceData> FindAllByActivity(int activityId)
        {
            List<RaceData> rows = collection.Find(Builders<RaceData>.Filter.Eq(x => x.ActivityId, activityId)).ToList();
            foreach (RaceData row in rows)
                Normalize(row, activityId);
            return rows;
        }

        public void Save()
        {
            UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            collection.ReplaceOne(
                Builders<RaceData>.Filter.Eq(x => x.PlayerId, PlayerId),
                this,
                new ReplaceOptions { IsUpsert = true });
        }

        private static void Normalize(RaceData data, int defaultActivityId)
        {
            if (data.ActivityId <= 0)
                data.ActivityId = defaultActivityId;
            data.RoundGuesses ??= new();
            foreach (RaceStoredRoundGuess round in data.RoundGuesses.Values)
                round.Guesses ??= new();
            data.GlobalGuesses ??= new();
            data.Titles ??= new();
            data.WearTitleIds ??= new();
        }
    }

    [BsonIgnoreExtraElements]
    public sealed class RaceStoredRoundGuess
    {
        [BsonElement("is_see")]
        public bool IsSee { get; set; }

        [BsonElement("guesses")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, RaceStoredGuessInfo> Guesses { get; set; } = new();
    }

    [BsonIgnoreExtraElements]
    public sealed class RaceStoredGuessInfo
    {
        [BsonElement("character_id")]
        public int CharacterId { get; set; }

        [BsonElement("option_id")]
        public int OptionId { get; set; }

        [BsonElement("guess_state")]
        public int GuessState { get; set; } = AscNet.Common.MsgPack.RaceGuessState.WaitOpen;

        [BsonElement("is_gain")]
        public bool IsGain { get; set; }

        [BsonElement("task_finish_count")]
        public int TaskFinishCount { get; set; }
    }

    [BsonIgnoreExtraElements]
    public sealed class RaceStoredTitleInfo
    {
        [BsonElement("title_id")]
        public int TitleId { get; set; }

        [BsonElement("level")]
        public int Level { get; set; }
    }
}
