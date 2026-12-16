using MessagePack;

namespace AscNet.Common.MsgPack;

[MessagePackObject(true)]
public sealed class NotifyBountyChallengeData
{
    public int ActivityId { get; set; }
}

[MessagePackObject(true)]
public sealed class NotifyBountyChallengeMonsterDifficultyState
{
    public Dictionary<int, BountyChallengeMonsterDifficultyInfo> MonsterDifficultyState { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class BountyChallengeMonsterDifficultyInfo
{
    public List<int> PassedDifficulties { get; set; } = new();
    public int BestTimeCost { get; set; }
}

[MessagePackObject(true)]
public sealed class BountyChallengeSelectDifficultyMonsterRequest
{
    public int MonsterId { get; set; }
    public int Difficulty { get; set; }
}

[MessagePackObject(true)]
public sealed class BountyChallengeSelectDifficultyMonsterResponse
{
    public int Code { get; set; }
}
