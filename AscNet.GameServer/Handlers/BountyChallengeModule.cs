using System.Collections;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Game;
using AscNet.Table.V2.share.fuben.bountychallenge;

namespace AscNet.GameServer.Handlers;

internal static class BountyChallengeModule
{
    private const int CodeNotOpen = 20301001;
    private const int CodeMonsterNotOpen = 20301002;
    private const int CodeNoDifficultyCfg = 20301005;
    private const int CodeNoMonsterCfg = 20301007;
    private const int CodeTooManyCharacters = 20301011;
    private const int CodeCharacterBeyondLimit = 20301012;
    private const int CodeRobotBeyondLimit = 20301013;
    private const int CodeDifficultyLocked = 20301016;
    private const int CodeDifficultyZero = 20301017;

    private static List<BountyChallengeActivityTable> Activities =>
        TableReaderV2.Parse<BountyChallengeActivityTable>();

    private static IReadOnlyDictionary<int, BountyChallengeMonsterTable> MonstersById =>
        TableReaderV2.GetOrBuildIndex<BountyChallengeMonsterTable, int>("Id", static x => x.Id);

    private static IReadOnlyDictionary<int, BountyChallengeMonsterTable> MonstersByStageId =>
        TableReaderV2.GetOrBuildIndex<BountyChallengeMonsterTable, int>("StageId", static x => x.StageId);

    private static List<BountyChallengeDifficultyGroupTable> Difficulties =>
        TableReaderV2.Parse<BountyChallengeDifficultyGroupTable>();

    private static List<BountyChallengeTaskTable> Tasks =>
        TableReaderV2.Parse<BountyChallengeTaskTable>();

    private static IReadOnlyDictionary<int, BountyChallengeCharacterGroupTable> CharacterGroupsById =>
        TableReaderV2.GetOrBuildIndex<BountyChallengeCharacterGroupTable, int>("Id", static x => x.Id);

    private static IReadOnlyDictionary<int, BountyChallengeTrialCharacterGroupTable> TrialCharacterGroupsById =>
        TableReaderV2.GetOrBuildIndex<BountyChallengeTrialCharacterGroupTable, int>("Id", static x => x.Id);

    private static int InitUnlockDifficulty
    {
        get
        {
            BountyChallengeConfigTable? row = TableReaderV2.Parse<BountyChallengeConfigTable>()
                .FirstOrDefault(r => r.Key == "InitUnlockDifficulty");
            if (int.TryParse(row?.Values, out int value) && value > 0)
                return value;
            return 1;
        }
    }

    internal static bool IsStage(int stageId) => MonstersByStageId.ContainsKey(stageId);

    internal static bool IsStage(uint stageId) => stageId <= int.MaxValue && MonstersByStageId.ContainsKey((int)stageId);

    private static BountyChallengeActivityTable? GetOpenActivity(long nowUnix)
    {
        BountyChallengeActivityTable? active = null;
        foreach (BountyChallengeActivityTable row in Activities)
        {
            if (row.TimeId > 0 && ActivityScheduleService.IsOpen(row.TimeId, nowUnix))
                active = row;
        }
        return active;
    }

    private static List<BountyChallengeDifficultyGroupTable> GetDifficultiesForGroup(int difficultyGroupId) =>
        Difficulties
            .Where(row => row.DifficultyGroupId == difficultyGroupId)
            .OrderBy(row => row.Difficulty)
            .ToList();

    private static BountyChallengeData EnsureState(Player player, int activityId, out bool changed)
    {
        changed = false;
        BountyChallengeData? state = player.BountyChallenge;
        if (state is null || state.ActivityId != activityId)
        {
            state = new BountyChallengeData { ActivityId = activityId };
            player.BountyChallenge = state;
            changed = true;
        }
        if (state.Monsters is null)
        {
            state.Monsters = new();
            changed = true;
        }
        return state;
    }

    private static bool IsDifficultyUnlocked(
        BountyChallengeData state,
        BountyChallengeMonsterTable monster,
        int difficultyLevel,
        List<BountyChallengeDifficultyGroupTable> groupDifficulties)
    {
        int index = groupDifficulties.FindIndex(d => d.Difficulty == difficultyLevel);
        if (index < 0)
            return false;

        // Matches XBountyChallengeAgency:GetBossDifficultyState: lowest difficulty and <= InitUnlockDifficulty are always unlocked.
        if (index == 0 || difficultyLevel <= InitUnlockDifficulty)
            return true;

        int preLevel = groupDifficulties[index - 1].Difficulty;
        return state.Monsters.TryGetValue(monster.Id.ToString(), out BountyChallengeMonsterProgress? progress)
            && progress.PassedDifficulties.Contains(preLevel);
    }

    internal static bool IsGeneralSkillClosed(Session session, uint stageId)
    {
        if (stageId > int.MaxValue || !MonstersByStageId.TryGetValue((int)stageId, out BountyChallengeMonsterTable? monster))
            return false;
        List<BountyChallengeDifficultyGroupTable> groupDifficulties = GetDifficultiesForGroup(monster.DifficultyGroupId);
        if (groupDifficulties.Count == 0)
            return false;
        BountyChallengeData? state = session.player.BountyChallenge;
        int difficultyLevel = state is not null && state.SelectedMonsterId == monster.Id && state.SelectedDifficulty > 0
            ? state.SelectedDifficulty
            : groupDifficulties[0].Difficulty;
        BountyChallengeDifficultyGroupTable? diffRow = groupDifficulties.FirstOrDefault(d => d.Difficulty == difficultyLevel);
        return diffRow is not null && diffRow.IsCloseGeneral != 0;
    }

    internal static bool HasPassedStageAtDifficulty(Player player, int stageId, int minDifficulty)
    {
        if (!MonstersByStageId.TryGetValue(stageId, out BountyChallengeMonsterTable? monster))
            return false;
        BountyChallengeData? state = player.BountyChallenge;
        if (state?.Monsters is null)
            return false;
        if (!state.Monsters.TryGetValue(monster.Id.ToString(), out BountyChallengeMonsterProgress? progress))
            return false;
        return progress.PassedDifficulties.Any(d => d >= minDifficulty);
    }

    internal static void SendStartupPushes(Session session)
    {
        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        BountyChallengeActivityTable? activity = GetOpenActivity(nowUnix);
        if (activity is null)
        {
            session.SendPush(new NotifyBountyChallengeData { ActivityId = 0 });
            session.SendPush(new NotifyBountyChallengeMonsterDifficultyState());
            return;
        }

        BountyChallengeData state = EnsureState(session.player, activity.Id, out bool changed);
        if (changed)
            session.player.Save();

        session.SendPush(new NotifyBountyChallengeData { ActivityId = activity.Id });
        session.SendPush(BuildMonsterStatePush(state));
    }

    private static NotifyBountyChallengeMonsterDifficultyState BuildMonsterStatePush(BountyChallengeData state, int? singleMonsterId = null)
    {
        NotifyBountyChallengeMonsterDifficultyState push = new();
        foreach ((string key, BountyChallengeMonsterProgress progress) in state.Monsters)
        {
            if (!int.TryParse(key, out int monsterId))
                continue;
            if (singleMonsterId.HasValue && monsterId != singleMonsterId.Value)
                continue;
            push.MonsterDifficultyState[monsterId] = new BountyChallengeMonsterDifficultyInfo
            {
                PassedDifficulties = progress.PassedDifficulties.OrderBy(d => d).ToList(),
                BestTimeCost = progress.BestTimeCost
            };
        }
        return push;
    }

    [RequestPacketHandler("BountyChallengeSelectDifficultyMonsterRequest")]
    public static void HandleSelectDifficultyMonster(Session session, Packet.Request packet)
    {
        BountyChallengeSelectDifficultyMonsterRequest req = packet.Deserialize<BountyChallengeSelectDifficultyMonsterRequest>();
        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        BountyChallengeActivityTable? activity = GetOpenActivity(nowUnix);
        if (activity is null)
        {
            session.SendResponse(new BountyChallengeSelectDifficultyMonsterResponse { Code = CodeNotOpen }, packet.Id);
            return;
        }

        if (req.Difficulty <= 0)
        {
            session.SendResponse(new BountyChallengeSelectDifficultyMonsterResponse { Code = CodeDifficultyZero }, packet.Id);
            return;
        }

        if (!MonstersById.TryGetValue(req.MonsterId, out BountyChallengeMonsterTable? monster))
        {
            session.SendResponse(new BountyChallengeSelectDifficultyMonsterResponse { Code = CodeNoMonsterCfg }, packet.Id);
            return;
        }

        if (!activity.MonsterIdList.Contains(monster.Id)
            || (monster.TimeId > 0 && !ActivityScheduleService.IsOpen(monster.TimeId, nowUnix)))
        {
            session.SendResponse(new BountyChallengeSelectDifficultyMonsterResponse { Code = CodeMonsterNotOpen }, packet.Id);
            return;
        }

        List<BountyChallengeDifficultyGroupTable> groupDifficulties = GetDifficultiesForGroup(monster.DifficultyGroupId);
        if (groupDifficulties.All(d => d.Difficulty != req.Difficulty))
        {
            session.SendResponse(new BountyChallengeSelectDifficultyMonsterResponse { Code = CodeNoDifficultyCfg }, packet.Id);
            return;
        }

        BountyChallengeData state = EnsureState(session.player, activity.Id, out _);
        if (!IsDifficultyUnlocked(state, monster, req.Difficulty, groupDifficulties))
        {
            session.SendResponse(new BountyChallengeSelectDifficultyMonsterResponse { Code = CodeDifficultyLocked }, packet.Id);
            return;
        }

        state.SelectedMonsterId = monster.Id;
        state.SelectedDifficulty = req.Difficulty;
        session.player.Save();
        session.SendResponse(new BountyChallengeSelectDifficultyMonsterResponse { Code = 0 }, packet.Id);
    }

    internal static bool TryPreparePreFight(Session session, PreFightRequest.PreFightRequestPreFightData preFight, PreFightResponse rsp, out int code)
    {
        code = 0;
        if (preFight.StageId > int.MaxValue
            || !MonstersByStageId.TryGetValue((int)preFight.StageId, out BountyChallengeMonsterTable? monster))
            return false;

        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        BountyChallengeActivityTable? activity = GetOpenActivity(nowUnix);
        if (activity is null || activity.MonsterIdList is null || !activity.MonsterIdList.Contains(monster.Id))
        {
            code = CodeNotOpen;
            return true;
        }

        if (monster.TimeId > 0 && !ActivityScheduleService.IsOpen(monster.TimeId, nowUnix))
        {
            code = CodeMonsterNotOpen;
            return true;
        }

        List<BountyChallengeDifficultyGroupTable> groupDifficulties = GetDifficultiesForGroup(monster.DifficultyGroupId);
        if (groupDifficulties.Count == 0)
        {
            code = CodeNoDifficultyCfg;
            return true;
        }

        BountyChallengeData state = EnsureState(session.player, activity.Id, out bool changed);
        int difficultyLevel = state.SelectedMonsterId == monster.Id && state.SelectedDifficulty > 0
            ? state.SelectedDifficulty
            : groupDifficulties[0].Difficulty;

        BountyChallengeDifficultyGroupTable? diffRow = groupDifficulties.FirstOrDefault(d => d.Difficulty == difficultyLevel);
        if (diffRow is null)
        {
            code = CodeNoDifficultyCfg;
            return true;
        }

        if (!IsDifficultyUnlocked(state, monster, difficultyLevel, groupDifficulties))
        {
            code = CodeDifficultyLocked;
            return true;
        }

        // Validate against the actual deployed roster (including any CurrTeamId fallback) and the request arrays.
        Dictionary<int, dynamic>? deployedNpcData = rsp.FightData?.RoleData?.FirstOrDefault()?.NpcData;
        int deployedCount = deployedNpcData is { Count: > 0 }
            ? deployedNpcData.Count
            : (preFight.CardIds?.Count(id => id > 0) ?? 0) + (preFight.RobotIds?.Count(id => id > 0) ?? 0);
        if (diffRow.CharacterMaximumNum > 0 && deployedCount > diffRow.CharacterMaximumNum)
        {
            code = CodeTooManyCharacters;
            return true;
        }

        // Validate owned characters against SelectableCharacterGroupId and trial robots against TrialCharacterGroupId.
        HashSet<int>? allowedCharacters = null;
        HashSet<int> allowedRobots = new();
        if (diffRow.SelectableCharacterGroupId > 0
            && CharacterGroupsById.TryGetValue(diffRow.SelectableCharacterGroupId, out BountyChallengeCharacterGroupTable? charGroup))
        {
            List<int> list = charGroup.CharacterIdList.Where(id => id > 0).ToList();
            if (list.Count > 0)
                allowedCharacters = list.ToHashSet();
        }
        if (diffRow.TrialCharacterGroupId > 0
            && TrialCharacterGroupsById.TryGetValue(diffRow.TrialCharacterGroupId, out BountyChallengeTrialCharacterGroupTable? trialGroup))
        {
            foreach (int rid in trialGroup.RobotIdList)
            {
                if (rid > 0)
                    allowedRobots.Add(rid);
            }
        }

        if (deployedNpcData is { Count: > 0 })
        {
            foreach (dynamic npc in deployedNpcData.Values)
            {
                bool isRobot = npc.IsRobot;
                if (isRobot)
                {
                    int robotId = (int)npc.RobotId;
                    if (allowedRobots.Count > 0 && !allowedRobots.Contains(robotId))
                    {
                        code = CodeRobotBeyondLimit;
                        return true;
                    }
                }
                else
                {
                    int charId = (int)((CharacterData)npc.Character).Id;
                    if (allowedCharacters is not null && !allowedCharacters.Contains(charId))
                    {
                        code = CodeCharacterBeyondLimit;
                        return true;
                    }
                }
            }
        }
        else
        {
            if (allowedCharacters is not null && preFight.CardIds is not null
                && preFight.CardIds.Any(id => id > 0 && !allowedCharacters.Contains((int)id)))
            {
                code = CodeCharacterBeyondLimit;
                return true;
            }
            if (allowedRobots.Count > 0 && preFight.RobotIds is not null
                && preFight.RobotIds.Any(id => id > 0 && !allowedRobots.Contains(id)))
            {
                code = CodeRobotBeyondLimit;
                return true;
            }
        }

        if (state.SelectedMonsterId != monster.Id || state.SelectedDifficulty != difficultyLevel)
        {
            state.SelectedMonsterId = monster.Id;
            state.SelectedDifficulty = difficultyLevel;
            changed = true;
        }
        if (changed)
            session.player.Save();

        rsp.FightData ??= new();
        if (diffRow.FightEventIdList is { Count: > 0 })
        {
            rsp.FightData.EventIds ??= new();
            foreach (int eventId in diffRow.FightEventIdList)
            {
                if (eventId > 0)
                    rsp.FightData.EventIds.Add((dynamic)eventId);
            }
        }

        // Behavior 30163415..30163418 reads boss stats and ALL difficulties' tasks for the monster
        // (1-based indices 2, 4, 6 are the Hard/Nightmare/Inferno bonus challenge tasks).
        List<int> allTaskIds = new();
        List<int> allTaskSchedules = new();
        HashSet<int> claimedTasks = session.GetClaimedTaskIds();
        foreach (BountyChallengeDifficultyGroupTable groupDiff in groupDifficulties)
        {
            List<BountyChallengeTaskTable> diffTasks = Tasks
                .Where(t => t.TaskGroupId == groupDiff.TaskGroupId && t.TaskId > 0)
                .OrderByDescending(t => t.Priority)
                .ThenBy(t => t.Id)
                .ToList();
            for (int i = 0; i < diffTasks.Count; i++)
            {
                int taskId = diffTasks[i].TaskId;
                allTaskIds.Add(taskId);
                bool done = claimedTasks.Contains(taskId)
                    || session.player.MissionProgress.ConditionCounters.GetValueOrDefault(taskId) > 0
                    || (i == 0 && HasPassedStageAtDifficulty(session.player, monster.StageId, groupDiff.Difficulty));
                allTaskSchedules.Add(done ? 1 : 0);
            }
        }

        Dictionary<string, string> stageParams = rsp.FightData.StageParams as Dictionary<string, string>
            ?? new Dictionary<string, string>();
        stageParams["BountyChallengeMonsterHp"] = diffRow.MonsterHp.ToString();
        stageParams["BountyChallengeMonsterAtk"] = diffRow.MonsterAtk.ToString();
        stageParams["BountyChallengeMonsterEndure"] = diffRow.MonsterEndure.ToString();
        stageParams["BountyChallengeTaskId"] = "[" + string.Join(",", allTaskIds) + "]";
        stageParams["BountyChallengeTaskSchedule"] = "[" + string.Join(",", allTaskSchedules) + "]";
        rsp.FightData.StageParams = stageParams;

        return true;
    }

    private static Dictionary<int, int> ParseIntToIntRecord(object? raw)
    {
        Dictionary<int, int> result = new();
        if (raw is not IDictionary dict)
            return result;
        foreach (DictionaryEntry entry in dict)
        {
            if (entry.Key is null || entry.Value is null)
                continue;
            try
            {
                int key = Convert.ToInt32(entry.Key);
                int val = Convert.ToInt32(entry.Value);
                result[key] = val;
            }
            catch
            {
                // Ignore non-integer custom records.
            }
        }
        return result;
    }

    internal static void OnFightSettled(Session session, FightSettleResult result)
    {
        if (!result.IsWin || result.StageId > int.MaxValue)
            return;
        int stageId = (int)result.StageId;
        if (!MonstersByStageId.TryGetValue(stageId, out BountyChallengeMonsterTable? monster))
            return;

        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        BountyChallengeActivityTable? activity = GetOpenActivity(nowUnix);
        if (activity is null)
            return;

        List<BountyChallengeDifficultyGroupTable> groupDifficulties = GetDifficultiesForGroup(monster.DifficultyGroupId);
        if (groupDifficulties.Count == 0)
            return;

        BountyChallengeData state = EnsureState(session.player, activity.Id, out _);
        int difficultyLevel = state.SelectedMonsterId == monster.Id && state.SelectedDifficulty > 0
            ? state.SelectedDifficulty
            : groupDifficulties[0].Difficulty;

        BountyChallengeDifficultyGroupTable? diffRow = groupDifficulties.FirstOrDefault(d => d.Difficulty == difficultyLevel);
        if (diffRow is null)
            return;

        string key = monster.Id.ToString();
        if (!state.Monsters.TryGetValue(key, out BountyChallengeMonsterProgress? progress))
        {
            progress = new BountyChallengeMonsterProgress();
            state.Monsters[key] = progress;
        }

        if (!progress.PassedDifficulties.Contains(difficultyLevel))
        {
            progress.PassedDifficulties.Add(difficultyLevel);
            progress.PassedDifficulties.Sort();
        }

        if (diffRow.IsHide != 0)
        {
            int elapsedSeconds = result.SettleFrame > 0
                ? Math.Max(1, (int)(result.SettleFrame / 60))
                : 1;
            if (progress.BestTimeCost <= 0 || elapsedSeconds < progress.BestTimeCost)
                progress.BestTimeCost = elapsedSeconds;
        }

        session.player.Save();
        session.SendPush(BuildMonsterStatePush(state, monster.Id));

        // 124001: Params = [count, characterId, stageId, difficulty]
        TaskModule.AddEventConditionProgress(session, 124001, 1,
            c => c.Params.Count >= 4 && c.Params[2] == stageId && difficultyLevel >= c.Params[3]);

        // 124002: Params = [count, stageId, difficulty, challengeKey] — set in IntToIntRecord by Behavior nodes 910439/910444/910449.
        Dictionary<int, int> records = ParseIntToIntRecord(result.IntToIntRecord);
        if (records.Count > 0)
        {
            TaskModule.AddEventConditionProgress(session, 124002, 1,
                c => c.Params.Count >= 4 && c.Params[1] == stageId && difficultyLevel >= c.Params[2]
                    && records.GetValueOrDefault(c.Params[3]) > 0);
        }
    }
}
