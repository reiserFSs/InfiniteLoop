using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers;
using AscNet.Logging;
using AscNet.Table.V2.share.headportrait;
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
    [JsonProperty("sign")] public string Sign { get; set; } = string.Empty;
    [JsonProperty("likes")] public int Likes { get; set; }
    [JsonProperty("guild_name")] public string GuildName { get; set; } = string.Empty;
}

public sealed record P2PPeerRecord(string PeerId, uint Uid, bool Online, P2PPeerProfile? Profile, long UpdatedAt);

public sealed record P2PScoreRecord(
    string Board,
    int Bracket,
    int SubKey,
    string PeerId,
    uint Uid,
    long Score,
    IReadOnlyList<int> CharacterIds,
    long Timestamp,
    P2PPeerProfile? Profile);

/// <summary>
/// Opt-in loopback NDJSON client connecting <see cref="AscNet.GameServer"/> to the standalone
/// <c>ascnet-p2p</c> (Rust iroh + iroh-gossip) sidecar. Completely inert when <c>P2P.Enabled</c> is false.
/// </summary>
internal static class P2PBridge
{
    private static readonly Logger Log = new(typeof(P2PBridge), LogLevel.INFO, LogLevel.DEBUG);
    private static readonly object StartGate = new();
    private static readonly SemaphoreSlim WriteLock = new(1, 1);

    private const int MaxCachedPeers = 4096;
    private const int MaxCachedScores = 4096;
    private const int MaxPendingApplies = 256;
    private const long PendingApplyTtlSeconds = 86_400;
    private const int MaxChatContentLength = 512;
    private const int MaxDisplayNameLength = 64;
    private const int MaxScoreCharIds = 16;

    private static readonly Lazy<uint> DefaultPortraitIdLazy = new(() =>
    {
        var rows = TableReaderV2.Parse<HeadPortraitTable>().Where(r => r.Type == 1).ToList();
        return (uint)(rows.FirstOrDefault(r => r.IsInit == 1)?.Id ?? rows.OrderBy(r => r.Id).FirstOrDefault()?.Id ?? 0);
    });

    internal static uint DefaultHeadPortraitId => DefaultPortraitIdLazy.Value;
    internal static int DefaultHeadFrameId => 0;

    private static readonly ConcurrentDictionary<uint, P2PPeerRecord> PeersByUid = new();
    private static readonly ConcurrentDictionary<string, uint> UidsByPeerId = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<int, byte> DesiredChannels = new();
    private static readonly ConcurrentDictionary<(int ThemeId, int ChannelId), byte> DesiredDorms = new();
    private static readonly ConcurrentDictionary<(string Board, int Bracket, int SubKey, uint Uid), P2PScoreRecord> Scores = new();
    private static readonly ConcurrentDictionary<(long LocalPlayerId, uint RemoteUid), long> OutboundFriendApplies = new();
    private static readonly ConcurrentDictionary<(long LocalPlayerId, uint RemoteUid), long> OutboundMentorApplies = new();

    private static CancellationTokenSource? _cts;
    private static volatile StreamWriter? _writer;
    private static volatile bool _connected;
    private static volatile string? _nodeId;
    private static volatile P2PPeerProfile? _lastLocalProfile;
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
            _ = Task.Run(() => RunLoopAsync(host, port, ct), ct);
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
        DesiredDorms.Clear();
        Scores.Clear();
        OutboundFriendApplies.Clear();
        OutboundMentorApplies.Clear();
        _nodeId = null;
        _lastLocalProfile = null;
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
    }

    private static bool ConsumeOutboundApply(
        ConcurrentDictionary<(long LocalPlayerId, uint RemoteUid), long> map,
        long localPlayerId,
        uint remoteUid)
    {
        if (!map.TryRemove((localPlayerId, remoteUid), out long createdAt))
            return false;
        return DateTimeOffset.UtcNow.ToUnixTimeSeconds() - createdAt <= PendingApplyTtlSeconds;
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

    internal static bool AddPeer(string peerId)
    {
        if (!IsEnabled || !_connected || string.IsNullOrWhiteSpace(peerId))
            return false;
        SendCommandFireAndForget(new { op = "add_peer", peer_id = peerId.Trim() });
        return true;
    }

    internal static bool RemovePeer(string peerId)
    {
        if (!IsEnabled || !_connected || string.IsNullOrWhiteSpace(peerId))
            return false;
        string trimmed = peerId.Trim();
        if (UidsByPeerId.TryRemove(trimmed, out uint uid))
            PeersByUid.TryRemove(uid, out _);
        SendCommandFireAndForget(new { op = "remove_peer", peer_id = trimmed });
        return true;
    }

    internal static IReadOnlyList<P2PPeerRecord> SnapshotPeers() =>
        PeersByUid.Values.OrderBy(p => p.Profile?.Name ?? p.PeerId, StringComparer.OrdinalIgnoreCase).ToList();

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

    internal static bool SendFriendAccept(uint targetUid) => SendFriendOp("send_friend_accept", targetUid);
    internal static bool SendFriendRefuse(uint targetUid) => SendFriendOp("send_friend_refuse", targetUid);
    internal static bool SendFriendDelete(uint targetUid) => SendFriendOp("send_friend_delete", targetUid);

    internal static void PublishScore(string board, int bracket, int subKey, long score, IReadOnlyList<int> characterIds, Session session)
    {
        if (!IsEnabled || !_connected || score <= 0)
            return;
        SendCommandFireAndForget(new
        {
            op = "publish_score",
            entry = new
            {
                board,
                bracket,
                sub_key = subKey,
                score,
                character_ids = characterIds,
                timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                profile = BuildLocalProfile(session)
            }
        });
    }

    internal static IReadOnlyList<P2PScoreRecord> GetLeaderboardScores(string board, int bracket, int subKey) =>
        Scores.Values
            .Where(s => string.Equals(s.Board, board, StringComparison.Ordinal)
                && s.Bracket == bracket
                && s.SubKey == subKey
                && s.Score > 0)
            .OrderByDescending(s => s.Score)
            .ThenBy(s => s.Timestamp)
            .ThenBy(s => s.Uid)
            .ToList();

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

    public static void JoinDorm(int themeId, int channelId)
    {
        if (!IsEnabled)
            return;
        DesiredDorms.TryAdd((themeId, channelId), 0);
        if (_connected)
            SendCommandFireAndForget(new { op = "join_dorm", theme_id = themeId, channel_id = channelId, bootstrap_peers = Array.Empty<string>() });
    }

    public static void LeaveDorm(int themeId, int channelId)
    {
        DesiredDorms.TryRemove((themeId, channelId), out _);
        if (!IsEnabled || !_connected)
            return;
        SendCommandFireAndForget(new { op = "leave_dorm", theme_id = themeId, channel_id = channelId });
    }

    public static void PublishDormSync(int themeId, int channelId, GuildDormPlayerData player)
    {
        if (!IsEnabled || !_connected)
            return;
        GuildDormRoomPosition pos = player.Position ?? new GuildDormRoomPosition();
        SendCommandFireAndForget(new
        {
            op = "publish_dorm_sync",
            state = new
            {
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

    public static void PublishDormAction(int themeId, int channelId, int actionId)
    {
        if (!IsEnabled || !_connected)
            return;
        SendCommandFireAndForget(new { op = "publish_dorm_action", theme_id = themeId, channel_id = channelId, action_id = actionId });
    }

    public static void PublishDormNote(int themeId, int channelId, int note)
    {
        if (!IsEnabled || !_connected)
            return;
        SendCommandFireAndForget(new { op = "publish_dorm_note", theme_id = themeId, channel_id = channelId, note });
    }

    public static void PublishDormExit(int themeId, int channelId)
    {
        if (!IsEnabled || !_connected)
            return;
        SendCommandFireAndForget(new { op = "publish_dorm_exit", theme_id = themeId, channel_id = channelId });
    }

    internal static bool TryGetPeerRecord(uint uid, out P2PPeerRecord record) =>
        PeersByUid.TryGetValue(uid, out record!);

    private static bool SendFriendOp(string op, uint targetUid)
    {
        if (!PeersByUid.TryGetValue(targetUid, out P2PPeerRecord? peer))
            return false;
        if (IsEnabled && _connected)
            SendCommandFireAndForget(new { op, peer_id = peer.PeerId });
        return true;
    }

    internal static List<GetPlayerInfoListResponse.GetPlayerInfoListResponsePlayerInfo> GetRemoteRecommendList(Player localPlayer, int limit)
    {
        if (limit <= 0 || PeersByUid.IsEmpty)
            return [];
        List<GetPlayerInfoListResponse.GetPlayerInfoListResponsePlayerInfo> results = [];
        foreach (P2PPeerRecord peer in PeersByUid.Values
            .OrderByDescending(p => p.Online)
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
        P2PPeerProfile prof = peer.Profile ?? new P2PPeerProfile { Name = $"Peer-{peer.PeerId[..Math.Min(8, peer.PeerId.Length)]}", Level = 1 };
        info = new GetPlayerInfoListResponse.GetPlayerInfoListResponsePlayerInfo
        {
            Id = peer.Uid,
            Name = prof.Name,
            Level = Math.Max(1, prof.Level),
            FriendExp = 0,
            Sign = prof.Sign,
            CurrHeadPortraitId = prof.HeadPortraitId > 0 ? prof.HeadPortraitId : DefaultHeadPortraitId,
            CurrHeadFrameId = (int)(prof.HeadFrameId > 0 ? prof.HeadFrameId : (uint)DefaultHeadFrameId),
            LastLoginTime = (uint)Math.Max(0, peer.UpdatedAt),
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
        nick_name = message.NickName ?? string.Empty,
        icon = message.Icon,
        head_frame_id = message.HeadFrameId,
        nameplate_id = message.NameplateId,
        chat_board_id = message.ChatBoardId,
        medal_id = message.CurrMedalId,
        guild_name = message.GuildName ?? string.Empty,
        create_time = message.CreateTime,
        profile = BuildLocalProfile(session)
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
                _connected = true;
                Log.Info($"Connected to AscNet.P2P sidecar at {host}:{port}");

                // Re-sync local profile and re-join desired channels & dorms on connect/reconnect.
                if (_lastLocalProfile is { } profile)
                    await SendCommandAsync(new { op = "hello", profile }, ct);
                foreach (int ch in DesiredChannels.Keys)
                    await SendCommandAsync(new { op = "join_channel", channel = ch, bootstrap_peers = Array.Empty<string>() }, ct);
                foreach (var (themeId, channelId) in DesiredDorms.Keys)
                    await SendCommandAsync(new { op = "join_dorm", theme_id = themeId, channel_id = channelId, bootstrap_peers = Array.Empty<string>() }, ct);
                await SendCommandAsync(new { op = "status" }, ct);

                while (!ct.IsCancellationRequested)
                {
                    string? line = await reader.ReadLineAsync(ct);
                    if (line is null)
                        break;
                    if (string.IsNullOrWhiteSpace(line))
                        continue;
                    HandleEventLine(line);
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

    private static void SendCommandFireAndForget(object payload)
    {
        _ = Task.Run(async () =>
        {
            try { await SendCommandAsync(payload, CancellationToken.None); }
            catch (Exception ex) { Log.Debug($"P2P command send failed: {ex.Message}"); }
        });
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
    internal static void HandleEventLine(string line)
    {
        JObject root;
        try { root = JObject.Parse(line); }
        catch (JsonException ex)
        {
            Log.Warn($"Ignoring malformed P2P event JSON: {ex.Message}");
            return;
        }

        try
        {
            string? ev = root.Value<string>("event");
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            switch (ev)
            {
                case "ready":
                    _nodeId = root.Value<string>("node_id");
                    _syntheticUid = root.Value<uint>("synthetic_uid");
                    Log.Info($"AscNet.P2P ready: node_id={_nodeId} synthetic_uid={_syntheticUid}");
                    break;

                case "world_chat":
                {
                    int channel = root.Value<int>("channel");
                    string fromPeer = root.Value<string>("from_peer") ?? string.Empty;
                    uint fromUid = root.Value<uint>("from_uid");
                    JObject? msgObj = root["msg"] as JObject;
                    if (msgObj is null || !IsSyntheticPeerUid(fromUid))
                        break;
                    CachePeerProfile(fromPeer, fromUid, true, msgObj["profile"]?.ToObject<P2PPeerProfile>(), now);
                    NotifyChatMessage chat = BuildIncomingNotify(ChatChannelType.World, fromUid, 0, msgObj, now);
                    ChatModule.DeliverP2PWorldChat(channel, chat);
                    break;
                }

                case "direct_chat":
                {
                    string fromPeer = root.Value<string>("from_peer") ?? string.Empty;
                    uint fromUid = root.Value<uint>("from_uid");
                    JObject? msgObj = root["msg"] as JObject;
                    if (msgObj is null || !IsSyntheticPeerUid(fromUid))
                        break;
                    CachePeerProfile(fromPeer, fromUid, true, msgObj["profile"]?.ToObject<P2PPeerProfile>(), now);
                    NotifyChatMessage chat = BuildIncomingNotify(ChatChannelType.Private, fromUid, 0, msgObj, now);
                    ChatModule.DeliverP2PDirectChat(chat);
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
                        SocialModule.OnP2PFriendApply(fromUid);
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
                        SocialModule.OnP2PFriendAccepted(fromUid);
                    }
                    break;
                }

                case "friend_refused":
                {
                    uint fromUid = root.Value<uint>("from_uid");
                    if (IsSyntheticPeerUid(fromUid))
                        SocialModule.OnP2PFriendRefused(fromUid);
                    break;
                }

                case "friend_deleted":
                {
                    uint fromUid = root.Value<uint>("from_uid");
                    if (IsSyntheticPeerUid(fromUid))
                        SocialModule.OnP2PFriendDeleted(fromUid);
                    break;
                }

                case "score_update":
                {
                    string fromPeer = root.Value<string>("from_peer") ?? string.Empty;
                    uint fromUid = root.Value<uint>("from_uid");
                    JObject? entry = root["entry"] as JObject;
                    if (entry is null || !IsSyntheticPeerUid(fromUid))
                        break;
                    string board = entry.Value<string>("board") ?? string.Empty;
                    int bracket = entry.Value<int>("bracket");
                    int subKey = entry.Value<int>("sub_key");
                    long score = entry.Value<long>("score");
                    long ts = entry.Value<long?>("timestamp") ?? now;
                    List<int> charIds = (entry["character_ids"]?.ToObject<List<int>>() ?? []).Take(MaxScoreCharIds).ToList();
                    P2PPeerProfile? profile = entry["profile"]?.ToObject<P2PPeerProfile>();
                    if (!string.IsNullOrEmpty(fromPeer))
                        CachePeerProfile(fromPeer, fromUid, true, profile, now);
                    if (!string.IsNullOrEmpty(board) && score > 0)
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
                            _ => new P2PScoreRecord(board, bracket, subKey, fromPeer, fromUid, score, charIds, ts, profile),
                            (_, prev) => score >= prev.Score
                                ? new P2PScoreRecord(board, bracket, subKey, fromPeer, fromUid, score, charIds, ts, profile ?? prev.Profile)
                                : prev);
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
                        MentorModule.OnP2PMentorApply(fromUid, isTeacherApplying);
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
                        MentorModule.OnP2PMentorAccepted(fromUid, isTeacherAccepting);
                    }
                    break;
                }

                case "mentor_refused":
                {
                    uint fromUid = root.Value<uint>("from_uid");
                    if (IsSyntheticPeerUid(fromUid))
                        MentorModule.OnP2PMentorRefused(fromUid);
                    break;
                }

                case "mentor_dismissed":
                {
                    uint fromUid = root.Value<uint>("from_uid");
                    if (IsSyntheticPeerUid(fromUid))
                        MentorModule.OnP2PMentorDismissed(fromUid);
                    break;
                }

                case "mentor_chat":
                {
                    string fromPeer = root.Value<string>("from_peer") ?? string.Empty;
                    uint fromUid = root.Value<uint>("from_uid");
                    JObject? msgObj = root["msg"] as JObject;
                    if (msgObj is null || !IsSyntheticPeerUid(fromUid))
                        break;
                    CachePeerProfile(fromPeer, fromUid, true, msgObj["profile"]?.ToObject<P2PPeerProfile>(), now);
                    NotifyChatMessage chat = BuildIncomingNotify(ChatChannelType.Mentor, fromUid, 0, msgObj, now);
                    MentorModule.OnP2PMentorChat(fromUid, chat);
                    break;
                }

                case "dorm_sync":
                {
                    uint fromUid = root.Value<uint>("from_uid");
                    JObject? stateObj = root["state"] as JObject;
                    if (stateObj is null || !IsSyntheticPeerUid(fromUid))
                        break;
                    GuildDormRoomWorld.OnP2PDormSync(
                        fromUid,
                        stateObj.Value<int>("theme_id"),
                        stateObj.Value<int>("channel_id"),
                        stateObj.Value<string>("player_name") ?? "Commandant",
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
                        fromUid,
                        root.Value<int>("theme_id"),
                        root.Value<int>("channel_id"));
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
                            P2PPeerProfile? profile = item["profile"]?.ToObject<P2PPeerProfile>();
                            if (!string.IsNullOrEmpty(peerId) && IsSyntheticPeerUid(uid))
                                CachePeerProfile(peerId, uid, online, profile, now);
                        }
                    }
                    break;
                }

                case "error":
                    Log.Warn($"AscNet.P2P error: {root.Value<string>("message")}");
                    break;
            }
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidCastException or ArgumentException or OverflowException)
        {
            Log.Warn($"Ignoring malformed P2P event payload: {ex.Message}");
        }
    }

    private static void CachePeerProfile(string peerId, uint uid, bool online, P2PPeerProfile? profile, long now)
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
        UidsByPeerId[peerId] = uid;
        PeersByUid.AddOrUpdate(
            uid,
            _ => new P2PPeerRecord(peerId, uid, online, profile, now),
            (_, prev) => new P2PPeerRecord(peerId, uid, online, profile ?? prev.Profile, now));
    }

    private static NotifyChatMessage BuildIncomingNotify(
        ChatChannelType channelType,
        uint fromUid,
        long targetId,
        JObject msg,
        long now) => new()
    {
        MessageId = 0,
        ChannelType = channelType,
        MsgType = (ChatMsgType)(msg.Value<int?>("msg_type") ?? (int)ChatMsgType.Normal),
        SenderId = fromUid,
        TargetId = targetId,
        Icon = msg.Value<int?>("icon") ?? (int)DefaultHeadPortraitId,
        HeadFrameId = msg.Value<int?>("head_frame_id") ?? DefaultHeadFrameId,
        CreateTime = msg.Value<long?>("create_time") is > 0 and long ts ? ts : now,
        NickName = Clamp(msg.Value<string>("nick_name") ?? "Commandant", MaxDisplayNameLength),
        NameplateId = msg.Value<int?>("nameplate_id") ?? 0,
        Content = Clamp(msg.Value<string>("content"), MaxChatContentLength),
        CurrMedalId = msg.Value<int?>("medal_id") ?? 0,
        GuildRankLevel = 9,
        GuildName = Clamp(msg.Value<string>("guild_name"), MaxDisplayNameLength),
        ChatBoardId = msg.Value<int?>("chat_board_id") ?? 0
    };
}
