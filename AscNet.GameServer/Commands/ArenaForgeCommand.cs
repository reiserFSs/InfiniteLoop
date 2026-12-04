using AscNet.Common.Database;
using AscNet.GameServer.Handlers;

namespace AscNet.GameServer.Commands
{
    [CommandName("arenaforge")]
    internal class ArenaForgeCommand : Command
    {
        public ArenaForgeCommand(Session session, string[] args, bool validate = true) : base(session, args, validate) { }

        public override string Help => "Custom boss-rush encounter composer: /arenaforge arm <code> | clear | status | pb [code]";

        [Argument(0, @"^(arm|clear|status|pb)$", "Action: arm, clear, status, or pb", ArgumentFlags.IgnoreCase)]
        protected string Action { get; set; } = string.Empty;

        [Argument(1, @"^[^\s]+$", "Arena Forge share code (AF1:...)", ArgumentFlags.Optional)]
        protected string Code { get; set; } = string.Empty;

        public override void Execute()
        {
            if (Action.Equals("arm", StringComparison.OrdinalIgnoreCase))
            {
                string rawCode = string.Concat(args.Skip(1)).Trim();
                if (string.IsNullOrEmpty(rawCode))
                    throw new CommandMessageCallbackException("Usage: /arenaforge arm <AF1:...>");

                if (!ArenaForgeModule.TryParseShareCode(rawCode, out ArenaForgeSpec? spec, out string error))
                    throw new CommandMessageCallbackException($"Invalid Arena Forge code: {error}");

                ArenaForgeModule.Arm(session, spec!);
                string canonical = ArenaForgeModule.FormatShareCode(spec!);
                int totalEnemies = spec!.Waves.Sum(w => w.Enemies.Sum(e => e.Count));
                throw new CommandMessageCallbackException(
                    $"Arena Forge armed on stage {spec.StageId} ({spec.Waves.Count} wave(s), {totalEnemies} enemy slot(s), ATK +{spec.AtkLevel}, HP +{spec.HpLevel}). Code: {canonical}");
            }

            if (Action.Equals("clear", StringComparison.OrdinalIgnoreCase))
            {
                bool wasArmed = ArenaForgeModule.Disarm(session);
                throw new CommandMessageCallbackException(wasArmed
                    ? "Arena Forge disarmed. Reform stages now use normal rules."
                    : "Arena Forge was not armed.");
            }

            if (Action.Equals("status", StringComparison.OrdinalIgnoreCase))
            {
                ArenaForgeSpec? armed = ArenaForgeModule.GetArmed(session);
                if (armed is null)
                    throw new CommandMessageCallbackException("Arena Forge is not armed. Use /arenaforge arm <AF1:...>");

                string canonical = ArenaForgeModule.FormatShareCode(armed);
                string pbText = session.player.ArenaForgePbs is { } pbs && pbs.TryGetValue(canonical, out ArenaForgePbRecord? pb)
                    ? $" | PB: {ArenaForgeModule.FormatDuration(pb.BestTimeMs)} ({pb.Clears} clears)"
                    : " | PB: none";
                throw new CommandMessageCallbackException($"Arena Forge armed: {canonical}{pbText}");
            }

            if (Action.Equals("pb", StringComparison.OrdinalIgnoreCase))
            {
                Dictionary<string, ArenaForgePbRecord> pbs = session.player.ArenaForgePbs ?? [];
                string rawCode = string.Concat(args.Skip(1)).Trim();
                if (!string.IsNullOrEmpty(rawCode))
                {
                    if (!ArenaForgeModule.TryParseShareCode(rawCode, out ArenaForgeSpec? spec, out string error))
                        throw new CommandMessageCallbackException($"Invalid Arena Forge code: {error}");

                    string canonical = ArenaForgeModule.FormatShareCode(spec!);
                    if (!pbs.TryGetValue(canonical, out ArenaForgePbRecord? record))
                        throw new CommandMessageCallbackException($"No PB recorded yet for {canonical}.");

                    throw new CommandMessageCallbackException(
                        $"PB for {canonical}: {ArenaForgeModule.FormatDuration(record.BestTimeMs)} ({record.Clears} clears).");
                }

                ArenaForgeSpec? armed = ArenaForgeModule.GetArmed(session);
                if (armed is not null)
                {
                    string canonical = ArenaForgeModule.FormatShareCode(armed);
                    if (pbs.TryGetValue(canonical, out ArenaForgePbRecord? record))
                        throw new CommandMessageCallbackException(
                            $"PB for armed {canonical}: {ArenaForgeModule.FormatDuration(record.BestTimeMs)} ({record.Clears} clears).");
                }

                if (pbs.Count == 0)
                    throw new CommandMessageCallbackException("No Arena Forge PBs recorded yet.");

                IEnumerable<string> lines = pbs
                    .OrderBy(entry => entry.Value.BestTimeMs)
                    .Take(5)
                    .Select(entry => $"{ArenaForgeModule.FormatDuration(entry.Value.BestTimeMs)} ({entry.Value.Clears}x) {entry.Key}");
                throw new CommandMessageCallbackException($"Arena Forge PBs ({pbs.Count} total):\n" + string.Join('\n', lines));
            }

            throw new CommandMessageCallbackException("Usage: /arenaforge arm <code> | clear | status | pb [code]");
        }
    }

    // Short alias: /af arm ... == /arenaforge arm ...
    [CommandName("af")]
    internal sealed class AfCommand : ArenaForgeCommand
    {
        public AfCommand(Session session, string[] args, bool validate = true) : base(session, args, validate) { }
    }
}
