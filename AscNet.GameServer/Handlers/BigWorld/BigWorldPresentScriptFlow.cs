using System.Runtime.CompilerServices;
using AscNet.Common.Util;
using AscNet.Table.V2.share.statussyncfight.level;

namespace AscNet.GameServer.Handlers.BigWorld
{
    // Server-side mirror of LoadLevelNpc / LoadSceneObject / UnloadSceneObject / NpcDie calls made by
    // client-present Lua scripts (en-7.0 level_70101_present.lua -> LevelPresentScriptFlow.tsv).
    // In online mode (XLevel.IsLocalControlled == false), the client blocks non-IsOnlyClient NPC/SO spawns
    // from Lua scripts, so the server replicates those wave/boss actors in response to DramaFinish and NpcDeath.
    internal static class BigWorldPresentScriptFlow
    {
        private sealed record FlowConfig(
            int LevelId,
            string TeachStartDrama,
            string TeachStopDrama,
            int TeachStopNpc,
            int TeachEndNpc,
            int[] TeachInitSceneObjects,
            int[] Wave1Npcs,
            int[] Wave2Npcs,
            int[] Wave3UnloadSceneObjects,
            int[] Wave3Npcs,
            int FinalNpc,
            int[] EndUnloadSceneObjects,
            string BossStartDrama,
            int BossNpc,
            int BossSceneObject);

        private sealed class FlowRuntime
        {
            public bool TeachStarted;
            public int WaveStage; // 1 = Wave1, 2 = Wave2, 3 = Wave3, 4 = Final, 5 = Done
            public readonly HashSet<int> DeadPlaceIds = [];
            public bool BossStarted;
        }

        private sealed class SessionFlows
        {
            public readonly Dictionary<int, FlowRuntime> ByLevel = [];
        }

        private static readonly ConditionalWeakTable<Session, SessionFlows> Sessions = new();

        private static readonly Lazy<Dictionary<int, FlowConfig>> FlowsByLevel = new(() =>
        {
            Dictionary<int, FlowConfig> map = new();
            foreach (LevelPresentScriptFlowTable row in TableReaderV2.Parse<LevelPresentScriptFlowTable>())
            {
                if (row.LevelId <= 0)
                    continue;
                map[row.LevelId] = new FlowConfig(
                    row.LevelId,
                    row.TeachStartDrama ?? string.Empty,
                    row.TeachStopDrama ?? string.Empty,
                    row.TeachStopNpc,
                    row.TeachEndNpc,
                    ParseIds(row.TeachInitSceneObjects),
                    ParseIds(row.Wave1Npcs),
                    ParseIds(row.Wave2Npcs),
                    ParseIds(row.Wave3UnloadSceneObjects),
                    ParseIds(row.Wave3Npcs),
                    row.FinalNpc,
                    ParseIds(row.EndUnloadSceneObjects),
                    row.BossStartDrama ?? string.Empty,
                    row.BossNpc,
                    row.BossSceneObject);
            }
            return map;
        });

        private static int[] ParseIds(string? csv) =>
            string.IsNullOrWhiteSpace(csv)
                ? []
                : csv.Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => int.TryParse(s.Trim(), out int v) ? v : 0)
                    .Where(v => v > 0)
                    .ToArray();

        internal static void Reset(Session session) => Sessions.Remove(session);

        internal static void OnDramaFinish(Session session, int levelId, string dramaName)
        {
            if (levelId <= 0 || string.IsNullOrEmpty(dramaName) || !FlowsByLevel.Value.TryGetValue(levelId, out FlowConfig? cfg))
                return;

            SessionFlows state = Sessions.GetOrCreateValue(session);
            if (!state.ByLevel.TryGetValue(levelId, out FlowRuntime? rt))
                state.ByLevel[levelId] = rt = new FlowRuntime();

            if (!rt.TeachStarted
                && !string.IsNullOrEmpty(cfg.TeachStartDrama)
                && string.Equals(dramaName, cfg.TeachStartDrama, StringComparison.Ordinal))
            {
                // Replay branch spawns TeachStopNpc before TeachStartDrama to skip the tutorial.
                if (cfg.TeachStopNpc > 0 && BigWorldActors.TryGetUuid(session, levelId, BigWorldActors.NpcType, cfg.TeachStopNpc, out _))
                    return;
                rt.TeachStarted = true;
                rt.WaveStage = 1;
                LoadServerSceneObjects(session, levelId, cfg.TeachInitSceneObjects);
                if (cfg.Wave1Npcs.Length > 0)
                    BigWorldActors.LoadLevelNpcs(session, levelId, cfg.Wave1Npcs);
                return;
            }

            if (!string.IsNullOrEmpty(cfg.TeachStopDrama)
                && string.Equals(dramaName, cfg.TeachStopDrama, StringComparison.Ordinal))
            {
                rt.TeachStarted = true;
                rt.WaveStage = 5;
                if (cfg.TeachStopNpc > 0 && BigWorldActors.TryGetUuid(session, levelId, BigWorldActors.NpcType, cfg.TeachStopNpc, out int stopUuid))
                {
                    BigWorldBtRuntime.OnNpcDeath(session, levelId, stopUuid);
                    BigWorldActors.UnloadLevelNpcs(session, levelId, [cfg.TeachStopNpc]);
                }
                return;
            }

            if (!rt.BossStarted
                && !string.IsNullOrEmpty(cfg.BossStartDrama)
                && string.Equals(dramaName, cfg.BossStartDrama, StringComparison.Ordinal))
            {
                rt.BossStarted = true;
                if (cfg.BossNpc > 0)
                    BigWorldActors.LoadLevelNpcs(session, levelId, [cfg.BossNpc]);
                if (cfg.BossSceneObject > 0)
                    LoadServerSceneObjects(session, levelId, [cfg.BossSceneObject]);
            }
        }

        // Skip IsOnlyClient == 1 SceneObjects because the client Lua script already loads/unloads them locally.
        private static void LoadServerSceneObjects(Session session, int levelId, int[] placeIds)
        {
            if (placeIds.Length == 0)
                return;
            var objects = BigWorldModule.SceneObjectsOf(levelId);
            List<int> serverOwned = placeIds.Where(pid => objects.TryGetValue(pid, out var row) && row.IsOnlyClient != 1).ToList();
            if (serverOwned.Count > 0)
                BigWorldActors.LoadSceneObjects(session, levelId, serverOwned);
        }

        private static void UnloadServerSceneObjects(Session session, int levelId, int[] placeIds)
        {
            if (placeIds.Length == 0)
                return;
            var objects = BigWorldModule.SceneObjectsOf(levelId);
            List<int> serverOwned = placeIds.Where(pid => objects.TryGetValue(pid, out var row) && row.IsOnlyClient != 1).ToList();
            if (serverOwned.Count > 0)
                BigWorldActors.UnloadSceneObjects(session, levelId, serverOwned);
        }

        internal static void OnNpcDied(Session session, int levelId, int npcUuid)
        {
            if (levelId <= 0 || npcUuid <= 0 || !FlowsByLevel.Value.TryGetValue(levelId, out FlowConfig? cfg))
                return;
            if (!Sessions.TryGetValue(session, out SessionFlows? state) || !state.ByLevel.TryGetValue(levelId, out FlowRuntime? rt) || !rt.TeachStarted)
                return;
            if (!BigWorldActors.TryGetPlaceId(session, levelId, BigWorldActors.NpcType, npcUuid, out int placeId))
                return;

            rt.DeadPlaceIds.Add(placeId);

            if (rt.WaveStage == 1 && cfg.Wave1Npcs.Length > 0 && cfg.Wave1Npcs.All(rt.DeadPlaceIds.Contains))
            {
                rt.WaveStage = 2;
                if (cfg.Wave2Npcs.Length > 0)
                    BigWorldActors.LoadLevelNpcs(session, levelId, cfg.Wave2Npcs);
            }
            else if (rt.WaveStage == 2 && cfg.Wave2Npcs.Length > 0 && cfg.Wave2Npcs.All(rt.DeadPlaceIds.Contains))
            {
                rt.WaveStage = 3;
                UnloadServerSceneObjects(session, levelId, cfg.Wave3UnloadSceneObjects);
                if (cfg.Wave3Npcs.Length > 0)
                    BigWorldActors.LoadLevelNpcs(session, levelId, cfg.Wave3Npcs);
            }
            else if (rt.WaveStage == 3 && cfg.Wave3Npcs.Length > 0 && cfg.Wave3Npcs.All(rt.DeadPlaceIds.Contains))
            {
                rt.WaveStage = 4;
                if (cfg.FinalNpc > 0)
                    BigWorldActors.LoadLevelNpcs(session, levelId, [cfg.FinalNpc]);
            }
            else if (rt.WaveStage == 4 && cfg.FinalNpc > 0 && placeId == cfg.FinalNpc)
            {
                rt.WaveStage = 5;
                UnloadServerSceneObjects(session, levelId, cfg.EndUnloadSceneObjects);
                if (cfg.TeachEndNpc > 0)
                {
                    if (BigWorldActors.TryGetUuid(session, levelId, BigWorldActors.NpcType, cfg.TeachEndNpc, out int endUuid))
                        BigWorldBtRuntime.OnNpcDeath(session, levelId, endUuid);
                    BigWorldActors.UnloadLevelNpcs(session, levelId, [cfg.TeachEndNpc]);
                }
            }
        }
    }
}
