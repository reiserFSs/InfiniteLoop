using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.GameServer;
using AscNet.GameServer.Handlers;
using MessagePack;
using MongoDB.Driver;

namespace AscNet.Test;

internal partial class Program
{
    private static readonly string[] DlcRelink70Requests =
    [
        nameof(DlcRelinkSwitchStyleTypeRequest),
        nameof(DlcRelinkSwitchBattleCharacterRequest),
        nameof(DlcRelinkSetEmojiWheelRequest),
        nameof(DlcRelinkUseExpBooksRequest),
        nameof(DlcRelinkWearEquipRequest),
        nameof(DlcRelinkWearMultiEquipRequest),
        nameof(DlcRelinkUnwearEquipRequest),
        nameof(DlcRelinkLockEquipRequest),
        nameof(DlcRelinkUnlockEquipRequest),
        nameof(DlcRelinkSetEquipModRuleRequest),
        nameof(DlcRelinkEquipDiscardSignRequest),
        nameof(DlcRelinkRecordEquipPresetRequest),
        nameof(DlcRelinkDeleteEquipPresetRequest),
        nameof(DlcRelinkUseEquipPresetRequest),
        nameof(DlcRelinkPinEquipPresetRequest),
        nameof(DlcRelinkEquipComposeRequest),
        nameof(DlcRelinkEquipBreakRequest),
        nameof(DlcRelinkEquipAbsorbRequest),
        nameof(DlcRelinkEquipRemoveFactorRequest),
        nameof(DlcRelinkActivateTalentRequest),
        nameof(DlcRelinkDeactivateTalentRequest),
        nameof(DlcRelinkOneKeyUpgradeTalentRequest),
        nameof(DlcRelinkOneKeyResetTalentRequest),
        nameof(DlcRelinkSetMatchSubModeRequest),
        nameof(DlcRelinkCreateRoomAndSetMatchSubModeRequest),
        nameof(DlcRelinkQuitAndCreateRoomRequest),
        nameof(DlcRelinkSetNeedMatchTeammateRequest),
        nameof(DlcRelinkCasualPrepConfirmRequest),
        nameof(DlcRelinkFinalRankingQueryRankRequest),
        nameof(DlcRelinkFinalRankingVoteOrderRequest),
        nameof(DlcRelinkFinalRankingSkipVoteRequest),
        nameof(DlcRelinkFinalRankingPrepConfirmRequest),
        nameof(DlcRelinkFinalRankingSetExactMatchRequest),
        nameof(DlcRelinkLikeRequest),
        nameof(DlcRoomAnnounceRecruitRequest),
        nameof(DlcRoomAnnounceRecruitActRequest),
        nameof(DlcCreateRoomRequest),
        nameof(DlcQuitRoomRequest),
        nameof(DlcMatchRoomRequest),
        nameof(DlcCancelMatchRequest),
        nameof(DlcReadyRequest),
        nameof(DlcCancelReadyRequest),
        nameof(DlcSetShowStateRequest),
        nameof(DlcSetAutoMatchRequest),
        nameof(DlcSetAbilityLimitRequest),
        nameof(DlcBeginSelectRequest),
        nameof(DlcEndSelectRequest),
        nameof(DlcSelectRequest),
        nameof(DlcChangeLeaderRequest),
        nameof(DlcKickOutRequest),
        nameof(DlcEnterTargetRoomRequest),
        nameof(DlcEnterWorldRequest),
        nameof(SwitchWorldIdRequest),
        nameof(DlcPreCheckReconnectRequest),
        nameof(DlcAddLikeRequest),
        nameof(DlcUpdateLoadProcessRequest)
    ];

    /// <summary>DlcRelink 7.0 Overhaul: login push, RewardType 35, character/exp/talents, equipment, rooms, FinalRanking, solo settle, and BSON persistence.</summary>
    private static void ValidateDlcRelink70Compatibility()
    {
        PacketFactory.LoadPacketHandlers();
        foreach (string name in DlcRelink70Requests)
            _ = GetRegisteredRequestHandlerMethod(name);

        const long uid1 = 97_101;
        const long uid2 = 97_102;
        DateTimeOffset pinnedNow = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        Func<DateTimeOffset> savedClock = DlcRelinkModule.Clock;
        bool? savedVoteOverride = DlcRelinkModule.FinalRankingVoteEnabledOverride;
        DlcRelinkModule.Clock = () => pinnedNow;
        DlcRelinkModule.FinalRankingVoteEnabledOverride = null;
        DlcRoomModule.ResetAllRoomsForTests();

        try
        {
            // Verify TimeLimits helper covers 52921 (activity/chapters) and 52922 (FinalRanking).
            var timeLimits = DlcRelinkModule.BuildTimeLimits(pinnedNow).ToDictionary(t => t.Id);
            AssertEqual(true, timeLimits.ContainsKey(52921), "BuildTimeLimits includes 52921");
            AssertEqual(true, timeLimits.ContainsKey(52922), "BuildTimeLimits includes 52922");
            AssertEqual(true, DlcRelinkModule.OwnsDlcWorld(902), "OwnsDlcWorld(902)");
            AssertEqual(false, DlcRelinkModule.OwnsDlcWorld(200), "OwnsDlcWorld(200) is false");

            // Clean any prior test documents in this DB.
            DlcRelinkFinalRankingEntry.Collection.DeleteMany(Builders<DlcRelinkFinalRankingEntry>.Filter.Eq(e => e.ActivityId, 2));
            Player.collection.DeleteMany(Builders<Player>.Filter.In(p => p.PlayerData.Id, [uid1, uid2]));
            Inventory.collection.DeleteMany(Builders<Inventory>.Filter.In(i => i.Uid, [uid1, uid2]));

            var player1 = CreateDrawCompatibilityPlayer(uid1);
            player1.Id = MongoDB.Bson.ObjectId.GenerateNewId();
            player1.PlayerData.Name = "RelinkTester1";
            player1.PlayerData.Level = 80;
            Player.collection.InsertOne(player1);
            var inv1 = CreateDrawCompatibilityInventory(uid1, []);
            inv1.Id = MongoDB.Bson.ObjectId.GenerateNewId();
            inv1.Do(DlcRelinkModule.GameplayCoinItemId, 50000);
            Inventory.collection.InsertOne(inv1);

            var player2 = CreateDrawCompatibilityPlayer(uid2);
            player2.Id = MongoDB.Bson.ObjectId.GenerateNewId();
            player2.PlayerData.Name = "RelinkTester2";
            player2.PlayerData.Level = 80;
            Player.collection.InsertOne(player2);
            var inv2 = CreateDrawCompatibilityInventory(uid2, []);
            inv2.Id = MongoDB.Bson.ObjectId.GenerateNewId();
            Inventory.collection.InsertOne(inv2);

            using LoopbackSessionHarness harness1 = new(CreateDrawCompatibilityCharacter(uid1), player1, inv1, "dlcrelink-1", startClientLoop: false);
            using LoopbackSessionHarness harness2 = new(CreateDrawCompatibilityCharacter(uid2), player2, inv2, "dlcrelink-2", startClientLoop: false);
            Session s1 = harness1.Session;
            Session s2 = harness2.Session;
            s1.stage = CreateLoginAccountCompatibilityStage(uid1);
            s2.stage = CreateLoginAccountCompatibilityStage(uid2);

            int nextPacketId = 97_200;

            (T Response, List<(string Name, byte[] Content)> Pushes) CallOn<T>(LoopbackSessionHarness h, string requestName, object request)
            {
                int id = nextPacketId++;
                InvokeRegisteredRequestHandler(requestName, h.Session, id, request);
                List<(string Name, byte[] Content)> pushes = [];
                for (int i = 0; i < 64; i++)
                {
                    Packet packet = h.ReadPacket($"DlcRelink {requestName} pkt {i}");
                    if (packet.Type == Packet.ContentType.Push)
                    {
                        Packet.Push push = MessagePackSerializer.Deserialize<Packet.Push>(packet.Content);
                        pushes.Add((push.Name, push.Content));
                        continue;
                    }
                    AssertEqual(id, MessagePackSerializer.Deserialize<Packet.Response>(packet.Content).Id, $"{requestName} response id");
                    return (ReadResponsePayload<T>(packet, requestName.Replace("Request", "Response")), pushes);
                }
                throw new InvalidDataException($"Missing {requestName} response.");
            }

            List<(string Name, byte[] Content)> DrainAvailablePushes(LoopbackSessionHarness h, int expectedCount)
            {
                List<(string Name, byte[] Content)> pushes = [];
                for (int i = 0; i < expectedCount; i++)
                {
                    Packet packet = h.ReadPacket($"DlcRelink drain push {i}");
                    AssertEqual(Packet.ContentType.Push, packet.Type, "drained packet is push");
                    Packet.Push push = MessagePackSerializer.Deserialize<Packet.Push>(packet.Content);
                    pushes.Add((push.Name, push.Content));
                }
                return pushes;
            }

            T FindPush<T>(List<(string Name, byte[] Content)> pushes, string name) =>
                MessagePackSerializer.Deserialize<T>(pushes.Last(p => p.Name == name).Content);

            // ---- 1. Login notify push ----
            DlcRelinkModule.SendLoginNotify(s1);
            var loginPushes = DrainAvailablePushes(harness1, 1);
            var loginData = FindPush<NotifyDlcRelinkData>(loginPushes, nameof(NotifyDlcRelinkData)).DlcRelinkData;
            AssertEqual(2, loginData.ActivityId, "Login ActivityId = 2");
            AssertEqual(5, loginData.Characters.Count, "5 BattleCharacterIds initialized");
            AssertEqual(1021005, loginData.FightCharacterId, "Default FightCharacterId");
            AssertEqual(1, loginData.FinalRankingId, "Initial FinalRankingId = 1");
            AssertEqual(false, loginData.FinishedTutorial, "Initial FinishedTutorial = false");

            // ---- 2. RewardType = 35 GrantRelinkItem ----
            AssertEqual(true, DlcRelinkModule.IsRelinkItem(34000000), "34000000 is RelinkItem");
            AssertEqual(false, DlcRelinkModule.IsRelinkItem(97072), "97072 is regular currency not RelinkItem");

            AssertEqual(200, DlcRelinkModule.GrantRelinkItem(s1.player, 34000000, 200), "Grant basic shards");
            AssertEqual(200, DlcRelinkModule.GrantRelinkItem(s1.player, 34000001, 200), "Grant intermediate shards");
            AssertEqual(300, DlcRelinkModule.GrantRelinkItem(s1.player, 34000002, 300), "Grant advanced shards");
            AssertEqual(200, DlcRelinkModule.GrantRelinkItem(s1.player, 34000003, 200, s1), "Grant Dataset (L) with session push");
            var itemPushes = DrainAvailablePushes(harness1, 1);
            var itemNotify = FindPush<NotifyDlcRelinkItem>(itemPushes, nameof(NotifyDlcRelinkItem));
            AssertEqual(200, itemNotify.ChangedItems[34000003], "NotifyDlcRelinkItem reflects 200");
            AssertEqual(50, DlcRelinkModule.GrantRelinkItem(s1.player, 34000004, 50), "Grant Dataset (M)");
            AssertEqual(50, DlcRelinkModule.GrantRelinkItem(s1.player, 34000005, 50), "Grant Dataset (S)");
            AssertEqual(10, DlcRelinkModule.GrantRelinkItem(s1.player, 34000006, 10), "Grant Consolidation substrate");
            AssertEqual(10, DlcRelinkModule.GrantRelinkItem(s1.player, 34000007, 10), "Grant High Frequency substrate");
            AssertEqual(10, DlcRelinkModule.GrantRelinkItem(s1.player, 34000008, 10), "Grant Imprinting substrate");
            AssertEqual(10, DlcRelinkModule.GrantRelinkItem(s1.player, 34000011, 10), "Grant Hypertune substrate");

            bool threwInvalidItem = false;
            try { DlcRelinkModule.GrantRelinkItem(s1.player, 34999999, 1); }
            catch (InvalidDataException) { threwInvalidItem = true; }
            AssertEqual(true, threwInvalidItem, "Unknown RelinkItem throws InvalidDataException");

            // Transactional RewardHandler staging: save:false mutates in-memory only, rolls back cleanly, and pushes after commit.
            var relinkSnap = DlcRelinkModule.SnapshotRelinkItems(s1.player);
            int beforeBasic = s1.player.DlcRelink.RelinkItems[34000000];
            AssertEqual(7, DlcRelinkModule.GrantRelinkItem(s1.player, 34000000, 7, s1, save: false), "Transactional GrantRelinkItem save:false");
            AssertEqual(beforeBasic + 7, s1.player.DlcRelink.RelinkItems[34000000], "In-memory balance increased");
            var midBatchDb = Player.collection.Find(Builders<Player>.Filter.Eq(p => p.PlayerData.Id, uid1)).FirstOrDefault();
            AssertEqual(beforeBasic, midBatchDb!.DlcRelink.RelinkItems[34000000], "save:false did not flush player to MongoDB mid-batch");
            DlcRelinkModule.RestoreRelinkItems(s1.player, relinkSnap);
            AssertEqual(beforeBasic, s1.player.DlcRelink.RelinkItems[34000000], "RestoreRelinkItems rolled back cleanly");
            DlcRelinkModule.PushRelinkItems(s1, s1.player, [34000000]);
            var replayPush = FindPush<NotifyDlcRelinkItem>(DrainAvailablePushes(harness1, 1), nameof(NotifyDlcRelinkItem));
            AssertEqual(beforeBasic, replayPush.ChangedItems[34000000], "PushRelinkItems replayed current balance");

            // ---- 3. Character switch, style switch, emoji wheel ----
            var swCharOk = CallOn<DlcRelinkSwitchBattleCharacterResponse>(harness1, nameof(DlcRelinkSwitchBattleCharacterRequest),
                new DlcRelinkSwitchBattleCharacterRequest { Id = 1051005 }).Response;
            AssertEqual(0, swCharOk.Code, "SwitchBattleCharacter to 1051005");
            AssertEqual(1051005, swCharOk.CharacterId, "Switched FightCharacterId");

            var swCharBad = CallOn<DlcRelinkSwitchBattleCharacterResponse>(harness1, nameof(DlcRelinkSwitchBattleCharacterRequest),
                new DlcRelinkSwitchBattleCharacterRequest { Id = 9999999 }).Response;
            AssertEqual(DlcRelinkModule.CodeRelinkNotExistCharacterId, swCharBad.Code, "Invalid character rejected");

            // 1031005 requires condition 864018 (Normal stages cleared) -> locked initially.
            var swCharLocked = CallOn<DlcRelinkSwitchBattleCharacterResponse>(harness1, nameof(DlcRelinkSwitchBattleCharacterRequest),
                new DlcRelinkSwitchBattleCharacterRequest { Id = 1031005 }).Response;
            AssertEqual(DlcRelinkModule.CodeRelinkCharacterStyleLocked, swCharLocked.Code, "Locked character 1031005 rejected");

            var swStyleOk = CallOn<DlcRelinkSwitchStyleTypeResponse>(harness1, nameof(DlcRelinkSwitchStyleTypeRequest),
                new DlcRelinkSwitchStyleTypeRequest { CharacterId = 1021005, StyleType = 2 }).Response;
            AssertEqual(0, swStyleOk.Code, "SwitchStyleType 1021005 -> 2");
            AssertEqual(2, swStyleOk.StyleType, "StyleType updated to 2");

            var swStyleSame = CallOn<DlcRelinkSwitchStyleTypeResponse>(harness1, nameof(DlcRelinkSwitchStyleTypeRequest),
                new DlcRelinkSwitchStyleTypeRequest { CharacterId = 1021005, StyleType = 2 }).Response;
            AssertEqual(DlcRelinkModule.CodeRelinkSameStyleTypeError, swStyleSame.Code, "Same style rejected");

            var emojiOk = CallOn<DlcRelinkSetEmojiWheelResponse>(harness1, nameof(DlcRelinkSetEmojiWheelRequest),
                new DlcRelinkSetEmojiWheelRequest { EmojiWheelIds = [1, 2, 3, 4] }).Response;
            AssertEqual(0, emojiOk.Code, "SetEmojiWheel valid");

            var emojiDup = CallOn<DlcRelinkSetEmojiWheelResponse>(harness1, nameof(DlcRelinkSetEmojiWheelRequest),
                new DlcRelinkSetEmojiWheelRequest { EmojiWheelIds = [1, 1] }).Response;
            AssertEqual(DlcRelinkModule.CodeRelinkEmojiWheelRepeat, emojiDup.Code, "Duplicate emoji rejected");

            var emojiOver = CallOn<DlcRelinkSetEmojiWheelResponse>(harness1, nameof(DlcRelinkSetEmojiWheelRequest),
                new DlcRelinkSetEmojiWheelRequest { EmojiWheelIds = [1, 2, 3, 4, 5, 6, 7, 8, 9] }).Response;
            AssertEqual(DlcRelinkModule.CodeRelinkEmojiWheelOverLimit, emojiOver.Code, "Over-limit emoji rejected");

            // ---- 4. Exp Books (distinct characters + overflow refund) ----
            var (expRes1, expPushes1) = CallOn<DlcRelinkUseExpBooksResponse>(harness1, nameof(DlcRelinkUseExpBooksRequest),
                new DlcRelinkUseExpBooksRequest { CharacterId = 1021005, ExpBooks = new Dictionary<int, int> { [34000004] = 5, [34000005] = 3 } });
            AssertEqual(0, expRes1.Code, "UseExpBooks on 1021005 succeeded");
            AssertEqual(true, expRes1.NewLevel >= 20, $"1021005 leveled up to >= 20 (got {expRes1.NewLevel})");
            AssertEqual(true, expRes1.GainedTalentPoint >= 5, $"1021005 gained talent points ({expRes1.GainedTalentPoint})");
            var charPush1 = FindPush<NotifyDlcRelinkCharacterData>(expPushes1, nameof(NotifyDlcRelinkCharacterData));
            AssertEqual(expRes1.NewLevel, charPush1.Character[0].Level, "NotifyDlcRelinkCharacterData level matches");
            var itemPush1 = FindPush<NotifyDlcRelinkItem>(expPushes1, nameof(NotifyDlcRelinkItem));
            AssertEqual(45, itemPush1.ChangedItems[34000004], "Dataset (M) deducted to 45");

            // Distinct character 1051005: feed 200 Dataset (L) = 1,000,000 exp -> hits Lv.100 and returns overflow books!
            var (expRes2, _) = CallOn<DlcRelinkUseExpBooksResponse>(harness1, nameof(DlcRelinkUseExpBooksRequest),
                new DlcRelinkUseExpBooksRequest { CharacterId = 1051005, ExpBooks = new Dictionary<int, int> { [34000003] = 200 } });
            AssertEqual(0, expRes2.Code, "UseExpBooks to Lv.100 succeeded");
            AssertEqual(100, expRes2.NewLevel, "1051005 reached max level 100");
            AssertEqual(105, s1.player.DlcRelink.Characters[1051005].TotalTalentPoint, "1051005 has 105 total talent points");
            AssertEqual(true, expRes2.ReturnedBooks.Count > 0, "Overflow exp books returned");

            // At max level, further exp books rejected.
            var expAtMax = CallOn<DlcRelinkUseExpBooksResponse>(harness1, nameof(DlcRelinkUseExpBooksRequest),
                new DlcRelinkUseExpBooksRequest { CharacterId = 1051005, ExpBooks = new Dictionary<int, int> { [34000005] = 1 } }).Response;
            AssertEqual(DlcRelinkModule.CodeRelinkCharacterReachMaxLevel, expAtMax.Code, "Exp book at max level rejected");

            var expBadBook = CallOn<DlcRelinkUseExpBooksResponse>(harness1, nameof(DlcRelinkUseExpBooksRequest),
                new DlcRelinkUseExpBooksRequest { CharacterId = 1021005, ExpBooks = new Dictionary<int, int> { [34000000] = 1 } }).Response;
            AssertEqual(DlcRelinkModule.CodeRelinkInvalidExpBook, expBadBook.Code, "Non-exp-book shard rejected");

            // ---- 5. Talent tree: activate, prereq check, deactivate cascade, one-key upgrade & reset ----
            // On 1021005 style 1 (TreeId 1): 1004 requires PreTalentId 1003.
            var actPreFail = CallOn<DlcRelinkActivateTalentResponse>(harness1, nameof(DlcRelinkActivateTalentRequest),
                new DlcRelinkActivateTalentRequest { CharacterId = 1021005, StyleType = 1, TalentId = 1004 }).Response;
            AssertEqual(DlcRelinkModule.CodeRelinkTalentPreNotActivated, actPreFail.Code, "Activating child 1004 before prereq 1003 rejected");

            var (actRoot, actRootPushes) = CallOn<DlcRelinkActivateTalentResponse>(harness1, nameof(DlcRelinkActivateTalentRequest),
                new DlcRelinkActivateTalentRequest { CharacterId = 1021005, StyleType = 1, TalentId = 1003 });
            AssertEqual(0, actRoot.Code, "Activated root 1003");
            var treePush = FindPush<NotifyDlcRelinkTalentTreeData>(actRootPushes, nameof(NotifyDlcRelinkTalentTreeData));
            AssertEqual(1, treePush.TalentTreeData.Talents[1003].Level, "Talent 1003 Lv.1");
            AssertEqual(DlcRelinkModule.TalentStateActive, treePush.TalentTreeData.Talents[1003].State, "Talent 1003 Active");

            var actChild = CallOn<DlcRelinkActivateTalentResponse>(harness1, nameof(DlcRelinkActivateTalentRequest),
                new DlcRelinkActivateTalentRequest { CharacterId = 1021005, StyleType = 1, TalentId = 1004 }).Response;
            AssertEqual(0, actChild.Code, "Activated child 1004 after prereq 1003");
            AssertEqual(1, s1.player.DlcRelink.Characters[1021005].TalentTrees[1].UsedTalentPoints, "UsedTalentPoints = 1");

            // Deactivating 1003 suspends 1004!
            var (deactRoot, deactPushes) = CallOn<DlcRelinkDeactivateTalentResponse>(harness1, nameof(DlcRelinkDeactivateTalentRequest),
                new DlcRelinkDeactivateTalentRequest { CharacterId = 1021005, StyleType = 1, TalentId = 1003 });
            AssertEqual(0, deactRoot.Code, "Deactivated 1003");
            var treeAfterDeact = FindPush<NotifyDlcRelinkTalentTreeData>(deactPushes, nameof(NotifyDlcRelinkTalentTreeData)).TalentTreeData;
            AssertEqual(DlcRelinkModule.TalentStateInactive, treeAfterDeact.Talents[1003].State, "1003 Inactive");
            AssertEqual(DlcRelinkModule.TalentStateSuspended, treeAfterDeact.Talents[1004].State, "Child 1004 cascaded to Suspended");

            // OneKeyUpgradeTalent on Lv.100 1051005 style 1 (template 10510051 uses all 105 points across 28 talents).
            var (oneKeyUp, oneKeyUpPushes) = CallOn<DlcRelinkOneKeyUpgradeTalentResponse>(harness1, nameof(DlcRelinkOneKeyUpgradeTalentRequest),
                new DlcRelinkOneKeyUpgradeTalentRequest { CharacterId = 1051005, StyleType = 1 });
            AssertEqual(0, oneKeyUp.Code, "OneKeyUpgradeTalent 1051005 style 1");
            var fullTree = FindPush<NotifyDlcRelinkTalentTreeData>(oneKeyUpPushes, nameof(NotifyDlcRelinkTalentTreeData)).TalentTreeData;
            AssertEqual(105, fullTree.UsedTalentPoints, "Template 10510051 allocated all 105 talent points");
            AssertEqual(28, fullTree.Talents.Values.Count(t => t.State == DlcRelinkModule.TalentStateActive), "28 active template talents");

            // OneKeyResetTalent refunds all 105 points.
            var (oneKeyReset, resetPushes) = CallOn<DlcRelinkOneKeyResetTalentResponse>(harness1, nameof(DlcRelinkOneKeyResetTalentRequest),
                new DlcRelinkOneKeyResetTalentRequest { CharacterId = 1051005, StyleType = 1 });
            AssertEqual(0, oneKeyReset.Code, "OneKeyResetTalent succeeded");
            var resetTree = FindPush<NotifyDlcRelinkTalentTreeData>(resetPushes, nameof(NotifyDlcRelinkTalentTreeData)).TalentTreeData;
            AssertEqual(0, resetTree.UsedTalentPoints, "UsedTalentPoints reset to 0");

            // Re-upgrade so 1051005 has active talent score for persistence check.
            AssertEqual(0, CallOn<DlcRelinkOneKeyUpgradeTalentResponse>(harness1, nameof(DlcRelinkOneKeyUpgradeTalentRequest),
                new DlcRelinkOneKeyUpgradeTalentRequest { CharacterId = 1051005, StyleType = 1 }).Response.Code, "Re-apply template");

            // ---- 6. Equipment: ModRules, Compose, Lock/Unlock/Discard, Wear/MultiWear/Unwear, Presets, Absorb, RemoveFactor, Break ----
            var modRuleRes = CallOn<DlcRelinkSetEquipModRuleResponse>(harness1, nameof(DlcRelinkSetEquipModRuleRequest),
                new DlcRelinkSetEquipModRuleRequest
                {
                    Settings =
                    [
                        new DlcRelinkEquipModRuleSetting { RuleType = DlcRelinkModule.EquipRuleLock, EquipType = 1 << 1, EquipQuality = 1 << 2, EquipFactorIds = [] },
                        new DlcRelinkEquipModRuleSetting { RuleType = DlcRelinkModule.EquipRuleDiscard, EquipType = 0, EquipQuality = 1 << 1, EquipFactorIds = [] }
                    ]
                }).Response;
            AssertEqual(0, modRuleRes.Code, "SetEquipModRule succeeded");

            // Compose 3 purple random equips (auto-discarded by rule 2) and 3 gold slot-1 equips (auto-locked by rule 1).
            var (compPurple, compPurplePushes) = CallOn<DlcRelinkEquipComposeResponse>(harness1, nameof(DlcRelinkEquipComposeRequest),
                new DlcRelinkEquipComposeRequest { ComposeId = 1, Count = 3, EquipType = 0, SelectedFactorId = 0 });
            AssertEqual(0, compPurple.Code, "Compose purple succeeded");
            AssertEqual(3, compPurple.EquipRewardGoodsList.Count, "3 purple equips composed");
            var newPurple = FindPush<NotifyDlcRelinkNewEquip>(compPurplePushes, nameof(NotifyDlcRelinkNewEquip)).EquipDatas;
            AssertEqual(true, newPurple.All(e => e.IsDiscarded && !e.IsLocked), "Auto-discard rule applied to purple equips");

            var (compGold, compGoldPushes) = CallOn<DlcRelinkEquipComposeResponse>(harness1, nameof(DlcRelinkEquipComposeRequest),
                new DlcRelinkEquipComposeRequest { ComposeId = 2, Count = 3, EquipType = 1, SelectedFactorId = 0 });
            AssertEqual(0, compGold.Code, "Compose gold slot-1 succeeded");
            AssertEqual(true, compGold.EquipRewardGoodsList.All(r => r.EquipUid > 0 && r.RewardGoods is null), "Equip compose reward entries leave RewardGoods null");
            var newGold = FindPush<NotifyDlcRelinkNewEquip>(compGoldPushes, nameof(NotifyDlcRelinkNewEquip)).EquipDatas;
            AssertEqual(true, newGold.All(e => e.IsLocked && !e.IsDiscarded), "Auto-lock rule applied to gold slot-1 equips");

            // Targeted factor compose requires Nightmare clear (864002) -> blocked initially.
            var compTargetLocked = CallOn<DlcRelinkEquipComposeResponse>(harness1, nameof(DlcRelinkEquipComposeRequest),
                new DlcRelinkEquipComposeRequest { ComposeId = 2, Count = 1, EquipType = 1, SelectedFactorId = 10003 }).Response;
            AssertEqual(DlcRelinkModule.CodeRelinkEquipComposeNotUnlocked, compTargetLocked.Code, "Targeted compose blocked before 864002");

            long gold1 = newGold[0].Uid;
            long gold2 = newGold[1].Uid;
            long gold3 = newGold[2].Uid;
            long purple1 = newPurple[0].Uid;

            // Lock/Unlock/Discard transitions
            AssertEqual(DlcRelinkModule.CodeRelinkEquipAlreadyLocked,
                CallOn<DlcRelinkLockEquipResponse>(harness1, nameof(DlcRelinkLockEquipRequest), new DlcRelinkLockEquipRequest { EquipUid = gold1 }).Response.Code,
                "Already locked returns AlreadyLocked");
            AssertEqual(0, CallOn<DlcRelinkUnlockEquipResponse>(harness1, nameof(DlcRelinkUnlockEquipRequest), new DlcRelinkUnlockEquipRequest { EquipUid = gold2 }).Response.Code, "Unlock gold2");
            AssertEqual(0, CallOn<DlcRelinkUnlockEquipResponse>(harness1, nameof(DlcRelinkUnlockEquipRequest), new DlcRelinkUnlockEquipRequest { EquipUid = gold3 }).Response.Code, "Unlock gold3");
            AssertEqual(0, CallOn<DlcRelinkEquipDiscardSignResponse>(harness1, nameof(DlcRelinkEquipDiscardSignRequest),
                new DlcRelinkEquipDiscardSignRequest { EquipUid = purple1, Sign = false }).Response.Code, "Clear discard on purple1");

            // Wear / MultiWear / Unwear + Preset lifecycle
            var (wearOk, wearPushes) = CallOn<DlcRelinkWearEquipResponse>(harness1, nameof(DlcRelinkWearEquipRequest),
                new DlcRelinkWearEquipRequest { CharacterId = 1051005, SlotIndex = 1, EquipUid = gold1 });
            AssertEqual(0, wearOk.Code, "Wear gold1 on slot 1");
            AssertEqual(gold1, FindPush<NotifyDlcRelinkCharacterData>(wearPushes, nameof(NotifyDlcRelinkCharacterData)).Character[0].Equip[1], "Equip slot 1 synced");

            AssertEqual(DlcRelinkModule.CodeRelinkEquipSlotNotMatch,
                CallOn<DlcRelinkWearEquipResponse>(harness1, nameof(DlcRelinkWearEquipRequest),
                    new DlcRelinkWearEquipRequest { CharacterId = 1051005, SlotIndex = 2, EquipUid = gold1 }).Response.Code,
                "Slot/type mismatch rejected");

            // Record, Pin (moves preset to key EquipPresetBeginId=1), Use, Delete preset
            // Slot/type mismatch in preset rejected (gold1 is slot 1, cannot be recorded in slot 2).
            AssertEqual(DlcRelinkModule.CodeRelinkEquipSlotNotMatch,
                CallOn<DlcRelinkRecordEquipPresetResponse>(harness1, nameof(DlcRelinkRecordEquipPresetRequest),
                    new DlcRelinkRecordEquipPresetRequest { EquipPresetId = 1, Name = "BadSlot", EquipPreset = new Dictionary<int, long> { [2] = gold1 } }).Response.Code,
                "RecordEquipPreset rejects slot/type mismatch");

            var (recPreset, presetPushes) = CallOn<DlcRelinkRecordEquipPresetResponse>(harness1, nameof(DlcRelinkRecordEquipPresetRequest),
                new DlcRelinkRecordEquipPresetRequest { EquipPresetId = 1, Name = "MainBuild", EquipPreset = new Dictionary<int, long> { [1] = gold1 } });
            AssertEqual(0, recPreset.Code, "RecordEquipPreset 1");
            AssertEqual("MainBuild", FindPush<NotifyDlcRelinkEquipPreset>(presetPushes, nameof(NotifyDlcRelinkEquipPreset)).EquipPresetSets[1].Name, "Preset pushed");

            AssertEqual(0, CallOn<DlcRelinkRecordEquipPresetResponse>(harness1, nameof(DlcRelinkRecordEquipPresetRequest),
                new DlcRelinkRecordEquipPresetRequest { EquipPresetId = 2, Name = "AltBuild", EquipPreset = new Dictionary<int, long> { [1] = gold2 } }).Response.Code,
                "RecordEquipPreset 2");

            AssertEqual(DlcRelinkModule.CodeRelinkEquipPresetNameTooLong,
                CallOn<DlcRelinkRecordEquipPresetResponse>(harness1, nameof(DlcRelinkRecordEquipPresetRequest),
                    new DlcRelinkRecordEquipPresetRequest { EquipPresetId = 3, Name = "WayTooLongPresetName" }).Response.Code,
                "Preset name > 10 chars rejected");

            // Pin preset 2 -> moves AltBuild to key 1 and shifts MainBuild to key 2!
            var (pinRes, pinPushes) = CallOn<DlcRelinkPinEquipPresetResponse>(harness1, nameof(DlcRelinkPinEquipPresetRequest),
                new DlcRelinkPinEquipPresetRequest { EquipPresetId = 2 });
            AssertEqual(0, pinRes.Code, "PinEquipPreset 2");
            var pinnedSets = FindPush<NotifyDlcRelinkEquipPreset>(pinPushes, nameof(NotifyDlcRelinkEquipPreset)).EquipPresetSets;
            AssertEqual("AltBuild", pinnedSets[1].Name, "Pinned preset moved to key 1");
            AssertEqual("MainBuild", pinnedSets[2].Name, "Previous preset 1 shifted to key 2");

            // Pin MainBuild back to key 1 so slot 1 holds MainBuild (gold1).
            AssertEqual(0, CallOn<DlcRelinkPinEquipPresetResponse>(harness1, nameof(DlcRelinkPinEquipPresetRequest),
                new DlcRelinkPinEquipPresetRequest { EquipPresetId = 2 }).Response.Code, "Pin MainBuild back to key 1");
            AssertEqual("MainBuild", s1.player.DlcRelink.EquipPresets[1].Name, "MainBuild back at key 1");
            AssertEqual(0, CallOn<DlcRelinkDeleteEquipPresetResponse>(harness1, nameof(DlcRelinkDeleteEquipPresetRequest),
                new DlcRelinkDeleteEquipPresetRequest { EquipPresetId = 2 }).Response.Code, "Delete preset 2");

            AssertEqual(0, CallOn<DlcRelinkUseEquipPresetResponse>(harness1, nameof(DlcRelinkUseEquipPresetRequest),
                new DlcRelinkUseEquipPresetRequest { EquipPresetId = 1, CharacterId = 1021005 }).Response.Code, "UseEquipPreset transfers equip to 1021005");
            AssertEqual(gold1, s1.player.DlcRelink.Characters[1021005].Equip[1], "1021005 wears gold1");
            AssertEqual(false, s1.player.DlcRelink.Characters[1051005].Equip.ContainsKey(1), "1051005 unequipped gold1");

            // WearMultiEquip back onto 1051005 and Unwear
            AssertEqual(0, CallOn<DlcRelinkWearMultiEquipResponse>(harness1, nameof(DlcRelinkWearMultiEquipRequest),
                new DlcRelinkWearMultiEquipRequest { CharacterId = 1051005, SlotId2EquipUid = new Dictionary<int, long> { [1] = gold1 } }).Response.Code, "WearMultiEquip");
            AssertEqual(0, CallOn<DlcRelinkUnwearEquipResponse>(harness1, nameof(DlcRelinkUnwearEquipRequest),
                new DlcRelinkUnwearEquipRequest { CharacterId = 1051005, SlotIndex = 1 }).Response.Code, "UnwearEquip");

            // Absorb validation guards (P1 #12): >2 fodder rejected, duplicate InheritSlotsIndex rejected.
            AssertEqual(DlcRelinkModule.CodeRelinkAbsorbEquipOverLimit,
                CallOn<DlcRelinkEquipAbsorbResponse>(harness1, nameof(DlcRelinkEquipAbsorbRequest),
                    new DlcRelinkEquipAbsorbRequest
                    {
                        EquipUid = gold1,
                        MaterialId = 0,
                        AbsorbEquipList =
                        [
                            new DlcRelinkAbsorbEquipInfo { EquipUid = gold2 },
                            new DlcRelinkAbsorbEquipInfo { EquipUid = gold3 },
                            new DlcRelinkAbsorbEquipInfo { EquipUid = purple1 }
                        ]
                    }).Response.Code,
                "Absorb > 2 equips rejected with OverLimit");

            AssertEqual(DlcRelinkModule.CodeRelinkMatchParamError,
                CallOn<DlcRelinkEquipAbsorbResponse>(harness1, nameof(DlcRelinkEquipAbsorbRequest),
                    new DlcRelinkEquipAbsorbRequest
                    {
                        EquipUid = gold1,
                        MaterialId = 34000008,
                        AbsorbEquipList = [new DlcRelinkAbsorbEquipInfo { EquipUid = gold2, InheritSlotsIndex = [0, 0] }]
                    }).Response.Code,
                "Duplicate InheritSlotsIndex rejected");

            // Absorb with Hypertune substrate (34000011: Imprint 1 trait + raise to max level!)
            int abilityBeforeAbsorb = s1.player.DlcRelink.Equips.Single(e => e.Uid == gold1).EquipAbility;
            var (absorbRes, absorbPushes) = CallOn<DlcRelinkEquipAbsorbResponse>(harness1, nameof(DlcRelinkEquipAbsorbRequest),
                new DlcRelinkEquipAbsorbRequest
                {
                    EquipUid = gold1,
                    MaterialId = 34000011,
                    AbsorbEquipList = [new DlcRelinkAbsorbEquipInfo { EquipUid = gold2, InheritSlotsIndex = [0] }]
                });
            AssertEqual(0, absorbRes.Code, "EquipAbsorb with Hypertune succeeded");
            AssertEqual(1, absorbRes.NewFactorSlots.Count, "1 new deputy slot created");
            AssertEqual(true, absorbRes.EquipData!.EquipAbility > abilityBeforeAbsorb, "EquipAbility increased after absorb");
            AssertEqual(13, absorbRes.NewFactorSlots[0].Attributes[0].Level, "Hypertune raised gold trait to max level 13");
            AssertEqual(true, FindPush<NotifyDlcRelinkRemoveEquip>(absorbPushes, nameof(NotifyDlcRelinkRemoveEquip)).EquipUids.Contains(gold2), "gold2 removed");

            // Give gold3 two deputy slots so we can test 3-slot inherit exceeding gold1's 2 remaining slots (slot-1 core gold has 3 max deputy slots),
            // and 1-fodder EffectType=1 (34000006) consolidating 2 traits into 1 deputy slot!
            var gold3Rec = s1.player.DlcRelink.Equips.Single(e => e.Uid == gold3);
            gold3Rec.AttributeSlots[1] = new DlcRelinkEquipAttributeSlotRecord
            {
                Attributes =
                [
                    new DlcRelinkEquipAttributeRecord
                    {
                        FactorId = gold3Rec.MainFactors[0].FactorId,
                        Level = 5,
                        EquipTemplate = gold3Rec.TemplateId,
                        IsActive = true
                    }
                ]
            };
            gold3Rec.AttributeSlots[2] = new DlcRelinkEquipAttributeSlotRecord
            {
                Attributes =
                [
                    new DlcRelinkEquipAttributeRecord
                    {
                        FactorId = gold3Rec.MainFactors[0].FactorId,
                        Level = 4,
                        EquipTemplate = gold3Rec.TemplateId,
                        IsActive = true
                    }
                ]
            };
            s1.player.Save();

            // Self-choose capacity check: gold1 has 1/3 deputy slots (2 empty), requesting 3 slots from gold3 MUST fail with CodeRelinkEquipSlotNotEnough without consuming gold3!
            AssertEqual(DlcRelinkModule.CodeRelinkEquipSlotNotEnough,
                CallOn<DlcRelinkEquipAbsorbResponse>(harness1, nameof(DlcRelinkEquipAbsorbRequest),
                    new DlcRelinkEquipAbsorbRequest
                    {
                        EquipUid = gold1,
                        MaterialId = 34000008,
                        AbsorbEquipList = [new DlcRelinkAbsorbEquipInfo { EquipUid = gold3, InheritSlotsIndex = [0, 1, 2] }]
                    }).Response.Code,
                "Self-choose exceeding empty deputy slots rejected with EquipSlotNotEnough");
            AssertEqual(true, s1.player.DlcRelink.Equips.Any(e => e.Uid == gold3), "gold3 not consumed on slot capacity rejection");

            // 1-fodder double-trait consolidation (34000006, EffectType=1 100%): produces 1 deputy slot with 2 attributes!
            var consolRes = CallOn<DlcRelinkEquipAbsorbResponse>(harness1, nameof(DlcRelinkEquipAbsorbRequest),
                new DlcRelinkEquipAbsorbRequest
                {
                    EquipUid = gold1,
                    MaterialId = 34000006,
                    AbsorbEquipList = [new DlcRelinkAbsorbEquipInfo { EquipUid = gold3 }]
                }).Response;
            AssertEqual(0, consolRes.Code, "1-fodder Consolidation EquipAbsorb succeeded");
            AssertEqual(1, consolRes.NewFactorSlots.Count, "1 new deputy slot created");
            AssertEqual(2, consolRes.NewFactorSlots[0].Attributes.Count, "1-fodder EffectType=1 consolidated 2 traits into 1 deputy slot");
            AssertEqual(2, s1.player.DlcRelink.Equips.Single(e => e.Uid == gold1).AttributeSlots.Count, "gold1 has 2 deputy slots");

            var removeFactorRes = CallOn<DlcRelinkEquipRemoveFactorResponse>(harness1, nameof(DlcRelinkEquipRemoveFactorRequest),
                new DlcRelinkEquipRemoveFactorRequest { Uid = gold1, SlotId = 1 }).Response;
            AssertEqual(0, removeFactorRes.Code, "EquipRemoveFactor slot 1");
            AssertEqual(1, removeFactorRes.EquipData!.AttributeSlots.Count, "1 deputy slot remains");
            AssertEqual(true, removeFactorRes.EquipData.AttributeSlots.ContainsKey(1), "Remaining slot reindexed to 1");

            // Break unlocked purple equips (verify DlcRelinkBreak FixOutputCount: 5 gold + 3 basic shards per purple).
            var (breakRes, breakPushes) = CallOn<DlcRelinkEquipBreakResponse>(harness1, nameof(DlcRelinkEquipBreakRequest),
                new DlcRelinkEquipBreakRequest { EquipUidList = [newPurple[0].Uid, newPurple[1].Uid] });
            AssertEqual(0, breakRes.Code, "EquipBreak 2 purple equips");
            AssertEqual(true, breakRes.BreakRewardGoodsList.Any(r => r.RewardGoods?.TemplateId == 34000000 && r.RewardGoods.Count == 6), "Break granted 6 Basic Gear Shards");
            AssertEqual(true, breakRes.BreakRewardGoodsList.Any(r => r.RewardGoods?.TemplateId == DlcRelinkModule.GameplayCoinItemId && r.RewardGoods.Count == 10), "Break granted 10 Gameplay Coins");
            AssertEqual(2, FindPush<NotifyDlcRelinkRemoveEquip>(breakPushes, nameof(NotifyDlcRelinkRemoveEquip)).EquipUids.Count, "2 broken equips removed");

            // Breaking locked equip rejected.
            AssertEqual(DlcRelinkModule.CodeRelinkEquipAlreadyLocked,
                CallOn<DlcRelinkEquipBreakResponse>(harness1, nameof(DlcRelinkEquipBreakRequest),
                    new DlcRelinkEquipBreakRequest { EquipUidList = [gold1] }).Response.Code,
                "Break locked equip rejected");

            // ---- 7. Solo / Tutorial Enter & Settle (unlocks Tutorial + Normal + Nightmare for Rank) ----
            // Locked Nightmare stage 9006 rejected before unlock condition is met (P1 #13).
            DlcRelinkModule.EnterDlcFight(s1, new Packet.Request { Id = ++nextPacketId, Name = nameof(DlcSingleEnterFightRequest) },
                new DlcSingleEnterFightRequest { WorldId = 902, LevelId = 9006 });
            var enterLockedRes = ReadResponsePayload<DlcRelinkSingleEnterFightResponse>(
                harness1.ReadPacket("DlcRelink EnterDlcFight locked 9006"), nameof(DlcSingleEnterFightResponse));
            AssertEqual(true, enterLockedRes.Code != 0, "EnterDlcFight rejects locked stage 9006");

            // Tutorial 9021 locks 10510051 (StyleType=1) even if player's 1051005 is currently StyleType=2!
            AssertEqual(0, CallOn<DlcRelinkSwitchStyleTypeResponse>(harness1, nameof(DlcRelinkSwitchStyleTypeRequest),
                new DlcRelinkSwitchStyleTypeRequest { CharacterId = 1051005, StyleType = 2 }).Response.Code, "Switch 1051005 to StyleType=2 before tutorial");
            DlcRelinkModule.EnterDlcFight(s1, new Packet.Request { Id = ++nextPacketId, Name = nameof(DlcSingleEnterFightRequest) },
                new DlcSingleEnterFightRequest { WorldId = 902, LevelId = 9021 });
            var enterTutPkt = harness1.ReadPacket("DlcRelink EnterDlcFight 9021");
            var enterTutRes = ReadResponsePayload<DlcRelinkSingleEnterFightResponse>(enterTutPkt, nameof(DlcSingleEnterFightResponse));
            AssertEqual(0, enterTutRes.Code, "EnterDlcFight tutorial 9021");
            AssertEqual(true, enterTutRes.WorldData!.IsTeaching, "9021 is teaching");
            AssertEqual(1, enterTutRes.WorldData.Players[0].NpcList[0].Character!.StyleType, "LockCharacterId StyleType=1 preserved in WorldData");
            AssertEqual(0, CallOn<DlcRelinkSwitchStyleTypeResponse>(harness1, nameof(DlcRelinkSwitchStyleTypeRequest),
                new DlcRelinkSwitchStyleTypeRequest { CharacterId = 1051005, StyleType = 1 }).Response.Code, "Switch 1051005 back to StyleType=1");

            // P0 #2: Normal defeat (IsPlayerWin=false, SettleState=0) MUST NOT mark tutorial cleared or grant win rewards!
            var tutDefeatReq = new DlcSingleFightSettleRequest
            {
                DlcReportWorldResult = new Theatre5DlcReportWorldResult
                {
                    DlcFightSettleData = new Theatre5DlcFightResultData
                    {
                        IsPlayerWin = false,
                        SettleState = 0,
                        FinishTime = 30,
                        WorldData = new Theatre5WorldData { WorldId = 902, LevelId = 9021 }
                    }
                }
            };
            DlcRelinkModule.SettleDlcFight(s1, new Packet.Request { Id = ++nextPacketId, Name = nameof(DlcSingleFightSettleRequest), Content = MessagePackSerializer.Serialize(tutDefeatReq) });
            DlcRelinkSingleFightSettleResponse? tutDefeatRes = null;
            for (int i = 0; i < 16; i++)
            {
                Packet p = harness1.ReadPacket($"tut defeat {i}");
                if (p.Type == Packet.ContentType.Response)
                {
                    tutDefeatRes = ReadResponsePayload<DlcRelinkSingleFightSettleResponse>(p, nameof(DlcSingleFightSettleResponse));
                    break;
                }
            }
            AssertEqual(0, tutDefeatRes!.Code, "Defeat SettleDlcFight returned Code 0");
            AssertEqual(false, tutDefeatRes.DlcFightSettleData!.ResultData.IsPlayerWin, "Defeat stays IsPlayerWin=false when SettleState=0");
            AssertEqual(false, s1.player.DlcRelink.FinishedTutorial, "Defeat did not complete tutorial");
            AssertEqual(0, s1.player.DlcRelink.Levels[9021].PassCount, "Defeat did not increment PassCount");

            var tutSettleReq = new DlcSingleFightSettleRequest
            {
                DlcReportWorldResult = new Theatre5DlcReportWorldResult
                {
                    DlcFightSettleData = new Theatre5DlcFightResultData
                    {
                        IsPlayerWin = true,
                        FinishTime = 45,
                        WorldData = new Theatre5WorldData { WorldId = 902, LevelId = 9021 }
                    }
                }
            };
            var tutSettlePacket = new Packet.Request { Id = ++nextPacketId, Name = nameof(DlcSingleFightSettleRequest), Content = MessagePackSerializer.Serialize(tutSettleReq) };
            AssertEqual(true, DlcRelinkModule.OwnsDlcSettleWorld(tutSettlePacket), "OwnsDlcSettleWorld true for 902");
            DlcRelinkModule.SettleDlcFight(s1, tutSettlePacket);
            // Read pushes + settle response
            DlcRelinkSingleFightSettleResponse? tutSettleRes = null;
            for (int i = 0; i < 16; i++)
            {
                Packet p = harness1.ReadPacket($"tut settle {i}");
                if (p.Type == Packet.ContentType.Response)
                {
                    tutSettleRes = ReadResponsePayload<DlcRelinkSingleFightSettleResponse>(p, nameof(DlcSingleFightSettleResponse));
                    break;
                }
            }
            AssertEqual(0, tutSettleRes!.Code, "SettleDlcFight 9021 succeeded");
            AssertEqual(true, s1.player.DlcRelink.FinishedTutorial, "FinishedTutorial persisted true");

            // Clear Normal 9002 with a Lv.1 character to verify pre-EXP NpcList level (P1 #13) & null RewardGoods on equip drops (P0 #5).
            int lv1CharId = s1.player.DlcRelink.Characters.Values.First(c => c.Level == 1).CharacterId;
            AssertEqual(0, CallOn<DlcRelinkSwitchBattleCharacterResponse>(harness1, nameof(DlcRelinkSwitchBattleCharacterRequest),
                new DlcRelinkSwitchBattleCharacterRequest { Id = lv1CharId }).Response.Code, "Switch to Lv.1 character");
            int levelBefore9002 = s1.player.DlcRelink.Characters[lv1CharId].Level;
            var normSettleReq = new DlcSingleFightSettleRequest
            {
                DlcReportWorldResult = new Theatre5DlcReportWorldResult
                {
                    DlcFightSettleData = new Theatre5DlcFightResultData
                    {
                        IsPlayerWin = true,
                        FinishTime = 95,
                        WorldData = new Theatre5WorldData { WorldId = 902, LevelId = 9002 }
                    }
                }
            };
            DlcRelinkModule.SettleDlcFight(s1, new Packet.Request { Id = ++nextPacketId, Name = nameof(DlcSingleFightSettleRequest), Content = MessagePackSerializer.Serialize(normSettleReq) });
            DlcRelinkSingleFightSettleResponse? normSettleRes = null;
            for (int i = 0; i < 16; i++)
            {
                Packet p = harness1.ReadPacket($"9002 settle {i}");
                if (p.Type == Packet.ContentType.Response)
                {
                    normSettleRes = ReadResponsePayload<DlcRelinkSingleFightSettleResponse>(p, nameof(DlcSingleFightSettleResponse));
                    break;
                }
            }
            AssertEqual(0, normSettleRes!.Code, "SettleDlcFight 9002 succeeded");
            AssertEqual(true, normSettleRes.DlcFightSettleData!.RelinkSettleResult.IsNewRecord, "9002 FirstPass is NewRecord");
            AssertEqual(levelBefore9002, normSettleRes.DlcFightSettleData.ResultData.WorldData!.Players[0].NpcList[0].Level, "Settle WorldData NpcList emits pre-EXP level");
            AssertEqual(true, s1.player.DlcRelink.Characters[lv1CharId].Level > levelBefore9002, "Lv.1 character leveled up from 9002 FirstExp");
            AssertEqual(true, normSettleRes.DlcFightSettleData.RelinkSettleResult.RewardGoodsList.Where(r => r.EquipUid > 0).All(r => r.RewardGoods is null), "Settle equip drops leave RewardGoods null");
            AssertEqual(true, s1.player.DlcRelink.Levels[9002].FirstPass, "9002 FirstPass recorded");
            AssertEqual(95, s1.player.DlcRelink.Levels[9002].GoodFinishTime, "9002 GoodFinishTime = 95");
            AssertEqual(0, CallOn<DlcRelinkSwitchBattleCharacterResponse>(harness1, nameof(DlcRelinkSwitchBattleCharacterRequest),
                new DlcRelinkSwitchBattleCharacterRequest { Id = 1051005 }).Response.Code, "Switch back to 1051005");

            // Mark 9006 passed so FinalRanking condition 864023 & targeted compose 864002 unlock!
            s1.player.DlcRelink.Levels[9006] = new DlcRelinkLevelRecord { Level = 9006, FirstPass = true, PassCount = 1, GoodFinishTime = 120 };
            s1.player.Save();

            // Verify targeted compose now succeeds for FactorId 10003 on slot 1!
            var (compTargetOk, compTargetPushes) = CallOn<DlcRelinkEquipComposeResponse>(harness1, nameof(DlcRelinkEquipComposeRequest),
                new DlcRelinkEquipComposeRequest { ComposeId = 2, Count = 1, EquipType = 1, SelectedFactorId = 10003 });
            AssertEqual(0, compTargetOk.Code, "Targeted compose succeeded after 9006 clear");
            AssertEqual(10003, FindPush<NotifyDlcRelinkNewEquip>(compTargetPushes, nameof(NotifyDlcRelinkNewEquip)).EquipDatas[0].MainFactors[0].FactorId, "Targeted FactorId matched");

            // ---- 8. Rooms, SubMode, Prep, Vote, ExactMatch, Recruit, Like ----
            // LevelType==2 (9025) rejected in Casual submode (P1 #13).
            AssertEqual(DlcRelinkModule.CodeRelinkMatchParamError,
                CallOn<DlcRelinkCreateRoomAndSetMatchSubModeResponse>(harness1,
                    nameof(DlcRelinkCreateRoomAndSetMatchSubModeRequest),
                    new DlcRelinkCreateRoomAndSetMatchSubModeRequest { SubMode = DlcRelinkModule.RoomSubModeCasual, PreferredLevelIds = [9025] }).Response.Code,
                "FinalRanking LevelType=2 rejected in Casual submode");

            var (createSubRes, createSubPushes) = CallOn<DlcRelinkCreateRoomAndSetMatchSubModeResponse>(harness1,
                nameof(DlcRelinkCreateRoomAndSetMatchSubModeRequest),
                new DlcRelinkCreateRoomAndSetMatchSubModeRequest { SubMode = DlcRelinkModule.RoomSubModeCasual, PreferredLevelIds = [9002] });
            AssertEqual(0, createSubRes.Code, "CreateRoomAndSetMatchSubMode Casual");
            var createdRoom = FindPush<DlcRoomDataNotify>(createSubPushes, nameof(DlcRoomDataNotify)).RoomData;
            AssertEqual(902, createdRoom.WorldId, "Room WorldId = 902");
            AssertEqual(9002, createdRoom.PreferredLevelIds[0], "Room PreferredLevelIds = [9002]");

            // Sole member entering own RoomId (IsRejoin=false) does NOT orphan/evict the room (P0 #4).
            var reEnterOwn = CallOn<DlcEnterTargetRoomResponse>(harness1, nameof(DlcEnterTargetRoomRequest),
                new DlcEnterTargetRoomRequest { RoomId = createdRoom.Id, WorldId = 902, IsRejoin = false }).Response;
            AssertEqual(0, reEnterOwn.Code, "Sole member re-entering own room succeeds");
            AssertEqual(createdRoom.Id, DlcRoomModule.GetRoomForPlayer(uid1)!.RoomId, "Own room remains registered");

            // DlcSelect validates character & persists FightCharacterId (P1 #13).
            AssertEqual(DlcRelinkModule.CodeRelinkNotExistCharacterId,
                CallOn<DlcSelectResponse>(harness1, nameof(DlcSelectRequest), new DlcSelectRequest { CharacterId = 999999 }).Response.Code,
                "DlcSelect rejects invalid Relink character");
            AssertEqual(0, CallOn<DlcSelectResponse>(harness1, nameof(DlcSelectRequest), new DlcSelectRequest { CharacterId = 1021005 }).Response.Code, "DlcSelect valid character");
            AssertEqual(1021005, s1.player.DlcRelink.FightCharacterId, "DlcSelect persisted FightCharacterId");
            AssertEqual(0, CallOn<DlcSelectResponse>(harness1, nameof(DlcSelectRequest), new DlcSelectRequest { CharacterId = 1051005 }).Response.Code, "DlcSelect back to 1051005");

            // ExactMatch fails in Casual mode.
            AssertEqual(DlcRelinkModule.CodeFinalRankingExactMatchNotRankMode,
                CallOn<DlcRelinkFinalRankingSetExactMatchResponse>(harness1, nameof(DlcRelinkFinalRankingSetExactMatchRequest),
                    new DlcRelinkFinalRankingSetExactMatchRequest { Enable = true }).Response.Code,
                "ExactMatch rejected in Casual mode");

            // CancelMatch rejected when not in RoomStateMatch (P1 #13).
            AssertEqual(DlcRelinkModule.CodeMatchPlayerNotInMatchPool,
                CallOn<DlcCancelMatchResponse>(harness1, nameof(DlcCancelMatchRequest), new DlcCancelMatchRequest()).Response.Code,
                "CancelMatch rejected outside RoomStateMatch");

            // Casual match -> enters Casual prep -> confirm locks room!
            var (matchCasRes, matchCasPushes) = CallOn<DlcMatchRoomResponse>(harness1, nameof(DlcMatchRoomRequest),
                new DlcMatchRoomRequest { WorldInfoId = 902, LevelId = 9002, NeedMatchCountCheck = true });
            AssertEqual(0, matchCasRes.Code, "DlcMatchRoom Casual");
            var casEnterPrep = FindPush<NotifyDlcRelinkCasualEnterPrep>(matchCasPushes, nameof(NotifyDlcRelinkCasualEnterPrep));
            AssertEqual(true, casEnterPrep.PrepEndTime > casEnterPrep.PrepStartTime, "CasualEnterPrep times valid");

            // Join rejected while room is in Casual prep (P1 #13).
            AssertEqual(DlcRelinkModule.CodeMatchRoomSucceedNotDoIt,
                CallOn<DlcEnterTargetRoomResponse>(harness2, nameof(DlcEnterTargetRoomRequest),
                    new DlcEnterTargetRoomRequest { RoomId = createdRoom.Id, WorldId = 902 }).Response.Code,
                "Cannot join room already in Prep state");

            var (casConfirm, casConfirmPushes) = CallOn<DlcRelinkCasualPrepConfirmResponse>(harness1, nameof(DlcRelinkCasualPrepConfirmRequest),
                new DlcRelinkCasualPrepConfirmRequest { Confirm = true });
            AssertEqual(0, casConfirm.Code, "CasualPrepConfirm succeeded");
            AssertEqual(uid1, FindPush<NotifyDlcRelinkCasualPrepConfirmChange>(casConfirmPushes, nameof(NotifyDlcRelinkCasualPrepConfirmChange)).ConfirmedPlayerIds[0], "ConfirmedPlayerIds includes uid1");
            AssertEqual(true, casConfirmPushes.Any(p => p.Name == nameof(NotifyDlcRelinkCasualPrepLock)), "Solo confirm triggers CasualPrepLock");

            // Once locked, further confirm rejected.
            AssertEqual(DlcRelinkModule.CodeRelinkPrepareLocked,
                CallOn<DlcRelinkCasualPrepConfirmResponse>(harness1, nameof(DlcRelinkCasualPrepConfirmRequest),
                    new DlcRelinkCasualPrepConfirmRequest { Confirm = false }).Response.Code,
                "Unconfirm after lock rejected");

            // QuitAndCreateRoom gives clean room; switch to Rank mode with vote enabled!
            var (quitCreate, quitCreatePushes) = CallOn<DlcRelinkQuitAndCreateRoomResponse>(harness1, nameof(DlcRelinkQuitAndCreateRoomRequest),
                new DlcRelinkQuitAndCreateRoomRequest());
            AssertEqual(0, quitCreate.Code, "QuitAndCreateRoom succeeded");
            string rankRoomId = FindPush<DlcRoomDataNotify>(quitCreatePushes, nameof(DlcRoomDataNotify)).RoomData.Id;

            AssertEqual(0, CallOn<DlcRelinkSetMatchSubModeResponse>(harness1, nameof(DlcRelinkSetMatchSubModeRequest),
                new DlcRelinkSetMatchSubModeRequest { SubMode = DlcRelinkModule.RoomSubModeRank, PreferredLevelIds = [] }).Response.Code, "Switch to Rank submode");

            // Toggle NeedMatchTeammate off -> ExactMatch rejected -> toggle on -> ExactMatch succeeds!
            AssertEqual(0, CallOn<DlcRelinkSetNeedMatchTeammateResponse>(harness1, nameof(DlcRelinkSetNeedMatchTeammateRequest),
                new DlcRelinkSetNeedMatchTeammateRequest { Enable = false }).Response.Code, "NeedMatchTeammate=false");
            AssertEqual(DlcRelinkModule.CodeFinalRankingExactMatchNeedMatchTeammate,
                CallOn<DlcRelinkFinalRankingSetExactMatchResponse>(harness1, nameof(DlcRelinkFinalRankingSetExactMatchRequest),
                    new DlcRelinkFinalRankingSetExactMatchRequest { Enable = true }).Response.Code,
                "ExactMatch requires NeedMatchTeammate");
            AssertEqual(0, CallOn<DlcRelinkSetNeedMatchTeammateResponse>(harness1, nameof(DlcRelinkSetNeedMatchTeammateRequest),
                new DlcRelinkSetNeedMatchTeammateRequest { Enable = true }).Response.Code, "NeedMatchTeammate=true");
            AssertEqual(0, CallOn<DlcRelinkFinalRankingSetExactMatchResponse>(harness1, nameof(DlcRelinkFinalRankingSetExactMatchRequest),
                new DlcRelinkFinalRankingSetExactMatchRequest { Enable = true }).Response.Code, "ExactMatch enabled");

            // AnnounceRecruit with high AbilityLimit rejects low-score joiner, then AbilityLimit=0 lets player2 join.
            var announceRes = CallOn<DlcRoomAnnounceRecruitResponse>(harness1, nameof(DlcRoomAnnounceRecruitRequest),
                new DlcRoomAnnounceRecruitRequest { Title = "Rank run", ChannelList = [1, 2], AbilityLimit = 1000, SubMode = DlcRelinkModule.RoomSubModeRank }).Response;
            AssertEqual(0, announceRes.Code, "AnnounceRecruit succeeded");
            AssertEqual(2, announceRes.ChannelList.Count, "AnnounceRecruit echoed ChannelList");
            AssertEqual(0, CallOn<DlcRoomAnnounceRecruitActResponse>(harness1, nameof(DlcRoomAnnounceRecruitActRequest),
                new DlcRoomAnnounceRecruitActRequest()).Response.Code, "AnnounceRecruitAct succeeded");

            AssertEqual(DlcRelinkModule.CodeRelinkConditionError,
                CallOn<DlcEnterTargetRoomResponse>(harness2, nameof(DlcEnterTargetRoomRequest),
                    new DlcEnterTargetRoomRequest { RoomId = rankRoomId, WorldId = 902 }).Response.Code,
                "Join rejected when below room AbilityLimit");

            AssertEqual(0, CallOn<DlcSetAbilityLimitResponse>(harness1, nameof(DlcSetAbilityLimitRequest),
                new DlcSetAbilityLimitRequest { AbilityLimit = 0 }).Response.Code, "Reset AbilityLimit=0");

            // Second player joins room -> Like works -> self-like rejected!
            var enterTargetRes = CallOn<DlcEnterTargetRoomResponse>(harness2, nameof(DlcEnterTargetRoomRequest),
                new DlcEnterTargetRoomRequest { RoomId = rankRoomId, WorldId = 902 }).Response;
            AssertEqual(0, enterTargetRes.Code, "Player 2 joined rank room");
            AssertEqual(2, enterTargetRes.RoomData!.PlayerDataList.Count, "Room now has 2 players");
            _ = DrainAvailablePushes(harness1, 1); // DlcPlayerEnterNotify

            // Host transfer (P1 #10): rejects self-transfer, updates BOTH Leader and OriginalLeaderId!
            AssertEqual(DlcRelinkModule.CodeMatchCanNotTransferLeaderToYourSelf,
                CallOn<DlcChangeLeaderResponse>(harness1, nameof(DlcChangeLeaderRequest),
                    new DlcChangeLeaderRequest { PlayerId = uid1 }).Response.Code,
                "Self host transfer rejected");
            var (xferRes, xferPushes1) = CallOn<DlcChangeLeaderResponse>(harness1, nameof(DlcChangeLeaderRequest),
                new DlcChangeLeaderRequest { PlayerId = uid2 });
            AssertEqual(0, xferRes.Code, "Transfer leader to uid2");
            var xferSync = FindPush<DlcPlayerSyncInfoNotify>(xferPushes1, nameof(DlcPlayerSyncInfoNotify));
            AssertEqual(true, xferSync.PlayerInfoList.All(p => p.OriginalLeaderId == uid2), "OriginalLeaderId updated to uid2");
            AssertEqual(true, xferSync.PlayerInfoList.Single(p => p.Id == uid2).Leader, "uid2 marked Leader");
            _ = DrainAvailablePushes(harness2, 1);

            // Disconnect cleanup (P0 #3): uid2 (leader) disconnects -> uid1 becomes leader & OriginalLeaderId=uid1 without NRE!
            DlcRoomModule.OnSessionDisconnect(uid2);
            var dcPushes1 = DrainAvailablePushes(harness1, 2);
            var dcLeave = FindPush<DlcPlayerLeaveNotify>(dcPushes1, nameof(DlcPlayerLeaveNotify));
            AssertEqual(uid2, dcLeave.Players[0], "OnSessionDisconnect broadcast leave for uid2");
            var dcSync = FindPush<DlcPlayerSyncInfoNotify>(dcPushes1, nameof(DlcPlayerSyncInfoNotify));
            AssertEqual(uid1, dcSync.PlayerInfoList[0].OriginalLeaderId, "Leader disconnect transferred OriginalLeaderId to uid1");
            AssertEqual(true, DlcRoomModule.GetRoomForPlayer(uid2) is null, "Disconnected uid2 removed from room index");

            // Player 2 rejoins rankRoomId, then tests IsRejoin session rebind (P0 #3).
            AssertEqual(0, CallOn<DlcEnterTargetRoomResponse>(harness2, nameof(DlcEnterTargetRoomRequest),
                new DlcEnterTargetRoomRequest { RoomId = rankRoomId, WorldId = 902 }).Response.Code, "Player 2 rejoined rankRoomId");
            _ = DrainAvailablePushes(harness1, 1);
            using LoopbackSessionHarness harness2Rebound = new(CreateDrawCompatibilityCharacter(uid2), player2, inv2, "dlcrelink-2-rebound", startClientLoop: false);
            var rejoinRes = CallOn<DlcEnterTargetRoomResponse>(harness2Rebound, nameof(DlcEnterTargetRoomRequest),
                new DlcEnterTargetRoomRequest { RoomId = rankRoomId, WorldId = 902, IsRejoin = true }).Response;
            AssertEqual(0, rejoinRes.Code, "IsRejoin rebound live session");
            // Rebind back to harness2 for remaining assertions.
            AssertEqual(0, CallOn<DlcEnterTargetRoomResponse>(harness2, nameof(DlcEnterTargetRoomRequest),
                new DlcEnterTargetRoomRequest { RoomId = rankRoomId, WorldId = 902, IsRejoin = true }).Response.Code, "Rebind back to harness2");

            AssertEqual(DlcRelinkModule.CodeRelinkPlayerLikeSelf,
                CallOn<DlcRelinkLikeResponse>(harness1, nameof(DlcRelinkLikeRequest), new DlcRelinkLikeRequest { PlayerId = uid1 }).Response.Code,
                "Self-like rejected");
            var (likeOk, likePushes1) = CallOn<DlcRelinkLikeResponse>(harness1, nameof(DlcRelinkLikeRequest), new DlcRelinkLikeRequest { PlayerId = uid2 });
            AssertEqual(0, likeOk.Code, "Like teammate succeeded");
            AssertEqual(uid2, FindPush<DlcRelinkLikeNotify>(likePushes1, nameof(DlcRelinkLikeNotify)).TargetPlayerId, "LikeNotify sent");
            _ = DrainAvailablePushes(harness2, 1); // DlcRelinkLikeNotify on s2

            // Ready blocks build edit on non-leader s2; unready blocks match start (P1 #13)!
            AssertEqual(0, CallOn<DlcReadyResponse>(harness2, nameof(DlcReadyRequest), new DlcReadyRequest()).Response.Code, "Player 2 ready");
            _ = DrainAvailablePushes(harness1, 1);
            AssertEqual(DlcRelinkModule.CodeRelinkPlayerIsReady,
                CallOn<DlcRelinkSwitchBattleCharacterResponse>(harness2, nameof(DlcRelinkSwitchBattleCharacterRequest),
                    new DlcRelinkSwitchBattleCharacterRequest { Id = 1051005 }).Response.Code,
                "Ready player cannot switch battle character");
            AssertEqual(0, CallOn<DlcCancelReadyResponse>(harness2, nameof(DlcCancelReadyRequest), new DlcCancelReadyRequest()).Response.Code, "Player 2 cancel ready");
            _ = DrainAvailablePushes(harness1, 1);

            // Rank Vote + Prep flow (rank 2 has 2 nodes in NodeGroup 1002).
            s1.player.DlcRelink.FinalRankingId = 2;
            s2.player.DlcRelink.FinalRankingId = 2;
            DlcRelinkModule.FinalRankingVoteEnabledOverride = true;

            AssertEqual(DlcRelinkModule.CodeMatchRoomEnterWorldNotReady,
                CallOn<DlcMatchRoomResponse>(harness1, nameof(DlcMatchRoomRequest),
                    new DlcMatchRoomRequest { WorldInfoId = 902, LevelId = 0, NeedMatchCountCheck = true }).Response.Code,
                "MatchRoom rejected when teammate is not ready");
            AssertEqual(0, CallOn<DlcReadyResponse>(harness2, nameof(DlcReadyRequest), new DlcReadyRequest()).Response.Code, "Player 2 ready for rank match");
            _ = DrainAvailablePushes(harness1, 1);

            var (rankMatchRes, rankMatchPushes1) = CallOn<DlcMatchRoomResponse>(harness1, nameof(DlcMatchRoomRequest),
                new DlcMatchRoomRequest { WorldInfoId = 902, LevelId = 0, NeedMatchCountCheck = true });
            AssertEqual(0, rankMatchRes.Code, "Rank match started");
            var voteStart = FindPush<NotifyDlcRelinkFinalRankingStart>(rankMatchPushes1, nameof(NotifyDlcRelinkFinalRankingStart));
            AssertEqual(2, voteStart.ChallengeRankId, "Vote ChallengeRankId = 2");
            AssertEqual(2, voteStart.Nodes.Count, "Rank 2 has 2 nodes");
            _ = DrainAvailablePushes(harness2, 3); // Match state + Voting state + FinalRankingStart

            // Player 1 votes reversed order, Player 2 skips -> enters FinalRanking Prep with reversed order!
            AssertEqual(0, CallOn<DlcRelinkFinalRankingVoteOrderResponse>(harness1, nameof(DlcRelinkFinalRankingVoteOrderRequest),
                new DlcRelinkFinalRankingVoteOrderRequest
                {
                    Votes =
                    [
                        new DlcRelinkFinalRankingVoteItem { NodeId = voteStart.Nodes[1].NodeId, OrderIndex = 0 },
                        new DlcRelinkFinalRankingVoteItem { NodeId = voteStart.Nodes[0].NodeId, OrderIndex = 1 }
                    ]
                }).Response.Code, "Player 1 submitted vote");

            var (skipRes, skipPushes2) = CallOn<DlcRelinkFinalRankingSkipVoteResponse>(harness2, nameof(DlcRelinkFinalRankingSkipVoteRequest),
                new DlcRelinkFinalRankingSkipVoteRequest());
            AssertEqual(0, skipRes.Code, "Player 2 skipped vote -> enters prep");
            var rankEnterPrep = FindPush<NotifyDlcRelinkFinalRankingEnterPrep>(skipPushes2, nameof(NotifyDlcRelinkFinalRankingEnterPrep));
            AssertEqual(voteStart.Nodes[1].NodeId, rankEnterPrep.Nodes[0].NodeId, "Vote reordered first node");
            _ = DrainAvailablePushes(harness1, 2); // Prepare state + EnterPrep

            // Both players confirm Rank prep -> PrepLock fires!
            AssertEqual(0, CallOn<DlcRelinkFinalRankingPrepConfirmResponse>(harness1, nameof(DlcRelinkFinalRankingPrepConfirmRequest),
                new DlcRelinkFinalRankingPrepConfirmRequest { Confirm = true }).Response.Code, "Player 1 confirmed Rank prep");
            _ = DrainAvailablePushes(harness2, 1);
            var (p2RankConf, p2RankConfPushes) = CallOn<DlcRelinkFinalRankingPrepConfirmResponse>(harness2, nameof(DlcRelinkFinalRankingPrepConfirmRequest),
                new DlcRelinkFinalRankingPrepConfirmRequest { Confirm = true });
            AssertEqual(0, p2RankConf.Code, "Player 2 confirmed Rank prep");
            AssertEqual(true, p2RankConfPushes.Any(p => p.Name == nameof(NotifyDlcRelinkFinalRankingPrepLock)), "Rank PrepLock fired");
            _ = DrainAvailablePushes(harness1, 2);

            // ---- 9. FinalRanking Leaderboard & Demotion Protection ----
            s1.player.DlcRelink.FinalRankingId = 2;
            s1.player.DlcRelink.FinalRankingScore = 300;
            s1.player.DlcRelink.FinalRankingProtectNum = 1;
            var loseProtected = DlcRelinkModule.RecordFinalRankingResult(s1, challengeRankId: 2, isWin: false, finishTimeSeconds: 0, teamScore: 0);
            _ = DrainAvailablePushes(harness1, 1);
            AssertEqual(true, loseProtected.IsProtectTriggered, "Demotion protection triggered on loss at rank 2 floor");
            AssertEqual(2, loseProtected.AfterRankId, "Remained at rank 2 under protection");

            var win1 = DlcRelinkModule.RecordFinalRankingResult(s1, challengeRankId: 3, isWin: true, finishTimeSeconds: 180, teamScore: 5200);
            _ = DrainAvailablePushes(harness1, 1);
            AssertEqual(true, win1.AfterScore > win1.BeforeScore, "Win increased FinalRankingScore");

            var win2 = DlcRelinkModule.RecordFinalRankingResult(s2, challengeRankId: 3, isWin: true, finishTimeSeconds: 150, teamScore: 6100);
            _ = DrainAvailablePushes(harness2, 1);
            AssertEqual(true, win2.AfterScore > win2.BeforeScore, "Player 2 win increased score");

            var rankQuery = CallOn<DlcRelinkFinalRankingQueryRankResponse>(harness1, nameof(DlcRelinkFinalRankingQueryRankRequest),
                new DlcRelinkFinalRankingQueryRankRequest()).Response;
            AssertEqual(0, rankQuery.Code, "QueryFinalRankingRank succeeded");
            AssertEqual(2, rankQuery.TotalCount, "Leaderboard has 2 distinct teams");
            AssertEqual(6100L, rankQuery.RankTeamInfos[0].Score, "Rank 1 has higher score 6100");
            AssertEqual(5200L, rankQuery.RankTeamInfos[1].Score, "Rank 2 has score 5200");
            AssertEqual(2, rankQuery.SelfRank, "Player 1 SelfRank = 2");
            AssertEqual(5200L, rankQuery.SelfTopRankTeamInfos!.Score, "SelfTopRankTeamInfos matches Player 1");

            // ---- 10. Save + fresh MongoDB BSON Reload Persistence ----
            var reloaded = Player.collection.Find(Builders<Player>.Filter.Eq(p => p.PlayerData.Id, uid1)).FirstOrDefault();
            AssertEqual(true, reloaded is not null, "Reloaded player1 from MongoDB");
            var rState = reloaded!.DlcRelink;
            AssertEqual(2, rState.ActivityId, "Persisted ActivityId");
            AssertEqual(true, rState.FinishedTutorial, "Persisted FinishedTutorial");
            AssertEqual(100, rState.Characters[1051005].Level, "Persisted 1051005 Lv.100");
            AssertEqual(105, rState.Characters[1051005].TalentTrees[1].UsedTalentPoints, "Persisted 1051005 talent points");
            AssertEqual(true, rState.Equips.Any(e => e.Uid == gold1 && e.AttributeSlots.Count == 1), "Persisted gold1 with 1 deputy slot");
            AssertEqual(true, rState.EquipPresets.ContainsKey(1) && rState.EquipPresets[1].Name == "MainBuild", "Persisted preset 1 at top key");
            AssertEqual(true, rState.Levels[9002].FirstPass && rState.Levels[9002].GoodFinishTime == 95, "Persisted 9002 level record");
            AssertEqual(true, rState.FinalRankingTopTeams.Count >= 1 && rState.FinalRankingTopTeams[0].Score == 5200, "Persisted FinalRankingTopTeams");
            AssertEqual(true, rState.RelinkItems[34000000] > 0, "Persisted RelinkItems");

            Console.WriteLine("DlcRelink 7.0 compatibility check passed.");
        }
        finally
        {
            DlcRelinkModule.Clock = savedClock;
            DlcRelinkModule.FinalRankingVoteEnabledOverride = savedVoteOverride;
            DlcRoomModule.ResetAllRoomsForTests();
        }
    }
}
