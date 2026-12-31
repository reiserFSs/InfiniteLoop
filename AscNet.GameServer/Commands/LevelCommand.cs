using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.player;

namespace AscNet.GameServer.Commands
{
    [CommandName("level")]
    internal class LevelCommand : Command
    {
        public LevelCommand(Session session, string[] args, bool validate = true) : base(session, args, validate) { }

        public override string Help => "Command to change the Commandant level";

        [Argument(0, @"^[0-9]+$|^max$", "The target level, value is number or 'max'")]
        string Level { get; set; } = string.Empty;

        public override void Execute()
        {
            List<PlayerTable> playerLevels = TableReaderV2.Parse<PlayerTable>();
            int level = Miscs.ParseIntOr(Level);

            if (Level == "max")
            {
                session.player.PlayerData.Level = playerLevels.OrderByDescending(x => x.Level).First().Level;
                NotifyPlayerLevel notifyPlayerLevel = new()
                {
                    Level = (int)session.player.PlayerData.Level
                };
                session.SendPush(notifyPlayerLevel);
                session.ExpSanityCheck();
                session.player.Save();
                session.inventory.Save();
                session.character.Save();
                MentorModule.OnPlayerLevelChanged(session);
                ArenaModule.OnPlayerLevelChanged(session);
                BossModule.OnPlayerLevelChanged(session);
                P2P.P2PBridge.SyncLocalProfile(session);
            }
            else if (playerLevels.Any(x => x.Level == level))
            {
                if (session.player.PlayerData.Level > level)
                {
                    if (P2P.P2PBridge.IsRestrictedCompetitiveCommandBlocked)
                        throw new CommandMessageCallbackException("Lowering Commandant level is disabled while Online (P2P) mode is active.");
                    session.player.PlayerData.Level = level;
                    session.player.Save();
                    P2P.P2PBridge.SyncLocalProfile(session);
                    // Waiting for SendChatResponse, pls fix later
                    Task.Run(() =>
                    {
                        try
                        {
                            // ReconnectPlayerLogout
                            session.SendPush(new ForceLogoutNotify() { Code = 1030 });
                            session.DisconnectProtocol();
                        }
                        catch { }
                    });
                    return;
                }
                session.player.PlayerData.Level = level;
                NotifyPlayerLevel notifyPlayerLevel = new()
                {
                    Level = (int)session.player.PlayerData.Level
                };
                session.SendPush(notifyPlayerLevel);
                session.ExpSanityCheck();
                session.player.Save();
                session.inventory.Save();
                session.character.Save();
                MentorModule.OnPlayerLevelChanged(session);
                ArenaModule.OnPlayerLevelChanged(session);
                BossModule.OnPlayerLevelChanged(session);
                P2P.P2PBridge.SyncLocalProfile(session);
            }
            else
            {
                throw new ArgumentException("Invalid Level!");
            }
        }
    }
}
