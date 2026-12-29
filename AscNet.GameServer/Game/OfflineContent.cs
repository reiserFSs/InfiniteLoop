using AscNet.Common.Database;
using AscNet.Common.Database.Transfer;
using AscNet.GameServer.Commands;
using AscNet.GameServer.Handlers;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace AscNet.GameServer.Game;

/// <summary>
/// The database tool's editors for game modes: War Zone, Phantom Pain Cage (with Intensive Battle and the Codex) and
/// Arena Forge personal bests. Each write runs the same step as the in-game command (/warzone, /ppc), on the player's
/// saved data through <see cref="OfflinePlayerBuild.Run"/>, so the tool cannot save a state the game would refuse, and
/// the change is journaled for undo. Reads show the saved state as it is and change nothing.
/// </summary>
public static class OfflineContent
{
    public sealed record Option(int Id, string Name);

    public sealed record WarzoneZone(int AreaId, string Name, IReadOnlyList<string> Elements, string Type, bool Regular, bool Active);

    public sealed record WarzoneView(int TierId, string TierName, IReadOnlyList<Option> Tiers, bool TierAvailable, int ZoneOverride,
        IReadOnlyList<WarzoneZone> Zones, int Fluctuation, int MaxFluctuation, int BaselineFluctuation, int Point, int ContributeScore, bool Joined);

    public sealed record PpcTier(int LevelType, int GradeType, int MinLevel, int MaxLevel, int WeekChallengeCount);

    public sealed record PpcView(int LevelType, IReadOnlyList<PpcTier> Tiers, int AttemptsUsed, int AttemptsLimit, int WeekChallengeCount,
        int TotalScore, int MaxScore, int CodexRecords, IReadOnlyList<Option> Bosses, int SelectedBoss, IReadOnlyList<Option> Weaknesses,
        int SelectedWeakness, string IntensiveLock, long IntensiveNeedScore, int IntensiveNeedGrade);

    public sealed record ForgeRecord(string Code, int StageId, long BestTimeMs, int BestPoint, int Clears, long LastClearUnix);

    public sealed record ContentView(WarzoneView Warzone, PpcView Ppc, IReadOnlyList<ForgeRecord> Forge);

    /// <summary>What a write did: documents changed, and the game's own message for it, if it gave one.</summary>
    public sealed record Result(int Changed, int Documents, string? Message);

    // ---------------- reading ----------------

    public static ContentView Read(long uid)
    {
        Player player = Player.TryFromPlayerId(uid) ?? throw new EditRejected("no-player", $"There is no player {uid}.");
        ArenaModule.ToolView arena = ArenaModule.ToolRead(player);
        HashSet<int> active = arena.ActiveZones.ToHashSet();
        WarzoneView warzone = new(arena.TierId, arena.TierName, arena.Tiers.Select(t => new Option(t.Id, t.Name)).ToList(),
            arena.TierAvailable, arena.ZoneOverride,
            arena.Zones.Select(z => new WarzoneZone(z.AreaId, z.Name, z.Elements, z.Type, z.Regular, active.Contains(z.AreaId))).ToList(),
            arena.Fluctuation, ArenaModule.MaxFluctuationLevel, ArenaModule.BaselineFluctuationLevel, arena.Point, arena.ContributeScore, arena.Joined);

        BossModule.ToolView boss = BossModule.ToolRead(player);
        PpcView ppc = new(boss.LevelType,
            boss.Tiers.Select(t => new PpcTier(t.LevelType, t.GradeType, t.MinLevel, t.MaxLevel, t.WeekChallengeCount)).ToList(),
            boss.AttemptsUsed, boss.AttemptsLimit, boss.WeekChallengeCount, boss.TotalScore, boss.MaxScore, boss.CodexRecords,
            boss.Bosses.Select(b => new Option(b.Id, b.Name)).ToList(), boss.SelectedBoss,
            boss.Weaknesses.Select(w => new Option(w.Id, w.Name)).ToList(), boss.SelectedWeakness,
            boss.IntensiveLock, boss.IntensiveNeedScore, boss.IntensiveNeedGrade);

        List<ForgeRecord> forge = (player.ArenaForgePbs ?? [])
            .Select(entry => new ForgeRecord(entry.Key,
                ArenaForgeModule.TryParseShareCode(entry.Key, out ArenaForgeSpec? spec, out _) && spec is not null ? spec.StageId : 0,
                entry.Value.BestTimeMs, entry.Value.BestPoint, entry.Value.Clears, entry.Value.LastClearUnix))
            .OrderBy(record => record.BestTimeMs)
            .ToList();
        return new ContentView(warzone, ppc, forge);
    }

    // ---------------- War Zone (/warzone) ----------------

    private static void RequireCompetitiveOverrideAllowed()
    {
        if (P2P.P2PBridge.IsRestrictedCompetitiveCommandBlocked)
            throw new EditRejected("p2p-restricted", "War Zone and Pain Cage overrides are disabled while Online (P2P) mode is active.");
    }

    public static void GuardRawPlayerUndo(BsonDocument? current, BsonDocument? target)
    {
        BsonValue currentSim = current?.GetValue("simulated_battlefield", BsonNull.Value) ?? BsonNull.Value;
        BsonValue targetSim = target?.GetValue("simulated_battlefield", BsonNull.Value) ?? BsonNull.Value;
        if (HasCompetitiveBattlefieldDiff(currentSim, targetSim))
            RequireCompetitiveOverrideAllowed();
    }

    public static void SanitizeRawPlayerWrite(BsonDocument? before, BsonDocument after)
    {
        BsonValue beforeSim = before?.GetValue("simulated_battlefield", BsonNull.Value) ?? BsonNull.Value;
        BsonValue afterSim = after.GetValue("simulated_battlefield", BsonNull.Value);
        bool arenaChanged = HasPrefixFieldDiff(beforeSim, afterSim, "arena_");
        bool bossChanged = HasPrefixFieldDiff(beforeSim, afterSim, "boss_");
        if (!arenaChanged && !bossChanged)
            return;

        RequireCompetitiveOverrideAllowed();
        if ((P2P.P2PBridge.IsEnabled && P2P.P2PBridge.IsLocalVerifiedGm) || !afterSim.IsBsonDocument)
            return;

        Player? beforePlayer = before is not null ? BsonSerializer.Deserialize<Player>(before) : null;
        Player afterPlayer = BsonSerializer.Deserialize<Player>(after);
        if (afterPlayer.SimulatedBattlefield is not { } afterState)
            return;

        SimulatedBattlefieldState? beforeState = beforePlayer?.SimulatedBattlefield;
        Player referencePlayer = beforePlayer ?? afterPlayer;
        if (arenaChanged)
            ArenaModule.MarkRawOfflineEdit(referencePlayer, beforeState, afterState);
        if (bossChanged)
            BossModule.MarkRawOfflineEdit(referencePlayer, beforeState, afterState);

        after["simulated_battlefield"] = afterState.ToBsonDocument();
    }

    private static bool HasCompetitiveBattlefieldDiff(BsonValue left, BsonValue right) =>
        HasPrefixFieldDiff(left, right, "arena_") || HasPrefixFieldDiff(left, right, "boss_");

    private static bool HasPrefixFieldDiff(BsonValue left, BsonValue right, string prefix)
    {
        if (left.Equals(right))
            return false;
        BsonDocument? leftDoc = left.IsBsonDocument ? left.AsBsonDocument : null;
        BsonDocument? rightDoc = right.IsBsonDocument ? right.AsBsonDocument : null;
        if (leftDoc is null && rightDoc is null)
            return true;
        IEnumerable<string> keys = (leftDoc?.Names ?? [])
            .Concat(rightDoc?.Names ?? [])
            .Where(name => name.StartsWith(prefix, StringComparison.Ordinal))
            .Distinct();
        foreach (string key in keys)
        {
            BsonValue lv = leftDoc?.GetValue(key, BsonNull.Value) ?? BsonNull.Value;
            BsonValue rv = rightDoc?.GetValue(key, BsonNull.Value) ?? BsonNull.Value;
            if (!lv.Equals(rv))
                return true;
        }
        return false;
    }

    public static Result SetWarzoneTier(long uid, int tierId) => Step(uid, $"player {uid}: War Zone tier {tierId}", false, session =>
    {
        RequireCompetitiveOverrideAllowed();
        if (!ArenaModule.ToolRead(session.player).Tiers.Any(t => t.Id == tierId))
            throw new EditRejected("bad-mode-tier", $"War Zone tier {tierId} is not available at this Commandant level.");
        ArenaModule.SetTierFromCommand(session, tierId.ToString());
    });

    public static Result SetWarzoneZone(long uid, int areaId) => Step(uid, $"player {uid}: War Zone zone " + (areaId == 0 ? "auto" : areaId.ToString()), false, session =>
    {
        RequireCompetitiveOverrideAllowed();
        ArenaModule.ToolView view = ArenaModule.ToolRead(session.player);
        if (!view.TierAvailable)
            throw new EditRejected("no-mode-tier", "Choose a War Zone tier first.");
        if (areaId != 0 && !view.Zones.Any(z => z.AreaId == areaId))
            throw new EditRejected("bad-wz-zone", $"Zone {areaId} is not available for the current tier.");
        ArenaModule.SetZoneFromCommand(session, areaId);
    });

    public static Result SetWarzoneFluctuation(long uid, int level) => Step(uid, $"player {uid}: War Zone fluctuation {level}", false, session =>
    {
        RequireCompetitiveOverrideAllowed();
        if (level < 0 || level > ArenaModule.MaxFluctuationLevel)
            throw new EditRejected("bad-number", $"The fluctuation level is 0 (off) or 1-{ArenaModule.MaxFluctuationLevel}.");
        ArenaModule.SetFluctuationFromCommand(session, level);
    });

    public static Result ResetWarzone(long uid) => Step(uid, $"player {uid}: War Zone reset", false, session =>
    {
        RequireCompetitiveOverrideAllowed();
        ArenaModule.ResetFromCommand(session);
    });

    // ---------------- Phantom Pain Cage (/ppc) ----------------

    public static Result SetPpcTier(long uid, int levelType) => Step(uid, $"player {uid}: Pain Cage tier {levelType}", true, session =>
    {
        RequireCompetitiveOverrideAllowed();
        if (!BossModule.GetTierTypesForCommand(session).Contains(levelType))
            throw new EditRejected("bad-mode-tier", $"Pain Cage tier {levelType} is not available at this Commandant level.");
        BossModule.SetTierFromCommand(session, levelType);
    });

    public static Result SetPpcAttempts(long uid, int attempts) => Step(uid, $"player {uid}: Pain Cage attempts used {attempts}", true, session =>
    {
        RequireCompetitiveOverrideAllowed();
        BossModule.ToolView view = BossModule.ToolRead(session.player);
        if (view.LevelType <= 0)
            throw new EditRejected("no-mode-tier", "Choose a Pain Cage tier first.");
        if (attempts < 0 || attempts > view.WeekChallengeCount)
            throw new EditRejected("bad-number", $"Attempts used are 0-{view.WeekChallengeCount} for this tier.");
        BossModule.SetChallengeAttemptsFromCommand(session, attempts);
    });

    public static Result ResetPpcCodex(long uid) => Step(uid, $"player {uid}: Pain Cage codex scores reset", true, session =>
    {
        RequireCompetitiveOverrideAllowed();
        BossModule.ResetCodexScoresFromCommand(session);
    });

    public static Result SetPpcIntensiveBoss(long uid, int sectionId) => Step(uid, $"player {uid}: Intensive Battle boss {sectionId}", true, session =>
    {
        RequireCompetitiveOverrideAllowed();
        if (!BossModule.ToolRead(session.player).Bosses.Any(b => b.Id == sectionId))
            throw new EditRejected("bad-ppc-boss", $"Section {sectionId} is not an Intensive Battle boss this week.");
        BossModule.SetIntensiveBossFromCommand(session, sectionId.ToString());
    });

    public static Result SetPpcIntensiveWeakness(long uid, int groupId) => Step(uid, $"player {uid}: Intensive Battle weakness {groupId}", true, session =>
    {
        RequireCompetitiveOverrideAllowed();
        if (!BossModule.ToolRead(session.player).Weaknesses.Any(w => w.Id == groupId))
            throw new EditRejected("bad-ppc-weakness", $"Weakness group {groupId} is not usable.");
        BossModule.SetIntensiveWeaknessFromCommand(session, groupId);
    });

    public static Result ResetPpcIntensive(long uid) => Step(uid, $"player {uid}: Intensive Battle back to the weekly default", true, session =>
    {
        RequireCompetitiveOverrideAllowed();
        BossModule.ResetIntensiveFromCommand(session);
    });

    // ---------------- Arena Forge personal bests ----------------

    /// <summary>Removes one Arena Forge personal best, or all of them when <paramref name="code"/> is null.</summary>
    public static Result RemoveForgeRecord(long uid, string? code) => Step(uid,
        $"player {uid}: Arena Forge " + (code is null ? "personal bests cleared" : "personal best removed"), false, session =>
    {
        Dictionary<string, ArenaForgePbRecord> pbs = session.player.ArenaForgePbs ??= [];
        if (code is null)
        {
            if (pbs.Count == 0)
                throw new EditRejected("forge-missing", "There are no personal bests.");
            pbs.Clear();
        }
        else if (!pbs.Remove(code))
            throw new EditRejected("forge-missing", "That personal best was not found.");
        session.player.SaveChecked();
    });

    // ---------------- running a step ----------------

    /// <summary>
    /// Runs a command step on the saved data. The commands report what they did by throwing a message; each input is
    /// checked here first against the same lists the command uses, so the message is the game's report, not a refusal.
    /// <paramref name="stages"/> is retained for command descriptions; the session runner journals the stage record
    /// exactly once when it exists.
    /// </summary>
    private static Result Step(long uid, string note, bool stages, Action<Session> step)
    {
        string? message = null;
        OfflinePlayerBuild.Outcome? outcome = null;
        void Run() => outcome = OfflinePlayerBuild.Run(uid, note, session =>
        {
            try
            {
                step(session);
            }
            catch (CommandMessageCallbackException ex)
            {
                message = ex.Message;
            }
            return 1;
        });

        Run();
        int documents = outcome!.Documents;
        return new Result(documents > 0 ? 1 : 0, documents, message);
    }
}
