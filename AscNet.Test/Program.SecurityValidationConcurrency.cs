using System.Reflection;
using AscNet.Common;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer;
using AscNet.GameServer.Handlers;
using AscNet.GameServer.Handlers.BigWorld;
using AscNet.Table.V2.share.character;
using AscNet.Table.V2.share.character.grade;
using AscNet.Table.V2.share.character.quality;
using AscNet.Table.V2.share.equip;
using AscNet.Table.V2.share.item;
using MessagePack;
using MongoDB.Bson;
using MongoDB.Driver;
using ClientShop = AscNet.Common.MsgPack.GetShopInfoResponse.GetShopInfoResponseClientShop;
using ClientShopGoods = AscNet.Common.MsgPack.GetShopInfoResponse.GetShopInfoResponseClientShop.GetShopInfoResponseClientShopGoods;
using ShopConditionTable = AscNet.Table.V2.share.condition.ConditionTable;

namespace AscNet.Test
{
    internal partial class Program
    {
        private static void ValidateSecurityValidationConcurrency()
        {
            ValidatePreLoginAndItemUseMultipleHardening();
            ValidateEquipValidationHardening();
            ValidateCharacterProgressionHardening();
            ValidateShopBuyValidationHardening();
            ValidateBigWorldXRpcTryReadHardening();
            ValidateSessionTryExecuteLockedHardening();
            ValidateAccountCreateConcurrencyAndUniqueIndexes();
            Console.WriteLine("Security validation and concurrency checks passed.");
        }

        private static void ValidatePreLoginAndItemUseMultipleHardening()
        {
            using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForDailySignInCompatibility(out _, out _, out _);
            PacketFactory.LoadPacketHandlers();

            const long playerId = 88_701;
            int packetId = 88_700;

            // 1a. Pre-login rejection of non-allowlisted request via real Session dispatch loop.
            {
                Character character = CreateDrawCompatibilityCharacter(playerId);
                Player player = CreateDrawCompatibilityPlayer(playerId);
                Inventory inventory = CreateDrawCompatibilityInventory(playerId, [new Item { Id = Inventory.Coin, Count = 500 }]);
                using LoopbackSessionHarness harness = new(character, player, inventory, "pre-login-reject-test", startClientLoop: false, authenticate: false);
                harness.Session.Start();

                byte[] itemUseFrame = LoopbackSessionHarness.SerializeClientRequestFrame(
                    "ItemUseMultipleRequest",
                    ++packetId,
                    new ItemUseMultipleRequest
                    {
                        UseList = [new ItemUseMultipleEntry { Id = Inventory.Coin, Count = 1 }]
                    });
                harness.WriteClientBytes(itemUseFrame);

                ItemUseMultipleResponse preLoginItemResponse = ReadResponsePayload<ItemUseMultipleResponse>(
                    harness, packetId, nameof(ItemUseMultipleResponse), "pre-login ItemUseMultipleRequest");
                AssertEqual(1, preLoginItemResponse.Code, "pre-login ItemUseMultipleRequest rejected with Code 1");

                byte[] equipLevelUpFrame = LoopbackSessionHarness.SerializeClientRequestFrame(
                    "EquipLevelUpRequest",
                    ++packetId,
                    new EquipLevelUpRequest { EquipId = 1, UseItems = new() { [Inventory.Coin] = 1 } });
                harness.WriteClientBytes(equipLevelUpFrame);

                EquipLevelUpResponse preLoginEquipResponse = ReadResponsePayload<EquipLevelUpResponse>(
                    harness, packetId, nameof(EquipLevelUpResponse), "pre-login EquipLevelUpRequest");
                AssertEqual(1, preLoginEquipResponse.Code, "pre-login EquipLevelUpRequest rejected with Code 1");
            }

            // 1b. Post-login huge Count rejected without OOM or inventory mutation.
            {
                ItemTable usableGift = TableReaderV2.Parse<ItemTable>()
                    .First(row => row.ItemType == (int)ItemType.Gift && row.SubTypeParams.Count > 0);
                Character character = CreateDrawCompatibilityCharacter(playerId);
                Player player = CreateDrawCompatibilityPlayer(playerId);
                Inventory inventory = CreateDrawCompatibilityInventory(playerId, [new Item { Id = usableGift.Id, Count = 5 }]);
                using LoopbackSessionHarness harness = new(character, player, inventory, "item-use-huge-count-test", startClientLoop: false);

                InvokeRegisteredRequestHandler(
                    "ItemUseMultipleRequest",
                    harness.Session,
                    ++packetId,
                    new ItemUseMultipleRequest
                    {
                        UseList =
                        [
                            new ItemUseMultipleEntry
                            {
                                Id = usableGift.Id,
                                Count = 2_000_000_000,
                                SelectRewardIds = [1]
                            }
                        ]
                    });

                ItemUseMultipleResponse hugeResponse = ReadResponsePayload<ItemUseMultipleResponse>(
                    harness, packetId, nameof(ItemUseMultipleResponse), "huge ItemUseMultipleRequest", maxPacketsToRead: 16);
                AssertEqual(1, hugeResponse.Code, "huge Count ItemUseMultipleRequest rejected");
                AssertEqual(5L, inventory.Items.Single(item => item.Id == usableGift.Id).Count,
                    "huge Count ItemUseMultipleRequest preserves inventory balance");
            }
        }

        private static void ValidateEquipValidationHardening()
        {
            using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForDailySignInCompatibility(out _, out _, out _);

            const long playerId = 88_702;
            int packetId = 88_720;

            List<EquipTable> equipTables = TableReaderV2.Parse<EquipTable>();
            List<EquipBreakThroughTable> breakthroughTables = TableReaderV2.Parse<EquipBreakThroughTable>();
            List<CharacterTable> characterTables = TableReaderV2.Parse<CharacterTable>();

            ItemTable expItem = TableReaderV2.Parse<ItemTable>()
                .First(row => row.ItemType == (int)ItemType.EquipExp
                    && row.GetEquipUpgradeInfo() is { Exp: > 0, Cost: > 0 });
            EquipTable weaponTable = equipTables.First(row =>
                row.Site == 0
                && breakthroughTables.Any(bt => bt.EquipId == row.Id && bt.Times == 0 && bt.ItemId.Count > 0));
            EquipBreakThroughTable bt0 = breakthroughTables.First(bt => bt.EquipId == weaponTable.Id && bt.Times == 0);

            Character character = CreateDrawCompatibilityCharacter(playerId);
            EquipData targetWeapon = character.AddEquip(checked((uint)weaponTable.Id))
                ?? throw new InvalidDataException($"Failed to add weapon {weaponTable.Id}.");
            targetWeapon.Level = 1;
            targetWeapon.Exp = 0;
            targetWeapon.Breakthrough = 0;

            Player player = CreateDrawCompatibilityPlayer(playerId);
            Inventory inventory = CreateDrawCompatibilityInventory(playerId,
            [
                new Item { Id = expItem.Id, Count = 10 },
                new Item { Id = Inventory.Coin, Count = 10_000 }
            ]);
            using LoopbackSessionHarness harness = new(character, player, inventory, "equip-validation-test", startClientLoop: false);

            // 2a. EquipLevelUpRequest negative UseItems count rejected with no item/coin gain.
            InvokeRegisteredRequestHandler("EquipLevelUpRequest", harness.Session, ++packetId, new EquipLevelUpRequest
            {
                EquipId = checked((int)targetWeapon.Id),
                UseItems = new() { [expItem.Id] = -5 }
            });
            EquipLevelUpResponse negativeResp = ReadResponsePayload<EquipLevelUpResponse>(
                harness, packetId, nameof(EquipLevelUpResponse), "negative EquipLevelUpRequest", maxPacketsToRead: 16);
            AssertEqual(20012004, negativeResp.Code, "negative UseItems rejected");
            AssertEqual(10L, inventory.Items.Single(item => item.Id == expItem.Id).Count, "negative UseItems preserves exp item count");
            AssertEqual(10_000L, inventory.Items.Single(item => item.Id == Inventory.Coin).Count, "negative UseItems preserves coins");
            AssertEqual(1, targetWeapon.Level, "negative UseItems preserves equip level");
            AssertEqual(0, targetWeapon.Exp, "negative UseItems preserves equip exp");

            // 2b. EquipLevelUpRequest insufficient item balance rejected with no XP gain.
            InvokeRegisteredRequestHandler("EquipLevelUpRequest", harness.Session, ++packetId, new EquipLevelUpRequest
            {
                EquipId = checked((int)targetWeapon.Id),
                UseItems = new() { [expItem.Id] = 25 }
            });
            EquipLevelUpResponse insufficientItemResp = ReadResponsePayload<EquipLevelUpResponse>(
                harness, packetId, nameof(EquipLevelUpResponse), "insufficient item EquipLevelUpRequest", maxPacketsToRead: 16);
            AssertEqual(20012004, insufficientItemResp.Code, "insufficient item balance rejected");
            AssertEqual(10L, inventory.Items.Single(item => item.Id == expItem.Id).Count, "insufficient item preserves count");
            AssertEqual(1, targetWeapon.Level, "insufficient item preserves level");
            AssertEqual(0, targetWeapon.Exp, "insufficient item preserves exp");

            // 2c. EquipLevelUpRequest insufficient coins rejected with no XP gain.
            inventory.Items.Single(item => item.Id == Inventory.Coin).Count = 0;
            InvokeRegisteredRequestHandler("EquipLevelUpRequest", harness.Session, ++packetId, new EquipLevelUpRequest
            {
                EquipId = checked((int)targetWeapon.Id),
                UseItems = new() { [expItem.Id] = 1 }
            });
            EquipLevelUpResponse insufficientCoinResp = ReadResponsePayload<EquipLevelUpResponse>(
                harness, packetId, nameof(EquipLevelUpResponse), "insufficient coin EquipLevelUpRequest", maxPacketsToRead: 16);
            AssertEqual(20012004, insufficientCoinResp.Code, "insufficient coin balance rejected");
            AssertEqual(10L, inventory.Items.Single(item => item.Id == expItem.Id).Count, "insufficient coin preserves exp items");
            AssertEqual(0L, inventory.Items.Single(item => item.Id == Inventory.Coin).Count, "insufficient coin preserves coin count");
            AssertEqual(1, targetWeapon.Level, "insufficient coin preserves level");
            AssertEqual(0, targetWeapon.Exp, "insufficient coin preserves exp");

            // 3a. EquipBreakthroughRequest insufficient balance rejected.
            targetWeapon.Level = bt0.LevelLimit;
            InvokeRegisteredRequestHandler("EquipBreakthroughRequest", harness.Session, ++packetId, new EquipBreakthroughRequest
            {
                EquipId = checked((int)targetWeapon.Id)
            });
            EquipBreakthroughResponse btResp = ReadResponsePayload<EquipBreakthroughResponse>(
                harness, packetId, nameof(EquipBreakthroughResponse), "insufficient EquipBreakthroughRequest", maxPacketsToRead: 16);
            AssertEqual(20012004, btResp.Code, "insufficient breakthrough balance rejected");
            AssertEqual(0, targetWeapon.Breakthrough, "rejected breakthrough preserves breakthrough tier");
            AssertEqual(bt0.LevelLimit, targetWeapon.Level, "rejected breakthrough preserves equip level");

            // 3b. EquipPutOnRequest cross-character weapon swap rejected (20021027) when displaced weapon is incompatible with previous owner.
            CharacterTable charA = characterTables.First(c =>
                equipTables.Any(e => e.Site == 0 && e.Type == c.EquipType));
            CharacterTable charB = characterTables.First(c => c.Id != charA.Id && c.EquipType != charA.EquipType);
            EquipTable charAWeaponTable = equipTables.First(e => e.Site == 0 && e.Type == charA.EquipType);

            character.AddCharacter(checked((uint)charA.Id));
            character.AddCharacter(checked((uint)charB.Id));
            foreach (EquipData existing in character.Equips.Where(e =>
                (e.CharacterId == charA.Id || e.CharacterId == charB.Id)
                && equipTables.FirstOrDefault(t => t.Id == e.TemplateId)?.Site == 0))
            {
                existing.CharacterId = 0;
            }

            EquipData displacedWeapon = character.AddEquip(checked((uint)charAWeaponTable.Id))!;
            displacedWeapon.CharacterId = charA.Id;
            EquipData incomingWeapon = character.AddEquip(checked((uint)charAWeaponTable.Id))!;
            incomingWeapon.CharacterId = charB.Id;

            // Putting incomingWeapon (currently on charB) onto charA would displace displacedWeapon (Type == charA.EquipType != charB.EquipType) onto charB.
            InvokeRegisteredRequestHandler("EquipPutOnRequest", harness.Session, ++packetId, new EquipPutOnRequest
            {
                CharacterId = charA.Id,
                EquipId = checked((int)incomingWeapon.Id)
            });
            EquipPutOnResponse putOnResp = ReadResponsePayload<EquipPutOnResponse>(
                harness, packetId, nameof(EquipPutOnResponse), "incompatible cross-character EquipPutOnRequest", maxPacketsToRead: 16);
            AssertEqual(20021027, putOnResp.Code, "incompatible cross-character weapon swap rejected with 20021027");
            AssertEqual(charA.Id, displacedWeapon.CharacterId, "rejected swap preserves displaced weapon owner");
            AssertEqual(charB.Id, incomingWeapon.CharacterId, "rejected swap preserves incoming weapon owner");
        }

        private static void ValidateCharacterProgressionHardening()
        {
            using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForDailySignInCompatibility(out _, out _, out _);

            const long playerId = 88_703;
            int packetId = 88_740;

            CharacterTable charRow = TableReaderV2.Parse<CharacterTable>().First(c => c.Type == 1 && c.ItemId > 0);
            ItemTable charExpItem = TableReaderV2.Parse<ItemTable>().First(item => item.GetCharacterExp(charRow.Type) > 0);

            Character character = CreateDrawCompatibilityCharacter(playerId);
            CharacterData member = character.AddCharacter(checked((uint)charRow.Id)).Character;
            member.Level = 1;
            member.Exp = 0;
            member.Quality = 1;
            member.Star = 0;

            Player player = CreateDrawCompatibilityPlayer(playerId);
            player.PlayerData.Level = 80;
            Inventory inventory = CreateDrawCompatibilityInventory(playerId,
            [
                new Item { Id = charExpItem.Id, Count = 2 },
                new Item { Id = Inventory.Coin, Count = 0 },
                new Item { Id = charRow.ItemId, Count = 0 }
            ]);
            using LoopbackSessionHarness harness = new(character, player, inventory, "character-progression-hardening-test", startClientLoop: false);

            // 4a. CharacterLevelUpRequest: null UseItems, negative count, insufficient items.
            InvokeRegisteredRequestHandler("CharacterLevelUpRequest", harness.Session, ++packetId, new CharacterLevelUpRequest
            {
                TemplateId = checked((uint)charRow.Id),
                UseItems = null!
            });
            CharacterLevelUpResponse nullResp = ReadResponsePayload<CharacterLevelUpResponse>(
                harness, packetId, nameof(CharacterLevelUpResponse), "null CharacterLevelUpRequest", maxPacketsToRead: 16);
            AssertEqual(20012004, nullResp.Code, "null UseItems rejected");
            AssertEqual(1, member.Level, "null UseItems preserves level");

            InvokeRegisteredRequestHandler("CharacterLevelUpRequest", harness.Session, ++packetId, new CharacterLevelUpRequest
            {
                TemplateId = checked((uint)charRow.Id),
                UseItems = new() { [charExpItem.Id] = -3 }
            });
            CharacterLevelUpResponse negResp = ReadResponsePayload<CharacterLevelUpResponse>(
                harness, packetId, nameof(CharacterLevelUpResponse), "negative CharacterLevelUpRequest", maxPacketsToRead: 16);
            AssertEqual(20012004, negResp.Code, "negative UseItems rejected");
            AssertEqual(2L, inventory.Items.Single(item => item.Id == charExpItem.Id).Count, "negative UseItems preserves exp item count");
            AssertEqual(1, member.Level, "negative UseItems preserves level");
            AssertEqual(0u, member.Exp, "negative UseItems preserves exp");

            InvokeRegisteredRequestHandler("CharacterLevelUpRequest", harness.Session, ++packetId, new CharacterLevelUpRequest
            {
                TemplateId = checked((uint)charRow.Id),
                UseItems = new() { [charExpItem.Id] = 10 }
            });
            CharacterLevelUpResponse insResp = ReadResponsePayload<CharacterLevelUpResponse>(
                harness, packetId, nameof(CharacterLevelUpResponse), "insufficient CharacterLevelUpRequest", maxPacketsToRead: 16);
            AssertEqual(20012004, insResp.Code, "insufficient UseItems rejected");
            AssertEqual(2L, inventory.Items.Single(item => item.Id == charExpItem.Id).Count, "insufficient UseItems preserves exp item count");
            AssertEqual(1, member.Level, "insufficient UseItems preserves level");

            // 4b. CharacterPromoteGradeRequest: insufficient coins.
            int gradeBefore = member.Grade;
            CharacterGradeTable gradeRow = TableReaderV2.Parse<CharacterGradeTable>()
                .Single(g => g.CharacterId == charRow.Id && g.Grade == member.Grade);
            AssertEqual(true, gradeRow.UseItemCount.GetValueOrDefault() > 0, "grade row requires positive cost");
            InvokeRegisteredRequestHandler("CharacterPromoteGradeRequest", harness.Session, ++packetId, new CharacterPromoteGradeRequest
            {
                TemplateId = charRow.Id
            });
            CharacterPromoteGradeResponse gradeResp = ReadResponsePayload<CharacterPromoteGradeResponse>(
                harness, packetId, nameof(CharacterPromoteGradeResponse), "insufficient CharacterPromoteGradeRequest", maxPacketsToRead: 16);
            AssertEqual(20012004, gradeResp.Code, "insufficient grade promotion rejected");
            AssertEqual(gradeBefore, member.Grade, "rejected grade promotion preserves grade");
            AssertEqual(0L, inventory.Items.Single(item => item.Id == Inventory.Coin).Count, "rejected grade promotion preserves coin");

            // 4c. CharacterActivateStarRequest: insufficient shards.
            InvokeRegisteredRequestHandler("CharacterActivateStarRequest", harness.Session, ++packetId, new CharacterActivateStarRequest
            {
                TemplateId = charRow.Id
            });
            CharacterActivateStarResponse starResp = ReadResponsePayload<CharacterActivateStarResponse>(
                harness, packetId, nameof(CharacterActivateStarResponse), "insufficient CharacterActivateStarRequest", maxPacketsToRead: 16);
            AssertEqual(20012004, starResp.Code, "insufficient shards for activate star rejected");
            AssertEqual(0, member.Star, "rejected activate star preserves star");

            // 4d. CharacterPromoteQualityRequest: 0-star rejected (20009018), then max-star with 0 coins rejected (20012004).
            inventory.Items.Single(item => item.Id == Inventory.Coin).Count = 1_000_000;
            InvokeRegisteredRequestHandler("CharacterPromoteQualityRequest", harness.Session, ++packetId, new CharacterPromoteQualityRequest
            {
                TemplateId = charRow.Id
            });
            CharacterPromoteQualityResponse zeroStarResp = ReadResponsePayload<CharacterPromoteQualityResponse>(
                harness, packetId, nameof(CharacterPromoteQualityResponse), "0-star CharacterPromoteQualityRequest", maxPacketsToRead: 16);
            AssertEqual(20009018, zeroStarResp.Code, "0-star quality promotion rejected with 20009018");
            AssertEqual(1, member.Quality, "0-star quality promotion preserves quality");
            AssertEqual(1_000_000L, inventory.Items.Single(item => item.Id == Inventory.Coin).Count, "0-star quality promotion preserves coins");

            CharacterQualityFragmentTable qualityRow = TableReaderV2.Parse<CharacterQualityFragmentTable>()
                .Single(q => q.Type == charRow.Type && q.Quality == member.Quality);
            member.Star = qualityRow.StarUseCount.Count;
            inventory.Items.Single(item => item.Id == Inventory.Coin).Count = 0;
            InvokeRegisteredRequestHandler("CharacterPromoteQualityRequest", harness.Session, ++packetId, new CharacterPromoteQualityRequest
            {
                TemplateId = charRow.Id
            });
            CharacterPromoteQualityResponse noCoinQualityResp = ReadResponsePayload<CharacterPromoteQualityResponse>(
                harness, packetId, nameof(CharacterPromoteQualityResponse), "insufficient coin CharacterPromoteQualityRequest", maxPacketsToRead: 16);
            AssertEqual(20012004, noCoinQualityResp.Code, "insufficient coin quality promotion rejected with 20012004");
            AssertEqual(1, member.Quality, "insufficient coin quality promotion preserves quality");
            AssertEqual(qualityRow.StarUseCount.Count, member.Star, "insufficient coin quality promotion preserves star");
        }

        private static void ValidateShopBuyValidationHardening()
        {
            using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForShopCompatibility();

            const long playerId = 88_704;
            int packetId = 88_760;

            FieldInfo snapshotField = typeof(ShopModule).GetField("RetailShopSnapshot", BindingFlags.Static | BindingFlags.NonPublic)
                ?? throw new InvalidDataException("ShopModule.RetailShopSnapshot field not found.");
            Lazy<Dictionary<uint, ClientShop>> lazySnapshot = (Lazy<Dictionary<uint, ClientShop>>)snapshotField.GetValue(null)!;
            Dictionary<uint, ClientShop> shops = lazySnapshot.Value;

            // Find an unconditional unlimited good with a valid single-item consume cost.
            (uint shopId, ClientShopGoods goods) = shops
                .Where(pair => pair.Value.ConditionIds.Count == 0 && pair.Value.BuyTimesLimit == 0)
                .SelectMany(pair => pair.Value.GoodsList
                    .Where(g => g.ConditionIds.Count == 0
                        && g.BuyTimesLimit == 0
                        && g.ConsumeList.Count == 1
                        && g.RewardGoods.RewardType == (int)RewardType.Item
                        && Inventory.IsValidClientItemId((int)g.RewardGoods.TemplateId))
                    .Select(g => (pair.Key, g)))
                .First();

            int consumeId = goods.ConsumeList[0].Id;
            long initialBalance = 1_000_000;
            Character character = CreateDrawCompatibilityCharacter(playerId);
            Player player = CreateDrawCompatibilityPlayer(playerId);
            Inventory inventory = CreateDrawCompatibilityInventory(playerId, [new Item { Id = consumeId, Count = initialBalance }]);
            using LoopbackSessionHarness harness = new(character, player, inventory, "shop-validation-test", startClientLoop: false);

            // 5a. Overflow count rejected BEFORE inventory mutation.
            player.ShopBuyTimes[goods.Id] = int.MaxValue - 1;
            InvokeRegisteredRequestHandler("BuyRequest", harness.Session, ++packetId, new BuyRequest
            {
                ShopId = shopId,
                GoodsId = goods.Id,
                Count = 5
            });
            BuyResponse overflowResp = ReadResponsePayload<BuyResponse>(
                harness, packetId, nameof(BuyResponse), "overflow BuyRequest", maxPacketsToRead: 16);
            AssertEqual(1, overflowResp.Code, "overflow BuyRequest rejected");
            AssertEqual(initialBalance, inventory.Items.Single(item => item.Id == consumeId).Count,
                "overflow BuyRequest does not mutate inventory");
            AssertEqual(int.MaxValue - 1, player.ShopBuyTimes[goods.Id], "overflow BuyRequest preserves ShopBuyTimes");

            // 5b. Expired and future sale windows rejected BEFORE inventory mutation.
            player.ShopBuyTimes[goods.Id] = 0;
            int origOnSale = goods.OnSaleTime;
            int origSellout = goods.SelloutTime;
            int now = checked((int)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            try
            {
                goods.OnSaleTime = now + 3600;
                goods.SelloutTime = 0;
                InvokeRegisteredRequestHandler("BuyRequest", harness.Session, ++packetId, new BuyRequest
                {
                    ShopId = shopId,
                    GoodsId = goods.Id,
                    Count = 1
                });
                BuyResponse futureResp = ReadResponsePayload<BuyResponse>(
                    harness, packetId, nameof(BuyResponse), "future window BuyRequest", maxPacketsToRead: 16);
                AssertEqual(1, futureResp.Code, "future OnSaleTime BuyRequest rejected");
                AssertEqual(initialBalance, inventory.Items.Single(item => item.Id == consumeId).Count,
                    "future OnSaleTime does not mutate inventory");

                goods.OnSaleTime = 0;
                goods.SelloutTime = now - 60;
                InvokeRegisteredRequestHandler("BuyRequest", harness.Session, ++packetId, new BuyRequest
                {
                    ShopId = shopId,
                    GoodsId = goods.Id,
                    Count = 1
                });
                BuyResponse expiredResp = ReadResponsePayload<BuyResponse>(
                    harness, packetId, nameof(BuyResponse), "expired window BuyRequest", maxPacketsToRead: 16);
                AssertEqual(1, expiredResp.Code, "expired SelloutTime BuyRequest rejected");
                AssertEqual(initialBalance, inventory.Items.Single(item => item.Id == consumeId).Count,
                    "expired SelloutTime does not mutate inventory");
            }
            finally
            {
                goods.OnSaleTime = origOnSale;
                goods.SelloutTime = origSellout;
            }

            // 5c. Condition check enforced (both unsatisfied -> rejected, satisfied -> succeeds).
            Dictionary<int, ShopConditionTable> conditions = TableReaderV2.Parse<ShopConditionTable>().ToDictionary(row => row.Id);
            ShopConditionTable levelCondition = conditions.Values
                .First(c => string.IsNullOrWhiteSpace(c.Formula) && c.Type == 10101 && c.Params.Count > 0 && c.Params[0] > 1);
            int requiredLevel = levelCondition.Params.Max();

            List<dynamic> origConditionIds = [.. goods.ConditionIds];
            try
            {
                goods.ConditionIds.Clear();
                goods.ConditionIds.Add(levelCondition.Id);
                player.PlayerData.Level = Math.Max(1, requiredLevel - 1);

                InvokeRegisteredRequestHandler("BuyRequest", harness.Session, ++packetId, new BuyRequest
                {
                    ShopId = shopId,
                    GoodsId = goods.Id,
                    Count = 1
                });
                BuyResponse condFailResp = ReadResponsePayload<BuyResponse>(
                    harness, packetId, nameof(BuyResponse), "unsatisfied condition BuyRequest", maxPacketsToRead: 16);
                AssertEqual(20030005, condFailResp.Code, "unsatisfied goods condition rejected with ShopManagerGoodsUnOpen");
                AssertEqual(initialBalance, inventory.Items.Single(item => item.Id == consumeId).Count,
                    "unsatisfied condition does not mutate inventory");

                player.PlayerData.Level = requiredLevel;
                InvokeRegisteredRequestHandler("BuyRequest", harness.Session, ++packetId, new BuyRequest
                {
                    ShopId = shopId,
                    GoodsId = goods.Id,
                    Count = 1
                });
                BuyResponse condPassResp = ReadResponsePayload<BuyResponse>(
                    harness, packetId, nameof(BuyResponse), "satisfied condition BuyRequest", maxPacketsToRead: 16);
                AssertEqual(0, condPassResp.Code, "satisfied shop condition succeeds");
                AssertEqual(initialBalance - goods.ConsumeList[0].Count, inventory.Items.Single(item => item.Id == consumeId).Count,
                    "satisfied condition deducts consume cost");
            }
            finally
            {
                goods.ConditionIds.Clear();
                goods.ConditionIds.AddRange(origConditionIds);
            }
        }

        private static void ValidateBigWorldXRpcTryReadHardening()
        {
            // 6a. Malformed non-integer LevelId returns false without throwing (7.0 XRpcBase: [Name, Content, ControllerId, LevelId, TargetControllerId, ActorUUID]).
            byte[] badLevelPayload = MessagePackSerializer.Serialize<object?[]>(
                ["TestRpc", new byte[] { 1, 2, 3 }, 0, "not-an-int", 0, 7]);
            bool badLevelOk = BigWorldXRpc.TryRead(badLevelPayload, out string rpcName, out byte[] args, out int levelId, out int actorUuid);
            AssertEqual(false, badLevelOk, "non-integer LevelId returns false");
            AssertEqual(string.Empty, rpcName, "failed TryRead leaves rpcName empty");
            AssertEqual(0, args.Length, "failed TryRead leaves args empty");
            AssertEqual(0, levelId, "failed TryRead leaves levelId 0");
            AssertEqual(0, actorUuid, "failed TryRead leaves actorUuid 0");

            // 6b. Malformed non-integer ActorUUID returns false without throwing.
            byte[] badActorPayload = MessagePackSerializer.Serialize<object?[]>(
                ["TestRpc", new byte[] { 4, 5 }, 0, 1001, 0, "bad-actor"]);
            bool badActorOk = BigWorldXRpc.TryRead(badActorPayload, out rpcName, out args, out levelId, out actorUuid);
            AssertEqual(false, badActorOk, "non-integer ActorUUID returns false");
            AssertEqual(string.Empty, rpcName, "failed ActorUUID TryRead leaves rpcName empty");
            AssertEqual(0, levelId, "failed ActorUUID TryRead leaves levelId 0");
            AssertEqual(0, actorUuid, "failed ActorUUID TryRead leaves actorUuid 0");

            // 6c. Well-formed payload succeeds with parsed fields.
            byte[] validPayload = MessagePackSerializer.Serialize<object?[]>(
                ["TestRpc", new byte[] { 9, 8 }, 0, 2002, 0, 3003]);
            bool validOk = BigWorldXRpc.TryRead(validPayload, out rpcName, out args, out levelId, out actorUuid);
            AssertEqual(true, validOk, "well-formed BigWorldXRpc succeeds");
            AssertEqual("TestRpc", rpcName, "well-formed rpcName parsed");
            AssertEqual(2, args.Length, "well-formed args parsed");
            AssertEqual(2002, levelId, "well-formed levelId parsed");
            AssertEqual(3003, actorUuid, "well-formed actorUuid parsed");
        }

        private static void ValidateSessionTryExecuteLockedHardening()
        {
            using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForDailySignInCompatibility(out _, out _, out _);

            const long playerId = 88_705;
            string sessionId = $"try-execute-locked-test-{Guid.NewGuid():N}";
            Character character = CreateDrawCompatibilityCharacter(playerId);
            Player player = CreateDrawCompatibilityPlayer(playerId);
            Inventory inventory = CreateDrawCompatibilityInventory(playerId, []);
            using LoopbackSessionHarness harness = new(character, player, inventory, sessionId, startClientLoop: false);
            Server.Instance.Sessions[sessionId] = harness.Session;
            try
            {
                bool ranConnected = false;
                bool connectedResult = harness.Session.TryExecuteLocked(() => ranConnected = true);
                AssertEqual(true, connectedResult, "TryExecuteLocked returns true while connected");
                AssertEqual(true, ranConnected, "TryExecuteLocked runs action while connected");

                harness.Session.DisconnectProtocol(persistState: false);

                bool ranDisconnected = false;
                bool disconnectedResult = harness.Session.TryExecuteLocked(() => ranDisconnected = true);
                AssertEqual(false, disconnectedResult, "TryExecuteLocked returns false after disconnect");
                AssertEqual(false, ranDisconnected, "TryExecuteLocked does not run action after disconnect");
            }
            finally
            {
                Server.Instance.Sessions.TryRemove(sessionId, out _);
            }
        }

        private static void ValidateAccountCreateConcurrencyAndUniqueIndexes()
        {
            IMongoClient client = AscNet.Common.Common.db.Client;
            string databaseName = "ascnet_sec_val_" + Guid.NewGuid().ToString("N");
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

            object? origAccountCollection = accountCollectionField.GetValue(null);
            object? origAccountCounters = accountCountersField.GetValue(null);
            object? origPlayerCollection = playerCollectionField.GetValue(null);
            object? origCharacterCollection = characterCollectionField.GetValue(null);
            object? origInventoryCollection = inventoryCollectionField.GetValue(null);
            object? origStageCollection = stageCollectionField.GetValue(null);
            object? origBossRankCollection = bossRankCollectionField.GetValue(null);
            object? origTransfiniteRankCollection = transfiniteRankCollectionField.GetValue(null);
            object? origSameColorRankCollection = sameColorRankCollectionField.GetValue(null);

            try
            {
                IMongoCollection<Account> testAccounts = isolatedDb.GetCollection<Account>("accounts");
                IMongoCollection<BsonDocument> testCounters = isolatedDb.GetCollection<BsonDocument>("account_counters");
                IMongoCollection<Player> testPlayers = isolatedDb.GetCollection<Player>("players");
                IMongoCollection<Character> testCharacters = isolatedDb.GetCollection<Character>("characters");
                IMongoCollection<Inventory> testInventory = isolatedDb.GetCollection<Inventory>("inventory");
                IMongoCollection<Stage> testStages = isolatedDb.GetCollection<Stage>("stages");
                IMongoCollection<BossInshotRankEntry> testBossRanks = isolatedDb.GetCollection<BossInshotRankEntry>("boss_inshot_rank_entries");
                IMongoCollection<TransfiniteTowerRankEntry> testTransfiniteRanks = isolatedDb.GetCollection<TransfiniteTowerRankEntry>("transfinite_tower_rank_entries");
                IMongoCollection<SameColorGameRankEntry> testSameColorRanks = isolatedDb.GetCollection<SameColorGameRankEntry>("same_color_game_rank_entries");

                MongoCollectionOverride.SetStaticField(accountCollectionField, testAccounts);
                MongoCollectionOverride.SetStaticField(accountCountersField, testCounters);
                MongoCollectionOverride.SetStaticField(playerCollectionField, testPlayers);
                MongoCollectionOverride.SetStaticField(characterCollectionField, testCharacters);
                MongoCollectionOverride.SetStaticField(inventoryCollectionField, testInventory);
                MongoCollectionOverride.SetStaticField(stageCollectionField, testStages);
                MongoCollectionOverride.SetStaticField(bossRankCollectionField, testBossRanks);
                MongoCollectionOverride.SetStaticField(transfiniteRankCollectionField, testTransfiniteRanks);
                MongoCollectionOverride.SetStaticField(sameColorRankCollectionField, testSameColorRanks);

                // 8a. Legacy non-unique indexes (including collections with duplicate documents) are
                // automatically deduplicated with archival backup and upgraded to unique without throwing.
                testAccounts.Indexes.CreateOne(new CreateIndexModel<Account>(
                    Builders<Account>.IndexKeys.Ascending(account => account.Username),
                    new CreateIndexOptions { Name = "accounts_username" }));
                BsonDocument? legacyUsernameIndex = testAccounts.Indexes.List().ToList()
                    .FirstOrDefault(doc => doc.TryGetValue("name", out BsonValue? name) && name.IsString && name.AsString == "accounts_username");
                AssertEqual(true, legacyUsernameIndex is not null, "legacy non-unique accounts_username index exists before upgrade");
                AssertEqual(false, legacyUsernameIndex!.GetValue("unique", false).ToBoolean(), "legacy accounts_username index starts non-unique");

                testStages.Indexes.CreateOne(new CreateIndexModel<Stage>(
                    Builders<Stage>.IndexKeys.Ascending(stage => stage.Uid),
                    new CreateIndexOptions { Name = "stages_uid" }));
                const long dupStageUid = 42_001;
                const long distinctStageUid = 42_002;
                Stage emptyDuplicateStage = new()
                {
                    Id = ObjectId.GenerateNewId(DateTime.UtcNow.AddMinutes(-5)),
                    Uid = dupStageUid,
                    Stages = new(),
                    Course = new()
                };
                Stage activeStage = new()
                {
                    Id = ObjectId.GenerateNewId(DateTime.UtcNow),
                    Uid = dupStageUid,
                    Stages = new()
                    {
                        [10010101] = new StageDatum
                        {
                            StageId = 10010101,
                            StarsMark = 7,
                            Passed = true,
                            PassTimesTotal = 3,
                            BestRecordTime = 42,
                            LastRecordTime = 45,
                            BestCardIds = [1021001],
                            LastCardIds = [1021001]
                        }
                    },
                    Course = [10010101]
                };
                Stage untouchedStage = new()
                {
                    Id = ObjectId.GenerateNewId(DateTime.UtcNow),
                    Uid = distinctStageUid,
                    Stages = new(),
                    Course = new()
                };
                testStages.InsertMany([emptyDuplicateStage, activeStage, untouchedStage]);

                // Also seed duplicate Player documents to verify dotted-path (player_data._id) dedup.
                Player minimalDuplicatePlayer = CreateDrawCompatibilityPlayer(dupStageUid);
                minimalDuplicatePlayer.Id = ObjectId.GenerateNewId(DateTime.UtcNow.AddMinutes(-5));
                minimalDuplicatePlayer.GatherRewards = [];
                Player richerActivePlayer = CreateDrawCompatibilityPlayer(dupStageUid);
                richerActivePlayer.Id = ObjectId.GenerateNewId(DateTime.UtcNow);
                richerActivePlayer.GatherRewards = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];
                Player untouchedPlayer = CreateDrawCompatibilityPlayer(distinctStageUid);
                untouchedPlayer.Id = ObjectId.GenerateNewId(DateTime.UtcNow);
                testPlayers.InsertMany([minimalDuplicatePlayer, richerActivePlayer, untouchedPlayer]);

                Player.EnsureIndexes();
                Player.EnsureIndexes();

                AssertUniqueIndexExists(testAccounts, "accounts_username");
                AssertUniqueIndexExists(testAccounts, "accounts_uid");
                AssertUniqueIndexExists(testPlayers, "players_player_data_id");
                AssertUniqueIndexExists(testCharacters, "characters_uid");
                AssertUniqueIndexExists(testInventory, "inventory_uid");
                AssertUniqueIndexExists(testStages, "stages_uid");

                List<Stage> remainingDupStages = testStages.Find(s => s.Uid == dupStageUid).ToList();
                AssertEqual(1, remainingDupStages.Count, "stages dedup leaves exactly 1 document for duplicate uid");
                AssertEqual(activeStage.Id, remainingDupStages[0].Id, "stages dedup keeps the document with real stage data");
                AssertEqual(true, remainingDupStages[0].Stages.ContainsKey(10010101), "kept stage document preserves stage progress");
                AssertEqual(1L, testStages.CountDocuments(s => s.Uid == distinctStageUid), "stages dedup preserves non-duplicate uid");

                IMongoCollection<BsonDocument> stageBackup = isolatedDb.GetCollection<BsonDocument>("stages_duplicates_backup");
                List<BsonDocument> archivedStages = stageBackup.Find(FilterDefinition<BsonDocument>.Empty).ToList();
                AssertEqual(1, archivedStages.Count, "stages_duplicates_backup contains the archived duplicate");
                AssertEqual(emptyDuplicateStage.Id, archivedStages[0]["_id"].AsObjectId, "archived stage matches empty duplicate _id");
                AssertEqual(dupStageUid, archivedStages[0]["uid"].AsInt64, "archived stage preserves uid");
                AssertEqual("stages_uid", archivedStages[0]["source_index"].AsString, "archived stage records source_index");
                AssertEqual(true, archivedStages[0].Contains("archived_at"), "archived stage records archived_at");

                List<Player> remainingDupPlayers = testPlayers.Find(p => p.PlayerData.Id == dupStageUid).ToList();
                AssertEqual(1, remainingDupPlayers.Count, "players dedup leaves exactly 1 document for duplicate player_data.id");
                AssertEqual(richerActivePlayer.Id, remainingDupPlayers[0].Id, "players dedup keeps the larger active player document");
                AssertEqual(1L, testPlayers.CountDocuments(p => p.PlayerData.Id == distinctStageUid), "players dedup preserves non-duplicate player");

                IMongoCollection<BsonDocument> playerBackup = isolatedDb.GetCollection<BsonDocument>("players_duplicates_backup");
                List<BsonDocument> archivedPlayers = playerBackup.Find(FilterDefinition<BsonDocument>.Empty).ToList();
                AssertEqual(1, archivedPlayers.Count, "players_duplicates_backup contains the archived duplicate");
                AssertEqual(minimalDuplicatePlayer.Id, archivedPlayers[0]["_id"].AsObjectId, "archived player matches minimal duplicate _id");
                AssertEqual("players_player_data_id", archivedPlayers[0]["source_index"].AsString, "archived player records source_index");

                // 8b. Concurrent same-username registration: exactly 1 succeeds, the other throws ArgumentException.
                string duplicateUser = $"concurrent-dup-{Guid.NewGuid():N}";
                using (Barrier barrier = new(2))
                {
                    Task<(Account? Account, Exception? Error)>[] tasks = Enumerable.Range(0, 2)
                        .Select(_ => Task.Run<(Account?, Exception?)>(() =>
                        {
                            barrier.SignalAndWait();
                            try
                            {
                                return (Account.Create(duplicateUser, "pw"), null);
                            }
                            catch (Exception ex)
                            {
                                return (null, ex);
                            }
                        }))
                        .ToArray();
                    Task.WaitAll(tasks);

                    var results = tasks.Select(t => t.Result).ToList();
                    AssertEqual(1, results.Count(r => r.Account is not null && r.Error is null),
                        "concurrent same-username Account.Create: exactly 1 succeeds");
                    AssertEqual(1, results.Count(r => r.Error is ArgumentException),
                        "concurrent same-username Account.Create: exactly 1 throws ArgumentException");
                }

                // 8c. Concurrent distinct-username registration: all succeed with unique UIDs.
                const int distinctCount = 8;
                using (Barrier barrier = new(distinctCount))
                {
                    Task<Account>[] tasks = Enumerable.Range(0, distinctCount)
                        .Select(i => Task.Run(() =>
                        {
                            barrier.SignalAndWait();
                            return Account.Create($"concurrent-distinct-{i}-{Guid.NewGuid():N}", "pw");
                        }))
                        .ToArray();
                    Task.WaitAll(tasks);

                    long[] uids = tasks.Select(t => t.Result.Uid).ToArray();
                    AssertEqual(distinctCount, uids.Distinct().Count(),
                        "concurrent distinct-username Account.Create produces unique UIDs");
                    AssertEqual(true, uids.All(uid => uid > 0), "all allocated UIDs are positive");
                }
            }
            finally
            {
                MongoCollectionOverride.SetStaticField(accountCollectionField, origAccountCollection!);
                MongoCollectionOverride.SetStaticField(accountCountersField, origAccountCounters!);
                MongoCollectionOverride.SetStaticField(playerCollectionField, origPlayerCollection!);
                MongoCollectionOverride.SetStaticField(characterCollectionField, origCharacterCollection!);
                MongoCollectionOverride.SetStaticField(inventoryCollectionField, origInventoryCollection!);
                MongoCollectionOverride.SetStaticField(stageCollectionField, origStageCollection!);
                MongoCollectionOverride.SetStaticField(bossRankCollectionField, origBossRankCollection!);
                MongoCollectionOverride.SetStaticField(transfiniteRankCollectionField, origTransfiniteRankCollection!);
                MongoCollectionOverride.SetStaticField(sameColorRankCollectionField, origSameColorRankCollection!);
                client.DropDatabase(databaseName);
            }
        }

        private static void AssertUniqueIndexExists<T>(IMongoCollection<T> collection, string indexName)
        {
            BsonDocument? index = collection.Indexes.List().ToList()
                .FirstOrDefault(doc => doc.TryGetValue("name", out BsonValue? name) && name.AsString == indexName);
            AssertEqual(true, index is not null, $"unique index '{indexName}' exists");
            AssertEqual(true, index!.GetValue("unique", false).ToBoolean(), $"index '{indexName}' is unique");
        }
    }
}
