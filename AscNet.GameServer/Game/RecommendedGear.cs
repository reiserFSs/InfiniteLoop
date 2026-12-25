using AscNet.Common.Database;
using AscNet.Common.Database.Transfer;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.equip;
using AscNet.Table.V2.share.teamrecommend;

namespace AscNet.GameServer.Game;

/// <summary>
/// The database tool's "recommended gear" step: puts the master tables' recommended loadout on one character or on every
/// owned character. The loadouts are the game's own team-recommendation rows: TeamRecommendCharacterTarget names each
/// character's targets ("For Advanced Player", …) and points at TeamRecommendBaseCharacter rows, which hold the weapon, the
/// six memories, their resonances, the weapon overrun (harmony) suit and the CUB. (EquipTarget/EquipRecommend are the
/// in-game equipment guide's targets: weapon and memories only, no resonance, overrun or CUB, so they are not used.)
/// The same code builds the preview (on a session that is never saved) and the change, so the preview is exactly what is
/// applied. Wearing follows the game's own EquipPutOnRequest rules (<see cref="EquipModule.TryPutOn"/>), resonance and
/// overrun follow <see cref="EquipBuild"/> (including the skill-level cap), CUBs follow PartnerCarryRequest.
/// </summary>
public static class RecommendedGear
{
    /// <summary>What to do with a recommended piece that another character wears.</summary>
    public enum WornByOther { Skip, Move, Copy }

    /// <param name="AddMissing">Add recommended pieces (and the CUB) the player does not own.</param>
    /// <param name="WornByOther">A piece another character wears: leave the slot (default), take it from them, or add a copy.</param>
    /// <param name="MaxPieces">Raise the loadout (and the CUB) to the highest level, breakthrough and overrun, as "max equipment" does.</param>
    /// <param name="Partner">Also carry the recommended CUB.</param>
    /// <param name="KeepBaseLevels">
    /// When a recommended skill resonance would take a skill past its cap (Lv 35 or the end of its table, bonuses counted):
    /// false (default) lowers that skill's base level just enough, so the level in battle stays at the cap and the loadout is
    /// the recommended one; true keeps the base level and leaves that resonance out. A worn piece that already carries such a
    /// resonance or overclock lowers the base level either way, as "max equipment" does: the battle cannot load past the cap.
    /// </param>
    public sealed record Options(bool AddMissing = true, WornByOther WornByOther = WornByOther.Skip, bool MaxPieces = true, bool Partner = true,
        bool KeepBaseLevels = false);

    public sealed record TargetView(int Id, string Name);

    /// <summary>
    /// One slot of the loadout. Action: keep (already worn), bag (taken from the bag), add (added to the player), move (taken
    /// from <see cref="FromName"/>), copy (a new piece because another character wears theirs), skip-worn, skip-missing,
    /// cannot (the game refuses it; <see cref="Reason"/>).
    /// </summary>
    public sealed record PieceView(int Site, int TemplateId, string Name, string Action, uint? EquipId, int FromCharacter, string? FromName,
        uint? ReplacedId, string? ReplacedName, string? Reason, int LevelBefore, int BreakthroughBefore, int LevelAfter, int BreakthroughAfter,
        int LevelMax);

    /// <summary>
    /// Status: set, same (already so), skip (<see cref="Reason"/>: skill-cap, not-in-pool). A resonance set after lowering a
    /// base skill level has the reason "lowered".
    /// </summary>
    public sealed record ResonanceStep(int Site, string EquipName, int Slot, string Kind, int Id, string Label, string Status, string? Reason);

    /// <summary>Status: set, same, skip (<see cref="Reason"/>: no-overrun, overrun-zero, not-allowed, no-weapon).</summary>
    public sealed record OverrunStep(int SuitId, string Name, string Status, string? Reason, int LevelBefore, int LevelAfter);

    /// <summary>Action as for pieces: keep, bag, add, move, copy, skip-worn, skip-missing.</summary>
    public sealed record PartnerStep(int TemplateId, string Name, string Action, int? PartnerId, int FromCharacter, string? FromName,
        string? ReplacedName, bool Maxed);

    /// <summary>A base skill level lowered so base + gear bonuses stays within the skill cap; the level in battle stays at the cap.</summary>
    public sealed record SkillClamp(int SkillId, int From, int To);

    public sealed record CharacterPlan(uint Id, string Name, IReadOnlyList<TargetView> Targets, TargetView? Target,
        IReadOnlyList<PieceView> Pieces, IReadOnlyList<ResonanceStep> Resonances, OverrunStep? Overrun, PartnerStep? Partner,
        IReadOnlyList<SkillClamp> Clamped, int Changes, string? Skipped);

    public sealed record Plan(IReadOnlyList<CharacterPlan> Characters, int Changes, int Added, int Moved, int Skipped, int NoRecommendation);

    /// <summary>One owned character's recommendation targets, for the bulk screen.</summary>
    public sealed record CharacterTargets(uint Id, string Name, IReadOnlyList<TargetView> Targets);

    // ---- tables ----

    static readonly Lazy<Dictionary<int, TeamRecommendBaseCharacterTable>> BaseRows = new(() =>
        TableReaderV2.Parse<TeamRecommendBaseCharacterTable>().GroupBy(row => row.Id).ToDictionary(group => group.Key, group => group.First()));

    /// <summary>
    /// The character's recommendation targets in table order: TeamRecommendCharacterTarget's BaseCharacterIds with their
    /// TargetName. A character with loadout rows but no target row gets those rows (strongest first), named by their id.
    /// </summary>
    public static IReadOnlyList<TargetView> Targets(uint characterId)
    {
        List<TargetView> targets = [];
        TeamRecommendCharacterTargetTable? target = TableReaderV2.Parse<TeamRecommendCharacterTargetTable>()
            .Find(row => row.CharacterId == (int)characterId);
        if (target is not null)
        {
            for (int index = 0; index < target.BaseCharacterIds.Count; index++)
            {
                int id = target.BaseCharacterIds[index];
                if (id <= 0 || !BaseRows.Value.TryGetValue(id, out TeamRecommendBaseCharacterTable? row) || row.CharacterId != (int)characterId)
                    continue;
                string? name = index < target.TargetName.Count ? target.TargetName[index] : null;
                targets.Add(new TargetView(id, string.IsNullOrWhiteSpace(name) ? "#" + id : name.Trim()));
            }
        }
        if (targets.Count == 0)
            targets.AddRange(BaseRows.Value.Values.Where(row => row.CharacterId == (int)characterId)
                .OrderByDescending(row => row.CharacterQualityStar).ThenByDescending(row => row.Id)
                .Select(row => new TargetView(row.Id, "#" + row.Id)));
        return targets;
    }

    // ---- entry points ----

    /// <summary>The player's owned characters with their recommendation targets (none = no recommendation).</summary>
    public static IReadOnlyList<CharacterTargets> Characters(long uid) => OfflinePlayerBuild.Read(uid, session =>
        (IReadOnlyList<CharacterTargets>)session.character.Characters.OrderBy(character => character.Id)
            .Select(character => new CharacterTargets(character.Id, CharacterEditor.CharacterName(character.Id), Targets(character.Id)))
            .ToList());

    /// <summary>What <see cref="Apply"/> would change, worked out on the saved data without saving anything.</summary>
    public static Plan Preview(long uid, uint? characterId, IReadOnlyDictionary<uint, int> targets, Options options) =>
        OfflinePlayerBuild.Read(uid, session =>
        {
            try
            {
                return Execute(session, Picks(session, characterId, targets), options, out _);
            }
            catch (PlayerBuildException ex)
            {
                throw new EditRejected("not-allowed", ex.Message);
            }
        });

    /// <summary>Applies the recommended loadout; one history group, so one undo restores every character.</summary>
    public static (OfflinePlayerBuild.Outcome Outcome, Plan Plan) Apply(long uid, uint? characterId, IReadOnlyDictionary<uint, int> targets,
        Options options)
    {
        Plan? plan = null;
        string what = characterId is uint id ? $"recommended gear for character {id}" : "recommended gear for all characters";
        OfflinePlayerBuild.Outcome outcome = OfflinePlayerBuild.Run(uid, $"player {uid}: {what}", session =>
        {
            plan = Execute(session, Picks(session, characterId, targets), options, out bool archiveChanged);
            if (plan.Changes == 0)
                return 0;
            session.character.SaveChecked();
            if (archiveChanged)
                session.player.SaveChecked();
            return plan.Changes;
        });
        return (outcome, plan!);
    }

    static List<(CharacterData Character, int? Target)> Picks(Session session, uint? characterId, IReadOnlyDictionary<uint, int> targets)
    {
        if (characterId is uint id)
        {
            CharacterData character = session.character.Characters.Find(row => row.Id == id)
                ?? throw new EditRejected("not-owned", $"The player has no character {id}.");
            return [(character, targets.TryGetValue(id, out int target) ? target : null)];
        }
        foreach (uint unknown in targets.Keys.Where(key => !session.character.Characters.Any(row => row.Id == key)))
            throw new EditRejected("not-owned", $"The player has no character {unknown}.");
        return session.character.Characters.OrderBy(row => row.Id)
            .Select(row => (row, targets.TryGetValue(row.Id, out int target) ? (int?)target : null)).ToList();
    }

    // ---- the step ----

    static Plan Execute(Session session, List<(CharacterData Character, int? Target)> picks, Options options, out bool archiveChanged)
    {
        List<CharacterPlan> plans = [];
        foreach ((CharacterData character, int? targetId) in picks)
            plans.Add(ApplyOne(session, character, targetId, options));
        // A newly owned or raised CUB shows in the archive, as the game's own grant and level-up do.
        archiveChanged = plans.Any(plan => plan.Partner is { Action: "add" or "copy" } or { Maxed: true })
            && PartnerModule.RefreshArchive(session.player, session.character);
        return new Plan(plans, plans.Sum(plan => plan.Changes),
            plans.Sum(plan => plan.Pieces.Count(piece => piece.Action is "add" or "copy")),
            plans.Sum(plan => plan.Pieces.Count(piece => piece.Action == "move")),
            plans.Sum(plan => plan.Pieces.Count(piece => piece.Action.StartsWith("skip", StringComparison.Ordinal) || piece.Action == "cannot")),
            plans.Count(plan => plan.Skipped == "no-recommendation"));
    }

    static CharacterPlan ApplyOne(Session session, CharacterData character, int? targetId, Options options)
    {
        uint characterId = character.Id;
        string name = CharacterEditor.CharacterName(characterId);
        IReadOnlyList<TargetView> targets = Targets(characterId);
        if (targets.Count == 0)
            return new CharacterPlan(characterId, name, targets, null, [], [], null, null, [], 0, "no-recommendation");
        TargetView target = targetId is int wanted
            ? targets.FirstOrDefault(view => view.Id == wanted)
                ?? throw new EditRejected("bad-target", $"Recommendation {wanted} is not one of character {characterId}'s.")
            : targets[0];
        TeamRecommendBaseCharacterTable cfg = BaseRows.Value[target.Id];
        int changes = 0;
        Dictionary<uint, int> skillsBefore = character.SkillList.ToDictionary(skill => skill.Id, skill => skill.Level);
        Dictionary<uint, int> wearers = EquipBuild.Wearers(session);

        // 1. Wear the weapon and the six memories.
        List<(int TemplateId, int Site)> loadout = [(cfg.WeaponId, 0)];
        for (int index = 0; index < cfg.EquipIds.Count && index < 6; index++)
            loadout.Add((cfg.EquipIds[index], index + 1));
        List<(PieceView View, EquipData? Equip)> pieces = [];
        foreach ((int templateId, int site) in loadout.Where(entry => entry.TemplateId > 0))
        {
            (PieceView view, EquipData? equip) = Wear(session, character, (uint)templateId, site, options);
            if (view.Action is not ("keep" or "skip-worn" or "skip-missing" or "cannot"))
                changes++;
            pieces.Add((view, equip));
        }
        EquipData? weapon = pieces.Find(piece => piece.View.Site == 0 && piece.Equip is not null).Equip;
        // Worn pieces bring their skill resonance and overclock with them (a moved weapon also to whoever it swapped with):
        // a base level that would pass the cap with them is lowered, as step 3 does for a raised overclock, and reported.
        EquipBuild.ClampSkillsToCap(session, EquipBuild.Rewore(session, wearers));

        // 2. Resonance as the row recommends; a pick that would pass the skill cap (or is not in the slot's pool) is left out.
        List<ResonanceStep> resonances = [];
        if (weapon is not null)
            for (int slot = 1; slot <= 3; slot++)
                AddResonance(session, character, options, weapon, 0, slot, cfg.WeaponResonanceTypes.ElementAtOrDefault(slot - 1),
                    cfg.WeaponResonanceSkillIds.ElementAtOrDefault(slot - 1), resonances, ref changes);
        foreach ((PieceView view, EquipData? equip) in pieces.Where(piece => piece.View.Site > 0 && piece.Equip is not null))
            for (int slot = 1; slot <= 2; slot++)
            {
                int index = (view.Site - 1) * 2 + slot - 1;
                AddResonance(session, character, options, equip!, view.Site, slot, cfg.EquipResonanceTypes.ElementAtOrDefault(index),
                    cfg.EquipSkillIds.ElementAtOrDefault(index), resonances, ref changes);
            }

        // 3. Highest level, breakthrough and overrun for the loadout, as "max equipment" does (it lowers a base skill level
        //    that the new overrun bonus would push past the cap; those are reported).
        List<EquipData> worn = pieces.Where(piece => piece.Equip is not null && piece.Equip.CharacterId == (int)characterId)
            .Select(piece => piece.Equip!).ToList();
        if (options.MaxPieces && worn.Count > 0)
        {
            List<(uint Id, int Level, int Bt, int Overrun, int Awake)> was = worn
                .Select(equip => (equip.Id, equip.Level, equip.Breakthrough, equip.WeaponOverrunData?.Level ?? 0, equip.AwakeSlotList?.Count ?? 0)).ToList();
            PlayerBuild.MaxEquips(session, worn, out _, editing: true);
            for (int index = 0; index < worn.Count; index++)
            {
                EquipData equip = worn[index];
                if (equip.Level != was[index].Level || equip.Breakthrough != was[index].Bt
                    || (equip.WeaponOverrunData?.Level ?? 0) != was[index].Overrun || (equip.AwakeSlotList?.Count ?? 0) != was[index].Awake)
                    changes++;
            }
        }
        List<SkillClamp> clamped = character.SkillList
            .Where(skill => skillsBefore.TryGetValue(skill.Id, out int from) && from != skill.Level)
            .Select(skill => new SkillClamp((int)skill.Id, skillsBefore[skill.Id], skill.Level)).ToList();
        List<PieceView> views = pieces.Select(piece => piece.Equip is null ? piece.View : piece.View with
        {
            LevelAfter = piece.Equip.Level,
            BreakthroughAfter = piece.Equip.Breakthrough,
        }).ToList();

        // 4. The weapon overrun's chosen memory suit.
        OverrunStep? overrun = null;
        if (cfg.WeaponOverrunChoseSuit > 0)
            overrun = ChooseSuit(weapon, cfg.WeaponOverrunChoseSuit, ref changes);

        // 5. The CUB.
        PartnerStep? partner = null;
        if (options.Partner && cfg.PartnerId > 0)
            partner = CarryPartner(session, character, cfg.PartnerId, options, ref changes);

        return new CharacterPlan(characterId, name, targets, target, views, resonances, overrun, partner, clamped, changes, null);
    }

    static (PieceView View, EquipData? Equip) Wear(Session session, CharacterData character, uint templateId, int site, Options options)
    {
        int characterId = (int)character.Id;
        EquipTable? row = Character.ResolveEquipTemplate(templateId);
        string pieceName = row?.Name ?? "#" + templateId;
        int levelMax = Character.ResolveEquipBreakThrough(templateId, PlayerBuild.MaxBreakthrough(templateId))?.LevelLimit ?? 0;
        PieceView View(string action, EquipData? equip, int from = 0, EquipData? replaced = null, string? reason = null) =>
            new(site, (int)templateId, pieceName, action, equip?.Id, from, from > 0 ? CharacterEditor.CharacterName((uint)from) : null,
                replaced?.Id, replaced is null ? null : EquipBuild.NameOf(replaced), reason, equip?.Level ?? 0, equip?.Breakthrough ?? 0,
                equip?.Level ?? 0, equip?.Breakthrough ?? 0, levelMax);

        if (row is null || row.Site != site)
            return (View("cannot", null, reason: "not-wearable"), null);
        EquipData? current = session.character.Equips.Find(equip => equip.CharacterId == characterId
            && Character.ResolveEquipTemplate(equip.TemplateId)?.Site == site);
        if (current?.TemplateId == templateId)
            return (View("keep", current), current);

        static IOrderedEnumerable<EquipData> Best(IEnumerable<EquipData> equips) =>
            equips.OrderByDescending(equip => equip.Breakthrough).ThenByDescending(equip => equip.Level).ThenBy(equip => equip.Id);
        EquipData? inBag = Best(session.character.Equips.Where(equip => equip.TemplateId == templateId && equip.CharacterId == 0)).FirstOrDefault();
        EquipData? onOther = Best(session.character.Equips.Where(equip => equip.TemplateId == templateId && equip.CharacterId > 0
            && equip.CharacterId != characterId)).FirstOrDefault();

        string action;
        EquipData? piece;
        int from = 0;
        if (inBag is not null)
        {
            (action, piece) = ("bag", inBag);
        }
        else if (onOther is not null && options.WornByOther == WornByOther.Move)
        {
            (action, piece, from) = ("move", onOther, onOther.CharacterId);
        }
        else if (onOther is not null && options.WornByOther == WornByOther.Skip)
        {
            return (View("skip-worn", null, onOther.CharacterId), null);
        }
        else if (options.AddMissing || onOther is not null)
        {
            // Not owned (and adding is on), or worn by someone else and a copy was asked for.
            piece = session.character.AddEquip(templateId);
            if (piece is null)
                return (View("cannot", null, reason: "not-addable"), null);
            action = onOther is not null ? "copy" : "add";
            from = onOther?.CharacterId ?? 0;
        }
        else
        {
            return (View("skip-missing", null), null);
        }

        int levelBefore = piece.Level, breakthroughBefore = piece.Breakthrough;
        int code = EquipModule.TryPutOn(session, piece.Id, characterId, site, out _, out List<EquipData> previous, out _);
        if (code != 0)
        {
            if (action is "add" or "copy")
                session.character.Equips.Remove(piece);
            return (View("cannot", null, from, reason: "game-" + code), null);
        }
        EquipData? replaced = previous.FirstOrDefault();
        return (View(action, piece, from, replaced) with { LevelBefore = levelBefore, BreakthroughBefore = breakthroughBefore }, piece);
    }

    static readonly System.Text.RegularExpressions.Regex SkillCapRefusal = new(
        @"skill (?<skill>\d+) is level (?<level>\d+); with this change the client allows at most level (?<cap>-?\d+)",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    static void AddResonance(Session session, CharacterData character, Options options, EquipData equip, int site, int slot, int type, int id,
        List<ResonanceStep> steps, ref int changes)
    {
        if (type <= 0 || id <= 0)
            return;
        string kind = type switch { 1 => "attrib", 2 => "skill", 3 => "weaponskill", _ => "" };
        string label = type == 1 ? CharacterEditor.AttribLabel(id) : "#" + id;
        string equipName = EquipBuild.NameOf(equip);
        if (kind == "")
        {
            steps.Add(new ResonanceStep(site, equipName, slot, "other", id, label, "skip", "not-in-pool"));
            return;
        }
        ResonanceInfo? existing = equip.ResonanceInfo?.Find(info => info.Slot == slot);
        if (existing is not null && (int)existing.Type == type && existing.TemplateId == id && existing.CharacterId == (int)character.Id)
        {
            steps.Add(new ResonanceStep(site, equipName, slot, kind, id, label, "same", null));
            return;
        }
        // The skill cap: the game refuses a resonance that would take a skill past it. By default the skill's base level is
        // lowered to what the game allows (the level in battle stays at the cap) and the resonance is set; otherwise it is left out.
        Dictionary<uint, int> lowered = [];
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                EquipBuild.SetResonance(session, equip, slot, kind, id, (int)character.Id, editing: true);
                steps.Add(new ResonanceStep(site, equipName, slot, kind, id, label, "set", lowered.Count > 0 ? "lowered" : null));
                changes++;
                return;
            }
            catch (PlayerBuildException ex)
            {
                System.Text.RegularExpressions.Match cap = SkillCapRefusal.Match(ex.Message);
                CharacterSkill? skill = cap.Success ? character.SkillList.Find(s => s.Id == uint.Parse(cap.Groups["skill"].Value)) : null;
                int allowed = cap.Success ? int.Parse(cap.Groups["cap"].Value) : 0;
                if (cap.Success && !options.KeepBaseLevels && skill is not null && allowed >= 1 && skill.Level > allowed && attempt < 8)
                {
                    lowered.TryAdd(skill.Id, skill.Level);
                    skill.Level = allowed;
                    continue;
                }
                // Put back what was lowered for a resonance that still could not be set.
                foreach ((uint skillId, int level) in lowered)
                    character.SkillList.First(s => s.Id == skillId).Level = level;
                steps.Add(new ResonanceStep(site, equipName, slot, kind, id, label, "skip", cap.Success ? "skill-cap" : "not-in-pool"));
                return;
            }
        }
    }

    static OverrunStep ChooseSuit(EquipData? weapon, int suitId, ref int changes)
    {
        string suitName = CharacterEditor.SuitName(suitId);
        if (weapon is null)
            return new OverrunStep(suitId, suitName, "skip", "no-weapon", 0, 0);
        int level = weapon.WeaponOverrunData?.Level ?? 0;
        if (weapon.WeaponOverrunData?.ChoseSuit == suitId)
            return new OverrunStep(suitId, suitName, "same", null, level, level);
        if (PlayerBuild.MaxOverrunLevel(weapon.TemplateId, weapon.CharacterId) == 0)
            return new OverrunStep(suitId, suitName, "skip", "no-overrun", level, level);
        if (level <= 0)
            return new OverrunStep(suitId, suitName, "skip", "overrun-zero", level, level);
        try
        {
            EquipBuild.ChooseOverrunSuit(weapon, suitId);
            changes++;
            return new OverrunStep(suitId, suitName, "set", null, level, weapon.WeaponOverrunData!.Level);
        }
        catch (PlayerBuildException)
        {
            return new OverrunStep(suitId, suitName, "skip", "not-allowed", level, level);
        }
    }

    static PartnerStep CarryPartner(Session session, CharacterData character, int templateId, Options options, ref int changes)
    {
        int characterId = (int)character.Id;
        string partnerName = PartnerBuild.Name(templateId);
        session.character.Partners ??= [];
        List<PartnerData> partners = session.character.Partners;
        PartnerData? carried = partners.Find(partner => partner.CharacterId == characterId);
        string action;
        PartnerData? partner;
        int from = 0;
        if (carried?.TemplateId == templateId)
        {
            (action, partner) = ("keep", carried);
        }
        else
        {
            static IOrderedEnumerable<PartnerData> Best(IEnumerable<PartnerData> list) =>
                list.OrderByDescending(p => p.Quality).ThenByDescending(p => p.BreakThrough).ThenByDescending(p => p.Level).ThenBy(p => p.Id);
            PartnerData? free = Best(partners.Where(p => p.TemplateId == templateId && p.CharacterId == 0)).FirstOrDefault();
            PartnerData? onOther = Best(partners.Where(p => p.TemplateId == templateId && p.CharacterId > 0 && p.CharacterId != characterId)).FirstOrDefault();
            if (free is not null)
                (action, partner) = ("bag", free);
            else if (onOther is not null && options.WornByOther == WornByOther.Move)
                (action, partner, from) = ("move", onOther, onOther.CharacterId);
            else if (onOther is not null && options.WornByOther == WornByOther.Skip)
                return new PartnerStep(templateId, partnerName, "skip-worn", null, onOther.CharacterId,
                    CharacterEditor.CharacterName((uint)onOther.CharacterId), null, false);
            else if (options.AddMissing || onOther is not null)
            {
                if (!PartnerBuild.AddableTemplates().Contains(templateId))
                    return new PartnerStep(templateId, partnerName, "cannot", null, 0, null, null, false);
                partner = PartnerBuild.Add(session, templateId);
                action = onOther is not null ? "copy" : "add";
                from = onOther?.CharacterId ?? 0;
            }
            else
                return new PartnerStep(templateId, partnerName, "skip-missing", null, 0, null, null, false);
            PartnerModule.Carry(session, partner, characterId);
            changes++;
        }

        bool maxed = false;
        if (options.MaxPieces)
        {
            (int Level, int Bt, int Quality, int Skills) was = (partner.Level, partner.BreakThrough, partner.Quality, partner.SkillList.Sum(s => s.Level));
            try
            {
                PartnerBuild.MaxOut(partner);
                maxed = was != (partner.Level, partner.BreakThrough, partner.Quality, partner.SkillList.Sum(s => s.Level));
                if (maxed)
                    changes++;
            }
            catch (PlayerBuildException)
            {
                // Incomplete CUB tables: it is carried as it is.
            }
        }
        return new PartnerStep(templateId, partnerName, action, partner.Id, from,
            from > 0 ? CharacterEditor.CharacterName((uint)from) : null,
            action is "keep" || carried is null || carried.Id == partner.Id ? null : PartnerBuild.Name(carried.TemplateId), maxed);
    }
}
