using System.Reflection;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.GameServer.Handlers;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using ClientShop = AscNet.Common.MsgPack.GetShopInfoResponse.GetShopInfoResponseClientShop;

namespace AscNet.Test;

internal partial class Program
{
    private static void ValidateShopRefreshCompatibility()
    {
        using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForShopCompatibility();
        var savedPlayers = DispatchProxy.Create<MongoDB.Driver.IMongoCollection<Player>, RecordingMongoCollectionProxy<Player>>();
        var playerSaves = (RecordingMongoCollectionProxy<Player>)(object)savedPlayers;
        MongoCollectionOverride.SetStaticField(MongoCollectionOverride.RequiredCollectionField(typeof(Player)), savedPlayers);
        const long playerId = 99_164;
        Player player = CreateDrawCompatibilityPlayer(playerId);
        Inventory inventory = CreateDrawCompatibilityInventory(playerId, [new Item { Id = Inventory.Coin, Count = 1000 }]);
        using LoopbackSessionHarness harness = new(CreateDrawCompatibilityCharacter(playerId), player, inventory, "shop-refresh");
        harness.Session.stage = CreateLoginAccountCompatibilityStage(playerId);
        int packetId = 49_200;
        RefreshShopResponse Refresh(uint id)
        {
            InvokeRegisteredRequestHandler(nameof(RefreshShopRequest), harness.Session, ++packetId, new RefreshShopRequest { Id = id });
            return (RefreshShopResponse)ReadResponsePayload(harness, packetId, nameof(RefreshShopResponse), "manual refresh", typeof(RefreshShopResponse), maxPacketsToRead: 64);
        }
        AssertEqual(20030018, Refresh(1).Code, "real nonrefreshable catalog rejected");
        AssertEqual(20030007, Refresh(uint.MaxValue).Code, "unknown catalog rejected");
        Type module = typeof(RefreshShopRequest).Assembly.GetType("AscNet.GameServer.Handlers.ShopModule")!;
        object Field(string name) => module.GetField(name, BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var catalogs = ((Lazy<Dictionary<uint, ClientShop>>)Field("RetailShopSnapshot")).Value;
        var rules = (Dictionary<uint, (int ClockId, bool ResetManualTimes)>)Field("ShopRefreshRules");
        var resetGoods = (HashSet<uint>)Field("ShopResetGoods");
        uint[] ids = [1_900_001, 1_900_002];
        try
        {
            for (int index = 0; index < ids.Length; index++)
            {
                uint id = ids[index];
                catalogs[id] = new ClientShop
                {
                    Id = id, Name = "test-only refresh", ManualResetTimesLimit = index + 1,
                    RefreshCostId = Inventory.Coin, RefreshCostCount = (index + 1) * 10,
                    GoodsList = [new() { Id = id, BuyTimesLimit = 5, RewardGoods = new() { TemplateId = (uint)Inventory.Coin, Count = 1, RewardType = 1 } },
                        new() { Id = id + 10, BuyTimesLimit = 5, RewardGoods = new() { TemplateId = (uint)Inventory.Coin, Count = 1, RewardType = 1 } }]
                };
                rules[id] = (10001, true);
                resetGoods.Add(id);
                player.ShopBuyTimes[id] = 3;
                player.ShopBuyTimes[id + 10] = 2;
            }
            RefreshShopResponse first = Refresh(ids[0]);
            AssertEqual(0, first.Code, "refresh succeeds");
            AssertEqual(990L, inventory.Items.Single(item => item.Id == Inventory.Coin).Count, "refresh debits catalog cost");
            AssertEqual(0, first.ClientShop!.GoodsList.Single(goods => goods.Id == ids[0]).TotalBuyTimes, "refresh resets eligible goods");
            AssertEqual(2, first.ClientShop.GoodsList.Single(goods => goods.Id == ids[0] + 10).TotalBuyTimes, "refresh preserves nonrefreshable goods");
            AssertEqual(1, first.ClientShop.ManualRefreshTimes, "response includes new counter");
            AssertEqual(20030010, Refresh(ids[0]).Code, "retry consumes no cost when limit reached");
            AssertEqual(990L, inventory.Items.Single(item => item.Id == Inventory.Coin).Count, "limit failure preserves currency");
            Player reloaded = BsonSerializer.Deserialize<Player>(playerSaves.LastSuccessfulReplacementBson
                ?? throw new InvalidDataException("Manual refresh did not save player state."));
            AssertEqual(1, reloaded.ShopManualRefreshTimes[ids[0]], "refresh counter survives BSON reload");
            harness.Session.player = reloaded;
            player = reloaded;
            AssertEqual(20030010, Refresh(ids[0]).Code, "reloaded limit enforced");
            player.ShopManualRefreshPeriods[ids[0]] = 0;
            player.ShopBuyTimes[ids[0]] = 4;
            AssertEqual(0, Refresh(ids[0]).Code, "clock boundary restores refresh allowance");
            AssertEqual(1, player.ShopManualRefreshTimes[ids[0]], "boundary resets then increments counter");
            inventory.Items.Single(item => item.Id == Inventory.Coin).Count = 0;
            AssertEqual(20012004, Refresh(ids[1]).Code, "insufficient currency rejected");
            AssertEqual(3, player.ShopBuyTimes[ids[1]], "currency failure preserves counts");
            inventory.Items.Single(item => item.Id == Inventory.Coin).Count = 100;
            AssertEqual(0, Refresh(ids[1]).Code, "second catalog refresh succeeds");
            AssertEqual(80L, inventory.Items.Single(item => item.Id == Inventory.Coin).Count, "second catalog uses distinct cost");
            AssertEqual(0, Refresh(ids[1]).Code, "second catalog permits second refresh");
            AssertEqual(20030010, Refresh(ids[1]).Code, "second catalog own limit enforced");
            HashSet<uint> ReadShardShopBaseIds()
            {
                InvokeRegisteredRequestHandler(nameof(GetShopBaseInfoRequest), harness.Session, ++packetId, new GetShopBaseInfoRequest());
                GetShopBaseInfoResponse resp = ReadResponsePayload<GetShopBaseInfoResponse>(harness, packetId, nameof(GetShopBaseInfoResponse), "shop base metadata");
                AssertEqual(true, resp.ShopBaseInfoList.Any(row => Convert.ToInt32(row["Type"]) == 101), "dorm catalog tabs advertised");
                HashSet<uint> idsSet = [];
                foreach (dynamic row in resp.ShopBaseInfoList)
                    if (Convert.ToInt32(row["SecondType"]) == 500)
                        idsSet.Add(Convert.ToUInt32(row["Id"]));
                return idsSet;
            }
            AssertEqual(0, ReadShardShopBaseIds().Count, "shard shop tabs hidden before any SSS+ construct");

            // Condition 601 (B-rank+ SSS+) unlocks 601 only; 602/603 (base-S SSS+) stay hidden and return ShopManagerShopUnOpen (20030003).
            harness.Session.character.Characters.Add(new CharacterData { Id = 1021001, Quality = 6 });
            HashSet<uint> bRankShardTabs = ReadShardShopBaseIds();
            AssertEqual((true, false, false), (bRankShardTabs.Contains(601u), bRankShardTabs.Contains(602u), bRankShardTabs.Contains(603u)),
                "SSS+ B-rank unlocks shop 601 only, not 602/603");
            InvokeRegisteredRequestHandler(nameof(GetShopInfoRequest), harness.Session, ++packetId, new GetShopInfoRequest { Id = 602 });
            GetShopInfoResponse locked602 = ReadResponsePayload<GetShopInfoResponse>(harness, packetId, nameof(GetShopInfoResponse), "locked 602");
            InvokeRegisteredRequestHandler(nameof(GetShopInfoRequest), harness.Session, ++packetId, new GetShopInfoRequest { Id = 603 });
            GetShopInfoResponse locked603 = ReadResponsePayload<GetShopInfoResponse>(harness, packetId, nameof(GetShopInfoResponse), "locked 603");
            AssertEqual((20030003, 20030003), (locked602.Code, locked603.Code), "shard shops 602 and 603 reject GetShopInfo before SSS+ base-S");

            // Add SSS+ base-S (1021003): 601/602/603 all advertise and load.
            harness.Session.character.Characters.Add(new CharacterData { Id = 1021003, Quality = 6 });
            HashSet<uint> shardShopIds = ReadShardShopBaseIds();
            AssertEqual(true, shardShopIds.Contains(601u) && shardShopIds.Contains(602u) && shardShopIds.Contains(603u), "shard shop advertises A-rank, S-rank, and Uniframe tabs");

            // Shard Shop policy tabs 602 (item 35) and 603 (item 48): distinct currencies, non-collab shards, condition 11107 gate, and purchase deduction.
            InvokeRegisteredRequestHandler(nameof(GetShopInfoRequest), harness.Session, ++packetId, new GetShopInfoRequest { Id = 602 });
            GetShopInfoResponse shop602 = ReadResponsePayload<GetShopInfoResponse>(harness, packetId, nameof(GetShopInfoResponse), "S-rank shard shop");
            InvokeRegisteredRequestHandler(nameof(GetShopInfoRequest), harness.Session, ++packetId, new GetShopInfoRequest { Id = 603 });
            GetShopInfoResponse shop603 = ReadResponsePayload<GetShopInfoResponse>(harness, packetId, nameof(GetShopInfoResponse), "Uniframe shard shop");
            AssertEqual((0, 0), (shop602.Code, shop603.Code), "shard shops 602 and 603 load");
            AssertEqual((35, 48), (shop602.ClientShop.ShowIds[0], shop603.ClientShop.ShowIds[0]), "shard shops use distinct currencies 35 and 48");
            AssertEqual((602, 603), (shop602.ClientShop.ConditionIds[0], shop603.ClientShop.ConditionIds[0]), "shard shops carry conditions 602 and 603");
            var mem602 = shop602.ClientShop.GoodsList.Single(g => g.RewardGoods.TemplateId == 29);
            var mem603 = shop603.ClientShop.GoodsList.Single(g => g.RewardGoods.TemplateId == 29);
            AssertEqual((0, 2u, 0, 2u), (mem602.BuyTimesLimit, mem602.ConsumeList[0].Count, mem603.BuyTimesLimit, mem603.ConsumeList[0].Count), "unlimited 6* memory shard offer in 602 and 603");
            AssertEqual(false, shop602.ClientShop.GoodsList.Any(g => g.RewardGoods.TemplateId is 540 or 582 or 595), "collab shards excluded from 602");
            var sShardGoods = shop602.ClientShop.GoodsList.First(g => g.RewardGoods.TemplateId != 29);
            var uShardGoods = shop603.ClientShop.GoodsList.First(g => g.RewardGoods.TemplateId != 29);
            AssertEqual((15u, 350, 15u, 350), (sShardGoods.ConsumeList[0].Count, sShardGoods.BuyTimesLimit, uShardGoods.ConsumeList[0].Count, uShardGoods.BuyTimesLimit), "shard shops use 15 material per shard with 350 cap");
            // Condition 602/603 (Type 11107, Params=[1, 6, 3]): rejected with only SSS+ B-rank (1021001), accepted with SSS+ base-S (1021003).
            inventory.Items.Add(new Item { Id = 35, Count = 30 });
            inventory.Items.Add(new Item { Id = 48, Count = 30 });
            CharacterData baseS = harness.Session.character.Characters.Single(c => c.Id == 1021003);
            harness.Session.character.Characters.Remove(baseS);
            InvokeRegisteredRequestHandler(nameof(BuyRequest), harness.Session, ++packetId, new BuyRequest { ShopId = 602, GoodsId = sShardGoods.Id, Count = 1 });
            BuyResponse blocked602 = ReadResponsePayload<BuyResponse>(harness, packetId, nameof(BuyResponse), "602 requires SSS+ base-S");
            InvokeRegisteredRequestHandler(nameof(BuyRequest), harness.Session, ++packetId, new BuyRequest { ShopId = 603, GoodsId = uShardGoods.Id, Count = 1 });
            BuyResponse blocked603 = ReadResponsePayload<BuyResponse>(harness, packetId, nameof(BuyResponse), "603 requires SSS+ base-S");
            AssertEqual((20030003, 20030003), (blocked602.Code, blocked603.Code), "shops 602 and 603 reject purchase with ShopManagerShopUnOpen for only SSS+ B-rank");
            harness.Session.character.Characters.Add(baseS);
            InvokeRegisteredRequestHandler(nameof(BuyRequest), harness.Session, ++packetId, new BuyRequest { ShopId = 602, GoodsId = sShardGoods.Id, Count = 1 });
            BuyResponse bought602 = ReadResponsePayload<BuyResponse>(harness, packetId, nameof(BuyResponse), "602 buy shard", maxPacketsToRead: 64);
            InvokeRegisteredRequestHandler(nameof(BuyRequest), harness.Session, ++packetId, new BuyRequest { ShopId = 603, GoodsId = uShardGoods.Id, Count = 1 });
            BuyResponse bought603 = ReadResponsePayload<BuyResponse>(harness, packetId, nameof(BuyResponse), "603 buy shard", maxPacketsToRead: 64);
            AssertEqual((0, 0), (bought602.Code, bought603.Code), "shops 602 and 603 allow purchase with SSS+ base-S");
            AssertEqual((15L, 15L), (inventory.Items.Single(i => i.Id == 35).Count, inventory.Items.Single(i => i.Id == 48).Count), "shops 602 and 603 deduct 15 material each");
            AssertEqual((1L, 1L), (inventory.Items.Single(i => i.Id == (int)sShardGoods.RewardGoods.TemplateId).Count, inventory.Items.Single(i => i.Id == (int)uShardGoods.RewardGoods.TemplateId).Count), "shops 602 and 603 grant respective shards");
        }
        finally
        {
            foreach (uint id in ids) { catalogs.Remove(id); rules.Remove(id); resetGoods.Remove(id); }
        }
    }
}
