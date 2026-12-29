using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using AscNet.Common;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.GameServer.Handlers;
using MessagePack;

namespace AscNet.GameServer;

public static class GuildDormRoomService
{
    private sealed record Handoff(Session Actor, long PlayerId, long GuildId, int RoomId, int ChannelId, long IssuedAt);
    private static readonly object Gate = new();
    private static readonly Dictionary<long, Handoff> Grants = new();
    private static readonly Dictionary<string, Handoff> Tokens = new(StringComparer.Ordinal);
    private static readonly Dictionary<long, GuildDormConnection> Players = new();
    private static readonly HashSet<GuildDormConnection> Sockets = new();
    internal const int HandshakeLimit = 16 * 1024;
    internal static readonly MessagePackSerializerOptions HandshakeOptions = Packet.InboundOptions
        .WithSecurity(MessagePackSecurity.UntrustedData.WithMaximumDecompressedSize(HandshakeLimit));
    private static TcpListener? listener;
    private static CancellationTokenSource? stopping;
    public static int Port { get { lock (Gate) return listener is null ? 0 : ((IPEndPoint)listener.LocalEndpoint).Port; } }
    public static GuildDormConnection[] Connections { get { lock (Gate) return Players.Values.ToArray(); } }

    public static void Start()
    {
        lock (Gate)
        {
            if (listener is not null) return;
            TcpListener server = new(IPAddress.Parse(Environment.GetEnvironmentVariable("ASCNET_GAME_BIND_ADDRESS") ?? "0.0.0.0"), 0);
            server.Start();
            listener = server;
            stopping = new();
            _ = AcceptAsync(server, stopping.Token);
        }
    }

    public static void Stop()
    {
        GuildDormConnection[] sockets;
        lock (Gate)
        {
            stopping?.Cancel();
            listener?.Stop();
            listener = null;
            stopping?.Dispose();
            stopping = null;
            Tokens.Clear();
            Grants.Clear();
            Players.Clear();
            sockets = Sockets.ToArray();
        }
        foreach (var socket in sockets) socket.Close();
        GuildDormRoomWorld.Stop();
    }

    private const int MaxUnauthenticatedPerIp = 4;
    internal const int PostEntryFrameLimit = 64 * 1024;

    private static async Task AcceptAsync(TcpListener server, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient client = await server.AcceptTcpClientAsync(stop);
                IPAddress? remoteIp = null;
                try { remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address; } catch { }
                if (remoteIp is not null && remoteIp.IsIPv4MappedToIPv6) remoteIp = remoteIp.MapToIPv4();

                GuildDormConnection connection;
                lock (Gate)
                {
                    if (stop.IsCancellationRequested) { client.Close(); return; }
                    if (Sockets.Count(socket => socket.PlayerId == 0) >= 64) { client.Close(); continue; }
                    if (remoteIp is not null && !IPAddress.IsLoopback(remoteIp)
                        && Sockets.Count(socket => socket.PlayerId == 0 && Equals(socket.RemoteIp, remoteIp)) >= MaxUnauthenticatedPerIp)
                    {
                        client.Close();
                        continue;
                    }
                    connection = new(client, remoteIp);
                    Sockets.Add(connection);
                }
                _ = connection.RunAsync();
            }
        }
        catch (Exception exception) when (stop.IsCancellationRequested || exception is ObjectDisposedException) { }
        catch (Exception exception)
        {
            Server.log.Error("Guild dorm listener failed.", exception);
            Stop();
        }
    }

    public static string IssueToken(Session actor, int roomId, int channelId)
    {
        lock (GuildModule.MembershipLock)
        {
        Guild guild = GuildModule.RequireMembership(actor);
        long uid = actor.player.PlayerData.Id;
        if (!Authenticated(actor, uid)) throw new ServerCodeException("Guild dorm main session is not active", 20173016);
        var room = GuildDormModule.Room(roomId);
        if (channelId < 0 || channelId > room.ChannelCount) throw new ServerCodeException("Invalid guild dorm channel", 20173003);
        lock (Gate)
        {
            if (listener is null) throw new ServerCodeException("Guild dorm TCP is not active", 20173009);
            foreach (string key in Tokens.Where(pair => pair.Value.PlayerId == uid || Expired(pair.Value)).Select(pair => pair.Key).ToArray()) Tokens.Remove(key);
            foreach (long playerId in Grants.Where(pair => Expired(pair.Value)).Select(pair => pair.Key).ToArray()) Grants.Remove(playerId);
            if (channelId == 0)
                channelId = Enumerable.Range(1, room.ChannelCount)
                    .OrderBy(id => Players.Values.Count(player => player.GuildId == guild.Id && player.RoomId == roomId && player.ChannelId == id && player.PlayerId != uid)).First();
            if (Players.Values.Count(player => player.GuildId == guild.Id && player.RoomId == roomId && player.ChannelId == channelId && player.PlayerId != uid) >= room.ChannelMemberCount)
                throw new ServerCodeException("Guild dorm channel is full", 20173012);
            string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            Tokens.Add(token, new(actor, uid, guild.Id, roomId, channelId, Stopwatch.GetTimestamp()));
            Grants[uid] = Tokens[token];
            return token;
        }
        }
    }

    internal static int TokenChannelId(string token)
    {
        lock (Gate)
            return Tokens.TryGetValue(token, out var handoff) && !Expired(handoff)
                ? handoff.ChannelId
                : throw new ServerCodeException("Invalid guild dorm token", 20173015);
    }

    private static bool Expired(Handoff handoff) => Stopwatch.GetElapsedTime(handoff.IssuedAt) >= TimeSpan.FromSeconds(60);
    private static bool Authenticated(Session actor, long uid) => actor.player?.PlayerData.Id == uid && actor.client.Connected
        && Server.Instance.Sessions.TryGetValue(actor.id, out Session? current) && ReferenceEquals(current, actor);

    public static List<GuildDormChannelData> GetChannels(long guildId, int roomId)
    {
        var room = GuildDormModule.Room(roomId);
        List<GuildDormChannelData> channels;
        lock (Gate)
            channels = Enumerable.Range(1, room.ChannelCount).Select(id => new GuildDormChannelData
            {
                ChannelId = id,
                MemberCount = Players.Values.Count(player => player.GuildId == guildId && player.RoomId == roomId && player.ChannelId == id)
            }).ToList();
        foreach (GuildDormChannelData channel in channels)
            channel.MemberCount += GuildDormRoomWorld.RemotePlayerCount(guildId, roomId, channel.ChannelId);
        return channels;
    }

    public static void Revoke(long uid) => ReconcileMembership(uid, null);

    public static void ReconcileMembership(long uid, long? guildId)
    {
        GuildDormConnection? connection = null;
        lock (Gate)
        {
            foreach (string key in Tokens.Where(pair => pair.Value.PlayerId == uid && pair.Value.GuildId != guildId).Select(pair => pair.Key).ToArray()) Tokens.Remove(key);
            if (Grants.TryGetValue(uid, out var grant) && grant.GuildId != guildId) Grants.Remove(uid);
            if (Players.TryGetValue(uid, out var current) && current.GuildId != guildId) Players.Remove(uid, out connection);
        }
        connection?.Close();
    }

    public static bool IsCurrent(GuildDormConnection connection)
    {
        lock (Gate) return !connection.IsClosed && Players.TryGetValue(connection.PlayerId, out var current) && ReferenceEquals(current, connection);
    }

    internal static void Enter(GuildDormConnection connection, Packet.Request packet)
    {
        var request = MessagePackSerializer.Deserialize<GuildDormEnterRoomRequest?>(packet.Content, HandshakeOptions)
            ?? throw new InvalidDataException("Decoded guild dorm enter request is null.");
        Handoff? handoff;
        lock (Gate)
        {
            if (request.Token is null || request.Token.Length != 64 || !Tokens.Remove(request.Token, out handoff))
                throw new ServerCodeException("Invalid guild dorm token", 20173015);
        }
        if (Expired(handoff) || request.PlayerId != handoff.PlayerId)
            throw new ServerCodeException("Invalid guild dorm token", 20173015);
        lock (GuildModule.MembershipLock)
        lock (Session.GetPlayerOperationLock(handoff.PlayerId))
        {
            if (!Authenticated(handoff.Actor, handoff.PlayerId)) throw new ServerCodeException("Invalid guild dorm main connection", 20173016);
            Guild guild = GuildModule.RequireMembership(handoff.Actor);
            if (guild.Id != handoff.GuildId) throw new ServerCodeException("Invalid guild dorm membership", 20173010);
            var room = GuildDormModule.Room(handoff.RoomId);
            GuildDormConnection? old;
            lock (Gate)
            {
                if (listener is null || connection.IsClosed) throw new ServerCodeException("Guild dorm TCP is not active", 20173009);
                if (Expired(handoff) || !Grants.TryGetValue(handoff.PlayerId, out var grant) || !ReferenceEquals(grant, handoff))
                    throw new ServerCodeException("Revoked guild dorm token", 20173015);
                Grants.Remove(handoff.PlayerId);
                if (Players.Values.Count(player => player.GuildId == handoff.GuildId && player.RoomId == handoff.RoomId && player.ChannelId == handoff.ChannelId && player.PlayerId != handoff.PlayerId) >= room.ChannelMemberCount)
                    throw new ServerCodeException("Guild dorm channel is full", 20173012);
                connection.Bind(handoff.Actor, handoff.PlayerId, handoff.GuildId, handoff.RoomId, handoff.ChannelId);
                Players.Remove(handoff.PlayerId, out old);
                Players.Add(handoff.PlayerId, connection);
            }
            if (old is not null) { old.Close(); GuildDormRoomWorld.Exit(old); }
            GuildDormRoomData snapshot = GuildDormRoomWorld.Enter(connection);
            if (!IsCurrent(connection)) return;
            connection.Respond(new GuildDormEnterRoomResponse { RoomData = snapshot }, packet.Id);
        }
    }

    internal static void Remove(GuildDormConnection connection)
    {
        lock (Gate)
        {
            Sockets.Remove(connection);
            if (Players.TryGetValue(connection.PlayerId, out var current) && ReferenceEquals(current, connection)) Players.Remove(connection.PlayerId);
        }
        if (connection.PlayerId != 0)
            lock (GuildModule.MembershipLock)
            lock (Session.GetPlayerOperationLock(connection.PlayerId)) GuildDormRoomWorld.Exit(connection);
    }

    /// <summary>
    /// The check for movement and other room messages, which arrive many times a second: no database read. Every
    /// membership change goes through <see cref="ReconcileMembership"/>, which drops the connection.
    /// </summary>
    internal static void RequireLive(GuildDormConnection connection)
    {
        if (!IsCurrent(connection) || !Authenticated(connection.Actor, connection.PlayerId))
            throw new ServerCodeException("Guild dorm connection is no longer valid", 20173010);
    }

    internal static void RequireCurrent(GuildDormConnection connection)
    {
        if (!IsCurrent(connection) || !Authenticated(connection.Actor, connection.PlayerId)
            || GuildModule.RequireMembership(connection.Actor).Id != connection.GuildId)
            throw new ServerCodeException("Guild dorm connection is no longer valid", 20173010);
    }
}

public sealed class GuildDormConnection
{
    private sealed record DormIdentity(Session Actor, long PlayerId, long GuildId, int RoomId, int ChannelId);

    private abstract record DormConnectionState
    {
        private DormConnectionState() { }
        public sealed record AwaitingEntry : DormConnectionState
        {
            public static readonly AwaitingEntry Instance = new();
        }
        public sealed record BoundBuffering(DormIdentity Identity, List<Packet> PendingPushes, int Bytes) : DormConnectionState;
        public sealed record Entered(DormIdentity Identity, Task? EntryWritten) : DormConnectionState;
        public sealed record Closed(DormIdentity? LastIdentity) : DormConnectionState;
    }

    private const int SendBufferBytes = 128 * 1024;
    private readonly TcpClient client;
    private readonly object outbound = new();
    private int sequence;
    private DormConnectionState state = DormConnectionState.AwaitingEntry.Instance;
    private readonly PacketWriter writer;

    private static DormIdentity? ExtractIdentity(DormConnectionState current) => current switch
    {
        DormConnectionState.BoundBuffering buffering => buffering.Identity,
        DormConnectionState.Entered entered => entered.Identity,
        DormConnectionState.Closed closed => closed.LastIdentity,
        _ => null
    };

    private DormIdentity? Identity => ExtractIdentity(Volatile.Read(ref state));
    public long PlayerId => Identity?.PlayerId ?? 0;
    public long GuildId => Identity?.GuildId ?? 0;
    public int RoomId => Identity?.RoomId ?? 0;
    public int ChannelId => Identity?.ChannelId ?? 0;
    public Session Actor => Identity?.Actor ?? null!;
    public bool IsClosed => Volatile.Read(ref state) is DormConnectionState.Closed;

    internal IPAddress? RemoteIp { get; }

    internal GuildDormConnection(TcpClient client, IPAddress? remoteIp = null)
    {
        this.client = client;
        RemoteIp = remoteIp;
        client.NoDelay = true;
        // Left to itself the kernel grows this to megabytes, so a peer that stopped reading stays in the room for
        // minutes before a write blocks and the writer's timeout can drop it.
        client.SendBufferSize = SendBufferBytes;
        writer = new PacketWriter(client, _ => Close(), encrypted: false);
    }

    internal void Bind(Session actor, long uid, long guildId, int roomId, int channelId)
    {
        lock (outbound)
        {
            if (state is not DormConnectionState.AwaitingEntry)
                throw new InvalidOperationException("Guild dorm connection is not awaiting entry.");
            Volatile.Write(ref state, new DormConnectionState.BoundBuffering(
                new DormIdentity(actor, uid, guildId, roomId, channelId),
                new List<Packet>(),
                0));
        }
    }

    public void Send(object payload)
    {
        bool shouldClose = false;
        lock (outbound)
        {
            Packet packet = new() { No = ++sequence, Type = Packet.ContentType.Push, Content = MessagePackSerializer.Serialize(new Packet.Push
            { Name = payload.GetType().Name, Content = MessagePackSerializer.Serialize(payload.GetType(), payload) }) };
            switch (state)
            {
                case DormConnectionState.Entered:
                    writer.Enqueue(packet);
                    break;
                case DormConnectionState.BoundBuffering buffering:
                    int nextBytes = checked(buffering.Bytes + packet.Content.Length);
                    if (nextBytes > PacketCodec.MaxFrameLength)
                    {
                        shouldClose = true;
                        break;
                    }
                    buffering.PendingPushes.Add(packet);
                    Volatile.Write(ref state, buffering with { Bytes = nextBytes });
                    break;
                case DormConnectionState.AwaitingEntry:
                case DormConnectionState.Closed:
                    break;
            }
        }
        if (shouldClose) Close();
    }

    public void Respond(object payload, int id)
    {
        lock (outbound)
        {
            string name = payload.GetType().Name;
            byte[] content = MessagePackSerializer.Serialize(payload.GetType(), payload);
            Task? entryTask = EnqueueResponse(name, content, id);
            if (payload is GuildDormEnterRoomResponse { Code: 0 } && state is DormConnectionState.BoundBuffering buffering)
            {
                Volatile.Write(ref state, new DormConnectionState.Entered(buffering.Identity, entryTask));
                foreach (Packet push in buffering.PendingPushes) writer.Enqueue(push);
            }
        }
    }

    private void Respond(string name, byte[] content, int id)
    {
        lock (outbound)
            _ = EnqueueResponse(name, content, id);
    }

    private Task? EnqueueResponse(string name, byte[] content, int id)
    {
        Packet packet = new() { No = 0, Type = Packet.ContentType.Response, Content = MessagePackSerializer.Serialize(new Packet.Response { Id = id, Name = name, Content = content }) };
        return name == nameof(GuildDormEnterRoomResponse)
            ? writer.Enqueue(packet, trackCompletion: true)
            : writer.Enqueue(packet);
    }

    public void Close()
    {
        bool closedNow = false;
        lock (outbound)
        {
            if (state is not DormConnectionState.Closed)
            {
                Volatile.Write(ref state, new DormConnectionState.Closed(ExtractIdentity(state)));
                closedNow = true;
            }
        }
        if (closedNow)
        {
            writer.Close();
            client.Close();
        }
    }

    internal async Task RunAsync()
    {
        string phase = "opening stream";
        try
        {
            NetworkStream stream = client.GetStream();
            while (!IsClosed)
            {
                bool awaitingEntry = Volatile.Read(ref state) is DormConnectionState.AwaitingEntry;
                double timeout = awaitingEntry ? 10000 : Math.Max(GuildDormModule.Config.HeartbeatTimeout * 2.0, GuildDormModule.Config.MaxDisconnectTime * 1000.0);
                using CancellationTokenSource idle = new(TimeSpan.FromMilliseconds(timeout));
                phase = awaitingEntry ? "reading entry frame" : "reading room frame";
                Packet? packet = await PacketCodec.ReadAsync(stream, idle.Token,
                    awaitingEntry ? GuildDormRoomService.HandshakeLimit : GuildDormRoomService.PostEntryFrameLimit,
                    awaitingEntry ? GuildDormRoomService.HandshakeOptions : Packet.InboundOptions, encrypted: false);
                if (packet is null)
                {
                    if (awaitingEntry) Server.log.Warn("Guild dorm peer disconnected before sending an entry frame.");
                    break;
                }
                if (awaitingEntry)
                {
                    phase = "decoding entry request";
                    if (packet.Type != Packet.ContentType.Request)
                        throw new InvalidDataException("Expected guild dorm entry request packet.");
                    Packet.Request request = MessagePackSerializer.Deserialize<Packet.Request>(packet.Content, GuildDormRoomService.HandshakeOptions)
                        ?? throw new InvalidDataException("Decoded guild dorm entry request is null.");
                    if (request.Name != nameof(GuildDormEnterRoomRequest))
                        throw new InvalidDataException("Expected guild dorm entry request name.");
                    phase = "validating entry";
                    try { GuildDormRoomService.Enter(this, request); }
                    catch (ServerCodeException exception)
                    {
                        Server.log.Warn($"Guild dorm entry rejected: code={exception.Code}.");
                        Respond(new GuildDormEnterRoomResponse { Code = exception.Code }, request.Id);
                        break;
                    }
                    if (Volatile.Read(ref state) is not DormConnectionState.Entered { EntryWritten: Task entryTask }) break;
                    phase = "writing entry response";
                    await entryTask;
                    phase = "joining room";
                    lock (GuildModule.MembershipLock)
                    lock (Session.GetPlayerOperationLock(PlayerId))
                        GuildDormRoomWorld.Joined(this);
                    continue;
                }
                phase = "processing room packet";
                if (packet.Type == Packet.ContentType.Request)
                {
                    Packet.Request request = MessagePackSerializer.Deserialize<Packet.Request>(packet.Content, Packet.InboundOptions)
                        ?? throw new InvalidDataException("Decoded guild dorm request is null.");
                    if (request.Name == nameof(GuildDormHeartbeatRequest))
                    {
                        GuildDormRoomService.RequireCurrent(this);
                        Respond(new GuildDormHeartbeatResponse(), request.Id);
                        continue;
                    }
                    if (request.Name == nameof(GuildDormKcpConfirmRequest))
                    {
                        GuildDormRoomService.RequireCurrent(this);
                        Respond(new GuildDormKcpConfirmResponse { Code = 20173017 }, request.Id);
                        continue;
                    }
                    if (request.Name == nameof(GuildDormExitRoomRequest))
                    {
                        Close();
                        break;
                    }
                    lock (GuildModule.MembershipLock)
                    lock (Session.GetPlayerOperationLock(PlayerId))
                    {
                        GuildDormRoomService.RequireCurrent(this);
                        try
                        {
                            switch (request.Name)
                            {
                                case nameof(GuildDormEnterRoomRequest): throw new ServerCodeException("Room already entered", 20173011);
                                case nameof(GuildDormChangeCharacterRequest):
                                case nameof(GuildDormFurnitureInteractRequest):
                                case nameof(GuildDormNpcInteractRequest):
                                case nameof(GuildDormPlayNoteRequest):
                                    Respond(GuildDormRoomWorld.Handle(this, request), request.Id); break;
                                default: throw new InvalidDataException("Unknown guild dorm request.");
                            }
                        }
                        catch (ServerCodeException exception)
                        {
                            Respond(request.Name[..^7] + "Response", MessagePackSerializer.Serialize(new Dictionary<string, int> { ["Code"] = exception.Code }), request.Id);
                        }
                    }
                }
                else if (packet.Type == Packet.ContentType.Push)
                {
                    Packet.Push message = MessagePackSerializer.Deserialize<Packet.Push>(packet.Content, Packet.InboundOptions)
                        ?? throw new InvalidDataException("Decoded guild dorm push is null.");
                    lock (Session.GetPlayerOperationLock(PlayerId))
                    {
                        GuildDormRoomService.RequireLive(this);
                        GuildDormRoomWorld.Message(this, message.Name ?? string.Empty, message.Content ?? []);
                    }
                }
                else throw new InvalidDataException("Invalid guild dorm packet type.");
            }
        }
        catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException or OperationCanceledException or MessagePackSerializationException or InvalidDataException or ServerCodeException)
        {
            if (!IsClosed) Server.log.Warn($"Guild dorm connection closed during {phase}: {exception.GetType().Name}.");
        }
        catch (Exception exception) { Server.log.Error("Guild dorm connection failed.", exception); }
        finally
        {
            try { await writer.CompleteAsync(); } catch { }
            Close();
            GuildDormRoomService.Remove(this);
        }
    }
}
