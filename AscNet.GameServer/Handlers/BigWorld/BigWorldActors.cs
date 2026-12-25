using System.Runtime.CompilerServices;
using AscNet.Table.V2.share.statussyncfight.level.sceneconfig;
using AscNet.Common.Database;

namespace AscNet.GameServer.Handlers.BigWorld
{
    // Level-action actor effects (LoadNpc/UnloadNpc/LoadSceneObject/UnloadSceneObject/EnableActorInteractableComponent).
    // Every effect is persisted as a BigWorldActorOverride, so BuildRepLevel (enter snapshot) reproduces it on re-enter,
    // and replicated live to the client when the actor exists in the session's current level.
    // Wire (retail babylonia.pcap 1572/1574/1657/1797-1803): load = XRpcActorReplicate (server controller 15, uuid from the
    // server controller sequence, ControllerIncId = that sequence) + XRpcCommon RpcActorChangeController [level, uuid, 1,
    // true, false] (target 0, envelope level = actor level); unload = XRpcCommon XRpcRemoveActor [level, uuid] (target 0);
    // interactable = XRpcComponentAction RpcSetInteractableCmpEnableRequest [enable] target 1.
    internal static class BigWorldActors
    {
        internal const int NpcType = 1, SceneObjectType = 2; // EActorType

        // Per-session view of the replicated level: uuid of every live actor and the server controller's last sequence.
        private sealed class LevelView
        {
            public volatile int LevelId;
            public int LastSequence;
            public readonly Dictionary<(int Type, int PlaceId), int> Uuids = new();
            public List<int>? TeamUuids; // uuid per team index after an in-world team sync; null = the snapshot's PlayerNpcUuid(index)
            public List<(int Uuid, int NpcId)> InitialTeamMembers = []; // (uuid, npcId) replicated in BuildRepLevel for ScriptInit replay
            // Live player-team actors on the client, keyed by XController.CompareNpcData (IsTrial, CharacterId, NpcId).
            // Non-trial PlayerSelf survives Cover at Pos = -1 (XController.SyncTeamDataInternal 0x1824e1f59) unless replaced by a TrialPlayerSelfNpc.
            public readonly Dictionary<(bool IsTrial, int CharacterId, int NpcId), (int Uuid, bool IsPlayerSelf)> LiveTeamActors = new();
            // KillEnemyGroup members alive in this view: uuid -> (objective id, 1-based spawn index).
            public readonly Dictionary<int, (int ObjectiveId, int Index)> Groups = new();
            // Client-replicated child actors (e.g. XMissile) owned by an unloadable NPC: childUuid -> (parentUuid, launcherUuid).
            public readonly Dictionary<int, (int ParentUuid, int LauncherUuid)> ClientChildActors = new();
            public readonly Queue<int> ClientChildOrder = new();
            // Live in-memory position of the active player avatar in this level (used by runtime systems like MobSpawner NearPlayer).
            public volatile PlayerPos? PlayerPosition;
            public volatile int PlayerSelfUuid;
            public volatile bool PlayerSelfNpcActive;
        }

        private sealed record PlayerPos(double X, double Y, double Z);

        private static readonly ConditionalWeakTable<Session, LevelView> Views = new();

        // Called by BuildRepLevel: the snapshot defines which uuids exist and where the server sequence continues.
        internal static void OnLevelSnapshot(Session session, int levelId, int lastSequence,
            IEnumerable<(int PlaceId, int Uuid)> sceneObjects, IEnumerable<(int PlaceId, int Uuid)> npcs)
        {
            LevelView view = Views.GetOrCreateValue(session);
            view.LevelId = levelId;
            Volatile.Write(ref view.LastSequence, lastSequence);
            view.TeamUuids = null;
            view.InitialTeamMembers = [];
            view.LiveTeamActors.Clear();
            view.Uuids.Clear();
            view.Groups.Clear();
            view.ClientChildActors.Clear();
            view.ClientChildOrder.Clear();
            view.PlayerPosition = null;
            view.PlayerSelfUuid = 0;
            view.PlayerSelfNpcActive = false;
            foreach ((int placeId, int uuid) in sceneObjects) view.Uuids[(SceneObjectType, placeId)] = uuid;
            foreach ((int placeId, int uuid) in npcs) view.Uuids[(NpcType, placeId)] = uuid;
            BigWorldBtRuntime.ClearDeadPlayerUuids(session);
        }

        internal static void SetInitialTeamMembers(Session session, int levelId, IEnumerable<(int Uuid, int NpcId)> teamMembers)
        {
            if (Views.TryGetValue(session, out LevelView? view) && view.LevelId == levelId)
                view.InitialTeamMembers = [.. teamMembers];
        }

        internal static IReadOnlyList<(int Uuid, int NpcId)> InitialTeamMembers(Session session, int levelId) =>
            Views.TryGetValue(session, out LevelView? view) && view.LevelId == levelId ? view.InitialTeamMembers : [];

        internal static void InitLiveTeamActors(Session session, int levelId, IEnumerable<(int Uuid, AscNet.Common.MsgPack.Theatre5WorldNpcData Npc)> teamMembers, int squadCount = -1)
        {
            if (!Views.TryGetValue(session, out LevelView? view) || view.LevelId != levelId)
                return;
            view.LiveTeamActors.Clear();
            view.PlayerSelfUuid = 0;
            List<int> squadUuids = [];
            int index = 0;
            foreach ((int uuid, AscNet.Common.MsgPack.Theatre5WorldNpcData npc) in teamMembers)
            {
                view.LiveTeamActors[(npc.TrialId > 0, npc.Character?.Id ?? 0, npc.Id)] = (uuid, npc.IsPlayerSelf);
                if (npc.IsPlayerSelf)
                    view.PlayerSelfUuid = uuid;
                if (squadCount < 0 || index < squadCount)
                    squadUuids.Add(uuid);
                index++;
            }
            if (squadCount >= 0)
                view.TeamUuids = squadUuids;
        }

        // Mirrors XController.SyncTeamDataInternal [7.0 0x24E18B0] + CompareNpcData [0x24D5B80]:
        // reuses already-live actors (including non-trial PlayerSelf kept at Pos = -1 across Cover), replicates only
        // genuinely new members, and drops members the client destroys.
        internal static List<byte[]> SyncLiveMainlineTeam(Session session, int levelId, List<AscNet.Common.MsgPack.Theatre5WorldNpcData> team,
            Func<AscNet.Common.MsgPack.Theatre5WorldNpcData, (int Uuid, int Sequence), byte[]> buildReplicate,
            out List<int> uuids, out List<int> newIndices)
        {
            uuids = [];
            newIndices = [];
            List<byte[]> replicates = [];
            if (!Views.TryGetValue(session, out LevelView? view) || view.LevelId != levelId)
                return replicates;

            HashSet<(bool IsTrial, int CharacterId, int NpcId)> nextKeys = [];
            bool replacedPlayerSelf = false;
            List<((bool IsTrial, int CharacterId, int NpcId) Key, int Uuid, bool IsPlayerSelf)> added = [];
            for (int i = 0; i < team.Count; i++)
            {
                AscNet.Common.MsgPack.Theatre5WorldNpcData npc = team[i];
                var key = (npc.TrialId > 0, npc.Character?.Id ?? 0, npc.Id);
                nextKeys.Add(key);
                if (view.LiveTeamActors.TryGetValue(key, out (int Uuid, bool IsPlayerSelf) existing))
                {
                    uuids.Add(existing.Uuid);
                    continue;
                }
                if (npc.TrialId > 0 && npc.IsPlayerSelf)
                    replacedPlayerSelf = true;
                int sequence = Interlocked.Increment(ref view.LastSequence);
                int uuid = BigWorldModule.ServerUuid(sequence);
                uuids.Add(uuid);
                newIndices.Add(i);
                replicates.Add(buildReplicate(npc, (uuid, sequence)));
                added.Add((key, uuid, npc.IsPlayerSelf));
            }
            foreach (var oldKey in view.LiveTeamActors.Keys.ToList())
            {
                if (nextKeys.Contains(oldKey))
                    continue;
                bool keepSelfOutOfTeam = !oldKey.IsTrial && view.LiveTeamActors[oldKey].IsPlayerSelf && !replacedPlayerSelf;
                if (!keepSelfOutOfTeam)
                    view.LiveTeamActors.Remove(oldKey);
            }
            int? addedPlayerSelfUuid = null;
            foreach (var entry in added)
            {
                view.LiveTeamActors[entry.Key] = (entry.Uuid, entry.IsPlayerSelf);
                if (entry.IsPlayerSelf)
                    addedPlayerSelfUuid = entry.Uuid;
            }
            if (addedPlayerSelfUuid is { } selfUuid)
                view.PlayerSelfUuid = selfUuid;
            else if (!view.LiveTeamActors.Values.Any(v => v.IsPlayerSelf))
                view.PlayerSelfUuid = 0;
            view.TeamUuids = uuids;
            BigWorldBtRuntime.ClearDeadPlayerUuids(session);
            return replicates;
        }

        internal static bool TryGetUuid(Session session, int levelId, int actorType, int placeId, out int uuid)
        {
            uuid = 0;
            return Views.TryGetValue(session, out LevelView? view) && view.LevelId == levelId && view.Uuids.TryGetValue((actorType, placeId), out uuid);
        }

        internal static bool HasView(Session session, int levelId) => Views.TryGetValue(session, out LevelView? view) && view.LevelId == levelId;

        internal static void SetPlayerPosition(Session session, int levelId, double x, double y, double z)
        {
            if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z))
                return;
            if (Views.TryGetValue(session, out LevelView? view) && view.LevelId == levelId)
                view.PlayerPosition = new PlayerPos(x, y, z);
        }

        internal static bool TryGetPlayerPosition(Session session, int levelId, out (double X, double Y, double Z) position)
        {
            if (Views.TryGetValue(session, out LevelView? view) && view.LevelId == levelId && view.PlayerPosition is { } p)
            {
                position = (p.X, p.Y, p.Z);
                return true;
            }
            position = default;
            return false;
        }

        // Uuid of the player's team member at `index` as the client knows it.
        internal static int TeamNpcUuid(Session session, int levelId, int index) =>
            Views.TryGetValue(session, out LevelView? view) && view.LevelId == levelId && view.TeamUuids is { } uuids && index >= 0 && index < uuids.Count
                ? uuids[index] : BigWorldModule.PlayerNpcUuid(index);

        internal static void SetPlayerSelfNpcActive(Session session, int levelId, bool active)
        {
            if (Views.TryGetValue(session, out LevelView? view) && view.LevelId == levelId)
                view.PlayerSelfNpcActive = active;
        }

        internal static int ActivePlayerNpcUuid(Session session, int levelId, int curNpcPos) =>
            Views.TryGetValue(session, out LevelView? view) && view.LevelId == levelId && view.PlayerSelfNpcActive && view.PlayerSelfUuid > 0
                ? view.PlayerSelfUuid
                : TeamNpcUuid(session, levelId, curNpcPos);

        internal static List<int> GetPlayerTeamUuids(Session session, int levelId)
        {
            if (Views.TryGetValue(session, out LevelView? view) && view.LevelId == levelId)
            {
                if (view.TeamUuids is { Count: > 0 } uuids)
                    return [.. uuids];
                if (view.LiveTeamActors.Count > 0)
                    return view.LiveTeamActors.Values.Select(v => v.Uuid).ToList();
                if (view.InitialTeamMembers.Count > 0)
                    return view.InitialTeamMembers.Select(m => m.Uuid).ToList();
            }
            return [];
        }

        internal static bool IsPlayerTeamUuid(Session session, int levelId, int actorUuid)
        {
            if (actorUuid <= 0 || !Views.TryGetValue(session, out LevelView? view) || view.LevelId != levelId)
                return false;
            if (view.TeamUuids is { Count: > 0 } uuids)
                return uuids.Contains(actorUuid) || (view.PlayerSelfUuid > 0 && view.PlayerSelfUuid == actorUuid);
            if (view.LiveTeamActors.Count > 0)
            {
                foreach ((int uuid, _) in view.LiveTeamActors.Values)
                    if (uuid == actorUuid)
                        return true;
                return false;
            }
            foreach ((int uuid, _) in view.InitialTeamMembers)
                if (uuid == actorUuid)
                    return true;
            return false;
        }

        internal static void SetTeamUuids(Session session, int levelId, List<int> uuids,
            IReadOnlyList<AscNet.Common.MsgPack.Theatre5WorldNpcData>? team = null)
        {
            if (Views.TryGetValue(session, out LevelView? view) && view.LevelId == levelId)
            {
                view.TeamUuids = uuids;
                if (team is not null && team.Count == uuids.Count)
                {
                    HashSet<(bool IsTrial, int CharacterId, int NpcId)> nextKeys = [];
                    bool replacedPlayerSelf = false;
                    for (int i = 0; i < team.Count; i++)
                    {
                        AscNet.Common.MsgPack.Theatre5WorldNpcData npc = team[i];
                        var key = (npc.TrialId > 0, npc.Character?.Id ?? 0, npc.Id);
                        nextKeys.Add(key);
                        view.LiveTeamActors[key] = (uuids[i], npc.IsPlayerSelf);
                        if (npc.IsPlayerSelf)
                        {
                            replacedPlayerSelf = true;
                            view.PlayerSelfUuid = uuids[i];
                        }
                    }
                    foreach (var oldKey in view.LiveTeamActors.Keys.ToList())
                    {
                        if (nextKeys.Contains(oldKey))
                            continue;
                        bool keepSelfOutOfTeam = !oldKey.IsTrial && view.LiveTeamActors[oldKey].IsPlayerSelf && !replacedPlayerSelf;
                        if (!keepSelfOutOfTeam)
                            view.LiveTeamActors.Remove(oldKey);
                    }
                    if (!replacedPlayerSelf)
                    {
                        int survivingSelf = 0;
                        foreach ((int uuid, bool isPlayerSelf) in view.LiveTeamActors.Values)
                            if (isPlayerSelf) { survivingSelf = uuid; break; }
                        view.PlayerSelfUuid = survivingSelf;
                    }
                }
                BigWorldBtRuntime.ClearDeadPlayerUuids(session);
            }
        }

        // Reverse of TryGetUuid: the place id of a live actor of the replicated level.
        internal static bool TryGetPlaceId(Session session, int levelId, int actorType, int uuid, out int placeId)
        {
            placeId = 0;
            if (!Views.TryGetValue(session, out LevelView? view) || view.LevelId != levelId)
                return false;
            foreach (((int type, int place), int value) in view.Uuids)
                if (type == actorType && value == uuid)
                {
                    placeId = place;
                    return true;
                }
            return false;
        }

        internal static bool? LoadedOverride(BigWorldPlayerState state, int levelId, int actorType, int placeId) =>
            Find(state, levelId, actorType, placeId)?.Loaded;

        internal static bool? InteractableOverride(BigWorldPlayerState state, int levelId, int actorType, int placeId) =>
            Find(state, levelId, actorType, placeId)?.Interactable;

        // Client-simulated NPC movement (routes, ecology AI, follow): the controlling client reports each pose with
        // XRpcNpcPositionAndRotation and retail's enter snapshot carries the last one (babylonia.pcap enter: 100002 and the
        // follower 700004 are off their config placement). Kept in memory; written by the next player Save.
        // ponytail: not saved per message (a mover would double the Mongo writes); upgrade to Save() if idle-player NPC poses must survive a crash.
        internal static bool TrackNpcPose(Session s, int levelId, int uuid, BigWorldVector3 position, BigWorldVector4 rotation)
        {
            if (!Views.TryGetValue(s, out LevelView? view) || view.LevelId != levelId) return false;
            foreach (((int type, int placeId), int live) in view.Uuids)
            {
                if (type != NpcType || live != uuid) continue;
                BigWorldActorOverride o = Touch(s.player.BigWorldState, levelId, NpcType, placeId);
                o.Position = position;
                o.Rotation = rotation;
                return true;
            }
            return false;
        }

        internal static (BigWorldVector3 Position, BigWorldVector4 Rotation)? NpcPose(BigWorldPlayerState state, int levelId, int placeId) =>
            Find(state, levelId, NpcType, placeId) is { Position: { } p, Rotation: { } r } ? (p, r) : null;

        // Next server-controller uuid of the replicated level (retail replicate ControllerIncId = the uuid's sequence);
        // null when the session has no snapshot of that level.
        internal static (int Uuid, int Sequence)? AllocateServerUuid(Session s, int levelId)
        {
            if (!Views.TryGetValue(s, out LevelView? view) || view.LevelId != levelId)
                return null;
            int sequence = Interlocked.Increment(ref view.LastSequence);
            return (BigWorldModule.ServerUuid(sequence), sequence);
        }


        private static BigWorldActorOverride? Find(BigWorldPlayerState state, int levelId, int actorType, int placeId) =>
            state.ActorOverrides.Find(o => o.LevelId == levelId && o.ActorType == actorType && o.PlaceId == placeId);

        private static BigWorldActorOverride Touch(BigWorldPlayerState state, int levelId, int actorType, int placeId)
        {
            BigWorldActorOverride? found = Find(state, levelId, actorType, placeId);
            if (found is not null) return found;
            found = new BigWorldActorOverride { LevelId = levelId, ActorType = actorType, PlaceId = placeId };
            state.ActorOverrides.Add(found);
            return found;
        }

        internal static void LoadLevelNpcs(Session s, int levelId, IEnumerable<int> placeIds)
        {
            foreach (int placeId in placeIds)
            {
                AscNet.Table.V2.share.statussyncfight.level.sceneconfig.LevelNpcTable? row = BigWorldModule.LevelNpcOf(levelId, placeId);
                if (row is null)
                {
                    s.log.Warn($"BigWorld LoadNpc: level {levelId} has no NPC placeId {placeId}.");
                    continue;
                }
                if (Load(s, levelId, NpcType, placeId, (uuid, sequence) =>
                    BigWorldModule.BuildLevelNpcReplicate(s.player, levelId, row, uuid, BigWorldXRpc.ServerControllerId, sequence)))
                {
                    BigWorldBtRuntime.ResetNpcAttribs(s, levelId, placeId);
                    if (BigWorldModule.IsCombatEnemyLevelNpc(levelId, row) && TryGetUuid(s, levelId, NpcType, placeId, out int spawnedUuid))
                        BigWorldBtRuntime.OnEnemySpawned(s, levelId, spawnedUuid);
                }
            }
        }

        internal static void LoadSceneObjects(Session s, int levelId, IEnumerable<int> placeIds)
        {
            foreach (int placeId in placeIds)
            {
                if (!BigWorldModule.SceneObjectsOf(levelId).TryGetValue(placeId, out var row))
                {
                    s.log.Warn($"BigWorld LoadSceneObject: level {levelId} has no scene object placeId {placeId}.");
                    continue;
                }
                Load(s, levelId, SceneObjectType, placeId, (uuid, sequence) =>
                    BigWorldModule.BuildSceneObjectReplicate(s.player, levelId, row, uuid, BigWorldXRpc.ServerControllerId, sequence,
                        BigWorldActionHandlers.TryGetSceneObjectCustomState(s, levelId, placeId, out int customState) ? customState : null,
                        BigWorldActionHandlers.GetRoadDynamicAppearState(s, levelId, placeId)));
                if (BigWorldMobSpawner.HasConfig(levelId, placeId) && TryGetUuid(s, levelId, SceneObjectType, placeId, out _))
                    BigWorldMobSpawner.OnSceneObjectLoaded(s, levelId, placeId);
            }
        }

        private static bool Load(Session s, int levelId, int actorType, int placeId, Func<int, int, byte[]> build)
        {
            BigWorldPlayerState state = s.player.BigWorldState;
            Touch(state, levelId, actorType, placeId).Loaded = true;
            s.player.Save();
            if (!Views.TryGetValue(s, out LevelView? view) || view.LevelId != levelId || view.Uuids.ContainsKey((actorType, placeId)))
                return false; // not in the replicated level (applied on its next enter) or already live
            int sequence = Interlocked.Increment(ref view.LastSequence);
            int uuid = BigWorldModule.ServerUuid(sequence);
            view.Uuids[(actorType, placeId)] = uuid;
            s.SendPush("XRpcActorReplicate", build(uuid, sequence));
            s.SendPush("XRpcCommon", BigWorldXRpc.Common("RpcActorChangeController",
                BigWorldXRpc.Args(levelId, uuid, (int)BigWorldXRpc.PlayerControllerId, true, false, null), levelId, target: 0));
            return true;
        }

        // Spawns one KillEnemyGroup member into the replicated level (same wire as LoadNpc). False when the level is not the session's
        // replicated one (the next level snapshot's sync spawns it) or the member is already alive.
        internal static bool SpawnDynamicNpc(Session s, int levelId, Func<int, int, byte[]> build, out int uuid)
        {
            uuid = 0;
            if (!Views.TryGetValue(s, out LevelView? view) || view.LevelId != levelId)
                return false;
            int sequence = Interlocked.Increment(ref view.LastSequence);
            uuid = BigWorldModule.ServerUuid(sequence);
            s.SendPush("XRpcActorReplicate", build(uuid, sequence));
            s.SendPush("XRpcCommon", BigWorldXRpc.Common("RpcActorChangeController",
                BigWorldXRpc.Args(levelId, uuid, (int)BigWorldXRpc.PlayerControllerId, true, false, null), levelId, target: 0));
            return true;
        }

        internal static void RemoveDynamicNpc(Session s, int levelId, int uuid)
        {
            if (!Views.TryGetValue(s, out LevelView? view) || view.LevelId != levelId)
                return;
            s.SendPush("XRpcCommon", BigWorldXRpc.Common("XRpcRemoveActor", BigWorldXRpc.Args(levelId, uuid), levelId, target: 0));
        }

        internal static bool SpawnGroupNpc(Session s, int levelId, int objectiveId, int index, Func<int, int, byte[]> build)
        {
            if (!Views.TryGetValue(s, out LevelView? view) || view.LevelId != levelId || view.Groups.ContainsValue((objectiveId, index)))
                return false;
            int sequence = Interlocked.Increment(ref view.LastSequence);
            int uuid = BigWorldModule.ServerUuid(sequence);
            view.Groups[uuid] = (objectiveId, index);
            s.SendPush("XRpcActorReplicate", build(uuid, sequence));
            s.SendPush("XRpcCommon", BigWorldXRpc.Common("RpcActorChangeController",
                BigWorldXRpc.Args(levelId, uuid, (int)BigWorldXRpc.PlayerControllerId, true, false, null), levelId, target: 0));
            return true;
        }

        internal static bool TryGetGroupMember(Session s, int levelId, int uuid, out int objectiveId, out int index)
        {
            objectiveId = index = 0;
            if (!Views.TryGetValue(s, out LevelView? view) || view.LevelId != levelId || !view.Groups.TryGetValue(uuid, out (int ObjectiveId, int Index) member))
                return false;
            (objectiveId, index) = member;
            return true;
        }

        private const int MaxClientChildActors = 256;

        private static bool IsTrackedOwner(LevelView view, int ownerUuid) =>
            ownerUuid > 0 && (view.ClientChildActors.ContainsKey(ownerUuid)
                || view.Groups.ContainsKey(ownerUuid)
                || view.Uuids.Any(kv => kv.Key.Type == NpcType && kv.Value == ownerUuid));

        internal static void TrackClientChildActor(Session session, int levelId, int childUuid, int parentUuid, int launcherUuid)
        {
            if (childUuid <= 0 || (parentUuid <= 0 && launcherUuid <= 0))
                return;
            if (!Views.TryGetValue(session, out LevelView? view) || view.LevelId != levelId)
                return;
            if (!IsTrackedOwner(view, parentUuid) && !IsTrackedOwner(view, launcherUuid))
                return;
            bool isNew = !view.ClientChildActors.ContainsKey(childUuid);
            view.ClientChildActors[childUuid] = (parentUuid, launcherUuid);
            if (isNew)
                view.ClientChildOrder.Enqueue(childUuid);
            while (view.ClientChildActors.Count > MaxClientChildActors && view.ClientChildOrder.Count > 0)
                view.ClientChildActors.Remove(view.ClientChildOrder.Dequeue());
            while (view.ClientChildOrder.Count > MaxClientChildActors * 2 && !view.ClientChildActors.ContainsKey(view.ClientChildOrder.Peek()))
                view.ClientChildOrder.Dequeue();
        }

        internal static void UntrackClientChildActor(Session session, int levelId, int childUuid)
        {
            if (childUuid <= 0)
                return;
            if (Views.TryGetValue(session, out LevelView? view) && view.LevelId == levelId)
            {
                view.ClientChildActors.Remove(childUuid);
                if (view.ClientChildActors.Count == 0)
                    view.ClientChildOrder.Clear();
            }
        }

        // Remove client-spawned missiles/children (recursively, deepest-first) before their owning NPC so XMissileTimeComponent never dereferences a destroyed launcher.
        private static void RemoveClientChildren(Session s, LevelView view, int ownerUuid)
        {
            if (view.ClientChildActors.Count == 0)
                return;
            List<int> toRemove = [];
            Queue<int> queue = new();
            queue.Enqueue(ownerUuid);
            while (queue.Count > 0)
            {
                int current = queue.Dequeue();
                foreach (int childUuid in view.ClientChildActors
                    .Where(c => c.Value.ParentUuid == current || c.Value.LauncherUuid == current)
                    .Select(c => c.Key)
                    .ToList())
                {
                    view.ClientChildActors.Remove(childUuid);
                    if (childUuid != ownerUuid)
                    {
                        toRemove.Add(childUuid);
                        queue.Enqueue(childUuid);
                    }
                }
            }
            for (int i = toRemove.Count - 1; i >= 0; i--)
                s.SendPush("XRpcCommon", BigWorldXRpc.Common("XRpcRemoveActor", BigWorldXRpc.Args(view.LevelId, toRemove[i], false), view.LevelId, target: 0));
        }

        // The members of an objective still alive in the view, removed from the client (the objective ended without killing them).
        internal static void DespawnGroup(Session s, int objectiveId)
        {
            if (!Views.TryGetValue(s, out LevelView? view))
                return;
            foreach (int uuid in view.Groups.Where(g => g.Value.ObjectiveId == objectiveId).Select(g => g.Key).ToList())
            {
                view.Groups.Remove(uuid);
                RemoveClientChildren(s, view, uuid);
                s.SendPush("XRpcCommon", BigWorldXRpc.Common("XRpcRemoveActor", BigWorldXRpc.Args(view.LevelId, uuid, false), view.LevelId, target: 0));
            }
        }

        // A dead member leaves the view (its actor dies and is cleaned up by the client itself).
        internal static void ForgetGroupMember(Session s, int uuid)
        {
            if (Views.TryGetValue(s, out LevelView? view))
                view.Groups.Remove(uuid);
        }

        internal static void UnloadLevelNpcs(Session s, int levelId, IEnumerable<int> placeIds) => Unload(s, levelId, NpcType, placeIds);

        internal static void UnloadSceneObjects(Session s, int levelId, IEnumerable<int> placeIds) => Unload(s, levelId, SceneObjectType, placeIds);

        private static void Unload(Session s, int levelId, int actorType, IEnumerable<int> placeIds)
        {
            foreach (int placeId in placeIds)
            {
                Touch(s.player.BigWorldState, levelId, actorType, placeId).Loaded = false;
                s.player.Save();
                if (Views.TryGetValue(s, out LevelView? view) && view.LevelId == levelId && view.Uuids.Remove((actorType, placeId), out int uuid))
                {
                    if (actorType == NpcType)
                    {
                        BigWorldBtRuntime.OnEnemyRemoved(s, levelId, uuid);
                        BigWorldBtRuntime.ResetNpcAttribs(s, levelId, placeId);
                        RemoveClientChildren(s, view, uuid);
                    }
                    else if (actorType == SceneObjectType)
                    {
                        BigWorldMobSpawner.OnSceneObjectUnloaded(s, levelId, placeId);
                        BigWorldActionHandlers.OnSceneObjectUnloaded(s, levelId, placeId);
                    }
                    s.SendPush("XRpcCommon", BigWorldXRpc.Common("XRpcRemoveActor", BigWorldXRpc.Args(levelId, uuid, false), levelId, target: 0));
                }
            }
        }

        // A touch-collected scene object (ECollectWay.TouchTrigger): the client plays the Die state after RpcSceneObjectCollectNotify
        // and destroys the actor itself (XSceneObjectStateComponent.ChangeState Die [DUMP48 0x1E65E90], retail sends no XRpcRemoveActor
        // after a collect, babylonia.pcap 1088), so only the server's view and the persisted load state change. A later LoadSceneObject
        // (the next run) replicates it again.
        internal static void Collected(Session s, int levelId, int placeId)
        {
            Touch(s.player.BigWorldState, levelId, SceneObjectType, placeId).Loaded = false;
            s.player.Save();
            if (Views.TryGetValue(s, out LevelView? view) && view.LevelId == levelId)
                view.Uuids.Remove((SceneObjectType, placeId));
        }

        internal static bool BeScannedOverride(BigWorldPlayerState state, int levelId, int placeId) =>
            Find(state, levelId, SceneObjectType, placeId)?.BeScanned == true;

        // RpcChangeActorScannedStateNotify [BeScanned] from the controlling client (XBeScannedComponent.ChangeActorScannedState
        // with needSync): the client already applied it locally; persist it so the next enter snapshot (RepBeScannedComponent
        // CurBeScanned) keeps the object revealed. Unknown uuids and non-scene-object actors are ignored.
        internal static void SetBeScanned(Session s, int levelId, int actorUuid, bool beScanned)
        {
            if (!TryGetPlaceId(s, levelId, SceneObjectType, actorUuid, out int placeId)
                || !BigWorldModule.SceneObjectsOf(levelId).TryGetValue(placeId, out LevelSceneObjectTable? so) || so.BeScanned != 1)
                return;
            Touch(s.player.BigWorldState, levelId, SceneObjectType, placeId).BeScanned = beScanned;
            s.player.Save();
        }

        // ActorType is EActorType (1 Npc, 2 SceneObject); other types have no interactable component.
        internal static void SetInteractable(Session s, int levelId, int actorType, int placeId, bool enable)
        {
            if (actorType is not (NpcType or SceneObjectType))
                throw new InvalidDataException($"EnableActorInteractableComponent: unsupported ActorType {actorType}.");
            Touch(s.player.BigWorldState, levelId, actorType, placeId).Interactable = enable;
            s.player.Save();
            if (TryGetUuid(s, levelId, actorType, placeId, out int uuid))
                s.SendPush("XRpcComponentAction", BigWorldXRpc.ComponentAction("RpcSetInteractableCmpEnableRequest",
                    BigWorldXRpc.Args(enable), levelId, uuid, target: BigWorldXRpc.PlayerControllerId));
        }

        // Current-level convenience overloads used by the hotfix proxy, interaction handler, and Lua-facing callers.
        internal static void SetInteractable(Session s, int actorType, int placeId, bool enable) =>
            SetInteractable(s, BigWorldModule.ActiveLevelId(s), actorType, placeId, enable);

        internal static bool IsInteractable(Session s, int actorType, int placeId)
        {
            int levelId = BigWorldModule.ActiveLevelId(s);
            if (InteractableOverride(s.player.BigWorldState, levelId, actorType, placeId) is { } value)
                return value;
            return actorType switch
            {
                NpcType => BigWorldModule.LevelNpcOf(levelId, placeId)?.CanInteract == 1,
                SceneObjectType => BigWorldModule.SceneObjectsOf(levelId).TryGetValue(placeId, out var so) && so.Interactable == 1,
                _ => false,
            };
        }
    }
}
