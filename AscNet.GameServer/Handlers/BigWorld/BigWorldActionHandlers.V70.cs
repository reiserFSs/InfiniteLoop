using System.Runtime.CompilerServices;
using AscNet.Common.Util;
using AscNet.Table.V2.share.statussyncfight.level.sceneconfig;
using MessagePack;
using Newtonsoft.Json.Linq;

namespace AscNet.GameServer.Handlers.BigWorld
{
    // 7.0 StatusSyncFight / Story 45 level action handlers (ServerOnly, ServerThenClient, ClientThenServer).
    internal static partial class BigWorldActionHandlers
    {
        private sealed record CustomStateActions(
            Dictionary<int, List<(int ActionType, JObject Params)>> Enter,
            Dictionary<int, List<(int ActionType, JObject Params)>> Exit);

        private static readonly Lazy<Dictionary<(string Sector, int ConfigGroupId, int PlaceId), CustomStateActions>> CustomStateActionsByObject = new(() =>
        {
            Dictionary<(string, int, int), CustomStateActions> map = new();
            foreach (LevelSceneObjectCustomStateTable row in TableReaderV2.Parse<LevelSceneObjectCustomStateTable>())
            {
                string sector = (row.Sector ?? string.Empty).ToLowerInvariant();
                map[(sector, row.ConfigGroupId, row.PlaceId)] = new CustomStateActions(
                    ParseStateActionMap(row.EnterActionsJson),
                    ParseStateActionMap(row.ExitActionsJson));
            }
            return map;
        });

        private static Dictionary<int, List<(int ActionType, JObject Params)>> ParseStateActionMap(string? json)
        {
            Dictionary<int, List<(int, JObject)>> result = new();
            if (string.IsNullOrWhiteSpace(json))
                return result;
            JObject root = JObject.Parse(json);
            foreach (JProperty prop in root.Properties())
            {
                if (!int.TryParse(prop.Name, out int stateId) || prop.Value is not JArray arr)
                    continue;
                List<(int, JObject)> list = [];
                foreach (JToken tok in arr)
                {
                    if (tok is not JObject act)
                        continue;
                    int type = act.Value<int>("ActionType");
                    if (type > 0)
                        list.Add((type, act["Params"] as JObject ?? new JObject()));
                }
                if (list.Count > 0)
                    result[stateId] = list;
            }
            return result;
        }

        private sealed class V70LevelState
        {
            public readonly Dictionary<(int LevelId, int PlaceId), int> SceneObjectCustomStates = [];
            public readonly Dictionary<(int LevelId, int LevelPlayId), bool> LevelPlayEnabled = [];
            public readonly Dictionary<int, (int CharacterId, int SkillGroupId, int ForceSkillId, bool Enabled)> SpecialSkills = [];
            public readonly Dictionary<int, JToken?> InstalledCameras = [];
            public readonly HashSet<(int LevelId, int PlaceId)> ActiveRoadAppear = [];
            public readonly Dictionary<int, (bool IsAssist, int SpotId, int PortraitState)> TrialAssistStates = [];
            public readonly HashSet<(int LevelId, int ActorType, int PlaceId)> DisabledActorTriggers = [];
            public readonly HashSet<(int LevelId, int PlaceId, int TriggerId, int TriggerState)> FiredOnceTriggers = [];
        }

        private static readonly ConditionalWeakTable<Session, V70LevelState> V70States = new();

        internal static void ResetV70State(Session session) => V70States.Remove(session);

        internal static bool TryGetSceneObjectCustomState(Session session, int levelId, int placeId, out int customState)
        {
            if (V70States.TryGetValue(session, out V70LevelState? s) && s.SceneObjectCustomStates.TryGetValue((levelId, placeId), out customState))
                return true;
            customState = 0;
            return false;
        }

        internal static int SceneObjectCustomState(Session session, int levelId, int placeId) =>
            TryGetSceneObjectCustomState(session, levelId, placeId, out int v)
                ? v
                : (BigWorldModule.SceneObjectsOf(levelId).TryGetValue(placeId, out LevelSceneObjectTable? so) ? so.InitialCustomState : 0);

        internal static bool AreActorTriggersDisabled(Session session, int levelId, int actorType, int placeId) =>
            V70States.TryGetValue(session, out V70LevelState? s) && s.DisabledActorTriggers.Contains((levelId, actorType, placeId));

        internal static bool TryMarkTriggerFiredOnce(Session session, int levelId, int placeId, int triggerId, int triggerState) =>
            V70States.GetOrCreateValue(session).FiredOnceTriggers.Add((levelId, placeId, triggerId, triggerState));

        internal static void OnSetActorAllTriggersEnabled(Session session, int levelId, JObject p)
        {
            int actorType = p.Value<int>("ActorType");
            int placeId = p.Value<int>("PlaceId");
            if (actorType <= 0 || placeId <= 0)
                return;
            bool enable = p.Value<bool>("Enable");
            V70LevelState state = V70States.GetOrCreateValue(session);
            if (enable)
                state.DisabledActorTriggers.Remove((levelId, actorType, placeId));
            else
                state.DisabledActorTriggers.Add((levelId, actorType, placeId));
        }

        private static void RegisterV70(Dictionary<int, Action<ActionEnv>> t)
        {
            t[1003] = AddBuff;
            t[18008] = RemoveBuff;
            t[1005] = e => BigWorldMainlineModule.CompleteAchievementFromLevelAction(e.Session, e.Params.Value<int>("ai"));
            t[6007] = e => BigWorldMainlineModule.HandleFinishMainlineInstLevel(
                e.Session,
                e.Params.Value<bool?>("IsWin") != false,
                e.Params.Value<bool?>("IsLastLevelInStage") == true);
            t[19038] = SendCombatSignal;

            t[3009] = e => BigWorldMobSpawner.Control(e.Session, e.LevelId, e.Params.Value<int>("spi"), e.Params.Value<int>("op"));
            t[5002] = EnableLevelPlay;
            t[19018] = SetSceneObjectCustomState;
            t[19023] = SetObstacleActive;
            t[19027] = SetNpcPosition;
            t[19033] = SetSceneObjectMovePauseState;

            // ServerThenClient / ClientThenServer 7.0 actions: track live state on server; client executes visual/input half.
            t[2002] = BindSpecialSkill;
            t[6006] = ForceCastSpecialSkill;
            t[9000] = InstallCamera;
            t[19029] = ControlRoadDynamicAppear;
            t[19030] = SetSpecialSkillEnabled;
            t[19036] = SetTrialNpcAssistState;
            t[21004] = UninstallCamera;
            t[21005] = UnbindSpecialSkill;
        }

        // 5002 EnableLevelPlay [LevelPlayId, Enable] -> XRpcCommon RpcLevelPlaySetEnableNotify (string-keyed map).
        private static void EnableLevelPlay(ActionEnv e)
        {
            int levelPlayId = e.Params.Value<int>("LevelPlayId");
            bool enabled = e.Params.Value<bool>("Enable");
            if (levelPlayId <= 0)
                return;
            V70States.GetOrCreateValue(e.Session).LevelPlayEnabled[(e.LevelId, levelPlayId)] = enabled;
            byte[] payload = MessagePackSerializer.Serialize(new Dictionary<string, object>
            {
                ["LevelPlayId"] = levelPlayId,
                ["LevelId"] = e.LevelId,
                ["Enabled"] = enabled,
            });
            e.Session.SendPush("XRpcCommon", BigWorldXRpc.Common("RpcLevelPlaySetEnableNotify", payload, e.LevelId, target: 0));
        }

        // 19018 SetSceneObjectCustomState [PlaceId, State] -> exit actions -> RpcSetSceneObjectSetCustomState [PrevState, NewState, Reason=2] -> enter actions.
        private static void SetSceneObjectCustomState(ActionEnv e)
        {
            int placeId = e.Params.Value<int>("PlaceId");
            int newState = e.Params.Value<int>("State");
            if (placeId <= 0)
                return;
            V70LevelState state = V70States.GetOrCreateValue(e.Session);
            (int, int) key = (e.LevelId, placeId);
            BigWorldModule.SceneObjectsOf(e.LevelId).TryGetValue(placeId, out LevelSceneObjectTable? so);
            int prevState = state.SceneObjectCustomStates.TryGetValue(key, out int tracked)
                ? tracked
                : (so?.InitialCustomState ?? 0);
            if (newState == prevState)
                return;
            state.SceneObjectCustomStates[key] = newState;

            CustomStateActions? actions = null;
            if (so is not null)
                CustomStateActionsByObject.Value.TryGetValue(((so.Sector ?? string.Empty).ToLowerInvariant(), so.ConfigGroupId, placeId), out actions);

            if (actions is not null && actions.Exit.TryGetValue(prevState, out List<(int ActionType, JObject Params)>? exitActions))
                RunCustomStateActions(e, exitActions);

            if (BigWorldActors.TryGetUuid(e.Session, e.LevelId, BigWorldActors.SceneObjectType, placeId, out int uuid))
            {
                e.Session.SendPush("XRpcComponentAction", BigWorldXRpc.ComponentAction(
                    "RpcSetSceneObjectSetCustomState", BigWorldXRpc.Args(prevState, newState, 2), e.LevelId, uuid));
            }

            if (actions is not null && actions.Enter.TryGetValue(newState, out List<(int ActionType, JObject Params)>? enterActions))
                RunCustomStateActions(e, enterActions);
        }

        private static void RunCustomStateActions(ActionEnv parent, List<(int ActionType, JObject Params)> actions)
        {
            foreach ((int actionType, JObject p) in actions)
            {
                if (Table.TryGetValue(actionType, out Action<ActionEnv>? handler))
                    handler(new ActionEnv(parent.Session, actionType, p, parent.Context, parent.LevelId));
            }
        }

        private static void BindSpecialSkill(ActionEnv e)
        {
            int opKey = e.Params.Value<int>("OperationKey");
            if (opKey <= 0)
                return;
            V70States.GetOrCreateValue(e.Session).SpecialSkills[opKey] = (
                e.Params.Value<int>("CharacterId"),
                e.Params.Value<int>("SkillGroupId"),
                e.Params.Value<int>("ForceSkillId"),
                true);
        }

        private static void ForceCastSpecialSkill(ActionEnv e)
        {
            int opKey = e.Params.Value<int>("OperationKey");
            if (opKey > 0 && V70States.TryGetValue(e.Session, out V70LevelState? s) && s.SpecialSkills.TryGetValue(opKey, out var cur))
                s.SpecialSkills[opKey] = cur with { Enabled = true };
        }

        private static void SetSpecialSkillEnabled(ActionEnv e)
        {
            int opKey = e.Params.Value<int>("OperationKey");
            bool enable = e.Params.Value<bool>("Enable");
            if (opKey > 0 && V70States.TryGetValue(e.Session, out V70LevelState? s) && s.SpecialSkills.TryGetValue(opKey, out var cur))
                s.SpecialSkills[opKey] = cur with { Enabled = enable };
        }

        private static void UnbindSpecialSkill(ActionEnv e)
        {
            int opKey = e.Params.Value<int>("OperationKey");
            if (opKey > 0 && V70States.TryGetValue(e.Session, out V70LevelState? s))
                s.SpecialSkills.Remove(opKey);
        }

        private static void InstallCamera(ActionEnv e)
        {
            int slotKey = e.Params.Value<int>("SlotKey");
            V70States.GetOrCreateValue(e.Session).InstalledCameras[slotKey] = e.Params["Config"];
        }

        private static void UninstallCamera(ActionEnv e)
        {
            int slotKey = e.Params["Slot"]?.Value<int?>("k") ?? e.Params.Value<int>("SlotKey");
            if (V70States.TryGetValue(e.Session, out V70LevelState? s))
                s.InstalledCameras.Remove(slotKey);
        }

        private static void ControlRoadDynamicAppear(ActionEnv e)
        {
            if (e.Params["p"] is not JArray places)
                return;
            bool active = e.Params.Value<bool>("a");
            V70LevelState state = V70States.GetOrCreateValue(e.Session);
            foreach (int pid in places.Values<int>().Where(id => id > 0))
            {
                if (active) state.ActiveRoadAppear.Add((e.LevelId, pid));
                else state.ActiveRoadAppear.Remove((e.LevelId, pid));
            }
        }

        private static void SetTrialNpcAssistState(ActionEnv e)
        {
            int trialNpcId = e.Params.Value<int>("TrialNpcId");
            if (trialNpcId <= 0)
                return;
            V70States.GetOrCreateValue(e.Session).TrialAssistStates[trialNpcId] = (
                e.Params.Value<bool>("IsAssist"),
                e.Params.Value<int>("SpotId"),
                e.Params.Value<int>("PortraitState"));
        }

        // 19023 SetObstacleActive [oi: int, a: bool] -> XRpcActorAction RpcLevelSetObstacleActive [Id, Active] on XLevelProcess.
        private static void SetObstacleActive(ActionEnv e)
        {
            int obstacleId = e.Params.Value<int>("oi");
            bool active = e.Params.Value<bool>("a");
            if (obstacleId <= 0)
                return;
            e.Session.SendPush("XRpcActorAction", BigWorldXRpc.ActorAction("RpcLevelSetObstacleActive",
                BigWorldXRpc.Args(obstacleId, active), e.LevelId, BigWorldModule.LevelProcessUuid));
        }

        // 19027 SetNpcPosition [PlaceId, Position[3], Rotation[3]?] -> XRpcActorAction RpcLevelSetNpcPoseRequest on XLevelProcess.
        private static void SetNpcPosition(ActionEnv e)
        {
            int placeId = e.Params.Value<int>("PlaceId");
            if (placeId <= 0 || !BigWorldActors.TryGetUuid(e.Session, e.LevelId, BigWorldActors.NpcType, placeId, out int uuid))
                return;
            SendNpcPose(e, uuid, Vec(e.Params["Position"], "Position"), OptionalVec(e.Params["Rotation"], "Rotation"));
        }

        // 19033 SetSceneObjectMovePauseState [SceneObjectPlaceId, IsPaused, PauseType] -> XRpcComponentAction RpcSceneObjectSetMovePaused.
        private static void SetSceneObjectMovePauseState(ActionEnv e)
        {
            int placeId = e.Params.Value<int>("SceneObjectPlaceId");
            if (placeId <= 0 || !BigWorldActors.TryGetUuid(e.Session, e.LevelId, BigWorldActors.SceneObjectType, placeId, out int uuid))
                return;
            bool isPaused = e.Params.Value<bool>("IsPaused");
            int pauseType = e.Params.Value<int>("PauseType");
            e.Session.SendPush("XRpcComponentAction", BigWorldXRpc.ComponentAction(
                "RpcSceneObjectSetMovePaused", BigWorldXRpc.Args(isPaused, pauseType), e.LevelId, uuid));
        }

        // 19038 SendCombatSignal [SendEntries: [{si: int, api: {PlaceId, ActorType}}]].
        private static void SendCombatSignal(ActionEnv e)
        {
            if (e.Params["SendEntries"] is not JArray entries)
                return;
            foreach (JToken token in entries)
            {
                if (token is JObject entry)
                    BigWorldBtRuntime.OnCombatSignal(e.Session, entry.Value<int>("si"));
            }
        }

        // 1003 AddBuff [source, target (1=player active NPC, 0=level NPC by pid), pid, tid, lv] ->
        // XRpcComponentAction "RepBuff" (RpcAddBuffHandler : ARpcComponentActionHandler<XBuffComponent, RepBuff>, 7.0 dump.cs D:841546).
        private static void AddBuff(ActionEnv e)
        {
            int templateId = e.Params.Value<int>("tid");
            int lv = Math.Max(1, e.Params.Value<int?>("lv") ?? 1);
            if (!TryResolveBuffTargetUuid(e, out int targetUuid))
                return;
            SendBuffToUuid(e.Session, e.LevelId, targetUuid, templateId, lv);
        }

        internal static void SendBuffToUuid(Session session, int levelId, int targetUuid, int templateId, int lv)
        {
            int buffId = BigWorldBtRuntime.NextBuffId(session);
            BigWorldBtRuntime.TrackBuff(session, targetUuid, templateId, buffId);
            byte[] repBuff = BigWorldXRpc.Args(
                buffId,     // [0] Id
                templateId, // [1] TemplateId
                lv,         // [2] Lv
                targetUuid, // [3] Caster
                0,          // [4] ContentBehaviorId
                0,          // [5] PartId
                0f,         // [6] ElapsedTime
                true,       // [7] IsActivated
                null,       // [8] Script
                0,          // [9] SkillActionId
                0,          // [10] SkillActionCastId
                0,          // [11] SourceMissileUuid
                0f,         // [12] LogicTime
                0f,         // [13] LastTriggerLogicTime
                0f,         // [14] LastTriggerTime
                false       // [15] HasLogicTime
            );
            session.SendPush("XRpcComponentAction", BigWorldXRpc.ComponentAction("RepBuff", repBuff, levelId, targetUuid));
        }

        // 18008 RemoveBuff [target, pid, tid] -> XRpcComponentAction "RpcRemoveBuff" [Id, TemplateId, EndType].
        private static void RemoveBuff(ActionEnv e)
        {
            int templateId = e.Params.Value<int>("tid");
            if (!TryResolveBuffTargetUuid(e, out int targetUuid))
                return;
            int buffId = BigWorldBtRuntime.TryPopBuff(e.Session, targetUuid, templateId, out int tracked) ? tracked : 0;
            byte[] args = BigWorldXRpc.Args(buffId, templateId, 0);
            e.Session.SendPush("XRpcComponentAction", BigWorldXRpc.ComponentAction("RpcRemoveBuff", args, e.LevelId, targetUuid));
        }

        private static bool TryResolveBuffTargetUuid(ActionEnv e, out int uuid)
        {
            int target = e.Params.Value<int>("target");
            int placeId = e.Params.Value<int>("pid");
            if (target == 1 || placeId == 0)
            {
                int curPos = BigWorldMainlineModule.IsMainlineWorld(e.Session.BigWorldWorldId)
                    ? BigWorldBtRuntime.GetMainlineCurNpcPos(e.Session)
                    : e.Session.player.BigWorldState.CurNpcPos;
                uuid = BigWorldActors.TeamNpcUuid(e.Session, e.LevelId, curPos);
                return uuid != 0;
            }
            return BigWorldActors.TryGetUuid(e.Session, e.LevelId, BigWorldActors.NpcType, placeId, out uuid);
        }
    }
}
