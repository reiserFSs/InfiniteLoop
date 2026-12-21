using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.GameServer;
using AscNet.GameServer.Handlers;
using MessagePack;

namespace AscNet.Test;

internal static partial class Program
{
    // --honor-level-only: Honor Level table schema, post-120 EXP rollover, Reward 400300 grants, NotifyHonorLevel push, cap/clamp, friend cap, and Condition 10117.
    private static void ValidateHonorLevelCompatibility()
    {
        using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForBiancaCompatibility(out _, out _, out _, out _);

        static List<(string Name, byte[] Content)> ReadPushes(LoopbackSessionHarness h, int expectedCount)
        {
            List<(string, byte[])> pushes = [];
            for (int i = 0; i < expectedCount; i++)
            {
                Packet packet = h.ReadPacket("honor level push");
                Packet.Push push = MessagePackSerializer.Deserialize<Packet.Push>(packet.Content);
                pushes.Add((push.Name, push.Content));
            }
            return pushes;
        }

        // 1. Lv. 119 -> Lv. 120 + 2 Honor Levels (34370 + 5320 + 5320 + 100 = 45110 TeamExp)
        const long uid1 = 99_993;
        AscNet.Common.Database.Player p1 = CreateDrawCompatibilityPlayer(uid1);
        p1.PlayerData.Level = 119;
        p1.PlayerData.HonorLevel = 1;
        Inventory inv1 = CreateDrawCompatibilityInventory(uid1, [new Item { Id = Inventory.TeamExp, Count = 45110 }, new Item { Id = Inventory.Coin, Count = 0 }]);
        using (LoopbackSessionHarness h = new(CreateDrawCompatibilityCharacter(uid1), p1, inv1, "honor-level-1"))
        {
            h.Session.stage = CreateLoginAccountCompatibilityStage(uid1);
            AssertEqual(false, SessionExtensions.IsHonorLevelOpen(p1), "HonorLevel closed at Lv. 119");

            h.Session.ExpSanityCheck();

            AssertEqual(120L, p1.PlayerData.Level, "Player leveled up to 120");
            AssertEqual(3L, p1.PlayerData.HonorLevel, "HonorLevel rolled over twice (1 -> 3)");
            AssertEqual(100L, inv1.Items.First(x => x.Id == Inventory.TeamExp).Count, "Remaining TeamExp after rollover is 100");
            AssertEqual(true, SessionExtensions.IsHonorLevelOpen(p1), "HonorLevel open at Lv. 120");
            AssertEqual(50, SessionExtensions.GetMaxFriendCount(p1), "MaxFriendCount at Lv. 120 HonorLevel 3 is 50");

            // Reward 400300 granted twice: 70002 x2, 70001 x6, Coin (1) +6000
            AssertEqual(2L, inv1.Items.FirstOrDefault(x => x.Id == 70002)?.Count ?? 0, "Reward 400300 item 70002 granted x2");
            AssertEqual(6L, inv1.Items.FirstOrDefault(x => x.Id == 70001)?.Count ?? 0, "Reward 400300 item 70001 granted x6");
            AssertEqual(6000L, inv1.Items.FirstOrDefault(x => x.Id == Inventory.Coin)?.Count ?? 0, "Reward 400300 Coin granted x2 (+6000)");

            // NotifyPlayerLevel(120), NotifyItemDataList(exp+AP), NotifyMentorChangeData, NotifyItemDataList(exp), NotifyItemDataList(rewards), NotifyHonorLevel(3)
            List<(string Name, byte[] Content)> pushes = ReadPushes(h, 6);
            var lvlPush = pushes.Where(p => p.Name == "NotifyPlayerLevel")
                .Select(p => MessagePackSerializer.Deserialize<NotifyPlayerLevel>(p.Content)).ToList();
            var honorPush = pushes.Where(p => p.Name == "NotifyHonorLevel")
                .Select(p => MessagePackSerializer.Deserialize<NotifyHonorLevel>(p.Content)).ToList();
            AssertEqual(true, lvlPush.Any(p => p.Level == 120), "NotifyPlayerLevel(120) pushed");
            AssertEqual(true, honorPush.Any(p => p.HonorLevel == 3), "NotifyHonorLevel(3) pushed");
        }

        // 2. Already Lv. 120 HonorLevel 1 -> 2 (exact 5320 TeamExp)
        const long uid2 = 99_994;
        AscNet.Common.Database.Player p2 = CreateDrawCompatibilityPlayer(uid2);
        p2.PlayerData.Level = 120;
        p2.PlayerData.HonorLevel = 1;
        Inventory inv2 = CreateDrawCompatibilityInventory(uid2, [new Item { Id = Inventory.TeamExp, Count = 5320 }, new Item { Id = Inventory.Coin, Count = 0 }]);
        using (LoopbackSessionHarness h = new(CreateDrawCompatibilityCharacter(uid2), p2, inv2, "honor-level-2"))
        {
            h.Session.stage = CreateLoginAccountCompatibilityStage(uid2);
            h.Session.ExpSanityCheck();

            AssertEqual(2L, p2.PlayerData.HonorLevel, "HonorLevel 1 -> 2");
            AssertEqual(0L, inv2.Items.First(x => x.Id == Inventory.TeamExp).Count, "Exact TeamExp consumed");
            AssertEqual(1L, inv2.Items.FirstOrDefault(x => x.Id == 70002)?.Count ?? 0, "Reward 400300 item 70002 granted x1");
            AssertEqual(3L, inv2.Items.FirstOrDefault(x => x.Id == 70001)?.Count ?? 0, "Reward 400300 item 70001 granted x1");
            AssertEqual(3000L, inv2.Items.FirstOrDefault(x => x.Id == Inventory.Coin)?.Count ?? 0, "Reward 400300 Coin granted x1");

            // NotifyItemDataList(exp), NotifyItemDataList(rewards), NotifyHonorLevel(2)
            List<(string Name, byte[] Content)> pushes = ReadPushes(h, 3);
            var honorPush = pushes.Where(p => p.Name == "NotifyHonorLevel")
                .Select(p => MessagePackSerializer.Deserialize<NotifyHonorLevel>(p.Content)).ToList();
            AssertEqual(true, honorPush.Any(p => p.HonorLevel == 2), "NotifyHonorLevel(2) pushed");
        }

        // 3. Cap at HonorLevel 1000
        const long uid3 = 99_995;
        AscNet.Common.Database.Player p3 = CreateDrawCompatibilityPlayer(uid3);
        p3.PlayerData.Level = 120;
        p3.PlayerData.HonorLevel = 1000;
        Inventory inv3 = CreateDrawCompatibilityInventory(uid3, [new Item { Id = Inventory.TeamExp, Count = 100_000 }]);
        using (LoopbackSessionHarness h = new(CreateDrawCompatibilityCharacter(uid3), p3, inv3, "honor-level-cap"))
        {
            h.Session.stage = CreateLoginAccountCompatibilityStage(uid3);
            h.Session.ExpSanityCheck();
            AssertEqual(1000L, p3.PlayerData.HonorLevel, "HonorLevel capped at 1000");
            AssertEqual(100_000L, inv3.Items.First(x => x.Id == Inventory.TeamExp).Count, "TeamExp untouched at HonorLevel cap");
        }

        // 4. Out-of-bounds HonorLevel (> 1000) clamped safely without pushing ignored downward NotifyHonorLevel
        const long uid4 = 99_996;
        AscNet.Common.Database.Player p4 = CreateDrawCompatibilityPlayer(uid4);
        p4.PlayerData.Level = 120;
        p4.PlayerData.HonorLevel = 1500;
        Inventory inv4 = CreateDrawCompatibilityInventory(uid4, [new Item { Id = Inventory.TeamExp, Count = 0 }]);
        using (LoopbackSessionHarness h = new(CreateDrawCompatibilityCharacter(uid4), p4, inv4, "honor-level-clamp"))
        {
            h.Session.stage = CreateLoginAccountCompatibilityStage(uid4);
            h.Session.ExpSanityCheck();
            AssertEqual(1000L, p4.PlayerData.HonorLevel, "HonorLevel > 1000 clamped to 1000");
            AssertEqual(50, SessionExtensions.GetMaxFriendCount(p4), "GetMaxFriendCount safe after clamp");
            AssertEqual(false, h.TryReadAvailablePacket("no downward honor push", out _), "no downward NotifyHonorLevel push");
        }

        // 5. Condition 10117 (844002: Honor Rank 1) evaluated via BigWorldConditionService / CommanderModule
        AscNet.Common.Database.Player c119 = new() { PlayerData = new() { Level = 119, HonorLevel = 1 } };
        AscNet.Common.Database.Player c120 = new() { PlayerData = new() { Level = 120, HonorLevel = 1 } };
        AscNet.Common.Database.Player c120Zero = new() { PlayerData = new() { Level = 120, HonorLevel = 0 } };
        AssertEqual(false, CommanderModule.CheckCondition(c119, 844002), "Condition 844002 (10117: Honor 1) false at Lv. 119");
        AssertEqual(true, CommanderModule.CheckCondition(c120, 844002), "Condition 844002 (10117: Honor 1) true at Lv. 120 Honor 1");
        AssertEqual(true, CommanderModule.CheckCondition(c120Zero, 844002), "Condition 844002 (10117: Honor 1) treats Honor 0 as 1 at Lv. 120");

        Console.WriteLine("Honor level compatibility tests passed.");
    }
}
