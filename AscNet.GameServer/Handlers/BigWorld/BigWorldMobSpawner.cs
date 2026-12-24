using System.Runtime.CompilerServices;
using AscNet.Common.Util;
using AscNet.Table.V2.share.statussyncfight.level.sceneconfig;
using Newtonsoft.Json.Linq;

namespace AscNet.GameServer.Handlers.BigWorld
{
    // Server-side XTableMobSpawnerComp runtime for 7.0 ControlMobSpawner (3009).
    // Loads authoritative wave definitions from LevelMobSpawner.tsv (imported from en-7.0 ConfigGroup_*)
    // and replicates wave mobs via BigWorldActors.SpawnDynamicNpc + BigWorldModule.BuildMobSpawnerNpcReplicate.
    internal static class BigWorldMobSpawner
    {
        private const int OpActivate = 0, OpPause = 1, OpResume = 2, OpLimitedReset = 3, OpReset = 4, OpComplete = 5, OpFail = 6;
        internal const int StateInactive = 1, StateActive = 2, StatePaused = 3, StateCompleted = 4, StateFailed = 5;
        internal const int WaveDisable = 0, WaveRunning = 1, WaveFinish = 2;

        internal sealed record MobWave(int MobCount, int[] Kinds, int AttribId, int Camp, int[] Buffs, (double X, double Y, double Z, double Yaw)[] Spots);
        internal sealed record SpawnerConfig(bool IsLoop, int DecisionClusterId, MobWave[] Waves);

        private sealed class SpawnerRuntime
        {
            public required SpawnerConfig Config;
            public int LevelId;
            public int PlaceId;
            public bool Active;
            public int State = StateInactive;
            public int WaveIndex;
            public readonly Dictionary<int, int> WaveStates = [];
            public readonly HashSet<int> AliveUuids = [];
        }

        private sealed class SessionSpawners
        {
            public readonly Dictionary<(int LevelId, int PlaceId), SpawnerRuntime> Spawners = [];
        }

        private static readonly ConditionalWeakTable<Session, SessionSpawners> Sessions = new();

        private static readonly Lazy<Dictionary<(int LevelId, int PlaceId), SpawnerConfig>> SpawnersByLevel = new(() =>
        {
            ILookup<(string, int), LevelMobSpawnerTable> byGroup = TableReaderV2.Parse<LevelMobSpawnerTable>()
                .ToLookup(row => ((row.Sector ?? string.Empty).ToLowerInvariant(), row.ConfigGroupId));
            Dictionary<(int, int), SpawnerConfig> map = new();
            foreach (var level in BigWorldModule.Levels.Value.Values)
            {
                string sector = (level.SectorName ?? string.Empty).ToLowerInvariant();
                foreach (int cfgGroupId in level.ConfigGroups.Concat(level.DeferredConfigGroups))
                {
                    foreach (LevelMobSpawnerTable row in byGroup[(sector, cfgGroupId)])
                    {
                        MobWave[] waves = ParseWaves(row.WavesJson);
                        if (waves.Length > 0)
                            map[(level.Id, row.SceneObjectPlaceId)] = new SpawnerConfig(row.IsLoop != 0, row.DecisionClusterId, waves);
                    }
                }
            }
            return map;
        });

        private static MobWave[] ParseWaves(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return [];
            JArray arr = JArray.Parse(json);
            List<MobWave> list = new(arr.Count);
            foreach (JToken tok in arr)
            {
                if (tok is not JObject o)
                    continue;
                int mc = o.Value<int>("mc");
                int[] kinds = o["kinds"]?.Values<int>().Where(id => id > 0).ToArray() ?? [];
                int attribId = o.Value<int>("attribId");
                int rawCamp = o.Value<int?>("camp") ?? 2;
                int camp = rawCamp > 0 ? rawCamp : 2;
                int[] buffs = o["buffs"]?.Values<int>().Where(id => id > 0).ToArray() ?? [];
                var spots = (o["spots"] as JArray ?? [])
                    .OfType<JArray>()
                    .Where(s => s.Count >= 3)
                    .Select(s => (s[0].Value<double>(), s[1].Value<double>(), s[2].Value<double>(), s.Count >= 4 ? s[3].Value<double>() : 0D))
                    .ToArray();
                if (mc > 0 && kinds.Length > 0 && spots.Length > 0)
                    list.Add(new MobWave(mc, kinds, attribId, camp, buffs, spots));
            }
            return [.. list];
        }

        internal static bool HasConfig(int levelId, int placeId) => SpawnersByLevel.Value.ContainsKey((levelId, placeId));

        internal static void Reset(Session session) => Sessions.Remove(session);

        internal static bool TryGetState(Session session, int levelId, int placeId, out int state)
        {
            if (Sessions.TryGetValue(session, out SessionSpawners? s) && s.Spawners.TryGetValue((levelId, placeId), out SpawnerRuntime? rt))
            {
                state = rt.State;
                return true;
            }
            state = StateInactive;
            return false;
        }

        internal static bool TryGetWaveState(Session session, int levelId, int placeId, int waveNumber, out int waveState)
        {
            if (Sessions.TryGetValue(session, out SessionSpawners? s)
                && s.Spawners.TryGetValue((levelId, placeId), out SpawnerRuntime? rt)
                && rt.WaveStates.TryGetValue(waveNumber, out waveState))
            {
                return true;
            }
            waveState = WaveDisable;
            return false;
        }

        // All en-7.0 MobSpawners use XConfigMobSpawnerTriggerImmediate: loading the SceneObject immediately activates it.
        internal static void OnSceneObjectLoaded(Session session, int levelId, int placeId)
        {
            if (!HasConfig(levelId, placeId))
                return;
            if (Sessions.TryGetValue(session, out SessionSpawners? s)
                && s.Spawners.TryGetValue((levelId, placeId), out SpawnerRuntime? existing)
                && existing.Active)
                return;
            Control(session, levelId, placeId, OpActivate);
        }

        internal static void OnSceneObjectUnloaded(Session session, int levelId, int placeId)
        {
            if (!Sessions.TryGetValue(session, out SessionSpawners? s)
                || !s.Spawners.TryGetValue((levelId, placeId), out SpawnerRuntime? rt))
                return;
            rt.Active = false;
            DespawnAll(session, rt);
        }

        internal static void Control(Session session, int levelId, int spawnerPlaceId, int op)
        {
            if (spawnerPlaceId <= 0 || !SpawnersByLevel.Value.TryGetValue((levelId, spawnerPlaceId), out SpawnerConfig? cfg))
                return;

            SessionSpawners state = Sessions.GetOrCreateValue(session);
            (int, int) key = (levelId, spawnerPlaceId);
            if (!state.Spawners.TryGetValue(key, out SpawnerRuntime? rt))
            {
                rt = new SpawnerRuntime { Config = cfg, LevelId = levelId, PlaceId = spawnerPlaceId };
                state.Spawners[key] = rt;
            }

            switch (op)
            {
                case OpActivate:
                    if (rt.Active)
                        return;
                    goto case OpReset;
                case OpLimitedReset:
                case OpReset:
                    DespawnAll(session, rt);
                    rt.Active = true;
                    rt.State = StateActive;
                    rt.WaveIndex = 0;
                    rt.WaveStates.Clear();
                    BigWorldBtRuntime.OnMobSpawnerStateChanged(session, levelId, spawnerPlaceId, StateActive);
                    SpawnCurrentWave(session, rt);
                    break;
                case OpPause:
                    rt.Active = false;
                    rt.State = StatePaused;
                    BigWorldBtRuntime.OnMobSpawnerStateChanged(session, levelId, spawnerPlaceId, StatePaused);
                    break;
                case OpResume:
                    rt.Active = true;
                    rt.State = StateActive;
                    BigWorldBtRuntime.OnMobSpawnerStateChanged(session, levelId, spawnerPlaceId, StateActive);
                    if (rt.AliveUuids.Count == 0 && rt.WaveIndex < rt.Config.Waves.Length)
                        SpawnCurrentWave(session, rt);
                    break;
                case OpComplete:
                    rt.Active = false;
                    rt.State = StateCompleted;
                    DespawnAll(session, rt);
                    BigWorldBtRuntime.OnMobSpawnerStateChanged(session, levelId, spawnerPlaceId, StateCompleted);
                    break;
                case OpFail:
                    rt.Active = false;
                    rt.State = StateFailed;
                    DespawnAll(session, rt);
                    BigWorldBtRuntime.OnMobSpawnerStateChanged(session, levelId, spawnerPlaceId, StateFailed);
                    break;
            }
        }

        internal static void OnNpcDied(Session session, int levelId, int uuid)
        {
            if (!Sessions.TryGetValue(session, out SessionSpawners? state))
                return;
            foreach (SpawnerRuntime rt in state.Spawners.Values)
            {
                if (rt.LevelId != levelId || !rt.AliveUuids.Remove(uuid))
                    continue;
                if (!rt.Active || rt.AliveUuids.Count > 0)
                    return;
                int finishedWaveNum = rt.WaveIndex + 1;
                rt.WaveStates[finishedWaveNum] = WaveFinish;
                BigWorldRewardDistribution.OnMobSpawnerWaveCleared(session, levelId, rt.PlaceId, finishedWaveNum);
                BigWorldBtRuntime.OnMobSpawnerWaveStateChanged(session, levelId, rt.PlaceId, finishedWaveNum, WaveFinish);
                if (!rt.Active)
                    return;
                rt.WaveIndex++;
                if (rt.WaveIndex >= rt.Config.Waves.Length)
                {
                    if (!rt.Config.IsLoop)
                    {
                        rt.Active = false;
                        rt.State = StateCompleted;
                        BigWorldBtRuntime.OnMobSpawnerStateChanged(session, levelId, rt.PlaceId, StateCompleted);
                        return;
                    }
                    rt.WaveIndex = 0;
                }
                SpawnCurrentWave(session, rt);
                return;
            }
        }

        private static void SpawnCurrentWave(Session session, SpawnerRuntime rt)
        {
            if (rt.WaveIndex < 0 || rt.WaveIndex >= rt.Config.Waves.Length)
                return;
            int waveNum = rt.WaveIndex + 1;
            rt.WaveStates[waveNum] = WaveRunning;
            MobWave wave = rt.Config.Waves[rt.WaveIndex];
            for (int i = 0; i < wave.MobCount; i++)
            {
                int npcId = wave.Kinds[i % wave.Kinds.Length];
                var spot = wave.Spots[i % wave.Spots.Length];
                if (!BigWorldActors.SpawnDynamicNpc(session, rt.LevelId,
                    (uuid, seq) => BigWorldModule.BuildMobSpawnerNpcReplicate(
                        rt.LevelId, npcId, wave.AttribId, wave.Camp, rt.Config.DecisionClusterId,
                        (spot.X, spot.Y, spot.Z), spot.Yaw, uuid, seq),
                    out int spawnedUuid))
                    continue;
                rt.AliveUuids.Add(spawnedUuid);
                BigWorldBtRuntime.OnEnemySpawned(session, rt.LevelId, spawnedUuid);
                foreach (int buffId in wave.Buffs)
                    BigWorldActionHandlers.SendBuffToUuid(session, rt.LevelId, spawnedUuid, buffId, 1);
            }
            BigWorldBtRuntime.OnMobSpawnerWaveStateChanged(session, rt.LevelId, rt.PlaceId, waveNum, WaveRunning);
        }

        private static void DespawnAll(Session session, SpawnerRuntime rt)
        {
            if (rt.AliveUuids.Count == 0)
                return;
            foreach (int uuid in rt.AliveUuids.ToList())
            {
                BigWorldActors.RemoveDynamicNpc(session, rt.LevelId, uuid);
                BigWorldBtRuntime.OnEnemyRemoved(session, rt.LevelId, uuid);
            }
            rt.AliveUuids.Clear();
        }
    }
}
