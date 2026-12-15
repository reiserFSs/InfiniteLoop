using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Game;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.item;
using AscNet.Table.V2.share.pay;
using AscNet.Table.V2.share.reward;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;

namespace AscNet.Test;

internal static partial class Program
{
    private static void ValidateStorePurchases()
    {
        ValidatePurchaseCatalog();
        ValidatePurchaseIconsResolve();
        using MongoCollectionOverride noOpStages = MongoCollectionOverride.InstallNoOpStageCollection(); // login persists Stage rollover
        using MongoCollectionOverride storage = MongoCollectionOverride.InstallForDailySignInCompatibility(
            out RecordingMongoCollectionProxy<Player> players,
            out RecordingMongoCollectionProxy<Character> characters,
            out RecordingMongoCollectionProxy<Inventory> inventories);
        const long uid = 468600;
        Player player = CreateDrawCompatibilityPlayer(uid);
        player.PlayerData.Level = 80;
        Inventory inventory = CreateDrawCompatibilityInventory(uid,
            [new Item { Id = Inventory.HongKa, Count = 2000 }, new Item { Id = Inventory.FreeGem, Count = 2000 }]);
        using LoopbackSessionHarness harness = new(CreateDrawCompatibilityCharacter(uid), player, inventory, "store-purchase");
        harness.Session.stage = CreateLoginAccountCompatibilityStage(uid);
        int packetId = 468600;
        PurchaseResponse Buy(uint id, object? param = null)
        {
            int sequence = packetId++;
            InvokeRegisteredRequestHandler(nameof(PurchaseRequest), harness.Session, sequence,
                new PurchaseRequest { Id = id, Count = 1, DiscountId = -1, UiTypeList = [15],
                    Param = param ?? new Dictionary<string, object> { ["FromMsg"] = 2 } });
            return ReadResponsePayload<PurchaseResponse>(harness, sequence, nameof(PurchaseResponse), "store purchase", maxPacketsToRead: 64);
        }
        PayInitiatedResponse Recharge(string key)
        {
            int sequence = packetId++;
            InvokeRegisteredRequestHandler(nameof(PayInitiatedRequest), harness.Session, sequence,
                new PayInitiatedRequest { Key = key });
            return ReadResponsePayload<PayInitiatedResponse>(harness, sequence, nameof(PayInitiatedResponse), "recharge", maxPacketsToRead: 32);
        }
        PurchaseGetDailyRewardResponse Claim(uint id)
        {
            int sequence = packetId++;
            InvokeRegisteredRequestHandler(nameof(PurchaseGetDailyRewardRequest), harness.Session, sequence,
                new PurchaseGetDailyRewardRequest { Id = id });
            return ReadResponsePayload<PurchaseGetDailyRewardResponse>(harness, sequence, nameof(PurchaseGetDailyRewardResponse), "daily claim", maxPacketsToRead: 32);
        }
        int LoginMonthlyRemaining(uint id)
        {
            var data = (System.Collections.IEnumerable)typeof(PurchaseRequest).Assembly
                .GetType("AscNet.GameServer.Handlers.AccountModule")!
                .GetMethod("BuildPurchaseClientInfoLoginData", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(null, new object[] { player })!;
            var typed = data.Cast<GetPurchaseListResponse.GetPurchaseListResponsePurchaseInfo>().ToList();
            string json = MessagePack.MessagePackSerializer.ConvertToJson(MessagePack.MessagePackSerializer.Serialize(typed));
            var item = Newtonsoft.Json.Linq.JArray.Parse(json).Single(row => row.Value<uint>("Id") == id);
            if (item["BuyLimitRemainDay"] is null) throw new InvalidDataException("Login monthly pass omits BuyLimitRemainDay");
            return item.Value<int>("BuyLimitRemainDay");
        }
        AssertEqual(0, LoginMonthlyRemaining(83028), "login includes zero monthly renewal days before purchase");
        long Balance(int id) => inventory.Items.FirstOrDefault(item => item.Id == id)?.Count ?? 0;
        ItemBuyAssetResponse Exchange(int itemId, int times, int currency = 0)
        {
            int seq = packetId++;
            InvokeRegisteredRequestHandler(nameof(ItemBuyAssetRequest), harness.Session, seq,
                new ItemBuyAssetRequest { ItemId = itemId, Times = times, ConsumeId = currency });
            return ReadResponsePayload<ItemBuyAssetResponse>(harness, seq, nameof(ItemBuyAssetResponse), "asset conversion", maxPacketsToRead: 32);
        }
        inventory.Items.Add(new Item { Id = 2, Count = 100 });
        inventory.Items.Single(i => i.Id == 3).Count = 50;
        AssertEqual(0, Exchange(50002, 120).Code, "omitted currency uses recipe and pooled black cards");
        AssertEqual(0L, Balance(2), "free balance spent first");
        AssertEqual(30L, Balance(3), "remainder deducted from paid balance");
        AssertEqual(120L, Balance(50002), "event tickets granted exactly");
        AssertEqual(0, Exchange(50000, 20, 3).Code, "basic tickets explicit currency");
        AssertEqual(10L, Balance(3), "basic tickets deduct black cards");
        AssertEqual(20012004, Exchange(50000, 11).Code, "insufficient cards reject conversion");
        AssertEqual(20012029, Exchange(50000, 1, 5).Code, "forged currency rejected");
        AssertEqual(20012001, Exchange(50000, -1).Code, "negative conversion rejected");
        AssertEqual(20012004, Exchange(50000, int.MaxValue).Code, "oversized conversion rejected");
        AssertEqual(20L, Balance(50000), "failed conversions grant nothing");
        inventory.Items.Single(i => i.Id == 2).Count = 50;
        inventory.Items.Single(i => i.Id == 3).Count = 0;
        int dormBuy = packetId++;
        InvokeRegisteredRequestHandler(nameof(BuyRequest), harness.Session, dormBuy,
            new BuyRequest { ShopId = 1011001, GoodsId = 801550, Count = 1 });
        var dormResult = ReadResponsePayload<BuyResponse>(harness, dormBuy, nameof(BuyResponse), "dorm black card purchase", maxPacketsToRead: 64);
        AssertEqual(0, dormResult.Code, "dorm furniture accepts pooled black cards");
        AssertEqual(20L, Balance(2), "dorm deducts configured 30 black cards");
        int rejectedDorm = packetId++;
        InvokeRegisteredRequestHandler(nameof(BuyRequest), harness.Session, rejectedDorm,
            new BuyRequest { ShopId = 1011001, GoodsId = 801550, Count = 1 });
        AssertEqual(1, ReadResponsePayload<BuyResponse>(harness, rejectedDorm, nameof(BuyResponse), "unaffordable furniture").Code,
            "dorm rejects insufficient pooled currency");
        AssertEqual(20L, Balance(2), "failed dorm purchase does not debit");
        inventory.Items.Single(i => i.Id == 3).Count = 2000;
        long cardsBeforeResources = Balance(2) + Balance(3);
        AssertEqual(0, Exchange(1, 2).Code, "coin exchange prices every unit at the current tier");
        AssertEqual(2L * 3 * (9915 + 80 * 85), Balance(1), "coin yield follows player level");
        AssertEqual(cardsBeforeResources - 20, Balance(2) + Balance(3), "coin tier-one price applies to both units");
        AssertEqual(0, Exchange(4, 2).Code, "serum exchange prices every unit at the current tier");
        AssertEqual(120L, Balance(4), "serum tier-one yield applies to both units");
        AssertEqual(20012008, Exchange(4, 9).Code, "serum daily purchase cap enforced");
        Dictionary<int, BuyAssetTable> dailyAssets = TableReaderV2.Parse<BuyAssetTable>()
            .Where(row => row.Id is Inventory.Coin or Inventory.ActionPoint)
            .ToDictionary(row => row.Id);
        Item staleCogs = inventory.Items.Single(item => item.Id == Inventory.Coin);
        Item staleSerum = inventory.Items.Single(item => item.Id == Inventory.ActionPoint);
        staleCogs.BuyTimes = dailyAssets[Inventory.Coin].DailyLimit;
        staleSerum.BuyTimes = dailyAssets[Inventory.ActionPoint].DailyLimit;
        staleCogs.TotalBuyTimes = staleCogs.BuyTimes + 7;
        staleSerum.TotalBuyTimes = staleSerum.BuyTimes + 11;
        int cogsLifetimeBuys = staleCogs.TotalBuyTimes, serumLifetimeBuys = staleSerum.TotalBuyTimes;
        long yesterday = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds();
        staleCogs.LastBuyTime = yesterday;
        staleSerum.LastBuyTime = yesterday;
        NotifyLogin nextDayLogin = (NotifyLogin)typeof(PurchaseRequest).Assembly
            .GetType("AscNet.GameServer.Handlers.AccountModule")!
            .GetMethod("BuildNotifyLogin", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic, null, [typeof(AscNet.GameServer.Session)], null)!
            .Invoke(null, [harness.Session])!;
        AssertEqual(0, nextDayLogin.ItemList.Single(item => item.Id == Inventory.Coin).BuyTimes,
            "next-day login resets exhausted Cogs purchases");
        AssertEqual(0, nextDayLogin.ItemList.Single(item => item.Id == Inventory.ActionPoint).BuyTimes,
            "next-day login resets exhausted serum purchases");
        AssertEqual(cogsLifetimeBuys, staleCogs.TotalBuyTimes, "Cogs lifetime purchases survive daily reset");
        AssertEqual(serumLifetimeBuys, staleSerum.TotalBuyTimes, "serum lifetime purchases survive daily reset");
        Inventory persistedDailyReset = BsonSerializer.Deserialize<Inventory>(inventories.LastReplacement!.ToBson());
        AssertEqual(0, persistedDailyReset.Items.Single(item => item.Id == Inventory.Coin).BuyTimes,
            "next-day Cogs reset is persisted before login projection");
        AssertEqual(0, persistedDailyReset.Items.Single(item => item.Id == Inventory.ActionPoint).BuyTimes,
            "next-day serum reset is persisted before login projection");
        AssertEqual(0, Exchange(1, 1).Code, "next-day login enables another Cogs purchase");
        AssertEqual(0, Exchange(4, 1).Code, "next-day login enables another serum purchase");
        AssertEqual(20053031, Buy(90943, new Dictionary<string, object> { ["Unknown"] = 1 }).Code, "unknown metadata rejected");
        AssertEqual(0, Buy(90943).Code, "Store FromMsg permits free daily pack");
        long serum = Balance(90031);
        AssertEqual(20053005, Buy(90943).Code, "daily limit enforced");
        AssertEqual(serum, Balance(90031), "daily repeat never grants");
        player.PurchaseLastBuyTimes[90943] -= 86400;
        AssertEqual(0, Buy(90943).Code, "next day restores daily purchase");
        AssertEqual(serum + 1, Balance(90031), "reset purchase has distinct durable receipt");
        AssertEqual(20053005, Buy(90943).Code, "reset period still limited to one");
        AssertEqual(0, Buy(90289).Code, "weekly supply accepts reset config");
        AssertEqual(20053005, Buy(90289).Code, "weekly supply limit");
        player.PurchaseLastBuyTimes[90289] -= 7 * 86400;
        AssertEqual(0, Buy(90289).Code, "weekly supply resets");
        AssertEqual(0, Buy(19).Code, "monthly reset supply succeeds");
        player.PurchaseLastBuyTimes[19] -= 32 * 86400;
        AssertEqual(0, Buy(19).Code, "monthly reset supply renews");
        AssertEqual(0, Buy(1968).Code, "beginner limited supply grants equipment");
        AssertEqual(20053005, Buy(1968).Code, "limited supply cannot be bought twice");
        long savedRc = Balance(Inventory.HongKa);
        inventory.Items.Single(item => item.Id == Inventory.HongKa).Count = 0;
        AssertEqual(20012004, Buy(25).Code, "insufficient RC rejects store debit");
        inventory.Items.Single(item => item.Id == Inventory.HongKa).Count = savedRc;
        long beforeThreeDay = Balance(Inventory.HongKa);
        AssertEqual(0, Buy(10004).Code, "beginner three-day sign-in purchase succeeds");
        AssertEqual(beforeThreeDay - 12, Balance(Inventory.HongKa), "three-day package price");
        AssertEqual(3, checked((int)(player.PurchaseDailyPasses[10004].EndDay - player.PurchaseDailyPasses[10004].StartDay)), "three-day duration");
        Dictionary<dynamic, dynamic> signPackage = PurchaseCatalog
            .Load(JsonSnapshot.ResolvePath("Configs/client_purchases.json")).Find(10004)!;
        var signInfo = (Dictionary<dynamic, dynamic>)signPackage["PurchaseSignInInfo"];
        int firstRewardId = Convert.ToInt32((object)((List<dynamic>)signInfo["PurchaseSignInRewardInfos"])[0]);
        HashSet<int> firstRewardGoodsIds = TableReaderV2.Parse<RewardTable>()
            .Single(reward => reward.Id == firstRewardId).SubIds.ToHashSet();
        HashSet<int> itemIds = TableReaderV2.Parse<ItemTable>().Select(item => item.Id).ToHashSet();
        RewardGoodsTable firstItemReward = TableReaderV2.Parse<RewardGoodsTable>()
            .Single(reward => firstRewardGoodsIds.Contains(reward.Id) && itemIds.Contains(reward.TemplateId));
        ItemTable firstItemTable = TableReaderV2.Parse<ItemTable>()
            .Single(item => item.Id == firstItemReward.TemplateId);
        Item capacityItem = inventory.Items.FirstOrDefault(item => item.Id == firstItemReward.TemplateId)
            ?? inventory.Do(firstItemReward.TemplateId, 0);
        capacityItem.Count = Inventory.GetMaxCount(firstItemTable) - firstItemReward.Count + 1;
        long capacityBefore = capacityItem.Count;
        long claimDayBefore = player.PurchaseDailyPasses[10004].LastClaimDay;
        int claimReceiptsBefore = inventory.AppliedRewardClaims.Count;
        AssertEqual(20027011, Claim(10004).Code, "daily claim rejects a reward that would exceed item capacity");
        AssertEqual(capacityBefore, capacityItem.Count, "capacity rejection grants no truncated reward");
        AssertEqual(claimDayBefore, player.PurchaseDailyPasses[10004].LastClaimDay,
            "capacity rejection does not consume the daily entitlement");
        AssertEqual(0, player.PurchaseDailyPasses[10004].RewardIndexList.Count,
            "capacity rejection does not advance sign-in progress");
        AssertEqual(claimReceiptsBefore, inventory.AppliedRewardClaims.Count,
            "capacity rejection does not write a reward receipt");
        capacityItem.Count--;
        AssertEqual(0, Claim(10004).Code, "first sign-in reward");
        AssertEqual(Inventory.GetMaxCount(firstItemTable), Balance(firstItemReward.TemplateId),
            "daily claim grants the complete reward after capacity is available");
        AssertEqual(0, Claim(10004).RewardList.Count, "same-day sign-in is idempotent");
        AssertEqual(true, player.PurchaseDailyPasses[10004].RewardIndexList.SequenceEqual(new[] { 1 }), "sign-in index saved");
        var signNotify = new PurchaseDailyNotify();
        typeof(PurchaseRequest).Assembly.GetType("AscNet.GameServer.Handlers.PayModule")!
            .GetMethod("AddSignInNotifications", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(null, new object[] { signNotify, player });
        AssertEqual(1, signNotify.PurchaseSignInInfoList.Count, "active sign-in included at login");
        inventory.Items.Single(item => item.Id == firstItemReward.TemplateId).Count = 0;
        AssertEqual(0, Buy(1969).Code, "monthly companion bundle succeeds");
        AssertEqual(true, player.PurchaseDailyPasses.ContainsKey(83028), "companion bundle activates monthly pass");
        AssertEqual(30, LoginMonthlyRemaining(83028), "login includes purchased monthly renewal days");
        long end = player.PurchaseDailyPasses[83028].EndDay;
        AssertEqual(30L, end - (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 25200) / 86400, "monthly duration follows client config");
        AssertEqual(0, Buy(83028).Code, "monthly renewal succeeds");
        AssertEqual(end + 30, player.PurchaseDailyPasses[83028].EndDay, "renewal extends existing term");
        AssertEqual(60, LoginMonthlyRemaining(83028), "login renewal days track extended term");
        long blackCards = Balance(Inventory.FreeGem);
        AssertEqual(0, Claim(83028).Code, "monthly daily claim succeeds");
        AssertEqual(blackCards + 100, Balance(Inventory.FreeGem), "daily Black Cards delivered");
        AssertEqual(0, Claim(83028).RewardList.Count, "second daily claim is idempotent");
        long passDay = player.PurchaseDailyPasses[83028].LastClaimDay;
        player.PurchaseDailyPasses[83028].LastClaimDay--;
        AssertEqual(0, Claim(83028).Code, "stale daily claim state recovers using receipt");
        AssertEqual(blackCards + 100, Balance(Inventory.FreeGem), "stale claim timestamp cannot duplicate daily grant");
        player.PurchaseDailyPasses[83028].EndDay = passDay;
        AssertEqual(20053031, Claim(83028).Code, "expired pass cannot claim");
        player.PurchaseDailyPasses[83028].EndDay = end + 30;
        AssertEqual(20053101, Buy(90032).Code, "active alternative monthly pass excluded");
        AssertEqual(0, Buy(90291).Code, "serum monthly pass purchase succeeds");
        int mails = player.Mails.Count;
        AssertEqual(true, mails > 0, "mail-based daily benefit delivered to inbox");
        AssertEqual(true, player.Mails.Any(mail => mail.RewardGoodsList?.Any(g => g.TemplateId == 90031 && g.Count == 2) == true), "monthly mail has configured serum");
        int listPacket = packetId++;
        InvokeRegisteredRequestHandler(nameof(GetPurchaseListRequest), harness.Session, listPacket,
            new GetPurchaseListRequest { UiTypeList = [2] });
        ReadResponsePayload<GetPurchaseListResponse>(harness, listPacket, nameof(GetPurchaseListResponse), "mail refresh");
        AssertEqual(mails, player.Mails.Count, "daily mail is not duplicated");
        long rc = Balance(Inventory.HongKa);
        AssertEqual(20053031, Recharge("PayWin999999").Code, "unknown recharge cannot grant guessed amount");
        foreach (var (key, amount) in new[] { ("PayWin5", 5), ("PayWin28", 28), ("PayWin34", 34),
                     ("PayWin59", 59), ("PayWin71", 71), ("PayWin119", 119), ("PayWin299", 299), ("PayWin600", 600) })
        {
            PayInitiatedResponse response = Recharge(key);
            AssertEqual(0, response.Code, "known recharge succeeds");
            AssertEqual(true, response.LocalCompleted, "client bypasses external SDK only on local completion");
            AssertEqual(amount, response.RewardList.Single().Count, "exact tier returned");
            rc += amount;
            AssertEqual(rc, Balance(Inventory.HongKa), "correct RC inventory entry updated");
        }
        inventories.ThrowOnReplaceOne = true;
        AssertEqual(2, Recharge("PayWin28").Code, "failed recharge inventory save is retryable");
        inventories.ThrowOnReplaceOne = false;
        AssertEqual(rc, Balance(Inventory.HongKa), "failed save cannot grant in memory");
        characters.ThrowOnReplaceOne = true;
        AssertEqual(2, Recharge("PayWin28").Code, "late persistence failure retains receipt");
        characters.ThrowOnReplaceOne = false;
        AssertEqual(rc + 28, Balance(Inventory.HongKa), "durable inventory credited once");
        harness.Session.player = BsonSerializer.Deserialize<Player>(players.LastReplacement!.ToBson());
        AssertEqual(20053031, Recharge("PayWin600").Code, "pending tier prevents overlapping recharge");
        AssertEqual(0, Recharge("PayWin28").Code, "reloaded pending recharge resumes");
        AssertEqual(rc + 28, Balance(Inventory.HongKa), "recovery never double credits");
        AssertEqual(end + 30, harness.Session.player.PurchaseDailyPasses[83028].EndDay, "monthly term survives reload");
        AssertEqual(0, Claim(83028).RewardList.Count, "daily claim survives reload");
        ValidateRechargeCapacity();
        ValidateAccumulatedRecharge();
        ValidateFullMonthlyCombo();
        ValidateTenDayPackage();
        ValidateBlackCardPoolPackagePurchases();
        ValidateRegionPurchases();
        Console.WriteLine("Store purchase/recharge compatibility checks passed.");
    }

    private static void ValidateAccumulatedRecharge()
    {
        const long uid = 468604;
        Player player = CreateDrawCompatibilityPlayer(uid);
        Inventory inventory = CreateDrawCompatibilityInventory(uid, [new Item { Id = Inventory.HongKa, Count = 0 }]);
        using LoopbackSessionHarness harness = new(CreateDrawCompatibilityCharacter(uid), player, inventory, "accumulated-recharge");
        harness.Session.stage = CreateLoginAccountCompatibilityStage(uid);
        int packetId = 1;
        PayInitiatedResponse Recharge(string key)
        {
            int sequence = packetId++;
            InvokeRegisteredRequestHandler(nameof(PayInitiatedRequest), harness.Session, sequence,
                new PayInitiatedRequest { Key = key });
            return ReadResponsePayload<PayInitiatedResponse>(harness, sequence, nameof(PayInitiatedResponse), "accumulated recharge", maxPacketsToRead: 32);
        }
        GetAccumulatePayResponse Claim(int payId, int rewardId)
        {
            int sequence = packetId++;
            InvokeRegisteredRequestHandler(nameof(GetAccumulatePayRequest), harness.Session, sequence,
                new GetAccumulatePayRequest { PayId = payId, RewardId = rewardId });
            return ReadResponsePayload<GetAccumulatePayResponse>(harness, sequence, nameof(GetAccumulatePayResponse), "accumulated claim", maxPacketsToRead: 32);
        }
        long Balance(int id) => inventory.Items.FirstOrDefault(item => item.Id == id)?.Count ?? 0;
        NotifyAccumulatedPayData LoginPayload() => PayModule.BuildAccumulatedPayData(player);
        AccumulatedPayTable pay = TableReaderV2.Parse<AccumulatedPayTable>().Single(row => row.Type == 2);
        AccumulatedPayRewardTable first = TableReaderV2.Parse<AccumulatedPayRewardTable>().Single(row => row.Id == pay.PayRewardId[0]);
        AccumulatedPayRewardTable second = TableReaderV2.Parse<AccumulatedPayRewardTable>().Single(row => row.Id == pay.PayRewardId[1]);
        AccumulatedExtraPayRewardTable firstExtra = TableReaderV2.Parse<AccumulatedExtraPayRewardTable>().Single(row => row.Id == first.ExtraPayRewardId);
        List<RewardGoodsTable> Expected(AccumulatedPayRewardTable reward, AccumulatedExtraPayRewardTable extra)
        {
            List<RewardGoodsTable> goods = [];
            foreach (int rewardId in new[] { reward.BigRewardId, reward.SmallRewardId, extra.ExtraBigRewardId, extra.ExtraSmallRewardId })
                if (rewardId > 0)
                    goods.AddRange(RewardHandler.GetRewardGoods(rewardId));
            return goods;
        }
        string ResponseSignature(IEnumerable<RewardGoods> goods) => string.Join(";",
            goods.OrderBy(good => good.TemplateId).ThenBy(good => good.Count).Select(good => $"{good.TemplateId}:{good.Count}"));
        string TableSignature(IEnumerable<RewardGoodsTable> goods) => string.Join(";",
            goods.OrderBy(good => good.TemplateId).ThenBy(good => good.Count).Select(good => $"{good.TemplateId}:{good.Count}"));

        AssertEqual(pay.Id, LoginPayload().PayId, "fresh total recharge uses the forever pay id");
        AssertEqual(0f, LoginPayload().PayMoney, "fresh total recharge is zero");
        AssertEqual(0, LoginPayload().PayRewardIds.Count, "fresh total recharge has no claims");
        AssertEqual(20053031, Recharge("PayWin999999").Code, "unknown recharge does not count");
        AssertEqual(0L, player.AccumulatedPayMoney, "rejected recharge does not count");
        AssertEqual(0, Recharge("PayWin5").Code, "five-card recharge succeeds");
        AssertEqual((long)first.Money, player.AccumulatedPayMoney, "five-card recharge counts its rainbow cards");
        AssertEqual((float)first.Money, LoginPayload().PayMoney, "login reports the counted rainbow cards");
        AssertEqual(40001023, Claim(pay.Id, second.Id).Code, "28-card tier stays locked at 5");
        AssertEqual(0, player.AccumulatedPayRewardIds.Count, "locked tier is not recorded");
        AssertEqual(40001018, Claim(pay.Id + 9, first.Id).Code, "unknown total recharge id is rejected");
        AssertEqual(40001021, Claim(pay.Id, 0).Code, "unknown total recharge reward is rejected");
        List<RewardGoodsTable> expected = Expected(first, firstExtra);
        Dictionary<int, long> before = expected.GroupBy(good => good.TemplateId).ToDictionary(group => group.Key, group => Balance(group.Key));
        GetAccumulatePayResponse claimed = Claim(pay.Id, first.Id);
        AssertEqual(0, claimed.Code, "five-card tier can be claimed");
        AssertEqual(firstExtra.Id, claimed.ExtraPayRewardIds.Single(), "claim reports the extra reward id");
        AssertEqual(TableSignature(expected), ResponseSignature(claimed.RewardGoodsList), "claim pays the published reward rows");
        foreach (IGrouping<int, RewardGoodsTable> group in expected.GroupBy(good => good.TemplateId))
            AssertEqual(before[group.Key] + group.Sum(good => (long)good.Count), Balance(group.Key), $"claimed item {group.Key}");
        AssertEqual(1, player.AccumulatedPayRewardIds.Count, "claimed tier is recorded");
        AssertEqual(firstExtra.Id, player.AccumulatedExtraPayRewardIds.Single(), "claimed extra reward is recorded");
        Dictionary<int, long> after = expected.GroupBy(good => good.TemplateId).ToDictionary(group => group.Key, group => Balance(group.Key));
        AssertEqual(40001022, Claim(pay.Id, first.Id).Code, "claimed tier cannot be claimed again");
        foreach (KeyValuePair<int, long> pair in after)
            AssertEqual(pair.Value, Balance(pair.Key), $"repeat claim leaves item {pair.Key}");
        AssertEqual(0, Recharge("PayWin28").Code, "28-card recharge succeeds");
        AssertEqual((long)first.Money + 28, player.AccumulatedPayMoney, "later recharges add to the same total");
        AssertEqual(0, Claim(pay.Id, second.Id).Code, "28-card tier unlocks after that recharge");

        // Returning 4.9 player who already claimed tier 10 (extra 10) and tier 14 (extra 14)
        // must be able to claim newly added 7.0 ExtraPayRewardIds (15 on tier 10; 16 & 17 on tier 14)
        // without re-granting already-claimed base or 4.9 extra rewards.
        const long legacyUid = 468605;
        Player legacyPlayer = CreateDrawCompatibilityPlayer(legacyUid);
        legacyPlayer.AccumulatedPayMoney = 30000;
        legacyPlayer.AccumulatedPayRewardIds = [10, 14];
        legacyPlayer.AccumulatedExtraPayRewardIds = [10, 14];
        Inventory legacyInventory = CreateDrawCompatibilityInventory(legacyUid, []);
        legacyInventory.AppliedRewardClaims.Add($"accumulated-pay:{legacyUid}:10");
        legacyInventory.AppliedRewardClaims.Add($"accumulated-pay:{legacyUid}:14");
        Character legacyCharacter = CreateDrawCompatibilityCharacter(legacyUid);
        legacyCharacter.AppliedRewardClaims.Add($"accumulated-pay:{legacyUid}:10");
        legacyCharacter.AppliedRewardClaims.Add($"accumulated-pay:{legacyUid}:14");
        using LoopbackSessionHarness legacyHarness = new(legacyCharacter, legacyPlayer, legacyInventory, "accumulated-recharge-legacy");
        legacyHarness.Session.stage = CreateLoginAccountCompatibilityStage(legacyUid);
        int legacySeq = 1;
        GetAccumulatePayResponse LegacyClaim(int payId, int rewardId)
        {
            int sequence = legacySeq++;
            InvokeRegisteredRequestHandler(nameof(GetAccumulatePayRequest), legacyHarness.Session, sequence,
                new GetAccumulatePayRequest { PayId = payId, RewardId = rewardId });
            return ReadResponsePayload<GetAccumulatePayResponse>(legacyHarness, sequence, nameof(GetAccumulatePayResponse), "legacy accumulated claim", maxPacketsToRead: 32);
        }
        long LegacyBalance(int id) => legacyInventory.Items.FirstOrDefault(item => item.Id == id)?.Count ?? 0;

        Dictionary<int, AccumulatedExtraPayRewardTable> extrasById = TableReaderV2.Parse<AccumulatedExtraPayRewardTable>()
            .ToDictionary(row => row.Id);
        List<RewardGoodsTable> ExtraGoods(params int[] extraIds)
        {
            List<RewardGoodsTable> rows = [];
            foreach (int extraId in extraIds)
            {
                AccumulatedExtraPayRewardTable extra = extrasById[extraId];
                foreach (int rewardId in new[] { extra.ExtraBigRewardId, extra.ExtraSmallRewardId })
                    if (rewardId > 0)
                        rows.AddRange(RewardHandler.GetRewardGoods(rewardId));
            }
            return rows;
        }

        List<RewardGoodsTable> expectedExtra15 = ExtraGoods(15);
        GetAccumulatePayResponse claim10 = LegacyClaim(pay.Id, 10);
        AssertEqual(0, claim10.Code, "returning 4.9 player can claim new 7.0 extra 15 on tier 10");
        AssertEqual("15", string.Join(",", claim10.ExtraPayRewardIds), "tier 10 returning claim reports only newly claimed extra 15");
        AssertEqual(TableSignature(expectedExtra15), ResponseSignature(claim10.RewardGoodsList), "tier 10 returning claim pays only extra 15 goods");
        foreach (RewardGoodsTable good in expectedExtra15)
        {
            if (RewardHandler.GetRewardType(good) == RewardType.HeadPortrait)
                AssertEqual(true, legacyPlayer.HeadPortraits.Any(h => h.Id == good.TemplateId), $"tier 10 extra 15 head portrait {good.TemplateId}");
            else
                AssertEqual((long)good.Count, LegacyBalance(good.TemplateId), $"tier 10 extra 15 item {good.TemplateId}");
        }
        AssertEqual(0, legacyInventory.Items.Count, "tier 10 returning claim does not re-grant already-claimed base or 4.9 extra items");
        AssertEqual(1, legacyPlayer.AccumulatedPayRewardIds.Count(id => id == 10), "tier 10 base id not duplicated");
        AssertEqual(true, legacyPlayer.AccumulatedExtraPayRewardIds.Contains(10) && legacyPlayer.AccumulatedExtraPayRewardIds.Contains(15),
            "tier 10 retains extra 10 and records extra 15");
        AssertEqual(40001022, LegacyClaim(pay.Id, 10).Code, "tier 10 repeat claim rejected once extra 15 is claimed");

        List<RewardGoodsTable> expectedExtras1617 = ExtraGoods(16, 17);
        GetAccumulatePayResponse claim14 = LegacyClaim(pay.Id, 14);
        AssertEqual(0, claim14.Code, "returning 4.9 player can claim new 7.0 extras 16 and 17 on tier 14");
        AssertEqual("16,17", string.Join(",", claim14.ExtraPayRewardIds), "tier 14 returning claim reports only newly claimed extras 16 and 17");
        AssertEqual(TableSignature(expectedExtras1617), ResponseSignature(claim14.RewardGoodsList), "tier 14 returning claim pays only extras 16 and 17 goods");
        foreach (RewardGoodsTable good in expectedExtras1617)
        {
            if (RewardHandler.GetRewardType(good) == RewardType.HeadPortrait)
                AssertEqual(true, legacyPlayer.HeadPortraits.Any(h => h.Id == good.TemplateId), $"tier 14 extra 16/17 head portrait {good.TemplateId}");
            else
                AssertEqual((long)good.Count, LegacyBalance(good.TemplateId), $"tier 14 extra 16/17 item {good.TemplateId}");
        }
        AssertEqual(0, legacyInventory.Items.Count, "tier 14 returning claim does not re-grant already-claimed base or 4.9 extra items");
        AssertEqual(1, legacyPlayer.AccumulatedPayRewardIds.Count(id => id == 14), "tier 14 base id not duplicated");
        AssertEqual(true, new[] { 14, 16, 17 }.All(id => legacyPlayer.AccumulatedExtraPayRewardIds.Contains(id)),
            "tier 14 retains extra 14 and records extras 16 and 17");
        AssertEqual(40001022, LegacyClaim(pay.Id, 14).Code, "tier 14 repeat claim rejected once extras 16 and 17 are claimed");

        Player reloadedLegacy = BsonSerializer.Deserialize<Player>(legacyPlayer.ToBson());
        AssertEqual(true, new[] { 10, 14, 15, 16, 17 }.All(id => reloadedLegacy.AccumulatedExtraPayRewardIds.Contains(id)),
            "returning 4.9 player extra claims survive BSON reload");
    }

    private static void ValidateRechargeCapacity()
    {
        const long uid = 468603;
        long max = Inventory.GetMaxCount(TableReaderV2.Parse<ItemTable>().Single(item => item.Id == Inventory.HongKa));
        Player player = CreateDrawCompatibilityPlayer(uid);
        Inventory inventory = CreateDrawCompatibilityInventory(uid,
            [new Item { Id = Inventory.HongKa, Count = max - 599 }]);
        using LoopbackSessionHarness harness = new(CreateDrawCompatibilityCharacter(uid), player, inventory, "recharge-capacity");
        harness.Session.stage = CreateLoginAccountCompatibilityStage(uid);
        int packetId = 1;
        PayInitiatedResponse Recharge(string key)
        {
            int sequence = packetId++;
            InvokeRegisteredRequestHandler(nameof(PayInitiatedRequest), harness.Session, sequence,
                new PayInitiatedRequest { Key = key });
            return ReadResponsePayload<PayInitiatedResponse>(harness, sequence, nameof(PayInitiatedResponse), "recharge capacity", maxPacketsToRead: 32);
        }
        long Balance() => harness.Session.inventory.Items.Single(item => item.Id == Inventory.HongKa).Count;
        void SetBalance(long count) => harness.Session.inventory.Items.Single(item => item.Id == Inventory.HongKa).Count = count;

        PayInitiatedResponse full = Recharge("PayWin600");
        AssertEqual(20027011, full.Code, "recharge beyond RC capacity is refused");
        AssertEqual(false, full.LocalCompleted, "refused recharge is not locally completed");
        AssertEqual(max - 599, Balance(), "refused recharge does not truncate-credit");
        AssertEqual(0L, player.RechargeSequence, "refused recharge keeps sequence");
        AssertEqual(true, harness.Session.player.PendingRecharge is null, "refused recharge creates no intent");

        SetBalance(max - 600);
        PayInitiatedResponse fits = Recharge("PayWin600");
        AssertEqual(0, fits.Code, "recharge with exact room succeeds");
        AssertEqual(600, fits.RewardList.Single().Count, "exact-room recharge reports full tier");
        AssertEqual(max, Balance(), "exact-room recharge credits full tier");

        SetBalance(max - 599);
        string order = $"local:{uid}:{harness.Session.player.RechargeSequence}";
        harness.Session.player.PendingRecharge = new() { Key = "PayWin600", Count = 600, Order = order };
        AssertEqual(20027011, Recharge("PayWin600").Code, "unreceipted pending recharge waits for capacity");
        AssertEqual(max - 599, Balance(), "deferred pending recharge does not truncate-credit");
        AssertEqual(order, harness.Session.player.PendingRecharge?.Order, "deferred pending recharge is retained");
        SetBalance(max - 600);
        AssertEqual(0, Recharge("PayWin600").Code, "pending recharge resumes once room exists");
        AssertEqual(max, Balance(), "resumed pending recharge credits full tier");

        long sequence = harness.Session.player.RechargeSequence;
        order = $"local:{uid}:{sequence}";
        harness.Session.inventory.AppliedRewardClaims.Add(order);
        harness.Session.character.AppliedRewardClaims.Add(order);
        harness.Session.player.PendingRecharge = new() { Key = "PayWin600", Count = 600, Order = order };
        PayInitiatedResponse receipted = Recharge("PayWin600");
        AssertEqual(0, receipted.Code, "receipted recharge finalizes at full capacity");
        AssertEqual(max, Balance(), "receipted recharge is not granted again");
        AssertEqual(sequence + 1, harness.Session.player.RechargeSequence, "receipted recharge advances sequence");
        AssertEqual(true, harness.Session.player.PendingRecharge is null, "receipted recharge clears intent");
    }

    private static void ValidateFullMonthlyCombo()
    {
        const long uid = 468601;
        Player player = CreateDrawCompatibilityPlayer(uid);
        Inventory inventory = CreateDrawCompatibilityInventory(uid,
            [new Item { Id = Inventory.HongKa, Count = 100 }]);
        using LoopbackSessionHarness harness = new(CreateDrawCompatibilityCharacter(uid), player, inventory, "full-monthly-combo");
        harness.Session.stage = CreateLoginAccountCompatibilityStage(uid);
        long day = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 25200) / 86400;
        player.PurchaseDailyPasses[83028] = new() { EndDay = day + 179, LastClaimDay = day };
        int sequence = 1;
        PurchaseResponse Buy(uint id)
        {
            int packet = sequence++;
            InvokeRegisteredRequestHandler(nameof(PurchaseRequest), harness.Session, packet,
                new PurchaseRequest { Id = id, Count = 1, DiscountId = -1, UiTypeList = [15] });
            return ReadResponsePayload<PurchaseResponse>(harness, packet, nameof(PurchaseResponse), "full monthly", maxPacketsToRead: 64);
        }
        AssertEqual(20053005, Buy(83028).Code, "full direct renewal still rejects");
        AssertEqual(100L, inventory.Items.Single(i => i.Id == Inventory.HongKa).Count, "rejection does not debit");
        AssertEqual(0, Buy(1969).Code, "beginner combo bypasses companion renewal cap");
        AssertEqual(day + 209, player.PurchaseDailyPasses[83028].EndDay, "combo extends full pass by thirty days");
        AssertEqual(day, player.PurchaseDailyPasses[83028].LastClaimDay, "combo preserves today's claim");
        AssertEqual(52L, inventory.Items.Single(i => i.Id == Inventory.HongKa).Count, "combo charges only its own price");
        AssertEqual(20053005, Buy(1969).Code, "combo still limited to one purchase");
        AssertEqual(20053005, Buy(83028).Code, "direct renewal still rejects above cap");
        AssertEqual(day + 209, player.PurchaseDailyPasses[83028].EndDay, "rejected purchases preserve term");
    }

    private static void ValidateTenDayPackage()
    {
        const long uid = 468602;
        Player player = CreateDrawCompatibilityPlayer(uid);
        Inventory inventory = CreateDrawCompatibilityInventory(uid,
            [new Item { Id = Inventory.HongKa, Count = 100 }]);
        using LoopbackSessionHarness harness = new(CreateDrawCompatibilityCharacter(uid), player, inventory, "ten-day-package");
        harness.Session.stage = CreateLoginAccountCompatibilityStage(uid);
        int sequence = 1;
        PurchaseResponse Buy()
        {
            int packet = sequence++;
            InvokeRegisteredRequestHandler(nameof(PurchaseRequest), harness.Session, packet,
                new PurchaseRequest { Id = 9, Count = 1, DiscountId = -1, UiTypeList = [5] });
            return ReadResponsePayload<PurchaseResponse>(harness, packet, nameof(PurchaseResponse), "ten day", maxPacketsToRead: 64);
        }
        void Refresh()
        {
            int packet = sequence++;
            InvokeRegisteredRequestHandler(nameof(GetPurchaseListRequest), harness.Session, packet,
                new GetPurchaseListRequest { UiTypeList = [5] });
            ReadResponsePayload<GetPurchaseListResponse>(harness, packet, nameof(GetPurchaseListResponse), "ten day refresh", maxPacketsToRead: 64);
        }
        AssertEqual(0, Buy().Code, "ten-day package is purchasable");
        long day = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 25200) / 86400;
        AssertEqual(day + 10, player.PurchaseDailyPasses[9].EndDay, "ten-day configured duration");
        AssertEqual(95L, inventory.Items.Single(i => i.Id == Inventory.HongKa).Count, "ten-day purchase price");
        AssertEqual(10L, inventory.Items.Single(i => i.Id == 12).Count, "instant reward delivered");
        AssertEqual(1, player.Mails.Count, "first day's reward arrives by mail");
        AssertEqual(250, player.Mails.Single().RewardGoodsList!.Single().Count, "daily mail reward quantity");
        AssertEqual(50000u, player.Mails.Single().RewardGoodsList!.Single().TemplateId, "daily mail reward item");
        Refresh();
        AssertEqual(1, player.Mails.Count, "same-day refresh does not duplicate mail");
        AssertEqual(20053005, Buy().Code, "ten-day package lifetime limit enforced");
        // Model the tenth day, keeping earlier mail on its original date.
        player.Mails.Clear();
        player.PurchaseDailyPasses[9].EndDay = day + 1;
        player.PurchaseDailyPasses[9].LastClaimDay = day - 1;
        Refresh();
        AssertEqual(1, player.Mails.Count, "final entitled day delivers mail");
        harness.Session.player = BsonSerializer.Deserialize<Player>(player.ToBson());
        Refresh();
        AssertEqual(1, harness.Session.player.Mails.Count, "mail claim survives player reload");
        harness.Session.player.PurchaseDailyPasses[9].EndDay = day;
        harness.Session.player.PurchaseDailyPasses[9].LastClaimDay = day - 1;
        Refresh();
        AssertEqual(1, harness.Session.player.Mails.Count, "expired ten-day pass sends no further mail");
    }

    private static void ValidateBlackCardPoolPackagePurchases()
    {
        using MongoCollectionOverride storage = MongoCollectionOverride.InstallForDailySignInCompatibility(
            out RecordingMongoCollectionProxy<Player> players,
            out RecordingMongoCollectionProxy<Character> characters,
            out RecordingMongoCollectionProxy<Inventory> inventories);
        const uint SkillPack = 21;
        long uid = 468700;
        int packetId = 468700;
        long skillPointMax = Inventory.GetMaxCount(
            TableReaderV2.Parse<ItemTable>().Single(item => item.Id == Inventory.SkillPoint));
        long Balance(Inventory inventory, int id) =>
            inventory.Items.FirstOrDefault(item => item.Id == id)?.Count ?? 0;
        PurchaseResponse Buy(LoopbackSessionHarness harness)
        {
            int sequence = packetId++;
            InvokeRegisteredRequestHandler(nameof(PurchaseRequest), harness.Session, sequence,
                new PurchaseRequest
                {
                    Id = SkillPack, Count = 1, DiscountId = -1, UiTypeList = [6],
                    Param = new Dictionary<string, object> { ["FromMsg"] = 2 }
                });
            return ReadResponsePayload<PurchaseResponse>(harness, sequence, nameof(PurchaseResponse),
                "black card pool purchase", maxPacketsToRead: 64);
        }
        foreach ((long paid, long free) in new[] { (10L, 0L), (5L, 5L), (0L, 10L) })
        {
            uid++;
            Player player = CreateDrawCompatibilityPlayer(uid);
            Inventory inventory = CreateDrawCompatibilityInventory(uid,
            [
                new Item { Id = Inventory.PaidGem, Count = paid },
                new Item { Id = Inventory.FreeGem, Count = free }
            ]);
            using LoopbackSessionHarness harness = new(
                CreateDrawCompatibilityCharacter(uid), player, inventory, $"pool-{paid}-{free}");
            harness.Session.stage = CreateLoginAccountCompatibilityStage(uid);
            AssertEqual(0, Buy(harness).Code, $"package 21 pooled balance {paid}/{free}");
            AssertEqual(0L, Balance(inventory, Inventory.PaidGem), $"package 21 {paid}/{free} paid stack emptied");
            AssertEqual(0L, Balance(inventory, Inventory.FreeGem), $"package 21 {paid}/{free} free stack emptied");
            AssertEqual(5L, Balance(inventory, Inventory.SkillPoint), $"package 21 {paid}/{free} skill points granted");
            AssertEqual(5000L, Balance(inventory, Inventory.Coin), $"package 21 {paid}/{free} cogs granted");
            AssertEqual(1, player.PurchaseBuyTimes[SkillPack], $"package 21 {paid}/{free} counter recorded");
            AssertEqual(null, player.PendingPurchase, $"package 21 {paid}/{free} pending cleared");
            if (paid != 5 || free != 5)
                continue;
            // A durable receipt with retained pending intent resumes as a state refresh, never a second debit.
            player.PendingPurchase = new PlayerPendingPurchase
            {
                Id = SkillPack, Count = 1, PreviousBuyTimes = 0,
                BuyTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                ConsumeId = Inventory.FreeGem, ConsumeCount = 10,
                Goods =
                [
                    new RewardGoods { Id = 900190, RewardType = (int)RewardType.Item, TemplateId = Inventory.SkillPoint, Count = 5 },
                    new RewardGoods { Id = 900191, RewardType = (int)RewardType.Item, TemplateId = Inventory.Coin, Count = 5000 }
                ]
            };
            inventory.Items.Single(item => item.Id == Inventory.SkillPoint).Count = skillPointMax - 2;
            int retryPacket = packetId++;
            InvokeRegisteredRequestHandler(nameof(PurchaseRequest), harness.Session, retryPacket,
                new PurchaseRequest
                {
                    Id = SkillPack, Count = 1, DiscountId = -1, UiTypeList = [6],
                    Param = new Dictionary<string, object> { ["FromMsg"] = 2 }
                });
            NotifyItemDataList retryPush = ReadItemPush(
                harness.ReadPacket("pool claimed retry item push"), "pool claimed retry");
            PurchaseResponse retry = ReadResponsePayload<PurchaseResponse>(
                harness.ReadPacket("pool claimed retry response"), nameof(PurchaseResponse));
            AssertEqual(0, retry.Code, "claimed pool retry succeeds despite full capacity");
            AssertEqual(4, retryPush.ItemDataList.Count, "claimed retry pushes cost and reward stacks once");
            AssertEqual(1, retryPush.ItemDataList.Count(entry => entry.Id == Inventory.PaidGem),
                "claimed retry refreshes the paid Black Card stack once");
            AssertEqual(1, retryPush.ItemDataList.Count(entry => entry.Id == Inventory.FreeGem),
                "claimed retry refreshes the free Black Card stack once");
            AssertEqual(0L, retryPush.ItemDataList.Single(entry => entry.Id == Inventory.PaidGem).Count,
                "claimed retry paid stack stays empty");
            AssertEqual(0L, retryPush.ItemDataList.Single(entry => entry.Id == Inventory.FreeGem).Count,
                "claimed retry free stack stays empty");
            AssertEqual(2, retry.RewardList.Count, "claimed retry echoes the reward list");
            AssertEqual(skillPointMax - 2, Balance(inventory, Inventory.SkillPoint),
                "claimed retry cannot double grant skill points");
            AssertEqual(5000L, Balance(inventory, Inventory.Coin), "claimed retry cogs unchanged");
            AssertEqual(1, player.PurchaseBuyTimes[SkillPack], "claimed retry keeps the counter");
            AssertEqual(null, player.PendingPurchase, "claimed retry clears pending");
        }
        {
            uid++;
            Player player = CreateDrawCompatibilityPlayer(uid);
            Inventory inventory = CreateDrawCompatibilityInventory(uid,
            [
                new Item { Id = Inventory.PaidGem, Count = 4 },
                new Item { Id = Inventory.FreeGem, Count = 5 }
            ]);
            using LoopbackSessionHarness harness = new(
                CreateDrawCompatibilityCharacter(uid), player, inventory, "pool-4-5");
            harness.Session.stage = CreateLoginAccountCompatibilityStage(uid);
            AssertEqual(20012004, Buy(harness).Code, "package 21 pooled 4/5 rejects as insufficient");
            AssertEqual(4L, Balance(inventory, Inventory.PaidGem), "insufficient paid stack unchanged");
            AssertEqual(5L, Balance(inventory, Inventory.FreeGem), "insufficient free stack unchanged");
            AssertEqual(0L, Balance(inventory, Inventory.SkillPoint), "insufficient grants no skill points");
            AssertEqual(0L, Balance(inventory, Inventory.Coin), "insufficient grants no cogs");
            AssertEqual(false, player.PurchaseBuyTimes.ContainsKey(SkillPack), "insufficient writes no counter");
            AssertEqual(null, player.PendingPurchase, "insufficient persists no pending intent");
            AssertEqual(0, inventory.AppliedRewardClaims.Count, "insufficient writes no receipts");
        }
        {
            uid++;
            Player player = CreateDrawCompatibilityPlayer(uid);
            Item skillPoints = new() { Id = Inventory.SkillPoint, Count = skillPointMax - 4 };
            Inventory inventory = CreateDrawCompatibilityInventory(uid,
            [
                new Item { Id = Inventory.PaidGem, Count = 10 },
                new Item { Id = Inventory.FreeGem, Count = 0 },
                skillPoints
            ]);
            using LoopbackSessionHarness harness = new(
                CreateDrawCompatibilityCharacter(uid), player, inventory, "pool-capacity");
            harness.Session.stage = CreateLoginAccountCompatibilityStage(uid);
            int receiptsBefore = inventory.AppliedRewardClaims.Count;
            AssertEqual(20027011, Buy(harness).Code, "package 21 room 4 rejects immediate reward overflow");
            AssertEqual(10L, Balance(inventory, Inventory.PaidGem), "capacity rejection keeps paid stack");
            AssertEqual(0L, Balance(inventory, Inventory.FreeGem), "capacity rejection keeps free stack");
            AssertEqual(skillPointMax - 4, Balance(inventory, Inventory.SkillPoint),
                "capacity rejection grants no truncated skill points");
            AssertEqual(0L, Balance(inventory, Inventory.Coin), "capacity rejection grants no cogs");
            AssertEqual(false, player.PurchaseBuyTimes.ContainsKey(SkillPack), "capacity rejection writes no counter");
            AssertEqual(null, player.PendingPurchase, "capacity rejection persists no pending intent");
            AssertEqual(receiptsBefore, inventory.AppliedRewardClaims.Count, "capacity rejection writes no receipts");
            skillPoints.Count = skillPointMax - 5;
            AssertEqual(0, Buy(harness).Code, "package 21 room 5 grants in full");
            AssertEqual(skillPointMax, Balance(inventory, Inventory.SkillPoint), "room 5 grants exactly five");
            AssertEqual(5000L, Balance(inventory, Inventory.Coin), "room 5 grants cogs");
            AssertEqual(0L, Balance(inventory, Inventory.PaidGem), "room 5 paid stack emptied");
            AssertEqual(0L, Balance(inventory, Inventory.FreeGem), "room 5 free stack emptied");
            AssertEqual(1, player.PurchaseBuyTimes[SkillPack], "room 5 records the counter");
            AssertEqual(null, player.PendingPurchase, "room 5 clears pending");
        }
        {
            uid++;
            Player player = CreateDrawCompatibilityPlayer(uid);
            Item skillPoints = new() { Id = Inventory.SkillPoint, Count = 0 };
            Inventory inventory = CreateDrawCompatibilityInventory(uid,
            [
                new Item { Id = Inventory.PaidGem, Count = 10 },
                new Item { Id = Inventory.FreeGem, Count = 0 },
                skillPoints
            ]);
            using LoopbackSessionHarness harness = new(
                CreateDrawCompatibilityCharacter(uid), player, inventory, "pool-resume");
            harness.Session.stage = CreateLoginAccountCompatibilityStage(uid);
            inventories.ThrowOnReplaceOne = true;
            AssertEqual(2, Buy(harness).Code, "failed inventory save leaves the purchase pending");
            inventories.ThrowOnReplaceOne = false;
            AssertEqual(true, player.PendingPurchase is { Id: SkillPack }, "pending intent survives save failure");
            AssertEqual(10L, Balance(inventory, Inventory.PaidGem), "failed save keeps paid stack");
            AssertEqual(0, inventory.AppliedRewardClaims.Count, "failed save writes no receipts");
            skillPoints.Count = skillPointMax - 4;
            AssertEqual(20027011, Buy(harness).Code, "unreceipted resume rechecks capacity");
            AssertEqual(true, player.PendingPurchase is { Id: SkillPack }, "blocked resume stays retryable");
            AssertEqual(10L, Balance(inventory, Inventory.PaidGem), "blocked resume keeps paid stack");
            AssertEqual(0L, Balance(inventory, Inventory.FreeGem), "blocked resume keeps free stack");
            AssertEqual(skillPointMax - 4, Balance(inventory, Inventory.SkillPoint), "blocked resume grants nothing");
            AssertEqual(0L, Balance(inventory, Inventory.Coin), "blocked resume grants no cogs");
            AssertEqual(false, player.PurchaseBuyTimes.ContainsKey(SkillPack), "blocked resume writes no counter");
            AssertEqual(0, inventory.AppliedRewardClaims.Count, "blocked resume writes no receipts");
            skillPoints.Count = skillPointMax - 5;
            AssertEqual(0, Buy(harness).Code, "resumed purchase completes once capacity frees");
            AssertEqual(skillPointMax, Balance(inventory, Inventory.SkillPoint), "resumed purchase grants in full");
            AssertEqual(0L, Balance(inventory, Inventory.PaidGem), "resumed purchase debits paid stack");
            AssertEqual(0L, Balance(inventory, Inventory.FreeGem), "resumed purchase debits free stack");
            AssertEqual(1, player.PurchaseBuyTimes[SkillPack], "resumed purchase records the counter");
            AssertEqual(null, player.PendingPurchase, "resumed purchase clears pending");
        }
    }
}
