using System.Net;
using System.Reflection;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.fuben.bossactivity;
using AscNet.Table.V2.share.guild.boss;
using AscNet.Table.V2.share.item;
using MessagePack;
using Microsoft.AspNetCore.Builder;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Newtonsoft.Json.Linq;

namespace AscNet.Test;

internal partial class Program
{
    private static void ValidateSdkAndCoreRpcCompatibility()
    {
        ValidateNoticeVersionFallback().GetAwaiter().GetResult();
        ValidateAndroidStorePackageRemapping().GetAwaiter().GetResult();
        ValidateGuildBossTestDamageCompatibility();
        ValidateBuyActionPointCompatibility();
        ValidateBossActivityPassStoryCompatibility();
    }

    private static async Task ValidateNoticeVersionFallback()
    {
        string notice490Root = Path.GetDirectoryName(ResourcePath("Configs", "Notices", "4.9.0", "LoginNotice.json"))!;
        await using WebApplication app = CreateConfigControllerTestApp();
        await app.StartAsync();
        try
        {
            using HttpClient client = new() { BaseAddress = new Uri(BoundAddress(app)) };
            const string prefix491 = "/prod/client/notice/config/clEoudH0zUSDQsQa/com.kurogame.punishing.grayraven.en/4.9.1/";

            string scrollPic = await client.GetStringAsync($"{prefix491}ScrollPicNotice.json");
            AssertEqual(ExpectedNoticeBody("ScrollPicNotice", "en", File.ReadAllText(Path.Combine(notice490Root, "ScrollPicNotice.json"))), scrollPic,
                "4.9.1 ScrollPicNotice falls back to 4.9.0 with active self-choice lotto banner");

            string secondMenu = await client.GetStringAsync($"{prefix491}SecondMenuNotice.json");
            AssertEqual(File.ReadAllText(Path.Combine(notice490Root, "SecondMenuNotice.json")), secondMenu,
                "4.9.1 SecondMenuNotice falls back to 4.9.0");

            JArray games = JArray.Parse(await client.GetStringAsync($"{prefix491}GameNotice.json"));
            JArray expected490Games = JArray.Parse(File.ReadAllText(Path.Combine(notice490Root, "GameNotice.json")));
            AssertEqual(expected490Games.Count + 1, games.Count,
                "4.9.1 GameNotice falls back to 4.9.0 entries plus InfiniteLoop notice");

            // Regional 4.9.1 notice also falls back to 4.9.0/<package>/.
            string jp490ScrollPic = File.ReadAllText(Path.Combine(notice490Root, "com.kurogame.punishing.grayraven.jp", "ScrollPicNotice.json"));
            string jp491ScrollPic = await client.GetStringAsync(
                "/prod/client/notice/config/com.kurogame.punishing.grayraven.jp/4.9.1/ScrollPicNotice.json");
            AssertEqual(ExpectedNoticeBody("ScrollPicNotice", "jp", jp490ScrollPic), jp491ScrollPic, "4.9.1 JP ScrollPicNotice falls back to 4.9.0 JP set with active self-choice lotto banner");

            // Version strictly below all installed notice directories has no fallback.
            string oldScrollPic = await client.GetStringAsync(
                "/prod/client/notice/config/com.kurogame.punishing.grayraven.en/1.0.0/ScrollPicNotice.json");
            AssertEqual("null", oldScrollPic, "1.0.0 ScrollPicNotice has no <= directory and stays null");
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private static async Task ValidateAndroidStorePackageRemapping()
    {
        await using WebApplication app = CreateConfigControllerTestApp();
        await app.StartAsync();
        try
        {
            using HttpClient client = new() { BaseAddress = new Uri(BoundAddress(app)) };
            (string Package, string ExpectedGate, string ExpectedCdn, string ExpectedVersionFile)[] cases =
            [
                ("com.kurogame.gplay.punishing.grayraven.en", "/api/Login/Login-en-android", "http://prod-encdn-ak.pgr-game.com/prod", "1807562"),
                ("com.kurogame.gplay.punishing.grayraven.tw", "/api/Login/Login-tw-android", "http://prod-twcdn-ak.pgr-game.com/prod", "1806858"),
                ("com.kurogame.gplay.punishing.grayraven.kr", "/api/Login/Login-kr-android", "http://prod-krcdn-ak.pgr-game.com/prod", "1806452"),
                ("com.herogame.gplay.punishing.grayraven.jp", "/api/Login/Login-jp-android", "http://prod-jpcdn-ak.pgr-game.com/prod", "1806406"),
                ("com.kurogame.haru.hero", "/api/Login/Login-cn-android", "http://prod-zspns-txcdn.kurogame.com/prod", "1806819"),
            ];

            foreach ((string package, string expectedGate, string expectedCdn, string expectedVersionFile) in cases)
            {
                using HttpResponseMessage response = await client.GetAsync($"/prod/client/config/{package}/4.9.1/android/config.tab");
                AssertEqual(HttpStatusCode.OK, response.StatusCode, $"{package} android config.tab status");
                string body = await response.Content.ReadAsStringAsync();
                if (!body.Contains(expectedGate, StringComparison.Ordinal))
                    throw new InvalidDataException($"{package} android config.tab missing expected gate '{expectedGate}'.");
                if (!body.Contains(expectedCdn, StringComparison.Ordinal))
                    throw new InvalidDataException($"{package} android config.tab did not hit regional ConfigRows CDN '{expectedCdn}'.");
                if (!body.Contains(expectedVersionFile, StringComparison.Ordinal))
                    throw new InvalidDataException($"{package} android config.tab missing regional LeastVersionFile '{expectedVersionFile}'.");
            }
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private static void ValidateGuildBossTestDamageCompatibility()
    {
        PacketFactory.LoadPacketHandlers();
        long leaderUid = Random.Shared.NextInt64(1_500_000_000, 1_900_000_000);
        while (Player.collection.Find(row => row.PlayerData.Id == leaderUid).Any())
            leaderUid = Random.Shared.NextInt64(1_500_000_000, 1_900_000_000);
        uint guildId = (uint)Random.Shared.Next(900_000_000, 999_999_999);
        while (Guild.collection.Find(row => row.Id == guildId).Any())
            guildId = (uint)Random.Shared.Next(900_000_000, 999_999_999);

        LoopbackSessionHarness? leader = null;
        try
        {
            Player player = CreateDrawCompatibilityPlayer(leaderUid);
            player.PlayerData.Level = 100;
            player.MissionProgress = new();
            Character character = CreateDrawCompatibilityCharacter(leaderUid);
            character.Characters.Add(CreateLoginAccountCompatibilityCharacter(1021001, fashionId: 3021001));
            Inventory inventory = CreateDrawCompatibilityInventory(leaderUid,
                new[] { 1, 2, 3, 4, 38 }.Select(id => new Item { Id = id, Count = 100_000 }));
            Stage stage = new() { Uid = leaderUid, Stages = new() };
            Player.collection.InsertOne(player);
            Character.collection.InsertOne(character);
            Inventory.collection.InsertOne(inventory);
            Stage.collection.InsertOne(stage);

            var level = TableReaderV2.Parse<AscNet.Table.V2.share.guild.GuildLevelTable>().OrderBy(row => row.Level).First();
            var portrait = TableReaderV2.Parse<AscNet.Table.V2.share.guild.GuildHeadPortraitTable>()
                .First(row => !(row.ConditionId > 0) && !(row.Cost > 0));
            Guild seeded = new()
            {
                Id = guildId,
                Name = "GB" + Guid.NewGuid().ToString("N")[..6],
                LeaderId = leaderUid,
                Level = level.Level,
                IconId = portrait.Id,
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                MaxMembers = level.Capacity,
                MaxTourists = level.PositionNum[2],
                Option = 2,
                MinLevel = 1,
                Active = true,
                CreationReserved = false,
                MemberIds = [leaderUid]
            };
            seeded.Normalize();
            Guild.collection.InsertOne(seeded);
            GuildModule.InvalidateMembershipCache(leaderUid);

            leader = new LoopbackSessionHarness(
                Character.collection.Find(row => row.Uid == leaderUid).Single(),
                Player.collection.Find(row => row.PlayerData.Id == leaderUid).Single(),
                Inventory.collection.Find(row => row.Uid == leaderUid).Single(),
                "guild-boss-test-damage-" + Guid.NewGuid().ToString("N"),
                startClientLoop: false);
            leader.Session.stage = Stage.collection.Find(row => row.Uid == leaderUid).Single();
            Server.Instance.Sessions.TryAdd(leader.Session.id, leader.Session);
            typeof(Session).GetProperty("GuildIdentityReady", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(leader.Session, true);

            JObject activity = GuildRpc(leader, "GuildBossActivityRequest", new GuildEmptyRequest());
            AssertEqual(0, activity.Value<int>("Code"), "GuildBossActivityRequest succeeded");
            long activityId = activity.Value<long>("ActivityId");
            long hpMax = activity.Value<long>("HpMax");
            List<GuildBossStageInfo> stages = activity["BossList"]!.ToObject<List<GuildBossStageInfo>>()!;
            int bossStageId = stages.Single(s => s.Type == 3).StageId;

            // Failure boundaries: bad activity, non-positive score, unknown stage.
            JObject wrongActivity = GuildRpc(leader, "GuildBossTestDamageRequest",
                new GuildBossTestDamageRequest { ActivityId = activityId + 1, StageId = bossStageId, Score = 10_000, CardIds = [1, 2, 3] });
            AssertEqual(20063307, wrongActivity.Value<int>("Code"), "GuildBossTestDamageRequest rejects wrong activity");

            JObject zeroScore = GuildRpc(leader, "GuildBossTestDamageRequest",
                new GuildBossTestDamageRequest { ActivityId = activityId, StageId = bossStageId, Score = 0, CardIds = [1, 2, 3] });
            AssertEqual(20063311, zeroScore.Value<int>("Code"), "GuildBossTestDamageRequest rejects zero score");

            JObject badStage = GuildRpc(leader, "GuildBossTestDamageRequest",
                new GuildBossTestDamageRequest { ActivityId = activityId, StageId = -999, Score = 10_000, CardIds = [1, 2, 3] });
            AssertEqual(20063273, badStage.Value<int>("Code"), "GuildBossTestDamageRequest rejects unknown stage");

            // First damage submission.
            JObject first = GuildRpc(leader, "GuildBossTestDamageRequest",
                new GuildBossTestDamageRequest { ActivityId = activityId, StageId = bossStageId, Score = 50_000, CardIds = [1, 2, 3] });
            AssertEqual(0, first.Value<int>("Code"), "GuildBossTestDamageRequest first damage succeeds");
            AssertEqual(50_000L, first.Value<long>("SubHp"), "GuildBossTestDamageRequest first SubHp matches score");

            // Repeat with same score is rejected.
            JObject repeatSame = GuildRpc(leader, "GuildBossTestDamageRequest",
                new GuildBossTestDamageRequest { ActivityId = activityId, StageId = bossStageId, Score = 50_000, CardIds = [1, 2, 3] });
            AssertEqual(20063311, repeatSame.Value<int>("Code"), "GuildBossTestDamageRequest rejects non-improving repeat score");

            // Second submission with higher score applies only the improvement delta.
            JObject second = GuildRpc(leader, "GuildBossTestDamageRequest",
                new GuildBossTestDamageRequest { ActivityId = activityId, StageId = bossStageId, Score = 120_000, CardIds = [4, 5, 6] });
            AssertEqual(0, second.Value<int>("Code"), "GuildBossTestDamageRequest second damage succeeds");
            AssertEqual(70_000L, second.Value<long>("SubHp"), "GuildBossTestDamageRequest second SubHp equals delta");

            // Persisted state reload from MongoDB.
            Guild reloaded = Guild.FindById(seeded.Id) ?? throw new InvalidDataException("Guild disappeared after test damage");
            AssertEqual(hpMax - 120_000L, reloaded.Boss.HpLeft, "GuildBossTestDamageRequest persists reduced HpLeft");
            GuildBossParticipantState persistedParticipant = reloaded.Boss.Participants.Single(p => p.PlayerId == leaderUid);
            GuildBossPlayerStageState persistedStage = persistedParticipant.Stages.Single(s => s.StageId == bossStageId);
            AssertEqual(120_000L, persistedStage.Score, "GuildBossTestDamageRequest persists stage score");
            AssertEqual(2, persistedStage.UploadCount, "GuildBossTestDamageRequest persists upload count");
        }
        finally
        {
            if (leader is not null)
            {
                Server.Instance.Sessions.TryRemove(leader.Session.id, out _);
                leader.Dispose();
            }
            Guild.collection.DeleteOne(row => row.Id == guildId);
            GuildModule.InvalidateMembershipCache(leaderUid);
            Player.collection.DeleteOne(row => row.PlayerData.Id == leaderUid);
            Inventory.collection.DeleteOne(row => row.Uid == leaderUid);
            Character.collection.DeleteOne(row => row.Uid == leaderUid);
            Stage.collection.DeleteOne(row => row.Uid == leaderUid);
        }
    }

    private static void ValidateBuyActionPointCompatibility()
    {
        FieldInfo clock = RequiredAscNetGameServerType("AscNet.GameServer.Game.DrawManager")
            .GetField("UtcNow", BindingFlags.NonPublic | BindingFlags.Static)!;
        var priorClock = (Func<DateTimeOffset>)clock.GetValue(null)!;
        clock.SetValue(null, (Func<DateTimeOffset>)(() => new DateTimeOffset(2026, 10, 6, 12, 0, 0, TimeSpan.Zero)));
        try
        {
            using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForDailySignInCompatibility(
                out _, out _, out var inventorySaves);
            BuyAssetTable actionPointAsset = TableReaderV2.Parse<BuyAssetTable>().Single(row => row.Id == Inventory.ActionPoint);
            Dictionary<int, BuyAssetConfigTable> configs = TableReaderV2.Parse<BuyAssetConfigTable>().ToDictionary(row => row.Id);
            BuyAssetConfigTable firstTier = configs[actionPointAsset.Config[0]];
            BuyAssetConfigTable secondTier = configs[actionPointAsset.Config[1]];
            int firstCost = firstTier.ConsumeCount[0];
            int secondCost = secondTier.ConsumeCount[0];

            long uid = 48_910;
            int packetId = 49_200;
            using LoopbackSessionHarness harness = new(
                CreateDrawCompatibilityCharacter(uid),
                CreateDrawCompatibilityPlayer(uid),
                CreateDrawCompatibilityInventory(uid,
                [
                    new Item { Id = 2, Count = firstCost - 1 },
                    new Item { Id = Inventory.ActionPoint, Count = 10 }
                ]),
                "buy-action-point");
            while (harness.TryReadAvailablePacket("buy-action-point login", out _)) { }

            // Insufficient currency rejected without mutating wallet.
            InvokeRegisteredRequestHandler(nameof(BuyActionPointRequest), harness.Session, ++packetId, new BuyActionPointRequest());
            BuyActionPointResponse insufficient = ReadResponsePayload<BuyActionPointResponse>(
                harness, packetId, nameof(BuyActionPointResponse), "insufficient BuyActionPoint");
            AssertEqual((20012004, 0), (insufficient.Code, insufficient.Count), "BuyActionPoint rejects insufficient currency");
            AssertEqual(10, harness.Session.inventory.Items.Single(i => i.Id == Inventory.ActionPoint).Count,
                "BuyActionPoint rejection leaves ActionPoint unchanged");

            // Grant enough FreeGem for 2 purchases, send nil payload like XFubenAgency:BuyActionPoint.
            harness.Session.inventory.Do(2, firstCost + secondCost + 1);
            InvokeRegisteredRequestHandler(nameof(BuyActionPointRequest), harness.Session, ++packetId, null!);
            Packet firstPacket = harness.ReadPacket("BuyActionPoint first packet");
            AssertEqual(Packet.ContentType.Push, firstPacket.Type, "BuyActionPoint pushes NotifyItemDataList before response");
            AssertEqual(nameof(NotifyItemDataList), MessagePackSerializer.Deserialize<Packet.Push>(firstPacket.Content).Name,
                "BuyActionPoint first push is NotifyItemDataList");
            BuyActionPointResponse firstBuy = ReadResponsePayload<BuyActionPointResponse>(
                harness, packetId, nameof(BuyActionPointResponse), "first BuyActionPoint", maxPacketsToRead: 10);
            AssertEqual((0, firstTier.GainCount), (firstBuy.Code, firstBuy.Count), "first BuyActionPoint grants tier-1 serum");
            AssertEqual(10 + firstTier.GainCount, harness.Session.inventory.Items.Single(i => i.Id == Inventory.ActionPoint).Count,
                "first BuyActionPoint updates ActionPoint count");
            AssertEqual(secondCost + firstCost, harness.Session.inventory.Items.Single(i => i.Id == 2).Count,
                "first BuyActionPoint debits tier-1 cost");

            // Second buy uses tier-2 cost & gain (distinct derived output).
            InvokeRegisteredRequestHandler(nameof(BuyActionPointRequest), harness.Session, ++packetId, new BuyActionPointRequest());
            BuyActionPointResponse secondBuy = ReadResponsePayload<BuyActionPointResponse>(
                harness, packetId, nameof(BuyActionPointResponse), "second BuyActionPoint", maxPacketsToRead: 10);
            AssertEqual((0, secondTier.GainCount), (secondBuy.Code, secondBuy.Count), "second BuyActionPoint grants tier-2 serum");
            Item apItem = harness.Session.inventory.Items.Single(i => i.Id == Inventory.ActionPoint);
            AssertEqual(10 + firstTier.GainCount + secondTier.GainCount, apItem.Count, "second BuyActionPoint accumulates serum");
            AssertEqual(2, apItem.BuyTimes, "BuyActionPoint increments daily BuyTimes");
            AssertEqual(2, apItem.TotalBuyTimes, "BuyActionPoint increments TotalBuyTimes");
            AssertEqual(true, inventorySaves.ReplaceOneCalls >= 2, "BuyActionPoint persists inventory");

            // BSON roundtrip check.
            Inventory reloaded = BsonSerializer.Deserialize<Inventory>(harness.Session.inventory.ToBson());
            AssertEqual(2, reloaded.Items.Single(i => i.Id == Inventory.ActionPoint).BuyTimes, "BuyActionPoint BuyTimes survives BSON roundtrip");

            // Daily limit boundary.
            apItem.BuyTimes = actionPointAsset.DailyLimit;
            harness.Session.inventory.Do(2, 1000);
            InvokeRegisteredRequestHandler(nameof(BuyActionPointRequest), harness.Session, ++packetId, new BuyActionPointRequest());
            BuyActionPointResponse atLimit = ReadResponsePayload<BuyActionPointResponse>(
                harness, packetId, nameof(BuyActionPointResponse), "daily-limit BuyActionPoint");
            AssertEqual(20012008, atLimit.Code, "BuyActionPoint enforces BuyAsset DailyLimit");
        }
        finally
        {
            clock.SetValue(null, priorClock);
        }
    }

    private static void ValidateBossActivityPassStoryCompatibility()
    {
        long uid = 48_950 + Random.Shared.Next(1, 10_000);
        int packetId = 49_500;
        IMongoCollection<BsonDocument> storyCollection = Common.Common.db.GetCollection<BsonDocument>("boss_activity_stories");
        try
        {
            Player player = CreateDrawCompatibilityPlayer(uid);
            player.PlayerData.Level = 80;
            Character character = CreateDrawCompatibilityCharacter(uid);
            Inventory inventory = CreateDrawCompatibilityInventory(uid, []);
            Stage stage = CreateLoginAccountCompatibilityStage(uid);
            using LoopbackSessionHarness harness = new(character, player, inventory, "boss-activity-pass-story");
            harness.Session.stage = stage;
            while (harness.TryReadAvailablePacket("boss-activity-pass-story login", out _)) { }

            List<BossActivityStoryTable> stories = TableReaderV2.Parse<BossActivityStoryTable>().OrderBy(row => row.Id).ToList();
            BossActivityStoryTable introStory = stories.First(row => row.Type == 1);
            BossActivityStoryTable gatedStory = stories.First(row => row.Type != 1 && row.PreStageId is > 0);

            // Unknown story id rejected.
            InvokeRegisteredRequestHandler(nameof(BossActivityPassStoryRequest), harness.Session, ++packetId,
                new BossActivityPassStoryRequest { StoryId = -1 });
            BossActivityPassStoryResponse badStory = ReadResponsePayload<BossActivityPassStoryResponse>(
                harness, packetId, nameof(BossActivityPassStoryResponse), "unknown BossActivity story");
            AssertEqual(1, badStory.Code, "BossActivityPassStoryRequest rejects unknown StoryId");

            // Gated story rejected before PreStageId is cleared.
            InvokeRegisteredRequestHandler(nameof(BossActivityPassStoryRequest), harness.Session, ++packetId,
                new BossActivityPassStoryRequest { StoryId = gatedStory.Id });
            BossActivityPassStoryResponse lockedStory = ReadResponsePayload<BossActivityPassStoryResponse>(
                harness, packetId, nameof(BossActivityPassStoryResponse), "locked BossActivity story");
            AssertEqual(1, lockedStory.Code, "BossActivityPassStoryRequest rejects story whose PreStageId is not passed");

            // Intro story succeeds and persists.
            InvokeRegisteredRequestHandler(nameof(BossActivityPassStoryRequest), harness.Session, ++packetId,
                new BossActivityPassStoryRequest { StoryId = introStory.Id });
            BossActivityPassStoryResponse introRes = ReadResponsePayload<BossActivityPassStoryResponse>(
                harness, packetId, nameof(BossActivityPassStoryResponse), "intro BossActivity story");
            AssertEqual(0, introRes.Code, "BossActivityPassStoryRequest accepts Type 1 intro story");
            AssertEqual(true, introRes.PassStoryIds.SequenceEqual([introStory.Id]), "intro story recorded in PassStoryIds");

            // Repeat is idempotent (no duplicate entry).
            InvokeRegisteredRequestHandler(nameof(BossActivityPassStoryRequest), harness.Session, ++packetId,
                new BossActivityPassStoryRequest { StoryId = introStory.Id });
            BossActivityPassStoryResponse repeatRes = ReadResponsePayload<BossActivityPassStoryResponse>(
                harness, packetId, nameof(BossActivityPassStoryResponse), "repeat BossActivity story");
            AssertEqual(0, repeatRes.Code, "repeat BossActivityPassStoryRequest succeeds idempotently");
            AssertEqual(true, repeatRes.PassStoryIds.SequenceEqual([introStory.Id]), "repeat does not duplicate StoryId");

            // Clear PreStageId and pass gated story.
            stage.AddStage(new StageDatum { StageId = gatedStory.PreStageId!.Value, Passed = true, StarsMark = 7 });
            InvokeRegisteredRequestHandler(nameof(BossActivityPassStoryRequest), harness.Session, ++packetId,
                new BossActivityPassStoryRequest { StoryId = gatedStory.Id });
            BossActivityPassStoryResponse gatedRes = ReadResponsePayload<BossActivityPassStoryResponse>(
                harness, packetId, nameof(BossActivityPassStoryResponse), "unlocked BossActivity story");
            AssertEqual(0, gatedRes.Code, "BossActivityPassStoryRequest accepts story after PreStageId is cleared");
            AssertEqual(true, gatedRes.PassStoryIds.SequenceEqual([introStory.Id, gatedStory.Id]),
                "PassStoryIds contains both intro and gated stories");

            // Reload via BuildActivityLoginData confirms MongoDB persistence.
            NotifyBossActivityData? loginData = BossModule.BuildActivityLoginData(harness.Session);
            if (loginData is null)
                throw new InvalidDataException("Expected active NotifyBossActivityData for level 80 player.");
            AssertEqual(true, loginData.PassStoryIds.SequenceEqual([introStory.Id, gatedStory.Id]),
                "NotifyBossActivityData reloads persisted PassStoryIds");
        }
        finally
        {
            storyCollection.DeleteMany(Builders<BsonDocument>.Filter.Eq("uid", uid));
        }
    }
}
