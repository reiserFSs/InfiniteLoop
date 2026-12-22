using AscNet.Common.Database;
using AscNet.Common.Database.Transfer;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.fuben.awareness;
using AscNet.Table.V2.share.fuben.bossinshot;
using AscNet.Table.V2.share.fuben.stronghold;
using AscNet.Table.V2.share.fuben.transfinite;
using AscNet.Table.V2.share.fuben.transfinitetower;

namespace AscNet.GameServer.Game;

/// <summary>
/// The database tool's editors for Border Pact (awareness guard chapters), Norman Revival Plan (Stronghold), Clash
/// Reflection (Transfinite), Overclock Simulation (Transfinite Tower) and Boss Inshot. Where the game has a request for
/// a step (garrison, stage and group resets, rollback) the step runs that request on a session that is never connected,
/// so the game's own rules decide; the few direct writes keep to values the game itself stores. Reads change nothing.
/// Settlements, rankings and rewards are never replayed from here.
/// </summary>
public static class OfflineContentModes
{
    // ---------------- views ----------------

    public sealed record Named(int Id, string Name);

    public sealed record AwarenessStage(int Id, bool Done);

    public sealed record AwarenessChapter(int Id, int No, string Name, int Site, IReadOnlyList<AwarenessStage> Stages, int Clears,
        bool Cleared, long Garrison, string? GarrisonName);

    public sealed record AwarenessView(IReadOnlyList<AwarenessChapter> Chapters, IReadOnlyList<Named> Characters);

    public sealed record StrongholdGroup(int Id, string Order, string Name, int Stages, IReadOnlyList<int> Finished);

    public sealed record StrongholdView(bool Started, int ActivityId, int LevelId, string? LevelName, int CurDay, int Endurance,
        int EnduranceMax, int Electric, int ElectricMax, int MineralLeft, int TotalMineral, IReadOnlyList<int> StayDays,
        IReadOnlyList<StrongholdGroup> Groups);

    public sealed record TransfiniteBest(int GroupId, string Name, int Seconds);

    public sealed record TransfiniteView(bool Stored, bool Open, int ActivityId, string? RegionName, int CircleId, int? GroupId,
        string? GroupName, int Progress, int Floors, int MaxProgress, int ClaimedRewards, IReadOnlyList<TransfiniteBest> Best);

    public sealed record TowerChapter(int Id, string Name, int Floors, int MaxPassed, int BestOrder, int BestTime, bool InRun,
        int RunProgress, int RollbackOrder, bool CanRollback, int LastRecords);

    public sealed record TowerView(bool Open, int ActivityId, IReadOnlyList<TowerChapter> Chapters);

    public sealed record InshotBoss(int Id, string Name, IReadOnlyList<int> Difficulties);

    public sealed record InshotView(bool Stored, int ActivityId, string? Name, bool PassTeach, int PassedStages, int Characters,
        int Towers, IReadOnlyList<InshotBoss> Bosses);

    public sealed record ModesView(AwarenessView Awareness, StrongholdView Stronghold, TransfiniteView Transfinite, TowerView Tower,
        InshotView Inshot);

    // ---------------- reading ----------------

    public static ModesView Read(long uid) => OfflinePlayerBuild.Read(uid, session => new ModesView(
        ReadAwareness(session), ReadStronghold(session.player), ReadTransfinite(session.player), ReadTower(session.player),
        ReadInshot(session.player)));

    static Dictionary<int, string> CharacterNames() =>
        PlayerEditor.Catalog("character").GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.First().Name);

    static AwarenessView ReadAwareness(Session session)
    {
        AwarenessState state = session.player.Awareness ?? new();
        Dictionary<int, string> names = CharacterNames();
        string Name(long id) => names.GetValueOrDefault((int)id) ?? $"#{id}";
        List<AwarenessChapter> chapters = AwarenessModule.ChapterRows.Select(row =>
        {
            AwarenessChallengeState? challenge = state.Challenges.FirstOrDefault(x => x.ChapterId == row.Id);
            AwarenessChapterState? chapter = state.Chapters.FirstOrDefault(x => x.ChapterId == row.Id);
            bool cleared = chapter is not null || challenge?.Count > 0;
            long garrison = chapter?.CharacterId ?? 0;
            return new AwarenessChapter(row.Id, row.ChapterNo, string.IsNullOrWhiteSpace(row.Name) ? $"#{row.Id}" : row.Name.Trim(), row.Site,
                row.StageId.Where(id => id > 0).Select(id => new AwarenessStage(id, challenge?.FinishStageIds.Contains(id) == true)).ToList(),
                challenge?.Count ?? 0, cleared, garrison, garrison > 0 ? Name(garrison) : null);
        }).ToList();
        List<Named> owned = session.character.Characters.OrderBy(c => c.Id).Select(c => new Named((int)c.Id, Name(c.Id))).ToList();
        return new AwarenessView(chapters, owned);
    }

    static (int Endurance, int Electric) StrongholdCaps(StrongholdLevelTable? level)
    {
        if (level is null)
            return (0, 0);
        int index = level.Id - 1;
        int endurance = level.InitEndurance + TableReaderV2.Parse<StrongholdEnduranceTable>().Sum(row => row.Endurance.ElementAtOrDefault(index));
        int electric = level.InitElectricEnergy + TableReaderV2.Parse<StrongholdElectricTable>().Sum(row => row.ElectricEnerge.ElementAtOrDefault(index));
        return (endurance, electric);
    }

    static StrongholdView ReadStronghold(Player player)
    {
        StrongholdState state = player.Stronghold ?? new();
        StrongholdLevelTable? level = TableReaderV2.Parse<StrongholdLevelTable>().FirstOrDefault(row => row.Id == state.LevelId);
        (int enduranceMax, int electricMax) = StrongholdCaps(level);
        Dictionary<int, StrongholdGroupTable> groups = TableReaderV2.Parse<StrongholdGroupTable>().GroupBy(g => g.Id).ToDictionary(g => g.Key, g => g.First());
        List<StrongholdGroup> rows = (state.GroupStageDatas ?? []).Select(data =>
        {
            StrongholdGroupTable? row = groups.GetValueOrDefault(data.Id);
            List<int> finished = state.GroupInfos?.FirstOrDefault(g => g.Id == data.Id)?.FinishStageIds.ToList() ?? [];
            return new StrongholdGroup(data.Id, row?.Order ?? "", string.IsNullOrWhiteSpace(row?.Name) ? $"#{data.Id}" : row!.Name.Trim(),
                data.StageIds.Count, finished);
        }).OrderBy(g => g.Order, StringComparer.Ordinal).ThenBy(g => g.Id).ToList();
        return new StrongholdView(state.ActivityId > 0 && state.LevelId > 0, state.ActivityId, state.LevelId, level?.Name, state.CurDay,
            state.Endurance, Math.Max(enduranceMax, state.Endurance), state.ElectricEnergy, Math.Max(electricMax, state.ElectricEnergy),
            state.MineralLeft, state.TotalMineral, state.StayDays?.ToList() ?? [], rows);
    }

    static TransfiniteView ReadTransfinite(Player player)
    {
        TransfiniteState? state = player.Transfinite;
        if (state is null)
            return new TransfiniteView(false, false, 0, null, 0, null, null, 0, 0, 0, 0, []);
        Dictionary<int, TransfiniteStageGroupTable> groups = TableReaderV2.Parse<TransfiniteStageGroupTable>()
            .GroupBy(g => g.StageGroupId).ToDictionary(g => g.Key, g => g.First());
        string GroupName(int id) => groups.TryGetValue(id, out TransfiniteStageGroupTable? row) && !string.IsNullOrWhiteSpace(row.Name) ? row.Name.Trim() : $"#{id}";
        string? region = TableReaderV2.Parse<TransfiniteRegionTable>().FirstOrDefault(r => r.RegionId == state.RegionId)?.RegionName;
        TransfiniteBattleState? battle = state.BattleInfo;
        int floors = battle is not null && groups.TryGetValue(battle.StageGroupId, out TransfiniteStageGroupTable? current) ? current.StageId.Count(id => id > 0) : 0;
        return new TransfiniteView(true, TransfiniteModule.ToolAuthorized(state), state.ActivityId, region, state.CircleId, battle?.StageGroupId,
            battle is null ? null : GroupName(battle.StageGroupId), battle?.StageProgressIndex ?? 0, floors, state.MaxRotateStageProgressIndex,
            state.GotScoreRewardIndex.Count,
            state.BestSpendTime.OrderBy(x => x.Key).Select(x => new TransfiniteBest(x.Key, GroupName(x.Key), x.Value)).ToList());
    }

    static TowerView ReadTower(Player player)
    {
        TransfiniteTowerActivityTable? open = TransfiniteTowerModule.ToolOpenActivity();
        TransfiniteTowerState? state = player.TransfiniteTower;
        IEnumerable<int> ids = open?.ChapterIds.Where(id => id > 0) ?? state?.ChapterInfoList.Select(c => c.ChapterId) ?? [];
        bool current = open is not null && state is not null && state.ActivityId == open.Id;
        List<TowerChapter> chapters = ids.Distinct().Select(id =>
        {
            TransfiniteTowerChapterTable? row = TransfiniteTowerModule.ToolChapter(id);
            TransfiniteTowerChapterInfo? info = current || open is null ? state?.ChapterInfoList.FirstOrDefault(c => c.ChapterId == id) : null;
            TransfiniteTowerBattleInfo? run = info?.CurBattleInfo;
            bool canRollback = run is not null && run.PendingStageRecord is null && run.RollbackOrder > 0 && run.StageProgressIndex > run.RollbackOrder;
            return new TowerChapter(id, string.IsNullOrWhiteSpace(row?.Name) ? $"#{id}" : row!.Name.Trim(),
                row is null ? 0 : TransfiniteTowerModule.ToolStageCount(row), info?.MaxPassedOrder ?? 0, info?.BestOrder ?? 0,
                info?.BestTotalSpendTime ?? 0, run is not null, run?.StageProgressIndex ?? 0, run?.RollbackOrder ?? 0, canRollback,
                info?.LastStageRecordList.Count ?? 0);
        }).ToList();
        return new TowerView(open is not null, open?.Id ?? state?.ActivityId ?? 0, chapters);
    }

    static InshotView ReadInshot(Player player)
    {
        BossInshotState? state = player.BossInshot;
        if (state is null)
            return new InshotView(false, 0, null, false, 0, 0, 0, []);
        Dictionary<int, string> bosses = TableReaderV2.Parse<BossInshotBossTable>().GroupBy(b => b.Id).ToDictionary(g => g.Key, g => g.First().Name);
        string? name = TableReaderV2.Parse<BossInshotActivityTable>().FirstOrDefault(a => a.Id == state.ActivityId)?.Name;
        return new InshotView(true, state.ActivityId, name, state.IsPassTeach, state.PassStages.Count, state.Characters.Count, state.Towers.Count,
            state.BossUnlocks.Select(b => new InshotBoss(b.BossId, bosses.GetValueOrDefault(b.BossId)?.Trim() is { Length: > 0 } n ? n : $"#{b.BossId}",
                b.DifficultySet.OrderBy(x => x).ToList())).ToList());
    }

    // ---------------- Border Pact ----------------

    static AwarenessChapterTable AwarenessChapterRow(int chapterId) =>
        AwarenessModule.ChapterRows.FirstOrDefault(row => row.Id == chapterId)
            ?? throw new EditRejected("bad-chapter", $"There is no Border Pact chapter {chapterId}.");

    /// <summary>Marks one chapter (or every chapter, when <paramref name="chapterId"/> is null) cleared, as a finished challenge leaves it.</summary>
    public static OfflinePlayerBuild.Outcome AwarenessClear(long uid, int? chapterId) => Run(uid,
        chapterId is null ? $"player {uid}: Border Pact all chapters cleared" : $"player {uid}: Border Pact chapter {chapterId} cleared", session =>
    {
        if (chapterId is null)
            return AwarenessModule.ClearAll(session) > 0 ? 1 : 0;
        AwarenessChapterRow(chapterId.Value);
        AwarenessModule.MarkCleared(session.player, chapterId.Value);
        session.player.SaveChecked();
        return 1;
    });

    /// <summary>Takes a chapter back to never cleared: its clears, the run in progress, the saved teams and the garrison go.</summary>
    public static OfflinePlayerBuild.Outcome AwarenessReset(long uid, int chapterId) => Run(uid, $"player {uid}: Border Pact chapter {chapterId} reset", session =>
    {
        AwarenessChapterRow(chapterId);
        AwarenessState state = session.player.Awareness ??= new();
        int removed = state.Challenges.RemoveAll(x => x.ChapterId == chapterId) + state.Chapters.RemoveAll(x => x.ChapterId == chapterId)
            + state.Teams.RemoveAll(x => x.ChapterId == chapterId);
        if (removed == 0)
            throw new EditRejected("unchanged", "This chapter has no progress to reset.");
        session.player.SaveChecked();
        return 1;
    });

    /// <summary>Sets the garrisoned character (0 = none) through the game's own request, so its conditions apply.</summary>
    public static OfflinePlayerBuild.Outcome AwarenessGarrison(long uid, int chapterId, long characterId) => Run(uid,
        characterId == 0 ? $"player {uid}: Border Pact chapter {chapterId} garrison removed" : $"player {uid}: Border Pact chapter {chapterId} garrison {characterId}", session =>
    {
        AwarenessChapterRow(chapterId);
        AwarenessState state = session.player.Awareness ??= new();
        if (!state.Chapters.Any(x => x.ChapterId == chapterId) && !state.Challenges.Any(x => x.ChapterId == chapterId && x.Count > 0))
            throw new EditRejected("not-cleared", "Clear this chapter first; only a cleared chapter takes a garrison.");
        if (characterId != 0 && state.Chapters.FirstOrDefault(x => x.CharacterId == characterId && x.ChapterId != chapterId) is { } other)
            throw new EditRejected("garrison-taken", $"This character already guards chapter {other.ChapterId}.");
        Game(OfflineRequests.Call(session, new AwarenessSetCharacterRequest { ChapterId = chapterId, CharacterId = characterId }, AwarenessModule.SetCharacter),
            "this garrison (the character must meet the chapter's conditions)");
        return 1;
    });

    /// <summary>Undoes one finished stage of the run in progress, as the game's own reset does.</summary>
    public static OfflinePlayerBuild.Outcome AwarenessResetStage(long uid, int chapterId, int stageId) => Run(uid,
        $"player {uid}: Border Pact chapter {chapterId} stage {stageId} reset", session =>
    {
        AwarenessChapterRow(chapterId);
        Game(OfflineRequests.Call(session, new AwarenessResetStageRequest { ChapterId = chapterId, StageId = stageId }, AwarenessModule.ResetStage),
            "this stage reset (only a finished stage of the run in progress can be reset)");
        return 1;
    });

    // ---------------- Norman Revival Plan ----------------

    static StrongholdState StartedStronghold(Session session)
    {
        StrongholdState state = session.player.Stronghold;
        if (state is null || state.ActivityId <= 0 || state.LevelId <= 0)
            throw new EditRejected("mode-not-started", "Norman Revival Plan has not started for this player yet.");
        return state;
    }

    /// <summary>Sets the stamina (endurance) or power of the current cycle, within what the cycle can ever give.</summary>
    public static OfflinePlayerBuild.Outcome StrongholdSet(long uid, string field, int value) => Run(uid, $"player {uid}: Norman {field} {value}", session =>
    {
        StrongholdState state = StartedStronghold(session);
        (int enduranceMax, int electricMax) = StrongholdCaps(TableReaderV2.Parse<StrongholdLevelTable>().FirstOrDefault(row => row.Id == state.LevelId));
        int max = field switch
        {
            "endurance" => Math.Max(enduranceMax, state.Endurance),
            "power" => Math.Max(electricMax, state.ElectricEnergy),
            _ => throw new EditRejected("bad-field", $"'{field}' is not a Norman value."),
        };
        if (value < 0 || value > max)
            throw new EditRejected("bad-number", $"The value is 0-{max}.");
        if (field == "endurance")
            state.Endurance = value;
        else
            state.ElectricEnergy = value;
        session.player.SaveChecked();
        return 1;
    });

    /// <summary>Resets a whole stage group, or one finished stage of it, through the game's own requests.</summary>
    public static OfflinePlayerBuild.Outcome StrongholdReset(long uid, int groupId, int? stageId) => Run(uid,
        stageId is null ? $"player {uid}: Norman group {groupId} reset" : $"player {uid}: Norman group {groupId} stage {stageId} reset", session =>
    {
        StartedStronghold(session);
        if (stageId is null)
            Game(OfflineRequests.Call(session, new ResetStrongholdGroupRequest { Id = groupId }, StrongholdModule.ResetGroup), "this group reset");
        else
            Game(OfflineRequests.Call(session, new ResetStrongholdStageRequest { GroupId = groupId, StageId = stageId.Value }, StrongholdModule.ResetStage),
                "this stage reset (only a finished stage can be reset)");
        return 1;
    });

    // ---------------- Clash Reflection ----------------

    /// <summary>Ends the run in progress the way the game's own reset does (the score it reached is paid as in the game).</summary>
    public static OfflinePlayerBuild.Outcome TransfiniteEndRun(long uid) => Run(uid, $"player {uid}: Clash Reflection run ended", session =>
    {
        TransfiniteState? state = session.player.Transfinite;
        if (state?.BattleInfo is not { } battle)
            throw new EditRejected("no-run", "There is no run in progress.");
        if (!TransfiniteModule.ToolAuthorized(state))
            throw new EditRejected("mode-closed", "Clash Reflection is not open now, so the game would not end the run.");
        Game(OfflineRequests.Call(session, new TransfiniteResetStageGroupRequest { StageGroupId = battle.StageGroupId }, TransfiniteModule.Reset),
            "ending this run");
        return 1;
    });

    /// <summary>Removes the best clear time of one stage group (the anchor repair markers and receipts stay).</summary>
    public static OfflinePlayerBuild.Outcome TransfiniteRemoveBest(long uid, int groupId) => Run(uid, $"player {uid}: Clash Reflection best time {groupId} removed", session =>
    {
        TransfiniteState? state = session.player.Transfinite;
        if (state is null || !state.BestSpendTime.Remove(groupId))
            throw new EditRejected("unchanged", "There is no best time for this group.");
        session.player.SaveChecked();
        return 1;
    });

    // ---------------- Overclock Simulation ----------------

    /// <summary>Rolls the run back to its rollback point, or clears the last finished run's record, through the game's own requests.</summary>
    public static OfflinePlayerBuild.Outcome TowerStep(long uid, int chapterId, string step) => Run(uid, $"player {uid}: Overclock Simulation chapter {chapterId} {step}", session =>
    {
        if (TransfiniteTowerModule.ToolOpenActivity() is null)
            throw new EditRejected("mode-closed", "Overclock Simulation is not open now, so the game would not do this.");
        switch (step)
        {
            case "rollback":
                Game(OfflineRequests.Call(session, new TransfiniteTowerRollbackRequest { ChapterId = chapterId }, TransfiniteTowerModule.Rollback),
                    "this rollback (the run must be past its rollback point with no floor waiting to settle)");
                break;
            case "record reset":
                Game(OfflineRequests.Call(session, new TransfiniteTowerResetChapterRequest { ChapterId = chapterId }, TransfiniteTowerModule.ResetChapter),
                    "clearing this record (there must be a finished run's record)");
                break;
            default:
                throw new EditRejected("bad-field", $"'{step}' is not an Overclock Simulation step.");
        }
        return 1;
    });

    // ---------------- Boss Inshot ----------------

    /// <summary>Sets whether the tutorial stage counts as passed (it gates characters and talents, as the game's first clear does).</summary>
    public static OfflinePlayerBuild.Outcome InshotTeach(long uid, bool passed) => Run(uid, $"player {uid}: Boss Inshot tutorial {(passed ? "passed" : "not passed")}", session =>
    {
        BossInshotState? state = session.player.BossInshot;
        if (state is null || state.ActivityId <= 0)
            throw new EditRejected("mode-not-started", "Boss Inshot has no data for this player yet.");
        if (state.IsPassTeach == passed)
            throw new EditRejected("unchanged", "It is already set that way.");
        state.IsPassTeach = passed;
        session.player.SaveChecked();
        return 1;
    });

    // ---------------- running ----------------

    static OfflinePlayerBuild.Outcome Run(long uid, string note, Func<Session, int> step) => OfflinePlayerBuild.Run(uid, note, step);

    static void Game(int code, string what)
    {
        if (code == TransfiniteModule.ActivityNotOpen || code == TransfiniteTowerModule.ActivityNotOpen)
            throw new EditRejected("mode-closed", $"The game refused {what}: the activity is not open now (code {code}).");
        if (code != 0)
            throw new EditRejected("not-allowed", $"The game refused {what} (code {code}).");
    }
}
