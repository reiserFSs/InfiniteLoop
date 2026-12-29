using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using MessagePack;
using MongoDB.Driver;

namespace AscNet.GameServer.Handlers;

[MessagePackObject(true)] public class GuildRecruitRequest { public long PlayId { get; set; } }
[MessagePackObject(true)] public class GuildRecruitResponse : GuildResponse { }
[MessagePackObject(true)] public class GuildListRecruitResponse : GuildResponse { public List<GuildRecruitPlayerData> Data { get; set; } = []; }
[MessagePackObject(true)] public class GuildAckRecruitRequest { public int GuildId { get; set; } public bool IsAgree { get; set; } }
[MessagePackObject(true)] public class GuildAckRecruitResponse : GuildResponse { }
[MessagePackObject(true)] public class GuildTouristRequest { public int GuildId { get; set; } }
[MessagePackObject(true)] public class GuildTouristResponse : GuildResponse { }
[MessagePackObject(true)] public class GuildQuitTouristResponse : GuildResponse { }
[MessagePackObject(true)] public class GuildQuitResponse : GuildResponse { }
[MessagePackObject(true)] public class GuildKickMemberRequest { public long OtherId { get; set; } }
[MessagePackObject(true)] public class GuildKickMemberResponse : GuildResponse { }
[MessagePackObject(true)] public class GuildChangeRankRequest { public long PlayerId { get; set; } public int NewRank { get; set; } }
[MessagePackObject(true)] public class GuildChangeRankResponse : GuildResponse { }
[MessagePackObject(true)] public class GuildImpeachResponse : GuildResponse { }
[MessagePackObject(true)] public class NotifyGuildImpeach { public int State { get; set; } }
[MessagePackObject(true)] public class GuildRecruitPlayerData
{
    public long PlayerId { get; set; }
    public string PlayerName { get; set; } = string.Empty;
    public int Level { get; set; }
    public uint HeadPortraitId { get; set; }
    public uint HeadFrameId { get; set; }
    public long GuildCoin { get; set; }
    public long LastLoginTime { get; set; }
    public int OnlineFlag { get; set; }
    public uint GuildId { get; set; }
    public string GuildName { get; set; } = string.Empty;
}

internal partial class GuildModule
{
    internal static void Admit(GuildMutation mutation, long uid, int rank = 4)
    {
        Guild guild = mutation.Guild;
        Guild? existing = FindMembership(uid);
        Require(existing is null || existing.Id == guild.Id, 20063033);
        Require(Player.TryFromPlayerId(uid) is not null, 20063222);
        Require(rank is 4 or 5, 20063085);
        int oldRank = Rank(guild, uid);
        if (oldRank == rank) return;
        if (rank == 4)
        {
            Require(mutation.Player(uid).JoinCdEnd <= Now, 20063171);
            Require(guild.MemberIds.Count(id => Rank(guild, id) != 5) < Level(guild).Capacity, 20063035);
        }
        else Require(guild.MemberIds.Count(id => Rank(guild, id) == 5) < Level(guild).PositionNum[2], 20063143);
        if (!guild.MemberIds.Contains(uid)) guild.MemberIds.Add(uid);
        guild.Members[uid] = new GuildMemberState { Rank = rank, JoinedAt = Now };
        guild.Applications.RemoveAll(application => application.PlayerId == uid);
        guild.Invites.RemoveAll(invite => invite.PlayerId == uid);
        if (rank == 5) guild.TouristExpiresAt[uid] = checked(Now + Setting("GuildTouristDuration") * 3600L);
        else guild.TouristExpiresAt.Remove(uid);
        AddNews(mutation, 1013, Player.TryFromPlayerId(uid)!.PlayerData.Name);
        mutation.Broadcast(new NotifyGuildEvent { Type = 12, Value = checked((uint)guild.MemberIds.Count(id => Rank(guild, id) != 5)) });
    }

    internal static void RemoveMember(GuildMutation mutation, long uid)
    {
        Guild guild = mutation.Guild;
        if (!guild.MemberIds.Remove(uid)) return;
        guild.Members.Remove(uid);
        guild.TouristExpiresAt.Remove(uid);
        guild.Applications.RemoveAll(application => application.PlayerId == uid);
        guild.Invites.RemoveAll(invite => invite.PlayerId == uid || invite.InviterId == uid);
        guild.ImpeachPetitioners.Remove(uid);
        if (Player.TryFromPlayerId(uid) is { } player) AddNews(mutation, 1014, player.PlayerData.Name);
        foreach (long memberUid in guild.MemberIds)
            if (IsOnline(memberUid) || memberUid == mutation.ActorSession.player.PlayerData.Id)
                mutation.Push(memberUid, BuildLoginData(guild, memberUid));
    }

    static partial void OnMembershipChangedState(long uid)
    {
        // Atomic pull updates cannot replace another guild's concurrently staged state.
        Guild.collection.UpdateMany(guild => guild.Active,
            Builders<Guild>.Update.PullFilter(guild => guild.Applications, application => application.PlayerId == uid)
                .PullFilter(guild => guild.Invites, invite => invite.PlayerId == uid));
        GuildDormModule.OnMembershipChanged(uid);
        GuildBossModule.OnMembershipChanged(uid);
        GuildWarModule.OnMembershipChanged(uid);
    }

    private static GuildRecruitPlayerData RecruitPlayer(Player player, long guildCoin, uint guildId = 0, string guildName = "") => new()
    {
        PlayerId = player.PlayerData.Id, PlayerName = player.PlayerData.Name,
        Level = checked((int)player.PlayerData.Level), HeadPortraitId = checked((uint)player.PlayerData.CurrHeadPortraitId),
        HeadFrameId = checked((uint)player.PlayerData.CurrHeadFrameId), LastLoginTime = player.PlayerData.LastLoginTime,
        GuildCoin = guildCoin,
        OnlineFlag = IsOnline(player.PlayerData.Id) ? 1 : 0, GuildId = guildId, GuildName = guildName
    };

    [RequestPacketHandler("GuildRecruitRequest")]
    public static void GuildRecruitRequestHandler(Session session, Packet.Request packet)
    {
        (string TargetPeerId, P2P.P2PGuildSummary Summary, P2P.P2PPeerProfile Inviter)? p2pInvite = null;
        Handle<GuildRecruitRequest, GuildRecruitResponse>(session, packet, (mutation, request, response) =>
        {
            Guild guild = mutation.Guild;
            long uid = session.player.PlayerData.Id;
            Require(!guild.IsP2PShadow, 20063159);
            Require(Rank(guild, uid) is 1 or 2, 20063159);
            Player? target = Player.TryFromPlayerId(request.PlayId);
            if (target is null && request.PlayId > 0 && request.PlayId <= uint.MaxValue
                && P2P.P2PBridge.TryGetPeerRecord((uint)request.PlayId, out P2P.P2PPeerRecord? remotePeer))
            {
                Require(request.PlayId != uid, 20063161);
                Require(!session.player.Social.Blocked.ContainsKey(remotePeer.Uid), 20063161);
                Require(!guild.P2PMembers.Any(m => string.Equals(m.PeerId, remotePeer.PeerId, StringComparison.Ordinal)), 20063160);
                Require(string.IsNullOrWhiteSpace(remotePeer.Profile?.GuildName), 20063160);
                int remoteLevel = Math.Max(1, remotePeer.Profile?.Level ?? 1);
                Require(remoteLevel >= Math.Max(guild.MinLevel, Setting("GuildPlayerRecommendLevel")), 20063161);
                long now = Now;
                guild.Invites.RemoveAll(invite => invite.ExpiresAt <= now);
                guild.P2PInvites.RemoveAll(invite => invite.ExpiresAt <= now);
                Require(!guild.P2PInvites.Any(invite => string.Equals(invite.PeerId, remotePeer.PeerId, StringComparison.Ordinal)), 20063162);
                Require(guild.Invites.Count + guild.P2PInvites.Count < Setting("GuildRecruitGuildMaxCount"), 20063163);
                long p2pPeriod = DailyPeriod(DateTimeOffset.UtcNow);
                if (guild.RecruitPeriod != p2pPeriod) { guild.RecruitPeriod = p2pPeriod; guild.RecruitCount = 0; }
                Require(guild.RecruitCount < Setting("GuildRecruitGuildDailyCount"), 20063236);
                guild.P2PInvites.Add(new GuildP2PInvite
                {
                    PeerId = remotePeer.PeerId,
                    Uid = remotePeer.Uid,
                    InviterId = uid,
                    CreatedAt = now,
                    ExpiresAt = checked(now + Setting("GuildRecruitTimeout") * 3600L)
                });
                guild.RecruitCount++;
                p2pInvite = (remotePeer.PeerId, BuildP2PSummary(guild), P2P.P2PBridge.BuildLocalProfile(session));
                return;
            }
            Require(target is not null && request.PlayId != uid, 20063161);
            Require(FindMembership(request.PlayId) is null, 20063160);
            Require(target!.PlayerData.Level >= Math.Max(guild.MinLevel, Setting("GuildPlayerRecommendLevel")), 20063161);
            guild.Invites.RemoveAll(invite => invite.ExpiresAt <= Now);
            guild.P2PInvites.RemoveAll(invite => invite.ExpiresAt <= Now);
            Require(!guild.Invites.Any(invite => invite.PlayerId == request.PlayId), 20063162);
            Require(guild.Invites.Count + guild.P2PInvites.Count < Setting("GuildRecruitGuildMaxCount"), 20063163);
            long period = DailyPeriod(DateTimeOffset.UtcNow);
            if (guild.RecruitPeriod != period) { guild.RecruitPeriod = period; guild.RecruitCount = 0; }
            Require(guild.RecruitCount < Setting("GuildRecruitGuildDailyCount"), 20063236);
            Require(Guild.AllActive().Sum(value => value.Invites.Count(invite => invite.PlayerId == request.PlayId && invite.ExpiresAt > Now)) < Setting("GuildRecruitPlayerMaxCount"), 20063163);
            guild.Invites.Add(new GuildInvite { PlayerId = request.PlayId, InviterId = uid, CreatedAt = Now, ExpiresAt = checked(Now + Setting("GuildRecruitTimeout") * 3600L) });
            guild.RecruitCount++;
            mutation.Push(request.PlayId, new NotifyGuildEvent { Type = 13, Value = 1 });
        }, membershipCode: 20063155, fallbackCode: 20063156, onCommitted: () =>
        {
            if (p2pInvite is { } inv)
                P2P.P2PBridge.SendGuildInvite(inv.TargetPeerId, inv.Summary, inv.Inviter);
        });
    }

    [RequestPacketHandler("GuildListRecruitRequest")]
    public static void GuildListRecruitRequestHandler(Session session, Packet.Request packet)
    {
        GuildListRecruitResponse response = new();
        try
        {
            List<(uint GuildId, string GuildName, long InviterId)> invites = [];
            long now;
            lock (MembershipLock)
            {
                long uid = session.player.PlayerData.Id;
                now = Now;
                Require(FindMembership(uid) is null, 20063164);
                foreach (Guild guild in Guild.AllActive())
                    foreach (GuildInvite invite in guild.Invites.Where(invite => invite.PlayerId == uid && invite.ExpiresAt > now))
                        invites.Add((guild.Id, guild.Name, invite.InviterId));
            }
            if (invites.Count > 0)
            {
                (Dictionary<long, Player> inviters, Dictionary<long, long> guildCoins) =
                    FetchPlayersAndGuildCoins(invites.Select(invite => invite.InviterId).Distinct().ToArray());
                foreach ((uint guildId, string guildName, long inviterId) in invites)
                    if (inviters.TryGetValue(inviterId, out Player? inviter))
                        response.Data.Add(RecruitPlayer(inviter, guildCoins.GetValueOrDefault(inviter.PlayerData.Id), guildId, guildName));
            }
            foreach (P2P.P2PGuildInviteRecord inv in P2P.P2PBridge.SnapshotInboundGuildInvites(now))
            {
                if (session.player.Social.Blocked.ContainsKey(inv.InviterUid))
                    continue;
                P2P.P2PPeerProfile? prof = inv.InviterProfile;
                response.Data.Add(new GuildRecruitPlayerData
                {
                    PlayerId = inv.InviterUid,
                    PlayerName = P2P.P2PBridge.DisplayName(inv.HostPeerId, prof),
                    Level = Math.Max(1, prof?.Level ?? 1),
                    HeadPortraitId = prof?.HeadPortraitId > 0 ? prof.HeadPortraitId : P2P.P2PBridge.DefaultHeadPortraitId,
                    HeadFrameId = prof?.HeadFrameId > 0 ? prof.HeadFrameId : (uint)P2P.P2PBridge.DefaultHeadFrameId,
                    LastLoginTime = inv.CreatedAt,
                    OnlineFlag = P2P.P2PBridge.TryGetPeerRecord(inv.InviterUid, out P2P.P2PPeerRecord? peer) && peer.Online ? 1 : 0,
                    GuildId = inv.GuildId,
                    GuildName = inv.GuildName
                });
            }
        }
        catch (Exception exception) { response.Code = Failure(exception, 20063165); }
        session.SendResponse(response, packet.Id);
    }

    [RequestPacketHandler("GuildAckRecruitRequest")]
    public static void GuildAckRecruitRequestHandler(Session session, Packet.Request packet)
    {
        GuildAckRecruitRequest request = packet.Deserialize<GuildAckRecruitRequest>();
        if (request.GuildId <= 0) { session.SendResponse(new GuildAckRecruitResponse { Code = 20063168 }, packet.Id); return; }
        long now = Now;
        if (P2P.P2PBridge.TryGetInboundGuildInvite((uint)request.GuildId, now, out P2P.P2PGuildInviteRecord? remoteInvite))
        {
            long uid = session.player.PlayerData.Id;
            if (FindMembership(uid) is not null)
            {
                session.SendResponse(new GuildAckRecruitResponse { Code = 20063166 }, packet.Id);
                return;
            }
            if (!request.IsAgree)
            {
                P2P.P2PBridge.RemoveInboundGuildInvite(remoteInvite.GuildKey);
                P2P.P2PBridge.SendGuildInviteDecline(remoteInvite.HostPeerId, remoteInvite.GuildKey, P2P.P2PBridge.BuildLocalProfile(session));
                session.SendResponse(new GuildAckRecruitResponse { Code = 0 }, packet.Id);
                return;
            }
            if (session.player.GuildState.JoinCdEnd > now)
            {
                session.SendResponse(new GuildAckRecruitResponse { Code = 20063171 }, packet.Id);
                return;
            }
            if (session.player.PlayerData.Level < remoteInvite.MinLevel)
            {
                session.SendResponse(new GuildAckRecruitResponse { Code = 20063038 }, packet.Id);
                return;
            }
            bool gotReply = P2P.P2PBridge.TryAcceptGuildInvite(uid, remoteInvite.HostPeerId, remoteInvite.GuildKey, P2P.P2PBridge.BuildLocalProfile(session), out bool approved, out P2P.P2PGuildSnapshot? snapshot);
            if (!gotReply || !approved || snapshot is null)
            {
                if (gotReply && !approved)
                {
                    P2P.P2PBridge.ConsumeOutboundGuildApply(remoteInvite.HostPeerId, remoteInvite.GuildKey, out _);
                    P2P.P2PBridge.RemoveInboundGuildInvite(remoteInvite.GuildKey);
                }
                session.SendResponse(new GuildAckRecruitResponse { Code = 20063169 }, packet.Id);
                return;
            }
            bool failedCollision;
            bool applied;
            string[] bootstrapPeers = [];
            Guild? joinedShadow = null;
            lock (MembershipLock)
            {
                applied = ApplyP2PShadowGuildLocked(uid, remoteInvite.HostPeerId, remoteInvite.GuildKey, snapshot, out failedCollision);
                if (applied && !failedCollision)
                {
                    joinedShadow = FindMembership(uid);
                    if (joinedShadow is not null)
                        bootstrapPeers = CollectGuildBootstrapPeers(joinedShadow).ToArray();
                }
                P2P.P2PBridge.ConsumeOutboundGuildApply(remoteInvite.HostPeerId, remoteInvite.GuildKey, out _);
            }
            P2P.P2PBridge.RemoveInboundGuildInvite(remoteInvite.GuildKey);
            if (!applied || failedCollision)
            {
                P2P.P2PBridge.SendGuildLeave(remoteInvite.HostPeerId, remoteInvite.GuildKey);
                session.SendResponse(new GuildAckRecruitResponse { Code = 20063167 }, packet.Id);
                return;
            }
            P2P.P2PBridge.JoinGuild(remoteInvite.GuildKey, bootstrapPeers);
            P2P.P2PBridge.SyncLocalProfile(session);
            if (joinedShadow is not null)
                PublishShadowMemberStats(session, joinedShadow);
            session.SendResponse(new GuildAckRecruitResponse { Code = 0 }, packet.Id);
            return;
        }
        HandleTarget<GuildAckRecruitRequest, GuildAckRecruitResponse>(session, packet, request.GuildId > 0 ? (uint)request.GuildId : 0, (mutation, value, response) =>
        {
            long uid = session.player.PlayerData.Id;
            Guild? membership = FindMembership(uid);
            if (value.IsAgree && membership?.Id == mutation.Guild.Id && Rank(mutation.Guild, uid) != 5) return;
            Require(membership is null, 20063166);
            Require(mutation.Guild.Invites.Any(invite => invite.PlayerId == uid && invite.ExpiresAt > Now), 20063169);
            if (value.IsAgree)
            {
                Require(mutation.Player(uid).JoinCdEnd <= Now, 20063171);
                Require(session.player.PlayerData.Level >= mutation.Guild.MinLevel, 20063038);
                Require(mutation.Guild.MemberIds.Count(id => Rank(mutation.Guild, id) != 5) < Level(mutation.Guild).Capacity, 20063170);
                Admit(mutation, uid);
            }
            else mutation.Guild.Invites.RemoveAll(invite => invite.PlayerId == uid);
        }, membershipCode: 20063168, fallbackCode: 20063167);
    }

    [RequestPacketHandler("GuildTouristRequest")]
    public static void GuildTouristRequestHandler(Session session, Packet.Request packet)
    {
        GuildTouristRequest request = packet.Deserialize<GuildTouristRequest>();
        if (request.GuildId <= 0) { session.SendResponse(new GuildTouristResponse { Code = 20063141 }, packet.Id); return; }
        HandleTarget<GuildTouristRequest, GuildTouristResponse>(session, packet, request.GuildId > 0 ? (uint)request.GuildId : 0, (mutation, value, response) =>
        {
            long uid = session.player.PlayerData.Id;
            Guild? membership = FindMembership(uid);
            if (membership?.Id == mutation.Guild.Id && Rank(mutation.Guild, uid) == 5) return;
            Require(membership is null, 20063139);
            Require(GuildOpen(session), 20063038);
            Admit(mutation, uid, 5);
        }, membershipCode: 20063141, fallbackCode: 20063142);
    }

    [RequestPacketHandler("GuildQuitTouristRequest")]
    public static void GuildQuitTouristRequestHandler(Session session, Packet.Request packet) =>
        Handle<GuildEmptyRequest, GuildQuitTouristResponse>(session, packet, (mutation, request, response) =>
        {
            long uid = session.player.PlayerData.Id;
            Require(Rank(mutation.Guild, uid) == 5, 20063145);
            RemoveMember(mutation, uid);
        }, allowTourist: true, membershipCode: 20063144, fallbackCode: 20063145);

    [RequestPacketHandler("GuildQuitRequest")]
    public static void GuildQuitRequestHandler(Session session, Packet.Request packet)
    {
        (string HostPeerId, string GuildKey)? leaveRemote = null;
        string? disbandedGuildKey = null;
        Handle<GuildEmptyRequest, GuildQuitResponse>(session, packet, (mutation, request, response) =>
        {
            long uid = session.player.PlayerData.Id;
            Guild guild = mutation.Guild;
            if (guild.IsP2PShadow)
            {
                mutation.Player(uid).JoinCdEnd = checked(Now + Setting("GuildEnterCd") * 3600L);
                string hostPeer = guild.P2PHostPeerId;
                string gk = guild.P2PGuildKey;
                RemoveMember(mutation, uid);
                if (guild.MemberIds.Count == 0)
                {
                    guild.Active = false;
                    guild.P2PMembers.Clear();
                }
                leaveRemote = (hostPeer, gk);
                return;
            }
            Require(uid != guild.LeaderId || TotalRegularMemberCount(guild) == 1, 20063097);
            mutation.Player(uid).JoinCdEnd = checked(Now + Setting("GuildEnterCd") * 3600L);
            if (guild.LeaderId == uid)
            {
                disbandedGuildKey = GetP2PGuildKey(guild);
                foreach (long member in guild.MemberIds.ToArray()) RemoveMember(mutation, member);
                guild.P2PMembers.Clear();
                guild.P2PApplications.Clear();
                guild.Active = false;
                guild.CreationReserved = false;
                guild.LeaderId = 0;
                guild.Applications.Clear();
                guild.Invites.Clear();
                ClearImpeachment(guild);
            }
            else RemoveMember(mutation, uid);
        }, membershipCode: 20063094, fallbackCode: 20063098, onCommitted: () =>
        {
            if (leaveRemote is { } lr)
            {
                P2P.P2PBridge.SendGuildLeave(lr.HostPeerId, lr.GuildKey);
                P2P.P2PBridge.LeaveGuild(lr.GuildKey);
            }
            if (!string.IsNullOrEmpty(disbandedGuildKey))
                P2P.P2PBridge.PublishGuildDisband(disbandedGuildKey);
        });
    }

    [RequestPacketHandler("GuildKickMemberRequest")]
    public static void GuildKickMemberRequestHandler(Session session, Packet.Request packet)
    {
        (string PeerId, string GuildKey)? kickRemote = null;
        Handle<GuildKickMemberRequest, GuildKickMemberResponse>(session, packet, (mutation, request, response) =>
        {
            long uid = session.player.PlayerData.Id;
            Guild guild = mutation.Guild;
            Require(!guild.IsP2PShadow, 20063103);
            Require(uid != request.OtherId, 20063101);
            Require(Rank(guild, uid) is 1 or 2, 20063103);
            if (request.OtherId is > 0 and <= uint.MaxValue
                && P2P.P2PBridge.IsSyntheticPeerUid((uint)request.OtherId)
                && !guild.MemberIds.Contains(request.OtherId)
                && guild.P2PMembers.Any(m => m.Uid == (uint)request.OtherId))
            {
                GuildP2PMember? remote = guild.P2PMembers.FirstOrDefault(m => m.Uid == (uint)request.OtherId);
                Require(remote is not null, 20063104);
                Require(Rank(guild, uid) < remote!.Rank, 20063105);
                long remotePeriod = DailyPeriod(DateTimeOffset.UtcNow);
                if (guild.KickPeriod != remotePeriod) { guild.KickPeriod = remotePeriod; guild.KickCount = 0; }
                Require(guild.KickCount < Setting("GuildKickCountDailyMax"), 20063106);
                guild.KickCount++;
                guild.P2PMembers.Remove(remote);
                AddNews(mutation, 1014, P2P.P2PBridge.FormatPeerDisplayName(remote.PeerId, remote.Name));
                foreach (long memberUid in guild.MemberIds)
                    if (IsOnline(memberUid) || memberUid == uid)
                        mutation.Push(memberUid, BuildLoginData(guild, memberUid));
                string gk = GetP2PGuildKey(guild);
                if (!string.IsNullOrEmpty(gk))
                    kickRemote = (remote.PeerId, gk);
                return;
            }
            Require(guild.MemberIds.Contains(request.OtherId), 20063104);
            Require(Rank(guild, uid) < Rank(guild, request.OtherId), 20063105);
            long period = DailyPeriod(DateTimeOffset.UtcNow);
            if (guild.KickPeriod != period) { guild.KickPeriod = period; guild.KickCount = 0; }
            Require(guild.KickCount < Setting("GuildKickCountDailyMax"), 20063106);
            guild.KickCount++;
            mutation.Push(request.OtherId, new NotifyGuildEvent { Type = 6, Value = checked((uint)uid) });
            RemoveMember(mutation, request.OtherId);
        }, membershipCode: 20063099, fallbackCode: 20063107, onCommitted: () =>
        {
            if (kickRemote is { } kr)
                P2P.P2PBridge.SendGuildKick(kr.PeerId, kr.GuildKey);
        });
    }

    [RequestPacketHandler("GuildChangeRankRequest")]
    public static void GuildChangeRankRequestHandler(Session session, Packet.Request packet)
    {
        Handle<GuildChangeRankRequest, GuildChangeRankResponse>(session, packet, (mutation, request, response) =>
        {
            Guild guild = mutation.Guild;
            long uid = session.player.PlayerData.Id;
            Require(!guild.IsP2PShadow, 20063090);
            Require(uid != request.PlayerId, 20063084);
            Require(request.NewRank is >= 1 and <= 4, 20063085);
            if (request.PlayerId is > 0 and <= uint.MaxValue
                && P2P.P2PBridge.IsSyntheticPeerUid((uint)request.PlayerId)
                && !guild.MemberIds.Contains(request.PlayerId)
                && guild.P2PMembers.Any(m => m.Uid == (uint)request.PlayerId && m.Rank != 5))
            {
                GuildP2PMember? remote = guild.P2PMembers.FirstOrDefault(m => m.Uid == (uint)request.PlayerId && m.Rank != 5);
                Require(remote is not null, 20063088);
                int actorR = Rank(guild, uid), targetR = remote!.Rank;
                Require(actorR is 1 or 2, 20063090);
                Require(actorR != targetR, 20063089);
                Require(actorR < targetR, 20063090);
                Require(request.NewRank != 1, 20063091);
                Require(actorR < request.NewRank, 20063091);
                if (targetR == request.NewRank) return;
                if (request.NewRank is 2 or 3)
                    Require(TotalRankCount(guild, request.NewRank) < Level(guild).PositionNum[request.NewRank - 2], 20063092);
                remote.Rank = request.NewRank;
                string remoteName = P2P.P2PBridge.FormatPeerDisplayName(remote.PeerId, remote.Name);
                if (request.NewRank == 2) AddNews(mutation, 1012, remoteName);
                else AddNews(mutation, 1015, remoteName,
                    AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.guild.GuildPositionTable>().Single(row => row.Id == request.NewRank).Name);
                return;
            }
            Require(guild.MemberIds.Contains(request.PlayerId) && Rank(guild, request.PlayerId) != 5, 20063088);
            int actorRank = Rank(guild, uid), targetRank = Rank(guild, request.PlayerId);
            Require(actorRank is 1 or 2, 20063090);
            Require(actorRank != targetRank, 20063089);
            Require(actorRank < targetRank, 20063090);
            if (request.NewRank == 1)
            {
                Require(actorRank == 1 && guild.LeaderId == uid, 20063091);
                TransferLeader(mutation, request.PlayerId);
                return;
            }
            Require(actorRank < request.NewRank, 20063091);
            if (targetRank == request.NewRank) return;
            if (request.NewRank is 2 or 3)
                Require(TotalRankCount(guild, request.NewRank) < Level(guild).PositionNum[request.NewRank - 2], 20063092);
            guild.Members[request.PlayerId].Rank = request.NewRank;
            mutation.Push(request.PlayerId, new NotifyGuildEvent { Type = 9, Value = checked((uint)request.NewRank) });
            string name = Player.TryFromPlayerId(request.PlayerId)!.PlayerData.Name;
            if (request.NewRank == 2) AddNews(mutation, 1012, name);
            else AddNews(mutation, 1015, name,
                AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.guild.GuildPositionTable>().Single(row => row.Id == request.NewRank).Name);
        }, membershipCode: 20063083, fallbackCode: 20063093);
    }

    private static void TransferLeader(GuildMutation mutation, long newLeader, bool voluntary = true)
    {
        Guild guild = mutation.Guild;
        long oldLeader = guild.LeaderId;
        guild.Members[oldLeader].Rank = 4;
        guild.Members[newLeader].Rank = 1;
        guild.LeaderId = newLeader;
        ClearImpeachment(guild);
        mutation.Push(oldLeader, new NotifyGuildEvent { Type = 9, Value = 4 });
        mutation.Push(newLeader, new NotifyGuildEvent { Type = 9, Value = 1 });
        mutation.Broadcast(new NotifyGuildImpeach { State = 0 });
        if (voluntary) AddNews(mutation, 1011, Player.TryFromPlayerId(oldLeader)?.PlayerData.Name ?? string.Empty, Player.TryFromPlayerId(newLeader)!.PlayerData.Name);
    }

    internal static bool CanImpeach(Guild guild, long uid)
    {
        if (!guild.MemberIds.Contains(uid) || uid == guild.LeaderId || Rank(guild, uid) == 5 || IsOnline(guild.LeaderId)) return false;
        Player? leader = Player.TryFromPlayerId(guild.LeaderId);
        return leader is not null && leader.PlayerData.LastLoginTime <= Now - Setting("GuildImpeachDays") * 86400L;
    }

    internal static bool HasImpeached(Guild guild, long uid) => guild.ImpeachLeaderId == guild.LeaderId && guild.ImpeachPetitioners.Contains(uid);

    [RequestPacketHandler("GuildImpeachRequest")]
    public static void GuildImpeachRequestHandler(Session session, Packet.Request packet) =>
        Handle<GuildEmptyRequest, GuildImpeachResponse>(session, packet, (mutation, request, response) =>
        {
            Guild guild = mutation.Guild;
            long uid = session.player.PlayerData.Id;
            Require(uid != guild.LeaderId, 20063120);
            Require(CanImpeach(guild, uid), 20063121);
            Require(!HasImpeached(guild, uid), 20063122);
            int[] items = Config.Value["GuildImpeachCostItem"].Split('|').Select(int.Parse).ToArray();
            int[] counts = Config.Value["GuildImpeachCostCount"].Split('|').Select(int.Parse).ToArray();
            if (items.Length != counts.Length) throw new InvalidDataException("Guild impeachment cost table mismatch.");
            for (int index = 0; index < items.Length; index++) mutation.AddCost(uid, items[index], counts[index]);
            if (guild.ImpeachLeaderId != guild.LeaderId || guild.ImpeachEndAt == 0)
            {
                ClearImpeachment(guild);
                guild.ImpeachLeaderId = guild.LeaderId;
                guild.ImpeachStartedAt = Now;
                // Explicit local-server policy: configured petition/extension durations are days.
                guild.ImpeachEndAt = checked(Now + Setting("GuildImpeachDuration") * 86400L);
            }
            guild.ImpeachPetitioners.Add(uid);
            mutation.Broadcast(new NotifyGuildImpeach { State = 1 });
            AddNews(mutation, 1009, session.player.PlayerData.Name);
        }, membershipCode: 20063118, fallbackCode: 20063123);

    private static void ClearImpeachment(Guild guild)
    {
        guild.ImpeachLeaderId = 0;
        guild.ImpeachStartedAt = 0;
        guild.ImpeachEndAt = 0;
        guild.ImpeachPetitioners.Clear();
    }

    internal static void PrepareManagement(Session session)
    {
        Guild? guild = FindMembership(session.player.PlayerData.Id);
        if (guild is not null) PrepareManagementTarget(session, guild);
    }

    internal static void PrepareManagementTarget(Session session, Guild guild)
    {
        if (!guild.TouristExpiresAt.Any(pair => pair.Value <= Now) && guild.ImpeachEndAt == 0) return;
        CommitTarget(session, guild, mutation =>
        {
            Guild current = mutation.Guild;
            foreach (long uid in current.TouristExpiresAt.Where(pair => pair.Value <= Now).Select(pair => pair.Key).ToArray())
                if (Rank(current, uid) == 5) RemoveMember(mutation, uid);
                else current.TouristExpiresAt.Remove(uid);
            if (current.ImpeachEndAt == 0) return;
            Player? leader = Player.TryFromPlayerId(current.LeaderId);
            if (current.ImpeachLeaderId != current.LeaderId || IsOnline(current.LeaderId) || leader is null || leader.PlayerData.LastLoginTime > current.ImpeachStartedAt)
            {
                ClearImpeachment(current);
                mutation.Broadcast(new NotifyGuildImpeach { State = 0 });
                return;
            }
            if (Now < current.ImpeachEndAt) return;
            // User-approved deterministic election: eligible petitioners, then rank/contribution/join/UID.
            long winner = current.ImpeachPetitioners.Where(uid => current.MemberIds.Contains(uid) && Rank(current, uid) is >= 2 and <= 4 && Player.TryFromPlayerId(uid) is not null)
                .OrderBy(uid => Rank(current, uid)).ThenByDescending(uid => RecentMemberContribution(current, uid))
                .ThenBy(uid => current.Members[uid].JoinedAt).ThenBy(uid => uid).FirstOrDefault();
            if (winner == 0) current.ImpeachEndAt = checked(Now + Setting("GuildImpeachExtend") * 86400L);
            else
            {
                long startedAt = current.ImpeachStartedAt;
                TransferLeader(mutation, winner, voluntary: false);
                string winnerName = Player.TryFromPlayerId(winner)!.PlayerData.Name;
                AddNews(mutation, 1010, winnerName);
                string content = string.Format(System.Globalization.CultureInfo.InvariantCulture, NewsTemplates.Value[1010].Content, winnerName);
                foreach (long uid in current.MemberIds.Where(uid => Rank(current, uid) != 5))
                {
                    if (Player.TryFromPlayerId(uid) is null) continue;
                    // Explicit local-server result-mail policy: authored event text, no attachments or expiry.
                    PlayerMail mail = new()
                    {
                        Id = $"guild-impeach:{Setting("GuildImpeachMailId")}:{current.Id}:{startedAt}:{uid}",
                        SendName = current.Name, Title = current.Name, Content = content, CreateTime = Now, SendTime = Now,
                        RewardGoodsList = MailModule.ResolveMailRewards(Setting("GuildImpeachMailId"))
                    };
                    mutation.AddMail(uid, mail);
                    mutation.Push(uid, new NotifyMails { NewMailList = [MailModule.ToNotify(mail)] });
                }
            }
        });
    }
}
