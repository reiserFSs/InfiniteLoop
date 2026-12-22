using System.Runtime.InteropServices;
using MongoDB.Bson;
using System.Net;
using System.Net.Sockets;
using MongoDB.Driver;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Events;
using AscNet.GameServer;
using AscNet.GameServer.Commands;
using AscNet.Common.Database;
using AscNet.Logging;

namespace AscNet
{
    internal class Program
    {
        private static int shutdownStarted;
        private static readonly ManualResetEventSlim shutdownCompleted = new(false);
        private static PosixSignalRegistration? sigTermRegistration;
        private static TcpListener? accountMaintenanceGuard;

        static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--android-check-account-deletions")
                return CheckAndroidAccountDeletions();
            if (args.Length > 0 && args[0] == "--android-create-account")
                return CreateAndroidAccount(args);

            if (args.Length > 0 && args[0] == "--shutdown-local-mongo")
                return ShutdownLocalMongo(args);
            if (DbCommandLine.Handles(args))
                return DbCommandLine.Run(args, UseResourceWorkingDirectory);

            if (Environment.GetEnvironmentVariable("ASCNET_ANDROID_LOCAL_MODE") == "1")
            {
                accountMaintenanceGuard = new TcpListener(IPAddress.Loopback, 18085);
                try
                {
                    accountMaintenanceGuard.ExclusiveAddressUse = true;
                    accountMaintenanceGuard.Start();
                }
                catch (SocketException ex)
                {
                    Console.Error.WriteLine($"Cannot reserve Android account maintenance port: {ex.Message}");
                    return 1;
                }
            }

            UseResourceWorkingDirectory();

            // TODO: Add LogLevel parsing from appsettings file
            LoggerFactory.InitializeLogger(new Logger(typeof(Program), LogLevel.DEBUG, LogLevel.DEBUG));
            LoggerFactory.Info("Starting...", memberName: "");

            EnsureIndexesReady();
            PacketFactory.LoadPacketHandlers();
            CommandFactory.LoadCommands();

            SDKServer.SDKServer.Main(args);
            new Thread(Server.Instance.Start) { IsBackground = true }.Start();
            SDKServer.Controllers.DbToolController.Announce(args);

            RegisterShutdownHandlers();

            if (Environment.GetEnvironmentVariable("ASCNET_MANAGED_STDIN") == "1")
                new Thread(() =>
                {
                    try
                    {
                        while (true)
                        {
                            string? line;
                            try
                            {
                                line = Console.In.ReadLine();
                            }
                            catch (IOException)
                            {
                                return;
                            }
                            if (line == null)
                                return;
                            if (line.Trim().Equals("shutdown", StringComparison.OrdinalIgnoreCase))
                                InitiateShutdown(exitProcess: true);
                        }
                    }
                    catch (IOException)
                    {
                        return;
                    }
                }) { IsBackground = true }.Start();

            return 0;
        }

        private static int CheckAndroidAccountDeletions()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASCNET_ANDROID_MONGO_PASSWORD_FILE")))
                return 2;
            try
            {
                UseResourceWorkingDirectory();
                return Account.collection.Find(account => account.DeletionPending).Limit(1).Any() ? 10 : 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"Pending account deletion lookup failed ({error.GetType().Name}).");
                return 1;
            }
        }

        private static int CreateAndroidAccount(string[] args)
        {
            if (args.Length != 2 || string.IsNullOrWhiteSpace(args[1]) || args[1].Any(char.IsControl)
                || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASCNET_ANDROID_MONGO_PASSWORD_FILE")))
                return 2;
            try
            {
                UseResourceWorkingDirectory();
                string random = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
                Account.Create(args[1].Trim(), random);
                return 0;
            }
            catch (ArgumentException)
            {
                return 3;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"Android account creation failed ({error.GetType().Name}).");
                return 1;
            }
        }

        private static void RegisterShutdownHandlers()
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) => InitiateShutdown(exitProcess: false);
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                InitiateShutdown(exitProcess: true);
            };
            try
            {
                sigTermRegistration = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
                {
                    context.Cancel = true;
                    InitiateShutdown(exitProcess: true);
                });
            }
            catch (PlatformNotSupportedException)
            {
            }
        }

        private static void InitiateShutdown(bool exitProcess)
        {
            if (Interlocked.Exchange(ref shutdownStarted, 1) == 0)
            {
                try
                {
                    LoggerFactory.Info("Shutting down...", memberName: "");
                    Server.Instance.Stop();
                    SDKServer.SDKServer.Stop();
                    try { Common.Database.Transfer.DbToolAccess.Stop(Common.Common.db); } catch { }
                    try { accountMaintenanceGuard?.Stop(); } catch { }
                    try { sigTermRegistration?.Dispose(); } catch { }
                }
                finally
                {
                    shutdownCompleted.Set();
                }
            }
            else
            {
                // Wait for the primary shutdown thread to finish flushing DB saves before exiting.
                shutdownCompleted.Wait(TimeSpan.FromSeconds(10));
            }

            if (exitProcess)
                Environment.Exit(0);
        }

        static void EnsureIndexesReady()
        {
            const int attempts = 5;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    Player.EnsureIndexes();
                    return;
                }
                catch (Exception ex) when (attempt < attempts && IsTransientMongo(ex))
                {
                    LoggerFactory.Warn($"MongoDB is not ready for index setup (attempt {attempt} of {attempts}): {ex.Message}");
                    Thread.Sleep(TimeSpan.FromMilliseconds(400 * attempt));
                }
            }
        }

        static bool IsTransientMongo(Exception ex)
        {
            for (Exception? current = ex; current != null; current = current.InnerException)
                if (current is MongoConnectionException or TimeoutException or IOException or System.Net.Sockets.SocketException)
                    return true;
            return false;
        }

        static int ShutdownLocalMongo(string[] args)
        {
            if (args.Length != 2 ||
                args[1].Length == 0 ||
                args[1].Any(c => c < '0' || c > '9') ||
                !int.TryParse(args[1], out int port) ||
                port is < 1 or > 65535)
            {
                Console.Error.WriteLine("Usage: AscNet --shutdown-local-mongo <port (1-65535)>");
                return 2;
            }
            bool shutdownSent = false;

            try
            {
                var timeout = TimeSpan.FromSeconds(2);
                var client = new MongoClient(new MongoClientSettings
                {
                    Server = new MongoServerAddress("127.0.0.1", port),
                    DirectConnection = true,
                    ConnectTimeout = timeout,
                    ServerSelectionTimeout = timeout,
                    SocketTimeout = timeout,
                    ClusterConfigurator = cb => cb.Subscribe<CommandStartedEvent>(
                        e => shutdownSent |= e.CommandName == "shutdown"),
                });
                client.GetDatabase("admin").RunCommand<BsonDocument>(
                    new BsonDocument("shutdown", 1));
                return 0;
            }
            catch (MongoConnectionException) when (shutdownSent)
            {
                // mongod normally closes the connection before replying to shutdown.
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Failed to shut down local MongoDB: {ex.Message}");
                return 1;
            }
        }

        static void UseResourceWorkingDirectory()
        {
            if (!File.Exists("Configs/version_config.json") && Directory.Exists("Resources/Configs"))
                Directory.SetCurrentDirectory("Resources");
        }
    }
}
