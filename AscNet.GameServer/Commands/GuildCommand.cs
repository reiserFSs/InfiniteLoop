using AscNet.Common;
using AscNet.Common.Database;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.guild;

namespace AscNet.GameServer.Commands
{
    [CommandName("guild")]
    internal class GuildCommand : Command
    {
        public GuildCommand(Session session, string[] args, bool validate = true) : base(session, args, validate) { }

        public override string Help => "Command to fund your guild: contribution, Command Bureau EXP, Beacon Amplifier points, Cooperation Merit and the guild level. Guild values are shared by every member.";

        [Argument(0, @"^add$|^set$|^level$", "The operation selected (add, set, level)", ArgumentFlags.IgnoreCase)]
        string Op { get; set; } = string.Empty;

        [Argument(1, @"^(contribution|exp|beacon|merit)$|^[0-9]+$|^max$", "add/set: contribution, exp, beacon or merit; level: the target guild level or 'max'", ArgumentFlags.IgnoreCase)]
        string Target { get; set; } = string.Empty;

        [Argument(2, @"^[0-9]+$", "add: the amount to add; set: the new value (add/set only)", ArgumentFlags.Optional)]
        string Amount { get; set; } = string.Empty;

        // Items 38/40/46/62723 live on the guild record (Docs/items.md); GuildModule funds them with the real handlers' rules and pushes.
        private static readonly Dictionary<string, (int ItemId, string Label)> Kinds = new()
        {
            ["contribution"] = (38, "Guild contribution"),
            ["exp"] = (40, "Command Bureau EXP"),
            ["beacon"] = (46, "Beacon Amplifier points"),
            ["merit"] = (62723, "Cooperation Merit"),
        };

        private static CommandMessageCallbackException Fail(string message) => new(message);

        public override void Execute()
        {
            long uid = session.player.PlayerData.Id;
            Guild? guild = GuildModule.FindMembership(uid);
            if (guild is null || GuildModule.Rank(guild, uid) == 5)
                throw Fail("Join a guild first: /guild needs a guild member (not a tourist).");

            string op = Op.ToLowerInvariant(), target = Target.ToLowerInvariant();
            string reply = string.Empty;
            try
            {
                if (op == "level")
                {
                    if (Amount.Length > 0 || (target != "max" && !long.TryParse(target, out _)))
                        throw Fail("Usage: /guild level <level|max>");
                    GuildModule.CommitTarget(session, guild, m => reply = RaiseLevel(m, uid, target), requireMembership: true);
                }
                else
                {
                    if (!Kinds.TryGetValue(target, out var kind) || !long.TryParse(Amount, out long amount))
                        throw Fail($"Usage: /guild {op} <contribution|exp|beacon|merit> <amount>");
                    if (amount > int.MaxValue || (op == "add" && amount < 1))
                        throw Fail("Amount must be a whole number from " + (op == "add" ? "1" : "0") + " to " + int.MaxValue + ".");
                    GuildModule.CommitTarget(session, guild, m => reply = ChangeValue(m, uid, op, kind, (int)amount), requireMembership: true);
                }
            }
            catch (ServerCodeException ex)
            {
                throw Fail($"Guild request rejected (code {ex.Code}); nothing changed.");
            }
            catch (OverflowException)
            {
                throw Fail("That would exceed the largest value the guild record can hold; nothing changed.");
            }
            throw Fail(reply);
        }

        private static string ChangeValue(GuildMutation m, long uid, string op, (int ItemId, string Label) kind, int amount)
        {
            long before = GuildModule.EconomyBalance(m.Guild, kind.ItemId);
            int limit = kind.ItemId == 62723 ? GuildModule.ShopCoinLimit : int.MaxValue;
            if (op == "set" && amount > limit)
                throw Fail($"{kind.Label} is capped at {limit}; nothing changed.");
            long delta = op == "add" ? amount : amount - before;
            if (delta > 0)
                m.AddGoods(uid, kind.ItemId, (int)delta);
            else if (delta < 0)
                m.AddCost(uid, kind.ItemId, (int)-delta);
            long after = GuildModule.EconomyBalance(m.Guild, kind.ItemId);
            string note = kind.ItemId == 38 && delta > 0 ? " (also counted as your own contribution)" : "";
            string capped = kind.ItemId == 62723 && op == "add" && after < before + amount ? $" (capped at {limit})" : "";
            return $"{kind.Label}: {before} -> {after}{capped}{note}. This is a guild-wide value: all {m.Guild.MemberIds.Count} members see it.";
        }

        private static string RaiseLevel(GuildMutation m, long uid, string target)
        {
            List<GuildLevelTable> levels = TableReaderV2.Parse<GuildLevelTable>();
            int maxLevel = levels.Max(row => row.Level);
            int to = target == "max" ? maxLevel : (int)Math.Min(long.Parse(target), int.MaxValue);
            int from = m.Guild.Level;
            if (to <= from || to > maxLevel)
                throw Fail($"The guild is level {from}; pick a level from {from + 1} to {maxLevel}. Lowering is not supported; nothing changed.");
            while (m.Guild.Level < to)
            {
                // The authored Build cost of the current level is granted as Command Bureau EXP, then the real level-up consumes it.
                int cost = levels.Single(row => row.Level == m.Guild.Level).Build;
                if (m.Guild.Build < cost)
                    m.AddGoods(uid, 40, cost - m.Guild.Build);
                GuildModule.ApplyLevelUp(m);
            }
            return $"Guild level {from} -> {m.Guild.Level} (Command Bureau EXP {m.Guild.Build}, Beacon Amplifier points {m.Guild.TalentPoint}, capacity {m.Guild.MaxMembers}). This is guild-wide: all {m.Guild.MemberIds.Count} members see it.";
        }
    }
}
