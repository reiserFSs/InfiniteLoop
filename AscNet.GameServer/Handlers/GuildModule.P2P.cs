using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.GameServer.P2P;
using MongoDB.Driver;

namespace AscNet.GameServer.Handlers;

internal partial class GuildModule
{
    internal static string GetP2PGuildKey(Guild guild)
    {
        if (!string.IsNullOrEmpty(guild.P2PGuildKey))
            return guild.P2PGuildKey;
        return P2PBridge.NodeId is { Length: > 0 } nodeId ? $"{nodeId}:{guild.Id}" : string.Empty;
    }

    internal static int LocalRegularMemberCount(Guild guild) =>
        guild.MemberIds.Count(uid => Rank(guild, uid) != 5);

    internal static int TotalRegularMemberCount(Guild guild)
    {
        string? localNodeId = P2PBridge.NodeId;
        int remoteCount = guild.P2PMembers.Count(m =>
            m.Rank != 5 && (string.IsNullOrEmpty(localNodeId) || !string.Equals(m.PeerId, localNodeId, StringComparison.Ordinal)));
        return guild.IsP2PShadow
            ? Math.Max(LocalRegularMemberCount(guild), guild.P2PMembers.Count(m => m.Rank != 5))
            : LocalRegularMemberCount(guild) + remoteCount;
    }

    internal static int TotalRankCount(Guild guild, int rank)
    {
        string? localNodeId = P2PBridge.NodeId;
        int localCount = guild.MemberIds.Count(uid => Rank(guild, uid) == rank);
        int remoteCount = guild.P2PMembers.Count(m =>
            m.Rank == rank && (string.IsNullOrEmpty(localNodeId) || !string.Equals(m.PeerId, localNodeId, StringComparison.Ordinal)));
        return localCount + remoteCount;
    }

    internal static object RemoteGuildSummaryDto(P2PGuildSummary remote) => new
    {
        Id = remote.GuildId,
        Name = remote.Name,
        IconId = remote.IconId,
        Level = remote.Level,
        MemberCount = remote.MemberCount,
        ContributeIn7Days = remote.ContributeIn7Days
    };

    internal static P2PGuildSummary BuildP2PSummary(Guild guild)
    {
        string nodeId = P2PBridge.NodeId ?? string.Empty;
        string leaderName = Player.TryFromPlayerId(guild.LeaderId)?.PlayerData.Name ?? guild.P2PLeaderName;
        int capacity = Level(guild).Capacity;
        return new P2PGuildSummary
        {
            GuildKey = GetP2PGuildKey(guild),
            HostPeerId = nodeId,
            GuildId = guild.Id,
            SourceGuildId = guild.Id,
            Name = guild.Name,
            IconId = guild.IconId,
            Level = guild.Level,
            Declaration = guild.Declaration,
            Notice = guild.Notice,
            Option = guild.Option,
            MinLevel = guild.MinLevel,
            MemberCount = TotalRegularMemberCount(guild),
            MaxMembers = capacity,
            ContributeIn7Days = RecentContribution(guild),
            LeaderName = leaderName,
            CreatedAt = guild.CreatedAt,
            Active = guild.Active,
            RankNames = guild.RankNames
        };
    }

    internal static P2PGuildSnapshot BuildP2PSnapshot(Guild guild)
    {
        string nodeId = P2PBridge.NodeId ?? string.Empty;
        uint syntheticUid = P2PBridge.SyntheticUid;
        // The roster of a full guild has to fit the 64 KiB a message may carry: no signatures, and no guild name per member.
        List<P2PGuildMemberSummary> members = [];

        Dictionary<long, Player> localPlayers = FetchPlayersByIds(guild.MemberIds);
        foreach (long uid in guild.MemberIds)
        {
            if (!localPlayers.TryGetValue(uid, out Player? player))
                continue;
            int rank = Rank(guild, uid);
            long joinedAt = guild.Members.TryGetValue(uid, out GuildMemberState? ms) ? ms.JoinedAt : guild.CreatedAt;
            uint memberSyntheticUid = uid == guild.LeaderId && syntheticUid > 0
                ? syntheticUid
                : DeriveLocalMemberSyntheticUid(nodeId, uid);
            members.Add(new P2PGuildMemberSummary
            {
                PeerId = nodeId,
                Uid = memberSyntheticUid,
                Rank = rank,
                JoinedAt = joinedAt,
                Profile = new P2PPeerProfile
                {
                    Name = player.PlayerData.Name ?? string.Empty,
                    Level = (int)player.PlayerData.Level,
                    HonorLevel = (int)player.PlayerData.HonorLevel,
                    HeadPortraitId = (uint)player.PlayerData.CurrHeadPortraitId,
                    HeadFrameId = (uint)player.PlayerData.CurrHeadFrameId,
                    MedalId = (uint)player.PlayerData.CurrMedalId,
                    Likes = (int)player.PlayerData.Likes
                }
            });
        }

        foreach (GuildP2PMember remote in guild.P2PMembers)
        {
            if (string.Equals(remote.PeerId, nodeId, StringComparison.Ordinal))
                continue;
            members.Add(new P2PGuildMemberSummary
            {
                PeerId = remote.PeerId,
                Uid = remote.Uid,
                Rank = remote.Rank,
                JoinedAt = remote.JoinedAt,
                Profile = new P2PPeerProfile
                {
                    Name = remote.Name,
                    Level = remote.Level,
                    HeadPortraitId = remote.HeadPortraitId,
                    HeadFrameId = remote.HeadFrameId
                }
            });
        }

        return new P2PGuildSnapshot { Summary = BuildP2PSummary(guild), Members = members };
    }

    private static uint DeriveLocalMemberSyntheticUid(string nodeId, long localUid)
    {
        byte[] hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"ascnet/v1/local-member/{nodeId}/{localUid}"));
        uint raw = BitConverter.ToUInt32(hash, 0);
        return 0x4000_0000u | (raw & 0x3FFF_FFFFu);
    }

    internal static void SyncGuildToP2P(Guild guild)
    {
        if (!P2PBridge.IsEnabled || string.IsNullOrEmpty(P2PBridge.NodeId) || !guild.Active)
            return;
        string guildKey = GetP2PGuildKey(guild);
        if (string.IsNullOrEmpty(guildKey))
            return;
        P2PBridge.JoinGuild(guildKey);
        if (!guild.IsP2PShadow)
        {
            P2PGuildSnapshot snapshot = BuildP2PSnapshot(guild);
            P2PBridge.PublishGuildAnnounce(snapshot.Summary);
            P2PBridge.PublishGuildState(snapshot);
        }
    }

    internal static void SyncSessionGuildToP2P(Session session)
    {
        if (!P2PBridge.IsEnabled || string.IsNullOrEmpty(P2PBridge.NodeId) || session.player is null)
            return;
        Guild? guild = FindMembership(session.player.PlayerData.Id);
        if (guild is not null && guild.Active)
            SyncGuildToP2P(guild);
    }

    internal static void OnP2PReady()
    {
        if (!P2PBridge.IsEnabled || string.IsNullOrEmpty(P2PBridge.NodeId))
            return;
        GuildDormRoomWorld.OnP2PReady();
        HashSet<uint> synced = [];
        foreach (Session session in Server.Instance.Sessions.Values)
        {
            if (session.player is null)
                continue;
            Guild? guild = FindMembership(session.player.PlayerData.Id);
            if (guild is not null && guild.Active && synced.Add(guild.Id))
                SyncGuildToP2P(guild);
        }
    }

    private static Guild? FindHostedGuildByKey(string guildKey)
    {
        if (string.IsNullOrEmpty(P2PBridge.NodeId) || !guildKey.StartsWith(P2PBridge.NodeId + ":", StringComparison.Ordinal))
            return null;
        string sourcePart = guildKey[(P2PBridge.NodeId.Length + 1)..];
        if (!uint.TryParse(sourcePart, out uint sourceId) || sourceId == 0)
            return null;
        Guild? guild = Guild.FindById(sourceId);
        return guild is { Active: true, IsP2PShadow: false } ? guild : null;
    }

    private static Guild? FindShadowGuildByKey(string hostPeer, string guildKey)
    {
        Guild? guild = Guild.collection.Find(g => g.Active && g.P2PGuildKey == guildKey && g.P2PHostPeerId == hostPeer).FirstOrDefault();
        guild?.Normalize();
        return guild;
    }

    private static Guild? FindAnyActiveGuildByKey(string guildKey)
    {
        Guild? hosted = FindHostedGuildByKey(guildKey);
        if (hosted is not null)
            return hosted;
        Guild? shadow = Guild.collection.Find(g => g.Active && g.P2PGuildKey == guildKey).FirstOrDefault();
        shadow?.Normalize();
        return shadow;
    }

    private static List<GuildP2PMember> ToP2PMemberList(IEnumerable<P2PGuildMemberSummary> members) =>
        members.Select(m => new GuildP2PMember
        {
            PeerId = m.PeerId,
            Uid = m.Uid,
            Name = P2PBridge.SanitizeUntrustedText(m.Profile.Name, 64),
            Level = Math.Max(1, m.Profile.Level),
            HeadPortraitId = m.Profile.HeadPortraitId,
            HeadFrameId = m.Profile.HeadFrameId,
            Rank = Math.Clamp(m.Rank, 1, 5),
            JoinedAt = m.JoinedAt
        }).ToList();

    private static void BroadcastToLocalGuildMembers<T>(Guild guild, T push) where T : new()
    {
        foreach (long uid in guild.MemberIds)
            Server.Instance.SessionFromUID(uid)?.SendPush(push);
    }

    private static void DeactivateShadowGuild(Guild shadow, bool kicked)
    {
        long[] members = shadow.MemberIds.ToArray();
        string guildKey = shadow.P2PGuildKey;
        shadow.Active = false;
        shadow.MemberIds.Clear();
        shadow.Members.Clear();
        shadow.P2PMembers.Clear();
        shadow.SaveChecked();
        foreach (long uid in members)
        {
            SetMembershipCache(uid, null);
            GuildDormModule.OnMembershipChanged(uid);
            GuildBossModule.OnMembershipChanged(uid);
            GuildWarModule.OnMembershipChanged(uid);
            Session? online = Server.Instance.SessionFromUID(uid);
            if (online?.player is not null)
            {
                if (kicked)
                    online.SendPush(new NotifyGuildEvent { Type = 6, Value = checked((uint)uid) });
                online.SendPush(BuildLoginData(online));
                P2PBridge.SyncLocalProfile(online);
            }
        }
        P2PBridge.LeaveGuild(guildKey);
    }

    internal static void OnP2PGuildApply(string fromPeer, uint fromUid, string guildKey, P2PPeerProfile? profile)
    {
        Guild? syncAfter = null;
        P2PGuildSnapshot? directAck = null;
        lock (MembershipLock)
        {
            Guild? guild = FindHostedGuildByKey(guildKey);
            if (guild is null)
                return;
            if (guild.P2PMembers.Any(m => string.Equals(m.PeerId, fromPeer, StringComparison.Ordinal)))
            {
                directAck = BuildP2PSnapshot(guild);
            }
            else
            {
                int level = Math.Max(1, profile?.Level ?? 1);
                if (guild.Option == ForbiddenAdmission || level < guild.MinLevel)
                    return;
                if (TotalRegularMemberCount(guild) >= Level(guild).Capacity)
                    return;
                if (guild.Option == DirectAdmission)
                {
                    guild.P2PMembers.Add(new GuildP2PMember
                    {
                        PeerId = fromPeer,
                        Uid = fromUid,
                        Name = P2PBridge.SanitizeUntrustedText(profile?.Name, 64),
                        Level = level,
                        HeadPortraitId = profile?.HeadPortraitId ?? 0,
                        HeadFrameId = profile?.HeadFrameId ?? 0,
                        Rank = 4,
                        JoinedAt = Now
                    });
                    guild.P2PApplications.RemoveAll(a => string.Equals(a.PeerId, fromPeer, StringComparison.Ordinal));
                    guild.SaveChecked();
                    directAck = BuildP2PSnapshot(guild);
                    syncAfter = guild;
                    BroadcastToLocalGuildMembers(guild, new NotifyGuildEvent { Type = 12, Value = checked((uint)TotalRegularMemberCount(guild)) });
                }
                else if (guild.Option == NeedsApproval)
                {
                    long cutoff = Now - Setting("GuildApplyTimeoutSec");
                    guild.P2PApplications.RemoveAll(a => a.CreatedAt <= cutoff);
                    if (guild.P2PApplications.All(a => !string.Equals(a.PeerId, fromPeer, StringComparison.Ordinal))
                        && guild.Applications.Count + guild.P2PApplications.Count < Setting("GuildApplyGuildMaxCount"))
                    {
                        guild.P2PApplications.Add(new GuildP2PApplication
                        {
                            PeerId = fromPeer,
                            Uid = fromUid,
                            Name = P2PBridge.SanitizeUntrustedText(profile?.Name, 64),
                            Level = level,
                            HeadPortraitId = profile?.HeadPortraitId ?? 0,
                            HeadFrameId = profile?.HeadFrameId ?? 0,
                            CreatedAt = Now
                        });
                        guild.SaveChecked();
                        BroadcastToLocalGuildMembers(guild, new NotifyGuildEvent { Type = 5, Value = fromUid });
                    }
                }
            }
        }
        if (directAck is not null)
            P2PBridge.SendGuildApplyAck(fromPeer, guildKey, true, directAck);
        if (syncAfter is not null)
            SyncGuildToP2P(syncAfter);
    }

    internal static void OnP2PGuildApplyAck(string fromPeer, string guildKey, bool approved, P2PGuildSnapshot? snapshot)
    {
        long applicantUid;
        bool applied = false;
        bool failedCollision = false;
        lock (MembershipLock)
        {
            if (!P2PBridge.TryGetOutboundGuildApplicant(fromPeer, guildKey, out applicantUid)) return;
            if (approved && snapshot is not null)
                applied = ApplyP2PShadowGuildLocked(applicantUid, fromPeer, guildKey, snapshot, out failedCollision);
            P2PBridge.ConsumeOutboundGuildApply(fromPeer, guildKey, out _);
            P2PBridge.RemoveInboundGuildInvite(guildKey);
        }
        if (!approved || snapshot is null) return;
        // The host already counts this player as a member, for example of the second of two guilds applied to.
        if (!applied || failedCollision)
        {
            P2PBridge.SendGuildLeave(fromPeer, guildKey);
            return;
        }
        P2PBridge.JoinGuild(guildKey);
        if (Server.Instance.SessionFromUID(applicantUid) is { player: not null } applicantSession)
            P2PBridge.SyncLocalProfile(applicantSession);
    }

    internal static bool ApplyP2PShadowGuildLocked(
        long applicantUid,
        string fromPeer,
        string guildKey,
        P2PGuildSnapshot snapshot,
        out bool failedCollision)
    {
        failedCollision = false;
        if (!guildKey.StartsWith(fromPeer + ":", StringComparison.Ordinal))
            return false;
        if (snapshot.Summary.GuildId is < 50_000_000u or > 99_999_999u)
            return false;

        string? localNodeId = P2PBridge.NodeId;
        int myRank = snapshot.Members.FirstOrDefault(m =>
            !string.IsNullOrEmpty(localNodeId) && string.Equals(m.PeerId, localNodeId, StringComparison.Ordinal))?.Rank ?? 4;
        myRank = Math.Clamp(myRank, 2, 5);

        Guild? existing = FindMembership(applicantUid);
        if (existing is not null && (!existing.IsP2PShadow || !string.Equals(existing.P2PGuildKey, guildKey, StringComparison.Ordinal)))
            return false;

        Guild shadow = new()
        {
            Id = snapshot.Summary.GuildId,
            Name = snapshot.Summary.Name,
            IconId = snapshot.Summary.IconId,
            Level = Math.Max(1, snapshot.Summary.Level),
            LeaderId = 0,
            Declaration = snapshot.Summary.Declaration,
            Notice = snapshot.Summary.Notice,
            Option = snapshot.Summary.Option,
            MinLevel = Math.Max(1, snapshot.Summary.MinLevel),
            CreatedAt = snapshot.Summary.CreatedAt > 0 ? snapshot.Summary.CreatedAt : Now,
            MaxMembers = Math.Max(1, snapshot.Summary.MaxMembers),
            RankNames = snapshot.Summary.RankNames,
            Active = true,
            P2PHostPeerId = fromPeer,
            P2PGuildKey = guildKey,
            P2PLeaderName = snapshot.Summary.LeaderName,
            P2PMembers = ToP2PMemberList(snapshot.Members),
            MemberIds = [applicantUid],
            Members = new() { [applicantUid] = new GuildMemberState { Rank = myRank, JoinedAt = Now } }
        };

        Guild persisted;
        try
        {
            persisted = Guild.UpsertP2PShadow(shadow);
        }
        catch (Exception ex) when (ex is MongoWriteException or InvalidOperationException)
        {
            failedCollision = true;
            return true;
        }

        SetMembershipCache(applicantUid, persisted.Id);
        Session? applicantSession = Server.Instance.SessionFromUID(applicantUid);
        if (applicantSession?.player is not null)
            applicantSession.SendPush(BuildLoginData(persisted, applicantUid, applicantSession.player.GuildState));
        return true;
    }

    internal static void OnP2PGuildInvite(string fromPeer, uint fromUid, P2PGuildSummary summary, P2PPeerProfile? inviter)
    {
        long now = Now;
        long expiresAt = checked(now + Setting("GuildRecruitTimeout") * 3600L);
        P2PBridge.CacheInboundGuildInvite(new P2PGuildInviteRecord(
            fromPeer,
            fromUid,
            summary.GuildKey,
            summary.GuildId,
            summary.Name,
            Math.Max(1, summary.MinLevel),
            inviter,
            now,
            expiresAt), now);
        lock (MembershipLock)
        {
            foreach (Session session in Server.Instance.Sessions.Values)
            {
                if (session.player is null) continue;
                long uid = session.player.PlayerData.Id;
                if (session.player.Social.Blocked.ContainsKey(fromUid)) continue;
                if (FindMembership(uid) is not null) continue;
                session.SendPush(new NotifyGuildEvent { Type = 13, Value = 1 });
            }
        }
    }

    internal static void OnP2PGuildInviteAck(string fromPeer, uint fromUid, string guildKey, bool accepted, P2PPeerProfile? profile)
    {
        Guild? syncAfter = null;
        P2PGuildSnapshot? directAck = null;
        bool rejectAck = false;
        lock (MembershipLock)
        {
            Guild? guild = FindHostedGuildByKey(guildKey);
            if (guild is null)
            {
                if (accepted && P2PBridge.NodeId is { Length: > 0 } localId
                    && guildKey.StartsWith(localId + ":", StringComparison.Ordinal))
                    rejectAck = true;
            }
            else
            {
                long now = Now;
                bool pruned = guild.P2PInvites.RemoveAll(i => i.ExpiresAt <= now) > 0;
                bool hadInvite = guild.P2PInvites.RemoveAll(i => string.Equals(i.PeerId, fromPeer, StringComparison.Ordinal)) > 0;
                if (!accepted)
                {
                    if (pruned || hadInvite)
                        guild.SaveChecked();
                }
                else if (guild.P2PMembers.Any(m => string.Equals(m.PeerId, fromPeer, StringComparison.Ordinal)))
                {
                    if (pruned || hadInvite)
                        guild.SaveChecked();
                    directAck = BuildP2PSnapshot(guild);
                }
                else
                {
                    int level = Math.Max(1, profile?.Level ?? 1);
                    if (hadInvite && level >= guild.MinLevel && TotalRegularMemberCount(guild) < Level(guild).Capacity)
                    {
                        guild.P2PMembers.Add(new GuildP2PMember
                        {
                            PeerId = fromPeer,
                            Uid = fromUid,
                            Name = P2PBridge.SanitizeUntrustedText(profile?.Name, 64),
                            Level = level,
                            HeadPortraitId = profile?.HeadPortraitId ?? 0,
                            HeadFrameId = profile?.HeadFrameId ?? 0,
                            Rank = 4,
                            JoinedAt = now
                        });
                        guild.P2PApplications.RemoveAll(a => string.Equals(a.PeerId, fromPeer, StringComparison.Ordinal));
                        guild.SaveChecked();
                        directAck = BuildP2PSnapshot(guild);
                        syncAfter = guild;
                        BroadcastToLocalGuildMembers(guild, new NotifyGuildEvent { Type = 12, Value = checked((uint)TotalRegularMemberCount(guild)) });
                    }
                    else
                    {
                        if (pruned || hadInvite)
                            guild.SaveChecked();
                        rejectAck = true;
                    }
                }
            }
        }
        if (directAck is not null)
            P2PBridge.SendGuildApplyAck(fromPeer, guildKey, true, directAck);
        else if (rejectAck)
            P2PBridge.SendGuildApplyAck(fromPeer, guildKey, false, null);
        if (syncAfter is not null)
            SyncGuildToP2P(syncAfter);
    }

    internal static void OnP2PGuildStateSync(string fromPeer, P2PGuildSnapshot snapshot)
    {
        if (string.IsNullOrEmpty(snapshot.Summary.GuildKey)
            || !snapshot.Summary.GuildKey.StartsWith(fromPeer + ":", StringComparison.Ordinal))
            return;
        string? localNodeId = P2PBridge.NodeId;
        lock (MembershipLock)
        {
            Guild? shadow = FindShadowGuildByKey(fromPeer, snapshot.Summary.GuildKey);
            if (shadow is null)
                return;
            if (!snapshot.Summary.Active)
            {
                DeactivateShadowGuild(shadow, kicked: false);
                return;
            }
            if (!string.IsNullOrEmpty(localNodeId)
                && snapshot.Members.Count > 0
                && !snapshot.Members.Any(m => string.Equals(m.PeerId, localNodeId, StringComparison.Ordinal)))
            {
                DeactivateShadowGuild(shadow, kicked: true);
                return;
            }

            string previousName = shadow.Name;
            bool nameChanged = !string.Equals(previousName, snapshot.Summary.Name, StringComparison.Ordinal);
            bool metaChanged = nameChanged
                || shadow.IconId != snapshot.Summary.IconId
                || shadow.Level != snapshot.Summary.Level;

            shadow.Name = snapshot.Summary.Name;
            shadow.IconId = snapshot.Summary.IconId;
            shadow.Level = Math.Max(1, snapshot.Summary.Level);
            shadow.Declaration = snapshot.Summary.Declaration;
            shadow.Notice = snapshot.Summary.Notice;
            shadow.Option = snapshot.Summary.Option;
            shadow.MinLevel = Math.Max(1, snapshot.Summary.MinLevel);
            shadow.MaxMembers = Math.Max(1, snapshot.Summary.MaxMembers);
            shadow.RankNames = snapshot.Summary.RankNames;
            shadow.P2PLeaderName = snapshot.Summary.LeaderName;
            shadow.P2PMembers = ToP2PMemberList(snapshot.Members);

            P2PGuildMemberSummary? selfMember = !string.IsNullOrEmpty(localNodeId)
                ? snapshot.Members.FirstOrDefault(m => string.Equals(m.PeerId, localNodeId, StringComparison.Ordinal))
                : null;
            if (selfMember is not null)
            {
                int newRank = Math.Clamp(selfMember.Rank, 2, 5);
                foreach (long uid in shadow.MemberIds)
                {
                    if (shadow.Members.TryGetValue(uid, out GuildMemberState? ms) && ms.Rank != newRank)
                    {
                        ms.Rank = newRank;
                        metaChanged = true;
                    }
                }
            }
            try
            {
                shadow.SaveChecked();
            }
            catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
                shadow.Name = previousName;
                nameChanged = false;
                shadow.SaveChecked();
            }

            if (metaChanged)
            {
                foreach (long uid in shadow.MemberIds)
                {
                    Session? online = Server.Instance.SessionFromUID(uid);
                    if (online?.player is not null)
                    {
                        online.SendPush(BuildLoginData(shadow, uid, online.player.GuildState));
                        if (nameChanged)
                            P2PBridge.SyncLocalProfile(online);
                    }
                }
            }
        }
    }

    internal static void OnP2PGuildChat(string fromPeer, string guildKey, NotifyChatMessage message)
    {
        lock (MembershipLock)
        {
            Guild? guild = FindAnyActiveGuildByKey(guildKey);
            if (guild is null)
                return;
            GuildP2PMember? member = guild.P2PMembers.FirstOrDefault(m => string.Equals(m.PeerId, fromPeer, StringComparison.Ordinal));
            bool isShadowHost = guild.IsP2PShadow && string.Equals(fromPeer, guild.P2PHostPeerId, StringComparison.Ordinal);
            if (member is null && !isShadowHost)
                return;
            int authoritativeRank = member is not null ? Math.Clamp(member.Rank, 1, 5) : 1;
            message.MessageId = checked((int)++guild.NextSocialSequence);
            message.ChannelType = ChatChannelType.Guild;
            message.TargetId = guild.Id;
            message.GuildName = guild.Name;
            message.GuildRankLevel = authoritativeRank;
            guild.ChatHistory.Add(System.Text.Json.JsonSerializer.Serialize(message));
            int excess = guild.ChatHistory.Count - Setting("GuildChatMaxCount");
            if (excess > 0)
                guild.ChatHistory.RemoveRange(0, excess);
            guild.SaveChecked();
            BroadcastToLocalGuildMembers(guild, message);
        }
    }

    internal static void OnP2PGuildMemberLeft(string fromPeer, uint fromUid, string guildKey)
    {
        Guild? syncAfter = null;
        lock (MembershipLock)
        {
            Guild? guild = FindAnyActiveGuildByKey(guildKey);
            if (guild is null)
                return;
            int removed = guild.P2PMembers.RemoveAll(m => string.Equals(m.PeerId, fromPeer, StringComparison.Ordinal));
            int removedApps = guild.P2PApplications.RemoveAll(a => string.Equals(a.PeerId, fromPeer, StringComparison.Ordinal));
            if (removed == 0 && removedApps == 0)
                return;
            guild.SaveChecked();
            if (!guild.IsP2PShadow && removed > 0)
            {
                syncAfter = guild;
                BroadcastToLocalGuildMembers(guild, new NotifyGuildEvent { Type = 12, Value = checked((uint)TotalRegularMemberCount(guild)) });
            }
        }
        if (syncAfter is not null)
            SyncGuildToP2P(syncAfter);
    }

    internal static void OnP2PGuildMemberKicked(string fromPeer, string guildKey)
    {
        lock (MembershipLock)
        {
            Guild? shadow = FindShadowGuildByKey(fromPeer, guildKey);
            if (shadow is not null)
                DeactivateShadowGuild(shadow, kicked: true);
        }
    }

    internal static void OnP2PGuildDisbanded(string fromPeer, string guildKey)
    {
        lock (MembershipLock)
        {
            Guild? shadow = FindShadowGuildByKey(fromPeer, guildKey);
            if (shadow is not null)
                DeactivateShadowGuild(shadow, kicked: false);
        }
    }
}
