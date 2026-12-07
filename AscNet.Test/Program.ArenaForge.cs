using System.Collections;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer;
using AscNet.GameServer.Commands;
using AscNet.GameServer.Game;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.fuben.simulatetrain;
using MessagePack;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Newtonsoft.Json;

namespace AscNet.Test;

internal static partial class Program
{
    public static void ValidateArenaForge()
    {
        // 1. Share-code round-trip (single wave, dual-boss wave, count syntax, multi-wave, ATK/HP buffs).
        const string sampleCode = "AF1:30162552:a3:h4:w1=90030@120x2500000,90210@120x3000000;w2=90610@150x1800000*2";
        AssertEqual(true, ArenaForgeModule.TryParseShareCode(sampleCode, out ArenaForgeSpec? parsed, out string parseError),
            $"valid share code parses ({parseError})");
        AssertEqual(30162552, parsed!.StageId, "parsed StageId");
        AssertEqual(3, parsed.AtkLevel, "parsed AtkLevel");
        AssertEqual(4, parsed.HpLevel, "parsed HpLevel");
        AssertEqual(2, parsed.Waves.Count, "parsed wave count");
        AssertEqual(2, parsed.Waves[0].Enemies.Count, "wave 1 distinct enemy entries");
        AssertEqual(90030, parsed.Waves[0].Enemies[0].NpcId, "wave 1 enemy 1 NpcId");
        AssertEqual(120, parsed.Waves[0].Enemies[0].Level, "wave 1 enemy 1 Level");
        AssertEqual(2_500_000, parsed.Waves[0].Enemies[0].Hp, "wave 1 enemy 1 Hp");
        AssertEqual(1, parsed.Waves[0].Enemies[0].Count, "wave 1 enemy 1 Count");
        AssertEqual(2, parsed.Waves[1].Enemies[0].Count, "wave 2 enemy Count");
        AssertEqual(sampleCode, ArenaForgeModule.FormatShareCode(parsed), "canonical share-code round-trip");

        // Explicit *1 normalizes away on FormatShareCode.
        const string verboseCode = "af1:30162562:A0:H6:W1=90030@1X1*1;w2=90210@2000x500000000;w3=90610@80x500000*8";
        AssertEqual(true, ArenaForgeModule.TryParseShareCode(verboseCode, out ArenaForgeSpec? boundarySpec, out string boundaryError),
            $"boundary share code parses ({boundaryError})");
        AssertEqual("AF1:30162562:a0:h6:w1=90030@1x1;w2=90210@2000x500000000;w3=90610@80x500000*8",
            ArenaForgeModule.FormatShareCode(boundarySpec!), "boundary share code canonicalizes");

        // 2. Invalid share-code rejections.
        string[] invalidCodes =
        [
            "",
            "   ",
            "AF2:30162552:a0:h0:w1=90030@80x100000",
            "AF1:30162551:a0:h0:w1=90030@80x100000", // below min balance stage
            "AF1:30162563:a0:h0:w1=90030@80x100000", // above max balance stage
            "AF1:30162552:a7:h0:w1=90030@80x100000", // ATK > 6
            "AF1:30162552:a0:h7:w1=90030@80x100000", // HP > 6
            "AF1:30162552:a-1:h0:w1=90030@80x100000", // negative ATK
            "AF1:30162552:a0:h0:w1=", // empty wave
            "AF1:30162552:a0:h0:w2=90030@80x100000", // non-sequential wave
            "AF1:30162552:a0:h0:w1=90030@80x100000;w2=90030@80x100000;w3=90030@80x100000;w4=90030@80x100000", // 4 waves
            "AF1:30162552:a0:h0:w1=90030@80x100000*9", // > 8 enemies in wave
            "AF1:30162552:a0:h0:w1=90030@80x100000*5,90210@80x100000*4", // sum > 8 enemies
            "AF1:30162552:a0:h0:w1=0@80x100000", // NpcId == 0
            "AF1:30162552:a0:h0:w1=90030@0x100000", // Level == 0
            "AF1:30162552:a0:h0:w1=90030@2001x100000", // Level > 2000
            "AF1:30162552:a0:h0:w1=90030@80x0", // Hp == 0
            "AF1:30162552:a0:h0:w1=90030@80x500000001", // Hp > 500_000_000
            "AF1:30162552:a0:h0:w1=90030@80x100000*0", // Count == 0
        ];
        foreach (string badCode in invalidCodes)
        {
            AssertEqual(false, ArenaForgeModule.TryParseShareCode(badCode, out ArenaForgeSpec? badSpec, out string err),
                $"invalid code rejected: '{badCode}'");
            AssertEqual(null, badSpec, $"rejected code outputs null spec: '{badCode}'");
            AssertEqual(true, !string.IsNullOrWhiteSpace(err), $"rejected code provides error message: '{badCode}'");
        }

        // Authoritative SimulateTrain buff lookup for assertion.
        Dictionary<int, int> atkBuffByLevel = TableReaderV2.Parse<SimulateTrainAtkTable>().ToDictionary(r => r.AtkLevel, r => r.AtkBuffId);
        Dictionary<int, int> hpBuffByLevel = TableReaderV2.Parse<SimulateTrainHpTable>().ToDictionary(r => r.HpLevel, r => r.HpBuffId);

        const long playerId = 99_260;
        Character character = CreateDrawCompatibilityCharacter(playerId);
        character.Characters.Add(new CharacterData { Id = 1_011_002, Level = 80, Ability = 6_500 });
        using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForBiancaCompatibility(
            out RecordingMongoCollectionProxy<Player> playerSaves, out _, out _, out _);
        using LoopbackSessionHarness harness = new(character, CreateDrawCompatibilityPlayer(playerId),
            CreateDrawCompatibilityInventory(playerId, []), "arena-forge");
        harness.Session.stage = CreateLoginAccountCompatibilityStage(playerId);

        int packetId = 900;
        List<Packet.Push> pushes = [];
        T Call<T>(string name, object? request)
        {
            int id = ++packetId;
            pushes.Clear();
            InvokeRegisteredRequestHandler(name, harness.Session, id, request);
            while (true)
            {
                Packet packet = harness.ReadPacket(name);
                if (packet.Type == Packet.ContentType.Push)
                {
                    pushes.Add(MessagePackSerializer.Deserialize<Packet.Push>(packet.Content));
                    continue;
                }
                Packet.Response wire = MessagePackSerializer.Deserialize<Packet.Response>(packet.Content);
                AssertEqual(id, wire.Id, $"{name} response id");
                AssertEqual(name.Replace("Request", "Response"), wire.Name, $"{name} response name");
                return MessagePackSerializer.Deserialize<T>(wire.Content);
            }
        }

        PreFightResponse SendPreFight(int stageId) => Call<PreFightResponse>(nameof(PreFightRequest), new PreFightRequest
        {
            PreFightData = new PreFightRequest.PreFightRequestPreFightData
            {
                StageId = (uint)stageId,
                ChallengeCount = 1,
                CaptainPos = 1,
                FirstFightPos = 1,
                CardIds = [1_011_002, 0, 0],
                RobotIds = [0, 0, 0],
                ReformBalanceData = null
            }
        });

        FightSettleRequest BuildSettle(int stageId, long fightId, long startFrame, long settleFrame, long pauseFrame, bool isWin = true, bool isForceExit = false)
        {
            FightSettleRequest request = CreateMissingStageSettleRequest((uint)stageId, fightId, playerId);
            request.Result.IsWin = isWin;
            request.Result.IsForceExit = isForceExit;
            request.Result.StartFrame = startFrame;
            request.Result.SettleFrame = settleFrame;
            request.Result.PauseFrame = pauseFrame;
            return request;
        }

        // 3. Command arm + PreFightRequest hydration (dual-boss wave 1 + 2x wave 2 + ATK/HP buffs).
        CommandFactory.commands.Clear();
        CommandFactory.LoadCommands();
        string RunCommand(string name, params string[] cmdArgs)
        {
            Command? cmd = CommandFactory.CreateCommand(name, harness.Session, cmdArgs);
            AssertEqual(true, cmd is not null, $"command /{name} exists");
            try
            {
                cmd!.Execute();
                return "OK";
            }
            catch (CommandMessageCallbackException ex)
            {
                return ex.Message;
            }
        }

        string armReply = RunCommand("arenaforge", "arm", sampleCode);
        AssertEqual(true, armReply.Contains("armed on stage 30162552", StringComparison.Ordinal), "arm command reply");
        AssertEqual(sampleCode, ArenaForgeModule.FormatShareCode(ArenaForgeModule.GetArmed(harness.Session)!), "session armed spec");

        PreFightResponse preFight1 = SendPreFight(30162552);
        AssertEqual(0, preFight1.Code, "armed PreFightRequest succeeds without ReformBalanceData");
        AssertEqual(true, preFight1.FightData.Restartable, "Arena Forge sets Restartable = true");
        AssertEqual(true, harness.Session.FightContext is ActiveFightContext.Active { Binding: FightBinding.ArenaForge },
            "PreFight binds FightBinding.ArenaForge");

        Dictionary<string, string> stageParams1 = ((Dictionary<object, object>)preFight1.FightData.StageParams!)
            .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value);
        AssertEqual(3, stageParams1.Count, "StageParams has 3 wave keys");
        AssertEqual("90030,120,2500000,90210,120,3000000",
            string.Join(",", JsonConvert.DeserializeObject<List<int>>(stageParams1["ReformBalanceEnemyWave1"])!),
            "wave 1 dual-boss StageParams triples");
        AssertEqual("90610,150,1800000,90610,150,1800000",
            string.Join(",", JsonConvert.DeserializeObject<List<int>>(stageParams1["ReformBalanceEnemyWave2"])!),
            "wave 2 repeated enemy StageParams triples");
        AssertEqual("[]", stageParams1["ReformBalanceEnemyWave3"], "unused wave 3 is empty JSON array");

        List<object> groups1 = ((IEnumerable)preFight1.FightData.NpcGroupList!).Cast<object>().ToList();
        AssertEqual(2, groups1.Count, "NpcGroupList has 2 wave groups");
        List<IDictionary> wave1Npcs = ((IEnumerable)((IDictionary)groups1[0])["NpcList"]!).Cast<IDictionary>().ToList();
        AssertEqual(2, wave1Npcs.Count, "wave 1 NpcGroupList has 2 NPCs");
        AssertEqual(90030, Convert.ToInt32(wave1Npcs[0]["NpcId"]), "wave 1 preload npc 0");
        AssertEqual(90210, Convert.ToInt32(wave1Npcs[1]["NpcId"]), "wave 1 preload npc 1");
        List<int> wave1Buffers = ((IEnumerable)wave1Npcs[0]["BufferIds"]!).Cast<object>().Select(Convert.ToInt32).ToList();
        AssertEqual($"{atkBuffByLevel[3]},{hpBuffByLevel[4]}", string.Join(",", wave1Buffers), "ATK+3 and HP+4 buff ids attached");

        // 4. FightSettleRequest PB persistence, improvement, non-improvement, and force-exit ignore.
        long savesBefore = playerSaves.ReplaceOneCalls;
        FightSettleResponse settle1 = Call<FightSettleResponse>(nameof(FightSettleRequest),
            BuildSettle(30162552, preFight1.FightData.FightId, startFrame: 100, settleFrame: 500, pauseFrame: 40)); // (500-100-40)*50 = 18000ms
        AssertEqual(0, settle1.Code, "first Arena Forge settle succeeds");
        AssertEqual<object?>(null, (object?)settle1.Settle?.ReformFightResult, "Arena Forge settle skips ReformFightResult");
        AssertEqual(true, settle1.Settle?.ArenaResult is not null, "Arena Forge settle populates ArenaResult");
        AssertEqual(2, settle1.Settle!.ArenaResult!.NpcGroup, "first clear ArenaResult waves");
        AssertEqual(50_000, settle1.Settle.ArenaResult.NpcGroupPoint, "first clear ArenaResult wave score");
        AssertEqual(18, settle1.Settle.ArenaResult.FightTime, "first clear ArenaResult FightTime");
        AssertEqual(0, settle1.Settle.ArenaResult.OldArenaMaxPoint, "first clear OldArenaMaxPoint is 0");
        AssertEqual(settle1.Settle.ArenaResult.Point, settle1.Settle.ArenaResult.ArenaMaxPoint, "first clear sets ArenaMaxPoint");
        AssertEqual(true, playerSaves.ReplaceOneCalls > savesBefore, "PB save persisted player");
        AssertEqual(true, harness.Session.player.ArenaForgePbs.TryGetValue(sampleCode, out ArenaForgePbRecord? pb1), "PB record created");
        AssertEqual(18_000L, pb1!.BestTimeMs, "first clear BestTimeMs");
        AssertEqual(settle1.Settle.ArenaResult.Point, pb1.BestPoint, "first clear BestPoint persisted");
        AssertEqual(1, pb1.Clears, "first clear count");
        AssertEqual(true, pb1.LastClearUnix > 0, "first clear timestamp recorded");

        List<NotifyChatMessage> systemChats1 = pushes
            .Where(p => p.Name == nameof(NotifyChatMessage))
            .Select(p => MessagePackSerializer.Deserialize<NotifyChatMessage>(p.Content))
            .Where(m => m.ChannelType == ChatChannelType.System)
            .ToList();
        AssertEqual(1, systemChats1.Count, "first clear sends System chat reply");
        AssertEqual(true, systemChats1[0].Content!.Contains("NEW PB!", StringComparison.Ordinal), "first clear reports NEW PB!");

        // Faster second clear: (360-100-10)*50 = 12500ms -> improves PB & score.
        PreFightResponse preFight2 = SendPreFight(30162552);
        AssertEqual(0, preFight2.Code, "second PreFightRequest succeeds");
        FightSettleResponse settle2 = Call<FightSettleResponse>(nameof(FightSettleRequest),
            BuildSettle(30162552, preFight2.FightData.FightId, startFrame: 100, settleFrame: 360, pauseFrame: 10));
        AssertEqual(0, settle2.Code, "second settle succeeds");
        AssertEqual(true, settle2.Settle!.ArenaResult!.Point > settle1.Settle.ArenaResult.Point, "faster clear scores higher");
        AssertEqual(settle1.Settle.ArenaResult.Point, settle2.Settle.ArenaResult.OldArenaMaxPoint, "second clear carries previous OldArenaMaxPoint");
        AssertEqual(settle2.Settle.ArenaResult.Point, settle2.Settle.ArenaResult.ArenaMaxPoint, "second clear updates ArenaMaxPoint");
        AssertEqual(12_500L, harness.Session.player.ArenaForgePbs[sampleCode].BestTimeMs, "faster clear improves BestTimeMs");
        AssertEqual(2, harness.Session.player.ArenaForgePbs[sampleCode].Clears, "second clear increments Clears");

        // Slower third clear: (600-100-0)*50 = 25000ms -> keeps PB, increments Clears.
        PreFightResponse preFight3 = SendPreFight(30162552);
        FightSettleResponse settle3 = Call<FightSettleResponse>(nameof(FightSettleRequest),
            BuildSettle(30162552, preFight3.FightData.FightId, startFrame: 100, settleFrame: 600, pauseFrame: 0));
        AssertEqual(0, settle3.Code, "third settle succeeds");
        AssertEqual(settle2.Settle.ArenaResult.Point, settle3.Settle!.ArenaResult!.ArenaMaxPoint, "slower clear keeps best ArenaMaxPoint");
        AssertEqual(12_500L, harness.Session.player.ArenaForgePbs[sampleCode].BestTimeMs, "slower clear keeps BestTimeMs");
        AssertEqual(3, harness.Session.player.ArenaForgePbs[sampleCode].Clears, "slower clear increments Clears");

        // Force-exit clear must not change PB or Clears.
        PreFightResponse preFight4 = SendPreFight(30162552);
        Call<ReformSettleProbe>(nameof(FightSettleRequest),
            BuildSettle(30162552, preFight4.FightData.FightId, startFrame: 0, settleFrame: 10, pauseFrame: 0, isWin: true, isForceExit: true));
        AssertEqual(12_500L, harness.Session.player.ArenaForgePbs[sampleCode].BestTimeMs, "force-exit does not overwrite BestTimeMs");
        AssertEqual(3, harness.Session.player.ArenaForgePbs[sampleCode].Clears, "force-exit does not increment Clears");

        // BSON round-trip of Player.ArenaForgePbs.
        BsonDocument bson = harness.Session.player.ToBsonDocument();
        Player roundTripped = BsonSerializer.Deserialize<Player>(bson);
        AssertEqual(12_500L, roundTripped.ArenaForgePbs[sampleCode].BestTimeMs, "BSON round-trip BestTimeMs");
        AssertEqual(3, roundTripped.ArenaForgePbs[sampleCode].Clears, "BSON round-trip Clears");

        // Distinct input: arm a different stage with a0:h0 via /af alias and verify distinct outputs.
        const string distinctCode = "AF1:30162555:a0:h0:w1=90460@95x900000";
        string afArmReply = RunCommand("af", "arm", distinctCode);
        AssertEqual(true, afArmReply.Contains("30162555", StringComparison.Ordinal), "/af alias arms spec");
        PreFightResponse distinctPreFight = SendPreFight(30162555);
        AssertEqual(0, distinctPreFight.Code, "distinct stage PreFight succeeds");
        Dictionary<string, string> distinctParams = ((Dictionary<object, object>)distinctPreFight.FightData.StageParams!)
            .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value);
        AssertEqual("90460,95,900000",
            string.Join(",", JsonConvert.DeserializeObject<List<int>>(distinctParams["ReformBalanceEnemyWave1"])!),
            "distinct spec wave 1");
        AssertEqual("[]", distinctParams["ReformBalanceEnemyWave2"], "distinct spec unused wave 2");
        List<object> distinctGroups = ((IEnumerable)distinctPreFight.FightData.NpcGroupList!).Cast<object>().ToList();
        List<IDictionary> distinctWave1Npcs = ((IEnumerable)((IDictionary)distinctGroups[0])["NpcList"]!).Cast<IDictionary>().ToList();
        List<int> distinctBuffers = ((IEnumerable)distinctWave1Npcs[0]["BufferIds"]!).Cast<object>().Select(Convert.ToInt32).ToList();
        AssertEqual(0, distinctBuffers.Count, "a0:h0 attaches no buff ids");

        // Status & PB commands.
        AssertEqual(true, RunCommand("af", "status").Contains(distinctCode, StringComparison.Ordinal), "status shows armed code");
        AssertEqual(true, RunCommand("af", "pb", sampleCode).Contains("12.50s", StringComparison.Ordinal), "pb command reports recorded PB");

        // 5. Disarming restores normal Reform validation.
        string clearReply = RunCommand("arenaforge", "clear");
        AssertEqual(true, clearReply.Contains("disarmed", StringComparison.OrdinalIgnoreCase), "clear command disarms");
        AssertEqual(null, ArenaForgeModule.GetArmed(harness.Session), "armed spec cleared");

        PreFightResponse normalReformRejected = SendPreFight(30162552);
        AssertEqual(ReformModule.DataNotFound, normalReformRejected.Code, "disarmed PreFight falls back to normal Reform validation");

        Console.WriteLine("Arena Forge validation passed.");
    }
}
