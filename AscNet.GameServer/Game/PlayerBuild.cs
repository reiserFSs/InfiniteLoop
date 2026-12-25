using AscNet.Common;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.character;
using AscNet.Table.V2.share.character.enhanceskill;
using AscNet.Table.V2.share.character.grade;
using AscNet.Table.V2.share.character.quality;
using AscNet.Table.V2.share.character.skill;
using AscNet.Table.V2.share.equip;
using AscNet.Table.V2.share.exhibition;
using AscNet.Table.V2.share.item;
using AscNet.Table.V2.share.trust;

namespace AscNet.GameServer.Game;

/// <summary>A build-up step the tables do not allow; the message is shown to the player as it is.</summary>
internal sealed class PlayerBuildException(string message) : Exception(message);

/// <summary>
/// The "build it up" steps shared by the in-game commands (/character, /equip, /item) and the database tool's player page.
/// Every step changes the session's player, characters and bag in memory only: callers save and, when the player is online,
/// send the pushes. Limits come from the tables the client reads.
/// </summary>
internal static class PlayerBuild
{
    // ---- character limits ----

    public static CharacterTable Template(CharacterData character) =>
        TableReaderV2.Parse<CharacterTable>().Find(row => row.Id == character.Id)
            ?? throw new PlayerBuildException($"Character {character.Id} is not in the character table.");

    public static int MaxLevel(CharacterData character) =>
        Character.characterLevelUpTemplates
            .Where(row => row.Type == Template(character).LevelUpTemplateId)
            .Select(row => row.Level)
            .DefaultIfEmpty()
            .Max();

    public static List<int> Grades(CharacterData character) =>
        TableReaderV2.Parse<CharacterGradeTable>().Where(row => row.CharacterId == character.Id)
            .Select(row => row.Grade).Order().ToList();

    public static List<int> Qualities(CharacterData character) =>
        TableReaderV2.Parse<CharacterQualityTable>().Where(row => row.CharacterId == character.Id)
            .Select(row => row.Quality).Order().ToList();

    // CharacterActivateStarRequest: Star counts up to StarUseCount.Count of the (Type, Quality) fragment row.
    public static int MaxStar(CharacterData character, int quality) =>
        TableReaderV2.Parse<CharacterQualityFragmentTable>()
            .Find(row => row.Type == Template(character).Type && row.Quality == quality)?.StarUseCount.Count ?? 0;

    public static List<int> TrustLevels(CharacterData character) =>
        TableReaderV2.Parse<CharacterTrustExpTable>().Where(row => row.CharacterId == character.Id)
            .Select(row => row.TrustLv).Order().ToList();

    public static int SkillCap(Session session, CharacterData character, int skillId, bool editing = false)
    {
        IReadOnlyDictionary<int, int> plus = FightModule.BuildCharacterSkillPlus(session, character);
        return editing
            ? Character.EditingSkillCap(session.character.Equips, character, skillId, plus)
            : Character.EffectiveSkillCap(session.character.Equips, character, skillId, plus);
    }

    public static IEnumerable<EnhanceSkillGroupTable> EnhanceGroups(CharacterData character)
    {
        EnhanceSkillTable? row = TableReaderV2.Parse<EnhanceSkillTable>().Find(candidate => candidate.CharacterId == character.Id);
        return row is null ? [] : row.SkillGroupId.Where(id => id > 0).Distinct()
            .Select(id => TableReaderV2.Parse<EnhanceSkillGroupTable>().Find(group => group.Id == id))
            .OfType<EnhanceSkillGroupTable>().Where(group => group.SkillId.Any(skill => skill > 0));
    }

    // ---- character steps ----

    /// <summary>Enhance (awakening) groups already unlocked, plus groups whose unlock condition is met; null = the table maximum.</summary>
    public static void SetAwaken(Session session, CharacterData character, int? requested)
    {
        List<(EnhanceSkillGroupTable Group, int SkillId)> targets = [];
        foreach (EnhanceSkillGroupTable group in EnhanceGroups(character))
        {
            CharacterSkill? current = character.EnhanceSkillList.Find(row => group.SkillId.Contains((int)row.Id));
            int skillId = current is null ? group.SkillId.First(id => id > 0) : (int)current.Id;
            List<EnhanceSkillUpgradeTable> rows = Character.OrderedEnhanceSkillUpgrades(skillId);
            if (current is null && (rows.Count == 0 || !Character.MeetsCharacterSkillCondition(character,
                    rows[0].ConditionId, session.player.GatherRewards, session.player.PlayerData.Level)))
                continue;
            targets.Add((group, skillId));
        }
        if (targets.Count == 0)
            throw new PlayerBuildException($"Character {character.Id} has no unlocked or unlockable awaken skill group.");
        int limit = targets.Min(target => Character.EnhanceSkillMaxLevel(target.SkillId));
        int level = requested ?? limit;
        if (level < 1 || level > limit)
            throw new PlayerBuildException($"Awaken level must be 1-{limit}.");
        foreach ((EnhanceSkillGroupTable group, int skillId) in targets)
        {
            CharacterSkill? current = character.EnhanceSkillList.Find(row => group.SkillId.Contains((int)row.Id));
            if (current is null)
                character.EnhanceSkillList.Add(new CharacterSkill { Id = (uint)skillId, Level = level });
            else
                current.Level = level;
        }
    }

    /// <summary>
    /// Every unlocked or unlockable awaken group to its own table maximum. A raised group can meet another group's unlock
    /// condition, so this repeats until no new group opens; a second max then changes nothing.
    /// A shared "set awaken N" uses the lowest group maximum instead (see <see cref="SetAwaken"/>).
    /// </summary>
    public static void MaxAwaken(Session session, CharacterData character)
    {
        for (int pass = 0; pass < 16; pass++)
        {
            int groups = character.EnhanceSkillList.Count;
            foreach (EnhanceSkillGroupTable group in EnhanceGroups(character))
            {
                CharacterSkill? current = character.EnhanceSkillList.Find(row => group.SkillId.Contains((int)row.Id));
                int skillId = current is null ? group.SkillId.First(id => id > 0) : (int)current.Id;
                List<EnhanceSkillUpgradeTable> rows = Character.OrderedEnhanceSkillUpgrades(skillId);
                if (current is null && (rows.Count == 0 || !Character.MeetsCharacterSkillCondition(character,
                        rows[0].ConditionId, session.player.GatherRewards, session.player.PlayerData.Level)))
                    continue;
                int max = Character.EnhanceSkillMaxLevel(skillId);
                if (max < 1)
                    continue;
                if (current is null)
                    character.EnhanceSkillList.Add(new CharacterSkill { Id = (uint)skillId, Level = max });
                else
                    current.Level = max;
            }
            if (character.EnhanceSkillList.Count == groups)
                return;
        }
    }

    /// <summary>
    /// Level, quality, stars, grade, trust, liberation and awakening to the table maximum; claimed liberation milestones are
    /// added to <paramref name="newGatherIds"/> (their reward goods are not granted).
    /// </summary>
    public static void MaxProgress(Session session, CharacterData character, List<int> newGatherIds)
    {
        character.Level = MaxLevel(character);
        character.Exp = 0;
        character.Quality = Qualities(character).DefaultIfEmpty(character.Quality).Max();
        character.Star = MaxStar(character, character.Quality);
        character.Grade = Grades(character).DefaultIfEmpty(character.Grade).Max();
        List<int> trust = TrustLevels(character);
        character.TrustLv = trust.DefaultIfEmpty(character.TrustLv).Max();
        character.TrustExp = 0;

        // Liberation is the claimed Exhibition milestones (conditions read GatherRewards, not LiberateLv).
        foreach (ExhibitionRewardTable reward in TableReaderV2.Parse<ExhibitionRewardTable>()
                     .Where(row => row.CharacterId == character.Id))
        {
            if (session.player.AddGatherReward(reward.Id))
                newGatherIds.Add(reward.Id);
            character.LiberateLv = Math.Max(character.LiberateLv, reward.LevelId);
        }
        Character.EnsureLiberateBallMagic(character);

        session.character.UnlockQualityGatedSkills(character, session.player.GatherRewards);
        UnlockEligibleSkillGroups(session, character);
        if (EnhanceGroups(character).Any())
        {
            MaxAwaken(session, character);
        }
    }

    // Liberation-gated groups (e.g. Ultima) are never auto-added at login; max performs the unlock request.
    public static void UnlockEligibleSkillGroups(Session session, CharacterData character)
    {
        CharacterSkillTable? skills = TableReaderV2.Parse<CharacterSkillTable>().Find(row => row.CharacterId == character.Id);
        foreach (int groupId in skills?.SkillGroupId.Where(id => id > 0).Distinct() ?? [])
        {
            IReadOnlyList<uint> groupSkills = Character.ResolveCharacterSkillIdsForGroupId(groupId);
            if (groupSkills.Count == 0 || character.SkillList.Any(skill => groupSkills.Contains(skill.Id)))
                continue;
            CharacterSkillUpgradeTable? initial = TableReaderV2.Parse<CharacterSkillUpgradeTable>()
                .Find(row => row.SkillId == (int)groupSkills[0] && row.Level == 0);
            if (initial is null || Character.MeetsCharacterSkillCondition(character, initial.ConditionId,
                    session.player.GatherRewards, session.player.PlayerData.Level))
                character.SkillList.Add(new CharacterSkill { Id = groupSkills[0], Level = 1 });
        }
    }

    /// <summary>
    /// One unlocked skill's base level. Normal commands use the upgrade terminal; DbTool callers opt into the higher client
    /// effect ceiling through <paramref name="editing"/>.
    /// </summary>
    public static void SetSkillLevel(Session session, CharacterData character, int skillId, int level, bool editing = false)
    {
        CharacterSkill skill = character.SkillList.Find(row => row.Id == (uint)skillId)
            ?? throw new PlayerBuildException($"Character {character.Id} has no unlocked skill {skillId}. Skills: " +
                string.Join(",", character.SkillList.Select(row => row.Id)));
        int cap = SkillCap(session, character, skillId, editing);
        if (level < 1 || level > cap)
        {
            string reason = editing
                ? $"effective limit {Character.SkillLevelCeiling(skillId)} minus resonance, overrun and Border Pact levels"
                : $"max {Character.SkillUpgradeTerminalLevel(skillId)}, bounded by effective limit {Character.SkillLevelCeiling(skillId)} minus resonance, overrun and Border Pact levels";
            throw new PlayerBuildException($"Skill {skillId} level must be 1-{Math.Max(cap, 0)} ({reason}).");
        }
        skill.Level = level;
    }

    /// <summary>
    /// One awaken (enhance) group to <paramref name="level"/>: a group that is not unlocked yet is unlocked only when its
    /// unlock condition is met, as CharacterUnlockEnhanceSkillRequest requires.
    /// </summary>
    public static void SetAwakenGroup(Session session, CharacterData character, int groupId, int level)
    {
        EnhanceSkillGroupTable group = EnhanceGroups(character).FirstOrDefault(row => row.Id == groupId)
            ?? throw new PlayerBuildException($"Character {character.Id} has no awaken skill group {groupId}.");
        CharacterSkill? current = character.EnhanceSkillList.Find(row => group.SkillId.Contains((int)row.Id));
        int skillId = current is null ? group.SkillId.First(id => id > 0) : (int)current.Id;
        if (current is null)
        {
            List<EnhanceSkillUpgradeTable> rows = Character.OrderedEnhanceSkillUpgrades(skillId);
            if (rows.Count == 0 || !Character.MeetsCharacterSkillCondition(character, rows[0].ConditionId,
                    session.player.GatherRewards, session.player.PlayerData.Level))
                throw new PlayerBuildException($"Awaken skill group {groupId} is still locked for character {character.Id}.");
        }
        int max = Character.EnhanceSkillMaxLevel(skillId);
        if (level < 1 || level > max)
            throw new PlayerBuildException($"Awaken level must be 1-{max}.");
        if (current is null)
            character.EnhanceSkillList.Add(new CharacterSkill { Id = (uint)skillId, Level = level });
        else
            current.Level = level;
    }

    /// <summary>Every unlocked skill to its normal or DbTool-selected base cap with the current gear and Border Pact.</summary>
    public static void MaxSkills(Session session, CharacterData character, bool editing = false)
    {
        foreach (CharacterSkill skill in character.SkillList)
            skill.Level = Math.Max(1, SkillCap(session, character, (int)skill.Id, editing));
    }

    /// <summary>Every ownable character the player does not have yet, granted the way a reward grants one.</summary>
    public static RewardApplicationResult AddMissingCharacters(Session session)
    {
        HashSet<uint> owned = session.character.Characters.Select(character => character.Id).ToHashSet();
        IEnumerable<Reward> rewards = TableReaderV2.Parse<CharacterTable>()
            .Where(character => Character.IsOwnableCharacter((uint)character.Id) && !owned.Contains((uint)character.Id))
            .Select(character => new Reward { Id = character.Id, Type = RewardType.Character });
        return RewardHandler.ApplyRewards(rewards, session);
    }

    // ---- equipment ----

    public static int MaxBreakthrough(uint templateId) =>
        TableReaderV2.Parse<EquipBreakThroughTable>().Where(row => (uint)row.EquipId == templateId).Select(row => row.Times).DefaultIfEmpty(0).Max();

    // Levels 1..N all present for this weapon as worn by `characterId` (row CharacterId 0 = any wearer).
    public static int MaxOverrunLevel(uint templateId, int characterId)
    {
        HashSet<int> levels = TableReaderV2.Parse<WeaponOverrunTable>()
            .Where(row => row.WeaponId == templateId && (row.CharacterId == 0 || row.CharacterId == characterId))
            .Select(row => row.Level)
            .ToHashSet();
        int max = 0;
        while (levels.Contains(max + 1))
            max++;
        return max;
    }

    // Levels 1..N all present for this weapon template across any wearer (a harmonized weapon keeps its level when borrowed).
    public static int MaxWeaponOverrunLevel(uint templateId)
    {
        HashSet<int> levels = TableReaderV2.Parse<WeaponOverrunTable>()
            .Where(row => row.WeaponId == templateId)
            .Select(row => row.Level)
            .ToHashSet();
        int max = 0;
        while (levels.Contains(max + 1))
            max++;
        return max;
    }

    public sealed record EquipMaxStep(EquipData Equip, EquipBreakThroughTable Step, int OverrunLevel);

    /// <summary>
    /// Breakthrough and level to the table maximum, weapon overrun to its highest level, hypertune slots for memories that
    /// can awaken. Wearers whose base skill levels would pass the client cap with the new overrun bonuses are lowered to it
    /// and returned in <paramref name="clampedCharacters"/>. Nothing changes when any equip has no breakthrough row.
    /// </summary>
    public static List<EquipMaxStep> MaxEquips(Session session, IReadOnlyList<EquipData> equips, out List<CharacterData> clampedCharacters, bool editing = false)
    {
        HashSet<int> awakeableTemplates = TableReaderV2.Parse<EquipAwakeTable>()
            .Select(row => row.Id)
            .ToHashSet();
        List<(EquipData Equip, EquipBreakThroughTable Step, int OverrunLevel, List<int> AwakeSlots)> plan = [];
        foreach (EquipData equip in equips)
        {
            int maxBt = MaxBreakthrough(equip.TemplateId);
            EquipBreakThroughTable step = Character.ResolveEquipBreakThrough(equip.TemplateId, maxBt)
                ?? throw new PlayerBuildException($"Rejected: #{equip.Id} has no breakthrough table row.");
            EquipTable? row = Character.ResolveEquipTemplate(equip.TemplateId);
            int maxOverrun = row is { Site: 0, WeaponSkillId: > 0 }
                ? MaxOverrunLevel(equip.TemplateId, equip.CharacterId)
                : 0;
            List<int> awakeSlots = [];
            if (row is { Site: > 0 } && awakeableTemplates.Contains((int)equip.TemplateId) && equip.ResonanceInfo is not null)
            {
                foreach (int slot in new[] { 1, 2 })
                {
                    if (equip.ResonanceInfo.Any(info => info.Slot == slot))
                        awakeSlots.Add(slot);
                }
            }
            plan.Add((equip, step, maxOverrun, awakeSlots));
        }

        foreach ((EquipData equip, EquipBreakThroughTable step, int overrunLevel, List<int> awakeSlots) in plan)
        {
            if (equip.Breakthrough != step.Times || equip.Level != step.LevelLimit)
                equip.Exp = 0;
            equip.Breakthrough = step.Times;
            equip.Level = step.LevelLimit;
            equip.IsRecycle = false;
            if (overrunLevel > 0)
            {
                equip.WeaponOverrunData ??= new();
                equip.WeaponOverrunData.ActiveSuits ??= [];
                equip.WeaponOverrunData.Level = Math.Max(equip.WeaponOverrunData.Level, overrunLevel);
            }
            if (awakeSlots.Count > 0)
            {
                equip.AwakeSlotList ??= [];
                foreach (int slot in awakeSlots)
                    if (!equip.AwakeSlotList.Any(existing => Convert.ToInt32(existing) == slot))
                        equip.AwakeSlotList.Add(slot);
            }
        }

        // Clamp any wearer's base skill level so overrun UpSkillGroupId bonuses cannot exceed the client effect cap.
        clampedCharacters = [];
        foreach (int characterId in plan.Where(p => p.OverrunLevel > 0 && p.Equip.CharacterId > 0).Select(p => p.Equip.CharacterId).Distinct())
        {
            CharacterData? wearer = session.character.Characters.Find(c => c.Id == (uint)characterId);
            if (wearer is null)
                continue;
            IReadOnlyDictionary<int, int> plus = FightModule.BuildCharacterSkillPlus(session, wearer);
            bool changed = false;
            foreach (CharacterSkill skill in wearer.SkillList)
            {
                int rawCap = editing
                    ? Character.EditingSkillCap(session.character.Equips, wearer, (int)skill.Id, plus)
                    : Character.EffectiveSkillCap(session.character.Equips, wearer, (int)skill.Id, plus);
                int cap = Math.Max(1, rawCap);
                if (skill.Level > cap)
                {
                    skill.Level = cap;
                    changed = true;
                }
            }
            if (changed)
                clampedCharacters.Add(wearer);
        }
        return plan.Select(p => new EquipMaxStep(p.Equip, p.Step, p.OverrunLevel)).ToList();
    }

    /// <summary>One level-1 copy of every equipment template the player does not own yet.</summary>
    public static List<EquipData> AddMissingEquips(Session session)
    {
        List<EquipData> added = [];
        HashSet<uint> ownedTemplateIds = session.character.Equips
            .Select(equip => equip.TemplateId)
            .ToHashSet();
        foreach (EquipTable equip in TableReaderV2.Parse<EquipTable>()
                     .Where(equip => !ownedTemplateIds.Contains((uint)equip.Id)))
        {
            EquipData? newEquip = session.character.AddEquip((uint)equip.Id);
            if (newEquip is not null)
            {
                ownedTemplateIds.Add(newEquip.TemplateId);
                added.Add(newEquip);
            }
        }
        return added;
    }

    // ---- items ----

    /// <summary>The count a bulk "add all" fills an item up to.</summary>
    public static long BatchAddMaxTargetCount(ItemTable itemTable)
    {
        // Gift and selection boxes are rendered as individual entries by the client.
        // Keep one copy during a bulk grant to avoid expanding the inventory excessively.
        if (itemTable.ItemType == (int)ItemType.Gift)
            return 1;

        return Math.Min(Inventory.GetMaxCount(itemTable), Inventory.GlobalItemMaxCount);
    }

    public sealed class ItemGrant
    {
        public List<Item> Items { get; } = [];
        public List<WeaponFashionData> WeaponFashions { get; } = [];
    }

    /// <summary>
    /// Every item in the item table: <paramref name="amount"/> more, or up to <see cref="BatchAddMaxTargetCount"/> when
    /// <paramref name="useMaxCount"/>. A weapon coating unlocks its weapon fashion instead of going into the bag. With
    /// <paramref name="neverLower"/> a balance already above the bulk target is left as it is. <paramref name="onCoatingUnlocked"/>
    /// runs once per coating that changed.
    /// </summary>
    public static ItemGrant AddAllItems(Session session, int amount, bool useMaxCount, bool neverLower,
        Action<List<WeaponFashionData>>? onCoatingUnlocked = null)
    {
        ItemGrant grant = new();
        foreach (ItemTable itemTable in TableReaderV2.Parse<ItemTable>())
        {
            List<WeaponFashionData> unlocked = [];
            bool? coating = UnlockWeaponCoating(session, itemTable.Id, amount != 0 || useMaxCount, unlocked);
            if (coating is not null)
            {
                if (coating == true)
                {
                    grant.WeaponFashions.AddRange(unlocked);
                    onCoatingUnlocked?.Invoke(unlocked);
                }
                continue;
            }
            Item? existingItem = session.inventory.Items.FirstOrDefault(x => x.Id == itemTable.Id);
            long currentCount = existingItem?.Count ?? 0;
            long targetCount = BatchAddMaxTargetCount(itemTable);
            long grantAmount = useMaxCount
                ? targetCount - currentCount
                : Math.Min(amount, targetCount - currentCount);
            if (neverLower && grantAmount <= 0)
                continue;
            grant.Items.Add(session.inventory.Do(itemTable.Id, (int)Math.Clamp(grantAmount, int.MinValue, int.MaxValue)));
        }
        return grant;
    }

    /// <summary>
    /// A weapon coating item is a ticket for WeaponFashion.Id (SubTypeParams[0]); the client never holds it in the bag, so a
    /// grant unlocks the fashion instead (same as RewardHandler). Null: not a coating. True: newly unlocked or made permanent.
    /// </summary>
    public static bool? UnlockWeaponCoating(Session session, int itemId, bool grant, List<WeaponFashionData> changed)
    {
        if (!RewardHandler.TryResolveWeaponFashionReward(itemId, out int weaponFashionId))
            return null;
        return grant && RewardHandler.UnlockWeaponFashionReward(weaponFashionId, session, changed);
    }
}
