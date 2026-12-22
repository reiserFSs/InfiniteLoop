using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.GameServer.P2P;
using AscNet.Logging;

namespace AscNet.GameServer.Handlers.BigWorld;

internal readonly record struct BigWorldNpcPoseUpdate(
    float X,
    float Y,
    float Z,
    float Qx,
    float Qy,
    float Qz,
    float Qw,
    int PosSyncType,
    int RotSyncType,
    int MoveType,
    int OnAirType,
    bool IsOnMovePlatform);

// P2P Shared Babylonia hubs (Commercial District A 4001, Commercial District B 5001, F.O.S. 6001).
// AscNet policy: replicates each remote peer's single active controlled avatar (excluding LevelNpcs such as
// follower Lucia and backstage team members) using native StatusSync XRpcActorReplicate + XRpcNpcPositionAndRotation.
internal static class BigWorldP2PHub
{
    internal const int MaxVisibleRemotePeers = 24;
    // AscNet P2P policy: reserved Behavior2ScriptEvent msgType for Babylonia photo pose sync.
    internal const int PhotoPoseBehaviorMsgType = 9001;
    internal const int BehaviorDoRideEnd = 10;
    internal const int BehaviorDoJump = 11;
    internal const int BehaviorDoBehavior2ScriptEvent = 33;
    internal const int BehaviorDoSitDown = 36;
    internal const int BehaviorDoSitUp = 37;
    private const int MaxTrackedPeersPerLevel = 256;
    private const long PublishThrottleMs = 100;
    private const long ReconcileIntervalMs = 500;
    private const long HeartbeatIntervalMs = 5_000;
    private const long PeerTimeoutMs = 15_000;
    private const long PoseLateJoinRefreshDelayMs = 1_000;
    private const long BehaviorSyncGraceMs = 1_500;
    private const float SitSnapIgnoreDistSq = 0.35f * 0.35f;
    private const int TickIntervalMs = 2_000;
    private const float DistanceSwapHysteresisMeters = 5f;
    private const int DefaultPosSyncType = 1; // EPosSyncType.Normal
    private const int DefaultRotSyncType = 2; // ERotSyncType.SoftForce

    private sealed class SpawnedRemotePeer
    {
        public int NpcUuid;
        public List<int> EquipUuids = [];
        public string AvatarSignature = string.Empty;
        public int MsgId;
        public bool IsSitting;
        public int AppliedPoseActionId;
        public bool NeedsPoseLateJoinRefresh;
        public long SpawnedAtMs;
    }

    private sealed class HubSessionState
    {
        public required Session Session;
        public int LevelId;
        public float LocalX;
        public float LocalY;
        public float LocalZ;
        public float LocalQx;
        public float LocalQy;
        public float LocalQz;
        public float LocalQw = 1f;
        public int LastMoveType;
        public int LastOnAirType;
        public bool IsSitting;
        public float[]? SitPos;
        public float[]? SitRot;
        public int PoseActionId;
        public long LastSitDownMs;
        public long LastPublishMs;
        public long LastReconcileMs;
        public string LastAvatarSignature = string.Empty;
        public readonly Dictionary<uint, SpawnedRemotePeer> Spawned = new();
    }

    private sealed class RemotePeerEntry
    {
        public required string PeerId;
        public uint PeerUid;
        public required P2PBigWorldPeerState State;
        public required string AvatarSignature;
        public long LastSeenMs;
        public long LastBehaviorActivityMs;
    }

    private static readonly Logger Log = new(typeof(BigWorldP2PHub), LogLevel.INFO, LogLevel.DEBUG);
    private static readonly object HubLock = new();
    private static readonly Dictionary<Session, HubSessionState> Sessions = new();
    private static readonly Dictionary<int, Dictionary<uint, RemotePeerEntry>> RemotePeersByLevel = new();
    private static Timer? _tickTimer;
    private static int _tickRunning;

    internal static bool IsPublicHubLevel(int levelId) => levelId is 4001 or 5001 or 6001;

    internal static bool TryGetActiveHubLevel(Session session, out int levelId)
    {
        lock (HubLock)
        {
            if (Sessions.TryGetValue(session, out HubSessionState? state))
            {
                levelId = state.LevelId;
                return true;
            }
        }
        levelId = 0;
        return false;
    }

    internal static void ResetForTests()
    {
        Timer? timerToDispose;
        lock (HubLock)
        {
            Sessions.Clear();
            RemotePeersByLevel.Clear();
            timerToDispose = _tickTimer;
            _tickTimer = null;
        }
        timerToDispose?.Dispose();
    }

    internal static void OnBridgeReconnected()
    {
        if (!P2PBridge.IsEnabled)
            return;

        List<(Session Session, int LevelId, BigWorldNpcPoseUpdate Pose, bool IsSitting, float[]? SitPos, float[]? SitRot, int PoseActionId)> active;
        lock (HubLock)
        {
            if (Sessions.Count == 0)
                return;
            active = Sessions.Values
                .Where(s => s.Session.State is not SessionState.Disconnected)
                .Select(s => (s.Session, s.LevelId, new BigWorldNpcPoseUpdate(
                    s.LocalX, s.LocalY, s.LocalZ,
                    s.LocalQx, s.LocalQy, s.LocalQz, s.LocalQw,
                    DefaultPosSyncType, DefaultRotSyncType, s.LastMoveType, s.LastOnAirType, false),
                    s.IsSitting, CloneVec3(s.SitPos), CloneVec3(s.SitRot), s.PoseActionId))
                .ToList();
        }

        long nowMs = Environment.TickCount64;
        foreach (var (session, levelId, pose, isSitting, sitPos, sitRot, poseActionId) in active)
        {
            (P2PBigWorldPeerState? syncState, string sig) = BuildLocalSyncState(session, levelId, pose, isSitting, sitPos, sitRot, poseActionId);
            if (syncState is null)
                continue;
            bool stillActive = false;
            lock (HubLock)
            {
                if (Sessions.TryGetValue(session, out HubSessionState? hubSession) && hubSession.LevelId == levelId)
                {
                    hubSession.LastAvatarSignature = sig;
                    hubSession.LastPublishMs = nowMs;
                    stillActive = true;
                }
            }
            if (stillActive)
                P2PBridge.PublishBigWorldSync(syncState);
        }
    }

    internal static void TickForTests(long? nowOverrideMs = null) => RunMaintenanceTick(nowOverrideMs);

    private static void EnsureTimerLocked()
    {
        _tickTimer ??= new Timer(_ =>
        {
            try
            {
                RunMaintenanceTick(null);
            }
            catch (Exception ex)
            {
                Log.Warn($"BigWorldP2PHub maintenance tick failed: {ex.Message}");
            }
        }, null, TickIntervalMs, TickIntervalMs);
    }

    private static Timer? DetachTimerIfEmptyLocked()
    {
        if (Sessions.Count > 0)
            return null;
        Timer? timer = _tickTimer;
        _tickTimer = null;
        return timer;
    }

    private static void RunMaintenanceTick(long? nowOverrideMs)
    {
        if (Interlocked.Exchange(ref _tickRunning, 1) != 0)
            return;
        try
        {
            long nowMs = nowOverrideMs ?? Environment.TickCount64;
            List<(Session Session, int LevelId, bool NeedHeartbeat, BigWorldNpcPoseUpdate Pose, bool IsSitting, float[]? SitPos, float[]? SitRot, int PoseActionId)> snapshot;
            lock (HubLock)
            {
                if (Sessions.Count == 0)
                    return;
                snapshot = Sessions.Values
                    .Where(s => s.Session.State is not SessionState.Disconnected)
                    .Select(s => (
                        s.Session,
                        s.LevelId,
                        nowMs - s.LastPublishMs >= HeartbeatIntervalMs,
                        new BigWorldNpcPoseUpdate(
                            s.LocalX, s.LocalY, s.LocalZ,
                            s.LocalQx, s.LocalQy, s.LocalQz, s.LocalQw,
                            DefaultPosSyncType, DefaultRotSyncType, s.LastMoveType, s.LastOnAirType, false),
                        s.IsSitting,
                        CloneVec3(s.SitPos),
                        CloneVec3(s.SitRot),
                        s.PoseActionId))
                    .ToList();
            }

            List<(Session Session, int LevelId, P2PBigWorldPeerState State, string Sig)> heartbeats = [];
            Dictionary<Session, HashSet<uint>> priorityBySession = new(snapshot.Count);
            foreach (var (session, levelId, needHeartbeat, pose, isSitting, sitPos, sitRot, poseActionId) in snapshot)
            {
                priorityBySession[session] = SnapshotPriorityUids(session);
                if (needHeartbeat && P2PBridge.IsEnabled)
                {
                    (P2PBigWorldPeerState? syncState, string sig) = BuildLocalSyncState(session, levelId, pose, isSitting, sitPos, sitRot, poseActionId);
                    if (syncState is not null)
                        heartbeats.Add((session, levelId, syncState, sig));
                }
            }

            List<Action> actions = [];
            List<P2PBigWorldPeerState> heartbeatsToPublish = [];
            lock (HubLock)
            {
                foreach (var (session, levelId, state, sig) in heartbeats)
                {
                    if (Sessions.TryGetValue(session, out HubSessionState? hubSession) && hubSession.LevelId == levelId)
                    {
                        hubSession.LastAvatarSignature = sig;
                        hubSession.LastPublishMs = nowMs;
                        heartbeatsToPublish.Add(state);
                    }
                }

                HashSet<int> activeLevels = [];
                foreach (HubSessionState hubSession in Sessions.Values)
                    activeLevels.Add(hubSession.LevelId);
                foreach (int levelId in activeLevels)
                    SweepExpiredPeersLocked(levelId, nowMs, actions);

                foreach (HubSessionState hubSession in Sessions.Values)
                {
                    hubSession.LastReconcileMs = nowMs;
                    HashSet<uint> priority = priorityBySession.TryGetValue(hubSession.Session, out var set) ? set : [];
                    ReconcileSessionLocked(hubSession, priority, updatedPeerUid: null, nowMs, actions);
                }
            }

            foreach (P2PBigWorldPeerState state in heartbeatsToPublish)
                P2PBridge.PublishBigWorldSync(state);
            RunActions(actions);
        }
        finally
        {
            Volatile.Write(ref _tickRunning, 0);
        }
    }

    internal static void OnLevelEntered(Session session, int levelId)
    {
        if (!P2PBridge.IsEnabled)
            return;

        if (!IsPublicHubLevel(levelId)
            || BigWorldMainlineModule.IsMainlineWorld(session.BigWorldWorldId)
            || session.player.BigWorldState.InstLevelId != 0
            || session.player.BigWorldState.SubLevelId != 0
            || !BigWorldActors.HasView(session, levelId))
        {
            OnLeaveHub(session, sendDespawns: false);
            return;
        }

        OnLeaveHub(session, sendDespawns: false);

        (P2PBigWorldPeerState? initialSync, string avatarSig) = BuildLocalSyncState(session, levelId, poseOverride: null);
        if (initialSync is null)
            return;

        long nowMs = Environment.TickCount64;
        HashSet<uint> priorityUids = SnapshotPriorityUids(session);
        List<Action> actions = [];
        bool shouldJoinTopic;

        lock (HubLock)
        {
            shouldJoinTopic = !Sessions.Values.Any(s => s.LevelId == levelId);
            HubSessionState hubSession = new()
            {
                Session = session,
                LevelId = levelId,
                LocalX = initialSync.X,
                LocalY = initialSync.Y,
                LocalZ = initialSync.Z,
                LocalQx = initialSync.Qx,
                LocalQy = initialSync.Qy,
                LocalQz = initialSync.Qz,
                LocalQw = initialSync.Qw,
                LastMoveType = initialSync.MoveType,
                LastOnAirType = initialSync.OnAirType,
                LastPublishMs = nowMs,
                LastReconcileMs = nowMs,
                LastAvatarSignature = avatarSig,
            };
            Sessions[session] = hubSession;
            EnsureTimerLocked();
            SweepExpiredPeersLocked(levelId, nowMs, actions);
            ReconcileSessionLocked(hubSession, priorityUids, updatedPeerUid: null, nowMs, actions);
        }

        if (shouldJoinTopic)
            P2PBridge.JoinBigWorld(levelId);
        P2PBridge.PublishBigWorldSync(initialSync);
        RunActions(actions);
    }

    internal static void OnLeaveHub(Session session, bool sendDespawns = true)
    {
        int leftLevel = 0;
        bool lastSessionInLevel = false;
        List<int> toDespawn = [];
        Timer? timerToDispose = null;

        lock (HubLock)
        {
            if (!Sessions.Remove(session, out HubSessionState? hubSession))
                return;
            leftLevel = hubSession.LevelId;
            if (sendDespawns)
            {
                foreach (SpawnedRemotePeer spawned in hubSession.Spawned.Values)
                {
                    toDespawn.AddRange(spawned.EquipUuids);
                    toDespawn.Add(spawned.NpcUuid);
                }
            }
            hubSession.Spawned.Clear();
            lastSessionInLevel = !Sessions.Values.Any(s => s.LevelId == leftLevel);
            if (lastSessionInLevel)
                RemotePeersByLevel.Remove(leftLevel);
            timerToDispose = DetachTimerIfEmptyLocked();
        }

        timerToDispose?.Dispose();

        if (sendDespawns && toDespawn.Count > 0 && session.State is not SessionState.Disconnected)
        {
            foreach (int uuid in toDespawn)
                PushRemoveActor(session, leftLevel, uuid);
        }

        if (lastSessionInLevel && IsPublicHubLevel(leftLevel))
        {
            P2PBridge.PublishBigWorldExit(leftLevel);
            P2PBridge.LeaveBigWorld(leftLevel);
        }
    }

    internal static void OnLocalPose(Session session, int levelId, BigWorldNpcPoseUpdate pose)
    {
        if (!P2PBridge.IsEnabled || !IsPublicHubLevel(levelId))
            return;

        long nowMs = Environment.TickCount64;
        bool shouldPublish = false;
        bool shouldReconcile = false;
        bool isSitting = false;
        float[]? sitPos = null;
        float[]? sitRot = null;
        int poseActionId = 0;

        lock (HubLock)
        {
            if (!Sessions.TryGetValue(session, out HubSessionState? hubSession) || hubSession.LevelId != levelId)
                return;

            float dx = pose.X - hubSession.LocalX;
            float dy = pose.Y - hubSession.LocalY;
            float dz = pose.Z - hubSession.LocalZ;
            float distSq = dx * dx + dy * dy + dz * dz;
            bool moved = distSq >= 0.0001f;
            bool clearedActivity = false;
            if (moved && pose.MoveType != 0)
            {
                // Ignore the brief seat-snap pose update right after DoSitDown so sitting isn't immediately cleared.
                bool inSitSnapGrace = hubSession.IsSitting
                    && (nowMs - hubSession.LastSitDownMs) < BehaviorSyncGraceMs
                    && distSq < SitSnapIgnoreDistSq;
                if (!inSitSnapGrace && (hubSession.IsSitting || hubSession.PoseActionId != 0))
                {
                    hubSession.IsSitting = false;
                    hubSession.SitPos = null;
                    hubSession.SitRot = null;
                    hubSession.PoseActionId = 0;
                    clearedActivity = true;
                }
            }
            bool stateChanged = clearedActivity || pose.MoveType != hubSession.LastMoveType || pose.OnAirType != hubSession.LastOnAirType;
            long publishElapsed = nowMs - hubSession.LastPublishMs;
            long reconcileElapsed = nowMs - hubSession.LastReconcileMs;

            (float qx, float qy, float qz, float qw) = SanitizeQuaternion(pose.Qx, pose.Qy, pose.Qz, pose.Qw);
            hubSession.LocalX = pose.X;
            hubSession.LocalY = pose.Y;
            hubSession.LocalZ = pose.Z;
            hubSession.LocalQx = qx;
            hubSession.LocalQy = qy;
            hubSession.LocalQz = qz;
            hubSession.LocalQw = qw;

            if (stateChanged || publishElapsed >= HeartbeatIntervalMs || (moved && publishElapsed >= PublishThrottleMs))
            {
                hubSession.LastMoveType = pose.MoveType;
                hubSession.LastOnAirType = pose.OnAirType;
                hubSession.LastPublishMs = nowMs;
                shouldPublish = true;
                isSitting = hubSession.IsSitting;
                sitPos = CloneVec3(hubSession.SitPos);
                sitRot = CloneVec3(hubSession.SitRot);
                poseActionId = hubSession.PoseActionId;
            }

            if (RemotePeersByLevel.TryGetValue(levelId, out var peers) && peers.Count > 0
                && reconcileElapsed >= ReconcileIntervalMs)
            {
                hubSession.LastReconcileMs = nowMs;
                shouldReconcile = true;
            }
        }

        if (shouldPublish)
        {
            (P2PBigWorldPeerState? syncState, string sig) = BuildLocalSyncState(session, levelId, pose, isSitting, sitPos, sitRot, poseActionId);
            if (syncState is not null)
            {
                lock (HubLock)
                {
                    if (Sessions.TryGetValue(session, out HubSessionState? hubSession) && hubSession.LevelId == levelId)
                        hubSession.LastAvatarSignature = sig;
                }
                P2PBridge.PublishBigWorldSync(syncState);
            }
        }

        if (shouldReconcile)
        {
            HashSet<uint> priorityUids = SnapshotPriorityUids(session);
            List<Action> actions = [];
            lock (HubLock)
            {
                if (Sessions.TryGetValue(session, out HubSessionState? hubSession) && hubSession.LevelId == levelId)
                {
                    SweepExpiredPeersLocked(levelId, nowMs, actions);
                    ReconcileSessionLocked(hubSession, priorityUids, updatedPeerUid: null, nowMs, actions);
                }
            }
            RunActions(actions);
        }
    }

    internal static void OnLocalBehavior(Session session, int levelId, P2PBigWorldBehavior behavior)
    {
        if (!P2PBridge.IsEnabled || !IsPublicHubLevel(levelId))
            return;
        if (!TrySanitizeBehavior(behavior, out P2PBigWorldBehavior sanitized, out int? photoPoseActionId))
            return;

        long nowMs = Environment.TickCount64;
        bool activityChanged = false;
        BigWorldNpcPoseUpdate currentPose = default;
        bool isSitting = false;
        float[]? sitPos = null;
        float[]? sitRot = null;
        int poseActionId = 0;

        lock (HubLock)
        {
            if (!Sessions.TryGetValue(session, out HubSessionState? hubSession) || hubSession.LevelId != levelId)
                return;

            switch (sanitized.BehaviorType)
            {
                case BehaviorDoSitDown:
                    hubSession.IsSitting = true;
                    hubSession.SitPos = CloneVec3(sanitized.Float3[0]);
                    hubSession.SitRot = CloneVec3(sanitized.Float3[1]);
                    hubSession.LocalX = sanitized.Float3[0][0];
                    hubSession.LocalY = sanitized.Float3[0][1];
                    hubSession.LocalZ = sanitized.Float3[0][2];
                    hubSession.LastSitDownMs = nowMs;
                    hubSession.PoseActionId = 0;
                    activityChanged = true;
                    break;
                case BehaviorDoSitUp:
                    hubSession.IsSitting = false;
                    hubSession.SitPos = null;
                    hubSession.SitRot = null;
                    activityChanged = true;
                    break;
                case BehaviorDoJump:
                    if (hubSession.IsSitting || hubSession.PoseActionId != 0)
                        activityChanged = true;
                    hubSession.IsSitting = false;
                    hubSession.SitPos = null;
                    hubSession.SitRot = null;
                    hubSession.PoseActionId = 0;
                    break;
                case BehaviorDoBehavior2ScriptEvent:
                    hubSession.PoseActionId = photoPoseActionId ?? 0;
                    if (hubSession.PoseActionId > 0)
                    {
                        hubSession.IsSitting = false;
                        hubSession.SitPos = null;
                        hubSession.SitRot = null;
                    }
                    activityChanged = true;
                    break;
            }

            if (activityChanged)
            {
                hubSession.LastPublishMs = nowMs;
                currentPose = new BigWorldNpcPoseUpdate(
                    hubSession.LocalX, hubSession.LocalY, hubSession.LocalZ,
                    hubSession.LocalQx, hubSession.LocalQy, hubSession.LocalQz, hubSession.LocalQw,
                    DefaultPosSyncType, DefaultRotSyncType, hubSession.LastMoveType, hubSession.LastOnAirType, false);
                isSitting = hubSession.IsSitting;
                sitPos = CloneVec3(hubSession.SitPos);
                sitRot = CloneVec3(hubSession.SitRot);
                poseActionId = hubSession.PoseActionId;
            }
        }

        P2PBridge.PublishBigWorldBehavior(levelId, sanitized);
        if (activityChanged)
        {
            (P2PBigWorldPeerState? syncState, string sig) = BuildLocalSyncState(session, levelId, currentPose, isSitting, sitPos, sitRot, poseActionId);
            if (syncState is not null)
            {
                lock (HubLock)
                {
                    if (Sessions.TryGetValue(session, out HubSessionState? hubSession) && hubSession.LevelId == levelId)
                        hubSession.LastAvatarSignature = sig;
                }
                P2PBridge.PublishBigWorldSync(syncState);
            }
        }
    }

    internal static void OnLocalAvatarChanged(Session session)
    {
        if (!P2PBridge.IsEnabled)
            return;

        int levelId;
        BigWorldNpcPoseUpdate currentPose;
        lock (HubLock)
        {
            if (!Sessions.TryGetValue(session, out HubSessionState? hubSession))
                return;
            levelId = hubSession.LevelId;
            hubSession.IsSitting = false;
            hubSession.SitPos = null;
            hubSession.SitRot = null;
            hubSession.PoseActionId = 0;
            currentPose = new BigWorldNpcPoseUpdate(
                hubSession.LocalX, hubSession.LocalY, hubSession.LocalZ,
                hubSession.LocalQx, hubSession.LocalQy, hubSession.LocalQz, hubSession.LocalQw,
                DefaultPosSyncType, DefaultRotSyncType, hubSession.LastMoveType, hubSession.LastOnAirType, false);
        }

        (P2PBigWorldPeerState? syncState, string sig) = BuildLocalSyncState(session, levelId, currentPose);
        if (syncState is null)
            return;

        lock (HubLock)
        {
            if (Sessions.TryGetValue(session, out HubSessionState? hubSession) && hubSession.LevelId == levelId)
            {
                hubSession.LastAvatarSignature = sig;
                hubSession.LastPublishMs = Environment.TickCount64;
            }
        }
        P2PBridge.PublishBigWorldSync(syncState);
    }

    internal static void OnRemoteSync(string peerId, uint peerUid, P2PBigWorldPeerState state)
    {
        if (!IsPublicHubLevel(state.LevelId) || !BigWorldModule.IsValidRemotePlayerNpcId(state.NpcId))
            return;
        if (!IsFinitePose(state))
            return;

        (state.Qx, state.Qy, state.Qz, state.Qw) = SanitizeQuaternion(state.Qx, state.Qy, state.Qz, state.Qw);
        SanitizePeerActivityState(state);
        long nowMs = Environment.TickCount64;
        string avatarSig = BuildAvatarSignature(state);
        List<Session> targetSessions;
        lock (HubLock)
        {
            targetSessions = Sessions.Values.Where(s => s.LevelId == state.LevelId).Select(s => s.Session).ToList();
            if (targetSessions.Count == 0)
                return;
        }

        Dictionary<Session, HashSet<uint>> priorityBySession = new(targetSessions.Count);
        foreach (Session session in targetSessions)
            priorityBySession[session] = SnapshotPriorityUids(session);

        List<Action> actions = [];
        lock (HubLock)
        {
            if (!RemotePeersByLevel.TryGetValue(state.LevelId, out Dictionary<uint, RemotePeerEntry>? peers))
            {
                peers = new Dictionary<uint, RemotePeerEntry>();
                RemotePeersByLevel[state.LevelId] = peers;
            }

            SweepExpiredPeersLocked(state.LevelId, nowMs, actions);
            if (!peers.ContainsKey(peerUid) && peers.Count >= MaxTrackedPeersPerLevel)
            {
                uint oldestUid = 0;
                long oldestSeen = long.MaxValue;
                foreach ((uint existingUid, RemotePeerEntry existingEntry) in peers)
                {
                    if (existingEntry.LastSeenMs < oldestSeen)
                    {
                        oldestSeen = existingEntry.LastSeenMs;
                        oldestUid = existingUid;
                    }
                }
                if (oldestUid != 0)
                {
                    peers.Remove(oldestUid);
                    foreach (HubSessionState hubSession in Sessions.Values)
                    {
                        if (hubSession.LevelId == state.LevelId && hubSession.Spawned.Remove(oldestUid, out SpawnedRemotePeer? oldSpawned))
                            EnqueueDespawn(hubSession.Session, state.LevelId, oldSpawned, actions);
                    }
                }
            }

            long prevBehaviorActivityMs = 0;
            if (peers.TryGetValue(peerUid, out RemotePeerEntry? prevEntry))
            {
                prevBehaviorActivityMs = prevEntry.LastBehaviorActivityMs;
                // Guard against gossip reordering: do not let a slightly older in-flight BigWorldSync revert a fresh
                // BigWorldBehavior (DoSitDown / DoSitUp / photo pose) within BehaviorSyncGraceMs.
                if (prevBehaviorActivityMs > 0 && nowMs - prevBehaviorActivityMs < BehaviorSyncGraceMs)
                {
                    state.IsSitting = prevEntry.State.IsSitting;
                    state.SitPos = CloneVec3(prevEntry.State.SitPos);
                    state.SitRot = CloneVec3(prevEntry.State.SitRot);
                    state.PoseActionId = prevEntry.State.PoseActionId;
                }
            }

            peers[peerUid] = new RemotePeerEntry
            {
                PeerId = peerId,
                PeerUid = peerUid,
                State = state,
                AvatarSignature = avatarSig,
                LastSeenMs = nowMs,
                LastBehaviorActivityMs = prevBehaviorActivityMs,
            };

            foreach (HubSessionState hubSession in Sessions.Values)
            {
                if (hubSession.LevelId != state.LevelId)
                    continue;
                HashSet<uint> priority = priorityBySession.TryGetValue(hubSession.Session, out var set) ? set : [];
                ReconcileSessionLocked(hubSession, priority, updatedPeerUid: peerUid, nowMs, actions);
            }
        }
        RunActions(actions);
    }

    internal static void OnRemoteBehavior(string peerId, uint peerUid, int levelId, P2PBigWorldBehavior behavior)
    {
        if (!IsPublicHubLevel(levelId))
            return;
        if (!TrySanitizeBehavior(behavior, out P2PBigWorldBehavior sanitized, out int? photoPoseActionId))
            return;

        long nowMs = Environment.TickCount64;
        List<Action> actions = [];
        lock (HubLock)
        {
            if (RemotePeersByLevel.TryGetValue(levelId, out Dictionary<uint, RemotePeerEntry>? peers)
                && peers.TryGetValue(peerUid, out RemotePeerEntry? entry))
            {
                entry.LastSeenMs = nowMs;
                switch (sanitized.BehaviorType)
                {
                    case BehaviorDoSitDown:
                        entry.State.IsSitting = true;
                        entry.State.SitPos = CloneVec3(sanitized.Float3[0]);
                        entry.State.SitRot = CloneVec3(sanitized.Float3[1]);
                        entry.State.PoseActionId = 0;
                        entry.LastBehaviorActivityMs = nowMs;
                        break;
                    case BehaviorDoSitUp:
                        entry.State.IsSitting = false;
                        entry.State.SitPos = null;
                        entry.State.SitRot = null;
                        entry.LastBehaviorActivityMs = nowMs;
                        break;
                    case BehaviorDoJump:
                        entry.State.IsSitting = false;
                        entry.State.SitPos = null;
                        entry.State.SitRot = null;
                        entry.State.PoseActionId = 0;
                        entry.LastBehaviorActivityMs = nowMs;
                        break;
                    case BehaviorDoBehavior2ScriptEvent:
                        entry.State.PoseActionId = photoPoseActionId ?? 0;
                        if (entry.State.PoseActionId > 0)
                        {
                            entry.State.IsSitting = false;
                            entry.State.SitPos = null;
                            entry.State.SitRot = null;
                        }
                        entry.LastBehaviorActivityMs = nowMs;
                        break;
                }
            }

            foreach (HubSessionState hubSession in Sessions.Values)
            {
                if (hubSession.LevelId != levelId || hubSession.Session.State is SessionState.Disconnected)
                    continue;
                if (!hubSession.Spawned.TryGetValue(peerUid, out SpawnedRemotePeer? spawned))
                    continue;

                switch (sanitized.BehaviorType)
                {
                    case BehaviorDoSitDown:
                        spawned.IsSitting = true;
                        spawned.AppliedPoseActionId = 0;
                        spawned.NeedsPoseLateJoinRefresh = false;
                        break;
                    case BehaviorDoSitUp:
                        spawned.IsSitting = false;
                        break;
                    case BehaviorDoJump:
                        spawned.IsSitting = false;
                        spawned.AppliedPoseActionId = 0;
                        spawned.NeedsPoseLateJoinRefresh = false;
                        break;
                    case BehaviorDoBehavior2ScriptEvent:
                        spawned.AppliedPoseActionId = photoPoseActionId ?? 0;
                        spawned.NeedsPoseLateJoinRefresh = false;
                        if (spawned.AppliedPoseActionId > 0)
                            spawned.IsSitting = false;
                        break;
                }

                EnqueueBehaviorPush(hubSession.Session, levelId, spawned.NpcUuid, sanitized, actions);
            }
        }
        RunActions(actions);
    }

    internal static void OnRemoteExit(uint peerUid, int levelId)
    {
        if (!IsPublicHubLevel(levelId))
            return;

        List<Session> targetSessions;
        lock (HubLock)
        {
            if (!RemotePeersByLevel.TryGetValue(levelId, out Dictionary<uint, RemotePeerEntry>? peers) || !peers.Remove(peerUid))
            {
                // Still check whether any session had spawned this peer.
                if (!Sessions.Values.Any(s => s.LevelId == levelId && s.Spawned.ContainsKey(peerUid)))
                    return;
            }
            targetSessions = Sessions.Values.Where(s => s.LevelId == levelId).Select(s => s.Session).ToList();
        }

        Dictionary<Session, HashSet<uint>> priorityBySession = new(targetSessions.Count);
        foreach (Session session in targetSessions)
            priorityBySession[session] = SnapshotPriorityUids(session);

        List<Action> actions = [];
        lock (HubLock)
        {
            foreach (HubSessionState hubSession in Sessions.Values)
            {
                if (hubSession.LevelId != levelId)
                    continue;
                if (hubSession.Spawned.Remove(peerUid, out SpawnedRemotePeer? spawned))
                    EnqueueDespawn(hubSession.Session, levelId, spawned, actions);
                HashSet<uint> priority = priorityBySession.TryGetValue(hubSession.Session, out var set) ? set : [];
                ReconcileSessionLocked(hubSession, priority, updatedPeerUid: null, Environment.TickCount64, actions);
            }
        }
        RunActions(actions);
    }

    internal static void OnRemoteChat(int levelId, NotifyChatMessage chat)
    {
        if (!IsPublicHubLevel(levelId))
            return;

        List<Session> recipients;
        lock (HubLock)
        {
            recipients = Sessions.Values
                .Where(s => s.LevelId == levelId && s.Session.State is not SessionState.Disconnected)
                .Select(s => s.Session)
                .ToList();
        }

        foreach (Session session in recipients)
        {
            bool blocked;
            lock (Session.GetPlayerOperationLock(session.player.PlayerData.Id))
                blocked = session.player.Social.Blocked.ContainsKey((uint)chat.SenderId);
            if (blocked)
                continue;
            session.SendPush(chat);
        }
    }

    private static void SweepExpiredPeersLocked(int levelId, long nowMs, List<Action> actions)
    {
        if (!RemotePeersByLevel.TryGetValue(levelId, out Dictionary<uint, RemotePeerEntry>? peers) || peers.Count == 0)
            return;

        List<uint>? expired = null;
        foreach ((uint uid, RemotePeerEntry entry) in peers)
        {
            if (nowMs - entry.LastSeenMs > PeerTimeoutMs)
            {
                expired ??= [];
                expired.Add(uid);
            }
        }
        if (expired is null)
            return;

        foreach (uint uid in expired)
        {
            peers.Remove(uid);
            foreach (HubSessionState hubSession in Sessions.Values)
            {
                if (hubSession.LevelId == levelId && hubSession.Spawned.Remove(uid, out SpawnedRemotePeer? spawned))
                    EnqueueDespawn(hubSession.Session, levelId, spawned, actions);
            }
        }
    }

    private static void ReconcileSessionLocked(
        HubSessionState hubSession,
        HashSet<uint> priorityUids,
        uint? updatedPeerUid,
        long nowMs,
        List<Action> actions)
    {
        if (hubSession.Session.State is SessionState.Disconnected)
            return;

        if (!RemotePeersByLevel.TryGetValue(hubSession.LevelId, out Dictionary<uint, RemotePeerEntry>? peers) || peers.Count == 0)
        {
            foreach (SpawnedRemotePeer spawned in hubSession.Spawned.Values)
                EnqueueDespawn(hubSession.Session, hubSession.LevelId, spawned, actions);
            hubSession.Spawned.Clear();
            return;
        }

        HashSet<uint> desired = SelectVisiblePeers(hubSession, peers, priorityUids);

        // Despawn peers no longer visible.
        List<uint>? toRemove = null;
        foreach (uint uid in hubSession.Spawned.Keys)
        {
            if (!desired.Contains(uid))
            {
                toRemove ??= [];
                toRemove.Add(uid);
            }
        }
        if (toRemove is not null)
        {
            foreach (uint uid in toRemove)
            {
                if (hubSession.Spawned.Remove(uid, out SpawnedRemotePeer? spawned))
                    EnqueueDespawn(hubSession.Session, hubSession.LevelId, spawned, actions);
            }
        }

        // Spawn newly visible peers, re-spawn on avatar change, or push live pose/state updates.
        foreach (uint uid in desired)
        {
            if (!peers.TryGetValue(uid, out RemotePeerEntry? entry))
                continue;

            if (!hubSession.Spawned.TryGetValue(uid, out SpawnedRemotePeer? existing)
                || !string.Equals(existing.AvatarSignature, entry.AvatarSignature, StringComparison.Ordinal))
            {
                if (existing is not null)
                {
                    EnqueueDespawn(hubSession.Session, hubSession.LevelId, existing, actions);
                    hubSession.Spawned.Remove(uid);
                }
                if (TryEnqueueSpawn(hubSession.Session, hubSession.LevelId, entry, nowMs, actions, out SpawnedRemotePeer spawned))
                    hubSession.Spawned[uid] = spawned;
                continue;
            }

            P2PBigWorldPeerState s = entry.State;
            // Reconcile sit state transitions (recovers if a DoSitDown/DoSitUp gossip packet was missed).
            if (!existing.IsSitting && s.IsSitting && IsValidVec3(s.SitPos) && IsValidVec3(s.SitRot))
            {
                existing.IsSitting = true;
                existing.AppliedPoseActionId = 0;
                existing.NeedsPoseLateJoinRefresh = false;
                EnqueueBehaviorPush(hubSession.Session, hubSession.LevelId, existing.NpcUuid,
                    BuildSitDownBehavior(s.SitPos!, s.SitRot!), actions);
            }
            else if (existing.IsSitting && !s.IsSitting)
            {
                existing.IsSitting = false;
                EnqueueBehaviorPush(hubSession.Session, hubSession.LevelId, existing.NpcUuid,
                    new P2PBigWorldBehavior { BehaviorType = BehaviorDoSitUp }, actions);
            }

            // Reconcile photo pose (including one delayed late-joiner refresh once client Lua hooks the new XNpc).
            if (!s.IsSitting)
            {
                if (s.PoseActionId > 0 && IsActivePhotoPoseAction(s.PoseActionId))
                {
                    if (existing.AppliedPoseActionId != s.PoseActionId
                        || (existing.NeedsPoseLateJoinRefresh && nowMs - existing.SpawnedAtMs >= PoseLateJoinRefreshDelayMs))
                    {
                        existing.AppliedPoseActionId = s.PoseActionId;
                        existing.NeedsPoseLateJoinRefresh = false;
                        EnqueueBehaviorPush(hubSession.Session, hubSession.LevelId, existing.NpcUuid,
                            BuildPhotoPoseBehavior(s.PoseActionId), actions);
                    }
                }
                else if (existing.AppliedPoseActionId != 0)
                {
                    existing.AppliedPoseActionId = 0;
                    existing.NeedsPoseLateJoinRefresh = false;
                    int idleActionId = BigWorldModule.DefaultPhotographIdleActionId.Value;
                    if (idleActionId > 0)
                    {
                        EnqueueBehaviorPush(hubSession.Session, hubSession.LevelId, existing.NpcUuid,
                            BuildPhotoPoseBehavior(idleActionId), actions);
                    }
                }
            }

            if (updatedPeerUid == uid && !(existing.IsSitting && s.IsSitting))
            {
                int msgId = ++existing.MsgId;
                byte[] args = BigWorldModule.BuildNpcPositionAndRotationArgs(
                    s.X, s.Y, s.Z, s.Qx, s.Qy, s.Qz, s.Qw,
                    s.PosSyncType, s.RotSyncType, s.MoveType, s.OnAirType, s.IsOnMovePlatform, msgId);
                Session target = hubSession.Session;
                int levelId = hubSession.LevelId;
                int npcUuid = existing.NpcUuid;
                actions.Add(() => target.SendPush("XRpcComponentAction",
                    BigWorldXRpc.ComponentAction("XRpcNpcPositionAndRotation", args, levelId, npcUuid, target: 0)));
            }
        }
    }

    private static HashSet<uint> SelectVisiblePeers(
        HubSessionState hubSession,
        Dictionary<uint, RemotePeerEntry> peers,
        HashSet<uint> priorityUids)
    {
        if (peers.Count <= MaxVisibleRemotePeers)
            return peers.Keys.ToHashSet();

        // Friends and guildmates first, then nearest 3D distance; currently spawned peers get a 5m hysteresis bonus.
        return peers.Values
            .OrderByDescending(p => priorityUids.Contains(p.PeerUid))
            .ThenBy(p =>
            {
                float dx = p.State.X - hubSession.LocalX;
                float dy = p.State.Y - hubSession.LocalY;
                float dz = p.State.Z - hubSession.LocalZ;
                float dist = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
                return hubSession.Spawned.ContainsKey(p.PeerUid)
                    ? Math.Max(0f, dist - DistanceSwapHysteresisMeters)
                    : dist;
            })
            .ThenBy(p => p.PeerUid)
            .Take(MaxVisibleRemotePeers)
            .Select(p => p.PeerUid)
            .ToHashSet();
    }

    private static bool TryEnqueueSpawn(
        Session session,
        int levelId,
        RemotePeerEntry entry,
        long nowMs,
        List<Action> actions,
        out SpawnedRemotePeer spawned)
    {
        spawned = null!;
        if (BigWorldActors.AllocateServerUuid(session, levelId) is not (int npcUuid, int npcSeq))
            return false;

        P2PBigWorldPeerState s = entry.State;
        Theatre5WorldNpcData npcData = BuildRemoteNpcData(entry.PeerUid, s);
        byte[] npcRep = BigWorldModule.BuildRemotePlayerNpcReplicate(
            levelId, npcData, entry.PeerUid, npcUuid, npcSeq,
            s.X, s.Y, s.Z, s.Qx, s.Qy, s.Qz, s.Qw);

        List<int> equipUuids = [];
        List<byte[]> equipReps = [];
        foreach (int equipId in BigWorldModule.NpcWeaponEquipIds(s.NpcId))
        {
            if (BigWorldActors.AllocateServerUuid(session, levelId) is not (int eqUuid, int eqSeq))
                continue;
            equipUuids.Add(eqUuid);
            equipReps.Add(BigWorldModule.BuildEquipReplicate(
                levelId, equipId, npcUuid, eqUuid, BigWorldXRpc.ServerControllerId, eqSeq, playerId: 0));
        }

        bool initialSitting = s.IsSitting && IsValidVec3(s.SitPos) && IsValidVec3(s.SitRot);
        bool initialPose = !initialSitting && IsActivePhotoPoseAction(s.PoseActionId);
        spawned = new SpawnedRemotePeer
        {
            NpcUuid = npcUuid,
            EquipUuids = equipUuids,
            AvatarSignature = entry.AvatarSignature,
            MsgId = 0,
            IsSitting = initialSitting,
            AppliedPoseActionId = initialPose ? s.PoseActionId : 0,
            NeedsPoseLateJoinRefresh = initialPose,
            SpawnedAtMs = nowMs,
        };

        actions.Add(() =>
        {
            if (session.State is SessionState.Disconnected)
                return;
            session.SendPush("XRpcActorReplicate", npcRep);
            foreach (byte[] eqRep in equipReps)
                session.SendPush("XRpcActorReplicate", eqRep);
        });

        if (initialSitting)
            EnqueueBehaviorPush(session, levelId, npcUuid, BuildSitDownBehavior(s.SitPos!, s.SitRot!), actions);
        else if (initialPose)
            EnqueueBehaviorPush(session, levelId, npcUuid, BuildPhotoPoseBehavior(s.PoseActionId), actions);

        return true;
    }

    private static void EnqueueBehaviorPush(
        Session session,
        int levelId,
        int npcUuid,
        P2PBigWorldBehavior behavior,
        List<Action> actions)
    {
        P2PBigWorldBehavior perSession = behavior;
        if (behavior.BehaviorType == BehaviorDoBehavior2ScriptEvent && behavior.Ints.Count >= 3)
        {
            perSession = new P2PBigWorldBehavior
            {
                BehaviorType = behavior.BehaviorType,
                Ints = [behavior.Ints[0], behavior.Ints[1], npcUuid],
            };
        }
        byte[] args = BigWorldModule.BuildNpcSyncBehaviorArgs(perSession);
        byte[] packet = BigWorldXRpc.ActorAction("XRpcNpcSyncBehavior", args, levelId, npcUuid, target: 0);
        actions.Add(() =>
        {
            if (session.State is SessionState.Disconnected)
                return;
            session.SendPush("XRpcActorAction", packet);
        });
    }

    private static void EnqueueDespawn(Session session, int levelId, SpawnedRemotePeer spawned, List<Action> actions)
    {
        List<int> uuids = [.. spawned.EquipUuids, spawned.NpcUuid];
        actions.Add(() =>
        {
            if (session.State is SessionState.Disconnected)
                return;
            foreach (int uuid in uuids)
                PushRemoveActor(session, levelId, uuid);
        });
    }

    private static void PushRemoveActor(Session session, int levelId, int uuid) =>
        session.SendPush("XRpcCommon", BigWorldXRpc.Common("XRpcRemoveActor", BigWorldXRpc.Args(levelId, uuid, false), levelId, target: 0));

    private static void RunActions(List<Action> actions)
    {
        foreach (Action action in actions)
            action();
    }

    private static (P2PBigWorldPeerState? State, string Signature) BuildLocalSyncState(
        Session session,
        int levelId,
        BigWorldNpcPoseUpdate? poseOverride,
        bool isSitting = false,
        float[]? sitPos = null,
        float[]? sitRot = null,
        int poseActionId = 0)
    {
        Player player = session.player;
        lock (Session.GetPlayerOperationLock(player.PlayerData.Id))
        {
            BigWorldPlayerState bw = player.BigWorldState;
            List<Theatre5WorldNpcData> npcs = BigWorldModule.BuildNpcList(player);
            if (npcs.Count == 0)
                return (null, string.Empty);

            int idx = Math.Clamp(bw.CurNpcPos, 0, npcs.Count - 1);
            Theatre5WorldNpcData active = npcs[idx];
            if (!BigWorldModule.IsValidRemotePlayerNpcId(active.Id))
                return (null, string.Empty);

            float x, y, z, qx, qy, qz, qw;
            int posSync = DefaultPosSyncType, rotSync = DefaultRotSyncType, moveType = 0, onAirType = 0;
            bool onPlatform = false;
            if (poseOverride is { } p)
            {
                (x, y, z, qx, qy, qz, qw) = (p.X, p.Y, p.Z, p.Qx, p.Qy, p.Qz, p.Qw);
                posSync = p.PosSyncType;
                rotSync = p.RotSyncType;
                moveType = p.MoveType;
                onAirType = p.OnAirType;
                onPlatform = p.IsOnMovePlatform;
            }
            else if (bw.LastPosition is { } lp && bw.LastLevelId == levelId)
            {
                (x, y, z) = ((float)lp.X, (float)lp.Y, (float)lp.Z);
                if (bw.LastRotation is { } lr)
                {
                    (qx, qy, qz, qw) = ((float)lr.X, (float)lr.Y, (float)lr.Z, (float)lr.W);
                }
                else
                {
                    double half = (bw.LastRotationY ?? 0D) * (Math.PI / 360D);
                    (qx, qy, qz, qw) = (0f, (float)Math.Sin(half), 0f, (float)Math.Cos(half));
                }
            }
            else if (BigWorldModule.Levels.Value.TryGetValue(levelId, out var lvl))
            {
                (x, y, z) = ((float)lvl.PositionX, (float)lvl.PositionY, (float)lvl.PositionZ);
                double half = lvl.RotationY * (Math.PI / 360D);
                (qx, qy, qz, qw) = (0f, (float)Math.Sin(half), 0f, (float)Math.Cos(half));
            }
            else
            {
                return (null, string.Empty);
            }

            (qx, qy, qz, qw) = SanitizeQuaternion(qx, qy, qz, qw);
            List<int[]> parts = [];
            if (active.PartData?.PartList is { Count: > 0 } partList)
            {
                foreach (Theatre5BigWorldCommanderFashion part in partList.Take(32))
                    parts.Add([part.PartId, part.ColourId]);
            }

            P2PBigWorldPeerState state = new()
            {
                LevelId = levelId,
                PlayerName = player.PlayerData.Name ?? string.Empty,
                NpcId = active.Id,
                CharacterId = active.Character?.Id ?? 0,
                FashionId = active.Character?.FashionId ?? 0,
                FashionColorId = active.Character?.FashionColorId ?? 0,
                StyleType = active.Character?.StyleType ?? 0,
                IsPlayerSelf = active.IsPlayerSelf,
                Gender = active.Gender,
                Parts = parts,
                X = x,
                Y = y,
                Z = z,
                Qx = qx,
                Qy = qy,
                Qz = qz,
                Qw = qw,
                PosSyncType = posSync,
                RotSyncType = rotSync,
                MoveType = moveType,
                OnAirType = onAirType,
                IsOnMovePlatform = onPlatform,
                IsSitting = isSitting && IsValidVec3(sitPos) && IsValidVec3(sitRot),
                SitPos = isSitting && IsValidVec3(sitPos) ? CloneVec3(sitPos) : null,
                SitRot = isSitting && IsValidVec3(sitRot) ? CloneVec3(sitRot) : null,
                PoseActionId = !isSitting && IsActivePhotoPoseAction(poseActionId) ? poseActionId : 0,
            };
            return (state, BuildAvatarSignature(state));
        }
    }

    private static Theatre5WorldNpcData BuildRemoteNpcData(uint peerUid, P2PBigWorldPeerState s)
    {
        Theatre5WorldNpcPartData? partData = s.Parts is { Count: > 0 }
            ? new Theatre5WorldNpcPartData
            {
                PartList = s.Parts
                    .Where(p => p is { Length: >= 2 })
                    .Take(32)
                    .Select(p => new Theatre5BigWorldCommanderFashion { PartId = p[0], ColourId = p[1] })
                    .ToList()
            }
            : null;

        return new Theatre5WorldNpcData
        {
            Id = s.NpcId,
            Level = 1,
            Pos = 0,
            TrialId = 0,
            IsPlayerSelf = s.IsPlayerSelf,
            Gender = s.Gender,
            Character = new Theatre5DlcCharacterData
            {
                Id = s.CharacterId,
                FashionId = s.FashionId,
                FashionColorId = s.FashionColorId,
                StyleType = s.StyleType,
                // Tag synthetic peer UID here (positive int32 in [0x40000000, 0x7FFFFFFF]) so client HUD can resolve overhead names.
                CreateTime = unchecked((int)peerUid),
            },
            PartData = partData,
            AttribsData = null,
        };
    }

    private static string BuildAvatarSignature(P2PBigWorldPeerState s)
    {
        string partsKey = s.Parts is { Count: > 0 }
            ? string.Join(',', s.Parts.Where(p => p is { Length: >= 2 }).Take(32).Select(p => $"{p[0]}:{p[1]}"))
            : string.Empty;
        return $"{s.NpcId}|{s.CharacterId}|{s.FashionId}|{s.FashionColorId}|{s.StyleType}|{(s.IsPlayerSelf ? 1 : 0)}|{s.Gender}|{partsKey}";
    }

    private static HashSet<uint> SnapshotPriorityUids(Session session)
    {
        HashSet<uint> set = [];
        try
        {
            Guild? guild = GuildModule.FindMembership(session.player.PlayerData.Id);
            if (guild is not null)
            {
                foreach (long memberId in guild.MemberIds)
                {
                    if (memberId > 0 && memberId <= uint.MaxValue)
                        set.Add((uint)memberId);
                }
            }
            lock (Session.GetPlayerOperationLock(session.player.PlayerData.Id))
            {
                foreach (uint friendUid in session.player.Social.Friends.Keys)
                    set.Add(friendUid);
            }
        }
        catch
        {
            // Priority hints are best-effort; never fail hub sync on lookup errors.
        }
        return set;
    }

    private static bool IsFinitePose(P2PBigWorldPeerState s) =>
        float.IsFinite(s.X) && float.IsFinite(s.Y) && float.IsFinite(s.Z)
        && float.IsFinite(s.Qx) && float.IsFinite(s.Qy) && float.IsFinite(s.Qz) && float.IsFinite(s.Qw);

    private static bool IsValidVec3(float[]? v) =>
        v is { Length: 3 } && float.IsFinite(v[0]) && float.IsFinite(v[1]) && float.IsFinite(v[2]);

    private static float[]? CloneVec3(float[]? v) =>
        IsValidVec3(v) ? [v![0], v[1], v[2]] : null;

    private static bool IsActivePhotoPoseAction(int actionId) =>
        actionId > 0
        && BigWorldModule.PhotographPoseActions.Value.TryGetValue(actionId, out string? anim)
        && !string.Equals(anim, "Stand1", StringComparison.Ordinal);

    private static P2PBigWorldBehavior BuildSitDownBehavior(float[] sitPos, float[] sitRot) => new()
    {
        BehaviorType = BehaviorDoSitDown,
        Float3 = [[sitPos[0], sitPos[1], sitPos[2]], [sitRot[0], sitRot[1], sitRot[2]]],
    };

    private static P2PBigWorldBehavior BuildPhotoPoseBehavior(int actionId) => new()
    {
        BehaviorType = BehaviorDoBehavior2ScriptEvent,
        Ints = [actionId, PhotoPoseBehaviorMsgType, 0],
    };

    private static void SanitizePeerActivityState(P2PBigWorldPeerState state)
    {
        if (state.IsSitting && IsValidVec3(state.SitPos) && IsValidVec3(state.SitRot))
        {
            state.SitPos = CloneVec3(state.SitPos);
            state.SitRot = CloneVec3(state.SitRot);
            state.PoseActionId = 0;
        }
        else
        {
            state.IsSitting = false;
            state.SitPos = null;
            state.SitRot = null;
            if (!IsActivePhotoPoseAction(state.PoseActionId))
                state.PoseActionId = 0;
        }
    }

    internal static bool TrySanitizeBehavior(
        P2PBigWorldBehavior raw,
        out P2PBigWorldBehavior sanitized,
        out int? photoPoseActionId)
    {
        sanitized = null!;
        photoPoseActionId = null;

        switch (raw.BehaviorType)
        {
            case BehaviorDoSitDown:
                if (raw.Float3 is not { Count: >= 2 } || !IsValidVec3(raw.Float3[0]) || !IsValidVec3(raw.Float3[1]))
                    return false;
                sanitized = BuildSitDownBehavior(raw.Float3[0], raw.Float3[1]);
                return true;

            case BehaviorDoSitUp:
            case BehaviorDoRideEnd:
                sanitized = new P2PBigWorldBehavior { BehaviorType = raw.BehaviorType };
                return true;

            case BehaviorDoJump:
                if (raw.Ints is not { Count: >= 1 })
                    return false;
                sanitized = new P2PBigWorldBehavior
                {
                    BehaviorType = BehaviorDoJump,
                    Ints = [raw.Ints[0] != 0 ? 1 : 0],
                };
                return true;

            case BehaviorDoBehavior2ScriptEvent:
                // Only allow Babylonia photo poses validated against authoritative BigWorldPhotographActions.tsv.
                if (raw.Ints is not { Count: 3 } || raw.Ints[1] != PhotoPoseBehaviorMsgType)
                    return false;
                int actionId = raw.Ints[0];
                if (!BigWorldModule.PhotographPoseActions.Value.TryGetValue(actionId, out string? animName))
                    return false;
                photoPoseActionId = string.Equals(animName, "Stand1", StringComparison.Ordinal) ? 0 : actionId;
                sanitized = BuildPhotoPoseBehavior(actionId);
                return true;

            default:
                return false;
        }
    }

    private static (float Qx, float Qy, float Qz, float Qw) SanitizeQuaternion(float qx, float qy, float qz, float qw)
    {
        float lenSq = qx * qx + qy * qy + qz * qz + qw * qw;
        if (!float.IsFinite(lenSq) || lenSq <= 1e-6f)
            return (0f, 0f, 0f, 1f);
        float inv = 1f / MathF.Sqrt(lenSq);
        return (qx * inv, qy * inv, qz * inv, qw * inv);
    }
}
