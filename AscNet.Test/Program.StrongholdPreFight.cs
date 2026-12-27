using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.fuben.stronghold;
using AscNet.Table.V2.share.robot;
using MessagePack;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Newtonsoft.Json.Linq;

namespace AscNet.Test;

internal partial class Program
{
    // Player report: Abyssal Mountain Mine / Abyssal Mountain Deep Hive bosses behaved strangely without log errors
    // because Kuro ships no client StageLevelControl rows for 30202660-30202694 (leaving MonsterLevel empty so the
    // behavior tree fell back to Lv 20) and Stronghold PreFight injected no BaseBuff/StageBuff/BuffGroup/Support/Rune/Plugin events.
    private static void ValidateStrongholdPreFightCompatibility()
    {
        PacketFactory.LoadPacketHandlers();
        using MongoCollectionOverride stageMongo = MongoCollectionOverride.InstallForStudyProgressionCompatibility(out _);
        using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForDailySignInCompatibility(
            out var playerSaves, out _, out _);

        Type module = RequiredAscNetGameServerType("AscNet.GameServer.Handlers.StrongholdModule");
        var prepare = RequiredMethod(module, "PrepareLogin", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic,
            [typeof(Player)]);

        static List<int> EventIdsOf(PreFightResponse response) =>
            (response.FightData.EventIds ?? []).Select(value => Convert.ToInt32((object)value)).ToList();

        static List<(int Id, int Level)> LeveledEventsOf(PreFightResponse response)
        {
            if (response.FightData.FightEventsWithLevel is null) return [];
            JArray arr = JArray.Parse(MessagePackSerializer.ConvertToJson(
                MessagePackSerializer.Serialize<object>(response.FightData.FightEventsWithLevel)));
            return arr.Select(entry => (entry.Value<int>("FightEventId"), entry.Value<int>("FightEventLevel"))).ToList();
        }

        // Pick authoritative Stronghold trial robots (including one with empty ShowAbility to verify formula fallback).
        Dictionary<int, RobotTable> robots = TableReaderV2.Parse<RobotTable>().ToDictionary(row => row.Id);
        List<RobotTable> strongholdRobots = TableReaderV2.Parse<StrongholdRobotGroupTable>()
            .SelectMany(row => row.RobotId)
            .Where(id => id > 0)
            .Distinct()
            .Select(id => robots[id])
            .ToList();
        RobotTable formulaRobot = strongholdRobots.First(robot => robot.ShowAbility is not > 0);
        List<RobotTable> distinctRobots = strongholdRobots
            .GroupBy(robot => robot.CharacterId)
            .Select(group => group.First())
            .Take(3)
            .ToList();
        if (!distinctRobots.Any(robot => robot.Id == formulaRobot.Id))
            distinctRobots[0] = formulaRobot;

        List<StrongholdTeamInfo> BuildFullRobotTeams(int teamCount, int plugin1PerTeam, int runeId, int subRuneId) =>
            Enumerable.Range(1, teamCount).Select(teamId => new StrongholdTeamInfo
            {
                Id = teamId,
                CaptainPos = 1,
                FirstPos = 1,
                RuneId = teamId == 1 ? runeId : 0,
                SubRuneId = teamId == 1 ? subRuneId : 0,
                CharacterInfos = distinctRobots.Select((robot, idx) => new StrongholdCharacterInfo
                {
                    Id = robot.CharacterId,
                    RobotId = robot.Id,
                    Pos = idx + 1
                }).ToList(),
                PluginInfos = plugin1PerTeam > 0
                    ? [new StrongholdPluginInfo { Id = 1, Count = plugin1PerTeam }]
                    : []
            }).ToList();

        long uid = 49_510;
        Player player = CreateDrawCompatibilityPlayer(uid);
        player.PlayerData.Level = 120;
        Character roster = CreateDrawCompatibilityCharacter(uid);
        // Owned character at Lv 80 Quality 3 Grade 1 plus an intentionally malformed character (Grade 0) to verify TryCalculate safety.
        roster.Characters =
        [
            new CharacterData { Id = 1_021_001, Level = 80, Quality = 3, Grade = 1 },
            new CharacterData { Id = 1_031_001, Level = 1, Quality = 1, Grade = 0 }
        ];
        using LoopbackSessionHarness h = new(roster, player,
            CreateDrawCompatibilityInventory(uid, []), "stronghold-prefight");
        h.Session.stage = CreateLoginAccountCompatibilityStage(uid);
        prepare.Invoke(null, [player]);

        StrongholdState state = player.Stronghold;
        AssertEqual(2, state.LevelId, "level 120 commandant enters Pioneer Battle");
        StrongholdGroupStageData deepHive = state.GroupStageDatas.Single(data => data.Id == 152);
        AssertEqual(5, deepHive.StageIds.Count, "Abyssal Mountain Deep Hive allocates 5 stages");
        AssertEqual(5, deepHive.StageBuffId.Count, "EnsureGroups populates per-stage environmental StageBuffId");
        AssertEqual(86, deepHive.StageBuffId[(int)deepHive.StageIds[0]], "slot 1 environmental buff is Physical DMG Boost III (86)");
        AssertEqual(87, deepHive.StageBuffId[(int)deepHive.StageIds[1]], "slot 2 environmental buff is Fire DMG Boost III (87)");
        AssertEqual(106, deepHive.SupportId, "activity 79 (79 % 3 == 1) selects SupportId 106");

        // Legacy saved document with empty StageBuffId and missing SupportId must be backfilled on login and persisted.
        deepHive.StageBuffId.Clear();
        deepHive.SupportId = 0;
        prepare.Invoke(null, [player]);
        AssertEqual(5, deepHive.StageBuffId.Count, "PrepareLogin backfills missing StageBuffId on existing saves");
        AssertEqual(106, deepHive.SupportId, "PrepareLogin backfills missing SupportId on existing saves");
        Player persisted = BsonSerializer.Deserialize<Player>(playerSaves.LastReplacement!.ToBson());
        StrongholdGroupStageData reloadedDeepHive = persisted.Stronghold.GroupStageDatas.Single(data => data.Id == 152);
        AssertEqual(86, reloadedDeepHive.StageBuffId[(int)deepHive.StageIds[0]], "backfilled StageBuffId survives BSON reload");
        AssertEqual(106, reloadedDeepHive.SupportId, "backfilled SupportId survives BSON reload");

        state.FinishGroupIds = [112, 118, 124, 130, 149];
        int packetId = 49_520;

        // 1) SetStrongholdFightTeamRequest rejects invalid plugins (negative, unknown, over CountLimit, over chapter MaxElectricUse).
        void RejectTeam(List<StrongholdTeamInfo> teams, string label)
        {
            InvokeRegisteredRequestHandler(nameof(SetStrongholdFightTeamRequest), h.Session, packetId,
                new SetStrongholdFightTeamRequest { Id = 152, TeamInfos = teams });
            AssertEqual(20113030, ReadStrongholdResponse<SetStrongholdFightTeamResponse>(h, packetId++, out _).Code, label);
        }
        StrongholdTeamInfo SingleTeam(params StrongholdPluginInfo[] plugins) => new()
        {
            Id = 1,
            CharacterInfos = [new StrongholdCharacterInfo { Id = 1_021_001, Pos = 1 }],
            PluginInfos = plugins.ToList()
        };
        RejectTeam([SingleTeam(new StrongholdPluginInfo { Id = 1, Count = -1 })], "reject negative plugin count");
        RejectTeam([SingleTeam(new StrongholdPluginInfo { Id = 999, Count = 1 })], "reject unknown plugin id");
        RejectTeam([SingleTeam(new StrongholdPluginInfo { Id = 1, Count = 51 })], "reject plugin exceeding CountLimit 50");
        RejectTeam([SingleTeam(new StrongholdPluginInfo { Id = 1, Count = 50 }, new StrongholdPluginInfo { Id = 2, Count = 31 })],
            "reject plugin electric cost 810 exceeding Chapter 6 MaxElectricUse 800");

        // 2) Valid partial team on Deep Hive (152): MonsterLevel fallback, BaseBuff, both StageBuffs, EnvBuff, Rune/SubRune, Plugins.
        InvokeRegisteredRequestHandler(nameof(SetStrongholdFightTeamRequest), h.Session, packetId,
            new SetStrongholdFightTeamRequest
            {
                Id = 152,
                TeamInfos =
                [
                    new StrongholdTeamInfo
                    {
                        Id = 1,
                        RuneId = 1, // Constrict -> 200070
                        SubRuneId = 2, // Convergent -> 200072
                        CharacterInfos = [new StrongholdCharacterInfo { Id = 1_021_001, Pos = 1 }],
                        PluginInfos = [new StrongholdPluginInfo { Id = 1, Count = 50 }, new StrongholdPluginInfo { Id = 2, Count = 4 }] // 540 <= 800
                    }
                ]
            });
        AssertEqual(0, ReadStrongholdResponse<SetStrongholdFightTeamResponse>(h, packetId++, out _).Code, "accept valid plugins within electric cap");

        uint stage1 = deepHive.StageIds[0];
        InvokeRegisteredRequestHandler(nameof(PreFightRequest), h.Session, packetId,
            new PreFightRequest { PreFightData = new() { StageId = stage1, CardIds = [1_021_001], CaptainPos = 1, FirstFightPos = 1 } });
        PreFightResponse pre1 = ReadStrongholdResponse<PreFightResponse>(h, packetId++, out _);
        AssertEqual(0, pre1.Code, "Abyssal Mountain Deep Hive slot 1 PreFight succeeds");
        AssertEqual("1000,1000,1000", string.Join(",", pre1.FightData.MonsterLevel ?? []),
            "Abyssal Mountain Deep Hive inherits fallback MonsterLevel [1000,1000,1000] instead of empty");

        List<int> events1 = EventIdsOf(pre1);
        AssertEqual(true, events1.Contains(32033), "BaseBuff 23 (Berserk 3) applied");
        AssertEqual(true, events1.Contains(200160), "BaseBuff 67 (Penetration) applied");
        AssertEqual(true, events1.Contains(200146), "BaseBuff 246 (Surging Red Tide) applied");
        AssertEqual(true, events1.Contains(200147), "StageBuff 247 (Hands of the Dead) active before SP-01 clear");
        AssertEqual(true, events1.Contains(200148), "StageBuff 248 (Red Dominator) active before SP-02 clear");
        AssertEqual(true, events1.Contains(200034), "Stage environmental Buff 86 (Physical DMG Boost III) applied");
        AssertEqual(true, events1.Contains(200070), "Rune 1 (Constrict) applied");
        AssertEqual(true, events1.Contains(200072), "SubRune 2 (Convergent) applied");
        AssertEqual(false, events1.Contains(200133), "Perfect Tactics Support 106 inactive with incomplete teams");

        List<(int Id, int Level)> leveled1 = LeveledEventsOf(pre1);
        AssertEqual(true, leveled1.Contains((200021, 50)), "Plugin 1 (Attack Add-on) level 50 in FightEventsWithLevel");
        AssertEqual(true, leveled1.Contains((200022, 4)), "Plugin 2 (HP Add-on) level 4 in FightEventsWithLevel");

        // 3) Defensive guard on legacy/out-of-band FightTeamInfos: duplicate int.MaxValue+1 must not overflow and must respect 800 electric budget.
        state.FightTeamInfos[152][0].PluginInfos =
        [
            new StrongholdPluginInfo { Id = 1, Count = int.MaxValue },
            new StrongholdPluginInfo { Id = 1, Count = 1 },
            new StrongholdPluginInfo { Id = 2, Count = 40 }
        ];
        InvokeRegisteredRequestHandler(nameof(PreFightRequest), h.Session, packetId,
            new PreFightRequest { PreFightData = new() { StageId = stage1, CardIds = [1_021_001], CaptainPos = 1, FirstFightPos = 1 } });
        PreFightResponse preOverflowGuard = ReadStrongholdResponse<PreFightResponse>(h, packetId++, out _);
        AssertEqual(0, preOverflowGuard.Code, "duplicate int.MaxValue PluginInfos does not overflow");
        List<(int Id, int Level)> leveledGuarded = LeveledEventsOf(preOverflowGuard);
        AssertEqual(true, leveledGuarded.Contains((200021, 50)), "Plugin 1 clamped to CountLimit 50 (500 electric)");
        AssertEqual(true, leveledGuarded.Contains((200022, 30)), "Plugin 2 capped to remaining 300 electric (30 stacks) of Chapter 6's 800 budget");

        // 4) Progressive SP-01 (150) and SP-02 (151) clears remove 247 (200147) then 248 (200148); mismatched SubRune rejected.
        state.FinishGroupIds.Add(150);
        InvokeRegisteredRequestHandler(nameof(SetStrongholdFightTeamRequest), h.Session, packetId,
            new SetStrongholdFightTeamRequest
            {
                Id = 152,
                TeamInfos = BuildFullRobotTeams(5, plugin1PerTeam: 0, runeId: 1, subRuneId: 4) // SubRune 4 belongs to Rune 2
            });
        AssertEqual(0, ReadStrongholdResponse<SetStrongholdFightTeamResponse>(h, packetId++, out _).Code, "set full unboosted teams on Deep Hive");
        InvokeRegisteredRequestHandler(nameof(PreFightRequest), h.Session, packetId,
            new PreFightRequest { PreFightData = new() { StageId = stage1, CardIds = [1_021_001], CaptainPos = 1, FirstFightPos = 1 } });
        PreFightResponse preAfterSp1 = ReadStrongholdResponse<PreFightResponse>(h, packetId++, out _);
        AssertEqual(0, preAfterSp1.Code, "PreFight after SP-01 clear succeeds");
        List<int> eventsAfterSp1 = EventIdsOf(preAfterSp1);
        AssertEqual(false, eventsAfterSp1.Contains(200147), "StageBuff 247 removed once SP-01 (150) is cleared");
        AssertEqual(true, eventsAfterSp1.Contains(200148), "StageBuff 248 still active while SP-02 (151) is uncleared");
        AssertEqual(true, eventsAfterSp1.Contains(200070), "Rune 1 active");
        AssertEqual(false, eventsAfterSp1.Contains(200075), "mismatched SubRune 4 is not applied under Rune 1");
        AssertEqual(false, eventsAfterSp1.Contains(200133), "Perfect Tactics Support 106 inactive when average ability < 8000");

        state.FinishGroupIds.Add(151);
        InvokeRegisteredRequestHandler(nameof(PreFightRequest), h.Session, packetId,
            new PreFightRequest { PreFightData = new() { StageId = stage1, CardIds = [1_021_001], CaptainPos = 1, FirstFightPos = 1 } });
        PreFightResponse preAfterSp2 = ReadStrongholdResponse<PreFightResponse>(h, packetId++, out _);
        AssertEqual(0, preAfterSp2.Code, "PreFight after SP-02 clear succeeds");
        List<int> eventsAfterSp2 = EventIdsOf(preAfterSp2);
        AssertEqual(false, eventsAfterSp2.Contains(200147), "StageBuff 247 remains removed after SP-02 clear");
        AssertEqual(false, eventsAfterSp2.Contains(200148), "StageBuff 248 (Red Dominator) removed once SP-02 (151) is cleared");

        // 5) Stage 2 (slot 2) uses Team 2's Rune/SubRune/Plugins and Fire DMG Boost III (87 -> 200035), not Team 1's.
        StrongholdGroupInfo deepHiveProgress = state.GroupInfos.FirstOrDefault(info => info.Id == 152) ?? new StrongholdGroupInfo { Id = 152 };
        if (!state.GroupInfos.Contains(deepHiveProgress)) state.GroupInfos.Add(deepHiveProgress);
        deepHiveProgress.FinishStageIds = [(int)stage1];
        List<StrongholdTeamInfo> multiStageTeams = BuildFullRobotTeams(5, plugin1PerTeam: 0, runeId: 1, subRuneId: 2);
        multiStageTeams[0].PluginInfos = [new StrongholdPluginInfo { Id = 1, Count = 10 }];
        multiStageTeams[1].RuneId = 3; // Gravity -> 200078
        multiStageTeams[1].SubRuneId = 7; // Stimulation -> 200080
        multiStageTeams[1].PluginInfos = [new StrongholdPluginInfo { Id = 2, Count = 6 }];
        InvokeRegisteredRequestHandler(nameof(SetStrongholdFightTeamRequest), h.Session, packetId,
            new SetStrongholdFightTeamRequest { Id = 152, TeamInfos = multiStageTeams });
        AssertEqual(0, ReadStrongholdResponse<SetStrongholdFightTeamResponse>(h, packetId++, out _).Code, "set multi-stage teams on Deep Hive");
        uint stage2 = deepHive.StageIds[1];
        InvokeRegisteredRequestHandler(nameof(PreFightRequest), h.Session, packetId,
            new PreFightRequest { PreFightData = new() { StageId = stage2, CardIds = [1_021_001], CaptainPos = 1, FirstFightPos = 1 } });
        PreFightResponse preStage2 = ReadStrongholdResponse<PreFightResponse>(h, packetId++, out _);
        AssertEqual(0, preStage2.Code, "Abyssal Mountain Deep Hive stage 2 PreFight succeeds");
        List<int> eventsStage2 = EventIdsOf(preStage2);
        AssertEqual(true, eventsStage2.Contains(200035), "stage 2 gets environmental Buff 87 (Fire DMG Boost III)");
        AssertEqual(false, eventsStage2.Contains(200034), "stage 2 does not inherit stage 1's Physical DMG Boost III");
        AssertEqual(true, eventsStage2.Contains(200078) && eventsStage2.Contains(200080), "stage 2 uses Team 2's Rune 3 and SubRune 7");
        AssertEqual(false, eventsStage2.Contains(200070), "stage 2 does not use Team 1's Rune 1");
        List<(int Id, int Level)> leveledStage2 = LeveledEventsOf(preStage2);
        AssertEqual(true, leveledStage2.Contains((200022, 6)), "stage 2 uses Team 2's Plugin 2 (6 stacks)");
        AssertEqual(false, leveledStage2.Any(entry => entry.Id == 200021), "stage 2 does not use Team 1's Plugin 1");
        deepHiveProgress.FinishStageIds.Clear();

        // 6) Owned character + plugin ability tips Support from inactive to active within chapter electric cap (Stratum 124: RequireAbility 4000, MaxElectricUse 1000).
        StrongholdGroupStageData stratum = state.GroupStageDatas.Single(data => data.Id == 124);
        state.FinishGroupIds.Remove(124);
        List<StrongholdTeamInfo> BuildOwnedMixedTeams(int plugin1PerTeam) =>
            Enumerable.Range(1, 5).Select(teamId => new StrongholdTeamInfo
            {
                Id = teamId,
                CaptainPos = 1,
                FirstPos = 1,
                CharacterInfos =
                [
                    new StrongholdCharacterInfo { Id = 1_021_001, Pos = 1 }, // owned character path
                    new StrongholdCharacterInfo { Id = 1_031_001, Pos = 2 }, // malformed owned character (Grade 0) -> safe 0 BP
                    new StrongholdCharacterInfo { Id = distinctRobots[0].CharacterId, RobotId = distinctRobots[0].Id, Pos = 3 }
                ],
                PluginInfos = plugin1PerTeam > 0 ? [new StrongholdPluginInfo { Id = 1, Count = plugin1PerTeam }] : []
            }).ToList();

        // Without plugins: (owned + 0 + ~4000) / 3 < 4000 -> Support 127 inactive.
        InvokeRegisteredRequestHandler(nameof(SetStrongholdFightTeamRequest), h.Session, packetId,
            new SetStrongholdFightTeamRequest { Id = 124, TeamInfos = BuildOwnedMixedTeams(plugin1PerTeam: 0) });
        AssertEqual(0, ReadStrongholdResponse<SetStrongholdFightTeamResponse>(h, packetId++, out _).Code, "set unboosted mixed owned/robot teams on Stratum");
        InvokeRegisteredRequestHandler(nameof(PreFightRequest), h.Session, packetId,
            new PreFightRequest { PreFightData = new() { StageId = stratum.StageIds[0], CardIds = [1_021_001], CaptainPos = 1, FirstFightPos = 1 } });
        PreFightResponse preStratumLow = ReadStrongholdResponse<PreFightResponse>(h, packetId++, out _);
        AssertEqual(0, preStratumLow.Code, "Stratum PreFight without plugins succeeds");
        AssertEqual("900,900,900", string.Join(",", preStratumLow.FightData.MonsterLevel ?? []),
            "authoritative StageLevelControl [900,900,900] is preserved untouched");
        AssertEqual(false, EventIdsOf(preStratumLow).Contains(200133), "Support 127 inactive before plugin BP boost");

        // Equip 20 stacks per team (5 * 20 * 10 = 1000 == MaxElectricUse 1000) -> +1000 BP/member pushes average above 4000!
        // Note: make pos 2 a valid trial robot so base average is ~3400 and +1000 pushes it to ~4400 >= 4000.
        List<StrongholdTeamInfo> BuildTippingTeams(int plugin1PerTeam) =>
            Enumerable.Range(1, 5).Select(teamId => new StrongholdTeamInfo
            {
                Id = teamId,
                CaptainPos = 1,
                FirstPos = 1,
                CharacterInfos =
                [
                    new StrongholdCharacterInfo { Id = 1_021_001, Pos = 1 },
                    new StrongholdCharacterInfo { Id = distinctRobots[0].CharacterId, RobotId = distinctRobots[0].Id, Pos = 2 },
                    new StrongholdCharacterInfo { Id = distinctRobots[1].CharacterId, RobotId = distinctRobots[1].Id, Pos = 3 }
                ],
                PluginInfos = plugin1PerTeam > 0 ? [new StrongholdPluginInfo { Id = 1, Count = plugin1PerTeam }] : []
            }).ToList();

        InvokeRegisteredRequestHandler(nameof(SetStrongholdFightTeamRequest), h.Session, packetId,
            new SetStrongholdFightTeamRequest { Id = 124, TeamInfos = BuildTippingTeams(plugin1PerTeam: 0) });
        AssertEqual(0, ReadStrongholdResponse<SetStrongholdFightTeamResponse>(h, packetId++, out _).Code, "set tipping teams without plugins");
        InvokeRegisteredRequestHandler(nameof(PreFightRequest), h.Session, packetId,
            new PreFightRequest { PreFightData = new() { StageId = stratum.StageIds[0], CardIds = [1_021_001], CaptainPos = 1, FirstFightPos = 1 } });
        PreFightResponse preTipOff = ReadStrongholdResponse<PreFightResponse>(h, packetId++, out _);
        AssertEqual(false, EventIdsOf(preTipOff).Contains(200133), "Support 127 inactive when owned+robot average BP < 4000");

        InvokeRegisteredRequestHandler(nameof(SetStrongholdFightTeamRequest), h.Session, packetId,
            new SetStrongholdFightTeamRequest { Id = 124, TeamInfos = BuildTippingTeams(plugin1PerTeam: 20) });
        AssertEqual(0, ReadStrongholdResponse<SetStrongholdFightTeamResponse>(h, packetId++, out _).Code, "set tipping teams with 20 plugins/team (1000 electric)");
        InvokeRegisteredRequestHandler(nameof(PreFightRequest), h.Session, packetId,
            new PreFightRequest { PreFightData = new() { StageId = stratum.StageIds[0], CardIds = [1_021_001], CaptainPos = 1, FirstFightPos = 1 } });
        PreFightResponse preTipOn = ReadStrongholdResponse<PreFightResponse>(h, packetId++, out _);
        AssertEqual(true, EventIdsOf(preTipOn).Contains(200133), "plugin BP boost flips Support 127 (Buff 233 -> 200133) from inactive to active");

        // 7) Distinct activity rotation: ActivityId 81 (81 % 3 == 0 -> slot 3) rotates Deep Hive BaseBuff/StageBuff/SupportId.
        state.ActivityId = 81;
        state.FinishGroupIds.Remove(150);
        state.FinishGroupIds.Remove(151);
        prepare.Invoke(null, [player]);
        AssertEqual(136, deepHive.SupportId, "activity 81 (slot 3) rotates Deep Hive SupportId to 136");
        InvokeRegisteredRequestHandler(nameof(SetStrongholdFightTeamRequest), h.Session, packetId,
            new SetStrongholdFightTeamRequest
            {
                Id = 152,
                TeamInfos = BuildFullRobotTeams(5, plugin1PerTeam: 16, runeId: 3, subRuneId: 7) // 5 * 16 * 10 = 800 <= MaxElectricUse 800
            });
        AssertEqual(0, ReadStrongholdResponse<SetStrongholdFightTeamResponse>(h, packetId++, out _).Code, "set teams on activity 81 Deep Hive within 800 electric cap");
        InvokeRegisteredRequestHandler(nameof(PreFightRequest), h.Session, packetId,
            new PreFightRequest { PreFightData = new() { StageId = stage1, CardIds = [1_021_001], CaptainPos = 1, FirstFightPos = 1 } });
        PreFightResponse preRot = ReadStrongholdResponse<PreFightResponse>(h, packetId++, out _);
        AssertEqual(0, preRot.Code, "activity 81 Deep Hive PreFight succeeds");
        List<int> rotEvents = EventIdsOf(preRot);
        AssertEqual(true, rotEvents.Contains(200161), "activity 81 rotates BaseBuff to 265 (Dimensional Vortex -> 200161)");
        AssertEqual(false, rotEvents.Contains(200146), "activity 79 BaseBuff 246 is not active in activity 81");
        AssertEqual(true, rotEvents.Contains(200148), "activity 81 StageBuff 268 (Dominator -> 200148) active");
        AssertEqual(true, rotEvents.Contains(200162), "activity 81 StageBuff 266 (Gradual Underlocking -> 200162) active");

        // 8) Cloud Island Deep Hive slot 5 (30202676/30202683, also missing from StageLevelControl) gets [1000,1000,1000] from Group 149.
        StrongholdGroupStageData cloudIsland = state.GroupStageDatas.Single(data => data.Id == 149);
        state.FinishGroupIds.Remove(149);
        StrongholdGroupInfo cloudProgress = state.GroupInfos.FirstOrDefault(info => info.Id == 149) ?? new StrongholdGroupInfo { Id = 149 };
        if (!state.GroupInfos.Contains(cloudProgress)) state.GroupInfos.Add(cloudProgress);
        cloudProgress.FinishStageIds = cloudIsland.StageIds.Take(4).Select(id => (int)id).ToList();
        InvokeRegisteredRequestHandler(nameof(SetStrongholdFightTeamRequest), h.Session, packetId,
            new SetStrongholdFightTeamRequest
            {
                Id = 149,
                TeamInfos = BuildFullRobotTeams(5, plugin1PerTeam: 0, runeId: 0, subRuneId: 0)
            });
        AssertEqual(0, ReadStrongholdResponse<SetStrongholdFightTeamResponse>(h, packetId++, out _).Code, "set teams on Cloud Island slot 5");
        InvokeRegisteredRequestHandler(nameof(PreFightRequest), h.Session, packetId,
            new PreFightRequest { PreFightData = new() { StageId = cloudIsland.StageIds[4], CardIds = [1_021_001], CaptainPos = 1, FirstFightPos = 1 } });
        PreFightResponse preCloud5 = ReadStrongholdResponse<PreFightResponse>(h, packetId++, out _);
        AssertEqual(0, preCloud5.Code, "Cloud Island Deep Hive slot 5 PreFight succeeds");
        AssertEqual("1000,1000,1000", string.Join(",", preCloud5.FightData.MonsterLevel ?? []),
            "Cloud Island Deep Hive slot 5 inherits Group 149's [1000,1000,1000] MonsterLevel");
        AssertEqual(true, EventIdsOf(preCloud5).Contains(200038), "Cloud Island slot 5 environmental buff 90 (Dark DMG Boost III) applied");

        Console.WriteLine("Stronghold PreFight compatibility: MonsterLevel fallback and battle buffs passed.");
    }
}
