using AscNet.Common.Database;
using AscNet.Common.MsgPack;

namespace AscNet.GameServer.Handlers;

public static partial class DlcRelinkModule
{
    [RequestPacketHandler("DlcRelinkWearEquipRequest")]
    public static void HandleWearEquip(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkWearEquipRequest>();
        if (!EnsureCanModifyBuild(session, out int buildErr))
        {
            session.SendResponse(new DlcRelinkWearEquipResponse { Code = buildErr }, packet.Id);
            return;
        }

        var state = EnsureState(session.player, Clock(), out _);
        if (!state.Characters.TryGetValue(req.CharacterId, out var ch))
        {
            session.SendResponse(new DlcRelinkWearEquipResponse { Code = CodeRelinkCharacterDataNotFound }, packet.Id);
            return;
        }
        if (req.SlotIndex is < 1 or > MaxEquipSlotIndex)
        {
            session.SendResponse(new DlcRelinkWearEquipResponse { Code = CodeRelinkEquipSlotNotExist }, packet.Id);
            return;
        }

        var equip = state.Equips.FirstOrDefault(e => e.Uid == req.EquipUid);
        if (equip is null)
        {
            session.SendResponse(new DlcRelinkWearEquipResponse { Code = CodeRelinkEquipNotOwned }, packet.Id);
            return;
        }
        if (!Equips.Value.TryGetValue(equip.TemplateId, out var equipCfg))
        {
            session.SendResponse(new DlcRelinkWearEquipResponse { Code = CodeRelinkEquipTemplateNotFound }, packet.Id);
            return;
        }
        if (equipCfg.Type != req.SlotIndex)
        {
            session.SendResponse(new DlcRelinkWearEquipResponse { Code = CodeRelinkEquipSlotNotMatch }, packet.Id);
            return;
        }

        var touchedChars = new HashSet<int> { ch.CharacterId };
        // Unequip from any other character or slot currently wearing this equip.
        foreach (var (_, other) in state.Characters)
        {
            var toRemove = other.Equip.Where(kv => kv.Value == equip.Uid).Select(kv => kv.Key).ToList();
            foreach (int slot in toRemove)
            {
                other.Equip.Remove(slot);
                touchedChars.Add(other.CharacterId);
            }
        }

        ch.Equip[req.SlotIndex] = equip.Uid;
        equip.IsDiscarded = false;
        session.player.Save();

        session.SendPush(new NotifyDlcRelinkCharacterData
        {
            Character = touchedChars.Select(id => BuildCharacterDto(state.Characters[id])).ToList()
        });
        SyncRoomPlayerIfInRoom(session, state);

        session.SendResponse(new DlcRelinkWearEquipResponse { Code = CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcRelinkWearMultiEquipRequest")]
    public static void HandleWearMultiEquip(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkWearMultiEquipRequest>();
        if (!EnsureCanModifyBuild(session, out int buildErr))
        {
            session.SendResponse(new DlcRelinkWearMultiEquipResponse { Code = buildErr }, packet.Id);
            return;
        }

        var state = EnsureState(session.player, Clock(), out _);
        if (!state.Characters.TryGetValue(req.CharacterId, out var ch))
        {
            session.SendResponse(new DlcRelinkWearMultiEquipResponse { Code = CodeRelinkCharacterDataNotFound }, packet.Id);
            return;
        }

        var map = req.SlotId2EquipUid ?? new Dictionary<int, long>();
        foreach (var (slot, uid) in map)
        {
            if (slot is < 1 or > MaxEquipSlotIndex)
            {
                session.SendResponse(new DlcRelinkWearMultiEquipResponse { Code = CodeRelinkEquipSlotNotExist }, packet.Id);
                return;
            }
            if (uid <= 0)
                continue;

            var equip = state.Equips.FirstOrDefault(e => e.Uid == uid);
            if (equip is null)
            {
                session.SendResponse(new DlcRelinkWearMultiEquipResponse { Code = CodeRelinkEquipNotOwned }, packet.Id);
                return;
            }
            if (!Equips.Value.TryGetValue(equip.TemplateId, out var cfg) || cfg.Type != slot)
            {
                session.SendResponse(new DlcRelinkWearMultiEquipResponse { Code = CodeRelinkEquipSlotNotMatch }, packet.Id);
                return;
            }
        }

        var touchedChars = new HashSet<int> { ch.CharacterId };
        foreach (var (slot, uid) in map)
        {
            if (uid <= 0)
            {
                ch.Equip.Remove(slot);
                continue;
            }

            foreach (var (_, other) in state.Characters)
            {
                var toRemove = other.Equip.Where(kv => kv.Value == uid).Select(kv => kv.Key).ToList();
                foreach (int oldSlot in toRemove)
                {
                    other.Equip.Remove(oldSlot);
                    touchedChars.Add(other.CharacterId);
                }
            }

            ch.Equip[slot] = uid;
            var equip = state.Equips.First(e => e.Uid == uid);
            equip.IsDiscarded = false;
        }

        session.player.Save();

        session.SendPush(new NotifyDlcRelinkCharacterData
        {
            Character = touchedChars.Select(id => BuildCharacterDto(state.Characters[id])).ToList()
        });
        SyncRoomPlayerIfInRoom(session, state);

        session.SendResponse(new DlcRelinkWearMultiEquipResponse { Code = CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcRelinkUnwearEquipRequest")]
    public static void HandleUnwearEquip(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkUnwearEquipRequest>();
        if (!EnsureCanModifyBuild(session, out int buildErr))
        {
            session.SendResponse(new DlcRelinkUnwearEquipResponse { Code = buildErr }, packet.Id);
            return;
        }

        var state = EnsureState(session.player, Clock(), out _);
        if (!state.Characters.TryGetValue(req.CharacterId, out var ch))
        {
            session.SendResponse(new DlcRelinkUnwearEquipResponse { Code = CodeRelinkCharacterDataNotFound }, packet.Id);
            return;
        }
        if (req.SlotIndex is < 1 or > MaxEquipSlotIndex)
        {
            session.SendResponse(new DlcRelinkUnwearEquipResponse { Code = CodeRelinkEquipSlotNotExist }, packet.Id);
            return;
        }
        if (!ch.Equip.Remove(req.SlotIndex))
        {
            session.SendResponse(new DlcRelinkUnwearEquipResponse { Code = CodeRelinkEquipNotWorn }, packet.Id);
            return;
        }

        session.player.Save();

        session.SendPush(new NotifyDlcRelinkCharacterData
        {
            Character = new List<DlcRelinkCharacterData> { BuildCharacterDto(ch) }
        });
        SyncRoomPlayerIfInRoom(session, state);

        session.SendResponse(new DlcRelinkUnwearEquipResponse { Code = CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcRelinkLockEquipRequest")]
    public static void HandleLockEquip(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkLockEquipRequest>();
        var state = EnsureState(session.player, Clock(), out _);
        var equip = state.Equips.FirstOrDefault(e => e.Uid == req.EquipUid);
        if (equip is null)
        {
            session.SendResponse(new DlcRelinkLockEquipResponse { Code = CodeRelinkEquipNotOwned }, packet.Id);
            return;
        }
        if (equip.IsLocked)
        {
            session.SendResponse(new DlcRelinkLockEquipResponse { Code = CodeRelinkEquipAlreadyLocked }, packet.Id);
            return;
        }

        equip.IsLocked = true;
        equip.IsDiscarded = false;
        session.player.Save();

        session.SendResponse(new DlcRelinkLockEquipResponse { Code = CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcRelinkUnlockEquipRequest")]
    public static void HandleUnlockEquip(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkUnlockEquipRequest>();
        var state = EnsureState(session.player, Clock(), out _);
        var equip = state.Equips.FirstOrDefault(e => e.Uid == req.EquipUid);
        if (equip is null)
        {
            session.SendResponse(new DlcRelinkUnlockEquipResponse { Code = CodeRelinkEquipNotOwned }, packet.Id);
            return;
        }
        if (!equip.IsLocked)
        {
            session.SendResponse(new DlcRelinkUnlockEquipResponse { Code = CodeRelinkEquipUnlocked }, packet.Id);
            return;
        }

        equip.IsLocked = false;
        session.player.Save();

        session.SendResponse(new DlcRelinkUnlockEquipResponse { Code = CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcRelinkSetEquipModRuleRequest")]
    public static void HandleSetEquipModRule(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkSetEquipModRuleRequest>();
        var state = EnsureState(session.player, Clock(), out _);
        if (req.Settings is null || req.Settings.Count == 0)
        {
            session.SendResponse(new DlcRelinkSetEquipModRuleResponse { Code = CodeRelinkMatchParamError }, packet.Id);
            return;
        }

        foreach (var setting in req.Settings)
        {
            if (setting.RuleType is not (EquipRuleLock or EquipRuleDiscard))
            {
                session.SendResponse(new DlcRelinkSetEquipModRuleResponse { Code = CodeRelinkMatchParamError }, packet.Id);
                return;
            }
        }

        foreach (var setting in req.Settings)
        {
            state.EquipsMarkSettings[setting.RuleType] = new DlcRelinkEquipMarkSettingRecord
            {
                EquipTypes = setting.EquipType,
                QualityTypes = setting.EquipQuality,
                FactorIds = setting.EquipFactorIds is not null ? new List<int>(setting.EquipFactorIds.Distinct()) : new List<int>()
            };
        }

        session.player.Save();
        session.SendResponse(new DlcRelinkSetEquipModRuleResponse { Code = CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcRelinkEquipDiscardSignRequest")]
    public static void HandleEquipDiscardSign(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkEquipDiscardSignRequest>();
        var state = EnsureState(session.player, Clock(), out _);
        var equip = state.Equips.FirstOrDefault(e => e.Uid == req.EquipUid);
        if (equip is null)
        {
            session.SendResponse(new DlcRelinkEquipDiscardSignResponse { Code = CodeRelinkEquipNotOwned }, packet.Id);
            return;
        }

        equip.IsDiscarded = req.Sign;
        if (req.Sign)
            equip.IsLocked = false;
        session.player.Save();

        session.SendResponse(new DlcRelinkEquipDiscardSignResponse { Code = CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcRelinkRecordEquipPresetRequest")]
    public static void HandleRecordEquipPreset(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkRecordEquipPresetRequest>();
        var state = EnsureState(session.player, Clock(), out _);

        int beginId = ConfigInt("EquipPresetBeginId", 0, 1);
        int maxNum = ConfigInt("EquipPresetMaxNum", 0, 20);
        int maxNameLen = ConfigInt("EquipPresetNameMaxLength", 0, 10);

        if (req.EquipPresetId < beginId || req.EquipPresetId >= beginId + maxNum)
        {
            session.SendResponse(new DlcRelinkRecordEquipPresetResponse { Code = CodeRelinkEquipPresetNotFound }, packet.Id);
            return;
        }

        string name = (req.Name ?? string.Empty).Trim();
        if (name.Length > maxNameLen)
        {
            session.SendResponse(new DlcRelinkRecordEquipPresetResponse { Code = CodeRelinkEquipPresetNameTooLong }, packet.Id);
            return;
        }

        var presetMap = new Dictionary<int, long>();
        if (req.EquipPreset is not null)
        {
            foreach (var (slot, uid) in req.EquipPreset)
            {
                if (slot is < 1 or > MaxEquipSlotIndex)
                {
                    session.SendResponse(new DlcRelinkRecordEquipPresetResponse { Code = CodeRelinkEquipSlotNotExist }, packet.Id);
                    return;
                }
                if (uid <= 0)
                    continue;
                var equip = state.Equips.FirstOrDefault(e => e.Uid == uid);
                if (equip is null)
                {
                    session.SendResponse(new DlcRelinkRecordEquipPresetResponse { Code = CodeRelinkEquipNotOwned }, packet.Id);
                    return;
                }
                if (!Equips.Value.TryGetValue(equip.TemplateId, out var equipCfg) || equipCfg.Type != slot)
                {
                    session.SendResponse(new DlcRelinkRecordEquipPresetResponse { Code = CodeRelinkEquipSlotNotMatch }, packet.Id);
                    return;
                }
                presetMap[slot] = uid;
            }
        }

        state.EquipPresets[req.EquipPresetId] = new DlcRelinkEquipPresetRecord
        {
            Slot2EquipUid = presetMap,
            Name = name
        };

        session.player.Save();
        PushEquipPresets(session, state);
        session.SendResponse(new DlcRelinkRecordEquipPresetResponse { Code = CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcRelinkDeleteEquipPresetRequest")]
    public static void HandleDeleteEquipPreset(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkDeleteEquipPresetRequest>();
        var state = EnsureState(session.player, Clock(), out _);
        if (!state.EquipPresets.Remove(req.EquipPresetId))
        {
            session.SendResponse(new DlcRelinkDeleteEquipPresetResponse { Code = CodeRelinkEquipPresetNotFound }, packet.Id);
            return;
        }

        session.player.Save();
        PushEquipPresets(session, state);
        session.SendResponse(new DlcRelinkDeleteEquipPresetResponse { Code = CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcRelinkUseEquipPresetRequest")]
    public static void HandleUseEquipPreset(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkUseEquipPresetRequest>();
        if (!EnsureCanModifyBuild(session, out int buildErr))
        {
            session.SendResponse(new DlcRelinkUseEquipPresetResponse { Code = buildErr }, packet.Id);
            return;
        }

        var state = EnsureState(session.player, Clock(), out _);
        if (!state.Characters.TryGetValue(req.CharacterId, out var ch))
        {
            session.SendResponse(new DlcRelinkUseEquipPresetResponse { Code = CodeRelinkCharacterDataNotFound }, packet.Id);
            return;
        }
        if (!state.EquipPresets.TryGetValue(req.EquipPresetId, out var preset))
        {
            session.SendResponse(new DlcRelinkUseEquipPresetResponse { Code = CodeRelinkEquipPresetNotFound }, packet.Id);
            return;
        }

        var touchedChars = new HashSet<int> { ch.CharacterId };
        ch.Equip.Clear();
        foreach (var (slot, uid) in preset.Slot2EquipUid)
        {
            if (slot is < 1 or > MaxEquipSlotIndex || uid <= 0)
                continue;
            var equip = state.Equips.FirstOrDefault(e => e.Uid == uid);
            if (equip is null)
                continue;
            if (!Equips.Value.TryGetValue(equip.TemplateId, out var equipCfg) || equipCfg.Type != slot)
                continue;

            foreach (var (_, other) in state.Characters)
            {
                var toRemove = other.Equip.Where(kv => kv.Value == uid).Select(kv => kv.Key).ToList();
                foreach (int oldSlot in toRemove)
                {
                    other.Equip.Remove(oldSlot);
                    touchedChars.Add(other.CharacterId);
                }
            }

            ch.Equip[slot] = uid;
            equip.IsDiscarded = false;
        }

        session.player.Save();
        session.SendPush(new NotifyDlcRelinkCharacterData
        {
            Character = touchedChars.Select(id => BuildCharacterDto(state.Characters[id])).ToList()
        });
        SyncRoomPlayerIfInRoom(session, state);

        session.SendResponse(new DlcRelinkUseEquipPresetResponse { Code = CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcRelinkPinEquipPresetRequest")]
    public static void HandlePinEquipPreset(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkPinEquipPresetRequest>();
        var state = EnsureState(session.player, Clock(), out _);
        if (!state.EquipPresets.TryGetValue(req.EquipPresetId, out var pinnedPreset))
        {
            session.SendResponse(new DlcRelinkPinEquipPresetResponse { Code = CodeRelinkEquipPresetNotFound }, packet.Id);
            return;
        }

        int beginId = ConfigInt("EquipPresetBeginId", 0, 1);
        if (req.EquipPresetId > beginId)
        {
            var reordered = new Dictionary<int, DlcRelinkEquipPresetRecord>();
            reordered[beginId] = pinnedPreset;
            foreach (var (id, rec) in state.EquipPresets)
            {
                if (id == req.EquipPresetId)
                    continue;
                int targetKey = id >= beginId && id < req.EquipPresetId ? id + 1 : id;
                reordered[targetKey] = rec;
            }
            state.EquipPresets = reordered;
        }

        session.player.Save();
        PushEquipPresets(session, state);
        session.SendResponse(new DlcRelinkPinEquipPresetResponse { Code = CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcRelinkEquipComposeRequest")]
    public static void HandleEquipCompose(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkEquipComposeRequest>();
        if (!EnsureCanModifyBuild(session, out int buildErr))
        {
            session.SendResponse(new DlcRelinkEquipComposeResponse { Code = buildErr }, packet.Id);
            return;
        }

        var state = EnsureState(session.player, Clock(), out _);
        if (req.Count <= 0 || req.Count > 100)
        {
            session.SendResponse(new DlcRelinkEquipComposeResponse { Code = CodeRelinkEquipComposeCountIllegal }, packet.Id);
            return;
        }
        if (!Composes.Value.TryGetValue(req.ComposeId, out var composeCfg))
        {
            session.SendResponse(new DlcRelinkEquipComposeResponse { Code = CodeRelinkEquipComposeTemplateNotFound }, packet.Id);
            return;
        }
        if (composeCfg.Condition > 0 && !IsConditionSatisfied(session, state, composeCfg.Condition))
        {
            session.SendResponse(new DlcRelinkEquipComposeResponse { Code = CodeRelinkEquipComposeNotUnlocked }, packet.Id);
            return;
        }
        if (!ComposePools.Value.TryGetValue(composeCfg.EquipPoolId, out var poolCfg)
            || poolCfg.EquipIds is null
            || poolCfg.EquipIds.Count == 0)
        {
            session.SendResponse(new DlcRelinkEquipComposeResponse { Code = CodeRelinkEquipComposePoolTemplateNotFound }, packet.Id);
            return;
        }
        if (req.EquipType is < 0 or > MaxEquipSlotIndex)
        {
            session.SendResponse(new DlcRelinkEquipComposeResponse { Code = CodeRelinkEquipTypeNotFound }, packet.Id);
            return;
        }
        if (req.SelectedFactorId > 0)
        {
            if (req.EquipType <= 0)
            {
                session.SendResponse(new DlcRelinkEquipComposeResponse { Code = CodeRelinkTargetingComposeNeedEquipType }, packet.Id);
                return;
            }
            int targetCond = ConfigInt("TargetingComposeConsumeConditionIds");
            if (targetCond > 0 && !IsConditionSatisfied(session, state, targetCond))
            {
                session.SendResponse(new DlcRelinkEquipComposeResponse { Code = CodeRelinkEquipComposeNotUnlocked }, packet.Id);
                return;
            }
        }

        int maxBag = ConfigInt("EquipMaxNum", 0, 1000);
        if (state.Equips.Count + req.Count > maxBag)
        {
            session.SendResponse(new DlcRelinkEquipComposeResponse { Code = CodeRelinkEquipBagIsFull }, packet.Id);
            return;
        }

        // Filter eligible candidate equipment templates from the authoritative ComposePool.
        var candidates = new List<int>();
        foreach (int equipId in poolCfg.EquipIds)
        {
            if (!Equips.Value.TryGetValue(equipId, out var eCfg))
                continue;
            if (req.EquipType > 0 && eCfg.Type != req.EquipType)
                continue;
            if (req.SelectedFactorId > 0 && eCfg.MainFactorId != req.SelectedFactorId)
                continue;
            candidates.Add(equipId);
        }
        if (candidates.Count == 0)
        {
            session.SendResponse(new DlcRelinkEquipComposeResponse { Code = CodeRelinkNoEquipToCompose }, packet.Id);
            return;
        }

        // Accumulate costs: base + optional EquipType + optional SelectedFactorId, multiplied by Count.
        var totalCosts = new Dictionary<int, int>();
        AccumulatePairCosts(totalCosts, composeCfg.ConsumeIds, composeCfg.ConsumeCounts, req.Count);
        if (req.EquipType > 0)
            AccumulatePairCosts(totalCosts, composeCfg.EquipTypeConsumeIds, composeCfg.EquipTypeConsumeCounts, req.Count);
        if (req.SelectedFactorId > 0)
            AccumulatePairCosts(totalCosts, composeCfg.TargetingConsumeIds, composeCfg.TargetingConsumeCounts, req.Count);

        foreach (var (itemId, cost) in totalCosts)
        {
            if (!HasCost(session, state, itemId, cost))
            {
                int err = IsRelinkItem(itemId) ? CodeRelinkItemCountNotEnough : CodeRelinkNotEnoughCoin;
                session.SendResponse(new DlcRelinkEquipComposeResponse { Code = err }, packet.Id);
                return;
            }
        }

        var changedRelink = new Dictionary<int, int>();
        var changedInv = new List<Item>();
        ConsumeCosts(session, state, totalCosts, changedRelink, changedInv);

        // AscNet policy (missing-retail): uniform draw from filtered ComposePool + weighted MainFactorLevel roll.
        var rng = CreateDeterministicRng(session.player.PlayerData.Id, state.NextEquipUid, req.ComposeId);
        var createdDtos = new List<DlcRelinkEquipData>();
        var rewardGoodsList = new List<DlcRelinkRewardGoods>();

        for (int i = 0; i < req.Count; i++)
        {
            int chosenTemplateId = candidates[rng.Next(candidates.Count)];
            var created = CreateEquipRecord(state, chosenTemplateId, rng);
            createdDtos.Add(BuildEquipDto(created));
            rewardGoodsList.Add(new DlcRelinkRewardGoods
            {
                EquipUid = created.Uid
            });
        }

        session.player.Save();
        FlushItemPushes(session, changedRelink, changedInv);
        session.SendPush(new NotifyDlcRelinkNewEquip { EquipDatas = createdDtos });

        session.SendResponse(new DlcRelinkEquipComposeResponse
        {
            Code = CodeSuccess,
            EquipRewardGoodsList = rewardGoodsList
        }, packet.Id);
    }

    [RequestPacketHandler("DlcRelinkEquipBreakRequest")]
    public static void HandleEquipBreak(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkEquipBreakRequest>();
        if (!EnsureCanModifyBuild(session, out int buildErr))
        {
            session.SendResponse(new DlcRelinkEquipBreakResponse { Code = buildErr }, packet.Id);
            return;
        }

        var state = EnsureState(session.player, Clock(), out _);
        if (req.EquipUidList is null || req.EquipUidList.Count == 0)
        {
            session.SendResponse(new DlcRelinkEquipBreakResponse { Code = CodeRelinkEquipNotOwned }, packet.Id);
            return;
        }

        var distinctUids = req.EquipUidList.Distinct().ToList();
        var targets = new List<DlcRelinkEquipRecord>(distinctUids.Count);
        var wornUids = CollectAllWornEquipUids(state);
        var rewardMap = new Dictionary<int, int>();

        foreach (long uid in distinctUids)
        {
            var equip = state.Equips.FirstOrDefault(e => e.Uid == uid);
            if (equip is null)
            {
                session.SendResponse(new DlcRelinkEquipBreakResponse { Code = CodeRelinkEquipNotOwned }, packet.Id);
                return;
            }
            if (equip.IsLocked)
            {
                session.SendResponse(new DlcRelinkEquipBreakResponse { Code = CodeRelinkEquipAlreadyLocked }, packet.Id);
                return;
            }
            if (wornUids.Contains(uid))
            {
                session.SendResponse(new DlcRelinkEquipBreakResponse { Code = CodeRelinkEquipAlreadyWorn }, packet.Id);
                return;
            }
            if (!Equips.Value.TryGetValue(equip.TemplateId, out var eCfg)
                || !Breaks.Value.TryGetValue(eCfg.BreakId, out var breakCfg))
            {
                session.SendResponse(new DlcRelinkEquipBreakResponse { Code = CodeRelinkEquipBreakTemplateNotFound }, packet.Id);
                return;
            }

            AccumulatePairCosts(rewardMap, breakCfg.OutputId, breakCfg.FixOutputCount, 1);

            foreach (var (_, slot) in equip.AttributeSlots)
            {
                var firstAttr = slot.Attributes.FirstOrDefault();
                if (firstAttr is null)
                    continue;
                if (!Equips.Value.TryGetValue(firstAttr.EquipTemplate, out var srcCfg)
                    || !Breaks.Value.TryGetValue(srcCfg.BreakId, out var srcBreak))
                {
                    session.SendResponse(new DlcRelinkEquipBreakResponse { Code = CodeRelinkEquipBreakTemplateNotFound }, packet.Id);
                    return;
                }
                AccumulatePairCosts(rewardMap, srcBreak.OutputId, srcBreak.FactorOutputCount, 1);
            }

            targets.Add(equip);
        }

        var removeSet = new HashSet<long>(distinctUids);
        state.Equips.RemoveAll(e => removeSet.Contains(e.Uid));
        bool presetsChanged = RemoveEquipsFromPresets(state, removeSet);

        var changedRelink = new Dictionary<int, int>();
        var changedInv = new List<Item>();
        var rewardGoodsList = new List<DlcRelinkRewardGoods>();
        GrantItems(session, state, rewardMap, changedRelink, changedInv, rewardGoodsList);

        session.player.Save();
        FlushItemPushes(session, changedRelink, changedInv);
        session.SendPush(new NotifyDlcRelinkRemoveEquip { EquipUids = distinctUids });
        if (presetsChanged)
            PushEquipPresets(session, state);

        session.SendResponse(new DlcRelinkEquipBreakResponse
        {
            Code = CodeSuccess,
            BreakRewardGoodsList = rewardGoodsList
        }, packet.Id);
    }

    [RequestPacketHandler("DlcRelinkEquipAbsorbRequest")]
    public static void HandleEquipAbsorb(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkEquipAbsorbRequest>();
        if (!EnsureCanModifyBuild(session, out int buildErr))
        {
            session.SendResponse(new DlcRelinkEquipAbsorbResponse { Code = buildErr }, packet.Id);
            return;
        }

        var state = EnsureState(session.player, Clock(), out _);
        var mainEquip = state.Equips.FirstOrDefault(e => e.Uid == req.EquipUid);
        if (mainEquip is null)
        {
            session.SendResponse(new DlcRelinkEquipAbsorbResponse { Code = CodeRelinkEquipNotOwned }, packet.Id);
            return;
        }
        if (!Equips.Value.TryGetValue(mainEquip.TemplateId, out var mainCfg))
        {
            session.SendResponse(new DlcRelinkEquipAbsorbResponse { Code = CodeRelinkEquipTemplateNotFound }, packet.Id);
            return;
        }

        int maxDeputySlots = GetEquipMaxDeputySlotCount(mainEquip.TemplateId);
        if (maxDeputySlots <= 0)
        {
            session.SendResponse(new DlcRelinkEquipAbsorbResponse { Code = CodeRelinkMainEquipNotAllowAbsorb }, packet.Id);
            return;
        }
        if (mainEquip.AttributeSlots.Count >= maxDeputySlots)
        {
            session.SendResponse(new DlcRelinkEquipAbsorbResponse { Code = CodeRelinkFactorSlotIsMax }, packet.Id);
            return;
        }

        if (req.AbsorbEquipList is null || req.AbsorbEquipList.Count == 0)
        {
            session.SendResponse(new DlcRelinkEquipAbsorbResponse { Code = CodeRelinkAbsorbEquipIsEmpty }, packet.Id);
            return;
        }
        const int MaxAbsorbEquipCount = 2;
        if (req.AbsorbEquipList.Count > MaxAbsorbEquipCount)
        {
            session.SendResponse(new DlcRelinkEquipAbsorbResponse { Code = CodeRelinkAbsorbEquipOverLimit }, packet.Id);
            return;
        }

        // Resolve optional catalyst substrate effects from DlcRelinkItem + DlcRelinkAbsorbMaterialEffect.
        int doubleProbBonus = 0;
        int factorLevelUpProb = 0;
        int factorLevelUpDelta = 0;
        int inheritSlotLimit = 0;
        bool resetFactorLevel = false;

        if (req.MaterialId > 0)
        {
            if (!RelinkItemsTable.Value.TryGetValue(req.MaterialId, out var matCfg) || matCfg.Type != ItemTypeEquipMaterial)
            {
                session.SendResponse(new DlcRelinkEquipAbsorbResponse { Code = CodeRelinkItemTemplateNotFound }, packet.Id);
                return;
            }
            if (!HasCost(session, state, req.MaterialId, 1))
            {
                session.SendResponse(new DlcRelinkEquipAbsorbResponse { Code = CodeRelinkItemCountNotEnough }, packet.Id);
                return;
            }
            if (matCfg.Params is not null)
            {
                foreach (int effectId in matCfg.Params)
                {
                    if (!AbsorbEffects.Value.TryGetValue(effectId, out var eff))
                        continue;
                    int p0 = eff.Params is { Count: > 0 } ? eff.Params[0] : 0;
                    int p1 = eff.Params is { Count: > 1 } ? eff.Params[1] : 0;
                    switch (eff.EffectType)
                    {
                        case AbsorbEffectDoubleProb:
                            doubleProbBonus += p0;
                            break;
                        case AbsorbEffectFactorLevelUp:
                            factorLevelUpProb = p0;
                            factorLevelUpDelta = p1;
                            break;
                        case AbsorbEffectInheritSlot:
                            inheritSlotLimit += p0;
                            break;
                        case AbsorbEffectResetFactorLevel:
                            resetFactorLevel = true;
                            break;
                    }
                }
            }
        }

        var wornUids = CollectAllWornEquipUids(state);
        var seenAbsorb = new HashSet<long>();
        var absorbedRecords = new List<(DlcRelinkEquipRecord Record, List<int> InheritSlots)>();
        int totalInheritRequested = 0;

        foreach (var absorbInfo in req.AbsorbEquipList)
        {
            if (absorbInfo.EquipUid == mainEquip.Uid)
            {
                session.SendResponse(new DlcRelinkEquipAbsorbResponse { Code = CodeRelinkEquipCannotAbsorbSelf }, packet.Id);
                return;
            }
            if (!seenAbsorb.Add(absorbInfo.EquipUid))
            {
                session.SendResponse(new DlcRelinkEquipAbsorbResponse { Code = CodeRelinkAbsorbEquipDuplicated }, packet.Id);
                return;
            }

            var subEquip = state.Equips.FirstOrDefault(e => e.Uid == absorbInfo.EquipUid);
            if (subEquip is null)
            {
                session.SendResponse(new DlcRelinkEquipAbsorbResponse { Code = CodeRelinkEquipNotOwned }, packet.Id);
                return;
            }
            if (subEquip.IsLocked)
            {
                session.SendResponse(new DlcRelinkEquipAbsorbResponse { Code = CodeRelinkEquipAlreadyLocked }, packet.Id);
                return;
            }
            if (wornUids.Contains(subEquip.Uid))
            {
                session.SendResponse(new DlcRelinkEquipAbsorbResponse { Code = CodeRelinkEquipAlreadyWorn }, packet.Id);
                return;
            }
            if (!Equips.Value.TryGetValue(subEquip.TemplateId, out var subCfg) || subCfg.Type != mainCfg.Type)
            {
                session.SendResponse(new DlcRelinkEquipAbsorbResponse { Code = CodeRelinkAbsorbedEquipTypeNotMatch }, packet.Id);
                return;
            }

            var inheritSlots = absorbInfo.InheritSlotsIndex ?? new List<int>();
            var seenSlotIndices = new HashSet<int>();
            foreach (int slotIdx in inheritSlots)
            {
                if (!seenSlotIndices.Add(slotIdx))
                {
                    session.SendResponse(new DlcRelinkEquipAbsorbResponse { Code = CodeRelinkMatchParamError }, packet.Id);
                    return;
                }
                if (slotIdx == MainFactorInheritSlotIndex)
                {
                    if (subEquip.MainFactors.Count == 0)
                    {
                        session.SendResponse(new DlcRelinkEquipAbsorbResponse { Code = CodeRelinkFactorSlotNoFactor }, packet.Id);
                        return;
                    }
                }
                else if (!subEquip.AttributeSlots.TryGetValue(slotIdx, out var subSlot) || subSlot.Attributes.Count == 0)
                {
                    session.SendResponse(new DlcRelinkEquipAbsorbResponse { Code = CodeRelinkInheritFactorSlotNotExist }, packet.Id);
                    return;
                }
            }
            totalInheritRequested += inheritSlots.Count;
            absorbedRecords.Add((subEquip, inheritSlots));
        }

        bool isSelfChoose = inheritSlotLimit > 0;
        if (totalInheritRequested > inheritSlotLimit)
        {
            session.SendResponse(new DlcRelinkEquipAbsorbResponse { Code = CodeRelinkAbsorbMaterialInheritNumNotEnough }, packet.Id);
            return;
        }
        if (isSelfChoose && totalInheritRequested <= 0)
        {
            session.SendResponse(new DlcRelinkEquipAbsorbResponse { Code = CodeRelinkMatchParamError }, packet.Id);
            return;
        }

        int emptyDeputySlots = maxDeputySlots - mainEquip.AttributeSlots.Count;
        int requiredNewSlots = isSelfChoose ? totalInheritRequested : 1;
        if (requiredNewSlots > emptyDeputySlots)
        {
            session.SendResponse(new DlcRelinkEquipAbsorbResponse { Code = CodeRelinkEquipSlotNotEnough }, packet.Id);
            return;
        }

        int coinPerEquip = ConfigInt("AbsorbConsumeCounts", mainCfg.Quality - 1, 0);
        int totalCoinCost = coinPerEquip * absorbedRecords.Count;
        var costs = new Dictionary<int, int>();
        if (totalCoinCost > 0)
            costs[GameplayCoinItemId] = totalCoinCost;
        if (req.MaterialId > 0)
            costs[req.MaterialId] = 1;

        foreach (var (itemId, count) in costs)
        {
            if (!HasCost(session, state, itemId, count))
            {
                int err = IsRelinkItem(itemId) ? CodeRelinkItemCountNotEnough : CodeRelinkNotEnoughCoin;
                session.SendResponse(new DlcRelinkEquipAbsorbResponse { Code = err }, packet.Id);
                return;
            }
        }

        // AscNet policy (missing-retail): build transferred deputy attribute slots using catalyst rules & quality weights.
        var rng = CreateDeterministicRng(session.player.PlayerData.Id, mainEquip.Uid, absorbedRecords.Count + req.MaterialId);
        int baseDoubleWeight = EquipQualities.Value.TryGetValue(mainCfg.Quality, out var qCfg) ? qCfg.AbsorbFactorWeight : 4000;
        int effectiveDoubleWeight = Math.Clamp(baseDoubleWeight + doubleProbBonus, 0, 10000);

        void ApplyCatalystLevelEffects(DlcRelinkEquipAttributeRecord attr)
        {
            if (resetFactorLevel && Equips.Value.TryGetValue(attr.EquipTemplate, out var attrEquipCfg))
                attr.Level = RollMainFactorLevel(attrEquipCfg, rng);

            if (factorLevelUpProb > 0 && rng.Next(10000) < factorLevelUpProb)
            {
                int maxLv = GetMaxMainFactorLevel(attr.EquipTemplate, out _);
                if (maxLv > 0)
                    attr.Level = factorLevelUpDelta < 0 ? maxLv : Math.Min(maxLv, attr.Level + factorLevelUpDelta);
            }
        }

        var newFactorSlots = new List<DlcRelinkEquipAttributeSlot>();
        int nextSlotIndex = mainEquip.AttributeSlots.Count > 0 ? mainEquip.AttributeSlots.Keys.Max() + 1 : 1;

        if (isSelfChoose)
        {
            foreach (var (subEquip, inheritSlots) in absorbedRecords)
            {
                foreach (int slotIdx in inheritSlots)
                {
                    var slotRec = new DlcRelinkEquipAttributeSlotRecord();
                    if (slotIdx == MainFactorInheritSlotIndex)
                    {
                        foreach (var mf in subEquip.MainFactors)
                        {
                            var cloned = CloneAttribute(mf);
                            ApplyCatalystLevelEffects(cloned);
                            slotRec.Attributes.Add(cloned);
                        }
                    }
                    else if (subEquip.AttributeSlots.TryGetValue(slotIdx, out var sSlot))
                    {
                        foreach (var attr in sSlot.Attributes)
                        {
                            var cloned = CloneAttribute(attr);
                            ApplyCatalystLevelEffects(cloned);
                            slotRec.Attributes.Add(cloned);
                        }
                    }

                    if (slotRec.Attributes.Count > 0)
                    {
                        mainEquip.AttributeSlots[nextSlotIndex++] = slotRec;
                        newFactorSlots.Add(new DlcRelinkEquipAttributeSlot
                        {
                            Attributes = slotRec.Attributes.Select(BuildEquipAttrDto).ToList()
                        });
                    }
                }
            }
        }
        else
        {
            // Collect all candidate traits across every fodder equip so EffectType=1 double-trait consolidation works even on 1 fodder equip.
            var candidateAttrs = new List<DlcRelinkEquipAttributeRecord>();
            foreach (var (subEquip, _) in absorbedRecords)
            {
                foreach (var mf in subEquip.MainFactors)
                    candidateAttrs.Add(CloneAttribute(mf));
                foreach (var (_, sSlot) in subEquip.AttributeSlots.OrderBy(kv => kv.Key))
                {
                    foreach (var attr in sSlot.Attributes)
                        candidateAttrs.Add(CloneAttribute(attr));
                }
            }

            // Deterministic Fisher-Yates shuffle over all collected candidate traits.
            for (int i = candidateAttrs.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                (candidateAttrs[i], candidateAttrs[j]) = (candidateAttrs[j], candidateAttrs[i]);
            }

            if (candidateAttrs.Count > 0)
            {
                var slotRec = new DlcRelinkEquipAttributeSlotRecord();
                var first = candidateAttrs[0];
                ApplyCatalystLevelEffects(first);
                slotRec.Attributes.Add(first);

                if (candidateAttrs.Count >= 2 && rng.Next(10000) < effectiveDoubleWeight)
                {
                    var second = candidateAttrs[1];
                    ApplyCatalystLevelEffects(second);
                    slotRec.Attributes.Add(second);
                }

                mainEquip.AttributeSlots[nextSlotIndex++] = slotRec;
                newFactorSlots.Add(new DlcRelinkEquipAttributeSlot
                {
                    Attributes = slotRec.Attributes.Select(BuildEquipAttrDto).ToList()
                });
            }
        }

        mainEquip.IsDiscarded = false;
        RecalculateEquipAbility(mainEquip);

        var removedUids = absorbedRecords.Select(r => r.Record.Uid).ToList();
        var removeSet = new HashSet<long>(removedUids);
        state.Equips.RemoveAll(e => removeSet.Contains(e.Uid));
        bool presetsChanged = RemoveEquipsFromPresets(state, removeSet);

        var changedRelink = new Dictionary<int, int>();
        var changedInv = new List<Item>();
        ConsumeCosts(session, state, costs, changedRelink, changedInv);

        session.player.Save();
        FlushItemPushes(session, changedRelink, changedInv);
        session.SendPush(new NotifyDlcRelinkRemoveEquip { EquipUids = removedUids });
        if (presetsChanged)
            PushEquipPresets(session, state);
        SyncRoomPlayerIfInRoom(session, state);

        session.SendResponse(new DlcRelinkEquipAbsorbResponse
        {
            Code = CodeSuccess,
            EquipData = BuildEquipDto(mainEquip),
            NewFactorSlots = newFactorSlots
        }, packet.Id);
    }

    [RequestPacketHandler("DlcRelinkEquipRemoveFactorRequest")]
    public static void HandleEquipRemoveFactor(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkEquipRemoveFactorRequest>();
        if (!EnsureCanModifyBuild(session, out int buildErr))
        {
            session.SendResponse(new DlcRelinkEquipRemoveFactorResponse { Code = buildErr }, packet.Id);
            return;
        }

        var state = EnsureState(session.player, Clock(), out _);
        var equip = state.Equips.FirstOrDefault(e => e.Uid == req.Uid);
        if (equip is null)
        {
            session.SendResponse(new DlcRelinkEquipRemoveFactorResponse { Code = CodeRelinkEquipNotOwned }, packet.Id);
            return;
        }
        if (equip.AttributeSlots.Count == 0)
        {
            session.SendResponse(new DlcRelinkEquipRemoveFactorResponse { Code = CodeRelinkDeputyFactorIsEmpty }, packet.Id);
            return;
        }
        if (!equip.AttributeSlots.ContainsKey(req.SlotId))
        {
            session.SendResponse(new DlcRelinkEquipRemoveFactorResponse { Code = CodeRelinkFactorSlotNotFind }, packet.Id);
            return;
        }

        int quality = Equips.Value.TryGetValue(equip.TemplateId, out var eCfg) ? eCfg.Quality : 1;
        int costId = ConfigInt("RemoveFactorConsumeId", 0, GameplayCoinItemId);
        int costCount = ConfigInt("RemoveFactorConsumeCounts", quality - 1, 0);
        if (costCount > 0 && !HasCost(session, state, costId, costCount))
        {
            session.SendResponse(new DlcRelinkEquipRemoveFactorResponse { Code = CodeRelinkNotEnoughCoin }, packet.Id);
            return;
        }

        var changedRelink = new Dictionary<int, int>();
        var changedInv = new List<Item>();
        if (costCount > 0)
            ConsumeCosts(session, state, new Dictionary<int, int> { [costId] = costCount }, changedRelink, changedInv);

        equip.AttributeSlots.Remove(req.SlotId);
        // Reindex remaining deputy slots contiguously 1..N.
        var ordered = equip.AttributeSlots.OrderBy(kv => kv.Key).Select(kv => kv.Value).ToList();
        equip.AttributeSlots.Clear();
        for (int i = 0; i < ordered.Count; i++)
            equip.AttributeSlots[i + 1] = ordered[i];

        RecalculateEquipAbility(equip);
        session.player.Save();
        FlushItemPushes(session, changedRelink, changedInv);
        SyncRoomPlayerIfInRoom(session, state);

        session.SendResponse(new DlcRelinkEquipRemoveFactorResponse
        {
            Code = CodeSuccess,
            EquipData = BuildEquipDto(equip)
        }, packet.Id);
    }

    // ---- Internal Helpers ----

    private static void PushEquipPresets(Session session, PlayerDlcRelinkState state)
    {
        var map = new Dictionary<int, DlcRelinkEquipPreset>();
        foreach (var (id, preset) in state.EquipPresets)
            map[id] = BuildEquipPresetDto(preset);

        session.SendPush(new NotifyDlcRelinkEquipPreset
        {
            EquipPresetSets = map
        });
    }

    private static HashSet<long> CollectAllWornEquipUids(PlayerDlcRelinkState state)
    {
        var set = new HashSet<long>();
        foreach (var (_, ch) in state.Characters)
        {
            foreach (var (_, uid) in ch.Equip)
            {
                if (uid > 0)
                    set.Add(uid);
            }
        }
        return set;
    }

    private static bool RemoveEquipsFromPresets(PlayerDlcRelinkState state, HashSet<long> removedUids)
    {
        bool changed = false;
        foreach (var (_, preset) in state.EquipPresets)
        {
            var slots = preset.Slot2EquipUid.Where(kv => removedUids.Contains(kv.Value)).Select(kv => kv.Key).ToList();
            foreach (int slot in slots)
            {
                preset.Slot2EquipUid.Remove(slot);
                changed = true;
            }
        }
        return changed;
    }

    private static void AccumulatePairCosts(Dictionary<int, int> target, List<int>? ids, List<int>? counts, int multiplier)
    {
        if (ids is null || counts is null || multiplier <= 0)
            return;
        int len = Math.Min(ids.Count, counts.Count);
        for (int i = 0; i < len; i++)
        {
            int id = ids[i];
            int count = counts[i] * multiplier;
            if (id > 0 && count > 0)
                target[id] = target.GetValueOrDefault(id, 0) + count;
        }
    }

    private static DlcRelinkEquipAttributeRecord CloneAttribute(DlcRelinkEquipAttributeRecord src) => new()
    {
        FactorId = src.FactorId,
        Level = src.Level,
        EquipTemplate = src.EquipTemplate,
        IsActive = src.IsActive,
        SecondFactors = src.SecondFactors.Select(CloneAttribute).ToList()
    };

    private static Random CreateDeterministicRng(long playerId, long saltA, long saltB)
    {
        unchecked
        {
            int seed = (int)(playerId * 397L ^ saltA * 31L ^ saltB * 17L ^ 0x5A17C3);
            return new Random(seed);
        }
    }
}
