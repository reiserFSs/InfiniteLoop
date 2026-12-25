using AscNet.GameServer.Handlers;

namespace AscNet.GameServer.Game;

/// <summary>
/// What the game keeps in memory about saved data while nobody is connected, forgotten after the database tool writes.
/// The guild membership cache remembers "not in a guild" without checking the database again, so a player added to a
/// guild in the tool (or by undoing a change) would otherwise not see it until the server restarts.
/// </summary>
public static class DatabaseToolCaches
{
    public static void Forget() => GuildModule.InvalidateMembershipCache();
}
