using AscNet.Common.MsgPack;
using AscNet.GameServer.Handlers;

namespace AscNet.GameServer.Game
{
    public class BossSinglePendingScore
    {
        public int StageId { get; init; }
        public int StageType { get; init; }
        public bool IsWin { get; init; }
        public int SectionId { get; init; }
        public int BuffGroup { get; init; }
        public Dictionary<int, int> BuffChoices { get; init; } = new();
        public BossSingleFightResult Result { get; init; } = new();
        public List<int> Characters { get; init; } = new();
        public List<int> Partners { get; init; } = new();
    }

    public abstract record FightBinding
    {
        private FightBinding() { }

        public sealed record Standard : FightBinding
        {
            public static readonly Standard Instance = new();
        }

        public sealed record BossInshot(PendingBossInshotFight Pending) : FightBinding;

        public sealed record ArenaForge(ArenaForgeSpec Spec) : FightBinding;
    }

    public abstract record ActiveFightContext
    {
        private ActiveFightContext() { }

        public sealed record Idle : ActiveFightContext
        {
            public static readonly Idle Instance = new();
        }

        public sealed record Active(Fight Fight, FightBinding Binding) : ActiveFightContext;

        public sealed record PendingBossInshot(PendingBossInshotFight Pending) : ActiveFightContext;

        public sealed record AwaitingBossSingleSave(BossSinglePendingScore PendingScore) : ActiveFightContext;
    }

    public class Fight
    {
        public PreFightRequest PreFight { get; }
        public uint FightId { get; }
        public string Uuid { get; }
        public int ArenaChallengeId { get; }
        public int ArenaActivityNo { get; }

        public Fight(
            PreFightRequest preFight,
            uint fightId = 0,
            string? uuid = null,
            int arenaChallengeId = 0,
            int arenaActivityNo = 0)
        {
            PreFight = preFight;
            FightId = fightId;
            Uuid = uuid ?? string.Empty;
            ArenaChallengeId = arenaChallengeId;
            ArenaActivityNo = arenaActivityNo;
        }
    }
}
