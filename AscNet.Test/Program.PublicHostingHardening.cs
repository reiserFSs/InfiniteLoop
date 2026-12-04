using System.Net;
using System.Reflection;
using System.Text;
using AscNet.Common.Database;
using AscNet.Common.Util;
using AscNet.GameServer;
using AscNet.SDKServer.Controllers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using Newtonsoft.Json.Linq;

namespace AscNet.Test
{
    internal partial class Program
    {
        private static void ValidatePublicHostingHardening()
        {
            ValidatePasswordHasherAndAccountMigration();
            ValidatePublicHostingPolicyAndCommandGating().GetAwaiter().GetResult();
            ValidateAccountControllerHttpRateLimiter().GetAwaiter().GetResult();
            ValidateServerConnectionSlotsAndSessionPacketRateLimiter();
            Console.WriteLine("Public hosting hardening checks passed.");
        }

        private static void ValidatePasswordHasherAndAccountMigration()
        {
            // 1a. PasswordHasher salted PBKDF2 hashing, verification, and rehash signaling.
            string hashA = PasswordHasher.Hash("p@ssword-1");
            string hashB = PasswordHasher.Hash("p@ssword-1");
            AssertEqual(true, PasswordHasher.IsHashed(hashA), "PBKDF2 hash recognized by IsHashed");
            AssertEqual(true, hashA.StartsWith($"{PasswordHasher.Scheme}${PasswordHasher.DefaultIterations}$", StringComparison.Ordinal),
                "PBKDF2 hash uses expected scheme and default iteration count");
            AssertEqual(false, string.Equals(hashA, hashB, StringComparison.Ordinal),
                "PBKDF2 hash uses unique random salt per invocation");

            AssertEqual(true, PasswordHasher.Verify("p@ssword-1", hashA, out bool needsRehashA),
                "PBKDF2 verify succeeds for matching password");
            AssertEqual(false, needsRehashA, "current PBKDF2 hash does not need rehash");
            AssertEqual(false, PasswordHasher.Verify("wrong-password", hashA, out bool needsRehashWrong),
                "PBKDF2 verify rejects wrong password");
            AssertEqual(false, needsRehashWrong, "failed PBKDF2 verify does not request rehash");

            AssertEqual(false, PasswordHasher.IsHashed("legacy-plaintext"), "plaintext is not recognized as hashed");
            AssertEqual(true, PasswordHasher.Verify("legacy-plaintext", "legacy-plaintext", out bool legacyNeedsRehash),
                "legacy plaintext verify succeeds");
            AssertEqual(true, legacyNeedsRehash, "legacy plaintext verify signals needsRehash");

            // 1a-ii. Managed PBKDF2-SHA256 fallback (used under Wine/Proton when BCryptDeriveKeyPBKDF2 throws)
            // matches .NET Rfc2898DeriveBytes.Pbkdf2 byte-for-byte across short, >64-byte, UTF-8, and multi-block cases.
            (string Pwd, string Salt, int Iter, int Len)[] vectors =
            [
                ("password", "salt", 1, 32),
                ("password", "salt", 2, 32),
                ("p@ssword-1", "0123456789abcdef", 4096, 32),
                (new string('A', 80), "long-password-salt-exceeding-sha256-block-size-0123456789abcdef", 10, 48),
                ("пароль-密码-🔑", "utf8-salt", 17, 64),
            ];
            foreach ((string pwd, string saltStr, int iter, int len) in vectors)
            {
                byte[] pwdBytes = Encoding.UTF8.GetBytes(pwd);
                byte[] saltBytes = Encoding.UTF8.GetBytes(saltStr);
                byte[] expected = System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2(
                    pwdBytes, saltBytes, iter, System.Security.Cryptography.HashAlgorithmName.SHA256, len);
                byte[] actual = PasswordHasher.DerivePbkdf2Sha256Managed(pwdBytes, saltBytes, iter, len);
                AssertEqual(Convert.ToHexString(expected), Convert.ToHexString(actual),
                    $"managed PBKDF2-SHA256 matches native ({pwd.Length}B pwd, {iter} iters, {len}B out)");
            }

            // 1b. Isolated temp DB: Account.Create stores salted PBKDF2 hash + 64-char hex token,
            // and legacy plaintext account transparently migrates on Account.FromUsername(u, p).
            string databaseName = $"ascnet_pub_hardening_{Guid.NewGuid():N}";
            IMongoClient client = AscNet.Common.Common.db.Client;
            IMongoDatabase isolatedDb = client.GetDatabase(databaseName);

            FieldInfo accountCollectionField = typeof(Account).GetField(nameof(Account.collection), BindingFlags.Public | BindingFlags.Static)!;
            FieldInfo accountCountersField = typeof(Account).GetField("counters", BindingFlags.NonPublic | BindingFlags.Static)!;
            object origAccountCollection = accountCollectionField.GetValue(null)!;
            object origAccountCounters = accountCountersField.GetValue(null)!;

            try
            {
                IMongoCollection<Account> testAccounts = isolatedDb.GetCollection<Account>("accounts");
                IMongoCollection<BsonDocument> testCounters = isolatedDb.GetCollection<BsonDocument>("account_counters");
                MongoCollectionOverride.SetStaticField(accountCollectionField, testAccounts);
                MongoCollectionOverride.SetStaticField(accountCountersField, testCounters);

                string userA = $"pub-hardening-a-{Guid.NewGuid():N}";
                string userB = $"pub-hardening-b-{Guid.NewGuid():N}";
                Account createdA = Account.Create(userA, "secret-alpha");
                Account createdB = Account.Create(userB, "secret-beta");

                AssertEqual(true, PasswordHasher.IsHashed(createdA.Password), "Account.Create persists PBKDF2 hash");
                AssertEqual(false, string.Equals(createdA.Password, "secret-alpha", StringComparison.Ordinal),
                    "Account.Create does not store plaintext password");
                AssertEqual(true, PasswordHasher.Verify("secret-alpha", createdA.Password, out bool createdNeedsRehash),
                    "Account.Create hash verifies against original password");
                AssertEqual(false, createdNeedsRehash, "Account.Create hash does not need rehash");
                AssertEqual(64, createdA.Token.Length, "Account.Create generates 64-char hex token");
                AssertEqual(true, createdA.Token.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')),
                    "Account.Create token is lowercase hex");
                AssertEqual(false, string.Equals(createdA.Token, createdB.Token, StringComparison.Ordinal),
                    "distinct accounts receive distinct CSPRNG tokens");
                AssertEqual(false, createdA.Uid == createdB.Uid, "distinct accounts receive distinct UIDs");

                Account? authOk = Account.FromUsername(userA, "secret-alpha");
                AssertEqual(true, authOk is not null && authOk.Uid == createdA.Uid,
                    "Account.FromUsername authenticates with correct password");
                AssertEqual<Account?>(null, Account.FromUsername(userA, "wrong-secret"),
                    "Account.FromUsername returns null for wrong password");

                // Insert legacy plaintext account directly to verify transparent PBKDF2 migration.
                string legacyUser = $"pub-hardening-legacy-{Guid.NewGuid():N}";
                Account legacyAccount = new()
                {
                    Uid = 900_001,
                    Username = legacyUser,
                    Password = "legacy-plain-password",
                    Token = "legacy-token"
                };
                testAccounts.InsertOne(legacyAccount);

                AssertEqual<Account?>(null, Account.FromUsername(legacyUser, "wrong-legacy"),
                    "legacy account rejects wrong password");
                AssertEqual("legacy-plain-password", Account.FromUsername(legacyUser)!.Password,
                    "failed login does not mutate legacy password");

                Account? migrated = Account.FromUsername(legacyUser, "legacy-plain-password");
                AssertEqual(true, migrated is not null && migrated.Uid == legacyAccount.Uid,
                    "legacy plaintext account authenticates with matching password");
                AssertEqual(true, PasswordHasher.IsHashed(migrated!.Password),
                    "returned legacy account has upgraded PBKDF2 password");

                Account persistedAfterMigration = Account.FromUsername(legacyUser)!;
                AssertEqual(true, PasswordHasher.IsHashed(persistedAfterMigration.Password),
                    "MongoDB document upgraded to PBKDF2 hash");
                AssertEqual(true, PasswordHasher.Verify("legacy-plain-password", persistedAfterMigration.Password, out bool postMigrationNeedsRehash),
                    "migrated DB hash verifies against original password");
                AssertEqual(false, postMigrationNeedsRehash, "migrated DB hash does not need further rehash");
                AssertEqual<Account?>(null, Account.FromUsername(legacyUser, "wrong-legacy"),
                    "migrated account still rejects wrong password");
            }
            finally
            {
                MongoCollectionOverride.SetStaticField(accountCollectionField, origAccountCollection);
                MongoCollectionOverride.SetStaticField(accountCountersField, origAccountCounters);
                client.DropDatabase(databaseName);
            }
        }

        private static async Task ValidatePublicHostingPolicyAndCommandGating()
        {
            string? prevPublicMode = Environment.GetEnvironmentVariable(PublicHostingPolicy.PublicModeEnv);
            string? prevDisableCommands = Environment.GetEnvironmentVariable(PublicHostingPolicy.DisablePlayerCommandsEnv);
            string? prevAdminApiKey = Environment.GetEnvironmentVariable(PublicHostingPolicy.AdminApiKeyEnv);
            string? prevAdminUids = Environment.GetEnvironmentVariable(PublicHostingPolicy.AdminUidsEnv);

            WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = ["--urls", "http://127.0.0.1:0"]
            });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            await using WebApplication app = builder.Build();
            CommandController.Register(app);

            try
            {
                await app.StartAsync();
                using HttpClient client = new() { BaseAddress = new Uri(BoundAddress(app)) };

                // 2a. Default local mode (no env vars set): HTTP and chat commands allowed.
                Environment.SetEnvironmentVariable(PublicHostingPolicy.PublicModeEnv, null);
                Environment.SetEnvironmentVariable(PublicHostingPolicy.DisablePlayerCommandsEnv, null);
                Environment.SetEnvironmentVariable(PublicHostingPolicy.AdminApiKeyEnv, null);
                Environment.SetEnvironmentVariable(PublicHostingPolicy.AdminUidsEnv, null);

                AssertEqual(true, PublicHostingPolicy.CanExecuteHttpCommand(null), "local default allows HTTP commands");
                AssertEqual(true, PublicHostingPolicy.CanExecuteChatCommand(12345), "local default allows chat commands");
                using (HttpResponseMessage localResp = await client.GetAsync("/api/AscNet/commands"))
                    AssertEqual(HttpStatusCode.OK, localResp.StatusCode, "local default GET /api/AscNet/commands returns 200");

                // 2b. ASCNET_PUBLIC_MODE=1 rejects unauthenticated HTTP commands and non-admin chat commands.
                Environment.SetEnvironmentVariable(PublicHostingPolicy.PublicModeEnv, "1");
                AssertEqual(false, PublicHostingPolicy.CanExecuteHttpCommand(null), "public mode rejects unauthenticated HTTP commands");
                AssertEqual(false, PublicHostingPolicy.CanExecuteChatCommand(12345), "public mode rejects non-admin chat commands");
                using (HttpResponseMessage publicNoKey = await client.GetAsync("/api/AscNet/commands"))
                    AssertEqual(HttpStatusCode.Forbidden, publicNoKey.StatusCode, "public mode unauthenticated GET /api/AscNet/commands returns 403");

                // 2c. ASCNET_DISABLE_PLAYER_COMMANDS=1 alone also gates HTTP and chat commands.
                Environment.SetEnvironmentVariable(PublicHostingPolicy.PublicModeEnv, null);
                Environment.SetEnvironmentVariable(PublicHostingPolicy.DisablePlayerCommandsEnv, "1");
                AssertEqual(false, PublicHostingPolicy.CanExecuteHttpCommand(null), "disable-player-commands rejects unauthenticated HTTP commands");
                AssertEqual(false, PublicHostingPolicy.CanExecuteChatCommand(12345), "disable-player-commands rejects non-admin chat commands");

                // 2d. ASCNET_ADMIN_API_KEY gates HTTP commands to exact matching X-AscNet-Admin-Key header.
                const string adminKey = "ascnet-test-admin-secret-key-2026";
                Environment.SetEnvironmentVariable(PublicHostingPolicy.DisablePlayerCommandsEnv, null);
                Environment.SetEnvironmentVariable(PublicHostingPolicy.AdminApiKeyEnv, adminKey);
                AssertEqual(false, PublicHostingPolicy.CanExecuteHttpCommand(null), "admin key set rejects missing HTTP key");
                AssertEqual(false, PublicHostingPolicy.CanExecuteHttpCommand("wrong-key"), "admin key set rejects wrong HTTP key");
                AssertEqual(true, PublicHostingPolicy.CanExecuteHttpCommand(adminKey), "admin key set accepts matching HTTP key");

                using (HttpRequestMessage wrongReq = new(HttpMethod.Get, "/api/AscNet/commands"))
                {
                    wrongReq.Headers.Add(PublicHostingPolicy.AdminApiKeyHeaderName, "wrong-key");
                    using HttpResponseMessage wrongResp = await client.SendAsync(wrongReq);
                    AssertEqual(HttpStatusCode.Forbidden, wrongResp.StatusCode, "wrong X-AscNet-Admin-Key returns 403");
                }
                using (HttpRequestMessage validReq = new(HttpMethod.Get, "/api/AscNet/commands"))
                {
                    validReq.Headers.Add(PublicHostingPolicy.AdminApiKeyHeaderName, adminKey);
                    using HttpResponseMessage validResp = await client.SendAsync(validReq);
                    AssertEqual(HttpStatusCode.OK, validResp.StatusCode, "matching X-AscNet-Admin-Key returns 200");
                }

                // 2e. ASCNET_ADMIN_UIDS allows listed UIDs in public/disabled mode while rejecting others.
                Environment.SetEnvironmentVariable(PublicHostingPolicy.PublicModeEnv, "1");
                Environment.SetEnvironmentVariable(PublicHostingPolicy.AdminUidsEnv, "1001, 2002");
                AssertEqual(true, PublicHostingPolicy.CanExecuteChatCommand(1001), "first listed admin UID allowed in chat");
                AssertEqual(true, PublicHostingPolicy.CanExecuteChatCommand(2002), "second listed admin UID allowed in chat");
                AssertEqual(false, PublicHostingPolicy.CanExecuteChatCommand(3003), "unlisted UID rejected in chat");
            }
            finally
            {
                await app.StopAsync();
                Environment.SetEnvironmentVariable(PublicHostingPolicy.PublicModeEnv, prevPublicMode);
                Environment.SetEnvironmentVariable(PublicHostingPolicy.DisablePlayerCommandsEnv, prevDisableCommands);
                Environment.SetEnvironmentVariable(PublicHostingPolicy.AdminApiKeyEnv, prevAdminApiKey);
                Environment.SetEnvironmentVariable(PublicHostingPolicy.AdminUidsEnv, prevAdminUids);
            }
        }

        private static async Task ValidateAccountControllerHttpRateLimiter()
        {
            string? prevRateLimitLoopback = Environment.GetEnvironmentVariable("ASCNET_RATE_LIMIT_LOOPBACK");
            string? prevAuthRateLimit = Environment.GetEnvironmentVariable("ASCNET_AUTH_RATE_LIMIT_PER_MIN");
            MethodInfo resetRateLimiter = typeof(AccountController).GetMethod("ResetRateLimiter", BindingFlags.NonPublic | BindingFlags.Static)!;

            WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = ["--urls", "http://127.0.0.1:0"]
            });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            await using WebApplication app = builder.Build();
            AccountController.Register(app);

            try
            {
                Environment.SetEnvironmentVariable("ASCNET_RATE_LIMIT_LOOPBACK", "1");
                Environment.SetEnvironmentVariable("ASCNET_AUTH_RATE_LIMIT_PER_MIN", "3");
                resetRateLimiter.Invoke(null, null);

                await app.StartAsync();
                using HttpClient client = new() { BaseAddress = new Uri(BoundAddress(app)) };

                for (int i = 1; i <= 3; i++)
                {
                    using StringContent content = new("{\"token\":\"nonexistent-rate-limit-token\"}", Encoding.UTF8, "application/json");
                    using HttpResponseMessage resp = await client.PostAsync("/api/AscNet/verify", content);
                    AssertEqual(HttpStatusCode.OK, resp.StatusCode, $"auth rate limit request #{i} within limit returns 200");
                }

                using (StringContent content = new("{\"token\":\"nonexistent-rate-limit-token\"}", Encoding.UTF8, "application/json"))
                using (HttpResponseMessage limited = await client.PostAsync("/api/AscNet/verify", content))
                {
                    AssertEqual(HttpStatusCode.TooManyRequests, limited.StatusCode, "4th auth request returns HTTP 429");
                    AssertEqual("60", limited.Headers.RetryAfter?.Delta?.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        "429 response includes Retry-After: 60");
                    JObject body = JObject.Parse(await limited.Content.ReadAsStringAsync());
                    AssertEqual(-1, body.Value<int>("code"), "429 JSON code is -1");
                    AssertEqual("Too many requests", body.Value<string>("msg"), "429 JSON msg is Too many requests");
                }
            }
            finally
            {
                await app.StopAsync();
                Environment.SetEnvironmentVariable("ASCNET_RATE_LIMIT_LOOPBACK", prevRateLimitLoopback);
                Environment.SetEnvironmentVariable("ASCNET_AUTH_RATE_LIMIT_PER_MIN", prevAuthRateLimit);
                resetRateLimiter.Invoke(null, null);
            }
        }

        private static void ValidateServerConnectionSlotsAndSessionPacketRateLimiter()
        {
            string? prevMaxConn = Environment.GetEnvironmentVariable("ASCNET_MAX_CONNECTIONS");
            string? prevMaxConnPerIp = Environment.GetEnvironmentVariable("ASCNET_MAX_CONNECTIONS_PER_IP");
            string? prevLimitLoopback = Environment.GetEnvironmentVariable("ASCNET_LIMIT_LOOPBACK_CONNECTIONS");
            string? prevMaxPps = Environment.GetEnvironmentVariable("ASCNET_MAX_PACKETS_PER_SEC");
            string? prevRateLimitLoopback = Environment.GetEnvironmentVariable("ASCNET_RATE_LIMIT_LOOPBACK");

            try
            {
                // 4a. Server global & per-IP connection slot acquisition/release with IPv4-mapped IPv6 normalization.
                Server server = new();
                Environment.SetEnvironmentVariable("ASCNET_MAX_CONNECTIONS", "3");
                Environment.SetEnvironmentVariable("ASCNET_MAX_CONNECTIONS_PER_IP", "2");
                Environment.SetEnvironmentVariable("ASCNET_LIMIT_LOOPBACK_CONNECTIONS", null);

                IPAddress peerA = IPAddress.Parse("203.0.113.10");
                IPAddress peerAMapped = peerA.MapToIPv6();
                IPAddress peerB = IPAddress.Parse("203.0.113.11");
                IPAddress peerC = IPAddress.Parse("203.0.113.12");

                AssertEqual(true, server.TryAcquireConnectionSlot(peerA, out _), "peerA slot 1 acquired");
                AssertEqual(true, server.TryAcquireConnectionSlot(peerAMapped, out _), "peerA IPv4-mapped IPv6 slot 2 acquired");
                AssertEqual(false, server.TryAcquireConnectionSlot(peerA, out string? perIpReason), "peerA slot 3 rejected by per-IP cap");
                AssertEqual(true, perIpReason is not null && perIpReason.Contains("per-IP", StringComparison.Ordinal),
                    "per-IP rejection reason mentions per-IP cap");

                AssertEqual(true, server.TryAcquireConnectionSlot(peerB, out _), "peerB slot 1 acquired (global 3/3)");
                AssertEqual(false, server.TryAcquireConnectionSlot(peerC, out string? globalReason), "peerC rejected by global cap");
                AssertEqual(true, globalReason is not null && globalReason.Contains("global", StringComparison.Ordinal),
                    "global rejection reason mentions global cap");

                // Release all 3 slots and confirm full capacity is restored (no leaks).
                server.ReleaseConnectionSlot(peerAMapped);
                server.ReleaseConnectionSlot(peerA);
                server.ReleaseConnectionSlot(peerB);

                AssertEqual(true, server.TryAcquireConnectionSlot(peerA, out _), "peerA re-acquired after release (1/3)");
                AssertEqual(true, server.TryAcquireConnectionSlot(peerA, out _), "peerA re-acquired after release (2/3)");
                AssertEqual(true, server.TryAcquireConnectionSlot(peerC, out _), "peerC acquired after release (3/3)");
                server.ReleaseConnectionSlot(peerA);
                server.ReleaseConnectionSlot(peerA);
                server.ReleaseConnectionSlot(peerC);

                // Loopback exemption by default vs enforcement with ASCNET_LIMIT_LOOPBACK_CONNECTIONS=1.
                Environment.SetEnvironmentVariable("ASCNET_MAX_CONNECTIONS", "5");
                Environment.SetEnvironmentVariable("ASCNET_MAX_CONNECTIONS_PER_IP", "1");
                AssertEqual(true, server.TryAcquireConnectionSlot(IPAddress.Loopback, out _), "loopback slot 1 acquired");
                AssertEqual(true, server.TryAcquireConnectionSlot(IPAddress.Loopback, out _), "loopback slot 2 exempt by default");
                server.ReleaseConnectionSlot(IPAddress.Loopback);
                server.ReleaseConnectionSlot(IPAddress.Loopback);

                Environment.SetEnvironmentVariable("ASCNET_LIMIT_LOOPBACK_CONNECTIONS", "1");
                AssertEqual(true, server.TryAcquireConnectionSlot(IPAddress.Loopback, out _), "loopback slot 1 acquired when limited");
                AssertEqual(false, server.TryAcquireConnectionSlot(IPAddress.Loopback, out _), "loopback slot 2 rejected when limited");
                server.ReleaseConnectionSlot(IPAddress.Loopback);

                // 4b. Session packet rate limiter: loopback exempt by default, enforced on remote peers and when ASCNET_RATE_LIMIT_LOOPBACK=1.
                MethodInfo tryConsumePacketToken = typeof(Session).GetMethod("TryConsumePacketToken", BindingFlags.NonPublic | BindingFlags.Instance)!;

                Character character = CreateDrawCompatibilityCharacter(88_801);
                Player player = CreateDrawCompatibilityPlayer(88_801);
                Inventory inventory = CreateDrawCompatibilityInventory(88_801, []);

                using (LoopbackSessionHarness harness = new(character, player, inventory, "packet-rate-limit-loopback", startClientLoop: false))
                {
                    Environment.SetEnvironmentVariable("ASCNET_MAX_PACKETS_PER_SEC", "1");
                    Environment.SetEnvironmentVariable("ASCNET_RATE_LIMIT_LOOPBACK", null);
                    for (int i = 0; i < 10; i++)
                    {
                        AssertEqual(true, (bool)tryConsumePacketToken.Invoke(harness.Session, null)!,
                            $"loopback packet #{i + 1} exempt when ASCNET_RATE_LIMIT_LOOPBACK is unset");
                    }

                    // Enable loopback rate limiting; with 1 pps, burst is ceil(1 * 400 / 150) = 3.
                    Environment.SetEnvironmentVariable("ASCNET_RATE_LIMIT_LOOPBACK", "1");
                    int accepted = 0;
                    bool rejected = false;
                    for (int i = 0; i < 10; i++)
                    {
                        if ((bool)tryConsumePacketToken.Invoke(harness.Session, null)!)
                            accepted++;
                        else
                        {
                            rejected = true;
                            break;
                        }
                    }
                    AssertEqual(3, accepted, "loopback session with ASCNET_RATE_LIMIT_LOOPBACK=1 allows burst of 3 at 1 pps");
                    AssertEqual(true, rejected, "loopback session rejects packet once burst is exhausted");
                }

                // Non-loopback remote peer is rate-limited even when ASCNET_RATE_LIMIT_LOOPBACK is unset.
                using (LoopbackSessionHarness remoteHarness = new(character, player, inventory, "packet-rate-limit-remote", startClientLoop: false))
                {
                    Environment.SetEnvironmentVariable("ASCNET_MAX_PACKETS_PER_SEC", "1");
                    Environment.SetEnvironmentVariable("ASCNET_RATE_LIMIT_LOOPBACK", null);
                    remoteHarness.Session.RemoteAddress = IPAddress.Parse("203.0.113.50");

                    int accepted = 0;
                    bool rejected = false;
                    for (int i = 0; i < 10; i++)
                    {
                        if ((bool)tryConsumePacketToken.Invoke(remoteHarness.Session, null)!)
                            accepted++;
                        else
                        {
                            rejected = true;
                            break;
                        }
                    }
                    AssertEqual(3, accepted, "remote peer session allows burst of 3 at 1 pps");
                    AssertEqual(true, rejected, "remote peer session rejects packet once burst is exhausted");
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable("ASCNET_MAX_CONNECTIONS", prevMaxConn);
                Environment.SetEnvironmentVariable("ASCNET_MAX_CONNECTIONS_PER_IP", prevMaxConnPerIp);
                Environment.SetEnvironmentVariable("ASCNET_LIMIT_LOOPBACK_CONNECTIONS", prevLimitLoopback);
                Environment.SetEnvironmentVariable("ASCNET_MAX_PACKETS_PER_SEC", prevMaxPps);
                Environment.SetEnvironmentVariable("ASCNET_RATE_LIMIT_LOOPBACK", prevRateLimitLoopback);
            }
        }
    }
}
