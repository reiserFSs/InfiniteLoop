using AscNet.Common.MsgPack;

namespace AscNet.Common.Database;

public partial class Inventory
{
    // The client displays item 2 + item 3 as one Black Card balance.
    // Keep legacy constant names for compatibility with existing reward tables.
    public static bool IsBlackCard(int id) => id is PaidGem or FreeGem;

    public IEnumerable<Item> SpendableStacks(int id) => Items
        .Where(item => IsBlackCard(id) ? IsBlackCard(item.Id) : item.Id == id);

    public long SpendableCount(int id) =>
        IsBatchTimelinessItem(id)
            ? UsableBatchCount(id, DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            : SpendableStacks(id).Sum(item => item.Count);

    public List<Item> Spend(int id, int amount) => Spend(id, amount, recycleTime: null);

    public List<Item> Spend(int id, int amount, long? recycleTime)
    {
        if (amount < 0)
            throw new InvalidOperationException("Insufficient currency");
        if (IsBatchTimelinessItem(id))
            return SpendBatchItem(id, amount, recycleTime, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        if (SpendableCount(id) < amount)
            throw new InvalidOperationException("Insufficient currency");
        List<Item> changed = new();
        foreach (int source in IsBlackCard(id) ? new[] { PaidGem, FreeGem } : new[] { id })
        {
            foreach (Item stack in Items.Where(item => item.Id == source))
            {
                long debit = Math.Min(amount, stack.Count);
                if (debit <= 0) continue;
                stack.Count -= debit;
                stack.RefreshTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                amount -= checked((int)debit);
                RecordSpent(source, debit);
                changed.Add(stack);
            }
        }
        return changed;
    }

    private List<Item> SpendBatchItem(int id, int amount, long? recycleTime, long nowUnix)
    {
        if (amount == 0)
            return [];

        bool targetSpecificBatch = recycleTime is long targetTime && targetTime > 0;
        ReconcileBatchItem(id, nowUnix, pruneExpired: !targetSpecificBatch);
        Item? stack = FindFirstItem(id);
        string key = BatchKey(id);
        if (stack is null || stack.Count < amount
            || ItemRecycleBatches is null
            || !ItemRecycleBatches.TryGetValue(key, out List<ItemRecycleData>? batches))
        {
            throw new InvalidOperationException("Insufficient currency");
        }

        if (targetSpecificBatch)
        {
            long batchAvailable = 0;
            for (int i = 0; i < batches.Count; i++)
                if (batches[i].RecycleTime == recycleTime!.Value)
                    batchAvailable += batches[i].RecycleCount;
            if (batchAvailable < amount)
                throw new InvalidOperationException("Insufficient currency");
        }

        long debited = DebitFromBatchList(batches, amount, targetSpecificBatch ? recycleTime : null);
        if (debited != amount)
            throw new InvalidOperationException("Insufficient currency");
        if (batches.Count == 0)
            ItemRecycleBatches.Remove(key);

        stack.Count -= amount;
        stack.RefreshTime = nowUnix;
        RecordSpent(id, amount);
        return [stack];
    }
}
