using AscNet.Common;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.GameServer.Game;
using AscNet.GameServer.Handlers;

namespace AscNet.GameServer.Commands
{
    [CommandName("unlock")]
    internal sealed class UnlockCommand : Command
    {
        public UnlockCommand(Session session, string[] args, bool validate = true) : base(session, args, validate) { }

        public override string Help =>
            "Unlock cosmetics the 4.9 client has. Forms: /unlock <medal|nameplate|emoji|title|chatboard|portrait> <id|all> | " +
            "/unlock furniture <furnitureId> [count]. 'portrait' covers portraits and frames. " +
            "'all' unlocks every obtainable entry (nameplates: the top tier of each group); timed entries keep their table duration. " +
            "Furniture is added to the dorm storage up to the dorm furniture cap. Replies with the counts.";

        [Argument(0, @"^(medal|nameplate|emoji|title|chatboard|portrait|furniture)$", "Kind: medal, nameplate, emoji, title, chatboard, portrait or furniture", ArgumentFlags.IgnoreCase)]
        string Kind { get; set; } = string.Empty;

        [Argument(1, @"^([0-9]+|all)$", "Table id, or 'all' (furniture: the furniture id)", ArgumentFlags.IgnoreCase)]
        string Target { get; set; } = string.Empty;

        [Argument(2, @"^[0-9]+$", "Furniture only: how many to add (default 1)", ArgumentFlags.Optional)]
        string Count { get; set; } = string.Empty;

        private static CommandMessageCallbackException Fail(string message) => new(message);

        public override void Execute()
        {
            string kind = Kind.ToLowerInvariant();
            bool all = Target.Equals("all", StringComparison.OrdinalIgnoreCase);
            int id = 0;
            if (!all && !int.TryParse(Target, out id))
                throw Fail($"Invalid id {Target}.");
            if (kind != "furniture" && Count != "")
                throw Fail("A count only applies to furniture.");
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            // The rules live in Cosmetics (shared with the database tool); this command saves and tells the client.
            try
            {
                switch (kind)
                {
                    case "medal": Medals(all, id, now); break;
                    case "nameplate": Grant("nameplates", Cosmetics.Nameplates(session, all, id, now)); break;
                    case "emoji": Grant("emojis", Cosmetics.Emojis(session, all, id, now)); break;
                    case "title": Grant("titles", Cosmetics.Titles(session, all, id)); break;
                    case "chatboard": Grant("chat boards", Cosmetics.ChatBoards(session, all, id, now)); break;
                    case "portrait": Grant("portraits", Portraits(all, id, now)); break;
                    default:
                        if (all)
                            throw Fail("Furniture takes a furniture id, not 'all'.");
                        Furniture(id);
                        break;
                }
            }
            catch (CosmeticsException ex)
            {
                throw Fail(ex.Message);
            }
        }

        private void Medals(bool all, int id, long now)
        {
            Cosmetics.MedalResult result = Cosmetics.Medals(session, all, id, now);
            if (result.Changed.Count > 0)
            {
                session.player.SaveChecked();
                session.SendPush(new NotifyMedalData
                {
                    MedalInfos = result.Changed.Select(medal => new NotifyMedalData.NotifyMedalDataMedalInfo
                    {
                        Id = medal.Id,
                        Time = medal.Time,
                        KeepTime = medal.KeepTime
                    }).ToList()
                });
            }
            throw Fail(Cosmetics.Report("medals", result.Changed.Count, result.Total, result.Already, 0, result.Timed));
        }

        private Cosmetics.Plan Portraits(bool all, int id, long now)
        {
            Cosmetics.Plan plan = Cosmetics.Portraits(session, all, id, now);
            if (plan.RefreshedHeads.Count > 0)
            {
                session.player.SaveChecked();
                session.SendPush(new NotifyHeadPortraitInfos { Heads = plan.RefreshedHeads });
            }
            else if (plan.SyncedGroup.Count > 0)
            {
                // Re-sync grouped portrait/frame so the client activates this specific group member.
                session.SendPush(new NotifyHeadPortraitInfos { Heads = plan.SyncedGroup });
            }
            return plan;
        }

        // Applies each reward through the normal grant path, persists and sends the usual pushes.
        private void Grant(string noun, Cosmetics.Plan plan)
        {
            Cosmetics.GrantResult grant = Cosmetics.Grant(session, plan);
            if (grant.Granted > 0)
            {
                session.character.SaveChecked();
                session.player.SaveChecked();
                if (grant.Pushes.ItemData.ItemDataList.Count > 0)
                    session.inventory.SaveChecked();
                grant.Pushes.SendPushes(session);
            }
            throw Fail(Cosmetics.Report(noun, grant.Granted + plan.Refreshed, plan.Total, plan.Already, plan.Unsupported + grant.Rejected, plan.Timed));
        }

        private void Furniture(int furnitureId)
        {
            int count = 1;
            if (Count != "" && (!int.TryParse(Count, out count) || count <= 0))
                count = 0;
            Cosmetics.FurnitureResult result = Cosmetics.Furniture(session, furnitureId, count);
            session.player.SaveChecked();
            result.Result.SendPushes(session);
            // The client only learns furniture from the dorm data, so resend it (same payload as login).
            session.SendPush(DormModule.BuildLoginData(session));
            throw Fail($"Added {result.Count} x furniture {furnitureId}; dorm storage now {result.Stored + result.Count} of {result.Cap}.");
        }
    }
}
