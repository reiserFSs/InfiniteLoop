using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.MsgPack.DlcFight;
using AscNet.GameServer;
using AscNet.GameServer.Handlers;
using AscNet.GameServer.Handlers.BigWorld;
using AscNet.GameServer.Handlers.DlcFight;
using AscNet.GameServer.P2P;
using MessagePack;
using MongoDB.Driver;

namespace AscNet.Test;

internal partial class Program
{
    /// <summary>
    /// Phase 2 (Solo Online Relink: unauthenticated second-socket JoinWorld, EnterFight snapshot,
    /// Wrestle2/SkipVote arbitrators, multi-stage FinalRanking switch, settlement &amp; isolation)
    /// and Phase 3 (2-3 Player P2P Co-op relay: ready barrier, late-join actor replay, XRpc routing,
    /// shared settlement, and Guest/Host disconnect cleanup).
    /// </summary>
    private static void ValidateDlcRelinkFight()
    {
        PacketFactory.LoadPacketHandlers();

        DateTimeOffset pinnedNow = new(2026, 12, 27, 15, 0, 0, TimeSpan.Zero);
        Func<DateTimeOffset> savedRelinkClock = DlcRelinkModule.Clock;
        bool? savedVoteOverride = DlcRelinkModule.FinalRankingVoteEnabledOverride;
        DlcRelinkModule.Clock = () => pinnedNow;
        DlcRelinkModule.FinalRankingVoteEnabledOverride = false;

        try
        {
            ValidatePhase2SoloOnlineRelink();
            ValidatePhase2FinalRankingMultiStageSwitch();
            ValidatePhase3CoopRelayAndDisconnects();
            ValidateReviewHardeningScenarios();
            ValidatePlaintextFightWireAndHostResolution();
            ValidateRelinkLoadingScreenHandshake();
            ValidateRelinkRetreatForceExitFlows();
            ValidateRelinkAdditiveAttribs();
            ValidateRelinkAttribSessionFlows();
            ValidateRelinkCoopPlayerIdRemapping();
            ValidateRelinkFirstClearGuideDropGuarantees();
            ValidateRelinkHostBeforeGuestStartFightSequencing();
            ValidateRelinkCoopDamageMeterRelayWithoutDoubleCounting();
            ValidateRelinkPotentialAndFactorBornMagics();
            ValidateRelinkRewardBoostDropsAndConsumption();
            Console.WriteLine("Validated DlcRelink Phase 2 (Solo Online) & Phase 3 (P2P Co-op Relay) end-to-end.");
        }
        finally
        {
            DlcFightSession.HostStartFightLeadTimeoutMsOverride = null;
            DlcFightManager.ResetForTests();
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
            DlcRelinkModule.Clock = savedRelinkClock;
            DlcRelinkModule.FinalRankingVoteEnabledOverride = savedVoteOverride;
        }
    }

    private static void ValidatePhase2SoloOnlineRelink()
    {
        DlcFightManager.ResetForTests();
        DlcRoomModule.ResetAllRoomsForTests();
        P2PBridge.ResetForTests();
        DlcFightManager.EnsureInitialized();

        double simClock = 100.0;
        DlcFightManager.ClockSeconds = () => simClock;
        DlcFightManager.EnableBackgroundWrestleTick = false;
        DlcFightManager.PostSettleFinishDelayMsOverride = 0;

        const long uid1 = 98_201;
        CleanupRelinkFightTestPlayer(uid1);

        (Player player1, Inventory inv1, Character ch1) = CreateAndInsertRelinkFightPlayer(uid1, "SoloRelinkHost");

        using var mainHarness = new LoopbackSessionHarness(ch1, player1, inv1, "relink-p2-main", startClientLoop: true, authenticate: true);
        Server.Instance.Sessions[mainHarness.Session.id] = mainHarness.Session;

        try
        {
            // 1. Create Casual Relink room -> Match -> Prep -> Launch online fight.
            SendHarnessRequest(mainHarness, nameof(DlcRelinkCreateRoomAndSetMatchSubModeRequest), 1,
                new DlcRelinkCreateRoomAndSetMatchSubModeRequest
                {
                    SubMode = DlcRelinkModule.RoomSubModeCasual,
                    PreferredLevelIds = [9002]
                });
            var createResp = ReadHarnessResponse<DlcRelinkCreateRoomAndSetMatchSubModeResponse>(mainHarness, nameof(DlcRelinkCreateRoomAndSetMatchSubModeResponse));
            AssertEqual(0, createResp.Code, "Phase 2 CreateRoomAndSetMatchSubMode succeeds");
            var room = DlcRoomModule.GetRoomForPlayer(uid1) ?? throw new InvalidDataException("Player must be in room");

            SendHarnessRequest(mainHarness, nameof(DlcMatchRoomRequest), 2, new DlcMatchRoomRequest { WorldInfoId = 902, LevelId = 9002 });
            var matchResp = ReadHarnessResponse<DlcMatchRoomResponse>(mainHarness, nameof(DlcMatchRoomResponse));
            AssertEqual(0, matchResp.Code, "Phase 2 MatchRoom succeeds");

            AssertEqual(true, DlcRoomModule.TriggerPrepLaunchNow(room.RoomId), "TriggerPrepLaunchNow launches fight");

            // Main session receives NewJoinWorldNotify.
            var joinNotify = ReadHarnessPush<NewJoinWorldNotify>(mainHarness, nameof(NewJoinWorldNotify));
            AssertEqual("127.0.0.1", joinNotify.IpAddress, "NewJoinWorldNotify points to local AscNet loopback");
            AssertEqual(902, joinNotify.WorldId, "NewJoinWorldNotify WorldId is 902");
            AssertTrue(joinNotify.WorldNo > 0 && !string.IsNullOrEmpty(joinNotify.Token), "NewJoinWorldNotify carries WorldNo + Token");

            // 2. Open SECOND unauthenticated fight socket using real 7.0 CS.XFightNetwork plaintext framing -> reject bad token, accept valid JoinWorldRequest.
            using var fightHarness = new LoopbackSessionHarness(ch1, player1, inv1, "relink-p2-fight", startClientLoop: true, authenticate: false, encrypted: false);
            Server.Instance.Sessions[fightHarness.Session.id] = fightHarness.Session;

            SendHarnessRequest(fightHarness, nameof(JoinWorldRequest), 10, new JoinWorldRequest
            {
                WorldNo = joinNotify.WorldNo,
                PlayerId = (int)uid1,
                Token = "wrong-token"
            });
            var badJoin = ReadHarnessResponse<JoinWorldResponse>(fightHarness, nameof(JoinWorldResponse));
            AssertEqual(1023, badJoin.Code, "Invalid fight token rejected with 1023");

            SendHarnessRequest(fightHarness, nameof(JoinWorldRequest), 11, new JoinWorldRequest
            {
                WorldNo = joinNotify.WorldNo,
                PlayerId = (int)uid1,
                Token = joinNotify.Token
            });
            byte[] rawJoinResp = ReadHarnessResponseBytes(fightHarness, nameof(JoinWorldResponse));
            var joinDict = MessagePackSerializer.Deserialize<Dictionary<object, object?>>(rawJoinResp, Packet.InboundOptions);
            AssertEqual(0, BigWorldXRpc.ToInt(joinDict["Code"]), "Valid JoinWorldRequest succeeds");

            // Verify 7.0 XWorldData & 12-key RepFight / RepLevel (seeded online managers 17 & 33, Master IncId=2, ServerController=15).
            var worldDict = (Dictionary<object, object?>)joinDict["WorldData"]!;
            AssertEqual(true, (bool)worldDict["Online"]!, "WorldData.Online is true");
            AssertEqual(false, (bool)worldDict["IsSingleOnline"]!, "WorldData.IsSingleOnline is false");
            AssertEqual(true, (bool)worldDict["IsLocalDebug"]!, "Host WorldData.IsLocalDebug is true");
            AssertEqual(6, BigWorldXRpc.ToInt(worldDict["WorldType"]), "WorldData.WorldType is 6");
            AssertEqual(false, (bool)worldDict["OpenRpcMerge"]!, "WorldData.OpenRpcMerge is false");

            var joinDataDict = (Dictionary<object, object?>)joinDict["JoinWorldData"]!;
            byte[] fightBytes = (byte[])joinDataDict["FightSerializeData"]!;
            byte[] levelBytes = (byte[])joinDataDict["LevelSerializeData"]!;
            object?[] repFight = MessagePackSerializer.Deserialize<object?[]>(fightBytes, Packet.InboundOptions);
            object?[] repLevel = MessagePackSerializer.Deserialize<object?[]>(levelBytes, Packet.InboundOptions);
            var soloFightSession = DlcFightManager.GetFightByWorldNo(joinNotify.WorldNo)!;
            AssertRepFightResultData(
                repFight,
                expectedPlayerIds: [unchecked((int)uid1)],
                expectedRoomId: room.RoomId,
                expectedFightUid: soloFightSession.FightId,
                label: "Phase 2 Solo JoinWorldResponse");
            AssertRepLevelSeededOnlineManagers(repLevel, expectedLevelId: 9002, expectedControllerCount: 1, expectedEnterType: 1, "Phase 2 Solo JoinWorldResponse");

            // Verify fight-socket isolation from main session.
            AssertEqual(true, fightHarness.Session.IsFightAttached, "Fight socket is in FightAttached state");
            AssertEqual(false, fightHarness.Session.IsAuthenticated, "Fight socket is NOT Authenticated");
            AssertTrue(fightHarness.Session.player is null, "Fight socket does not expose main player");
            AssertTrue(ReferenceEquals(Server.Instance.SessionFromUID(uid1), mainHarness.Session),
                "Server.SessionFromUID still resolves main game session, never fight socket");

            // 3. FightHeartbeatRequest on fight socket.
            SendHarnessRequest(fightHarness, nameof(FightHeartbeatRequest), 12, new FightHeartbeatRequest());
            var hbResp = ReadHarnessResponse<FightHeartbeatResponse>(fightHarness, nameof(FightHeartbeatResponse));
            AssertEqual(0, hbResp.Code, "FightHeartbeatRequest returns Code 0 on fight socket");

            // 4. Replicate XLevelProcess (UUID 1), Gameplay actors, Boss (8007), Player (1052).
            const int wrestleUuid = 20;
            const int skipVoteUuid = 21;
            const int dropUuid = 22;
            const int bossUuid = 30;
            const int roleUuid = 31;

            fightHarness.SendClientPush("XRpcActorReplicate", BuildTestActorReplicate("XLevelProcess", 1, 9002, 1, null));
            fightHarness.SendClientPush("XRpcActorReplicate", BuildTestActorReplicate("XGamePlayWrestle2", 1, 9002, wrestleUuid, null));
            fightHarness.SendClientPush("XRpcActorReplicate", BuildTestActorReplicate("XGamePlaySkipVote", 1, 9002, skipVoteUuid, null));
            fightHarness.SendClientPush("XRpcActorReplicate", BuildTestActorReplicate("XGameplayDrop", 1, 9002, dropUuid, null));
            fightHarness.SendClientPush("XRpcActorReplicate", BuildTestActorReplicate("XNpc", 1, 9002, bossUuid, BuildMinimalRepNpc(8007, camp: 2, isPlayer: false)));
            fightHarness.SendClientPush("XRpcActorReplicate", BuildTestActorReplicate("XNpc", 1, 9002, roleUuid, BuildMinimalRepNpc(1052, camp: 1, isPlayer: true)));

            var lifeAttrib = ReadHarnessXRpcPush(fightHarness, "XRpcComponentAction", "RpcAddAttribAdditive");
            AssertEqual(0, ReadArgInt(lifeAttrib.Args, 0), "Life additive attrib flushed on player XNpc replicate");
            AssertEqual(25, ReadArgInt(lifeAttrib.Args, 1), "Lv1 Life additive delta is +25");
            AssertEqual(0, ReadArgInt(lifeAttrib.Args, 2), "Life additive percent is folded into flat delta");
            var lifeEnergy = ReadHarnessXRpcPush(fightHarness, "XRpcComponentAction", "RpcSetEnergy");
            AssertEqual(0, ReadArgInt(lifeEnergy.Args, 0), "Life energy flushed on player XNpc replicate");
            AssertEqual(525, ReadArgInt(lifeEnergy.Args, 1), "Lv1 Life energy sets full MaxLife (500 base + 25 level = 525)");
            AssertEqual(0, ReadArgInt(lifeEnergy.Args, 2), "Life energy launcherId is zero");
            var atkAttrib = ReadHarnessXRpcPush(fightHarness, "XRpcComponentAction", "RpcAddAttribAdditive");
            AssertEqual(1, ReadArgInt(atkAttrib.Args, 0), "Attack additive attrib flushed on player XNpc replicate");
            AssertEqual(5, ReadArgInt(atkAttrib.Args, 1), "Lv1 Attack additive delta is +5");

            // 5. Wrestle2 NonTParry + TWrestle Active QTE -> Clash -> Win + Passive Clash -> Punish -> Fail.
            fightHarness.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction(
                "RpcWrestle2NonTParryReq", BigWorldXRpc.Args(1, 0, bossUuid, roleUuid), 9002, wrestleUuid, targetControllerId: 0, controllerId: 1));
            var parryFlow = ReadHarnessXRpcPush(fightHarness, "XRpcActorAction", "RpcWrestle2FlowState");
            AssertEqual(DlcFightWrestle2Arbitrator.FlowNonTParry, ReadArgInt(parryFlow.Args, 0), "NonTParry enters FlowType=2");
            var parryState = ReadHarnessXRpcPush(fightHarness, "XRpcActorAction", "RpcWrestle2NonTParryState");
            AssertEqual(3, ReadArgInt(parryState.Args, 0), "NonTParry initial count from Wrestle2Config.tsv is 3");

            fightHarness.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction(
                "RpcWrestle2NonTParryReq", BigWorldXRpc.Args(3, 0, bossUuid, roleUuid), 9002, wrestleUuid, targetControllerId: 0, controllerId: 1));
            _ = ReadHarnessXRpcPush(fightHarness, "XRpcActorAction", "RpcWrestle2NonTParryState");
            _ = ReadHarnessXRpcPush(fightHarness, "XRpcActorAction", "RpcWrestle2FlowState");

            // Enter TWrestle (WrestleId=1, Boss 8007, Role 1052) + Active QTE.
            fightHarness.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction(
                "RpcWrestle2ReqEnter", BigWorldXRpc.Args(bossUuid, roleUuid, 1), 9002, wrestleUuid, targetControllerId: 0, controllerId: 1));
            var wFlow = ReadHarnessXRpcPush(fightHarness, "XRpcActorAction", "RpcWrestle2FlowState");
            AssertEqual(DlcFightWrestle2Arbitrator.FlowTWrestle, ReadArgInt(wFlow.Args, 0), "TWrestle FlowType=1");
            var wEnter = ReadHarnessXRpcPush(fightHarness, "XRpcActorAction", "RpcWrestle2TWrestleState");
            AssertEqual(DlcFightWrestle2Arbitrator.StageEnterPerform, ReadArgInt(wEnter.Args, 0), "TWrestle starts in EnterPerform");

            fightHarness.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction(
                "RpcWrestle2ReqActiveQTE", BigWorldXRpc.Args(roleUuid), 9002, wrestleUuid, targetControllerId: 0, controllerId: 1));
            var wQte = ReadHarnessXRpcPush(fightHarness, "XRpcActorAction", "RpcWrestle2TWrestleState");
            AssertEqual(true, ReadArgBool(wQte.Args, 4), "Active QTE marks IsActiveEnter=true");

            var fight = DlcFightManager.GetFightByWorldNo(joinNotify.WorldNo)!;
            // Advance past ActiveQteJudgeTime (0.6999s) -> EnterDash.
            simClock += 0.75;
            fight.TickArbitrators();
            var wDash = ReadHarnessXRpcPush(fightHarness, "XRpcActorAction", "RpcWrestle2TWrestleState");
            AssertEqual(DlcFightWrestle2Arbitrator.StageEnterDash, ReadArgInt(wDash.Args, 0), "Advances to EnterDash");

            // Advance past DashActiveAction (0.5669s) -> Clash with ActiveEnterInitialAdvantage = 60.0.
            simClock += 0.60;
            fight.TickArbitrators();
            var wClash = ReadHarnessXRpcPush(fightHarness, "XRpcActorAction", "RpcWrestle2TWrestleState");
            AssertEqual(DlcFightWrestle2Arbitrator.StageClash, ReadArgInt(wClash.Args, 0), "Advances to Clash");
            AssertTrue(Math.Abs(ReadArgFloat(wClash.Args, 2) - 60f) < 0.01f, "Active enter advantage is 60.0 from Wrestle2Config.tsv");

            // Send 4 valid clicks (+10 each, spaced 0.25s >= PlayerClickMinInterval 0.2199s) -> 100.0 -> Settle Success!
            for (int c = 0; c < 4; c++)
            {
                simClock += 0.25;
                fightHarness.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction(
                    "RpcWrestle2ReqClickAdvantage", BigWorldXRpc.Args(roleUuid, (float)simClock), 9002, wrestleUuid, targetControllerId: 0, controllerId: 1));
                _ = ReadHarnessXRpcPush(fightHarness, "XRpcActorAction", "RpcWrestle2TWrestleState");
            }
            var wSettleWin = ReadHarnessXRpcPush(fightHarness, "XRpcActorAction", "RpcWrestle2Settle");
            AssertEqual(DlcFightWrestle2Arbitrator.SettleSuccess, ReadArgInt(wSettleWin.Args, 0), "Wrestle2 settles with Success");
            var wEnd = ReadHarnessXRpcPush(fightHarness, "XRpcActorAction", "RpcWrestle2TWrestleState");
            AssertEqual(DlcFightWrestle2Arbitrator.StageEndPerform, ReadArgInt(wEnd.Args, 0), "Enters EndPerform");

            // Advance past EndPerform -> resets to None.
            simClock += 8.0;
            fight.TickArbitrators();
            var wReset = ReadHarnessXRpcPush(fightHarness, "XRpcActorAction", "RpcWrestle2TWrestleState");
            AssertEqual(DlcFightWrestle2Arbitrator.StageNone, ReadArgInt(wReset.Args, 0), "Resets to StageNone after EndPerform");
            _ = ReadHarnessXRpcPush(fightHarness, "XRpcActorAction", "RpcWrestle2FlowState");

            // Passive TWrestle -> Boss auto-pressure triggers Punish at threshold 30.0 -> Fail (PlayerAdvantageEmpty=1).
            fightHarness.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction(
                "RpcWrestle2ReqEnter", BigWorldXRpc.Args(bossUuid, roleUuid, 1), 9002, wrestleUuid, targetControllerId: 0, controllerId: 1));
            _ = ReadHarnessXRpcPush(fightHarness, "XRpcActorAction", "RpcWrestle2FlowState");
            _ = ReadHarnessXRpcPush(fightHarness, "XRpcActorAction", "RpcWrestle2TWrestleState");
            simClock += 1.25; // Past BossEnterActionID/EnterActionID (1.2s) -> EnterDash (passive)
            fight.TickArbitrators();
            _ = ReadHarnessXRpcPush(fightHarness, "XRpcActorAction", "RpcWrestle2TWrestleState");
            simClock += 0.60; // Past DashCounterFailEnterAction (0.5669s) -> Clash at PassiveEnterInitialAdvantage=40.0
            fight.TickArbitrators();
            var wPassiveClash = ReadHarnessXRpcPush(fightHarness, "XRpcActorAction", "RpcWrestle2TWrestleState");
            AssertTrue(Math.Abs(ReadArgFloat(wPassiveClash.Args, 2) - 40f) < 0.01f, "Passive enter advantage is 40.0");
            simClock += 0.35; // 1 BossAutoGain tick (-10 -> 30.0) crosses PunishThreshold 30.0 -> StagePunish!
            fight.TickArbitrators();
            var wPunish = ReadHarnessXRpcPush(fightHarness, "XRpcActorAction", "RpcWrestle2TWrestleState");
            AssertEqual(DlcFightWrestle2Arbitrator.StagePunish, ReadArgInt(wPunish.Args, 0), "Crossing threshold 30.0 enters StagePunish");
            simClock += 1.1; // 3 more BossAutoGain ticks (-30 -> 0.0) -> SettleFail(PlayerAdvantageEmpty=1)
            fight.TickArbitrators();
            var wFail = ReadHarnessXRpcPush(fightHarness, "XRpcActorAction", "RpcWrestle2Settle");
            AssertEqual(DlcFightWrestle2Arbitrator.SettleFail, ReadArgInt(wFail.Args, 0), "Wrestle2 fails when advantage hits 0");
            AssertEqual(DlcFightWrestle2Arbitrator.FailPlayerAdvantageEmpty, ReadArgInt(wFail.Args, 1), "FailReason is PlayerAdvantageEmpty (1)");
            _ = ReadHarnessXRpcPush(fightHarness, "XRpcActorAction", "RpcWrestle2TWrestleState"); // EndPerform
            simClock += 5.0;
            fight.TickArbitrators();
            _ = ReadHarnessXRpcPush(fightHarness, "XRpcActorAction", "RpcWrestle2TWrestleState"); // StageNone
            _ = ReadHarnessXRpcPush(fightHarness, "XRpcActorAction", "RpcWrestle2FlowState");

            // 6. SkipVote (solo target = 1 -> immediate pass on 1st vote).
            fightHarness.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction(
                "RpcSkipVoteBegin", BigWorldXRpc.Args(), 9002, skipVoteUuid, targetControllerId: 0, controllerId: 1));
            var svBegin = ReadHarnessXRpcPush(fightHarness, "XRpcActorAction", "RpcSkipVoteState");
            AssertEqual(true, ReadArgBool(svBegin.Args, 0), "SkipVote Begin sets Active=true");
            AssertEqual(1, ReadArgInt(svBegin.Args, 2), "SkipVote TargetCount=1 for solo");

            fightHarness.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction(
                "RpcSkipVoteReq", BigWorldXRpc.Args((int)uid1), 9002, skipVoteUuid, targetControllerId: 0, controllerId: 1));
            var svPass = ReadHarnessXRpcPush(fightHarness, "XRpcActorAction", "RpcSkipVoteState");
            AssertEqual(false, ReadArgBool(svPass.Args, 0), "SkipVote deactivates on pass");
            AssertEqual(true, ReadArgBool(svPass.Args, 3), "SkipVote IsPassed=true");

            // 7. Boss Death + LevelMemory 133027=1 -> Settlement, Drops, Finish & DB Persistence.
            simClock += 15.0;
            fightHarness.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction(
                "XRpcNpcDie", BigWorldXRpc.Args(roleUuid, 0, false), 9002, bossUuid, targetControllerId: 0, controllerId: 1));
            fightHarness.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction(
                "RpcLevelSetMemory", BigWorldXRpc.Args(1, 133027, 1, 0f), 9002, 1, targetControllerId: 0, controllerId: 1));

            var levelSettle = ReadHarnessXRpcPush(fightHarness, "XRpcCommon", "RpcLevelSettleResult");
            AssertEqual(9002, ReadArgInt(levelSettle.Args, 0), "RpcLevelSettleResult carries level 9002");
            AssertEqual(true, ReadArgBool(levelSettle.Args, 1), "RpcLevelSettleResult Win=true");

            var dropNotify = ReadHarnessPush<RelinkFightDropNotify>(fightHarness, nameof(RelinkFightDropNotify));
            AssertEqual((int)uid1, dropNotify.PlayerId, "RelinkFightDropNotify targets player 1");
            AssertTrue(dropNotify.Rewards.Count > 0, "RelinkFightDropNotify carries table-driven drops");

            var dropPlay = ReadHarnessXRpcPush(fightHarness, "XRpcActorAction", "RpcGameplayDropPlay");
            AssertEqual(dropUuid, dropPlay.ActorUuid, "RpcGameplayDropPlay targets XGameplayDrop actor");

            var fightSettleRpc = ReadHarnessXRpcPush(fightHarness, "XRpcCommon", "RpcSettleResult");
            AssertEqual(true, ReadArgBool(fightSettleRpc.Args, 0), "RpcSettleResult Win=true");

            _ = ReadHarnessXRpcPush(fightHarness, "XRpcCommon", "RpcFinishFight");
            var finishNotify = ReadHarnessPush<FightFinishNotify>(fightHarness, nameof(FightFinishNotify));
            AssertEqual(0, finishNotify.Code, "FightFinishNotify Code=0");

            // Main session receives DlcBossSettleResponse + rebuilt room + persisted progress.
            var bossSettle = ReadHarnessPush<DlcBossSettleResponse>(mainHarness, nameof(DlcBossSettleResponse));
            AssertEqual(true, bossSettle.SettleData.ResultData.IsPlayerWin, "Main session DlcBossSettleResponse IsPlayerWin=true");
            AssertEqual(0, bossSettle.SettleData.ResultData.SettleState, "Solo win SettleState is None (0)");
            AssertTrue(bossSettle.SettleData.ResultData.PlayerData.TryGetValue(uid1, out var soloWinPlayerData),
                "Solo win ResultData.PlayerData includes local player");
            AssertEqual(uid1, soloWinPlayerData!.PlayerId, "Solo win PlayerData.PlayerId matches uid");
            AssertEqual(true, soloWinPlayerData.IsWin, "Solo win PlayerData.IsWin is true");
            AssertEqual(true, soloWinPlayerData.IsSettled, "Solo win PlayerData.IsSettled is true");
            AssertTrue(soloWinPlayerData.SettleTime > 0, "Solo win PlayerData.SettleTime > 0");
            AssertEqual(0, soloWinPlayerData.RelinkResultData.FinalRankingFailLevelId, "Casual win FinalRankingFailLevelId is 0");
            AssertTrue(bossSettle.SettleData.RelinkSettleResult.RewardGoodsList.Count > 0, "SettleData includes granted rewards");

            Player reloaded = LoadRelinkFightTestPlayer(uid1);
            AssertTrue(reloaded.DlcRelink.Levels.TryGetValue(9002, out var lvRec) && lvRec.FirstPass && lvRec.PassCount == 1,
                "Level 9002 FirstPass & PassCount persisted to MongoDB");

            // Closing fight socket leaves main session intact and authenticated.
            fightHarness.Session.DisconnectProtocol();
            Server.Instance.Sessions.TryRemove(fightHarness.Session.id, out _);
            AssertEqual(true, mainHarness.Session.IsAuthenticated, "Main session stays authenticated after fight socket closes");
            AssertTrue(DlcRoomModule.GetRoomForPlayer(uid1) is not null, "Player stays in rebuilt room after fight socket closes");
        }
        finally
        {
            Server.Instance.Sessions.TryRemove(mainHarness.Session.id, out _);
            CleanupRelinkFightTestPlayer(uid1);
        }
    }

    private static void ValidatePhase2FinalRankingMultiStageSwitch()
    {
        DlcFightManager.ResetForTests();
        DlcRoomModule.ResetAllRoomsForTests();
        P2PBridge.ResetForTests();
        DlcFightManager.EnsureInitialized();

        double simClock = 200.0;
        DlcFightManager.ClockSeconds = () => simClock;
        DlcFightManager.EnableBackgroundWrestleTick = false;
        DlcFightManager.PostSettleFinishDelayMsOverride = 0;

        const long uid = 98_202;
        CleanupRelinkFightTestPlayer(uid);
        DlcRelinkFinalRankingEntry.Collection.DeleteMany(Builders<DlcRelinkFinalRankingEntry>.Filter.Eq(e => e.MemberKey, uid.ToString()));

        (Player player, Inventory inv, Character ch) = CreateAndInsertRelinkFightPlayer(uid, "RankMultiStage");
        var st = DlcRelinkModule.EnsureState(player, DlcRelinkModule.Clock(), out _);
        st.FinalRankingId = 2;
        st.FinalRankingScore = 350;
        player.Save();

        using var mainHarness = new LoopbackSessionHarness(ch, player, inv, "relink-rank-main", startClientLoop: true, authenticate: true);
        using var fightHarness = new LoopbackSessionHarness(ch, player, inv, "relink-rank-fight", startClientLoop: true, authenticate: false, encrypted: false);

        string? origP2PEnv = Environment.GetEnvironmentVariable("ASCNET_P2P_ENABLED");
        Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
        P2PBridge.SetConnectedForTests(true);
        P2PBridge.SetLocalIdentityForTests("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", 0x4002_0001u);
        while (P2PBridge.TryDequeueOutboundCommandForTests(out _)) { }

        try
        {
            var nodes = new List<DlcRelinkFinalRankingNode>
            {
                new() { NodeId = 2, LevelId = 9025, OrderIndex = 0 },
                new() { NodeId = 3, LevelId = 9030, OrderIndex = 1 }
            };

            var launchSpec = new DlcRoomFightLaunchSpec
            {
                RoomId = "rank-room-1",
                FightId = "rank-fight-1",
                WorldId = 902,
                LevelId = 9025,
                SubMode = DlcRelinkModule.RoomSubModeRank,
                ChallengeRankId = 2,
                FinalRankingNodes = nodes,
                Participants =
                [
                    new DlcRoomFightParticipant
                    {
                        PlayerId = uid,
                        ControllerId = 1,
                        IsLocal = true,
                        MainSession = mainHarness.Session,
                        PlayerData = new DlcRoomPlayerData
                        {
                            Id = uid,
                            Name = player.PlayerData.Name,
                            Leader = true,
                            WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(player, st)
                        }
                    }
                ]
            };

            var fight = DlcFightManager.LaunchFromRoom(launchSpec);
            var joinNotify = ReadHarnessPush<NewJoinWorldNotify>(mainHarness, nameof(NewJoinWorldNotify));

            SendHarnessRequest(fightHarness, nameof(JoinWorldRequest), 1, new JoinWorldRequest
            {
                WorldNo = joinNotify.WorldNo,
                PlayerId = (int)uid,
                Token = joinNotify.Token
            });
            _ = ReadHarnessResponseBytes(fightHarness, nameof(JoinWorldResponse));

            // Stage 1 (9025) clear -> RpcLevelSettleResult + DropNotify, fight NOT finished yet!
            simClock += 20.0;
            fightHarness.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction(
                "RpcLevelSetMemory", BigWorldXRpc.Args(1, 40001, 1, 0f), 9025, 1, targetControllerId: 0, controllerId: 1));
            var s1Settle = ReadHarnessXRpcPush(fightHarness, "XRpcCommon", "RpcLevelSettleResult");
            AssertEqual(9025, ReadArgInt(s1Settle.Args, 0), "Stage 1 settles level 9025");
            _ = ReadHarnessPush<RelinkFightDropNotify>(fightHarness, nameof(RelinkFightDropNotify));
            AssertEqual(false, fight.IsFightSettled, "Fight stays active between FinalRanking stages");

            // Host Lua sends RpcPlayerSwitchLevelRequest -> server sends RpcPlayerSwitchLevelNotify (LevelEnterType=2).
            fightHarness.SendClientPush("XRpcCommon", DlcFightXRpcCodec.BuildCommon(
                "RpcPlayerSwitchLevelRequest",
                BigWorldXRpc.Args(1, 9025, 9030, new float[] { 0, 0, 0 }, new float[] { 0, 0, 0, 1 }, 0, 0, Array.Empty<int>(), true),
                9025, targetControllerId: 0, controllerId: 1));
            var switchNotify = ReadHarnessXRpcPush(fightHarness, "XRpcCommon", "RpcPlayerSwitchLevelNotify");
            AssertEqual(9030, ReadArgInt(switchNotify.Args, 1), "SwitchLevelNotify targets stage 2 level 9030");
            object?[] switchArgs = MessagePackSerializer.Deserialize<object?[]>(switchNotify.Args, Packet.InboundOptions);
            object?[] stage2RepLevel = MessagePackSerializer.Deserialize<object?[]>((byte[])switchArgs[3]!, Packet.InboundOptions);
            AssertRepLevelSeededOnlineManagers(stage2RepLevel, expectedLevelId: 9030, expectedControllerCount: 1, expectedEnterType: 2, "FinalRanking Stage 2 SwitchLevel");

            // Client reports RpcPlayerEnterLevelComplete -> server unlocks loading screen with RpcBeginCheckRLObjectCompleted.
            fightHarness.SendClientPush("XRpcCommon", DlcFightXRpcCodec.BuildCommon(
                "RpcPlayerEnterLevelComplete", BigWorldXRpc.Args((int)uid), 9030, targetControllerId: 0, controllerId: 1));
            _ = ReadHarnessXRpcPush(fightHarness, "XRpcCommon", "RpcBeginCheckRLObjectCompleted");

            // Stage 2 (9030) clear -> Final settle + FinalRanking leaderboard publish!
            simClock += 25.0;
            fightHarness.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction(
                "RpcLevelSetMemory", BigWorldXRpc.Args(1, 133027, 1, 0f), 9030, 1, targetControllerId: 0, controllerId: 1));
            var s2Settle = ReadHarnessXRpcPush(fightHarness, "XRpcCommon", "RpcLevelSettleResult");
            AssertEqual(9030, ReadArgInt(s2Settle.Args, 0), "Stage 2 settles level 9030");
            _ = ReadHarnessPush<RelinkFightDropNotify>(fightHarness, nameof(RelinkFightDropNotify));
            _ = ReadHarnessXRpcPush(fightHarness, "XRpcCommon", "RpcSettleResult");
            _ = ReadHarnessXRpcPush(fightHarness, "XRpcCommon", "RpcFinishFight");

            var bossSettle = ReadHarnessPush<DlcBossSettleResponse>(mainHarness, nameof(DlcBossSettleResponse));
            AssertTrue(bossSettle.SettleData.RelinkSettleResult.FinalRankingSettle is { } frSettle && frSettle.AfterScore > frSettle.BeforeScore,
                "FinalRanking settle awards score progression");
            var publishedScores = new List<string>();
            while (P2PBridge.TryDequeueOutboundCommandForTests(out string cmdLine))
            {
                if (cmdLine.Contains("\"publish_score\"", StringComparison.Ordinal))
                    publishedScores.Add(cmdLine);
            }
            AssertTrue(publishedScores.Any(s => s.Contains(P2PBridge.RelinkFinalRankingBoard, StringComparison.Ordinal)),
                "Host FinalRanking clear publishes to Phase 1 P2P leaderboard");
        }
        finally
        {
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", origP2PEnv);
            DlcRelinkFinalRankingEntry.Collection.DeleteMany(Builders<DlcRelinkFinalRankingEntry>.Filter.Eq(e => e.MemberKey, uid.ToString()));
            CleanupRelinkFightTestPlayer(uid);
        }
    }

    private static void ValidatePhase3CoopRelayAndDisconnects()
    {
        // ---- Subtest A: 2-Player P2P Co-op (Ready Barrier + XRpc Relay + Wrestle2 + SkipVote + Shared Settle) ----
        RunPhase3SimultaneousCoopScenario();

        // ---- Subtest B: Late-Join Actor Replay ----
        RunPhase3LateJoinReplayScenario();

        // ---- Subtest C: Guest Disconnect (SkipVote shrink + Wrestle2 abort + RpcControllerLeaveLevel) & Host Disconnect ----
        RunPhase3DisconnectCleanupScenario();
    }

    private static void RunPhase3SimultaneousCoopScenario()
    {
        DlcFightManager.ResetForTests();
        DlcRoomModule.ResetAllRoomsForTests();
        P2PBridge.ResetForTests();
        DlcFightManager.EnsureInitialized();

        double simClock = 300.0;
        DlcFightManager.ClockSeconds = () => simClock;
        DlcFightManager.EnableBackgroundWrestleTick = false;
        DlcFightManager.PostSettleFinishDelayMsOverride = 0;
        DlcFightManager.ReadyBarrierTimeoutMsOverride = 5000;

        // Intentionally use DISTINCT local DB UIDs on Host & Guest here, plus synthetic WireUids, to verify viewer mapping.
        const long hostUid = 98_301;
        const long guestUid = 98_302;
        const string hostPeer = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string guestPeer = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        const uint hostWireUid = 0x4001_0001u;
        const uint guestWireUid = 0x4001_0002u;

        CleanupRelinkFightTestPlayer(hostUid);
        CleanupRelinkFightTestPlayer(guestUid);

        (Player hostPlayer, Inventory hostInv, Character hostChar) = CreateAndInsertRelinkFightPlayer(hostUid, "CoopHost");
        var hostState = DlcRelinkModule.EnsureState(hostPlayer, DlcRelinkModule.Clock(), out _);
        hostPlayer.Save();

        (Player guestPlayer, Inventory guestInv, Character guestChar) = CreateAndInsertRelinkFightPlayer(guestUid, "CoopGuest");
        var guestState = DlcRelinkModule.EnsureState(guestPlayer, DlcRelinkModule.Clock(), out _);
        guestPlayer.Save();

        using var hostMain = new LoopbackSessionHarness(hostChar, hostPlayer, hostInv, "p3-host-main", startClientLoop: true, authenticate: true);
        using var guestMain = new LoopbackSessionHarness(guestChar, guestPlayer, guestInv, "p3-guest-main", startClientLoop: true, authenticate: true);
        using var hostFight = new LoopbackSessionHarness(hostChar, hostPlayer, hostInv, "p3-host-fight", startClientLoop: true, authenticate: false, encrypted: false);
        using var guestFight = new LoopbackSessionHarness(guestChar, guestPlayer, guestInv, "p3-guest-fight", startClientLoop: true, authenticate: false, encrypted: false);

        // In-process P2P bus bridging Host DlcFightSession ("fight-p3-a") and Guest DlcFightSession ("fight-p3-a-guest").
        // Because both live in one process during the test, route frames between Host fightId and Guest fightId cleanly.
        string? capturedStartPayload = null;
        string? guestFightId = null;
        string hostFightId = "fight-p3-a";
        var routedMagicTargets = new List<(byte FromCtrl, byte ToCtrl)>();
        var p2pJoinedIds = new List<string>();
        var p2pLeftIds = new List<string>();

        DlcFightManager.LocalMainSessionResolverOverride = id => id == guestUid || id == guestWireUid ? guestMain.Session : null;
        P2PBridge.JoinRelinkFightOverride = (fid, localCtrl, peers) =>
        {
            p2pJoinedIds.Add($"{fid}:{localCtrl}:{peers.Count}");
            return true;
        };
        P2PBridge.LeaveRelinkFightOverride = fid =>
        {
            p2pLeftIds.Add(fid);
            return true;
        };
        P2PBridge.SendRelinkFightStartOverride = (peerId, roomId, fid, payloadJson) =>
        {
            AssertEqual(guestPeer, peerId, "Host sends relink_fight_start to Guest peer");
            capturedStartPayload = payloadJson;
            return true;
        };
        P2PBridge.SendRelinkFightFrameOverride = (fid, fromCtrl, toCtrl, pktName, raw) =>
        {
            // Enforce AscNet.P2P/src/fight.rs:288 transport invariant: from_ctrl_id must match sender's local_ctrl_id!
            byte expectedLocalCtrl = fid == hostFightId ? (byte)1 : (byte)2;
            AssertTrue(fromCtrl == 0 || fromCtrl == expectedLocalCtrl,
                $"SendRelinkFightFrame fromCtrlId {fromCtrl} must match AscNet.P2P local_ctrl_id {expectedLocalCtrl} for '{pktName}'");

            if (pktName == "XRpcCommon" && DlcFightXRpcCodec.TryInspectActionEnvelope(pktName, raw, out var env) && env.RpcName == "RpcMagic")
                routedMagicTargets.Add((fromCtrl, toCtrl));

            if (fid == hostFightId && guestFightId is not null)
            {
                if (toCtrl == 0 || toCtrl == 2)
                    DlcFightManager.GetFightById(guestFightId)?.HandleRemoteP2PFrame(hostPeer, fromCtrl, toCtrl, pktName, raw);
            }
            else if (fid == guestFightId)
            {
                if (toCtrl == 0 || toCtrl == 1)
                    DlcFightManager.GetFightById(hostFightId)?.HandleRemoteP2PFrame(guestPeer, fromCtrl, toCtrl, pktName, raw);
            }
            return true;
        };

        try
        {
            var spec = new DlcRoomFightLaunchSpec
            {
                RoomId = "p3-room-1",
                FightId = hostFightId,
                WorldId = 902,
                LevelId = 9002,
                SubMode = DlcRelinkModule.RoomSubModeCasual,
                HostPeerId = hostPeer,
                Participants =
                [
                    new DlcRoomFightParticipant
                    {
                        PlayerId = hostUid,
                        ControllerId = 1,
                        PeerId = hostPeer,
                        WireUid = hostWireUid,
                        IsLocal = true,
                        MainSession = hostMain.Session,
                        PlayerData = new DlcRoomPlayerData
                        {
                            Id = hostUid,
                            Name = "CoopHost",
                            Leader = true,
                            WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(hostPlayer, hostState)
                        }
                    },
                    new DlcRoomFightParticipant
                    {
                        PlayerId = guestUid,
                        ControllerId = 2,
                        PeerId = guestPeer,
                        WireUid = guestWireUid,
                        IsLocal = false,
                        MainSession = null,
                        PlayerData = new DlcRoomPlayerData
                        {
                            Id = guestUid,
                            Name = "CoopGuest",
                            Leader = false,
                            WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(guestPlayer, guestState)
                        }
                    }
                ]
            };

            var hostSessionObj = DlcFightManager.LaunchFromRoom(spec);
            var hostNotify = ReadHarnessPush<NewJoinWorldNotify>(hostMain, nameof(NewJoinWorldNotify));
            AssertTrue(!string.IsNullOrEmpty(capturedStartPayload), "Host dispatched relink_fight_start payload");

            // Deliver relink_fight_start to Guest side under distinct in-process fightId so Host & Guest sessions coexist.
            guestFightId = "fight-p3-a-guest";
            string guestPayload = capturedStartPayload!.Replace($"\"FightId\":\"{hostFightId}\"", $"\"FightId\":\"{guestFightId}\"");
            DlcFightManager.OnRemoteFightStartReceived(hostPeer, hostWireUid, "p3-room-1", guestFightId, guestPayload);
            var guestNotify = ReadHarnessPush<NewJoinWorldNotify>(guestMain, nameof(NewJoinWorldNotify));

            // Host joins first -> ready barrier holds JoinWorldResponse until Guest joins!
            SendHarnessRequest(hostFight, nameof(JoinWorldRequest), 1, new JoinWorldRequest
            {
                WorldNo = hostNotify.WorldNo,
                PlayerId = (int)hostUid,
                Token = hostNotify.Token
            });
            Thread.Sleep(60);
            AssertEqual(false, hostSessionObj.IsBarrierReleased, "Ready barrier holds Host JoinWorldResponse until Guest connects");

            // Guest joins -> barrier releases for BOTH!
            SendHarnessRequest(guestFight, nameof(JoinWorldRequest), 1, new JoinWorldRequest
            {
                WorldNo = guestNotify.WorldNo,
                PlayerId = (int)guestUid,
                Token = guestNotify.Token
            });

            byte[] hostJoinBytes = ReadHarnessResponseBytes(hostFight, nameof(JoinWorldResponse));
            byte[] guestJoinBytes = ReadHarnessResponseBytes(guestFight, nameof(JoinWorldResponse));
            var hostJoinDict = MessagePackSerializer.Deserialize<Dictionary<object, object?>>(hostJoinBytes, Packet.InboundOptions);
            var guestJoinDict = MessagePackSerializer.Deserialize<Dictionary<object, object?>>(guestJoinBytes, Packet.InboundOptions);
            var hostWorld = (Dictionary<object, object?>)hostJoinDict["WorldData"]!;
            var guestWorld = (Dictionary<object, object?>)guestJoinDict["WorldData"]!;
            AssertEqual(true, (bool)hostWorld["IsLocalDebug"]!, "Host IsLocalDebug=true");
            AssertEqual(false, (bool)guestWorld["IsLocalDebug"]!, "Guest IsLocalDebug=false");
            AssertEqual(2, ((object?[])hostWorld["Players"]!).Length, "WorldData contains 2 players");
            AssertRepFightResultData(
                MessagePackSerializer.Deserialize<object?[]>((byte[])((Dictionary<object, object?>)hostJoinDict["JoinWorldData"]!)["FightSerializeData"]!, Packet.InboundOptions),
                expectedPlayerIds: [unchecked((int)hostUid), unchecked((int)guestWireUid)],
                expectedRoomId: "p3-room-1",
                expectedFightUid: hostFightId,
                label: "Phase 3 Co-op Host JoinWorldResponse");
            AssertRepFightResultData(
                MessagePackSerializer.Deserialize<object?[]>((byte[])((Dictionary<object, object?>)guestJoinDict["JoinWorldData"]!)["FightSerializeData"]!, Packet.InboundOptions),
                expectedPlayerIds: [unchecked((int)hostWireUid), unchecked((int)guestUid)],
                expectedRoomId: "p3-room-1",
                expectedFightUid: guestFightId!,
                label: "Phase 3 Co-op Guest JoinWorldResponse");
            AssertRepLevelSeededOnlineManagers(
                MessagePackSerializer.Deserialize<object?[]>((byte[])((Dictionary<object, object?>)hostJoinDict["JoinWorldData"]!)["LevelSerializeData"]!, Packet.InboundOptions),
                expectedLevelId: 9002, expectedControllerCount: 2, expectedEnterType: 1, "Phase 3 Co-op Host JoinWorldResponse");
            AssertRepLevelSeededOnlineManagers(
                MessagePackSerializer.Deserialize<object?[]>((byte[])((Dictionary<object, object?>)guestJoinDict["JoinWorldData"]!)["LevelSerializeData"]!, Packet.InboundOptions),
                expectedLevelId: 9002, expectedControllerCount: 2, expectedEnterType: 1, "Phase 3 Co-op Guest JoinWorldResponse");

            // Host replicates XLevelProcess (1), Wrestle2 (20), SkipVote (21), Boss (30) -> Guest receives bit-identical frames!
            byte[] levelProcRep = BuildTestActorReplicate("XLevelProcess", 1, 9002, 1, null);
            byte[] bossRep = BuildTestActorReplicate("XNpc", 1, 9002, 30, BuildMinimalRepNpc(8007, camp: 2, isPlayer: false));
            hostFight.SendClientPush("XRpcActorReplicate", levelProcRep);
            hostFight.SendClientPush("XRpcActorReplicate", BuildTestActorReplicate("XGamePlayWrestle2", 1, 9002, 20, null));
            hostFight.SendClientPush("XRpcActorReplicate", BuildTestActorReplicate("XGamePlaySkipVote", 1, 9002, 21, null));
            hostFight.SendClientPush("XRpcActorReplicate", bossRep);

            byte[] guestGotLevelProc = ReadHarnessRawPush(guestFight, "XRpcActorReplicate");
            AssertTrue(guestGotLevelProc.SequenceEqual(levelProcRep), "Guest receives bit-identical XLevelProcess replicate");
            _ = ReadHarnessRawPush(guestFight, "XRpcActorReplicate"); // Wrestle2
            _ = ReadHarnessRawPush(guestFight, "XRpcActorReplicate"); // SkipVote
            byte[] guestGotBoss = ReadHarnessRawPush(guestFight, "XRpcActorReplicate");
            AssertTrue(guestGotBoss.SequenceEqual(bossRep), "Guest receives bit-identical Boss replicate");

            // Guest replicates its XNpc (40) & sends RpcMagic hitting Boss (30) -> routed strictly to Host controller 1!
            byte[] guestNpcRep = BuildTestActorReplicate("XNpc", 2, 9002, 40, BuildMinimalRepNpc(1052, camp: 1, isPlayer: true));
            guestFight.SendClientPush("XRpcActorReplicate", guestNpcRep);
            byte[] hostGotGuestNpc = ReadHarnessRawPush(hostFight, "XRpcActorReplicate");
            AssertTrue(hostGotGuestNpc.SequenceEqual(guestNpcRep), "Host receives Guest XNpc replicate");

            byte[] magicToBoss = DlcFightXRpcCodec.BuildCommon(
                "RpcMagic",
                BigWorldXRpc.Args(9002, 2, 40, 30, 0, 1, 1001, false, false, 0, null, 0, 0),
                9002, targetControllerId: 0, controllerId: 2);
            guestFight.SendClientPush("XRpcCommon", magicToBoss);
            var hostGotMagic = ReadHarnessXRpcPush(hostFight, "XRpcCommon", "RpcMagic");
            AssertEqual((byte)2, hostGotMagic.ControllerId, "Host receives Guest RpcMagic on Boss");
            AssertTrue(routedMagicTargets.Contains((2, 1)), "Guest RpcMagic targeting Boss routed strictly to Host controller 1");

            // Guest triggers Wrestle2 -> Host arbitrates & broadcasts FlowState + TWrestleState to BOTH Host and Guest!
            guestFight.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction(
                "RpcWrestle2ReqEnter", BigWorldXRpc.Args(30, 40, 1), 9002, 20, targetControllerId: 0, controllerId: 2));
            AssertEqual(DlcFightWrestle2Arbitrator.FlowTWrestle, ReadArgInt(ReadHarnessXRpcPush(hostFight, "XRpcActorAction", "RpcWrestle2FlowState").Args, 0), "Host gets Wrestle2 FlowState");
            AssertEqual(DlcFightWrestle2Arbitrator.FlowTWrestle, ReadArgInt(ReadHarnessXRpcPush(guestFight, "XRpcActorAction", "RpcWrestle2FlowState").Args, 0), "Guest gets Wrestle2 FlowState");
            _ = ReadHarnessXRpcPush(hostFight, "XRpcActorAction", "RpcWrestle2TWrestleState");
            _ = ReadHarnessXRpcPush(guestFight, "XRpcActorAction", "RpcWrestle2TWrestleState");

            // 2-Player SkipVote: Host votes (1/2) -> not passed yet; Guest votes (2/2) -> passed!
            hostFight.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction(
                "RpcSkipVoteBegin", BigWorldXRpc.Args(), 9002, 21, targetControllerId: 0, controllerId: 1));
            _ = ReadHarnessXRpcPush(hostFight, "XRpcActorAction", "RpcSkipVoteState");
            _ = ReadHarnessXRpcPush(guestFight, "XRpcActorAction", "RpcSkipVoteState");

            hostFight.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction(
                "RpcSkipVoteReq", BigWorldXRpc.Args((int)hostUid), 9002, 21, targetControllerId: 0, controllerId: 1));
            var sv1 = ReadHarnessXRpcPush(hostFight, "XRpcActorAction", "RpcSkipVoteState");
            AssertEqual(1, ReadArgInt(sv1.Args, 1), "SkipVote VotedCount=1");
            AssertEqual(2, ReadArgInt(sv1.Args, 2), "SkipVote TargetCount=2");
            AssertEqual(false, ReadArgBool(sv1.Args, 3), "SkipVote not passed after 1/2");
            _ = ReadHarnessXRpcPush(guestFight, "XRpcActorAction", "RpcSkipVoteState");

            guestFight.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction(
                "RpcSkipVoteReq", BigWorldXRpc.Args((int)guestUid), 9002, 21, targetControllerId: 0, controllerId: 2));
            var sv2Host = ReadHarnessXRpcPush(hostFight, "XRpcActorAction", "RpcSkipVoteState");
            var sv2Guest = ReadHarnessXRpcPush(guestFight, "XRpcActorAction", "RpcSkipVoteState");
            AssertEqual(true, ReadArgBool(sv2Host.Args, 3), "Host sees SkipVote passed on 2/2");
            AssertEqual(true, ReadArgBool(sv2Guest.Args, 3), "Guest sees SkipVote passed on 2/2");

            // Host wins -> BOTH Host and Guest receive RelinkFightDropNotify, RpcFinishFight, AND local DlcBossSettleResponse!
            simClock += 30.0;
            hostFight.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction(
                "RpcLevelSetMemory", BigWorldXRpc.Args(1, 133027, 1, 0f), 9002, 1, targetControllerId: 0, controllerId: 1));

            _ = ReadHarnessXRpcPush(hostFight, "XRpcCommon", "RpcLevelSettleResult");
            _ = ReadHarnessXRpcPush(guestFight, "XRpcCommon", "RpcLevelSettleResult");
            _ = ReadHarnessPush<RelinkFightDropNotify>(hostFight, nameof(RelinkFightDropNotify));
            _ = ReadHarnessPush<RelinkFightDropNotify>(guestFight, nameof(RelinkFightDropNotify));

            var hostBossSettle = ReadHarnessPush<DlcBossSettleResponse>(hostMain, nameof(DlcBossSettleResponse));
            var guestBossSettle = ReadHarnessPush<DlcBossSettleResponse>(guestMain, nameof(DlcBossSettleResponse));
            AssertEqual(true, hostBossSettle.SettleData.ResultData.IsPlayerWin, "Host main session receives DlcBossSettleResponse");
            AssertEqual(0, hostBossSettle.SettleData.ResultData.SettleState, "Co-op Host SettleState is None (0)");
            AssertTrue(hostBossSettle.SettleData.ResultData.PlayerData.ContainsKey(hostUid), "Co-op Host ResultData.PlayerData includes Host UID");
            AssertTrue(hostBossSettle.SettleData.ResultData.PlayerData.ContainsKey(guestWireUid), "Co-op Host ResultData.PlayerData includes Guest WireUid");
            AssertEqual(true, guestBossSettle.SettleData.ResultData.IsPlayerWin, "Guest main session receives DlcBossSettleResponse");
            AssertEqual(0, guestBossSettle.SettleData.ResultData.SettleState, "Co-op Guest SettleState is None (0)");
            AssertTrue(guestBossSettle.SettleData.ResultData.PlayerData.ContainsKey(guestUid), "Co-op Guest ResultData.PlayerData includes Guest UID");
            AssertTrue(guestBossSettle.SettleData.ResultData.PlayerData.ContainsKey(hostWireUid), "Co-op Guest ResultData.PlayerData includes Host WireUid");
            AssertTrue(LoadRelinkFightTestPlayer(guestUid).DlcRelink.Levels[9002].FirstPass, "Guest persisted level 9002 win locally");
            AssertTrue(p2pJoinedIds.Count >= 2 && p2pLeftIds.Contains(hostFightId) && p2pLeftIds.Contains(guestFightId),
                "Both Host and Guest invoked P2PBridge join/leave cleanly");
            AssertTrue(DlcFightManager.GetFightById(guestFightId) is null, "Guest fight session auto-unregistered on FightFinishNotify");
        }
        finally
        {
            CleanupRelinkFightTestPlayer(hostUid);
            CleanupRelinkFightTestPlayer(guestUid);
        }
    }

    private static void RunPhase3LateJoinReplayScenario()
    {
        DlcFightManager.ResetForTests();
        P2PBridge.ResetForTests();
        DlcFightManager.EnsureInitialized();
        DlcFightManager.EnableBackgroundWrestleTick = false;
        DlcFightManager.ReadyBarrierTimeoutMsOverride = 0; // Manual barrier release

        const long hostUid = 98_311;
        const long guestUid = 98_312;
        CleanupRelinkFightTestPlayer(hostUid);
        CleanupRelinkFightTestPlayer(guestUid);

        (Player p1, Inventory i1, Character c1) = CreateAndInsertRelinkFightPlayer(hostUid, "H");
        var s1 = DlcRelinkModule.EnsureState(p1, DlcRelinkModule.Clock(), out _); p1.Save();
        (Player p2, Inventory i2, Character c2) = CreateAndInsertRelinkFightPlayer(guestUid, "G");
        var s2 = DlcRelinkModule.EnsureState(p2, DlcRelinkModule.Clock(), out _); p2.Save();

        using var m1 = new LoopbackSessionHarness(c1, p1, i1, "late-m1", true, true);
        using var m2 = new LoopbackSessionHarness(c2, p2, i2, "late-m2", true, true);
        using var f1 = new LoopbackSessionHarness(c1, p1, i1, "late-f1", true, false, encrypted: false);
        using var f2 = new LoopbackSessionHarness(c2, p2, i2, "late-f2", true, false, encrypted: false);

        try
        {
            var fight = DlcFightManager.LaunchFromRoom(new DlcRoomFightLaunchSpec
            {
                RoomId = "late-room",
                FightId = "late-fight",
                WorldId = 902,
                LevelId = 9002,
                SubMode = DlcRelinkModule.RoomSubModeCasual,
                Participants =
                [
                    new DlcRoomFightParticipant { PlayerId = hostUid, ControllerId = 1, IsLocal = true, MainSession = m1.Session, PlayerData = new DlcRoomPlayerData { Id = hostUid, Name = "H", Leader = true, WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(p1, s1) } },
                    new DlcRoomFightParticipant { PlayerId = guestUid, ControllerId = 2, IsLocal = true, MainSession = m2.Session, PlayerData = new DlcRoomPlayerData { Id = guestUid, Name = "G", Leader = false, WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(p2, s2) } }
                ]
            });

            var n1 = ReadHarnessPush<NewJoinWorldNotify>(m1, nameof(NewJoinWorldNotify));
            var n2 = ReadHarnessPush<NewJoinWorldNotify>(m2, nameof(NewJoinWorldNotify));

            // Host connects and barrier times out / releases BEFORE Guest joins.
            SendHarnessRequest(f1, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = n1.WorldNo, PlayerId = (int)hostUid, Token = n1.Token });
            Thread.Sleep(30);
            fight.ReleaseReadyBarrier(timedOut: true);
            _ = ReadHarnessResponseBytes(f1, nameof(JoinWorldResponse));

            // Host replicates XLevelProcess (1) and Boss (30) while Guest hasn't connected yet.
            byte[] levelProc = BuildTestActorReplicate("XLevelProcess", 1, 9002, 1, null);
            byte[] boss = BuildTestActorReplicate("XNpc", 1, 9002, 30, BuildMinimalRepNpc(8007, 2, false));
            f1.SendClientPush("XRpcActorReplicate", levelProc);
            f1.SendClientPush("XRpcActorReplicate", boss);
            Thread.Sleep(50);

            // Now late Guest connects -> MUST receive JoinWorldResponse FIRST, then replayed UUID 1 & Boss 30!
            SendHarnessRequest(f2, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = n2.WorldNo, PlayerId = (int)guestUid, Token = n2.Token });
            _ = ReadHarnessResponseBytes(f2, nameof(JoinWorldResponse));
            byte[] replayed1 = ReadHarnessRawPush(f2, "XRpcActorReplicate");
            byte[] replayed2 = ReadHarnessRawPush(f2, "XRpcActorReplicate");
            AssertTrue(replayed1.SequenceEqual(levelProc), "Late Guest receives replayed XLevelProcess UUID 1");
            AssertTrue(replayed2.SequenceEqual(boss), "Late Guest receives replayed Boss XNpc");
            Thread.Sleep(40);
            AssertEqual(false, f2.TryReadAvailablePacket("late-dup-check", out _), "Late Guest receives NO duplicate XRpcActorReplicate frames");
        }
        finally
        {
            CleanupRelinkFightTestPlayer(hostUid);
            CleanupRelinkFightTestPlayer(guestUid);
        }
    }

    private static void RunPhase3DisconnectCleanupScenario()
    {
        DlcFightManager.ResetForTests();
        P2PBridge.ResetForTests();
        DlcFightManager.EnsureInitialized();
        DlcFightManager.EnableBackgroundWrestleTick = false;
        DlcFightManager.ReadyBarrierTimeoutMsOverride = 5000;

        const long hostUid = 98_321;
        const long g2Uid = 98_322;
        const long g3Uid = 98_323;
        const string hostPeer = "1111111111111111111111111111111111111111111111111111111111111111";
        const string g3Peer = "3333333333333333333333333333333333333333333333333333333333333333";
        CleanupRelinkFightTestPlayer(hostUid);
        CleanupRelinkFightTestPlayer(g2Uid);
        CleanupRelinkFightTestPlayer(g3Uid);

        (Player p1, Inventory i1, Character c1) = CreateAndInsertRelinkFightPlayer(hostUid, "H");
        var s1 = DlcRelinkModule.EnsureState(p1, DlcRelinkModule.Clock(), out _); p1.Save();
        (Player p2, Inventory i2, Character c2) = CreateAndInsertRelinkFightPlayer(g2Uid, "G2");
        var s2 = DlcRelinkModule.EnsureState(p2, DlcRelinkModule.Clock(), out _); p2.Save();
        (Player p3, _, _) = CreateAndInsertRelinkFightPlayer(g3Uid, "G3");
        var s3 = DlcRelinkModule.EnsureState(p3, DlcRelinkModule.Clock(), out _); p3.Save();

        using var m1 = new LoopbackSessionHarness(c1, p1, i1, "dc-m1", true, true);
        using var m2 = new LoopbackSessionHarness(c2, p2, i2, "dc-m2", true, true);
        using var f1 = new LoopbackSessionHarness(c1, p1, i1, "dc-f1", true, false, encrypted: false);
        using var f2 = new LoopbackSessionHarness(c2, p2, i2, "dc-f2", true, false, encrypted: false);

        try
        {
            P2PBridge.JoinRelinkFightOverride = (_, _, _) => true;
            P2PBridge.LeaveRelinkFightOverride = _ => true;
            P2PBridge.SendRelinkFightStartOverride = (_, _, _, _) => true;
            P2PBridge.SendRelinkFightFrameOverride = (_, _, _, _, _) => true;

            var fight = DlcFightManager.LaunchFromRoom(new DlcRoomFightLaunchSpec
            {
                RoomId = "dc-room",
                FightId = "dc-fight",
                WorldId = 902,
                LevelId = 9002,
                SubMode = DlcRelinkModule.RoomSubModeCasual,
                HostPeerId = hostPeer,
                Participants =
                [
                    new DlcRoomFightParticipant { PlayerId = hostUid, ControllerId = 1, PeerId = hostPeer, IsLocal = true, MainSession = m1.Session, PlayerData = new DlcRoomPlayerData { Id = hostUid, Name = "H", Leader = true, WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(p1, s1) } },
                    new DlcRoomFightParticipant { PlayerId = g2Uid, ControllerId = 2, IsLocal = true, MainSession = m2.Session, PlayerData = new DlcRoomPlayerData { Id = g2Uid, Name = "G2", Leader = false, WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(p2, s2) } },
                    new DlcRoomFightParticipant { PlayerId = g3Uid, ControllerId = 3, PeerId = g3Peer, IsLocal = false, MainSession = null, PlayerData = new DlcRoomPlayerData { Id = g3Uid, Name = "G3", Leader = false, WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(p3, s3) } }
                ]
            });

            var n1 = ReadHarnessPush<NewJoinWorldNotify>(m1, nameof(NewJoinWorldNotify));
            var n2 = ReadHarnessPush<NewJoinWorldNotify>(m2, nameof(NewJoinWorldNotify));
            SendHarnessRequest(f1, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = n1.WorldNo, PlayerId = (int)hostUid, Token = n1.Token });
            SendHarnessRequest(f2, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = n2.WorldNo, PlayerId = (int)g2Uid, Token = n2.Token });
            fight.HandleRemoteP2PFrame(g3Peer, 3, 1, DlcFightSession.ControlPeerJoined, []);
            _ = ReadHarnessResponseBytes(f1, nameof(JoinWorldResponse));
            _ = ReadHarnessResponseBytes(f2, nameof(JoinWorldResponse));

            // Setup Wrestle2 (with G3 as TRole UUID 50) & SkipVote (with Host + G2 already voted 2/3).
            f1.SendClientPush("XRpcActorReplicate", BuildTestActorReplicate("XGamePlayWrestle2", 1, 9002, 20, null));
            f1.SendClientPush("XRpcActorReplicate", BuildTestActorReplicate("XGamePlaySkipVote", 1, 9002, 21, null));
            f1.SendClientPush("XRpcActorReplicate", BuildTestActorReplicate("XNpc", 1, 9002, 30, BuildMinimalRepNpc(8007, 2, false)));
            fight.HandleRemoteP2PFrame(g3Peer, 3, 0, "XRpcActorReplicate", BuildTestActorReplicate("XNpc", 3, 9002, 50, BuildMinimalRepNpc(1052, 1, true)));
            f1.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction("RpcWrestle2ReqEnter", BigWorldXRpc.Args(30, 50, 1), 9002, 20, 0, 1));
            _ = ReadHarnessXRpcPush(f1, "XRpcActorAction", "RpcWrestle2FlowState");
            _ = ReadHarnessXRpcPush(f1, "XRpcActorAction", "RpcWrestle2TWrestleState");

            f1.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction("RpcSkipVoteBegin", BigWorldXRpc.Args(), 9002, 21, 0, 1));
            _ = ReadHarnessXRpcPush(f1, "XRpcActorAction", "RpcSkipVoteState");
            f1.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction("RpcSkipVoteReq", BigWorldXRpc.Args((int)hostUid), 9002, 21, 0, 1));
            _ = ReadHarnessXRpcPush(f1, "XRpcActorAction", "RpcSkipVoteState");
            f2.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction("RpcSkipVoteReq", BigWorldXRpc.Args((int)g2Uid), 9002, 21, 0, 2));
            var beforeDrop = ReadHarnessXRpcPush(f1, "XRpcActorAction", "RpcSkipVoteState");
            AssertEqual(false, ReadArgBool(beforeDrop.Args, 3), "2/3 votes has not passed yet");

            // Guest 3 disconnects! Expect: Wrestle2 Abort(TRoleOffline=5), SkipVote passes (2/2), RpcControllerLeaveLevel(9002, 3)!
            fight.HandleRemotePeerDisconnected(g3Peer, 3, "disconnected");

            var abortSettle = ReadHarnessXRpcPush(f1, "XRpcActorAction", "RpcWrestle2Settle");
            AssertEqual(DlcFightWrestle2Arbitrator.SettleAbort, ReadArgInt(abortSettle.Args, 0), "Wrestle2 aborts on TRole disconnect");
            AssertEqual(DlcFightWrestle2Arbitrator.AbortTRoleOffline, ReadArgInt(abortSettle.Args, 2), "AbortReason is TRoleOffline (5)");

            var afterDropVote = ReadHarnessXRpcPush(f1, "XRpcActorAction", "RpcSkipVoteState");
            AssertEqual(true, ReadArgBool(afterDropVote.Args, 3), "SkipVote passes (2/2) after Guest 3 drops");

            var leaveLevel = ReadHarnessXRpcPush(f1, "XRpcCommon", "RpcControllerLeaveLevel");
            AssertEqual(9002, ReadArgInt(leaveLevel.Args, 0), "RpcControllerLeaveLevel level=9002");
            AssertEqual(3, ReadArgInt(leaveLevel.Args, 1), "RpcControllerLeaveLevel controllerId=3");
            AssertEqual(false, fight.IsDisposed, "Fight stays alive after Guest drop");

            // Host disconnect test on a Guest-side session.
            bool guestLeftP2P = false;
            P2PBridge.LeaveRelinkFightOverride = fid => { if (fid == "guest-hostdrop") guestLeftP2P = true; return true; };
            DlcFightManager.LocalMainSessionResolverOverride = _ => m2.Session;
            using var gf = new LoopbackSessionHarness(CreateDrawCompatibilityCharacter(g2Uid), p2, CreateDrawCompatibilityInventory(g2Uid, []), "dc-gf", true, false, encrypted: false);
            string startJson = Newtonsoft.Json.JsonConvert.SerializeObject(new
            {
                FightId = "guest-hostdrop",
                RoomId = "r-hd",
                WorldId = 902,
                LevelId = 9002,
                SubMode = 0,
                ChallengeRankId = 0,
                ServerSeed = 42,
                TargetControllerId = (byte)2,
                GuestToken = "tok-hd",
                Participants = new object[]
                {
                    new { ControllerId = (byte)1, LocalPlayerId = hostUid, WireUid = 101u, PeerId = hostPeer, Name = "H", IsLeader = true, Seed = 1 },
                    new { ControllerId = (byte)2, LocalPlayerId = g2Uid, WireUid = 102u, PeerId = g3Peer, Name = "G2", IsLeader = false, Seed = 2 }
                }
            });
            DlcFightManager.OnRemoteFightStartReceived(hostPeer, 101u, "r-hd", "guest-hostdrop", startJson);
            var gn = ReadHarnessPush<NewJoinWorldNotify>(m2, nameof(NewJoinWorldNotify));
            SendHarnessRequest(gf, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = gn.WorldNo, PlayerId = (int)g2Uid, Token = gn.Token });
            var guestSessionObj = DlcFightManager.GetFightById("guest-hostdrop")!;
            guestSessionObj.ReleaseReadyBarrier();
            _ = ReadHarnessResponseBytes(gf, nameof(JoinWorldResponse));

            guestSessionObj.HandleRemotePeerDisconnected(hostPeer, 1, "disconnected");
            _ = ReadHarnessXRpcPush(gf, "XRpcCommon", "RpcFinishFight");
            _ = ReadHarnessPush<FightFinishNotify>(gf, nameof(FightFinishNotify));
            AssertEqual(true, guestLeftP2P, "Guest leaves P2P fight cleanly when Host disconnects");
            AssertEqual(true, guestSessionObj.IsDisposed, "Guest fight session disposed on Host disconnect");
        }
        finally
        {
            CleanupRelinkFightTestPlayer(hostUid);
            CleanupRelinkFightTestPlayer(g2Uid);
            CleanupRelinkFightTestPlayer(g3Uid);
        }
    }

    private static void ValidateReviewHardeningScenarios()
    {
        // 1. Shared local DB UID (both Host & Guest have UID 98401) + P2P late-join (zero duplicate replay)
        //    + spoofed P2P frame rejection + self-target loopback + untargeted AoE RpcMagic broadcast
        //    + XRpcMerger 2-value unpacking + Guest FinalRanking publishToP2P=false.
        DlcFightManager.ResetForTests();
        DlcRoomModule.ResetAllRoomsForTests();
        P2PBridge.ResetForTests();
        DlcFightManager.EnsureInitialized();

        double simClock = 500.0;
        DlcFightManager.ClockSeconds = () => simClock;
        DlcFightManager.EnableBackgroundWrestleTick = false;
        DlcFightManager.PostSettleFinishDelayMsOverride = 0;
        DlcFightManager.ReadyBarrierTimeoutMsOverride = 0;

        const long sharedUid = 98_401;
        const string hostPeer = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string guest2Peer = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        const string guest3Peer = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
        const uint hostWireUid = 0x4005_0001u;
        const uint guest2WireUid = 0x4005_0002u;
        const uint guest3WireUid = 0x4005_0003u;
        CleanupRelinkFightTestPlayer(sharedUid);
        DeleteRelinkFightTestFinalRankingEntries(sharedUid, hostWireUid, guest2WireUid, guest3WireUid);

        (Player hostPlayer, Inventory hostInv, Character hostChar) = CreateAndInsertRelinkFightPlayer(sharedUid, "SharedUidHost");
        var hostState = DlcRelinkModule.EnsureState(hostPlayer, DlcRelinkModule.Clock(), out _);
        hostPlayer.Save();

        // In-memory distinct Guest player object with the SAME local DB UID (98401) simulating a second machine.
        Player guestPlayer = CreateDrawCompatibilityPlayer(sharedUid);
        guestPlayer.Id = hostPlayer.Id;
        guestPlayer.PlayerData.Name = "SharedUidGuest";
        var guestState = DlcRelinkModule.EnsureState(guestPlayer, DlcRelinkModule.Clock(), out _);
        Inventory guestInv = CreateDrawCompatibilityInventory(sharedUid, []);
        guestInv.Id = hostInv.Id;
        Character guestChar = CreateDrawCompatibilityCharacter(sharedUid);

        using var hostMain = new LoopbackSessionHarness(hostChar, hostPlayer, hostInv, "hard-h-main", true, true);
        using var guestMain = new LoopbackSessionHarness(guestChar, guestPlayer, guestInv, "hard-g-main", true, true);
        using var hostFight = new LoopbackSessionHarness(hostChar, hostPlayer, hostInv, "hard-h-fight", true, false, encrypted: false);
        using var guestFight = new LoopbackSessionHarness(guestChar, guestPlayer, guestInv, "hard-g-fight", true, false, encrypted: false);

        string? capturedStart = null;
        string hostFid = "hard-fight-host";
        string guestFid = "hard-fight-guest";
        var guestOutboundFrames = new List<(byte FromCtrl, byte ToCtrl, string Name)>();
        var p2pFramesToGuest = new List<string>();

        // Verify unsolicited relink_fight_start (no shadow room, no override) is rejected cleanly.
        DlcFightManager.LocalMainSessionResolverOverride = null;
        DlcFightManager.OnRemoteFightStartReceived(
            "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd",
            0x4009_9999u,
            "unsolicited-room",
            "unsolicited-fight",
            Newtonsoft.Json.JsonConvert.SerializeObject(new
            {
                FightId = "unsolicited-fight",
                RoomId = "unsolicited-room",
                WorldId = 902,
                LevelId = 9002,
                TargetControllerId = (byte)2,
                Participants = new object[]
                {
                    new { ControllerId = (byte)1, LocalPlayerId = 1L, WireUid = 1u, PeerId = hostPeer, Name = "Attacker" },
                    new { ControllerId = (byte)2, LocalPlayerId = sharedUid, WireUid = guest2WireUid, PeerId = guest2Peer, Name = "Victim" }
                }
            }));
        AssertTrue(DlcFightManager.GetFightById("unsolicited-fight") is null, "Unsolicited relink_fight_start without shadow room is rejected");

        DlcFightManager.LocalMainSessionResolverOverride = id => id == sharedUid || id == guest2WireUid ? guestMain.Session : null;
        P2PBridge.JoinRelinkFightOverride = (_, _, _) => true;
        P2PBridge.LeaveRelinkFightOverride = _ => true;
        P2PBridge.SendRelinkFightStartOverride = (peerId, _, _, payload) =>
        {
            if (peerId == guest2Peer) capturedStart = payload;
            return true;
        };
        P2PBridge.SendRelinkFightFrameOverride = (fid, fromCtrl, toCtrl, pktName, raw) =>
        {
            // Enforce AscNet.P2P/src/fight.rs:288 transport invariant: from_ctrl_id must match sender's local_ctrl_id!
            byte expectedLocalCtrl = fid == hostFid ? (byte)1 : (byte)2;
            AssertTrue(fromCtrl == 0 || fromCtrl == expectedLocalCtrl,
                $"SendRelinkFightFrame fromCtrlId {fromCtrl} must match AscNet.P2P local_ctrl_id {expectedLocalCtrl} for '{pktName}'");

            if (fid == hostFid && (toCtrl == 0 || toCtrl == 2))
            {
                p2pFramesToGuest.Add(pktName);
                DlcFightManager.GetFightById(guestFid)?.HandleRemoteP2PFrame(hostPeer, fromCtrl, toCtrl, pktName, raw);
            }
            else if (fid == guestFid)
            {
                guestOutboundFrames.Add((fromCtrl, toCtrl, pktName));
                if (toCtrl == 0 || toCtrl == 1)
                    DlcFightManager.GetFightById(hostFid)?.HandleRemoteP2PFrame(guest2Peer, fromCtrl, toCtrl, pktName, raw);
            }
            return true;
        };

        try
        {
            var hostFightObj = DlcFightManager.LaunchFromRoom(new DlcRoomFightLaunchSpec
            {
                RoomId = "hard-room",
                FightId = hostFid,
                WorldId = 902,
                LevelId = 9002,
                SubMode = DlcRelinkModule.RoomSubModeCasual,
                HostPeerId = hostPeer,
                Participants =
                [
                    new DlcRoomFightParticipant { PlayerId = sharedUid, ControllerId = 1, PeerId = hostPeer, WireUid = hostWireUid, IsLocal = true, MainSession = hostMain.Session, PlayerData = new DlcRoomPlayerData { Id = sharedUid, Name = "SharedUidHost", Leader = true, WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(hostPlayer, hostState) } },
                    new DlcRoomFightParticipant { PlayerId = guest2WireUid, ControllerId = 2, PeerId = guest2Peer, WireUid = guest2WireUid, IsLocal = false, MainSession = null, PlayerData = new DlcRoomPlayerData { Id = guest2WireUid, Name = "SharedUidGuest", Leader = false, WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(guestPlayer, guestState) } },
                    new DlcRoomFightParticipant { PlayerId = guest3WireUid, ControllerId = 3, PeerId = guest3Peer, WireUid = guest3WireUid, IsLocal = false, MainSession = null, PlayerData = new DlcRoomPlayerData { Id = guest3WireUid, Name = "SiblingGuest3", Leader = false, WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(guestPlayer, guestState) } }
                ]
            });
            var hn = ReadHarnessPush<NewJoinWorldNotify>(hostMain, nameof(NewJoinWorldNotify));

            // Launch Guest 2 session.
            string guestPayload = capturedStart!.Replace($"\"FightId\":\"{hostFid}\"", $"\"FightId\":\"{guestFid}\"");
            DlcFightManager.OnRemoteFightStartReceived(hostPeer, hostWireUid, "hard-room", guestFid, guestPayload);
            var gn = ReadHarnessPush<NewJoinWorldNotify>(guestMain, nameof(NewJoinWorldNotify));
            var guestFightObj = DlcFightManager.GetFightById(guestFid)!;

            // P2P Late-Join: Host joins, barrier times out & releases, Host replicates UUID 1 + SkipVote + Boss BEFORE Guest 2 joins!
            SendHarnessRequest(hostFight, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = hn.WorldNo, PlayerId = (int)sharedUid, Token = hn.Token });
            Thread.Sleep(30);
            hostFightObj.ReleaseReadyBarrier(timedOut: true);
            _ = ReadHarnessResponseBytes(hostFight, nameof(JoinWorldResponse));

            byte[] repUuid1 = BuildTestActorReplicate("XLevelProcess", 1, 9002, 1, null);
            byte[] repSkipVote = BuildTestActorReplicate("XGamePlaySkipVote", 1, 9002, 21, null);
            byte[] repWrestle = BuildTestActorReplicate("XGamePlayWrestle2", 1, 9002, 20, null);
            byte[] repBoss = BuildTestActorReplicate("XNpc", 1, 9002, 30, BuildMinimalRepNpc(8007, 2, false));
            hostFight.SendClientPush("XRpcActorReplicate", repUuid1);
            hostFight.SendClientPush("XRpcActorReplicate", repSkipVote);
            hostFight.SendClientPush("XRpcActorReplicate", repWrestle);
            hostFight.SendClientPush("XRpcActorReplicate", repBoss);
            Thread.Sleep(50);

            // Guest 2 joins late over P2P -> MUST receive JoinWorldResponse FIRST, then each replayed actor EXACTLY ONCE!
            SendHarnessRequest(guestFight, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = gn.WorldNo, PlayerId = (int)sharedUid, Token = gn.Token });
            _ = ReadHarnessResponseBytes(guestFight, nameof(JoinWorldResponse));
            AssertTrue(ReadHarnessRawPush(guestFight, "XRpcActorReplicate").SequenceEqual(repUuid1), "P2P late-join Guest gets UUID 1 once");
            AssertTrue(ReadHarnessRawPush(guestFight, "XRpcActorReplicate").SequenceEqual(repSkipVote), "P2P late-join Guest gets SkipVote once");
            AssertTrue(ReadHarnessRawPush(guestFight, "XRpcActorReplicate").SequenceEqual(repWrestle), "P2P late-join Guest gets Wrestle2 once");
            AssertTrue(ReadHarnessRawPush(guestFight, "XRpcActorReplicate").SequenceEqual(repBoss), "P2P late-join Guest gets Boss once");
            Thread.Sleep(40);
            AssertEqual(false, guestFight.TryReadAvailablePacket("p2p-late-dup", out _), "P2P late-join Guest gets ZERO duplicate replays");

            // Spoofed sibling Guest 3 frame tests:
            // - Forged ControlHostAbort / ControlRelinkSettle from Guest 3 on Guest 2 is dropped.
            guestFightObj.HandleRemoteP2PFrame(guest3Peer, 3, 2, DlcFightSession.ControlHostAbort, []);
            guestFightObj.HandleRemoteP2PFrame(guest3Peer, 15, 2, DlcFightSession.ControlHostAbort, []);
            AssertEqual(false, guestFightObj.IsDisposed, "Forged ControlHostAbort from sibling Guest 3 is rejected");
            // - Forged RpcLevelSetMemory(133027=1) from Guest 2 on Host is dropped.
            hostFightObj.HandleRemoteP2PFrame(guest2Peer, 2, 1, "XRpcActorAction",
                DlcFightXRpcCodec.BuildActorAction("RpcLevelSetMemory", BigWorldXRpc.Args(1, 133027, 1, 0f), 9002, 1, 0, 2));
            AssertEqual(false, hostFightObj.IsFightSettled, "Forged RpcLevelSetMemory from non-Host Guest is rejected");

            // Guest 2 self-targeted loopback (TargetControllerId == 2) & untargeted AoE RpcMagic (TargetUuid == 0 -> broadcast 0).
            byte[] selfTargeted = DlcFightXRpcCodec.BuildCommon("RpcCustomSelfPing", BigWorldXRpc.Args(77), 9002, targetControllerId: 2, controllerId: 2);
            guestFight.SendClientPush("XRpcCommon", selfTargeted);
            var selfLoop = ReadHarnessXRpcPush(guestFight, "XRpcCommon", "RpcCustomSelfPing");
            AssertEqual(77, ReadArgInt(selfLoop.Args, 0), "Guest self-targeted RPC loops back locally");

            byte[] aoeMagic = DlcFightXRpcCodec.BuildCommon("RpcMagic", BigWorldXRpc.Args(9002, 2, 40, 0, 0, 1, 1002, false, false, 0, null, 0, 0), 9002, targetControllerId: 0, controllerId: 2);
            guestFight.SendClientPush("XRpcCommon", aoeMagic);
            _ = ReadHarnessXRpcPush(hostFight, "XRpcCommon", "RpcMagic");
            AssertTrue(guestOutboundFrames.Any(f => f.FromCtrl == 2 && f.ToCtrl == 0 && f.Name == "XRpcCommon"),
                "Untargeted AoE RpcMagic from Guest broadcasts with toCtrlId=0 (reaches Host + sibling Guest)");

            // Shared-UID SkipVote (Host & Guest 2 both send local DB UID 98401; drop Guest 3 first -> 2 active -> passes 2/2!).
            hostFightObj.HandleRemotePeerDisconnected(guest3Peer, 3, "left");
            _ = ReadHarnessXRpcPush(hostFight, "XRpcCommon", "RpcControllerLeaveLevel");
            _ = ReadHarnessXRpcPush(guestFight, "XRpcCommon", "RpcControllerLeaveLevel");

            hostFight.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction("RpcSkipVoteBegin", BigWorldXRpc.Args(), 9002, 21, 0, 1));
            _ = ReadHarnessXRpcPush(hostFight, "XRpcActorAction", "RpcSkipVoteState");
            _ = ReadHarnessXRpcPush(guestFight, "XRpcActorAction", "RpcSkipVoteState");
            hostFight.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction("RpcSkipVoteReq", BigWorldXRpc.Args((int)sharedUid), 9002, 21, 0, 1));
            var svHalf = ReadHarnessXRpcPush(hostFight, "XRpcActorAction", "RpcSkipVoteState");
            AssertEqual(false, ReadArgBool(svHalf.Args, 3), "Shared-UID SkipVote 1/2 does not pass yet");
            _ = ReadHarnessXRpcPush(guestFight, "XRpcActorAction", "RpcSkipVoteState");
            guestFight.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction("RpcSkipVoteReq", BigWorldXRpc.Args((int)sharedUid), 9002, 21, 0, 2));
            var svDone = ReadHarnessXRpcPush(hostFight, "XRpcActorAction", "RpcSkipVoteState");
            AssertEqual(true, ReadArgBool(svDone.Args, 3), "Shared-UID SkipVote passes 2/2 because voters are keyed by ControllerId");
            _ = ReadHarnessXRpcPush(guestFight, "XRpcActorAction", "RpcSkipVoteState");

            // Wrestle2 late-QTE rejection + timeout fail (FailTimeoutBossHigher=2) via XRpcMerger 2-value unpacking!
            byte[] enterWrestle = DlcFightXRpcCodec.BuildActorAction("RpcWrestle2ReqEnter", BigWorldXRpc.Args(30, 31, 9045), 9002, 20, 0, 1);
            byte[] mergerBytes = BigWorldModule.Pack((ref MessagePackWriter w) =>
            {
                w.WriteArrayHeader(1);
                w.WriteArrayHeader(1);
                w.Write("XRpcActorAction"); // XRpcBaseFormatter: string immediately followed by positional array!
                w.WriteRaw(enterWrestle);
            });
            hostFight.SendClientPush("XRpcMerger", mergerBytes);
            _ = ReadHarnessXRpcPush(hostFight, "XRpcActorAction", "RpcWrestle2FlowState");
            _ = ReadHarnessXRpcPush(hostFight, "XRpcActorAction", "RpcWrestle2TWrestleState");
            // Advance past ActiveQteJudgeTime (0.6999s) but before EnterPerform end (1.2s) -> late QTE MUST be ignored!
            simClock += 0.85;
            hostFight.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction("RpcWrestle2ReqActiveQTE", BigWorldXRpc.Args(31), 9002, 20, 0, 1));
            simClock += 0.40; // past 1.2s -> EnterDash
            hostFightObj.TickArbitrators();
            var lateQteDash = ReadHarnessXRpcPush(hostFight, "XRpcActorAction", "RpcWrestle2TWrestleState");
            AssertEqual(false, ReadArgBool(lateQteDash.Args, 4), "Late ActiveQTE after ActiveQteJudgeDeadline is rejected");
            simClock += 0.65; // past Dash -> Clash (WrestleId 9045: initial 70, BossAutoGain 4 every 0.6s, MaxClashDuration 10s -> won't reach 0 in 10s!)
            hostFightObj.TickArbitrators();
            _ = ReadHarnessXRpcPush(hostFight, "XRpcActorAction", "RpcWrestle2TWrestleState");
            simClock += 10.1; // past MaxClashDuration=10.0 -> TimeoutBossHigher (2)!
            hostFightObj.TickArbitrators();
            var timeoutSettle = ReadHarnessXRpcPush(hostFight, "XRpcActorAction", "RpcWrestle2Settle");
            AssertEqual(DlcFightWrestle2Arbitrator.SettleFail, ReadArgInt(timeoutSettle.Args, 0), "Wrestle2 settles Fail on timeout");
            AssertEqual(DlcFightWrestle2Arbitrator.FailTimeoutBossHigher, ReadArgInt(timeoutSettle.Args, 1), "FailReason is TimeoutBossHigher (2)");

            // Host wins -> Guest 2 receives RelinkFightDropNotify & FightFinishNotify rewritten to Guest's local UID (98401, not WireUid)!
            hostFight.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction("RpcLevelSetMemory", BigWorldXRpc.Args(1, 133027, 1, 0f), 9002, 1, 0, 1));
            var gDrop = ReadHarnessPush<RelinkFightDropNotify>(guestFight, nameof(RelinkFightDropNotify));
            AssertEqual((int)sharedUid, gDrop.PlayerId, "Guest RelinkFightDropNotify PlayerId rewritten to local DB UID");
            var gFinish = ReadHarnessPush<FightFinishNotify>(guestFight, nameof(FightFinishNotify));
            AssertEqual((int)sharedUid, gFinish.PlayerId, "Guest FightFinishNotify PlayerId rewritten to local DB UID");
        }
        finally
        {
            CleanupRelinkFightTestPlayer(sharedUid);
        }

        // 2. Defeat with LevelMemory 133026 (BossLostHpPercent=40) grants scaled partial defeat currency.
        DlcFightManager.ResetForTests();
        P2PBridge.ResetForTests();
        DlcFightManager.EnsureInitialized();
        DlcFightManager.EnableBackgroundWrestleTick = false;
        DlcFightManager.PostSettleFinishDelayMsOverride = 0;

        const long defeatUid = 98_405;
        CleanupRelinkFightTestPlayer(defeatUid);
        (Player dp, Inventory dinv, Character dch) = CreateAndInsertRelinkFightPlayer(defeatUid, "DefeatTester");
        var ds = DlcRelinkModule.EnsureState(dp, DlcRelinkModule.Clock(), out _);
        dp.Save();
        using var dMain = new LoopbackSessionHarness(dch, dp, dinv, "def-m", true, true);
        using var dFight = new LoopbackSessionHarness(dch, dp, dinv, "def-f", true, false, encrypted: false);
        try
        {
            DlcFightManager.LaunchFromRoom(new DlcRoomFightLaunchSpec
            {
                RoomId = "def-r",
                FightId = "def-f1",
                WorldId = 902,
                LevelId = 9002,
                SubMode = DlcRelinkModule.RoomSubModeCasual,
                Participants =
                [
                    new DlcRoomFightParticipant { PlayerId = defeatUid, ControllerId = 1, IsLocal = true, MainSession = dMain.Session, PlayerData = new DlcRoomPlayerData { Id = defeatUid, Name = "DefeatTester", Leader = true, WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(dp, ds) } }
                ]
            });
            var dn = ReadHarnessPush<NewJoinWorldNotify>(dMain, nameof(NewJoinWorldNotify));
            SendHarnessRequest(dFight, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = dn.WorldNo, PlayerId = (int)defeatUid, Token = dn.Token });
            _ = ReadHarnessResponseBytes(dFight, nameof(JoinWorldResponse));

            dFight.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction("RpcLevelSetMemory", BigWorldXRpc.Args(1, 133026, 40, 0f), 9002, 1, 0, 1));
            dFight.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction("RpcLevelSetMemory", BigWorldXRpc.Args(1, 133027, 0, 0f), 9002, 1, 0, 1));

            var defSettle = ReadHarnessPush<DlcBossSettleResponse>(dMain, nameof(DlcBossSettleResponse));
            AssertEqual(false, defSettle.SettleData.ResultData.IsPlayerWin, "Defeat reports IsPlayerWin=false");
            AssertEqual(0, defSettle.SettleData.ResultData.SettleState, "Normal boss defeat reports SettleState=0 (None, not ForceExit=1)");
            AssertTrue(defSettle.SettleData.ResultData.PlayerData.TryGetValue(defeatUid, out var defPlayerData),
                "Normal defeat populates ResultData.PlayerData for local player");
            AssertEqual(false, defPlayerData!.IsWin, "Defeat PlayerData.IsWin is false");
            AssertEqual(true, defPlayerData.IsSettled, "Defeat PlayerData.IsSettled is true");
            AssertTrue(defPlayerData.SettleTime > 0, "Defeat PlayerData.SettleTime > 0");
            AssertEqual(0, defPlayerData.RelinkResultData.FinalRankingFailLevelId, "Casual defeat FinalRankingFailLevelId is 0");
            AssertTrue(defSettle.SettleData.RelinkSettleResult.RewardGoodsList.Count > 0, "Defeat with 40% boss HP lost awards scaled partial currency");
        }
        finally
        {
            CleanupRelinkFightTestPlayer(defeatUid);
        }

        // 2b. FinalRanking Stage-2 defeat reports SettleState=0 AND PlayerData[uid].RelinkResultData.FinalRankingFailLevelId == 9030!
        DlcFightManager.ResetForTests();
        P2PBridge.ResetForTests();
        DlcFightManager.EnsureInitialized();
        simClock = 550.0;
        DlcFightManager.ClockSeconds = () => simClock;
        DlcFightManager.EnableBackgroundWrestleTick = false;
        DlcFightManager.PostSettleFinishDelayMsOverride = 0;

        const long frDefeatUid = 98_406;
        CleanupRelinkFightTestPlayer(frDefeatUid);
        (Player frdp, Inventory frdinv, Character frdch) = CreateAndInsertRelinkFightPlayer(frDefeatUid, "RankDefeatTester");
        var frds = DlcRelinkModule.EnsureState(frdp, DlcRelinkModule.Clock(), out _);
        frds.FinalRankingId = 2;
        frds.FinalRankingScore = 350;
        frdp.Save();
        using var frdMain = new LoopbackSessionHarness(frdch, frdp, frdinv, "frdef-m", true, true);
        using var frdFight = new LoopbackSessionHarness(frdch, frdp, frdinv, "frdef-f", true, false, encrypted: false);
        try
        {
            DlcFightManager.LaunchFromRoom(new DlcRoomFightLaunchSpec
            {
                RoomId = "frdef-r",
                FightId = "frdef-f1",
                WorldId = 902,
                LevelId = 9025,
                SubMode = DlcRelinkModule.RoomSubModeRank,
                ChallengeRankId = 2,
                FinalRankingNodes =
                [
                    new() { NodeId = 2, LevelId = 9025, OrderIndex = 0 },
                    new() { NodeId = 3, LevelId = 9030, OrderIndex = 1 }
                ],
                Participants =
                [
                    new DlcRoomFightParticipant { PlayerId = frDefeatUid, ControllerId = 1, IsLocal = true, MainSession = frdMain.Session, PlayerData = new DlcRoomPlayerData { Id = frDefeatUid, Name = "RankDefeatTester", Leader = true, WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(frdp, frds) } }
                ]
            });
            var frdn = ReadHarnessPush<NewJoinWorldNotify>(frdMain, nameof(NewJoinWorldNotify));
            SendHarnessRequest(frdFight, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = frdn.WorldNo, PlayerId = frDefeatUid, Token = frdn.Token });
            _ = ReadHarnessResponseBytes(frdFight, nameof(JoinWorldResponse));

            // Clear stage 1 (9025), switch to stage 2 (9030), then lose stage 2!
            simClock += 12.0;
            frdFight.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction("RpcLevelSetMemory", BigWorldXRpc.Args(1, 40001, 1, 0f), 9025, 1, 0, 1));
            _ = ReadHarnessXRpcPush(frdFight, "XRpcCommon", "RpcLevelSettleResult");
            _ = ReadHarnessPush<RelinkFightDropNotify>(frdFight, nameof(RelinkFightDropNotify));
            frdFight.SendClientPush("XRpcCommon", DlcFightXRpcCodec.BuildCommon(
                "RpcPlayerSwitchLevelRequest",
                BigWorldXRpc.Args(1, 9025, 9030, new float[] { 0, 0, 0 }, new float[] { 0, 0, 0, 1 }, 0, 0, Array.Empty<int>(), true),
                9025, 0, 1));
            _ = ReadHarnessXRpcPush(frdFight, "XRpcCommon", "RpcPlayerSwitchLevelNotify");

            simClock += 18.0;
            frdFight.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction("RpcLevelSetMemory", BigWorldXRpc.Args(1, 133027, 0, 0f), 9030, 1, 0, 1));
            var frDefSettle = ReadHarnessPush<DlcBossSettleResponse>(frdMain, nameof(DlcBossSettleResponse));
            AssertEqual(false, frDefSettle.SettleData.ResultData.IsPlayerWin, "FinalRanking stage 2 defeat reports IsPlayerWin=false");
            AssertEqual(0, frDefSettle.SettleData.ResultData.SettleState, "FinalRanking stage 2 defeat reports SettleState=0 (None)");
            AssertTrue(frDefSettle.SettleData.ResultData.PlayerData.TryGetValue(frDefeatUid, out var frDefPlayer),
                "FinalRanking defeat populates ResultData.PlayerData");
            AssertEqual(9030, frDefPlayer!.RelinkResultData.FinalRankingFailLevelId,
                "FinalRanking stage 2 defeat populates FinalRankingFailLevelId=9030");
            AssertTrue(frDefPlayer.SettleTime >= 29, "FinalRanking stage 2 defeat SettleTime reflects total fight duration (~30s)");
        }
        finally
        {
            CleanupRelinkFightTestPlayer(frDefeatUid);
        }

        // 3. Shared-UID (10001 on both Host & Guest) FinalRanking co-op settle:
        //    Verify Guest persists viewer-mapped RankTeamMembers ([hostWireUid, sharedUid]) with publishToP2P=false
        //    and deduplicates cleanly against Host's P2P FinalRanking leaderboard entry!
        DlcFightManager.ResetForTests();
        P2PBridge.ResetForTests();
        DlcFightManager.EnsureInitialized();
        DlcFightManager.EnableBackgroundWrestleTick = false;
        DlcFightManager.PostSettleFinishDelayMsOverride = 0;

        const long frSharedUid = 98_410;
        const string frHostPeer = "1212121212121212121212121212121212121212121212121212121212121212";
        const string frGuestPeer = "3434343434343434343434343434343434343434343434343434343434343434";
        const uint frHostWire = 0x4006_0001u;
        const uint frGuestWire = 0x4006_0002u;
        string? origP2PEnvFr = Environment.GetEnvironmentVariable("ASCNET_P2P_ENABLED");
        CleanupRelinkFightTestPlayer(frSharedUid);
        DeleteRelinkFightTestFinalRankingEntries(frSharedUid, frHostWire, frGuestWire);

        (Player frGuestPlayer, Inventory frGuestInv, Character frGuestChar) = CreateAndInsertRelinkFightPlayer(frSharedUid, "SharedFrGuest");
        var frGuestState = DlcRelinkModule.EnsureState(frGuestPlayer, DlcRelinkModule.Clock(), out _);
        frGuestState.FinalRankingId = 2;
        frGuestState.FinalRankingScore = 400;
        frGuestPlayer.Save();

        using var frGuestMain = new LoopbackSessionHarness(frGuestChar, frGuestPlayer, frGuestInv, "fr-sh-gm", true, true);
        using var frGuestFight = new LoopbackSessionHarness(frGuestChar, frGuestPlayer, frGuestInv, "fr-sh-gf", true, false, encrypted: false);

        try
        {
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
            P2PBridge.SetConnectedForTests(true);
            P2PBridge.SetLocalIdentityForTests(frGuestPeer, frGuestWire);
            while (P2PBridge.TryDequeueOutboundCommandForTests(out _)) { }

            DlcFightManager.LocalMainSessionResolverOverride = id => id == frSharedUid || id == frGuestWire ? frGuestMain.Session : null;
            P2PBridge.JoinRelinkFightOverride = (_, _, _) => true;
            P2PBridge.LeaveRelinkFightOverride = _ => true;
            P2PBridge.SendRelinkFightFrameOverride = (_, fromCtrl, _, _, _) =>
            {
                AssertTrue(fromCtrl == 0 || fromCtrl == 2, "Guest outbound fromCtrlId must be 2");
                return true;
            };

            string frStartJson = Newtonsoft.Json.JsonConvert.SerializeObject(new
            {
                FightId = "fr-shared-guest",
                RoomId = "fr-shared-room",
                WorldId = 902,
                LevelId = 9025,
                SubMode = DlcRelinkModule.RoomSubModeRank,
                ChallengeRankId = 2,
                FinalRankingNodes = new[] { new { NodeId = 2, LevelId = 9025, OrderIndex = 0 } },
                ServerSeed = 99,
                TargetControllerId = (byte)2,
                GuestToken = "tok-fr-sh",
                Participants = new object[]
                {
                    new { ControllerId = (byte)1, LocalPlayerId = frSharedUid, WireUid = frHostWire, PeerId = frHostPeer, Name = "SharedFrHost", IsLeader = true, Seed = 1, NpcData = DlcRelinkModule.BuildRoomWorldNpcDto(frGuestPlayer, frGuestState) },
                    new { ControllerId = (byte)2, LocalPlayerId = frGuestWire, WireUid = frGuestWire, PeerId = frGuestPeer, Name = "SharedFrGuest", IsLeader = false, Seed = 2, NpcData = DlcRelinkModule.BuildRoomWorldNpcDto(frGuestPlayer, frGuestState) }
                }
            });

            DlcFightManager.OnRemoteFightStartReceived(frHostPeer, frHostWire, "fr-shared-room", "fr-shared-guest", frStartJson);
            var frGn = ReadHarnessPush<NewJoinWorldNotify>(frGuestMain, nameof(NewJoinWorldNotify));
            SendHarnessRequest(frGuestFight, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = frGn.WorldNo, PlayerId = (int)frSharedUid, Token = frGn.Token });
            var frGuestSession = DlcFightManager.GetFightById("fr-shared-guest")!;
            frGuestSession.HandleRemoteP2PFrame(frHostPeer, 1, 0, DlcFightSession.ControlStartBarrierRelease, []);
            _ = ReadHarnessResponseBytes(frGuestFight, nameof(JoinWorldResponse));

            // Deliver Host's ControlRelinkSettle (with fromCtrlId = 1 matching AscNet.P2P!).
            byte[] settlePayload = System.Text.Encoding.UTF8.GetBytes(Newtonsoft.Json.JsonConvert.SerializeObject(new
            {
                IsWin = true,
                FinishTimeSeconds = 42,
                BossLostHpPercent = 100,
                TeamScore = 3200L,
                FinalLevelId = 9025,
                ClearedLevelIds = new[] { 9025 }
            }));
            frGuestSession.HandleRemoteP2PFrame(frHostPeer, 1, 0, DlcFightSession.ControlRelinkSettle, settlePayload);

            var frGuestBossSettle = ReadHarnessPush<DlcBossSettleResponse>(frGuestMain, nameof(DlcBossSettleResponse));
            AssertTrue(frGuestBossSettle.SettleData.RelinkSettleResult.FinalRankingSettle is not null, "Guest receives FinalRanking settle");

            // Guest MUST pass publishToP2P=false (zero outbound publish_score).
            bool guestPublishedScore = false;
            while (P2PBridge.TryDequeueOutboundCommandForTests(out string line))
            {
                if (line.Contains("\"publish_score\"", StringComparison.Ordinal))
                    guestPublishedScore = true;
            }
            AssertEqual(false, guestPublishedScore, "Guest FinalRanking settle must NOT publish_score to P2P");

            // Guest's persisted FinalRanking DB row MUST map Host -> frHostWire and Guest -> frSharedUid (not duplicate 98410!).
            var savedEntry = DlcRelinkFinalRankingEntry.Collection
                .Find(BuildRelinkFightTestFinalRankingFilter(frSharedUid, (long)frHostWire, (long)frGuestWire))
                .First();
            AssertEqual(2, savedEntry.PlayerInfos.Count, "Guest FinalRanking row has 2 players");
            AssertEqual((long)frHostWire, savedEntry.PlayerInfos.Single(p => p.TeamId == 1).PlayerId, "Host entry uses Host WireUid on Guest");
            AssertEqual(frSharedUid, savedEntry.PlayerInfos.Single(p => p.TeamId == 2).PlayerId, "Guest entry uses Guest local DB UID");
        }
        finally
        {
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", origP2PEnvFr);
            DeleteRelinkFightTestFinalRankingEntries(frSharedUid, frHostWire, frGuestWire);
            CleanupRelinkFightTestPlayer(frSharedUid);
        }
    }

    /// <summary>
    /// Regression coverage for live matchmaking disconnect (7.0 CS.XFightNetwork sends plain uncompressed
    /// MessagePack without HaruCrypt or LZ4, unlike main XMessagePacketHandler), plus fight-socket auth
    /// isolation and ResolveFightNotifyHost across Android local / LAN / URI / hosted configs.
    /// </summary>
    private static void ValidatePlaintextFightWireAndHostResolution()
    {
        DlcFightManager.ResetForTests();
        DlcRoomModule.ResetAllRoomsForTests();
        P2PBridge.ResetForTests();
        DlcFightManager.EnsureInitialized();
        DlcFightManager.EnableBackgroundWrestleTick = false;
        DlcFightManager.PostSettleFinishDelayMsOverride = 0;

        const long uid = 98_420;
        CleanupRelinkFightTestPlayer(uid);
        (Player player, Inventory inv, Character ch) = CreateAndInsertRelinkFightPlayer(uid, "PlaintextFightHost");

        using var mainHarness = new LoopbackSessionHarness(ch, player, inv, "pt-main", startClientLoop: true, authenticate: true, encrypted: true);
        Server.Instance.Sessions[mainHarness.Session.id] = mainHarness.Session;

        try
        {
            // 1. Launch Relink fight -> main socket stays encrypted+LZ4, delivers NewJoinWorldNotify.
            SendHarnessRequest(mainHarness, nameof(DlcRelinkCreateRoomAndSetMatchSubModeRequest), 1,
                new DlcRelinkCreateRoomAndSetMatchSubModeRequest { SubMode = DlcRelinkModule.RoomSubModeCasual, PreferredLevelIds = [9002] });
            AssertEqual(0, ReadHarnessResponse<DlcRelinkCreateRoomAndSetMatchSubModeResponse>(mainHarness, nameof(DlcRelinkCreateRoomAndSetMatchSubModeResponse)).Code,
                "Plaintext regression: create room succeeds");
            var room = DlcRoomModule.GetRoomForPlayer(uid) ?? throw new InvalidDataException("Player must be in room");
            SendHarnessRequest(mainHarness, nameof(DlcMatchRoomRequest), 2, new DlcMatchRoomRequest { WorldInfoId = 902, LevelId = 9002 });
            AssertEqual(0, ReadHarnessResponse<DlcMatchRoomResponse>(mainHarness, nameof(DlcMatchRoomResponse)).Code,
                "Plaintext regression: match room succeeds");
            AssertEqual(true, DlcRoomModule.TriggerPrepLaunchNow(room.RoomId), "Plaintext regression: prep launch fires");
            var joinNotify = ReadHarnessPush<NewJoinWorldNotify>(mainHarness, nameof(NewJoinWorldNotify));

            // 2. Verify raw outbound wire format on plaintext fight socket: NO HaruCrypt, NO LZ4 (starts with 0x93 fixarray(3)).
            using var fightHarness = new LoopbackSessionHarness(ch, player, inv, "pt-fight", startClientLoop: true, authenticate: false, encrypted: false);
            Server.Instance.Sessions[fightHarness.Session.id] = fightHarness.Session;

            SendHarnessRequest(fightHarness, nameof(JoinWorldRequest), 1, new JoinWorldRequest
            {
                WorldNo = joinNotify.WorldNo,
                PlayerId = uid,
                Token = "invalid-token",
                IsRejoin = false
            });
            byte[] badRawBody = fightHarness.ReadRawPacketBody("pt-bad-join-raw");
            AssertEqual((byte)0x93, badRawBody[0], "Plaintext JoinWorldResponse error frame starts with uncompressed MsgPack fixarray(3)");
            Packet badOuter = MessagePackSerializer.Deserialize<Packet>(badRawBody, Packet.PlaintextInboundOptions);
            AssertEqual(Packet.ContentType.Response, badOuter.Type, "Plaintext error frame is Response");
            Packet.Response badInner = MessagePackSerializer.Deserialize<Packet.Response>(badOuter.Content, Packet.PlaintextInboundOptions);
            AssertEqual(nameof(JoinWorldResponse), badInner.Name, "Plaintext error frame name is JoinWorldResponse");
            JoinWorldResponse badPayload = MessagePackSerializer.Deserialize<JoinWorldResponse>(badInner.Content, Packet.PlaintextInboundOptions);
            AssertEqual(1023, badPayload.Code, "Plaintext bad-token JoinWorldRequest returns Code 1023");
            AssertEqual(true, fightHarness.Session.IsPlaintextFightTransport, "Fight socket locked to plaintext transport");

            // 3. Security invariant: plaintext fight socket MUST reject main-game pre-login HandshakeRequest/LoginRequest.
            SendHarnessRequest(fightHarness, "HandshakeRequest", 2, new HandshakeRequest
            {
                ApplicationVersion = "7.0.0",
                DocumentVersion = "7.0.0",
                Sha1 = ""
            });
            byte[] handshakeRejectRaw = fightHarness.ReadRawPacketBody("pt-handshake-reject");
            AssertEqual((byte)0x93, handshakeRejectRaw[0], "Rejected pre-login response on plaintext fight socket stays plaintext");
            Packet hsOuter = MessagePackSerializer.Deserialize<Packet>(handshakeRejectRaw, Packet.PlaintextInboundOptions);
            Packet.Response hsInner = MessagePackSerializer.Deserialize<Packet.Response>(hsOuter.Content, Packet.PlaintextInboundOptions);
            var hsDict = MessagePackSerializer.Deserialize<Dictionary<string, int>>(hsInner.Content, Packet.PlaintextInboundOptions);
            AssertEqual(1, hsDict["Code"], "Plaintext fight socket rejects HandshakeRequest with Code 1");
            AssertEqual(SessionState.Created.Instance, fightHarness.Session.State, "Rejected HandshakeRequest does not transition fight socket state");

            // 4. Valid plaintext JoinWorldRequest succeeds with uncompressed JoinWorldResponse + FightHeartbeatResponse.
            SendHarnessRequest(fightHarness, nameof(JoinWorldRequest), 3, new JoinWorldRequest
            {
                WorldNo = joinNotify.WorldNo,
                PlayerId = uid,
                Token = joinNotify.Token,
                IsRejoin = false
            });
            byte[] okRawBody = fightHarness.ReadRawPacketBody("pt-ok-join-raw");
            AssertEqual((byte)0x93, okRawBody[0], "Plaintext JoinWorldResponse success frame starts with uncompressed MsgPack fixarray(3)");
            Packet okOuter = MessagePackSerializer.Deserialize<Packet>(okRawBody, Packet.PlaintextInboundOptions);
            Packet.Response okInner = MessagePackSerializer.Deserialize<Packet.Response>(okOuter.Content, Packet.PlaintextInboundOptions);
            AssertEqual(nameof(JoinWorldResponse), okInner.Name, "Plaintext success frame is JoinWorldResponse");
            var okDict = MessagePackSerializer.Deserialize<Dictionary<object, object?>>(okInner.Content, Packet.PlaintextInboundOptions);
            AssertEqual(0, BigWorldXRpc.ToInt(okDict["Code"]), "Plaintext valid JoinWorldRequest succeeds with Code 0");
            AssertEqual(true, fightHarness.Session.IsFightAttached, "Plaintext fight socket transitions to FightAttached");

            SendHarnessRequest(fightHarness, nameof(FightHeartbeatRequest), 4, new FightHeartbeatRequest());
            AssertEqual(0, ReadHarnessResponse<FightHeartbeatResponse>(fightHarness, nameof(FightHeartbeatResponse)).Code,
                "Plaintext FightHeartbeatRequest succeeds");

            // 5. Main game session remains live and encrypted throughout fight-socket traffic and disconnect.
            SendHarnessRequest(mainHarness, nameof(DlcPreCheckReconnectRequest), 3, new DlcPreCheckReconnectRequest());
            AssertEqual(0, ReadHarnessResponse<DlcPreCheckReconnectResponse>(mainHarness, nameof(DlcPreCheckReconnectResponse)).Code,
                "Encrypted main session stays healthy while plaintext fight socket is active");

            // 6. Plaintext CancelJoinWorldRequest on a fresh socket (including > int.MaxValue PlayerId decoding cleanly as long).
            using var cancelHarness = new LoopbackSessionHarness(ch, player, inv, "pt-cancel", startClientLoop: true, authenticate: false, encrypted: false);
            Server.Instance.Sessions[cancelHarness.Session.id] = cancelHarness.Session;
            SendHarnessRequest(cancelHarness, nameof(CancelJoinWorldRequest), 1, new CancelJoinWorldRequest
            {
                WorldNo = joinNotify.WorldNo,
                PlayerId = (long)int.MaxValue + 42L,
                Token = "unused"
            });
            byte[] cancelRaw = cancelHarness.ReadRawPacketBody("pt-cancel-raw");
            AssertEqual((byte)0x93, cancelRaw[0], "Plaintext CancelJoinWorldResponse starts with uncompressed MsgPack fixarray(3)");
            Packet cancelOuter = MessagePackSerializer.Deserialize<Packet>(cancelRaw, Packet.PlaintextInboundOptions);
            Packet.Response cancelInner = MessagePackSerializer.Deserialize<Packet.Response>(cancelOuter.Content, Packet.PlaintextInboundOptions);
            AssertEqual(0, MessagePackSerializer.Deserialize<CancelJoinWorldResponse>(cancelInner.Content, Packet.PlaintextInboundOptions).Code,
                "Plaintext CancelJoinWorldRequest returns Code 0");

            // 7. ResolveFightNotifyHost distinct-input coverage across Android local / URI / explicit / LAN / loopback modes.
            AssertEqual("127.0.0.1",
                DlcFightManager.ResolveFightNotifyHost("127.0.0.1", androidLocalMode: false, isAndroidClient: false, IPAddress.Loopback, IPAddress.Loopback),
                "Loopback default config resolves to 127.0.0.1");
            AssertEqual("127.0.0.1",
                DlcFightManager.ResolveFightNotifyHost("192.168.1.50", androidLocalMode: true, isAndroidClient: true, IPAddress.Loopback, IPAddress.Loopback),
                "Android local mode always resolves to 127.0.0.1");
            AssertEqual("play.example.com",
                DlcFightManager.ResolveFightNotifyHost("http://play.example.com/", androidLocalMode: false, isAndroidClient: false, IPAddress.Parse("203.0.113.10"), IPAddress.Parse("10.0.0.5")),
                "URI-formatted configured host strips scheme and trailing slash");
            AssertEqual("192.168.1.50",
                DlcFightManager.ResolveFightNotifyHost("127.0.0.1", androidLocalMode: false, isAndroidClient: false, IPAddress.Parse("192.168.1.25"), IPAddress.Parse("192.168.1.50")),
                "Non-loopback LAN client with default 127.0.0.1 config resolves server LocalEndPoint IP");
            AssertEqual("192.168.1.50",
                DlcFightManager.ResolveFightNotifyHost("0.0.0.0", androidLocalMode: false, isAndroidClient: false, IPAddress.Parse("::ffff:192.168.1.25"), IPAddress.Parse("::ffff:192.168.1.50")),
                "IPv4-mapped IPv6 LAN client with wildcard config resolves IPv4 LocalEndPoint");
            AssertEqual("192.168.1.50",
                DlcFightManager.ResolveFightNotifyHost("http://[::1]:2335/", androidLocalMode: false, isAndroidClient: false, IPAddress.Parse("192.168.1.25"), IPAddress.Parse("192.168.1.50")),
                "Bracketed IPv6 loopback URI strips brackets and falls back to LAN LocalEndPoint");
            AssertEqual("127.0.0.1",
                DlcFightManager.ResolveFightNotifyHost("0.0.0.0", androidLocalMode: false, isAndroidClient: false, IPAddress.Parse("2001:db8::2"), IPAddress.Parse("fe80::1%4")),
                "Link-local IPv6 LocalEndPoint is skipped rather than emitting server ScopeId");
        }
        finally
        {
            CleanupRelinkFightTestPlayer(uid);
        }
    }

    /// <summary>
    /// Regression coverage for the 7.0 Relink loading-screen handshake:
    /// 1. Main-socket DlcUpdateLoadProcessRequest client Push -> DlcRefreshLoadProcessNotify (0..100 clamped).
    /// 2. Fight-socket LoadCompleteRequest -> LoadCompleteResponse + plaintext StartFightNotify { Code = 0 }.
    /// 3. Fight-socket RpcPlayerEnterLevelComplete (TargetControllerId=15, LevelId=0) -> RpcBeginCheckRLObjectCompleted.
    /// 4. Fight-socket RpcRLObjectLoadCompleted (TargetControllerId=15, LevelId=0) -> RpcBeginUpdateLevel (time=0 on stage 0, >0 on switch).
    /// 5. 2-player P2P Co-op: Guest TargetControllerId=15 routes to Host (toCtrlId=1), no premature StartFightNotify
    ///    before Guest LoadCompleteRequest, multi-peer barriers, slow-peer catch-up, and disconnect unblock.
    /// </summary>
    private static void ValidateRelinkLoadingScreenHandshake()
    {
        // ---- Part 1: Solo full 4-stage loading handshake + FinalRanking stage switch ----
        DlcFightManager.ResetForTests();
        DlcRoomModule.ResetAllRoomsForTests();
        P2PBridge.ResetForTests();
        DlcFightManager.EnsureInitialized();

        double simClock = 500.0;
        DlcFightManager.ClockSeconds = () => simClock;
        DlcFightManager.EnableBackgroundWrestleTick = false;
        DlcFightManager.PostSettleFinishDelayMsOverride = 0;

        const long soloUid = 98_430;
        CleanupRelinkFightTestPlayer(soloUid);
        (Player soloPlayer, Inventory soloInv, Character soloCh) = CreateAndInsertRelinkFightPlayer(soloUid, "RelinkLoadSolo");

        using var soloMain = new LoopbackSessionHarness(soloCh, soloPlayer, soloInv, "load-solo-main", startClientLoop: true, authenticate: true, encrypted: true);
        using var soloFight = new LoopbackSessionHarness(soloCh, soloPlayer, soloInv, "load-solo-fight", startClientLoop: true, authenticate: false, encrypted: false);
        Server.Instance.Sessions[soloMain.Session.id] = soloMain.Session;
        Server.Instance.Sessions[soloFight.Session.id] = soloFight.Session;

        try
        {
            SendHarnessRequest(soloMain, nameof(DlcRelinkCreateRoomAndSetMatchSubModeRequest), 1,
                new DlcRelinkCreateRoomAndSetMatchSubModeRequest
                {
                    SubMode = DlcRelinkModule.RoomSubModeCasual,
                    PreferredLevelIds = [9002]
                });
            AssertEqual(0, ReadHarnessResponse<DlcRelinkCreateRoomAndSetMatchSubModeResponse>(soloMain, nameof(DlcRelinkCreateRoomAndSetMatchSubModeResponse)).Code,
                "Loading handshake: solo room created");
            var soloRoom = DlcRoomModule.GetRoomForPlayer(soloUid)!;
            SendHarnessRequest(soloMain, nameof(DlcMatchRoomRequest), 2, new DlcMatchRoomRequest { WorldInfoId = 902, LevelId = 9002 });
            AssertEqual(0, ReadHarnessResponse<DlcMatchRoomResponse>(soloMain, nameof(DlcMatchRoomResponse)).Code,
                "Loading handshake: solo match succeeded");
            AssertTrue(DlcRoomModule.TriggerPrepLaunchNow(soloRoom.RoomId), "Loading handshake: prep launch triggered");
            var soloJoinNotify = ReadHarnessPush<NewJoinWorldNotify>(soloMain, nameof(NewJoinWorldNotify));

            SendHarnessRequest(soloFight, nameof(JoinWorldRequest), 1, new JoinWorldRequest
            {
                WorldNo = soloJoinNotify.WorldNo,
                PlayerId = soloUid,
                Token = soloJoinNotify.Token
            });
            _ = ReadHarnessResponseBytes(soloFight, nameof(JoinWorldResponse));

            // 1a. Main-socket client Push DlcUpdateLoadProcessRequest (distinct inputs: 37, 125 clamped to 100).
            soloMain.SendClientPush(nameof(DlcUpdateLoadProcessRequest),
                MessagePackSerializer.Serialize(new DlcUpdateLoadProcessRequest { Process = 37 }));
            var proc1 = ReadHarnessPush<DlcRefreshLoadProcessNotify>(soloMain, nameof(DlcRefreshLoadProcessNotify));
            AssertEqual(soloUid, proc1.PlayerId, "Load process push echoes player id");
            AssertEqual(37, proc1.Process, "Load process push echoes 37%");

            soloMain.SendClientPush(nameof(DlcUpdateLoadProcessRequest),
                MessagePackSerializer.Serialize(new DlcUpdateLoadProcessRequest { Process = 125 }));
            var proc2 = ReadHarnessPush<DlcRefreshLoadProcessNotify>(soloMain, nameof(DlcRefreshLoadProcessNotify));
            AssertEqual(100, proc2.Process, "Load process push clamps >100 to 100%");

            // 1b. Fight-socket LoadCompleteRequest -> LoadCompleteResponse followed immediately by plaintext StartFightNotify.
            simClock += 3.5; // Simulate 3.5s asset loading before LoadCompleteRequest.
            SendHarnessRequest(soloFight, nameof(LoadCompleteRequest), 2, new LoadCompleteRequest());

            byte[] loadRespRaw = soloFight.ReadRawPacketBody("load-complete-resp");
            AssertEqual((byte)0x93, loadRespRaw[0], "LoadCompleteResponse uses plaintext uncompressed MsgPack");
            Packet loadRespOuter = MessagePackSerializer.Deserialize<Packet>(loadRespRaw, Packet.PlaintextInboundOptions);
            AssertEqual(Packet.ContentType.Response, loadRespOuter.Type, "First packet after LoadCompleteRequest is Response");
            Packet.Response loadRespInner = MessagePackSerializer.Deserialize<Packet.Response>(loadRespOuter.Content, Packet.PlaintextInboundOptions);
            AssertEqual(nameof(LoadCompleteResponse), loadRespInner.Name, "Response name is LoadCompleteResponse");
            AssertEqual(0, MessagePackSerializer.Deserialize<LoadCompleteResponse>(loadRespInner.Content, Packet.PlaintextInboundOptions).Code,
                "LoadCompleteResponse Code is 0");

            byte[] startFightRaw = soloFight.ReadRawPacketBody("start-fight-notify");
            AssertEqual((byte)0x93, startFightRaw[0], "StartFightNotify uses plaintext uncompressed MsgPack on fight socket");
            Packet startFightOuter = MessagePackSerializer.Deserialize<Packet>(startFightRaw, Packet.PlaintextInboundOptions);
            AssertEqual(Packet.ContentType.Push, startFightOuter.Type, "StartFightNotify is a Push on fight socket");
            Packet.Push startFightInner = MessagePackSerializer.Deserialize<Packet.Push>(startFightOuter.Content, Packet.PlaintextInboundOptions);
            AssertEqual(nameof(StartFightNotify), startFightInner.Name, "Push name is StartFightNotify");
            AssertEqual(0, MessagePackSerializer.Deserialize<StartFightNotify>(startFightInner.Content, Packet.PlaintextInboundOptions).Code,
                "StartFightNotify Code is 0");

            // 1c. Client OnEnterLevel sends RpcPlayerEnterLevelComplete via XDispatchManager.RequestServer (LevelId=0, TargetControllerId=15).
            soloFight.SendClientPush("XRpcCommon", DlcFightXRpcCodec.BuildCommon(
                "RpcPlayerEnterLevelComplete",
                BigWorldXRpc.Args((int)soloUid),
                levelId: 0,
                targetControllerId: DlcFightXRpcCodec.ServerControllerId,
                controllerId: 1));
            var beginCheck = ReadHarnessXRpcPush(soloFight, "XRpcCommon", "RpcBeginCheckRLObjectCompleted");
            AssertEqual(9002, beginCheck.LevelId, "RpcBeginCheckRLObjectCompleted carries active levelId 9002");

            // 1d. Client XCheckRLObjectLoadCompletedJob sends RpcRLObjectLoadCompleted (LevelId=0, TargetControllerId=15) -> RpcBeginUpdateLevel.
            simClock += 1.25;
            soloFight.SendClientPush("XRpcCommon", DlcFightXRpcCodec.BuildCommon(
                "RpcRLObjectLoadCompleted",
                BigWorldXRpc.Args((int)soloUid),
                levelId: 0,
                targetControllerId: DlcFightXRpcCodec.ServerControllerId,
                controllerId: 1));
            var beginUpdate = ReadHarnessXRpcPush(soloFight, "XRpcCommon", "RpcBeginUpdateLevel");
            AssertEqual(9002, beginUpdate.LevelId, "RpcBeginUpdateLevel carries active levelId 9002");
            AssertTrue(Math.Abs(ReadArgFloat(beginUpdate.Args, 0)) < 0.001f, "Stage 0 RpcBeginUpdateLevel starts fight timer at 0.0s");
        }
        finally
        {
            Server.Instance.Sessions.TryRemove(soloMain.Session.id, out _);
            Server.Instance.Sessions.TryRemove(soloFight.Session.id, out _);
            CleanupRelinkFightTestPlayer(soloUid);
        }

        // ---- Part 2: FinalRanking Stage Switch resets EnterLevel + RLObject barriers & advances RpcBeginUpdateLevel time ----
        DlcFightManager.ResetForTests();
        DlcRoomModule.ResetAllRoomsForTests();
        P2PBridge.ResetForTests();
        DlcFightManager.EnsureInitialized();
        simClock = 600.0;
        DlcFightManager.ClockSeconds = () => simClock;
        DlcFightManager.EnableBackgroundWrestleTick = false;
        DlcFightManager.PostSettleFinishDelayMsOverride = 0;

        const long switchUid = 98_431;
        CleanupRelinkFightTestPlayer(switchUid);
        (Player switchPlayer, Inventory switchInv, Character switchCh) = CreateAndInsertRelinkFightPlayer(switchUid, "RelinkSwitchLoad");
        var switchSt = DlcRelinkModule.EnsureState(switchPlayer, DlcRelinkModule.Clock(), out _);
        switchPlayer.Save();

        using var switchMain = new LoopbackSessionHarness(switchCh, switchPlayer, switchInv, "load-sw-main", true, true, encrypted: true);
        using var switchFight = new LoopbackSessionHarness(switchCh, switchPlayer, switchInv, "load-sw-fight", true, false, encrypted: false);
        try
        {
            var swSpec = new DlcRoomFightLaunchSpec
            {
                RoomId = "load-sw-room",
                FightId = "load-sw-fight",
                WorldId = 902,
                LevelId = 9025,
                SubMode = DlcRelinkModule.RoomSubModeRank,
                ChallengeRankId = 2,
                FinalRankingNodes =
                [
                    new() { NodeId = 2, LevelId = 9025, OrderIndex = 0 },
                    new() { NodeId = 3, LevelId = 9030, OrderIndex = 1 }
                ],
                Participants =
                [
                    new DlcRoomFightParticipant
                    {
                        PlayerId = switchUid,
                        ControllerId = 1,
                        IsLocal = true,
                        MainSession = switchMain.Session,
                        PlayerData = new DlcRoomPlayerData
                        {
                            Id = switchUid,
                            Name = switchPlayer.PlayerData.Name,
                            Leader = true,
                            WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(switchPlayer, switchSt)
                        }
                    }
                ]
            };
            DlcFightManager.LaunchFromRoom(swSpec);
            var swNotify = ReadHarnessPush<NewJoinWorldNotify>(switchMain, nameof(NewJoinWorldNotify));
            SendHarnessRequest(switchFight, nameof(JoinWorldRequest), 1, new JoinWorldRequest
            {
                WorldNo = swNotify.WorldNo,
                PlayerId = switchUid,
                Token = swNotify.Token
            });
            _ = ReadHarnessResponseBytes(switchFight, nameof(JoinWorldResponse));

            // Stage 1 initial load completes at simClock = 602.0.
            simClock = 602.0;
            SendHarnessRequest(switchFight, nameof(LoadCompleteRequest), 2, new LoadCompleteRequest());
            _ = ReadHarnessResponse<LoadCompleteResponse>(switchFight, nameof(LoadCompleteResponse));
            _ = ReadHarnessPush<StartFightNotify>(switchFight, nameof(StartFightNotify));
            switchFight.SendClientPush("XRpcCommon", DlcFightXRpcCodec.BuildCommon("RpcPlayerEnterLevelComplete", BigWorldXRpc.Args((int)switchUid), 0, 15, 1));
            _ = ReadHarnessXRpcPush(switchFight, "XRpcCommon", "RpcBeginCheckRLObjectCompleted");
            switchFight.SendClientPush("XRpcCommon", DlcFightXRpcCodec.BuildCommon("RpcRLObjectLoadCompleted", BigWorldXRpc.Args((int)switchUid), 0, 15, 1));
            var s1Begin = ReadHarnessXRpcPush(switchFight, "XRpcCommon", "RpcBeginUpdateLevel");
            AssertEqual(9025, s1Begin.LevelId, "Stage 1 RpcBeginUpdateLevel targets 9025");
            AssertTrue(Math.Abs(ReadArgFloat(s1Begin.Args, 0)) < 0.001f, "Stage 1 RpcBeginUpdateLevel time is 0");

            // Advance 18s, clear Stage 1, switch to Stage 2 (9030).
            simClock = 620.0;
            switchFight.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction("RpcLevelSetMemory", BigWorldXRpc.Args(1, 40001, 1, 0f), 9025, 1, 0, 1));
            _ = ReadHarnessXRpcPush(switchFight, "XRpcCommon", "RpcLevelSettleResult");
            _ = ReadHarnessPush<RelinkFightDropNotify>(switchFight, nameof(RelinkFightDropNotify));
            switchFight.SendClientPush("XRpcCommon", DlcFightXRpcCodec.BuildCommon(
                "RpcPlayerSwitchLevelRequest",
                BigWorldXRpc.Args(1, 9025, 9030, new float[] { 0, 0, 0 }, new float[] { 0, 0, 0, 1 }, 0, 0, Array.Empty<int>(), true),
                9025, 0, 1));
            _ = ReadHarnessXRpcPush(switchFight, "XRpcCommon", "RpcPlayerSwitchLevelNotify");

            // Stage 2 has NO LoadCompleteRequest/StartFightNotify; goes straight EnterLevelComplete -> RLObjectLoadCompleted -> BeginUpdateLevel!
            // First verify that an out-of-order / stale Stage-1 RpcRLObjectLoadCompleted (LevelId=0) arriving BEFORE Stage 2's
            // RpcBeginCheckRLObjectCompleted is ignored and does NOT prematurely emit RpcBeginUpdateLevel!
            simClock = 623.0;
            switchFight.SendClientPush("XRpcCommon", DlcFightXRpcCodec.BuildCommon("RpcRLObjectLoadCompleted", BigWorldXRpc.Args((int)switchUid), 0, 15, 1));
            SendHarnessRequest(switchFight, nameof(FightHeartbeatRequest), 3, new FightHeartbeatRequest());
            Packet staleFence = switchFight.ReadPacket("stale-rl-fence");
            AssertEqual(Packet.ContentType.Response, staleFence.Type, "Stale RpcRLObjectLoadCompleted before RpcBeginCheckRLObjectCompleted emits no premature push");
            AssertEqual(nameof(FightHeartbeatResponse),
                MessagePackSerializer.Deserialize<Packet.Response>(staleFence.Content, Packet.PlaintextInboundOptions).Name,
                "Heartbeat response arrives with no premature RpcBeginUpdateLevel ahead of it");

            switchFight.SendClientPush("XRpcCommon", DlcFightXRpcCodec.BuildCommon("RpcPlayerEnterLevelComplete", BigWorldXRpc.Args((int)switchUid), 0, 15, 1));
            var s2Check = ReadHarnessXRpcPush(switchFight, "XRpcCommon", "RpcBeginCheckRLObjectCompleted");
            AssertEqual(9030, s2Check.LevelId, "Stage 2 RpcBeginCheckRLObjectCompleted targets 9030");
            switchFight.SendClientPush("XRpcCommon", DlcFightXRpcCodec.BuildCommon("RpcRLObjectLoadCompleted", BigWorldXRpc.Args((int)switchUid), 0, 15, 1));
            var s2Begin = ReadHarnessXRpcPush(switchFight, "XRpcCommon", "RpcBeginUpdateLevel");
            AssertEqual(9030, s2Begin.LevelId, "Stage 2 RpcBeginUpdateLevel targets 9030");
            AssertTrue(ReadArgFloat(s2Begin.Args, 0) >= 20.5f, "Stage 2 RpcBeginUpdateLevel preserves elapsed total fight time (~21s)");
        }
        finally
        {
            CleanupRelinkFightTestPlayer(switchUid);
        }

        // ---- Part 3: 2-Player P2P Co-op loading barriers, TargetControllerId=15 routing, late-join catch-up & disconnect unblock ----
        DlcFightManager.ResetForTests();
        DlcRoomModule.ResetAllRoomsForTests();
        P2PBridge.ResetForTests();
        DlcFightManager.EnsureInitialized();
        simClock = 700.0;
        DlcFightManager.ClockSeconds = () => simClock;
        DlcFightManager.EnableBackgroundWrestleTick = false;
        DlcFightManager.ReadyBarrierTimeoutMsOverride = 0;
        DlcFightManager.LoadingStageBarrierTimeoutMsOverride = 0; // Deterministic barriers in test.
        DlcFightManager.PostSettleFinishDelayMsOverride = 0;

        const long hostUid = 98_432;
        const long guestUid = 98_433;
        const string hostPeer = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa1";
        const string guestPeer = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb2";
        const uint hostWire = 0x4007_0001u;
        const uint guestWire = 0x4007_0002u;
        CleanupRelinkFightTestPlayer(hostUid);
        CleanupRelinkFightTestPlayer(guestUid);
        (Player hp, Inventory hi, Character hc) = CreateAndInsertRelinkFightPlayer(hostUid, "CoopLoadHost");
        (Player gp, Inventory gi, Character gc) = CreateAndInsertRelinkFightPlayer(guestUid, "CoopLoadGuest");
        var hst = DlcRelinkModule.EnsureState(hp, DlcRelinkModule.Clock(), out _);
        var gst = DlcRelinkModule.EnsureState(gp, DlcRelinkModule.Clock(), out _);

        using var hostMain = new LoopbackSessionHarness(hc, hp, hi, "cl-hm", true, true);
        using var hostFight = new LoopbackSessionHarness(hc, hp, hi, "cl-hf", true, false, encrypted: false);
        using var guestMain = new LoopbackSessionHarness(gc, gp, gi, "cl-gm", true, true);
        using var guestFight = new LoopbackSessionHarness(gc, gp, gi, "cl-gf", true, false, encrypted: false);

        var hostOutboundP2P = new ConcurrentQueue<(byte FromCtrl, byte ToCtrl, string PacketName, byte[] RawBytes)>();
        var guestOutboundP2P = new ConcurrentQueue<(byte FromCtrl, byte ToCtrl, string PacketName, byte[] RawBytes)>();
        string? activeStartJson = null;

        try
        {
            P2PBridge.JoinRelinkFightOverride = (_, _, _) => true;
            P2PBridge.LeaveRelinkFightOverride = _ => true;
            P2PBridge.SendRelinkFightStartOverride = (_, _, _, json) => { activeStartJson = json; return true; };
            P2PBridge.SendRelinkFightFrameOverride = (_, fromCtrl, toCtrl, pktName, raw) =>
            {
                if (fromCtrl == 1)
                    hostOutboundP2P.Enqueue((fromCtrl, toCtrl, pktName, raw));
                else
                    guestOutboundP2P.Enqueue((fromCtrl, toCtrl, pktName, raw));
                return true;
            };

            // Launch Host fight under FightId "cl-host" and Guest fight under FightId "cl-guest" to run both full sessions side by side.
            var hostSide = DlcFightManager.LaunchFromRoom(new DlcRoomFightLaunchSpec
            {
                RoomId = "cl-room",
                FightId = "cl-host",
                WorldId = 902,
                LevelId = 9002,
                SubMode = DlcRelinkModule.RoomSubModeCasual,
                HostPeerId = hostPeer,
                Participants =
                [
                    new DlcRoomFightParticipant
                    {
                        PlayerId = hostUid, WireUid = hostWire, ControllerId = 1, PeerId = hostPeer, IsLocal = true, MainSession = hostMain.Session,
                        PlayerData = new DlcRoomPlayerData { Id = hostUid, Name = hp.PlayerData.Name, Leader = true, WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(hp, hst) }
                    },
                    new DlcRoomFightParticipant
                    {
                        PlayerId = guestUid, WireUid = guestWire, ControllerId = 2, PeerId = guestPeer, IsLocal = false,
                        PlayerData = new DlcRoomPlayerData { Id = guestUid, Name = gp.PlayerData.Name, Leader = false, WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(gp, gst) }
                    }
                ]
            });

            AssertTrue(!string.IsNullOrEmpty(activeStartJson), "Co-op loading: Host emitted relink_fight_start");
            DlcFightManager.LocalMainSessionResolverOverride = id => id == guestUid || id == guestWire ? guestMain.Session : null;
            string guestStartJson = activeStartJson!.Replace("\"cl-host\"", "\"cl-guest\"");
            DlcFightManager.OnRemoteFightStartReceived(hostPeer, hostWire, "cl-room", "cl-guest", guestStartJson);
            var guestSide = DlcFightManager.GetFightById("cl-guest")!;

            var hn = ReadHarnessPush<NewJoinWorldNotify>(hostMain, nameof(NewJoinWorldNotify));
            var gn = ReadHarnessPush<NewJoinWorldNotify>(guestMain, nameof(NewJoinWorldNotify));

            SendHarnessRequest(hostFight, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = hn.WorldNo, PlayerId = hostUid, Token = hn.Token });
            SendHarnessRequest(guestFight, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = gn.WorldNo, PlayerId = guestUid, Token = gn.Token });

            // Pump Guest -> Host ControlPeerJoined and Host -> Guest ControlStartBarrierRelease.
            void PumpP2P()
            {
                while (guestOutboundP2P.TryDequeue(out var gf))
                {
                    if (gf.ToCtrl == 0 || gf.ToCtrl == 1)
                        hostSide.HandleRemoteP2PFrame(guestPeer, gf.FromCtrl, gf.ToCtrl, gf.PacketName, gf.RawBytes);
                }
                while (hostOutboundP2P.TryDequeue(out var hf))
                {
                    if (hf.ToCtrl == 0 || hf.ToCtrl == 2)
                        guestSide.HandleRemoteP2PFrame(hostPeer, hf.FromCtrl, hf.ToCtrl, hf.PacketName, hf.RawBytes);
                }
            }

            // Wait for Guest's ControlPeerJoined to enqueue, then pump both directions.
            for (int spin = 0; spin < 50 && guestOutboundP2P.IsEmpty; spin++) Thread.Sleep(10);
            PumpP2P();
            for (int spin = 0; spin < 50 && hostOutboundP2P.IsEmpty; spin++) Thread.Sleep(10);
            PumpP2P();

            _ = ReadHarnessResponseBytes(hostFight, nameof(JoinWorldResponse));
            _ = ReadHarnessResponseBytes(guestFight, nameof(JoinWorldResponse));

            // 3a. Host sends LoadCompleteRequest first -> receives LoadCompleteResponse, waits for Guest (no StartFightNotify yet!).
            SendHarnessRequest(hostFight, nameof(LoadCompleteRequest), 2, new LoadCompleteRequest());
            AssertEqual(0, ReadHarnessResponse<LoadCompleteResponse>(hostFight, nameof(LoadCompleteResponse)).Code, "Co-op Host LoadCompleteResponse Code=0");
            AssertTrue(hostOutboundP2P.IsEmpty, "Host waits for Guest LoadComplete before sending ControlStartFightNotify");

            // 3b. Guest sends LoadCompleteRequest -> emits ControlPeerLoadComplete -> Host releases StartFightNotify
            // to Host FIRST while holding Guest until Host finishes XFight.OnEnterLevel (RpcPlayerEnterLevelComplete).
            SendHarnessRequest(guestFight, nameof(LoadCompleteRequest), 2, new LoadCompleteRequest());
            AssertEqual(0, ReadHarnessResponse<LoadCompleteResponse>(guestFight, nameof(LoadCompleteResponse)).Code, "Co-op Guest LoadCompleteResponse Code=0");
            for (int spin = 0; spin < 50 && guestOutboundP2P.IsEmpty; spin++) Thread.Sleep(10);

            bool sawPeerLoadComplete = false;
            while (guestOutboundP2P.TryDequeue(out var gf))
            {
                if (gf.PacketName == DlcFightSession.ControlPeerLoadComplete)
                {
                    AssertEqual((byte)2, gf.FromCtrl, "ControlPeerLoadComplete fromCtrl is Guest (2)");
                    AssertEqual((byte)1, gf.ToCtrl, "ControlPeerLoadComplete toCtrl is Host (1)");
                    sawPeerLoadComplete = true;
                }
                hostSide.HandleRemoteP2PFrame(guestPeer, gf.FromCtrl, gf.ToCtrl, gf.PacketName, gf.RawBytes);
            }
            AssertTrue(sawPeerLoadComplete, "Guest emitted ControlPeerLoadComplete to Host");

            // Host now released StartFightNotify locally, and holds ControlStartFightNotify for Guest until Host enters level.
            AssertEqual(0, ReadHarnessPush<StartFightNotify>(hostFight, nameof(StartFightNotify)).Code, "Co-op Host received StartFightNotify first");
            AssertTrue(hostOutboundP2P.IsEmpty, "Host holds Guest ControlStartFightNotify until Host completes OnEnterLevel");

            // 3c. Host sends RpcPlayerEnterLevelComplete -> Host immediately releases ControlStartFightNotify to Guest;
            // Guest enters level and sends RpcPlayerEnterLevelComplete with TargetControllerId=15 (routed to Host Ctrl 1, NOT 15!).
            hostFight.SendClientPush("XRpcCommon", DlcFightXRpcCodec.BuildCommon("RpcPlayerEnterLevelComplete", BigWorldXRpc.Args((int)hostUid), 0, 15, 1));
            for (int spin = 0; spin < 50 && hostOutboundP2P.IsEmpty; spin++) Thread.Sleep(10);

            bool sawStartFightCtrl = false;
            while (hostOutboundP2P.TryDequeue(out var hf))
            {
                if (hf.PacketName == DlcFightSession.ControlStartFightNotify)
                {
                    AssertEqual((byte)2, hf.ToCtrl, "ControlStartFightNotify targets Guest (2)");
                    sawStartFightCtrl = true;
                }
                guestSide.HandleRemoteP2PFrame(hostPeer, hf.FromCtrl, hf.ToCtrl, hf.PacketName, hf.RawBytes);
            }
            AssertTrue(sawStartFightCtrl, "Host emitted ControlStartFightNotify to Guest after Host EnterLevelComplete");
            AssertEqual(0, ReadHarnessPush<StartFightNotify>(guestFight, nameof(StartFightNotify)).Code, "Co-op Guest received StartFightNotify after Host");

            guestFight.SendClientPush("XRpcCommon", DlcFightXRpcCodec.BuildCommon("RpcPlayerEnterLevelComplete", BigWorldXRpc.Args((int)guestUid), 0, 15, 2));
            for (int spin = 0; spin < 50 && guestOutboundP2P.IsEmpty; spin++) Thread.Sleep(10);

            bool sawGuestEnterLevelRoutedToHost = false;
            while (guestOutboundP2P.TryDequeue(out var gf))
            {
                if (gf.PacketName == "XRpcCommon"
                    && DlcFightXRpcCodec.TryInspectActionEnvelope(gf.PacketName, gf.RawBytes, out var env)
                    && env.RpcName == "RpcPlayerEnterLevelComplete")
                {
                    AssertEqual((byte)1, gf.ToCtrl, "Guest TargetControllerId=15 RpcPlayerEnterLevelComplete routes to Host (toCtrlId=1), not 15");
                    sawGuestEnterLevelRoutedToHost = true;
                }
                hostSide.HandleRemoteP2PFrame(guestPeer, gf.FromCtrl, gf.ToCtrl, gf.PacketName, gf.RawBytes);
            }
            AssertTrue(sawGuestEnterLevelRoutedToHost, "Guest RpcPlayerEnterLevelComplete reached Host");
            PumpP2P();

            AssertEqual(9002, ReadHarnessXRpcPush(hostFight, "XRpcCommon", "RpcBeginCheckRLObjectCompleted").LevelId, "Co-op Host received RpcBeginCheckRLObjectCompleted");
            AssertEqual(9002, ReadHarnessXRpcPush(guestFight, "XRpcCommon", "RpcBeginCheckRLObjectCompleted").LevelId, "Co-op Guest received RpcBeginCheckRLObjectCompleted");

            // 3d. Both send RpcRLObjectLoadCompleted with TargetControllerId=15 -> verify Guest routes to toCtrlId=1 and both receive RpcBeginUpdateLevel!
            hostFight.SendClientPush("XRpcCommon", DlcFightXRpcCodec.BuildCommon("RpcRLObjectLoadCompleted", BigWorldXRpc.Args((int)hostUid), 0, 15, 1));
            guestFight.SendClientPush("XRpcCommon", DlcFightXRpcCodec.BuildCommon("RpcRLObjectLoadCompleted", BigWorldXRpc.Args((int)guestUid), 0, 15, 2));
            for (int spin = 0; spin < 50 && guestOutboundP2P.IsEmpty; spin++) Thread.Sleep(10);

            bool sawGuestRlCompleteRoutedToHost = false;
            while (guestOutboundP2P.TryDequeue(out var gf))
            {
                if (gf.PacketName == "XRpcCommon"
                    && DlcFightXRpcCodec.TryInspectActionEnvelope(gf.PacketName, gf.RawBytes, out var env)
                    && env.RpcName == "RpcRLObjectLoadCompleted")
                {
                    AssertEqual((byte)1, gf.ToCtrl, "Guest TargetControllerId=15 RpcRLObjectLoadCompleted routes to Host (toCtrlId=1), not 15");
                    sawGuestRlCompleteRoutedToHost = true;
                }
                hostSide.HandleRemoteP2PFrame(guestPeer, gf.FromCtrl, gf.ToCtrl, gf.PacketName, gf.RawBytes);
            }
            AssertTrue(sawGuestRlCompleteRoutedToHost, "Guest RpcRLObjectLoadCompleted reached Host");
            PumpP2P();

            AssertEqual(9002, ReadHarnessXRpcPush(hostFight, "XRpcCommon", "RpcBeginUpdateLevel").LevelId, "Co-op Host received RpcBeginUpdateLevel");
            AssertEqual(9002, ReadHarnessXRpcPush(guestFight, "XRpcCommon", "RpcBeginUpdateLevel").LevelId, "Co-op Guest received RpcBeginUpdateLevel");

            // 3e. Guest disconnect during LoadComplete barrier immediately unblocks Host's StartFightNotify.
            DlcFightManager.ResetForTests();
            DlcFightManager.ClockSeconds = () => simClock;
            DlcFightManager.EnableBackgroundWrestleTick = false;
            DlcFightManager.ReadyBarrierTimeoutMsOverride = 0;
            DlcFightManager.PostSettleFinishDelayMsOverride = 0;
            DlcFightManager.LoadingStageBarrierTimeoutMsOverride = 0;
            DlcFightManager.PostSettleFinishDelayMsOverride = 0;

            using var discHostFight = new LoopbackSessionHarness(hc, hp, hi, "cl-dhf", true, false, encrypted: false);
            var discHostSide = DlcFightManager.LaunchFromRoom(new DlcRoomFightLaunchSpec
            {
                RoomId = "cl-disc-room",
                FightId = "cl-disc-host",
                WorldId = 902,
                LevelId = 9002,
                SubMode = DlcRelinkModule.RoomSubModeCasual,
                HostPeerId = hostPeer,
                Participants =
                [
                    new DlcRoomFightParticipant
                    {
                        PlayerId = hostUid, WireUid = hostWire, ControllerId = 1, PeerId = hostPeer, IsLocal = true, MainSession = hostMain.Session,
                        PlayerData = new DlcRoomPlayerData { Id = hostUid, Name = hp.PlayerData.Name, Leader = true, WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(hp, hst) }
                    },
                    new DlcRoomFightParticipant
                    {
                        PlayerId = guestUid, WireUid = guestWire, ControllerId = 2, PeerId = guestPeer, IsLocal = false,
                        PlayerData = new DlcRoomPlayerData { Id = guestUid, Name = gp.PlayerData.Name, Leader = false, WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(gp, gst) }
                    }
                ]
            });
            var dhn = ReadHarnessPush<NewJoinWorldNotify>(hostMain, nameof(NewJoinWorldNotify));
            SendHarnessRequest(discHostFight, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = dhn.WorldNo, PlayerId = hostUid, Token = dhn.Token });
            discHostSide.ReleaseReadyBarrier(timedOut: true);
            _ = ReadHarnessResponseBytes(discHostFight, nameof(JoinWorldResponse));
            SendHarnessRequest(discHostFight, nameof(LoadCompleteRequest), 2, new LoadCompleteRequest());
            _ = ReadHarnessResponse<LoadCompleteResponse>(discHostFight, nameof(LoadCompleteResponse));
            // Guest drops before ever sending LoadComplete -> Host must immediately receive StartFightNotify!
            discHostSide.HandleRemotePeerDisconnected(guestPeer, 2, "peer_closed");
            AssertEqual(0, ReadHarnessPush<StartFightNotify>(discHostFight, nameof(StartFightNotify)).Code,
                "Guest disconnect while waiting on LoadComplete immediately unblocks Host StartFightNotify");

            // 3f. Early ControlStartFightNotify before Guest LoadComplete + LoadingStageBarrierTimeoutMsOverride slow-peer catch-up!
            DlcFightManager.ResetForTests();
            DlcFightManager.ClockSeconds = () => simClock;
            DlcFightManager.EnableBackgroundWrestleTick = false;
            DlcFightManager.ReadyBarrierTimeoutMsOverride = 0;
            DlcFightManager.PostSettleFinishDelayMsOverride = 0;
            DlcFightManager.LoadingStageBarrierTimeoutMsOverride = 60;
            DlcFightManager.PostSettleFinishDelayMsOverride = 0;
            DlcFightManager.LocalMainSessionResolverOverride = id => id == guestUid || id == guestWire ? guestMain.Session : null;
            while (hostOutboundP2P.TryDequeue(out _)) { }
            while (guestOutboundP2P.TryDequeue(out _)) { }
            activeStartJson = null;

            using var toHostFight = new LoopbackSessionHarness(hc, hp, hi, "cl-to-hf", true, false, encrypted: false);
            using var toGuestFight = new LoopbackSessionHarness(gc, gp, gi, "cl-to-gf", true, false, encrypted: false);

            var toHostSide = DlcFightManager.LaunchFromRoom(new DlcRoomFightLaunchSpec
            {
                RoomId = "cl-to-room",
                FightId = "cl-to-host",
                WorldId = 902,
                LevelId = 9002,
                SubMode = DlcRelinkModule.RoomSubModeCasual,
                HostPeerId = hostPeer,
                Participants =
                [
                    new DlcRoomFightParticipant
                    {
                        PlayerId = hostUid, WireUid = hostWire, ControllerId = 1, PeerId = hostPeer, IsLocal = true, MainSession = hostMain.Session,
                        PlayerData = new DlcRoomPlayerData { Id = hostUid, Name = hp.PlayerData.Name, Leader = true, WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(hp, hst) }
                    },
                    new DlcRoomFightParticipant
                    {
                        PlayerId = guestUid, WireUid = guestWire, ControllerId = 2, PeerId = guestPeer, IsLocal = false,
                        PlayerData = new DlcRoomPlayerData { Id = guestUid, Name = gp.PlayerData.Name, Leader = false, WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(gp, gst) }
                    }
                ]
            });
            string toGuestStartJson = activeStartJson!.Replace("\"cl-to-host\"", "\"cl-to-guest\"");
            DlcFightManager.OnRemoteFightStartReceived(hostPeer, hostWire, "cl-to-room", "cl-to-guest", toGuestStartJson);
            var toGuestSide = DlcFightManager.GetFightById("cl-to-guest")!;

            var thn = ReadHarnessPush<NewJoinWorldNotify>(hostMain, nameof(NewJoinWorldNotify));
            var tgn = ReadHarnessPush<NewJoinWorldNotify>(guestMain, nameof(NewJoinWorldNotify));
            SendHarnessRequest(toHostFight, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = thn.WorldNo, PlayerId = hostUid, Token = thn.Token });
            SendHarnessRequest(toGuestFight, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = tgn.WorldNo, PlayerId = guestUid, Token = tgn.Token });

            void PumpToP2P()
            {
                while (guestOutboundP2P.TryDequeue(out var gf))
                {
                    if (gf.ToCtrl == 0 || gf.ToCtrl == 1)
                        toHostSide.HandleRemoteP2PFrame(guestPeer, gf.FromCtrl, gf.ToCtrl, gf.PacketName, gf.RawBytes);
                }
                while (hostOutboundP2P.TryDequeue(out var hf))
                {
                    if (hf.ToCtrl == 0 || hf.ToCtrl == 2)
                        toGuestSide.HandleRemoteP2PFrame(hostPeer, hf.FromCtrl, hf.ToCtrl, hf.PacketName, hf.RawBytes);
                }
            }
            for (int spin = 0; spin < 50 && guestOutboundP2P.IsEmpty; spin++) Thread.Sleep(10);
            PumpToP2P();
            for (int spin = 0; spin < 50 && hostOutboundP2P.IsEmpty; spin++) Thread.Sleep(10);
            PumpToP2P();
            _ = ReadHarnessResponseBytes(toHostFight, nameof(JoinWorldResponse));
            _ = ReadHarnessResponseBytes(toGuestFight, nameof(JoinWorldResponse));

            // Deliver early ControlStartFightNotify directly to Guest BEFORE Guest sends LoadCompleteRequest:
            // Guest MUST NOT push StartFightNotify prematurely (heartbeat response arrives cleanly with nothing ahead of it).
            toGuestSide.HandleRemoteP2PFrame(hostPeer, 1, 2, DlcFightSession.ControlStartFightNotify, []);
            SendHarnessRequest(toGuestFight, nameof(FightHeartbeatRequest), 90, new FightHeartbeatRequest());
            Packet earlyGuestFence = toGuestFight.ReadPacket("early-guest-start-fence");
            AssertEqual(Packet.ContentType.Response, earlyGuestFence.Type, "Early ControlStartFightNotify does not prematurely push StartFightNotify before Guest LoadComplete");
            AssertEqual(nameof(FightHeartbeatResponse),
                MessagePackSerializer.Deserialize<Packet.Response>(earlyGuestFence.Content, Packet.PlaintextInboundOptions).Name,
                "Guest heartbeat arrives cleanly without premature StartFightNotify");

            // Host progresses alone across all 3 loading barriers via 60ms LoadingStageBarrierTimeoutMsOverride while Guest is slow:
            simClock = 800.0;
            SendHarnessRequest(toHostFight, nameof(LoadCompleteRequest), 2, new LoadCompleteRequest());
            _ = ReadHarnessResponse<LoadCompleteResponse>(toHostFight, nameof(LoadCompleteResponse));
            AssertEqual(0, ReadHarnessPush<StartFightNotify>(toHostFight, nameof(StartFightNotify)).Code,
                "LoadComplete timeout releases Host StartFightNotify without waiting forever for slow Guest");

            toHostFight.SendClientPush("XRpcCommon", DlcFightXRpcCodec.BuildCommon("RpcPlayerEnterLevelComplete", BigWorldXRpc.Args((int)hostUid), 0, 15, 1));
            AssertEqual(9002, ReadHarnessXRpcPush(toHostFight, "XRpcCommon", "RpcBeginCheckRLObjectCompleted").LevelId,
                "EnterLevel timeout releases Host RpcBeginCheckRLObjectCompleted");

            toHostFight.SendClientPush("XRpcCommon", DlcFightXRpcCodec.BuildCommon("RpcRLObjectLoadCompleted", BigWorldXRpc.Args((int)hostUid), 0, 15, 1));
            var toHostBegin = ReadHarnessXRpcPush(toHostFight, "XRpcCommon", "RpcBeginUpdateLevel");
            AssertEqual(9002, toHostBegin.LevelId, "RLObject timeout releases Host RpcBeginUpdateLevel");
            AssertTrue(Math.Abs(ReadArgFloat(toHostBegin.Args, 0)) < 0.001f, "Host RpcBeginUpdateLevel starts at 0.0s");
            AssertTrue(hostOutboundP2P.IsEmpty, "Host never sent premature loading releases to slow Guest before Guest reached each stage");

            // Now 5.5s later, slow Guest finishes loading and catches up immediately at every step with elapsed time > 0!
            simClock = 805.5;
            SendHarnessRequest(toGuestFight, nameof(LoadCompleteRequest), 2, new LoadCompleteRequest());
            _ = ReadHarnessResponse<LoadCompleteResponse>(toGuestFight, nameof(LoadCompleteResponse));
            AssertEqual(0, ReadHarnessPush<StartFightNotify>(toGuestFight, nameof(StartFightNotify)).Code,
                "Slow Guest immediately receives StartFightNotify upon sending LoadCompleteRequest");
            for (int spin = 0; spin < 50 && guestOutboundP2P.IsEmpty; spin++) Thread.Sleep(10);
            PumpToP2P();

            toGuestFight.SendClientPush("XRpcCommon", DlcFightXRpcCodec.BuildCommon("RpcPlayerEnterLevelComplete", BigWorldXRpc.Args((int)guestUid), 0, 15, 2));
            for (int spin = 0; spin < 50 && guestOutboundP2P.IsEmpty; spin++) Thread.Sleep(10);
            PumpToP2P();
            AssertEqual(9002, ReadHarnessXRpcPush(toGuestFight, "XRpcCommon", "RpcBeginCheckRLObjectCompleted").LevelId,
                "Slow Guest immediately receives unicast RpcBeginCheckRLObjectCompleted");

            toGuestFight.SendClientPush("XRpcCommon", DlcFightXRpcCodec.BuildCommon("RpcRLObjectLoadCompleted", BigWorldXRpc.Args((int)guestUid), 0, 15, 2));
            for (int spin = 0; spin < 50 && guestOutboundP2P.IsEmpty; spin++) Thread.Sleep(10);
            PumpToP2P();
            var toGuestBegin = ReadHarnessXRpcPush(toGuestFight, "XRpcCommon", "RpcBeginUpdateLevel");
            AssertEqual(9002, toGuestBegin.LevelId, "Slow Guest immediately receives unicast RpcBeginUpdateLevel");
            AssertTrue(ReadArgFloat(toGuestBegin.Args, 0) >= 5.0f, "Slow Guest RpcBeginUpdateLevel carries current elapsed fight time (~5.5s)");

            // ---- Part 4: Pause-menu LeaveFightRequest (XFightOnlineManager.ForceExit) in Solo & Co-op ----
            // 4a. Solo LeaveFightRequest disposes fight, pushes RpcFinishFight + FightFinishNotify, and rebuilds room out of RoomStateFight!
            DlcFightManager.ResetForTests();
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
            DlcFightManager.EnsureInitialized();
            DlcFightManager.EnableBackgroundWrestleTick = false;
            DlcFightManager.PostSettleFinishDelayMsOverride = 0;

            using var leaveSoloFight = new LoopbackSessionHarness(hc, hp, hi, "cl-leave-sf", true, false, encrypted: false);
            SendHarnessRequest(hostMain, nameof(DlcRelinkCreateRoomAndSetMatchSubModeRequest), 501,
                new DlcRelinkCreateRoomAndSetMatchSubModeRequest { SubMode = DlcRelinkModule.RoomSubModeCasual, PreferredLevelIds = [9002] });
            AssertEqual(0, ReadHarnessResponse<DlcRelinkCreateRoomAndSetMatchSubModeResponse>(hostMain, nameof(DlcRelinkCreateRoomAndSetMatchSubModeResponse)).Code,
                "LeaveFight solo: create room succeeds");
            var leaveSoloRoom = DlcRoomModule.GetRoomForPlayer(hostUid)!;
            SendHarnessRequest(hostMain, nameof(DlcMatchRoomRequest), 502, new DlcMatchRoomRequest { WorldInfoId = 902, LevelId = 9002 });
            AssertEqual(0, ReadHarnessResponse<DlcMatchRoomResponse>(hostMain, nameof(DlcMatchRoomResponse)).Code,
                "LeaveFight solo: match room succeeds");
            AssertEqual(true, DlcRoomModule.TriggerPrepLaunchNow(leaveSoloRoom.RoomId), "LeaveFight solo: prep launch fires");
            var lsn = ReadHarnessPush<NewJoinWorldNotify>(hostMain, nameof(NewJoinWorldNotify));
            AssertEqual(DlcRoomModule.RoomStateFight, DlcRoomModule.GetRoomForPlayer(hostUid)!.State, "Room enters RoomStateFight");

            SendHarnessRequest(leaveSoloFight, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = lsn.WorldNo, PlayerId = hostUid, Token = lsn.Token });
            _ = ReadHarnessResponseBytes(leaveSoloFight, nameof(JoinWorldResponse));

            SendHarnessRequest(leaveSoloFight, nameof(LeaveFightRequest), 2, new LeaveFightRequest());
            AssertEqual(0, ReadHarnessResponse<LeaveFightResponse>(leaveSoloFight, nameof(LeaveFightResponse)).Code,
                "Solo LeaveFightRequest returns LeaveFightResponse Code=0");
            _ = ReadHarnessXRpcPush(leaveSoloFight, "XRpcCommon", "RpcFinishFight");
            AssertEqual(0, ReadHarnessPush<FightFinishNotify>(leaveSoloFight, nameof(FightFinishNotify)).Code,
                "Solo LeaveFightRequest delivers FightFinishNotify");
            AssertTrue(DlcFightManager.GetFightByWorldNo(lsn.WorldNo) is null, "Solo LeaveFightRequest disposes fight session");
            var rebuiltAfterLeave = ReadHarnessPush<DlcRebuildRoomAfterFight>(hostMain, nameof(DlcRebuildRoomAfterFight));
            AssertEqual(DlcRoomModule.RoomStateNormal, rebuiltAfterLeave.RoomData.State, "Solo LeaveFightRequest rebuilds room to RoomStateNormal");
            AssertEqual(DlcRoomModule.RoomStateNormal, DlcRoomModule.GetRoomForPlayer(hostUid)!.State, "Server room is no longer stuck in RoomStateFight");

            // Duplicate LeaveFightRequest on already-disposed fight socket still returns LeaveFightResponse Code=0 via manager fallback.
            SendHarnessRequest(leaveSoloFight, nameof(LeaveFightRequest), 3, new LeaveFightRequest());
            AssertEqual(0, ReadHarnessResponse<LeaveFightResponse>(leaveSoloFight, nameof(LeaveFightResponse)).Code,
                "Post-dispose LeaveFightRequest fallback returns LeaveFightResponse Code=0");

            // 4b. Co-op Guest LeaveFightRequest exits Guest cleanly without killing Host's fight; Host LeaveFightRequest aborts both!
            DlcFightManager.ResetForTests();
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
            DlcFightManager.EnsureInitialized();
            DlcFightManager.EnableBackgroundWrestleTick = false;
            DlcFightManager.ReadyBarrierTimeoutMsOverride = 0;
            DlcFightManager.PostSettleFinishDelayMsOverride = 0;
            DlcFightManager.LocalMainSessionResolverOverride = id => id == guestUid || id == guestWire ? guestMain.Session : null;
            while (hostOutboundP2P.TryDequeue(out _)) { }
            while (guestOutboundP2P.TryDequeue(out _)) { }
            activeStartJson = null;

            bool guestLeftP2POnLeaveFight = false;
            P2PBridge.JoinRelinkFightOverride = (_, _, _) => true;
            P2PBridge.LeaveRelinkFightOverride = fid => { if (fid == "cl-lf-guest") guestLeftP2POnLeaveFight = true; return true; };
            P2PBridge.SendRelinkFightStartOverride = (_, _, _, json) => { activeStartJson = json; return true; };
            P2PBridge.SendRelinkFightFrameOverride = (_, fromCtrl, toCtrl, pktName, raw) =>
            {
                if (fromCtrl == 1) hostOutboundP2P.Enqueue((fromCtrl, toCtrl, pktName, raw));
                else guestOutboundP2P.Enqueue((fromCtrl, toCtrl, pktName, raw));
                return true;
            };

            using var lfHostFight = new LoopbackSessionHarness(hc, hp, hi, "cl-lf-hf", true, false, encrypted: false);
            using var lfGuestFight = new LoopbackSessionHarness(gc, gp, gi, "cl-lf-gf", true, false, encrypted: false);

            var lfHostSide = DlcFightManager.LaunchFromRoom(new DlcRoomFightLaunchSpec
            {
                RoomId = "cl-lf-room",
                FightId = "cl-lf-host",
                WorldId = 902,
                LevelId = 9002,
                SubMode = DlcRelinkModule.RoomSubModeCasual,
                HostPeerId = hostPeer,
                Participants =
                [
                    new DlcRoomFightParticipant
                    {
                        PlayerId = hostUid, WireUid = hostWire, ControllerId = 1, PeerId = hostPeer, IsLocal = true, MainSession = hostMain.Session,
                        PlayerData = new DlcRoomPlayerData { Id = hostUid, Name = hp.PlayerData.Name, Leader = true, WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(hp, hst) }
                    },
                    new DlcRoomFightParticipant
                    {
                        PlayerId = guestUid, WireUid = guestWire, ControllerId = 2, PeerId = guestPeer, IsLocal = false,
                        PlayerData = new DlcRoomPlayerData { Id = guestUid, Name = gp.PlayerData.Name, Leader = false, WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(gp, gst) }
                    }
                ]
            });
            DlcFightManager.OnRemoteFightStartReceived(hostPeer, hostWire, "cl-lf-room", "cl-lf-guest", activeStartJson!.Replace("\"cl-lf-host\"", "\"cl-lf-guest\""));
            var lfGuestSide = DlcFightManager.GetFightById("cl-lf-guest")!;
            var lfhn = ReadHarnessPush<NewJoinWorldNotify>(hostMain, nameof(NewJoinWorldNotify));
            var lfgn = ReadHarnessPush<NewJoinWorldNotify>(guestMain, nameof(NewJoinWorldNotify));
            SendHarnessRequest(lfHostFight, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = lfhn.WorldNo, PlayerId = hostUid, Token = lfhn.Token });
            SendHarnessRequest(lfGuestFight, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = lfgn.WorldNo, PlayerId = guestUid, Token = lfgn.Token });
            for (int spin = 0; spin < 50 && guestOutboundP2P.IsEmpty; spin++) Thread.Sleep(10);
            while (guestOutboundP2P.TryDequeue(out var gf)) lfHostSide.HandleRemoteP2PFrame(guestPeer, gf.FromCtrl, gf.ToCtrl, gf.PacketName, gf.RawBytes);
            for (int spin = 0; spin < 50 && hostOutboundP2P.IsEmpty; spin++) Thread.Sleep(10);
            while (hostOutboundP2P.TryDequeue(out var hf)) lfGuestSide.HandleRemoteP2PFrame(hostPeer, hf.FromCtrl, hf.ToCtrl, hf.PacketName, hf.RawBytes);
            _ = ReadHarnessResponseBytes(lfHostFight, nameof(JoinWorldResponse));
            _ = ReadHarnessResponseBytes(lfGuestFight, nameof(JoinWorldResponse));

            // Guest clicks Exit Fight -> sends LeaveFightRequest.
            SendHarnessRequest(lfGuestFight, nameof(LeaveFightRequest), 2, new LeaveFightRequest());
            AssertEqual(0, ReadHarnessResponse<LeaveFightResponse>(lfGuestFight, nameof(LeaveFightResponse)).Code,
                "Co-op Guest LeaveFightRequest returns Code=0");
            _ = ReadHarnessXRpcPush(lfGuestFight, "XRpcCommon", "RpcFinishFight");
            _ = ReadHarnessPush<FightFinishNotify>(lfGuestFight, nameof(FightFinishNotify));
            for (int spin = 0; spin < 50 && !Volatile.Read(ref guestLeftP2POnLeaveFight); spin++) Thread.Sleep(10);
            AssertEqual(true, Volatile.Read(ref guestLeftP2POnLeaveFight), "Guest LeaveFightRequest leaves P2P fight stream");
            AssertEqual(true, lfGuestSide.IsDisposed, "Guest fight session disposed on LeaveFightRequest");
            AssertEqual(false, lfHostSide.IsDisposed, "Host fight session stays alive when Guest leaves");

            // Host observes P2P FRAME_TYPE_LEAVE -> broadcasts RpcControllerLeaveLevel(9002, 2).
            lfHostSide.HandleRemotePeerDisconnected(guestPeer, 2, "left");
            var leaveNotice = ReadHarnessXRpcPush(lfHostFight, "XRpcCommon", "RpcControllerLeaveLevel");
            AssertEqual(9002, ReadArgInt(leaveNotice.Args, 0), "Host broadcasts RpcControllerLeaveLevel level=9002");
            AssertEqual(2, ReadArgInt(leaveNotice.Args, 1), "Host broadcasts RpcControllerLeaveLevel ctrl=2");

            // Host clicks Exit Fight -> sends LeaveFightRequest -> Host disposes cleanly.
            SendHarnessRequest(lfHostFight, nameof(LeaveFightRequest), 2, new LeaveFightRequest());
            AssertEqual(0, ReadHarnessResponse<LeaveFightResponse>(lfHostFight, nameof(LeaveFightResponse)).Code,
                "Co-op Host LeaveFightRequest returns Code=0");
            _ = ReadHarnessXRpcPush(lfHostFight, "XRpcCommon", "RpcFinishFight");
            _ = ReadHarnessPush<FightFinishNotify>(lfHostFight, nameof(FightFinishNotify));
            AssertEqual(true, lfHostSide.IsDisposed, "Host fight session disposed on LeaveFightRequest");
        }
        finally
        {
            CleanupRelinkFightTestPlayer(hostUid);
            CleanupRelinkFightTestPlayer(guestUid);
        }
    }

    /// <summary>
    /// Regression harness for the 7.0 Pause -> Quit/Retreat freeze bug:
    /// XFightClient.RequestExitFight calls StopUpdateLevel() + LeaveWorldRequest, and RpcFinishFight
    /// queues XExitFightJob whose Execute() blocks forever on CheckLuaSettleCb (XDlcWorld:HasResult)
    /// until DlcBossSettleResponse arrives on the main socket.
    /// Pins Solo Casual, Solo FinalRanking, Post-Win Retreat, P2P Co-op Guest Retreat, P2P Co-op Host Retreat,
    /// P2P Host Crash Fallback, and Same-Server Local Co-op Guest Retreat.
    /// </summary>
    private static void ValidateRelinkRetreatForceExitFlows()
    {
        const long hostUid = 98_701;
        const long guestUid = 98_702;
        const uint hostWire = 0x4009_0001u;
        const uint guestWire = 0x4009_0002u;
        const string hostPeer = "1111111111111111111111111111111111111111111111111111111111111111";
        const string guestPeer = "2222222222222222222222222222222222222222222222222222222222222222";

        CleanupRelinkFightTestPlayer(hostUid);
        CleanupRelinkFightTestPlayer(guestUid);
        (Player hp, Inventory hi, Character hc) = CreateAndInsertRelinkFightPlayer(hostUid, "RetreatHost");
        (Player gp, Inventory gi, Character gc) = CreateAndInsertRelinkFightPlayer(guestUid, "RetreatGuest");
        var hst = DlcRelinkModule.EnsureState(hp, DlcRelinkModule.Clock(), out _);
        var gst = DlcRelinkModule.EnsureState(gp, DlcRelinkModule.Clock(), out _);
        hp.Save();
        gp.Save();

        using var hostMain = new LoopbackSessionHarness(hc, hp, hi, "retreat-host-main", true, true);
        using var guestMain = new LoopbackSessionHarness(gc, gp, gi, "retreat-guest-main", true, true);

        bool savedP2PEnabled = AscNet.Common.Common.config.P2P.Enabled;
        try
        {
            AscNet.Common.Common.config.P2P.Enabled = true;
            // ---- 1. Solo Casual Pause Retreat (LeaveWorldRequest) ----
            DlcFightManager.ResetForTests();
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
            DlcFightManager.EnsureInitialized();
            double simClock = 1000.0;
            DlcFightManager.ClockSeconds = () => simClock;
            DlcFightManager.EnableBackgroundWrestleTick = false;
            DlcFightManager.PostSettleFinishDelayMsOverride = 0;

            long storeCoinBefore = hi.Items.FirstOrDefault(i => i.Id == DlcRelinkModule.StoreCoinItemId)?.Count ?? 0L;
            long gameplayCoinBefore = hi.Items.FirstOrDefault(i => i.Id == DlcRelinkModule.GameplayCoinItemId)?.Count ?? 0L;
            int fightTimesBefore = hst.Levels.TryGetValue(9002, out var preRec) ? preRec.FightTimes : 0;

            SendHarnessRequest(hostMain, nameof(DlcRelinkCreateRoomAndSetMatchSubModeRequest), 601,
                new DlcRelinkCreateRoomAndSetMatchSubModeRequest { SubMode = DlcRelinkModule.RoomSubModeCasual, PreferredLevelIds = [9002] });
            AssertEqual(0, ReadHarnessResponse<DlcRelinkCreateRoomAndSetMatchSubModeResponse>(hostMain, nameof(DlcRelinkCreateRoomAndSetMatchSubModeResponse)).Code,
                "Retreat solo: create room succeeds");
            var soloRoom = DlcRoomModule.GetRoomForPlayer(hostUid)!;
            SendHarnessRequest(hostMain, nameof(DlcMatchRoomRequest), 602, new DlcMatchRoomRequest { WorldInfoId = 902, LevelId = 9002 });
            AssertEqual(0, ReadHarnessResponse<DlcMatchRoomResponse>(hostMain, nameof(DlcMatchRoomResponse)).Code,
                "Retreat solo: match room succeeds");
            AssertEqual(true, DlcRoomModule.TriggerPrepLaunchNow(soloRoom.RoomId), "Retreat solo: launch succeeds");
            var soloJoin = ReadHarnessPush<NewJoinWorldNotify>(hostMain, nameof(NewJoinWorldNotify));

            using var soloFight = new LoopbackSessionHarness(hc, hp, hi, "retreat-solo-f", true, false, encrypted: false);
            SendHarnessRequest(soloFight, nameof(JoinWorldRequest), 1,
                new JoinWorldRequest { WorldNo = soloJoin.WorldNo, PlayerId = (int)hostUid, Token = soloJoin.Token });
            _ = ReadHarnessResponseBytes(soloFight, nameof(JoinWorldResponse));

            // Advance clock 42s and record 50% boss HP lost so partial defeat rewards WOULD trigger if ForceExit failed to suppress them.
            simClock += 42.0;
            soloFight.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction(
                "RpcLevelSetMemory", BigWorldXRpc.Args(1, 133026, 50), 9002, 1, 0, 1));
            Thread.Sleep(30);

            SendHarnessRequest(soloFight, nameof(LeaveWorldRequest), 2, new LeaveWorldRequest());
            AssertEqual(0, ReadHarnessResponse<LeaveWorldResponse>(soloFight, nameof(LeaveWorldResponse)).Code,
                "Solo LeaveWorldRequest returns LeaveWorldResponse Code=0");

            // Main socket MUST receive ForceExit DlcBossSettleResponse BEFORE/WITH RpcFinishFight so XExitFightJob unblocks!
            var soloSettle = ReadHarnessPush<DlcBossSettleResponse>(hostMain, nameof(DlcBossSettleResponse));
            AssertEqual(false, soloSettle.SettleData.ResultData.IsPlayerWin, "Solo retreat IsPlayerWin is false");
            AssertEqual(DlcFightSettlement.SettleStateForceExit, soloSettle.SettleData.ResultData.SettleState,
                "Solo retreat SettleState is ForceExit (1)");
            AssertEqual(42, soloSettle.SettleData.ResultData.FinishTime, "Solo retreat FinishTime reflects elapsed seconds");
            AssertTrue(soloSettle.SettleData.ResultData.PlayerData.TryGetValue(hostUid, out var soloPlayerData),
                "Solo retreat PlayerData contains local player");
            AssertEqual(42, soloPlayerData!.SettleTime, "Solo retreat PlayerData[uid].SettleTime matches elapsed time for XUiPanelDlcRelinkSettlementResult");
            AssertEqual(0, soloSettle.SettleData.RewardGoodsList.Count, "Solo retreat grants no partial defeat rewards");
            AssertEqual(0, soloSettle.SettleData.RelinkSettleResult.RewardGoodsList.Count, "Solo retreat RelinkSettleResult has no reward goods");
            AssertTrue(soloSettle.SettleData.RelinkSettleResult.SettleResults.Count == 1, "Solo retreat populates SettleResults");
            AssertTrue(soloSettle.SettleData.RelinkSettleResult.FinalRankingSettle is null, "Solo casual retreat has null FinalRankingSettle");

            _ = ReadHarnessXRpcPush(soloFight, "XRpcCommon", "RpcFinishFight");
            AssertEqual(0, ReadHarnessPush<FightFinishNotify>(soloFight, nameof(FightFinishNotify)).Code,
                "Solo retreat delivers FightFinishNotify");
            var soloRebuilt = ReadHarnessPush<DlcRebuildRoomAfterFight>(hostMain, nameof(DlcRebuildRoomAfterFight));
            AssertEqual(DlcRoomModule.RoomStateNormal, soloRebuilt.RoomData.State, "Solo retreat rebuilds room to RoomStateNormal");
            AssertTrue(DlcFightManager.GetFightByWorldNo(soloJoin.WorldNo) is null, "Solo retreat disposes fight session");

            AssertEqual(storeCoinBefore, hi.Items.FirstOrDefault(i => i.Id == DlcRelinkModule.StoreCoinItemId)?.Count ?? 0,
                "Solo retreat does not grant StoreCoin");
            AssertEqual(gameplayCoinBefore, hi.Items.FirstOrDefault(i => i.Id == DlcRelinkModule.GameplayCoinItemId)?.Count ?? 0,
                "Solo retreat does not grant GameplayCoin");
            AssertEqual(fightTimesBefore, hst.Levels.TryGetValue(9002, out var postRec) ? postRec.FightTimes : 0,
                "Solo retreat does not mutate FightTimes");

            // Duplicate LeaveWorldRequest on already-disposed fight socket still returns LeaveWorldResponse Code=0 cleanly.
            SendHarnessRequest(soloFight, nameof(LeaveWorldRequest), 3, new LeaveWorldRequest());
            AssertEqual(0, ReadHarnessResponse<LeaveWorldResponse>(soloFight, nameof(LeaveWorldResponse)).Code,
                "Post-dispose duplicate LeaveWorldRequest returns LeaveWorldResponse Code=0");

            // ---- 2. Solo FinalRanking Retreat (LeaveWorldRequest) ----
            DlcFightManager.ResetForTests();
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
            DlcFightManager.EnsureInitialized();
            simClock = 2000.0;
            DlcFightManager.ClockSeconds = () => simClock;
            DlcFightManager.EnableBackgroundWrestleTick = false;
            DlcFightManager.PostSettleFinishDelayMsOverride = 0;

            int rankScoreBefore = hst.FinalRankingScore;
            var frSpec = new DlcRoomFightLaunchSpec
            {
                RoomId = "retreat-fr-room",
                FightId = "retreat-fr-fight",
                WorldId = 902,
                LevelId = 9025,
                SubMode = DlcRelinkModule.RoomSubModeRank,
                ChallengeRankId = 1,
                FinalRankingNodes = [new DlcRelinkFinalRankingNode { NodeId = 1, LevelId = 9025, OrderIndex = 1 }],
                HostPeerId = hostPeer,
                Participants =
                [
                    new DlcRoomFightParticipant
                    {
                        PlayerId = hostUid, WireUid = hostWire, ControllerId = 1, PeerId = hostPeer, IsLocal = true, MainSession = hostMain.Session,
                        PlayerData = new DlcRoomPlayerData { Id = hostUid, Name = hp.PlayerData.Name, Leader = true, WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(hp, hst) }
                    }
                ]
            };
            _ = DlcFightManager.LaunchFromRoom(frSpec);
            var frJoin = ReadHarnessPush<NewJoinWorldNotify>(hostMain, nameof(NewJoinWorldNotify));
            using var frFight = new LoopbackSessionHarness(hc, hp, hi, "retreat-fr-f", true, false, encrypted: false);
            SendHarnessRequest(frFight, nameof(JoinWorldRequest), 1,
                new JoinWorldRequest { WorldNo = frJoin.WorldNo, PlayerId = (int)hostUid, Token = frJoin.Token });
            _ = ReadHarnessResponseBytes(frFight, nameof(JoinWorldResponse));

            simClock += 19.0;
            SendHarnessRequest(frFight, nameof(LeaveWorldRequest), 2, new LeaveWorldRequest());
            AssertEqual(0, ReadHarnessResponse<LeaveWorldResponse>(frFight, nameof(LeaveWorldResponse)).Code,
                "FinalRanking retreat returns LeaveWorldResponse Code=0");
            var frSettle = ReadHarnessPush<DlcBossSettleResponse>(hostMain, nameof(DlcBossSettleResponse));
            AssertEqual(DlcFightSettlement.SettleStateForceExit, frSettle.SettleData.ResultData.SettleState,
                "FinalRanking retreat SettleState is ForceExit (1)");
            AssertEqual(19, frSettle.SettleData.ResultData.FinishTime, "FinalRanking retreat FinishTime is 19s");
            AssertTrue(frSettle.SettleData.RelinkSettleResult.FinalRankingSettle is null,
                "FinalRanking retreat does not emit FinalRankingSettle rank mutation");
            AssertEqual(9025, frSettle.SettleData.ResultData.PlayerData[hostUid].RelinkResultData.FinalRankingFailLevelId,
                "FinalRanking retreat records current stage as FinalRankingFailLevelId");
            AssertEqual(rankScoreBefore, hst.FinalRankingScore, "FinalRanking retreat does not mutate player FinalRankingScore");
            _ = ReadHarnessXRpcPush(frFight, "XRpcCommon", "RpcFinishFight");
            _ = ReadHarnessPush<FightFinishNotify>(frFight, nameof(FightFinishNotify));

            // ---- 3. Post-Win Retreat during post-settle delay (must NOT double-settle or overwrite Win with ForceExit) ----
            DlcFightManager.ResetForTests();
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
            DlcFightManager.EnsureInitialized();
            simClock = 3000.0;
            DlcFightManager.ClockSeconds = () => simClock;
            DlcFightManager.EnableBackgroundWrestleTick = false;
            DlcFightManager.PostSettleFinishDelayMsOverride = 60_000; // keep fight alive in win portal countdown

            SendHarnessRequest(hostMain, nameof(DlcRelinkCreateRoomAndSetMatchSubModeRequest), 603,
                new DlcRelinkCreateRoomAndSetMatchSubModeRequest { SubMode = DlcRelinkModule.RoomSubModeCasual, PreferredLevelIds = [9002] });
            _ = ReadHarnessResponse<DlcRelinkCreateRoomAndSetMatchSubModeResponse>(hostMain, nameof(DlcRelinkCreateRoomAndSetMatchSubModeResponse));
            var postWinRoom = DlcRoomModule.GetRoomForPlayer(hostUid)!;
            SendHarnessRequest(hostMain, nameof(DlcMatchRoomRequest), 604, new DlcMatchRoomRequest { WorldInfoId = 902, LevelId = 9002 });
            _ = ReadHarnessResponse<DlcMatchRoomResponse>(hostMain, nameof(DlcMatchRoomResponse));
            AssertEqual(true, DlcRoomModule.TriggerPrepLaunchNow(postWinRoom.RoomId), "Post-win retreat: launch succeeds");
            var pwJoin = ReadHarnessPush<NewJoinWorldNotify>(hostMain, nameof(NewJoinWorldNotify));

            using var pwFight = new LoopbackSessionHarness(hc, hp, hi, "retreat-pw-f", true, false, encrypted: false);
            SendHarnessRequest(pwFight, nameof(JoinWorldRequest), 1,
                new JoinWorldRequest { WorldNo = pwJoin.WorldNo, PlayerId = (int)hostUid, Token = pwJoin.Token });
            _ = ReadHarnessResponseBytes(pwFight, nameof(JoinWorldResponse));

            simClock += 25.0;
            pwFight.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction(
                "RpcLevelSetMemory", BigWorldXRpc.Args(1, 133027, 1), 9002, 1, 0, 1));
            var winSettle = ReadHarnessPush<DlcBossSettleResponse>(hostMain, nameof(DlcBossSettleResponse));
            AssertEqual(true, winSettle.SettleData.ResultData.IsPlayerWin, "Boss kill settles as Win before early exit");
            AssertEqual(DlcFightSettlement.SettleStateNone, winSettle.SettleData.ResultData.SettleState, "Boss kill SettleState is None (0)");

            // Tap Retreat during portal countdown: immediately finishes without sending a second ForceExit DlcBossSettleResponse.
            SendHarnessRequest(pwFight, nameof(LeaveWorldRequest), 2, new LeaveWorldRequest());
            AssertEqual(0, ReadHarnessResponse<LeaveWorldResponse>(pwFight, nameof(LeaveWorldResponse)).Code,
                "Post-win LeaveWorldRequest returns Code=0");
            _ = ReadHarnessXRpcPush(pwFight, "XRpcCommon", "RpcFinishFight");
            _ = ReadHarnessPush<FightFinishNotify>(pwFight, nameof(FightFinishNotify));
            var pwMainPushes = DrainHarnessPushNames(hostMain, nameof(DlcRebuildRoomAfterFight));
            AssertEqual(false, pwMainPushes.Contains(nameof(DlcBossSettleResponse)),
                "Post-win Retreat MUST NOT push a second ForceExit DlcBossSettleResponse");

            // ---- 4. P2P Co-op Guest Retreat (LeaveWorldRequest on Guest; Host fight + Host room stay alive!) ----
            DlcFightManager.ResetForTests();
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
            DlcFightManager.EnsureInitialized();
            simClock = 4000.0;
            DlcFightManager.ClockSeconds = () => simClock;
            DlcFightManager.EnableBackgroundWrestleTick = false;
            DlcFightManager.ReadyBarrierTimeoutMsOverride = 0;
            DlcFightManager.PostSettleFinishDelayMsOverride = 0;
            DlcFightManager.LocalMainSessionResolverOverride = id => id == guestUid || id == guestWire ? guestMain.Session : null;
            P2PBridge.SetConnectedForTests(true);

            var hostP2POut = new ConcurrentQueue<(byte FromCtrl, byte ToCtrl, string PacketName, byte[] RawBytes)>();
            var guestP2POut = new ConcurrentQueue<(byte FromCtrl, byte ToCtrl, string PacketName, byte[] RawBytes)>();
            string? capturedStartJson = null;
            bool guestLeftFightP2P = false;
            P2PBridge.JoinRelinkFightOverride = (_, _, _) => true;
            P2PBridge.LeaveRelinkFightOverride = fid => { if (fid == "coop-retreat-g") guestLeftFightP2P = true; return true; };
            P2PBridge.SendRelinkFightStartOverride = (_, _, _, json) => { capturedStartJson = json; return true; };
            P2PBridge.SendRelinkFightFrameOverride = (_, fromCtrl, toCtrl, pktName, raw) =>
            {
                if (fromCtrl == 1) hostP2POut.Enqueue((fromCtrl, toCtrl, pktName, raw));
                else guestP2POut.Enqueue((fromCtrl, toCtrl, pktName, raw));
                return true;
            };

            // Create a real Host room + remote Guest member, enter Prep -> Launch into RoomStateFight (PrepStage still set!).
            P2PBridge.SetLocalIdentityForTests(hostPeer, hostWire);
            SendHarnessRequest(hostMain, nameof(DlcRelinkCreateRoomAndSetMatchSubModeRequest), 605,
                new DlcRelinkCreateRoomAndSetMatchSubModeRequest { SubMode = DlcRelinkModule.RoomSubModeCasual, PreferredLevelIds = [9002] });
            _ = ReadHarnessResponse<DlcRelinkCreateRoomAndSetMatchSubModeResponse>(hostMain, nameof(DlcRelinkCreateRoomAndSetMatchSubModeResponse));
            var coopHostRoom = DlcRoomModule.GetRoomForPlayer(hostUid)!;
            string hostRoomId = coopHostRoom.RoomId;

            // Add remote Guest into Host room via real P2P join handler.
            DlcRoomModule.OnP2PRelinkRoomJoin(
                guestPeer,
                guestWire,
                hostRoomId,
                new P2PPeerProfile { Name = "RetreatGuest", Level = 80 },
                "{\"character_id\":1021005,\"final_ranking_id\":1}");
            AssertEqual(2, coopHostRoom.Members.Count, "Host room has Host + remote Guest");
            coopHostRoom.PrepStage = DlcRelinkModule.PrepStagePrep;
            coopHostRoom.State = DlcRoomModule.RoomStateFight;
            while (P2PBridge.TryDequeueOutboundCommandForTests(out _)) { }

            // Create Guest's real remote shadow room (distinct room id so same-process Host Rooms[hostRoomId] does not shadow P2P join).
            const string guestShadowRoomId = "remote-coop-retreat-room";
            P2PBridge.SetLocalIdentityForTests(guestPeer, guestWire);
            string guestFightShadowSnap = $$"""
                {"room_id":"{{guestShadowRoomId}}","host_peer_id":"{{hostPeer}}","world_id":902,"level_id":9002,"is_online":true,"auto_match":true,
                 "state":{{DlcRoomModule.RoomStateFight}},"ability_limit":0,"sub_mode":0,"preferred_level_ids":[9002],"need_match_teammate":true,
                 "prep_stage":{{DlcRelinkModule.PrepStagePrep}},
                 "leader_wire_uid":{{hostWire}},"original_leader_wire_uid":{{hostWire}},
                 "members":[
                    {"peer_id":"{{hostPeer}}","wire_uid":{{hostWire}},"state":0,"show_state":1,"character_id":1051005,"final_ranking_id":1,"player_data":{"Id":{{hostWire}},"Name":"RetreatHost","Level":80} },
                    {"peer_id":"{{guestPeer}}","wire_uid":{{guestWire}},"state":0,"show_state":1,"character_id":1021005,"final_ranking_id":1,"player_data":{"Id":{{guestWire}},"Name":"RetreatGuest","Level":80} }
                 ]}
                """.Replace("\n", "").Replace("\r", "");
            _ = Task.Run(() =>
            {
                for (int i = 0; i < 200; i++)
                {
                    if (P2PBridge.TryDequeueOutboundCommandForTests(out string cmdLine)
                        && cmdLine.Contains("\"send_relink_room_join\"", StringComparison.Ordinal))
                    {
                        string escapedSnap = Newtonsoft.Json.JsonConvert.ToString(guestFightShadowSnap);
                        P2PBridge.HandleEventLine($$"""
                            {"event":"relink_room_join_ack","from_peer":"{{hostPeer}}","from_uid":{{hostWire}},
                             "room_id":"{{guestShadowRoomId}}","accepted":true,"code":0,"payload_json":{{escapedSnap}}}
                            """);
                        return;
                    }
                    Thread.Sleep(5);
                }
            });
            SendHarnessRequest(guestMain, nameof(DlcEnterTargetRoomRequest), 606,
                new DlcEnterTargetRoomRequest { RoomId = guestShadowRoomId, NodeId = hostPeer, WorldId = 902, LevelId = 9002 });
            AssertEqual(0, ReadHarnessResponse<DlcEnterTargetRoomResponse>(guestMain, nameof(DlcEnterTargetRoomResponse)).Code,
                "Guest joined shadow room");
            AssertTrue(DlcRoomModule.GetRoomForPlayer(guestUid) is { IsRemoteShadow: true, State: DlcRoomModule.RoomStateFight },
                "Guest shadow room is in RoomStateFight");
            while (P2PBridge.TryDequeueOutboundCommandForTests(out _)) { }

            using var coopHostFight = new LoopbackSessionHarness(hc, hp, hi, "coop-retreat-hf", true, false, encrypted: false);
            using var coopGuestFight = new LoopbackSessionHarness(gc, gp, gi, "coop-retreat-gf", true, false, encrypted: false);

            var hostFightObj = DlcFightManager.LaunchFromRoom(new DlcRoomFightLaunchSpec
            {
                RoomId = hostRoomId,
                FightId = "coop-retreat-h",
                WorldId = 902,
                LevelId = 9002,
                SubMode = DlcRelinkModule.RoomSubModeCasual,
                HostPeerId = hostPeer,
                Participants =
                [
                    new DlcRoomFightParticipant
                    {
                        PlayerId = hostUid, WireUid = hostWire, ControllerId = 1, PeerId = hostPeer, IsLocal = true, MainSession = hostMain.Session,
                        PlayerData = new DlcRoomPlayerData { Id = hostUid, Name = hp.PlayerData.Name, Leader = true, WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(hp, hst) }
                    },
                    new DlcRoomFightParticipant
                    {
                        PlayerId = guestUid, WireUid = guestWire, ControllerId = 2, PeerId = guestPeer, IsLocal = false,
                        PlayerData = new DlcRoomPlayerData { Id = guestUid, Name = gp.PlayerData.Name, Leader = false, WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(gp, gst) }
                    }
                ]
            });
            DlcFightManager.OnRemoteFightStartReceived(hostPeer, hostWire, guestShadowRoomId, "coop-retreat-g",
                capturedStartJson!
                    .Replace("\"coop-retreat-h\"", "\"coop-retreat-g\"")
                    .Replace($"\"{hostRoomId}\"", $"\"{guestShadowRoomId}\""));
            var guestFightObj = DlcFightManager.GetFightById("coop-retreat-g")!;
            var chn = ReadHarnessPush<NewJoinWorldNotify>(hostMain, nameof(NewJoinWorldNotify));
            var cgn = ReadHarnessPush<NewJoinWorldNotify>(guestMain, nameof(NewJoinWorldNotify));

            SendHarnessRequest(coopHostFight, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = chn.WorldNo, PlayerId = (int)hostUid, Token = chn.Token });
            SendHarnessRequest(coopGuestFight, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = cgn.WorldNo, PlayerId = (int)guestUid, Token = cgn.Token });
            for (int spin = 0; spin < 50 && guestP2POut.IsEmpty; spin++) Thread.Sleep(10);
            while (guestP2POut.TryDequeue(out var gf)) hostFightObj.HandleRemoteP2PFrame(guestPeer, gf.FromCtrl, gf.ToCtrl, gf.PacketName, gf.RawBytes);
            for (int spin = 0; spin < 50 && hostP2POut.IsEmpty; spin++) Thread.Sleep(10);
            while (hostP2POut.TryDequeue(out var hf)) guestFightObj.HandleRemoteP2PFrame(hostPeer, hf.FromCtrl, hf.ToCtrl, hf.PacketName, hf.RawBytes);
            _ = ReadHarnessResponseBytes(coopHostFight, nameof(JoinWorldResponse));
            _ = ReadHarnessResponseBytes(coopGuestFight, nameof(JoinWorldResponse));

            // Guest taps Retreat -> LeaveWorldRequest!
            simClock += 31.0;
            SendHarnessRequest(coopGuestFight, nameof(LeaveWorldRequest), 2, new LeaveWorldRequest());
            AssertEqual(0, ReadHarnessResponse<LeaveWorldResponse>(coopGuestFight, nameof(LeaveWorldResponse)).Code,
                "Co-op Guest LeaveWorldRequest returns Code=0");
            var guestRetreatSettle = ReadHarnessPush<DlcBossSettleResponse>(guestMain, nameof(DlcBossSettleResponse));
            AssertEqual(DlcFightSettlement.SettleStateForceExit, guestRetreatSettle.SettleData.ResultData.SettleState,
                "Co-op Guest retreat receives ForceExit (1) DlcBossSettleResponse");
            AssertEqual(false, guestRetreatSettle.SettleData.ResultData.IsPlayerWin, "Co-op Guest retreat IsPlayerWin is false");
            AssertEqual(31, guestRetreatSettle.SettleData.ResultData.PlayerData[guestUid].SettleTime,
                "Co-op Guest retreat SettleTime is 31s");
            _ = ReadHarnessPush<DlcRoomRemoveNotify>(guestMain, nameof(DlcRoomRemoveNotify));
            _ = ReadHarnessXRpcPush(coopGuestFight, "XRpcCommon", "RpcFinishFight");
            _ = ReadHarnessPush<FightFinishNotify>(coopGuestFight, nameof(FightFinishNotify));
            AssertEqual(true, guestFightObj.IsDisposed, "Co-op Guest fight session disposed on LeaveWorldRequest");
            AssertTrue(DlcRoomModule.GetRoomForPlayer(guestUid) is null, "Co-op Guest detached from stale RoomStateFight shadow room");
            for (int spin = 0; spin < 50 && !Volatile.Read(ref guestLeftFightP2P); spin++) Thread.Sleep(10);
            AssertEqual(true, Volatile.Read(ref guestLeftFightP2P), "Co-op Guest leaves P2P fight stream");

            bool guestSentRoomLeave = false;
            while (P2PBridge.TryDequeueOutboundCommandForTests(out string outCmd))
            {
                if (outCmd.Contains("\"send_relink_room_leave\"", StringComparison.Ordinal) && outCmd.Contains(guestShadowRoomId, StringComparison.Ordinal))
                    guestSentRoomLeave = true;
            }
            AssertEqual(true, guestSentRoomLeave, "Co-op Guest notifies Host of room leave via send_relink_room_leave");

            // Deliver Guest's ControlGuestLeave P2P frame + room leave to Host -> Host stays in fight & Host room is NOT dissolved!
            bool sawGuestLeaveFrame = false;
            while (guestP2POut.TryDequeue(out var gf))
            {
                if (gf.PacketName == DlcFightSession.ControlGuestLeave)
                    sawGuestLeaveFrame = true;
                hostFightObj.HandleRemoteP2PFrame(guestPeer, gf.FromCtrl, gf.ToCtrl, gf.PacketName, gf.RawBytes);
            }
            AssertEqual(true, sawGuestLeaveFrame, "Co-op Guest sends ControlGuestLeave frame to Host before leaving");
            var hostSawLeaveLevel = ReadHarnessXRpcPush(coopHostFight, "XRpcCommon", "RpcControllerLeaveLevel");
            AssertEqual(9002, ReadArgInt(hostSawLeaveLevel.Args, 0), "Host broadcasts RpcControllerLeaveLevel level=9002");
            AssertEqual(2, ReadArgInt(hostSawLeaveLevel.Args, 1), "Host broadcasts RpcControllerLeaveLevel ctrl=2");
            AssertEqual(false, hostFightObj.IsDisposed, "Host fight remains alive after Guest retreats");

            P2PBridge.SetLocalIdentityForTests(hostPeer, hostWire);
            DlcRoomModule.OnP2PRelinkRoomLeave(guestPeer, guestWire, hostRoomId, 0);
            var hostRoomAfterGuestLeft = DlcRoomModule.GetRoomForPlayer(hostUid);
            AssertTrue(hostRoomAfterGuestLeft is not null && hostRoomAfterGuestLeft.RoomId == hostRoomId,
                "Host room MUST NOT dissolve when Guest leaves mid-fight even with PrepStage still set");
            AssertEqual(DlcRoomModule.RoomStateFight, hostRoomAfterGuestLeft!.State, "Host room remains in RoomStateFight");
            AssertEqual(1, hostRoomAfterGuestLeft.Members.Count, "Departed Guest removed from Host room");

            // ---- 5. P2P Co-op Host Retreat (LeaveWorldRequest on Host; BOTH Host and Guest receive ForceExit DlcBossSettleResponse!) ----
            DlcFightManager.ResetForTests();
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
            DlcFightManager.EnsureInitialized();
            simClock = 5000.0;
            DlcFightManager.ClockSeconds = () => simClock;
            DlcFightManager.EnableBackgroundWrestleTick = false;
            DlcFightManager.ReadyBarrierTimeoutMsOverride = 0;
            DlcFightManager.PostSettleFinishDelayMsOverride = 0;
            DlcFightManager.LocalMainSessionResolverOverride = id => id == guestUid || id == guestWire ? guestMain.Session : null;
            while (hostP2POut.TryDequeue(out _)) { }
            while (guestP2POut.TryDequeue(out _)) { }
            capturedStartJson = null;

            P2PBridge.JoinRelinkFightOverride = (_, _, _) => true;
            P2PBridge.LeaveRelinkFightOverride = _ => true;
            P2PBridge.SendRelinkFightStartOverride = (_, _, _, json) => { capturedStartJson = json; return true; };
            P2PBridge.SendRelinkFightFrameOverride = (_, fromCtrl, toCtrl, pktName, raw) =>
            {
                if (fromCtrl == 1) hostP2POut.Enqueue((fromCtrl, toCtrl, pktName, raw));
                else guestP2POut.Enqueue((fromCtrl, toCtrl, pktName, raw));
                return true;
            };

            using var hrHostFight = new LoopbackSessionHarness(hc, hp, hi, "coop-hr-hf", true, false, encrypted: false);
            using var hrGuestFight = new LoopbackSessionHarness(gc, gp, gi, "coop-hr-gf", true, false, encrypted: false);

            var hrHostObj = DlcFightManager.LaunchFromRoom(new DlcRoomFightLaunchSpec
            {
                RoomId = "coop-hr-room",
                FightId = "coop-hr-h",
                WorldId = 902,
                LevelId = 9002,
                SubMode = DlcRelinkModule.RoomSubModeCasual,
                HostPeerId = hostPeer,
                Participants =
                [
                    new DlcRoomFightParticipant
                    {
                        PlayerId = hostUid, WireUid = hostWire, ControllerId = 1, PeerId = hostPeer, IsLocal = true, MainSession = hostMain.Session,
                        PlayerData = new DlcRoomPlayerData { Id = hostUid, Name = hp.PlayerData.Name, Leader = true, WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(hp, hst) }
                    },
                    new DlcRoomFightParticipant
                    {
                        PlayerId = guestUid, WireUid = guestWire, ControllerId = 2, PeerId = guestPeer, IsLocal = false,
                        PlayerData = new DlcRoomPlayerData { Id = guestUid, Name = gp.PlayerData.Name, Leader = false, WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(gp, gst) }
                    }
                ]
            });
            DlcFightManager.OnRemoteFightStartReceived(hostPeer, hostWire, "coop-hr-room", "coop-hr-g",
                capturedStartJson!.Replace("\"coop-hr-h\"", "\"coop-hr-g\""));
            var hrGuestObj = DlcFightManager.GetFightById("coop-hr-g")!;
            var hrhn = ReadHarnessPush<NewJoinWorldNotify>(hostMain, nameof(NewJoinWorldNotify));
            var hrgn = ReadHarnessPush<NewJoinWorldNotify>(guestMain, nameof(NewJoinWorldNotify));
            SendHarnessRequest(hrHostFight, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = hrhn.WorldNo, PlayerId = (int)hostUid, Token = hrhn.Token });
            SendHarnessRequest(hrGuestFight, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = hrgn.WorldNo, PlayerId = (int)guestUid, Token = hrgn.Token });
            for (int spin = 0; spin < 50 && guestP2POut.IsEmpty; spin++) Thread.Sleep(10);
            while (guestP2POut.TryDequeue(out var gf)) hrHostObj.HandleRemoteP2PFrame(guestPeer, gf.FromCtrl, gf.ToCtrl, gf.PacketName, gf.RawBytes);
            for (int spin = 0; spin < 50 && hostP2POut.IsEmpty; spin++) Thread.Sleep(10);
            while (hostP2POut.TryDequeue(out var hf)) hrGuestObj.HandleRemoteP2PFrame(hostPeer, hf.FromCtrl, hf.ToCtrl, hf.PacketName, hf.RawBytes);
            _ = ReadHarnessResponseBytes(hrHostFight, nameof(JoinWorldResponse));
            _ = ReadHarnessResponseBytes(hrGuestFight, nameof(JoinWorldResponse));

            // Host taps Retreat -> LeaveWorldRequest!
            simClock += 17.0;
            SendHarnessRequest(hrHostFight, nameof(LeaveWorldRequest), 2, new LeaveWorldRequest());
            AssertEqual(0, ReadHarnessResponse<LeaveWorldResponse>(hrHostFight, nameof(LeaveWorldResponse)).Code,
                "Co-op Host LeaveWorldRequest returns Code=0");
            var hostRetreatSettle = ReadHarnessPush<DlcBossSettleResponse>(hostMain, nameof(DlcBossSettleResponse));
            AssertEqual(DlcFightSettlement.SettleStateForceExit, hostRetreatSettle.SettleData.ResultData.SettleState,
                "Co-op Host retreat pushes ForceExit (1) DlcBossSettleResponse to Host");
            AssertEqual(17, hostRetreatSettle.SettleData.ResultData.FinishTime, "Co-op Host retreat FinishTime is 17s");
            _ = ReadHarnessXRpcPush(hrHostFight, "XRpcCommon", "RpcFinishFight");
            _ = ReadHarnessPush<FightFinishNotify>(hrHostFight, nameof(FightFinishNotify));
            AssertEqual(true, hrHostObj.IsDisposed, "Co-op Host fight disposed");

            // Verify Host sent ControlRelinkSettle before ControlHostAbort, and Guest exits cleanly without freezing!
            var hostFrameOrder = new List<string>();
            while (hostP2POut.TryDequeue(out var hf))
            {
                hostFrameOrder.Add(hf.PacketName);
                hrGuestObj.HandleRemoteP2PFrame(hostPeer, hf.FromCtrl, hf.ToCtrl, hf.PacketName, hf.RawBytes);
            }
            int settleIdx = hostFrameOrder.IndexOf(DlcFightSession.ControlRelinkSettle);
            int abortIdx = hostFrameOrder.IndexOf(DlcFightSession.ControlHostAbort);
            AssertTrue(settleIdx >= 0 && abortIdx > settleIdx, "Host sends ControlRelinkSettle before ControlHostAbort");

            var guestOnHostRetreatSettle = ReadHarnessPush<DlcBossSettleResponse>(guestMain, nameof(DlcBossSettleResponse));
            AssertEqual(DlcFightSettlement.SettleStateForceExit, guestOnHostRetreatSettle.SettleData.ResultData.SettleState,
                "Co-op Guest receives ForceExit (1) DlcBossSettleResponse on Host retreat");
            AssertEqual(17, guestOnHostRetreatSettle.SettleData.ResultData.FinishTime, "Guest ForceExit FinishTime matches Host (17s)");
            _ = ReadHarnessXRpcPush(hrGuestFight, "XRpcCommon", "RpcFinishFight");
            _ = ReadHarnessPush<FightFinishNotify>(hrGuestFight, nameof(FightFinishNotify));
            AssertEqual(true, hrGuestObj.IsDisposed, "Co-op Guest fight disposed on Host retreat");

            // ---- 6. P2P Host Unexpected Crash (no ControlRelinkSettle; Guest falls back to local ForceExit DlcBossSettleResponse) ----
            DlcFightManager.ResetForTests();
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
            DlcFightManager.EnsureInitialized();
            simClock = 6000.0;
            DlcFightManager.ClockSeconds = () => simClock;
            DlcFightManager.EnableBackgroundWrestleTick = false;
            DlcFightManager.ReadyBarrierTimeoutMsOverride = 0;
            DlcFightManager.PostSettleFinishDelayMsOverride = 0;
            DlcFightManager.LocalMainSessionResolverOverride = id => id == guestUid || id == guestWire ? guestMain.Session : null;
            P2PBridge.JoinRelinkFightOverride = (_, _, _) => true;
            P2PBridge.LeaveRelinkFightOverride = _ => true;
            P2PBridge.SendRelinkFightFrameOverride = (_, _, _, _, _) => true;

            using var hcGuestFight = new LoopbackSessionHarness(gc, gp, gi, "coop-hc-gf", true, false, encrypted: false);
            string crashStartJson = Newtonsoft.Json.JsonConvert.SerializeObject(new
            {
                FightId = "coop-hc-g",
                RoomId = "coop-hc-room",
                WorldId = 902,
                LevelId = 9002,
                SubMode = 0,
                ChallengeRankId = 0,
                ServerSeed = 77,
                TargetControllerId = (byte)2,
                GuestToken = "tok-hc",
                Participants = new object[]
                {
                    new { ControllerId = (byte)1, LocalPlayerId = hostUid, WireUid = hostWire, PeerId = hostPeer, Name = "H", IsLeader = true, Seed = 1 },
                    new { ControllerId = (byte)2, LocalPlayerId = guestUid, WireUid = guestWire, PeerId = guestPeer, Name = "G", IsLeader = false, Seed = 2 }
                }
            });
            DlcFightManager.OnRemoteFightStartReceived(hostPeer, hostWire, "coop-hc-room", "coop-hc-g", crashStartJson);
            var hcgn = ReadHarnessPush<NewJoinWorldNotify>(guestMain, nameof(NewJoinWorldNotify));
            SendHarnessRequest(hcGuestFight, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = hcgn.WorldNo, PlayerId = (int)guestUid, Token = hcgn.Token });
            var hcGuestObj = DlcFightManager.GetFightById("coop-hc-g")!;
            hcGuestObj.ReleaseReadyBarrier();
            _ = ReadHarnessResponseBytes(hcGuestFight, nameof(JoinWorldResponse));

            simClock += 12.0;
            hcGuestObj.HandleRemotePeerDisconnected(hostPeer, 1, "timeout");
            var crashSettle = ReadHarnessPush<DlcBossSettleResponse>(guestMain, nameof(DlcBossSettleResponse));
            AssertEqual(DlcFightSettlement.SettleStateForceExit, crashSettle.SettleData.ResultData.SettleState,
                "Guest gets ForceExit (1) DlcBossSettleResponse when Host crashes without sending ControlRelinkSettle");
            _ = ReadHarnessXRpcPush(hcGuestFight, "XRpcCommon", "RpcFinishFight");
            _ = ReadHarnessPush<FightFinishNotify>(hcGuestFight, nameof(FightFinishNotify));
            AssertEqual(true, hcGuestObj.IsDisposed, "Guest fight disposed on Host crash");

            // ---- 7. Same-Server Local Co-op Guest Retreat (ControllerId 2 local on Host) ----
            DlcFightManager.ResetForTests();
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
            DlcFightManager.EnsureInitialized();
            simClock = 7000.0;
            DlcFightManager.ClockSeconds = () => simClock;
            DlcFightManager.EnableBackgroundWrestleTick = false;
            DlcFightManager.ReadyBarrierTimeoutMsOverride = 0;
            DlcFightManager.PostSettleFinishDelayMsOverride = 0;

            using var locHostFight = new LoopbackSessionHarness(hc, hp, hi, "coop-loc-hf", true, false, encrypted: false);
            using var locGuestFight = new LoopbackSessionHarness(gc, gp, gi, "coop-loc-gf", true, false, encrypted: false);

            var locFightObj = DlcFightManager.LaunchFromRoom(new DlcRoomFightLaunchSpec
            {
                RoomId = "coop-loc-room",
                FightId = "coop-loc-fight",
                WorldId = 902,
                LevelId = 9002,
                SubMode = DlcRelinkModule.RoomSubModeCasual,
                HostPeerId = hostPeer,
                Participants =
                [
                    new DlcRoomFightParticipant
                    {
                        PlayerId = hostUid, WireUid = hostWire, ControllerId = 1, PeerId = hostPeer, IsLocal = true, MainSession = hostMain.Session,
                        PlayerData = new DlcRoomPlayerData { Id = hostUid, Name = hp.PlayerData.Name, Leader = true, WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(hp, hst) }
                    },
                    new DlcRoomFightParticipant
                    {
                        PlayerId = guestUid, WireUid = guestWire, ControllerId = 2, PeerId = guestPeer, IsLocal = true, MainSession = guestMain.Session,
                        PlayerData = new DlcRoomPlayerData { Id = guestUid, Name = gp.PlayerData.Name, Leader = false, WorldNpcData = DlcRelinkModule.BuildRoomWorldNpcDto(gp, gst) }
                    }
                ]
            });
            var lhn = ReadHarnessPush<NewJoinWorldNotify>(hostMain, nameof(NewJoinWorldNotify));
            var lgn = ReadHarnessPush<NewJoinWorldNotify>(guestMain, nameof(NewJoinWorldNotify));
            SendHarnessRequest(locHostFight, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = lhn.WorldNo, PlayerId = (int)hostUid, Token = lhn.Token });
            SendHarnessRequest(locGuestFight, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = lgn.WorldNo, PlayerId = (int)guestUid, Token = lgn.Token });
            _ = ReadHarnessResponseBytes(locHostFight, nameof(JoinWorldResponse));
            _ = ReadHarnessResponseBytes(locGuestFight, nameof(JoinWorldResponse));

            simClock += 23.0;
            SendHarnessRequest(locGuestFight, nameof(LeaveWorldRequest), 2, new LeaveWorldRequest());
            AssertEqual(0, ReadHarnessResponse<LeaveWorldResponse>(locGuestFight, nameof(LeaveWorldResponse)).Code,
                "Same-server local Guest LeaveWorldRequest returns Code=0");
            var locGuestSettle = ReadHarnessPush<DlcBossSettleResponse>(guestMain, nameof(DlcBossSettleResponse));
            AssertEqual(DlcFightSettlement.SettleStateForceExit, locGuestSettle.SettleData.ResultData.SettleState,
                "Same-server local Guest receives ForceExit (1) DlcBossSettleResponse");
            AssertEqual(23, locGuestSettle.SettleData.ResultData.PlayerData[guestUid].SettleTime,
                "Same-server local Guest SettleTime is 23s");
            _ = ReadHarnessXRpcPush(locGuestFight, "XRpcCommon", "RpcFinishFight");
            _ = ReadHarnessPush<FightFinishNotify>(locGuestFight, nameof(FightFinishNotify));
            var locHostLeaveNotice = ReadHarnessXRpcPush(locHostFight, "XRpcCommon", "RpcControllerLeaveLevel");
            AssertEqual(2, ReadArgInt(locHostLeaveNotice.Args, 1), "Same-server Host receives RpcControllerLeaveLevel ctrl=2");
            AssertEqual(false, locFightObj.IsDisposed, "Same-server Host fight stays alive after local Guest retreats");

            // Host clears boss AFTER same-server local Guest already retreated -> Host wins, departed Guest MUST NOT be double-settled!
            int guestPassCountBeforeHostWin = gst.Levels.TryGetValue(9002, out var gPreWin) ? gPreWin.PassCount : 0;
            simClock += 15.0;
            locHostFight.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction(
                "RpcLevelSetMemory", BigWorldXRpc.Args(1, 133027, 1), 9002, 1, 0, 1));
            var locHostWinSettle = ReadHarnessPush<DlcBossSettleResponse>(hostMain, nameof(DlcBossSettleResponse));
            AssertEqual(true, locHostWinSettle.SettleData.ResultData.IsPlayerWin, "Same-server Host wins after Guest retreat");
            AssertEqual(DlcFightSettlement.SettleStateNone, locHostWinSettle.SettleData.ResultData.SettleState, "Host win SettleState is None (0)");
            _ = ReadHarnessXRpcPush(locHostFight, "XRpcCommon", "RpcFinishFight");
            _ = ReadHarnessPush<FightFinishNotify>(locHostFight, nameof(FightFinishNotify));
            AssertEqual(false, guestMain.TryReadAvailablePacket("no second settle for departed local guest", out _),
                "Departed same-server local Guest MUST NOT receive a second DlcBossSettleResponse when Host finishes");
            AssertEqual(guestPassCountBeforeHostWin, gst.Levels.TryGetValue(9002, out var gPostWin) ? gPostWin.PassCount : 0,
                "Departed same-server local Guest PassCount untouched when Host clears");

            // ---- 8. Pre-join CancelJoinWorldRequest MUST NOT push spurious DlcBossSettleResponse ----
            DlcFightManager.ResetForTests();
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
            DlcFightManager.EnsureInitialized();
            DlcFightManager.EnableBackgroundWrestleTick = false;
            DlcFightManager.PostSettleFinishDelayMsOverride = 0;

            SendHarnessRequest(hostMain, nameof(DlcRelinkCreateRoomAndSetMatchSubModeRequest), 607,
                new DlcRelinkCreateRoomAndSetMatchSubModeRequest { SubMode = DlcRelinkModule.RoomSubModeCasual, PreferredLevelIds = [9002] });
            _ = ReadHarnessResponse<DlcRelinkCreateRoomAndSetMatchSubModeResponse>(hostMain, nameof(DlcRelinkCreateRoomAndSetMatchSubModeResponse));
            var cancelRoom = DlcRoomModule.GetRoomForPlayer(hostUid)!;
            SendHarnessRequest(hostMain, nameof(DlcMatchRoomRequest), 608, new DlcMatchRoomRequest { WorldInfoId = 902, LevelId = 9002 });
            _ = ReadHarnessResponse<DlcMatchRoomResponse>(hostMain, nameof(DlcMatchRoomResponse));
            AssertEqual(true, DlcRoomModule.TriggerPrepLaunchNow(cancelRoom.RoomId), "Pre-join cancel: launch succeeds");
            var cancelJoin = ReadHarnessPush<NewJoinWorldNotify>(hostMain, nameof(NewJoinWorldNotify));

            using var cancelFight = new LoopbackSessionHarness(hc, hp, hi, "retreat-cancel-f", true, false, encrypted: false);
            SendHarnessRequest(cancelFight, nameof(CancelJoinWorldRequest), 1,
                new CancelJoinWorldRequest { WorldNo = cancelJoin.WorldNo, PlayerId = (int)hostUid, Token = cancelJoin.Token });
            AssertEqual(0, ReadHarnessResponse<CancelJoinWorldResponse>(cancelFight, nameof(CancelJoinWorldResponse)).Code,
                "Pre-join CancelJoinWorldRequest returns Code=0");
            var cancelMainPushes = DrainHarnessPushNames(hostMain, nameof(DlcRebuildRoomAfterFight));
            AssertEqual(false, cancelMainPushes.Contains(nameof(DlcBossSettleResponse)),
                "Pre-join CancelJoinWorldRequest MUST NOT push a spurious DlcBossSettleResponse");

            // ---- 9. Out-of-order RpcFinishFight before ControlRelinkSettle on Guest triggers fallback ForceExit settle ----
            DlcFightManager.ResetForTests();
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
            DlcFightManager.EnsureInitialized();
            simClock = 8000.0;
            DlcFightManager.ClockSeconds = () => simClock;
            DlcFightManager.EnableBackgroundWrestleTick = false;
            DlcFightManager.ReadyBarrierTimeoutMsOverride = 0;
            DlcFightManager.PostSettleFinishDelayMsOverride = 0;
            DlcFightManager.LocalMainSessionResolverOverride = id => id == guestUid || id == guestWire ? guestMain.Session : null;
            P2PBridge.JoinRelinkFightOverride = (_, _, _) => true;
            P2PBridge.LeaveRelinkFightOverride = _ => true;
            P2PBridge.SendRelinkFightFrameOverride = (_, _, _, _, _) => true;

            using var oooGuestFight = new LoopbackSessionHarness(gc, gp, gi, "coop-ooo-gf", true, false, encrypted: false);
            string oooStartJson = Newtonsoft.Json.JsonConvert.SerializeObject(new
            {
                FightId = "coop-ooo-g",
                RoomId = "coop-ooo-room",
                WorldId = 902,
                LevelId = 9002,
                SubMode = 0,
                ChallengeRankId = 0,
                ServerSeed = 88,
                TargetControllerId = (byte)2,
                GuestToken = "tok-ooo",
                Participants = new object[]
                {
                    new { ControllerId = (byte)1, LocalPlayerId = hostUid, WireUid = hostWire, PeerId = hostPeer, Name = "H", IsLeader = true, Seed = 1 },
                    new { ControllerId = (byte)2, LocalPlayerId = guestUid, WireUid = guestWire, PeerId = guestPeer, Name = "G", IsLeader = false, Seed = 2 }
                }
            });
            DlcFightManager.OnRemoteFightStartReceived(hostPeer, hostWire, "coop-ooo-room", "coop-ooo-g", oooStartJson);
            var ooogn = ReadHarnessPush<NewJoinWorldNotify>(guestMain, nameof(NewJoinWorldNotify));
            SendHarnessRequest(oooGuestFight, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = ooogn.WorldNo, PlayerId = (int)guestUid, Token = ooogn.Token });
            var oooGuestObj = DlcFightManager.GetFightById("coop-ooo-g")!;
            oooGuestObj.ReleaseReadyBarrier();
            _ = ReadHarnessResponseBytes(oooGuestFight, nameof(JoinWorldResponse));

            simClock += 14.0;
            // Frame targeted to sibling ctrl 3 must NOT affect Guest ctrl 2.
            byte[] siblingFinish = MessagePackSerializer.Serialize(new FightFinishNotify { PlayerId = 999, Code = 0 });
            oooGuestObj.HandleRemoteP2PFrame(hostPeer, 1, 3, nameof(FightFinishNotify), siblingFinish);
            AssertEqual(false, oooGuestObj.IsDisposed, "FightFinishNotify targeted to sibling ctrl 3 does not dispose Guest ctrl 2");

            // Direct RpcFinishFight without prior ControlRelinkSettle -> Guest synthesizes ForceExit DlcBossSettleResponse before delivering RpcFinishFight!
            byte[] directFinishRpc = DlcFightXRpcCodec.BuildCommon("RpcFinishFight", BigWorldXRpc.Args(), 9002, targetControllerId: 0);
            oooGuestObj.HandleRemoteP2PFrame(hostPeer, 1, 0, "XRpcCommon", directFinishRpc);
            var oooSettle = ReadHarnessPush<DlcBossSettleResponse>(guestMain, nameof(DlcBossSettleResponse));
            AssertEqual(DlcFightSettlement.SettleStateForceExit, oooSettle.SettleData.ResultData.SettleState,
                "Out-of-order RpcFinishFight triggers ForceExit (1) fallback DlcBossSettleResponse");
            AssertEqual(14, oooSettle.SettleData.ResultData.FinishTime, "Fallback ForceExit FinishTime is 14s");
            _ = ReadHarnessXRpcPush(oooGuestFight, "XRpcCommon", "RpcFinishFight");
            oooGuestObj.HandleRemoteP2PFrame(hostPeer, 1, 2, nameof(FightFinishNotify), siblingFinish);
            AssertEqual(true, oooGuestObj.IsDisposed, "Guest disposes cleanly on targeted FightFinishNotify");
        }
        finally
        {
            AscNet.Common.Common.config.P2P.Enabled = savedP2PEnabled;
            CleanupRelinkFightTestPlayer(hostUid);
            CleanupRelinkFightTestPlayer(guestUid);
        }
    }

    private static List<string> DrainHarnessPushNames(LoopbackSessionHarness harness, string stopAtPushName)
    {
        var names = new List<string>();
        for (int i = 0; i < 64; i++)
        {
            Packet pkt = harness.ReadPacket($"DrainHarnessPushNames({stopAtPushName})");
            if (pkt.Type != Packet.ContentType.Push)
                continue;
            Packet.Push push = MessagePackSerializer.Deserialize<Packet.Push>(pkt.Content, Packet.InboundOptions);
            names.Add(push.Name ?? string.Empty);
            if (push.Name == stopAtPushName)
                return names;
        }
        throw new InvalidDataException($"Did not receive expected push {stopAtPushName}");
    }

    // ---- Test Helpers ----

    private static void AssertRepFightResultData(
        object?[] repFight,
        int[] expectedPlayerIds,
        string expectedRoomId,
        string expectedFightUid,
        string label)
    {
        AssertEqual(12, repFight.Length, $"{label}: RepFight has 12 keys");
        var resultData = repFight[5] as Dictionary<object, object?>;
        AssertTrue(resultData is not null, $"{label}: RepFight[5] ResultData is a non-null map");
        AssertEqual(24, resultData!.Count, $"{label}: ResultData emits all 24 7.0 XDlcFightResultData keys");

        AssertEqual(false, (bool)resultData["IsPlayerWin"]!, $"{label}: ResultData.IsPlayerWin");
        AssertEqual(0, BigWorldXRpc.ToInt(resultData["FinishTime"]), $"{label}: ResultData.FinishTime");
        AssertEqual(0, BigWorldXRpc.ToInt(resultData["ChapterId"]), $"{label}: ResultData.ChapterId");
        AssertTrue(resultData["WorldData"] is Dictionary<object, object?>, $"{label}: ResultData.WorldData is non-null map");
        AssertEqual(0L, Convert.ToInt64(resultData["StartFightTime"]), $"{label}: ResultData.StartFightTime");
        AssertEqual(0L, Convert.ToInt64(resultData["SettleTime"]), $"{label}: ResultData.SettleTime");
        AssertEqual(0, BigWorldXRpc.ToInt(resultData["LeftTime"]), $"{label}: ResultData.LeftTime");
        AssertEqual(0, BigWorldXRpc.ToInt(resultData["SettleState"]), $"{label}: ResultData.SettleState");
        AssertEqual(string.Empty, (string)resultData["DlcMatchServerNodeId"]!, $"{label}: ResultData.DlcMatchServerNodeId");
        AssertEqual(expectedFightUid, (string)resultData["FightUid"]!, $"{label}: ResultData.FightUid");
        AssertTrue(resultData["RoomData"] is byte[] { Length: 0 }, $"{label}: ResultData.RoomData is empty byte[]");
        AssertEqual(expectedRoomId, (string)resultData["RoomId"]!, $"{label}: ResultData.RoomId");
        AssertEqual(false, (bool)resultData["OpenCheatDetector"]!, $"{label}: ResultData.OpenCheatDetector");

        // All 7 non-PlayerData collections initialized by XDlcFightResultData..ctor() MUST be present and non-null
        // so XDlcFightResultDataFormatter.Deserialize does not clobber them to null (fixes RecordCustomData & Settle NREs).
        foreach (string mapKey in new[] { "ReJoinWorldExpireTime", "NpcSettleInfos", "CustomData", "PlayerSourceRoomIds", "RecordDataDict" })
        {
            AssertTrue(resultData.TryGetValue(mapKey, out object? val) && val is Dictionary<object, object?> { Count: 0 },
                $"{label}: ResultData.{mapKey} is non-null empty map");
        }
        foreach (string listKey in new[] { "AliveInFightPlayerIds", "RemainBeforeSettlePlayerIds" })
        {
            AssertTrue(resultData.TryGetValue(listKey, out object? val) && val is object?[] { Length: 0 },
                $"{label}: ResultData.{listKey} is non-null empty array");
        }
        foreach (string nullableKey in new[] { "AutoChessCheckData", "Theatre6CheckData", "ArenaChallengeCheckData" })
        {
            AssertTrue(resultData.ContainsKey(nullableKey) && resultData[nullableKey] is null,
                $"{label}: ResultData.{nullableKey} key present as nil");
        }

        var rawPlayerData = resultData["PlayerData"] as Dictionary<object, object?>;
        AssertTrue(rawPlayerData is not null, $"{label}: ResultData.PlayerData is non-null map");
        AssertEqual(expectedPlayerIds.Length, rawPlayerData!.Count, $"{label}: ResultData.PlayerData entry count");

        var byPid = rawPlayerData.ToDictionary(kv => BigWorldXRpc.ToInt(kv.Key), kv => kv.Value as Dictionary<object, object?>);
        foreach (int expectedPid in expectedPlayerIds)
        {
            AssertTrue(byPid.TryGetValue(expectedPid, out var pDict) && pDict is not null,
                $"{label}: ResultData.PlayerData contains player {expectedPid}");
            AssertEqual(15, pDict!.Count, $"{label}: PlayerData[{expectedPid}] emits all 15 7.0 XDlcFightResultPlayerData keys");
            AssertEqual(expectedPid, BigWorldXRpc.ToInt(pDict["PlayerId"]), $"{label}: PlayerData[{expectedPid}].PlayerId");
            AssertEqual(0, BigWorldXRpc.ToInt(pDict["Level"]), $"{label}: PlayerData[{expectedPid}].Level");
            AssertEqual(false, (bool)pDict["IsWin"]!, $"{label}: PlayerData[{expectedPid}].IsWin");
            AssertEqual(false, (bool)pDict["IsSettled"]!, $"{label}: PlayerData[{expectedPid}].IsSettled");
            AssertEqual(0, BigWorldXRpc.ToInt(pDict["SettleTime"]), $"{label}: PlayerData[{expectedPid}].SettleTime");
            AssertEqual(0, BigWorldXRpc.ToInt(pDict["DeathCount"]), $"{label}: PlayerData[{expectedPid}].DeathCount");
            AssertEqual(0L, Convert.ToInt64(pDict["HitHurt"]), $"{label}: PlayerData[{expectedPid}].HitHurt");
            AssertEqual(0, BigWorldXRpc.ToInt(pDict["ResurrectionCount"]), $"{label}: PlayerData[{expectedPid}].ResurrectionCount");
            AssertEqual(0, BigWorldXRpc.ToInt(pDict["ResurrectionPlayerCount"]), $"{label}: PlayerData[{expectedPid}].ResurrectionPlayerCount");
            AssertEqual(0, BigWorldXRpc.ToInt(pDict["State"]), $"{label}: PlayerData[{expectedPid}].State");
            AssertEqual(0, BigWorldXRpc.ToInt(pDict["HealthPercentage"]), $"{label}: PlayerData[{expectedPid}].HealthPercentage");
            AssertTrue(pDict.TryGetValue("BossSettlementData", out object? bossMap) && bossMap is Dictionary<object, object?> { Count: 0 },
                $"{label}: PlayerData[{expectedPid}].BossSettlementData is non-null empty map");
            AssertTrue(pDict.TryGetValue("UnlockBadge", out object? badges) && badges is object?[] { Length: 0 },
                $"{label}: PlayerData[{expectedPid}].UnlockBadge is non-null empty array");
            AssertTrue(pDict.ContainsKey("MultiplayerResultPlayerData") && pDict["MultiplayerResultPlayerData"] is null,
                $"{label}: PlayerData[{expectedPid}].MultiplayerResultPlayerData key present as nil");
            AssertTrue(pDict.ContainsKey("RelinkResultData") && pDict["RelinkResultData"] is null,
                $"{label}: PlayerData[{expectedPid}].RelinkResultData key present as nil");
        }
    }

    private static void AssertRepLevelSeededOnlineManagers(
        object?[] repLevel,
        int expectedLevelId,
        int expectedControllerCount,
        int expectedEnterType,
        string label)
    {
        AssertEqual(12, repLevel.Length, $"{label}: RepLevel has 12 keys");
        AssertEqual(expectedLevelId, BigWorldXRpc.ToInt(repLevel[0]), $"{label}: RepLevel.LevelId");

        object?[] controllers = (object?[])repLevel[1]!;
        AssertEqual(expectedControllerCount, controllers.Length, $"{label}: RepLevel controller count");
        foreach (object? ctrlObj in controllers)
        {
            object?[] ctrl = (object?[])ctrlObj!;
            int ctrlId = BigWorldXRpc.ToInt(ctrl[2]);
            int incId = BigWorldXRpc.ToInt(ctrl[4]);
            int expectedIncId = ctrlId == DlcFightSnapshotBuilder.MasterControllerId
                ? DlcFightSnapshotBuilder.InitialMasterControllerIncId
                : 0;
            AssertEqual(expectedIncId, incId, $"{label}: RepController(Id={ctrlId}).IncId");
        }

        object?[] actorRepList = (object?[])repLevel[2]!;
        AssertEqual(1, actorRepList.Length, $"{label}: RepLevel.ActorRepList outer wrapper has 1 element");
        object?[] actors = (object?[])actorRepList[0]!;
        AssertEqual(2, actors.Length, $"{label}: RepLevel.ActorRepList seeds XSceneObjectManager + XDecisionClusterManager");

        object?[] sceneMgr = (object?[])actors[0]!;
        AssertEqual(10, sceneMgr.Length, $"{label}: XSceneObjectManager has 10 fields");
        AssertEqual("XSceneObjectManager", (string)sceneMgr[0]!, $"{label}: actor[0] is XSceneObjectManager");
        AssertTrue(((byte[])sceneMgr[1]!).SequenceEqual(new byte[] { 0x91, 0x90 }), $"{label}: XSceneObjectManager Content is [[]] (0x91 0x90)");
        AssertEqual(1, BigWorldXRpc.ToInt(sceneMgr[2]), $"{label}: XSceneObjectManager ControllerId is 1");
        AssertEqual(expectedLevelId, BigWorldXRpc.ToInt(sceneMgr[3]), $"{label}: XSceneObjectManager LevelId matches RepLevel.LevelId");
        AssertEqual(true, (bool)sceneMgr[4]!, $"{label}: XSceneObjectManager IsAI is true");
        AssertEqual(17, BigWorldXRpc.ToInt(sceneMgr[5]), $"{label}: XSceneObjectManager UUID is 17 ((1<<4)|1)");
        AssertEqual(0, BigWorldXRpc.ToInt(sceneMgr[6]), $"{label}: XSceneObjectManager ParentUUID is 0");
        AssertTrue(((byte[])sceneMgr[7]!).SequenceEqual(new byte[] { 0x90 }), $"{label}: XSceneObjectManager Components is non-nil empty list (0x90)");
        AssertEqual(1, BigWorldXRpc.ToInt(sceneMgr[8]), $"{label}: XSceneObjectManager ControllerIncId is 1");
        AssertEqual(0, BigWorldXRpc.ToInt(sceneMgr[9]), $"{label}: XSceneObjectManager PlayerId is 0");

        object?[] decisionMgr = (object?[])actors[1]!;
        AssertEqual(10, decisionMgr.Length, $"{label}: XDecisionClusterManager has 10 fields");
        AssertEqual("XDecisionClusterManager", (string)decisionMgr[0]!, $"{label}: actor[1] is XDecisionClusterManager");
        AssertTrue(((byte[])decisionMgr[1]!).SequenceEqual(new byte[] { 0x93, 0x80, 0x80, 0x00 }), $"{label}: XDecisionClusterManager Content is [{{}},{{}},0] (0x93 0x80 0x80 0x00)");
        AssertEqual(1, BigWorldXRpc.ToInt(decisionMgr[2]), $"{label}: XDecisionClusterManager ControllerId is 1");
        AssertEqual(expectedLevelId, BigWorldXRpc.ToInt(decisionMgr[3]), $"{label}: XDecisionClusterManager LevelId matches RepLevel.LevelId");
        AssertEqual(true, (bool)decisionMgr[4]!, $"{label}: XDecisionClusterManager IsAI is true");
        AssertEqual(33, BigWorldXRpc.ToInt(decisionMgr[5]), $"{label}: XDecisionClusterManager UUID is 33 ((2<<4)|1)");
        AssertEqual(0, BigWorldXRpc.ToInt(decisionMgr[6]), $"{label}: XDecisionClusterManager ParentUUID is 0");
        AssertTrue(((byte[])decisionMgr[7]!).SequenceEqual(new byte[] { 0x90 }), $"{label}: XDecisionClusterManager Components is non-nil empty list (0x90)");
        AssertEqual(2, BigWorldXRpc.ToInt(decisionMgr[8]), $"{label}: XDecisionClusterManager ControllerIncId is 2");
        AssertEqual(0, BigWorldXRpc.ToInt(decisionMgr[9]), $"{label}: XDecisionClusterManager PlayerId is 0");

        object?[] serverCtrl = (object?[])repLevel[3]!;
        AssertEqual(15, BigWorldXRpc.ToInt(serverCtrl[2]), $"{label}: ServerControllerData.Id is 15");
        AssertEqual(0, BigWorldXRpc.ToInt(serverCtrl[3]), $"{label}: ServerControllerData.PlayerId is 0");
        AssertEqual(1, BigWorldXRpc.ToInt(repLevel[4]), $"{label}: MasterControllerId is 1");
        AssertEqual(expectedEnterType, BigWorldXRpc.ToInt(repLevel[6]), $"{label}: LevelEnterType");
    }

    private static void AssertTrue(bool condition, string message) =>
        AssertEqual(true, condition, message);

    private static (Player Player, Inventory Inventory, Character Character) CreateAndInsertRelinkFightPlayer(long uid, string name)
    {
        Player player = CreateDrawCompatibilityPlayer(uid);
        player.Id = MongoDB.Bson.ObjectId.GenerateNewId();
        player.PlayerData.Name = name;
        player.PlayerData.Level = 80;
        Player.collection.InsertOne(player);

        Inventory inv = CreateDrawCompatibilityInventory(uid, []);
        inv.Id = MongoDB.Bson.ObjectId.GenerateNewId();
        Inventory.collection.InsertOne(inv);

        Character ch = CreateDrawCompatibilityCharacter(uid);
        return (player, inv, ch);
    }

    private static Player LoadRelinkFightTestPlayer(long uid) =>
        Player.collection.Find(Builders<Player>.Filter.Eq(p => p.PlayerData.Id, uid)).First();

    private static void CleanupRelinkFightTestPlayer(long uid)
    {
        Player.collection.DeleteMany(Builders<Player>.Filter.Eq(p => p.PlayerData.Id, uid));
        Inventory.collection.DeleteMany(Builders<Inventory>.Filter.Eq(i => i.Uid, uid));
    }

    private static void SendHarnessRequest(LoopbackSessionHarness harness, string name, int id, object payload) =>
        harness.SendClientRequest(name, id, payload);

    private static byte[] ReadHarnessResponseBytes(LoopbackSessionHarness harness, string expectedName, int maxPackets = 64)
    {
        for (int i = 0; i < maxPackets; i++)
        {
            Packet pkt = harness.ReadPacket($"resp:{expectedName}");
            if (pkt.Type != Packet.ContentType.Response)
                continue;
            Packet.Response resp = MessagePackSerializer.Deserialize<Packet.Response>(pkt.Content, Packet.InboundOptions);
            if (resp.Name == expectedName)
                return resp.Content;
        }
        throw new InvalidDataException($"Did not receive expected response '{expectedName}'.");
    }

    private static T ReadHarnessResponse<T>(LoopbackSessionHarness harness, string expectedName) =>
        MessagePackSerializer.Deserialize<T>(ReadHarnessResponseBytes(harness, expectedName), Packet.InboundOptions);

    private static T ReadHarnessPush<T>(LoopbackSessionHarness harness, string expectedName, int maxPackets = 64) =>
        MessagePackSerializer.Deserialize<T>(ReadHarnessRawPush(harness, expectedName, maxPackets), Packet.InboundOptions);

    private static byte[] ReadHarnessRawPush(LoopbackSessionHarness harness, string expectedName, int maxPackets = 64)
    {
        for (int i = 0; i < maxPackets; i++)
        {
            Packet pkt = harness.ReadPacket($"push:{expectedName}");
            if (pkt.Type != Packet.ContentType.Push)
                continue;
            Packet.Push push = MessagePackSerializer.Deserialize<Packet.Push>(pkt.Content, Packet.InboundOptions);
            if (push.Name == expectedName)
                return push.Content;
        }
        throw new InvalidDataException($"Did not receive expected push '{expectedName}'.");
    }

    private static DlcFightXRpcEnvelope ReadHarnessXRpcPush(LoopbackSessionHarness harness, string expectedPacket, string expectedRpcName, int maxPackets = 64)
    {
        for (int i = 0; i < maxPackets; i++)
        {
            Packet pkt = harness.ReadPacket($"xrpc:{expectedRpcName}");
            if (pkt.Type != Packet.ContentType.Push)
                continue;
            Packet.Push push = MessagePackSerializer.Deserialize<Packet.Push>(pkt.Content, Packet.InboundOptions);
            if (push.Name != expectedPacket)
                continue;
            if (DlcFightXRpcCodec.TryInspectActionEnvelope(push.Name, push.Content, out var env) && env.RpcName == expectedRpcName)
                return env;
        }
        throw new InvalidDataException($"Did not receive expected {expectedPacket}('{expectedRpcName}').");
    }

    private static byte[] BuildTestActorReplicate(string actorType, byte ctrlId, int levelId, int uuid, byte[]? content, int playerId = 0) =>
        BigWorldModule.Pack((ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(10);
            w.Write(actorType);
            if (content is null) w.WriteNil(); else w.Write(content);
            w.Write(ctrlId);
            BigWorldXRpc.WriteInt(ref w, levelId);
            w.Write(false);
            BigWorldXRpc.WriteInt(ref w, uuid);
            w.Write(0);
            w.Write(new byte[] { 0x90 });
            w.Write(1);
            BigWorldXRpc.WriteInt(ref w, playerId);
        });

    private static byte[] BuildMinimalRepNpc(int templateId, int camp, bool isPlayer) =>
        BigWorldModule.Pack((ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(6);
            w.WriteNil();
            BigWorldXRpc.WriteInt(ref w, templateId);
            w.Write(0);
            w.Write(0);
            BigWorldXRpc.WriteInt(ref w, camp);
            w.Write(isPlayer);
        });

    private static int ReadArgInt(byte[] args, int index)
    {
        object?[] arr = MessagePackSerializer.Deserialize<object?[]>(args, Packet.InboundOptions);
        return BigWorldXRpc.ToInt(arr[index]);
    }

    private static bool ReadArgBool(byte[] args, int index)
    {
        object?[] arr = MessagePackSerializer.Deserialize<object?[]>(args, Packet.InboundOptions);
        return (bool)arr[index]!;
    }

    private static float ReadArgFloat(byte[] args, int index)
    {
        object?[] arr = MessagePackSerializer.Deserialize<object?[]>(args, Packet.InboundOptions);
        return Convert.ToSingle(arr[index]);
    }

    private static byte[] BuildTestActorReplicateList(params byte[][] actorReplicates) =>
        BigWorldModule.Pack((ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(1);
            w.WriteArrayHeader(actorReplicates.Length);
            foreach (byte[] raw in actorReplicates)
                w.WriteRaw(raw);
        });

    private static (string PacketName, byte[] Content) ReadNextRawPushPacket(LoopbackSessionHarness harness)
    {
        for (int i = 0; i < 64; i++)
        {
            Packet pkt = harness.ReadPacket("push:next");
            if (pkt.Type != Packet.ContentType.Push)
                continue;
            Packet.Push push = MessagePackSerializer.Deserialize<Packet.Push>(pkt.Content, Packet.InboundOptions);
            return (push.Name ?? string.Empty, push.Content ?? []);
        }
        throw new InvalidDataException("Did not receive expected push packet.");
    }

    private static void ValidateRelinkAdditiveAttribs()
    {
        AssertEqual(0, DlcFightRelinkAttribs.ComputeAdditiveAttribs(null).Count, "Null NpcData yields no additive attribs");

        // 1. Lv1 char with no talents/equips: full MaxLife = 500 base + 25 level = 525 (never 25/525).
        var lv1Only = new DlcRoomWorldNpcData
        {
            Level = 1,
            Character = new DlcRoomCharacterBrief { Id = 1021005, StyleType = 1 },
        };
        var lv1Attribs = DlcFightRelinkAttribs.ComputeAdditiveAttribs(lv1Only);
        AssertEqual(2, lv1Attribs.Count, "Lv1 char yields Life and Attack additive attribs");
        AssertEqual(0, lv1Attribs[0].AttribType, "Lv1 first attrib is Life (0)");
        AssertEqual(25, lv1Attribs[0].Value, "Lv1 Life additive delta is +25");
        AssertEqual(0, lv1Attribs[0].Percent, "Lv1 Life additive percent is 0");
        AssertEqual(525, lv1Attribs[0].TotalValue, "Lv1 full MaxLife is 525 (500 base + 25 level)");
        AssertEqual(1, lv1Attribs[1].AttribType, "Lv1 second attrib is Attack (1)");
        AssertEqual(5, lv1Attribs[1].Value, "Lv1 Attack additive delta is +5");
        AssertEqual(105, lv1Attribs[1].TotalValue, "Lv1 full Attack is 105 (100 base + 5 level)");

        // 2. Factor 10002 (% HP, AttributeType=4 ExtraPercentage) alone on Lv1 char:
        //    CalcAttributeValue(500, 25, {ExtraPct=800}) = floor(525 * 1.08 + 0.5) = 567 -> delta = 67.
        var pctHpOnly = new DlcRoomWorldNpcData
        {
            Level = 1,
            Character = new DlcRoomCharacterBrief { Id = 1021005, StyleType = 1 },
            RelinkEquips = new Dictionary<int, DlcRelinkEquipData>
            {
                [1] = new()
                {
                    Uid = 1,
                    MainFactors = [new DlcRelinkEquipAttribute { FactorId = 10002, Level = 1, IsActive = true }],
                },
            },
        };
        var pctOnlyLife = DlcFightRelinkAttribs.ComputeAdditiveAttribs(pctHpOnly).Single(a => a.AttribType == 0);
        AssertEqual(67, pctOnlyLife.Value, "Factor 10002 (+8% ExtraPercentage) on Lv1 Life (525) yields delta +67");
        AssertEqual(0, pctOnlyLife.Percent, "ExtraPercentage folded into flat additive delta (Percent=0)");
        AssertEqual(567, pctOnlyLife.TotalValue, "Factor 10002 (+8%) on Lv1 Life yields TotalValue 567");

        // 3. Combined ExtraPercentage (Factor 10002) + Flat Origin (Factor 10001) + Talent independence + EffectType/Type guards:
        //    Base=500, Level=25 -> baseSum=525.
        //    Equip: floor((500 + 25 + 352) * 1.08 + 0.5) = floor(947.16 + 0.5) = 947 -> EquipDelta = 422.
        //    Talent 1002 Lv1 (active): Life +100 -> TalentDelta = 100 (independent of equip ExtraPercentage per 7.0 Lua).
        //    Total Life = 525 + 100 + 422 = 1047 -> delta = 547 (NOT 500 + 40 + 477 = 1017!).
        //    Talent 1003 (EffectType=2 Magic) & Factor 10019 (Type=1 Skill) must be ignored.
        var combined = new DlcRoomWorldNpcData
        {
            Level = 1,
            Character = new DlcRoomCharacterBrief { Id = 1021005, StyleType = 1 },
            TalentTreeData = new DlcRelinkTalentTreeData
            {
                TreeId = 1,
                Talents = new Dictionary<int, DlcRelinkTalentData>
                {
                    [1001] = new() { TalentId = 1001, Level = 5, State = DlcRelinkModule.TalentStateActive }, // Attack +100
                    [1002] = new() { TalentId = 1002, Level = 1, State = DlcRelinkModule.TalentStateActive }, // Life +100
                    [1003] = new() { TalentId = 1003, Level = 1, State = DlcRelinkModule.TalentStateActive }, // EffectType=2 (Magic) -> ignored
                    [1017] = new() { TalentId = 1017, Level = 5, State = 0 },                                  // Inactive -> ignored
                },
            },
            RelinkEquips = new Dictionary<int, DlcRelinkEquipData>
            {
                [1] = new()
                {
                    Uid = 1,
                    MainFactors =
                    [
                        new() { FactorId = 10001, Level = 1, IsActive = true },
                        new() { FactorId = 10001, Level = 1, IsActive = false },
                        new() { FactorId = 10019, Level = 1, IsActive = true }, // Type=1 (Skill) -> ignored
                    ],
                    AttributeSlots = new Dictionary<int, DlcRelinkEquipAttributeSlot>
                    {
                        [1] = new()
                        {
                            Attributes =
                            [
                                new() { FactorId = 10002, Level = 1, IsActive = true },
                                new() { FactorId = 10002, Level = 1, IsActive = false },
                            ],
                        },
                    },
                },
            },
        };
        var combinedAttribs = DlcFightRelinkAttribs.ComputeAdditiveAttribs(combined);
        AssertEqual(2, combinedAttribs.Count, "Combined build yields only Life and Attack (EffectType=2 and Type=1 ignored)");
        AssertEqual(0, combinedAttribs[0].AttribType, "First attrib is Life (0)");
        AssertEqual(547, combinedAttribs[0].Value, "Life delta matches 7.0 CalcAttributeValue (1047 - 500 = 547)");
        AssertEqual(0, combinedAttribs[0].Percent, "Life percent is 0 so XAttribAdditive.op_Multiply yields exact 1047");
        AssertEqual(1047, combinedAttribs[0].TotalValue, "Life TotalValue is 1047");
        AssertEqual(1, combinedAttribs[1].AttribType, "Second attrib is Attack (1)");
        AssertEqual(105, combinedAttribs[1].Value, "Attack delta includes level (5) + active talent (100)");
        AssertEqual(205, combinedAttribs[1].TotalValue, "Attack TotalValue is 205 (100 base + 105)");

        // 4. Multi-chip factor level accumulation (5x Lv12 Factor 10001 -> Lv60 = 3520, NOT 5*1562=7810),
        //    MaxLevel clamp (6x Lv12 = 72 -> clamped to 60 -> 3520), and SecondFactors inheriting parent Level.
        var multiChip = new DlcRoomWorldNpcData
        {
            Level = 1,
            Character = new DlcRoomCharacterBrief { Id = 1021005, StyleType = 1 },
            RelinkEquips = new Dictionary<int, DlcRelinkEquipData>(),
        };
        for (int slot = 1; slot <= 5; slot++)
        {
            multiChip.RelinkEquips[slot] = new DlcRelinkEquipData
            {
                Uid = slot,
                MainFactors = [new() { FactorId = 10001, Level = 12, IsActive = true }],
            };
        }
        var fiveChipLife = DlcFightRelinkAttribs.ComputeAdditiveAttribs(multiChip).Single(a => a.AttribType == 0);
        AssertEqual(3545, fiveChipLife.Value, "5x Lv12 Factor 10001 accumulates to Lv60 (3520) + Lv1 (25) = 3545");
        AssertEqual(4045, fiveChipLife.TotalValue, "5x Lv12 Factor 10001 TotalValue = 500 + 3545 = 4045");

        // Add a 6th Lv12 Factor 10001 (sum 72 > MaxLevel 60) -> must clamp to Lv60 (3520).
        multiChip.RelinkEquips[6] = new DlcRelinkEquipData
        {
            Uid = 6,
            MainFactors = [new() { FactorId = 10001, Level = 12, IsActive = true }],
        };
        var sixChipLife = DlcFightRelinkAttribs.ComputeAdditiveAttribs(multiChip).Single(a => a.AttribType == 0);
        AssertEqual(3545, sixChipLife.Value, "6x Lv12 Factor 10001 clamps to MaxLevel 60 (3520) + Lv1 (25) = 3545");

        // SecondFactors inherit parent Level (12), ignoring child Level (0); inactive parent or child is skipped.
        var secondFactorNpc = new DlcRoomWorldNpcData
        {
            Level = 1,
            Character = new DlcRoomCharacterBrief { Id = 1021005, StyleType = 1 },
            RelinkEquips = new Dictionary<int, DlcRelinkEquipData>
            {
                [1] = new()
                {
                    Uid = 10,
                    MainFactors =
                    [
                        new()
                        {
                            FactorId = 10019, // Type=1 skill parent at Lv12
                            Level = 12,
                            IsActive = true,
                            SecondFactors =
                            [
                                new() { FactorId = 10001, Level = 0, IsActive = true },  // Inherits parent Lv12 -> +1562 Life
                                new() { FactorId = 10001, Level = 99, IsActive = false }, // Inactive -> skipped
                            ],
                        },
                        new()
                        {
                            FactorId = 10019,
                            Level = 12,
                            IsActive = false, // Inactive parent -> SecondFactors skipped too
                            SecondFactors = [new() { FactorId = 10001, Level = 12, IsActive = true }],
                        },
                    ],
                },
            },
        };
        var sfLife = DlcFightRelinkAttribs.ComputeAdditiveAttribs(secondFactorNpc).Single(a => a.AttribType == 0);
        AssertEqual(1587, sfLife.Value, "SecondFactor inherits parent Lv12 (1562) + Lv1 (25) = 1587");
        AssertEqual(2087, sfLife.TotalValue, "SecondFactor TotalValue = 500 + 1587 = 2087");

        // 5. All 6 previously dropped Relink attributes resolved via DlcWorldAttrib.tsv (156 ENpcAttribs):
        //    PhysicalReductionP(19), DodgeEnergy(44), DodgeEnergyRegen(46),
        //    CauseDamageThreatCoe(96, negative), PartDestructionAmpP(152), ExSkillPointRecoveryP(155).
        var fullAttribNpc = new DlcRoomWorldNpcData
        {
            Level = 1,
            Character = new DlcRoomCharacterBrief { Id = 1021005, StyleType = 1 },
            TalentTreeData = new DlcRelinkTalentTreeData
            {
                TreeId = 1,
                Talents = new Dictionary<int, DlcRelinkTalentData>
                {
                    [3007] = new() { TalentId = 3007, Level = 1, State = DlcRelinkModule.TalentStateActive }, // PhysicalReductionP +400
                    [1036] = new() { TalentId = 1036, Level = 1, State = DlcRelinkModule.TalentStateActive }, // DodgeEnergy +100
                    [1035] = new() { TalentId = 1035, Level = 1, State = DlcRelinkModule.TalentStateActive }, // PartDestructionAmpP +200
                    [1030] = new() { TalentId = 1030, Level = 1, State = DlcRelinkModule.TalentStateActive }, // ExSkillPointRecoveryP +200
                },
            },
            RelinkEquips = new Dictionary<int, DlcRelinkEquipData>
            {
                [1] = new()
                {
                    Uid = 20,
                    MainFactors =
                    [
                        new() { FactorId = 10037, Level = 1, IsActive = true }, // DodgeEnergyRegen +1
                        new() { FactorId = 10018, Level = 1, IsActive = true }, // CauseDamageThreatCoe -200
                        new() { FactorId = 10033, Level = 1, IsActive = true }, // PartDestructionAmpP +250
                        new() { FactorId = 10038, Level = 1, IsActive = true }, // ExSkillPointRecoveryP +100
                    ],
                },
            },
        };
        var byType = DlcFightRelinkAttribs.ComputeAdditiveAttribs(fullAttribNpc).ToDictionary(a => a.AttribType);
        AssertTrue(byType.TryGetValue(19, out var physRed) && physRed.Value == 400, "PhysicalReductionP (19) = +400");
        AssertTrue(byType.TryGetValue(44, out var dodgeEn) && dodgeEn.Value == 100 && dodgeEn.TotalValue == 1100, "DodgeEnergy (44) = +100 (Total 1100)");
        AssertTrue(byType.TryGetValue(46, out var dodgeReg) && dodgeReg.Value == 1 && dodgeReg.TotalValue == 101, "DodgeEnergyRegen (46) = +1 (Total 101)");
        AssertTrue(byType.TryGetValue(96, out var threat) && threat.Value == -200 && threat.TotalValue == 9800, "CauseDamageThreatCoe (96) = -200 (Total 9800)");
        AssertTrue(byType.TryGetValue(152, out var partBreak) && partBreak.Value == 450, "PartDestructionAmpP (152) = +450 (200 talent + 250 factor)");
        AssertTrue(byType.TryGetValue(155, out var exRec) && exRec.Value == 300, "ExSkillPointRecoveryP (155) = +300 (200 talent + 100 factor)");

        // 6. Wire arg encoding helpers.
        byte[] addArgs = DlcFightRelinkAttribs.BuildRpcAddAttribAdditiveArgs(0, 547, 0);
        AssertEqual(0, ReadArgInt(addArgs, 0), "BuildRpcAddAttribAdditiveArgs attribType");
        AssertEqual(547, ReadArgInt(addArgs, 1), "BuildRpcAddAttribAdditiveArgs value");
        AssertEqual(0, ReadArgInt(addArgs, 2), "BuildRpcAddAttribAdditiveArgs percent");

        byte[] energyArgs = DlcFightRelinkAttribs.BuildRpcSetEnergyArgs(0, 1047, 0);
        AssertEqual(0, ReadArgInt(energyArgs, 0), "BuildRpcSetEnergyArgs attribType");
        AssertEqual(1047, ReadArgInt(energyArgs, 1), "BuildRpcSetEnergyArgs value");
        AssertEqual(0, ReadArgInt(energyArgs, 2), "BuildRpcSetEnergyArgs launcherId");
    }

    private static void ValidateRelinkAttribSessionFlows()
    {
        DlcFightManager.ResetForTests();
        DlcRoomModule.ResetAllRoomsForTests();
        P2PBridge.ResetForTests();
        DlcFightManager.EnsureInitialized();
        DlcFightManager.EnableBackgroundWrestleTick = false;
        DlcFightManager.ReadyBarrierTimeoutMsOverride = 5000;
        DlcFightManager.PostSettleFinishDelayMsOverride = 0;

        double simClock = 500.0;
        DlcFightManager.ClockSeconds = () => simClock;

        const long hostUid = 98_451;
        const long guestUid = 98_452;
        const long lateGuestUid = 98_453;
        CleanupRelinkFightTestPlayer(hostUid);
        CleanupRelinkFightTestPlayer(guestUid);
        CleanupRelinkFightTestPlayer(lateGuestUid);

        (Player pHost, Inventory iHost, Character cHost) = CreateAndInsertRelinkFightPlayer(hostUid, "AttrHost");
        (Player pGuest, Inventory iGuest, Character cGuest) = CreateAndInsertRelinkFightPlayer(guestUid, "AttrGuest");
        (Player pLate, Inventory iLate, Character cLate) = CreateAndInsertRelinkFightPlayer(lateGuestUid, "AttrLate");

        // Distinct Host & Guest Relink builds:
        // Host: Lv1 1021005 + Factor 10001 Lv1 (+352) + Factor 10002 Lv1 (+8%) -> Life delta +447, MaxLife 947; Attack delta +5.
        var hostNpcData = new DlcRoomWorldNpcData
        {
            Id = 1051,
            Level = 1,
            Character = new DlcRoomCharacterBrief { Id = 1021005, StyleType = 1 },
            RelinkEquips = new Dictionary<int, DlcRelinkEquipData>
            {
                [1] = new()
                {
                    Uid = 101,
                    MainFactors = [new() { FactorId = 10001, Level = 1, IsActive = true }],
                    AttributeSlots = new Dictionary<int, DlcRelinkEquipAttributeSlot>
                    {
                        [1] = new() { Attributes = [new() { FactorId = 10002, Level = 1, IsActive = true }] },
                    },
                },
            },
        };
        // Guest: Lv1 1051005 + Talent 1002 Lv5 (+500 Life) -> Life delta +525, MaxLife 1025; Attack delta +5.
        var guestNpcData = new DlcRoomWorldNpcData
        {
            Id = 1052,
            Level = 1,
            Character = new DlcRoomCharacterBrief { Id = 1051005, StyleType = 1 },
            TalentTreeData = new DlcRelinkTalentTreeData
            {
                TreeId = 3,
                Talents = new Dictionary<int, DlcRelinkTalentData>
                {
                    [1002] = new() { TalentId = 1002, Level = 5, State = DlcRelinkModule.TalentStateActive },
                },
            },
        };
        var lateNpcData = new DlcRoomWorldNpcData
        {
            Id = 1053,
            Level = 1,
            Character = new DlcRoomCharacterBrief { Id = 1031004, StyleType = 1 },
        };

        using var mHost = new LoopbackSessionHarness(cHost, pHost, iHost, "attr-m1", true, true);
        using var mGuest = new LoopbackSessionHarness(cGuest, pGuest, iGuest, "attr-m2", true, true);
        using var mLate = new LoopbackSessionHarness(cLate, pLate, iLate, "attr-m3", true, true);
        using var fHost = new LoopbackSessionHarness(cHost, pHost, iHost, "attr-f1", true, false, encrypted: false);
        using var fGuest = new LoopbackSessionHarness(cGuest, pGuest, iGuest, "attr-f2", true, false, encrypted: false);
        using var fLate = new LoopbackSessionHarness(cLate, pLate, iLate, "attr-f3", true, false, encrypted: false);

        try
        {
            var nodes = new List<DlcRelinkFinalRankingNode>
            {
                new() { NodeId = 2, LevelId = 9025, OrderIndex = 0 },
                new() { NodeId = 3, LevelId = 9030, OrderIndex = 1 },
            };
            var fight = DlcFightManager.LaunchFromRoom(new DlcRoomFightLaunchSpec
            {
                RoomId = "attr-room",
                FightId = "attr-fight",
                WorldId = 902,
                LevelId = 9025,
                SubMode = DlcRelinkModule.RoomSubModeRank,
                ChallengeRankId = 2,
                FinalRankingNodes = nodes,
                Participants =
                [
                    new DlcRoomFightParticipant { PlayerId = hostUid, ControllerId = 1, IsLocal = true, MainSession = mHost.Session, PlayerData = new DlcRoomPlayerData { Id = hostUid, Name = "AttrHost", Leader = true, WorldNpcData = hostNpcData } },
                    new DlcRoomFightParticipant { PlayerId = guestUid, ControllerId = 2, IsLocal = true, MainSession = mGuest.Session, PlayerData = new DlcRoomPlayerData { Id = guestUid, Name = "AttrGuest", Leader = false, WorldNpcData = guestNpcData } },
                    new DlcRoomFightParticipant { PlayerId = lateGuestUid, ControllerId = 3, IsLocal = true, MainSession = mLate.Session, PlayerData = new DlcRoomPlayerData { Id = lateGuestUid, Name = "AttrLate", Leader = false, WorldNpcData = lateNpcData } },
                ],
            });

            var nHost = ReadHarnessPush<NewJoinWorldNotify>(mHost, nameof(NewJoinWorldNotify));
            var nGuest = ReadHarnessPush<NewJoinWorldNotify>(mGuest, nameof(NewJoinWorldNotify));
            var nLate = ReadHarnessPush<NewJoinWorldNotify>(mLate, nameof(NewJoinWorldNotify));

            // Host & Guest 2 join on time; barrier releases while Guest 3 stays unconnected (late joiner).
            SendHarnessRequest(fHost, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = nHost.WorldNo, PlayerId = (int)hostUid, Token = nHost.Token });
            SendHarnessRequest(fGuest, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = nGuest.WorldNo, PlayerId = (int)guestUid, Token = nGuest.Token });
            Thread.Sleep(30);
            fight.ReleaseReadyBarrier(timedOut: true);
            _ = ReadHarnessResponseBytes(fHost, nameof(JoinWorldResponse));
            _ = ReadHarnessResponseBytes(fGuest, nameof(JoinWorldResponse));

            // 1. Host replicates its player XNpc (uuid=31):
            //    Guest 2 MUST receive XRpcActorReplicate strictly BEFORE XRpcComponentAction(RpcAddAttribAdditive/RpcSetEnergy).
            byte[] hostNpcRep = BuildTestActorReplicate("XNpc", 1, 9025, 31, BuildMinimalRepNpc(1051, camp: 1, isPlayer: true));
            fHost.SendClientPush("XRpcActorReplicate", hostNpcRep);

            var hLifeAdd = ReadHarnessXRpcPush(fHost, "XRpcComponentAction", "RpcAddAttribAdditive");
            AssertEqual(31, hLifeAdd.ActorUuid, "Host receives Life additive for uuid 31");
            AssertEqual(0, ReadArgInt(hLifeAdd.Args, 0), "Host Life attribType is 0");
            AssertEqual(447, ReadArgInt(hLifeAdd.Args, 1), "Host Life delta is 447 (includes +8% Factor 10002)");
            AssertEqual(0, ReadArgInt(hLifeAdd.Args, 2), "Host Life percent is 0");
            var hLifeEn = ReadHarnessXRpcPush(fHost, "XRpcComponentAction", "RpcSetEnergy");
            AssertEqual(947, ReadArgInt(hLifeEn.Args, 1), "Host RpcSetEnergy sets full MaxLife 947");
            var hAtkAdd = ReadHarnessXRpcPush(fHost, "XRpcComponentAction", "RpcAddAttribAdditive");
            AssertEqual(1, ReadArgInt(hAtkAdd.Args, 0), "Host Attack attribType is 1");
            AssertEqual(5, ReadArgInt(hAtkAdd.Args, 1), "Host Attack delta is 5");

            var (gPkt1Name, gPkt1Bytes) = ReadNextRawPushPacket(fGuest);
            AssertEqual("XRpcActorReplicate", gPkt1Name, "Guest receives XRpcActorReplicate strictly BEFORE XRpcComponentAction");
            AssertTrue(gPkt1Bytes.SequenceEqual(hostNpcRep), "Guest receives exact Host XNpc replicate first");
            var (gPkt2Name, gPkt2Bytes) = ReadNextRawPushPacket(fGuest);
            AssertEqual("XRpcComponentAction", gPkt2Name, "Guest receives XRpcComponentAction immediately after replicate");
            AssertTrue(DlcFightXRpcCodec.TryInspectActionEnvelope(gPkt2Name, gPkt2Bytes, out var gLifeAdd) && gLifeAdd.RpcName == "RpcAddAttribAdditive", "Guest second push is RpcAddAttribAdditive");
            AssertEqual(447, ReadArgInt(gLifeAdd.Args, 1), "Guest receives Host Life delta 447");
            var gLifeEn = ReadHarnessXRpcPush(fGuest, "XRpcComponentAction", "RpcSetEnergy");
            AssertEqual(947, ReadArgInt(gLifeEn.Args, 1), "Guest receives Host full MaxLife 947");
            _ = ReadHarnessXRpcPush(fGuest, "XRpcComponentAction", "RpcAddAttribAdditive"); // Host Attack

            // 2. Guest 2 replicates its player XNpc (uuid=32) with distinct stats (MaxLife 1025):
            //    Host MUST receive XRpcActorReplicate strictly BEFORE Guest's XRpcComponentAction, and Guest also receives its own stats.
            byte[] guestNpcRep = BuildTestActorReplicate("XNpc", 2, 9025, 32, BuildMinimalRepNpc(1052, camp: 1, isPlayer: true));
            fGuest.SendClientPush("XRpcActorReplicate", guestNpcRep);

            var (hPkt1Name, hPkt1Bytes) = ReadNextRawPushPacket(fHost);
            AssertEqual("XRpcActorReplicate", hPkt1Name, "Host receives Guest XRpcActorReplicate strictly BEFORE XRpcComponentAction");
            AssertTrue(hPkt1Bytes.SequenceEqual(guestNpcRep), "Host receives exact Guest XNpc replicate");
            var hGuestLifeAdd = ReadHarnessXRpcPush(fHost, "XRpcComponentAction", "RpcAddAttribAdditive");
            AssertEqual(32, hGuestLifeAdd.ActorUuid, "Host receives Guest Life additive for uuid 32");
            AssertEqual(525, ReadArgInt(hGuestLifeAdd.Args, 1), "Host receives Guest distinct Life delta 525");
            var hGuestLifeEn = ReadHarnessXRpcPush(fHost, "XRpcComponentAction", "RpcSetEnergy");
            AssertEqual(1025, ReadArgInt(hGuestLifeEn.Args, 1), "Host receives Guest full MaxLife 1025");
            _ = ReadHarnessXRpcPush(fHost, "XRpcComponentAction", "RpcAddAttribAdditive"); // Guest Attack

            var gSelfLifeAdd = ReadHarnessXRpcPush(fGuest, "XRpcComponentAction", "RpcAddAttribAdditive");
            AssertEqual(32, gSelfLifeAdd.ActorUuid, "Guest receives its own Life additive for uuid 32");
            AssertEqual(525, ReadArgInt(gSelfLifeAdd.Args, 1), "Guest receives its own Life delta 525");
            var gSelfLifeEn = ReadHarnessXRpcPush(fGuest, "XRpcComponentAction", "RpcSetEnergy");
            AssertEqual(1025, ReadArgInt(gSelfLifeEn.Args, 1), "Guest receives its own full MaxLife 1025");
            _ = ReadHarnessXRpcPush(fGuest, "XRpcComponentAction", "RpcAddAttribAdditive"); // Guest Attack

            // 3. XRpcActorReplicateList: Host replicates Boss (50) + player XNpc (33) in a list;
            //    Guest 2 MUST receive XRpcActorReplicateList strictly BEFORE XRpcComponentAction for uuid 33.
            byte[] repList = BuildTestActorReplicateList(
                BuildTestActorReplicate("XNpc", 1, 9025, 50, BuildMinimalRepNpc(8007, camp: 2, isPlayer: false)),
                BuildTestActorReplicate("XNpc", 1, 9025, 33, BuildMinimalRepNpc(1051, camp: 1, isPlayer: true)));
            fHost.SendClientPush("XRpcActorReplicateList", repList);

            var hListLife = ReadHarnessXRpcPush(fHost, "XRpcComponentAction", "RpcAddAttribAdditive");
            AssertEqual(33, hListLife.ActorUuid, "Host receives attrib flushed on XRpcActorReplicateList");
            _ = ReadHarnessXRpcPush(fHost, "XRpcComponentAction", "RpcSetEnergy");
            _ = ReadHarnessXRpcPush(fHost, "XRpcComponentAction", "RpcAddAttribAdditive");

            var (gListName, gListBytes) = ReadNextRawPushPacket(fGuest);
            AssertEqual("XRpcActorReplicateList", gListName, "Guest receives XRpcActorReplicateList strictly BEFORE XRpcComponentAction");
            AssertTrue(gListBytes.SequenceEqual(repList), "Guest receives exact XRpcActorReplicateList payload");
            var gListLife = ReadHarnessXRpcPush(fGuest, "XRpcComponentAction", "RpcAddAttribAdditive");
            AssertEqual(33, gListLife.ActorUuid, "Guest receives uuid 33 Life additive after list replicate");
            _ = ReadHarnessXRpcPush(fGuest, "XRpcComponentAction", "RpcSetEnergy");
            _ = ReadHarnessXRpcPush(fGuest, "XRpcComponentAction", "RpcAddAttribAdditive");

            // 4. Late-joining Guest 3 connects AFTER actors 31, 32, and list (50, 33) were replicated:
            //    MUST receive replayed XRpcActorReplicate(31) strictly BEFORE replayed RpcAddAttribAdditive/RpcSetEnergy(31),
            //    followed by 32's replicate + attribs and list replicate + 33's attribs!
            SendHarnessRequest(fLate, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = nLate.WorldNo, PlayerId = (int)lateGuestUid, Token = nLate.Token });
            _ = ReadHarnessResponseBytes(fLate, nameof(JoinWorldResponse));

            var (l1Name, l1Bytes) = ReadNextRawPushPacket(fLate);
            AssertEqual("XRpcActorReplicate", l1Name, "Late Guest receives Host XRpcActorReplicate first");
            AssertTrue(l1Bytes.SequenceEqual(hostNpcRep), "Late Guest first replay is Host uuid 31");
            var l1Add = ReadHarnessXRpcPush(fLate, "XRpcComponentAction", "RpcAddAttribAdditive");
            AssertEqual(31, l1Add.ActorUuid, "Late Guest receives replayed Host Life additive after replicate");
            AssertEqual(447, ReadArgInt(l1Add.Args, 1), "Late Guest replayed Host Life delta is 447");
            var l1En = ReadHarnessXRpcPush(fLate, "XRpcComponentAction", "RpcSetEnergy");
            AssertEqual(947, ReadArgInt(l1En.Args, 1), "Late Guest replayed Host MaxLife is 947");
            _ = ReadHarnessXRpcPush(fLate, "XRpcComponentAction", "RpcAddAttribAdditive"); // Host Attack

            var (l2Name, l2Bytes) = ReadNextRawPushPacket(fLate);
            AssertEqual("XRpcActorReplicate", l2Name, "Late Guest receives Guest 2 XRpcActorReplicate before its attribs");
            AssertTrue(l2Bytes.SequenceEqual(guestNpcRep), "Late Guest second actor replay is Guest 2 uuid 32");
            var l2Add = ReadHarnessXRpcPush(fLate, "XRpcComponentAction", "RpcAddAttribAdditive");
            AssertEqual(32, l2Add.ActorUuid, "Late Guest receives replayed Guest 2 Life additive");
            AssertEqual(525, ReadArgInt(l2Add.Args, 1), "Late Guest replayed Guest 2 Life delta is 525");
            var l2En = ReadHarnessXRpcPush(fLate, "XRpcComponentAction", "RpcSetEnergy");
            AssertEqual(1025, ReadArgInt(l2En.Args, 1), "Late Guest replayed Guest 2 MaxLife is 1025");
            _ = ReadHarnessXRpcPush(fLate, "XRpcComponentAction", "RpcAddAttribAdditive"); // Guest 2 Attack

            var (l3Name, _) = ReadNextRawPushPacket(fLate);
            AssertEqual("XRpcActorReplicateList", l3Name, "Late Guest receives XRpcActorReplicateList before uuid 33 attribs");
            var l3Add = ReadHarnessXRpcPush(fLate, "XRpcComponentAction", "RpcAddAttribAdditive");
            AssertEqual(33, l3Add.ActorUuid, "Late Guest receives replayed uuid 33 attribs after list");
            _ = ReadHarnessXRpcPush(fLate, "XRpcComponentAction", "RpcSetEnergy");
            _ = ReadHarnessXRpcPush(fLate, "XRpcComponentAction", "RpcAddAttribAdditive");

            // 5. Actor removal (XRpcRemoveActor) clears single UUID from _attribAppliedNpcUuids so respawn re-applies stats.
            fHost.SendClientPush("XRpcCommon", DlcFightXRpcCodec.BuildCommon("XRpcRemoveActor", BigWorldXRpc.Args(9025, 31), 9025, targetControllerId: 0, controllerId: 1));
            _ = ReadHarnessXRpcPush(fGuest, "XRpcCommon", "XRpcRemoveActor");
            _ = ReadHarnessXRpcPush(fLate, "XRpcCommon", "XRpcRemoveActor");

            fHost.SendClientPush("XRpcActorReplicate", hostNpcRep);
            var hRespawnLife = ReadHarnessXRpcPush(fHost, "XRpcComponentAction", "RpcAddAttribAdditive");
            AssertEqual(31, hRespawnLife.ActorUuid, "Removed player XNpc uuid 31 re-applies stats on respawn");
            AssertEqual(447, ReadArgInt(hRespawnLife.Args, 1), "Respawned uuid 31 Life delta is 447");
            var hRespawnEn = ReadHarnessXRpcPush(fHost, "XRpcComponentAction", "RpcSetEnergy");
            AssertEqual(947, ReadArgInt(hRespawnEn.Args, 1), "Respawned uuid 31 MaxLife is 947");
            _ = ReadHarnessXRpcPush(fHost, "XRpcComponentAction", "RpcAddAttribAdditive");

            // 6. Final Ranking Stage 2 switch clears _attribAppliedNpcUuids so reused player XNpc UUID re-applies on Stage 2!
            simClock += 10.0;
            fHost.SendClientPush("XRpcActorAction", DlcFightXRpcCodec.BuildActorAction(
                "RpcLevelSetMemory", BigWorldXRpc.Args(1, 40001, 1, 0f), 9025, 1, targetControllerId: 0, controllerId: 1));
            _ = ReadHarnessXRpcPush(fHost, "XRpcCommon", "RpcLevelSettleResult");
            _ = ReadHarnessPush<RelinkFightDropNotify>(fHost, nameof(RelinkFightDropNotify));

            fHost.SendClientPush("XRpcCommon", DlcFightXRpcCodec.BuildCommon(
                "RpcPlayerSwitchLevelRequest",
                BigWorldXRpc.Args(1, 9025, 9030, new float[] { 0, 0, 0 }, new float[] { 0, 0, 0, 1 }, 0, 0, Array.Empty<int>(), true),
                9025, targetControllerId: 0, controllerId: 1));
            _ = ReadHarnessXRpcPush(fHost, "XRpcCommon", "RpcPlayerSwitchLevelNotify");

            byte[] stage2HostNpcRep = BuildTestActorReplicate("XNpc", 1, 9030, 31, BuildMinimalRepNpc(1051, camp: 1, isPlayer: true));
            fHost.SendClientPush("XRpcActorReplicate", stage2HostNpcRep);
            var s2LifeAdd = ReadHarnessXRpcPush(fHost, "XRpcComponentAction", "RpcAddAttribAdditive");
            AssertEqual(31, s2LifeAdd.ActorUuid, "Stage 2 re-applies stats when player XNpc uuid 31 is reused");
            AssertEqual(9030, s2LifeAdd.LevelId, "Stage 2 attrib action carries new stage LevelId 9030");
            AssertEqual(447, ReadArgInt(s2LifeAdd.Args, 1), "Stage 2 Life delta is 447");
            var s2LifeEn = ReadHarnessXRpcPush(fHost, "XRpcComponentAction", "RpcSetEnergy");
            AssertEqual(9030, s2LifeEn.LevelId, "Stage 2 RpcSetEnergy carries new stage LevelId 9030");
            AssertEqual(947, ReadArgInt(s2LifeEn.Args, 1), "Stage 2 MaxLife is 947");
            _ = ReadHarnessXRpcPush(fHost, "XRpcComponentAction", "RpcAddAttribAdditive");
        }
        finally
        {
            CleanupRelinkFightTestPlayer(hostUid);
            CleanupRelinkFightTestPlayer(guestUid);
            CleanupRelinkFightTestPlayer(lateGuestUid);
        }

        // 7. Remote P2P Co-op Host + Remote Guest: verify P2P wire order (XRpcActorReplicate before XRpcComponentAction),
        //    remote Guest distinct stats, and late-joining remote P2P Guest replay order!
        ValidateRelinkAttribRemoteP2POrder(hostNpcData, guestNpcData);
    }

    private static void ValidateRelinkAttribRemoteP2POrder(DlcRoomWorldNpcData hostNpcData, DlcRoomWorldNpcData guestNpcData)
    {
        DlcFightManager.ResetForTests();
        P2PBridge.ResetForTests();
        DlcFightManager.EnsureInitialized();
        DlcFightManager.EnableBackgroundWrestleTick = false;
        DlcFightManager.ReadyBarrierTimeoutMsOverride = 5000;

        const long hostUid = 98_461;
        const long remoteGuestUid = 98_462;
        const string hostPeer = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string remoteGuestPeer = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        CleanupRelinkFightTestPlayer(hostUid);
        (Player pHost, Inventory iHost, Character cHost) = CreateAndInsertRelinkFightPlayer(hostUid, "P2PAttrHost");

        using var mHost = new LoopbackSessionHarness(cHost, pHost, iHost, "p2p-attr-m1", true, true);
        using var fHost = new LoopbackSessionHarness(cHost, pHost, iHost, "p2p-attr-f1", true, false, encrypted: false);

        var p2pFrames = new List<(byte FromCtrl, byte ToCtrl, string PacketName, byte[] Payload)>();
        P2PBridge.JoinRelinkFightOverride = (_, _, _) => true;
        P2PBridge.LeaveRelinkFightOverride = _ => true;
        P2PBridge.SendRelinkFightStartOverride = (_, _, _, _) => true;
        P2PBridge.SendRelinkFightFrameOverride = (_, fromCtrl, toCtrl, packetName, payload) =>
        {
            p2pFrames.Add((fromCtrl, toCtrl, packetName, payload));
            return true;
        };

        try
        {
            var fight = DlcFightManager.LaunchFromRoom(new DlcRoomFightLaunchSpec
            {
                RoomId = "p2p-attr-room",
                FightId = "p2p-attr-fight",
                WorldId = 902,
                LevelId = 9002,
                SubMode = DlcRelinkModule.RoomSubModeCasual,
                HostPeerId = hostPeer,
                Participants =
                [
                    new DlcRoomFightParticipant { PlayerId = hostUid, ControllerId = 1, WireUid = 0x5000_0001u, PeerId = hostPeer, IsLocal = true, MainSession = mHost.Session, PlayerData = new DlcRoomPlayerData { Id = hostUid, Name = "P2PAttrHost", Leader = true, WorldNpcData = hostNpcData } },
                    new DlcRoomFightParticipant { PlayerId = remoteGuestUid, ControllerId = 2, WireUid = 0x5000_0002u, PeerId = remoteGuestPeer, IsLocal = false, MainSession = null, PlayerData = new DlcRoomPlayerData { Id = remoteGuestUid, Name = "P2PAttrGuest", Leader = false, WorldNpcData = guestNpcData } },
                ],
            });

            var nHost = ReadHarnessPush<NewJoinWorldNotify>(mHost, nameof(NewJoinWorldNotify));
            SendHarnessRequest(fHost, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = nHost.WorldNo, PlayerId = (int)hostUid, Token = nHost.Token });
            Thread.Sleep(20);
            fight.ReleaseReadyBarrier(timedOut: true);
            _ = ReadHarnessResponseBytes(fHost, nameof(JoinWorldResponse));

            p2pFrames.Clear();
            byte[] hostNpcRep = BuildTestActorReplicate("XNpc", 1, 9002, 31, BuildMinimalRepNpc(1051, camp: 1, isPlayer: true));
            fHost.SendClientPush("XRpcActorReplicate", hostNpcRep);
            _ = ReadHarnessXRpcPush(fHost, "XRpcComponentAction", "RpcAddAttribAdditive");
            _ = ReadHarnessXRpcPush(fHost, "XRpcComponentAction", "RpcSetEnergy");
            _ = ReadHarnessXRpcPush(fHost, "XRpcComponentAction", "RpcAddAttribAdditive");

            // Live P2P broadcast order: XRpcActorReplicate MUST precede XRpcComponentAction!
            int repIdx = p2pFrames.FindIndex(f => f.PacketName == "XRpcActorReplicate");
            int compIdx = p2pFrames.FindIndex(f => f.PacketName == "XRpcComponentAction");
            AssertTrue(repIdx >= 0 && compIdx > repIdx, "Live P2P broadcast sends XRpcActorReplicate strictly BEFORE XRpcComponentAction");

            // Remote Guest joins late via ControlPeerJoined -> receives ControlStartBarrierRelease,
            // then replayed XRpcActorReplicate strictly BEFORE replayed XRpcComponentAction (Life + SetEnergy + Attack)!
            p2pFrames.Clear();
            fight.HandleRemoteP2PFrame(remoteGuestPeer, 2, 1, DlcFightSession.ControlPeerJoined, []);
            var replayToGuest = p2pFrames.Where(f => f.ToCtrl == 2).ToList();
            int replayRepIdx = replayToGuest.FindIndex(f => f.PacketName == "XRpcActorReplicate");
            int replayCompIdx = replayToGuest.FindIndex(f => f.PacketName == "XRpcComponentAction");
            AssertTrue(replayRepIdx >= 0 && replayCompIdx > replayRepIdx, "Late-joining remote P2P Guest receives replayed XRpcActorReplicate strictly BEFORE XRpcComponentAction");
            AssertTrue(
                DlcFightXRpcCodec.TryInspectActionEnvelope("XRpcComponentAction", replayToGuest[replayCompIdx].Payload, out var replayedLife)
                && replayedLife.RpcName == "RpcAddAttribAdditive"
                && ReadArgInt(replayedLife.Args, 1) == 447,
                "Late-joining remote P2P Guest receives Host Life additive (447)");
            AssertTrue(
                DlcFightXRpcCodec.TryInspectActionEnvelope("XRpcComponentAction", replayToGuest[replayCompIdx + 1].Payload, out var replayedEnergy)
                && replayedEnergy.RpcName == "RpcSetEnergy"
                && ReadArgInt(replayedEnergy.Args, 1) == 947,
                "Late-joining remote P2P Guest receives Host full MaxLife RpcSetEnergy (947)");

            // Remote Guest replicates its own player XNpc (uuid=40) over P2P -> Host applies Guest's distinct stats (525 / 1025).
            p2pFrames.Clear();
            byte[] remoteGuestNpcRep = BuildTestActorReplicate("XNpc", 2, 9002, 40, BuildMinimalRepNpc(1052, camp: 1, isPlayer: true));
            fight.HandleRemoteP2PFrame(remoteGuestPeer, 2, 0, "XRpcActorReplicate", remoteGuestNpcRep);

            var (hPktName, hPktBytes) = ReadNextRawPushPacket(fHost);
            AssertEqual("XRpcActorReplicate", hPktName, "Host receives remote Guest XRpcActorReplicate before XRpcComponentAction");
            AssertTrue(hPktBytes.SequenceEqual(remoteGuestNpcRep), "Host receives exact remote Guest replicate");
            var hRemoteAdd = ReadHarnessXRpcPush(fHost, "XRpcComponentAction", "RpcAddAttribAdditive");
            AssertEqual(40, hRemoteAdd.ActorUuid, "Host receives remote Guest uuid 40 Life additive");
            AssertEqual(525, ReadArgInt(hRemoteAdd.Args, 1), "Host receives remote Guest distinct Life delta 525");
            var hRemoteEn = ReadHarnessXRpcPush(fHost, "XRpcComponentAction", "RpcSetEnergy");
            AssertEqual(1025, ReadArgInt(hRemoteEn.Args, 1), "Host receives remote Guest full MaxLife 1025");
            _ = ReadHarnessXRpcPush(fHost, "XRpcComponentAction", "RpcAddAttribAdditive");

            AssertTrue(
                p2pFrames.Any(f => f.PacketName == "XRpcComponentAction"
                    && DlcFightXRpcCodec.TryInspectActionEnvelope("XRpcComponentAction", f.Payload, out var env)
                    && env.RpcName == "RpcSetEnergy"
                    && env.ActorUuid == 40
                    && ReadArgInt(env.Args, 1) == 1025),
                "Remote P2P Guest also receives its own RpcSetEnergy (1025) broadcast from Host");
        }
        finally
        {
            P2PBridge.ResetForTests();
            CleanupRelinkFightTestPlayer(hostUid);
        }
    }

    private static void ValidateRelinkCoopPlayerIdRemapping()
    {
        DlcFightManager.ResetForTests();
        DlcRoomModule.ResetAllRoomsForTests();
        P2PBridge.ResetForTests();
        DlcFightManager.EnsureInitialized();
        DlcFightManager.EnableBackgroundWrestleTick = false;
        DlcFightManager.ReadyBarrierTimeoutMsOverride = 0;

        // Simulate two independent AscNet instances whose players share the exact same local DB UID
        // (matching the default first-account UID collision across peers) with distinct P2P WireUids.
        const long sharedLocalUid = 98_499;
        const uint hostWireUid = 1_354_712_391u;
        const uint guest2WireUid = 1_073_746_193u;
        const uint guest3WireUid = 1_198_234_567u;
        const string hostPeer = "12D3KooWRemapHost";
        const string guest2Peer = "12D3KooWRemapGuest2";
        const string guest3Peer = "12D3KooWRemapGuest3";

        var hostPlayer = new Player { PlayerData = new PlayerData { Id = sharedLocalUid, Name = "Host8roku", Level = 80 } };
        var hostInv = new Inventory();
        var hostCh = new Character();
        var guestPlayer = new Player { PlayerData = new PlayerData { Id = sharedLocalUid, Name = "GuestBianca", Level = 80 } };
        var guestInv = new Inventory();
        var guestCh = new Character();

        using var mHost = new LoopbackSessionHarness(hostCh, hostPlayer, hostInv, "remap-m-host", true, true);
        using var fHost = new LoopbackSessionHarness(hostCh, hostPlayer, hostInv, "remap-f-host", true, false, encrypted: false);
        using var mGuest = new LoopbackSessionHarness(guestCh, guestPlayer, guestInv, "remap-m-guest", true, true);
        using var fGuest = new LoopbackSessionHarness(guestCh, guestPlayer, guestInv, "remap-f-guest", true, false, encrypted: false);

        var hostNpcData = new DlcRoomWorldNpcData { Id = 1051, Level = 80, Character = new DlcRoomCharacterBrief { Id = 1051005, StyleType = 0 } };
        var guest2NpcData = new DlcRoomWorldNpcData { Id = 1052, Level = 80, Character = new DlcRoomCharacterBrief { Id = 1021005, StyleType = 0 } };
        var guest3NpcData = new DlcRoomWorldNpcData { Id = 1053, Level = 80, Character = new DlcRoomCharacterBrief { Id = 1031004, StyleType = 0 } };

        P2PBridge.SetConnectedForTests(true);
        P2PBridge.JoinRelinkFightOverride = (_, _, _) => true;
        P2PBridge.LeaveRelinkFightOverride = _ => true;
        var startPayloadsByPeer = new Dictionary<string, string>(StringComparer.Ordinal);
        P2PBridge.SendRelinkFightStartOverride = (peerId, _, _, json) => { startPayloadsByPeer[peerId] = json; return true; };

        var hostOutboundP2P = new List<(byte FromCtrl, byte ToCtrl, string PacketName, byte[] Payload)>();
        var guestOutboundP2P = new List<(byte FromCtrl, byte ToCtrl, string PacketName, byte[] Payload)>();
        P2PBridge.SendRelinkFightFrameOverride = (fid, fromCtrl, toCtrl, pktName, raw) =>
        {
            if (fid == "remap-fight-host") hostOutboundP2P.Add((fromCtrl, toCtrl, pktName, raw));
            else if (fid == "remap-fight-guest") guestOutboundP2P.Add((fromCtrl, toCtrl, pktName, raw));
            return true;
        };

        try
        {
            // 1. Launch Host session (Ctrl 1 local, Ctrl 2 & Ctrl 3 remote P2P).
            P2PBridge.SetLocalIdentityForTests(hostPeer, hostWireUid);
            var hostSession = DlcFightManager.LaunchFromRoom(new DlcRoomFightLaunchSpec
            {
                RoomId = "remap-room",
                FightId = "remap-fight-host",
                WorldId = 902,
                LevelId = 9002,
                SubMode = DlcRelinkModule.RoomSubModeCasual,
                HostPeerId = hostPeer,
                Participants =
                [
                    new DlcRoomFightParticipant { PlayerId = sharedLocalUid, ControllerId = 1, WireUid = hostWireUid, PeerId = hostPeer, IsLocal = true, MainSession = mHost.Session, PlayerData = new DlcRoomPlayerData { Id = sharedLocalUid, Name = "Host8roku", Leader = true, WorldNpcData = hostNpcData } },
                    new DlcRoomFightParticipant { PlayerId = guest2WireUid, ControllerId = 2, WireUid = guest2WireUid, PeerId = guest2Peer, IsLocal = false, MainSession = null, PlayerData = new DlcRoomPlayerData { Id = guest2WireUid, Name = "GuestBianca", Leader = false, WorldNpcData = guest2NpcData } },
                    new DlcRoomFightParticipant { PlayerId = guest3WireUid, ControllerId = 3, WireUid = guest3WireUid, PeerId = guest3Peer, IsLocal = false, MainSession = null, PlayerData = new DlcRoomPlayerData { Id = guest3WireUid, Name = "GuestThree", Leader = false, WorldNpcData = guest3NpcData } },
                ],
            });
            AssertTrue(startPayloadsByPeer.TryGetValue(guest2Peer, out string? startPayloadJson) && !string.IsNullOrEmpty(startPayloadJson),
                "Host emitted relink_fight_start payload for Guest2");

            // 2. Launch Guest 2's independent fight session on its own node (also LocalPlayerId = sharedLocalUid).
            P2PBridge.SetLocalIdentityForTests(guest2Peer, guest2WireUid);
            DlcFightManager.LocalMainSessionResolverOverride = id => id == sharedLocalUid || id == guest2WireUid ? mGuest.Session : null;
            string guestStartJson = startPayloadJson!.Replace("\"remap-fight-host\"", "\"remap-fight-guest\"");
            DlcFightManager.OnRemoteFightStartReceived(hostPeer, hostWireUid, "remap-room", "remap-fight-guest", guestStartJson);
            var guestSession = DlcFightManager.GetFightById("remap-fight-guest") ?? throw new InvalidDataException("Guest fight session not created");

            // Both local clients complete JoinWorldRequest.
            var nHost = ReadHarnessPush<NewJoinWorldNotify>(mHost, nameof(NewJoinWorldNotify));
            var nGuest = ReadHarnessPush<NewJoinWorldNotify>(mGuest, nameof(NewJoinWorldNotify));
            SendHarnessRequest(fHost, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = nHost.WorldNo, PlayerId = (int)sharedLocalUid, Token = nHost.Token });
            SendHarnessRequest(fGuest, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = nGuest.WorldNo, PlayerId = (int)sharedLocalUid, Token = nGuest.Token });
            Thread.Sleep(20);
            hostSession.ReleaseReadyBarrier(timedOut: true);
            guestSession.ReleaseReadyBarrier(timedOut: false);
            _ = ReadHarnessResponseBytes(fHost, nameof(JoinWorldResponse));
            _ = ReadHarnessResponseBytes(fGuest, nameof(JoinWorldResponse));

            // 3. Host spawns its own player XNpc (Ctrl=1, PlayerId=100001) + Boss (Ctrl=1, PlayerId=0).
            hostOutboundP2P.Clear();
            byte[] hostNpcContent = BuildMinimalRepNpc(1051, camp: 1, isPlayer: true);
            byte[] hostNpcRep = BuildTestActorReplicate("XNpc", 1, 9002, 49, hostNpcContent, playerId: (int)sharedLocalUid);
            byte[] bossRep = BuildTestActorReplicate("XNpc", 1, 9002, 65, BuildMinimalRepNpc(8007, camp: 2, isPlayer: false), playerId: 0);
            fHost.SendClientPush("XRpcActorReplicate", hostNpcRep);
            fHost.SendClientPush("XRpcActorReplicate", bossRep);
            Thread.Sleep(30);

            var hostNpcP2P = hostOutboundP2P.First(f => f.PacketName == "XRpcActorReplicate"
                && DlcFightXRpcCodec.TryInspectActorReplicate(f.Payload, out var i) && i.ActorUuid == 49);
            AssertTrue(DlcFightXRpcCodec.TryInspectActorReplicate(hostNpcP2P.Payload, out var hostNpcWireInfo), "Host XNpc P2P frame parses");
            AssertEqual(unchecked((int)hostWireUid), hostNpcWireInfo.PlayerId, "Host XNpc normalized to canonical Host WireUid on P2P wire");
            AssertTrue(hostNpcWireInfo.Content is not null && hostNpcWireInfo.Content.SequenceEqual(hostNpcContent), "Host XNpc Content preserved verbatim");

            var bossP2P = hostOutboundP2P.First(f => f.PacketName == "XRpcActorReplicate"
                && DlcFightXRpcCodec.TryInspectActorReplicate(f.Payload, out var i) && i.ActorUuid == 65);
            AssertTrue(bossP2P.Payload.SequenceEqual(bossRep), "Non-player Boss XRpcActorReplicate (PlayerId=0) forwarded bit-identical");

            // Deliver both P2P frames to Guest -> Guest must receive Host WireUid (never 100001!) for Host XNpc, and 0 for Boss.
            guestSession.HandleRemoteP2PFrame(hostPeer, hostNpcP2P.FromCtrl, hostNpcP2P.ToCtrl, hostNpcP2P.PacketName, hostNpcP2P.Payload);
            guestSession.HandleRemoteP2PFrame(hostPeer, bossP2P.FromCtrl, bossP2P.ToCtrl, bossP2P.PacketName, bossP2P.Payload);
            var (gPkt1, gBytes1) = ReadNextRawPushPacket(fGuest);
            AssertEqual("XRpcActorReplicate", gPkt1, "Guest receives Host XNpc replicate");
            AssertTrue(DlcFightXRpcCodec.TryInspectActorReplicate(gBytes1, out var gHostNpcInfo), "Guest parses Host XNpc replicate");
            AssertEqual(unchecked((int)hostWireUid), gHostNpcInfo.PlayerId, "Guest sees Host XNpc with Host WireUid (never colliding local 100001)");
            AssertTrue(gHostNpcInfo.Content is not null && gHostNpcInfo.Content.SequenceEqual(hostNpcContent), "Guest sees Host XNpc Content bit-identical");

            var (gPkt2, gBytes2) = ReadNextRawPushPacket(fGuest);
            AssertEqual("XRpcActorReplicate", gPkt2, "Guest receives Boss replicate");
            AssertTrue(gBytes2.SequenceEqual(bossRep), "Guest sees Boss replicate bit-identical with PlayerId=0");

            // 4. Guest 2 spawns its own player XNpc (Ctrl=2, PlayerId=100001) -> Guest normalizes to guest2WireUid -> Host receives guest2WireUid!
            guestOutboundP2P.Clear();
            byte[] guestNpcContent = BuildMinimalRepNpc(1021, camp: 1, isPlayer: true);
            byte[] guestNpcRep = BuildTestActorReplicate("XNpc", 2, 9002, 82, guestNpcContent, playerId: (int)sharedLocalUid);
            fGuest.SendClientPush("XRpcActorReplicate", guestNpcRep);
            Thread.Sleep(30);

            var guestNpcP2P = guestOutboundP2P.First(f => f.PacketName == "XRpcActorReplicate");
            AssertTrue(DlcFightXRpcCodec.TryInspectActorReplicate(guestNpcP2P.Payload, out var guestNpcWireInfo), "Guest XNpc P2P frame parses");
            AssertEqual(unchecked((int)guest2WireUid), guestNpcWireInfo.PlayerId, "Guest XNpc normalized to canonical Guest2 WireUid on P2P wire");

            hostOutboundP2P.Clear();
            hostSession.HandleRemoteP2PFrame(guest2Peer, guestNpcP2P.FromCtrl, guestNpcP2P.ToCtrl, guestNpcP2P.PacketName, guestNpcP2P.Payload);
            byte[] hBytes1 = ReadNextRawPushPacketByName(fHost, "XRpcActorReplicate");
            AssertTrue(DlcFightXRpcCodec.TryInspectActorReplicate(hBytes1, out var hGuestNpcInfo), "Host parses Guest2 XNpc replicate");
            AssertEqual(unchecked((int)guest2WireUid), hGuestNpcInfo.PlayerId, "Host sees Guest2 XNpc with Guest2 WireUid (never colliding local 100001)");
            AssertTrue(hGuestNpcInfo.Content is not null && hGuestNpcInfo.Content.SequenceEqual(guestNpcContent), "Host sees Guest2 XNpc Content bit-identical");

            // 5. XRpcActorReplicateList: Boss(0) + HostNpc(100001) -> only HostNpc rewritten to hostWireUid.
            hostOutboundP2P.Clear();
            byte[] repList = BuildTestActorReplicateList(
                BuildTestActorReplicate("XNpc", 1, 9002, 66, BuildMinimalRepNpc(8007, camp: 2, isPlayer: false), playerId: 0),
                BuildTestActorReplicate("XNpc", 1, 9002, 67, hostNpcContent, playerId: (int)sharedLocalUid));
            fHost.SendClientPush("XRpcActorReplicateList", repList);
            Thread.Sleep(30);
            var listP2P = hostOutboundP2P.First(f => f.PacketName == "XRpcActorReplicateList");
            AssertTrue(DlcFightXRpcCodec.TryInspectActorReplicateList(listP2P.Payload, out var listInfos) && listInfos.Count == 2, "ReplicateList parses");
            AssertEqual(0, listInfos[0].PlayerId, "ReplicateList Boss keeps PlayerId=0");
            AssertEqual(unchecked((int)hostWireUid), listInfos[1].PlayerId, "ReplicateList HostNpc rewritten to Host WireUid");

            // 6. XRpcActorAction RpcGameplayEmojiSend ([EmojiIndex=7, PlayerId=100001]) from Guest2 -> Host receives [7, guest2WireUid].
            guestOutboundP2P.Clear();
            byte[] guestEmoji = DlcFightXRpcCodec.BuildActorAction(
                "RpcGameplayEmojiSend",
                BigWorldXRpc.Args(7, (int)sharedLocalUid),
                levelId: 9002,
                actorUuid: 12,
                targetControllerId: 0,
                controllerId: 2);
            fGuest.SendClientPush("XRpcActorAction", guestEmoji);
            Thread.Sleep(30);
            var emojiP2P = guestOutboundP2P.First(f => f.PacketName == "XRpcActorAction");
            hostSession.HandleRemoteP2PFrame(guest2Peer, emojiP2P.FromCtrl, emojiP2P.ToCtrl, emojiP2P.PacketName, emojiP2P.Payload);
            var hEmoji = ReadHarnessXRpcPush(fHost, "XRpcActorAction", "RpcGameplayEmojiSend");
            AssertEqual(7, ReadArgInt(hEmoji.Args, 0), "Host preserves EmojiIndex=7");
            AssertEqual(unchecked((int)guest2WireUid), ReadArgInt(hEmoji.Args, 1), "Host sees Guest2 WireUid in RpcGameplayEmojiSend");

            // 7. Backward-compatibility with an un-updated peer sending raw local PlayerId = sharedLocalUid directly over P2P.
            byte[] rawUnupdatedGuest3Rep = BuildTestActorReplicate("XNpc", 3, 9002, 99, BuildMinimalRepNpc(1031, camp: 1, isPlayer: true), playerId: (int)sharedLocalUid);
            hostOutboundP2P.Clear();
            hostSession.HandleRemoteP2PFrame(guest3Peer, 3, 0, "XRpcActorReplicate", rawUnupdatedGuest3Rep);
            byte[] hCompatBytes = ReadNextRawPushPacketByName(fHost, "XRpcActorReplicate");
            AssertTrue(DlcFightXRpcCodec.TryInspectActorReplicate(hCompatBytes, out var hCompatInfo), "Host parses un-updated Guest3 XNpc");
            AssertEqual(unchecked((int)guest3WireUid), hCompatInfo.PlayerId, "Host remaps un-updated Guest3 raw local UID -> Guest3 WireUid");

            // Guest3's P2P mesh broadcast (fromCtrl=3, toCtrl=0) also arrives directly on Guest2 -> Guest2 remaps raw local UID -> Guest3 WireUid!
            guestSession.HandleRemoteP2PFrame(guest3Peer, 3, 0, "XRpcActorReplicate", rawUnupdatedGuest3Rep);
            byte[] g2FromG3Bytes = ReadNextRawPushPacketByName(fGuest, "XRpcActorReplicate");
            AssertTrue(DlcFightXRpcCodec.TryInspectActorReplicate(g2FromG3Bytes, out var g2FromG3Info), "Guest2 parses Guest3 XNpc");
            AssertEqual(unchecked((int)guest3WireUid), g2FromG3Info.PlayerId, "Guest2 remaps un-updated Guest3 raw local UID -> Guest3 WireUid");

            // Un-updated Host sending raw local UID directly to Guest2 -> Guest2 remaps to Host WireUid.
            byte[] rawUnupdatedHostRep = BuildTestActorReplicate("XNpc", 1, 9002, 113, hostNpcContent, playerId: (int)sharedLocalUid);
            guestSession.HandleRemoteP2PFrame(hostPeer, 1, 0, "XRpcActorReplicate", rawUnupdatedHostRep);
            byte[] gCompatBytes = ReadNextRawPushPacketByName(fGuest, "XRpcActorReplicate");
            AssertTrue(DlcFightXRpcCodec.TryInspectActorReplicate(gCompatBytes, out var gCompatInfo), "Guest2 parses un-updated Host XNpc");
            AssertEqual(unchecked((int)hostWireUid), gCompatInfo.PlayerId, "Guest2 remaps un-updated Host raw local UID -> Host WireUid");

            // 8. Late-join replay to Guest3 carries canonical Host & Guest2 WireUids (never raw sharedLocalUid).
            hostOutboundP2P.Clear();
            hostSession.HandleRemoteP2PFrame(guest3Peer, 3, 1, DlcFightSession.ControlPeerJoined, []);
            var replayHostNpc = hostOutboundP2P.First(f => f.ToCtrl == 3 && f.PacketName == "XRpcActorReplicate"
                && DlcFightXRpcCodec.TryInspectActorReplicate(f.Payload, out var i) && i.ActorUuid == 49);
            AssertTrue(DlcFightXRpcCodec.TryInspectActorReplicate(replayHostNpc.Payload, out var replayHostInfo), "Late-join replay Host XNpc parses");
            AssertEqual(unchecked((int)hostWireUid), replayHostInfo.PlayerId, "Late-join replay carries canonical Host WireUid");
            var replayGuest2Npc = hostOutboundP2P.First(f => f.ToCtrl == 3 && f.PacketName == "XRpcActorReplicate"
                && DlcFightXRpcCodec.TryInspectActorReplicate(f.Payload, out var i) && i.ActorUuid == 82);
            AssertTrue(DlcFightXRpcCodec.TryInspectActorReplicate(replayGuest2Npc.Payload, out var replayGuest2Info), "Late-join replay Guest2 XNpc parses");
            AssertEqual(unchecked((int)guest2WireUid), replayGuest2Info.PlayerId, "Late-join replay carries canonical Guest2 WireUid");

            // 9. Host-originated replicate tagged for Guest2 (PlayerId = guest2WireUid) translates back to Guest2's LocalPlayerId.
            byte[] guestOwnedFromHost = BuildTestActorReplicate("XNpc", 2, 9002, 114, guestNpcContent, playerId: unchecked((int)guest2WireUid));
            guestSession.HandleRemoteP2PFrame(hostPeer, 1, 2, "XRpcActorReplicate", guestOwnedFromHost);
            byte[] gSelfBytes = ReadNextRawPushPacketByName(fGuest, "XRpcActorReplicate");
            AssertTrue(DlcFightXRpcCodec.TryInspectActorReplicate(gSelfBytes, out var gSelfInfo), "Guest2 parses Guest2-owned replicate");
            AssertEqual((int)sharedLocalUid, gSelfInfo.PlayerId, "Guest2-owned replicate translates canonical Guest2 WireUid back to Guest2 LocalPlayerId");

            // 10. Anti-spoofing: non-Host peers cannot spoof another controller's PlayerId or ControllerId.
            // 10a. Guest2 sending PlayerId = hostWireUid to Host MUST be pinned to guest2WireUid (never Host's LocalPlayerId).
            byte[] spoofHostPidByGuest2 = BuildTestActorReplicate("XNpc", 2, 9002, 120, guestNpcContent, playerId: unchecked((int)hostWireUid));
            hostSession.HandleRemoteP2PFrame(guest2Peer, 2, 0, "XRpcActorReplicate", spoofHostPidByGuest2);
            byte[] hPinnedBytes = ReadNextRawPushPacketByName(fHost, "XRpcActorReplicate");
            AssertTrue(DlcFightXRpcCodec.TryInspectActorReplicate(hPinnedBytes, out var hPinnedInfo), "Host parses spoofed Guest2 XNpc");
            AssertEqual(unchecked((int)guest2WireUid), hPinnedInfo.PlayerId, "Host pins Guest2 spoofed PlayerId strictly to Guest2 WireUid");

            // 10b. Guest3 sending spoofed ControllerId=2 to Guest2 MUST be dropped; Guest3 sending PlayerId=guest2WireUid MUST be pinned to guest3WireUid.
            byte[] spoofCtrlByGuest3 = BuildTestActorReplicate("XNpc", 2, 9002, 121, guestNpcContent, playerId: (int)sharedLocalUid);
            guestSession.HandleRemoteP2PFrame(guest3Peer, 3, 0, "XRpcActorReplicate", spoofCtrlByGuest3);
            byte[] spoofPidByGuest3 = BuildTestActorReplicate("XNpc", 3, 9002, 122, BuildMinimalRepNpc(1031, camp: 1, isPlayer: true), playerId: unchecked((int)guest2WireUid));
            guestSession.HandleRemoteP2PFrame(guest3Peer, 3, 0, "XRpcActorReplicate", spoofPidByGuest3);
            byte[] gPinnedBytes = ReadNextRawPushPacketByName(fGuest, "XRpcActorReplicate");
            AssertTrue(DlcFightXRpcCodec.TryInspectActorReplicate(gPinnedBytes, out var gPinnedInfo), "Guest2 receives only non-spoofed Guest3 XNpc");
            AssertEqual(122, gPinnedInfo.ActorUuid, "Guest2 dropped Guest3 ControllerId=2 spoof (uuid 121) and delivered uuid 122");
            AssertEqual(unchecked((int)guest3WireUid), gPinnedInfo.PlayerId, "Guest2 pins Guest3 spoofed PlayerId strictly to Guest3 WireUid");

            // 11. Guest HandleRemoteP2PFrame unpacks XRpcMerger and translates inner XRpcActorReplicate PlayerId.
            byte[] mergedHostNpc = BigWorldModule.Pack((ref MessagePackWriter w) =>
            {
                w.WriteArrayHeader(1);
                w.WriteArrayHeader(1);
                w.Write("XRpcActorReplicate");
                w.WriteRaw(BuildTestActorReplicate("XNpc", 1, 9002, 123, hostNpcContent, playerId: (int)sharedLocalUid));
            });
            guestSession.HandleRemoteP2PFrame(hostPeer, 1, 0, "XRpcMerger", mergedHostNpc);
            byte[] gMergedBytes = ReadNextRawPushPacketByName(fGuest, "XRpcActorReplicate");
            AssertTrue(DlcFightXRpcCodec.TryInspectActorReplicate(gMergedBytes, out var gMergedInfo), "Guest2 unpacks XRpcMerger inner XRpcActorReplicate");
            AssertEqual(123, gMergedInfo.ActorUuid, "Unpacked merger inner uuid preserved");
            AssertEqual(unchecked((int)hostWireUid), gMergedInfo.PlayerId, "Unpacked merger inner PlayerId remapped to Host WireUid");

            // 12. Codec edge cases: huge untrusted innerCount (OOM guard), high-bit uint WireUid (> int.MaxValue),
            //     nil list entries, and trailing extra fields on XRpcActorReplicate / XRpcActorReplicateList / RpcGameplayEmojiSend.
            byte[] hugeListHeader = [0x91, 0xDD, 0x7F, 0xFF, 0xFF, 0xFF];
            AssertEqual(false, DlcFightXRpcCodec.TryRewriteXRpcPlayerIds("XRpcActorReplicateList", hugeListHeader, (_, p) => p + 1, out _),
                "Malformed huge XRpcActorReplicateList innerCount safely returns false without OOM");

            const int highBitMappedId = unchecked((int)0x9000_0001u);
            byte[] repWithTrailing = BigWorldModule.Pack((ref MessagePackWriter w) =>
            {
                w.WriteArrayHeader(11);
                w.Write("XNpc");
                w.Write(hostNpcContent);
                w.Write((byte)1);
                BigWorldXRpc.WriteInt(ref w, 9002);
                w.Write(false);
                BigWorldXRpc.WriteInt(ref w, 124);
                w.Write(0);
                w.Write(new byte[] { 0x90 });
                w.Write(1);
                BigWorldXRpc.WriteInt(ref w, 1); // 1-byte fixint growing to 5-byte int32
                w.Write(42); // trailing [10]
            });
            AssertTrue(DlcFightXRpcCodec.TryRewriteXRpcPlayerIds("XRpcActorReplicate", repWithTrailing, (_, _) => highBitMappedId, out byte[] rewrittenRep),
                "XRpcActorReplicate rewrites 1-byte fixint -> high-bit negative int32 with trailing field");
            object?[] repArr = MessagePackSerializer.Deserialize<object?[]>(rewrittenRep, Packet.InboundOptions);
            AssertEqual(11, repArr.Length, "Rewritten XRpcActorReplicate preserves trailing field count");
            AssertEqual(highBitMappedId, BigWorldXRpc.ToInt(repArr[9]), "Rewritten XRpcActorReplicate round-trips high-bit int32");
            AssertEqual(42, BigWorldXRpc.ToInt(repArr[10]), "Rewritten XRpcActorReplicate preserves trailing field value");

            byte[] listWithNilAndTrailing = BigWorldModule.Pack((ref MessagePackWriter w) =>
            {
                w.WriteArrayHeader(2);
                w.WriteArrayHeader(2);
                w.WriteNil();
                w.WriteRaw(repWithTrailing);
                w.Write(99);
            });
            AssertTrue(DlcFightXRpcCodec.TryRewriteXRpcPlayerIds("XRpcActorReplicateList", listWithNilAndTrailing, (_, _) => highBitMappedId, out byte[] rewrittenList),
                "XRpcActorReplicateList preserves nil entries and outer trailing fields");
            object?[] listArr = MessagePackSerializer.Deserialize<object?[]>(rewrittenList, Packet.InboundOptions);
            AssertEqual(2, listArr.Length, "Rewritten XRpcActorReplicateList preserves outerCount");
            AssertEqual(99, BigWorldXRpc.ToInt(listArr[1]), "Rewritten XRpcActorReplicateList preserves outer trailing value");
            object?[] innerArr = (object?[])listArr[0]!;
            AssertTrue(innerArr[0] is null, "Rewritten XRpcActorReplicateList preserves nil element");
            AssertEqual(highBitMappedId, BigWorldXRpc.ToInt(((object?[])innerArr[1]!)[9]), "Rewritten XRpcActorReplicateList rewrites non-nil element");

            byte[] emojiWithTrailing = DlcFightXRpcCodec.BuildActorAction(
                "RpcGameplayEmojiSend",
                BigWorldXRpc.Args(5, 1, 777),
                levelId: 9002,
                actorUuid: 12,
                targetControllerId: 0,
                controllerId: 2);
            AssertTrue(DlcFightXRpcCodec.TryRewriteXRpcPlayerIds("XRpcActorAction", emojiWithTrailing, (_, _) => highBitMappedId, out byte[] rewrittenEmoji),
                "RpcGameplayEmojiSend rewrites PlayerId while preserving trailing args");
            AssertTrue(DlcFightXRpcCodec.TryInspectActionEnvelope("XRpcActorAction", rewrittenEmoji, out var emojiEnv), "Rewritten emoji parses");
            AssertEqual(5, ReadArgInt(emojiEnv.Args, 0), "Rewritten emoji preserves EmojiIndex");
            AssertEqual(highBitMappedId, ReadArgInt(emojiEnv.Args, 1), "Rewritten emoji round-trips high-bit int32");
            AssertEqual(777, ReadArgInt(emojiEnv.Args, 2), "Rewritten emoji preserves trailing Content[2]");
        }
        finally
        {
            DlcFightManager.LocalMainSessionResolverOverride = null;
            P2PBridge.ResetForTests();
        }

        // 13. Same-server local co-op (WireUid == 0, distinct local UIDs): live delivery + local late-join replay.
        DlcFightManager.ResetForTests();
        P2PBridge.ResetForTests();
        DlcFightManager.EnsureInitialized();
        DlcFightManager.EnableBackgroundWrestleTick = false;
        DlcFightManager.ReadyBarrierTimeoutMsOverride = 0;

        const long localUid1 = 98_497;
        const long localUid2 = 98_498;
        var p1 = new Player { PlayerData = new PlayerData { Id = localUid1, Name = "LocalHost", Level = 80 } };
        var p2 = new Player { PlayerData = new PlayerData { Id = localUid2, Name = "LocalLateGuest", Level = 80 } };
        using var ml1 = new LoopbackSessionHarness(new Character(), p1, new Inventory(), "local-m1", true, true);
        using var fl1 = new LoopbackSessionHarness(new Character(), p1, new Inventory(), "local-f1", true, false, encrypted: false);
        using var ml2 = new LoopbackSessionHarness(new Character(), p2, new Inventory(), "local-m2", true, true);
        using var fl2 = new LoopbackSessionHarness(new Character(), p2, new Inventory(), "local-f2", true, false, encrypted: false);

        var localFight = DlcFightManager.LaunchFromRoom(new DlcRoomFightLaunchSpec
        {
            RoomId = "local-remap-room",
            FightId = "local-remap-fight",
            WorldId = 902,
            LevelId = 9002,
            SubMode = DlcRelinkModule.RoomSubModeCasual,
            Participants =
            [
                new DlcRoomFightParticipant { PlayerId = localUid1, ControllerId = 1, WireUid = 0, IsLocal = true, MainSession = ml1.Session, PlayerData = new DlcRoomPlayerData { Id = localUid1, Name = "LocalHost", Leader = true, WorldNpcData = hostNpcData } },
                new DlcRoomFightParticipant { PlayerId = localUid2, ControllerId = 2, WireUid = 0, IsLocal = true, MainSession = ml2.Session, PlayerData = new DlcRoomPlayerData { Id = localUid2, Name = "LocalLateGuest", Leader = false, WorldNpcData = guest2NpcData } },
            ],
        });
        var ln1 = ReadHarnessPush<NewJoinWorldNotify>(ml1, nameof(NewJoinWorldNotify));
        var ln2 = ReadHarnessPush<NewJoinWorldNotify>(ml2, nameof(NewJoinWorldNotify));
        SendHarnessRequest(fl1, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = ln1.WorldNo, PlayerId = (int)localUid1, Token = ln1.Token });
        Thread.Sleep(20);
        localFight.ReleaseReadyBarrier(timedOut: true);
        _ = ReadHarnessResponseBytes(fl1, nameof(JoinWorldResponse));

        // Host spawns before local Guest2 joins -> buffered as synthetic wire UID (0x4000_0001),
        // then translated back to localUid1 (matching Guest2's RepController[1].PlayerId) on local late-join replay!
        byte[] localHostRep = BuildTestActorReplicate("XNpc", 1, 9002, 130, BuildMinimalRepNpc(1051, camp: 1, isPlayer: true), playerId: (int)localUid1);
        fl1.SendClientPush("XRpcActorReplicate", localHostRep);
        Thread.Sleep(20);

        SendHarnessRequest(fl2, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = ln2.WorldNo, PlayerId = (int)localUid2, Token = ln2.Token });
        _ = ReadHarnessResponseBytes(fl2, nameof(JoinWorldResponse));
        byte[] localReplayBytes = ReadNextRawPushPacketByName(fl2, "XRpcActorReplicate");
        AssertTrue(DlcFightXRpcCodec.TryInspectActorReplicate(localReplayBytes, out var localReplayInfo), "Local late-join Guest2 receives Host XNpc replay");
        AssertEqual((int)localUid1, localReplayInfo.PlayerId, "Local late-join Guest2 sees Host distinct LocalPlayerId (98497, not synthetic wire UID)");
    }

    private static void ValidateRelinkFirstClearGuideDropGuarantees()
    {
        // Regression test for Guide 65214 (v7.0 Relink gear/imprint tutorial) softlock:
        // Chapter 1 FirstDropIds = [2001, 2013, 2038]. DropGroup 2038 (ExtractNum=3, RewardGroup=20127)
        // has 3 rows with LimitNum=1: 1000311 (ATK I Core, RewardNum=2), 1000411 (CRIT I Core, RewardNum=1),
        // and 34000006 (Gold Substrate: Consolidation, RewardNum=1).
        DlcFightManager.ResetForTests();
        DlcRoomModule.ResetAllRoomsForTests();
        P2PBridge.ResetForTests();
        DlcFightManager.EnsureInitialized();

        long[] testUids = [98_511, 98_512, 98_513];
        foreach (long uid in testUids)
        {
            CleanupRelinkFightTestPlayer(uid);
            (Player player, Inventory inv, Character ch) = CreateAndInsertRelinkFightPlayer(uid, $"GuideDrop_{uid}");
            using var main = new LoopbackSessionHarness(ch, player, inv, $"guide-drop-{uid}", true, true);
            try
            {
                // Verify non-mutating stage drop preview also honors LimitNum + multi-equip RewardNum.
                var preview = DlcFightSettlement.PreviewStageDrops(
                    playerId: uid,
                    levelId: 9002,
                    subMode: DlcRelinkModule.RoomSubModeCasual,
                    challengeRankId: 0,
                    isFirstPass: true,
                    passOrdinal: 1);
                AssertTrue(preview.Count(r => r.Type == 1 && r.Id == 1000311) >= 2, $"Preview uid={uid} has >= 2x ATK I (1000311)");
                AssertTrue(preview.Count(r => r.Type == 1 && r.Id == 1000411) >= 1, $"Preview uid={uid} has >= 1x CRIT I (1000411)");
                AssertTrue(preview.Any(r => r.Id == 34000006 && r.Count == 1), $"Preview uid={uid} has Gold Substrate: Consolidation (34000006)");

                var state = DlcRelinkModule.EnsureState(player, DlcRelinkModule.Clock(), out _);
                var npcDto = DlcRelinkModule.BuildRoomWorldNpcDto(player, state);
                var desc = new DlcFightSettleDescriptor
                {
                    FightId = $"first-clear-{uid}",
                    RoomId = $"room-{uid}",
                    WorldId = 902,
                    InitialLevelId = 9002,
                    FinalLevelId = 9002,
                    SubMode = DlcRelinkModule.RoomSubModeCasual,
                    IsWin = true,
                    SettleState = DlcFightSettlement.SettleStateNone,
                    FinishTimeSeconds = 45,
                    LocalControllerId = 1,
                    LocalCharacterId = npcDto.Character.Id,
                    LocalStyleType = npcDto.Character.StyleType,
                    LeaderDisplayPlayerId = uid,
                    ClearedLevelIds = [9002],
                    Roster =
                    [
                        new DlcFightSettleRosterEntry
                        {
                            ControllerId = 1,
                            DisplayPlayerId = uid,
                            Name = player.PlayerData.Name ?? "Tester",
                            IsLeader = true,
                            NpcData = npcDto,
                        }
                    ],
                };

                _ = DlcFightSettlement.SettleLocalPlayer(main.Session, desc, publishFinalRankingToP2P: false);

                var postState = DlcRelinkModule.EnsureState(player, DlcRelinkModule.Clock(), out _);
                var atkCores = postState.Equips.Where(e => e.TemplateId == 1000311).ToList();
                var critCores = postState.Equips.Where(e => e.TemplateId == 1000411).ToList();
                AssertTrue(atkCores.Count >= 2, $"First clear uid={uid} grants >= 2x ATK I Core (1000311), got {atkCores.Count}");
                AssertTrue(critCores.Count >= 1, $"First clear uid={uid} grants >= 1x CRIT I Core (1000411), got {critCores.Count}");
                AssertEqual(8, postState.Equips.Count, $"First clear uid={uid} grants exact 8 equips (5 from 2013 + 2x1000311 + 1x1000411)");
                AssertEqual(1, postState.RelinkItems.GetValueOrDefault(34000006), $"First clear uid={uid} grants 1x Gold Substrate: Consolidation (34000006)");
                AssertEqual(450, postState.RelinkItems.GetValueOrDefault(34000000), $"First clear uid={uid} grants 450x Basic Gear Shard (34000000)");

                // Complete Guide 65214's exact Imprint action: CRIT I absorbs 2x ATK I + Gold Substrate: Consolidation (34000006).
                if (uid == testUids[0])
                {
                    SendHarnessRequest(main, nameof(DlcRelinkEquipAbsorbRequest), 10, new DlcRelinkEquipAbsorbRequest
                    {
                        EquipUid = critCores[0].Uid,
                        AbsorbEquipList =
                        [
                            new DlcRelinkAbsorbEquipInfo { EquipUid = atkCores[0].Uid },
                            new DlcRelinkAbsorbEquipInfo { EquipUid = atkCores[1].Uid },
                        ],
                        MaterialId = 34000006,
                    });
                    var absorbResp = ReadHarnessResponse<DlcRelinkEquipAbsorbResponse>(main, nameof(DlcRelinkEquipAbsorbResponse));
                    AssertEqual(0, absorbResp.Code, "Guide 65214 Imprint (CRIT I + 2x ATK I + Gold Substrate 34000006) succeeds");
                    AssertTrue(absorbResp.NewFactorSlots is { Count: 1 } && absorbResp.NewFactorSlots[0].Attributes.Count == 2,
                        "Gold Substrate: Consolidation (34000006) guarantees a 2-trait Consolidated Trait");
                }
            }
            finally
            {
                CleanupRelinkFightTestPlayer(uid);
            }
        }
    }

    private static void ValidateRelinkHostBeforeGuestStartFightSequencing()
    {
        // Regression test for Host-before-Guest StartFightNotify sequencing:
        // Host must receive StartFightNotify first, emit XLevelProcess(1) + XGameplayFullChain + Host XNpc
        // replicates into Guest's FIFO queue, and only release Guest's ControlStartFightNotify after Host
        // sends RpcPlayerEnterLevelComplete (or after the Host lead safety timeout expires).
        const long hostUid = 98_481;
        const long guestUid = 98_482;
        const uint hostWire = 1_410_000_001u;
        const uint guestWire = 1_410_000_002u;
        const string hostPeer = "12D3KooWSeqHost";
        const string guestPeer = "12D3KooWSeqGuest";

        var hp = new Player { PlayerData = new PlayerData { Id = hostUid, Name = "SeqHost", Level = 80 } };
        var hi = new Inventory();
        var hc = new Character();
        var gp = new Player { PlayerData = new PlayerData { Id = guestUid, Name = "SeqGuest", Level = 80 } };
        var gi = new Inventory();
        var gc = new Character();

        var hostNpcData = new DlcRoomWorldNpcData { Id = 1051, Level = 80, Character = new DlcRoomCharacterBrief { Id = 1051005, StyleType = 0 } };
        var guestNpcData = new DlcRoomWorldNpcData { Id = 1052, Level = 80, Character = new DlcRoomCharacterBrief { Id = 1021005, StyleType = 0 } };

        try
        {
            // Part A: Deterministic Host-lead ordering (timeout disabled).
            DlcFightManager.ResetForTests();
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
            DlcFightManager.EnsureInitialized();
            DlcFightManager.EnableBackgroundWrestleTick = false;
            DlcFightManager.ReadyBarrierTimeoutMsOverride = 0;
            DlcFightManager.LoadingStageBarrierTimeoutMsOverride = 0;
            DlcFightSession.HostStartFightLeadTimeoutMsOverride = 0;

            using var mHost = new LoopbackSessionHarness(hc, hp, hi, "seq-m-host", true, true);
            using var fHost = new LoopbackSessionHarness(hc, hp, hi, "seq-f-host", true, false, encrypted: false);
            using var mGuest = new LoopbackSessionHarness(gc, gp, gi, "seq-m-guest", true, true);
            using var fGuest = new LoopbackSessionHarness(gc, gp, gi, "seq-f-guest", true, false, encrypted: false);

            var hostOut = new ConcurrentQueue<(byte FromCtrl, byte ToCtrl, string PacketName, byte[] RawBytes)>();
            var guestOut = new ConcurrentQueue<(byte FromCtrl, byte ToCtrl, string PacketName, byte[] RawBytes)>();
            string? guestStartJson = null;

            P2PBridge.SetConnectedForTests(true);
            P2PBridge.JoinRelinkFightOverride = (_, _, _) => true;
            P2PBridge.LeaveRelinkFightOverride = _ => true;
            P2PBridge.SendRelinkFightStartOverride = (_, _, _, json) => { guestStartJson = json; return true; };
            P2PBridge.SendRelinkFightFrameOverride = (fid, fromCtrl, toCtrl, pkt, raw) =>
            {
                if (fid == "seq-fight-host") hostOut.Enqueue((fromCtrl, toCtrl, pkt, raw));
                else if (fid == "seq-fight-guest") guestOut.Enqueue((fromCtrl, toCtrl, pkt, raw));
                return true;
            };

            P2PBridge.SetLocalIdentityForTests(hostPeer, hostWire);
            var hostSession = DlcFightManager.LaunchFromRoom(new DlcRoomFightLaunchSpec
            {
                RoomId = "seq-room",
                FightId = "seq-fight-host",
                WorldId = 902,
                LevelId = 9023,
                SubMode = DlcRelinkModule.RoomSubModeCasual,
                HostPeerId = hostPeer,
                Participants =
                [
                    new DlcRoomFightParticipant { PlayerId = hostUid, WireUid = hostWire, ControllerId = 1, PeerId = hostPeer, IsLocal = true, MainSession = mHost.Session, PlayerData = new DlcRoomPlayerData { Id = hostUid, Name = "SeqHost", Leader = true, WorldNpcData = hostNpcData } },
                    new DlcRoomFightParticipant { PlayerId = guestUid, WireUid = guestWire, ControllerId = 2, PeerId = guestPeer, IsLocal = false, PlayerData = new DlcRoomPlayerData { Id = guestUid, Name = "SeqGuest", Leader = false, WorldNpcData = guestNpcData } },
                ]
            });

            P2PBridge.SetLocalIdentityForTests(guestPeer, guestWire);
            DlcFightManager.LocalMainSessionResolverOverride = id => id == guestUid || id == guestWire ? mGuest.Session : null;
            DlcFightManager.OnRemoteFightStartReceived(hostPeer, hostWire, "seq-room", "seq-fight-guest", guestStartJson!.Replace("\"seq-fight-host\"", "\"seq-fight-guest\""));
            var guestSession = DlcFightManager.GetFightById("seq-fight-guest")!;

            var nHost = ReadHarnessPush<NewJoinWorldNotify>(mHost, nameof(NewJoinWorldNotify));
            var nGuest = ReadHarnessPush<NewJoinWorldNotify>(mGuest, nameof(NewJoinWorldNotify));
            SendHarnessRequest(fHost, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = nHost.WorldNo, PlayerId = hostUid, Token = nHost.Token });
            SendHarnessRequest(fGuest, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = nGuest.WorldNo, PlayerId = guestUid, Token = nGuest.Token });

            void Pump()
            {
                while (guestOut.TryDequeue(out var gf))
                {
                    if (gf.ToCtrl == 0 || gf.ToCtrl == 1)
                        hostSession.HandleRemoteP2PFrame(guestPeer, gf.FromCtrl, gf.ToCtrl, gf.PacketName, gf.RawBytes);
                }
                while (hostOut.TryDequeue(out var hf))
                {
                    if (hf.ToCtrl == 0 || hf.ToCtrl == 2)
                        guestSession.HandleRemoteP2PFrame(hostPeer, hf.FromCtrl, hf.ToCtrl, hf.PacketName, hf.RawBytes);
                }
            }

            for (int spin = 0; spin < 50 && guestOut.IsEmpty; spin++) Thread.Sleep(10);
            Pump();
            for (int spin = 0; spin < 50 && hostOut.IsEmpty; spin++) Thread.Sleep(10);
            Pump();
            _ = ReadHarnessResponseBytes(fHost, nameof(JoinWorldResponse));
            _ = ReadHarnessResponseBytes(fGuest, nameof(JoinWorldResponse));

            // Both complete loading -> ONLY Host gets StartFightNotify; Guest stays held!
            SendHarnessRequest(fHost, nameof(LoadCompleteRequest), 2, new LoadCompleteRequest());
            AssertEqual(0, ReadHarnessResponse<LoadCompleteResponse>(fHost, nameof(LoadCompleteResponse)).Code, "Seq Host LoadCompleteResponse");
            SendHarnessRequest(fGuest, nameof(LoadCompleteRequest), 2, new LoadCompleteRequest());
            AssertEqual(0, ReadHarnessResponse<LoadCompleteResponse>(fGuest, nameof(LoadCompleteResponse)).Code, "Seq Guest LoadCompleteResponse");
            for (int spin = 0; spin < 50 && guestOut.IsEmpty; spin++) Thread.Sleep(10);
            Pump();

            AssertEqual(0, ReadHarnessPush<StartFightNotify>(fHost, nameof(StartFightNotify)).Code, "Seq Host receives StartFightNotify immediately");
            AssertTrue(hostOut.IsEmpty, "Seq Host holds Guest ControlStartFightNotify while Host runs OnEnterLevel");

            // Heartbeat fence proves Guest fight socket has NOT received StartFightNotify prematurely.
            SendHarnessRequest(fGuest, nameof(FightHeartbeatRequest), 50, new FightHeartbeatRequest());
            Packet fence = fGuest.ReadPacket("seq-guest-held-fence");
            AssertEqual(Packet.ContentType.Response, fence.Type, "Seq Guest receives heartbeat with no premature StartFightNotify");

            // Host runs OnEnterLevel: replicates XLevelProcess(1), XGameplayFullChain(33), Host XNpc(337), then RpcPlayerEnterLevelComplete.
            byte[] levelProcRep = BuildTestActorReplicate("XLevelProcess", 1, 9023, 1, [], playerId: 0);
            byte[] fullChainRep = BuildTestActorReplicate("XGameplayFullChain", 1, 9023, 33, [], playerId: 0);
            byte[] hostNpcRep = BuildTestActorReplicate("XNpc", 1, 9023, 337, BuildMinimalRepNpc(1051, camp: 1, isPlayer: true), playerId: (int)hostUid);
            fHost.SendClientPush("XRpcActorReplicate", levelProcRep);
            fHost.SendClientPush("XRpcActorReplicate", fullChainRep);
            fHost.SendClientPush("XRpcActorReplicate", hostNpcRep);
            fHost.SendClientPush("XRpcCommon", DlcFightXRpcCodec.BuildCommon("RpcPlayerEnterLevelComplete", BigWorldXRpc.Args((int)hostUid), 0, 15, 1));
            // Heartbeat fence guarantees all 4 Host pushes (and ControlStartFightNotify) finished enqueuing into hostOut.
            SendHarnessRequest(fHost, nameof(FightHeartbeatRequest), 51, new FightHeartbeatRequest());
            while (fHost.ReadPacket("seq-host-enter-fence").Type != Packet.ContentType.Response) { }

            // Inspect exact P2P emission order from Host: all 3 replicates MUST precede ControlStartFightNotify.
            int idxLevelProc = -1, idxFullChain = -1, idxHostNpc = -1, idxStartFight = -1;
            int seqIdx = 0;
            while (hostOut.TryDequeue(out var hf))
            {
                if (hf.PacketName == "XRpcActorReplicate" && DlcFightXRpcCodec.TryInspectActorReplicate(hf.RawBytes, out var info))
                {
                    if (info.ActorTypeName == "XLevelProcess" && info.ActorUuid == 1) idxLevelProc = seqIdx;
                    else if (info.ActorTypeName == "XGameplayFullChain" && info.ActorUuid == 33) idxFullChain = seqIdx;
                    else if (info.ActorTypeName == "XNpc" && info.ActorUuid == 337) idxHostNpc = seqIdx;
                }
                else if (hf.PacketName == DlcFightSession.ControlStartFightNotify)
                {
                    idxStartFight = seqIdx;
                }
                seqIdx++;
                if (hf.ToCtrl == 0 || hf.ToCtrl == 2)
                    guestSession.HandleRemoteP2PFrame(hostPeer, hf.FromCtrl, hf.ToCtrl, hf.PacketName, hf.RawBytes);
            }

            AssertTrue(idxLevelProc >= 0 && idxFullChain > idxLevelProc && idxHostNpc > idxFullChain,
                "Host emitted XLevelProcess, XGameplayFullChain, and Host XNpc replicates in order");
            AssertTrue(idxStartFight > idxHostNpc,
                "Host emitted ControlStartFightNotify strictly AFTER all OnEnterLevel actor replicates");

            // Drain Guest's fight socket until StartFightNotify: all 3 replicates MUST arrive ahead of StartFightNotify!
            bool guestSawLevelProc = false, guestSawFullChain = false, guestSawHostNpc = false;
            while (true)
            {
                var (pktName, pktBytes) = ReadNextRawPushPacket(fGuest);
                if (pktName == "XRpcActorReplicate" && DlcFightXRpcCodec.TryInspectActorReplicate(pktBytes, out var gInfo))
                {
                    if (gInfo.ActorTypeName == "XLevelProcess" && gInfo.ActorUuid == 1) guestSawLevelProc = true;
                    else if (gInfo.ActorTypeName == "XGameplayFullChain" && gInfo.ActorUuid == 33) guestSawFullChain = true;
                    else if (gInfo.ActorTypeName == "XNpc" && gInfo.ActorUuid == 337) guestSawHostNpc = true;
                }
                else if (pktName == nameof(StartFightNotify))
                {
                    AssertEqual(0, MessagePackSerializer.Deserialize<StartFightNotify>(pktBytes, Packet.PlaintextInboundOptions).Code,
                        "Seq Guest StartFightNotify Code=0");
                    break;
                }
            }
            AssertTrue(guestSawLevelProc && guestSawFullChain && guestSawHostNpc,
                "Guest received XLevelProcess, XGameplayFullChain, and Host XNpc strictly BEFORE StartFightNotify");

            // Part B: Safety timeout fallback (Host never sends RpcPlayerEnterLevelComplete -> Guest unblocks after 60ms).
            DlcFightManager.ResetForTests();
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
            DlcFightManager.EnsureInitialized();
            DlcFightManager.EnableBackgroundWrestleTick = false;
            DlcFightManager.ReadyBarrierTimeoutMsOverride = 0;
            DlcFightManager.LoadingStageBarrierTimeoutMsOverride = 0;
            DlcFightSession.HostStartFightLeadTimeoutMsOverride = 60;

            using var mHost2 = new LoopbackSessionHarness(hc, hp, hi, "seq2-m-host", true, true);
            using var fHost2 = new LoopbackSessionHarness(hc, hp, hi, "seq2-f-host", true, false, encrypted: false);
            using var mGuest2 = new LoopbackSessionHarness(gc, gp, gi, "seq2-m-guest", true, true);
            using var fGuest2 = new LoopbackSessionHarness(gc, gp, gi, "seq2-f-guest", true, false, encrypted: false);

            var hostOut2 = new ConcurrentQueue<(byte FromCtrl, byte ToCtrl, string PacketName, byte[] RawBytes)>();
            var guestOut2 = new ConcurrentQueue<(byte FromCtrl, byte ToCtrl, string PacketName, byte[] RawBytes)>();
            string? guestStartJson2 = null;

            P2PBridge.SetConnectedForTests(true);
            P2PBridge.JoinRelinkFightOverride = (_, _, _) => true;
            P2PBridge.LeaveRelinkFightOverride = _ => true;
            P2PBridge.SendRelinkFightStartOverride = (_, _, _, json) => { guestStartJson2 = json; return true; };
            P2PBridge.SendRelinkFightFrameOverride = (fid, fromCtrl, toCtrl, pkt, raw) =>
            {
                if (fid == "seq2-fight-host") hostOut2.Enqueue((fromCtrl, toCtrl, pkt, raw));
                else if (fid == "seq2-fight-guest") guestOut2.Enqueue((fromCtrl, toCtrl, pkt, raw));
                return true;
            };

            P2PBridge.SetLocalIdentityForTests(hostPeer, hostWire);
            var hostSession2 = DlcFightManager.LaunchFromRoom(new DlcRoomFightLaunchSpec
            {
                RoomId = "seq2-room",
                FightId = "seq2-fight-host",
                WorldId = 902,
                LevelId = 9023,
                SubMode = DlcRelinkModule.RoomSubModeCasual,
                HostPeerId = hostPeer,
                Participants =
                [
                    new DlcRoomFightParticipant { PlayerId = hostUid, WireUid = hostWire, ControllerId = 1, PeerId = hostPeer, IsLocal = true, MainSession = mHost2.Session, PlayerData = new DlcRoomPlayerData { Id = hostUid, Name = "SeqHost", Leader = true, WorldNpcData = hostNpcData } },
                    new DlcRoomFightParticipant { PlayerId = guestUid, WireUid = guestWire, ControllerId = 2, PeerId = guestPeer, IsLocal = false, PlayerData = new DlcRoomPlayerData { Id = guestUid, Name = "SeqGuest", Leader = false, WorldNpcData = guestNpcData } },
                ]
            });

            P2PBridge.SetLocalIdentityForTests(guestPeer, guestWire);
            DlcFightManager.LocalMainSessionResolverOverride = id => id == guestUid || id == guestWire ? mGuest2.Session : null;
            DlcFightManager.OnRemoteFightStartReceived(hostPeer, hostWire, "seq2-room", "seq2-fight-guest", guestStartJson2!.Replace("\"seq2-fight-host\"", "\"seq2-fight-guest\""));
            var guestSession2 = DlcFightManager.GetFightById("seq2-fight-guest")!;

            var nHost2 = ReadHarnessPush<NewJoinWorldNotify>(mHost2, nameof(NewJoinWorldNotify));
            var nGuest2 = ReadHarnessPush<NewJoinWorldNotify>(mGuest2, nameof(NewJoinWorldNotify));
            SendHarnessRequest(fHost2, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = nHost2.WorldNo, PlayerId = hostUid, Token = nHost2.Token });
            SendHarnessRequest(fGuest2, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = nGuest2.WorldNo, PlayerId = guestUid, Token = nGuest2.Token });

            void Pump2()
            {
                while (guestOut2.TryDequeue(out var gf))
                    if (gf.ToCtrl == 0 || gf.ToCtrl == 1)
                        hostSession2.HandleRemoteP2PFrame(guestPeer, gf.FromCtrl, gf.ToCtrl, gf.PacketName, gf.RawBytes);
                while (hostOut2.TryDequeue(out var hf))
                    if (hf.ToCtrl == 0 || hf.ToCtrl == 2)
                        guestSession2.HandleRemoteP2PFrame(hostPeer, hf.FromCtrl, hf.ToCtrl, hf.PacketName, hf.RawBytes);
            }

            for (int spin = 0; spin < 50 && guestOut2.IsEmpty; spin++) Thread.Sleep(10);
            Pump2();
            for (int spin = 0; spin < 50 && hostOut2.IsEmpty; spin++) Thread.Sleep(10);
            Pump2();
            _ = ReadHarnessResponseBytes(fHost2, nameof(JoinWorldResponse));
            _ = ReadHarnessResponseBytes(fGuest2, nameof(JoinWorldResponse));

            SendHarnessRequest(fHost2, nameof(LoadCompleteRequest), 2, new LoadCompleteRequest());
            _ = ReadHarnessResponse<LoadCompleteResponse>(fHost2, nameof(LoadCompleteResponse));
            SendHarnessRequest(fGuest2, nameof(LoadCompleteRequest), 2, new LoadCompleteRequest());
            _ = ReadHarnessResponse<LoadCompleteResponse>(fGuest2, nameof(LoadCompleteResponse));
            for (int spin = 0; spin < 50 && guestOut2.IsEmpty; spin++) Thread.Sleep(10);
            Pump2();

            AssertEqual(0, ReadHarnessPush<StartFightNotify>(fHost2, nameof(StartFightNotify)).Code, "Timeout fallback: Host receives StartFightNotify first");

            // Host intentionally never sends RpcPlayerEnterLevelComplete -> wait for 60ms safety timer.
            bool fallbackReleased = false;
            for (int spin = 0; spin < 40 && !fallbackReleased; spin++)
            {
                Thread.Sleep(25);
                while (hostOut2.TryDequeue(out var hf))
                {
                    if (hf.PacketName == DlcFightSession.ControlStartFightNotify && hf.ToCtrl == 2)
                        fallbackReleased = true;
                    if (hf.ToCtrl == 0 || hf.ToCtrl == 2)
                        guestSession2.HandleRemoteP2PFrame(hostPeer, hf.FromCtrl, hf.ToCtrl, hf.PacketName, hf.RawBytes);
                }
            }
            AssertTrue(fallbackReleased, "Host StartFight lead safety timeout releases Guest ControlStartFightNotify");
            AssertEqual(0, ReadHarnessPush<StartFightNotify>(fGuest2, nameof(StartFightNotify)).Code, "Timeout fallback: Guest receives StartFightNotify");
        }
        finally
        {
            DlcFightSession.HostStartFightLeadTimeoutMsOverride = null;
            DlcFightManager.ResetForTests();
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
        }
    }

    private static void ValidateRelinkCoopDamageMeterRelayWithoutDoubleCounting()
    {
        // Regression test verifying 7.0 native damage-meter relay contract:
        // Host emits RpcDamageNotify + XRpcNpcOnAfterDamage when Guest hits Host-owned Boss;
        // Host relays both without synthesizing a duplicate RpcNpcFightInfoRecorderCompCauseDamage
        // (Guest client already handles RpcDamageNotify -> OnNpcDamaged -> RecoverCauseDamage),
        // and Guest's RpcNpcFightInfoRecorderCompCauseDamage / CauseBreakValue / CauseCure relay bit-identically to Host.
        const long hostUid = 98_483;
        const long guestUid = 98_484;
        const uint hostWire = 1_410_000_003u;
        const uint guestWire = 1_410_000_004u;
        const string hostPeer = "12D3KooWDpsHost";
        const string guestPeer = "12D3KooWDpsGuest";

        var hp = new Player { PlayerData = new PlayerData { Id = hostUid, Name = "DpsHost", Level = 80 } };
        var hi = new Inventory();
        var hc = new Character();
        var gp = new Player { PlayerData = new PlayerData { Id = guestUid, Name = "DpsGuest", Level = 80 } };
        var gi = new Inventory();
        var gc = new Character();

        var hostNpcData = new DlcRoomWorldNpcData { Id = 1051, Level = 80, Character = new DlcRoomCharacterBrief { Id = 1051005, StyleType = 0 } };
        var guestNpcData = new DlcRoomWorldNpcData { Id = 1052, Level = 80, Character = new DlcRoomCharacterBrief { Id = 1021005, StyleType = 0 } };

        try
        {
            DlcFightManager.ResetForTests();
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
            DlcFightManager.EnsureInitialized();
            DlcFightManager.EnableBackgroundWrestleTick = false;
            DlcFightManager.ReadyBarrierTimeoutMsOverride = 0;
            DlcFightManager.LoadingStageBarrierTimeoutMsOverride = 0;

            using var mHost = new LoopbackSessionHarness(hc, hp, hi, "dps-m-host", true, true);
            using var fHost = new LoopbackSessionHarness(hc, hp, hi, "dps-f-host", true, false, encrypted: false);
            using var mGuest = new LoopbackSessionHarness(gc, gp, gi, "dps-m-guest", true, true);
            using var fGuest = new LoopbackSessionHarness(gc, gp, gi, "dps-f-guest", true, false, encrypted: false);

            var hostOut = new ConcurrentQueue<(byte FromCtrl, byte ToCtrl, string PacketName, byte[] RawBytes)>();
            var guestOut = new ConcurrentQueue<(byte FromCtrl, byte ToCtrl, string PacketName, byte[] RawBytes)>();
            string? guestStartJson = null;

            P2PBridge.SetConnectedForTests(true);
            P2PBridge.JoinRelinkFightOverride = (_, _, _) => true;
            P2PBridge.LeaveRelinkFightOverride = _ => true;
            P2PBridge.SendRelinkFightStartOverride = (_, _, _, json) => { guestStartJson = json; return true; };
            P2PBridge.SendRelinkFightFrameOverride = (fid, fromCtrl, toCtrl, pkt, raw) =>
            {
                if (fid == "dps-fight-host") hostOut.Enqueue((fromCtrl, toCtrl, pkt, raw));
                else if (fid == "dps-fight-guest") guestOut.Enqueue((fromCtrl, toCtrl, pkt, raw));
                return true;
            };

            P2PBridge.SetLocalIdentityForTests(hostPeer, hostWire);
            var hostSession = DlcFightManager.LaunchFromRoom(new DlcRoomFightLaunchSpec
            {
                RoomId = "dps-room",
                FightId = "dps-fight-host",
                WorldId = 902,
                LevelId = 9023,
                SubMode = DlcRelinkModule.RoomSubModeCasual,
                HostPeerId = hostPeer,
                Participants =
                [
                    new DlcRoomFightParticipant { PlayerId = hostUid, WireUid = hostWire, ControllerId = 1, PeerId = hostPeer, IsLocal = true, MainSession = mHost.Session, PlayerData = new DlcRoomPlayerData { Id = hostUid, Name = "DpsHost", Leader = true, WorldNpcData = hostNpcData } },
                    new DlcRoomFightParticipant { PlayerId = guestUid, WireUid = guestWire, ControllerId = 2, PeerId = guestPeer, IsLocal = false, PlayerData = new DlcRoomPlayerData { Id = guestUid, Name = "DpsGuest", Leader = false, WorldNpcData = guestNpcData } },
                ]
            });

            P2PBridge.SetLocalIdentityForTests(guestPeer, guestWire);
            DlcFightManager.LocalMainSessionResolverOverride = id => id == guestUid || id == guestWire ? mGuest.Session : null;
            DlcFightManager.OnRemoteFightStartReceived(hostPeer, hostWire, "dps-room", "dps-fight-guest", guestStartJson!.Replace("\"dps-fight-host\"", "\"dps-fight-guest\""));
            var guestSession = DlcFightManager.GetFightById("dps-fight-guest")!;

            var nHost = ReadHarnessPush<NewJoinWorldNotify>(mHost, nameof(NewJoinWorldNotify));
            var nGuest = ReadHarnessPush<NewJoinWorldNotify>(mGuest, nameof(NewJoinWorldNotify));
            SendHarnessRequest(fHost, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = nHost.WorldNo, PlayerId = hostUid, Token = nHost.Token });
            SendHarnessRequest(fGuest, nameof(JoinWorldRequest), 1, new JoinWorldRequest { WorldNo = nGuest.WorldNo, PlayerId = guestUid, Token = nGuest.Token });
            Thread.Sleep(20);
            hostSession.ReleaseReadyBarrier(timedOut: true);
            guestSession.ReleaseReadyBarrier(timedOut: false);
            _ = ReadHarnessResponseBytes(fHost, nameof(JoinWorldResponse));
            _ = ReadHarnessResponseBytes(fGuest, nameof(JoinWorldResponse));
            while (hostOut.TryDequeue(out _)) { }
            while (guestOut.TryDequeue(out _)) { }

            // Register Guest player XNpc (uuid=402) and Host Boss (uuid=289).
            byte[] guestNpcRep = BuildTestActorReplicate("XNpc", 2, 9023, 402, BuildMinimalRepNpc(1052, camp: 1, isPlayer: true), playerId: (int)guestUid);
            fGuest.SendClientPush("XRpcActorReplicate", guestNpcRep);
            for (int spin = 0; spin < 50 && guestOut.IsEmpty; spin++) Thread.Sleep(10);
            while (guestOut.TryDequeue(out var gf))
                hostSession.HandleRemoteP2PFrame(guestPeer, gf.FromCtrl, gf.ToCtrl, gf.PacketName, gf.RawBytes);
            // Drain Host's replicated guest XNpc + attrib pushes.
            SendHarnessRequest(fHost, nameof(FightHeartbeatRequest), 60, new FightHeartbeatRequest());
            while (fHost.ReadPacket("dps-host-drain").Type != Packet.ContentType.Response) { }
            while (hostOut.TryDequeue(out _)) { }

            // 1. Host emits XRpcNpcOnAfterDamage (to Guest Ctrl 2) + RpcDamageNotify (broadcast) for Guest hit on Boss (12345 dmg).
            byte[] afterDamageArgs = BigWorldXRpc.Args(402, 289, -1, 1001, 1, 12345, 0, 0, 1, true);
            byte[] afterDamagePkt = DlcFightXRpcCodec.BuildActorAction("XRpcNpcOnAfterDamage", afterDamageArgs, 9023, 402, targetControllerId: 2, controllerId: 1);
            byte[] damageNotifyArgs = BigWorldXRpc.Args(9023, 402, 289, 0, 12345, 1, 1, 0, 0, true);
            byte[] damageNotifyPkt = DlcFightXRpcCodec.BuildCommon("RpcDamageNotify", damageNotifyArgs, 9023, targetControllerId: 0, controllerId: 1);
            fHost.SendClientPush("XRpcActorAction", afterDamagePkt);
            fHost.SendClientPush("XRpcCommon", damageNotifyPkt);
            for (int spin = 0; spin < 50 && hostOut.Count < 2; spin++) Thread.Sleep(10);

            // Verify Host did NOT synthesize a duplicate RpcNpcFightInfoRecorderCompCauseDamage locally or on P2P!
            SendHarnessRequest(fHost, nameof(FightHeartbeatRequest), 61, new FightHeartbeatRequest());
            Packet hostNoDupFence = fHost.ReadPacket("dps-host-nodup");
            AssertEqual(Packet.ContentType.Response, hostNoDupFence.Type, "Host does not synthesize duplicate CauseDamage on XRpcNpcOnAfterDamage");

            bool guestGotAfterDmg = false, guestGotDmgNotify = false;
            while (hostOut.TryDequeue(out var hf))
            {
                if (hf.PacketName == "XRpcComponentAction"
                    && DlcFightXRpcCodec.TryInspectActionEnvelope(hf.PacketName, hf.RawBytes, out var synthEnv)
                    && synthEnv.RpcName == "RpcNpcFightInfoRecorderCompCauseDamage")
                {
                    throw new InvalidDataException("Host must not synthesize duplicate RpcNpcFightInfoRecorderCompCauseDamage");
                }
                guestSession.HandleRemoteP2PFrame(hostPeer, hf.FromCtrl, hf.ToCtrl, hf.PacketName, hf.RawBytes);
            }
            var (gPkt1, gRaw1) = ReadNextRawPushPacket(fGuest);
            var (gPkt2, gRaw2) = ReadNextRawPushPacket(fGuest);
            if (gPkt1 == "XRpcActorAction" && gRaw1.SequenceEqual(afterDamagePkt)) guestGotAfterDmg = true;
            if (gPkt2 == "XRpcCommon" && gRaw2.SequenceEqual(damageNotifyPkt)) guestGotDmgNotify = true;
            AssertTrue(guestGotAfterDmg && guestGotDmgNotify, "Guest receives both XRpcNpcOnAfterDamage and RpcDamageNotify bit-identically");

            // 2. Guest client emits native RpcNpcFightInfoRecorderCompCauseDamage (two distinct hits), CauseBreakValue, and CauseCure -> relay bit-identically to Host.
            byte[] causeDmg1 = DlcFightXRpcCodec.BuildComponentAction("RpcNpcFightInfoRecorderCompCauseDamage", BigWorldXRpc.Args(12345, 12.5f), 9023, 402, targetControllerId: 0, controllerId: 2);
            byte[] causeDmg2 = DlcFightXRpcCodec.BuildComponentAction("RpcNpcFightInfoRecorderCompCauseDamage", BigWorldXRpc.Args(6789, 15.25f), 9023, 402, targetControllerId: 0, controllerId: 2);
            byte[] causeBreak = DlcFightXRpcCodec.BuildComponentAction("RpcNpcFightInfoRecorderCompCauseBreakValue", BigWorldXRpc.Args(420), 9023, 402, targetControllerId: 0, controllerId: 2);
            byte[] causeCure = DlcFightXRpcCodec.BuildComponentAction("RpcNpcFightInfoRecorderCompCauseCure", BigWorldXRpc.Args(1500), 9023, 402, targetControllerId: 0, controllerId: 2);

            fGuest.SendClientPush("XRpcComponentAction", causeDmg1);
            fGuest.SendClientPush("XRpcComponentAction", causeDmg2);
            fGuest.SendClientPush("XRpcComponentAction", causeBreak);
            fGuest.SendClientPush("XRpcComponentAction", causeCure);
            for (int spin = 0; spin < 50 && guestOut.Count < 4; spin++) Thread.Sleep(10);

            int relayedCount = 0;
            while (guestOut.TryDequeue(out var gf))
            {
                AssertEqual((byte)0, gf.ToCtrl, "Guest FightInfoRecorder component action broadcasts (toCtrl=0)");
                hostSession.HandleRemoteP2PFrame(guestPeer, gf.FromCtrl, gf.ToCtrl, gf.PacketName, gf.RawBytes);
                relayedCount++;
            }
            AssertEqual(4, relayedCount, "All 4 Guest FightInfoRecorder component actions relayed via P2P");

            var (hPkt1, hRaw1) = ReadNextRawPushPacket(fHost);
            var (hPkt2, hRaw2) = ReadNextRawPushPacket(fHost);
            var (hPkt3, hRaw3) = ReadNextRawPushPacket(fHost);
            var (hPkt4, hRaw4) = ReadNextRawPushPacket(fHost);
            AssertTrue(hPkt1 == "XRpcComponentAction" && hRaw1.SequenceEqual(causeDmg1), "Host receives Guest CauseDamage #1 (12345) bit-identical");
            AssertTrue(hPkt2 == "XRpcComponentAction" && hRaw2.SequenceEqual(causeDmg2), "Host receives Guest CauseDamage #2 (6789) bit-identical");
            AssertTrue(hPkt3 == "XRpcComponentAction" && hRaw3.SequenceEqual(causeBreak), "Host receives Guest CauseBreakValue (420) bit-identical");
            AssertTrue(hPkt4 == "XRpcComponentAction" && hRaw4.SequenceEqual(causeCure), "Host receives Guest CauseCure (1500) bit-identical");
        }
        finally
        {
            DlcFightManager.ResetForTests();
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
        }
    }

    private static FilterDefinition<DlcRelinkFinalRankingEntry> BuildRelinkFightTestFinalRankingFilter(params long[] testPlayerIds) =>
        Builders<DlcRelinkFinalRankingEntry>.Filter.And(
            Builders<DlcRelinkFinalRankingEntry>.Filter.Eq(e => e.ActivityId, 2),
            Builders<DlcRelinkFinalRankingEntry>.Filter.ElemMatch(
                e => e.PlayerInfos,
                Builders<DlcRelinkRankPlayerRecord>.Filter.In(p => p.PlayerId, testPlayerIds)));

    private static void DeleteRelinkFightTestFinalRankingEntries(params long[] testPlayerIds)
    {
        if (testPlayerIds is null || testPlayerIds.Length == 0)
            return;
        DlcRelinkFinalRankingEntry.Collection.DeleteMany(BuildRelinkFightTestFinalRankingFilter(testPlayerIds));
    }

    private static void ValidateRelinkPotentialAndFactorBornMagics()
    {
        // 1. Potential skills (DlcRelinkTalent EffectType == 2) & state filtering across two distinct characters.
        var biancaNpc = new DlcRoomWorldNpcData
        {
            Id = 1054,
            Level = 60,
            Character = new DlcRoomCharacterBrief { Id = 1041005, StyleType = 1 },
            TalentTreeData = new DlcRelinkTalentTreeData
            {
                TreeId = 7,
                Talents = new Dictionary<int, DlcRelinkTalentData>
                {
                    [7001] = new() { TalentId = 7001, Level = 5, State = DlcRelinkModule.TalentStateActive },    // EffectType=1 (attribute) -> excluded
                    [7009] = new() { TalentId = 7009, Level = 1, State = DlcRelinkModule.TalentStateActive },    // -> 10549903:1
                    [7010] = new() { TalentId = 7010, Level = 3, State = DlcRelinkModule.TalentStateActive },    // -> 10549904:3
                    [7011] = new() { TalentId = 7011, Level = 2, State = DlcRelinkModule.TalentStateSuspended }, // suspended -> excluded
                    [7012] = new() { TalentId = 7012, Level = 1, State = DlcRelinkModule.TalentStateActive },    // -> 10549906:1
                    [7015] = new() { TalentId = 7015, Level = 1, State = DlcRelinkModule.TalentStateActive },    // -> 10549909:1
                    [7016] = new() { TalentId = 7016, Level = 1, State = DlcRelinkModule.TalentStateInactive },  // inactive -> excluded
                }
            }
        };

        var biancaMagics = DlcFightRelinkAttribs.ComputeBornMagicLevels(biancaNpc);
        AssertEqual(4, biancaMagics.Count, "Bianca active EffectType=2 talents emit exactly 4 born magics");
        AssertEqual(1, biancaMagics[10549903], "Bianca 7009 lv1 -> 10549903:1");
        AssertEqual(3, biancaMagics[10549904], "Bianca 7010 lv3 -> 10549904:3");
        AssertEqual(1, biancaMagics[10549906], "Bianca 7012 lv1 -> 10549906:1");
        AssertEqual(1, biancaMagics[10549909], "Bianca 7015 lv1 -> 10549909:1");
        AssertTrue(!biancaMagics.ContainsKey(10549905), "Suspended talent 7011 must not emit born magic");
        AssertTrue(!biancaMagics.ContainsKey(10549910), "Inactive talent 7016 must not emit born magic");

        var luciaNpc = new DlcRoomWorldNpcData
        {
            Id = 1051,
            Level = 60,
            Character = new DlcRoomCharacterBrief { Id = 1021005, StyleType = 1 },
            TalentTreeData = new DlcRelinkTalentTreeData
            {
                TreeId = 1,
                Talents = new Dictionary<int, DlcRelinkTalentData>
                {
                    [1003] = new() { TalentId = 1003, Level = 1, State = DlcRelinkModule.TalentStateActive }, // -> 10519401:1
                    [1004] = new() { TalentId = 1004, Level = 4, State = DlcRelinkModule.TalentStateActive }, // -> 10519402:4
                    [1005] = new() { TalentId = 1005, Level = 2, State = DlcRelinkModule.TalentStateActive }, // -> 10519403:2
                }
            }
        };

        var luciaMagics = DlcFightRelinkAttribs.ComputeBornMagicLevels(luciaNpc);
        AssertEqual(3, luciaMagics.Count, "Lucia active EffectType=2 talents emit exactly 3 born magics");
        AssertEqual(1, luciaMagics[10519401], "Lucia 1003 lv1 -> 10519401:1");
        AssertEqual(4, luciaMagics[10519402], "Lucia 1004 lv4 -> 10519402:4");
        AssertEqual(2, luciaMagics[10519403], "Lucia 1005 lv2 -> 10519403:2");

        // 2. Equipment magic factors (DlcRelinkFactor Type == 1): stacking, MaxLevel clamp, SecondFactors, exclusions.
        var factorNpc = new DlcRoomWorldNpcData
        {
            Id = 1054,
            Level = 60,
            Character = new DlcRoomCharacterBrief { Id = 1041005, StyleType = 1 },
            RelinkEquips = new Dictionary<int, DlcRelinkEquipData>
            {
                [1] = new()
                {
                    Uid = 1,
                    MainFactors =
                    [
                        new DlcRelinkEquipAttribute { FactorId = 10019, Level = 10, IsActive = true },  // sum -> 22
                        new DlcRelinkEquipAttribute { FactorId = 10031, Level = 10, IsActive = true },  // sum 20 -> clamp 15
                        new DlcRelinkEquipAttribute { FactorId = 10001, Level = 10, IsActive = true },  // Type=2 attribute -> excluded
                    ],
                    AttributeSlots = new Dictionary<int, DlcRelinkEquipAttributeSlot>
                    {
                        [1] = new()
                        {
                            Attributes =
                            [
                                new DlcRelinkEquipAttribute
                                {
                                    FactorId = 10019,
                                    Level = 8,
                                    IsActive = true,
                                    SecondFactors =
                                    [
                                        new DlcRelinkEquipAttribute { FactorId = 10020, Level = 0, IsActive = true },  // inherits parent lv 8 -> 8060001:8
                                        new DlcRelinkEquipAttribute { FactorId = 10020, Level = 5, IsActive = false }, // inactive -> ignored
                                    ]
                                },
                                new DlcRelinkEquipAttribute { FactorId = 10019, Level = 4, IsActive = true },  // 10 + 8 + 4 = 22
                                new DlcRelinkEquipAttribute { FactorId = 10031, Level = 10, IsActive = true }, // 10 + 10 = 20 -> clamp 15
                                new DlcRelinkEquipAttribute { FactorId = 10020, Level = 9, IsActive = false }, // inactive -> ignored
                            ]
                        }
                    }
                }
            }
        };

        var factorMagics = DlcFightRelinkAttribs.ComputeBornMagicLevels(factorNpc);
        AssertEqual(3, factorMagics.Count, "Active Type=1 factors emit 3 born magics (excluding Type=2 and inactive)");
        AssertEqual(22, factorMagics[8060059], "Factor 10019 stacks 10+8+4 -> 8060059:22");
        AssertEqual(15, factorMagics[8060055], "Factor 10031 clamps 10+10 to MaxLevel 15 -> 8060055:15");
        AssertEqual(8, factorMagics[8060001], "Active SecondFactor 10020 inherits parent level 8 -> 8060001:8");

        // 3. Online snapshot parity (JoinWorldResponse.WorldData & FightSerializeData RepFight[5].WorldData),
        //    including compacted Guest fallback (MagicId2Level preserved when equips/talents stripped) and no stale leak.
        DlcFightManager.ResetForTests();
        DlcRoomModule.ResetAllRoomsForTests();
        P2PBridge.ResetForTests();
        DlcFightManager.EnsureInitialized();

        const long hostUid = 98_591;
        const long guestUid = 98_592;
        CleanupRelinkFightTestPlayer(hostUid);
        CleanupRelinkFightTestPlayer(guestUid);
        try
        {
            // Simulated compacted remote guest payload: equips/talents stripped, precomputed MagicId2Level retained.
            var compactedGuestNpc = new DlcRoomWorldNpcData
            {
                Id = 1051,
                Level = 60,
                Character = new DlcRoomCharacterBrief { Id = 1021005, StyleType = 1 },
                MagicId2Level = new Dictionary<int, int> { [10519401] = 1, [10519402] = 4 }
            };
            // Stale MagicId2Level on Host that must be overwritten when build inputs are present.
            biancaNpc.MagicId2Level = new Dictionary<int, int> { [99999999] = 9 };

            var participants = new List<DlcFightParticipantState>
            {
                new() { ControllerId = 1, LocalPlayerId = hostUid, WireUid = (uint)hostUid, PeerId = "host-peer-bm", Name = "HostBM", IsLeader = true, Seed = 11, NpcData = biancaNpc },
                new() { ControllerId = 2, LocalPlayerId = guestUid, WireUid = (uint)guestUid, PeerId = "guest-peer-bm", Name = "GuestBM", IsLeader = false, Seed = 22, NpcData = compactedGuestNpc },
            };
            var fight = new DlcFightSession(
                "bm-fight", "bm-room", 9901, 902, 9002, DlcRelinkModule.RoomSubModeCasual, 0, [], 777,
                isHost: true, localControllerId: 1, hostPeerId: "host-peer-bm", participants,
                () => 0.0, _ => { }, _ => { });

            DlcFightWorldData hostWorld = DlcFightSnapshotBuilder.BuildWorldDataForPeer(fight, targetControllerId: 1);
            var hostWorldBianca = hostWorld.Players[0].NpcList[0].MagicId2Level;
            AssertEqual(4, hostWorldBianca.Count, "Host WorldData recomputes MagicId2Level from build inputs");
            AssertEqual(3, hostWorldBianca[10549904], "Host WorldData carries Bianca 7010 -> 10549904:3");
            AssertTrue(!hostWorldBianca.ContainsKey(99999999), "Host WorldData drops stale pre-populated MagicId2Level entries");

            var hostWorldGuest = hostWorld.Players[1].NpcList[0].MagicId2Level;
            AssertEqual(2, hostWorldGuest.Count, "Compacted Guest keeps precomputed MagicId2Level when build inputs stripped");
            AssertEqual(4, hostWorldGuest[10519402], "Compacted Guest preserves 10519402:4");

            byte[] fightBytes = DlcFightSnapshotBuilder.BuildFightSerializeData(hostWorld);
            var repFightObj = MessagePackSerializer.Deserialize<object[]>(fightBytes);
            var repResultMap = (IDictionary<object, object>)repFightObj[5];
            var repWorldMap = (IDictionary<object, object>)repResultMap["WorldData"];
            var repPlayers = (object[])repWorldMap["Players"];
            var repHostNpc = (IDictionary<object, object>)((object[])((IDictionary<object, object>)repPlayers[0])["NpcList"])[0];
            var repHostMagics = ((IDictionary<object, object>)repHostNpc["MagicId2Level"])
                .ToDictionary(kv => Convert.ToInt32(kv.Key), kv => Convert.ToInt32(kv.Value));
            AssertEqual(4, repHostMagics.Count, "FightSerializeData RepFight[5].WorldData serializes MagicId2Level");
            AssertEqual(3, repHostMagics[10549904], "FightSerializeData preserves 10549904:3");

            // 4. Solo Training (DlcRelinkModule.BuildRoomWorldNpcDto / DlcSingleEnterFightRequest) across activate -> deactivate -> style switch.
            (Player soloPlayer, Inventory soloInv, Character soloChar) = CreateAndInsertRelinkFightPlayer(hostUid, "PotentialSolo");
            var soloState = DlcRelinkModule.EnsureState(soloPlayer, DlcRelinkModule.Clock(), out _);
            var biancaBuild = soloState.Characters[1041005];
            soloState.FightCharacterId = 1041005;
            biancaBuild.StyleType = 1;
            if (!biancaBuild.TalentTrees.TryGetValue(1, out var tree7))
            {
                tree7 = new DlcRelinkTalentTreeRecord { TreeId = 7 };
                biancaBuild.TalentTrees[1] = tree7;
            }
            tree7.Talents[7009] = new DlcRelinkTalentRecord { TalentId = 7009, Level = 1, State = DlcRelinkModule.TalentStateActive };
            tree7.Talents[7010] = new DlcRelinkTalentRecord { TalentId = 7010, Level = 3, State = DlcRelinkModule.TalentStateActive };
            soloPlayer.Save();

            var dtoActive = DlcRelinkModule.BuildRoomWorldNpcDto(soloPlayer, soloState);
            AssertEqual(1, dtoActive.MagicId2Level[10549903], "Solo DTO includes activated 7009 -> 10549903:1");
            AssertEqual(3, dtoActive.MagicId2Level[10549904], "Solo DTO includes activated 7010 -> 10549904:3");

            // Deactivate 7010 -> removed from MagicId2Level.
            tree7.Talents[7010].State = DlcRelinkModule.TalentStateInactive;
            var dtoDeactivated = DlcRelinkModule.BuildRoomWorldNpcDto(soloPlayer, soloState);
            AssertTrue(dtoDeactivated.MagicId2Level.ContainsKey(10549903), "Solo DTO retains still-active 7009");
            AssertTrue(!dtoDeactivated.MagicId2Level.ContainsKey(10549904), "Solo DTO drops deactivated 7010");

            // Switch style from Radiant Guard (StyleType 1, Tree 7) to Shadow Judgment (StyleType 2, Tree 8) -> Tree 7 magics gone.
            biancaBuild.StyleType = 2;
            var dtoSwitchedStyle = DlcRelinkModule.BuildRoomWorldNpcDto(soloPlayer, soloState);
            AssertTrue(!dtoSwitchedStyle.MagicId2Level.ContainsKey(10549903), "Switching style drops previous tree's born magics");
        }
        finally
        {
            CleanupRelinkFightTestPlayer(hostUid);
            CleanupRelinkFightTestPlayer(guestUid);
            DlcFightManager.ResetForTests();
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
        }
    }

    private static void ValidateRelinkRewardBoostDropsAndConsumption()
    {
        DlcFightManager.ResetForTests();
        DlcRoomModule.ResetAllRoomsForTests();
        P2PBridge.ResetForTests();
        DlcFightManager.EnsureInitialized();

        const long uid = 98_595;
        CleanupRelinkFightTestPlayer(uid);
        DeleteRelinkFightTestFinalRankingEntries(uid);

        DateTimeOffset savedClock = DlcRelinkModule.Clock();
        Func<DateTimeOffset> savedClockFn = DlcRelinkModule.Clock;
        (Player player, Inventory inv, Character ch) = CreateAndInsertRelinkFightPlayer(uid, "RewardBoostTester");
        using var mainHarness = new LoopbackSessionHarness(ch, player, inv, "boost-main", startClientLoop: true, authenticate: true);

        try
        {
            var state = DlcRelinkModule.EnsureState(player, DlcRelinkModule.Clock(), out _);
            AssertEqual(0, state.CasualDropUpTimesUsed, "Fresh player starts with 0 CasualDropUpTimesUsed");
            AssertEqual(0, state.RankDropUpTimesUsed, "Fresh player starts with 0 RankDropUpTimesUsed");

            DlcFightSettleDescriptor MakeDesc(
                string fightId,
                int subMode,
                int rankId,
                List<int> clearedLevels,
                List<DlcRelinkFinalRankingNode>? nodes = null,
                bool isWin = true,
                int settleState = DlcFightSettlement.SettleStateNone) => new()
            {
                FightId = fightId,
                RoomId = $"room-{fightId}",
                WorldId = 902,
                InitialLevelId = clearedLevels[0],
                FinalLevelId = clearedLevels[^1],
                SubMode = subMode,
                ChallengeRankId = rankId,
                IsWin = isWin,
                SettleState = settleState,
                FinishTimeSeconds = 45,
                BossLostHpPercent = 100,
                LocalControllerId = 1,
                LocalCharacterId = state.FightCharacterId,
                LocalStyleType = 1,
                LeaderDisplayPlayerId = uid,
                ClearedLevelIds = clearedLevels,
                FinalRankingNodes = nodes ?? new List<DlcRelinkFinalRankingNode>(),
                Roster =
                [
                    new DlcFightSettleRosterEntry
                    {
                        ControllerId = 1,
                        DisplayPlayerId = uid,
                        Name = "RewardBoostTester",
                        IsLeader = true,
                        NpcData = DlcRelinkModule.BuildRoomWorldNpcDto(player, state)
                    }
                ]
            };

            // 1. First clear of Hard Chiko (9015) uses FirstDropIds and MUST NOT consume a Casual boost.
            int equipsBefore = state.Equips.Count;
            DlcFightSettlement.SettleLocalPlayer(mainHarness.Session, MakeDesc("boost-first-9015", DlcRelinkModule.RoomSubModeCasual, 0, [9015]), publishFinalRankingToP2P: false);
            var firstNotify = ReadHarnessPush<NotifyDlcRelinkData>(mainHarness, nameof(NotifyDlcRelinkData));
            _ = ReadHarnessPush<DlcBossSettleResponse>(mainHarness, nameof(DlcBossSettleResponse));
            AssertEqual(0, state.CasualDropUpTimesUsed, "First clear of Hard 9015 does not consume CasualDropUpTimesUsed");
            AssertEqual(0, firstNotify.DlcRelinkData.CasualDropUpTimesUsed, "NotifyDlcRelinkData reports 0 used after first clear");
            AssertEqual(5, state.Equips.Count - equipsBefore, "First clear of Hard 9015 drops 5 tier-2 equips from FirstDropIds");

            // 2. Repeat clear of Hard Chiko (9015) with boost available uses UpDropIds (2 tier-2 equips + 34000001 >= 330)
            //    and decrements remaining boosts (CasualDropUpTimesUsed: 0 -> 1). PreviewStageDrops matches identically.
            var previewBoosted = DlcFightSettlement.PreviewStageDrops(uid, 9015, DlcRelinkModule.RoomSubModeCasual, 0, isFirstPass: false, passOrdinal: 2, casualDropUpUsed: 0, rankDropUpUsed: 0);
            int previewEquipCount = previewBoosted.Count(r =>
                r.Type == 1
                && r.Id != DlcRelinkModule.StoreCoinItemId
                && r.Id != DlcRelinkModule.GameplayCoinItemId);
            AssertEqual(2, previewEquipCount, "PreviewStageDrops for boosted Hard 9015 predicts 2 tier-2 equips from UpDropIds");

            int equipsBeforeBoost = state.Equips.Count;
            int mat34000001Before = state.RelinkItems.GetValueOrDefault(34000001, 0);
            DlcFightSettlement.SettleLocalPlayer(mainHarness.Session, MakeDesc("boost-repeat-9015", DlcRelinkModule.RoomSubModeCasual, 0, [9015]), publishFinalRankingToP2P: false);
            var boostedNotify = ReadHarnessPush<NotifyDlcRelinkData>(mainHarness, nameof(NotifyDlcRelinkData));
            _ = ReadHarnessPush<DlcBossSettleResponse>(mainHarness, nameof(DlcBossSettleResponse));
            AssertEqual(1, state.CasualDropUpTimesUsed, "Repeat clear of Hard 9015 increments CasualDropUpTimesUsed to 1");
            AssertEqual(1, boostedNotify.DlcRelinkData.CasualDropUpTimesUsed, "NotifyDlcRelinkData pushes CasualDropUpTimesUsed=1");
            AssertEqual(2, state.Equips.Count - equipsBeforeBoost, "Boosted Hard 9015 repeat drops 2 tier-2 equips from UpDropIds");
            AssertTrue(state.RelinkItems.GetValueOrDefault(34000001, 0) - mat34000001Before >= 330, "Boosted Hard 9015 repeat grants 270+60=330+ of item 34000001");

            // 2b. Nightmare Radiant Dragon (9006) repeat clear consumes 1 Casual boost (1 -> 2) and drops 1 tier-3 gear from UpDropIds (2027).
            state.Levels[9006] = new DlcRelinkLevelRecord { Level = 9006, FirstPass = true, PassCount = 1, GoodFinishTime = 60 };
            int equipsBeforeNm = state.Equips.Count;
            DlcFightSettlement.SettleLocalPlayer(mainHarness.Session, MakeDesc("boost-repeat-9006", DlcRelinkModule.RoomSubModeCasual, 0, [9006]), publishFinalRankingToP2P: false);
            _ = ReadHarnessPush<NotifyDlcRelinkData>(mainHarness, nameof(NotifyDlcRelinkData));
            _ = ReadHarnessPush<DlcBossSettleResponse>(mainHarness, nameof(DlcBossSettleResponse));
            AssertEqual(2, state.CasualDropUpTimesUsed, "Repeat clear of Nightmare 9006 increments CasualDropUpTimesUsed to 2");
            AssertEqual(1, state.Equips.Count - equipsBeforeNm, "Boosted Nightmare 9006 repeat drops 1 tier-3 equip from UpDropIds");

            // 2c. Defeat and ForceExit MUST NOT consume any boost.
            DlcFightSettlement.SettleLocalPlayer(mainHarness.Session, MakeDesc("boost-lose-9015", DlcRelinkModule.RoomSubModeCasual, 0, [9015], isWin: false), publishFinalRankingToP2P: false);
            _ = ReadHarnessPush<NotifyDlcRelinkData>(mainHarness, nameof(NotifyDlcRelinkData));
            _ = ReadHarnessPush<DlcBossSettleResponse>(mainHarness, nameof(DlcBossSettleResponse));
            DlcFightSettlement.SettleLocalPlayer(mainHarness.Session, MakeDesc("boost-exit-9015", DlcRelinkModule.RoomSubModeCasual, 0, [9015], isWin: false, settleState: DlcFightSettlement.SettleStateForceExit), publishFinalRankingToP2P: false);
            _ = ReadHarnessPush<DlcBossSettleResponse>(mainHarness, nameof(DlcBossSettleResponse));
            AssertEqual(2, state.CasualDropUpTimesUsed, "Defeat and ForceExit do not consume CasualDropUpTimesUsed");

            // 3. Repeat clear of Normal Radiant Dragon (9002, empty UpDropIds) MUST NOT consume CasualDropUpTimesUsed.
            state.Levels[9002] = new DlcRelinkLevelRecord { Level = 9002, FirstPass = true, PassCount = 1, GoodFinishTime = 30 };
            DlcFightSettlement.SettleLocalPlayer(mainHarness.Session, MakeDesc("boost-normal-9002", DlcRelinkModule.RoomSubModeCasual, 0, [9002]), publishFinalRankingToP2P: false);
            _ = ReadHarnessPush<NotifyDlcRelinkData>(mainHarness, nameof(NotifyDlcRelinkData));
            _ = ReadHarnessPush<DlcBossSettleResponse>(mainHarness, nameof(DlcBossSettleResponse));
            AssertEqual(2, state.CasualDropUpTimesUsed, "Normal stage 9002 without UpDropIds does not consume CasualDropUpTimesUsed");

            // 3b. Solo single-fight settlement (SettleDlcFight) also consumes Casual boost and rolls UpDropIds on Hard repeat.
            int equipsBeforeSingle = state.Equips.Count;
            state.PendingSingleFight = new DlcRelinkPendingSingleFightRecord
            {
                WorldId = 902,
                LevelId = 9015,
                CharacterId = state.FightCharacterId,
                StyleType = 1,
                StartedAt = DlcRelinkModule.Clock().ToUnixTimeSeconds() - 30
            };
            SendHarnessRequest(mainHarness, nameof(DlcSingleFightSettleRequest), 701, new DlcSingleFightSettleRequest
            {
                DlcReportWorldResult = new Theatre5DlcReportWorldResult
                {
                    DlcFightSettleData = new Theatre5DlcFightResultData
                    {
                        IsPlayerWin = true,
                        SettleState = 0,
                        FinishTime = 30,
                        WorldData = new Theatre5WorldData { WorldId = 902, LevelId = 9015 }
                    }
                }
            });
            _ = ReadHarnessResponse<DlcRelinkSingleFightSettleResponse>(mainHarness, "DlcSingleFightSettleResponse");
            AssertEqual(3, state.CasualDropUpTimesUsed, "Solo single-fight repeat clear of Hard 9015 increments CasualDropUpTimesUsed to 3");
            AssertEqual(2, state.Equips.Count - equipsBeforeSingle, "Solo single-fight boosted Hard 9015 repeat drops 2 tier-2 equips");

            // 4. Exhausted Casual boosts (20/20) fall back to unboosted DropIds (0 equips, <=90 of 34000001) without exceeding cap.
            state.CasualDropUpTimesUsed = 20;
            int equipsBeforeUnboosted = state.Equips.Count;
            int matBeforeUnboosted = state.RelinkItems.GetValueOrDefault(34000001, 0);
            DlcFightSettlement.SettleLocalPlayer(mainHarness.Session, MakeDesc("boost-exhaust-9015", DlcRelinkModule.RoomSubModeCasual, 0, [9015]), publishFinalRankingToP2P: false);
            var exhaustedNotify = ReadHarnessPush<NotifyDlcRelinkData>(mainHarness, nameof(NotifyDlcRelinkData));
            _ = ReadHarnessPush<DlcBossSettleResponse>(mainHarness, nameof(DlcBossSettleResponse));
            AssertEqual(20, state.CasualDropUpTimesUsed, "Exhausted CasualDropUpTimesUsed stays capped at 20");
            AssertEqual(20, exhaustedNotify.DlcRelinkData.CasualDropUpTimesUsed, "NotifyDlcRelinkData keeps CasualDropUpTimesUsed=20");
            AssertEqual(0, state.Equips.Count - equipsBeforeUnboosted, "Unboosted Hard 9015 repeat drops 0 gear (DropIds only)");
            AssertTrue(state.RelinkItems.GetValueOrDefault(34000001, 0) - matBeforeUnboosted <= 90, "Unboosted Hard 9015 repeat grants at most 60+30=90 of 34000001");

            // 5. FinalRanking respects authoritative DlcRelinkFinalRankingNode.tsv CostUp:
            //    Rank 2 has 2 nodes [NodeId 2 (CostUp=0), NodeId 3 (CostUp=1)] -> consumes ONLY 1 RankDropUpTimesUsed
            //    while granting boosted tier-3 gear on both stages (4 equips total).
            var rank2Nodes = new List<DlcRelinkFinalRankingNode>
            {
                new() { NodeId = 2, LevelId = 9025, OrderIndex = 0 },
                new() { NodeId = 3, LevelId = 9030, OrderIndex = 1 }
            };
            int equipsBeforeRank2 = state.Equips.Count;
            DlcFightSettlement.SettleLocalPlayer(mainHarness.Session, MakeDesc("boost-rank2-2stage", DlcRelinkModule.RoomSubModeRank, 2, [9025, 9030], rank2Nodes), publishFinalRankingToP2P: false);
            var rankNotify = ReadHarnessPush<NotifyDlcRelinkData>(mainHarness, nameof(NotifyDlcRelinkData));
            _ = ReadHarnessPush<DlcBossSettleResponse>(mainHarness, nameof(DlcBossSettleResponse));
            AssertEqual(1, state.RankDropUpTimesUsed, "2-stage Rank 2 run (CostUp=0,1) consumes exactly 1 RankDropUpTimesUsed");
            AssertEqual(1, rankNotify.DlcRelinkData.RankDropUpTimesUsed, "NotifyDlcRelinkData pushes RankDropUpTimesUsed=1");
            AssertEqual(4, state.Equips.Count - equipsBeforeRank2, "Boosted 2-stage Rank 2 run drops 4 tier-3 equips (2 per stage)");

            //    Rank 5 has 4 nodes [9, 10, 11 (CostUp=0), 12 (CostUp=1)] -> consumes ONLY 1 RankDropUpTimesUsed (1 -> 2).
            var rank5Nodes = new List<DlcRelinkFinalRankingNode>
            {
                new() { NodeId = 9, LevelId = 9025, OrderIndex = 0 },
                new() { NodeId = 10, LevelId = 9026, OrderIndex = 1 },
                new() { NodeId = 11, LevelId = 9030, OrderIndex = 2 },
                new() { NodeId = 12, LevelId = 9032, OrderIndex = 3 }
            };
            DlcFightSettlement.SettleLocalPlayer(mainHarness.Session, MakeDesc("boost-rank5-4stage", DlcRelinkModule.RoomSubModeRank, 5, [9025, 9026, 9030, 9032], rank5Nodes), publishFinalRankingToP2P: false);
            _ = ReadHarnessPush<NotifyDlcRelinkData>(mainHarness, nameof(NotifyDlcRelinkData));
            _ = ReadHarnessPush<DlcBossSettleResponse>(mainHarness, nameof(DlcBossSettleResponse));
            AssertEqual(2, state.RankDropUpTimesUsed, "4-stage Rank 5 run (CostUp=0,0,0,1) consumes exactly 1 RankDropUpTimesUsed");

            state.RankDropUpTimesUsed = 15;
            int equipsBeforeRankExhaust = state.Equips.Count;
            DlcFightSettlement.SettleLocalPlayer(mainHarness.Session, MakeDesc("boost-rank-exhaust", DlcRelinkModule.RoomSubModeRank, 2, [9025, 9030], rank2Nodes), publishFinalRankingToP2P: false);
            _ = ReadHarnessPush<NotifyDlcRelinkData>(mainHarness, nameof(NotifyDlcRelinkData));
            _ = ReadHarnessPush<DlcBossSettleResponse>(mainHarness, nameof(DlcBossSettleResponse));
            AssertEqual(15, state.RankDropUpTimesUsed, "Exhausted RankDropUpTimesUsed stays at 15");
            AssertEqual(0, state.Equips.Count - equipsBeforeRankExhaust, "Exhausted FinalRanking falls back to unboosted level DropIds (0 tier-3 equips)");

            // 6. Remote Guest RelinkFightDropNotify recomputes locally from Guest's own MainSession (repeat Hard 9015 ->
            //    2 boosted equips when boost remains, not Host's 5 first-clear equips).
            state.CasualDropUpTimesUsed = 5;
            using var guestFightHarness = new LoopbackSessionHarness(ch, player, inv, "boost-guest-f", startClientLoop: true, authenticate: false, encrypted: true);
            var guestOnlyParticipants = new List<DlcFightParticipantState>
            {
                new() { ControllerId = 1, LocalPlayerId = 98_596, WireUid = 98_596, PeerId = "host-drop-peer", Name = "HostDrop", IsLeader = true, Seed = 1, NpcData = DlcRelinkModule.BuildRoomWorldNpcDto(player, state) },
                new() { ControllerId = 2, LocalPlayerId = uid, WireUid = (uint)uid, PeerId = "guest-drop-peer", Name = "RewardBoostTester", IsLeader = false, Seed = 2, IsLocal = true, MainSession = mainHarness.Session, FightSession = guestFightHarness.Session, JoinResponseQueued = true, JoinResponseFlushed = true, NpcData = DlcRelinkModule.BuildRoomWorldNpcDto(player, state) }
            };
            var guestDropSession = new DlcFightSession(
                "boost-guest-drop", "boost-guest-room", 9905, 902, 9015, DlcRelinkModule.RoomSubModeCasual, 0, [], 123,
                isHost: false, localControllerId: 2, hostPeerId: "host-drop-peer", guestOnlyParticipants,
                () => 0.0, _ => { }, _ => { });
            byte[] hostFakeFirstPassDrop = MessagePackSerializer.Serialize(new RelinkFightDropNotify
            {
                PlayerId = 98_596,
                Rewards = DlcFightSettlement.PreviewStageDrops(98_596, 9015, DlcRelinkModule.RoomSubModeCasual, 0, isFirstPass: true, passOrdinal: 1),
                Code = 0
            });
            guestDropSession.HandleRemoteP2PFrame("host-drop-peer", 1, 2, nameof(RelinkFightDropNotify), hostFakeFirstPassDrop);
            var guestRecomputedDrop = ReadHarnessPush<RelinkFightDropNotify>(guestFightHarness, nameof(RelinkFightDropNotify));
            AssertEqual((int)uid, guestRecomputedDrop.PlayerId, "Guest RelinkFightDropNotify targets Guest local UID");
            int guestRecomputedEquips = guestRecomputedDrop.Rewards.Count(r =>
                r.Type == 1 && r.Id != DlcRelinkModule.StoreCoinItemId && r.Id != DlcRelinkModule.GameplayCoinItemId);
            AssertEqual(2, guestRecomputedEquips, "Guest RelinkFightDropNotify recomputes repeat boosted UpDropIds (2 equips) instead of Host FirstDropIds (5 equips)");

            // 7. Weekly reset boundary (Monday 07:00 UTC per Config.tsv DailyResetTimestamp=25200, DayOfWeeklyReset=1)
            //    keeps counters before 07:00 UTC, resets at 07:00 UTC, and allows re-consumption afterwards.
            DateTimeOffset mondayBeforeReset = new(2026, 12, 28, 6, 59, 59, TimeSpan.Zero);
            DlcRelinkModule.Clock = () => mondayBeforeReset;
            DlcRelinkModule.EnsureState(player, DlcRelinkModule.Clock(), out _);
            AssertEqual(5, state.CasualDropUpTimesUsed, "One second before Monday 07:00 UTC weekly reset preserves CasualDropUpTimesUsed");
            AssertEqual(15, state.RankDropUpTimesUsed, "One second before Monday 07:00 UTC weekly reset preserves RankDropUpTimesUsed");

            DateTimeOffset mondayAtReset = new(2026, 12, 28, 7, 0, 0, TimeSpan.Zero);
            DlcRelinkModule.Clock = () => mondayAtReset;
            DlcRelinkModule.EnsureState(player, DlcRelinkModule.Clock(), out bool weekResetMutated);
            AssertTrue(weekResetMutated, "Crossing Monday 07:00 UTC weekly reset mutates state");
            AssertEqual(0, state.CasualDropUpTimesUsed, "Weekly reset clears CasualDropUpTimesUsed to 0");
            AssertEqual(0, state.RankDropUpTimesUsed, "Weekly reset clears RankDropUpTimesUsed to 0");

            DlcFightSettlement.SettleLocalPlayer(mainHarness.Session, MakeDesc("boost-post-reset-9015", DlcRelinkModule.RoomSubModeCasual, 0, [9015]), publishFinalRankingToP2P: false);
            _ = ReadHarnessPush<NotifyDlcRelinkData>(mainHarness, nameof(NotifyDlcRelinkData));
            _ = ReadHarnessPush<DlcBossSettleResponse>(mainHarness, nameof(DlcBossSettleResponse));
            AssertEqual(1, state.CasualDropUpTimesUsed, "Boost consumption resumes cleanly after weekly reset");
        }
        finally
        {
            DlcRelinkModule.Clock = savedClockFn;
            DeleteRelinkFightTestFinalRankingEntries(uid);
            CleanupRelinkFightTestPlayer(uid);
            DlcFightManager.ResetForTests();
            DlcRoomModule.ResetAllRoomsForTests();
            P2PBridge.ResetForTests();
        }
    }

    private static byte[] ReadNextRawPushPacketByName(LoopbackSessionHarness harness, string expectedName)
    {
        for (int i = 0; i < 64; i++)
        {
            var (name, content) = ReadNextRawPushPacket(harness);
            if (string.Equals(name, expectedName, StringComparison.Ordinal))
                return content;
        }
        throw new InvalidDataException($"Did not receive expected push packet '{expectedName}'.");
    }
}
