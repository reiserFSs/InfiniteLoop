using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers.BigWorld;
using AscNet.Table.V2.share.dlcworld.dlcrelink;
using MessagePack;

namespace AscNet.GameServer.Handlers.DlcFight;

internal static class DlcFightRelinkAttribs
{
    private static readonly Dictionary<string, int> AttribNameToId = new(StringComparer.Ordinal)
    {
        ["Life"] = 0,
        ["Attack"] = 1,
        ["AttackIntensity"] = 2,
        ["Defense"] = 3,
        ["DefensePierceP"] = 4,
        ["CritP"] = 5,
        ["CritResistanceP"] = 6,
        ["CritDmgRateP"] = 7,
        ["CritDmgRateReductionP"] = 8,
        ["ShieldEfficiencyP"] = 9,
        ["ShieldAmpP"] = 10,
        ["ShieldReductionP"] = 11,
        ["ShieldGainBonusP"] = 12,
        ["ShieldGainReductionP"] = 13,
        ["SignalSkillDmgAmpP"] = 29,
        ["CoreSkillDmgAmpP"] = 30,
        ["NormalAtkDmgAmpP"] = 31,
        ["ExSkillDmgAmpP"] = 32,
        ["HuntSkillDmgAmpP"] = 33,
        ["DmgReduction"] = 67,
        ["BlockReduction"] = 69,
        ["Attack1AmpP"] = 70,
        ["Attack2AmpP"] = 71,
        ["Attack3AmpP"] = 72,
        ["Attack4AmpP"] = 73,
        ["Attack5AmpP"] = 74,
        ["Attack6AmpP"] = 75,
        ["Attack7AmpP"] = 76,
        ["DmgLimitP"] = 77,
        ["BonusDmgP"] = 81,
        ["WeakAmpP"] = 82,
        ["HealAmpP"] = 83,
        ["BreakDmg"] = 84,
        ["BreakDmgP"] = 85,
        ["BreakGauge"] = 86,
        ["BreakGaugeRecoveryRateP"] = 87,
        ["BreakGaugeReductionCOE"] = 88,
        ["CooldownReduction"] = 99,
        ["RelinkChainSkillAmpP"] = 102,
        ["BonusDmgP2"] = 103,
        ["BonusDmgP3"] = 104,
        ["DefenseReductionP"] = 105,
        ["AnyDmgAmpP"] = 109,
        ["AnyDmgAmpP2"] = 116,
    };

    private static readonly Lazy<Dictionary<(int CharacterId, int Level), DlcRelinkCharacterLevelTable>> CharacterLevels = new(() =>
        TableReaderV2.Parse<DlcRelinkCharacterLevelTable>().ToDictionary(r => (r.CharacterId, r.Level)));

    private static readonly Lazy<Dictionary<(int TalentId, int Level), DlcRelinkTalentTable>> Talents = new(() =>
        TableReaderV2.Parse<DlcRelinkTalentTable>().ToDictionary(r => (r.TalentId, r.Level)));

    private static readonly Lazy<Dictionary<int, DlcRelinkFactorDescTable>> FactorDescs = new(() =>
        TableReaderV2.Parse<DlcRelinkFactorDescTable>().ToDictionary(r => r.Id));

    private static readonly Lazy<Dictionary<(int FactorId, int Level), DlcRelinkFactorTable>> Factors = new(() =>
        TableReaderV2.Parse<DlcRelinkFactorTable>().ToDictionary(r => (r.FactorId, r.Level)));

    internal readonly record struct AdditiveAttrib(int AttribType, int Value, int Percent);

    internal static List<AdditiveAttrib> ComputeAdditiveAttribs(DlcRoomWorldNpcData? npcData)
    {
        var totals = new Dictionary<int, (int Flat, int Percent)>();
        if (npcData is null)
            return new List<AdditiveAttrib>();

        void Add(string? name, int attrType, int amount)
        {
            if (amount == 0 || string.IsNullOrEmpty(name) || !AttribNameToId.TryGetValue(name, out int id))
                return;
            var cur = totals.GetValueOrDefault(id);
            if (attrType == 4)
                totals[id] = (cur.Flat, cur.Percent + amount);
            else
                totals[id] = (cur.Flat + amount, cur.Percent);
        }

        int charId = npcData.Character?.Id ?? 0;
        if (charId > 0 && npcData.Level > 0 && CharacterLevels.Value.TryGetValue((charId, npcData.Level), out var lvRow))
        {
            if (lvRow.AttributeNames is not null && lvRow.AttributeValues is not null)
            {
                int n = Math.Min(lvRow.AttributeNames.Count, lvRow.AttributeValues.Count);
                for (int i = 0; i < n; i++)
                    Add(lvRow.AttributeNames[i], 1, lvRow.AttributeValues[i]);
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
                if (!string.IsNullOrEmpty(tRow.AttributeName) && tRow.AttributeValue is > 0)
                    Add(tRow.AttributeName, tRow.AttributeType ?? 1, tRow.AttributeValue.Value);
            }
        }

        if (npcData.RelinkEquips is { Count: > 0 } equips)
        {
            void AddFactor(DlcRelinkEquipAttribute? attr)
            {
                if (attr is null || !attr.IsActive || attr.FactorId <= 0 || attr.Level <= 0)
                    return;
                if (!FactorDescs.Value.TryGetValue(attr.FactorId, out var desc))
                    return;
                if (!Factors.Value.TryGetValue((attr.FactorId, attr.Level), out var fRow))
                    return;
                if (fRow.Params != 0)
                    Add(desc.AttributeName, desc.AttributeType, fRow.Params);
            }

            foreach (var (_, equip) in equips)
            {
                if (equip is null)
                    continue;
                foreach (var mf in equip.MainFactors)
                    AddFactor(mf);
                foreach (var (_, slot) in equip.AttributeSlots)
                {
                    foreach (var attr in slot.Attributes)
                        AddFactor(attr);
                }
            }
        }

        var result = new List<AdditiveAttrib>(totals.Count);
        foreach (var (id, (flat, pct)) in totals.OrderBy(kv => kv.Key))
        {
            if (flat != 0 || pct != 0)
                result.Add(new AdditiveAttrib(id, flat, pct));
        }
        return result;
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
