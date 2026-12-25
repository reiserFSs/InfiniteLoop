using System.Globalization;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.attrib;
using AscNet.Table.V2.share.character;
using AscNet.Table.V2.share.character.enhanceskill;
using AscNet.Table.V2.share.character.grade;
using AscNet.Table.V2.share.character.quality;
using AscNet.Table.V2.share.character.skill;
using AscNet.Table.V2.share.equip;
using AscNet.Table.V2.share.exhibition;
using AscNet.Table.V2.share.partner;
using AscNet.Table.V2.share.trust;

namespace AscNet.GameServer.Game;

/// <summary>
/// Table-backed competitive legitimacy validator for War Zone &amp; Pain Cage online play.
/// Soft-gates P2P leaderboard publishing when deployed constructs, gear, skills, or CUBs exceed
/// authoritative game-table caps (e.g., DbTool skill edits, MongoDB modifications, legacy over-cap saves),
/// and validates remote P2P lineup metadata against authoritative tables.
/// </summary>
internal static class CompetitiveLegitimacy
{
    private static readonly Lazy<Dictionary<int, CharacterTable>> Characters = new(() =>
        TableReaderV2.Parse<CharacterTable>().ToDictionary(row => row.Id));
    private static readonly Lazy<Dictionary<int, HashSet<int>>> QualitiesByCharacter = new(() =>
        TableReaderV2.Parse<CharacterQualityTable>()
            .GroupBy(row => row.CharacterId)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Quality).ToHashSet()));
    private static readonly Lazy<Dictionary<int, HashSet<int>>> GradesByCharacter = new(() =>
        TableReaderV2.Parse<CharacterGradeTable>()
            .GroupBy(row => row.CharacterId)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Grade).ToHashSet()));
    private static readonly Lazy<Dictionary<int, int>> MaxLiberateByCharacter = new(() =>
        TableReaderV2.Parse<ExhibitionRewardTable>()
            .GroupBy(row => row.CharacterId)
            .ToDictionary(g => g.Key, g => g.Max(r => r.LevelId)));
    private static readonly Lazy<Dictionary<int, int>> MaxTrustByCharacter = new(() =>
        TableReaderV2.Parse<CharacterTrustExpTable>()
            .GroupBy(row => row.CharacterId)
            .ToDictionary(g => g.Key, g => g.Max(r => r.TrustLv)));
    private static readonly Lazy<Dictionary<int, CharacterSkillTable>> CharacterSkills = new(() =>
        TableReaderV2.Parse<CharacterSkillTable>().ToDictionary(row => row.CharacterId));
    private static readonly Lazy<Dictionary<int, EquipResonanceTable>> EquipResonances = new(() =>
        TableReaderV2.Parse<EquipResonanceTable>().ToDictionary(row => row.Id));
    private static readonly Lazy<HashSet<(int PoolId, int EntryId)>> AttribPoolEntries = new(() =>
        TableReaderV2.Parse<AttribPoolTable>()
            .Select(row => (row.PoolId, row.Id))
            .ToHashSet());
    private static readonly Lazy<List<CharacterSkillPoolTable>> CharacterSkillPools = new(() =>
        TableReaderV2.Parse<CharacterSkillPoolTable>());
    private static readonly Lazy<List<CharacterSkillGroupTable>> CharacterSkillGroups = new(() =>
        TableReaderV2.Parse<CharacterSkillGroupTable>());
    private static readonly Lazy<List<WeaponSkillPoolTable>> WeaponSkillPools = new(() =>
        TableReaderV2.Parse<WeaponSkillPoolTable>());
    private static readonly Lazy<HashSet<int>> SixStarMemorySuits = new(() =>
        TableReaderV2.Parse<EquipTable>()
            .Where(row => row.Quality == 6 && row.SuitId > 0)
            .Select(row => row.SuitId)
            .ToHashSet());
    private static readonly Lazy<Dictionary<int, PartnerTable>> Partners = new(() =>
        TableReaderV2.Parse<PartnerTable>().ToDictionary(row => row.Id));
    private static readonly Lazy<Dictionary<int, PartnerSkillTable>> PartnerSkills = new(() =>
        TableReaderV2.Parse<PartnerSkillTable>().ToDictionary(row => row.PartnerId));
    private static readonly Lazy<Dictionary<int, HashSet<int>>> PartnerMainSkillsByGroup = new(() =>
        TableReaderV2.Parse<PartnerMainSkillGroupTable>()
            .ToDictionary(row => row.Id, row => row.SkillId.Where(id => id > 0).ToHashSet()));
    private static readonly Lazy<Dictionary<int, int>> PartnerPassiveSkillByGroup = new(() =>
        TableReaderV2.Parse<PartnerPassiveSkillGroupTable>()
            .ToDictionary(row => row.Id, row => row.SkillId));

    internal static List<string> ValidateDeployedTeam(Session session, IEnumerable<uint>? cardIds)
    {
        List<string> violations = [];
        if (session.character is null || cardIds is null)
            return violations;

        HashSet<uint> seen = [];
        foreach (uint cardId in cardIds)
        {
            if (cardId == 0)
                continue;
            if (!seen.Add(cardId))
            {
                violations.Add($"duplicate deployed character {cardId}");
                continue;
            }
            CharacterData? character = session.character.Characters.Find(c => c.Id == cardId);
            if (character is null)
            {
                violations.Add($"deployed character {cardId} is not owned");
                continue;
            }
            ValidateCharacterLoadout(session, character, violations);
        }
        return violations;
    }

    internal static List<string> ValidateAllOwned(Session session)
    {
        List<string> violations = [];
        if (session.character is null)
            return violations;
        foreach (CharacterData character in session.character.Characters)
            ValidateCharacterLoadout(session, character, violations);
        return violations;
    }

    internal static void ValidateCharacterLoadout(Session session, CharacterData character, List<string> violations)
    {
        if (!Character.IsOwnableCharacter(character.Id)
            || !Characters.Value.TryGetValue(checked((int)character.Id), out CharacterTable? charRow))
        {
            violations.Add($"character {character.Id}: not a valid ownable character");
            return;
        }
        int charId = checked((int)character.Id);

        int maxLevel = PlayerBuild.MaxLevel(character);
        if (character.Level < 1 || (maxLevel > 0 && character.Level > maxLevel))
            violations.Add($"character {charId}: level {character.Level} outside 1..{maxLevel}");

        if (!QualitiesByCharacter.Value.TryGetValue(charId, out HashSet<int>? validQualities)
            || !validQualities.Contains(character.Quality))
            violations.Add($"character {charId}: invalid quality {character.Quality}");

        int maxStar = PlayerBuild.MaxStar(character, character.Quality);
        if (character.Star < 0 || character.Star > maxStar)
            violations.Add($"character {charId}: star {character.Star} outside 0..{maxStar}");

        if (!GradesByCharacter.Value.TryGetValue(charId, out HashSet<int>? validGrades)
            || !validGrades.Contains(character.Grade))
            violations.Add($"character {charId}: invalid grade {character.Grade}");

        int maxLiberate = MaxLiberateByCharacter.Value.GetValueOrDefault(charId);
        if (character.LiberateLv < 0 || character.LiberateLv > maxLiberate)
            violations.Add($"character {charId}: liberateLv {character.LiberateLv} outside 0..{maxLiberate}");

        int maxTrust = MaxTrustByCharacter.Value.GetValueOrDefault(charId);
        if (character.TrustLv < 0 || (maxTrust > 0 && character.TrustLv > maxTrust))
            violations.Add($"character {charId}: trustLv {character.TrustLv} outside 0..{maxTrust}");

        List<EquipData> carriedEquips = session.character.Equips
            .Where(e => e.CharacterId == charId)
            .ToList();
        ValidateCharacterSkills(session, character, carriedEquips, violations);
        ValidateEnhanceSkills(character, violations);
        ValidateCarriedEquips(character, charRow, carriedEquips, violations);
        ValidateCarriedPartner(session, charId, violations);
    }

    private static void ValidateCharacterSkills(
        Session session,
        CharacterData character,
        List<EquipData> carriedEquips,
        List<string> violations)
    {
        int charId = checked((int)character.Id);
        Dictionary<uint, int> skillToGroup = [];
        if (CharacterSkills.Value.TryGetValue(charId, out CharacterSkillTable? skillRow))
        {
            foreach (int groupId in skillRow.SkillGroupId.Where(id => id > 0).Distinct())
            {
                foreach (uint sid in Character.ResolveCharacterSkillIdsForGroupId(groupId))
                    skillToGroup.TryAdd(sid, groupId);
            }
        }

        IReadOnlyDictionary<int, int> skillPlus = FightModule.BuildCharacterSkillPlus(session, character);
        HashSet<uint> seenSkills = [];
        HashSet<int> seenGroups = [];
        foreach (CharacterSkill skill in character.SkillList ?? [])
        {
            if (!seenSkills.Add(skill.Id))
            {
                violations.Add($"character {charId}: duplicate skill {skill.Id}");
                continue;
            }
            if (!skillToGroup.TryGetValue(skill.Id, out int groupId))
            {
                violations.Add($"character {charId}: skill {skill.Id} does not belong to character");
                continue;
            }
            if (!seenGroups.Add(groupId))
            {
                violations.Add($"character {charId}: duplicate skill group {groupId}");
                continue;
            }

            int skillId = checked((int)skill.Id);
            int maxCap = Math.Max(1, Math.Min(
                Character.SkillUpgradeTerminalLevel(skillId),
                Character.EffectiveSkillCap(carriedEquips, character, skillId, skillPlus)));
            if (skill.Level < 1 || skill.Level > maxCap)
                violations.Add($"character {charId}: skill {skillId} level {skill.Level} exceeds normal cap {maxCap}");
        }
    }

    private static void ValidateEnhanceSkills(CharacterData character, List<string> violations)
    {
        int charId = checked((int)character.Id);
        List<EnhanceSkillGroupTable> groups = PlayerBuild.EnhanceGroups(character).ToList();
        Dictionary<uint, int> skillToGroup = [];
        foreach (EnhanceSkillGroupTable group in groups)
        {
            foreach (int sid in group.SkillId.Where(id => id > 0))
                skillToGroup.TryAdd((uint)sid, group.Id);
        }

        HashSet<uint> seenSkills = [];
        HashSet<int> seenGroups = [];
        foreach (CharacterSkill skill in character.EnhanceSkillList ?? [])
        {
            if (!seenSkills.Add(skill.Id))
            {
                violations.Add($"character {charId}: duplicate enhance skill {skill.Id}");
                continue;
            }
            if (!skillToGroup.TryGetValue(skill.Id, out int groupId))
            {
                violations.Add($"character {charId}: enhance skill {skill.Id} does not belong to character");
                continue;
            }
            if (!seenGroups.Add(groupId))
            {
                violations.Add($"character {charId}: duplicate enhance skill group {groupId}");
                continue;
            }
            int max = Character.EnhanceSkillMaxLevel(checked((int)skill.Id));
            if (max <= 0 || skill.Level < 1 || skill.Level > max)
                violations.Add($"character {charId}: enhance skill {skill.Id} level {skill.Level} outside 1..{max}");
        }
    }

    private static void ValidateCarriedEquips(
        CharacterData character,
        CharacterTable charRow,
        List<EquipData> carriedEquips,
        List<string> violations)
    {
        int charId = checked((int)character.Id);
        HashSet<int> occupiedSites = [];
        foreach (EquipData equip in carriedEquips)
        {
            EquipTable? eqRow = Character.ResolveEquipTemplate(equip.TemplateId);
            if (eqRow is null)
            {
                violations.Add($"character {charId}: equip #{equip.Id} has unknown template {equip.TemplateId}");
                continue;
            }
            if (!occupiedSites.Add(eqRow.Site))
                violations.Add($"character {charId}: multiple equips worn in site {eqRow.Site}");
            if (eqRow.CharacterType != 0 && eqRow.CharacterType != charRow.Type)
                violations.Add($"character {charId}: equip #{equip.Id} ({equip.TemplateId}) incompatible CharacterType {eqRow.CharacterType}");
            if (eqRow.Site == 0 && eqRow.Type != charRow.EquipType)
                violations.Add($"character {charId}: weapon #{equip.Id} ({equip.TemplateId}) incompatible EquipType {eqRow.Type}");

            EquipBreakThroughTable? btRow = Character.ResolveEquipBreakThrough(equip.TemplateId, equip.Breakthrough);
            if (btRow is null)
                violations.Add($"character {charId}: equip #{equip.Id} invalid breakthrough {equip.Breakthrough}");
            else if (equip.Level < 1 || equip.Level > btRow.LevelLimit)
                violations.Add($"character {charId}: equip #{equip.Id} level {equip.Level} outside 1..{btRow.LevelLimit}");

            ValidateEquipResonances(charId, equip, eqRow, violations);
            ValidateEquipHypertune(charId, equip, violations);
            ValidateEquipOverrun(charId, equip, eqRow, violations);
        }
    }

    private static void ValidateEquipResonances(int charId, EquipData equip, EquipTable eqRow, List<string> violations)
    {
        List<ResonanceInfo> resonances = equip.ResonanceInfo ?? [];
        if (resonances.Count == 0)
            return;

        int maxSlots = EquipBuild.ResonanceSlots(eqRow);
        bool memory = eqRow.Site > 0;
        if (!EquipResonances.Value.TryGetValue(checked((int)equip.TemplateId), out EquipResonanceTable? resTable))
        {
            violations.Add($"character {charId}: equip #{equip.Id} cannot have resonances");
            return;
        }

        HashSet<int> seenSlots = [];
        foreach (ResonanceInfo res in resonances)
        {
            if (res.Slot < 1 || res.Slot > maxSlots || !seenSlots.Add(res.Slot))
            {
                violations.Add($"character {charId}: equip #{equip.Id} invalid/duplicate resonance slot {res.Slot}");
                continue;
            }
            if (res.TemplateId <= 0)
            {
                violations.Add($"character {charId}: equip #{equip.Id} slot {res.Slot} invalid resonance template {res.TemplateId}");
                continue;
            }
            if (res.Type == EquipResonanceType.Attrib)
            {
                bool validAttrib;
                if (!memory)
                {
                    // 5-star weapon AttribPoolId lists [5, 8, 9] with identical AttribId; accept any pool in AttribPoolId
                    // so existing saves rolled before slot-narrowing aren't falsely flagged or stripped.
                    validAttrib = resTable.AttribPoolId.Any(p => p > 0 && AttribPoolEntries.Value.Contains((p, res.TemplateId)));
                }
                else
                {
                    int pool = resTable.AttribPoolId.ElementAtOrDefault(res.Slot - 1);
                    validAttrib = pool > 0 && AttribPoolEntries.Value.Contains((pool, res.TemplateId));
                }
                if (!validAttrib)
                    violations.Add($"character {charId}: equip #{equip.Id} slot {res.Slot} invalid attrib resonance {res.TemplateId}");
            }
            else if (res.Type == EquipResonanceType.CharacterSkill)
            {
                int pool = resTable.CharacterSkillPoolId.ElementAtOrDefault(res.Slot - 1);
                CharacterSkillTable? boundSkills = res.CharacterId > 0
                    ? CharacterSkills.Value.GetValueOrDefault(res.CharacterId)
                    : null;
                if (!memory || pool <= 0 || boundSkills is null
                    || !EquipModule.CharacterOwnsResonanceSkill(boundSkills, pool, res.TemplateId,
                        CharacterSkillPools.Value, CharacterSkillGroups.Value))
                    violations.Add($"character {charId}: equip #{equip.Id} slot {res.Slot} invalid skill resonance {res.TemplateId}");
            }
            else if (res.Type == EquipResonanceType.WeaponSkill)
            {
                int pool = resTable.WeaponSkillPoolId.ElementAtOrDefault(res.Slot - 1);
                bool matchesPool = !memory && pool > 0 && WeaponSkillPools.Value.Any(entry =>
                    entry.PoolId == pool
                    && (res.CharacterId <= 0 || entry.CharacterId == res.CharacterId)
                    && entry.SkillId.Contains(res.TemplateId));
                if (!matchesPool)
                    violations.Add($"character {charId}: equip #{equip.Id} slot {res.Slot} invalid weapon skill resonance {res.TemplateId}");
            }
            else
            {
                violations.Add($"character {charId}: equip #{equip.Id} slot {res.Slot} unknown resonance type {res.Type}");
            }
        }
    }

    private static void ValidateEquipHypertune(int charId, EquipData equip, List<string> violations)
    {
        if (equip.AwakeSlotList is not { Count: > 0 })
            return;
        if (!EquipBuild.CanHypertune(equip))
        {
            violations.Add($"character {charId}: equip #{equip.Id} cannot be hypertuned");
            return;
        }
        HashSet<int> seen = [];
        foreach (object rawSlot in equip.AwakeSlotList)
        {
            int slot;
            try { slot = Convert.ToInt32(rawSlot, CultureInfo.InvariantCulture); }
            catch
            {
                violations.Add($"character {charId}: equip #{equip.Id} malformed hypertune slot");
                continue;
            }
            if (slot is not (1 or 2) || !seen.Add(slot))
            {
                violations.Add($"character {charId}: equip #{equip.Id} invalid/duplicate hypertune slot {slot}");
                continue;
            }
            if (equip.ResonanceInfo?.Any(r => r.Slot == slot) != true || !EquipModule.CanAwakeEquipSlot(equip, slot))
                violations.Add($"character {charId}: equip #{equip.Id} hypertune slot {slot} fails requirements");
        }
    }

    private static void ValidateEquipOverrun(int charId, EquipData equip, EquipTable eqRow, List<string> violations)
    {
        WeaponOverrunData? overrun = equip.WeaponOverrunData;
        if (overrun is null)
            return;
        bool hasAny = overrun.Level != 0 || overrun.ChoseSuit != 0 || (overrun.ActiveSuits?.Count ?? 0) > 0;
        if (!hasAny)
            return;
        if (eqRow.Site != 0 || eqRow.WeaponSkillId <= 0)
        {
            violations.Add($"character {charId}: non-weapon equip #{equip.Id} has overrun data");
            return;
        }
        int maxOverrun = PlayerBuild.MaxWeaponOverrunLevel(equip.TemplateId);
        if (overrun.Level < 0 || overrun.Level > maxOverrun)
            violations.Add($"character {charId}: weapon #{equip.Id} overrun level {overrun.Level} outside 0..{maxOverrun}");
        if (overrun.Level == 0 && overrun.ChoseSuit != 0)
            violations.Add($"character {charId}: weapon #{equip.Id} has active overrun suit at level 0");
        if (overrun.ChoseSuit != 0 && overrun.ChoseSuit is not (1 or 2) && !SixStarMemorySuits.Value.Contains(overrun.ChoseSuit))
            violations.Add($"character {charId}: weapon #{equip.Id} invalid overrun suit {overrun.ChoseSuit}");
    }

    private static void ValidateCarriedPartner(Session session, int charId, List<string> violations)
    {
        List<PartnerData> carried = (session.character.Partners ?? [])
            .Where(p => p.CharacterId == charId)
            .ToList();
        if (carried.Count == 0)
            return;
        if (carried.Count > 1)
            violations.Add($"character {charId}: carries {carried.Count} CUBs (max 1)");

        foreach (PartnerData partner in carried)
        {
            if (!Partners.Value.ContainsKey(partner.TemplateId)
                || !PartnerSkills.Value.TryGetValue(partner.TemplateId, out PartnerSkillTable? skillTable))
            {
                violations.Add($"character {charId}: CUB #{partner.Id} unknown template {partner.TemplateId}");
                continue;
            }

            List<PartnerQualityTable> qualities = PartnerBuild.Qualities(partner.TemplateId);
            PartnerQualityTable? qRow = qualities.Find(r => r.Quality == partner.Quality);
            if (qRow is null)
                violations.Add($"character {charId}: CUB #{partner.Id} invalid quality {partner.Quality}");

            PartnerBreakThroughTable? btRow = PartnerBuild.BreakThrough(partner.TemplateId, partner.BreakThrough);
            if (btRow is null)
                violations.Add($"character {charId}: CUB #{partner.Id} invalid breakthrough {partner.BreakThrough}");
            else if (partner.Level < 1 || partner.Level > btRow.LevelLimit)
                violations.Add($"character {charId}: CUB #{partner.Id} level {partner.Level} outside 1..{btRow.LevelLimit}");

            HashSet<int> validMainSkills = skillTable.MainSkillGroupId
                .Where(g => g > 0)
                .SelectMany(g => PartnerMainSkillsByGroup.Value.TryGetValue(g, out HashSet<int>? ids) ? ids : Enumerable.Empty<int>())
                .ToHashSet();
            HashSet<int> validPassiveSkills = skillTable.PassiveSkillGroupId
                .Where(g => g > 0 && PartnerPassiveSkillByGroup.Value.ContainsKey(g))
                .Select(g => PartnerPassiveSkillByGroup.Value[g])
                .ToHashSet();

            HashSet<int> seenSkills = [];
            int wornMain = 0;
            int wornPassive = 0;
            foreach (PartnerSkillData skill in partner.SkillList ?? [])
            {
                if (!seenSkills.Add(skill.Id))
                {
                    violations.Add($"character {charId}: CUB #{partner.Id} duplicate skill {skill.Id}");
                    continue;
                }
                int maxLevel = PartnerBuild.SkillMax(skill.Id);
                if (maxLevel <= 0 || skill.Level < 1 || skill.Level > maxLevel)
                    violations.Add($"character {charId}: CUB #{partner.Id} skill {skill.Id} level {skill.Level} outside 1..{maxLevel}");
                if (skill.Type == 1)
                {
                    if (!validMainSkills.Contains(skill.Id))
                        violations.Add($"character {charId}: CUB #{partner.Id} main skill {skill.Id} not in partner pool");
                    if (skill.IsWear)
                        wornMain++;
                }
                else if (skill.Type == 2)
                {
                    if (!validPassiveSkills.Contains(skill.Id))
                        violations.Add($"character {charId}: CUB #{partner.Id} passive skill {skill.Id} not in partner pool");
                    if (skill.IsWear)
                        wornPassive++;
                }
                else
                {
                    violations.Add($"character {charId}: CUB #{partner.Id} unknown skill type {skill.Type}");
                }
            }
            if (wornMain > 1)
                violations.Add($"character {charId}: CUB #{partner.Id} wears {wornMain} main skills (max 1)");
            if (qRow is not null && wornPassive > qRow.SkillColumnCount)
                violations.Add($"character {charId}: CUB #{partner.Id} wears {wornPassive} passive skills (max {qRow.SkillColumnCount})");
        }
    }

    /// <summary>
    /// Validates a remote P2P War Zone area lineup record's characters, qualities, partners, and BP against authoritative tables.
    /// </summary>
    internal static bool IsValidRemoteLineup(P2P.P2PArenaAreaRecord rec)
    {
        HashSet<int> seenChars = [];
        for (int slot = 0; slot < Math.Min(3, rec.CharacterList.Count); slot++)
        {
            int charId = rec.CharacterList[slot];
            if (charId < 0)
                return false;
            if (charId == 0)
                continue;
            if (!seenChars.Add(charId)
                || !Character.IsOwnableCharacter((uint)charId)
                || !Characters.Value.ContainsKey(charId))
                return false;

            if (slot < rec.QualityList.Count)
            {
                int quality = rec.QualityList[slot];
                if (quality < 0 || (quality > 0
                    && (!QualitiesByCharacter.Value.TryGetValue(charId, out HashSet<int>? validQualities)
                        || !validQualities.Contains(quality))))
                    return false;
            }

            if (slot < rec.PartnerList.Count)
            {
                int partnerTemplateId = rec.PartnerList[slot];
                if (partnerTemplateId < 0
                    || (partnerTemplateId > 0 && !Partners.Value.ContainsKey(partnerTemplateId)))
                    return false;
            }

            if (slot < rec.AbilityList.Count)
            {
                int ability = rec.AbilityList[slot];
                if (ability < 0)
                    return false;
                if (ability > 0)
                {
                    long maxAbility = CharacterPower.MaxPossibleAbility((uint)charId);
                    if (maxAbility > 0 && ability > maxAbility)
                        return false;
                }
            }
        }
        return true;
    }

    internal static bool AreValidRemoteCharacterIds(IReadOnlyList<int>? characterIds)
    {
        if (characterIds is null || characterIds.Count == 0)
            return true;
        foreach (int id in characterIds)
        {
            if (id < 0)
                return false;
            if (id > 0 && (!Character.IsOwnableCharacter((uint)id) || !Characters.Value.ContainsKey(id)))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Clamps over-cap character, skill, equip, resonance, hypertune, overrun, and CUB fields back to authoritative table limits.
    /// Returns the number of fields/entries sanitized.
    /// </summary>
    internal static int SanitizeAccount(Session session, out List<CharacterData> modifiedChars, out List<EquipData> modifiedEquips, out List<PartnerData> modifiedPartners)
    {
        modifiedChars = [];
        modifiedEquips = [];
        modifiedPartners = [];
        if (session.character is null)
            return 0;

        int fixes = 0;
        foreach (CharacterData character in session.character.Characters)
        {
            if (character.Id > int.MaxValue
                || !Characters.Value.TryGetValue(checked((int)character.Id), out CharacterTable? charRow))
                continue;
            int charId = checked((int)character.Id);

            bool charDirty = false;
            int maxLevel = PlayerBuild.MaxLevel(character);
            if (maxLevel > 0 && (character.Level < 1 || character.Level > maxLevel))
            {
                character.Level = Math.Clamp(character.Level, 1, maxLevel);
                charDirty = true;
                fixes++;
            }
            List<int> validQualities = PlayerBuild.Qualities(character);
            if (validQualities.Count > 0 && !validQualities.Contains(character.Quality))
            {
                character.Quality = ClampToValid(character.Quality, validQualities);
                charDirty = true;
                fixes++;
            }
            int maxStar = PlayerBuild.MaxStar(character, character.Quality);
            if (character.Star < 0 || character.Star > maxStar)
            {
                character.Star = Math.Clamp(character.Star, 0, maxStar);
                charDirty = true;
                fixes++;
            }
            List<int> validGrades = PlayerBuild.Grades(character);
            if (validGrades.Count > 0 && !validGrades.Contains(character.Grade))
            {
                character.Grade = ClampToValid(character.Grade, validGrades);
                charDirty = true;
                fixes++;
            }
            int maxLiberate = MaxLiberateByCharacter.Value.GetValueOrDefault(charId);
            if (character.LiberateLv < 0 || character.LiberateLv > maxLiberate)
            {
                character.LiberateLv = Math.Clamp(character.LiberateLv, 0, maxLiberate);
                charDirty = true;
                fixes++;
            }
            int maxTrust = MaxTrustByCharacter.Value.GetValueOrDefault(charId);
            if (maxTrust > 0 && (character.TrustLv < 0 || character.TrustLv > maxTrust))
            {
                character.TrustLv = Math.Clamp(character.TrustLv, 0, maxTrust);
                charDirty = true;
                fixes++;
            }

            // Sanitize carried equips first so skill resonance / overrun bonuses are valid before clamping skills.
            List<EquipData> carriedEquips = session.character.Equips.Where(e => e.CharacterId == charId).ToList();
            HashSet<int> occupiedSites = [];
            foreach (EquipData equip in carriedEquips)
            {
                bool eqDirty = false;
                EquipTable? eqRow = Character.ResolveEquipTemplate(equip.TemplateId);
                if (eqRow is null
                    || !occupiedSites.Add(eqRow.Site)
                    || (eqRow.CharacterType != 0 && eqRow.CharacterType != charRow.Type)
                    || (eqRow.Site == 0 && eqRow.Type != charRow.EquipType))
                {
                    equip.CharacterId = 0;
                    eqDirty = true;
                    fixes++;
                }
                else
                {
                    int maxBt = PlayerBuild.MaxBreakthrough(equip.TemplateId);
                    if (equip.Breakthrough < 0 || equip.Breakthrough > maxBt || Character.ResolveEquipBreakThrough(equip.TemplateId, equip.Breakthrough) is null)
                    {
                        equip.Breakthrough = Math.Clamp(equip.Breakthrough, 0, maxBt);
                        eqDirty = true;
                        fixes++;
                    }
                    EquipBreakThroughTable? btRow = Character.ResolveEquipBreakThrough(equip.TemplateId, equip.Breakthrough);
                    if (btRow is not null && (equip.Level < 1 || equip.Level > btRow.LevelLimit))
                    {
                        equip.Level = Math.Clamp(equip.Level, 1, btRow.LevelLimit);
                        eqDirty = true;
                        fixes++;
                    }
                    if (SanitizeEquipResonancesAndExtras(charId, equip, eqRow) is int eqFixes && eqFixes > 0)
                    {
                        eqDirty = true;
                        fixes += eqFixes;
                    }
                }
                if (eqDirty)
                    modifiedEquips.Add(equip);
            }

            List<EquipData> remainingCarried = session.character.Equips.Where(e => e.CharacterId == charId).ToList();
            IReadOnlyDictionary<int, int> skillPlus = FightModule.BuildCharacterSkillPlus(session, character);
            Dictionary<uint, int> validSkillToGroup = [];
            if (CharacterSkills.Value.TryGetValue(charId, out CharacterSkillTable? skillRow))
            {
                foreach (int groupId in skillRow.SkillGroupId.Where(id => id > 0).Distinct())
                {
                    foreach (uint sid in Character.ResolveCharacterSkillIdsForGroupId(groupId))
                        validSkillToGroup.TryAdd(sid, groupId);
                }
            }
            if (character.SkillList is not null)
            {
                HashSet<uint> seenSkills = [];
                HashSet<int> seenGroups = [];
                for (int i = character.SkillList.Count - 1; i >= 0; i--)
                {
                    CharacterSkill sk = character.SkillList[i];
                    if (!validSkillToGroup.TryGetValue(sk.Id, out int gid) || !seenSkills.Add(sk.Id) || !seenGroups.Add(gid))
                    {
                        character.SkillList.RemoveAt(i);
                        charDirty = true;
                        fixes++;
                        continue;
                    }
                    int sid = checked((int)sk.Id);
                    int maxCap = Math.Max(1, Math.Min(Character.SkillUpgradeTerminalLevel(sid), Character.EffectiveSkillCap(remainingCarried, character, sid, skillPlus)));
                    if (sk.Level < 1 || sk.Level > maxCap)
                    {
                        sk.Level = Math.Clamp(sk.Level, 1, maxCap);
                        charDirty = true;
                        fixes++;
                    }
                }
            }

            if (character.EnhanceSkillList is not null)
            {
                Dictionary<uint, int> enhanceToGroup = [];
                foreach (EnhanceSkillGroupTable g in PlayerBuild.EnhanceGroups(character))
                {
                    foreach (int sid in g.SkillId.Where(id => id > 0))
                        enhanceToGroup.TryAdd((uint)sid, g.Id);
                }
                HashSet<uint> seenEnh = [];
                HashSet<int> seenEnhGroups = [];
                for (int i = character.EnhanceSkillList.Count - 1; i >= 0; i--)
                {
                    CharacterSkill sk = character.EnhanceSkillList[i];
                    if (!enhanceToGroup.TryGetValue(sk.Id, out int gid) || !seenEnh.Add(sk.Id) || !seenEnhGroups.Add(gid))
                    {
                        character.EnhanceSkillList.RemoveAt(i);
                        charDirty = true;
                        fixes++;
                        continue;
                    }
                    int maxEnh = Character.EnhanceSkillMaxLevel(checked((int)sk.Id));
                    if (maxEnh <= 0)
                    {
                        character.EnhanceSkillList.RemoveAt(i);
                        charDirty = true;
                        fixes++;
                        continue;
                    }
                    if (sk.Level < 1 || sk.Level > maxEnh)
                    {
                        sk.Level = Math.Clamp(sk.Level, 1, maxEnh);
                        charDirty = true;
                        fixes++;
                    }
                }
            }

            if (charDirty)
                modifiedChars.Add(character);
        }

        // Sanitize carried CUBs.
        if (session.character.Partners is not null)
        {
            HashSet<int> carriersWithPartner = [];
            foreach (PartnerData partner in session.character.Partners)
            {
                bool pDirty = false;
                if (partner.CharacterId > 0 && !carriersWithPartner.Add(partner.CharacterId))
                {
                    partner.CharacterId = 0;
                    pDirty = true;
                    fixes++;
                }
                if (!Partners.Value.ContainsKey(partner.TemplateId)
                    || !PartnerSkills.Value.TryGetValue(partner.TemplateId, out PartnerSkillTable? skillTable))
                {
                    if (partner.CharacterId != 0)
                    {
                        partner.CharacterId = 0;
                        pDirty = true;
                        fixes++;
                    }
                }
                else
                {
                    List<PartnerQualityTable> qs = PartnerBuild.Qualities(partner.TemplateId);
                    PartnerQualityTable? qRow = qs.Find(r => r.Quality == partner.Quality);
                    if (qRow is null && qs.Count > 0)
                    {
                        int clampedQ = ClampToValid(partner.Quality, qs.Select(r => r.Quality).ToList());
                        qRow = qs.Find(r => r.Quality == clampedQ) ?? qs[0];
                        partner.Quality = qRow.Quality;
                        pDirty = true;
                        fixes++;
                    }
                    List<PartnerBreakThroughTable> bts = PartnerBuild.BreakThroughs(partner.TemplateId);
                    PartnerBreakThroughTable? btRow = bts.Find(r => r.BreakTimes == partner.BreakThrough);
                    if (btRow is null && bts.Count > 0)
                    {
                        int clampedBt = ClampToValid(partner.BreakThrough, bts.Select(r => r.BreakTimes).ToList());
                        btRow = bts.Find(r => r.BreakTimes == clampedBt) ?? bts[0];
                        partner.BreakThrough = btRow.BreakTimes;
                        pDirty = true;
                        fixes++;
                    }
                    if (btRow is not null && (partner.Level < 1 || partner.Level > btRow.LevelLimit))
                    {
                        partner.Level = Math.Clamp(partner.Level, 1, btRow.LevelLimit);
                        pDirty = true;
                        fixes++;
                    }
                    HashSet<int> validMain = skillTable.MainSkillGroupId
                        .Where(g => g > 0)
                        .SelectMany(g => PartnerMainSkillsByGroup.Value.TryGetValue(g, out HashSet<int>? ids) ? ids : Enumerable.Empty<int>())
                        .ToHashSet();
                    HashSet<int> validPassive = skillTable.PassiveSkillGroupId
                        .Where(g => g > 0 && PartnerPassiveSkillByGroup.Value.ContainsKey(g))
                        .Select(g => PartnerPassiveSkillByGroup.Value[g])
                        .ToHashSet();
                    HashSet<int> seen = [];
                    int wornMain = 0;
                    int wornPassive = 0;
                    int maxPassiveWorn = qRow?.SkillColumnCount ?? 0;
                    for (int i = (partner.SkillList?.Count ?? 0) - 1; i >= 0; i--)
                    {
                        PartnerSkillData sk = partner.SkillList![i];
                        int maxLv = PartnerBuild.SkillMax(sk.Id);
                        bool validPool = (sk.Type == 1 && validMain.Contains(sk.Id))
                            || (sk.Type == 2 && validPassive.Contains(sk.Id));
                        if (maxLv <= 0 || !validPool || !seen.Add(sk.Id))
                        {
                            partner.SkillList.RemoveAt(i);
                            pDirty = true;
                            fixes++;
                            continue;
                        }
                        if (sk.Level < 1 || sk.Level > maxLv)
                        {
                            sk.Level = Math.Clamp(sk.Level, 1, maxLv);
                            pDirty = true;
                            fixes++;
                        }
                        if (sk.IsWear)
                        {
                            if (sk.Type == 1 && ++wornMain > 1)
                            {
                                sk.IsWear = false;
                                pDirty = true;
                                fixes++;
                            }
                            else if (sk.Type == 2 && ++wornPassive > maxPassiveWorn)
                            {
                                sk.IsWear = false;
                                pDirty = true;
                                fixes++;
                            }
                        }
                    }
                }
                if (pDirty)
                    modifiedPartners.Add(partner);
            }
        }
        return fixes;
    }

    private static int SanitizeEquipResonancesAndExtras(int charId, EquipData equip, EquipTable eqRow)
    {
        int fixes = 0;
        if (equip.ResonanceInfo is { Count: > 0 })
        {
            int maxSlots = EquipBuild.ResonanceSlots(eqRow);
            bool memory = eqRow.Site > 0;
            EquipResonanceTable? resTable = EquipResonances.Value.GetValueOrDefault(checked((int)equip.TemplateId));
            HashSet<int> seenSlots = [];
            for (int i = equip.ResonanceInfo.Count - 1; i >= 0; i--)
            {
                ResonanceInfo res = equip.ResonanceInfo[i];
                bool ok = resTable is not null
                    && res.Slot >= 1
                    && res.Slot <= maxSlots
                    && seenSlots.Add(res.Slot)
                    && res.TemplateId > 0
                    && res.Type switch
                    {
                        EquipResonanceType.Attrib => !memory
                            ? resTable.AttribPoolId.Any(p => p > 0 && AttribPoolEntries.Value.Contains((p, res.TemplateId)))
                            : resTable.AttribPoolId.ElementAtOrDefault(res.Slot - 1) is int ap and > 0
                                && AttribPoolEntries.Value.Contains((ap, res.TemplateId)),
                        EquipResonanceType.CharacterSkill => memory
                            && resTable.CharacterSkillPoolId.ElementAtOrDefault(res.Slot - 1) is int sp and > 0
                            && res.CharacterId > 0
                            && CharacterSkills.Value.GetValueOrDefault(res.CharacterId) is CharacterSkillTable bs
                            && EquipModule.CharacterOwnsResonanceSkill(bs, sp, res.TemplateId, CharacterSkillPools.Value, CharacterSkillGroups.Value),
                        EquipResonanceType.WeaponSkill => !memory
                            && resTable.WeaponSkillPoolId.ElementAtOrDefault(res.Slot - 1) is int wp and > 0
                            && WeaponSkillPools.Value.Any(entry => entry.PoolId == wp
                                && (res.CharacterId <= 0 || entry.CharacterId == res.CharacterId)
                                && entry.SkillId.Contains(res.TemplateId)),
                        _ => false
                    };
                if (!ok)
                {
                    equip.ResonanceInfo.RemoveAt(i);
                    fixes++;
                }
            }
        }
        if (equip.AwakeSlotList is { Count: > 0 })
        {
            if (!EquipBuild.CanHypertune(equip))
            {
                fixes += equip.AwakeSlotList.Count;
                equip.AwakeSlotList.Clear();
            }
            else
            {
                HashSet<int> seen = [];
                for (int i = equip.AwakeSlotList.Count - 1; i >= 0; i--)
                {
                    bool validSlot = false;
                    try
                    {
                        int slot = Convert.ToInt32(equip.AwakeSlotList[i], CultureInfo.InvariantCulture);
                        validSlot = slot is (1 or 2)
                            && seen.Add(slot)
                            && equip.ResonanceInfo?.Any(r => r.Slot == slot) == true
                            && EquipModule.CanAwakeEquipSlot(equip, slot);
                    }
                    catch { }
                    if (!validSlot)
                    {
                        equip.AwakeSlotList.RemoveAt(i);
                        fixes++;
                    }
                }
            }
        }
        if (equip.WeaponOverrunData is not null)
        {
            WeaponOverrunData ov = equip.WeaponOverrunData;
            if (eqRow.Site != 0 || eqRow.WeaponSkillId <= 0)
            {
                if (ov.Level != 0 || ov.ChoseSuit != 0 || (ov.ActiveSuits?.Count ?? 0) > 0)
                {
                    ov.Level = 0;
                    ov.ChoseSuit = 0;
                    ov.ActiveSuits?.Clear();
                    fixes++;
                }
            }
            else
            {
                int maxOv = PlayerBuild.MaxWeaponOverrunLevel(equip.TemplateId);
                if (ov.Level < 0 || ov.Level > maxOv)
                {
                    ov.Level = Math.Clamp(ov.Level, 0, maxOv);
                    fixes++;
                }
                if (ov.Level == 0 && ov.ChoseSuit != 0)
                {
                    ov.ChoseSuit = 0;
                    fixes++;
                }
                if (ov.ChoseSuit != 0 && ov.ChoseSuit is not (1 or 2) && !SixStarMemorySuits.Value.Contains(ov.ChoseSuit))
                {
                    ov.ChoseSuit = 0;
                    fixes++;
                }
            }
        }
        return fixes;
    }

    private static int ClampToValid(int value, List<int> valid)
    {
        if (value <= valid[0])
            return valid[0];
        if (value >= valid[^1])
            return valid[^1];
        int best = valid[0];
        int bestDist = Math.Abs(value - best);
        for (int i = 1; i < valid.Count; i++)
        {
            int dist = Math.Abs(value - valid[i]);
            if (dist < bestDist)
            {
                best = valid[i];
                bestDist = dist;
            }
        }
        return best;
    }
}
