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
            void Choose(long uid) => settings.UpdateOne(selection, new BsonDocument("$set", new BsonDocument("uid", uid)),
                new UpdateOptions { IsUpsert = true });
            try
            {
                Account first = Account.Create($"android-local-a-{suffix}", suffix);
                accounts.Add(first);
                Account second = Account.Create($"android-local-b-{suffix}", suffix);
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
