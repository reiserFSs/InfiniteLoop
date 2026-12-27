using MessagePack;

namespace AscNet.Common.MsgPack.DlcFight;

// 7.0 Relink online fight-socket & main-socket wire DTOs verified against en-7.0 GameAssembly.dll / dump.cs / Lua.

[MessagePackObject(true)]
public sealed class NewJoinWorldNotify
{
    public string IpAddress { get; set; } = string.Empty;
    public int Port { get; set; }
    public long WorldNo { get; set; }
    public string Token { get; set; } = string.Empty;
    public long ReJoinWorldExpireTime { get; set; }
    public int Result { get; set; }
    public int WorldId { get; set; }
}

[MessagePackObject(true)]
public sealed class XDlcJoinWorldData
{
    public byte[] FightSerializeData { get; set; } = [];
    public byte[] LevelSerializeData { get; set; } = [];
}

[MessagePackObject(true)]
public sealed class FightFinishNotify
{
    public int PlayerId { get; set; }
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class XDlcRelinkReward
{
    public int Id { get; set; }
    public int Type { get; set; }
    public int Count { get; set; }
}

[MessagePackObject(true)]
public sealed class RelinkFightDropNotify
{
    public int PlayerId { get; set; }
    public List<XDlcRelinkReward> Rewards { get; set; } = new();
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcFightWorldPlayerData
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public bool Master { get; set; }
    public bool IsLeader { get; set; }
    public int CurNpcPos { get; set; }
    public int HeadPortraitId { get; set; }
    public int HeadFrameId { get; set; }
    public long OriginalLeaderId { get; set; }
    public List<DlcRoomWorldNpcData> NpcList { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class DlcFightWorldData
{
    public bool Online { get; set; } = true;
    public string RoomId { get; set; } = string.Empty;
    public int WorldId { get; set; }
    public int LevelId { get; set; }
    public int MissionId { get; set; }
    public int ReviveId { get; set; }
    public bool IsTeaching { get; set; }
    public bool IsLocalDebug { get; set; }
    public int WorldType { get; set; }
    public int ServerControllerSeed { get; set; }
    public Dictionary<int, int> PlayerSeeds { get; set; } = new();
    public bool OpenRpcMerge { get; set; }
    public bool IsSingleOnline { get; set; }
    public List<DlcFightWorldPlayerData> Players { get; set; } = new();
    public DlcRelinkWorldFinalRankingData? FinalRankingData { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcFightResultPlayerData
{
    public int PlayerId { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcFightRepResultData
{
    public DlcFightWorldData WorldData { get; set; } = new();
    public Dictionary<int, DlcFightResultPlayerData> PlayerData { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class DlcBossSettleData
{
    public DlcRelinkFightResultData ResultData { get; set; } = new();
    public DlcRelinkSettleResult RelinkSettleResult { get; set; } = new();
    public List<RewardGoods> RewardGoodsList { get; set; } = new();
    public int AssistPoint { get; set; }
    public long AssistPlayerId { get; set; }
}

/// <summary>
/// Main-socket Relink settlement push (7.0 xdlcworldagency.lua:16 XRpc.DlcBossSettleResponse).
/// </summary>
[MessagePackObject(true)]
public sealed class DlcBossSettleResponse
{
    public DlcBossSettleData SettleData { get; set; } = new();
}
