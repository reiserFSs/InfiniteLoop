using AscNet.Common.Database;
using AscNet.Common.Database.Transfer;
using AscNet.Common.MsgPack;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.dlcworld.dlcrelink;

namespace AscNet.GameServer.Game;

/// <summary>
/// The database tool's editor for DLC Relink (Hyperlink Array): characters (level, form, talents), Relink items, gear and its
/// traits, stage records and the final ranking. Steps the game has a request for (form switch, battle character, wearing
/// gear, talent reset) run that request on a session that is never connected, so the game's rules decide. Direct writes keep
/// what the game itself checks: levels within <c>DlcRelinkCharacterLevel</c> with the talent points those levels give, talent
/// levels within the tree's prerequisites, exclusions and point budget, item counts within <c>MaxCount</c>, trait levels
/// among the template's <c>MainFactorLevel</c> values and the gear bag within <c>EquipMaxNum</c>. Coins are not spent and
/// first-clear drops, rankings and rewards are never replayed.
/// </summary>
public static class OfflineRelink
{
    public const int MaxAddCount = 100;

    // ---------------- views ----------------

    public sealed record Style(int Type, string Name, int Used, int Active);

    public sealed record Slot(int Index, long Uid, string? Name);

    public sealed record CharacterRow(int Id, string Name, bool Fighting, int Style, string StyleName, IReadOnlyList<Style> Styles, int Level,
        int MaxLevel, long Exp, int ExpToNext, int TalentPoints, int UsedPoints, int EquipAbility, int TalentScore, IReadOnlyList<Slot> Slots);

    public sealed record ItemRow(int Id, string Name, int Type, int Quality, int Count, int Max);

    public sealed record EquipRow(long Uid, int TemplateId, string Name, int Type, int Quality, int Ability, bool Locked, bool Discarded,
        int WornBy, string? WornByName, int WornSlot, int MainLevel, int MainMax, int Traits, int TraitSlots, bool AtMax);

    public sealed record LevelRow(int Id, string Name, bool Cleared, int PassCount, int Score, int BestTime, int FightTimes);

    public sealed record ChapterRow(int Id, string Name, bool Tutorial, IReadOnlyList<LevelRow> Levels);

    public sealed record Rank(int Id, int Score, int Protect);

    public sealed record RankingView(int RankId, int HistoryMaxRankId, int Score, int ScoreMax, int Protect, IReadOnlyList<Rank> Ranks);

    public sealed record WeeklyView(int Casual, int CasualMax, int Rank, int RankMax);

    public sealed record RelinkView(bool Stored, int ActivityId, bool FinishedTutorial, int FightCharacterId, IReadOnlyList<CharacterRow> Characters,
        IReadOnlyList<ItemRow> Items, IReadOnlyList<EquipRow> Equips, int BagMax, IReadOnlyList<ChapterRow> Chapters, RankingView Ranking,
        WeeklyView Weekly);

    public sealed record TalentRow(int Id, string Name, int Level, int Max, int State, int Pre, string? PreName, int Exclusive,
        IReadOnlyList<int> Costs);

    public sealed record TreeView(int Style, string StyleName, int TreeId, int Used, int Total, bool HasTemplate, IReadOnlyList<TalentRow> Talents);

    public sealed record CharacterDetail(int Id, string Name, int Style, int Level, int TalentPoints, IReadOnlyList<TreeView> Trees);

    public sealed record EquipTemplate(int Id, string Name, int Type, int Quality, IReadOnlyList<int> Levels);

    // ---------------- reading ----------------

    /// <summary>The whole Relink state as the page shows it. Reading saves nothing.</summary>
    public static RelinkView Read(long uid) => OfflinePlayerBuild.Read(uid, session =>
    {
        bool stored = session.player.DlcRelink is not null && (session.player.DlcRelink.ActivityId > 0 || session.player.DlcRelink.Characters.Count > 0);
        PlayerDlcRelinkState state = DlcRelinkModule.ToolState(session.player);
        Dictionary<int, string> names = CharacterNames();
        Dictionary<long, (int Character, int Slot)> worn = WornBy(state);
        Dictionary<long, DlcRelinkEquipRecord> equipsByUid = state.Equips.GroupBy(e => e.Uid).ToDictionary(g => g.Key, g => g.First());

        List<CharacterRow> characters = state.Characters.Values.OrderBy(c => c.CharacterId).Select(ch =>
        {
            IReadOnlyList<DlcRelinkCharacterTable> styles = DlcRelinkModule.ToolStyles(ch.CharacterId);
            int maxLevel = DlcRelinkModule.ToolMaxLevel(ch.CharacterId);
            ch.TalentTrees.TryGetValue(ch.StyleType, out DlcRelinkTalentTreeRecord? tree);
            return new CharacterRow(ch.CharacterId, NameOf(names, ch.CharacterId), state.FightCharacterId == ch.CharacterId, ch.StyleType,
                StyleName(styles, ch.StyleType),
                styles.Select(s => new Style(s.StyleType, StyleName(styles, s.StyleType),
                    ch.TalentTrees.GetValueOrDefault(s.StyleType)?.UsedTalentPoints ?? 0,
                    ch.TalentTrees.GetValueOrDefault(s.StyleType)?.Talents.Values.Count(t => t.State == DlcRelinkModule.TalentStateActive && t.Level > 0) ?? 0)).ToList(),
                ch.Level, maxLevel, ch.Exp, ch.Level >= maxLevel ? 0 : DlcRelinkModule.ToolLevelExp(ch.CharacterId, ch.Level), ch.TotalTalentPoint,
                tree?.UsedTalentPoints ?? 0, DlcRelinkModule.GetCharacterEquipTotalAbility(state, ch), DlcRelinkModule.GetCharacterTalentScore(ch, ch.StyleType),
                Enumerable.Range(1, DlcRelinkModule.MaxEquipSlotIndex).Select(i =>
                {
                    long equipUid = ch.Equip.GetValueOrDefault(i);
                    return new Slot(i, equipUid, equipUid > 0 && equipsByUid.TryGetValue(equipUid, out DlcRelinkEquipRecord? e) ? TemplateName(e.TemplateId) : null);
                }).ToList());
        }).ToList();

        List<ItemRow> items = DlcRelinkModule.ToolItems.Values.OrderBy(i => i.Id).Select(i => new ItemRow(i.Id, Clean(i.Name, i.Id), i.Type, i.Quality,
            state.RelinkItems.GetValueOrDefault(i.Id), ItemMax(i))).ToList();

        List<EquipRow> equips = state.Equips.OrderBy(e => e.Uid).Select(e => EquipRowOf(e, worn, names)).ToList();

        List<ChapterRow> chapters = DlcRelinkModule.ToolChapters.Values.OrderBy(c => c.ChapterId).Select(c => new ChapterRow(c.ChapterId,
            Clean(c.Name, c.ChapterId), c.IsTutorial == 1, LevelIdsOf(c).Select(id =>
            {
                state.Levels.TryGetValue(id, out DlcRelinkLevelRecord? record);
                return new LevelRow(id, LevelName(id), record is not null && (record.FirstPass || record.PassCount > 0), record?.PassCount ?? 0,
                    record?.Score ?? 0, record?.GoodFinishTime ?? 0, record?.FightTimes ?? 0);
            }).ToList())).ToList();

        RankingView ranking = new(state.FinalRankingId, state.FinalRankingHistoryMaxRankId, state.FinalRankingScore, ScoreMax(),
            state.FinalRankingProtectNum, DlcRelinkModule.ToolRanks.Select(r => new Rank(r.RankId, r.RankScore, r.ProtectNum)).ToList());
        WeeklyView weekly = new(state.CasualDropUpTimesUsed, DlcRelinkModule.ConfigInt("CasualDropUpTimes"), state.RankDropUpTimesUsed,
            DlcRelinkModule.ConfigInt("FinalRankDropUpTimes"));

        return new RelinkView(stored, state.ActivityId, state.FinishedTutorial, state.FightCharacterId, characters, items, equips, BagMax(), chapters,
            ranking, weekly);
    });

    /// <summary>One character's talent trees, one per form, with every talent of the tree.</summary>
    public static CharacterDetail ReadCharacter(long uid, int characterId) => OfflinePlayerBuild.Read(uid, session =>
    {
        PlayerDlcRelinkState state = DlcRelinkModule.ToolState(session.player);
        DlcRelinkCharacterRecord ch = CharacterOf(state, characterId);
        DlcRelinkModule.ToolEnsureTrees(ch);
        IReadOnlyList<DlcRelinkCharacterTable> styles = DlcRelinkModule.ToolStyles(characterId);
        List<TreeView> trees = styles.Select(style =>
        {
            DlcRelinkTalentTreeRecord tree = ch.TalentTrees[style.StyleType];
            IReadOnlyList<DlcRelinkTalentGroupTable> nodes = DlcRelinkModule.ToolTreeNodes(style.TreeId);
            Dictionary<int, string> talentNames = nodes.Select(n => n.TalentId).Distinct().ToDictionary(id => id, TalentName);
            List<TalentRow> talents = nodes.GroupBy(n => n.TalentId).Select(g => g.First()).Select(node =>
            {
                tree.Talents.TryGetValue(node.TalentId, out DlcRelinkTalentRecord? record);
                int max = DlcRelinkModule.ToolTalentMaxLevel(node.TalentId);
                List<int> costs = Enumerable.Range(1, Math.Max(0, max)).Select(l => DlcRelinkModule.ToolTalent(node.TalentId, l)?.UsePoint ?? 0).ToList();
                return new TalentRow(node.TalentId, talentNames[node.TalentId], record?.Level ?? 0, max, record?.State ?? DlcRelinkModule.TalentStateInactive,
                    node.PreTalentId, node.PreTalentId > 0 ? talentNames.GetValueOrDefault(node.PreTalentId) ?? TalentName(node.PreTalentId) : null,
                    DlcRelinkModule.ToolTalent(node.TalentId, 1)?.ExclusiveTalent ?? 0, costs);
            }).ToList();
            return new TreeView(style.StyleType, StyleName(styles, style.StyleType), style.TreeId, tree.UsedTalentPoints, ch.TotalTalentPoint,
                DlcRelinkModule.ToolTalentTemplate(characterId, style.StyleType) is not null, talents);
        }).ToList();
        return new CharacterDetail(characterId, NameOf(CharacterNames(), characterId), ch.StyleType, ch.Level, ch.TotalTalentPoint, trees);
    });

    /// <summary>Every gear template that can be added, with the trait levels it can roll.</summary>
    public static IReadOnlyList<EquipTemplate> EquipCatalog() => DlcRelinkModule.ToolEquips.Values.OrderBy(e => e.Type).ThenBy(e => e.Quality).ThenBy(e => e.Id)
        .Select(e => new EquipTemplate(e.Id, Clean(e.Name, e.Id), e.Type, e.Quality, TraitLevels(e))).ToList();

    // ---------------- characters ----------------

    /// <summary>Sets a character's level; its talent points become what the levels up to it give, as levelling up adds them.</summary>
    public static OfflinePlayerBuild.Outcome SetLevel(long uid, int characterId, int level) => Run(uid, $"player {uid}: Relink character {characterId} level {level}", state =>
    {
        DlcRelinkCharacterRecord ch = CharacterOf(state, characterId);
        int max = DlcRelinkModule.ToolMaxLevel(characterId);
        if (level < 1 || level > max)
            throw new EditRejected("bad-number", $"The level is 1-{max}.");
        return ApplyLevel(ch, level) ? 1 : 0;
    });

    /// <summary>One character (or every character, when <paramref name="characterId"/> is null) to the table's last level.</summary>
    public static OfflinePlayerBuild.Outcome MaxLevels(long uid, int? characterId) => Run(uid,
        characterId is null ? $"player {uid}: Relink all characters max level" : $"player {uid}: Relink character {characterId} max level", state =>
    {
        IEnumerable<DlcRelinkCharacterRecord> targets = characterId is null ? state.Characters.Values.ToList() : [CharacterOf(state, characterId.Value)];
        return targets.Count(ch => ApplyLevel(ch, DlcRelinkModule.ToolMaxLevel(ch.CharacterId)));
    });

    static bool ApplyLevel(DlcRelinkCharacterRecord ch, int level)
    {
        int max = DlcRelinkModule.ToolMaxLevel(ch.CharacterId);
        int points = DlcRelinkModule.ToolTalentPointsAt(ch.CharacterId, level);
        foreach ((int style, DlcRelinkTalentTreeRecord tree) in ch.TalentTrees)
        {
            if (tree.UsedTalentPoints > points)
                throw new EditRejected("talents-over",
                    $"Form {style}'s talents use {tree.UsedTalentPoints} points but level {level} gives {points}. Reset that form's talents first.");
        }
        long exp = level >= max ? 0 : Math.Clamp(ch.Exp, 0, Math.Max(0, DlcRelinkModule.ToolLevelExp(ch.CharacterId, level) - 1));
        if (ch.Level == level && ch.TotalTalentPoint == points && ch.Exp == exp)
            return false;
        ch.Level = level;
        ch.TotalTalentPoint = points;
        ch.Exp = exp;
        return true;
    }

    /// <summary>Switches the character's form through the game's own request (a locked form is refused as in the game).</summary>
    public static OfflinePlayerBuild.Outcome SetStyle(long uid, int characterId, int style) => RunSession(uid, $"player {uid}: Relink character {characterId} style {style}", session =>
    {
        Game(OfflineRequests.Call(session, new DlcRelinkSwitchStyleTypeRequest { CharacterId = characterId, StyleType = style }, DlcRelinkModule.HandleSwitchStyleType),
            "this form switch (the form must exist, differ from the current one and be unlocked)");
        return 1;
    });

    /// <summary>Picks the character the player fights with, through the game's own request.</summary>
    public static OfflinePlayerBuild.Outcome SetFightCharacter(long uid, int characterId) => RunSession(uid, $"player {uid}: Relink fight character {characterId}", session =>
    {
        if (DlcRelinkModule.ToolState(session.player).FightCharacterId == characterId)
            throw new EditRejected("unchanged", "This character is already the one the player fights with.");
        Game(OfflineRequests.Call(session, new DlcRelinkSwitchBattleCharacterRequest { Id = characterId }, DlcRelinkModule.HandleSwitchBattleCharacter),
            "this battle character (the character must be one of the activity's and unlocked)");
        return 1;
    });

    // ---------------- talents ----------------

    /// <summary>
    /// Sets one talent's level (0 turns it off). The tree's rules hold: the prerequisite talent must be on, an exclusive talent
    /// must be off, and the points of every level up to the new one must fit in the character's points. No coins are taken;
    /// the levels set are marked paid, so turning a talent off and on again in the game does not charge for them either.
    /// </summary>
    public static OfflinePlayerBuild.Outcome SetTalent(long uid, int characterId, int style, int talentId, int level) => Run(uid,
        $"player {uid}: Relink character {characterId} style {style} talent {talentId} level {level}", state =>
    {
        (DlcRelinkCharacterRecord ch, DlcRelinkTalentTreeRecord tree, IReadOnlyList<DlcRelinkTalentGroupTable> nodes) = TreeOf(state, characterId, style);
        DlcRelinkTalentGroupTable node = nodes.FirstOrDefault(n => n.TalentId == talentId)
            ?? throw new EditRejected("bad-talent", $"Talent {talentId} is not in form {style}'s tree.");
        int max = DlcRelinkModule.ToolTalentMaxLevel(talentId);
        if (level < 0 || level > max)
            throw new EditRejected("bad-number", $"The talent level is 0-{max}.");
        tree.Talents.TryGetValue(talentId, out DlcRelinkTalentRecord? record);
        if ((record?.Level ?? 0) == level && (level == 0 || record!.State == DlcRelinkModule.TalentStateActive))
            return 0;
        if (level > 0)
        {
            if (node.PreTalentId > 0 && !IsActive(tree, node.PreTalentId))
                throw new EditRejected("talent-pre", $"Turn on talent {node.PreTalentId} ({TalentName(node.PreTalentId)}) first.");
            if (ExclusiveOn(tree, talentId, level) is int exclusive)
                throw new EditRejected("talent-exclusive", $"Talent {exclusive} ({TalentName(exclusive)}) excludes this one. Turn it off first.");
        }
        int cost = CostTo(talentId, level);
        int used = tree.UsedTalentPoints - (record?.UsedPoints ?? 0) + cost;
        if (used > ch.TotalTalentPoint)
            throw new EditRejected("talent-points",
                $"This needs {cost} points; {ch.TotalTalentPoint - tree.UsedTalentPoints + (record?.UsedPoints ?? 0)} are free. Raise the character's level first.");
        record ??= tree.Talents[talentId] = new DlcRelinkTalentRecord { TalentId = talentId };
        SetTalentLevel(record, level, cost);
        tree.UsedTalentPoints = used;
        DlcRelinkModule.ToolReconcileTalents(tree, nodes);
        return 1;
    });

    /// <summary>
    /// Raises the talents of one form (every form, when <paramref name="style"/> is null; every character, when
    /// <paramref name="characterId"/> is null too) toward the game's own one-key template, in its order, as far as the
    /// points go. Forms without a template raise their talents in tree order to the table maximum.
    /// </summary>
    public static OfflinePlayerBuild.Outcome MaxTalents(long uid, int? characterId, int? style) => Run(uid,
        characterId is null ? $"player {uid}: Relink all talents maxed"
            : style is null ? $"player {uid}: Relink character {characterId} talents maxed"
            : $"player {uid}: Relink character {characterId} style {style} talents maxed", state =>
    {
        int raised = 0;
        foreach (DlcRelinkCharacterRecord ch in characterId is null ? state.Characters.Values.ToList() : [CharacterOf(state, characterId.Value)])
        {
            IEnumerable<int> styles = style is null ? DlcRelinkModule.ToolStyles(ch.CharacterId).Select(s => s.StyleType).ToList() : [style.Value];
            foreach (int s in styles)
                raised += RaiseTalents(state, ch.CharacterId, s);
        }
        return raised;
    });

    static int RaiseTalents(PlayerDlcRelinkState state, int characterId, int style)
    {
        (DlcRelinkCharacterRecord ch, DlcRelinkTalentTreeRecord tree, IReadOnlyList<DlcRelinkTalentGroupTable> nodes) = TreeOf(state, characterId, style);
        DlcRelinkTalentTemplateTable? template = DlcRelinkModule.ToolTalentTemplate(characterId, style);
        List<(int Talent, int Target)> plan = template?.TalentIds is { } ids && template.TalentLevels is { } levels
            ? ids.Zip(levels).Where(p => p.First > 0).Select(p => (p.First, Math.Min(p.Second, DlcRelinkModule.ToolTalentMaxLevel(p.First)))).ToList()
            : nodes.Select(n => (n.TalentId, DlcRelinkModule.ToolTalentMaxLevel(n.TalentId))).ToList();
        int raised = 0;
        foreach ((int talentId, int target) in plan)
        {
            DlcRelinkTalentGroupTable? node = nodes.FirstOrDefault(n => n.TalentId == talentId);
            if (node is null || (node.PreTalentId > 0 && !IsActive(tree, node.PreTalentId)))
                continue;
            bool created = !tree.Talents.TryGetValue(talentId, out DlcRelinkTalentRecord? found);
            DlcRelinkTalentRecord record = found ?? (tree.Talents[talentId] = new DlcRelinkTalentRecord { TalentId = talentId });
            bool changed = false;
            if (record.Level > 0 && record.State != DlcRelinkModule.TalentStateActive)
            {
                record.State = DlcRelinkModule.TalentStateActive;
                changed = true;
            }
            while (record.Level < target)
            {
                int next = record.Level + 1;
                DlcRelinkTalentTable? row = DlcRelinkModule.ToolTalent(talentId, next);
                if (row is null || ExclusiveOn(tree, talentId, next) is not null || ch.TotalTalentPoint - tree.UsedTalentPoints < row.UsePoint)
                    break;
                tree.UsedTalentPoints += row.UsePoint;
                SetTalentLevel(record, next, record.UsedPoints + row.UsePoint);
                changed = true;
            }
            if (created && record.Level == 0)
                tree.Talents.Remove(talentId);
            if (changed)
                raised++;
        }
        DlcRelinkModule.ToolReconcileTalents(tree, nodes);
        return raised;
    }

    /// <summary>Turns every talent of one form off through the game's own reset (the points come back; paid levels stay paid).</summary>
    public static OfflinePlayerBuild.Outcome ResetTalents(long uid, int characterId, int style) => RunSession(uid,
        $"player {uid}: Relink character {characterId} style {style} talents reset", session =>
    {
        PlayerDlcRelinkState state = DlcRelinkModule.ToolState(session.player);
        (_, DlcRelinkTalentTreeRecord tree, _) = TreeOf(state, characterId, style);
        if (tree.UsedTalentPoints == 0 && tree.Talents.Values.All(t => t.Level == 0))
            throw new EditRejected("unchanged", "No talent of this form is on.");
        Game(OfflineRequests.Call(session, new DlcRelinkOneKeyResetTalentRequest { CharacterId = characterId, StyleType = style },
            DlcRelinkModule.HandleOneKeyResetTalent), "this talent reset");
        return 1;
    });

    static void SetTalentLevel(DlcRelinkTalentRecord record, int level, int usedPoints)
    {
        record.Level = level;
        record.UsedPoints = level > 0 ? usedPoints : 0;
        record.State = level > 0 ? DlcRelinkModule.TalentStateActive : DlcRelinkModule.TalentStateInactive;
        for (int l = 1; l <= level; l++)
        {
            if ((DlcRelinkModule.ToolTalent(record.TalentId, l)?.UseCoin ?? 0) > 0)
                DlcRelinkModule.ToolMarkTalentPaid(record, l);
        }
    }

    static int CostTo(int talentId, int level)
    {
        int cost = 0;
        for (int l = 1; l <= level; l++)
            cost += (DlcRelinkModule.ToolTalent(talentId, l) ?? throw new EditRejected("bad-talent", $"Talent {talentId} has no level {l}.")).UsePoint;
        return cost;
    }

    static bool IsActive(DlcRelinkTalentTreeRecord tree, int talentId) =>
        tree.Talents.TryGetValue(talentId, out DlcRelinkTalentRecord? record) && record.Level > 0 && record.State == DlcRelinkModule.TalentStateActive;

    /// <summary>The exclusive talent that is on and blocks any of levels 1..<paramref name="level"/> of the talent, if any.</summary>
    static int? ExclusiveOn(DlcRelinkTalentTreeRecord tree, int talentId, int level)
    {
        for (int l = 1; l <= level; l++)
        {
            int exclusive = DlcRelinkModule.ToolTalent(talentId, l)?.ExclusiveTalent ?? 0;
            if (exclusive > 0 && IsActive(tree, exclusive))
                return exclusive;
        }
        return null;
    }

    // ---------------- items ----------------

    /// <summary>Sets a Relink item's count, 0 to its <c>MaxCount</c>.</summary>
    public static OfflinePlayerBuild.Outcome SetItem(long uid, int itemId, int count) => Run(uid, $"player {uid}: Relink item {itemId} count {count}", state =>
    {
        DlcRelinkItemTable item = DlcRelinkModule.ToolItems.GetValueOrDefault(itemId) ?? throw new EditRejected("bad-item", $"There is no Relink item {itemId}.");
        int max = ItemMax(item);
        if (count < 0 || count > max)
            throw new EditRejected("bad-count", $"The count is 0-{max}.");
        if (state.RelinkItems.GetValueOrDefault(itemId) == count)
            return 0;
        if (count == 0)
            state.RelinkItems.Remove(itemId);
        else
            state.RelinkItems[itemId] = count;
        return 1;
    });

    /// <summary>Every Relink item to its <c>MaxCount</c>; higher counts stay.</summary>
    public static OfflinePlayerBuild.Outcome FillItems(long uid) => Run(uid, $"player {uid}: Relink items filled", state =>
    {
        int changed = 0;
        foreach (DlcRelinkItemTable item in DlcRelinkModule.ToolItems.Values)
        {
            int max = ItemMax(item);
            if (state.RelinkItems.GetValueOrDefault(item.Id) >= max)
                continue;
            state.RelinkItems[item.Id] = max;
            changed++;
        }
        return changed;
    });

    // ---------------- gear ----------------

    /// <summary>
    /// Adds copies of a gear template, as composing makes one, with its trait at <paramref name="level"/> (one of the
    /// template's trait levels; the highest when null). The bag stays within <c>EquipMaxNum</c>.
    /// </summary>
    public static OfflinePlayerBuild.Outcome AddEquip(long uid, int templateId, int count, int? level) => Run(uid,
        $"player {uid}: Relink equip {templateId} added ×{count}", state =>
    {
        DlcRelinkEquipTable template = DlcRelinkModule.ToolEquips.GetValueOrDefault(templateId)
            ?? throw new EditRejected("bad-equip", $"There is no Relink gear {templateId}.");
        if (count < 1 || count > MaxAddCount)
            throw new EditRejected("bad-count", $"Add 1-{MaxAddCount} at once.");
        int bag = BagMax();
        if (state.Equips.Count + count > bag)
            throw new EditRejected("bag-full", $"The gear bag holds {bag}; it has {state.Equips.Count}.");
        IReadOnlyList<int> levels = TraitLevels(template);
        int traitLevel = level ?? (levels.Count > 0 ? levels.Max() : 0);
        if (level is not null && !levels.Contains(level.Value))
            throw new EditRejected("bad-level", $"This gear's trait levels are {string.Join(", ", levels)}.");
        Random rng = new(HashCode.Combine(uid, templateId, state.NextEquipUid));
        for (int i = 0; i < count; i++)
        {
            DlcRelinkEquipRecord equip = DlcRelinkModule.CreateEquipRecord(state, templateId, rng);
            equip.IsDiscarded = false;
            foreach (DlcRelinkEquipAttributeRecord main in equip.MainFactors)
                main.Level = traitLevel;
            DlcRelinkModule.RecalculateEquipAbility(equip);
        }
        return count;
    });

    /// <summary>Sets a gear piece's own trait level to one of its template's trait levels.</summary>
    public static OfflinePlayerBuild.Outcome SetEquipLevel(long uid, long equipUid, int level) => Run(uid, $"player {uid}: Relink equip #{equipUid} trait level {level}", state =>
    {
        DlcRelinkEquipRecord equip = EquipOf(state, equipUid);
        if (equip.MainFactors.Count == 0)
            throw new EditRejected("bad-equip", "This gear has no trait of its own.");
        IReadOnlyList<int> levels = TraitLevels(DlcRelinkModule.ToolEquips.GetValueOrDefault(equip.TemplateId));
        if (!levels.Contains(level))
            throw new EditRejected("bad-level", $"This gear's trait levels are {string.Join(", ", levels)}.");
        if (equip.MainFactors.All(f => f.Level == level))
            return 0;
        foreach (DlcRelinkEquipAttributeRecord main in equip.MainFactors)
            main.Level = level;
        DlcRelinkModule.RecalculateEquipAbility(equip);
        return 1;
    });

    /// <summary>
    /// Raises every trait of the chosen gear (all gear when <paramref name="uids"/> is null), its own and those taken in by
    /// absorbing, to the highest level of the template it came from, as a High Frequency substrate does.
    /// </summary>
    public static OfflinePlayerBuild.Outcome MaxEquips(long uid, IReadOnlyList<long>? uids) => Run(uid,
        uids is null ? $"player {uid}: Relink all equips maxed" : $"player {uid}: Relink equips maxed ({uids.Count})", state =>
    {
        IEnumerable<DlcRelinkEquipRecord> targets = uids is null ? state.Equips : EquipsOf(state, uids);
        int changed = 0;
        foreach (DlcRelinkEquipRecord equip in targets.ToList())
        {
            bool raised = false;
            foreach (DlcRelinkEquipAttributeRecord attr in AllTraits(equip))
            {
                int max = DlcRelinkModule.GetMaxMainFactorLevel(attr.EquipTemplate, out _);
                if (max > 0 && attr.Level < max)
                {
                    attr.Level = max;
                    raised = true;
                }
            }
            if (raised)
            {
                DlcRelinkModule.RecalculateEquipAbility(equip);
                changed++;
            }
        }
        return changed;
    });

    /// <summary>Locks or unlocks gear as the game's lock does (a locked piece loses its disposal mark).</summary>
    public static OfflinePlayerBuild.Outcome LockEquips(long uid, IReadOnlyList<long> uids, bool locked) => Run(uid,
        $"player {uid}: Relink equips {(locked ? "locked" : "unlocked")} ({uids.Count})", state =>
    {
        int changed = 0;
        foreach (DlcRelinkEquipRecord equip in EquipsOf(state, uids))
        {
            if (equip.IsLocked == locked && (!locked || !equip.IsDiscarded))
                continue;
            equip.IsLocked = locked;
            if (locked)
                equip.IsDiscarded = false;
            changed++;
        }
        return changed;
    });

    /// <summary>Marks gear for disposal or clears the mark, as the game's mark does (a marked piece is unlocked).</summary>
    public static OfflinePlayerBuild.Outcome DiscardEquips(long uid, IReadOnlyList<long> uids, bool on) => Run(uid,
        $"player {uid}: Relink equips {(on ? "marked for disposal" : "unmarked")} ({uids.Count})", state =>
    {
        int changed = 0;
        foreach (DlcRelinkEquipRecord equip in EquipsOf(state, uids))
        {
            if (equip.IsDiscarded == on && (!on || !equip.IsLocked))
                continue;
            equip.IsDiscarded = on;
            if (on)
                equip.IsLocked = false;
            changed++;
        }
        return changed;
    });

    /// <summary>Deletes gear. Worn and locked pieces are refused; presets forget the deleted pieces.</summary>
    public static OfflinePlayerBuild.Outcome RemoveEquips(long uid, IReadOnlyList<long> uids) => Run(uid, $"player {uid}: Relink equips removed ({uids.Count})", state =>
    {
        List<DlcRelinkEquipRecord> targets = EquipsOf(state, uids);
        HashSet<long> worn = DlcRelinkModule.ToolWornEquipUids(state);
        if (targets.FirstOrDefault(e => worn.Contains(e.Uid)) is { } wornPiece)
            throw new EditRejected("equipped", $"#{wornPiece.Uid} is worn. Take it off first.");
        if (targets.FirstOrDefault(e => e.IsLocked) is { } lockedPiece)
            throw new EditRejected("locked", $"#{lockedPiece.Uid} is locked. Unlock it first.");
        HashSet<long> removed = targets.Select(e => e.Uid).ToHashSet();
        state.Equips.RemoveAll(e => removed.Contains(e.Uid));
        DlcRelinkModule.ToolRemoveFromPresets(state, removed);
        return removed.Count;
    });

    /// <summary>Puts a gear piece in a character's slot through the game's own request (the slot must match the gear's type).</summary>
    public static OfflinePlayerBuild.Outcome Wear(long uid, int characterId, int slot, long equipUid) => RunSession(uid,
        $"player {uid}: Relink character {characterId} slot {slot} equip #{equipUid}", session =>
    {
        PlayerDlcRelinkState state = DlcRelinkModule.ToolState(session.player);
        if (CharacterOf(state, characterId).Equip.GetValueOrDefault(slot) == equipUid)
            throw new EditRejected("unchanged", "This gear is already in that slot.");
        EquipOf(state, equipUid);
        Game(OfflineRequests.Call(session, new DlcRelinkWearEquipRequest { CharacterId = characterId, SlotIndex = slot, EquipUid = equipUid },
            DlcRelinkModule.HandleWearEquip), "this gear in that slot (the slot must match the gear's type)");
        return 1;
    });

    /// <summary>Empties a character's slot through the game's own request.</summary>
    public static OfflinePlayerBuild.Outcome Unwear(long uid, int characterId, int slot) => RunSession(uid, $"player {uid}: Relink character {characterId} slot {slot} emptied", session =>
    {
        CharacterOf(DlcRelinkModule.ToolState(session.player), characterId);
        Game(OfflineRequests.Call(session, new DlcRelinkUnwearEquipRequest { CharacterId = characterId, SlotIndex = slot }, DlcRelinkModule.HandleUnwearEquip),
            "emptying this slot (it must hold gear)");
        return 1;
    });

    // ---------------- stages, ranking, weekly, tutorial ----------------

    /// <summary>Marks a stage cleared (first clear done, at least one clear) or removes its record. First-clear drops are not given.</summary>
    public static OfflinePlayerBuild.Outcome SetStage(long uid, int levelId, bool cleared) => Run(uid,
        cleared ? $"player {uid}: Relink stage {levelId} cleared" : $"player {uid}: Relink stage {levelId} record removed", state =>
    {
        if (!DlcRelinkModule.ToolLevels.ContainsKey(levelId))
            throw new EditRejected("bad-stage", $"There is no Relink stage {levelId}.");
        if (!cleared)
            return state.Levels.Remove(levelId) ? 1 : 0;
        return MarkCleared(state, levelId) ? 1 : 0;
    });

    /// <summary>Every stage of the activity's chapters cleared.</summary>
    public static OfflinePlayerBuild.Outcome ClearAllStages(long uid) => Run(uid, $"player {uid}: Relink all stages cleared", state =>
        DlcRelinkModule.ToolChapters.Values.SelectMany(LevelIdsOf).Where(DlcRelinkModule.ToolLevels.ContainsKey).Distinct().Count(id => MarkCleared(state, id)));

    static bool MarkCleared(PlayerDlcRelinkState state, int levelId)
    {
        DlcRelinkLevelRecord record = state.Levels.TryGetValue(levelId, out DlcRelinkLevelRecord? found) ? found
            : state.Levels[levelId] = new DlcRelinkLevelRecord { Level = levelId };
        if (record.FirstPass && record.PassCount > 0)
            return false;
        record.FirstPass = true;
        record.PassCount = Math.Max(1, record.PassCount);
        record.FightTimes = Math.Max(record.FightTimes, record.PassCount);
        return true;
    }

    /// <summary>
    /// Sets the final ranking by rank (the score becomes that rank's threshold when it is outside the rank) or by score (the
    /// rank follows the score, as settlement does). A new rank brings its protection count; the best rank reached never drops.
    /// </summary>
    public static OfflinePlayerBuild.Outcome SetRanking(long uid, int? rankId, int? score) => Run(uid,
        $"player {uid}: Relink rank {(rankId?.ToString() ?? "auto")} score {(score?.ToString() ?? "auto")}", state =>
    {
        IReadOnlyList<DlcRelinkFinalRankingTable> ranks = DlcRelinkModule.ToolRanks;
        if ((rankId is null) == (score is null))
            throw new EditRejected("missing", "Give a rank or a score.");
        int max = ScoreMax();
        int newScore, newRank;
        if (score is not null)
        {
            if (score < 0 || score > max)
                throw new EditRejected("bad-number", $"The score is 0-{max}.");
            newScore = score.Value;
            newRank = DlcRelinkModule.ToolRankForScore(newScore);
        }
        else
        {
            DlcRelinkFinalRankingTable rank = ranks.FirstOrDefault(r => r.RankId == rankId)
                ?? throw new EditRejected("bad-rank", $"There is no rank {rankId}.");
            newRank = rank.RankId;
            newScore = DlcRelinkModule.ToolRankForScore(state.FinalRankingScore) == newRank ? state.FinalRankingScore : Math.Min(rank.RankScore, max);
        }
        if (newRank == state.FinalRankingId && newScore == state.FinalRankingScore)
            return 0;
        if (newRank != state.FinalRankingId)
            state.FinalRankingProtectNum = ranks.First(r => r.RankId == newRank).ProtectNum;
        state.FinalRankingId = newRank;
        state.FinalRankingScore = newScore;
        state.FinalRankingHistoryMaxRankId = Math.Max(state.FinalRankingHistoryMaxRankId, newRank);
        return 1;
    });

    /// <summary>This week's drop boosts can be used again (normal and final ranking).</summary>
    public static OfflinePlayerBuild.Outcome ResetWeekly(long uid) => Run(uid, $"player {uid}: Relink weekly drop boosts reset", state =>
    {
        if (state.CasualDropUpTimesUsed == 0 && state.RankDropUpTimesUsed == 0)
            return 0;
        state.CasualDropUpTimesUsed = 0;
        state.RankDropUpTimesUsed = 0;
        return 1;
    });

    public static OfflinePlayerBuild.Outcome SetTutorial(long uid, bool finished) => Run(uid,
        $"player {uid}: Relink tutorial {(finished ? "finished" : "not finished")}", state =>
    {
        if (state.FinishedTutorial == finished)
            return 0;
        state.FinishedTutorial = finished;
        return 1;
    });

    /// <summary>
    /// Everything to the top in one change: Relink items filled, every character at the last level, every gear trait maxed,
    /// then every form's talents raised as far as the points go.
    /// </summary>
    public static OfflinePlayerBuild.Outcome MaxEverything(long uid) => Run(uid, $"player {uid}: Relink everything maxed", state =>
    {
        int changed = 0;
        foreach (DlcRelinkItemTable item in DlcRelinkModule.ToolItems.Values)
        {
            int max = ItemMax(item);
            if (state.RelinkItems.GetValueOrDefault(item.Id) < max)
            {
                state.RelinkItems[item.Id] = max;
                changed++;
            }
        }
        foreach (DlcRelinkCharacterRecord ch in state.Characters.Values.ToList())
        {
            if (ApplyLevel(ch, DlcRelinkModule.ToolMaxLevel(ch.CharacterId)))
                changed++;
            foreach (DlcRelinkCharacterTable style in DlcRelinkModule.ToolStyles(ch.CharacterId))
                changed += RaiseTalents(state, ch.CharacterId, style.StyleType);
        }
        foreach (DlcRelinkEquipRecord equip in state.Equips)
        {
            bool raised = false;
            foreach (DlcRelinkEquipAttributeRecord attr in AllTraits(equip))
            {
                int max = DlcRelinkModule.GetMaxMainFactorLevel(attr.EquipTemplate, out _);
                if (max > 0 && attr.Level < max)
                {
                    attr.Level = max;
                    raised = true;
                }
            }
            if (raised)
            {
                DlcRelinkModule.RecalculateEquipAbility(equip);
                changed++;
            }
        }
        return changed;
    });

    // ---------------- names for the history page ----------------

    public static string? ItemName(int id) => DlcRelinkModule.ToolItems.TryGetValue(id, out DlcRelinkItemTable? row) ? Clean(row.Name, id) : null;

    public static string? EquipName(int id) => DlcRelinkModule.ToolEquips.ContainsKey(id) ? TemplateName(id) : null;

    public static string? StageName(int id) => DlcRelinkModule.ToolLevels.ContainsKey(id) ? LevelName(id) : null;

    // ---------------- helpers ----------------

    /// <summary>Runs a direct change on the Relink state and saves the player when something changed.</summary>
    static OfflinePlayerBuild.Outcome Run(long uid, string note, Func<PlayerDlcRelinkState, int> step) => OfflinePlayerBuild.Run(uid, note, session =>
    {
        int changed = step(DlcRelinkModule.ToolState(session.player));
        if (changed > 0)
            session.player.SaveChecked();
        return changed;
    });

    /// <summary>Runs a step that calls the game's own request handlers (they save what they change).</summary>
    static OfflinePlayerBuild.Outcome RunSession(long uid, string note, Func<Session, int> step) => OfflinePlayerBuild.Run(uid, note, step);

    static void Game(int code, string what)
    {
        if (code != 0)
            throw new EditRejected("not-allowed", $"The game refused {what} (code {code}).");
    }

    static DlcRelinkCharacterRecord CharacterOf(PlayerDlcRelinkState state, int characterId) =>
        state.Characters.GetValueOrDefault(characterId) ?? throw new EditRejected("bad-character", $"Character {characterId} is not a Relink character.");

    static (DlcRelinkCharacterRecord, DlcRelinkTalentTreeRecord, IReadOnlyList<DlcRelinkTalentGroupTable>) TreeOf(PlayerDlcRelinkState state, int characterId, int style)
    {
        DlcRelinkCharacterRecord ch = CharacterOf(state, characterId);
        DlcRelinkCharacterTable styleRow = DlcRelinkModule.ToolStyles(characterId).FirstOrDefault(s => s.StyleType == style)
            ?? throw new EditRejected("bad-style", $"Character {characterId} has no form {style}.");
        DlcRelinkModule.ToolEnsureTrees(ch);
        IReadOnlyList<DlcRelinkTalentGroupTable> nodes = DlcRelinkModule.ToolTreeNodes(styleRow.TreeId);
        if (nodes.Count == 0)
            throw new EditRejected("bad-style", $"Form {style} has no talent tree.");
        return (ch, ch.TalentTrees[style], nodes);
    }

    static DlcRelinkEquipRecord EquipOf(PlayerDlcRelinkState state, long equipUid) =>
        state.Equips.FirstOrDefault(e => e.Uid == equipUid) ?? throw new EditRejected("bad-equip", $"The player has no Relink gear #{equipUid}.");

    static List<DlcRelinkEquipRecord> EquipsOf(PlayerDlcRelinkState state, IReadOnlyList<long> uids)
    {
        if (uids.Count == 0)
            throw new EditRejected("missing", "Choose at least one piece of gear.");
        return uids.Distinct().Select(id => EquipOf(state, id)).ToList();
    }

    static IEnumerable<DlcRelinkEquipAttributeRecord> AllTraits(DlcRelinkEquipRecord equip) =>
        equip.MainFactors.Concat(equip.AttributeSlots.Values.SelectMany(slot => slot.Attributes));

    static Dictionary<long, (int Character, int Slot)> WornBy(PlayerDlcRelinkState state)
    {
        Dictionary<long, (int, int)> worn = new();
        foreach (DlcRelinkCharacterRecord ch in state.Characters.Values)
            foreach ((int slot, long equipUid) in ch.Equip)
                if (equipUid > 0)
                    worn.TryAdd(equipUid, (ch.CharacterId, slot));
        return worn;
    }

    static EquipRow EquipRowOf(DlcRelinkEquipRecord e, Dictionary<long, (int Character, int Slot)> worn, Dictionary<int, string> names)
    {
        DlcRelinkEquipTable? template = DlcRelinkModule.ToolEquips.GetValueOrDefault(e.TemplateId);
        int mainMax = DlcRelinkModule.GetMaxMainFactorLevel(e.TemplateId, out _);
        bool atMax = AllTraits(e).All(a => a.Level >= DlcRelinkModule.GetMaxMainFactorLevel(a.EquipTemplate, out _));
        (int character, int slot) = worn.GetValueOrDefault(e.Uid);
        return new EquipRow(e.Uid, e.TemplateId, TemplateName(e.TemplateId), template?.Type ?? 0, template?.Quality ?? 0, e.EquipAbility, e.IsLocked,
            e.IsDiscarded, character, character > 0 ? NameOf(names, character) : null, slot, e.MainFactors.FirstOrDefault()?.Level ?? 0, mainMax,
            e.AttributeSlots.Values.Sum(s => s.Attributes.Count), DlcRelinkModule.GetEquipMaxDeputySlotCount(e.TemplateId), atMax);
    }

    static IReadOnlyList<int> TraitLevels(DlcRelinkEquipTable? template) =>
        template?.MainFactorLevel?.Where(l => l > 0).Distinct().OrderBy(l => l).ToList() ?? [];

    static IEnumerable<int> LevelIdsOf(DlcRelinkChapterTable chapter) => chapter.LevelIds?.Where(id => id > 0) ?? [];

    static int ItemMax(DlcRelinkItemTable item) => item.MaxCount > 0 ? item.MaxCount : int.MaxValue;

    static int BagMax() => DlcRelinkModule.ConfigInt("EquipMaxNum", 0, 1000);

    static int ScoreMax() => DlcRelinkModule.ConfigInt("FinalRankingScoreUpperLimit", 0, int.MaxValue);

    static Dictionary<int, string> CharacterNames() =>
        PlayerEditor.Catalog("character").GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.First().Name);

    static string NameOf(Dictionary<int, string> names, int id) => names.GetValueOrDefault(id) ?? $"#{id}";

    static string StyleName(IReadOnlyList<DlcRelinkCharacterTable> styles, int style) =>
        styles.FirstOrDefault(s => s.StyleType == style) is { } row && !string.IsNullOrWhiteSpace(row.StyleName) ? row.StyleName.Trim() : $"#{style}";

    static string TemplateName(int templateId) =>
        DlcRelinkModule.ToolEquips.TryGetValue(templateId, out DlcRelinkEquipTable? row) ? Clean(row.Name, templateId) : $"#{templateId}";

    static string LevelName(int levelId) =>
        DlcRelinkModule.ToolLevels.TryGetValue(levelId, out DlcRelinkLevelTable? row) ? Clean(row.Name, levelId) : $"#{levelId}";

    static string TalentName(int talentId) => Clean(DlcRelinkModule.ToolTalent(talentId, 1)?.Name, talentId);

    /// <summary>A table name without the client's rich-text tags, or the id when there is none.</summary>
    static string Clean(string? name, int id)
    {
        string text = System.Text.RegularExpressions.Regex.Replace(name ?? "", "<[^>]+>", "").Trim();
        return text.Length > 0 ? text : $"#{id}";
    }
}
