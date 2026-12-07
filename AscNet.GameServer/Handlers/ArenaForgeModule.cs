using System.Globalization;
using System.Runtime.CompilerServices;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.Table.V2.share.fuben.reform;
using AscNet.Table.V2.share.fuben.simulatetrain;
using Newtonsoft.Json;

namespace AscNet.GameServer.Handlers;

public sealed record ArenaForgeEnemy(int NpcId, int Level, int Hp, int Count = 1);

public sealed record ArenaForgeWave(IReadOnlyList<ArenaForgeEnemy> Enemies);

public sealed record ArenaForgeSpec(int StageId, int AtkLevel, int HpLevel, IReadOnlyList<ArenaForgeWave> Waves);

/// <summary>
/// Arena Forge: AscNet policy (missing-retail custom encounter sandbox, not recovered retail behavior).
/// Composes multi-wave / multi-boss encounters on the authoritative Reform Balance stages
/// (ReformStage.tsv 30162552..30162562) using authoritative SimulateTrainAtk.tsv / SimulateTrainHp.tsv
/// buff tables and the stage behavior tree's ReformBalanceEnemyWave1..3 StageParams contract.
/// </summary>
public static class ArenaForgeModule
{
    public const int MinStageId = 30162552;
    public const int MaxStageId = 30162562;
    public const int MinBuffLevel = 0;
    public const int MaxBuffLevel = 6;
    public const int MaxWaves = 3;
    public const int MaxEnemiesPerWave = 8;
    public const int MinEnemyLevel = 1;
    public const int MaxEnemyLevel = 2000;
    public const int MinEnemyHp = 1;
    public const int MaxEnemyHp = 500_000_000;

    private const string CodePrefix = "AF1";
    private const string WaveParamKey = "ReformBalanceEnemyWave";
    private const long FrameDurationMs = 50L; // 20 fps fight simulation

    private static readonly Lazy<HashSet<int>> ValidStageIds = new(() =>
        TableReaderV2.Parse<ReformStageTable>()
            .Select(row => row.Id)
            .Where(id => id is >= MinStageId and <= MaxStageId)
            .ToHashSet());

    private static readonly Lazy<Dictionary<int, SimulateTrainAtkTable>> AttackLevels = new(() =>
        TableReaderV2.Parse<SimulateTrainAtkTable>().ToDictionary(row => row.AtkLevel));

    private static readonly Lazy<Dictionary<int, SimulateTrainHpTable>> HealthLevels = new(() =>
        TableReaderV2.Parse<SimulateTrainHpTable>().ToDictionary(row => row.HpLevel));

    private static readonly ConditionalWeakTable<Session, ArenaForgeSpec> ArmedSpecs = new();

    public static void Arm(Session session, ArenaForgeSpec spec)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(spec);
        ArmedSpecs.AddOrUpdate(session, spec);
    }

    public static bool Disarm(Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return ArmedSpecs.Remove(session);
    }

    public static ArenaForgeSpec? GetArmed(Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return ArmedSpecs.TryGetValue(session, out ArenaForgeSpec? spec) ? spec : null;
    }

    public static bool TryParseShareCode(string? raw, out ArenaForgeSpec? spec, out string error)
    {
        spec = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Share code is empty.";
            return false;
        }

        string trimmed = raw.Trim();
        string[] parts = trimmed.Split(':');
        if (parts.Length != 5)
        {
            error = "Invalid share code format. Expected AF1:<stageId>:a<0-6>:h<0-6>:w1=<npc>@<lv>x<hp>[*<cnt>],...";
            return false;
        }

        if (!parts[0].Equals(CodePrefix, StringComparison.OrdinalIgnoreCase))
        {
            error = $"Unsupported share code prefix '{parts[0]}' (expected '{CodePrefix}').";
            return false;
        }

        if (!TryParseUnsignedInt(parts[1], out int stageId)
            || stageId < MinStageId
            || stageId > MaxStageId
            || !ValidStageIds.Value.Contains(stageId))
        {
            error = $"StageId must be a valid Reform Balance stage in {MinStageId}..{MaxStageId}.";
            return false;
        }

        if (!TryParsePrefixedRange(parts[2], 'a', MinBuffLevel, MaxBuffLevel, out int atkLevel))
        {
            error = $"ATK level must be a{MinBuffLevel}..a{MaxBuffLevel}.";
            return false;
        }

        if (!TryParsePrefixedRange(parts[3], 'h', MinBuffLevel, MaxBuffLevel, out int hpLevel))
        {
            error = $"HP level must be h{MinBuffLevel}..h{MaxBuffLevel}.";
            return false;
        }

        string[] waveTokens = parts[4].Split(';');
        if (waveTokens.Length < 1 || waveTokens.Length > MaxWaves)
        {
            error = $"Encounter must define 1..{MaxWaves} waves.";
            return false;
        }

        List<ArenaForgeWave> waves = new(waveTokens.Length);
        for (int i = 0; i < waveTokens.Length; i++)
        {
            string expectedPrefix = $"w{i + 1}=";
            string waveToken = waveTokens[i];
            if (!waveToken.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
            {
                error = $"Wave {i + 1} must start with '{expectedPrefix}'.";
                return false;
            }

            string enemyListRaw = waveToken[expectedPrefix.Length..];
            if (string.IsNullOrEmpty(enemyListRaw))
            {
                error = $"Wave {i + 1} cannot be empty.";
                return false;
            }

            string[] enemyTokens = enemyListRaw.Split(',');
            List<ArenaForgeEnemy> enemies = new(enemyTokens.Length);
            int totalCount = 0;
            foreach (string enemyToken in enemyTokens)
            {
                if (!TryParseEnemy(enemyToken, out ArenaForgeEnemy? enemy, out string enemyError))
                {
                    error = $"Wave {i + 1}: {enemyError}";
                    return false;
                }

                totalCount += enemy!.Count;
                if (totalCount > MaxEnemiesPerWave)
                {
                    error = $"Wave {i + 1} exceeds the maximum of {MaxEnemiesPerWave} total enemies.";
                    return false;
                }

                enemies.Add(enemy);
            }

            if (totalCount < 1)
            {
                error = $"Wave {i + 1} must contain at least 1 enemy.";
                return false;
            }

            waves.Add(new ArenaForgeWave(enemies));
        }

        spec = new ArenaForgeSpec(stageId, atkLevel, hpLevel, waves);
        error = string.Empty;
        return true;
    }

    public static string FormatShareCode(ArenaForgeSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        string waves = string.Join(';', spec.Waves.Select((wave, index) =>
            $"w{index + 1}=" + string.Join(',', wave.Enemies.Select(enemy =>
                enemy.Count == 1
                    ? $"{enemy.NpcId}@{enemy.Level}x{enemy.Hp}"
                    : $"{enemy.NpcId}@{enemy.Level}x{enemy.Hp}*{enemy.Count}"))));
        return $"{CodePrefix}:{spec.StageId}:a{spec.AtkLevel}:h{spec.HpLevel}:{waves}";
    }

    public static bool TryApplyPreFight(
        Session session,
        PreFightRequest.PreFightRequestPreFightData data,
        PreFightResponse.PreFightResponseFightData fightData) =>
        TryApplyPreFight(session, data, fightData, out _);

    internal static bool TryApplyPreFight(
        Session session,
        PreFightRequest.PreFightRequestPreFightData data,
        PreFightResponse.PreFightResponseFightData fightData,
        out ArenaForgeSpec? appliedSpec)
    {
        appliedSpec = null;
        ArenaForgeSpec? spec = GetArmed(session);
        if (spec is null || data.StageId != (uint)spec.StageId)
            return false;

        Dictionary<string, dynamic> stageParams = new();
        for (int waveIndex = 0; waveIndex < MaxWaves; waveIndex++)
        {
            string key = WaveParamKey + (waveIndex + 1);
            if (waveIndex < spec.Waves.Count)
            {
                IEnumerable<int> flat = spec.Waves[waveIndex].Enemies
                    .SelectMany(enemy => Enumerable.Repeat(new[] { enemy.NpcId, enemy.Level, enemy.Hp }, enemy.Count))
                    .SelectMany(slot => slot);
                stageParams[key] = JsonConvert.SerializeObject(flat);
            }
            else
            {
                stageParams[key] = "[]";
            }
        }

        List<int> bufferIds = [];
        if (spec.AtkLevel > 0
            && AttackLevels.Value.TryGetValue(spec.AtkLevel, out SimulateTrainAtkTable? attackRow)
            && attackRow.AtkBuffId > 0)
        {
            bufferIds.Add(attackRow.AtkBuffId);
        }
        if (spec.HpLevel > 0
            && HealthLevels.Value.TryGetValue(spec.HpLevel, out SimulateTrainHpTable? healthRow)
            && healthRow.HpBuffId > 0)
        {
            bufferIds.Add(healthRow.HpBuffId);
        }

        List<dynamic> npcGroups = new(spec.Waves.Count);
        foreach (ArenaForgeWave wave in spec.Waves)
        {
            npcGroups.Add(new
            {
                NpcList = wave.Enemies
                    .SelectMany(enemy => Enumerable.Range(0, enemy.Count).Select(_ => (object)new
                    {
                        NpcId = enemy.NpcId,
                        Level = enemy.Level,
                        BufferIds = bufferIds.ToList(),
                        MagicInfos = new List<object>(),
                        AttrTable = new Dictionary<int, object>()
                    })).ToList()
            });
        }

        fightData.StageParams = stageParams;
        fightData.NpcGroupList = npcGroups;
        fightData.Restartable = true;
        fightData.EventIds ??= [];
        appliedSpec = spec;
        return true;
    }

    public static ArenaResult? RecordSettle(Session session, ArenaForgeSpec spec, FightSettleResult result)
    {
        if (!result.IsWin || result.IsForceExit)
            return null;

        long activeFrames = Math.Max(0, result.SettleFrame - result.StartFrame - result.PauseFrame);
        long elapsedMs = activeFrames * FrameDurationMs;
        int fightTime = checked((int)Math.Min(int.MaxValue, elapsedMs / 1000));
        int wavesCleared = spec.Waves.Count;
        int killEnemy = result.DeathTotalEnemy > 0
            ? checked((int)Math.Min(int.MaxValue, result.DeathTotalEnemy))
            : spec.Waves.Sum(w => w.Enemies.Sum(e => e.Count));
        int enemyHurt = checked((int)Math.Min(int.MaxValue, Math.Max(0, result.TotalDamage)));
        int myHpLeft = ComputeTeamHpPercent(result);

        // AscNet Arena Forge scoring policy (synthetic War Zone settlement breakdown, not retail parity).
        int enemyPoint = enemyHurt > 0 ? Math.Clamp(enemyHurt / 100, 1_000, 500_000) : killEnemy * 10_000;
        int npcGroupPoint = wavesCleared * 25_000;
        int myHpPoint = myHpLeft * 100;
        int timePoint = Math.Max(0, 100_000 - (int)Math.Min(100_000, elapsedMs / 5));
        int point = enemyPoint + npcGroupPoint + myHpPoint + timePoint;

        string canonicalCode = FormatShareCode(spec);
        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        session.player.ArenaForgePbs ??= [];
        bool isNewPb;
        long? previousBestMs = null;
        int oldBestPoint = 0;
        if (session.player.ArenaForgePbs.TryGetValue(canonicalCode, out ArenaForgePbRecord? record))
        {
            previousBestMs = record.BestTimeMs;
            oldBestPoint = record.BestPoint;
            isNewPb = elapsedMs < record.BestTimeMs;
            if (isNewPb)
                record.BestTimeMs = elapsedMs;
            if (point > record.BestPoint)
                record.BestPoint = point;
            record.Clears++;
            record.LastClearUnix = nowUnix;
        }
        else
        {
            isNewPb = true;
            record = new ArenaForgePbRecord
            {
                BestTimeMs = elapsedMs,
                BestPoint = point,
                Clears = 1,
                LastClearUnix = nowUnix
            };
            session.player.ArenaForgePbs[canonicalCode] = record;
        }

        session.player.Save();

        string timeText = FormatDuration(elapsedMs);
        string pbStatus = isNewPb
            ? previousBestMs is long prev
                ? $"NEW PB! (-{FormatDuration(prev - elapsedMs)} vs {FormatDuration(prev)})"
                : "NEW PB!"
            : $"PB: {FormatDuration(record.BestTimeMs)}";
        string message = $"[Arena Forge] Clear: {timeText} | Score: {point:N0} | {pbStatus} | Clears: {record.Clears} | {canonicalCode}";
        session.SendPush(ChatModule.BuildCommandFeedback(
            ChatChannelType.System,
            message,
            FreeNotice.RegionOf(session.player)));

        return new ArenaResult
        {
            FightTime = fightTime,
            TimeLeft = 0,
            KillEnemy = killEnemy,
            TimePoint = timePoint,
            Point = point,
            OldPoint = oldBestPoint,
            EnemyHurt = enemyHurt,
            EnemyPoint = enemyPoint,
            MyHpLeft = myHpLeft,
            MyHpPoint = myHpPoint,
            NpcGroup = wavesCleared,
            NpcGroupPoint = npcGroupPoint,
            OldArenaMaxPoint = oldBestPoint,
            ArenaMaxPoint = record.BestPoint
        };
    }

    private static int ComputeTeamHpPercent(FightSettleResult result)
    {
        if (result.NpcHpInfo is null || result.NpcHpInfo.Count == 0)
            return 100;

        List<double> ratios = [];
        foreach (NpcHp npc in result.NpcHpInfo.Values)
        {
            if (npc.Type != 1 || npc.AttrTable is not IDictionary<int, dynamic> attrs || !attrs.TryGetValue(1, out dynamic? hpAttr))
                continue;
            double max = ReadDynamicNumber(hpAttr, "MaxValue");
            if (max > 0)
                ratios.Add(Math.Clamp(ReadDynamicNumber(hpAttr, "Value") * 100.0 / max, 0.0, 100.0));
        }
        return ratios.Count == 0 ? 100 : (int)Math.Round(ratios.Average());
    }

    private static double ReadDynamicNumber(object? value, string key)
    {
        object? raw = value switch
        {
            IDictionary<object, object> dict => dict.FirstOrDefault(kv => string.Equals(Convert.ToString(kv.Key), key, StringComparison.Ordinal)).Value,
            IDictionary<string, object> dict => dict.TryGetValue(key, out object? v) ? v : null,
            Newtonsoft.Json.Linq.JObject json => json[key],
            _ => null
        };
        return raw is null ? 0.0 : Convert.ToDouble(raw, CultureInfo.InvariantCulture);
    }

    internal static string FormatDuration(long ms)
    {
        if (ms < 60_000)
            return $"{ms / 1000.0:0.00}s";
        long minutes = ms / 60_000;
        double seconds = (ms % 60_000) / 1000.0;
        return $"{minutes}m {seconds:00.00}s";
    }

    private static bool TryParsePrefixedRange(string token, char prefix, int min, int max, out int value)
    {
        value = 0;
        if (token.Length < 2 || char.ToLowerInvariant(token[0]) != prefix)
            return false;
        return TryParseUnsignedInt(token[1..], out value) && value >= min && value <= max;
    }

    private static bool TryParseEnemy(string token, out ArenaForgeEnemy? enemy, out string error)
    {
        enemy = null;
        int atIndex = token.IndexOf('@');
        if (atIndex <= 0 || atIndex == token.Length - 1)
        {
            error = $"invalid enemy entry '{token}' (expected <npc>@<lv>x<hp>[*<cnt>]).";
            return false;
        }

        string npcPart = token[..atIndex];
        string statsPart = token[(atIndex + 1)..];
        int xIndex = statsPart.IndexOfAny(['x', 'X']);
        if (xIndex <= 0 || xIndex == statsPart.Length - 1)
        {
            error = $"invalid enemy stats '{token}' (expected <npc>@<lv>x<hp>[*<cnt>]).";
            return false;
        }

        string levelPart = statsPart[..xIndex];
        string hpAndCountPart = statsPart[(xIndex + 1)..];
        string hpPart;
        int count = 1;
        int starIndex = hpAndCountPart.IndexOf('*');
        if (starIndex >= 0)
        {
            hpPart = hpAndCountPart[..starIndex];
            string countPart = hpAndCountPart[(starIndex + 1)..];
            if (!TryParseUnsignedInt(countPart, out count) || count < 1 || count > MaxEnemiesPerWave)
            {
                error = $"enemy count must be 1..{MaxEnemiesPerWave} in '{token}'.";
                return false;
            }
        }
        else
        {
            hpPart = hpAndCountPart;
        }

        if (!TryParseUnsignedInt(npcPart, out int npcId) || npcId <= 0)
        {
            error = $"NpcId must be a positive integer in '{token}'.";
            return false;
        }

        if (!TryParseUnsignedInt(levelPart, out int level) || level < MinEnemyLevel || level > MaxEnemyLevel)
        {
            error = $"Level must be {MinEnemyLevel}..{MaxEnemyLevel} in '{token}'.";
            return false;
        }

        if (!TryParseUnsignedInt(hpPart, out int hp) || hp < MinEnemyHp || hp > MaxEnemyHp)
        {
            error = $"HP must be {MinEnemyHp}..{MaxEnemyHp} in '{token}'.";
            return false;
        }

        enemy = new ArenaForgeEnemy(npcId, level, hp, count);
        error = string.Empty;
        return true;
    }

    private static bool TryParseUnsignedInt(string text, out int value) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
}
