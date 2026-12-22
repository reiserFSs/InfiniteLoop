using AscNet.Common.MsgPack;
using AscNet.Table.V2.share.item;
using MongoDB.Bson.Serialization.Attributes;

namespace AscNet.Common.Database
{
    public partial class Inventory
    {
        // Per-item expiry batches for TimelinessType == 3 (Batch) items, keyed by item id string for BSON.
        [BsonElement("item_recycle_batches")]
        public Dictionary<string, List<ItemRecycleData>> ItemRecycleBatches { get; set; } = new();

        public static bool IsBatchTimelinessItem(int itemId) =>
            TryGetBatchDuration(itemId, out _);

        private static bool TryGetBatchDuration(int itemId, out long duration)
        {
            if (ItemsById.TryGetValue(itemId, out ItemTable? row)
                && row.TimelinessType == 3
                && row.Duration is > 0)
            {
                duration = row.Duration.Value;
                return true;
            }
            duration = 0;
            return false;
        }

        private static string BatchKey(int itemId) =>
            SpentItemKeyCache.GetOrAdd(itemId, static id => id.ToString(System.Globalization.CultureInfo.InvariantCulture));

        public Dictionary<string, List<ItemRecycleData>> CloneRecycleBatches()
        {
            if (ItemRecycleBatches is null || ItemRecycleBatches.Count == 0)
                return new Dictionary<string, List<ItemRecycleData>>();

            Dictionary<string, List<ItemRecycleData>> clone = new(ItemRecycleBatches.Count);
            foreach ((string key, List<ItemRecycleData> list) in ItemRecycleBatches)
            {
                List<ItemRecycleData> copied = new(list.Count);
                for (int i = 0; i < list.Count; i++)
                {
                    ItemRecycleData entry = list[i];
                    copied.Add(new ItemRecycleData
                    {
                        Id = entry.Id,
                        RecycleTime = entry.RecycleTime,
                        RecycleCount = entry.RecycleCount
                    });
                }
                clone[key] = copied;
            }
            return clone;
        }

        private List<ItemRecycleData> ComputeEffectiveBatches(int itemId, long nowUnix, bool pruneExpired, out bool prunedAny)
        {
            prunedAny = false;
            if (!TryGetBatchDuration(itemId, out long duration))
                return [];

            Item? stack = FindFirstItem(itemId);
            long stackCount = stack?.Count ?? 0;
            if (stackCount <= 0)
                return [];

            string key = BatchKey(itemId);
            Dictionary<string, List<ItemRecycleData>>? map = ItemRecycleBatches;
            List<ItemRecycleData>? stored = null;
            bool hasStored = map is not null && map.TryGetValue(key, out stored);

            List<ItemRecycleData> normalized = [];
            if (!hasStored || stored is null)
            {
                // Legacy stack created before batch tracking existed: synthesize one batch from stack timestamp.
                long baseTime = stack!.RefreshTime > 0
                    ? stack.RefreshTime
                    : (stack.CreateTime > 0 ? stack.CreateTime : nowUnix);
                long recycleTime = baseTime + duration;
                if (!pruneExpired || recycleTime > nowUnix)
                {
                    normalized.Add(new ItemRecycleData
                    {
                        Id = itemId,
                        RecycleTime = recycleTime,
                        RecycleCount = (int)Math.Min(stackCount, int.MaxValue)
                    });
                }
                else
                {
                    prunedAny = true;
                }
                return normalized;
            }

            Dictionary<long, long> byTime = new();
            for (int i = 0; i < stored.Count; i++)
            {
                ItemRecycleData entry = stored[i];
                if (entry.RecycleCount <= 0)
                    continue;
                if (pruneExpired && entry.RecycleTime <= nowUnix)
                {
                    prunedAny = true;
                    continue;
                }
                byTime[entry.RecycleTime] = byTime.GetValueOrDefault(entry.RecycleTime) + entry.RecycleCount;
            }

            foreach ((long time, long count) in byTime.OrderBy(pair => pair.Key))
            {
                normalized.Add(new ItemRecycleData
                {
                    Id = itemId,
                    RecycleTime = time,
                    RecycleCount = (int)Math.Min(count, int.MaxValue)
                });
            }

            long batchSum = 0;
            for (int i = 0; i < normalized.Count; i++)
                batchSum += normalized[i].RecycleCount;

            if (!prunedAny)
            {
                if (batchSum < stackCount)
                {
                    long deficit = stackCount - batchSum;
                    AddToBatchList(normalized, itemId, nowUnix + duration, deficit);
                }
                else if (batchSum > stackCount)
                {
                    DebitFromBatchList(normalized, batchSum - stackCount, recycleTime: null);
                }
            }

            return normalized;
        }

        private static void AddToBatchList(List<ItemRecycleData> batches, int itemId, long recycleTime, long amount)
        {
            if (amount <= 0)
                return;

            for (int i = 0; i < batches.Count; i++)
            {
                if (batches[i].RecycleTime == recycleTime)
                {
                    batches[i].RecycleCount = (int)Math.Min(batches[i].RecycleCount + amount, int.MaxValue);
                    return;
                }
                if (batches[i].RecycleTime > recycleTime)
                {
                    batches.Insert(i, new ItemRecycleData
                    {
                        Id = itemId,
                        RecycleTime = recycleTime,
                        RecycleCount = (int)Math.Min(amount, int.MaxValue)
                    });
                    return;
                }
            }

            batches.Add(new ItemRecycleData
            {
                Id = itemId,
                RecycleTime = recycleTime,
                RecycleCount = (int)Math.Min(amount, int.MaxValue)
            });
        }

        private static long DebitFromBatchList(List<ItemRecycleData> batches, long amount, long? recycleTime)
        {
            if (amount <= 0)
                return 0;

            long remaining = amount;
            if (recycleTime is long targetTime && targetTime > 0)
            {
                for (int i = 0; i < batches.Count && remaining > 0; i++)
                {
                    if (batches[i].RecycleTime != targetTime)
                        continue;
                    long take = Math.Min(remaining, batches[i].RecycleCount);
                    batches[i].RecycleCount -= (int)take;
                    remaining -= take;
                    if (batches[i].RecycleCount <= 0)
                    {
                        batches.RemoveAt(i);
                        i--;
                    }
                }
                return amount - remaining;
            }

            for (int i = 0; i < batches.Count && remaining > 0; i++)
            {
                long take = Math.Min(remaining, batches[i].RecycleCount);
                batches[i].RecycleCount -= (int)take;
                remaining -= take;
                if (batches[i].RecycleCount <= 0)
                {
                    batches.RemoveAt(i);
                    i--;
                }
            }
            return amount - remaining;
        }

        internal bool ReconcileBatchItem(int itemId, long nowUnix, bool pruneExpired = true)
        {
            if (!TryGetBatchDuration(itemId, out _))
                return false;

            ItemRecycleBatches ??= new();
            string key = BatchKey(itemId);
            Item? stack = FindFirstItem(itemId);

            if (stack is null || stack.Count <= 0)
                return ItemRecycleBatches.Remove(key);

            List<ItemRecycleData> effective = ComputeEffectiveBatches(itemId, nowUnix, pruneExpired, out bool prunedAny);
            long effectiveSum = 0;
            for (int i = 0; i < effective.Count; i++)
                effectiveSum += effective[i].RecycleCount;

            bool changed = false;
            if (prunedAny && stack.Count != effectiveSum)
            {
                stack.Count = effectiveSum;
                stack.RefreshTime = nowUnix;
                changed = true;
            }

            if (effective.Count == 0)
            {
                if (ItemRecycleBatches.Remove(key))
                    changed = true;
            }
            else if (!ItemRecycleBatches.TryGetValue(key, out List<ItemRecycleData>? existing)
                     || !SameBatchList(existing, effective))
            {
                ItemRecycleBatches[key] = effective;
                changed = true;
            }

            return changed;
        }

        public bool ReconcileBatchItems(long nowUnix)
        {
            bool changed = false;
            HashSet<int>? seen = null;
            List<Item> list = Items;
            for (int i = 0; i < list.Count; i++)
            {
                int id = list[i].Id;
                if (!IsBatchTimelinessItem(id))
                    continue;
                seen ??= [];
                if (seen.Add(id) && ReconcileBatchItem(id, nowUnix, pruneExpired: true))
                    changed = true;
            }

            if (ItemRecycleBatches is { Count: > 0 })
            {
                List<string>? orphanKeys = null;
                foreach (string key in ItemRecycleBatches.Keys)
                {
                    if (!int.TryParse(key, System.Globalization.CultureInfo.InvariantCulture, out int id)
                        || !IsBatchTimelinessItem(id)
                        || (seen is null || !seen.Contains(id)))
                    {
                        orphanKeys ??= [];
                        orphanKeys.Add(key);
                    }
                }
                if (orphanKeys is not null)
                {
                    foreach (string key in orphanKeys)
                        changed |= ItemRecycleBatches.Remove(key);
                }
            }

            return changed;
        }

        private static bool SameBatchList(List<ItemRecycleData>? a, List<ItemRecycleData> b)
        {
            if (a is null || a.Count != b.Count)
                return false;
            for (int i = 0; i < a.Count; i++)
            {
                if (a[i].Id != b[i].Id
                    || a[i].RecycleTime != b[i].RecycleTime
                    || a[i].RecycleCount != b[i].RecycleCount)
                    return false;
            }
            return true;
        }

        internal void ApplyBatchDelta(int itemId, long appliedDelta, long nowUnix)
        {
            if (appliedDelta == 0 || !TryGetBatchDuration(itemId, out long duration))
                return;

            ItemRecycleBatches ??= new();
            string key = BatchKey(itemId);
            if (!ItemRecycleBatches.TryGetValue(key, out List<ItemRecycleData>? batches))
            {
                batches = [];
                ItemRecycleBatches[key] = batches;
            }

            if (appliedDelta > 0)
            {
                AddToBatchList(batches, itemId, nowUnix + duration, appliedDelta);
            }
            else
            {
                DebitFromBatchList(batches, -appliedDelta, recycleTime: null);
                if (batches.Count == 0)
                    ItemRecycleBatches.Remove(key);
            }
        }

        public long UsableBatchCount(int itemId, long nowUnix, long recycleTime = 0)
        {
            List<ItemRecycleData> active = ComputeEffectiveBatches(itemId, nowUnix, pruneExpired: true, out _);
            long sum = 0;
            for (int i = 0; i < active.Count; i++)
            {
                if (recycleTime > 0 && active[i].RecycleTime != recycleTime)
                    continue;
                sum += active[i].RecycleCount;
            }
            return sum;
        }

        public long BatchCountForRecovery(int itemId, long recycleTime)
        {
            long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            List<ItemRecycleData> all = ComputeEffectiveBatches(itemId, nowUnix, pruneExpired: false, out _);
            long sum = 0;
            for (int i = 0; i < all.Count; i++)
            {
                if (recycleTime > 0 && all[i].RecycleTime != recycleTime)
                    continue;
                sum += all[i].RecycleCount;
            }
            return sum;
        }

        public bool HasUnexpiredBatchStock(int itemId, long recycleTime, int count, long nowUnix)
        {
            if (count <= 0 || recycleTime < 0)
                return false;
            return UsableBatchCount(itemId, nowUnix, recycleTime) >= count;
        }

        public Dictionary<int, List<ItemRecycleData>> BuildItemRecycleDict(
            IEnumerable<Item> items,
            long nowUnix,
            bool includeEmptyForDepleted = false,
            string? region = null)
        {
            Dictionary<int, List<ItemRecycleData>> result = new();
            foreach (Item item in items)
            {
                if (!IsValidClientItemTableId(item.Id, region) || !IsBatchTimelinessItem(item.Id) || result.ContainsKey(item.Id))
                    continue;

                List<ItemRecycleData> active = ComputeEffectiveBatches(item.Id, nowUnix, pruneExpired: true, out _);
                if (active.Count > 0 || includeEmptyForDepleted)
                    result[item.Id] = active;
            }
            return result;
        }
    }
}
