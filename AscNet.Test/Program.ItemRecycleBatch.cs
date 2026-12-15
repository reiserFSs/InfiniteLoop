using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.item;
using MessagePack;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using ItemSellRequest = AscNet.GameServer.Handlers.ItemSellRequest;
using ItemSellResponse = AscNet.GameServer.Handlers.ItemSellResponse;
using ItemUseRequest = AscNet.GameServer.Handlers.ItemUseRequest;
using ItemUseResponse = AscNet.GameServer.Handlers.ItemUseResponse;

namespace AscNet.Test;

internal static partial class Program
{
    private static void ValidateItemRecycleBatchCompatibility()
    {
        List<ItemTable> batchItems = TableReaderV2.Parse<ItemTable>()
            .Where(row => row.TimelinessType == 3 && row.Duration is > 0)
            .OrderBy(row => row.Id)
            .ToList();
        AssertEqual(true, batchItems.Count >= 5, "Item.tsv exposes timed batch serum bundles");

        int packetId = 99_940;
        long uid = 99_940;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // 1. Issue #98 repro across CN & EN: grant -> NotifyLogin.ItemRecycleDict -> ItemUseRequest(RecycleTime) -> push + relog + depletion.
        foreach (string region in new[] { "cn", "en" })
        {
            using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForBiancaCompatibility(
                out _, out _, out RecordingMongoCollectionProxy<Inventory> inventories, out _);
            Player player = CreateDrawCompatibilityPlayer(++uid);
            player.ClientRegion = region;
            Inventory inventory = CreateDrawCompatibilityInventory(uid, []);
            inventory.DoAt(Inventory.ActionPoint, 10, now);
            inventory.DoAt(90031, 2, now);
            using LoopbackSessionHarness h = new(CreateDrawCompatibilityCharacter(uid), player, inventory, $"item-recycle-{region}");

            NotifyLogin login1 = InvokeBuildNotifyLogin(h.Session, now);
            AssertEqual(2L, login1.ItemList.Single(item => item.Id == 90031).Count, $"{region}: login ItemList 90031 count");
            AssertEqual(true, login1.ItemRecycleDict.TryGetValue(90031, out List<ItemRecycleData>? loginBatches1), $"{region}: login ItemRecycleDict contains 90031");
            AssertEqual(1, loginBatches1!.Count, $"{region}: login 90031 batch count");
            long expectedExpiry = now + batchItems.Single(row => row.Id == 90031).Duration!.Value;
            AssertEqual(90031, loginBatches1[0].Id, $"{region}: batch Id");
            AssertEqual(expectedExpiry, loginBatches1[0].RecycleTime, $"{region}: batch RecycleTime");
            AssertEqual(2, loginBatches1[0].RecycleCount, $"{region}: batch RecycleCount");

            // Use 1 bundle targeting its RecycleTime.
            int reqId1 = ++packetId;
            InvokeRegisteredRequestHandler(nameof(ItemUseRequest), h.Session, reqId1,
                new ItemUseRequest { Id = 90031, Count = 1, RecycleTime = expectedExpiry });
            NotifyItemDataList push1 = ReadPushPayload<NotifyItemDataList>(h, nameof(NotifyItemDataList), $"{region}: use 1 push");
            ItemUseResponse resp1 = ReadResponsePayload<ItemUseResponse>(h, reqId1, nameof(ItemUseResponse), $"{region}: use 1 response");
            AssertEqual(0, resp1.Code, $"{region}: use 1 succeeds");
            AssertEqual(70L, h.Session.inventory.Items.Single(item => item.Id == Inventory.ActionPoint).Count, $"{region}: serum 10 -> 70");
            AssertEqual(1L, h.Session.inventory.Items.Single(item => item.Id == 90031).Count, $"{region}: 90031 count 2 -> 1");
            AssertEqual(true, push1.ItemRecycleDict.TryGetValue(90031, out List<ItemRecycleData>? pushBatches1), $"{region}: push carries 90031 recycle batches");
            AssertEqual(1, pushBatches1!.Count, $"{region}: push batch list has 1 entry");
            AssertEqual(expectedExpiry, pushBatches1[0].RecycleTime, $"{region}: push batch RecycleTime");
            AssertEqual(1, pushBatches1[0].RecycleCount, $"{region}: push batch RecycleCount = 1");
            AssertNoAvailablePacket(h, $"{region}: no extra packets after use 1");

            // Reload inventory from persisted BSON and confirm NotifyLogin keeps remaining batch.
            AssertEqual(true, inventories.LastSuccessfulReplacementBson is not null, $"{region}: inventory persisted");
            h.Session.inventory = BsonSerializer.Deserialize<Inventory>(inventories.LastSuccessfulReplacementBson!);
            NotifyLogin login2 = InvokeBuildNotifyLogin(h.Session, now + 5);
            AssertEqual(1L, login2.ItemList.Single(item => item.Id == 90031).Count, $"{region}: relog 90031 count");
            AssertEqual(1, login2.ItemRecycleDict[90031].Count, $"{region}: relog 90031 batch count");
            AssertEqual(expectedExpiry, login2.ItemRecycleDict[90031][0].RecycleTime, $"{region}: relog 90031 RecycleTime");
            AssertEqual(1, login2.ItemRecycleDict[90031][0].RecycleCount, $"{region}: relog 90031 RecycleCount");

            // Use the last bundle -> push carries empty list [] so client clears ItemRecycleList, relog omits 90031.
            int reqId2 = ++packetId;
            InvokeRegisteredRequestHandler(nameof(ItemUseRequest), h.Session, reqId2,
                new ItemUseRequest { Id = 90031, Count = 1, RecycleTime = expectedExpiry });
            NotifyItemDataList push2 = ReadPushPayload<NotifyItemDataList>(h, nameof(NotifyItemDataList), $"{region}: use last push");
            ItemUseResponse resp2 = ReadResponsePayload<ItemUseResponse>(h, reqId2, nameof(ItemUseResponse), $"{region}: use last response");
            AssertEqual(0, resp2.Code, $"{region}: use last succeeds");
            AssertEqual(130L, h.Session.inventory.Items.Single(item => item.Id == Inventory.ActionPoint).Count, $"{region}: serum 70 -> 130");
            AssertEqual(0L, h.Session.inventory.Items.Single(item => item.Id == 90031).Count, $"{region}: 90031 depleted");
            AssertEqual(true, push2.ItemRecycleDict.TryGetValue(90031, out List<ItemRecycleData>? pushBatches2), $"{region}: depletion push includes 90031 key");
            AssertEqual(0, pushBatches2!.Count, $"{region}: depletion push clears 90031 batch list");

            NotifyLogin login3 = InvokeBuildNotifyLogin(h.Session, now + 10);
            AssertEqual(false, login3.ItemRecycleDict.ContainsKey(90031), $"{region}: depleted 90031 omitted from login ItemRecycleDict");
        }

        // 2. All TimelinessType=3 serum bundles produce distinct duration-derived batches on login and NotifyItemDataList.
        {
            using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForBiancaCompatibility(
                out _, out _, out _, out _);
            Inventory inventory = CreateDrawCompatibilityInventory(++uid, []);
            List<Item> granted = [];
            foreach (ItemTable row in batchItems)
                granted.Add(inventory.DoAt(row.Id, 2, now));
            using LoopbackSessionHarness h = new(CreateDrawCompatibilityCharacter(uid), CreateDrawCompatibilityPlayer(uid), inventory, "item-recycle-all-types");

            NotifyLogin login = InvokeBuildNotifyLogin(h.Session, now);
            foreach (ItemTable row in batchItems)
            {
                AssertEqual(true, login.ItemRecycleDict.TryGetValue(row.Id, out List<ItemRecycleData>? batches), $"Login ItemRecycleDict contains {row.Id}");
                AssertEqual(1, batches!.Count, $"Batch count for {row.Id}");
                AssertEqual(now + row.Duration!.Value, batches[0].RecycleTime, $"Duration-derived RecycleTime for {row.Id}");
                AssertEqual(2, batches[0].RecycleCount, $"RecycleCount for {row.Id}");
            }

            // Direct grant push automatically attaches ItemRecycleDict for all batch items.
            h.Session.SendPush(new NotifyItemDataList { ItemDataList = granted });
            NotifyItemDataList grantPush = ReadPushPayload<NotifyItemDataList>(h, nameof(NotifyItemDataList), "Grant push carries ItemRecycleDict");
            foreach (ItemTable row in batchItems)
            {
                AssertEqual(true, grantPush.ItemRecycleDict.TryGetValue(row.Id, out List<ItemRecycleData>? batches), $"Grant push ItemRecycleDict contains {row.Id}");
                AssertEqual(2, batches![0].RecycleCount, $"Grant push RecycleCount for {row.Id}");
            }
        }

        // 3. Multi-batch targeting, RecycleTime == 0 earliest-first fallback, invalid/expired rejection, and expiry pruning.
        {
            using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForBiancaCompatibility(
                out _, out _, out _, out _);
            long duration = batchItems.Single(row => row.Id == 90031).Duration!.Value;
            long t1 = now - 60;
            long t2 = now + 60;
            long expiry1 = t1 + duration;
            long expiry2 = t2 + duration;

            Inventory inventory = CreateDrawCompatibilityInventory(++uid, []);
            inventory.DoAt(Inventory.ActionPoint, 10, now);
            inventory.DoAt(90031, 2, t1);
            inventory.DoAt(90031, 3, t2);
            using LoopbackSessionHarness h = new(CreateDrawCompatibilityCharacter(uid), CreateDrawCompatibilityPlayer(uid), inventory, "item-recycle-multi-batch");

            NotifyLogin login = InvokeBuildNotifyLogin(h.Session, now);
            AssertEqual(2, login.ItemRecycleDict[90031].Count, "Multi-batch login lists both batches");
            AssertEqual(expiry1, login.ItemRecycleDict[90031][0].RecycleTime, "Batches ordered ascending (first)");
            AssertEqual(2, login.ItemRecycleDict[90031][0].RecycleCount, "First batch count = 2");
            AssertEqual(expiry2, login.ItemRecycleDict[90031][1].RecycleTime, "Batches ordered ascending (second)");
            AssertEqual(3, login.ItemRecycleDict[90031][1].RecycleCount, "Second batch count = 3");

            // Target the second batch specifically (count 2 -> leaves batch1=2, batch2=1).
            int reqTargetSecond = ++packetId;
            InvokeRegisteredRequestHandler(nameof(ItemUseRequest), h.Session, reqTargetSecond,
                new ItemUseRequest { Id = 90031, Count = 2, RecycleTime = expiry2 });
            NotifyItemDataList pushSecond = ReadPushPayload<NotifyItemDataList>(h, nameof(NotifyItemDataList), "Target second batch push");
            ItemUseResponse respSecond = ReadResponsePayload<ItemUseResponse>(h, reqTargetSecond, nameof(ItemUseResponse), "Target second batch response");
            AssertEqual(0, respSecond.Code, "Target second batch succeeds");
            AssertEqual(2, pushSecond.ItemRecycleDict[90031].Count, "Both batches still present");
            AssertEqual(expiry1, pushSecond.ItemRecycleDict[90031][0].RecycleTime, "Batch 1 untouched (time)");
            AssertEqual(2, pushSecond.ItemRecycleDict[90031][0].RecycleCount, "Batch 1 untouched (count)");
            AssertEqual(expiry2, pushSecond.ItemRecycleDict[90031][1].RecycleTime, "Batch 2 targeted (time)");
            AssertEqual(1, pushSecond.ItemRecycleDict[90031][1].RecycleCount, "Batch 2 decremented 3 -> 1");

            // Requesting count > batch2's remaining 1 (even though total is 3) must reject without mutating inventory.
            byte[] beforeReject = h.Session.inventory.ToBson();
            int reqOverBatch = ++packetId;
            InvokeRegisteredRequestHandler(nameof(ItemUseRequest), h.Session, reqOverBatch,
                new ItemUseRequest { Id = 90031, Count = 2, RecycleTime = expiry2 });
            ItemUseResponse respOverBatch = ReadResponsePayload<ItemUseResponse>(h, reqOverBatch, nameof(ItemUseResponse), "Over-batch rejection");
            AssertEqual(true, respOverBatch.Code != 0, "Over-batch use rejected");
            AssertNoAvailablePacket(h, "Over-batch rejection emits no push");
            AssertEqual(Convert.ToHexString(beforeReject), Convert.ToHexString(h.Session.inventory.ToBson()), "Over-batch rejection leaves inventory unchanged");

            // Requesting nonexistent RecycleTime rejects without mutating inventory.
            int reqMissing = ++packetId;
            InvokeRegisteredRequestHandler(nameof(ItemUseRequest), h.Session, reqMissing,
                new ItemUseRequest { Id = 90031, Count = 1, RecycleTime = expiry2 + 999 });
            ItemUseResponse respMissing = ReadResponsePayload<ItemUseResponse>(h, reqMissing, nameof(ItemUseResponse), "Unknown RecycleTime rejection");
            AssertEqual(true, respMissing.Code != 0, "Unknown RecycleTime rejected");
            AssertEqual(Convert.ToHexString(beforeReject), Convert.ToHexString(h.Session.inventory.ToBson()), "Unknown RecycleTime leaves inventory unchanged");

            // RecycleTime == 0 fallback debits earliest unexpired batch (batch1: 2 -> 1, batch2 stays 1).
            int reqFallback = ++packetId;
            InvokeRegisteredRequestHandler(nameof(ItemUseRequest), h.Session, reqFallback,
                new ItemUseRequest { Id = 90031, Count = 1, RecycleTime = 0 });
            NotifyItemDataList pushFallback = ReadPushPayload<NotifyItemDataList>(h, nameof(NotifyItemDataList), "RecycleTime=0 fallback push");
            ItemUseResponse respFallback = ReadResponsePayload<ItemUseResponse>(h, reqFallback, nameof(ItemUseResponse), "RecycleTime=0 fallback response");
            AssertEqual(0, respFallback.Code, "RecycleTime=0 fallback succeeds");
            AssertEqual(1, pushFallback.ItemRecycleDict[90031][0].RecycleCount, "RecycleTime=0 debits earliest batch 2 -> 1");
            AssertEqual(1, pushFallback.ItemRecycleDict[90031][1].RecycleCount, "RecycleTime=0 leaves later batch intact");

            // Login after expiry1 (but before expiry2) prunes batch1 and leaves batch2.
            NotifyLogin afterExpiry1 = InvokeBuildNotifyLogin(h.Session, expiry1 + 1);
            AssertEqual(1L, afterExpiry1.ItemList.Single(item => item.Id == 90031).Count, "Expired batch1 pruned from ItemList count");
            AssertEqual(1, afterExpiry1.ItemRecycleDict[90031].Count, "Only batch2 remains after expiry1");
            AssertEqual(expiry2, afterExpiry1.ItemRecycleDict[90031][0].RecycleTime, "Remaining batch is expiry2");
            AssertEqual(1, afterExpiry1.ItemRecycleDict[90031][0].RecycleCount, "Remaining batch count = 1");

            // Login after expiry2 prunes all batches.
            NotifyLogin afterExpiry2 = InvokeBuildNotifyLogin(h.Session, expiry2 + 1);
            AssertEqual(0L, afterExpiry2.ItemList.Single(item => item.Id == 90031).Count, "All expired batches pruned to count 0");
            AssertEqual(false, afterExpiry2.ItemRecycleDict.ContainsKey(90031), "All expired batches removed from ItemRecycleDict");
        }

        // 4. Expired batch rejected directly on ItemUseRequest (even before login pruning) + legacy stack migration + ItemSellRequest rejection.
        {
            using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForBiancaCompatibility(
                out _, out _, out _, out _);
            long duration90031 = batchItems.Single(row => row.Id == 90031).Duration!.Value;
            long duration270002 = batchItems.Single(row => row.Id == 270002).Duration!.Value;
            long expiredGrantTime = now - duration90031 - 120;
            long expiredRecycleTime = expiredGrantTime + duration90031;

            // Legacy pre-batch stacks (no ItemRecycleBatches entries).
            Inventory inventory = CreateDrawCompatibilityInventory(++uid,
            [
                new Item { Id = 90031, Count = 2, CreateTime = now - 30, RefreshTime = now - 30 },
                new Item { Id = 90032, Count = 1, CreateTime = expiredGrantTime, RefreshTime = expiredGrantTime },
                new Item { Id = 270002, Count = 2, CreateTime = now - 10, RefreshTime = now - 10 }
            ]);
            using LoopbackSessionHarness h = new(CreateDrawCompatibilityCharacter(uid), CreateDrawCompatibilityPlayer(uid), inventory, "item-recycle-legacy-and-sell");

            // Expired 90032 is rejected before login pruning without mutating inventory.
            byte[] beforeExpiredReject = h.Session.inventory.ToBson();
            int reqExpired = ++packetId;
            InvokeRegisteredRequestHandler(nameof(ItemUseRequest), h.Session, reqExpired,
                new ItemUseRequest { Id = 90032, Count = 1, RecycleTime = expiredRecycleTime });
            ItemUseResponse respExpired = ReadResponsePayload<ItemUseResponse>(h, reqExpired, nameof(ItemUseResponse), "Expired batch rejection");
            AssertEqual(true, respExpired.Code != 0, "Expired batch rejected on ItemUseRequest");
            AssertEqual(Convert.ToHexString(beforeExpiredReject), Convert.ToHexString(h.Session.inventory.ToBson()), "Expired rejection leaves inventory unchanged");

            // Selling a TimelinessType=3 item (270002 has SellForId=1 in Item.tsv) is rejected per XItemManager.IsCanSell.
            int reqSell = ++packetId;
            InvokeRegisteredRequestHandler(nameof(ItemSellRequest), h.Session, reqSell,
                new ItemSellRequest { SellItems = new Dictionary<int, int> { [270002] = 1 } });
            ItemSellResponse respSell = ReadResponsePayload<ItemSellResponse>(h, reqSell, nameof(ItemSellResponse), "Batch item sell rejection");
            AssertEqual(1, respSell.Code, "TimelinessType=3 item cannot be sold");
            AssertEqual(Convert.ToHexString(beforeExpiredReject), Convert.ToHexString(h.Session.inventory.ToBson()), "Rejected batch sale leaves inventory unchanged");

            // Login synthesizes valid legacy batches (90031, 270002) and prunes expired legacy stack (90032).
            NotifyLogin legacyLogin = InvokeBuildNotifyLogin(h.Session, now);
            AssertEqual(now - 30 + duration90031, legacyLogin.ItemRecycleDict[90031][0].RecycleTime, "Legacy 90031 synthesized RecycleTime");
            AssertEqual(2, legacyLogin.ItemRecycleDict[90031][0].RecycleCount, "Legacy 90031 synthesized RecycleCount");
            AssertEqual(now - 10 + duration270002, legacyLogin.ItemRecycleDict[270002][0].RecycleTime, "Legacy 270002 synthesized RecycleTime");
            AssertEqual(false, legacyLogin.ItemRecycleDict.ContainsKey(90032), "Expired legacy 90032 pruned from ItemRecycleDict");
            AssertEqual(0L, legacyLogin.ItemList.Single(item => item.Id == 90032).Count, "Expired legacy 90032 count zeroed");
        }
    }
}
