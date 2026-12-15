using System.Reflection;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer;
using AscNet.GameServer.Game;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.fuben;
using AscNet.Table.V2.share.player;
using AscNet.Table.V2.share.task;
using MongoDB.Driver;
using Newtonsoft.Json.Linq;
using LoginTask = AscNet.Common.MsgPack.NotifyTaskData.NotifyTaskDataTaskData.NotifyTaskDataTaskDataTask;

namespace AscNet.Test
{
    internal partial class Program
    {
        private static void ValidateConditionsAndTasksCompatibility()
        {
            PacketFactory.LoadPacketHandlers();

            ValidateShopConditions10330_17000_23001();
            ValidateArchiveCgConditions17411_10126();
            ValidateBigWorldTask17202();
            ValidateItemBuyAssetCondition20202();
            ValidateTaskModuleCelicaTutorial15221();
            ValidateMaintainerActionConditions44000_44001_44002();
            ValidateFightModuleTeamSetAndSpeedrunClear();
            ValidateGuildSign35100AndChatSocial23003_23004();

            Console.WriteLine("Conditions & tasks compatibility tests passed.");
        }

        private static void ValidateShopConditions10330_17000_23001()
        {
            Type shopModule = RequiredAscNetGameServerType("AscNet.GameServer.Handlers.ShopModule");
            MethodInfo isSatisfied = shopModule.GetMethod(
                "IsShopConditionSatisfied",
                BindingFlags.Static | BindingFlags.NonPublic,
                binder: null,
                types: [typeof(Session), typeof(int), typeof(Guild)],
                modifiers: null)
                ?? throw new InvalidOperationException("ShopModule.IsShopConditionSatisfied(Session, int, Guild?) not found.");

            bool Check(Session session, int conditionId) => (bool)isSatisfied.Invoke(null, [session, conditionId, null])!;

            const long playerId = 99_841;
            using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForDailySignInCompatibility(out _, out _, out _);
            Player player = CreateDrawCompatibilityPlayer(playerId);
            Inventory inventory = CreateDrawCompatibilityInventory(playerId, []);
            using LoopbackSessionHarness harness = new(CreateDrawCompatibilityCharacter(playerId), player, inventory, "shop-conds");

            // 10330: Shop 1436 good 143705 -> condition 1050095 (gachaId 20 rare rewards 341, 342, 343).
            AssertEqual(false, Check(harness.Session, 1050095), "10330 false before gacha rare rewards drawn");
            player.Gacha.Infos.Add(new GachaStateInfo
            {
                Id = 20,
                RewardTimes = new Dictionary<int, int> { [341] = 1, [342] = 1 }
            });
            AssertEqual(false, Check(harness.Session, 1050095), "10330 false when only 2/3 rare rewards drawn");
            player.Gacha.Infos[0].RewardTimes[343] = 1;
            AssertEqual(true, Check(harness.Session, 1050095), "10330 true once all rare rewards sold out");

            // 17000 + 23001: Shop 1194 goods 119406 (1002076 = 1002065&1002067) & 119402 (1002077 = 1002066&1002068).
            AssertEqual(false, Check(harness.Session, 1002065), "17000 false before Theatre chapter 14 passed");
            AssertEqual(false, Check(harness.Session, 1002076), "1002076 formula false before chapter 14 passed");
            AssertEqual(true, Check(harness.Session, 1002067), "23001 timeId 803 open");
            AssertEqual(true, Check(harness.Session, 1002068), "23001 timeId 804 open");
            player.Theatre.Data.PassChapterId.Add(14);
            AssertEqual(true, Check(harness.Session, 1002065), "17000 true after Theatre chapter 14 passed");
            AssertEqual(true, Check(harness.Session, 1002076), "1002076 formula true after chapter 14 passed");
            AssertEqual(false, Check(harness.Session, 1002077), "1002077 formula still false before chapter 20 passed");
            player.Theatre.Data.PassChapterId.Add(20);
            AssertEqual(true, Check(harness.Session, 1002077), "1002077 formula true after chapter 20 passed");
        }

        private static void ValidateArchiveCgConditions17411_10126()
        {
            const long playerId = 99_842;
            using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForDailySignInCompatibility(out _, out _, out _);
            Player player = CreateDrawCompatibilityPlayer(playerId);
            Inventory inventory = CreateDrawCompatibilityInventory(playerId, []);
            using LoopbackSessionHarness harness = new(CreateDrawCompatibilityCharacter(playerId), player, inventory, "archive-cg-conds");
            DateTimeOffset now = DateTimeOffset.UtcNow;

            // 17411: Theatre4 endings (1020643 = ending 6 x1, 1020646 = ending 4 x1).
            AssertEqual(false, ArchiveCgModule.ConditionSatisfied(harness.Session, 1020643, now), "17411 ending 6 false initially");
            AssertEqual(false, ArchiveCgModule.ConditionSatisfied(harness.Session, 1020646, now), "17411 ending 4 false initially");
            player.Theatre4.Data.Endings[4] = 1;
            AssertEqual(true, ArchiveCgModule.ConditionSatisfied(harness.Session, 1020646, now), "17411 ending 4 true after completion");
            AssertEqual(false, ArchiveCgModule.ConditionSatisfied(harness.Session, 1020643, now), "17411 ending 6 still false when only ending 4 completed");
            player.Theatre4.Data.Endings[6] = 1;
            AssertEqual(true, ArchiveCgModule.ConditionSatisfied(harness.Session, 1020643, now), "17411 ending 6 true after completion");

            // 10126: TRPG maze card (603903 = maze 303, layer 3032, card 3032031).
            AssertEqual(false, ArchiveCgModule.ConditionSatisfied(harness.Session, 603903, now), "10126 false before card finished");
            player.TrpgMaze.FinishedCards.Add(3022042);
            AssertEqual(false, ArchiveCgModule.ConditionSatisfied(harness.Session, 603903, now), "10126 false when only another card finished");
            player.TrpgMaze.FinishedCards.Add(3032031);
            AssertEqual(true, ArchiveCgModule.ConditionSatisfied(harness.Session, 603903, now), "10126 true after target card finished");
        }

        private static void ValidateBigWorldTask17202()
        {
            Type taskModule = RequiredAscNetGameServerType("AscNet.GameServer.Handlers.TaskModule");
            const long playerId = 99_843;
            using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForDailySignInCompatibility(out _, out _, out _);
            Player player = CreateDrawCompatibilityPlayer(playerId);
            Inventory inventory = CreateDrawCompatibilityInventory(playerId, []);
            using LoopbackSessionHarness harness = new(CreateDrawCompatibilityCharacter(playerId), player, inventory, "bw-task-17202");

            Dictionary<uint, LoginTask> Login() =>
                ((List<LoginTask>)taskModule.GetMethod("BuildTaskData", BindingFlags.Static | BindingFlags.Public)!.Invoke(null, [harness.Session])!)
                    .ToDictionary(task => task.Id);

            int[] childIds = [990006, 990010, 990028, 990036, 990046, 990047, 990048];
            LoginTask initial = Login()[990049];
            AssertEqual((0, 1), (initial.Schedule[0].Value, initial.State), "990049 starts at 0/7 Active");

            long period = TaskModule.CurrentDailyResetPeriod(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            for (int i = 0; i < 3; i++)
                player.BigWorldState.ClaimedTaskPeriods[childIds[i]] = period;
            LoginTask partial = Login()[990049];
            AssertEqual((3, 1), (partial.Schedule[0].Value, partial.State), "990049 progresses to 3/7 Active");

            for (int i = 3; i < childIds.Length; i++)
                player.BigWorldState.ClaimedTaskPeriods[childIds[i]] = period;
            LoginTask ready = Login()[990049];
            AssertEqual((7, 3), (ready.Schedule[0].Value, ready.State), "990049 reaches 7/7 Achieved");

            int packetId = 1;
            InvokeRegisteredRequestHandler("FinishMultiTaskRequest", harness.Session, packetId,
                new Dictionary<string, object> { ["TaskIds"] = new List<int> { 990049 } });
            FinishMultiTaskResponseProbe claim = ReadResponsePayload<FinishMultiTaskResponseProbe>(
                harness, packetId, "FinishMultiTaskResponse", "FinishMultiTaskRequest", 20);
            AssertEqual(0, claim.Code, "990049 claim succeeds");
            AssertEqual(4, Login()[990049].State, "990049 transitions to Finished");
        }

        private static void ValidateItemBuyAssetCondition20202()
        {
            const long playerId = 99_844;
            using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForDailySignInCompatibility(out _, out _, out _);
            Player player = CreateDrawCompatibilityPlayer(playerId);
            Inventory inventory = CreateDrawCompatibilityInventory(playerId, [new Item { Id = Inventory.FreeGem, Count = 500 }]);
            using LoopbackSessionHarness harness = new(CreateDrawCompatibilityCharacter(playerId), player, inventory, "buy-asset-20202");

            AssertEqual(0, player.MissionProgress.ConditionCounters.GetValueOrDefault(2013), "20202 condition 2013 starts at 0");
            int packetId = 1;
            InvokeRegisteredRequestHandler("ItemBuyAssetRequest", harness.Session, packetId,
                new ItemBuyAssetRequest { ItemId = Inventory.ActionPoint, Times = 1 });
            ItemBuyAssetResponse response = ReadResponsePayload<ItemBuyAssetResponse>(
                harness, packetId, "ItemBuyAssetResponse", "ItemBuyAssetRequest", 20);
            AssertEqual(0, response.Code, "Serum exchange succeeds");
            AssertEqual(1, player.MissionProgress.ConditionCounters.GetValueOrDefault(2013), "20202 condition 2013 incremented after Serum exchange");
        }

        private static void ValidateTaskModuleCelicaTutorial15221()
        {
            const long playerId = 99_845;
            using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForDailySignInCompatibility(out _, out _, out _);
            Player player = CreateDrawCompatibilityPlayer(playerId);
            Inventory inventory = CreateDrawCompatibilityInventory(playerId, []);
            using LoopbackSessionHarness harness = new(CreateDrawCompatibilityCharacter(playerId), player, inventory, "celica-15221");

            // Chapter 1 (Basic Battle) stage 30100103 must NOT credit member tutorial condition 7105.
            TaskModule.RecordStageClear(harness.Session, 30100103, 1, 0, isFirstClear: true);
            AssertEqual(0, player.MissionProgress.ConditionCounters.GetValueOrDefault(7105), "Basic Battle stage does not credit 15221");

            // Chapter 4 (S-Rank Omniframe member tutorial) stage 30100801 MUST credit 7105 even on non-first clear.
            TaskModule.RecordStageClear(harness.Session, 30100801, 1, 0, isFirstClear: false);
            AssertEqual(1, player.MissionProgress.ConditionCounters.GetValueOrDefault(7105), "Member tutorial stage credits 15221");
        }

        private static void ValidateMaintainerActionConditions44000_44001_44002()
        {
            const long playerId = 99_846;
            using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForDailySignInCompatibility(out _, out _, out _);
            Player player = CreateDrawCompatibilityPlayer(playerId);
            player.PlayerData.Level = 80;
            Inventory inventory = CreateDrawCompatibilityInventory(playerId, []);
            using LoopbackSessionHarness harness = new(CreateDrawCompatibilityCharacter(playerId), player, inventory, "maintainer-44000");

            // Unlock Operation Guardians board.
            NotifyMaintainerActionData? notify = MaintainerActionModule.BuildNotify(harness.Session);
            AssertEqual(true, notify is not null, "MaintainerAction board initialized");
            MaintainerActionState state = player.MaintainerAction;
            int card = state.Cards[0];

            // 44001: PlayCard increments CurrentTask condition 7852 / 11150001.
            int packetId = 1;
            InvokeRegisteredRequestHandler("MaintainerActionPlayCardRequest", harness.Session, packetId,
                new MaintainerActionPlayCardRequest { Card = card });
            MaintainerActionPlayCardResponse playResp = ReadResponsePayload<MaintainerActionPlayCardResponse>(
                harness, packetId, "MaintainerActionPlayCardResponse", "MaintainerActionPlayCardRequest", 20);
            AssertEqual(0, playResp.Code, "MaintainerActionPlayCard succeeds");
            AssertEqual(1, player.MissionProgress.ConditionCounters.GetValueOrDefault(7852), "44001 condition 7852 incremented on PlayCard");
            AssertEqual(1, player.MissionProgress.ConditionCounters.GetValueOrDefault(11150001), "44001 condition 11150001 incremented on PlayCard");

            // 44002: Landing on TypeBox node and resolving increments condition 7304 / 7824.
            MaintainerActionNodeState boxNode = state.Nodes.First(n => n.NodeType == MaintainerActionModule.TypeBox);
            state.PlayerNodeId = boxNode.NodeId;
            state.Triggered = false;
            state.Landing++;
            InvokeRegisteredRequestHandler("MaintainerActionNodeEventRequest", harness.Session, ++packetId,
                new MaintainerActionNodeEventRequest());
            MaintainerActionNodeEventResponse boxResp = ReadResponsePayload<MaintainerActionNodeEventResponse>(
                harness, packetId, "MaintainerActionNodeEventResponse", "MaintainerActionNodeEventRequest", 20);
            AssertEqual(0, boxResp.Code, "MaintainerAction box event succeeds");
            AssertEqual(1, player.MissionProgress.ConditionCounters.GetValueOrDefault(7304), "44002 condition 7304 incremented on Box");
            AssertEqual(1, player.MissionProgress.ConditionCounters.GetValueOrDefault(7824), "44002 condition 7824 incremented on Box");

            // 44000: TypeSimulationFight increments condition 3468 / 11140005.
            MaintainerActionNodeState simNode = state.Nodes.First(n => n.NodeType == MaintainerActionModule.TypeSimulationFight);
            state.PlayerNodeId = simNode.NodeId;
            state.Triggered = false;
            state.Landing++;
            InvokeRegisteredRequestHandler("MaintainerActionNodeEventRequest", harness.Session, ++packetId,
                new MaintainerActionNodeEventRequest());
            MaintainerActionNodeEventResponse simResp = ReadResponsePayload<MaintainerActionNodeEventResponse>(
                harness, packetId, "MaintainerActionNodeEventResponse", "MaintainerActionNodeEventRequest", 20);
            AssertEqual(0, simResp.Code, "MaintainerAction simulation fight event succeeds");
            AssertEqual(1, player.MissionProgress.ConditionCounters.GetValueOrDefault(3468), "44000 condition 3468 incremented on SimulationFight");
            AssertEqual(1, player.MissionProgress.ConditionCounters.GetValueOrDefault(11140005), "44000 condition 11140005 incremented on SimulationFight");
        }

        private static void ValidateFightModuleTeamSetAndSpeedrunClear()
        {
            const long playerId = 99_847;
            using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForDailySignInCompatibility(out var playerSaves, out _, out _);
            Player player = CreateDrawCompatibilityPlayer(playerId);
            player.PlayerData.CurrTeamId = 1;
            player.TeamGroups[1] = new TeamGroupDatum { TeamId = 1, TeamType = 1, CaptainPos = 1, FirstFightPos = 1, TeamData = new() { [1] = 1021001 } };
            Inventory inventory = CreateDrawCompatibilityInventory(playerId, []);
            using LoopbackSessionHarness harness = new(CreateDrawCompatibilityCharacter(playerId), player, inventory, "fight-team-speedrun");

            int savesBefore = playerSaves.ReplaceOneCalls;
            int packetId = 1;
            InvokeRegisteredRequestHandler("TeamSetTeamRequest", harness.Session, packetId, new Dictionary<string, object>
            {
                ["TeamData"] = new Dictionary<string, object>
                {
                    ["TeamId"] = 3,
                    ["TeamType"] = 2,
                    ["CaptainPos"] = 2,
                    ["FirstFightPos"] = 3,
                    ["TeamName"] = "Squad3",
                    ["TeamData"] = new Dictionary<int, long> { [1] = 1021001, [2] = 0, [3] = 0 }
                }
            });
            TeamSetTeamResponse teamResp = ReadResponsePayload<TeamSetTeamResponse>(
                harness, packetId, "TeamSetTeamResponse", "TeamSetTeamRequest", 20);
            AssertEqual(0, teamResp.Code, "TeamSetTeamRequest succeeds");
            AssertEqual(true, playerSaves.ReplaceOneCalls > savesBefore, "TeamSetTeamRequest saves player");
            AssertEqual(true, player.TeamGroups.ContainsKey(3), "TeamSetTeamRequest keys by req.TeamData.TeamId");
            AssertEqual(2L, player.TeamGroups[3].TeamType, "TeamSetTeamRequest honors TeamType");
            AssertEqual("Squad3", player.TeamGroups[3].TeamName, "TeamSetTeamRequest stores TeamName");
            AssertEqual(1L, player.TeamGroups[1].TeamType, "TeamSetTeamRequest does not overwrite CurrTeamId slot 1");

            // Speedrun FightSettleRequest: SpeedrunStageId != fought StageId credits SpeedrunStageId in TaskModule.
            // Pick a stage-specific CurrentCondition (type 15101/15220/15225 with explicit stageId in Params[0]) whose stage is a generic stage.
            HashSet<int> stageIds = TableReaderV2.Parse<StageTable>().Select(s => s.StageId).ToHashSet();
            CurrentConditionTable targetCond = TableReaderV2.Parse<CurrentConditionTable>()
                .First(c => c.Type is 15101 or 15220 or 15225 && c.Params.Count >= 1 && stageIds.Contains(c.Params[0]));
            uint speedrunStageId = (uint)targetCond.Params[0];
            uint foughtStageId = (uint)TableReaderV2.Parse<StageTable>()
                .First(s => s.StageId != speedrunStageId && s.StageId == 10010101).StageId;
            // Ensure an active CurrentTask references targetCond (or test condition counter directly via RecordStageClear).
            harness.Session.stage.Stages[foughtStageId] = new StageDatum { StageId = foughtStageId, Passed = true, PassTimesTotal = 1 };
            harness.Session.BeginFight(new Fight(new PreFightRequest
            {
                PreFightData = new PreFightRequest.PreFightRequestPreFightData
                {
                    StageId = foughtStageId,
                    SpeedrunStageId = speedrunStageId,
                    ChallengeCount = 1,
                    CardIds = [1021001]
                }
            }, 77701));
            InvokeRegisteredRequestHandler("FightSettleRequest", harness.Session, ++packetId, new FightSettleRequest
            {
                Result = new FightSettleResult
                {
                    FightId = 77701,
                    StageId = foughtStageId,
                    IsWin = true,
                    IsForceExit = false
                }
            });
            FightSettleResponse settleResp = ReadResponsePayload<FightSettleResponse>(
                harness, packetId, "FightSettleResponse", "FightSettleRequest", 20);
            AssertEqual(0, settleResp.Code, "Speedrun FightSettleRequest succeeds");
            AssertEqual(speedrunStageId, settleResp.Settle.StageId, "Speedrun settles responseStageId");
            AssertEqual(true, player.MissionProgress.ConditionCounters.GetValueOrDefault(targetCond.Id) >= 1,
                $"Speedrun FightSettle credits RecordStageClear for SpeedrunStageId {speedrunStageId} (cond {targetCond.Id})");
        }

        private static void ValidateGuildSign35100AndChatSocial23003_23004()
        {
            var originalPlayer = Player.collection;
            var originalGuild = Guild.collection;
            string databaseName = "ascnet_cond_tasks_" + Guid.NewGuid().ToString("N")[..12];
            var database = AscNet.Common.Common.db.Client.GetDatabase(databaseName);
            Player.collection = database.GetCollection<Player>("players");
            Guild.collection = database.GetCollection<Guild>("guilds");
            List<LoopbackSessionHarness> sessions = new();
            try
            {
                LoopbackSessionHarness Create(long uid, string name)
                {
                    Player p = CreateDrawCompatibilityPlayer(uid);
                    p.PlayerData.Name = name;
                    p.PlayerData.Level = TableReaderV2.Parse<PlayerTable>().First().Level;
                    Player.collection.InsertOne(p);
                    Character ch = CreateDrawCompatibilityCharacter(uid);
                    Inventory inv = CreateDrawCompatibilityInventory(uid, []);
                    Character.collection.InsertOne(ch);
                    Inventory.collection.InsertOne(inv);
                    var h = new LoopbackSessionHarness(ch, p, inv, "cond-tasks-" + Guid.NewGuid().ToString("N"), startClientLoop: false);
                    Server.Instance.Sessions.TryAdd(h.Session.id, h.Session);
                    sessions.Add(h);
                    return h;
                }

                long baseUid = 1800009000 + Random.Shared.Next(1, 500_000);
                var a = Create(baseUid, "Cond Alpha");
                var b = Create(baseUid + 1, "Cond Beta");
                uint A = (uint)a.Session.player.PlayerData.Id;
                uint B = (uint)b.Session.player.PlayerData.Id;

                // 35100: GuildSignRequest increments condition 2021 (Daily Guild Fortune Machine 3001714).
                Guild guild = new()
                {
                    Id = (uint)baseUid,
                    Name = "CondGuild",
                    Active = true,
                    Level = 1,
                    LeaderId = A,
                    MemberIds = [A],
                    Members = new Dictionary<long, GuildMemberState> { [A] = new GuildMemberState { Rank = 1 } }
                };
                Guild.collection.InsertOne(guild);
                JObject signResp = GuildRpc(a, "GuildSignRequest", new { });
                AssertEqual(0, signResp.Value<int>("Code"), "GuildSignRequest succeeds");
                Player reloadedA = Player.collection.Find(p => p.PlayerData.Id == A).Single();
                AssertEqual(1, reloadedA.MissionProgress.ConditionCounters.GetValueOrDefault(2021),
                    "35100 condition 2021 incremented on GuildSignRequest");

                // 23003 & 23004: ChatSocial SendGifts and GetGiftsRequest increment 3610 (send) and 3620 (receive).
                a.Session.player = reloadedA;
                a.Session.player.Social.Friends[B] = 1;
                b.Session.player.Social.Friends[A] = 1;
                a.Session.player.SaveChecked();
                b.Session.player.SaveChecked();

                int sendCode = ChatSocialModule.SendGifts(a.Session, new ChatData { ChannelType = ChatChannelType.Private, MsgType = ChatMsgType.Gift }, [B]);
                AssertEqual(0, sendCode, "ChatSocial SendGifts succeeds");
                AssertEqual(1, a.Session.player.MissionProgress.ConditionCounters.GetValueOrDefault(3610),
                    "23003 condition 3610 incremented on SendGifts");

                int giftId = b.Session.player.ChatSocial.Gifts.Single().GiftId;
                JObject getGiftResp = GuildRpc(b, "GetGiftsRequest", new { GiftId = giftId });
                AssertEqual(0, getGiftResp.Value<int>("Code"), "GetGiftsRequest succeeds");
                AssertEqual(1, b.Session.player.MissionProgress.ConditionCounters.GetValueOrDefault(3620),
                    "23004 condition 3620 incremented on GetGiftsRequest");
            }
            finally
            {
                foreach (var h in sessions)
                {
                    Server.Instance.Sessions.TryRemove(h.Session.id, out _);
                    h.Dispose();
                }
                Player.collection = originalPlayer;
                Guild.collection = originalGuild;
                AscNet.Common.Common.db.Client.DropDatabase(databaseName);
            }
        }
    }
}
