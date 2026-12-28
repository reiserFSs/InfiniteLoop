using MessagePack;

namespace AscNet.Common.MsgPack;

// Shared DlcRoom & Relink single-fight wire DTOs verified against en-7.0/lua/matrix/xmodule/xdlcroom/*.

[MessagePackObject(true)]
public sealed class DlcRoomCharacterBrief
{
    public int Id { get; set; }
    public int StyleType { get; set; }
    public long Exp { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRoomWorldNpcData
{
    public int Id { get; set; }
    public int Level { get; set; } = 1;
    public DlcRoomCharacterBrief Character { get; set; } = new();
    public Dictionary<int, int> MagicId2Level { get; set; } = new();
    public Dictionary<int, DlcRelinkEquipData> RelinkEquips { get; set; } = new();
    public int RelinkEquLevel { get; set; }
    public int RelinkTalentScore { get; set; }
    public DlcRelinkTalentTreeData? TalentTreeData { get; set; }
    public int FinalRankingId { get; set; }
    public int FinalRankingScore { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRoomPlayerData
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int State { get; set; }
    public int ShowState { get; set; } = 1;
    public bool Leader { get; set; }
    public int Level { get; set; } = 1;
    public int HeadPortraitId { get; set; }
    public int HeadFrameId { get; set; }
    public long OriginalLeaderId { get; set; }
    public DlcRoomWorldNpcData WorldNpcData { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class DlcRoomData
{
    public string Id { get; set; } = string.Empty;
    public string NodeId { get; set; } = string.Empty;
    public int WorldId { get; set; }
    public int LevelId { get; set; }
    public bool IsOnline { get; set; } = true;
    public bool AutoMatch { get; set; } = true;
    public int State { get; set; }
    public int AbilityLimit { get; set; }
    public int SubMode { get; set; }
    public List<int> PreferredLevelIds { get; set; } = new();
    public bool FinalRankingExactMatch { get; set; }
    public bool NeedMatchTeammate { get; set; } = true;
    public List<DlcRoomPlayerData> PlayerDataList { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class DlcRoomRecruitInfo
{
    public string NodeId { get; set; } = string.Empty;
    public string RoomId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public int World { get; set; }
    public int Level { get; set; }
    public int CurNum { get; set; }
    public int MaxNum { get; set; }
    public int AbilityLimit { get; set; }
    public int Version { get; set; }
    public int SubMode { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkWorldFinalRankingData
{
    public int ChallengeRankId { get; set; }
    public List<DlcRelinkFinalRankingNode> NodeOrder { get; set; } = new();
}

// ---- Relink single-fight enter/settle wire DTOs ----

[MessagePackObject(true)]
public sealed class DlcRelinkWorldPlayerData
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public bool IsLeader { get; set; }
    public int HeadPortraitId { get; set; }
    public int HeadFrameId { get; set; }
    public long OriginalLeaderId { get; set; }
    public List<DlcRoomWorldNpcData> NpcList { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class DlcRelinkWorldData
{
    public bool Online { get; set; }
    public string RoomId { get; set; } = string.Empty;
    public int WorldId { get; set; }
    public int LevelId { get; set; }
    public int MissionId { get; set; }
    public int ReviveId { get; set; }
    public bool IsTeaching { get; set; }
    public bool IsLocalDebug { get; set; }
    public int WorldType { get; set; }
    public int ServerControllerSeed { get; set; }
    public bool IsSingleOnline { get; set; }
    public List<DlcRelinkWorldPlayerData> Players { get; set; } = new();
    public DlcRelinkWorldFinalRankingData? FinalRankingData { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkSingleEnterFightResponse
{
    public int Code { get; set; }
    public DlcRelinkWorldData? WorldData { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkFightCustomData
{
    public Dictionary<int, long> Dict { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class DlcRelinkFightResultPlayerRelinkData
{
    public int FinalRankingFailLevelId { get; set; }
    public int EquLevel { get; set; }
    public int Score { get; set; }
    public int CharacterId { get; set; }
    public int StyleType { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkFightResultPlayerData
{
    public long PlayerId { get; set; }
    public bool IsWin { get; set; }
    public bool IsSettled { get; set; }
    public int SettleTime { get; set; }
    public DlcRelinkFightResultPlayerRelinkData RelinkResultData { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class DlcRelinkFightResultData
{
    public DlcRelinkWorldData WorldData { get; set; } = new();
    public bool IsPlayerWin { get; set; }
    public int SettleState { get; set; }
    public int FinishTime { get; set; }
    public string FightUid { get; set; } = string.Empty;
    public Dictionary<long, DlcRelinkFightResultPlayerData> PlayerData { get; set; } = new();
    public Dictionary<long, DlcRelinkFightCustomData> CustomData { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class DlcRelinkFightSettleData
{
    public DlcRelinkFightResultData ResultData { get; set; } = new();
    public DlcRelinkSettleResult RelinkSettleResult { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class DlcRelinkSingleFightSettleResponse
{
    public int Code { get; set; }
    public DlcRelinkFightSettleData? DlcFightSettleData { get; set; }
}

// ---- Shared DlcRoom Requests & Responses ----

[MessagePackObject(true)]
public sealed class DlcCreateRoomRequest
{
    public int WorldInfoId { get; set; }
    public int LevelId { get; set; }
    public int BornPointId { get; set; }
    public bool IsOnline { get; set; }
    public bool AutoMatch { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcCreateRoomResponse
{
    public int Code { get; set; }
    public DlcRoomData? RoomData { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcQuitRoomRequest
{
}

[MessagePackObject(true)]
public sealed class DlcQuitRoomResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcMatchRoomRequest
{
    public int WorldInfoId { get; set; }
    public int LevelId { get; set; }
    public bool NeedMatchCountCheck { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcMatchRoomResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcCancelMatchRequest
{
}

[MessagePackObject(true)]
public sealed class DlcCancelMatchResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcReadyRequest
{
}

[MessagePackObject(true)]
public sealed class DlcReadyResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcCancelReadyRequest
{
}

[MessagePackObject(true)]
public sealed class DlcCancelReadyResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcSetShowStateRequest
{
    public int ShowState { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcSetShowStateResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcSetAutoMatchRequest
{
    public bool AutoMatch { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcSetAutoMatchResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcSetAbilityLimitRequest
{
    public int AbilityLimit { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcSetAbilityLimitResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcBeginSelectRequest
{
    public int SelectType { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcBeginSelectResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcEndSelectRequest
{
    public int EndSelectType { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcEndSelectResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcSelectRequest
{
    public int CharacterId { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcSelectResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcChangeLeaderRequest
{
    public long PlayerId { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcChangeLeaderResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcKickOutRequest
{
    public long PlayerId { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcKickOutResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcEnterTargetRoomRequest
{
    public string? RoomId { get; set; }
    public string? NodeId { get; set; }
    public bool IsRejoin { get; set; }
    public int WorldId { get; set; }
    public int LevelId { get; set; }
    public bool IsInvite { get; set; }
    public int RecruitVersion { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcEnterTargetRoomResponse
{
    public int Code { get; set; }
    public DlcRoomData? RoomData { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcEnterWorldRequest
{
}

[MessagePackObject(true)]
public sealed class DlcEnterWorldResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class SwitchWorldIdRequest
{
    public int Id { get; set; }
    public int LevelId { get; set; }
}

[MessagePackObject(true)]
public sealed class SwitchWorldIdResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcPreCheckReconnectRequest
{
    public int WorldType { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcPreCheckReconnectResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcAddLikeRequest
{
    public long PlayerId { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcUpdateLoadProcessRequest
{
    public int Process { get; set; }
}

// ---- Shared DlcRoom Server Pushes ----

[MessagePackObject(true)]
public sealed class DlcRoomDataNotify
{
    public DlcRoomData RoomData { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class DlcRoomInfoChangeNotify
{
    public int WorldId { get; set; }
    public int LevelId { get; set; }
    public bool AutoMatch { get; set; }
    public int AbilityLimit { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRoomStateNotify
{
    public int State { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcPlayerSyncInfoNotify
{
    public List<DlcRoomPlayerData> PlayerInfoList { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class DlcPlayerEnterNotify
{
    public DlcRoomPlayerData PlayerData { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class DlcPlayerLeaveNotify
{
    public List<long> Players { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class DlcKickOutNotify
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcMatchNotify
{
    public int Code { get; set; }
    public DlcRoomData? RoomData { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRoomRemoveNotify
{
}

[MessagePackObject(true)]
public sealed class DlcRoomTipsNotify
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcAddLikeNotify
{
    public long FromPlayerId { get; set; }
    public long ToPlayerId { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRefreshLoadProcessNotify
{
    public long PlayerId { get; set; }
    public int Process { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRebuildRoomAfterFight
{
    public DlcRoomData RoomData { get; set; } = new();
}
