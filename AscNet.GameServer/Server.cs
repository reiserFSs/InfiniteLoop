using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Net;
using AscNet.Logging;
using AscNet.Common.Util;
using AscNet.Table.V2.share.task;

namespace AscNet.GameServer
{
    public class Server
    {
        private const int DefaultMaxConnections = 1000;
        private const int DefaultMaxConnectionsPerIp = 10;
        private const long RejectionLogIntervalMs = 5_000;

        public static Logger log;
        public readonly ConcurrentDictionary<string, Session> Sessions = new();
        private static readonly Lazy<Server> _instance = new(() => new Server(), LazyThreadSafetyMode.ExecutionAndPublication);
        private readonly TcpListener listener;
        private readonly object connectionGate = new();
        private readonly Dictionary<IPAddress, int> connectionsByIp = new();
        private int activeConnections;
        private long lastRejectionLogTickMs;
        private long suppressedRejections;
        private volatile bool isListening;
        private volatile bool isStopping;
        private int loginTablesWarmupStarted;
        private CancellationTokenSource? warmupCts;

        public static Server Instance => _instance.Value;
        internal static bool IsInstanceCreated => _instance.IsValueCreated;

        public bool IsListening => isListening;

        static Server()
        {
            // TODO: add loglevel based on appsettings
            LogLevel logLevel = LogLevel.DEBUG;
            LogLevel fileLogLevel = LogLevel.DEBUG;
            log = new(typeof(Server), logLevel, fileLogLevel);
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                if (_instance.IsValueCreated)
                    _instance.Value.Stop();
            };
        }

        public Server()
        {
            string bindAddress = Environment.GetEnvironmentVariable("ASCNET_GAME_BIND_ADDRESS") ?? "0.0.0.0";
            listener = new(IPAddress.Parse(bindAddress), Common.Common.config.GameServer.Port);
        }

        private static IPAddress? NormalizeAddress(IPAddress? address) =>
            address is null ? null : (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);

        private static int GetPositiveIntEnv(string name, int defaultValue)
        {
            string? raw = Environment.GetEnvironmentVariable(name);
            return int.TryParse(raw, out int parsed) && parsed > 0 ? parsed : defaultValue;
        }

        private static bool IsTruthyEnv(string name)
        {
            string? value = Environment.GetEnvironmentVariable(name);
            return string.Equals(value, "1", StringComparison.Ordinal)
                || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase);
        }

        internal bool TryAcquireConnectionSlot(IPAddress? remoteAddress, out string? rejectReason)
        {
            int maxConnections = GetPositiveIntEnv("ASCNET_MAX_CONNECTIONS", DefaultMaxConnections);
            int maxConnectionsPerIp = GetPositiveIntEnv("ASCNET_MAX_CONNECTIONS_PER_IP", DefaultMaxConnectionsPerIp);
            bool limitLoopback = IsTruthyEnv("ASCNET_LIMIT_LOOPBACK_CONNECTIONS");
            IPAddress? normalized = NormalizeAddress(remoteAddress);

            lock (connectionGate)
            {
                if (activeConnections >= maxConnections)
                {
                    rejectReason = $"global cap {maxConnections} reached";
                    return false;
                }

                if (normalized is not null && (!IPAddress.IsLoopback(normalized) || limitLoopback))
                {
                    if (connectionsByIp.TryGetValue(normalized, out int ipCount) && ipCount >= maxConnectionsPerIp)
                    {
                        rejectReason = $"per-IP cap {maxConnectionsPerIp} reached for {normalized}";
                        return false;
                    }
                }

                activeConnections++;
                if (normalized is not null)
                    connectionsByIp[normalized] = connectionsByIp.GetValueOrDefault(normalized) + 1;

                rejectReason = null;
                return true;
            }
        }

        internal void ReleaseConnectionSlot(IPAddress? remoteAddress)
        {
            IPAddress? normalized = NormalizeAddress(remoteAddress);
            lock (connectionGate)
            {
                if (activeConnections > 0)
                    activeConnections--;

                if (normalized is not null && connectionsByIp.TryGetValue(normalized, out int count))
                {
                    if (count <= 1)
                        connectionsByIp.Remove(normalized);
                    else
                        connectionsByIp[normalized] = count - 1;
                }
            }
        }

        private void LogThrottledRejection(string peerId, string reason)
        {
            long now = Environment.TickCount64;
            long suppressedToLog;
            lock (connectionGate)
            {
                if (lastRejectionLogTickMs != 0 && now - lastRejectionLogTickMs < RejectionLogIntervalMs)
                {
                    suppressedRejections++;
                    return;
                }

                suppressedToLog = suppressedRejections;
                suppressedRejections = 0;
                lastRejectionLogTickMs = now;
            }

            if (suppressedToLog > 0)
                log.Warn($"Rejected TCP connection from {peerId}: {reason} (+{suppressedToLog} suppressed in last {RejectionLogIntervalMs / 1000}s)");
            else
                log.Warn($"Rejected TCP connection from {peerId}: {reason}");
        }

        public void Start()
        {
            isStopping = false;
            while (!isStopping)
            {
                try
                {
                    Parallel.Invoke(
                        () => TableReaderV2.Parse<CurrentTaskTable>(),
                        () => TableReaderV2.Parse<StoryTaskTable>(),
                        () => TableReaderV2.Parse<StoryTaskConditionTable>(),
                        () => TableReaderV2.Parse<CurrentConditionTable>(),
                        () => TableReaderV2.Parse<ConditionTable>(),
                        () => TableReaderV2.Parse<TaskTable>());
                    listener.Start();
                    GuildDormRoomService.Start();
                    P2P.P2PBridge.StartIfEnabled();
                    Handlers.DlcFight.DlcFightManager.EnsureInitialized();
                    isListening = true;
                    log.Info($"{nameof(GameServer)} started and listening on port {Common.Common.config.GameServer.Port}");
                    if (Interlocked.Exchange(ref loginTablesWarmupStarted, 1) == 0)
                    {
                        CancellationTokenSource cts = new();
                        warmupCts = cts;
                        CancellationToken token = cts.Token;
                        new Thread(() => Handlers.AccountModule.WarmLoginTables(token))
                        {
                            IsBackground = true,
                            Priority = ThreadPriority.BelowNormal,
                            Name = "LoginTableWarmup"
                        }.Start();
                    }

                    while (!isStopping)
                    {
                        TcpClient tcpClient = listener.AcceptTcpClient();
                        IPEndPoint? remoteEndPoint;
                        try
                        {
                            remoteEndPoint = tcpClient.Client.RemoteEndPoint as IPEndPoint;
                        }
                        catch (SocketException)
                        {
                            tcpClient.Close();
                            continue;
                        }
                        catch (ObjectDisposedException)
                        {
                            tcpClient.Close();
                            continue;
                        }

                        string id = remoteEndPoint?.ToString() ?? Guid.NewGuid().ToString("N");
                        IPAddress? remoteAddress = remoteEndPoint?.Address;

                        if (!TryAcquireConnectionSlot(remoteAddress, out string? rejectReason))
                        {
                            LogThrottledRejection(id, rejectReason ?? "connection limit reached");
                            tcpClient.Close();
                            continue;
                        }

                        if (isStopping)
                        {
                            ReleaseConnectionSlot(remoteAddress);
                            tcpClient.Close();
                            break;
                        }

                        log.Warn($"{id} connected");
                        Session? session = null;
                        try
                        {
                            session = new Session(id, tcpClient, remoteAddress);
                            session.MarkConnectionSlotAcquired();
                            // Added first, then checked: the database tool closes the game before it counts sessions, so either it
                            // sees this session and refuses its write, or this check sees the write and the session is removed.
                            bool admitted = !isStopping && Sessions.TryAdd(id, session);
                            if (admitted && global::AscNet.Common.Database.Transfer.DbMaintenance.BlocksGame)
                            {
                                Sessions.TryRemove(KeyValuePair.Create(id, session));
                                admitted = false;
                            }
                            if (admitted)
                            {
                                session.Start();
                            }
                            else
                            {
                                session.ReleaseConnectionSlotIfHeld();
                                tcpClient.Close();
                            }
                        }
                        catch (Exception sessionEx)
                        {
                            log.Warn($"Failed to initialize session {id}: {sessionEx.GetType().Name}");
                            if (session is not null)
                            {
                                Sessions.TryRemove(KeyValuePair.Create(id, session));
                                session.ReleaseConnectionSlotIfHeld();
                            }
                            else
                            {
                                ReleaseConnectionSlot(remoteAddress);
                            }
                            try { tcpClient.Close(); } catch { }
                        }
                    }
                }
                catch (Exception ex)
                {
                    isListening = false;
                    try { GuildDormRoomService.Stop(); } catch { }
                    try { listener.Stop(); } catch { }
                    if (isStopping) break;
                    log.Error("TCP listener error: " + ex.Message);
                    log.Info("Waiting 3 seconds before restarting...");
                    Thread.Sleep(3000);
                }
            }
        }

        public void Stop()
        {
            isStopping = true;
            isListening = false;
            try { Interlocked.Exchange(ref warmupCts, null)?.Cancel(); } catch (ObjectDisposedException) { }
            P2P.P2PBridge.Stop();
            GuildDormRoomService.Stop();
            try
            {
                listener.Stop();
            }
            catch (SocketException)
            {
            }
            catch (ObjectDisposedException)
            {
            }

            Session[] activeSessions = Sessions.Values.ToArray();
            if (activeSessions.Length == 0)
                return;

            List<Task> drainTasks = new(activeSessions.Length);
            foreach (Session session in activeSessions)
            {
                try
                {
                    if (session.player is not null)
                        session.SendPush(new Handlers.ShutdownNotify());
                }
                catch (Exception ex)
                {
                    log.Warn($"Failed to enqueue ShutdownNotify for {session.id}: {ex.GetType().Name}");
                }

                try
                {
                    session.DisconnectProtocol();
                    drainTasks.Add(session.CompleteOutboundAsync());
                }
                catch (Exception ex)
                {
                    log.Warn($"Failed to disconnect session {session.id} during shutdown: {ex.GetType().Name}");
                    session.ForceCloseTransport();
                }
            }

            if (drainTasks.Count > 0)
            {
                try
                {
                    if (!Task.WhenAll(drainTasks).Wait(TimeSpan.FromSeconds(5)))
                    {
                        foreach (Session session in activeSessions)
                            session.ForceCloseTransport();
                    }
                }
                catch
                {
                    foreach (Session session in activeSessions)
                        session.ForceCloseTransport();
                }
            }
        }

        public Session? SessionFromUID(long uid)
        {
            foreach (KeyValuePair<string, Session> pair in Sessions)
            {
                Session session = pair.Value;
                if (session.player?.PlayerData.Id == uid)
                    return session;
            }
            return null;
        }
    }
}