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
        private const int CombineSequence = 0, CombineCycling = 1; // EMobCombineMode
        private const int SpotPickSequence = 0, SpotPickNearPlayer = 1; // ESpotPickMode
        private const int FacingSpot = 0, FacingFacePlayer = 1, FacingFaceLevelSpot = 2; // ESpawnFacingMode

        internal sealed record MobWave(
            int MobCount, int[] Kinds, int FallbackAttribId, int[] AttribIds, int CombineMode,
            int SpotPickMode, int FacingMode, int FacingSpotId,
            int Camp, int[] Buffs, (double X, double Y, double Z, double Yaw)[] Spots);
        internal sealed record SpawnerConfig(bool IsLoop, int DecisionClusterId, MobWave[] Waves);

        private sealed class SpawnerRuntime
        {
            public required SpawnerConfig Config;
            public int LevelId;
            public int PlaceId;
            public bool Active;
            public int State = StateInactive;
            public int WaveIndex;
            public int CompletedLoopCount;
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

        private static readonly Lazy<Dictionary<(int LevelId, int SpotId), (float PosX, float PosY, float PosZ, float RotX, float RotY, float RotZ)>> LevelSpots = new(() =>
        {
            ILookup<(string, int), LevelSpotTable> byGroup = TableReaderV2.Parse<LevelSpotTable>()
                .ToLookup(row => ((row.Sector ?? string.Empty).ToLowerInvariant(), row.ConfigGroupId));
            Dictionary<(int, int), (float, float, float, float, float, float)> map = new();
            foreach (var level in BigWorldModule.Levels.Value.Values)
            {
                string sector = (level.SectorName ?? string.Empty).ToLowerInvariant();
                foreach (int cfgGroupId in level.ConfigGroups.Concat(level.DeferredConfigGroups))
                {
                    foreach (LevelSpotTable row in byGroup[(sector, cfgGroupId)])
                        map[(level.Id, row.SpotId)] = ((float)row.PosX, (float)row.PosY, (float)row.PosZ, (float)row.RotX, (float)row.RotY, (float)row.RotZ);
                }
            }
            return map;
        });

        internal static bool TryGetSpot(int levelId, int spotId, out float[] position, out float[] rotation)
        {
            if (LevelSpots.Value.TryGetValue((levelId, spotId), out var spot))
            {
                position = [spot.PosX, spot.PosY, spot.PosZ];
                rotation = [spot.RotX, spot.RotY, spot.RotZ];
                return true;
            }
            position = [];
            rotation = [];
            return false;
        }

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
                int[] attribIds = o["attribIds"]?.Values<int>().ToArray() ?? [];
                int combineMode = o.Value<int?>("cm") ?? CombineSequence;
                int spotPickMode = o.Value<int?>("spm") ?? SpotPickSequence;
                int facingMode = o.Value<int?>("sfm") ?? FacingSpot;
                int facingSpotId = o.Value<int?>("fsi") ?? 0;
                int rawCamp = o.Value<int?>("camp") ?? 2;
                int camp = rawCamp > 0 ? rawCamp : 2;
                int[] buffs = o["buffs"]?.Values<int>().Where(id => id > 0).ToArray() ?? [];
                var spots = (o["spots"] as JArray ?? [])
                    .OfType<JArray>()
                    .Where(s => s.Count >= 3)
                    .Select(s => (s[0].Value<double>(), s[1].Value<double>(), s[2].Value<double>(), s.Count >= 4 ? s[3].Value<double>() : 0D))
                    .ToArray();
                if (mc > 0 && kinds.Length > 0 && spots.Length > 0)
                    list.Add(new MobWave(mc, kinds, attribId, attribIds, combineMode, spotPickMode, facingMode, facingSpotId, camp, buffs, spots));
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
                    rt.CompletedLoopCount = 0;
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
                    rt.CompletedLoopCount++;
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
            bool hasPlayerPos = BigWorldActors.TryGetPlayerPosition(session, rt.LevelId, out (double X, double Y, double Z) playerPos);
            for (int i = 0; i < wave.MobCount; i++)
            {
                int npcId = wave.Kinds[i % wave.Kinds.Length];
                int attribId = PickAttribId(wave, i, rt.CompletedLoopCount);
                var spot = PickSpot(wave, i, hasPlayerPos, playerPos);
                double yaw = ResolveFacingYaw(rt.LevelId, wave, spot, hasPlayerPos, playerPos);
                if (!BigWorldActors.SpawnDynamicNpc(session, rt.LevelId,
                    (uuid, seq) => BigWorldModule.BuildMobSpawnerNpcReplicate(
                        rt.LevelId, npcId, attribId, wave.Camp, rt.Config.DecisionClusterId,
                        (spot.X, spot.Y, spot.Z), yaw, uuid, seq),
                    out int spawnedUuid))
                    continue;
                rt.AliveUuids.Add(spawnedUuid);
                BigWorldBtRuntime.OnEnemySpawned(session, rt.LevelId, spawnedUuid);
                foreach (int buffId in wave.Buffs)
                    BigWorldActionHandlers.SendBuffToUuid(session, rt.LevelId, spawnedUuid, buffId, 1);
            }
            BigWorldBtRuntime.OnMobSpawnerWaveStateChanged(session, rt.LevelId, rt.PlaceId, waveNum, WaveRunning);
        }

        // Mirrors 7.0 XMobSpawnerCombine.PickAttribId [0x1827e68e0].
        private static int PickAttribId(MobWave wave, int slotIndex, int loopCount)
        {
            if (wave.AttribIds.Length == 0)
                return wave.FallbackAttribId;
            if (wave.CombineMode == CombineCycling)
                return wave.AttribIds[Math.Min(loopCount * wave.MobCount + slotIndex, wave.AttribIds.Length - 1)];
            return slotIndex < wave.AttribIds.Length ? wave.AttribIds[slotIndex] : wave.FallbackAttribId;
        }

        // Mirrors 7.0 XMobSpawner.PickSpot [0x1827ea2c0] + PickNearestSpot [0x1827ea110].
        private static (double X, double Y, double Z, double Yaw) PickSpot(
            MobWave wave, int slotIndex, bool hasPlayerPos, (double X, double Y, double Z) playerPos)
        {
            if (wave.SpotPickMode != SpotPickNearPlayer)
                return wave.Spots[slotIndex % wave.Spots.Length];
            if (!hasPlayerPos)
                return wave.Spots[0];
            var best = wave.Spots[0];
            double bestDistSq = double.MaxValue;
            foreach (var spot in wave.Spots)
            {
                double dx = spot.X - playerPos.X, dy = spot.Y - playerPos.Y, dz = spot.Z - playerPos.Z;
                double distSq = dx * dx + dy * dy + dz * dz;
                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    best = spot;
                }
            }
            return best;
        }

        // Mirrors 7.0 XMobSpawner.ResolveFacing [0x1827ea8b0] + LookRotation [0x1827e9600].
        private static double ResolveFacingYaw(
            int levelId, MobWave wave, (double X, double Y, double Z, double Yaw) spot,
            bool hasPlayerPos, (double X, double Y, double Z) playerPos)
        {
            return wave.FacingMode switch
            {
                FacingSpot => spot.Yaw,
                FacingFacePlayer => hasPlayerPos
                    && (playerPos.X - spot.X) * (playerPos.X - spot.X) + (playerPos.Z - spot.Z) * (playerPos.Z - spot.Z) >= 1e-4
                    ? Math.Atan2(playerPos.X - spot.X, playerPos.Z - spot.Z) * (180D / Math.PI)
                    : 0D,
                FacingFaceLevelSpot => wave.FacingSpotId > 0
                    && LevelSpots.Value.TryGetValue((levelId, wave.FacingSpotId), out var levelSpot)
                    ? levelSpot.RotY
                    : 0D,
                _ => 0D,
            };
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
