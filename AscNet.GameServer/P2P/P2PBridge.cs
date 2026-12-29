using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers;
using AscNet.Logging;
using AscNet.Table.V2.share.guild;
using AscNet.Table.V2.share.guilddorm;
using AscNet.Table.V2.share.headportrait;
using MongoDB.Bson;
using MongoDB.Driver;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AscNet.GameServer.P2P;

public sealed class P2PPeerProfile
{
    [JsonProperty("name")] public string Name { get; set; } = string.Empty;
    [JsonProperty("level")] public int Level { get; set; }
    [JsonProperty("honor_level")] public int HonorLevel { get; set; }
    [JsonProperty("head_portrait_id")] public uint HeadPortraitId { get; set; }
    [JsonProperty("head_frame_id")] public uint HeadFrameId { get; set; }
    [JsonProperty("medal_id")] public uint MedalId { get; set; }
    [JsonProperty("nameplate_id")] public int NameplateId { get; set; }
    [JsonProperty("sign")] public string Sign { get; set; } = string.Empty;
    [JsonProperty("likes")] public int Likes { get; set; }
    [JsonProperty("guild_name")] public string GuildName { get; set; } = string.Empty;
}

public sealed record P2PPeerRecord(string PeerId, uint Uid, bool Online, P2PPeerProfile? Profile, long UpdatedAt);

public sealed class P2PBigWorldPeerState
{
    [JsonProperty("level_id")] public int LevelId { get; set; }
    [JsonProperty("player_name")] public string PlayerName { get; set; } = string.Empty;
    [JsonProperty("npc_id")] public int NpcId { get; set; }
    [JsonProperty("character_id")] public int CharacterId { get; set; }
    [JsonProperty("fashion_id")] public int FashionId { get; set; }
    [JsonProperty("fashion_color_id")] public int FashionColorId { get; set; }
    [JsonProperty("style_type")] public int StyleType { get; set; }
    [JsonProperty("is_player_self")] public bool IsPlayerSelf { get; set; }
    [JsonProperty("gender")] public int Gender { get; set; }
    [JsonProperty("parts")] public List<int[]> Parts { get; set; } = [];
    [JsonProperty("x")] public float X { get; set; }
    [JsonProperty("y")] public float Y { get; set; }
    [JsonProperty("z")] public float Z { get; set; }
    [JsonProperty("qx")] public float Qx { get; set; }
    [JsonProperty("qy")] public float Qy { get; set; }
    [JsonProperty("qz")] public float Qz { get; set; }
    [JsonProperty("qw")] public float Qw { get; set; }
    [JsonProperty("pos_sync_type")] public int PosSyncType { get; set; }
    [JsonProperty("rot_sync_type")] public int RotSyncType { get; set; }
    [JsonProperty("move_type")] public int MoveType { get; set; }
    [JsonProperty("on_air_type")] public int OnAirType { get; set; }
    [JsonProperty("is_on_move_platform")] public bool IsOnMovePlatform { get; set; }
    [JsonProperty("is_sitting")] public bool IsSitting { get; set; }
    [JsonProperty("sit_pos")] public float[]? SitPos { get; set; }
    [JsonProperty("sit_rot")] public float[]? SitRot { get; set; }
    [JsonProperty("pose_action_id")] public int PoseActionId { get; set; }
}

public sealed class P2PBigWorldBehavior
{
    [JsonProperty("behavior_type")] public int BehaviorType { get; set; }
    [JsonProperty("float3")] public List<float[]> Float3 { get; set; } = [];
    [JsonProperty("ints")] public List<int> Ints { get; set; } = [];
    [JsonProperty("floats")] public List<float> Floats { get; set; } = [];
    [JsonProperty("strings")] public List<string> Strings { get; set; } = [];
}

public sealed class P2PArenaAreaRecord
{
    [JsonProperty("area_id")] public int AreaId { get; set; }
    [JsonProperty("point")] public int Point { get; set; }
    [JsonProperty("select_environment")] public int SelectEnvironment { get; set; }
    [JsonProperty("character_list")] public List<int> CharacterList { get; set; } = [];
    [JsonProperty("head_fashion_ids")] public List<int> HeadFashionIds { get; set; } = [];
    [JsonProperty("head_fashion_types")] public List<int> HeadFashionTypes { get; set; } = [];
    [JsonProperty("ability_list")] public List<int> AbilityList { get; set; } = [];
    [JsonProperty("partner_list")] public List<int> PartnerList { get; set; } = [];
    [JsonProperty("quality_list")] public List<int> QualityList { get; set; } = [];
}

public sealed class P2PRelinkFinalRankingPlayer
{
    [JsonProperty("player_id")] public long PlayerId { get; set; }
    [JsonProperty("peer_id")] public string PeerId { get; set; } = string.Empty;
    [JsonProperty("name")] public string Name { get; set; } = string.Empty;
    [JsonProperty("character_id")] public int CharacterId { get; set; }
    [JsonProperty("style_type")] public int StyleType { get; set; }
    [JsonProperty("head_portrait_id")] public int HeadPortraitId { get; set; }
    [JsonProperty("head_frame_id")] public int HeadFrameId { get; set; }
    [JsonProperty("team_id")] public int TeamId { get; set; }
}

public sealed class P2PRelinkFinalRankingRecord
{
    [JsonProperty("challenge_rank_id")] public int ChallengeRankId { get; set; }
    [JsonProperty("finish_time")] public int FinishTime { get; set; }
    [JsonProperty("member_key")] public string MemberKey { get; set; } = string.Empty;
    [JsonProperty("players")] public List<P2PRelinkFinalRankingPlayer> Players { get; set; } = [];
}

public sealed class P2PRelinkRecruitListing
{
    [JsonProperty("host_peer_id")] public string HostPeerId { get; set; } = string.Empty;
    [JsonProperty("room_id")] public string RoomId { get; set; } = string.Empty;
    [JsonProperty("world_id")] public int WorldId { get; set; }
    [JsonProperty("sub_mode")] public int SubMode { get; set; }
    [JsonProperty("preferred_levels")] public List<int> PreferredLevels { get; set; } = [];
    [JsonProperty("member_count")] public int MemberCount { get; set; }
    [JsonProperty("max_members")] public int MaxMembers { get; set; } = 3;
    [JsonProperty("ability_limit")] public int AbilityLimit { get; set; }
    [JsonProperty("need_match_teammate")] public bool NeedMatchTeammate { get; set; }
    [JsonProperty("final_ranking_exact_match")] public bool FinalRankingExactMatch { get; set; }
    [JsonProperty("host_rank_id")] public int HostRankId { get; set; }
    [JsonProperty("host_name")] public string HostName { get; set; } = string.Empty;
    [JsonProperty("active")] public bool Active { get; set; }
    [JsonProperty("updated_at")] public long UpdatedAt { get; set; }
}

public sealed class P2PRelinkFightPeer
{
    [JsonProperty("peer_id")] public string PeerId { get; set; } = string.Empty;
    [JsonProperty("ctrl_id")] public byte CtrlId { get; set; }
}

public sealed record P2PScoreRecord(
    string Board,
    int Bracket,
    int SubKey,
    string PeerId,
    uint Uid,
    long Score,
    IReadOnlyList<int> CharacterIds,
    long Timestamp,
    P2PPeerProfile? Profile,
    IReadOnlyList<P2PArenaAreaRecord>? ArenaRecords = null,
    P2PRelinkFinalRankingRecord? RelinkFinalRanking = null);

public sealed class P2PGuildMemberSummary
{
    [JsonProperty("peer_id")] public string PeerId { get; set; } = string.Empty;
    [JsonProperty("uid")] public uint Uid { get; set; }
    [JsonProperty("rank")] public int Rank { get; set; } = 4;
    [JsonProperty("joined_at")] public long JoinedAt { get; set; }
    [JsonProperty("profile")] public P2PPeerProfile Profile { get; set; } = new();
    [JsonProperty("contribute_in_7_days", DefaultValueHandling = DefaultValueHandling.Ignore)] public int ContributeIn7Days { get; set; }
    [JsonProperty("contribute_act", DefaultValueHandling = DefaultValueHandling.Ignore)] public int ContributeAct { get; set; }
    [JsonProperty("contribute_history", DefaultValueHandling = DefaultValueHandling.Ignore)] public int ContributeHistory { get; set; }
    [JsonProperty("popularity", DefaultValueHandling = DefaultValueHandling.Ignore)] public int Popularity { get; set; }
    [JsonProperty("last_login_time", DefaultValueHandling = DefaultValueHandling.Ignore)] public long LastLoginTime { get; set; }
    [JsonProperty("online_flag", DefaultValueHandling = DefaultValueHandling.Ignore)] public int OnlineFlag { get; set; }
}

public sealed class P2PGuildNewsSummary
{
    [JsonProperty("id")] public long Id { get; set; }
    [JsonProperty("msg_id")] public int MsgId { get; set; }
    [JsonProperty("time")] public long Time { get; set; }
    [JsonProperty("params")] public List<string> Params { get; set; } = [];
}

public sealed class P2PGuildMemberStats
{
    [JsonProperty("contribute_in_7_days", DefaultValueHandling = DefaultValueHandling.Ignore)] public int ContributeIn7Days { get; set; }
    [JsonProperty("contribute_act", DefaultValueHandling = DefaultValueHandling.Ignore)] public int ContributeAct { get; set; }
    [JsonProperty("contribute_history", DefaultValueHandling = DefaultValueHandling.Ignore)] public int ContributeHistory { get; set; }
    [JsonProperty("popularity", DefaultValueHandling = DefaultValueHandling.Ignore)] public int Popularity { get; set; }
    [JsonProperty("last_login_time", DefaultValueHandling = DefaultValueHandling.Ignore)] public long LastLoginTime { get; set; }
    [JsonProperty("online_flag", DefaultValueHandling = DefaultValueHandling.Ignore)] public int OnlineFlag { get; set; }
    [JsonProperty("profile", NullValueHandling = NullValueHandling.Ignore)] public P2PPeerProfile? Profile { get; set; }
}

public sealed class P2PGuildSummary
{
    [JsonProperty("guild_key")] public string GuildKey { get; set; } = string.Empty;
    [JsonProperty("host_peer_id")] public string HostPeerId { get; set; } = string.Empty;
    [JsonProperty("guild_id")] public uint GuildId { get; set; }
    [JsonProperty("source_guild_id")] public uint SourceGuildId { get; set; }
    [JsonProperty("name")] public string Name { get; set; } = string.Empty;
    [JsonProperty("icon_id")] public int IconId { get; set; }
    [JsonProperty("level")] public int Level { get; set; }
    [JsonProperty("declaration")] public string Declaration { get; set; } = string.Empty;
    [JsonProperty("notice")] public string Notice { get; set; } = string.Empty;
    [JsonProperty("option")] public int Option { get; set; }
    [JsonProperty("min_level")] public int MinLevel { get; set; }
    [JsonProperty("member_count")] public int MemberCount { get; set; }
    [JsonProperty("max_members")] public int MaxMembers { get; set; }
    [JsonProperty("contribute_in_7_days")] public int ContributeIn7Days { get; set; }
    [JsonProperty("leader_name")] public string LeaderName { get; set; } = string.Empty;
    [JsonProperty("created_at")] public long CreatedAt { get; set; }
    [JsonProperty("active")] public bool Active { get; set; }
    [JsonProperty("rank_names")] public string RankNames { get; set; } = string.Empty;
    [JsonProperty("talent_point_from_build", DefaultValueHandling = DefaultValueHandling.Ignore)] public int TalentPointFromBuild { get; set; }
    [JsonProperty("build", DefaultValueHandling = DefaultValueHandling.Ignore)] public int Build { get; set; }
    [JsonProperty("gift_contribute", DefaultValueHandling = DefaultValueHandling.Ignore)] public int GiftContribute { get; set; }
    [JsonProperty("contribute_left", DefaultValueHandling = DefaultValueHandling.Ignore)] public int ContributeLeft { get; set; }
    [JsonProperty("dorm_theme_id", DefaultValueHandling = DefaultValueHandling.Ignore)] public int DormThemeId { get; set; }
    [JsonProperty("dorm_bgm_ids", NullValueHandling = NullValueHandling.Ignore)] public List<int>? DormBgmIds { get; set; }
    [JsonProperty("dorm_themes", NullValueHandling = NullValueHandling.Ignore)] public List<int>? DormThemes { get; set; }
    [JsonProperty("dorm_bgms", NullValueHandling = NullValueHandling.Ignore)] public List<int>? DormBgms { get; set; }
    [JsonProperty("head_portraits", NullValueHandling = NullValueHandling.Ignore)] public List<int>? HeadPortraits { get; set; }
}

public sealed class P2PGuildSnapshot
{
    [JsonProperty("summary")] public P2PGuildSummary Summary { get; set; } = new();
    [JsonProperty("members")] public List<P2PGuildMemberSummary> Members { get; set; } = [];
    [JsonProperty("news", NullValueHandling = NullValueHandling.Ignore)] public List<P2PGuildNewsSummary>? News { get; set; }
}

public sealed record P2PGuildInviteRecord(
    string HostPeerId,
    uint InviterUid,
    string GuildKey,
    uint GuildId,
    string GuildName,
    int MinLevel,
    P2PPeerProfile? InviterProfile,
    long CreatedAt,
    long ExpiresAt);

/// <summary>
/// Opt-in loopback NDJSON client connecting <see cref="AscNet.GameServer"/> to the standalone
/// <c>ascnet-p2p</c> (Rust iroh + iroh-gossip) sidecar. Completely inert when <c>P2P.Enabled</c> is false.
/// </summary>
internal static class P2PBridge
{
    private static readonly Logger Log = new(typeof(P2PBridge), LogLevel.INFO, LogLevel.DEBUG);
    private static readonly object StartGate = new();
    private static readonly SemaphoreSlim WriteLock = new(1, 1);
    private static readonly SemaphoreSlim InboundShowcaseGate = new(4, 4);

    private const int MaxCachedPeers = 4096;
    private const int MaxCachedScores = 4096;
    private const int MaxPendingApplies = 256;
    // The sidecar keeps an application or its answer for 7 days while the other player is offline.
    private const long PendingApplyTtlSeconds = 14 * 86_400;
    private const int MaxChatContentLength = 512;
    private const int MaxDisplayNameLength = 64;
    private const int MaxScoreCharIds = 16;
    private const long ProfileRefreshCooldownSeconds = 15;
    private const int MaxArenaRecords = 8;
    internal const string RelinkFinalRankingBoard = "relink_final_ranking";
    private const int MaxRelinkFinalRankingPlayers = 3;
    private const int MaxRelinkFinalRankingFinishTime = 86_400;
    private const int MaxRelinkIdLength = 128;
    private const int MaxRelinkRoomPayloadChars = 65_532;
    internal const int MaxRelinkFightFramePayloadBytes = 1_048_576;
    private const int MaxShowcaseCacheEntries = 512;
    private const long ShowcaseCacheTtlSeconds = 60;
    private const int MaxPendingShowcaseRequests = 64;
    private static readonly HashSet<string> ValidShowcaseSections = new(StringComparer.Ordinal)
    {
        "detail", "characters", "fashions", "weapon_fashions", "titles", "character_info"
    };

    // AscNet P2P policy (not retail protocol): Ed25519 NodeIds cryptographically verified as GM/maintainers.
    // Verified receiver-side against iroh-authenticated from_peer so no unverified peer can spoof the tag.
    private static readonly string[] DefaultVerifiedGmNodeIds =
    [
        "79c2b698bd97a48723a312e54795574b5b36da3c46320c374b0d3c134f2acaf2"
    ];
    private static volatile HashSet<string> _verifiedGmNodeIds = new(DefaultVerifiedGmNodeIds, StringComparer.OrdinalIgnoreCase);
    // PGR name labels disable Unity rich text, so keep the GM prefix plain text.
    internal const string GmTagPrefix = "[GM] ";
    private static readonly Regex RichTextTagRegex = new("<[^>]*>", RegexOptions.Compiled);
    private static readonly Regex LeadingGmPrefixRegex = new(
        @"^(?:\[\s*GM\s*\]|【\s*GM\s*】|\(\s*GM\s*\))\s*",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Lazy<uint> DefaultPortraitIdLazy = new(() =>
    {
        var rows = TableReaderV2.Parse<HeadPortraitTable>().Where(r => r.Type == 1).ToList();
        return (uint)(rows.FirstOrDefault(r => r.IsInit == 1)?.Id ?? rows.OrderBy(r => r.Id).FirstOrDefault()?.Id ?? 0);
    });
    private static readonly Lazy<int> MaxGuildLevelLazy = new(() =>
        TableReaderV2.Parse<GuildLevelTable>().Max(r => r.Level));
    private static readonly Lazy<HashSet<int>> ValidGuildPortraitIdsLazy = new(() =>
        TableReaderV2.Parse<GuildHeadPortraitTable>().Select(r => r.Id).ToHashSet());
    private static readonly Lazy<int> DefaultGuildPortraitIdLazy = new(() =>
    {
        var rows = TableReaderV2.Parse<GuildHeadPortraitTable>();
        return rows.FirstOrDefault(r => !(r.Cost > 0) && !(r.ConditionId > 0))?.Id ?? rows.Min(r => r.Id);
    });
    private static readonly Lazy<HashSet<int>> ValidDormThemeIdsLazy = new(() =>
        TableReaderV2.Parse<GuildDormRoomThemeTable>().Select(r => r.Id).ToHashSet());
    private static readonly Lazy<HashSet<int>> ValidDormBgmIdsLazy = new(() =>
        TableReaderV2.Parse<GuildDormBgmTable>().Select(r => r.Id).ToHashSet());

    internal static uint DefaultHeadPortraitId => DefaultPortraitIdLazy.Value;
    internal static int DefaultHeadFrameId => 0;

    private static readonly ConcurrentDictionary<uint, P2PPeerRecord> PeersByUid = new();
    private static readonly ConcurrentDictionary<string, uint> UidsByPeerId = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<int, byte> DesiredChannels = new();
    private static readonly ConcurrentDictionary<string, string[]> DesiredGuildTopics = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<(string GuildKey, int ThemeId, int ChannelId), string[]> DesiredDorms = new();
    private static readonly ConcurrentDictionary<int, byte> DesiredBigWorldHubs = new();
    private static readonly ConcurrentDictionary<(string Board, int Bracket, int SubKey, uint Uid), P2PScoreRecord> Scores = new();
    private static readonly ConcurrentDictionary<string, P2PGuildSummary> RemoteGuildsByKey = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<uint, string> RemoteGuildKeyById = new();
    private static readonly ConcurrentDictionary<(long LocalPlayerId, uint RemoteUid), long> OutboundFriendApplies = new();
    private static readonly ConcurrentDictionary<(long LocalPlayerId, uint RemoteUid), long> OutboundMentorApplies = new();
    private static readonly ConcurrentDictionary<(string HostPeerId, string GuildKey), (long LocalPlayerId, long CreatedAt)> OutboundGuildApplies = new();
    private static readonly ConcurrentDictionary<string, P2PGuildInviteRecord> InboundGuildInvitesByKey = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<(string HostPeerId, string GuildKey), TaskCompletionSource<(bool Approved, P2PGuildSnapshot? Snapshot)>> PendingGuildInviteAccepts = new();
    private static readonly ConcurrentDictionary<uint, long> LastProfileRefreshRequestedAt = new();
    private static readonly ConcurrentDictionary<(uint Uid, string Section, long CharacterId), (int Code, string PayloadJson, long CachedAt)> ShowcaseCache = new();
    private static readonly ConcurrentDictionary<string, TaskCompletionSource<(int Code, string PayloadJson)>> PendingShowcaseRequests = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, P2PRelinkRecruitListing> RemoteRelinkRecruits = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, IReadOnlyList<string>> WatchedRelinkRooms = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<(string HostPeerId, string RoomId), TaskCompletionSource<(bool Accepted, int Code, string PayloadJson)>> PendingRelinkRoomJoins = new();
    private static volatile bool _desiredRelinkRecruit;
    private static volatile P2PRelinkRecruitListing? _lastHostedRelinkRecruit;
    private static long _showcaseReqSeq;

    // Phase 3 fight-engine delegates & test seams (wired by DlcFightManager; overrides cleared in ResetForTests).
    internal static Func<string, string, string, string, bool>? SendRelinkFightStartOverride { get; set; }
    internal static Func<string, byte, IReadOnlyList<P2PRelinkFightPeer>, bool>? JoinRelinkFightOverride { get; set; }
    internal static Func<string, bool>? LeaveRelinkFightOverride { get; set; }
    internal static Func<string, byte, byte, string, byte[], bool>? SendRelinkFightFrameOverride { get; set; }

    internal static event Action<string, uint, string, string, string>? RelinkFightStartReceived;
    internal static event Action<string, string, byte, byte, string, byte[]>? RelinkFightFrameReceived;
    internal static event Action<string, string?, byte, string>? RelinkFightPeerDisconnected;
    private static volatile bool _hasInboundQueue;
    private static TaskCompletionSource<JArray>? _pendingInboundBatch;
    private static readonly SemaphoreSlim InboundWake = new(0, 1);

    private static void TrySignalInboundWake()
    {
        if (InboundWake.CurrentCount == 0)
        {
            try { InboundWake.Release(); }
            catch (SemaphoreFullException) { }
        }
    }
    private static readonly Channel<string> OutboundCommandQueue = Channel.CreateBounded<string>(
        new BoundedChannelOptions(16384) { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.DropOldest });
    // Events that change a player or a guild take locks a request may hold while it waits for an answer from the
    // sidecar, so the reader hands them over instead of waiting itself.
    private static readonly Channel<Action> InboundStateEventQueue = Channel.CreateBounded<Action>(
        new BoundedChannelOptions(4096) { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.DropOldest });

    private static CancellationTokenSource? _cts;
    private static volatile StreamWriter? _writer;
    private static volatile bool _connected;
    private static volatile string? _nodeId;
    private static volatile P2PPeerProfile? _lastLocalProfile;
    private static volatile P2PGuildSummary? _lastHostedGuildAnnounce;
    private static uint _syntheticUid;

    internal static bool IsEnabled
    {
        get
        {
            string? env = Environment.GetEnvironmentVariable("ASCNET_P2P_ENABLED");
            if (!string.IsNullOrWhiteSpace(env))
            {
                if (string.Equals(env, "0", StringComparison.Ordinal) || string.Equals(env, "false", StringComparison.OrdinalIgnoreCase))
                    return false;
                if (string.Equals(env, "1", StringComparison.Ordinal) || string.Equals(env, "true", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return Common.Common.config.P2P?.Enabled == true;
        }
    }

    internal static bool IsConnected => _connected;
    internal static string? NodeId => _nodeId;
    internal static uint SyntheticUid => _syntheticUid;

    internal static void StartIfEnabled()
    {
        if (!IsEnabled)
            return;

        lock (StartGate)
        {
            if (_cts is not null)
                return;
            _cts = new CancellationTokenSource();
            string host = Common.Common.config.P2P?.Host ?? "127.0.0.1";
            if (!IsLoopbackHost(host))
            {
                Log.Warn($"Refusing non-loopback P2P bridge host '{host}'; forcing 127.0.0.1.");
                host = "127.0.0.1";
            }
            int port = Common.Common.config.P2P?.Port ?? 2336;
            if (int.TryParse(Environment.GetEnvironmentVariable("ASCNET_P2P_PORT"), out int envPort) && envPort is >= 1 and <= 65535)
                port = envPort;
            CancellationToken ct = _cts.Token;
            _ = Task.Run(() =>
            {
                LoadOutboundApplies();
                return RunLoopAsync(host, port, ct);
            }, ct);
        }
    }

    internal static void Stop()
    {
        lock (StartGate)
        {
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
        }
        _connected = false;
    }

    internal static void ResetForTests()
    {
        PeersByUid.Clear();
        UidsByPeerId.Clear();
        DesiredChannels.Clear();
        DesiredGuildTopics.Clear();
        DesiredDorms.Clear();
        DesiredBigWorldHubs.Clear();
        Handlers.BigWorld.BigWorldP2PHub.ResetForTests();
        GuildModule.ClearP2PStatsRateLimitForTests();
        Scores.Clear();
        RemoteGuildsByKey.Clear();
        RemoteGuildKeyById.Clear();
        OutboundFriendApplies.Clear();
        OutboundMentorApplies.Clear();
        OutboundGuildApplies.Clear();
        InboundGuildInvitesByKey.Clear();
        foreach (var kvp in PendingGuildInviteAccepts)
            kvp.Value.TrySetCanceled();
        PendingGuildInviteAccepts.Clear();
        LastProfileRefreshRequestedAt.Clear();
        ShowcaseCache.Clear();
        foreach (var kvp in PendingShowcaseRequests)
            kvp.Value.TrySetCanceled();
        PendingShowcaseRequests.Clear();
        RemoteRelinkRecruits.Clear();
        WatchedRelinkRooms.Clear();
        foreach (var kvp in PendingRelinkRoomJoins)
            kvp.Value.TrySetCanceled();
        PendingRelinkRoomJoins.Clear();
        _desiredRelinkRecruit = false;
        _lastHostedRelinkRecruit = null;
        SendRelinkFightStartOverride = null;
        JoinRelinkFightOverride = null;
        LeaveRelinkFightOverride = null;
        SendRelinkFightFrameOverride = null;
        while (OutboundCommandQueue.Reader.TryRead(out _)) { }
        while (InboundStateEventQueue.Reader.TryRead(out _)) { }
        while (InboundWake.Wait(0)) { }
        ChatModule.ClearWorldChatHistoryForTests();
        _verifiedGmNodeIds = new(DefaultVerifiedGmNodeIds, StringComparer.OrdinalIgnoreCase);
        _nodeId = null;
        _lastLocalProfile = null;
        _lastHostedGuildAnnounce = null;
        _syntheticUid = 0;
        _connected = false;
    }

    private static bool IsLoopbackHost(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(host, out IPAddress? addr) && IPAddress.IsLoopback(addr));

    private static string Clamp(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        return value.Length <= maxLength ? value : value[..maxLength];
    }

    private static readonly object OutboundAppliesSaveLock = new();
    private static IMongoCollection<BsonDocument> OutboundAppliesCollection =>
        AscNet.Common.Common.db.GetCollection<BsonDocument>("p2p_outbound_applies");

    /// <summary>Restores who was asked before the server restarted: only an answer to a recorded application counts.</summary>
    internal static void LoadOutboundApplies()
    {
        try
        {
            BsonDocument? saved = OutboundAppliesCollection.Find(new BsonDocument("_id", "applies")).FirstOrDefault();
            if (saved is null)
                return;
            foreach (BsonValue item in saved.GetValue("friend", new BsonArray()).AsBsonArray)
                OutboundFriendApplies.TryAdd((item["local"].ToInt64(), (uint)item["remote"].ToInt64()), item["at"].ToInt64());
            foreach (BsonValue item in saved.GetValue("mentor", new BsonArray()).AsBsonArray)
                OutboundMentorApplies.TryAdd((item["local"].ToInt64(), (uint)item["remote"].ToInt64()), item["at"].ToInt64());
            foreach (BsonValue item in saved.GetValue("guild", new BsonArray()).AsBsonArray)
                OutboundGuildApplies.TryAdd((item["host"].AsString, item["guild"].AsString), (item["local"].ToInt64(), item["at"].ToInt64()));
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (BsonValue item in saved.GetValue("guild_invites", new BsonArray()).AsBsonArray)
            {
                long expiresAt = item["expires_at"].ToInt64();
                if (expiresAt <= now)
                    continue;
                string hostPeer = item["host"].AsString;
                string guildKey = item["guild_key"].AsString;
                uint guildId = (uint)item["guild_id"].ToInt64();
                if (string.IsNullOrWhiteSpace(hostPeer) || string.IsNullOrWhiteSpace(guildKey) || guildId == 0)
                    continue;
                P2PPeerProfile? inviter = item.AsBsonDocument.Contains("inviter_name")
                    ? new P2PPeerProfile
                    {
                        Name = item["inviter_name"].AsString,
                        Level = item.AsBsonDocument.GetValue("inviter_level", 1).ToInt32(),
                        HeadPortraitId = (uint)item.AsBsonDocument.GetValue("inviter_portrait", 0L).ToInt64(),
                        HeadFrameId = (uint)item.AsBsonDocument.GetValue("inviter_frame", 0L).ToInt64()
                    }
                    : null;
                InboundGuildInvitesByKey.TryAdd(guildKey, new P2PGuildInviteRecord(
                    hostPeer,
                    (uint)item["inviter_uid"].ToInt64(),
                    guildKey,
                    guildId,
                    item["guild_name"].AsString,
                    Math.Max(1, item.AsBsonDocument.GetValue("min_level", 1).ToInt32()),
                    inviter,
                    item["created_at"].ToInt64(),
                    expiresAt));
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not read the saved P2P applications: {ex.Message}");
        }
    }

    internal static void RestartOutboundAppliesForTests()
    {
        OutboundFriendApplies.Clear();
        OutboundMentorApplies.Clear();
        OutboundGuildApplies.Clear();
        InboundGuildInvitesByKey.Clear();
        LoadOutboundApplies();
    }

    private static void SaveOutboundApplies()
    {
        static BsonArray Pairs(ConcurrentDictionary<(long LocalPlayerId, uint RemoteUid), long> map) =>
            new(map.Select(kvp => new BsonDocument
            {
                ["local"] = kvp.Key.LocalPlayerId, ["remote"] = (long)kvp.Key.RemoteUid, ["at"] = kvp.Value,
            }));

        try
        {
            lock (OutboundAppliesSaveLock)
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                OutboundAppliesCollection.ReplaceOne(new BsonDocument("_id", "applies"), new BsonDocument
                {
                    ["_id"] = "applies",
                    ["friend"] = Pairs(OutboundFriendApplies),
                    ["mentor"] = Pairs(OutboundMentorApplies),
                    ["guild"] = new BsonArray(OutboundGuildApplies.Select(kvp => new BsonDocument
                    {
                        ["host"] = kvp.Key.HostPeerId, ["guild"] = kvp.Key.GuildKey,
                        ["local"] = kvp.Value.LocalPlayerId, ["at"] = kvp.Value.CreatedAt,
                    })),
                    ["guild_invites"] = new BsonArray(InboundGuildInvitesByKey.Values
                        .Where(inv => inv.ExpiresAt > now)
                        .Select(inv => new BsonDocument
                        {
                            ["host"] = inv.HostPeerId,
                            ["inviter_uid"] = (long)inv.InviterUid,
                            ["guild_key"] = inv.GuildKey,
                            ["guild_id"] = (long)inv.GuildId,
                            ["guild_name"] = inv.GuildName,
                            ["min_level"] = inv.MinLevel,
                            ["inviter_name"] = inv.InviterProfile?.Name ?? string.Empty,
                            ["inviter_level"] = inv.InviterProfile?.Level ?? 1,
                            ["inviter_portrait"] = (long)(inv.InviterProfile?.HeadPortraitId ?? 0u),
                            ["inviter_frame"] = (long)(inv.InviterProfile?.HeadFrameId ?? 0u),
                            ["created_at"] = inv.CreatedAt,
                            ["expires_at"] = inv.ExpiresAt,
                        })),
                }, new ReplaceOptions { IsUpsert = true });
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not save the P2P applications: {ex.Message}");
        }
    }

    private static void RecordOutboundApply(
        ConcurrentDictionary<(long LocalPlayerId, uint RemoteUid), long> map,
        long localPlayerId,
        uint remoteUid)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var kvp in map)
        {
            if (now - kvp.Value > PendingApplyTtlSeconds)
                map.TryRemove(kvp.Key, out _);
        }
        var key = (localPlayerId, remoteUid);
        if (!map.ContainsKey(key) && map.Count >= MaxPendingApplies)
        {
            var oldest = map.OrderBy(kvp => kvp.Value).FirstOrDefault();
            if (oldest.Key != default)
                map.TryRemove(oldest.Key, out _);
        }
        map[key] = now;
        SaveOutboundApplies();
    }

    private static bool ConsumeOutboundApply(
        ConcurrentDictionary<(long LocalPlayerId, uint RemoteUid), long> map,
        long localPlayerId,
        uint remoteUid)
    {
        if (!map.TryRemove((localPlayerId, remoteUid), out long createdAt))
            return false;
        SaveOutboundApplies();
        return DateTimeOffset.UtcNow.ToUnixTimeSeconds() - createdAt <= PendingApplyTtlSeconds;
    }

    internal static void SetVerifiedGmNodeIdsForTests(IEnumerable<string> nodeIds) =>
        _verifiedGmNodeIds = new(nodeIds, StringComparer.OrdinalIgnoreCase);

    internal static void SetConnectedForTests(bool connected) => _connected = connected;

    internal static void SetLocalIdentityForTests(string? nodeId, uint syntheticUid)
    {
        _nodeId = nodeId;
        _syntheticUid = syntheticUid;
    }

    internal static bool TryDequeueOutboundCommandForTests(out string line) =>
        OutboundCommandQueue.Reader.TryRead(out line!);

    internal static bool IsVerifiedGmPeer(string? peerId) =>
        !string.IsNullOrWhiteSpace(peerId) && _verifiedGmNodeIds.Contains(peerId.Trim());

    internal static bool IsLocalVerifiedGm => IsVerifiedGmPeer(_nodeId);

    internal static bool IsRestrictedCompetitiveCommandBlocked => IsEnabled && !IsLocalVerifiedGm;

    private static string StripTagsAndControls(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        string cleaned = value;
        for (int pass = 0; pass < 4; pass++)
        {
            string next = RichTextTagRegex.Replace(cleaned, string.Empty);
            if (next.Length == cleaned.Length)
                break;
            cleaned = next;
        }
        StringBuilder sb = new(cleaned.Length);
        foreach (char c in cleaned)
        {
            if (c is '<' or '>')
                continue;
            if (char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format)
                continue;
            sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    internal static string SanitizeUntrustedText(string? value, int maxLength) =>
        Clamp(StripTagsAndControls(value), maxLength);

    private static char FoldGmHomoglyph(char c) => c switch
    {
        'М' or 'м' or 'Μ' or 'μ' => 'M',
        'Ｇ' or 'ｇ' => 'G',
        _ => c
    };

    private static string NormalizeForPrefixCheck(string value)
    {
        string nfkc = value.Normalize(NormalizationForm.FormKC);
        StringBuilder sb = new(nfkc.Length);
        foreach (char c in nfkc)
            sb.Append(FoldGmHomoglyph(c));
        return sb.ToString();
    }

    internal static string StripSpoofedGmPrefix(string name)
    {
        string current = NormalizeForPrefixCheck(name).TrimStart();
        while (true)
        {
            Match match = LeadingGmPrefixRegex.Match(current);
            if (!match.Success)
                return current;
            current = current[match.Length..].TrimStart();
        }
    }

    internal static string FormatPeerDisplayName(string? peerId, string? rawName)
    {
        string stripped = StripSpoofedGmPrefix(StripTagsAndControls(rawName));
        string clean = Clamp(stripped, MaxDisplayNameLength);
        if (string.IsNullOrWhiteSpace(clean))
        {
            clean = string.IsNullOrWhiteSpace(peerId)
                ? "Peer"
                : $"Peer-{peerId[..Math.Min(8, peerId.Length)]}";
        }
        return IsVerifiedGmPeer(peerId) ? GmTagPrefix + clean : clean;
    }

    internal static string FormatLocalChatName(string? rawName)
    {
        string plain = rawName ?? string.Empty;
        if (!IsLocalVerifiedGm)
            return plain;
        string clean = Clamp(StripSpoofedGmPrefix(StripTagsAndControls(plain)), MaxDisplayNameLength);
        if (string.IsNullOrWhiteSpace(clean))
            clean = Clamp(plain.Trim(), MaxDisplayNameLength);
        return GmTagPrefix + clean;
    }

    internal static void RequestPeerProfileRefresh(uint uid)
    {
        if (!IsEnabled || !_connected || !PeersByUid.TryGetValue(uid, out P2PPeerRecord? peer))
            return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (!LastProfileRefreshRequestedAt.ContainsKey(uid) && LastProfileRefreshRequestedAt.Count >= MaxCachedPeers)
        {
            foreach (var kvp in LastProfileRefreshRequestedAt)
            {
                if (now - kvp.Value >= ProfileRefreshCooldownSeconds)
                    LastProfileRefreshRequestedAt.TryRemove(kvp.Key, out _);
            }
            if (LastProfileRefreshRequestedAt.Count >= MaxCachedPeers)
            {
                var oldest = LastProfileRefreshRequestedAt.OrderBy(kvp => kvp.Value).FirstOrDefault();
                if (oldest.Key != 0)
                    LastProfileRefreshRequestedAt.TryRemove(oldest.Key, out _);
            }
        }
        bool claimed = false;
        LastProfileRefreshRequestedAt.AddOrUpdate(
            uid,
            _ =>
            {
                claimed = true;
                return now;
            },
            (_, last) =>
            {
                if (now - last >= ProfileRefreshCooldownSeconds)
                {
                    claimed = true;
                    return now;
                }
                return last;
            });
        if (!claimed)
            return;
        SendCommandFireAndForget(new { op = "get_profile", peer_id = peer.PeerId });
    }

    internal static P2PPeerProfile BuildLocalProfile(Session session)
    {
        Player p = session.player;
        var guild = GuildModule.FindMembership(p.PlayerData.Id);
        return new P2PPeerProfile
        {
            Name = p.PlayerData.Name ?? string.Empty,
            Level = (int)p.PlayerData.Level,
            HonorLevel = (int)p.PlayerData.HonorLevel,
            HeadPortraitId = (uint)p.PlayerData.CurrHeadPortraitId,
            HeadFrameId = (uint)p.PlayerData.CurrHeadFrameId,
            MedalId = (uint)p.PlayerData.CurrMedalId,
            NameplateId = session.character.GetCurrentWearNameplate(DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
            Sign = p.PlayerData.Sign ?? string.Empty,
            Likes = (int)p.PlayerData.Likes,
            GuildName = guild?.Name ?? string.Empty
        };
    }

    internal static void SyncLocalProfile(Session session)
    {
        if (!IsEnabled)
            return;
        P2PPeerProfile profile = BuildLocalProfile(session);
        _lastLocalProfile = profile;
        if (_connected)
            SendCommandFireAndForget(new { op = "update_profile", profile });
    }

    internal static void JoinChannel(int channelId)
    {
        if (!IsEnabled)
            return;
        DesiredChannels.TryAdd(channelId, 0);
        if (_connected)
            SendCommandFireAndForget(new { op = "join_channel", channel = channelId, bootstrap_peers = Array.Empty<string>() });
    }

    internal static void PublishWorldChat(Session session, int channelId, NotifyChatMessage message)
    {
        if (!IsEnabled || !_connected)
            return;
        DesiredChannels.TryAdd(channelId, 0);
        SendCommandFireAndForget(new
        {
            op = "publish_chat",
            channel = channelId,
            msg = ToChatPayload(session, message)
        });
    }

    internal static bool TrySendDirectChat(Session session, long targetPlayerId, NotifyChatMessage message)
    {
        if (!IsEnabled || !_connected || targetPlayerId <= 0 || targetPlayerId > uint.MaxValue)
            return false;
        if (!PeersByUid.TryGetValue((uint)targetPlayerId, out P2PPeerRecord? peer))
            return false;

        SendCommandFireAndForget(new
        {
            op = "send_dm",
            peer_id = peer.PeerId,
            msg = ToChatPayload(session, message)
        });
        return true;
    }

    internal static bool IsValidNodeId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        string trimmed = value.Trim();
        return trimmed.Length == 64 && trimmed.All(char.IsAsciiHexDigit);
    }

    internal static bool AddPeer(string peerId)
    {
        if (!IsEnabled || !_connected || !IsValidNodeId(peerId))
            return false;
        string normalized = peerId.Trim().ToLowerInvariant();
        if (string.Equals(normalized, _nodeId, StringComparison.OrdinalIgnoreCase))
            return false;
        SendCommandFireAndForget(new { op = "add_peer", peer_id = normalized });
        return true;
    }

    internal static bool RemovePeer(string peerId)
    {
        if (!IsEnabled || !_connected || !IsValidNodeId(peerId))
            return false;
        string normalized = peerId.Trim().ToLowerInvariant();
        if (UidsByPeerId.TryRemove(normalized, out uint uid))
            PeersByUid.TryRemove(uid, out _);
        SendCommandFireAndForget(new { op = "remove_peer", peer_id = normalized });
        return true;
    }

    internal static IReadOnlyList<P2PPeerRecord> SnapshotPeers() =>
        PeersByUid.Values
            .OrderByDescending(p => p.Online)
            .ThenByDescending(p => !string.IsNullOrWhiteSpace(p.Profile?.Name))
            .ThenByDescending(p => p.UpdatedAt)
            .ThenBy(p => p.Uid)
            .ToList();

    internal static bool IsKnownPeerUid(uint playerId) => PeersByUid.ContainsKey(playerId);

    internal static bool IsSyntheticPeerUid(uint playerId) => playerId >= 0x4000_0000u && playerId <= 0x7FFF_FFFFu;

    internal static bool SendFriendApply(long localPlayerId, uint targetUid)
    {
        if (!SendFriendOp("send_friend_apply", targetUid))
            return false;
        RecordOutboundApply(OutboundFriendApplies, localPlayerId, targetUid);
        return true;
    }

    internal static bool ConsumeOutboundFriendApply(long localPlayerId, uint fromUid) =>
        ConsumeOutboundApply(OutboundFriendApplies, localPlayerId, fromUid);

    internal static bool HasOutboundFriendApply(long localPlayerId, uint fromUid) =>
        OutboundFriendApplies.TryGetValue((localPlayerId, fromUid), out long createdAt)
        && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - createdAt <= PendingApplyTtlSeconds;

    internal static bool SendFriendAccept(uint targetUid) => SendFriendOp("send_friend_accept", targetUid);
    internal static bool SendFriendRefuse(uint targetUid) => SendFriendOp("send_friend_refuse", targetUid);
    internal static bool SendFriendDelete(uint targetUid) => SendFriendOp("send_friend_delete", targetUid);

    private sealed class OutboundScoreEntryPayload
    {
        [JsonProperty("board")] public string Board { get; init; } = string.Empty;
        [JsonProperty("bracket")] public int Bracket { get; init; }
        [JsonProperty("sub_key")] public int SubKey { get; init; }
        [JsonProperty("score")] public long Score { get; init; }
        [JsonProperty("character_ids")] public IReadOnlyList<int> CharacterIds { get; init; } = Array.Empty<int>();
        [JsonProperty("arena_records")] public IReadOnlyList<P2PArenaAreaRecord> ArenaRecords { get; init; } = Array.Empty<P2PArenaAreaRecord>();
        [JsonProperty("timestamp")] public long Timestamp { get; init; }
        [JsonProperty("profile")] public P2PPeerProfile? Profile { get; init; }
        [JsonProperty("relink_final_ranking", NullValueHandling = NullValueHandling.Ignore)]
        public P2PRelinkFinalRankingRecord? RelinkFinalRanking { get; init; }
    }

    internal static void PublishScore(
        string board,
        int bracket,
        int subKey,
        long score,
        IReadOnlyList<int> characterIds,
        Session session,
        long? timestamp = null,
        IReadOnlyList<P2PArenaAreaRecord>? arenaRecords = null,
        P2PRelinkFinalRankingRecord? relinkFinalRanking = null)
    {
        if (!IsEnabled || !_connected || !IsValidLeaderboardScore(board, bracket, subKey, score, arenaRecords, characterIds, relinkFinalRanking))
            return;
        SendCommandFireAndForget(new
        {
            op = "publish_score",
            entry = new OutboundScoreEntryPayload
            {
                Board = board,
                Bracket = bracket,
                SubKey = subKey,
                Score = score,
                CharacterIds = characterIds,
                ArenaRecords = arenaRecords ?? Array.Empty<P2PArenaAreaRecord>(),
                Timestamp = timestamp is > 0 ? timestamp.Value : DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                Profile = BuildLocalProfile(session),
                RelinkFinalRanking = relinkFinalRanking
            }
        });
    }

    internal static void QueryLeaderboard(string? board = null, int? bracket = null, int? subKey = null, bool includeSelf = false)
    {
        if (!IsEnabled || !_connected)
            return;
        SendCommandFireAndForget(new
        {
            op = "query_leaderboard",
            board,
            bracket,
            sub_key = subKey,
            include_self = includeSelf
        });
    }

    private static bool TryParseRelinkFinalRanking(JToken? token, string fromPeer, out P2PRelinkFinalRankingRecord? record)
    {
        if (token is null || token.Type == JTokenType.Null)
        {
            record = null;
            return true;
        }
        if (token is not JObject obj)
        {
            record = null;
            return false;
        }
        try
        {
            int challengeRankId = obj.Value<int>("challenge_rank_id");
            int finishTime = obj.Value<int>("finish_time");
            string memberKey = Clamp(SanitizeUntrustedText(obj.Value<string>("member_key"), MaxRelinkIdLength), MaxRelinkIdLength);
            if (challengeRankId <= 0 || finishTime is < 1 or > MaxRelinkFinalRankingFinishTime)
            {
                record = null;
                return false;
            }
            if (obj["players"] is not JArray playersArr || playersArr.Count is < 1 or > MaxRelinkFinalRankingPlayers)
            {
                record = null;
                return false;
            }
            List<P2PRelinkFinalRankingPlayer> players = new(playersArr.Count);
            foreach (JToken pTok in playersArr)
            {
                if (pTok is not JObject pObj)
                {
                    record = null;
                    return false;
                }
                int charId = pObj.Value<int>("character_id");
                int styleType = pObj.Value<int>("style_type");
                if (charId <= 0 || styleType <= 0)
                {
                    record = null;
                    return false;
                }
                string peerId = Clamp(pObj.Value<string>("peer_id")?.Trim(), MaxRelinkIdLength);
                string rawName = pObj.Value<string>("name") ?? string.Empty;
                string displayName = !string.IsNullOrEmpty(peerId)
                    ? FormatPeerDisplayName(peerId, rawName)
                    : FormatPeerDisplayName(null, rawName);
                players.Add(new P2PRelinkFinalRankingPlayer
                {
                    PlayerId = pObj.Value<long>("player_id"),
                    PeerId = peerId,
                    Name = displayName,
                    CharacterId = charId,
                    StyleType = styleType,
                    HeadPortraitId = Math.Max(0, pObj.Value<int>("head_portrait_id")),
                    HeadFrameId = Math.Max(0, pObj.Value<int>("head_frame_id")),
                    TeamId = Math.Max(1, pObj.Value<int>("team_id"))
                });
            }
            record = new P2PRelinkFinalRankingRecord
            {
                ChallengeRankId = challengeRankId,
                FinishTime = finishTime,
                MemberKey = memberKey,
                Players = players
            };
            return true;
        }
        catch
        {
            record = null;
            return false;
        }
    }

    private static List<int> NormalizeThreeSlots(IReadOnlyList<int>? src)
    {
        List<int> result = new(3);
        for (int i = 0; i < 3; i++)
            result.Add(src is not null && i < src.Count && src[i] > 0 ? src[i] : 0);
        return result;
    }

    private static bool TryParseArenaRecords(JToken? token, out IReadOnlyList<P2PArenaAreaRecord> records)
    {
        if (token is null || token.Type == JTokenType.Null)
        {
            records = Array.Empty<P2PArenaAreaRecord>();
            return true;
        }
        if (token is not JArray arr || arr.Count > MaxArenaRecords)
        {
            records = Array.Empty<P2PArenaAreaRecord>();
            return false;
        }
        if (arr.Count == 0)
        {
            records = Array.Empty<P2PArenaAreaRecord>();
            return true;
        }
        List<P2PArenaAreaRecord> list = new(arr.Count);
        try
        {
            foreach (JToken item in arr)
            {
                if (item is not JObject obj)
                {
                    records = Array.Empty<P2PArenaAreaRecord>();
                    return false;
                }
                int areaId = obj.Value<int>("area_id");
                int point = obj.Value<int>("point");
                if (areaId <= 0 || point <= 0)
                {
                    records = Array.Empty<P2PArenaAreaRecord>();
                    return false;
                }
                list.Add(new P2PArenaAreaRecord
                {
                    AreaId = areaId,
                    Point = point,
                    SelectEnvironment = Math.Max(0, obj.Value<int>("select_environment")),
                    CharacterList = NormalizeThreeSlots(obj["character_list"]?.ToObject<List<int>>()),
                    HeadFashionIds = NormalizeThreeSlots(obj["head_fashion_ids"]?.ToObject<List<int>>()),
                    HeadFashionTypes = NormalizeThreeSlots(obj["head_fashion_types"]?.ToObject<List<int>>()),
                    AbilityList = NormalizeThreeSlots(obj["ability_list"]?.ToObject<List<int>>()),
                    PartnerList = NormalizeThreeSlots(obj["partner_list"]?.ToObject<List<int>>()),
                    QualityList = NormalizeThreeSlots(obj["quality_list"]?.ToObject<List<int>>())
                });
            }
        }
        catch
        {
            records = Array.Empty<P2PArenaAreaRecord>();
            return false;
        }
        records = list;
        return true;
    }

    internal static void ReplyProfileShowcase(string requestId, int code, string payloadJson)
    {
        if (!IsEnabled || !_connected || string.IsNullOrWhiteSpace(requestId))
            return;
        SendCommandFireAndForget(new
        {
            op = "reply_profile_showcase",
            request_id = requestId,
            code,
            payload_json = payloadJson ?? string.Empty
        });
    }

    internal static bool TryFetchRemoteShowcase(
        uint peerUid,
        string section,
        long characterId,
        out int code,
        out string payloadJson,
        int timeoutMs = 2500)
    {
        code = 20037002;
        payloadJson = string.Empty;
        if (!ValidShowcaseSections.Contains(section))
            return false;

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var cacheKey = (peerUid, section, characterId);
        if (ShowcaseCache.TryGetValue(cacheKey, out var cached) && now - cached.CachedAt < ShowcaseCacheTtlSeconds)
        {
            code = cached.Code;
            payloadJson = cached.PayloadJson;
            return true;
        }

        if (!IsEnabled || !_connected || !PeersByUid.TryGetValue(peerUid, out P2PPeerRecord? peer) || !peer.Online)
            return false;
        if (PendingShowcaseRequests.Count >= MaxPendingShowcaseRequests)
            return false;

        long seq = Interlocked.Increment(ref _showcaseReqSeq);
        string reqId = $"cs-{seq}";
        var tcs = new TaskCompletionSource<(int Code, string PayloadJson)>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!PendingShowcaseRequests.TryAdd(reqId, tcs))
            return false;

        try
        {
            SendCommandFireAndForget(new
            {
                op = "get_profile_showcase",
                request_id = reqId,
                peer_id = peer.PeerId,
                section,
                character_id = characterId
            });
            if (!tcs.Task.Wait(timeoutMs))
                return false;
            (int replyCode, string replyJson) = tcs.Task.Result;
            code = replyCode;
            payloadJson = replyJson;
            if (replyCode is 0 or 20037001 or 20037002 or 20037003 or 20037004)
            {
                long cachedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (!ShowcaseCache.ContainsKey(cacheKey) && ShowcaseCache.Count >= MaxShowcaseCacheEntries)
                {
                    foreach (var kvp in ShowcaseCache)
                    {
                        if (cachedAt - kvp.Value.CachedAt >= ShowcaseCacheTtlSeconds)
                            ShowcaseCache.TryRemove(kvp.Key, out _);
                    }
                }
                if (!ShowcaseCache.ContainsKey(cacheKey) && ShowcaseCache.Count >= MaxShowcaseCacheEntries)
                {
                    var oldest = ShowcaseCache.OrderBy(kvp => kvp.Value.CachedAt).FirstOrDefault();
                    if (oldest.Key != default)
                        ShowcaseCache.TryRemove(oldest.Key, out _);
                }
                ShowcaseCache[cacheKey] = (replyCode, replyJson, cachedAt);
            }
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            PendingShowcaseRequests.TryRemove(reqId, out _);
        }
    }

    internal static bool IsValidLeaderboardScore(
        string board,
        int bracket,
        int subKey,
        long score,
        IReadOnlyList<P2PArenaAreaRecord>? arenaRecords,
        IReadOnlyList<int>? characterIds = null,
        P2PRelinkFinalRankingRecord? relinkFinalRanking = null)
    {
        if (string.IsNullOrEmpty(board) || score <= 0 || score > int.MaxValue)
            return false;
        if (!Game.CompetitiveLegitimacy.AreValidRemoteCharacterIds(characterIds))
            return false;
        if (board.StartsWith(RelinkFinalRankingBoard, StringComparison.Ordinal))
            return DlcRelinkModule.IsValidP2PFinalRankingScore(bracket, subKey, score, relinkFinalRanking, characterIds);
        if (relinkFinalRanking is not null)
            return false;
        if (string.Equals(board, "warzone", StringComparison.Ordinal))
            return ArenaModule.IsValidP2PScore(bracket, subKey, score, arenaRecords);
        if (board.StartsWith("ppc:", StringComparison.Ordinal))
            return int.TryParse(board.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out int activityNo)
                && activityNo > 0
                && BossModule.IsValidP2PNormalScore(bracket, subKey, score);
        if (board.StartsWith("ppc_challenge:", StringComparison.Ordinal))
            return int.TryParse(board.AsSpan(14), NumberStyles.None, CultureInfo.InvariantCulture, out int activityNo)
                && activityNo > 0
                && BossModule.IsValidP2PChallengeScore(bracket, subKey, score);
        return true;
    }

    internal static IReadOnlyList<P2PScoreRecord> GetLeaderboardScores(string board, int bracket, int subKey) =>
        Scores.Values
            .Where(s => string.Equals(s.Board, board, StringComparison.Ordinal)
                && s.Bracket == bracket
                && s.SubKey == subKey
                && s.Score > 0)
            .OrderByDescending(s => s.Score)
            .ThenBy(s => s.RelinkFinalRanking?.FinishTime is > 0 and int ft ? ft : int.MaxValue)
            .ThenBy(s => s.Timestamp)
            .ThenBy(s => s.Uid)
            .ToList();

    internal static IReadOnlyList<P2PScoreRecord> GetRelinkFinalRankingScores(int activityId) =>
        Scores.Values
            .Where(s => s.Board.StartsWith(RelinkFinalRankingBoard, StringComparison.Ordinal)
                && s.Bracket == activityId
                && s.RelinkFinalRanking is not null
                && s.Score > 0)
            .OrderByDescending(s => s.RelinkFinalRanking!.ChallengeRankId)
            .ThenByDescending(s => s.Score)
            .ThenBy(s => s.RelinkFinalRanking!.FinishTime)
            .ThenBy(s => s.Timestamp)
            .ThenBy(s => s.RelinkFinalRanking!.MemberKey, StringComparer.Ordinal)
            .ThenBy(s => s.PeerId, StringComparer.Ordinal)
            .ToList();

    // ---- Relink Recruit Gossip, Room Direct PQ RPCs, & Phase 3 Fight-Frame Stream ----

    internal static void JoinRelinkRecruit()
    {
        if (!IsEnabled)
            return;
        _desiredRelinkRecruit = true;
        if (_connected)
            SendCommandFireAndForget(new { op = "join_relink_recruit", bootstrap_peers = Array.Empty<string>() });
    }

    internal static void LeaveRelinkRecruit()
    {
        _desiredRelinkRecruit = false;
        if (!IsEnabled || !_connected)
            return;
        SendCommandFireAndForget(new { op = "leave_relink_recruit" });
    }

    internal static void PublishRelinkRecruit(P2PRelinkRecruitListing listing)
    {
        if (!IsEnabled)
            return;
        _lastHostedRelinkRecruit = listing.Active ? listing : null;
        if (_connected)
            SendCommandFireAndForget(new { op = "publish_relink_recruit", listing });
    }

    internal static IReadOnlyList<P2PRelinkRecruitListing> SnapshotRemoteRelinkRecruits(long nowUnix, long maxAgeSeconds = 600)
    {
        List<P2PRelinkRecruitListing> list = [];
        foreach (var kvp in RemoteRelinkRecruits)
        {
            var r = kvp.Value;
            if (!r.Active || r.MemberCount <= 0 || (r.UpdatedAt > 0 && nowUnix - r.UpdatedAt > maxAgeSeconds))
            {
                RemoteRelinkRecruits.TryRemove(kvp.Key, out _);
                continue;
            }
            if (!string.IsNullOrEmpty(_nodeId) && string.Equals(r.HostPeerId, _nodeId, StringComparison.OrdinalIgnoreCase))
                continue;
            list.Add(r);
        }
        return list
            .OrderByDescending(r => r.MemberCount)
            .ThenByDescending(r => r.UpdatedAt)
            .ThenBy(r => r.HostPeerId, StringComparer.Ordinal)
            .ToList();
    }

    internal static bool TryGetRemoteRelinkRecruit(string hostPeerId, string roomId, out P2PRelinkRecruitListing listing) =>
        RemoteRelinkRecruits.TryGetValue($"{hostPeerId}:{roomId}", out listing!);

    internal static bool SendRelinkRoomJoin(string hostPeerId, string roomId, string payloadJson)
    {
        if (!IsEnabled || !_connected || !IsValidNodeId(hostPeerId) || string.IsNullOrWhiteSpace(roomId))
            return false;
        if (payloadJson is { Length: > MaxRelinkRoomPayloadChars })
        {
            Log.Warn($"Dropping send_relink_room_join to {hostPeerId} for room '{roomId}': payload length {payloadJson.Length} exceeds {MaxRelinkRoomPayloadChars}");
            return false;
        }
        SendCommandFireAndForget(new
        {
            op = "send_relink_room_join",
            peer_id = hostPeerId.Trim().ToLowerInvariant(),
            room_id = Clamp(roomId, MaxRelinkIdLength),
            payload_json = payloadJson ?? string.Empty
        });
        return true;
    }

    internal static bool TrySendRelinkRoomJoinAndWait(
        string hostPeerId,
        string roomId,
        string payloadJson,
        out bool accepted,
        out int code,
        out string ackPayloadJson,
        int timeoutMs = 4000)
    {
        accepted = false;
        code = DlcRelinkModule.CodeMatchRoomNotFound;
        ackPayloadJson = string.Empty;
        if (!IsEnabled || !_connected || !IsValidNodeId(hostPeerId) || string.IsNullOrWhiteSpace(roomId))
            return false;
        if (payloadJson is { Length: > MaxRelinkRoomPayloadChars })
        {
            Log.Warn($"Dropping send_relink_room_join (wait) to {hostPeerId} for room '{roomId}': payload length {payloadJson.Length} exceeds {MaxRelinkRoomPayloadChars}");
            return false;
        }

        string normalizedHost = hostPeerId.Trim().ToLowerInvariant();
        string normalizedRoom = Clamp(roomId, MaxRelinkIdLength);
        var key = (normalizedHost, normalizedRoom);
        var tcs = new TaskCompletionSource<(bool Accepted, int Code, string PayloadJson)>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!PendingRelinkRoomJoins.TryAdd(key, tcs))
            return false;

        try
        {
            SendCommandFireAndForget(new
            {
                op = "send_relink_room_join",
                peer_id = normalizedHost,
                room_id = normalizedRoom,
                payload_json = payloadJson ?? string.Empty
            });
            if (!tcs.Task.Wait(timeoutMs))
                return false;
            (accepted, code, ackPayloadJson) = tcs.Task.Result;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            PendingRelinkRoomJoins.TryRemove(key, out _);
        }
    }

    internal static bool SendRelinkRoomJoinAck(string targetPeerId, string roomId, bool accepted, int code, string payloadJson)
    {
        if (!IsEnabled || !_connected || !IsValidNodeId(targetPeerId) || string.IsNullOrWhiteSpace(roomId))
            return false;
        if (payloadJson is { Length: > MaxRelinkRoomPayloadChars })
        {
            Log.Warn($"Dropping send_relink_room_join_ack to {targetPeerId} for room '{roomId}': payload length {payloadJson.Length} exceeds {MaxRelinkRoomPayloadChars}");
            return false;
        }
        SendCommandFireAndForget(new
        {
            op = "send_relink_room_join_ack",
            peer_id = targetPeerId.Trim().ToLowerInvariant(),
            room_id = Clamp(roomId, MaxRelinkIdLength),
            accepted,
            code,
            payload_json = payloadJson ?? string.Empty
        });
        return true;
    }

    internal static bool SendRelinkRoomLeave(string peerId, string roomId, int reason = 0)
    {
        if (!IsEnabled || !_connected || !IsValidNodeId(peerId) || string.IsNullOrWhiteSpace(roomId))
            return false;
        SendCommandFireAndForget(new
        {
            op = "send_relink_room_leave",
            peer_id = peerId.Trim().ToLowerInvariant(),
            room_id = Clamp(roomId, MaxRelinkIdLength),
            reason
        });
        return true;
    }

    internal static bool SendRelinkRoomKick(string peerId, string roomId, int reason = 0)
    {
        if (!IsEnabled || !_connected || !IsValidNodeId(peerId) || string.IsNullOrWhiteSpace(roomId))
            return false;
        SendCommandFireAndForget(new
        {
            op = "send_relink_room_kick",
            peer_id = peerId.Trim().ToLowerInvariant(),
            room_id = Clamp(roomId, MaxRelinkIdLength),
            reason
        });
        return true;
    }

    internal static bool SendRelinkRoomInvite(string peerId, string roomId, int worldId, int subMode, string payloadJson)
    {
        if (!IsEnabled || !_connected || !IsValidNodeId(peerId) || string.IsNullOrWhiteSpace(roomId))
            return false;
        if (payloadJson is { Length: > MaxRelinkRoomPayloadChars })
            return false;
        SendCommandFireAndForget(new
        {
            op = "send_relink_room_invite",
            peer_id = peerId.Trim().ToLowerInvariant(),
            room_id = Clamp(roomId, MaxRelinkIdLength),
            world_id = worldId,
            sub_mode = subMode,
            payload_json = payloadJson ?? string.Empty
        });
        return true;
    }

    internal static bool SendRelinkRoomAction(string peerId, string roomId, string action, string payloadJson)
    {
        if (!IsEnabled || !_connected || !IsValidNodeId(peerId) || string.IsNullOrWhiteSpace(roomId) || string.IsNullOrWhiteSpace(action))
            return false;
        if (payloadJson is { Length: > MaxRelinkRoomPayloadChars })
        {
            Log.Warn($"Dropping send_relink_room_action '{action}' to {peerId} for room '{roomId}': payload length {payloadJson.Length} exceeds {MaxRelinkRoomPayloadChars}");
            return false;
        }
        SendCommandFireAndForget(new
        {
            op = "send_relink_room_action",
            peer_id = peerId.Trim().ToLowerInvariant(),
            room_id = Clamp(roomId, MaxRelinkIdLength),
            action = Clamp(action, MaxDisplayNameLength),
            payload_json = payloadJson ?? string.Empty
        });
        return true;
    }

    internal static bool SendRelinkRoomState(string peerId, string roomId, long seq, bool isDelta, string payloadJson)
    {
        if (!IsEnabled || !_connected || !IsValidNodeId(peerId) || string.IsNullOrWhiteSpace(roomId))
            return false;
        if (payloadJson is { Length: > MaxRelinkRoomPayloadChars })
        {
            Log.Warn($"Dropping send_relink_room_state seq={seq} to {peerId} for room '{roomId}': payload length {payloadJson.Length} exceeds {MaxRelinkRoomPayloadChars}");
            return false;
        }
        SendCommandFireAndForget(new
        {
            op = "send_relink_room_state",
            peer_id = peerId.Trim().ToLowerInvariant(),
            room_id = Clamp(roomId, MaxRelinkIdLength),
            seq,
            is_delta = isDelta,
            payload_json = payloadJson ?? string.Empty
        });
        return true;
    }

    internal static void WatchRelinkRoom(string roomId, IReadOnlyList<string> peers)
    {
        if (string.IsNullOrWhiteSpace(roomId))
            return;
        string normalizedRoom = Clamp(roomId, MaxRelinkIdLength);
        List<string> validPeers = peers
            .Where(IsValidNodeId)
            .Select(p => p.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (validPeers.Count == 0)
        {
            UnwatchRelinkRoom(normalizedRoom);
            return;
        }
        WatchedRelinkRooms[normalizedRoom] = validPeers;
        if (IsEnabled && _connected)
            SendCommandFireAndForget(new { op = "watch_relink_room", room_id = normalizedRoom, peers = validPeers });
    }

    internal static void UnwatchRelinkRoom(string roomId)
    {
        if (string.IsNullOrWhiteSpace(roomId))
            return;
        string normalizedRoom = Clamp(roomId, MaxRelinkIdLength);
        WatchedRelinkRooms.TryRemove(normalizedRoom, out _);
        if (IsEnabled && _connected)
            SendCommandFireAndForget(new { op = "unwatch_relink_room", room_id = normalizedRoom });
    }

    internal static bool SendRelinkFightStart(string peerId, string roomId, string fightId, string payloadJson)
    {
        if (SendRelinkFightStartOverride is { } hook)
            return hook(peerId, roomId, fightId, payloadJson);
        if (!IsEnabled || !_connected || !IsValidNodeId(peerId) || string.IsNullOrWhiteSpace(roomId) || string.IsNullOrWhiteSpace(fightId))
            return false;
        if (payloadJson is { Length: > MaxRelinkRoomPayloadChars })
            return false;
        SendCommandFireAndForget(new
        {
            op = "send_relink_fight_start",
            peer_id = peerId.Trim().ToLowerInvariant(),
            room_id = Clamp(roomId, MaxRelinkIdLength),
            fight_id = Clamp(fightId, MaxRelinkIdLength),
            payload_json = payloadJson ?? string.Empty
        });
        return true;
    }

    internal static bool JoinRelinkFight(string fightId, byte localCtrlId, IReadOnlyList<P2PRelinkFightPeer> peers)
    {
        if (JoinRelinkFightOverride is { } hook)
            return hook(fightId, localCtrlId, peers);
        if (!IsEnabled || !_connected || string.IsNullOrWhiteSpace(fightId) || localCtrlId == 0)
            return false;
        List<P2PRelinkFightPeer> validPeers = peers
            .Where(p => p is not null && IsValidNodeId(p.PeerId) && p.CtrlId > 0)
            .Select(p => new P2PRelinkFightPeer { PeerId = p.PeerId.Trim().ToLowerInvariant(), CtrlId = p.CtrlId })
            .ToList();
        SendCommandFireAndForget(new
        {
            op = "join_relink_fight",
            fight_id = Clamp(fightId, MaxRelinkIdLength),
            local_ctrl_id = localCtrlId,
            peers = validPeers
        });
        return true;
    }

    internal static bool LeaveRelinkFight(string fightId)
    {
        if (LeaveRelinkFightOverride is { } hook)
            return hook(fightId);
        if (!IsEnabled || !_connected || string.IsNullOrWhiteSpace(fightId))
            return false;
        SendCommandFireAndForget(new
        {
            op = "leave_relink_fight",
            fight_id = Clamp(fightId, MaxRelinkIdLength)
        });
        return true;
    }

    internal static bool SendRelinkFightFrame(
        string fightId,
        byte fromCtrlId,
        byte toCtrlId,
        string packetName,
        byte[] rawMsgPack)
    {
        if (SendRelinkFightFrameOverride is { } hook)
            return hook(fightId, fromCtrlId, toCtrlId, packetName, rawMsgPack);
        if (!IsEnabled || !_connected
            || string.IsNullOrWhiteSpace(fightId)
            || string.IsNullOrWhiteSpace(packetName)
            || rawMsgPack is null
            || rawMsgPack.Length > MaxRelinkFightFramePayloadBytes)
            return false;
        SendCommandFireAndForget(new
        {
            op = "send_relink_fight_frame",
            fight_id = Clamp(fightId, MaxRelinkIdLength),
            from_ctrl_id = fromCtrlId,
            to_ctrl_id = toCtrlId,
            packet_name = Clamp(packetName, MaxRelinkIdLength),
            payload_b64 = Convert.ToBase64String(rawMsgPack)
        });
        return true;
    }

    internal static bool TryGetPeerIdByUid(uint uid, out string peerId)
    {
        if (PeersByUid.TryGetValue(uid, out P2PPeerRecord? rec))
        {
            peerId = rec.PeerId;
            return true;
        }
        peerId = string.Empty;
        return false;
    }

    internal static bool TryGetUidByPeerId(string peerId, out uint uid) =>
        UidsByPeerId.TryGetValue(peerId, out uid);

    private static P2PRelinkRecruitListing? SanitizeRelinkRecruit(string fromPeer, P2PRelinkRecruitListing? raw, long now)
    {
        if (raw is null || string.IsNullOrWhiteSpace(raw.RoomId) || raw.RoomId.Length > MaxRelinkIdLength)
            return null;
        if (!string.Equals(raw.HostPeerId, fromPeer, StringComparison.OrdinalIgnoreCase))
            return null;
        if (raw.WorldId != DlcRelinkModule.ActiveActivity.WorldId)
            return null;
        if (raw.MaxMembers is < 1 or > DlcRoomModule.RelinkMaxRoomPlayers
            || raw.MemberCount is < 0 or > DlcRoomModule.RelinkMaxRoomPlayers)
            return null;
        return new P2PRelinkRecruitListing
        {
            HostPeerId = fromPeer.Trim().ToLowerInvariant(),
            RoomId = Clamp(raw.RoomId, MaxRelinkIdLength),
            WorldId = raw.WorldId,
            SubMode = raw.SubMode,
            PreferredLevels = (raw.PreferredLevels ?? []).Where(id => id > 0).Distinct().Take(32).ToList(),
            MemberCount = raw.MemberCount,
            MaxMembers = raw.MaxMembers,
            AbilityLimit = Math.Max(0, raw.AbilityLimit),
            NeedMatchTeammate = raw.NeedMatchTeammate,
            FinalRankingExactMatch = raw.FinalRankingExactMatch,
            HostRankId = Math.Max(0, raw.HostRankId),
            HostName = FormatPeerDisplayName(fromPeer, raw.HostName),
            Active = raw.Active,
            UpdatedAt = raw.UpdatedAt > 0 ? raw.UpdatedAt : now
        };
    }

    internal static bool SendMentorApply(long localPlayerId, uint targetUid, bool isTeacherApplying)
    {
        if (!PeersByUid.TryGetValue(targetUid, out P2PPeerRecord? peer))
            return false;
        RecordOutboundApply(OutboundMentorApplies, localPlayerId, targetUid);
        if (IsEnabled && _connected)
            SendCommandFireAndForget(new { op = "send_mentor_apply", peer_id = peer.PeerId, is_teacher_applying = isTeacherApplying });
        return true;
    }

    internal static bool ConsumeOutboundMentorApply(long localPlayerId, uint fromUid) =>
        ConsumeOutboundApply(OutboundMentorApplies, localPlayerId, fromUid);

    internal static bool HasOutboundMentorApply(long localPlayerId, uint targetUid, long maxAgeSeconds = PendingApplyTtlSeconds)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long ttl = Math.Max(1, maxAgeSeconds);
        foreach (var kvp in OutboundMentorApplies)
        {
            if (now - kvp.Value > PendingApplyTtlSeconds)
                OutboundMentorApplies.TryRemove(kvp.Key, out _);
        }
        return OutboundMentorApplies.TryGetValue((localPlayerId, targetUid), out long createdAt)
            && now - createdAt <= ttl;
    }

    internal static bool SendMentorAccept(uint targetUid, bool isTeacherAccepting)
    {
        if (!PeersByUid.TryGetValue(targetUid, out P2PPeerRecord? peer))
            return false;
        if (IsEnabled && _connected)
            SendCommandFireAndForget(new { op = "send_mentor_accept", peer_id = peer.PeerId, is_teacher_accepting = isTeacherAccepting });
        return true;
    }

    internal static bool SendMentorRefuse(uint targetUid) => SendFriendOp("send_mentor_refuse", targetUid);
    internal static bool SendMentorDismiss(uint targetUid) => SendFriendOp("send_mentor_dismiss", targetUid);

    internal static bool SendMentorChat(Session session, uint targetUid, NotifyChatMessage message)
    {
        if (!PeersByUid.TryGetValue(targetUid, out P2PPeerRecord? peer))
            return false;
        if (IsEnabled && _connected)
            SendCommandFireAndForget(new { op = "send_mentor_chat", peer_id = peer.PeerId, msg = ToChatPayload(session, message) });
        return true;
    }

    private static string[] NormalizeBootstrapPeers(IEnumerable<string>? peers)
    {
        if (peers is null)
            return Array.Empty<string>();
        return peers
            .Where(IsValidNodeId)
            .Select(p => p.Trim().ToLowerInvariant())
            .Where(p => string.IsNullOrEmpty(_nodeId) || !string.Equals(p, _nodeId, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.Ordinal)
            .Take(64)
            .ToArray();
    }

    private static string[] MergeBootstrapPeers(string[]? existing, string[] incoming)
    {
        if (existing is null || existing.Length == 0)
            return incoming;
        if (incoming.Length == 0)
            return existing;
        return incoming.Concat(existing).Distinct(StringComparer.Ordinal).Take(64).ToArray();
    }

    public static void JoinGuild(string guildKey, IEnumerable<string>? bootstrapPeers = null)
    {
        if (!IsEnabled || string.IsNullOrWhiteSpace(guildKey))
            return;
        string[] normalized = NormalizeBootstrapPeers(bootstrapPeers);
        string[] merged = DesiredGuildTopics.AddOrUpdate(guildKey, normalized, (_, prev) => MergeBootstrapPeers(prev, normalized));
        if (_connected)
            SendCommandFireAndForget(new { op = "join_guild", guild_key = guildKey, bootstrap_peers = merged });
    }

    public static void LeaveGuild(string guildKey)
    {
        if (string.IsNullOrWhiteSpace(guildKey))
            return;
        DesiredGuildTopics.TryRemove(guildKey, out _);
        if (!IsEnabled || !_connected)
            return;
        SendCommandFireAndForget(new { op = "leave_guild", guild_key = guildKey });
    }

    internal static void PublishGuildAnnounce(P2PGuildSummary summary)
    {
        if (!IsEnabled)
            return;
        _lastHostedGuildAnnounce = summary.Active ? summary : null;
        if (_connected)
            SendCommandFireAndForget(new { op = "publish_guild_announce", summary });
    }

    internal static void PublishGuildState(P2PGuildSnapshot snapshot)
    {
        if (!IsEnabled || !_connected)
            return;
        if (snapshot.Summary.Active)
            _lastHostedGuildAnnounce = snapshot.Summary;
        SendCommandFireAndForget(new { op = "publish_guild_state", snapshot });
    }

    internal static void PublishGuildDisband(string guildKey)
    {
        if (string.IsNullOrWhiteSpace(guildKey))
            return;
        if (_lastHostedGuildAnnounce is { } prev && string.Equals(prev.GuildKey, guildKey, StringComparison.Ordinal))
            _lastHostedGuildAnnounce = null;
        DesiredGuildTopics.TryRemove(guildKey, out _);
        if (!IsEnabled || !_connected)
            return;
        SendCommandFireAndForget(new { op = "publish_guild_disband", guild_key = guildKey });
    }

    internal static void PublishGuildChat(Session session, string guildKey, NotifyChatMessage message)
    {
        if (!IsEnabled || !_connected || string.IsNullOrWhiteSpace(guildKey))
            return;
        DesiredGuildTopics.TryAdd(guildKey, Array.Empty<string>());
        SendCommandFireAndForget(new
        {
            op = "publish_guild_chat",
            guild_key = guildKey,
            msg = ToChatPayload(session, message),
            guild_rank_level = message.GuildRankLevel
        });
    }

    internal static void PublishGuildSystemChat(string guildKey, NotifyChatMessage message)
    {
        if (!IsEnabled || !_connected || string.IsNullOrWhiteSpace(guildKey))
            return;
        DesiredGuildTopics.TryAdd(guildKey, Array.Empty<string>());
        SendCommandFireAndForget(new
        {
            op = "publish_guild_chat",
            guild_key = guildKey,
            msg = new
            {
                msg_type = (int)ChatMsgType.System,
                content = message.Content ?? string.Empty,
                nick_name = message.NickName ?? string.Empty,
                icon = message.Icon,
                head_frame_id = message.HeadFrameId,
                nameplate_id = message.NameplateId,
                chat_board_id = message.ChatBoardId,
                medal_id = message.CurrMedalId,
                guild_name = message.GuildName ?? string.Empty,
                create_time = message.CreateTime
            },
            guild_rank_level = 1
        });
    }

    internal static void PublishGuildMemberStats(string guildKey, P2PGuildMemberStats stats)
    {
        if (!IsEnabled || !_connected || string.IsNullOrWhiteSpace(guildKey))
            return;
        DesiredGuildTopics.TryAdd(guildKey, Array.Empty<string>());
        SendCommandFireAndForget(new
        {
            op = "publish_guild_member_stats",
            guild_key = guildKey,
            stats
        });
    }

    internal static bool SendGuildApply(long localPlayerId, string hostPeerId, string guildKey)
    {
        if (!IsEnabled || !_connected || string.IsNullOrWhiteSpace(hostPeerId) || string.IsNullOrWhiteSpace(guildKey))
            return false;
        RecordOutboundGuildApply(hostPeerId, guildKey, localPlayerId);
        SendCommandFireAndForget(new { op = "send_guild_apply", peer_id = hostPeerId, guild_key = guildKey });
        return true;
    }

    internal static void RecordOutboundGuildApply(string hostPeerId, string guildKey, long localPlayerId)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var kvp in OutboundGuildApplies)
        {
            if (now - kvp.Value.CreatedAt > PendingApplyTtlSeconds)
                OutboundGuildApplies.TryRemove(kvp.Key, out _);
        }
        var key = (hostPeerId, guildKey);
        if (!OutboundGuildApplies.ContainsKey(key) && OutboundGuildApplies.Count >= MaxPendingApplies)
        {
            var oldest = OutboundGuildApplies.OrderBy(kvp => kvp.Value.CreatedAt).FirstOrDefault();
            if (!string.IsNullOrEmpty(oldest.Key.GuildKey))
                OutboundGuildApplies.TryRemove(oldest.Key, out _);
        }
        OutboundGuildApplies[key] = (localPlayerId, now);
        SaveOutboundApplies();
    }

    internal static bool ConsumeOutboundGuildApply(string hostPeerId, string guildKey, out long localPlayerId)
    {
        bool found = OutboundGuildApplies.TryRemove((hostPeerId, guildKey), out var entry);
        if (found)
            SaveOutboundApplies();
        if (found && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - entry.CreatedAt <= PendingApplyTtlSeconds)
        {
            localPlayerId = entry.LocalPlayerId;
            return true;
        }
        localPlayerId = 0;
        return false;
    }

    internal static bool TryGetOutboundGuildApplicant(string hostPeerId, string guildKey, out long localPlayerId)
    {
        if (OutboundGuildApplies.TryGetValue((hostPeerId, guildKey), out var entry)
            && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - entry.CreatedAt <= PendingApplyTtlSeconds)
        {
            localPlayerId = entry.LocalPlayerId;
            return true;
        }
        localPlayerId = 0;
        return false;
    }

    internal static bool SendGuildApplyAck(string targetPeerId, string guildKey, bool approved, P2PGuildSnapshot? snapshot)
    {
        if (!IsEnabled || !_connected || string.IsNullOrWhiteSpace(targetPeerId) || string.IsNullOrWhiteSpace(guildKey))
            return false;
        SendCommandFireAndForget(new { op = "send_guild_apply_ack", peer_id = targetPeerId, guild_key = guildKey, approved, snapshot });
        return true;
    }

    internal static bool SendGuildLeave(string hostPeerId, string guildKey)
    {
        if (!IsEnabled || !_connected || string.IsNullOrWhiteSpace(hostPeerId) || string.IsNullOrWhiteSpace(guildKey))
            return false;
        SendCommandFireAndForget(new { op = "send_guild_leave", peer_id = hostPeerId, guild_key = guildKey });
        return true;
    }

    internal static bool SendGuildKick(string targetPeerId, string guildKey)
    {
        if (!IsEnabled || !_connected || string.IsNullOrWhiteSpace(targetPeerId) || string.IsNullOrWhiteSpace(guildKey))
            return false;
        SendCommandFireAndForget(new { op = "send_guild_kick", peer_id = targetPeerId, guild_key = guildKey });
        return true;
    }

    internal static bool SendGuildInvite(string targetPeerId, P2PGuildSummary summary, P2PPeerProfile inviter)
    {
        if (!IsEnabled || !_connected || string.IsNullOrWhiteSpace(targetPeerId))
            return false;
        SendCommandFireAndForget(new { op = "send_guild_invite", peer_id = targetPeerId, summary, inviter });
        return true;
    }

    internal static bool SendGuildInviteDecline(string hostPeerId, string guildKey, P2PPeerProfile profile)
    {
        if (!IsEnabled || !_connected || string.IsNullOrWhiteSpace(hostPeerId) || string.IsNullOrWhiteSpace(guildKey))
            return false;
        SendCommandFireAndForget(new { op = "send_guild_invite_ack", peer_id = hostPeerId, guild_key = guildKey, accepted = false, profile });
        return true;
    }

    internal static bool TryAcceptGuildInvite(
        long localPlayerId,
        string hostPeerId,
        string guildKey,
        P2PPeerProfile profile,
        out bool approved,
        out P2PGuildSnapshot? snapshot,
        int timeoutMs = 8000)
    {
        approved = false;
        snapshot = null;
        if (!IsEnabled || !_connected || string.IsNullOrWhiteSpace(hostPeerId) || string.IsNullOrWhiteSpace(guildKey))
            return false;

        var key = (hostPeerId, guildKey);
        var tcs = new TaskCompletionSource<(bool Approved, P2PGuildSnapshot? Snapshot)>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!PendingGuildInviteAccepts.TryAdd(key, tcs))
            return false;

        RecordOutboundGuildApply(hostPeerId, guildKey, localPlayerId);
        try
        {
            SendCommandFireAndForget(new { op = "send_guild_invite_ack", peer_id = hostPeerId, guild_key = guildKey, accepted = true, profile });
            // The recorded apply stays: a host that answers later has already added this player, so its answer still joins.
            bool waited = tcs.Task.Wait(timeoutMs);
            if (!waited && PendingGuildInviteAccepts.TryRemove(key, out _))
                return false;
            (approved, snapshot) = tcs.Task.GetAwaiter().GetResult();
            return true;
        }
        catch
        {
            OutboundGuildApplies.TryRemove(key, out _);
            return false;
        }
        finally
        {
            PendingGuildInviteAccepts.TryRemove(key, out _);
            if (_hasInboundQueue)
                TrySignalInboundWake();
        }
    }

    internal static void CacheInboundGuildInvite(P2PGuildInviteRecord record, long now)
    {
        foreach (var kvp in InboundGuildInvitesByKey)
        {
            if (kvp.Value.ExpiresAt <= now)
                InboundGuildInvitesByKey.TryRemove(kvp.Key, out _);
        }
        if (!InboundGuildInvitesByKey.ContainsKey(record.GuildKey) && InboundGuildInvitesByKey.Count >= MaxPendingApplies)
        {
            var oldest = InboundGuildInvitesByKey.OrderBy(kvp => kvp.Value.CreatedAt).FirstOrDefault();
            if (!string.IsNullOrEmpty(oldest.Key))
                InboundGuildInvitesByKey.TryRemove(oldest.Key, out _);
        }
        InboundGuildInvitesByKey[record.GuildKey] = record;
        SaveOutboundApplies();
    }

    internal static List<P2PGuildInviteRecord> SnapshotInboundGuildInvites(long now) =>
        InboundGuildInvitesByKey.Values
            .Where(inv => inv.ExpiresAt > now)
            .OrderByDescending(inv => inv.CreatedAt)
            .ToList();

    internal static bool TryGetInboundGuildInvite(uint guildId, long now, out P2PGuildInviteRecord invite)
    {
        foreach (var kvp in InboundGuildInvitesByKey)
        {
            if (kvp.Value.ExpiresAt <= now)
                InboundGuildInvitesByKey.TryRemove(kvp.Key, out _);
            else if (kvp.Value.GuildId == guildId)
            {
                invite = kvp.Value;
                return true;
            }
        }
        invite = null!;
        return false;
    }

    internal static void RemoveInboundGuildInvite(string guildKey)
    {
        if (InboundGuildInvitesByKey.TryRemove(guildKey, out _))
            SaveOutboundApplies();
    }

    internal static bool HasInboundGuildInvite(long now, IReadOnlyDictionary<uint, uint>? blocked = null) =>
        InboundGuildInvitesByKey.Values.Any(inv =>
            inv.ExpiresAt > now && (blocked is null || !blocked.ContainsKey(inv.InviterUid)));

    internal static IReadOnlyList<P2PGuildSummary> SnapshotRemoteGuilds() =>
        RemoteGuildsByKey.Values
            .Where(g => g.Active && !string.Equals(g.HostPeerId, _nodeId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(g => g.MemberCount)
            .ThenByDescending(g => g.ContributeIn7Days)
            .ThenBy(g => g.GuildId)
            .ToList();

    internal static bool TryGetRemoteGuildByKey(string guildKey, out P2PGuildSummary summary) =>
        RemoteGuildsByKey.TryGetValue(guildKey, out summary!);

    internal static bool TryFindRemoteGuild(uint guildId, out P2PGuildSummary summary)
    {
        if (RemoteGuildKeyById.TryGetValue(guildId, out string? key)
            && RemoteGuildsByKey.TryGetValue(key, out P2PGuildSummary? byKey)
            && byKey.Active
            && !string.Equals(byKey.HostPeerId, _nodeId, StringComparison.OrdinalIgnoreCase))
        {
            summary = byKey;
            return true;
        }
        List<P2PGuildSummary> bySource = RemoteGuildsByKey.Values
            .Where(g => g.Active && g.SourceGuildId == guildId
                && !string.Equals(g.HostPeerId, _nodeId, StringComparison.OrdinalIgnoreCase))
            .Take(2)
            .ToList();
        if (bySource.Count == 1)
        {
            summary = bySource[0];
            return true;
        }
        summary = null!;
        return false;
    }

    internal static void RemoveRemoteGuild(string guildKey)
    {
        if (RemoteGuildsByKey.TryRemove(guildKey, out P2PGuildSummary? removed))
            RemoteGuildKeyById.TryRemove(removed.GuildId, out _);
    }

    private static List<int>? SanitizePositiveIntList(IEnumerable<int>? values, int cap = 128)
    {
        if (values is null)
            return null;
        List<int> list = values.Where(v => v > 0).Distinct().Take(cap).ToList();
        return list.Count > 0 ? list : null;
    }

    private static List<int>? SanitizeAllowedIntList(IEnumerable<int>? values, HashSet<int> allowed, int maxCount)
    {
        if (values is null) return null;
        List<int> list = [];
        HashSet<int> seen = [];
        foreach (int id in values)
        {
            if (allowed.Contains(id) && seen.Add(id))
            {
                list.Add(id);
                if (list.Count >= maxCount) break;
            }
        }
        return list.Count > 0 ? list : null;
    }

    private static string SanitizeRankNames(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;
        try
        {
            JArray arr = JArray.Parse(raw);
            if (arr.Count is 0 or > 5)
                return string.Empty;
            List<object> clean = [];
            HashSet<int> seenIds = [];
            foreach (JToken token in arr)
            {
                if (token is not JObject obj)
                    return string.Empty;
                int id = obj.Value<int?>("Id") ?? 0;
                if (id is < 1 or > 5 || !seenIds.Add(id))
                    return string.Empty;
                string name = SanitizeUntrustedText(obj.Value<string>("Name"), 32);
                if (string.IsNullOrWhiteSpace(name))
                    return string.Empty;
                clean.Add(new { Id = id, Name = name });
            }
            return JsonConvert.SerializeObject(clean);
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }

    private static P2PGuildSummary? SanitizeGuildSummary(P2PGuildSummary? summary)
    {
        if (summary is null || string.IsNullOrWhiteSpace(summary.GuildKey) || string.IsNullOrWhiteSpace(summary.HostPeerId))
            return null;
        if (summary.SourceGuildId == 0 || summary.GuildId is < 50_000_000u or > 99_999_999u)
            return null;
        int safeIcon = ValidGuildPortraitIdsLazy.Value.Contains(summary.IconId)
            ? summary.IconId
            : DefaultGuildPortraitIdLazy.Value;
        int safeDormTheme = ValidDormThemeIdsLazy.Value.Contains(summary.DormThemeId) ? summary.DormThemeId : 0;
        return new P2PGuildSummary
        {
            GuildKey = summary.GuildKey,
            HostPeerId = summary.HostPeerId,
            GuildId = summary.GuildId,
            SourceGuildId = summary.SourceGuildId,
            Name = SanitizeUntrustedText(summary.Name, MaxDisplayNameLength),
            IconId = safeIcon,
            Level = Math.Clamp(summary.Level, 1, MaxGuildLevelLazy.Value),
            Declaration = SanitizeUntrustedText(summary.Declaration, MaxChatContentLength),
            Notice = SanitizeUntrustedText(summary.Notice, MaxChatContentLength),
            Option = summary.Option,
            MinLevel = Math.Max(1, summary.MinLevel),
            MemberCount = Math.Max(0, summary.MemberCount),
            MaxMembers = Math.Max(1, summary.MaxMembers),
            ContributeIn7Days = Math.Clamp(summary.ContributeIn7Days, 0, 1_000_000_000),
            LeaderName = Clamp(StripSpoofedGmPrefix(StripTagsAndControls(summary.LeaderName)), MaxDisplayNameLength),
            CreatedAt = Math.Clamp(summary.CreatedAt, 0L, uint.MaxValue),
            Active = summary.Active,
            RankNames = SanitizeRankNames(summary.RankNames),
            TalentPointFromBuild = Math.Clamp(summary.TalentPointFromBuild, 0, 1_000_000_000),
            Build = Math.Clamp(summary.Build, 0, 1_000_000_000),
            GiftContribute = Math.Clamp(summary.GiftContribute, 0, 1_000_000_000),
            ContributeLeft = Math.Clamp(summary.ContributeLeft, 0, 1_000_000_000),
            DormThemeId = safeDormTheme,
            DormBgmIds = SanitizeAllowedIntList(summary.DormBgmIds, ValidDormBgmIdsLazy.Value, 64),
            DormThemes = SanitizeAllowedIntList(summary.DormThemes, ValidDormThemeIdsLazy.Value, 64),
            DormBgms = SanitizeAllowedIntList(summary.DormBgms, ValidDormBgmIdsLazy.Value, 256),
            HeadPortraits = SanitizeAllowedIntList(summary.HeadPortraits, ValidGuildPortraitIdsLazy.Value, 128)
        };
    }

    private static P2PGuildMemberStats? SanitizeGuildMemberStats(P2PGuildMemberStats? stats)
    {
        if (stats is null)
            return null;
        return new P2PGuildMemberStats
        {
            ContributeIn7Days = Math.Clamp(stats.ContributeIn7Days, 0, 1_000_000_000),
            ContributeAct = Math.Clamp(stats.ContributeAct, 0, 1_000_000_000),
            ContributeHistory = Math.Clamp(stats.ContributeHistory, 0, 1_000_000_000),
            Popularity = Math.Clamp(stats.Popularity, 0, 1_000_000_000),
            LastLoginTime = Math.Clamp(stats.LastLoginTime, 0L, uint.MaxValue),
            OnlineFlag = stats.OnlineFlag != 0 ? 1 : 0,
            Profile = SanitizeProfile(stats.Profile)
        };
    }

    private static P2PGuildSnapshot? SanitizeGuildSnapshot(P2PGuildSnapshot? snapshot)
    {
        if (snapshot is null)
            return null;
        P2PGuildSummary? summary = SanitizeGuildSummary(snapshot.Summary);
        if (summary is null)
            return null;
        List<P2PGuildMemberSummary> members = [];
        foreach (P2PGuildMemberSummary m in snapshot.Members.Take(128))
        {
            if (string.IsNullOrWhiteSpace(m.PeerId) || !IsSyntheticPeerUid(m.Uid))
                continue;
            P2PPeerProfile prof = SanitizeProfile(m.Profile) ?? new P2PPeerProfile();
            members.Add(new P2PGuildMemberSummary
            {
                PeerId = m.PeerId,
                Uid = m.Uid,
                Rank = Math.Clamp(m.Rank, 1, 5),
                JoinedAt = Math.Clamp(m.JoinedAt, 0L, uint.MaxValue),
                Profile = prof,
                ContributeIn7Days = Math.Clamp(m.ContributeIn7Days, 0, 1_000_000_000),
                ContributeAct = Math.Clamp(m.ContributeAct, 0, 1_000_000_000),
                ContributeHistory = Math.Clamp(m.ContributeHistory, 0, 1_000_000_000),
                Popularity = Math.Clamp(m.Popularity, 0, 1_000_000_000),
                LastLoginTime = Math.Clamp(m.LastLoginTime, 0L, uint.MaxValue),
                OnlineFlag = m.OnlineFlag != 0 ? 1 : 0
            });
        }
        List<P2PGuildNewsSummary>? news = null;
        if (snapshot.News is { Count: > 0 })
        {
            news = [];
            foreach (P2PGuildNewsSummary n in snapshot.News.TakeLast(30))
            {
                if (n is null || n.MsgId <= 0)
                    continue;
                news.Add(new P2PGuildNewsSummary
                {
                    Id = Math.Clamp(n.Id, 0L, 1_000_000_000L),
                    MsgId = n.MsgId,
                    Time = Math.Clamp(n.Time, 0L, uint.MaxValue),
                    Params = (n.Params ?? []).Take(5).Select(p => SanitizeUntrustedText(p, MaxDisplayNameLength)).ToList()
                });
            }
        }
        return new P2PGuildSnapshot { Summary = summary, Members = members, News = news };
    }

    private static void CacheRemoteGuild(string fromPeer, P2PGuildSummary? raw)
    {
        if (raw is null || !string.Equals(raw.HostPeerId, fromPeer, StringComparison.Ordinal))
            return;
        if (!string.Equals(raw.GuildKey, $"{fromPeer}:{raw.SourceGuildId}", StringComparison.Ordinal))
            return;
        if (!raw.Active)
        {
            RemoveRemoteGuild(raw.GuildKey);
            return;
        }
        P2PGuildSummary? clean = SanitizeGuildSummary(raw);
        if (clean is null)
            return;
        if (!RemoteGuildsByKey.ContainsKey(clean.GuildKey) && RemoteGuildsByKey.Count >= MaxCachedPeers)
            return;
        RemoteGuildsByKey[clean.GuildKey] = clean;
        RemoteGuildKeyById[clean.GuildId] = clean.GuildKey;
    }

    public static void JoinDorm(string guildKey, int themeId, int channelId, IEnumerable<string>? bootstrapPeers = null)
    {
        if (!IsEnabled)
            return;
        string gk = guildKey ?? string.Empty;
        string[] normalized = NormalizeBootstrapPeers(bootstrapPeers);
        string[] merged = DesiredDorms.AddOrUpdate((gk, themeId, channelId), normalized, (_, prev) => MergeBootstrapPeers(prev, normalized));
        if (_connected)
            SendCommandFireAndForget(new { op = "join_dorm", guild_key = gk, theme_id = themeId, channel_id = channelId, bootstrap_peers = merged });
    }

    public static void LeaveDorm(string guildKey, int themeId, int channelId)
    {
        string gk = guildKey ?? string.Empty;
        DesiredDorms.TryRemove((gk, themeId, channelId), out _);
        if (!IsEnabled || !_connected)
            return;
        SendCommandFireAndForget(new { op = "leave_dorm", guild_key = gk, theme_id = themeId, channel_id = channelId });
    }

    public static void PublishDormSync(string guildKey, int themeId, int channelId, GuildDormPlayerData player)
    {
        if (!IsEnabled || !_connected)
            return;
        GuildDormRoomPosition pos = player.Position ?? new GuildDormRoomPosition();
        SendCommandFireAndForget(new
        {
            op = "publish_dorm_sync",
            state = new
            {
                guild_key = guildKey ?? string.Empty,
                theme_id = themeId,
                channel_id = channelId,
                player_name = player.PlayerName ?? string.Empty,
                character_id = player.CharacterId,
                x = pos.X,
                y = pos.Y,
                z = pos.Z,
                angle = pos.Angle,
                state = player.State
            }
        });
    }

    public static void PublishDormAction(string guildKey, int themeId, int channelId, int actionId)
    {
        if (!IsEnabled || !_connected)
            return;
        SendCommandFireAndForget(new { op = "publish_dorm_action", guild_key = guildKey ?? string.Empty, theme_id = themeId, channel_id = channelId, action_id = actionId });
    }

    public static void PublishDormNote(string guildKey, int themeId, int channelId, int note)
    {
        if (!IsEnabled || !_connected)
            return;
        SendCommandFireAndForget(new { op = "publish_dorm_note", guild_key = guildKey ?? string.Empty, theme_id = themeId, channel_id = channelId, note });
    }

    public static void PublishDormExit(string guildKey, int themeId, int channelId)
    {
        if (!IsEnabled || !_connected)
            return;
        SendCommandFireAndForget(new { op = "publish_dorm_exit", guild_key = guildKey ?? string.Empty, theme_id = themeId, channel_id = channelId });
    }

    public static void JoinBigWorld(int levelId)
    {
        if (!IsEnabled || !Handlers.BigWorld.BigWorldP2PHub.IsPublicHubLevel(levelId))
            return;
        DesiredBigWorldHubs.TryAdd(levelId, 0);
        if (_connected)
            SendCommandFireAndForget(new { op = "join_bigworld", level_id = levelId, bootstrap_peers = Array.Empty<string>() });
    }

    public static void LeaveBigWorld(int levelId)
    {
        DesiredBigWorldHubs.TryRemove(levelId, out _);
        if (!IsEnabled || !_connected)
            return;
        SendCommandFireAndForget(new { op = "leave_bigworld", level_id = levelId });
    }

    public static void PublishBigWorldSync(P2PBigWorldPeerState state)
    {
        if (!IsEnabled || !_connected || !Handlers.BigWorld.BigWorldP2PHub.IsPublicHubLevel(state.LevelId))
            return;
        SendCommandFireAndForget(new { op = "publish_bigworld_sync", state });
    }

    public static void PublishBigWorldExit(int levelId)
    {
        if (!IsEnabled || !_connected || !Handlers.BigWorld.BigWorldP2PHub.IsPublicHubLevel(levelId))
            return;
        SendCommandFireAndForget(new { op = "publish_bigworld_exit", level_id = levelId });
    }

    public static void PublishBigWorldChat(Session session, int levelId, NotifyChatMessage message)
    {
        if (!IsEnabled || !_connected || !Handlers.BigWorld.BigWorldP2PHub.IsPublicHubLevel(levelId))
            return;
        if (message.MsgType == ChatMsgType.Normal && (message.Content?.TrimStart('\r', '\n').StartsWith('/') ?? false))
            return;
        SendCommandFireAndForget(new
        {
            op = "publish_bigworld_chat",
            level_id = levelId,
            msg = ToChatPayload(session, message)
        });
    }

    public static void PublishBigWorldBehavior(int levelId, P2PBigWorldBehavior behavior)
    {
        if (!IsEnabled || !_connected || !Handlers.BigWorld.BigWorldP2PHub.IsPublicHubLevel(levelId))
            return;
        SendCommandFireAndForget(new
        {
            op = "publish_bigworld_behavior",
            level_id = levelId,
            behavior
        });
    }

    internal static bool TryGetPeerRecord(uint uid, out P2PPeerRecord record) =>
        PeersByUid.TryGetValue(uid, out record!);

    internal static bool TryGetPeerRecordByPeerId(string peerId, out P2PPeerRecord record)
    {
        if (!string.IsNullOrEmpty(peerId)
            && UidsByPeerId.TryGetValue(peerId, out uint uid)
            && PeersByUid.TryGetValue(uid, out P2PPeerRecord? found))
        {
            record = found;
            return true;
        }
        record = null!;
        return false;
    }

    private static bool SendFriendOp(string op, uint targetUid)
    {
        if (!PeersByUid.TryGetValue(targetUid, out P2PPeerRecord? peer))
            return false;
        if (IsEnabled && _connected)
            SendCommandFireAndForget(new { op, peer_id = peer.PeerId });
        return true;
    }

    internal static string DisplayName(string? peerId, P2PPeerProfile? profile) =>
        FormatPeerDisplayName(peerId, profile?.Name);

    internal static List<GetPlayerInfoListResponse.GetPlayerInfoListResponsePlayerInfo> GetRemoteRecommendList(Player localPlayer, int limit)
    {
        if (limit <= 0 || PeersByUid.IsEmpty)
            return [];
        List<GetPlayerInfoListResponse.GetPlayerInfoListResponsePlayerInfo> results = [];
        foreach (P2PPeerRecord peer in PeersByUid.Values
            .OrderByDescending(p => p.Online)
            .ThenByDescending(p => !string.IsNullOrWhiteSpace(p.Profile?.Name))
            .ThenByDescending(p => p.UpdatedAt)
            .ThenBy(p => p.Uid))
        {
            if (localPlayer.Social.Friends.ContainsKey(peer.Uid) || localPlayer.Social.Blocked.ContainsKey(peer.Uid))
                continue;
            if (TryGetRemotePlayerInfo(peer.Uid, out var info))
            {
                results.Add(info);
                if (results.Count >= limit)
                    break;
            }
        }
        return results;
    }

    internal static bool TryGetRemotePlayerInfo(uint playerId, out GetPlayerInfoListResponse.GetPlayerInfoListResponsePlayerInfo info)
    {
        if (!PeersByUid.TryGetValue(playerId, out P2PPeerRecord? peer))
        {
            info = null!;
            return false;
        }
        P2PPeerProfile prof = peer.Profile ?? new P2PPeerProfile { Level = 1 };
        info = new GetPlayerInfoListResponse.GetPlayerInfoListResponsePlayerInfo
        {
            Id = peer.Uid,
            Name = DisplayName(peer.PeerId, prof),
            Level = Math.Max(1, prof.Level),
            FriendExp = 0,
            Sign = prof.Sign,
            CurrHeadPortraitId = prof.HeadPortraitId > 0 ? prof.HeadPortraitId : DefaultHeadPortraitId,
            CurrHeadFrameId = (int)(prof.HeadFrameId > 0 ? prof.HeadFrameId : (uint)DefaultHeadFrameId),
            LastLoginTime = (uint)Math.Clamp(peer.UpdatedAt, 0, uint.MaxValue),
            IsOnline = peer.Online,
            CurrMedalId = (int)prof.MedalId,
            IsCancel = false,
            DlcMultiplayerTitle = 0
        };
        return true;
    }

    private static object ToChatPayload(Session session, NotifyChatMessage message) => new
    {
        msg_type = (int)message.MsgType,
        content = message.Content ?? string.Empty,
        nick_name = session.player.PlayerData.Name ?? string.Empty,
        icon = message.Icon,
        head_frame_id = message.HeadFrameId,
        nameplate_id = message.NameplateId,
        chat_board_id = message.ChatBoardId,
        medal_id = message.CurrMedalId,
        guild_name = message.GuildName ?? string.Empty,
        create_time = message.CreateTime,
        profile = BuildLocalProfile(session),
        dlc_room_recruit_info = message.DlcRoomRecruitInfo is { } recruit ? new
        {
            node_id = recruit.NodeId ?? string.Empty,
            room_id = recruit.RoomId ?? string.Empty,
            title = recruit.Title ?? string.Empty,
            world = recruit.World,
            level = recruit.Level,
            cur_num = recruit.CurNum,
            max_num = recruit.MaxNum,
            ability_limit = recruit.AbilityLimit,
            version = recruit.Version,
            sub_mode = recruit.SubMode
        } : null
    };

    private static async Task RunLoopAsync(string host, int port, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            StreamWriter? writer = null;
            try
            {
                using TcpClient client = new();
                await client.ConnectAsync(host, port, ct);
                using NetworkStream stream = client.GetStream();
                using StreamReader reader = new(stream, Encoding.UTF8, leaveOpen: true);
                writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

                await WriteLock.WaitAsync(ct);
                try { _writer = writer; }
                finally { WriteLock.Release(); }
                _hasInboundQueue = false;
                _connected = true;
                Log.Info($"Connected to AscNet.P2P sidecar at {host}:{port}");

                // Re-sync local profile and re-join desired channels, guilds, & dorms on connect/reconnect.
                if (_lastLocalProfile is { } profile)
                    await SendCommandAsync(new { op = "hello", profile }, ct);
                foreach (int ch in DesiredChannels.Keys)
                    await SendCommandAsync(new { op = "join_channel", channel = ch, bootstrap_peers = Array.Empty<string>() }, ct);
                foreach (var kvp in DesiredGuildTopics)
                    await SendCommandAsync(new { op = "join_guild", guild_key = kvp.Key, bootstrap_peers = kvp.Value }, ct);
                if (_lastHostedGuildAnnounce is { } hostedGuild)
                    await SendCommandAsync(new { op = "publish_guild_announce", summary = hostedGuild }, ct);
                foreach (var kvp in DesiredDorms)
                    await SendCommandAsync(new { op = "join_dorm", guild_key = kvp.Key.GuildKey, theme_id = kvp.Key.ThemeId, channel_id = kvp.Key.ChannelId, bootstrap_peers = kvp.Value }, ct);
                foreach (int bwLevel in DesiredBigWorldHubs.Keys)
                    await SendCommandAsync(new { op = "join_bigworld", level_id = bwLevel, bootstrap_peers = Array.Empty<string>() }, ct);
                if (_desiredRelinkRecruit)
                    await SendCommandAsync(new { op = "join_relink_recruit", bootstrap_peers = Array.Empty<string>() }, ct);
                if (_lastHostedRelinkRecruit is { Active: true } hostedRecruit)
                    await SendCommandAsync(new { op = "publish_relink_recruit", listing = hostedRecruit }, ct);
                foreach (var kvp in WatchedRelinkRooms)
                    await SendCommandAsync(new { op = "watch_relink_room", room_id = kvp.Key, peers = kvp.Value }, ct);
                Handlers.BigWorld.BigWorldP2PHub.OnBridgeReconnected();
                _ = Task.Run(RepublishActiveSessionScores);
                await SendCommandAsync(new { op = "status", inbound_queue = true }, ct);

                using CancellationTokenSource connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                Task pumpTask = PumpOutboundCommandsAsync(connCts.Token);
                Task statePumpTask = PumpInboundStateEventsAsync(connCts.Token);
                Task inboundPollTask = PollInboundAsync(connCts.Token);
                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        string? line = await reader.ReadLineAsync(ct);
                        if (line is null)
                            break;
                        if (string.IsNullOrWhiteSpace(line))
                            continue;
                        HandleEventLine(line, asyncStateEvents: true);
                    }
                }
                finally
                {
                    connCts.Cancel();
                    try { await pumpTask; } catch (OperationCanceledException) { }
                    try { await statePumpTask; } catch (OperationCanceledException) { }
                    try { await inboundPollTask; } catch (OperationCanceledException) { }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Debug($"AscNet.P2P sidecar connection unavailable ({host}:{port}): {ex.Message}");
            }
            finally
            {
                _connected = false;
                await WriteLock.WaitAsync(CancellationToken.None);
                try { _writer = null; }
                finally { WriteLock.Release(); }
                writer?.Dispose();
            }

            try { await Task.Delay(TimeSpan.FromSeconds(5), ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private static async Task PumpOutboundCommandsAsync(CancellationToken ct)
    {
        await foreach (string json in OutboundCommandQueue.Reader.ReadAllAsync(ct))
        {
            try
            {
                await WriteLock.WaitAsync(ct);
                try
                {
                    if (_writer is not null)
                        await _writer.WriteLineAsync(json);
                }
                finally
                {
                    WriteLock.Release();
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Debug($"P2P command send failed: {ex.Message}");
                break;
            }
        }
    }

    private static void SendCommandFireAndForget(object payload)
    {
        try
        {
            string json = JsonConvert.SerializeObject(payload);
            OutboundCommandQueue.Writer.TryWrite(json);
        }
        catch (Exception ex)
        {
            Log.Debug($"P2P command enqueue failed: {ex.Message}");
        }
    }

    private static async Task SendCommandAsync(object payload, CancellationToken ct)
    {
        StreamWriter? writer = _writer;
        if (writer is null)
            return;
        string json = JsonConvert.SerializeObject(payload);
        await WriteLock.WaitAsync(ct);
        try
        {
            if (_writer is not null)
                await _writer.WriteLineAsync(json);
        }
        finally
        {
            WriteLock.Release();
        }
    }

    /// <summary>
    /// Parses and dispatches a single NDJSON event line from <c>ascnet-p2p</c>.
    /// Exposed internally for deterministic unit tests.
    /// </summary>
    private static async Task PumpInboundStateEventsAsync(CancellationToken ct)
    {
        await foreach (Action work in InboundStateEventQueue.Reader.ReadAllAsync(ct))
        {
            try { work(); }
            catch (Exception ex) { Log.Warn($"P2P event handler failed: {ex.Message}"); }
        }
    }

    private static void DispatchStateEvent(Action work, bool asyncStateEvents)
    {
        if (asyncStateEvents)
            InboundStateEventQueue.Writer.TryWrite(work);
        else
            work();
    }

    private static async Task PollInboundAsync(CancellationToken ct)
    {
        long cursor = 0;
        TimeSpan wait = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            try { await InboundWake.WaitAsync(wait, ct); }
            catch (OperationCanceledException) { break; }
            wait = TimeSpan.FromSeconds(1);
            if (!_hasInboundQueue)
                continue;

            TaskCompletionSource<JArray> pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _pendingInboundBatch, pending);
            JArray deliveries;
            try
            {
                await SendCommandAsync(new { op = "read_inbound", after = cursor }, ct);
                deliveries = await pending.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
            catch (TimeoutException) { continue; }
            finally { Volatile.Write(ref _pendingInboundBatch, null); }

            List<long> completed = ProcessInboundBatch(deliveries, ref cursor);
            if (completed.Count > 0)
                await SendCommandAsync(new { op = "ack_inbound", ids = completed }, ct);
            if (deliveries.Count > 0 && completed.Count < deliveries.Count)
                wait = TimeSpan.FromMilliseconds(200);
        }
    }

    internal static List<long> ProcessInboundBatch(JArray deliveries, ref long cursor)
    {
        List<long> completed = [];
        List<(long Id, JObject Payload)> remaining = [];
        foreach (JObject delivery in deliveries.OfType<JObject>())
        {
            long id = delivery.Value<long>("id");
            if (id <= 0) continue;
            cursor = id;
            try
            {
                if (delivery["payload"] is not JObject payload)
                    completed.Add(id);
                else if (TryCompleteInboundGuildWaiter(payload))
                    completed.Add(id);
                else
                    remaining.Add((id, payload));
            }
            catch (Exception ex) when (MalformedInboundPayload(ex))
            {
                Log.Warn($"Ignoring malformed P2P delivery {id}: {ex.Message}");
                completed.Add(id);
            }
        }

        foreach (var (id, payload) in remaining)
        {
            try
            {
                if (TryHandleInboundDelivery(payload)) completed.Add(id);
            }
            catch (Exception ex) { Log.Warn($"P2P delivery {id} will be retried: {ex.Message}"); }
        }
        return completed;
    }

    private static bool TryCompleteInboundGuildWaiter(JObject payload) =>
        payload.Value<string>("event") == "guild_apply_ack"
        && CompleteGuildApplyWaiter(payload.Value<string>("from_peer") ?? string.Empty,
            payload.Value<string>("guild_key") ?? string.Empty, payload.Value<bool>("approved"),
            SanitizeGuildSnapshot(payload["snapshot"]?.ToObject<P2PGuildSnapshot>()));

    private static bool MalformedInboundPayload(Exception ex) =>
        ex is JsonException or FormatException or InvalidCastException;

    internal static bool TryHandleInboundDelivery(JObject payload)
    {
        bool acquired = false;
        try
        {
            if (!PendingGuildInviteAccepts.IsEmpty)
                Monitor.TryEnter(GuildModule.MembershipLock, 0, ref acquired);
            else
                Monitor.Enter(GuildModule.MembershipLock, ref acquired);
            if (!acquired)
                return false;

            bool serverEvent = payload.Value<string>("event") is "guild_apply" or "guild_apply_ack" or
                "guild_invite_ack" or "guild_member_left" or "guild_member_kicked";
            if (!serverEvent && !Server.Instance.Sessions.Values.Any(s => s.State is SessionState.Authenticated))
                return false;

            return DispatchBridgeEvent(payload, asyncStateEvents: false, fromInbox: true);
        }
        finally
        {
            if (acquired)
                Monitor.Exit(GuildModule.MembershipLock);
        }
    }

    private static bool CompleteGuildApplyWaiter(string fromPeer, string guildKey, bool approved, P2PGuildSnapshot? snapshot)
    {
        if (!PendingGuildInviteAccepts.TryRemove((fromPeer, guildKey), out var waiter))
            return false;
        waiter.TrySetResult((approved, snapshot));
        return true;
    }

    internal static void HandleEventLine(string line, bool asyncStateEvents = false)
    {
        JObject root;
        try { root = JObject.Parse(line); }
        catch (JsonException ex)
        {
            Log.Warn($"Ignoring malformed P2P event JSON: {ex.Message}");
            return;
        }

        DispatchBridgeEvent(root, asyncStateEvents, fromInbox: false);
    }

    private static bool DispatchBridgeEvent(JObject root, bool asyncStateEvents, bool fromInbox)
    {
        try
        {
            string? ev = root.Value<string>("event");
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            switch (ev)
            {
                case "ready":
                    _hasInboundQueue = root.Value<bool>("inbound_queue");
                    _nodeId = root.Value<string>("node_id");
                    _syntheticUid = root.Value<uint>("synthetic_uid");
                    Log.Info($"AscNet.P2P ready: node_id={_nodeId} synthetic_uid={_syntheticUid}");
                    if (_hasInboundQueue)
                        TrySignalInboundWake();
                    if (_connected)
                    {
                        GuildModule.OnP2PReady();
                        DlcRoomModule.OnP2PReady();
                    }
                    break;

                case "inbound_ready" when !fromInbox:
                    TrySignalInboundWake();
                    break;

                case "inbound_pending" when !fromInbox:
                    if (root["deliveries"] is JArray batch)
                        Volatile.Read(ref _pendingInboundBatch)?.TrySetResult(batch);
                    break;

                case "world_chat":
                {
                    int channel = root.Value<int>("channel");
                    string fromPeer = root.Value<string>("from_peer") ?? string.Empty;
                    uint fromUid = root.Value<uint>("from_uid");
                    string? msgId = root.Value<string>("msg_id");
                    JObject? msgObj = root["msg"] as JObject;
                    if (msgObj is null || !IsSyntheticPeerUid(fromUid))
                        break;
                    bool isLocalSelf = !string.IsNullOrEmpty(_nodeId) && string.Equals(fromPeer, _nodeId, StringComparison.OrdinalIgnoreCase);
                    P2PPeerProfile? profile = ExtractChatProfile(msgObj);
                    if (!isLocalSelf)
                        CachePeerProfile(fromPeer, fromUid, true, profile, now);
                    NotifyChatMessage chat = BuildIncomingNotify(ChatChannelType.World, fromPeer, fromUid, 0, msgObj, now);
                    ChatModule.DeliverP2PWorldChat(channel, chat, msgId, isLocalSelf);
                    break;
                }

                case "world_chat_history":
                {
                    int channel = root.Value<int>("channel");
                    if (channel < 1 || channel > 8 || root["messages"] is not JArray messages)
                        break;
                    List<(string MsgId, bool IsLocalSelf, NotifyChatMessage Message)> parsed = [];
                    foreach (JToken token in messages)
                    {
                        if (token is not JObject item)
                            continue;
                        string fromPeer = item.Value<string>("from_peer") ?? string.Empty;
                        uint fromUid = item.Value<uint>("from_uid");
                        string msgId = item.Value<string>("msg_id") ?? string.Empty;
                        if (string.IsNullOrEmpty(fromPeer) || !IsSyntheticPeerUid(fromUid) || item["msg"] is not JObject msgObj)
                            continue;
                        bool isLocalSelf = !string.IsNullOrEmpty(_nodeId) && string.Equals(fromPeer, _nodeId, StringComparison.OrdinalIgnoreCase);
                        P2PPeerProfile? profile = ExtractChatProfile(msgObj);
                        long msgTime = msgObj.Value<long?>("create_time") is > 0 and long ts ? ts : 0;
                        if (!isLocalSelf)
                            CachePeerProfileIfAbsent(fromPeer, fromUid, profile, now, msgTime);
                        NotifyChatMessage chat = BuildIncomingNotify(ChatChannelType.World, fromPeer, fromUid, 0, msgObj, now);
                        parsed.Add((msgId, isLocalSelf, chat));
                    }
                    ChatModule.IngestP2PWorldChatHistory(channel, parsed);
                    break;
                }

                case "direct_chat":
                {
                    string fromPeer = root.Value<string>("from_peer") ?? string.Empty;
                    uint fromUid = root.Value<uint>("from_uid");
                    JObject? msgObj = root["msg"] as JObject;
                    if (msgObj is null || !IsSyntheticPeerUid(fromUid))
                        break;
                    P2PPeerProfile? profile = ExtractChatProfile(msgObj);
                    CachePeerProfile(fromPeer, fromUid, true, profile, now);
                    NotifyChatMessage chat = BuildIncomingNotify(ChatChannelType.Private, fromPeer, fromUid, 0, msgObj, now);
                    if (!ChatModule.HandleP2PDirectChat(chat) && fromInbox)
                        return false;
                    break;
                }

                case "peer_profile":
                {
                    string peerId = root.Value<string>("peer_id") ?? string.Empty;
                    uint uid = root.Value<uint>("uid");
                    bool online = root.Value<bool>("online");
                    P2PPeerProfile? profile = root["profile"]?.ToObject<P2PPeerProfile>();
                    if (!string.IsNullOrEmpty(peerId) && IsSyntheticPeerUid(uid))
                        CachePeerProfile(peerId, uid, online, profile, now);
                    break;
                }

                case "friend_apply":
                {
                    string fromPeer = root.Value<string>("from_peer") ?? string.Empty;
                    uint fromUid = root.Value<uint>("from_uid");
                    P2PPeerProfile? profile = root["profile"]?.ToObject<P2PPeerProfile>();
                    if (!string.IsNullOrEmpty(fromPeer) && IsSyntheticPeerUid(fromUid))
                    {
                        CachePeerProfile(fromPeer, fromUid, true, profile, now);
                        DispatchStateEvent(() => SocialModule.OnP2PFriendApply(fromUid), asyncStateEvents);
                    }
                    break;
                }

                case "friend_accepted":
                {
                    string fromPeer = root.Value<string>("from_peer") ?? string.Empty;
                    uint fromUid = root.Value<uint>("from_uid");
                    P2PPeerProfile? profile = root["profile"]?.ToObject<P2PPeerProfile>();
                    if (!string.IsNullOrEmpty(fromPeer) && IsSyntheticPeerUid(fromUid))
                    {
                        CachePeerProfile(fromPeer, fromUid, true, profile, now);
                        DispatchStateEvent(() => SocialModule.OnP2PFriendAccepted(fromUid), asyncStateEvents);
                    }
                    break;
                }

                case "friend_refused":
                {
                    uint fromUid = root.Value<uint>("from_uid");
                    if (IsSyntheticPeerUid(fromUid))
                        DispatchStateEvent(() => SocialModule.OnP2PFriendRefused(fromUid), asyncStateEvents);
                    break;
                }

                case "friend_deleted":
                {
                    uint fromUid = root.Value<uint>("from_uid");
                    if (IsSyntheticPeerUid(fromUid))
                        DispatchStateEvent(() => SocialModule.OnP2PFriendDeleted(fromUid), asyncStateEvents);
                    break;
                }

                case "score_update":
                {
                    IngestScoreUpdate(
                        root.Value<string>("from_peer") ?? string.Empty,
                        root.Value<uint>("from_uid"),
                        root.Value<bool?>("historical") ?? false,
                        root["entry"] as JObject,
                        now);
                    break;
                }

                case "leaderboard_snapshot":
                {
                    if (root["entries"] is JArray entries)
                    {
                        foreach (JToken tok in entries)
                        {
                            if (tok is not JObject item)
                                continue;
                            IngestScoreUpdate(
                                item.Value<string>("from_peer") ?? string.Empty,
                                item.Value<uint>("from_uid"),
                                historical: true,
                                item["entry"] as JObject,
                                now);
                        }
                    }
                    break;
                }

                case "mentor_apply":
                {
                    string fromPeer = root.Value<string>("from_peer") ?? string.Empty;
                    uint fromUid = root.Value<uint>("from_uid");
                    bool isTeacherApplying = root.Value<bool>("is_teacher_applying");
                    P2PPeerProfile? profile = root["profile"]?.ToObject<P2PPeerProfile>();
                    if (!string.IsNullOrEmpty(fromPeer) && IsSyntheticPeerUid(fromUid))
                    {
                        CachePeerProfile(fromPeer, fromUid, true, profile, now);
                        DispatchStateEvent(() => MentorModule.OnP2PMentorApply(fromUid, isTeacherApplying), asyncStateEvents);
                    }
                    break;
                }

                case "mentor_accepted":
                {
                    string fromPeer = root.Value<string>("from_peer") ?? string.Empty;
                    uint fromUid = root.Value<uint>("from_uid");
                    bool isTeacherAccepting = root.Value<bool>("is_teacher_accepting");
                    P2PPeerProfile? profile = root["profile"]?.ToObject<P2PPeerProfile>();
                    if (!string.IsNullOrEmpty(fromPeer) && IsSyntheticPeerUid(fromUid))
                    {
                        CachePeerProfile(fromPeer, fromUid, true, profile, now);
                        DispatchStateEvent(() => MentorModule.OnP2PMentorAccepted(fromUid, isTeacherAccepting), asyncStateEvents);
                    }
                    break;
                }

                case "mentor_refused":
                {
                    uint fromUid = root.Value<uint>("from_uid");
                    if (IsSyntheticPeerUid(fromUid))
                        DispatchStateEvent(() => MentorModule.OnP2PMentorRefused(fromUid), asyncStateEvents);
                    break;
                }

                case "mentor_dismissed":
                {
                    uint fromUid = root.Value<uint>("from_uid");
                    if (IsSyntheticPeerUid(fromUid))
                        DispatchStateEvent(() => MentorModule.OnP2PMentorDismissed(fromUid), asyncStateEvents);
                    break;
                }

                case "mentor_chat":
                {
                    string fromPeer = root.Value<string>("from_peer") ?? string.Empty;
                    uint fromUid = root.Value<uint>("from_uid");
                    JObject? msgObj = root["msg"] as JObject;
                    if (msgObj is null || !IsSyntheticPeerUid(fromUid))
                        break;
                    P2PPeerProfile? profile = ExtractChatProfile(msgObj);
                    CachePeerProfile(fromPeer, fromUid, true, profile, now);
                    NotifyChatMessage chat = BuildIncomingNotify(ChatChannelType.Mentor, fromPeer, fromUid, 0, msgObj, now);
                    DispatchStateEvent(() => MentorModule.OnP2PMentorChat(fromUid, chat), asyncStateEvents);
                    break;
                }

                case "dorm_sync":
                {
                    string fromPeer = root.Value<string>("from_peer") ?? string.Empty;
                    uint fromUid = root.Value<uint>("from_uid");
                    JObject? stateObj = root["state"] as JObject;
                    if (stateObj is null || !IsSyntheticPeerUid(fromUid))
                        break;
                    GuildDormRoomWorld.OnP2PDormSync(
                        stateObj.Value<string>("guild_key") ?? string.Empty,
                        fromUid,
                        stateObj.Value<int>("theme_id"),
                        stateObj.Value<int>("channel_id"),
                        FormatPeerDisplayName(fromPeer, stateObj.Value<string>("player_name") ?? "Commandant"),
                        stateObj.Value<int>("character_id"),
                        stateObj.Value<float>("x"),
                        stateObj.Value<float>("y"),
                        stateObj.Value<float>("z"),
                        stateObj.Value<float>("angle"),
                        stateObj.Value<int>("state"));
                    break;
                }

                case "dorm_action":
                {
                    uint fromUid = root.Value<uint>("from_uid");
                    if (!IsSyntheticPeerUid(fromUid))
                        break;
                    GuildDormRoomWorld.OnP2PDormAction(
                        root.Value<string>("guild_key") ?? string.Empty,
                        fromUid,
                        root.Value<int>("theme_id"),
                        root.Value<int>("channel_id"),
                        root.Value<int>("action_id"));
                    break;
                }

                case "dorm_note":
                {
                    uint fromUid = root.Value<uint>("from_uid");
                    if (!IsSyntheticPeerUid(fromUid))
                        break;
                    GuildDormRoomWorld.OnP2PDormNote(
                        root.Value<string>("guild_key") ?? string.Empty,
                        fromUid,
                        root.Value<int>("theme_id"),
                        root.Value<int>("channel_id"),
                        root.Value<int>("note"));
                    break;
                }

                case "dorm_exit":
                {
                    uint fromUid = root.Value<uint>("from_uid");
                    if (!IsSyntheticPeerUid(fromUid))
                        break;
                    GuildDormRoomWorld.OnP2PDormExit(
                        root.Value<string>("guild_key") ?? string.Empty,
                        fromUid,
                        root.Value<int>("theme_id"),
                        root.Value<int>("channel_id"));
                    break;
                }

                case "dorm_neighbor_up":
                {
                    GuildDormRoomWorld.OnP2PDormNeighborUp(
                        root.Value<string>("guild_key") ?? string.Empty,
                        root.Value<int>("theme_id"),
                        root.Value<int>("channel_id"));
                    break;
                }

                case "bigworld_sync":
                {
                    string fromPeer = root.Value<string>("from_peer") ?? string.Empty;
                    uint fromUid = root.Value<uint>("from_uid");
                    P2PBigWorldPeerState? state = root["state"]?.ToObject<P2PBigWorldPeerState>();
                    if (state is null || string.IsNullOrEmpty(fromPeer) || !IsSyntheticPeerUid(fromUid))
                        break;
                    string rawName = state.PlayerName ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(rawName))
                        CachePeerProfileIfAbsent(fromPeer, fromUid, new P2PPeerProfile { Name = rawName, Level = 1 }, now);
                    state.PlayerName = FormatPeerDisplayName(fromPeer, rawName);
                    if (state.Parts is { Count: > 32 })
                        state.Parts = state.Parts.Take(32).ToList();
                    Handlers.BigWorld.BigWorldP2PHub.OnRemoteSync(fromPeer, fromUid, state);
                    break;
                }

                case "bigworld_exit":
                {
                    uint fromUid = root.Value<uint>("from_uid");
                    int levelId = root.Value<int>("level_id");
                    if (!IsSyntheticPeerUid(fromUid))
                        break;
                    Handlers.BigWorld.BigWorldP2PHub.OnRemoteExit(fromUid, levelId);
                    break;
                }

                case "bigworld_chat":
                {
                    string fromPeer = root.Value<string>("from_peer") ?? string.Empty;
                    uint fromUid = root.Value<uint>("from_uid");
                    int levelId = root.Value<int>("level_id");
                    JObject? msgObj = root["msg"] as JObject;
                    if (msgObj is null || string.IsNullOrEmpty(fromPeer) || !IsSyntheticPeerUid(fromUid))
                        break;
                    CachePeerProfile(fromPeer, fromUid, true, ExtractChatProfile(msgObj), now);
                    NotifyChatMessage chat = BuildIncomingNotify(ChatChannelType.Room, fromPeer, fromUid, 0, msgObj, now);
                    DispatchStateEvent(() => Handlers.BigWorld.BigWorldP2PHub.OnRemoteChat(levelId, chat), asyncStateEvents);
                    break;
                }

                case "bigworld_behavior":
                {
                    string fromPeer = root.Value<string>("from_peer") ?? string.Empty;
                    uint fromUid = root.Value<uint>("from_uid");
                    int levelId = root.Value<int>("level_id");
                    P2PBigWorldBehavior? behavior = root["behavior"]?.ToObject<P2PBigWorldBehavior>();
                    if (behavior is null || string.IsNullOrEmpty(fromPeer) || !IsSyntheticPeerUid(fromUid))
                        break;
                    Handlers.BigWorld.BigWorldP2PHub.OnRemoteBehavior(fromPeer, fromUid, levelId, behavior);
                    break;
                }

                case "guild_announce":
                {
                    string fromPeer = root.Value<string>("from_peer") ?? string.Empty;
                    P2PGuildSummary? summary = root["summary"]?.ToObject<P2PGuildSummary>();
                    if (!string.IsNullOrEmpty(fromPeer))
                        CacheRemoteGuild(fromPeer, summary);
                    break;
                }

                case "guild_apply":
                {
                    string fromPeer = root.Value<string>("from_peer") ?? string.Empty;
                    uint fromUid = root.Value<uint>("from_uid");
                    string guildKey = root.Value<string>("guild_key") ?? string.Empty;
                    P2PPeerProfile? profile = SanitizeProfile(root["profile"]?.ToObject<P2PPeerProfile>());
                    if (!string.IsNullOrEmpty(fromPeer) && IsSyntheticPeerUid(fromUid) && !string.IsNullOrEmpty(guildKey))
                    {
                        CachePeerProfile(fromPeer, fromUid, true, profile, now);
                        DispatchStateEvent(() => GuildModule.OnP2PGuildApply(fromPeer, fromUid, guildKey, profile), asyncStateEvents);
                    }
                    break;
                }

                case "guild_apply_ack":
                {
                    string fromPeer = root.Value<string>("from_peer") ?? string.Empty;
                    string guildKey = root.Value<string>("guild_key") ?? string.Empty;
                    bool approved = root.Value<bool>("approved");
                    P2PGuildSnapshot? snapshot = SanitizeGuildSnapshot(root["snapshot"]?.ToObject<P2PGuildSnapshot>());
                    if (!string.IsNullOrEmpty(fromPeer) && !string.IsNullOrEmpty(guildKey))
                    {
                        if (CompleteGuildApplyWaiter(fromPeer, guildKey, approved, snapshot))
                            break;
                        DispatchStateEvent(() => GuildModule.OnP2PGuildApplyAck(fromPeer, guildKey, approved, snapshot), asyncStateEvents);
                    }
                    break;
                }

                case "guild_invite":
                {
                    string fromPeer = root.Value<string>("from_peer") ?? string.Empty;
                    uint fromUid = root.Value<uint>("from_uid");
                    P2PGuildSummary? summary = SanitizeGuildSummary(root["summary"]?.ToObject<P2PGuildSummary>());
                    P2PPeerProfile? inviter = SanitizeProfile(root["inviter"]?.ToObject<P2PPeerProfile>());
                    if (!string.IsNullOrEmpty(fromPeer)
                        && IsSyntheticPeerUid(fromUid)
                        && summary is not null
                        && summary.Active
                        && string.Equals(summary.HostPeerId, fromPeer, StringComparison.Ordinal)
                        && string.Equals(summary.GuildKey, $"{fromPeer}:{summary.SourceGuildId}", StringComparison.Ordinal))
                    {
                        CachePeerProfile(fromPeer, fromUid, true, inviter, now);
                        CacheRemoteGuild(fromPeer, summary);
                        DispatchStateEvent(() => GuildModule.OnP2PGuildInvite(fromPeer, fromUid, summary, inviter), asyncStateEvents);
                    }
                    break;
                }

                case "guild_invite_ack":
                {
                    string fromPeer = root.Value<string>("from_peer") ?? string.Empty;
                    uint fromUid = root.Value<uint>("from_uid");
                    string guildKey = root.Value<string>("guild_key") ?? string.Empty;
                    bool accepted = root.Value<bool>("accepted");
                    P2PPeerProfile? profile = SanitizeProfile(root["profile"]?.ToObject<P2PPeerProfile>());
                    if (!string.IsNullOrEmpty(fromPeer) && IsSyntheticPeerUid(fromUid) && !string.IsNullOrEmpty(guildKey))
                    {
                        CachePeerProfile(fromPeer, fromUid, true, profile, now);
                        DispatchStateEvent(() => GuildModule.OnP2PGuildInviteAck(fromPeer, fromUid, guildKey, accepted, profile), asyncStateEvents);
                    }
                    break;
                }

                case "guild_state_sync":
                {
                    string fromPeer = root.Value<string>("from_peer") ?? string.Empty;
                    P2PGuildSnapshot? snapshot = SanitizeGuildSnapshot(root["snapshot"]?.ToObject<P2PGuildSnapshot>());
                    if (!string.IsNullOrEmpty(fromPeer) && snapshot is not null
                        && string.Equals(snapshot.Summary.HostPeerId, fromPeer, StringComparison.Ordinal)
                        && snapshot.Summary.GuildKey.StartsWith(fromPeer + ":", StringComparison.Ordinal))
                    {
                        CacheRemoteGuild(fromPeer, snapshot.Summary);
                        if (!snapshot.Summary.Active)
                            RemoveInboundGuildInvite(snapshot.Summary.GuildKey);
                        DispatchStateEvent(() => GuildModule.OnP2PGuildStateSync(fromPeer, snapshot), asyncStateEvents);
                    }
                    break;
                }

                case "guild_chat":
                {
                    string fromPeer = root.Value<string>("from_peer") ?? string.Empty;
                    uint fromUid = root.Value<uint>("from_uid");
                    string guildKey = root.Value<string>("guild_key") ?? string.Empty;
                    JObject? msgObj = root["msg"] as JObject;
                    if (msgObj is null || string.IsNullOrEmpty(fromPeer) || string.IsNullOrEmpty(guildKey) || !IsSyntheticPeerUid(fromUid))
                        break;
                    NotifyChatMessage chat = BuildIncomingNotify(ChatChannelType.Guild, fromPeer, fromUid, 0, msgObj, now);
                    if (chat.MsgType != ChatMsgType.System)
                        CachePeerProfile(fromPeer, fromUid, true, ExtractChatProfile(msgObj), now);
                    DispatchStateEvent(() => GuildModule.OnP2PGuildChat(fromPeer, guildKey, chat), asyncStateEvents);
                    break;
                }

                case "guild_member_stats":
                {
                    string fromPeer = root.Value<string>("from_peer") ?? string.Empty;
                    uint fromUid = root.Value<uint>("from_uid");
                    string guildKey = root.Value<string>("guild_key") ?? string.Empty;
                    P2PGuildMemberStats? stats = SanitizeGuildMemberStats(root["stats"]?.ToObject<P2PGuildMemberStats>());
                    if (stats is null || string.IsNullOrEmpty(fromPeer) || string.IsNullOrEmpty(guildKey) || !IsSyntheticPeerUid(fromUid))
                        break;
                    if (stats.Profile is not null)
                        CachePeerProfile(fromPeer, fromUid, true, stats.Profile, now);
                    DispatchStateEvent(() => GuildModule.OnP2PGuildMemberStats(fromPeer, fromUid, guildKey, stats), asyncStateEvents);
                    break;
                }

                case "guild_member_left":
                {
                    string fromPeer = root.Value<string>("from_peer") ?? string.Empty;
                    uint fromUid = root.Value<uint>("from_uid");
                    string guildKey = root.Value<string>("guild_key") ?? string.Empty;
                    if (!string.IsNullOrEmpty(fromPeer) && IsSyntheticPeerUid(fromUid) && !string.IsNullOrEmpty(guildKey))
                        DispatchStateEvent(() => GuildModule.OnP2PGuildMemberLeft(fromPeer, fromUid, guildKey), asyncStateEvents);
                    break;
                }

                case "guild_member_kicked":
                {
                    string fromPeer = root.Value<string>("from_peer") ?? string.Empty;
                    string guildKey = root.Value<string>("guild_key") ?? string.Empty;
                    if (!string.IsNullOrEmpty(fromPeer) && !string.IsNullOrEmpty(guildKey))
                        DispatchStateEvent(() => GuildModule.OnP2PGuildMemberKicked(fromPeer, guildKey), asyncStateEvents);
                    break;
                }

                case "profile_showcase_request":
                {
                    string requestId = root.Value<string>("request_id") ?? string.Empty;
                    string fromPeer = root.Value<string>("from_peer") ?? string.Empty;
                    uint fromUid = root.Value<uint>("from_uid");
                    string section = root.Value<string>("section") ?? string.Empty;
                    long characterId = root.Value<long>("character_id");
                    if (string.IsNullOrEmpty(requestId) || string.IsNullOrEmpty(fromPeer) || !IsSyntheticPeerUid(fromUid) || !ValidShowcaseSections.Contains(section))
                        break;
                    if (!InboundShowcaseGate.Wait(0))
                    {
                        ReplyProfileShowcase(requestId, Handlers.ProfileModule.ShowcaseTransientErrorCode, string.Empty);
                        break;
                    }
                    Task.Run(() =>
                    {
                        try { ProfileModule.HandleRemoteShowcaseRequest(requestId, fromPeer, fromUid, section, characterId); }
                        finally { InboundShowcaseGate.Release(); }
                    });
                    break;
                }

                case "profile_showcase_response":
                {
                    string requestId = root.Value<string>("request_id") ?? string.Empty;
                    int code = root.Value<int>("code");
                    string payloadJson = root.Value<string>("payload_json") ?? string.Empty;
                    if (!string.IsNullOrEmpty(requestId) && PendingShowcaseRequests.TryRemove(requestId, out var tcs))
                        tcs.TrySetResult((code, payloadJson));
                    break;
                }

                case "guild_disbanded":
                {
                    string fromPeer = root.Value<string>("from_peer") ?? string.Empty;
                    string guildKey = root.Value<string>("guild_key") ?? string.Empty;
                    if (!string.IsNullOrEmpty(fromPeer) && guildKey.StartsWith(fromPeer + ":", StringComparison.Ordinal))
                    {
                        RemoveRemoteGuild(guildKey);
                        RemoveInboundGuildInvite(guildKey);
                        DispatchStateEvent(() => GuildModule.OnP2PGuildDisbanded(fromPeer, guildKey), asyncStateEvents);
                    }
                    break;
                }

                case "status":
                {
                    _nodeId = root.Value<string>("node_id") ?? _nodeId;
                    uint suid = root.Value<uint>("synthetic_uid");
                    if (suid > 0) _syntheticUid = suid;
                    if (root["peers"] is JArray peers)
                    {
                        foreach (JToken item in peers)
                        {
                            string peerId = item.Value<string>("peer_id") ?? string.Empty;
                            uint uid = item.Value<uint>("uid");
                            bool online = item.Value<bool>("online");
                            long updatedAt = item.Value<long>("updated_at");
                            P2PPeerProfile? profile = item["profile"]?.ToObject<P2PPeerProfile>();
                            if (!string.IsNullOrEmpty(peerId) && IsSyntheticPeerUid(uid))
                                CachePeerProfile(peerId, uid, online, profile, now, updatedAt);
                        }
                    }
                    break;
                }

                case "relink_recruit":
                {
                    string fromPeer = (root.Value<string>("from_peer") ?? string.Empty).Trim().ToLowerInvariant();
                    uint fromUid = root.Value<uint>("from_uid");
                    P2PRelinkRecruitListing? raw = root["listing"]?.ToObject<P2PRelinkRecruitListing>();
                    if (string.IsNullOrEmpty(fromPeer) || !IsSyntheticPeerUid(fromUid))
                        break;
                    P2PRelinkRecruitListing? listing = SanitizeRelinkRecruit(fromPeer, raw, now);
                    if (listing is null)
                        break;
                    string key = $"{listing.HostPeerId}:{listing.RoomId}";
                    if (!listing.Active || listing.MemberCount <= 0)
                    {
                        RemoteRelinkRecruits.TryRemove(key, out _);
                    }
                    else
                    {
                        if (!RemoteRelinkRecruits.ContainsKey(key) && RemoteRelinkRecruits.Count >= MaxCachedPeers)
                        {
                            var oldest = RemoteRelinkRecruits.OrderBy(kvp => kvp.Value.UpdatedAt).FirstOrDefault();
                            if (!string.IsNullOrEmpty(oldest.Key))
                                RemoteRelinkRecruits.TryRemove(oldest.Key, out _);
                        }
                        RemoteRelinkRecruits[key] = listing;
                    }
                    DispatchStateEvent(() => DlcRoomModule.OnP2PRelinkRecruitReceived(fromPeer, fromUid, listing), asyncStateEvents);
                    break;
                }

                case "relink_room_join":
                {
                    string fromPeer = (root.Value<string>("from_peer") ?? string.Empty).Trim().ToLowerInvariant();
                    uint fromUid = root.Value<uint>("from_uid");
                    string roomId = Clamp(root.Value<string>("room_id"), MaxRelinkIdLength);
                    string payloadJson = Clamp(root.Value<string>("payload_json"), MaxRelinkRoomPayloadChars);
                    P2PPeerProfile? profile = SanitizeProfile(root["profile"]?.ToObject<P2PPeerProfile>());
                    if (!string.IsNullOrEmpty(fromPeer) && IsSyntheticPeerUid(fromUid) && !string.IsNullOrEmpty(roomId))
                    {
                        CachePeerProfile(fromPeer, fromUid, true, profile, now);
                        DispatchStateEvent(() => DlcRoomModule.OnP2PRelinkRoomJoin(fromPeer, fromUid, roomId, profile, payloadJson), asyncStateEvents);
                    }
                    break;
                }

                case "relink_room_join_ack":
                {
                    string fromPeer = (root.Value<string>("from_peer") ?? string.Empty).Trim().ToLowerInvariant();
                    string roomId = Clamp(root.Value<string>("room_id"), MaxRelinkIdLength);
                    bool accepted = root.Value<bool>("accepted");
                    int code = root.Value<int>("code");
                    string payloadJson = Clamp(root.Value<string>("payload_json"), MaxRelinkRoomPayloadChars);
                    if (string.IsNullOrEmpty(fromPeer) || string.IsNullOrEmpty(roomId))
                        break;
                    // Only deliver to an active caller awaiting a join to (fromPeer, roomId); drop unsolicited acks.
                    if (PendingRelinkRoomJoins.TryRemove((fromPeer, roomId), out var joinWaiter))
                        joinWaiter.TrySetResult((accepted, code, payloadJson));
                    break;
                }

                case "relink_room_leave":
                {
                    string fromPeer = (root.Value<string>("from_peer") ?? string.Empty).Trim().ToLowerInvariant();
                    uint fromUid = root.Value<uint>("from_uid");
                    string roomId = Clamp(root.Value<string>("room_id"), MaxRelinkIdLength);
                    int reason = root.Value<int?>("reason") ?? 0;
                    if (!string.IsNullOrEmpty(fromPeer) && IsSyntheticPeerUid(fromUid) && !string.IsNullOrEmpty(roomId))
                        DispatchStateEvent(() => DlcRoomModule.OnP2PRelinkRoomLeave(fromPeer, fromUid, roomId, reason), asyncStateEvents);
                    break;
                }

                case "relink_room_kick":
                {
                    string fromPeer = (root.Value<string>("from_peer") ?? string.Empty).Trim().ToLowerInvariant();
                    uint fromUid = root.Value<uint>("from_uid");
                    string roomId = Clamp(root.Value<string>("room_id"), MaxRelinkIdLength);
                    int reason = root.Value<int?>("reason") ?? 0;
                    if (!string.IsNullOrEmpty(fromPeer) && !string.IsNullOrEmpty(roomId))
                        DispatchStateEvent(() => DlcRoomModule.OnP2PRelinkRoomKick(fromPeer, fromUid, roomId, reason), asyncStateEvents);
                    break;
                }

                case "relink_room_invite":
                {
                    string fromPeer = (root.Value<string>("from_peer") ?? string.Empty).Trim().ToLowerInvariant();
                    uint fromUid = root.Value<uint>("from_uid");
                    string roomId = Clamp(root.Value<string>("room_id"), MaxRelinkIdLength);
                    int worldId = root.Value<int>("world_id");
                    int subMode = root.Value<int>("sub_mode");
                    string payloadJson = Clamp(root.Value<string>("payload_json"), MaxRelinkRoomPayloadChars);
                    P2PPeerProfile? inviter = SanitizeProfile(root["inviter"]?.ToObject<P2PPeerProfile>());
                    if (!string.IsNullOrEmpty(fromPeer) && IsSyntheticPeerUid(fromUid) && !string.IsNullOrEmpty(roomId))
                    {
                        CachePeerProfile(fromPeer, fromUid, true, inviter, now);
                        DispatchStateEvent(() => DlcRoomModule.OnP2PRelinkRoomInvite(fromPeer, fromUid, roomId, worldId, subMode, inviter, payloadJson), asyncStateEvents);
                    }
                    break;
                }

                case "relink_room_action":
                {
                    string fromPeer = (root.Value<string>("from_peer") ?? string.Empty).Trim().ToLowerInvariant();
                    uint fromUid = root.Value<uint>("from_uid");
                    string roomId = Clamp(root.Value<string>("room_id"), MaxRelinkIdLength);
                    string action = Clamp(root.Value<string>("action"), MaxDisplayNameLength);
                    string payloadJson = Clamp(root.Value<string>("payload_json"), MaxRelinkRoomPayloadChars);
                    if (!string.IsNullOrEmpty(fromPeer) && IsSyntheticPeerUid(fromUid) && !string.IsNullOrEmpty(roomId) && !string.IsNullOrEmpty(action))
                        DispatchStateEvent(() => DlcRoomModule.OnP2PRelinkRoomAction(fromPeer, fromUid, roomId, action, payloadJson), asyncStateEvents);
                    break;
                }

                case "relink_room_state":
                {
                    string fromPeer = (root.Value<string>("from_peer") ?? string.Empty).Trim().ToLowerInvariant();
                    uint fromUid = root.Value<uint>("from_uid");
                    string roomId = Clamp(root.Value<string>("room_id"), MaxRelinkIdLength);
                    long seq = root.Value<long>("seq");
                    bool isDelta = root.Value<bool>("is_delta");
                    string payloadJson = Clamp(root.Value<string>("payload_json"), MaxRelinkRoomPayloadChars);
                    if (!string.IsNullOrEmpty(fromPeer) && !string.IsNullOrEmpty(roomId) && !string.IsNullOrEmpty(payloadJson))
                        DispatchStateEvent(() => DlcRoomModule.OnP2PRelinkRoomState(fromPeer, fromUid, roomId, seq, isDelta, payloadJson), asyncStateEvents);
                    break;
                }

                case "relink_fight_start":
                {
                    string fromPeer = (root.Value<string>("from_peer") ?? string.Empty).Trim().ToLowerInvariant();
                    uint fromUid = root.Value<uint>("from_uid");
                    string roomId = Clamp(root.Value<string>("room_id"), MaxRelinkIdLength);
                    string fightId = Clamp(root.Value<string>("fight_id"), MaxRelinkIdLength);
                    string payloadJson = Clamp(root.Value<string>("payload_json"), MaxRelinkRoomPayloadChars);
                    if (!string.IsNullOrEmpty(fromPeer) && !string.IsNullOrEmpty(fightId))
                        DispatchStateEvent(() => RelinkFightStartReceived?.Invoke(fromPeer, fromUid, roomId, fightId, payloadJson), asyncStateEvents);
                    break;
                }

                case "relink_room_peer_disconnected":
                {
                    string roomId = Clamp(root.Value<string>("room_id"), MaxRelinkIdLength);
                    string peerId = (root.Value<string>("peer_id") ?? string.Empty).Trim().ToLowerInvariant();
                    uint uid = root.Value<uint>("uid");
                    string reason = Clamp(root.Value<string>("reason"), MaxDisplayNameLength);
                    if (!string.IsNullOrEmpty(peerId) && !string.IsNullOrEmpty(roomId))
                    {
                        if (PendingRelinkRoomJoins.TryRemove((peerId, roomId), out var pendingJoin))
                            pendingJoin.TrySetResult((false, DlcRelinkModule.CodeMatchRoomNotFound, string.Empty));
                        DispatchStateEvent(() => DlcRoomModule.OnP2PRelinkRoomPeerDisconnected(roomId, peerId, uid, reason), asyncStateEvents);
                    }
                    break;
                }

                case "peer_disconnected":
                {
                    string peerId = (root.Value<string>("peer_id") ?? string.Empty).Trim().ToLowerInvariant();
                    uint uid = root.Value<uint>("uid");
                    string reason = Clamp(root.Value<string>("reason"), MaxDisplayNameLength);
                    if (!string.IsNullOrEmpty(peerId))
                    {
                        if (IsSyntheticPeerUid(uid) && PeersByUid.TryGetValue(uid, out P2PPeerRecord? existing))
                            PeersByUid[uid] = existing with { Online = false };
                        foreach (var kvp in RemoteRelinkRecruits)
                        {
                            if (string.Equals(kvp.Value.HostPeerId, peerId, StringComparison.OrdinalIgnoreCase))
                                RemoteRelinkRecruits.TryRemove(kvp.Key, out _);
                        }
                        foreach (var kvp in PendingRelinkRoomJoins)
                        {
                            if (string.Equals(kvp.Key.HostPeerId, peerId, StringComparison.OrdinalIgnoreCase)
                                && PendingRelinkRoomJoins.TryRemove(kvp.Key, out var pendingJoin))
                                pendingJoin.TrySetResult((false, DlcRelinkModule.CodeMatchRoomNotFound, string.Empty));
                        }
                        DispatchStateEvent(() =>
                        {
                            DlcRoomModule.OnP2PPeerDisconnected(peerId, uid, reason);
                            RelinkFightPeerDisconnected?.Invoke(peerId, null, 0, reason);
                        }, asyncStateEvents);
                    }
                    break;
                }

                case "relink_fight_frame":
                {
                    // Dispatch synchronously on the bridge reader thread so combat XRpc frames avoid state-queue latency.
                    string fightId = Clamp(root.Value<string>("fight_id"), MaxRelinkIdLength);
                    string fromPeer = (root.Value<string>("from_peer") ?? string.Empty).Trim().ToLowerInvariant();
                    byte fromCtrlId = root.Value<byte>("from_ctrl_id");
                    byte toCtrlId = root.Value<byte>("to_ctrl_id");
                    string packetName = Clamp(root.Value<string>("packet_name"), MaxRelinkIdLength);
                    string payloadB64 = root.Value<string>("payload_b64") ?? string.Empty;
                    if (string.IsNullOrEmpty(fightId) || string.IsNullOrEmpty(fromPeer) || string.IsNullOrEmpty(packetName))
                        break;
                    byte[] rawBytes;
                    try
                    {
                        rawBytes = payloadB64.Length == 0 ? Array.Empty<byte>() : Convert.FromBase64String(payloadB64);
                    }
                    catch (FormatException)
                    {
                        break;
                    }
                    if (rawBytes.Length > MaxRelinkFightFramePayloadBytes)
                        break;
                    try
                    {
                        RelinkFightFrameReceived?.Invoke(fromPeer, fightId, fromCtrlId, toCtrlId, packetName, rawBytes);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"RelinkFightFrameReceived handler threw for fight '{fightId}' packet '{packetName}': {ex.Message}");
                    }
                    break;
                }

                case "relink_fight_peer_left":
                {
                    string fightId = Clamp(root.Value<string>("fight_id"), MaxRelinkIdLength);
                    string peerId = (root.Value<string>("peer_id") ?? string.Empty).Trim().ToLowerInvariant();
                    byte ctrlId = root.Value<byte>("ctrl_id");
                    string reason = Clamp(root.Value<string>("reason"), MaxDisplayNameLength);
                    if (!string.IsNullOrEmpty(peerId) && !string.IsNullOrEmpty(fightId))
                        DispatchStateEvent(() => RelinkFightPeerDisconnected?.Invoke(peerId, fightId, ctrlId, reason), asyncStateEvents);
                    break;
                }

                case "error":
                    Log.Warn($"AscNet.P2P error: {root.Value<string>("message")}");
                    break;
            }
        }
        catch (Exception ex) when (MalformedInboundPayload(ex) || (!fromInbox && ex is ArgumentException or OverflowException))
        {
            Log.Warn($"Ignoring malformed P2P event payload: {ex.Message}");
        }
        return true;
    }

    private static void IngestScoreUpdate(string fromPeer, uint fromUid, bool historical, JObject? entry, long now)
    {
        if (entry is null || !IsSyntheticPeerUid(fromUid))
            return;
        if (!string.IsNullOrEmpty(_nodeId)
            && string.Equals(fromPeer, _nodeId, StringComparison.OrdinalIgnoreCase))
            return;
        string board = Clamp(entry.Value<string>("board"), 64);
        int bracket = entry.Value<int>("bracket");
        int subKey = entry.Value<int>("sub_key");
        long score = entry.Value<long>("score");
        long ts = entry.Value<long?>("timestamp") ?? now;
        List<int> charIds = (entry["character_ids"]?.ToObject<List<int>>() ?? []).Take(MaxScoreCharIds).ToList();
        bool validArenaRecords = TryParseArenaRecords(entry["arena_records"], out IReadOnlyList<P2PArenaAreaRecord> arenaRecords);
        bool validRelinkRanking = TryParseRelinkFinalRanking(entry["relink_final_ranking"], fromPeer, out P2PRelinkFinalRankingRecord? relinkFinalRanking);
        P2PPeerProfile? profile = SanitizeProfile(entry["profile"]?.ToObject<P2PPeerProfile>());
        if (!string.IsNullOrEmpty(fromPeer))
        {
            if (historical)
                CachePeerProfileIfAbsent(fromPeer, fromUid, profile, now, ts > 0 ? ts : 0);
            else
                CachePeerProfile(fromPeer, fromUid, true, profile, now);
        }
        if (validArenaRecords
            && validRelinkRanking
            && !string.IsNullOrEmpty(board)
            && IsValidLeaderboardScore(board, bracket, subKey, score, arenaRecords, charIds, relinkFinalRanking))
        {
            var key = (board, bracket, subKey, fromUid);
            if (!Scores.ContainsKey(key) && Scores.Count >= MaxCachedScores)
            {
                var oldest = Scores.OrderBy(kvp => kvp.Value.Timestamp).FirstOrDefault();
                if (oldest.Key != default)
                    Scores.TryRemove(oldest.Key, out _);
            }
            Scores.AddOrUpdate(
                key,
                _ => new P2PScoreRecord(board, bracket, subKey, fromPeer, fromUid, score, charIds, ts, profile, arenaRecords, relinkFinalRanking),
                (_, prev) =>
                {
                    int newFinish = relinkFinalRanking?.FinishTime is > 0 and int nft ? nft : int.MaxValue;
                    int prevFinish = prev.RelinkFinalRanking?.FinishTime is > 0 and int pft ? pft : int.MaxValue;
                    bool better = score > prev.Score
                        || (score == prev.Score && newFinish < prevFinish)
                        || (score == prev.Score && newFinish == prevFinish && ts < prev.Timestamp);
                    if (better)
                        return new P2PScoreRecord(
                            board, bracket, subKey, fromPeer, fromUid, score, charIds, ts,
                            HasMeaningfulProfile(profile) ? profile : prev.Profile,
                            arenaRecords.Count > 0 ? arenaRecords : prev.ArenaRecords,
                            relinkFinalRanking ?? prev.RelinkFinalRanking);
                    if (score == prev.Score && newFinish == prevFinish && ts == prev.Timestamp)
                        return new P2PScoreRecord(
                            board, bracket, subKey, fromPeer, fromUid, score,
                            charIds.Count > 0 ? charIds : prev.CharacterIds,
                            ts,
                            HasMeaningfulProfile(profile) ? profile : prev.Profile,
                            arenaRecords.Count > (prev.ArenaRecords?.Count ?? 0) ? arenaRecords : prev.ArenaRecords,
                            relinkFinalRanking ?? prev.RelinkFinalRanking);
                    return prev;
                });
        }
    }

    private static P2PPeerProfile? ExtractChatProfile(JObject msgObj)
    {
        P2PPeerProfile? profile = msgObj["profile"]?.ToObject<P2PPeerProfile>();
        int msgNameplate = msgObj.Value<int?>("nameplate_id") ?? 0;
        if (profile is not null && profile.NameplateId == 0 && msgNameplate > 0)
            profile.NameplateId = msgNameplate;
        return profile;
    }

    private static P2PPeerProfile? SanitizeProfile(P2PPeerProfile? profile)
    {
        if (profile is null)
            return null;
        return new P2PPeerProfile
        {
            Name = Clamp(StripSpoofedGmPrefix(StripTagsAndControls(profile.Name)), MaxDisplayNameLength),
            Level = profile.Level,
            HonorLevel = profile.HonorLevel,
            HeadPortraitId = profile.HeadPortraitId,
            HeadFrameId = profile.HeadFrameId,
            MedalId = profile.MedalId,
            NameplateId = Math.Max(0, profile.NameplateId),
            Sign = SanitizeUntrustedText(profile.Sign, MaxChatContentLength),
            Likes = profile.Likes,
            GuildName = SanitizeUntrustedText(profile.GuildName, MaxDisplayNameLength)
        };
    }

    private static bool HasMeaningfulProfile(P2PPeerProfile? profile) =>
        profile is not null && (!string.IsNullOrWhiteSpace(profile.Name) || profile.Level > 0);

    private static void CachePeerProfileIfAbsent(string peerId, uint uid, P2PPeerProfile? profile, long now, long updatedAt = 0)
    {
        P2PPeerProfile? sanitized = SanitizeProfile(profile);
        if (PeersByUid.TryGetValue(uid, out P2PPeerRecord? existing))
        {
            if (!string.Equals(existing.PeerId, peerId, StringComparison.Ordinal)
                || HasMeaningfulProfile(existing.Profile)
                || !HasMeaningfulProfile(sanitized))
                return;
            CachePeerProfile(peerId, uid, existing.Online, sanitized, now, updatedAt > 0 ? updatedAt : existing.UpdatedAt);
            return;
        }
        if (UidsByPeerId.ContainsKey(peerId))
            return;
        CachePeerProfile(peerId, uid, false, sanitized, now, updatedAt);
    }

    private static void CachePeerProfile(string peerId, uint uid, bool online, P2PPeerProfile? profile, long now, long updatedAt = 0)
    {
        if (string.IsNullOrEmpty(peerId) || !IsSyntheticPeerUid(uid))
            return;
        if (!PeersByUid.ContainsKey(uid) && PeersByUid.Count >= MaxCachedPeers)
            return;
        if (UidsByPeerId.TryGetValue(peerId, out uint oldUid) && oldUid != uid)
            PeersByUid.TryRemove(oldUid, out _);
        if (PeersByUid.TryGetValue(uid, out P2PPeerRecord? existing) && !string.Equals(existing.PeerId, peerId, StringComparison.Ordinal))
            UidsByPeerId.TryRemove(existing.PeerId, out _);
        if (!UidsByPeerId.ContainsKey(peerId) && UidsByPeerId.Count >= MaxCachedPeers)
            return;
        P2PPeerProfile? sanitized = SanitizeProfile(profile);
        UidsByPeerId[peerId] = uid;
        PeersByUid.AddOrUpdate(
            uid,
            _ => new P2PPeerRecord(peerId, uid, online, sanitized, updatedAt > 0 ? updatedAt : (online ? now : 0)),
            (_, prev) =>
            {
                P2PPeerProfile? merged = HasMeaningfulProfile(sanitized)
                    ? sanitized
                    : (HasMeaningfulProfile(prev.Profile) ? prev.Profile : (sanitized ?? prev.Profile));
                long ts = online
                    ? (updatedAt > 0 ? updatedAt : now)
                    : (updatedAt > 0 ? Math.Max(prev.UpdatedAt, updatedAt) : prev.UpdatedAt);
                return new P2PPeerRecord(peerId, uid, online, merged, ts);
            });
    }

    private static void RepublishActiveSessionScores()
    {
        if (!IsEnabled || !_connected || !Server.IsInstanceCreated)
            return;
        foreach (Session session in Server.Instance.Sessions.Values.ToArray())
        {
            if (session.State is not SessionState.Authenticated { Context.Player: { } player })
                continue;
            long playerId = player.PlayerData.Id;
            object opLock = Session.GetPlayerOperationLock(playerId);
            lock (opLock)
            {
                if (session.State is not SessionState.Authenticated)
                    continue;
                try
                {
                    ArenaModule.PublishCurrentScoreIfEligible(session);
                    BossModule.PublishCurrentScoresIfEligible(session);
                    DlcRelinkModule.PublishCurrentFinalRankingScoresIfEligible(session);
                }
                catch (Exception ex)
                {
                    Log.Debug($"Failed to republish P2P scores for player {playerId}: {ex.Message}");
                }
            }
        }
    }

    private static DlcRoomRecruitInfo? ParseIncomingRecruitInfo(string fromPeer, JObject? recruitObj)
    {
        if (recruitObj is null || string.IsNullOrWhiteSpace(fromPeer))
            return null;
        string roomId = Clamp(recruitObj.Value<string>("room_id")?.Trim(), 64);
        int world = recruitObj.Value<int?>("world") ?? 0;
        int maxNum = recruitObj.Value<int?>("max_num") ?? 0;
        if (string.IsNullOrEmpty(roomId)
            || roomId.StartsWith("p2p:", StringComparison.OrdinalIgnoreCase)
            || world <= 0
            || maxNum <= 0)
            return null;
        int clampedMax = Math.Clamp(maxNum, 1, 16);
        int clampedCur = Math.Clamp(recruitObj.Value<int?>("cur_num") ?? 1, 1, clampedMax);
        return new DlcRoomRecruitInfo
        {
            // Bind NodeId to the authenticated sender peer so remote chat cannot spoof another host.
            NodeId = fromPeer,
            RoomId = roomId,
            Title = Clamp(recruitObj.Value<string>("title"), MaxChatContentLength),
            World = world,
            Level = Math.Max(0, recruitObj.Value<int?>("level") ?? 0),
            CurNum = clampedCur,
            MaxNum = clampedMax,
            AbilityLimit = Math.Max(0, recruitObj.Value<int?>("ability_limit") ?? 0),
            Version = Math.Max(0, recruitObj.Value<int?>("version") ?? 0),
            SubMode = Math.Clamp(recruitObj.Value<int?>("sub_mode") ?? 0, 0, 1)
        };
    }

    private static NotifyChatMessage BuildIncomingNotify(
        ChatChannelType channelType,
        string fromPeer,
        uint fromUid,
        long targetId,
        JObject msg,
        long now)
    {
        ChatMsgType msgType = (ChatMsgType)(msg.Value<int?>("msg_type") ?? (int)ChatMsgType.Normal);
        DlcRoomRecruitInfo? recruitInfo = null;
        if (msgType == ChatMsgType.DlcRoomRecruit)
        {
            if (channelType is ChatChannelType.World or ChatChannelType.Guild)
                recruitInfo = ParseIncomingRecruitInfo(fromPeer, msg["dlc_room_recruit_info"] as JObject);
            if (recruitInfo is null)
                msgType = ChatMsgType.Normal;
        }

        string rawContent = msg.Value<string>("content") ?? recruitInfo?.Title ?? string.Empty;
        return new()
        {
            MessageId = 0,
            ChannelType = channelType,
            MsgType = msgType,
            SenderId = fromUid,
            TargetId = targetId,
            Icon = msg.Value<int?>("icon") ?? (int)DefaultHeadPortraitId,
            HeadFrameId = msg.Value<int?>("head_frame_id") ?? DefaultHeadFrameId,
            CreateTime = msg.Value<long?>("create_time") is > 0 and long ts ? ts : now,
            NickName = FormatPeerDisplayName(fromPeer, msg.Value<string>("nick_name") ?? "Commandant"),
            NameplateId = Math.Max(0, msg.Value<int?>("nameplate_id") ?? 0),
            Content = Clamp(rawContent, MaxChatContentLength),
            CurrMedalId = msg.Value<int?>("medal_id") ?? 0,
            GuildRankLevel = 9,
            GuildName = SanitizeUntrustedText(msg.Value<string>("guild_name"), MaxDisplayNameLength),
            ChatBoardId = msg.Value<int?>("chat_board_id") ?? 0,
            DlcRoomRecruitInfo = recruitInfo
        };
    }
}
