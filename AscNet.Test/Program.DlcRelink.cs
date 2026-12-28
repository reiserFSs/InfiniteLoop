using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.GameServer;
using AscNet.GameServer.Handlers;
using AscNet.GameServer.P2P;
using MessagePack;
using MongoDB.Driver;
using Newtonsoft.Json.Linq;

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
        const long sentinelRealUid = 97_999;
        const string sentinelRealEntryId = "2:97999";
        static void DeleteTestFinalRankingEntries()
        {
            long[] testUids =
            [
                uid1,
                uid2,
                0x4000_1111u,
                0x4000_2222u,
                0x4000_3333u,
                0x4000_4444u
            ];
            string[] testMemberKeys =
            [
                uid1.ToString(),
                uid2.ToString(),
                $"{uid1}_{0x4000_2222u}",
                $"{0x4000_1111u}_{0x4000_2222u}",
                "aaa-team",
                "zzz-team"
            ];
            var filter = Builders<DlcRelinkFinalRankingEntry>.Filter.Or(
                Builders<DlcRelinkFinalRankingEntry>.Filter.AnyIn(e => e.PlayerIds, testUids),
                Builders<DlcRelinkFinalRankingEntry>.Filter.In(e => e.MemberKey, testMemberKeys));
            DlcRelinkFinalRankingEntry.Collection.DeleteMany(filter);
        }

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

            // Clean ONLY prior test documents in this DB (never wipe real players' FinalRanking entries!).
            DeleteTestFinalRankingEntries();
            DlcRelinkFinalRankingEntry.Collection.DeleteMany(Builders<DlcRelinkFinalRankingEntry>.Filter.Eq(e => e.Id, sentinelRealEntryId));
            // Insert a sentinel non-test entry to assert this test suite NEVER deletes unrelated real players' rows.
            DlcRelinkFinalRankingEntry.Collection.InsertOne(new DlcRelinkFinalRankingEntry
            {
                Id = sentinelRealEntryId,
                ActivityId = 2,
                MemberKey = sentinelRealUid.ToString(),
                PlayerIds = [sentinelRealUid],
                Score = 100,
                ChallengeRankId = 1,
                FinishTime = 600,
                RecordTime = pinnedNow.ToUnixTimeSeconds(),
                PlayerInfos =
                [
                    new DlcRelinkRankPlayerRecord
                    {
                        PlayerId = sentinelRealUid,
                        Name = "SentinelRealPlayer",
                        CharacterId = 1021005,
                        StyleType = 1,
                        TeamId = 1
                    }
                ]
            });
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

            // AnnounceRecruit rejects invalid channel (System=1), then with World + high AbilityLimit rejects low-score joiner.
            AssertEqual(DlcRelinkModule.CodeRelinkMatchParamError,
                CallOn<DlcRoomAnnounceRecruitResponse>(harness1, nameof(DlcRoomAnnounceRecruitRequest),
                    new DlcRoomAnnounceRecruitRequest { Title = "Bad channel", ChannelList = [(int)ChatChannelType.System], AbilityLimit = 0, SubMode = DlcRelinkModule.RoomSubModeRank }).Response.Code,
                "AnnounceRecruit rejects non-World/Guild channels");
            var announceRes = CallOn<DlcRoomAnnounceRecruitResponse>(harness1, nameof(DlcRoomAnnounceRecruitRequest),
                new DlcRoomAnnounceRecruitRequest { Title = "Rank run", ChannelList = [(int)ChatChannelType.World], AbilityLimit = 1000, SubMode = DlcRelinkModule.RoomSubModeRank }).Response;
            AssertEqual(0, announceRes.Code, "AnnounceRecruit succeeded");
            AssertEqual(1, announceRes.ChannelList.Count, "AnnounceRecruit echoed ChannelList");
            var (announceActRes, announceActPushes) = CallOn<DlcRoomAnnounceRecruitActResponse>(harness1, nameof(DlcRoomAnnounceRecruitActRequest),
                new DlcRoomAnnounceRecruitActRequest());
            AssertEqual(0, announceActRes.Code, "AnnounceRecruitAct succeeded");
            var rankRecruitPush = FindPush<NotifyChatMessage>(announceActPushes, nameof(NotifyChatMessage));
            AssertEqual(ChatChannelType.World, rankRecruitPush.ChannelType, "Rank recruit pushed to World channel");
            AssertEqual(ChatMsgType.DlcRoomRecruit, rankRecruitPush.MsgType, "Rank recruit uses ChatMsgType.DlcRoomRecruit");
            AssertEqual("Rank run", rankRecruitPush.Content, "Rank recruit Content matches Title");
            AssertEqual(true, rankRecruitPush.DlcRoomRecruitInfo is not null, "Rank recruit carries DlcRoomRecruitInfo");
            AssertEqual(rankRoomId, rankRecruitPush.DlcRoomRecruitInfo!.RoomId, "Rank recruit RoomId");
            AssertEqual(902, rankRecruitPush.DlcRoomRecruitInfo.World, "Rank recruit World");
            AssertEqual(0, rankRecruitPush.DlcRoomRecruitInfo.Level, "Rank recruit Level = 0");
            AssertEqual(DlcRelinkModule.RoomSubModeRank, rankRecruitPush.DlcRoomRecruitInfo.SubMode, "Rank recruit SubMode = Rank");
            AssertEqual(1000, rankRecruitPush.DlcRoomRecruitInfo.AbilityLimit, "Rank recruit AbilityLimit = 1000");
            AssertEqual(1, rankRecruitPush.DlcRoomRecruitInfo.CurNum, "Rank recruit CurNum = 1");
            AssertEqual(DlcRoomModule.RelinkMaxRoomPlayers, rankRecruitPush.DlcRoomRecruitInfo.MaxNum, "Rank recruit MaxNum = 3");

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
            var rankMatchPushes2 = DrainAvailablePushes(harness2, 4); // Match state + DlcMatchNotify + Voting state + FinalRankingStart
            AssertEqual(nameof(DlcMatchNotify), rankMatchPushes2[1].Name, "Host/local StartPrepAfterMatchLocked emits DlcMatchNotify before Voting state");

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
            int baselineRankCount = (int)DlcRelinkFinalRankingEntry.Collection.CountDocuments(
                Builders<DlcRelinkFinalRankingEntry>.Filter.Eq(e => e.ActivityId, 2));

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
            AssertEqual(baselineRankCount + 2, rankQuery.TotalCount, "Leaderboard added 2 distinct test teams without wiping baseline entries");
            int idxWin2 = rankQuery.RankTeamInfos.FindIndex(t => t.MemberKey == uid2.ToString());
            int idxWin1 = rankQuery.RankTeamInfos.FindIndex(t => t.MemberKey == uid1.ToString());
            AssertEqual(true, idxWin2 >= 0 && idxWin1 > idxWin2, "Higher score 6100 (uid2) ranks ahead of 5200 (uid1)");
            AssertEqual(6100L, rankQuery.RankTeamInfos[idxWin2].Score, "uid2 entry has score 6100");
            AssertEqual(5200L, rankQuery.RankTeamInfos[idxWin1].Score, "uid1 entry has score 5200");
            AssertEqual(idxWin1 + 1, rankQuery.SelfRank, "Player 1 SelfRank matches 1-based position");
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

            // ---- 11. Phase 1 P2P FinalRanking Leaderboards + Host-Authoritative Rooms & Matchmaking ----
            ValidateDlcRelink70P2PPhase1(harness1, harness2, pinnedNow, DeleteTestFinalRankingEntries);

            // Sentinel real-player row must still be untouched after the entire test suite ran.
            AssertEqual(true,
                DlcRelinkFinalRankingEntry.Collection.Find(Builders<DlcRelinkFinalRankingEntry>.Filter.Eq(e => e.Id, sentinelRealEntryId)).Any(),
                "Test suite never wiped unrelated real players' FinalRanking entries");

            Console.WriteLine("DlcRelink 7.0 compatibility check passed.");
        }
        finally
        {
            DeleteTestFinalRankingEntries();
            DlcRelinkFinalRankingEntry.Collection.DeleteMany(Builders<DlcRelinkFinalRankingEntry>.Filter.Eq(e => e.Id, sentinelRealEntryId));
            Player.collection.DeleteMany(Builders<Player>.Filter.In(p => p.PlayerData.Id, [uid1, uid2]));
            Inventory.collection.DeleteMany(Builders<Inventory>.Filter.In(i => i.Uid, [uid1, uid2]));
            DlcRelinkModule.Clock = savedClock;
            DlcRelinkModule.FinalRankingVoteEnabledOverride = savedVoteOverride;
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
        }
    }

    private static void ValidateDlcRelink70P2PPhase1(
        LoopbackSessionHarness harness1,
        LoopbackSessionHarness harness2,
        DateTimeOffset pinnedNow,
        Action deleteTestFinalRankingEntries)
    {
        Session s1 = harness1.Session;
        Session s2 = harness2.Session;
        int nextPacketId = 98_500;

        (T Response, List<(string Name, byte[] Content)> Pushes) CallOn<T>(LoopbackSessionHarness h, string requestName, object request)
        {
            int id = nextPacketId++;
            InvokeRegisteredRequestHandler(requestName, h.Session, id, request);
            List<(string Name, byte[] Content)> pushes = [];
            for (int i = 0; i < 64; i++)
            {
                Packet packet = h.ReadPacket($"DlcRelinkP2P {requestName} pkt {i}");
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
                Packet packet = h.ReadPacket($"DlcRelinkP2P drain push {i}");
                AssertEqual(Packet.ContentType.Push, packet.Type, "drained packet is push");
                Packet.Push push = MessagePackSerializer.Deserialize<Packet.Push>(packet.Content);
                pushes.Add((push.Name, push.Content));
            }
            return pushes;
        }

        T FindPush<T>(List<(string Name, byte[] Content)> pushes, string name) =>
            MessagePackSerializer.Deserialize<T>(pushes.Last(p => p.Name == name).Content);

        List<JObject> DrainOutboundCommands()
        {
            List<JObject> list = [];
            while (P2PBridge.TryDequeueOutboundCommandForTests(out string line))
                list.Add(JObject.Parse(line));
            return list;
        }

        string? origP2PEnv = Environment.GetEnvironmentVariable("ASCNET_P2P_ENABLED");
        const string hostNodeId = "1111111111111111111111111111111111111111111111111111111111111111";
        const uint hostSyntheticUid = 0x4000_1111u;
        const string guest1NodeId = "2222222222222222222222222222222222222222222222222222222222222222";
        const uint guest1Uid = 0x4000_2222u;
        const string guest2NodeId = "3333333333333333333333333333333333333333333333333333333333333333";
        const uint guest2Uid = 0x4000_3333u;
        const string guest3NodeId = "4444444444444444444444444444444444444444444444444444444444444444";
        const uint guest3Uid = 0x4000_4444u;

        try
        {
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
            P2PBridge.ResetForTests();
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.SetConnectedForTests(true);
            P2PBridge.SetLocalIdentityForTests(hostNodeId, hostSyntheticUid);
            deleteTestFinalRankingEntries();

            // ---- 11A. FinalRanking P2P Leaderboard publish, taint filtering & deterministic merge ----
            // 1. Clean 2-player team clear publishes signed score entry with relink_final_ranking payload.
            DrainOutboundCommands();
            var teamMembers = new List<DlcRelinkRankPlayerRecord>
            {
                new() { PlayerId = s1.player.PlayerData.Id, Name = "RelinkTester1", CharacterId = 1051005, StyleType = 1, TeamId = 1 },
                new() { PlayerId = guest1Uid, Name = "RemoteGuest1", CharacterId = 1021005, StyleType = 2, TeamId = 2 }
            };
            DlcRelinkModule.RecordFinalRankingResult(s1, challengeRankId: 3, isWin: true, finishTimeSeconds: 140, teamScore: 7000, teamMembers: teamMembers, publishToP2P: true);
            _ = DrainAvailablePushes(harness1, 1);
            var pubCmds = DrainOutboundCommands();
            var pubScoreCmd = pubCmds.Single(c => c.Value<string>("op") == "publish_score");
            AssertEqual(P2PBridge.RelinkFinalRankingBoard, pubScoreCmd["entry"]!.Value<string>("board"), "FinalRanking board key");
            AssertEqual(2, pubScoreCmd["entry"]!.Value<int>("bracket"), "FinalRanking bracket = activityId 2");
            AssertEqual(3, pubScoreCmd["entry"]!.Value<int>("sub_key"), "FinalRanking sub_key = challengeRankId 3");
            AssertEqual(7000L, pubScoreCmd["entry"]!.Value<long>("score"), "FinalRanking score = 7000");
            AssertEqual(140, pubScoreCmd["entry"]!["relink_final_ranking"]!.Value<int>("finish_time"), "FinalRanking finish_time = 140");
            AssertEqual(2, ((JArray)pubScoreCmd["entry"]!["relink_final_ranking"]!["players"]!).Count, "FinalRanking published 2 players");

            // 2. Tainted run (isTainted=true) AND over-cap Relink build suppress P2P publish AND never leak on reconnect republish.
            deleteTestFinalRankingEntries();
            DlcRelinkModule.RecordFinalRankingResult(s1, challengeRankId: 3, isWin: true, finishTimeSeconds: 90, teamScore: 8000, teamMembers: null, publishToP2P: true, isTainted: true);
            _ = DrainAvailablePushes(harness1, 1);
            AssertEqual(0, DrainOutboundCommands().Count(c => c.Value<string>("op") == "publish_score"), "Explicit isTainted suppresses P2P publish");
            DlcRelinkModule.PublishCurrentFinalRankingScoresIfEligible(s1);
            AssertEqual(0, DrainOutboundCommands().Count(c => c.Value<string>("op") == "publish_score"), "Reconnect republish never leaks isTainted run");

            int origLv = s1.player.DlcRelink.Characters[1051005].Level;
            s1.player.DlcRelink.Characters[1051005].Level = 999;
            DlcRelinkModule.RecordFinalRankingResult(s1, challengeRankId: 3, isWin: true, finishTimeSeconds: 80, teamScore: 8500, teamMembers: null, publishToP2P: true);
            _ = DrainAvailablePushes(harness1, 1);
            AssertEqual(0, DrainOutboundCommands().Count(c => c.Value<string>("op") == "publish_score"), "Over-cap Relink level suppresses P2P publish");
            s1.player.DlcRelink.Characters[1051005].Level = origLv;

            // 3. Invalid remote FinalRanking score_update rejected (invalid rankId / finish_time=0 / >3 players).
            P2PBridge.HandleEventLine($$"""
                {"event":"score_update","from_peer":"{{guest1NodeId}}","from_uid":{{guest1Uid}},"entry":{
                    "board":"relink_final_ranking","bracket":2,"sub_key":999,"score":9000,"character_ids":[1021005],"timestamp":1766400100,
                    "relink_final_ranking":{"challenge_rank_id":999,"finish_time":100,"member_key":"bad-rank","players":[{"player_id":{{guest1Uid}},"peer_id":"{{guest1NodeId}}","name":"Bad","character_id":1021005,"style_type":1,"team_id":1}]}
                } }
                """);
            P2PBridge.HandleEventLine($$"""
                {"event":"score_update","from_peer":"{{guest1NodeId}}","from_uid":{{guest1Uid}},"entry":{
                    "board":"relink_final_ranking","bracket":2,"sub_key":3,"score":9000,"character_ids":[1021005],"timestamp":1766400101,
                    "relink_final_ranking":{"challenge_rank_id":3,"finish_time":0,"member_key":"bad-time","players":[{"player_id":{{guest1Uid}},"peer_id":"{{guest1NodeId}}","name":"Bad","character_id":1021005,"style_type":1,"team_id":1}]}
                } }
                """);
            AssertEqual(0, P2PBridge.GetRelinkFinalRankingScores(2).Count, "Invalid remote FinalRanking records rejected");

            // 4. Valid remote records merged with deterministic tie-break + co-op dedup + cross-rank team dedup + live name/UID remap.
            deleteTestFinalRankingEntries();
            int baselineP2PRankCount = (int)DlcRelinkFinalRankingEntry.Collection.CountDocuments(
                Builders<DlcRelinkFinalRankingEntry>.Filter.Eq(e => e.ActivityId, 2));
            DlcRelinkModule.RecordFinalRankingResult(s1, challengeRankId: 3, isWin: true, finishTimeSeconds: 120, teamScore: 9000, teamMembers: teamMembers, publishToP2P: false);
            _ = DrainAvailablePushes(harness1, 1);
            // Same co-op team reported by teammate guest1 at BOTH rank 2 (lower) and rank 3 (same) must DEDUP to a SINGLE row!
            // Plus 2 distinct remote teams with score 9000 & finish 100s ("aaa-team" < "zzz-team").
            P2PBridge.HandleEventLine($$"""
                {"event":"leaderboard_snapshot","entries":[
                    {"from_peer":"{{guest1NodeId}}","from_uid":{{guest1Uid}},"entry":{
                        "board":"relink_final_ranking","bracket":2,"sub_key":2,"score":8800,"character_ids":[1051005,1021005],"timestamp":1766400100,
                        "relink_final_ranking":{"challenge_rank_id":2,"finish_time":110,"member_key":"{{hostSyntheticUid}}_{{guest1Uid}}","players":[
                            {"player_id":{{hostSyntheticUid}},"peer_id":"{{hostNodeId}}","name":"OldHostName","character_id":1051005,"style_type":1,"team_id":1},
                            {"player_id":{{guest1Uid}},"peer_id":"{{guest1NodeId}}","name":"RemoteGuest1","character_id":1021005,"style_type":2,"team_id":2}
                        ]}
                    } },
                    {"from_peer":"{{guest1NodeId}}","from_uid":{{guest1Uid}},"entry":{
                        "board":"relink_final_ranking","bracket":2,"sub_key":3,"score":9000,"character_ids":[1051005,1021005],"timestamp":1766400190,
                        "relink_final_ranking":{"challenge_rank_id":3,"finish_time":120,"member_key":"{{hostSyntheticUid}}_{{guest1Uid}}","players":[
                            {"player_id":{{hostSyntheticUid}},"peer_id":"{{hostNodeId}}","name":"OldHostName","character_id":1051005,"style_type":1,"team_id":1},
                            {"player_id":{{guest1Uid}},"peer_id":"{{guest1NodeId}}","name":"RemoteGuest1","character_id":1021005,"style_type":2,"team_id":2}
                        ]}
                    } },
                    {"from_peer":"{{guest2NodeId}}","from_uid":{{guest2Uid}},"entry":{
                        "board":"relink_final_ranking","bracket":2,"sub_key":3,"score":9000,"character_ids":[1031004],"timestamp":1766400250,
                        "relink_final_ranking":{"challenge_rank_id":3,"finish_time":100,"member_key":"aaa-team","players":[{"player_id":{{guest2Uid}},"peer_id":"{{guest2NodeId}}","name":"Alpha","character_id":1031004,"style_type":1,"team_id":1}]}
                    } },
                    {"from_peer":"{{guest3NodeId}}","from_uid":{{guest3Uid}},"entry":{
                        "board":"relink_final_ranking","bracket":2,"sub_key":3,"score":9000,"character_ids":[1021005],"timestamp":1766400200,
                        "relink_final_ranking":{"challenge_rank_id":3,"finish_time":100,"member_key":"zzz-team","players":[{"player_id":{{guest3Uid}},"peer_id":"{{guest3NodeId}}","name":"Zeta","character_id":1021005,"style_type":1,"team_id":1}]}
                    } }
                ]}
                """);
            var mergedRank = CallOn<DlcRelinkFinalRankingQueryRankResponse>(harness1, nameof(DlcRelinkFinalRankingQueryRankRequest),
                new DlcRelinkFinalRankingQueryRankRequest()).Response;
            AssertEqual(baselineP2PRankCount + 3, mergedRank.TotalCount, "Co-op team deduped across local DB, P2P, and ChallengeRankId (3 unique test teams)");
            int idxAaa = mergedRank.RankTeamInfos.FindIndex(t => t.MemberKey == "aaa-team");
            int idxZzz = mergedRank.RankTeamInfos.FindIndex(t => t.MemberKey == "zzz-team");
            int idxCoop = mergedRank.RankTeamInfos.FindIndex(t => t.PlayerInfos.Any(p => p.PlayerId == s1.player.PlayerData.Id));
            AssertEqual(true, idxAaa >= 0 && idxZzz > idxAaa && idxCoop > idxZzz, "Tie-break order: aaa-team < zzz-team < co-op 120s");
            AssertEqual(idxCoop + 1, mergedRank.SelfRank, "SelfRank matches co-op team position after remote merge & dedup");
            AssertEqual("RelinkTester1", mergedRank.SelfTopRankTeamInfos!.PlayerInfos.Single(p => p.PlayerId == s1.player.PlayerData.Id).Name,
                "Leaderboard remaps local synthetic UID to local DB UID and preserves live player Name");
            deleteTestFinalRankingEntries();

            // ---- 11B. Host-Authoritative P2P Relink Rooms, Validation, Recruit Gossip & Launch Hook ----
            DrainOutboundCommands();
            var (hostCreate, hostCreatePushes) = CallOn<DlcRelinkCreateRoomAndSetMatchSubModeResponse>(harness1,
                nameof(DlcRelinkCreateRoomAndSetMatchSubModeRequest),
                new DlcRelinkCreateRoomAndSetMatchSubModeRequest { SubMode = DlcRelinkModule.RoomSubModeCasual, PreferredLevelIds = [9002] });
            AssertEqual(0, hostCreate.Code, "Host created P2P Relink room");
            var hostRoomDto = FindPush<DlcRoomDataNotify>(hostCreatePushes, nameof(DlcRoomDataNotify)).RoomData;
            AssertEqual(hostNodeId, hostRoomDto.NodeId, "P2P room stamps Host NodeId");

            // Verify P2P room target encoding/resolution for remote client.
            string encodedRoom = DlcRoomModule.EncodeP2PRoomId(guest1NodeId, "relink-77");
            AssertEqual(true, DlcRoomModule.TryResolveRemoteHostTarget(encodedRoom, null, out string parsedHost, out string parsedRoom)
                && parsedHost == guest1NodeId && parsedRoom == "relink-77", "EncodeP2PRoomId resolves host & room");
            AssertEqual(true, DlcRoomModule.TryResolveRemoteHostTarget("relink-88", guest1NodeId, out parsedHost, out parsedRoom)
                && parsedHost == guest1NodeId && parsedRoom == "relink-88", "NodeId + RoomId resolves remote host");

            // AnnounceRecruit + Act publishes ONLY P2P World Recruit channel (ch 8) chat — NOT relink_recruit matchmaking gossip
            // while the room is idle in RoomStateNormal (so Find Teammates matchmakers won't auto-join idle rooms)!
            AssertEqual(0, CallOn<DlcRoomAnnounceRecruitResponse>(harness1, nameof(DlcRoomAnnounceRecruitRequest),
                new DlcRoomAnnounceRecruitRequest { Title = "P2P Casual", ChannelList = [(int)ChatChannelType.World], AbilityLimit = 500, SubMode = DlcRelinkModule.RoomSubModeCasual, PreferredLevelId = 9002 }).Response.Code, "AnnounceRecruit ok");
            DrainOutboundCommands();
            var (p2pActRes, p2pActPushes) = CallOn<DlcRoomAnnounceRecruitActResponse>(harness1, nameof(DlcRoomAnnounceRecruitActRequest),
                new DlcRoomAnnounceRecruitActRequest());
            AssertEqual(0, p2pActRes.Code, "AnnounceRecruitAct ok");
            var p2pLocalChat = FindPush<NotifyChatMessage>(p2pActPushes, nameof(NotifyChatMessage));
            AssertEqual(ChatMsgType.DlcRoomRecruit, p2pLocalChat.MsgType, "P2P AnnounceRecruitAct pushes local DlcRoomRecruit");
            AssertEqual(hostNodeId, p2pLocalChat.DlcRoomRecruitInfo!.NodeId, "P2P DlcRoomRecruitInfo carries Host NodeId");
            AssertEqual(9002, p2pLocalChat.DlcRoomRecruitInfo.Level, "P2P Casual DlcRoomRecruitInfo carries Level = 9002");
            AssertEqual(500, FindPush<DlcRoomInfoChangeNotify>(p2pActPushes, nameof(DlcRoomInfoChangeNotify)).AbilityLimit, "AnnounceRecruitAct broadcasts updated AbilityLimit");
            var recruitCmds = DrainOutboundCommands();
            AssertEqual(0, recruitCmds.Count(c => c.Value<string>("op") == "publish_relink_recruit"), "Idle RoomStateNormal chat recruit MUST NOT publish to matchmaking relink_recruit pool");
            AssertEqual(false, DlcRoomModule.GetRoomForPlayer(s1.player.PlayerData.Id)!.IsRecruitPublished, "Idle chat-recruiting room keeps IsRecruitPublished=false");
            var pubChats = recruitCmds.Where(c => c.Value<string>("op") == "publish_chat").ToList();
            AssertEqual(2, pubChats.Count, "Relink recruit publishes to P2P World CH1 and Recruit CH8");
            var pubChatChannels = pubChats.Select(c => c.Value<int>("channel")).OrderBy(ch => ch).ToList();
            AssertEqual(ChatModule.DefaultWorldChannelId, pubChatChannels[0], "Relink recruit publishes to P2P World default channel 1");
            AssertEqual(ChatModule.RecruitWorldChannelId, pubChatChannels[1], "Relink recruit publishes to P2P World Recruit channel 8");
            var pubChat = pubChats.Single(c => c.Value<int>("channel") == ChatModule.RecruitWorldChannelId);
            AssertEqual((int)ChatMsgType.DlcRoomRecruit, pubChat["msg"]!.Value<int>("msg_type"), "P2P publish_chat msg_type = DlcRoomRecruit (9)");
            var pubChatInfo = pubChat["msg"]!["dlc_room_recruit_info"] as JObject;
            AssertEqual(true, pubChatInfo is not null, "P2P publish_chat includes dlc_room_recruit_info");
            AssertEqual(hostNodeId, pubChatInfo!.Value<string>("node_id"), "P2P publish_chat recruit node_id");
            AssertEqual(hostRoomDto.Id, pubChatInfo.Value<string>("room_id"), "P2P publish_chat recruit room_id");
            AssertEqual("P2P Casual", pubChatInfo.Value<string>("title"), "P2P publish_chat recruit title");
            AssertEqual(902, pubChatInfo.Value<int>("world"), "P2P publish_chat recruit world");
            AssertEqual(9002, pubChatInfo.Value<int>("level"), "P2P publish_chat recruit level");
            AssertEqual(500, pubChatInfo.Value<int>("ability_limit"), "P2P publish_chat recruit ability_limit");
            AssertEqual(DlcRelinkModule.RoomSubModeCasual, pubChatInfo.Value<int>("sub_mode"), "P2P publish_chat recruit sub_mode");

            // Authoritative AbilityLimit check on Host: remote Guest below 500 is rejected!
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_join","from_peer":"{{guest1NodeId}}","from_uid":{{guest1Uid}},"room_id":"{{hostRoomDto.Id}}",
                 "profile":{"name":"LowPower","level":80},"payload_json":"{\"ability_score\":100,\"final_ranking_id\":1}"}
                """);
            var rejectAck = DrainOutboundCommands().Single(c => c.Value<string>("op") == "send_relink_room_join_ack");
            AssertEqual(false, rejectAck.Value<bool>("accepted"), "Host rejected under-ability remote guest");
            AssertEqual(DlcRelinkModule.CodeRelinkConditionError, rejectAck.Value<int>("code"), "Host rejected with CodeRelinkConditionError");

            // Remote Guest 1 & Guest 2 join with >= 500 ability -> accepted; Guest 3 rejected (capacity <= 3)!
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_join","from_peer":"{{guest1NodeId}}","from_uid":{{guest1Uid}},"room_id":"{{hostRoomDto.Id}}",
                 "profile":{"name":"GuestOne","level":80},"payload_json":"{\"ability_score\":800,\"final_ranking_id\":2,\"player_data\":{\"Name\":\"GuestOne\",\"Level\":80,\"WorldNpcData\":{\"Id\":1051,\"Character\":{\"Id\":1021005,\"StyleType\":1} } } }"}
                """);
            var g1EnterPush = FindPush<DlcPlayerEnterNotify>(DrainAvailablePushes(harness1, 1), nameof(DlcPlayerEnterNotify));
            AssertEqual((long)guest1Uid, g1EnterPush.PlayerData.Id, "Host received DlcPlayerEnterNotify for Guest 1");
            var g1Cmds = DrainOutboundCommands();
            AssertEqual(true, g1Cmds.Any(c => c.Value<string>("op") == "send_relink_room_join_ack" && c.Value<bool>("accepted")), "Host sent join ack to Guest 1");
            AssertEqual(true, g1Cmds.Any(c => c.Value<string>("op") == "watch_relink_room"), "Host started watching Guest 1");

            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_join","from_peer":"{{guest2NodeId}}","from_uid":{{guest2Uid}},"room_id":"{{hostRoomDto.Id}}",
                 "profile":{"name":"GuestTwo","level":80},"payload_json":"{\"ability_score\":900,\"final_ranking_id\":2}"}
                """);
            _ = DrainAvailablePushes(harness1, 1);
            var g2Cmds = DrainOutboundCommands();
            AssertEqual(true, g2Cmds.Any(c => c.Value<string>("op") == "send_relink_room_join_ack" && c.Value<bool>("accepted")), "Host accepted Guest 2 (3/3)");
            AssertEqual(true, g2Cmds.Any(c => c.Value<string>("op") == "send_relink_room_state" && c.Value<string>("peer_id") == guest1NodeId), "Host pushed updated room state to Guest 1");

            // 4th player rejected (capacity <= 3).
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_join","from_peer":"{{guest3NodeId}}","from_uid":{{guest3Uid}},"room_id":"{{hostRoomDto.Id}}",
                 "profile":{"name":"GuestThree","level":80},"payload_json":"{\"ability_score\":900,\"final_ranking_id\":2}"}
                """);
            var fullAck = DrainOutboundCommands().Single(c => c.Value<string>("op") == "send_relink_room_join_ack");
            AssertEqual(false, fullAck.Value<bool>("accepted"), "Host rejected 4th player");
            AssertEqual(DlcRelinkModule.CodeMatchRoomIsFull, fullAck.Value<int>("code"), "Host rejected with CodeMatchRoomIsFull");

            // Non-leader remote Guest cannot kick or change AbilityLimit!
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_action","from_peer":"{{guest1NodeId}}","from_uid":{{guest1Uid}},"room_id":"{{hostRoomDto.Id}}",
                 "action":"set_ability_limit","payload_json":"{\"ability_limit\":0}"}
                """);
            AssertEqual(500, DlcRoomModule.GetRoomForPlayer(s1.player.PlayerData.Id)!.AbilityLimit, "Non-leader guest cannot mutate AbilityLimit");

            // Valid remote Guest ready + kick + room state sync.
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_action","from_peer":"{{guest1NodeId}}","from_uid":{{guest1Uid}},"room_id":"{{hostRoomDto.Id}}",
                 "action":"ready","payload_json":"{}"}
                """);
            var g1ReadyPush = FindPush<DlcPlayerSyncInfoNotify>(DrainAvailablePushes(harness1, 1), nameof(DlcPlayerSyncInfoNotify));
            AssertEqual(DlcRoomModule.PlayerStateReady, g1ReadyPush.PlayerInfoList[0].State, "Host synced Guest 1 Ready state");
            AssertEqual(true, DrainOutboundCommands().Any(c => c.Value<string>("op") == "send_relink_room_state"), "Host replicated ready state to remote peers");

            // Host kicks Guest 2 -> send_relink_room_kick emitted with integer reason (matching Rust i32) + Guest 2 removed.
            var (kickG2Res, kickG2Pushes) = CallOn<DlcKickOutResponse>(harness1, nameof(DlcKickOutRequest), new DlcKickOutRequest { PlayerId = guest2Uid });
            AssertEqual(0, kickG2Res.Code, "Host kicked remote Guest 2");
            AssertEqual((long)guest2Uid, FindPush<DlcPlayerLeaveNotify>(kickG2Pushes, nameof(DlcPlayerLeaveNotify)).Players[0], "Host broadcast Guest 2 leave");
            var kickCmds = DrainOutboundCommands();
            var kickCmd = kickCmds.Single(c => c.Value<string>("op") == "send_relink_room_kick" && c.Value<string>("peer_id") == guest2NodeId);
            AssertEqual(JTokenType.Integer, kickCmd["reason"]!.Type, "send_relink_room_kick reason is JSON integer (matches Rust i32)");
            AssertEqual(DlcRelinkModule.CodeMatchRoomLeaderForceLeave, kickCmd.Value<int>("reason"), "send_relink_room_kick carries kick error code");

            // Host launches fight via Prep Lock + OnRoomReadyToLaunchFight hook (2 players: Host Ctrl 1, Guest 1 Ctrl 2).
            DlcRoomFightLaunchSpec? capturedLaunch = null;
            DlcRoomModule.OnRoomReadyToLaunchFight = spec => capturedLaunch = spec;
            AssertEqual(0, CallOn<DlcRelinkSetNeedMatchTeammateResponse>(harness1, nameof(DlcRelinkSetNeedMatchTeammateRequest),
                new DlcRelinkSetNeedMatchTeammateRequest { Enable = false }).Response.Code, "Disable NeedMatchTeammate for pre-made squad launch");
            _ = DrainAvailablePushes(harness1, 0);
            var (premadeMatchRes, premadeMatchPushes) = CallOn<DlcMatchRoomResponse>(harness1, nameof(DlcMatchRoomRequest),
                new DlcMatchRoomRequest { WorldInfoId = 902, LevelId = 9002 });
            AssertEqual(0, premadeMatchRes.Code, "Pre-made 2-player squad entered Casual Prep");
            AssertEqual(true, premadeMatchPushes.Any(p => p.Name == nameof(NotifyDlcRelinkCasualEnterPrep)), "CasualEnterPrep pushed");
            AssertEqual(true, DlcRoomModule.TriggerPrepLaunchNow(hostRoomDto.Id), "TriggerPrepLaunchNow invoked hook");
            AssertEqual(true, capturedLaunch is not null, "Launch hook received DlcRoomFightLaunchSpec");
            AssertEqual(2, capturedLaunch!.Participants.Count, "Launch spec includes Host + Guest 1");
            AssertEqual((byte)1, capturedLaunch.Participants[0].ControllerId, "Host is ControllerId 1");
            AssertEqual(true, capturedLaunch.Participants[0].IsLocal, "Host is local");
            AssertEqual((byte)2, capturedLaunch.Participants[1].ControllerId, "Guest 1 is ControllerId 2");
            AssertEqual(guest1NodeId, capturedLaunch.Participants[1].PeerId, "Guest 1 peer_id preserved");
            _ = DrainAvailablePushes(harness1, 1); // DlcRoomStateNotify Fight

            // OnFightFinished returns room to Normal and pushes DlcRebuildRoomAfterFight.
            capturedLaunch.OnFightFinished(new DlcRoomFightFinishedInfo { RoomId = hostRoomDto.Id, FightId = capturedLaunch.FightId, IsWin = true });
            var rebuildPush = FindPush<DlcRebuildRoomAfterFight>(DrainAvailablePushes(harness1, 1), nameof(DlcRebuildRoomAfterFight));
            AssertEqual(DlcRoomModule.RoomStateNormal, rebuildPush.RoomData.State, "OnFightFinished rebuilt room to Normal");
            DlcRoomModule.OnRoomReadyToLaunchFight = null;

            // Guest 1 disconnects during normal room -> cleanly removed on Host.
            P2PBridge.HandleEventLine($$"""{"event":"relink_room_peer_disconnected","room_id":"{{hostRoomDto.Id}}","peer_id":"{{guest1NodeId}}","uid":{{guest1Uid}},"reason":"timeout"}""");
            var g1DcPushes = DrainAvailablePushes(harness1, 2);
            AssertEqual((long)guest1Uid, FindPush<DlcPlayerLeaveNotify>(g1DcPushes, nameof(DlcPlayerLeaveNotify)).Players[0], "Guest 1 disconnect removed from Host room");
            AssertEqual(1, DlcRoomModule.GetRoomForPlayer(s1.player.PlayerData.Id)!.Members.Count, "Host room back to 1 member");

            // ---- 11C. Guest Shadow Room Join, Action Forwarding, State Diffing & Host Disconnect ----
            // Switch identity to Guest node and join remote host room via DlcEnterTargetRoomRequest!
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
            P2PBridge.SetConnectedForTests(true);
            P2PBridge.SetLocalIdentityForTests(guest1NodeId, guest1Uid);
            const string remoteHostRoomId = "relink-remote-9";

            // Seed a matching recruit listing to also verify DlcMatchRoomRequest auto-match -> remote join!
            string remoteAckSnap = $$"""
                {"room_id":"{{remoteHostRoomId}}","host_peer_id":"{{hostNodeId}}","world_id":902,"level_id":9002,"is_online":true,"auto_match":true,
                 "state":0,"ability_limit":0,"sub_mode":0,"preferred_level_ids":[9002],"need_match_teammate":true,
                 "leader_wire_uid":{{hostSyntheticUid}},"original_leader_wire_uid":{{hostSyntheticUid}},
                 "members":[
                    {"peer_id":"{{hostNodeId}}","wire_uid":{{hostSyntheticUid}},"state":0,"show_state":1,"character_id":1051005,"final_ranking_id":1,"player_data":{"Id":{{hostSyntheticUid}},"Name":"RemoteHost","Level":80} },
                    {"peer_id":"{{guest1NodeId}}","wire_uid":{{guest1Uid}},"state":0,"show_state":1,"character_id":1021005,"final_ranking_id":1,"player_data":{"Id":{{guest1Uid}},"Name":"RelinkTester2","Level":80} }
                 ]}
                """.Replace("\n", "").Replace("\r", "");

            // Background task answers the synchronous join wait with relink_room_join_ack as soon as send_relink_room_join is queued.
            _ = Task.Run(() =>
            {
                for (int i = 0; i < 200; i++)
                {
                    if (P2PBridge.TryDequeueOutboundCommandForTests(out string cmdLine)
                        && cmdLine.Contains("\"send_relink_room_join\"", StringComparison.Ordinal))
                    {
                        string escapedSnap = Newtonsoft.Json.JsonConvert.ToString(remoteAckSnap);
                        P2PBridge.HandleEventLine($$"""
                            {"event":"relink_room_join_ack","from_peer":"{{hostNodeId}}","from_uid":{{hostSyntheticUid}},
                             "room_id":"{{remoteHostRoomId}}","accepted":true,"code":0,"payload_json":{{escapedSnap}}}
                            """);
                        return;
                    }
                    Thread.Sleep(5);
                }
            });

            var guestEnterRes = CallOn<DlcEnterTargetRoomResponse>(harness2, nameof(DlcEnterTargetRoomRequest),
                new DlcEnterTargetRoomRequest { RoomId = remoteHostRoomId, NodeId = hostNodeId, WorldId = 902, LevelId = 9002 }).Response;
            AssertEqual(0, guestEnterRes.Code, "Guest joined remote Host room over P2P");
            AssertEqual(2, guestEnterRes.RoomData!.PlayerDataList.Count, "Guest shadow room has 2 members");
            AssertEqual(true, guestEnterRes.RoomData.PlayerDataList.Any(p => p.Id == s2.player.PlayerData.Id), "Guest own PlayerId remapped from SyntheticUid to local DB UID");
            AssertEqual(true, guestEnterRes.RoomData.PlayerDataList.Any(p => p.Id == hostSyntheticUid && p.Leader), "Remote Host keeps synthetic UID and Leader=true");

            // Guest Ready forwards action to Host instead of mutating locally.
            DrainOutboundCommands();
            AssertEqual(0, CallOn<DlcReadyResponse>(harness2, nameof(DlcReadyRequest), new DlcReadyRequest()).Response.Code, "Guest Ready forwarded to Host");
            var fwdReady = DrainOutboundCommands().Single(c => c.Value<string>("op") == "send_relink_room_action");
            AssertEqual("ready", fwdReady.Value<string>("action"), "Forwarded action = ready");
            AssertEqual(hostNodeId, fwdReady.Value<string>("peer_id"), "Forwarded to Host peer_id");

            // Host pushes authoritative relink_room_state (seq=2) with AbilityLimit=750, Guest Ready, and Prep Enter -> Guest client gets all standard notifies!
            string updatedSnap = $$"""
                {"room_id":"{{remoteHostRoomId}}","host_peer_id":"{{hostNodeId}}","world_id":902,"level_id":9002,"is_online":true,"auto_match":true,
                 "state":5,"ability_limit":750,"sub_mode":0,"preferred_level_ids":[9002],"need_match_teammate":true,
                 "leader_wire_uid":{{hostSyntheticUid}},"original_leader_wire_uid":{{hostSyntheticUid}},
                 "prep_stage":2,"prep_start_time":1766401000,"lock_time":1766401025,"prep_end_time":1766401030,
                 "members":[
                    {"peer_id":"{{hostNodeId}}","wire_uid":{{hostSyntheticUid}},"state":0,"show_state":1,"character_id":1051005,"final_ranking_id":1,"player_data":{"Id":{{hostSyntheticUid}},"Name":"RemoteHost","Level":80} },
                    {"peer_id":"{{guest1NodeId}}","wire_uid":{{guest1Uid}},"state":1,"show_state":1,"character_id":1021005,"final_ranking_id":1,"player_data":{"Id":{{guest1Uid}},"Name":"RelinkTester2","Level":80} }
                 ]}
                """.Replace("\n", "").Replace("\r", "");
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_state","from_peer":"{{hostNodeId}}","from_uid":{{hostSyntheticUid}},
                 "room_id":"{{remoteHostRoomId}}","seq":2,"is_delta":false,"payload_json":{{Newtonsoft.Json.JsonConvert.ToString(updatedSnap)}}}
                """);
            var statePushes = DrainAvailablePushes(harness2, 4); // PlayerSync + InfoChange + RoomState + CasualEnterPrep
            AssertEqual(750, FindPush<DlcRoomInfoChangeNotify>(statePushes, nameof(DlcRoomInfoChangeNotify)).AbilityLimit, "Guest received DlcRoomInfoChangeNotify");
            AssertEqual(DlcRoomModule.RoomStateMatchSucceed, FindPush<DlcRoomStateNotify>(statePushes, nameof(DlcRoomStateNotify)).State, "Guest received DlcRoomStateNotify");
            AssertEqual(1766401030L, FindPush<NotifyDlcRelinkCasualEnterPrep>(statePushes, nameof(NotifyDlcRelinkCasualEnterPrep)).PrepEndTime, "Guest received CasualEnterPrep");

            // Stale state seq=1 AND seq=0 ignored; mismatched snap.RoomId ignored!
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_state","from_peer":"{{hostNodeId}}","from_uid":{{hostSyntheticUid}},
                 "room_id":"{{remoteHostRoomId}}","seq":1,"is_delta":false,"payload_json":{{Newtonsoft.Json.JsonConvert.ToString(remoteAckSnap)}}}
                """);
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_state","from_peer":"{{hostNodeId}}","from_uid":{{hostSyntheticUid}},
                 "room_id":"{{remoteHostRoomId}}","seq":0,"is_delta":false,"payload_json":{{Newtonsoft.Json.JsonConvert.ToString(remoteAckSnap)}}}
                """);
            AssertEqual(false, harness2.TryReadAvailablePacket("stale seq=1/0 ignored", out _), "Stale relink_room_state seq <= StateSeq (including seq=0) ignored");

            // Unsolicited relink_room_join_ack from another peer must NOT hijack the local player's room!
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_join_ack","from_peer":"{{guest3NodeId}}","from_uid":{{guest3Uid}},
                 "room_id":"hijack-room","accepted":true,"code":0,"payload_json":{{Newtonsoft.Json.JsonConvert.ToString(remoteAckSnap)}}}
                """);
            AssertEqual(remoteHostRoomId, DlcRoomModule.GetRoomForPlayer(s2.player.PlayerData.Id)!.RoomId, "Unsolicited relink_room_join_ack dropped without hijacking room");

            // Fight -> Normal rebuild pushes DlcRebuildRoomAfterFight on remote Guest!
            string fightSnap = updatedSnap.Replace("\"state\":5", "\"state\":2");
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_state","from_peer":"{{hostNodeId}}","from_uid":{{hostSyntheticUid}},
                 "room_id":"{{remoteHostRoomId}}","seq":3,"is_delta":false,"payload_json":{{Newtonsoft.Json.JsonConvert.ToString(fightSnap)}}}
                """);
            _ = DrainAvailablePushes(harness2, 2); // PlayerSync + RoomState(Fight)
            string rebuiltSnap = remoteAckSnap.Replace("\"need_match_teammate\":true", "\"need_match_teammate\":true,\"event\":{\"kind\":\"rebuild_after_fight\"}");
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_state","from_peer":"{{hostNodeId}}","from_uid":{{hostSyntheticUid}},
                 "room_id":"{{remoteHostRoomId}}","seq":4,"is_delta":false,"payload_json":{{Newtonsoft.Json.JsonConvert.ToString(rebuiltSnap)}}}
                """);
            var guestRebuildPushes = DrainAvailablePushes(harness2, 3); // PlayerSync + InfoChange(abilityLimit 750->0) + DlcRebuildRoomAfterFight
            AssertEqual(DlcRoomModule.RoomStateNormal, FindPush<DlcRebuildRoomAfterFight>(guestRebuildPushes, nameof(DlcRebuildRoomAfterFight)).RoomData.State, "Guest received DlcRebuildRoomAfterFight after fight");

            // Put back in Prep (seq=5) then verify Host disconnect dissolves shadow room cleanly & sends DlcKickOutNotify!
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_state","from_peer":"{{hostNodeId}}","from_uid":{{hostSyntheticUid}},
                 "room_id":"{{remoteHostRoomId}}","seq":5,"is_delta":false,"payload_json":{{Newtonsoft.Json.JsonConvert.ToString(updatedSnap)}}}
                """);
            _ = DrainAvailablePushes(harness2, 4);

            P2PBridge.HandleEventLine($$"""{"event":"relink_room_peer_disconnected","room_id":"{{remoteHostRoomId}}","peer_id":"{{hostNodeId}}","uid":{{hostSyntheticUid}},"reason":"ping_timeout"}""");
            var hostDcPush = FindPush<DlcKickOutNotify>(DrainAvailablePushes(harness2, 1), nameof(DlcKickOutNotify));
            AssertEqual(DlcRelinkModule.CodeRelinkPrepareRoomDissolvedByLeave, hostDcPush.Code, "Host disconnect during Prep sends dissolve DlcKickOutNotify");
            AssertEqual(true, DlcRoomModule.GetRoomForPlayer(s2.player.PlayerData.Id) is null, "Shadow room cleaned up after Host disconnect");

            // ---- 11D. Gossip Matchmaking (3rd player join into auto-Prep delivers CasualEnterPrep immediately!) ----
            DrainOutboundCommands();
            var (_, seekRoomDto, seekPushes) = DlcRoomModule.CreateRoomInternal(s2, 902, 9002, true, true, DlcRelinkModule.RoomSubModeCasual, [9002], needMatchTeammate: true);
            DlcRoomModule.FlushPushes(seekPushes);
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_recruit","from_peer":"{{hostNodeId}}","from_uid":{{hostSyntheticUid}},"listing":{
                    "host_peer_id":"{{hostNodeId}}","room_id":"{{remoteHostRoomId}}","world_id":902,"sub_mode":0,
                    "preferred_levels":[9002],"member_count":2,"max_members":3,"ability_limit":0,
                    "need_match_teammate":true,"final_ranking_exact_match":false,"host_rank_id":1,"host_name":"RemoteHost",
                    "active":true,"updated_at":{{pinnedNow.ToUnixTimeSeconds()}}
                } }
                """);
            _ = Task.Run(() =>
            {
                for (int i = 0; i < 200; i++)
                {
                    if (P2PBridge.TryDequeueOutboundCommandForTests(out string cmdLine)
                        && cmdLine.Contains("\"send_relink_room_join\"", StringComparison.Ordinal))
                    {
                        // Host auto-started Casual Prep upon 3rd player joining!
                        string escapedSnap = Newtonsoft.Json.JsonConvert.ToString(updatedSnap);
                        P2PBridge.HandleEventLine($$"""
                            {"event":"relink_room_join_ack","from_peer":"{{hostNodeId}}","from_uid":{{hostSyntheticUid}},
                             "room_id":"{{remoteHostRoomId}}","accepted":true,"code":0,"payload_json":{{escapedSnap}}}
                            """);
                        return;
                    }
                    Thread.Sleep(5);
                }
            });
            var (matchJoinRes, matchJoinPushes) = CallOn<DlcMatchRoomResponse>(harness2, nameof(DlcMatchRoomRequest),
                new DlcMatchRoomRequest { WorldInfoId = 902, LevelId = 9002, NeedMatchCountCheck = true });
            AssertEqual(0, matchJoinRes.Code, "DlcMatchRoomRequest matched compatible P2P recruit listing");
            AssertEqual(remoteHostRoomId, FindPush<DlcRoomDataNotify>(matchJoinPushes, nameof(DlcRoomDataNotify)).RoomData.Id, "Matched guest joined remote Host room");
            AssertEqual(0, FindPush<DlcMatchNotify>(matchJoinPushes, nameof(DlcMatchNotify)).Code, "Matched guest received DlcMatchNotify");
            AssertEqual(1766401030L, FindPush<NotifyDlcRelinkCasualEnterPrep>(matchJoinPushes, nameof(NotifyDlcRelinkCasualEnterPrep)).PrepEndTime, "3rd matchmade Guest immediately received CasualEnterPrep");

            // Guest quit emits send_relink_room_leave with integer reason (matches Rust i32).
            DrainOutboundCommands();
            AssertEqual(0, CallOn<DlcQuitRoomResponse>(harness2, nameof(DlcQuitRoomRequest), new DlcQuitRoomRequest()).Response.Code, "Guest quit shadow room");
            var leaveCmd = DrainOutboundCommands().Single(c => c.Value<string>("op") == "send_relink_room_leave");
            AssertEqual(JTokenType.Integer, leaveCmd["reason"]!.Type, "send_relink_room_leave reason is JSON integer (matches Rust i32)");

            // ---- 11E. Quick Join / Recruitment / Matchmaking Caveats & Tie-Break Regression Suite ----
            ValidateDlcRelinkQuickJoinAndMatchmakingCaveats(harness1, harness2, pinnedNow);

            // ---- 11F. Local World (Recruit ch 8) + Command Bureau (Guild) Recruitment Delivery & Join ----
            ValidateDlcRelinkRecruitmentChatDelivery(harness1, harness2, pinnedNow);
        }
        finally
        {
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", origP2PEnv);
        }
    }

    private static void ValidateDlcRelinkRecruitmentChatDelivery(
        LoopbackSessionHarness harness1,
        LoopbackSessionHarness harness2,
        DateTimeOffset pinnedNow)
    {
        Session s1 = harness1.Session;
        Session s2 = harness2.Session;
        long uid1 = s1.player.PlayerData.Id;
        long uid2 = s2.player.PlayerData.Id;
        const long uid3 = 97_103;
        var sessions = Server.Instance.Sessions;
        string key1 = $"relink-recruit-1-{Guid.NewGuid():N}";
        string key2 = $"relink-recruit-2-{Guid.NewGuid():N}";
        string key3 = $"relink-recruit-3-{Guid.NewGuid():N}";
        var origGuildCollection = Guild.collection;
        uint testGuildId = 97_771;

        var player3 = CreateDrawCompatibilityPlayer(uid3);
        player3.Id = MongoDB.Bson.ObjectId.GenerateNewId();
        player3.PlayerData.Name = "RelinkTester3";
        player3.PlayerData.Level = 80;
        Player.collection.DeleteMany(Builders<Player>.Filter.Eq(p => p.PlayerData.Id, uid3));
        Inventory.collection.DeleteMany(Builders<Inventory>.Filter.Eq(i => i.Uid, uid3));
        Player.collection.InsertOne(player3);
        var inv3 = CreateDrawCompatibilityInventory(uid3, []);
        inv3.Id = MongoDB.Bson.ObjectId.GenerateNewId();
        Inventory.collection.InsertOne(inv3);
        using LoopbackSessionHarness harness3 = new(CreateDrawCompatibilityCharacter(uid3), player3, inv3, "dlcrelink-3", startClientLoop: false);

        int nextPacketId = 97_900;
        (T Response, List<(string Name, byte[] Content)> Pushes) CallOn<T>(LoopbackSessionHarness h, string requestName, object request)
        {
            int id = nextPacketId++;
            InvokeRegisteredRequestHandler(requestName, h.Session, id, request);
            List<(string Name, byte[] Content)> pushes = [];
            for (int i = 0; i < 64; i++)
            {
                Packet packet = h.ReadPacket($"DlcRelinkRecruit {requestName} pkt {i}");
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
                Packet packet = h.ReadPacket($"DlcRelinkRecruit drain push {i}");
                AssertEqual(Packet.ContentType.Push, packet.Type, "drained packet is push");
                Packet.Push push = MessagePackSerializer.Deserialize<Packet.Push>(packet.Content);
                pushes.Add((push.Name, push.Content));
            }
            return pushes;
        }

        T FindPush<T>(List<(string Name, byte[] Content)> pushes, string name) =>
            MessagePackSerializer.Deserialize<T>(pushes.Last(p => p.Name == name).Content);

        DlcRoomModule.ResetAllRoomsForTests();
        P2PBridge.ResetForTests();
        ChatModule.ClearWorldChatHistoryForTests();
        ChatModule.ClearChannelSelection(uid1);
        ChatModule.ClearChannelSelection(uid2);
        ChatModule.ClearChannelSelection(uid3);

        try
        {
            sessions[key1] = s1;
            sessions[key2] = s2;
            sessions[key3] = harness3.Session;

            // Raw SendChatRequest cannot forge DlcRoomRecruit (would lack server-validated DlcRoomRecruitInfo).
            AssertEqual(5, CallOn<SendChatResponse>(harness1, nameof(SendChatRequest),
                new SendChatRequest { ChatData = new ChatData { ChannelType = ChatChannelType.World, MsgType = ChatMsgType.DlcRoomRecruit, Content = "forged" } }).Response.Code,
                "Raw SendChatRequest rejects ChatMsgType.DlcRoomRecruit");

            // Create a Casual room on uid1.
            var (createRes, createPushes) = CallOn<DlcRelinkCreateRoomAndSetMatchSubModeResponse>(harness1,
                nameof(DlcRelinkCreateRoomAndSetMatchSubModeRequest),
                new DlcRelinkCreateRoomAndSetMatchSubModeRequest { SubMode = DlcRelinkModule.RoomSubModeCasual, PreferredLevelIds = [9002] });
            AssertEqual(0, createRes.Code, "Recruit test created Casual room");
            var roomDto = FindPush<DlcRoomDataNotify>(createPushes, nameof(DlcRoomDataNotify)).RoomData;

            // Non-guild player: Guild-only fails with 20033016; [World, Guild] trims to [World].
            AssertEqual(20033016, CallOn<DlcRoomAnnounceRecruitResponse>(harness1, nameof(DlcRoomAnnounceRecruitRequest),
                new DlcRoomAnnounceRecruitRequest { Title = "Guild only", ChannelList = [(int)ChatChannelType.Guild], AbilityLimit = 0, SubMode = DlcRelinkModule.RoomSubModeCasual, PreferredLevelId = 9002 }).Response.Code,
                "Guild-only recruitment rejected when not in a guild");
            var trimmedRes = CallOn<DlcRoomAnnounceRecruitResponse>(harness1, nameof(DlcRoomAnnounceRecruitRequest),
                new DlcRoomAnnounceRecruitRequest { Title = "Join my team!", ChannelList = [(int)ChatChannelType.World, (int)ChatChannelType.Guild], AbilityLimit = 0, SubMode = DlcRelinkModule.RoomSubModeCasual, PreferredLevelId = 9002 }).Response;
            AssertEqual(0, trimmedRes.Code, "World+Guild recruitment accepted when not in guild");
            AssertEqual(1, trimmedRes.ChannelList.Count, "Guild removed from returned ChannelList");
            AssertEqual((int)ChatChannelType.World, trimmedRes.ChannelList[0], "Returned ChannelList keeps World");

            // uid1 and uid2 switch to Recruit channel (wire 7 -> channel 8), mirroring client SwitchToRecruitmentChatChannel.
            AssertEqual(0, CallOn<SelectChatChannelResponse>(harness1, nameof(SelectChatChannelRequest), new SelectChatChannelRequest { ChannelId = 7 }).Response.Code, "uid1 switched to Recruit channel 8");
            AssertEqual(0, CallOn<SelectChatChannelResponse>(harness2, nameof(SelectChatChannelRequest), new SelectChatChannelRequest { ChannelId = 7 }).Response.Code, "uid2 switched to Recruit channel 8");

            // Act pushes NotifyChatMessage to BOTH poster (uid1) AND live Recruit-channel listener (uid2)!
            var (actRes, actPushes1) = CallOn<DlcRoomAnnounceRecruitActResponse>(harness1, nameof(DlcRoomAnnounceRecruitActRequest),
                new DlcRoomAnnounceRecruitActRequest());
            AssertEqual(0, actRes.Code, "Casual World recruit Act ok");
            var selfCard = FindPush<NotifyChatMessage>(actPushes1, nameof(NotifyChatMessage));
            AssertEqual(ChatChannelType.World, selfCard.ChannelType, "Poster received World NotifyChatMessage");
            AssertEqual(ChatMsgType.DlcRoomRecruit, selfCard.MsgType, "Poster MsgType = DlcRoomRecruit");
            AssertEqual(uid1, selfCard.SenderId, "Poster SenderId");
            AssertEqual("Join my team!", selfCard.Content, "Poster Content = Title");
            AssertEqual(roomDto.Id, selfCard.DlcRoomRecruitInfo!.RoomId, "Poster DlcRoomRecruitInfo.RoomId");
            AssertEqual(roomDto.NodeId, selfCard.DlcRoomRecruitInfo.NodeId, "Poster DlcRoomRecruitInfo.NodeId");
            AssertEqual(902, selfCard.DlcRoomRecruitInfo.World, "Poster DlcRoomRecruitInfo.World");
            AssertEqual(9002, selfCard.DlcRoomRecruitInfo.Level, "Poster DlcRoomRecruitInfo.Level");
            AssertEqual(1, selfCard.DlcRoomRecruitInfo.CurNum, "Poster DlcRoomRecruitInfo.CurNum");
            AssertEqual(3, selfCard.DlcRoomRecruitInfo.MaxNum, "Poster DlcRoomRecruitInfo.MaxNum");
            AssertEqual(0, selfCard.DlcRoomRecruitInfo.AbilityLimit, "Poster DlcRoomRecruitInfo.AbilityLimit");
            AssertEqual(DlcRelinkModule.RoomSubModeCasual, selfCard.DlcRoomRecruitInfo.SubMode, "Poster DlcRoomRecruitInfo.SubMode");

            var peerCard = FindPush<NotifyChatMessage>(DrainAvailablePushes(harness2, 1), nameof(NotifyChatMessage));
            AssertEqual(ChatMsgType.DlcRoomRecruit, peerCard.MsgType, "Live Recruit-channel listener received DlcRoomRecruit");
            AssertEqual(roomDto.Id, peerCard.DlcRoomRecruitInfo!.RoomId, "Listener received matching RoomId");
            AssertEqual(selfCard.DlcRoomRecruitInfo.Version, peerCard.DlcRoomRecruitInfo.Version, "Listener received matching Version");

            // uid3 is still on default CH1 and immediately received the live dual-published recruit card!
            var uid3LiveCh1Recruit = FindPush<NotifyChatMessage>(DrainAvailablePushes(harness3, 1), nameof(NotifyChatMessage));
            AssertEqual(ChatMsgType.DlcRoomRecruit, uid3LiveCh1Recruit.MsgType, "Default CH1 listener received live DlcRoomRecruit");
            AssertEqual(roomDto.Id, uid3LiveCh1Recruit.DlcRoomRecruitInfo!.RoomId, "CH1 listener received matching RoomId");

            // uid3 switches to Recruit channel AFTER the post -> receives NotifyWorldChat history with DlcRoomRecruitInfo once!
            var (lateSelRes, _) = CallOn<SelectChatChannelResponse>(harness3, nameof(SelectChatChannelRequest), new SelectChatChannelRequest { ChannelId = 7 });
            AssertEqual(0, lateSelRes.Code, "uid3 switched to Recruit channel 8");
            var lateHistory = FindPush<NotifyWorldChat>(DrainAvailablePushes(harness3, 1), nameof(NotifyWorldChat));
            AssertEqual(1, lateHistory.ChatMessages.Count, "Late switcher received 1 Recruit history entry");
            AssertEqual(uid1, lateHistory.ChatMessages[0].SenderId, "Late switcher history preserves original poster SenderId (uid1, not viewer uid3)");
            AssertEqual(ChatMsgType.DlcRoomRecruit, lateHistory.ChatMessages[0].MsgType, "History entry MsgType = DlcRoomRecruit");
            AssertEqual(roomDto.Id, lateHistory.ChatMessages[0].DlcRoomRecruitInfo!.RoomId, "History entry preserves DlcRoomRecruitInfo");
            AssertEqual(0, CallOn<SelectChatChannelResponse>(harness3, nameof(SelectChatChannelRequest), new SelectChatChannelRequest { ChannelId = 7 }).Response.Code, "uid3 re-select channel 8");
            AssertEqual(false, harness3.TryReadAvailablePacket("no duplicate recruit history", out _), "Re-select does not duplicate Recruit history");

            // Poster (uid1) and viewer (uid3) switch away from Recruit (CH8 -> CH1) and back (CH1 -> CH8):
            // CH1 already holds the dual-published Recruit card, so switching CH8 -> CH1 replays it cleanly!
            AssertEqual(0, CallOn<SelectChatChannelResponse>(harness1, nameof(SelectChatChannelRequest), new SelectChatChannelRequest { ChannelId = 0 }).Response.Code, "uid1 switched CH8 -> CH1");
            var uid1Ch1RecruitReplay = FindPush<NotifyWorldChat>(DrainAvailablePushes(harness1, 1), nameof(NotifyWorldChat));
            AssertEqual(1, uid1Ch1RecruitReplay.ChatMessages.Count, "uid1 switching to CH1 replays dual-published Recruit card");
            AssertEqual(ChatMsgType.DlcRoomRecruit, uid1Ch1RecruitReplay.ChatMessages[0].MsgType, "uid1 CH1 replay MsgType = DlcRoomRecruit");
            // Post a normal message on CH1 as uid1, then switch CH1 -> CH8 -> CH1 (uid1) and CH8 -> CH1 -> CH8 (uid3)
            // to verify BOTH CH8 Recruit and CH1 player chat survive switching!
            var (ch1SendRes, ch1SendPushes) = CallOn<SendChatResponse>(harness1, nameof(SendChatRequest),
                new SendChatRequest { ChatData = new ChatData { ChannelType = ChatChannelType.World, MsgType = ChatMsgType.Normal, Content = "ch1 player msg" }, TargetIdList = [uid1] });
            AssertEqual(0, ch1SendRes.Code, "uid1 sent CH1 normal message");
            AssertEqual(true, ch1SendPushes.Any(p => p.Name == nameof(NotifyChatMessage)), "uid1 received live CH1 NotifyChatMessage");
            _ = DrainAvailablePushes(harness1, 1); // trailing empty NotifyWorldChat after SendChatResponse

            AssertEqual(0, CallOn<SelectChatChannelResponse>(harness1, nameof(SelectChatChannelRequest), new SelectChatChannelRequest { ChannelId = 7 }).Response.Code, "uid1 switched CH1 -> CH8");
            var posterReplay = FindPush<NotifyWorldChat>(DrainAvailablePushes(harness1, 1), nameof(NotifyWorldChat));
            AssertEqual(1, posterReplay.ChatMessages.Count, "Poster re-entering Recruit receives its Recruit card");
            AssertEqual(uid1, posterReplay.ChatMessages[0].SenderId, "Poster Recruit replay preserves own SenderId");
            AssertEqual(ChatMsgType.DlcRoomRecruit, posterReplay.ChatMessages[0].MsgType, "Poster Recruit replay MsgType");
            AssertEqual(roomDto.Id, posterReplay.ChatMessages[0].DlcRoomRecruitInfo!.RoomId, "Poster Recruit replay RoomId");

            AssertEqual(0, CallOn<SelectChatChannelResponse>(harness3, nameof(SelectChatChannelRequest), new SelectChatChannelRequest { ChannelId = 0 }).Response.Code, "uid3 switched CH8 -> CH1");
            var uid3Ch1Replay = FindPush<NotifyWorldChat>(DrainAvailablePushes(harness3, 1), nameof(NotifyWorldChat));
            AssertEqual(2, uid3Ch1Replay.ChatMessages.Count, "Viewer switching CH8 -> CH1 receives Recruit card + CH1 player message");
            AssertEqual(ChatMsgType.DlcRoomRecruit, uid3Ch1Replay.ChatMessages[0].MsgType, "Viewer CH1 replay[0] is dual-published Recruit card");
            AssertEqual("ch1 player msg", uid3Ch1Replay.ChatMessages[1].Content, "Viewer CH1 replay[1] preserves player text");
            AssertEqual(uid1, uid3Ch1Replay.ChatMessages[1].SenderId, "Viewer CH1 replay[1] preserves poster SenderId");
            // Live multi-session World SendChatRequest on CH1 delivers to uid3 while uid3 is also on CH1,
            // then uid1 switches back CH1 -> CH8 for the guild test below.
            AssertEqual(0, CallOn<SelectChatChannelResponse>(harness1, nameof(SelectChatChannelRequest), new SelectChatChannelRequest { ChannelId = 0 }).Response.Code, "uid1 switched CH8 -> CH1");
            _ = DrainAvailablePushes(harness1, 1); // CH1 replay for uid1
            var (ch1LiveRes, _) = CallOn<SendChatResponse>(harness1, nameof(SendChatRequest),
                new SendChatRequest { ChatData = new ChatData { ChannelType = ChatChannelType.World, MsgType = ChatMsgType.Normal, Content = "ch1 live multi" }, TargetIdList = [uid1] });
            AssertEqual(0, ch1LiveRes.Code, "uid1 sent second CH1 normal message");
            _ = DrainAvailablePushes(harness1, 1); // trailing empty NotifyWorldChat
            var uid3LiveCh1 = FindPush<NotifyChatMessage>(DrainAvailablePushes(harness3, 1), nameof(NotifyChatMessage));
            AssertEqual("ch1 live multi", uid3LiveCh1.Content, "Same-channel local listener receives live World SendChatRequest");
            AssertEqual(0, CallOn<SelectChatChannelResponse>(harness1, nameof(SelectChatChannelRequest), new SelectChatChannelRequest { ChannelId = 7 }).Response.Code, "uid1 switched back CH1 -> CH8");
            _ = DrainAvailablePushes(harness1, 1); // CH8 replay for uid1

            AssertEqual(0, CallOn<SelectChatChannelResponse>(harness3, nameof(SelectChatChannelRequest), new SelectChatChannelRequest { ChannelId = 7 }).Response.Code, "uid3 switched CH1 -> CH8");
            var viewerReplay = FindPush<NotifyWorldChat>(DrainAvailablePushes(harness3, 1), nameof(NotifyWorldChat));
            AssertEqual(1, viewerReplay.ChatMessages.Count, "Viewer re-entering Recruit receives Recruit card again");
            AssertEqual(uid1, viewerReplay.ChatMessages[0].SenderId, "Viewer Recruit replay preserves original poster SenderId");
            AssertEqual(roomDto.Id, viewerReplay.ChatMessages[0].DlcRoomRecruitInfo!.RoomId, "Viewer Recruit replay RoomId");

            // uid2 clicks Join using the exact card fields (RoomId, NodeId, World, Version) -> joins uid1's room!
            var enterRes = CallOn<DlcEnterTargetRoomResponse>(harness2, nameof(DlcEnterTargetRoomRequest), new DlcEnterTargetRoomRequest
            {
                RoomId = peerCard.DlcRoomRecruitInfo.RoomId,
                NodeId = peerCard.DlcRoomRecruitInfo.NodeId,
                WorldId = peerCard.DlcRoomRecruitInfo.World,
                LevelId = peerCard.DlcRoomRecruitInfo.Level,
                RecruitVersion = peerCard.DlcRoomRecruitInfo.Version
            }).Response;
            AssertEqual(0, enterRes.Code, "uid2 joined room directly from World recruitment card");
            AssertEqual(2, enterRes.RoomData!.PlayerDataList.Count, "Room now has 2 members after card join");
            _ = DrainAvailablePushes(harness1, 1); // DlcPlayerEnterNotify

            // Guild (Command Bureau) + World dual-channel recruitment when uid1 & uid2 belong to a guild.
            Guild.collection.DeleteMany(Builders<Guild>.Filter.Eq(g => g.Id, testGuildId));
            Guild testGuild = new()
            {
                Id = testGuildId,
                Name = "RelinkTestGuild",
                LeaderId = uid1,
                Active = true,
                Level = 1,
                CreatedAt = pinnedNow.ToUnixTimeSeconds(),
                MemberIds = [uid1, uid2],
                Members = new Dictionary<long, GuildMemberState>
                {
                    [uid1] = new() { Rank = 1, JoinedAt = pinnedNow.ToUnixTimeSeconds() },
                    [uid2] = new() { Rank = 4, JoinedAt = pinnedNow.ToUnixTimeSeconds() }
                }
            };
            Guild.collection.InsertOne(testGuild);
            GuildModule.InvalidateMembershipCache(uid1);
            GuildModule.InvalidateMembershipCache(uid2);

            var dualAnnounce = CallOn<DlcRoomAnnounceRecruitResponse>(harness1, nameof(DlcRoomAnnounceRecruitRequest),
                new DlcRoomAnnounceRecruitRequest
                {
                    Title = "Guild + World run!",
                    ChannelList = [(int)ChatChannelType.World, (int)ChatChannelType.Guild],
                    AbilityLimit = 250,
                    SubMode = DlcRelinkModule.RoomSubModeCasual,
                    PreferredLevelId = 9002
                }).Response;
            AssertEqual(0, dualAnnounce.Code, "Dual World+Guild AnnounceRecruit succeeded");
            AssertEqual(2, dualAnnounce.ChannelList.Count, "Dual AnnounceRecruit kept both channels");

            var (dualActRes, dualPushes1) = CallOn<DlcRoomAnnounceRecruitActResponse>(harness1, nameof(DlcRoomAnnounceRecruitActRequest),
                new DlcRoomAnnounceRecruitActRequest());
            AssertEqual(0, dualActRes.Code, "Dual World+Guild AnnounceRecruitAct succeeded");
            var dualChats1 = dualPushes1
                .Where(p => p.Name == nameof(NotifyChatMessage))
                .Select(p => MessagePackSerializer.Deserialize<NotifyChatMessage>(p.Content))
                .ToList();
            AssertEqual(true, dualChats1.Any(m => m.ChannelType == ChatChannelType.World && m.MsgType == ChatMsgType.DlcRoomRecruit && m.DlcRoomRecruitInfo?.CurNum == 2), "Poster received World recruit card (2/3)");
            AssertEqual(true, dualChats1.Any(m => m.ChannelType == ChatChannelType.Guild && m.MsgType == ChatMsgType.DlcRoomRecruit && m.DlcRoomRecruitInfo?.AbilityLimit == 250), "Poster received Guild recruit card");

            var dualPushes2 = DrainAvailablePushes(harness2, 3);
            AssertEqual(250, FindPush<DlcRoomInfoChangeNotify>(dualPushes2, nameof(DlcRoomInfoChangeNotify)).AbilityLimit, "Teammate received DlcRoomInfoChangeNotify with AbilityLimit=250");
            var dualChats2 = dualPushes2
                .Where(p => p.Name == nameof(NotifyChatMessage))
                .Select(p => MessagePackSerializer.Deserialize<NotifyChatMessage>(p.Content))
                .ToList();
            AssertEqual(true, dualChats2.Any(m => m.ChannelType == ChatChannelType.World && m.MsgType == ChatMsgType.DlcRoomRecruit), "Guildmate received World recruit card");
            AssertEqual(true, dualChats2.Any(m => m.ChannelType == ChatChannelType.Guild && m.MsgType == ChatMsgType.DlcRoomRecruit && m.DlcRoomRecruitInfo?.RoomId == roomDto.Id), "Guildmate received Guild recruit card");

            // GuildListChatRequest preserves DlcRoomRecruitInfo in JSON history.
            var guildListRes = CallOn<GuildListChatResponse>(harness2, "GuildListChatRequest", new Dictionary<string, object>()).Response;
            AssertEqual(0, guildListRes.Code, "GuildListChatRequest succeeded");
            AssertEqual(true, guildListRes.ChatList.Any(entry =>
            {
                var obj = JObject.Parse(entry);
                return obj.Value<int>("MsgType") == (int)ChatMsgType.DlcRoomRecruit
                    && obj["DlcRoomRecruitInfo"]?.Value<string>("RoomId") == roomDto.Id
                    && obj["DlcRoomRecruitInfo"]?.Value<int>("CurNum") == 2;
            }), "GuildListChatRequest JSON preserves DlcRoomRecruitInfo");
        }
        finally
        {
            sessions.TryRemove(key1, out _);
            sessions.TryRemove(key2, out _);
            sessions.TryRemove(key3, out _);
            ChatModule.ClearWorldChatHistoryForTests();
            ChatModule.ClearChannelSelection(uid1);
            ChatModule.ClearChannelSelection(uid2);
            ChatModule.ClearChannelSelection(uid3);
            Guild.collection.DeleteMany(Builders<Guild>.Filter.Eq(g => g.Id, testGuildId));
            GuildModule.InvalidateMembershipCache(uid1);
            GuildModule.InvalidateMembershipCache(uid2);
            Guild.collection = origGuildCollection;
            Player.collection.DeleteMany(Builders<Player>.Filter.Eq(p => p.PlayerData.Id, uid3));
            Inventory.collection.DeleteMany(Builders<Inventory>.Filter.Eq(i => i.Uid, uid3));
        }
    }

    private static void ValidateDlcRelinkQuickJoinAndMatchmakingCaveats(
        LoopbackSessionHarness harness1,
        LoopbackSessionHarness harness2,
        DateTimeOffset pinnedNow)
    {
        Session s1 = harness1.Session;
        Session s2 = harness2.Session;
        long uid1 = s1.player.PlayerData.Id;
        long uid2 = s2.player.PlayerData.Id;
        const long uid3 = 97_104;
        const string lowNodeId = "1111111111111111111111111111111111111111111111111111111111111111";
        const uint lowUid = 0x4000_1111u;
        const string highNodeId = "2222222222222222222222222222222222222222222222222222222222222222";
        const uint highUid = 0x4000_2222u;

        var player3 = CreateDrawCompatibilityPlayer(uid3);
        player3.Id = MongoDB.Bson.ObjectId.GenerateNewId();
        player3.PlayerData.Name = "RelinkTester4";
        player3.PlayerData.Level = 80;
        Player.collection.DeleteMany(Builders<Player>.Filter.Eq(p => p.PlayerData.Id, uid3));
        Inventory.collection.DeleteMany(Builders<Inventory>.Filter.Eq(i => i.Uid, uid3));
        Player.collection.InsertOne(player3);
        var inv3 = CreateDrawCompatibilityInventory(uid3, []);
        inv3.Id = MongoDB.Bson.ObjectId.GenerateNewId();
        Inventory.collection.InsertOne(inv3);
        using LoopbackSessionHarness harness3 = new(CreateDrawCompatibilityCharacter(uid3), player3, inv3, "dlcrelink-4", startClientLoop: false);

        int nextPacketId = 99_100;
        (T Response, List<(string Name, byte[] Content)> Pushes) CallOn<T>(LoopbackSessionHarness h, string requestName, object request)
        {
            int id = nextPacketId++;
            InvokeRegisteredRequestHandler(requestName, h.Session, id, request);
            List<(string Name, byte[] Content)> pushes = [];
            for (int i = 0; i < 64; i++)
            {
                Packet packet = h.ReadPacket($"DlcRelinkCaveat {requestName} pkt {i}");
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
                Packet packet = h.ReadPacket($"DlcRelinkCaveat drain push {i}");
                AssertEqual(Packet.ContentType.Push, packet.Type, "drained packet is push");
                Packet.Push push = MessagePackSerializer.Deserialize<Packet.Push>(packet.Content);
                pushes.Add((push.Name, push.Content));
            }
            return pushes;
        }

        T FindPush<T>(List<(string Name, byte[] Content)> pushes, string name) =>
            MessagePackSerializer.Deserialize<T>(pushes.Last(p => p.Name == name).Content);

        List<JObject> DrainOutboundCommands()
        {
            List<JObject> list = [];
            while (P2PBridge.TryDequeueOutboundCommandForTests(out string line))
                list.Add(JObject.Parse(line));
            return list;
        }

        var sessions = Server.Instance.Sessions;
        string sKey1 = $"relink-caveat-1-{Guid.NewGuid():N}";
        string sKey2 = $"relink-caveat-2-{Guid.NewGuid():N}";
        string sKey3 = $"relink-caveat-3-{Guid.NewGuid():N}";

        try
        {
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
            P2PBridge.SetConnectedForTests(true);
            P2PBridge.SetLocalIdentityForTests(lowNodeId, lowUid);
            DlcRoomModule.MatchmakingWaitTimeoutMs = 60_000;
            sessions[sKey1] = s1;
            sessions[sKey2] = s2;
            sessions[sKey3] = harness3.Session;

            // ---- Caveat #2: Recruitment syncs room SubMode/PreferredLevelIds/LevelId (no false "Stage Modified" toast) ----
            // Host enters default empty Casual room (LevelId=0, PreferredLevelIds=[]), matching client CreateActivityRoom.
            var hostEmptyRoom = CallOn<DlcCreateRoomResponse>(harness1, nameof(DlcCreateRoomRequest),
                new DlcCreateRoomRequest { WorldInfoId = 902, LevelId = 0, BornPointId = 1, IsOnline = true, AutoMatch = true }).Response.RoomData!;
            AssertEqual(0, hostEmptyRoom.PreferredLevelIds.Count, "Default CreateActivityRoom starts with empty PreferredLevelIds");

            // Invalid LevelType=2 stage rejected in Casual recruitment.
            AssertEqual(DlcRelinkModule.CodeRelinkMatchParamError,
                CallOn<DlcRoomAnnounceRecruitResponse>(harness1, nameof(DlcRoomAnnounceRecruitRequest),
                    new DlcRoomAnnounceRecruitRequest { Title = "Bad rank level in casual", ChannelList = [(int)ChatChannelType.World], AbilityLimit = 0, SubMode = DlcRelinkModule.RoomSubModeCasual, PreferredLevelId = 9025 }).Response.Code,
                "AnnounceRecruit rejects Rank-only LevelType=2 stage in Casual mode");

            // Host recruits Casual stage 9013 (Chiko): Act syncs room PreferredLevelIds=[9013], LevelId=9013.
            AssertEqual(0, CallOn<DlcRoomAnnounceRecruitResponse>(harness1, nameof(DlcRoomAnnounceRecruitRequest),
                new DlcRoomAnnounceRecruitRequest { Title = "Chiko run", ChannelList = [(int)ChatChannelType.World], AbilityLimit = 0, SubMode = DlcRelinkModule.RoomSubModeCasual, PreferredLevelId = 9013 }).Response.Code, "AnnounceRecruit Casual 9013");
            DrainOutboundCommands();
            var (casActRes, casActPushes) = CallOn<DlcRoomAnnounceRecruitActResponse>(harness1, nameof(DlcRoomAnnounceRecruitActRequest),
                new DlcRoomAnnounceRecruitActRequest());
            AssertEqual(0, casActRes.Code, "AnnounceRecruitAct Casual 9013");
            var casSubPush = FindPush<NotifyDlcRelinkSetSubMode>(casActPushes, nameof(NotifyDlcRelinkSetSubMode));
            AssertEqual(DlcRelinkModule.RoomSubModeCasual, casSubPush.SubMode, "AnnounceRecruitAct synced SubMode=Casual");
            AssertEqual(9013, casSubPush.PreferredLevelIds[0], "AnnounceRecruitAct synced PreferredLevelIds=[9013]");
            AssertEqual(9013, FindPush<DlcRoomInfoChangeNotify>(casActPushes, nameof(DlcRoomInfoChangeNotify)).LevelId, "AnnounceRecruitAct synced LevelId=9013");
            var casCard = FindPush<NotifyChatMessage>(casActPushes, nameof(NotifyChatMessage)).DlcRoomRecruitInfo!;
            AssertEqual(9013, casCard.Level, "Casual recruitment card Level=9013");
            AssertEqual(0, DrainOutboundCommands().Count(c => c.Value<string>("op") == "publish_relink_recruit"), "Casual chat recruit does not publish to matchmaking pool");

            // ---- Caveat #1: Player 2 is ALREADY in another Relink room when clicking Quick Join ----
            var p2SoloRoom = CallOn<DlcCreateRoomResponse>(harness2, nameof(DlcCreateRoomRequest),
                new DlcCreateRoomRequest { WorldInfoId = 902, LevelId = 9002, BornPointId = 1, IsOnline = true, AutoMatch = true }).Response.RoomData!;
            AssertEqual(p2SoloRoom.Id, DlcRoomModule.GetRoomForPlayer(uid2)!.RoomId, "Player 2 starts inside own solo Relink room");

            var (qjRes, qjPushes) = CallOn<DlcEnterTargetRoomResponse>(harness2, nameof(DlcEnterTargetRoomRequest),
                new DlcEnterTargetRoomRequest { RoomId = casCard.RoomId, NodeId = casCard.NodeId, WorldId = casCard.World, LevelId = casCard.Level, RecruitVersion = casCard.Version });
            AssertEqual(0, qjRes.Code, "Already-in-room Quick Join succeeded");
            AssertEqual(true, qjPushes.Any(p => p.Name == nameof(DlcRoomRemoveNotify)), "Local room switch sends DlcRoomRemoveNotify before response");
            AssertEqual(false, qjPushes.Any(p => p.Name == nameof(DlcKickOutNotify)), "Local room switch NEVER sends DlcKickOutNotify (would trigger OnKickOut->CreateActivityRoom)");
            AssertEqual(casCard.Level, qjRes.RoomData!.PreferredLevelIds[0], "Quick Join RoomData.PreferredLevelIds[0] matches card.Level (no false Stage Modified toast)");
            _ = DrainAvailablePushes(harness1, 1); // DlcPlayerEnterNotify

            // Re-entering the SAME local room skips DlcRoomRemoveNotify.
            var (reLocalRes, reLocalPushes) = CallOn<DlcEnterTargetRoomResponse>(harness2, nameof(DlcEnterTargetRoomRequest),
                new DlcEnterTargetRoomRequest { RoomId = casCard.RoomId, NodeId = casCard.NodeId, WorldId = casCard.World, LevelId = casCard.Level, RecruitVersion = casCard.Version });
            AssertEqual(0, reLocalRes.Code, "Re-entering same local room succeeded");
            AssertEqual(false, reLocalPushes.Any(p => p.Name == nameof(DlcRoomRemoveNotify)), "Re-entering same local room skips DlcRoomRemoveNotify");

            // Host switches from Casual [9013] -> Rank via Recruitment: clears PreferredLevelIds & syncs SubMode=Rank!
            AssertEqual(0, CallOn<DlcRoomAnnounceRecruitResponse>(harness1, nameof(DlcRoomAnnounceRecruitRequest),
                new DlcRoomAnnounceRecruitRequest { Title = "Rank push", ChannelList = [(int)ChatChannelType.World], AbilityLimit = 0, SubMode = DlcRelinkModule.RoomSubModeRank, PreferredLevelId = 0 }).Response.Code, "AnnounceRecruit Rank");
            var (rankActRes, rankActPushes) = CallOn<DlcRoomAnnounceRecruitActResponse>(harness1, nameof(DlcRoomAnnounceRecruitActRequest),
                new DlcRoomAnnounceRecruitActRequest());
            AssertEqual(0, rankActRes.Code, "AnnounceRecruitAct Rank");
            var rankCard = FindPush<NotifyChatMessage>(rankActPushes, nameof(NotifyChatMessage)).DlcRoomRecruitInfo!;
            AssertEqual(0, rankCard.Level, "Rank recruitment card Level=0");
            AssertEqual(DlcRelinkModule.RoomSubModeRank, rankCard.SubMode, "Rank recruitment card SubMode=Rank");
            var p2RankSyncPushes = DrainAvailablePushes(harness2, 2); // NotifyDlcRelinkSetSubMode + DlcRoomInfoChangeNotify
            AssertEqual(DlcRelinkModule.RoomSubModeRank, FindPush<NotifyDlcRelinkSetSubMode>(p2RankSyncPushes, nameof(NotifyDlcRelinkSetSubMode)).SubMode, "Teammate received SubMode=Rank sync");
            AssertEqual(0, FindPush<NotifyDlcRelinkSetSubMode>(p2RankSyncPushes, nameof(NotifyDlcRelinkSetSubMode)).PreferredLevelIds.Count, "Rank recruitment cleared PreferredLevelIds");

            // Player 3 joins Rank card -> PreferredLevelIds is empty (Lua preferredLevelId=0 == card.Level=0 -> no Stage Modified toast).
            var p3RankJoin = CallOn<DlcEnterTargetRoomResponse>(harness3, nameof(DlcEnterTargetRoomRequest),
                new DlcEnterTargetRoomRequest { RoomId = rankCard.RoomId, NodeId = rankCard.NodeId, WorldId = rankCard.World, LevelId = rankCard.Level, RecruitVersion = rankCard.Version }).Response;
            AssertEqual(0, p3RankJoin.Code, "Player 3 joined Rank recruitment card");
            AssertEqual(0, p3RankJoin.RoomData!.PreferredLevelIds.Count, "Rank room PreferredLevelIds empty (matches card.Level=0)");
            _ = DrainAvailablePushes(harness1, 1);
            _ = DrainAvailablePushes(harness2, 1);

            // Enable ExactMatch, then recruit Casual 9002 -> clears ExactMatch (Reason=1) & updates to [9002].
            s1.player.DlcRelink.FinalRankingId = 1;
            s2.player.DlcRelink.FinalRankingId = 1;
            player3.DlcRelink.FinalRankingId = 1;
            AssertEqual(0, CallOn<DlcRelinkFinalRankingSetExactMatchResponse>(harness1, nameof(DlcRelinkFinalRankingSetExactMatchRequest),
                new DlcRelinkFinalRankingSetExactMatchRequest { Enable = true }).Response.Code, "Enable ExactMatch in Rank room");
            _ = DrainAvailablePushes(harness2, 1);
            _ = DrainAvailablePushes(harness3, 1);
            AssertEqual(0, CallOn<DlcQuitRoomResponse>(harness3, nameof(DlcQuitRoomRequest), new DlcQuitRoomRequest()).Response.Code, "Player 3 leaves before Casual recruit");
            _ = DrainAvailablePushes(harness1, 2);
            _ = DrainAvailablePushes(harness2, 2);

            AssertEqual(0, CallOn<DlcRoomAnnounceRecruitResponse>(harness1, nameof(DlcRoomAnnounceRecruitRequest),
                new DlcRoomAnnounceRecruitRequest { Title = "Back to Casual 9002", ChannelList = [(int)ChatChannelType.World], AbilityLimit = 0, SubMode = DlcRelinkModule.RoomSubModeCasual, PreferredLevelId = 9002 }).Response.Code, "AnnounceRecruit Rank->Casual 9002");
            var (backCasRes, backCasPushes) = CallOn<DlcRoomAnnounceRecruitActResponse>(harness1, nameof(DlcRoomAnnounceRecruitActRequest),
                new DlcRoomAnnounceRecruitActRequest());
            AssertEqual(0, backCasRes.Code, "AnnounceRecruitAct Rank->Casual 9002");
            var exactCleared = FindPush<NotifyDlcRelinkFinalRankingExactMatchChanged>(backCasPushes, nameof(NotifyDlcRelinkFinalRankingExactMatchChanged));
            AssertEqual(false, exactCleared.Enable, "Switching Rank->Casual via recruit clears ExactMatch");
            AssertEqual(1, exactCleared.Reason, "ExactMatch cleared with Reason=1");
            var card9002 = FindPush<NotifyChatMessage>(backCasPushes, nameof(NotifyChatMessage)).DlcRoomRecruitInfo!;
            _ = DrainAvailablePushes(harness2, 3); // SetSubMode + ExactMatchChanged + InfoChange

            // Genuine stage change AFTER posting card9002: Host switches to 9013 via SetMatchSubMode -> joiner sees 9013 != 9002 (client shows Stage Modified!).
            AssertEqual(0, CallOn<DlcRelinkSetMatchSubModeResponse>(harness1, nameof(DlcRelinkSetMatchSubModeRequest),
                new DlcRelinkSetMatchSubModeRequest { SubMode = DlcRelinkModule.RoomSubModeCasual, PreferredLevelIds = [9013] }).Response.Code, "Host changed stage to 9013 after posting 9002 card");
            _ = DrainAvailablePushes(harness2, 1);
            var p3AfterChange = CallOn<DlcEnterTargetRoomResponse>(harness3, nameof(DlcEnterTargetRoomRequest),
                new DlcEnterTargetRoomRequest { RoomId = card9002.RoomId, NodeId = card9002.NodeId, WorldId = card9002.World, LevelId = card9002.Level, RecruitVersion = card9002.Version }).Response;
            AssertEqual(0, p3AfterChange.Code, "Join with older card succeeds when RecruitVersion still matches");
            AssertEqual(9013, p3AfterChange.RoomData!.PreferredLevelIds[0], "RoomData reflects new stage 9013 != card.Level 9002 so client triggers Stage Modified");
            _ = DrainAvailablePushes(harness1, 1);
            _ = DrainAvailablePushes(harness2, 1);

            // ---- Caveat #3: Local join during RoomStateMatch && NeedMatchTeammate + remote cancel_match unpublish ----
            AssertEqual(0, CallOn<DlcQuitRoomResponse>(harness3, nameof(DlcQuitRoomRequest), new DlcQuitRoomRequest()).Response.Code, "Player 3 leaves room");
            _ = DrainAvailablePushes(harness1, 2);
            _ = DrainAvailablePushes(harness2, 2);
            AssertEqual(0, CallOn<DlcReadyResponse>(harness2, nameof(DlcReadyRequest), new DlcReadyRequest()).Response.Code, "Player 2 readies");
            _ = DrainAvailablePushes(harness1, 1);

            // Host enters RoomStateMatch (2/3 with NeedMatchTeammate=true) -> publishes to relink_recruit!
            DrainOutboundCommands();
            var (match2Res, match2Pushes) = CallOn<DlcMatchRoomResponse>(harness1, nameof(DlcMatchRoomRequest),
                new DlcMatchRoomRequest { WorldInfoId = 902, LevelId = 9013, NeedMatchCountCheck = true });
            AssertEqual(0, match2Res.Code, "2-player room entered RoomStateMatch");
            AssertEqual(DlcRoomModule.RoomStateMatch, FindPush<DlcRoomStateNotify>(match2Pushes, nameof(DlcRoomStateNotify)).State, "RoomStateMatch pushed");
            _ = DrainAvailablePushes(harness2, 1);
            var matchPub = DrainOutboundCommands().Single(c => c.Value<string>("op") == "publish_relink_recruit");
            AssertEqual(true, matchPub["listing"]!.Value<bool>("active"), "RoomStateMatch publishes active=true relink_recruit listing");

            // Local 3rd player (already in a solo room) joins the RoomStateMatch room -> succeeds, marks Ready, hits 3/3 -> immediately enters Casual Prep!
            var p3Solo = CallOn<DlcCreateRoomResponse>(harness3, nameof(DlcCreateRoomRequest),
                new DlcCreateRoomRequest { WorldInfoId = 902, LevelId = 9013, BornPointId = 1, IsOnline = true, AutoMatch = true }).Response.RoomData!;
            AssertEqual(p3Solo.Id, DlcRoomModule.GetRoomForPlayer(uid3)!.RoomId, "Player 3 starts in own solo room");
            DrainOutboundCommands();
            var (joinMatchRes, joinMatchPrePushes) = CallOn<DlcEnterTargetRoomResponse>(harness3, nameof(DlcEnterTargetRoomRequest),
                new DlcEnterTargetRoomRequest { RoomId = hostEmptyRoom.Id, WorldId = 902 });
            AssertEqual(0, joinMatchRes.Code, "Local same-server join into RoomStateMatch && NeedMatchTeammate succeeded");
            AssertEqual(true, joinMatchPrePushes.Any(p => p.Name == nameof(DlcRoomRemoveNotify)), "Local join into matching room emitted DlcRoomRemoveNotify before response");
            AssertEqual(DlcRoomModule.RoomStateMatchSucceed, joinMatchRes.RoomData!.State, "3rd local joiner transitioned room straight to RoomStateMatchSucceed");
            AssertEqual(DlcRoomModule.PlayerStateReady, joinMatchRes.RoomData.PlayerDataList.Single(p => p.Id == uid3).State, "Joiner into RoomStateMatch marked PlayerStateReady");
            var p3PostPrep = DrainAvailablePushes(harness3, 1);
            AssertEqual(true, p3PostPrep.Any(p => p.Name == nameof(NotifyDlcRelinkCasualEnterPrep)), "3rd local joiner received CasualEnterPrep right after response");
            _ = DrainAvailablePushes(harness1, 3); // DlcPlayerEnterNotify + DlcRoomStateNotify + CasualEnterPrep
            _ = DrainAvailablePushes(harness2, 3);
            var unpubOnFull = DrainOutboundCommands().Single(c => c.Value<string>("op") == "publish_relink_recruit");
            AssertEqual(false, unpubOnFull["listing"]!.Value<bool>("active"), "Reaching 3/3 unpublished relink_recruit listing");

            // Pre-lock PrepStagePrep ALSO blocks switching into another room (prevents stale PrepRoomData/UiDlcRelinkFightCd leak)!
            AssertEqual(DlcRelinkModule.CodeRelinkPrepareLocked,
                CallOn<DlcEnterTargetRoomResponse>(harness3, nameof(DlcEnterTargetRoomRequest),
                    new DlcEnterTargetRoomRequest { RoomId = "relink-nonexistent", NodeId = highNodeId, WorldId = 902 }).Response.Code,
                "Quick Join blocked during pre-lock PrepStagePrep");

            // Locked Prep blocks switching into another room!
            AssertEqual(0, CallOn<DlcRelinkCasualPrepConfirmResponse>(harness1, nameof(DlcRelinkCasualPrepConfirmRequest), new DlcRelinkCasualPrepConfirmRequest { Confirm = true }).Response.Code, "p1 confirm");
            _ = DrainAvailablePushes(harness2, 1);
            _ = DrainAvailablePushes(harness3, 1);
            AssertEqual(0, CallOn<DlcRelinkCasualPrepConfirmResponse>(harness2, nameof(DlcRelinkCasualPrepConfirmRequest), new DlcRelinkCasualPrepConfirmRequest { Confirm = true }).Response.Code, "p2 confirm");
            _ = DrainAvailablePushes(harness1, 1);
            _ = DrainAvailablePushes(harness3, 1);
            AssertEqual(0, CallOn<DlcRelinkCasualPrepConfirmResponse>(harness3, nameof(DlcRelinkCasualPrepConfirmRequest), new DlcRelinkCasualPrepConfirmRequest { Confirm = true }).Response.Code, "p3 confirm -> lock");
            _ = DrainAvailablePushes(harness1, 2);
            _ = DrainAvailablePushes(harness2, 2);
            AssertEqual(DlcRelinkModule.CodeRelinkPrepareLocked,
                CallOn<DlcEnterTargetRoomResponse>(harness3, nameof(DlcEnterTargetRoomRequest),
                    new DlcEnterTargetRoomRequest { RoomId = "relink-nonexistent", NodeId = highNodeId, WorldId = 902 }).Response.Code,
                "Quick Join blocked during PrepStageLock");

            // Active RoomStateFight (including direct HandleEnterWorld without Prep) blocks Quick Join AND AnnounceRecruit!
            AssertEqual(0, CallOn<DlcEnterWorldResponse>(harness1, nameof(DlcEnterWorldRequest), new DlcEnterWorldRequest()).Response.Code, "EnterWorld transitions room to RoomStateFight");
            _ = DrainAvailablePushes(harness2, 1);
            _ = DrainAvailablePushes(harness3, 1);
            AssertEqual(DlcRelinkModule.CodeMatchRoomInFight,
                CallOn<DlcEnterTargetRoomResponse>(harness3, nameof(DlcEnterTargetRoomRequest),
                    new DlcEnterTargetRoomRequest { RoomId = "relink-nonexistent", NodeId = highNodeId, WorldId = 902 }).Response.Code,
                "Quick Join blocked during RoomStateFight");

            DlcRoomModule.ResetAllRoomsForTests();
            _ = CallOn<DlcCreateRoomResponse>(harness1, nameof(DlcCreateRoomRequest),
                new DlcCreateRoomRequest { WorldInfoId = 902, LevelId = 9002, BornPointId = 1, IsOnline = true, AutoMatch = true });
            AssertEqual(0, CallOn<DlcEnterWorldResponse>(harness1, nameof(DlcEnterWorldRequest), new DlcEnterWorldRequest()).Response.Code, "Direct EnterWorld without Prep");
            AssertEqual(DlcRelinkModule.CodeMatchRoomInFight,
                CallOn<DlcRoomAnnounceRecruitResponse>(harness1, nameof(DlcRoomAnnounceRecruitRequest),
                    new DlcRoomAnnounceRecruitRequest { Title = "In fight", ChannelList = [(int)ChatChannelType.World], AbilityLimit = 0, SubMode = DlcRelinkModule.RoomSubModeCasual, PreferredLevelId = 9002 }).Response.Code,
                "AnnounceRecruit blocked during RoomStateFight");

            // Local Quick Join while currently in RoomStateMatch into a 2/3 RoomStateMatch room:
            // emits DlcRoomStateNotify(Normal) -> DlcRoomRemoveNotify before response, and RoomData.State=Normal + post-response DlcRoomStateNotify(Match)!
            DlcRoomModule.ResetAllRoomsForTests();
            DlcRoomModule.MatchmakingWaitTimeoutMs = 60_000;
            var host1pMatch = CallOn<DlcCreateRoomResponse>(harness1, nameof(DlcCreateRoomRequest),
                new DlcCreateRoomRequest { WorldInfoId = 902, LevelId = 9002, BornPointId = 1, IsOnline = true, AutoMatch = true }).Response.RoomData!;
            AssertEqual(0, CallOn<DlcMatchRoomResponse>(harness1, nameof(DlcMatchRoomRequest),
                new DlcMatchRoomRequest { WorldInfoId = 902, LevelId = 9002, NeedMatchCountCheck = true }).Response.Code, "Host 1/3 entered RoomStateMatch");
            _ = CallOn<DlcCreateRoomResponse>(harness2, nameof(DlcCreateRoomRequest),
                new DlcCreateRoomRequest { WorldInfoId = 902, LevelId = 9002, BornPointId = 1, IsOnline = true, AutoMatch = true });
            AssertEqual(0, CallOn<DlcMatchRoomResponse>(harness2, nameof(DlcMatchRoomRequest),
                new DlcMatchRoomRequest { WorldInfoId = 902, LevelId = 9002, NeedMatchCountCheck = true }).Response.Code, "Joiner 1/3 entered RoomStateMatch");

            var (join2of3Res, join2of3PrePushes) = CallOn<DlcEnterTargetRoomResponse>(harness2, nameof(DlcEnterTargetRoomRequest),
                new DlcEnterTargetRoomRequest { RoomId = host1pMatch.Id, WorldId = 902 });
            AssertEqual(0, join2of3Res.Code, "Matching player Quick Joined 1/3 RoomStateMatch room (becomes 2/3 still matching)");
            AssertEqual(2, join2of3PrePushes.Count, "Pre-response pushes: DlcRoomStateNotify(Normal) then DlcRoomRemoveNotify");
            AssertEqual(nameof(DlcRoomStateNotify), join2of3PrePushes[0].Name, "First pre-push closes old UiDlcRelinkMatching");
            AssertEqual(DlcRoomModule.RoomStateNormal, MessagePackSerializer.Deserialize<DlcRoomStateNotify>(join2of3PrePushes[0].Content).State, "First pre-push is RoomStateNormal");
            AssertEqual(nameof(DlcRoomRemoveNotify), join2of3PrePushes[1].Name, "Second pre-push clears old XDlcRoomModel");
            AssertEqual(DlcRoomModule.RoomStateNormal, join2of3Res.RoomData!.State, "Initial RoomData uses State=Normal so post-response Match notify opens UiDlcRelinkMatching");
            var join2of3Post = DrainAvailablePushes(harness2, 1);
            AssertEqual(DlcRoomModule.RoomStateMatch, FindPush<DlcRoomStateNotify>(join2of3Post, nameof(DlcRoomStateNotify)).State, "Post-response DlcRoomStateNotify restores RoomStateMatch on 2/3 joiner");
            _ = DrainAvailablePushes(harness1, 1); // DlcPlayerEnterNotify

            // Remote leader cancel_match unpublishes IsRecruitPublished!
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
            P2PBridge.SetConnectedForTests(true);
            P2PBridge.SetLocalIdentityForTests(lowNodeId, lowUid);
            DlcRoomModule.MatchmakingWaitTimeoutMs = 60_000;
            var hostCancelRoom = CallOn<DlcRelinkCreateRoomAndSetMatchSubModeResponse>(harness1,
                nameof(DlcRelinkCreateRoomAndSetMatchSubModeRequest),
                new DlcRelinkCreateRoomAndSetMatchSubModeRequest { SubMode = DlcRelinkModule.RoomSubModeCasual, PreferredLevelIds = [9002] });
            string cancelRoomId = FindPush<DlcRoomDataNotify>(hostCancelRoom.Pushes, nameof(DlcRoomDataNotify)).RoomData.Id;
            // Remote guest joins, becomes leader, starts match, then sends cancel_match!
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_join","from_peer":"{{highNodeId}}","from_uid":{{highUid}},"room_id":"{{cancelRoomId}}",
                 "profile":{"name":"RemoteLeader","level":80},"payload_json":"{\"ability_score\":600,\"final_ranking_id\":1}"}
                """);
            _ = DrainAvailablePushes(harness1, 1);
            AssertEqual(0, CallOn<DlcChangeLeaderResponse>(harness1, nameof(DlcChangeLeaderRequest), new DlcChangeLeaderRequest { PlayerId = highUid }).Response.Code, "Transfer leader to remote guest");
            AssertEqual(0, CallOn<DlcReadyResponse>(harness1, nameof(DlcReadyRequest), new DlcReadyRequest()).Response.Code, "Host member readies for remote leader");
            DrainOutboundCommands();
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_action","from_peer":"{{highNodeId}}","from_uid":{{highUid}},"room_id":"{{cancelRoomId}}",
                 "action":"match","payload_json":"{}"}
                """);
            _ = DrainAvailablePushes(harness1, 1); // RoomStateMatch
            AssertEqual(true, DrainOutboundCommands().Any(c => c.Value<string>("op") == "publish_relink_recruit" && c["listing"]!.Value<bool>("active")), "Remote leader match published relink_recruit");
            AssertEqual(true, DlcRoomModule.GetRoomForPlayer(uid1)!.IsRecruitPublished, "IsRecruitPublished=true during remote leader match");

            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_action","from_peer":"{{highNodeId}}","from_uid":{{highUid}},"room_id":"{{cancelRoomId}}",
                 "action":"cancel_match","payload_json":"{}"}
                """);
            _ = DrainAvailablePushes(harness1, 1); // RoomStateNormal
            var cancelUnpub = DrainOutboundCommands().Single(c => c.Value<string>("op") == "publish_relink_recruit");
            AssertEqual(false, cancelUnpub["listing"]!.Value<bool>("active"), "Remote leader cancel_match unpublished relink_recruit");
            AssertEqual(false, DlcRoomModule.GetRoomForPlayer(uid1)!.IsRecruitPublished, "Remote leader cancel_match cleared IsRecruitPublished");

            // ---- Caveat #1 (Remote P2P): Already in local room -> Quick Join remote room + re-joining same remote shadow room ----
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
            P2PBridge.SetConnectedForTests(true);
            P2PBridge.SetLocalIdentityForTests(lowNodeId, lowUid);
            const string remoteRoomId = "relink-remote-qj";
            _ = CallOn<DlcCreateRoomResponse>(harness2, nameof(DlcCreateRoomRequest),
                new DlcCreateRoomRequest { WorldInfoId = 902, LevelId = 9002, BornPointId = 1, IsOnline = true, AutoMatch = true });
            string remoteSnap = $$"""
                {"room_id":"{{remoteRoomId}}","host_peer_id":"{{highNodeId}}","world_id":902,"level_id":9013,"is_online":true,"auto_match":true,
                 "state":0,"ability_limit":0,"sub_mode":0,"preferred_level_ids":[9013],"need_match_teammate":true,
                 "leader_wire_uid":{{highUid}},"original_leader_wire_uid":{{highUid}},
                 "members":[
                    {"peer_id":"{{highNodeId}}","wire_uid":{{highUid}},"state":0,"show_state":1,"character_id":1051005,"final_ranking_id":1,"player_data":{"Id":{{highUid}},"Name":"HighHost","Level":80} },
                    {"peer_id":"{{lowNodeId}}","wire_uid":{{lowUid}},"state":0,"show_state":1,"character_id":1021005,"final_ranking_id":1,"player_data":{"Id":{{lowUid}},"Name":"RelinkTester2","Level":80} }
                 ]}
                """.Replace("\n", "").Replace("\r", "");
            DrainOutboundCommands();
            void AnswerNextRemoteJoin(string targetRoomId, string snapJson)
            {
                _ = Task.Run(() =>
                {
                    for (int i = 0; i < 200; i++)
                    {
                        if (P2PBridge.TryDequeueOutboundCommandForTests(out string cmdLine)
                            && cmdLine.Contains("\"send_relink_room_join\"", StringComparison.Ordinal))
                        {
                            P2PBridge.HandleEventLine($$"""
                                {"event":"relink_room_join_ack","from_peer":"{{highNodeId}}","from_uid":{{highUid}},
                                 "room_id":"{{targetRoomId}}","accepted":true,"code":0,"payload_json":{{Newtonsoft.Json.JsonConvert.ToString(snapJson)}}}
                                """);
                            return;
                        }
                        Thread.Sleep(5);
                    }
                });
            }

            AnswerNextRemoteJoin(remoteRoomId, remoteSnap);
            var (remoteQjRes, remoteQjPushes) = CallOn<DlcEnterTargetRoomResponse>(harness2, nameof(DlcEnterTargetRoomRequest),
                new DlcEnterTargetRoomRequest { RoomId = remoteRoomId, NodeId = highNodeId, WorldId = 902, LevelId = 9013 });
            AssertEqual(0, remoteQjRes.Code, "Remote Quick Join from existing local room succeeded");
            AssertEqual(true, remoteQjPushes.Any(p => p.Name == nameof(DlcRoomRemoveNotify)), "Remote Quick Join emitted DlcRoomRemoveNotify before response");
            AssertEqual(false, remoteQjPushes.Any(p => p.Name == nameof(DlcKickOutNotify)), "Remote Quick Join never emitted DlcKickOutNotify");

            // Re-joining the SAME remote shadow room must NOT send send_relink_room_leave or DlcRoomRemoveNotify!
            DrainOutboundCommands();
            AnswerNextRemoteJoin(remoteRoomId, remoteSnap);
            var (rejoinSameRes, rejoinSamePushes) = CallOn<DlcEnterTargetRoomResponse>(harness2, nameof(DlcEnterTargetRoomRequest),
                new DlcEnterTargetRoomRequest { RoomId = remoteRoomId, NodeId = highNodeId, WorldId = 902, LevelId = 9013 });
            AssertEqual(0, rejoinSameRes.Code, "Re-entering same remote shadow room succeeded");
            AssertEqual(false, rejoinSamePushes.Any(p => p.Name == nameof(DlcRoomRemoveNotify)), "Re-entering same remote shadow room skips DlcRoomRemoveNotify");
            AssertEqual(0, DrainOutboundCommands().Count(c => c.Value<string>("op") == "send_relink_room_leave"), "Re-entering same remote shadow room MUST NOT send send_relink_room_leave");

            // Invite format still routes directly via NodeId + RoomId without relink_recruit gossip!
            sessions.TryRemove(sKey2, out _);
            sessions.TryRemove(sKey3, out _);
            DlcRoomModule.OnP2PRelinkRoomInvite(highNodeId, highUid, "relink-inv-7", 902, DlcRelinkModule.RoomSubModeCasual, new P2PPeerProfile { Name = "HighHost" }, "{\"level_id\":9013}");
            var invPush = FindPush<NotifyChatMessage>(DrainAvailablePushes(harness1, 1), nameof(NotifyChatMessage));
            string[] invParts = invPush.Content!.Split('|');
            AssertEqual("relink-inv-7", invParts[3], "Invite content embeds RoomId");
            AssertEqual(highNodeId, invParts[6], "Invite content embeds Host NodeId");
            AssertEqual(true, DlcRoomModule.TryResolveRemoteHostTarget(invParts[3], invParts[6], out string invHost, out string invRoom)
                && invHost == highNodeId && invRoom == "relink-inv-7", "Invite routes directly via NodeId+RoomId without relink_recruit gossip");

            // ---- Board #80: OnP2PRelinkRecruitReceived tie-break only applies to 1-player rooms; lower-NodeId solo joins higher-NodeId 2-player room! ----
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
            P2PBridge.SetConnectedForTests(true);
            P2PBridge.SetLocalIdentityForTests(lowNodeId, lowUid); // lowNodeId < highNodeId!
            DlcRoomModule.MatchmakingWaitTimeoutMs = 60_000;

            var (_, lowSeekRoomDto, lowSeekCreatePushes) = DlcRoomModule.CreateRoomInternal(s2, 902, 9002, true, true, DlcRelinkModule.RoomSubModeCasual, [9002], needMatchTeammate: true);
            DlcRoomModule.FlushPushes(lowSeekCreatePushes);
            var (lowMatchRes, _) = CallOn<DlcMatchRoomResponse>(harness2, nameof(DlcMatchRoomRequest),
                new DlcMatchRoomRequest { WorldInfoId = 902, LevelId = 9002, NeedMatchCountCheck = true });
            AssertEqual(0, lowMatchRes.Code, "Lower-NodeId solo entered RoomStateMatch");
            DrainOutboundCommands();

            // Self-peer 2-player listing MUST be ignored (unconditional self-peer guard!).
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_recruit","from_peer":"{{lowNodeId}}","from_uid":{{lowUid}},"listing":{
                    "host_peer_id":"{{lowNodeId}}","room_id":"relink-self-2p","world_id":902,"sub_mode":0,
                    "preferred_levels":[9002],"member_count":2,"max_members":3,"ability_limit":0,
                    "need_match_teammate":true,"final_ranking_exact_match":false,"host_rank_id":1,"host_name":"SelfDuo",
                    "active":true,"updated_at":{{pinnedNow.ToUnixTimeSeconds()}}
                } }
                """);
            Thread.Sleep(50);
            AssertEqual(0, DrainOutboundCommands().Count(c => c.Value<string>("op") == "send_relink_room_join"), "Self-peer MemberCount>=2 listing is ignored");

            // 1-player listing from higher NodeId -> tie-break applies (lower NodeId defers, waits for higher NodeId to join).
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_recruit","from_peer":"{{highNodeId}}","from_uid":{{highUid}},"listing":{
                    "host_peer_id":"{{highNodeId}}","room_id":"relink-high-1p","world_id":902,"sub_mode":0,
                    "preferred_levels":[9002],"member_count":1,"max_members":3,"ability_limit":0,
                    "need_match_teammate":true,"final_ranking_exact_match":false,"host_rank_id":1,"host_name":"HighSolo",
                    "active":true,"updated_at":{{pinnedNow.ToUnixTimeSeconds()}}
                } }
                """);
            Thread.Sleep(50);
            AssertEqual(0, DrainOutboundCommands().Count(c => c.Value<string>("op") == "send_relink_room_join"), "Lower-NodeId solo still defers to higher-NodeId 1-player listing");
            AssertEqual(lowSeekRoomDto.Id, DlcRoomModule.GetRoomForPlayer(uid2)!.RoomId, "Lower-NodeId solo remains in own room after 1-player listing");

            // 2-player listing from higher NodeId -> tie-break bypassed, lower-NodeId solo MUST join the 2-player room!
            // 3/3 match completion MUST send DlcMatchNotify BEFORE DlcRoomRemoveNotify + DlcRoomDataNotify so client IsMatching()==true closes UiDlcRelinkMatching cleanly!
            const string high2pRoomId = "relink-high-2p";
            string high2pSnap = $$"""
                {"room_id":"{{high2pRoomId}}","host_peer_id":"{{highNodeId}}","world_id":902,"level_id":9002,"is_online":true,"auto_match":true,
                 "state":5,"ability_limit":0,"sub_mode":0,"preferred_level_ids":[9002],"need_match_teammate":true,
                 "leader_wire_uid":{{highUid}},"original_leader_wire_uid":{{highUid}},
                 "members":[
                    {"peer_id":"{{highNodeId}}","wire_uid":{{highUid}},"state":0,"show_state":1,"character_id":1051005,"final_ranking_id":1,"player_data":{"Id":{{highUid}},"Name":"HighHost","Level":80} },
                    {"peer_id":"{{lowNodeId}}","wire_uid":{{lowUid}},"state":1,"show_state":1,"character_id":1021005,"final_ranking_id":1,"player_data":{"Id":{{lowUid}},"Name":"RelinkTester2","Level":80} }
                 ]}
                """.Replace("\n", "").Replace("\r", "");
            AnswerNextRemoteJoin(high2pRoomId, high2pSnap);
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_recruit","from_peer":"{{highNodeId}}","from_uid":{{highUid}},"listing":{
                    "host_peer_id":"{{highNodeId}}","room_id":"{{high2pRoomId}}","world_id":902,"sub_mode":0,
                    "preferred_levels":[9002],"member_count":2,"max_members":3,"ability_limit":0,
                    "need_match_teammate":true,"final_ranking_exact_match":false,"host_rank_id":1,"host_name":"HighDuo",
                    "active":true,"updated_at":{{pinnedNow.ToUnixTimeSeconds()}}
                } }
                """);
            var autoJoinPushes = DrainAvailablePushes(harness2, 3); // DlcMatchNotify -> DlcRoomRemoveNotify -> DlcRoomDataNotify
            AssertEqual(nameof(DlcMatchNotify), autoJoinPushes[0].Name, "3/3 auto-join sends DlcMatchNotify FIRST while IsMatching()==true");
            AssertEqual(0, MessagePackSerializer.Deserialize<DlcMatchNotify>(autoJoinPushes[0].Content).Code, "3/3 auto-join DlcMatchNotify Code=0");
            AssertEqual(nameof(DlcRoomRemoveNotify), autoJoinPushes[1].Name, "3/3 auto-join sends DlcRoomRemoveNotify second");
            AssertEqual(nameof(DlcRoomDataNotify), autoJoinPushes[2].Name, "3/3 auto-join sends DlcRoomDataNotify third");
            AssertEqual(high2pRoomId, MessagePackSerializer.Deserialize<DlcRoomDataNotify>(autoJoinPushes[2].Content).RoomData.Id, "Lower-NodeId solo auto-joined higher-NodeId 2-player room");

            // 2/3 still-matching auto-join (higher-NodeId solo joining lower-NodeId 1-player room):
            // omits DlcMatchNotify, sends DlcRoomStateNotify(Normal) -> DlcRoomRemoveNotify -> DlcRoomDataNotify(State=Normal) -> DlcRoomStateNotify(Match)!
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
            P2PBridge.SetConnectedForTests(true);
            P2PBridge.SetLocalIdentityForTests(highNodeId, highUid); // highNodeId > lowNodeId!
            DlcRoomModule.MatchmakingWaitTimeoutMs = 60_000;
            var (_, _, highSeekPushes) = DlcRoomModule.CreateRoomInternal(s2, 902, 9002, true, true, DlcRelinkModule.RoomSubModeCasual, [9002], needMatchTeammate: true);
            DlcRoomModule.FlushPushes(highSeekPushes);
            AssertEqual(0, CallOn<DlcMatchRoomResponse>(harness2, nameof(DlcMatchRoomRequest),
                new DlcMatchRoomRequest { WorldInfoId = 902, LevelId = 9002, NeedMatchCountCheck = true }).Response.Code, "Higher-NodeId solo entered RoomStateMatch");
            DrainOutboundCommands();
            const string low1pRoomId = "relink-low-1p";
            string low1pStillMatchSnap = $$"""
                {"room_id":"{{low1pRoomId}}","host_peer_id":"{{lowNodeId}}","world_id":902,"level_id":9002,"is_online":true,"auto_match":true,
                 "state":1,"ability_limit":0,"sub_mode":0,"preferred_level_ids":[9002],"need_match_teammate":true,
                 "leader_wire_uid":{{lowUid}},"original_leader_wire_uid":{{lowUid}},
                 "members":[
                    {"peer_id":"{{lowNodeId}}","wire_uid":{{lowUid}},"state":0,"show_state":1,"character_id":1051005,"final_ranking_id":1,"player_data":{"Id":{{lowUid}},"Name":"LowHost","Level":80} },
                    {"peer_id":"{{highNodeId}}","wire_uid":{{highUid}},"state":1,"show_state":1,"character_id":1021005,"final_ranking_id":1,"player_data":{"Id":{{highUid}},"Name":"RelinkTester2","Level":80} }
                 ]}
                """.Replace("\n", "").Replace("\r", "");
            _ = Task.Run(() =>
            {
                for (int i = 0; i < 200; i++)
                {
                    if (P2PBridge.TryDequeueOutboundCommandForTests(out string cmdLine)
                        && cmdLine.Contains("\"send_relink_room_join\"", StringComparison.Ordinal))
                    {
                        P2PBridge.HandleEventLine($$"""
                            {"event":"relink_room_join_ack","from_peer":"{{lowNodeId}}","from_uid":{{lowUid}},
                             "room_id":"{{low1pRoomId}}","accepted":true,"code":0,"payload_json":{{Newtonsoft.Json.JsonConvert.ToString(low1pStillMatchSnap)}}}
                            """);
                        return;
                    }
                    Thread.Sleep(5);
                }
            });
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_recruit","from_peer":"{{lowNodeId}}","from_uid":{{lowUid}},"listing":{
                    "host_peer_id":"{{lowNodeId}}","room_id":"{{low1pRoomId}}","world_id":902,"sub_mode":0,
                    "preferred_levels":[9002],"member_count":1,"max_members":3,"ability_limit":0,
                    "need_match_teammate":true,"final_ranking_exact_match":false,"host_rank_id":1,"host_name":"LowHost",
                    "active":true,"updated_at":{{pinnedNow.ToUnixTimeSeconds()}}
                } }
                """);
            var stillMatchPushes = DrainAvailablePushes(harness2, 4); // State(Normal) -> Remove -> RoomData(State=Normal) -> State(Match)
            AssertEqual(false, stillMatchPushes.Any(p => p.Name == nameof(DlcMatchNotify)), "2/3 still-matching auto-join omits DlcMatchNotify");
            AssertEqual(nameof(DlcRoomStateNotify), stillMatchPushes[0].Name, "2/3 auto-join closes old match UI first");
            AssertEqual(DlcRoomModule.RoomStateNormal, MessagePackSerializer.Deserialize<DlcRoomStateNotify>(stillMatchPushes[0].Content).State, "2/3 auto-join push[0] = Normal");
            AssertEqual(nameof(DlcRoomRemoveNotify), stillMatchPushes[1].Name, "2/3 auto-join push[1] = DlcRoomRemoveNotify");
            AssertEqual(nameof(DlcRoomDataNotify), stillMatchPushes[2].Name, "2/3 auto-join push[2] = DlcRoomDataNotify");
            AssertEqual(DlcRoomModule.RoomStateNormal, MessagePackSerializer.Deserialize<DlcRoomDataNotify>(stillMatchPushes[2].Content).RoomData.State, "2/3 auto-join RoomData.State = Normal");
            AssertEqual(nameof(DlcRoomStateNotify), stillMatchPushes[3].Name, "2/3 auto-join push[3] = DlcRoomStateNotify");
            AssertEqual(DlcRoomModule.RoomStateMatch, MessagePackSerializer.Deserialize<DlcRoomStateNotify>(stillMatchPushes[3].Content).State, "2/3 auto-join push[3] restores RoomStateMatch");

            // ---- 3-Player Hosted P2P Room, Snapshot Budget, Lobby Ready/CancelReady Push & Battle Prep Confirm Regression ----
            // 1. Host created BEFORE P2P connected: OnP2PReady + ResolveWireUidForMemberLocked refresh Host WireUid to SyntheticUid
            //    so Host's local DB UID never leaks onto the wire and collides with Guest's identical local DB UID.
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
            var (_, preP2PRoomDto, preP2PPushes) = DlcRoomModule.CreateRoomInternal(s1, 902, 9002, true, true, DlcRelinkModule.RoomSubModeCasual, [9002], needMatchTeammate: false);
            DlcRoomModule.FlushPushes(preP2PPushes);
            const string host3pNode = "1111111111111111111111111111111111111111111111111111111111111111";
            const string guest2Node = "2222222222222222222222222222222222222222222222222222222222222222";
            const string guest3Node = "3333333333333333333333333333333333333333333333333333333333333333";
            const uint host3pUid = 0x51000001u;
            const uint guest2Uid = 0x51000002u;
            const uint guest3Uid = 0x51000003u;
            P2PBridge.SetConnectedForTests(true);
            P2PBridge.SetLocalIdentityForTests(host3pNode, host3pUid);
            DlcRoomModule.OnP2PReady();
            var hosted3p = DlcRoomModule.GetRoomForPlayer(uid1)!;
            AssertEqual(host3pUid, DlcRoomModule.ResolveWireUidForMemberLocked(hosted3p, uid1), "Host local member WireUid updated from DB UID to SyntheticUid after OnP2PReady");

            // 2. Build realistic heavy WorldNpcData payloads (full 6 equips with attribute slots & second factors + talent trees)
            //    and verify 3-player Host -> Guest 2 + Guest 3 join keeps snapshots within SafeMaxRelinkWirePayloadBytes.
            static DlcRoomPlayerData BuildHeavyPlayerDto(long id, string name, int charId, int factorCount)
            {
                var equips = new Dictionary<int, DlcRelinkEquipData>();
                for (int slot = 1; slot <= 6; slot++)
                {
                    var eq = new DlcRelinkEquipData
                    {
                        Uid = id * 100 + slot,
                        TemplateId = 1000 + slot,
                        EquipAbility = 1500,
                        MainFactors =
                        [
                            new DlcRelinkEquipAttribute
                            {
                                FactorId = 100 + slot,
                                Level = 5,
                                EquipTemplate = 1000 + slot,
                                IsActive = true,
                                SecondFactors = Enumerable.Range(1, factorCount).Select(k => new DlcRelinkEquipAttribute
                                {
                                    FactorId = 2000 + k,
                                    Level = 3,
                                    EquipTemplate = 1000 + slot,
                                    IsActive = true
                                }).ToList()
                            }
                        ]
                    };
                    for (int aSlot = 1; aSlot <= 4; aSlot++)
                    {
                        eq.AttributeSlots[aSlot] = new DlcRelinkEquipAttributeSlot
                        {
                            Attributes = Enumerable.Range(1, factorCount).Select(k => new DlcRelinkEquipAttribute
                            {
                                FactorId = 3000 + aSlot * 100 + k,
                                Level = 4,
                                EquipTemplate = 1000 + slot,
                                IsActive = true,
                                SecondFactors =
                                [
                                    new DlcRelinkEquipAttribute { FactorId = 4000 + k, Level = 2, IsActive = true }
                                ]
                            }).ToList()
                        };
                    }
                    equips[slot] = eq;
                }
                var tree = new DlcRelinkTalentTreeData { TreeId = 1, UsedTalentPoints = 45 };
                for (int t = 1; t <= 9; t++)
                {
                    tree.Talents[t] = new DlcRelinkTalentData
                    {
                        TalentId = t,
                        Level = 5,
                        State = 1,
                        UsedPoints = 5,
                        PaidCostBitmap = [0xFF, 0xFF]
                    };
                }
                return new DlcRoomPlayerData
                {
                    Id = id,
                    Name = name,
                    Level = 120,
                    WorldNpcData = new DlcRoomWorldNpcData
                    {
                        Id = charId,
                        Level = 80,
                        Character = new DlcRoomCharacterBrief { Id = charId, StyleType = 1, Exp = 99999 },
                        RelinkEquips = equips,
                        RelinkEquLevel = 9000,
                        RelinkTalentScore = 3000,
                        TalentTreeData = tree,
                        FinalRankingId = 3,
                        FinalRankingScore = 2500
                    }
                };
            }

            DrainOutboundCommands();
            string guest2JoinJson = Newtonsoft.Json.JsonConvert.SerializeObject(new DlcRoomModule.P2PRelinkRoomJoinPayload
            {
                AbilityScore = 12000,
                FinalRankingId = 3,
                PlayerData = BuildHeavyPlayerDto(guest2Uid, "GuestTwo", 1021005, factorCount: 4)
            });
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_join","from_peer":"{{guest2Node}}","from_uid":{{guest2Uid}},"room_id":"{{preP2PRoomDto.Id}}",
                 "profile":{"name":"GuestTwo","level":120},"payload_json":{{Newtonsoft.Json.JsonConvert.ToString(guest2JoinJson)}}}
                """);
            _ = DrainAvailablePushes(harness1, 1); // Host sees Guest 2 enter
            var join2Cmds = DrainOutboundCommands();
            var join2Ack = join2Cmds.Single(c => c.Value<string>("op") == "send_relink_room_join_ack" && c.Value<string>("peer_id") == guest2Node);
            AssertEqual(true, join2Ack.Value<bool>("accepted"), "Host accepted Guest 2");
            string guest2InitialSnapJson = join2Ack.Value<string>("payload_json")!;
            AssertEqual(true, System.Text.Encoding.UTF8.GetByteCount(guest2InitialSnapJson) <= DlcRoomModule.SafeMaxRelinkWirePayloadBytes, "2-player JoinAck fits within safe wire budget");

            // Guest 3 joins Host's room (now 3/3 with heavy WorldNpcData!):
            // Host sends JoinAck to Guest 3 AND send_relink_room_state (with strictly higher seq) to Guest 2!
            string guest3JoinJson = Newtonsoft.Json.JsonConvert.SerializeObject(new DlcRoomModule.P2PRelinkRoomJoinPayload
            {
                AbilityScore = 12000,
                FinalRankingId = 3,
                PlayerData = BuildHeavyPlayerDto(guest3Uid, "GuestThree", 1051005, factorCount: 4)
            });
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_join","from_peer":"{{guest3Node}}","from_uid":{{guest3Uid}},"room_id":"{{preP2PRoomDto.Id}}",
                 "profile":{"name":"GuestThree","level":120},"payload_json":{{Newtonsoft.Json.JsonConvert.ToString(guest3JoinJson)}}}
                """);
            _ = DrainAvailablePushes(harness1, 1); // Host sees Guest 3 enter
            var join3Cmds = DrainOutboundCommands();
            var join3Ack = join3Cmds.Single(c => c.Value<string>("op") == "send_relink_room_join_ack" && c.Value<string>("peer_id") == guest3Node);
            AssertEqual(true, join3Ack.Value<bool>("accepted"), "Host accepted Guest 3");
            string guest3AckJson = join3Ack.Value<string>("payload_json")!;
            AssertEqual(true, System.Text.Encoding.UTF8.GetByteCount(guest3AckJson) <= DlcRoomModule.SafeMaxRelinkWirePayloadBytes, "3-player heavy JoinAck compacted within safe wire budget");
            var stateToGuest2 = join3Cmds.Single(c => c.Value<string>("op") == "send_relink_room_state" && c.Value<string>("peer_id") == guest2Node);
            string stateToGuest2Json = stateToGuest2.Value<string>("payload_json")!;
            long stateToGuest2Seq = stateToGuest2.Value<long>("seq");
            AssertEqual(true, System.Text.Encoding.UTF8.GetByteCount(stateToGuest2Json) <= DlcRoomModule.SafeMaxRelinkWirePayloadBytes, "3-player heavy RelinkRoomState to Guest 2 fits within safe wire budget");
            AssertEqual(true, hosted3p.Members.Single(m => m.PlayerId == guest2Uid).RemotePlayerData!.WorldNpcData.RelinkEquips[1].AttributeSlots.Count == 4, "Snapshot compaction did not mutate Host's stored RemotePlayerData");
            // Verify extreme oversized snapshot (>100KB raw) also compacts below 60,000 bytes!
            var hugeSnap = new DlcRoomModule.P2PRelinkRoomSnapshotWire
            {
                RoomId = preP2PRoomDto.Id,
                HostPeerId = host3pNode,
                WorldId = 902,
                LevelId = 9002,
                LeaderWireUid = host3pUid,
                OriginalLeaderWireUid = host3pUid,
                Members =
                [
                    new DlcRoomModule.P2PRelinkRoomMemberWire { PeerId = host3pNode, WireUid = host3pUid, CharacterId = 1021005, PlayerData = BuildHeavyPlayerDto(host3pUid, "H", 1021005, factorCount: 18) },
                    new DlcRoomModule.P2PRelinkRoomMemberWire { PeerId = guest2Node, WireUid = guest2Uid, CharacterId = 1021005, PlayerData = BuildHeavyPlayerDto(guest2Uid, "G2", 1021005, factorCount: 18) },
                    new DlcRoomModule.P2PRelinkRoomMemberWire { PeerId = guest3Node, WireUid = guest3Uid, CharacterId = 1051005, PlayerData = BuildHeavyPlayerDto(guest3Uid, "G3", 1051005, factorCount: 18) }
                ]
            };
            string compactedHuge = DlcRoomModule.SerializeSnapshotWithinBudget(hugeSnap);
            AssertEqual(true, System.Text.Encoding.UTF8.GetByteCount(compactedHuge) <= DlcRoomModule.SafeMaxRelinkWirePayloadBytes, "Extreme >100KB 3-player snapshot compacted below 60,000 bytes");

            // 3. Now simulate Guest 2's perspective receiving Guest 3's join state + Lobby Ready + CancelReady Push + Battle Prep Confirm!
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
            P2PBridge.SetConnectedForTests(true);
            P2PBridge.SetLocalIdentityForTests(guest2Node, guest2Uid);

            // Guest 2 joins Host's room from join2Ack snapshot (2 players: Host + Guest 2).
            _ = Task.Run(() =>
            {
                for (int i = 0; i < 200; i++)
                {
                    if (P2PBridge.TryDequeueOutboundCommandForTests(out string cmdLine)
                        && cmdLine.Contains("\"send_relink_room_join\"", StringComparison.Ordinal))
                    {
                        P2PBridge.HandleEventLine($$"""
                            {"event":"relink_room_join_ack","from_peer":"{{host3pNode}}","from_uid":{{host3pUid}},
                             "room_id":"{{preP2PRoomDto.Id}}","accepted":true,"code":0,"payload_json":{{Newtonsoft.Json.JsonConvert.ToString(guest2InitialSnapJson)}}}
                            """);
                        return;
                    }
                    Thread.Sleep(5);
                }
            });
            var (g2JoinRes, g2JoinPushes) = CallOn<DlcEnterTargetRoomResponse>(harness2, nameof(DlcEnterTargetRoomRequest),
                new DlcEnterTargetRoomRequest { RoomId = preP2PRoomDto.Id, NodeId = host3pNode, WorldId = 902, LevelId = 9002 });
            AssertEqual(0, g2JoinRes.Code, "Guest 2 joined Host's room");
            AssertEqual(2, g2JoinRes.RoomData!.PlayerDataList.Count, "Guest 2 sees 2 players initially");
            AssertEqual(false, g2JoinPushes.Any(p => p.Name == nameof(DlcKickOutNotify)), "Guest 2 not kicked on join");
            DrainOutboundCommands();

            // Guest 2 receives Host's 3-player RelinkRoomState when Guest 3 joins -> Guest 2 MUST stay in room and see Guest 3!
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_state","from_peer":"{{host3pNode}}","from_uid":{{host3pUid}},"room_id":"{{preP2PRoomDto.Id}}",
                 "seq":{{stateToGuest2Seq}},"is_delta":false,"payload_json":{{Newtonsoft.Json.JsonConvert.ToString(stateToGuest2Json)}}}
                """);
            var g2After3rdPushes = DrainAvailablePushes(harness2, 2); // DlcPlayerEnterNotify(Guest3) + DlcPlayerSyncInfoNotify
            AssertEqual(false, g2After3rdPushes.Any(p => p.Name == nameof(DlcKickOutNotify)), "Guest 2 NOT kicked when Guest 3 joins");
            var g3Enter = FindPush<DlcPlayerEnterNotify>(g2After3rdPushes, nameof(DlcPlayerEnterNotify));
            AssertEqual((long)guest3Uid, g3Enter.PlayerData.Id, "Guest 2 received DlcPlayerEnterNotify for Guest 3");
            var g2Sync3 = FindPush<DlcPlayerSyncInfoNotify>(g2After3rdPushes, nameof(DlcPlayerSyncInfoNotify));
            AssertEqual(3, g2Sync3.PlayerInfoList.Count, "Guest 2 synced all 3 players");
            AssertEqual(3, DlcRoomModule.GetRoomForPlayer(uid2)!.Members.Count, "Guest 2 shadow room retains all 3 members");

            // 4. Lobby Ready (DlcReadyRequest) + CancelReady (client Packet.Push via XNetwork.Send!) + AddLike (client Packet.Push) on Guest 2's hosted joined room!
            var (g2ReadyRes, g2ReadyPushes) = CallOn<DlcReadyResponse>(harness2, nameof(DlcReadyRequest), new DlcReadyRequest());
            AssertEqual(0, g2ReadyRes.Code, "Guest 2 DlcReadyRequest succeeded in hosted joined room");
            var g2ReadySync = FindPush<DlcPlayerSyncInfoNotify>(g2ReadyPushes, nameof(DlcPlayerSyncInfoNotify));
            AssertEqual(DlcRoomModule.PlayerStateReady, g2ReadySync.PlayerInfoList.Single(p => p.Id == uid2).State, "Guest 2 immediately sees own PlayerStateReady");
            var readyCmd = DrainOutboundCommands().Single(c => c.Value<string>("op") == "send_relink_room_action");
            AssertEqual("ready", readyCmd.Value<string>("action"), "Guest 2 forwarded ready action to Host");

            // CancelReady sent as Packet.Push (matching 7.0 xdlcroomagency.lua:819 XNetwork.Send(DlcCancelReadyRequest, {}))!
            bool cancelPushHandled = DlcRoomModule.TryHandleClientPush(s2, new Packet.Push
            {
                Name = nameof(DlcCancelReadyRequest),
                Content = MessagePackSerializer.Serialize(new DlcCancelReadyRequest())
            });
            AssertEqual(true, cancelPushHandled, "DlcCancelReadyRequest client Push handled by DlcRoomModule.TryHandleClientPush");
            var g2CancelSync = FindPush<DlcPlayerSyncInfoNotify>(DrainAvailablePushes(harness2, 1), nameof(DlcPlayerSyncInfoNotify));
            AssertEqual(DlcRoomModule.PlayerStateNormal, g2CancelSync.PlayerInfoList.Single(p => p.Id == uid2).State, "Guest 2 CancelReady Push immediately cleared PlayerStateReady");
            var cancelCmd = DrainOutboundCommands().Single(c => c.Value<string>("op") == "send_relink_room_action");
            AssertEqual("cancel_ready", cancelCmd.Value<string>("action"), "Guest 2 forwarded cancel_ready action to Host");

            // AddLike sent as Packet.Push (matching 7.0 xdlcroomagency.lua:717 XNetwork.Send(DlcAddLikeRequest, ...))!
            bool addLikePushHandled = DlcRoomModule.TryHandleClientPush(s2, new Packet.Push
            {
                Name = nameof(DlcAddLikeRequest),
                Content = MessagePackSerializer.Serialize(new DlcAddLikeRequest { PlayerId = guest3Uid })
            });
            AssertEqual(true, addLikePushHandled, "DlcAddLikeRequest client Push handled by DlcRoomModule.TryHandleClientPush");
            var addLikeCmd = DrainOutboundCommands().Single(c => c.Value<string>("op") == "send_relink_room_action");
            AssertEqual("add_like", addLikeCmd.Value<string>("action"), "Guest 2 forwarded add_like action to Host");

            // 5. Match -> Prep transition + Battle Prep Ready/Confirm with +120s Host-vs-Guest clock skew!
            //    First enter RoomStateMatch on Guest 2, then transition RoomStateMatch -> MatchSucceed + PrepStagePrep
            //    so we verify DlcMatchNotify arrives BEFORE DlcRoomStateNotify(MatchSucceed) AND LockTime rebasing!
            long skewedHostNow = pinnedNow.ToUnixTimeSeconds() - 120;
            var prepEnterSnap = Newtonsoft.Json.JsonConvert.DeserializeObject<DlcRoomModule.P2PRelinkRoomSnapshotWire>(stateToGuest2Json)!;
            prepEnterSnap.State = DlcRoomModule.RoomStateMatch;
            prepEnterSnap.StateSeq = stateToGuest2Seq + 1;
            string matchStartSnapJson = Newtonsoft.Json.JsonConvert.SerializeObject(prepEnterSnap);
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_state","from_peer":"{{host3pNode}}","from_uid":{{host3pUid}},"room_id":"{{preP2PRoomDto.Id}}",
                 "seq":{{stateToGuest2Seq + 1}},"is_delta":false,"payload_json":{{Newtonsoft.Json.JsonConvert.ToString(matchStartSnapJson)}}}
                """);
            _ = DrainAvailablePushes(harness2, 2); // Sync + State(Match)

            prepEnterSnap.State = DlcRoomModule.RoomStateMatchSucceed;
            prepEnterSnap.PrepStage = DlcRelinkModule.PrepStagePrep;
            prepEnterSnap.HostNowUnix = skewedHostNow;
            prepEnterSnap.PrepStartTime = skewedHostNow;
            prepEnterSnap.LockTime = skewedHostNow + 25;
            prepEnterSnap.PrepEndTime = skewedHostNow + 30;
            prepEnterSnap.StateSeq = stateToGuest2Seq + 2;
            string prepEnterSnapJson = Newtonsoft.Json.JsonConvert.SerializeObject(prepEnterSnap);
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_state","from_peer":"{{host3pNode}}","from_uid":{{host3pUid}},"room_id":"{{preP2PRoomDto.Id}}",
                 "seq":{{stateToGuest2Seq + 2}},"is_delta":false,"payload_json":{{Newtonsoft.Json.JsonConvert.ToString(prepEnterSnapJson)}}}
                """);
            var g2PrepEnterPushes = DrainAvailablePushes(harness2, 4); // Sync + DlcMatchNotify + State(MatchSucceed) + CasualEnterPrep
            int g2MatchNotifyIdx = g2PrepEnterPushes.FindIndex(p => p.Name == nameof(DlcMatchNotify));
            int g2MatchSucceedStateIdx = g2PrepEnterPushes.FindIndex(p => p.Name == nameof(DlcRoomStateNotify));
            AssertEqual(true, g2MatchNotifyIdx >= 0 && g2MatchSucceedStateIdx > g2MatchNotifyIdx, "Guest 2 received DlcMatchNotify BEFORE DlcRoomStateNotify(MatchSucceed) on Match->Prep transition");
            var g2EnterPrep = FindPush<NotifyDlcRelinkCasualEnterPrep>(g2PrepEnterPushes, nameof(NotifyDlcRelinkCasualEnterPrep));
            AssertEqual(pinnedNow.ToUnixTimeSeconds() + 25, g2EnterPrep.LockTime, "Guest rebased skewed Host LockTime onto Guest clock");
            AssertEqual(pinnedNow.ToUnixTimeSeconds() + 30, g2EnterPrep.PrepEndTime, "Guest rebased skewed Host PrepEndTime onto Guest clock");

            // Guest 2 clicks Battle Ready (DlcRelinkCasualPrepConfirmRequest { Confirm = true }) -> succeeds despite clock skew & immediately emits ConfirmChange!
            var (g2PrepConfirmRes, g2PrepConfirmPushes) = CallOn<DlcRelinkCasualPrepConfirmResponse>(harness2,
                nameof(DlcRelinkCasualPrepConfirmRequest),
                new DlcRelinkCasualPrepConfirmRequest { Confirm = true });
            AssertEqual(0, g2PrepConfirmRes.Code, "Guest 2 CasualPrepConfirm(true) succeeded in hosted joined room");
            var g2ConfirmPush = FindPush<NotifyDlcRelinkCasualPrepConfirmChange>(g2PrepConfirmPushes, nameof(NotifyDlcRelinkCasualPrepConfirmChange));
            AssertEqual(true, g2ConfirmPush.ConfirmedPlayerIds.Contains(uid2), "Guest 2 immediately received ConfirmedPlayerIds containing local playerId before Response");
            var prepConfirmCmd = DrainOutboundCommands().Single(c => c.Value<string>("op") == "send_relink_room_action");
            AssertEqual("prep_confirm", prepConfirmCmd.Value<string>("action"), "Guest 2 forwarded prep_confirm action to Host");

            // Host sends PrepLock after all 3 players confirm -> Guest 2 receives ConfirmChange(all 3) + CasualPrepLock!
            prepEnterSnap.PrepStage = DlcRelinkModule.PrepStageLock;
            prepEnterSnap.ConfirmedWireUids = [host3pUid, guest2Uid, guest3Uid];
            prepEnterSnap.LockTime = skewedHostNow + 5;
            prepEnterSnap.PrepEndTime = skewedHostNow + 10;
            prepEnterSnap.StateSeq = stateToGuest2Seq + 3;
            string prepLockSnapJson = Newtonsoft.Json.JsonConvert.SerializeObject(prepEnterSnap);
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_state","from_peer":"{{host3pNode}}","from_uid":{{host3pUid}},"room_id":"{{preP2PRoomDto.Id}}",
                 "seq":{{stateToGuest2Seq + 3}},"is_delta":false,"payload_json":{{Newtonsoft.Json.JsonConvert.ToString(prepLockSnapJson)}}}
                """);
            var g2LockPushes = DrainAvailablePushes(harness2, 3); // Sync + ConfirmChange + CasualPrepLock
            var g2AllConfirmed = FindPush<NotifyDlcRelinkCasualPrepConfirmChange>(g2LockPushes, nameof(NotifyDlcRelinkCasualPrepConfirmChange));
            AssertEqual(3, g2AllConfirmed.ConfirmedPlayerIds.Count, "Guest 2 sees all 3 players confirmed");
            AssertEqual(true, g2AllConfirmed.ConfirmedPlayerIds.Contains(uid2), "Guest 2 local playerId mapped in ConfirmedPlayerIds");
            AssertEqual(true, g2AllConfirmed.ConfirmedPlayerIds.Contains(host3pUid), "Host WireUid present in ConfirmedPlayerIds");
            AssertEqual(true, g2AllConfirmed.ConfirmedPlayerIds.Contains(guest3Uid), "Guest 3 WireUid present in ConfirmedPlayerIds");
            _ = FindPush<NotifyDlcRelinkCasualPrepLock>(g2LockPushes, nameof(NotifyDlcRelinkCasualPrepLock));

            // 6. Local disconnect dissolution on Guest 2 sends best-effort send_relink_room_leave to Host (preventing ghost member on Host)!
            DrainOutboundCommands();
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_peer_disconnected","room_id":"{{preP2PRoomDto.Id}}","peer_id":"{{host3pNode}}","uid":{{host3pUid}},"reason":"ping_timeout"}
                """);
            var dcKickPush = FindPush<DlcKickOutNotify>(DrainAvailablePushes(harness2, 1), nameof(DlcKickOutNotify));
            AssertEqual(true, dcKickPush.Code > 0, "Guest 2 notified on host ping timeout");
            var dcLeaveCmd = DrainOutboundCommands().Single(c => c.Value<string>("op") == "send_relink_room_leave");
            AssertEqual(host3pNode, dcLeaveCmd.Value<string>("peer_id"), "Guest 2 local disconnect sends best-effort send_relink_room_leave to Host");
            AssertEqual(preP2PRoomDto.Id, dcLeaveCmd.Value<string>("room_id"), "Best-effort leave targets the dissolved room");

            // 7. Missing-local-member snapshot dissolves shadow room cleanly with DlcKickOutNotify (no malformed DlcPlayerLeaveNotify([localPlayerId]))!
            _ = Task.Run(() =>
            {
                for (int i = 0; i < 200; i++)
                {
                    if (P2PBridge.TryDequeueOutboundCommandForTests(out string cmdLine)
                        && cmdLine.Contains("\"send_relink_room_join\"", StringComparison.Ordinal))
                    {
                        P2PBridge.HandleEventLine($$"""
                            {"event":"relink_room_join_ack","from_peer":"{{host3pNode}}","from_uid":{{host3pUid}},
                             "room_id":"{{preP2PRoomDto.Id}}","accepted":true,"code":0,"payload_json":{{Newtonsoft.Json.JsonConvert.ToString(guest2InitialSnapJson)}}}
                            """);
                        return;
                    }
                    Thread.Sleep(5);
                }
            });
            AssertEqual(0, CallOn<DlcEnterTargetRoomResponse>(harness2, nameof(DlcEnterTargetRoomRequest),
                new DlcEnterTargetRoomRequest { RoomId = preP2PRoomDto.Id, NodeId = host3pNode, WorldId = 902, LevelId = 9002 }).Response.Code, "Guest 2 re-joined for missing-member dissolution test");
            DrainOutboundCommands();
            var missingSelfSnap = Newtonsoft.Json.JsonConvert.DeserializeObject<DlcRoomModule.P2PRelinkRoomSnapshotWire>(guest2InitialSnapJson)!;
            missingSelfSnap.Members.RemoveAll(m => string.Equals(m.PeerId, guest2Node, StringComparison.OrdinalIgnoreCase));
            missingSelfSnap.StateSeq = stateToGuest2Seq + 10;
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_state","from_peer":"{{host3pNode}}","from_uid":{{host3pUid}},"room_id":"{{preP2PRoomDto.Id}}",
                 "seq":{{stateToGuest2Seq + 10}},"is_delta":false,"payload_json":{{Newtonsoft.Json.JsonConvert.ToString(Newtonsoft.Json.JsonConvert.SerializeObject(missingSelfSnap))}}}
                """);
            var missingSelfPushes = DrainAvailablePushes(harness2, 1);
            AssertEqual(nameof(DlcKickOutNotify), missingSelfPushes[0].Name, "Missing-local-member snapshot emits DlcKickOutNotify");
            AssertEqual(true, DlcRoomModule.GetRoomForPlayer(uid2) is null, "Shadow room dissolved when local player removed from Host snapshot");

            // 8. Host rejection reconciliation: invalid guest 'ready' while Host is in RoomStateMatch emits targeted send_relink_room_state!
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
            P2PBridge.SetConnectedForTests(true);
            P2PBridge.SetLocalIdentityForTests(host3pNode, host3pUid);
            var (reconcileRoom, reconcileRoomDto, reconcilePushes) = DlcRoomModule.CreateRoomInternal(s1, 902, 9002, true, true, DlcRelinkModule.RoomSubModeCasual, [9002], needMatchTeammate: true);
            DlcRoomModule.FlushPushes(reconcilePushes);
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_join","from_peer":"{{guest2Node}}","from_uid":{{guest2Uid}},"room_id":"{{reconcileRoomDto.Id}}",
                 "profile":{"name":"GuestTwo","level":120},"payload_json":"{}"}
                """);
            _ = DrainAvailablePushes(harness1, 1);
            reconcileRoom.State = DlcRoomModule.RoomStateMatch;
            DrainOutboundCommands();
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_action","from_peer":"{{guest2Node}}","from_uid":{{guest2Uid}},"room_id":"{{reconcileRoomDto.Id}}","action":"ready","payload_json":"{}"}
                """);
            var reconcileStateCmd = DrainOutboundCommands().Single(c => c.Value<string>("op") == "send_relink_room_state");
            AssertEqual(guest2Node, reconcileStateCmd.Value<string>("peer_id"), "Rejected ready sends targeted authoritative state back to offending guest");
            var reconcileSnap = Newtonsoft.Json.JsonConvert.DeserializeObject<DlcRoomModule.P2PRelinkRoomSnapshotWire>(reconcileStateCmd.Value<string>("payload_json")!)!;
            AssertEqual(DlcRoomModule.PlayerStateNormal, reconcileSnap.Members.Single(m => m.PeerId == guest2Node).State, "Reconciliation snapshot keeps rejected guest at PlayerStateNormal");

            // 9. Rank & Name Sync Regressions:
            //    (a) Join with empty PlayerData.Name + final_ranking_id=0 falls back to profile.Name + WorldNpcData.FinalRankingId=3!
            //    (b) Join with final_ranking_id=4 + WorldNpcData.FinalRankingId=0 backfills WorldNpcData.FinalRankingId=4!
            //    (c) sync_player with empty Name preserves existing CachedName (never clobbers with Peer-xxxx)!
            //    (d) sync_profile during RoomStateFight updates Guest's FinalRankingId so OnFightFinished delivers promoted rank!
            //    (e) Guest receiving relink_room_state with changed Host Name emits DlcPlayerEnterNotify (so client XDlcRoomModel updates _Name)!
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
            P2PBridge.SetConnectedForTests(true);
            P2PBridge.SetLocalIdentityForTests(host3pNode, host3pUid);
            var (rankSyncRoom, rankSyncRoomDto, rankSyncPushes) = DlcRoomModule.CreateRoomInternal(s1, 902, 0, true, true, DlcRelinkModule.RoomSubModeRank, [], needMatchTeammate: false);
            DlcRoomModule.FlushPushes(rankSyncPushes);
            DrainOutboundCommands();

            // (a) Empty PlayerData.Name + final_ranking_id=0 with WorldNpcData.FinalRankingId=3 and profile.Name="RealGuestTwo"
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_join","from_peer":"{{guest2Node}}","from_uid":{{guest2Uid}},"room_id":"{{rankSyncRoomDto.Id}}",
                 "profile":{"name":"RealGuestTwo","level":95,"head_portrait_id":900001,"head_frame_id":900002},
                 "payload_json":"{\"final_ranking_id\":0,\"player_data\":{\"Name\":\"\",\"Level\":0,\"WorldNpcData\":{\"Id\":1051,\"FinalRankingId\":3,\"Character\":{\"Id\":1021005,\"StyleType\":1} } } }"}
                """);
            var g2RankEnter = FindPush<DlcPlayerEnterNotify>(DrainAvailablePushes(harness1, 1), nameof(DlcPlayerEnterNotify));
            AssertEqual("RealGuestTwo", g2RankEnter.PlayerData.Name, "Empty PlayerData.Name falls back to profile.Name (not Peer-xxxx)");
            AssertEqual(3, g2RankEnter.PlayerData.WorldNpcData.FinalRankingId, "final_ranking_id=0 falls back to WorldNpcData.FinalRankingId=3");
            AssertEqual(95, g2RankEnter.PlayerData.Level, "Level=0 falls back to profile.Level=95");
            AssertEqual(900001, g2RankEnter.PlayerData.HeadPortraitId, "HeadPortraitId falls back to profile");

            // (b) final_ranking_id=4 with WorldNpcData.FinalRankingId=0 backfills WorldNpcData.FinalRankingId=4!
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_join","from_peer":"{{guest3Node}}","from_uid":{{guest3Uid}},"room_id":"{{rankSyncRoomDto.Id}}",
                 "profile":{"name":"RealGuestThree","level":100},
                 "payload_json":"{\"final_ranking_id\":4,\"player_data\":{\"Name\":\"RealGuestThree\",\"Level\":100,\"WorldNpcData\":{\"Id\":1051,\"FinalRankingId\":0,\"Character\":{\"Id\":1051005,\"StyleType\":1} } } }"}
                """);
            var g3RankEnter = FindPush<DlcPlayerEnterNotify>(DrainAvailablePushes(harness1, 1), nameof(DlcPlayerEnterNotify));
            AssertEqual(4, g3RankEnter.PlayerData.WorldNpcData.FinalRankingId, "WorldNpcData.FinalRankingId backfilled from final_ranking_id=4");

            // (c) sync_player with empty Name preserves existing CachedName ("RealGuestTwo") and updates rank to 4!
            DrainOutboundCommands();
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_action","from_peer":"{{guest2Node}}","from_uid":{{guest2Uid}},"room_id":"{{rankSyncRoomDto.Id}}",
                 "action":"sync_player","payload_json":"{\"character_id\":1021005,\"final_ranking_id\":4,\"player_data\":{\"Name\":\"\",\"WorldNpcData\":{\"Id\":1051,\"FinalRankingId\":0,\"Character\":{\"Id\":1021005,\"StyleType\":1} } } }"}
                """);
            var g2SyncNoClobber = FindPush<DlcPlayerSyncInfoNotify>(DrainAvailablePushes(harness1, 1), nameof(DlcPlayerSyncInfoNotify));
            AssertEqual("RealGuestTwo", g2SyncNoClobber.PlayerInfoList[0].Name, "sync_player with empty Name does not overwrite CachedName");
            AssertEqual(95, g2SyncNoClobber.PlayerInfoList[0].Level, "sync_player with omitted Level preserves CachedLevel=95");
            AssertEqual(4, g2SyncNoClobber.PlayerInfoList[0].WorldNpcData.FinalRankingId, "sync_player keeps WorldNpcData.FinalRankingId synced with final_ranking_id=4");

            // (d) sync_profile during RoomStateFight updates Guest 2's rank to 5 silently and appears in DlcRebuildRoomAfterFight!
            rankSyncRoom.State = DlcRoomModule.RoomStateFight;
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_action","from_peer":"{{guest2Node}}","from_uid":{{guest2Uid}},"room_id":"{{rankSyncRoomDto.Id}}",
                 "action":"sync_profile","payload_json":"{\"final_ranking_id\":5,\"final_ranking_score\":2100,\"player_data\":{\"Name\":\"PromotedGuestTwo\",\"WorldNpcData\":{\"Id\":1051,\"FinalRankingId\":5,\"FinalRankingScore\":2100,\"Character\":{\"Id\":1021005,\"StyleType\":1} } } }"}
                """);
            AssertEqual(false, harness1.TryReadAvailablePacket("no mid-fight room push on sync_profile", out _), "sync_profile during RoomStateFight updates silently");
            var updatedG2Dto = DlcRoomModule.BuildRoomDataDtoLocked(rankSyncRoom).PlayerDataList.Single(p => p.Id == guest2Uid);
            AssertEqual("PromotedGuestTwo", updatedG2Dto.Name, "sync_profile updated Guest 2 name during fight");
            AssertEqual(5, updatedG2Dto.WorldNpcData.FinalRankingId, "sync_profile updated Guest 2 FinalRankingId=5 during fight");
            AssertEqual(2100, updatedG2Dto.WorldNpcData.FinalRankingScore, "sync_profile updated Guest 2 FinalRankingScore=2100 during fight");

            // (e) Guest shadow room receiving relink_room_state with changed Host Name emits DlcPlayerEnterNotify before DlcPlayerSyncInfoNotify!
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
            P2PBridge.SetConnectedForTests(true);
            P2PBridge.SetLocalIdentityForTests(guest2Node, guest2Uid);
            const string renameRoomId = "relink-rename-room";
            string renameInitSnap = $$"""
                {"room_id":"{{renameRoomId}}","host_peer_id":"{{host3pNode}}","world_id":902,"level_id":0,"is_online":true,"auto_match":true,
                 "state":0,"sub_mode":1,"preferred_level_ids":[],"need_match_teammate":false,
                 "leader_wire_uid":{{host3pUid}},"original_leader_wire_uid":{{host3pUid}},
                 "members":[
                    {"peer_id":"{{host3pNode}}","wire_uid":{{host3pUid}},"state":0,"show_state":1,"character_id":1051005,"final_ranking_id":3,"player_data":{"Id":{{host3pUid}},"Name":"OldHostName","Level":80,"WorldNpcData":{"Id":1051,"FinalRankingId":0,"Character":{"Id":1051005,"StyleType":1} } } },
                    {"peer_id":"{{guest2Node}}","wire_uid":{{guest2Uid}},"state":0,"show_state":1,"character_id":1021005,"final_ranking_id":2,"player_data":{"Id":{{guest2Uid}},"Name":"RelinkTester2","Level":80} }
                 ]}
                """.Replace("\n", "").Replace("\r", "");
            _ = Task.Run(() =>
            {
                for (int i = 0; i < 200; i++)
                {
                    if (P2PBridge.TryDequeueOutboundCommandForTests(out string cmdLine)
                        && cmdLine.Contains("\"send_relink_room_join\"", StringComparison.Ordinal))
                    {
                        P2PBridge.HandleEventLine($$"""
                            {"event":"relink_room_join_ack","from_peer":"{{host3pNode}}","from_uid":{{host3pUid}},
                             "room_id":"{{renameRoomId}}","accepted":true,"code":0,"payload_json":{{Newtonsoft.Json.JsonConvert.ToString(renameInitSnap)}}}
                            """);
                        return;
                    }
                    Thread.Sleep(5);
                }
            });
            var renameJoinRes = CallOn<DlcEnterTargetRoomResponse>(harness2, nameof(DlcEnterTargetRoomRequest),
                new DlcEnterTargetRoomRequest { RoomId = renameRoomId, NodeId = host3pNode, WorldId = 902 }).Response;
            AssertEqual(0, renameJoinRes.Code, "Guest 2 joined rename room");
            AssertEqual(3, renameJoinRes.RoomData!.PlayerDataList.Single(p => p.Id == host3pUid).WorldNpcData.FinalRankingId,
                "Guest shadow room backfills Host WorldNpcData.FinalRankingId=3 from member.final_ranking_id");

            string renameUpdatedSnap = renameInitSnap
                .Replace("\"OldHostName\"", "\"RenamedHost\"")
                .Replace("\"final_ranking_id\":3", "\"final_ranking_id\":4");
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_room_state","from_peer":"{{host3pNode}}","from_uid":{{host3pUid}},"room_id":"{{renameRoomId}}",
                 "seq":2,"is_delta":false,"payload_json":{{Newtonsoft.Json.JsonConvert.ToString(renameUpdatedSnap)}}}
                """);
            var renamePushes = DrainAvailablePushes(harness2, 2); // DlcPlayerEnterNotify (Name changed!) + DlcPlayerSyncInfoNotify
            AssertEqual(nameof(DlcPlayerEnterNotify), renamePushes[0].Name, "Changed Host Name emits DlcPlayerEnterNotify on Guest so XDlcRoomModel updates _Name");
            var renamedHostEnter = MessagePackSerializer.Deserialize<DlcPlayerEnterNotify>(renamePushes[0].Content);
            AssertEqual("RenamedHost", renamedHostEnter.PlayerData.Name, "DlcPlayerEnterNotify carries RenamedHost");
            AssertEqual(4, renamedHostEnter.PlayerData.WorldNpcData.FinalRankingId, "DlcPlayerEnterNotify carries updated FinalRankingId=4");
        }
        finally
        {
            sessions.TryRemove(sKey1, out _);
            sessions.TryRemove(sKey2, out _);
            sessions.TryRemove(sKey3, out _);
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
            Player.collection.DeleteMany(Builders<Player>.Filter.Eq(p => p.PlayerData.Id, uid3));
            Inventory.collection.DeleteMany(Builders<Inventory>.Filter.Eq(i => i.Uid, uid3));
        }
    }
}
