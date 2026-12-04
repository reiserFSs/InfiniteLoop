using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer;
using AscNet.GameServer.Commands;
using AscNet.Table.V2.share.config;
using AscNet.Table.V2.share.guild;
using MessagePack;

namespace AscNet.Test;

internal partial class Program
{
    // --guild-command-only: /guild add|set <contribution|exp|beacon|merit> <n> and /guild level <n|max>.
    private static void ValidateGuildCommand()
    {
        using GuildTestScope scope = new();
        LoopbackSessionHarness leader = scope.CreatePlayer(), member = scope.CreatePlayer(), outsider = scope.CreatePlayer();
        Guild seeded = scope.SeedGuild(leader, member);
        uint guildId = seeded.Id;
        long leaderId = leader.Session.player.PlayerData.Id, memberId = member.Session.player.PlayerData.Id;
        Dictionary<string, string> config = TableReaderV2.Parse<ConfigTable>().ToDictionary(row => row.Key, row => row.Value);
        int coinLimit = int.Parse(config["GuildShopCoinLimit"]);
        List<GuildLevelTable> levels = TableReaderV2.Parse<GuildLevelTable>().OrderBy(row => row.Level).ToList();

        // Reads straight from Mongo, i.e. what a BSON reload sees.
        Guild Stored() => Guild.FindById(guildId)!;
        string Run(LoopbackSessionHarness who, params string[] args)
        {
            try { new GuildCommand(who.Session, args).Execute(); }
            catch (CommandMessageCallbackException ex) { return ex.Message; }
            catch (ArgumentException ex) { return "invalid: " + ex.Message; }
            throw new InvalidDataException($"/guild {string.Join(' ', args)}: expected command feedback.");
        }
        void Ok(string line, string expected)
        {
            string message = Run(leader, line.Split(' '));
            GuildAssert(message.Contains(expected), $"/guild {line}: expected '{expected}' in '{message}'");
        }
        void Rejected(LoopbackSessionHarness who, string line)
        {
            Guild before = Stored();
            string message = Run(who, line.Split(' '));
            Guild after = Stored();
            GuildAssert(after.Version == before.Version && after.Build == before.Build && after.ContributeLeft == before.ContributeLeft
                && after.TalentPoint == before.TalentPoint && after.ShopCoin == before.ShopCoin && after.Level == before.Level,
                $"/guild {line} must leave the guild untouched: {message}");
            GuildAssert(!message.Contains("->"), $"/guild {line} must be rejected, got '{message}'");
        }
        List<NotifyGuildEvent> Events(LoopbackSessionHarness who, Func<List<NotifyGuildEvent>, bool> done)
        {
            List<NotifyGuildEvent> events = [];
            for (int waited = 0; waited < 60 && !done(events); waited++)
            {
                while (who.TryReadAvailablePacket("guild command push", out Packet packet))
                    if (packet.Type == Packet.ContentType.Push
                        && MessagePackSerializer.Deserialize<Packet.Push>(packet.Content) is { Name: nameof(NotifyGuildEvent) } push)
                        events.Add(MessagePackSerializer.Deserialize<NotifyGuildEvent>(push.Content));
                if (!done(events)) Thread.Sleep(100);
            }
            return events;
        }

        // Non-members are rejected and the guild is untouched.
        foreach (string line in new[] { "add exp 5", "set merit 1", "level 2" })
        {
            Rejected(outsider, line);
            GuildAssert(Run(outsider, line.Split(' ')).Contains("Join a guild"), $"/guild {line} must tell a non-member to join a guild");
        }

        // Every value changes and persists.
        Ok("add contribution 100", "0 -> 100");
        Guild guild = Stored();
        GuildAssert(guild.ContributeLeft == 100 && guild.GiftContribute == 100, "contribution fills the guild pool and the weekly gift counter");
        GuildAssert(guild.Members[leaderId].TotalContribute == 100 && guild.Members[leaderId].WeekContribute == 100, "contribution is credited to the caller");
        GuildAssert(guild.Members[memberId].TotalContribute == 0, "another member's contribution is untouched");
        Ok("add exp 500", "0 -> 500");
        Ok("add beacon 7", "0 -> 7");
        Ok("add merit 10", "0 -> 10");
        guild = Stored();
        GuildAssert((guild.Build, guild.TalentPoint, guild.ShopCoin) == (500, 7, 10), "exp, beacon and merit persist");
        Ok("set exp 100", "500 -> 100");
        Ok("set beacon 3", "7 -> 3");
        Ok("set merit 0", "10 -> 0");
        Ok("set contribution 50", "100 -> 50");
        guild = Stored();
        GuildAssert((guild.Build, guild.TalentPoint, guild.ShopCoin, guild.ContributeLeft) == (100, 3, 0, 50), "set raises and lowers each value");
        Ok("add exp 1", "100 -> 101");

        // A second member sees the guild-wide change, both as state and as the client's refresh push.
        GuildAssert(Guild.FindByMember(memberId)!.Build == 101, "a second member reads the same guild-wide value");
        List<NotifyGuildEvent> seen = Events(member, events => events.Any(e => e.Type == 2 && e.Value == 101));
        foreach ((int type, uint value) in new (int, uint)[] { (1, 100), (2, 500), (11, 7), (15, 10), (2, 100), (11, 3), (15, 0), (1, 50), (2, 101) })
            GuildAssert(seen.Any(e => e.Type == type && e.Value == value), $"member push NotifyGuildEvent type {type} value {value} missing; saw {string.Join(',', seen.Select(e => $"{e.Type}:{e.Value}"))}");
        GuildAssert(Run(member, "add", "merit", "1").Contains("2 members"), "a member may run the command and is told it is guild-wide");
        GuildAssert(Stored().ShopCoin == 1, "a member's grant is seen by the leader's guild read");

        // Caps and rejections leave the stored guild untouched.
        Ok($"add merit {coinLimit + 5}", $"capped at {coinLimit}");
        GuildAssert(Stored().ShopCoin == coinLimit, "merit is clamped to GuildShopCoinLimit");
        Rejected(leader, $"set merit {coinLimit + 1}");
        Rejected(leader, "add exp 2147483647");
        Rejected(leader, "add contribution 2147483647");
        Rejected(leader, "add exp 0");
        Rejected(leader, "add exp 99999999999");
        Rejected(leader, "set exp");
        Rejected(leader, "add 5 5");
        Rejected(leader, "level 1");
        Rejected(leader, $"level {levels.Max(row => row.Level) + 1}");
        Rejected(leader, "level 2 5");
        Rejected(leader, "level exp");
        foreach (string line in new[] { "add", "level", "add exp -1", "grant exp 1", "add gold 1" })
            GuildAssert(Run(leader, line.Split(' ')).StartsWith("invalid:"), $"/guild {line} must fail argument validation");

        // Guild level goes through the authored level-up (Build cost, talent points, capacity).
        Ok("set exp 0", "-> 0");
        int build = 0, talent = Stored().TalentPoint;
        for (int level = 1; level < 3; level++)
        {
            int cost = levels.Single(row => row.Level == level).Build;
            if (build < cost) build = cost;
            build -= cost;
            talent += levels.Single(row => row.Level == level + 1).TalentPoint;
        }
        Ok("level 3", "level 1 -> 3");
        guild = Stored();
        GuildAssert(guild.Level == 3 && guild.Build == build && guild.TalentPoint == talent && guild.MaxMembers == levels[2].Capacity,
            $"level 3 follows the table: level {guild.Level} build {guild.Build}/{build} talent {guild.TalentPoint}/{talent} capacity {guild.MaxMembers}");
        GuildAssert(guild.Version > seeded.Version, "the guild is saved with a version bump");
        GuildAssert(Guild.FindByMember(memberId)!.Level == 3, "a second member sees the new level");
        GuildAssert(Events(member, events => events.Any(e => e.Type == 4 && e.Value == 3)).Any(e => e.Type == 4 && e.Value == 3), "members get the level event push");
        Rejected(leader, "level 3");
        Rejected(leader, "level 2");

        // Max level converts leftover Build into talent points, as the real level-up does.
        Ok("level max", $"-> {levels.Max(row => row.Level)}");
        guild = Stored();
        GuildAssert(guild.Level == levels.Max(row => row.Level) && guild.MaxMembers == levels[^1].Capacity, "level max reaches the last authored level");
        int interval = int.Parse(config["GuildBuildIntervalWhenMaxLevel"]);
        GuildAssert(guild.Build < interval, "at max level Build is reduced below the conversion interval");
        Rejected(leader, "level max");
        int points = guild.TalentPoint, fromBuild = guild.TalentPointFromBuild;
        Ok($"add exp {interval}", "guild-wide");
        guild = Stored();
        GuildAssert(guild.TalentPoint == points + int.Parse(config["GuildTalentPointCountWhenMaxLevel"]) && guild.TalentPointFromBuild > fromBuild,
            "max-level EXP converts to talent points through the table path");
    }
}
