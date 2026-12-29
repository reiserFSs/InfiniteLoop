using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.P2P;
using AscNet.Table.V2.share.guild;
using AscNet.Table.V2.share.guilddorm;
using MongoDB.Driver;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace AscNet.GameServer.Handlers;

internal partial class GuildModule
{
    private const int MaxGuildSnapshotBytes = 56_000;
    private const int HardGuildSnapshotBytes = 60_000;
    private const long MemberStatsCooldownMs = 3_000;
    private static readonly Lazy<int> MaxGuildLevel = new(() => TableReaderV2.Parse<GuildLevelTable>().Max(row => row.Level));
    private static readonly ConcurrentDictionary<string, long> LastMemberStatsAt = new(StringComparer.Ordinal);

    internal static void ClearP2PStatsRateLimitForTests() => LastMemberStatsAt.Clear();

    internal static string GetP2PGuildKey(Guild guild)
    {
        if (!string.IsNullOrEmpty(guild.P2PGuildKey))
            return guild.P2PGuildKey;
        return P2PBridge.NodeId is { Length: > 0 } nodeId ? $"{nodeId}:{guild.Id}" : string.Empty;
    }

    internal static IEnumerable<string> CollectGuildBootstrapPeers(Guild guild)
    {
        if (!string.IsNullOrEmpty(guild.P2PHostPeerId))
            yield return guild.P2PHostPeerId;
        foreach (GuildP2PMember member in guild.P2PMembers)
            if (!string.IsNullOrEmpty(member.PeerId))
                yield return member.PeerId;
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
        guild.DormRooms.TryGetValue(1, out GuildDormRoomState? room1);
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
            RankNames = guild.RankNames,
            TalentPointFromBuild = guild.TalentPointFromBuild,
            Build = guild.Build,
            GiftContribute = guild.GiftContribute,
            ContributeLeft = guild.ContributeLeft,
            DormThemeId = room1?.ThemeId ?? 0,
            DormBgmIds = room1?.BgmIds is { Count: > 0 } bgms ? [.. bgms] : null,
            DormThemes = guild.DormThemes.Count > 0 ? [.. guild.DormThemes] : null,
            DormBgms = guild.DormBgms.Count > 0 ? [.. guild.DormBgms] : null,
            HeadPortraits = guild.HeadPortraits.Count > 0 ? [.. guild.HeadPortraits] : null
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
            guild.Members.TryGetValue(uid, out GuildMemberState? ms);
            long joinedAt = ms?.JoinedAt ?? guild.CreatedAt;
            uint memberSyntheticUid = uid == guild.LeaderId && syntheticUid > 0
                ? syntheticUid
                : DeriveLocalMemberSyntheticUid(nodeId, uid);
            members.Add(new P2PGuildMemberSummary
            {
                PeerId = nodeId,
                Uid = memberSyntheticUid,
                Rank = rank,
                JoinedAt = joinedAt,
                ContributeIn7Days = RecentMemberContribution(guild, uid),
                ContributeAct = ms?.ActiveContribute ?? 0,
                ContributeHistory = ms?.TotalContribute ?? 0,
                Popularity = ms?.Popularity ?? 0,
                LastLoginTime = player.PlayerData.LastLoginTime,
                OnlineFlag = IsOnline(uid) ? 1 : 0,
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
            bool hasRec = P2PBridge.TryGetPeerRecord(remote.Uid, out P2PPeerRecord? rec)
                || P2PBridge.TryGetPeerRecordByPeerId(remote.PeerId, out rec);
            bool primaryMatch = hasRec && rec!.Uid == remote.Uid;
            bool online = primaryMatch ? rec!.Online : remote.OnlineFlag != 0;
            long lastLogin = Math.Max(primaryMatch ? rec!.UpdatedAt : 0, Math.Max(remote.LastLoginTime, remote.JoinedAt));
            members.Add(new P2PGuildMemberSummary
            {
                PeerId = remote.PeerId,
                Uid = remote.Uid,
                Rank = remote.Rank,
                JoinedAt = remote.JoinedAt,
                ContributeIn7Days = remote.ContributeIn7Days,
                ContributeAct = remote.ContributeAct,
                ContributeHistory = remote.ContributeHistory,
                Popularity = remote.Popularity,
                LastLoginTime = lastLogin,
                OnlineFlag = online ? 1 : 0,
                Profile = new P2PPeerProfile
                {
                    Name = remote.Name,
                    Level = remote.Level,
                    HeadPortraitId = remote.HeadPortraitId,
                    HeadFrameId = remote.HeadFrameId
                }
            });
        }

        List<P2PGuildNewsSummary> news = guild.News
            .OrderBy(n => n.Id)
            .TakeLast(30)
            .Select(n => new P2PGuildNewsSummary
            {
                Id = n.Id,
                MsgId = n.MsgId,
                Time = n.Time,
                Params = [.. n.Params]
            })
            .ToList();

        P2PGuildSnapshot snapshot = new()
        {
            Summary = BuildP2PSummary(guild),
            Members = members,
            News = news.Count > 0 ? news : null
        };
        while (snapshot.News is { Count: > 0 }
            && Encoding.UTF8.GetByteCount(Newtonsoft.Json.JsonConvert.SerializeObject(snapshot)) > MaxGuildSnapshotBytes)
        {
            int keep = snapshot.News.Count / 2;
            snapshot.News = keep > 0 ? snapshot.News[^keep..] : null;
        }
        if (Encoding.UTF8.GetByteCount(Newtonsoft.Json.JsonConvert.SerializeObject(snapshot)) > HardGuildSnapshotBytes)
        {
            snapshot.Summary.DormBgms = null;
            snapshot.Summary.DormThemes = null;
            snapshot.Summary.HeadPortraits = null;
        }
        return snapshot;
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
        P2PBridge.JoinGuild(guildKey, CollectGuildBootstrapPeers(guild));
        if (!guild.IsP2PShadow)
        {
            P2PGuildSnapshot snapshot = BuildP2PSnapshot(guild);
            P2PBridge.PublishGuildAnnounce(snapshot.Summary);
            P2PBridge.PublishGuildState(snapshot);
        }
    }

    internal static void PublishShadowMemberStats(Session session, Guild shadow)
    {
        if (!P2PBridge.IsEnabled || !shadow.IsP2PShadow || !shadow.Active || session.player is null)
            return;
        string guildKey = GetP2PGuildKey(shadow);
        if (string.IsNullOrEmpty(guildKey))
            return;
        long uid = session.player.PlayerData.Id;
        shadow.Members.TryGetValue(uid, out GuildMemberState? ms);
        P2PBridge.PublishGuildMemberStats(guildKey, new P2PGuildMemberStats
        {
            ContributeIn7Days = RecentMemberContribution(shadow, uid),
            ContributeAct = ms?.ActiveContribute ?? 0,
            ContributeHistory = ms?.TotalContribute ?? 0,
            Popularity = ms?.Popularity ?? 0,
            LastLoginTime = Math.Max(session.player.PlayerData.LastLoginTime, Now),
            OnlineFlag = 1,
            Profile = P2PBridge.BuildLocalProfile(session)
        });
    }

    internal static void SyncSessionGuildToP2P(Session session)
    {
        if (!P2PBridge.IsEnabled || string.IsNullOrEmpty(P2PBridge.NodeId) || session.player is null)
            return;
        Guild? guild = FindMembership(session.player.PlayerData.Id);
        if (guild is not null && guild.Active)
        {
            SyncGuildToP2P(guild);
            if (guild.IsP2PShadow)
                PublishShadowMemberStats(session, guild);
        }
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
            if (guild is not null && guild.Active)
            {
                if (synced.Add(guild.Id))
                    SyncGuildToP2P(guild);
                if (guild.IsP2PShadow)
                    PublishShadowMemberStats(session, guild);
            }
        }
    }

    internal static void OnP2PGuildMemberStats(string fromPeer, uint fromUid, string guildKey, P2PGuildMemberStats stats)
    {
        long nowTick = Environment.TickCount64;
        string rateKey = $"{guildKey}|{fromPeer}";
        if (LastMemberStatsAt.TryGetValue(rateKey, out long prevTick) && nowTick - prevTick < MemberStatsCooldownMs)
            return;
        if (LastMemberStatsAt.Count >= 1024)
            LastMemberStatsAt.Clear();
        LastMemberStatsAt[rateKey] = nowTick;

        Guild? syncAfter = null;
        lock (MembershipLock)
        {
            Guild? guild = FindHostedGuildByKey(guildKey);
            if (guild is null)
                return;
            GuildP2PMember? member = guild.P2PMembers.FirstOrDefault(m => string.Equals(m.PeerId, fromPeer, StringComparison.Ordinal));
            if (member is null)
                return;
            bool changed = false;
            if (member.ContributeIn7Days != stats.ContributeIn7Days) { member.ContributeIn7Days = stats.ContributeIn7Days; changed = true; }
            if (member.ContributeAct != stats.ContributeAct) { member.ContributeAct = stats.ContributeAct; changed = true; }
            if (member.ContributeHistory != stats.ContributeHistory) { member.ContributeHistory = stats.ContributeHistory; changed = true; }
            if (member.Popularity != stats.Popularity) { member.Popularity = stats.Popularity; changed = true; }
            if (stats.LastLoginTime > member.LastLoginTime) { member.LastLoginTime = stats.LastLoginTime; changed = true; }
            int onlineFlag = stats.OnlineFlag != 0 ? 1 : 0;
            if (member.OnlineFlag != onlineFlag) { member.OnlineFlag = onlineFlag; changed = true; }
            if (stats.Profile is { } prof)
            {
                if (!string.IsNullOrWhiteSpace(prof.Name) && !string.Equals(member.Name, prof.Name, StringComparison.Ordinal))
                {
                    member.Name = prof.Name;
                    changed = true;
                }
                if (prof.Level > 0 && member.Level != prof.Level)
                {
                    member.Level = prof.Level;
                    changed = true;
                }
                if (prof.HeadPortraitId > 0 && member.HeadPortraitId != prof.HeadPortraitId)
                {
                    member.HeadPortraitId = prof.HeadPortraitId;
                    changed = true;
                }
                if (member.HeadFrameId != prof.HeadFrameId)
                {
                    member.HeadFrameId = prof.HeadFrameId;
                    changed = true;
                }
            }
            if (!changed)
                return;
            guild.SaveChecked();
            syncAfter = guild;
        }
        if (syncAfter is not null)
            SyncGuildToP2P(syncAfter);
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
            JoinedAt = m.JoinedAt,
            ContributeIn7Days = Math.Max(0, m.ContributeIn7Days),
            ContributeAct = Math.Max(0, m.ContributeAct),
            ContributeHistory = Math.Max(0, m.ContributeHistory),
            Popularity = Math.Max(0, m.Popularity),
            LastLoginTime = Math.Max(0, m.LastLoginTime),
            OnlineFlag = m.OnlineFlag != 0 ? 1 : 0
        }).ToList();

    private static List<GuildNewsEntry> ToGuildNewsList(IEnumerable<P2PGuildNewsSummary>? news)
    {
        if (news is null)
            return [];
        List<GuildNewsEntry> result = [];
        foreach (P2PGuildNewsSummary item in news.OrderBy(n => n.Id))
        {
            if (item.Id <= 0 || !NewsTemplates.Value.ContainsKey(item.MsgId))
                continue;
            List<string> cleanParams = (item.Params ?? [])
                .Take(8)
                .Select(p => P2PBridge.SanitizeUntrustedText(p, 64))
                .ToList();
            if (FormatGuildNewsContent(item.MsgId, cleanParams) is null)
                continue;
            result.Add(new GuildNewsEntry
            {
                Id = item.Id,
                MsgId = item.MsgId,
                Time = item.Time,
                Params = cleanParams
            });
        }
        int cap = Math.Max(1, Setting("GuildNewsMaxCount"));
        if (result.Count > cap)
            result.RemoveRange(0, result.Count - cap);
        return result;
    }

    private static GuildDormRoomState? TryBuildShadowDormRoom(P2PGuildSummary summary)
    {
        if (summary.DormThemeId <= 0)
            return null;
        GuildDormRoomThemeTable? theme = TableReaderV2.Parse<GuildDormRoomThemeTable>()
            .FirstOrDefault(row => row.RoomId == 1 && row.Id == summary.DormThemeId);
        if (theme is null)
            return null;
        List<int> validBgms = [];
        if (summary.DormBgmIds is { Count: > 0 })
        {
            HashSet<int> knownBgms = TableReaderV2.Parse<GuildDormBgmTable>().Select(row => row.Id).ToHashSet();
            validBgms = summary.DormBgmIds.Where(knownBgms.Contains).Distinct().Take(64).ToList();
        }
        if (validBgms.Count == 0)
            validBgms = GuildDormModule.DefaultBgm(theme);
        return new GuildDormRoomState { ThemeId = theme.Id, BgmIds = validBgms };
    }

    private static bool TryAppendSystemChatDeduped(Guild guild, NotifyChatMessage message)
    {
        int start = Math.Max(0, guild.ChatHistory.Count - 16);
        for (int i = guild.ChatHistory.Count - 1; i >= start; i--)
        {
            try
            {
                NotifyChatMessage? existing = JsonSerializer.Deserialize<NotifyChatMessage>(guild.ChatHistory[i]);
                if (existing is { MsgType: ChatMsgType.System }
                    && existing.CreateTime == message.CreateTime
                    && string.Equals(existing.Content, message.Content, StringComparison.Ordinal))
                    return false;
            }
            catch (JsonException) { }
        }
        guild.ChatHistory.Add(JsonSerializer.Serialize(message));
        int excess = guild.ChatHistory.Count - Setting("GuildChatMaxCount");
        if (excess > 0)
            guild.ChatHistory.RemoveRange(0, excess);
        return true;
    }

    private static bool P2PMemberSnapshotsEqual(List<GuildP2PMember> a, List<GuildP2PMember> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            GuildP2PMember x = a[i], y = b[i];
            if (!string.Equals(x.PeerId, y.PeerId, StringComparison.Ordinal)
                || x.Uid != y.Uid
                || !string.Equals(x.Name, y.Name, StringComparison.Ordinal)
                || x.Level != y.Level
                || x.HeadPortraitId != y.HeadPortraitId
                || x.HeadFrameId != y.HeadFrameId
                || x.Rank != y.Rank
                || x.ContributeIn7Days != y.ContributeIn7Days
                || x.ContributeAct != y.ContributeAct
                || x.ContributeHistory != y.ContributeHistory
                || x.Popularity != y.Popularity
                || x.OnlineFlag != y.OnlineFlag)
                return false;
        }
        return true;
    }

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
                    online.SendPush(new NotifyGuildEvent { Type = 6, Value = 0 });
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
        NotifyChatMessage? sysChat = null;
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
                    long now = Now;
                    string memberName = P2PBridge.SanitizeUntrustedText(profile?.Name, 64);
                    guild.P2PMembers.Add(new GuildP2PMember
                    {
                        PeerId = fromPeer,
                        Uid = fromUid,
                        Name = memberName,
                        Level = level,
                        HeadPortraitId = profile?.HeadPortraitId ?? 0,
                        HeadFrameId = profile?.HeadFrameId ?? 0,
                        Rank = 4,
                        JoinedAt = now,
                        LastLoginTime = now,
                        OnlineFlag = 1
                    });
                    guild.P2PApplications.RemoveAll(a => string.Equals(a.PeerId, fromPeer, StringComparison.Ordinal));
                    sysChat = AddNewsDirect(guild, 1013, P2PBridge.FormatPeerDisplayName(fromPeer, memberName));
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
        if (sysChat is not null)
            P2PBridge.PublishGuildSystemChat(guildKey, sysChat);
        if (syncAfter is not null)
            SyncGuildToP2P(syncAfter);
    }

    internal static void OnP2PGuildApplyAck(string fromPeer, string guildKey, bool approved, P2PGuildSnapshot? snapshot)
    {
        long applicantUid;
        bool applied = false;
        bool failedCollision = false;
        string[] bootstrapPeers = [];
        Guild? joinedShadow = null;
        lock (MembershipLock)
        {
            if (!P2PBridge.TryGetOutboundGuildApplicant(fromPeer, guildKey, out applicantUid)) return;
            if (approved && snapshot is not null)
            {
                applied = ApplyP2PShadowGuildLocked(applicantUid, fromPeer, guildKey, snapshot, out failedCollision);
                if (applied && !failedCollision)
                {
                    joinedShadow = FindMembership(applicantUid);
                    if (joinedShadow is not null)
                        bootstrapPeers = CollectGuildBootstrapPeers(joinedShadow).ToArray();
                }
            }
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
        P2PBridge.JoinGuild(guildKey, bootstrapPeers);
        if (Server.Instance.SessionFromUID(applicantUid) is { player: not null } applicantSession)
        {
            P2PBridge.SyncLocalProfile(applicantSession);
            if (joinedShadow is not null)
                PublishShadowMemberStats(applicantSession, joinedShadow);
        }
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

        List<GuildNewsEntry> news = ToGuildNewsList(snapshot.News);
        Guild shadow = new()
        {
            Id = snapshot.Summary.GuildId,
            Name = snapshot.Summary.Name,
            IconId = snapshot.Summary.IconId,
            Level = Math.Clamp(snapshot.Summary.Level, 1, MaxGuildLevel.Value),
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
            P2PContributeIn7Days = Math.Max(0, snapshot.Summary.ContributeIn7Days),
            TalentPointFromBuild = Math.Max(0, snapshot.Summary.TalentPointFromBuild),
            Build = Math.Max(0, snapshot.Summary.Build),
            GiftContribute = Math.Max(0, snapshot.Summary.GiftContribute),
            ContributeLeft = Math.Max(0, snapshot.Summary.ContributeLeft),
            DormThemes = snapshot.Summary.DormThemes is { Count: > 0 } dt ? [.. dt] : [],
            DormBgms = snapshot.Summary.DormBgms is { Count: > 0 } db ? [.. db] : [],
            HeadPortraits = snapshot.Summary.HeadPortraits is { Count: > 0 } hp ? [.. hp] : [],
            News = news,
            NextSocialSequence = 0,
            MemberIds = [applicantUid],
            Members = new() { [applicantUid] = new GuildMemberState { Rank = myRank, JoinedAt = Now } }
        };
        if (TryBuildShadowDormRoom(snapshot.Summary) is { } dormRoom)
            shadow.DormRooms[1] = dormRoom;
        foreach (GuildNewsEntry entry in news)
        {
            if (!NewsTemplates.Value.TryGetValue(entry.MsgId, out var tmpl) || tmpl.ShowChat != 1)
                continue;
            string? text = FormatGuildNewsContent(entry.MsgId, entry.Params);
            if (text is null)
                continue;
            TryAppendSystemChatDeduped(shadow, BuildGuildSystemChatMessage(shadow, text, entry.Time));
        }

        Guild persisted;
        try
        {
            persisted = Guild.UpsertP2PShadow(shadow);
        }
        catch (Exception ex) when (ex is MongoWriteException or InvalidOperationException)
        {
            Server.log.Warn($"ApplyP2PShadowGuildLocked failed for {guildKey}: {ex.Message}");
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
        NotifyChatMessage? sysChat = null;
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
                        string memberName = P2PBridge.SanitizeUntrustedText(profile?.Name, 64);
                        guild.P2PMembers.Add(new GuildP2PMember
                        {
                            PeerId = fromPeer,
                            Uid = fromUid,
                            Name = memberName,
                            Level = level,
                            HeadPortraitId = profile?.HeadPortraitId ?? 0,
                            HeadFrameId = profile?.HeadFrameId ?? 0,
                            Rank = 4,
                            JoinedAt = now,
                            LastLoginTime = now,
                            OnlineFlag = 1
                        });
                        guild.P2PApplications.RemoveAll(a => string.Equals(a.PeerId, fromPeer, StringComparison.Ordinal));
                        sysChat = AddNewsDirect(guild, 1013, P2PBridge.FormatPeerDisplayName(fromPeer, memberName));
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
        if (sysChat is not null)
            P2PBridge.PublishGuildSystemChat(guildKey, sysChat);
        if (syncAfter is not null)
            SyncGuildToP2P(syncAfter);
    }

    internal static void OnP2PGuildStateSync(string fromPeer, P2PGuildSnapshot snapshot)
    {
        if (string.IsNullOrEmpty(snapshot.Summary.GuildKey)
            || !snapshot.Summary.GuildKey.StartsWith(fromPeer + ":", StringComparison.Ordinal))
            return;
        string? localNodeId = P2PBridge.NodeId;
        (long GuildId, object Payload)? dormBroadcast = null;
        string? rejoinGuildKey = null;
        string[]? rejoinPeers = null;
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
            bool rankNamesChanged = !string.Equals(shadow.RankNames, snapshot.Summary.RankNames, StringComparison.Ordinal);
            List<GuildP2PMember> nextMembers = ToP2PMemberList(snapshot.Members);
            bool membersChanged = !P2PMemberSnapshotsEqual(shadow.P2PMembers, nextMembers);
            bool goodsChanged = false;
            if (snapshot.Summary.DormThemes is { Count: > 0 } dt && !shadow.DormThemes.SequenceEqual(dt))
            {
                shadow.DormThemes = [.. dt];
                goodsChanged = true;
            }
            if (snapshot.Summary.DormBgms is { Count: > 0 } db && !shadow.DormBgms.SequenceEqual(db))
            {
                shadow.DormBgms = [.. db];
                goodsChanged = true;
            }
            if (snapshot.Summary.HeadPortraits is { Count: > 0 } hp && !shadow.HeadPortraits.SequenceEqual(hp))
            {
                shadow.HeadPortraits = [.. hp];
                goodsChanged = true;
            }

            bool dormChanged = false;
            if (TryBuildShadowDormRoom(snapshot.Summary) is { } nextRoom)
            {
                shadow.DormRooms.TryGetValue(1, out GuildDormRoomState? prevRoom);
                int prevThemeId = prevRoom?.ThemeId ?? GuildDormModule.Theme(shadow, 1).Id;
                bool themeChanged = prevThemeId != nextRoom.ThemeId;
                bool bgmChanged = prevRoom is null || !prevRoom.BgmIds.SequenceEqual(nextRoom.BgmIds);
                shadow.DormRooms[1] = nextRoom;
                if (themeChanged)
                {
                    dormChanged = true;
                    dormBroadcast = (shadow.Id, new NotifyGuildDormThemeChanged { RoomId = 1, ThemeId = nextRoom.ThemeId });
                }
                else if (bgmChanged)
                {
                    dormChanged = true;
                    dormBroadcast = (shadow.Id, new NotifyGuildDormBgmChanged { BgmIds = [.. nextRoom.BgmIds] });
                }
            }

            bool newsChatAdded = false;
            List<NotifyChatMessage>? newSystemChats = null;
            if (snapshot.News is { Count: > 0 })
            {
                long prevMaxNewsId = shadow.News.Count > 0 ? shadow.News.Max(n => n.Id) : 0;
                List<GuildNewsEntry> syncedNews = ToGuildNewsList(snapshot.News);
                if (syncedNews.Count > 0)
                {
                    shadow.News = syncedNews;
                    foreach (GuildNewsEntry entry in syncedNews.Where(n => n.Id > prevMaxNewsId))
                    {
                        if (!NewsTemplates.Value.TryGetValue(entry.MsgId, out var tmpl) || tmpl.ShowChat != 1)
                            continue;
                        string? text = FormatGuildNewsContent(entry.MsgId, entry.Params);
                        if (text is null)
                            continue;
                        NotifyChatMessage sysMsg = BuildGuildSystemChatMessage(shadow, text, entry.Time);
                        if (TryAppendSystemChatDeduped(shadow, sysMsg))
                        {
                            newsChatAdded = true;
                            (newSystemChats ??= []).Add(sysMsg);
                        }
                    }
                }
            }

            int nextLevel = Math.Clamp(snapshot.Summary.Level, 1, MaxGuildLevel.Value);
            int nextContribute7 = Math.Max(0, snapshot.Summary.ContributeIn7Days);
            int nextTalentPoints = Math.Max(0, snapshot.Summary.TalentPointFromBuild);
            int nextBuild = Math.Max(0, snapshot.Summary.Build);
            int nextGiftContribute = Math.Max(0, snapshot.Summary.GiftContribute);
            int nextContributeLeft = Math.Max(0, snapshot.Summary.ContributeLeft);
            bool metaChanged = nameChanged
                || rankNamesChanged
                || goodsChanged
                || membersChanged
                || dormChanged
                || newsChatAdded
                || shadow.IconId != snapshot.Summary.IconId
                || shadow.Level != nextLevel
                || !string.Equals(shadow.Declaration, snapshot.Summary.Declaration, StringComparison.Ordinal)
                || !string.Equals(shadow.Notice, snapshot.Summary.Notice, StringComparison.Ordinal)
                || shadow.Option != snapshot.Summary.Option
                || shadow.MinLevel != Math.Max(1, snapshot.Summary.MinLevel)
                || !string.Equals(shadow.P2PLeaderName, snapshot.Summary.LeaderName, StringComparison.Ordinal)
                || shadow.P2PContributeIn7Days != nextContribute7
                || shadow.TalentPointFromBuild != nextTalentPoints
                || shadow.Build != nextBuild
                || shadow.GiftContribute != nextGiftContribute
                || shadow.ContributeLeft != nextContributeLeft;

            shadow.Name = snapshot.Summary.Name;
            shadow.IconId = snapshot.Summary.IconId;
            shadow.Level = nextLevel;
            shadow.Declaration = snapshot.Summary.Declaration;
            shadow.Notice = snapshot.Summary.Notice;
            shadow.Option = snapshot.Summary.Option;
            shadow.MinLevel = Math.Max(1, snapshot.Summary.MinLevel);
            shadow.MaxMembers = Math.Max(1, snapshot.Summary.MaxMembers);
            shadow.RankNames = snapshot.Summary.RankNames;
            shadow.P2PLeaderName = snapshot.Summary.LeaderName;
            shadow.P2PMembers = nextMembers;
            shadow.P2PContributeIn7Days = nextContribute7;
            shadow.TalentPointFromBuild = nextTalentPoints;
            shadow.Build = nextBuild;
            shadow.GiftContribute = nextGiftContribute;
            shadow.ContributeLeft = nextContributeLeft;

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

            if (rankNamesChanged)
                BroadcastToLocalGuildMembers(shadow, new NotifyRankName { AllRankName = shadow.RankNames });
            if (goodsChanged)
                BroadcastToLocalGuildMembers(shadow, GoodsProjection(shadow));
            if (newSystemChats is not null)
                foreach (NotifyChatMessage sysMsg in newSystemChats)
                    BroadcastToLocalGuildMembers(shadow, sysMsg);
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
            if (membersChanged)
            {
                rejoinGuildKey = shadow.P2PGuildKey;
                rejoinPeers = CollectGuildBootstrapPeers(shadow).ToArray();
            }
        }
        if (dormBroadcast is { } dbcast)
            GuildDormRoomWorld.Broadcast(dbcast.GuildId, 1, 0, dbcast.Payload);
        if (!string.IsNullOrEmpty(rejoinGuildKey) && rejoinPeers is { Length: > 0 })
            P2PBridge.JoinGuild(rejoinGuildKey, rejoinPeers);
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
            if (message.MsgType == ChatMsgType.System)
            {
                if (!isShadowHost)
                    return;
                message.MessageId = checked((int)++guild.NextSocialSequence);
                message.ChannelType = ChatChannelType.Guild;
                message.TargetId = guild.Id;
                message.SenderId = 0;
                message.NickName = string.Empty;
                message.Icon = 0;
                message.HeadFrameId = 0;
                message.NameplateId = 0;
                message.CurrMedalId = 0;
                message.ChatBoardId = 0;
                message.GuildName = guild.Name;
                message.GuildRankLevel = 1;
                if (!TryAppendSystemChatDeduped(guild, message))
                    return;
                guild.SaveChecked();
                BroadcastToLocalGuildMembers(guild, message);
                return;
            }
            if (member is null && !isShadowHost)
                return;
            int authoritativeRank = member is not null ? Math.Clamp(member.Rank, 1, 5) : 1;
            message.MessageId = checked((int)++guild.NextSocialSequence);
            message.ChannelType = ChatChannelType.Guild;
            message.TargetId = guild.Id;
            message.GuildName = guild.Name;
            message.GuildRankLevel = authoritativeRank;
            guild.ChatHistory.Add(JsonSerializer.Serialize(message));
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
        NotifyChatMessage? sysChat = null;
        lock (MembershipLock)
        {
            Guild? guild = FindAnyActiveGuildByKey(guildKey);
            if (guild is null)
                return;
            GuildP2PMember? leaving = guild.P2PMembers.FirstOrDefault(m => string.Equals(m.PeerId, fromPeer, StringComparison.Ordinal));
            int removed = guild.P2PMembers.RemoveAll(m => string.Equals(m.PeerId, fromPeer, StringComparison.Ordinal));
            int removedApps = guild.P2PApplications.RemoveAll(a => string.Equals(a.PeerId, fromPeer, StringComparison.Ordinal));
            if (removed == 0 && removedApps == 0)
                return;
            if (!guild.IsP2PShadow && removed > 0)
                sysChat = AddNewsDirect(guild, 1014, P2PBridge.FormatPeerDisplayName(fromPeer, leaving?.Name));
            guild.SaveChecked();
            if (removed > 0)
            {
                if (!guild.IsP2PShadow)
                    syncAfter = guild;
                foreach (long uid in guild.MemberIds)
                {
                    Session? online = Server.Instance.SessionFromUID(uid);
                    if (online?.player is not null)
                        online.SendPush(BuildLoginData(guild, uid, online.player.GuildState));
                }
            }
        }
        if (sysChat is not null)
            P2PBridge.PublishGuildSystemChat(guildKey, sysChat);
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
