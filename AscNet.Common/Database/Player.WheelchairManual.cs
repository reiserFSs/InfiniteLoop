using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Bson.Serialization.Options;

namespace AscNet.Common.Database;

[BsonIgnoreExtraElements]
public sealed class WheelchairManualState
{
    public bool IsSeniorManualUnlock { get; set; }
    public List<int> UnlockSeniorManualIds { get; set; } = [];
    public List<int> ClaimedRewardIds { get; set; } = [];
    [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
    public Dictionary<int, List<int>> ClaimedPlanAdditionRewardIds { get; set; } = new();
    public List<int> ReissueExtRewardPlanIds { get; set; } = [];
    [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
    public Dictionary<int, List<int>> ClaimedManualAdditionRewardIds { get; set; } = new();
    public HashSet<int> AcknowledgedBluePoints { get; set; } = [];
    public HashSet<long> AcknowledgedRedPoints { get; set; } = [];
}

public partial class Player
{
    [BsonElement("wheelchair_manual_states")]
    [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
    public Dictionary<int, WheelchairManualState> WheelchairManualStates { get; set; } = new();
}
