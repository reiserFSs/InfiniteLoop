using AscNet.Common.Util;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.GameServer.Game;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AscNet.Test
{
    internal partial class Program
    {
        /// <summary>
        /// <c>--dbtool-demo-seed</c>: fills the configured database with a few players of realistic shape, made through the
        /// server's own build steps, so the database tool can be opened and looked at (screenshots, manual checks). It only
        /// adds players whose uid is not there yet and never removes anything.
        /// </summary>
        private static void SeedDbToolDemo()
        {
            IMongoDatabase db = AscNet.Common.Common.db;
            (long Uid, string Account, string Name, long Level, bool Built)[] people =
            [
                (10001, "oracle", "オラクル", 82, true),
                (10002, "lucia-main", "Lucia", 64, true),
                (10003, "alt-account", "サブ垢", 23, false),
                (10004, "newcomer", "", 1, false),
            ];
            foreach (var p in people)
            {
                if (db.GetCollection<BsonDocument>("accounts").CountDocuments(new BsonDocument("uid", p.Uid)) > 0)
                    continue;
                db.GetCollection<BsonDocument>("accounts").InsertOne(new BsonDocument { { "_id", ObjectId.GenerateNewId() }, { "uid", p.Uid }, { "username", p.Account },
                    // As a real sign-up stores them: a password hash, and the sign-in token the player document carries.
                    { "password", PasswordHasher.Hash("demo-" + p.Uid) }, { "token", $"draw-compat-{p.Uid}" } });
                if (p.Name.Length == 0)
                    continue; // signed up, never entered the game
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                AscNet.Common.Database.Player player = CreateDrawCompatibilityPlayer(p.Uid);
                player.PlayerData.Name = p.Name;
                player.PlayerData.Level = p.Level;
                player.PlayerData.HonorLevel = p.Level >= 80 ? 12 : 0;
                player.PlayerData.Sign = p.Built ? "灰鴉、出撃準備よし" : "";
                AscNet.Common.Database.Player.collection.InsertOne(player);
                db.GetCollection<BsonDocument>("players").UpdateOne(new BsonDocument("player_data._id", p.Uid),
                    new BsonDocument("$set", new BsonDocument { { "player_data.CreateTime", now - 86400L * 120 }, { "player_data.LastLoginTime", now - 3600L * (p.Uid % 7 + 1) } }));
                AscNet.Common.Database.Character.collection.InsertOne(CreateDrawCompatibilityCharacter(p.Uid));
                AscNet.Common.Database.Inventory.collection.InsertOne(CreateDrawCompatibilityInventory(p.Uid,
                    [new Item { Id = AscNet.Common.Database.Inventory.Coin, Count = 1_250_000 }, new Item { Id = AscNet.Common.Database.Inventory.FreeGem, Count = 3200 },
                     new Item { Id = AscNet.Common.Database.Inventory.ActionPoint, Count = 160 }]));
                Stage.FromUid(p.Uid).Save();
                if (p.Built)
                {
                    OfflinePlayerBuild.AddAllCharacters(p.Uid);
                    OfflinePlayerBuild.AddAllEquips(p.Uid);
                    OfflinePlayerBuild.MaxCharacters(p.Uid, null);
                    OfflineGrants.AddItems(p.Uid, [(AscNet.Common.Database.Inventory.SkillPoint, 4000), (AscNet.Common.Database.Inventory.BaseEquipCoin, 120)]);
                    OfflineGrants.SendMail(p.Uid, "Cradle", "ようこそ", "サーバーへようこそ。報酬を受け取ってください。", 30,
                        [(AscNet.Common.Database.Inventory.FreeGem, 500), (AscNet.Common.Database.Inventory.Coin, 100000)]);
                    OfflineGrants.Unlock(p.Uid, "medal", null, 1);
                }
                else
                {
                    OfflinePlayerBuild.AddAllItems(p.Uid);
                }
                Console.WriteLine($"Seeded uid {p.Uid} ({p.Name}).");
            }
            Console.WriteLine("Database tool demo data ready.");
        }
    }
}
