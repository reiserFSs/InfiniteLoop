using AscNet.Common.Util;
using AscNet.Table.V2.share.item;
using AscNet.Table.V2.share.reward;

namespace AscNet.GameServer.Handlers.Drops
{
    // AscNet equal-chance policy for Flaming/Cobalt/Green Eggs (400031–400033, 400060–400062), not a retail DropGroup.
    // Each item description states 30,000 Cogs plus an unweighted random R&D ticket outcome; rewards 370000011–370000013
    // and 370000030–370000032 are absent from the client dump.
    internal static class EasterEggPolicy
    {
        private readonly record struct EggEntry(int FixedItemId, int FixedCount, IReadOnlyList<(int ItemId, int Count)> Outcomes);

        private static readonly Lazy<Dictionary<int, EggEntry>> Eggs = new(() =>
        {
            Dictionary<int, EggEntry> eggs = new();
            HashSet<int> validItems = TableReaderV2.Parse<ItemTable>().Select(row => row.Id).ToHashSet();
            foreach (int itemId in TableReaderV2.Parse<EasterEggPolicyTable>().Select(row => row.Id).Distinct())
            {
                if (TryBuild(itemId, validItems, out EggEntry entry))
                    eggs.Add(itemId, entry);
            }
            return eggs;
        });

        internal static bool Applies(int itemId) => Eggs.Value.ContainsKey(itemId);

        internal static bool TryGrant(int itemId, int boxCount, out List<RewardGoodsTable> goods)
        {
            goods = [];
            if (!Eggs.Value.TryGetValue(itemId, out EggEntry entry) || boxCount <= 0)
                return false;

            long fixedTotal = (long)entry.FixedCount * boxCount;
            if (fixedTotal <= 0 || fixedTotal > int.MaxValue)
                return false;

            Dictionary<int, long> counts = new()
            {
                [entry.FixedItemId] = fixedTotal
            };

            for (int index = 0; index < boxCount; index++)
            {
                (int randomItemId, int randomCount) = entry.Outcomes[Random.Shared.Next(entry.Outcomes.Count)];
                long next = counts.GetValueOrDefault(randomItemId) + randomCount;
                if (next <= 0 || next > int.MaxValue)
                    return false;
                counts[randomItemId] = next;
            }

            foreach (KeyValuePair<int, long> pair in counts)
            {
                goods.Add(new RewardGoodsTable
                {
                    TemplateId = pair.Key,
                    Count = (int)pair.Value,
                    Params = []
                });
            }

            return goods.Count > 0;
        }

        private static bool TryBuild(int itemId, HashSet<int> validItems, out EggEntry entry)
        {
            entry = default;
            int? fixedItemId = null;
            int? fixedCount = null;
            List<(int ItemId, int Count)> outcomes = new();

            foreach (EasterEggPolicyTable row in TableReaderV2.Parse<EasterEggPolicyTable>())
            {
                if (row.Id != itemId)
                    continue;
                if (row.Id <= 0 || row.FixedItemId <= 0 || row.FixedCount <= 0 || row.RandomItemId <= 0 || row.RandomCount <= 0)
                    return false;
                if (!validItems.Contains(row.FixedItemId) || !validItems.Contains(row.RandomItemId))
                    return false;
                if (fixedItemId is int existingItem && (existingItem != row.FixedItemId || fixedCount != row.FixedCount))
                    return false;
                if (outcomes.Any(existing => existing.ItemId == row.RandomItemId && existing.Count == row.RandomCount))
                    return false;

                fixedItemId = row.FixedItemId;
                fixedCount = row.FixedCount;
                outcomes.Add((row.RandomItemId, row.RandomCount));
            }

            if (fixedItemId is not int resolvedFixedItem || fixedCount is not int resolvedFixedCount || outcomes.Count == 0)
                return false;

            entry = new EggEntry(resolvedFixedItem, resolvedFixedCount, outcomes);
            return true;
        }
    }
}
