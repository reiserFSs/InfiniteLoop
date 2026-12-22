using AscNet.Common.Database;
using AscNet.Table.V2.share.fuben.bosssingle;

namespace AscNet.GameServer.Handlers
{
    // What the database tool's Phantom Pain Cage screen shows. It reads the saved state as it is (no login
    // reconciliation, so a read never changes anything); the tool's writes go through the /ppc command steps.
    internal partial class BossModule
    {
        internal sealed record ToolTier(int LevelType, int GradeType, int MinLevel, int MaxLevel, int WeekChallengeCount);

        internal sealed record ToolOption(int Id, string Name);

        internal sealed record ToolView(int LevelType, IReadOnlyList<ToolTier> Tiers, int AttemptsUsed, int AttemptsLimit, int WeekChallengeCount,
            int TotalScore, int MaxScore, int CodexRecords, IReadOnlyList<ToolOption> Bosses, int SelectedBoss,
            IReadOnlyList<ToolOption> Weaknesses, int SelectedWeakness, string IntensiveLock, long IntensiveNeedScore, int IntensiveNeedGrade);

        internal static ToolView ToolRead(Player player)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            SimulatedBattlefieldState state = player.SimulatedBattlefield ?? new SimulatedBattlefieldState();
            int playerLevel = checked((int)player.PlayerData.Level);
            List<ToolTier> tiers = Grades.Value
                .Where(row => row.AfreshId == CurrentAfreshId && playerLevel >= row.MinPlayerLevel && playerLevel <= row.MaxPlayerLevel)
                .GroupBy(row => row.LevelType)
                .Select(group => group.First())
                .OrderBy(row => row.LevelType)
                .Select(row => new ToolTier(row.LevelType, row.GradeType, row.MinPlayerLevel, row.MaxPlayerLevel, row.WeekChallengeCount))
                .ToList();
            BossSingleGradeTable? grade = state.BossLevelType > 0 ? Grades.Value.FirstOrDefault(row => row.LevelType == state.BossLevelType) : null;
            int attemptsUsed = state.BossChallengeResetDay == CurrentResetDay(now) ? state.BossChallengeCount : 0;

            List<ToolOption> bosses = [];
            int selectedBoss = 0;
            string lockReason = "no-grade";
            long needScore = 0;
            int needGrade = 0;
            BossSingleChallengeGradeTable? challengeGrade = ChallengeGrades.Value
                    .Where(row => grade is not null && grade.GradeType >= row.NeedGradeType)
                    .OrderByDescending(row => row.LevelType)
                    .FirstOrDefault()
                ?? ChallengeGrades.Value.OrderBy(row => row.NeedGradeType).ThenBy(row => row.LevelType).FirstOrDefault();
            if (challengeGrade is not null)
            {
                foreach ((int logicalId, int tableId) in IntensiveSections(challengeGrade))
                {
                    bosses.Add(new ToolOption(logicalId, IntensiveBossName(logicalId)));
                    if (state.BossChallengeSelectedSection == tableId || state.BossChallengeSelectedSection == logicalId)
                        selectedBoss = logicalId;
                }
                needScore = challengeGrade.NeedScore;
                needGrade = challengeGrade.NeedGradeType;
                lockReason = grade is null ? "no-tier"
                    : grade.GradeType < challengeGrade.NeedGradeType ? "low-tier"
                    : state.BossTotalScore < challengeGrade.NeedScore ? "low-score"
                    : "open";
            }
            List<ToolOption> weaknesses = ChallengeFeatureGroups.Value
                .Select(group => new ToolOption(group.Id, DescribeFeatureGroup(group)))
                .ToList();
            return new ToolView(state.BossLevelType, tiers, attemptsUsed, grade is null ? 0 : CurrentChallengeLimit(grade, now),
                grade?.WeekChallengeCount ?? 0, state.BossTotalScore, state.BossMaxScore,
                state.BossTrialScores.Count + state.BossBestiaryScores.Count, bosses, selectedBoss, weaknesses,
                state.BossChallengeSelectedFeatureGroup, lockReason, needScore, needGrade);
        }
    }
}
