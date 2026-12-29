using AscNet.Common;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.Table.V2.share.reward;
using MessagePack;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace AscNet.GameServer.Handlers;

internal enum GuildPermission { ManageMembers, ManageApplications, EditSettings, SpendGuildFunds, ManageBoss, ManageWar, ManageDorm, TransferLeadership }

internal sealed class GuildMutation
{
    public Session ActorSession { get; }
    public Guild Guild { get; }
    internal Dictionary<long, GuildPendingPlayer> Participants { get; } = [];
    internal List<GuildPendingPush> Pushes { get; } = [];
    internal List<NotifyChatMessage> P2PSystemChats { get; } = [];
    internal string OperationId { get; } = Guid.NewGuid().ToString("N");
    private readonly Dictionary<RewardGoods, List<int>> rewardParams = [];
    internal GuildMutation(Session actor, Guild guild)
    {
        ActorSession = actor;
        Guild = BsonSerializer.Deserialize<Guild>(guild.ToBson());
        Guild.PendingOperation = null;
        Guild.Normalize();
    }
    internal GuildPendingPlayer Participant(long uid)
    {
        if (Participants.TryGetValue(uid, out GuildPendingPlayer? participant)) return participant;
        GuildModule.RecoverParticipant(ActorSession, uid);
        Player player = AscNet.Common.Database.Player.TryFromPlayerId(uid)
            ?? throw new ServerCodeException("Guild player does not exist", 20063033);
        participant = new() { Uid = uid, State = BsonSerializer.Deserialize<GuildPlayerState>((player.GuildState ?? new()).ToBson()) };
        GuildModule.SynchronizeGuildState(ActorSession, uid, player.GuildState ?? new());
        Participants.Add(uid, participant);
        return participant;
    }
    public GuildPlayerState Player(long uid) => Participant(uid).State;
    private GuildPendingGrant Grant(long uid)
    {
        GuildPendingPlayer participant = Participant(uid);
        string key = $"guild:{Guild.Id}:{OperationId}:{uid}";
        GuildPendingGrant? grant = participant.Grants.FirstOrDefault(value => value.ClaimKey == key);
        if (grant is null) participant.Grants.Add(grant = new() { ClaimKey = key });
        return grant;
    }
    public long Balance(long uid, int itemId)
    {
        Participant(uid);
        if (GuildModule.IsEconomyGoods(itemId)) return GuildModule.EconomyBalance(Guild, itemId);
        Inventory inventory = uid == ActorSession.player.PlayerData.Id ? ActorSession.inventory :
            Server.Instance.SessionFromUID(uid)?.inventory ?? Inventory.collection.Find(value => value.Uid == uid).FirstOrDefault()
            ?? throw new ServerCodeException("Guild inventory missing", 20063033);
        bool same(int id) => Inventory.IsBlackCard(itemId) ? Inventory.IsBlackCard(id) : id == itemId;
        return checked(inventory.SpendableCount(itemId)
            + Participants[uid].Grants.Where(grant => !inventory.AppliedRewardClaims.Contains(grant.ClaimKey))
                .Sum(grant => grant.Goods.Where(goods => same(goods.TemplateId)).Sum(goods => (long)goods.Count)
                    - grant.Costs.Where(cost => same(cost.Key)).Sum(cost => (long)cost.Value)));
    }
    public void AddCost(long uid, int itemId, int count)
    {
        if (GuildModule.IsEconomyGoods(itemId)) { GuildModule.AddEconomyCost(this, uid, itemId, count); return; }
        if (!Inventory.IsValidClientItemId(itemId) || count < 0 || Balance(uid, itemId) < count)
            throw new ServerCodeException("Insufficient guild currency", 20063018);
        if (count == 0) return;
        GuildPendingGrant grant = Grant(uid);
        int remaining = count;
        foreach (RewardGoods goods in grant.Goods.Where(goods => goods.TemplateId == itemId))
        {
            int consumed = Math.Min(remaining, goods.Count);
            goods.Count -= consumed;
            remaining -= consumed;
        }
        // Keep zero-count rows aligned with their frozen parameter rows.
        if (remaining > 0) grant.Costs[itemId] = checked(grant.Costs.GetValueOrDefault(itemId) + remaining);
    }
    public void AddGoods(long uid, int itemId, int count)
    {
        if (GuildModule.IsEconomyGoods(itemId)) { GuildModule.AddEconomyGoods(this, uid, itemId, count); return; }
        if (!Inventory.IsValidClientItemId(itemId) || count < 0) throw new ServerCodeException("Invalid guild goods", 20063355);
        if (count > 0) AddRewardGoods(uid, [new() { Id = itemId, TemplateId = itemId, Count = count, RewardType = (int)RewardType.Item }]);
    }
    public List<RewardGoods> ResolveReward(int rewardId)
    {
        List<RewardGoodsTable> rows = RewardHandler.GetRewardGoods(rewardId);
        if (rows.Count == 0) throw new InvalidDataException($"Missing guild reward {rewardId}");
        return rows.Select(row =>
        {
            RewardGoods goods = new() { Id = row.Id, TemplateId = row.TemplateId, Count = row.Count,
                RewardType = (int)(RewardHandler.GetRewardType(row) ?? throw new InvalidDataException("Unsupported guild reward")) };
            rewardParams[goods] = row.Params.ToList();
            return goods;
        }).ToList();
    }
    public List<RewardGoods> AddReward(long uid, int rewardId)
    {
        List<RewardGoods> goods = ResolveReward(rewardId);
        AddRewardGoods(uid, goods);
        return goods;
    }
    private void AddFrozenGoods(long uid, GuildPendingGrant grant, RewardGoods goods, List<int> parameters)
    {
        if (goods.Count < 0) throw new InvalidDataException("Negative guild reward");
        if (GuildModule.IsEconomyGoods(goods.TemplateId))
            GuildModule.AddEconomyGoods(this, uid, goods.TemplateId, goods.Count);
        else
        {
            grant.Goods.Add(BsonSerializer.Deserialize<RewardGoods>(goods.ToBson()));
            grant.GoodsParams.Add(parameters.ToList());
        }
    }
    public void AddRewardGoods(long uid, IEnumerable<RewardGoods> goods)
    {
        GuildPendingGrant grant = Grant(uid);
        foreach (RewardGoods value in goods) AddFrozenGoods(uid, grant, value, rewardParams.GetValueOrDefault(value) ?? []);
    }
    private bool HasClaim(long uid, string key)
    {
        Inventory inventory = uid == ActorSession.player.PlayerData.Id ? ActorSession.inventory :
            Server.Instance.SessionFromUID(uid)?.inventory ?? Inventory.collection.Find(value => value.Uid == uid).FirstOrDefault()
            ?? throw new ServerCodeException("Guild inventory missing", 20063033);
        return Player(uid).AppliedRewardClaims.Contains(key) || inventory.AppliedRewardClaims.Contains(key);
    }
    public void AddRewardGrant(long uid, string stableClaimKey, IEnumerable<RewardGoodsTable> goods)
    {
        if (string.IsNullOrWhiteSpace(stableClaimKey) || stableClaimKey.Length > 128) throw new InvalidDataException("Invalid guild reward receipt");
        GuildPendingPlayer participant = Participant(uid);
        if (participant.Grants.Any(value => value.ClaimKey == stableClaimKey) || HasClaim(uid, stableClaimKey)) return;
        GuildPendingGrant grant = new() { ClaimKey = stableClaimKey };
        participant.Grants.Add(grant);
        foreach (RewardGoodsTable row in goods)
            AddFrozenGoods(uid, grant, new RewardGoods { Id = row.Id, TemplateId = row.TemplateId, Count = row.Count,
                RewardType = (int)(RewardHandler.GetRewardType(row) ?? throw new InvalidDataException("Unsupported guild reward")) }, row.Params);
        participant.State.AppliedRewardClaims.Add(stableClaimKey);
    }
    public void AddCostGrant(long uid, string stableClaimKey, IReadOnlyDictionary<int, int> costs)
    {
        if (string.IsNullOrWhiteSpace(stableClaimKey) || stableClaimKey.Length > 128) throw new InvalidDataException("Invalid guild cost receipt");
        GuildPendingPlayer participant = Participant(uid);
        if (participant.Grants.Any(value => value.ClaimKey == stableClaimKey) || HasClaim(uid, stableClaimKey)) return;
        foreach ((int itemId, int count) in costs)
            if (count <= 0 || !Inventory.IsValidClientItemId(itemId) || Balance(uid, itemId) < count)
                throw new ServerCodeException("Insufficient guild currency", 20063018);
        participant.Grants.Add(new() { ClaimKey = stableClaimKey, Costs = costs.ToDictionary(value => value.Key, value => value.Value) });
        participant.State.AppliedRewardClaims.Add(stableClaimKey);
    }
    public void QueueIdentity(long uid) => Push(uid, GuildModule.BuildLoginData(Guild, uid, Player(uid)));
    public bool IsTaskClaimed(long uid, int taskId) => Participant(uid).ClaimedTasks.Contains(taskId)
        || (uid == ActorSession.player.PlayerData.Id ? ActorSession.player : Server.Instance.SessionFromUID(uid)?.player
            ?? AscNet.Common.Database.Player.TryFromPlayerId(uid))!.MissionProgress.ClaimedTaskIds.Contains(taskId);
    public void MarkTaskClaimed(long uid, int taskId) { if (!IsTaskClaimed(uid, taskId)) Participant(uid).ClaimedTasks.Add(taskId); }
    public void AddTaskConditionProgress(long uid, int conditionId, int amount)
    {
        if (conditionId <= 0 || amount < 0) throw new InvalidDataException("Invalid guild task progress");
        GuildPendingPlayer participant = Participant(uid);
        Player player = uid == ActorSession.player.PlayerData.Id ? ActorSession.player :
            Server.Instance.SessionFromUID(uid)?.player ?? AscNet.Common.Database.Player.TryFromPlayerId(uid)!;
        int delta = checked(participant.ConditionCounters.GetValueOrDefault(conditionId) + amount);
        _ = checked(player.MissionProgress.ConditionCounters.GetValueOrDefault(conditionId) + delta);
        participant.ConditionCounters[conditionId] = delta;
    }
    public void AddMail(long uid, PlayerMail mail)
    {
        if (string.IsNullOrWhiteSpace(mail.Id)) throw new InvalidDataException("Guild mail requires a stable ID");
        GuildPendingPlayer participant = Participant(uid);
        if (!participant.Mails.Any(value => value.Id == mail.Id))
            participant.Mails.Add(BsonSerializer.Deserialize<PlayerMail>(mail.ToBson()));
    }
    public void Push<T>(long recipientUid, T payload) => Pushes.Add(new() { Uid = recipientUid, Name = typeof(T).Name, Body = MessagePackSerializer.Serialize(payload) });
    public void Broadcast<T>(T payload) { foreach (long uid in Guild.MemberIds) Push(uid, payload); }
}

internal partial class GuildModule
{
    private sealed class MembershipCacheBucket(IMongoCollection<Guild> collection)
    {
        public IMongoCollection<Guild> Collection { get; } = collection;
        public ConcurrentDictionary<long, long?> Entries { get; } = new();
    }

    private static readonly object MembershipCacheLock = new();
    private static MembershipCacheBucket? MembershipCacheState;
    private static long MembershipMutationEpoch;

    private static ConcurrentDictionary<long, long?> ActiveMembershipCache()
    {
        IMongoCollection<Guild> current = Guild.collection;
        MembershipCacheBucket? bucket = Volatile.Read(ref MembershipCacheState);
        if (bucket is not null && ReferenceEquals(bucket.Collection, current))
            return bucket.Entries;

        lock (MembershipCacheLock)
        {
            bucket = MembershipCacheState;
            if (bucket is null || !ReferenceEquals(bucket.Collection, current))
            {
                bucket = new MembershipCacheBucket(current);
                Volatile.Write(ref MembershipCacheState, bucket);
            }
            return bucket.Entries;
        }
    }

    internal static void InvalidateMembershipCache(long? playerId = null)
    {
        Interlocked.Increment(ref MembershipMutationEpoch);
        ConcurrentDictionary<long, long?> cache = ActiveMembershipCache();
        if (playerId is long uid)
            cache.TryRemove(uid, out _);
        else
            cache.Clear();
    }

    internal static void SetMembershipCache(long playerId, long? guildId)
    {
        Interlocked.Increment(ref MembershipMutationEpoch);
        ActiveMembershipCache()[playerId] = guildId;
    }

    private static readonly ConcurrentDictionary<long, byte> DirtyParticipants = new();
    internal static void MarkParticipantDirty(long uid) => DirtyParticipants[uid] = 0;
    internal static bool NeedsRecovery(long uid) => DirtyParticipants.ContainsKey(uid);
    internal static Guild? FindMembership(long uid)
    {
        ConcurrentDictionary<long, long?> cache = ActiveMembershipCache();
        if (cache.TryGetValue(uid, out long? cachedGuildId))
        {
            if (cachedGuildId is null)
                return null;
            Guild? byId = Guild.FindById((uint)cachedGuildId.Value);
            if (byId is { Active: true } && byId.MemberIds.Contains(uid))
                return byId;
            cache.TryRemove(uid, out _);
        }

        long epoch = Volatile.Read(ref MembershipMutationEpoch);
        Guild? guild = Guild.FindByMember(uid);
        guild?.Normalize();
        if (Volatile.Read(ref MembershipMutationEpoch) == epoch)
            cache[uid] = guild is { Active: true } ? guild.Id : null;
        return guild;
    }
    internal static int Rank(Guild guild, long uid) => !guild.MemberIds.Contains(uid) ? 9 : guild.LeaderId == uid ? 1 : guild.Members.GetValueOrDefault(uid)?.Rank ?? 4;
    internal static Guild RequireMembership(Session session, bool allowTourist = false)
    {
        Guild? guild = FindMembership(session.player.PlayerData.Id);
        Require(guild is not null && (allowTourist || Rank(guild, session.player.PlayerData.Id) != 5), 20063029);
        return guild!;
    }
    internal static void RequirePermission(Guild guild, long uid, GuildPermission permission)
    {
        int rank = Rank(guild, uid);
        Require(permission == GuildPermission.TransferLeadership ? rank == 1 : rank is 1 or 2, 20063032);
    }
    internal static DateTimeOffset GameDate(DateTimeOffset now) => now.ToOffset(TimeSpan.FromHours(Setting("GlobalTimeZone")));
    internal static long DailyPeriod(DateTimeOffset now) => (long)Math.Floor((now.ToUnixTimeSeconds() - Setting("DailyResetTimestamp")) / 86400d);
    internal static long WeeklyPeriod(DateTimeOffset now)
    {
        long day = DailyPeriod(now);
        int epochWeekday = (int)DateTimeOffset.UnixEpoch.DayOfWeek;
        int target = Setting("DayOfWeeklyReset") % 7;
        return (long)Math.Floor((day + epochWeekday - target) / 7d);
    }
    internal static DateTimeOffset NextWeeklyReset(DateTimeOffset now)
    {
        long day = DailyPeriod(now);
        do { day++; } while (((day + (int)DateTimeOffset.UnixEpoch.DayOfWeek) % 7 + 7) % 7 != Setting("DayOfWeeklyReset") % 7);
        return DateTimeOffset.FromUnixTimeSeconds(checked(day * 86400 + Setting("DailyResetTimestamp")));
    }
    internal static void Broadcast(Guild guild, object payload)
    {
        byte[] body = MessagePackSerializer.Serialize(payload.GetType(), payload);
        foreach (long uid in guild.MemberIds) Server.Instance.SessionFromUID(uid)?.SendPush(payload.GetType().Name, body);
    }
    static partial void OnMembershipChangedState(long uid);
    internal static void OnMembershipChanged(long uid)
    {
        InvalidateMembershipCache(uid);
        OnMembershipChangedState(uid);
        Session? session = Server.Instance.SessionFromUID(uid);
        if (session is null) return;
        RecoverMembershipProgress(session);
        session.SendPush(BuildLoginData(session));
    }
    private static string RequestKey(Session session, Packet.Request packet) =>
        session.player.GuildState.RequestEpoch + ":" + packet.Name + ":" + Convert.ToHexString(SHA256.HashData(packet.Content ?? []));
    internal static void BeginLogin(Session session)
    {
        lock (MembershipLock)
        {
            RecoverPending(session, false);
            long previous = session.player.GuildState.RequestEpoch;
            session.player.GuildState.RequestEpoch = checked(previous + 1);
            try { session.player.SaveChecked(); }
            catch { session.player.GuildState.RequestEpoch = previous; throw; }
            SynchronizeGuildState(session, session.player.PlayerData.Id, session.player.GuildState);
        }
    }
    internal static void Handle<TRequest, TResponse>(Session session, Packet.Request packet,
        Action<GuildMutation, TRequest, TResponse> action, bool allowTourist = false, int membershipCode = 20063029,
        int fallbackCode = 20063019, int duplicateKeyCode = 20063019, Action? onCommitted = null)
        where TRequest : new() where TResponse : GuildResponse, new() =>
        HandleTarget(session, packet, 0, action, true, allowTourist, membershipCode, fallbackCode, duplicateKeyCode, onCommitted);
    internal static void HandleTarget<TRequest, TResponse>(Session session, Packet.Request packet, uint guildId,
        Action<GuildMutation, TRequest, TResponse> action, bool requireMembership = false, bool allowTourist = false, int membershipCode = 20063029,
        int fallbackCode = 20063019, int duplicateKeyCode = 20063019, Action? onCommitted = null)
        where TRequest : new() where TResponse : GuildResponse, new()
    {
        string key = RequestKey(session, packet);
        byte[] responseBody;
        TResponse response = new();
        bool committed = false;
        lock (MembershipLock)
        {
            try
            {
                RecoverPending(session, false);
                GuildRequestReceipt? receipt = session.player.GuildState.RequestReceipts.LastOrDefault(value => value.RequestId == packet.Id && value.RequestKey == key && value.ResponseName == typeof(TResponse).Name);
                if (receipt is not null) responseBody = receipt.ResponseBody;
                else
                {
                    Guild? guild = guildId == 0 ? FindMembership(session.player.PlayerData.Id) : Guild.FindById(guildId);
                    if (guild?.PendingOperation is not null)
                    {
                        CompletePending(session, guild, false);
                        guild = Guild.FindById(guild.Id);
                    }
                    if (guild is { Active: true })
                    {
                        PrepareManagementTarget(session, guild);
                        guild = Guild.FindById(guild.Id);
                    }
                    Require(guild is { Active: true } && (!requireMembership || (guild.MemberIds.Contains(session.player.PlayerData.Id)
                        && (allowTourist || Rank(guild, session.player.PlayerData.Id) != 5))), membershipCode);
                    GuildMutation mutation = new(session, guild!);
                    PrepareEconomy(mutation);
                    TRequest request = packet.Content is { Length: > 0 } ? packet.Deserialize<TRequest>() : new();
                    action(mutation, request, response);
                    if (response.Code != 0) throw new ServerCodeException("Guild request rejected", response.Code);
                    responseBody = MessagePackSerializer.Serialize(response);
                    mutation.Player(session.player.PlayerData.Id).RequestReceipts.Add(new() { RequestId = packet.Id, RequestKey = key,
                        ResponseName = typeof(TResponse).Name, ResponseBody = responseBody });
                    Persist(mutation, guild!, packet.Id, key, typeof(TResponse).Name, responseBody, true);
                    committed = true;
                }
            }
            catch (Exception exception)
            {
                response.Code = exception is MongoWriteException { WriteError.Category: ServerErrorCategory.DuplicateKey }
                    ? duplicateKeyCode : Failure(exception, fallbackCode);
                responseBody = MessagePackSerializer.Serialize(response);
            }
        }
        session.SendResponse(typeof(TResponse).Name, responseBody, packet.Id);
        if (committed) onCommitted?.Invoke();
    }
    internal static GuildMutation Commit(Session session, Guild guild, Action<GuildMutation> action, bool notify = true) =>
        CommitTarget(session, guild, action, true, notify: notify);
    internal static GuildMutation CommitTarget(Session session, Guild guild, Action<GuildMutation> action, bool requireMembership = false, bool allowTourist = false, bool notify = true)
    {
        lock (MembershipLock)
        {
            RecoverPending(session, false);
            Guild current = Guild.FindById(guild.Id) ?? throw new ServerCodeException("Guild missing", 20063026);
            if (current.PendingOperation is not null) CompletePending(session, current, false);
            current = Guild.FindById(guild.Id)!;
            Require(current.Active && (!requireMembership || (current.MemberIds.Contains(session.player.PlayerData.Id)
                && (allowTourist || Rank(current, session.player.PlayerData.Id) != 5))), 20063029);
            GuildMutation mutation = new(session, current);
            PrepareEconomy(mutation);
            action(mutation);
            Persist(mutation, current, 0, string.Empty, string.Empty, [], notify);
            return mutation;
        }
    }
    private static void Persist(GuildMutation mutation, Guild current, int requestId, string key, string responseName, byte[] responseBody, bool notify)
    {
        mutation.Guild.Normalize();
        // Validate every participant before any durable pending record or debit.
        foreach (GuildPendingPlayer participant in mutation.Participants.Values)
        {
            Session? online = participant.Uid == mutation.ActorSession.player.PlayerData.Id ? mutation.ActorSession : Server.Instance.SessionFromUID(participant.Uid);
            if (AscNet.Common.Database.Player.TryFromPlayerId(participant.Uid) is null)
                throw new ServerCodeException("Guild player missing", 20063033);
            if (participant.Grants.Count == 0) continue;
            Inventory storedInventory = Inventory.collection.Find(value => value.Uid == participant.Uid).FirstOrDefault()
                ?? throw new ServerCodeException("Guild inventory missing", 20063033);
            Inventory inventory = online?.inventory ?? storedInventory;
            if (Character.collection.Find(value => value.Uid == participant.Uid).FirstOrDefault() is null
                || Stage.collection.Find(value => value.Uid == participant.Uid).FirstOrDefault() is null)
                throw new ServerCodeException("Guild participant documents missing", 20063033);
            foreach (IGrouping<int, KeyValuePair<int, int>> costs in participant.Grants
                .Where(grant => !inventory.AppliedRewardClaims.Contains(grant.ClaimKey)).SelectMany(grant => grant.Costs)
                .GroupBy(cost => Inventory.IsBlackCard(cost.Key) ? Inventory.FreeGem : cost.Key))
                Require(costs.All(cost => cost.Value > 0 && Inventory.IsValidClientItemId(cost.Key))
                    && costs.Sum(cost => (long)cost.Value) <= inventory.SpendableCount(costs.Key), 20063018);
        }
        MarkParticipantDirty(mutation.ActorSession.player.PlayerData.Id);
        foreach (long participantUid in mutation.Participants.Keys)
            MarkParticipantDirty(participantUid);
        current.PendingOperation = new() { Id = mutation.OperationId, ActorId = mutation.ActorSession.player.PlayerData.Id,
            RequestId = requestId, RequestKey = key, ResponseName = responseName, ResponseBody = responseBody,
            GuildState = mutation.Guild.ToBson(), Players = mutation.Participants.Values.ToList(), Pushes = mutation.Pushes };
        current.SaveChecked();
        CompletePending(mutation.ActorSession, current, notify, mutation.P2PSystemChats);
    }
    private static void RecoverPending(Session session, bool notify)
    {
        session.player.GuildState ??= new();
        long uid = session.player.PlayerData.Id;
        foreach (Guild guild in Guild.FindPendingByParticipant(uid)) CompletePending(session, guild, notify);
        foreach (Guild guild in Guild.FindPendingMembershipChanges(uid)) CompleteMembershipChanges(guild);
        DirtyParticipants.TryRemove(uid, out _);
    }
    internal static void RecoverParticipant(Session actor, long uid)
    {
        List<Guild> pendingOps = Guild.FindPendingByParticipant(uid);
        foreach (Guild guild in pendingOps) CompletePending(actor, guild, false);
        List<Guild> pendingChanges = Guild.FindPendingMembershipChanges(uid);
        foreach (Guild guild in pendingChanges) CompleteMembershipChanges(guild);
        if (pendingOps.Count > 0 || pendingChanges.Count > 0)
            InvalidateMembershipCache(uid);
        DirtyParticipants.TryRemove(uid, out _);
    }
    private static void CompleteMembershipChanges(Guild guild)
    {
        foreach (long uid in guild.PendingMembershipChanges.ToArray())
        {
            InvalidateMembershipCache(uid);
            Player? persisted = Player.TryFromPlayerId(uid);
            if (persisted is not null) SynchronizeGuildState(null, uid, persisted.GuildState ?? new());
            OnMembershipChangedState(uid);
            persisted = Player.TryFromPlayerId(uid);
            if (persisted is not null) SynchronizeGuildState(null, uid, persisted.GuildState ?? new());
            foreach (Session online in Server.Instance.Sessions.Values.Where(value => value.player?.PlayerData.Id == uid && value.GuildIdentityReady))
            {
                RecoverMembershipProgress(online);
                online.SendPush(BuildLoginData(online));
                P2P.P2PBridge.SyncLocalProfile(online);
            }
            UpdateResult acknowledged = Guild.collection.UpdateOne(value => value.Id == guild.Id,
                Builders<Guild>.Update.Pull(value => value.PendingMembershipChanges, uid).Inc(value => value.Version, 1));
            if (!acknowledged.IsAcknowledged || acknowledged.MatchedCount != 1)
                throw new InvalidOperationException("Guild membership cleanup acknowledgement failed");
        }
    }
    internal static void SynchronizeGuildState(Session? actor, long uid, GuildPlayerState state)
    {
        byte[] frozen = state.ToBson();
        foreach (Session session in Server.Instance.Sessions.Values.Where(value => value.player?.PlayerData.Id == uid)
            .Append(actor).OfType<Session>().Distinct())
        {
            if (session.player?.PlayerData.Id == uid)
                session.player.GuildState = BsonSerializer.Deserialize<GuildPlayerState>(frozen);
        }
    }
    private static bool HasDormRoomChanged(Guild a, Guild b)
    {
        a.DormRooms.TryGetValue(1, out GuildDormRoomState? ra);
        b.DormRooms.TryGetValue(1, out GuildDormRoomState? rb);
        if (ra is null && rb is null) return false;
        if (ra is null || rb is null) return true;
        return ra.ThemeId != rb.ThemeId || !ra.BgmIds.SequenceEqual(rb.BgmIds);
    }

    private static bool HasMemberStatsChanged(Guild a, Guild b)
    {
        if (a.ContributionDays.Values.Sum(v => (long)v) != b.ContributionDays.Values.Sum(v => (long)v)) return true;
        if (a.MemberContributionDays.Count != b.MemberContributionDays.Count
            || a.MemberContributionDays.Sum(x => (long)x.Count) != b.MemberContributionDays.Sum(x => (long)x.Count)) return true;
        foreach (long uid in b.MemberIds)
        {
            a.Members.TryGetValue(uid, out GuildMemberState? ma);
            b.Members.TryGetValue(uid, out GuildMemberState? mb);
            if (ma is null || mb is null) continue;
            if (ma.ActiveContribute != mb.ActiveContribute
                || ma.TotalContribute != mb.TotalContribute
                || ma.WeekContribute != mb.WeekContribute
                || ma.Popularity != mb.Popularity)
                return true;
        }
        return false;
    }

    private static bool HasP2PMembersChanged(Guild a, Guild b)
    {
        if (a.P2PMembers.Count != b.P2PMembers.Count) return true;
        for (int i = 0; i < a.P2PMembers.Count; i++)
        {
            GuildP2PMember ma = a.P2PMembers[i], mb = b.P2PMembers[i];
            if (!string.Equals(ma.PeerId, mb.PeerId, StringComparison.Ordinal) || ma.Rank != mb.Rank)
                return true;
        }
        return false;
    }

    private static void CompletePending(Session actor, Guild current, bool notify, List<NotifyChatMessage>? p2pSystemChats = null)
    {
        GuildPendingOperation pending = current.PendingOperation ?? throw new InvalidOperationException("No pending guild operation");
        Guild outcome = BsonSerializer.Deserialize<Guild>(pending.GuildState);
        List<(Session Session, RewardApplicationResult Rewards)> rewards = [];
        foreach (GuildPendingPlayer participant in pending.Players.OrderBy(value => value.Uid))
        {
            lock (Session.GetPlayerOperationLock(participant.Uid))
            {
                Session? online = participant.Uid == actor.player.PlayerData.Id ? actor : Server.Instance.SessionFromUID(participant.Uid);
                Player persistedPlayer = AscNet.Common.Database.Player.TryFromPlayerId(participant.Uid)
                    ?? throw new InvalidDataException("Pending guild participant disappeared");
                Player targetPlayer = online?.player ?? persistedPlayer;
                GuildPlayerState persistedState = persistedPlayer.GuildState ?? new();
                SynchronizeGuildState(actor, participant.Uid, persistedState);
                targetPlayer.GuildState = BsonSerializer.Deserialize<GuildPlayerState>(persistedState.ToBson());
                if (persistedState.AppliedOperationIds.Contains(pending.Id)) continue;
                List<RewardGrant> grants = participant.Grants.Where(grant => grant.Goods.Any(goods => goods.Count > 0) || grant.Costs.Count > 0)
                    .Select(grant => new RewardGrant(grant.ClaimKey, grant.Goods.Select((goods, index) => new RewardGoodsTable {
                        Id = goods.Id, TemplateId = goods.TemplateId, Count = goods.Count,
                        Params = index < grant.GoodsParams.Count ? grant.GoodsParams[index].ToList() : [] })
                        .Where(goods => goods.Count > 0).ToList(), grant.Costs)).ToList();
                RewardApplicationResult result;
                if (grants.Count > 0)
                {
                    using TcpClient? offlineClient = online is null ? new TcpClient() : null;
                    Session target = online ?? new Session($"guild-recovery:{participant.Uid}", offlineClient!);
                    if (online is null)
                    {
                        Inventory targetInventory = Inventory.collection.Find(value => value.Uid == participant.Uid).FirstOrDefault() ?? throw new InvalidDataException("Pending guild inventory disappeared");
                        Character targetCharacter = Character.collection.Find(value => value.Uid == participant.Uid).FirstOrDefault() ?? throw new InvalidDataException("Pending guild characters disappeared");
                        Stage targetStage = Stage.collection.Find(value => value.Uid == participant.Uid).FirstOrDefault() ?? throw new InvalidDataException("Pending guild stages disappeared");
                        target.Authenticate(persistedPlayer, targetCharacter, targetStage, targetInventory);
                    }
                    result = RewardHandler.ApplyRewardsOnceAndPersist(grants, target);
                }
                else
                {
                    result = new();
                }
                GuildPlayerState previousState = targetPlayer.GuildState;
                List<int> previousTasks = targetPlayer.MissionProgress.ClaimedTaskIds;
                List<PlayerMail> previousMails = targetPlayer.Mails;
                Dictionary<int, int> previousCounters = targetPlayer.MissionProgress.ConditionCounters;
                Dictionary<int, int> counters = new(previousCounters);
                foreach ((int conditionId, int amount) in participant.ConditionCounters)
                    counters[conditionId] = checked(counters.GetValueOrDefault(conditionId) + amount);
                GuildPlayerState state = BsonSerializer.Deserialize<GuildPlayerState>(participant.State.ToBson());
                state.RequestEpoch = Math.Max(state.RequestEpoch, previousState.RequestEpoch);
                state.AppliedOperationIds.UnionWith(previousState.AppliedOperationIds);
                state.AppliedOperationIds.Add(pending.Id);
                state.AppliedRewardClaims.UnionWith(previousState.AppliedRewardClaims);
                foreach (GuildRequestReceipt receipt in previousState.RequestReceipts)
                    if (!state.RequestReceipts.Any(value => value.RequestId == receipt.RequestId && value.RequestKey == receipt.RequestKey && value.ResponseName == receipt.ResponseName))
                        state.RequestReceipts.Add(receipt);
                targetPlayer.GuildState = state;
                targetPlayer.MissionProgress.ClaimedTaskIds = previousTasks.Concat(participant.ClaimedTasks).Distinct().ToList();
                targetPlayer.MissionProgress.ConditionCounters = counters;
                targetPlayer.Mails = previousMails.Concat(participant.Mails
                    .Where(mail => !previousMails.Any(value => value.Id == mail.Id) && !targetPlayer.MailExpireIds.Contains(mail.Id))
                    .Select(mail => BsonSerializer.Deserialize<PlayerMail>(mail.ToBson()))).ToList();
                try { targetPlayer.SaveChecked(); }
                catch
                {
                    targetPlayer.GuildState = previousState;
                    targetPlayer.MissionProgress.ClaimedTaskIds = previousTasks;
                    targetPlayer.MissionProgress.ConditionCounters = previousCounters;
                    targetPlayer.Mails = previousMails;
                    throw;
                }
                SynchronizeGuildState(actor, participant.Uid, state);
                if (online is not null) rewards.Add((online, result));
            }
        }
        outcome.Version = current.Version;
        outcome.PendingOperation = null;
        outcome.PendingMembershipChanges = outcome.PendingMembershipChanges
            .Union(current.PendingMembershipChanges)
            .Union(current.MemberIds.Union(outcome.MemberIds).Where(uid => current.Active != outcome.Active || Rank(current, uid) != Rank(outcome, uid))).ToList();
        foreach (long uid in outcome.PendingMembershipChanges)
            MarkParticipantDirty(uid);
        outcome.SaveChecked();
        if (outcome.Active)
        {
            foreach (long uid in outcome.MemberIds) SetMembershipCache(uid, outcome.Id);
            foreach (long uid in current.MemberIds)
                if (!outcome.MemberIds.Contains(uid)) SetMembershipCache(uid, null);
        }
        else
        {
            foreach (long uid in current.MemberIds.Union(outcome.MemberIds)) SetMembershipCache(uid, null);
        }
        CompleteMembershipChanges(outcome);
        DirtyParticipants.TryRemove(pending.ActorId, out _);
        foreach (GuildPendingPlayer participant in pending.Players)
            DirtyParticipants.TryRemove(participant.Uid, out _);
        foreach (long uid in outcome.PendingMembershipChanges)
            DirtyParticipants.TryRemove(uid, out _);
        if (!string.Equals(current.Name, outcome.Name, StringComparison.Ordinal))
        {
            foreach (long memberId in outcome.MemberIds)
            {
                Session? memberSession = memberId == actor.player.PlayerData.Id ? actor : Server.Instance.SessionFromUID(memberId);
                if (memberSession?.player is not null)
                    P2P.P2PBridge.SyncLocalProfile(memberSession);
            }
        }
        bool memberStatsChanged = HasMemberStatsChanged(current, outcome);
        bool p2pStateChanged = current.Active != outcome.Active
            || current.IconId != outcome.IconId
            || current.Level != outcome.Level
            || current.Option != outcome.Option
            || current.MinLevel != outcome.MinLevel
            || current.MemberIds.Count != outcome.MemberIds.Count
            || !string.Equals(current.Name, outcome.Name, StringComparison.Ordinal)
            || !string.Equals(current.Declaration, outcome.Declaration, StringComparison.Ordinal)
            || !string.Equals(current.Notice, outcome.Notice, StringComparison.Ordinal)
            || !string.Equals(current.RankNames, outcome.RankNames, StringComparison.Ordinal)
            || current.LeaderId != outcome.LeaderId
            || current.ContributeLeft != outcome.ContributeLeft
            || current.Build != outcome.Build
            || current.GiftContribute != outcome.GiftContribute
            || current.TalentPointFromBuild != outcome.TalentPointFromBuild
            || current.News.Count != outcome.News.Count
            || (outcome.News.Count > 0 && current.News.Count > 0 && current.News[^1].Id != outcome.News[^1].Id)
            || current.DormThemes.Count != outcome.DormThemes.Count
            || current.DormBgms.Count != outcome.DormBgms.Count
            || current.HeadPortraits.Count != outcome.HeadPortraits.Count
            || HasDormRoomChanged(current, outcome)
            || memberStatsChanged
            || HasP2PMembersChanged(current, outcome)
            || current.MemberIds.Intersect(outcome.MemberIds).Any(uid => Rank(current, uid) != Rank(outcome, uid));
        if (notify && outcome.Active)
        {
            if (!outcome.IsP2PShadow)
            {
                if (p2pSystemChats is { Count: > 0 })
                {
                    string guildKey = GetP2PGuildKey(outcome);
                    if (!string.IsNullOrEmpty(guildKey))
                        foreach (NotifyChatMessage sysChat in p2pSystemChats)
                            P2P.P2PBridge.PublishGuildSystemChat(guildKey, sysChat);
                }
                if (p2pStateChanged)
                    SyncGuildToP2P(outcome);
            }
            else if (memberStatsChanged)
            {
                PublishShadowMemberStats(actor, outcome);
            }
        }
        if (!notify) return;
        foreach ((Session session, RewardApplicationResult result) in rewards) result.SendPushes(session);
        foreach (GuildPendingPush push in pending.Pushes)
            (push.Uid == actor.player.PlayerData.Id ? actor : Server.Instance.SessionFromUID(push.Uid))?.SendPush(push.Name, push.Body);
    }
}
