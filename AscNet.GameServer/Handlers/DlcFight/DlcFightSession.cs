using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.MsgPack.DlcFight;
using AscNet.GameServer.Handlers.BigWorld;
using AscNet.GameServer.P2P;
using MessagePack;
using Newtonsoft.Json;

namespace AscNet.GameServer.Handlers.DlcFight;

internal sealed class DlcFightParticipantState
{
    public byte ControllerId { get; init; }
    public long LocalPlayerId { get; init; }
    public uint WireUid { get; init; }
    public string PeerId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public bool IsLeader { get; init; }
    public int HeadPortraitId { get; init; }
    public int HeadFrameId { get; init; }
    public int Seed { get; init; }
    public string Token { get; init; } = string.Empty;
    public bool IsLocal { get; init; }
    public Session? MainSession { get; init; }
    public DlcRoomWorldNpcData NpcData { get; init; } = new();

    // Per-participant outbound ordering gate (never acquired inside DlcFightSession._gate):
    // guarantees JoinWorldResponse -> pre-join/replayed actors -> live pushes arrive in strict TCP order.
    public object OutboundGate { get; } = new();
    public bool JoinResponseFlushed { get; set; }
    public List<(string PacketName, byte[] RawBytes)> PostJoinPendingQueue { get; } = new();

    // Runtime fight-socket & barrier state (guarded by DlcFightSession._gate).
    public Session? FightSession { get; set; }
    public int PendingJoinPacketId { get; set; }
    public bool JoinRequestReceived { get; set; }
    public bool JoinResponseQueued { get; set; }
    public bool HasLeft { get; set; }
    public bool ReplayedInitialActors { get; set; }
    public bool LoadCompleted { get; set; }
    public bool StartFightSent { get; set; }
    public bool EnteredCurrentLevel { get; set; }
    public bool BeginCheckRLObjectSent { get; set; }
    public bool RLObjectLoadCompleted { get; set; }
    public bool BeginUpdateLevelSent { get; set; }
    public List<(string PacketName, byte[] RawBytes)> PreJoinPushBuffer { get; } = new();
}

/// <summary>
/// Runtime state machine for a single online Relink fight (Phase 2 Solo Online &amp; Phase 3 2-3 Player Co-op).
/// Runs authoritative arbitrators (Wrestle2, SkipVote, LevelMemory/Settlement, StageSwitch) strictly on the Host;
/// relays combat <c>XRpc*</c> frames between local fight sockets and remote P2P peers via <see cref="P2PBridge"/>.
/// </summary>
internal sealed class DlcFightSession
{
    internal const string ControlPeerJoined = "__AscNetPeerJoined";
    internal const string ControlStartBarrierRelease = "__AscNetStartBarrierRelease";
    internal const string ControlPeerLoadComplete = "__AscNetPeerLoadComplete";
    internal const string ControlStartFightNotify = "__AscNetStartFightNotify";
    internal const string ControlRequestReplay = "__AscNetRequestReplay";
    internal const string ControlRelinkSettle = "__AscNetRelinkSettle";
    internal const string ControlHostAbort = "__AscNetHostAbort";
    internal const string ControlGuestLeave = "__AscNetGuestLeave";

    private const int LevelProcessActorUuid = 1;
    private const int LevelMemoryKeySettlementOutcome = 133027; // 1 = Win, 0 = Defeat
    private const int LevelMemoryKeyBossLostHpPercent = 133026;
    private const int LevelMemoryKeyStagePhase = 40001; // Boss: 7=WinPortal, 100=LoseCloseUI; Mob (9025..9029): 1=Win, 2=Lose
    private const int LevelMemoryKeyPortalState = 902502;
    private const int MaxReplayBufferEntries = 2048;

    private static int _hostStartFightLeadTimeoutMsOverride = -1; // -1 = default (3000ms); 0 = disabled; >0 = custom ms.

    internal static int? HostStartFightLeadTimeoutMsOverride
    {
        get
        {
            int v = Volatile.Read(ref _hostStartFightLeadTimeoutMsOverride);
            return v < 0 ? null : v;
        }
        set => Volatile.Write(ref _hostStartFightLeadTimeoutMsOverride, value is int ms ? Math.Max(0, ms) : -1);
    }

    private readonly object _gate = new();
    private readonly Func<double> _clockSeconds;
    private readonly Action<DlcRoomFightFinishedInfo> _onFightFinished;
    private readonly Action<DlcFightSession> _onDisposed;

    private readonly Dictionary<byte, DlcFightParticipantState> _byController = new();
    private readonly Dictionary<int, int> _actorNpcTemplates = new();
    private readonly Dictionary<int, byte> _actorControllers = new();
    private readonly HashSet<int> _hostileNpcUuids = new();
    private readonly HashSet<int> _attribAppliedNpcUuids = new();
    private readonly List<(int ActorUuid, byte SourceControllerId, string PacketName, byte[] RawBytes)> _stageReplicateBuffer = new();
    private readonly List<int> _clearedLevelIds = new();

    private readonly DlcFightWrestle2Arbitrator? _wrestle2;
    private readonly DlcFightSkipVoteArbitrator? _skipVote;

    private CancellationTokenSource? _barrierCts;
    private CancellationTokenSource? _loadCompleteBarrierCts;
    private CancellationTokenSource? _hostEnterStartFightCts;
    private CancellationTokenSource? _enterLevelBarrierCts;
    private CancellationTokenSource? _rlObjectBarrierCts;
    private CancellationTokenSource? _tickCts;
    private CancellationTokenSource? _finishCts;

    private bool _barrierReleased;
    private bool _startFightReleased;
    private bool _guestStartFightReleased;
    private bool _stageSettled;
    private bool _fightSettled;
    private bool _fightWon;
    private bool _aborting;
    private bool _guestFinishRpcDelivered;
    private bool _disposed;
    private bool _beginCheckRLObjectSent;
    private bool _beginUpdateLevelSent;
    private bool _portalCompleteObserved;
    private int _stageIndex;
    private int _bossLostHpPercent;
    private int _dropActorUuid;
    private int _lastDeadBossUuid;
    private double _fightStartSeconds;
    private double _stageStartSeconds;

    public string FightId { get; }
    public string RoomId { get; }
    public long WorldNo { get; }
    public int WorldId { get; }
    public int InitialLevelId { get; }
    public int CurrentLevelId { get; private set; }
    public int SubMode { get; }
    public int ChallengeRankId { get; }
    public List<DlcRelinkFinalRankingNode> FinalRankingNodes { get; }
    public int ServerSeed { get; }
    public bool IsHost { get; }
    public byte LocalControllerId { get; }
    public string HostPeerId { get; }
    public bool HasRemoteP2PPeers { get; }
    public IReadOnlyList<DlcFightParticipantState> Participants { get; }

    public bool IsDisposed => Volatile.Read(ref _disposed);
    public bool IsBarrierReleased { get { lock (_gate) return _barrierReleased; } }
    public bool IsFightSettled { get { lock (_gate) return _fightSettled; } }
    public float ElapsedTotalSeconds => (float)Math.Max(0.0, _clockSeconds() - _fightStartSeconds);
    public float ElapsedLevelSeconds => (float)Math.Max(0.0, _clockSeconds() - _stageStartSeconds);
    internal DlcFightWrestle2Arbitrator? Wrestle2 => _wrestle2;
    internal DlcFightSkipVoteArbitrator? SkipVote => _skipVote;

    public DlcFightSession(
        string fightId,
        string roomId,
        long worldNo,
        int worldId,
        int levelId,
        int subMode,
        int challengeRankId,
        List<DlcRelinkFinalRankingNode> finalRankingNodes,
        int serverSeed,
        bool isHost,
        byte localControllerId,
        string hostPeerId,
        List<DlcFightParticipantState> participants,
        Func<double> clockSeconds,
        Action<DlcRoomFightFinishedInfo> onFightFinished,
        Action<DlcFightSession> onDisposed)
    {
        FightId = fightId;
        RoomId = roomId;
        WorldNo = worldNo;
        WorldId = worldId;
        InitialLevelId = levelId;
        CurrentLevelId = levelId;
        SubMode = subMode;
        ChallengeRankId = challengeRankId;
        FinalRankingNodes = finalRankingNodes;
        ServerSeed = serverSeed;
        IsHost = isHost;
        LocalControllerId = localControllerId;
        HostPeerId = hostPeerId;
        Participants = participants;
        HasRemoteP2PPeers = participants.Any(p => !p.IsLocal && !string.IsNullOrEmpty(p.PeerId));
        _clockSeconds = clockSeconds;
        _onFightFinished = onFightFinished;
        _onDisposed = onDisposed;

        _fightStartSeconds = clockSeconds();
        _stageStartSeconds = _fightStartSeconds;

        foreach (var p in participants)
            _byController[p.ControllerId] = p;

        if (participants.Count <= 1)
            _barrierReleased = true;

        if (isHost)
        {
            _wrestle2 = new DlcFightWrestle2Arbitrator(
                broadcastActorAction: (rpcName, args, actorUuid) =>
                    BroadcastServerAuthoritativeLocked("XRpcActorAction",
                        DlcFightXRpcCodec.BuildActorAction(rpcName, args, CurrentLevelId, actorUuid, targetControllerId: 0)),
                getNowSeconds: _clockSeconds,
                resolveNpcTemplateId: uuid => _actorNpcTemplates.GetValueOrDefault(uuid, 0),
                resolveActorControllerId: uuid => _actorControllers.GetValueOrDefault(uuid, (byte)0));

            _skipVote = new DlcFightSkipVoteArbitrator(
                broadcastActorAction: (rpcName, args, actorUuid) =>
                    BroadcastServerAuthoritativeLocked("XRpcActorAction",
                        DlcFightXRpcCodec.BuildActorAction(rpcName, args, CurrentLevelId, actorUuid, targetControllerId: 0)),
                getActiveControllerCount: () => _byController.Values.Count(p => !p.HasLeft));
        }
    }

    // Pending actions collected during synchronous arbitrator calls inside _gate.
    private readonly List<Action> _arbitratorDeferred = new();

    private void BroadcastServerAuthoritativeLocked(string packetName, byte[] rawBytes)
    {
        EnqueueDeliverToAllLocalLocked(packetName, rawBytes, excludeControllerId: 0, _arbitratorDeferred);
        if (HasRemoteP2PPeers)
            _arbitratorDeferred.Add(() => P2PBridge.SendRelinkFightFrame(FightId, DlcFightSnapshotBuilder.MasterControllerId, 0, packetName, rawBytes));
    }

    private void FlushArbitratorDeferred(List<Action> target)
    {
        if (_arbitratorDeferred.Count == 0)
            return;
        target.AddRange(_arbitratorDeferred);
        _arbitratorDeferred.Clear();
    }

    /// <summary>
    /// Maps a participant's identity for a specific viewer controller so that:
    /// - A viewer's own entry ALWAYS equals that viewer's local DB <c>PlayerId</c> (binding <c>CurrentController</c>).
    /// - Remote peers use their unique <c>WireUid</c> (avoiding collisions when two peers share local DB UID 10001).
    /// </summary>
    public long ResolvePlayerIdForViewer(byte subjectControllerId, byte viewerControllerId)
    {
        if (!_byController.TryGetValue(subjectControllerId, out var subject))
            return subjectControllerId;
        if (subjectControllerId == viewerControllerId)
            return subject.LocalPlayerId;

        long viewerLocalId = _byController.TryGetValue(viewerControllerId, out var viewer) ? viewer.LocalPlayerId : 0;
        if (subject.WireUid > 0 && subject.WireUid != viewerLocalId)
            return subject.WireUid;
        if (subject.LocalPlayerId > 0 && subject.LocalPlayerId != viewerLocalId)
            return subject.LocalPlayerId;
        return 0x4000_0000L + subject.ControllerId;
    }

    public bool TryAuthenticateJoin(long worldNo, long playerId, string token, out DlcFightParticipantState? matched)
    {
        matched = null;
        if (worldNo != WorldNo || string.IsNullOrEmpty(token))
            return false;

        lock (_gate)
        {
            if (_disposed || _fightSettled)
                return false;

            foreach (var p in _byController.Values)
            {
                if (!p.IsLocal || p.HasLeft)
                    continue;
                if (string.Equals(p.Token, token, StringComparison.Ordinal)
                    && (p.LocalPlayerId == playerId || p.WireUid == playerId))
                {
                    matched = p;
                    return true;
                }
            }
        }
        return false;
    }

    public void StartBackgroundLoops()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            if (Participants.Count > 1 && !_barrierReleased)
            {
                _barrierCts = new CancellationTokenSource();
                int timeoutMs = DlcFightManager.ReadyBarrierTimeoutMsOverride ?? 10_000;
                if (timeoutMs > 0)
                {
                    CancellationToken ct = _barrierCts.Token;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await Task.Delay(timeoutMs, ct).ConfigureAwait(false);
                            ReleaseReadyBarrier(timedOut: true);
                        }
                        catch (OperationCanceledException) { }
                    });
                }
            }

            if (IsHost && DlcFightManager.EnableBackgroundWrestleTick)
            {
                _tickCts = new CancellationTokenSource();
                CancellationToken ct = _tickCts.Token;
                _ = Task.Run(async () =>
                {
                    using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(50));
                    try
                    {
                        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                            TickArbitrators();
                    }
                    catch (OperationCanceledException) { }
                });
            }
        }
    }

    /// <summary>Deterministic manual tick seam for tests &amp; background timer.</summary>
    public void TickArbitrators()
    {
        var deferred = new List<Action>();
        lock (_gate)
        {
            if (_disposed || !IsHost || _wrestle2 is null || !_wrestle2.IsActive)
                return;
            _wrestle2.Tick();
            FlushArbitratorDeferred(deferred);
        }
        ExecuteDeferred(deferred);
    }

    public bool HandleJoinWorld(Session fightSession, Packet.Request packet, JoinWorldRequest req)
    {
        if (!TryAuthenticateJoin(req.WorldNo, req.PlayerId, req.Token, out var participant) || participant is null)
            return false;

        var ctx = new DlcFightSocketContext(FightId, WorldNo, participant.LocalPlayerId, participant.ControllerId, participant.Token);
        if (!fightSession.AttachFightSocket(ctx))
            return false;

        var deferred = new List<Action>();
        lock (_gate)
        {
            if (_disposed)
                return false;

            participant.FightSession = fightSession;
            participant.JoinRequestReceived = true;
            participant.PendingJoinPacketId = packet.Id;
            participant.HasLeft = false;

            if (!IsHost && HasRemoteP2PPeers)
            {
                // Inform remote Host once: if Host's barrier already released, Host automatically replays
                // _stageReplicateBuffer on ControlPeerJoined (never also send ControlRequestReplay).
                byte ctrl = participant.ControllerId;
                deferred.Add(() => P2PBridge.SendRelinkFightFrame(FightId, ctrl, DlcFightSnapshotBuilder.MasterControllerId, ControlPeerJoined, []));
            }

            if (_barrierReleased)
            {
                List<(string PacketName, byte[] RawBytes)>? initialReplay = null;
                if (IsHost && participant.ControllerId != DlcFightSnapshotBuilder.MasterControllerId)
                    initialReplay = TakeInitialReplayForParticipantLocked(participant);
                EnqueueJoinResponseLocked(participant, initialReplay, deferred);
            }
            else
            {
                // On-time joiners receive live replicates directly; mark ReplayedInitialActors so they aren't double-replayed.
                participant.ReplayedInitialActors = true;
                if (IsHost && AllActiveParticipantsJoinedLocked())
                    ReleaseBarrierLocked(deferred);
            }
        }

        ExecuteDeferred(deferred);
        return true;
    }

    public void ReleaseReadyBarrier(bool timedOut = false)
    {
        var deferred = new List<Action>();
        lock (_gate)
        {
            if (_disposed || _barrierReleased)
                return;
            ReleaseBarrierLocked(deferred);
        }
        ExecuteDeferred(deferred);
    }

    private bool AllActiveParticipantsJoinedLocked() =>
        _byController.Values.All(p => p.HasLeft || p.JoinRequestReceived);

    private void ReleaseBarrierLocked(List<Action> deferred)
    {
        if (_barrierReleased)
            return;
        _barrierReleased = true;
        _fightStartSeconds = _clockSeconds();
        _stageStartSeconds = _fightStartSeconds;

        try { _barrierCts?.Cancel(); } catch { }

        foreach (var p in _byController.Values)
        {
            if (p.IsLocal && p.JoinRequestReceived && !p.JoinResponseQueued && p.FightSession is not null)
                EnqueueJoinResponseLocked(p, initialReplay: null, deferred);
        }

        if (IsHost && HasRemoteP2PPeers)
        {
            deferred.Add(() => P2PBridge.SendRelinkFightFrame(
                FightId,
                DlcFightSnapshotBuilder.MasterControllerId,
                0,
                ControlStartBarrierRelease,
                []));
        }
    }

    private void EnqueueJoinResponseLocked(
        DlcFightParticipantState participant,
        List<(string PacketName, byte[] RawBytes)>? initialReplay,
        List<Action> deferred)
    {
        if (participant.FightSession is null || participant.JoinResponseQueued)
            return;

        participant.JoinResponseQueued = true;
        int packetId = participant.PendingJoinPacketId;
        Session targetSession = participant.FightSession;

        var worldData = DlcFightSnapshotBuilder.BuildWorldDataForPeer(this, participant.ControllerId);
        byte[] fightData = DlcFightSnapshotBuilder.BuildFightSerializeData(worldData, ElapsedTotalSeconds, FightId);
        byte[] levelData = DlcFightSnapshotBuilder.BuildLevelSerializeData(
            this,
            participant.ControllerId,
            CurrentLevelId,
            DlcFightSnapshotBuilder.LevelEnterTypeNormal,
            ElapsedLevelSeconds,
            ElapsedTotalSeconds);

        var response = new JoinWorldResponse
        {
            Code = 0,
            Port = 0,
            Conv = 0,
            WorldData = worldData,
            JoinWorldData = new XDlcJoinWorldData
            {
                FightSerializeData = fightData,
                LevelSerializeData = levelData
            }
        };

        List<(string PacketName, byte[] RawBytes)> preJoin = participant.PreJoinPushBuffer.Count > 0
            ? new List<(string, byte[])>(participant.PreJoinPushBuffer)
            : new();
        participant.PreJoinPushBuffer.Clear();

        deferred.Add(() =>
        {
            // Strict per-participant TCP ordering: JoinWorldResponse -> pre-join/replay -> any queued live pushes.
            lock (participant.OutboundGate)
            {
                SafeSendResponse(targetSession, response, packetId);
                foreach (var (name, bytes) in preJoin)
                    SafeSendRawPush(targetSession, name, bytes);
                if (initialReplay is not null)
                {
                    foreach (var (name, bytes) in initialReplay)
                        SafeSendRawPush(targetSession, name, bytes);
                }
                foreach (var (name, bytes) in participant.PostJoinPendingQueue)
                    SafeSendRawPush(targetSession, name, bytes);
                participant.PostJoinPendingQueue.Clear();
                participant.JoinResponseFlushed = true;
            }
        });
    }

    private List<(string PacketName, byte[] RawBytes)>? TakeInitialReplayForParticipantLocked(DlcFightParticipantState participant)
    {
        if (participant.ReplayedInitialActors || _stageReplicateBuffer.Count == 0)
            return null;
        participant.ReplayedInitialActors = true;

        var snapshot = _stageReplicateBuffer
            .Where(e => e.SourceControllerId != participant.ControllerId)
            .Select(e => (
                e.PacketName,
                participant.IsLocal
                    ? TranslateWireXRpcPlayerIdsForViewerLocked(participant.ControllerId, e.SourceControllerId, e.PacketName, e.RawBytes)
                    : e.RawBytes))
            .ToList();
        return snapshot.Count > 0 ? snapshot : null;
    }

    private void EnqueueReplayToRemoteParticipantLocked(DlcFightParticipantState participant, List<Action> deferred)
    {
        var snapshot = TakeInitialReplayForParticipantLocked(participant);
        if (snapshot is null || participant.IsLocal || !HasRemoteP2PPeers)
            return;

        byte toCtrl = participant.ControllerId;
        deferred.Add(() =>
        {
            foreach (var (name, bytes) in snapshot)
                P2PBridge.SendRelinkFightFrame(FightId, DlcFightSnapshotBuilder.MasterControllerId, toCtrl, name, bytes);
        });
    }

    // ---- Inbound Local Fight-Socket Dispatch ----

    public void HandleFightSocketRequest(Session fightSession, DlcFightSocketContext ctx, Packet.Request request)
    {
        string name = request.Name ?? string.Empty;
        switch (name)
        {
            case "FightHeartbeatRequest":
                fightSession.SendResponse(new FightHeartbeatResponse { Code = 0 }, request.Id);
                return;

            case "EnterFightTimeRequest":
                var eft = request.Deserialize<EnterFightTimeRequest>();
                fightSession.SendResponse(new EnterFightTimeResponse { Code = 0, FightStartTime = eft.EnterFightTime }, request.Id);
                return;

            case "WorldRebootRequest":
                fightSession.SendResponse(new WorldRebootResponse { Code = 0 }, request.Id);
                return;

            case "DlcCheatRequest":
                fightSession.SendResponse(new DlcCheatResponse { Code = 0 }, request.Id);
                return;

            case "LeaveWorldRequest":
                fightSession.SendResponse(new LeaveWorldResponse { Code = 0 }, request.Id);
                HandleControllerLeaveOrDisconnect(ctx.ControllerId, isVoluntaryLeave: true);
                return;

            case "LeaveFightRequest":
                fightSession.SendResponse(new LeaveFightResponse { Code = 0 }, request.Id);
                HandleControllerLeaveOrDisconnect(ctx.ControllerId, isVoluntaryLeave: true);
                return;

            case "CancelJoinWorldRequest":
                fightSession.SendResponse(new CancelJoinWorldResponse { Code = 0 }, request.Id);
                HandleControllerLeaveOrDisconnect(ctx.ControllerId, isVoluntaryLeave: true);
                return;

            case "LoadCompleteRequest":
                fightSession.SendResponse(new LoadCompleteResponse(), request.Id);
                HandleLocalLoadComplete(ctx.ControllerId);
                return;

            default:
                if (DlcFightXRpcCodec.IsXRpcPacketName(name))
                {
                    HandleInboundXRpc(ctx.ControllerId, name, request.Content ?? [], fromRemoteP2P: false, mergerDepth: 0);
                    string respName = name + "Response";
                    fightSession.SendResponse(respName, MessagePackSerializer.Serialize(new Dictionary<string, int> { ["Code"] = 0 }), request.Id);
                    return;
                }

                if (Session.IsSafeRpcIdentifier(name))
                {
                    string fallbackResp = (name.EndsWith("Request", StringComparison.Ordinal) ? name[..^7] : name) + "Response";
                    fightSession.SendResponse(fallbackResp, MessagePackSerializer.Serialize(new Dictionary<string, int> { ["Code"] = 0 }), request.Id);
                }
                return;
        }
    }

    public void HandleFightSocketPush(Session fightSession, DlcFightSocketContext ctx, Packet.Push push)
    {
        string name = push.Name ?? string.Empty;
        if (DlcFightXRpcCodec.IsXRpcPacketName(name))
            HandleInboundXRpc(ctx.ControllerId, name, push.Content ?? [], fromRemoteP2P: false, mergerDepth: 0);
    }

    // ---- Inbound Remote P2P Fight Frame Dispatch ----

    public void HandleRemoteP2PFrame(string fromPeerId, byte fromCtrlId, byte toCtrlId, string packetName, byte[] rawBytes)
    {
        if (IsDisposed)
            return;

        if (!ValidateRemoteP2PSender(fromPeerId, fromCtrlId, packetName))
            return;

        switch (packetName)
        {
            case ControlPeerJoined:
                HandleRemotePeerJoined(fromCtrlId);
                return;
            case ControlStartBarrierRelease:
                if (!IsHost)
                    ReleaseReadyBarrier(timedOut: false);
                return;
            case ControlPeerLoadComplete:
                HandleRemotePeerLoadComplete(fromCtrlId);
                return;
            case ControlStartFightNotify:
                if (!IsHost)
                    HandleRemoteStartFightNotify();
                return;
            case ControlRequestReplay:
                HandleRemoteReplayRequest(fromCtrlId);
                return;
            case ControlRelinkSettle:
                if (!IsHost)
                    HandleRemoteSettleNotice(rawBytes);
                return;
            case ControlHostAbort:
                if (!IsHost)
                    AbortAsGuest("host_aborted", isVoluntaryLeave: false);
                return;
            case ControlGuestLeave:
                if (IsHost)
                    HandleControllerLeaveOrDisconnect(fromCtrlId, isVoluntaryLeave: true);
                return;
        }

        if (!DlcFightXRpcCodec.IsXRpcPacketName(packetName)
            && packetName is not (nameof(RelinkFightDropNotify) or nameof(FightFinishNotify)))
            return;

        if (IsHost)
        {
            HandleInboundXRpc(fromCtrlId, packetName, rawBytes, fromRemoteP2P: true, mergerDepth: 0);
        }
        else
        {
            DeliverRemoteP2PFrameToGuest(fromCtrlId, toCtrlId, packetName, rawBytes, mergerDepth: 0);
        }
    }

    private void DeliverRemoteP2PFrameToGuest(byte fromCtrlId, byte toCtrlId, string packetName, byte[] rawBytes, int mergerDepth)
    {
        if (packetName == "XRpcMerger")
        {
            if (mergerDepth < 4 && DlcFightXRpcCodec.TryUnpackMerger(rawBytes, out var children))
            {
                foreach (var (childName, childBytes) in children)
                    DeliverRemoteP2PFrameToGuest(fromCtrlId, toCtrlId, childName, childBytes, mergerDepth + 1);
            }
            return;
        }

        // Guest delivers incoming Host/sibling XRpc and fight-socket pushes directly to its local fight socket.
        bool isHostSender = fromCtrlId == DlcFightSnapshotBuilder.MasterControllerId;
        bool isFinishRpc = isHostSender
            && packetName == "XRpcCommon"
            && DlcFightXRpcCodec.TryInspectActionEnvelope(packetName, rawBytes, out var finishEnv)
            && finishEnv.RpcName == "RpcFinishFight";
        bool isFinishFrame = isFinishRpc || (isHostSender && packetName == nameof(FightFinishNotify));
        bool forLocal = toCtrlId == 0 || toCtrlId == LocalControllerId;
        // For RelinkFightDropNotify on a remote Guest, recompute drop preview locally from the Guest's own
        // MainSession (safely outside _gate via TryExecuteLocked) so repeat/boost state matches local settle.
        byte[]? recomputedGuestDropBytes = null;
        if (forLocal && isHostSender && packetName == nameof(RelinkFightDropNotify))
        {
            Session? guestMain = null;
            long guestLocalPlayerId = 0;
            int dropLevelId = 0;
            lock (_gate)
            {
                if (!_disposed && _byController.TryGetValue(LocalControllerId, out var lp))
                {
                    guestMain = lp.MainSession;
                    guestLocalPlayerId = lp.LocalPlayerId;
                    dropLevelId = CurrentLevelId;
                }
            }
            if (guestMain is not null && dropLevelId > 0)
            {
                SnapshotDropPreviewState(guestMain, dropLevelId, out bool gFirstPass, out int gPassOrdinal, out int gCasualUsed, out int gRankUsed);
                var guestRewards = DlcFightSettlement.PreviewStageDrops(
                    guestLocalPlayerId,
                    dropLevelId,
                    SubMode,
                    ChallengeRankId,
                    gFirstPass,
                    gPassOrdinal,
                    gCasualUsed,
                    gRankUsed);
                recomputedGuestDropBytes = MessagePackSerializer.Serialize(new RelinkFightDropNotify
                {
                    PlayerId = unchecked((int)guestLocalPlayerId),
                    Rewards = guestRewards,
                    Code = 0
                });
            }
        }
        var deferred = new List<Action>();
        bool finishGuestSession = false;
        Session? fallbackSettleMain = null;
        DlcFightSettleDescriptor? fallbackSettleDesc = null;
        lock (_gate)
        {
            if (_disposed)
                return;
            if (packetName == "XRpcActorReplicate")
            {
                if (DlcFightXRpcCodec.TryInspectActorReplicate(rawBytes, out var info))
                {
                    if (!isHostSender && info.ControllerId != 0 && info.ControllerId != fromCtrlId)
                        return;
                    TrackActorMetadataLocked(fromCtrlId, info);
                }
            }
            else if (packetName == "XRpcActorReplicateList")
            {
                if (DlcFightXRpcCodec.TryInspectActorReplicateList(rawBytes, out var infos))
                {
                    if (!isHostSender && infos.Any(i => i.ControllerId != 0 && i.ControllerId != fromCtrlId))
                        return;
                    foreach (var item in infos)
                        TrackActorMetadataLocked(fromCtrlId, item);
                }
            }
            else if (!isHostSender
                && DlcFightXRpcCodec.TryInspectActionEnvelope(packetName, rawBytes, out var actionEnv)
                && actionEnv.ControllerId != 0
                && actionEnv.ControllerId != fromCtrlId)
            {
                return;
            }

            if (forLocal && isFinishFrame && !_fightSettled)
            {
                // Client XExitFightJob polls CheckLuaSettleCb (HasResult) forever until DlcBossSettleResponse arrives.
                _fightSettled = true;
                _fightWon = false;
                _stageSettled = true;
                if (_byController.TryGetValue(LocalControllerId, out var lp) && lp.JoinResponseQueued && lp.MainSession is not null)
                {
                    fallbackSettleMain = lp.MainSession;
                    fallbackSettleDesc = BuildForceExitSettleDescriptorLocked(LocalControllerId);
                }
            }

            if (forLocal && _byController.TryGetValue(LocalControllerId, out var localP))
            {
                if (isFinishRpc)
                    _guestFinishRpcDelivered = true;
                else if (isHostSender && packetName == nameof(FightFinishNotify) && !_guestFinishRpcDelivered)
                {
                    _guestFinishRpcDelivered = true;
                    byte[] syntheticFinishRpc = DlcFightXRpcCodec.BuildCommon("RpcFinishFight", BigWorldXRpc.Args(), CurrentLevelId, targetControllerId: LocalControllerId);
                    EnqueueDeliverToLocalParticipantLocked(localP, "XRpcCommon", syntheticFinishRpc, deferred);
                }
                byte[] outboundBytes = recomputedGuestDropBytes ?? RewriteGuestLocalPlayerIdIfNeeded(packetName, rawBytes, localP.LocalPlayerId);
                EnqueueDeliverToLocalParticipantLocked(localP, packetName, outboundBytes, deferred, sourceControllerId: fromCtrlId);
            }

            if (forLocal && isHostSender && packetName == nameof(FightFinishNotify))
            {
                _disposed = true;
                CancelTimersLocked();
                if (HasRemoteP2PPeers)
                    deferred.Add(() => P2PBridge.LeaveRelinkFight(FightId));
                finishGuestSession = true;
            }
        }
        if (fallbackSettleMain is not null && fallbackSettleDesc is not null)
            DlcFightSettlement.SettleLocalPlayer(fallbackSettleMain, fallbackSettleDesc, publishFinalRankingToP2P: false);
        ExecuteDeferred(deferred);
        if (finishGuestSession)
            _onDisposed(this);
    }

    private bool ValidateRemoteP2PSender(string fromPeerId, byte fromCtrlId, string packetName)
    {
        bool isHostOnlyPacket = packetName is ControlStartBarrierRelease
            or ControlStartFightNotify
            or ControlRelinkSettle
            or ControlHostAbort
            or nameof(RelinkFightDropNotify)
            or nameof(FightFinishNotify)
            || fromCtrlId == DlcFightXRpcCodec.ServerControllerId
            || fromCtrlId == DlcFightSnapshotBuilder.MasterControllerId;

        lock (_gate)
        {
            if (_disposed)
                return false;

            if (!IsHost && isHostOnlyPacket)
                return string.IsNullOrEmpty(HostPeerId) || string.Equals(fromPeerId, HostPeerId, StringComparison.OrdinalIgnoreCase);

            if (fromCtrlId == DlcFightXRpcCodec.ServerControllerId)
                return false; // Clients never send ServerControllerId (15) to Host.

            if (!_byController.TryGetValue(fromCtrlId, out var sender) || sender.HasLeft)
                return false;

            if (!string.IsNullOrEmpty(sender.PeerId) && !string.Equals(sender.PeerId, fromPeerId, StringComparison.OrdinalIgnoreCase))
                return false;

            return true;
        }
    }

    private static byte[] RewriteGuestLocalPlayerIdIfNeeded(string packetName, byte[] rawBytes, long localPlayerId)
    {
        try
        {
            if (packetName == nameof(RelinkFightDropNotify))
            {
                var dto = MessagePackSerializer.Deserialize<RelinkFightDropNotify>(rawBytes, Packet.InboundOptions);
                dto.PlayerId = unchecked((int)localPlayerId);
                return MessagePackSerializer.Serialize(dto);
            }
            if (packetName == nameof(FightFinishNotify))
            {
                var dto = MessagePackSerializer.Deserialize<FightFinishNotify>(rawBytes, Packet.InboundOptions);
                dto.PlayerId = unchecked((int)localPlayerId);
                return MessagePackSerializer.Serialize(dto);
            }
        }
        catch { }
        return rawBytes;
    }

    private void HandleRemotePeerJoined(byte fromCtrlId)
    {
        if (!IsHost)
            return;
        var deferred = new List<Action>();
        lock (_gate)
        {
            if (_disposed || !_byController.TryGetValue(fromCtrlId, out var p))
                return;
            p.JoinRequestReceived = true;
            p.HasLeft = false;

            if (_barrierReleased)
            {
                byte ctrl = fromCtrlId;
                deferred.Add(() => P2PBridge.SendRelinkFightFrame(FightId, DlcFightSnapshotBuilder.MasterControllerId, ctrl, ControlStartBarrierRelease, []));
                EnqueueReplayToRemoteParticipantLocked(p, deferred);
            }
            else
            {
                p.ReplayedInitialActors = true;
                if (AllActiveParticipantsJoinedLocked())
                    ReleaseBarrierLocked(deferred);
            }
        }
        ExecuteDeferred(deferred);
    }

    private void HandleRemoteReplayRequest(byte fromCtrlId)
    {
        if (!IsHost)
            return;
        var deferred = new List<Action>();
        lock (_gate)
        {
            if (_disposed || !_byController.TryGetValue(fromCtrlId, out var p))
                return;
            // Only replay once per stage to prevent duplicate actor collisions.
            if (!p.ReplayedInitialActors)
                EnqueueReplayToRemoteParticipantLocked(p, deferred);
        }
        ExecuteDeferred(deferred);
    }

    // ---- Core XRpc Processing & Routing ----

    private void HandleInboundXRpc(byte senderCtrlId, string packetName, byte[] rawBytes, bool fromRemoteP2P, int mergerDepth)
    {
        if (packetName == "XRpcMerger")
        {
            if (mergerDepth > 0)
                return; // Disallow nested XRpcMerger recursion.
            if (DlcFightXRpcCodec.TryUnpackMerger(rawBytes, out var children))
            {
                foreach (var (childName, childBytes) in children)
                    HandleInboundXRpc(senderCtrlId, childName, childBytes, fromRemoteP2P, mergerDepth + 1);
            }
            return;
        }

        var deferred = new List<Action>();
        DlcFightSettleDescriptor? hostLocalSettleDesc = null;
        List<(Session Session, DlcFightSettleDescriptor Desc)> extraLocalSettles = new();
        byte[]? remoteGuestSettlePayload = null;
        bool triggerFinishAfterSettle = false;
        bool accelerateFinishOnPortal = false;

        lock (_gate)
        {
            if (_disposed)
                return;

            // Normalize embedded XRpc PlayerIds (XRpcActorReplicate[9], XRpcActorReplicateList, RpcGameplayEmojiSend)
            // to canonical WireUids so peers sharing the same local DB UID (e.g. 100001) never hijack each other's
            // XActor.OriginController / CurrentController.PlayerNpc.
            rawBytes = NormalizeXRpcPlayerIdsToWireLocked(senderCtrlId, fromRemoteP2P, packetName, rawBytes);

            // Guest-side outbound routing to P2P Host & sibling Guests (plus local self-target loopback).
            if (!IsHost)
            {
                RouteGuestOutboundLocked(senderCtrlId, packetName, rawBytes, deferred);
                goto Flush;
            }

            // Host-side processing (handles both Host local fight socket AND remote/local Guest inputs).
            if (packetName == "XRpcActorReplicate")
            {
                if (DlcFightXRpcCodec.TryInspectActorReplicate(rawBytes, out var info))
                {
                    if (info.ControllerId != 0 && info.ControllerId != senderCtrlId && senderCtrlId != DlcFightSnapshotBuilder.MasterControllerId)
                        goto Flush; // Drop spoofed actor replicate controller ID from non-Host peer.
                    RecordActorReplicateLocked(senderCtrlId, info, packetName, rawBytes);
                }
                RelayPassthroughFromHostLocked(senderCtrlId, targetControllerId: 0, packetName, rawBytes, fromRemoteP2P, deferred);
                FlushArbitratorDeferred(deferred);
                goto Flush;
            }

            if (packetName == "XRpcActorReplicateList")
            {
                if (DlcFightXRpcCodec.TryInspectActorReplicateList(rawBytes, out var infos))
                {
                    if (senderCtrlId != DlcFightSnapshotBuilder.MasterControllerId
                        && infos.Any(i => i.ControllerId != 0 && i.ControllerId != senderCtrlId))
                        goto Flush;
                    // Buffer actor creation before any attrib component actions appended during metadata tracking.
                    AppendReplayBufferLocked(actorUuid: 0, senderCtrlId, packetName, rawBytes);
                    foreach (var info in infos)
                        TrackActorMetadataLocked(senderCtrlId, info);
                }
                RelayPassthroughFromHostLocked(senderCtrlId, targetControllerId: 0, packetName, rawBytes, fromRemoteP2P, deferred);
                FlushArbitratorDeferred(deferred);
                goto Flush;
            }

            if (!DlcFightXRpcCodec.TryInspectActionEnvelope(packetName, rawBytes, out var env))
            {
                RelayPassthroughFromHostLocked(senderCtrlId, targetControllerId: 0, packetName, rawBytes, fromRemoteP2P, deferred);
                goto Flush;
            }

            // Reject spoofed inner ControllerId on client-originated frames.
            if (env.ControllerId != 0 && env.ControllerId != senderCtrlId)
                goto Flush;

            // 1. Track XRpcRemoveActor to keep actor metadata & replay buffer tidy.
            if (packetName == "XRpcCommon" && env.RpcName == "XRpcRemoveActor")
            {
                TryRemoveTrackedActorLocked(env.Args);
            }

            // 2. Host Arbitrator: Wrestle2 / Clash
            if (packetName == "XRpcActorAction"
                && env.RpcName.StartsWith("RpcWrestle2", StringComparison.Ordinal)
                && _wrestle2 is not null
                && _wrestle2.TryHandleRpc(senderCtrlId, env.RpcName, env.Args, env.ActorUuid))
            {
                FlushArbitratorDeferred(deferred);
                goto Flush;
            }

            // 3. Host Arbitrator: SkipVote
            if (packetName == "XRpcActorAction"
                && env.RpcName.StartsWith("RpcSkipVote", StringComparison.Ordinal)
                && _skipVote is not null
                && _skipVote.TryHandleRpc(senderCtrlId, env.RpcName, env.Args, env.ActorUuid))
            {
                FlushArbitratorDeferred(deferred);
                goto Flush;
            }

            // 4. Host Arbitrator: Multi-stage Switch Level Request (Host master only)
            if (packetName == "XRpcCommon" && env.RpcName == "RpcPlayerSwitchLevelRequest")
            {
                if (senderCtrlId == DlcFightSnapshotBuilder.MasterControllerId)
                    HandleSwitchLevelRequestLocked(env.Args, deferred);
                goto Flush;
            }

            // 5. Host Arbitrator: Loading-screen barriers
            //    (a) RpcPlayerEnterLevelComplete -> RpcBeginCheckRLObjectCompleted
            //    (b) RpcRLObjectLoadCompleted    -> RpcBeginUpdateLevel (enables UpdateLevelEnabled and closes loading UI)
            if (packetName == "XRpcCommon" && env.RpcName == "RpcPlayerEnterLevelComplete")
            {
                if (env.LevelId == 0 || env.LevelId == CurrentLevelId)
                    HandlePlayerEnterLevelCompleteLocked(senderCtrlId, deferred);
                goto Flush;
            }

            if (packetName == "XRpcCommon" && env.RpcName == "RpcRLObjectLoadCompleted")
            {
                if (env.LevelId == 0 || env.LevelId == CurrentLevelId)
                    HandleRLObjectLoadCompletedLocked(senderCtrlId, deferred);
                goto Flush;
            }

            // 6. Host Arbitrator: Boss/NPC Death (feeds Wrestle2 abort & hostile boss drop-source tracking)
            if (packetName == "XRpcActorAction" && env.RpcName is "XRpcNpcDie" or "XRpcNpcDieRequest")
            {
                int deadUuid = ExtractDeadActorUuid(env.RpcName, env.Args, env.ActorUuid);
                if (deadUuid > 0)
                {
                    if (_hostileNpcUuids.Contains(deadUuid))
                        _lastDeadBossUuid = deadUuid;
                    _wrestle2?.OnActorDied(deadUuid);
                    FlushArbitratorDeferred(deferred);
                }
            }

            // 7. Host Arbitrator: XLevelProcess (UUID 1) LevelMemory watcher (Host master only!)
            if (packetName == "XRpcActorAction" && env.RpcName == "RpcLevelSetMemory" && env.ActorUuid == LevelProcessActorUuid)
            {
                if (senderCtrlId != DlcFightSnapshotBuilder.MasterControllerId)
                    goto Flush; // Only Host (MasterControllerId 1) owns XLevelProcess UUID 1.

                HandleLevelSetMemoryLocked(
                    env.Args,
                    deferred,
                    out hostLocalSettleDesc,
                    out extraLocalSettles,
                    out remoteGuestSettlePayload,
                    out triggerFinishAfterSettle,
                    out accelerateFinishOnPortal);
            }

            // 8. Passthrough relay (bit-identical bytes; honor TargetControllerId & suppress loopback)
            RelayPassthroughFromHostLocked(senderCtrlId, env.TargetControllerId, packetName, rawBytes, fromRemoteP2P, deferred);
        }

    Flush:
        ExecuteDeferred(deferred);

        // Execute DB settlement + main-socket DlcBossSettleResponse strictly outside _gate.
        if (hostLocalSettleDesc is not null)
        {
            Session? hostMain = GetParticipantMainSession(DlcFightSnapshotBuilder.MasterControllerId);
            if (hostMain is not null)
                DlcFightSettlement.SettleLocalPlayer(hostMain, hostLocalSettleDesc, publishFinalRankingToP2P: true);
        }
        foreach (var (extraSession, extraDesc) in extraLocalSettles)
            DlcFightSettlement.SettleLocalPlayer(extraSession, extraDesc, publishFinalRankingToP2P: false);

        if (remoteGuestSettlePayload is not null && HasRemoteP2PPeers)
        {
            P2PBridge.SendRelinkFightFrame(
                FightId,
                DlcFightSnapshotBuilder.MasterControllerId,
                0,
                ControlRelinkSettle,
                remoteGuestSettlePayload);
        }

        if (triggerFinishAfterSettle)
            ScheduleFinishFight(isWin: _fightWon);
        else if (accelerateFinishOnPortal)
            AccelerateFinishOnPortalComplete();
    }

    private void RouteGuestOutboundLocked(byte senderCtrlId, string packetName, byte[] rawBytes, List<Action> deferred)
    {
        byte toCtrlId = 0;
        if (DlcFightXRpcCodec.TryInspectActionEnvelope(packetName, rawBytes, out var env))
        {
            if (env.TargetControllerId == DlcFightXRpcCodec.ServerControllerId)
            {
                // XDispatchManager.RequestServer<T> stamps TargetControllerId = 15 (ServerControllerId);
                // route directly to the authoritative Host (MasterControllerId = 1).
                toCtrlId = DlcFightSnapshotBuilder.MasterControllerId;
            }
            else if (env.TargetControllerId > 0)
            {
                // Self-targeted RPCs loop back directly to the local fight socket (P2P never loops back).
                if (env.TargetControllerId == LocalControllerId)
                {
                    if (_byController.TryGetValue(LocalControllerId, out var selfP))
                        EnqueueDeliverToLocalParticipantLocked(selfP, packetName, rawBytes, deferred, sourceControllerId: senderCtrlId);
                    return;
                }
                toCtrlId = env.TargetControllerId;
            }
            else if (env.RpcName.StartsWith("RpcWrestle2", StringComparison.Ordinal)
                || env.RpcName.StartsWith("RpcSkipVote", StringComparison.Ordinal)
                || env.RpcName is "RpcPlayerSwitchLevelRequest"
                    or "RpcPlayerEnterLevelComplete"
                    or "RpcRLObjectLoadCompleted")
            {
                toCtrlId = DlcFightSnapshotBuilder.MasterControllerId;
            }
            else if (packetName == "XRpcCommon" && env.RpcName == "RpcMagic")
            {
                // Hits on a known Host-owned actor (Boss) route directly to Host controller 1;
                // untargeted / AoE / teammate magics broadcast (0) to Host + sibling Guests.
                toCtrlId = TryInspectMagicTargetController(env.Args) == DlcFightSnapshotBuilder.MasterControllerId
                    ? DlcFightSnapshotBuilder.MasterControllerId
                    : (byte)0;
            }
        }

        if (HasRemoteP2PPeers)
            deferred.Add(() => P2PBridge.SendRelinkFightFrame(FightId, senderCtrlId, toCtrlId, packetName, rawBytes));
    }

    private byte TryInspectMagicTargetController(byte[] magicArgs)
    {
        // RpcMagic 13-key payload: [0] LevelId, [1] CasterCtrlId, [2] LauncherUuid, [3] TargetUuid, ...
        if (magicArgs is not { Length: > 0 })
            return 0;
        try
        {
            MessagePackReader r = new(magicArgs);
            if (r.ReadArrayHeader() < 4)
                return 0;
            r.Skip(); // LevelId
            r.Skip(); // CasterCtrlId
            r.Skip(); // LauncherUuid
            int targetUuid = DlcFightXRpcCodec.ReadInt32Safe(ref r);
            if (targetUuid > 0 && _actorControllers.TryGetValue(targetUuid, out byte ownerCtrl))
                return ownerCtrl;
            return 0; // Unknown or untargeted AoE -> broadcast to Host + sibling Guests.
        }
        catch
        {
            return 0;
        }
    }

    private void RelayPassthroughFromHostLocked(
        byte senderCtrlId,
        byte targetControllerId,
        string packetName,
        byte[] rawBytes,
        bool fromRemoteP2P,
        List<Action> deferred)
    {
        if (targetControllerId > 0)
        {
            if (!_byController.TryGetValue(targetControllerId, out var target) || target.HasLeft)
                return;
            if (target.IsLocal)
            {
                EnqueueDeliverToLocalParticipantLocked(target, packetName, rawBytes, deferred, sourceControllerId: senderCtrlId);
            }
            else if (!fromRemoteP2P && HasRemoteP2PPeers)
            {
                deferred.Add(() => P2PBridge.SendRelinkFightFrame(FightId, senderCtrlId, targetControllerId, packetName, rawBytes));
            }
            return;
        }

        // Broadcast (targetControllerId == 0): deliver to every active peer EXCEPT sender (no loopback).
        EnqueueDeliverToAllLocalLocked(packetName, rawBytes, excludeControllerId: senderCtrlId, deferred);

        if (!fromRemoteP2P && HasRemoteP2PPeers)
        {
            // Host-originated broadcast -> send once to P2P (to_ctrl_id = 0 reaches all remote Guests).
            deferred.Add(() => P2PBridge.SendRelinkFightFrame(FightId, senderCtrlId, 0, packetName, rawBytes));
        }
    }

    private void RecordActorReplicateLocked(byte senderCtrlId, DlcFightActorReplicateInfo info, string packetName, byte[] rawBytes)
    {
        // Buffer XRpcActorReplicate first so late-joining Guests receive actor creation before attrib actions.
        AppendReplayBufferLocked(info.ActorUuid, senderCtrlId, packetName, rawBytes);
        TrackActorMetadataLocked(senderCtrlId, info);
    }

    private void TrackActorMetadataLocked(byte senderCtrlId, DlcFightActorReplicateInfo info)
    {
        if (info.ActorUuid > 0)
            _actorControllers[info.ActorUuid] = info.ControllerId > 0 ? info.ControllerId : senderCtrlId;

        switch (info.ActorTypeName)
        {
            case "XGamePlayWrestle2":
                if (_wrestle2 is not null && info.ActorUuid > 0)
                    _wrestle2.ActorUuid = info.ActorUuid;
                break;
            case "XGamePlaySkipVote":
                if (_skipVote is not null && info.ActorUuid > 0)
                    _skipVote.ActorUuid = info.ActorUuid;
                break;
            case "XGameplayDrop":
                if (info.ActorUuid > 0)
                    _dropActorUuid = info.ActorUuid;
                break;
            case "XNpc":
                if (info.ActorUuid > 0 && DlcFightXRpcCodec.TryInspectRepNpc(info.Content, out var npc))
                {
                    _actorNpcTemplates[info.ActorUuid] = npc.TemplateId;
                    if (!npc.IsPlayer && npc.Camp != 1)
                        _hostileNpcUuids.Add(info.ActorUuid);
                    else if (npc.IsPlayer && IsHost && _attribAppliedNpcUuids.Add(info.ActorUuid))
                    {
                        byte ownerCtrlId = info.ControllerId > 0 ? info.ControllerId : senderCtrlId;
                        if (_byController.TryGetValue(ownerCtrlId, out var owner))
                        {
                            int levelId = info.LevelId > 0 ? info.LevelId : CurrentLevelId;
                            bool hasLifeAttribId = BigWorldModule.TryGetAttribIndex("Life", out int lifeAttribId);
                            foreach (var attr in DlcFightRelinkAttribs.ComputeAdditiveAttribs(owner.NpcData, npc.TemplateId))
                            {
                                byte[] args = DlcFightRelinkAttribs.BuildRpcAddAttribAdditiveArgs(attr.AttribType, attr.Value, attr.Percent);
                                byte[] addPacket = DlcFightXRpcCodec.BuildComponentAction("RpcAddAttribAdditive", args, levelId, info.ActorUuid, targetControllerId: 0);
                                BroadcastServerAuthoritativeLocked("XRpcComponentAction", addPacket);
                                AppendReplayBufferLocked(info.ActorUuid, DlcFightXRpcCodec.ServerControllerId, "XRpcComponentAction", addPacket);

                                if (hasLifeAttribId && attr.AttribType == lifeAttribId && attr.TotalValue > 0)
                                {
                                    byte[] energyArgs = DlcFightRelinkAttribs.BuildRpcSetEnergyArgs(lifeAttribId, attr.TotalValue, 0);
                                    byte[] energyPacket = DlcFightXRpcCodec.BuildComponentAction("RpcSetEnergy", energyArgs, levelId, info.ActorUuid, targetControllerId: 0);
                                    BroadcastServerAuthoritativeLocked("XRpcComponentAction", energyPacket);
                                    AppendReplayBufferLocked(info.ActorUuid, DlcFightXRpcCodec.ServerControllerId, "XRpcComponentAction", energyPacket);
                                }
                            }
                        }
                    }
                }
                break;
        }
    }

    private void AppendReplayBufferLocked(int actorUuid, byte senderCtrlId, string packetName, byte[] rawBytes)
    {
        if (_stageReplicateBuffer.Count >= MaxReplayBufferEntries)
            return;
        _stageReplicateBuffer.Add((actorUuid, senderCtrlId, packetName, rawBytes));
    }

    private void TryRemoveTrackedActorLocked(byte[] args)
    {
        if (args is not { Length: > 0 })
            return;
        try
        {
            MessagePackReader r = new(args);
            if (r.ReadArrayHeader() < 2)
                return;
            r.Skip(); // levelId
            int actorUuid = DlcFightXRpcCodec.ReadInt32Safe(ref r);
            if (actorUuid > 0)
            {
                _actorControllers.Remove(actorUuid);
                _actorNpcTemplates.Remove(actorUuid);
                _hostileNpcUuids.Remove(actorUuid);
                _attribAppliedNpcUuids.Remove(actorUuid);
                _stageReplicateBuffer.RemoveAll(e => e.ActorUuid == actorUuid);
            }
        }
        catch { }
    }

    // ---- Settlement, Drops & Multi-Stage Switch ----

    private void HandleLevelSetMemoryLocked(
        byte[] args,
        List<Action> deferred,
        out DlcFightSettleDescriptor? hostLocalSettleDesc,
        out List<(Session, DlcFightSettleDescriptor)> extraLocalSettles,
        out byte[]? remoteGuestSettlePayload,
        out bool triggerFinishAfterSettle,
        out bool accelerateFinishOnPortal)
    {
        hostLocalSettleDesc = null;
        extraLocalSettles = new();
        remoteGuestSettlePayload = null;
        triggerFinishAfterSettle = false;
        accelerateFinishOnPortal = false;

        if (!TryReadLevelSetMemory(args, out int memType, out int key, out int intVal, out float floatVal))
            return;

        if (key == LevelMemoryKeyBossLostHpPercent)
        {
            _bossLostHpPercent = memType == 2 ? (int)Math.Round(floatVal) : intVal;
            return;
        }

        if (key == LevelMemoryKeyPortalState)
        {
            if (intVal >= 2 && !_portalCompleteObserved)
            {
                _portalCompleteObserved = true;
                if (_fightSettled && !_disposed)
                    accelerateFinishOnPortal = true;
            }
            return;
        }

        bool? outcome = null;
        if (key == LevelMemoryKeySettlementOutcome)
        {
            outcome = intVal != 0;
        }
        else if (key == LevelMemoryKeyStagePhase)
        {
            // Authoritative 7.0 DlcRelinkLevel.tsv mob-wave FinalRanking stages (level_9025..9029_logic.lua)
            // write 40001 = 1 (Win) / 2 (Lose), whereas boss stages write 40001 = 7 (WinPortal) / 100 (LoseCloseUI).
            bool isMobStage = CurrentLevelId is >= 9025 and <= 9029;
            if (isMobStage)
            {
                if (intVal == 1) outcome = true;
                else if (intVal == 2) outcome = false;
            }
            else
            {
                if (intVal == 7) outcome = true;
                else if (intVal == 100) outcome = false;
            }
        }

        if (!outcome.HasValue || _stageSettled || _fightSettled)
            return;

        bool isWin = outcome.Value;
        _stageSettled = true;
        float stageElapsed = ElapsedLevelSeconds;

        // 1. Broadcast RpcLevelSettleResult [LevelId, Win, Time]
        byte[] levelSettlePacket = DlcFightXRpcCodec.BuildCommon(
            "RpcLevelSettleResult",
            BigWorldXRpc.Args(CurrentLevelId, isWin, stageElapsed),
            CurrentLevelId,
            targetControllerId: 0);
        BroadcastServerAuthoritativeLocked("XRpcCommon", levelSettlePacket);
        FlushArbitratorDeferred(deferred);

        if (isWin)
        {
            _clearedLevelIds.Add(CurrentLevelId);
            EnqueueStageDropsLocked(deferred);
        }

        bool hasMoreFinalRankingStages = isWin
            && SubMode == DlcRelinkModule.RoomSubModeRank
            && FinalRankingNodes.Count > 0
            && _stageIndex + 1 < FinalRankingNodes.Count;

        if (hasMoreFinalRankingStages)
            return;

        // 2. Final fight settlement (Casual win/lose, or FinalRanking final clear / defeat)
        _fightSettled = true;
        _fightWon = isWin;
        float totalElapsed = ElapsedTotalSeconds;
        int finishTimeSeconds = Math.Max(1, (int)Math.Round(totalElapsed));

        byte[] fightSettlePacket = DlcFightXRpcCodec.BuildCommon(
            "RpcSettleResult",
            BigWorldXRpc.Args(isWin, totalElapsed),
            CurrentLevelId,
            targetControllerId: 0);
        BroadcastServerAuthoritativeLocked("XRpcCommon", fightSettlePacket);
        FlushArbitratorDeferred(deferred);

        long teamScore = SubMode == DlcRelinkModule.RoomSubModeRank
            ? DlcFightSettlement.ComputeFinalRankingTeamScore(ChallengeRankId, _clearedLevelIds.Count, finishTimeSeconds)
            : 0;

        foreach (var p in _byController.Values.OrderBy(x => x.ControllerId))
        {
            if (!p.IsLocal || p.HasLeft || !p.JoinResponseQueued || p.MainSession is null)
                continue;
            var rankMembers = BuildRankTeamMembersLocked(p.ControllerId);
            var desc = BuildSettleDescriptorLocked(p.ControllerId, isWin, finishTimeSeconds, teamScore, rankMembers);
            if (p.ControllerId == DlcFightSnapshotBuilder.MasterControllerId)
                hostLocalSettleDesc = desc;
            else
                extraLocalSettles.Add((p.MainSession, desc));
        }

        if (HasRemoteP2PPeers && _byController.Values.Any(x => !x.IsLocal && !x.HasLeft))
        {
            var wireNotice = new RemoteSettleWirePayload
            {
                IsWin = isWin,
                FinishTimeSeconds = finishTimeSeconds,
                BossLostHpPercent = _bossLostHpPercent,
                TeamScore = teamScore,
                FinalLevelId = CurrentLevelId,
                ClearedLevelIds = new List<int>(_clearedLevelIds)
            };
            remoteGuestSettlePayload = System.Text.Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(wireNotice));
        }

        triggerFinishAfterSettle = true;
    }

    private static void SnapshotDropPreviewState(
        Session? mainSession,
        int levelId,
        out bool isFirstPass,
        out int passOrdinal,
        out int casualUsed,
        out int rankUsed)
    {
        bool fp = true;
        int po = 1;
        int cu = 0;
        int ru = 0;
        if (mainSession is not null)
        {
            long currentWeek = TaskModule.CurrentWeeklyResetPeriod(DlcRelinkModule.Clock().ToUnixTimeSeconds());
            mainSession.TryExecuteLocked(() =>
            {
                if (mainSession.player?.DlcRelink is not { } relink)
                    return;
                if (relink.Levels.TryGetValue(levelId, out var rec))
                {
                    fp = !rec.FirstPass;
                    po = rec.PassCount + 1;
                }
                if (relink.DropUpResetWeek == currentWeek)
                {
                    cu = relink.CasualDropUpTimesUsed;
                    ru = relink.RankDropUpTimesUsed;
                }
            });
        }
        isFirstPass = fp;
        passOrdinal = po;
        casualUsed = cu;
        rankUsed = ru;
    }

    private void EnqueueStageDropsLocked(List<Action> deferred)
    {
        int levelId = CurrentLevelId;
        int subMode = SubMode;
        int rankId = ChallengeRankId;
        int dropActorUuid = _dropActorUuid;
        int sourceUuid = _lastDeadBossUuid > 0 ? _lastDeadBossUuid : LevelProcessActorUuid;
        bool hasRemotePeers = HasRemoteP2PPeers;
        var activePeers = _byController.Values
            .Where(x => !x.HasLeft)
            .Select(p => (Participant: p, p.IsLocal, p.ControllerId, p.LocalPlayerId, p.MainSession, p.FightSession, p.JoinResponseQueued))
            .ToList();

        // Snapshot each player's Relink state outside _gate (under MainSession's session lock) to avoid
        // lock-order inversion and unsynchronized cross-thread Dictionary reads on PlayerDlcRelinkState.
        deferred.Add(() =>
        {
            int maxDropCount = 1;
            foreach (var entry in activePeers)
            {
                SnapshotDropPreviewState(entry.MainSession, levelId, out bool isFirstPass, out int passOrdinal, out int casualUsed, out int rankUsed);
                List<XDlcRelinkReward> rewards = DlcFightSettlement.PreviewStageDrops(
                    entry.LocalPlayerId,
                    levelId,
                    subMode,
                    rankId,
                    isFirstPass,
                    passOrdinal,
                    casualUsed,
                    rankUsed);
                maxDropCount = Math.Max(maxDropCount, rewards.Count);

                var dropNotify = new RelinkFightDropNotify
                {
                    PlayerId = unchecked((int)entry.LocalPlayerId),
                    Rewards = rewards,
                    Code = 0
                };
                byte[] rawDrop = MessagePackSerializer.Serialize(dropNotify);

                if (entry.IsLocal && entry.JoinResponseQueued && entry.FightSession is { } fightSession)
                {
                    DeliverDeferredToLocalParticipant(entry.Participant, fightSession, nameof(RelinkFightDropNotify), rawDrop);
                }
                else if (!entry.IsLocal && hasRemotePeers)
                {
                    P2PBridge.SendRelinkFightFrame(
                        FightId,
                        DlcFightSnapshotBuilder.MasterControllerId,
                        entry.ControllerId,
                        nameof(RelinkFightDropNotify),
                        rawDrop);
                }
            }

            if (dropActorUuid > 0)
            {
                byte[] playArgs = DlcFightSettlement.BuildGameplayDropPlayArgs(sourceUuid, durationSeconds: 2.0f, maxDropCount);
                byte[] playPacket = DlcFightXRpcCodec.BuildActorAction("RpcGameplayDropPlay", playArgs, levelId, dropActorUuid, targetControllerId: 0);
                foreach (var entry in activePeers)
                {
                    if (entry.IsLocal && entry.JoinResponseQueued && entry.FightSession is { } fightSession)
                        DeliverDeferredToLocalParticipant(entry.Participant, fightSession, "XRpcActorAction", playPacket);
                }
                if (hasRemotePeers)
                {
                    P2PBridge.SendRelinkFightFrame(
                        FightId,
                        DlcFightSnapshotBuilder.MasterControllerId,
                        0,
                        "XRpcActorAction",
                        playPacket);
                }
            }
        });
    }

    private static void DeliverDeferredToLocalParticipant(
        DlcFightParticipantState participant,
        Session fightSession,
        string packetName,
        byte[] rawBytes)
    {
        lock (participant.OutboundGate)
        {
            if (!participant.JoinResponseFlushed)
            {
                if (participant.PostJoinPendingQueue.Count < MaxReplayBufferEntries)
                    participant.PostJoinPendingQueue.Add((packetName, rawBytes));
                return;
            }
            SafeSendRawPush(fightSession, packetName, rawBytes);
        }
    }

    private void HandleSwitchLevelRequestLocked(byte[] args, List<Action> deferred)
    {
        int requestedTarget = 0;
        if (args is { Length: > 0 })
        {
            try
            {
                MessagePackReader r = new(args);
                if (r.ReadArrayHeader() >= 3)
                {
                    r.Skip(); // ControllerId
                    r.Skip(); // CurrentLevelId
                    requestedTarget = DlcFightXRpcCodec.ReadInt32Safe(ref r);
                }
            }
            catch { }
        }

        int targetLevelId = requestedTarget;
        if (targetLevelId <= 0 && FinalRankingNodes.Count > 0)
        {
            var ordered = FinalRankingNodes.OrderBy(n => n.OrderIndex).ToList();
            int nextIdx = _stageIndex + 1;
            if (nextIdx < ordered.Count)
                targetLevelId = ordered[nextIdx].LevelId;
        }
        if (targetLevelId <= 0 || targetLevelId == CurrentLevelId)
            return;

        int oldLevelId = CurrentLevelId;
        CurrentLevelId = targetLevelId;
        _stageIndex++;
        _stageSettled = false;
        _beginCheckRLObjectSent = false;
        _beginUpdateLevelSent = false;
        _portalCompleteObserved = false;
        CancelStageLoadingTimersLocked();
        _bossLostHpPercent = 0;
        _dropActorUuid = 0;
        _lastDeadBossUuid = 0;
        _stageStartSeconds = _clockSeconds();
        _stageReplicateBuffer.Clear();
        _actorControllers.Clear();
        _actorNpcTemplates.Clear();
        _hostileNpcUuids.Clear();
        _attribAppliedNpcUuids.Clear();
        _wrestle2?.ResetForStage();
        _skipVote?.ResetForStage();

        foreach (var p in _byController.Values)
        {
            p.EnteredCurrentLevel = false;
            p.BeginCheckRLObjectSent = false;
            p.RLObjectLoadCompleted = false;
            p.BeginUpdateLevelSent = false;
            p.ReplayedInitialActors = false;
        }

        foreach (var p in _byController.Values.Where(x => !x.HasLeft))
        {
            byte[] levelBytes = DlcFightSnapshotBuilder.BuildLevelSerializeData(
                this,
                p.ControllerId,
                targetLevelId,
                DlcFightSnapshotBuilder.LevelEnterTypeSwitchLevel,
                levelTime: 0f,
                relinkElapsedTime: ElapsedTotalSeconds);

            byte[] switchArgs = DlcFightSnapshotBuilder.BuildSwitchLevelNotifyArgs(
                p.ControllerId,
                oldLevelId,
                targetLevelId,
                levelBytes);

            byte[] packet = DlcFightXRpcCodec.BuildCommon(
                "RpcPlayerSwitchLevelNotify",
                switchArgs,
                levelId: 0,
                targetControllerId: p.ControllerId);

            if (p.IsLocal)
            {
                EnqueueDeliverToLocalParticipantLocked(p, "XRpcCommon", packet, deferred);
            }
            else if (HasRemoteP2PPeers)
            {
                byte toCtrl = p.ControllerId;
                deferred.Add(() => P2PBridge.SendRelinkFightFrame(FightId, DlcFightSnapshotBuilder.MasterControllerId, toCtrl, "XRpcCommon", packet));
            }
        }
    }

    private void HandleLocalLoadComplete(byte controllerId)
    {
        var deferred = new List<Action>();
        lock (_gate)
        {
            if (_disposed || !_byController.TryGetValue(controllerId, out var p) || p.HasLeft)
                return;

            p.LoadCompleted = true;

            if (!IsHost)
            {
                if (HasRemoteP2PPeers)
                {
                    byte ctrl = controllerId;
                    deferred.Add(() => P2PBridge.SendRelinkFightFrame(
                        FightId,
                        ctrl,
                        DlcFightSnapshotBuilder.MasterControllerId,
                        ControlPeerLoadComplete,
                        []));
                }
                if (_startFightReleased && !p.StartFightSent)
                    EnqueueStartFightNotifyForParticipantLocked(p, deferred);
            }
            else
            {
                if (_startFightReleased)
                {
                    if (!p.StartFightSent
                        && (p.ControllerId == DlcFightSnapshotBuilder.MasterControllerId || _guestStartFightReleased))
                    {
                        EnqueueStartFightNotifyForParticipantLocked(p, deferred);
                    }
                }
                else
                {
                    TryReleaseStartFightLocked(deferred);
                    if (!_startFightReleased)
                        EnsureLoadingStageTimeoutLocked(ref _loadCompleteBarrierCts, ReleaseStartFightOnTimeout);
                }
            }
        }
        ExecuteDeferred(deferred);
    }

    private void HandleRemotePeerLoadComplete(byte fromCtrlId)
    {
        if (!IsHost)
            return;

        var deferred = new List<Action>();
        lock (_gate)
        {
            if (_disposed || !_byController.TryGetValue(fromCtrlId, out var p) || p.HasLeft)
                return;

            p.LoadCompleted = true;

            if (_startFightReleased)
            {
                if (_guestStartFightReleased && !p.StartFightSent)
                    EnqueueStartFightNotifyForParticipantLocked(p, deferred);
            }
            else
            {
                TryReleaseStartFightLocked(deferred);
                if (!_startFightReleased)
                    EnsureLoadingStageTimeoutLocked(ref _loadCompleteBarrierCts, ReleaseStartFightOnTimeout);
            }
        }
        ExecuteDeferred(deferred);
    }

    private void HandleRemoteStartFightNotify()
    {
        var deferred = new List<Action>();
        lock (_gate)
        {
            if (_disposed)
                return;
            _startFightReleased = true;
            // Never yank a Guest client out of EFightState.Load before its own LoadCompleteRequest;
            // if LoadCompleteRequest arrives later, HandleLocalLoadComplete delivers StartFightNotify immediately.
            if (_byController.TryGetValue(LocalControllerId, out var localP)
                && !localP.HasLeft
                && localP.LoadCompleted
                && !localP.StartFightSent)
            {
                EnqueueStartFightNotifyForParticipantLocked(localP, deferred);
            }
        }
        ExecuteDeferred(deferred);
    }

    private void ReleaseStartFightOnTimeout(CancellationToken ct, int _)
    {
        var deferred = new List<Action>();
        lock (_gate)
        {
            if (_disposed || !IsHost || _startFightReleased || ct.IsCancellationRequested)
                return;
            ReleaseStartFightLocked(deferred);
        }
        ExecuteDeferred(deferred);
    }

    private void TryReleaseStartFightLocked(List<Action> deferred)
    {
        if (_startFightReleased)
            return;
        if (_byController.Values.All(x => x.HasLeft || x.LoadCompleted))
            ReleaseStartFightLocked(deferred);
    }

    private void ReleaseStartFightLocked(List<Action> deferred)
    {
        if (_startFightReleased)
            return;
        _startFightReleased = true;
        CancelAndClearTimer(ref _loadCompleteBarrierCts);

        // In multi-player co-op, start Host first so Host's OnEnterLevel replicates (XLevelProcess,
        // XGameplayFullChain, Boss, Host XNpc) queue on Guests before Guests execute OnEnterLevel.
        DlcFightParticipantState? host = null;
        bool holdGuestsForHost = IsHost
            && _byController.TryGetValue(DlcFightSnapshotBuilder.MasterControllerId, out host)
            && !host.HasLeft
            && host.LoadCompleted
            && !host.EnteredCurrentLevel
            && _byController.Values.Any(x => !x.HasLeft && x.ControllerId != DlcFightSnapshotBuilder.MasterControllerId);

        if (holdGuestsForHost)
        {
            if (!host!.StartFightSent)
                EnqueueStartFightNotifyForParticipantLocked(host, deferred);
            EnsureHostStartFightLeadTimeoutLocked();
            return;
        }

        _guestStartFightReleased = true;
        foreach (var p in _byController.Values)
        {
            if (!p.HasLeft && p.LoadCompleted && !p.StartFightSent)
                EnqueueStartFightNotifyForParticipantLocked(p, deferred);
        }
    }

    private void ReleaseGuestStartFightLocked(List<Action> deferred)
    {
        if (_guestStartFightReleased)
            return;
        _guestStartFightReleased = true;
        CancelAndClearTimer(ref _hostEnterStartFightCts);

        foreach (var p in _byController.Values)
        {
            if (!p.HasLeft && p.LoadCompleted && !p.StartFightSent)
                EnqueueStartFightNotifyForParticipantLocked(p, deferred);
        }
    }

    private void ReleaseGuestStartFightOnTimeout(CancellationToken ct)
    {
        var deferred = new List<Action>();
        lock (_gate)
        {
            if (_disposed || !IsHost || _guestStartFightReleased || ct.IsCancellationRequested)
                return;
            ReleaseGuestStartFightLocked(deferred);
        }
        ExecuteDeferred(deferred);
    }

    private void EnsureHostStartFightLeadTimeoutLocked()
    {
        if (_disposed || _hostEnterStartFightCts is not null || _guestStartFightReleased)
            return;
        int timeoutMs = HostStartFightLeadTimeoutMsOverride ?? 3_000;
        if (timeoutMs <= 0)
            return;
        _hostEnterStartFightCts = new CancellationTokenSource();
        CancellationToken ct = _hostEnterStartFightCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(timeoutMs, ct).ConfigureAwait(false);
                ReleaseGuestStartFightOnTimeout(ct);
            }
            catch (OperationCanceledException) { }
        });
    }

    private void EnqueueStartFightNotifyForParticipantLocked(DlcFightParticipantState participant, List<Action> deferred)
    {
        participant.StartFightSent = true;
        if (participant.IsLocal)
        {
            byte[] notifyBytes = MessagePackSerializer.Serialize(new StartFightNotify { Code = 0 });
            EnqueueDeliverToLocalParticipantLocked(participant, nameof(StartFightNotify), notifyBytes, deferred);
        }
        else if (IsHost && HasRemoteP2PPeers)
        {
            byte toCtrl = participant.ControllerId;
            deferred.Add(() => P2PBridge.SendRelinkFightFrame(
                FightId,
                DlcFightSnapshotBuilder.MasterControllerId,
                toCtrl,
                ControlStartFightNotify,
                []));
        }
    }

    private void HandlePlayerEnterLevelCompleteLocked(byte controllerId, List<Action> deferred)
    {
        if (!_byController.TryGetValue(controllerId, out var p) || p.HasLeft)
            return;
        p.EnteredCurrentLevel = true;

        if (IsHost
            && controllerId == DlcFightSnapshotBuilder.MasterControllerId
            && _startFightReleased
            && !_guestStartFightReleased)
        {
            ReleaseGuestStartFightLocked(deferred);
        }

        if (_beginCheckRLObjectSent)
        {
            if (!p.BeginCheckRLObjectSent)
                EnqueueBeginCheckRLObjectForParticipantLocked(p, deferred);
            return;
        }

        TryReleaseBeginCheckRLObjectLocked(deferred);
        if (!_beginCheckRLObjectSent)
            EnsureLoadingStageTimeoutLocked(ref _enterLevelBarrierCts, ReleaseBeginCheckRLObjectOnTimeout);
    }

    private void ReleaseBeginCheckRLObjectOnTimeout(CancellationToken ct, int expectedStage)
    {
        var deferred = new List<Action>();
        lock (_gate)
        {
            if (_disposed || !IsHost || _beginCheckRLObjectSent || ct.IsCancellationRequested || _stageIndex != expectedStage)
                return;
            ReleaseBeginCheckRLObjectLocked(deferred);
        }
        ExecuteDeferred(deferred);
    }

    private void TryReleaseBeginCheckRLObjectLocked(List<Action> deferred)
    {
        if (_beginCheckRLObjectSent)
            return;
        if (_byController.Values.All(x => x.HasLeft || x.EnteredCurrentLevel))
            ReleaseBeginCheckRLObjectLocked(deferred);
    }

    private void ReleaseBeginCheckRLObjectLocked(List<Action> deferred)
    {
        if (_beginCheckRLObjectSent)
            return;
        _beginCheckRLObjectSent = true;
        CancelAndClearTimer(ref _enterLevelBarrierCts);

        // Only deliver to peers that already sent RpcPlayerEnterLevelComplete (XFight.OnEnterLevel processes
        // queued replicates/status RPCs, clears _messageQueue, then sends RpcPlayerEnterLevelComplete).
        foreach (var p in _byController.Values)
        {
            if (!p.HasLeft && p.EnteredCurrentLevel && !p.BeginCheckRLObjectSent)
                EnqueueBeginCheckRLObjectForParticipantLocked(p, deferred);
        }
    }

    private void EnqueueBeginCheckRLObjectForParticipantLocked(DlcFightParticipantState participant, List<Action> deferred)
    {
        participant.BeginCheckRLObjectSent = true;
        byte[] packet = DlcFightXRpcCodec.BuildCommon(
            "RpcBeginCheckRLObjectCompleted",
            BigWorldXRpc.Args(),
            CurrentLevelId,
            targetControllerId: participant.ControllerId);
        if (participant.IsLocal)
        {
            EnqueueDeliverToLocalParticipantLocked(participant, "XRpcCommon", packet, deferred);
        }
        else if (HasRemoteP2PPeers)
        {
            byte toCtrl = participant.ControllerId;
            deferred.Add(() => P2PBridge.SendRelinkFightFrame(
                FightId,
                DlcFightSnapshotBuilder.MasterControllerId,
                toCtrl,
                "XRpcCommon",
                packet));
        }
    }

    private void HandleRLObjectLoadCompletedLocked(byte controllerId, List<Action> deferred)
    {
        // Reject out-of-order / stale Stage-N RpcRLObjectLoadCompleted (which carries LevelId=0)
        // arriving before Stage N+1's RpcBeginCheckRLObjectCompleted has been sent to this peer.
        if (!_byController.TryGetValue(controllerId, out var p) || p.HasLeft || !p.BeginCheckRLObjectSent)
            return;
        p.RLObjectLoadCompleted = true;

        if (_beginUpdateLevelSent)
        {
            if (!p.BeginUpdateLevelSent)
                EnqueueBeginUpdateLevelForParticipantLocked(p, ElapsedTotalSeconds, deferred);
            return;
        }

        TryReleaseBeginUpdateLevelLocked(deferred);
        if (!_beginUpdateLevelSent)
            EnsureLoadingStageTimeoutLocked(ref _rlObjectBarrierCts, ReleaseBeginUpdateLevelOnTimeout);
    }

    private void ReleaseBeginUpdateLevelOnTimeout(CancellationToken ct, int expectedStage)
    {
        var deferred = new List<Action>();
        lock (_gate)
        {
            if (_disposed || !IsHost || _beginUpdateLevelSent || ct.IsCancellationRequested || _stageIndex != expectedStage)
                return;
            ReleaseBeginUpdateLevelLocked(deferred);
        }
        ExecuteDeferred(deferred);
    }

    private void TryReleaseBeginUpdateLevelLocked(List<Action> deferred)
    {
        if (_beginUpdateLevelSent)
            return;
        if (_byController.Values.All(x => x.HasLeft || x.RLObjectLoadCompleted))
            ReleaseBeginUpdateLevelLocked(deferred);
    }

    private void ReleaseBeginUpdateLevelLocked(List<Action> deferred)
    {
        if (_beginUpdateLevelSent)
            return;
        _beginUpdateLevelSent = true;
        CancelAndClearTimer(ref _rlObjectBarrierCts);

        double now = _clockSeconds();
        float beginTime;
        if (_stageIndex == 0)
        {
            _fightStartSeconds = now;
            _stageStartSeconds = now;
            beginTime = 0f;
        }
        else
        {
            _stageStartSeconds = now;
            beginTime = ElapsedTotalSeconds;
        }

        foreach (var p in _byController.Values)
        {
            if (!p.HasLeft && p.RLObjectLoadCompleted && !p.BeginUpdateLevelSent)
                EnqueueBeginUpdateLevelForParticipantLocked(p, beginTime, deferred);
        }
    }

    private void EnqueueBeginUpdateLevelForParticipantLocked(DlcFightParticipantState participant, float beginTime, List<Action> deferred)
    {
        participant.BeginUpdateLevelSent = true;
        byte[] packet = DlcFightXRpcCodec.BuildCommon(
            "RpcBeginUpdateLevel",
            BigWorldXRpc.Args(beginTime),
            CurrentLevelId,
            targetControllerId: participant.ControllerId);
        if (participant.IsLocal)
        {
            EnqueueDeliverToLocalParticipantLocked(participant, "XRpcCommon", packet, deferred);
        }
        else if (HasRemoteP2PPeers)
        {
            byte toCtrl = participant.ControllerId;
            deferred.Add(() => P2PBridge.SendRelinkFightFrame(
                FightId,
                DlcFightSnapshotBuilder.MasterControllerId,
                toCtrl,
                "XRpcCommon",
                packet));
        }
    }

    private void EnsureLoadingStageTimeoutLocked(ref CancellationTokenSource? ctsSlot, Action<CancellationToken, int> onTimeout)
    {
        if (_disposed || ctsSlot is not null || Participants.Count <= 1)
            return;
        int timeoutMs = DlcFightManager.LoadingStageBarrierTimeoutMsOverride ?? 15_000;
        if (timeoutMs <= 0)
            return;
        int expectedStage = _stageIndex;
        ctsSlot = new CancellationTokenSource();
        CancellationToken ct = ctsSlot.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(timeoutMs, ct).ConfigureAwait(false);
                onTimeout(ct, expectedStage);
            }
            catch (OperationCanceledException) { }
        });
    }

    private static void CancelAndClearTimer(ref CancellationTokenSource? ctsSlot)
    {
        try { ctsSlot?.Cancel(); ctsSlot?.Dispose(); } catch { }
        ctsSlot = null;
    }

    private void CancelStageLoadingTimersLocked()
    {
        CancelAndClearTimer(ref _enterLevelBarrierCts);
        CancelAndClearTimer(ref _rlObjectBarrierCts);
    }

    private void HandleRemoteSettleNotice(byte[] rawBytes)
    {
        RemoteSettleWirePayload? payload;
        try
        {
            payload = JsonConvert.DeserializeObject<RemoteSettleWirePayload>(System.Text.Encoding.UTF8.GetString(rawBytes));
        }
        catch
        {
            return;
        }
        if (payload is null)
            return;

        DlcFightSettleDescriptor? localDesc = null;
        Session? localMain = null;
        lock (_gate)
        {
            if (_disposed || _fightSettled)
                return;
            _fightSettled = true;
            bool isForceExit = payload.SettleState == DlcFightSettlement.SettleStateForceExit;
            _fightWon = !isForceExit && payload.IsWin;
            _stageSettled = true;
            CurrentLevelId = payload.FinalLevelId > 0 ? payload.FinalLevelId : CurrentLevelId;
            _bossLostHpPercent = payload.BossLostHpPercent;
            _clearedLevelIds.Clear();
            _clearedLevelIds.AddRange(payload.ClearedLevelIds);

            if (_byController.TryGetValue(LocalControllerId, out var localP) && localP.MainSession is not null)
            {
                localMain = localP.MainSession;
                // Build viewer-mapped RankTeamMembers from Guest's own Participants so Host gets hostWireUid
                // and Guest gets its own real LocalPlayerId (prevents UID 10001 collision & preserves co-op dedup).
                var guestRankMembers = BuildRankTeamMembersLocked(LocalControllerId);
                localDesc = BuildSettleDescriptorLocked(
                    LocalControllerId,
                    _fightWon,
                    payload.FinishTimeSeconds,
                    payload.TeamScore,
                    guestRankMembers,
                    payload.SettleState);
            }
        }

        if (localMain is not null && localDesc is not null)
            DlcFightSettlement.SettleLocalPlayer(localMain, localDesc, publishFinalRankingToP2P: false);
    }

    private void ScheduleFinishFight(bool isWin)
    {
        // Win allows client drop + portal choreography (dropDuration ~2s + 5s + 3s = 10s; accelerated on 902502>=2).
        int defaultDelayMs = isWin ? (_portalCompleteObserved ? 1_000 : 10_000) : 3_000;
        int delayMs = DlcFightManager.PostSettleFinishDelayMsOverride ?? defaultDelayMs;
        if (delayMs <= 0)
        {
            FinishFightNow(aborted: false);
            return;
        }
        StartFinishTimer(delayMs);
    }

    private void AccelerateFinishOnPortalComplete()
    {
        int delayMs = DlcFightManager.PostSettleFinishDelayMsOverride ?? 1_000;
        if (delayMs <= 0)
        {
            FinishFightNow(aborted: false);
            return;
        }
        StartFinishTimer(delayMs);
    }

    private void StartFinishTimer(int delayMs)
    {
        CancellationToken ct;
        lock (_gate)
        {
            if (_disposed)
                return;
            try { _finishCts?.Cancel(); _finishCts?.Dispose(); } catch { }
            _finishCts = new CancellationTokenSource();
            ct = _finishCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
                FinishFightNow(aborted: false);
            }
            catch (OperationCanceledException) { }
        });
    }

    public void FinishFightNow(bool aborted)
    {
        var deferred = new List<Action>();
        bool isWin;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            isWin = _fightSettled && _fightWon;
            CancelTimersLocked();

            byte[] finishRpc = DlcFightXRpcCodec.BuildCommon("RpcFinishFight", BigWorldXRpc.Args(), CurrentLevelId, targetControllerId: 0);
            foreach (var p in _byController.Values)
            {
                if (p.IsLocal && p.FightSession is not null)
                {
                    byte[] finishNotifyBytes = MessagePackSerializer.Serialize(new FightFinishNotify
                    {
                        PlayerId = unchecked((int)p.LocalPlayerId),
                        Code = 0
                    });
                    EnqueueDeliverToLocalParticipantLocked(p, "XRpcCommon", finishRpc, deferred);
                    EnqueueDeliverToLocalParticipantLocked(p, nameof(FightFinishNotify), finishNotifyBytes, deferred);
                }
            }

            if (IsHost && HasRemoteP2PPeers)
            {
                deferred.Add(() =>
                {
                    P2PBridge.SendRelinkFightFrame(FightId, DlcFightSnapshotBuilder.MasterControllerId, 0, "XRpcCommon", finishRpc);
                    foreach (var remote in _byController.Values.Where(x => !x.IsLocal && !x.HasLeft))
                    {
                        byte[] finishNotify = MessagePackSerializer.Serialize(new FightFinishNotify
                        {
                            PlayerId = unchecked((int)remote.LocalPlayerId),
                            Code = 0
                        });
                        P2PBridge.SendRelinkFightFrame(FightId, DlcFightSnapshotBuilder.MasterControllerId, remote.ControllerId, nameof(FightFinishNotify), finishNotify);
                    }
                    P2PBridge.LeaveRelinkFight(FightId);
                });
            }
            else if (HasRemoteP2PPeers)
            {
                deferred.Add(() => P2PBridge.LeaveRelinkFight(FightId));
            }
        }

        ExecuteDeferred(deferred);
        _onDisposed(this);
        if (IsHost)
            _onFightFinished(new DlcRoomFightFinishedInfo { RoomId = RoomId, FightId = FightId, IsWin = isWin, Aborted = aborted });
    }

    // ---- Disconnect & Cleanup ----

    public void HandleControllerLeaveOrDisconnect(byte controllerId, bool isVoluntaryLeave)
    {
        if (IsHost && controllerId == DlcFightSnapshotBuilder.MasterControllerId)
        {
            AbortAsHost();
            return;
        }

        if (!IsHost && controllerId == LocalControllerId)
        {
            AbortAsGuest(isVoluntaryLeave ? "guest_left" : "guest_socket_closed", isVoluntaryLeave);
            return;
        }

        // Guest dropped on Host: remove cleanly so Host & remaining teammates can finish the fight.
        var deferred = new List<Action>();
        Session? departedLocalMain = null;
        DlcFightSettleDescriptor? departedLocalSettleDesc = null;
        long? departedLocalPlayerIdForRoomDetach = null;
        lock (_gate)
        {
            if (_disposed || !_byController.TryGetValue(controllerId, out var departed) || departed.HasLeft)
                return;

            // If this is a local same-server Guest leaving voluntarily, push ForceExit DlcBossSettleResponse
            // + RpcFinishFight/FightFinishNotify so its client XExitFightJob exits instead of freezing.
            if (departed.IsLocal && isVoluntaryLeave)
            {
                if (!_fightSettled && departed.JoinResponseQueued && departed.MainSession is not null)
                {
                    departedLocalMain = departed.MainSession;
                    departedLocalSettleDesc = BuildForceExitSettleDescriptorLocked(departed.ControllerId);
                }

                if (departed.FightSession is not null)
                {
                    byte[] finishRpc = DlcFightXRpcCodec.BuildCommon("RpcFinishFight", BigWorldXRpc.Args(), CurrentLevelId, targetControllerId: departed.ControllerId);
                    byte[] finishNotifyBytes = MessagePackSerializer.Serialize(new FightFinishNotify
                    {
                        PlayerId = unchecked((int)departed.LocalPlayerId),
                        Code = 0
                    });
                    EnqueueDeliverToLocalParticipantLocked(departed, "XRpcCommon", finishRpc, deferred);
                    EnqueueDeliverToLocalParticipantLocked(departed, nameof(FightFinishNotify), finishNotifyBytes, deferred);
                }

                departedLocalPlayerIdForRoomDetach = departed.LocalPlayerId;
            }

            departed.HasLeft = true;
            departed.FightSession = null;

            _wrestle2?.OnControllerDisconnected(controllerId);
            _skipVote?.OnControllerDisconnected(controllerId);
            FlushArbitratorDeferred(deferred);

            // Notify remaining clients via 7.0 RpcControllerLeaveLevel [LevelId, ControllerId].
            byte[] leaveRpc = DlcFightXRpcCodec.BuildCommon(
                "RpcControllerLeaveLevel",
                BigWorldXRpc.Args(CurrentLevelId, (int)controllerId),
                CurrentLevelId,
                targetControllerId: 0);
            BroadcastServerAuthoritativeLocked("XRpcCommon", leaveRpc);
            FlushArbitratorDeferred(deferred);

            if (!_barrierReleased && AllActiveParticipantsJoinedLocked())
                ReleaseBarrierLocked(deferred);

            if (!_startFightReleased && _byController.Values.Any(x => !x.HasLeft && x.LoadCompleted))
                TryReleaseStartFightLocked(deferred);

            if (_startFightReleased && !_guestStartFightReleased
                && !_byController.Values.Any(x => !x.HasLeft && x.ControllerId != DlcFightSnapshotBuilder.MasterControllerId))
            {
                _guestStartFightReleased = true;
                CancelAndClearTimer(ref _hostEnterStartFightCts);
            }

            if (!_beginCheckRLObjectSent && _byController.Values.Any(x => !x.HasLeft && x.EnteredCurrentLevel))
                TryReleaseBeginCheckRLObjectLocked(deferred);

            if (!_beginUpdateLevelSent && _byController.Values.Any(x => !x.HasLeft && x.RLObjectLoadCompleted))
                TryReleaseBeginUpdateLevelLocked(deferred);
        }

        if (departedLocalMain is not null && departedLocalSettleDesc is not null)
            DlcFightSettlement.SettleLocalPlayer(departedLocalMain, departedLocalSettleDesc, publishFinalRankingToP2P: false);

        ExecuteDeferred(deferred);

        if (departedLocalPlayerIdForRoomDetach is long detachPid)
            DlcRoomModule.OnGuestLeftFightEarly(detachPid, RoomId);
    }

    public void HandleRemotePeerDisconnected(string peerId, byte ctrlId, string reason)
    {
        if (IsDisposed)
            return;

        if (!IsHost)
        {
            if (ctrlId == DlcFightSnapshotBuilder.MasterControllerId
                || string.Equals(peerId, HostPeerId, StringComparison.OrdinalIgnoreCase))
            {
                AbortAsGuest(reason, isVoluntaryLeave: false);
            }
            return;
        }

        byte targetCtrl = ctrlId;
        if (targetCtrl == 0)
        {
            lock (_gate)
            {
                targetCtrl = _byController.Values
                    .FirstOrDefault(p => string.Equals(p.PeerId, peerId, StringComparison.OrdinalIgnoreCase))
                    ?.ControllerId ?? 0;
            }
        }

        if (targetCtrl > 1)
            HandleControllerLeaveOrDisconnect(targetCtrl, isVoluntaryLeave: false);
    }

    private void AbortAsHost()
    {
        var localSettles = new List<(Session MainSession, DlcFightSettleDescriptor Descriptor)>();
        byte[]? remoteSettleBytes = null;
        bool wasAlreadySettled;

        lock (_gate)
        {
            if (_disposed || _aborting)
                return;
            _aborting = true;
            wasAlreadySettled = _fightSettled;

            if (!_fightSettled)
            {
                _fightSettled = true;
                _fightWon = false;
                _stageSettled = true;
                int finishTimeSeconds = Math.Max(1, (int)Math.Round(ElapsedTotalSeconds));

                foreach (var p in _byController.Values.OrderBy(x => x.ControllerId))
                {
                    if (!p.IsLocal || p.HasLeft || !p.JoinResponseQueued || p.MainSession is null)
                        continue;
                    localSettles.Add((p.MainSession, BuildForceExitSettleDescriptorLocked(p.ControllerId, finishTimeSeconds)));
                }

                if (HasRemoteP2PPeers && _byController.Values.Any(x => !x.IsLocal && !x.HasLeft))
                {
                    var wireNotice = new RemoteSettleWirePayload
                    {
                        IsWin = false,
                        SettleState = DlcFightSettlement.SettleStateForceExit,
                        FinishTimeSeconds = finishTimeSeconds,
                        BossLostHpPercent = _bossLostHpPercent,
                        TeamScore = 0,
                        FinalLevelId = CurrentLevelId,
                        ClearedLevelIds = new List<int>()
                    };
                    remoteSettleBytes = System.Text.Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(wireNotice));
                }
            }
        }

        // Push ForceExit DlcBossSettleResponse before RpcFinishFight so client XExitFightJob's
        // CheckLuaSettleCb (XMVCA.XDlcWorld:HasResult) unblocks immediately instead of freezing.
        foreach (var (mainSession, desc) in localSettles)
            DlcFightSettlement.SettleLocalPlayer(mainSession, desc, publishFinalRankingToP2P: false);

        if (remoteSettleBytes is not null)
            P2PBridge.SendRelinkFightFrame(FightId, DlcFightSnapshotBuilder.MasterControllerId, 0, ControlRelinkSettle, remoteSettleBytes);

        if (HasRemoteP2PPeers)
            P2PBridge.SendRelinkFightFrame(FightId, DlcFightSnapshotBuilder.MasterControllerId, 0, ControlHostAbort, []);

        FinishFightNow(aborted: !wasAlreadySettled);
    }

    private void AbortAsGuest(string reason, bool isVoluntaryLeave)
    {
        Session? localMain = null;
        DlcFightSettleDescriptor? localDesc = null;
        bool wasAlreadySettled;
        bool notifyHostOfGuestLeave;
        long? leavingLocalPlayerId = null;

        lock (_gate)
        {
            if (_disposed || _aborting)
                return;
            _aborting = true;
            wasAlreadySettled = _fightSettled;

            if (!_fightSettled)
            {
                _fightSettled = true;
                _fightWon = false;
                _stageSettled = true;
                if (_byController.TryGetValue(LocalControllerId, out var localP)
                    && localP.JoinResponseQueued
                    && localP.MainSession is not null)
                {
                    localMain = localP.MainSession;
                    localDesc = BuildForceExitSettleDescriptorLocked(LocalControllerId);
                }
            }

            notifyHostOfGuestLeave = isVoluntaryLeave && HasRemoteP2PPeers;
            if (isVoluntaryLeave && _byController.TryGetValue(LocalControllerId, out var lp))
                leavingLocalPlayerId = lp.LocalPlayerId;
        }

        if (localMain is not null && localDesc is not null)
            DlcFightSettlement.SettleLocalPlayer(localMain, localDesc, publishFinalRankingToP2P: false);

        if (notifyHostOfGuestLeave)
            P2PBridge.SendRelinkFightFrame(FightId, LocalControllerId, DlcFightSnapshotBuilder.MasterControllerId, ControlGuestLeave, []);

        FinishFightNow(aborted: !wasAlreadySettled);

        if (leavingLocalPlayerId is long pid)
            DlcRoomModule.OnGuestLeftFightEarly(pid, RoomId);
    }

    private void CancelTimersLocked()
    {
        CancelAndClearTimer(ref _barrierCts);
        CancelAndClearTimer(ref _loadCompleteBarrierCts);
        CancelAndClearTimer(ref _hostEnterStartFightCts);
        CancelStageLoadingTimersLocked();
        CancelAndClearTimer(ref _tickCts);
        CancelAndClearTimer(ref _finishCts);
    }

    // ---- Helpers ----

    private Session? GetParticipantMainSession(byte controllerId)
    {
        lock (_gate)
            return _byController.TryGetValue(controllerId, out var p) ? p.MainSession : null;
    }

    private List<DlcRelinkRankPlayerRecord> BuildRankTeamMembersLocked(byte viewerControllerId)
    {
        return _byController.Values
            .OrderBy(p => p.ControllerId)
            .Select(p => new DlcRelinkRankPlayerRecord
            {
                PlayerId = ResolvePlayerIdForViewer(p.ControllerId, viewerControllerId),
                Name = p.Name,
                CharacterId = p.NpcData.Character.Id,
                StyleType = p.NpcData.Character.StyleType > 0 ? p.NpcData.Character.StyleType : 1,
                HeadPortraitId = p.HeadPortraitId,
                HeadFrameId = p.HeadFrameId,
                TeamId = p.ControllerId
            })
            .ToList();
    }

    private DlcFightSettleDescriptor BuildForceExitSettleDescriptorLocked(byte localCtrlId, int? finishTimeOverride = null)
    {
        int finishTimeSeconds = finishTimeOverride ?? Math.Max(1, (int)Math.Round(ElapsedTotalSeconds));
        var rankMembers = BuildRankTeamMembersLocked(localCtrlId);
        return BuildSettleDescriptorLocked(
            localCtrlId,
            isWin: false,
            finishTimeSeconds,
            teamScore: 0,
            rankMembers,
            settleState: DlcFightSettlement.SettleStateForceExit);
    }

    private DlcFightSettleDescriptor BuildSettleDescriptorLocked(
        byte localCtrlId,
        bool isWin,
        int finishTimeSeconds,
        long teamScore,
        List<DlcRelinkRankPlayerRecord> rankMembers,
        int settleState = DlcFightSettlement.SettleStateNone)
    {
        var localP = _byController[localCtrlId];
        var roster = _byController.Values
            .OrderBy(p => p.ControllerId)
            .Select(p => new DlcFightSettleRosterEntry
            {
                ControllerId = p.ControllerId,
                DisplayPlayerId = ResolvePlayerIdForViewer(p.ControllerId, localCtrlId),
                Name = p.Name,
                IsLeader = p.IsLeader,
                HeadPortraitId = p.HeadPortraitId,
                HeadFrameId = p.HeadFrameId,
                NpcData = p.NpcData
            })
            .ToList();

        return new DlcFightSettleDescriptor
        {
            FightId = FightId,
            RoomId = RoomId,
            WorldId = WorldId,
            InitialLevelId = InitialLevelId,
            FinalLevelId = CurrentLevelId,
            SubMode = SubMode,
            ChallengeRankId = ChallengeRankId,
            IsWin = isWin,
            SettleState = settleState,
            FinishTimeSeconds = finishTimeSeconds,
            BossLostHpPercent = _bossLostHpPercent,
            TeamScore = teamScore,
            LocalControllerId = localCtrlId,
            LocalCharacterId = localP.NpcData.Character.Id,
            LocalStyleType = localP.NpcData.Character.StyleType,
            LeaderDisplayPlayerId = ResolvePlayerIdForViewer(DlcFightSnapshotBuilder.MasterControllerId, localCtrlId),
            ClearedLevelIds = new List<int>(_clearedLevelIds),
            FinalRankingNodes = new List<DlcRelinkFinalRankingNode>(FinalRankingNodes),
            Roster = roster,
            RankTeamMembers = rankMembers
        };
    }

    private static uint GetCanonicalWireUid(DlcFightParticipantState p) =>
        p.WireUid > 0 ? p.WireUid : (uint)(0x4000_0000 + p.ControllerId);

    private byte ResolveSubjectControllerFromSenderIdLocked(byte senderCtrlId, bool fromRemoteP2P, byte actorCtrlId, int rawPlayerId)
    {
        // Only Host (MasterControllerId) may originate non-zero PlayerIds for another controller;
        // pin non-Host peers strictly to their authenticated senderCtrlId to prevent PlayerId spoofing.
        if (senderCtrlId != DlcFightSnapshotBuilder.MasterControllerId)
            return senderCtrlId;

        if (!fromRemoteP2P)
        {
            foreach (var p in _byController.Values)
            {
                if (unchecked((int)ResolvePlayerIdForViewer(p.ControllerId, senderCtrlId)) == rawPlayerId)
                    return p.ControllerId;
            }
        }

        foreach (var p in _byController.Values)
        {
            if (unchecked((int)GetCanonicalWireUid(p)) == rawPlayerId)
                return p.ControllerId;
        }

        if (actorCtrlId > 0 && _byController.ContainsKey(actorCtrlId))
            return actorCtrlId;
        return senderCtrlId;
    }

    private byte[] NormalizeXRpcPlayerIdsToWireLocked(byte senderCtrlId, bool fromRemoteP2P, string packetName, byte[] rawBytes)
    {
        if (!DlcFightXRpcCodec.TryRewriteXRpcPlayerIds(
                packetName,
                rawBytes,
                (actorCtrlId, rawPlayerId) =>
                {
                    byte subjectCtrlId = ResolveSubjectControllerFromSenderIdLocked(senderCtrlId, fromRemoteP2P, actorCtrlId, rawPlayerId);
                    return _byController.TryGetValue(subjectCtrlId, out var subject)
                        ? unchecked((int)GetCanonicalWireUid(subject))
                        : rawPlayerId;
                },
                out byte[] normalized))
        {
            return rawBytes;
        }
        return normalized;
    }

    private byte[] TranslateWireXRpcPlayerIdsForViewerLocked(byte viewerControllerId, byte sourceControllerId, string packetName, byte[] wireBytes)
    {
        if (!DlcFightXRpcCodec.TryRewriteXRpcPlayerIds(
                packetName,
                wireBytes,
                (actorCtrlId, wirePlayerId) =>
                {
                    byte subjectCtrlId = 0;
                    // Non-Host peers may only originate PlayerIds for themselves.
                    if (sourceControllerId > 0
                        && sourceControllerId != DlcFightSnapshotBuilder.MasterControllerId
                        && _byController.ContainsKey(sourceControllerId))
                    {
                        subjectCtrlId = sourceControllerId;
                    }
                    else
                    {
                        foreach (var p in _byController.Values)
                        {
                            if (unchecked((int)GetCanonicalWireUid(p)) == wirePlayerId)
                            {
                                subjectCtrlId = p.ControllerId;
                                break;
                            }
                        }
                        if (subjectCtrlId == 0)
                        {
                            if (actorCtrlId > 0 && _byController.ContainsKey(actorCtrlId))
                                subjectCtrlId = actorCtrlId;
                            else if (sourceControllerId > 0 && _byController.ContainsKey(sourceControllerId))
                                subjectCtrlId = sourceControllerId;
                        }
                    }
                    return subjectCtrlId > 0
                        ? unchecked((int)ResolvePlayerIdForViewer(subjectCtrlId, viewerControllerId))
                        : wirePlayerId;
                },
                out byte[] translated))
        {
            return wireBytes;
        }
        return translated;
    }

    private void EnqueueDeliverToAllLocalLocked(string packetName, byte[] rawBytes, byte excludeControllerId, List<Action> deferred)
    {
        foreach (var p in _byController.Values)
        {
            if (!p.IsLocal || p.HasLeft || p.ControllerId == excludeControllerId)
                continue;
            EnqueueDeliverToLocalParticipantLocked(p, packetName, rawBytes, deferred, sourceControllerId: excludeControllerId);
        }
    }

    private void EnqueueDeliverToLocalParticipantLocked(
        DlcFightParticipantState participant,
        string packetName,
        byte[] rawBytes,
        List<Action> deferred,
        byte sourceControllerId = 0)
    {
        byte[] deliveredBytes = TranslateWireXRpcPlayerIdsForViewerLocked(participant.ControllerId, sourceControllerId, packetName, rawBytes);
        if (!participant.JoinResponseQueued)
        {
            // Only buffer frames for peers that have already sent JoinWorldRequest (waiting on ready barrier);
            // peers that have not connected yet will receive a clean initial actor replay when they join late.
            if (participant.JoinRequestReceived && participant.PreJoinPushBuffer.Count < MaxReplayBufferEntries)
                participant.PreJoinPushBuffer.Add((packetName, deliveredBytes));
            return;
        }
        if (participant.FightSession is { } session)
        {
            deferred.Add(() =>
            {
                lock (participant.OutboundGate)
                {
                    if (!participant.JoinResponseFlushed)
                    {
                        if (participant.PostJoinPendingQueue.Count < MaxReplayBufferEntries)
                            participant.PostJoinPendingQueue.Add((packetName, deliveredBytes));
                        return;
                    }
                    SafeSendRawPush(session, packetName, deliveredBytes);
                }
            });
        }
    }

    private static void ExecuteDeferred(List<Action> actions)
    {
        foreach (var action in actions)
            action();
    }

    private static void SafeSendResponse<T>(Session session, T response, int packetId) where T : new()
    {
        if (session.State is SessionState.Disconnected)
            return;
        try { session.SendResponse(response, packetId); } catch { }
    }

    private static void SafeSendRawPush(Session session, string name, byte[] bytes)
    {
        if (session.State is SessionState.Disconnected)
            return;
        try { session.SendPush(name, bytes); } catch { }
    }

    private static int ExtractDeadActorUuid(string rpcName, byte[] args, int envelopeActorUuid)
    {
        if (rpcName == "XRpcNpcDieRequest" && args is { Length: > 0 })
        {
            try
            {
                MessagePackReader r = new(args);
                if (r.ReadArrayHeader() >= 1)
                {
                    int npcId = DlcFightXRpcCodec.ReadInt32Safe(ref r);
                    if (npcId > 0)
                        return npcId;
                }
            }
            catch { }
        }
        return envelopeActorUuid;
    }

    private static bool TryReadLevelSetMemory(byte[] args, out int memType, out int key, out int intVal, out float floatVal)
    {
        memType = key = intVal = 0;
        floatVal = 0f;
        if (args is not { Length: > 0 })
            return false;
        try
        {
            MessagePackReader r = new(args);
            int count = r.ReadArrayHeader();
            if (count < 3)
                return false;
            memType = DlcFightXRpcCodec.ReadInt32Safe(ref r);
            key = DlcFightXRpcCodec.ReadInt32Safe(ref r);
            intVal = DlcFightXRpcCodec.ReadInt32Safe(ref r);
            if (count >= 4)
                floatVal = DlcFightXRpcCodec.ReadFloatSafe(ref r);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private sealed class RemoteSettleWirePayload
    {
        public bool IsWin { get; set; }
        public int SettleState { get; set; }
        public int FinishTimeSeconds { get; set; }
        public int BossLostHpPercent { get; set; }
        public long TeamScore { get; set; }
        public int FinalLevelId { get; set; }
        public List<int> ClearedLevelIds { get; set; } = new();
        public List<DlcRelinkRankPlayerRecord> RankTeamMembers { get; set; } = new();
    }
}
