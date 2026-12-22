using AscNet.Common.Database;
using AscNet.Common.Database.Transfer;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.fashion;
using AscNet.Table.V2.share.fuben;
using AscNet.Table.V2.share.item;
using MongoDB.Bson;

namespace AscNet.GameServer.Game;

/// <summary>
/// The database tool's bulk actions ("まとめて操作"): unlock or max out everything of one kind for a player who is not in
/// the game. Each action is one step on the player's session built from the shared cores (<see cref="PlayerBuild"/>,
/// <see cref="PartnerBuild"/>, <see cref="Cosmetics"/> through <see cref="OfflineGrants"/>, <see cref="StageClears"/>,
/// <see cref="AwarenessModule"/>), so it follows the same rules as the single edits and the in-game commands: only rows
/// the master tables hold and the client loads, titles the server cannot award are left out, nameplates go to the top
/// tier of their group, and skill levels stay within the cap (<see cref="PlayerBuild.SkillCap"/>).
/// The preview runs the very same step on a session that is never saved (<see cref="DryRun"/>), so what it lists is what
/// applying does. Every action only adds what is missing or raises what is below the top, so a second run changes nothing.
/// Applying journals the changed documents as one history group, which one undo takes back.
/// </summary>
public static class BulkActions
{
    /// <summary>One kind of change: how many, and the first few names.</summary>
    public sealed record Line(string Kind, int Count, IReadOnlyList<string> Samples);

    /// <summary>Something the action leaves out, and how many (for the page to explain).</summary>
    public sealed record Note(string Kind, int Count);

    public sealed record Report(string Action, int Changes, IReadOnlyList<Line> Lines, IReadOnlyList<Note> Notes);

    /// <summary>An action as the overview lists it; <paramref name="Blocked"/> says why it cannot run for this player.</summary>
    public sealed record Summary(string Action, string Group, int Changes, string? Blocked);

    public sealed record Applied(Report Report, int Documents);

    const int SampleCount = 6;

    sealed record Action(string Key, string Group, Func<Session, Report> Step);

    /// <summary>Looks the bulk "every look" action covers (furniture is counted and placed, so it stays a per-piece add).</summary>
    static readonly string[] LookKinds = ["fashion", "portrait", "medal", "nameplate", "title", "chatboard", "emoji"];

    static readonly Action[] Actions =
    [
        new("build.all", "build", BuildAll),
        new("characters.add", "characters", AddCharacters),
        new("characters.max", "characters", MaxCharacters),
        new("equipment.add", "equipment", AddEquipment),
        new("equipment.max", "equipment", MaxEquipment),
        new("cubs.add", "cubs", AddCubs),
        new("cubs.max", "cubs", MaxCubs),
        new("items.fill", "items", FillItems),
        new("looks.all", "looks", AllLooks),
        .. LookKinds.Select(kind => new Action("looks." + kind, "looks", session => Looks(session, kind))),
        new("looks.coating", "looks", Coatings),
        new("stages.all", "progress", ClearStages),
        new("awareness.clear", "progress", ClearAwareness),
    ];

    public static IReadOnlyList<string> Keys { get; } = Actions.Select(action => action.Key).ToArray();

    static Action Find(string key) => Actions.FirstOrDefault(action => action.Key == key)
        ?? throw new EditRejected("bad-action", $"'{key}' is not one of {string.Join(", ", Keys)}.");

    /// <summary>What the action would change, computed by running it on a session that is never saved.</summary>
    public static Report Preview(long uid, string key)
    {
        Action action = Find(key);
        using IDisposable dry = DryRun.Begin();
        return OfflinePlayerBuild.Read(uid, session => Execute(action, session));
    }

    /// <summary>Every action with the number of changes it would make now, for the bulk menu.</summary>
    public static IReadOnlyList<Summary> Overview(long uid)
    {
        List<Summary> summaries = [];
        using IDisposable dry = DryRun.Begin();
        foreach (Action action in Actions)
        {
            try
            {
                Report report = OfflinePlayerBuild.Read(uid, session => Execute(action, session));
                summaries.Add(new Summary(action.Key, action.Group, report.Changes, null));
            }
            catch (EditRejected ex) when (ex.Code != "no-player")
            {
                summaries.Add(new Summary(action.Key, action.Group, 0, ex.Code));
            }
        }
        return summaries;
    }

    /// <summary>Runs the action on the player's saved data, saves the documents it changed and journals them as one group.</summary>
    public static Applied Apply(long uid, string key)
    {
        Action action = Find(key);
        Report? report = null;
        OfflinePlayerBuild.Outcome outcome = OfflinePlayerBuild.Run(uid, $"player {uid}: bulk {key}", session =>
        {
            BsonDocument player = session.player.ToBsonDocument();
            BsonDocument character = session.character.ToBsonDocument();
            BsonDocument inventory = session.inventory.ToBsonDocument();
            BsonDocument stage = session.stage.ToBsonDocument();
            report = Execute(action, session);
            if (!session.inventory.ToBsonDocument().Equals(inventory)) session.inventory.SaveChecked();
            if (!session.character.ToBsonDocument().Equals(character)) session.character.SaveChecked();
            if (!session.player.ToBsonDocument().Equals(player)) session.player.SaveChecked();
            if (session.stage.Id != ObjectId.Empty && !session.stage.ToBsonDocument().Equals(stage)) session.stage.SaveChecked();
            return report.Changes;
        });
        return new Applied(report!, outcome.Documents);
    }

    static Report Execute(Action action, Session session)
    {
        try
        {
            return action.Step(session) with { Action = action.Key };
        }
        catch (CosmeticsException ex)
        {
            throw new EditRejected("not-allowed", ex.Message);
        }
    }

    static Report Done(List<Line> lines, List<Note>? notes = null)
    {
        lines.RemoveAll(line => line.Count == 0);
        return new Report("", lines.Sum(line => line.Count), lines, notes?.Where(note => note.Count > 0).ToList() ?? []);
    }

    static Line LineOf(string kind, IReadOnlyCollection<string> names) =>
        new(kind, names.Count, names.Distinct().Take(SampleCount).ToList());

    // ---- characters ----

    static Report AddCharacters(Session session)
    {
        HashSet<uint> owned = session.character.Characters.Select(character => character.Id).ToHashSet();
        PlayerBuild.AddMissingCharacters(session);
        List<string> added = session.character.Characters.Where(character => !owned.Contains(character.Id))
            .Select(character => CharacterEditor.CharacterName(character.Id)).ToList();
        return Done([LineOf("character.added", added)]);
    }

    static Report MaxCharacters(Session session)
    {
        Dictionary<long, BsonDocument> before = Snapshot(session.character.Characters, character => character.Id);
        MaxCharactersOn(session);
        return Done([LineOf("character.maxed", Changed(before, session.character.Characters, character => character.Id,
            character => CharacterEditor.CharacterName(character.Id)))]);
    }

    /// <summary>Level, breakthrough, grade, quality, trust and every skill to the top (skills to their cap).</summary>
    static void MaxCharactersOn(Session session)
    {
        List<int> newGatherIds = [];
        foreach (CharacterData character in session.character.Characters)
        {
            PlayerBuild.MaxProgress(session, character, newGatherIds);
            PlayerBuild.MaxSkills(session, character, editing: true);
        }
        EvolutionHeadPortraitModule.ReconcileOwnedCharacters(session);
    }

    // ---- equipment ----

    static Report AddEquipment(Session session)
    {
        List<EquipData> added = PlayerBuild.AddMissingEquips(session);
        return Done([LineOf("equip.added", added.Select(EquipBuild.NameOf).ToList())]);
    }

    static Report MaxEquipment(Session session)
    {
        Dictionary<long, BsonDocument> equips = Snapshot(session.character.Equips, equip => equip.Id);
        Dictionary<long, BsonDocument> characters = Snapshot(session.character.Characters, character => character.Id);
        if (session.character.Equips.Count > 0)
            PlayerBuild.MaxEquips(session, session.character.Equips.ToList(), out _, editing: true);
        return Done(
        [
            LineOf("equip.maxed", Changed(equips, session.character.Equips, equip => equip.Id, EquipBuild.NameOf)),
            // A resonance that raises a skill can take it past the cap; the base level is lowered to stay within it.
            LineOf("skill.capped", Changed(characters, session.character.Characters, character => character.Id,
                character => CharacterEditor.CharacterName(character.Id))),
        ]);
    }

    // ---- CUBs ----

    static Report AddCubs(Session session)
    {
        session.character.Partners ??= [];
        HashSet<int> owned = session.character.Partners.Select(partner => partner.TemplateId).ToHashSet();
        List<string> added = [];
        foreach (int templateId in PartnerBuild.AddableTemplates().Where(id => !owned.Contains(id)).Order())
        {
            PartnerBuild.Add(session, templateId);
            added.Add(PartnerBuild.Name(templateId));
        }
        PartnerModule.RefreshArchive(session.player, session.character);
        return Done([LineOf("cub.added", added)]);
    }

    static Report MaxCubs(Session session)
    {
        session.character.Partners ??= [];
        Dictionary<long, BsonDocument> before = Snapshot(session.character.Partners, partner => partner.Id);
        int incomplete = MaxCubsOn(session);
        return Done([LineOf("cub.maxed", Changed(before, session.character.Partners, partner => partner.Id,
            partner => PartnerBuild.Name(partner.TemplateId)))], [new Note("cub.incomplete", incomplete)]);
    }

    /// <summary>Maxes every CUB whose tables are complete; returns how many were left as they are.</summary>
    static int MaxCubsOn(Session session)
    {
        session.character.Partners ??= [];
        int incomplete = 0;
        foreach (PartnerData partner in session.character.Partners)
        {
            try
            {
                PartnerBuild.MaxOut(partner);
            }
            catch (PlayerBuildException)
            {
                incomplete++;
            }
        }
        PartnerModule.RefreshArchive(session.player, session.character);
        return incomplete;
    }

    // ---- items ----

    static readonly Lazy<Dictionary<int, string>> ItemNames = new(() => TableReaderV2.Parse<ItemTable>()
        .GroupBy(row => row.Id).ToDictionary(group => group.Key, group => Text(group.First().Name, group.Key)));

    static Report FillItems(Session session)
    {
        // A grant is not spending: keep the totals that spending events count from.
        Dictionary<string, long> spent = new(session.inventory.SpentTotals);
        PlayerBuild.ItemGrant grant = PlayerBuild.AddAllItems(session, 0, useMaxCount: true, neverLower: true);
        session.inventory.SpentTotals = spent;
        List<string> items = grant.Items.Select(item => item.Id).Distinct()
            .Select(id => ItemNames.Value.GetValueOrDefault(id) ?? "#" + id).ToList();
        return Done([LineOf("item.filled", items), new Line("coating.unlocked", grant.WeaponFashions.Count, [])]);
    }

    // ---- looks ----

    static Report Looks(Session session, string kind)
    {
        List<Line> lines = [];
        List<Note> notes = [];
        LooksOn(session, kind, lines, notes);
        return Done(lines, notes);
    }

    static void LooksOn(Session session, string kind, List<Line> lines, List<Note> notes)
    {
        HashSet<long> owned = OwnedLooks(session, kind);
        OfflineGrants.CosmeticOutcome outcome = OfflineGrants.UnlockOn(session, kind, all: true, 0, 0, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        List<string> names = OwnedLooks(session, kind).Where(id => !owned.Contains(id)).Order()
            .Select(id => LookName(kind, id)).ToList();
        // Granted also counts a timed entry made permanent; samples name the new ones.
        lines.Add(new Line("look." + kind, outcome.Granted, names.Distinct().Take(SampleCount).ToList()));
        notes.Add(new Note("look.unsupported." + kind, outcome.Skipped));
    }

    static HashSet<long> OwnedLooks(Session session, string kind)
    {
        Player player = session.player;
        Character character = session.character;
        IEnumerable<long> ids = kind switch
        {
            "medal" => player.UnlockedMedals.Select(row => (long)row.Id),
            "nameplate" => character.Nameplates.Select(row => (long)row.Id),
            "emoji" => character.ChatEmojis.Select(row => (long)row.Id),
            "title" => character.ScoreTitles?.Select(row => (long)row.Id) ?? [],
            "chatboard" => player.UnlockedChatBoards?.Select(row => (long)row.Id) ?? [],
            "portrait" => player.HeadPortraits.Select(row => (long)row.Id),
            _ => character.Fashions.Select(row => (long)row.Id),
        };
        return ids.ToHashSet();
    }

    static readonly Lazy<Dictionary<int, string>> FashionNames = new(() => TableReaderV2.Parse<FashionTable>()
        .GroupBy(row => row.Id).ToDictionary(group => group.Key, group => Text(group.First().Name, group.Key)));

    static string LookName(string kind, long id)
    {
        if (kind == "fashion")
            return FashionNames.Value.GetValueOrDefault((int)id) ?? "#" + id;
        return OfflineGrants.CosmeticCatalog(kind).FirstOrDefault(entry => entry.Id == id)?.Name ?? "#" + id;
    }

    static Report Coatings(Session session)
    {
        List<Line> lines = [];
        CoatingsOn(session, lines);
        return Done(lines);
    }

    static void CoatingsOn(Session session, List<Line> lines)
    {
        List<string> unlocked = [];
        foreach (int itemId in ItemNames.Value.Keys.Order())
        {
            if (PlayerBuild.UnlockWeaponCoating(session, itemId, grant: true, []) == true)
                unlocked.Add(ItemNames.Value[itemId]);
        }
        lines.Add(LineOf("look.coating", unlocked));
    }

    static Report AllLooks(Session session)
    {
        List<Line> lines = [];
        List<Note> notes = [];
        foreach (string kind in LookKinds)
            LooksOn(session, kind, lines, notes);
        CoatingsOn(session, lines);
        return Done(lines, notes);
    }

    // ---- progress ----

    static Report ClearStages(Session session)
    {
        Stage stage = session.stage;
        if (stage.Id == ObjectId.Empty)
            throw new EditRejected("no-game-data", "This player has not entered the game yet, so there are no stage records.");
        List<string> added = [], raised = [];
        foreach (StageTable row in StageClears.Ordinary.Value)
        {
            if (!stage.Stages.TryGetValue(row.StageId, out StageDatum? record))
            {
                StageClears.AddIfMissing(stage, row);
                added.Add(Text(row.Name, row.StageId));
                continue;
            }
            if (record.Passed && (record.StarsMark & StageClears.AllStars) == StageClears.AllStars)
                continue;
            // Keep the record's history; only the clear and the stars are raised.
            record.Passed = true;
            record.StarsMark |= StageClears.AllStars;
            record.PassTimesTotal = Math.Max(1, record.PassTimesTotal);
            raised.Add(Text(row.Name, row.StageId));
        }
        List<int> hidden = StageClears.GrantUnlockEvents(stage, StageClears.Ordinary.Value);
        return Done(
        [
            LineOf("stage.added", added),
            LineOf("stage.raised", raised),
            LineOf("stage.hidden", hidden.Select(id => StageClears.Find(id) is { } row ? Text(row.Name, id) : "#" + id).ToList()),
        ]);
    }

    static Report ClearAwareness(Session session)
    {
        AwarenessState state = session.player.Awareness ??= new();
        List<string> cleared = [];
        foreach (var chapter in AwarenessModule.ChapterRows)
        {
            if (state.Challenges.Any(challenge => challenge.ChapterId == chapter.Id && challenge.Count >= 1))
                continue;
            AwarenessModule.MarkCleared(session.player, chapter.Id);
            cleared.Add(Text(chapter.Name, chapter.Id));
        }
        return Done([LineOf("chapter.cleared", cleared)]);
    }

    // ---- everything ----

    /// <summary>
    /// Maxes every owned character, piece of equipment and CUB. Equipment goes first so the characters' skills are then
    /// raised to the cap that the maxed gear leaves (resonance bonuses counted).
    /// </summary>
    static Report BuildAll(Session session)
    {
        session.character.Partners ??= [];
        Dictionary<long, BsonDocument> characters = Snapshot(session.character.Characters, character => character.Id);
        Dictionary<long, BsonDocument> equips = Snapshot(session.character.Equips, equip => equip.Id);
        Dictionary<long, BsonDocument> partners = Snapshot(session.character.Partners, partner => partner.Id);
        if (session.character.Equips.Count > 0)
            PlayerBuild.MaxEquips(session, session.character.Equips.ToList(), out _, editing: true);
        int incomplete = MaxCubsOn(session);
        MaxCharactersOn(session);
        return Done(
        [
            LineOf("character.maxed", Changed(characters, session.character.Characters, character => character.Id,
                character => CharacterEditor.CharacterName(character.Id))),
            LineOf("equip.maxed", Changed(equips, session.character.Equips, equip => equip.Id, EquipBuild.NameOf)),
            LineOf("cub.maxed", Changed(partners, session.character.Partners, partner => partner.Id,
                partner => PartnerBuild.Name(partner.TemplateId))),
        ], [new Note("cub.incomplete", incomplete)]);
    }

    // ---- helpers ----

    static Dictionary<long, BsonDocument> Snapshot<T>(IEnumerable<T> rows, Func<T, long> key) =>
        rows.GroupBy(key).ToDictionary(group => group.Key, group => group.First().ToBsonDocument());

    /// <summary>Names of the rows that are new or differ from the snapshot.</summary>
    static List<string> Changed<T>(Dictionary<long, BsonDocument> before, IEnumerable<T> rows, Func<T, long> key, Func<T, string> name) =>
        rows.Where(row => !before.TryGetValue(key(row), out BsonDocument? old) || !old.Equals(row.ToBsonDocument()))
            .Select(name).ToList();

    static string Text(string? name, long id) => string.IsNullOrWhiteSpace(name) ? "#" + id : name.Trim();
}
