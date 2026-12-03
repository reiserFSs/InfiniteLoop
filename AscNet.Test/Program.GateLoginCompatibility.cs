using AscNet.Common.Database;
using AscNet.Common.Util;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using Newtonsoft.Json.Linq;
using System.Net;

namespace AscNet.Test
{
    internal partial class Program
    {
        private static async Task ValidateGateLoginCompatibility()
        {
            string? previousFallbackUsername = Environment.GetEnvironmentVariable("ASCNET_GATE_FALLBACK_USERNAME");
            Account? account = null;

            try
            {
                Environment.SetEnvironmentVariable("ASCNET_GATE_FALLBACK_USERNAME", null);
                string suffix = Guid.NewGuid().ToString("N");
                account = Account.Create($"gate-login-compat-{suffix}", suffix);
                Player player = Player.FromPlayerId(account.Uid);

                await using WebApplication app = CreateGateLoginTestApp();
                await app.StartAsync();
                try
                {
                    using HttpClient client = new() { BaseAddress = new Uri(BoundAddress(app)) };
                    await AssertGateLoginCode(client, account.Uid, $"unknown-external-token-{suffix}", 13, "unknown external token");
                    await AssertGateLoginCode(client, account.Uid, account.Token, 0, "local account token", player.Token);
                    // Each regional package's gate tells the game server which region's tables the client has.
                    AssertEqual("en", ClientRegions.Recall(player.Token), "plain gate remembers EN");
                    using (HttpResponseMessage twGate = await client.GetAsync($"/api/Login/Login-tw?loginType=0&userId={account.Uid}&token={Uri.EscapeDataString(account.Token)}"))
                        AssertEqual(HttpStatusCode.OK, twGate.StatusCode, "TW gate status");
                    AssertEqual("tw", ClientRegions.Recall(player.Token), "TW gate remembers its region");
                    using (HttpResponseMessage twAndroidGate = await client.GetAsync($"/api/Login/Login-tw-android?loginType=0&userId={account.Uid}&token={Uri.EscapeDataString(account.Token)}"))
                    {
                        AssertEqual(HttpStatusCode.OK, twAndroidGate.StatusCode, "TW Android gate status");
                        JObject twAndroidBody = JObject.Parse(await twAndroidGate.Content.ReadAsStringAsync());
                        AssertEqual(0, twAndroidBody.Value<long>("code"), "TW Android gate code");
                        AssertEqual(player.Token, twAndroidBody.Value<string>("token"), "TW Android gate player token");
                    }
                    AssertEqual("tw", ClientRegions.Recall(player.Token), "TW Android gate remembers its region");
                    AssertEqual(true, ClientRegions.IsAndroid(player.Token), "TW Android gate remembers Android profile");
                    foreach (string androidRegion in new[] { "en", "kr", "jp", "cn" })
                    {
                        using HttpResponseMessage regionalAndroidGate = await client.GetAsync($"/api/Login/Login-{androidRegion}-android?loginType=0&userId={account.Uid}&token={Uri.EscapeDataString(account.Token)}");
                        AssertEqual(HttpStatusCode.OK, regionalAndroidGate.StatusCode, $"{androidRegion} Android gate status");
                        JObject regionalAndroidBody = JObject.Parse(await regionalAndroidGate.Content.ReadAsStringAsync());
                        AssertEqual(0, regionalAndroidBody.Value<long>("code"), $"{androidRegion} Android gate code");
                        AssertEqual(player.Token, regionalAndroidBody.Value<string>("token"), $"{androidRegion} Android gate player token");
                        AssertEqual(androidRegion, ClientRegions.Recall(player.Token), $"{androidRegion} Android gate remembers its region");
                        AssertEqual(true, ClientRegions.IsAndroid(player.Token), $"{androidRegion} Android gate remembers Android profile");
                    }

                    Environment.SetEnvironmentVariable("ASCNET_GATE_FALLBACK_USERNAME", account.Username);
                    await AssertGateLoginCode(client, account.Uid, $"unknown-{suffix}", 0, "PC fallback", player.Token);
                    string fallbackUsername = $"gate-login-android-{suffix}";
                    Environment.SetEnvironmentVariable("ASCNET_GATE_FALLBACK_USERNAME", fallbackUsername);
                    async Task<string> LoginAndroid(int userId)
                    {
                        using HttpResponseMessage response = await client.GetAsync($"/api/Login/Login-jp-android?loginType=0&userId={userId}&token=unknown-{suffix}");
                        AssertEqual(HttpStatusCode.OK, response.StatusCode, "Android gate status");
                        JObject gate = JObject.Parse(await response.Content.ReadAsStringAsync());
                        AssertEqual(0, gate.Value<int>("code"), "Android fallback gate code");
                        return gate.Value<string>("token") ?? throw new InvalidOperationException("Android gate token missing");
                    }

                    string firstAndroidToken = await LoginAndroid(101);
                    string secondAndroidToken = await LoginAndroid(202);
                    if (firstAndroidToken == secondAndroidToken)
                        throw new InvalidOperationException("Android fallback users unexpectedly shared a player token.");
                    foreach (int userId in new[] { 101, 202 })
                    {
                        Account androidAccount = Account.FromUsername($"{fallbackUsername}-android-{userId}")
                            ?? throw new InvalidOperationException("Android fallback account was not created.");
                        Player.collection.DeleteOne(player => player.PlayerData.Id == androidAccount.Uid);
                        Account.collection.DeleteOne(candidate => candidate.Id == androidAccount.Id);
                    }

                }
                finally
                {
                    await app.StopAsync();
                }
            }
            finally
            {
                if (account is not null)
                {
                    Player.collection.DeleteOne(player => player.PlayerData.Id == account.Uid);
                    Account.collection.DeleteOne(candidate => candidate.Id == account.Id);
                }

                Environment.SetEnvironmentVariable("ASCNET_GATE_FALLBACK_USERNAME", previousFallbackUsername);
            }
        }

        private static WebApplication CreateGateLoginTestApp()
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = ["--urls", "http://127.0.0.1:0"]
            });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            WebApplication app = builder.Build();
            AscNet.SDKServer.Controllers.AccountController.Register(app);
            return app;
        }

        private static async Task AssertGateLoginCode(HttpClient client, long userId, string token, long expectedCode, string name,
            string? expectedPlayerToken = null, string gatePath = "/api/Login/Login")
        {
            string endpoint = $"{gatePath}?loginType=0&userId={userId}&token={Uri.EscapeDataString(token)}";
            using HttpResponseMessage response = await client.GetAsync(endpoint);
            string body = await response.Content.ReadAsStringAsync();
            if (response.StatusCode != HttpStatusCode.OK)
                throw new InvalidDataException($"Gate login {name}: expected HTTP 200, got {(int)response.StatusCode} {response.StatusCode}. Body: {body}");

            JObject gate = JObject.Parse(body);
            AssertEqual(expectedCode, gate.Value<long>("code"), $"Gate login {name} code");
            if (expectedPlayerToken is not null)
                AssertEqual(expectedPlayerToken, gate.Value<string>("token"), $"Gate login {name} player token");
        }
    }
}
