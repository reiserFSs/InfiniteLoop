using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.GameServer.Handlers;
using MessagePack;
using Microsoft.AspNetCore.Builder;
using MongoDB.Bson;
using MongoDB.Driver;
using Newtonsoft.Json.Linq;
using System.Net;

namespace AscNet.Test
{
    internal partial class Program
    {
        private static async Task ValidateAndroidSdkConfig()
        {
            var tcpHost = typeof(AscNet.SDKServer.Controllers.AccountController).GetMethod("GameServerTcpHost", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            string Host(bool android, bool local, string configured) => (string)tcpHost.Invoke(null, [android, local, configured])!;
            AssertEqual("127.0.0.1", Host(true, true, "https://remote.example:8080/"), "Android local gate uses local TCP listener");
            AssertEqual("remote.example", Host(false, true, "https://remote.example:8080/"), "PC gate retains configured TCP host");
            AssertEqual("remote.example", Host(true, false, "https://remote.example:8080/"), "Android remote gate retains configured TCP host");
            AssertEqual("127.0.0.1", Host(true, true, "127.0.0.1"), "Existing Android local gate host is unchanged");
            string? previous = Environment.GetEnvironmentVariable("ASCNET_ANDROID_LOCAL_MODE");
            Environment.SetEnvironmentVariable("ASCNET_ANDROID_LOCAL_MODE", "1");
            try
            {
                await using WebApplication app = CreateKuroSdkTestApp();
                await app.StartAsync();
                try
                {
                    using HttpClient client = new() { BaseAddress = new Uri(BoundAddress(app)) };
                    foreach (string package in new[] { "com.kurogame.gplay.punishing.grayraven.en", "com.herogame.gplay.punishing.grayraven.jp", "com.herogame.gplay.punishing.grayraven.tw", "com.herogame.gplay.punishing.grayraven.kr", "com.kurogame.haru.hero" })
                    {
                        using FormUrlEncodedContent form = new(new Dictionary<string, string> { ["os"] = package.EndsWith(".hero") ? "AND" : "Android", ["pkg"] = package });
                        using HttpResponseMessage response = await client.PostAsync("/sdkcom/v2/sys/conf.lg", form);
                        JObject payload = JObject.Parse(await response.Content.ReadAsStringAsync());
                        if (payload["timestamp"]!.Value<long>() <= 0) throw new InvalidDataException("Android SDK timestamp is missing");
                        JObject data = (JObject)payload["data"]!;
                        AssertEqual(JTokenType.Object, data["clientSwitch"]!.Type, "Android clientSwitch type");
                        AssertEqual(JTokenType.Object, data["clientUrl"]!.Type, "Android clientUrl type");
                        AssertEqual(0, data["thirdLogin"]!["tourist"]!["enabled"]!.Value<int>(), "Android guest disabled");
                        if (package.EndsWith(".hero"))
                        {
                            foreach (string name in new[] { "qq", "wechat", "taptap", "phone", "phoneQk", "accReg", "qrLogin" })
                                AssertEqual(0, data["thirdLogin"]![name]!["enabled"]!.Value<int>(), $"CN {name} disabled");
                            AssertEqual(1, data["thirdLogin"]!["accLogin"]!["enabled"]!.Value<int>(), "CN password login enabled");
                            AssertEqual(string.Empty, data["pwdLife"]!.Value<string>(), "CN password lifetime is present");
                        }
                        else
                        {
                            AssertEqual(1, data["thirdLogin"]!["emailLogin"]!["enabled"]!.Value<int>(), "Android password login enabled");
                            AssertEqual(0, data["thirdLogin"]!["emailReg"]!["enabled"]!.Value<int>(), "Android registration disabled");
                        }
                        using FormUrlEncodedContent guestForm = new(new Dictionary<string, string> { ["os"] = package.EndsWith(".hero") ? "AND" : "Android", ["pkg"] = package });
                        using HttpResponseMessage guest = await client.PostAsync("/sdkcom/v2/login/tourist.lg", guestForm);
                        AssertEqual(HttpStatusCode.NotFound, guest.StatusCode, "Android guest not available");
                        foreach (string path in package.EndsWith(".hero")
                            ? new[] { "/sdkcom/v2/login/accLogin.lg" }
                            : new[] { "/sdkcom/v2/login/emailPwd.lg", "/sdkcom/v2/login/auto.lg", "/sdkcom/v2/auth/getToken.lg", "/sdkcom/v2/user/oauth/code/generate.lg" })
                        {
                            using FormUrlEncodedContent deniedForm = new(new Dictionary<string, string> { ["os"] = package.EndsWith(".hero") ? "AND" : "Android", ["pkg"] = package });
                            using HttpResponseMessage denied = await client.PostAsync(path, deniedForm);
                            AssertEqual(-1, JObject.Parse(await denied.Content.ReadAsStringAsync())["code"]!.Value<int>(), $"{package} {path} rejects unauthenticated request");
                        }
                    }
                    JObject pc = (JObject)JObject.Parse(await client.GetStringAsync("/sdkcom/v2/sys/conf.lg"))["data"]!;
                    AssertEqual(JTokenType.Integer, pc["clientSwitch"]!.Type, "PC clientSwitch unchanged");
                    AssertEqual(JTokenType.String, pc["clientUrl"]!.Type, "PC clientUrl unchanged");
                    AssertEqual(JTokenType.Integer, pc["thirdLogin"]!.Type, "PC thirdLogin unchanged");
                    foreach (string package in new[] { "com.herogame.gplay.punishing.grayraven.tw", "com.kurogame.haru.hero" })
                    {
                        using FormUrlEncodedContent pcForm = new(new Dictionary<string, string> { ["os"] = "Windows", ["pkg"] = package });
                        using HttpResponseMessage pcResponse = await client.PostAsync("/sdkcom/v2/sys/conf.lg", pcForm);
                        JObject pcData = (JObject)JObject.Parse(await pcResponse.Content.ReadAsStringAsync())["data"]!;
                        AssertEqual(JTokenType.Integer, pcData["clientSwitch"]!.Type, $"{package} PC form retains clientSwitch type");
                        AssertEqual(JTokenType.String, pcData["clientUrl"]!.Type, $"{package} PC form retains clientUrl type");
                    }
                    using FormUrlEncodedContent pcLoginForm = new(new Dictionary<string, string> { ["os"] = "Windows", ["pkg"] = "com.herogame.gplay.punishing.grayraven.tw" });
                    using HttpResponseMessage pcLogin = await client.PostAsync("/sdkcom/v2/login/emailPwd.lg", pcLoginForm);
                    AssertEqual(0, JObject.Parse(await pcLogin.Content.ReadAsStringAsync())["code"]!.Value<int>(), "PC login contract unchanged");
                    using HttpResponseMessage europe = await client.GetAsync("/sdkcom/v2/android/sys/europe/config.lg");
                    AssertEqual(true, JObject.Parse(await europe.Content.ReadAsStringAsync())["data"]!.Value<bool>(), "Android Europe config fallback");
                    Environment.SetEnvironmentVariable("ASCNET_ANDROID_LOCAL_MODE", null);
                    using HttpResponseMessage unavailableEurope = await client.GetAsync("/sdkcom/v2/android/sys/europe/config.lg");
                    AssertEqual(HttpStatusCode.NotFound, unavailableEurope.StatusCode, "Android Europe config local mode only");
                }
                finally { await app.StopAsync(); }
            }
            finally
            {
                Environment.SetEnvironmentVariable("ASCNET_ANDROID_LOCAL_MODE", previous);
            }
        }

        private static void ValidateAndroidNotifyLoginSerializer()
        {
            NotifyLogin payload = new();
            List<string> pc = ReadNotifyLoginKeys(AndroidNotifyLoginSerializer.Serialize(payload, isAndroid: false), out _, out _);

            AndroidSharePlatformConfig[] rows = [new() { Id = "share", SdkId = [1, 2] }];
            List<string> android = ReadNotifyLoginKeys(AndroidNotifyLoginSerializer.Serialize(payload, isAndroid: true, rows),
                out int shareRows, out bool keyPadIsNil);

            AssertEqual(1, shareRows, "Android login payload carries the share platform rows");
            AssertEqual(true, keyPadIsNil, "Android login payload has an empty KeyPadSetting");
            AssertEqual(android.Count, android.Distinct().Count(), "Android login payload has no duplicate fields");
            foreach (string key in pc)
                if (!android.Contains(key))
                    throw new InvalidDataException($"Android login payload lost field '{key}'.");
        }

        private static List<string> ReadNotifyLoginKeys(byte[] data, out int shareRows, out bool keyPadIsNil)
        {
            shareRows = -1;
            keyPadIsNil = false;
            List<string> keys = new();
            MessagePackReader reader = new(data);
            int count = reader.ReadMapHeader();
            for (int i = 0; i < count; i++)
            {
                string key = reader.ReadString()!;
                keys.Add(key);
                if (key == "SharePlatformConfigList")
                    shareRows = new MessagePackReader(data.AsMemory((int)reader.Consumed)).ReadArrayHeader();
                else if (key == "KeyPadSetting")
                    keyPadIsNil = new MessagePackReader(data.AsMemory((int)reader.Consumed)).TryReadNil();
                reader.Skip();
            }
            return keys;
        }

        private static async Task ValidateAndroidConfigTab()
        {
            await using WebApplication app = CreateConfigControllerTestApp();
            await app.StartAsync();
            try
            {
                using HttpClient client = new() { BaseAddress = new Uri(BoundAddress(app)) };
                foreach (string package in new[] { "com.kurogame.punishing.grayraven.jp", "com.herogame.gplay.punishing.grayraven.jp" })
                {
                    using HttpResponseMessage response = await client.GetAsync($"/prod/client/config/{package}/4.9.1/android/config.tab");
                    AssertEqual(HttpStatusCode.OK, response.StatusCode, $"{package} android config.tab status");
                    string body = await response.Content.ReadAsStringAsync();
                    if (!body.Contains("/api/Login/Login-jp-android", StringComparison.Ordinal))
                        throw new InvalidDataException($"{package} android config.tab does not point at the Android gate.");
                }

                using (HttpResponseMessage unknown = await client.GetAsync("/prod/client/config/com.example.other/4.9.1/android/config.tab"))
                    AssertEqual(HttpStatusCode.NotFound, unknown.StatusCode, "unknown package android config.tab status");
                string standalone = await client.GetStringAsync("/prod/client/config/com.kurogame.punishing.grayraven.jp/4.9.1/standalone/config.tab");
                if (standalone.Contains("-android", StringComparison.Ordinal))
                    throw new InvalidDataException("The PC config.tab must not point at the Android gate.");
            }
            finally
            {
                await app.StopAsync();
            }
        }

        private static async Task ValidateAndroidLocalModeAccounts()
        {
            string? previousMode = Environment.GetEnvironmentVariable("ASCNET_ANDROID_LOCAL_MODE");
            string? previousFallback = Environment.GetEnvironmentVariable("ASCNET_GATE_FALLBACK_USERNAME");
            string suffix = Guid.NewGuid().ToString("N");
            List<Account> accounts = new();
            IMongoCollection<BsonDocument> settings = Common.Common.db.GetCollection<BsonDocument>("android_settings");
            BsonDocument selection = new("_id", "selected_account");
            BsonDocument? previousSelection = settings.Find(selection).FirstOrDefault();
            void Choose(long uid) => settings.UpdateOne(selection, new BsonDocument("$set", new BsonDocument { ["uid"] = uid, ["revision"] = Guid.NewGuid().ToString("D") }),
                new UpdateOptions { IsUpsert = true });
            try
            {
                typeof(AscNet.SDKServer.Controllers.AccountController).GetMethod("ResetRateLimiter", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, null);
                Account first = Account.Create($"android-local-a-{suffix}", "aB12");
                accounts.Add(first);
                Account second = Account.Create($"android-local-b-{suffix}", "パス123");
                accounts.Add(second);
                Player firstPlayer = Player.FromPlayerId(first.Uid);
                Player secondPlayer = Player.FromPlayerId(second.Uid);
                Environment.SetEnvironmentVariable("ASCNET_GATE_FALLBACK_USERNAME", first.Username);

                await using WebApplication app = CreateGateLoginTestApp();
                await app.StartAsync();
                try
                {
                    using HttpClient client = new() { BaseAddress = new Uri(BoundAddress(app)) };
                    Environment.SetEnvironmentVariable("ASCNET_ANDROID_LOCAL_MODE", "1");
                    Choose(second.Uid);
                    await AssertGateLoginCode(client, 1, $"unknown-{suffix}", 0, "Android gate uses the chosen account",
                        secondPlayer.Token, "/api/Login/Login-jp-android");
                    await AssertGateLoginCode(client, 1, first.Token, 0, "Android gate prefers the chosen account over a valid token",
                        secondPlayer.Token, "/api/Login/Login-jp-android");
                    await AssertGateLoginCode(client, 1, $"unknown-{suffix}", 0, "PC gate ignores the chosen account",
                        firstPlayer.Token, "/api/Login/Login");

                    Choose(first.Uid);
                    await AssertGateLoginCode(client, 1, $"unknown-{suffix}", 0, "Android gate follows a new choice without a restart",
                        firstPlayer.Token, "/api/Login/Login-jp-android");

                    // Turning local mode off also turns the choice off.
                    Choose(second.Uid);
                    Environment.SetEnvironmentVariable("ASCNET_ANDROID_LOCAL_MODE", null);
                    await AssertGateLoginCode(client, 1, $"unknown-{suffix}", 0, "Android gate without local mode",
                        firstPlayer.Token, "/api/Login/Login-jp-android");
                }
                finally
                {
                    await app.StopAsync();
                }

                Environment.SetEnvironmentVariable("ASCNET_ANDROID_LOCAL_MODE", "1");
                Choose(first.Uid);
                await using (WebApplication gate = CreateGateLoginTestApp())
                {
                    await gate.StartAsync();
                    try
                    {
                        using HttpClient gateClient = new() { BaseAddress = new Uri(BoundAddress(gate)) };
                        await AssertGateLoginCode(gateClient, 1, "invalid", 13, "CN Android gate rejects unknown token", gatePath: "/api/Login/Login-cn-android");
                        await AssertGateLoginCode(gateClient, 1, first.Token, 0, "CN Android gate accepts authenticated token", firstPlayer.Token, "/api/Login/Login-cn-android");
                        await AssertGateLoginCode(gateClient, 1, first.Token, 0, "CN PC gate retains account token login", firstPlayer.Token, "/api/Login/Login-cn");
                    }
                    finally { await gate.StopAsync(); }
                }
                await using (WebApplication sdk = CreateKuroSdkTestApp())
                {
                    await sdk.StartAsync();
                    try
                    {
                        using HttpClient sdkClient = new() { BaseAddress = new Uri(BoundAddress(sdk)) };
                        async Task<JObject> CallCn(string path, string key, string value)
                        {
                            using FormUrlEncodedContent form = new(new Dictionary<string, string> { ["os"] = "AND", ["pkg"] = "com.kurogame.haru.hero", [key] = value });
                            using HttpResponseMessage response = await sdkClient.PostAsync(path, form);
                            response.EnsureSuccessStatusCode();
                            return JObject.Parse(await response.Content.ReadAsStringAsync());
                        }
                        AssertEqual(0, (await CallCn("/sdkcom/v2/auth/getToken.lg", "code", first.Token))["code"]!.Value<int>(), "CN authenticated token exchange preserved");
                        AssertEqual(-1, (await CallCn("/sdkcom/v2/auth/getToken.lg", "code", "invalid"))["code"]!.Value<int>(), "CN invalid token rejected");
                        AssertEqual(0, (await CallCn("/sdkcom/v2/login/auto.lg", "token", first.Token))["code"]!.Value<int>(), "CN authenticated auto login preserved");
                        AssertEqual(0, (await CallCn("/sdkcom/v2/login/auto.lg", "token", $"0.{first.Token}.123"))["code"]!.Value<int>(), "CN wrapped auto login preserved");
                        AssertEqual(-1, (await CallCn("/sdkcom/v2/login/auto.lg", "token", $"0.{first.Token}.invalid"))["code"]!.Value<int>(), "CN invalid wrapped auto token rejected");
                        using (FormUrlEncodedContent bothTokens = new(new Dictionary<string, string> { ["os"] = "AND", ["pkg"] = "com.kurogame.haru.hero", ["autoToken"] = $"0.{first.Token}.123", ["token"] = "invalid" }))
                        using (HttpResponseMessage bothResponse = await sdkClient.PostAsync("/sdkcom/v2/login/auto.lg", bothTokens))
                            AssertEqual(0, JObject.Parse(await bothResponse.Content.ReadAsStringAsync())["code"]!.Value<int>(), "CN autoToken has priority over token");
                        using (FormUrlEncodedContent invalidPriority = new(new Dictionary<string, string> { ["os"] = "AND", ["pkg"] = "com.kurogame.haru.hero", ["autoToken"] = "invalid", ["token"] = first.Token }))
                        using (HttpResponseMessage invalidPriorityResponse = await sdkClient.PostAsync("/sdkcom/v2/login/auto.lg", invalidPriority))
                            AssertEqual(-1, JObject.Parse(await invalidPriorityResponse.Content.ReadAsStringAsync())["code"]!.Value<int>(), "CN invalid autoToken is not bypassed by token");
                        AssertEqual(-1, (await CallCn("/sdkcom/v2/login/auto.lg", "token", "invalid"))["code"]!.Value<int>(), "CN invalid auto token rejected");
                        foreach (string os in new[] { "Windows", "AND" })
                        {
                            using FormUrlEncodedContent form = new(new Dictionary<string, string> { ["os"] = os, ["pkg"] = "com.kurogame.haru.hero", ["loginName"] = first.Username, ["password"] = os == "Windows" ? "aB12" : "IxYU==Mg" });
                            using HttpResponseMessage login = await sdkClient.PostAsync("/sdkcom/v2/login/accLogin.lg", form);
                            AssertEqual(0, JObject.Parse(await login.Content.ReadAsStringAsync())["code"]!.Value<int>(), $"CN {os} account login scope");
                        }

                        Type controller = Type.GetType("AscNet.SDKServer.Controllers.KuroSdkController, AscNet.SDKServer", throwOnError: true)!;
                        System.Reflection.FieldInfo clockField = controller.GetField("AndroidGrantClock", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
                        object? previousClock = clockField.GetValue(null);
                        long clock = 100_000;
                        clockField.SetValue(null, (Func<long>)(() => clock));
                        void ResetLimiter() => typeof(AscNet.SDKServer.Controllers.AccountController).GetMethod("ResetRateLimiter", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, null);
                        try
                        {
                            await using WebApplication strictGate = CreateGateLoginTestApp();
                            await strictGate.StartAsync();
                            try
                            {
                                using HttpClient gateClient = new() { BaseAddress = new Uri(BoundAddress(strictGate)) };
                                foreach ((string region, string package) in new[] {
                                    ("en", "com.kurogame.gplay.punishing.grayraven.en"), ("jp", "com.herogame.gplay.punishing.grayraven.jp"),
                                    ("tw", "com.herogame.gplay.punishing.grayraven.tw"), ("kr", "com.herogame.gplay.punishing.grayraven.kr"),
                                    ("cn", "com.kurogame.haru.hero") })
                                {
                                    ResetLimiter();
                                    Choose(first.Uid);
                                    async Task<JObject> Request(string path, Dictionary<string, string> extra)
                                    {
                                        Dictionary<string, string> fields = new(extra) { ["os"] = region == "cn" ? "AND" : "Android", ["pkg"] = package };
                                        using FormUrlEncodedContent form = new(fields);
                                        using HttpResponseMessage response = await sdkClient.PostAsync(path, form);
                                        response.EnsureSuccessStatusCode();
                                        return JObject.Parse(await response.Content.ReadAsStringAsync());
                                    }
                                    string loginPath = region == "cn" ? "/sdkcom/v2/login/accLogin.lg" : "/sdkcom/v2/login/emailPwd.lg";
                                    string nameKey = region == "cn" ? "loginName" : "email";
                                    Dictionary<string, string> password = new() { [nameKey] = first.Username, ["password"] = "IxYU==Mg" };
                                    AssertEqual(-1, (await Request(loginPath, new() { [nameKey] = first.Username, ["password"] = "Jvd3c=bm" }))["code"]!.Value<int>(), $"{region} wrong password rejected");
                                    AssertEqual(-1, (await Request(loginPath, new() { [nameKey] = "missing-" + suffix, ["password"] = "IxYU==Mg" }))["code"]!.Value<int>(), $"{region} unknown account rejected");
                                    AssertEqual(-1, (await Request(loginPath, new() { [nameKey] = first.Username, ["password"] = "%%%" }))["code"]!.Value<int>(), $"{region} malformed password rejected");
                                    JObject login = await Request(loginPath, password);
                                    AssertEqual(0, login["code"]!.Value<int>(), $"{region} authenticated login");
                                    string code = login["data"]!["code"]!.Value<string>()!;
                                    string auto = login["data"]!["autoToken"]!.Value<string>()!;
                                    if (code == auto || code == first.Token || auto == first.Token) throw new InvalidDataException("SDK credentials must be separately scoped");
                                    JObject exchange = await Request("/sdkcom/v2/auth/getToken.lg", new() { ["code"] = code });
                                    AssertEqual(0, exchange["code"]!.Value<int>(), $"{region} code exchange");
                                    string access = exchange["data"]!["access_token"]!.Value<string>()!;
                                    if (access == code || access == auto) throw new InvalidDataException("SDK access token must be separately scoped");
                                    AssertEqual(-1, (await Request("/sdkcom/v2/auth/getToken.lg", new() { ["code"] = code }))["code"]!.Value<int>(), "Code replay denied");
                                    AssertEqual(-1, (await Request("/sdkcom/v2/auth/getToken.lg", new() { ["code"] = auto }))["code"]!.Value<int>(), "Auto token rejected as authorization code");
                                    string gatePath = $"/api/Login/Login-{region}-android";
                                    await AssertGateLoginCode(gateClient, (int)first.Uid, access, 0, "strict Android gate accepts access", firstPlayer.Token, gatePath);
                                    await AssertGateLoginCode(gateClient, (int)first.Uid, auto, region == "cn" ? 13 : 0, "Android gate auto token behavior", region == "cn" ? null : firstPlayer.Token, gatePath);
                                    await AssertGateLoginCode(gateClient, (int)first.Uid, first.Token, 0, "Android gate accepts account token", firstPlayer.Token, gatePath);
                                    string preferred = region == "cn" ? "autoToken" : "token";
                                    string secondary = region == "cn" ? "token" : "autoToken";
                                    AssertEqual(-1, (await Request("/sdkcom/v2/login/auto.lg", new() { [preferred] = "invalid", [secondary] = auto }))["code"]!.Value<int>(), $"{region} invalid preferred auto token is not bypassed");
                                    JObject automatic = await Request("/sdkcom/v2/login/auto.lg", new() { [preferred] = auto, [secondary] = "invalid" });
                                    AssertEqual(0, automatic["code"]!.Value<int>(), "Android auto login");
                                    AssertEqual(-1, (await Request("/sdkcom/v2/login/auto.lg", new() { ["token"] = auto }))["code"]!.Value<int>(), "Auto token replay denied");
                                    Choose(second.Uid);
                                    Choose(first.Uid);
                                    await AssertGateLoginCode(gateClient, (int)first.Uid, access, region == "cn" ? 13 : 0, "Android gate selection behavior", region == "cn" ? null : firstPlayer.Token, gatePath);
                                    AssertEqual(-1, (await Request("/sdkcom/v2/login/auto.lg", new() { ["token"] = automatic["data"]!["autoToken"]!.Value<string>()! }))["code"]!.Value<int>(), "selection change invalidates auto token");
                                }
                                ResetLimiter();
                                await AssertGateLoginCode(gateClient, 1, first.Token, 0, "strict mode preserves CN PC gate", firstPlayer.Token, "/api/Login/Login-cn");
                                await AssertGateLoginCode(gateClient, 1, first.Token, 0, "strict mode accepts authenticated PC gate", firstPlayer.Token, "/api/Login/Login");
                                await AssertGateLoginCode(gateClient, 1, "unknown", 0, "PC gate preserves fallback", firstPlayer.Token, "/api/Login/Login");
                                Choose(first.Uid);
                                async Task<JObject> RequestTw(string path, Dictionary<string, string> extra)
                                {
                                    Dictionary<string, string> fields = new(extra) { ["os"] = "Android", ["pkg"] = "com.herogame.gplay.punishing.grayraven.tw" };
                                    using FormUrlEncodedContent form = new(fields);
                                    using HttpResponseMessage response = await sdkClient.PostAsync(path, form);
                                    response.EnsureSuccessStatusCode();
                                    return JObject.Parse(await response.Content.ReadAsStringAsync());
                                }
                                Dictionary<string, string> validPassword = new() { ["email"] = first.Username, ["password"] = "IxYU==Mg" };
                                JObject expiring = await RequestTw("/sdkcom/v2/login/emailPwd.lg", validPassword);
                                string expiredCode = expiring["data"]!["code"]!.Value<string>()!;
                                clock += 120_001;
                                AssertEqual(-1, (await RequestTw("/sdkcom/v2/auth/getToken.lg", new() { ["code"] = expiredCode }))["code"]!.Value<int>(), "Expired authorization code rejected");
                                JObject fresh = await RequestTw("/sdkcom/v2/login/emailPwd.lg", validPassword);
                                string freshCode = fresh["data"]!["code"]!.Value<string>()!;
                                string freshAuto = fresh["data"]!["autoToken"]!.Value<string>()!;
                                string freshAccess = (await RequestTw("/sdkcom/v2/auth/getToken.lg", new() { ["code"] = freshCode }))["data"]!["access_token"]!.Value<string>()!;
                                clock += 3_600_001;
                                await AssertGateLoginCode(gateClient, (int)first.Uid, freshAccess, 0, "TW gate preserves selected account behavior", firstPlayer.Token, "/api/Login/Login-tw-android");
                                AssertEqual(-1, (await RequestTw("/sdkcom/v2/login/auto.lg", new() { ["token"] = freshAuto }))["code"]!.Value<int>(), "Expired auto token rejected");
                                settings.UpdateOne(selection, new BsonDocument("$unset", new BsonDocument("revision", 1)));
                                ResetLimiter();
                                AssertEqual(0, (await RequestTw("/sdkcom/v2/login/emailPwd.lg", validPassword))["code"]!.Value<int>(), "Legacy selection migration login");
                                BsonDocument migrated = settings.Find(selection).First();
                                if (!migrated.TryGetValue("revision", out BsonValue revision) || !revision.IsString || !Guid.TryParseExact(revision.AsString, "D", out _))
                                    throw new InvalidDataException("Legacy selection revision was not initialized");
                                settings.UpdateOne(selection, new BsonDocument("$set", new BsonDocument("revision", "invalid")));
                                AssertEqual(-1, (await RequestTw("/sdkcom/v2/login/emailPwd.lg", validPassword))["code"]!.Value<int>(), "Invalid selection revision rejected");
                                Choose(first.Uid);
                                long countBefore = Account.collection.CountDocuments(FilterDefinition<Account>.Empty);
                                AssertEqual(-1, (await RequestTw("/sdkcom/v2/login/emailPwd.lg", new() { ["email"] = "unknown-" + suffix, ["password"] = "IxYU==Mg" }))["code"]!.Value<int>(), "Unknown account rejected");
                                AssertEqual(countBefore, Account.collection.CountDocuments(FilterDefinition<Account>.Empty), "Android login does not register accounts");
                                AssertEqual(-1, (await RequestTw("/sdkcom/v2/login/emailPwd.lg", new() { ["email"] = first.Username, ["password"] = "IxYU==Mg", ["padding"] = new string('x', 17_000) }))["code"]!.Value<int>(), "Oversized SDK form rejected");
                                Choose(second.Uid);
                                AssertEqual(0, (await RequestTw("/sdkcom/v2/login/emailPwd.lg", new() { ["email"] = second.Username, ["password"] = "OR44K544IzMT" }))["code"]!.Value<int>(), "Unicode SDK password decoded");
                                AssertEqual(-1, (await RequestTw("/sdkcom/v2/login/emailPwd.lg", validPassword))["code"]!.Value<int>(), "Unselected account rejected");
                                Account.collection.UpdateOne(candidate => candidate.Id == second.Id, Builders<Account>.Update.Set(candidate => candidate.DeletionPending, true));
                                try
                                {
                                    AssertEqual(-1, (await RequestTw("/sdkcom/v2/login/emailPwd.lg", new() { ["email"] = second.Username, ["password"] = "OR44K544IzMT" }))["code"]!.Value<int>(), "Deletion-pending account rejected");
                                }
                                finally { Account.collection.UpdateOne(candidate => candidate.Id == second.Id, Builders<Account>.Update.Set(candidate => candidate.DeletionPending, false)); }
                                Choose(first.Uid);
                                ResetLimiter();
                                for (int i = 0; i < 20; i++)
                                    AssertEqual(-1, (await RequestTw("/sdkcom/v2/login/emailPwd.lg", new() { ["email"] = first.Username, ["password"] = "Jvd3c=bm" }))["code"]!.Value<int>(), "Invalid password rejected");
                                AssertEqual(-1, (await RequestTw("/sdkcom/v2/login/emailPwd.lg", validPassword))["code"]!.Value<int>(), "Android password attempts rate limited");
                                ResetLimiter();
                                JObject afterReset = await RequestTw("/sdkcom/v2/login/emailPwd.lg", validPassword);
                                AssertEqual(0, afterReset["code"]!.Value<int>(), "Android login works after limiter reset");
                                string restartAuto = afterReset["data"]!["autoToken"]!.Value<string>()!;
                                System.Reflection.FieldInfo grantsField = controller.GetField("AndroidGrants", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
                                ((System.Collections.IDictionary)grantsField.GetValue(null)!).Clear();
                                AssertEqual(-1, (await RequestTw("/sdkcom/v2/login/auto.lg", new() { ["token"] = restartAuto }))["code"]!.Value<int>(), "Restarted server requires login again");
                            }
                            finally { await strictGate.StopAsync(); }
                        }
                        finally
                        {
                            clockField.SetValue(null, previousClock);
                            ResetLimiter();
                        }
                    }
                    finally { await sdk.StopAsync(); }
                }
            }
            finally
            {
                if (previousSelection is null)
                    settings.DeleteOne(selection);
                else
                    settings.ReplaceOne(selection, previousSelection, new ReplaceOptions { IsUpsert = true });
                foreach (Account account in accounts)
                {
                    Player.collection.DeleteOne(player => player.PlayerData.Id == account.Uid);
                    Account.collection.DeleteOne(candidate => candidate.Id == account.Id);
                }

                Environment.SetEnvironmentVariable("ASCNET_ANDROID_LOCAL_MODE", previousMode);
                Environment.SetEnvironmentVariable("ASCNET_GATE_FALLBACK_USERNAME", previousFallback);
            }
        }
    }
}
