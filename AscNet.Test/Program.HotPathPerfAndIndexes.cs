using System.Reflection;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.character;
using AscNet.Table.V2.share.condition;
using AscNet.Table.V2.share.equip;
using AscNet.Table.V2.share.fuben.stronghold;
using AscNet.Table.V2.share.reward;
using MessagePack;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AscNet.Test
{
    internal partial class Program
    {
        private static void ValidateHotPathPerfAndIndexes()
        {
            ValidateTableReaderIndexAndLookupSemantics();
            ValidateLeaderboardEnsureIndexesOnIsolatedDb();
            ValidateHeartbeatSkipsSyncAndArchiveReconcile();
            ValidateCrossPlayerDirtyFlagRecovery();
            ValidateRewardAndStrongholdRollback();
            Console.WriteLine("Hot-path performance and index checks passed.");
        }

        private static void ValidateTableReaderIndexAndLookupSemantics()
        {
            List<EquipBreakThroughTable> rows = TableReaderV2.Parse<EquipBreakThroughTable>();
            AssertEqual(true, rows.Count > 0, "EquipBreakThroughTable has rows");

            Dictionary<int, EquipBreakThroughTable> expectedFirstByEquipId = new();
            Dictionary<int, List<EquipBreakThroughTable>> expectedGroupsByEquipId = new();
            foreach (EquipBreakThroughTable row in rows)
            {
                expectedFirstByEquipId.TryAdd(row.EquipId, row);
                if (!expectedGroupsByEquipId.TryGetValue(row.EquipId, out List<EquipBreakThroughTable>? group))
                {
                    group = new List<EquipBreakThroughTable>();
                    expectedGroupsByEquipId[row.EquipId] = group;
                }
                group.Add(row);
            }

            AssertEqual(true, expectedGroupsByEquipId.Values.Any(g => g.Count > 1),
                "EquipBreakThroughTable has multi-row EquipId keys to test first-row-wins and grouping");

            IReadOnlyDictionary<int, EquipBreakThroughTable> index1 =
                TableReaderV2.GetOrBuildIndex<EquipBreakThroughTable, int>("hot_path_test_first_by_equip", row => row.EquipId);
            IReadOnlyDictionary<int, EquipBreakThroughTable> index2 =
                TableReaderV2.GetOrBuildIndex<EquipBreakThroughTable, int>("hot_path_test_first_by_equip", row => row.EquipId);
            AssertEqual(true, ReferenceEquals(index1, index2), "GetOrBuildIndex returns cached instance on repeat call");
            AssertEqual(expectedFirstByEquipId.Count, index1.Count, "GetOrBuildIndex key count matches Parse<T>()");
            foreach (KeyValuePair<int, EquipBreakThroughTable> pair in expectedFirstByEquipId)
            {
                AssertEqual(true, index1.TryGetValue(pair.Key, out EquipBreakThroughTable? actual),
                    $"GetOrBuildIndex contains EquipId {pair.Key}");
                AssertEqual(true, ReferenceEquals(pair.Value, actual),
                    $"GetOrBuildIndex first-row-wins for EquipId {pair.Key}");
            }

            IReadOnlyDictionary<int, IReadOnlyList<EquipBreakThroughTable>> lookup1 =
                TableReaderV2.GetOrBuildLookup<EquipBreakThroughTable, int>("hot_path_test_group_by_equip", row => row.EquipId);
            IReadOnlyDictionary<int, IReadOnlyList<EquipBreakThroughTable>> lookup2 =
                TableReaderV2.GetOrBuildLookup<EquipBreakThroughTable, int>("hot_path_test_group_by_equip", row => row.EquipId);
            AssertEqual(true, ReferenceEquals(lookup1, lookup2), "GetOrBuildLookup returns cached instance on repeat call");
            AssertEqual(expectedGroupsByEquipId.Count, lookup1.Count, "GetOrBuildLookup key count matches Parse<T>()");
            foreach (KeyValuePair<int, List<EquipBreakThroughTable>> pair in expectedGroupsByEquipId)
            {
                AssertEqual(true, lookup1.TryGetValue(pair.Key, out IReadOnlyList<EquipBreakThroughTable>? actualGroup),
                    $"GetOrBuildLookup contains EquipId {pair.Key}");
                AssertEqual(pair.Value.Count, actualGroup!.Count, $"GetOrBuildLookup group count for EquipId {pair.Key}");
                for (int i = 0; i < pair.Value.Count; i++)
                {
                    AssertEqual(true, ReferenceEquals(pair.Value[i], actualGroup[i]),
                        $"GetOrBuildLookup row order for EquipId {pair.Key}[{i}]");
                }
            }

            // ClearCache must invalidate both index and lookup caches and rebuild cleanly from fresh Parse<T>().
            TableReaderV2.ClearCache();

            List<EquipBreakThroughTable> reloadedRows = TableReaderV2.Parse<EquipBreakThroughTable>();
            Dictionary<int, EquipBreakThroughTable> reloadedFirst = new();
            foreach (EquipBreakThroughTable row in reloadedRows)
                reloadedFirst.TryAdd(row.EquipId, row);

            IReadOnlyDictionary<int, EquipBreakThroughTable> indexAfterClear =
                TableReaderV2.GetOrBuildIndex<EquipBreakThroughTable, int>("hot_path_test_first_by_equip", row => row.EquipId);
            IReadOnlyDictionary<int, IReadOnlyList<EquipBreakThroughTable>> lookupAfterClear =
                TableReaderV2.GetOrBuildLookup<EquipBreakThroughTable, int>("hot_path_test_group_by_equip", row => row.EquipId);

            AssertEqual(false, ReferenceEquals(index1, indexAfterClear), "GetOrBuildIndex rebuilds after ClearCache()");
            AssertEqual(false, ReferenceEquals(lookup1, lookupAfterClear), "GetOrBuildLookup rebuilds after ClearCache()");
            AssertEqual(reloadedFirst.Count, indexAfterClear.Count, "rebuilt GetOrBuildIndex matches Parse<T>() count");
            AssertEqual(expectedGroupsByEquipId.Count, lookupAfterClear.Count, "rebuilt GetOrBuildLookup matches Parse<T>() group count");
            foreach (KeyValuePair<int, EquipBreakThroughTable> pair in reloadedFirst)
            {
                AssertEqual(true, ReferenceEquals(pair.Value, indexAfterClear[pair.Key]),
                    $"rebuilt GetOrBuildIndex preserves first-row-wins for EquipId {pair.Key}");
            }
        }

        private static void ValidateLeaderboardEnsureIndexesOnIsolatedDb()
        {
            IMongoClient client = AscNet.Common.Common.db.Client;
            string databaseName = "ascnet_perf_idx_" + Guid.NewGuid().ToString("N");
            IMongoDatabase isolatedDb = client.GetDatabase(databaseName);

            FieldInfo accountCollectionField = MongoCollectionOverride.RequiredCollectionField(typeof(Account));
            FieldInfo accountCountersField = typeof(Account).GetField("counters", BindingFlags.Static | BindingFlags.NonPublic)
                ?? throw new InvalidDataException("Account.counters field not found.");
            FieldInfo playerCollectionField = MongoCollectionOverride.RequiredCollectionField(typeof(Player));
            FieldInfo characterCollectionField = MongoCollectionOverride.RequiredCollectionField(typeof(Character));
            FieldInfo inventoryCollectionField = MongoCollectionOverride.RequiredCollectionField(typeof(Inventory));
            FieldInfo stageCollectionField = MongoCollectionOverride.RequiredCollectionField(typeof(Stage));
            FieldInfo bossRankCollectionField = MongoCollectionOverride.RequiredCollectionField(typeof(BossInshotRankEntry));
            FieldInfo transfiniteRankCollectionField = MongoCollectionOverride.RequiredCollectionField(typeof(TransfiniteTowerRankEntry));
            FieldInfo sameColorRankCollectionField = MongoCollectionOverride.RequiredCollectionField(typeof(SameColorGameRankEntry));

            object? origAccount = accountCollectionField.GetValue(null);
            object? origCounters = accountCountersField.GetValue(null);
            object? origPlayer = playerCollectionField.GetValue(null);
            object? origCharacter = characterCollectionField.GetValue(null);
            object? origInventory = inventoryCollectionField.GetValue(null);
            object? origStage = stageCollectionField.GetValue(null);
            object? origBossRank = bossRankCollectionField.GetValue(null);
            object? origTransfiniteRank = transfiniteRankCollectionField.GetValue(null);
            object? origSameColorRank = sameColorRankCollectionField.GetValue(null);

            try
            {
                IMongoCollection<TransfiniteTowerRankEntry> testTransfiniteRanks =
                    isolatedDb.GetCollection<TransfiniteTowerRankEntry>("transfinite_tower_rank_entries");
                IMongoCollection<SameColorGameRankEntry> testSameColorRanks =
                    isolatedDb.GetCollection<SameColorGameRankEntry>("same_color_game_rank_entries");

                MongoCollectionOverride.SetStaticField(accountCollectionField, isolatedDb.GetCollection<Account>("accounts"));
                MongoCollectionOverride.SetStaticField(accountCountersField, isolatedDb.GetCollection<BsonDocument>("account_counters"));
                MongoCollectionOverride.SetStaticField(playerCollectionField, isolatedDb.GetCollection<Player>("players"));
                MongoCollectionOverride.SetStaticField(characterCollectionField, isolatedDb.GetCollection<Character>("characters"));
                MongoCollectionOverride.SetStaticField(inventoryCollectionField, isolatedDb.GetCollection<Inventory>("inventory"));
                MongoCollectionOverride.SetStaticField(stageCollectionField, isolatedDb.GetCollection<Stage>("stages"));
                MongoCollectionOverride.SetStaticField(bossRankCollectionField, isolatedDb.GetCollection<BossInshotRankEntry>("boss_inshot_rank_entries"));
                MongoCollectionOverride.SetStaticField(transfiniteRankCollectionField, testTransfiniteRanks);
                MongoCollectionOverride.SetStaticField(sameColorRankCollectionField, testSameColorRanks);

                Player.EnsureIndexes();
                Player.EnsureIndexes();

                BsonDocument? transfiniteIndex = testTransfiniteRanks.Indexes.List().ToList()
                    .FirstOrDefault(doc => doc.TryGetValue("name", out BsonValue? name) && name.AsString == "activity_chapter_rank");
                AssertEqual(true, transfiniteIndex is not null, "TransfiniteTowerRankEntry index 'activity_chapter_rank' created by Player.EnsureIndexes()");
                BsonDocument transfiniteKeys = transfiniteIndex!["key"].AsBsonDocument;
                AssertEqual(1, transfiniteKeys["activity_id"].AsInt32, "TransfiniteTowerRankEntry key activity_id");
                AssertEqual(1, transfiniteKeys["chapter_id"].AsInt32, "TransfiniteTowerRankEntry key chapter_id");
                AssertEqual(-1, transfiniteKeys["max_order"].AsInt32, "TransfiniteTowerRankEntry key max_order");
                AssertEqual(1, transfiniteKeys["total_spend_time"].AsInt32, "TransfiniteTowerRankEntry key total_spend_time");
                AssertEqual(1, transfiniteKeys["achieved_at"].AsInt32, "TransfiniteTowerRankEntry key achieved_at");
                AssertEqual(1, transfiniteKeys["player_id"].AsInt32, "TransfiniteTowerRankEntry key player_id");

                BsonDocument? sameColorIndex = testSameColorRanks.Indexes.List().ToList()
                    .FirstOrDefault(doc => doc.TryGetValue("name", out BsonValue? name) && name.AsString == "activity_boss_score_player");
                AssertEqual(true, sameColorIndex is not null, "SameColorGameRankEntry index 'activity_boss_score_player' created by Player.EnsureIndexes()");
                BsonDocument sameColorKeys = sameColorIndex!["key"].AsBsonDocument;
                AssertEqual(1, sameColorKeys["activity_id"].AsInt32, "SameColorGameRankEntry key activity_id");
                AssertEqual(1, sameColorKeys["boss_id"].AsInt32, "SameColorGameRankEntry key boss_id");
                AssertEqual(-1, sameColorKeys["score"].AsInt32, "SameColorGameRankEntry key score");
                AssertEqual(1, sameColorKeys["player_id"].AsInt32, "SameColorGameRankEntry key player_id");
            }
            finally
            {
                MongoCollectionOverride.SetStaticField(accountCollectionField, origAccount!);
                MongoCollectionOverride.SetStaticField(accountCountersField, origCounters!);
                MongoCollectionOverride.SetStaticField(playerCollectionField, origPlayer!);
                MongoCollectionOverride.SetStaticField(characterCollectionField, origCharacter!);
                MongoCollectionOverride.SetStaticField(inventoryCollectionField, origInventory!);
                MongoCollectionOverride.SetStaticField(stageCollectionField, origStage!);
                MongoCollectionOverride.SetStaticField(bossRankCollectionField, origBossRank!);
                MongoCollectionOverride.SetStaticField(transfiniteRankCollectionField, origTransfiniteRank!);
                MongoCollectionOverride.SetStaticField(sameColorRankCollectionField, origSameColorRank!);
                client.DropDatabase(databaseName);
            }
        }

        private static void ValidateHeartbeatSkipsSyncAndArchiveReconcile()
        {
            using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForDailySignInCompatibility(
                out RecordingMongoCollectionProxy<Player> playerSaves, out _, out _);

            FieldInfo guildCollectionField = MongoCollectionOverride.RequiredCollectionField(typeof(Guild));
            object? origGuildCollection = guildCollectionField.GetValue(null);
            IMongoCollection<Guild> guildProxyInstance = DispatchProxy.Create<IMongoCollection<Guild>, RecordingMongoCollectionProxy<Guild>>();
            ((RecordingMongoCollectionProxy<Guild>)(object)guildProxyInstance).FindResults = [];

            try
            {
                MongoCollectionOverride.SetStaticField(guildCollectionField, guildProxyInstance);
                PacketFactory.LoadPacketHandlers();

                const long playerId = 88_801;
                int packetId = 88_800;

                Character character = CreateDrawCompatibilityCharacter(playerId);
                character.Characters.Add(CreateLoginAccountCompatibilityCharacter(1021001, fashionId: 3021001));
                Player player = CreateDrawCompatibilityPlayer(playerId);
                player.PlayerData.Level = 80;
                player.ArchiveUnlockedCgs = [];
                Inventory inventory = CreateDrawCompatibilityInventory(playerId, [new Item { Id = Inventory.Coin, Count = 1_000 }]);
                Stage stage = new() { Uid = playerId, Stages = new() };

                using LoopbackSessionHarness harness = new(character, player, inventory, "heartbeat-perf-test", startClientLoop: false);
                harness.Session.stage = stage;
                harness.Session.TaskSnapshotProgress = new();

                // Verify precondition: at least one CG is earnable so ArchiveCgModule.Reconcile would mutate & push if invoked.
                HashSet<int> earnableCgs = ArchiveCgModule.GetUnlockedCgs(harness.Session, DateTimeOffset.UtcNow);
                AssertEqual(true, earnableCgs.Count > 0, "precondition: player has earnable CGs before HeartbeatRequest");

                harness.Session.Start();

                // 1. Send HeartbeatRequest followed by a second HeartbeatRequest (FIFO fence for post-request phase).
                int hb1Id = ++packetId;
                harness.WriteClientBytes(LoopbackSessionHarness.SerializeClientRequestFrame(
                    nameof(HeartbeatRequest), hb1Id, new HeartbeatRequest()));
                HeartbeatResponse hb1Resp = ReadResponsePayload<HeartbeatResponse>(
                    harness, hb1Id, nameof(HeartbeatResponse), "first HeartbeatRequest", maxPacketsToRead: 4);
                AssertEqual(true, hb1Resp.UtcServerTime > 0, "first HeartbeatRequest succeeds");

                int savesAfterFirstHb = playerSaves.ReplaceOneCalls;

                int hb2Id = ++packetId;
                harness.WriteClientBytes(LoopbackSessionHarness.SerializeClientRequestFrame(
                    nameof(HeartbeatRequest), hb2Id, new HeartbeatRequest()));
                HeartbeatResponse hb2Resp = ReadResponsePayload<HeartbeatResponse>(
                    harness, hb2Id, nameof(HeartbeatResponse), "second HeartbeatRequest", maxPacketsToRead: 4);
                AssertEqual(true, hb2Resp.UtcServerTime > 0, "second HeartbeatRequest succeeds");

                AssertEqual(0, harness.Session.TaskSnapshotProgress.Count,
                    "HeartbeatRequest does not run TaskModule.SendSnapshotTaskSync");
                AssertEqual(0, harness.Session.player.ArchiveUnlockedCgs.Count,
                    "HeartbeatRequest does not run ArchiveCgModule.Reconcile");
                AssertEqual(savesAfterFirstHb, playerSaves.ReplaceOneCalls,
                    "steady-state HeartbeatRequest performs zero additional Player saves");

                // 2. Send a state-mutating request followed by a HeartbeatRequest fence and collect all packets until fence response.
                int signId = ++packetId;
                harness.WriteClientBytes(LoopbackSessionHarness.SerializeClientRequestFrame(
                    nameof(ChangePlayerSignRequest), signId, new ChangePlayerSignRequest { Msg = "perf-sync-check" }));
                int fenceId = ++packetId;
                harness.WriteClientBytes(LoopbackSessionHarness.SerializeClientRequestFrame(
                    nameof(HeartbeatRequest), fenceId, new HeartbeatRequest()));

                bool sawSignResponse = false;
                bool sawNotifyTask = false;
                bool sawNotifyArchiveCgs = false;
                bool sawFence = false;
                for (int i = 0; i < 64 && !sawFence; i++)
                {
                    Packet packet = harness.ReadPacket("state-mutating request + post-request pushes");
                    if (packet.Type == Packet.ContentType.Response)
                    {
                        Packet.Response response = MessagePackSerializer.Deserialize<Packet.Response>(packet.Content);
                        if (response.Id == signId)
                        {
                            ChangePlayerSignResponse signResp = MessagePackSerializer.Deserialize<ChangePlayerSignResponse>(response.Content);
                            AssertEqual(0, signResp.Code, "ChangePlayerSignRequest succeeds");
                            sawSignResponse = true;
                        }
                        else if (response.Id == fenceId)
                        {
                            HeartbeatResponse fenceResp = MessagePackSerializer.Deserialize<HeartbeatResponse>(response.Content);
                            AssertEqual(true, fenceResp.UtcServerTime > 0, "fence HeartbeatRequest succeeds");
                            sawFence = true;
                        }
                    }
                    else if (packet.Type == Packet.ContentType.Push)
                    {
                        Packet.Push push = MessagePackSerializer.Deserialize<Packet.Push>(packet.Content);
                        if (push.Name == nameof(NotifyTask))
                            sawNotifyTask = true;
                        else if (push.Name == nameof(NotifyArchiveCgs))
                            sawNotifyArchiveCgs = true;
                    }
                }

                AssertEqual(true, sawSignResponse, "ChangePlayerSignResponse received");
                AssertEqual(true, sawFence, "fence HeartbeatResponse received");
                AssertEqual(true, sawNotifyTask, "state-mutating request triggers SendSnapshotTaskSync (NotifyTask pushed)");
                AssertEqual(true, harness.Session.TaskSnapshotProgress.Count > 0, "state-mutating request populates TaskSnapshotProgress");
                AssertEqual(true, sawNotifyArchiveCgs, "state-mutating request triggers ArchiveCgModule.Reconcile (NotifyArchiveCgs pushed)");
                AssertEqual(true, harness.Session.player.ArchiveUnlockedCgs.Count > 0, "state-mutating request persists unlocked Archive CGs");
            }
            finally
            {
                MongoCollectionOverride.SetStaticField(guildCollectionField, origGuildCollection!);
            }
        }

        private static void ValidateCrossPlayerDirtyFlagRecovery()
        {
            IMongoClient client = AscNet.Common.Common.db.Client;
            string databaseName = "ascnet_perf_dirty_" + Guid.NewGuid().ToString("N");
            IMongoDatabase isolatedDb = client.GetDatabase(databaseName);

            FieldInfo playerCollectionField = MongoCollectionOverride.RequiredCollectionField(typeof(Player));
            FieldInfo characterCollectionField = MongoCollectionOverride.RequiredCollectionField(typeof(Character));
            FieldInfo inventoryCollectionField = MongoCollectionOverride.RequiredCollectionField(typeof(Inventory));
            FieldInfo stageCollectionField = MongoCollectionOverride.RequiredCollectionField(typeof(Stage));
            FieldInfo guildCollectionField = MongoCollectionOverride.RequiredCollectionField(typeof(Guild));

            object? origPlayer = playerCollectionField.GetValue(null);
            object? origCharacter = characterCollectionField.GetValue(null);
            object? origInventory = inventoryCollectionField.GetValue(null);
            object? origStage = stageCollectionField.GetValue(null);
            object? origGuild = guildCollectionField.GetValue(null);

            try
            {
                IMongoCollection<Player> testPlayers = isolatedDb.GetCollection<Player>("players");
                IMongoCollection<Character> testCharacters = isolatedDb.GetCollection<Character>("characters");
                IMongoCollection<Inventory> testInventory = isolatedDb.GetCollection<Inventory>("inventory");
                IMongoCollection<Stage> testStages = isolatedDb.GetCollection<Stage>("stages");
                IMongoCollection<Guild> testGuilds = isolatedDb.GetCollection<Guild>("guilds");

                MongoCollectionOverride.SetStaticField(playerCollectionField, testPlayers);
                MongoCollectionOverride.SetStaticField(characterCollectionField, testCharacters);
                MongoCollectionOverride.SetStaticField(inventoryCollectionField, testInventory);
                MongoCollectionOverride.SetStaticField(stageCollectionField, testStages);
                MongoCollectionOverride.SetStaticField(guildCollectionField, testGuilds);

                PacketFactory.LoadPacketHandlers();

                const long actorUid = 88_811;
                const long targetUid = 88_812;
                int packetId = 88_820;

                Player actor = CreateDrawCompatibilityPlayer(actorUid);
                actor.PlayerData.Level = 80;
                Player target = CreateDrawCompatibilityPlayer(targetUid);
                target.PlayerData.Level = 80;
                Character targetChar = CreateDrawCompatibilityCharacter(targetUid);
                Inventory targetInv = CreateDrawCompatibilityInventory(targetUid, [new Item { Id = Inventory.Coin, Count = 500 }]);
                Stage targetStage = new() { Uid = targetUid, Stages = new() };

                // 4a. Seed a cross-player pending guild membership change for targetUid and mark dirty.
                Guild pendingGuild = new()
                {
                    Id = 900_001,
                    Name = "PerfDirtyGuild",
                    LeaderId = actorUid,
                    Level = 1,
                    IconId = 1,
                    Active = true,
                    MaxMembers = 30,
                    MemberIds = [actorUid, targetUid],
                    Members = new()
                    {
                        [actorUid] = new GuildMemberState { Rank = 1, JoinedAt = 1_700_000_000 },
                        [targetUid] = new GuildMemberState { Rank = 4, JoinedAt = 1_700_000_000 }
                    },
                    PendingMembershipChanges = [targetUid]
                };

                // 4b. Seed a cross-player Theatre6 defense outcome in actor's outbox targeting targetUid and mark dirty.
                int validRankId = TableReaderV2.Parse<AscNet.Table.V2.share.theatre6pvp.Theatre6PvpRankTable>().First().Id;
                const int defenseSeasonId = 1;
                const int defenseBattleId = 777;
                actor.Theatre6.Pvp.PendingDefenseOutcomes.Add(new Theatre6DefenseOutcome
                {
                    SeasonId = defenseSeasonId,
                    BattleId = defenseBattleId,
                    AttackerId = actorUid,
                    DefenderId = targetUid,
                    DefenderRankId = validRankId,
                    AttackerRankId = validRankId,
                    AttackerWin = false,
                    AttackerName = "Attacker",
                    CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                });

                testPlayers.InsertMany([actor, target]);
                testCharacters.InsertOne(targetChar);
                testInventory.InsertOne(targetInv);
                testStages.InsertOne(targetStage);
                testGuilds.InsertOne(pendingGuild);

                GuildModule.MarkParticipantDirty(targetUid);
                Theatre6PvpModule.MarkDefenderDirty(targetUid);
                AssertEqual(true, GuildModule.NeedsRecovery(targetUid), "GuildModule.NeedsRecovery is true after cross-player dirty mark");
                AssertEqual(true, Theatre6PvpModule.NeedsRecovery(targetUid), "Theatre6PvpModule.NeedsRecovery is true after cross-player dirty mark");

                // Target player sends a non-guild, non-Theatre6 request (HeartbeatRequest) through real Session dispatch.
                using LoopbackSessionHarness harness = new(targetChar, target, targetInv, "dirty-flag-recovery-test", startClientLoop: false);
                harness.Session.stage = targetStage;
                harness.Session.Start();

                int hbId = ++packetId;
                harness.WriteClientBytes(LoopbackSessionHarness.SerializeClientRequestFrame(
                    nameof(HeartbeatRequest), hbId, new HeartbeatRequest()));
                HeartbeatResponse hbResp = ReadResponsePayload<HeartbeatResponse>(
                    harness, hbId, nameof(HeartbeatResponse), "dirty-flag recovery HeartbeatRequest", maxPacketsToRead: 8);
                AssertEqual(true, hbResp.UtcServerTime > 0, "HeartbeatRequest succeeds while triggering dirty-flag recovery");

                // Verify GuildModule recovery ran and cleared both the pending membership change and the dirty flag.
                AssertEqual(false, GuildModule.NeedsRecovery(targetUid),
                    "GuildModule dirty flag cleared after non-guild request recovery");
                Guild reloadedGuild = testGuilds.Find(g => g.Id == pendingGuild.Id).Single();
                AssertEqual(false, reloadedGuild.PendingMembershipChanges.Contains(targetUid),
                    "GuildModule.RecoverParticipant drained PendingMembershipChanges for target player");

                // Verify Theatre6PvpModule recovery ran, applied the defense outcome watermark, retired attacker outbox, and cleared dirty flag.
                AssertEqual(false, Theatre6PvpModule.NeedsRecovery(targetUid),
                    "Theatre6PvpModule dirty flag cleared after non-Theatre6 request recovery");
                AssertEqual(true,
                    harness.Session.player.Theatre6.Pvp.AppliedDefenseWatermarks.Any(
                        w => w.SeasonId == defenseSeasonId && w.AttackerId == actorUid && w.HighestAppliedBattleId >= defenseBattleId),
                    "Theatre6PvpModule.RecoverPendingDefense delivered defense outcome to target player");
                Player reloadedActor = testPlayers.Find(p => p.PlayerData.Id == actorUid).Single();
                AssertEqual(0, reloadedActor.Theatre6.Pvp.PendingDefenseOutcomes.Count,
                    "Theatre6PvpModule.RecoverPendingDefense retired delivered outcome from attacker outbox");
            }
            finally
            {
                MongoCollectionOverride.SetStaticField(playerCollectionField, origPlayer!);
                MongoCollectionOverride.SetStaticField(characterCollectionField, origCharacter!);
                MongoCollectionOverride.SetStaticField(inventoryCollectionField, origInventory!);
                MongoCollectionOverride.SetStaticField(stageCollectionField, origStage!);
                MongoCollectionOverride.SetStaticField(guildCollectionField, origGuild!);
                client.DropDatabase(databaseName);
            }
        }

        private static void ValidateRewardAndStrongholdRollback()
        {
            using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForDailySignInCompatibility(
                out RecordingMongoCollectionProxy<Player> playerSaves,
                out RecordingMongoCollectionProxy<Character> charSaves,
                out RecordingMongoCollectionProxy<Inventory> invSaves);

            const long playerId = 88_831;
            Character character = CreateDrawCompatibilityCharacter(playerId);
            Player player = CreateDrawCompatibilityPlayer(playerId);
            player.PlayerData.Level = 80;
            Inventory inventory = CreateDrawCompatibilityInventory(playerId, [new Item { Id = Inventory.Coin, Count = 1_000 }]);
            using LoopbackSessionHarness harness = new(character, player, inventory, "reward-stronghold-rollback-test", startClientLoop: false);

            // 5a. Item-only grant succeeds, then rolls back cleanly on simulated inventory save failure.
            RewardGoodsTable coinGoods = new()
            {
                TemplateId = Inventory.Coin,
                Count = 250
            };
            RewardHandler.ApplyRewardsOnceAndPersist(
                [new RewardGrant("perf-item-ok", [coinGoods])],
                harness.Session);
            AssertEqual(1_250L, harness.Session.inventory.Items.Single(i => i.Id == Inventory.Coin).Count,
                "item-only grant adds coins");
            AssertEqual(true, harness.Session.inventory.AppliedRewardClaims.Contains("perf-item-ok", StringComparer.Ordinal),
                "item-only grant records claim key");

            invSaves.ThrowOnReplaceOne = true;
            try
            {
                bool threw = false;
                try
                {
                    RewardHandler.ApplyRewardsOnceAndPersist(
                        [new RewardGrant("perf-item-fail", [coinGoods])],
                        harness.Session);
                }
                catch (MongoException)
                {
                    threw = true;
                }
                AssertEqual(true, threw, "item-only grant throws MongoException on inventory save failure");
            }
            finally
            {
                invSaves.ThrowOnReplaceOne = false;
            }
            AssertEqual(1_250L, harness.Session.inventory.Items.Single(i => i.Id == Inventory.Coin).Count,
                "failed item-only grant rolls back coin balance");
            AssertEqual(false, harness.Session.inventory.AppliedRewardClaims.Contains("perf-item-fail", StringComparer.Ordinal),
                "failed item-only grant rolls back claim key");

            // 5b. Character + Equip grant succeeds, then rolls back cleanly on simulated character save failure.
            List<CharacterTable> candidateChars = TableReaderV2.Parse<CharacterTable>()
                .Where(c => c.Type == 1 && !harness.Session.character.Characters.Any(owned => owned.Id == c.Id))
                .Take(2)
                .ToList();
            AssertEqual(2, candidateChars.Count, "two unowned characters available for reward test");
            EquipTable candidateEquip = TableReaderV2.Parse<EquipTable>().First(e => e.Site == 0);

            int equipCountBeforeSuccess = harness.Session.character.Equips.Count;
            RewardHandler.ApplyRewardsOnceAndPersist(
                [
                    new RewardGrant("perf-char-equip-ok",
                    [
                        new RewardGoodsTable { TemplateId = candidateChars[0].Id, Count = 1 },
                        new RewardGoodsTable { TemplateId = candidateEquip.Id, Count = 1 }
                    ])
                ],
                harness.Session);
            AssertEqual(true, harness.Session.character.Characters.Any(c => c.Id == candidateChars[0].Id),
                "character+equip grant adds character");
            AssertEqual(true, harness.Session.character.Equips.Count > equipCountBeforeSuccess,
                "character+equip grant adds equips");
            AssertEqual(true, harness.Session.character.AppliedRewardClaims.Contains("perf-char-equip-ok", StringComparer.Ordinal),
                "character+equip grant records claim key");

            int charCountBeforeFail = harness.Session.character.Characters.Count;
            int equipCountBeforeFail = harness.Session.character.Equips.Count;
            charSaves.ThrowOnReplaceOne = true;
            try
            {
                bool threw = false;
                try
                {
                    RewardHandler.ApplyRewardsOnceAndPersist(
                        [
                            new RewardGrant("perf-char-equip-fail",
                            [
                                new RewardGoodsTable { TemplateId = candidateChars[1].Id, Count = 1 },
                                new RewardGoodsTable { TemplateId = candidateEquip.Id, Count = 1 }
                            ])
                        ],
                        harness.Session);
                }
                catch (MongoException)
                {
                    threw = true;
                }
                AssertEqual(true, threw, "character+equip grant throws MongoException on character save failure");
            }
            finally
            {
                charSaves.ThrowOnReplaceOne = false;
            }
            AssertEqual(charCountBeforeFail, harness.Session.character.Characters.Count,
                "failed character+equip grant rolls back character count");
            AssertEqual(false, harness.Session.character.Characters.Any(c => c.Id == candidateChars[1].Id),
                "failed character+equip grant does not retain rolled-back character");
            AssertEqual(equipCountBeforeFail, harness.Session.character.Equips.Count,
                "failed character+equip grant rolls back equip count");
            AssertEqual(false, harness.Session.character.AppliedRewardClaims.Contains("perf-char-equip-fail", StringComparer.Ordinal),
                "failed character+equip grant rolls back claim key");

            // 5c. StrongholdModule cycle-expiry rollover failure preserves StrongholdState and Mails untouched.
            Type strongholdModule = RequiredAscNetGameServerType("AscNet.GameServer.Handlers.StrongholdModule");
            MethodInfo prepareLogin = RequiredMethod(strongholdModule, "PrepareLogin", BindingFlags.Static | BindingFlags.NonPublic,
                [typeof(Player), typeof(DateTimeOffset)]);

            List<StrongholdActivityTable> activities = TableReaderV2.Parse<StrongholdActivityTable>();
            StrongholdActivityTable special = activities.Single(row => row.Id == 79);
            const uint savedBegin = 1_788_021_239;
            long expiry = savedBegin + (long)special.OneCycleSeconds;

            Player shPlayer = CreateDrawCompatibilityPlayer(88_832);
            shPlayer.PlayerData.Level = 80;
            shPlayer.Stronghold.ActivityId = special.Id;
            shPlayer.Stronghold.BeginTime = savedBegin;
            prepareLogin.Invoke(null, [shPlayer, DateTimeOffset.FromUnixTimeSeconds(savedBegin)]);

            // Mark one group finished so SettleExpiredCycle would produce settlement mail during rollover.
            StrongholdLevelTable level = TableReaderV2.Parse<StrongholdLevelTable>().Single(row => row.Id == 1);
            Dictionary<int, ConditionTable> conditions = TableReaderV2.Parse<ConditionTable>().ToDictionary(row => row.Id);
            StrongholdRewardTable eligibleReward = TableReaderV2.Parse<StrongholdRewardTable>()
                .First(row => row.LevelId == level.Id && conditions[row.Condition].Type == 10131);
            int completedGroup = conditions[eligibleReward.Condition].Params[0];
            StrongholdGroupStageData groupStages = shPlayer.Stronghold.GroupStageDatas.Single(row => row.Id == completedGroup);
            shPlayer.Stronghold.GroupInfos.Single(row => row.Id == completedGroup).FinishStageIds =
                groupStages.StageIds.Select(id => (int)id).ToList();
            shPlayer.Stronghold.FinishGroupIds = [completedGroup];
            shPlayer.Stronghold.FinishGroupInfos = [new() { Id = completedGroup, UsedElectricEnergy = 15, UsedSystemElectricEnergy = 20 }];
            shPlayer.Mails =
            [
                new PlayerMail
                {
                    Id = "existing-stronghold-mail",
                    Title = "Pre-existing",
                    Content = "Keep intact",
                    SendName = "System",
                    CreateTime = savedBegin,
                    ExpireTime = savedBegin + 86400 * 30
                }
            ];

            string strongholdBefore = Convert.ToHexString(shPlayer.Stronghold.ToBson());
            string mailsBefore = Convert.ToHexString(new BsonDocument("mails", new BsonArray(shPlayer.Mails.Select(m => m.ToBsonDocument()))).ToBson());

            playerSaves.ThrowOnReplaceOne = true;
            try
            {
                bool threw = false;
                try
                {
                    prepareLogin.Invoke(null, [shPlayer, DateTimeOffset.FromUnixTimeSeconds(expiry)]);
                }
                catch (TargetInvocationException ex) when (ex.InnerException is MongoException)
                {
                    threw = true;
                }
                AssertEqual(true, threw, "StrongholdModule rollover throws MongoException on player save failure");
            }
            finally
            {
                playerSaves.ThrowOnReplaceOne = false;
            }

            string strongholdAfterFail = Convert.ToHexString(shPlayer.Stronghold.ToBson());
            string mailsAfterFail = Convert.ToHexString(new BsonDocument("mails", new BsonArray(shPlayer.Mails.Select(m => m.ToBsonDocument()))).ToBson());
            AssertEqual(strongholdBefore, strongholdAfterFail, "StrongholdModule rollback preserves StrongholdState exactly");
            AssertEqual(mailsBefore, mailsAfterFail, "StrongholdModule rollback preserves Mails exactly");

            // Retrying after transient save failure clears succeeds cleanly.
            prepareLogin.Invoke(null, [shPlayer, DateTimeOffset.FromUnixTimeSeconds(expiry)]);
            AssertEqual(true, shPlayer.Stronghold.ActivityId != special.Id, "StrongholdModule rollover succeeds after transient failure clears");
        }
    }
}
