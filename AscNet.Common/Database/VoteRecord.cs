using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace AscNet.Common.Database;

public sealed class VoteRecord
{
    public static IMongoCollection<VoteRecord> collection =
        Common.db.GetCollection<VoteRecord>("vote_records");

    [BsonId]
    public int VoteId { get; set; }

    [BsonElement("group_id")]
    public int GroupId { get; set; }

    [BsonElement("count")]
    public int Count { get; set; }

    public static void IncrementVote(int groupId, int voteId)
    {
        FilterDefinition<VoteRecord> filter = Builders<VoteRecord>.Filter.Eq(record => record.VoteId, voteId);
        UpdateDefinition<VoteRecord> update = Builders<VoteRecord>.Update
            .Inc(record => record.Count, 1)
            .SetOnInsert(record => record.GroupId, groupId);
        collection.UpdateOne(filter, update, new UpdateOptions { IsUpsert = true });
    }

    public static Dictionary<int, int> LoadTallies()
    {
        Dictionary<int, int> tallies = new();
        foreach (VoteRecord record in collection.Find(Builders<VoteRecord>.Filter.Empty).ToEnumerable())
            tallies[record.VoteId] = record.Count;
        return tallies;
    }
}
