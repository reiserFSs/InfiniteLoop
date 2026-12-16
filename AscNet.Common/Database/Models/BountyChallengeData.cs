using MongoDB.Bson.Serialization.Attributes;

namespace AscNet.Common.Database;

public partial class Player
{
    [BsonElement("bounty_challenge")]
    public BountyChallengeData? BountyChallenge { get; set; }
}

[BsonIgnoreExtraElements]
public sealed class BountyChallengeData
{
    public int ActivityId { get; set; }
    public int SelectedMonsterId { get; set; }
    public int SelectedDifficulty { get; set; }
    public Dictionary<string, BountyChallengeMonsterProgress> Monsters { get; set; } = new();
}

[BsonIgnoreExtraElements]
public sealed class BountyChallengeMonsterProgress
{
    public List<int> PassedDifficulties { get; set; } = new();
    public int BestTimeCost { get; set; }
}
