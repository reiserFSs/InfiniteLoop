using AscNet.Common.Database;
using AscNet.Common.Database.Transfer;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.client.draw;
using AscNet.Table.V2.share.dormitory;
using AscNet.Table.V2.share.dormitory.furniture;
using AscNet.Table.V2.share.guild;
using AscNet.Table.V2.share.task;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AscNet.GameServer.Game;

/// <summary>
/// The database tool's editors for missions and activeness, the dormitory, teams, friends, research records and the
/// player's side of a guild. Where the game has a request for the step, the tool sends that request on a session that
/// is never connected (<see cref="OfflineRequests"/>), so it follows exactly the game's rules; otherwise each check is
/// the one the game's handler makes. Every write runs through <see cref="OfflinePlayerBuild.Run(long, string, Func{Session, int})"/>,
/// which journals it for undo.
/// </summary>
public static class OfflinePlayerRest
{
    // ---------------- missions ----------------

    /// <summary>Client task types the tool groups by (XTaskManager.TaskType).</summary>
    public static readonly IReadOnlyDictionary<string, int[]> MissionKinds = new Dictionary<string, int[]>
    {
        ["daily"] = [2],
        ["weekly"] = [3],
        ["achievement"] = [4],
        ["story"] = [1],
        ["dorm"] = [12, 13],
    };

    private const int StateActive = 1;
    private const int StateAchieved = 3;
    private const int StateFinished = 4;
    private const int ListLimit = 150;

    public sealed record MissionView(int Id, string Title, string? Desc, string Kind, int Value, int Target, int State, bool Counter);

    public sealed record ActivenessView(int Type, long Value, int Max, IReadOnlyList<int> Milestones, long ClaimedMask);

    public sealed record MissionsView(IReadOnlyDictionary<string, int> Achieved, IReadOnlyDictionary<string, int> Totals, int Matched,
        IReadOnlyList<MissionView> Tasks, IReadOnlyList<ActivenessView> Activeness, bool PeriodReset);

    private static readonly Lazy<Dictionary<int, TaskTable>> Tasks = new(() =>
        TableReaderV2.Parse<TaskTable>().GroupBy(row => row.Id).ToDictionary(group => group.Key, group => group.First()));

    /// <summary>A mission's title from the tables, for history notes; null when the id is unknown.</summary>
    public static string? MissionName(int taskId) =>
        Tasks.Value.TryGetValue(taskId, out TaskTable? row) && !string.IsNullOrWhiteSpace(row.Title) ? row.Title.Trim() : null;

    /// <summary>A dorm room's default name from the tables, for history notes; null when the id is unknown.</summary>
    public static string? RoomName(int roomId) =>
        TableReaderV2.Parse<DormitoryTable>().FirstOrDefault(row => row.Id == roomId) is { InitName: { Length: > 0 } name } ? name.Trim() : null;

    private static string KindOf(TaskTable task) =>
        MissionKinds.FirstOrDefault(pair => pair.Value.Contains(task.Type)).Key ?? "other";

    private static int TargetOf(TaskTable task) => Math.Max(1, task.Result ?? 1);

    private static int ConditionOf(TaskTable task) => task.Condition;

    private static string Text(string? name, int id) => string.IsNullOrWhiteSpace(name) ? "#" + id : name.Trim();

    /// <summary>
    /// The player's missions as the game would send them at log-in. Reading runs the game's own daily and weekly reset,
    /// which saves, so it runs as a journaled write (it changes nothing unless a new period began).
    /// </summary>
    public static MissionsView Missions(long uid, string kind, string? filter, string? query)
    {
        if (kind != "other" && !MissionKinds.ContainsKey(kind))
            throw new EditRejected("bad-kind", $"'{kind}' is not a mission kind.");
        MissionsView? view = null;
        OfflinePlayerBuild.Outcome outcome = OfflinePlayerBuild.Run(uid, $"player {uid}: mission period reset", session =>
        {
            view = BuildMissions(session, kind, filter, query);
            return 0;
        });
        return view! with { PeriodReset = outcome.Documents > 0 };
    }

    /// <summary>
    /// Builds the missions screen once on a copy of the player's data that is never saved, so the game's task tables and
    /// code are ready when the screen is opened (the first build after a start takes most of a second). The daily and weekly
    /// reset it runs on the copy is thrown away: the real one still happens when the screen is opened. A player with a
    /// half-finished roguelike step is skipped, because finishing it there could reach other players' data.
    /// </summary>
    public static void WarmMissions(long uid) => OfflinePlayerBuild.Warm(uid, session =>
    {
        Player p = session.player;
        if (p.Theatre?.PendingMutation is not null || p.BiancaTheatre?.PendingMutation is not null || p.Theatre3?.PendingMutation is not null
            || p.Theatre4?.PendingMutation is not null || p.Theatre5?.PendingMutation is not null || p.Theatre6?.PendingMutation is not null)
            return;
        BuildMissions(session, "daily", null, null);
    });

    private static List<(TaskTable Task, int Value, int State)> CurrentMissions(Session session)
    {
        List<(TaskTable, int, int)> rows = [];
        HashSet<int> claimed = session.GetClaimedTaskIds();
        foreach (var task in TaskModule.BuildTaskData(session))
        {
            if (!Tasks.Value.TryGetValue((int)task.Id, out TaskTable? row))
                continue;
            int value = task.Schedule.Count > 0 ? task.Schedule[0].Value : 0;
            int state = claimed.Contains(row.Id) ? StateFinished : task.State;
            rows.Add((row, value, state));
        }
        return rows;
    }

    private static MissionsView BuildMissions(Session session, string kind, string? filter, string? query)
    {
        List<(TaskTable Task, int Value, int State)> all = CurrentMissions(session);
        Dictionary<string, int> achieved = all.GroupBy(row => KindOf(row.Task))
            .ToDictionary(group => group.Key, group => group.Count(row => row.State == StateAchieved));
        Dictionary<string, int> totals = all.GroupBy(row => KindOf(row.Task)).ToDictionary(group => group.Key, group => group.Count());
        Dictionary<int, int> counters = session.player.MissionProgress.ConditionCounters;
        IEnumerable<(TaskTable Task, int Value, int State)> shown = all.Where(row => KindOf(row.Task) == kind);
        shown = filter switch
        {
            "achieved" => shown.Where(row => row.State == StateAchieved),
            "active" => shown.Where(row => row.State is not StateAchieved and not StateFinished),
            "finished" => shown.Where(row => row.State == StateFinished),
            _ => shown,
        };
        if (!string.IsNullOrWhiteSpace(query))
        {
            string q = query.Trim();
            shown = shown.Where(row => row.Task.Id.ToString() == q
                || (row.Task.Title ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)
                || (row.Task.Desc ?? "").Contains(q, StringComparison.OrdinalIgnoreCase));
        }
        // Rewards waiting first, then open ones, then claimed; the table's priority inside each.
        List<(TaskTable Task, int Value, int State)> ordered = shown
            .OrderBy(row => row.State == StateAchieved ? 0 : row.State == StateFinished ? 2 : 1)
            .ThenByDescending(row => row.Task.Priority).ThenBy(row => row.Task.Id).ToList();
        List<MissionView> page = ordered.Take(ListLimit).Select(row => new MissionView(row.Task.Id, Text(row.Task.Title, row.Task.Id),
            string.IsNullOrWhiteSpace(row.Task.Desc) ? null : row.Task.Desc!.Trim(), KindOf(row.Task), row.Value, TargetOf(row.Task), row.State,
            counters.ContainsKey(ConditionOf(row.Task)))).ToList();
        return new MissionsView(achieved, totals, ordered.Count, page, BuildActiveness(session), false);
    }

    private static List<ActivenessView> BuildActiveness(Session session)
    {
        List<ActivenessView> views = [];
        foreach (CurrentTaskActivenessTable row in TableReaderV2.Parse<CurrentTaskActivenessTable>().Where(row => row.Type is 1 or 2).OrderBy(row => row.Type))
        {
            int itemId = row.Type == 1 ? Inventory.DailyActiveness : Inventory.WeeklyActiveness;
            long value = session.inventory.Items.FirstOrDefault(item => item.Id == itemId)?.Count ?? 0;
            List<int> milestones = row.Activeness.ToList();
            long mask = row.Type == 1 ? session.player.PlayerData.DailyActivenessRewardStatus : session.player.PlayerData.WeeklyActivenessRewardStatus;
            views.Add(new ActivenessView(row.Type, value, milestones.DefaultIfEmpty(0).Max(), milestones, mask));
        }
        return views;
    }

    private static (TaskTable Task, int Value, int State) FindMission(Session session, int taskId) =>
        CurrentMissions(session).FirstOrDefault(row => row.Task.Id == taskId) is { Task: not null } found
            ? found
            : throw new EditRejected("bad-task", $"Mission {taskId} is not open for this player now.");

    /// <summary>Claims an achieved mission through the game's own claim request, so its reward is given the game's way.</summary>
    public static OfflinePlayerBuild.Outcome ClaimMission(long uid, int taskId) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: claim mission {taskId}", session =>
        {
            (_, _, int state) = FindMission(session, taskId);
            if (state == StateFinished)
                throw new EditRejected("already", "The reward was already claimed.");
            if (state != StateAchieved)
                throw new EditRejected("not-achieved", "The mission is not achieved yet.");
            int code = OfflineRequests.Call(session, new FinishTaskRequest { TaskId = taskId }, TaskModule.FinishTaskRequestHandler);
            if (code != 0)
                throw new EditRejected("game-refused", $"The game refused the claim (code {code}).");
            return 1;
        });

    /// <summary>Claims every achieved mission of one kind, one by one through the game's claim request.</summary>
    public static OfflinePlayerBuild.Outcome ClaimAllMissions(long uid, string kind) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: claim all {kind} missions", session =>
        {
            if (kind != "other" && !MissionKinds.ContainsKey(kind))
                throw new EditRejected("bad-kind", $"'{kind}' is not a mission kind.");
            int claimed = 0;
            foreach ((TaskTable task, _, int state) in CurrentMissions(session).Where(row => KindOf(row.Task) == kind && row.State == StateAchieved).ToList())
            {
                if (OfflineRequests.Call(session, new FinishTaskRequest { TaskId = task.Id }, TaskModule.FinishTaskRequestHandler) == 0)
                    claimed++;
            }
            if (claimed == 0)
                throw new EditRejected("nothing-to-claim", "No mission of this kind is waiting for its reward.");
            return claimed;
        });

    /// <summary>
    /// Raises the mission's own counter to its target, the way the game records progress, then checks with the game's
    /// own evaluation that the mission now shows as achieved. Missions whose progress the game works out from other
    /// records (stages, characters, ...) are refused; nothing is saved for them.
    /// </summary>
    public static OfflinePlayerBuild.Outcome AchieveMission(long uid, int taskId) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: achieve mission {taskId}", session =>
        {
            (TaskTable task, _, int state) = FindMission(session, taskId);
            if (state is StateAchieved or StateFinished)
                throw new EditRejected("already", "The mission is already achieved.");
            int condition = ConditionOf(task);
            if (condition <= 0)
                throw new EditRejected("derived", "This mission's progress comes from other records, so it cannot be set here.");
            MissionProgressState progress = session.player.MissionProgress;
            int target = TargetOf(task);
            bool daily = task.Type == 2 && progress.DayTaskConditionCounters.ContainsKey(condition);
            Dictionary<int, int> counters = daily ? progress.DayTaskConditionCounters : progress.ConditionCounters;
            bool had = counters.TryGetValue(condition, out int before);
            counters[condition] = Math.Max(before, target);
            (_, _, int after) = FindMission(session, taskId);
            if (after is not StateAchieved and not StateFinished)
            {
                if (had) counters[condition] = before;
                else counters.Remove(condition);
                throw new EditRejected("derived", "This mission's progress comes from other records, so it cannot be set here.");
            }
            session.player.SaveChecked();
            return 1;
        });

    /// <summary>Marks a mission as claimed without giving its reward (the reward is not replayed).</summary>
    public static OfflinePlayerBuild.Outcome MarkMissionClaimed(long uid, int taskId) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: mission {taskId} marked claimed", session =>
        {
            (_, _, int state) = FindMission(session, taskId);
            if (state == StateFinished)
                throw new EditRejected("already", "The mission is already claimed.");
            TaskModule.TaskClaimKeyFor(session, taskId, out bool story);
            if (story)
            {
                // Story claims live with the stage records, as the game's claim keeps them.
                if (session.stage.Id == ObjectId.Empty)
                    throw new EditRejected("no-game-data", "This player has no stage records yet.");
                session.stage.FinishedTasks.Add(taskId);
                session.stage.SaveChecked();
                return 1;
            }
            session.player.MissionProgress.ClaimedTaskIds.Add(taskId);
            session.InvalidateClaimedTaskIdsCache();
            session.player.SaveChecked();
            return 1;
        });

    /// <summary>Makes a claimed mission claimable again (its reward can then be claimed once more in the game).</summary>
    public static OfflinePlayerBuild.Outcome UnclaimMission(long uid, int taskId) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: mission {taskId} claimable again", session =>
        {
            if (!Tasks.Value.ContainsKey(taskId))
                throw new EditRejected("bad-task", $"There is no mission {taskId}.");
            string? key = TaskModule.TaskClaimKeyFor(session, taskId, out bool story);
            if (story)
            {
                if (session.stage.FinishedTasks.RemoveAll(id => id == taskId) == 0)
                    throw new EditRejected("not-claimed", "The mission has not been claimed.");
                session.stage.SaveChecked();
            }
            else
            {
                if (session.player.MissionProgress.ClaimedTaskIds.RemoveAll(id => id == taskId) == 0)
                    throw new EditRejected("not-claimed", "The mission has not been claimed.");
                session.InvalidateClaimedTaskIdsCache();
                session.player.SaveChecked();
            }
            // The reward receipt goes too, so the next claim pays the reward again.
            if (key is not null)
            {
                if (session.inventory.AppliedRewardClaims.RemoveAll(claim => claim == key) > 0)
                    session.inventory.SaveChecked();
                if (session.character.AppliedRewardClaims.RemoveAll(claim => claim == key) > 0)
                    session.character.SaveChecked();
            }
            return 1;
        });

    /// <summary>Sets today's or this week's activeness (0 to the last milestone), as the game counts it in the bag.</summary>
    public static OfflinePlayerBuild.Outcome SetActiveness(long uid, int type, int value) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: {(type == 1 ? "daily" : "weekly")} activeness {value}", session =>
        {
            ActivenessView view = BuildActiveness(session).FirstOrDefault(row => row.Type == type)
                ?? throw new EditRejected("bad-kind", "Activeness is daily (1) or weekly (2).");
            if (value < 0 || value > view.Max)
                throw new EditRejected("bad-number", $"Activeness goes from 0 to {view.Max}.");
            int itemId = type == 1 ? Inventory.DailyActiveness : Inventory.WeeklyActiveness;
            Item? item = session.inventory.Items.FirstOrDefault(row => row.Id == itemId);
            long current = item?.Count ?? 0;
            if (current == value)
                return 0;
            if (item is null)
                session.inventory.Do(itemId, value);
            else
            {
                item.Count = value;
                session.inventory.InvalidateItemIndex();
            }
            session.inventory.SaveChecked();
            return 1;
        });

    /// <summary>Claims the activeness rewards reached so far through the game's own request.</summary>
    public static OfflinePlayerBuild.Outcome ClaimActiveness(long uid, int type) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: claim {(type == 1 ? "daily" : "weekly")} activeness rewards", session =>
        {
            int code = OfflineRequests.Call(session, new GetActivenessRewardRequest { RewardType = type }, TaskModule.GetActivenessRewardRequestHandler);
            if (code != 0)
                throw new EditRejected(code is 20026012 or 20026010 ? "nothing-to-claim" : "game-refused",
                    $"The game refused the claim (code {code}).");
            return 1;
        });

    /// <summary>Makes the activeness rewards claimable again.</summary>
    public static OfflinePlayerBuild.Outcome ResetActivenessClaims(long uid, int type) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: {(type == 1 ? "daily" : "weekly")} activeness rewards claimable again", session =>
        {
            if (type is not 1 and not 2)
                throw new EditRejected("bad-kind", "Activeness is daily (1) or weekly (2).");
            PlayerData data = session.player.PlayerData;
            if ((type == 1 ? data.DailyActivenessRewardStatus : data.WeeklyActivenessRewardStatus) == 0)
                throw new EditRejected("not-claimed", "No activeness reward has been claimed.");
            if (type == 1) data.DailyActivenessRewardStatus = 0;
            else data.WeeklyActivenessRewardStatus = 0;
            session.player.SaveChecked();
            return 1;
        });

    // ---------------- dormitory ----------------

    public sealed record DormRoomView(int Id, string Name, bool Unlocked, int Capacity, int Characters, int Furniture, bool Free);

    public sealed record DormCharacterView(int Id, string Name, int RoomId, int Mood, int Vitality, bool Working);

    public sealed record DormView(IReadOnlyList<DormRoomView> Rooms, IReadOnlyList<DormCharacterView> Characters, int FurnitureTotal,
        int FurnitureStored, int TerminalLevel, int NameLength);

    public static DormView Dorm(long uid) => OfflinePlayerBuild.Read(uid, session =>
    {
        PlayerDormState dorm = session.player.Dorm;
        Dictionary<uint, PlayerDormCharacter> saved = dorm.Characters.GroupBy(row => row.CharacterId)
            .ToDictionary(group => group.Key, group => group.First());
        Dictionary<int, string> names = PlayerEditor.Catalog("character").ToDictionary(row => row.Id, row => row.Detail is null ? row.Name : $"{row.Name} · {row.Detail}");
        HashSet<uint> working = dorm.WorkList.Where(work => work.WorkEndTime > 0).Select(work => work.CharacterId).ToHashSet();
        List<DormRoomView> rooms = TableReaderV2.Parse<DormitoryTable>().OrderBy(row => row.Id).Select(row =>
        {
            PlayerDormRoom? room = dorm.Rooms.FirstOrDefault(candidate => candidate.Id == row.Id);
            return new DormRoomView(row.Id, room?.Name is { Length: > 0 } name ? name : Text(row.InitName, row.Id), room is not null, row.CharCapacity,
                dorm.Characters.Count(character => character.DormitoryId == row.Id), dorm.Furniture.Count(furniture => furniture.DormitoryId == row.Id),
                (row.IsFree ?? 0) == 1);
        }).ToList();
        List<DormCharacterView> characters = session.character.Characters.Select(row => row.Id).Distinct().OrderBy(id => id).Select(id =>
        {
            saved.TryGetValue(id, out PlayerDormCharacter? character);
            return new DormCharacterView((int)id, names.GetValueOrDefault((int)id) ?? "#" + id, character?.DormitoryId ?? -1,
                (character?.Mood ?? DormInit("DormMoodInitValue")) / 100, (character?.Vitality ?? DormInit("DormVitalityInitValue")) / 100,
                working.Contains(id));
        }).ToList();
        return new DormView(rooms, characters, dorm.Furniture.Count, dorm.Furniture.Count(furniture => furniture.DormitoryId <= 0),
            dorm.Quest.TerminalLv, DormNameLength());
    });

    private static int ConfigInt(string key, int fallback) =>
        TableReaderV2.Parse<AscNet.Table.V2.share.config.ConfigTable>().FirstOrDefault(row => row.Key == key) is { } row && int.TryParse(row.Value, out int value)
            ? value : fallback;

    private static int DormInit(string key) => ConfigInt(key, 0);

    private static int DormNameLength() => ConfigInt("DormReNameLen", 8);

    /// <summary>Opens a room the way the game does (its initial furniture comes with it); the room's cost is not charged.</summary>
    public static OfflinePlayerBuild.Outcome UnlockDormRoom(long uid, int roomId) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: open dorm room {roomId}", session =>
        {
            DormitoryTable room = TableReaderV2.Parse<DormitoryTable>().FirstOrDefault(row => row.Id == roomId)
                ?? throw new EditRejected("bad-room", $"There is no room {roomId}.");
            if (session.player.Dorm.Rooms.Any(saved => saved.Id == roomId))
                throw new EditRejected("already", "The room is already open.");
            int itemId = room.ConsumeItemId ?? 0, count = room.ConsumeItemCount ?? 0;
            // The tool opens rooms at no cost: hand over the key first so the game's own request spends it.
            if (itemId > 0 && count > 0)
                session.inventory.Do(itemId, count);
            int code = OfflineRequests.Call(session, new ActiveDormItemRequest { DormitoryId = roomId }, DormModule.ActiveDormItemRequestHandler);
            if (code != 0)
                throw new EditRejected("game-refused", $"The game refused to open the room (code {code}).");
            session.inventory.SaveChecked();
            return 1;
        });

    public static OfflinePlayerBuild.Outcome RenameDormRoom(long uid, int roomId, string name) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: rename dorm room {roomId}", session =>
        {
            if (session.player.Dorm.Rooms.All(saved => saved.Id != roomId))
                throw new EditRejected("not-owned", "The room is not open.");
            if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > DormNameLength())
                throw new EditRejected("bad-name", $"The name must be 1 to {DormNameLength()} characters.");
            int code = OfflineRequests.Call(session, new DormRenameRequest { DormitoryId = roomId, NewName = name.Trim() }, DormModule.DormRenameRequestHandler);
            if (code != 0)
                throw new EditRejected("game-refused", $"The game refused the name (code {code}).");
            return 1;
        });

    /// <summary>Moves a character into a room, or out of the dorm with room 0, through the game's own requests.</summary>
    public static OfflinePlayerBuild.Outcome PlaceDormCharacter(long uid, int characterId, int roomId) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: dorm character {characterId} to room {roomId}", session =>
        {
            if (session.character.Characters.All(row => row.Id != characterId))
                throw new EditRejected("not-owned", $"The player does not have character {characterId}.");
            // The game creates each owned character's dorm record at log-in; do the same before moving it.
            DormModule.BuildLoginData(session);
            PlayerDormCharacter dormCharacter = session.player.Dorm.Characters.First(row => row.CharacterId == characterId);
            if (dormCharacter.DormitoryId == roomId || (roomId <= 0 && dormCharacter.DormitoryId <= 0))
                return 0;
            if (session.player.Dorm.WorkList.Any(work => work.WorkEndTime > 0 && work.CharacterId == characterId))
                throw new EditRejected("working", "The character is at work in the dorm.");
            if (dormCharacter.DormitoryId > 0)
            {
                int removed = OfflineRequests.Call(session, new DormRemoveCharacterRequest { CharacterIds = [(uint)characterId] },
                    DormModule.DormRemoveCharacterRequestHandler);
                if (removed != 0)
                    throw new EditRejected("game-refused", $"The game refused to move the character out (code {removed}).");
            }
            if (roomId > 0)
            {
                DormitoryTable room = TableReaderV2.Parse<DormitoryTable>().FirstOrDefault(row => row.Id == roomId)
                    ?? throw new EditRejected("bad-room", $"There is no room {roomId}.");
                if (session.player.Dorm.Rooms.All(saved => saved.Id != roomId))
                    throw new EditRejected("not-owned", "The room is not open.");
                if (session.player.Dorm.Characters.Count(row => row.DormitoryId == roomId) >= room.CharCapacity)
                    throw new EditRejected("room-full", $"The room holds {room.CharCapacity} characters.");
                int put = OfflineRequests.Call(session, new DormPutCharacterRequest { DormitoryId = roomId, CharacterIds = [(uint)characterId] },
                    DormModule.DormPutCharacterRequestHandler);
                if (put != 0)
                    throw new EditRejected("game-refused", $"The game refused to move the character in (code {put}).");
            }
            return 1;
        });

    /// <summary>Sets a character's dorm mood and vitality (0 to 100, as the game shows them); null leaves one as it is.</summary>
    public static OfflinePlayerBuild.Outcome SetDormCharacter(long uid, int? characterId, int? mood, int? vitality) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: dorm " + (characterId is null ? "all characters" : $"character {characterId}") + " mood/vitality", session =>
        {
            if (mood is null && vitality is null)
                throw new EditRejected("missing", "Nothing to change.");
            if (mood is < 0 or > 100 || vitality is < 0 or > 100)
                throw new EditRejected("bad-number", "Mood and vitality go from 0 to 100.");
            if (characterId is int id && session.character.Characters.All(row => row.Id != id))
                throw new EditRejected("not-owned", $"The player does not have character {id}.");
            DormModule.BuildLoginData(session);
            uint now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            // Settle what the hours since the last check recovered first, as the game does before any change.
            DormModule.SettleRecovery(session, now);
            int changed = 0;
            foreach (PlayerDormCharacter character in session.player.Dorm.Characters.Where(row => characterId is null || row.CharacterId == characterId))
            {
                if (mood is int m && character.Mood != m * 100) { character.Mood = m * 100; changed++; }
                if (vitality is int v && character.Vitality != v * 100) { character.Vitality = v * 100; changed++; }
                character.LastRecoveryTime = now;
            }
            session.player.SaveChecked();
            return changed;
        });

    // ---------------- teams ----------------

    public sealed record TeamView(int Id, string? Name, long Type, IReadOnlyList<int> Members, int CaptainPos, int FirstFightPos, bool Prefab);

    public static IReadOnlyList<TeamView> Teams(long uid)
    {
        Player player = Player.TryFromPlayerId(uid) ?? throw new EditRejected("no-player", $"There is no player {uid}.");
        List<TeamView> teams = (player.TeamGroups ?? []).OrderBy(pair => pair.Key).Select(pair => new TeamView(pair.Key, pair.Value.TeamName, pair.Value.TeamType,
            Members(pair.Value.TeamData?.ToDictionary(entry => entry.Key, entry => (int)entry.Value)), (int)pair.Value.CaptainPos,
            (int)pair.Value.FirstFightPos, false)).ToList();
        teams.AddRange((player.TeamPrefabs ?? []).Select(prefab => new TeamView(prefab.TeamId, prefab.TeamName, (long)prefab.TeamType,
            Members(prefab.TeamData), prefab.CaptainPos, prefab.FirstFightPos, true)));
        return teams;
    }

    private static List<int> Members(Dictionary<int, int>? data) =>
        [.. Enumerable.Range(1, 3).Select(pos => data is not null && data.TryGetValue(pos, out int id) ? id : 0)];

    /// <summary>Sets a team's members (positions 1-3, 0 = empty), leader and first fighter through the game's own request.</summary>
    public static OfflinePlayerBuild.Outcome SetTeam(long uid, int teamId, IReadOnlyList<int> members, int captainPos, int firstFightPos, string? name) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: team {teamId}", session =>
        {
            if (members.Count != 3)
                throw new EditRejected("bad-team", "A team has three positions.");
            if (!session.player.TeamGroups.TryGetValue(teamId, out TeamGroupDatum? team))
                throw new EditRejected("bad-team", $"There is no team {teamId}.");
            HashSet<int> owned = session.character.Characters.Select(row => (int)row.Id).ToHashSet();
            List<int> chosen = members.Where(id => id != 0).ToList();
            if (chosen.Count == 0)
                throw new EditRejected("bad-team", "A team needs at least one character.");
            if (chosen.Any(id => !owned.Contains(id)))
                throw new EditRejected("not-owned", "The player does not have every character chosen.");
            if (chosen.Distinct().Count() != chosen.Count)
                throw new EditRejected("bad-team", "A character can only be in one position.");
            if (captainPos is < 1 or > 3 || members[captainPos - 1] == 0 || firstFightPos is < 1 or > 3 || members[firstFightPos - 1] == 0)
                throw new EditRejected("bad-team", "The leader and the first fighter must be filled positions.");
            if (name is not null && name.Length > 32)
                throw new EditRejected("bad-name", "The name is too long.");
            var request = new TeamSetTeamRequestWire
            {
                TeamData = new TeamSetTeamRequestWire.TeamDataWire
                {
                    TeamId = teamId,
                    TeamType = (int)team.TeamType,
                    CaptainPos = captainPos,
                    FirstFightPos = firstFightPos,
                    TeamData = Enumerable.Range(1, 3).ToDictionary(pos => pos, pos => (long)members[pos - 1]),
                    TeamName = name ?? team.TeamName,
                    SelectedGeneralSkill = team.SelectedGeneralSkill,
                    EnterCgIndex = team.EnterCgIndex,
                    SettleCgIndex = team.SettleCgIndex,
                },
            };
            int code = OfflineRequests.Call(session, request, FightModule.HandleTeamSetTeamRequestHandler);
            if (code != 0)
                throw new EditRejected("game-refused", $"The game refused the team (code {code}).");
            return 1;
        });

    public static OfflinePlayerBuild.Outcome DeleteTeamPrefab(long uid, int teamId) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: delete saved team {teamId}", session =>
        {
            int code = OfflineRequests.Call(session, new TeamPrefabDelRequest { TeamId = teamId }, FightModule.TeamPrefabDelRequestHandler);
            if (code != 0)
                throw new EditRejected("bad-team", $"There is no saved team {teamId}.");
            return 1;
        });

    // ---------------- friends ----------------

    public sealed record FriendView(long Id, string Name, long Level, string? Remark, long Since, bool Exists);

    public sealed record SocialView(IReadOnlyList<FriendView> Friends, IReadOnlyList<FriendView> Applications, IReadOnlyList<FriendView> Blocked,
        int RemarkLength);

    public static SocialView Social(long uid)
    {
        Player player = Player.TryFromPlayerId(uid) ?? throw new EditRejected("no-player", $"There is no player {uid}.");
        SocialPlayerState social = player.Social;
        List<long> ids = social.Friends.Keys.Concat(social.Applications.Keys).Concat(social.Blocked.Keys).Select(id => (long)id).Distinct().ToList();
        Dictionary<long, Player> others = Player.collection.Find(Builders<Player>.Filter.In(row => row.PlayerData.Id, ids)).ToList()
            .GroupBy(row => row.PlayerData.Id).ToDictionary(group => group.Key, group => group.First());
        FriendView View(uint id, uint time) => others.TryGetValue(id, out Player? other)
            ? new FriendView(id, other.PlayerData.Name ?? "", other.PlayerData.Level, social.Remarks.GetValueOrDefault(id), time, true)
            : new FriendView(id, "", 0, social.Remarks.GetValueOrDefault(id), time, false);
        int remarkLength = TableReaderV2.Parse<AscNet.Table.V2.client.config.ClientConfigTable>().FirstOrDefault(row => row.Key == "MaxNameLength")?.Value ?? 16;
        return new SocialView(
            social.Friends.OrderBy(pair => pair.Key).Select(pair => View(pair.Key, pair.Value)).ToList(),
            social.Applications.OrderByDescending(pair => pair.Value).Select(pair => View(pair.Key, pair.Value)).ToList(),
            social.Blocked.OrderByDescending(pair => pair.Value).Select(pair => View(pair.Key, pair.Value)).ToList(),
            remarkLength);
    }

    private static (string, ObjectId)[] OtherPlayer(long otherUid) =>
        Player.collection.Find(Builders<Player>.Filter.Eq(row => row.PlayerData.Id, otherUid)).Project(row => row.Id).FirstOrDefault() is { } id
            && id != ObjectId.Empty
            ? [("players", id)]
            : [];

    private static int Social<TRequest>(Session session, TRequest request, Action<Session, Packet.Request> handler, params int[] success)
    {
        int code = OfflineRequests.Call(session, request, handler);
        if (code != 0 && !success.Contains(code))
            throw new EditRejected(SocialCode(code), $"The game refused the change (code {code}).");
        return 1;
    }

    private static string SocialCode(int code) => code switch
    {
        20031013 => "no-player",
        20031008 => "self",
        20031003 or 20031020 => "already",
        20031021 => "not-friend",
        20031005 => "no-application",
        20031015 or 20031006 => "friends-full",
        20031016 or 20031014 => "their-friends-full",
        20031024 => "blocked",
        20031028 => "not-blocked",
        20031022 => "bad-name",
        20031004 or 20031001 or 20031002 => "too-soon",
        20031017 => "their-applications-full",
        20031030 => "daily-limit",
        _ => "game-refused",
    };

    public static OfflinePlayerBuild.Outcome RemoveFriend(long uid, uint friendId) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: remove friend {friendId}", OtherPlayer(friendId), session =>
            Social(session, new DeleteFriendRequest { Ids = [friendId] }, SocialModule.Delete, 20031012));

    public static OfflinePlayerBuild.Outcome SetFriendRemark(long uid, uint friendId, string remark) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: remark for friend {friendId}", session =>
            Social(session, new FriendRemarkRequest { Id = friendId, Name = remark.Trim() }, SocialModule.Remark));

    public static OfflinePlayerBuild.Outcome Unblock(long uid, uint playerId) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: unblock {playerId}", session =>
            Social(session, new RemoveBlacklistRequest { PlayerId = playerId }, SocialModule.Unblock));

    public static OfflinePlayerBuild.Outcome AnswerApplication(long uid, uint fromId, bool accept) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: {(accept ? "accept" : "refuse")} friend request from {fromId}", OtherPlayer(fromId), session =>
            Social(session, new OperationApplyFriendRequest { TargetPlayerId = fromId, IsAccept = accept }, SocialModule.Operate));

    /// <summary>Sends a friend request from this player to another, as the game's request does.</summary>
    public static OfflinePlayerBuild.Outcome SendApplication(long uid, uint toId) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: friend request to {toId}", OtherPlayer(toId), session =>
            Social(session, new ApplyFriendRequest { TargetPlayerId = toId }, SocialModule.ApplyFriend, 20031011));

    // ---------------- research records ----------------

    public sealed record DrawRecordView(string Name, int Count, long Time, int Type, int Quality);

    public sealed record DrawGroupView(int GroupId, string Name, int Records, IReadOnlyList<DrawRecordView> Latest);

    public sealed record DrawCountView(int DrawId, string Name, int Today, int Total);

    public sealed record DrawView(IReadOnlyList<DrawGroupView> Groups, IReadOnlyList<DrawCountView> Counts, int FreeTickets);

    public static DrawView Draws(long uid)
    {
        Player player = Player.TryFromPlayerId(uid) ?? throw new EditRejected("no-player", $"There is no player {uid}.");
        PlayerDrawState state = player.DrawState ?? new PlayerDrawState();
        Dictionary<int, string> titles = TableReaderV2.Parse<DrawGroupRuleTable>().GroupBy(row => row.Id)
            .ToDictionary(group => group.Key, group => Text(group.First().TitleCN, group.Key));
        Dictionary<(int, int), string> names = NameIndex();
        List<DrawGroupView> groups = state.HistoryByGroup.OrderBy(pair => pair.Key).Select(pair =>
        {
            List<PlayerDrawHistoryRecord> records = pair.Value.HistoryBySubType.Values.SelectMany(list => list).OrderByDescending(row => row.DrawTime).ToList();
            return new DrawGroupView(pair.Key, titles.GetValueOrDefault(pair.Key) ?? "#" + pair.Key, records.Count, records.Take(30).Select(row =>
                new DrawRecordView(names.GetValueOrDefault((row.RewardGoods.RewardType, row.RewardGoods.TemplateId)) ?? "#" + row.RewardGoods.TemplateId,
                    row.RewardGoods.Count, row.DrawTime, row.RewardGoods.RewardType, row.RewardGoods.Quality)).ToList());
        }).ToList();
        Dictionary<int, int> groupOfDraw = TableReaderV2.Parse<AscNet.Table.V2.share.draw.DrawServerCatalogTable>().GroupBy(row => row.Id)
            .ToDictionary(group => group.Key, group => group.First().GroupId);
        List<DrawCountView> counts = state.ProgressByDrawId.OrderBy(pair => pair.Key)
            .Select(pair => new DrawCountView(pair.Key,
                groupOfDraw.TryGetValue(pair.Key, out int group) && titles.TryGetValue(group, out string? title) ? title : "#" + pair.Key,
                pair.Value.TodayCount, pair.Value.TotalCount)).ToList();
        return new DrawView(groups, counts, state.FreeTickets.Count);
    }

    /// <summary>Reward type (1 item, 2 character, 3 equipment, 4 fashion) and template id to a name.</summary>
    private static Dictionary<(int, int), string> NameIndex()
    {
        Dictionary<(int, int), string> names = [];
        foreach ((string kind, int type) in new[] { ("item", 1), ("character", 2), ("equip", 3), ("fashion", 4) })
            foreach (CatalogEntry entry in PlayerEditor.Catalog(kind))
                names[(type, entry.Id)] = entry.Detail is null || type != 2 ? entry.Name : $"{entry.Name} · {entry.Detail}";
        return names;
    }

    /// <summary>Clears one research's pull history (what the game's record screen lists); pity and counts stay.</summary>
    public static OfflinePlayerBuild.Outcome ClearDrawHistory(long uid, int groupId) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: clear research history {groupId}", session =>
        {
            PlayerDrawState? state = session.player.DrawState;
            if (state is null || !state.HistoryByGroup.Remove(groupId))
                throw new EditRejected("not-found", "There is no history for that research.");
            session.player.SaveChecked();
            return 1;
        });

    /// <summary>Sets today's pull count of one research back to 0, so its daily limit opens again.</summary>
    public static OfflinePlayerBuild.Outcome ResetDrawToday(long uid, int drawId) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: research {drawId} today count reset", session =>
        {
            PlayerDrawState? state = session.player.DrawState;
            if (state is null || !state.ProgressByDrawId.TryGetValue(drawId, out PlayerDrawProgress? progress))
                throw new EditRejected("not-found", "There is no count for that research.");
            if (progress.TodayCount == 0)
                return 0;
            progress.TodayCount = 0;
            session.player.SaveChecked();
            return 1;
        });

    // ---------------- guild ----------------

    public sealed record GuildView(uint? GuildId, string? Name, int Level, int Rank, string? RankName, long JoinedAt, int Members, bool Leader,
        long JoinCooldownEnd);

    public static GuildView Guild(long uid)
    {
        Player player = Player.TryFromPlayerId(uid) ?? throw new EditRejected("no-player", $"There is no player {uid}.");
        AscNet.Common.Database.Guild? guild = AscNet.Common.Database.Guild.collection.Find(FilterDefinition<AscNet.Common.Database.Guild>.Empty).ToList()
            .FirstOrDefault(row => row.Members.ContainsKey(uid));
        long cooldown = player.GuildState?.JoinCdEnd ?? 0;
        if (guild is null)
            return new GuildView(null, null, 0, 0, null, 0, 0, false, cooldown);
        GuildMemberState member = guild.Members[uid];
        string? rankName = TableReaderV2.Parse<GuildPositionTable>().FirstOrDefault(row => row.Id == member.Rank)?.Name;
        return new GuildView(guild.Id, guild.Name, guild.Level, member.Rank, rankName, member.JoinedAt, guild.Members.Count, guild.LeaderId == uid, cooldown);
    }

    /// <summary>Ends the wait before the player can join a guild again (the game sets it after leaving one).</summary>
    public static OfflinePlayerBuild.Outcome ClearGuildCooldown(long uid) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: guild join wait cleared", session =>
        {
            GuildPlayerState state = session.player.GuildState;
            if (state.JoinCdEnd <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                throw new EditRejected("no-cooldown", "The player can already join a guild.");
            state.JoinCdEnd = 0;
            session.player.SaveChecked();
            return 1;
        });
}
