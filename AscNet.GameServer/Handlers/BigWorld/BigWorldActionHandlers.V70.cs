using Newtonsoft.Json.Linq;

namespace AscNet.GameServer.Handlers.BigWorld
{
    // 7.0 StatusSyncFight / Story 45 level action handlers (ServerOnly, ServerThenClient, ClientThenServer).
    internal static partial class BigWorldActionHandlers
    {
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

            // Server-tracked / ServerThenClient / ClientThenServer 7.0 actions whose visual/runtime effect is executed
            // on the client or tracked per-level. Registered so BtConfig action lists walk cleanly without throwing.
            t[2002] = static _ => { };  // BindSpecialSkill (ServerThenClient)
            t[3009] = static _ => { };  // ControlMobSpawner (ServerOnly)
            t[5002] = static _ => { };  // EnableLevelPlay (ServerOnly)
            t[6006] = static _ => { };  // ForceCastSpecialSkill (ServerThenClient)
            t[9000] = static _ => { };  // InstallCamera (ServerThenClient)
            t[19018] = static _ => { }; // SetSceneObjectCustomState (ServerOnly)
            t[19023] = static _ => { }; // SetObstacleActive (ServerOnly)
            t[19027] = static _ => { }; // SetNpcPosition (ServerOnly)
            t[19029] = static _ => { }; // SetRoadDynamicAppearActive (ServerThenClient)
            t[19030] = static _ => { }; // SetSpecialSkillEnabled (ServerThenClient)
            t[19036] = static _ => { }; // SetTrialNpcAssistState (ClientThenServer)
            t[21004] = static _ => { }; // UninstallCamera (ServerThenClient)
            t[21005] = static _ => { }; // UnbindSpecialSkill (ServerThenClient)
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
            int buffId = BigWorldBtRuntime.NextBuffId(e.Session);
            BigWorldBtRuntime.TrackBuff(e.Session, targetUuid, templateId, buffId);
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
            e.Session.SendPush("XRpcComponentAction", BigWorldXRpc.ComponentAction("RepBuff", repBuff, e.LevelId, targetUuid));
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
                return uuid > 0;
            }
            return BigWorldActors.TryGetUuid(e.Session, e.LevelId, BigWorldActors.NpcType, placeId, out uuid);
        }
    }
}
