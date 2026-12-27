using System.Buffers;
using System.Collections.Concurrent;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection.Emit;
using System.Runtime.ExceptionServices;
using AscNet.Common;
using AscNet.Common.MsgPack;
using AscNet.Common.Database;
using AscNet.Common.Util;
using AscNet.GameServer.Game;
using AscNet.Logging;
using MessagePack;
using Newtonsoft.Json;
using Logger = AscNet.Logging.Logger;

namespace AscNet.GameServer
{
    public sealed class AuthenticatedContext
    {
        private Player _player;
        private Character _character;
        private Stage _stage;
        private Inventory _inventory;

        public AuthenticatedContext(
            Player player,
            Character character,
            Stage stage,
            Inventory inventory,
            string? documentVersion = null,
            string? applicationVersion = null,
            bool guildIdentityReady = false)
        {
            _player = player ?? throw new ArgumentNullException(nameof(player));
            _character = character ?? throw new ArgumentNullException(nameof(character));
            _stage = stage ?? throw new ArgumentNullException(nameof(stage));
            _inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));
            DocumentVersion = documentVersion;
            ApplicationVersion = applicationVersion;
            GuildIdentityReady = guildIdentityReady;
        }

        public Player Player
        {
            get => _player;
            set => _player = value ?? throw new ArgumentNullException(nameof(value));
        }

        public Character Character
        {
            get => _character;
            set => _character = value ?? throw new ArgumentNullException(nameof(value));
        }

        public Stage Stage
        {
            get => _stage;
            set => _stage = value ?? throw new ArgumentNullException(nameof(value));
        }

        public Inventory Inventory
        {
            get => _inventory;
            set => _inventory = value ?? throw new ArgumentNullException(nameof(value));
        }

        public string? DocumentVersion { get; set; }
        public string? ApplicationVersion { get; set; }
        public bool GuildIdentityReady { get; set; }
    }

    public abstract record SessionState
    {
        private SessionState() { }

        public sealed record Created : SessionState
        {
            public static readonly Created Instance = new();
        }

        public sealed record Handshaken(string? DocumentVersion, string? ApplicationVersion) : SessionState;

        public sealed record Authenticated(AuthenticatedContext Context) : SessionState;

        public sealed record FightAttached(Handlers.DlcFight.DlcFightSocketContext Context) : SessionState;

        public sealed record Disconnected : SessionState
        {
            public static readonly Disconnected Instance = new();
        }
    }

    public partial class Session
    {
        private SessionState _state = SessionState.Created.Instance;
        public SessionState State => Volatile.Read(ref _state);
        public bool IsAuthenticated => State is SessionState.Authenticated;
        public bool IsFightAttached => State is SessionState.FightAttached;
        internal Handlers.DlcFight.DlcFightSocketContext? FightSocketContext =>
            State is SessionState.FightAttached attached ? attached.Context : null;

        public readonly string id;
        public readonly TcpClient client;
        internal readonly SemaphoreSlim StateGate = new(1, 1);
        // Peer address captured at accept time (the socket is unusable after disconnect); settable so tests can simulate a remote peer.
        internal System.Net.IPAddress? RemoteAddress { get; set; }
        // A non-loopback peer is on someone else's server (FreeNotice.IsHosted); an unknown address counts as hosted.
        internal bool IsHosted => FreeNotice.IsHosted(RemoteAddress);
        internal bool IsAndroidClient { get; set; }

        public Player player
        {
            get => State is SessionState.Authenticated authenticated ? authenticated.Context.Player : null!;
            set
            {
                ArgumentNullException.ThrowIfNull(value);
                if (State is not SessionState.Authenticated authenticated)
                    throw new InvalidOperationException("Cannot set player on an unauthenticated session; call Authenticate instead.");
                authenticated.Context.Player = value;
            }
        }

        public Character character
        {
            get => State is SessionState.Authenticated authenticated ? authenticated.Context.Character : null!;
            set
            {
                ArgumentNullException.ThrowIfNull(value);
                if (State is not SessionState.Authenticated authenticated)
                    throw new InvalidOperationException("Cannot set character on an unauthenticated session; call Authenticate instead.");
                authenticated.Context.Character = value;
            }
        }

        public Stage stage
        {
            get => State is SessionState.Authenticated authenticated ? authenticated.Context.Stage : null!;
            set
            {
                ArgumentNullException.ThrowIfNull(value);
                if (State is not SessionState.Authenticated authenticated)
                    throw new InvalidOperationException("Cannot set stage on an unauthenticated session; call Authenticate instead.");
                authenticated.Context.Stage = value;
            }
        }

        public Inventory inventory
        {
            get => State is SessionState.Authenticated authenticated ? authenticated.Context.Inventory : null!;
            set
            {
                ArgumentNullException.ThrowIfNull(value);
                if (State is not SessionState.Authenticated authenticated)
                    throw new InvalidOperationException("Cannot set inventory on an unauthenticated session; call Authenticate instead.");
                authenticated.Context.Inventory = value;
            }
        }

        private ActiveFightContext _fightContext = ActiveFightContext.Idle.Instance;
        public ActiveFightContext FightContext => Volatile.Read(ref _fightContext);

        public Fight? fight
        {
            get => FightContext is ActiveFightContext.Active active ? active.Fight : null;
            set
            {
                if (value is not null)
                {
                    BeginFight(value);
                    return;
                }

                while (true)
                {
                    ActiveFightContext current = Volatile.Read(ref _fightContext);
                    if (current is not ActiveFightContext.Active)
                        return;
                    if (ReferenceEquals(Interlocked.CompareExchange(ref _fightContext, ActiveFightContext.Idle.Instance, current), current))
                        return;
                }
            }
        }

        public BossSinglePendingScore? PendingBossSingleScore
        {
            get => FightContext is ActiveFightContext.AwaitingBossSingleSave awaiting ? awaiting.PendingScore : null;
            set
            {
                if (value is not null)
                {
                    CompleteBossSingleFight(value);
                    return;
                }

                while (true)
                {
                    ActiveFightContext current = Volatile.Read(ref _fightContext);
                    if (current is not ActiveFightContext.AwaitingBossSingleSave)
                        return;
                    if (ReferenceEquals(Interlocked.CompareExchange(ref _fightContext, ActiveFightContext.Idle.Instance, current), current))
                        return;
                }
            }
        }

        public PendingBossInshotFight? PendingBossInshotFight
        {
            get => FightContext switch
            {
                ActiveFightContext.Active { Binding: FightBinding.BossInshot bossInshot } => bossInshot.Pending,
                ActiveFightContext.PendingBossInshot standalone => standalone.Pending,
                _ => null
            };
            set
            {
                while (true)
                {
                    ActiveFightContext current = Volatile.Read(ref _fightContext);
                    ActiveFightContext next;
                    if (value is not null)
                    {
                        next = current is ActiveFightContext.Active active
                            ? active with { Binding = new FightBinding.BossInshot(value) }
                            : new ActiveFightContext.PendingBossInshot(value);
                    }
                    else
                    {
                        next = current switch
                        {
                            ActiveFightContext.Active { Binding: FightBinding.BossInshot } active => active with { Binding = FightBinding.Standard.Instance },
                            ActiveFightContext.PendingBossInshot => ActiveFightContext.Idle.Instance,
                            _ => current
                        };
                        if (ReferenceEquals(next, current))
                            return;
                    }

                    if (ReferenceEquals(Interlocked.CompareExchange(ref _fightContext, next, current), current))
                        return;
                }
            }
        }

        public void BeginFight(Fight fight, FightBinding? binding = null)
        {
            ArgumentNullException.ThrowIfNull(fight);
            Volatile.Write(ref _fightContext, new ActiveFightContext.Active(fight, binding ?? FightBinding.Standard.Instance));
        }

        public bool TryTakeFightForSettle(uint fightId, out Fight fight, out FightBinding binding)
        {
            while (true)
            {
                ActiveFightContext current = Volatile.Read(ref _fightContext);
                if (current is not ActiveFightContext.Active active || active.Fight.FightId != fightId)
                {
                    fight = null!;
                    binding = FightBinding.Standard.Instance;
                    return false;
                }

                if (ReferenceEquals(Interlocked.CompareExchange(ref _fightContext, ActiveFightContext.Idle.Instance, current), current))
                {
                    fight = active.Fight;
                    binding = active.Binding;
                    return true;
                }
            }
        }

        public Fight? TryTakeFightForSettle(uint fightId) =>
            TryTakeFightForSettle(fightId, out Fight fight, out _) ? fight : null;

        public void CompleteBossSingleFight(BossSinglePendingScore pendingScore)
        {
            ArgumentNullException.ThrowIfNull(pendingScore);
            Volatile.Write(ref _fightContext, new ActiveFightContext.AwaitingBossSingleSave(pendingScore));
        }

        public void ClearActiveFight() =>
            Volatile.Write(ref _fightContext, ActiveFightContext.Idle.Instance);

        public int? OpenedGuideGroupId;

        // Regional build identity from HandshakeRequest; null until the client handshakes.
        public string? ClientDocumentVersion
        {
            get => State switch
            {
                SessionState.Handshaken handshaken => handshaken.DocumentVersion,
                SessionState.Authenticated authenticated => authenticated.Context.DocumentVersion,
                _ => null
            };
            set
            {
                while (true)
                {
                    SessionState current = Volatile.Read(ref _state);
                    switch (current)
                    {
                        case SessionState.Created:
                            if (ReferenceEquals(Interlocked.CompareExchange(ref _state, new SessionState.Handshaken(value, null), current), current))
                                return;
                            break;
                        case SessionState.Handshaken handshaken:
                            if (ReferenceEquals(Interlocked.CompareExchange(ref _state, handshaken with { DocumentVersion = value }, current), current))
                                return;
                            break;
                        case SessionState.Authenticated authenticated:
                            authenticated.Context.DocumentVersion = value;
                            return;
                        default:
                            return;
                    }
                }
            }
        }

        public string? ClientApplicationVersion
        {
            get => State switch
            {
                SessionState.Handshaken handshaken => handshaken.ApplicationVersion,
                SessionState.Authenticated authenticated => authenticated.Context.ApplicationVersion,
                _ => null
            };
            set
            {
                while (true)
                {
                    SessionState current = Volatile.Read(ref _state);
                    switch (current)
                    {
                        case SessionState.Created:
                            if (ReferenceEquals(Interlocked.CompareExchange(ref _state, new SessionState.Handshaken(null, value), current), current))
                                return;
                            break;
                        case SessionState.Handshaken handshaken:
                            if (ReferenceEquals(Interlocked.CompareExchange(ref _state, handshaken with { ApplicationVersion = value }, current), current))
                                return;
                            break;
                        case SessionState.Authenticated authenticated:
                            authenticated.Context.ApplicationVersion = value;
                            return;
                        default:
                            return;
                    }
                }
            }
        }

        public HashSet<int> PendingBossSingleRolloverStageIds { get; } = [];
        public int? PendingEnterWorldChatRequestId;
        public int? PendingGetWorldChannelInfoRequestId;

        public void MarkHandshaken(string? documentVersion, string? applicationVersion)
        {
            while (true)
            {
                SessionState current = Volatile.Read(ref _state);
                if (current is SessionState.Disconnected)
                    return;
                if (current is SessionState.Authenticated authenticated)
                {
                    authenticated.Context.DocumentVersion = documentVersion;
                    authenticated.Context.ApplicationVersion = applicationVersion;
                    return;
                }
                SessionState next = new SessionState.Handshaken(documentVersion, applicationVersion);
                if (ReferenceEquals(Interlocked.CompareExchange(ref _state, next, current), current))
                    return;
            }
        }

        public AuthenticatedContext Authenticate(
            Player player,
            Character character,
            Stage stage,
            Inventory inventory,
            bool guildIdentityReady = false)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(character);
            ArgumentNullException.ThrowIfNull(stage);
            ArgumentNullException.ThrowIfNull(inventory);

            while (true)
            {
                SessionState current = Volatile.Read(ref _state);
                if (current is SessionState.Disconnected)
                    throw new InvalidOperationException("Cannot authenticate a disconnected session.");

                (string? documentVersion, string? applicationVersion) = current switch
                {
                    SessionState.Handshaken handshaken => (handshaken.DocumentVersion, handshaken.ApplicationVersion),
                    SessionState.Authenticated authenticated => (authenticated.Context.DocumentVersion, authenticated.Context.ApplicationVersion),
                    _ => (null, null)
                };

                AuthenticatedContext context = new(player, character, stage, inventory, documentVersion, applicationVersion, guildIdentityReady);
                SessionState.Authenticated next = new(context);
                if (ReferenceEquals(Interlocked.CompareExchange(ref _state, next, current), current))
                    return context;
            }
        }

        internal bool AttachFightSocket(Handlers.DlcFight.DlcFightSocketContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            while (true)
            {
                SessionState current = Volatile.Read(ref _state);
                if (current is SessionState.Authenticated or SessionState.FightAttached or SessionState.Disconnected)
                    return false;
                SessionState.FightAttached next = new(context);
                if (ReferenceEquals(Interlocked.CompareExchange(ref _state, next, current), current))
                    return true;
            }
        }

        public bool TryDisconnect(out SessionState previousState)
        {
            while (true)
            {
                SessionState current = Volatile.Read(ref _state);
                if (current is SessionState.Disconnected)
                {
                    previousState = current;
                    return false;
                }
                if (ReferenceEquals(Interlocked.CompareExchange(ref _state, SessionState.Disconnected.Instance, current), current))
                {
                    previousState = current;
                    return true;
                }
            }
        }

        public bool TryDisconnect() => TryDisconnect(out _);

        internal void AbortAfterUnresolvedWrite()
        {
            RollbackUnconfirmedClientPacketNo();
            if (TryDisconnect(out SessionState previousState))
            {
                if (previousState is SessionState.Authenticated { Context: var auth })
                {
                    long playerId = auth.Player.PlayerData.Id;
                    GuildDormRoomService.Revoke(playerId);
                    Handlers.BigWorld.BigWorldP2PHub.OnLeaveHub(this, sendDespawns: false);
                    Handlers.ChatModule.ClearChannelSelection(playerId);
                    Handlers.DlcRoomModule.OnSessionDisconnect(playerId);
                    Handlers.RaceModule.ClearLiveSession(playerId);
                    Handlers.ActivityChatModule.ClearSessionSubscriptions(playerId);
                }
                else if (previousState is SessionState.FightAttached { Context: var fightCtx })
                {
                    Handlers.DlcFight.DlcFightManager.OnFightSocketDisconnect(this, fightCtx);
                }
                Server.Instance.Sessions.TryRemove(KeyValuePair.Create(id, this));
                ReleaseConnectionSlotIfHeld();
                DiscardDeferredPushes();
                writer.Close();
            }
        }
        // BigWorld: set by DlcWorldSaveData in online engine mode, drained by LoadCompleteRequest.
        public bool PendingBigWorldLoadCompleteXRpc;
        public bool PendingBigWorldStartFightNotify;
        // BigWorld world the session is inside (0 = not in BigWorld) and when its fight snapshot was built.
        public int BigWorldWorldId;
        public DateTime BigWorldFightStartedAt;
        public readonly Dictionary<(uint EquipId, int Slot), ResonanceInfo> PendingEquipResonances = new();
        public readonly Dictionary<uint, (uint FashionId, int WeaponFashionId)> RandomFashionRolls = new();
        internal Dictionary<int, (int Value, int State)>? TaskSnapshotProgress;
        internal Dictionary<uint, TaskSyncState>? LastSentTasks;
        private HashSet<int>? cachedClaimedTaskIds;
        private List<int>? cachedClaimedTaskIdsSource;
        private int cachedClaimedTaskIdsCount = -1;
        private int cachedClaimedTaskIdsFirst;
        private int cachedClaimedTaskIdsLast;

        internal HashSet<int> GetClaimedTaskIds()
        {
            List<int> source = player.MissionProgress.ClaimedTaskIds;
            int count = source.Count;
            if (cachedClaimedTaskIds is not null
                && ReferenceEquals(cachedClaimedTaskIdsSource, source))
            {
                if (count == cachedClaimedTaskIdsCount
                    && (count == 0 || (source[0] == cachedClaimedTaskIdsFirst && source[count - 1] == cachedClaimedTaskIdsLast)))
                {
                    return cachedClaimedTaskIds;
                }

                // Append-only fast path: incrementally add newly claimed ids without clearing or reallocating.
                if (count > cachedClaimedTaskIdsCount
                    && cachedClaimedTaskIdsCount > 0
                    && source[0] == cachedClaimedTaskIdsFirst
                    && source[cachedClaimedTaskIdsCount - 1] == cachedClaimedTaskIdsLast)
                {
                    for (int i = cachedClaimedTaskIdsCount; i < count; i++)
                        cachedClaimedTaskIds.Add(source[i]);
                    cachedClaimedTaskIdsCount = count;
                    cachedClaimedTaskIdsLast = source[count - 1];
                    return cachedClaimedTaskIds;
                }
            }

            cachedClaimedTaskIds ??= new HashSet<int>(count);
            cachedClaimedTaskIds.Clear();
            for (int i = 0; i < count; i++)
                cachedClaimedTaskIds.Add(source[i]);
            cachedClaimedTaskIdsSource = source;
            cachedClaimedTaskIdsCount = count;
            if (count > 0)
            {
                cachedClaimedTaskIdsFirst = source[0];
                cachedClaimedTaskIdsLast = source[count - 1];
            }
            return cachedClaimedTaskIds;
        }

        internal bool SnapshotSyncReady;
        internal int SnapshotSyncOwnedCharCount;
        internal int SnapshotSyncOwnedPartnerCount;
        internal int SnapshotSyncClaimedCount;
        internal ulong SnapshotSyncCharHash;
        internal ulong SnapshotSyncPartnerHash;
        internal bool SnapshotFingerprintValid;
        internal ulong SnapshotFingerprint1;
        internal ulong SnapshotFingerprint2;
        internal long SnapshotFingerprintNowUnix;
        internal bool ArchiveCgFingerprintValid;
        internal ulong ArchiveCgFingerprint1;
        internal ulong ArchiveCgFingerprint2;
        internal long ArchiveCgFingerprintNowUnix;
        internal int BigWorldStagePassVersion;

        internal void MarkSnapshotTaskSyncInitialized(int charCount, ulong charHash, int partnerCount, ulong partnerHash, int claimedCount)
        {
            SnapshotSyncReady = true;
            SnapshotSyncOwnedCharCount = charCount;
            SnapshotSyncCharHash = charHash;
            SnapshotSyncOwnedPartnerCount = partnerCount;
            SnapshotSyncPartnerHash = partnerHash;
            SnapshotSyncClaimedCount = claimedCount;
            SnapshotFingerprintValid = false;
        }

        internal void RecordSnapshotFingerprint(ulong fp1, ulong fp2, long nowUnix)
        {
            SnapshotFingerprint1 = fp1;
            SnapshotFingerprint2 = fp2;
            SnapshotFingerprintNowUnix = nowUnix;
            SnapshotFingerprintValid = true;
        }

        internal void InvalidateClaimedTaskIdsCache()
        {
            cachedClaimedTaskIdsCount = -1;
            cachedClaimedTaskIdsSource = null;
        }

        private HashSet<int>? cachedFinishedStoryTaskIds;
        private List<int>? cachedFinishedStoryTaskIdsSource;
        private int cachedFinishedStoryTaskIdsCount = -1;
        private int cachedFinishedStoryTaskIdsFirst;
        private int cachedFinishedStoryTaskIdsLast;

        internal HashSet<int>? GetFinishedStoryTaskIds()
        {
            List<int> source = stage.FinishedTasks;
            int count = source.Count;
            if (count == 0)
                return null;
            if (cachedFinishedStoryTaskIds is not null
                && ReferenceEquals(cachedFinishedStoryTaskIdsSource, source))
            {
                if (count == cachedFinishedStoryTaskIdsCount
                    && source[0] == cachedFinishedStoryTaskIdsFirst
                    && source[count - 1] == cachedFinishedStoryTaskIdsLast)
                {
                    return cachedFinishedStoryTaskIds;
                }
                if (count > cachedFinishedStoryTaskIdsCount
                    && cachedFinishedStoryTaskIdsCount > 0
                    && source[0] == cachedFinishedStoryTaskIdsFirst
                    && source[cachedFinishedStoryTaskIdsCount - 1] == cachedFinishedStoryTaskIdsLast)
                {
                    for (int i = cachedFinishedStoryTaskIdsCount; i < count; i++)
                        cachedFinishedStoryTaskIds.Add(source[i]);
                    cachedFinishedStoryTaskIdsCount = count;
                    cachedFinishedStoryTaskIdsLast = source[count - 1];
                    return cachedFinishedStoryTaskIds;
                }
            }

            cachedFinishedStoryTaskIds ??= new HashSet<int>(count);
            cachedFinishedStoryTaskIds.Clear();
            for (int i = 0; i < count; i++)
                cachedFinishedStoryTaskIds.Add(source[i]);
            cachedFinishedStoryTaskIdsSource = source;
            cachedFinishedStoryTaskIdsCount = count;
            cachedFinishedStoryTaskIdsFirst = source[0];
            cachedFinishedStoryTaskIdsLast = source[count - 1];
            return cachedFinishedStoryTaskIds;
        }

        internal readonly struct TaskSyncState : IEquatable<TaskSyncState>
        {
            public readonly int State;
            public readonly uint ScheduleId;
            public readonly int ScheduleValue;
            public readonly int ActivityId;
            public readonly int ActivateTime;
            public readonly (uint Id, int Value)[]? ExtraSchedules;

            public TaskSyncState(int state, uint scheduleId, int scheduleValue, int activityId = 0, int activateTime = 0)
            {
                State = state;
                ScheduleId = scheduleId;
                ScheduleValue = scheduleValue;
                ActivityId = activityId;
                ActivateTime = activateTime;
                ExtraSchedules = null;
            }

            public static TaskSyncState FromLoginTask(NotifyTaskData.NotifyTaskDataTaskData.NotifyTaskDataTaskDataTask task)
            {
                if (task.Schedule.Count == 1)
                {
                    var s = task.Schedule[0];
                    return new TaskSyncState(task.State, s.Id, s.Value, task.ActivityId, task.ActivateTime);
                }
                var extra = new (uint Id, int Value)[task.Schedule.Count];
                for (int i = 0; i < extra.Length; i++)
                    extra[i] = (task.Schedule[i].Id, task.Schedule[i].Value);
                return new TaskSyncState(task.State, task.ActivityId, task.ActivateTime, extra);
            }

            public static TaskSyncState FromSyncTask(NotifyTask.NotifyTaskTasks.NotifyTaskTasksTask task)
            {
                if (task.Schedule.Count == 1)
                {
                    var s = task.Schedule[0];
                    return new TaskSyncState(task.State, s.Id, s.Value, task.ActivityId, task.ActivateTime);
                }
                var extra = new (uint Id, int Value)[task.Schedule.Count];
                for (int i = 0; i < extra.Length; i++)
                    extra[i] = (task.Schedule[i].Id, task.Schedule[i].Value);
                return new TaskSyncState(task.State, task.ActivityId, task.ActivateTime, extra);
            }

            private TaskSyncState(int state, int activityId, int activateTime, (uint Id, int Value)[] extraSchedules)
            {
                State = state;
                ScheduleId = 0;
                ScheduleValue = 0;
                ActivityId = activityId;
                ActivateTime = activateTime;
                ExtraSchedules = extraSchedules;
            }

            public bool Equals(TaskSyncState other)
            {
                if (State != other.State || ActivityId != other.ActivityId || ActivateTime != other.ActivateTime)
                    return false;
                if (ExtraSchedules is null && other.ExtraSchedules is null)
                    return ScheduleId == other.ScheduleId && ScheduleValue == other.ScheduleValue;
                if (ExtraSchedules is null || other.ExtraSchedules is null || ExtraSchedules.Length != other.ExtraSchedules.Length)
                    return false;
                for (int i = 0; i < ExtraSchedules.Length; i++)
                    if (ExtraSchedules[i] != other.ExtraSchedules[i])
                        return false;
                return true;
            }

            public override bool Equals(object? obj) => obj is TaskSyncState other && Equals(other);

            public override int GetHashCode() => HashCode.Combine(State, ScheduleId, ScheduleValue, ActivityId, ActivateTime);
        }
        // Highest client Packet.No whose response was written on a live, non-superseded session, surviving the session.
        // The client's ReCall(ReconnectResponse.RequestNo) drops every cached request numbered <= that value and resends the rest,
        // so advancing on receive instead of response delivery drops in-flight RPCs whose response was lost on a broken socket.
        private readonly record struct ActiveClientRequest(long PlayerId, int RequestId, int PacketNo);
        private static readonly ConcurrentDictionary<long, int> ClientPacketNos = new();
        internal static void ResetClientPacketNo(long playerId) => ClientPacketNos.TryRemove(playerId, out _);
        internal static int LastClientPacketNo(long playerId, int unknown) => ClientPacketNos.GetValueOrDefault(playerId, unknown);
        private static void RecordDeliveredClientPacketNo(long playerId, int packetNo)
        {
            if (packetNo > 0)
                ClientPacketNos.AddOrUpdate(playerId, packetNo, (_, old) => Math.Max(old, packetNo));
        }
        private ActiveClientRequest? activeClientRequest;
        private int? activeDispatchRequestId;
        private bool activeDispatchResponseSent;
        private volatile bool supersededByReconnect;
        private volatile bool cleanReconnectState;
        private int confirmedClientPacketNo;
        private int lastWrittenClientPacketNo;
        private long lastWrittenClientPlayerId;

        internal void MarkCleanReconnectState() => cleanReconnectState = true;

        internal void MarkSupersededByReconnect()
        {
            long playerId;
            int written;
            int confirmed;
            lock (outboundLock)
            {
                supersededByReconnect = true;
                playerId = lastWrittenClientPlayerId;
                written = lastWrittenClientPacketNo;
                confirmed = confirmedClientPacketNo;
            }
            if (playerId != 0 && written > confirmed)
                ClientPacketNos.TryUpdate(playerId, confirmed, written);
        }

        private void ConfirmWrittenClientPacketNo()
        {
            lock (outboundLock)
            {
                if (lastWrittenClientPacketNo > confirmedClientPacketNo)
                    confirmedClientPacketNo = lastWrittenClientPacketNo;
            }
        }

        // If a response was written into a half-closed TCP send buffer right before Broken pipe or reconnect takeover
        // (with no subsequent inbound client traffic proving the socket was still alive), roll ClientPacketNos back so
        // CS.XNetwork.ReCall resends the RPC if the client missed it (a no-op if the client already received it).
        private void RollbackUnconfirmedClientPacketNo()
        {
            long playerId;
            int written;
            int confirmed;
            lock (outboundLock)
            {
                playerId = lastWrittenClientPlayerId;
                written = lastWrittenClientPacketNo;
                confirmed = confirmedClientPacketNo;
            }
            if (playerId == 0 || written <= confirmed)
                return;

            // Keep the entry at confirmed (including 0) instead of removing it so LastClientPacketNo does not
            // fall back to LastMsgSeqNo (the server push sequence) on the very first post-login request.
            ClientPacketNos.TryUpdate(playerId, confirmed, written);
        }
        internal bool GuildIdentityReady
        {
            get => State is SessionState.Authenticated authenticated && authenticated.Context.GuildIdentityReady;
            set
            {
                if (State is SessionState.Authenticated authenticated)
                    authenticated.Context.GuildIdentityReady = value;
            }
        }
        private enum FrameTransportMode
        {
            Undecided = 0,
            Encrypted = 1,
            PlaintextFight = 2
        }

        private int frameTransportMode = (int)FrameTransportMode.Undecided;
        internal bool IsPlaintextFightTransport =>
            Volatile.Read(ref frameTransportMode) == (int)FrameTransportMode.PlaintextFight;

        private bool archiveReconcilePendingRetry;
        private bool maintainerActionUnlockPendingRetry;
        public readonly Logger log;
        private int startState;
        private int packetNo = 0;
        private int connectionSlotHeld;
        private const int DefaultIdleTimeoutMs = 120_000;
        private const int PreLoginIdleTimeoutMs = 10_000;
        private const int DefaultSendTimeoutMs = 15_000;
        private const double DefaultMaxPacketsPerSec = 150.0;
        private const double DefaultPacketBurst = 400.0;
        private double rateLimitTokens;
        private long rateLimitLastRefillTimestamp;
        private bool rateLimitInitialized;
        private const int InitialReceiveBufferLength = 1 << 16;
        private const int PreLoginMaxReceivePacketLength = 16 * 1024;
        private const int PreLoginAbsoluteDeadlineMs = 15_000;
        private const int MaxReceivePacketLength = PacketCodec.MaxFrameLength;
        private static readonly object BigWorldPacketDumpLock = new();
        private readonly object outboundLock = new();
        private readonly PacketWriter writer;
        private List<Packet>? deferredPushes;
        private const int PlayerOperationLockStripeCount = 1024;
        private static readonly object[] PlayerOperationLockStripes = Enumerable.Range(0, PlayerOperationLockStripeCount).Select(_ => new object()).ToArray();
        public Task Completion { get; private set; } = Task.CompletedTask;
        private static long BigWorldPacketDumpOrdinal;
        private static readonly string BigWorldPacketDumpRootDirectory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".runtime"));
        private static readonly string DefaultBigWorldPacketDumpDirectory = Path.Combine(BigWorldPacketDumpRootDirectory, "bigworld-packet-dumps");


        public Session(string id, TcpClient tcpClient, IPAddress? remoteAddress = null)
        {
            this.id = id;
            client = tcpClient;
            RemoteAddress = remoteAddress;
            try
            {
                RemoteAddress ??= (tcpClient.Client.RemoteEndPoint as IPEndPoint)?.Address;
                client.ReceiveTimeout = GetConfiguredIdleTimeoutMs() ?? DefaultIdleTimeoutMs;
                client.SendTimeout = DefaultSendTimeoutMs;
            }
            catch (SocketException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            // TODO: add session based configuration? maybe from database?
            log = new(typeof(Session), id, LogLevel.DEBUG, LogLevel.DEBUG);
            log.LogLevelColor[LogLevel.INFO] = ConsoleColor.Cyan;
            writer = new PacketWriter(client, exception =>
            {
                if (exception is not null)
                {
                    log.Warn("Outbound packet delivery failed; disconnecting peer.", exception);
                    RollbackUnconfirmedClientPacketNo();
                    DisconnectProtocol(persistState: !cleanReconnectState);
                    return;
                }
                DisconnectProtocol();
            });
        }

        internal void MarkConnectionSlotAcquired() => Volatile.Write(ref connectionSlotHeld, 1);

        internal void ReleaseConnectionSlotIfHeld()
        {
            if (Interlocked.Exchange(ref connectionSlotHeld, 0) == 1)
                Server.Instance.ReleaseConnectionSlot(RemoteAddress);
        }

        internal Task CompleteOutboundAsync() => writer.CompleteAsync();

        internal void ForceCloseTransport() => writer.Close();

        private static bool IsTruthyEnv(string name)
        {
            string? value = Environment.GetEnvironmentVariable(name);
            return string.Equals(value, "1", StringComparison.Ordinal)
                || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase);
        }

        private static int? GetConfiguredIdleTimeoutMs()
        {
            string? raw = Environment.GetEnvironmentVariable("ASCNET_TCP_IDLE_TIMEOUT_MS");
            return int.TryParse(raw, out int value) && value > 0 ? value : null;
        }

        private TimeSpan GetReadIdleTimeout()
        {
            if (GetConfiguredIdleTimeoutMs() is int configuredMs)
                return TimeSpan.FromMilliseconds(configuredMs);

            return TimeSpan.FromMilliseconds(IsAuthenticated || IsFightAttached ? DefaultIdleTimeoutMs : PreLoginIdleTimeoutMs);
        }

        private static double GetMaxPacketsPerSec()
        {
            string? raw = Environment.GetEnvironmentVariable("ASCNET_MAX_PACKETS_PER_SEC");
            return double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double value)
                && double.IsFinite(value)
                && value > 0
                ? value
                : DefaultMaxPacketsPerSec;
        }

        private bool TryConsumePacketToken()
        {
            IPAddress? remote = RemoteAddress;
            if (remote is not null)
            {
                IPAddress normalized = remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote;
                if (IPAddress.IsLoopback(normalized) && !IsTruthyEnv("ASCNET_RATE_LIMIT_LOOPBACK"))
                    return true;
            }

            double refillPerSec = GetMaxPacketsPerSec();
            double burst = refillPerSec == DefaultMaxPacketsPerSec
                ? DefaultPacketBurst
                : Math.Max(1.0, Math.Ceiling(refillPerSec * (DefaultPacketBurst / DefaultMaxPacketsPerSec)));

            long now = Stopwatch.GetTimestamp();
            if (!rateLimitInitialized)
            {
                rateLimitTokens = burst;
                rateLimitLastRefillTimestamp = now;
                rateLimitInitialized = true;
            }
            else
            {
                double elapsedSeconds = (double)(now - rateLimitLastRefillTimestamp) / Stopwatch.Frequency;
                if (elapsedSeconds > 0)
                {
                    rateLimitTokens = Math.Min(burst, rateLimitTokens + elapsedSeconds * refillPerSec);
                    rateLimitLastRefillTimestamp = now;
                }
            }

            if (rateLimitTokens < 1.0)
                return false;

            rateLimitTokens -= 1.0;
            return true;
        }

        public void Start()
        {
            if (Interlocked.Exchange(ref startState, 1) != 0)
                throw new InvalidOperationException("Session has already been started.");

            Completion = ClientLoop();
        }

        internal static object GetPlayerOperationLock(long playerId) =>
            PlayerOperationLockStripes[(int)((ulong)playerId % PlayerOperationLockStripeCount)];

        public bool TryExecuteLocked(Action action)
        {
            lock (Handlers.GuildModule.MembershipLock)
            {
                if (State is not SessionState.Authenticated { Context: var auth })
                    return false;

                lock (GetPlayerOperationLock(auth.Player.PlayerData.Id))
                {
                    if (State is SessionState.Disconnected)
                        return false;

                    action();
                    return true;
                }
            }
        }

        private static bool IsFightPreJoinRequest(string? requestName) =>
            requestName is "JoinWorldRequest" or "CancelJoinWorldRequest";

        private static bool IsAllowedBeforeLogin(string? requestName) =>
            requestName is "HandshakeRequest"
                or "LoginRequest"
                or "ReconnectRequest"
                or "Ping"
                or "EnterWorldChatRequest"
                or "GetWorldChannelInfoRequest"
                or "JoinWorldRequest"
                or "CancelJoinWorldRequest";

        // CS.XFightNetwork uses unencrypted, uncompressed MessagePack on the fight socket (unlike XMessagePacketHandler's
        // HaruCrypt + LZ4 main socket). Peek without mutating buffer so encrypted main-socket traffic falls through intact.
        private static bool TryDecodePlaintextFightPreJoin(byte[] buffer, int offset, int length, out Packet? packet)
        {
            packet = null;
            if (length < 1 || buffer[offset] != 0x93)
                return false;

            try
            {
                ReadOnlyMemory<byte> slice = new(buffer, offset, length);
                MessagePackReader reader = new(slice);
                if (reader.ReadArrayHeader() != 3)
                    return false;
                if (reader.NextMessagePackType != MessagePackType.Integer)
                    return false;
                _ = reader.ReadInt32();
                if (reader.NextMessagePackType != MessagePackType.Integer
                    || reader.ReadInt32() != (int)Packet.ContentType.Request)
                    return false;
                if (reader.NextMessagePackType != MessagePackType.Binary)
                    return false;
                reader.Skip();
                if ((int)reader.Consumed != length)
                    return false;

                Packet? candidate = MessagePackSerializer.Deserialize<Packet>(slice, Packet.PreLoginPlaintextInboundOptions);
                if (candidate is null || candidate.Type != Packet.ContentType.Request || candidate.Content is not { Length: > 0 })
                    return false;

                Packet.Request? request = MessagePackSerializer.Deserialize<Packet.Request>(candidate.Content, Packet.PreLoginPlaintextInboundOptions);
                if (request is null || !IsFightPreJoinRequest(request.Name))
                    return false;

                packet = candidate;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsGuildDomainRequest(string? requestName) =>
            requestName is not null
            && (requestName.StartsWith("Guild", StringComparison.Ordinal)
                || requestName.StartsWith("XGuild", StringComparison.Ordinal));

        private static bool IsTheatre6DomainRequest(string? requestName) =>
            requestName is not null
            && (requestName.StartsWith("Theatre6", StringComparison.Ordinal)
                || requestName.StartsWith("Dlc", StringComparison.Ordinal));

        // Requests that can acquire GuildModule.MembershipLock inside their handler must take it before
        // PlayerOperationLock to preserve the global lock order (MembershipLock -> PlayerOperationLock).
        private bool RequiresGuildMembershipLock(Packet.Request request)
        {
            string? requestName = request.Name;
            if (string.IsNullOrEmpty(requestName))
                return false;

            if (IsGuildDomainRequest(requestName))
                return true;

            switch (requestName)
            {
                case "LoginRequest":
                case "ReconnectRequest":
                case "ReportGuildRequest":
                case "ApplyFriendRequest":
                case "OperationApplyFriendRequest":
                case "DeleteFriendRequest":
                case "FriendRemarkRequest":
                case "BlockPlayerRequest":
                case "RemoveBlacklistRequest":
                case "GetSpecifyPlayerInfoRequest":
                case "GetRecommendPlayerListRequest":
                case "SaveEmojiPackageIdRequest":
                case "GetGiftsRequest":
                case "GetAllGiftsRequest":
                case "ReportRequest":
                case "OfflineMessageRequest":
                case "SendChatRequest":
                case "DlcRoomAnnounceRecruitActRequest":
                // ShopModule.BuyGuildGoods acquires MembershipLock via GuildModule.Handle for guild shops.
                case "BuyRequest":
                    return true;

                case "FinishTaskRequest":
                    if (player is null)
                        return false;
                    try
                    {
                        Handlers.FinishTaskRequest req = request.Deserialize<Handlers.FinishTaskRequest>();
                        return Handlers.GuildWarModule.IsRewardTask(req.TaskId);
                    }
                    catch
                    {
                        return true;
                    }

                case "FinishMultiTaskRequest":
                    if (player is null)
                        return false;
                    try
                    {
                        Handlers.FinishMultiTaskRequest req = request.Deserialize<Handlers.FinishMultiTaskRequest>();
                        return req.TaskIds is not null
                            && req.TaskIds.Any(Handlers.GuildWarModule.IsRewardTask);
                    }
                    catch
                    {
                        return true;
                    }

                case "PreFightRequest":
                    if (player is null)
                        return false;
                    try
                    {
                        PreFightRequest req = request.Deserialize<PreFightRequest>();
                        return req.PreFightData is not null
                            && (req.PreFightData.GuildWarUid != 0
                                || Handlers.GuildBossModule.IsCombatStage(req.PreFightData.StageId)
                                || Handlers.GuildWarModule.IsCombatStage(req.PreFightData.StageId));
                    }
                    catch
                    {
                        return true;
                    }

                case "FightSettleRequest":
                    if (player is null)
                        return false;
                    if (player.GuildState.Boss.Attempt is not null)
                        return true;
                    try
                    {
                        Handlers.FightSettleRequest req = request.Deserialize<Handlers.FightSettleRequest>();
                        return req.Result is null
                            || Handlers.GuildBossModule.IsCombatStage(req.Result.StageId)
                            || Handlers.GuildWarModule.IsCombatStage(req.Result.StageId);
                    }
                    catch
                    {
                        // Malformed failed-fight telemetry uses FightModule's fallback parser which can still settle guild fights.
                        return true;
                    }

                default:
                    return false;
            }
        }

        private static bool IsRemoteCapableProfileQuery(string? name) => name is
            "QueryPlayerDetailRequest"
            or "QueryPlayerCharacterListRequest"
            or "QueryPlayerFashionRequest"
            or "QueryPlayerWeaponFashionRequest"
            or "QueryPlayerTitleRequest"
            or "QueryCharacterInfoRequest";

        private static bool IsReadOnlyRequest(string? requestName) =>
            requestName is "HeartbeatRequest"
                or "Ping"
                or "ClientVersionRequest"
                or "GetWorldChannelInfoRequest"
                or "EnterWorldChatRequest"
                or "OfflineMessageRequest"
                or "GetShopInfoRequest"
                or "GetShopListRequest"
                or "GetSpecifyPlayerInfoRequest"
                or "GetRecommendPlayerListRequest"
                or "GetEmojiPackageIdRequest"
                or "GuildListRecommendRequest"
                or "GuildFindRequest"
                or "GuildListDetailRequest"
                or "GuildMemberDetailRequest"
                or "GuildListChatRequest"
                or "GuildListNewsRequest"
                or "GuildListRankRequest"
                or "GuildRecruitRecommendRequest"
                or "GuildListApplyRequest"
                or "GuildListRecruitRequest"
                or "GuildListScriptRequest"
                or "GuildListTalentRequest"
                or "GuildListWishRequest"
                or "GuildDormRoomChannelDataRequest"
                or "GuildWarCanMoveRequest"
                or "GuildWarAssistCharacterListRequest"
                or "GuildWarOpenRankRequest"
                or "Theatre6PvpGetBattleRecordsRequest";

        private static bool ShouldSkipArchiveReconcile(string? requestName) =>
            IsReadOnlyRequest(requestName) || requestName == "FightHeartbeatRequest";

        private void InvokeRequestHandler(
            RequestPacketHandlerDelegate requestPacketHandler,
            Packet.Request request)
        {
            if (RequiresGuildMembershipLock(request))
            {
                lock (Handlers.GuildModule.MembershipLock)
                    InvokeRequestHandlerCore(requestPacketHandler, request, holdingMembershipLock: true);
                return;
            }

            InvokeRequestHandlerCore(requestPacketHandler, request, holdingMembershipLock: false);
        }

        private void InvokeRequestHandlerCore(
            RequestPacketHandlerDelegate requestPacketHandler,
            Packet.Request request,
            bool holdingMembershipLock)
        {
            using IDisposable metrics = MongoCommandMetrics.Begin(request.Name);
            SessionState currentState = State;
            if (currentState is SessionState.Disconnected)
                return;
            if (currentState is SessionState.FightAttached { Context: var fightCtx })
            {
                Handlers.DlcFight.DlcFightManager.HandleFightSocketRequest(this, fightCtx, request);
                return;
            }
            if (currentState is not SessionState.Authenticated { Context: var auth })
            {
                if (!IsAllowedBeforeLogin(request.Name)
                    || (IsPlaintextFightTransport && !IsFightPreJoinRequest(request.Name)))
                {
                    log.Warn($"Rejected pre-login request: name={request.Name ?? string.Empty}, id={request.Id}");
                    if (request.Name is { Length: > 0 and <= 128 } rejectedName
                        && rejectedName.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
                    {
                        string responseName = rejectedName.EndsWith("Request", StringComparison.Ordinal)
                            ? rejectedName[..^7] + "Response"
                            : rejectedName + "Response";
                        SendResponse(responseName, MessagePackSerializer.Serialize(new Dictionary<string, int> { ["Code"] = 1 }), request.Id);
                    }
                    return;
                }

                requestPacketHandler.Invoke(this, request);
                if (State is SessionState.Authenticated { Context: var postAuth })
                {
                    if (request.Name == "ReconnectRequest")
                    {
                        Handlers.GuildModule.RecoverParticipant(this, postAuth.Player.PlayerData.Id);
                        Handlers.Theatre6PvpModule.RecoverPendingDefense(this);
                    }
                    lock (GetPlayerOperationLock(postAuth.Player.PlayerData.Id))
                    {
                        Handlers.TaskModule.SendSnapshotTaskSync(this);
                        ReconcileArchiveAfterRequest();
                    }
                }
                return;
            }

            Player currentPlayer = auth.Player;
            // Reject foreign progress before participant recovery or reset can change the pending owner's epoch.
            if (request.Name is not ("LoginRequest" or "HandshakeRequest")
                && ((currentPlayer.Theatre5.PendingMutation is { } pending
                        && pending.ResponseName is not (nameof(Handlers.FinishTaskResponse) or nameof(Handlers.FinishMultiTaskResponse))
                        && !Handlers.Theatre5Module.CanDispatchPendingRequest(this, request))
                    || (currentPlayer.Theatre4.PendingMutation is { } tundraPending
                        && tundraPending.ResponseName is not (nameof(Handlers.FinishTaskResponse) or nameof(Handlers.FinishMultiTaskResponse))
                        && !Handlers.Theatre4Module.CanDispatchPendingRequest(this, request))
                    || (currentPlayer.Theatre6.PendingMutation is not null
                        && !Handlers.Theatre6Module.CanDispatchPendingRequest(this, request))
                    || (currentPlayer.PendingPartnerDecompose is not null
                        && request.Name is not ("PartnerDecomposeRequest" or "ReconnectRequest"))))
            {
                string responseName = request.Name.EndsWith("Request", StringComparison.Ordinal)
                    ? request.Name[..^7] + "Response" : request.Name + "Response";
                SendResponse(responseName, MessagePackSerializer.Serialize(new Dictionary<string, int> { ["Code"] = 1 }), request.Id);
                return;
            }

            long playerId = currentPlayer.PlayerData.Id;
            if (request.Name is "LoginRequest" or "ReconnectRequest"
                || IsGuildDomainRequest(request.Name)
                || Handlers.GuildModule.NeedsRecovery(playerId))
            {
                if (holdingMembershipLock)
                    Handlers.GuildModule.RecoverParticipant(this, playerId);
                else
                    lock (Handlers.GuildModule.MembershipLock)
                        Handlers.GuildModule.RecoverParticipant(this, playerId);
            }
            if (request.Name is not ("LoginRequest" or "HandshakeRequest")
                && (request.Name == "ReconnectRequest"
                    || IsTheatre6DomainRequest(request.Name)
                    || Handlers.Theatre6PvpModule.NeedsRecovery(playerId)))
            {
                Handlers.Theatre6PvpModule.RecoverPendingDefense(this);
            }

            lock (GetPlayerOperationLock(playerId))
            {
                if (State is SessionState.Authenticated)
                {
                    if (request.Name is not ("LoginRequest" or "HandshakeRequest"))
                    {
                        if (player.MineSweeping?.Pending is not null && !Handlers.MineSweepingModule.RecoverPending(this))
                        {
                            string responseName = request.Name.EndsWith("Request", StringComparison.Ordinal)
                                ? request.Name[..^7] + "Response" : request.Name + "Response";
                            SendResponse(responseName, MessagePackSerializer.Serialize(new Dictionary<string, int> { ["Code"] = 1 }), request.Id);
                            return;
                        }
                        if (request.Name != "ItemBuyAssetRequest" && player.PendingBuyAsset is not null)
                            Handlers.ItemModule.ResumePendingBuyAsset(this);
                        if (request.Name != "DrawDrawCardRequest" && player.DrawState?.PendingDraw is not null)
                            Handlers.DrawModule.ResumePendingDraw(this);
                    }
                    // Task handlers reconcile journals after identifying the owner, preserving Bianca's pending-intent guard.
                    // Other requests must recover and reset here before they can record new-period gameplay progress.
                    if (request.Name is not ("FinishTaskRequest" or "FinishMultiTaskRequest")
                        && !(request.Name == "BuyRequest"
                            && currentPlayer.Theatre.PendingMutation?.ResponseName == nameof(Handlers.BuyResponse)
                            && TryIsCommonTheatreShop(request)))
                        Handlers.TaskModule.EnsureMissionResets(this);
                    if (player.MaintainerAction.ConfigId != 0)
                    {
                        try { Handlers.MaintainerActionModule.EnsureResets(this); }
                        catch (MongoDB.Driver.MongoException exception) { log.Warn("Maintainer Action reset could not be saved; retrying on the next request.", exception); }
                    }
                    long levelBeforeHandler = player.PlayerData.Level;
                    int passedStageCountBeforeHandler = CountPassedStages(stage);
                    if (IsRemoteCapableProfileQuery(request.Name))
                        requestPacketHandler.Invoke(this, request);
                    else
                    {
                        StateGate.Wait();
                        try { requestPacketHandler.Invoke(this, request); }
                        finally { StateGate.Release(); }
                    }
                    if (State is SessionState.Authenticated)
                    {
                        if (player.MaintainerAction.ConfigId == 0
                            && (maintainerActionUnlockPendingRetry
                                || player.PlayerData.Level > levelBeforeHandler
                                || CountPassedStages(stage) > passedStageCountBeforeHandler))
                        {
                            try
                            {
                                Handlers.MaintainerActionModule.EnsureResets(this);
                                maintainerActionUnlockPendingRetry = false;
                            }
                            catch (MongoDB.Driver.MongoException exception)
                            {
                                maintainerActionUnlockPendingRetry = true;
                                log.Warn("Maintainer Action mid-session unlock could not be saved; retrying on the next request.", exception);
                            }
                        }
                        if (!IsReadOnlyRequest(request.Name))
                            Handlers.TaskModule.SendSnapshotTaskSync(this);
                        if (archiveReconcilePendingRetry || !ShouldSkipArchiveReconcile(request.Name))
                            ReconcileArchiveAfterRequest();
                    }
                }
            }
        }

        private static int CountPassedStages(Stage currentStage)
        {
            int count = 0;
            foreach (StageDatum datum in currentStage.Stages.Values)
            {
                if (datum.Passed)
                    count++;
            }
            return count;
        }

        private void ReconcileArchiveAfterRequest()
        {
            try
            {
                Handlers.ArchiveCgModule.Reconcile(this, notify: true);
                archiveReconcilePendingRetry = false;
            }
            catch (MongoDB.Driver.MongoException exception)
            {
                // The request has already replied; rolled-back unlocks are retried after the next request.
                archiveReconcilePendingRetry = true;
                log.Warn("Archive CG reconciliation could not be saved; leaving unlocks pending.", exception);
            }
        }

        private async Task ClientLoop()
        {
            NetworkStream stream;
            try
            {
                stream = client.GetStream();
            }
            catch (ObjectDisposedException)
            {
                DisconnectProtocol();
                ReleaseConnectionSlotIfHeld();
                await writer.CompleteAsync();
                return;
            }
            catch (InvalidOperationException) when (!client.Connected)
            {
                DisconnectProtocol();
                ReleaseConnectionSlotIfHeld();
                await writer.CompleteAsync();
                return;
            }
            int prevBuf = 0;
            byte[]? msg = null;
            CancellationTokenSource idleTimeout = new();
            List<Packet> packets = new();
            long preLoginStartTick = Environment.TickCount64;

            try
            {
                while (State is not SessionState.Disconnected)
                {
                    try
                    {
                        if (!idleTimeout.TryReset())
                        {
                            idleTimeout.Dispose();
                            idleTimeout = new CancellationTokenSource();
                        }
                        TimeSpan readTimeout = GetReadIdleTimeout();
                        bool hasElevatedLimits = IsAuthenticated || IsFightAttached;
                        if (!hasElevatedLimits)
                        {
                            long remainingMs = PreLoginAbsoluteDeadlineMs - (Environment.TickCount64 - preLoginStartTick);
                            if (remainingMs <= 0)
                            {
                                log.Warn($"Session {id} exceeded pre-login deadline; disconnecting.");
                                break;
                            }
                            if (remainingMs < readTimeout.TotalMilliseconds)
                                readTimeout = TimeSpan.FromMilliseconds(remainingMs);
                        }
                        idleTimeout.CancelAfter(readTimeout);
                        int len;
                        try
                        {
                            if (msg is null)
                            {
                                await stream.ReadAsync(Memory<byte>.Empty, idleTimeout.Token);
                                if (State is SessionState.Disconnected)
                                    break;
                                msg = ArrayPool<byte>.Shared.Rent(InitialReceiveBufferLength);
                            }
                            len = await stream.ReadAsync(
                                msg.AsMemory(prevBuf, msg.Length - prevBuf),
                                idleTimeout.Token);
                        }
                        catch (OperationCanceledException) when (idleTimeout.IsCancellationRequested && State is not SessionState.Disconnected)
                        {
                            log.Warn($"Session {id} timed out after idle period; disconnecting.");
                            break;
                        }
                        finally
                        {
                            idleTimeout.CancelAfter(Timeout.Infinite);
                        }
                        if (len <= 0)
                            break;

                        prevBuf += len;

                        if (prevBuf > 0)
                        {
                            packets.Clear();
                            bool rateLimitExceeded = false;
                            bool preLoginDecodeFailed = false;

                            int readbytes = 0;
                            while (readbytes < prevBuf)
                            {
                                int remainingBytes = prevBuf - readbytes;
                                if (remainingBytes < 4)
                                    break;

                                int packetLen = BinaryPrimitives.ReadInt32LittleEndian(msg.AsSpan(readbytes, 4));
                                if (packetLen < 1)
                                {
                                    log.Error($"Invalid packet length {packetLen}");
                                    throw new InvalidDataException($"Invalid packet length {packetLen}");
                                }

                                bool elevatedFrameLimits = IsAuthenticated || IsFightAttached;
                                int maxAllowedPacketLen = elevatedFrameLimits ? MaxReceivePacketLength : PreLoginMaxReceivePacketLength;
                                if (packetLen > maxAllowedPacketLen)
                                {
                                    log.Error($"Packet length {packetLen} exceeds maximum receive packet length {maxAllowedPacketLen}");
                                    throw new InvalidDataException($"Packet length {packetLen} exceeds maximum receive packet length {maxAllowedPacketLen}");
                                }

                                if (packetLen > msg.Length - sizeof(int))
                                {
                                    GrowReceiveBufferForPacket(ref msg, prevBuf, packetLen);
                                    break;
                                }

                                if (packetLen > remainingBytes - sizeof(int))
                                    break;

                                if (!TryConsumePacketToken())
                                {
                                    log.Warn($"Packet rate limit exceeded for {id}; disconnecting session.");
                                    rateLimitExceeded = true;
                                    break;
                                }

                                readbytes += 4;
                                try
                                {
                                    FrameTransportMode transport = (FrameTransportMode)Volatile.Read(ref frameTransportMode);
                                    if (transport == FrameTransportMode.Undecided)
                                    {
                                        if (State is SessionState.Created
                                            && TryDecodePlaintextFightPreJoin(msg, readbytes, packetLen, out Packet? fightPreJoinPacket))
                                        {
                                            Volatile.Write(ref frameTransportMode, (int)FrameTransportMode.PlaintextFight);
                                            writer.SetEncrypted(false);
                                            packets.Add(fightPreJoinPacket!);
                                        }
                                        else
                                        {
                                            Volatile.Write(ref frameTransportMode, (int)FrameTransportMode.Encrypted);
                                            MessagePackSerializerOptions decodeOpts = elevatedFrameLimits
                                                ? Packet.InboundOptions
                                                : Packet.PreLoginInboundOptions;
                                            packets.Add(PacketCodec.DecodeSlice(msg, readbytes, packetLen, decodeOpts, encrypted: true));
                                        }
                                    }
                                    else if (transport == FrameTransportMode.PlaintextFight)
                                    {
                                        MessagePackSerializerOptions decodeOpts = elevatedFrameLimits
                                            ? Packet.PlaintextInboundOptions
                                            : Packet.PreLoginPlaintextInboundOptions;
                                        packets.Add(PacketCodec.DecodeSlice(msg, readbytes, packetLen, decodeOpts, encrypted: false));
                                    }
                                    else
                                    {
                                        MessagePackSerializerOptions decodeOpts = elevatedFrameLimits
                                            ? Packet.InboundOptions
                                            : Packet.PreLoginInboundOptions;
                                        packets.Add(PacketCodec.DecodeSlice(msg, readbytes, packetLen, decodeOpts, encrypted: true));
                                    }
                                }
                                catch (Exception ex)
                                {
                                    log.Error($"Failed to deserialize packet: packetBytes={packetLen}, bufferedBytes={prevBuf}, error={ex.GetType().Name}");
                                    if (!elevatedFrameLimits)
                                    {
                                        preLoginDecodeFailed = true;
                                        break;
                                    }
                                }
                                readbytes += packetLen;
                            }

                            if (rateLimitExceeded || preLoginDecodeFailed)
                                break;

                            if (readbytes > 0)
                            {
                                int unreadBytes = prevBuf - readbytes;
                                if (unreadBytes > 0)
                                {
                                    Buffer.BlockCopy(msg, readbytes, msg, 0, unreadBytes);
                                    prevBuf = unreadBytes;
                                }
                                else
                                {
                                    prevBuf = 0;
                                    ArrayPool<byte>.Shared.Return(msg);
                                    msg = null;
                                }
                            }
                            else if (prevBuf == msg.Length)
                            {
                                int pendingPacketLen = prevBuf >= sizeof(int)
                                    ? BinaryPrimitives.ReadInt32LittleEndian(msg.AsSpan(0, sizeof(int)))
                                    : 0;
                                log.Error($"Receive buffer filled without a complete packet; bufferedBytes={prevBuf}, pendingPacketLen={pendingPacketLen}");
                                throw new InvalidDataException($"Receive buffer filled without a complete packet; bufferedBytes={prevBuf}, pendingPacketLen={pendingPacketLen}");
                            }

                            bool disconnectAfterBatch = false;
                            foreach (var packet in packets)
                            {
                                if (State is SessionState.Disconnected)
                                    break;
                                if (packet is null)
                                    continue;
                                string? dispatchRequestName = null;
                                int dispatchRequestId = 0;
                                try
                                {
                                    bool elevatedDispatch = IsAuthenticated || IsFightAttached;
                                    MessagePackSerializerOptions innerOpts = IsPlaintextFightTransport
                                        ? (elevatedDispatch ? Packet.PlaintextInboundOptions : Packet.PreLoginPlaintextInboundOptions)
                                        : (elevatedDispatch ? Packet.InboundOptions : Packet.PreLoginInboundOptions);
                                    switch (packet.Type)
                                    {
                                        case Packet.ContentType.Request:
                                            if (packet.Content is null || packet.Content.Length == 0)
                                                throw new InvalidDataException("Empty request envelope.");
                                            Packet.Request? request = MessagePackSerializer.Deserialize<Packet.Request>(packet.Content, innerOpts);
                                            if (request is null)
                                                throw new InvalidDataException("Decoded request envelope is null.");
                                            string requestName = request.Name ?? string.Empty;
                                            dispatchRequestName = requestName;
                                            dispatchRequestId = request.Id;
                                            ConfirmWrittenClientPacketNo();
                                            if (requestName != "ReconnectRequest")
                                                cleanReconnectState = false;
                                            activeClientRequest = player is not null && packet.No > 0 && requestName != "ReconnectRequest"
                                                ? new ActiveClientRequest(player.PlayerData.Id, request.Id, packet.No)
                                                : null;
                                            activeDispatchRequestId = request.Id;
                                            activeDispatchResponseSent = false;
                                            try
                                            {
                                                ProbeBigWorldPacket("in", requestName, request.Content ?? [], request.Id, 0);
                                                if (State is SessionState.FightAttached { Context: var activeFightCtx })
                                                {
                                                    Handlers.DlcFight.DlcFightManager.HandleFightSocketRequest(this, activeFightCtx, request);
                                                    break;
                                                }
                                                RequestPacketHandlerDelegate? requestPacketHandler = PacketFactory.GetRequestPacketHandler(requestName);
                                                if (requestPacketHandler is not null)
                                                {
                                                    // TODO: with new logger this will be unnecessary
                                                    if (ShouldLogPacket(requestName))
                                                        log.Info($"Request received: nameLength={request.Name?.Length ?? 0}, contentBytes={request.Content?.Length ?? 0}, id={request.Id}");
                                                    InvokeRequestHandler(requestPacketHandler, request);
                                                }
                                                else
                                                {
                                                    if (Common.Common.config.VerboseLevel > VerboseLevel.Silent)
                                                        log.Warn($"Request handler not found: name={System.Text.Json.JsonSerializer.Serialize(request.Name is { Length: > 128 } ? request.Name[..128] : request.Name)}, nameLength={request.Name?.Length ?? 0}, contentBytes={request.Content?.Length ?? 0}, id={request.Id}");
                                                    // Unanswered requests hang the client's Call forever. Same Response-name rule and Code field as the
                                                    // pending-gate rejections above; 20000001 PlayerFunctionNotOpen ("Feature is not available yet") is a retail CodeText row.
                                                    // Only plausible RPC identifiers are echoed (the name is client-controlled and is logged).
                                                    if (IsSafeRpcIdentifier(request.Name))
                                                        SendResponse(
                                                            (request.Name!.EndsWith("Request", StringComparison.Ordinal) ? request.Name[..^7] : request.Name) + "Response",
                                                            MessagePackSerializer.Serialize(new Dictionary<string, int> { ["Code"] = 20000001 }), request.Id);
                                                }
                                            }
                                            finally
                                            {
                                                activeClientRequest = null;
                                                activeDispatchRequestId = null;
                                            }
                                            break;

                                        case Packet.ContentType.Push:
                                            if (packet.Content is null || packet.Content.Length == 0)
                                                break;
                                            Packet.Push? push = MessagePackSerializer.Deserialize<Packet.Push>(packet.Content, innerOpts);
                                            if (push is null)
                                                break;
                                            if (State is SessionState.FightAttached { Context: var pushFightCtx })
                                            {
                                                Handlers.DlcFight.DlcFightManager.HandleFightSocketPush(this, pushFightCtx, push);
                                                break;
                                            }
                                            if (State is SessionState.Authenticated
                                                && Handlers.DlcRoomModule.TryHandleClientPush(this, push))
                                            {
                                                break;
                                            }
                                            if (Common.Common.config.VerboseLevel > VerboseLevel.Silent)
                                            {
                                                if (IsKnownClientPush(push.Name ?? string.Empty))
                                                    log.Info($"Known client push received: nameLength={push.Name?.Length ?? 0}, contentBytes={push.Content?.Length ?? 0}");
                                                else
                                                    log.Warn($"Client push ignored: nameLength={push.Name?.Length ?? 0}, contentBytes={push.Content?.Length ?? 0}");
                                            }
                                            break;

                                        case Packet.ContentType.Exception:
                                            if (packet.Content is null || packet.Content.Length == 0)
                                                break;
                                            Packet.Exception? exception = MessagePackSerializer.Deserialize<Packet.Exception>(packet.Content, innerOpts);
                                            if (exception is not null)
                                                log.Error($"Exception packet received: code={exception.Code}, id={exception.Id}");
                                            break;

                                        default:
                                            log.Error($"Unknown packet received: type={(int)packet.Type}, contentBytes={packet.Content?.Length ?? 0}");
                                            break;
                                    }
                                }
                                catch (Exception ex)
                                {
                                    // Never log ex.Message (may contain client payload/secrets); include sanitized request name + id + error type.
                                    string safeName = IsSafeRpcIdentifier(dispatchRequestName) ? dispatchRequestName! : "<invalid>";
                                    log.Error($"Failed to invoke handler: name={safeName}, id={dispatchRequestId}, type={(int)packet.Type}, contentBytes={packet.Content?.Length ?? 0}, error={ex.GetType().Name}");
                                    if (!IsAuthenticated && !IsFightAttached)
                                    {
                                        disconnectAfterBatch = true;
                                        break;
                                    }
                                    if (!activeDispatchResponseSent
                                        && State is not SessionState.Disconnected
                                        && IsSafeRpcIdentifier(dispatchRequestName))
                                    {
                                        try
                                        {
                                            string fallbackName = (dispatchRequestName!.EndsWith("Request", StringComparison.Ordinal)
                                                ? dispatchRequestName[..^7]
                                                : dispatchRequestName) + "Response";
                                            SendResponse(fallbackName, MessagePackSerializer.Serialize(new Dictionary<string, int> { ["Code"] = 2 }), dispatchRequestId);
                                        }
                                        catch
                                        {
                                        }
                                    }
                                }
                            }
                            packets.Clear();
                            if (disconnectAfterBatch)
                                break;
                        }

                    }
                    catch (IOException)
                    {
                        break;
                    }
                    catch (SocketException)
                    {
                        break;
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch (InvalidDataException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        log.Warn($"Session {id} receive loop terminated unexpectedly: error={ex.GetType().Name}");
                        break;
                    }
                }
            }
            finally
            {
                if (msg is not null)
                {
                    ArrayPool<byte>.Shared.Return(msg);
                    msg = null;
                }
                idleTimeout.Dispose();
                DisconnectProtocol();
                ReleaseConnectionSlotIfHeld();
                await writer.CompleteAsync();
            }
        }

        private void GrowReceiveBufferForPacket(ref byte[] buffer, int validBytes, int packetLen)
        {
            int requiredLength = checked(packetLen + sizeof(int));
            int newLength = buffer.Length;
            while (newLength < requiredLength)
            {
                int doubledLength = newLength << 1;
                if (doubledLength <= 0 || doubledLength > MaxReceivePacketLength + sizeof(int))
                {
                    newLength = MaxReceivePacketLength + sizeof(int);
                    break;
                }

                newLength = doubledLength;
            }

            if (newLength < requiredLength)
                newLength = requiredLength;

            log.Debug($"Growing receive buffer from {buffer.Length} to {newLength} for packetLen={packetLen}");
            byte[] grown = ArrayPool<byte>.Shared.Rent(newLength);
            if (validBytes > 0)
                Buffer.BlockCopy(buffer, 0, grown, 0, validBytes);
            ArrayPool<byte>.Shared.Return(buffer);
            buffer = grown;
        }

        internal static bool IsSafeRpcIdentifier(string? name) =>
            name is { Length: > 0 and <= 128 } && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

        private static bool TryIsCommonTheatreShop(Packet.Request request)
        {
            try { return Handlers.TheatreModule.IsCommonShop(request.Deserialize<Handlers.BuyRequest>().ShopId); }
            catch { return false; }
        }

        public static bool IsKnownClientPush(string name)
        {
            return name switch
            {
                "BoardMutualRequest" => true,
                "ReconnectAck" => true,
                "DormOutRequest" => true,
                _ => false
            };
        }

        public void ContinuePushSequenceFrom(int lastMsgSeqNo)
        {
            lock (outboundLock)
            {
                if (lastMsgSeqNo > packetNo)
                    packetNo = lastMsgSeqNo;
            }
        }

        private static readonly bool EquipPushProbeEnabled = IsTruthyEnv("ASCNET_EQUIP_PUSH_LOG");
        private static readonly bool BigWorldPacketDumpEnvEnabled = IsBigWorldPacketDumpEnabled();
        private static readonly bool LogPacketJsonEnvEnabled = IsTruthyEnv("ASCNET_LOG_PACKET_JSON");

        public void SendPush<T>(T push) where T : new()
        {
            string? region = player?.ClientRegion;
            if (push is NotifyItemDataList itemNotify)
            {
                if (!string.IsNullOrEmpty(region))
                {
                    if (itemNotify.ItemDataList is { Count: > 0 })
                        itemNotify.ItemDataList = Inventory.FilterClientItems(itemNotify.ItemDataList, region);
                    if (itemNotify.ItemRecycleDict is { Count: > 0 })
                    {
                        foreach (int itemId in itemNotify.ItemRecycleDict.Keys.Where(id => !Inventory.IsValidClientItemTableId(id, region)).ToList())
                            itemNotify.ItemRecycleDict.Remove(itemId);
                    }
                }
                if (inventory is not null && itemNotify.ItemDataList is { Count: > 0 })
                {
                    Dictionary<int, List<ItemRecycleData>> batches = inventory.BuildItemRecycleDict(
                        itemNotify.ItemDataList, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), includeEmptyForDepleted: true, region: region);
                    if (batches.Count > 0)
                    {
                        itemNotify.ItemRecycleDict ??= new();
                        foreach ((int itemId, List<ItemRecycleData> list) in batches)
                            itemNotify.ItemRecycleDict.TryAdd(itemId, list);
                    }
                }
                if (!string.IsNullOrEmpty(region)
                    && (itemNotify.ItemDataList is null || itemNotify.ItemDataList.Count == 0)
                    && (itemNotify.ItemRecycleDict is null || itemNotify.ItemRecycleDict.Count == 0))
                {
                    return;
                }
            }

            string name = typeof(T).Name;
            if (!string.IsNullOrEmpty(region))
                Game.ClientRegionTables.FilterTasks(region, push!);

            int payloadLen;
            if (BigWorldPacketDumpEnvEnabled && ShouldDumpBigWorldPacket(name))
            {
                byte[] rawPayload = MessagePackSerializer.Serialize(push);
                payloadLen = rawPayload.Length;
                (byte[] envBuf, int envLen) = PacketCodec.SerializePushEnvelopePooled(name, rawPayload);
                Packet pkt = new()
                {
                    Type = Packet.ContentType.Push,
                    Content = envBuf,
                    ContentLength = envLen,
                    ContentPooled = true
                };
                bool handedOff = false;
                try
                {
                    lock (outboundLock)
                    {
                        ProbeBigWorldPacket("push", name, rawPayload, null, packetNo + 1);
                        if (EquipPushProbeEnabled) ProbeEquipmentPush(name, push);
                        pkt.No = ++packetNo;
                        Send(pkt);
                        handedOff = true;
                    }
                }
                finally
                {
                    if (!handedOff) pkt.ReleasePooledContent();
                }
            }
            else
            {
                (byte[] envBuf, int envLen) = PacketCodec.SerializePushEnvelopePooled(name, push, out payloadLen);
                Packet pkt = new()
                {
                    Type = Packet.ContentType.Push,
                    Content = envBuf,
                    ContentLength = envLen,
                    ContentPooled = true
                };
                bool handedOff = false;
                try
                {
                    lock (outboundLock)
                    {
                        if (EquipPushProbeEnabled) ProbeEquipmentPush(name, push);
                        pkt.No = ++packetNo;
                        Send(pkt);
                        handedOff = true;
                    }
                }
                finally
                {
                    if (!handedOff) pkt.ReleasePooledContent();
                }
            }
            if (Common.Common.config.VerboseLevel > VerboseLevel.Silent && log.IsEnabled(LogLevel.INFO))
                log.Info(ShouldLogPacketJson()
                    ? $"{name}, {JsonConvert.SerializeObject(push)}"
                    : $"{name} ({payloadLen}B)");
        }

        public void SendPush(string name, byte[] push)
        {
            string? region = player?.ClientRegion;
            if (!string.IsNullOrEmpty(region))
                push = Game.ClientRegionTables.FilterTasks(region, name, push);

            (byte[] envBuf, int envLen) = PacketCodec.SerializePushEnvelopePooled(name, push);
            Packet pkt = new()
            {
                Type = Packet.ContentType.Push,
                Content = envBuf,
                ContentLength = envLen,
                ContentPooled = true
            };
            bool handedOff = false;
            try
            {
                lock (outboundLock)
                {
                    if (BigWorldPacketDumpEnvEnabled && ShouldDumpBigWorldPacket(name))
                        ProbeBigWorldPacket("push", name, push, null, packetNo + 1);
                    if (EquipPushProbeEnabled) ProbeEquipmentPush(name, push);
                    pkt.No = ++packetNo;
                    Send(pkt);
                    handedOff = true;
                }
            }
            finally
            {
                if (!handedOff) pkt.ReleasePooledContent();
            }
            if (Common.Common.config.VerboseLevel > VerboseLevel.Silent && log.IsEnabled(LogLevel.INFO))
                log.Info(ShouldLogPacketJson()
                    ? $"{name}, {FormatMessagePackContent(push)}"
                    : $"{name} ({push.Length}B)");
        }

        private static readonly object EquipmentPushProbeLock = new();
        private static readonly string EquipmentPushProbePath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".runtime", "equip-push-live.log"));

        private void ProbeEquipmentPush<T>(string name, T push)
        {
            string? value = Environment.GetEnvironmentVariable("ASCNET_EQUIP_PUSH_LOG");
            if (!string.Equals(value, "1", StringComparison.Ordinal)
                && !string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase))
                return;
            string? summary = name switch
            {
                nameof(NotifyLogin) when push is NotifyLogin notifyLogin => DescribeEquipList(notifyLogin.EquipList),
                nameof(NotifyEquipDataList) when push is NotifyEquipDataList notifyEquipDataList => DescribeEquipList(notifyEquipDataList.EquipDataList),
                _ when name.StartsWith("NotifyEquip", StringComparison.Ordinal) => push is byte[] bytes ? $"rawBytes={bytes.Length}" : $"payloadType={typeof(T).FullName}",
                _ => null
            };

            if (summary is null)
                return;

            try
            {
                string? directory = Path.GetDirectoryName(EquipmentPushProbePath);
                if (!string.IsNullOrWhiteSpace(directory))
                    Directory.CreateDirectory(directory);

                string line = $"{DateTimeOffset.Now:O} session={id} packetNo={packetNo + 1} push={name} {summary}{Environment.NewLine}";
                lock (EquipmentPushProbeLock)
                {
                    File.AppendAllText(EquipmentPushProbePath, line);
                }
            }
            catch
            {
                // Probe logging must never affect gameplay packet delivery.
            }
        }

        private void ProbeBigWorldPacket(string direction, string name, byte[] content, int? requestId, int outerPacketNo)
        {
            if (!ShouldDumpBigWorldPacket(name) || !IsBigWorldPacketDumpEnabled())
                return;

            try
            {
                string dumpDirectory = GetBigWorldPacketDumpDirectory();
                Directory.CreateDirectory(dumpDirectory);
                long ordinal = System.Threading.Interlocked.Increment(ref BigWorldPacketDumpOrdinal);
                string timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMddTHHmmss.fffffffZ");
                string baseName = $"{timestamp}-{ordinal:D6}-{SanitizeDumpFileSegment(id)}-{SanitizeDumpFileSegment(direction)}-{SanitizeDumpFileSegment(name)}";
                string msgpackPath = Path.Combine(dumpDirectory, baseName + ".msgpack");
                string jsonPath = Path.Combine(dumpDirectory, baseName + ".json");
                string indexPath = Path.Combine(dumpDirectory, "index.jsonl");
                string line = JsonConvert.SerializeObject(new
                {
                    Timestamp = DateTimeOffset.UtcNow.ToString("O"),
                    SessionId = id,
                    Direction = direction,
                    Name = name,
                    RequestId = requestId,
                    OuterPacketNo = outerPacketNo,
                    PayloadBytes = content.Length,
                    MessagePackPath = msgpackPath,
                    JsonPath = jsonPath
                }) + Environment.NewLine;

                lock (BigWorldPacketDumpLock)
                {
                    File.WriteAllBytes(msgpackPath, content);
                    File.WriteAllText(jsonPath, FormatMessagePackContent(content));
                    File.AppendAllText(indexPath, line);
                }
            }
            catch (Exception ex)
            {
                log.Warn($"BigWorld packet dump failed: {ex.GetType().Name}");
            }
        }

        private static bool IsBigWorldPacketDumpEnabled()
        {
            string? value = Environment.GetEnvironmentVariable("ASCNET_DUMP_BIGWORLD_PACKETS")
                ?? Environment.GetEnvironmentVariable("ASCNET_DUMP_BIGWORLD");
            return string.Equals(value, "1", StringComparison.Ordinal)
                || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase);
        }

        private static string GetBigWorldPacketDumpDirectory()
        {
            string? configured = Environment.GetEnvironmentVariable("ASCNET_DUMP_BIGWORLD_DIR");
            if (string.IsNullOrWhiteSpace(configured))
                return DefaultBigWorldPacketDumpDirectory;

            return Path.IsPathRooted(configured)
                ? Path.GetFullPath(configured)
                : Path.GetFullPath(Path.Combine(BigWorldPacketDumpRootDirectory, configured));
        }

        private static bool ShouldDumpBigWorldPacket(string name)
        {
            return name.Contains("BigWorld", StringComparison.Ordinal)
                || name.StartsWith("Dlc", StringComparison.Ordinal)
                || name.StartsWith("NotifyDlc", StringComparison.Ordinal)
                || name.StartsWith("NotifySg", StringComparison.Ordinal)
                || name.StartsWith("LeaveInstLevel", StringComparison.Ordinal)
                || name.StartsWith("XRpc", StringComparison.Ordinal)
                || name is "NotifyTask"
                    or "StartFightNotify"
                    or "LoadCompleteRequest"
                    or "LoadCompleteResponse"
                    or "EnterInstLevelRequest"
                    or "EnterInstLevelResponse"
                    or "LeaveWorldRequest"
                    or "LeaveWorldResponse";
        }

        private static string SanitizeDumpFileSegment(string value)
        {
            return new string(value.Select(static c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray());
        }

        private static string DescribeEquipList(IReadOnlyCollection<EquipData>? equips)
        {
            if (equips is null)
                return "equipCount=null";

            if (equips.Count == 0)
                return "equipCount=0";

            uint minId = equips.Min(equip => equip.Id);
            uint maxId = equips.Max(equip => equip.Id);
            int recycledCount = equips.Count(equip => equip.IsRecycle);
            string templates = string.Join(",", equips.Take(24).Select(equip => equip.TemplateId));
            if (equips.Count > 24)
                templates += ",...";

            return $"equipCount={equips.Count} minId={minId} maxId={maxId} recycled={recycledCount} templates={templates}";
        }

        /// <summary>
        /// Sees every typed response before it is sent. Set only on a session that is never connected (the database tool
        /// runs the game's own request handlers on a player's saved data and reads their result code from here).
        /// </summary>
        internal Action<object>? ResponseObserver;

        public void SendResponse<T>(T response, int clientSeq = 0) where T : new()
        {
            ResponseObserver?.Invoke(response!);
            string name = typeof(T).Name;
            byte[] envBuf;
            int envLen;
            int payloadLen;
            if (BigWorldPacketDumpEnvEnabled && ShouldDumpBigWorldPacket(name))
            {
                byte[] rawPayload = MessagePackSerializer.Serialize(response);
                payloadLen = rawPayload.Length;
                ProbeBigWorldPacket("response", name, rawPayload, clientSeq, 0);
                (envBuf, envLen) = PacketCodec.SerializeResponseEnvelopePooled(clientSeq, name, rawPayload);
            }
            else
            {
                (envBuf, envLen) = PacketCodec.SerializeResponseEnvelopePooled(clientSeq, name, response, out payloadLen);
            }
            SendResponsePacket(new Packet()
            {
                No = 0,
                Type = Packet.ContentType.Response,
                Content = envBuf,
                ContentLength = envLen,
                ContentPooled = true
            }, clientSeq);
            if (ShouldLogPacket(name) && log.IsEnabled(LogLevel.INFO))
                log.Info(ShouldLogPacketJson()
                    ? $"{name}, {JsonConvert.SerializeObject(response)}"
                    : $"{name} ({payloadLen}B)");
        }

        public void SendResponse(string name, byte[] responseContent, int clientSeq = 0)
        {
            if (BigWorldPacketDumpEnvEnabled && ShouldDumpBigWorldPacket(name))
                ProbeBigWorldPacket("response", name, responseContent, clientSeq, 0);
            (byte[] envBuf, int envLen) = PacketCodec.SerializeResponseEnvelopePooled(clientSeq, name, responseContent);
            SendResponsePacket(new Packet()
            {
                No = 0,
                Type = Packet.ContentType.Response,
                Content = envBuf,
                ContentLength = envLen,
                ContentPooled = true
            }, clientSeq);
            if (ShouldLogPacket(name) && log.IsEnabled(LogLevel.INFO))
                log.Info(ShouldLogPacketJson()
                    ? $"{name}, {FormatMessagePackContent(responseContent)}"
                    : $"{name} ({responseContent.Length}B)");
        }

        private void SendResponsePacket(Packet packet, int clientSeq)
        {
            if (activeDispatchRequestId == clientSeq)
                activeDispatchResponseSent = true;

            Action? onWritten = null;
            if (activeClientRequest is { } tracked
                && tracked.RequestId == clientSeq
                && !supersededByReconnect
                && State is not SessionState.Disconnected)
            {
                onWritten = () =>
                {
                    lock (outboundLock)
                    {
                        if (supersededByReconnect || State is SessionState.Disconnected)
                            return;
                        lastWrittenClientPlayerId = tracked.PlayerId;
                        if (tracked.PacketNo > lastWrittenClientPacketNo)
                            lastWrittenClientPacketNo = tracked.PacketNo;
                        RecordDeliveredClientPacketNo(tracked.PlayerId, tracked.PacketNo);
                    }
                };
            }

            bool enqueued = false;
            try
            {
                lock (outboundLock)
                {
                    writer.Enqueue(packet, onWritten: onWritten);
                    enqueued = true;
                }
            }
            finally
            {
                if (!enqueued)
                    packet.ReleasePooledContent();
            }
        }

        // Heartbeats (lobby, fight, guild dorm) arrive every few seconds for the whole session; they are only
        // logged at SuperDebug so they don't bury the useful lines.
        private static bool ShouldLogPacket(string? name) =>
            Common.Common.config.VerboseLevel > VerboseLevel.Silent
            && (Common.Common.config.VerboseLevel >= VerboseLevel.SuperDebug
                || name is null || !name.Contains("Heartbeat", StringComparison.Ordinal));

        private static bool ShouldLogPacketJson() =>
            Common.Common.config.VerboseLevel >= VerboseLevel.SuperDebug
            || LogPacketJsonEnvEnabled;

        private void Send(Packet packet)
        {
            lock (outboundLock)
            {
                if (deferredPushes is not null)
                    deferredPushes.Add(packet);
                else
                    writer.Enqueue(packet);
            }
        }

        internal readonly struct DeferredPushScope(Session session, bool isOwner) : IDisposable
        {
            public void Flush()
            {
                if (isOwner)
                    session.FlushDeferredPushes();
            }

            public void Dispose()
            {
                if (isOwner)
                    session.DiscardDeferredPushes();
            }
        }

        /// <summary>
        /// Buffers outbound pushes until <see cref="DeferredPushScope.Flush"/> so NotifyLogin does not
        /// start the client's 5-second heartbeat timer before a cold login burst finishes building.
        /// </summary>
        internal DeferredPushScope BeginDeferringPushes()
        {
            lock (outboundLock)
            {
                if (deferredPushes is not null)
                    return new DeferredPushScope(this, isOwner: false);
                deferredPushes = new List<Packet>(96);
                return new DeferredPushScope(this, isOwner: true);
            }
        }

        private void FlushDeferredPushes()
        {
            // Keep each enqueued chunk well below PacketWriter.QueueBudget (4 MiB) so large maxed
            // accounts drain cleanly without tripping the writer queue cap; never await under outboundLock.
            const int packetOverhead = 256;
            const int chunkBudget = PacketCodec.MaxFrameLength / 2;

            while (true)
            {
                Task? chunkFence = null;
                bool hasMore = false;
                List<Packet>? chunk = null;
                int enqueued = 0;

                try
                {
                    lock (outboundLock)
                    {
                        List<Packet>? pending = deferredPushes;
                        if (pending is null || pending.Count == 0)
                        {
                            deferredPushes = null;
                            return;
                        }

                        int count = 0;
                        int bytes = 0;
                        while (count < pending.Count)
                        {
                            int pktBytes = pending[count].EffectiveContentLength + packetOverhead;
                            if (count > 0 && bytes + pktBytes > chunkBudget)
                                break;
                            bytes += pktBytes;
                            count++;
                        }

                        hasMore = count < pending.Count;
                        if (!hasMore)
                        {
                            chunk = pending;
                            deferredPushes = null;
                        }
                        else
                        {
                            chunk = pending.GetRange(0, count);
                            pending.RemoveRange(0, count);
                        }

                        for (int i = 0; i < chunk.Count; i++)
                        {
                            bool track = hasMore && i == chunk.Count - 1;
                            Task? fence = writer.Enqueue(chunk[i], trackCompletion: track);
                            enqueued = i + 1;
                            if (track)
                                chunkFence = fence;
                        }
                    }
                }
                finally
                {
                    if (chunk is not null && enqueued < chunk.Count)
                    {
                        for (int i = enqueued; i < chunk.Count; i++)
                            chunk[i].ReleasePooledContent();
                    }
                }

                if (!hasMore)
                    return;

                if (chunkFence is not null)
                {
                    try
                    {
                        chunkFence.GetAwaiter().GetResult();
                    }
                    catch (OperationCanceledException)
                    {
                        DiscardDeferredPushes();
                        return;
                    }
                }
            }
        }

        internal void DiscardDeferredPushes()
        {
            List<Packet>? pending;
            lock (outboundLock)
            {
                pending = deferredPushes;
                deferredPushes = null;
            }
            if (pending is not null)
            {
                for (int i = 0; i < pending.Count; i++)
                    pending[i].ReleasePooledContent();
            }
        }


        private static string FormatMessagePackContent(byte[] content)
        {
            try
            {
                return MessagePackSerializer.ConvertToJson(content);
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new
                {
                    error = ex.GetType().Name,
                    contentBytes = content.Length
                });
            }
        }

        // persistState=false is the unresolved-write boundary: the in-memory player may disagree with the
        // durable document, so the transport is closed without writing it.
        // Only acquires PlayerOperationLock (never GuildModule.MembershipLock) to prevent AB-BA deadlocks
        // when invoked from inside non-guild handlers already holding PlayerOperationLock and to avoid
        // blocking guild/login traffic globally across disconnect DB writes.
        public void DisconnectProtocol(bool persistState = true)
        {
            RollbackUnconfirmedClientPacketNo();
            Player? currentPlayer = player;
            if (currentPlayer is null)
            {
                DisconnectCore(persistState);
                return;
            }

            lock (GetPlayerOperationLock(currentPlayer.PlayerData.Id))
                DisconnectCore(persistState);
        }

        private void DisconnectCore(bool persistState = true)
        {
            bool isRegistered = Server.Instance.Sessions.TryGetValue(id, out Session? registered)
                && ReferenceEquals(registered, this);
            if ((!isRegistered && State is not SessionState.FightAttached)
                || !TryDisconnect(out SessionState previousState))
            {
                return;
            }

            using IDisposable metrics = MongoCommandMetrics.Begin("Disconnect");
            try
            {
                if (previousState is SessionState.Authenticated { Context: var auth })
                {
                    long playerId = auth.Player.PlayerData.Id;
                    GuildDormRoomService.Revoke(playerId);
                    Handlers.BigWorld.BigWorldP2PHub.OnLeaveHub(this, sendDespawns: false);
                    Handlers.ChatModule.ClearChannelSelection(playerId);
                    Handlers.DlcRoomModule.OnSessionDisconnect(playerId);
                    Handlers.RaceModule.ClearLiveSession(playerId);
                    Handlers.ActivityChatModule.ClearSessionSubscriptions(playerId);
                    if (persistState)
                        SaveContext(auth);
                }
                else if (previousState is SessionState.FightAttached { Context: var fightCtx })
                {
                    Handlers.DlcFight.DlcFightManager.OnFightSocketDisconnect(this, fightCtx);
                }
            }
            catch (Exception exception)
            {
                log.Error("Failed to save session state during disconnect.", exception);
            }
            finally
            {
                log.Warn($"{id} disconnected");
                DiscardDeferredPushes();
                _ = writer.CompleteAsync();
                Server.Instance.Sessions.TryRemove(KeyValuePair.Create(id, this));
                ReleaseConnectionSlotIfHeld();
            }
        }

        internal static void SaveAllParallel(params Action?[] saves)
        {
            Action? first = null;
            List<Task>? tasks = null;
            foreach (Action? save in saves)
            {
                if (save is null)
                    continue;
                if (first is null)
                {
                    first = save;
                    continue;
                }
                tasks ??= new List<Task>(saves.Length) { Task.Run(first) };
                tasks.Add(Task.Run(save));
            }

            if (tasks is null)
            {
                first?.Invoke();
                return;
            }

            Task whenAll = Task.WhenAll(tasks);
            try
            {
                whenAll.GetAwaiter().GetResult();
            }
            catch
            {
                if (whenAll.Exception is { InnerExceptions.Count: > 1 } aggregate)
                    ExceptionDispatchInfo.Capture(aggregate).Throw();
                throw;
            }
        }

        public void Save()
        {
            if (State is SessionState.Authenticated { Context: var auth })
                SaveContext(auth);
        }

        private void SaveContext(AuthenticatedContext auth)
        {
            SaveAllParallel(
                auth.Player.Save,
                auth.Character.Save,
                auth.Stage.Save,
                auth.Inventory.Save);

            log.Info($"Saving session state...");
        }
    }
}
