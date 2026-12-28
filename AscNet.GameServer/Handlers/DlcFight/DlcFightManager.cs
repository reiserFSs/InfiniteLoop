using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using AscNet.Common.MsgPack;
using AscNet.Common.MsgPack.DlcFight;
using AscNet.GameServer.P2P;
using MessagePack;
using Newtonsoft.Json;

namespace AscNet.GameServer.Handlers.DlcFight;

/// <summary>
/// Registry and coordinator for Phase 2 (Solo Online) and Phase 3 (2-3 Player P2P Co-op) Relink fights.
/// Owns fight session allocation, <see cref="NewJoinWorldNotify"/> dispatch, second-socket
/// <see cref="JoinWorldRequest"/> authentication, and <see cref="P2PBridge"/> fight-frame integration.
/// </summary>
public static class DlcFightManager
{
    private const int CodeJoinWorldNotFound = 1023;
    private const long RejoinExpireWindowSeconds = 300;

    private static readonly ConcurrentDictionary<string, DlcFightSession> FightsById = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<long, DlcFightSession> FightsByWorldNo = new();
    private static long _nextWorldNo = 902_000_000;
    private static int _p2pWired;

    /// <summary>Deterministic clock seam in seconds for tests; defaults to monotonic stopwatch time.</summary>
    internal static Func<double> ClockSeconds { get; set; } = () => (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;

    /// <summary>Test override for Phase 3 ready barrier timeout (ms); null uses 10,000 ms.</summary>
    internal static int? ReadyBarrierTimeoutMsOverride { get; set; }

    /// <summary>Test override for multi-player loading-stage barrier timeout (ms); null uses 15,000 ms.</summary>
    internal static int? LoadingStageBarrierTimeoutMsOverride { get; set; }

    /// <summary>Test override for post-settle delay before <c>RpcFinishFight</c> (ms); null uses retail-like delay.</summary>
    internal static int? PostSettleFinishDelayMsOverride { get; set; }

    /// <summary>Set false in deterministic tests that drive <see cref="DlcFightSession.TickArbitrators"/> manually.</summary>
    internal static bool EnableBackgroundWrestleTick { get; set; } = true;

    /// <summary>Optional test override for resolving the local player's main session on remote fight launch.</summary>
    internal static Func<long, Session?>? LocalMainSessionResolverOverride { get; set; }

    /// <summary>
    /// Idempotently wires <see cref="DlcRoomModule.OnRoomReadyToLaunchFight"/> and <see cref="P2PBridge"/>
    /// fight events. Called from <see cref="Server.Start"/> and test setup.
    /// </summary>
    public static void EnsureInitialized()
    {
        DlcRoomModule.OnRoomReadyToLaunchFight = spec => _ = LaunchFromRoom(spec);
        if (Interlocked.CompareExchange(ref _p2pWired, 1, 0) == 0)
        {
            P2PBridge.RelinkFightStartReceived += OnRemoteFightStartReceived;
            P2PBridge.RelinkFightFrameReceived += OnRemoteFightFrameReceived;
            P2PBridge.RelinkFightPeerDisconnected += OnRemoteFightPeerDisconnected;
        }
    }

    internal static void ResetForTests()
    {
        foreach (var fight in FightsById.Values.ToList())
            fight.FinishFightNow(aborted: true);
        FightsById.Clear();
        FightsByWorldNo.Clear();
        _nextWorldNo = 902_000_000;
        ClockSeconds = () => (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;
        ReadyBarrierTimeoutMsOverride = null;
        LoadingStageBarrierTimeoutMsOverride = null;
        PostSettleFinishDelayMsOverride = null;
        DlcFightSession.HostStartFightLeadTimeoutMsOverride = null;
        EnableBackgroundWrestleTick = true;
        LocalMainSessionResolverOverride = null;
    }

    internal static DlcFightSession? GetFightById(string fightId) =>
        FightsById.TryGetValue(fightId, out var fight) ? fight : null;

    internal static DlcFightSession? GetFightByWorldNo(long worldNo) =>
        FightsByWorldNo.TryGetValue(worldNo, out var fight) ? fight : null;

    /// <summary>
    /// Host/Solo entry point invoked by <see cref="DlcRoomModule"/> when Prep Lock finishes (or <c>DlcEnterWorldRequest</c>).
    /// Allocates <c>WorldNo</c> &amp; per-player tokens, joins the P2P fight stream if remote Guests are present,
    /// sends <c>relink_fight_start</c> to remote Guests, and pushes <see cref="NewJoinWorldNotify"/> on local main session(s).
    /// </summary>
    internal static DlcFightSession LaunchFromRoom(DlcRoomFightLaunchSpec spec)
    {
        if (FightsById.TryGetValue(spec.FightId, out var existing) && !existing.IsDisposed)
            existing.FinishFightNow(aborted: true);

        long worldNo = Interlocked.Increment(ref _nextWorldNo);
        long nowUnix = DlcRelinkModule.Clock().ToUnixTimeSeconds();
        int serverSeed = unchecked((int)(worldNo * 31 + spec.LevelId * 17 + nowUnix));

        var participants = new List<DlcFightParticipantState>(spec.Participants.Count);
        foreach (var p in spec.Participants.OrderBy(x => x.ControllerId))
        {
            participants.Add(new DlcFightParticipantState
            {
                ControllerId = p.ControllerId,
                LocalPlayerId = p.PlayerId,
                WireUid = p.WireUid,
                PeerId = p.PeerId ?? string.Empty,
                Name = p.PlayerData.Name ?? string.Empty,
                IsLeader = p.PlayerData.Leader,
                HeadPortraitId = p.PlayerData.HeadPortraitId,
                HeadFrameId = p.PlayerData.HeadFrameId,
                Seed = unchecked(serverSeed + p.ControllerId * 7919),
                Token = GenerateToken(),
                IsLocal = p.IsLocal,
                MainSession = p.MainSession,
                NpcData = p.PlayerData.WorldNpcData ?? new DlcRoomWorldNpcData()
            });
        }

        var fight = new DlcFightSession(
            fightId: spec.FightId,
            roomId: spec.RoomId,
            worldNo: worldNo,
            worldId: spec.WorldId,
            levelId: spec.LevelId,
            subMode: spec.SubMode,
            challengeRankId: spec.ChallengeRankId,
            finalRankingNodes: spec.FinalRankingNodes ?? new List<DlcRelinkFinalRankingNode>(),
            serverSeed: serverSeed,
            isHost: true,
            localControllerId: DlcFightSnapshotBuilder.MasterControllerId,
            hostPeerId: spec.HostPeerId ?? string.Empty,
            participants: participants,
            clockSeconds: ClockSeconds,
            onFightFinished: spec.OnFightFinished ?? (_ => { }),
            onDisposed: UnregisterFight);

        FightsById[fight.FightId] = fight;
        FightsByWorldNo[fight.WorldNo] = fight;
        fight.StartBackgroundLoops();

        // Phase 3 P2P launch sync: open fight-frame stream and send canonical start payload to each remote Guest.
        var remotePeers = participants
            .Where(p => !p.IsLocal && !string.IsNullOrEmpty(p.PeerId))
            .ToList();

        if (remotePeers.Count > 0)
        {
            P2PBridge.JoinRelinkFight(
                fight.FightId,
                DlcFightSnapshotBuilder.MasterControllerId,
                remotePeers.Select(p => new P2PRelinkFightPeer { PeerId = p.PeerId, CtrlId = p.ControllerId }).ToList());

            foreach (var guest in remotePeers)
            {
                var wirePayload = BuildRemoteFightStartPayload(fight, guest.ControllerId);
                P2PBridge.SendRelinkFightStart(
                    guest.PeerId,
                    fight.RoomId,
                    fight.FightId,
                    JsonConvert.SerializeObject(wirePayload));
            }
        }

        // Push NewJoinWorldNotify on every local participant's main session (Host in P2P, or all local sessions in tests).
        int tcpPort = Common.Common.config.GameServer.Port;
        foreach (var localP in participants.Where(p => p.IsLocal && p.MainSession is not null))
        {
            localP.MainSession!.SendPush(new NewJoinWorldNotify
            {
                IpAddress = ResolveFightNotifyHost(localP.MainSession),
                Port = tcpPort,
                WorldNo = fight.WorldNo,
                Token = localP.Token,
                ReJoinWorldExpireTime = nowUnix + RejoinExpireWindowSeconds,
                Result = 0,
                WorldId = fight.WorldId
            });
        }

        return fight;
    }

    /// <summary>
    /// Guest-side entry point when <see cref="P2PBridge.RelinkFightStartReceived"/> fires from the Host.
    /// Verifies the local player belongs to an active shadow room hosted by <paramref name="fromPeerId"/>,
    /// allocates the Guest <see cref="DlcFightSession"/>, joins the P2P fight stream, and pushes
    /// <see cref="NewJoinWorldNotify"/> on the local Guest's main session.
    /// </summary>
    internal static void OnRemoteFightStartReceived(string fromPeerId, uint fromUid, string roomId, string fightId, string payloadJson)
    {
        RemoteFightStartWirePayload? wire;
        try
        {
            wire = JsonConvert.DeserializeObject<RemoteFightStartWirePayload>(payloadJson);
        }
        catch
        {
            return;
        }
        if (wire is null || wire.TargetControllerId <= 1 || wire.Participants.Count == 0)
            return;

        string resolvedFightId = string.IsNullOrEmpty(wire.FightId) ? fightId : wire.FightId;
        string resolvedRoomId = string.IsNullOrEmpty(wire.RoomId) ? roomId : wire.RoomId;
        if (string.IsNullOrEmpty(resolvedFightId))
            return;

        // Reject duplicate relink_fight_start for an already active fight.
        if (FightsById.TryGetValue(resolvedFightId, out var existing) && !existing.IsDisposed)
            return;

        var targetWire = wire.Participants.FirstOrDefault(p => p.ControllerId == wire.TargetControllerId);
        if (targetWire is null)
            return;

        Session? localMain = ResolveLocalGuestMainSession(fromPeerId, resolvedRoomId, targetWire.LocalPlayerId, targetWire.WireUid);
        if (localMain is null || localMain.State is not SessionState.Authenticated)
            return;

        long realLocalPlayerId = localMain.player.PlayerData.Id;
        long localWorldNo = Interlocked.Increment(ref _nextWorldNo);
        string localToken = string.IsNullOrEmpty(wire.GuestToken) ? GenerateToken() : wire.GuestToken;

        var participants = new List<DlcFightParticipantState>(wire.Participants.Count);
        foreach (var wp in wire.Participants.OrderBy(p => p.ControllerId))
        {
            bool isSelf = wp.ControllerId == wire.TargetControllerId;
            participants.Add(new DlcFightParticipantState
            {
                ControllerId = wp.ControllerId,
                LocalPlayerId = isSelf ? realLocalPlayerId : wp.LocalPlayerId,
                WireUid = wp.WireUid,
                PeerId = wp.ControllerId == DlcFightSnapshotBuilder.MasterControllerId && string.IsNullOrEmpty(wp.PeerId)
                    ? fromPeerId
                    : (wp.PeerId ?? string.Empty),
                Name = isSelf ? (localMain.player.PlayerData.Name ?? wp.Name) : wp.Name,
                IsLeader = wp.IsLeader,
                HeadPortraitId = isSelf ? (int)localMain.player.PlayerData.CurrHeadPortraitId : wp.HeadPortraitId,
                HeadFrameId = isSelf ? (int)localMain.player.PlayerData.CurrHeadFrameId : wp.HeadFrameId,
                Seed = wp.Seed,
                Token = isSelf ? localToken : string.Empty,
                IsLocal = isSelf,
                MainSession = isSelf ? localMain : null,
                NpcData = wp.NpcData ?? new DlcRoomWorldNpcData()
            });
        }

        var fight = new DlcFightSession(
            fightId: resolvedFightId,
            roomId: resolvedRoomId,
            worldNo: localWorldNo,
            worldId: wire.WorldId,
            levelId: wire.LevelId,
            subMode: wire.SubMode,
            challengeRankId: wire.ChallengeRankId,
            finalRankingNodes: wire.FinalRankingNodes ?? new List<DlcRelinkFinalRankingNode>(),
            serverSeed: wire.ServerSeed,
            isHost: false,
            localControllerId: wire.TargetControllerId,
            hostPeerId: fromPeerId,
            participants: participants,
            clockSeconds: ClockSeconds,
            onFightFinished: _ => { },
            onDisposed: UnregisterFight);

        if (!FightsById.TryAdd(fight.FightId, fight))
            return;
        FightsByWorldNo[fight.WorldNo] = fight;
        fight.StartBackgroundLoops();

        var remotePeers = participants
            .Where(p => !p.IsLocal && !string.IsNullOrEmpty(p.PeerId))
            .Select(p => new P2PRelinkFightPeer { PeerId = p.PeerId, CtrlId = p.ControllerId })
            .ToList();

        P2PBridge.JoinRelinkFight(fight.FightId, wire.TargetControllerId, remotePeers);

        long nowUnix = DlcRelinkModule.Clock().ToUnixTimeSeconds();
        localMain.SendPush(new NewJoinWorldNotify
        {
            IpAddress = ResolveFightNotifyHost(localMain),
            Port = Common.Common.config.GameServer.Port,
            WorldNo = fight.WorldNo,
            Token = localToken,
            ReJoinWorldExpireTime = nowUnix + RejoinExpireWindowSeconds,
            Result = 0,
            WorldId = fight.WorldId
        });
    }

    private static void OnRemoteFightFrameReceived(
        string fromPeerId,
        string fightId,
        byte fromCtrlId,
        byte toCtrlId,
        string packetName,
        byte[] rawBytes)
    {
        if (FightsById.TryGetValue(fightId, out var fight))
            fight.HandleRemoteP2PFrame(fromPeerId, fromCtrlId, toCtrlId, packetName, rawBytes);
    }

    private static void OnRemoteFightPeerDisconnected(string peerId, string? fightId, byte ctrlId, string reason)
    {
        if (!string.IsNullOrEmpty(fightId))
        {
            if (FightsById.TryGetValue(fightId, out var fight))
                fight.HandleRemotePeerDisconnected(peerId, ctrlId, reason);
            return;
        }

        foreach (var fight in FightsById.Values.ToList())
            fight.HandleRemotePeerDisconnected(peerId, ctrlId, reason);
    }

    // ---- WorldModule & Session Entry Points ----

    public static void HandleJoinWorld(Session session, Packet.Request packet)
    {
        MessagePackSerializerOptions opts = session.IsPlaintextFightTransport
            ? Packet.PreLoginPlaintextInboundOptions
            : Packet.PreLoginInboundOptions;
        JoinWorldRequest req = packet.Deserialize<JoinWorldRequest>(opts);
        if (req is null
            || !FightsByWorldNo.TryGetValue(req.WorldNo, out var fight)
            || !fight.HandleJoinWorld(session, packet, req))
        {
            session.SendResponse(new JoinWorldResponse { Code = CodeJoinWorldNotFound }, packet.Id);
        }
    }

    public static void HandleCancelJoinWorld(Session session, Packet.Request packet)
    {
        MessagePackSerializerOptions opts = session.IsPlaintextFightTransport
            ? Packet.PreLoginPlaintextInboundOptions
            : Packet.PreLoginInboundOptions;
        CancelJoinWorldRequest req = packet.Deserialize<CancelJoinWorldRequest>(opts);
        if (req is not null
            && FightsByWorldNo.TryGetValue(req.WorldNo, out var fight)
            && fight.TryAuthenticateJoin(req.WorldNo, req.PlayerId, req.Token, out var matched)
            && matched is not null)
        {
            fight.HandleControllerLeaveOrDisconnect(matched.ControllerId, isVoluntaryLeave: true);
        }
        session.SendResponse(new CancelJoinWorldResponse { Code = 0 }, packet.Id);
    }

    public static void HandleFightSocketRequest(Session session, DlcFightSocketContext ctx, Packet.Request request)
    {
        if (FightsById.TryGetValue(ctx.FightId, out var fight))
        {
            fight.HandleFightSocketRequest(session, ctx, request);
            return;
        }

        string name = request.Name ?? string.Empty;
        if (name == "FightHeartbeatRequest")
            session.SendResponse(new FightHeartbeatResponse { Code = 0 }, request.Id);
        else if (name == "LeaveWorldRequest")
            session.SendResponse(new LeaveWorldResponse { Code = 0 }, request.Id);
        else if (name == "LeaveFightRequest")
            session.SendResponse(new LeaveFightResponse { Code = 0 }, request.Id);
        else if (Session.IsSafeRpcIdentifier(name))
            session.SendResponse(
                (name.EndsWith("Request", StringComparison.Ordinal) ? name[..^7] : name) + "Response",
                MessagePack.MessagePackSerializer.Serialize(new Dictionary<string, int> { ["Code"] = 0 }),
                request.Id);
    }

    public static void HandleFightSocketPush(Session session, DlcFightSocketContext ctx, Packet.Push push)
    {
        if (FightsById.TryGetValue(ctx.FightId, out var fight))
            fight.HandleFightSocketPush(session, ctx, push);
    }

    public static void OnFightSocketDisconnect(Session session, DlcFightSocketContext ctx)
    {
        if (FightsById.TryGetValue(ctx.FightId, out var fight))
            fight.HandleControllerLeaveOrDisconnect(ctx.ControllerId, isVoluntaryLeave: false);
    }

    private static void UnregisterFight(DlcFightSession fight)
    {
        FightsById.TryRemove(KeyValuePair.Create(fight.FightId, fight));
        FightsByWorldNo.TryRemove(KeyValuePair.Create(fight.WorldNo, fight));
    }

    /// <summary>
    /// Resolves the local Guest's authenticated main session strictly from an active remote shadow room
    /// hosted by <paramref name="fromPeerId"/> matching <paramref name="roomId"/> (prevents unsolicited
    /// P2P fight-launch hijacking even when peers share local DB UID 10001).
    /// </summary>
    private static Session? ResolveLocalGuestMainSession(string fromPeerId, string roomId, long hintPlayerId, uint wireUid)
    {
        if (LocalMainSessionResolverOverride is { } resolver)
            return resolver(hintPlayerId) ?? (wireUid > 0 ? resolver(wireUid) : null);

        static bool MatchesExpectedShadowRoom(Session s, string hostPeer, string expectedRoomId)
        {
            if (s.State is not SessionState.Authenticated)
                return false;
            var room = DlcRoomModule.GetRoomForPlayer(s.player.PlayerData.Id);
            return room is not null
                && room.IsRemoteShadow
                && string.Equals(room.HostPeerId, hostPeer, StringComparison.OrdinalIgnoreCase)
                && (string.IsNullOrEmpty(expectedRoomId) || string.Equals(room.RoomId, expectedRoomId, StringComparison.Ordinal));
        }

        if (hintPlayerId > 0
            && DlcRoomModule.TryGetLocalMemberSession(hintPlayerId, out var byHint)
            && byHint is not null
            && MatchesExpectedShadowRoom(byHint, fromPeerId, roomId))
            return byHint;

        if (Server.IsInstanceCreated)
        {
            foreach (var session in Server.Instance.Sessions.Values)
            {
                if (MatchesExpectedShadowRoom(session, fromPeerId, roomId))
                    return session;
            }
        }

        return null;
    }

    internal static string ResolveFightNotifyHost(Session? mainSession = null)
    {
        IPAddress? localBindAddress = null;
        if (mainSession is not null)
        {
            try { localBindAddress = (mainSession.client?.Client?.LocalEndPoint as IPEndPoint)?.Address; }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }

        return ResolveFightNotifyHost(
            Common.Common.config.GameServer.Host,
            androidLocalMode: Environment.GetEnvironmentVariable("ASCNET_ANDROID_LOCAL_MODE") == "1",
            isAndroidClient: mainSession?.IsAndroidClient == true,
            remoteAddress: mainSession?.RemoteAddress,
            localBindAddress: localBindAddress);
    }

    internal static string ResolveFightNotifyHost(
        string? configuredHost,
        bool androidLocalMode,
        bool isAndroidClient,
        IPAddress? remoteAddress,
        IPAddress? localBindAddress)
    {
        if (isAndroidClient && androidLocalMode)
            return "127.0.0.1";

        string host = (configuredHost ?? string.Empty).Trim().TrimEnd('/');
        if (Uri.TryCreate(host, UriKind.Absolute, out Uri? uri) && !string.IsNullOrEmpty(uri.DnsSafeHost))
            host = uri.DnsSafeHost;

        bool isWildcardOrLoopback = string.IsNullOrEmpty(host)
            || host is "0.0.0.0" or "::" or "*" or "127.0.0.1" or "::1"
            || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase);

        if (!isWildcardOrLoopback)
            return host;

        IPAddress? normalizedRemote = remoteAddress is not null && remoteAddress.IsIPv4MappedToIPv6
            ? remoteAddress.MapToIPv4()
            : remoteAddress;
        if (normalizedRemote is not null && !IPAddress.IsLoopback(normalizedRemote) && localBindAddress is not null)
        {
            IPAddress normalizedLocal = localBindAddress.IsIPv4MappedToIPv6
                ? localBindAddress.MapToIPv4()
                : localBindAddress;
            if (!normalizedLocal.Equals(IPAddress.Any)
                && !normalizedLocal.Equals(IPAddress.IPv6Any)
                && !IPAddress.IsLoopback(normalizedLocal)
                && !normalizedLocal.IsIPv6LinkLocal)
                return normalizedLocal.ToString();
        }

        return "127.0.0.1";
    }

    private static RemoteFightStartWirePayload BuildRemoteFightStartPayload(DlcFightSession fight, byte targetCtrlId)
    {
        var guest = fight.Participants.First(p => p.ControllerId == targetCtrlId);
        return new RemoteFightStartWirePayload
        {
            FightId = fight.FightId,
            RoomId = fight.RoomId,
            WorldId = fight.WorldId,
            LevelId = fight.CurrentLevelId,
            SubMode = fight.SubMode,
            ChallengeRankId = fight.ChallengeRankId,
            FinalRankingNodes = fight.FinalRankingNodes,
            ServerSeed = fight.ServerSeed,
            TargetControllerId = targetCtrlId,
            GuestToken = guest.Token,
            Participants = fight.Participants.Select(p => new RemoteFightStartParticipantWire
            {
                ControllerId = p.ControllerId,
                LocalPlayerId = p.LocalPlayerId,
                WireUid = p.WireUid,
                PeerId = p.PeerId,
                Name = p.Name,
                IsLeader = p.IsLeader,
                HeadPortraitId = p.HeadPortraitId,
                HeadFrameId = p.HeadFrameId,
                Seed = p.Seed,
                NpcData = p.NpcData
            }).ToList()
        };
    }

    private static string GenerateToken()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private sealed class RemoteFightStartWirePayload
    {
        public string FightId { get; set; } = string.Empty;
        public string RoomId { get; set; } = string.Empty;
        public int WorldId { get; set; }
        public int LevelId { get; set; }
        public int SubMode { get; set; }
        public int ChallengeRankId { get; set; }
        public List<DlcRelinkFinalRankingNode> FinalRankingNodes { get; set; } = new();
        public int ServerSeed { get; set; }
        public byte TargetControllerId { get; set; }
        public string GuestToken { get; set; } = string.Empty;
        public List<RemoteFightStartParticipantWire> Participants { get; set; } = new();
    }

    private sealed class RemoteFightStartParticipantWire
    {
        public byte ControllerId { get; set; }
        public long LocalPlayerId { get; set; }
        public uint WireUid { get; set; }
        public string PeerId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public bool IsLeader { get; set; }
        public int HeadPortraitId { get; set; }
        public int HeadFrameId { get; set; }
        public int Seed { get; set; }
        public DlcRoomWorldNpcData? NpcData { get; set; }
    }
}
