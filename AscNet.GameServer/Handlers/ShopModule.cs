using AscNet.Common;
using AscNet.Table.V2.share.character;
using AscNet.Table.V2.share.character.quality;
using AscNet.Table.V2.share.item;
using AscNet.Table.V2.share.alarmclock;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using MessagePack;
using Newtonsoft.Json.Linq;
using AscNet.Table.V2.share.guild;
using AscNet.Table.V2.client.theatre5;
using AscNet.Table.V2.share.theatre6;
using AscNet.Table.V2.share.task;
using AscNet.Table.V2.share.reward;
using AscNet.Table.V2.share.gacha;
using AscNet.GameServer.Game;
using ClientShop = AscNet.Common.MsgPack.GetShopInfoResponse.GetShopInfoResponseClientShop;
using ClientShopConsume = AscNet.Common.MsgPack.GetShopInfoResponse.GetShopInfoResponseClientShop.GetShopInfoResponseClientShopGoods.GetShopInfoResponseClientShopGoodsConsume;
using ClientShopGoods = AscNet.Common.MsgPack.GetShopInfoResponse.GetShopInfoResponseClientShop.GetShopInfoResponseClientShopGoods;
using ClientShopRewardGoods = AscNet.Common.MsgPack.GetShopInfoResponse.GetShopInfoResponseClientShop.GetShopInfoResponseClientShopGoods.GetShopInfoResponseClientShopGoodsRewardGoods;
using ShopConditionTable = AscNet.Table.V2.share.condition.ConditionTable;

namespace AscNet.GameServer.Handlers
{

    #region MsgPackScheme
#pragma warning disable CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider declaring as nullable.
    [MessagePackObject(true)]
    public class GetShopBaseInfoRequest
    {
    }

    [MessagePackObject(true)]
    public class GetShopBaseInfoResponse
    {
        public List<dynamic> ShopBaseInfoList { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class GetShopValidInfoRequest
    {
        public List<uint> IdList { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class GetShopValidInfoResponse
    {
        public int Code { get; set; }
        public List<ShopValidInfo> ShopValidInfos { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class ShopValidInfo
    {
        public uint Id { get; set; }
        public int StartTime { get; set; }
        public int EndTime { get; set; }
        public bool IsUnShelve { get; set; }
        public List<int> ConditionIds { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class GetFixedShopAllInfoRequest
    {
        public List<uint>? IdList { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class GetFixedShopAllInfoResponse
    {
        public int Code { get; set; }
        public List<dynamic> ShopBaseInfoList { get; set; } = new();
        public List<ShopValidInfo> ShopValidInfos { get; set; } = new();
        public List<ClientShop> ClientShopList { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class BuyRequest
    {
        public uint ShopId { get; set; }
        public uint GoodsId { get; set; }
        public int Count { get; set; }
    }

    [MessagePackObject(true)]
    public class BuyResponse : GuildResponse
    {
        public bool IsShowBuyResult { get; set; }
        public List<RewardGoods> GoodList { get; set; } = new();
    }
#pragma warning restore CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider declaring as nullable.
    #endregion

    internal partial class ShopModule
    {
        private const string ShopSnapshotPath = "Configs/client_shops.json";
        private const uint GuildPersonalShopId = 4001;
        private const uint GuildBureauHallShopId = 4005;
        private const uint GuildMusicBoxShopId = 4006;
        private const uint GuildLegacyProcurementShopId = 9998;
        private const int ShopManagerShopUnOpen = 20030003;
        private const int ShopManagerGoodsUnOpen = 20030005;
        private const int GuildGetShopHasNotGuild = 20063226;
        private static readonly Lazy<ClientShop> GuildProcurementShop = new(BuildGuildProcurementShop);

        private static bool IsGuildProcurementShop(uint shopId) =>
            shopId is GuildBureauHallShopId or GuildMusicBoxShopId or GuildLegacyProcurementShopId;

        private static bool IsGuildShop(uint shopId) =>
            shopId == GuildPersonalShopId || IsGuildProcurementShop(shopId);

        // Explicit local-server procurement policy, not a retail price or captured offer.
        internal static class LocalGuildProcurementPolicy
        {
            public static int Price { get; } = ReadPrice();
            private static int ReadPrice()
            {
                string? value = Environment.GetEnvironmentVariable("ASCNET_GUILD_PROCUREMENT_PRICE");
                if (value is null) return 100;
                return int.TryParse(value, out int price) && price > 0 ? price
                    : throw new InvalidDataException("ASCNET_GUILD_PROCUREMENT_PRICE must be a positive integer.");
            }
        }

        private static ClientShop BuildGuildProcurementShop()
        {
            ClientShop shop = new() { Id = 9998, Name = "Guild Procurement", ShowIds = [62723] };
            foreach (GuildGoodsTable row in TableReaderV2.Parse<GuildGoodsTable>().OrderBy(row => row.Id))
                shop.GoodsList.Add(new()
                {
                    Id = checked((uint)row.Id), BuyTimesLimit = 1,
                    RewardGoods = new() { TemplateId = checked((uint)row.Id), Count = 1, RewardType = 23 },
                    ConsumeList = [new() { Id = 62723, Count = checked((uint)LocalGuildProcurementPolicy.Price) }]
                });
            return shop;
        }

        private static readonly Lazy<Dictionary<int, int>> CharacterInitialQuality = new(() =>
            TableReaderV2.Parse<CharacterQualityTable>()
                .GroupBy(row => row.CharacterId)
                .ToDictionary(group => group.Key, group => group.Min(row => row.Quality)));

        private static readonly Lazy<Dictionary<uint, ClientShop>> ShardPolicyShops = new(BuildShardPolicyShops);

        // AscNet policy (no retail capture for shops 602/603): mirror shop 601's 3:1 exchange ratio
        // (SellForCount 5 -> 15 material per shard, 350 cap; 2 material per 6★ Memory Shard, unlimited)
        // from authoritative Item.tsv (ItemType=8, SellForId=35/48) and non-collab Character.tsv rows.
        private static Dictionary<uint, ClientShop> BuildShardPolicyShops()
        {
            HashSet<int> nonCollabShardIds = TableReaderV2.Parse<CharacterTable>()
                .Where(row => row.ItemId > 0 && (row.LinkageType ?? 0) == 0)
                .Select(row => row.ItemId)
                .ToHashSet();
            List<ItemTable> shardItems = TableReaderV2.Parse<ItemTable>()
                .Where(item => item.ItemType == 8 && nonCollabShardIds.Contains(item.Id))
                .OrderBy(item => item.Id)
                .ToList();

            ClientShop Build(uint shopId, string name, int currencyId, int conditionId)
            {
                ClientShop shop = new()
                {
                    Id = shopId,
                    Name = name,
                    ShowIds = [currencyId],
                    ConditionIds = [conditionId]
                };
                uint idPrefix = shopId * 10000u;
                shop.GoodsList.Add(new ClientShopGoods
                {
                    Id = idPrefix + 29u,
                    Priority = 5001,
                    RewardGoods = new ClientShopRewardGoods { RewardType = 1, TemplateId = 29, Count = 1 },
                    ConsumeList = [new ClientShopConsume { Id = currencyId, Count = 2 }],
                    BuyTimesLimit = 0
                });
                uint index = 1;
                foreach (ItemTable item in shardItems.Where(row => row.SellForId == currencyId))
                {
                    shop.GoodsList.Add(new ClientShopGoods
                    {
                        Id = checked(idPrefix + (uint)item.Id),
                        Priority = 5001u - index,
                        RewardGoods = new ClientShopRewardGoods { RewardType = 1, TemplateId = (uint)item.Id, Count = 1 },
                        ConsumeList = [new ClientShopConsume { Id = currencyId, Count = 15 }],
                        BuyTimesLimit = 350
                    });
                    index++;
                }
                return shop;
            }

            return new Dictionary<uint, ClientShop>
            {
                [602] = Build(602, "S-Rank Omniframe Shard", 35, 602),
                [603] = Build(603, "Uniframe Shard", 48, 603)
            };
        }

        private static ClientShop? ShopCatalog(uint shopId) => IsTheatre6Shop(shopId)
            ? Theatre6Shops.Value[shopId].Catalog
            : shopId == 9998 ? GuildProcurementShop.Value
            : RetailShopSnapshot.Value.GetValueOrDefault(shopId) ?? ShardPolicyShops.Value.GetValueOrDefault(shopId);

        private static readonly Lazy<HashSet<uint>> Theatre5ShopIds = new(() =>
            TableReaderV2.Parse<Theatre5TaskShopTable>()
                .Where(row => row.Type == 1 && row.ShopId is > 0)
                .Select(row => (uint)row.ShopId!.Value)
                .ToHashSet());

        private static readonly Lazy<HashSet<uint>> Theatre6ShopIds = new(() =>
            TableReaderV2.Parse<Theatre6RewardTable>()
                .Where(row => row.ShopId is > 0)
                .Select(row => (uint)row.ShopId!.Value)
                .ToHashSet());

        internal static bool IsTheatre5Shop(uint shopId) => shopId > 0 && Theatre5ShopIds.Value.Contains(shopId);

        internal static bool IsTheatre6Shop(uint shopId) => shopId > 0 && Theatre6ShopIds.Value.Contains(shopId);

        private static readonly Lazy<Dictionary<uint, (ClientShop Catalog, int TimeId)>> Theatre6Shops = new(BuildTheatre6Shops);

        private static Dictionary<uint, (ClientShop Catalog, int TimeId)> BuildTheatre6Shops()
        {
            // AscNet policy, not recovered retail catalogs: pair shop/mission tabs by priority.
            // Each authored activity-preview bundle is sold once per account, for an equal
            // share of that mission group's authored currency budget; there are no resets.
            List<Theatre6RewardTable> rows = TableReaderV2.Parse<Theatre6RewardTable>();
            var shops = rows.Where(row => row.ShopId is > 0).OrderBy(row => row.Priority).ToArray();
            var missions = rows.Where(row => row.TaskTimeLimitId is > 0).OrderBy(row => row.Priority).ToArray();
            Theatre6ActivityTable activity = TableReaderV2.Parse<Theatre6ActivityTable>().Single();
            if (shops.Length != missions.Length || activity.ShowItems.Count == 0
                || activity.ShowItems.Count != activity.ShowNum.Count || activity.ShowItems.Count >= 1000)
                throw new InvalidDataException("Invalid Theatre6 reward-shop policy sources.");
            var limits = TableReaderV2.Parse<TaskTimeLimitTable>().ToDictionary(row => row.Id);
            var tasks = TableReaderV2.Parse<TaskTable>().ToDictionary(row => row.Id);
            HashSet<uint> usedGoodsIds = RetailShopSnapshot.Value.Values
                .SelectMany(shop => shop.GoodsList).Select(goods => goods.Id).ToHashSet();
            Dictionary<uint, (ClientShop Catalog, int TimeId)> result = [];
            for (int index = 0; index < shops.Length; index++)
            {
                uint shopId = checked((uint)shops[index].ShopId!.Value);
                TaskTimeLimitTable limit = limits[missions[index].TaskTimeLimitId!.Value];
                List<RewardGoodsTable> rewards = limit.TaskId.SelectMany(id =>
                    RewardHandler.GetRewardGoods(tasks[id].RewardId ?? 0)).ToList();
                if (rewards.Count == 0 || rewards.Any(reward => reward.Count <= 0))
                    throw new InvalidDataException($"Missing Theatre6 shop currency rewards for mission group {limit.Id}.");
                int currency = rewards.Select(reward => reward.TemplateId > 0 ? reward.TemplateId : reward.Id).Distinct().Single();
                if (!Inventory.IsValidClientItemId(currency))
                    throw new InvalidDataException($"Invalid Theatre6 reward-shop currency {currency}.");
                uint price = checked((uint)Math.Max(1, rewards.Sum(reward => (long)reward.Count) / activity.ShowItems.Count));
                ClientShop catalog = new() { Id = shopId, Name = shops[index].Name };
                for (int preview = 0; preview < activity.ShowItems.Count; preview++)
                {
                    RewardGoodsTable reward = new() { TemplateId = activity.ShowItems[preview], Count = activity.ShowNum[preview] };
                    RewardType type = RewardHandler.GetRewardType(reward)
                        ?? throw new InvalidDataException($"Invalid Theatre6 preview reward {reward.TemplateId}.");
                    // Reserved AscNet SKU namespace, disjoint from imported catalog goods.
                    uint goodsId = checked(2_000_000_000u + shopId * 1000u + (uint)preview + 1);
                    if (reward.Count <= 0 || goodsId > int.MaxValue || !usedGoodsIds.Add(goodsId))
                        throw new InvalidDataException("Invalid Theatre6 policy SKU or preview quantity.");
                    catalog.GoodsList.Add(new()
                    {
                        Id = goodsId, Priority = checked((uint)preview + 1), BuyTimesLimit = 1,
                        RewardGoods = new() { TemplateId = checked((uint)reward.TemplateId), Count = reward.Count, RewardType = (int)type },
                        ConsumeList = [new() { Id = currency, Count = price }]
                    });
                }
                result.Add(shopId, (catalog, limit.TimeId ?? 0));
            }
            return result;
        }

        private static ActivityScheduleEntry Theatre6ShopWindow(uint shopId)
        {
            int timeId = Theatre6Shops.Value[shopId].TimeId;
            if (timeId == 0)
                return new(0, 0, 0, "local-policy:Theatre6:permanent-reward-shop");
            return ActivityScheduleService.TryGet(timeId, out ActivityScheduleEntry window)
                ? window : throw new InvalidDataException($"Missing Theatre6 reward-shop schedule {timeId}.");
        }

        private const string ShopBaseInfoSnapshotPath = "Configs/shop_base_infos.json";
        private static readonly Lazy<Dictionary<uint, ClientShop>> RetailShopSnapshot = new(LoadShopSnapshot);
        private static readonly Lazy<Dictionary<int, AlarmClockTable>> AlarmClocks = new(() =>
            TableReaderV2.Parse<AlarmClockTable>().GroupBy(clock => clock.ClockId).ToDictionary(group => group.Key, group => group.First()));

        [RequestPacketHandler("GetShopInfoRequest")]
        public static void GetShopInfoRequestHandler(Session session, Packet.Request packet)
        {
            GetShopInfoRequest request = packet.Deserialize<GetShopInfoRequest>();
            int code = ShopInfoCode(session, request.Id);
            if (code != 0)
            {
                session.SendResponse(new GetShopInfoResponse { Code = code }, packet.Id);
                return;
            }
            session.SendResponse(new GetShopInfoResponse
            {
                Code = 0,
                ClientShop = BuildClientShop(request.Id, session.player)
            }, packet.Id);
        }
        
        [RequestPacketHandler("GetShopInfoReceiveRequest")]
        public static void GetShopInfoReceiveRequestHandler(Session session, Packet.Request packet)
        {
            session.SendResponse(new GetShopInfoResponse
            {
                Code = 0,
                ClientShop = BuildClientShop(0, session.player)
            }, packet.Id);
        }

        [RequestPacketHandler("GetFixedShopListRequest")]
        public static void GetFixedShopListRequestHandler(Session session, Packet.Request packet)
        {
            GetFixedShopListRequest request = packet.Deserialize<GetFixedShopListRequest>();
            (int code, List<ClientShop> clientShopList) = BuildFixedShopList(session, (request.IdList ?? []).Distinct().ToArray());
            session.SendResponse(new GetFixedShopListResponse
            {
                Code = code,
                ClientShopList = clientShopList
            }, packet.Id);
        }

        [RequestPacketHandler("GetFixedShopAllInfoRequest")]
        public static void GetFixedShopAllInfoRequestHandler(Session session, Packet.Request packet)
        {
            GetFixedShopAllInfoRequest request = packet.Deserialize<GetFixedShopAllInfoRequest>();
            uint[] shopIds = (request.IdList ?? []).Distinct().ToArray();
            (int code, List<ClientShop> clientShopList) = BuildFixedShopList(session, shopIds, omitUnavailable: true);
            session.SendResponse(new GetFixedShopAllInfoResponse
            {
                Code = code,
                ShopBaseInfoList = BuildShopBaseInfoList(session, shopIds.ToHashSet()),
                ShopValidInfos = shopIds.Select(shopId => BuildShopValidInfo(session, shopId)).ToList(),
                ClientShopList = clientShopList
            }, packet.Id);
        }

        [RequestPacketHandler("GetShopValidInfoRequest")]
        public static void GetShopValidInfoRequestHandler(Session session, Packet.Request packet)
        {
            GetShopValidInfoRequest request = packet.Deserialize<GetShopValidInfoRequest>();
            GetShopValidInfoResponse response = new()
            {
                Code = 0
            };

            foreach (uint shopId in (request.IdList ?? []).Distinct())
                response.ShopValidInfos.Add(BuildShopValidInfo(session, shopId));

            session.SendResponse(response, packet.Id);
        }

        private static (int Code, List<ClientShop> ClientShopList) BuildFixedShopList(
            Session session,
            IReadOnlyCollection<uint> shopIds,
            bool omitUnavailable = false)
        {
            List<ClientShop> clientShopList = new();
            int responseCode = 0;
            int guildCode = 0;

            foreach (uint shopId in shopIds)
            {
                int code = ShopInfoCode(session, shopId);
                if (code == 0)
                    clientShopList.Add(BuildClientShop(shopId, session.player));
                else if (omitUnavailable)
                    continue;
                // The Memory one-click screen requests the personal guild shop alongside the Material Shop.
                // The client discards the whole batch on any nonzero code, so a missing membership or unopened level gate only omits that shop.
                else if (shopId == GuildPersonalShopId && code is GuildGetShopHasNotGuild or ShopManagerShopUnOpen)
                    guildCode = code;
                else
                    responseCode = code;
            }

            if (responseCode == 0 && guildCode != 0 && !clientShopList.Any(shop => shop.GoodsList.Count > 0))
                responseCode = guildCode;
            return (responseCode, clientShopList);
        }

        private static ShopValidInfo BuildShopValidInfo(Session session, uint shopId)
        {
            ActivityScheduleEntry window = IsTheatre6Shop(shopId) ? Theatre6ShopWindow(shopId) : default;
            return new ShopValidInfo
            {
                Id = shopId,
                StartTime = checked((int)window.StartTime),
                EndTime = checked((int)window.EndTime),
                IsUnShelve = ShopInfoCode(session, shopId) != 0,
                ConditionIds = ShopCatalog(shopId) is { ConditionIds.Count: > 0 } catalog
                    ? [.. catalog.ConditionIds]
                    : []
            };
        }

        [RequestPacketHandler("BuyRequest")]
        public static void BuyRequestHandler(Session session, Packet.Request packet)
        {
            BuyRequest request = packet.Deserialize<BuyRequest>();
            if (session.player.Theatre6.PendingMutation is not null
                && !Theatre6Module.CanDispatchPendingRequest(session, packet))
            {
                session.SendResponse(new BuyResponse { Code = 1 }, packet.Id);
                return;
            }
            if (IsTheatre6Shop(request.ShopId))
            {
                BuyTheatre6Goods(session, packet);
                return;
            }
            if (IsTheatre5Shop(request.ShopId))
            {
                BuyTheatre5Goods(session, packet);
                return;
            }
            if (session.player.Theatre5.PendingMutation is { } pending
                && pending.ResponseName is not (nameof(FinishTaskResponse) or nameof(FinishMultiTaskResponse)))
            {
                session.SendResponse(new BuyResponse { Code = 1 }, packet.Id);
                return;
            }
            if (TheatreModule.IsCommonShop(request.ShopId))
            {
                BuyTheatreGoods(session, packet);
                return;
            }
            if (IsGuildShop(request.ShopId))
            {
                BuyGuildGoods(session, packet);
                return;
            }
            BuyResponse response = new()
            {
                Code = 1,
                IsShowBuyResult = false
            };
            ClientShop? shop = ShopCatalog(request.ShopId);
            ClientShopGoods? goods = shop?.GoodsList.FirstOrDefault(entry => entry.Id == request.GoodsId);
            if (shop is null || goods is null)
            {
                session.SendResponse(response, packet.Id);
                return;
            }

            bool resetChanged = ReconcileManualShopRefresh(session.player, request.ShopId, DateTimeOffset.UtcNow);
            resetChanged |= ReconcileShopResetPeriods(session.player, shop.GoodsList);
            session.player.ShopBuyTimes ??= new();
            if (!AreShopConditionsSatisfied(session, shop))
            {
                response.Code = ShopManagerShopUnOpen;
                if (resetChanged)
                    session.player.Save();
                session.SendResponse(response, packet.Id);
                return;
            }
            if (goods.ConditionIds.Any(id => !IsShopConditionSatisfied(session, id)))
            {
                response.Code = ShopManagerGoodsUnOpen;
                if (resetChanged)
                    session.player.Save();
                session.SendResponse(response, packet.Id);
                return;
            }
            if (!TryPreparePurchase(session, goods, request.Count, out RewardGoods rewardGoods)
                || (shop.BuyTimesLimit > 0
                    && shop.GoodsList.Sum(entry => (long)session.player.ShopBuyTimes.GetValueOrDefault(entry.Id)) + request.Count > shop.BuyTimesLimit))
            {
                if (resetChanged)
                    session.player.Save();
                session.SendResponse(response, packet.Id);
                return;
            }

            List<(int ConditionType, int? Parameter, int Amount)> progress = ApplyShopCosts(session, goods, request.Count);
            RewardApplicationResult? result = ApplyShopReward(session, rewardGoods);
            session.player.ShopBuyTimes ??= new();
            session.player.ShopBuyTimes[goods.Id] = checked(
                session.player.ShopBuyTimes.GetValueOrDefault(goods.Id) + request.Count);
            Session.SaveAllParallel(
                session.inventory.Save,
                session.character.Save,
                session.player.Save);
            result?.SendPushes(session);
            progress.Add((20201, checked((int)request.ShopId), request.Count));
            TaskModule.RecordTableDrivenProgress(session, progress);

            response.Code = 0;
            response.GoodList.Add(rewardGoods);
            session.SendResponse(response, packet.Id);
        }
        
        // Dorm tabs use the same base metadata and curated catalogs as other shops.
        [RequestPacketHandler("GetShopBaseInfoRequest")]
        public static void GetShopBaseInfoRequestHandler(Session session, Packet.Request packet)
        {
            session.SendResponse(BuildShopBaseInfoResponse(session), packet.Id);
        }

        private static GetShopBaseInfoResponse BuildShopBaseInfoResponse(Session session) => new()
        {
            ShopBaseInfoList = BuildShopBaseInfoList(session)
        };

        /// <summary>
        /// Shop names the shared EN snapshots carry, replaced per client region from Resources/regions/&lt;region&gt;/Configs/shop_names.json
        /// ({"shops": {"&lt;shopId&gt;": name}, "baseInfos": {"&lt;shopId&gt;": name}}); a region without that file, or an id missing from it, keeps the EN name.
        /// </summary>
        internal static class ShopNames
        {
            private static string Lookup(string? region, string section, uint shopId, string fallback)
            {
                string? name = RegionText.Overlay(region, "shop_names.json")[section]?[shopId.ToString()]?.Value<string>();
                return string.IsNullOrEmpty(name) ? fallback : name;
            }

            public static string Shop(string? region, uint shopId, string fallback) => Lookup(region, "shops", shopId, fallback);

            public static string BaseInfo(string? region, uint shopId, string fallback) => Lookup(region, "baseInfos", shopId, fallback);
        }

        private static bool AreShopConditionsSatisfied(Session session, ClientShop shop) =>
            shop.ConditionIds.All(id => IsShopConditionSatisfied(session, id));

        private static List<dynamic> BuildShopBaseInfoList(Session session, HashSet<uint>? filterIds = null)
        {
            string? region = FreeNotice.RegionOf(session.player);
            JObject snapshot = JsonSnapshot.LoadObject(ShopBaseInfoSnapshotPath);
            // Dorm's Type=101 tabs are usable only when their static catalog exists.
            // Metadata alone is not authority to invent furniture offers.
            IEnumerable<JObject> rows = (snapshot["ShopBaseInfoList"] as JArray ?? new JArray())
                .OfType<JObject>()
                .Where(row => ReadInt(row, "Type") != 101
                    || ShopCatalog(ReadUInt(row, "Id")) is { GoodsList.Count: > 0 });
            if (filterIds is not null)
                rows = rows.Where(row => filterIds.Contains(ReadUInt(row, "Id")));
            else
                rows = rows.Where(row => ShopCatalog(ReadUInt(row, "Id")) is not { } catalog
                    || AreShopConditionsSatisfied(session, catalog));
            rows = rows.ToList();
            foreach (JObject row in rows)
            {
                uint shopId = ReadUInt(row, "Id");
                row["Name"] = ShopNames.BaseInfo(region, shopId, row.Value<string>("Name") ?? string.Empty);
                row["ConditionIds"] = ShopCatalog(shopId) is { ConditionIds.Count: > 0 } catalog
                    ? new JArray(catalog.ConditionIds)
                    : new JArray();
            }
            return JsonSnapshot.ReadDynamicList(new JArray(rows));
        }

        private static int ShopInfoCode(Session session, uint shopId)
        {
            if (IsTheatre6Shop(shopId))
            {
                try { Theatre6Module.EnsureAvailable(session); }
                catch (ServerCodeException exception) { return exception.Code; }
                if (!Theatre6ShopWindow(shopId).IsOpen(DateTimeOffset.UtcNow))
                    return 1;
                ClientShop? shop = ShopCatalog(shopId);
                if (shop is not { GoodsList.Count: > 0 }
                    || shop.GoodsList.Any(goods => goods.AutoResetClockId != 0)
                    || shop.ConditionIds.Any(id => !Theatre6Module.HasCondition(session.player, id)))
                    return 1;
                return 0;
            }
            if (IsTheatre5Shop(shopId))
            {
                try { Theatre5Module.EnsureAvailable(session); }
                catch (ServerCodeException exception) { return exception.Code; }
                // Ownership is authored; absent goods and unsupported reset schedules are unavailable.
                ClientShop? shop = ShopCatalog(shopId);
                if (shop is not { GoodsList.Count: > 0 }
                    || shop.GoodsList.Any(goods => goods.AutoResetClockId != 0)
                    || shop.ConditionIds.Any(id => !Theatre5Module.IsConditionMet(session, id)))
                    return 1;
                return 0;
            }
            int guildCode = GuildShopInfoCode(session.player, shopId);
            if (guildCode != 0)
                return guildCode;
            if (!TheatreModule.IsCommonShop(shopId)
                && ShopCatalog(shopId) is { } catalog
                && !AreShopConditionsSatisfied(session, catalog))
                return ShopManagerShopUnOpen;
            return 0;
        }

        private static int GuildShopInfoCode(Player player, uint shopId)
        {
            if (!IsGuildShop(shopId)) return 0;
            Guild? guild = GuildModule.FindMembership(player.PlayerData.Id);
            if (guild is null || GuildModule.Rank(guild, player.PlayerData.Id) is not (>= 1 and <= 4))
                return GuildGetShopHasNotGuild;
            if (shopId == GuildLegacyProcurementShopId && GuildModule.Rank(guild, player.PlayerData.Id) is not (1 or 2))
                return 20063224;
            return ShopCatalog(shopId) is not null ? 0 : 20063227;
        }

        private static ClientShop BuildClientShop(uint shopId, Player player)
        {
            if (ShopCatalog(shopId) is { } snapshot)
            {
                ClientShop shop = CloneClientShop(snapshot);
                shop.Name = ShopNames.Shop(FreeNotice.RegionOf(player), shopId, shop.Name);
                if (IsTheatre6Shop(shopId))
                    shop.ClosedTime = checked((int)Theatre6ShopWindow(shopId).EndTime);
                if (ReconcileManualShopRefresh(player, shopId, DateTimeOffset.UtcNow))
                    player.Save();
                shop.ManualRefreshTimes = player.ShopManualRefreshTimes.GetValueOrDefault(shopId);
                if (!IsGuildShop(shopId) && ReconcileShopResetPeriods(player, shop.GoodsList))
                    player.Save();
                player.ShopBuyTimes ??= new();
                Guild? guild = IsGuildProcurementShop(shopId) ? GuildModule.FindMembership(player.PlayerData.Id) : null;
                foreach (ClientShopGoods goods in shop.GoodsList)
                {
                    goods.TotalBuyTimes = player.ShopBuyTimes.GetValueOrDefault(goods.Id);
                    if (IsGuildShop(shopId))
                    {
                        goods.TotalBuyTimes = player.GuildState.GuildShopBuyTimes.GetValueOrDefault(checked((int)goods.Id), goods.TotalBuyTimes);
                        if (TryGetAlarmWindow(goods.AutoResetClockId, DateTimeOffset.UtcNow, out long period, out _)
                            && player.GuildState.GuildShopResetPeriods.GetValueOrDefault(goods.AutoResetClockId) != period)
                            goods.TotalBuyTimes = 0;
                        if (guild is not null)
                            goods.TotalBuyTimes = OwnsProcurementGoods(guild, checked((int)goods.RewardGoods.TemplateId)) ? 1 : 0;
                    }
                    goods.RefreshTime = TryGetAlarmWindow(goods.AutoResetClockId, DateTimeOffset.UtcNow, out _, out long next)
                        ? checked((int)next)
                        : 0;
                }
                shop.TotalBuyTimes = shop.GoodsList.Sum(goods => goods.TotalBuyTimes);
                shop.RefreshTime = shop.GoodsList.Where(goods => goods.RefreshTime > 0).Select(goods => goods.RefreshTime).DefaultIfEmpty().Min();
                if (ShopRefreshRules.TryGetValue(shopId, out var refreshRule)
                    && TryGetAlarmWindow(refreshRule.ClockId, DateTimeOffset.UtcNow, out _, out long shopNext))
                    shop.RefreshTime = shop.RefreshTime == 0 ? checked((int)shopNext) : Math.Min(shop.RefreshTime, checked((int)shopNext));
                return shop;
            }

            return new ClientShop
            {
                Id = shopId,
                Name = shopId == 0 ? string.Empty : "Shop",
                RefreshTime = 0,
                ClosedTime = 0,
                ManualRefreshTimes = 0,
                ManualResetTimesLimit = 0,
                RefreshCostId = 0,
                RefreshCostCount = 0,
                TotalBuyTimes = 0,
                BuyTimesLimit = 0,
                RefreshTips = null
            };
        }

        // Catalog sub-collections/objects are read-only after load; only shop/goods scalars are mutated per player.
        private static ClientShop CloneClientShop(ClientShop source)
        {
            List<ClientShopGoods> goodsList = new(source.GoodsList.Count);
            for (int i = 0; i < source.GoodsList.Count; i++)
                goodsList.Add(CloneShopGoods(source.GoodsList[i]));

            return new ClientShop
            {
                Id = source.Id,
                Name = source.Name,
                RefreshTime = source.RefreshTime,
                ClosedTime = source.ClosedTime,
                ManualRefreshTimes = source.ManualRefreshTimes,
                ManualResetTimesLimit = source.ManualResetTimesLimit,
                RefreshCostId = source.RefreshCostId,
                RefreshCostCount = source.RefreshCostCount,
                TotalBuyTimes = source.TotalBuyTimes,
                BuyTimesLimit = source.BuyTimesLimit,
                ShowIds = source.ShowIds,
                GoodsList = goodsList,
                ScreenGroupList = source.ScreenGroupList,
                ConditionIds = source.ConditionIds,
                RefreshTips = source.RefreshTips
            };
        }

        private static ClientShopGoods CloneShopGoods(ClientShopGoods source) => new()
        {
            Id = source.Id,
            Priority = source.Priority,
            RewardGoods = source.RewardGoods,
            ConsumeList = source.ConsumeList,
            TotalBuyTimes = source.TotalBuyTimes,
            BuyTimesLimit = source.BuyTimesLimit,
            OnSales = source.OnSales,
            OnSaleTime = source.OnSaleTime,
            SelloutTime = source.SelloutTime,
            RefreshTime = source.RefreshTime,
            Tags = source.Tags,
            PayKeySuffix = source.PayKeySuffix,
            ConditionIds = source.ConditionIds,
            GiftRewardId = source.GiftRewardId,
            AutoResetClockId = source.AutoResetClockId,
            BuyPriority = source.BuyPriority,
            ActivityConsumeCount = source.ActivityConsumeCount,
            ActivityDiscount = source.ActivityDiscount
        };

        private static Dictionary<uint, ClientShop> LoadShopSnapshot()
        {
            JObject root = JsonSnapshot.LoadObject(ShopSnapshotPath);
            if (!root.HasValues)
            {
                return new Dictionary<uint, ClientShop>();
            }
            Dictionary<uint, ClientShop> shops = new();
            foreach (JProperty shopProperty in root.Properties())
            {
                if (!uint.TryParse(shopProperty.Name, out uint shopId) || shopProperty.Value is not JObject shopObject)
                    continue;

                shops[shopId] = ReadShop(shopObject);
                if (shopObject["AutoResetClockId"] is not null && shopObject["IsResetManualTimes"] is not null)
                    ShopRefreshRules[shopId] = (ReadInt(shopObject, "AutoResetClockId"),
                        ReadBool(shopObject, "IsResetManualTimes"));
            }

            return shops;
        }

        private static ClientShop ReadShop(JObject data)
        {
            ClientShop shop = new()
            {
                Id = ReadUInt(data, "Id"),
                Name = ReadString(data, "Name"),
                RefreshTime = ReadInt(data, "RefreshTime"),
                ClosedTime = ReadInt(data, "ClosedTime"),
                ManualRefreshTimes = ReadInt(data, "ManualRefreshTimes"),
                ManualResetTimesLimit = ReadInt(data, "ManualResetTimesLimit"),
                RefreshCostId = ReadInt(data, "RefreshCostId"),
                RefreshCostCount = ReadInt(data, "RefreshCostCount"),
                TotalBuyTimes = ReadInt(data, "TotalBuyTimes"),
                BuyTimesLimit = ReadInt(data, "BuyTimesLimit"),
                RefreshTips = ReadDynamic(data["RefreshTips"])
            };

            shop.ShowIds.AddRange(ReadIntList(data["ShowIds"]));
            shop.ScreenGroupList.AddRange(ReadIntList(data["ScreenGroupList"]));
            foreach (int conditionId in ReadIntList(data["ConditionIds"]))
            {
                shop.ConditionIds.Add(conditionId);
            }

            if (data["GoodsList"] is JArray goodsList)
            {
                foreach (JToken goodsToken in goodsList)
                {
                    if (goodsToken is JObject goodsObject)
                    {
                        shop.GoodsList.Add(ReadGoods(goodsObject));
                    }
                }
            }

            return shop;
        }

        private static ClientShopGoods ReadGoods(JObject data)
        {
            ClientShopGoods goods = new()
            {
                Id = ReadUInt(data, "Id"),
                Priority = ReadUInt(data, "Priority"),
                RewardGoods = ReadGoodsReward((JObject)data["RewardGoods"]!),
                TotalBuyTimes = ReadInt(data, "TotalBuyTimes"),
                BuyTimesLimit = ReadInt(data, "BuyTimesLimit"),
                OnSales = ReadDynamic(data["OnSales"]),
                OnSaleTime = ReadInt(data, "OnSaleTime"),
                SelloutTime = ReadInt(data, "SelloutTime"),
                RefreshTime = ReadInt(data, "RefreshTime"),
                Tags = ReadInt(data, "Tags"),
                PayKeySuffix = ReadDynamic(data["PayKeySuffix"]),
                GiftRewardId = ReadInt(data, "GiftRewardId"),
                AutoResetClockId = ReadInt(data, "AutoResetClockId"),
                BuyPriority = ReadInt(data, "BuyPriority"),
                ActivityConsumeCount = ReadInt(data, "ActivityConsumeCount"),
                ActivityDiscount = ReadInt(data, "ActivityDiscount")
            };
            if (ReadBool(data, "IsResetWhenShopReset"))
                ShopResetGoods.Add(goods.Id);

            if (data["ConsumeList"] is JArray consumeList)
            {
                foreach (JToken consumeToken in consumeList)
                {
                    if (consumeToken is JObject consumeObject)
                    {
                        goods.ConsumeList.Add(new ClientShopConsume
                        {
                            Id = ReadInt(consumeObject, "Id"),
                            Count = ReadUInt(consumeObject, "Count")
                        });
                    }
                }
            }

            foreach (int conditionId in ReadIntList(data["ConditionIds"]))
            {
                goods.ConditionIds.Add(conditionId);
            }

            return goods;
        }

        private static ClientShopRewardGoods ReadGoodsReward(JObject data)
        {
            return new ClientShopRewardGoods
            {
                RewardType = ReadInt(data, "RewardType"),
                TemplateId = ReadUInt(data, "TemplateId"),
                Count = ReadInt(data, "Count"),
                Level = ReadInt(data, "Level"),
                Quality = ReadInt(data, "Quality"),
                Grade = ReadInt(data, "Grade"),
                Breakthrough = ReadInt(data, "Breakthrough"),
                ConvertFrom = ReadInt(data, "ConvertFrom"),
                IsGift = ReadBool(data, "IsGift"),
                RewardMulti = ReadInt(data, "RewardMulti"),
                Id = ReadInt(data, "Id")
            };
        }

        private static bool ReconcileShopResetPeriods(Player player, IEnumerable<ClientShopGoods> encounteredGoods)
        {
            bool changed = false;
            foreach (int clockId in encounteredGoods.Select(goods => goods.AutoResetClockId).Where(clockId => clockId > 0).Distinct())
            {
                if (!TryGetAlarmWindow(clockId, DateTimeOffset.UtcNow, out long period, out _))
                    continue;

                player.ShopResetPeriods ??= new();
                if (!player.ShopResetPeriods.TryGetValue(clockId, out long storedPeriod))
                {
                    player.ShopResetPeriods[clockId] = period;
                    changed = true;
                    continue;
                }

                if (storedPeriod >= period)
                    continue;

                player.ShopResetPeriods[clockId] = period;
                if (player.ShopBuyTimes is not null)
                {
                    foreach (uint goodsId in RetailShopSnapshot.Value.Values
                                 .SelectMany(shop => shop.GoodsList)
                                 .Where(goods => goods.AutoResetClockId == clockId)
                                 .Select(goods => goods.Id))
                    {
                        changed |= player.ShopBuyTimes.Remove(goodsId);
                    }
                }
                changed = true;
            }

            return changed;
        }

        private static bool TryGetAlarmWindow(int clockId, DateTimeOffset now, out long period, out long next)
        {
            period = next = 0;
            if (!AlarmClocks.Value.TryGetValue(clockId, out AlarmClockTable? clock)
                || clock.AlarmCycle <= 0
                || !HasValidFilters(clock))
            {
                return false;
            }

            long cycle = clock.AlarmCycle;
            long epoch = clock.EpochTime.GetValueOrDefault();
            long current = now.ToUnixTimeSeconds();
            long candidate = epoch + ((current - epoch) / cycle) * cycle;
            while (!MatchesFilters(clock, candidate))
                candidate -= cycle;
            period = candidate;

            candidate += cycle;
            while (!MatchesFilters(clock, candidate))
                candidate += cycle;
            next = candidate;
            return true;
        }

        private static bool HasValidFilters(AlarmClockTable clock)
        {
            return clock.DayOfWeek.All(day => day is >= 1 and <= 7)
                && clock.DayOfMonth.All(day => day is >= 1 and <= 31);
        }

        private static bool MatchesFilters(AlarmClockTable clock, long timestamp)
        {
            DateTimeOffset date = DateTimeOffset.FromUnixTimeSeconds(timestamp);
            int weekday = date.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)date.DayOfWeek;
            return (clock.DayOfWeek.Count == 0 || clock.DayOfWeek.Contains(weekday))
                && (clock.DayOfMonth.Count == 0 || clock.DayOfMonth.Contains(date.Day));
        }

        private static ClientShopGoods? FindShopGoods(uint shopId, uint goodsId)
        {
            return ShopCatalog(shopId)?.GoodsList.FirstOrDefault(goods => goods.Id == goodsId);
        }

        private static bool OwnsProcurementGoods(Guild guild, int itemId)
        {
            GuildGoodsTable row = TableReaderV2.Parse<GuildGoodsTable>().Single(row => row.Id == itemId);
            return (row.Type == 1 ? guild.DormThemes : guild.DormBgms).Contains(row.TargetId);
        }

        private static void BuyTheatre6Goods(Session session, Packet.Request packet)
        {
            if (session.player.Theatre6.PendingMutation is null)
                TaskModule.EnsureMissionResets(session);
            Theatre6Module.Handle<BuyRequest, BuyResponse>(session, packet, (mutation, request, response) =>
            {
                int availability = ShopInfoCode(session, request.ShopId);
                if (availability != 0)
                    throw new ServerCodeException("Theatre6 reward shop is closed.", availability);
                ClientShop? shop = ShopCatalog(request.ShopId);
                ClientShopGoods? goods = FindShopGoods(request.ShopId, request.GoodsId);
                if (shop is null || goods is null
                    || shop.GoodsList.Any(entry => entry.AutoResetClockId != 0)
                    || shop.ConditionIds.Any(id => !Theatre6Module.HasCondition(mutation.Player, id))
                    || goods.ConditionIds.Any(id => !Theatre6Module.HasCondition(mutation.Player, id))
                    || !TryPreparePurchase(session, goods, request.Count, out RewardGoods reward))
                    throw new ServerCodeException("Theatre6 catalog or purchase is unavailable.", 1);
                int previous = mutation.GetShopBuyTimes(goods.Id);
                if (goods.BuyTimesLimit > 0 && (long)previous + request.Count > goods.BuyTimesLimit
                    || shop.BuyTimesLimit > 0
                        && shop.GoodsList.Sum(entry => (long)mutation.GetShopBuyTimes(entry.Id)) + request.Count > shop.BuyTimesLimit)
                    throw new ServerCodeException("Theatre6 purchase limit reached.", 1);
                foreach (ClientShopConsume consume in goods.ConsumeList)
                    mutation.Cost(consume.Id, checked((int)((long)consume.Count * request.Count)));
                mutation.GrantGoods([new AscNet.Table.V2.share.reward.RewardGoodsTable
                {
                    TemplateId = reward.TemplateId, Count = reward.Count, Params = [reward.Level]
                }]);
                mutation.RecordShopPurchase(goods.Id, request.Count);
                TaskModule.RecordTableDrivenProgress(session,
                    goods.ConsumeList.Select(consume => (11202, (int?)consume.Id, checked((int)((long)consume.Count * request.Count))))
                        .Append((20201, (int?)checked((int)request.ShopId), request.Count)), theatre6: mutation);
                response.GoodList.Add(reward);
            }, static (response, code) => response.Code = code);
        }

        private static void BuyTheatre5Goods(Session session, Packet.Request packet)
        {
            if (session.player.Theatre5.PendingMutation is null)
                TaskModule.EnsureMissionResets(session);
            Theatre5Module.Handle<BuyRequest, BuyResponse>(session, packet, (mutation, request, response) =>
            {
                Theatre5Module.EnsureAvailable(session);
                ClientShop? shop = ShopCatalog(request.ShopId);
                ClientShopGoods? goods = FindShopGoods(request.ShopId, request.GoodsId);
                if (shop is null || goods is null
                    || shop.GoodsList.Any(entry => entry.AutoResetClockId != 0)
                    || shop.ConditionIds.Any(id => !Theatre5Module.IsConditionMet(session, id, mutation.State))
                    || goods.ConditionIds.Any(id => !Theatre5Module.IsConditionMet(session, id, mutation.State))
                    || !TryPreparePurchase(session, goods, request.Count, out RewardGoods reward))
                    throw new ServerCodeException("Theatre5 catalog or purchase is unavailable.", 1);
                int previous = mutation.GetShopBuyTimes(goods.Id);
                if (goods.BuyTimesLimit > 0 && (long)previous + request.Count > goods.BuyTimesLimit
                    || shop.BuyTimesLimit > 0
                        && shop.GoodsList.Sum(entry => (long)mutation.GetShopBuyTimes(entry.Id)) + request.Count > shop.BuyTimesLimit)
                    throw new ServerCodeException("Theatre5 purchase limit reached.", 1);
                foreach (ClientShopConsume consume in goods.ConsumeList)
                    mutation.Cost(consume.Id, checked((int)((long)consume.Count * request.Count)));
                mutation.Grant(new RewardGrant(mutation.NextClaimKey(),
                    [new AscNet.Table.V2.share.reward.RewardGoodsTable
                    {
                        TemplateId = reward.TemplateId, Count = reward.Count, Params = [reward.Level]
                    }]));
                mutation.RecordShopPurchase(goods.Id, request.Count);
                TaskModule.RecordTableDrivenProgress(session,
                    goods.ConsumeList.Select(consume => (11202, (int?)consume.Id, checked((int)((long)consume.Count * request.Count))))
                        .Append((20201, (int?)checked((int)request.ShopId), request.Count)), theatre5: mutation);
                response.GoodList.Add(reward);
            }, static (response, code) => response.Code = code, afterCommit: TaskModule.SendTaskSync);
        }

        private static void BuyTheatreGoods(Session session, Packet.Request packet)
        {
            if (session.player.Theatre.PendingMutation is null)
                TaskModule.EnsureMissionResets(session);
            TheatreModule.Handle<BuyRequest, BuyResponse>(session, packet, (mutation, request, response) =>
            {
                ClientShop? shop = ShopCatalog(request.ShopId);
                ClientShopGoods? goods = FindShopGoods(request.ShopId, request.GoodsId);
                if (shop is null || goods is null || goods.AutoResetClockId != 0
                    || shop.ConditionIds.Any(id => !TheatreModule.IsConditionSatisfied(mutation, id))
                    || goods.ConditionIds.Any(id => !TheatreModule.IsConditionSatisfied(mutation, id))
                    || !TryPreparePurchase(session, goods, request.Count, out RewardGoods reward))
                    throw new AscNet.Common.ServerCodeException("Original Theatre purchase is unavailable.", 1);
                int previous = mutation.GetShopBuyTimes(goods.Id);
                if (goods.BuyTimesLimit > 0 && (long)previous + request.Count > goods.BuyTimesLimit)
                    throw new AscNet.Common.ServerCodeException("Original Theatre purchase limit reached.", 1);
                foreach (ClientShopConsume consume in goods.ConsumeList)
                    mutation.Cost(consume.Id, checked((int)((long)consume.Count * request.Count)), 1);
                mutation.Grant(new RewardGrant($"theatre-shop:{request.ShopId}:{goods.Id}:{previous}",
                    [new AscNet.Table.V2.share.reward.RewardGoodsTable
                    {
                        TemplateId = reward.TemplateId, Count = reward.Count, Params = [reward.Level]
                    }], EventCause: TheatreModule.GetCommonShopEventCause(request.ShopId)));
                mutation.RecordShopPurchase(goods.Id, request.Count);
                TaskModule.RecordTableDrivenProgress(session,
                    goods.ConsumeList.Select(consume => (11202, (int?)consume.Id, checked((int)((long)consume.Count * request.Count))))
                        .Append((20201, (int?)checked((int)request.ShopId), request.Count)), theatre: mutation);
                response.GoodList.Add(reward);
            }, static (response, code) => response.Code = code, afterCommit: TaskModule.SendTaskSync);
        }

        private static void BuyGuildGoods(Session session, Packet.Request packet)
        {
            GuildModule.Handle<BuyRequest, BuyResponse>(session, packet, (mutation, request, response) =>
            {
                long uid = session.player.PlayerData.Id;
                GuildModule.PrepareEconomy(mutation);
                bool isProcurement = IsGuildProcurementShop(request.ShopId);
                if (isProcurement && GuildModule.Rank(mutation.Guild, uid) is not (1 or 2))
                    throw new AscNet.Common.ServerCodeException("Insufficient guild purchase authority.", 20063224);
                ClientShop shop = ShopCatalog(request.ShopId)
                    ?? throw new AscNet.Common.ServerCodeException("Guild shop is not configured.", 20030008);
                ClientShopGoods goods = shop.GoodsList.FirstOrDefault(entry => entry.Id == request.GoodsId)
                    ?? throw new AscNet.Common.ServerCodeException("Guild shop offer is not configured.", 20030008);
                if (request.Count <= 0 || goods.RewardGoods.Count <= 0)
                    throw new AscNet.Common.ServerCodeException("Invalid purchase count.", 20030016);
                GuildPlayerState state = mutation.Player(uid);
                if (TryGetAlarmWindow(goods.AutoResetClockId, DateTimeOffset.UtcNow, out long period, out _)
                    && state.GuildShopResetPeriods.GetValueOrDefault(goods.AutoResetClockId) != period)
                {
                    foreach (ClientShopGoods entry in RetailShopSnapshot.Value.Values.SelectMany(shop => shop.GoodsList)
                        .Where(entry => entry.AutoResetClockId == goods.AutoResetClockId))
                        state.GuildShopBuyTimes[checked((int)entry.Id)] = 0;
                    state.GuildShopResetPeriods[goods.AutoResetClockId] = period;
                }
                int previous = state.GuildShopBuyTimes.GetValueOrDefault(checked((int)goods.Id),
                    session.player.ShopBuyTimes?.GetValueOrDefault(goods.Id) ?? 0);
                if (isProcurement)
                    previous = OwnsProcurementGoods(mutation.Guild, checked((int)goods.RewardGoods.TemplateId)) ? 1 : 0;
                if (previous < 0 || request.Count > int.MaxValue - previous
                    || (goods.BuyTimesLimit > 0 && (long)previous + request.Count > goods.BuyTimesLimit))
                    throw new AscNet.Common.ServerCodeException("Purchase limit reached.", 20030012);
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (goods.OnSaleTime > now || goods.SelloutTime > 0 && now >= goods.SelloutTime)
                    throw new AscNet.Common.ServerCodeException("Product is no longer sold.", 20030015);
                foreach (int condition in shop.ConditionIds.Concat(goods.ConditionIds))
                    if (!IsShopConditionSatisfied(session, condition, mutation.Guild))
                        throw new AscNet.Common.ServerCodeException("Purchase condition is not satisfied.", 20063229);
                foreach (ClientShopConsume consume in goods.ConsumeList)
                {
                    int count = checked((int)((long)consume.Count * request.Count));
                    if (consume.Id <= 0 || count <= 0)
                        throw new AscNet.Common.ServerCodeException("Invalid purchase currency.", 20063357);
                    TaskModule.RecordTableDrivenProgress(mutation, 11202, count, consume.Id);
                    GuildModule.AddEconomyCost(mutation, uid, consume.Id, count);
                }
                RewardGoods reward = ToRewardGoods(goods.RewardGoods, request.Count);
                mutation.AddRewardGrant(uid, $"guild-shop:{mutation.Guild.Id}:{request.GoodsId}:{goods.AutoResetClockId}:{state.GuildShopResetPeriods.GetValueOrDefault(goods.AutoResetClockId)}:{previous}",
                    [new AscNet.Table.V2.share.reward.RewardGoodsTable
                    {
                        TemplateId = reward.TemplateId, Count = reward.Count, Params = [reward.Level]
                    }]);
                state.GuildShopBuyTimes[checked((int)goods.Id)] = checked(previous + request.Count);
                TaskModule.RecordTableDrivenProgress(mutation, 20201, request.Count, checked((int)request.ShopId));
                response.GoodList.Add(reward);
            }, membershipCode: 20063228, fallbackCode: 20063229);
        }

        private static readonly Lazy<Dictionary<int, ShopConditionTable>> ShopConditions = new(() =>
            TableReaderV2.Parse<ShopConditionTable>().ToDictionary(row => row.Id));

        private static readonly Lazy<Dictionary<int, GachaRewardTable[]>> GachaRareRewards = new(() =>
        {
            ILookup<int, GachaRewardTable> rewardsByGroup = TableReaderV2.Parse<GachaRewardTable>().ToLookup(row => row.GroupId);
            return TableReaderV2.Parse<GachaTable>().ToDictionary(
                gacha => gacha.Id,
                gacha => gacha.GroupId.SelectMany(groupId => rewardsByGroup[groupId])
                    .Where(reward => reward.Rare == 1 && reward.RewardType != 1)
                    .ToArray());
        });

        private static bool IsGachaRareSoldOut(Player player, int gachaId)
        {
            if (!GachaRareRewards.Value.TryGetValue(gachaId, out GachaRewardTable[]? rareRewards) || rareRewards.Length == 0)
                return false;
            GachaStateInfo? state = player.Gacha?.Infos.FirstOrDefault(info => info.Id == gachaId);
            if (state is null)
                return false;
            foreach (GachaRewardTable reward in rareRewards)
            {
                if (state.RewardTimes.GetValueOrDefault(reward.Id) < reward.UsableTimes)
                    return false;
            }
            return true;
        }

        private static bool IsShopConditionSatisfied(Session session, int conditionId, Guild? guild = null) =>
            IsShopConditionSatisfied(session, conditionId, new HashSet<int>(), guild);

        private static bool IsShopConditionSatisfied(Session session, int conditionId, HashSet<int> visiting, Guild? guild = null)
        {
            if (conditionId <= 0)
                return true;
            if (!ShopConditions.Value.TryGetValue(conditionId, out ShopConditionTable? condition) || !visiting.Add(conditionId))
                return false;
            try
            {
                if (!string.IsNullOrWhiteSpace(condition.Formula))
                {
                    bool any = condition.Formula.Contains('|');
                    if (any && condition.Formula.Contains('&'))
                        return false;
                    string[] terms = condition.Formula.Split(any ? '|' : '&', StringSplitOptions.RemoveEmptyEntries);
                    bool Evaluate(string term) => int.TryParse(term.Trim(), out int child)
                        && IsShopConditionSatisfied(session, child, visiting, guild);
                    return terms.Length > 0 && (any ? terms.Any(Evaluate) : terms.All(Evaluate));
                }

                if (condition.Params.Count == 0)
                    return false;

                return condition.Type switch
                {
                    10101 => condition.Params.All(value => session.player.PlayerData.Level >= value),
                    10102 => condition.Params.All(value => session.character.Characters.Any(c => c.Id == (uint)value)),
                    10105 => condition.Params.All(value =>
                        session.stage?.Stages.TryGetValue((uint)value, out StageDatum? stage) == true && stage.Passed),
                    10142 => condition.Params.All(value =>
                        session.character.Partners?.Any(p => p.TemplateId == value) == true),
                    10151 when condition.Params.Count >= 2 =>
                        (session.player.Dorm?.Characters.Any(c => c.CharacterId == condition.Params[0]) == true)
                            == (condition.Params[1] > 0),
                    10330 => IsGachaRareSoldOut(session.player, condition.Params[0]),
                    11105 => !(session.character.Fashions?.Any(f => f.Id == condition.Params[0]) == true),
                    11107 when condition.Params.Count >= 2 =>
                        session.character.Characters.Count(c =>
                            c.Quality >= condition.Params[1]
                            && (condition.Params.Count < 3
                                || CharacterInitialQuality.Value.GetValueOrDefault((int)c.Id) >= condition.Params[2]))
                            >= Math.Max(1, condition.Params[0]),
                    11113 => !(session.character.WeaponFashions?.Any(f => f.Id == condition.Params[0]) == true),
                    11121 => !session.inventory.Items.Any(item => item.Id == condition.Params[0] && item.Count > 0),
                    16100 => (guild ?? GuildModule.FindMembership(session.player.PlayerData.Id)) is { } memberGuild
                        && memberGuild.Level >= condition.Params[0],
                    17000 => TheatreModule.IsConditionSatisfied(session, conditionId),
                    20115 => session.character.Characters.Any(c => c.Level >= condition.Params[0]),
                    23001 => ActivityScheduleService.IsOpen(condition.Params[0], DateTimeOffset.UtcNow),
                    _ => false
                };
            }
            finally
            {
                visiting.Remove(conditionId);
            }
        }

        private static bool TryPreparePurchase(
            Session session,
            ClientShopGoods goods,
            int count,
            out RewardGoods rewardGoods)
        {
            rewardGoods = null!;
            if (count <= 0 || goods.RewardGoods.Count <= 0)
                return false;

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (goods.OnSaleTime > now || (goods.SelloutTime > 0 && now >= goods.SelloutTime))
                return false;

            session.player.ShopBuyTimes ??= new();
            int previousBuyTimes = session.player.ShopBuyTimes.GetValueOrDefault(goods.Id);
            if (previousBuyTimes < 0 || count > int.MaxValue - previousBuyTimes)
                return false;
            if (goods.BuyTimesLimit > 0
                && (long)previousBuyTimes + count > goods.BuyTimesLimit)
            {
                return false;
            }

            if (!Enum.IsDefined(typeof(RewardType), goods.RewardGoods.RewardType))
                return false;
            RewardType rewardType = (RewardType)goods.RewardGoods.RewardType;
            if (rewardType == RewardType.Item)
            {
                int rewardItemId = (int)goods.RewardGoods.TemplateId;
                if (!Inventory.IsValidClientItemId(rewardItemId))
                    return false;

                ItemTable? rewardItem = TableReaderV2.Parse<ItemTable>().Find(item => item.Id == rewardItemId);
                if (rewardItem?.ItemType == (int)ItemType.WeaponFashion
                    && !RewardHandler.TryResolveWeaponFashionReward(rewardItemId, out _))
                {
                    return false;
                }
            }
            else if (rewardType == RewardType.Furniture
                && ((long)goods.RewardGoods.Count * count > int.MaxValue
                    || !DormModule.CanGrantFurnitureReward(
                        session.player.Dorm,
                        (int)goods.RewardGoods.TemplateId,
                        goods.RewardGoods.Count * count)))
            {
                return false;
            }

            foreach (ClientShopConsume consume in goods.ConsumeList.GroupBy(c => Inventory.IsBlackCard(c.Id) ? Inventory.FreeGem : c.Id)
                .Select(g => new ClientShopConsume { Id = g.Key, Count = checked((uint)g.Sum(c => (long)c.Count)) }))
            {
                long totalCost = (long)consume.Count * count;
                long available = session.inventory.SpendableCount(consume.Id);
                if (consume.Id <= 0
                    || totalCost <= 0
                    || totalCost > int.MaxValue
                    || !Inventory.IsValidClientItemId(consume.Id)
                    || available < totalCost)
                {
                    return false;
                }
            }

            try
            {
                rewardGoods = ToRewardGoods(goods.RewardGoods, count);
                return rewardGoods.Count > 0;
            }
            catch (OverflowException)
            {
                return false;
            }
        }

        private static RewardGoods ToRewardGoods(ClientShopRewardGoods reward, int countMultiplier)
        {
            return new RewardGoods
            {
                RewardType = reward.RewardType,
                TemplateId = (int)reward.TemplateId,
                Count = checked(reward.Count * countMultiplier),
                Level = reward.Level,
                Quality = reward.Quality,
                Grade = reward.Grade,
                Breakthrough = reward.Breakthrough,
                ConvertFrom = reward.ConvertFrom,
                Id = reward.Id,
                IsGift = reward.IsGift,
                RewardMulti = reward.RewardMulti
            };
        }

        private static List<(int ConditionType, int? Parameter, int Amount)> ApplyShopCosts(Session session, ClientShopGoods goods, int count)
        {
            NotifyItemDataList notifyItemDataList = new();
            List<(int ConditionType, int? Parameter, int Amount)> progress = new(goods.ConsumeList.Count + 1);
            foreach (ClientShopConsume consume in goods.ConsumeList)
            {
                int totalCost = checked((int)((long)consume.Count * count));
                notifyItemDataList.ItemDataList.AddRange(session.inventory.Spend(consume.Id, totalCost));
                progress.Add((11202, consume.Id, totalCost));
            }

            if (notifyItemDataList.ItemDataList.Count > 0)
            {
                session.SendPush(notifyItemDataList);
            }
            return progress;
        }

        private static RewardApplicationResult? ApplyShopReward(Session session, RewardGoods reward)
        {
            if (!Enum.IsDefined(typeof(RewardType), reward.RewardType))
                return null;

            return RewardHandler.ApplyRewards(new[]
            {
                new Reward
                {
                    Type = (RewardType)reward.RewardType,
                    Id = reward.TemplateId,
                    Count = reward.Count,
                    Level = reward.Level
                }
            }, session);
        }

        private static int ReadInt(JObject data, string name)
        {
            return ReadInt(data[name]);
        }

        private static int ReadInt(JToken? token)
        {
            if (token is null || token.Type == JTokenType.Null)
                return 0;

            return token.Value<int>();
        }

        private static uint ReadUInt(JObject data, string name)
        {
            if (data[name] is null || data[name]!.Type == JTokenType.Null)
                return 0;

            return data[name]!.Value<uint>();
        }

        private static bool ReadBool(JObject data, string name)
        {
            return data[name]?.Value<bool>() ?? false;
        }

        private static string ReadString(JObject data, string name)
        {
            return data[name]?.Value<string>() ?? string.Empty;
        }

        private static List<int> ReadIntList(JToken? token)
        {
            if (token is not JArray array)
                return [];

            return array.Select(value => value.Value<int>()).ToList();
        }

        private static dynamic? ReadDynamic(JToken? token)
        {
            if (token is null || token.Type == JTokenType.Null)
                return null;

            return token.Type switch
            {
                JTokenType.Object => ReadDynamicDictionary((JObject)token),
                JTokenType.Array => ((JArray)token).Select(ReadDynamic).ToList(),
                JTokenType.Boolean => token.Value<bool>(),
                JTokenType.Integer => token.Value<int>(),
                JTokenType.Float => token.Value<double>(),
                JTokenType.String => token.Value<string>(),
                _ => null
            };
        }

        private static Dictionary<dynamic, dynamic> ReadDynamicDictionary(JObject data)
        {
            Dictionary<dynamic, dynamic> result = new();
            foreach (JProperty property in data.Properties())
            {
                dynamic key = int.TryParse(property.Name, out int numericKey)
                    ? numericKey
                    : property.Name;
                result[key] = ReadDynamic(property.Value);
            }

            return result;
        }
    }
}
