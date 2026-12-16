using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.GameServer;
using AscNet.GameServer.Handlers;
using MessagePack;

namespace AscNet.Test;

internal static partial class Program
{
    private static void ValidateBountyChallenge()
    {
        const long playerId = 99_706;
        Character character = CreateDrawCompatibilityCharacter(playerId);
        character.Characters.Add(new CharacterData { Id = 1441003, Level = 80, Quality = 3 });
        character.Characters.Add(new CharacterData { Id = 1321003, Level = 80, Quality = 3 });
        Player player = CreateDrawCompatibilityPlayer(playerId);
        player.PlayerData.CurrTeamId = 1;
        player.TeamGroups[1] = new TeamGroupDatum
        {
            TeamId = 1,
            TeamData = new Dictionary<int, long> { [1] = 1441003, [2] = 1321003, [3] = 0 }
        };
        Inventory inventory = CreateDrawCompatibilityInventory(playerId, []);
        using MongoCollectionOverride noOpStages = MongoCollectionOverride.InstallNoOpStageCollection();
        using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForDailySignInCompatibility(
            out _, out _, out _);
        using LoopbackSessionHarness harness = new(character, player, inventory, "bounty-challenge-test");

        // 1. Startup pushes advertise ActivityId 6 (Rapid Pursuit) and monster difficulty state.
        BountyChallengeModule.SendStartupPushes(harness.Session);
        Packet.Push dataPush = MessagePackSerializer.Deserialize<Packet.Push>(harness.ReadPacket("NotifyBountyChallengeData").Content);
        AssertEqual(nameof(NotifyBountyChallengeData), dataPush.Name, "first push is NotifyBountyChallengeData");
        NotifyBountyChallengeData notifyData = MessagePackSerializer.Deserialize<NotifyBountyChallengeData>(dataPush.Content);
        AssertEqual(6, notifyData.ActivityId, "Rapid Pursuit active ActivityId is 6");

        Packet.Push statePush0 = MessagePackSerializer.Deserialize<Packet.Push>(harness.ReadPacket("NotifyBountyChallengeMonsterDifficultyState").Content);
        AssertEqual(nameof(NotifyBountyChallengeMonsterDifficultyState), statePush0.Name,
            "second push is NotifyBountyChallengeMonsterDifficultyState");

        int packetId = 17_000;

        // 2. Inferno (difficulty 3) is locked before Nightmare (2) is cleared.
        InvokeRegisteredRequestHandler(nameof(BountyChallengeSelectDifficultyMonsterRequest), harness.Session, ++packetId,
            new BountyChallengeSelectDifficultyMonsterRequest { MonsterId = 1001, Difficulty = 3 });
        BountyChallengeSelectDifficultyMonsterResponse lockedResp = ReadResponsePayload<BountyChallengeSelectDifficultyMonsterResponse>(
            harness, packetId, nameof(BountyChallengeSelectDifficultyMonsterResponse), "locked difficulty");
        AssertEqual(20301016, lockedResp.Code, "Inferno rejected while locked");

        // 3. Nightmare (difficulty 2) is initially unlocked (InitUnlockDifficulty = 2).
        InvokeRegisteredRequestHandler(nameof(BountyChallengeSelectDifficultyMonsterRequest), harness.Session, ++packetId,
            new BountyChallengeSelectDifficultyMonsterRequest { MonsterId = 1001, Difficulty = 2 });
        BountyChallengeSelectDifficultyMonsterResponse okResp = ReadResponsePayload<BountyChallengeSelectDifficultyMonsterResponse>(
            harness, packetId, nameof(BountyChallengeSelectDifficultyMonsterResponse), "unlocked Nightmare");
        AssertEqual(0, okResp.Code, "Nightmare selection succeeds");

        // 4. PreFight enforces CharacterMaximumNum (including CurrTeamId fallback), allowed characters, and allowed robots.
        InvokeRegisteredRequestHandler(nameof(PreFightRequest), harness.Session, ++packetId, new PreFightRequest
        {
            PreFightData = new PreFightRequest.PreFightRequestPreFightData
            {
                StageId = 30163415,
                CardIds = [0, 0, 0],
                RobotIds = [0, 0, 0],
                CaptainPos = 1,
                FirstFightPos = 1
            }
        });
        PreFightResponse fallbackTooMany = ReadResponsePayload<PreFightResponse>(
            harness, packetId, nameof(PreFightResponse), "CurrTeamId fallback > CharacterMaximumNum", maxPacketsToRead: 8);
        AssertEqual(20301011, fallbackTooMany.Code, "CurrTeamId 2-char fallback rejected on 1-char Nightmare");

        InvokeRegisteredRequestHandler(nameof(PreFightRequest), harness.Session, ++packetId, new PreFightRequest
        {
            PreFightData = new PreFightRequest.PreFightRequestPreFightData
            {
                StageId = 30163415,
                CardIds = [1321003, 0, 0],
                RobotIds = [0, 0, 0],
                CaptainPos = 1,
                FirstFightPos = 1
            }
        });
        PreFightResponse badChar = ReadResponsePayload<PreFightResponse>(
            harness, packetId, nameof(PreFightResponse), "disallowed character on Nightmare", maxPacketsToRead: 8);
        AssertEqual(20301012, badChar.Code, "Nightmare rejects character outside SelectableCharacterGroupId=2");

        InvokeRegisteredRequestHandler(nameof(PreFightRequest), harness.Session, ++packetId, new PreFightRequest
        {
            PreFightData = new PreFightRequest.PreFightRequestPreFightData
            {
                StageId = 30163415,
                CardIds = [0, 0, 0],
                RobotIds = [172554, 0, 0],
                CaptainPos = 1,
                FirstFightPos = 1
            }
        });
        PreFightResponse badRobot = ReadResponsePayload<PreFightResponse>(
            harness, packetId, nameof(PreFightResponse), "disallowed robot on Nightmare", maxPacketsToRead: 8);
        AssertEqual(20301013, badRobot.Code, "Nightmare rejects robot outside TrialCharacterGroupId=2");

        // 5. Full PreFightRequest with allowed trial robot deploys it, applies Nightmare FightEventIdList,
        //    sets all 7 monster tasks in StageParams, and suppresses GeneralSkill (IsCloseGeneral = 1).
        AssertEqual(true, BountyChallengeModule.IsGeneralSkillClosed(harness.Session, 30163415),
            "Nightmare closes GeneralSkill");
        InvokeRegisteredRequestHandler(nameof(PreFightRequest), harness.Session, ++packetId, new PreFightRequest
        {
            PreFightData = new PreFightRequest.PreFightRequestPreFightData
            {
                StageId = 30163415,
                CardIds = [0, 0, 0],
                RobotIds = [172553, 0, 0],
                CaptainPos = 1,
                FirstFightPos = 1
            }
        });
        PreFightResponse validPreFight = ReadResponsePayload<PreFightResponse>(
            harness, packetId, nameof(PreFightResponse), "trial robot Nightmare PreFight", maxPacketsToRead: 8);
        AssertEqual(0, validPreFight.Code, "valid trial-robot Nightmare PreFight succeeds");
        AssertEqual(1, validPreFight.FightData.RoleData[0].NpcData.Count, "trial robot deployed into RoleData[0].NpcData");
        HashSet<int> eventIds = validPreFight.FightData.EventIds.Select(e => (int)Convert.ToInt32(e)).ToHashSet();
        AssertEqual(true, eventIds.Contains(2330002) && eventIds.Contains(2330006) && eventIds.Contains(2330008),
            "Nightmare FightEventIdList applied to FightData.EventIds");
        var stageParams = (Dictionary<object, object>)validPreFight.FightData.StageParams!;
        AssertEqual("3864000", stageParams["BountyChallengeMonsterHp"].ToString(), "Nightmare MonsterHp in StageParams");
        AssertEqual("6640", stageParams["BountyChallengeMonsterAtk"].ToString(), "Nightmare MonsterAtk in StageParams");
        AssertEqual("100000", stageParams["BountyChallengeMonsterEndure"].ToString(), "Nightmare MonsterEndure in StageParams");
        AssertEqual("[140527,140528,140529,140530,140531,140532,140533]", stageParams["BountyChallengeTaskId"].ToString(),
            "all 7 Chaos tasks in StageParams for Behavior 1-based indices 2/4/6");
        AssertEqual("[0,0,0,0,0,0,0]", stageParams["BountyChallengeTaskSchedule"].ToString(),
            "initial Chaos task schedules in StageParams");

        // 6. Settling Nightmare win WITHOUT IntToIntRecord credits 124001 (140527, 140529) but NOT 124002 (140530).
        BountyChallengeModule.OnFightSettled(harness.Session, new FightSettleResult
        {
            StageId = 30163415,
            IsWin = true,
            SettleFrame = 42 * 60
        });
        Packet.Push statePush1 = MessagePackSerializer.Deserialize<Packet.Push>(harness.ReadPacket("updated monster difficulty state").Content);
        AssertEqual(nameof(NotifyBountyChallengeMonsterDifficultyState), statePush1.Name,
            "updated monster difficulty state pushed on settle");
        NotifyBountyChallengeMonsterDifficultyState stateNotify =
            MessagePackSerializer.Deserialize<NotifyBountyChallengeMonsterDifficultyState>(statePush1.Content);
        AssertEqual(true, stateNotify.MonsterDifficultyState.TryGetValue(1001, out BountyChallengeMonsterDifficultyInfo? chaosInfo)
            && chaosInfo.PassedDifficulties.SequenceEqual([2]), "Chaos PassedDifficulties contains 2");
        AssertEqual(1, player.MissionProgress.ConditionCounters.GetValueOrDefault(140527), "124001 Hard clear credited");
        AssertEqual(1, player.MissionProgress.ConditionCounters.GetValueOrDefault(140529), "124001 Nightmare clear credited");
        AssertEqual(0, player.MissionProgress.ConditionCounters.GetValueOrDefault(140530), "124002 NOT credited without IntToIntRecord");

        // 7. Settling Nightmare win WITH IntToIntRecord[2] = 1 credits 124002 (140530).
        BountyChallengeModule.OnFightSettled(harness.Session, new FightSettleResult
        {
            StageId = 30163415,
            IsWin = true,
            SettleFrame = 39 * 60,
            IntToIntRecord = new Dictionary<int, int> { [2] = 1 }
        });
        AssertEqual(1, player.MissionProgress.ConditionCounters.GetValueOrDefault(140530), "124002 credited when IntToIntRecord[2] = 1");

        // 8. Inferno (3) is now selectable; clearing Inferno unlocks hidden Oblivion (4) and records BestTimeCost.
        InvokeRegisteredRequestHandler(nameof(BountyChallengeSelectDifficultyMonsterRequest), harness.Session, ++packetId,
            new BountyChallengeSelectDifficultyMonsterRequest { MonsterId = 1001, Difficulty = 3 });
        BountyChallengeSelectDifficultyMonsterResponse infernoResp = ReadResponsePayload<BountyChallengeSelectDifficultyMonsterResponse>(
            harness, packetId, nameof(BountyChallengeSelectDifficultyMonsterResponse), "unlocked Inferno", maxPacketsToRead: 12);
        AssertEqual(0, infernoResp.Code, "Inferno unlocked after Nightmare clear");

        BountyChallengeModule.OnFightSettled(harness.Session, new FightSettleResult { StageId = 30163415, IsWin = true, SettleFrame = 55 * 60 });

        InvokeRegisteredRequestHandler(nameof(BountyChallengeSelectDifficultyMonsterRequest), harness.Session, ++packetId,
            new BountyChallengeSelectDifficultyMonsterRequest { MonsterId = 1001, Difficulty = 4 });
        BountyChallengeSelectDifficultyMonsterResponse oblivionResp = ReadResponsePayload<BountyChallengeSelectDifficultyMonsterResponse>(
            harness, packetId, nameof(BountyChallengeSelectDifficultyMonsterResponse), "unlocked Oblivion", maxPacketsToRead: 12);
        AssertEqual(0, oblivionResp.Code, "Oblivion unlocked after Inferno clear");

        BountyChallengeModule.OnFightSettled(harness.Session, new FightSettleResult { StageId = 30163415, IsWin = true, SettleFrame = 73 * 60 });
        BountyChallengeModule.OnFightSettled(harness.Session, new FightSettleResult { StageId = 30163415, IsWin = true, SettleFrame = 61 * 60 });
        AssertEqual(61, player.BountyChallenge!.Monsters["1001"].BestTimeCost, "Oblivion tracks fastest BestTimeCost");
    }
}
