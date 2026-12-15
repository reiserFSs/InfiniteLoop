using System.Collections.Concurrent;
using System.Globalization;
using AscNet.Common.Database;
using AscNet.Common.Database.Models;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.Table.V2.client.race;
using AscNet.Table.V2.share.race;
using AscNet.Table.V2.share.reward;
using MessagePack;
using MongoDB.Driver;

namespace AscNet.GameServer.Handlers
{
    // Stellar Rush (Race) mode handlers and deterministic simulation policy.
    // AscNet missing-retail policy: because retail RaceRound etcd configs, live race physics frames,
    // support-rate aggregators, and event-record feeds are server-side only, this module synthesizes
    // deterministic round schedules, race outcomes, support rates, rankings, and news records from
    // the authoritative share/race/* and client/race/* tables plus persisted player state.
    public static class RaceModule
    {
        private const int SuccessCode = 0;
        private const int ParamsErrorCode = 5;

        // Authentic CodeText.tsv error codes for Race (20320001..20320084).
        private const int RaceActivityNotOpen = 20320001;
        private const int RaceActivityNotExist = 20320002;
        private const int RaceRoundNotOpen = 20320003;
        private const int RaceRoundNotEnd = 20320005;
        private const int RaceRoundConfigNotExist = 20320006;
        private const int RaceGuessTimeEnd = 20320008;
        private const int RaceGuessIdNotConfig = 20320014;
        private const int RaceRoundNotSupportGuess = 20320015;
        private const int RaceNotSupportGuess = 20320016;
        private const int RaceGlobalGuessTimeEnd = 20320017;
        private const int RaceCharacterNotExist = 20320018;
        private const int RaceNotAllMatchEnd = 20320019;
        private const int RaceHasGainThisGuess = 20320021;
        private const int RaceGuessNotExistOpt = 20320022;
        private const int RaceRepeatGainSkin = 20320025;
        private const int RaceNotConfigSkinReward = 20320026;
        private const int RaceNotInGuild = 20320027;
        private const int RaceReportNotExist = 20320029;
        private const int RaceNotFoundGuessType = 20320031;
        private const int RaceNotSelectCharacter = 20320032;
        private const int RaceSelectCharacterError = 20320033;
        private const int RaceSelectOptError = 20320034;
        private const int RaceNotExistReward = 20320055;
        private const int RaceTitleTemplateNotFound = 20320072;
        private const int RaceTitleNotUnlock = 20320073;
        private const int RaceTitleWearLimitExceed = 20320074;
        private const int RaceTitleWearRepeat = 20320075;
        private const int RaceTitleCanNotWear = 20320076;
        private const int RaceTitleWearGroupRepeat = 20320077;
        private const int RaceDanmakuNotRegistered = 20320079;
        private const int RaceDanmakuTemplateNotFound = 20320080;
        private const int RaceDanmakuRaceIdNotMatch = 20320081;

        private const int AllMatchFinishedRoundId = -1;
        private const long SeasonLengthSeconds = 14L * 24 * 60 * 60;
        private const long RoundIntervalSeconds = 24L * 60 * 60;
        private const long RoundLiveDurationSeconds = 10L * 60;

        // Test-overridable clock for deterministic schedule and settlement verification.
        internal static Func<DateTimeOffset> UtcNow = () => DateTimeOffset.UtcNow;

        private static readonly ConcurrentDictionary<long, Session> LiveSessions = new();
        private static readonly object DanmakuLock = new();
        private static readonly Dictionary<(long SeasonIndex, int RoundId, int RangeId, int DanmakuId), int> DanmakuCounts = new();
        private static readonly Dictionary<(long SeasonIndex, int RoundId), int> DanmakuRoundTotals = new();

        private static readonly Lazy<RaceTables> Tables = new(LoadTables);

        private sealed class RaceTables
        {
            public required RaceActivityTable? Activity { get; init; }
            public required Dictionary<int, RaceRoundClientTable> Rounds { get; init; }
            public required List<RaceRoundClientTable> OrderedRounds { get; init; }
            public required Dictionary<int, RaceRoundPointGroupAutoTable> PointGroups { get; init; }
            public required Dictionary<int, RaceCharacterGroupAutoTable> CharacterGroups { get; init; }
            public required Dictionary<int, RaceCharacterTable> Characters { get; init; }
            public required Dictionary<int, RaceTeamTable> Teams { get; init; }
            public required Dictionary<int, int> CharacterToTeamId { get; init; }
            public required Dictionary<int, int> PointByRank { get; init; }
            public required Dictionary<int, RaceGuessTable> Guesses { get; init; }
            public required Dictionary<int, RaceGuessTypeTable> GuessTypes { get; init; }
            public required Dictionary<int, RaceGuessOptionTable> GuessOptions { get; init; }
            public required Dictionary<int, int> TeamOptionByTeamId { get; init; }
            public required int RegularCharGuessId { get; init; }
            public required int FinalCharGuessId { get; init; }
            public required int RegularTeamGuessId { get; init; }
            public required int FinalTeamGuessId { get; init; }
            public required List<int> SpecialGuessIds { get; init; }
            public required int GuessCorrectTitleId { get; init; }
            public required int DefaultMapId { get; init; }
            public required Dictionary<int, Dictionary<int, RaceTitleTable>> TitlesByIdAndLevel { get; init; }
            public required Dictionary<int, RaceTitleTable> CharacterTitles { get; init; }
            public required Dictionary<int, RaceDanmakuTable> Danmakus { get; init; }
            public required Dictionary<int, XRaceTimeLineConfigProtocol> Timelines { get; init; }
            public required List<RaceHomeNewsTable> HomeNews { get; init; }
            public required Dictionary<string, string> ConfigValues { get; init; }
            public required Dictionary<int, RewardTable> Rewards { get; init; }
            public required Dictionary<int, RewardGoodsTable> RewardGoods { get; init; }
        }

        private sealed class SimulatedRoundOutcome
        {
            public required int RoundId { get; init; }
            public required RaceRoundResult RoundResult { get; init; }
            public required List<int> Participants { get; init; }
            public required Dictionary<int, int> CharacterRoundRank { get; init; }
            public required Dictionary<int, int> CharacterRoundTimeMs { get; init; }
            public required Dictionary<int, int> CharacterRoundSpeed { get; init; }
            public required Dictionary<int, int> CharacterRoundStatTimes { get; init; }
            public required int WinningTeamOptionId { get; init; }
        }

        private static RaceTables LoadTables()
        {
            List<RaceActivityTable> activities = TableReaderV2.Parse<RaceActivityTable>();
            RaceActivityTable? activity = activities.OrderByDescending(x => x.Id).FirstOrDefault();

            List<RaceRoundClientTable> orderedRounds = TableReaderV2.Parse<RaceRoundClientTable>()
                .OrderBy(x => x.Id)
                .ToList();
            Dictionary<int, RaceRoundClientTable> rounds = orderedRounds.ToDictionary(x => x.Id);

            Dictionary<int, RaceRoundPointGroupAutoTable> pointGroups = TableReaderV2.Parse<RaceRoundPointGroupAutoTable>()
                .ToDictionary(x => x.Id);
            Dictionary<int, RaceCharacterGroupAutoTable> characterGroups = TableReaderV2.Parse<RaceCharacterGroupAutoTable>()
                .ToDictionary(x => x.Id);
            Dictionary<int, RaceCharacterTable> characters = TableReaderV2.Parse<RaceCharacterTable>()
                .ToDictionary(x => x.Id);

            Dictionary<int, RaceTeamTable> teams = TableReaderV2.Parse<RaceTeamTable>()
                .ToDictionary(x => x.Id);
            Dictionary<int, int> characterToTeam = new();
            foreach (RaceTeamTable team in teams.Values.OrderBy(x => x.Id))
            {
                foreach (int charId in team.Characters)
                {
                    if (charId > 0)
                        characterToTeam.TryAdd(charId, team.Id);
                }
            }

            Dictionary<int, int> pointByRank = TableReaderV2.Parse<RacePointTable>()
                .ToDictionary(x => x.Id, x => x.GetPoint);

            Dictionary<int, RaceGuessTable> guesses = TableReaderV2.Parse<RaceGuessTable>()
                .ToDictionary(x => x.Id);
            Dictionary<int, RaceGuessTypeTable> guessTypes = TableReaderV2.Parse<RaceGuessTypeTable>()
                .ToDictionary(x => x.Id);
            Dictionary<int, RaceGuessOptionTable> guessOptions = TableReaderV2.Parse<RaceGuessOptionTable>()
                .ToDictionary(x => x.Id);

            Dictionary<int, int> teamOptionByTeamId = guessOptions.Values
                .Where(o => o.FixValue > 0)
                .GroupBy(o => o.FixValue)
                .ToDictionary(g => g.Key, g => g.OrderBy(o => o.Id).First().Id);

            List<RaceGuessTable> charGuesses = guesses.Values
                .Where(g => g.GuessType == 14)
                .OrderBy(g => g.Id)
                .ToList();
            int regularCharGuessId = charGuesses.FirstOrDefault()?.Id ?? 0;
            int finalCharGuessId = charGuesses.LastOrDefault()?.Id ?? regularCharGuessId;

            List<RaceGuessTable> teamGuesses = guesses.Values
                .Where(g => g.GuessType == 51)
                .OrderBy(g => g.AddTeamTitleLevel)
                .ThenBy(g => g.Id)
                .ToList();
            int regularTeamGuessId = teamGuesses.FirstOrDefault()?.Id ?? 0;
            int finalTeamGuessId = teamGuesses.LastOrDefault()?.Id ?? regularTeamGuessId;

            List<int> specialGuessIds = guesses.Values
                .Where(g => g.GuessType != 14 && g.GuessType != 51)
                .OrderBy(g => g.Id)
                .Select(g => g.Id)
                .ToList();

            Dictionary<int, Dictionary<int, RaceTitleTable>> titlesByIdAndLevel = new();
            Dictionary<int, RaceTitleTable> characterTitles = new();
            int guessCorrectTitleId = 0;
            foreach (RaceTitleTable row in TableReaderV2.Parse<RaceTitleTable>())
            {
                if (!titlesByIdAndLevel.TryGetValue(row.TitleId, out Dictionary<int, RaceTitleTable>? levels))
                {
                    levels = new Dictionary<int, RaceTitleTable>();
                    titlesByIdAndLevel[row.TitleId] = levels;
                }
                levels[row.Level] = row;
                if (row.Type == RaceTitleType.Wear && row.CharacterId > 0 && row.Level == 1)
                    characterTitles.TryAdd(row.CharacterId, row);
                if (row.Type == RaceTitleType.Guess && (guessCorrectTitleId == 0 || row.TitleId < guessCorrectTitleId))
                    guessCorrectTitleId = row.TitleId;
            }
            int defaultMapId = orderedRounds.Select(r => r.MapId).FirstOrDefault(m => m > 0);

            Dictionary<int, RaceDanmakuTable> danmakus = TableReaderV2.Parse<RaceDanmakuTable>()
                .ToDictionary(x => x.Id);

            Dictionary<int, XRaceTimeLineConfigProtocol> timelines = new();
            foreach (RaceTimelineTable row in TableReaderV2.Parse<RaceTimelineTable>())
            {
                timelines[row.Id] = new XRaceTimeLineConfigProtocol
                {
                    Id = row.Id,
                    MatchId = row.MatchId,
                    Time = row.Time,
                    Type = row.Type,
                    CamChangeTime = row.CamChangeTime,
                    FollowTarget = row.FollowTarget.ToList(),
                    LookAtTarget = row.LookAtTarget.ToList(),
                    Position = row.Position.Select(v => (float)v).ToList(),
                    EulerAngles = row.EulerAngles.Select(v => (float)v).ToList(),
                    CueId = row.CueId,
                    CueBreak = row.CueBreak,
                    Text = row.Text ?? string.Empty,
                    DamakuID = row.DamakuID,
                    DamakuCount = row.DamakuCount
                };
            }

            List<RaceHomeNewsTable> homeNews = TableReaderV2.Parse<RaceHomeNewsTable>()
                .OrderBy(x => x.Id)
                .ToList();

            Dictionary<string, string> configValues = new(StringComparer.Ordinal);
            foreach (RaceConfigTable row in TableReaderV2.Parse<RaceConfigTable>())
            {
                if (!string.IsNullOrEmpty(row.Key) && !string.IsNullOrEmpty(row.Param))
                    configValues[row.Key] = row.Param;
            }

            Dictionary<int, RewardTable> rewards = TableReaderV2.Parse<RewardTable>().ToDictionary(x => x.Id);
            Dictionary<int, RewardGoodsTable> rewardGoods = TableReaderV2.Parse<RewardGoodsTable>().ToDictionary(x => x.Id);

            return new RaceTables
            {
                Activity = activity,
                Rounds = rounds,
                OrderedRounds = orderedRounds,
                PointGroups = pointGroups,
                CharacterGroups = characterGroups,
                Characters = characters,
                Teams = teams,
                CharacterToTeamId = characterToTeam,
                PointByRank = pointByRank,
                Guesses = guesses,
                GuessTypes = guessTypes,
                GuessOptions = guessOptions,
                TeamOptionByTeamId = teamOptionByTeamId,
                RegularCharGuessId = regularCharGuessId,
                FinalCharGuessId = finalCharGuessId,
                RegularTeamGuessId = regularTeamGuessId,
                FinalTeamGuessId = finalTeamGuessId,
                SpecialGuessIds = specialGuessIds,
                GuessCorrectTitleId = guessCorrectTitleId,
                DefaultMapId = defaultMapId,
                TitlesByIdAndLevel = titlesByIdAndLevel,
                CharacterTitles = characterTitles,
                Danmakus = danmakus,
                Timelines = timelines,
                HomeNews = homeNews,
                ConfigValues = configValues,
                Rewards = rewards,
                RewardGoods = rewardGoods
            };
        }

        #region Public Integration Helpers

        // Pushes the 3 mandatory Race login notifications required by XRaceAgency:IsInActivity().
        public static void SendLoginNotifies(Session session)
        {
            if (session.player is null)
                return;

            RaceTables tables = Tables.Value;
            if (tables.Activity is null)
                return;

            DateTimeOffset now = UtcNow();
            Dictionary<int, RaceRoundEtcdConfig> roundConfigs = BuildRoundConfigs(now);
            int curRoundId = ResolveCurrentRoundId(roundConfigs, now);
            RaceData data = LoadOrRolloverPlayerData(session.player.PlayerData.Id, tables.Activity.Id, now);

            session.SendPush(new NotifyRaceRoundConfig
            {
                RaceRoundConfigDict = roundConfigs
            });
            session.SendPush(new NotifyRaceTimelineConfig
            {
                RaceTimelineConfigDict = new Dictionary<int, XRaceTimeLineConfigProtocol>(tables.Timelines)
            });
            session.SendPush(new NotifyRacePlayerDataDb
            {
                RaceDataDb = BuildDataDbDto(data, roundConfigs, now),
                RoundId = curRoundId
            });
        }

        // AscNet missing-retail policy: emits TimeLimit control windows for RaceActivity.TimeId (50950).
        public static IEnumerable<TimeLimitCtrlConfigList> BuildTimeLimits(DateTimeOffset now)
        {
            RaceTables tables = Tables.Value;
            if (tables.Activity is null || tables.Activity.TimeId <= 0)
                yield break;

            (long seasonStart, long seasonEnd) = GetSeasonWindow(now);
            yield return new TimeLimitCtrlConfigList
            {
                Id = tables.Activity.TimeId,
                StartTime = seasonStart,
                EndTime = seasonEnd
            };

            if (tables.Activity.MatchGuessTime > 0 && tables.Activity.MatchGuessTime != tables.Activity.TimeId)
            {
                yield return new TimeLimitCtrlConfigList
                {
                    Id = tables.Activity.MatchGuessTime,
                    StartTime = seasonStart,
                    EndTime = seasonEnd
                };
            }
        }

        // Builds the player's current XRaceTitle snapshot for ActivityChat bubbles and leaderboards.
        public static XRaceTitle? BuildPlayerRaceTitleSnapshot(long playerId)
        {
            RaceTables tables = Tables.Value;
            if (tables.Activity is null)
                return null;

            RaceData? data = RaceData.Reload(playerId);
            if (data is null)
                return null;

            return BuildRaceTitleDto(data);
        }

        public static void ClearLiveSession(long playerId)
        {
            LiveSessions.TryRemove(playerId, out _);
        }

        internal static void ResetTransientStateForTests()
        {
            LiveSessions.Clear();
            lock (DanmakuLock)
            {
                DanmakuCounts.Clear();
                DanmakuRoundTotals.Clear();
            }
        }

        private static RaceData LoadOrRolloverPlayerData(long playerId, int activityId, DateTimeOffset now)
        {
            long seasonIndex = GetSeasonIndex(now);
            (long seasonStart, _) = GetSeasonWindow(now);
            RaceData data = RaceData.FromPlayerId(playerId, activityId);

            if (data.SeasonIndex != seasonIndex || data.SeasonStart != seasonStart)
            {
                if (data.SeasonIndex != 0)
                {
                    data.RoundGuesses.Clear();
                    data.GlobalGuesses.Clear();
                    data.IsSeeGlobal = false;
                    data.Score = 0;
                }
                data.SeasonIndex = seasonIndex;
                data.SeasonStart = seasonStart;
                data.Save();
            }

            return data;
        }

        #endregion

        #region Schedule and Deterministic Simulation (AscNet Policy)

        // AscNet missing-retail policy: 14-day rolling season anchored to Unix epoch UTC 00:00.
        internal static long GetSeasonIndex(DateTimeOffset now)
        {
            long nowUnix = now.ToUnixTimeSeconds();
            return nowUnix >= 0
                ? nowUnix / SeasonLengthSeconds
                : (nowUnix - SeasonLengthSeconds + 1) / SeasonLengthSeconds;
        }

        internal static (long StartUnix, long EndUnix) GetSeasonWindow(DateTimeOffset now)
        {
            long seasonIndex = GetSeasonIndex(now);
            long start = seasonIndex * SeasonLengthSeconds;
            return (start, start + SeasonLengthSeconds);
        }

        // AscNet missing-retail policy: synthesize etcd RaceRoundConfigDict for all 11 client rounds.
        internal static Dictionary<int, RaceRoundEtcdConfig> BuildRoundConfigs(DateTimeOffset now)
        {
            RaceTables tables = Tables.Value;
            int activityId = tables.Activity?.Id ?? 0;
            (long seasonStart, _) = GetSeasonWindow(now);

            Dictionary<int, int> roundToPointGroup = new();
            foreach (RaceRoundPointGroupAutoTable group in tables.PointGroups.Values.OrderBy(x => x.Id))
            {
                foreach (int roundId in group.RoundIds)
                {
                    if (roundId > 0)
                        roundToPointGroup[roundId] = group.Id;
                }
            }

            List<int> pointGroupLastRounds = tables.PointGroups.Values
                .OrderBy(x => x.Id)
                .Select(g => g.RoundIds.LastOrDefault(id => id > 0))
                .Where(id => id > 0)
                .ToList();

            List<int> knockoutRoundIds = tables.OrderedRounds
                .Where(r => !roundToPointGroup.ContainsKey(r.Id) && r.EndShowType != 2)
                .Select(r => r.Id)
                .ToList();

            Dictionary<int, RaceRoundEtcdConfig> configs = new();
            int orderIndex = 0;
            foreach (RaceRoundClientTable round in tables.OrderedRounds)
            {
                bool isPointsRace = roundToPointGroup.TryGetValue(round.Id, out int pointGroupId);
                bool isFinal = !isPointsRace && round.EndShowType == 2;
                int typeId = isPointsRace ? RaceFormat.PointsRace : RaceFormat.Eliminator;

                int characterGroupId = 0;
                int promotionNum;
                List<int> fromRoundIds = new();

                if (isPointsRace)
                {
                    characterGroupId = tables.CharacterGroups.ContainsKey(pointGroupId) ? pointGroupId : 1;
                    promotionNum = 4;
                }
                else if (isFinal)
                {
                    fromRoundIds = knockoutRoundIds.ToList();
                    promotionNum = 1;
                }
                else
                {
                    int knockoutIdx = knockoutRoundIds.IndexOf(round.Id);
                    if (knockoutIdx == 0 && pointGroupLastRounds.Count >= 2)
                        fromRoundIds = [pointGroupLastRounds[0], pointGroupLastRounds[1]];
                    else if (knockoutIdx == 1 && pointGroupLastRounds.Count >= 4)
                        fromRoundIds = [pointGroupLastRounds[2], pointGroupLastRounds[3]];
                    else
                        fromRoundIds = pointGroupLastRounds.Take(2).ToList();
                    promotionNum = 4;
                }

                List<int> roundGuesses = BuildGuessesForRound(round.Id, isFinal, tables);
                // Space rounds daily starting 12h after season start so round 1 begins in guess window.
                long startTimeLong = seasonStart + (RoundIntervalSeconds / 2) + (orderIndex * RoundIntervalSeconds);
                orderIndex++;

                configs[round.Id] = new RaceRoundEtcdConfig
                {
                    Id = round.Id,
                    TypeId = typeId,
                    StartTimeId = 0,
                    CharacterGroupId = characterGroupId,
                    PromotionNum = promotionNum,
                    FromRoundIds = fromRoundIds,
                    Guess = roundGuesses,
                    PointGroupId = isPointsRace ? pointGroupId : 0,
                    Seed = activityId * 1000 + round.Id,
                    MapId = round.MapId > 0 ? round.MapId : tables.DefaultMapId,
                    StartTimeLong = startTimeLong
                };
            }

            return configs;
        }

        private static List<int> BuildGuessesForRound(int roundId, bool isFinal, RaceTables tables)
        {
            List<int> result = new();
            int charGuessId = isFinal ? tables.FinalCharGuessId : tables.RegularCharGuessId;
            int teamGuessId = isFinal ? tables.FinalTeamGuessId : tables.RegularTeamGuessId;
            if (charGuessId > 0 && tables.Guesses.ContainsKey(charGuessId))
                result.Add(charGuessId);
            if (teamGuessId > 0 && tables.Guesses.ContainsKey(teamGuessId))
                result.Add(teamGuessId);

            if (tables.SpecialGuessIds.Count > 0)
            {
                int specialGuessId = tables.SpecialGuessIds[(roundId - 1) % tables.SpecialGuessIds.Count];
                if (tables.Guesses.ContainsKey(specialGuessId))
                    result.Add(specialGuessId);
            }

            return result;
        }

        private static List<int> ResolveGlobalGuessIds(RaceTables tables)
        {
            List<int> ids = new();
            // AscNet missing-retail policy: 7.0 RaceActivity.MatchGuess is blank, so bind Grand Final championship guesses.
            if (tables.FinalCharGuessId > 0 && tables.Guesses.ContainsKey(tables.FinalCharGuessId))
                ids.Add(tables.FinalCharGuessId);
            if (tables.FinalTeamGuessId > 0 && tables.Guesses.ContainsKey(tables.FinalTeamGuessId))
                ids.Add(tables.FinalTeamGuessId);
            return ids;
        }

        private static bool IsRoundFinished(RaceRoundEtcdConfig config, long nowUnix)
            => nowUnix >= config.StartTimeLong + RoundLiveDurationSeconds;

        internal static int ResolveCurrentRoundId(Dictionary<int, RaceRoundEtcdConfig> roundConfigs, DateTimeOffset now)
        {
            long nowUnix = now.ToUnixTimeSeconds();
            foreach (RaceRoundEtcdConfig config in roundConfigs.Values.OrderBy(x => x.StartTimeLong).ThenBy(x => x.Id))
            {
                if (!IsRoundFinished(config, nowUnix))
                    return config.Id;
            }
            return AllMatchFinishedRoundId;
        }

        private static Dictionary<int, SimulatedRoundOutcome> SimulateAllRounds(
            Dictionary<int, RaceRoundEtcdConfig> roundConfigs)
        {
            RaceTables tables = Tables.Value;
            Dictionary<int, SimulatedRoundOutcome> outcomes = new();

            // Cumulative group state for PointsRace groups: groupId -> charId -> (totalPoints, totalTimeMs).
            Dictionary<int, Dictionary<int, (int Points, int TimeMs)>> groupTotals = new();

            foreach (RaceRoundEtcdConfig config in roundConfigs.Values.OrderBy(x => x.StartTimeLong).ThenBy(x => x.Id))
            {
                List<int> participants = ResolveRoundParticipants(config, outcomes, tables);
                List<RaceCharacterTrackInfo> tracks = BuildTrackOrder(participants, config.Seed);

                List<(int CharacterId, int TimeMs, int Speed, int StatTimes)> scored = new(participants.Count);
                foreach (int charId in participants)
                {
                    RaceCharacterTable? character = tables.Characters.GetValueOrDefault(charId);
                    int lineSpeed = character?.LineSpeed ?? 50000;
                    int curveSpeed = character?.CurveSpeed ?? 50000;
                    int lineAcc = character?.LineAcc ?? 40000;
                    int curveAcc = character?.CurveAcc ?? 40000;
                    int luck = character?.LuckWeight ?? 300;

                    uint hash = DeterministicHash(config.Seed, charId);
                    int varianceMs = (int)(hash % 14000);
                    int perfScore = (lineSpeed + curveSpeed) / 2 + (lineAcc + curveAcc) / 8 + luck * 8;
                    int timeMs = Math.Clamp(185000 - (perfScore / 2) + varianceMs, 115000, 195000);
                    int speed = Math.Clamp(260 + (perfScore / 1500) + (int)((hash >> 8) % 35), 240, 340);
                    int statTimes = 1 + (int)((hash >> 16) % 12);
                    scored.Add((charId, timeMs, speed, statTimes));
                }

                scored.Sort((a, b) =>
                {
                    int cmp = a.TimeMs.CompareTo(b.TimeMs);
                    return cmp != 0 ? cmp : a.CharacterId.CompareTo(b.CharacterId);
                });

                Dictionary<int, int> roundRank = new();
                Dictionary<int, int> roundTime = new();
                Dictionary<int, int> roundSpeed = new();
                Dictionary<int, int> roundStatTimes = new();
                for (int i = 0; i < scored.Count; i++)
                {
                    int rank = i + 1;
                    roundRank[scored[i].CharacterId] = rank;
                    roundTime[scored[i].CharacterId] = scored[i].TimeMs;
                    roundSpeed[scored[i].CharacterId] = scored[i].Speed;
                    roundStatTimes[scored[i].CharacterId] = scored[i].StatTimes;
                }

                List<List<int>> rankRows = new(scored.Count);
                List<int> promoted;
                List<int> eliminated;

                if (config.TypeId == RaceFormat.PointsRace)
                {
                    if (!groupTotals.TryGetValue(config.PointGroupId, out Dictionary<int, (int Points, int TimeMs)>? totals))
                    {
                        totals = new Dictionary<int, (int Points, int TimeMs)>();
                        groupTotals[config.PointGroupId] = totals;
                    }

                    for (int i = 0; i < scored.Count; i++)
                    {
                        int rank = i + 1;
                        int charId = scored[i].CharacterId;
                        int roundPts = tables.PointByRank.GetValueOrDefault(rank, 0);
                        (int prevPts, int prevTime) = totals.GetValueOrDefault(charId, (0, 0));
                        totals[charId] = (prevPts + roundPts, prevTime + scored[i].TimeMs);
                    }

                    List<int> outOrder = scored
                        .Select(s => s.CharacterId)
                        .OrderByDescending(id => totals[id].Points)
                        .ThenBy(id => totals[id].TimeMs)
                        .ThenBy(id => id)
                        .ToList();
                    Dictionary<int, int> outRankByChar = new();
                    for (int i = 0; i < outOrder.Count; i++)
                        outRankByChar[outOrder[i]] = i + 1;

                    for (int i = 0; i < scored.Count; i++)
                    {
                        int inRank = i + 1;
                        int charId = scored[i].CharacterId;
                        (int cumPts, int cumTime) = totals[charId];
                        int outRank = outRankByChar[charId];
                        rankRows.Add([inRank, charId, cumTime, cumPts, outRank]);
                    }

                    int promoCount = Math.Min(config.PromotionNum, outOrder.Count);
                    promoted = outOrder.Take(promoCount).ToList();
                    eliminated = outOrder.Skip(promoCount).ToList();
                }
                else
                {
                    for (int i = 0; i < scored.Count; i++)
                    {
                        int rank = i + 1;
                        rankRows.Add([rank, scored[i].CharacterId, scored[i].TimeMs]);
                    }

                    int promoCount = Math.Min(config.PromotionNum, scored.Count);
                    promoted = scored.Take(promoCount).Select(s => s.CharacterId).ToList();
                    eliminated = scored.Skip(promoCount).Select(s => s.CharacterId).ToList();
                }

                // Determine winning team option from top racer's team via RaceGuessOption.FixValue.
                int winnerCharId = scored.Count > 0 ? scored[0].CharacterId : 0;
                int winningTeamId = tables.CharacterToTeamId.GetValueOrDefault(winnerCharId, 1);
                int winningTeamOptionId = tables.TeamOptionByTeamId.GetValueOrDefault(
                    winningTeamId,
                    tables.TeamOptionByTeamId.Values.FirstOrDefault());

                RaceRoundResult roundResult = new()
                {
                    RoundId = config.Id,
                    RankResult = rankRows,
                    Time = scored.Count > 0 ? scored[^1].TimeMs : 150000,
                    EnterRaceCharacterIds = tracks,
                    PromotionCharacterIds = promoted,
                    LoseCharacterIds = eliminated
                };

                outcomes[config.Id] = new SimulatedRoundOutcome
                {
                    RoundId = config.Id,
                    RoundResult = roundResult,
                    Participants = participants,
                    CharacterRoundRank = roundRank,
                    CharacterRoundTimeMs = roundTime,
                    CharacterRoundSpeed = roundSpeed,
                    CharacterRoundStatTimes = roundStatTimes,
                    WinningTeamOptionId = winningTeamOptionId
                };
            }

            return outcomes;
        }

        private static List<int> ResolveRoundParticipants(
            RaceRoundEtcdConfig config,
            Dictionary<int, SimulatedRoundOutcome> priorOutcomes,
            RaceTables tables)
        {
            List<int> list = new();
            if (config.CharacterGroupId > 0
                && tables.CharacterGroups.TryGetValue(config.CharacterGroupId, out RaceCharacterGroupAutoTable? group))
            {
                foreach (int? charId in group.CharacterId)
                {
                    if (charId is > 0 && tables.Characters.ContainsKey(charId.Value))
                        list.Add(charId.Value);
                }
            }
            else if (config.FromRoundIds.Count > 0)
            {
                foreach (int fromId in config.FromRoundIds)
                {
                    if (priorOutcomes.TryGetValue(fromId, out SimulatedRoundOutcome? prior))
                        list.AddRange(prior.RoundResult.PromotionCharacterIds);
                }
            }

            return list.Distinct().OrderBy(x => x).ToList();
        }

        private static List<RaceCharacterTrackInfo> BuildTrackOrder(List<int> participants, int seed)
        {
            List<int> ordered = participants
                .OrderBy(id => DeterministicHash(seed ^ 0x51F15EED, id))
                .ThenBy(id => id)
                .ToList();
            List<RaceCharacterTrackInfo> tracks = new(ordered.Count);
            for (int i = 0; i < ordered.Count; i++)
            {
                tracks.Add(new RaceCharacterTrackInfo
                {
                    CharacterId = ordered[i],
                    RaceId = i + 1
                });
            }
            return tracks;
        }

        private static uint DeterministicHash(int a, int b)
        {
            unchecked
            {
                uint h = 2166136261u;
                h = (h ^ (uint)a) * 16777619u;
                h = (h ^ (uint)b) * 16777619u;
                h ^= h >> 13;
                h *= 1274126177u;
                h ^= h >> 16;
                return h;
            }
        }

        private static List<RaceGuessFinalResult> EvaluateGuessResults(
            int guessId,
            SimulatedRoundOutcome outcome,
            RaceTables tables)
        {
            if (!tables.Guesses.TryGetValue(guessId, out RaceGuessTable? guess)
                || !tables.GuessTypes.TryGetValue(guess.GuessType, out RaceGuessTypeTable? guessType))
            {
                return [];
            }

            if (guessType.NeedCharacter == 1)
            {
                int targetCharId = SelectWinningCharacterForGuess(guess, outcome);
                return [BuildCharacterFinalResult(targetCharId, 0, outcome)];
            }

            int optionId = SelectWinningOptionForGuess(guess, outcome, tables);
            int rankParam = outcome.WinningTeamOptionId == optionId ? 1 : 2;
            return
            [
                new RaceGuessFinalResult
                {
                    CharacterId = 0,
                    OtherCharacterId = 0,
                    OptionId = optionId,
                    RankParam = rankParam,
                    SpeedParam = 0,
                    TimeParam = outcome.RoundResult.Time,
                    TimesParam = 4
                }
            ];
        }

        private static int SelectWinningCharacterForGuess(RaceGuessTable guess, SimulatedRoundOutcome outcome)
        {
            if (outcome.Participants.Count == 0)
                return 0;

            return guess.GuessType switch
            {
                // 14 = My Supported Racer (1st place)
                14 => outcome.CharacterRoundRank.OrderBy(kv => kv.Value).First().Key,
                // 1 = Last Place
                1 => outcome.CharacterRoundRank.OrderByDescending(kv => kv.Value).First().Key,
                // 52..60 = deterministic per-guess stat leader among participants
                _ => outcome.Participants
                    .OrderByDescending(id => DeterministicHash(outcome.RoundId * 97 + guess.Id, id))
                    .ThenBy(id => id)
                    .First()
            };
        }

        private static int SelectWinningOptionForGuess(
            RaceGuessTable guess,
            SimulatedRoundOutcome outcome,
            RaceTables tables)
        {
            List<int> validOptions = guess.GuessOptions
                .Where(o => o > 0)
                .ToList();

            if (validOptions.Count == 0)
                return outcome.WinningTeamOptionId;

            if (guess.GuessType == 51 && validOptions.Contains(outcome.WinningTeamOptionId))
                return outcome.WinningTeamOptionId;

            if (guess.GuessType == 61)
            {
                int team1Top4 = outcome.CharacterRoundRank.Count(kv => kv.Value <= 4 && tables.CharacterToTeamId.GetValueOrDefault(kv.Key, 1) == 1);
                int team2Top4 = outcome.CharacterRoundRank.Count(kv => kv.Value <= 4 && tables.CharacterToTeamId.GetValueOrDefault(kv.Key, 1) == 2);
                int preferredTeam = team2Top4 > team1Top4 ? 2 : 1;
                if (tables.TeamOptionByTeamId.TryGetValue(preferredTeam, out int preferred) && validOptions.Contains(preferred))
                    return preferred;
            }

            uint pick = DeterministicHash(outcome.RoundId * 131 + guess.Id, validOptions.Count);
            return validOptions[(int)(pick % (uint)validOptions.Count)];
        }

        private static RaceGuessFinalResult BuildCharacterFinalResult(
            int charId,
            int optionId,
            SimulatedRoundOutcome outcome)
        {
            return new RaceGuessFinalResult
            {
                CharacterId = charId,
                OtherCharacterId = 0,
                OptionId = optionId,
                RankParam = outcome.CharacterRoundRank.GetValueOrDefault(charId, 0),
                SpeedParam = outcome.CharacterRoundSpeed.GetValueOrDefault(charId, 0),
                TimeParam = outcome.CharacterRoundTimeMs.GetValueOrDefault(charId, 0),
                TimesParam = outcome.CharacterRoundStatTimes.GetValueOrDefault(charId, 0)
            };
        }

        private static bool IsPlayerGuessCorrect(
            RaceStoredGuessInfo stored,
            RaceGuessTypeTable guessType,
            List<RaceGuessFinalResult> finalResults)
        {
            if (finalResults.Count == 0)
                return false;

            if (guessType.NeedCharacter == 1)
            {
                return stored.CharacterId > 0
                    && finalResults.Any(r => r.CharacterId == stored.CharacterId || r.OtherCharacterId == stored.CharacterId);
            }

            return stored.OptionId > 0 && finalResults.Any(r => r.OptionId == stored.OptionId);
        }

        #endregion

        #region DTO Builders and Title Progression

        private static XRaceDataDb BuildDataDbDto(
            RaceData data,
            Dictionary<int, RaceRoundEtcdConfig> roundConfigs,
            DateTimeOffset now)
        {
            RaceTables tables = Tables.Value;
            long nowUnix = now.ToUnixTimeSeconds();
            Dictionary<int, SimulatedRoundOutcome>? outcomes = null;

            Dictionary<int, RaceRoundPlayerGuessData> roundGuessDto = new();
            foreach ((int roundId, RaceStoredRoundGuess storedRound) in data.RoundGuesses)
            {
                RaceRoundPlayerGuessData dtoRound = new()
                {
                    IsSee = storedRound.IsSee
                };

                bool finished = roundConfigs.TryGetValue(roundId, out RaceRoundEtcdConfig? roundCfg)
                    && IsRoundFinished(roundCfg, nowUnix);
                if (finished && outcomes is null)
                    outcomes = SimulateAllRounds(roundConfigs);

                foreach ((int guessId, RaceStoredGuessInfo storedGuess) in storedRound.Guesses)
                {
                    int state = storedGuess.GuessState;
                    RaceGuessFinalResult? playerFinal = null;
                    if (finished && outcomes is not null && outcomes.TryGetValue(roundId, out SimulatedRoundOutcome? outcome)
                        && tables.Guesses.TryGetValue(guessId, out RaceGuessTable? guessCfg)
                        && tables.GuessTypes.TryGetValue(guessCfg.GuessType, out RaceGuessTypeTable? guessType))
                    {
                        List<RaceGuessFinalResult> winners = EvaluateGuessResults(guessId, outcome, tables);
                        bool correct = IsPlayerGuessCorrect(storedGuess, guessType, winners);
                        state = correct ? RaceGuessState.GuessSuccess : RaceGuessState.GuessFail;
                        playerFinal = guessType.NeedCharacter == 1
                            ? BuildCharacterFinalResult(storedGuess.CharacterId, storedGuess.OptionId, outcome)
                            : new RaceGuessFinalResult
                            {
                                OptionId = storedGuess.OptionId,
                                RankParam = correct ? 1 : 2,
                                TimeParam = outcome.RoundResult.Time,
                                TimesParam = 4
                            };
                    }

                    dtoRound.RaceRoundGuessInfoDict[guessId] = new RaceRoundGuessInfo
                    {
                        CharacterId = storedGuess.CharacterId,
                        OptionId = storedGuess.OptionId,
                        GuessState = state,
                        IsGain = storedGuess.IsGain,
                        TaskFinishCount = storedGuess.TaskFinishCount,
                        RaceGuessFinalResult = playerFinal
                    };
                }

                roundGuessDto[roundId] = dtoRound;
            }

            Dictionary<int, RaceRoundGuessInfo> globalGuessDto = new();
            bool allFinished = ResolveCurrentRoundId(roundConfigs, now) == AllMatchFinishedRoundId;
            if (allFinished && outcomes is null)
                outcomes = SimulateAllRounds(roundConfigs);
            int finalRoundId = roundConfigs.Values.OrderBy(x => x.StartTimeLong).ThenBy(x => x.Id).LastOrDefault()?.Id ?? 0;

            foreach ((int guessId, RaceStoredGuessInfo storedGuess) in data.GlobalGuesses)
            {
                int state = storedGuess.GuessState;
                if (allFinished && outcomes is not null && outcomes.TryGetValue(finalRoundId, out SimulatedRoundOutcome? finalOutcome)
                    && tables.Guesses.TryGetValue(guessId, out RaceGuessTable? guessCfg)
                    && tables.GuessTypes.TryGetValue(guessCfg.GuessType, out RaceGuessTypeTable? guessType))
                {
                    List<RaceGuessFinalResult> winners = EvaluateGuessResults(guessId, finalOutcome, tables);
                    state = IsPlayerGuessCorrect(storedGuess, guessType, winners)
                        ? RaceGuessState.GuessSuccess
                        : RaceGuessState.GuessFail;
                }

                globalGuessDto[guessId] = new RaceRoundGuessInfo
                {
                    CharacterId = storedGuess.CharacterId,
                    OptionId = storedGuess.OptionId,
                    GuessState = state,
                    IsGain = storedGuess.IsGain,
                    TaskFinishCount = storedGuess.TaskFinishCount
                };
            }

            Dictionary<int, XRaceTitleInfo> titleDto = new();
            foreach ((int titleId, RaceStoredTitleInfo title) in data.Titles)
            {
                titleDto[titleId] = new XRaceTitleInfo
                {
                    TitleId = title.TitleId,
                    Level = title.Level
                };
            }

            return new XRaceDataDb
            {
                ActivityId = data.ActivityId,
                RoundGuessDict = roundGuessDto,
                GlobalGuessDict = globalGuessDto,
                IsSeeGlobal = data.IsSeeGlobal,
                IsGainSkinReward = data.IsGainSkinReward,
                TitleDict = titleDto,
                WearTeamTitleId = data.WearTeamTitleId,
                GuessTitleId = data.GuessTitleId,
                WearTitleIds = data.WearTitleIds.ToList()
            };
        }

        private static XRaceTitle BuildRaceTitleDto(RaceData data)
        {
            XRaceTitleInfo? teamTitle = data.WearTeamTitleId > 0 && data.Titles.TryGetValue(data.WearTeamTitleId, out RaceStoredTitleInfo? team)
                ? new XRaceTitleInfo { TitleId = team.TitleId, Level = team.Level }
                : null;
            XRaceTitleInfo? guessTitle = data.GuessTitleId > 0 && data.Titles.TryGetValue(data.GuessTitleId, out RaceStoredTitleInfo? guess)
                ? new XRaceTitleInfo { TitleId = guess.TitleId, Level = guess.Level }
                : null;

            List<XRaceTitleInfo> wearTitles = new();
            foreach (int titleId in data.WearTitleIds)
            {
                if (data.Titles.TryGetValue(titleId, out RaceStoredTitleInfo? info))
                    wearTitles.Add(new XRaceTitleInfo { TitleId = info.TitleId, Level = info.Level });
            }

            return new XRaceTitle
            {
                RaceTeamTitleInfo = teamTitle,
                RaceGuessTitleInfo = guessTitle,
                RaceTitleInfos = wearTitles
            };
        }

        private static bool GrantOrUpgradeTitle(
            RaceData data,
            int titleId,
            int level,
            RaceTables tables,
            List<object> pendingPushes,
            out bool wearChanged)
        {
            wearChanged = false;
            if (titleId <= 0 || level <= 0)
                return false;
            if (!tables.TitlesByIdAndLevel.TryGetValue(titleId, out Dictionary<int, RaceTitleTable>? levels)
                || !levels.TryGetValue(level, out RaceTitleTable? titleRow))
            {
                return false;
            }

            bool upgraded = false;
            if (!data.Titles.TryGetValue(titleId, out RaceStoredTitleInfo? existing) || existing.Level < level)
            {
                data.Titles[titleId] = new RaceStoredTitleInfo { TitleId = titleId, Level = level };
                upgraded = true;
            }

            if (titleRow.Type == RaceTitleType.SupportTeam && data.WearTeamTitleId != titleId)
            {
                data.WearTeamTitleId = titleId;
                wearChanged = true;
            }
            else if (titleRow.Type == RaceTitleType.Guess && data.GuessTitleId != titleId)
            {
                data.GuessTitleId = titleId;
                wearChanged = true;
            }
            else if (upgraded && (titleRow.Type == RaceTitleType.SupportTeam || titleRow.Type == RaceTitleType.Guess))
            {
                wearChanged = true;
            }

            if (upgraded)
            {
                pendingPushes.Add(new NotifyRaceTitleInfo
                {
                    TitleInfo = new XRaceTitleInfo { TitleId = titleId, Level = level }
                });
            }

            if (wearChanged)
            {
                pendingPushes.Add(new NotifyRaceTitleWearChange
                {
                    RaceTitle = BuildRaceTitleDto(data)
                });
            }

            return upgraded || wearChanged;
        }

        private static void FlushTitlePushes(Session session, List<object> pendingPushes)
        {
            foreach (object push in pendingPushes)
            {
                if (push is NotifyRaceTitleInfo info)
                    session.SendPush(info);
                else if (push is NotifyRaceTitleWearChange wear)
                    session.SendPush(wear);
            }
        }

        private static void GrantSupportTitlesForGuess(
            RaceData data,
            RaceGuessTable guess,
            int characterId,
            int guessOpt,
            RaceTables tables,
            List<object> pendingPushes)
        {
            if (guess.GuessType == 51 && guessOpt > 0 && tables.GuessOptions.TryGetValue(guessOpt, out RaceGuessOptionTable? opt))
            {
                int teamId = opt.FixValue;
                if (tables.Teams.TryGetValue(teamId, out RaceTeamTable? team) && team.TitleId > 0)
                    GrantOrUpgradeTitle(data, team.TitleId, 1, tables, pendingPushes, out _);
            }
            else if (guess.GuessType == 14 && characterId > 0
                && tables.CharacterTitles.TryGetValue(characterId, out RaceTitleTable? charTitle))
            {
                GrantOrUpgradeTitle(data, charTitle.TitleId, 1, tables, pendingPushes, out _);
            }
        }

        #endregion

        #region Core Main & Round Result Handlers

        [RequestPacketHandler("RaceGetMainPlainRequest")]
        public static void RaceGetMainPlainRequestHandler(Session session, Packet.Request packet)
        {
            _ = packet.Deserialize<RaceGetMainPlainRequest>();
            RaceTables tables = Tables.Value;
            if (tables.Activity is null)
            {
                session.SendResponse(new RaceGetMainPlainResponse { Code = RaceActivityNotExist }, packet.Id);
                return;
            }

            DateTimeOffset now = UtcNow();
            Dictionary<int, RaceRoundEtcdConfig> roundConfigs = BuildRoundConfigs(now);
            int curRoundId = ResolveCurrentRoundId(roundConfigs, now);
            RaceData data = LoadOrRolloverPlayerData(session.player.PlayerData.Id, tables.Activity.Id, now);

            session.SendResponse(new RaceGetMainPlainResponse
            {
                Code = SuccessCode,
                RaceDataDb = BuildDataDbDto(data, roundConfigs, now),
                RoundId = curRoundId
            }, packet.Id);
        }

        [RequestPacketHandler("RaceGetAllRoundResultRequest")]
        public static void RaceGetAllRoundResultRequestHandler(Session session, Packet.Request packet)
        {
            _ = packet.Deserialize<RaceGetAllRoundResultRequest>();
            RaceTables tables = Tables.Value;
            if (tables.Activity is null)
            {
                session.SendResponse(new RaceGetAllRoundResultResponse { Code = RaceActivityNotExist }, packet.Id);
                return;
            }

            DateTimeOffset now = UtcNow();
            long nowUnix = now.ToUnixTimeSeconds();
            Dictionary<int, RaceRoundEtcdConfig> roundConfigs = BuildRoundConfigs(now);
            Dictionary<int, SimulatedRoundOutcome> allOutcomes = SimulateAllRounds(roundConfigs);
            int curRoundId = ResolveCurrentRoundId(roundConfigs, now);

            Dictionary<int, RaceRoundResult> finishedResults = new();
            foreach ((int roundId, RaceRoundEtcdConfig cfg) in roundConfigs)
            {
                if (IsRoundFinished(cfg, nowUnix) && allOutcomes.TryGetValue(roundId, out SimulatedRoundOutcome? outcome))
                    finishedResults[roundId] = outcome.RoundResult;
            }

            List<RaceCharacterTrackInfo> curTracks = curRoundId > 0 && allOutcomes.TryGetValue(curRoundId, out SimulatedRoundOutcome? curOutcome)
                ? curOutcome.RoundResult.EnterRaceCharacterIds
                : new List<RaceCharacterTrackInfo>();

            session.SendResponse(new RaceGetAllRoundResultResponse
            {
                Code = SuccessCode,
                Results = finishedResults,
                CurEnterRaceCharacterIds = curTracks,
                CurRoundId = curRoundId
            }, packet.Id);
        }

        #endregion

        #region Single-Round Guess Handlers

        [RequestPacketHandler("RaceGuessSingleRoundRequest")]
        public static void RaceGuessSingleRoundRequestHandler(Session session, Packet.Request packet)
        {
            RaceGuessSingleRoundRequest? request = TryDeserialize<RaceGuessSingleRoundRequest>(packet);
            if (request is null)
            {
                session.SendResponse(new RaceGuessSingleRoundResponse { Code = ParamsErrorCode }, packet.Id);
                return;
            }

            RaceTables tables = Tables.Value;
            if (tables.Activity is null)
            {
                session.SendResponse(new RaceGuessSingleRoundResponse { Code = RaceActivityNotExist }, packet.Id);
                return;
            }

            DateTimeOffset now = UtcNow();
            long nowUnix = now.ToUnixTimeSeconds();
            Dictionary<int, RaceRoundEtcdConfig> roundConfigs = BuildRoundConfigs(now);
            int curRoundId = ResolveCurrentRoundId(roundConfigs, now);
            if (curRoundId == AllMatchFinishedRoundId || !roundConfigs.TryGetValue(curRoundId, out RaceRoundEtcdConfig? curRound))
            {
                session.SendResponse(new RaceGuessSingleRoundResponse { Code = RaceRoundNotOpen }, packet.Id);
                return;
            }

            if (nowUnix >= curRound.StartTimeLong)
            {
                session.SendResponse(new RaceGuessSingleRoundResponse { Code = RaceGuessTimeEnd }, packet.Id);
                return;
            }

            if (!tables.Guesses.TryGetValue(request.GuessId, out RaceGuessTable? guessCfg))
            {
                session.SendResponse(new RaceGuessSingleRoundResponse { Code = RaceGuessIdNotConfig }, packet.Id);
                return;
            }

            if (!curRound.Guess.Contains(request.GuessId))
            {
                session.SendResponse(new RaceGuessSingleRoundResponse { Code = RaceRoundNotSupportGuess }, packet.Id);
                return;
            }

            if (!tables.GuessTypes.TryGetValue(guessCfg.GuessType, out RaceGuessTypeTable? guessType))
            {
                session.SendResponse(new RaceGuessSingleRoundResponse { Code = RaceNotFoundGuessType }, packet.Id);
                return;
            }

            Dictionary<int, SimulatedRoundOutcome> outcomes = SimulateAllRounds(roundConfigs);
            List<int> curParticipants = outcomes[curRoundId].Participants;

            int validationCode = ValidateGuessSelection(guessCfg, guessType, request.CharacterId, request.GuessOpt, curParticipants, tables);
            if (validationCode != SuccessCode)
            {
                session.SendResponse(new RaceGuessSingleRoundResponse { Code = validationCode }, packet.Id);
                return;
            }

            RaceData data = LoadOrRolloverPlayerData(session.player.PlayerData.Id, tables.Activity.Id, now);
            if (!data.RoundGuesses.TryGetValue(curRoundId, out RaceStoredRoundGuess? roundEntry))
            {
                roundEntry = new RaceStoredRoundGuess();
                data.RoundGuesses[curRoundId] = roundEntry;
            }

            roundEntry.Guesses[request.GuessId] = new RaceStoredGuessInfo
            {
                CharacterId = guessType.NeedCharacter == 1 ? request.CharacterId : 0,
                OptionId = guessType.NeedCharacter == 1 ? 0 : request.GuessOpt,
                GuessState = RaceGuessState.WaitOpen,
                IsGain = false,
                TaskFinishCount = 0
            };

            List<object> pendingTitlePushes = new();
            GrantSupportTitlesForGuess(data, guessCfg, request.CharacterId, request.GuessOpt, tables, pendingTitlePushes);
            data.Save();
            FlushTitlePushes(session, pendingTitlePushes);

            session.SendResponse(new RaceGuessSingleRoundResponse
            {
                Code = SuccessCode,
                GuessId = request.GuessId,
                CharacterId = guessType.NeedCharacter == 1 ? request.CharacterId : 0,
                GuessOpt = guessType.NeedCharacter == 1 ? 0 : request.GuessOpt
            }, packet.Id);
        }

        [RequestPacketHandler("RaceGuessSingleRoundResultRequest")]
        public static void RaceGuessSingleRoundResultRequestHandler(Session session, Packet.Request packet)
        {
            RaceGuessSingleRoundResultRequest? request = TryDeserialize<RaceGuessSingleRoundResultRequest>(packet);
            if (request is null)
            {
                session.SendResponse(new RaceGuessSingleRoundResultResponse { Code = ParamsErrorCode }, packet.Id);
                return;
            }

            RaceTables tables = Tables.Value;
            if (tables.Activity is null)
            {
                session.SendResponse(new RaceGuessSingleRoundResultResponse { Code = RaceActivityNotExist }, packet.Id);
                return;
            }

            DateTimeOffset now = UtcNow();
            long nowUnix = now.ToUnixTimeSeconds();
            Dictionary<int, RaceRoundEtcdConfig> roundConfigs = BuildRoundConfigs(now);
            if (!roundConfigs.TryGetValue(request.RoundId, out RaceRoundEtcdConfig? roundCfg))
            {
                session.SendResponse(new RaceGuessSingleRoundResultResponse { Code = RaceRoundConfigNotExist }, packet.Id);
                return;
            }

            if (!IsRoundFinished(roundCfg, nowUnix))
            {
                session.SendResponse(new RaceGuessSingleRoundResultResponse { Code = RaceRoundNotEnd }, packet.Id);
                return;
            }

            Dictionary<int, SimulatedRoundOutcome> outcomes = SimulateAllRounds(roundConfigs);
            SimulatedRoundOutcome outcome = outcomes[request.RoundId];
            RaceData data = LoadOrRolloverPlayerData(session.player.PlayerData.Id, tables.Activity.Id, now);

            if (!data.RoundGuesses.TryGetValue(request.RoundId, out RaceStoredRoundGuess? roundEntry))
            {
                roundEntry = new RaceStoredRoundGuess();
                data.RoundGuesses[request.RoundId] = roundEntry;
            }
            roundEntry.IsSee = true;

            List<object> pendingTitlePushes = new();
            List<RaceGuessResultEntry> entries = new();
            foreach (int guessId in roundCfg.Guess)
            {
                if (!tables.Guesses.TryGetValue(guessId, out RaceGuessTable? guessCfg)
                    || !tables.GuessTypes.TryGetValue(guessCfg.GuessType, out RaceGuessTypeTable? guessType))
                {
                    continue;
                }

                List<RaceGuessFinalResult> winners = EvaluateGuessResults(guessId, outcome, tables);
                RaceRoundGuessInfo? playerInfo = null;

                if (roundEntry.Guesses.TryGetValue(guessId, out RaceStoredGuessInfo? stored))
                {
                    bool correct = IsPlayerGuessCorrect(stored, guessType, winners);
                    stored.GuessState = correct ? RaceGuessState.GuessSuccess : RaceGuessState.GuessFail;
                    stored.TaskFinishCount = correct ? 1 : 0;

                    if (correct)
                    {
                        GrantOrUpgradeTitle(data, tables.GuessCorrectTitleId, 1, tables, pendingTitlePushes, out _);
                        if (guessCfg.IsGuessSuccessAdaptCharTitle == 1
                            && tables.CharacterTitles.TryGetValue(stored.CharacterId, out RaceTitleTable? charTitle))
                        {
                            GrantOrUpgradeTitle(data, charTitle.TitleId, 1, tables, pendingTitlePushes, out _);
                        }
                        if (guessCfg.AddTeamTitleLevel > 0
                            && tables.GuessOptions.TryGetValue(stored.OptionId, out RaceGuessOptionTable? opt)
                            && tables.Teams.TryGetValue(opt.FixValue, out RaceTeamTable? team))
                        {
                            GrantOrUpgradeTitle(data, team.TitleId, 1 + guessCfg.AddTeamTitleLevel, tables, pendingTitlePushes, out _);
                        }
                    }

                    RaceGuessFinalResult playerFinal = guessType.NeedCharacter == 1
                        ? BuildCharacterFinalResult(stored.CharacterId, stored.OptionId, outcome)
                        : new RaceGuessFinalResult
                        {
                            OptionId = stored.OptionId,
                            RankParam = correct ? 1 : 2,
                            TimeParam = outcome.RoundResult.Time,
                            TimesParam = 4
                        };

                    playerInfo = new RaceRoundGuessInfo
                    {
                        CharacterId = stored.CharacterId,
                        OptionId = stored.OptionId,
                        GuessState = stored.GuessState,
                        IsGain = stored.IsGain,
                        TaskFinishCount = stored.TaskFinishCount,
                        RaceGuessFinalResult = playerFinal
                    };
                }

                entries.Add(new RaceGuessResultEntry
                {
                    GuessId = guessId,
                    PlayerGuessInfo = playerInfo,
                    ResultGuessResults = winners
                });
            }

            data.Save();
            FlushTitlePushes(session, pendingTitlePushes);
            session.SendResponse(new RaceGuessSingleRoundResultResponse
            {
                Code = SuccessCode,
                Results = entries
            }, packet.Id);
        }

        [RequestPacketHandler("RaceGuessSingleRoundGainRewardRequest")]
        public static void RaceGuessSingleRoundGainRewardRequestHandler(Session session, Packet.Request packet)
        {
            RaceGuessSingleRoundGainRewardRequest? request = TryDeserialize<RaceGuessSingleRoundGainRewardRequest>(packet);
            if (request is null)
            {
                session.SendResponse(new RaceGuessSingleRoundGainRewardResponse { Code = ParamsErrorCode }, packet.Id);
                return;
            }

            RaceTables tables = Tables.Value;
            if (tables.Activity is null)
            {
                session.SendResponse(new RaceGuessSingleRoundGainRewardResponse { Code = RaceActivityNotExist }, packet.Id);
                return;
            }

            DateTimeOffset now = UtcNow();
            long nowUnix = now.ToUnixTimeSeconds();
            Dictionary<int, RaceRoundEtcdConfig> roundConfigs = BuildRoundConfigs(now);
            if (!roundConfigs.TryGetValue(request.RoundId, out RaceRoundEtcdConfig? roundCfg))
            {
                session.SendResponse(new RaceGuessSingleRoundGainRewardResponse { Code = RaceRoundConfigNotExist }, packet.Id);
                return;
            }

            if (!IsRoundFinished(roundCfg, nowUnix))
            {
                session.SendResponse(new RaceGuessSingleRoundGainRewardResponse { Code = RaceRoundNotEnd }, packet.Id);
                return;
            }

            RaceData data = LoadOrRolloverPlayerData(session.player.PlayerData.Id, tables.Activity.Id, now);
            if (!data.RoundGuesses.TryGetValue(request.RoundId, out RaceStoredRoundGuess? roundEntry)
                || roundEntry.Guesses.Count == 0)
            {
                session.SendResponse(new RaceGuessSingleRoundGainRewardResponse { Code = RaceNotExistReward }, packet.Id);
                return;
            }

            Dictionary<int, SimulatedRoundOutcome> outcomes = SimulateAllRounds(roundConfigs);
            SimulatedRoundOutcome outcome = outcomes[request.RoundId];

            int totalReward = 0;
            bool anySuccess = false;
            bool allSuccessAlreadyClaimed = true;
            List<RaceStoredGuessInfo> claimable = new();

            foreach ((int guessId, RaceStoredGuessInfo stored) in roundEntry.Guesses)
            {
                if (!tables.Guesses.TryGetValue(guessId, out RaceGuessTable? guessCfg)
                    || !tables.GuessTypes.TryGetValue(guessCfg.GuessType, out RaceGuessTypeTable? guessType))
                {
                    continue;
                }

                List<RaceGuessFinalResult> winners = EvaluateGuessResults(guessId, outcome, tables);
                bool correct = IsPlayerGuessCorrect(stored, guessType, winners);
                stored.GuessState = correct ? RaceGuessState.GuessSuccess : RaceGuessState.GuessFail;

                if (!correct)
                    continue;

                anySuccess = true;
                if (stored.IsGain)
                    continue;

                allSuccessAlreadyClaimed = false;
                totalReward += Math.Max(0, guessCfg.RewardNum);
                claimable.Add(stored);
            }

            if (!anySuccess)
            {
                session.SendResponse(new RaceGuessSingleRoundGainRewardResponse { Code = RaceNotExistReward }, packet.Id);
                return;
            }

            if (allSuccessAlreadyClaimed || totalReward <= 0)
            {
                session.SendResponse(new RaceGuessSingleRoundGainRewardResponse { Code = RaceHasGainThisGuess }, packet.Id);
                return;
            }

            int currencyId = tables.Activity.ItemId;
            long seasonIndex = GetSeasonIndex(now);
            string claimKey = $"race:{tables.Activity.Id}:s{seasonIndex}:round:{request.RoundId}:{session.player.PlayerData.Id}";
            RewardApplicationResult applied = RewardHandler.ApplyRewardsOnceAndPersist(
                [new RewardGrant(claimKey, [new RewardGoodsTable { Id = currencyId, TemplateId = currencyId, Count = totalReward, Params = [] }])],
                session);

            foreach (RaceStoredGuessInfo stored in claimable)
                stored.IsGain = true;
            data.Score += totalReward;
            List<object> pendingTitlePushes = new();
            GrantOrUpgradeTitle(data, tables.GuessCorrectTitleId, 1, tables, pendingTitlePushes, out _);
            data.Save();

            FlushTitlePushes(session, pendingTitlePushes);
            applied.SendPushes(session);
            session.SendResponse(new RaceGuessSingleRoundGainRewardResponse
            {
                Code = SuccessCode,
                ItemCount = totalReward
            }, packet.Id);
        }

        #endregion

        #region Global Guess & Skin Reward Handlers

        [RequestPacketHandler("RaceGuessGlobalRequest")]
        public static void RaceGuessGlobalRequestHandler(Session session, Packet.Request packet)
        {
            RaceGuessGlobalRequest? request = TryDeserialize<RaceGuessGlobalRequest>(packet);
            if (request is null)
            {
                session.SendResponse(new RaceGuessGlobalResponse { Code = ParamsErrorCode }, packet.Id);
                return;
            }

            RaceTables tables = Tables.Value;
            if (tables.Activity is null)
            {
                session.SendResponse(new RaceGuessGlobalResponse { Code = RaceActivityNotExist }, packet.Id);
                return;
            }

            DateTimeOffset now = UtcNow();
            long nowUnix = now.ToUnixTimeSeconds();
            Dictionary<int, RaceRoundEtcdConfig> roundConfigs = BuildRoundConfigs(now);
            RaceRoundEtcdConfig? finalRound = roundConfigs.Values
                .OrderBy(x => x.StartTimeLong)
                .ThenBy(x => x.Id)
                .LastOrDefault();
            if (ResolveCurrentRoundId(roundConfigs, now) == AllMatchFinishedRoundId
                || (finalRound is not null && nowUnix >= finalRound.StartTimeLong))
            {
                session.SendResponse(new RaceGuessGlobalResponse { Code = RaceGlobalGuessTimeEnd }, packet.Id);
                return;
            }

            List<int> allowedGlobalGuesses = ResolveGlobalGuessIds(tables);
            if (!tables.Guesses.TryGetValue(request.GuessId, out RaceGuessTable? guessCfg))
            {
                session.SendResponse(new RaceGuessGlobalResponse { Code = RaceGuessIdNotConfig }, packet.Id);
                return;
            }

            if (!allowedGlobalGuesses.Contains(request.GuessId))
            {
                session.SendResponse(new RaceGuessGlobalResponse { Code = RaceNotSupportGuess }, packet.Id);
                return;
            }

            if (!tables.GuessTypes.TryGetValue(guessCfg.GuessType, out RaceGuessTypeTable? guessType))
            {
                session.SendResponse(new RaceGuessGlobalResponse { Code = RaceNotFoundGuessType }, packet.Id);
                return;
            }

            List<int> allContestants = tables.Characters.Values
                .Where(c => c.TitleId > 0)
                .Select(c => c.Id)
                .OrderBy(id => id)
                .ToList();

            int validationCode = ValidateGuessSelection(guessCfg, guessType, request.CharacterId, request.GuessOpt, allContestants, tables);
            if (validationCode != SuccessCode)
            {
                session.SendResponse(new RaceGuessGlobalResponse { Code = validationCode }, packet.Id);
                return;
            }

            RaceData data = LoadOrRolloverPlayerData(session.player.PlayerData.Id, tables.Activity.Id, now);
            data.GlobalGuesses[request.GuessId] = new RaceStoredGuessInfo
            {
                CharacterId = guessType.NeedCharacter == 1 ? request.CharacterId : 0,
                OptionId = guessType.NeedCharacter == 1 ? 0 : request.GuessOpt,
                GuessState = RaceGuessState.WaitOpen,
                IsGain = false,
                TaskFinishCount = 0
            };

            List<object> pendingTitlePushes = new();
            GrantSupportTitlesForGuess(data, guessCfg, request.CharacterId, request.GuessOpt, tables, pendingTitlePushes);
            data.Save();
            FlushTitlePushes(session, pendingTitlePushes);

            session.SendResponse(new RaceGuessGlobalResponse
            {
                Code = SuccessCode,
                GuessId = request.GuessId,
                CharacterId = guessType.NeedCharacter == 1 ? request.CharacterId : 0,
                GuessOpt = guessType.NeedCharacter == 1 ? 0 : request.GuessOpt
            }, packet.Id);
        }

        [RequestPacketHandler("RaceGuessGlobalResultRequest")]
        public static void RaceGuessGlobalResultRequestHandler(Session session, Packet.Request packet)
        {
            _ = packet.Deserialize<RaceGuessGlobalResultRequest>();
            RaceTables tables = Tables.Value;
            if (tables.Activity is null)
            {
                session.SendResponse(new RaceGuessGlobalResultResponse { Code = RaceActivityNotExist }, packet.Id);
                return;
            }

            DateTimeOffset now = UtcNow();
            Dictionary<int, RaceRoundEtcdConfig> roundConfigs = BuildRoundConfigs(now);
            if (ResolveCurrentRoundId(roundConfigs, now) != AllMatchFinishedRoundId)
            {
                session.SendResponse(new RaceGuessGlobalResultResponse { Code = RaceNotAllMatchEnd }, packet.Id);
                return;
            }

            Dictionary<int, SimulatedRoundOutcome> outcomes = SimulateAllRounds(roundConfigs);
            int finalRoundId = roundConfigs.Values.OrderBy(x => x.StartTimeLong).ThenBy(x => x.Id).Last().Id;
            SimulatedRoundOutcome finalOutcome = outcomes[finalRoundId];

            RaceData data = LoadOrRolloverPlayerData(session.player.PlayerData.Id, tables.Activity.Id, now);
            data.IsSeeGlobal = true;

            List<object> pendingTitlePushes = new();
            List<RaceGuessResultEntry> entries = new();
            foreach (int guessId in ResolveGlobalGuessIds(tables))
            {
                if (!tables.Guesses.TryGetValue(guessId, out RaceGuessTable? guessCfg)
                    || !tables.GuessTypes.TryGetValue(guessCfg.GuessType, out RaceGuessTypeTable? guessType))
                {
                    continue;
                }

                List<RaceGuessFinalResult> winners = EvaluateGuessResults(guessId, finalOutcome, tables);
                RaceRoundGuessInfo? playerInfo = null;

                if (data.GlobalGuesses.TryGetValue(guessId, out RaceStoredGuessInfo? stored))
                {
                    bool correct = IsPlayerGuessCorrect(stored, guessType, winners);
                    stored.GuessState = correct ? RaceGuessState.GuessSuccess : RaceGuessState.GuessFail;
                    stored.TaskFinishCount = correct ? 1 : 0;

                    if (correct && guessCfg.AddTeamTitleLevel > 0
                        && tables.GuessOptions.TryGetValue(stored.OptionId, out RaceGuessOptionTable? opt)
                        && tables.Teams.TryGetValue(opt.FixValue, out RaceTeamTable? team))
                    {
                        GrantOrUpgradeTitle(data, team.TitleId, 1 + guessCfg.AddTeamTitleLevel, tables, pendingTitlePushes, out _);
                    }

                    playerInfo = new RaceRoundGuessInfo
                    {
                        CharacterId = stored.CharacterId,
                        OptionId = stored.OptionId,
                        GuessState = stored.GuessState,
                        IsGain = stored.IsGain,
                        TaskFinishCount = stored.TaskFinishCount,
                        RaceGuessFinalResult = guessType.NeedCharacter == 1
                            ? BuildCharacterFinalResult(stored.CharacterId, stored.OptionId, finalOutcome)
                            : new RaceGuessFinalResult
                            {
                                OptionId = stored.OptionId,
                                RankParam = correct ? 1 : 2,
                                TimeParam = finalOutcome.RoundResult.Time,
                                TimesParam = 4
                            }
                    };
                }

                entries.Add(new RaceGuessResultEntry
                {
                    GuessId = guessId,
                    PlayerGuessInfo = playerInfo,
                    ResultGuessResults = winners
                });
            }

            data.Save();
            FlushTitlePushes(session, pendingTitlePushes);
            session.SendResponse(new RaceGuessGlobalResultResponse
            {
                Code = SuccessCode,
                Results = entries
            }, packet.Id);
        }

        [RequestPacketHandler("RaceGuessGlobalGainRewardRequest")]
        public static void RaceGuessGlobalGainRewardRequestHandler(Session session, Packet.Request packet)
        {
            _ = packet.Deserialize<RaceGuessGlobalGainRewardRequest>();
            RaceTables tables = Tables.Value;
            if (tables.Activity is null)
            {
                session.SendResponse(new RaceGuessGlobalGainRewardResponse { Code = RaceActivityNotExist }, packet.Id);
                return;
            }

            DateTimeOffset now = UtcNow();
            Dictionary<int, RaceRoundEtcdConfig> roundConfigs = BuildRoundConfigs(now);
            if (ResolveCurrentRoundId(roundConfigs, now) != AllMatchFinishedRoundId)
            {
                session.SendResponse(new RaceGuessGlobalGainRewardResponse { Code = RaceNotAllMatchEnd }, packet.Id);
                return;
            }

            RaceData data = LoadOrRolloverPlayerData(session.player.PlayerData.Id, tables.Activity.Id, now);
            if (data.GlobalGuesses.Count == 0)
            {
                session.SendResponse(new RaceGuessGlobalGainRewardResponse { Code = RaceNotExistReward }, packet.Id);
                return;
            }

            Dictionary<int, SimulatedRoundOutcome> outcomes = SimulateAllRounds(roundConfigs);
            int finalRoundId = roundConfigs.Values.OrderBy(x => x.StartTimeLong).ThenBy(x => x.Id).Last().Id;
            SimulatedRoundOutcome finalOutcome = outcomes[finalRoundId];

            int totalReward = 0;
            bool anySuccess = false;
            bool allClaimed = true;
            List<RaceStoredGuessInfo> claimable = new();

            foreach ((int guessId, RaceStoredGuessInfo stored) in data.GlobalGuesses)
            {
                if (!tables.Guesses.TryGetValue(guessId, out RaceGuessTable? guessCfg)
                    || !tables.GuessTypes.TryGetValue(guessCfg.GuessType, out RaceGuessTypeTable? guessType))
                {
                    continue;
                }

                List<RaceGuessFinalResult> winners = EvaluateGuessResults(guessId, finalOutcome, tables);
                bool correct = IsPlayerGuessCorrect(stored, guessType, winners);
                stored.GuessState = correct ? RaceGuessState.GuessSuccess : RaceGuessState.GuessFail;

                if (!correct)
                    continue;

                anySuccess = true;
                if (stored.IsGain)
                    continue;

                allClaimed = false;
                totalReward += Math.Max(0, guessCfg.RewardNum);
                claimable.Add(stored);
            }

            if (!anySuccess)
            {
                session.SendResponse(new RaceGuessGlobalGainRewardResponse { Code = RaceNotExistReward }, packet.Id);
                return;
            }

            if (allClaimed || totalReward <= 0)
            {
                session.SendResponse(new RaceGuessGlobalGainRewardResponse { Code = RaceHasGainThisGuess }, packet.Id);
                return;
            }

            int currencyId = tables.Activity.ItemId;
            long seasonIndex = GetSeasonIndex(now);
            string claimKey = $"race:{tables.Activity.Id}:s{seasonIndex}:global:{session.player.PlayerData.Id}";
            RewardApplicationResult applied = RewardHandler.ApplyRewardsOnceAndPersist(
                [new RewardGrant(claimKey, [new RewardGoodsTable { Id = currencyId, TemplateId = currencyId, Count = totalReward, Params = [] }])],
                session);

            foreach (RaceStoredGuessInfo stored in claimable)
                stored.IsGain = true;
            data.Score += totalReward;
            List<object> pendingTitlePushes = new();
            GrantOrUpgradeTitle(data, tables.GuessCorrectTitleId, 1, tables, pendingTitlePushes, out _);
            data.Save();

            FlushTitlePushes(session, pendingTitlePushes);
            applied.SendPushes(session);
            session.SendResponse(new RaceGuessGlobalGainRewardResponse
            {
                Code = SuccessCode,
                ItemCount = totalReward
            }, packet.Id);
        }

        [RequestPacketHandler("RaceGainSkinRewardRequest")]
        public static void RaceGainSkinRewardRequestHandler(Session session, Packet.Request packet)
        {
            _ = packet.Deserialize<RaceGainSkinRewardRequest>();
            RaceTables tables = Tables.Value;
            if (tables.Activity is null)
            {
                session.SendResponse(new RaceGainSkinRewardResponse { Code = RaceActivityNotExist }, packet.Id);
                return;
            }

            RaceData data = LoadOrRolloverPlayerData(session.player.PlayerData.Id, tables.Activity.Id, UtcNow());
            if (data.IsGainSkinReward)
            {
                session.SendResponse(new RaceGainSkinRewardResponse { Code = RaceRepeatGainSkin }, packet.Id);
                return;
            }

            int skinRewardId = tables.Activity.SkinRewardId;
            if (skinRewardId <= 0 || !tables.Rewards.TryGetValue(skinRewardId, out RewardTable? rewardRow))
            {
                session.SendResponse(new RaceGainSkinRewardResponse { Code = RaceNotConfigSkinReward }, packet.Id);
                return;
            }

            List<RewardGoodsTable> goods = new();
            foreach (int? subId in rewardRow.SubIds)
            {
                if (subId is > 0 && tables.RewardGoods.TryGetValue(subId.Value, out RewardGoodsTable? good))
                    goods.Add(good);
            }

            if (goods.Count == 0)
            {
                session.SendResponse(new RaceGainSkinRewardResponse { Code = RaceNotConfigSkinReward }, packet.Id);
                return;
            }

            string claimKey = $"race:{tables.Activity.Id}:skin:{session.player.PlayerData.Id}";
            RewardApplicationResult applied = RewardHandler.ApplyRewardsOnceAndPersist(
                [new RewardGrant(claimKey, goods)],
                session);
            data.IsGainSkinReward = true;
            data.Save();

            applied.SendPushes(session);
            session.SendResponse(new RaceGainSkinRewardResponse
            {
                Code = SuccessCode,
                Results = applied.RewardGoods
            }, packet.Id);
        }

        private static int ValidateGuessSelection(
            RaceGuessTable guessCfg,
            RaceGuessTypeTable guessType,
            int characterId,
            int guessOpt,
            List<int> validParticipants,
            RaceTables tables)
        {
            if (guessType.NeedCharacter == 1)
            {
                if (characterId <= 0)
                    return RaceNotSelectCharacter;
                if (!tables.Characters.ContainsKey(characterId))
                    return RaceCharacterNotExist;
                if (validParticipants.Count > 0 && !validParticipants.Contains(characterId))
                    return RaceSelectCharacterError;
                return SuccessCode;
            }

            if (guessOpt <= 0)
                return RaceSelectOptError;

            List<int> configuredOptions = guessCfg.GuessOptions
                .Where(o => o > 0)
                .ToList();

            if (configuredOptions.Count > 0 && !configuredOptions.Contains(guessOpt))
                return RaceGuessNotExistOpt;

            return SuccessCode;
        }

        #endregion

        #region Support Rates, Rankings, Titles, News

        [RequestPacketHandler("RaceCurRoundSupportRateRequest")]
        public static void RaceCurRoundSupportRateRequestHandler(Session session, Packet.Request packet)
        {
            _ = packet.Deserialize<RaceCurRoundSupportRateRequest>();
            RaceTables tables = Tables.Value;
            if (tables.Activity is null)
            {
                session.SendResponse(new RaceCurRoundSupportRateResponse { Code = RaceActivityNotExist }, packet.Id);
                return;
            }

            DateTimeOffset now = UtcNow();
            Dictionary<int, RaceRoundEtcdConfig> roundConfigs = BuildRoundConfigs(now);
            int curRoundId = ResolveCurrentRoundId(roundConfigs, now);
            int targetRoundId = curRoundId > 0
                ? curRoundId
                : roundConfigs.Values.OrderBy(x => x.StartTimeLong).ThenBy(x => x.Id).Last().Id;

            long seasonIndex = GetSeasonIndex(now);
            RaceRoundEtcdConfig roundCfg = roundConfigs[targetRoundId];
            Dictionary<int, SimulatedRoundOutcome> outcomes = SimulateAllRounds(roundConfigs);
            List<int> participants = outcomes[targetRoundId].Participants;
            List<RaceData> allPlayers = RaceData.FindAllByActivity(tables.Activity.Id)
                .Where(p => p.SeasonIndex == seasonIndex || p.SeasonIndex == 0)
                .ToList();

            List<RaceGuessSupportInfo> infos = BuildSupportInfos(
                roundCfg.Guess,
                participants,
                allPlayers,
                targetRoundId,
                isGlobal: false,
                tables);

            session.SendResponse(new RaceCurRoundSupportRateResponse
            {
                Code = SuccessCode,
                RoundId = targetRoundId,
                RaceGuessSupportInfos = infos
            }, packet.Id);
        }

        [RequestPacketHandler("RaceGlobalRoundSupportRateRequest")]
        public static void RaceGlobalRoundSupportRateRequestHandler(Session session, Packet.Request packet)
        {
            _ = packet.Deserialize<RaceGlobalRoundSupportRateRequest>();
            RaceTables tables = Tables.Value;
            if (tables.Activity is null)
            {
                session.SendResponse(new RaceGlobalRoundSupportRateResponse { Code = RaceActivityNotExist }, packet.Id);
                return;
            }

            long seasonIndex = GetSeasonIndex(UtcNow());
            List<int> globalGuesses = ResolveGlobalGuessIds(tables);
            List<int> contestants = tables.Characters.Values
                .Where(c => c.TitleId > 0)
                .Select(c => c.Id)
                .OrderBy(id => id)
                .ToList();
            List<RaceData> allPlayers = RaceData.FindAllByActivity(tables.Activity.Id)
                .Where(p => p.SeasonIndex == seasonIndex || p.SeasonIndex == 0)
                .ToList();

            List<RaceGuessSupportInfo> infos = BuildSupportInfos(
                globalGuesses,
                contestants,
                allPlayers,
                roundId: 0,
                isGlobal: true,
                tables);

            session.SendResponse(new RaceGlobalRoundSupportRateResponse
            {
                Code = SuccessCode,
                RaceGuessSupportInfos = infos
            }, packet.Id);
        }

        // AscNet missing-retail policy: blends deterministic character/option weights with persisted player votes.
        private static List<RaceGuessSupportInfo> BuildSupportInfos(
            List<int> guessIds,
            List<int> participants,
            List<RaceData> allPlayers,
            int roundId,
            bool isGlobal,
            RaceTables tables)
        {
            List<RaceGuessSupportInfo> infos = new();
            foreach (int guessId in guessIds)
            {
                if (!tables.Guesses.TryGetValue(guessId, out RaceGuessTable? guessCfg)
                    || !tables.GuessTypes.TryGetValue(guessCfg.GuessType, out RaceGuessTypeTable? guessType))
                {
                    continue;
                }

                RaceGuessSupportInfo info = new() { GuessId = guessId };

                if (guessType.NeedCharacter == 1)
                {
                    Dictionary<int, long> weights = new();
                    foreach (int charId in participants)
                    {
                        RaceCharacterTable? character = tables.Characters.GetValueOrDefault(charId);
                        long baseWeight = Math.Max(10, (character?.ShowSpeed ?? 50) + (character?.ShowLuck ?? 50));
                        weights[charId] = baseWeight;
                    }

                    foreach (RaceData player in allPlayers)
                    {
                        RaceStoredGuessInfo? vote = isGlobal
                            ? player.GlobalGuesses.GetValueOrDefault(guessId)
                            : player.RoundGuesses.GetValueOrDefault(roundId)?.Guesses.GetValueOrDefault(guessId);
                        if (vote is not null && vote.CharacterId > 0 && weights.ContainsKey(vote.CharacterId))
                            weights[vote.CharacterId] += 100;
                    }

                    Dictionary<int, int> percentages = NormalizeToPercentages(weights);
                    foreach ((int charId, int pct) in percentages)
                    {
                        info.CharacterSupportDict[charId] = new RaceGuessCharacterSupportInfo
                        {
                            SupportRate = pct
                        };
                    }
                }
                else
                {
                    List<int> options = guessCfg.GuessOptions
                        .Where(o => o > 0)
                        .ToList();
                    if (options.Count == 0)
                        options = tables.TeamOptionByTeamId.Values.OrderBy(o => o).ToList();

                    Dictionary<int, long> weights = new();
                    foreach (int optId in options)
                        weights[optId] = 50 + (DeterministicHash(roundId * 31 + guessId, optId) % 25);

                    foreach (RaceData player in allPlayers)
                    {
                        RaceStoredGuessInfo? vote = isGlobal
                            ? player.GlobalGuesses.GetValueOrDefault(guessId)
                            : player.RoundGuesses.GetValueOrDefault(roundId)?.Guesses.GetValueOrDefault(guessId);
                        if (vote is not null && vote.OptionId > 0 && weights.ContainsKey(vote.OptionId))
                            weights[vote.OptionId] += 100;
                    }

                    // Key 0 holds option-based support rates per XRaceModel:AnalysisBaseSupport.
                    info.CharacterSupportDict[0] = new RaceGuessCharacterSupportInfo
                    {
                        SupportRate = 0,
                        Option2SupportRateDict = NormalizeToPercentages(weights)
                    };
                }

                infos.Add(info);
            }

            return infos;
        }

        private static Dictionary<int, int> NormalizeToPercentages(Dictionary<int, long> weights)
        {
            Dictionary<int, int> result = new(weights.Count);
            if (weights.Count == 0)
                return result;

            long total = weights.Values.Sum();
            if (total <= 0)
            {
                int even = 100 / weights.Count;
                foreach (int key in weights.Keys)
                    result[key] = even;
                return result;
            }

            List<int> keys = weights.Keys.OrderBy(k => k).ToList();
            int assigned = 0;
            for (int i = 0; i < keys.Count; i++)
            {
                int key = keys[i];
                int pct = i == keys.Count - 1
                    ? Math.Max(0, 100 - assigned)
                    : (int)(weights[key] * 100 / total);
                result[key] = pct;
                assigned += pct;
            }

            return result;
        }

        [RequestPacketHandler("RaceRankQueryRequest")]
        public static void RaceRankQueryRequestHandler(Session session, Packet.Request packet)
        {
            _ = packet.Deserialize<RaceRankQueryRequest>();
            RaceTables tables = Tables.Value;
            if (tables.Activity is null)
            {
                session.SendResponse(new RaceRankQueryResponse { Code = RaceActivityNotExist }, packet.Id);
                return;
            }

            (List<XRaceRankPlayerInfo> ranked, XRaceRankPlayerInfo? selfInfo, int selfRank, int totalCount) =
                BuildLeaderboard(session.player.PlayerData.Id, tables.Activity.Id, guildFilter: null);

            session.SendResponse(new RaceRankQueryResponse
            {
                Code = SuccessCode,
                RankPlayerInfos = ranked,
                SelfRankPlayer = selfInfo,
                SelfRank = selfRank,
                TotalCount = totalCount
            }, packet.Id);
        }

        [RequestPacketHandler("RaceGuildRankQueryRequest")]
        public static void RaceGuildRankQueryRequestHandler(Session session, Packet.Request packet)
        {
            _ = packet.Deserialize<RaceGuildRankQueryRequest>();
            RaceTables tables = Tables.Value;
            if (tables.Activity is null)
            {
                session.SendResponse(new RaceGuildRankQueryResponse { Code = RaceActivityNotExist }, packet.Id);
                return;
            }

            Guild? guild = GuildModule.FindMembership(session.player.PlayerData.Id);
            if (guild is null)
            {
                session.SendResponse(new RaceGuildRankQueryResponse { Code = RaceNotInGuild }, packet.Id);
                return;
            }

            HashSet<long> memberIds = guild.MemberIds.ToHashSet();
            (List<XRaceRankPlayerInfo> ranked, XRaceRankPlayerInfo? selfInfo, int selfRank, int totalCount) =
                BuildLeaderboard(session.player.PlayerData.Id, tables.Activity.Id, memberIds);

            session.SendResponse(new RaceGuildRankQueryResponse
            {
                Code = SuccessCode,
                RankPlayerInfos = ranked,
                SelfRankPlayer = selfInfo,
                SelfRank = selfRank,
                TotalCount = totalCount
            }, packet.Id);
        }

        // AscNet missing-retail policy: local server/guild leaderboard over persisted RaceData records.
        private static (List<XRaceRankPlayerInfo> Top, XRaceRankPlayerInfo? Self, int SelfRank, int TotalCount)
            BuildLeaderboard(long selfPlayerId, int activityId, HashSet<long>? guildFilter)
        {
            DateTimeOffset now = UtcNow();
            long seasonIndex = GetSeasonIndex(now);
            // Ensure caller exists in RaceData for the active season so self entry is always available on reload.
            RaceData selfData = LoadOrRolloverPlayerData(selfPlayerId, activityId, now);
            List<RaceData> rows = RaceData.FindAllByActivity(activityId)
                .Where(r => r.SeasonIndex == seasonIndex || r.SeasonIndex == 0)
                .ToList();
            if (rows.All(r => r.PlayerId != selfPlayerId))
                rows.Add(selfData);

            if (guildFilter is not null)
                rows = rows.Where(r => guildFilter.Contains(r.PlayerId)).ToList();

            List<RaceData> ordered = rows
                .OrderByDescending(r => r.Score)
                .ThenBy(r => r.PlayerId)
                .ToList();

            List<long> playerIds = ordered.Select(r => r.PlayerId).ToList();
            Dictionary<long, Player> playersById = Player.collection
                .Find(Builders<Player>.Filter.In(p => p.PlayerData.Id, playerIds))
                .ToList()
                .ToDictionary(p => p.PlayerData.Id);

            List<XRaceRankPlayerInfo> top = new();
            XRaceRankPlayerInfo? selfInfo = null;
            int selfRank = 0;

            for (int i = 0; i < ordered.Count; i++)
            {
                RaceData row = ordered[i];
                int rank = i + 1;
                Player? player = playersById.GetValueOrDefault(row.PlayerId);
                Guild? memberGuild = GuildModule.FindMembership(row.PlayerId);

                XRaceRankPlayerInfo entry = new()
                {
                    Id = row.PlayerId,
                    Name = player?.PlayerData.Name ?? $"Commandant {row.PlayerId}",
                    GuildName = memberGuild?.Name ?? string.Empty,
                    HeadPortraitId = (int)(player?.PlayerData.CurrHeadPortraitId ?? 0),
                    HeadFrameId = (int)(player?.PlayerData.CurrHeadFrameId ?? 0),
                    Score = row.Score,
                    RaceTitle = BuildRaceTitleDto(row)
                };

                if (i < 100)
                    top.Add(entry);
                if (row.PlayerId == selfPlayerId)
                {
                    selfInfo = entry;
                    selfRank = rank;
                }
            }

            return (top, selfInfo, selfRank, ordered.Count);
        }

        [RequestPacketHandler("RaceWearTitleRequest")]
        public static void RaceWearTitleRequestHandler(Session session, Packet.Request packet)
        {
            RaceWearTitleRequest? request = TryDeserialize<RaceWearTitleRequest>(packet);
            if (request is null)
            {
                session.SendResponse(new RaceWearTitleResponse { Code = ParamsErrorCode }, packet.Id);
                return;
            }

            RaceTables tables = Tables.Value;
            if (tables.Activity is null)
            {
                session.SendResponse(new RaceWearTitleResponse { Code = RaceActivityNotExist }, packet.Id);
                return;
            }

            List<int> requestedIds = request.TitleIds ?? new List<int>();
            int wearLimit = tables.Activity.TitleWearLimit;
            if (requestedIds.Count > wearLimit)
            {
                session.SendResponse(new RaceWearTitleResponse { Code = RaceTitleWearLimitExceed }, packet.Id);
                return;
            }

            RaceData data = LoadOrRolloverPlayerData(session.player.PlayerData.Id, tables.Activity.Id, UtcNow());
            HashSet<int> seenIds = new();
            HashSet<int> seenGroups = new();

            foreach (int titleId in requestedIds)
            {
                if (!seenIds.Add(titleId))
                {
                    session.SendResponse(new RaceWearTitleResponse { Code = RaceTitleWearRepeat }, packet.Id);
                    return;
                }

                if (!tables.TitlesByIdAndLevel.TryGetValue(titleId, out Dictionary<int, RaceTitleTable>? levels))
                {
                    session.SendResponse(new RaceWearTitleResponse { Code = RaceTitleTemplateNotFound }, packet.Id);
                    return;
                }

                if (!data.Titles.TryGetValue(titleId, out RaceStoredTitleInfo? owned)
                    || !levels.TryGetValue(owned.Level, out RaceTitleTable? titleRow))
                {
                    session.SendResponse(new RaceWearTitleResponse { Code = RaceTitleNotUnlock }, packet.Id);
                    return;
                }

                if (titleRow.Type != RaceTitleType.Wear)
                {
                    session.SendResponse(new RaceWearTitleResponse { Code = RaceTitleCanNotWear }, packet.Id);
                    return;
                }

                if (titleRow.GroupId > 0 && !seenGroups.Add(titleRow.GroupId))
                {
                    session.SendResponse(new RaceWearTitleResponse { Code = RaceTitleWearGroupRepeat }, packet.Id);
                    return;
                }
            }

            data.WearTitleIds = requestedIds.ToList();
            data.Save();

            // Send RaceWearTitleResponse BEFORE NotifyRaceTitleWearChange so XRaceAgency's
            // version check (request.Version == _TitleDataVersion) succeeds without tripping MarkTitleWearDirty().
            session.SendResponse(new RaceWearTitleResponse
            {
                Code = SuccessCode,
                WearTitleIds = data.WearTitleIds.ToList()
            }, packet.Id);

            session.SendPush(new NotifyRaceTitleWearChange
            {
                RaceTitle = BuildRaceTitleDto(data)
            });
        }

        [RequestPacketHandler("RaceGetNewsRequest")]
        public static void RaceGetNewsRequestHandler(Session session, Packet.Request packet)
        {
            _ = packet.Deserialize<RaceGetNewsRequest>();
            RaceTables tables = Tables.Value;
            if (tables.Activity is null)
            {
                session.SendResponse(new RaceGetNewsResponse { Code = RaceActivityNotExist }, packet.Id);
                return;
            }

            DateTimeOffset now = UtcNow();
            long nowUnix = now.ToUnixTimeSeconds();
            Dictionary<int, RaceRoundEtcdConfig> roundConfigs = BuildRoundConfigs(now);
            Dictionary<int, SimulatedRoundOutcome> outcomes = SimulateAllRounds(roundConfigs);

            // AscNet missing-retail policy: synthesize pre/post race event records from RaceRoundClient,
            // RaceHomeNews, and RaceCharacter tables with deterministic stable IDs per (round.Id, isBefore).
            List<XRaceEventRecord> records = new();
            foreach (RaceRoundClientTable round in tables.OrderedRounds)
            {
                if (!roundConfigs.TryGetValue(round.Id, out RaceRoundEtcdConfig? cfg)
                    || !outcomes.TryGetValue(round.Id, out SimulatedRoundOutcome? outcome))
                {
                    continue;
                }

                int leadCharId = outcome.Participants.FirstOrDefault();
                RaceCharacterTable? leadChar = tables.Characters.GetValueOrDefault(leadCharId);
                RaceHomeNewsTable? newsTemplate = tables.HomeNews.Count > 0
                    ? tables.HomeNews[(round.Id - 1) % tables.HomeNews.Count]
                    : null;

                string title = string.IsNullOrEmpty(round.SubTitle)
                    ? round.Name ?? $"Round {round.Id}"
                    : $"{round.Name} - {round.SubTitle}";

                records.Add(new XRaceEventRecord
                {
                    Id = round.Id * 10 + 1,
                    RaceId = round.Id,
                    IsBefore = true,
                    Title = title,
                    Name = leadChar?.Name ?? "Kuroro News",
                    Icon = leadChar?.Icon ?? string.Empty,
                    IconBg = string.Empty,
                    Decs = newsTemplate?.Desc ?? $"{title} is about to begin!"
                });

                if (IsRoundFinished(cfg, nowUnix))
                {
                    int winnerCharId = outcome.CharacterRoundRank.OrderBy(kv => kv.Value).FirstOrDefault().Key;
                    RaceCharacterTable? winnerChar = tables.Characters.GetValueOrDefault(winnerCharId);
                    records.Add(new XRaceEventRecord
                    {
                        Id = round.Id * 10 + 2,
                        RaceId = round.Id,
                        IsBefore = false,
                        Title = $"{title} Results",
                        Name = winnerChar?.Name ?? "Kuroro News",
                        Icon = winnerChar?.Icon ?? string.Empty,
                        IconBg = string.Empty,
                        Decs = $"{winnerChar?.Name ?? "The leader"} crossed the finish line first in {title}!"
                    });
                }
            }

            session.SendResponse(new RaceGetNewsResponse
            {
                Code = SuccessCode,
                NewsConfigs = records
            }, packet.Id);
        }

        #endregion

        #region Danmaku & Live/Playback Handlers

        [RequestPacketHandler("RaceRegisterRaceLiveRequest")]
        public static void RaceRegisterRaceLiveRequestHandler(Session session, Packet.Request packet)
        {
            _ = packet.Deserialize<RaceRegisterRaceLiveRequest>();
            if (session.player is not null)
                LiveSessions[session.player.PlayerData.Id] = session;

            session.SendResponse(new RaceRegisterRaceLiveResponse
            {
                Code = SuccessCode,
                ServerTimeMs = UtcNow().ToUnixTimeMilliseconds()
            }, packet.Id);
        }

        [RequestPacketHandler("RaceUnregisterRaceLiveRequest")]
        public static void RaceUnregisterRaceLiveRequestHandler(Session session, Packet.Request packet)
        {
            _ = packet.Deserialize<RaceUnregisterRaceLiveRequest>();
            if (session.player is not null)
                LiveSessions.TryRemove(session.player.PlayerData.Id, out _);

            session.SendResponse(new RaceUnregisterRaceLiveResponse { Code = SuccessCode }, packet.Id);
        }

        [RequestPacketHandler("RaceSendDanmakuRequest")]
        public static void RaceSendDanmakuRequestHandler(Session session, Packet.Request packet)
        {
            RaceSendDanmakuRequest? request = TryDeserialize<RaceSendDanmakuRequest>(packet);
            if (request is null)
            {
                session.SendResponse(new RaceSendDanmakuResponse { Code = ParamsErrorCode }, packet.Id);
                return;
            }

            RaceTables tables = Tables.Value;
            if (tables.Activity is null)
            {
                session.SendResponse(new RaceSendDanmakuResponse { Code = RaceActivityNotExist }, packet.Id);
                return;
            }

            if (session.player is null || !LiveSessions.ContainsKey(session.player.PlayerData.Id))
            {
                session.SendResponse(new RaceSendDanmakuResponse { Code = RaceDanmakuNotRegistered }, packet.Id);
                return;
            }

            if (!tables.Danmakus.TryGetValue(request.DanmakuId, out RaceDanmakuTable? danmakuCfg))
            {
                session.SendResponse(new RaceSendDanmakuResponse { Code = RaceDanmakuTemplateNotFound }, packet.Id);
                return;
            }

            DateTimeOffset now = UtcNow();
            long seasonIndex = GetSeasonIndex(now);
            Dictionary<int, RaceRoundEtcdConfig> roundConfigs = BuildRoundConfigs(now);
            int curRoundId = ResolveCurrentRoundId(roundConfigs, now);
            int targetRoundId = curRoundId > 0
                ? curRoundId
                : roundConfigs.Values.OrderBy(x => x.StartTimeLong).ThenBy(x => x.Id).Last().Id;

            if (danmakuCfg.CharacterLimit > 0)
            {
                Dictionary<int, SimulatedRoundOutcome> outcomes = SimulateAllRounds(roundConfigs);
                if (!outcomes[targetRoundId].Participants.Contains(danmakuCfg.CharacterLimit))
                {
                    session.SendResponse(new RaceSendDanmakuResponse { Code = RaceDanmakuRaceIdNotMatch }, packet.Id);
                    return;
                }
            }

            int segmentDuration = GetConfigInt(tables, "DanmakuSegmentDuration", 3);
            int poolMaxCount = Math.Max(1, GetConfigInt(tables, "DanmakuPoolMaxCount", 100));
            long elapsedSec = Math.Max(0, now.ToUnixTimeSeconds() - roundConfigs[targetRoundId].StartTimeLong);
            int rangeId = (int)(elapsedSec / Math.Max(1, segmentDuration));

            lock (DanmakuLock)
            {
                // Prune older seasons so static pool stays bounded across rollovers.
                if (DanmakuRoundTotals.Keys.Any(k => k.SeasonIndex != seasonIndex))
                {
                    foreach (var staleKey in DanmakuCounts.Keys.Where(k => k.SeasonIndex != seasonIndex).ToList())
                        DanmakuCounts.Remove(staleKey);
                    foreach (var staleTotalKey in DanmakuRoundTotals.Keys.Where(k => k.SeasonIndex != seasonIndex).ToList())
                        DanmakuRoundTotals.Remove(staleTotalKey);
                }

                (long, int) roundKey = (seasonIndex, targetRoundId);
                int currentTotal = DanmakuRoundTotals.GetValueOrDefault(roundKey);
                if (currentTotal < poolMaxCount)
                {
                    (long, int, int, int) countKey = (seasonIndex, targetRoundId, rangeId, request.DanmakuId);
                    DanmakuCounts[countKey] = DanmakuCounts.GetValueOrDefault(countKey) + 1;
                    DanmakuRoundTotals[roundKey] = currentTotal + 1;
                }
            }

            XRaceNotifyDanmaku push = new()
            {
                RoundId = targetRoundId,
                DanmakuRangeList =
                [
                    new RaceDanmakuRange
                    {
                        RangeId = rangeId,
                        Counts = new Dictionary<int, int> { [request.DanmakuId] = 1 }
                    }
                ]
            };

            foreach (Session liveSession in LiveSessions.Values)
                liveSession.SendPush(push);

            session.SendResponse(new RaceSendDanmakuResponse { Code = SuccessCode }, packet.Id);
        }

        [RequestPacketHandler("RaceGetDanmakuRequest")]
        public static void RaceGetDanmakuRequestHandler(Session session, Packet.Request packet)
        {
            RaceGetDanmakuRequest? request = TryDeserialize<RaceGetDanmakuRequest>(packet);
            if (request is null)
            {
                session.SendResponse(new RaceGetDanmakuResponse { Code = ParamsErrorCode }, packet.Id);
                return;
            }

            RaceTables tables = Tables.Value;
            if (!tables.Rounds.ContainsKey(request.RoundId))
            {
                session.SendResponse(new RaceGetDanmakuResponse { Code = RaceRoundConfigNotExist }, packet.Id);
                return;
            }

            long seasonIndex = GetSeasonIndex(UtcNow());
            Dictionary<int, Dictionary<int, int>> ranges = new();
            lock (DanmakuLock)
            {
                foreach (((long sIdx, int rId, int rangeId, int danmakuId), int count) in DanmakuCounts)
                {
                    if (sIdx != seasonIndex || rId != request.RoundId || count <= 0)
                        continue;
                    if (!ranges.TryGetValue(rangeId, out Dictionary<int, int>? bucket))
                    {
                        bucket = new Dictionary<int, int>();
                        ranges[rangeId] = bucket;
                    }
                    bucket[danmakuId] = bucket.GetValueOrDefault(danmakuId) + count;
                }
            }

            List<RaceDanmakuRange> list = ranges
                .OrderBy(kv => kv.Key)
                .Select(kv => new RaceDanmakuRange
                {
                    RangeId = kv.Key,
                    Counts = kv.Value
                })
                .ToList();

            session.SendResponse(new RaceGetDanmakuResponse
            {
                Code = SuccessCode,
                DanmakuRangeList = list
            }, packet.Id);
        }

        [RequestPacketHandler("RaceGetRacePlaybackReportHashRequest")]
        public static void RaceGetRacePlaybackReportHashRequestHandler(Session session, Packet.Request packet)
        {
            _ = packet.Deserialize<RaceGetRacePlaybackReportHashRequest>();
            session.SendResponse(new RaceGetRacePlaybackReportHashResponse { Code = RaceReportNotExist }, packet.Id);
        }

        [RequestPacketHandler("RaceGetRacePlaybackRequest")]
        public static void RaceGetRacePlaybackRequestHandler(Session session, Packet.Request packet)
        {
            _ = packet.Deserialize<RaceGetRacePlaybackRequest>();
            session.SendResponse(new RaceGetRacePlaybackResponse { Code = RaceReportNotExist }, packet.Id);
        }

        [RequestPacketHandler("RaceGetPlaybackRankResultRequest")]
        public static void RaceGetPlaybackRankResultRequestHandler(Session session, Packet.Request packet)
        {
            RaceGetPlaybackRankResultRequest? request = TryDeserialize<RaceGetPlaybackRankResultRequest>(packet);
            if (request is null)
            {
                session.SendResponse(new RaceGetRacePlaybackRankResultResponse { Code = ParamsErrorCode }, packet.Id);
                return;
            }

            DateTimeOffset now = UtcNow();
            long nowUnix = now.ToUnixTimeSeconds();
            Dictionary<int, RaceRoundEtcdConfig> roundConfigs = BuildRoundConfigs(now);
            if (!roundConfigs.TryGetValue(request.RoundId, out RaceRoundEtcdConfig? cfg) || !IsRoundFinished(cfg, nowUnix))
            {
                session.SendResponse(new RaceGetRacePlaybackRankResultResponse { Code = RaceReportNotExist }, packet.Id);
                return;
            }

            Dictionary<int, SimulatedRoundOutcome> outcomes = SimulateAllRounds(roundConfigs);
            session.SendResponse(new RaceGetRacePlaybackRankResultResponse
            {
                Code = SuccessCode,
                RankResults = outcomes[request.RoundId].RoundResult.RankResult
            }, packet.Id);
        }

        [RequestPacketHandler("RaceTestGetRaceReportRequest")]
        public static void RaceTestGetRaceReportRequestHandler(Session session, Packet.Request packet)
        {
            _ = packet.Deserialize<RaceTestGetRaceReportRequest>();
            session.SendResponse(new RaceTestGetRaceReportResponse { Code = RaceReportNotExist }, packet.Id);
        }

        #endregion

        private static T? TryDeserialize<T>(Packet.Request packet) where T : class
        {
            try
            {
                return packet.Deserialize<T>();
            }
            catch (MessagePackSerializationException)
            {
                return null;
            }
        }

        private static int GetConfigInt(RaceTables tables, string key, int fallback)
        {
            if (tables.ConfigValues.TryGetValue(key, out string? raw)
                && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            {
                return parsed;
            }
            return fallback;
        }
    }
}
