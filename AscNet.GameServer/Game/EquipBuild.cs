using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.attrib;
using AscNet.Table.V2.share.character.skill;
using AscNet.Table.V2.share.equip;

namespace AscNet.GameServer.Game;

/// <summary>
/// One piece of equipment's level, breakthrough, resonance and weapon overrun, shared by the in-game /equip command and
/// the database tool. Every bound comes from the tables the client reads (EquipBreakThrough, EquipResonance, AttribPool,
/// CharacterSkillPool, WeaponSkillPool, WeaponOverrun) and skill bonuses stay under the client's CharacterSkillLevelEffect
/// cap. Steps change the session's data in memory only; a refusal throws <see cref="PlayerBuildException"/> with the
/// command's "Rejected: …" text and changes nothing.
/// </summary>
internal static class EquipBuild
{
    static PlayerBuildException Reject(string reason) => new($"Rejected: {reason}");

    public static string NameOf(EquipData equip) =>
        Character.ResolveEquipTemplate(equip.TemplateId)?.Name ?? $"template {equip.TemplateId}";

    /// <summary>The breakthrough and level a level change lands on; int.MaxValue = the template maximum.</summary>
    public static (int Breakthrough, int Level) PlanLevel(EquipData equip, int wanted)
    {
        int targetBt = wanted == int.MaxValue ? PlayerBuild.MaxBreakthrough(equip.TemplateId) : equip.Breakthrough;
        EquipBreakThroughTable step = Character.ResolveEquipBreakThrough(equip.TemplateId, targetBt)
            ?? throw new PlayerBuildException($"Rejected: #{equip.Id} has no breakthrough table row.");
        int level = wanted == int.MaxValue ? step.LevelLimit : wanted;
        if (level < 1 || level > step.LevelLimit)
            throw Reject($"#{equip.Id} {NameOf(equip)} level must be 1..{step.LevelLimit} at breakthrough {equip.Breakthrough} (raise it with /equip breakthrough or /equip max).");
        return (targetBt, level);
    }

    public static void ApplyLevel(EquipData equip, int breakthrough, int level)
    {
        if (equip.Breakthrough != breakthrough || equip.Level != level)
            equip.Exp = 0;
        equip.Breakthrough = breakthrough;
        equip.Level = level;
        equip.IsRecycle = false;
    }

    /// <summary>The breakthrough row a breakthrough change lands on; int.MaxValue = the template maximum.</summary>
    public static EquipBreakThroughTable PlanBreakthrough(EquipData equip, int wanted)
    {
        int max = PlayerBuild.MaxBreakthrough(equip.TemplateId);
        int step = wanted == int.MaxValue ? max : wanted;
        EquipBreakThroughTable? row = step < 0 ? null : Character.ResolveEquipBreakThrough(equip.TemplateId, step);
        return row ?? throw Reject($"#{equip.Id} {NameOf(equip)} breakthrough must be 0..{max}.");
    }

    public static void ApplyBreakthrough(EquipData equip, EquipBreakThroughTable step)
    {
        if (equip.Breakthrough != step.Times)
            equip.Exp = 0;
        equip.Breakthrough = step.Times;
        equip.Level = Math.Clamp(equip.Level, 1, step.LevelLimit);
        equip.IsRecycle = false;
    }

    // A candidate copy of the equip worn by `characterId`, with the proposed resonance/overrun state.
    static EquipData Simulate(EquipData equip, int characterId, List<ResonanceInfo> resonances, WeaponOverrunData overrun) => new()
    {
        Id = equip.Id,
        TemplateId = equip.TemplateId,
        CharacterId = characterId,
        ResonanceInfo = resonances,
        WeaponOverrunData = overrun
    };

    /// <summary>
    /// Rejects when the proposal raises a skill's bonus so base + bonuses passes the client's
    /// CharacterSkillLevelEffect maximum (the battle hangs above it).
    /// </summary>
    public static void RejectSkillCapOverflow(Session session, EquipData equip, int characterId, List<ResonanceInfo> resonances, WeaponOverrunData overrun, bool editing = false)
    {
        CharacterData? character = session.character.Characters.Find(c => c.Id == (uint)characterId);
        if (character is null)
            return;
        IReadOnlyDictionary<int, int> plus = FightModule.BuildCharacterSkillPlus(session, character);
        List<EquipData> others = session.character.Equips.Where(other => other.Id != equip.Id).ToList();
        List<EquipData> before = [.. others, Simulate(equip, characterId, equip.ResonanceInfo, equip.WeaponOverrunData)];
        List<EquipData> after = [.. others, Simulate(equip, characterId, resonances, overrun)];
        foreach (CharacterSkill skill in character.SkillList)
        {
            int skillId = (int)skill.Id;
            if (Character.SkillBonusLevels(after, character, skillId, plus) <= Character.SkillBonusLevels(before, character, skillId, plus))
                continue;
            int cap = editing
                ? Character.EditingSkillCap(after, character, skillId, plus)
                : Character.EffectiveSkillCap(after, character, skillId, plus);
            if (skill.Level > cap)
                throw Reject($"character {characterId} skill {skillId} is level {skill.Level}; with this change the client allows at most level {cap} " +
                    $"(max {Character.SkillLevelCeiling(skillId)} including resonance/overrun bonuses). Lower the skill level first.");
        }
    }

    /// <summary>Who wears each piece now, to compare against after a wearing change (<see cref="WornSkillOverflow"/>).</summary>
    public static Dictionary<uint, int> Wearers(Session session) =>
        session.character.Equips.GroupBy(equip => equip.Id).ToDictionary(group => group.Key, group => group.First().CharacterId);

    /// <summary>The characters who took a piece off or put one on since <paramref name="wearersBefore"/> (a new piece counts as off before).</summary>
    public static HashSet<int> Rewore(Session session, IReadOnlyDictionary<uint, int> wearersBefore)
    {
        HashSet<int> touched = [];
        foreach (EquipData equip in session.character.Equips)
        {
            int was = wearersBefore.GetValueOrDefault(equip.Id);
            if (was != equip.CharacterId)
            {
                touched.Add(was);
                touched.Add(equip.CharacterId);
            }
        }
        foreach ((uint id, int was) in wearersBefore)
            if (was != 0 && !session.character.Equips.Any(equip => equip.Id == id))
                touched.Add(was);
        touched.Remove(0);
        return touched;
    }

    /// <summary>
    /// After pieces changed hands (<paramref name="wearersBefore"/> from <see cref="Wearers"/>): the first skill of a
    /// character who now wears different gear whose base level passes the editing cap (base + resonance, overrun and Border
    /// Pact within the client's effect table) where it did not before; null when none. An
    /// edited skill can sit at 35 with no gear on, and wearing a memory that resonates it would take the battle past the
    /// client's last effect row, where it hangs.
    /// </summary>
    public static (int CharacterId, int SkillId, int Level, int Cap)? WornSkillOverflow(Session session, IReadOnlyDictionary<uint, int> wearersBefore)
    {
        List<EquipData> after = session.character.Equips;
        HashSet<int> touched = Rewore(session, wearersBefore);
        if (touched.Count == 0)
            return null;
        List<EquipData> before = after.Select(equip => new EquipData
        {
            Id = equip.Id,
            TemplateId = equip.TemplateId,
            CharacterId = wearersBefore.GetValueOrDefault(equip.Id),
            ResonanceInfo = equip.ResonanceInfo,
            WeaponOverrunData = equip.WeaponOverrunData,
        }).ToList();
        foreach (int characterId in touched.Order())
        {
            CharacterData? character = session.character.Characters.Find(c => c.Id == (uint)characterId);
            if (character is null)
                continue;
            IReadOnlyDictionary<int, int> plus = FightModule.BuildCharacterSkillPlus(session, character);
            foreach (CharacterSkill skill in character.SkillList)
            {
                int skillId = (int)skill.Id;
                if (Character.SkillLevelCeiling(skillId) <= 0)
                    continue;
                int capAfter = Character.EditingSkillCap(after, character, skillId, plus);
                if (skill.Level > capAfter && capAfter < Character.EditingSkillCap(before, character, skillId, plus))
                    return (characterId, skillId, skill.Level, Math.Max(capAfter, 0));
            }
        }
        return null;
    }

    /// <summary>
    /// Lowers the base skill levels of the given characters where base + gear bonuses would pass the editing cap, as
    /// "max equipment" does for an overrun; returns the characters it lowered.
    /// </summary>
    public static List<CharacterData> ClampSkillsToCap(Session session, IEnumerable<int> characterIds)
    {
        List<CharacterData> lowered = [];
        foreach (int characterId in characterIds.Where(id => id > 0).Distinct())
        {
            CharacterData? character = session.character.Characters.Find(c => c.Id == (uint)characterId);
            if (character is null)
                continue;
            IReadOnlyDictionary<int, int> plus = FightModule.BuildCharacterSkillPlus(session, character);
            bool changed = false;
            foreach (CharacterSkill skill in character.SkillList)
            {
                if (Character.SkillLevelCeiling((int)skill.Id) <= 0)
                    continue;
                int cap = Math.Max(1, Character.EditingSkillCap(session.character.Equips, character, (int)skill.Id, plus));
                if (skill.Level > cap)
                {
                    skill.Level = cap;
                    changed = true;
                }
            }
            if (changed)
                lowered.Add(character);
        }
        return lowered;
    }

    /// <summary>Resonance slots of the equip: 1-2 for memories, 1-3 for weapons.</summary>
    public static int ResonanceSlots(EquipTable row) => row.Site > 0 ? 2 : 3;

    /// <summary>
    /// Sets (or with kind "clear" empties) one resonance slot: "attrib" from the slot's AttribPool, "skill" from the
    /// memory slot's CharacterSkillPool for the bound character, "weaponskill" from the weapon slot's WeaponSkillPool.
    /// <paramref name="boundCharacter"/> null binds the wearer.
    /// </summary>
    public static void SetResonance(Session session, EquipData equip, int slot, string kind, int id, int? boundCharacter, bool editing = false)
    {
        EquipTable row = Character.ResolveEquipTemplate(equip.TemplateId)
            ?? throw new PlayerBuildException($"Rejected: #{equip.Id} has no equip table row.");
        bool memory = row.Site > 0;
        if (slot < 1 || slot > ResonanceSlots(row))
            throw Reject($"resonance slot must be 1..{(memory ? 2 : 3)} for this equip.");
        List<ResonanceInfo> resonances = equip.ResonanceInfo.Where(info => info.Slot != slot).ToList();

        if (kind != "clear")
        {
            if (kind is not ("attrib" or "skill" or "weaponskill") || id <= 0)
                throw Reject("use: resonance <recordId> <slot> clear | attrib|skill|weaponskill <id> [characterId].");
            EquipResonanceTable? table = TableReaderV2.Parse<EquipResonanceTable>().Find(r => r.Id == equip.TemplateId);
            int characterId = boundCharacter ?? equip.CharacterId;
            if ((memory || kind != "attrib") && characterId == 0)
                throw Reject("this resonance needs a character: wear the equip or pass characterId.");
            if (characterId != 0 && !session.character.Characters.Any(c => c.Id == (uint)characterId))
                throw Reject($"character {characterId} is not owned.");

            EquipResonanceType type;
            if (kind == "attrib")
            {
                int pool = table?.AttribPoolId.ElementAtOrDefault(slot - 1) ?? 0;
                if (pool <= 0 || !TableReaderV2.Parse<AttribPoolTable>().Any(entry => entry.PoolId == pool && entry.Id == id))
                    throw Reject($"attribute entry {id} is not in this equip's slot {slot} pool (AttribPool).");
                type = EquipResonanceType.Attrib;
            }
            else if (kind == "skill")
            {
                int pool = table?.CharacterSkillPoolId.ElementAtOrDefault(slot - 1) ?? 0;
                if (!memory || pool <= 0 || !EquipModule.CharacterOwnsResonanceSkill(
                        TableReaderV2.Parse<CharacterSkillTable>().Find(skills => skills.CharacterId == characterId), pool, id,
                        TableReaderV2.Parse<CharacterSkillPoolTable>(), TableReaderV2.Parse<CharacterSkillGroupTable>()))
                    throw Reject($"skill {id} is not in this memory's slot {slot} skill pool for character {characterId}.");
                type = EquipResonanceType.CharacterSkill;
            }
            else
            {
                int pool = table?.WeaponSkillPoolId.ElementAtOrDefault(slot - 1) ?? 0;
                if (memory)
                    throw Reject("weapon skill resonance applies to weapons only.");
                if (pool <= 0 || !TableReaderV2.Parse<WeaponSkillPoolTable>().Any(entry =>
                        entry.PoolId == pool && entry.CharacterId == characterId && entry.SkillId.Contains(id)))
                    throw Reject($"weapon skill {id} is not in this weapon's slot {slot} pool for character {characterId}.");
                type = EquipResonanceType.WeaponSkill;
            }
            resonances.Add(new ResonanceInfo { Slot = slot, Type = type, CharacterId = characterId, TemplateId = id });
            if (type == EquipResonanceType.CharacterSkill)
                RejectSkillCapOverflow(session, equip, characterId, resonances, equip.WeaponOverrunData, editing);
        }

        equip.ResonanceInfo = resonances.OrderBy(info => info.Slot).ToList();
        equip.UnconfirmedResonanceInfo.RemoveAll(info => info.Slot == slot);
        session.PendingEquipResonances.Remove((equip.Id, slot));
        equip.IsRecycle = false;
    }

    /// <summary>Memories that can be hypertuned (awakened): a memory with an EquipAwake row.</summary>
    public static bool CanHypertune(EquipData equip) =>
        Character.ResolveEquipTemplate(equip.TemplateId) is { Site: > 0 }
        && TableReaderV2.Parse<EquipAwakeTable>().Any(row => row.Id == equip.TemplateId);

    public static bool IsHypertuned(EquipData equip, int slot) => EquipModule.HasAwakeSlot(equip, slot);

    /// <summary>
    /// Hypertunes (awakens) one resonance slot of a memory, or takes it back, under the game's own rule
    /// (EquipAwakeRequest): slot 1 or 2, a resonance in that slot, the memory at its highest breakthrough and level. The
    /// tool grants it without the hypertune materials; taking it back is the tool's own step (the game has none).
    /// </summary>
    public static void SetHypertune(EquipData equip, int slot, bool on)
    {
        if (!CanHypertune(equip))
            throw Reject($"#{equip.Id} cannot be hypertuned (only memories with a hypertune recipe can).");
        if (slot is not (1 or 2))
            throw Reject("hypertune slots are 1 and 2.");
        equip.AwakeSlotList ??= [];
        if (!on)
        {
            equip.AwakeSlotList.RemoveAll(value => Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture) == slot);
            return;
        }
        if (IsHypertuned(equip, slot))
            return;
        if (equip.ResonanceInfo?.Any(info => info.Slot == slot) != true)
            throw Reject($"Resonance slot {slot} is empty; hypertuning needs its resonance first.");
        if (!EquipModule.CanAwakeEquipSlot(equip, slot))
            throw Reject("The memory must be at its highest level and breakthrough before hypertuning.");
        equip.AwakeSlotList.Add(slot);
        equip.AwakeSlotList.Sort((a, b) => Convert.ToInt32(a).CompareTo(Convert.ToInt32(b)));
        equip.IsRecycle = false;
    }

    /// <summary>Refuses an equip that is not a weapon; also makes sure its overrun state exists.</summary>
    public static EquipTable RequireWeapon(EquipData equip)
    {
        EquipTable? row = Character.ResolveEquipTemplate(equip.TemplateId);
        if (row is not { Site: 0, WeaponSkillId: > 0 })
            throw Reject($"#{equip.Id} is not a weapon.");
        equip.WeaponOverrunData ??= new();
        equip.WeaponOverrunData.ActiveSuits ??= [];
        return row;
    }

    /// <summary>Activates and chooses a 6-star memory suit for the weapon's overrun (Harmony).</summary>
    public static void ChooseOverrunSuit(EquipData equip, int suitId)
    {
        RequireWeapon(equip);
        if (equip.WeaponOverrunData.Level <= 0)
            throw Reject("raise the overrun level first.");
        if (!TableReaderV2.Parse<EquipTable>().Any(suit => suit.SuitId == suitId && suit.Quality == 6))
            throw Reject($"suit {suitId} is not a 6-star memory suit.");
        if (!equip.WeaponOverrunData.ActiveSuits.Contains(suitId))
            equip.WeaponOverrunData.ActiveSuits.Add(suitId);
        equip.WeaponOverrunData.ChoseSuit = suitId;
    }

    /// <summary>Sets the weapon's overrun level; int.MaxValue = the highest level for its current wearer.</summary>
    public static void SetOverrunLevel(Session session, EquipData equip, int level, bool editing = false)
    {
        RequireWeapon(equip);
        int max = PlayerBuild.MaxOverrunLevel(equip.TemplateId, equip.CharacterId);
        if (level == int.MaxValue)
            level = max;
        if (level < 0 || level > max)
            throw Reject($"overrun level must be 0..{max} for this weapon{(equip.CharacterId == 0 ? " (character-specific levels need it worn by that character)" : "")}.");

        WeaponOverrunData overrun = new() { Level = level, ActiveSuits = level > 0 ? [.. equip.WeaponOverrunData.ActiveSuits] : [], ChoseSuit = level > 0 ? equip.WeaponOverrunData.ChoseSuit : 0 };
        if (equip.CharacterId > 0)
            RejectSkillCapOverflow(session, equip, equip.CharacterId, equip.ResonanceInfo, overrun, editing);
        equip.WeaponOverrunData = overrun;
        equip.IsRecycle = false;
    }
}
