using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.Table.V2.share.character.skill;
using AscNet.Table.V2.share.equip;

namespace AscNet.Common.Database
{
    public partial class Character
    {
        private static readonly Lazy<Dictionary<int, int>> skillEffectMaxLevels = new(() =>
            TableReaderV2.Parse<CharacterSkillLevelEffectTable>()
                .GroupBy(row => row.SkillId)
                .ToDictionary(group => group.Key, group => group.Max(row => row.Level)));
        // Normal play stops at the first level >= 1 whose CharacterSkillUpgrade row is missing or costless
        // (UpgradeCharacterSkillGroup: "a missing or cost-less transition row marks the terminal level").
        private static readonly Lazy<Dictionary<int, int>> skillUpgradeTerminalLevels = new(() =>
            TableReaderV2.Parse<CharacterSkillUpgradeTable>()
                .GroupBy(row => row.SkillId)
                .ToDictionary(group => group.Key, group =>
                {
                    HashSet<int> paid = group.Where(row => row.UseCoin.GetValueOrDefault() != 0
                        || row.UseSkillPoint.GetValueOrDefault() != 0).Select(row => row.Level).ToHashSet();
                    int level = 1;
                    while (paid.Contains(level))
                        level++;
                    return level;
                }));

        private static readonly Lazy<ILookup<int, WeaponOverrunTable>> overrunsByWeapon = new(() =>
            TableReaderV2.Parse<WeaponOverrunTable>().ToLookup(row => row.WeaponId));

        /// <summary>Highest level of the skill the client has a CharacterSkillLevelEffect row for (0 = unknown skill).</summary>
        public static int SkillEffectMaxLevel(int skillId) => skillEffectMaxLevels.Value.GetValueOrDefault(skillId);

        /// <summary>
        /// Highest base level normal play can reach (first missing/costless CharacterSkillUpgrade row);
        /// int.MaxValue when the skill has no upgrade rows.
        /// </summary>
        public static int SkillUpgradeTerminalLevel(int skillId) =>
            skillUpgradeTerminalLevels.Value.GetValueOrDefault(skillId, int.MaxValue);

        /// <summary>Highest effective level any skill may reach (base + every bonus): the client's battle limit.</summary>
        public const int SkillLevelLimit = 35;

        /// <summary>
        /// Highest effective level (base + bonuses) the skill may reach: <see cref="SkillLevelLimit"/>, or the end of the
        /// skill's CharacterSkillLevelEffect rows when they stop earlier (the battle hangs loading above the last row).
        /// 0 when the client has no effect rows for the skill.
        /// </summary>
        public static int SkillLevelCeiling(int skillId)
        {
            int effectMax = SkillEffectMaxLevel(skillId);
            return effectMax <= 0 ? 0 : Math.Min(SkillLevelLimit, effectMax);
        }

        /// <summary>What adds to one skill's base level in battle, by source.</summary>
        public readonly record struct SkillBonus(int Resonance, int Overrun, int BorderPact)
        {
            public int Total => Resonance + Overrun + BorderPact;
        }

        /// <summary>
        /// Levels the client adds on top of a base skill level (XFightCharacterManager.GetCharSkillLevelMap):
        /// one per awareness CharacterSkill resonance bound to this character whose skill group contains
        /// the skill, every active overrun row's UpSkillGroupLevel whose group contains the skill, and
        /// <paramref name="skillPlus"/> (Border Pact, NpcData.CharacterSkillPlus). Only equips carried by
        /// the character count, as in NpcData.Equips.
        /// </summary>
        public static int SkillBonusLevels(IEnumerable<EquipData> equips, CharacterData character, int skillId,
            IReadOnlyDictionary<int, int>? skillPlus = null) => SkillBonusParts(equips, character, skillId, skillPlus).Total;

        /// <summary><see cref="SkillBonusLevels"/>, split by source.</summary>
        public static SkillBonus SkillBonusParts(IEnumerable<EquipData> equips, CharacterData character, int skillId,
            IReadOnlyDictionary<int, int>? skillPlus = null)
        {
            Dictionary<int, IReadOnlyList<uint>> groups = SkillGroupsById.Value;
            int resonanceBonus = 0, overrunBonus = 0;
            int borderPact = skillPlus?.GetValueOrDefault(skillId) ?? 0;
            foreach (EquipData equip in equips.Where(equip => equip.CharacterId == character.Id))
            {
                foreach (ResonanceInfo resonance in equip.ResonanceInfo ?? [])
                {
                    if (resonance.Type == EquipResonanceType.CharacterSkill && resonance.CharacterId == character.Id
                        && groups.Values.Any(skills => skills.Contains((uint)resonance.TemplateId) && skills.Contains((uint)skillId)))
                        resonanceBonus++;
                }

                int overrunLevel = equip.WeaponOverrunData?.Level ?? 0;
                if (overrunLevel <= 0)
                    continue;
                foreach (IGrouping<int, WeaponOverrunTable> level in overrunsByWeapon.Value[(int)equip.TemplateId]
                             .Where(row => row.Level <= overrunLevel).GroupBy(row => row.Level))
                {
                    WeaponOverrunTable? row = level.FirstOrDefault(row => row.CharacterId == equip.CharacterId)
                        ?? level.FirstOrDefault(row => row.CharacterId == 0);
                    if (row is { UpSkillGroupId: > 0, UpSkillGroupLevel: > 0 }
                        && groups.TryGetValue(row.UpSkillGroupId, out IReadOnlyList<uint>? skills)
                        && skills.Contains((uint)skillId))
                        overrunBonus += row.UpSkillGroupLevel;
                }
            }
            return new SkillBonus(resonanceBonus, overrunBonus, borderPact);
        }

        private static readonly Lazy<Dictionary<int, IReadOnlyList<uint>>> SkillGroupsById = new(() =>
            BuildCharacterSkillIdsByGroupId(TableReaderV2.Parse<AscNet.Table.V2.share.character.skill.CharacterSkillGroupTable>()));

        /// <summary>
        /// Highest base level allowed by the normal character and account commands. The upgrade table is the authority
        /// for those commands; effect rows may contain higher client data for tools and battle reconstruction.
        /// </summary>
        public static int EffectiveSkillCap(IEnumerable<EquipData> equips, CharacterData character, int skillId,
            IReadOnlyDictionary<int, int>? skillPlus = null)
        {
            int terminal = SkillUpgradeTerminalLevel(skillId);
            int ceiling = SkillLevelCeiling(skillId);
            return ceiling <= 0 ? terminal : Math.Min(terminal, ceiling - SkillBonusLevels(equips, character, skillId, skillPlus));
        }

        /// Highest base level accepted by DbTool editing, bounded by the client's effect table rather than the normal
        /// upgrade terminal. Normal gameplay and GM commands must use <see cref="EffectiveSkillCap"/>.
        public static int EditingSkillCap(IEnumerable<EquipData> equips, CharacterData character, int skillId,
            IReadOnlyDictionary<int, int>? skillPlus = null)
        {
            int ceiling = SkillLevelCeiling(skillId);
            return (ceiling <= 0 ? SkillUpgradeTerminalLevel(skillId) : ceiling)
                - SkillBonusLevels(equips, character, skillId, skillPlus);
        }

        /// <summary>
        /// Border Pact levels as sent to battle (NpcData.CharacterSkillPlus), lowered where a skill's base level plus its
        /// gear bonuses plus Border Pact would pass <see cref="SkillLevelCeiling"/>: a garrison made after the skill was
        /// raised must not take the battle past the client's last effect row.
        /// </summary>
        public static Dictionary<int, int> ClampSkillPlus(IEnumerable<EquipData> equips, CharacterData character,
            Dictionary<int, int> skillPlus)
        {
            if (skillPlus.Count == 0)
                return skillPlus;
            List<EquipData> carried = equips.Where(equip => equip.CharacterId == character.Id).ToList();
            Dictionary<int, int> clamped = new(skillPlus.Count);
            foreach ((int skillId, int plus) in skillPlus)
            {
                int ceiling = SkillLevelCeiling(skillId);
                CharacterSkill? skill = character.SkillList?.Find(row => row.Id == (uint)skillId);
                if (ceiling <= 0 || skill is null)
                {
                    clamped[skillId] = plus;
                    continue;
                }
                int room = ceiling - skill.Level - SkillBonusLevels(carried, character, skillId);
                int kept = Math.Clamp(plus, 0, Math.Max(0, room));
                if (kept > 0 || plus <= 0)
                    clamped[skillId] = plus <= 0 ? plus : kept;
            }
            return clamped;
        }
    }
}
