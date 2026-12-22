using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using AscNet.Common.Database;
using AscNet.Common.Database.Transfer;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AscNet.GameServer.Game;

/// <summary>
/// The database tool's editors for story, theatre, event and minigame modes. Each mode is described by the fields of its
/// saved state that a player can sensibly change (meta progress, scores, unlocks, counters, claim marks), with names from
/// the game's tables and the ranges the game uses. Run state (current runs, pending settlements, receipts, seeds) is never
/// exposed, so an edit cannot leave a half-finished run the server can't resume. Writes go through
/// <see cref="OfflinePlayerBuild.Run(long, string, Func{Session, int})"/>: one lock, journaled, undoable as a group.
/// Rewards and settlements are not replayed.
/// </summary>
public static class OfflineModes
{
    // ---------------- descriptions ----------------

    /// <summary>One editable part of a mode. <see cref="Path"/> is the C# property path from the mode's state.</summary>
    public sealed record FieldSpec(string Key, string Kind, string Path, long Min = 0, long Max = 0, string? Catalog = null,
        string? IdProp = null, FieldSpec[]? Sub = null)
    {
        public bool Numbered => Kind is "num";
    }

    /// <summary>A mode: the Player property holding its state, whether "start over" is offered, and its fields.</summary>
    public sealed record ModeSpec(string Key, string Property, bool Resettable, FieldSpec[] Fields);

    static FieldSpec Num(string key, string path, long max, long min = 0) => new(key, "num", path, min, max);
    static FieldSpec Flag(string key, string path) => new(key, "flag", path);
    static FieldSpec Ids(string key, string path, string? catalog, long min = 0, long max = 0) => new(key, "ids", path, min, max, catalog);
    static FieldSpec Map(string key, string path, string? catalog, long max) => new(key, "map", path, 0, max, catalog);
    static FieldSpec Records(string key, string path, string? catalog, string? idProp, params FieldSpec[] sub) => new(key, "records", path, 0, 0, catalog, idProp, sub);
    static FieldSpec Count(string key, string path) => new(key, "count", path);

    const long Big = 99_999_999;
    const long Huge = 999_999_999_999;

    static string Tsv(string path) => "tsv:table/share/" + path + ".tsv";
    static string StagesOf(string path, string column) => "stages:table/share/" + path + ".tsv:" + column;

    public static readonly IReadOnlyList<ModeSpec> Modes =
    [
        new("theatre", nameof(Player.Theatre), false, [
            Num("bestScore", "BestScore", Big),
            Num("favorCoin", "Data.FavorCoin", Big),
            Num("decorationCoin", "Data.DecorationCoin", Big),
            Ids("passChapters", "Data.PassChapterId", Tsv("theatre/TheatreChapter")),
        ]),
        new("theatre3", nameof(Player.Theatre3), false, [
            Num("bpExp", "Data.TotalBattlePassExp", Big),
            Ids("passChapters", "Data.PassChapterIds", Tsv("theatre3/Theatre3Chapter")),
            Ids("unlockDifficulties", "Data.UnlockDifficultyId", Tsv("theatre3/Theatre3Difficulty")),
        ]),
        new("theatre4", nameof(Player.Theatre4), false, [
            Num("bpExp", "Data.TotalBattlePassExp", Big),
            Num("techPoint", "Data.TechPoint", Big),
            Num("maxScore", "Data.MaxScore", Big),
            Ids("techs", "Data.Techs", Tsv("theatre4/Theatre4Tech")),
        ]),
        new("theatre5", nameof(Player.Theatre5), false, [
            Num("pvpWins", "PvpWinCount", Big),
            Num("pvpLosses", "PvpLoseCount", Big),
            Num("pvpDraws", "PvpDrawCount", Big),
            Num("pvpStreak", "PvpContinueWin", Big),
        ]),
        new("theatre6", nameof(Player.Theatre6), false, [
            Map("passStages", "PassStageRecords", Tsv("theatre6/Theatre6Stage"), 9999),
            Map("passDifficulties", "PassDiffRecords", Tsv("theatre6/Theatre6StageDifficulty"), 9999),
        ]),
        new("bianca_theatre", nameof(Player.BiancaTheatre), false, [
            Num("bestScore", "BestScore", Big),
            Num("completions", "CompletionCount", Big),
            Num("recruits", "TotalRecruitCount", Big),
            Num("totalExp", "Data.TotalExp", Big),
            Ids("passChapters", "Data.PassChapterIds", Tsv("biancatheatre/BiancaTheatreChapter")),
            Ids("unlockDifficulties", "Data.UnlockDifficultyId", Tsv("biancatheatre/BiancaTheatreDifficulty")),
        ]),
        new("trpg", nameof(Player.Trpg), false, [
            Num("endurance", "Endurance", -1),
            Count("targets", "Targets"),
            Ids("memoirs", "Memoirs", Tsv("trpg/TRPGMemoirStory")),
        ]),
        new("trpg_maze", nameof(Player.TrpgMaze), true, [
            Ids("finishedCards", "FinishedCards", Tsv("trpg/TRPGMazeCard")),
        ]),
        new("trpg_shop_boss", nameof(Player.TrpgShopBoss), false, [
            Num("bossLoseHp", "BossLoseHp", Huge),
            Num("bossChallenges", "BossChallengeCount", 999),
            Ids("bossPhaseRewards", "BossPhaseRewards", Tsv("trpg/boss/TRPGBossPhasesReward")),
            Count("shopBuys", "ShopBuys"),
        ]),
        new("cerberus_game", nameof(Player.CerberusGame), true, [
            Ids("storyPoints", "PassStoryPoints", Tsv("fuben/cerberusgame/CerberusGameStoryPoint")),
            Records("stages", "Stages", null, "StageId", Flag("passed", "Passed"), Num("stars", "StarMark", 7)),
        ]),
        new("maintainer_action", nameof(Player.MaintainerAction), false, [
            Num("usedActions", "UsedActionCount", 999),
            Num("extraActions", "ExtraActionCount", 999),
            Num("fightWins", "FightWinCount", 999),
            Num("boxes", "BoxCount", 999),
            Num("warehouseFinishes", "WarehouseFinishCount", 999),
            Flag("startBonus", "StartBonusClaimed"),
        ]),
        new("sky_tower", nameof(Player.SkyTower), false, [
            Num("level", "Level", 999),
            Num("gold", "Gold", Huge),
            Num("lvUpItem", "CharacterLvUpItem", Huge),
            Num("speedUpItem", "SpeedUpItem", Huge),
            Num("speedUpToday", "SpeedUpDailyUsedCount", 999),
        ]),
        new("reform", nameof(Player.Reform), true, [
            Records("stages", "Stages", Tsv("fuben/reform/ReformStage"), "StageId", Flag("passed", "Passed"), Num("wishQuality", "MaxWishQuality", 10)),
        ]),
        new("pacman2", nameof(Player.PacMan2), true, [
            Records("stages", "Records", Tsv("miniactivity/pacman2/PacMan2Stage"), "StageId", Num("highScore", "HighestScore", Big)),
        ]),
        new("anniversary_preheating", nameof(Player.AnniversaryPreHeating), true, [
            Records("groups", "Groups", Tsv("miniactivity/anniversarypreheating/AnniversaryPreHeatingGroup"), "GroupId",
                Flag("rewardReceived", "RewardReceived"),
                Ids("readContents", "ReadContentIds", Tsv("miniactivity/anniversarypreheating/AnniversaryPreHeatingContent"))),
        ]),
        new("course", nameof(Player.Course), true, [
            Num("lessonPoint", "MaxTotalLessonPoint", Big),
            Records("stages", "Stages", StagesOf("fuben/course/CourseStage", "StageId"), "Id", Num("stars", "StarsFlag", 7)),
            Ids("rewards", "RewardIds", Tsv("fuben/course/CourseReward")),
        ]),
        new("trial", nameof(Player.Trial), true, [
            Ids("finished", "FinishedTrials", Tsv("fuben/trial/TrialChallenge")),
            Ids("claimed", "ClaimedTrials", Tsv("fuben/trial/TrialChallenge")),
            Ids("claimedTypes", "ClaimedTypes", Tsv("fuben/trial/TrialTypeReward")),
        ]),
        new("explore", nameof(Player.Explore), true, [
            Records("chapters", "", Tsv("fuben/explore/ExploreChapter"), "Id",
                Num("rewardStatus", "RewardStatus", 2),
                Ids("finishedNodes", "FinishNodes", Tsv("fuben/explore/ExploreNode"))),
        ]),
        new("assign", nameof(Player.Assign), true, [
            Records("chapters", "Chapters", Tsv("fuben/assign/AssignChapter"), "ChapterId", Flag("rewardClaimed", "IsGetReward")),
            Records("groups", "Groups", Tsv("fuben/assign/AssignGroup"), "GroupId", Num("clears", "Count", 999), Flag("perfect", "IsPerfect")),
        ]),
        new("bfrt", nameof(Player.Bfrt), true, [
            Records("groups", "Groups", Tsv("fuben/bfrt/BfrtGroup"), "Id", Num("clears", "Count", 999), Flag("rewardClaimed", "IsRecvReward")),
            Num("courseStars", "CourseRewardStar", 9999),
            Ids("courseRewards", "ClaimedCourseRewards", Tsv("fuben/bfrt/BfrtCourseReward")),
        ]),
        new("punishaar", nameof(Player.Punishaar), false, [
            Ids("passedStages", "PassedStageIds", Tsv("punishaar/PunishaarStageGroup")),
            Map("challenges", "StageChallengeCounts", Tsv("punishaar/PunishaarStageGroup"), 9999),
            Map("bestRounds", "BestRounds", Tsv("punishaar/PunishaarStageGroup"), 9999),
            Map("bestNodes", "BestWonNodeCounts", Tsv("punishaar/PunishaarStageGroup"), 9999),
        ]),
        new("fang_kuai", nameof(Player.FangKuai), true, [
            Ids("finishedStages", "FinishedStageIds", Tsv("miniactivity/fangkuai/FangKuaiStage")),
            Map("scores", "TotalScoresByStage", Tsv("miniactivity/fangkuai/FangKuaiStage"), Huge),
        ]),
        new("hit_mouse", nameof(Player.HitMouse), true, [
            Map("scores", "LevelScores", Tsv("miniactivity/hitmouse/HitMouseStage"), Big),
            Ids("claimedRewards", "ClaimedRewardIndices", null, 0, 99),
        ]),
        new("mine_sweeping", nameof(Player.MineSweeping), true, [
            Map("challenges", "ChallengeCounts", null, 999),
            Records("stages", "Stages", null, null, Num("status", "Status", 3), Num("failed", "FailedCounts", 99)),
        ]),
        new("same_color_game", nameof(Player.SameColorGame), false, [
            Num("totalScore", "TotalScore", Huge),
            Records("bosses", "BossRecords", Tsv("samecolorgame/SameColorGameBoss"), "BossId",
                Num("maxPoint", "MaxPoint", Huge), Num("maxCombo", "MaxCombo", 99999)),
        ]),
        new("dye_merge", nameof(Player.DyeMerge), true, [
            Ids("completedStages", "CompletedStageIds", Tsv("miniactivity/dyemerge/DyeMergeStage")),
        ]),
        new("version47_envelope", nameof(Player.Envelope), false, [
            Ids("openedCharacters", "OpenedCharacterIds", Tsv("miniactivity/envelope/EnvelopeCharacter")),
            Ids("watchedCharacters", "AvgWatchedCharacterIds", Tsv("miniactivity/envelope/EnvelopeCharacter")),
        ]),
        new("version47_pbr", nameof(Player.Pbr), false, [
            Ids("metaNodes", "MetaProgressionUnlockNodes", Tsv("pbr/PBRMetaProgression")),
        ]),
        new("version47_concert_preheating", nameof(Player.ConcertPreHeating), true, [
            Ids("completedStages", "CompletedStageIds", Tsv("miniactivity/musicgame/concertpreheating/ConcertPreHeatingStage")),
        ]),
        new("bounty_challenge", nameof(Player.BountyChallenge), true, [
            Records("monsters", "Monsters", Tsv("fuben/bountychallenge/BountyChallengeMonster"), null,
                Ids("passedDifficulties", "PassedDifficulties", null, 1, 20), Num("bestTime", "BestTimeCost", Big)),
        ]),
    ];

    static readonly Dictionary<string, ModeSpec> ByKey = Modes.ToDictionary(m => m.Key);

    public static bool Has(string key) => ByKey.ContainsKey(key);

    // ---------------- views ----------------

    public sealed record Choice(long Id, string Name);

    public sealed record FieldView(string Key, string Kind, long Min, long Max, object? Value, IReadOnlyList<Choice>? Choices,
        bool CanAdd, IReadOnlyList<FieldView>? Sub);

    public sealed record ModeView(string Key, bool Stored, bool Resettable, IReadOnlyList<FieldView> Fields);

    public sealed record Entry(string Id, string? Name, IReadOnlyDictionary<string, object?> Values);

    public static ModeView Read(long uid, string key)
    {
        ModeSpec mode = Spec(key);
        return OfflinePlayerBuild.Read(uid, session =>
        {
            object? state = Root(session.player, mode);
            bool stored = StoredRaw(session.player, mode) && state is not null;
            return new ModeView(mode.Key, stored, mode.Resettable, mode.Fields.Select(f => View(f, state, true)).ToList());
        });
    }

    static FieldView View(FieldSpec f, object? container, bool withChoices)
    {
        object? value = container is null ? null : Get(container, f.Path);
        IReadOnlyList<Choice>? choices = withChoices && f.Catalog is not null ? Catalog(f.Catalog) : null;
        Dictionary<long, string>? names = choices?.ToDictionary(c => c.Id, c => c.Name);
        long max = f.Max == -1 ? DynamicMax(f) : f.Max;
        object? shown = f.Kind switch
        {
            "num" => value is null ? 0L : Convert.ToInt64(value),
            "flag" => value is bool b && b,
            "count" => value is ICollection c ? c.Count : 0,
            "ids" => value is IEnumerable e ? e.Cast<object>().Select(Convert.ToInt64).Order().ToList() : new List<long>(),
            "map" => value is IDictionary d ? d.Keys.Cast<object>().Select(k => new Entry(k.ToString()!, NameOf(names, k), new Dictionary<string, object?>
                { ["value"] = Convert.ToInt64(d[k]) })).OrderBy(x => long.TryParse(x.Id, out long n) ? n : long.MaxValue).ToList() : new List<Entry>(),
            "records" => RecordEntries(f, value, names),
            _ => null,
        };
        IReadOnlyList<FieldView>? sub = f.Sub?.Select(s => View(s, null, true) with { Value = null }).ToList();
        bool canAdd = f.Kind is "map" or "records" ? choices is not null : f.Kind == "ids";
        return new FieldView(f.Key, f.Kind, f.Min, max, shown, f.Kind is "ids" or "map" or "records" ? choices : null, canAdd, sub);
    }

    static List<Entry> RecordEntries(FieldSpec f, object? value, Dictionary<long, string>? names)
    {
        List<Entry> entries = [];
        if (value is IDictionary dict)
        {
            foreach (object k in dict.Keys)
                entries.Add(new Entry(k.ToString()!, NameOf(names, k), SubValues(f, dict[k]!)));
        }
        else if (value is IEnumerable list)
        {
            int index = 0;
            foreach (object item in list)
            {
                string id = f.IdProp is null ? index.ToString() : Convert.ToInt64(Get(item, f.IdProp)).ToString();
                entries.Add(new Entry(id, NameOf(names, id), SubValues(f, item)));
                index++;
            }
        }
        return entries.OrderBy(x => long.TryParse(x.Id, out long n) ? n : long.MaxValue).ToList();
    }

    static Dictionary<string, object?> SubValues(FieldSpec f, object item)
    {
        Dictionary<string, object?> values = new();
        foreach (FieldSpec s in f.Sub ?? [])
        {
            object? v = Get(item, s.Path);
            values[s.Key] = s.Kind switch
            {
                "num" => v is null ? 0L : Convert.ToInt64(v),
                "flag" => v is bool b && b,
                "ids" => v is IEnumerable e ? e.Cast<object>().Select(Convert.ToInt64).Order().ToList() : new List<long>(),
                _ => null,
            };
        }
        return values;
    }

    static string? NameOf(Dictionary<long, string>? names, object key) =>
        names is not null && long.TryParse(key.ToString(), out long id) && names.TryGetValue(id, out string? n) ? n : null;

    static long DynamicMax(FieldSpec f) => f.Key switch
    {
        "endurance" => TrpgEnduranceMax(),
        _ => Big,
    };

    static long TrpgEnduranceMax()
    {
        try { return TrpgExplore.MaxEndurance; } catch { return 999; }
    }

    // ---------------- writes ----------------

    /// <summary>What a write did: documents changed.</summary>
    public sealed record Result(int Changed, int Documents);

    /// <summary>Sets a number, flag or id set (the whole set) of a mode.</summary>
    public static Result Set(long uid, string key, string field, BsonValue value)
    {
        ModeSpec mode = Spec(key);
        FieldSpec f = Field(mode, field);
        return Write(uid, mode, $"player {uid}: mode {key} {field}", state => Assign(f, state, value));
    }

    /// <summary>Adds or changes one entry of a map or record list (by id), or removes it.</summary>
    public static Result SetEntry(long uid, string key, string field, string id, BsonDocument? values, bool remove)
    {
        ModeSpec mode = Spec(key);
        FieldSpec f = Field(mode, field);
        if (f.Kind is not ("map" or "records"))
            throw new EditRejected("bad-field", $"'{field}' has no entries.");
        string note = $"player {uid}: mode {key} {field} {id}" + (remove ? " removed" : "");
        return Write(uid, mode, note, state => ChangeEntry(f, state, id, values, remove));
    }

    /// <summary>Starts the mode over: its state becomes what a player who never played has.</summary>
    public static Result Reset(long uid, string key)
    {
        ModeSpec mode = Spec(key);
        if (!mode.Resettable)
            throw new EditRejected("not-allowed", $"'{key}' keeps run and reward records, so it cannot be started over here.");
        return Write(uid, mode, $"player {uid}: mode {key} reset", null, reset: true);
    }

    static Result Write(long uid, ModeSpec mode, string note, Action<object>? change, bool reset = false)
    {
        OfflinePlayerBuild.Outcome outcome = OfflinePlayerBuild.Run(uid, note, session =>
        {
            Player player = session.player;
            PropertyInfo prop = typeof(Player).GetProperty(mode.Property)!;
            if (reset)
            {
                bool nullable = new NullabilityInfoContext().Create(prop).WriteState == NullabilityState.Nullable;
                prop.SetValue(player, nullable ? null : Activator.CreateInstance(prop.PropertyType));
            }
            else
            {
                object state = prop.GetValue(player) ?? Activator.CreateInstance(prop.PropertyType)!;
                prop.SetValue(player, state);
                change!(state);
            }
            player.SaveChecked();
            return 1;
        });
        return new Result(outcome.Documents > 0 ? 1 : 0, outcome.Documents);
    }

    static void Assign(FieldSpec f, object state, BsonValue value)
    {
        switch (f.Kind)
        {
            case "num":
                SetNumber(state, f.Path, Number(value, f.Min, f.Max == -1 ? DynamicMax(f) : f.Max));
                break;
            case "flag":
                if (!value.IsBoolean) throw new EditRejected("bad-value", "A yes or no is needed.");
                Set(state, f.Path, value.AsBoolean);
                break;
            case "ids":
                SetIds(state, f, value);
                break;
            default:
                throw new EditRejected("bad-field", $"'{f.Key}' cannot be set as a whole.");
        }
    }

    static void SetIds(object container, FieldSpec f, BsonValue value)
    {
        if (!value.IsBsonArray) throw new EditRejected("bad-value", "A list of ids is needed.");
        List<long> ids = value.AsBsonArray.Select(v => v.IsNumeric ? v.ToInt64() : throw new EditRejected("bad-value", "Ids are numbers.")).Distinct().ToList();
        HashSet<long>? known = f.Catalog is null ? null : Catalog(f.Catalog).Select(c => c.Id).ToHashSet();
        foreach (long id in ids)
        {
            if (known is not null ? !known.Contains(id) : id < f.Min || id > f.Max)
                throw new EditRejected("bad-id", $"{id} is not one of this list's ids.");
        }
        object list = Get(container, f.Path) ?? throw new EditRejected("bad-field", $"'{f.Key}' is missing.");
        Type element = ElementType(list.GetType());
        MethodInfo clear = list.GetType().GetMethod("Clear")!;
        MethodInfo add = list.GetType().GetMethod("Add")!;
        clear.Invoke(list, null);
        foreach (long id in ids.Order())
            add.Invoke(list, [Convert.ChangeType(id, element)]);
    }

    static void ChangeEntry(FieldSpec f, object state, string id, BsonDocument? values, bool remove)
    {
        object container = f.Path.Length == 0 ? state : Get(state, f.Path) ?? throw new EditRejected("bad-field", $"'{f.Key}' is missing.");
        HashSet<long>? known = f.Catalog is null ? null : Catalog(f.Catalog).Select(c => c.Id).ToHashSet();
        if (container is IDictionary dict)
        {
            Type[] args = dict.GetType().GetGenericArguments();
            object k = args[0] == typeof(string) ? id : Convert.ChangeType(ParseId(id), args[0]);
            bool exists = dict.Contains(k);
            if (remove)
            {
                if (!exists) throw new EditRejected("not-found", $"There is no entry {id}.");
                dict.Remove(k);
                return;
            }
            if (!exists && (known is null || !known.Contains(ParseId(id))))
                throw new EditRejected(known is null ? "no-add" : "bad-id", $"{id} cannot be added here.");
            if (f.Kind == "map")
            {
                long v = Number(values?.GetValue("value", BsonNull.Value) ?? BsonNull.Value, 0, f.Max);
                dict[k] = Convert.ChangeType(v, args[1]);
            }
            else
            {
                object item = exists ? dict[k]! : Activator.CreateInstance(args[1])!;
                ApplySub(f, item, values);
                dict[k] = item;
            }
            return;
        }
        if (container is IList list && f.Kind == "records")
        {
            object? found = null;
            int index = -1;
            for (int i = 0; i < list.Count; i++)
            {
                string itemId = f.IdProp is null ? i.ToString() : Convert.ToInt64(Get(list[i]!, f.IdProp)).ToString();
                if (itemId == id) { found = list[i]; index = i; break; }
            }
            if (remove)
            {
                if (found is null) throw new EditRejected("not-found", $"There is no entry {id}.");
                list.RemoveAt(index);
                return;
            }
            if (found is null)
            {
                if (f.IdProp is null || known is null || !known.Contains(ParseId(id)))
                    throw new EditRejected(known is null ? "no-add" : "bad-id", $"{id} cannot be added here.");
                found = Activator.CreateInstance(ElementType(list.GetType()))!;
                SetNumber(found, f.IdProp, ParseId(id));
                list.Add(found);
            }
            ApplySub(f, found, values);
            return;
        }
        throw new EditRejected("bad-field", $"'{f.Key}' has no entries.");
    }

    static void ApplySub(FieldSpec f, object item, BsonDocument? values)
    {
        if (values is null) return;
        foreach (BsonElement e in values)
        {
            FieldSpec s = (f.Sub ?? []).FirstOrDefault(x => x.Key == e.Name) ?? throw new EditRejected("bad-field", $"'{e.Name}' is not part of this entry.");
            if (s.Kind == "ids") SetIds(item, s, e.Value);
            else Assign(s, item, e.Value);
        }
    }

    static long ParseId(string id) => long.TryParse(id, out long n) ? n : throw new EditRejected("bad-id", $"'{id}' is not an id.");

    static long Number(BsonValue value, long min, long max)
    {
        if (!value.IsNumeric) throw new EditRejected("bad-number", "A number is needed.");
        long n = value.ToInt64();
        if (value.IsDouble && Math.Abs(value.AsDouble - n) > 0) throw new EditRejected("bad-number", "A whole number is needed.");
        if (n < min || n > max) throw new EditRejected("bad-number", $"The number is {min}-{max}.");
        return n;
    }

    // ---------------- reflection helpers ----------------

    static ModeSpec Spec(string key) => ByKey.TryGetValue(key, out ModeSpec? m) ? m : throw new EditRejected("bad-mode", $"'{key}' has no editor.");

    static FieldSpec Field(ModeSpec mode, string field) =>
        mode.Fields.FirstOrDefault(f => f.Key == field && f.Kind != "count") ?? throw new EditRejected("bad-field", $"'{field}' is not part of {mode.Key}.");

    static object? Root(Player player, ModeSpec mode) => typeof(Player).GetProperty(mode.Property)!.GetValue(player);

    static bool StoredRaw(Player player, ModeSpec mode)
    {
        string? element = typeof(Player).GetProperty(mode.Property)!.GetCustomAttribute<MongoDB.Bson.Serialization.Attributes.BsonElementAttribute>()?.ElementName;
        if (element is null) return true;
        BsonDocument? raw = AscNet.Common.Common.db.GetCollection<BsonDocument>("players").Find(new BsonDocument("_id", player.Id)).FirstOrDefault();
        return raw is not null && raw.TryGetValue(element, out BsonValue v) && (v.IsBsonDocument || v.IsBsonArray);
    }

    static object? Get(object obj, string path)
    {
        if (path.Length == 0) return obj;
        object? current = obj;
        foreach (string part in path.Split('.'))
        {
            if (current is null) return null;
            PropertyInfo prop = current.GetType().GetProperty(part) ?? throw new InvalidOperationException($"{current.GetType().Name}.{part} does not exist");
            current = prop.GetValue(current);
        }
        return current;
    }

    static void Set(object obj, string path, object value)
    {
        string[] parts = path.Split('.');
        object owner = parts.Length == 1 ? obj : Get(obj, string.Join('.', parts[..^1])) ?? throw new EditRejected("bad-field", $"'{path}' is missing.");
        PropertyInfo prop = owner.GetType().GetProperty(parts[^1])!;
        prop.SetValue(owner, value);
    }

    static void SetNumber(object obj, string path, long value)
    {
        string[] parts = path.Split('.');
        object owner = parts.Length == 1 ? obj : Get(obj, string.Join('.', parts[..^1])) ?? throw new EditRejected("bad-field", $"'{path}' is missing.");
        PropertyInfo prop = owner.GetType().GetProperty(parts[^1])!;
        Type type = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
        prop.SetValue(owner, Convert.ChangeType(value, type));
    }

    static Type ElementType(Type collection)
    {
        Type? generic = collection.IsGenericType ? collection : collection.GetInterfaces().FirstOrDefault(i => i.IsGenericType);
        return generic!.GetGenericArguments()[0];
    }

    // ---------------- table names ----------------

    static readonly ConcurrentDictionary<string, IReadOnlyList<Choice>> Catalogs = new();
    static readonly string[] NameColumns = ["Name", "ChapterName", "StageName", "NodeName", "CharacterName", "GroupName", "Title"];

    /// <summary>
    /// Ids and names from a table: "tsv:&lt;file&gt;" uses its first column and its name column (or, without one, the name of
    /// the stage it points at); "stages:&lt;file&gt;:&lt;column&gt;" lists the stage ids of a column, named from Stage.tsv.
    /// </summary>
    public static IReadOnlyList<Choice> Catalog(string spec) => Catalogs.GetOrAdd(spec, s =>
    {
        try
        {
            string[] parts = s.Split(':');
            if (parts[0] == "stages")
            {
                Dictionary<long, string> stageNames = StageNames();
                var (header, rows) = ReadTsv(parts[1]);
                List<int> columns = header.Select((h, i) => (h, i)).Where(x => x.h == parts[2] || x.h.StartsWith(parts[2] + "[")).Select(x => x.i).ToList();
                return rows.SelectMany(r => columns.Select(c => c < r.Length ? r[c] : ""))
                    .Select(v => long.TryParse(v, out long n) ? n : 0).Where(n => n > 0).Distinct().Order()
                    .Select(n => new Choice(n, stageNames.GetValueOrDefault(n, "#" + n))).ToList();
            }
            var (head, data) = ReadTsv(parts[1]);
            int name = Array.FindIndex(head, h => NameColumns.Contains(h));
            int stage = Array.FindIndex(head, h => h is "BaseStage" or "StageId");
            Dictionary<long, string>? stages = name < 0 && stage > 0 ? StageNames() : null;
            return data.Select(r => (Id: long.TryParse(r[0], out long n) ? n : 0, Row: r)).Where(x => x.Id > 0)
                .GroupBy(x => x.Id).Select(g => g.First())
                .Select(x => new Choice(x.Id,
                    name >= 0 && name < x.Row.Length && Plain(x.Row[name]).Length > 0 ? Plain(x.Row[name])
                    : stages is not null && stage < x.Row.Length && long.TryParse(x.Row[stage], out long st) && stages.TryGetValue(st, out string? sn) ? sn
                    : "#" + x.Id))
                .OrderBy(c => c.Id).ToList();
        }
        catch (Exception)
        {
            return [];
        }
    });

    /// <summary>A table name without the game's rich-text tags (&lt;color=…&gt;, &lt;size=…&gt;) and line breaks.</summary>
    static string Plain(string text) =>
        System.Text.RegularExpressions.Regex.Replace(System.Text.RegularExpressions.Regex.Replace(text, "<[^>]*>", ""), @"\s+|\\n", " ").Trim();

    static Dictionary<long, string>? stageNames;
    static Dictionary<long, string> StageNames()
    {
        if (stageNames is not null) return stageNames;
        var (head, rows) = ReadTsv("table/share/fuben/Stage.tsv");
        int name = Array.IndexOf(head, "Name");
        Dictionary<long, string> names = new();
        foreach (string[] r in rows)
            if (long.TryParse(r[0], out long id) && name >= 0 && name < r.Length && Plain(r[name]).Length > 0)
                names.TryAdd(id, Plain(r[name]));
        return stageNames = names;
    }

    static (string[] Header, List<string[]> Rows) ReadTsv(string relative)
    {
        string path = JsonSnapshot.ResolvePath(relative);
        string[] lines = File.ReadAllLines(path);
        string[] header = lines[0].Split('\t');
        return (header, lines.Skip(1).Where(l => l.Length > 0).Select(l => l.Split('\t')).ToList());
    }
}
