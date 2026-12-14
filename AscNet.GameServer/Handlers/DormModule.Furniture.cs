using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.Table.V2.share.dormitory.furniture;
using AscNet.Table.V2.share.reward;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MessagePack;

namespace AscNet.GameServer.Handlers;

[MessagePackObject(true)] public sealed class CreateFurnitureRequest { public List<int> TypeIds { get; set; } = []; public int Count { get; set; } public int CostA { get; set; } public int CostB { get; set; } public int CostC { get; set; } }
[MessagePackObject(true)] public sealed class CreateFurnitureResponse { public int Code { get; set; } public uint EndTime { get; set; } public int Count { get; set; } public List<DormFurnitureData> FurnitureList { get; set; } = []; }
[MessagePackObject(true)] public sealed class CheckCreateFurnitureRequest { public int Pos { get; set; } }
[MessagePackObject(true)] public sealed class CheckCreateFurnitureResponse { public int Code { get; set; } public int Count { get; set; } public List<DormFurnitureData> FurnitureList { get; set; } = []; }
[MessagePackObject(true)] public sealed class DecomposeFurnitureRequest { public List<int> FurnitureIds { get; set; } = []; }
[MessagePackObject(true)] public sealed class DecomposeFurnitureResponse { public int Code { get; set; } public List<int> SuccessIds { get; set; } = []; public List<RewardGoods> RewardGoods { get; set; } = []; }
[MessagePackObject(true)] public sealed class RemouldFurnitureParam { public int ItemId { get; set; } public List<int> FurnitureIds { get; set; } = []; }
[MessagePackObject(true)] public sealed class RemouldFurnitureRequest { public List<RemouldFurnitureParam> Params { get; set; } = []; }
[MessagePackObject(true)] public sealed class RemouldFurnitureResponse { public int Code { get; set; } public List<int> RemovedIds { get; set; } = []; public List<DormFurnitureData> FurnitureList { get; set; } = []; }
[MessagePackObject(true)] public sealed class FurnitureRemakeRequest { public List<int> FurnitureIds { get; set; } = []; public int CostA { get; set; } public int CostB { get; set; } public int CostC { get; set; } }
[MessagePackObject(true)] public sealed class FurnitureRemakeResponse { public int Code { get; set; } public List<int> RemovedIds { get; set; } = []; public List<RewardGoods> RewardGoods { get; set; } = []; public List<DormFurnitureData> FurnitureList { get; set; } = []; public int Count { get; set; } }
[MessagePackObject(true)] public sealed class SetFurnitureOptLockRequest { public int FurnitureId { get; set; } public bool IsLocked { get; set; } }
[MessagePackObject(true)] public sealed class SetFurnitureOptLockResponse { public int Code { get; set; } public int FurnitureId { get; set; } }

internal partial class DormModule
{
    private static readonly Lazy<FurnitureTables> FurnitureData = new(() => new FurnitureTables(
        TableReaderV2.Parse<FurnitureTable>(), TableReaderV2.Parse<FurnitureTypeTable>(), TableReaderV2.Parse<FurnitureCreateAttrTable>(),
        TableReaderV2.Parse<FurnitureLevelTable>(), TableReaderV2.Parse<FurnitureRewardTable>(), TableReaderV2.Parse<FurnitureExtraAttrTable>(),
        TableReaderV2.Parse<FurnitureBaseAttrTable>(), TableReaderV2.Parse<FurnitureAdditionalAttrTable>(), TableReaderV2.Parse<FurniturePutNumTable>(), TableReaderV2.Parse<FurnitureSuitTable>()));

    private sealed record FurnitureTables(List<FurnitureTable> Furniture, List<FurnitureTypeTable> Types, List<FurnitureCreateAttrTable> CreateAttrs, List<FurnitureLevelTable> Levels, List<FurnitureRewardTable> Rewards, List<FurnitureExtraAttrTable> ExtraAttrs, List<FurnitureBaseAttrTable> BaseAttrs, List<FurnitureAdditionalAttrTable> AdditionalAttrs, List<FurniturePutNumTable> PutNums, List<FurnitureSuitTable> Suits);

    [RequestPacketHandler("CreateFurnitureRequest")]
    public static void CreateFurnitureRequestHandler(Session session, Packet.Request packet)
    {
        CreateFurnitureRequest request = packet.Deserialize<CreateFurnitureRequest>();
        FurnitureTables tables = FurnitureData.Value;
        List<int> typeIds = request.TypeIds ?? [];
        long cost = (long)request.CostA + request.CostB + request.CostC;
        int max = Config().GetValueOrDefault("DormMaxCreateCount", 1);
        if (request.Count <= 0 || request.Count > max || request.CostA < 0 || request.CostB < 0 || request.CostC < 0 || cost <= 0 || typeIds.Count == 0 || typeIds.Count != typeIds.Distinct().Count() || typeIds.Any(type => !tables.Types.Any(row => row.Id == type)) || cost > int.MaxValue / request.Count / typeIds.Count)
        { session.SendResponse(new CreateFurnitureResponse { Code = DormRequestDataInvalid }, packet.Id); return; }
        int totalCost = (int)(cost * request.Count * typeIds.Count);
        if ((session.inventory.Items.FirstOrDefault(item => item.Id == Inventory.FurnitureCoin)?.Count ?? 0) < totalCost)
        { session.SendResponse(new CreateFurnitureResponse { Code = DormRequestDataInvalid }, packet.Id); return; }

        List<PlayerDormFurniture> created = [];
        foreach (int type in typeIds)
            for (int count = 0; count < request.Count; count++)
            {
                PlayerDormFurniture? furniture = GenerateFurniture(type, (int)cost, [request.CostA, request.CostB, request.CostC], null);
                if (furniture is null) { session.SendResponse(new CreateFurnitureResponse { Code = DormRequestDataInvalid }, packet.Id); return; }
                created.Add(furniture);
            }
        if (!CanStore(session.player.Dorm, created)) { session.SendResponse(new CreateFurnitureResponse { Code = DormRequestDataInvalid }, packet.Id); return; }

        PlayerDormState dorm = BsonSerializer.Deserialize<PlayerDormState>(session.player.Dorm.ToBson());
        Inventory inventory = BsonSerializer.Deserialize<Inventory>(session.inventory.ToBson());
        try
        {
            AssignFurnitureIds(session.player.Dorm, created);
            session.inventory.Do(Inventory.FurnitureCoin, -(int)totalCost);
            session.player.Dorm.Furniture.AddRange(created);
            Unlock(session.player.Dorm, created);
            session.inventory.SaveChecked();
            session.player.SaveChecked();
        }
        catch
        {
            session.player.Dorm = dorm;
            session.inventory.Items = inventory.Items;
            session.inventory.AppliedRewardClaims = inventory.AppliedRewardClaims;
            try { session.inventory.SaveChecked(); } catch { }
            session.SendResponse(new CreateFurnitureResponse { Code = DormRequestDataInvalid }, packet.Id);
            return;
        }
        List<(int ConditionType, int? Parameter, int Amount)> progress =
        [
            (29008, null, created.Count),
            (29017, null, 1),
            .. typeIds.GroupBy(type => tables.Types.Single(row => row.Id == type).MinorType)
                .Select(group => (29008, (int?)group.Key, group.Count() * request.Count))
        ];
        TaskModule.RecordTableDrivenProgress(session, progress, includeDormDecor: true);
        session.SendPush(new NotifyItemDataList { ItemDataList = [session.inventory.Items.First(item => item.Id == Inventory.FurnitureCoin)] });
        session.SendResponse(new CreateFurnitureResponse { Count = (int)totalCost, FurnitureList = created.Select(Furniture).ToList() }, packet.Id);
    }

    [RequestPacketHandler("CheckCreateFurnitureRequest")]
    public static void CheckCreateFurnitureRequestHandler(Session session, Packet.Request packet)
    {
        CheckCreateFurnitureRequest request = packet.Deserialize<CheckCreateFurnitureRequest>();
        PlayerDormFurnitureCreate? create = session.player.Dorm.FurnitureCreateList.FirstOrDefault(entry => entry.Pos == request.Pos);
        uint now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (create?.Furniture is null || create.EndTime > now) { session.SendResponse(new CheckCreateFurnitureResponse { Code = DormRequestDataInvalid }, packet.Id); return; }
        if (create.Furniture.Id <= 0 || session.player.Dorm.Furniture.Any(entry => entry.Id == create.Furniture.Id))
            AssignFurnitureIds(session.player.Dorm, [create.Furniture]);
        session.player.Dorm.FurnitureCreateList.Remove(create);
        session.player.Dorm.Furniture.Add(create.Furniture); Unlock(session.player.Dorm, [create.Furniture]); session.player.Save();
        session.SendResponse(new CheckCreateFurnitureResponse { Count = create.Count, FurnitureList = [Furniture(create.Furniture)] }, packet.Id);
    }

    [RequestPacketHandler("DecomposeFurnitureRequest")]
    public static void DecomposeFurnitureRequestHandler(Session session, Packet.Request packet)
    {
        DecomposeFurnitureRequest request = packet.Deserialize<DecomposeFurnitureRequest>();
        List<int> requestedIds = request.FurnitureIds ?? [];
        int[] ids = requestedIds.Distinct().Order().ToArray();
        if (ids.Length == 0 || ids.Length != requestedIds.Count
            || ids.Length > Config().GetValueOrDefault("DormMaxRecycleCount", int.MaxValue))
        {
            session.SendResponse(new DecomposeFurnitureResponse { Code = DormRequestDataInvalid }, packet.Id);
            return;
        }

        string key = $"dorm-decompose:{session.player.PlayerData.Id}:{string.Join(",", ids)}";
        PlayerDormPendingReward? pending = session.player.Dorm.PendingRewards.SingleOrDefault(entry => entry.Key == key);
        List<RewardGoodsTable> rewards;
        if (pending is null)
        {
            if (!OwnedFreeFurniture(session.player.Dorm, requestedIds,
                    Config().GetValueOrDefault("DormMaxRecycleCount", int.MaxValue),
                    out List<PlayerDormFurniture> furniture))
            {
                session.SendResponse(new DecomposeFurnitureResponse { Code = DormRequestDataInvalid }, packet.Id);
                return;
            }
            rewards = furniture.SelectMany(DecomposeRewards).ToList();
            pending = new PlayerDormPendingReward
            {
                Key = key,
                Goods = rewards.Select(reward => new PlayerDormPendingRewardItem
                {
                    Id = reward.Id,
                    TemplateId = reward.TemplateId,
                    Count = reward.Count,
                    Params = reward.Params.ToList()
                }).ToList()
            };
            session.player.Dorm.PendingRewards.Add(pending);
            session.player.Dorm.Furniture.RemoveAll(entry => ids.Contains(entry.Id));
        }
        else
        {
            rewards = pending.Goods.Select(saved => TableReaderV2.Parse<RewardGoodsTable>()
                .Single(reward => reward.Id == saved.Id && reward.TemplateId == saved.TemplateId
                    && reward.Count == saved.Count && reward.Params.SequenceEqual(saved.Params)))
                .ToList();
        }

        bool cleared = false;
        try
        {
            session.player.SaveChecked();
            RewardApplicationResult? grant = rewards.Count == 0 ? null : RewardHandler.ApplyRewardsOnceAndPersist(
                [new RewardGrant(key, rewards)], session);
            session.player.Dorm.PendingRewards.Remove(pending);
            cleared = true;
            session.player.SaveChecked();
            TaskModule.RecordTableDrivenProgress(session, [(29015, null, ids.Length)]);
            grant?.SendPushes(session);
            session.SendResponse(new DecomposeFurnitureResponse { SuccessIds = requestedIds, RewardGoods = grant?.RewardGoods ?? [] }, packet.Id);
        }
        catch
        {
            if (cleared) session.player.Dorm.PendingRewards.Add(pending);
            session.SendResponse(new DecomposeFurnitureResponse { Code = DormRequestDataInvalid }, packet.Id);
        }
    }

    [RequestPacketHandler("RemouldFurnitureRequest")]
    public static void RemouldFurnitureRequestHandler(Session session, Packet.Request packet)
    {
        RemouldFurnitureRequest request = packet.Deserialize<RemouldFurnitureRequest>();
        List<RemouldFurnitureParam> parameters = request.Params ?? [];
        int max = Config().GetValueOrDefault("DormMaxRemouldCount", 1);
        if (parameters.Count == 0 || parameters.Any(parameter => parameter?.FurnitureIds is null))
        {
            session.SendResponse(new RemouldFurnitureResponse { Code = DormRequestDataInvalid }, packet.Id);
            return;
        }
        List<int> consumedIds = parameters.SelectMany(parameter => parameter.FurnitureIds).ToList();
        if (consumedIds.Distinct().Count() != consumedIds.Count
            || !OwnedFreeFurniture(session.player.Dorm, consumedIds, max, out List<PlayerDormFurniture> consumed))
        {
            session.SendResponse(new RemouldFurnitureResponse { Code = DormRequestDataInvalid }, packet.Id);
            return;
        }

        FurnitureTables tables = FurnitureData.Value;
        List<PlayerDormFurniture> created = [];
        Dictionary<int, int> costs = [];
        foreach (RemouldFurnitureParam parameter in parameters)
        {
            FurnitureTable? config = parameter.ItemId > 0
                ? tables.Furniture.FirstOrDefault(row => row.PicId == parameter.ItemId)
                : null;
            if (parameter.FurnitureIds.Count == 0 || config is null)
            {
                session.SendResponse(new RemouldFurnitureResponse { Code = DormRequestDataInvalid }, packet.Id);
                return;
            }
            if (config.PicNum is int picNum and > 0)
            {
                long picCost = (long)picNum * parameter.FurnitureIds.Count;
                if (picCost > int.MaxValue)
                {
                    session.SendResponse(new RemouldFurnitureResponse { Code = DormRequestDataInvalid }, packet.Id);
                    return;
                }
                AddCost(costs, parameter.ItemId, (int)picCost);
            }
            foreach (int id in parameter.FurnitureIds)
            {
                PlayerDormFurniture source = consumed.First(furniture => furniture.Id == id);
                FurnitureTable? sourceConfig = tables.Furniture.FirstOrDefault(row => row.Id == source.ConfigId);
                if (sourceConfig is null || sourceConfig.TypeId != config.TypeId)
                {
                    session.SendResponse(new RemouldFurnitureResponse { Code = DormRequestDataInvalid }, packet.Id);
                    return;
                }
                if (sourceConfig.MoneyNum is int moneyNum and > 0)
                    AddCost(costs, Inventory.FurnitureCoin, moneyNum);
                int sourceQuality = BaseQuality(tables, sourceConfig.TypeId, source.AttrList.Sum());
                int addition = RollAddition(tables, config.RandomGroupId, sourceQuality);
                created.Add(new PlayerDormFurniture
                {
                    ConfigId = (uint)config.Id,
                    DormitoryId = -1,
                    Addition = addition,
                    AttrList = source.AttrList.ToList(),
                    BaseAttrList = source.BaseAttrList.ToList(),
                    IsLocked = config.IsDefaultLocked == 1
                });
            }
        }
        if (!HasCosts(session, costs) || !CanStore(session.player.Dorm, created, consumed.Count))
        {
            session.SendResponse(new RemouldFurnitureResponse { Code = DormRequestDataInvalid }, packet.Id);
            return;
        }

        PlayerDormState snapshot = BsonSerializer.Deserialize<PlayerDormState>(session.player.Dorm.ToBson());
        Inventory inventorySnapshot = BsonSerializer.Deserialize<Inventory>(session.inventory.ToBson());
        try
        {
            AssignFurnitureIds(session.player.Dorm, created);
            foreach ((int itemId, int count) in costs)
                session.inventory.Do(itemId, -count);
            session.player.Dorm.Furniture.RemoveAll(furniture => consumedIds.Contains(furniture.Id));
            session.player.Dorm.Furniture.AddRange(created);
            Unlock(session.player.Dorm, created);
            session.inventory.SaveChecked();
            session.player.SaveChecked();
        }
        catch
        {
            session.player.Dorm = snapshot;
            session.inventory.Items = inventorySnapshot.Items;
            session.inventory.AppliedRewardClaims = inventorySnapshot.AppliedRewardClaims;
            try { session.inventory.SaveChecked(); } catch { }
            session.SendResponse(new RemouldFurnitureResponse { Code = DormRequestDataInvalid }, packet.Id);
            return;
        }
        TaskModule.RecordTableDrivenProgress(session, [(29007, null, created.Count)], includeDormDecor: true);
        List<Item> changedItems = costs.Keys
            .Select(id => session.inventory.Items.FirstOrDefault(item => item.Id == id))
            .OfType<Item>()
            .ToList();
        if (changedItems.Count > 0)
            session.SendPush(new NotifyItemDataList { ItemDataList = changedItems });
        session.SendResponse(new RemouldFurnitureResponse
        {
            RemovedIds = consumedIds,
            FurnitureList = created.Select(Furniture).ToList()
        }, packet.Id);
    }

    [RequestPacketHandler("FurnitureRemakeRequest")]
    public static void FurnitureRemakeRequestHandler(Session session, Packet.Request packet)
    {
        FurnitureRemakeRequest request = packet.Deserialize<FurnitureRemakeRequest>();
        List<int> remakeIds = request.FurnitureIds ?? [];
        long cost = (long)request.CostA + request.CostB + request.CostC;
        if (!OwnedUnlockedFurniture(session.player.Dorm, remakeIds, Config().GetValueOrDefault("DormMaxRemakeCount", 1), out List<PlayerDormFurniture> old) || request.CostA < 0 || request.CostB < 0 || request.CostC < 0 || cost <= 0 || cost * old.Count > int.MaxValue)
        { session.SendResponse(new FurnitureRemakeResponse { Code = DormRequestDataInvalid }, packet.Id); return; }

        int totalCost = (int)(cost * old.Count);
        List<RewardGoodsTable> rewards = old.SelectMany(RemakeRewards).ToList();
        int refund = rewards.Where(reward => reward.TemplateId == Inventory.FurnitureCoin).Sum(reward => reward.Count);
        int netCost = Math.Max(0, totalCost - refund);
        if ((session.inventory.Items.FirstOrDefault(item => item.Id == Inventory.FurnitureCoin)?.Count ?? 0) < netCost) { session.SendResponse(new FurnitureRemakeResponse { Code = DormRequestDataInvalid }, packet.Id); return; }
        List<PlayerDormFurniture> remade = [];
        foreach (PlayerDormFurniture furniture in old)
        {
            FurnitureTable? config = FurnitureData.Value.Furniture.FirstOrDefault(row => row.Id == furniture.ConfigId);
            if (config is null || !CanRemake(furniture, config.TypeId, (int)cost) || GenerateFurniture(config.TypeId, (int)cost, [request.CostA, request.CostB, request.CostC], null) is not PlayerDormFurniture next) { session.SendResponse(new FurnitureRemakeResponse { Code = DormRequestDataInvalid }, packet.Id); return; }
            next.ConfigId = furniture.ConfigId; next.DormitoryId = furniture.DormitoryId; next.X = furniture.X; next.Y = furniture.Y; next.Angle = furniture.Angle; remade.Add(next);
        }
        PlayerDormState dorm = BsonSerializer.Deserialize<PlayerDormState>(session.player.Dorm.ToBson());
        Inventory inventory = BsonSerializer.Deserialize<Inventory>(session.inventory.ToBson());
        try
        {
            AssignFurnitureIds(session.player.Dorm, remade);
            session.inventory.Do(Inventory.FurnitureCoin, -netCost);
            session.player.Dorm.Furniture.RemoveAll(entry => old.Any(value => value.Id == entry.Id));
            session.player.Dorm.Furniture.AddRange(remade);
            Unlock(session.player.Dorm, remade);
            RewardApplicationResult? grant = rewards.Count == 0 ? null : RewardHandler.ApplyRewardsOnceAndPersist(
                [new RewardGrant($"dorm-remake:{session.player.PlayerData.Id}:{string.Join(",", old.Select(value => value.Id).Order())}", rewards)],
                session);
            if (refund > 0) session.inventory.Do(Inventory.FurnitureCoin, -refund);
            bool affectsRoom = remade.Any(entry => entry.DormitoryId > 0);
            if (affectsRoom) RecalculateRecovery(session);
            session.inventory.SaveChecked();
            session.player.SaveChecked();
            session.SendPush(new NotifyItemDataList { ItemDataList = [session.inventory.Items.First(item => item.Id == Inventory.FurnitureCoin)] });
            grant?.SendPushes(session);
            if (affectsRoom) SendCharacterRecovery(session);
            session.SendResponse(new FurnitureRemakeResponse { RemovedIds = old.Select(entry => entry.Id).ToList(), FurnitureList = remade.Select(Furniture).ToList(), RewardGoods = grant?.RewardGoods ?? [], Count = netCost }, packet.Id);
        }
        catch
        {
            session.player.Dorm = dorm;
            session.inventory.Items = inventory.Items;
            session.inventory.AppliedRewardClaims = inventory.AppliedRewardClaims;
            try { session.inventory.SaveChecked(); } catch { }
            session.SendResponse(new FurnitureRemakeResponse { Code = DormRequestDataInvalid }, packet.Id);
        }
    }

    [RequestPacketHandler("SetFurnitureOptLockRequest")]
    public static void SetFurnitureOptLockRequestHandler(Session session, Packet.Request packet)
    {
        SetFurnitureOptLockRequest request = packet.Deserialize<SetFurnitureOptLockRequest>();
        PlayerDormFurniture? furniture = session.player.Dorm.Furniture.FirstOrDefault(entry => entry.Id == request.FurnitureId);
        if (furniture is null) { session.SendResponse(new SetFurnitureOptLockResponse { Code = DormRequestDataInvalid }, packet.Id); return; }
        furniture.IsLocked = request.IsLocked; session.player.Save(); session.SendResponse(new SetFurnitureOptLockResponse { FurnitureId = furniture.Id }, packet.Id);
    }

    private static bool OwnedFreeFurniture(PlayerDormState dorm, List<int> ids, int max, out List<PlayerDormFurniture> furniture)
    {
        furniture = ids.Distinct().Select(id => dorm.Furniture.FirstOrDefault(entry => entry.Id == id)).OfType<PlayerDormFurniture>().ToList();
        return ids.Count > 0 && ids.Count <= max && furniture.Count == ids.Count && furniture.All(entry => !entry.IsLocked && entry.DormitoryId <= 0);
    }
    private static bool OwnedUnlockedFurniture(PlayerDormState dorm, List<int> ids, int max, out List<PlayerDormFurniture> furniture)
    {
        furniture = ids.Distinct().Select(id => dorm.Furniture.FirstOrDefault(entry => entry.Id == id)).OfType<PlayerDormFurniture>().ToList();
        return ids.Count > 0 && ids.Count <= max && furniture.Count == ids.Count && furniture.All(entry => !entry.IsLocked);
    }
    private static bool CanStore(PlayerDormState dorm, List<PlayerDormFurniture> additions, int removed = 0) => dorm.Furniture.Count - removed + additions.Count <= Config().GetValueOrDefault("DormMaxTotalFurnitureCount", int.MaxValue);
    private static bool HasCosts(Session session, Dictionary<int, int> costs) => costs.All(cost => cost.Value >= 0 && session.inventory.Items.FirstOrDefault(item => item.Id == cost.Key)?.Count >= cost.Value);
    private static void AddCost(Dictionary<int, int> costs, int id, int count) { if (count < 0) throw new ArgumentOutOfRangeException(nameof(count)); costs[id] = checked(costs.GetValueOrDefault(id) + count); }
    private static void AssignFurnitureIds(PlayerDormState dorm, IEnumerable<PlayerDormFurniture> furniture) { foreach (PlayerDormFurniture entry in furniture) entry.Id = dorm.NextFurnitureId++; }
    private static void Unlock(PlayerDormState dorm, IEnumerable<PlayerDormFurniture> furniture) { foreach (uint id in furniture.Select(entry => entry.ConfigId).Distinct()) if (!dorm.FurnitureUnlocks.Contains(id)) dorm.FurnitureUnlocks.Add(id); }
    private static DormFurnitureData Furniture(PlayerDormFurniture value) => new() { Id = value.Id, ConfigId = value.ConfigId, X = value.X, Y = value.Y, Angle = value.Angle, DormitoryId = value.DormitoryId, Addition = value.Addition, AttrList = value.AttrList, BaseAttrList = value.BaseAttrList, IsLocked = value.IsLocked };
    internal static bool CanGrantFurnitureReward(PlayerDormState dorm, int rewardId, int count) =>
        TryPrepareFurnitureReward(dorm, rewardId, count, out _);

    internal static bool TryGrantFurnitureReward(Session session, int rewardId, int count)
    {
        if (!TryPrepareFurnitureReward(session.player.Dorm, rewardId, count, out PlayerDormFurniture template)) return false;
        List<PlayerDormFurniture> additions = Enumerable.Range(0, count).Select(_ => new PlayerDormFurniture
        {
            ConfigId = template.ConfigId,
            DormitoryId = 0,
            Addition = template.Addition,
            AttrList = template.AttrList.ToList(),
            BaseAttrList = template.BaseAttrList.ToList(),
            IsLocked = template.IsLocked
        }).ToList();
        AssignFurnitureIds(session.player.Dorm, additions);
        session.player.Dorm.Furniture.AddRange(additions);
        Unlock(session.player.Dorm, additions);
        return true;
    }

    private static bool TryPrepareFurnitureReward(PlayerDormState dorm, int rewardId, int count, out PlayerDormFurniture template)
    {
        template = null!;
        if (count <= 0
            || (long)dorm.NextFurnitureId + count - 1 > int.MaxValue
            || (long)dorm.Furniture.Count + count > Config().GetValueOrDefault("DormMaxTotalFurnitureCount", int.MaxValue))
            return false;
        FurnitureTables tables = FurnitureData.Value;
        FurnitureRewardTable? reward = tables.Rewards.FirstOrDefault(row => row.Id == rewardId);
        FurnitureTable? config = reward is null ? null : tables.Furniture.FirstOrDefault(row => row.Id == reward.FurnitureId);
        FurnitureExtraAttrTable? extra = reward is null ? null : tables.ExtraAttrs.FirstOrDefault(row => row.Id == reward.ExtraAttrId);
        FurnitureBaseAttrTable? baseAttr = extra is null ? null : tables.BaseAttrs.FirstOrDefault(row => row.Id == extra.BaseAttrId);
        if (config is null || extra is null || baseAttr is null) return false;
        List<int> bases = extra.AttrIds.Take(3).Concat(Enumerable.Repeat(0, 3)).Take(3).ToList();
        template = new PlayerDormFurniture
        {
            ConfigId = (uint)config.Id,
            Addition = reward!.AdditionId,
            AttrList = Split(baseAttr.Value, bases).ToList(),
            BaseAttrList = bases,
            IsLocked = config.IsDefaultLocked == 1
        };
        return true;
    }

    private static PlayerDormFurniture? GenerateFurniture(int type, int cost, List<int> bases, FurnitureRewardTable? fixedReward)
    {
        FurnitureTables tables = FurnitureData.Value;
        FurnitureCreateAttrTable? create = tables.CreateAttrs.FirstOrDefault(row => row.FurnitureType == type && row.MinConsume == cost);
        List<FurnitureTable> candidates = fixedReward is null ? tables.Furniture.Where(row => row.TypeId == type && row.GainType == 1).ToList() : tables.Furniture.Where(row => row.Id == fixedReward.FurnitureId).ToList();
        if (create is null || candidates.Count == 0) return null;
        FurnitureTable config = candidates[Random.Shared.Next(candidates.Count)];
        int total = Weighted(create.AttrTotal, create.AttrWeight); int[] split = Split(total, bases); int addition = fixedReward?.AdditionId ?? RollAddition(tables, config.RandomGroupId > 0 ? config.RandomGroupId : 1, 0);
        return new PlayerDormFurniture { ConfigId = (uint)config.Id, Addition = addition, AttrList = split.ToList(), BaseAttrList = bases.Take(3).Concat(Enumerable.Repeat(0, 3)).Take(3).ToList(), IsLocked = config.IsDefaultLocked == 1 };
    }
    private static int BaseQuality(FurnitureTables tables, int typeId, int baseScore) =>
        tables.Levels.FirstOrDefault(row => row.FurnitureType == typeId && baseScore >= (row.MinScore ?? 0) && baseScore < row.MaxScore)?.Quality ?? 2;
    private static int RollAddition(FurnitureTables tables, int groupId, int minQuality)
    {
        if (groupId <= 0) return 0;
        List<FurnitureAdditionalAttrTable> candidates = tables.AdditionalAttrs
            .Where(row => row.GroupId == groupId && row.Weight is > 0 && (minQuality <= 0 || row.QualityType >= minQuality))
            .ToList();
        if (candidates.Count == 0 && minQuality > 0)
            candidates = tables.AdditionalAttrs.Where(row => row.GroupId == groupId && row.Weight is > 0).ToList();
        if (candidates.Count == 0) return 0;
        return Weighted(candidates.Select(row => row.AttributeId).ToList(), candidates.Select(row => row.Weight!.Value).ToList());
    }
    private static int Weighted(List<int> values, List<int> weights) { int total = weights.Sum(); if (total <= 0 || values.Count == 0) return values.FirstOrDefault(); int value = Random.Shared.Next(total); for (int index = 0; index < values.Count && index < weights.Count; index++) { value -= weights[index]; if (value < 0) return values[index]; } return values[^1]; }
    private static int[] Split(int total, List<int> bases) { int[] result = [0, 0, 0]; int sum = bases.Take(3).Sum(); if (sum <= 0) { result[0] = total; return result; } int left = total; for (int index = 0; index < 3; index++) { result[index] = index == 2 ? left : total * bases.ElementAtOrDefault(index) / sum; left -= result[index]; } return result; }
    private static bool CanRemake(PlayerDormFurniture furniture, int type, int cost) { FurnitureCreateAttrTable? row = FurnitureData.Value.CreateAttrs.FirstOrDefault(value => value.FurnitureType == type && value.MinConsume == cost); return row is not null && furniture.AttrList.Sum() - row.ExtraAttrTotal <= row.AttrTotal.Max(); }
    private static IEnumerable<RewardGoodsTable> DecomposeRewards(PlayerDormFurniture furniture) { FurnitureTable? config = FurnitureData.Value.Furniture.FirstOrDefault(row => row.Id == furniture.ConfigId); if (config is null) return []; int score = Score(furniture); FurnitureLevelTable? level = FurnitureData.Value.Levels.Where(row => row.FurnitureType == config.TypeId && score >= (row.MinScore ?? 0) && score < row.MaxScore).FirstOrDefault(); return level?.ReturnId is int id ? RewardHandler.GetRewardGoods(id) : []; }
    private static IEnumerable<RewardGoodsTable> RemakeRewards(PlayerDormFurniture furniture)
    {
        List<RewardGoodsTable> rewards = DecomposeRewards(furniture).ToList();
        if (rewards.Where(reward => reward.TemplateId == Inventory.FurnitureCoin).Sum(reward => reward.Count) < furniture.BaseAttrList.Sum()) return rewards;
        FurnitureTable? config = FurnitureData.Value.Furniture.FirstOrDefault(row => row.Id == furniture.ConfigId);
        FurnitureLevelTable? level = config is null ? null : FurnitureData.Value.Levels.FirstOrDefault(row => row.FurnitureType == config.TypeId && furniture.AttrList.Sum() >= (row.MinScore ?? 0) && furniture.AttrList.Sum() < row.MaxScore);
        return level?.ReturnId is int id ? RewardHandler.GetRewardGoods(id) : rewards;
    }
    private static int Score(PlayerDormFurniture furniture) { FurnitureAdditionalAttrTable? addition = FurnitureData.Value.AdditionalAttrs.FirstOrDefault(row => row.AttributeId == furniture.Addition); return furniture.AttrList.Sum() + (addition?.AddScore ?? 0); }
}
