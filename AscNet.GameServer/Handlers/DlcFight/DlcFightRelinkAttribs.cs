using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers.BigWorld;
using AscNet.Table.V2.share.dlcworld.dlcrelink;
using MessagePack;

namespace AscNet.GameServer.Handlers.DlcFight;

internal static class DlcFightRelinkAttribs
{
    private const int TalentEffectTypeAttribute = 1;
    private const int TalentEffectTypeMagic = 2;
    private const int FactorTypeMagic = 1;
    private const int FactorTypeAttribute = 2;
    private const int FactorLevelOverlyingUseMax = 2;

    private const int FactorAttrTypeOrigin = 1;
    private const int FactorAttrTypeBasePercentage = 2;
    private const int FactorAttrTypeExtraFixed = 3;
    private const int FactorAttrTypeExtraPercentage = 4;
    private const double PercentageDenominator = 10000.0;

    private static readonly Lazy<Dictionary<int, List<DlcRelinkCharacterTable>>> CharactersByCharId = new(() =>
        TableReaderV2.Parse<DlcRelinkCharacterTable>()
            .GroupBy(r => r.CharacterId)
            .ToDictionary(g => g.Key, g => g.OrderBy(r => r.StyleType).ToList()));

    private static readonly Lazy<Dictionary<(int CharacterId, int Level), DlcRelinkCharacterLevelTable>> CharacterLevels = new(() =>
        TableReaderV2.Parse<DlcRelinkCharacterLevelTable>().ToDictionary(r => (r.CharacterId, r.Level)));

    private static readonly Lazy<Dictionary<(int TalentId, int Level), DlcRelinkTalentTable>> Talents = new(() =>
        TableReaderV2.Parse<DlcRelinkTalentTable>().ToDictionary(r => (r.TalentId, r.Level)));

    private static readonly Lazy<Dictionary<int, DlcRelinkFactorDescTable>> FactorDescs = new(() =>
        TableReaderV2.Parse<DlcRelinkFactorDescTable>().ToDictionary(r => r.Id));

    private static readonly Lazy<Dictionary<(int FactorId, int Level), DlcRelinkFactorTable>> Factors = new(() =>
        TableReaderV2.Parse<DlcRelinkFactorTable>().ToDictionary(r => (r.FactorId, r.Level)));

    internal readonly record struct AdditiveAttrib(int AttribType, int Value, int Percent, int TotalValue);

    private struct AttrTypeBucket
    {
        public int Origin;
        public int BasePercentage;
        public int ExtraFixed;
        public int ExtraPercentage;

        public void Add(int attrType, int amount)
        {
            switch (attrType)
            {
                case FactorAttrTypeBasePercentage:
                    BasePercentage += amount;
                    break;
                case FactorAttrTypeExtraFixed:
                    ExtraFixed += amount;
                    break;
                case FactorAttrTypeExtraPercentage:
                    ExtraPercentage += amount;
                    break;
                default:
                    Origin += amount;
                    break;
            }
        }
    }

    internal static List<AdditiveAttrib> ComputeAdditiveAttribs(DlcRoomWorldNpcData? npcData, int npcTemplateId = 0)
    {
        if (npcData is null)
            return new List<AdditiveAttrib>();

        int resolvedNpcId = ResolveNpcTemplateId(npcData, npcTemplateId);
        var levelValues = new Dictionary<int, int>();
        var talentValues = new Dictionary<int, AttrTypeBucket>();
        var equipValues = new Dictionary<int, AttrTypeBucket>();
        var touchedAttribs = new HashSet<int>();

        int charId = npcData.Character?.Id ?? 0;
        if (charId > 0 && npcData.Level > 0 && CharacterLevels.Value.TryGetValue((charId, npcData.Level), out var lvRow))
        {
            if (lvRow.AttributeNames is not null && lvRow.AttributeValues is not null)
            {
                int n = Math.Min(lvRow.AttributeNames.Count, lvRow.AttributeValues.Count);
                for (int i = 0; i < n; i++)
                {
                    int amount = lvRow.AttributeValues[i];
                    if (amount == 0 || string.IsNullOrEmpty(lvRow.AttributeNames[i]))
                        continue;
                    if (!BigWorldModule.TryGetAttribIndex(lvRow.AttributeNames[i], out int attribId))
                        continue;
                    levelValues[attribId] = levelValues.GetValueOrDefault(attribId) + amount;
                    touchedAttribs.Add(attribId);
                }
            }
        }

        if (npcData.TalentTreeData?.Talents is { Count: > 0 } talentMap)
        {
            foreach (var (_, t) in talentMap)
            {
                if (t is null || t.State != DlcRelinkModule.TalentStateActive || t.Level <= 0)
                    continue;
                if (!Talents.Value.TryGetValue((t.TalentId, t.Level), out var tRow))
                    continue;
                if (tRow.EffectType != TalentEffectTypeAttribute)
                    continue;
                if (string.IsNullOrEmpty(tRow.AttributeName) || tRow.AttributeValue is not { } amount || amount == 0)
                    continue;
                if (!BigWorldModule.TryGetAttribIndex(tRow.AttributeName, out int attribId))
                    continue;

                var bucket = talentValues.GetValueOrDefault(attribId);
                bucket.Add(tRow.AttributeType ?? FactorAttrTypeOrigin, amount);
                talentValues[attribId] = bucket;
                touchedAttribs.Add(attribId);
            }
        }

        if (npcData.RelinkEquips is { Count: > 0 } equips)
        {
            foreach (var (factorId, rawLevel) in AccumulateFactorLevels(equips))
            {
                if (!FactorDescs.Value.TryGetValue(factorId, out var desc) || string.IsNullOrEmpty(desc.AttributeName))
                    continue;
                int clampedLevel = desc.MaxLevel > 0 ? Math.Min(rawLevel, desc.MaxLevel) : rawLevel;
                if (!Factors.Value.TryGetValue((factorId, clampedLevel), out var fRow))
                    continue;
                if (fRow.Type != FactorTypeAttribute || fRow.Params == 0)
                    continue;
                if (!BigWorldModule.TryGetAttribIndex(desc.AttributeName, out int attribId))
                    continue;

                var bucket = equipValues.GetValueOrDefault(attribId);
                bucket.Add(desc.AttributeType, fRow.Params);
                equipValues[attribId] = bucket;
                touchedAttribs.Add(attribId);
            }
        }

        // Compute exact 7.0 final values (matching xdlcrelinkcontrolattribute.lua ComputeTotalAttributeDict)
        // and fold them into flat additive deltas (Percent = 0) because XAttribAdditive.op_Multiply only scales
        // _origin rather than (base + level + flatOrigin).
        var result = new List<AdditiveAttrib>(touchedAttribs.Count);
        foreach (int attribId in touchedAttribs.OrderBy(id => id))
        {
            int baseValue = resolvedNpcId > 0 ? BigWorldModule.GetNpcBaseAttribValue(resolvedNpcId, attribId) : 0;
            int levelValue = levelValues.GetValueOrDefault(attribId);
            int baseSum = baseValue + levelValue;
            int talentDelta = talentValues.TryGetValue(attribId, out var tBucket)
                ? CalcAttributeValue(baseValue, levelValue, tBucket) - baseSum
                : 0;
            int equipDelta = equipValues.TryGetValue(attribId, out var eBucket)
                ? CalcAttributeValue(baseValue, levelValue, eBucket) - baseSum
                : 0;
            int totalValue = baseSum + talentDelta + equipDelta;
            int additiveDelta = totalValue - baseValue;
            if (additiveDelta != 0)
                result.Add(new AdditiveAttrib(attribId, additiveDelta, Percent: 0, TotalValue: totalValue));
        }

        return result;
    }

    /// <summary>
    /// Computes the authoritative <c>XWorldNpcData.MagicId2Level</c> map consumed by 7.0 <c>XNpc.ApplyNpcDataBornMagic</c>:
    /// active Potential skills (<c>DlcRelinkTalent.EffectType == 2</c>) and active magic equipment factors
    /// (<c>DlcRelinkFactor.Type == 1</c>), merging collisions with max level to match <c>XWorldNpcData.AddMagic</c>.
    /// </summary>
    internal static Dictionary<int, int> ComputeBornMagicLevels(DlcRoomWorldNpcData? npcData)
    {
        var result = new Dictionary<int, int>();
        if (npcData is null)
            return result;

        static void AddMagic(Dictionary<int, int> map, int magicId, int magicLevel)
        {
            if (magicId <= 0 || magicLevel <= 0)
                return;
            if (!map.TryGetValue(magicId, out int existing) || magicLevel > existing)
                map[magicId] = magicLevel;
        }

        if (npcData.TalentTreeData?.Talents is { Count: > 0 } talentMap)
        {
            foreach (var (_, t) in talentMap)
            {
                if (t is null || t.State != DlcRelinkModule.TalentStateActive || t.Level <= 0)
                    continue;
                if (!Talents.Value.TryGetValue((t.TalentId, t.Level), out var tRow))
                    continue;
                if (tRow.EffectType != TalentEffectTypeMagic || tRow.Params is not { Count: >= 1 })
                    continue;

                int magicId = tRow.Params[0];
                int magicLevel = tRow.Params.Count >= 2 && tRow.Params[1] > 0 ? tRow.Params[1] : t.Level;
                AddMagic(result, magicId, magicLevel);
            }
        }

        if (npcData.RelinkEquips is { Count: > 0 } equips)
        {
            foreach (var (factorId, rawLevel) in AccumulateFactorLevels(equips))
            {
                int maxLevel = FactorDescs.Value.TryGetValue(factorId, out var desc) ? desc.MaxLevel : 0;
                int clampedLevel = maxLevel > 0 ? Math.Min(rawLevel, maxLevel) : rawLevel;
                if (!Factors.Value.TryGetValue((factorId, clampedLevel), out var fRow))
                    continue;
                if (fRow.Type != FactorTypeMagic || fRow.Params <= 0)
                    continue;

                AddMagic(result, fRow.Params, clampedLevel);
            }
        }

        return result;
    }

    private static Dictionary<int, int> AccumulateFactorLevels(Dictionary<int, DlcRelinkEquipData> equips)
    {
        var factorLevels = new Dictionary<int, int>();

        void AccumulateFactorLevel(int factorId, int level)
        {
            if (factorId <= 0 || level <= 0)
                return;
            if (!factorLevels.TryGetValue(factorId, out int curLevel))
            {
                factorLevels[factorId] = level;
                return;
            }
            int overlyingType = FactorDescs.Value.TryGetValue(factorId, out var d) ? d.LevelOverlyingType : 1;
            factorLevels[factorId] = overlyingType == FactorLevelOverlyingUseMax
                ? Math.Max(curLevel, level)
                : curLevel + level;
        }

        void CollectFactor(DlcRelinkEquipAttribute? attr)
        {
            if (attr is null || !attr.IsActive || attr.FactorId <= 0 || attr.Level <= 0)
                return;
            AccumulateFactorLevel(attr.FactorId, attr.Level);
            if (attr.SecondFactors is { Count: > 0 } seconds)
            {
                // Per 7.0 xdlcrelinkcontrolattribute.lua, SecondFactors inherit the parent's Level.
                foreach (var sf in seconds)
                {
                    if (sf is null || !sf.IsActive || sf.FactorId <= 0)
                        continue;
                    AccumulateFactorLevel(sf.FactorId, attr.Level);
                }
            }
        }

        foreach (var (_, equip) in equips)
        {
            if (equip is null)
                continue;
            if (equip.MainFactors is { Count: > 0 } mainFactors)
            {
                foreach (var mf in mainFactors)
                    CollectFactor(mf);
            }
            if (equip.AttributeSlots is { Count: > 0 } slots)
            {
                foreach (var (_, slot) in slots)
                {
                    if (slot?.Attributes is not { Count: > 0 } attrs)
                        continue;
                    foreach (var attr in attrs)
                        CollectFactor(attr);
                }
            }
        }

        return factorLevels;
    }

    private static int CalcAttributeValue(int baseValue, int plainValue, AttrTypeBucket values)
    {
        double value =
            (baseValue * (1.0 + values.BasePercentage / PercentageDenominator) + plainValue + values.Origin)
            * (1.0 + values.ExtraPercentage / PercentageDenominator)
            + values.ExtraFixed;
        return (int)Math.Floor(value + 0.5);
    }

    private static int ResolveNpcTemplateId(DlcRoomWorldNpcData npcData, int npcTemplateId)
    {
        if (npcTemplateId > 0)
            return npcTemplateId;
        if (npcData.Id > 0)
            return npcData.Id;
        int charId = npcData.Character?.Id ?? 0;
        if (charId > 0 && CharactersByCharId.Value.TryGetValue(charId, out var styles) && styles.Count > 0)
        {
            int styleType = npcData.Character?.StyleType ?? 0;
            var matched = styleType > 0
                ? styles.FirstOrDefault(s => s.StyleType == styleType)
                : styles.FirstOrDefault(s => s.IsDefaultTag == 1);
            return (matched ?? styles[0]).NpcId;
        }
        return 0;
    }

    internal static byte[] BuildRpcAddAttribAdditiveArgs(int attribType, int value, int percent) =>
        BigWorldModule.Pack((ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(3);
            BigWorldXRpc.WriteInt(ref w, attribType);
            BigWorldXRpc.WriteInt(ref w, value);
            BigWorldXRpc.WriteInt(ref w, percent);
        });

    internal static byte[] BuildRpcSetEnergyArgs(int attribType, int value, int launcherId) =>
        BigWorldModule.Pack((ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(3);
            BigWorldXRpc.WriteInt(ref w, attribType);
            BigWorldXRpc.WriteInt(ref w, value);
            BigWorldXRpc.WriteInt(ref w, launcherId);
        });
}
