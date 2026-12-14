using System.Buffers.Binary;
using System.Net;
using System.Reflection;
using AscNet.Common;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer;
using AscNet.GameServer.Commands;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.fuben.simulatetrain;
using AscNet.Table.V2.share.item;
using AscNet.Table.V2.share.task;
using MessagePack;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Bson.Serialization.Options;
using MongoDB.Driver;

namespace AscNet.Test;

internal partial class Program
{
    private static void ValidateStructuralInvariants()
    {
        ValidatePersistedBsonDictionaries();
        ValidateSparseBsonNestedAndQuerySafety();
        ValidateTableShortRowAndBlankLineIntegrity();
        ValidateInventoryIndexVersionTracking();
        ValidateGuildPendingLoginIndexPlan();
        ValidateEconomyAndPersistenceRegressionGuards();
        ValidateDeadlockAndPreLoginHardening();
        ValidateRegistrationAndMathHygiene();
        ValidateAllHandlersAdversarialFuzz();
        Console.WriteLine("Structural invariant and all-handler adversarial fuzz checks passed.");
    }

    private static void ValidatePersistedBsonDictionaries()
    {
        HashSet<Type> rootSet =
        [
            typeof(Player), typeof(Character), typeof(Inventory), typeof(Stage), typeof(Guild), typeof(Account),
            typeof(VoteRecord), typeof(BossInshotRankEntry), typeof(TransfiniteTowerRankEntry),
            typeof(SameColorGameRankEntry)
        ];
        // Also discover every IMongoCollection<T> root type across Common and GameServer automatically.
        foreach (Assembly asm in new[] { typeof(Player).Assembly, typeof(Session).Assembly })
        {
            foreach (Type type in asm.GetTypes())
            {
                foreach (FieldInfo f in type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                {
                    if (f.FieldType.IsGenericType && f.FieldType.GetGenericTypeDefinition() == typeof(IMongoCollection<>))
                    {
                        Type docType = f.FieldType.GetGenericArguments()[0];
                        if (docType != typeof(BsonDocument))
                            rootSet.Add(docType);
                    }
                }
            }
        }
        HashSet<Type> visited = [];
        Queue<Type> queue = new(rootSet);
        List<string> violations = [];

        void CheckMember(Type owner, MemberInfo member, Type memberType)
        {
            if (member.IsDefined(typeof(BsonIgnoreAttribute), true)) return;
            if (memberType.IsGenericType && memberType.GetGenericTypeDefinition() == typeof(Dictionary<,>))
            {
                Type keyType = memberType.GetGenericArguments()[0];
                if (keyType != typeof(string))
                {
                    var dictOpt = member.GetCustomAttribute<BsonDictionaryOptionsAttribute>();
                    var customSer = member.GetCustomAttribute<BsonSerializerAttribute>();
                    if (customSer is null && (dictOpt is null || dictOpt.Representation == DictionaryRepresentation.Document))
                        violations.Add($"{owner.FullName}.{member.Name}");
                }
            }
            queue.Enqueue(memberType);
        }

        while (queue.Count > 0)
        {
            Type t = queue.Dequeue();
            if (!visited.Add(t)) continue;
            if (t.IsPrimitive || t == typeof(string) || t.IsEnum || t == typeof(ObjectId) || t == typeof(DateTime))
                continue;
            if (t.IsArray)
            {
                if (t.GetElementType() is { } elem) queue.Enqueue(elem);
                continue;
            }
            if (t.IsGenericType)
            {
                foreach (Type arg in t.GetGenericArguments()) queue.Enqueue(arg);
                if (t.Namespace?.StartsWith("System", StringComparison.Ordinal) == true) continue;
            }
            if (t.Namespace?.StartsWith("AscNet", StringComparison.Ordinal) != true) continue;

            foreach (PropertyInfo prop in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!prop.CanRead || !prop.CanWrite || prop.GetIndexParameters().Length > 0) continue;
                CheckMember(t, prop, prop.PropertyType);
            }
            foreach (FieldInfo field in t.GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                if (field.IsInitOnly || field.IsLiteral) continue;
                CheckMember(t, field, field.FieldType);
            }
        }
        AssertEqual(0, violations.Count, $"Persisted non-string dictionaries missing ArrayOfDocuments/BsonSerializer: {string.Join(", ", violations)}");

        StrongholdGroupStageData stageData = new() { Id = 1, StageBuffId = new() { [101] = 202 } };
        StrongholdGroupStageData roundTripped = BsonSerializer.Deserialize<StrongholdGroupStageData>(stageData.ToBson());
        AssertEqual(202, roundTripped.StageBuffId[101], "StrongholdGroupStageData.StageBuffId survives ArrayOfDocuments BSON round-trip");

        // Legacy pre-sparse documents that stored empty StageBuffId as {} (BsonType.Document) must still deserialize cleanly.
        BsonDocument legacyEmptyDoc = new()
        {
            { "Id", 2 },
            { "StageIds", new BsonArray() },
            { "StageBuffId", new BsonDocument() },
            { "SupportId", 0 },
            { "ExtendBuffId", 0 }
        };
        StrongholdGroupStageData legacyLoaded = BsonSerializer.Deserialize<StrongholdGroupStageData>(legacyEmptyDoc);
        AssertEqual(0, legacyLoaded.StageBuffId.Count, "Legacy empty Document StageBuffId deserializes without FormatException");
    }

    private static void ValidateSparseBsonNestedAndQuerySafety()
    {
        long uid = 981_001;
        Player.collection.DeleteMany(x => x.PlayerData.Id == uid);
        try
        {
            Player p = CreateDrawCompatibilityPlayer(uid);
            p.Id = ObjectId.GenerateNewId();
            p.EquipChipAutoRecycleSite.RecycleStar.Clear();
            p.EquipChipAutoRecycleSite.Days = 0;
            p.EquipChipAutoRecycleSite.SetRecycleTime = 0;
            p.SimulatedBattlefield.BossActivityNo = 1001;
            p.SimulatedBattlefield.BossLevelType = 0;
            Player.collection.InsertOne(p);

            Player reloaded = Player.collection.Find(x => x.PlayerData.Id == uid).First();
            AssertEqual(0, reloaded.EquipChipAutoRecycleSite.RecycleStar.Count,
                "Cleared EquipChipAutoRecycleSite.RecycleStar must not revert to [1,2,3,4] under sparse BSON");

            long matched = Player.collection.CountDocuments(
                Builders<Player>.Filter.Eq(x => x.PlayerData.Id, uid) &
                Builders<Player>.Filter.Eq(x => x.SimulatedBattlefield.BossActivityNo, 1001) &
                Builders<Player>.Filter.Eq(x => x.SimulatedBattlefield.BossLevelType, 0));
            AssertEqual(1L, matched, "Default-valued BossLevelType==0 must remain queryable in MongoDB under sparse BSON");
        }
        finally
        {
            Player.collection.DeleteMany(x => x.PlayerData.Id == uid);
        }
    }

    private static void ValidateTableShortRowAndBlankLineIntegrity()
    {
        foreach (SimulateTrainMonsterTable row in TableReaderV2.Parse<SimulateTrainMonsterTable>())
        {
            foreach (PropertyInfo prop in typeof(SimulateTrainMonsterTable).GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (prop.PropertyType == typeof(string)
                    || (prop.PropertyType.IsGenericType && prop.PropertyType.GetGenericTypeDefinition() == typeof(List<>)))
                {
                    if (prop.GetValue(row) is null)
                        throw new InvalidDataException($"SimulateTrainMonsterTable.{prop.Name} was null on row Id={row.Id}.");
                }
            }
        }

        List<TaskTable> cnTasks = TableReaderV2.Parse<TaskTable>("cn");
        int sample = Math.Min(cnTasks.Count, 10);
        for (int i = 0; i < sample; i++)
        {
            foreach (PropertyInfo prop in typeof(TaskTable).GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (prop.PropertyType == typeof(string)
                    || (prop.PropertyType.IsGenericType && prop.PropertyType.GetGenericTypeDefinition() == typeof(List<>)))
                {
                    if (prop.GetValue(cnTasks[i]) is null)
                        throw new InvalidDataException($"Regional TaskTable(cn).{prop.Name} was null on row Id={cnTasks[i].Id}.");
                }
            }
        }
    }

    private static void ValidateInventoryIndexVersionTracking()
    {
        Inventory inv = CreateDrawCompatibilityInventory(981_002, [new Item { Id = 1, Count = 10 }]);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        AssertEqual(10L, inv.CombinedCount(1, now), "Initial inventory count");

        // Same-count replacement invalidates slot index via List<T>._version automatically.
        inv.Items[0] = new Item { Id = 2, Count = 50 };
        AssertEqual(0L, inv.CombinedCount(1, now), "Replaced item id reports 0");
        AssertEqual(50L, inv.CombinedCount(2, now), "Replacement item id reports 50");

        // Invalidate + ApplyDelta must not mark stale index valid.
        inv.InvalidateItemIndex();
        inv.Do(3, 7);
        AssertEqual(50L, inv.CombinedCount(2, now), "Existing item remains visible after Invalidate + Do");
        AssertEqual(7L, inv.CombinedCount(3, now), "Newly added item is visible after Invalidate + Do");
    }

    private static void ValidateGuildPendingLoginIndexPlan()
    {
        Guild.EnsureIndexes();
        var cmd = new BsonDocument
        {
            { "explain", new BsonDocument
                {
                    { "find", "guilds" },
                    { "filter", new BsonDocument("$or", new BsonArray
                        {
                            new BsonDocument("$and", new BsonArray
                            {
                                new BsonDocument("pending_operation", new BsonDocument("$ne", BsonNull.Value)),
                                new BsonDocument("$or", new BsonArray
                                {
                                    new BsonDocument("pending_operation.ActorId", 981_003L),
                                    new BsonDocument("pending_operation.Players.Uid", 981_003L)
                                })
                            }),
                            new BsonDocument("pending_membership_changes", 981_003L),
                            new BsonDocument("$and", new BsonArray
                            {
                                new BsonDocument("active", false),
                                new BsonDocument("creation_reserved", true),
                                new BsonDocument("leader_id", 981_003L)
                            })
                        })
                    }
                }
            },
            { "verbosity", "queryPlanner" }
        };
        BsonDocument explain = Common.Common.db.RunCommand<BsonDocument>(cmd);
        BsonDocument winningPlan = explain["queryPlanner"]["winningPlan"].AsBsonDocument;
        AssertEqual(false, winningPlan.ToJson().Contains("\"COLLSCAN\"", StringComparison.Ordinal),
            $"Guild.FindPendingForLogin winningPlan must use IXSCAN across all $or branches (got: {winningPlan})");
    }

    private static void ValidateEconomyAndPersistenceRegressionGuards()
    {
        PacketFactory.LoadPacketHandlers();
        long uid = 981_004;
        Player.collection.DeleteMany(x => x.PlayerData.Id == uid);
        Character.collection.DeleteMany(x => x.Uid == uid);
        Inventory.collection.DeleteMany(x => x.Uid == uid);
        Stage.collection.DeleteMany(x => x.Uid == uid);
        try
        {
            Player player = CreateDrawCompatibilityPlayer(uid);
            player.Id = ObjectId.GenerateNewId();
            Character character = CreateDrawCompatibilityCharacter(uid);
            character.Id = ObjectId.GenerateNewId();
            Inventory inventory = CreateDrawCompatibilityInventory(uid, []);
            inventory.Id = ObjectId.GenerateNewId();
            Stage stage = CreateLoginAccountCompatibilityStage(uid);
            stage.Id = ObjectId.GenerateNewId();
            Player.collection.InsertOne(player);
            Character.collection.InsertOne(character);
            Inventory.collection.InsertOne(inventory);
            Stage.collection.InsertOne(stage);

            using LoopbackSessionHarness harness = new(character, player, inventory, "structural-econ-guard", startClientLoop: false);
            harness.Session.stage = stage;

            // 1. Free furniture exploit (missing FurnitureCoin stack must reject, not treat null < cost as false).
            int validTypeId = TableReaderV2.Parse<AscNet.Table.V2.share.dormitory.furniture.FurnitureTypeTable>().First().Id;
            InvokeRequestHandler(harness, nameof(CreateFurnitureRequest), 1, new CreateFurnitureRequest
            {
                TypeIds = [validTypeId], Count = 1, CostA = 100, CostB = 100, CostC = 100
            });
            AssertEqual(0, player.Dorm.Furniture.Count, "CreateFurnitureRequest must reject when FurnitureCoin is absent");

            // 2. PlayerModule / PhotographModule missing Save() regression checks.
            InvokeRequestHandler(harness, nameof(ChangePlayerNameRequest), 2, new ChangePlayerNameRequest { Name = "SavedName42" });
            InvokeRequestHandler(harness, nameof(ChangeCommunicationRequest), 3, new ChangeCommunicationRequest { Id = 1001 });
            InvokeRequestHandler(harness, nameof(AddPlayerDisplayCharIdRequest), 4, new AddPlayerDisplayCharIdRequest { CharId = 1021001 });
            InvokeRequestHandler(harness, nameof(ChangeDisplayRequest), 5, new ChangeDisplayRequest { BackgroundId = 14000002, CharId = 1021001, FashionId = 0 });

            Player reloaded = Player.collection.Find(x => x.PlayerData.Id == uid).First();
            AssertEqual("SavedName42", reloaded.PlayerData.Name, "ChangePlayerNameRequest persists to MongoDB");
            AssertEqual(true, reloaded.PlayerData.Communications.Contains(1001), "ChangeCommunicationRequest persists to MongoDB");
            AssertEqual(true, reloaded.PlayerData.DisplayCharIdList.Contains(1021001), "AddPlayerDisplayCharIdRequest persists to MongoDB");
            AssertEqual(14000002, reloaded.UseBackgroundId, "ChangeDisplayRequest persists background to MongoDB");
        }
        finally
        {
            Player.collection.DeleteMany(x => x.PlayerData.Id == uid);
            Character.collection.DeleteMany(x => x.Uid == uid);
            Inventory.collection.DeleteMany(x => x.Uid == uid);
            Stage.collection.DeleteMany(x => x.Uid == uid);
        }
    }

    private static void ValidateDeadlockAndPreLoginHardening()
    {
        // 1. Pre-login oversized frame (> 16 KiB) must be rejected immediately without allocating 4-8 MiB.
        using (LoopbackSessionHarness preLogin = new(CreateDrawCompatibilityCharacter(981_005), sessionId: "prelogin-frame-cap", authenticate: false))
        {
            byte[] header = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(header, 64 * 1024);
            preLogin.WriteClientBytes(header);
            if (!preLogin.Session.Completion.Wait(TimeSpan.FromSeconds(5)))
                throw new InvalidDataException("Pre-login session did not disconnect on >16 KiB frame header.");
        }

        // 1b. Pre-login malformed inner Request envelope must also disconnect immediately.
        using (LoopbackSessionHarness preLoginInner = new(CreateDrawCompatibilityCharacter(981_007), sessionId: "prelogin-malformed-inner", authenticate: false))
        {
            byte[] badOuter = MessagePackSerializer.Serialize(new Packet
            {
                No = 1,
                Type = Packet.ContentType.Request,
                Content = [0xC0]
            }, MessagePackSerializerOptions.Standard.WithCompression(MessagePackCompression.Lz4Block));
            Crypto.HaruCrypt.Encrypt(badOuter);
            byte[] badFrame = new byte[sizeof(int) + badOuter.Length];
            BinaryPrimitives.WriteInt32LittleEndian(badFrame, badOuter.Length);
            badOuter.CopyTo(badFrame, sizeof(int));
            preLoginInner.WriteClientBytes(badFrame);
            if (!preLoginInner.Session.Completion.Wait(TimeSpan.FromSeconds(5)))
                throw new InvalidDataException("Pre-login session did not disconnect on malformed inner Request envelope.");
        }

        // 1c. ConfigController.PublicHttpOrigin must reject X-Forwarded-Host containing UserInfo or Fragment.
        MethodInfo? publicOriginMethod = typeof(AscNet.SDKServer.SDKServer).Assembly
            .GetType("AscNet.SDKServer.Controllers.ConfigController")?
            .GetMethod("PublicHttpOrigin", BindingFlags.NonPublic | BindingFlags.Static);
        if (publicOriginMethod is not null)
        {
            var fakeCtx = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            fakeCtx.Request.Scheme = "http";
            fakeCtx.Request.Host = new Microsoft.AspNetCore.Http.HostString("127.0.0.1", 8080);
            fakeCtx.Request.Headers["X-Forwarded-Host"] = "user:pass@evil.example";
            AssertEqual("http://127.0.0.1:8080", (string)publicOriginMethod.Invoke(null, [fakeCtx])!,
                "PublicHttpOrigin rejects X-Forwarded-Host with UserInfo");
            fakeCtx.Request.Headers["X-Forwarded-Host"] = "evil.example#frag";
            AssertEqual("http://127.0.0.1:8080", (string)publicOriginMethod.Invoke(null, [fakeCtx])!,
                "PublicHttpOrigin rejects X-Forwarded-Host with Fragment");
            fakeCtx.Request.Headers["X-Forwarded-Host"] = "valid.example:8443";
            fakeCtx.Request.Headers["X-Forwarded-Proto"] = "https";
            AssertEqual("https://valid.example:8443", (string)publicOriginMethod.Invoke(null, [fakeCtx])!,
                "PublicHttpOrigin accepts clean host:port and proto");
        }

        // 2. Encrypted MessagePack nil (0xC0) packet must throw InvalidDataException in PacketCodec.Decode, never null.
        byte[] nilBody = [0xC0];
        Crypto.HaruCrypt.Encrypt(nilBody);
        bool rejected = false;
        try { _ = PacketCodec.Decode(nilBody); }
        catch (InvalidDataException) { rejected = true; }
        AssertEqual(true, rejected, "PacketCodec.Decode rejects null/0xC0 packets");

        // 3. DisconnectProtocol(persistState: false) must not deadlock with GuildModule.MembershipLock when PlayerOperationLock is held.
        long uid = 981_006;
        using LoopbackSessionHarness lockHarness = new(CreateDrawCompatibilityCharacter(uid), sessionId: "deadlock-free-disconnect", startClientLoop: false);
        Server.Instance.Sessions.TryAdd(lockHarness.Session.id, lockHarness.Session);
        try
        {
            using ManualResetEventSlim membershipHeld = new(false);
            using ManualResetEventSlim releaseMembership = new(false);
            Task holder = Task.Run(() =>
            {
                lock (GuildModule.MembershipLock)
                {
                    membershipHeld.Set();
                    releaseMembership.Wait(TimeSpan.FromSeconds(5));
                }
            });
            AssertEqual(true, membershipHeld.Wait(TimeSpan.FromSeconds(2)), "Helper acquired MembershipLock");
            try
            {
                Task disconnectTask = Task.Run(() =>
                {
                    lock (Session.GetPlayerOperationLock(uid))
                        lockHarness.Session.DisconnectProtocol(persistState: false);
                });
                AssertEqual(true, disconnectTask.Wait(TimeSpan.FromSeconds(3)),
                    "DisconnectProtocol(persistState: false) under PlayerOperationLock must not deadlock on MembershipLock");
            }
            finally
            {
                releaseMembership.Set();
                holder.Wait(TimeSpan.FromSeconds(2));
            }
        }
        finally
        {
            Server.Instance.Sessions.TryRemove(KeyValuePair.Create(lockHarness.Session.id, lockHarness.Session));
        }
    }

    private static void ValidateRegistrationAndMathHygiene()
    {
        // Idempotent command/handler loading
        CommandFactory.LoadCommands();
        CommandFactory.LoadCommands();
        PacketFactory.LoadPacketHandlers();
        PacketFactory.LoadPacketHandlers();

        // Fractional bonus multiplier in TableExtensions.GetCharacterExp (15000 / 10000f == 1.5f)
        ItemTable expItem = new() { ItemType = (int)ItemType.CardExp, SubTypeParams = [1, 100, 15000] };
        AssertEqual(150, expItem.GetCharacterExp(1), "TableExtensions.GetCharacterExp preserves fractional 1.5x multiplier");

        // Character.GetMinCharacterFragment returns null instead of throwing on unknown ID
        AssertEqual(true, Character.GetMinCharacterFragment(-999_999) is null, "GetMinCharacterFragment handles unknown id cleanly");
    }

    private static void ValidateAllHandlersAdversarialFuzz()
    {
        PacketFactory.LoadPacketHandlers();
        HashSet<string> skip = new(StringComparer.Ordinal)
        {
            "HandshakeRequest", "LoginRequest", "ReconnectRequest", "PingRequest",
            "LogoutRequest", "KickOutRequest", "ReconnectAck",
            "ShareBackgroundRequest", "PhotoBackgroundRequest", "DlcWorldEnterSucceedRequest", "DormOutRequest"
        };

        Dictionary<string, Type> dtoTypes = new(StringComparer.Ordinal);
        foreach (Assembly asm in new[] { typeof(Player).Assembly, typeof(Session).Assembly })
        {
            foreach (Type t in asm.GetTypes())
            {
                if (t.IsClass && !t.IsAbstract && t.IsDefined(typeof(MessagePackObjectAttribute), false))
                    dtoTypes.TryAdd(t.Name, t);
            }
        }

        byte[] nilPayload = [0xC0];
        byte[] emptyPayload = [];
        byte[] emptyMapPayload = [0x80];
        List<string> failures = [];

        long baseUid = 982_000;
        long uid = baseUid;
        void CleanFuzzRange(long minUid, long maxUid)
        {
            Player.collection.DeleteMany(x => x.PlayerData.Id >= minUid && x.PlayerData.Id <= maxUid);
            Character.collection.DeleteMany(x => x.Uid >= minUid && x.Uid <= maxUid);
            Inventory.collection.DeleteMany(x => x.Uid >= minUid && x.Uid <= maxUid);
            Stage.collection.DeleteMany(x => x.Uid >= minUid && x.Uid <= maxUid);
            Guild.collection.DeleteMany(x => x.LeaderId >= minUid && x.LeaderId <= maxUid);
            BossInshotRankEntry.collection.DeleteMany(x => x.PlayerId >= minUid && x.PlayerId <= maxUid);
            TransfiniteTowerRankEntry.collection.DeleteMany(x => x.PlayerId >= minUid && x.PlayerId <= maxUid);
            SameColorGameRankEntry.collection.DeleteMany(x => x.PlayerId >= minUid && x.PlayerId <= maxUid);
            Common.Common.db.GetCollection<BsonDocument>("boss_activity_stories")
                .DeleteMany(Builders<BsonDocument>.Filter.Gte("uid", minUid) & Builders<BsonDocument>.Filter.Lte("uid", maxUid));
        }
        CleanFuzzRange(baseUid, baseUid + 128);
        LoopbackSessionHarness CreateFuzzHarness(long id)
        {
            Player p = CreateDrawCompatibilityPlayer(id);
            p.Id = ObjectId.GenerateNewId();
            Character c = CreateDrawCompatibilityCharacter(id);
            c.Id = ObjectId.GenerateNewId();
            Inventory inv = CreateDrawCompatibilityInventory(id, []);
            inv.Id = ObjectId.GenerateNewId();
            Stage st = CreateLoginAccountCompatibilityStage(id);
            st.Id = ObjectId.GenerateNewId();
            Player.collection.InsertOne(p);
            Character.collection.InsertOne(c);
            Inventory.collection.InsertOne(inv);
            Stage.collection.InsertOne(st);
            LoopbackSessionHarness h = new(c, p, inv, $"fuzz-{id}", startClientLoop: false);
            h.Session.stage = st;
            return h;
        }

        LoopbackSessionHarness harness = CreateFuzzHarness(uid);
        int pktId = 500;
        int responsesObserved = 0;
        try
        {
            foreach (KeyValuePair<string, RequestPacketHandlerDelegate> kv in PacketFactory.ReqHandlers.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                if (skip.Contains(kv.Key)) continue;

                void DrainHarness()
                {
                    while (harness.TryReadAvailablePacket("fuzz-drain", out Packet drained))
                    {
                        if (drained.Type == Packet.ContentType.Response)
                            responsesObserved++;
                    }
                }

                void RunCase(string kind, byte[] content)
                {
                    if (!harness.Session.IsAuthenticated)
                    {
                        DrainHarness();
                        harness.Dispose();
                        harness = CreateFuzzHarness(++uid);
                    }
                    try
                    {
                        kv.Value(harness.Session, new Packet.Request { Id = ++pktId, Name = kv.Key, Content = content });
                    }
                    catch (Exception ex)
                    {
                        failures.Add($"{kv.Key}[{kind}]: {ex.GetType().Name}");
                    }
                    finally
                    {
                        DrainHarness();
                    }
                }

                RunCase("nil", nilPayload);
                RunCase("empty", emptyPayload);
                RunCase("empty-map", emptyMapPayload);

                if (dtoTypes.TryGetValue(kv.Key, out Type? reqType))
                {
                    Dictionary<string, object?> nullMap = new();
                    foreach (PropertyInfo p in reqType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                    {
                        if (p.CanWrite && !p.PropertyType.IsValueType)
                            nullMap[p.Name] = null;
                    }
                    if (nullMap.Count > 0)
                        RunCase("null-fields", MessagePackSerializer.Serialize(nullMap));
                }
            }
        }
        finally
        {
            harness.Dispose();
            CleanFuzzRange(baseUid, Math.Max(uid, baseUid + 128));
        }

        if (responsesObserved == 0)
            throw new InvalidDataException("Adversarial handler fuzz observed zero responses on the loopback client socket.");
        if (failures.Count > 0)
            throw new InvalidDataException($"Adversarial handler fuzz found {failures.Count} unhandled exception(s): {string.Join("; ", failures.Take(10))}");
    }
}
