using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.GameServer;
using AscNet.GameServer.Handlers;
using Microsoft.AspNetCore.Builder;
using MessagePack;
using MongoDB.Bson;
using MongoDB.Driver;
using Newtonsoft.Json.Linq;

namespace AscNet.Test
{
    internal partial class Program
    {
        private static async Task ValidateAndroidGateTcpLogin()
        {
            string? previousMode = Environment.GetEnvironmentVariable("ASCNET_ANDROID_LOCAL_MODE");
            var settings = AscNet.Common.Common.db.GetCollection<BsonDocument>("android_settings");
            BsonDocument key = new("_id", "selected_account");
            BsonDocument? previous = settings.Find(key).FirstOrDefault();
            Account? account = null;
            var handlers = new Dictionary<string, RequestPacketHandlerDelegate>(PacketFactory.ReqHandlers);
            try
            {
                Environment.SetEnvironmentVariable("ASCNET_ANDROID_LOCAL_MODE", "1");
                account = Account.Create("gate-tcp-" + Guid.NewGuid().ToString("N"), "aB12");
                settings.ReplaceOne(key, new BsonDocument { ["_id"] = "selected_account", ["uid"] = account.Uid }, new ReplaceOptions { IsUpsert = true });
                PacketFactory.ReqHandlers.Clear();
                PacketFactory.LoadPacketHandlers();
                await using WebApplication gate = CreateGateLoginTestApp();
                await gate.StartAsync();
                try
                {
                    using HttpClient client = new() { BaseAddress = new Uri(BoundAddress(gate)) };
                    foreach (string region in new[] { "jp", "en", "tw", "kr", "cn" })
                    {
                        JObject response = JObject.Parse(await client.GetStringAsync($"/api/Login/Login-{region}-android?loginType=0&userId={account.Uid}&token={account.Token}"));
                        AssertEqual(0, response.Value<int>("code"), $"{region} Android gate login");
                        string token = response.Value<string>("token") ?? throw new InvalidDataException("Missing gate token");
                        using LoopbackSessionHarness harness = new(CreateDrawCompatibilityCharacter(account.Uid), authenticate: false);
                        harness.WriteClientBytes(LoopbackSessionHarness.SerializeClientRequestFrame(nameof(LoginRequest), 137, new LoginRequest { Token = token, DeviceId = "test", ServerBean = "test", ClientVersion = "test", UserId = account.Uid }));
                        LoginResponse login = ReadResponsePayload<LoginResponse>(harness.ReadPacket("Android TCP login"), nameof(LoginResponse));
                        AssertEqual(0, login.Code, $"{region} Android TCP login accepted gate token");
                        AssertEqual(token, login.ReconnectToken, $"{region} Android TCP reconnect token");
                        bool sawLogin = false;
                        bool sawEnd = false;
                        for (int i = 0; i < 400 && !sawEnd; i++)
                        {
                            Packet packet = harness.ReadPacket("Android login push");
                            if (packet.Type != Packet.ContentType.Push) throw new InvalidDataException("Unexpected login packet type");
                            Packet.Push push = MessagePackSerializer.Deserialize<Packet.Push>(packet.Content);
                            if (push.Name == "NotifyLogin")
                            {
                                sawLogin = true;
                                List<string> keys = ReadNotifyLoginKeys(push.Content, out _, out _);
                                AssertEqual(true, keys.Contains("SharePlatformConfigList"), $"{region} Android login payload");
                            }
                            sawEnd = push.Name == "NotifyWheelchairManualActivityUpdate";
                        }
                        AssertEqual(true, sawLogin && sawEnd, $"{region} Android login push stream");
                        harness.WriteClientBytes(LoopbackSessionHarness.SerializeClientRequestFrame(nameof(HeartbeatRequest), 138, new HeartbeatRequest()));
                        for (int i = 0; i < 400; i++)
                        {
                            Packet packet = harness.ReadPacket("Android post-login heartbeat");
                            if (packet.Type == Packet.ContentType.Response)
                            {
                                ReadResponsePayload<HeartbeatResponse>(packet, nameof(HeartbeatResponse));
                                break;
                            }
                            if (i == 399) throw new InvalidDataException("Missing post-login heartbeat");
                        }
                    }
                }
                finally { await gate.StopAsync(); }
            }
            finally
            {
                PacketFactory.ReqHandlers.Clear();
                foreach (var handler in handlers) PacketFactory.ReqHandlers.Add(handler.Key, handler.Value);
                if (previous is null) settings.DeleteOne(key);
                else settings.ReplaceOne(key, previous, new ReplaceOptions { IsUpsert = true });
                if (account is not null)
                {
                    AscNet.Common.Database.Character.collection.DeleteOne(item => item.Uid == account.Uid);
                    AscNet.Common.Database.Inventory.collection.DeleteOne(item => item.Uid == account.Uid);
                    AscNet.Common.Database.Stage.collection.DeleteOne(item => item.Uid == account.Uid);
                    Player.collection.DeleteOne(player => player.PlayerData.Id == account.Uid);
                    Account.collection.DeleteOne(item => item.Id == account.Id);
                }
                Environment.SetEnvironmentVariable("ASCNET_ANDROID_LOCAL_MODE", previousMode);
            }
        }
    }
}
