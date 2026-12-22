using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Bson.Serialization.Options;
using MongoDB.Driver;

namespace AscNet.Common.Database.Models
{
    [BsonIgnoreExtraElements]
    public sealed class CommanderPeakDataState
    {
        [BsonElement("version_id")]
        public int VersionId { get; set; }

        [BsonElement("peak_level")]
        public int PeakLevel { get; set; }

        [BsonElement("peak_exp")]
        public long PeakExp { get; set; }

        [BsonElement("total_points")]
        public int TotalPoints { get; set; }

        [BsonElement("used_points")]
        public int UsedPoints { get; set; }

        [BsonElement("module_levels")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, int> ModuleLevels { get; set; } = new();
    }

    [BsonIgnoreExtraElements]
    public sealed class CommanderData
    {
        public static IMongoCollection<CommanderData> collection =
            Common.db.GetCollection<CommanderData>("commander_data");

        [BsonId]
        public long PlayerId { get; set; }

        [BsonElement("base_level")]
        public int BaseLevel { get; set; } = 1;

        [BsonElement("base_exp")]
        public long BaseExp { get; set; }

        [BsonElement("unlocked_skills")]
        public List<int> UnlockedSkills { get; set; } = new();

        [BsonElement("cur_version_id")]
        public int CurVersionId { get; set; }

        [BsonElement("peak_data_list")]
        public List<CommanderPeakDataState> PeakDataList { get; set; } = new();

        [BsonElement("supply_by_version")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, int> SupplyByVersion { get; set; } = new();

        public static CommanderData? TryFromPlayerId(long playerId)
        {
            CommanderData? doc = collection.Find(Builders<CommanderData>.Filter.Eq(x => x.PlayerId, playerId)).FirstOrDefault();
            doc?.NormalizeContainers();
            return doc;
        }

        public static CommanderData FromPlayerId(long playerId, Func<CommanderData> createDefault)
        {
            CommanderData? existing = TryFromPlayerId(playerId);
            if (existing is not null)
                return existing;

            CommanderData created = createDefault();
            created.PlayerId = playerId;
            created.NormalizeContainers();

            try
            {
                collection.InsertOne(created);
                return created;
            }
            catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
                CommanderData? raced = TryFromPlayerId(playerId);
                if (raced is not null)
                    return raced;
                throw;
            }
        }

        public void Save()
        {
            if (AscNet.Common.Database.DryRun.Active)
                return;
            NormalizeContainers();
            collection.ReplaceOne(
                Builders<CommanderData>.Filter.Eq(x => x.PlayerId, PlayerId),
                this,
                new ReplaceOptions { IsUpsert = true });
        }

        public static void DeleteForPlayerId(long playerId)
        {
            collection.DeleteOne(Builders<CommanderData>.Filter.Eq(x => x.PlayerId, playerId));
        }

        public void NormalizeContainers()
        {
            if (BaseLevel < 1)
                BaseLevel = 1;
            UnlockedSkills ??= new();
            PeakDataList ??= new();
            SupplyByVersion ??= new();
            foreach (CommanderPeakDataState peak in PeakDataList)
                peak.ModuleLevels ??= new();
        }
    }
}
