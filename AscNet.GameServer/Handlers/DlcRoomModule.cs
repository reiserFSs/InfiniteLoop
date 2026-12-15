using System.Collections.Concurrent;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;

namespace AscNet.GameServer.Handlers;

/// <summary>
/// Shared DLC room runtime registry and handlers (XDlcRoomAgency wire contract).
/// AscNet policy (missing-retail): local in-memory room management for single-player and local co-op rooms,
/// including Relink 7.0 SubMode, PreferredLevelIds, NeedMatchTeammate, FinalRankingExactMatch, and Vote/Prep flow.
/// </summary>
public static class DlcRoomModule
{
    public const int RoomStateNormal = 0;
    public const int RoomStateMatch = 1;
    public const int RoomStateFight = 2;
    public const int RoomStateSettle = 3;
    public const int RoomStateClose = 4;
    public const int RoomStateMatchSucceed = 5;
    public const int RoomStateRelinkFinalRankingVoting = 6;
    public const int RoomStateRelinkFinalRankingPrepare = 7;

    public const int PlayerStateNormal = 0;
    public const int PlayerStateReady = 1;
    public const int PlayerStateSelect = 2;
    public const int PlayerStateFight = 4;

    public const int PlayerShowStateNormal = 1;
    public const int PlayerShowStatePreparing = 2;
    public const int PlayerShowStateInGame = 3;

    public const int RelinkMaxRoomPlayers = 3;
    public const string DefaultNodeId = "ascnet-dlc-1";

    private static long _nextRoomSeq = 1;
    private static readonly object RoomLock = new();
    private static readonly ConcurrentDictionary<string, DlcRoomInstance> Rooms = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<long, string> PlayerRoomIndex = new();

    internal sealed class DlcRoomMember
    {
        public Session? Session { get; set; }
        public long PlayerId { get; set; }
        public string CachedName { get; set; } = string.Empty;
        public int CachedLevel { get; set; } = 1;
        public int CachedHeadPortraitId { get; set; }
        public int CachedHeadFrameId { get; set; }
        public int State { get; set; } = PlayerStateNormal;
        public int ShowState { get; set; } = PlayerShowStateNormal;
        public int CharacterId { get; set; }
    }

    internal sealed class DlcRoomPendingRecruit
    {
        public string Title { get; set; } = string.Empty;
        public List<int> ChannelList { get; set; } = new();
        public int AbilityLimit { get; set; }
        public int SubMode { get; set; }
        public int PreferredLevelId { get; set; }
    }

    internal sealed class DlcRoomInstance
    {
        public string RoomId { get; set; } = string.Empty;
        public string NodeId { get; set; } = DefaultNodeId;
        public int WorldId { get; set; }
        public int LevelId { get; set; }
        public bool IsOnline { get; set; } = true;
        public bool AutoMatch { get; set; } = true;
        public int State { get; set; } = RoomStateNormal;
        public int AbilityLimit { get; set; }
        public long LeaderId { get; set; }
        public long OriginalLeaderId { get; set; }
        public int RecruitVersion { get; set; } = 1;

        // Relink-specific room state
        public int SubMode { get; set; } = DlcRelinkModule.RoomSubModeCasual;
        public List<int> PreferredLevelIds { get; set; } = new();
        public bool FinalRankingExactMatch { get; set; }
        public bool NeedMatchTeammate { get; set; } = true;

        // Relink Prep / Vote runtime state (not persisted)
        public int PrepStage { get; set; } = DlcRelinkModule.PrepStageNone;
        public long PrepStartTime { get; set; }
        public long LockTime { get; set; }
        public long PrepEndTime { get; set; }
        public long VoteStartTime { get; set; }
        public int ChallengeRankId { get; set; }
        public List<DlcRelinkFinalRankingNode> FinalRankingNodes { get; set; } = new();
        public HashSet<long> VotedPlayerIds { get; set; } = new();
        public Dictionary<long, List<DlcRelinkFinalRankingVoteItem>> VotesByPlayer { get; set; } = new();
        public HashSet<long> ConfirmedPlayerIds { get; set; } = new();

        public DlcRoomPendingRecruit? PendingRecruit { get; set; }
        public List<DlcRoomMember> Members { get; set; } = new();
    }

    /// <summary>Clears all in-memory rooms (intended for test isolation).</summary>
    public static void ResetAllRoomsForTests()
    {
        lock (RoomLock)
        {
            Rooms.Clear();
            PlayerRoomIndex.Clear();
            _nextRoomSeq = 1;
        }
    }

    /// <summary>
    /// Integrator hook for Session disconnect/abort cleanup.
    /// Removes the disconnected player from any active DLC room without touching disposed session state,
    /// transfers leadership (updating OriginalLeaderId) or dissolves vote/prep rooms, and dispatches
    /// notifications strictly outside RoomLock.
    /// </summary>
    public static void OnSessionDisconnect(long playerId)
    {
        if (playerId <= 0)
            return;

        var deferredPushes = new List<Action>();
        lock (RoomLock)
        {
            RemovePlayerFromCurrentRoomLocked(playerId, notifySelfKickCode: 0, deferredPushes);
        }
        FlushPushes(deferredPushes);
    }

    internal static DlcRoomInstance? GetRoomForPlayer(long playerId)
    {
        lock (RoomLock)
        {
            return PlayerRoomIndex.TryGetValue(playerId, out string? roomId) && Rooms.TryGetValue(roomId, out var room)
                ? room
                : null;
        }
    }

    internal static bool IsPlayerRoomLeader(long playerId)
    {
        lock (RoomLock)
        {
            var room = GetRoomForPlayerUnsafe(playerId);
            return room is not null && room.LeaderId == playerId;
        }
    }

    internal static bool IsPlayerMatching(long playerId)
    {
        lock (RoomLock)
        {
            return GetRoomForPlayerUnsafe(playerId)?.State == RoomStateMatch;
        }
    }

    internal static bool IsPlayerReady(long playerId)
    {
        lock (RoomLock)
        {
            var room = GetRoomForPlayerUnsafe(playerId);
            if (room is null)
                return false;
            var m = room.Members.FirstOrDefault(x => x.PlayerId == playerId);
            return m is not null && room.LeaderId != playerId && m.State == PlayerStateReady;
        }
    }

    internal static bool IsPlayerPrepLocked(long playerId, long nowUnix)
    {
        lock (RoomLock)
        {
            var room = GetRoomForPlayerUnsafe(playerId);
            if (room is null)
                return false;
            if (room.PrepStage == DlcRelinkModule.PrepStageLock)
                return true;
            return room.PrepStage == DlcRelinkModule.PrepStagePrep && room.LockTime > 0 && nowUnix >= room.LockTime;
        }
    }

    private static DlcRoomInstance? GetRoomForPlayerUnsafe(long playerId) =>
        PlayerRoomIndex.TryGetValue(playerId, out string? roomId) && Rooms.TryGetValue(roomId, out var room) ? room : null;

    internal static void EnqueueRoomBroadcastLocked<T>(DlcRoomInstance room, T payload, List<Action> deferredPushes) where T : new()
    {
        foreach (var member in room.Members)
        {
            var s = member.Session;
            if (s is not null)
                deferredPushes.Add(() => SafeSendPush(s, payload));
        }
    }

    internal static void FlushPushes(List<Action> deferredPushes)
    {
        foreach (var push in deferredPushes)
            push();
    }

    private static void SafeSendPush<T>(Session? session, T payload) where T : new()
    {
        if (session is null || session.player is null)
            return;
        try
        {
            session.SendPush(payload);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (NullReferenceException)
        {
        }
    }

    private static void RefreshMemberSnapshot(DlcRoomMember member, Session? session)
    {
        member.Session = session;
        var player = session?.player;
        if (player?.PlayerData is null)
            return;
        member.CachedName = player.PlayerData.Name ?? string.Empty;
        member.CachedLevel = (int)player.PlayerData.Level;
        member.CachedHeadPortraitId = (int)player.PlayerData.CurrHeadPortraitId;
        member.CachedHeadFrameId = (int)player.PlayerData.CurrHeadFrameId;
    }

    internal static (DlcRoomInstance Room, DlcRoomData RoomDto, List<Action> DeferredPushes) CreateRoomInternal(
        Session session,
        int worldId,
        int levelId,
        bool isOnline,
        bool autoMatch,
        int subMode,
        List<int>? preferredLevelIds,
        bool needMatchTeammate)
    {
        long playerId = session.player.PlayerData.Id;
        var relinkState = DlcRelinkModule.EnsureState(session.player, DlcRelinkModule.Clock(), out bool mutated);
        if (mutated)
            session.player.Save();

        var deferredPushes = new List<Action>();
        lock (RoomLock)
        {
            RemovePlayerFromCurrentRoomLocked(playerId, notifySelfKickCode: 0, deferredPushes);

            string roomId = $"relink-{_nextRoomSeq++}";
            var prefList = preferredLevelIds is not null ? new List<int>(preferredLevelIds) : new List<int>();
            if (prefList.Count == 0 && levelId > 0 && subMode == DlcRelinkModule.RoomSubModeCasual)
                prefList.Add(levelId);

            int resolvedLevelId = levelId > 0 ? levelId : (prefList.Count > 0 ? prefList[0] : 0);

            var room = new DlcRoomInstance
            {
                RoomId = roomId,
                NodeId = DefaultNodeId,
                WorldId = worldId,
                LevelId = resolvedLevelId,
                IsOnline = isOnline,
                AutoMatch = autoMatch,
                State = RoomStateNormal,
                LeaderId = playerId,
                OriginalLeaderId = playerId,
                SubMode = subMode,
                PreferredLevelIds = prefList,
                NeedMatchTeammate = needMatchTeammate,
                FinalRankingExactMatch = false
            };
            var member = new DlcRoomMember
            {
                PlayerId = playerId,
                State = PlayerStateNormal,
                ShowState = PlayerShowStateNormal,
                CharacterId = relinkState.FightCharacterId
            };
            RefreshMemberSnapshot(member, session);
            room.Members.Add(member);

            Rooms[roomId] = room;
            PlayerRoomIndex[playerId] = roomId;
            return (room, BuildRoomDataDtoLocked(room), deferredPushes);
        }
    }

    internal static DlcRoomData BuildRoomDataDtoLocked(DlcRoomInstance room)
    {
        var dto = new DlcRoomData
        {
            Id = room.RoomId,
            NodeId = room.NodeId,
            WorldId = room.WorldId,
            LevelId = room.LevelId,
            IsOnline = room.IsOnline,
            AutoMatch = room.AutoMatch,
            State = room.State,
            AbilityLimit = room.AbilityLimit,
            SubMode = room.SubMode,
            PreferredLevelIds = new List<int>(room.PreferredLevelIds),
            FinalRankingExactMatch = room.FinalRankingExactMatch,
            NeedMatchTeammate = room.NeedMatchTeammate
        };

        foreach (var member in room.Members)
            dto.PlayerDataList.Add(BuildRoomPlayerDtoLocked(room, member));

        return dto;
    }

    internal static DlcRoomPlayerData BuildRoomPlayerDtoLocked(DlcRoomInstance room, DlcRoomMember member)
    {
        var player = member.Session?.player;
        if (player?.PlayerData is not null)
        {
            RefreshMemberSnapshot(member, member.Session);
            var state = DlcRelinkModule.EnsureState(player, DlcRelinkModule.Clock(), out _);
            return new DlcRoomPlayerData
            {
                Id = player.PlayerData.Id,
                Name = player.PlayerData.Name ?? string.Empty,
                State = member.State,
                ShowState = member.ShowState,
                Leader = room.LeaderId == member.PlayerId,
                Level = (int)player.PlayerData.Level,
                HeadPortraitId = (int)player.PlayerData.CurrHeadPortraitId,
                HeadFrameId = (int)player.PlayerData.CurrHeadFrameId,
                OriginalLeaderId = room.OriginalLeaderId,
                WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(player, state, member.CharacterId > 0 ? member.CharacterId : null)
            };
        }

        // Safe fallback if a peer session was disposed before disconnect cleanup ran.
        return new DlcRoomPlayerData
        {
            Id = member.PlayerId,
            Name = member.CachedName,
            State = member.State,
            ShowState = member.ShowState,
            Leader = room.LeaderId == member.PlayerId,
            Level = member.CachedLevel,
            HeadPortraitId = member.CachedHeadPortraitId,
            HeadFrameId = member.CachedHeadFrameId,
            OriginalLeaderId = room.OriginalLeaderId,
            WorldNpcData = new DlcRoomWorldNpcData()
        };
    }

    internal static void BroadcastToRoom<T>(DlcRoomInstance room, T payload) where T : new()
    {
        List<Session?> sessions;
        lock (RoomLock)
            sessions = room.Members.Select(m => m.Session).ToList();

        foreach (var s in sessions)
            SafeSendPush(s, payload);
    }

    internal static void BroadcastPlayerSync(Session session, PlayerDlcRelinkState state)
    {
        var deferredPushes = new List<Action>();
        lock (RoomLock)
        {
            var room = GetRoomForPlayerUnsafe(session.player.PlayerData.Id);
            if (room is null)
                return;
            var member = room.Members.FirstOrDefault(m => m.PlayerId == session.player.PlayerData.Id);
            if (member is null)
                return;
            RefreshMemberSnapshot(member, session);
            member.CharacterId = state.FightCharacterId;
            var updatedDto = BuildRoomPlayerDtoLocked(room, member);
            EnqueueRoomBroadcastLocked(room, new DlcPlayerSyncInfoNotify
            {
                PlayerInfoList = new List<DlcRoomPlayerData> { updatedDto }
            }, deferredPushes);
        }

        FlushPushes(deferredPushes);
    }

    internal static bool TryMutateRoom(long playerId, Func<DlcRoomInstance, int> mutator, out int errorCode)
    {
        lock (RoomLock)
        {
            var room = GetRoomForPlayerUnsafe(playerId);
            if (room is null)
            {
                errorCode = DlcRelinkModule.CodeRelinkPlayerNotInTheRoom;
                return false;
            }
            errorCode = mutator(room);
            return errorCode == DlcRelinkModule.CodeSuccess;
        }
    }

    internal static bool TryMutateRoomAndCollectPushes(
        long playerId,
        Func<DlcRoomInstance, List<Action>, int> mutator,
        out int errorCode,
        out List<Action> deferredPushes)
    {
        deferredPushes = new List<Action>();
        lock (RoomLock)
        {
            var room = GetRoomForPlayerUnsafe(playerId);
            if (room is null)
            {
                errorCode = DlcRelinkModule.CodeRelinkPlayerNotInTheRoom;
                return false;
            }
            errorCode = mutator(room, deferredPushes);
            return errorCode == DlcRelinkModule.CodeSuccess;
        }
    }

    internal static void ClearPrepState(DlcRoomInstance room)
    {
        room.PrepStage = DlcRelinkModule.PrepStageNone;
        room.PrepStartTime = 0;
        room.LockTime = 0;
        room.PrepEndTime = 0;
        room.VoteStartTime = 0;
        room.ChallengeRankId = 0;
        room.FinalRankingNodes.Clear();
        room.VotedPlayerIds.Clear();
        room.VotesByPlayer.Clear();
        room.ConfirmedPlayerIds.Clear();
    }

    private static void RemovePlayerFromCurrentRoomLocked(long playerId, int notifySelfKickCode, List<Action> deferredPushes)
    {
        if (!PlayerRoomIndex.TryRemove(playerId, out string? roomId))
            return;
        if (!Rooms.TryGetValue(roomId, out var room))
            return;

        var removedMember = room.Members.FirstOrDefault(m => m.PlayerId == playerId);
        room.Members.RemoveAll(m => m.PlayerId == playerId);

        if (notifySelfKickCode > 0 && removedMember?.Session is not null)
        {
            var kickedSession = removedMember.Session;
            deferredPushes.Add(() => SafeSendPush(kickedSession, new DlcKickOutNotify { Code = notifySelfKickCode }));
        }

        if (room.Members.Count == 0)
        {
            Rooms.TryRemove(roomId, out _);
            return;
        }

        // If a player left during vote/prep, dissolve room for remaining members.
        if (room.PrepStage != DlcRelinkModule.PrepStageNone)
        {
            int dissolveCode = room.SubMode == DlcRelinkModule.RoomSubModeRank
                ? DlcRelinkModule.CodeFinalRankingRoomDissolvedByLeave
                : DlcRelinkModule.CodeRelinkPrepareRoomDissolvedByLeave;
            var remaining = new List<DlcRoomMember>(room.Members);
            room.Members.Clear();
            Rooms.TryRemove(roomId, out _);
            foreach (var m in remaining)
            {
                PlayerRoomIndex.TryRemove(m.PlayerId, out _);
                var s = m.Session;
                if (s is not null)
                    deferredPushes.Add(() => SafeSendPush(s, new DlcKickOutNotify { Code = dissolveCode }));
            }
            return;
        }

        if (room.LeaderId == playerId)
        {
            room.LeaderId = room.Members[0].PlayerId;
            // Client XDlcPlayerData:IsLeader() checks OriginalLeaderId == PlayerId whenever non-zero.
            room.OriginalLeaderId = room.LeaderId;
            room.Members[0].State = PlayerStateNormal;
        }

        var leavePush = new DlcPlayerLeaveNotify { Players = new List<long> { playerId } };
        var leaderSync = new DlcPlayerSyncInfoNotify
        {
            PlayerInfoList = room.Members.Select(m => BuildRoomPlayerDtoLocked(room, m)).ToList()
        };
        EnqueueRoomBroadcastLocked(room, leavePush, deferredPushes);
        EnqueueRoomBroadcastLocked(room, leaderSync, deferredPushes);
    }

    // ---- Shared DlcRoom Packet Handlers ----

    [RequestPacketHandler("DlcCreateRoomRequest")]
    public static void HandleCreateRoom(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcCreateRoomRequest>();
        int worldId = req.WorldInfoId > 0 ? req.WorldInfoId : DlcRelinkModule.ActiveActivity.WorldId;
        int subMode = DlcRelinkModule.RoomSubModeCasual;
        var preferred = new List<int>();
        if (req.LevelId > 0)
            preferred.Add(req.LevelId);

        var (_, roomDto, deferredPushes) = CreateRoomInternal(session, worldId, req.LevelId, req.IsOnline, req.AutoMatch, subMode, preferred, needMatchTeammate: true);
        FlushPushes(deferredPushes);

        session.SendResponse(new DlcCreateRoomResponse
        {
            Code = DlcRelinkModule.CodeSuccess,
            RoomData = roomDto
        }, packet.Id);
    }

    [RequestPacketHandler("DlcQuitRoomRequest")]
    public static void HandleQuitRoom(Session session, Packet.Request packet)
    {
        long playerId = session.player.PlayerData.Id;
        var deferredPushes = new List<Action>();
        lock (RoomLock)
            RemovePlayerFromCurrentRoomLocked(playerId, notifySelfKickCode: 0, deferredPushes);

        FlushPushes(deferredPushes);
        session.SendResponse(new DlcQuitRoomResponse { Code = DlcRelinkModule.CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcMatchRoomRequest")]
    public static void HandleMatchRoom(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcMatchRoomRequest>();
        long playerId = session.player.PlayerData.Id;
        var relinkState = DlcRelinkModule.EnsureState(session.player, DlcRelinkModule.Clock(), out _);

        int errorCode = DlcRelinkModule.CodeSuccess;
        var deferredPushes = new List<Action>();

        lock (RoomLock)
        {
            var room = GetRoomForPlayerUnsafe(playerId);
            if (room is null)
            {
                errorCode = DlcRelinkModule.CodeMatchPlayerNotInRoom;
            }
            else if (room.LeaderId != playerId)
            {
                errorCode = DlcRelinkModule.CodeMatchPlayerNotLeader;
            }
            else if (room.State == RoomStateMatch)
            {
                errorCode = DlcRelinkModule.CodeMatchPlayerIsMatching;
            }
            else if (room.State != RoomStateNormal || room.PrepStage != DlcRelinkModule.PrepStageNone)
            {
                errorCode = DlcRelinkModule.CodeMatchRoomSucceedNotDoIt;
            }
            else if (room.Members.Any(m => m.PlayerId != room.LeaderId && m.State != PlayerStateReady))
            {
                errorCode = DlcRelinkModule.CodeMatchRoomEnterWorldNotReady;
            }
            else if (room.SubMode == DlcRelinkModule.RoomSubModeRank
                     && !DlcRelinkModule.IsFinalRankingOpen(session, relinkState, out int rankErr))
            {
                errorCode = rankErr;
            }
            else
            {
                if (req.LevelId > 0 && room.SubMode == DlcRelinkModule.RoomSubModeCasual)
                {
                    if (!DlcRelinkModule.ValidateSubModeAndLevels(session, relinkState, room.SubMode, new List<int> { req.LevelId }, out var validLevels, out int lvErr))
                    {
                        errorCode = lvErr;
                    }
                    else
                    {
                        room.LevelId = validLevels[0];
                        if (room.PreferredLevelIds.Count == 0)
                            room.PreferredLevelIds.Add(validLevels[0]);
                    }
                }

                if (errorCode == DlcRelinkModule.CodeSuccess)
                {
                    room.State = RoomStateMatch;
                    EnqueueRoomBroadcastLocked(room, new DlcRoomStateNotify { State = RoomStateMatch }, deferredPushes);

                    // AscNet policy (missing-retail): immediately transition local Relink room from Match into Vote/Prep stage.
                    if (DlcRelinkModule.OwnsDlcWorld(room.WorldId))
                        DlcRelinkModule.StartPrepAfterMatchLocked(session, room, deferredPushes);
                }
            }
        }

        if (errorCode != DlcRelinkModule.CodeSuccess)
        {
            session.SendResponse(new DlcMatchRoomResponse { Code = errorCode }, packet.Id);
            return;
        }

        FlushPushes(deferredPushes);
        session.SendResponse(new DlcMatchRoomResponse { Code = DlcRelinkModule.CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcCancelMatchRequest")]
    public static void HandleCancelMatch(Session session, Packet.Request packet)
    {
        long playerId = session.player.PlayerData.Id;
        int errorCode = DlcRelinkModule.CodeSuccess;
        var deferredPushes = new List<Action>();

        lock (RoomLock)
        {
            var room = GetRoomForPlayerUnsafe(playerId);
            if (room is null)
            {
                errorCode = DlcRelinkModule.CodeMatchPlayerNotInRoom;
            }
            else if (room.State != RoomStateMatch)
            {
                errorCode = DlcRelinkModule.CodeMatchPlayerNotInMatchPool;
            }
            else
            {
                room.State = RoomStateNormal;
                ClearPrepState(room);
                EnqueueRoomBroadcastLocked(room, new DlcRoomStateNotify { State = RoomStateNormal }, deferredPushes);
            }
        }

        if (errorCode != DlcRelinkModule.CodeSuccess)
        {
            session.SendResponse(new DlcCancelMatchResponse { Code = errorCode }, packet.Id);
            return;
        }

        FlushPushes(deferredPushes);
        session.SendResponse(new DlcCancelMatchResponse { Code = DlcRelinkModule.CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcReadyRequest")]
    public static void HandleReady(Session session, Packet.Request packet)
    {
        long playerId = session.player.PlayerData.Id;
        int errorCode = DlcRelinkModule.CodeSuccess;
        var deferredPushes = new List<Action>();

        lock (RoomLock)
        {
            var room = GetRoomForPlayerUnsafe(playerId);
            var member = room?.Members.FirstOrDefault(m => m.PlayerId == playerId);
            if (room is null || member is null)
            {
                errorCode = DlcRelinkModule.CodeMatchPlayerNotInRoom;
            }
            else if (room.LeaderId == playerId)
            {
                errorCode = DlcRelinkModule.CodeMatchPlayerStateError;
            }
            else if (room.State != RoomStateNormal || room.PrepStage != DlcRelinkModule.PrepStageNone)
            {
                errorCode = DlcRelinkModule.CodeMatchRoomSucceedNotDoIt;
            }
            else
            {
                member.State = PlayerStateReady;
                var dto = BuildRoomPlayerDtoLocked(room, member);
                EnqueueRoomBroadcastLocked(room, new DlcPlayerSyncInfoNotify { PlayerInfoList = new List<DlcRoomPlayerData> { dto } }, deferredPushes);
            }
        }

        if (errorCode != DlcRelinkModule.CodeSuccess)
        {
            session.SendResponse(new DlcReadyResponse { Code = errorCode }, packet.Id);
            return;
        }

        FlushPushes(deferredPushes);
        session.SendResponse(new DlcReadyResponse { Code = DlcRelinkModule.CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcCancelReadyRequest")]
    public static void HandleCancelReady(Session session, Packet.Request packet)
    {
        long playerId = session.player.PlayerData.Id;
        int errorCode = DlcRelinkModule.CodeSuccess;
        var deferredPushes = new List<Action>();

        lock (RoomLock)
        {
            var room = GetRoomForPlayerUnsafe(playerId);
            var member = room?.Members.FirstOrDefault(m => m.PlayerId == playerId);
            if (room is not null && member is not null)
            {
                if (room.State != RoomStateNormal || room.PrepStage != DlcRelinkModule.PrepStageNone)
                {
                    errorCode = DlcRelinkModule.CodeMatchRoomSucceedNotDoIt;
                }
                else
                {
                    member.State = PlayerStateNormal;
                    var dto = BuildRoomPlayerDtoLocked(room, member);
                    EnqueueRoomBroadcastLocked(room, new DlcPlayerSyncInfoNotify { PlayerInfoList = new List<DlcRoomPlayerData> { dto } }, deferredPushes);
                }
            }
        }

        if (errorCode == DlcRelinkModule.CodeSuccess)
            FlushPushes(deferredPushes);

        if (packet.Id > 0)
            session.SendResponse(new DlcCancelReadyResponse { Code = errorCode }, packet.Id);
    }

    [RequestPacketHandler("DlcSetShowStateRequest")]
    public static void HandleSetShowState(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcSetShowStateRequest>();
        long playerId = session.player.PlayerData.Id;
        int errorCode = DlcRelinkModule.CodeSuccess;
        var deferredPushes = new List<Action>();

        lock (RoomLock)
        {
            var room = GetRoomForPlayerUnsafe(playerId);
            var member = room?.Members.FirstOrDefault(m => m.PlayerId == playerId);
            if (room is null || member is null)
            {
                errorCode = DlcRelinkModule.CodeMatchPlayerNotInRoom;
            }
            else
            {
                member.ShowState = req.ShowState;
                var dto = BuildRoomPlayerDtoLocked(room, member);
                EnqueueRoomBroadcastLocked(room, new DlcPlayerSyncInfoNotify { PlayerInfoList = new List<DlcRoomPlayerData> { dto } }, deferredPushes);
            }
        }

        if (errorCode != DlcRelinkModule.CodeSuccess)
        {
            session.SendResponse(new DlcSetShowStateResponse { Code = errorCode }, packet.Id);
            return;
        }

        FlushPushes(deferredPushes);
        session.SendResponse(new DlcSetShowStateResponse { Code = DlcRelinkModule.CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcSetAutoMatchRequest")]
    public static void HandleSetAutoMatch(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcSetAutoMatchRequest>();
        long playerId = session.player.PlayerData.Id;
        int errorCode = DlcRelinkModule.CodeSuccess;
        var deferredPushes = new List<Action>();

        lock (RoomLock)
        {
            var room = GetRoomForPlayerUnsafe(playerId);
            if (room is null)
                errorCode = DlcRelinkModule.CodeMatchPlayerNotInRoom;
            else if (room.LeaderId != playerId)
                errorCode = DlcRelinkModule.CodeMatchPlayerNotLeader;
            else
            {
                room.AutoMatch = req.AutoMatch;
                EnqueueRoomBroadcastLocked(room, BuildInfoChangeNotify(room), deferredPushes);
            }
        }

        if (errorCode != DlcRelinkModule.CodeSuccess)
        {
            session.SendResponse(new DlcSetAutoMatchResponse { Code = errorCode }, packet.Id);
            return;
        }

        FlushPushes(deferredPushes);
        session.SendResponse(new DlcSetAutoMatchResponse { Code = DlcRelinkModule.CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcSetAbilityLimitRequest")]
    public static void HandleSetAbilityLimit(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcSetAbilityLimitRequest>();
        long playerId = session.player.PlayerData.Id;
        int errorCode = DlcRelinkModule.CodeSuccess;
        var deferredPushes = new List<Action>();

        lock (RoomLock)
        {
            var room = GetRoomForPlayerUnsafe(playerId);
            if (room is null)
                errorCode = DlcRelinkModule.CodeMatchPlayerNotInRoom;
            else if (room.LeaderId != playerId)
                errorCode = DlcRelinkModule.CodeMatchPlayerNotLeader;
            else
            {
                room.AbilityLimit = Math.Max(0, req.AbilityLimit);
                EnqueueRoomBroadcastLocked(room, BuildInfoChangeNotify(room), deferredPushes);
            }
        }

        if (errorCode != DlcRelinkModule.CodeSuccess)
        {
            session.SendResponse(new DlcSetAbilityLimitResponse { Code = errorCode }, packet.Id);
            return;
        }

        FlushPushes(deferredPushes);
        session.SendResponse(new DlcSetAbilityLimitResponse { Code = DlcRelinkModule.CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcBeginSelectRequest")]
    public static void HandleBeginSelect(Session session, Packet.Request packet)
    {
        long playerId = session.player.PlayerData.Id;
        int errorCode = DlcRelinkModule.CodeSuccess;
        var deferredPushes = new List<Action>();

        lock (RoomLock)
        {
            var room = GetRoomForPlayerUnsafe(playerId);
            var member = room?.Members.FirstOrDefault(m => m.PlayerId == playerId);
            if (room is null || member is null)
            {
                errorCode = DlcRelinkModule.CodeMatchPlayerNotInRoom;
            }
            else
            {
                member.State = PlayerStateSelect;
                var dto = BuildRoomPlayerDtoLocked(room, member);
                EnqueueRoomBroadcastLocked(room, new DlcPlayerSyncInfoNotify { PlayerInfoList = new List<DlcRoomPlayerData> { dto } }, deferredPushes);
            }
        }

        if (errorCode != DlcRelinkModule.CodeSuccess)
        {
            session.SendResponse(new DlcBeginSelectResponse { Code = errorCode }, packet.Id);
            return;
        }

        FlushPushes(deferredPushes);
        session.SendResponse(new DlcBeginSelectResponse { Code = DlcRelinkModule.CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcEndSelectRequest")]
    public static void HandleEndSelect(Session session, Packet.Request packet)
    {
        long playerId = session.player.PlayerData.Id;
        int errorCode = DlcRelinkModule.CodeSuccess;
        var deferredPushes = new List<Action>();

        lock (RoomLock)
        {
            var room = GetRoomForPlayerUnsafe(playerId);
            var member = room?.Members.FirstOrDefault(m => m.PlayerId == playerId);
            if (room is null || member is null)
            {
                errorCode = DlcRelinkModule.CodeMatchPlayerNotInRoom;
            }
            else
            {
                member.State = PlayerStateNormal;
                var dto = BuildRoomPlayerDtoLocked(room, member);
                EnqueueRoomBroadcastLocked(room, new DlcPlayerSyncInfoNotify { PlayerInfoList = new List<DlcRoomPlayerData> { dto } }, deferredPushes);
            }
        }

        if (errorCode != DlcRelinkModule.CodeSuccess)
        {
            session.SendResponse(new DlcEndSelectResponse { Code = errorCode }, packet.Id);
            return;
        }

        FlushPushes(deferredPushes);
        session.SendResponse(new DlcEndSelectResponse { Code = DlcRelinkModule.CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcSelectRequest")]
    public static void HandleSelect(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcSelectRequest>();
        long playerId = session.player.PlayerData.Id;
        var relinkState = DlcRelinkModule.EnsureState(session.player, DlcRelinkModule.Clock(), out _);

        int errorCode = DlcRelinkModule.CodeSuccess;
        bool updatedRelinkChar = false;
        var deferredPushes = new List<Action>();

        lock (RoomLock)
        {
            var room = GetRoomForPlayerUnsafe(playerId);
            var member = room?.Members.FirstOrDefault(m => m.PlayerId == playerId);
            if (room is null || member is null)
            {
                errorCode = DlcRelinkModule.CodeMatchPlayerNotInRoom;
            }
            else if (room.State == RoomStateMatch)
            {
                errorCode = DlcRelinkModule.CodeRelinkPlayerIsMatching;
            }
            else if (room.LeaderId != playerId && member.State == PlayerStateReady)
            {
                errorCode = DlcRelinkModule.CodeRelinkPlayerIsReady;
            }
            else if (room.PrepStage == DlcRelinkModule.PrepStageLock
                     || (room.PrepStage == DlcRelinkModule.PrepStagePrep && room.LockTime > 0 && DlcRelinkModule.Clock().ToUnixTimeSeconds() >= room.LockTime))
            {
                errorCode = DlcRelinkModule.CodeRelinkPrepareLocked;
            }
            else if (DlcRelinkModule.OwnsDlcWorld(room.WorldId) && !relinkState.Characters.ContainsKey(req.CharacterId))
            {
                errorCode = DlcRelinkModule.CodeRelinkNotExistCharacterId;
            }
            else
            {
                member.CharacterId = req.CharacterId;
                if (DlcRelinkModule.OwnsDlcWorld(room.WorldId))
                {
                    relinkState.FightCharacterId = req.CharacterId;
                    updatedRelinkChar = true;
                }
                var dto = BuildRoomPlayerDtoLocked(room, member);
                EnqueueRoomBroadcastLocked(room, new DlcPlayerSyncInfoNotify { PlayerInfoList = new List<DlcRoomPlayerData> { dto } }, deferredPushes);
            }
        }

        if (errorCode != DlcRelinkModule.CodeSuccess)
        {
            session.SendResponse(new DlcSelectResponse { Code = errorCode }, packet.Id);
            return;
        }

        if (updatedRelinkChar)
            session.player.Save();

        FlushPushes(deferredPushes);
        session.SendResponse(new DlcSelectResponse { Code = DlcRelinkModule.CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcChangeLeaderRequest")]
    public static void HandleChangeLeader(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcChangeLeaderRequest>();
        long playerId = session.player.PlayerData.Id;
        int errorCode = DlcRelinkModule.CodeSuccess;
        var deferredPushes = new List<Action>();

        lock (RoomLock)
        {
            var room = GetRoomForPlayerUnsafe(playerId);
            if (room is null)
                errorCode = DlcRelinkModule.CodeMatchPlayerNotInRoom;
            else if (room.LeaderId != playerId)
                errorCode = DlcRelinkModule.CodeMatchPlayerNotLeader;
            else if (req.PlayerId == playerId)
                errorCode = DlcRelinkModule.CodeMatchCanNotTransferLeaderToYourSelf;
            else
            {
                var nextLeader = room.Members.FirstOrDefault(m => m.PlayerId == req.PlayerId);
                if (nextLeader is null)
                {
                    errorCode = DlcRelinkModule.CodeMatchPlayerNotFound;
                }
                else
                {
                    room.LeaderId = req.PlayerId;
                    // Client XDlcPlayerData:IsLeader() prefers OriginalLeaderId when non-zero.
                    room.OriginalLeaderId = req.PlayerId;
                    nextLeader.State = PlayerStateNormal;
                    var synced = room.Members.Select(m => BuildRoomPlayerDtoLocked(room, m)).ToList();
                    EnqueueRoomBroadcastLocked(room, new DlcPlayerSyncInfoNotify { PlayerInfoList = synced }, deferredPushes);
                }
            }
        }

        if (errorCode != DlcRelinkModule.CodeSuccess)
        {
            session.SendResponse(new DlcChangeLeaderResponse { Code = errorCode }, packet.Id);
            return;
        }

        FlushPushes(deferredPushes);
        session.SendResponse(new DlcChangeLeaderResponse { Code = DlcRelinkModule.CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcKickOutRequest")]
    public static void HandleKickOut(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcKickOutRequest>();
        long playerId = session.player.PlayerData.Id;
        int errorCode = DlcRelinkModule.CodeSuccess;
        var deferredPushes = new List<Action>();

        lock (RoomLock)
        {
            var room = GetRoomForPlayerUnsafe(playerId);
            if (room is null)
                errorCode = DlcRelinkModule.CodeMatchPlayerNotInRoom;
            else if (room.LeaderId != playerId)
                errorCode = DlcRelinkModule.CodeMatchPlayerNotLeader;
            else if (req.PlayerId == playerId || !room.Members.Any(m => m.PlayerId == req.PlayerId))
                errorCode = DlcRelinkModule.CodeMatchPlayerNotFound;
            else
                RemovePlayerFromCurrentRoomLocked(req.PlayerId, notifySelfKickCode: DlcRelinkModule.CodeMatchRoomLeaderForceLeave, deferredPushes);
        }

        if (errorCode != DlcRelinkModule.CodeSuccess)
        {
            session.SendResponse(new DlcKickOutResponse { Code = errorCode }, packet.Id);
            return;
        }

        FlushPushes(deferredPushes);
        session.SendResponse(new DlcKickOutResponse { Code = DlcRelinkModule.CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcEnterTargetRoomRequest")]
    public static void HandleEnterTargetRoom(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcEnterTargetRoomRequest>();
        long playerId = session.player.PlayerData.Id;
        var relinkState = DlcRelinkModule.EnsureState(session.player, DlcRelinkModule.Clock(), out bool mutated);
        if (mutated)
            session.player.Save();

        int errorCode = DlcRelinkModule.CodeSuccess;
        DlcRoomData? roomDto = null;
        var deferredPushes = new List<Action>();

        lock (RoomLock)
        {
            if (req.IsRejoin)
            {
                var targetRoom = GetRoomForPlayerUnsafe(playerId);
                var member = targetRoom?.Members.FirstOrDefault(m => m.PlayerId == playerId);
                if (targetRoom is null || member is null)
                {
                    errorCode = DlcRelinkModule.CodeMatchRoomNotFound;
                }
                else
                {
                    // Rebind the live session on reconnect/rejoin so later broadcasts & DTO builds never see a disposed Session.
                    RefreshMemberSnapshot(member, session);
                    roomDto = BuildRoomDataDtoLocked(targetRoom);
                }
            }
            else if (string.IsNullOrWhiteSpace(req.RoomId) || !Rooms.TryGetValue(req.RoomId, out var targetRoom))
            {
                errorCode = DlcRelinkModule.CodeMatchRoomNotFound;
            }
            else
            {
                var existingMember = targetRoom.Members.FirstOrDefault(m => m.PlayerId == playerId);
                if (existingMember is not null)
                {
                    // Already in targetRoom (including sole member): refresh session without evicting targetRoom.
                    RefreshMemberSnapshot(existingMember, session);
                    roomDto = BuildRoomDataDtoLocked(targetRoom);
                }
                else if (targetRoom.State == RoomStateFight)
                {
                    errorCode = DlcRelinkModule.CodeMatchRoomInFight;
                }
                else if (targetRoom.State != RoomStateNormal || targetRoom.PrepStage != DlcRelinkModule.PrepStageNone)
                {
                    errorCode = DlcRelinkModule.CodeMatchRoomSucceedNotDoIt;
                }
                else if (targetRoom.Members.Count >= RelinkMaxRoomPlayers)
                {
                    errorCode = DlcRelinkModule.CodeMatchRoomIsFull;
                }
                else if (req.RecruitVersion > 0 && req.RecruitVersion != targetRoom.RecruitVersion)
                {
                    errorCode = DlcRelinkModule.CodeMatchRoomNotFound;
                }
                else if (targetRoom.AbilityLimit > 0
                         && DlcRelinkModule.OwnsDlcWorld(targetRoom.WorldId)
                         && DlcRelinkModule.GetCharacterTotalScore(relinkState, relinkState.FightCharacterId) < targetRoom.AbilityLimit)
                {
                    errorCode = DlcRelinkModule.CodeRelinkConditionError;
                }
                else
                {
                    RemovePlayerFromCurrentRoomLocked(playerId, notifySelfKickCode: 0, deferredPushes);

                    var existingSessions = targetRoom.Members.Select(m => m.Session).ToList();
                    var member = new DlcRoomMember
                    {
                        PlayerId = playerId,
                        State = PlayerStateNormal,
                        ShowState = PlayerShowStateNormal,
                        CharacterId = relinkState.FightCharacterId
                    };
                    RefreshMemberSnapshot(member, session);
                    targetRoom.Members.Add(member);
                    PlayerRoomIndex[playerId] = targetRoom.RoomId;

                    bool clearedExactMatch = false;
                    if (targetRoom.FinalRankingExactMatch && targetRoom.SubMode == DlcRelinkModule.RoomSubModeRank)
                    {
                        int joinRank = relinkState.FinalRankingId;
                        foreach (var other in targetRoom.Members)
                        {
                            if (other.PlayerId == playerId)
                                continue;
                            var otherPlayer = other.Session?.player;
                            if (otherPlayer is null)
                                continue;
                            int otherRank = DlcRelinkModule.EnsureState(otherPlayer, DlcRelinkModule.Clock(), out _).FinalRankingId;
                            if (otherRank != joinRank || joinRank <= 0)
                            {
                                targetRoom.FinalRankingExactMatch = false;
                                clearedExactMatch = true;
                                break;
                            }
                        }
                    }

                    var joinedDto = BuildRoomPlayerDtoLocked(targetRoom, member);
                    roomDto = BuildRoomDataDtoLocked(targetRoom);

                    var enterPush = new DlcPlayerEnterNotify { PlayerData = joinedDto };
                    foreach (var s in existingSessions)
                    {
                        if (s is not null)
                            deferredPushes.Add(() => SafeSendPush(s, enterPush));
                    }

                    if (clearedExactMatch)
                    {
                        EnqueueRoomBroadcastLocked(targetRoom, new NotifyDlcRelinkFinalRankingExactMatchChanged
                        {
                            Enable = false,
                            Reason = 3
                        }, deferredPushes);
                    }
                }
            }
        }

        if (errorCode != DlcRelinkModule.CodeSuccess)
        {
            session.SendResponse(new DlcEnterTargetRoomResponse { Code = errorCode }, packet.Id);
            return;
        }

        FlushPushes(deferredPushes);
        session.SendResponse(new DlcEnterTargetRoomResponse
        {
            Code = DlcRelinkModule.CodeSuccess,
            RoomData = roomDto
        }, packet.Id);
    }

    [RequestPacketHandler("DlcEnterWorldRequest")]
    public static void HandleEnterWorld(Session session, Packet.Request packet)
    {
        long playerId = session.player.PlayerData.Id;
        int errorCode = DlcRelinkModule.CodeSuccess;
        var deferredPushes = new List<Action>();

        lock (RoomLock)
        {
            var room = GetRoomForPlayerUnsafe(playerId);
            if (room is null)
                errorCode = DlcRelinkModule.CodeMatchPlayerNotInRoom;
            else
            {
                room.State = RoomStateFight;
                EnqueueRoomBroadcastLocked(room, new DlcRoomStateNotify { State = RoomStateFight }, deferredPushes);
            }
        }

        if (errorCode != DlcRelinkModule.CodeSuccess)
        {
            session.SendResponse(new DlcEnterWorldResponse { Code = errorCode }, packet.Id);
            return;
        }

        FlushPushes(deferredPushes);
        session.SendResponse(new DlcEnterWorldResponse { Code = DlcRelinkModule.CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("SwitchWorldIdRequest")]
    public static void HandleSwitchWorldId(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<SwitchWorldIdRequest>();
        long playerId = session.player.PlayerData.Id;
        int errorCode = DlcRelinkModule.CodeSuccess;
        var deferredPushes = new List<Action>();

        lock (RoomLock)
        {
            var room = GetRoomForPlayerUnsafe(playerId);
            if (room is null)
                errorCode = DlcRelinkModule.CodeMatchPlayerNotInRoom;
            else if (room.LeaderId != playerId)
                errorCode = DlcRelinkModule.CodeMatchPlayerNotLeader;
            else
            {
                room.WorldId = req.Id;
                room.LevelId = req.LevelId;
                EnqueueRoomBroadcastLocked(room, BuildInfoChangeNotify(room), deferredPushes);
            }
        }

        if (errorCode != DlcRelinkModule.CodeSuccess)
        {
            session.SendResponse(new SwitchWorldIdResponse { Code = errorCode }, packet.Id);
            return;
        }

        FlushPushes(deferredPushes);
        session.SendResponse(new SwitchWorldIdResponse { Code = DlcRelinkModule.CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcPreCheckReconnectRequest")]
    public static void HandlePreCheckReconnect(Session session, Packet.Request packet)
    {
        session.SendResponse(new DlcPreCheckReconnectResponse { Code = DlcRelinkModule.CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcAddLikeRequest")]
    public static void HandleAddLike(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcAddLikeRequest>();
        long playerId = session.player.PlayerData.Id;
        var room = GetRoomForPlayer(playerId);
        if (room is not null && req.PlayerId > 0)
        {
            BroadcastToRoom(room, new DlcAddLikeNotify
            {
                FromPlayerId = playerId,
                ToPlayerId = req.PlayerId
            });
        }
    }

    [RequestPacketHandler("DlcUpdateLoadProcessRequest")]
    public static void HandleUpdateLoadProcess(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcUpdateLoadProcessRequest>();
        long playerId = session.player.PlayerData.Id;
        var room = GetRoomForPlayer(playerId);
        if (room is not null)
        {
            BroadcastToRoom(room, new DlcRefreshLoadProcessNotify
            {
                PlayerId = playerId,
                Process = req.Process
            });
        }
    }

    private static DlcRoomInfoChangeNotify BuildInfoChangeNotify(DlcRoomInstance room) => new()
    {
        WorldId = room.WorldId,
        LevelId = room.LevelId,
        AutoMatch = room.AutoMatch,
        AbilityLimit = room.AbilityLimit
    };
}
