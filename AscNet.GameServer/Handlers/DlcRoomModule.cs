using System.Collections.Concurrent;
using System.Text;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.GameServer.P2P;
using MessagePack;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AscNet.GameServer.Handlers;

/// <summary>Ordered participant descriptor passed from DlcRoomModule to DlcFightManager on fight launch.</summary>
public sealed class DlcRoomFightParticipant
{
    public long PlayerId { get; init; }
    public byte ControllerId { get; init; }
    public string PeerId { get; init; } = string.Empty;
    public uint WireUid { get; init; }
    public bool IsLocal { get; init; }
    public Session? MainSession { get; init; }
    public DlcRoomPlayerData PlayerData { get; init; } = new();
}

/// <summary>Result passed back to DlcRoomModule when an online DLC fight finishes or aborts.</summary>
public sealed class DlcRoomFightFinishedInfo
{
    public string RoomId { get; init; } = string.Empty;
    public string FightId { get; init; } = string.Empty;
    public bool IsWin { get; init; }
    public bool Aborted { get; init; }
}

/// <summary>Canonical launch specification passed from DlcRoomModule to DlcFightManager when Prep Lock completes.</summary>
public sealed class DlcRoomFightLaunchSpec
{
    public string RoomId { get; init; } = string.Empty;
    public string FightId { get; init; } = string.Empty;
    public int WorldId { get; init; }
    public int LevelId { get; init; }
    public int SubMode { get; init; }
    public int ChallengeRankId { get; init; }
    public List<DlcRelinkFinalRankingNode> FinalRankingNodes { get; init; } = new();
    public string HostPeerId { get; init; } = string.Empty;
    public List<DlcRoomFightParticipant> Participants { get; init; } = new();
    public Action<DlcRoomFightFinishedInfo> OnFightFinished { get; init; } = _ => { };
}

/// <summary>
/// Shared DLC room runtime registry and handlers (XDlcRoomAgency wire contract).
/// AscNet policy (missing-retail): local in-memory and host-authoritative P2P room management for single-player
/// and co-op rooms, including Relink 7.0 SubMode, PreferredLevelIds, NeedMatchTeammate, FinalRankingExactMatch,
/// Vote/Prep flow, recruit gossip matchmaking, and Phase 2/3 fight launch hooks.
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
    public const string P2PRoomIdPrefix = "p2p:";
    // Keeps serialized room snapshots below both C# MaxRelinkRoomPayloadChars (65,532) and
    // Rust DirectWireMessage + 64 KiB PQ bucket ceiling (65,532 minus outer JSON envelope).
    internal const int SafeMaxRelinkWirePayloadBytes = 60_000;
    private static readonly JsonSerializerSettings CompactWireJsonSettings = new()
    {
        NullValueHandling = NullValueHandling.Ignore
    };

    /// <summary>Callback invoked on the Host when a Relink room finishes Prep Lock / Match Ready to start the online fight.</summary>
    public static Action<DlcRoomFightLaunchSpec>? OnRoomReadyToLaunchFight { get; set; }

    /// <summary>Optional test override for post-Prep-Lock auto-launch delay in ms (null = use PrepEndTime - now).</summary>
    internal static int? AutoLaunchDelayMsOverride { get; set; }

    /// <summary>Optional test override for P2P matchmaking pool wait timeout in ms (default 8000ms).</summary>
    internal static int MatchmakingWaitTimeoutMs { get; set; } = 8000;

    /// <summary>Optional test override for remote join wait timeout in ms (default 4000ms).</summary>
    internal static int RemoteJoinTimeoutMs { get; set; } = 4000;

    private static long _nextRoomSeq = 1;
    private static long _nextFightSeq = 1;
    private static readonly object RoomLock = new();
    private static readonly ConcurrentDictionary<string, DlcRoomInstance> Rooms = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<long, string> PlayerRoomIndex = new();
    private static readonly ConcurrentDictionary<string, string> RemoteShadowRoomIndex = new(StringComparer.Ordinal);

    internal sealed class DlcRoomMember
    {
        public Session? Session { get; set; }
        public long PlayerId { get; set; }
        public string PeerId { get; set; } = string.Empty;
        public uint WireUid { get; set; }
        public bool IsRemote => Session is null && !string.IsNullOrEmpty(PeerId);
        public string CachedName { get; set; } = string.Empty;
        public int CachedLevel { get; set; } = 1;
        public int CachedHeadPortraitId { get; set; }
        public int CachedHeadFrameId { get; set; }
        public int State { get; set; } = PlayerStateNormal;
        public int ShowState { get; set; } = PlayerShowStateNormal;
        public int CharacterId { get; set; }
        public int FinalRankingId { get; set; } = 1;
        public int TotalAbilityScore { get; set; }
        public DlcRoomPlayerData? RemotePlayerData { get; set; }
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
        public string HostPeerId { get; set; } = string.Empty;
        public bool IsRemoteShadow { get; set; }
        public long StateSeq { get; set; }
        public long PrepLaunchToken { get; set; }
        public bool IsRecruitPublished { get; set; }
        public long MatchmakingToken { get; set; }
        public bool IsAutoJoinInFlight { get; set; }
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

    // ---- P2P Room Wire Payloads (Host <-> Guest direct PQ RPCs) ----

    internal sealed class P2PRelinkRoomJoinPayload
    {
        [JsonProperty("recruit_version")] public int RecruitVersion { get; set; }
        [JsonProperty("final_ranking_id")] public int FinalRankingId { get; set; }
        [JsonProperty("ability_score")] public int AbilityScore { get; set; }
        [JsonProperty("player_data")] public DlcRoomPlayerData? PlayerData { get; set; }
    }

    internal sealed class P2PRelinkRoomMemberWire
    {
        [JsonProperty("peer_id")] public string PeerId { get; set; } = string.Empty;
        [JsonProperty("wire_uid")] public uint WireUid { get; set; }
        [JsonProperty("state")] public int State { get; set; }
        [JsonProperty("show_state")] public int ShowState { get; set; } = PlayerShowStateNormal;
        [JsonProperty("character_id")] public int CharacterId { get; set; }
        [JsonProperty("final_ranking_id")] public int FinalRankingId { get; set; } = 1;
        [JsonProperty("ability_score")] public int AbilityScore { get; set; }
        [JsonProperty("player_data")] public DlcRoomPlayerData? PlayerData { get; set; }
    }

    internal sealed class P2PRelinkRoomEventWire
    {
        [JsonProperty("kind")] public string Kind { get; set; } = string.Empty;
        [JsonProperty("from_wire_uid")] public uint FromWireUid { get; set; }
        [JsonProperty("target_wire_uid")] public uint TargetWireUid { get; set; }
        [JsonProperty("int_value")] public int IntValue { get; set; }
        [JsonProperty("bool_value")] public bool BoolValue { get; set; }
    }

    internal sealed class P2PRelinkRoomSnapshotWire
    {
        [JsonProperty("room_id")] public string RoomId { get; set; } = string.Empty;
        [JsonProperty("host_peer_id")] public string HostPeerId { get; set; } = string.Empty;
        [JsonProperty("world_id")] public int WorldId { get; set; }
        [JsonProperty("level_id")] public int LevelId { get; set; }
        [JsonProperty("is_online")] public bool IsOnline { get; set; } = true;
        [JsonProperty("auto_match")] public bool AutoMatch { get; set; } = true;
        [JsonProperty("state")] public int State { get; set; }
        [JsonProperty("ability_limit")] public int AbilityLimit { get; set; }
        [JsonProperty("sub_mode")] public int SubMode { get; set; }
        [JsonProperty("preferred_level_ids")] public List<int> PreferredLevelIds { get; set; } = new();
        [JsonProperty("final_ranking_exact_match")] public bool FinalRankingExactMatch { get; set; }
        [JsonProperty("need_match_teammate")] public bool NeedMatchTeammate { get; set; } = true;
        [JsonProperty("leader_wire_uid")] public uint LeaderWireUid { get; set; }
        [JsonProperty("original_leader_wire_uid")] public uint OriginalLeaderWireUid { get; set; }
        [JsonProperty("prep_stage")] public int PrepStage { get; set; }
        [JsonProperty("prep_start_time")] public long PrepStartTime { get; set; }
        [JsonProperty("lock_time")] public long LockTime { get; set; }
        [JsonProperty("prep_end_time")] public long PrepEndTime { get; set; }
        [JsonProperty("vote_start_time")] public long VoteStartTime { get; set; }
        [JsonProperty("challenge_rank_id")] public int ChallengeRankId { get; set; }
        [JsonProperty("final_ranking_nodes")] public List<DlcRelinkFinalRankingNode> FinalRankingNodes { get; set; } = new();
        [JsonProperty("confirmed_wire_uids")] public List<uint> ConfirmedWireUids { get; set; } = new();
        [JsonProperty("members")] public List<P2PRelinkRoomMemberWire> Members { get; set; } = new();
        [JsonProperty("state_seq")] public long StateSeq { get; set; }
        [JsonProperty("host_now_unix")] public long HostNowUnix { get; set; }
        [JsonProperty("event", NullValueHandling = NullValueHandling.Ignore)] public P2PRelinkRoomEventWire? Event { get; set; }
    }

    /// <summary>Clears all in-memory rooms (intended for test isolation).</summary>
    public static void ResetAllRoomsForTests()
    {
        lock (RoomLock)
        {
            Rooms.Clear();
            PlayerRoomIndex.Clear();
            RemoteShadowRoomIndex.Clear();
            _nextRoomSeq = 1;
            _nextFightSeq = 1;
        }
        OnRoomReadyToLaunchFight = null;
        AutoLaunchDelayMsOverride = null;
        MatchmakingWaitTimeoutMs = 8000;
        RemoteJoinTimeoutMs = 4000;
    }

    /// <summary>Resolves a live local Session for a player in any active DLC room (useful when Server.Instance is not populated in unit tests).</summary>
    public static bool TryGetLocalMemberSession(long playerId, out Session? session)
    {
        lock (RoomLock)
        {
            var room = GetRoomForPlayerUnsafe(playerId);
            var member = room?.Members.FirstOrDefault(m => m.PlayerId == playerId && m.Session is not null);
            session = member?.Session;
            return session is not null;
        }
    }

    /// <summary>Encodes host peer id + room id into a single routable string when needed.</summary>
    public static string EncodeP2PRoomId(string hostPeerId, string roomId) =>
        $"{P2PRoomIdPrefix}{hostPeerId.Trim().ToLowerInvariant()}:{roomId}";

    /// <summary>Resolves whether an enter-room target references a remote P2P host.</summary>
    internal static bool TryResolveRemoteHostTarget(string? roomId, string? nodeId, out string hostPeerId, out string remoteRoomId)
    {
        hostPeerId = string.Empty;
        remoteRoomId = string.Empty;
        string? localNode = P2PBridge.NodeId;

        if (!string.IsNullOrWhiteSpace(roomId) && roomId.StartsWith(P2PRoomIdPrefix, StringComparison.OrdinalIgnoreCase))
        {
            string rest = roomId[P2PRoomIdPrefix.Length..];
            int sep = rest.IndexOf(':');
            if (sep > 0 && sep + 1 < rest.Length)
            {
                string candidateHost = rest[..sep].Trim().ToLowerInvariant();
                string candidateRoom = rest[(sep + 1)..];
                if (P2PBridge.IsValidNodeId(candidateHost)
                    && !string.Equals(candidateHost, localNode, StringComparison.OrdinalIgnoreCase))
                {
                    hostPeerId = candidateHost;
                    remoteRoomId = candidateRoom;
                    return true;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(roomId)
            && !string.IsNullOrWhiteSpace(nodeId)
            && P2PBridge.IsValidNodeId(nodeId)
            && !string.Equals(nodeId.Trim(), localNode, StringComparison.OrdinalIgnoreCase))
        {
            hostPeerId = nodeId.Trim().ToLowerInvariant();
            remoteRoomId = roomId;
            return true;
        }

        if (!string.IsNullOrWhiteSpace(roomId) && !Rooms.ContainsKey(roomId))
        {
            long now = DlcRelinkModule.Clock().ToUnixTimeSeconds();
            var match = P2PBridge.SnapshotRemoteRelinkRecruits(now)
                .FirstOrDefault(r => string.Equals(r.RoomId, roomId, StringComparison.Ordinal));
            if (match is not null)
            {
                hostPeerId = match.HostPeerId;
                remoteRoomId = match.RoomId;
                return true;
            }
        }

        return false;
    }

    internal static void OnP2PReady()
    {
        if (!P2PBridge.IsEnabled || !P2PBridge.IsConnected)
            return;
        P2PBridge.JoinRelinkRecruit();
        P2PBridge.QueryLeaderboard(P2PBridge.RelinkFinalRankingBoard, DlcRelinkModule.ActiveActivity.Id);
        lock (RoomLock)
        {
            foreach (var room in Rooms.Values)
            {
                if (room.IsRemoteShadow || !DlcRelinkModule.OwnsDlcWorld(room.WorldId))
                    continue;
                if (string.IsNullOrEmpty(room.HostPeerId) && !string.IsNullOrEmpty(P2PBridge.NodeId))
                {
                    room.HostPeerId = P2PBridge.NodeId;
                    room.NodeId = P2PBridge.NodeId;
                }
                foreach (var member in room.Members)
                {
                    if (member.Session is null)
                        continue;
                    if (!string.IsNullOrEmpty(P2PBridge.NodeId))
                        member.PeerId = P2PBridge.NodeId;
                    if (P2PBridge.SyntheticUid > 0)
                        member.WireUid = P2PBridge.SyntheticUid;
                }
                if (room.IsRecruitPublished && room.State == RoomStateMatch && room.NeedMatchTeammate)
                    PublishRoomRecruitLocked(room, active: true);
            }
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

    internal static void EnqueueRoomBroadcastLocked<T>(DlcRoomInstance room, T payload, List<Action> deferredPushes, long excludePlayerId = 0) where T : new()
    {
        foreach (var member in room.Members)
        {
            if (excludePlayerId > 0 && member.PlayerId == excludePlayerId)
                continue;
            var s = member.Session;
            if (s is not null)
                deferredPushes.Add(() => SafeSendPush(s, payload));
        }
    }

    private static bool TryValidateCanLeaveCurrentRoomForSwitchLocked(long playerId, string? targetRoomKey, out int errorCode)
    {
        errorCode = DlcRelinkModule.CodeSuccess;
        if (!PlayerRoomIndex.TryGetValue(playerId, out string? currentKey)
            || string.Equals(currentKey, targetRoomKey, StringComparison.Ordinal)
            || !Rooms.TryGetValue(currentKey, out var currentRoom))
        {
            return true;
        }
        if (currentRoom.State == RoomStateFight)
        {
            errorCode = DlcRelinkModule.CodeMatchRoomInFight;
            return false;
        }
        if (currentRoom.PrepStage != DlcRelinkModule.PrepStageNone)
        {
            errorCode = DlcRelinkModule.CodeRelinkPrepareLocked;
            return false;
        }
        return true;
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
        if (!string.IsNullOrEmpty(P2PBridge.NodeId))
            member.PeerId = P2PBridge.NodeId;
        if (P2PBridge.SyntheticUid > 0)
            member.WireUid = P2PBridge.SyntheticUid;
        var relinkState = DlcRelinkModule.EnsureState(player, DlcRelinkModule.Clock(), out _);
        member.FinalRankingId = relinkState.FinalRankingId;
        int charId = member.CharacterId > 0 ? member.CharacterId : relinkState.FightCharacterId;
        member.TotalAbilityScore = DlcRelinkModule.GetCharacterTotalScore(relinkState, charId);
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
            string hostPeerId = P2PBridge.IsEnabled && !string.IsNullOrEmpty(P2PBridge.NodeId)
                ? P2PBridge.NodeId
                : string.Empty;

            var room = new DlcRoomInstance
            {
                RoomId = roomId,
                NodeId = string.IsNullOrEmpty(hostPeerId) ? DefaultNodeId : hostPeerId,
                HostPeerId = hostPeerId,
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
                PeerId = hostPeerId,
                WireUid = P2PBridge.SyntheticUid > 0 ? P2PBridge.SyntheticUid : (uint)Math.Clamp(playerId, 1, uint.MaxValue),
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

        if (member.RemotePlayerData is not null)
        {
            if (IsFallbackPeerName(member.CachedName)
                && member.WireUid > 0
                && P2PBridge.TryGetPeerRecord(member.WireUid, out var peerRec)
                && peerRec.Profile is { } prof)
            {
                if (!string.IsNullOrWhiteSpace(prof.Name))
                    member.CachedName = P2PBridge.FormatPeerDisplayName(member.PeerId, prof.Name);
                if (member.CachedHeadPortraitId <= 0 && prof.HeadPortraitId > 0)
                    member.CachedHeadPortraitId = (int)prof.HeadPortraitId;
                if (member.CachedHeadFrameId <= 0 && prof.HeadFrameId > 0)
                    member.CachedHeadFrameId = (int)prof.HeadFrameId;
                if (member.CachedLevel <= 1 && prof.Level > 1)
                    member.CachedLevel = prof.Level;
            }
            var npc = member.RemotePlayerData.WorldNpcData ?? new DlcRoomWorldNpcData();
            if (npc.FinalRankingId <= 0 && member.FinalRankingId > 0)
                npc.FinalRankingId = member.FinalRankingId;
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
                WorldNpcData = npc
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
            WorldNpcData = new DlcRoomWorldNpcData { FinalRankingId = member.FinalRankingId }
        };
    }

    internal static bool TryGetPeerIdForMember(long localPlayerId, long targetPlayerId, out string peerId)
    {
        peerId = string.Empty;
        lock (RoomLock)
        {
            var room = GetRoomForPlayerUnsafe(localPlayerId);
            if (room is null)
                return false;
            var member = room.Members.FirstOrDefault(m =>
                m.PlayerId == targetPlayerId
                || (m.WireUid > 0 && m.WireUid == targetPlayerId));
            if (member is null || string.IsNullOrWhiteSpace(member.PeerId))
                return false;
            peerId = member.PeerId;
            return true;
        }
    }

    internal static void SyncRoomRankAndProfile(Session session, PlayerDlcRelinkState state)
    {
        var deferredPushes = new List<Action>();
        lock (RoomLock)
        {
            long playerId = session.player.PlayerData.Id;
            var room = GetRoomForPlayerUnsafe(playerId);
            if (room is null)
                return;
            var member = room.Members.FirstOrDefault(m => m.PlayerId == playerId);
            if (member is null)
                return;

            string prevName = member.CachedName;
            int prevPortrait = member.CachedHeadPortraitId;
            int prevFrame = member.CachedHeadFrameId;
            int prevLevel = member.CachedLevel;
            int prevRank = member.FinalRankingId;

            RefreshMemberSnapshot(member, session);
            member.CharacterId = state.FightCharacterId;
            var updatedDto = BuildRoomPlayerDtoLocked(room, member);

            bool profileChanged = !string.Equals(prevName, member.CachedName, StringComparison.Ordinal)
                || prevPortrait != member.CachedHeadPortraitId
                || prevFrame != member.CachedHeadFrameId
                || prevLevel != member.CachedLevel;

            if (room.IsRemoteShadow)
            {
                SendGuestActionToHostLocked(room, "sync_profile", new
                {
                    character_id = state.FightCharacterId,
                    ability_score = member.TotalAbilityScore,
                    final_ranking_id = member.FinalRankingId,
                    final_ranking_score = state.FinalRankingScore,
                    player_data = updatedDto
                });
                // Emit local room notifications immediately for the shadow member; RefreshMemberSnapshot
                // already updated Cached* so Host's echoed relink_room_state won't detect a local diff.
                if (room.State == RoomStateNormal && room.PrepStage == DlcRelinkModule.PrepStageNone)
                {
                    if (profileChanged)
                        deferredPushes.Add(() => SafeSendPush(session, new DlcPlayerEnterNotify { PlayerData = updatedDto }));
                    deferredPushes.Add(() => SafeSendPush(session, new DlcPlayerSyncInfoNotify
                    {
                        PlayerInfoList = new List<DlcRoomPlayerData> { updatedDto }
                    }));
                }
            }
            else if (room.State == RoomStateNormal && room.PrepStage == DlcRelinkModule.PrepStageNone)
            {
                bool clearedExactMatch = false;
                if (prevRank != member.FinalRankingId
                    && room.FinalRankingExactMatch
                    && room.SubMode == DlcRelinkModule.RoomSubModeRank
                    && HasDifferentMemberRanksLocked(room))
                {
                    room.FinalRankingExactMatch = false;
                    clearedExactMatch = true;
                }

                if (profileChanged)
                    EnqueueRoomBroadcastLocked(room, new DlcPlayerEnterNotify { PlayerData = updatedDto }, deferredPushes);

                EnqueueRoomBroadcastLocked(room, new DlcPlayerSyncInfoNotify
                {
                    PlayerInfoList = new List<DlcRoomPlayerData> { updatedDto }
                }, deferredPushes);
                if (clearedExactMatch)
                {
                    EnqueueRoomBroadcastLocked(room, new NotifyDlcRelinkFinalRankingExactMatchChanged
                    {
                        Enable = false,
                        Reason = 3
                    }, deferredPushes);
                }
                BroadcastP2PRoomStateLocked(room, clearedExactMatch
                    ? new P2PRelinkRoomEventWire { Kind = "exact_match_changed", BoolValue = false, IntValue = 3 }
                    : null);
            }
        }

        FlushPushes(deferredPushes);
    }

    private static bool HasDifferentMemberRanksLocked(DlcRoomInstance room)
    {
        int? expected = null;
        foreach (var m in room.Members)
        {
            int rankId = m.Session?.player is { } mp
                ? DlcRelinkModule.EnsureState(mp, DlcRelinkModule.Clock(), out _).FinalRankingId
                : m.FinalRankingId;
            if (rankId <= 0)
                return true;
            expected ??= rankId;
            if (rankId != expected.Value)
                return true;
        }
        return false;
    }

    private static bool IsFallbackPeerName(string? name) =>
        string.IsNullOrWhiteSpace(name)
        || string.Equals(name, "Peer", StringComparison.Ordinal)
        || name.StartsWith("Peer-", StringComparison.Ordinal);

    private static string ResolveRemoteDisplayName(
        string fromPeer,
        uint fromUid,
        string? primaryName,
        string? secondaryName = null,
        string? existingName = null)
    {
        if (!string.IsNullOrWhiteSpace(primaryName))
            return P2PBridge.FormatPeerDisplayName(fromPeer, primaryName);
        if (!string.IsNullOrWhiteSpace(secondaryName))
            return P2PBridge.FormatPeerDisplayName(fromPeer, secondaryName);
        if (fromUid > 0
            && P2PBridge.TryGetPeerRecord(fromUid, out var peerRec)
            && !string.IsNullOrWhiteSpace(peerRec.Profile?.Name))
            return P2PBridge.FormatPeerDisplayName(fromPeer, peerRec.Profile!.Name);
        if (!IsFallbackPeerName(existingName))
            return existingName!;
        return P2PBridge.FormatPeerDisplayName(fromPeer, null);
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
            if (room.IsRemoteShadow)
            {
                SendGuestActionToHostLocked(room, "sync_player", new
                {
                    character_id = state.FightCharacterId,
                    ability_score = member.TotalAbilityScore,
                    final_ranking_id = member.FinalRankingId,
                    player_data = updatedDto
                });
                return;
            }
            EnqueueRoomBroadcastLocked(room, new DlcPlayerSyncInfoNotify
            {
                PlayerInfoList = new List<DlcRoomPlayerData> { updatedDto }
            }, deferredPushes);
            BroadcastP2PRoomStateLocked(room);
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
        room.PrepLaunchToken++;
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

    private static void RemovePlayerFromCurrentRoomLocked(long playerId, int notifySelfKickCode, List<Action> deferredPushes, bool sendP2PLeaveIfGuest = true)
    {
        if (!PlayerRoomIndex.TryRemove(playerId, out string? roomId))
            return;
        if (!Rooms.TryGetValue(roomId, out var room))
            return;

        if (room.IsRemoteShadow)
        {
            Rooms.TryRemove(roomId, out _);
            RemoteShadowRoomIndex.TryRemove($"{room.HostPeerId}:{room.RoomId}", out _);
            P2PBridge.UnwatchRelinkRoom(room.RoomId);
            var localMember = room.Members.FirstOrDefault(m => m.PlayerId == playerId);
            room.Members.Clear();
            if (sendP2PLeaveIfGuest && !string.IsNullOrEmpty(room.HostPeerId))
                P2PBridge.SendRelinkRoomLeave(room.HostPeerId, room.RoomId, reason: 0);
            if (notifySelfKickCode > 0 && localMember?.Session is not null)
            {
                var kickedSession = localMember.Session;
                deferredPushes.Add(() => SafeSendPush(kickedSession, new DlcKickOutNotify { Code = notifySelfKickCode }));
            }
            return;
        }

        var removedMember = room.Members.FirstOrDefault(m => m.PlayerId == playerId);
        room.Members.RemoveAll(m => m.PlayerId == playerId);

        if (notifySelfKickCode > 0)
        {
            if (removedMember?.Session is not null)
            {
                var kickedSession = removedMember.Session;
                deferredPushes.Add(() => SafeSendPush(kickedSession, new DlcKickOutNotify { Code = notifySelfKickCode }));
            }
            else if (removedMember is { IsRemote: true })
            {
                P2PBridge.SendRelinkRoomKick(removedMember.PeerId, room.RoomId, notifySelfKickCode);
            }
        }

        if (room.Members.Count == 0 || !room.Members.Any(m => m.Session is not null))
        {
            // Host left or no local owner remains: dissolve for any remote P2P guests cleanly.
            var remainingRemotes = room.Members.Where(m => m.IsRemote).ToList();
            foreach (var m in room.Members)
                PlayerRoomIndex.TryRemove(m.PlayerId, out _);
            room.Members.Clear();
            room.MatchmakingToken++;
            room.PrepLaunchToken++;
            Rooms.TryRemove(roomId, out _);
            if (room.IsRecruitPublished)
            {
                room.IsRecruitPublished = false;
                PublishRoomRecruitLocked(room, active: false);
            }
            P2PBridge.UnwatchRelinkRoom(room.RoomId);
            int hostLeftCode = room.State != RoomStateFight && room.PrepStage != DlcRelinkModule.PrepStageNone
                ? (room.SubMode == DlcRelinkModule.RoomSubModeRank
                    ? DlcRelinkModule.CodeFinalRankingRoomDissolvedByLeave
                    : DlcRelinkModule.CodeRelinkPrepareRoomDissolvedByLeave)
                : DlcRelinkModule.CodeMatchRoomLeaderForceLeave;
            foreach (var remote in remainingRemotes)
                P2PBridge.SendRelinkRoomKick(remote.PeerId, room.RoomId, hostLeftCode);
            return;
        }

        // If a player left during vote/prep (before the fight launched), dissolve room for remaining members.
        if (room.State != RoomStateFight && room.PrepStage != DlcRelinkModule.PrepStageNone)
        {
            int dissolveCode = room.SubMode == DlcRelinkModule.RoomSubModeRank
                ? DlcRelinkModule.CodeFinalRankingRoomDissolvedByLeave
                : DlcRelinkModule.CodeRelinkPrepareRoomDissolvedByLeave;
            var remaining = new List<DlcRoomMember>(room.Members);
            room.Members.Clear();
            room.MatchmakingToken++;
            room.PrepLaunchToken++;
            Rooms.TryRemove(roomId, out _);
            if (room.IsRecruitPublished)
            {
                room.IsRecruitPublished = false;
                PublishRoomRecruitLocked(room, active: false);
            }
            P2PBridge.UnwatchRelinkRoom(room.RoomId);
            foreach (var m in remaining)
            {
                PlayerRoomIndex.TryRemove(m.PlayerId, out _);
                if (m.Session is not null)
                {
                    var s = m.Session;
                    deferredPushes.Add(() => SafeSendPush(s, new DlcKickOutNotify { Code = dissolveCode }));
                }
                else if (m.IsRemote)
                {
                    P2PBridge.SendRelinkRoomKick(m.PeerId, room.RoomId, dissolveCode);
                }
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
        SyncRoomWatchersLocked(room);
        if (room.IsRecruitPublished)
            PublishRoomRecruitLocked(room, active: true);
        BroadcastP2PRoomStateLocked(room);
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
        P2PRelinkRecruitListing? matchedRemoteListing = null;
        string? matchmakingRoomId = null;
        long matchmakingToken = 0;

        lock (RoomLock)
        {
            var room = GetRoomForPlayerUnsafe(playerId);
            if (room is null)
            {
                errorCode = DlcRelinkModule.CodeMatchPlayerNotInRoom;
            }
            else if (room.IsRemoteShadow)
            {
                if (room.LeaderId != playerId)
                    errorCode = DlcRelinkModule.CodeMatchPlayerNotLeader;
                else
                    SendGuestActionToHostLocked(room, "match", new { level_id = req.LevelId });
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
                    bool useP2PMatchmaking = DlcRelinkModule.OwnsDlcWorld(room.WorldId)
                        && room.NeedMatchTeammate
                        && P2PBridge.IsEnabled
                        && P2PBridge.IsConnected
                        && room.Members.Count < RelinkMaxRoomPlayers;

                    if (useP2PMatchmaking)
                    {
                        P2PBridge.JoinRelinkRecruit();
                        if (room.Members.Count == 1)
                            matchedRemoteListing = FindCompatibleRecruitListingLocked(room, relinkState);

                        if (matchedRemoteListing is null)
                        {
                            room.State = RoomStateMatch;
                            room.MatchmakingToken++;
                            matchmakingRoomId = room.RoomId;
                            matchmakingToken = room.MatchmakingToken;
                            EnqueueRoomBroadcastLocked(room, new DlcRoomStateNotify { State = RoomStateMatch }, deferredPushes);
                            room.IsRecruitPublished = true;
                            PublishRoomRecruitLocked(room, active: true);
                            BroadcastP2PRoomStateLocked(room);
                        }
                    }
                    else
                    {
                        room.State = RoomStateMatch;
                        EnqueueRoomBroadcastLocked(room, new DlcRoomStateNotify { State = RoomStateMatch }, deferredPushes);

                        // AscNet policy (missing-retail): immediately transition local/pre-made Relink room from Match into Vote/Prep stage.
                        if (DlcRelinkModule.OwnsDlcWorld(room.WorldId))
                        {
                            DlcRelinkModule.StartPrepAfterMatchLocked(session, room, deferredPushes);
                            BroadcastP2PRoomStateLocked(room);
                        }
                    }
                }
            }
        }

        if (errorCode != DlcRelinkModule.CodeSuccess)
        {
            session.SendResponse(new DlcMatchRoomResponse { Code = errorCode }, packet.Id);
            return;
        }

        // If a compatible P2P room was found, try joining it outside RoomLock.
        if (matchedRemoteListing is not null)
        {
            if (TryEnterRemoteRoom(session, matchedRemoteListing.HostPeerId, matchedRemoteListing.RoomId, recruitVersion: 0, out _, out DlcRoomData? joinedDto, out bool joinedStillMatching, out var joinPushes, out var postRoomDataPushes))
            {
                FlushPushes(joinPushes);
                SafeSendPush(session, new DlcRoomDataNotify { RoomData = joinedDto! });
                if (!joinedStillMatching)
                    SafeSendPush(session, new DlcMatchNotify { Code = DlcRelinkModule.CodeSuccess, RoomData = joinedDto });
                FlushPushes(postRoomDataPushes);
                session.SendResponse(new DlcMatchRoomResponse { Code = DlcRelinkModule.CodeSuccess }, packet.Id);
                return;
            }

            // Remote join failed/timed out: fall back to advertising our own room in Match state.
            lock (RoomLock)
            {
                var room = GetRoomForPlayerUnsafe(playerId);
                if (room is not null && !room.IsRemoteShadow && room.State == RoomStateNormal)
                {
                    room.State = RoomStateMatch;
                    room.MatchmakingToken++;
                    matchmakingRoomId = room.RoomId;
                    matchmakingToken = room.MatchmakingToken;
                    EnqueueRoomBroadcastLocked(room, new DlcRoomStateNotify { State = RoomStateMatch }, deferredPushes);
                    room.IsRecruitPublished = true;
                    PublishRoomRecruitLocked(room, active: true);
                    BroadcastP2PRoomStateLocked(room);
                }
            }
        }

        FlushPushes(deferredPushes);
        if (matchmakingRoomId is not null)
            ScheduleMatchmakingPoolTransition(session, matchmakingRoomId, matchmakingToken);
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
            else if (room.IsRemoteShadow)
            {
                if (room.LeaderId != playerId)
                    errorCode = DlcRelinkModule.CodeMatchPlayerNotLeader;
                else
                    SendGuestActionToHostLocked(room, "cancel_match", new { });
            }
            else if (room.State != RoomStateMatch)
            {
                errorCode = DlcRelinkModule.CodeMatchPlayerNotInMatchPool;
            }
            else
            {
                room.State = RoomStateNormal;
                room.MatchmakingToken++;
                ClearPrepState(room);
                if (room.IsRecruitPublished)
                {
                    room.IsRecruitPublished = false;
                    PublishRoomRecruitLocked(room, active: false);
                }
                EnqueueRoomBroadcastLocked(room, new DlcRoomStateNotify { State = RoomStateNormal }, deferredPushes);
                BroadcastP2PRoomStateLocked(room);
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
            else if (room.IsRemoteShadow)
            {
                if (room.LeaderId == playerId)
                    errorCode = DlcRelinkModule.CodeMatchPlayerStateError;
                else if (room.State != RoomStateNormal || room.PrepStage != DlcRelinkModule.PrepStageNone)
                    errorCode = DlcRelinkModule.CodeMatchRoomSucceedNotDoIt;
                else if (!SendGuestActionToHostLocked(room, "ready", new { }))
                    errorCode = DlcRelinkModule.CodeMatchRoomNotFound;
                else
                {
                    member.State = PlayerStateReady;
                    var dto = BuildRoomPlayerDtoLocked(room, member);
                    EnqueueRoomBroadcastLocked(room, new DlcPlayerSyncInfoNotify { PlayerInfoList = new List<DlcRoomPlayerData> { dto } }, deferredPushes);
                }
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
                BroadcastP2PRoomStateLocked(room);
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
    public static void HandleCancelReady(Session session, Packet.Request packet) =>
        HandleCancelReadyCore(session, packet.Id);

    private static void HandleCancelReadyCore(Session session, int packetId)
    {
        if (session.State is not SessionState.Authenticated { Context: var auth })
            return;
        long playerId = auth.Player.PlayerData.Id;
        int errorCode = DlcRelinkModule.CodeSuccess;
        var deferredPushes = new List<Action>();

        lock (RoomLock)
        {
            var room = GetRoomForPlayerUnsafe(playerId);
            var member = room?.Members.FirstOrDefault(m => m.PlayerId == playerId);
            if (room is not null && member is not null)
            {
                if (room.IsRemoteShadow)
                {
                    if (room.State != RoomStateNormal || room.PrepStage != DlcRelinkModule.PrepStageNone)
                        errorCode = DlcRelinkModule.CodeMatchRoomSucceedNotDoIt;
                    else if (!SendGuestActionToHostLocked(room, "cancel_ready", new { }))
                        errorCode = DlcRelinkModule.CodeMatchRoomNotFound;
                    else
                    {
                        member.State = PlayerStateNormal;
                        var dto = BuildRoomPlayerDtoLocked(room, member);
                        EnqueueRoomBroadcastLocked(room, new DlcPlayerSyncInfoNotify { PlayerInfoList = new List<DlcRoomPlayerData> { dto } }, deferredPushes);
                    }
                }
                else if (room.State != RoomStateNormal || room.PrepStage != DlcRelinkModule.PrepStageNone)
                {
                    errorCode = DlcRelinkModule.CodeMatchRoomSucceedNotDoIt;
                }
                else
                {
                    member.State = PlayerStateNormal;
                    var dto = BuildRoomPlayerDtoLocked(room, member);
                    EnqueueRoomBroadcastLocked(room, new DlcPlayerSyncInfoNotify { PlayerInfoList = new List<DlcRoomPlayerData> { dto } }, deferredPushes);
                    BroadcastP2PRoomStateLocked(room);
                }
            }
        }

        if (errorCode == DlcRelinkModule.CodeSuccess)
            FlushPushes(deferredPushes);

        if (packetId > 0)
            session.SendResponse(new DlcCancelReadyResponse { Code = errorCode }, packetId);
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
            else if (room.IsRemoteShadow)
            {
                SendGuestActionToHostLocked(room, "set_show_state", new { show_state = req.ShowState });
            }
            else
            {
                member.ShowState = req.ShowState;
                var dto = BuildRoomPlayerDtoLocked(room, member);
                EnqueueRoomBroadcastLocked(room, new DlcPlayerSyncInfoNotify { PlayerInfoList = new List<DlcRoomPlayerData> { dto } }, deferredPushes);
                BroadcastP2PRoomStateLocked(room);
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
            else if (room.IsRemoteShadow)
                SendGuestActionToHostLocked(room, "set_auto_match", new { auto_match = req.AutoMatch });
            else
            {
                room.AutoMatch = req.AutoMatch;
                EnqueueRoomBroadcastLocked(room, BuildInfoChangeNotify(room), deferredPushes);
                BroadcastP2PRoomStateLocked(room);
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
            else if (room.IsRemoteShadow)
                SendGuestActionToHostLocked(room, "set_ability_limit", new { ability_limit = Math.Max(0, req.AbilityLimit) });
            else
            {
                room.AbilityLimit = Math.Max(0, req.AbilityLimit);
                EnqueueRoomBroadcastLocked(room, BuildInfoChangeNotify(room), deferredPushes);
                if (room.IsRecruitPublished && room.State == RoomStateMatch && room.NeedMatchTeammate)
                    PublishRoomRecruitLocked(room, active: true);
                BroadcastP2PRoomStateLocked(room);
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
            else if (room.IsRemoteShadow)
            {
                SendGuestActionToHostLocked(room, "begin_select", new { });
            }
            else
            {
                member.State = PlayerStateSelect;
                var dto = BuildRoomPlayerDtoLocked(room, member);
                EnqueueRoomBroadcastLocked(room, new DlcPlayerSyncInfoNotify { PlayerInfoList = new List<DlcRoomPlayerData> { dto } }, deferredPushes);
                BroadcastP2PRoomStateLocked(room);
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
            else if (room.IsRemoteShadow)
            {
                SendGuestActionToHostLocked(room, "end_select", new { });
            }
            else
            {
                member.State = PlayerStateNormal;
                var dto = BuildRoomPlayerDtoLocked(room, member);
                EnqueueRoomBroadcastLocked(room, new DlcPlayerSyncInfoNotify { PlayerInfoList = new List<DlcRoomPlayerData> { dto } }, deferredPushes);
                BroadcastP2PRoomStateLocked(room);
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
                RefreshMemberSnapshot(member, session);
                var dto = BuildRoomPlayerDtoLocked(room, member);
                if (room.IsRemoteShadow)
                {
                    SendGuestActionToHostLocked(room, "select", new
                    {
                        character_id = req.CharacterId,
                        ability_score = member.TotalAbilityScore,
                        final_ranking_id = member.FinalRankingId,
                        player_data = dto
                    });
                }
                else
                {
                    EnqueueRoomBroadcastLocked(room, new DlcPlayerSyncInfoNotify { PlayerInfoList = new List<DlcRoomPlayerData> { dto } }, deferredPushes);
                    BroadcastP2PRoomStateLocked(room);
                }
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
            else if (room.IsRemoteShadow)
                SendGuestActionToHostLocked(room, "change_leader", new { target_wire_uid = MapLocalIdToWireUid(req.PlayerId, playerId) });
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
                    BroadcastP2PRoomStateLocked(room);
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
            else if (room.IsRemoteShadow)
                SendGuestActionToHostLocked(room, "kick", new { target_wire_uid = MapLocalIdToWireUid(req.PlayerId, playerId) });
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

        // Route to remote P2P Host when targeting another peer's room (outside RoomLock to avoid blocking lock during RPC wait).
        if (!req.IsRejoin
            && P2PBridge.IsEnabled
            && P2PBridge.IsConnected
            && TryResolveRemoteHostTarget(req.RoomId, req.NodeId, out string remoteHostPeer, out string remoteRoomId))
        {
            int switchErr;
            lock (RoomLock)
                TryValidateCanLeaveCurrentRoomForSwitchLocked(playerId, $"shadow:{remoteHostPeer}:{remoteRoomId}", out switchErr);
            if (switchErr != DlcRelinkModule.CodeSuccess)
            {
                session.SendResponse(new DlcEnterTargetRoomResponse { Code = switchErr }, packet.Id);
                return;
            }
            if (TryEnterRemoteRoom(session, remoteHostPeer, remoteRoomId, req.RecruitVersion, out int remoteErr, out DlcRoomData? remoteDto, out _, out var remotePushes, out var postRoomDataPushes))
            {
                FlushPushes(remotePushes);
                session.SendResponse(new DlcEnterTargetRoomResponse
                {
                    Code = DlcRelinkModule.CodeSuccess,
                    RoomData = remoteDto
                }, packet.Id);
                FlushPushes(postRoomDataPushes);
                return;
            }
            session.SendResponse(new DlcEnterTargetRoomResponse { Code = remoteErr }, packet.Id);
            return;
        }

        int errorCode = DlcRelinkModule.CodeSuccess;
        DlcRoomData? roomDto = null;
        var deferredPushes = new List<Action>();
        var postResponsePushes = new List<Action>();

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
                else if (!TryValidateCanLeaveCurrentRoomForSwitchLocked(playerId, targetRoom.RoomId, out int switchErr))
                {
                    errorCode = switchErr;
                }
                else if (targetRoom.State == RoomStateFight)
                {
                    errorCode = DlcRelinkModule.CodeMatchRoomInFight;
                }
                else if ((targetRoom.State != RoomStateNormal && !(targetRoom.State == RoomStateMatch && targetRoom.NeedMatchTeammate))
                         || targetRoom.PrepStage != DlcRelinkModule.PrepStageNone)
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
                    bool wasInDifferentRoom = PlayerRoomIndex.TryGetValue(playerId, out string? prevRoomKey)
                        && !string.Equals(prevRoomKey, targetRoom.RoomId, StringComparison.Ordinal);
                    bool wasInMatchState = wasInDifferentRoom
                        && prevRoomKey is not null
                        && Rooms.TryGetValue(prevRoomKey, out var prevRoom)
                        && prevRoom.State == RoomStateMatch;
                    RemovePlayerFromCurrentRoomLocked(playerId, notifySelfKickCode: 0, deferredPushes);
                    // Close UiDlcRelinkMatching via Normal state transition before clearing old XDlcRoomModel silently.
                    if (wasInMatchState)
                        deferredPushes.Add(() => SafeSendPush(session, new DlcRoomStateNotify { State = RoomStateNormal }));
                    // DlcRoomRemoveNotify clears client XDlcRoomModel silently without OnKickOut/CreateActivityRoom or UI close.
                    if (wasInDifferentRoom)
                        deferredPushes.Add(() => SafeSendPush(session, new DlcRoomRemoveNotify()));

                    var existingSessions = targetRoom.Members.Select(m => m.Session).ToList();
                    var member = new DlcRoomMember
                    {
                        PlayerId = playerId,
                        PeerId = P2PBridge.NodeId ?? string.Empty,
                        WireUid = P2PBridge.SyntheticUid > 0 ? P2PBridge.SyntheticUid : (uint)Math.Clamp(playerId, 1, uint.MaxValue),
                        State = targetRoom.State == RoomStateMatch ? PlayerStateReady : PlayerStateNormal,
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
                            int otherRank = other.Session?.player is { } otherPlayer
                                ? DlcRelinkModule.EnsureState(otherPlayer, DlcRelinkModule.Clock(), out _).FinalRankingId
                                : other.FinalRankingId;
                            if (otherRank != joinRank || joinRank <= 0)
                            {
                                targetRoom.FinalRankingExactMatch = false;
                                clearedExactMatch = true;
                                break;
                            }
                        }
                    }

                    var joinedDto = BuildRoomPlayerDtoLocked(targetRoom, member);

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
                        }, deferredPushes, excludePlayerId: playerId);
                    }
                    if (targetRoom.State == RoomStateMatch && targetRoom.Members.Count >= RelinkMaxRoomPlayers)
                    {
                        var hostSessionForPrep = targetRoom.Members.FirstOrDefault(m => m.Session is not null)?.Session;
                        if (hostSessionForPrep is not null)
                        {
                            targetRoom.MatchmakingToken++;
                            if (targetRoom.IsRecruitPublished)
                            {
                                targetRoom.IsRecruitPublished = false;
                                PublishRoomRecruitLocked(targetRoom, active: false);
                            }
                            DlcRelinkModule.StartPrepAfterMatchLocked(hostSessionForPrep, targetRoom, deferredPushes, excludePlayerId: playerId);
                            EnqueueInitialPrepNotifiesLocked(session, targetRoom, postResponsePushes);
                        }
                    }
                    else if (targetRoom.IsRecruitPublished)
                    {
                        PublishRoomRecruitLocked(targetRoom, active: targetRoom.Members.Count < RelinkMaxRoomPlayers);
                    }

                    roomDto = BuildRoomDataDtoLocked(targetRoom);
                    // _SetRoomData resets client IsMatching=false; deliver Normal->Match transition after response so UiDlcRelinkMatching opens.
                    if (targetRoom.State == RoomStateMatch)
                    {
                        roomDto.State = RoomStateNormal;
                        postResponsePushes.Add(() => SafeSendPush(session, new DlcRoomStateNotify { State = RoomStateMatch }));
                    }
                    BroadcastP2PRoomStateLocked(targetRoom, clearedExactMatch
                        ? new P2PRelinkRoomEventWire { Kind = "exact_match_changed", BoolValue = false, IntValue = 3 }
                        : null);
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
        FlushPushes(postResponsePushes);
    }

    [RequestPacketHandler("DlcEnterWorldRequest")]
    public static void HandleEnterWorld(Session session, Packet.Request packet)
    {
        long playerId = session.player.PlayerData.Id;
        int errorCode = DlcRelinkModule.CodeSuccess;
        var deferredPushes = new List<Action>();
        DlcRoomFightLaunchSpec? launchSpec = null;

        lock (RoomLock)
        {
            var room = GetRoomForPlayerUnsafe(playerId);
            if (room is null)
                errorCode = DlcRelinkModule.CodeMatchPlayerNotInRoom;
            else if (room.IsRemoteShadow || room.LeaderId != playerId)
                errorCode = DlcRelinkModule.CodeMatchPlayerNotLeader;
            else if (room.State == RoomStateFight)
                errorCode = DlcRelinkModule.CodeMatchRoomInFight;
            else
            {
                room.PrepLaunchToken++;
                room.MatchmakingToken++;
                room.State = RoomStateFight;
                if (room.IsRecruitPublished)
                {
                    room.IsRecruitPublished = false;
                    PublishRoomRecruitLocked(room, active: false);
                }
                EnqueueRoomBroadcastLocked(room, new DlcRoomStateNotify { State = RoomStateFight }, deferredPushes);
                BroadcastP2PRoomStateLocked(room);
                if (DlcRelinkModule.OwnsDlcWorld(room.WorldId) && OnRoomReadyToLaunchFight is not null)
                    launchSpec = BuildFightLaunchSpecLocked(room);
            }
        }

        if (errorCode != DlcRelinkModule.CodeSuccess)
        {
            session.SendResponse(new DlcEnterWorldResponse { Code = errorCode }, packet.Id);
            return;
        }

        FlushPushes(deferredPushes);
        session.SendResponse(new DlcEnterWorldResponse { Code = DlcRelinkModule.CodeSuccess }, packet.Id);
        if (launchSpec is not null)
            OnRoomReadyToLaunchFight?.Invoke(launchSpec);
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
            else if (room.LeaderId != playerId || room.IsRemoteShadow)
                errorCode = DlcRelinkModule.CodeMatchPlayerNotLeader;
            else
            {
                room.WorldId = req.Id;
                room.LevelId = req.LevelId;
                EnqueueRoomBroadcastLocked(room, BuildInfoChangeNotify(room), deferredPushes);
                BroadcastP2PRoomStateLocked(room);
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
        HandleAddLikeCore(session, req);
    }

    private static void HandleAddLikeCore(Session session, DlcAddLikeRequest req)
    {
        if (session.State is not SessionState.Authenticated { Context: var auth })
            return;
        long playerId = auth.Player.PlayerData.Id;
        var deferredPushes = new List<Action>();
        lock (RoomLock)
        {
            var room = GetRoomForPlayerUnsafe(playerId);
            if (room is null || req.PlayerId <= 0)
                return;
            if (room.IsRemoteShadow)
            {
                SendGuestActionToHostLocked(room, "add_like", new { target_wire_uid = MapLocalIdToWireUid(req.PlayerId, playerId) });
                return;
            }
            EnqueueRoomBroadcastLocked(room, new DlcAddLikeNotify
            {
                FromPlayerId = playerId,
                ToPlayerId = req.PlayerId
            }, deferredPushes);
            BroadcastP2PRoomStateLocked(room, new P2PRelinkRoomEventWire
            {
                Kind = "add_like",
                FromWireUid = ResolveWireUidForMemberLocked(room, playerId),
                TargetWireUid = ResolveWireUidForMemberLocked(room, req.PlayerId)
            });
        }
        FlushPushes(deferredPushes);
    }

    [RequestPacketHandler("DlcUpdateLoadProcessRequest")]
    public static void HandleUpdateLoadProcess(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcUpdateLoadProcessRequest>();
        HandleUpdateLoadProcessCore(session, req);
    }

    internal static bool TryHandleClientPush(Session session, Packet.Push push)
    {
        if (string.Equals(push.Name, nameof(DlcCancelReadyRequest), StringComparison.Ordinal))
        {
            HandleCancelReadyCore(session, packetId: 0);
            return true;
        }
        if (string.Equals(push.Name, nameof(DlcAddLikeRequest), StringComparison.Ordinal))
        {
            if (push.Content is { Length: > 0 })
            {
                try
                {
                    var req = MessagePackSerializer.Deserialize<DlcAddLikeRequest>(push.Content, Packet.InboundOptions);
                    if (req is not null)
                        HandleAddLikeCore(session, req);
                }
                catch (MessagePackSerializationException)
                {
                }
            }
            return true;
        }
        if (!string.Equals(push.Name, nameof(DlcUpdateLoadProcessRequest), StringComparison.Ordinal))
            return false;
        if (push.Content is not { Length: > 0 })
            return true;
        try
        {
            var req = MessagePackSerializer.Deserialize<DlcUpdateLoadProcessRequest>(push.Content, Packet.InboundOptions)
                ?? new DlcUpdateLoadProcessRequest { Process = 0 };
            HandleUpdateLoadProcessCore(session, req);
        }
        catch (MessagePackSerializationException)
        {
        }
        return true;
    }

    private static void HandleUpdateLoadProcessCore(Session session, DlcUpdateLoadProcessRequest req)
    {
        if (session.State is not SessionState.Authenticated { Context: var auth })
            return;
        long playerId = auth.Player.PlayerData.Id;
        int process = Math.Clamp(req.Process, 0, 100);
        var deferredPushes = new List<Action>();
        lock (RoomLock)
        {
            var room = GetRoomForPlayerUnsafe(playerId);
            if (room is null)
                return;
            if (room.IsRemoteShadow)
            {
                SendGuestActionToHostLocked(room, "load_process", new { process });
                return;
            }
            EnqueueRoomBroadcastLocked(room, new DlcRefreshLoadProcessNotify
            {
                PlayerId = playerId,
                Process = process
            }, deferredPushes);
            BroadcastP2PRoomStateLocked(room, new P2PRelinkRoomEventWire
            {
                Kind = "load_process",
                FromWireUid = ResolveWireUidForMemberLocked(room, playerId),
                IntValue = process
            });
        }
        FlushPushes(deferredPushes);
    }

    internal static DlcRoomInfoChangeNotify BuildInfoChangeNotify(DlcRoomInstance room) => new()
    {
        WorldId = room.WorldId,
        LevelId = room.LevelId,
        AutoMatch = room.AutoMatch,
        AbilityLimit = room.AbilityLimit
    };

    // ---- Phase 2/3 Room -> Fight Launch Hook ----

    internal static void SchedulePrepLaunchLocked(DlcRoomInstance room)
    {
        if (room.IsRemoteShadow || !DlcRelinkModule.OwnsDlcWorld(room.WorldId))
            return;
        long token = ++room.PrepLaunchToken;
        if (OnRoomReadyToLaunchFight is null)
            return;

        long nowUnix = DlcRelinkModule.Clock().ToUnixTimeSeconds();
        int delayMs = AutoLaunchDelayMsOverride ?? (int)Math.Clamp((room.PrepEndTime - nowUnix) * 1000L, 0L, 60_000L);
        string roomId = room.RoomId;
        _ = Task.Run(async () =>
        {
            if (delayMs > 0)
                await Task.Delay(delayMs).ConfigureAwait(false);
            TryLaunchFightForRoom(roomId, expectedPrepToken: token);
        });
    }

    /// <summary>Synchronously launches the fight from a Relink room in Prep/Lock state (test seam &amp; manual trigger).</summary>
    public static bool TriggerPrepLaunchNow(string roomId) =>
        TryLaunchFightForRoom(roomId, expectedPrepToken: null);

    private static bool TryLaunchFightForRoom(string roomId, long? expectedPrepToken)
    {
        DlcRoomFightLaunchSpec? spec;
        var deferredPushes = new List<Action>();

        lock (RoomLock)
        {
            if (!Rooms.TryGetValue(roomId, out var room) || room.IsRemoteShadow)
                return false;
            if (expectedPrepToken.HasValue && room.PrepLaunchToken != expectedPrepToken.Value)
                return false;
            if (room.State == RoomStateFight || room.Members.Count == 0)
                return false;
            if (OnRoomReadyToLaunchFight is null)
                return false;

            room.PrepLaunchToken++;
            room.MatchmakingToken++;
            room.State = RoomStateFight;
            if (room.IsRecruitPublished)
            {
                room.IsRecruitPublished = false;
                PublishRoomRecruitLocked(room, active: false);
            }
            EnqueueRoomBroadcastLocked(room, new DlcRoomStateNotify { State = RoomStateFight }, deferredPushes);
            BroadcastP2PRoomStateLocked(room);
            spec = BuildFightLaunchSpecLocked(room);
        }

        FlushPushes(deferredPushes);
        OnRoomReadyToLaunchFight?.Invoke(spec);
        return true;
    }

    private static DlcRoomFightLaunchSpec BuildFightLaunchSpecLocked(DlcRoomInstance room)
    {
        string fightId = $"relink-fight-{room.RoomId}-{Interlocked.Increment(ref _nextFightSeq)}";
        int levelId = room.LevelId;
        if (room.SubMode == DlcRelinkModule.RoomSubModeRank && room.FinalRankingNodes.Count > 0)
        {
            var firstStage = room.FinalRankingNodes.OrderBy(n => n.OrderIndex).FirstOrDefault(n => n.LevelId > 0);
            if (firstStage is not null)
                levelId = firstStage.LevelId;
        }
        else if (levelId <= 0 && room.PreferredLevelIds.Count > 0)
        {
            levelId = room.PreferredLevelIds[0];
        }

        // Host local member is strictly ControllerId 1; remaining members take 2..3 in deterministic order.
        var orderedMembers = room.Members
            .OrderByDescending(m => m.Session is not null && m.PlayerId == room.LeaderId)
            .ThenByDescending(m => m.Session is not null)
            .ThenBy(m => m.PlayerId)
            .Take(RelinkMaxRoomPlayers)
            .ToList();

        var participants = new List<DlcRoomFightParticipant>(orderedMembers.Count);
        for (int i = 0; i < orderedMembers.Count; i++)
        {
            var m = orderedMembers[i];
            participants.Add(new DlcRoomFightParticipant
            {
                PlayerId = m.PlayerId,
                ControllerId = (byte)(i + 1),
                PeerId = !string.IsNullOrEmpty(m.PeerId) ? m.PeerId : (m.Session is not null ? (P2PBridge.NodeId ?? string.Empty) : string.Empty),
                WireUid = ResolveWireUidForMemberLocked(room, m.PlayerId),
                IsLocal = m.Session is not null,
                MainSession = m.Session,
                PlayerData = BuildRoomPlayerDtoLocked(room, m)
            });
        }

        string targetRoomId = room.RoomId;
        return new DlcRoomFightLaunchSpec
        {
            RoomId = targetRoomId,
            FightId = fightId,
            WorldId = room.WorldId,
            LevelId = levelId,
            SubMode = room.SubMode,
            ChallengeRankId = room.ChallengeRankId,
            FinalRankingNodes = room.FinalRankingNodes
                .Select(n => new DlcRelinkFinalRankingNode { NodeId = n.NodeId, LevelId = n.LevelId, OrderIndex = n.OrderIndex })
                .ToList(),
            HostPeerId = !string.IsNullOrEmpty(room.HostPeerId) ? room.HostPeerId : (P2PBridge.NodeId ?? string.Empty),
            Participants = participants,
            OnFightFinished = info => OnFightFinishedCallback(targetRoomId, info)
        };
    }

    private static void OnFightFinishedCallback(string roomId, DlcRoomFightFinishedInfo info)
    {
        var deferredPushes = new List<Action>();
        lock (RoomLock)
        {
            if (!Rooms.TryGetValue(roomId, out var room) || room.IsRemoteShadow)
                return;
            room.State = RoomStateNormal;
            ClearPrepState(room);
            foreach (var m in room.Members)
            {
                m.State = PlayerStateNormal;
                m.ShowState = PlayerShowStateNormal;
            }
            var rebuiltDto = BuildRoomDataDtoLocked(room);
            EnqueueRoomBroadcastLocked(room, new DlcRebuildRoomAfterFight { RoomData = rebuiltDto }, deferredPushes);
            BroadcastP2PRoomStateLocked(room, new P2PRelinkRoomEventWire { Kind = "rebuild_after_fight" });
        }
        FlushPushes(deferredPushes);
    }

    /// <summary>
    /// Detaches a retreating non-leader Guest from an in-progress fight room without dissolving the Host's room,
    /// and pushes <see cref="DlcRoomRemoveNotify"/> so the Guest's ForceExit settlement screen cleanly creates a new room on Next.
    /// </summary>
    internal static void OnGuestLeftFightEarly(long playerId, string roomId)
    {
        var deferredPushes = new List<Action>();
        lock (RoomLock)
        {
            if (!PlayerRoomIndex.TryGetValue(playerId, out string? currentRoomKey))
                return;
            if (!Rooms.TryGetValue(currentRoomKey, out var room))
                return;
            if (!string.IsNullOrEmpty(roomId) && !string.Equals(room.RoomId, roomId, StringComparison.Ordinal))
                return;
            if (room.State != RoomStateFight)
                return;
            if (!room.IsRemoteShadow && room.LeaderId == playerId)
                return;

            Session? leavingSession = room.Members.FirstOrDefault(m => m.PlayerId == playerId)?.Session;
            RemovePlayerFromCurrentRoomLocked(playerId, notifySelfKickCode: 0, deferredPushes);
            if (leavingSession is not null)
            {
                var s = leavingSession;
                deferredPushes.Add(() => SafeSendPush(s, new DlcRoomRemoveNotify()));
            }
        }
        FlushPushes(deferredPushes);
    }

    // ---- Host-Authoritative P2P Room Replication, Recruit Gossip & Direct PQ RPC Handlers ----

    private static uint MapLocalIdToWireUid(long localOrWireId, long localSessionPlayerId) =>
        localOrWireId == localSessionPlayerId && P2PBridge.SyntheticUid > 0
            ? P2PBridge.SyntheticUid
            : (uint)Math.Clamp(localOrWireId, 0, uint.MaxValue);

    private static long MapWireUidToLocalId(uint wireUid, long localSessionPlayerId) =>
        P2PBridge.SyntheticUid > 0 && wireUid == P2PBridge.SyntheticUid
            ? localSessionPlayerId
            : wireUid;

    internal static uint ResolveWireUidForMemberLocked(DlcRoomInstance room, long playerId)
    {
        var member = room.Members.FirstOrDefault(m => m.PlayerId == playerId);
        if (member is null)
            return (uint)Math.Clamp(playerId, 0, uint.MaxValue);
        if (member.Session is not null && P2PBridge.SyntheticUid > 0)
        {
            member.WireUid = P2PBridge.SyntheticUid;
            return P2PBridge.SyntheticUid;
        }
        if (member.WireUid > 0)
            return member.WireUid;
        return (uint)Math.Clamp(playerId, 1, uint.MaxValue);
    }

    private static long ResolveMemberPlayerIdByWireUidLocked(DlcRoomInstance room, uint wireUid)
    {
        var member = room.Members.FirstOrDefault(m => ResolveWireUidForMemberLocked(room, m.PlayerId) == wireUid);
        return member?.PlayerId ?? wireUid;
    }

    private static void SyncRoomWatchersLocked(DlcRoomInstance room)
    {
        if (room.IsRemoteShadow)
            return;
        List<string> remotePeers = room.Members
            .Where(m => m.IsRemote && P2PBridge.IsValidNodeId(m.PeerId))
            .Select(m => m.PeerId)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (remotePeers.Count > 0)
            P2PBridge.WatchRelinkRoom(room.RoomId, remotePeers);
        else
            P2PBridge.UnwatchRelinkRoom(room.RoomId);
    }

    internal static void PublishRoomRecruitLocked(DlcRoomInstance room, bool active)
    {
        if (!P2PBridge.IsEnabled || !P2PBridge.IsConnected || room.IsRemoteShadow || !DlcRelinkModule.OwnsDlcWorld(room.WorldId))
            return;
        string hostPeerId = !string.IsNullOrEmpty(room.HostPeerId) ? room.HostPeerId : (P2PBridge.NodeId ?? string.Empty);
        if (string.IsNullOrEmpty(hostPeerId))
            return;

        var hostMember = room.Members.FirstOrDefault(m => m.Session is not null) ?? room.Members.FirstOrDefault();
        if (hostMember?.Session is not null)
            RefreshMemberSnapshot(hostMember, hostMember.Session);
        int hostRankId = hostMember?.FinalRankingId ?? 1;
        string hostName = hostMember?.CachedName ?? string.Empty;
        bool effectiveActive = active
            && room.State == RoomStateMatch
            && room.NeedMatchTeammate
            && room.Members.Count > 0
            && room.Members.Count < RelinkMaxRoomPlayers;

        P2PBridge.PublishRelinkRecruit(new P2PRelinkRecruitListing
        {
            HostPeerId = hostPeerId,
            RoomId = room.RoomId,
            WorldId = room.WorldId,
            SubMode = room.SubMode,
            PreferredLevels = new List<int>(room.PreferredLevelIds),
            MemberCount = effectiveActive ? room.Members.Count : 0,
            MaxMembers = RelinkMaxRoomPlayers,
            AbilityLimit = room.AbilityLimit,
            NeedMatchTeammate = room.NeedMatchTeammate,
            FinalRankingExactMatch = room.FinalRankingExactMatch,
            HostRankId = hostRankId,
            HostName = hostName,
            Active = effectiveActive,
            UpdatedAt = DlcRelinkModule.Clock().ToUnixTimeSeconds()
        });
    }

    internal static bool SendGuestActionToHostLocked(DlcRoomInstance room, string action, object payload)
    {
        if (!room.IsRemoteShadow || string.IsNullOrEmpty(room.HostPeerId))
            return false;
        string json = JsonConvert.SerializeObject(payload, CompactWireJsonSettings);
        return P2PBridge.SendRelinkRoomAction(room.HostPeerId, room.RoomId, action, json);
    }

    internal static void BroadcastP2PRoomStateLocked(DlcRoomInstance room, P2PRelinkRoomEventWire? ev = null, string? excludePeerId = null)
    {
        if (room.IsRemoteShadow || !P2PBridge.IsEnabled || !P2PBridge.IsConnected)
            return;
        var remoteMembers = room.Members.Where(m => m.IsRemote).ToList();
        if (remoteMembers.Count == 0)
            return;

        long seq = ++room.StateSeq;
        string json = SerializeRelinkWireSnapshotLocked(room, ev);
        foreach (var remote in remoteMembers)
        {
            if (!string.IsNullOrEmpty(excludePeerId) && string.Equals(remote.PeerId, excludePeerId, StringComparison.OrdinalIgnoreCase))
                continue;
            P2PBridge.SendRelinkRoomState(remote.PeerId, room.RoomId, seq, isDelta: false, json);
        }
    }

    private static void SendTargetedP2PRoomStateLocked(DlcRoomInstance room, string targetPeerId)
    {
        if (room.IsRemoteShadow || !P2PBridge.IsEnabled || !P2PBridge.IsConnected || string.IsNullOrEmpty(targetPeerId))
            return;
        long seq = ++room.StateSeq;
        string json = SerializeRelinkWireSnapshotLocked(room);
        P2PBridge.SendRelinkRoomState(targetPeerId, room.RoomId, seq, isDelta: false, json);
    }

    internal static string SerializeRelinkWireSnapshotLocked(DlcRoomInstance room, P2PRelinkRoomEventWire? ev = null) =>
        SerializeSnapshotWithinBudget(BuildWireSnapshotLocked(room, ev));

    internal static string SerializeSnapshotWithinBudget(P2PRelinkRoomSnapshotWire snap, int maxUtf8Bytes = SafeMaxRelinkWirePayloadBytes)
    {
        string json = JsonConvert.SerializeObject(snap, CompactWireJsonSettings);
        if (Encoding.UTF8.GetByteCount(json) <= maxUtf8Bytes)
            return json;

        // Progressive compaction on fresh WorldNpcData copies so 3-player rooms with large equip/talent
        // trees never exceed the P2P direct plaintext budget or silently drop state broadcasts.
        var compacted = CloneSnapshotWithWorldNpcCopy(snap, stripSecondaryAndBitmap: true, stripAttributeSlots: false, stripEquipsAndTalents: false);
        json = JsonConvert.SerializeObject(compacted, CompactWireJsonSettings);
        if (Encoding.UTF8.GetByteCount(json) <= maxUtf8Bytes)
            return json;

        compacted = CloneSnapshotWithWorldNpcCopy(snap, stripSecondaryAndBitmap: true, stripAttributeSlots: true, stripEquipsAndTalents: false);
        json = JsonConvert.SerializeObject(compacted, CompactWireJsonSettings);
        if (Encoding.UTF8.GetByteCount(json) <= maxUtf8Bytes)
            return json;

        compacted = CloneSnapshotWithWorldNpcCopy(snap, stripSecondaryAndBitmap: true, stripAttributeSlots: true, stripEquipsAndTalents: true);
        return JsonConvert.SerializeObject(compacted, CompactWireJsonSettings);
    }

    private static P2PRelinkRoomSnapshotWire CloneSnapshotWithWorldNpcCopy(
        P2PRelinkRoomSnapshotWire src,
        bool stripSecondaryAndBitmap,
        bool stripAttributeSlots,
        bool stripEquipsAndTalents)
    {
        var copy = new P2PRelinkRoomSnapshotWire
        {
            RoomId = src.RoomId,
            HostPeerId = src.HostPeerId,
            WorldId = src.WorldId,
            LevelId = src.LevelId,
            IsOnline = src.IsOnline,
            AutoMatch = src.AutoMatch,
            State = src.State,
            AbilityLimit = src.AbilityLimit,
            SubMode = src.SubMode,
            PreferredLevelIds = src.PreferredLevelIds,
            FinalRankingExactMatch = src.FinalRankingExactMatch,
            NeedMatchTeammate = src.NeedMatchTeammate,
            LeaderWireUid = src.LeaderWireUid,
            OriginalLeaderWireUid = src.OriginalLeaderWireUid,
            PrepStage = src.PrepStage,
            PrepStartTime = src.PrepStartTime,
            LockTime = src.LockTime,
            PrepEndTime = src.PrepEndTime,
            VoteStartTime = src.VoteStartTime,
            ChallengeRankId = src.ChallengeRankId,
            FinalRankingNodes = src.FinalRankingNodes,
            ConfirmedWireUids = src.ConfirmedWireUids,
            StateSeq = src.StateSeq,
            HostNowUnix = src.HostNowUnix,
            Event = src.Event,
            Members = new List<P2PRelinkRoomMemberWire>(src.Members.Count)
        };

        foreach (var wm in src.Members)
        {
            DlcRoomPlayerData? pd = wm.PlayerData is null ? null : new DlcRoomPlayerData
            {
                Id = wm.PlayerData.Id,
                Name = wm.PlayerData.Name,
                State = wm.PlayerData.State,
                ShowState = wm.PlayerData.ShowState,
                Leader = wm.PlayerData.Leader,
                Level = wm.PlayerData.Level,
                HeadPortraitId = wm.PlayerData.HeadPortraitId,
                HeadFrameId = wm.PlayerData.HeadFrameId,
                OriginalLeaderId = wm.PlayerData.OriginalLeaderId,
                WorldNpcData = CompactWorldNpcData(wm.PlayerData.WorldNpcData, stripSecondaryAndBitmap, stripAttributeSlots, stripEquipsAndTalents)
            };
            copy.Members.Add(new P2PRelinkRoomMemberWire
            {
                PeerId = wm.PeerId,
                WireUid = wm.WireUid,
                State = wm.State,
                ShowState = wm.ShowState,
                CharacterId = wm.CharacterId,
                FinalRankingId = wm.FinalRankingId,
                AbilityScore = wm.AbilityScore,
                PlayerData = pd
            });
        }

        return copy;
    }

    private static DlcRoomWorldNpcData CompactWorldNpcData(
        DlcRoomWorldNpcData? src,
        bool stripSecondaryAndBitmap,
        bool stripAttributeSlots,
        bool stripEquipsAndTalents)
    {
        if (src is null)
            return new DlcRoomWorldNpcData();

        var equips = new Dictionary<int, DlcRelinkEquipData>();
        if (!stripEquipsAndTalents && src.RelinkEquips is not null)
        {
            foreach (var (slot, eq) in src.RelinkEquips)
            {
                if (eq is null)
                    continue;
                var eqCopy = new DlcRelinkEquipData
                {
                    Uid = eq.Uid,
                    IsLocked = eq.IsLocked,
                    IsDiscarded = eq.IsDiscarded,
                    TemplateId = eq.TemplateId,
                    EquipAbility = eq.EquipAbility,
                    MainFactors = (eq.MainFactors ?? [])
                        .Select(f => CompactEquipAttr(f, stripSecondaryAndBitmap))
                        .ToList()
                };
                if (!stripAttributeSlots && eq.AttributeSlots is not null)
                {
                    foreach (var (attrSlotId, attrSlot) in eq.AttributeSlots)
                    {
                        if (attrSlot is null)
                            continue;
                        eqCopy.AttributeSlots[attrSlotId] = new DlcRelinkEquipAttributeSlot
                        {
                            Attributes = (attrSlot.Attributes ?? [])
                                .Select(f => CompactEquipAttr(f, stripSecondaryAndBitmap))
                                .ToList()
                        };
                    }
                }
                equips[slot] = eqCopy;
            }
        }

        DlcRelinkTalentTreeData? treeCopy = null;
        if (!stripEquipsAndTalents && src.TalentTreeData is not null)
        {
            treeCopy = new DlcRelinkTalentTreeData
            {
                TreeId = src.TalentTreeData.TreeId,
                UsedTalentPoints = src.TalentTreeData.UsedTalentPoints
            };
            if (src.TalentTreeData.Talents is not null)
            {
                foreach (var (tid, t) in src.TalentTreeData.Talents)
                {
                    if (t is null)
                        continue;
                    treeCopy.Talents[tid] = new DlcRelinkTalentData
                    {
                        TalentId = t.TalentId,
                        Level = t.Level,
                        State = t.State,
                        UsedPoints = t.UsedPoints,
                        PaidCostBitmap = stripSecondaryAndBitmap ? null : t.PaidCostBitmap
                    };
                }
            }
        }

        return new DlcRoomWorldNpcData
        {
            Id = src.Id,
            Level = src.Level,
            Character = src.Character ?? new DlcRoomCharacterBrief(),
            MagicId2Level = src.MagicId2Level is { Count: > 0 }
                ? new Dictionary<int, int>(src.MagicId2Level)
                : new Dictionary<int, int>(),
            RelinkEquips = equips,
            RelinkEquLevel = src.RelinkEquLevel,
            RelinkTalentScore = src.RelinkTalentScore,
            TalentTreeData = treeCopy,
            FinalRankingId = src.FinalRankingId,
            FinalRankingScore = src.FinalRankingScore
        };
    }

    private static DlcRelinkEquipAttribute CompactEquipAttr(DlcRelinkEquipAttribute src, bool stripSecondary) => new()
    {
        FactorId = src.FactorId,
        Level = src.Level,
        EquipTemplate = src.EquipTemplate,
        IsActive = src.IsActive,
        SecondFactors = stripSecondary
            ? new List<DlcRelinkEquipAttribute>()
            : (src.SecondFactors ?? []).Select(f => CompactEquipAttr(f, false)).ToList()
    };

    private static P2PRelinkRoomSnapshotWire BuildWireSnapshotLocked(DlcRoomInstance room, P2PRelinkRoomEventWire? ev = null)
    {
        var snap = new P2PRelinkRoomSnapshotWire
        {
            RoomId = room.RoomId,
            HostPeerId = !string.IsNullOrEmpty(room.HostPeerId) ? room.HostPeerId : (P2PBridge.NodeId ?? string.Empty),
            WorldId = room.WorldId,
            LevelId = room.LevelId,
            IsOnline = room.IsOnline,
            AutoMatch = room.AutoMatch,
            State = room.State,
            AbilityLimit = room.AbilityLimit,
            SubMode = room.SubMode,
            PreferredLevelIds = new List<int>(room.PreferredLevelIds),
            FinalRankingExactMatch = room.FinalRankingExactMatch,
            NeedMatchTeammate = room.NeedMatchTeammate,
            LeaderWireUid = ResolveWireUidForMemberLocked(room, room.LeaderId),
            OriginalLeaderWireUid = ResolveWireUidForMemberLocked(room, room.OriginalLeaderId),
            PrepStage = room.PrepStage,
            PrepStartTime = room.PrepStartTime,
            LockTime = room.LockTime,
            PrepEndTime = room.PrepEndTime,
            VoteStartTime = room.VoteStartTime,
            ChallengeRankId = room.ChallengeRankId,
            FinalRankingNodes = room.FinalRankingNodes
                .Select(n => new DlcRelinkFinalRankingNode { NodeId = n.NodeId, LevelId = n.LevelId, OrderIndex = n.OrderIndex })
                .ToList(),
            ConfirmedWireUids = room.ConfirmedPlayerIds
                .Select(id => ResolveWireUidForMemberLocked(room, id))
                .OrderBy(u => u)
                .ToList(),
            StateSeq = room.StateSeq,
            HostNowUnix = DlcRelinkModule.Clock().ToUnixTimeSeconds(),
            Event = ev
        };

        foreach (var m in room.Members)
        {
            uint wireUid = ResolveWireUidForMemberLocked(room, m.PlayerId);
            var dto = BuildRoomPlayerDtoLocked(room, m);
            dto.Id = wireUid;
            dto.OriginalLeaderId = snap.OriginalLeaderWireUid;
            snap.Members.Add(new P2PRelinkRoomMemberWire
            {
                PeerId = !string.IsNullOrEmpty(m.PeerId) ? m.PeerId : (P2PBridge.NodeId ?? string.Empty),
                WireUid = wireUid,
                State = m.State,
                ShowState = m.ShowState,
                CharacterId = m.CharacterId,
                FinalRankingId = m.FinalRankingId,
                AbilityScore = m.TotalAbilityScore,
                PlayerData = dto
            });
        }

        return snap;
    }

    private static P2PRelinkRecruitListing? FindCompatibleRecruitListingLocked(DlcRoomInstance room, PlayerDlcRelinkState relinkState)
    {
        long now = DlcRelinkModule.Clock().ToUnixTimeSeconds();
        int abilityScore = DlcRelinkModule.GetCharacterTotalScore(relinkState, relinkState.FightCharacterId);
        int localRankId = relinkState.FinalRankingId;
        var recruits = P2PBridge.SnapshotRemoteRelinkRecruits(now);

        foreach (var r in recruits)
        {
            if (!IsCompatibleRecruitListing(room, r, abilityScore, localRankId))
                continue;
            return r;
        }
        return null;
    }

    private static bool IsCompatibleRecruitListing(DlcRoomInstance room, P2PRelinkRecruitListing r, int localAbilityScore, int localRankId)
    {
        if (!r.Active || !r.NeedMatchTeammate)
            return false;
        if (r.WorldId != room.WorldId || r.SubMode != room.SubMode)
            return false;
        if (r.MemberCount <= 0 || r.MemberCount >= r.MaxMembers)
            return false;
        if (r.AbilityLimit > 0 && localAbilityScore < r.AbilityLimit)
            return false;
        if (room.SubMode == DlcRelinkModule.RoomSubModeCasual
            && room.PreferredLevelIds.Count > 0
            && r.PreferredLevels.Count > 0
            && !room.PreferredLevelIds.Intersect(r.PreferredLevels).Any())
            return false;
        if (room.SubMode == DlcRelinkModule.RoomSubModeRank
            && (room.FinalRankingExactMatch || r.FinalRankingExactMatch)
            && (r.HostRankId <= 0 || r.HostRankId != localRankId))
            return false;
        return true;
    }

    private static void ScheduleMatchmakingPoolTransition(Session leaderSession, string roomId, long token)
    {
        int waitMs = MatchmakingWaitTimeoutMs;
        if (waitMs <= 0)
        {
            TryAdvanceMatchmakingToPrep(leaderSession, roomId, token);
            return;
        }
        _ = Task.Run(async () =>
        {
            await Task.Delay(waitMs).ConfigureAwait(false);
            TryAdvanceMatchmakingToPrep(leaderSession, roomId, token);
        });
    }

    private static void TryAdvanceMatchmakingToPrep(Session leaderSession, string roomId, long token)
    {
        var deferredPushes = new List<Action>();
        lock (RoomLock)
        {
            if (!Rooms.TryGetValue(roomId, out var room) || room.IsRemoteShadow)
                return;
            if (room.MatchmakingToken != token || room.State != RoomStateMatch)
                return;
            if (room.IsRecruitPublished)
            {
                room.IsRecruitPublished = false;
                PublishRoomRecruitLocked(room, active: false);
            }
            DlcRelinkModule.StartPrepAfterMatchLocked(leaderSession, room, deferredPushes);
            BroadcastP2PRoomStateLocked(room);
        }
        FlushPushes(deferredPushes);
    }

    private static bool TryEnterRemoteRoom(
        Session session,
        string hostPeerId,
        string remoteRoomId,
        int recruitVersion,
        out int errorCode,
        out DlcRoomData? roomDto,
        out bool joinedStillMatching,
        out List<Action> deferredPushes,
        out List<Action> postRoomDataPushes,
        string? expectedMatchRoomId = null,
        long? expectedMatchToken = null)
    {
        errorCode = DlcRelinkModule.CodeMatchRoomNotFound;
        roomDto = null;
        joinedStillMatching = false;
        deferredPushes = new List<Action>();
        postRoomDataPushes = new List<Action>();

        var relinkState = DlcRelinkModule.EnsureState(session.player, DlcRelinkModule.Clock(), out _);
        long localPlayerId = session.player.PlayerData.Id;
        int abilityScore = DlcRelinkModule.GetCharacterTotalScore(relinkState, relinkState.FightCharacterId);
        var localNpc = DlcRelinkModule.BuildRoomWorldNpcDto(session.player, relinkState, relinkState.FightCharacterId);
        var joinPayload = new P2PRelinkRoomJoinPayload
        {
            RecruitVersion = recruitVersion,
            FinalRankingId = relinkState.FinalRankingId,
            AbilityScore = abilityScore,
            PlayerData = new DlcRoomPlayerData
            {
                Id = P2PBridge.SyntheticUid > 0 ? P2PBridge.SyntheticUid : localPlayerId,
                Name = session.player.PlayerData.Name ?? string.Empty,
                State = PlayerStateNormal,
                ShowState = PlayerShowStateNormal,
                Level = (int)session.player.PlayerData.Level,
                HeadPortraitId = (int)session.player.PlayerData.CurrHeadPortraitId,
                HeadFrameId = (int)session.player.PlayerData.CurrHeadFrameId,
                WorldNpcData = localNpc
            }
        };

        string payloadJson = JsonConvert.SerializeObject(joinPayload, CompactWireJsonSettings);
        if (!P2PBridge.TrySendRelinkRoomJoinAndWait(hostPeerId, remoteRoomId, payloadJson, out bool accepted, out int ackCode, out string ackPayloadJson, RemoteJoinTimeoutMs))
        {
            errorCode = DlcRelinkModule.CodeMatchRoomNotFound;
            return false;
        }
        if (!accepted || ackCode != DlcRelinkModule.CodeSuccess)
        {
            errorCode = ackCode != 0 ? ackCode : DlcRelinkModule.CodeMatchRoomNotFound;
            return false;
        }

        P2PRelinkRoomSnapshotWire? snap;
        try { snap = JsonConvert.DeserializeObject<P2PRelinkRoomSnapshotWire>(ackPayloadJson); }
        catch { snap = null; }
        if (snap is null || !string.Equals(snap.RoomId, remoteRoomId, StringComparison.Ordinal))
        {
            errorCode = DlcRelinkModule.CodeMatchRoomNotFound;
            return false;
        }

        bool staleSeek = false;
        int switchBlockedErr = DlcRelinkModule.CodeSuccess;
        string normalizedHost = hostPeerId.Trim().ToLowerInvariant();
        string targetShadowKey = $"shadow:{normalizedHost}:{remoteRoomId}";
        lock (RoomLock)
        {
            var currentRoom = GetRoomForPlayerUnsafe(localPlayerId);
            if (expectedMatchRoomId is not null && expectedMatchToken.HasValue)
            {
                if (currentRoom is null
                    || currentRoom.IsRemoteShadow
                    || !string.Equals(currentRoom.RoomId, expectedMatchRoomId, StringComparison.Ordinal)
                    || currentRoom.State != RoomStateMatch
                    || currentRoom.MatchmakingToken != expectedMatchToken.Value)
                {
                    staleSeek = true;
                }
            }
            else if (!TryValidateCanLeaveCurrentRoomForSwitchLocked(localPlayerId, targetShadowKey, out switchBlockedErr))
            {
                staleSeek = true;
            }

            if (!staleSeek)
            {
                bool sameShadowRoom = currentRoom is { IsRemoteShadow: true }
                    && string.Equals(currentRoom.HostPeerId, normalizedHost, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(currentRoom.RoomId, remoteRoomId, StringComparison.Ordinal);
                bool wasInDifferentRoom = !sameShadowRoom && currentRoom is not null;
                bool wasInMatchState = wasInDifferentRoom && currentRoom!.State == RoomStateMatch;
                if (!sameShadowRoom)
                {
                    RemovePlayerFromCurrentRoomLocked(localPlayerId, notifySelfKickCode: 0, deferredPushes);
                }
                var shadow = CreateOrUpdateShadowRoomLocked(session, hostPeerId, snap, seq: 0);
                joinedStillMatching = shadow.State == RoomStateMatch;
                // Close UiDlcRelinkMatching via Normal state transition when leaving Match state without a 3/3 DlcMatchNotify.
                if (wasInMatchState && (expectedMatchRoomId is null || joinedStillMatching))
                    deferredPushes.Add(() => SafeSendPush(session, new DlcRoomStateNotify { State = RoomStateNormal }));
                // DlcRoomRemoveNotify clears client XDlcRoomModel silently without OnKickOut/CreateActivityRoom or UI close.
                if (wasInDifferentRoom)
                    deferredPushes.Add(() => SafeSendPush(session, new DlcRoomRemoveNotify()));
                roomDto = BuildRoomDataDtoLocked(shadow);
                // _SetRoomData resets client IsMatching=false; deliver Normal->Match transition after RoomData so UiDlcRelinkMatching opens.
                if (joinedStillMatching)
                {
                    roomDto.State = RoomStateNormal;
                    postRoomDataPushes.Add(() => SafeSendPush(session, new DlcRoomStateNotify { State = RoomStateMatch }));
                }
                EnqueueInitialPrepNotifiesLocked(session, shadow, postRoomDataPushes);
            }
        }

        if (staleSeek)
        {
            P2PBridge.SendRelinkRoomLeave(hostPeerId, remoteRoomId, reason: 0);
            errorCode = switchBlockedErr != DlcRelinkModule.CodeSuccess
                ? switchBlockedErr
                : DlcRelinkModule.CodeMatchPlayerNotInMatchPool;
            return false;
        }

        P2PBridge.WatchRelinkRoom(remoteRoomId, [hostPeerId]);
        errorCode = DlcRelinkModule.CodeSuccess;
        return true;
    }

    private static void EnqueueInitialPrepNotifiesLocked(Session localSession, DlcRoomInstance shadow, List<Action> pushes)
    {
        if (shadow.PrepStage == DlcRelinkModule.PrepStageNone)
            return;
        if (shadow.PrepStage == DlcRelinkModule.PrepStageVote)
        {
            var nodes = shadow.FinalRankingNodes.Select(n => new DlcRelinkFinalRankingNode { NodeId = n.NodeId, LevelId = n.LevelId, OrderIndex = n.OrderIndex }).ToList();
            pushes.Add(() => SafeSendPush(localSession, new NotifyDlcRelinkFinalRankingStart
            {
                ChallengeRankId = shadow.ChallengeRankId,
                Nodes = nodes,
                VoteStartTime = shadow.VoteStartTime
            }));
            return;
        }

        if (shadow.SubMode == DlcRelinkModule.RoomSubModeRank)
        {
            var nodes = shadow.FinalRankingNodes.Select(n => new DlcRelinkFinalRankingNode { NodeId = n.NodeId, LevelId = n.LevelId, OrderIndex = n.OrderIndex }).ToList();
            pushes.Add(() => SafeSendPush(localSession, new NotifyDlcRelinkFinalRankingEnterPrep
            {
                ChallengeRankId = shadow.ChallengeRankId,
                Nodes = nodes,
                PrepStartTime = shadow.PrepStartTime,
                LockTime = shadow.LockTime,
                PrepEndTime = shadow.PrepEndTime
            }));
            if (shadow.ConfirmedPlayerIds.Count > 0)
            {
                var confirmed = shadow.ConfirmedPlayerIds.OrderBy(id => id).ToList();
                pushes.Add(() => SafeSendPush(localSession, new NotifyDlcRelinkFinalRankingPrepConfirmChange { ConfirmedPlayerIds = confirmed }));
            }
            if (shadow.PrepStage == DlcRelinkModule.PrepStageLock)
                pushes.Add(() => SafeSendPush(localSession, new NotifyDlcRelinkFinalRankingPrepLock { LockTime = shadow.LockTime, PrepEndTime = shadow.PrepEndTime }));
        }
        else
        {
            pushes.Add(() => SafeSendPush(localSession, new NotifyDlcRelinkCasualEnterPrep
            {
                PrepStartTime = shadow.PrepStartTime,
                LockTime = shadow.LockTime,
                PrepEndTime = shadow.PrepEndTime
            }));
            if (shadow.ConfirmedPlayerIds.Count > 0)
            {
                var confirmed = shadow.ConfirmedPlayerIds.OrderBy(id => id).ToList();
                pushes.Add(() => SafeSendPush(localSession, new NotifyDlcRelinkCasualPrepConfirmChange { ConfirmedPlayerIds = confirmed }));
            }
            if (shadow.PrepStage == DlcRelinkModule.PrepStageLock)
                pushes.Add(() => SafeSendPush(localSession, new NotifyDlcRelinkCasualPrepLock { LockTime = shadow.LockTime, PrepEndTime = shadow.PrepEndTime }));
        }
    }

    private static DlcRoomInstance CreateOrUpdateShadowRoomLocked(
        Session localSession,
        string hostPeerId,
        P2PRelinkRoomSnapshotWire snap,
        long seq)
    {
        long localPlayerId = localSession.player.PlayerData.Id;
        string normalizedHost = hostPeerId.Trim().ToLowerInvariant();
        string shadowIndexKey = $"{normalizedHost}:{snap.RoomId}";
        string internalRoomKey = $"shadow:{shadowIndexKey}";

        if (!Rooms.TryGetValue(internalRoomKey, out var shadow))
        {
            shadow = new DlcRoomInstance
            {
                RoomId = snap.RoomId,
                NodeId = normalizedHost,
                HostPeerId = normalizedHost,
                IsRemoteShadow = true
            };
            Rooms[internalRoomKey] = shadow;
        }

        shadow.NodeId = normalizedHost;
        shadow.HostPeerId = normalizedHost;
        shadow.StateSeq = Math.Max(shadow.StateSeq, Math.Max(seq, snap.StateSeq));
        shadow.WorldId = snap.WorldId;
        shadow.LevelId = snap.LevelId;
        shadow.IsOnline = snap.IsOnline;
        shadow.AutoMatch = snap.AutoMatch;
        shadow.State = snap.State;
        shadow.AbilityLimit = snap.AbilityLimit;
        shadow.SubMode = snap.SubMode;
        shadow.PreferredLevelIds = new List<int>(snap.PreferredLevelIds ?? []);
        shadow.FinalRankingExactMatch = snap.FinalRankingExactMatch;
        shadow.NeedMatchTeammate = snap.NeedMatchTeammate;
        shadow.LeaderId = MapWireUidToLocalId(snap.LeaderWireUid, localPlayerId);
        shadow.OriginalLeaderId = MapWireUidToLocalId(snap.OriginalLeaderWireUid, localPlayerId);
        shadow.PrepStage = snap.PrepStage;
        // Rebase Host-stamped Prep/Vote unix timestamps onto Guest's clock so cross-machine clock skew
        // cannot prematurely lock out Guest's PrepConfirm ("Battle Ready") or corrupt countdown UI.
        long clockOffset = snap.HostNowUnix > 0
            ? DlcRelinkModule.Clock().ToUnixTimeSeconds() - snap.HostNowUnix
            : 0;
        static long RebaseTs(long hostTs, long offset) => hostTs > 0 ? Math.Max(1, hostTs + offset) : 0;
        shadow.PrepStartTime = RebaseTs(snap.PrepStartTime, clockOffset);
        shadow.LockTime = RebaseTs(snap.LockTime, clockOffset);
        shadow.PrepEndTime = RebaseTs(snap.PrepEndTime, clockOffset);
        shadow.VoteStartTime = RebaseTs(snap.VoteStartTime, clockOffset);
        shadow.ChallengeRankId = snap.ChallengeRankId;
        shadow.FinalRankingNodes = (snap.FinalRankingNodes ?? [])
            .Select(n => new DlcRelinkFinalRankingNode { NodeId = n.NodeId, LevelId = n.LevelId, OrderIndex = n.OrderIndex })
            .ToList();
        shadow.ConfirmedPlayerIds = new HashSet<long>((snap.ConfirmedWireUids ?? []).Select(u => MapWireUidToLocalId(u, localPlayerId)));

        var prevMembersById = shadow.Members.ToDictionary(m => m.PlayerId);
        shadow.Members.Clear();
        foreach (var wm in (snap.Members ?? []).Take(RelinkMaxRoomPlayers))
        {
            bool isLocal = (!string.IsNullOrEmpty(P2PBridge.NodeId)
                    && string.Equals(wm.PeerId, P2PBridge.NodeId, StringComparison.OrdinalIgnoreCase))
                || (P2PBridge.SyntheticUid > 0 && wm.WireUid == P2PBridge.SyntheticUid);
            long mappedId = isLocal ? localPlayerId : MapWireUidToLocalId(wm.WireUid, localPlayerId);
            prevMembersById.TryGetValue(mappedId, out var prevMember);

            int resolvedRank = wm.FinalRankingId > 0
                ? wm.FinalRankingId
                : (wm.PlayerData?.WorldNpcData?.FinalRankingId is > 0 and int npcRank
                    ? npcRank
                    : (prevMember?.FinalRankingId is > 0 and int prevRank ? prevRank : 1));
            string cachedName = isLocal
                ? (localSession.player.PlayerData.Name ?? string.Empty)
                : ResolveRemoteDisplayName(wm.PeerId, wm.WireUid, wm.PlayerData?.Name, existingName: prevMember?.CachedName);
            int cachedLevel = wm.PlayerData?.Level is > 1 and int lv
                ? lv
                : (prevMember?.CachedLevel is > 1 and int plv ? plv : Math.Max(1, wm.PlayerData?.Level ?? 1));
            int cachedPortrait = wm.PlayerData?.HeadPortraitId is > 0 and int hp
                ? hp
                : (prevMember?.CachedHeadPortraitId ?? 0);
            int cachedFrame = wm.PlayerData?.HeadFrameId is > 0 and int hf
                ? hf
                : (prevMember?.CachedHeadFrameId ?? 0);
            if (!isLocal
                && wm.WireUid > 0
                && P2PBridge.TryGetPeerRecord(wm.WireUid, out var cachedPeer)
                && cachedPeer.Profile is { } peerProf)
            {
                if (cachedPortrait <= 0 && peerProf.HeadPortraitId > 0)
                    cachedPortrait = (int)peerProf.HeadPortraitId;
                if (cachedFrame <= 0 && peerProf.HeadFrameId > 0)
                    cachedFrame = (int)peerProf.HeadFrameId;
                if (cachedLevel <= 1 && peerProf.Level > 1)
                    cachedLevel = peerProf.Level;
            }

            DlcRoomPlayerData? cleanRemote = isLocal
                ? null
                : SanitizeRemotePlayerData(wm.PeerId, mappedId, wm.PlayerData, resolvedRank, cachedName, cachedLevel, cachedPortrait, cachedFrame);

            var member = new DlcRoomMember
            {
                Session = isLocal ? localSession : null,
                PlayerId = mappedId,
                PeerId = wm.PeerId,
                WireUid = wm.WireUid,
                State = wm.State,
                ShowState = wm.ShowState,
                CharacterId = wm.CharacterId,
                FinalRankingId = resolvedRank,
                TotalAbilityScore = wm.AbilityScore,
                CachedName = cachedName,
                CachedLevel = cachedLevel,
                CachedHeadPortraitId = cachedPortrait,
                CachedHeadFrameId = cachedFrame,
                RemotePlayerData = cleanRemote
            };
            if (isLocal)
                RefreshMemberSnapshot(member, localSession);
            shadow.Members.Add(member);
        }

        PlayerRoomIndex[localPlayerId] = internalRoomKey;
        RemoteShadowRoomIndex[shadowIndexKey] = internalRoomKey;
        return shadow;
    }

    private static DlcRoomPlayerData SanitizeRemotePlayerData(
        string fromPeer,
        long playerId,
        DlcRoomPlayerData? raw,
        int fallbackFinalRankingId = 0,
        string? resolvedName = null,
        int fallbackLevel = 0,
        int fallbackHeadPortraitId = 0,
        int fallbackHeadFrameId = 0)
    {
        var safeNpc = raw?.WorldNpcData ?? new DlcRoomWorldNpcData();
        if (safeNpc.FinalRankingId <= 0 && fallbackFinalRankingId > 0)
            safeNpc.FinalRankingId = fallbackFinalRankingId;
        return new DlcRoomPlayerData
        {
            Id = playerId,
            Name = !string.IsNullOrWhiteSpace(resolvedName)
                ? resolvedName
                : P2PBridge.FormatPeerDisplayName(fromPeer, raw?.Name),
            State = raw?.State ?? PlayerStateNormal,
            ShowState = raw?.ShowState ?? PlayerShowStateNormal,
            Leader = raw?.Leader ?? false,
            Level = raw?.Level is > 1 and int rawLv ? rawLv : (fallbackLevel > 0 ? fallbackLevel : Math.Max(1, raw?.Level ?? 1)),
            HeadPortraitId = raw?.HeadPortraitId is > 0 and int rawHp ? rawHp : Math.Max(0, fallbackHeadPortraitId),
            HeadFrameId = raw?.HeadFrameId is > 0 and int rawHf ? rawHf : Math.Max(0, fallbackHeadFrameId),
            OriginalLeaderId = raw?.OriginalLeaderId ?? 0,
            WorldNpcData = safeNpc
        };
    }

    // ---- P2P Inbound Event Handlers (called by P2PBridge) ----

    internal static void OnP2PRelinkRecruitReceived(string fromPeer, uint fromUid, P2PRelinkRecruitListing listing)
    {
        if (!listing.Active || !listing.NeedMatchTeammate || string.IsNullOrEmpty(P2PBridge.NodeId))
            return;

        // Deterministic tie-break when two solo peers are simultaneously in RoomStateMatch:
        // lexicographically higher NodeId joins lower NodeId host so both don't try to join each other.
        // Multi-player rooms (MemberCount >= 2) never auto-join others, so any solo matcher joins them directly.
        Session? seekerSession = null;
        string? seekRoomId = null;
        long seekToken = 0;
        lock (RoomLock)
        {
            if (string.Equals(P2PBridge.NodeId, listing.HostPeerId, StringComparison.OrdinalIgnoreCase))
                return;
            if (listing.MemberCount <= 1
                && string.Compare(P2PBridge.NodeId, listing.HostPeerId, StringComparison.OrdinalIgnoreCase) < 0)
                return;
            foreach (var room in Rooms.Values)
            {
                if (room.IsRemoteShadow || room.State != RoomStateMatch || !room.NeedMatchTeammate || room.Members.Count != 1 || room.IsAutoJoinInFlight)
                    continue;
                var local = room.Members[0].Session;
                if (local?.player is null)
                    continue;
                var st = DlcRelinkModule.EnsureState(local.player, DlcRelinkModule.Clock(), out _);
                int score = DlcRelinkModule.GetCharacterTotalScore(st, st.FightCharacterId);
                if (IsCompatibleRecruitListing(room, listing, score, st.FinalRankingId))
                {
                    room.IsAutoJoinInFlight = true;
                    seekerSession = local;
                    seekRoomId = room.RoomId;
                    seekToken = room.MatchmakingToken;
                    break;
                }
            }
        }

        if (seekerSession is not null && seekRoomId is not null)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    if (TryEnterRemoteRoom(seekerSession, listing.HostPeerId, listing.RoomId, recruitVersion: 0, out _, out DlcRoomData? joinedDto, out bool joinedStillMatching, out var pushes, out var postRoomDataPushes, expectedMatchRoomId: seekRoomId, expectedMatchToken: seekToken))
                    {
                        // For 3/3 match completion, emit DlcMatchNotify while client IsMatching()==true so UiDlcRelinkMatching closes cleanly before Prep UI.
                        if (!joinedStillMatching)
                            SafeSendPush(seekerSession, new DlcMatchNotify { Code = DlcRelinkModule.CodeSuccess, RoomData = joinedDto });
                        FlushPushes(pushes);
                        SafeSendPush(seekerSession, new DlcRoomDataNotify { RoomData = joinedDto! });
                        FlushPushes(postRoomDataPushes);
                    }
                }
                finally
                {
                    lock (RoomLock)
                    {
                        if (Rooms.TryGetValue(seekRoomId, out var r))
                            r.IsAutoJoinInFlight = false;
                    }
                }
            });
        }
    }

    internal static void OnP2PRelinkRoomJoin(string fromPeer, uint fromUid, string roomId, P2PPeerProfile? profile, string payloadJson)
    {
        P2PRelinkRoomJoinPayload? joinReq = null;
        if (!string.IsNullOrWhiteSpace(payloadJson))
        {
            try { joinReq = JsonConvert.DeserializeObject<P2PRelinkRoomJoinPayload>(payloadJson); }
            catch { joinReq = null; }
        }

        int errorCode = DlcRelinkModule.CodeSuccess;
        string ackPayloadJson = string.Empty;
        var deferredPushes = new List<Action>();
        bool broadcastStateToOtherGuests = false;
        P2PRelinkRoomEventWire? stateEvent = null;
        DlcRoomInstance? acceptedRoom = null;

        lock (RoomLock)
        {
            if (!Rooms.TryGetValue(roomId, out var room) || room.IsRemoteShadow)
            {
                errorCode = DlcRelinkModule.CodeMatchRoomNotFound;
            }
            else
            {
                var existing = room.Members.FirstOrDefault(m => string.Equals(m.PeerId, fromPeer, StringComparison.OrdinalIgnoreCase));
                if (existing is not null)
                {
                    int refreshedRank = joinReq?.FinalRankingId is > 0 and int exReqRank
                        ? exReqRank
                        : (joinReq?.PlayerData?.WorldNpcData?.FinalRankingId is > 0 and int exNpcRank
                            ? exNpcRank
                            : existing.FinalRankingId);
                    if (refreshedRank > 0)
                        existing.FinalRankingId = refreshedRank;
                    string refreshedName = ResolveRemoteDisplayName(fromPeer, fromUid, joinReq?.PlayerData?.Name, profile?.Name, existing.CachedName);
                    existing.CachedName = refreshedName;
                    if (joinReq?.PlayerData?.Level is > 1 and int exLv)
                        existing.CachedLevel = exLv;
                    else if (profile is { Level: > 0 } && existing.CachedLevel <= 1)
                        existing.CachedLevel = profile.Level;
                    else if (joinReq?.PlayerData?.Level is > 0 and int exLv1 && existing.CachedLevel <= 0)
                        existing.CachedLevel = exLv1;
                    if (joinReq?.PlayerData?.HeadPortraitId is > 0 and int exHp)
                        existing.CachedHeadPortraitId = exHp;
                    else if (profile is { HeadPortraitId: > 0 } && existing.CachedHeadPortraitId <= 0)
                        existing.CachedHeadPortraitId = (int)profile.HeadPortraitId;
                    if (joinReq?.PlayerData?.HeadFrameId is > 0 and int exHf)
                        existing.CachedHeadFrameId = exHf;
                    else if (profile is { HeadFrameId: > 0 } && existing.CachedHeadFrameId <= 0)
                        existing.CachedHeadFrameId = (int)profile.HeadFrameId;
                    if (joinReq?.PlayerData is not null)
                    {
                        existing.RemotePlayerData = SanitizeRemotePlayerData(
                            fromPeer,
                            existing.PlayerId,
                            joinReq.PlayerData,
                            existing.FinalRankingId,
                            existing.CachedName,
                            existing.CachedLevel,
                            existing.CachedHeadPortraitId,
                            existing.CachedHeadFrameId);
                    }
                    else if (existing.RemotePlayerData is not null)
                    {
                        existing.RemotePlayerData.Name = existing.CachedName;
                        if (existing.RemotePlayerData.WorldNpcData.FinalRankingId <= 0 && existing.FinalRankingId > 0)
                            existing.RemotePlayerData.WorldNpcData.FinalRankingId = existing.FinalRankingId;
                    }
                    ackPayloadJson = SerializeRelinkWireSnapshotLocked(room);
                }
                else if (room.State == RoomStateFight)
                {
                    errorCode = DlcRelinkModule.CodeMatchRoomInFight;
                }
                else if ((room.State != RoomStateNormal && !(room.State == RoomStateMatch && room.NeedMatchTeammate))
                         || room.PrepStage != DlcRelinkModule.PrepStageNone)
                {
                    errorCode = DlcRelinkModule.CodeMatchRoomSucceedNotDoIt;
                }
                else if (room.Members.Count >= RelinkMaxRoomPlayers)
                {
                    errorCode = DlcRelinkModule.CodeMatchRoomIsFull;
                }
                else if (joinReq is { RecruitVersion: > 0 } && joinReq.RecruitVersion != room.RecruitVersion)
                {
                    errorCode = DlcRelinkModule.CodeMatchRoomNotFound;
                }
                else
                {
                    int joinAbility = joinReq?.AbilityScore
                        ?? ((joinReq?.PlayerData?.WorldNpcData?.RelinkEquLevel ?? 0) + (joinReq?.PlayerData?.WorldNpcData?.RelinkTalentScore ?? 0));
                    if (room.AbilityLimit > 0 && DlcRelinkModule.OwnsDlcWorld(room.WorldId) && joinAbility < room.AbilityLimit)
                    {
                        errorCode = DlcRelinkModule.CodeRelinkConditionError;
                    }
                    else
                    {
                        // Evict from any prior local room before registering in this room so no zombie member remains.
                        RemovePlayerFromCurrentRoomLocked(fromUid, notifySelfKickCode: 0, deferredPushes);

                        int joinRank = joinReq?.FinalRankingId is > 0 and int reqRank
                            ? reqRank
                            : (joinReq?.PlayerData?.WorldNpcData?.FinalRankingId is > 0 and int npcRank ? npcRank : 1);
                        string displayName = ResolveRemoteDisplayName(fromPeer, fromUid, joinReq?.PlayerData?.Name, profile?.Name);
                        P2PBridge.TryGetPeerRecord(fromUid, out var cachedJoinPeer);
                        int joinLevel = joinReq?.PlayerData?.Level is > 1 and int reqLv
                            ? reqLv
                            : (profile?.Level is > 0 and int profLv
                                ? profLv
                                : (cachedJoinPeer?.Profile?.Level is > 0 and int cLv
                                    ? cLv
                                    : Math.Max(1, joinReq?.PlayerData?.Level ?? 1)));
                        int joinPortrait = joinReq?.PlayerData?.HeadPortraitId is > 0 and int reqHp
                            ? reqHp
                            : (profile is { HeadPortraitId: > 0 }
                                ? (int)profile.HeadPortraitId
                                : (cachedJoinPeer?.Profile is { HeadPortraitId: > 0 } ? (int)cachedJoinPeer.Profile.HeadPortraitId : 0));
                        int joinFrame = joinReq?.PlayerData?.HeadFrameId is > 0 and int reqHf
                            ? reqHf
                            : (profile is { HeadFrameId: > 0 }
                                ? (int)profile.HeadFrameId
                                : (cachedJoinPeer?.Profile is { HeadFrameId: > 0 } ? (int)cachedJoinPeer.Profile.HeadFrameId : 0));

                        var sanitizedDto = SanitizeRemotePlayerData(
                            fromPeer,
                            fromUid,
                            joinReq?.PlayerData,
                            joinRank,
                            displayName,
                            joinLevel,
                            joinPortrait,
                            joinFrame);
                        if (sanitizedDto.WorldNpcData.FinalRankingId <= 0)
                            sanitizedDto.WorldNpcData.FinalRankingId = joinRank;

                        var member = new DlcRoomMember
                        {
                            Session = null,
                            PlayerId = fromUid,
                            PeerId = fromPeer,
                            WireUid = fromUid,
                            CachedName = displayName,
                            CachedLevel = sanitizedDto.Level,
                            CachedHeadPortraitId = sanitizedDto.HeadPortraitId,
                            CachedHeadFrameId = sanitizedDto.HeadFrameId,
                            State = room.State == RoomStateMatch ? PlayerStateReady : PlayerStateNormal,
                            ShowState = PlayerShowStateNormal,
                            CharacterId = sanitizedDto.WorldNpcData?.Character?.Id ?? 0,
                            FinalRankingId = joinRank,
                            TotalAbilityScore = Math.Max(0, joinAbility),
                            RemotePlayerData = sanitizedDto
                        };

                        room.Members.Add(member);
                        PlayerRoomIndex[fromUid] = room.RoomId;

                        bool clearedExactMatch = false;
                        if (room.FinalRankingExactMatch && room.SubMode == DlcRelinkModule.RoomSubModeRank)
                        {
                            foreach (var other in room.Members)
                            {
                                if (other.PlayerId == fromUid)
                                    continue;
                                int otherRank = other.Session?.player is { } op
                                    ? DlcRelinkModule.EnsureState(op, DlcRelinkModule.Clock(), out _).FinalRankingId
                                    : other.FinalRankingId;
                                if (otherRank != joinRank)
                                {
                                    room.FinalRankingExactMatch = false;
                                    clearedExactMatch = true;
                                    break;
                                }
                            }
                        }

                        var joinedDto = BuildRoomPlayerDtoLocked(room, member);
                        EnqueueRoomBroadcastLocked(room, new DlcPlayerEnterNotify { PlayerData = joinedDto }, deferredPushes);
                        if (clearedExactMatch)
                        {
                            EnqueueRoomBroadcastLocked(room, new NotifyDlcRelinkFinalRankingExactMatchChanged
                            {
                                Enable = false,
                                Reason = 3
                            }, deferredPushes);
                        }

                        SyncRoomWatchersLocked(room);
                        // Full room in matchmaking immediately transitions to Vote/Prep!
                        if (room.State == RoomStateMatch && room.Members.Count >= RelinkMaxRoomPlayers)
                        {
                            var hostSessionForPrep = room.Members.FirstOrDefault(m => m.Session is not null)?.Session;
                            if (hostSessionForPrep is not null)
                            {
                                room.MatchmakingToken++;
                                if (room.IsRecruitPublished)
                                {
                                    room.IsRecruitPublished = false;
                                    PublishRoomRecruitLocked(room, active: false);
                                }
                                DlcRelinkModule.StartPrepAfterMatchLocked(hostSessionForPrep, room, deferredPushes);
                            }
                        }
                        else if (room.IsRecruitPublished)
                        {
                            PublishRoomRecruitLocked(room, active: room.Members.Count < RelinkMaxRoomPlayers);
                        }

                        room.StateSeq++;
                        ackPayloadJson = SerializeRelinkWireSnapshotLocked(room);
                        acceptedRoom = room;
                        broadcastStateToOtherGuests = true;
                        stateEvent = clearedExactMatch
                            ? new P2PRelinkRoomEventWire { Kind = "exact_match_changed", BoolValue = false, IntValue = 3 }
                            : null;
                    }
                }
            }
        }

        // Send join ack FIRST so the joining Guest installs its shadow room from the authoritative snapshot (including any auto-started Vote/Prep).
        P2PBridge.SendRelinkRoomJoinAck(fromPeer, roomId, accepted: errorCode == DlcRelinkModule.CodeSuccess, code: errorCode, payloadJson: ackPayloadJson);
        if (broadcastStateToOtherGuests && acceptedRoom is not null)
        {
            lock (RoomLock)
            {
                if (Rooms.ContainsKey(roomId))
                    BroadcastP2PRoomStateLocked(acceptedRoom, stateEvent, excludePeerId: fromPeer);
            }
        }
        FlushPushes(deferredPushes);
    }

    internal static void OnP2PRelinkRoomLeave(string fromPeer, uint fromUid, string roomId, int reason)
    {
        var deferredPushes = new List<Action>();
        lock (RoomLock)
        {
            if (!Rooms.TryGetValue(roomId, out var room) || room.IsRemoteShadow)
                return;
            var member = room.Members.FirstOrDefault(m => string.Equals(m.PeerId, fromPeer, StringComparison.OrdinalIgnoreCase));
            if (member is null)
                return;
            RemovePlayerFromCurrentRoomLocked(member.PlayerId, notifySelfKickCode: 0, deferredPushes);
        }
        FlushPushes(deferredPushes);
    }

    internal static void OnP2PRelinkRoomKick(string fromPeer, uint fromUid, string roomId, int reason)
    {
        int kickCode = reason > 0 ? reason : DlcRelinkModule.CodeMatchRoomLeaderForceLeave;
        DissolveShadowRoomForHost(fromPeer, roomId, kickCode);
    }

    internal static void OnP2PRelinkRoomInvite(string fromPeer, uint fromUid, string roomId, int worldId, int subMode, P2PPeerProfile? inviter, string payloadJson)
    {
        if (!Server.IsInstanceCreated)
            return;
        Session? localSession = Server.Instance.Sessions.Values.FirstOrDefault(s => s.State is SessionState.Authenticated);
        if (localSession?.player is null)
            return;
        int levelId = 0;
        if (!string.IsNullOrWhiteSpace(payloadJson))
        {
            try { levelId = JObject.Parse(payloadJson).Value<int?>("level_id") ?? 0; }
            catch { }
        }
        // Standard client DlcRoomMsg format: "1|senderId|worldId|roomId|roomType(5=DlcWorld)|stageLevel|nodeId|levelId|"
        string content = $"1|{fromUid}|{worldId}|{roomId}|5|0|{fromPeer}|{levelId}|";
        SafeSendPush(localSession, new NotifyChatMessage
        {
            ChannelType = ChatChannelType.Private,
            MsgType = (ChatMsgType)8,
            SenderId = fromUid,
            TargetId = localSession.player.PlayerData.Id,
            NickName = P2PBridge.FormatPeerDisplayName(fromPeer, inviter?.Name),
            Icon = (int)(inviter?.HeadPortraitId is > 0 and uint hp ? hp : P2PBridge.DefaultHeadPortraitId),
            HeadFrameId = (int)(inviter?.HeadFrameId ?? 0),
            CreateTime = DlcRelinkModule.Clock().ToUnixTimeSeconds(),
            Content = content
        });
    }

    internal static void OnP2PRelinkRoomAction(string fromPeer, uint fromUid, string roomId, string action, string payloadJson)
    {
        JObject payload;
        try { payload = string.IsNullOrWhiteSpace(payloadJson) ? new JObject() : JObject.Parse(payloadJson); }
        catch { return; }

        var deferredPushes = new List<Action>();
        lock (RoomLock)
        {
            if (!Rooms.TryGetValue(roomId, out var room) || room.IsRemoteShadow)
                return;
            var member = room.Members.FirstOrDefault(m => string.Equals(m.PeerId, fromPeer, StringComparison.OrdinalIgnoreCase));
            if (member is null)
                return;

            long actorId = member.PlayerId;
            long nowUnix = DlcRelinkModule.Clock().ToUnixTimeSeconds();
            bool isPrepLocked = room.PrepStage == DlcRelinkModule.PrepStageLock
                || (room.PrepStage == DlcRelinkModule.PrepStagePrep && room.LockTime > 0 && nowUnix >= room.LockTime);

            switch (action)
            {
                case "ready":
                    if (room.LeaderId == actorId || room.State != RoomStateNormal || room.PrepStage != DlcRelinkModule.PrepStageNone)
                    {
                        SendTargetedP2PRoomStateLocked(room, fromPeer);
                        return;
                    }
                    member.State = PlayerStateReady;
                    EnqueueRoomBroadcastLocked(room, new DlcPlayerSyncInfoNotify { PlayerInfoList = [BuildRoomPlayerDtoLocked(room, member)] }, deferredPushes);
                    BroadcastP2PRoomStateLocked(room);
                    break;

                case "cancel_ready":
                    if (room.State != RoomStateNormal || room.PrepStage != DlcRelinkModule.PrepStageNone)
                    {
                        SendTargetedP2PRoomStateLocked(room, fromPeer);
                        return;
                    }
                    member.State = PlayerStateNormal;
                    EnqueueRoomBroadcastLocked(room, new DlcPlayerSyncInfoNotify { PlayerInfoList = [BuildRoomPlayerDtoLocked(room, member)] }, deferredPushes);
                    BroadcastP2PRoomStateLocked(room);
                    break;

                case "set_show_state":
                    member.ShowState = payload.Value<int>("show_state");
                    EnqueueRoomBroadcastLocked(room, new DlcPlayerSyncInfoNotify { PlayerInfoList = [BuildRoomPlayerDtoLocked(room, member)] }, deferredPushes);
                    BroadcastP2PRoomStateLocked(room);
                    break;

                case "begin_select":
                    if (room.State != RoomStateNormal || room.PrepStage != DlcRelinkModule.PrepStageNone)
                        return;
                    member.State = PlayerStateSelect;
                    EnqueueRoomBroadcastLocked(room, new DlcPlayerSyncInfoNotify { PlayerInfoList = [BuildRoomPlayerDtoLocked(room, member)] }, deferredPushes);
                    BroadcastP2PRoomStateLocked(room);
                    break;

                case "end_select":
                    if (room.State != RoomStateNormal || room.PrepStage != DlcRelinkModule.PrepStageNone)
                        return;
                    member.State = PlayerStateNormal;
                    EnqueueRoomBroadcastLocked(room, new DlcPlayerSyncInfoNotify { PlayerInfoList = [BuildRoomPlayerDtoLocked(room, member)] }, deferredPushes);
                    BroadcastP2PRoomStateLocked(room);
                    break;

                case "select":
                case "sync_player":
                {
                    if (room.State == RoomStateMatch || (room.LeaderId != actorId && member.State == PlayerStateReady) || isPrepLocked)
                        return;
                    string prevName = member.CachedName;
                    int prevPortrait = member.CachedHeadPortraitId;
                    int prevFrame = member.CachedHeadFrameId;
                    int prevLevel = member.CachedLevel;
                    int prevRank = member.FinalRankingId;

                    int charId = payload.Value<int>("character_id");
                    if (charId > 0)
                        member.CharacterId = charId;
                    int ability = payload.Value<int?>("ability_score") ?? member.TotalAbilityScore;
                    if (ability >= 0)
                        member.TotalAbilityScore = ability;
                    var rawDto = payload["player_data"]?.ToObject<DlcRoomPlayerData>();
                    int rankId = payload.Value<int?>("final_ranking_id") is > 0 and int reqRank
                        ? reqRank
                        : (rawDto?.WorldNpcData?.FinalRankingId is > 0 and int npcRank ? npcRank : member.FinalRankingId);
                    if (rankId > 0)
                        member.FinalRankingId = rankId;
                    if (rawDto is not null)
                    {
                        string nextName = ResolveRemoteDisplayName(fromPeer, fromUid, rawDto.Name, existingName: member.CachedName);
                        int? explicitLevel = payload["player_data"]?["Level"]?.Value<int?>();
                        int nextLevel = explicitLevel is > 0 and int lv ? lv : member.CachedLevel;
                        int nextPortrait = rawDto.HeadPortraitId > 0 ? rawDto.HeadPortraitId : member.CachedHeadPortraitId;
                        int nextFrame = rawDto.HeadFrameId > 0 ? rawDto.HeadFrameId : member.CachedHeadFrameId;
                        var clean = SanitizeRemotePlayerData(fromPeer, actorId, rawDto, member.FinalRankingId, nextName, nextLevel, nextPortrait, nextFrame);
                        clean.Level = nextLevel;
                        if (clean.WorldNpcData.FinalRankingId <= 0 && member.FinalRankingId > 0)
                            clean.WorldNpcData.FinalRankingId = member.FinalRankingId;
                        member.RemotePlayerData = clean;
                        member.CachedName = clean.Name;
                        member.CachedLevel = clean.Level;
                        member.CachedHeadPortraitId = clean.HeadPortraitId;
                        member.CachedHeadFrameId = clean.HeadFrameId;
                    }
                    else if (member.RemotePlayerData is not null && member.FinalRankingId > 0)
                    {
                        member.RemotePlayerData.WorldNpcData.FinalRankingId = member.FinalRankingId;
                    }

                    bool clearedExactMatch = prevRank != member.FinalRankingId
                        && room.FinalRankingExactMatch
                        && room.SubMode == DlcRelinkModule.RoomSubModeRank
                        && HasDifferentMemberRanksLocked(room);
                    if (clearedExactMatch)
                        room.FinalRankingExactMatch = false;

                    var updatedDto = BuildRoomPlayerDtoLocked(room, member);
                    bool profileChanged = !string.Equals(prevName, member.CachedName, StringComparison.Ordinal)
                        || prevPortrait != member.CachedHeadPortraitId
                        || prevFrame != member.CachedHeadFrameId
                        || prevLevel != member.CachedLevel;
                    if (profileChanged)
                        EnqueueRoomBroadcastLocked(room, new DlcPlayerEnterNotify { PlayerData = updatedDto }, deferredPushes);

                    EnqueueRoomBroadcastLocked(room, new DlcPlayerSyncInfoNotify { PlayerInfoList = [updatedDto] }, deferredPushes);
                    if (clearedExactMatch)
                    {
                        EnqueueRoomBroadcastLocked(room, new NotifyDlcRelinkFinalRankingExactMatchChanged
                        {
                            Enable = false,
                            Reason = 3
                        }, deferredPushes);
                    }
                    BroadcastP2PRoomStateLocked(room, clearedExactMatch
                        ? new P2PRelinkRoomEventWire { Kind = "exact_match_changed", BoolValue = false, IntValue = 3 }
                        : null);
                    break;
                }

                case "sync_profile":
                {
                    string prevName = member.CachedName;
                    int prevPortrait = member.CachedHeadPortraitId;
                    int prevFrame = member.CachedHeadFrameId;
                    int prevLevel = member.CachedLevel;
                    int prevRank = member.FinalRankingId;

                    var rawDto = payload["player_data"]?.ToObject<DlcRoomPlayerData>();
                    int rankId = payload.Value<int?>("final_ranking_id") is > 0 and int reqRank
                        ? reqRank
                        : (rawDto?.WorldNpcData?.FinalRankingId is > 0 and int npcRank ? npcRank : member.FinalRankingId);
                    if (rankId > 0)
                        member.FinalRankingId = rankId;

                    int? rankScore = payload.Value<int?>("final_ranking_score") ?? rawDto?.WorldNpcData?.FinalRankingScore;
                    bool canReplaceBuild = room.State == RoomStateNormal
                        && room.PrepStage == DlcRelinkModule.PrepStageNone
                        && (room.LeaderId == actorId || member.State != PlayerStateReady);

                    if (canReplaceBuild)
                    {
                        int charId = payload.Value<int>("character_id");
                        if (charId > 0)
                            member.CharacterId = charId;
                        int ability = payload.Value<int?>("ability_score") ?? member.TotalAbilityScore;
                        if (ability >= 0)
                            member.TotalAbilityScore = ability;
                    }

                    if (rawDto is not null)
                    {
                        string nextName = ResolveRemoteDisplayName(fromPeer, fromUid, rawDto.Name, existingName: member.CachedName);
                        int? explicitLevel = payload["player_data"]?["Level"]?.Value<int?>();
                        int nextLevel = explicitLevel is > 0 and int lv ? lv : member.CachedLevel;
                        int nextPortrait = rawDto.HeadPortraitId > 0 ? rawDto.HeadPortraitId : member.CachedHeadPortraitId;
                        int nextFrame = rawDto.HeadFrameId > 0 ? rawDto.HeadFrameId : member.CachedHeadFrameId;
                        member.CachedName = nextName;
                        member.CachedLevel = nextLevel;
                        member.CachedHeadPortraitId = nextPortrait;
                        member.CachedHeadFrameId = nextFrame;

                        if (canReplaceBuild || member.RemotePlayerData is null)
                        {
                            var clean = SanitizeRemotePlayerData(fromPeer, actorId, rawDto, member.FinalRankingId, nextName, nextLevel, nextPortrait, nextFrame);
                            clean.Level = nextLevel;
                            if (member.FinalRankingId > 0)
                                clean.WorldNpcData.FinalRankingId = member.FinalRankingId;
                            if (rankScore is >= 0)
                                clean.WorldNpcData.FinalRankingScore = rankScore.Value;
                            member.RemotePlayerData = clean;
                        }
                        else
                        {
                            member.RemotePlayerData.Name = nextName;
                            member.RemotePlayerData.Level = nextLevel;
                            member.RemotePlayerData.HeadPortraitId = nextPortrait;
                            member.RemotePlayerData.HeadFrameId = nextFrame;
                            if (member.FinalRankingId > 0)
                                member.RemotePlayerData.WorldNpcData.FinalRankingId = member.FinalRankingId;
                            if (rankScore is >= 0)
                                member.RemotePlayerData.WorldNpcData.FinalRankingScore = rankScore.Value;
                        }
                    }
                    else if (member.RemotePlayerData is not null)
                    {
                        if (member.FinalRankingId > 0)
                            member.RemotePlayerData.WorldNpcData.FinalRankingId = member.FinalRankingId;
                        if (rankScore is >= 0)
                            member.RemotePlayerData.WorldNpcData.FinalRankingScore = rankScore.Value;
                    }

                    if (room.State == RoomStateNormal && room.PrepStage == DlcRelinkModule.PrepStageNone)
                    {
                        bool clearedExactMatch = prevRank != member.FinalRankingId
                            && room.FinalRankingExactMatch
                            && room.SubMode == DlcRelinkModule.RoomSubModeRank
                            && HasDifferentMemberRanksLocked(room);
                        if (clearedExactMatch)
                            room.FinalRankingExactMatch = false;

                        var updatedDto = BuildRoomPlayerDtoLocked(room, member);
                        bool profileChanged = !string.Equals(prevName, member.CachedName, StringComparison.Ordinal)
                            || prevPortrait != member.CachedHeadPortraitId
                            || prevFrame != member.CachedHeadFrameId
                            || prevLevel != member.CachedLevel;
                        if (profileChanged)
                            EnqueueRoomBroadcastLocked(room, new DlcPlayerEnterNotify { PlayerData = updatedDto }, deferredPushes);

                        EnqueueRoomBroadcastLocked(room, new DlcPlayerSyncInfoNotify { PlayerInfoList = [updatedDto] }, deferredPushes);
                        if (clearedExactMatch)
                        {
                            EnqueueRoomBroadcastLocked(room, new NotifyDlcRelinkFinalRankingExactMatchChanged
                            {
                                Enable = false,
                                Reason = 3
                            }, deferredPushes);
                        }
                        BroadcastP2PRoomStateLocked(room, clearedExactMatch
                            ? new P2PRelinkRoomEventWire { Kind = "exact_match_changed", BoolValue = false, IntValue = 3 }
                            : null);
                    }
                    break;
                }

                case "set_auto_match":
                    if (room.LeaderId != actorId)
                        return;
                    room.AutoMatch = payload.Value<bool>("auto_match");
                    EnqueueRoomBroadcastLocked(room, BuildInfoChangeNotify(room), deferredPushes);
                    BroadcastP2PRoomStateLocked(room);
                    break;

                case "set_ability_limit":
                    if (room.LeaderId != actorId)
                        return;
                    room.AbilityLimit = Math.Max(0, payload.Value<int>("ability_limit"));
                    EnqueueRoomBroadcastLocked(room, BuildInfoChangeNotify(room), deferredPushes);
                    if (room.IsRecruitPublished)
                        PublishRoomRecruitLocked(room, active: true);
                    BroadcastP2PRoomStateLocked(room);
                    break;

                case "change_leader":
                {
                    if (room.LeaderId != actorId)
                        return;
                    uint targetWire = payload.Value<uint>("target_wire_uid");
                    long targetId = ResolveMemberPlayerIdByWireUidLocked(room, targetWire);
                    var nextLeader = room.Members.FirstOrDefault(m => m.PlayerId == targetId);
                    if (nextLeader is null || targetId == actorId)
                        return;
                    room.LeaderId = targetId;
                    room.OriginalLeaderId = targetId;
                    nextLeader.State = PlayerStateNormal;
                    EnqueueRoomBroadcastLocked(room, new DlcPlayerSyncInfoNotify { PlayerInfoList = room.Members.Select(m => BuildRoomPlayerDtoLocked(room, m)).ToList() }, deferredPushes);
                    BroadcastP2PRoomStateLocked(room);
                    break;
                }

                case "kick":
                {
                    if (room.LeaderId != actorId)
                        return;
                    uint targetWire = payload.Value<uint>("target_wire_uid");
                    long targetId = ResolveMemberPlayerIdByWireUidLocked(room, targetWire);
                    if (targetId == actorId || !room.Members.Any(m => m.PlayerId == targetId))
                        return;
                    RemovePlayerFromCurrentRoomLocked(targetId, notifySelfKickCode: DlcRelinkModule.CodeMatchRoomLeaderForceLeave, deferredPushes);
                    break;
                }

                case "set_sub_mode":
                {
                    if (room.LeaderId != actorId || room.State == RoomStateMatch || room.PrepStage != DlcRelinkModule.PrepStageNone)
                        return;
                    var hostSession = room.Members.FirstOrDefault(m => m.Session is not null)?.Session;
                    if (hostSession is null)
                        return;
                    int subMode = payload.Value<int>("sub_mode");
                    var prefLevels = payload["preferred_level_ids"]?.ToObject<List<int>>() ?? new List<int>();
                    DlcRelinkModule.ApplyRemoteSetMatchSubModeLocked(hostSession, room, subMode, prefLevels, deferredPushes);
                    break;
                }

                case "set_need_match":
                    if (room.LeaderId != actorId || room.State == RoomStateMatch || room.PrepStage != DlcRelinkModule.PrepStageNone)
                        return;
                    DlcRelinkModule.ApplySetNeedMatchTeammateLocked(room, payload.Value<bool>("enable"), deferredPushes);
                    break;

                case "set_exact_match":
                    if (room.LeaderId != actorId || room.State == RoomStateMatch || room.PrepStage != DlcRelinkModule.PrepStageNone)
                        return;
                    DlcRelinkModule.ApplySetExactMatchLocked(room, payload.Value<bool>("enable"), deferredPushes);
                    break;

                case "match":
                {
                    if (room.LeaderId != actorId || room.State != RoomStateNormal || room.PrepStage != DlcRelinkModule.PrepStageNone)
                        return;
                    if (room.Members.Any(m => m.PlayerId != room.LeaderId && m.State != PlayerStateReady))
                        return;
                    var hostSession = room.Members.FirstOrDefault(m => m.Session is not null)?.Session;
                    if (hostSession?.player is null)
                        return;
                    var hostState = DlcRelinkModule.EnsureState(hostSession.player, DlcRelinkModule.Clock(), out _);
                    if (room.SubMode == DlcRelinkModule.RoomSubModeRank
                        && !DlcRelinkModule.IsFinalRankingOpen(hostSession, hostState, out _))
                        return;
                    int reqLevelId = payload.Value<int?>("level_id") ?? 0;
                    if (reqLevelId > 0 && room.SubMode == DlcRelinkModule.RoomSubModeCasual)
                    {
                        if (!DlcRelinkModule.ValidateSubModeAndLevels(hostSession, hostState, room.SubMode, [reqLevelId], out var validLevels, out _))
                            return;
                        room.LevelId = validLevels[0];
                        if (room.PreferredLevelIds.Count == 0)
                            room.PreferredLevelIds.Add(validLevels[0]);
                    }
                    room.State = RoomStateMatch;
                    EnqueueRoomBroadcastLocked(room, new DlcRoomStateNotify { State = RoomStateMatch }, deferredPushes);
                    if (DlcRelinkModule.OwnsDlcWorld(room.WorldId)
                        && room.NeedMatchTeammate
                        && P2PBridge.IsEnabled
                        && P2PBridge.IsConnected
                        && room.Members.Count < RelinkMaxRoomPlayers)
                    {
                        room.MatchmakingToken++;
                        long token = room.MatchmakingToken;
                        string targetRoomId = room.RoomId;
                        room.IsRecruitPublished = true;
                        PublishRoomRecruitLocked(room, active: true);
                        BroadcastP2PRoomStateLocked(room);
                        deferredPushes.Add(() => ScheduleMatchmakingPoolTransition(hostSession, targetRoomId, token));
                    }
                    else
                    {
                        if (DlcRelinkModule.OwnsDlcWorld(room.WorldId))
                            DlcRelinkModule.StartPrepAfterMatchLocked(hostSession, room, deferredPushes);
                        BroadcastP2PRoomStateLocked(room);
                    }
                    break;
                }

                case "cancel_match":
                    if (room.LeaderId != actorId || room.State != RoomStateMatch)
                        return;
                    room.State = RoomStateNormal;
                    room.MatchmakingToken++;
                    ClearPrepState(room);
                    if (room.IsRecruitPublished)
                    {
                        room.IsRecruitPublished = false;
                        PublishRoomRecruitLocked(room, active: false);
                    }
                    EnqueueRoomBroadcastLocked(room, new DlcRoomStateNotify { State = RoomStateNormal }, deferredPushes);
                    BroadcastP2PRoomStateLocked(room);
                    break;

                case "vote_order":
                {
                    var votes = payload["votes"]?.ToObject<List<DlcRelinkFinalRankingVoteItem>>() ?? new List<DlcRelinkFinalRankingVoteItem>();
                    DlcRelinkModule.ApplyFinalRankingVoteOrderLocked(room, actorId, votes, deferredPushes);
                    break;
                }

                case "skip_vote":
                    DlcRelinkModule.ApplyFinalRankingSkipVoteLocked(room, actorId, deferredPushes);
                    break;

                case "prep_confirm":
                    if (DlcRelinkModule.ApplyPrepConfirmLocked(room, actorId, payload.Value<bool>("is_rank"), payload.Value<bool>("confirm"), deferredPushes) != DlcRelinkModule.CodeSuccess)
                        SendTargetedP2PRoomStateLocked(room, fromPeer);
                    break;

                case "like":
                {
                    uint targetWire = payload.Value<uint>("target_wire_uid");
                    long targetId = ResolveMemberPlayerIdByWireUidLocked(room, targetWire);
                    if (targetId <= 0 || targetId == actorId)
                        return;
                    EnqueueRoomBroadcastLocked(room, new DlcRelinkLikeNotify { FromPlayerId = actorId, TargetPlayerId = targetId }, deferredPushes);
                    BroadcastP2PRoomStateLocked(room, new P2PRelinkRoomEventWire { Kind = "like", FromWireUid = fromUid, TargetWireUid = targetWire });
                    break;
                }

                case "add_like":
                {
                    uint targetWire = payload.Value<uint>("target_wire_uid");
                    long targetId = ResolveMemberPlayerIdByWireUidLocked(room, targetWire);
                    if (targetId <= 0)
                        return;
                    EnqueueRoomBroadcastLocked(room, new DlcAddLikeNotify { FromPlayerId = actorId, ToPlayerId = targetId }, deferredPushes);
                    BroadcastP2PRoomStateLocked(room, new P2PRelinkRoomEventWire { Kind = "add_like", FromWireUid = fromUid, TargetWireUid = targetWire });
                    break;
                }

                case "load_process":
                {
                    int proc = Math.Clamp(payload.Value<int>("process"), 0, 100);
                    EnqueueRoomBroadcastLocked(room, new DlcRefreshLoadProcessNotify { PlayerId = actorId, Process = proc }, deferredPushes);
                    BroadcastP2PRoomStateLocked(room, new P2PRelinkRoomEventWire { Kind = "load_process", FromWireUid = fromUid, IntValue = proc });
                    break;
                }
            }
        }

        FlushPushes(deferredPushes);
    }

    internal static void OnP2PRelinkRoomState(string fromPeer, uint fromUid, string roomId, long seq, bool isDelta, string payloadJson)
    {
        P2PRelinkRoomSnapshotWire? snap;
        try { snap = JsonConvert.DeserializeObject<P2PRelinkRoomSnapshotWire>(payloadJson); }
        catch { return; }
        if (snap is null || !string.Equals(snap.RoomId, roomId, StringComparison.Ordinal))
            return;

        string normalizedHost = fromPeer.Trim().ToLowerInvariant();
        string shadowIndexKey = $"{normalizedHost}:{roomId}";
        var deferredPushes = new List<Action>();
        bool dissolveMissingLocalMember = false;

        lock (RoomLock)
        {
            if (!RemoteShadowRoomIndex.TryGetValue(shadowIndexKey, out string? internalKey)
                || !Rooms.TryGetValue(internalKey, out var room)
                || !room.IsRemoteShadow)
                return;
            if (seq <= room.StateSeq)
                return;

            var localMember = room.Members.FirstOrDefault(m => m.Session is not null);
            Session? localSession = localMember?.Session;
            if (localSession?.player is null)
                return;
            long localPlayerId = localSession.player.PlayerData.Id;

            bool hasLocalIdentity = !string.IsNullOrEmpty(P2PBridge.NodeId) || P2PBridge.SyntheticUid > 0;
            bool localStillPresent = !hasLocalIdentity || (snap.Members ?? []).Any(wm =>
                (!string.IsNullOrEmpty(P2PBridge.NodeId) && string.Equals(wm.PeerId, P2PBridge.NodeId, StringComparison.OrdinalIgnoreCase))
                || (P2PBridge.SyntheticUid > 0 && wm.WireUid == P2PBridge.SyntheticUid));
            if (!localStillPresent)
            {
                dissolveMissingLocalMember = true;
            }
            else
            {
                // Capture previous state to emit exact client notifies on diff.
                int prevState = room.State;
                int prevWorldId = room.WorldId;
                int prevLevelId = room.LevelId;
                bool prevAutoMatch = room.AutoMatch;
                int prevAbilityLimit = room.AbilityLimit;
                int prevSubMode = room.SubMode;
                var prevPrefLevels = new List<int>(room.PreferredLevelIds);
                bool prevNeedMatch = room.NeedMatchTeammate;
                bool prevExactMatch = room.FinalRankingExactMatch;
                int prevPrepStage = room.PrepStage;
                var prevConfirmed = new HashSet<long>(room.ConfirmedPlayerIds);
                var prevMemberIds = new HashSet<long>(room.Members.Select(m => m.PlayerId));
                var prevProfilesById = room.Members.ToDictionary(
                    m => m.PlayerId,
                    m => (m.CachedName, m.CachedLevel, m.CachedHeadPortraitId, m.CachedHeadFrameId));

                CreateOrUpdateShadowRoomLocked(localSession, normalizedHost, snap, seq);

                // 1. Member enter / leave / sync (emit DlcPlayerEnterNotify when an existing member's
                //    name/portrait/frame/level changed because client DlcPlayerSyncInfoNotify does not update them).
                var newMemberIds = new HashSet<long>(room.Members.Select(m => m.PlayerId));
                var leftIds = prevMemberIds.Where(id => !newMemberIds.Contains(id)).ToList();
                if (leftIds.Count > 0)
                    deferredPushes.Add(() => SafeSendPush(localSession, new DlcPlayerLeaveNotify { Players = leftIds }));
                foreach (var m in room.Members)
                {
                    bool isNewMember = !prevMemberIds.Contains(m.PlayerId);
                    bool profileChanged = !isNewMember
                        && prevProfilesById.TryGetValue(m.PlayerId, out var prevProf)
                        && (!string.Equals(prevProf.CachedName, m.CachedName, StringComparison.Ordinal)
                            || prevProf.CachedLevel != m.CachedLevel
                            || prevProf.CachedHeadPortraitId != m.CachedHeadPortraitId
                            || prevProf.CachedHeadFrameId != m.CachedHeadFrameId);
                    if (isNewMember || profileChanged)
                    {
                        var enterDto = BuildRoomPlayerDtoLocked(room, m);
                        deferredPushes.Add(() => SafeSendPush(localSession, new DlcPlayerEnterNotify { PlayerData = enterDto }));
                    }
                }
                var syncedDtos = room.Members.Select(m => BuildRoomPlayerDtoLocked(room, m)).ToList();
                deferredPushes.Add(() => SafeSendPush(localSession, new DlcPlayerSyncInfoNotify { PlayerInfoList = syncedDtos }));

                // 2. Room info & Relink settings changes
                if (prevWorldId != room.WorldId || prevLevelId != room.LevelId || prevAutoMatch != room.AutoMatch || prevAbilityLimit != room.AbilityLimit)
                    deferredPushes.Add(() => SafeSendPush(localSession, BuildInfoChangeNotify(room)));
                if (prevSubMode != room.SubMode || !prevPrefLevels.SequenceEqual(room.PreferredLevelIds))
                    deferredPushes.Add(() => SafeSendPush(localSession, new NotifyDlcRelinkSetSubMode { SubMode = room.SubMode, PreferredLevelIds = new List<int>(room.PreferredLevelIds) }));
                if (prevNeedMatch != room.NeedMatchTeammate)
                    deferredPushes.Add(() => SafeSendPush(localSession, new NotifyDlcRelinkNeedMatchTeammateChanged { Enable = room.NeedMatchTeammate }));
                if (prevExactMatch != room.FinalRankingExactMatch)
                {
                    int reason = snap.Event?.Kind == "exact_match_changed" ? snap.Event.IntValue : 0;
                    deferredPushes.Add(() => SafeSendPush(localSession, new NotifyDlcRelinkFinalRankingExactMatchChanged { Enable = room.FinalRankingExactMatch, Reason = reason }));
                }

                // 3. Room state transition (including post-fight rebuild for remote Guests)
                if (prevState == RoomStateFight && room.State == RoomStateNormal || snap.Event?.Kind == "rebuild_after_fight")
                {
                    var rebuiltDto = BuildRoomDataDtoLocked(room);
                    deferredPushes.Add(() => SafeSendPush(localSession, new DlcRebuildRoomAfterFight { RoomData = rebuiltDto }));

                    // If Host's post-fight snapshot still has stale rank/score/name/level for this Guest, push sync_profile back.
                    var refreshedLocal = room.Members.FirstOrDefault(m => m.Session is not null);
                    var hostCopyOfSelf = (snap.Members ?? []).FirstOrDefault(wm =>
                        (!string.IsNullOrEmpty(P2PBridge.NodeId) && string.Equals(wm.PeerId, P2PBridge.NodeId, StringComparison.OrdinalIgnoreCase))
                        || (P2PBridge.SyntheticUid > 0 && wm.WireUid == P2PBridge.SyntheticUid));
                    if (refreshedLocal is not null && hostCopyOfSelf is not null)
                    {
                        var localState = DlcRelinkModule.EnsureState(localSession.player, DlcRelinkModule.Clock(), out _);
                        string expectedHostName = P2PBridge.FormatLocalChatName(refreshedLocal.CachedName);
                        bool hostStale = hostCopyOfSelf.FinalRankingId != localState.FinalRankingId
                            || (hostCopyOfSelf.PlayerData?.WorldNpcData?.FinalRankingId ?? 0) != localState.FinalRankingId
                            || (hostCopyOfSelf.PlayerData?.WorldNpcData?.FinalRankingScore ?? 0) != localState.FinalRankingScore
                            || !string.Equals(hostCopyOfSelf.PlayerData?.Name ?? string.Empty, expectedHostName, StringComparison.Ordinal)
                            || (hostCopyOfSelf.PlayerData?.Level ?? 0) != refreshedLocal.CachedLevel
                            || (hostCopyOfSelf.PlayerData?.HeadPortraitId ?? 0) != refreshedLocal.CachedHeadPortraitId
                            || (hostCopyOfSelf.PlayerData?.HeadFrameId ?? 0) != refreshedLocal.CachedHeadFrameId;
                        if (hostStale)
                        {
                            var selfDto = BuildRoomPlayerDtoLocked(room, refreshedLocal);
                            SendGuestActionToHostLocked(room, "sync_profile", new
                            {
                                character_id = localState.FightCharacterId,
                                ability_score = refreshedLocal.TotalAbilityScore,
                                final_ranking_id = localState.FinalRankingId,
                                final_ranking_score = localState.FinalRankingScore,
                                player_data = selfDto
                            });
                        }
                    }
                }
                else if (prevState != room.State)
                {
                    // Emit DlcMatchNotify while client IsMatching()==true so UiDlcRelinkMatching closes cleanly before Prep UI.
                    if (prevState == RoomStateMatch
                        && room.State is RoomStateMatchSucceed or RoomStateRelinkFinalRankingVoting or RoomStateRelinkFinalRankingPrepare)
                    {
                        var matchedDto = BuildRoomDataDtoLocked(room);
                        deferredPushes.Add(() => SafeSendPush(localSession, new DlcMatchNotify { Code = DlcRelinkModule.CodeSuccess, RoomData = matchedDto }));
                    }
                    deferredPushes.Add(() => SafeSendPush(localSession, new DlcRoomStateNotify { State = room.State }));
                }

                // 4. Vote / Prep transitions & confirms
                if (prevPrepStage != room.PrepStage)
                {
                    if (room.PrepStage == DlcRelinkModule.PrepStageVote)
                    {
                        deferredPushes.Add(() => SafeSendPush(localSession, new NotifyDlcRelinkFinalRankingStart
                        {
                            ChallengeRankId = room.ChallengeRankId,
                            Nodes = room.FinalRankingNodes.Select(n => new DlcRelinkFinalRankingNode { NodeId = n.NodeId, LevelId = n.LevelId, OrderIndex = n.OrderIndex }).ToList(),
                            VoteStartTime = room.VoteStartTime
                        }));
                    }
                    else if (room.PrepStage == DlcRelinkModule.PrepStagePrep)
                    {
                        if (room.SubMode == DlcRelinkModule.RoomSubModeRank)
                        {
                            deferredPushes.Add(() => SafeSendPush(localSession, new NotifyDlcRelinkFinalRankingEnterPrep
                            {
                                ChallengeRankId = room.ChallengeRankId,
                                Nodes = room.FinalRankingNodes.Select(n => new DlcRelinkFinalRankingNode { NodeId = n.NodeId, LevelId = n.LevelId, OrderIndex = n.OrderIndex }).ToList(),
                                PrepStartTime = room.PrepStartTime,
                                LockTime = room.LockTime,
                                PrepEndTime = room.PrepEndTime
                            }));
                        }
                        else
                        {
                            deferredPushes.Add(() => SafeSendPush(localSession, new NotifyDlcRelinkCasualEnterPrep
                            {
                                PrepStartTime = room.PrepStartTime,
                                LockTime = room.LockTime,
                                PrepEndTime = room.PrepEndTime
                            }));
                        }
                    }
                }

                if (!prevConfirmed.SetEquals(room.ConfirmedPlayerIds) && room.PrepStage is DlcRelinkModule.PrepStagePrep or DlcRelinkModule.PrepStageLock)
                {
                    var confirmedList = room.ConfirmedPlayerIds.OrderBy(id => id).ToList();
                    if (room.SubMode == DlcRelinkModule.RoomSubModeRank)
                        deferredPushes.Add(() => SafeSendPush(localSession, new NotifyDlcRelinkFinalRankingPrepConfirmChange { ConfirmedPlayerIds = confirmedList }));
                    else
                        deferredPushes.Add(() => SafeSendPush(localSession, new NotifyDlcRelinkCasualPrepConfirmChange { ConfirmedPlayerIds = confirmedList }));
                }

                if (prevPrepStage != DlcRelinkModule.PrepStageLock && room.PrepStage == DlcRelinkModule.PrepStageLock)
                {
                    if (room.SubMode == DlcRelinkModule.RoomSubModeRank)
                        deferredPushes.Add(() => SafeSendPush(localSession, new NotifyDlcRelinkFinalRankingPrepLock { LockTime = room.LockTime, PrepEndTime = room.PrepEndTime }));
                    else
                        deferredPushes.Add(() => SafeSendPush(localSession, new NotifyDlcRelinkCasualPrepLock { LockTime = room.LockTime, PrepEndTime = room.PrepEndTime }));
                }

                // 5. Transient room events
                if (snap.Event is { } ev)
                {
                    long evFrom = MapWireUidToLocalId(ev.FromWireUid, localPlayerId);
                    long evTarget = MapWireUidToLocalId(ev.TargetWireUid, localPlayerId);
                    switch (ev.Kind)
                    {
                        case "like":
                            deferredPushes.Add(() => SafeSendPush(localSession, new DlcRelinkLikeNotify { FromPlayerId = evFrom, TargetPlayerId = evTarget }));
                            break;
                        case "add_like":
                            deferredPushes.Add(() => SafeSendPush(localSession, new DlcAddLikeNotify { FromPlayerId = evFrom, ToPlayerId = evTarget }));
                            break;
                        case "load_process":
                            deferredPushes.Add(() => SafeSendPush(localSession, new DlcRefreshLoadProcessNotify { PlayerId = evFrom, Process = ev.IntValue }));
                            break;
                    }
                }
            }
        }

        if (dissolveMissingLocalMember)
        {
            DissolveShadowRoomForHost(normalizedHost, roomId, DlcRelinkModule.CodeMatchRoomLeaderForceLeave);
            return;
        }

        FlushPushes(deferredPushes);
    }

    internal static void OnP2PRelinkRoomPeerDisconnected(string roomId, string peerId, uint uid, string reason)
    {
        string normalizedPeer = peerId.Trim().ToLowerInvariant();
        var deferredPushes = new List<Action>();

        lock (RoomLock)
        {
            // Case 1: Local Host lost a remote Guest in `roomId`.
            if (Rooms.TryGetValue(roomId, out var hosted) && !hosted.IsRemoteShadow)
            {
                var remoteMember = hosted.Members.FirstOrDefault(m => string.Equals(m.PeerId, normalizedPeer, StringComparison.OrdinalIgnoreCase));
                if (remoteMember is not null)
                    RemovePlayerFromCurrentRoomLocked(remoteMember.PlayerId, notifySelfKickCode: 0, deferredPushes);
            }
        }
        FlushPushes(deferredPushes);

        // Case 2: Local Guest lost the remote Host for `roomId`.
        DissolveShadowRoomForHost(normalizedPeer, roomId, kickCode: 0);
    }

    internal static void OnP2PPeerDisconnected(string peerId, uint uid, string reason)
    {
        string normalizedPeer = peerId.Trim().ToLowerInvariant();
        var deferredPushes = new List<Action>();
        var shadowRoomsToDissolve = new List<string>();

        lock (RoomLock)
        {
            foreach (var room in Rooms.Values.ToList())
            {
                if (room.IsRemoteShadow)
                {
                    if (string.Equals(room.HostPeerId, normalizedPeer, StringComparison.OrdinalIgnoreCase))
                        shadowRoomsToDissolve.Add(room.RoomId);
                }
                else
                {
                    var remote = room.Members.FirstOrDefault(m => string.Equals(m.PeerId, normalizedPeer, StringComparison.OrdinalIgnoreCase));
                    if (remote is not null)
                        RemovePlayerFromCurrentRoomLocked(remote.PlayerId, notifySelfKickCode: 0, deferredPushes);
                }
            }
        }

        FlushPushes(deferredPushes);
        foreach (string rId in shadowRoomsToDissolve)
            DissolveShadowRoomForHost(normalizedPeer, rId, kickCode: 0);
    }

    private static void DissolveShadowRoomForHost(string hostPeerId, string roomId, int kickCode)
    {
        string normalizedHost = hostPeerId.Trim().ToLowerInvariant();
        string shadowIndexKey = $"{normalizedHost}:{roomId}";
        var deferredPushes = new List<Action>();

        lock (RoomLock)
        {
            if (!RemoteShadowRoomIndex.TryRemove(shadowIndexKey, out string? internalKey))
                return;
            if (!Rooms.TryRemove(internalKey, out var shadow))
                return;
            P2PBridge.UnwatchRelinkRoom(shadow.RoomId);
            // Notify Host best-effort on local disconnect/timeout so Host does not keep a ghost guest.
            if (kickCode == 0 && !string.IsNullOrEmpty(normalizedHost))
                P2PBridge.SendRelinkRoomLeave(normalizedHost, shadow.RoomId, reason: 0);

            int resolvedCode = kickCode > 0
                ? kickCode
                : (shadow.State != RoomStateFight && shadow.PrepStage != DlcRelinkModule.PrepStageNone
                    ? (shadow.SubMode == DlcRelinkModule.RoomSubModeRank
                        ? DlcRelinkModule.CodeFinalRankingRoomDissolvedByLeave
                        : DlcRelinkModule.CodeRelinkPrepareRoomDissolvedByLeave)
                    : DlcRelinkModule.CodeMatchRoomLeaderForceLeave);

            foreach (var m in shadow.Members)
            {
                PlayerRoomIndex.TryRemove(m.PlayerId, out _);
                if (m.Session is not null)
                {
                    var s = m.Session;
                    deferredPushes.Add(() => SafeSendPush(s, new DlcKickOutNotify { Code = resolvedCode }));
                }
            }
            shadow.Members.Clear();
        }

        FlushPushes(deferredPushes);
    }
}
