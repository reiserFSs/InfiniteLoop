namespace AscNet.GameServer.Handlers.DlcFight;

/// <summary>
/// Attached to <see cref="SessionState.FightAttached"/> on a dedicated fight TCP socket so it never
/// collides with the player's authenticated main game session in <see cref="Server.Sessions"/>.
/// </summary>
public sealed class DlcFightSocketContext
{
    public string FightId { get; }
    public long WorldNo { get; }
    public long PlayerId { get; }
    public byte ControllerId { get; }
    public string Token { get; }

    public DlcFightSocketContext(string fightId, long worldNo, long playerId, byte controllerId, string token)
    {
        FightId = fightId;
        WorldNo = worldNo;
        PlayerId = playerId;
        ControllerId = controllerId;
        Token = token;
    }
}
