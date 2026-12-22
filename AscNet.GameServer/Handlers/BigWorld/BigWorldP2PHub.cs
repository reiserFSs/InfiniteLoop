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
    private const int MaxTrackedPeersPerLevel = 256;
    private const long PublishThrottleMs = 100;
    private const long ReconcileIntervalMs = 500;
    private const long HeartbeatIntervalMs = 5_000;
    private const long PeerTimeoutMs = 15_000;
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

        List<(Session Session, int LevelId, BigWorldNpcPoseUpdate Pose)> active;
        lock (HubLock)
        {
            if (Sessions.Count == 0)
                return;
            active = Sessions.Values
                .Where(s => s.Session.State is not SessionState.Disconnected)
                .Select(s => (s.Session, s.LevelId, new BigWorldNpcPoseUpdate(
                    s.LocalX, s.LocalY, s.LocalZ,
                    s.LocalQx, s.LocalQy, s.LocalQz, s.LocalQw,
                    DefaultPosSyncType, DefaultRotSyncType, s.LastMoveType, s.LastOnAirType, false)))
                .ToList();
        }

        long nowMs = Environment.TickCount64;
        foreach (var (session, levelId, pose) in active)
        {
            (P2PBigWorldPeerState? syncState, string sig) = BuildLocalSyncState(session, levelId, pose);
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
            List<(Session Session, int LevelId, bool NeedHeartbeat, BigWorldNpcPoseUpdate Pose)> snapshot;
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
                            DefaultPosSyncType, DefaultRotSyncType, s.LastMoveType, s.LastOnAirType, false)))
                    .ToList();
            }

            List<(Session Session, int LevelId, P2PBigWorldPeerState State, string Sig)> heartbeats = [];
            Dictionary<Session, HashSet<uint>> priorityBySession = new(snapshot.Count);
            foreach (var (session, levelId, needHeartbeat, pose) in snapshot)
            {
                priorityBySession[session] = SnapshotPriorityUids(session);
                if (needHeartbeat && P2PBridge.IsEnabled)
                {
                    (P2PBigWorldPeerState? syncState, string sig) = BuildLocalSyncState(session, levelId, pose);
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
                    ReconcileSessionLocked(hubSession, priority, updatedPeerUid: null, actions);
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
            ReconcileSessionLocked(hubSession, priorityUids, updatedPeerUid: null, actions);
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

        lock (HubLock)
        {
            if (!Sessions.TryGetValue(session, out HubSessionState? hubSession) || hubSession.LevelId != levelId)
                return;

            float dx = pose.X - hubSession.LocalX;
            float dy = pose.Y - hubSession.LocalY;
            float dz = pose.Z - hubSession.LocalZ;
            bool moved = dx * dx + dy * dy + dz * dz >= 0.0001f;
            bool stateChanged = pose.MoveType != hubSession.LastMoveType || pose.OnAirType != hubSession.LastOnAirType;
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
            (P2PBigWorldPeerState? syncState, string sig) = BuildLocalSyncState(session, levelId, pose);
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
                    ReconcileSessionLocked(hubSession, priorityUids, updatedPeerUid: null, actions);
                }
            }
            RunActions(actions);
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

            peers[peerUid] = new RemotePeerEntry
            {
                PeerId = peerId,
                PeerUid = peerUid,
                State = state,
                AvatarSignature = avatarSig,
                LastSeenMs = nowMs,
            };

            foreach (HubSessionState hubSession in Sessions.Values)
            {
                if (hubSession.LevelId != state.LevelId)
                    continue;
                HashSet<uint> priority = priorityBySession.TryGetValue(hubSession.Session, out var set) ? set : [];
                ReconcileSessionLocked(hubSession, priority, updatedPeerUid: peerUid, actions);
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
                ReconcileSessionLocked(hubSession, priority, updatedPeerUid: null, actions);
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

        // Spawn newly visible peers, re-spawn on avatar change, or push live pose update.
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
                if (TryEnqueueSpawn(hubSession.Session, hubSession.LevelId, entry, actions, out SpawnedRemotePeer spawned))
                    hubSession.Spawned[uid] = spawned;
            }
            else if (updatedPeerUid == uid)
            {
                int msgId = ++existing.MsgId;
                P2PBigWorldPeerState s = entry.State;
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

        spawned = new SpawnedRemotePeer
        {
            NpcUuid = npcUuid,
            EquipUuids = equipUuids,
            AvatarSignature = entry.AvatarSignature,
            MsgId = 0,
        };

        actions.Add(() =>
        {
            if (session.State is SessionState.Disconnected)
                return;
            session.SendPush("XRpcActorReplicate", npcRep);
            foreach (byte[] eqRep in equipReps)
                session.SendPush("XRpcActorReplicate", eqRep);
        });
        return true;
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
        BigWorldNpcPoseUpdate? poseOverride)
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

    private static (float Qx, float Qy, float Qz, float Qw) SanitizeQuaternion(float qx, float qy, float qz, float qw)
    {
        float lenSq = qx * qx + qy * qy + qz * qz + qw * qw;
        if (!float.IsFinite(lenSq) || lenSq <= 1e-6f)
            return (0f, 0f, 0f, 1f);
        float inv = 1f / MathF.Sqrt(lenSq);
        return (qx * inv, qy * inv, qz * inv, qw * inv);
    }
}
