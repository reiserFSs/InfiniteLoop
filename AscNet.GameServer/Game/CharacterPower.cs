using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.Table.V2.share.attrib;
using AscNet.Table.V2.share.character;
using AscNet.Table.V2.share.character.grade;
using AscNet.Table.V2.share.character.quality;
using AscNet.Table.V2.share.character.skill;
using AscNet.Table.V2.share.character.enhanceskill;
using AscNet.Table.V2.share.config;
using AscNet.Table.V2.share.equip;
using AscNet.Table.V2.share.fight.npc;
using AscNet.Table.V2.share.fuben.assign;

namespace AscNet.GameServer.Game;

internal static partial class CharacterPower
{
    private static readonly IReadOnlyDictionary<int, EquipTable> PowerEquips = TableReaderV2.GetOrBuildIndex<EquipTable, int>("Id", static row => row.Id);
    private static readonly IReadOnlyDictionary<int, CharacterTable> PowerCharacters = TableReaderV2.GetOrBuildIndex<CharacterTable, int>("Id", static row => row.Id);
    private static readonly Dictionary<int, CharacterSkillTable> PowerCharacterSkills = TableReaderV2.Parse<CharacterSkillTable>().ToDictionary(row => row.CharacterId);
    private static readonly Dictionary<int, CharacterSkillGroupTable> PowerSkillGroups = TableReaderV2.Parse<CharacterSkillGroupTable>().ToDictionary(row => row.Id);
    private static readonly Dictionary<int, CharacterSkillGroupTable> PowerSkillGroupsBySkill = PowerSkillGroups.Values.SelectMany(group => group.SkillId.Where(id => id != 0).Select(id => (id, group))).ToDictionary(pair => pair.id, pair => pair.group);
    private static readonly Dictionary<(int, int), CharacterSkillLevelEffectTable> PowerSkillEffects = TableReaderV2.Parse<CharacterSkillLevelEffectTable>().ToDictionary(row => (row.SkillId, row.Level));
    private static readonly Dictionary<int, CharacterSkillTypeTable> PowerSkillTypes = TableReaderV2.Parse<CharacterSkillTypeTable>().ToDictionary(row => row.Id);
    private static readonly Dictionary<int, CharacterSkillTypePlusTable> PowerSkillPlusTypes = TableReaderV2.Parse<CharacterSkillTypePlusTable>().ToDictionary(row => row.Id);
    private static readonly Dictionary<int, AssignChapterTable> PowerAssignChapters = TableReaderV2.Parse<AssignChapterTable>().ToDictionary(row => row.ChapterId);
    private static readonly Dictionary<int, WeaponSkillTable> PowerWeaponSkills = TableReaderV2.Parse<WeaponSkillTable>().ToDictionary(row => row.Id);
    private static readonly Dictionary<int, EquipSuitTable> PowerSuits = TableReaderV2.Parse<EquipSuitTable>().ToDictionary(row => row.Id);
    private static readonly Dictionary<int, EquipSuitEffectTable> PowerSuitEffects = TableReaderV2.Parse<EquipSuitEffectTable>().ToDictionary(row => row.Id);
    private static readonly Dictionary<int, EnhanceSkillTable> PowerEnhanceSkills = TableReaderV2.Parse<EnhanceSkillTable>().ToDictionary(row => row.CharacterId);
    private static readonly Dictionary<int, EnhanceSkillGroupTable> PowerEnhanceGroups = TableReaderV2.Parse<EnhanceSkillGroupTable>().ToDictionary(row => row.Id);
    private static readonly Dictionary<int, EnhanceSkillLevelEffectTable> PowerEnhanceEffects = TableReaderV2.Parse<EnhanceSkillLevelEffectTable>().ToDictionary(row => row.SkillLevelId);
    private static readonly ILookup<int, WeaponOverrunTable> PowerOverruns = TableReaderV2.Parse<WeaponOverrunTable>().ToLookup(row => row.WeaponId);

    private static readonly decimal PartnerAbilityConvertValue = decimal.Parse(
        TableReaderV2.GetOrBuildIndex<ConfigTable, string>("Key", static r => r.Key)["PartnerAbilityConvert"].Value,
        System.Globalization.CultureInfo.InvariantCulture);

    [ThreadStatic]
    private static List<EquipData>? ScratchEquips;

    // XCharacterAgency.GetCharacterAbility: calculate from current state, never the uploaded/cached Ability.
    internal static long Calculate(Session session, CharacterData character)
    {
        List<EquipData> allEquips = session.character.Equips;
        List<EquipData> equips = ScratchEquips ?? new List<EquipData>(7);
        ScratchEquips = null;
        equips.Clear();
        try
        {
            uint charId = character.Id;
            for (int i = 0; i < allEquips.Count; i++)
            {
                if (allEquips[i].CharacterId == charId)
                    equips.Add(allEquips[i]);
            }
            return CalculateCore(session, character, equips);
        }
        finally
        {
            equips.Clear();
            ScratchEquips = equips;
        }
    }

    internal static long Calculate(CharacterData character, IReadOnlyList<EquipData> equips, bool includeEnhanceSkills = true)
        => CalculateCore(null, character, equips, includeEnhanceSkills);

    internal static bool TryCalculate(Session session, CharacterData character, out long ability)
    {
        ability = 0;
        if (character.Level <= 0 || character.Quality <= 0 || character.Grade <= 0
            || !HasRequiredAttributeRows(character))
            return false;
        List<EquipData> allEquips = session.character.Equips;
        List<EquipData> equips = new(7);
        for (int i = 0; i < allEquips.Count; i++)
        {
            EquipData eq = allEquips[i];
            if (eq.CharacterId == character.Id && eq.TemplateId > 0 && HasRequiredEquipRows(eq))
                equips.Add(eq);
        }
        ability = CalculateCore(session, character, equips, includeEnhanceSkills: true);
        return true;
    }

    internal static bool TryCalculate(CharacterData character, IReadOnlyList<EquipData> equips, out long ability, bool includeEnhanceSkills = true)
    {
        ability = 0;
        if (character.Level <= 0 || character.Quality <= 0 || character.Grade <= 0
            || !HasRequiredAttributeRows(character))
            return false;
        List<EquipData> validEquips = equips.Where(eq => eq.TemplateId > 0 && HasRequiredEquipRows(eq)).ToList();
        ability = CalculateCore(null, character, validEquips, includeEnhanceSkills);
        return true;
    }

    private static long CalculateCore(Session? session, CharacterData character, IReadOnlyList<EquipData> equips, bool includeEnhanceSkills = true)
    {
        EquipData? weapon = null;
        bool anySkillResonance = false;
        bool anyOverrun = false;
        uint charId = character.Id;

        for (int i = 0; i < equips.Count; i++)
        {
            EquipData eq = equips[i];
            if (weapon is null && PowerEquips.TryGetValue((int)eq.TemplateId, out EquipTable? eqRow) && eqRow.Site == 0)
                weapon = eq;
            if (!anyOverrun && eq.WeaponOverrunData is { Level: > 0 })
                anyOverrun = true;
            if (!anySkillResonance && eq.ResonanceInfo is { Count: > 0 } resList)
            {
                for (int r = 0; r < resList.Count; r++)
                {
                    if (resList[r].Type == EquipResonanceType.CharacterSkill && resList[r].CharacterId == charId)
                    {
                        anySkillResonance = true;
                        break;
                    }
                }
            }
        }

        bool hasAssignments = session is not null && HasActiveAssignment(session.player);
        long skillAbility = 0;
        long resonanceAbility = 0;
        long plusAbility = 0;

        if (!anySkillResonance && !anyOverrun && !hasAssignments)
        {
            // Zero-dictionary fast path for the common case (no skill resonances, overruns, or Border Pact garrisons).
            // Matches slow-path last-write-wins deduplication if SkillList contains duplicate skill IDs.
            List<CharacterSkill> skills = character.SkillList;
            for (int i = 0; i < skills.Count; i++)
            {
                CharacterSkill skill = skills[i];
                bool overwrittenLater = false;
                for (int j = i + 1; j < skills.Count; j++)
                {
                    if (skills[j].Id == skill.Id)
                    {
                        overwrittenLater = true;
                        break;
                    }
                }
                if (overwrittenLater)
                    continue;
                if (PowerSkillEffects.TryGetValue(((int)skill.Id, skill.Level), out CharacterSkillLevelEffectTable? effect))
                    skillAbility += effect.Ability ?? 0;
            }
        }
        else
        {
            Dictionary<int, int> levels = new(character.SkillList.Count);
            foreach (CharacterSkill skill in character.SkillList)
                levels[(int)skill.Id] = skill.Level;

            Dictionary<int, int>? resonanceLevels = null;
            if (anySkillResonance)
            {
                resonanceLevels = new();
                foreach (EquipData equip in equips)
                {
                    foreach (ResonanceInfo resonance in equip.ResonanceInfo)
                    {
                        if (resonance.Type != EquipResonanceType.CharacterSkill || resonance.CharacterId != charId
                            || !PowerSkillGroupsBySkill.TryGetValue(resonance.TemplateId, out CharacterSkillGroupTable? group))
                            continue;
                        foreach (int skillId in group.SkillId)
                            if (skillId != 0)
                                resonanceLevels[skillId] = resonanceLevels.GetValueOrDefault(skillId) + 1;
                    }
                }
                AddActiveLevels(levels, resonanceLevels);
            }

            if (anyOverrun)
            {
                foreach (EquipData equip in equips)
                {
                    foreach (WeaponOverrunTable overrun in GetPowerOverruns(equip))
                    {
                        if (overrun.UpSkillGroupId <= 0 || overrun.UpSkillGroupLevel <= 0)
                            continue;
                        foreach (int skillId in PowerSkillGroups[overrun.UpSkillGroupId].SkillId)
                            if (levels.ContainsKey(skillId))
                                levels[skillId] += overrun.UpSkillGroupLevel;
                    }
                }
            }

            Dictionary<int, int>? plusLevels = hasAssignments && session is not null ? GetAssignmentLevels(session, character) : null;
            if (plusLevels is { Count: > 0 })
                AddActiveLevels(levels, plusLevels);

            foreach ((int skillId, int level) in levels)
            {
                if (PowerSkillEffects.TryGetValue((skillId, level), out CharacterSkillLevelEffectTable? effect))
                    skillAbility += effect.Ability ?? 0;
                if (resonanceLevels is not null && resonanceLevels.TryGetValue(skillId, out int resonanceLevel)
                    && PowerSkillEffects.TryGetValue((skillId, resonanceLevel), out effect))
                    resonanceAbility += effect.ResonanceAbility ?? 0;
                if (plusLevels is not null && plusLevels.TryGetValue(skillId, out int plusLevel)
                    && PowerSkillEffects.TryGetValue((skillId, plusLevel), out effect))
                    plusAbility += effect.PlusAbility ?? 0;
            }
        }

        return CalculateAttributePower(character, equips) + skillAbility + resonanceAbility + plusAbility
            + GetEquipmentSkillPower(character, equips)
            + (includeEnhanceSkills ? GetEnhancementPower(character) : 0)
            + GetPartnerPower() + (weapon is null ? 0 : GetOverrunPower(character, weapon));
    }

    private static bool HasActiveAssignment(Player player)
    {
        List<AssignChapterState>? chapters = player.Assign?.Chapters;
        if (chapters is null || chapters.Count == 0)
            return false;
        for (int i = 0; i < chapters.Count; i++)
            if (chapters[i].CharacterId > 0)
                return true;
        return false;
    }

    private static void AddActiveLevels(Dictionary<int, int> levels, Dictionary<int, int> additions)
    {
        foreach ((int id, int level) in additions)
            if (levels.ContainsKey(id))
                levels[id] += level;
    }

    // XCharacterAgency.GetSkillPlus: also the wire shape of NpcData.CharacterSkillPlus.
    internal static Dictionary<int, int> GetAssignmentLevels(Session session, CharacterData character) =>
        GetAssignmentLevels(session.player, character);

    internal static Dictionary<int, int> GetAssignmentLevels(Player player, CharacterData character)
    {
        Dictionary<int, int> result = new();
        if (!HasActiveAssignment(player)
            || !PowerCharacterSkills.TryGetValue((int)character.Id, out CharacterSkillTable? skills))
            return result;
        int npcType = GetPowerNpcType(character);
        foreach (var chapter in player.Assign.Chapters)
        {
            if (chapter.CharacterId <= 0 || !PowerAssignChapters.TryGetValue(chapter.ChapterId, out AssignChapterTable? chapterRow)
                || !PowerSkillPlusTypes.TryGetValue(chapterRow.SkillPlusId, out CharacterSkillTypePlusTable? plus)
                || !plus.CharacterType.Contains(npcType))
                continue;
            foreach (int groupId in skills.SkillGroupId)
            {
                if (groupId == 0)
                    continue;
                foreach (int id in PowerSkillGroups[groupId].SkillId)
                {
                    if (id == 0 || !PowerSkillTypes.TryGetValue(id, out CharacterSkillTypeTable? type)
                        || type.Type == 0 || !plus.SkillType.Contains(type.Type)
                        || !character.SkillList.Any(skill => skill.Id == id && skill.Level > 0))
                        continue;
                    result[id] = result.GetValueOrDefault(id) + 1;
                }
            }
        }
        return result;
    }

    private static long GetEquipmentSkillPower(CharacterData character, IReadOnlyList<EquipData> equips)
    {
        long ability = 0;
        Dictionary<int, int>? suits = null;
        for (int i = 0; i < equips.Count; i++)
        {
            EquipData equip = equips[i];
            if (!PowerEquips.TryGetValue((int)equip.TemplateId, out EquipTable? template))
                return 0;
            if (template.Site == 0)
            {
                if (template.WeaponSkillId > 0)
                    ability += PowerWeaponSkills[template.WeaponSkillId].Ability;
                List<ResonanceInfo>? resList = equip.ResonanceInfo;
                if (resList is not null)
                {
                    for (int r = 0; r < resList.Count; r++)
                    {
                        ResonanceInfo resonance = resList[r];
                        if (resonance.Type == EquipResonanceType.WeaponSkill
                            && (resonance.CharacterId == 0 || resonance.CharacterId == character.Id))
                            ability += PowerWeaponSkills[resonance.TemplateId].Ability;
                    }
                }
            }
            if (template.SuitId > 0)
            {
                suits ??= new Dictionary<int, int>(4);
                suits[template.SuitId] = suits.GetValueOrDefault(template.SuitId) + 1;
            }
        }
        if (suits is not null)
        {
            foreach ((int suitId, int count) in suits)
            {
                if (!PowerSuits.TryGetValue(suitId, out EquipSuitTable? suit))
                    return 0;
                for (int i = 0; i < Math.Min(count, suit.SkillEffect.Count); i++)
                {
                    int effectId = suit.SkillEffect[i];
                    if (effectId <= 0)
                        continue;
                    if (!PowerSuitEffects.TryGetValue(effectId, out EquipSuitEffectTable? effect))
                        return 0;
                    ability += effect.Ability;
                }
            }
        }
        return ability;
    }

    private static long GetEnhancementPower(CharacterData character)
    {
        if (character.EnhanceSkillList.Count == 0
            || !PowerEnhanceSkills.TryGetValue((int)character.Id, out EnhanceSkillTable? template))
            return 0;
        Dictionary<int, CharacterSkill> activeGroups = new();
        foreach (CharacterSkill skill in character.EnhanceSkillList)
            foreach (int groupId in template.SkillGroupId)
                if (groupId != 0 && PowerEnhanceGroups[groupId].SkillId.Contains((int)skill.Id))
                    activeGroups[groupId] = skill;
        long ability = 0;
        foreach (CharacterSkill skill in activeGroups.Values)
            ability += PowerEnhanceEffects[checked((int)skill.Id * 100 + skill.Level)].Ability;
        return ability;
    }

    private static IEnumerable<WeaponOverrunTable> GetPowerOverruns(EquipData equip)
    {
        if (equip.WeaponOverrunData.Level <= 0)
            yield break;
        foreach (var level in PowerOverruns[(int)equip.TemplateId].GroupBy(row => row.Level))
        {
            if (level.Key > equip.WeaponOverrunData.Level)
                continue;
            WeaponOverrunTable? row = level.FirstOrDefault(row => row.CharacterId == equip.CharacterId)
                ?? level.FirstOrDefault(row => row.CharacterId == 0);
            if (row is not null)
                yield return row;
        }
    }

    private static long GetOverrunPower(CharacterData character, EquipData weapon)
    {
        if (weapon.WeaponOverrunData is null || weapon.WeaponOverrunData.Level <= 0)
            return 0;
        int suitId = weapon.WeaponOverrunData.ChoseSuit;
        int suitType = 0;
        if (suitId is 1 or 2) // XEnumConst.EQUIP.DEFAULT_SUIT_ID: NORMAL / ISOMER.
            suitType = suitId;
        else if (suitId != 0 && PowerSuits.TryGetValue(suitId, out EquipSuitTable? suit))
        {
            int templateId = suit.EquipIds.FirstOrDefault(id => id != 0);
            if (templateId != 0)
                suitType = PowerEquips[templateId].CharacterType;
        }
        bool matches = suitType == 0 || suitType == PowerCharacters[(int)character.Id].Type;
        long ability = 0;
        foreach (WeaponOverrunTable row in GetPowerOverruns(weapon))
            if (row.OverrunType != 1 || (suitId != 0 && matches))
                ability += row.Ability ?? 0;
        return ability;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, long> MaxAbilityCache = new();
    private static readonly Lazy<Dictionary<int, EquipResonanceTable>> PowerEquipResonances = new(() =>
        TableReaderV2.Parse<EquipResonanceTable>().ToDictionary(row => row.Id));
    private static readonly Lazy<ILookup<int, AttribPoolTable>> PowerAttribPoolsByPool = new(() =>
        TableReaderV2.Parse<AttribPoolTable>().ToLookup(row => row.PoolId));
    private static readonly Lazy<ILookup<(int PoolId, int CharId), WeaponSkillPoolTable>> PowerWeaponSkillPools = new(() =>
        TableReaderV2.Parse<WeaponSkillPoolTable>().ToLookup(row => (row.PoolId, row.CharacterId)));
    private static readonly Lazy<ILookup<int, EquipTable>> PowerEquipsBySite = new(() =>
        TableReaderV2.Parse<EquipTable>().ToLookup(row => row.Site));
    private static readonly Lazy<Dictionary<int, EquipBreakThroughTable>> PowerMaxBreakthroughByEquip = new(() =>
        AttributeTables.Breakthroughs.Values
            .GroupBy(row => row.EquipId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.Times).First()));

    /// <summary>
    /// Guaranteed upper bound on a construct's legitimate Battle Power (Ability) derived purely from authoritative tables.
    /// Uses component-wise maxima over eligible weapons, memories, resonances, hypertunes, overruns, skills, and leap skills.
    /// </summary>
    internal static long MaxPossibleAbility(uint characterId) =>
        MaxAbilityCache.GetOrAdd(characterId, ComputeMaxPossibleAbility);

    private static long ComputeMaxPossibleAbility(uint characterId)
    {
        int id = checked((int)characterId);
        if (!PowerCharacters.TryGetValue(id, out CharacterTable? charRow))
            return 0;

        int maxLevel = Character.characterLevelUpTemplates
            .Where(row => row.Type == charRow.LevelUpTemplateId)
            .Select(row => row.Level)
            .DefaultIfEmpty(1)
            .Max();

        List<CharacterQualityTable> qualities = AttributeTables.Qualities.Values
            .Where(q => q.CharacterId == id)
            .ToList();
        if (qualities.Count == 0)
            return 0;

        PowerAttributes baseMax = default;
        PowerAttributes numericMax = default;
        foreach (CharacterQualityTable q in qualities)
        {
            if (!AttributeTables.Npcs.TryGetValue(q.NpcId, out NpcTable? npc)
                || !AttributeTables.Numeric.TryGetValue(npc.AttribId, out PowerAttributes npcAttr))
                continue;
            PowerAttributes cur = npcAttr;
            if (npc.PromotedId > 0 && maxLevel > 1 && AttributeTables.Promoted.TryGetValue(npc.PromotedId, out PowerAttributes promo))
                cur += promo.Multiply((long)(maxLevel - 1) << 32);
            baseMax = MaxComponents(baseMax, cur);

            PowerAttributes starNum = default;
            foreach (int attrId in q.AttrId)
                if (attrId > 0 && AttributeTables.Numeric.TryGetValue(attrId, out PowerAttributes sAttr))
                    starNum += sAttr;
            numericMax = MaxComponents(numericMax, starNum);
        }

        PowerAttributes gradeMax = default;
        foreach (CharacterGradeTable g in AttributeTables.Grades.Values.Where(g => g.CharacterId == id))
            if (g.AttrId > 0 && AttributeTables.Numeric.TryGetValue(g.AttrId, out PowerAttributes gAttr))
                gradeMax = MaxComponents(gradeMax, gAttr);
        numericMax += gradeMax;

        PowerAttributes totalEquipNum = default;
        PowerAttributes totalEquipGrowth = default;
        PowerAttributes totalEquipPromo = default;
        long maxWeaponSkillAbility = 0;
        long maxWeaponResonanceAbility = 0;
        long maxOverrunAbility = 0;

        for (int site = 0; site <= 6; site++)
        {
            PowerAttributes siteNum = default;
            PowerAttributes siteGrowth = default;
            PowerAttributes sitePromo = default;
            foreach (EquipTable eq in PowerEquipsBySite.Value[site])
            {
                if (eq.CharacterType != 0 && eq.CharacterType != charRow.Type)
                    continue;
                if (site == 0 && eq.Type != charRow.EquipType)
                    continue;

                if (!PowerMaxBreakthroughByEquip.Value.TryGetValue(eq.Id, out EquipBreakThroughTable? bestBt))
                    continue;

                PowerAttributes eqNum = bestBt.AttribId > 0 && AttributeTables.Numeric.TryGetValue(bestBt.AttribId, out PowerAttributes btAttr)
                    ? btAttr : default;
                PowerAttributes eqPromo = bestBt.AttribPromotedId > 0 && bestBt.LevelLimit > 1
                    && AttributeTables.Promoted.TryGetValue(bestBt.AttribPromotedId, out PowerAttributes btPromo)
                    ? btPromo.Multiply((long)(bestBt.LevelLimit - 1) << 32) : default;
                PowerAttributes eqGrowth = default;

                if (site > 0 && AttributeTables.Awake.TryGetValue(eq.Id, out EquipAwakeTable? awake))
                {
                    foreach (int awakeAttrId in awake.AttribId)
                        if (awakeAttrId > 0 && AttributeTables.Numeric.TryGetValue(awakeAttrId, out PowerAttributes awAttr))
                            eqNum += awAttr;
                }

                if (PowerEquipResonances.Value.TryGetValue(eq.Id, out EquipResonanceTable? resRow))
                {
                    int slots = site == 0 ? 3 : 2;
                    long weaponResSum = 0;
                    for (int s = 0; s < slots; s++)
                    {
                        int attribPool = resRow.AttribPoolId.ElementAtOrDefault(s);
                        if (attribPool > 0)
                        {
                            PowerAttributes slotNum = default;
                            PowerAttributes slotGrowth = default;
                            foreach (AttribPoolTable poolEntry in PowerAttribPoolsByPool.Value[attribPool])
                            {
                                if (poolEntry.AttribId > 0 && AttributeTables.Numeric.TryGetValue(poolEntry.AttribId, out PowerAttributes pNum))
                                    slotNum = MaxComponents(slotNum, pNum);
                                if (poolEntry.AttribGrowRateId > 0 && AttributeTables.GrowRates.TryGetValue(poolEntry.AttribGrowRateId, out PowerAttributes pGr))
                                    slotGrowth = MaxComponents(slotGrowth, pGr);
                            }
                            eqNum += slotNum;
                            eqGrowth += slotGrowth;
                        }
                        if (site == 0)
                        {
                            int wPool = resRow.WeaponSkillPoolId.ElementAtOrDefault(s);
                            if (wPool > 0)
                            {
                                long bestSlotSkill = 0;
                                foreach (WeaponSkillPoolTable wEntry in PowerWeaponSkillPools.Value[(wPool, id)])
                                {
                                    foreach (int wsid in wEntry.SkillId)
                                        if (wsid > 0 && PowerWeaponSkills.TryGetValue(wsid, out WeaponSkillTable? ws))
                                            bestSlotSkill = Math.Max(bestSlotSkill, ws.Ability);
                                }
                                weaponResSum += bestSlotSkill;
                            }
                        }
                    }
                    if (site == 0)
                        maxWeaponResonanceAbility = Math.Max(maxWeaponResonanceAbility, weaponResSum);
                }

                if (site == 0)
                {
                    if (eq.WeaponSkillId > 0 && PowerWeaponSkills.TryGetValue(eq.WeaponSkillId, out WeaponSkillTable? wSkill))
                        maxWeaponSkillAbility = Math.Max(maxWeaponSkillAbility, wSkill.Ability);
                    long ovSum = 0;
                    foreach (IGrouping<int, WeaponOverrunTable> lvGroup in PowerOverruns[eq.Id].GroupBy(r => r.Level))
                    {
                        WeaponOverrunTable? ovRow = lvGroup.FirstOrDefault(r => r.CharacterId == id)
                            ?? lvGroup.FirstOrDefault(r => r.CharacterId == 0);
                        if (ovRow is not null)
                            ovSum += ovRow.Ability ?? 0;
                    }
                    maxOverrunAbility = Math.Max(maxOverrunAbility, ovSum);
                }

                siteNum = MaxComponents(siteNum, eqNum);
                siteGrowth = MaxComponents(siteGrowth, eqGrowth);
                sitePromo = MaxComponents(sitePromo, eqPromo);
            }
            totalEquipNum += siteNum;
            totalEquipGrowth += siteGrowth;
            totalEquipPromo += sitePromo;
        }

        PowerAttributes finalAttr = baseMax + baseMax.Multiply(totalEquipGrowth) + numericMax + totalEquipNum + totalEquipPromo;
        PowerAttributes weighted = finalAttr.Multiply(AttributeTables.Weights);
        long attrPower = AddPowerFixed(AddPowerFixed(AddPowerFixed(weighted.Life, weighted.Attack), weighted.Defense), weighted.Crit) >> 32;

        // Max skill + resonance + border-pact ability across all groups of this character.
        long skillPower = 0;
        if (PowerCharacterSkills.TryGetValue(id, out CharacterSkillTable? charSkillRow))
        {
            foreach (int groupId in charSkillRow.SkillGroupId.Where(g => g > 0).Distinct())
            {
                if (!PowerSkillGroups.TryGetValue(groupId, out CharacterSkillGroupTable? group))
                    continue;
                long groupMax = 0;
                foreach (int sid in group.SkillId.Where(s => s > 0).Distinct())
                {
                    int ceiling = Character.SkillLevelCeiling(sid);
                    if (ceiling <= 0)
                        continue;
                    long maxSkillAb = 0, maxResAb = 0, maxPlusAb = 0;
                    for (int lv = 1; lv <= ceiling; lv++)
                    {
                        if (PowerSkillEffects.TryGetValue((sid, lv), out CharacterSkillLevelEffectTable? eff))
                        {
                            maxSkillAb = Math.Max(maxSkillAb, eff.Ability ?? 0);
                            maxResAb = Math.Max(maxResAb, eff.ResonanceAbility ?? 0);
                            maxPlusAb = Math.Max(maxPlusAb, eff.PlusAbility ?? 0);
                        }
                    }
                    groupMax = Math.Max(groupMax, maxSkillAb + maxResAb + maxPlusAb);
                }
                skillPower += groupMax;
            }
        }

        // Max suit effects: 6 memories + up to 2 from weapon Harmony = up to three 2-pc sets or two 4-pc sets;
        // take the sum of top 3 suit effect totals across all suits as a guaranteed upper bound.
        long suitPower = PowerSuits.Values
            .Select(suit => suit.SkillEffect
                .Where(eid => eid > 0 && PowerSuitEffects.TryGetValue(eid, out _))
                .Sum(eid => (long)PowerSuitEffects[eid].Ability))
            .OrderByDescending(v => v)
            .Take(3)
            .Sum();

        // Max enhancement (leap) skill power across all groups of this character.
        long enhancePower = 0;
        if (PowerEnhanceSkills.TryGetValue(id, out EnhanceSkillTable? enhRow))
        {
            foreach (int groupId in enhRow.SkillGroupId.Where(g => g > 0).Distinct())
            {
                if (!PowerEnhanceGroups.TryGetValue(groupId, out EnhanceSkillGroupTable? group))
                    continue;
                long bestGroup = 0;
                foreach (int sid in group.SkillId.Where(s => s > 0).Distinct())
                {
                    int maxLv = Character.EnhanceSkillMaxLevel(sid);
                    for (int lv = 1; lv <= maxLv; lv++)
                        if (PowerEnhanceEffects.TryGetValue(checked(sid * 100 + lv), out EnhanceSkillLevelEffectTable? eff))
                            bestGroup = Math.Max(bestGroup, eff.Ability);
                }
                enhancePower += bestGroup;
            }
        }

        return attrPower + skillPower + maxWeaponSkillAbility + maxWeaponResonanceAbility
            + maxOverrunAbility + suitPower + enhancePower + GetPartnerPower();
    }

    private static PowerAttributes MaxComponents(PowerAttributes a, PowerAttributes b) => new(
        Math.Max(a.Life, b.Life),
        Math.Max(a.Attack, b.Attack),
        Math.Max(a.Defense, b.Defense),
        Math.Max(a.Crit, b.Crit));

    private static long GetPartnerPower()
    {
        // EN XPartnerManager applies this coefficient after partner BP. A zero coefficient
        // makes the partner's attributes and skills irrelevant, without trusting its cached Ability.
        if (PartnerAbilityConvertValue == 0)
            return 0;
        throw new InvalidOperationException("Nonzero PartnerAbilityConvert requires the corresponding partner power calculation.");
    }
}
