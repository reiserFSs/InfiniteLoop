using AscNet.Common.Database;
using AscNet.Common.Database.Transfer;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.character;
using AscNet.Table.V2.share.equip;
using AscNet.Table.V2.share.partner;

namespace AscNet.GameServer.Game;

/// <summary>
/// The database tool's equipment screens: every weapon and memory the player owns with filters and bulk steps (max, lock,
/// dismantle, remove), one piece in depth (hypertune slots, set bonuses, overrun suits, lock) and a CUB's worn skills.
/// Reads change nothing. Writes run on the player's saved data through a session that is never connected
/// (<see cref="OfflinePlayerBuild.Run"/>), are journaled so they can be undone, and follow the game's own rules: the shared
/// steps of the in-game commands (<see cref="EquipBuild"/>, <see cref="PlayerBuild"/>) or the game's request handlers.
/// </summary>
public static class GearEditor
{
    public const int MaxBatch = 500;

    public sealed record GearRow(uint Id, uint TemplateId, string Name, string Kind, int Site, int Quality, int SuitId, string? SuitName,
        int Level, int MaxLevel, int Breakthrough, int MaxBreakthrough, bool AtMax, int CharacterId, string? Wearer, bool Locked, bool InTeam,
        int Resonances, int ResonanceSlots, int Hypertuned, bool CanHypertune, int? Overrun, int? OverrunMax,
        int Star, string? WeaponType, int EnhancementLevel);

    public sealed record Person(uint Id, string Name);

    public sealed record GearList(IReadOnlyList<GearRow> Items, IReadOnlyList<Person> Wearers);

    public sealed record HypertuneView(int Slot, bool On, bool HasResonance, string? Effect);

    public sealed record SuitBonus(int Pieces, bool Active);

    public sealed record SuitInfo(int Id, string Name, int Worn, IReadOnlyList<SuitBonus> Bonuses, IReadOnlyList<string> Members);

    public sealed record SuitChoice(int Id, string Name, bool Chosen);

    public sealed record GearDetail(CharacterEditor.GearView Gear, bool Locked, bool InTeam, bool AtMax, bool CanHypertune,
        IReadOnlyList<HypertuneView> Hypertune, SuitInfo? Suit, IReadOnlyList<SuitChoice> ActiveSuits, IReadOnlyList<Person> Wearers);

    public sealed record SkillChoice(int Id, string? Name, int Level, bool Worn);

    public sealed record CubSkills(int PartnerId, bool Locked, int MainSkillId, IReadOnlyList<SkillChoice> MainOptions, int SupportSlots,
        IReadOnlyList<SkillChoice> Support);

    // ---- reading ----

    static EquipData Owned(Session session, uint equipId) =>
        session.character.Equips.Find(row => row.Id == equipId)
            ?? throw new EditRejected("not-owned", $"The player has no equipment #{equipId}.");

    static PartnerData OwnedPartner(Session session, int partnerId) =>
        session.character.Partners?.Find(row => row.Id == partnerId)
            ?? throw new EditRejected("not-owned", $"The player has no CUB #{partnerId}.");

    static bool AtMax(EquipData equip) =>
        Character.ResolveEquipBreakThrough(equip.TemplateId, equip.Breakthrough) is { } step
        && equip.Level >= step.LevelLimit
        && Character.ResolveEquipBreakThrough(equip.TemplateId, equip.Breakthrough + 1) is null;

    static bool InTeam(Session session, EquipData equip) =>
        session.player.IsEquipInTeamPrefab(equip.Id) || session.player.IsEquipInChipGroup(equip.Id);

    public static GearList List(long uid) => OfflinePlayerBuild.Read(uid, session =>
    {
        Dictionary<int, string> wearers = [];
        List<GearRow> rows = [];
        // The tables are read through their indexes rather than scanned once per piece: a player can hold a thousand pieces.
        IReadOnlyDictionary<uint, IReadOnlyList<EquipBreakThroughTable>> breakthroughs =
            TableReaderV2.GetOrBuildLookup<EquipBreakThroughTable, uint>("EquipId", static step => (uint)step.EquipId);
        IReadOnlyDictionary<long, EquipResonanceTable> resonanceIds = TableReaderV2.GetOrBuildIndex<EquipResonanceTable, long>("Id", static r => r.Id);
        IReadOnlyDictionary<long, EquipAwakeTable> awakeIds = TableReaderV2.GetOrBuildIndex<EquipAwakeTable, long>("Id", static r => r.Id);
        IReadOnlyDictionary<int, IReadOnlyList<EquipTable>> suitMembers = TableReaderV2.GetOrBuildLookup<EquipTable, int>("SuitId", static r => r.SuitId);
        // Suit names and overclock ceilings repeat across pieces; each is worked out once.
        Dictionary<int, string> suitNames = [];
        Dictionary<(uint, int), int> overrunMax = [];
        foreach (EquipData equip in session.character.Equips)
        {
            EquipTable? row = Character.ResolveEquipTemplate(equip.TemplateId);
            if (row is null)
                continue;
            bool weapon = row.Site == 0;
            // The same answers as PlayerBuild.MaxBreakthrough, the resonance table and EquipBuild.CanHypertune.
            int maxBt = breakthroughs.TryGetValue(equip.TemplateId, out IReadOnlyList<EquipBreakThroughTable>? steps)
                ? steps.Max(step => step.Times) : 0;
            bool resonant = resonanceIds.ContainsKey(equip.TemplateId);
            bool canHypertune = row.Site > 0 && awakeIds.ContainsKey(equip.TemplateId);
            string? wearer = null;
            if (equip.CharacterId > 0 && !wearers.TryGetValue(equip.CharacterId, out wearer))
                wearers[equip.CharacterId] = wearer = CharacterEditor.CharacterName((uint)equip.CharacterId);
            rows.Add(new GearRow(equip.Id, equip.TemplateId, row.Name, weapon ? "weapon" : "memory", row.Site, row.Quality,
                row.SuitId, !weapon && row.SuitId > 0 ? SuitNameOf(row.SuitId) : null,
                equip.Level, Character.ResolveEquipBreakThrough(equip.TemplateId, equip.Breakthrough)?.LevelLimit ?? equip.Level,
                equip.Breakthrough, maxBt, AtMax(equip), equip.CharacterId, wearer, equip.IsLock, InTeam(session, equip),
                equip.ResonanceInfo?.Count ?? 0, resonant ? EquipBuild.ResonanceSlots(row) : 0,
                equip.AwakeSlotList?.Count ?? 0, canHypertune,
                weapon && row.WeaponSkillId > 0 ? equip.WeaponOverrunData?.Level ?? 0 : null,
                weapon && row.WeaponSkillId > 0 ? OverrunMaxOf(equip.TemplateId, equip.CharacterId) : null,
                row.Star, weapon ? WeaponTypeName(row) : null, EnhancementLevel(equip, steps)));
        }

        // CharacterEditor.SuitName's answer (the first memory of the suit in table order), from the table's suit index.
        string SuitNameOf(int suitId)
        {
            if (suitNames.TryGetValue(suitId, out string? name))
                return name;
            EquipTable? member = suitMembers.TryGetValue(suitId, out IReadOnlyList<EquipTable>? members) ? members.FirstOrDefault(m => m.Site > 0) : null;
            return suitNames[suitId] = member?.Name ?? "#" + suitId;
        }

        int OverrunMaxOf(uint templateId, int characterId) =>
            overrunMax.TryGetValue((templateId, characterId), out int max) ? max
                : overrunMax[(templateId, characterId)] = PlayerBuild.MaxOverrunLevel(templateId, characterId);

        rows = rows.OrderBy(r => r.Kind == "weapon" ? 0 : 1).ThenByDescending(r => r.Quality).ThenBy(r => r.CharacterId == 0)
            .ThenBy(r => r.SuitId).ThenBy(r => r.Site).ThenByDescending(r => r.Level).ThenBy(r => r.Id).ToList();
        return new GearList(rows, wearers.OrderBy(pair => pair.Value).Select(pair => new Person((uint)pair.Key, pair.Value)).ToList());
    });

    static string? WeaponTypeName(EquipTable row)
    {
        // The archive group table is unavailable; read the category from the authored equipment log label.
        string label = row.LogName?.Trim() ?? "";
        int star = label.IndexOf('★');
        if (star < 1 || !int.TryParse(label.AsSpan(0, star), out _)) return null;
        string text = label[(star + 1)..].Trim();
        int separator = text.IndexOf(": ", StringComparison.Ordinal);
        string category;
        if (!string.IsNullOrWhiteSpace(row.Name) && text.EndsWith(" " + row.Name, StringComparison.Ordinal))
            category = text[..^row.Name.Length].TrimEnd(' ', ':');
        else if (separator > 0 && !text.StartsWith("Uniframe: ", StringComparison.Ordinal))
            category = text[..separator].Trim();
        else return null;
        return category.Length == 0 ? null : category;
    }

    static int EnhancementLevel(EquipData equip, IReadOnlyList<EquipBreakThroughTable>? steps)
    {
        int level = equip.Level;
        for (int stage = 0; stage < equip.Breakthrough; stage++)
        {
            var step = steps?.FirstOrDefault(x => x.Times == stage);
            if (step is null) break;
            level += step.LevelLimit;
        }
        return level;
    }

    public static GearDetail Detail(long uid, uint equipId) => OfflinePlayerBuild.Read(uid, session =>
    {
        EquipData equip = Owned(session, equipId);
        EquipTable row = Character.ResolveEquipTemplate(equip.TemplateId)
            ?? throw new EditRejected("bad-equip", $"Equipment #{equipId} has no table row.");
        bool canHypertune = EquipBuild.CanHypertune(equip);
        List<HypertuneView> hypertune = [];
        if (canHypertune)
        {
            EquipAwakeTable? awake = TableReaderV2.Parse<EquipAwakeTable>().Find(r => r.Id == equip.TemplateId);
            foreach (int slot in new[] { 1, 2 })
            {
                string? effect = awake?.AttribDes1.ElementAtOrDefault(slot - 1);
                hypertune.Add(new HypertuneView(slot, EquipBuild.IsHypertuned(equip, slot),
                    equip.ResonanceInfo?.Any(info => info.Slot == slot) == true, string.IsNullOrWhiteSpace(effect) ? null : effect.Trim()));
            }
        }

        SuitInfo? suit = null;
        if (row.Site > 0 && row.SuitId > 0)
        {
            EquipSuitTable? suitRow = TableReaderV2.Parse<EquipSuitTable>().Find(s => s.Id == row.SuitId);
            int worn = equip.CharacterId == 0 ? 0 : session.character.Equips
                .Where(other => other.CharacterId == equip.CharacterId)
                .Select(other => Character.ResolveEquipTemplate(other.TemplateId))
                .Where(other => other is { Site: > 0 } && other.SuitId == row.SuitId)
                .Select(other => other!.Site).Distinct().Count();
            List<SuitBonus> bonuses = [];
            if (suitRow is not null)
                for (int pieces = 1; pieces <= suitRow.SkillEffect.Count; pieces++)
                    if (suitRow.SkillEffect[pieces - 1] > 0)
                        bonuses.Add(new SuitBonus(pieces, worn >= pieces));
            List<string> members = TableReaderV2.Parse<EquipTable>().Where(e => e.SuitId == row.SuitId && e.Site > 0)
                .OrderBy(e => e.Site).Select(e => e.Name).Distinct().ToList();
            suit = new SuitInfo(row.SuitId, CharacterEditor.SuitName(row.SuitId), worn, bonuses, members);
        }

        List<SuitChoice> activeSuits = (equip.WeaponOverrunData?.ActiveSuits ?? [])
            .Select(id => new SuitChoice(id, CharacterEditor.SuitName(id), equip.WeaponOverrunData!.ChoseSuit == id)).ToList();

        return new GearDetail(CharacterEditor.Gear(session, equip), equip.IsLock, InTeam(session, equip), AtMax(equip), canHypertune,
            hypertune, suit, activeSuits, Wearers(session, row));
    });

    /// <summary>Characters who can wear the equipment: weapons by weapon type (and signature owner), memories anyone.</summary>
    static List<Person> Wearers(Session session, EquipTable row) =>
        session.character.Characters
            .Select(character => (character, table: CharacterEditor.CharacterRow(character.Id)))
            .Where(pair => row.Site != 0 || pair.table?.EquipType == row.Type)
            .Where(pair => row.CharacterId == 0 || row.CharacterId == (int)pair.character.Id)
            .Select(pair => new Person(pair.character.Id, CharacterEditor.CharacterName(pair.character.Id)))
            .OrderBy(person => person.Name).ToList();

    public static CubSkills PartnerSkills(long uid, int partnerId) => OfflinePlayerBuild.Read(uid, session =>
    {
        PartnerData partner = OwnedPartner(session, partnerId);
        PartnerSkillData? main = partner.SkillList.Find(skill => skill.Type == 1);
        PartnerSkillTable? config = TableReaderV2.Parse<PartnerSkillTable>().Find(row => row.PartnerId == partner.TemplateId);
        HashSet<int> unlocked = (partner.UnlockSkillGroup ?? []).ToHashSet();
        List<SkillChoice> mainOptions = (config?.MainSkillGroupId ?? [])
            .Where(unlocked.Contains)
            .Select(id => TableReaderV2.Parse<PartnerMainSkillGroupTable>().Find(group => group.Id == id))
            .OfType<PartnerMainSkillGroupTable>()
            .Select(group => group.SkillId.FirstOrDefault(id => id > 0))
            .Where(id => id > 0).Distinct()
            .Select(id => new SkillChoice(id, CharacterEditor.PartnerSkillName(id, main?.Level ?? 1), main?.Level ?? 0, MainSkillMatches(main, id)))
            .ToList();
        int slots = PartnerBuild.Qualities(partner.TemplateId).Find(row => row.Quality == partner.Quality)?.SkillColumnCount ?? 0;
        return new CubSkills(partner.Id, partner.IsLock, main?.Id ?? 0, mainOptions, Math.Max(0, slots),
            partner.SkillList.Where(skill => skill.Type == 2)
                .Select(skill => new SkillChoice(skill.Id, CharacterEditor.PartnerSkillName(skill.Id, skill.Level), skill.Level, skill.IsWear)).ToList());
    });

    // The main skill's id follows its group's first id (PartnerSkillWearRequest); a sibling of the same group counts too.
    static bool MainSkillMatches(PartnerSkillData? main, int defaultId) =>
        main is not null && (main.Id == defaultId || TableReaderV2.Parse<PartnerMainSkillGroupTable>()
            .Any(group => group.SkillId.Contains(defaultId) && group.SkillId.Contains(main.Id)));

    // ---- writes ----

    static void Game(int code, string what)
    {
        if (code != 0)
            throw new EditRejected("not-allowed", $"The game refused {what} (code {code}).");
    }

    static List<uint> Batch(IReadOnlyCollection<uint> ids)
    {
        List<uint> distinct = ids.Distinct().ToList();
        if (distinct.Count == 0)
            throw new EditRejected("missing", "Choose at least one piece of equipment.");
        if (distinct.Count > MaxBatch)
            throw new EditRejected("too-many", $"At most {MaxBatch} pieces at once.");
        return distinct;
    }

    static OfflinePlayerBuild.Outcome Characters(long uid, string note, Func<Session, int> step) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: {note}", session =>
        {
            int changed = step(session);
            session.character.SaveChecked();
            return changed;
        });

    /// <summary>Locks or unlocks pieces (EquipUpdateLockRequest); a locked piece cannot be dismantled or removed.</summary>
    public static OfflinePlayerBuild.Outcome SetLock(long uid, IReadOnlyCollection<uint> ids, bool locked)
    {
        List<uint> batch = Batch(ids);
        return Characters(uid, $"{(locked ? "locked" : "unlocked")} {batch.Count} equipment", session =>
        {
            int changed = 0;
            foreach (uint id in batch)
            {
                EquipData equip = Owned(session, id);
                if (equip.IsLock == locked)
                    continue;
                Game(OfflineRequests.Call(session, new EquipUpdateLockRequest { EquipId = (int)id, IsLock = locked },
                    EquipModule.EquipUpdateLockRequestHandler), "the lock change");
                changed++;
            }
            return changed;
        });
    }

    /// <summary>Breakthrough, level, overrun and hypertune to their maximum for the chosen pieces (the in-game /equip max).</summary>
    public static OfflinePlayerBuild.Outcome MaxSome(long uid, IReadOnlyCollection<uint> ids)
    {
        List<uint> batch = Batch(ids);
        return Characters(uid, $"max {batch.Count} equipment", session =>
        {
            List<EquipData> equips = batch.Select(id => Owned(session, id)).ToList();
            PlayerBuild.MaxEquips(session, equips, out _, editing: true);
            return equips.Count;
        });
    }

    /// <summary>
    /// Removes pieces without giving anything back. Like the game's dismantling, it leaves worn, locked and team pieces alone:
    /// the whole batch is refused when one of them is in it.
    /// </summary>
    public static OfflinePlayerBuild.Outcome RemoveSome(long uid, IReadOnlyCollection<uint> ids)
    {
        List<uint> batch = Batch(ids);
        return Characters(uid, $"removed {batch.Count} equipment", session =>
        {
            List<EquipData> equips = batch.Select(id => Owned(session, id)).ToList();
            foreach (EquipData equip in equips)
                Removable(session, equip);
            foreach (EquipData equip in equips)
                session.character.Equips.Remove(equip);
            return equips.Count;
        });
    }

    static void Removable(Session session, EquipData equip)
    {
        if (equip.CharacterId != 0)
            throw new EditRejected("not-allowed", $"#{equip.Id} is worn by character {equip.CharacterId}; take it off first.");
        if (equip.IsLock)
            throw new EditRejected("not-allowed", $"#{equip.Id} is locked; unlock it first.");
        if (InTeam(session, equip))
            throw new EditRejected("not-allowed", $"#{equip.Id} is in a saved team or chip group; take it out of it in the game first.");
    }

    /// <summary>Dismantles pieces through the game's own EquipDecomposeRequest, which gives their materials back.</summary>
    public static OfflinePlayerBuild.Outcome Dismantle(long uid, IReadOnlyCollection<uint> ids)
    {
        List<uint> batch = Batch(ids);
        return OfflinePlayerBuild.Run(uid, $"player {uid}: dismantled {batch.Count} equipment", session =>
        {
            foreach (EquipData equip in batch.Select(id => Owned(session, id)).ToList())
                Removable(session, equip);
            Game(OfflineRequests.Call(session, new EquipDecomposeRequest { EquipIds = batch.Select(id => (int)id).ToList() },
                EquipModule.EquipDecomposeRequestHandler), "dismantling (some pieces cannot be dismantled)");
            return batch.Count;
        });
    }

    public static OfflinePlayerBuild.Outcome SetHypertune(long uid, uint equipId, int slot, bool on) =>
        Characters(uid, $"#{equipId} hypertune slot {slot} {(on ? "on" : "off")}", session =>
        {
            EquipData equip = Owned(session, equipId);
            bool before = EquipBuild.IsHypertuned(equip, slot);
            EquipBuild.SetHypertune(equip, slot, on);
            return before == on ? 0 : 1;
        });

    /// <summary>Takes a set off the weapon's list of activated overrun suits; the chosen one has to change first.</summary>
    public static OfflinePlayerBuild.Outcome RemoveOverrunSuit(long uid, uint equipId, int suitId) =>
        Characters(uid, $"#{equipId} overrun suit {suitId} removed", session =>
        {
            EquipData equip = Owned(session, equipId);
            EquipBuild.RequireWeapon(equip);
            if (equip.WeaponOverrunData.ChoseSuit == suitId)
                throw new EditRejected("in-use", "This set is the chosen one; choose another set first.");
            return equip.WeaponOverrunData.ActiveSuits.Remove(suitId) ? 1 : 0;
        });

    /// <summary>Uses one of the CUB's unlocked main skills (PartnerSkillWearRequest, skill type 1).</summary>
    public static OfflinePlayerBuild.Outcome SetPartnerMainSkill(long uid, int partnerId, int skillId) =>
        Characters(uid, $"CUB #{partnerId} main skill {skillId}", session =>
        {
            PartnerData partner = OwnedPartner(session, partnerId);
            HashSet<int> available = TableReaderV2.Parse<PartnerMainSkillGroupTable>()
                .Where(group => partner.UnlockSkillGroup.Contains(group.Id))
                .SelectMany(group => group.SkillId).ToHashSet();
            if (!available.Contains(skillId))
                throw new EditRejected("not-allowed", $"Main skill {skillId} is not one this CUB has unlocked.");
            Game(OfflineRequests.Call(session, new PartnerSkillWearRequest
            {
                PartnerId = partnerId, SkillType = 1, SkillIdToWear = [new PartnerSkillWearInfo { SkillId = skillId, IsWear = true }],
            }, PartnerModule.PartnerSkillWearRequestHandler), "this main skill");
            PartnerModule.SyncArchive(session);
            return 1;
        });

    /// <summary>The support skills the CUB wears (PartnerSkillWearRequest, skill type 2), up to its quality's slot count.</summary>
    public static OfflinePlayerBuild.Outcome SetPartnerSupportSkills(long uid, int partnerId, IReadOnlyCollection<int> worn) =>
        Characters(uid, $"CUB #{partnerId} support skills {string.Join(",", worn.Distinct().Order())}", session =>
        {
            PartnerData partner = OwnedPartner(session, partnerId);
            List<PartnerSkillData> support = partner.SkillList.Where(skill => skill.Type == 2).ToList();
            foreach (int id in worn)
                if (!support.Any(skill => skill.Id == id))
                    throw new EditRejected("not-allowed", $"This CUB has no support skill {id}.");
            int slots = PartnerBuild.Qualities(partner.TemplateId).Find(row => row.Quality == partner.Quality)?.SkillColumnCount ?? 0;
            if (worn.Distinct().Count() > Math.Max(0, slots))
                throw new EditRejected("not-allowed", $"This CUB can wear at most {Math.Max(0, slots)} support skills at its quality.");
            List<PartnerSkillWearInfo> plan = support
                .Where(skill => skill.IsWear != worn.Contains(skill.Id))
                .Select(skill => new PartnerSkillWearInfo { SkillId = skill.Id, IsWear = worn.Contains(skill.Id) })
                .OrderBy(info => info.IsWear) // take off first, so swapping within a full row stays under the slot count
                .ToList();
            if (plan.Count == 0)
                return 0;
            Game(OfflineRequests.Call(session, new PartnerSkillWearRequest { PartnerId = partnerId, SkillType = 2, SkillIdToWear = plan },
                PartnerModule.PartnerSkillWearRequestHandler), "these support skills");
            PartnerModule.SyncArchive(session);
            return plan.Count;
        });

    public static OfflinePlayerBuild.Outcome SetPartnerLock(long uid, int partnerId, bool locked) =>
        Characters(uid, $"CUB #{partnerId} {(locked ? "locked" : "unlocked")}", session =>
        {
            PartnerData partner = OwnedPartner(session, partnerId);
            if (partner.IsLock == locked)
                return 0;
            Game(OfflineRequests.Call(session, new PartnerUpdateLockRequest { PartnerId = partnerId, IsLock = locked },
                PartnerModule.PartnerUpdateLockRequestHandler), "the lock change");
            return 1;
        });
}
