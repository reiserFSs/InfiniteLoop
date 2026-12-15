using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.Table.V2.share.pay;
using AscNet.Table.V2.share.reward;

namespace AscNet.GameServer.Handlers;

internal partial class PayModule
{
    // Client XPurchaseConfigs.PayAddType.Forever. The installed table has one such row.
    private const int AccumulatedPayForever = 2;
    private const int AccumulatedPayIdNotExist = 40001018;
    private const int AccumulatedPayRewardIdError = 40001020;
    private const int AccumulatedPayRewardIdNotExist = 40001021;
    private const int AccumulatedPayRewardAlreadyGot = 40001022;
    private const int AccumulatedPayMoneyNotEnough = 40001023;
    private const int AccumulatedExtraRewardIdNotExist = 40001029;
    private const int PayItemCapacityNotEnough = 20027011;

    internal static NotifyAccumulatedPayData BuildAccumulatedPayData(Player player)
    {
        AccumulatedPayTable? current = CurrentAccumulatedPay();
        return new()
        {
            PayId = current?.Id ?? 0,
            PayMoney = player.AccumulatedPayMoney,
            PayRewardIds = [.. player.AccumulatedPayRewardIds],
            ExtraPayRewardIds = [.. player.AccumulatedExtraPayRewardIds]
        };
    }

    [RequestPacketHandler("GetAccumulatePayRequest")]
    public static void GetAccumulatePayRequestHandler(Session session, Packet.Request packet)
    {
        GetAccumulatePayRequest request = packet.Deserialize<GetAccumulatePayRequest>();
        GetAccumulatePayResponse response = new() { Code = 1 };
        lock (session.player)
        {
            try
            {
                response.Code = TryClaimAccumulatedPay(session, request, response);
            }
            catch (Exception error)
            {
                session.log.Error($"Accumulated recharge claim failed: {error}");
                response.Code = 2;
            }
            session.SendResponse(response, packet.Id);
        }
    }

    private static int TryClaimAccumulatedPay(Session session, GetAccumulatePayRequest request, GetAccumulatePayResponse response)
    {
        AccumulatedPayTable? current = CurrentAccumulatedPay();
        if (current is null || request.PayId != current.Id)
            return AccumulatedPayIdNotExist;

        AccumulatedPayRewardTable? reward = TableReaderV2.Parse<AccumulatedPayRewardTable>(session.player.ClientRegion)
            .SingleOrDefault(row => row.Id == request.RewardId);
        if (reward is null)
            return AccumulatedPayRewardIdNotExist;
        if (current.PayRewardId?.Contains(request.RewardId) != true)
            return AccumulatedPayRewardIdError;
        List<int> configuredExtraIds = reward.ExtraPayRewardIds
            .Where(id => id > 0)
            .Distinct()
            .ToList();
        if (configuredExtraIds.Count == 0 && reward.ExtraPayRewardId > 0)
            configuredExtraIds.Add(reward.ExtraPayRewardId);

        Dictionary<int, AccumulatedExtraPayRewardTable> extraById = TableReaderV2.Parse<AccumulatedExtraPayRewardTable>()
            .ToDictionary(row => row.Id);
        List<AccumulatedExtraPayRewardTable> extras = [];
        foreach (int extraId in configuredExtraIds)
        {
            if (!extraById.TryGetValue(extraId, out AccumulatedExtraPayRewardTable? extra))
                return AccumulatedExtraRewardIdNotExist;
            extras.Add(extra);
        }
        if (extras.Count == 0)
            return AccumulatedExtraRewardIdNotExist;
        if (session.player.AccumulatedPayMoney < reward.Money)
            return AccumulatedPayMoneyNotEnough;
        bool baseClaimed = session.player.AccumulatedPayRewardIds.Contains(reward.Id);
        List<AccumulatedExtraPayRewardTable> unclaimedExtras = extras
            .Where(extra => !session.player.AccumulatedExtraPayRewardIds.Contains(extra.Id))
            .ToList();
        if (baseClaimed && unclaimedExtras.Count == 0)
            return AccumulatedPayRewardAlreadyGot;

        long uid = session.player.PlayerData.Id;
        List<RewardGrant> grants = [];
        List<RewardGoodsTable> pendingCapacityGoods = [];

        bool TryCollectGoods(IEnumerable<int> ids, out List<RewardGoodsTable> collected)
        {
            collected = [];
            foreach (int rewardId in ids)
            {
                if (rewardId <= 0)
                    continue;
                List<RewardGoodsTable> rows = RewardHandler.GetRewardGoods(rewardId);
                if (rows.Count == 0)
                    return false;
                collected.AddRange(rows);
            }
            return true;
        }

        void AddGrantIfUnclaimed(string key, List<RewardGoodsTable> grantGoods)
        {
            grants.Add(new RewardGrant(key, grantGoods));
            bool alreadyGranted = session.inventory.AppliedRewardClaims.Contains(key, StringComparer.Ordinal)
                && session.character.AppliedRewardClaims.Contains(key, StringComparer.Ordinal);
            if (!alreadyGranted)
                pendingCapacityGoods.AddRange(grantGoods);
        }

        if (!baseClaimed)
        {
            if (!TryCollectGoods([reward.BigRewardId, reward.SmallRewardId], out List<RewardGoodsTable> baseGoods))
                return 1;
            AddGrantIfUnclaimed($"accumulated-pay:{uid}:{reward.Id}", baseGoods);
        }

        foreach (AccumulatedExtraPayRewardTable extra in unclaimedExtras)
        {
            if (!TryCollectGoods([extra.ExtraBigRewardId, extra.ExtraSmallRewardId], out List<RewardGoodsTable> extraGoods))
                return 1;
            AddGrantIfUnclaimed($"accumulated-pay:{uid}:{reward.Id}:extra:{extra.Id}", extraGoods);
        }

        if (pendingCapacityGoods.Count > 0 && !HasItemCapacity(session, pendingCapacityGoods))
            return PayItemCapacityNotEnough;

        RewardApplicationResult result = RewardHandler.ApplyRewardsOnceAndPersist(grants, session);
        bool addedBase = false;
        if (!baseClaimed)
        {
            session.player.AccumulatedPayRewardIds.Add(reward.Id);
            addedBase = true;
        }
        List<int> addedExtraIds = [];
        foreach (AccumulatedExtraPayRewardTable extra in unclaimedExtras)
        {
            if (extra.Id > 0 && !session.player.AccumulatedExtraPayRewardIds.Contains(extra.Id))
            {
                session.player.AccumulatedExtraPayRewardIds.Add(extra.Id);
                addedExtraIds.Add(extra.Id);
            }
        }
        try
        {
            session.player.SaveChecked();
        }
        catch
        {
            if (addedBase)
                session.player.AccumulatedPayRewardIds.Remove(reward.Id);
            foreach (int extraId in addedExtraIds)
                session.player.AccumulatedExtraPayRewardIds.Remove(extraId);
            throw;
        }

        session.SendPush(BuildAccumulatedPayData(session.player));
        response.ExtraPayRewardIds = unclaimedExtras.Select(extra => extra.Id).ToList();
        response.RewardGoodsList = result.RewardGoods;
        result.SendPushes(session);
        return 0;
    }

    private static AccumulatedPayTable? CurrentAccumulatedPay()
    {
        List<AccumulatedPayTable> rows = TableReaderV2.Parse<AccumulatedPayTable>()
            .Where(row => row.Type == AccumulatedPayForever)
            .OrderBy(row => row.Id)
            .ToList();
        return rows.Count == 1 ? rows[0] : null;
    }
}
