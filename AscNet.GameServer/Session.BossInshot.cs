namespace AscNet.GameServer;

public abstract record BossInshotFightKind
{
    private BossInshotFightKind() { }
    public sealed record Normal : BossInshotFightKind
    {
        public static readonly Normal Instance = new();
    }
    public sealed record Tower(int TowerId) : BossInshotFightKind;
}

public abstract record BossInshotSettlement
{
    private BossInshotSettlement() { }
    public sealed record Pending : BossInshotSettlement
    {
        public static readonly Pending Instance = new();
    }
    public sealed record Settled(int Score, bool WasNewRecord) : BossInshotSettlement;
}

public sealed class PendingBossInshotFight
{
    public int ActivityId { get; init; }
    public BossInshotFightKind Kind { get; init; } = BossInshotFightKind.Normal.Instance;
    public uint StageId { get; init; }
    public uint FightId { get; init; }
    public int CharacterConfigId { get; init; }
    public int CharacterId { get; init; }
    public BossInshotSettlement Settlement { get; set; } = BossInshotSettlement.Pending.Instance;
}

public partial class Session
{
    public PendingBossInshotFight? PendingBossInshotFight { get; set; }
    /// <summary>Practice-stage skill chosen by BossInshotSelectSkillRequest; consumed by the next BossInshot PreFight.</summary>
    public (int StageId, int EventId)? SelectedBossInshotSkill { get; set; }
}
