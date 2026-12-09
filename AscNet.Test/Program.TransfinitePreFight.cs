using System.Globalization;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.fuben.transfinite;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;

namespace AscNet.Test;

internal partial class Program
{
    // Player report: Clash Reflection (Transfinite) mobs (e.g. Fission Zone Amberia) had abnormal DEF/elemental RES
    // because PreFightResponse omitted TransfiniteStageGroup/TransfiniteStage StrengthenId FightEvents (which attach
    // EnemyBornMagic 764367/764492 and BornMagic 764325), as well as Records energy and AttrRateTable HP carryover.
    private static void ValidateTransfinitePreFightCompatibility()
    {
        PacketFactory.LoadPacketHandlers();
        using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForDailySignInCompatibility(out _, out _, out _);

        Dictionary<int, TransfiniteStageGroupTable> groups = TableReaderV2.Parse<TransfiniteStageGroupTable>()
            .ToDictionary(row => row.StageGroupId);
        Dictionary<int, TransfiniteStageTable> stages = TableReaderV2.Parse<TransfiniteStageTable>()
            .ToDictionary(row => row.StageId);
        Dictionary<int, TransfiniteStrengthenTable> strengthens = TableReaderV2.Parse<TransfiniteStrengthenTable>()
            .ToDictionary(row => row.StrengthenId);
        TransfiniteActivityTable activity = TableReaderV2.Parse<TransfiniteActivityTable>().First();
        TransfiniteRegionTable seniorRegion = TableReaderV2.Parse<TransfiniteRegionTable>()
            .Single(row => row.RegionId == 2);
        TransfiniteRotateGroupTable seniorRotate = TableReaderV2.Parse<TransfiniteRotateGroupTable>()
            .Single(row => row.RotateGroupId == seniorRegion.RotateGroupId);
        TransfiniteIslandTable seniorIsland = TableReaderV2.Parse<TransfiniteIslandTable>()
            .Single(row => row.Id == seniorRegion.IslandId);

        // Two distinct zones with distinct strengthen events: an Outlier/Island zone and a High Power rotation zone.
        TransfiniteStageGroupTable rotationGroup = groups[seniorRotate.StageGroupId[0]];
        TransfiniteStageGroupTable islandGroup = seniorIsland.StageGroupId
            .Select(id => groups[id])
            .First(group => group.StrengthenId != rotationGroup.StrengthenId && group.StageId.Count >= 9);

        List<int> ExpectedEvents(TransfiniteStageGroupTable group, int stageId)
        {
            List<int> result = [];
            HashSet<int> seen = [];
            foreach (int strengthenId in stages[stageId].StrengthenId.Prepend(group.StrengthenId))
            {
                if (strengthens.TryGetValue(strengthenId, out TransfiniteStrengthenTable? row)
                    && row.EventId > 0
                    && seen.Add(row.EventId))
                {
                    result.Add(row.EventId);
                }
            }
            return result;
        }

        static List<int> ReadEventIds(PreFightResponse response) =>
            response.FightData.EventIds
                .Select(entry => Convert.ToInt32((object)entry, CultureInfo.InvariantCulture))
                .ToList();

        static Dictionary<string, int> ReadRecords(PreFightResponse response)
        {
            Dictionary<string, int> result = [];
            if (response.FightData.Records is IDictionary<object, object> map)
                foreach (KeyValuePair<object, object> kv in map)
                    result[Convert.ToString(kv.Key, CultureInfo.InvariantCulture) ?? ""] = Convert.ToInt32(kv.Value, CultureInfo.InvariantCulture);
            return result;
        }

        static Dictionary<int, int> ReadAttrRateTable(PreFightResponse response, int slot)
        {
            object npcObj = response.FightData.RoleData[0].NpcData[slot];
            object? raw = npcObj is IDictionary<object, object> npcMap
                ? npcMap.FirstOrDefault(kv => string.Equals(Convert.ToString(kv.Key, CultureInfo.InvariantCulture), "AttrRateTable", StringComparison.Ordinal)).Value
                : npcObj.GetType().GetProperty("AttrRateTable")?.GetValue(npcObj);
            Dictionary<int, int> result = [];
            if (raw is IDictionary<object, object> map)
                foreach (KeyValuePair<object, object> kv in map)
                    result[Convert.ToInt32(kv.Key, CultureInfo.InvariantCulture)] = Convert.ToInt32(kv.Value, CultureInfo.InvariantCulture);
            return result;
        }

        const long uid = 48_980;
        Player player = CreateDrawCompatibilityPlayer(uid);
        player.PlayerData.Level = 120;
        player.Transfinite = new TransfiniteState
        {
            ActivityId = activity.Id,
            ActivityAuthorizedUntil = long.MaxValue,
            CircleId = 1,
            RegionId = seniorRegion.RegionId,
            ScoreRewardGroupId = seniorRegion.ScoreRewardGroupId,
            StageGroupId = rotationGroup.StageGroupId
        };
        Character character = CreateDrawCompatibilityCharacter(uid);
        character.Characters = [new CharacterData { Id = 1 }, new CharacterData { Id = 2 }, new CharacterData { Id = 3 }];

        using LoopbackSessionHarness h = new(character, player, CreateDrawCompatibilityInventory(uid, []), "transfinite-prefight");
        int packetId = 48_800;

        // Zone 1: Outlier/Island zone progression (stage 1 -> settle/confirm -> stage 2 -> rechallenge retry -> wrong-stage boundary).
        InvokeRegisteredRequestHandler(nameof(TransfiniteSetTeamRequest), h.Session, packetId,
            new TransfiniteSetTeamRequest
            {
                StageGroupId = islandGroup.StageGroupId,
                ResetStageIndex = true,
                TeamInfo = new TransfiniteTeamInfo { CharacterIdList = [1, 2, 3], CaptainPos = 1, FirstFightPos = 1 }
            });
        AssertEqual(0, ReadResponsePayload<TransfiniteSetTeamResponse>(h, packetId++, nameof(TransfiniteSetTeamResponse),
            "Transfinite PreFight island SetTeam").Code, "island SetTeam code");

        int islandStage1 = islandGroup.StageId[0];
        InvokeRegisteredRequestHandler(nameof(PreFightRequest), h.Session, packetId,
            new PreFightRequest { PreFightData = new() { StageId = (uint)islandStage1, CardIds = [1, 2, 3], RobotIds = [] } });
        PreFightResponse stage1PreFight = ReadResponsePayload<PreFightResponse>(h, packetId++, nameof(PreFightResponse),
            "Transfinite island stage 1 PreFight");
        AssertEqual(0, stage1PreFight.Code, "island stage 1 PreFight code");
        List<int> expectedIslandStage1Events = ExpectedEvents(islandGroup, islandStage1);
        AssertEqual(true, expectedIslandStage1Events.Count >= 2, "island stage 1 has zone and stage strengthen events");
        AssertEqual(string.Join(',', expectedIslandStage1Events), string.Join(',', ReadEventIds(stage1PreFight)),
            "island stage 1 EventIds order matches group then stage TransfiniteStrengthen");
        AssertEqual(0, ReadRecords(stage1PreFight).Count, "stage 1 PreFight Records starts empty");
        for (int slot = 0; slot < 3; slot++)
            AssertEqual(0, ReadAttrRateTable(stage1PreFight, slot).Count, $"stage 1 slot {slot} AttrRateTable starts empty");

        // Settle stage 1 with damaged (55%), sub-1% survivor (5/1000 -> 1%), and defeated (0/1000 -> 0%) characters.
        InvokeRegisteredRequestHandler(nameof(FightSettleRequest), h.Session, packetId,
            new FightSettleRequest
            {
                Result = new FightSettleResult
                {
                    StageId = (uint)islandStage1,
                    FightId = stage1PreFight.FightData.FightId,
                    IsWin = true,
                    LeftTime = 12,
                    NpcHpInfo = new()
                    {
                        [10] = new NpcHp
                        {
                            CharacterId = 1, Type = 1, BuffIds = [],
                            AttrTable = new()
                            {
                                [1] = new Dictionary<object, object> { ["Value"] = 55, ["MaxValue"] = 100 },
                                [2] = new Dictionary<object, object> { ["Value"] = 37 }
                            }
                        },
                        [11] = new NpcHp
                        {
                            CharacterId = 2, Type = 1, BuffIds = [],
                            AttrTable = new()
                            {
                                [1] = new Dictionary<object, object> { ["Value"] = 5, ["MaxValue"] = 1000 },
                                [2] = new Dictionary<object, object> { ["Value"] = 12 }
                            }
                        },
                        [12] = new NpcHp
                        {
                            CharacterId = 3, Type = 1, BuffIds = [],
                            AttrTable = new()
                            {
                                [1] = new Dictionary<object, object> { ["Value"] = 0, ["MaxValue"] = 1000 },
                                [2] = new Dictionary<object, object> { ["Value"] = 0 }
                            }
                        }
                    }
                }
            });
        AssertEqual(0, ReadResponsePayload<FightSettleResponse>(h, packetId++, nameof(FightSettleResponse),
            "Transfinite island stage 1 settle").Code, "island stage 1 settle code");

        InvokeRegisteredRequestHandler(nameof(TransfiniteConfirmBattleResultRequest), h.Session, packetId,
            new TransfiniteConfirmBattleResultRequest { StageGroupId = islandGroup.StageGroupId });
        TransfiniteConfirmBattleResultResponse stage1Confirm = ReadStrongholdResponse<TransfiniteConfirmBattleResultResponse>(h, packetId++, out _);
        AssertEqual(0, stage1Confirm.Code, "island stage 1 confirm code");

        Player reloaded = BsonSerializer.Deserialize<Player>(player.ToBson());
        AssertEqual(55, reloaded.Transfinite!.BattleInfo!.Result!.CharacterResultList.Single(x => x.CharacterId == 1).HpPercent,
            "BSON reload preserves stage 1 HpPercent");
        AssertEqual(1, reloaded.Transfinite.BattleInfo.Result.CharacterResultList.Single(x => x.CharacterId == 2).HpPercent,
            "BSON reload preserves sub-1% survivor as 1% HP");
        AssertEqual(0, reloaded.Transfinite.BattleInfo.Result.CharacterResultList.Single(x => x.CharacterId == 3).HpPercent,
            "BSON reload preserves defeated character as 0% HP");

        // Failure boundary: requesting already-cleared stage 1 at progress index 1 rejects cleanly.
        InvokeRegisteredRequestHandler(nameof(PreFightRequest), h.Session, packetId,
            new PreFightRequest { PreFightData = new() { StageId = (uint)islandStage1, CardIds = [1, 2, 3], RobotIds = [] } });
        AssertEqual(TransfiniteModule.StageGroupCfgNotFound,
            ReadResponsePayload<PreFightResponse>(h, packetId++, nameof(PreFightResponse), "wrong-stage rejection").Code,
            "cleared stage 1 rejected once progress advances to stage 2");
        AssertEqual(null, h.Session.fight, "rejected PreFight creates no session fight");

        int islandStage2 = islandGroup.StageId[1];
        InvokeRegisteredRequestHandler(nameof(PreFightRequest), h.Session, packetId,
            new PreFightRequest { PreFightData = new() { StageId = (uint)islandStage2, CardIds = [1, 2, 3], RobotIds = [] } });
        PreFightResponse stage2PreFight = ReadResponsePayload<PreFightResponse>(h, packetId++, nameof(PreFightResponse),
            "Transfinite island stage 2 PreFight");
        AssertEqual(0, stage2PreFight.Code, "island stage 2 PreFight code");
        AssertEqual(string.Join(',', ExpectedEvents(islandGroup, islandStage2)), string.Join(',', ReadEventIds(stage2PreFight)),
            "island stage 2 EventIds match TransfiniteStrengthen");
        Dictionary<string, int> stage2Records = ReadRecords(stage2PreFight);
        AssertEqual(37, stage2Records["0"], "stage 2 slot 0 carried energy");
        AssertEqual(12, stage2Records["1"], "stage 2 slot 1 carried energy");
        AssertEqual(0, stage2Records["2"], "stage 2 slot 2 carried energy");
        AssertEqual(5500, ReadAttrRateTable(stage2PreFight, 0)[1], "stage 2 slot 0 AttrRateTable HP basis points");
        AssertEqual(100, ReadAttrRateTable(stage2PreFight, 1)[1], "stage 2 slot 1 sub-1% survivor AttrRateTable HP basis points");
        AssertEqual(0, ReadAttrRateTable(stage2PreFight, 2)[1], "stage 2 slot 2 defeated AttrRateTable HP basis points");

        // Rechallenge retry before Confirm clears pending LastResult and keeps Stage 1's confirmed carryover state.
        InvokeRegisteredRequestHandler(nameof(FightSettleRequest), h.Session, packetId,
            new FightSettleRequest
            {
                Result = new FightSettleResult
                {
                    StageId = (uint)islandStage2,
                    FightId = stage2PreFight.FightData.FightId,
                    IsWin = true,
                    LeftTime = 10,
                    NpcHpInfo = new()
                    {
                        [10] = new NpcHp
                        {
                            CharacterId = 1, Type = 1, BuffIds = [],
                            AttrTable = new()
                            {
                                [1] = new Dictionary<object, object> { ["Value"] = 95, ["MaxValue"] = 100 },
                                [2] = new Dictionary<object, object> { ["Value"] = 80 }
                            }
                        }
                    }
                }
            });
        AssertEqual(0, ReadResponsePayload<FightSettleResponse>(h, packetId++, nameof(FightSettleResponse),
            "stage 2 pending win before retry").Code, "stage 2 pending win code");

        InvokeRegisteredRequestHandler(nameof(PreFightRequest), h.Session, packetId,
            new PreFightRequest { PreFightData = new() { StageId = (uint)islandStage2, CardIds = [1, 2, 3], RobotIds = [] } });
        PreFightResponse stage2Retry = ReadResponsePayload<PreFightResponse>(h, packetId++, nameof(PreFightResponse),
            "stage 2 rechallenge PreFight");
        AssertEqual(0, stage2Retry.Code, "stage 2 rechallenge PreFight code");
        AssertEqual(null, player.Transfinite.BattleInfo!.LastResult, "stage 2 rechallenge clears pending LastResult");
        AssertEqual(37, ReadRecords(stage2Retry)["0"], "stage 2 rechallenge keeps prior confirmed energy");
        AssertEqual(5500, ReadAttrRateTable(stage2Retry, 0)[1], "stage 2 rechallenge keeps prior confirmed HP rate");
        h.Session.fight = null;

        // Zone 2: Distinct High Power rotation group, including multi-affix final stage EventIds.
        int multiAffixIndex = rotationGroup.StageId.FindIndex(id => stages[id].StrengthenId.Count >= 2);
        AssertEqual(true, multiAffixIndex >= 0, "rotation group includes a multi-affix stage");
        int multiAffixStageId = rotationGroup.StageId[multiAffixIndex];
        player.Transfinite.BattleInfo = new TransfiniteBattleState
        {
            StageGroupId = rotationGroup.StageGroupId,
            StageProgressIndex = multiAffixIndex,
            StartStageProgress = 1,
            TeamInfo = new TransfiniteTeamState { CharacterIdList = [1, 2, 3], CaptainPos = 1, FirstFightPos = 1 },
            Result = new TransfiniteBattleResultState()
        };
        InvokeRegisteredRequestHandler(nameof(PreFightRequest), h.Session, packetId,
            new PreFightRequest { PreFightData = new() { StageId = (uint)multiAffixStageId, CardIds = [1, 2, 3], RobotIds = [] } });
        PreFightResponse rotationPreFight = ReadResponsePayload<PreFightResponse>(h, packetId++, nameof(PreFightResponse),
            "rotation multi-affix stage PreFight");
        AssertEqual(0, rotationPreFight.Code, "rotation multi-affix PreFight code");
        List<int> expectedRotationEvents = ExpectedEvents(rotationGroup, multiAffixStageId);
        AssertEqual(true, expectedRotationEvents.Count >= 3, "rotation multi-affix stage has group plus multiple stage events");
        AssertEqual(string.Join(',', expectedRotationEvents), string.Join(',', ReadEventIds(rotationPreFight)),
            "rotation multi-affix EventIds match group then stage TransfiniteStrengthen");
        AssertEqual(false, expectedIslandStage1Events.SequenceEqual(expectedRotationEvents),
            "distinct Transfinite zones derive distinct strengthen EventIds");
    }
}
