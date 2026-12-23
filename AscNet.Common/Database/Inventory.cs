using System.Collections.Concurrent;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.Table.V2.share.item;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using Newtonsoft.Json;

namespace AscNet.Common.Database
{
    #pragma warning disable CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider declaring as nullable.
    public partial class Inventory
    {
        public const long GlobalItemMaxCount = 999;
        public const long MoneyItemMaxCount = 999_999_999;

        #region CommonItems
        public const int Coin = 1;
        public const int PaidGem = 2;
        public const int FreeGem = 3;
        public const int ActionPoint = 4;
        public const int HongKa = 5;
        public const int TeamExp = 7;
        public const int AndroidHongKa = 8;
        public const int IosHongKa = 10;
        public const int SkillPoint = 12;
        public const int DailyActiveness = 13;
        public const int WeeklyActiveness = 14;
        public const int HostelElectric = 15;
        public const int HostelMat = 16;
        public const int OnlineBossTicket = 17;
        public const int BountyTaskExp = 18;
        public const int DormCoin = 30;
        public const int FurnitureCoin = 31;
        public const int AClassInverMaterial = 34;
        public const int SClassInverMaterial = 35;
        public const int DormEnterIcon = 36;
        public const int SRankUniframeMaterial = 48;
        public const int BaseEquipCoin = 300;
        public const int InfestorActionPoint = 50;
        public const int InfestorMoney = 51;
        public const int PokemonLevelUpItem = 56;
        public const int PokemonStarUpItem = 57;
        public const int PokemonLowStarUpItem = 58;
        public const int PassportExp = 60;
        #endregion

        public static IMongoCollection<Inventory> collection = Common.db.GetCollection<Inventory>("inventory");
        // BigWorldItem rows are delivered through the main item channel (XBigWorldServiceAgency:OnInitItemData/IsDlcItem).
        // XItemManager.InitItemRecycle indexes Items[id], which only holds Item.tab entries (not BigWorldItem.tab).
        private static readonly Lazy<HashSet<int>> ClientItemTableIds = new(() =>
            TableReaderV2.Parse<ItemTable>().Select(item => item.Id).ToHashSet());
        private static readonly Lazy<HashSet<int>> ClientItemIds = new(() =>
            ClientItemTableIds.Value
                .Concat(TableReaderV2.Parse<AscNet.Table.V2.share.bigworld.common.item.BigWorldItemTable>().Select(item => item.Id))
                .ToHashSet());
        private static readonly ConcurrentDictionary<string, HashSet<int>?> RegionItemTableIds = new(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, HashSet<int>?> RegionItemIds = new(StringComparer.Ordinal);

        private static HashSet<int> ResolveItemTableIds(string? region)
        {
            if (string.IsNullOrEmpty(region))
                return ClientItemTableIds.Value;
            return RegionItemTableIds.GetOrAdd(region, static key =>
            {
                List<ItemTable> own = TableReaderV2.Parse<ItemTable>(key);
                return ReferenceEquals(own, TableReaderV2.Parse<ItemTable>())
                    ? null
                    : own.Select(item => item.Id).ToHashSet();
            }) ?? ClientItemTableIds.Value;
        }

        private static HashSet<int> ResolveItemIds(string? region)
        {
            if (string.IsNullOrEmpty(region))
                return ClientItemIds.Value;
            return RegionItemIds.GetOrAdd(region, static key =>
            {
                List<ItemTable> ownItems = TableReaderV2.Parse<ItemTable>(key);
                List<AscNet.Table.V2.share.bigworld.common.item.BigWorldItemTable> ownBigWorld =
                    TableReaderV2.Parse<AscNet.Table.V2.share.bigworld.common.item.BigWorldItemTable>(key);
                if (ReferenceEquals(ownItems, TableReaderV2.Parse<ItemTable>())
                    && ReferenceEquals(ownBigWorld, TableReaderV2.Parse<AscNet.Table.V2.share.bigworld.common.item.BigWorldItemTable>()))
                    return null;
                HashSet<int> ids = ownItems.Select(item => item.Id).ToHashSet();
                ids.UnionWith(ownBigWorld.Select(item => item.Id));
                return ids;
            }) ?? ClientItemIds.Value;
        }

        public static bool IsValidClientItemId(int itemId) => IsValidClientItemId(itemId, null);

        public static bool IsValidClientItemId(int itemId, string? region)
        {
            return itemId > 0 && ResolveItemIds(region).Contains(itemId);
        }

        public static bool IsValidClientItemTableId(int itemId, string? region)
        {
            return itemId > 0 && ResolveItemTableIds(region).Contains(itemId);
        }

        public static List<Item> FilterClientItems(IEnumerable<Item> items) => FilterClientItems(items, null);

        public static List<Item> FilterClientItems(IEnumerable<Item> items, string? region)
        {
            HashSet<int> validIds = ResolveItemIds(region);
            if (items is List<Item> list)
            {
                List<Item> filtered = new(list.Count);
                for (int i = 0; i < list.Count; i++)
                {
                    Item item = list[i];
                    if (item.Id > 0 && validIds.Contains(item.Id))
                        filtered.Add(item);
                }
                return filtered;
            }
            return items.Where(item => item.Id > 0 && validIds.Contains(item.Id)).ToList();
        }

        // Source ItemCombine: one client-visible balance across physical family members.
        // AscNet policy: spend lower-priority (earned) stacks first, then by ascending Id.
        private static readonly Lazy<Dictionary<int, int[]>> CombinedSpendOrder = new(() =>
        {
            List<ItemCombineTable> rows = TableReaderV2.Parse<ItemCombineTable>();
            return rows.GroupBy(row => row.GroupId)
                .SelectMany(group => group.Select(row => (row.ItemId, Ids: group
                    .OrderBy(member => member.Priority).ThenBy(member => member.ItemId)
                    .Select(member => member.ItemId).ToArray())))
                .ToDictionary(pair => pair.ItemId, pair => pair.Ids);
        });

        private static readonly Lazy<List<ItemConfig>> DefaultItemsCache = new(() =>
        {
            string path = JsonSnapshot.ResolvePath("Configs/default_items.json");
            return File.Exists(path)
                ? JsonConvert.DeserializeObject<List<ItemConfig>>(File.ReadAllText(path)) ?? []
                : [];
        });

        private static readonly Lazy<Dictionary<int, long>> ItemExpiryFromConfigStartUnix = new(() =>
        {
            Dictionary<int, long> starts = new();
            foreach (ItemTable row in TableReaderV2.Parse<ItemTable>())
            {
                if (row.Duration is > 0 && row.TimelinessType == 1
                    && !string.IsNullOrEmpty(row.StartTime)
                    && DateTimeOffset.TryParseExact(row.StartTime, "yyyy/M/d H:mm",
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                        out DateTimeOffset parsed))
                {
                    starts[row.Id] = parsed.ToUnixTimeSeconds();
                }
            }
            return starts;
        });

        // Fast O(1) item-slot lookup cache keyed to List<Item>._version via zero-alloc .NET 8 UnsafeAccessor,
        // automatically invalidating on any external Add/Remove/Clear/Sort/indexer replacement (even same-count).
        [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "_version")]
        private static extern ref int GetListVersion(List<Item> list);

        [BsonIgnore]
        private Dictionary<int, int>? _itemIndex;
        [BsonIgnore]
        private List<Item>? _itemIndexSource;
        [BsonIgnore]
        private int _itemIndexVersion = -1;
        [BsonIgnore]
        private bool _itemIndexHasDuplicates;

        public void InvalidateItemIndex()
        {
            _itemIndexVersion = -1;
        }

        private void EnsureItemIndex()
        {
            List<Item> list = Items;
            int version = GetListVersion(list);
            if (_itemIndex is not null && ReferenceEquals(_itemIndexSource, list) && _itemIndexVersion == version)
                return;

            Dictionary<int, int> dict = _itemIndex ?? new Dictionary<int, int>(list.Count + 16);
            dict.Clear();
            bool dupes = false;
            for (int i = 0; i < list.Count; i++)
            {
                if (!dict.TryAdd(list[i].Id, i))
                    dupes = true;
            }
            _itemIndex = dict;
            _itemIndexSource = list;
            _itemIndexVersion = version;
            _itemIndexHasDuplicates = dupes;
        }

        private Item? FindFirstItem(int itemId)
        {
            EnsureItemIndex();
            List<Item> list = Items;
            if (_itemIndex!.TryGetValue(itemId, out int idx))
            {
                if ((uint)idx < (uint)list.Count && list[idx].Id == itemId)
                    return list[idx];
                // Cached slot no longer holds itemId (e.g. direct mutation without changing List._version); rebuild once.
                _itemIndexVersion = -1;
                EnsureItemIndex();
                if (_itemIndex.TryGetValue(itemId, out idx) && (uint)idx < (uint)list.Count && list[idx].Id == itemId)
                    return list[idx];
            }
            return null;
        }

        public static IReadOnlyList<int> CombinedItemIds(int itemId) =>
            CombinedSpendOrder.Value.TryGetValue(itemId, out int[]? ids) ? ids : [itemId];

        public long CombinedCount(int itemId, DateTimeOffset now)
        {
            if (!CombinedSpendOrder.Value.TryGetValue(itemId, out int[]? ids))
                return UsableCount(itemId, now);

            long sum = 0;
            for (int i = 0; i < ids.Length; i++)
                sum += UsableCount(ids[i], now);
            return sum;
        }

        /// <summary>Physical debits covering <paramref name="cost"/> of <paramref name="itemId"/>'s combined
        /// balance at <paramref name="now"/>; null when invalid or insufficient. Callers apply each debit
        /// and record per-Id progress.</summary>
        public List<(int ItemId, int Count)>? PlanCombinedCost(int itemId, long cost, DateTimeOffset now)
        {
            if (cost <= 0 || cost > int.MaxValue || !IsValidClientItemId(itemId)) return null;
            if (!CombinedSpendOrder.Value.TryGetValue(itemId, out int[]? ids))
            {
                return UsableCount(itemId, now) >= cost ? [(itemId, (int)cost)] : null;
            }
            List<(int ItemId, int Count)> plan = [];
            long remaining = cost;
            for (int i = 0; i < ids.Length; i++)
            {
                int id = ids[i];
                long take = Math.Min(remaining, UsableCount(id, now));
                if (take <= 0) continue;
                plan.Add((id, (int)take));
                remaining -= take;
                if (remaining == 0) return plan;
            }
            return null;
        }

        private static IReadOnlyDictionary<int, ItemTable> ItemsById =>
            TableReaderV2.GetOrBuildIndex<ItemTable, int>("Id", row => row.Id);

        // Source Item timeliness: FromConfig(1) = StartTime+Duration, AfterGet(2) = CreateTime+Duration,
        // Batch(3) = per-batch RecycleTime in ItemRecycleBatches.
        // StartTime is authored "yyyy/M/d H:mm" read as UTC like other table times.
        private long UsableCount(int id, DateTimeOffset now)
        {
            if (IsBatchTimelinessItem(id))
                return UsableBatchCount(id, now.ToUnixTimeSeconds());

            EnsureItemIndex();
            List<Item> list = Items;
            if (!_itemIndexHasDuplicates)
            {
                if (_itemIndex!.TryGetValue(id, out int idx))
                {
                    if ((uint)idx < (uint)list.Count && list[idx].Id == id)
                    {
                        Item single = list[idx];
                        return IsExpired(single, now) ? 0 : single.Count;
                    }
                    // Cached slot no longer holds id; rebuild once.
                    _itemIndexVersion = -1;
                    EnsureItemIndex();
                    if (!_itemIndexHasDuplicates)
                    {
                        if (_itemIndex!.TryGetValue(id, out idx) && (uint)idx < (uint)list.Count && list[idx].Id == id)
                        {
                            Item single = list[idx];
                            return IsExpired(single, now) ? 0 : single.Count;
                        }
                        return 0;
                    }
                }
                else
                {
                    return 0;
                }
            }

            long total = 0;
            for (int i = 0; i < list.Count; i++)
            {
                Item item = list[i];
                if (item.Id == id && !IsExpired(item, now))
                    total += item.Count;
            }
            return total;
        }

        private static bool IsExpired(Item item, DateTimeOffset now)
        {
            if (!ItemsById.TryGetValue(item.Id, out ItemTable? table) || table.Duration is not > 0)
                return false;
            long? start = table.TimelinessType switch
            {
                1 when ItemExpiryFromConfigStartUnix.Value.TryGetValue(item.Id, out long parsedUnix) => parsedUnix,
                2 => item.CreateTime,
                _ => null,
            };
            return start is long begin && now.ToUnixTimeSeconds() >= begin + table.Duration.Value;
        }


        public static Inventory FromUid(long uid)
        {
            return collection.Find(Builders<Inventory>.Filter.Eq(x => x.Uid, uid)).FirstOrDefault() ?? Create(uid);
        }

        private static Inventory Create(long uid)
        {
            Inventory inventory = new()
            {
                Uid = uid,
                Items = new()
            };

            List<ItemConfig> defaultItems = DefaultItemsCache.Value;
            if (defaultItems.Count > 0)
            {
                long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                inventory.Items.Capacity = defaultItems.Count;
                for (int i = 0; i < defaultItems.Count; i++)
                {
                    ItemConfig item = defaultItems[i];
                    inventory.Items.Add(new Item()
                    {
                        Id = item.Id,
                        Count = item.Count,
                        RefreshTime = nowUnix,
                        CreateTime = nowUnix
                    });
                }
            }

            try
            {
                collection.InsertOne(inventory);
                return inventory;
            }
            catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
                Inventory? existing = collection.Find(x => x.Uid == uid).FirstOrDefault();
                if (existing is not null)
                    return existing;
                throw;
            }
        }

        public Item Do(int itemId, int amount) =>
            DoAt(itemId, amount, DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        public Item DoAt(int itemId, int amount, long nowUnix)
        {
            if (IsBatchTimelinessItem(itemId))
                ReconcileBatchItem(itemId, nowUnix, pruneExpired: true);
            Item? existing = FindFirstItem(itemId);
            long before = existing?.Count ?? 0;
            Item result = ApplyDelta(itemId, amount, existing, nowUnix);
            long appliedDelta = result.Count - before;
            if (appliedDelta != 0 && IsBatchTimelinessItem(itemId))
                ApplyBatchDelta(itemId, appliedDelta, nowUnix);
            if (amount < 0) RecordSpent(itemId, before - result.Count);
            return result;
        }

        private Item ApplyDelta(int itemId, int amount, Item? item, long nowUnix)
        {
            if (!IsValidClientItemId(itemId))
                throw new InvalidDataException($"Cannot mutate unknown client item id {itemId}.");

            ItemsById.TryGetValue(itemId, out ItemTable? itemTable);
            long maxCount = GetMaxCount(itemTable);

            if (item is not null)
            {
                long next = item.Count + amount;
                if (next <= maxCount && next >= 0)
                    item.Count = next;
                else if (next < 0)
                    item.Count = 0;
                else
                    item.Count = maxCount;
                item.RefreshTime = nowUnix;
            }
            else
            {
                item = new Item()
                {
                    Id = itemId,
                    Count = Math.Min(Math.Max(0, amount), maxCount),
                    RefreshTime = nowUnix,
                    CreateTime = nowUnix
                };
                int prevVersion = GetListVersion(Items);
                bool indexWasCurrent = _itemIndex is not null
                    && ReferenceEquals(_itemIndexSource, Items)
                    && _itemIndexVersion == prevVersion;
                int newIdx = Items.Count;
                Items.Add(item);
                if (indexWasCurrent)
                {
                    if (!_itemIndex!.TryAdd(itemId, newIdx))
                        _itemIndexHasDuplicates = true;
                    _itemIndexVersion = GetListVersion(Items);
                }
            }

            return item;
        }
        public static long GetMaxCount(ItemTable? itemTable)
        {
            if (itemTable?.ItemType == (int)ItemType.Money)
                return Math.Min(itemTable.MaxCount ?? MoneyItemMaxCount, MoneyItemMaxCount);

            // Squad EXP is a progression counter, not a bag stack. Keep it large enough
            // for consecutive level-ups; ExpSanityCheck consumes the table-defined thresholds.
            if (itemTable?.Id == TeamExp && itemTable.MaxCount is not > 0)
                return int.MaxValue;

            return itemTable?.MaxCount is > 0
                ? itemTable.MaxCount.Value
                : GlobalItemMaxCount;
        }

        public void Save()
        {
            if (DryRun.Active)
                return;
            collection.ReplaceOne(Builders<Inventory>.Filter.Eq(x => x.Id, Id), this);
        }

        public void SaveChecked()
        {
            if (DryRun.Active)
                return;
            ReplaceOneResult result = collection.ReplaceOne(
                Builders<Inventory>.Filter.Eq(x => x.Id, Id),
                this);
            if (!result.IsAcknowledged || result.MatchedCount != 1)
            {
                string matchCount = result.IsAcknowledged ? result.MatchedCount.ToString() : "unacknowledged";
                throw new MongoException($"Inventory save for uid {Uid} matched {matchCount} documents.");
            }
        }

        [BsonId]
        public ObjectId Id { get; set; }

        [BsonElement("uid")]
        [BsonRequired]
        public long Uid { get; set; }

        [BsonElement("items")]
        [BsonRequired]
        public List<Item> Items { get; set; }

        [BsonElement("applied_reward_claims")]
        public List<string> AppliedRewardClaims { get; set; } = new();

        [BsonElement("reward_claim_times")]
        public Dictionary<string, long> RewardClaimTimes { get; set; } = new();

        // Cumulative debits per item id (string keys for BSON); the accumulate-expend shop counts Rainbow Card spend from this.
        [BsonElement("spent_totals")]
        public Dictionary<string, long> SpentTotals { get; set; } = new();

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, string> SpentItemKeyCache = new();

        internal void RecordSpent(int itemId, long amount)
        {
            if (amount <= 0) return;
            string key = SpentItemKeyCache.GetOrAdd(itemId, static id => id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            ref long total = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(SpentTotals, key, out _);
            total += amount;
        }
    }

    public partial class ItemConfig
    {
        [JsonProperty("Id")]
        public int Id { get; set; }

        [JsonProperty("Count")]
        public long Count { get; set; }
    }
}
