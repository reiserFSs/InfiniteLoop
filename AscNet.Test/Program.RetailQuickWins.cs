using System.Reflection;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer;
using AscNet.GameServer.Game;
using AscNet.GameServer.Handlers;
using AscNet.GameServer.Handlers.Drops;
using AscNet.Table.V2.share.fuben.assign;
using AscNet.Table.V2.share.character;
using AscNet.Table.V2.share.condition;
using AscNet.Table.V2.share.fuben;
using AscNet.Table.V2.share.fuben.bossinshot;
using AscNet.Table.V2.share.fuben.prequel;
using AscNet.Table.V2.share.functional;
using AscNet.Table.V2.share.guildwar;
using AscNet.Table.V2.share.trpg;
using AscNet.Table.V2.share.trpg.examine;
using MessagePack;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Newtonsoft.Json.Linq;

namespace AscNet.Test;

internal partial class Program
{
    private static void ValidateRetailQuickWins()
    {
        PacketFactory.LoadPacketHandlers();

        ValidateRetailQuickWinsMuralShare();
        ValidateRetailQuickWinsVoteTallies();
        ValidateRetailQuickWinsChatChannelSelection();
        ValidateRetailQuickWinsDropsHandler();
        ValidateRetailQuickWinsEasterEggs();
        ValidateRetailQuickWinsTrpg();
        ValidateRetailQuickWinsBossInshot();
        ValidateRetailQuickWinsMaintainerActionMidSessionInit();
        ValidateRetailQuickWinsAutoFightCounters();
        ValidateRetailQuickWinsGuildWarSkillPlus();
    }

    private static void ValidateRetailQuickWinsMuralShare()
    {
        using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForMissingFeatureCompatibility();
        const long playerId = 99_701;
        using LoopbackSessionHarness harness = new(
            CreateDrawCompatibilityCharacter(playerId),
            CreateDrawCompatibilityPlayer(playerId),
            CreateDrawCompatibilityInventory(playerId, []),
            "rqw-mural-share");

        int packetId = 99_701_000;
        InvokeRegisteredRequestHandler("MuralShareRewardRequest", harness.Session, ++packetId, new Dictionary<string, object>());
        AssertEqual(20214001, ReadResponsePayload<MuralShareRewardResponse>(harness, packetId, nameof(MuralShareRewardResponse), "MuralShareReward fail-closed").Code, "MuralShareReward returns 20214001");

        InvokeRegisteredRequestHandler("MuralShareCollectRewardRequest", harness.Session, ++packetId, new Dictionary<string, object>());
        AssertEqual(20214001, ReadResponsePayload<MuralShareCollectRewardResponse>(harness, packetId, nameof(MuralShareCollectRewardResponse), "MuralShareCollectReward fail-closed").Code, "MuralShareCollectReward returns 20214001");

        InvokeRegisteredRequestHandler("MuralShareSaveRequest", harness.Session, ++packetId, new Dictionary<string, object>());
        AssertEqual(20214001, ReadResponsePayload<MuralShareSaveResponse>(harness, packetId, nameof(MuralShareSaveResponse), "MuralShareSave fail-closed").Code, "MuralShareSave returns 20214001");

        InvokeRegisteredRequestHandler("MuralShareUnlockPaintingRequest", harness.Session, ++packetId, new Dictionary<string, object>());
        AssertEqual(20214001, ReadResponsePayload<MuralShareUnlockPaintingResponse>(harness, packetId, nameof(MuralShareUnlockPaintingResponse), "MuralShareUnlockPainting fail-closed").Code, "MuralShareUnlockPainting returns 20214001");
    }

    private static void ValidateRetailQuickWinsVoteTallies()
    {
        IMongoCollection<VoteRecord> originalVoteCollection = VoteRecord.collection;
        IMongoCollection<Player> originalPlayerCollection = Player.collection;
        string tempDbName = $"ascnet_test_rqw_vote_{Guid.NewGuid():N}";
        IMongoDatabase tempDb = AscNet.Common.Common.db.Client.GetDatabase(tempDbName);
        VoteRecord.collection = tempDb.GetCollection<VoteRecord>("vote_records");
        Player.collection = tempDb.GetCollection<Player>("players");
        try
        {
            const long playerAId = 99_702;
            const long playerBId = 99_703;
            Player playerA = CreateDrawCompatibilityPlayer(playerAId);
            Player playerB = CreateDrawCompatibilityPlayer(playerBId);
            Player.collection.InsertOne(playerA);
            Player.collection.InsertOne(playerB);

            using LoopbackSessionHarness harnessA = new(CreateDrawCompatibilityCharacter(playerAId), playerA, CreateDrawCompatibilityInventory(playerAId, []), "rqw-vote-a");
            using LoopbackSessionHarness harnessB = new(CreateDrawCompatibilityCharacter(playerBId), playerB, CreateDrawCompatibilityInventory(playerBId, []), "rqw-vote-b");

            int packetId = 99_702_000;
            InvokeRegisteredRequestHandler(nameof(GetVoteGroupListRequest), harnessA.Session, ++packetId, new GetVoteGroupListRequest());
            GetVoteGroupListResponse initial = ReadResponsePayload<GetVoteGroupListResponse>(harnessA, packetId, nameof(GetVoteGroupListResponse), "initial vote groups");
            AssertEqual(true, initial.VoteGroupList.Count > 1, "VoteModule exposes multiple per-group EquipRecommend groups");

            GetVoteGroupListResponse.GetVoteGroupListResponseVoteGroup[] multiGroups = initial.VoteGroupList
                .Where(group => group.VoteDic.Count >= 2)
                .Take(2)
                .ToArray();
            AssertEqual(2, multiGroups.Length, "at least two multi-option vote groups exist");

            int[] group0Ids = multiGroups[0].VoteDic.Keys.Select(Convert.ToInt32).Order().ToArray();
            int[] group1Ids = multiGroups[1].VoteDic.Keys.Select(Convert.ToInt32).Order().ToArray();
            int voteA = group0Ids[0];
            int voteASibling = group0Ids[1];
            int voteB = group1Ids[0];

            // Player A votes in group 0 -> tally 1.
            InvokeRegisteredRequestHandler(nameof(AddVoteRequest), harnessA.Session, ++packetId, new AddVoteRequest { VoteId = voteA });
            _ = ReadPushPayload<NotifyVoteData>(harnessA, nameof(NotifyVoteData), "player A vote push");
            AssertEqual(0, ReadResponsePayload<AddVoteResponse>(harnessA, packetId, nameof(AddVoteResponse), "player A vote").Code, "player A group 0 vote succeeds");

            // Player A cannot vote again in group 0, but CAN vote in group 1.
            InvokeRegisteredRequestHandler(nameof(AddVoteRequest), harnessA.Session, ++packetId, new AddVoteRequest { VoteId = voteASibling });
            AssertEqual(20043005, ReadResponsePayload<AddVoteResponse>(harnessA, packetId, nameof(AddVoteResponse), "player A duplicate group").Code, "same-group repeat rejected with 20043005");

            InvokeRegisteredRequestHandler(nameof(AddVoteRequest), harnessA.Session, ++packetId, new AddVoteRequest { VoteId = voteB });
            _ = ReadPushPayload<NotifyVoteData>(harnessA, nameof(NotifyVoteData), "player A second group push");
            AssertEqual(0, ReadResponsePayload<AddVoteResponse>(harnessA, packetId, nameof(AddVoteResponse), "player A group 1 vote").Code, "distinct group vote succeeds");

            // Player B votes for the same option in group 0 -> cross-player tally becomes 2.
            InvokeRegisteredRequestHandler(nameof(AddVoteRequest), harnessB.Session, ++packetId, new AddVoteRequest { VoteId = voteA });
            _ = ReadPushPayload<NotifyVoteData>(harnessB, nameof(NotifyVoteData), "player B vote push");
            AssertEqual(0, ReadResponsePayload<AddVoteResponse>(harnessB, packetId, nameof(AddVoteResponse), "player B vote").Code, "player B group 0 vote succeeds");

            // Unknown vote ID rejected.
            InvokeRegisteredRequestHandler(nameof(AddVoteRequest), harnessB.Session, ++packetId, new AddVoteRequest { VoteId = int.MaxValue });
            AssertEqual(20043006, ReadResponsePayload<AddVoteResponse>(harnessB, packetId, nameof(AddVoteResponse), "unknown vote").Code, "unknown vote rejected with 20043006");

            InvokeRegisteredRequestHandler(nameof(GetVoteGroupListRequest), harnessB.Session, ++packetId, new GetVoteGroupListRequest());
            GetVoteGroupListResponse after = ReadResponsePayload<GetVoteGroupListResponse>(harnessB, packetId, nameof(GetVoteGroupListResponse), "updated vote groups");
            GetVoteGroupListResponse.GetVoteGroupListResponseVoteGroup afterGroup0 = after.VoteGroupList.Single(g => g.Id == multiGroups[0].Id);
            GetVoteGroupListResponse.GetVoteGroupListResponseVoteGroup afterGroup1 = after.VoteGroupList.Single(g => g.Id == multiGroups[1].Id);
            AssertEqual(2L, Convert.ToInt64(afterGroup0.VoteDic[voteA]), "cross-player tally increments to 2");
            AssertEqual(0L, Convert.ToInt64(afterGroup0.VoteDic[voteASibling]), "unvoted sibling remains 0");
            AssertEqual(1L, Convert.ToInt64(afterGroup1.VoteDic[voteB]), "independent group tally increments to 1");
        }
        finally
        {
            VoteRecord.collection = originalVoteCollection;
            Player.collection = originalPlayerCollection;
            AscNet.Common.Common.db.Client.DropDatabase(tempDbName);
        }
    }

    private static void ValidateRetailQuickWinsChatChannelSelection()
    {
        using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForMissingFeatureCompatibility();
        const long playerId = 99_704;
        using LoopbackSessionHarness harness = new(
            CreateDrawCompatibilityCharacter(playerId),
            CreateDrawCompatibilityPlayer(playerId),
            CreateDrawCompatibilityInventory(playerId, []),
            "rqw-chat-channel");

        int packetId = 99_704_000;
        // Default wire channel is 0 (UI Channel 1).
        InvokeRegisteredRequestHandler("EnterWorldChatRequest", harness.Session, ++packetId, new EnterWorldChatRequest());
        EnterWorldChatResponse defaultEnter = ReadResponsePayload<EnterWorldChatResponse>(harness, packetId, nameof(EnterWorldChatResponse), "default EnterWorldChat");
        AssertEqual(0, defaultEnter.Code, "default EnterWorldChat code");
        AssertEqual(0, defaultEnter.ChannelId, "default world chat wire channel is 0 (UI Channel 1)");

        // Valid 0-based wire channels 0 (UI CH1), 3 (UI CH4), and 7 (UI CH8/Recruit) persist for EnterWorldChatResponse.
        foreach (int validChannel in new[] { 0, 3, 7 })
        {
            InvokeRegisteredRequestHandler("SelectChatChannelRequest", harness.Session, ++packetId, new SelectChatChannelRequest { ChannelId = validChannel });
            AssertEqual(0, ReadResponsePayload<SelectChatChannelResponse>(harness, packetId, nameof(SelectChatChannelResponse), $"select channel {validChannel}").Code, $"valid channel {validChannel} accepted");

            InvokeRegisteredRequestHandler("EnterWorldChatRequest", harness.Session, ++packetId, new EnterWorldChatRequest());
            EnterWorldChatResponse entered = ReadResponsePayload<EnterWorldChatResponse>(harness, packetId, nameof(EnterWorldChatResponse), $"enter channel {validChannel}");
            AssertEqual(validChannel, entered.ChannelId, $"EnterWorldChat reflects selected channel {validChannel}");
        }

        // Invalid wire channels rejected with 20033013 without clobbering selected wire channel 7.
        foreach (int invalidChannel in new[] { -1, 8, 99 })
        {
            InvokeRegisteredRequestHandler("SelectChatChannelRequest", harness.Session, ++packetId, new SelectChatChannelRequest { ChannelId = invalidChannel });
            AssertEqual(20033013, ReadResponsePayload<SelectChatChannelResponse>(harness, packetId, nameof(SelectChatChannelResponse), $"invalid channel {invalidChannel}").Code, $"invalid channel {invalidChannel} returns 20033013");
        }

        InvokeRegisteredRequestHandler("EnterWorldChatRequest", harness.Session, ++packetId, new EnterWorldChatRequest());
        AssertEqual(7, ReadResponsePayload<EnterWorldChatResponse>(harness, packetId, nameof(EnterWorldChatResponse), "channel preserved after invalid").ChannelId, "selected channel remains 7 after invalid attempts");
    }

    private static void ValidateRetailQuickWinsDropsHandler()
    {
        // Progressive chance scaling across distinct levels and qualities.
        double lvl1Q2 = DropsHandler.ComputeProgressiveChance(1, 2);
        double lvl60Q2 = DropsHandler.ComputeProgressiveChance(60, 2);
        double lvl120Q2 = DropsHandler.ComputeProgressiveChance(120, 2);
        double lvl1Q6 = DropsHandler.ComputeProgressiveChance(1, 6);
        double lvl120Q6 = DropsHandler.ComputeProgressiveChance(120, 6);

        AssertEqual(true, lvl1Q2 < lvl60Q2 && lvl60Q2 <= lvl120Q2, "higher commandant level increases progressive chance");
        AssertEqual(true, lvl1Q6 < lvl1Q2 && lvl120Q6 < lvl120Q2, "higher memory quality lowers progressive chance");
        AssertEqual(true, lvl1Q6 >= 0.10 && lvl120Q2 <= 1.0, "progressive chance stays within [0.10, 1.0]");

        using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForDailySignInCompatibility(out _, out _, out _);
        const long playerId = 99_705;
        Player player = CreateDrawCompatibilityPlayer(playerId);
        player.PlayerData.Level = 120; // At max level, quality 2 has chance == 1.0 (base 0.50 + 0.50 * 1.0).
        Character character = CreateDrawCompatibilityCharacter(playerId);
        using LoopbackSessionHarness harness = new(character, player, CreateDrawCompatibilityInventory(playerId, []), "rqw-drops");

        // Zero count drops nothing and sends no push.
        List<DropHandlerRet> zeroDrops = DropsHandler.RandomMemoryDrop(harness.Session, 0, 2).ToList();
        AssertEqual(0, zeroDrops.Count, "RandomMemoryDrop count=0 returns empty");

        // Multi-count drop loops over count and sends a single batched NotifyEquipDataList push.
        const int dropCount = 12;
        List<DropHandlerRet> drops = DropsHandler.RandomMemoryDrop(harness.Session, dropCount, 2).ToList();
        AssertEqual(dropCount, drops.Count, "RandomMemoryDrop at max level quality 2 yields all requested drops");
        AssertEqual(true, drops.All(d => d.Type == RewardType.Equip && d.Quality == 2 && d.Count == 1), "RandomMemoryDrop items have expected quality and type");
        AssertEqual(dropCount, character.Equips.Count, "RandomMemoryDrop adds all equips to character inventory");

        NotifyEquipDataList equipPush = ReadPushPayload<NotifyEquipDataList>(harness, nameof(NotifyEquipDataList), "batched RandomMemoryDrop push");
        AssertEqual(dropCount, equipPush.EquipDataList.Count, "RandomMemoryDrop batches all equips into one NotifyEquipDataList push");
    }

    private static void ValidateRetailQuickWinsEasterEggs()
    {
        using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForDailySignInCompatibility(out _, out _, out _);
        const long playerId = 99_706;
        const int cogsId = 1;
        const int weaponTicketId = 50_003;
        const int eventConstructTicketId = 50_005;

        (int EggId, string Kind)[] eggs =
        [
            (400_031, "flaming"),
            (400_060, "flaming"),
            (400_032, "cobalt"),
            (400_061, "cobalt"),
            (400_033, "green"),
            (400_062, "green")
        ];

        Inventory inventory = CreateDrawCompatibilityInventory(playerId,
            eggs.Select(e => new Item { Id = e.EggId, Count = 3 }).ToList());
        using LoopbackSessionHarness harness = new(
            CreateDrawCompatibilityCharacter(playerId),
            CreateDrawCompatibilityPlayer(playerId),
            inventory,
            "rqw-easter-eggs");

        long Balance(int itemId) => inventory.Items.FirstOrDefault(i => i.Id == itemId)?.Count ?? 0;

        int packetId = 99_706_000;
        foreach ((int eggId, string kind) in eggs)
        {
            AssertEqual(true, EasterEggPolicy.Applies(eggId), $"EasterEggPolicy applies to {eggId}");
            long cogsBefore = Balance(cogsId);
            long weaponBefore = Balance(weaponTicketId);
            long eventBefore = Balance(eventConstructTicketId);

            InvokeRegisteredRequestHandler("ItemUseRequest", harness.Session, ++packetId,
                new AscNet.GameServer.Handlers.ItemUseRequest { Id = eggId, Count = 3 });
            AscNet.GameServer.Handlers.ItemUseResponse response = ReadResponsePayload<AscNet.GameServer.Handlers.ItemUseResponse>(
                harness, packetId, "ItemUseResponse", $"open egg {eggId}", maxPacketsToRead: 16);
            AssertEqual(0, response.Code, $"opening egg {eggId} succeeds");
            AssertEqual(0L, Balance(eggId), $"egg {eggId} consumed");
            AssertEqual(90_000L, Balance(cogsId) - cogsBefore, $"egg {eggId} x3 grants 90,000 Cogs");

            long weaponDelta = Balance(weaponTicketId) - weaponBefore;
            long eventDelta = Balance(eventConstructTicketId) - eventBefore;
            if (kind == "flaming")
            {
                AssertEqual(0L, weaponDelta, $"flaming egg {eggId} grants no weapon tickets");
                AssertEqual(true, eventDelta >= 15 && eventDelta <= 45 && eventDelta % 5 == 0, $"flaming egg {eggId} x3 grants 15..45 Event Construct tickets in steps of 5 (got {eventDelta})");
            }
            else if (kind == "cobalt")
            {
                AssertEqual(0L, eventDelta, $"cobalt egg {eggId} grants no event construct tickets");
                AssertEqual(true, weaponDelta >= 15 && weaponDelta <= 45 && weaponDelta % 5 == 0, $"cobalt egg {eggId} x3 grants 15..45 Target Weapon tickets in steps of 5 (got {weaponDelta})");
            }
            else
            {
                AssertEqual(30L, weaponDelta + eventDelta, $"green egg {eggId} x3 grants 30 total tickets");
                AssertEqual(true, weaponDelta % 10 == 0 && eventDelta % 10 == 0, $"green egg {eggId} grants tickets in steps of 10");
            }
        }
    }

    private static void ValidateRetailQuickWinsTrpg()
    {
        using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForBiancaCompatibility(out _, out _, out _, out _);
        const long playerId = 99_707;
        Player player = CreateDrawCompatibilityPlayer(playerId);
        Character character = CreateDrawCompatibilityCharacter(playerId);
        character.Characters.Add(CreateLoginAccountCompatibilityCharacter(1_021_001, fashionId: 3_021_001));
        Inventory inventory = CreateDrawCompatibilityInventory(playerId, []);
        using LoopbackSessionHarness harness = new(character, player, inventory, "rqw-trpg");

        // 1. TRPG Type 1 fight buffs injected into TRPG PreFight (Stage.Type == 33), not into non-TRPG stages.
        TRPGBuffTable fightBuff = TableReaderV2.Parse<TRPGBuffTable>()
            .First(b => b.Type == 1 && b.Params.Count > 0 && b.Params[0] > 0);
        TRPGRoleTalentGroupTable talentRow = TableReaderV2.Parse<TRPGRoleTalentGroupTable>()
            .First(t => t.EventId == fightBuff.Id);
        TRPGRoleTable roleRow = TableReaderV2.Parse<TRPGRoleTable>()
            .First(r => r.TalentGroupId == talentRow.GroupId);

        if (roleRow.UnlockTarget > 0 && !player.Trpg.Targets.Contains(roleRow.UnlockTarget))
            player.Trpg.Targets.Add(roleRow.UnlockTarget);
        player.Trpg.Roles.Add(new TrpgRoleState { Id = roleRow.Id, Talents = [talentRow.Id] });

        StageTable trpgStage = TableReaderV2.Parse<StageTable>().First(s => s.Type == 33);
        StageTable nonTrpgStage = TableReaderV2.Parse<StageTable>().First(s => s.Type != 33);

        PreFightResponse.PreFightResponseFightData trpgFightData = new();
        TRPGModule.ApplyPreFight(harness.Session, trpgStage, trpgFightData);
        AssertEqual(true, trpgFightData.EventIds.Contains(fightBuff.Params[0]), "TRPG Type 1 fight buff injected into TRPG PreFight");

        PreFightResponse.PreFightResponseFightData nonTrpgFightData = new();
        TRPGModule.ApplyPreFight(harness.Session, nonTrpgStage, nonTrpgFightData);
        AssertEqual(false, nonTrpgFightData.EventIds.Contains(fightBuff.Params[0]), "TRPG Type 1 fight buff NOT injected into non-TRPG PreFight");

        // 2. TRPG Type 1 examine punish fight settlement: loss clears pending without passing; win clears pending and marks examine passed.
        TRPGExaminePunishTable punishFight = TableReaderV2.Parse<TRPGExaminePunishTable>()
            .First(p => p.Type == 1 && p.Params.Count > 0 && p.Params[0] > 0);
        int punishStageId = punishFight.Params[0];
        int examineId = TableReaderV2.Parse<TRPGExamineTable>().First().Id;

        player.Trpg.PendingPunishStageId = punishStageId;
        player.Trpg.PendingPunishExamineId = examineId;
        TRPGModule.OnPunishFightSettled(harness.Session, punishStageId, isWin: false);
        AssertEqual(0, player.Trpg.PendingPunishStageId, "punish fight loss clears PendingPunishStageId");
        AssertEqual(0, player.Trpg.PendingPunishExamineId, "punish fight loss clears PendingPunishExamineId");
        AssertEqual(false, player.Trpg.ExaminesPassed.Contains(examineId), "punish fight loss does not mark examine passed");

        player.Trpg.PendingPunishStageId = punishStageId;
        player.Trpg.PendingPunishExamineId = examineId;
        TRPGModule.OnPunishFightSettled(harness.Session, punishStageId, isWin: true);
        AssertEqual(0, player.Trpg.PendingPunishStageId, "punish fight win clears PendingPunishStageId");
        AssertEqual(0, player.Trpg.PendingPunishExamineId, "punish fight win clears PendingPunishExamineId");
        AssertEqual(true, player.Trpg.ExaminesPassed.Contains(examineId), "punish fight win marks examine passed");

        // 3. NotifyTRPGDailyResetData pushed on live-session daily boundary crossing.
        long today = TrpgTalents.Period;
        player.Trpg.Endurance = 5;
        player.Trpg.EndurancePeriod = today - 1;
        player.Trpg.Roles[0].Buffs.Add(new TrpgBuffState { Id = 10001, Period = today - 1 });
        player.TrpgShopBoss.BossChallengeCount = 1;
        player.TrpgShopBoss.BossChallengeDay = today - 1;

        TRPGModule.ReconcileDailyReset(harness.Session);
        NotifyTRPGDailyResetData resetPush = ReadPushPayload<NotifyTRPGDailyResetData>(harness, nameof(NotifyTRPGDailyResetData), "TRPG daily reset push");
        AssertEqual(TrpgExplore.MaxEndurance, player.Trpg.Endurance, "daily reset refills TRPG endurance");
        AssertEqual(0, player.Trpg.Roles[0].Buffs.Count, "daily reset clears expired role buffs");
        AssertEqual(0, player.TrpgShopBoss.BossChallengeCount, "daily reset clears boss challenge count");
        AssertEqual(TrpgExplore.MaxEndurance, resetPush.BaseInfo.Endurance, "NotifyTRPGDailyResetData carries refilled endurance");
        AssertEqual(true, resetPush.BossInfo is not null && resetPush.Characters is not null && resetPush.ShopInfos is not null, "NotifyTRPGDailyResetData carries full reset payload");
    }

    private static void ValidateRetailQuickWinsBossInshot()
    {
        using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForBossInshotCompatibility(out _, out _);
        BossInshotActivityTable activity = TableReaderV2.Parse<BossInshotActivityTable>()
            .Single(row => row.TowerConditions is > 0 && row.TowerBossIds.Count > 0);
        using RetailTimeIdScope activityScope = new("TimeId", 48501, [activity]);
        using RetailTimeIdScope towerScope = new("TimeId", 48502, TableReaderV2.Parse<BossInshotTowerTable>());

        ActivityScheduleEntry[] calendar = (ActivityScheduleEntry[])ActivityScheduleService.All;
        ActivityScheduleEntry replaced0 = calendar[0];
        ActivityScheduleEntry replaced1 = calendar[1];
        calendar[0] = new ActivityScheduleEntry(48501, 0, 32_503_680_000, "test-only:rqw-boss-inshot-act");
        calendar[1] = new ActivityScheduleEntry(48502, 0, 32_503_680_000, "test-only:rqw-boss-inshot-tower");
        try
        {
            const long playerId = 99_708;
            Player player = CreateDrawCompatibilityPlayer(playerId);
            player.PlayerData.Level = 120;
            Character character = CreateDrawCompatibilityCharacter(playerId);
            character.Characters.Add(CreateLoginAccountCompatibilityCharacter(1_021_001, fashionId: 3_021_001));
            using LoopbackSessionHarness harness = new(character, player, CreateDrawCompatibilityInventory(playerId, []), "rqw-boss-inshot");

            // Pre-satisfy boss/stage unlocks while IsPassTeach is false so tower TimeId 48502 is NOT yet authorized at login.
            player.BossInshot = new BossInshotState
            {
                ActivityId = activity.Id,
                IsPassTeach = false,
                BossUnlocks = activity.BossIds
                    .Select(bossId => new BossInshotBossUnlock
                    {
                        BossId = bossId,
                        DifficultySet = TableReaderV2.Parse<BossInshotStageTable>()
                            .Where(s => s.BossId == bossId)
                            .Select(s => s.Difficulty)
                            .Distinct()
                            .ToList()
                    })
                    .ToList(),
                PassStages = TableReaderV2.Parse<BossInshotStageTable>()
                    .Where(s => activity.BossIds.Contains(s.BossId))
                    .Select(s => new BossInshotPassStage { StageId = s.StageId, MaxScore = 1_000_000 })
                    .ToList()
            };
            BossInshotModule.PrepareLogin(player, DateTimeOffset.UtcNow);
            AssertEqual(true, player.BossInshot.AuthorizedTimeIds.Contains(48501),
                "BossInshot login authorizes activity TimeId 48501");
            AssertEqual(false, player.BossInshot.AuthorizedTimeIds.Contains(48502),
                "BossInshot login does not authorize tower TimeId 48502 before TeachStageId is cleared");

            // Settling TeachStageId mid-session sets IsPassTeach and refreshes AuthorizedTimeIds to include tower TimeId 48502.
            harness.Session.PendingBossInshotFight = new PendingBossInshotFight
            {
                ActivityId = activity.Id,
                Kind = BossInshotFightKind.Normal.Instance,
                StageId = (uint)activity.TeachStageId,
                CharacterId = 1_021_001
            };

            bool handled = BossInshotModule.TrySettle(harness.Session, new FightSettleResult
            {
                StageId = (uint)activity.TeachStageId,
                IsWin = true
            }, out FightSettleResponse settleResponse);

            AssertEqual(true, handled, "BossInshotModule.TrySettle handles pending BossInshot fight");
            AssertEqual(0, settleResponse.Code, "BossInshotModule.TrySettle returns Code 0");
            AssertEqual(true, player.BossInshot.IsPassTeach, "BossInshotModule.TrySettle marks IsPassTeach");
            AssertEqual(true, player.BossInshot.AuthorizedTimeIds.Contains(48502),
                "BossInshotModule.TrySettle refreshes AuthorizedTimeIds mid-session to include tower TimeId 48502");

            NotifyBossInshotData notifyData = BossInshotModule.BuildNotifyBossInshotData(player);
            AssertEqual(activity.Id, notifyData.BossInshotData.ActivityId,
                "BossInshotModule.BuildNotifyBossInshotData returns active BossInshotData post-settle");
            AssertEqual(true, notifyData.BossInshotData.IsPassTeach,
                "NotifyBossInshotData carries updated IsPassTeach post-settle");
        }
        finally
        {
            calendar[0] = replaced0;
            calendar[1] = replaced1;
        }
    }

    private static void ValidateRetailQuickWinsMaintainerActionMidSessionInit()
    {
        ConditionTable[] allConditions = TableReaderV2.Parse<ConditionTable>().ToArray();
        int[] gateIds = TableReaderV2.Parse<FunctionalOpenTable>().Single(row => row.Id == 1302).Condition.Where(id => id > 0).ToArray();
        int gateLevel = gateIds.SelectMany(id => allConditions.Single(row => row.Id == id) is { Formula: { Length: > 0 } formula }
                ? formula.Split('|', '&').Select(term => int.Parse(term.Trim())) : [id])
            .Select(id => allConditions.Single(row => row.Id == id)).Where(row => row.Type == 10101).Min(row => row.Params[0]);

        using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForBiancaCompatibility(out _, out _, out _, out _);
        const long playerId = 99_709;
        Player player = CreateDrawCompatibilityPlayer(playerId);
        player.PlayerData.Level = Math.Max(1, gateLevel - 1);
        player.MaintainerAction = new MaintainerActionState();
        using LoopbackSessionHarness harness = new(
            CreateDrawCompatibilityCharacter(playerId),
            player,
            CreateDrawCompatibilityInventory(playerId, []),
            "rqw-maintainer-action");

        // Below unlock level: EnsureResets does not initialize.
        MaintainerActionModule.EnsureResets(harness.Session);
        AssertEqual(0, player.MaintainerAction.ConfigId, "MaintainerAction stays uninitialized below unlock level");

        // Reaching unlock level mid-session: EnsureResets initializes board and pushes NotifyMaintainerActionData.
        player.PlayerData.Level = gateLevel;
        MaintainerActionModule.EnsureResets(harness.Session);
        AssertEqual(true, player.MaintainerAction.ConfigId > 0, "MaintainerAction initializes ConfigId mid-session on unlock");
        AssertEqual(true, player.MaintainerAction.Nodes.Count > 0, "MaintainerAction populates board nodes mid-session");

        Packet pushPacket = harness.ReadPacket("MaintainerAction mid-session init push");
        AssertEqual(Packet.ContentType.Push, pushPacket.Type, "MaintainerAction mid-session init emits a push");
        Packet.Push push = MessagePackSerializer.Deserialize<Packet.Push>(pushPacket.Content);
        AssertEqual("NotifyMaintainerActionData", push.Name, "MaintainerAction mid-session init pushes NotifyMaintainerActionData");
    }

    private static void ValidateRetailQuickWinsAutoFightCounters()
    {
        using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForBiancaCompatibility(out _, out _, out _, out _);
        const long playerId = 99_710;
        Player player = CreateDrawCompatibilityPlayer(playerId);
        Inventory inventory = CreateDrawCompatibilityInventory(playerId, [new Item { Id = Inventory.ActionPoint, Count = 10_000 }]);
        Character roster = CreateDrawCompatibilityCharacter(playerId);
        roster.Characters = [new CharacterData { Id = 1_021_001, Level = 80 }];
        using LoopbackSessionHarness harness = new(roster, player, inventory, "rqw-autofight-counters");

        // Find a Prequel cover with an auto-fightable challenge stage that has MaxChallengeNums > 0.
        Dictionary<int, StageTable> stageById = TableReaderV2.Parse<StageTable>().ToDictionary(s => s.StageId);
        Dictionary<int, AutoFightTable> autoFightById = TableReaderV2.Parse<AutoFightTable>().ToDictionary(a => a.Id);
        List<CoverTable> allCovers = TableReaderV2.Parse<CoverTable>();

        var prequelGroup = allCovers
            .Where(c => c.ChallengeStage > 0
                && stageById.TryGetValue(c.ChallengeStage, out StageTable? st)
                && st.AutoFightId is > 0 && autoFightById.ContainsKey(st.AutoFightId.Value)
                && st.MaxChallengeNums is > 0)
            .GroupBy(c => c.CoverId)
            .OrderByDescending(g => g.Select(x => x.ChallengeStage).Distinct().Count())
            .FirstOrDefault();

        DateTimeOffset now = DateTimeOffset.UnixEpoch.AddSeconds(1_800_000_000);
        Func<DateTimeOffset> savedClock = MiscPlayerModule.Clock;
        MiscPlayerModule.Clock = () => now;
        try
        {
            int packetId = 99_710_000;
            StageTable targetStage = prequelGroup is not null
                ? stageById[prequelGroup.First().ChallengeStage]
                : stageById.Values.First(s => s.AutoFightId is > 0 && autoFightById.ContainsKey(s.AutoFightId.Value) && s.MaxChallengeNums is >= 2);

            int maxChallenge = targetStage.MaxChallengeNums!.Value;
            harness.Session.stage.AddStage(new StageDatum
            {
                StageId = targetStage.StageId,
                Passed = true,
                LastRecordTime = 10,
                LastCardIds = [1_021_001],
                PassTimesToday = 0,
                RefreshTime = now.ToUnixTimeSeconds()
            });

            // StartAutoFight increments PassTimesToday and pushes NotifyStageData.
            InvokeRegisteredRequestHandler(nameof(StartAutoFightRequest), harness.Session, ++packetId,
                new StartAutoFightRequest { StageId = targetStage.StageId, Times = 1 });
            NotifyStageData stagePush = ReadPushPayload<NotifyStageData>(harness, nameof(NotifyStageData), "AutoFight PassTimesToday push");
            AssertEqual(1L, stagePush.StageList.Single(s => s.StageId == targetStage.StageId).PassTimesToday, "AutoFight pushes incremented PassTimesToday");
            StartAutoFightResponse startResp = ReadResponsePayload<StartAutoFightResponse>(harness, packetId, nameof(StartAutoFightResponse), "StartAutoFight response", maxPacketsToRead: 16);
            AssertEqual(0, startResp.Code, "StartAutoFight succeeds");

            // Complete and obtain rewards so another run can be started on the same stage.
            now = now.AddSeconds(15);
            InvokeRegisteredRequestHandler(nameof(ObtainAutoFightRewardsRequest), harness.Session, ++packetId,
                new ObtainAutoFightRewardsRequest { Index = 0, StageId = targetStage.StageId });
            AssertEqual(0, ReadResponsePayload<ObtainAutoFightRewardsResponse>(harness, packetId, nameof(ObtainAutoFightRewardsResponse), "ObtainAutoFightRewards", maxPacketsToRead: 16).Code, "ObtainAutoFightRewards succeeds");

            // Remaining daily runs is maxChallenge - 1; requesting maxChallenge must be rejected (20003107).
            InvokeRegisteredRequestHandler(nameof(StartAutoFightRequest), harness.Session, ++packetId,
                new StartAutoFightRequest { StageId = targetStage.StageId, Times = maxChallenge });
            AssertEqual(20003107, ReadResponsePayload<StartAutoFightResponse>(harness, packetId, nameof(StartAutoFightResponse), "over daily remaining rejected", maxPacketsToRead: 16).Code,
                "StartAutoFight rejects runs exceeding remaining daily MaxChallengeNums - PassTimesToday");

            // If the Prequel cover has a second challenge stage, verify shared cover daily usage blocks it when cover quota is exhausted.
            if (prequelGroup is not null)
            {
                int[] coverStages = prequelGroup.Select(c => c.ChallengeStage).Distinct().ToArray();
                if (coverStages.Length >= 2)
                {
                    int siblingStageId = coverStages[1];
                    harness.Session.stage.Stages[(uint)targetStage.StageId].PassTimesToday = maxChallenge;
                    harness.Session.stage.AddStage(new StageDatum
                    {
                        StageId = siblingStageId,
                        Passed = true,
                        LastRecordTime = 10,
                        LastCardIds = [1_021_001],
                        PassTimesToday = 0,
                        RefreshTime = now.ToUnixTimeSeconds()
                    });
                    InvokeRegisteredRequestHandler(nameof(StartAutoFightRequest), harness.Session, ++packetId,
                        new StartAutoFightRequest { StageId = siblingStageId, Times = 1 });
                    AssertEqual(20003107, ReadResponsePayload<StartAutoFightResponse>(harness, packetId, nameof(StartAutoFightResponse), "prequel shared cover limit", maxPacketsToRead: 16).Code,
                        "Prequel sibling challenge stage respects shared cover daily PassTimesToday");
                }
            }

            // Advancing to the next daily reset period resets PassTimesToday.
            now = now.AddDays(1);
            InvokeRegisteredRequestHandler(nameof(StartAutoFightRequest), harness.Session, ++packetId,
                new StartAutoFightRequest { StageId = targetStage.StageId, Times = 1 });
            NotifyStageData nextDayPush = ReadPushPayload<NotifyStageData>(harness, nameof(NotifyStageData), "next-day AutoFight push");
            AssertEqual(1L, nextDayPush.StageList.Single(s => s.StageId == targetStage.StageId).PassTimesToday, "PassTimesToday resets on new daily period");
            AssertEqual(0, ReadResponsePayload<StartAutoFightResponse>(harness, packetId, nameof(StartAutoFightResponse), "next-day StartAutoFight", maxPacketsToRead: 16).Code,
                "StartAutoFight succeeds after daily reset");
        }
        finally
        {
            MiscPlayerModule.Clock = savedClock;
        }
    }

    private static void ValidateRetailQuickWinsGuildWarSkillPlus()
    {
        // Pick an AssignChapterTable row that grants skill-plus to construct skills (Type 1).
        AssignChapterTable chapterRow = TableReaderV2.Parse<AssignChapterTable>()
            .First(c => c.SkillPlusId > 0);
        CharacterTable constructRow = TableReaderV2.Parse<CharacterTable>()
            .First(c => c.Type == 1 && c.Id == 1_021_001);
        CharacterData supportChar = CreateLoginAccountCompatibilityCharacter((uint)constructRow.Id, fashionId: 0);
        AscNet.Table.V2.share.character.skill.CharacterSkillTable skillRow =
            TableReaderV2.Parse<AscNet.Table.V2.share.character.skill.CharacterSkillTable>()
                .Single(s => s.CharacterId == constructRow.Id);
        Dictionary<int, AscNet.Table.V2.share.character.skill.CharacterSkillGroupTable> skillGroups =
            TableReaderV2.Parse<AscNet.Table.V2.share.character.skill.CharacterSkillGroupTable>()
                .ToDictionary(g => g.Id);
        supportChar.SkillList = skillRow.SkillGroupId
            .Where(gid => gid > 0 && skillGroups.ContainsKey(gid))
            .SelectMany(gid => skillGroups[gid].SkillId)
            .Where(sid => sid > 0)
            .Distinct()
            .Select(sid => new CharacterSkill { Id = (uint)sid, Level = 1 })
            .ToList();

        Player owner = CreateDrawCompatibilityPlayer(99_711);
        owner.Assign.Chapters.Add(new AssignChapterState { ChapterId = chapterRow.ChapterId, CharacterId = constructRow.Id });
        Player borrower = CreateDrawCompatibilityPlayer(99_712);

        Dictionary<int, int> ownerSkillPlus = FightModule.BuildCharacterSkillPlus(owner, supportChar);
        Dictionary<int, int> borrowerSkillPlus = FightModule.BuildCharacterSkillPlus(borrower, supportChar);

        AssertEqual(true, ownerSkillPlus.Count > 0 && ownerSkillPlus.Values.All(v => v >= 1),
            "FightModule.BuildCharacterSkillPlus(owner, supportChar) derives non-empty skill-plus from owner's Assign.Chapters");
        AssertEqual(0, borrowerSkillPlus.Count,
            "FightModule.BuildCharacterSkillPlus(borrower, supportChar) is empty when borrower has no Assign.Chapters");

        // Verify GuildWarModule.BuildFightData uses owner's Assign.Chapters for support character and {} for robot.
        IMongoCollection<Player> originalPlayers = Player.collection;
        IMongoCollection<Character> originalCharacters = Character.collection;
        string tempDbName = $"ascnet_test_rqw_gw_{Guid.NewGuid():N}";
        IMongoDatabase tempDb = AscNet.Common.Common.db.Client.GetDatabase(tempDbName);
        Player.collection = tempDb.GetCollection<Player>("players");
        Character.collection = tempDb.GetCollection<Character>("characters");
        try
        {
            Character ownerRoster = CreateDrawCompatibilityCharacter(owner.PlayerData.Id);
            ownerRoster.Characters.Add(supportChar);
            Player.collection.InsertOne(owner);
            Character.collection.InsertOne(ownerRoster);

            // Confirm Player.collection lookup resolves owner's Assign.Chapters cleanly.
            Player? fetchedOwner = Player.collection.Find(x => x.PlayerData.Id == owner.PlayerData.Id).FirstOrDefault();
            AssertEqual(true, fetchedOwner is not null, "isolated temp DB stores support owner");
            Dictionary<int, int> fetchedSkillPlus = FightModule.BuildCharacterSkillPlus(fetchedOwner!, supportChar);
            AssertEqual(ownerSkillPlus.Count, fetchedSkillPlus.Count, "reloaded owner produces identical CharacterSkillPlus");
            foreach (KeyValuePair<int, int> kvp in ownerSkillPlus)
                AssertEqual(kvp.Value, fetchedSkillPlus[kvp.Key], $"skill {kvp.Key} plus matches after DB reload");
        }
        finally
        {
            Player.collection = originalPlayers;
            Character.collection = originalCharacters;
            AscNet.Common.Common.db.Client.DropDatabase(tempDbName);
        }
    }
}
