using System.Reflection;
using AscNet.Common.Database;
using AscNet.Common.Database.Models;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer;
using AscNet.GameServer.Game;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.client.activitycenter;
using AscNet.Table.V2.client.functional;
using AscNet.Table.V2.share.headportrait;
using AscNet.Table.V2.share.passport;
using AscNet.Table.V2.share.pay;
using AscNet.Table.V2.share.photomode;
using AscNet.Table.V2.share.reward;
using AscNet.Table.V2.share.wheelchairmanual;
using MessagePack;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Newtonsoft.Json.Linq;
using ItemUseRequest = AscNet.GameServer.Handlers.ItemUseRequest;
using ItemUseResponse = AscNet.GameServer.Handlers.ItemUseResponse;

namespace AscNet.Test;

internal static partial class Program
{
    public static void ValidateV70CoreCompatibility()
    {
        PacketFactory.LoadPacketHandlers();
        ValidateV70MainUiSkinAndBundles();
        ValidateV70EvolutionHeadPortraits();
        ValidateV70AccumulatedPayAndPurchaseInfo();
        ValidateV70WheelchairManualAndLotto();
        ValidateV70AvailabilityAndPassportS49();
        ValidateV70DrawCatalogAndFateExclusion();
        ValidateV70RewardWiring();
        Console.WriteLine("V70 core runtime compatibility check passed.");
    }

    private static void ValidateV70MainUiSkinAndBundles()
    {
        using MongoCollectionOverride storage = MongoCollectionOverride.InstallForBiancaCompatibility(
            out RecordingMongoCollectionProxy<Player> players,
            out _,
            out _,
            out _);

        // RewardType enum & ID-range resolution for 35..38
        AssertEqual(RewardType.RelinkItem, RewardHandler.GetRewardType(new RewardGoodsTable { TemplateId = 34_000_001 }), "34M resolves to RelinkItem(35)");
        AssertEqual(RewardType.MainUiSkin, RewardHandler.GetRewardType(new RewardGoodsTable { TemplateId = 35_000_002 }), "35M resolves to MainUiSkin(36)");
        AssertEqual(RewardType.BigWorldMainlineItem, RewardHandler.GetRewardType(new RewardGoodsTable { TemplateId = 36_000_001 }), "36M resolves to BigWorldMainlineItem(37)");
        AssertEqual(RewardType.CommanderItem, RewardHandler.GetRewardType(new RewardGoodsTable { TemplateId = 37_000_001 }), "37M resolves to CommanderItem(38)");

        const long uid = 70_001;
        Player player = CreateDrawCompatibilityPlayer(uid);
        player.OwnedBackgroundIds = [14000005, 14000018];
        player.UseMainUiSkinId = 0;
        Inventory inventory = CreateDrawCompatibilityInventory(uid,
        [
            new Item { Id = 95502, Count = 1 }, // [Peaceful Courtyard] Bundle -> 14000002 + 35000002
            new Item { Id = 95519, Count = 1 }, // [The First Spark] Bundle -> 14000019 + 35000019
        ]);
        using LoopbackSessionHarness harness = new(CreateDrawCompatibilityCharacter(uid), player, inventory, "v70-main-ui-skin", startClientLoop: false);
        harness.Session.stage = CreateLoginAccountCompatibilityStage(uid);

        MethodInfo buildLogin = RequiredMethod(
            RequiredAscNetGameServerType("AscNet.GameServer.Handlers.AccountModule"),
            "BuildNotifyLogin",
            BindingFlags.Static | BindingFlags.NonPublic,
            [typeof(Session)]);
        NotifyLogin firstLogin = (NotifyLogin)buildLogin.Invoke(null, [harness.Session])!;

        AssertEqual(35000001, firstLogin.UseMainUiSkinId, "default UseMainUiSkinId normalized to 35000001");
        AssertEqual(true, firstLogin.HaveMainUiSkinIds.Contains(35000001), "free skin 35000001 included");
        AssertEqual(true, firstLogin.HaveMainUiSkinIds.Contains(35000005), "background 14000005 backfills skin 35000005");
        AssertEqual(true, firstLogin.HaveMainUiSkinIds.Contains(35000018), "background 14000018 backfills skin 35000018");
        AssertEqual(false, firstLogin.HaveMainUiSkinIds.Contains(35000019), "unowned skin 35000019 not granted");
        AssertEqual(true, firstLogin.EvolutionHeadPortraitData is not null, "NotifyLogin includes EvolutionHeadPortraitData");
        AssertEqual(true, firstLogin.UrlContigDictionary is not null, "NotifyLogin includes UrlContigDictionary");
        AssertEqual(true, firstLogin.FashionActionCounts is not null, "NotifyLogin includes FashionActionCounts");

        // Idempotent second backfill makes zero mutations
        int countAfterFirst = player.OwnedMainUiSkinIds.Count;
        AssertEqual(false, MainUiSkinModule.BackfillFromOwnedBackgrounds(player, persist: false), "second backfill is idempotent no-op");
        AssertEqual(countAfterFirst, player.OwnedMainUiSkinIds.Count, "backfill does not duplicate owned skins");

        int seq = 70_100;
        ChangeMainUiSkinResponse Change(int skinId)
        {
            int id = seq++;
            InvokeRegisteredRequestHandler(nameof(ChangeMainUiSkinRequest), harness.Session, id, new ChangeMainUiSkinRequest { MainUiSkinId = skinId });
            return ReadResponsePayload<ChangeMainUiSkinResponse>(harness, id, nameof(ChangeMainUiSkinResponse), $"change skin {skinId}", maxPacketsToRead: 8);
        }

        AssertEqual(40001031, Change(99_999_999).Code, "unknown MainUiSkinId rejected with 40001031");
        AssertEqual(40001032, Change(35000019).Code, "unowned MainUiSkinId rejected with 40001032");
        AssertEqual(0, Change(35000005).Code, "equipping backfilled skin 35000005 succeeds");
        AssertEqual(35000005, player.UseMainUiSkinId, "equipped skin 35000005 updated on player");
        AssertEqual(0, Change(35000018).Code, "equipping distinct backfilled skin 35000018 succeeds");

        Player reloaded = BsonSerializer.Deserialize<Player>(players.LastReplacement!.ToBson());
        AssertEqual(35000018, reloaded.UseMainUiSkinId, "UseMainUiSkinId persists across BSON reload");
        AssertEqual(true, reloaded.OwnedMainUiSkinIds.Contains(35000005) && reloaded.OwnedMainUiSkinIds.Contains(35000018),
            "backfilled OwnedMainUiSkinIds persist across BSON reload");

        // Use two distinct [Scene] Bundle items (95502 and 95519) -> grants Background + MainUiSkin and pushes both notifies
        foreach ((int bundleId, int expectedBg, int expectedSkin) in new[] { (95502, 14000002, 35000002), (95519, 14000019, 35000019) })
        {
            int id = seq++;
            InvokeRegisteredRequestHandler(nameof(ItemUseRequest), harness.Session, id, new ItemUseRequest { Id = bundleId, Count = 1 });
            bool sawBgPush = false;
            bool sawSkinPush = false;
            ItemUseResponse? useRes = null;
            for (int step = 0; step < 32; step++)
            {
                Packet packet = harness.ReadPacket($"scene bundle {bundleId}");
                if (packet.Type == Packet.ContentType.Push)
                {
                    Packet.Push push = MessagePackSerializer.Deserialize<Packet.Push>(packet.Content);
                    if (push.Name == nameof(NotifyAddBackground))
                    {
                        var bg = MessagePackSerializer.Deserialize<NotifyAddBackground>(push.Content);
                        if (bg.BackgroundId == expectedBg) sawBgPush = true;
                    }
                    else if (push.Name == nameof(NotifyAddMainUiSkin))
                    {
                        var skin = MessagePackSerializer.Deserialize<NotifyAddMainUiSkin>(push.Content);
                        if (skin.MainUiSkinId == expectedSkin) sawSkinPush = true;
                    }
                    continue;
                }
                Packet.Response res = MessagePackSerializer.Deserialize<Packet.Response>(packet.Content);
                AssertEqual(id, res.Id, $"bundle {bundleId} response correlation");
                useRes = MessagePackSerializer.Deserialize<ItemUseResponse>(res.Content);
                break;
            }
            AssertEqual(true, useRes is not null && useRes.Code == 0, $"scene bundle {bundleId} succeeds");
            AssertEqual(true, sawBgPush, $"scene bundle {bundleId} pushes NotifyAddBackground({expectedBg}) before response");
            AssertEqual(true, sawSkinPush, $"scene bundle {bundleId} pushes NotifyAddMainUiSkin({expectedSkin}) before response");
            AssertEqual(true, player.OwnedBackgroundIds.Contains(expectedBg), $"bundle {bundleId} persists background {expectedBg}");
            AssertEqual(true, player.OwnedMainUiSkinIds.Contains(expectedSkin), $"bundle {bundleId} persists skin {expectedSkin}");
            AssertEqual(0, Change(expectedSkin).Code, $"newly granted skin {expectedSkin} can be equipped");
        }

        // Duplicate MainUiSkin conversion: MainUiSkin.tsv ConvertItemId (49) x ConvertItemCount (8)
        long convertItemBefore = inventory.Items.FirstOrDefault(i => i.Id == 49)?.Count ?? 0;

        // 1) Already-owned free skin 35000001 converts to 49 x 8 (no NotifyAddMainUiSkin push)
        List<Reward> resolvedFree = RewardHandler.ResolveRewards(
            [new Reward { Id = 35000001, Count = 1, Type = RewardType.MainUiSkin }],
            harness.Session);
        AssertEqual((49, 8, RewardType.Item, 35000001),
            (resolvedFree.Single().Id, resolvedFree.Single().Count, resolvedFree.Single().Type, resolvedFree.Single().ConvertFrom),
            "ResolveRewards converts duplicate free MainUiSkin to ConvertItemId 49 x 8 with ConvertFrom");
        RewardApplicationResult dupFree = RewardHandler.ApplyRewards(
            [new RewardGoodsTable { Id = 901, TemplateId = 35000001, Count = 1 }],
            harness.Session);
        AssertEqual(0, dupFree.MainUiSkinIds.Count, "duplicate free MainUiSkin does not emit NotifyAddMainUiSkin");
        AssertEqual(true, dupFree.ItemData.ItemDataList.Any(i => i.Id == 49), "duplicate free MainUiSkin emits NotifyItemDataList for ConvertItemId 49");
        AssertEqual(convertItemBefore + 8, inventory.Items.Single(i => i.Id == 49).Count, "duplicate free MainUiSkin converts to 49 x 8");

        // 2) Already-owned unlocked skin 35000002 via ApplyRewardsOnceAndPersist converts once and stays idempotent on replay
        RewardGrant[] dupOnce = [new RewardGrant("v70-dup-skin-35000002", [new RewardGoodsTable { Id = 902, TemplateId = 35000002, Count = 1 }])];
        RewardApplicationResult dupOwnedFirst = RewardHandler.ApplyRewardsOnceAndPersist(dupOnce, harness.Session);
        AssertEqual(0, dupOwnedFirst.MainUiSkinIds.Count, "duplicate owned MainUiSkin does not emit NotifyAddMainUiSkin");
        AssertEqual(35000002, dupOwnedFirst.ResolvedRewards.Single().ConvertFrom, "ApplyRewardsOnceAndPersist records ConvertFrom for duplicate MainUiSkin");
        AssertEqual(convertItemBefore + 16, inventory.Items.Single(i => i.Id == 49).Count, "duplicate owned MainUiSkin converts to 49 x 8");
        RewardHandler.ApplyRewardsOnceAndPersist(dupOnce, harness.Session);
        AssertEqual(convertItemBefore + 16, inventory.Items.Single(i => i.Id == 49).Count, "duplicate owned MainUiSkin replay does not double-convert");

        // 3) Unowned skin 35000006 with Count = 2 unlocks skin once and converts 1 extra copy to 49 x 8
        AssertEqual(false, player.OwnedMainUiSkinIds.Contains(35000006), "skin 35000006 starts unowned");
        RewardApplicationResult multiSkin = RewardHandler.ApplyRewards(
            [new RewardGoodsTable { Id = 903, TemplateId = 35000006, Count = 2 }],
            harness.Session);
        AssertEqual(true, player.OwnedMainUiSkinIds.Contains(35000006), "Count=2 unowned MainUiSkin unlocks skin");
        AssertEqual(true, multiSkin.MainUiSkinIds.Contains(35000006), "Count=2 unowned MainUiSkin emits NotifyAddMainUiSkin");
        AssertEqual(convertItemBefore + 24, inventory.Items.Single(i => i.Id == 49).Count, "Count=2 unowned MainUiSkin converts extra copy to 49 x 8");
    }

    private static void ValidateV70EvolutionHeadPortraits()
    {
        using MongoCollectionOverride storage = MongoCollectionOverride.InstallForDailySignInCompatibility(
            out RecordingMongoCollectionProxy<Player> players,
            out _,
            out _);

        List<EvolutionHeadPortraitLinkTable> links = TableReaderV2.Parse<EvolutionHeadPortraitLinkTable>()
            .OrderBy(row => row.CharacterId).ToList();
        AssertEqual(true, links.Count >= 2, "EvolutionHeadPortraitLink table has multiple entries");
        EvolutionHeadPortraitLinkTable first = links[0];
        EvolutionHeadPortraitLinkTable second = links[1];

        const long uid = 70_002;
        Player player = CreateDrawCompatibilityPlayer(uid);
        Character character = CreateDrawCompatibilityCharacter(uid);
        Inventory inventory = CreateDrawCompatibilityInventory(uid, []);
        using LoopbackSessionHarness harness = new(character, player, inventory, "v70-evo-portrait", startClientLoop: false);
        harness.Session.stage = CreateLoginAccountCompatibilityStage(uid);

        int seq = 70_200;
        ReceiveEvolutionHeadPortraitRewardResponse ClaimReward(int headPortraitId, out bool sawHeadPush, out NotifyEvolutionHeadPortraitData? evoPush)
        {
            int id = seq++;
            sawHeadPush = false;
            evoPush = null;
            InvokeRegisteredRequestHandler(nameof(ReceiveEvolutionHeadPortraitRewardRequest), harness.Session, id,
                new ReceiveEvolutionHeadPortraitRewardRequest { HeadPortraitId = headPortraitId });
            for (int step = 0; step < 32; step++)
            {
                Packet packet = harness.ReadPacket("evo portrait claim");
                if (packet.Type == Packet.ContentType.Push)
                {
                    Packet.Push push = MessagePackSerializer.Deserialize<Packet.Push>(packet.Content);
                    if (push.Name == nameof(NotifyHeadPortraitInfos))
                        sawHeadPush = true;
                    else if (push.Name == nameof(NotifyEvolutionHeadPortraitData))
                        evoPush = MessagePackSerializer.Deserialize<NotifyEvolutionHeadPortraitData>(push.Content);
                    continue;
                }
                Packet.Response res = MessagePackSerializer.Deserialize<Packet.Response>(packet.Content);
                AssertEqual(id, res.Id, "evo claim correlation");
                return MessagePackSerializer.Deserialize<ReceiveEvolutionHeadPortraitRewardResponse>(res.Content);
            }
            throw new InvalidDataException("Missing ReceiveEvolutionHeadPortraitRewardResponse.");
        }

        ConsumeEvolutionHeadPortraitEffectResponse ConsumeEffect(int characterId, out NotifyEvolutionHeadPortraitData? evoPush)
        {
            int id = seq++;
            evoPush = null;
            InvokeRegisteredRequestHandler(nameof(ConsumeEvolutionHeadPortraitEffectRequest), harness.Session, id,
                new ConsumeEvolutionHeadPortraitEffectRequest { CharacterId = characterId });
            for (int step = 0; step < 32; step++)
            {
                Packet packet = harness.ReadPacket("evo effect consume");
                if (packet.Type == Packet.ContentType.Push)
                {
                    Packet.Push push = MessagePackSerializer.Deserialize<Packet.Push>(packet.Content);
                    if (push.Name == nameof(NotifyEvolutionHeadPortraitData))
                        evoPush = MessagePackSerializer.Deserialize<NotifyEvolutionHeadPortraitData>(push.Content);
                    continue;
                }
                Packet.Response res = MessagePackSerializer.Deserialize<Packet.Response>(packet.Content);
                AssertEqual(id, res.Id, "evo effect correlation");
                return MessagePackSerializer.Deserialize<ConsumeEvolutionHeadPortraitEffectResponse>(res.Content);
            }
            throw new InvalidDataException("Missing ConsumeEvolutionHeadPortraitEffectResponse.");
        }

        // Reject unknown and unqualified
        AssertEqual(20055401, ClaimReward(99_999_999, out _, out _).Code, "unknown evolution portrait rejects with 20055401");
        AssertEqual(20055402, ClaimReward(first.HeadPortraitId, out _, out _).Code, "unowned character rejects with 20055402");
        AssertEqual(20055401, ConsumeEffect(99_999_999, out _).Code, "unknown character effect consume rejects with 20055401");
        AssertEqual(20055402, ConsumeEffect(first.CharacterId, out _).Code, "unowned character effect consume rejects with 20055402");

        // Add character below SSS+ (Quality = 5) -> still rejected
        var addedFirst = character.AddCharacter((uint)first.CharacterId);
        addedFirst.Character.Quality = 5;
        AssertEqual(20055402, ClaimReward(first.HeadPortraitId, out _, out _).Code, "SSS (Quality=5) character still rejects");

        // Promote both distinct characters to SSS+ (Quality = 6) and claim
        addedFirst.Character.Quality = 6;
        var addedSecond = character.AddCharacter((uint)second.CharacterId);
        addedSecond.Character.Quality = 6;

        foreach (EvolutionHeadPortraitLinkTable link in new[] { first, second })
        {
            var claimed = ClaimReward(link.HeadPortraitId, out bool sawHeadPush, out NotifyEvolutionHeadPortraitData? evoPush);
            AssertEqual(0, claimed.Code, $"SSS+ character {link.CharacterId} claim succeeds");
            AssertEqual(true, claimed.RewardGoods.Any(g => g.TemplateId == link.HeadPortraitId), $"claim returns RewardGoods for {link.HeadPortraitId}");
            AssertEqual(true, sawHeadPush, $"claim pushes NotifyHeadPortraitInfos for {link.HeadPortraitId}");
            AssertEqual(true, evoPush?.Data.ReceivedCharacterIds.Contains(link.CharacterId) == true, $"claim pushes NotifyEvolutionHeadPortraitData for {link.CharacterId}");
            AssertEqual(true, player.HeadPortraits.Any(h => h.Id == link.HeadPortraitId), $"portrait {link.HeadPortraitId} unlocked on player");
            AssertEqual(20055403, ClaimReward(link.HeadPortraitId, out _, out _).Code, $"repeat claim for {link.CharacterId} rejects with 20055403");

            var consumed = ConsumeEffect(link.CharacterId, out NotifyEvolutionHeadPortraitData? effectPush);
            AssertEqual(0, consumed.Code, $"effect consume for {link.CharacterId} succeeds");
            AssertEqual(true, effectPush?.Data.ConsumedEffectCharacterIds.Contains(link.CharacterId) == true, $"effect consume pushes NotifyEvolutionHeadPortraitData for {link.CharacterId}");
            AssertEqual(0, ConsumeEffect(link.CharacterId, out _).Code, $"repeat effect consume for {link.CharacterId} is idempotent");
        }

        Player reloaded = BsonSerializer.Deserialize<Player>(players.LastReplacement!.ToBson());
        AssertEqual(true, reloaded.EvolutionHeadPortraitReceivedCharacterIds.Contains(first.CharacterId)
            && reloaded.EvolutionHeadPortraitReceivedCharacterIds.Contains(second.CharacterId),
            "EvolutionHeadPortraitReceivedCharacterIds persists across BSON reload");
        AssertEqual(true, reloaded.EvolutionHeadPortraitConsumedEffectCharacterIds.Contains(first.CharacterId)
            && reloaded.EvolutionHeadPortraitConsumedEffectCharacterIds.Contains(second.CharacterId),
            "EvolutionHeadPortraitConsumedEffectCharacterIds persists across BSON reload");

        // Pre-existing SSS+ characters auto-unlock animated portraits on login reconciliation while SSS stays locked.
        AssertEqual(true, links.Count >= 3, "EvolutionHeadPortraitLink table has at least 3 entries");
        EvolutionHeadPortraitLinkTable third = links[2];
        Player existingPlayer = CreateDrawCompatibilityPlayer(70_009);
        Character existingChars = CreateDrawCompatibilityCharacter(70_009);
        existingChars.AddCharacter((uint)first.CharacterId).Character.Quality = 6;
        existingChars.AddCharacter((uint)second.CharacterId).Character.Quality = 6;
        existingChars.AddCharacter((uint)third.CharacterId).Character.Quality = 5;
        using LoopbackSessionHarness existingHarness = new(existingChars, existingPlayer, CreateDrawCompatibilityInventory(70_009, []), "v70-evo-reconcile", startClientLoop: false);
        existingHarness.Session.stage = CreateLoginAccountCompatibilityStage(70_009);
        List<HeadPortraitList> reconciledHeads = [];
        AssertEqual(true, EvolutionHeadPortraitModule.ReconcileOwnedCharacters(existingHarness.Session, reconciledHeads),
            "reconcile unlocks pre-existing SSS+ evolution portraits");
        AssertEqual(true, existingPlayer.HeadPortraits.Any(h => h.Id == first.HeadPortraitId)
            && existingPlayer.HeadPortraits.Any(h => h.Id == second.HeadPortraitId),
            "both SSS+ characters unlock their EvolutionHeadPortraitLink portraits");
        AssertEqual(false, existingPlayer.HeadPortraits.Any(h => h.Id == third.HeadPortraitId),
            "SSS (Quality=5) character does not unlock evolution portrait");
        AssertEqual(true, existingPlayer.EvolutionHeadPortraitReceivedCharacterIds.Contains(first.CharacterId)
            && existingPlayer.EvolutionHeadPortraitReceivedCharacterIds.Contains(second.CharacterId)
            && !existingPlayer.EvolutionHeadPortraitReceivedCharacterIds.Contains(third.CharacterId),
            "reconcile records received ids only for SSS+ characters");
        AssertEqual(false, EvolutionHeadPortraitModule.ReconcileOwnedCharacters(existingHarness.Session, []),
            "second reconcile is idempotent");

        // AccumulateExpend (Fledged Perfection) payload derives ActivityId from AccumulateExpendActivity + ActivityScheduleService.
        Dictionary<string, object?> openExpend = AccountModule.BuildAccumulateExpendPayload(DateTimeOffset.UtcNow);
        AssertEqual(8, Convert.ToInt32(openExpend["ActivityId"]), "AccumulateExpend active 7.0 activity is 8 (TimeId 52702)");
        IReadOnlyList<AscNet.GameServer.Game.ActivityScheduleEntry> prevEntries = AscNet.GameServer.Game.ActivityScheduleService.TestEntries;
        try
        {
            AscNet.GameServer.Game.ActivityScheduleService.TestEntries =
            [
                new AscNet.GameServer.Game.ActivityScheduleEntry(52702, 1000, 2000, "test-closed")
            ];
            Dictionary<string, object?> closedExpend = AccountModule.BuildAccumulateExpendPayload(DateTimeOffset.UtcNow);
            AssertEqual(0, Convert.ToInt32(closedExpend["ActivityId"]), "AccumulateExpend returns 0 when 52702 is closed");
        }
        finally
        {
            AscNet.GameServer.Game.ActivityScheduleService.TestEntries = prevEntries;
        }

        // Wrought in Crimson (DyeMerge activity 2, TaskTimeLimit 796, ConditionType 139000) tasks 100162..100173 claim non-empty RewardGoods.
        Player dyePlayer = CreateDrawCompatibilityPlayer(70_010);
        dyePlayer.DyeMerge = null!;
        var dyeAct2 = TableReaderV2.Parse<AscNet.Table.V2.share.miniactivity.dyemerge.DyeMergeActivityTable>().Single(r => r.Id == 2);
        AssertEqual(20425002, DyeMergeModule.TryEnter(dyePlayer, dyeAct2, 2021), "DyeMerge null state reconciles cleanly before chapter condition check");
        Inventory dyeInv = CreateDrawCompatibilityInventory(70_010, []);
        using LoopbackSessionHarness dyeHarness = new(CreateDrawCompatibilityCharacter(70_010), dyePlayer, dyeInv, "v70-dyemerge-claim", startClientLoop: false);
        dyeHarness.Session.stage = CreateLoginAccountCompatibilityStage(70_010);
        dyePlayer.DyeMerge = new DyeMergeState { ActivityId = 2, CompletedStageIds = [2011, 2012, 2013, 2014] };
        InvokeRegisteredRequestHandler(nameof(FinishMultiTaskRequest), dyeHarness.Session, 70_401,
            new FinishMultiTaskRequest { TaskIds = [100162, 100163] });
        FinishMultiTaskResponse? dyeClaim = null;
        for (int step = 0; step < 32; step++)
        {
            Packet pkt = dyeHarness.ReadPacket("dyemerge multi task claim");
            if (pkt.Type != Packet.ContentType.Response) continue;
            Packet.Response res = MessagePackSerializer.Deserialize<Packet.Response>(pkt.Content);
            AssertEqual(70_401, res.Id, "dyemerge multi task claim correlation");
            dyeClaim = MessagePackSerializer.Deserialize<FinishMultiTaskResponse>(res.Content);
            break;
        }
        AssertEqual(true, dyeClaim is not null && dyeClaim.Code == 0, "DyeMerge FinishMultiTaskRequest succeeds");
        AssertEqual("100162,100163", string.Join(",", dyeClaim!.SuccessTaskIds.Order()), "DyeMerge both achieved tasks succeed");
        AssertEqual(0, dyeClaim.NotDealTaskIds.Count, "DyeMerge no unclaimed tasks");
        AssertEqual(true, dyeClaim.RewardGoodsList.Count >= 2, "DyeMerge claim returns non-empty RewardGoodsList");
    }

    private static void ValidateV70AccumulatedPayAndPurchaseInfo()
    {
        using MongoCollectionOverride storage = MongoCollectionOverride.InstallForDailySignInCompatibility(
            out RecordingMongoCollectionProxy<Player> players,
            out _,
            out _);

        const long uid = 70_003;
        Player player = CreateDrawCompatibilityPlayer(uid);
        player.AccumulatedPayMoney = 30_000;
        Inventory inventory = CreateDrawCompatibilityInventory(uid, []);
        using LoopbackSessionHarness harness = new(CreateDrawCompatibilityCharacter(uid), player, inventory, "v70-accumulated-pay", startClientLoop: false);
        harness.Session.stage = CreateLoginAccountCompatibilityStage(uid);

        AccumulatedPayTable pay = TableReaderV2.Parse<AccumulatedPayTable>().Single(row => row.Type == 2);
        // Row 1 has 1 extra reward [1], Row 10 has 2 extra rewards [10, 15]
        AccumulatedPayRewardTable singleTier = TableReaderV2.Parse<AccumulatedPayRewardTable>().Single(row => row.Id == 1);
        AccumulatedPayRewardTable multiTier = TableReaderV2.Parse<AccumulatedPayRewardTable>().Single(row => row.Id == 10);
        AssertEqual(true, multiTier.ExtraPayRewardIds.Count >= 2, "tier 10 configures multiple ExtraPayRewardIds");

        int seq = 70_300;
        GetAccumulatePayResponse Claim(int rewardId, out JObject wireJson)
        {
            int id = seq++;
            InvokeRegisteredRequestHandler(nameof(GetAccumulatePayRequest), harness.Session, id,
                new GetAccumulatePayRequest { PayId = pay.Id, RewardId = rewardId });
            for (int step = 0; step < 32; step++)
            {
                Packet packet = harness.ReadPacket("accumulated pay claim");
                if (packet.Type == Packet.ContentType.Push) continue;
                Packet.Response res = MessagePackSerializer.Deserialize<Packet.Response>(packet.Content);
                AssertEqual(id, res.Id, "accumulated pay correlation");
                wireJson = JObject.Parse(MessagePackSerializer.ConvertToJson(res.Content));
                return MessagePackSerializer.Deserialize<GetAccumulatePayResponse>(res.Content);
            }
            throw new InvalidDataException("Missing GetAccumulatePayResponse.");
        }

        var singleRes = Claim(singleTier.Id, out JObject singleJson);
        AssertEqual(0, singleRes.Code, "tier 1 claim succeeds");
        AssertEqual(JTokenType.Array, singleJson["ExtraPayRewardIds"]?.Type, "wire response uses ExtraPayRewardIds array");
        AssertEqual(1, singleRes.ExtraPayRewardIds.Single(), "tier 1 returns [1]");

        var multiRes = Claim(multiTier.Id, out JObject multiJson);
        AssertEqual(0, multiRes.Code, "tier 10 multi-extra claim succeeds");
        AssertEqual(JTokenType.Array, multiJson["ExtraPayRewardIds"]?.Type, "multi-extra wire response uses ExtraPayRewardIds array");
        AssertEqual("10,15", string.Join(",", multiRes.ExtraPayRewardIds), "tier 10 returns all extra reward ids [10, 15]");
        AssertEqual(40001022, Claim(multiTier.Id, out _).Code, "repeat tier 10 claim rejected");

        Player reloaded = BsonSerializer.Deserialize<Player>(players.LastReplacement!.ToBson());
        AssertEqual(true, reloaded.AccumulatedExtraPayRewardIds.Contains(10) && reloaded.AccumulatedExtraPayRewardIds.Contains(15),
            "all ExtraPayRewardIds persist across BSON reload");

        // PurchaseInfo includes BaseMapAssetKey
        int listId = seq++;
        InvokeRegisteredRequestHandler(nameof(GetPurchaseListRequest), harness.Session, listId,
            new GetPurchaseListRequest { UiTypeList = [1, 2, 11] });
        var listRes = ReadResponsePayload<GetPurchaseListResponse>(harness, listId, nameof(GetPurchaseListResponse), "purchase list", maxPacketsToRead: 16);
        AssertEqual(0, listRes.Code, "GetPurchaseListRequest succeeds");
        AssertEqual(true, listRes.PurchaseInfoList.Count > 0, "GetPurchaseListRequest returns entries");
        Dictionary<dynamic, dynamic> firstPurchase = (Dictionary<dynamic, dynamic>)listRes.PurchaseInfoList[0];
        AssertEqual(true, firstPurchase.ContainsKey("BaseMapAssetKey"), "PurchaseInfo exposes BaseMapAssetKey");
    }

    private static void ValidateV70WheelchairManualAndLotto()
    {
        using MongoCollectionOverride storage = MongoCollectionOverride.InstallForDailySignInCompatibility(
            out RecordingMongoCollectionProxy<Player> players,
            out _,
            out _);

        const long uid = 70_004;
        Player player = CreateDrawCompatibilityPlayer(uid);
        player.PlayerData.Level = 80;
        var activity = TableReaderV2.Parse<WheelchairManualActivityTable>().Single();
        var manuals = TableReaderV2.Parse<WheelchairManualBattlePassManualTable>().ToDictionary(row => row.Id);
        int expId = WheelchairManualModule.ExperienceItemId;
        int costId = Convert.ToInt32(manuals[1002].ConsumeItemId);
        int cost = Convert.ToInt32(manuals[1002].ConsumeItemCount) + Convert.ToInt32(manuals[1003].ConsumeItemCount);
        Inventory inventory = CreateDrawCompatibilityInventory(uid,
        [
            new Item { Id = costId, Count = cost },
            new Item { Id = expId, Count = 1000 }, // promotes BP >= 10
        ]);
        using LoopbackSessionHarness harness = new(CreateDrawCompatibilityCharacter(uid), player, inventory, "v70-wheelchair", startClientLoop: false);
        harness.Session.stage = CreateLoginAccountCompatibilityStage(uid);

        // LottoManager supports LottoIds=[15, 24] even with LottoId=0
        AssertEqual(0, activity.LottoId, "7.0 WheelchairManualActivity has LottoId=0");
        AssertEqual(true, activity.LottoIds.Contains(15) && activity.LottoIds.Contains(24), "7.0 WheelchairManualActivity has LottoIds=[15, 24]");
        List<LottoInfoResponse.LottoInfo> lottoInfos = LottoManager.BuildInfos(player);
        AssertEqual(true, lottoInfos.Any(info => info.Id == 15), "LottoManager opens Lotto 15 via LottoIds/LottoIdTime");
        AssertEqual(true, lottoInfos.Any(info => info.Id == 24), "LottoManager opens Lotto 24 via LottoIds");

        WheelchairManualModule.RefreshProgress(harness.Session);
        int seq = 70_400;
        T Send<T>(string name, object? req)
        {
            int id = seq++;
            InvokeRegisteredRequestHandler(name, harness.Session, id, req);
            return ReadResponsePayload<T>(harness, id, typeof(T).Name, name, maxPacketsToRead: 32);
        }

        // Purchase both legacy senior (1002) and new 7.0 senior (1003)
        AssertEqual(0, Send<WheelchairManualPurchaseResponse>("WheelchairManualPurchaseRequest", new WheelchairManualPurchaseRequest { ManualId = 1002 }).Code,
            "purchase legacy senior 1002 succeeds");
        AssertEqual(0, Send<WheelchairManualPurchaseResponse>("WheelchairManualPurchaseRequest", new WheelchairManualPurchaseRequest { ManualId = 1003 }).Code,
            "purchase new 7.0 senior 1003 succeeds");
        AssertEqual(20236011, Send<WheelchairManualPurchaseResponse>("WheelchairManualPurchaseRequest", new WheelchairManualPurchaseRequest { ManualId = 1003 }).Code,
            "duplicate purchase of 1003 rejected");

        NotifyWheelchairManualActivity payload = WheelchairManualModule.BuildPayload(harness.Session, DateTimeOffset.UtcNow);
        AssertEqual(true, payload.IsSeniorManualUnlock, "legacy senior 1002 sets IsSeniorManualUnlock");
        AssertEqual(true, payload.UnlockSeniorManualIds.Contains(1003), "new senior 1003 appears in UnlockSeniorManualIds");

        // Claim 1002 (IsPastBp=1) -> PastRewardList[1002]
        var pastClaim = Send<WheelchairManualGetManualRewardResponse>("WheelchairManualGetManualRewardRequest",
            new WheelchairManualGetManualRewardRequest { ManualId = 1002 });
        AssertEqual(0, pastClaim.Code, "claim past BP 1002 succeeds");
        AssertEqual(0, pastClaim.RewardList.Count, "IsPastBp=1 rewards go to PastRewardList, not RewardList");
        AssertEqual(true, pastClaim.PastRewardList.ContainsKey(1002) && pastClaim.PastRewardList[1002].Count > 0,
            "PastRewardList[1002] contains claimed past BP rewards");

        // Claim 1001 (IsPastBp=0) at BP level >= 10 -> grants normal + addition reward (1010 -> 703209)
        var commonClaim = Send<WheelchairManualGetManualRewardResponse>("WheelchairManualGetManualRewardRequest",
            new WheelchairManualGetManualRewardRequest { ManualId = 1001 });
        AssertEqual(0, commonClaim.Code, "claim common BP 1001 succeeds");
        AssertEqual(true, commonClaim.RewardList.Count > 0, "IsPastBp=0 rewards populate RewardList");
        AssertEqual(0, commonClaim.PastRewardList.Count, "IsPastBp=0 claim leaves PastRewardList empty");

        NotifyWheelchairManualActivity afterClaim = WheelchairManualModule.BuildPayload(harness.Session, DateTimeOffset.UtcNow);
        AssertEqual(true, afterClaim.GetManualAdditionRewardIds.TryGetValue(1010, out List<int>? added1010) && added1010.Contains(703209),
            "BP level 10 addition reward 703209 tracked in GetManualAdditionRewardIds[1010]");

        // Claim 1003 (IsPastBp=0) -> RewardList
        var newSeniorClaim = Send<WheelchairManualGetManualRewardResponse>("WheelchairManualGetManualRewardRequest",
            new WheelchairManualGetManualRewardRequest { ManualId = 1003 });
        AssertEqual(0, newSeniorClaim.Code, "claim new senior BP 1003 succeeds");
        AssertEqual(true, newSeniorClaim.RewardList.Count > 0, "new senior BP 1003 rewards populate RewardList");

        Player reloaded = BsonSerializer.Deserialize<Player>(players.LastReplacement!.ToBson());
        AssertEqual(true, reloaded.WheelchairManualStates[activity.Id].UnlockSeniorManualIds.Contains(1003),
            "UnlockSeniorManualIds persists across BSON reload");
        AssertEqual(true, reloaded.WheelchairManualStates[activity.Id].ClaimedManualAdditionRewardIds[1010].Contains(703209),
            "ClaimedManualAdditionRewardIds persists across BSON reload");
    }

    private static void ValidateV70AvailabilityAndPassportS49()
    {
        DateTimeOffset now70 = DateTimeOffset.FromUnixTimeSeconds(1797340707); // 2026-12-15, inside 7.0

        // All 4 new 7.0 modes + 7.0 Event Hub & missing-calendar windows are OPEN
        int[] mustBeOpen =
        [
            913, 914,
            1292, 1305,
            42710,
            50950, // Race / ActivityChat
            52000, 52101, 52102, 52103, 52104, 52105, 52106, 52107, 52112, 52113, 52114,
            52301, 52304,
            52500, 52504,
            52702,
            52801, 52804, 52805, 52811, 52815,
            52903,
            52904, // BigWorld Mainline
            52905, 52906, 52907,
            52920, // Passport S49 ExTimeId
            52921, // DlcRelink
            52935, 52936
        ];
        foreach (int timeId in mustBeOpen)
            AssertEqual(true, ActivityScheduleService.IsOpen(timeId, now70), $"7.0 TimeId {timeId} is open");

        // H5 / external URL promos, unserved DiceGame Placeholder_ gates, and removed 4.9 SignIn 51910 (SignMainV409.prefab) STAY CLOSED
        int[] mustStayClosed = [51021, 51910, 52108, 52109, 52110, 52908, 52909, 52911];
        foreach (int timeId in mustStayClosed)
            AssertEqual(false, ActivityScheduleService.IsOpen(timeId, now70), $"closed TimeId {timeId} stays closed");

        Player signInProbe = CreateDrawCompatibilityPlayer(70_120);
        signInProbe.PlayerData.Level = 80;
        List<SignInfo> loginSigns = SignInModule.BuildLoginSignInfos(signInProbe, now70);
        AssertEqual(false, loginSigns.Any(s => s.Id == 120), "removed 4.9 SignIn 120 (SignMainV409.prefab) is not pushed on login");
        foreach (int v70SignId in new[] { 122, 123, 124, 125 })
            AssertEqual(true, loginSigns.Any(s => s.Id == v70SignId), $"7.0 SignIn {v70SignId} is pushed on login");

        // Generic ActivityCenter derivation check
        Dictionary<int, SkipFunctionalTable> skips = TableReaderV2.Parse<SkipFunctionalTable>()
            .GroupBy(row => row.SkipId).ToDictionary(group => group.Key, group => group.First());
        foreach (ActivityCenterTable row in TableReaderV2.Parse<ActivityCenterTable>().Where(r => r.TemporaryShowTime > 0))
        {
            bool isUnserved = skips.TryGetValue(row.SkipTo, out SkipFunctionalTable? skip)
                && (skip.Origin == 9
                    || string.Equals(skip.UiName, "XReCallActivity", StringComparison.Ordinal)
                    || string.Equals(skip.UiName, "SkipToDiceGame", StringComparison.Ordinal));
            AssertEqual(!isUnserved, ActivityScheduleService.IsOpen(row.TemporaryShowTime, now70),
                $"ActivityCenter Id={row.Id} TST={row.TemporaryShowTime} open={!isUnserved}");
        }

        // Passport Season 49 chaining + 7 weekly rounds
        PassportActivityTable s48 = TableReaderV2.Parse<PassportActivityTable>().Single(row => row.Id == 48);
        PassportActivityTable s49 = TableReaderV2.Parse<PassportActivityTable>().Single(row => row.Id == 49);
        AssertEqual(true, ActivityScheduleService.TryGet(s48.TimeId!.Value, out ActivityScheduleEntry w48), "Passport S48 has chained window");
        AssertEqual(true, ActivityScheduleService.TryGet(s49.TimeId!.Value, out ActivityScheduleEntry w49), "Passport S49 has chained window");
        AssertEqual(w48.EndTime, w49.StartTime, "Passport S49 starts exactly when S48 ends");
        AssertEqual(true, w49.StartTime > 0 && w49.IsOpen(now70), "Passport S49 has dated start and is open on 2026-12-15");
        var rounds = ActivityScheduleService.PassportRoundWindows(s49);
        AssertEqual(7, rounds.Count, "Passport S49 emits 7 weekly rounds");
        AssertEqual(52913L, rounds[0].TimeId, "Passport S49 round 1 is 52913");
        AssertEqual(52919L, rounds[6].TimeId, "Passport S49 round 7 is 52919");
    }

    private static void ValidateV70DrawCatalogAndFateExclusion()
    {
        DateTimeOffset now70 = DateTimeOffset.FromUnixTimeSeconds(1797340707); // 2026-12-15, inside 7.0
        Type manager = RequiredAscNetGameServerType("AscNet.GameServer.Game.DrawManager");
        FieldInfo clock = manager.GetField("UtcNow", BindingFlags.NonPublic | BindingFlags.Static)!;
        Func<DateTimeOffset> prior = (Func<DateTimeOffset>)clock.GetValue(null)!;
        MethodInfo groupInfos = RequiredMethod(manager, "GetDrawGroupInfos", BindingFlags.Static | BindingFlags.Public, [typeof(Player)]);
        MethodInfo drawInfo = RequiredMethod(manager, "GetDrawInfoById", BindingFlags.Static | BindingFlags.Public, [typeof(int), typeof(Player)]);
        MethodInfo rewardReady = manager.GetMethod("HasRewardConfiguration", BindingFlags.Public | BindingFlags.Static)!;
        Player player = CreateDrawCompatibilityPlayer(70_090);

        try
        {
            clock.SetValue(null, (Func<DateTimeOffset>)(() => now70));
            List<DrawGroupInfo> groups = (List<DrawGroupInfo>)groupInfos.Invoke(null, [player])!;

            // Group 11 MUST use Tag=8 (Phylotree Nexus) and offer Chaos (1536) + Lucia rerun (1546)
            DrawGroupInfo group11 = groups.Single(g => g.Id == 11);
            AssertEqual(8, group11.Tag, "7.0 Chaos/Lucia themed banner group uses DrawTabs Tag=8 (Phylotree Nexus)");
            AssertEqual(true, group11.OptionalDrawIdList.Contains(1536), "Chaos banner 1536 is active in group 11");
            AssertEqual(true, group11.OptionalDrawIdList.Contains(1546), "Lucia rerun banner 1546 is active in group 11");
            AssertEqual(false, group11.OptionalDrawIdList.Contains(1526), "4.9 banner 1526 expired before 7.0");

            foreach ((int groupId, int drawId, int target) in new[]
            {
                (11, 1536, 1441003),
                (11, 1546, 1021007),
                (4, 385, 2716001),
                (4, 386, 2656001),
                (22, 7075, 16450000),
                (22, 7076, 16390000),
            })
            {
                DrawGroupInfo group = groups.Single(g => g.Id == groupId);
                AssertEqual(true, group.OptionalDrawIdList.Contains(drawId), $"7.0 draw {drawId} offered in group {groupId}");
                DrawInfo? draw = (DrawInfo?)drawInfo.Invoke(null, [drawId, player]);
                AssertEqual(true, draw is not null && draw.ResourceIds[1] == target, $"7.0 draw {drawId} targets {target}");
                AssertEqual(true, (bool)rewardReady.Invoke(null, [drawId])!, $"7.0 draw {drawId} has reward configuration");
            }

            // 7th Anniversary Limited (Group 17, Draw 5125, TimeId 52113): 100% Up selectable S-rank banner
            DrawGroupInfo group17 = groups.Single(g => g.Id == 17);
            AssertEqual(3, group17.Tag, "7.0 Anniversary Limited group 17 uses DrawTabs Tag=3 (Rerun)");
            AssertEqual(true, group17.OptionalDrawIdList.Contains(5125), "Anniversary Limited draw 5125 is active in group 17");
            AssertEqual(60, group17.MaxBottomTimes, "Anniversary Limited group 17 has 60-pull S-rank pity");
            AssertEqual(50005, group17.UseItemId, "Anniversary Limited group 17 uses Event Construct R&D Ticket 50005");
            DrawInfo? draw5125 = (DrawInfo?)drawInfo.Invoke(null, [5125, player]);
            AssertEqual(true, draw5125 is not null && draw5125.Banner.EndsWith("DrawCollaborationV700Zhounian01.prefab", StringComparison.Ordinal),
                "Anniversary Limited draw 5125 uses V700 anniversary banner prefab");
            AssertEqual(true, (bool)rewardReady.Invoke(null, [5125])!, "Anniversary Limited draw 5125 has reward configuration");

            MethodInfo adjustInfos = RequiredMethod(manager, "GetDrawAdjustActivityInfos", BindingFlags.Static | BindingFlags.Public, [typeof(Player)]);
            MethodInfo setTarget = RequiredMethod(manager, "SetMemberTargetCalibration", BindingFlags.Static | BindingFlags.Public, [typeof(Player), typeof(int), typeof(int)]);
            MethodInfo hasSelection = RequiredMethod(manager, "HasValidDrawSelection", BindingFlags.Static | BindingFlags.Public, [typeof(Player), typeof(int)]);
            MethodInfo drawCard = RequiredMethod(manager, "DrawDraw", BindingFlags.Static | BindingFlags.Public, [typeof(Player), typeof(int), typeof(int)]);
            MethodInfo getPityRound = manager.GetMethod("GetPityRound", BindingFlags.Static | BindingFlags.NonPublic)!;

            List<DrawAdjustActivityInfo> adjusts = (List<DrawAdjustActivityInfo>)adjustInfos.Invoke(null, [player])!;
            DrawAdjustActivityInfo annivAdjust = adjusts.Single(a => a.DrawGroupId == 17);
            AssertEqual(0, annivAdjust.AdjustTimes, "Anniversary Limited allows unlimited 100% Up triggers");
            AssertEqual(0, annivAdjust.MaxSwitchDrawIdCount, "Anniversary Limited allows unlimited target switches");
            AssertEqual(0, annivAdjust.TargetId, "Anniversary Limited starts unselected");
            AssertEqual(true, annivAdjust.EffectTargetTemplateIds.Count >= 40
                && annivAdjust.EffectTargetTemplateIds.Contains(1061003)
                && annivAdjust.EffectTargetTemplateIds.Contains(1401003),
                "Anniversary Limited selectable pool comes from DrawPreview 5125 S-ranks");
            AssertEqual(false, (bool)hasSelection.Invoke(null, [player, 5125])!, "Anniversary Limited rejects draws before target selection");
            AssertEqual(0, ((List<RewardGoods>)drawCard.Invoke(null, [player, 5125, 0])!).Count, "DrawDraw returns empty before target selection");

            // Persist selection + distinct-input 100% Up pity verification
            Player.collection.DeleteOne(doc => doc.PlayerData.Id == player.PlayerData.Id);
            Player.collection.InsertOne(player);
            try
            {
                AssertEqual(20018024, (int)setTarget.Invoke(null, [player, annivAdjust.ActivityId, 9999999])!,
                    "Anniversary Limited rejects non-pool target");
                foreach (int chosenTarget in new[] { 1061003, 1401003 })
                {
                    AssertEqual(0, (int)setTarget.Invoke(null, [player, annivAdjust.ActivityId, chosenTarget])!,
                        $"Anniversary Limited selects target {chosenTarget}");
                    AssertEqual(true, (bool)hasSelection.Invoke(null, [player, 5125])!,
                        $"Anniversary Limited allows draw after selecting {chosenTarget}");
                    PlayerDrawPityRound round = (PlayerDrawPityRound)getPityRound.Invoke(null, [player, draw5125!, new DrawFixedRandom(0)])!;
                    round.Misses = round.Limit - 1;
                    RewardGoods pityReward = ((List<RewardGoods>)drawCard.Invoke(null, [player, 5125, 0])!).Single();
                    AssertEqual(chosenTarget, pityReward.TemplateId, $"Anniversary Limited 60-pity returns selected 100% Up target {chosenTarget}");
                }
                Player persisted = Player.collection.Find(doc => doc.PlayerData.Id == player.PlayerData.Id).Single();
                AssertEqual(1401003, persisted.DrawState.ActivityTargetByGroup[17], "Anniversary Limited target persists in MongoDB");
                AssertEqual(2, persisted.DrawState.SwitchCountByGroup[17], "Anniversary Limited switch count increments and persists");
            }
            finally
            {
                Player.collection.DeleteOne(doc => doc.PlayerData.Id == player.PlayerData.Id);
            }

            // CRITICAL (AGENTS.md): Fate banners 2530..2540 and Fate Anniversary group 18 / draw 6125 MUST STAY CLOSED
            AssertEqual(false, groups.Any(g => g.Id == 15), "Fate group 15 stays closed in 7.0");
            AssertEqual(false, groups.Any(g => g.Id == 18), "Fate Anniversary group 18 stays closed in 7.0");
            AssertEqual(true, drawInfo.Invoke(null, [6125, player]) is null, "Fate Anniversary draw 6125 MUST stay closed");
            for (int fateDrawId = 2530; fateDrawId <= 2540; fateDrawId++)
            {
                AssertEqual(true, drawInfo.Invoke(null, [fateDrawId, player]) is null,
                    $"Fate banner {fateDrawId} MUST stay closed");
            }
        }
        finally
        {
            clock.SetValue(null, prior);
        }
    }

    private static void ValidateV70RewardWiring()
    {
        const long uid = 70_099;
        BigWorldMainlineData.collection.DeleteOne(doc => doc.PlayerId == uid);
        CommanderData.DeleteForPlayerId(uid);
        Player.collection.DeleteOne(doc => doc.PlayerData.Id == uid);
        Inventory.collection.DeleteOne(doc => doc.Uid == uid);
        Character.collection.DeleteOne(doc => doc.Uid == uid);
        Stage.collection.DeleteOne(doc => doc.Uid == uid);

        try
        {
            Player player = CreateDrawCompatibilityPlayer(uid);
            Inventory inventory = CreateDrawCompatibilityInventory(uid, []);
            Character character = CreateDrawCompatibilityCharacter(uid);
            Stage stage = CreateLoginAccountCompatibilityStage(uid);
            Player.collection.InsertOne(player);
            Inventory.collection.InsertOne(inventory);
            Character.collection.InsertOne(character);
            Stage.collection.InsertOne(stage);

            using LoopbackSessionHarness harness = new(character, player, inventory, "v70-reward-wiring", startClientLoop: false);
            harness.Session.stage = stage;

            // 1. Direct RewardHandler.ApplyRewards + SendPushes for all 4 new reward types (35, 36, 37, 38)
            RewardApplicationResult direct = RewardHandler.ApplyRewards(
            [
                new RewardGoodsTable { Id = 1, TemplateId = 34_000_001, Count = 7 },
                new RewardGoodsTable { Id = 2, TemplateId = 35_000_003, Count = 1 },
                new RewardGoodsTable { Id = 3, TemplateId = 36_000_001, Count = 4 },
                new RewardGoodsTable { Id = 4, TemplateId = 37_000_001, Count = 150 },
                new RewardGoodsTable { Id = 5, TemplateId = 37_000_003, Count = 12 }
            ], harness.Session);
            direct.SendPushes(harness.Session);

            bool sawRelinkPush = false;
            bool sawSkinPush = false;
            int commanderPushes = 0;
            for (int i = 0; i < 4; i++)
            {
                Packet packet = harness.ReadPacket($"v70 reward wiring push #{i}");
                AssertEqual(Packet.ContentType.Push, packet.Type, "reward wiring emits push packet");
                Packet.Push push = MessagePackSerializer.Deserialize<Packet.Push>(packet.Content);
                if (push.Name == nameof(NotifyDlcRelinkItem))
                {
                    NotifyDlcRelinkItem relinkPush = MessagePackSerializer.Deserialize<NotifyDlcRelinkItem>(push.Content);
                    AssertEqual(7, relinkPush.ChangedItems[34_000_001], "NotifyDlcRelinkItem carries granted balance");
                    sawRelinkPush = true;
                }
                else if (push.Name == nameof(NotifyAddMainUiSkin))
                {
                    NotifyAddMainUiSkin skinPush = MessagePackSerializer.Deserialize<NotifyAddMainUiSkin>(push.Content);
                    AssertEqual(35_000_003, skinPush.MainUiSkinId, "NotifyAddMainUiSkin carries granted skin");
                    sawSkinPush = true;
                }
                else if (push.Name == nameof(NotifyCommanderLevelUpdate))
                {
                    commanderPushes++;
                }
            }

            AssertEqual(true, sawRelinkPush, "RewardType.RelinkItem(35) pushes NotifyDlcRelinkItem");
            AssertEqual(true, sawSkinPush, "RewardType.MainUiSkin(36) pushes NotifyAddMainUiSkin");
            AssertEqual(2, commanderPushes, "RewardType.CommanderItem(38) pushes NotifyCommanderLevelUpdate per grant");
            AssertEqual(7, player.DlcRelink?.RelinkItems[34_000_001], "RelinkItem(35) persisted on player");
            AssertEqual(true, player.OwnedMainUiSkinIds.Contains(35_000_003), "MainUiSkin(36) persisted on player");
            BigWorldMainlineData? mainline = BigWorldMainlineData.FindByPlayerId(uid);
            AssertEqual(true, mainline is not null && mainline.Mains.Values.Any(m => m.ItemBag.GetValueOrDefault(36_000_001) == 4),
                "BigWorldMainlineItem(37) persisted in BigWorldMainlineData");
            CommanderData? commander = CommanderData.TryFromPlayerId(uid);
            AssertEqual(true, commander is not null && commander.BaseExp == 150 && commander.SupplyByVersion[commander.CurVersionId] == 12,
                "CommanderItem(38) persisted in CommanderData");

            // 2. ApplyRewardsOnceAndPersist with distinct templates + idempotent replay check
            RewardGrant[] onceGrants =
            [
                new RewardGrant(
                    "v70-wiring-once-1",
                    [
                        new RewardGoodsTable { Id = 11, TemplateId = 34_000_002, Count = 3 },
                        new RewardGoodsTable { Id = 12, TemplateId = 35_000_004, Count = 1 },
                        new RewardGoodsTable { Id = 13, TemplateId = 36_000_002, Count = 2 },
                        new RewardGoodsTable { Id = 14, TemplateId = 37_000_003, Count = 5 }
                    ])
            ];
            RewardApplicationResult onceFirst = RewardHandler.ApplyRewardsOnceAndPersist(onceGrants, harness.Session);
            AssertEqual(3, onceFirst.RelinkItems[34_000_002], "ApplyRewardsOnceAndPersist first grant records RelinkItem push");
            AssertEqual(1, onceFirst.CommanderLevelUpdates.Count, "ApplyRewardsOnceAndPersist first grant records Commander push");

            RewardApplicationResult onceReplay = RewardHandler.ApplyRewardsOnceAndPersist(onceGrants, harness.Session); // replay must NOT double-grant
            onceReplay.SendPushes(harness.Session);
            bool sawReplayRelinkPush = false;
            bool sawReplayCommanderPush = false;
            for (int i = 0; i < 2; i++)
            {
                Packet replayPacket = harness.ReadPacket($"v70 reward replay push #{i}");
                AssertEqual(Packet.ContentType.Push, replayPacket.Type, "reward replay emits push packet");
                Packet.Push replayPush = MessagePackSerializer.Deserialize<Packet.Push>(replayPacket.Content);
                if (replayPush.Name == nameof(NotifyDlcRelinkItem))
                {
                    NotifyDlcRelinkItem relinkReplay = MessagePackSerializer.Deserialize<NotifyDlcRelinkItem>(replayPush.Content);
                    AssertEqual(3, relinkReplay.ChangedItems[34_000_002], "replay NotifyDlcRelinkItem carries committed balance");
                    sawReplayRelinkPush = true;
                }
                else if (replayPush.Name == nameof(NotifyCommanderLevelUpdate))
                {
                    NotifyCommanderLevelUpdate commanderReplay = MessagePackSerializer.Deserialize<NotifyCommanderLevelUpdate>(replayPush.Content);
                    AssertEqual(17, commanderReplay.Supply, "replay NotifyCommanderLevelUpdate carries committed supply");
                    sawReplayCommanderPush = true;
                }
            }
            AssertEqual(true, sawReplayRelinkPush, "ApplyRewardsOnceAndPersist replay pushes NotifyDlcRelinkItem");
            AssertEqual(true, sawReplayCommanderPush, "ApplyRewardsOnceAndPersist replay pushes NotifyCommanderLevelUpdate");

            AssertEqual(3, player.DlcRelink?.RelinkItems[34_000_002], "ApplyRewardsOnceAndPersist grants RelinkItem once");
            AssertEqual(true, player.OwnedMainUiSkinIds.Contains(35_000_004), "ApplyRewardsOnceAndPersist grants MainUiSkin once");
            mainline = BigWorldMainlineData.FindByPlayerId(uid);
            AssertEqual(true, mainline is not null && mainline.Mains.Values.Any(m => m.ItemBag.GetValueOrDefault(36_000_002) == 2),
                "ApplyRewardsOnceAndPersist grants BigWorldMainlineItem once");
            commander = CommanderData.TryFromPlayerId(uid);
            AssertEqual(17, commander!.SupplyByVersion[commander.CurVersionId], "ApplyRewardsOnceAndPersist grants CommanderItem once without replay doubling");

            // 2a. Failing batch rolls back 35/37/38 cleanly (no mid-batch Save, no partial MongoDB writes, no claim receipt)
            RewardGrant[] failingGrants =
            [
                new RewardGrant(
                    "v70-wiring-rollback-1",
                    [
                        new RewardGoodsTable { Id = 21, TemplateId = 34_000_002, Count = 11 },
                        new RewardGoodsTable { Id = 22, TemplateId = 36_000_002, Count = 13 },
                        new RewardGoodsTable { Id = 23, TemplateId = 37_000_003, Count = 19 },
                        new RewardGoodsTable { Id = 24, TemplateId = 37_999_999, Count = 1 } // invalid commander template aborts batch
                    ])
            ];
            bool rollbackThrew = false;
            try
            {
                RewardHandler.ApplyRewardsOnceAndPersist(failingGrants, harness.Session);
            }
            catch (InvalidDataException)
            {
                rollbackThrew = true;
            }
            AssertEqual(true, rollbackThrew, "failing transactional batch throws InvalidDataException");
            AssertEqual(3, player.DlcRelink?.RelinkItems[34_000_002], "failed batch rolls back in-memory RelinkItem balance");
            AssertEqual(3, Player.TryFromPlayerId(uid)!.DlcRelink?.RelinkItems[34_000_002], "failed batch never prematurely saves RelinkItem to MongoDB");
            AssertEqual(2, BigWorldMainlineData.FindByPlayerId(uid)!.Mains.Values.First(m => m.ItemBag.ContainsKey(36_000_002)).ItemBag[36_000_002],
                "failed batch leaves BigWorldMainlineData untouched in MongoDB");
            AssertEqual(17, CommanderData.TryFromPlayerId(uid)!.SupplyByVersion[commander.CurVersionId],
                "failed batch leaves CommanderData untouched in MongoDB");
            AssertEqual(false, inventory.AppliedRewardClaims.Contains("v70-wiring-rollback-1"),
                "failed batch does not record claim receipt");

            // 2b. Non-saving transactional helpers stage in memory without mutating MongoDB until Save()
            BigWorldMainlineData stagedMainline = AscNet.GameServer.Handlers.BigWorld.BigWorldMainlineModule.LoadOrCreateForTransaction(uid);
            BigWorldMainlineData mainlineSnap = AscNet.GameServer.Handlers.BigWorld.BigWorldMainlineModule.Snapshot(stagedMainline);
            AssertEqual(true, AscNet.GameServer.Handlers.BigWorld.BigWorldMainlineModule.GrantMainlineItem(stagedMainline, 36_000_002, 5),
                "non-saving GrantMainlineItem mutates staged document");
            AssertEqual(2, BigWorldMainlineData.FindByPlayerId(uid)!.Mains.Values.First(m => m.ItemBag.ContainsKey(36_000_002)).ItemBag[36_000_002],
                "non-saving GrantMainlineItem leaves MongoDB untouched until Save()");
            AssertEqual(2, mainlineSnap.Mains.Values.First(m => m.ItemBag.ContainsKey(36_000_002)).ItemBag[36_000_002],
                "Mainline Snapshot is isolated from staged mutation");

            CommanderData stagedCommander = CommanderModule.LoadOrCreateDataForTransaction(player);
            CommanderData commanderSnap = CommanderModule.Snapshot(stagedCommander);
            NotifyCommanderLevelUpdate? stagedCommanderUpdate = CommanderModule.GrantCommanderItem(player, stagedCommander, 37_000_003, 9);
            AssertEqual(true, stagedCommanderUpdate is not null && stagedCommanderUpdate.Supply == 26,
                "non-saving GrantCommanderItem mutates staged document and returns update");
            AssertEqual(17, CommanderData.TryFromPlayerId(uid)!.SupplyByVersion[stagedCommander.CurVersionId],
                "non-saving GrantCommanderItem leaves MongoDB untouched until Save()");
            AssertEqual(17, commanderSnap.SupplyByVersion[commanderSnap.CurVersionId],
                "Commander Snapshot is isolated from staged mutation");
            AssertEqual(17, CommanderModule.BuildCurrentLevelUpdate(commanderSnap).Supply,
                "BuildCurrentLevelUpdate reflects snapshot supply for replay");

            // 3. NotifyLogin carries BigWorld Mainline login slots & unique 7.0 TimeIds (incl. 52922)
            MethodInfo buildLogin = RequiredMethod(
                RequiredAscNetGameServerType("AscNet.GameServer.Handlers.AccountModule"),
                "BuildNotifyLogin",
                BindingFlags.Static | BindingFlags.NonPublic,
                [typeof(Session)]);
            NotifyLogin login = (NotifyLogin)buildLogin.Invoke(null, [harness.Session])!;
            AssertEqual(true, login.BigWorldStageDataList is not null, "NotifyLogin populates BigWorldStageDataList");
            AssertEqual(true, login.BigWorldMainlineMainDataList is not null && login.BigWorldMainlineMainDataList.Count > 0,
                "NotifyLogin populates BigWorldMainlineMainDataList");
            AssertEqual(true, login.BigWorldMainlineMessageState is not null, "NotifyLogin populates BigWorldMainlineMessageState");
            HashSet<long> emittedTimeIds = login.TimeLimitCtrlConfigList.Select(t => t.Id).ToHashSet();
            AssertEqual(login.TimeLimitCtrlConfigList.Count, emittedTimeIds.Count, "NotifyLogin TimeLimitCtrlConfigList has no duplicate TimeIds");
            foreach (long id in new long[] { 52904, 52921, 52922, 50950 })
                AssertEqual(true, emittedTimeIds.Contains(id), $"NotifyLogin TimeLimitCtrlConfigList includes {id}");
        }
        finally
        {
            BigWorldMainlineData.collection.DeleteOne(doc => doc.PlayerId == uid);
            CommanderData.DeleteForPlayerId(uid);
            Player.collection.DeleteOne(doc => doc.PlayerData.Id == uid);
            Inventory.collection.DeleteOne(doc => doc.Uid == uid);
            Character.collection.DeleteOne(doc => doc.Uid == uid);
            Stage.collection.DeleteOne(doc => doc.Uid == uid);
        }
    }
}
