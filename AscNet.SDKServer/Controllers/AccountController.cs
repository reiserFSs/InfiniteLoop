using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using AscNet.Common.Database;
using AscNet.Common.Util;
using AscNet.SDKServer.Models;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;

namespace AscNet.SDKServer.Controllers
{
    public class AccountController : IRegisterable
    {
        private const string GateFallbackUsernameEnv = "ASCNET_GATE_FALLBACK_USERNAME";
        // Set by the Android launcher's setup.sh for on-device runs: the Android gate then signs in as the account the
        // launcher chose. A hosted server never sets it, so nothing there depends on which account was used last.
        private const string AndroidLocalModeEnv = "ASCNET_ANDROID_LOCAL_MODE";
        private const string AuthRateLimitPerMinEnv = "ASCNET_AUTH_RATE_LIMIT_PER_MIN";
        private const string RateLimitLoopbackEnv = "ASCNET_RATE_LIMIT_LOOPBACK";
        private const int DefaultAuthRateLimitPerMin = 20;
        private static readonly AuthRateLimiter RateLimiter = new();
        private static readonly AuthRateLimiter AndroidSdkRateLimiter = new();

        public static void Register(WebApplication app)
        {
            app.MapPost("/api/AscNet/register", async (HttpContext ctx) =>
            {
                if (!TryCheckAuthRateLimit(ctx, out string? rateLimitedBody))
                    return rateLimitedBody!;

                return await ReadAuthCredentials(ctx) switch
                {
                    AuthParseResult<AuthCredentials>.PayloadTooLarge => RejectAuthRequest(ctx, StatusCodes.Status413PayloadTooLarge),
                    AuthParseResult<AuthCredentials>.BadRequest => RejectAuthRequest(ctx, StatusCodes.Status400BadRequest),
                    AuthParseResult<AuthCredentials>.Ok(var credentials) => RegisterAccount(credentials),
                    _ => throw new UnreachableException()
                };
            });

            app.MapPost("/api/AscNet/login", async (HttpContext ctx) =>
            {
                if (!TryCheckAuthRateLimit(ctx, out string? rateLimitedBody))
                    return rateLimitedBody!;

                return await ReadAuthCredentials(ctx) switch
                {
                    AuthParseResult<AuthCredentials>.PayloadTooLarge => RejectAuthRequest(ctx, StatusCodes.Status413PayloadTooLarge),
                    AuthParseResult<AuthCredentials>.BadRequest => RejectAuthRequest(ctx, StatusCodes.Status400BadRequest),
                    AuthParseResult<AuthCredentials>.Ok(var credentials) => LoginAccount(credentials),
                    _ => throw new UnreachableException()
                };
            });

            app.MapPost("/api/AscNet/verify", async (HttpContext ctx) =>
            {
                if (!TryCheckAuthRateLimit(ctx, out string? rateLimitedBody))
                    return rateLimitedBody!;

                return await ReadAuthToken(ctx) switch
                {
                    AuthParseResult<AuthToken>.PayloadTooLarge => RejectAuthRequest(ctx, StatusCodes.Status413PayloadTooLarge),
                    AuthParseResult<AuthToken>.BadRequest => RejectAuthRequest(ctx, StatusCodes.Status400BadRequest),
                    AuthParseResult<AuthToken>.Ok(var token) => VerifyAccountToken(token),
                    _ => throw new UnreachableException()
                };
            });

            string HandleGateLogin(HttpContext ctx, [FromQuery] int loginType, [FromQuery] int userId, [FromQuery] string token, [FromQuery] string? clientIp, [FromQuery] string? region)
            {
                if (!TryCheckAuthRateLimit(ctx, out string? rateLimitedBody))
                    return rateLimitedBody!;

                try
                {
                    bool androidGate = ClientRegions.IsAndroidGatePath(ctx.Request.Path.Value);
                    bool cnGate = ClientRegions.FromGatePath(ctx.Request.Path.Value) == "cn"
                        || string.Equals(region, "cn", StringComparison.OrdinalIgnoreCase);
                    Account? account;
                    if (androidGate && !cnGate && AndroidLocalMode && Account.AndroidSelectedAccount() is { } picked)
                    {
                        account = picked;
                    }
                    else
                    {
                        account = Account.FromToken(token);
                        if (account is null && androidGate && cnGate && AndroidLocalMode
                            && ctx.Connection.RemoteIpAddress is { } remote && IPAddress.IsLoopback(remote)
                            && Account.AndroidSelectedAccount() is { } selected && userId == selected.Uid
                            && TryAndroidSdkLogin(ctx) && KuroSdkController.IsAndroidSdkAccessTokenValid(selected, token, "cn"))
                            account = selected;
                    }

                    if (account is null && !cnGate)
                        account = GateFallbackAccount(userId, androidGate);

                    if (account is null)
                        return InvalidLoginToken();

                    Player player = Player.FromPlayerId(account.Uid);
                    ClientRegions.Remember(player.Token, ClientRegions.FromGatePath(ctx.Request.Path.Value), androidGate);

                    LoginGate gate = new()
                    {
                        Code = 0,
                        Ip = GameServerTcpHost(androidGate, AndroidLocalMode, Common.Common.config.GameServer.Host),
                        Port = Common.Common.config.GameServer.Port,
                        Token = player.Token
                    };

                    return JsonConvert.SerializeObject(gate);
                }
                catch (Exception ex)
                {
                    SDKServer.log.Error($"Gate login lookup failed: {ex.GetType().Name}");
                    return InvalidLoginToken();
                }
            }
            app.MapGet("/api/Login/Login", HandleGateLogin);
            // One gate per regional package (CN has always had its own): the path tells the game server which region's tables
            // the client has (ClientRegions).
            foreach (string gateRegion in ClientRegions.GateRegions)
                app.MapGet($"/api/Login/Login-{gateRegion}", HandleGateLogin);
            foreach (string gateRegion in ClientRegions.AndroidGateRegions)
                app.MapGet($"/api/Login/Login-{gateRegion}-android", HandleGateLogin);
        }

        private static bool AndroidLocalMode => Environment.GetEnvironmentVariable(AndroidLocalModeEnv) == "1";

        // Engineering limit, not a retail protocol constant: the runner sends only username/password,
        // and AuthRequest adds only a token (generated as a 64-character hex string). 16 KiB leaves ample
        // room for escaped/unicode credentials while bounding both known-length and chunked input.
        private const int MaxAuthBodyBytes = 16 * 1024;

        private sealed record AuthCredentials(string Username, string Password);
        private sealed record AuthToken(string Token);

        private abstract record AuthParseResult<T>
        {
            private AuthParseResult() { }

            public sealed record Ok(T Value) : AuthParseResult<T>;
            public sealed record BadRequest : AuthParseResult<T>;
            public sealed record PayloadTooLarge : AuthParseResult<T>;
        }

        private static Task<AuthParseResult<AuthCredentials>> ReadAuthCredentials(HttpContext context) =>
            ReadAuthRequest(context, static req =>
                !string.IsNullOrEmpty(req.Username) && !string.IsNullOrEmpty(req.Password)
                    ? new AuthCredentials(req.Username, req.Password)
                    : null);

        private static Task<AuthParseResult<AuthToken>> ReadAuthToken(HttpContext context) =>
            ReadAuthRequest(context, static req =>
                !string.IsNullOrEmpty(req.Token)
                    ? new AuthToken(req.Token)
                    : null);

        private static async Task<AuthParseResult<T>> ReadAuthRequest<T>(HttpContext context, Func<AuthRequest, T?> parse) where T : class
        {
            context.RequestAborted.ThrowIfCancellationRequested();
            if (context.Request.ContentLength > MaxAuthBodyBytes)
                return new AuthParseResult<T>.PayloadTooLarge();

            byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(MaxAuthBodyBytes + 1);
            try
            {
                int length = 0;
                int read;
                while ((read = await context.Request.Body.ReadAsync(
                    buffer.AsMemory(length, MaxAuthBodyBytes + 1 - length), context.RequestAborted)) != 0)
                {
                    length += read;
                    if (length > MaxAuthBodyBytes)
                        return new AuthParseResult<T>.PayloadTooLarge();
                }

                context.RequestAborted.ThrowIfCancellationRequested();
                AuthRequest? request = JsonConvert.DeserializeObject<AuthRequest>(Encoding.UTF8.GetString(buffer, 0, length));
                if (request is not null && parse(request) is { } parsed)
                    return new AuthParseResult<T>.Ok(parsed);
            }
            catch (JsonException)
            {
                // Do not expose parser messages: they can contain credential-bearing input.
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode is 400 or 413)
            {
                return ex.StatusCode == StatusCodes.Status413PayloadTooLarge
                    ? new AuthParseResult<T>.PayloadTooLarge()
                    : new AuthParseResult<T>.BadRequest();
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }

            return new AuthParseResult<T>.BadRequest();
        }

        private static string RejectAuthRequest(HttpContext ctx, int statusCode)
        {
            ctx.Response.StatusCode = statusCode;
            return JsonConvert.SerializeObject(new
            {
                code = -1,
                msg = "Invalid request"
            });
        }

        private static string RegisterAccount(AuthCredentials credentials)
        {
            if (string.IsNullOrWhiteSpace(credentials.Username)
                || credentials.Username.Length > 128
                || credentials.Username.Any(char.IsControl)
                || string.IsNullOrEmpty(credentials.Password)
                || credentials.Password.Length > 256)
            {
                return JsonConvert.SerializeObject(new
                {
                    code = -1,
                    msg = "Invalid credentials!"
                });
            }
            try
            {
                Account account = Account.Create(credentials.Username, credentials.Password);
                return AccountResponse(account);
            }
            catch (ArgumentException)
            {
                return JsonConvert.SerializeObject(new
                {
                    code = -1,
                    msg = "Username is already registered!"
                });
            }
        }

        private static string LoginAccount(AuthCredentials credentials)
        {
            Account? account = Account.FromUsername(credentials.Username, credentials.Password);
            if (account is null)
            {
                return JsonConvert.SerializeObject(new
                {
                    code = -1,
                    msg = "Invalid credentials!"
                });
            }

            return AccountResponse(account);
        }

        private static string VerifyAccountToken(AuthToken token)
        {
            Account? account = Account.FromToken(token.Token);
            if (account is null)
            {
                return JsonConvert.SerializeObject(new
                {
                    code = -1,
                    msg = "Invalid credentials!"
                });
            }

            return AccountResponse(account);
        }

        private static string AccountResponse(Account account) => JsonConvert.SerializeObject(new
        {
            code = 0,
            msg = "OK",
            account = new { account.Id, account.Uid, account.Username, account.Token }
        });

        private static string InvalidLoginToken()
        {
            return JsonConvert.SerializeObject(new LoginGate
            {
                Code = 13
            });
        }

        private static string GameServerTcpHost(bool androidGate, bool androidLocalMode, string configuredHost)
        {
            if (androidGate && androidLocalMode) return "127.0.0.1";
            string host = configuredHost.TrimEnd('/');
            if (Uri.TryCreate(host, UriKind.Absolute, out Uri? uri) && !string.IsNullOrEmpty(uri.Host))
                return uri.Host;

            return host;
        }

        private static Account? GateFallbackAccount(int userId, bool androidGate)
        {
            if (PublicHostingPolicy.IsPublicMode)
                return null;
            string? fallbackUsername = Environment.GetEnvironmentVariable(GateFallbackUsernameEnv);
            if (string.IsNullOrWhiteSpace(fallbackUsername))
                return null;

            Account? account = Account.FromUsername(fallbackUsername);
            if (!androidGate || account is not null)
                return account;

            // Accounts made by earlier versions carry the fallback name; keep using them for the same device user.
            account = Account.FromUsername($"{fallbackUsername}-android-{userId}");
            if (account is not null)
                return account;

            string username = $"player-{userId}";
            account = Account.FromUsername(username);
            if (account is not null)
                return account;

            try
            {
                string randomPassword = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
                return Account.Create(username, randomPassword);
            }
            catch (ArgumentException)
            {
                return Account.FromUsername(username);
            }
        }

        private static bool TryCheckAuthRateLimit(HttpContext ctx, out string? rateLimitedBody)
        {
            if (RateLimiter.TryAcquire(ctx))
            {
                rateLimitedBody = null;
                return true;
            }

            ctx.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            ctx.Response.Headers.RetryAfter = "60";
            ctx.Response.ContentType = "application/json; charset=utf-8";
            rateLimitedBody = JsonConvert.SerializeObject(new
            {
                code = -1,
                msg = "Too many requests"
            });
            return false;
        }

        internal static bool TryCheckSharedAuthRateLimit(HttpContext ctx) => RateLimiter.TryAcquire(ctx);

        internal static void ResetRateLimiter()
        {
            RateLimiter.Reset();
            AndroidSdkRateLimiter.Reset();
        }

        internal static bool TryAndroidSdkLogin(HttpContext ctx) => AndroidSdkRateLimiter.TryAcquire(ctx, forceLoopback: true);

        private sealed class AuthRateLimiter
        {
            private const long WindowMs = 60_000;
            private const long PruneIntervalMs = 60_000;
            private const int PruneCountThreshold = 10_000;
            private const int MaxTrackedBuckets = 65_536;

            private readonly ConcurrentDictionary<string, Bucket> _buckets = new(StringComparer.Ordinal);
            private long _lastPruneTick = Environment.TickCount64;
            private int _pruning;

            public bool TryAcquire(HttpContext ctx, bool forceLoopback = false)
            {
                IPAddress? remoteIp = ctx.Connection.RemoteIpAddress;
                if (remoteIp is not null && remoteIp.IsIPv4MappedToIPv6)
                    remoteIp = remoteIp.MapToIPv4();

                bool isLoopback = remoteIp is null || IPAddress.IsLoopback(remoteIp);
                if (isLoopback && !forceLoopback && !ShouldRateLimitLoopback())
                    return true;

                int limit = AuthRateLimitPerMinute();
                string key = NormalizeRateLimitKey(remoteIp);
                long now = Environment.TickCount64;

                MaybePrune(now);

                if (!_buckets.TryGetValue(key, out Bucket? bucket))
                {
                    if (_buckets.Count >= MaxTrackedBuckets)
                    {
                        if (Interlocked.CompareExchange(ref _pruning, 1, 0) == 0)
                        {
                            try { Prune(now); }
                            finally { Volatile.Write(ref _pruning, 0); }
                        }
                        if (_buckets.Count >= MaxTrackedBuckets)
                            return false;
                    }

                    bucket = _buckets.GetOrAdd(key, static (_, tick) => new Bucket(tick), now);
                }

                lock (bucket)
                {
                    long cutoff = now - WindowMs;
                    while (bucket.Timestamps.Count > 0 && bucket.Timestamps.Peek() <= cutoff)
                        bucket.Timestamps.Dequeue();

                    bucket.LastSeenTick = now;
                    if (bucket.Timestamps.Count >= limit)
                        return false;

                    bucket.Timestamps.Enqueue(now);
                    return true;
                }
            }

            public void Reset()
            {
                _buckets.Clear();
                Volatile.Write(ref _lastPruneTick, Environment.TickCount64);
            }

            private void MaybePrune(long now)
            {
                long lastPrune = Volatile.Read(ref _lastPruneTick);
                if (now - lastPrune < PruneIntervalMs && _buckets.Count < PruneCountThreshold)
                    return;

                if (Interlocked.CompareExchange(ref _pruning, 1, 0) != 0)
                    return;

                try
                {
                    Prune(now);
                }
                finally
                {
                    Volatile.Write(ref _pruning, 0);
                }
            }

            private void Prune(long now)
            {
                Volatile.Write(ref _lastPruneTick, now);
                long cutoff = now - WindowMs;
                foreach (KeyValuePair<string, Bucket> entry in _buckets)
                {
                    bool stale;
                    lock (entry.Value)
                        stale = entry.Value.LastSeenTick <= cutoff;

                    if (stale)
                        _buckets.TryRemove(entry);
                }
            }

            private static string NormalizeRateLimitKey(IPAddress? ip)
            {
                if (ip is null)
                    return "loopback";
                if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
                {
                    // Bucket IPv6 by /64 prefix to prevent single-host /64 rotation exhausting MaxTrackedBuckets.
                    Span<byte> bytes = stackalloc byte[16];
                    if (ip.TryWriteBytes(bytes, out int written) && written == 16)
                    {
                        bytes[8..].Clear();
                        return new IPAddress(bytes).ToString() + "/64";
                    }
                }
                return ip.ToString();
            }

            private static int AuthRateLimitPerMinute()
            {
                string? raw = Environment.GetEnvironmentVariable(AuthRateLimitPerMinEnv);
                if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int configured) && configured > 0)
                    return configured;

                return DefaultAuthRateLimitPerMin;
            }

            private static bool ShouldRateLimitLoopback()
            {
                string? raw = Environment.GetEnvironmentVariable(RateLimitLoopbackEnv);
                return raw is "1" || string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase);
            }

            private sealed class Bucket(long createdTick)
            {
                public Queue<long> Timestamps { get; } = new();
                public long LastSeenTick { get; set; } = createdTick;
            }
        }
    }
}
