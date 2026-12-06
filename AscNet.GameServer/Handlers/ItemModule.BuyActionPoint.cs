using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using MessagePack;

namespace AscNet.GameServer.Handlers
{
    [MessagePackObject(true)]
    public class BuyActionPointRequest
    {
    }

    [MessagePackObject(true)]
    public class BuyActionPointResponse
    {
        public int Code { get; set; }
        public int Count { get; set; }
    }

    internal static class ActionPointModule
    {
        [RequestPacketHandler("BuyActionPointRequest")]
        public static void BuyActionPointRequestHandler(Session session, Packet.Request packet)
        {
            if (session.player.PendingBuyAsset is not null)
                ItemModule.ResumePendingBuyAsset(session);

            DateTimeOffset now = Game.DrawManager.UtcNow();
            ItemBuyAssetRequest planRequest = new()
            {
                ItemId = Inventory.ActionPoint,
                Times = 1,
                ConsumeId = 0
            };

            int code = ItemModule.TryPlanBuyAsset(session, planRequest, now,
                out List<(int ItemId, int Count)> costPlan, out int gain, out int buyTimes);
            if (code != 0)
            {
                session.SendResponse(new BuyActionPointResponse { Code = code }, packet.Id);
                return;
            }

            long occurredAt = now.ToUnixTimeSeconds();
            HashSet<int> changedIds = costPlan.Select(debit => debit.ItemId).Append(Inventory.ActionPoint).ToHashSet();
            foreach ((int itemId, int count) in costPlan)
                session.inventory.Do(itemId, -count);

            Item bought = session.inventory.Do(Inventory.ActionPoint, gain);
            bought.BuyTimes = buyTimes + 1;
            bought.TotalBuyTimes++;
            bought.LastBuyTime = occurredAt;
            session.inventory.SaveChecked();

            TaskModule.EnsureMissionResets(session);
            TaskModule.ApplyTableDrivenProgressUnsaved(session,
                costPlan.Select(debit => (11202, (int?)debit.ItemId, debit.Count)), occurredAt);
            session.player.SaveChecked();

            List<Item> changedItems = session.inventory.Items.Where(item => changedIds.Contains(item.Id)).ToList();
            session.SendPush(new NotifyItemDataList { ItemDataList = changedItems });
            TaskModule.SendTaskSync(session);
            session.SendResponse(new BuyActionPointResponse { Code = 0, Count = gain }, packet.Id);
        }
    }
}
