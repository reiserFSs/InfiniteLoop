using System.Globalization;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.Table.V2.client.teamrecommend;
using AscNet.Table.V2.share.character;
using AscNet.Table.V2.share.character.skill;
using AscNet.Table.V2.share.config;
using AscNet.Table.V2.share.equip;
using AscNet.Table.V2.share.partner;
using AscNet.Table.V2.share.teamrecommend;

namespace AscNet.GameServer.Handlers;

internal static class TeamRecommendProgress
{
    private static readonly string[] WeightKeys = ["CharacterOwn", "CharacterLevel", "CharacterSkill",
        "WeaponWear", "WeaponLevel", "WeaponResonance", "WeaponOverrun", "AwarenessWear",
        "AwarenessLevel", "AwarenessResonance", "AwarenessOverclock", "PartnerWear", "PartnerLevel"];
    private static readonly Lazy<Dictionary<string, int>> Weights = new(() =>
        TableReaderV2.Parse<TeamRecommendProgressWeightTable>()
            .ToDictionary(row => row.Key, row => row.Weight));
    private static readonly Lazy<bool> WeightsValid = new(() =>
    {
        Dictionary<string, int> weights = Weights.Value;
        for (int i = 0; i < WeightKeys.Length; i++)
            if (!weights.TryGetValue(WeightKeys[i], out int w) || w < 0)
                return false;
        return weights["CharacterLevel"] == 0 && weights["CharacterSkill"] == 0;
    });
    private static readonly Lazy<double> TargetFinishThreshold = new(() =>
        TableReaderV2.Parse<TeamRecommendConfigTable>()
            .Single(row => row.Key == "TargetFinishPercentage").Values[0]);
    private static readonly Lazy<int> MinEquipAwakeStar = new(() =>
        int.TryParse(TableReaderV2.Parse<ConfigTable>()
            .Find(row => row.Key == "MinEquipAwakeStar")?.Value, NumberStyles.Integer,
            CultureInfo.InvariantCulture, out int star) ? star : 0);
    private static readonly Lazy<Dictionary<int, EquipBreakThroughTable>> MaxEquipBreakThroughByEquipId = new(() =>
    {
        List<EquipBreakThroughTable> rows = TableReaderV2.Parse<EquipBreakThroughTable>();
        Dictionary<int, EquipBreakThroughTable> map = new(rows.Count / 3 + 16);
        for (int i = 0; i < rows.Count; i++)
        {
            EquipBreakThroughTable row = rows[i];
            if (!map.TryGetValue(row.EquipId, out EquipBreakThroughTable? cur) || row.Times > cur.Times)
                map[row.EquipId] = row;
        }
        return map;
    });
    private static readonly Lazy<Dictionary<int, PartnerBreakThroughTable>> MaxPartnerBreakThroughByPartnerId = new(() =>
    {
        List<PartnerBreakThroughTable> rows = TableReaderV2.Parse<PartnerBreakThroughTable>();
        Dictionary<int, PartnerBreakThroughTable> map = new(rows.Count / 3 + 16);
        for (int i = 0; i < rows.Count; i++)
        {
            PartnerBreakThroughTable row = rows[i];
            if (!map.TryGetValue(row.PartnerId, out PartnerBreakThroughTable? cur) || row.BreakTimes > cur.BreakTimes)
                map[row.PartnerId] = row;
        }
        return map;
    });
    private static readonly Lazy<Dictionary<int, int>> SuitCharacterTypeBySuitId = new(() =>
    {
        List<EquipTable> rows = TableReaderV2.Parse<EquipTable>();
        Dictionary<int, int> map = new(256);
        for (int i = 0; i < rows.Count; i++)
        {
            EquipTable row = rows[i];
            if (row.SuitId > 0)
                map.TryAdd(row.SuitId, row.CharacterType);
        }
        return map;
    });
    private static readonly Lazy<Dictionary<int, bool>> EquipCanResonateById = new(() =>
    {
        List<EquipResonanceTable> rows = TableReaderV2.Parse<EquipResonanceTable>();
        Dictionary<int, bool> map = new(rows.Count);
        for (int i = 0; i < rows.Count; i++)
        {
            EquipResonanceTable r = rows[i];
            bool can = HasPositive(r.AttribPoolId) || HasPositive(r.CharacterSkillPoolId) || HasPositive(r.WeaponSkillPoolId);
            map[r.Id] = can;
        }
        return map;
    });

    private static bool HasPositive(List<int> list)
    {
        for (int i = 0; i < list.Count; i++)
            if (list[i] > 0) return true;
        return false;
    }

    internal static bool MeetsFinishThreshold(Session session, int characterId, TeamRecommendTargetState target)
    {
        double? progress = Calculate(session, characterId, target);
        return progress * 100 >= TargetFinishThreshold.Value;
    }

    internal static bool HasAnyTargetMeetingFinishThreshold(Session session)
    {
        if (session.character.TeamRecommendFinishEvents.Count > 0)
            return true;
        foreach ((int characterId, TeamRecommendTargetState target) in session.character.TeamRecommendTargets)
            if (MeetsFinishThreshold(session, characterId, target))
                return true;
        return false;
    }

    internal static bool MeetsFinishThresholdForBaseCharacter(Session session, int characterId, int baseCharacterId)
    {
        if (baseCharacterId <= 0 || characterId <= 0)
            return false;
        IReadOnlyDictionary<int, TeamRecommendBaseCharacterTable> baseChars =
            TableReaderV2.GetOrBuildIndex<TeamRecommendBaseCharacterTable, int>("Id", static r => r.Id);
        if (!baseChars.TryGetValue(baseCharacterId, out TeamRecommendBaseCharacterTable? cfg) || cfg.CharacterId != characterId)
            return false;
        double? progress = CalculateCore(session, characterId, cfg, finalSkillIds: false);
        return progress * 100 >= TargetFinishThreshold.Value;
    }

    internal static double? Calculate(Session session, int characterId, TeamRecommendTargetState target)
    {
        if (target.BaseCharacterId > 0 && (target.TeamCfgId > 0 || target.BaseFormationId > 0))
            return null;
        TeamRecommendBaseCharacterTable? cfg;
        if (target.BaseCharacterId > 0)
        {
            IReadOnlyDictionary<int, TeamRecommendBaseCharacterTable> baseChars =
                TableReaderV2.GetOrBuildIndex<TeamRecommendBaseCharacterTable, int>("Id", static r => r.Id);
            cfg = baseChars.TryGetValue(target.BaseCharacterId, out TeamRecommendBaseCharacterTable? found) && found.CharacterId == characterId
                ? found
                : null;
        }
        else if (target.TeamCfgId > 0 && target.BaseFormationId > 0)
        {
            cfg = ResolveFormation(characterId, target);
        }
        else if (target.TeamCfgId > 0 && target.TargetFormation is not null)
        {
            cfg = FromSnapshot(target.TargetFormation, characterId);
        }
        else
        {
            cfg = null;
        }
        // Snapshot targets already carry final character-skill ids; authored rows carry pool ids.
        bool finalSkillIds = target.BaseCharacterId <= 0 && target.BaseFormationId <= 0;
        if (cfg is null || characterId <= 0) return null;
        return CalculateCore(session, characterId, cfg, finalSkillIds);
    }

    private static double? CalculateCore(Session session, int characterId, TeamRecommendBaseCharacterTable cfg, bool finalSkillIds)
    {
        if (!WeightsValid.Value) return null;
        Dictionary<string, int> weights = Weights.Value;

        double earned = 0, total = 0;
        void Add(string key, double fraction)
        {
            int weight = weights[key];
            total += weight;
            earned += weight * fraction;
        }

        bool owns = false;
        List<CharacterData> chars = session.character.Characters;
        for (int i = 0; i < chars.Count; i++)
        {
            if (chars[i].Id == characterId)
            {
                owns = true;
                break;
            }
        }
        Add("CharacterOwn", owns ? 1 : 0);
        Add("CharacterLevel", 0);
        Add("CharacterSkill", 0);

        IReadOnlyDictionary<int, EquipTable> equipById = TableReaderV2.GetOrBuildIndex<EquipTable, int>("Id", static r => r.Id);
        // Single pass over character.Equips to collect worn items for sites 0..6 and detect per-site ambiguity.
        EquipData? worn0 = null, worn1 = null, worn2 = null, worn3 = null, worn4 = null, worn5 = null, worn6 = null;
        int ambiguousMask = 0;
        List<EquipData> allEquips = session.character.Equips;
        for (int i = 0; i < allEquips.Count; i++)
        {
            EquipData eq = allEquips[i];
            if (eq.CharacterId != characterId || eq.IsRecycle) continue;
            if (!equipById.TryGetValue((int)eq.TemplateId, out EquipTable? eqRow)) continue;
            int site = eqRow.Site;
            switch (site)
            {
                case 0: if (worn0 is not null) ambiguousMask |= 1; else worn0 = eq; break;
                case 1: if (worn1 is not null) ambiguousMask |= 2; else worn1 = eq; break;
                case 2: if (worn2 is not null) ambiguousMask |= 4; else worn2 = eq; break;
                case 3: if (worn3 is not null) ambiguousMask |= 8; else worn3 = eq; break;
                case 4: if (worn4 is not null) ambiguousMask |= 16; else worn4 = eq; break;
                case 5: if (worn5 is not null) ambiguousMask |= 32; else worn5 = eq; break;
                case 6: if (worn6 is not null) ambiguousMask |= 64; else worn6 = eq; break;
            }
        }

        if (cfg.WeaponId > 0)
        {
            if (!equipById.TryGetValue(cfg.WeaponId, out EquipTable? weaponTemplate) || weaponTemplate.Site != 0) return null;
            if ((ambiguousMask & 1) != 0) return null;
            EquipData? weapon = worn0;
            bool worn = weapon?.TemplateId == cfg.WeaponId;
            Add("WeaponWear", worn ? 1 : 0);
            Add("WeaponLevel", worn && IsMaxEquip(weapon!) ? 1 : 0);

            int targetCount = 0, matched = 0;
            Dictionary<(int Type, int Skill), int>? actual = null;
            if (worn && weaponTemplate.Star != 5)
                actual = Resonances(weapon!, characterId);
            List<int> wrSkills = cfg.WeaponResonanceSkillIds;
            List<int> wrTypes = cfg.WeaponResonanceTypes;
            for (int slot = 0; slot < 3; slot++)
            {
                int skill = slot < wrSkills.Count ? wrSkills[slot] : 0;
                int type = slot < wrTypes.Count ? wrTypes[slot] : 0;
                if (skill <= 0 || type <= 0) continue;
                targetCount++;
                if (!worn) continue;
                if (weaponTemplate.Star == 5)
                {
                    List<ResonanceInfo>? resInfo = weapon!.ResonanceInfo;
                    if (resInfo is not null)
                    {
                        for (int r = 0; r < resInfo.Count; r++)
                        {
                            if (resInfo[r].Slot == slot + 1) { matched++; break; }
                        }
                    }
                }
                else if (actual is not null && actual.TryGetValue((type, skill), out int count) && count > 0)
                {
                    actual[(type, skill)] = count - 1;
                    matched++;
                }
            }
            if (targetCount > 0) Add("WeaponResonance", (double)matched / targetCount);

            if (cfg.WeaponOverrunChoseSuit > 0)
            {
                int suitId = cfg.WeaponOverrunChoseSuit;
                bool overrun = false;
                if (worn && weapon!.WeaponOverrunData?.ChoseSuit == suitId)
                {
                    // Suit 1/2 are the client default types; every other suit derives its
                    // compatible character type from the first authored suit equipment.
                    int suitType;
                    if (suitId is 1 or 2)
                        suitType = suitId;
                    else if (!SuitCharacterTypeBySuitId.Value.TryGetValue(suitId, out suitType))
                        return null;
                    IReadOnlyDictionary<int, CharacterTable> charById = TableReaderV2.GetOrBuildIndex<CharacterTable, int>("Id", static r => r.Id);
                    if (!charById.TryGetValue(characterId, out CharacterTable? characterTemplate)) return null;
                    overrun = suitType == 0 || suitType == characterTemplate.Type;
                }
                Add("WeaponOverrun", overrun ? 1 : 0);
            }
        }

        int minAwakeStar = MinEquipAwakeStar.Value;
        if (minAwakeStar <= 0) return null;
        Dictionary<int, bool> canResonateMap = EquipCanResonateById.Value;
        IReadOnlyDictionary<int, CharacterSkillPoolTable>? skillPoolById = null;
        int wornCount = 0, levelCount = 0, resonanceCount = 0, awakeCount = 0;
        List<int> cfgEquipIds = cfg.EquipIds;
        List<int> cfgResTypes = cfg.EquipResonanceTypes;
        List<int> cfgSkillIds = cfg.EquipSkillIds;
        for (int site = 1; site <= 6; site++)
        {
            int templateId = (site - 1) < cfgEquipIds.Count ? cfgEquipIds[site - 1] : 0;
            if (!equipById.TryGetValue(templateId, out EquipTable? template) || template.Site != site) return null;
            if ((ambiguousMask & (1 << site)) != 0) return null;
            EquipData? equip = site switch { 1 => worn1, 2 => worn2, 3 => worn3, 4 => worn4, 5 => worn5, _ => worn6 };
            bool worn = equip?.TemplateId == templateId;
            if (worn) wornCount++;
            if (worn && IsMaxEquip(equip!)) levelCount++;

            if (!canResonateMap.TryGetValue(templateId, out bool canResonate)) return null;
            if (!canResonate) resonanceCount += 2;
            else if (worn)
            {
                Dictionary<(int Type, int Skill), int> actual = Resonances(equip!, characterId);
                for (int pos = 0; pos < 2; pos++)
                {
                    int index = (site - 1) * 2 + pos;
                    int type = index < cfgResTypes.Count ? cfgResTypes[index] : 0;
                    int skill = index < cfgSkillIds.Count ? cfgSkillIds[index] : 0;
                    if (skill <= 0 || type <= 0) continue;
                    if (type == (int)EquipResonanceType.CharacterSkill && !finalSkillIds)
                    {
                        skillPoolById ??= TableReaderV2.GetOrBuildIndex<CharacterSkillPoolTable, int>("Id", static r => r.Id);
                        if (skillPoolById.TryGetValue(skill, out CharacterSkillPoolTable? poolRow))
                            skill = poolRow.SkillId;
                    }
                    if (actual.TryGetValue((type, skill), out int count) && count > 0)
                    {
                        actual[(type, skill)] = count - 1;
                        resonanceCount++;
                    }
                }
            }

            if (template.Star < minAwakeStar) awakeCount += 2;
            else if (worn && equip!.AwakeSlotList is { Count: > 0 } awakeSlots)
            {
                for (int pos = 1; pos <= 2; pos++)
                {
                    for (int a = 0; a < awakeSlots.Count; a++)
                    {
                        if (Convert.ToInt32((object)awakeSlots[a], CultureInfo.InvariantCulture) == pos)
                        {
                            awakeCount++;
                            break;
                        }
                    }
                }
            }
        }
        Add("AwarenessWear", wornCount / 6.0);
        Add("AwarenessLevel", levelCount / 6.0);
        Add("AwarenessResonance", resonanceCount / 12.0);
        Add("AwarenessOverclock", awakeCount / 12.0);

        if (cfg.PartnerId > 0)
        {
            PartnerData? partner = null;
            List<PartnerData> partners = session.character.Partners;
            for (int i = 0; i < partners.Count; i++)
            {
                PartnerData entry = partners[i];
                if (entry.CharacterId != characterId) continue;
                if (partner is not null) return null;
                partner = entry;
            }
            bool carrying = partner?.TemplateId == cfg.PartnerId;
            Add("PartnerWear", carrying ? 1 : 0);
            if (!MaxPartnerBreakThroughByPartnerId.Value.TryGetValue(cfg.PartnerId, out PartnerBreakThroughTable? maxRow)) return null;
            int maxBreak = maxRow.BreakTimes;
            Add("PartnerLevel", carrying && partner!.BreakThrough >= maxBreak
                && partner.Level >= maxRow.LevelLimit ? 1 : 0);
        }
        return total > 0 ? Math.Min(earned / total, 1) : null;
    }

    private static TeamRecommendBaseCharacterTable? ResolveFormation(int characterId, TeamRecommendTargetState target)
    {
        IReadOnlyDictionary<int, TeamRecommendBaseFormationTable> formations =
            TableReaderV2.GetOrBuildIndex<TeamRecommendBaseFormationTable, int>("Id", static r => r.Id);
        if (!formations.TryGetValue(target.BaseFormationId, out TeamRecommendBaseFormationTable? formation)
            || formation.FormationId != target.TeamCfgId)
            return null;
        IReadOnlyDictionary<int, TeamRecommendBaseCharacterTable> baseChars =
            TableReaderV2.GetOrBuildIndex<TeamRecommendBaseCharacterTable, int>("Id", static r => r.Id);
        List<int> baseIds = formation.BaseCharacterIds;
        for (int i = 0; i < baseIds.Count; i++)
        {
            if (baseChars.TryGetValue(baseIds[i], out TeamRecommendBaseCharacterTable? row) && row.CharacterId == characterId)
                return row;
        }
        return null;
    }

    private static TeamRecommendBaseCharacterTable? FromSnapshot(TeamRecommendFormationData formation, int characterId)
    {
        TeamRecommendCharacterData? row = formation.CharacterDatas.Find(data => data.CharacterId == characterId);
        if (row is null) return null;
        List<int> weaponTypes = [0, 0, 0], weaponSkills = [0, 0, 0];
        foreach (TeamRecommendResonanceData resonance in row.WeaponResonanceDatas)
            if (resonance.Slot is >= 1 and <= 3)
                (weaponTypes[resonance.Slot - 1], weaponSkills[resonance.Slot - 1]) = (resonance.Type, resonance.TemplateId);
        return new TeamRecommendBaseCharacterTable
        {
            CharacterId = row.CharacterId,
            WeaponId = row.WeaponId,
            WeaponOverrunChoseSuit = row.WeaponOverrunChoseSuit,
            WeaponResonanceTypes = weaponTypes,
            WeaponResonanceSkillIds = weaponSkills,
            EquipIds = [.. row.EquipIds],
            // Snapshot rows are emitted site-major (site 1 slot 1, site 1 slot 2, ...).
            EquipResonanceTypes = row.EquipResonanceDatas.Select(data => data.Type).ToList(),
            EquipSkillIds = row.EquipResonanceDatas.Select(data => data.TemplateId).ToList(),
            PartnerId = row.PartnerId
        };
    }

    internal static EquipData? Worn(AscNet.Common.Database.Character character, int characterId, int site,
        List<EquipTable> templates, out bool ambiguous)
    {
        IReadOnlyDictionary<int, EquipTable> equipById = TableReaderV2.GetOrBuildIndex<EquipTable, int>("Id", static r => r.Id);
        EquipData? result = null;
        ambiguous = false;
        List<EquipData> equips = character.Equips;
        for (int i = 0; i < equips.Count; i++)
        {
            EquipData equip = equips[i];
            if (equip.CharacterId != characterId || equip.IsRecycle) continue;
            if (!equipById.TryGetValue((int)equip.TemplateId, out EquipTable? row) || row.Site != site) continue;
            if (result is not null) { ambiguous = true; return null; }
            result = equip;
        }
        return result;
    }

    private static bool IsMaxEquip(EquipData equip)
    {
        return MaxEquipBreakThroughByEquipId.Value.TryGetValue((int)equip.TemplateId, out EquipBreakThroughTable? maxRow)
            && equip.Breakthrough >= maxRow.Times
            && equip.Level >= maxRow.LevelLimit;
    }

    private static Dictionary<(int Type, int Skill), int> Resonances(EquipData equip, int characterId)
    {
        Dictionary<(int Type, int Skill), int> counts = new();
        foreach (ResonanceInfo row in equip.ResonanceInfo ?? [])
        {
            if (row.TemplateId <= 0 || row.CharacterId > 0 && row.CharacterId != characterId) continue;
            var key = ((int)row.Type, row.TemplateId);
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }
        return counts;
    }
}
