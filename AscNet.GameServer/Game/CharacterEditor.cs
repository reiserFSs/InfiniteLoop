using AscNet.Common;
using AscNet.Common.Database;
using AscNet.Common.Database.Transfer;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.attrib;
using AscNet.Table.V2.share.character;
using AscNet.Table.V2.share.character.enhanceskill;
using AscNet.Table.V2.share.character.skill;
using AscNet.Table.V2.share.equip;
using AscNet.Table.V2.share.exhibition;
using AscNet.Table.V2.share.fashion;
using AscNet.Table.V2.share.item;
using AscNet.Table.V2.share.partner;
using AscNet.Table.V2.share.weaponfashion;
using PartnerSkillInfoTable = AscNet.Table.V2.client.partner.PartnerSkillInfoTable;

namespace AscNet.GameServer.Game;

/// <summary>
/// The database tool's character screen: one character's skills, awakening, worn gear with its resonance and overrun,
/// outfits and carried CUB, and the player's CUBs. Reads change nothing. Every write runs on the player's saved data through
/// a session that is never connected (<see cref="OfflinePlayerBuild.Run"/>), is journaled so it can be undone, and follows
/// the game's own rules: the in-game commands' shared steps (<see cref="PlayerBuild"/>, <see cref="EquipBuild"/>,
/// <see cref="PartnerBuild"/>) or the game's own request handlers (<see cref="OfflineRequests"/>).
/// </summary>
public static class CharacterEditor
{
    // ---- views ----

    public sealed record SkillOption(int Id, string? Name);

    /// <summary>One skill group as the game's skill screen lists it: tab, place, the skill in use, its level and cap.</summary>
    public sealed record SkillGroupView(int GroupId, int Tab, int Order, IReadOnlyList<SkillOption> Options, int? SkillId, int Level,
        int Cap, int EffectMax, int Bonus, bool Unlocked, bool CanUnlock, int? LiberationStep,
        int Ceiling = 0, int BonusResonance = 0, int BonusOverrun = 0, int BonusBorderPact = 0);

    public sealed record AwakenGroupView(int GroupId, int Order, IReadOnlyList<SkillOption> Options, int? SkillId, int Level, int Max,
        bool Unlocked, bool CanUnlock);

    public sealed record LiberationStepView(int Level, IReadOnlyList<int> SkillGroups, bool Reached);

    public sealed record ResonanceView(int Slot, string Kind, int Id, string Label, int CharacterId);

    public sealed record SuitView(int Id, string Name);

    public sealed record OverrunView(int Level, int Max, int ChoseSuit, IReadOnlyList<int> ActiveSuits);

    public sealed record GearView(uint Id, uint TemplateId, string Name, int Site, int Quality, int Level, int MaxLevel, int Breakthrough,
        int MaxBreakthrough, IReadOnlyList<int> Breakthroughs, int ResonanceSlots, IReadOnlyList<ResonanceView> Resonances,
        OverrunView? Overrun, int CharacterId, string? Wearer)
    {
        /// <summary>The level cap at each of <see cref="Breakthroughs"/> (same order).</summary>
        public IReadOnlyList<int> LevelCaps => Breakthroughs.Select(step => Character.ResolveEquipBreakThrough(TemplateId, step)?.LevelLimit ?? 1).ToList();
    }

    public sealed record SlotView(int Site, GearView? Equip);

    public sealed record OutfitView(long Id, string Name);

    public sealed record PartnerSkillView(int Id, int Type, string? Name, int Level, int Max, bool Worn);

    public sealed record PartnerView(int Id, int TemplateId, string Name, int Level, int LevelLimit, int Breakthrough,
        IReadOnlyList<int> Breakthroughs, int Quality, IReadOnlyList<int> Qualities, int CharacterId, string? Carrier,
        IReadOnlyList<PartnerSkillView> Skills, int Star, int EnhancementLevel, bool Locked, bool InTeam)
    {
        /// <summary>The level cap at each of <see cref="Breakthroughs"/> (same order).</summary>
        public IReadOnlyList<int> LevelCaps => Breakthroughs.Select(step => PartnerBuild.BreakThrough(TemplateId, step)?.LevelLimit ?? 1).ToList();
    }

    public sealed record CharacterDetail(uint Id, string Name, string? Detail, int Level, int Quality, int Grade, int LiberateLv,
        IReadOnlyList<SkillGroupView> Skills, IReadOnlyList<AwakenGroupView> Awaken, IReadOnlyList<LiberationStepView> Liberation,
        IReadOnlyList<SlotView> Gear, long FashionId, IReadOnlyList<OutfitView> Fashions, int WeaponFashionId,
        IReadOnlyList<OutfitView> WeaponFashions, PartnerView? Partner);

    public sealed record GearCandidate(uint Id, uint TemplateId, string Name, int Quality, int Level, int Breakthrough, int CharacterId,
        string? Wearer);

    public sealed record ResonanceChoice(string Kind, int Id, string Label);

    // ---- table helpers ----

    internal static CharacterTable? CharacterRow(uint id) => TableReaderV2.Parse<CharacterTable>().Find(row => row.Id == id);

    internal static string CharacterName(uint id)
    {
        CharacterTable? row = CharacterRow(id);
        return row is null ? "#" + id : string.IsNullOrWhiteSpace(row.TradeName) ? row.Name : $"{row.Name} · {row.TradeName}";
    }

    static readonly Lazy<Dictionary<int, string>> WeaponFashionNames = new(() =>
    {
        Dictionary<int, string> names = [];
        foreach (ItemTable item in TableReaderV2.Parse<ItemTable>()
                     .Where(item => item.ItemType == (int)ItemType.WeaponFashion && item.SubTypeParams.Count > 0 && item.SubTypeParams[0] > 0))
            names.TryAdd(item.SubTypeParams[0], item.Name);
        return names;
    });

    internal static string SuitName(int suitId)
    {
        EquipTable? member = TableReaderV2.Parse<EquipTable>().Find(row => row.SuitId == suitId && row.Site > 0);
        return member?.Name ?? "#" + suitId;
    }

    internal static string? PartnerSkillName(int skillId, int level) =>
        TableReaderV2.Parse<PartnerSkillInfoTable>().Find(row => row.SkillId == skillId && row.Level == Math.Max(1, level))?.Name
            ?? TableReaderV2.Parse<PartnerSkillInfoTable>().Find(row => row.SkillId == skillId)?.Name;

    static CharacterData Owned(Session session, uint characterId) =>
        session.character.Characters.Find(row => row.Id == characterId)
            ?? throw new EditRejected("not-owned", $"The player has no character {characterId}.");

    static EquipData OwnedEquip(Session session, uint equipId) =>
        session.character.Equips.Find(row => row.Id == equipId)
            ?? throw new EditRejected("not-owned", $"The player has no equipment #{equipId}.");

    static PartnerData OwnedPartner(Session session, int partnerId) =>
        session.character.Partners?.Find(row => row.Id == partnerId)
            ?? throw new EditRejected("not-owned", $"The player has no CUB #{partnerId}.");

    // ---- reading ----

    public static CharacterDetail Read(long uid, uint characterId) => OfflinePlayerBuild.Read(uid, session =>
    {
        CharacterData character = Owned(session, characterId);
        IReadOnlyDictionary<int, int> plus = FightModule.BuildCharacterSkillPlus(session, character);
        List<ExhibitionRewardTable> liberation = TableReaderV2.Parse<ExhibitionRewardTable>()
            .Where(row => row.CharacterId == characterId).OrderBy(row => row.LevelId).ToList();

        List<SkillGroupView> skills = [];
        CharacterSkillTable? skillRow = TableReaderV2.Parse<CharacterSkillTable>().Find(row => row.CharacterId == characterId);
        if (skillRow is not null)
        {
            Dictionary<int, int> order = [];
            for (int index = 0; index < skillRow.SkillGroupId.Count; index++)
            {
                int groupId = skillRow.SkillGroupId[index];
                if (groupId <= 0 || skills.Any(view => view.GroupId == groupId))
                    continue;
                int tab = index < skillRow.Pos.Count ? skillRow.Pos[index] : 0;
                order[tab] = order.GetValueOrDefault(tab) + 1;
                IReadOnlyList<uint> groupSkills = Character.ResolveCharacterSkillIdsForGroupId(groupId);
                CharacterSkill? current = character.SkillList.LastOrDefault(skill => groupSkills.Contains(skill.Id));
                int? step = liberation.Find(row => row.SkillGroupId == groupId)?.LevelId;
                bool canUnlock = false;
                if (current is null && groupSkills.Count > 0)
                {
                    CharacterSkillUpgradeTable? initial = TableReaderV2.Parse<CharacterSkillUpgradeTable>()
                        .Find(row => row.SkillId == (int)groupSkills[0] && row.Level == 0);
                    canUnlock = initial is null || Character.MeetsCharacterSkillCondition(character, initial.ConditionId,
                        session.player.GatherRewards, session.player.PlayerData.Level);
                }
                int skillId = (int)(current?.Id ?? (groupSkills.Count > 0 ? groupSkills[0] : 0));
                int cap = skillId > 0 ? Math.Max(0, PlayerBuild.SkillCap(session, character, skillId, editing: true)) : 0;
                Character.SkillBonus bonus = skillId > 0 ? Character.SkillBonusParts(session.character.Equips, character, skillId, plus) : default;
                skills.Add(new SkillGroupView(groupId, tab, order[tab], groupSkills.Select(id => new SkillOption((int)id, null)).ToList(),
                    current is null ? null : (int)current.Id, current?.Level ?? 0, cap,
                    skillId > 0 ? Character.SkillEffectMaxLevel(skillId) : 0,
                    bonus.Total, current is not null, canUnlock, step,
                    skillId > 0 ? Character.SkillLevelCeiling(skillId) : 0, bonus.Resonance, bonus.Overrun, bonus.BorderPact));
            }
        }

        List<AwakenGroupView> awaken = [];
        int awakenOrder = 0;
        foreach (EnhanceSkillGroupTable group in PlayerBuild.EnhanceGroups(character))
        {
            List<int> options = group.SkillId.Where(id => id > 0).Distinct().ToList();
            CharacterSkill? current = character.EnhanceSkillList.Find(row => options.Contains((int)row.Id));
            int skillId = current is null ? options[0] : (int)current.Id;
            bool canUnlock = false;
            if (current is null)
            {
                List<EnhanceSkillUpgradeTable> rows = Character.OrderedEnhanceSkillUpgrades(skillId);
                canUnlock = rows.Count > 0 && Character.MeetsCharacterSkillCondition(character, rows[0].ConditionId,
                    session.player.GatherRewards, session.player.PlayerData.Level);
            }
            awaken.Add(new AwakenGroupView(group.Id, ++awakenOrder, options.Select(id => new SkillOption(id, null)).ToList(),
                current is null ? null : (int)current.Id, current?.Level ?? 0, Character.EnhanceSkillMaxLevel(skillId), current is not null, canUnlock));
        }

        List<SlotView> gear = [];
        foreach (int site in Enumerable.Range(0, 7))
        {
            EquipData? worn = session.character.Equips.Find(equip => equip.CharacterId == (int)characterId
                && Character.ResolveEquipTemplate(equip.TemplateId)?.Site == site);
            gear.Add(new SlotView(site, worn is null ? null : Gear(session, worn)));
        }

        List<OutfitView> fashions = (session.character.Fashions ?? [])
            .Where(owned => !owned.IsLock)
            .Select(owned => (owned, row: TableReaderV2.Parse<FashionTable>().Find(row => row.Id == owned.Id)))
            .Where(pair => pair.row?.CharacterId == (int)characterId)
            .Select(pair => new OutfitView(pair.owned.Id, pair.row!.Name))
            .ToList();

        int equipType = CharacterRow(characterId)?.EquipType ?? 0;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        List<OutfitView> weaponFashions = session.character.WeaponFashions
            .Where(owned => owned.ExpireTime == 0 || owned.ExpireTime > now)
            .Where(owned => TableReaderV2.Parse<WeaponFashionTable>().Find(row => row.Id == owned.Id)?.EquipType == equipType)
            .Select(owned => new OutfitView(owned.Id, WeaponFashionNames.Value.GetValueOrDefault(owned.Id) ?? "#" + owned.Id))
            .ToList();
        int weaponFashionId = session.character.WeaponFashions.Find(owned => owned.UseCharacterList.Contains((int)characterId))?.Id ?? 0;

        PartnerData? carried = session.character.Partners?.Find(partner => partner.CharacterId == (int)characterId);
        return new CharacterDetail(character.Id, CharacterRow(characterId)?.Name ?? "#" + characterId, CharacterRow(characterId)?.TradeName,
            character.Level, character.Quality, character.Grade, character.LiberateLv, skills, awaken,
            liberation.GroupBy(row => row.LevelId).Select(step => new LiberationStepView(step.Key,
                step.Where(row => row.SkillGroupId > 0).Select(row => row.SkillGroupId!.Value).ToList(),
                step.All(row => session.player.GatherRewards.Contains(row.Id)))).ToList(),
            gear, character.FashionId, fashions, weaponFashionId, weaponFashions, carried is null ? null : Partner(session, carried));
    });

    internal static GearView Gear(Session session, EquipData equip)
    {
        EquipTable? row = Character.ResolveEquipTemplate(equip.TemplateId);
        List<int> breakthroughs = TableReaderV2.Parse<EquipBreakThroughTable>().Where(step => step.EquipId == equip.TemplateId)
            .Select(step => step.Times).Distinct().Order().ToList();
        bool resonant = row is not null && TableReaderV2.Parse<EquipResonanceTable>().Any(table => table.Id == equip.TemplateId);
        bool weapon = row is { Site: 0, WeaponSkillId: > 0 };
        return new GearView(equip.Id, equip.TemplateId, row?.Name ?? "#" + equip.TemplateId, row?.Site ?? 0, row?.Quality ?? 0,
            equip.Level, Character.ResolveEquipBreakThrough(equip.TemplateId, equip.Breakthrough)?.LevelLimit ?? equip.Level,
            equip.Breakthrough, breakthroughs.DefaultIfEmpty(equip.Breakthrough).Max(), breakthroughs,
            resonant ? EquipBuild.ResonanceSlots(row!) : 0,
            (equip.ResonanceInfo ?? []).OrderBy(info => info.Slot).Select(info => Resonance(info)).ToList(),
            weapon ? new OverrunView(equip.WeaponOverrunData?.Level ?? 0, PlayerBuild.MaxOverrunLevel(equip.TemplateId, equip.CharacterId),
                equip.WeaponOverrunData?.ChoseSuit ?? 0, equip.WeaponOverrunData?.ActiveSuits?.ToList() ?? []) : null,
            equip.CharacterId, equip.CharacterId > 0 ? CharacterName((uint)equip.CharacterId) : null);
    }

    static ResonanceView Resonance(ResonanceInfo info)
    {
        (string kind, string label) = info.Type switch
        {
            EquipResonanceType.Attrib => ("attrib", AttribLabel(info.TemplateId)),
            EquipResonanceType.CharacterSkill => ("skill", "#" + info.TemplateId),
            EquipResonanceType.WeaponSkill => ("weaponskill", "#" + info.TemplateId),
            _ => ("other", "#" + info.TemplateId),
        };
        return new ResonanceView(info.Slot, kind, info.TemplateId, label, info.CharacterId);
    }

    internal static string AttribLabel(int id)
    {
        AttribPoolTable? row = TableReaderV2.Parse<AttribPoolTable>().Find(entry => entry.Id == id);
        return row is null ? "#" + id : string.IsNullOrWhiteSpace(row.Description) ? row.Name : row.Description;
    }

    static PartnerView Partner(Session session, PartnerData partner)
    {
        List<PartnerBreakThroughTable> breakthroughs = PartnerBuild.BreakThroughs(partner.TemplateId);
        List<PartnerQualityTable> qualities = PartnerBuild.Qualities(partner.TemplateId);
        int star = partner.Quality < 6 ? qualities.Find(row => row.Quality == partner.Quality)?.StarCostChipCount
            .Where(cost => cost > 0).Select((cost, index) => cost <= partner.StarSchedule ? index + 1 : 0).DefaultIfEmpty().Max() ?? 0 : 0;
        int enhancement = Math.Max(0, partner.Level) + breakthroughs.Where(row => row.BreakTimes < partner.BreakThrough).Sum(row => row.LevelLimit);
        return new PartnerView(partner.Id, partner.TemplateId, PartnerBuild.Name(partner.TemplateId), partner.Level,
            breakthroughs.Find(row => row.BreakTimes == partner.BreakThrough)?.LevelLimit ?? partner.Level, partner.BreakThrough,
            breakthroughs.Select(row => row.BreakTimes).ToList(), partner.Quality, qualities.Select(row => row.Quality).ToList(),
            partner.CharacterId, partner.CharacterId > 0 ? CharacterName((uint)partner.CharacterId) : null,
            (partner.SkillList ?? []).Select(skill => new PartnerSkillView(skill.Id, skill.Type, PartnerSkillName(skill.Id, skill.Level),
                skill.Level, PartnerBuild.SkillMax(skill.Id), skill.IsWear)).ToList(), star, enhancement, partner.IsLock, PartnerInTeam(session, partner.Id));
    }

    static bool PartnerInTeam(Session session, int id) => session.player.TeamPrefabs?.Any(prefab =>
        prefab?.PartnerData?.Values.Any(data => data?.PartnerId == id) == true) == true;

    /// <summary>Equipment the character can wear in the slot: wearable templates, not already worn there by this character.</summary>
    public static IReadOnlyList<GearCandidate> Candidates(long uid, uint characterId, int site) => OfflinePlayerBuild.Read(uid, session =>
    {
        Owned(session, characterId);
        CharacterTable? character = CharacterRow(characterId);
        return session.character.Equips
            .Select(equip => (equip, row: Character.ResolveEquipTemplate(equip.TemplateId)))
            .Where(pair => pair.row is not null && pair.row.Site == site && pair.equip.CharacterId != (int)characterId
                && (site != 0 || pair.row.Type == character?.EquipType)
                && (pair.row.CharacterId == 0 || pair.row.CharacterId == (int)characterId))
            .OrderByDescending(pair => pair.row!.Quality).ThenBy(pair => pair.equip.CharacterId > 0).ThenByDescending(pair => pair.equip.Level)
            .Select(pair => new GearCandidate(pair.equip.Id, pair.equip.TemplateId, pair.row!.Name, pair.row.Quality, pair.equip.Level,
                pair.equip.Breakthrough, pair.equip.CharacterId, pair.equip.CharacterId > 0 ? CharacterName((uint)pair.equip.CharacterId) : null))
            .ToList();
    });

    /// <summary>What one resonance slot of the equip can hold for the character it is bound to (the wearer by default).</summary>
    public static IReadOnlyList<ResonanceChoice> ResonanceChoices(long uid, uint equipId, int slot) => OfflinePlayerBuild.Read(uid, session =>
    {
        EquipData equip = OwnedEquip(session, equipId);
        EquipTable row = Character.ResolveEquipTemplate(equip.TemplateId)
            ?? throw new EditRejected("bad-equip", $"Equipment #{equipId} has no table row.");
        EquipResonanceTable? table = TableReaderV2.Parse<EquipResonanceTable>().Find(r => r.Id == equip.TemplateId);
        if (table is null || slot < 1 || slot > EquipBuild.ResonanceSlots(row))
            return [];
        List<ResonanceChoice> choices = [];
        int attribPool = table.AttribPoolId.ElementAtOrDefault(slot - 1);
        if (attribPool > 0)
            choices.AddRange(TableReaderV2.Parse<AttribPoolTable>().Where(entry => entry.PoolId == attribPool)
                .Select(entry => new ResonanceChoice("attrib", entry.Id, AttribLabel(entry.Id))));
        int characterId = equip.CharacterId;
        if (characterId > 0 && row.Site > 0)
        {
            int skillPool = table.CharacterSkillPoolId.ElementAtOrDefault(slot - 1);
            CharacterSkillTable? skills = TableReaderV2.Parse<CharacterSkillTable>().Find(s => s.CharacterId == characterId);
            List<CharacterSkillPoolTable> pools = TableReaderV2.Parse<CharacterSkillPoolTable>();
            List<CharacterSkillGroupTable> groups = TableReaderV2.Parse<CharacterSkillGroupTable>();
            if (skillPool > 0)
                choices.AddRange(pools.Where(entry => entry.PoolId == skillPool).Select(entry => entry.SkillId).Distinct()
                    .Where(id => EquipModule.CharacterOwnsResonanceSkill(skills, skillPool, id, pools, groups))
                    .Select(id => new ResonanceChoice("skill", id, "#" + id)));
        }
        if (characterId > 0 && row.Site == 0)
        {
            int weaponPool = table.WeaponSkillPoolId.ElementAtOrDefault(slot - 1);
            if (weaponPool > 0)
                choices.AddRange(TableReaderV2.Parse<WeaponSkillPoolTable>()
                    .Where(entry => entry.PoolId == weaponPool && entry.CharacterId == characterId)
                    .SelectMany(entry => entry.SkillId).Where(id => id > 0).Distinct()
                    .Select(id => new ResonanceChoice("weaponskill", id, "#" + id)));
        }
        return choices;
    });

    /// <summary>The 6-star memory suits a weapon's overrun can choose.</summary>
    public static IReadOnlyList<SuitView> OverrunSuits() =>
        TableReaderV2.Parse<EquipTable>().Where(row => row.Quality == 6 && row.SuitId > 0).Select(row => row.SuitId).Distinct().Order()
            .Select(id => new SuitView(id, SuitName(id))).ToList();

    public static IReadOnlyList<PartnerView> Partners(long uid) => OfflinePlayerBuild.Read(uid, session =>
        (IReadOnlyList<PartnerView>)(session.character.Partners ?? []).OrderBy(partner => partner.Id).Select(partner => Partner(session, partner)).ToList());

    /// <summary>CUB templates the player can be given (any template with a skill configuration).</summary>
    public static IReadOnlyList<CatalogEntry> PartnerCatalog() =>
        PartnerBuild.AddableTemplates().Order()
            .Select(id => TableReaderV2.Parse<PartnerTable>().Find(row => row.Id == id))
            .OfType<PartnerTable>()
            .Select(row => new CatalogEntry(row.Id, row.Name, row.Desc, 0, row.InitQuality, 0, 0, false)).ToList();

    // ---- writes ----

    static OfflinePlayerBuild.Outcome Change(long uid, string note, Action<Session> step) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: {note}", session =>
        {
            step(session);
            session.character.SaveChecked();
            session.player.SaveChecked();
            return 1;
        });

    static void Game(int code, string what)
    {
        if (code != 0)
            throw new EditRejected("not-allowed", $"The game refused {what} (code {code}).");
    }

    public static OfflinePlayerBuild.Outcome SetSkillLevel(long uid, uint characterId, int skillId, int level) =>
        Change(uid, $"character {characterId} skill {skillId} level {level}", session =>
            PlayerBuild.SetSkillLevel(session, Owned(session, characterId), skillId, level, editing: true));

    /// <summary>Uses another skill of the same group (CharacterSwitchSkillRequest); the level stays.</summary>
    public static OfflinePlayerBuild.Outcome SwitchSkill(long uid, uint characterId, int skillId) =>
        Change(uid, $"character {characterId} uses skill {skillId}", session =>
        {
            CharacterData character = Owned(session, characterId);
            if (!character.SkillList.Any(skill => Character.ResolveCharacterSkillIdsForGroupId(GroupOf(skill.Id)).Contains((uint)skillId)))
                throw new EditRejected("not-allowed", $"Skill {skillId} is not an option of one of character {characterId}'s skills.");
            Game(OfflineRequests.Call(session, new CharacterSwitchSkillRequest { SkillId = skillId }, CharacterModule.CharacterSwitchSkillRequestHandler),
                "this skill switch");
        });

    static int GroupOf(uint skillId) =>
        TableReaderV2.Parse<CharacterSkillGroupTable>().Find(group => group.SkillId.Contains((int)skillId))?.Id ?? 0;

    /// <summary>Unlocks every skill group the character's rank, liberation and level already allow, as the game's max does.</summary>
    public static OfflinePlayerBuild.Outcome UnlockSkills(long uid, uint characterId) =>
        Change(uid, $"character {characterId} skills unlocked", session =>
        {
            CharacterData character = Owned(session, characterId);
            session.character.UnlockQualityGatedSkills(character, session.player.GatherRewards);
            PlayerBuild.UnlockEligibleSkillGroups(session, character);
        });

    public static OfflinePlayerBuild.Outcome MaxSkills(long uid, uint characterId) =>
        Change(uid, $"character {characterId} skills maxed", session =>
        {
            CharacterData character = Owned(session, characterId);
            session.character.UnlockQualityGatedSkills(character, session.player.GatherRewards);
            PlayerBuild.UnlockEligibleSkillGroups(session, character);
            PlayerBuild.MaxSkills(session, character, editing: true);
        });

    public static OfflinePlayerBuild.Outcome SetAwaken(long uid, uint characterId, int groupId, int level) =>
        Change(uid, $"character {characterId} awaken group {groupId} level {level}", session =>
            PlayerBuild.SetAwakenGroup(session, Owned(session, characterId), groupId, level));

    /// <summary>Uses another skill of the same awaken group (CharacterSwitchEnhanceSkillRequest).</summary>
    public static OfflinePlayerBuild.Outcome SwitchAwaken(long uid, uint characterId, int skillId) =>
        Change(uid, $"character {characterId} uses awaken skill {skillId}", session =>
        {
            Owned(session, characterId);
            Game(OfflineRequests.Call(session, new CharacterSwitchEnhanceSkillRequest { SkillId = skillId },
                CharacterModule.CharacterSwitchEnhanceSkillRequestHandler), "this awaken skill switch");
        });

    public static OfflinePlayerBuild.Outcome MaxAwaken(long uid, uint characterId) =>
        Change(uid, $"character {characterId} awaken maxed", session =>
        {
            CharacterData character = Owned(session, characterId);
            if (!PlayerBuild.EnhanceGroups(character).Any())
                throw new EditRejected("not-allowed", $"Character {characterId} has no awaken skills.");
            PlayerBuild.MaxAwaken(session, character);
        });

    /// <summary>Wears the equipment in its slot (EquipPutOnRequest): a weapon worn by someone else swaps with theirs.</summary>
    public static OfflinePlayerBuild.Outcome PutOn(long uid, uint characterId, uint equipId) =>
        Change(uid, $"character {characterId} wears #{equipId}", session =>
        {
            Owned(session, characterId);
            EquipData equip = OwnedEquip(session, equipId);
            int site = Character.ResolveEquipTemplate(equip.TemplateId)?.Site ?? -1;
            Dictionary<uint, int> wearers = EquipBuild.Wearers(session);
            Game(OfflineRequests.Call(session, new EquipPutOnRequest { CharacterId = (int)characterId, EquipId = (int)equipId, Site = site },
                EquipModule.EquipPutOnRequestHandler), "wearing this equipment");
            // The game's handler has saved by now; a refusal here is put back by the journal (PlayerEditor.JournalDocuments).
            if (EquipBuild.WornSkillOverflow(session, wearers) is { } over)
                throw new EditRejected("not-allowed", $"Character {over.CharacterId} skill {over.SkillId} is level {over.Level}; with this gear the client " +
                    $"allows at most level {over.Cap} with its resonance and overclock bonuses. Lower the skill level first.");
        });

    /// <summary>Takes a memory off (EquipTakeOffRequest); a weapon cannot be taken off, only swapped.</summary>
    public static OfflinePlayerBuild.Outcome TakeOff(long uid, uint equipId) =>
        Change(uid, $"#{equipId} taken off", session =>
        {
            EquipData equip = OwnedEquip(session, equipId);
            if (equip.CharacterId == 0)
                throw new EditRejected("not-allowed", "This equipment is not worn.");
            Game(OfflineRequests.Call(session, new EquipTakeOffRequest { EquipIds = [(int)equipId] }, EquipModule.EquipTakeOffRequestHandler),
                "taking this off (a weapon can only be swapped)");
        });

    public static OfflinePlayerBuild.Outcome SetEquipProgress(long uid, uint equipId, int? breakthrough, int? level) =>
        Change(uid, $"#{equipId} breakthrough {breakthrough?.ToString() ?? "-"} level {level?.ToString() ?? "-"}", session =>
        {
            EquipData equip = OwnedEquip(session, equipId);
            if (breakthrough is int bt)
                EquipBuild.ApplyBreakthrough(equip, EquipBuild.PlanBreakthrough(equip, bt));
            if (level is int wanted)
            {
                (int planBt, int planLevel) = EquipBuild.PlanLevel(equip, wanted);
                EquipBuild.ApplyLevel(equip, planBt, planLevel);
            }
        });

    public static OfflinePlayerBuild.Outcome SetResonance(long uid, uint equipId, int slot, string kind, int id) =>
        Change(uid, $"#{equipId} resonance {slot} {kind} {id}", session =>
            EquipBuild.SetResonance(session, OwnedEquip(session, equipId), slot, kind, id, null, editing: true));

    public static OfflinePlayerBuild.Outcome SetOverrun(long uid, uint equipId, int level) =>
        Change(uid, $"#{equipId} overrun {level}", session => EquipBuild.SetOverrunLevel(session, OwnedEquip(session, equipId), level, editing: true));

    public static OfflinePlayerBuild.Outcome ChooseOverrunSuit(long uid, uint equipId, int suitId) =>
        Change(uid, $"#{equipId} overrun suit {suitId}", session => EquipBuild.ChooseOverrunSuit(OwnedEquip(session, equipId), suitId));

    /// <summary>Wears an unlocked outfit (FashionUseRequest).</summary>
    public static OfflinePlayerBuild.Outcome UseFashion(long uid, uint characterId, int fashionId) =>
        Change(uid, $"character {characterId} wears outfit {fashionId}", session =>
        {
            Owned(session, characterId);
            if (TableReaderV2.Parse<FashionTable>().Find(row => row.Id == fashionId)?.CharacterId != (int)characterId)
                throw new EditRejected("not-allowed", $"Outfit {fashionId} is not for character {characterId}.");
            Game(OfflineRequests.Call(session, new FashionUseRequest { FashionId = (uint)fashionId }, FashionModule.HandleFashionUseRequestHandler),
                "this outfit (it must be unlocked first)");
        });

    /// <summary>Uses a weapon coating on the character's weapon, or 0 for the default look (WeaponFashionUseRequest).</summary>
    public static OfflinePlayerBuild.Outcome UseWeaponFashion(long uid, uint characterId, int weaponFashionId) =>
        Change(uid, $"character {characterId} weapon coating {weaponFashionId}", session =>
        {
            Owned(session, characterId);
            Game(OfflineRequests.Call(session, new WeaponFashionUseRequest { Id = weaponFashionId, CharacterId = characterId },
                FashionModule.HandleWeaponFashionUseRequest), "this weapon coating");
        });

    public static OfflinePlayerBuild.Outcome AddPartner(long uid, int templateId) =>
        Change(uid, $"CUB {templateId} added", session =>
        {
            if (!PartnerBuild.AddableTemplates().Contains(templateId))
                throw new EditRejected("bad-partner", $"There is no CUB {templateId}.");
            PartnerBuild.Add(session, templateId);
            PartnerModule.SyncArchive(session);
        });

    public static OfflinePlayerBuild.Outcome RemovePartner(long uid, int partnerId) =>
        Change(uid, $"CUB #{partnerId} removed", session =>
        {
            PartnerData partner = OwnedPartner(session, partnerId);
            if (partner.CharacterId != 0 || partner.IsLock || PartnerInTeam(session, partnerId))
                throw new EditRejected("not-allowed", $"CUB #{partnerId} is worn, locked or in a saved team.");
            if (session.player.PendingPartnerDecompose is not null)
                throw new EditRejected("not-allowed", "A CUB dismantling operation is still pending.");
            session.character.Partners!.Remove(partner);
        });

    public static OfflinePlayerBuild.Outcome SetPartner(long uid, int partnerId, int? level, int? breakthrough, int? quality) =>
        Change(uid, $"CUB #{partnerId} changed", session =>
        {
            PartnerData partner = OwnedPartner(session, partnerId);
            if (quality is int q)
                PartnerBuild.SetQuality(partner, q);
            if (level is not null || breakthrough is not null)
            {
                int bt = breakthrough ?? partner.BreakThrough;
                int limit = PartnerBuild.BreakThrough(partner.TemplateId, bt)?.LevelLimit ?? 0;
                PartnerBuild.SetLevel(partner, level ?? Math.Min(Math.Max(partner.Level, 1), Math.Max(limit, 1)), bt);
            }
            PartnerModule.SyncArchive(session);
        });

    public static OfflinePlayerBuild.Outcome SetPartnerSkill(long uid, int partnerId, int skillId, int level) =>
        Change(uid, $"CUB #{partnerId} skill {skillId} level {level}", session =>
        {
            PartnerBuild.SetSkill(OwnedPartner(session, partnerId), skillId, level);
            PartnerModule.SyncArchive(session);
        });

    public static OfflinePlayerBuild.Outcome MaxPartner(long uid, int partnerId) =>
        Change(uid, $"CUB #{partnerId} maxed", session =>
        {
            PartnerBuild.MaxOut(OwnedPartner(session, partnerId));
            PartnerModule.SyncArchive(session);
        });

    /// <summary>Sends a CUB with a character, or back (0) (PartnerCarryRequest): a CUB already with them swaps places.</summary>
    public static OfflinePlayerBuild.Outcome CarryPartner(long uid, int partnerId, uint characterId) =>
        Change(uid, $"CUB #{partnerId} with character {characterId}", session =>
        {
            OwnedPartner(session, partnerId);
            Game(OfflineRequests.Call(session, new PartnerCarryRequest { PartnerId = partnerId, CharacterId = (int)characterId },
                PartnerModule.PartnerCarryRequestHandler), "sending this CUB");
        });
}
