using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.Table.V2.share.guild;
using MongoDB.Driver;
using System.Globalization;
using System.Text.Json;

namespace AscNet.GameServer.Handlers;

internal partial class GuildModule
{
    private static readonly Lazy<Dictionary<int, GuildNewsTable>> NewsTemplates = new(() => TableReaderV2.Parse<GuildNewsTable>().ToDictionary(row => row.Id));

    internal static void RecordContributionRankEntry(Guild guild)
    {
        if (guild.ContributionRankEnteredAt == 0) guild.ContributionRankEnteredAt = Now;
    }

    internal static string? FormatGuildNewsContent(int msgId, IReadOnlyList<string> values)
    {
        if (!NewsTemplates.Value.TryGetValue(msgId, out GuildNewsTable? template))
            return null;
        try
        {
            return string.Format(CultureInfo.InvariantCulture, template.Content, values.Cast<object>().ToArray());
        }
        catch (FormatException)
        {
            return null;
        }
    }

    internal static NotifyChatMessage BuildGuildSystemChatMessage(Guild guild, string content, long createTime) => new()
    {
        MessageId = checked((int)++guild.NextSocialSequence),
        ChannelType = ChatChannelType.Guild,
        MsgType = ChatMsgType.System,
        SenderId = 0,
        TargetId = guild.Id,
        CreateTime = createTime > 0 ? createTime : Now,
        NickName = string.Empty,
        Content = content,
        GuildName = guild.Name,
        GuildRankLevel = 1
    };

    private static void TrimGuildNews(Guild guild, int group)
    {
        int limit = Setting(group == 2 ? "GuildPlayerNewsMaxCount" : "GuildNewsMaxCount");
        int excess = guild.News.Count(entry => NewsTemplates.Value.TryGetValue(entry.MsgId, out var row) && row.Group == group) - limit;
        if (excess > 0)
        {
            HashSet<long> remove = guild.News
                .Where(entry => NewsTemplates.Value.TryGetValue(entry.MsgId, out var row) && row.Group == group)
                .OrderBy(entry => entry.Id).Take(excess).Select(entry => entry.Id).ToHashSet();
            guild.News.RemoveAll(entry => remove.Contains(entry.Id));
        }
    }

    internal static NotifyChatMessage? AddNewsDirect(Guild guild, int templateId, params object[] arguments)
    {
        if (!NewsTemplates.Value.TryGetValue(templateId, out GuildNewsTable? template))
            return null;
        List<string> values = arguments.Select(value => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty).ToList();
        string? content = FormatGuildNewsContent(templateId, values);
        if (content is null)
            return null;
        long now = Now;
        guild.News.Add(new GuildNewsEntry { Id = ++guild.NextSocialSequence, MsgId = templateId, Time = now, Params = values });
        TrimGuildNews(guild, template.Group);
        if (template.ShowChat != 1)
            return null;
        NotifyChatMessage message = BuildGuildSystemChatMessage(guild, content, now);
        guild.ChatHistory.Add(JsonSerializer.Serialize(message));
        int excess = guild.ChatHistory.Count - Setting("GuildChatMaxCount");
        if (excess > 0) guild.ChatHistory.RemoveRange(0, excess);
        BroadcastToLocalGuildMembers(guild, message);
        return message;
    }

    internal static void AddNews(GuildMutation mutation, int templateId, params object[] arguments)
    {
        GuildNewsTable template = NewsTemplates.Value[templateId];
        Guild guild = mutation.Guild;
        List<string> values = arguments.Select(value => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty).ToList();
        string content = string.Format(CultureInfo.InvariantCulture, template.Content, values.Cast<object>().ToArray());
        long now = Now;
        guild.News.Add(new GuildNewsEntry { Id = ++guild.NextSocialSequence, MsgId = templateId, Time = now, Params = values });
        TrimGuildNews(guild, template.Group);
        if (template.ShowChat == 1)
        {
            NotifyChatMessage message = ChatModule.BuildNotifyChatMessage(mutation.ActorSession, new ChatData { ChannelType = ChatChannelType.Guild, MsgType = ChatMsgType.System, Content = content });
            message.CreateTime = now;
            message.GuildName = guild.Name;
            message.GuildRankLevel = Rank(guild, mutation.ActorSession.player.PlayerData.Id);
            AppendGuildChat(mutation, message);
            if (!guild.IsP2PShadow)
                mutation.P2PSystemChats.Add(message);
        }
    }

    private static void AppendGuildChat(GuildMutation mutation, NotifyChatMessage message)
    {
        Guild guild = mutation.Guild;
        message.MessageId = checked((int)++guild.NextSocialSequence);
        message.ChannelType = ChatChannelType.Guild;
        message.TargetId = guild.Id;
        // XChatData consumes the NotifyChatMessage shape, including HeadFrameId and BabelTowerTitleInfo.
        guild.ChatHistory.Add(JsonSerializer.Serialize(message));
        int excess = guild.ChatHistory.Count - Setting("GuildChatMaxCount");
        if (excess > 0) guild.ChatHistory.RemoveRange(0, excess);
        mutation.Broadcast(message);
    }

    internal static void SendGuildChat(Session session, NotifyChatMessage message)
    {
        Guild guild = RequireMembership(session, allowTourist: true);
        CommitTarget(session, guild, mutation =>
        {
            Require(mutation.Guild.MemberIds.Contains(session.player.PlayerData.Id), 20033016);
            message.GuildName = mutation.Guild.Name;
            message.GuildRankLevel = Rank(mutation.Guild, session.player.PlayerData.Id);
            AppendGuildChat(mutation, message);
        }, requireMembership: true, allowTourist: true);
        string guildKey = GetP2PGuildKey(guild);
        if (!string.IsNullOrEmpty(guildKey))
            P2P.P2PBridge.PublishGuildChat(session, guildKey, message);
    }

    [RequestPacketHandler("GuildListChatRequest")]
    public static void GuildListChatRequestHandler(Session session, Packet.Request packet)
    {
        GuildListChatResponse response = new();
        try
        {
            lock (MembershipLock)
            {
                Guild? guild = FindMembership(session.player.PlayerData.Id);
                Require(guild is not null, 20063211);
                response.ChatList = guild!.ChatHistory.TakeLast(Setting("GuildChatMaxCount")).ToList();
            }
        }
        catch (Exception exception) { response.Code = Failure(exception, 20063212); }
        session.SendResponse(response, packet.Id);
    }

    [RequestPacketHandler("GuildListNewsRequest")]
    public static void GuildListNewsRequestHandler(Session session, Packet.Request packet)
    {
        GuildListNewsResponse response = new();
        try
        {
            GuildListNewsRequest request = packet.Deserialize<GuildListNewsRequest>();
            lock (MembershipLock)
            {
                Guild? guild = FindMembership(session.player.PlayerData.Id);
                Require(guild is not null, 20063108);
                Require(request.NewsType is >= 1 and <= 3 && request.PageNo >= 0, 5);
                List<GuildNewsEntry> news = guild!.News.Where(entry => NewsTemplates.Value.TryGetValue(entry.MsgId, out var row) && (request.NewsType == 3 || row.Group == request.NewsType)).OrderBy(entry => entry.Id).ToList();
                int pageSize = Setting("GuildNewsCountPerPage");
                response.MaxPageNo = (news.Count + pageSize - 1) / pageSize;
                int page = request.PageNo == 0 ? response.MaxPageNo : request.PageNo;
                Require(page <= response.MaxPageNo, 5);
                if (page > 0) response.News = news.Skip((page - 1) * pageSize).Take(pageSize).ToList();
            }
        }
        catch (Exception exception) { response.Code = Failure(exception, 20063110); }
        session.SendResponse(response, packet.Id);
    }

    [RequestPacketHandler("GuildListRankRequest")]
    public static void GuildListRankRequestHandler(Session session, Packet.Request packet)
    {
        GuildListRankResponse response = new();
        try
        {
            GuildListRankRequest request = packet.Deserialize<GuildListRankRequest>();
            lock (MembershipLock)
            {
                Guild? own = FindMembership(session.player.PlayerData.Id);
                Require(own is not null, 20063232);
                Require(request.Order is >= 1 and <= 3, 5);
                int gloryMax = Setting("GuildGloryMaxLevel");
                int gloryPerLevel = Setting("GuildGloryPointsPerLevel");
                int Score(Guild guild) => request.Order switch
                {
                    1 => RecentContribution(guild),
                    2 => guild.Level,
                    _ => Math.Min(gloryMax, guild.TalentPointFromBuild / gloryPerLevel)
                };
                int RemoteScore(P2P.P2PGuildSummary remote) => request.Order switch
                {
                    1 => remote.ContributeIn7Days,
                    2 => remote.Level,
                    _ => Math.Min(gloryMax, remote.TalentPointFromBuild / gloryPerLevel)
                };

                List<(uint GuildId, string GuildName, int IconId, int MemberCount, int Score, long EnteredAt)> candidates = [];
                HashSet<uint> seenIds = [];
                HashSet<string> seenKeys = new(StringComparer.Ordinal);
                foreach (Guild guild in Guild.AllActive())
                {
                    if (!seenIds.Add(guild.Id)) continue;
                    string key = GetP2PGuildKey(guild);
                    if (!string.IsNullOrEmpty(key)) seenKeys.Add(key);
                    candidates.Add((guild.Id, guild.Name, guild.IconId, TotalRegularMemberCount(guild), Score(guild),
                        request.Order == 1 && guild.ContributionRankEnteredAt > 0 ? guild.ContributionRankEnteredAt : long.MaxValue));
                }
                foreach (P2P.P2PGuildSummary remote in P2P.P2PBridge.SnapshotRemoteGuilds())
                {
                    if (!remote.Active) continue;
                    if (!string.IsNullOrEmpty(remote.GuildKey) && !seenKeys.Add(remote.GuildKey)) continue;
                    if (!seenIds.Add(remote.GuildId)) continue;
                    candidates.Add((remote.GuildId, remote.Name, remote.IconId, remote.MemberCount, RemoteScore(remote), long.MaxValue));
                }

                // Local-server tie policy: first contribution leaderboard entry, then stable guild ID.
                var ranked = candidates
                    .OrderByDescending(entry => entry.Score)
                    .ThenBy(entry => entry.EnteredAt)
                    .ThenBy(entry => entry.GuildId)
                    .ToList();
                int rank = ranked.FindIndex(entry => entry.GuildId == own!.Id) + 1;
                int cap = Setting("GuildRankListCount");
                response.MyRankNum = rank <= cap ? rank : (double)rank / ranked.Count;
                response.RankList = ranked.Take(cap).Select(entry => new GuildRankEntry
                {
                    GuildId = entry.GuildId, GuildName = entry.GuildName, IconId = entry.IconId,
                    MemberCount = entry.MemberCount, Score = entry.Score
                }).ToList();
            }
        }
        catch (Exception exception) { response.Code = Failure(exception, 20063233); }
        session.SendResponse(response, packet.Id);
    }

    internal static GuildRecruitPlayer SocialPlayer(Player player) =>
        SocialPlayer(player, Inventory.collection.Find(inventory => inventory.Uid == player.PlayerData.Id).FirstOrDefault()?.Items.FirstOrDefault(item => item.Id == 39)?.Count ?? 0);

    private static GuildRecruitPlayer SocialPlayer(Player player, long guildCoin)
    {
        long uid = player.PlayerData.Id;
        return new GuildRecruitPlayer
        {
            PlayerId = uid, PlayerName = player.PlayerData.Name, Level = checked((int)player.PlayerData.Level),
            HeadPortraitId = checked((int)player.PlayerData.CurrHeadPortraitId), HeadFrameId = checked((int)player.PlayerData.CurrHeadFrameId),
            GuildCoin = guildCoin,
            LastLoginTime = player.PlayerData.LastLoginTime, OnlineFlag = IsOnline(uid) ? 1 : 0
        };
    }

    [RequestPacketHandler("GuildRecruitRecommendRequest")]
    public static void GuildRecruitRecommendRequestHandler(Session session, Packet.Request packet)
    {
        GuildRecruitRecommendResponse response = new();
        try
        {
            GuildRecruitRecommendRequest request = packet.Deserialize<GuildRecruitRecommendRequest>();
            int minLevel, pageSize;
            HashSet<long> members;
            HashSet<string> p2pMemberPeers;
            HashSet<string> p2pInvitedPeers;
            long now = Now;
            lock (MembershipLock)
            {
                Guild? guild = FindMembership(session.player.PlayerData.Id);
                Require(guild is not null, 20063146);
                Require(Rank(guild!, session.player.PlayerData.Id) is 1 or 2, 20063150);
                Require(request.PageNo > 0, 5);
                minLevel = Math.Max(guild!.MinLevel, Setting("GuildPlayerRecommendLevel"));
                pageSize = Setting("GuildPlayerRecommendCountPage");
                members = Guild.AllActive().SelectMany(value => value.MemberIds).ToHashSet();
                p2pMemberPeers = guild.P2PMembers.Select(m => m.PeerId).ToHashSet(StringComparer.Ordinal);
                p2pInvitedPeers = guild.P2PInvites.Where(i => i.ExpiresAt > now).Select(i => i.PeerId).ToHashSet(StringComparer.Ordinal);
            }
            List<GuildRecruitPlayer> combined = [];
            foreach (P2P.P2PPeerRecord remote in P2P.P2PBridge.SnapshotPeers())
            {
                if (!remote.Online) continue;
                if (remote.Profile is null || (string.IsNullOrWhiteSpace(remote.Profile.Name) && remote.Profile.Level <= 0)) continue;
                int remoteLevel = Math.Max(1, remote.Profile.Level);
                if (remoteLevel < minLevel) continue;
                if (!string.IsNullOrWhiteSpace(remote.Profile.GuildName)) continue;
                if (p2pMemberPeers.Contains(remote.PeerId) || p2pInvitedPeers.Contains(remote.PeerId)) continue;
                if (session.player.Social.Blocked.ContainsKey(remote.Uid)) continue;
                combined.Add(new GuildRecruitPlayer
                {
                    PlayerId = remote.Uid,
                    PlayerName = P2P.P2PBridge.DisplayName(remote.PeerId, remote.Profile),
                    Level = remoteLevel,
                    HeadPortraitId = (int)(remote.Profile.HeadPortraitId > 0 ? remote.Profile.HeadPortraitId : P2P.P2PBridge.DefaultHeadPortraitId),
                    HeadFrameId = (int)(remote.Profile.HeadFrameId > 0 ? remote.Profile.HeadFrameId : (uint)P2P.P2PBridge.DefaultHeadFrameId),
                    GuildCoin = 0,
                    LastLoginTime = remote.UpdatedAt,
                    OnlineFlag = 1
                });
            }
            int maxRecommend = Setting("GuildPlayerRecommendCount");
            if (combined.Count < maxRecommend)
            {
                List<Player> localPlayers = Player.collection.Find(player => player.PlayerData.Level >= minLevel).ToEnumerable()
                    .Where(player => !members.Contains(player.PlayerData.Id) && player.GuildState.JoinCdEnd <= now)
                    .OrderByDescending(player => IsOnline(player.PlayerData.Id)).ThenByDescending(player => player.PlayerData.LastLoginTime).ThenBy(player => player.PlayerData.Id)
                    .Take(maxRecommend - combined.Count)
                    .ToList();
                Dictionary<long, long> guildCoins = FetchGuildCoins(localPlayers.Select(player => player.PlayerData.Id).Distinct().ToArray());
                combined.AddRange(localPlayers.Select(player => SocialPlayer(player, guildCoins.GetValueOrDefault(player.PlayerData.Id))));
            }
            response.RecommendData = combined
                .Take(maxRecommend)
                .Skip((int)Math.Min(int.MaxValue, (long)(request.PageNo - 1) * pageSize))
                .Take(pageSize)
                .ToList();
        }
        catch (Exception exception) { response.Code = Failure(exception, 20063147); }
        session.SendResponse(response, packet.Id);
    }
}
