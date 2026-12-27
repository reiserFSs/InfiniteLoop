using System.Globalization;
using AscNet.Common.Util;
using AscNet.Table.V2.client.loading;
using AscNet.Table.V2.share.archive;
using MessagePack;

namespace AscNet.GameServer.Handlers;

[MessagePackObject(true)]
public sealed class NotifyArchiveCgs
{
    public List<uint> UnlockCgs { get; set; } = new();
}

public static partial class ArchiveCgModule
{
    private sealed record Cg(int Id, int GroupId, int Condition, DateTimeOffset? UnlockTime, long UnlockTimeUnix, bool IsTimeDependent);

    private static readonly Lazy<Dictionary<int, Cg>> Catalog = new(() =>
    {
        IReadOnlyDictionary<int, AscNet.Table.V2.share.condition.ConditionTable> condRows =
            TableReaderV2.GetOrBuildIndex<AscNet.Table.V2.share.condition.ConditionTable, int>("Id", static r => r.Id);
        bool CondUsesTime(int id, int depth)
        {
            if (id <= 0 || depth > 16 || !condRows.TryGetValue(id, out var row)) return false;
            if (row.Type == 23001) return true;
            if (!string.IsNullOrWhiteSpace(row.Formula)) return true; // conservatively treat formula CGs as time-checkable
            return false;
        }
        return TableReaderV2.Parse<CGDetailTable>().ToDictionary(row => row.Id, row =>
        {
            DateTimeOffset? unlockTime = string.IsNullOrWhiteSpace(row.UnLockTime) || row.UnLockTime == "0" ? null :
                DateTimeOffset.Parse(row.UnLockTime, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
            int cond = row.Condition ?? 0;
            bool timeDep = unlockTime is not null || CondUsesTime(cond, 0);
            return new Cg(row.Id, row.GroupId, cond, unlockTime, unlockTime?.ToUnixTimeSeconds() ?? 0, timeDep);
        });
    });
    private static readonly Lazy<Cg[]> CatalogArray = new(() => Catalog.Value.Values.ToArray());
    private static readonly Lazy<Cg[]> TimeDependentCatalogArray = new(() => CatalogArray.Value.Where(cg => cg.IsTimeDependent).ToArray());
    private static readonly Lazy<HashSet<int>> BlockedGroups = new(() =>
        TableReaderV2.Parse<CustomLoadingTable>().SelectMany(row => row.BlockGroup).ToHashSet());

    private static bool Earned(Session session, Cg cg, DateTimeOffset now, long nowUnix) =>
        (cg.Condition == 0 && cg.UnlockTime is null)
        || (cg.UnlockTime is not null && nowUnix >= cg.UnlockTimeUnix)
        || (cg.Condition > 0 && ConditionSatisfied(session, cg.Condition, now));

    private static bool Earned(Session session, Cg cg, DateTimeOffset now) =>
        Earned(session, cg, now, now.ToUnixTimeSeconds());

    public static HashSet<int> GetUnlockedCgs(Session session, DateTimeOffset now)
    {
        HashSet<int> unlocked = new(session.player.ArchiveUnlockedCgs);
        long nowUnix = now.ToUnixTimeSeconds();
        Cg[] catalog = CatalogArray.Value;
        for (int i = 0; i < catalog.Length; i++)
        {
            Cg cg = catalog[i];
            if (!unlocked.Contains(cg.Id) && Earned(session, cg, now, nowUnix))
                unlocked.Add(cg.Id);
        }
        return unlocked;
    }

    public static int GetSelectionError(Session session, int cgId, DateTimeOffset now)
    {
        if (!Catalog.Value.TryGetValue(cgId, out Cg? cg) || BlockedGroups.Value.Contains(cg.GroupId))
            return 20065003; // ArchiveInvalidId
        return session.player.ArchiveUnlockedCgs.Contains(cgId) || Earned(session, cg, now)
            ? 0 : 20065004; // ArchiveConditionNotFit
    }

    private static ulong Mix64(ulong acc, ulong v) =>
        acc ^ (v + 0x9E3779B97F4A7C15UL + (acc << 6) + (acc >> 2));

    private static (ulong H1, ulong H2) ComputeCgFingerprint(Session session, HashSet<int> unlocked)
    {
        ulong h1 = 0xCBF29CE484222325UL;
        ulong h2 = 0x84222325CBF29CE4UL;
        h1 = Mix64(h1, (ulong)unlocked.Count);
        if (unlocked.Count > 0)
        {
            ulong uSum = 0, uXor = 0;
            foreach (int id in unlocked)
            {
                ulong v = (ulong)(uint)id * 0x94D049BB133111EBUL;
                uSum += v;
                uXor ^= v;
            }
            h1 = Mix64(h1, uSum);
            h2 = Mix64(h2, uXor);
        }

        // Stages passed (10105), including in-session BigWorld stage clears.
        var stages = session.stage.Stages;
        h2 = Mix64(h2, ((ulong)(uint)session.BigWorldStagePassVersion << 32) | (uint)stages.Count);
        if (stages.Count > 0)
        {
            ulong sSum = 0, sXor = 0;
            foreach (var sd in stages.Values)
            {
                if (!sd.Passed) continue;
                ulong v = (ulong)sd.StageId * 0xBF58476D1CE4E5B9UL;
                sSum += v;
                sXor ^= v;
            }
            h1 = Mix64(h1, sSum);
            h2 = Mix64(h2, sXor);
        }

        // Fashions (11104) & WeaponFashions (11114)
        var fashions = session.character.Fashions;
        h1 = Mix64(h1, (ulong)fashions.Count);
        for (int i = 0; i < fashions.Count; i++)
            h1 = Mix64(h1, (ulong)fashions[i].Id);

        var wf = session.character.WeaponFashions;
        h2 = Mix64(h2, (ulong)wf.Count);
        for (int i = 0; i < wf.Count; i++)
            h2 = Mix64(h2, ((ulong)(uint)wf[i].Id << 1) | (wf[i].ExpireTime <= 0 ? 1UL : 0UL));

        // Theatre 1..6 + Bianca + TRPG
        var player = session.player;
        var t1 = player.Theatre?.Data;
        if (t1 is not null)
        {
            h1 = Mix64(h1, ((ulong)(uint)t1.PassChapterId.Count << 32) | ((ulong)(uint)t1.EndingRecord.Count << 16) | (uint)t1.Decorations.Count);
            h2 = Mix64(h2, (ulong)t1.PassEventRecord.Count);
            for (int i = 0; i < t1.PassChapterId.Count; i++) h1 = Mix64(h1, (ulong)(uint)t1.PassChapterId[i]);
            for (int i = 0; i < t1.EndingRecord.Count; i++) h2 = Mix64(h2, (ulong)(uint)t1.EndingRecord[i]);
            for (int i = 0; i < t1.Decorations.Count; i++) h1 = Mix64(h1, (ulong)(uint)t1.Decorations[i]);
            if (t1.PassEventRecord.Count > 0)
            {
                ulong peSum = 0, peXor = 0;
                foreach (var kv in t1.PassEventRecord)
                {
                    foreach (var step in kv.Value)
                    {
                        if (!step.Value) continue;
                        ulong v = (((ulong)(uint)kv.Key << 32) | (uint)step.Key) * 0xBF58476D1CE4E5B9UL;
                        peSum += v;
                        peXor ^= v;
                    }
                }
                h1 = Mix64(h1, peSum);
                h2 = Mix64(h2, peXor);
            }
        }
        var biancaRecords = player.BiancaTheatre?.Data?.TeamRecords;
        if (biancaRecords is { Count: > 0 })
        {
            h1 = Mix64(h1, (ulong)biancaRecords.Count);
            for (int i = 0; i < biancaRecords.Count; i++)
            {
                var er = biancaRecords[i].EndRecords;
                for (int j = 0; j < er.Count; j++) h2 = Mix64(h2, (ulong)(uint)er[j]);
            }
        }
        var t3Endings = player.Theatre3?.Data?.EndingRecord;
        if (t3Endings is { Count: > 0 })
        {
            h2 = Mix64(h2, (ulong)t3Endings.Count);
            for (int i = 0; i < t3Endings.Count; i++) h1 = Mix64(h1, (ulong)(uint)t3Endings[i]);
        }
        var t4Endings = player.Theatre4?.Data?.Endings;
        if (t4Endings is { Count: > 0 })
        {
            ulong eSum = 0;
            foreach (var kv in t4Endings) eSum += ((ulong)(uint)kv.Key << 32 | (uint)kv.Value) * 0x94D049BB133111EBUL;
            h1 = Mix64(h1, eSum);
        }
        var t5Stories = player.Theatre5?.Data?.PveStoryLines;
        if (t5Stories is { Count: > 0 })
        {
            ulong sSum = 0;
            foreach (var kv in t5Stories)
            {
                var fc = kv.Value.FinishContents;
                sSum += (ulong)(uint)kv.Key * 17UL + (ulong)fc.Count;
                for (int i = 0; i < fc.Count; i++) sSum ^= (ulong)(uint)fc[i] * 0xBF58476D1CE4E5B9UL;
            }
            h2 = Mix64(h2, sSum);
        }
        var t6Stages = player.Theatre6?.PassStageRecords;
        if (t6Stages is { Count: > 0 })
        {
            ulong sSum = 0;
            foreach (var kv in t6Stages) sSum += ((ulong)(uint)kv.Key << 32 | (uint)kv.Value) * 0xBF58476D1CE4E5B9UL;
            h1 = Mix64(h1, sSum);
        }
        var trpgTargets = player.Trpg?.Targets;
        if (trpgTargets is { Count: > 0 })
        {
            h2 = Mix64(h2, (ulong)trpgTargets.Count);
            for (int i = 0; i < trpgTargets.Count; i++) h2 = Mix64(h2, (ulong)(uint)trpgTargets[i]);
        }
        var trpgMazeCards = player.TrpgMaze?.FinishedCards;
        if (trpgMazeCards is { Count: > 0 })
        {
            h1 = Mix64(h1, (ulong)trpgMazeCards.Count);
            for (int i = 0; i < trpgMazeCards.Count; i++) h1 = Mix64(h1, (ulong)(uint)trpgMazeCards[i]);
        }
        return (h1, h2);
    }

    public static void Reconcile(Session session, bool notify)
    {
        if (session.player is null || session.stage is null || session.character is null || session.inventory is null)
            return;

        lock (Session.GetPlayerOperationLock(session.player.PlayerData.Id))
        {
            HashSet<int> previous = session.player.ArchiveUnlockedCgs;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            long nowUnix = now.ToUnixTimeSeconds();
            (ulong fp1, ulong fp2) = ComputeCgFingerprint(session, previous);

            Cg[] scanList;
            if (session.ArchiveCgFingerprintValid
                && session.ArchiveCgFingerprint1 == fp1
                && session.ArchiveCgFingerprint2 == fp2
                && Game.ActivityScheduleService.TestEntries.Count == 0)
            {
                if (nowUnix == session.ArchiveCgFingerprintNowUnix)
                    return;
                scanList = TimeDependentCatalogArray.Value;
            }
            else
            {
                scanList = CatalogArray.Value;
            }

            HashSet<int>? unlocked = null;
            List<uint>? added = null;
            for (int i = 0; i < scanList.Length; i++)
            {
                Cg cg = scanList[i];
                if (previous.Contains(cg.Id) || !Earned(session, cg, now, nowUnix))
                    continue;
                (unlocked ??= new(previous)).Add(cg.Id);
                (added ??= new()).Add(checked((uint)cg.Id));
            }
            if (unlocked is null)
            {
                session.ArchiveCgFingerprint1 = fp1;
                session.ArchiveCgFingerprint2 = fp2;
                session.ArchiveCgFingerprintNowUnix = nowUnix;
                session.ArchiveCgFingerprintValid = true;
                return;
            }

            session.player.ArchiveUnlockedCgs = unlocked;
            try
            {
                session.player.SaveChecked();
            }
            catch
            {
                session.player.ArchiveUnlockedCgs = previous;
                throw;
            }
            (ulong newFp1, ulong newFp2) = ComputeCgFingerprint(session, unlocked);
            session.ArchiveCgFingerprint1 = newFp1;
            session.ArchiveCgFingerprint2 = newFp2;
            session.ArchiveCgFingerprintNowUnix = nowUnix;
            session.ArchiveCgFingerprintValid = true;
            if (notify)
                session.SendPush(new NotifyArchiveCgs { UnlockCgs = added! });
        }
    }
}
