using AscNet.Common.Database;
using AscNet.Common.Util;
using AscNet.Common.MsgPack;
using AscNet.Table.V2.share.statussyncfight.level.sceneconfig;
using MessagePack;
using Newtonsoft.Json.Linq;

namespace AscNet.GameServer.Handlers.BigWorld
{
    // RpcPlayerInteractRequest: collectables, interactive scene objects with option action lists (elevators) and level NPCs.
    internal static partial class BigWorldModule
    {
        private const int NpcActorType = 1;         // EActorType.Npc
        private const int SceneObjectActorType = 2; // EActorType.SceneObject
        private const int TeleportPlayerActionType = 20000; // ELevelActionType.TeleportPlayer

        // Native option config (XTableInteractOption of every level NPC / scene object InteractableComponent, imported by
        // Scripts/import_bigworld_scene_objects_4_7.py): levelId -> (actorType, placeId) -> optionId -> option.
        // Level.ConfigGroups and DeferredConfigGroups both belong to the level (deferred ones are loaded by quest actions).
        private static readonly Lazy<Dictionary<int, Dictionary<(int ActorType, int PlaceId), Dictionary<int, LevelInteractOptionTable>>>> InteractOptionsByLevel = new(() =>
        {
            ILookup<(string, int), LevelInteractOptionTable> byGroup = TableReaderV2.Parse<LevelInteractOptionTable>().ToLookup(row => (row.Sector, row.ConfigGroupId));
            return Levels.Value.Values.ToDictionary(
                level => level.Id,
                level => level.ConfigGroups.Concat(level.DeferredConfigGroups).SelectMany(groupId => byGroup[GroupKey(level, groupId)])
                    .GroupBy(row => (row.ActorType, row.PlaceId))
                    .ToDictionary(group => group.Key, group => group.GroupBy(row => row.OptionId).ToDictionary(o => o.Key, o => o.First())));
        });

        // The interact options a level actor accepts (null = none configured: any option id is taken).
        internal static IReadOnlyDictionary<int, LevelInteractOptionTable>? InteractOptionsOf(int levelId, int actorType, int placeId) =>
            InteractOptionsByLevel.Value.GetValueOrDefault(levelId)?.GetValueOrDefault((actorType, placeId));

        // Parsed CompleteActionList per option row (JSON of the row's Config column).
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<LevelInteractOptionTable, JArray> OptionActions = new();

        private static JArray CompleteActionList(LevelInteractOptionTable option) => OptionActions.GetOrAdd(option, row =>
            string.IsNullOrEmpty(row.Config) ? [] : JObject.Parse(row.Config)["CompleteActionList"] as JArray ?? []);

        private static bool LevelHasNpc(int levelId, int placeId) =>
            Levels.Value.TryGetValue(levelId, out AscNet.Table.V2.share.statussyncfight.level.LevelTable? level)
            && level.ConfigGroups.Concat(level.DeferredConfigGroups).Any(groupId => LevelNpcsByGroup.Value[GroupKey(level, groupId)].Any(npc => npc.PlaceId == placeId));

        // RpcPlayerInteractRequest [PlayerId, PlayerControllerId, LauncherUUID, TargetUUID, TargetPlaceId,
        // TargetType:EActorType, LevelId, OptionId] (dump.cs D:735988).
        // Retail order: [collect reward push] -> RpcNpcInteractStartNotify -> [XRpcActorAction TeleportResetOnGround ->
        // RpcLevelActionClientExecute (option actions, client Finish)] -> RpcNpcInteractFinishNotify -> quest OnInteract.
        // AscNet policy: retail answers the request between Start and the action list; here the response follows every push
        // (the client handles pushes independently of the response).
        private static int HandlePlayerInteract(Session session, byte[] argsPayload)
        {
            object?[] args;
            int playerId, launcherController, launcherUuid, targetUuid, placeId, targetType, levelId, optionId;
            try
            {
                args = MessagePackSerializer.Deserialize<object?[]>(argsPayload, Packet.InboundOptions);
                if (args.Length < 8)
                    return CodeInvalidRequest;
                playerId = BigWorldXRpc.ToInt(args[0]);
                launcherController = BigWorldXRpc.ToInt(args[1]);
                launcherUuid = BigWorldXRpc.ToInt(args[2]);
                targetUuid = BigWorldXRpc.ToInt(args[3]);
                placeId = BigWorldXRpc.ToInt(args[4]);
                targetType = BigWorldXRpc.ToInt(args[5]);
                levelId = BigWorldXRpc.ToInt(args[6]);
                optionId = BigWorldXRpc.ToInt(args[7]);
            }
            catch (MessagePackSerializationException)
            {
                return CodeInvalidRequest;
            }
            bool isMainline = BigWorldMainlineModule.IsMainlineWorld(session.BigWorldWorldId);
            if (playerId != session.player.PlayerData.Id || levelId != ActiveLevelId(session))
                return CodeInvalidRequest;
            // The launcher is one of the player's own NPC actors (including a standing PlayerSelfNpc outside TeamUuids).
            if (!BigWorldActors.IsPlayerTeamUuid(session, levelId, launcherUuid))
                return CodeInvalidRequest;

            LevelSceneObjectTable? sceneObject = null;
            if (targetType == SceneObjectActorType)
            {
                if (!SceneObjectsOf(levelId).TryGetValue(placeId, out sceneObject))
                    return CodeInvalidRequest;
            }
            else if (targetType != NpcActorType || !LevelHasNpc(levelId, placeId))
                return CodeInvalidRequest;
            if (!BigWorldActors.IsInteractable(session, targetType, placeId))
                return CodeInvalidRequest;

            // An actor with configured options only accepts one of them; one without (chests, plain teleporters) takes any.
            LevelInteractOptionTable? option = null;
            if (InteractOptionsByLevel.Value[levelId].TryGetValue((targetType, placeId), out Dictionary<int, LevelInteractOptionTable>? options)
                && !options.TryGetValue(optionId, out option))
                return CodeInvalidRequest;

            if (sceneObject is not null)
            {
                List<RewardGoods>? rewards = CollectSceneObject(session, levelId, placeId, targetUuid);
                if (rewards is not null)
                    session.SendPush("XRpcComponentAction", BigWorldXRpc.ComponentAction("RpcSceneObjectCollectNotify",
                        BigWorldXRpc.Args(rewards), levelId, targetUuid));
                // CollectSceneObject objectives count the interaction itself: a reward claimed in an earlier visit still completes them.
                if (!isMainline)
                    BigWorldQuestRuntime.OnSceneObjectCollected(session, levelId, placeId);
                if (sceneObject.IsTeleporter == 1 && ActivateTeleporter(session, levelId, placeId))
                    session.SendPush("XRpcComponentAction", BigWorldXRpc.ComponentAction("RpcActiveTeleporterNotify",
                        BigWorldXRpc.Args(), levelId, targetUuid));
            }

            // RpcNpcInteractStartNotify [TargetUUID, TargetPlaceId, TargetType, OptionId]; retail sends both without a level id.
            session.SendPush("XRpcCommon", BigWorldXRpc.Common("RpcNpcInteractStartNotify",
                BigWorldXRpc.Args(targetUuid, placeId, targetType, optionId), 0));
            void Finish()
            {
                // 7.0 RpcNpcInteractFinishNotify [FinishKind: EInteractFinishKind (0 = Completed, 1 = Aborted)].
                session.SendPush("XRpcCommon", BigWorldXRpc.Common("RpcNpcInteractFinishNotify", BigWorldXRpc.Args((byte)0), 0));
                if (isMainline)
                    BigWorldBtRuntime.OnInteract(session, targetType, placeId, optionId);
                else
                    BigWorldQuestRuntime.OnInteract(session, targetType, placeId, optionId);
            }

            JArray actions = option is null ? [] : CompleteActionList(option);
            if (actions.Count == 0)
            {
                Finish();
                return 0;
            }
            // Retail resets the player NPC onto the ground before every teleporting option (elevators: 3 of 3 captured);
            // AscNet [INF]: the rule is "the list contains TeleportPlayer".
            if (actions.Any(action => (int?)action["ActionType"] == TeleportPlayerActionType))
                session.SendPush("XRpcActorAction", BigWorldXRpc.ActorAction("XRpcTeleportResetOnGroundRequest", BigWorldXRpc.Args(), levelId, launcherUuid));
            BigWorldLevelActions.Run(session, actions,
                new ActorInteractActionContext(launcherUuid, launcherController, targetType, placeId, levelId, optionId), Finish);
            return 0;
        }

        private const int TouchTriggerCollectWay = 2; // ECollectWay.TouchTrigger
        private const int TriggerStateEnter = 1;      // ETriggerState.Enter
        private const int TriggerStateExit = 2;       // ETriggerState.Exit
        private const int TriggerLogicOnceInLevel = 2; // ETriggerActionLogicType.OnceInLevel

        private sealed record SceneObjectTriggerConfig(
            int TouchType,
            int EnterLogicType,
            JObject? EnterCondition,
            JArray? EnterActions,
            int ExitLogicType,
            JObject? ExitCondition,
            JArray? ExitActions);

        private static readonly Lazy<Dictionary<(int LevelId, int PlaceId, int TriggerId), SceneObjectTriggerConfig>> SceneObjectTriggersByLevel = new(() =>
        {
            ILookup<(string, int), LevelSceneObjectTriggerTable> byGroup = TableReaderV2.Parse<LevelSceneObjectTriggerTable>()
                .ToLookup(row => ((row.Sector ?? string.Empty).ToLowerInvariant(), row.ConfigGroupId));
            var exitCondProp = typeof(LevelSceneObjectTriggerTable).GetProperty("ExitConditionJson");
            Dictionary<(int, int, int), SceneObjectTriggerConfig> map = new();
            foreach (var level in Levels.Value.Values)
            {
                string sector = (level.SectorName ?? string.Empty).ToLowerInvariant();
                foreach (int cfgGroupId in level.ConfigGroups.Concat(level.DeferredConfigGroups))
                {
                    foreach (LevelSceneObjectTriggerTable row in byGroup[(sector, cfgGroupId)])
                    {
                        JObject? enterCond = string.IsNullOrWhiteSpace(row.EnterConditionJson) ? null : JObject.Parse(row.EnterConditionJson);
                        JArray? enterAct = string.IsNullOrWhiteSpace(row.EnterActionsJson) ? null : JArray.Parse(row.EnterActionsJson);
                        string? exitCondStr = exitCondProp?.GetValue(row) as string;
                        JObject? exitCond = string.IsNullOrWhiteSpace(exitCondStr) ? null : JObject.Parse(exitCondStr);
                        JArray? exitAct = string.IsNullOrWhiteSpace(row.ExitActionsJson) ? null : JArray.Parse(row.ExitActionsJson);
                        if (enterAct is { Count: > 0 } || exitAct is { Count: > 0 })
                        {
                            map[(level.Id, row.PlaceId, row.TriggerId)] = new SceneObjectTriggerConfig(
                                row.TouchType, row.EnterLogicType, enterCond, enterAct, row.ExitLogicType, exitCond, exitAct);
                        }
                    }
                }
            }
            return map;
        });

        private static bool EvaluateTriggerConditionGroup(Session session, int levelId, JObject? group)
        {
            if (group is null || group["ConditionLists"] is not JArray lists || lists.Count == 0)
                return true;
            bool isOrGroup = group.Value<int>("LogicOp") == 1;
            bool anyEvaluated = false;
            foreach (JToken listTok in lists)
            {
                if (listTok is not JObject listObj || listObj["Conditions"] is not JArray conds || conds.Count == 0)
                    continue;
                anyEvaluated = true;
                bool isOr = listObj.Value<int>("LogicOp") == 1;
                bool listResult = !isOr;
                foreach (JToken condTok in conds)
                {
                    if (condTok is not JObject c)
                        continue;
                    int condType = c.Value<int>("CondType");
                    JObject? cp = c["Params"] as JObject;
                    bool raw = condType switch
                    {
                        15 => BigWorldActionHandlers.SceneObjectCustomState(session, levelId, cp?.Value<int>("SceneObjectPlaceId") ?? 0)
                              == (cp?.Value<int>("CustomStateId") ?? 0),
                        27 => BigWorldConditionService.Check(session.player, cp?.Value<int>("ConditionId") ?? 0),
                        31 => BigWorldBtRuntime.IsAnyObjectiveInProgress(
                            session,
                            cp?.Value<int>("LevelPlayId") ?? 0,
                            cp?["ObjectiveIds"] is JArray ids ? ids.Values<int>() : []),
                        _ => false,
                    };
                    bool res = c.Value<bool>("InvertResult") ? !raw : raw;
                    if (isOr && res) { listResult = true; break; }
                    if (!isOr && !res) { listResult = false; break; }
                }
                if (isOrGroup && listResult)
                    return true;
                if (!isOrGroup && !listResult)
                    return false;
            }
            return !anyEvaluated || !isOrGroup;
        }

        private static readonly Lazy<Dictionary<(int LevelId, int PlaceId, int ActionGroupIndex), JArray>> SceneObjectConditionActionsByLevel = new(() =>
        {
            ILookup<(string, int), LevelSceneObjectConditionActionTable> byGroup = TableReaderV2.Parse<LevelSceneObjectConditionActionTable>()
                .ToLookup(row => ((row.Sector ?? string.Empty).ToLowerInvariant(), row.ConfigGroupId));
            Dictionary<(int, int, int), JArray> map = new();
            foreach (var level in Levels.Value.Values)
            {
                string sector = (level.SectorName ?? string.Empty).ToLowerInvariant();
                foreach (int cfgGroupId in level.ConfigGroups.Concat(level.DeferredConfigGroups))
                {
                    foreach (LevelSceneObjectConditionActionTable row in byGroup[(sector, cfgGroupId)])
                    {
                        if (!string.IsNullOrWhiteSpace(row.ActionsJson))
                            map[(level.Id, row.PlaceId, row.ActionGroupIndex)] = JArray.Parse(row.ActionsJson);
                    }
                }
            }
            return map;
        });

        // RpcSceneObjectConditionActionExecuteRequest [ActionGroupIndex] (7.0 XSceneObjectConditionActionComponent):
        // client evaluates local ConditionActionComp conditions (e.g. Level 100105 PlaceId 140000005 input toggle)
        // and asks the server to execute ActionGroupList[ActionGroupIndex].ActionList.
        private static void HandleSceneObjectConditionActionExecute(Session session, byte[] argsPayload, int levelId, int actorUuid)
        {
            object?[] args;
            try { args = MessagePackSerializer.Deserialize<object?[]>(argsPayload, Packet.InboundOptions); }
            catch (MessagePackSerializationException) { return; }
            if (args.Length < 1 || levelId != ActiveLevelId(session))
                return;
            int actionGroupIndex = BigWorldXRpc.ToInt(args[0]);
            if (actionGroupIndex < 0
                || !BigWorldActors.TryGetPlaceId(session, levelId, BigWorldActors.SceneObjectType, actorUuid, out int placeId)
                || !SceneObjectConditionActionsByLevel.Value.TryGetValue((levelId, placeId, actionGroupIndex), out JArray? actions)
                || actions.Count == 0)
                return;
            BigWorldLevelActions.Run(
                session,
                actions,
                new SceneObjectConditionActionContext(levelId, placeId, actionGroupIndex),
                () => { });
        }

        // RpcTriggerInteractNotify [TouchType:ETriggerTouchType, SourceActorId, TriggerId, TriggerState, SourceControllerId] (dump.cs
        // RpcTriggerInteractNotify): the client simulates the XTriggerComponent of the envelope's scene object and reports each
        // enter/exit of its controlled NPC (live: Space Leap cogs, [2, npc, 1, 1|2, 1] on actor <cog uuid>). The server decides what the
        // touch means: a reward-less TouchTrigger collectable (jumper coin) is collected once (RpcSceneObjectCollectNotify -> the client's
        // XSceneObjectCollectableComponent plays Die and destroys it, XSceneObjectStateComponent.ChangeState [DUMP48 0x1E4A0E0/0x1E65E90]),
        // then the step statistics count the collect / trigger enter (BigWorldQuestRuntime.Statistics).
        // For server-owned scene objects with TriggerEnterActionGroup / TriggerExitActionGroup (LevelSceneObjectTrigger.tsv),
        // executes the trigger's action list under XLevelLogicLaunchActorTriggerContext (7.0 Story 45 tunnel/BGM/caption/teleport triggers).
        private static void HandleTriggerInteractNotify(Session session, byte[] argsPayload, int levelId, int actorUuid)
        {
            object?[] args;
            try { args = MessagePackSerializer.Deserialize<object?[]>(argsPayload, Packet.InboundOptions); }
            catch (MessagePackSerializationException) { return; }
            bool isMainline = BigWorldMainlineModule.IsMainlineWorld(session.BigWorldWorldId);
            int activeCurPos = isMainline ? BigWorldBtRuntime.GetMainlineCurNpcPos(session) : session.player.BigWorldState.CurNpcPos;
            if (args.Length < 5 || levelId != ActiveLevelId(session))
                return;
            int touchType = BigWorldXRpc.ToInt(args[0]);
            int sourceActorUuid = BigWorldXRpc.ToInt(args[1]);
            int triggerId = BigWorldXRpc.ToInt(args[2]);
            int triggerState = BigWorldXRpc.ToInt(args[3]);
            if (triggerState is not (TriggerStateEnter or TriggerStateExit)
                || sourceActorUuid != BigWorldActors.ActivePlayerNpcUuid(session, levelId, activeCurPos)
                || !BigWorldActors.TryGetPlaceId(session, levelId, BigWorldActors.SceneObjectType, actorUuid, out int placeId)
                || !SceneObjectsOf(levelId).TryGetValue(placeId, out LevelSceneObjectTable? sceneObject))
                return;

            if (triggerState == TriggerStateEnter)
            {
                if (sceneObject.CollectWay == TouchTriggerCollectWay && sceneObject.CollectRewardId <= 0)
                {
                    BigWorldActors.Collected(session, levelId, placeId);
                    session.SendPush("XRpcComponentAction", BigWorldXRpc.ComponentAction("RpcSceneObjectCollectNotify",
                        BigWorldXRpc.Args(new List<RewardGoods>()), levelId, actorUuid));
                    if (!isMainline)
                    {
                        BigWorldQuestRuntime.OnSceneObjectBeCollected(session, levelId, sceneObject.CollectableType);
                        BigWorldQuestRuntime.OnSceneObjectCollected(session, levelId, placeId);
                    }
                }
                if (!isMainline)
                    BigWorldQuestRuntime.OnPlayerEnterTrigger(session, levelId, placeId, triggerId);
                if (!BigWorldActionHandlers.AreActorTriggersDisabled(session, levelId, BigWorldActors.SceneObjectType, placeId))
                    BigWorldBtRuntime.OnPlayerEnterTrigger(session, levelId, BigWorldActors.SceneObjectType, placeId, triggerId);
            }

            if (sceneObject.IsOnlyClient != 1
                && !BigWorldActionHandlers.AreActorTriggersDisabled(session, levelId, BigWorldActors.SceneObjectType, placeId)
                && SceneObjectTriggersByLevel.Value.TryGetValue((levelId, placeId, triggerId), out SceneObjectTriggerConfig? triggerCfg)
                && (triggerCfg.TouchType <= 0 || touchType == triggerCfg.TouchType))
            {
                int logicType = triggerState == TriggerStateEnter ? triggerCfg.EnterLogicType : triggerCfg.ExitLogicType;
                JArray? actions = triggerState == TriggerStateEnter ? triggerCfg.EnterActions : triggerCfg.ExitActions;
                JObject? condition = triggerState == TriggerStateEnter ? triggerCfg.EnterCondition : triggerCfg.ExitCondition;
                if (actions is { Count: > 0 }
                    && EvaluateTriggerConditionGroup(session, levelId, condition)
                    && (logicType != TriggerLogicOnceInLevel
                        || BigWorldActionHandlers.TryMarkTriggerFiredOnce(session, levelId, placeId, triggerId, triggerState)))
                {
                    BigWorldLevelActions.Run(
                        session,
                        actions,
                        new ActorTriggerActionContext(sourceActorUuid, BigWorldActors.SceneObjectType, placeId, levelId, triggerId, triggerState),
                        () => { });
                }
            }
        }
    }
}
