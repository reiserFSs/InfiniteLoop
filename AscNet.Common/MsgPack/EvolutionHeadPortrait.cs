using MessagePack;

namespace AscNet.Common.MsgPack;

[MessagePackObject(true)]
public sealed class EvolutionHeadPortraitData
{
    public List<int> ReceivedCharacterIds { get; set; } = [];
    public List<int> ConsumedEffectCharacterIds { get; set; } = [];
}

[MessagePackObject(true)]
public sealed class NotifyEvolutionHeadPortraitData
{
    public EvolutionHeadPortraitData Data { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class ReceiveEvolutionHeadPortraitRewardRequest
{
    public int HeadPortraitId { get; set; }
}

[MessagePackObject(true)]
public sealed class ReceiveEvolutionHeadPortraitRewardResponse
{
    public int Code { get; set; }
    public List<RewardGoods> RewardGoods { get; set; } = [];
}

[MessagePackObject(true)]
public sealed class ConsumeEvolutionHeadPortraitEffectRequest
{
    public int CharacterId { get; set; }
}

[MessagePackObject(true)]
public sealed class ConsumeEvolutionHeadPortraitEffectResponse
{
    public int Code { get; set; }
}
