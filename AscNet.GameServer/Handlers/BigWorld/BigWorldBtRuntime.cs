using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using AscNet.Common.Util;
using AscNet.Table.V2.share.statussyncfight.quest;
using MessagePack;
using Newtonsoft.Json.Linq;

namespace AscNet.GameServer.Handlers.BigWorld
{
    // 7.0 StatusSyncFight server-side BehaviorTree runtime (StatusSyncFight.LevelManager.BehaviorTree.XBehaviorTree).
    // Drives UniverseType = 2 (BigWorldMainline / Story 45) quests from authoritative DlcQuestBt.tsv (BtConfig JSON),
    // replicating tree/node lifecycle over XRpcCommon (RepBt, RpcBtStart, RpcCreateBtNode, RpcUpdateBtNodeState,
    // RpcBtObjectiveStartUpComplete, RpcUpdateBtState, RpcDestroyBt) and executing objective/action lists via
    // BigWorldLevelActions with XLevelBt*Context launch contexts.
    internal static class BigWorldBtRuntime
    {
        internal const int BtTypeQuest = 0;

        // EBtState (7.0 dump.cs)
        private const int BtInActive = 0, BtRunning = 1, BtFinished = 4;

        // EBtNodeState (7.0 dump.cs)
        private const int NodeRunning = 1, NodeFinishingSuccess = 2, NodeFinishedSuccess = 4, NodeFinishedFailure = 5;

        // EQuestObjectiveState (7.0 dump.cs)
        private const int ObjEnter = 1, ObjScriptEnter = 2, ObjInProgress = 3, ObjScriptExit = 5, ObjFinished = 6;

        // XConfigBtNode union hashes from 7.0 QuestData_* BtConfig.
        private const int HashSequence = 849598893;
        private const int HashParallel = 1335268665;
        private const int HashAction = -2066476078;
        private const int HashSucceed = -536862316;
        private const int HashFail = -811857120;
        private const int HashObjEnterLevel = 44107815;
        private const int HashObjCheckIntVar = 889822453;
        private const int HashObjTimeOut = -266713287;
        private const int HashObjWaitCombatSignal = -134369758;
        private const int HashObjKillEnemy = 1755687393;
        private const int HashObjMobSpawnerState = 638537162;
        private const int HashObjMobSpawnerWaveState = 599451767;
        private const int HashObjDramaPlayFinish = -94602811;
        private const int HashObjUiClosed = 1485792451;
        private const int HashObjNarrativeComplete = -950308532;
        private const int HashObjReadShortMessage = 1246902855;
        private const int HashObjInteractComplete = -179331126;

        internal static readonly Lazy<Dictionary<int, DlcQuestBtTable>> QuestsById = new(() =>
            TableReaderV2.Parse<DlcQuestBtTable>().ToDictionary(r => r.Id));

        private static readonly Lazy<Dictionary<(int UniverseType, int LevelId), DlcQuestBtTable>> QuestsByLevel = new(() =>
        {
            Dictionary<(int, int), DlcQuestBtTable> map = new();
            foreach (DlcQuestBtTable row in TableReaderV2.Parse<DlcQuestBtTable>())
            {
                if (row.LevelId > 0)
                    map.TryAdd((row.UniverseType, row.LevelId), row);
            }
            return map;
        });

        private static readonly ConcurrentDictionary<int, JObject> BtConfigCache = new();

        private sealed class BtInstance
        {
            public int BtId;
            public int QuestId;
            public int BtType;
            public int LevelId;
            public int RootNodeId;
            public Dictionary<int, JObject> Nodes = new();
            public Dictionary<int, int> NodeStates = new();
            public Dictionary<int, int> ObjectiveStates = new();
            public Dictionary<int, int> SeqIndex = new();
            public Dictionary<int, int> ParallelDone = new();
            public Dictionary<int, HashSet<int>> MatchedSignals = new();
            public Dictionary<string, int> IntVars = new();
            public bool Destroyed;
        }

        private sealed class SessionState
        {
            public int NextBtId;
            public int NextBuffId;
            public readonly Dictionary<int, BtInstance> Trees = new();
            public List<int> MainlineTrialNpcIds = [];
            public int MainlineTrialAddMode;
            public int MainlineCurNpcPos;
            public readonly Dictionary<(int ActorUuid, int TemplateId), int> ActiveBuffIds = new();
        }

        private static readonly ConditionalWeakTable<Session, SessionState> States = new();

        private static SessionState StateOf(Session session) => States.GetOrCreateValue(session);

        internal static void Reset(Session session)
        {
            if (States.TryGetValue(session, out SessionState? state))
            {
                foreach (BtInstance bt in state.Trees.Values)
                    bt.Destroyed = true;
            }
            States.Remove(session);
        }

        internal static int NextBuffId(Session session) => ++StateOf(session).NextBuffId;

        internal static void TrackBuff(Session session, int actorUuid, int templateId, int buffId) =>
            StateOf(session).ActiveBuffIds[(actorUuid, templateId)] = buffId;

        internal static bool TryPopBuff(Session session, int actorUuid, int templateId, out int buffId)
        {
            SessionState state = StateOf(session);
            if (state.ActiveBuffIds.Remove((actorUuid, templateId), out buffId))
                return true;
            return false;
        }

        internal static List<int> GetMainlineTrialNpcIds(Session session) => StateOf(session).MainlineTrialNpcIds;
        internal static int GetMainlineTrialAddMode(Session session) => StateOf(session).MainlineTrialAddMode;
        internal static int GetMainlineCurNpcPos(Session session) => StateOf(session).MainlineCurNpcPos;

        internal static void SetMainlineTrialTeam(Session session, List<int> ids, int mode, int curNpcPos)
        {
            SessionState state = StateOf(session);
            state.MainlineTrialNpcIds = [.. ids];
            state.MainlineTrialAddMode = mode;
            state.MainlineCurNpcPos = curNpcPos;
        }

        internal static void ClearMainlineTrialTeam(Session session)
        {
            SessionState state = StateOf(session);
            state.MainlineTrialNpcIds = [];
            state.MainlineTrialAddMode = 0;
            state.MainlineCurNpcPos = 0;
        }

        internal static void SetMainlineCurNpcPos(Session session, int curNpcPos) =>
            StateOf(session).MainlineCurNpcPos = curNpcPos;

        // Called on RpcPlayerEnterLevelComplete when in Mainline world (UniverseType = 2).
        internal static void OnMainlineLevelEntered(Session session, int levelId)
        {
            if (!QuestsByLevel.Value.TryGetValue((BigWorldModule.UniverseTypeMainline, levelId), out DlcQuestBtTable? row))
                return;
            StartQuestBt(session, row);
        }

        internal static int StartQuestBt(Session session, DlcQuestBtTable row)
        {
            SessionState state = StateOf(session);
            // Avoid duplicating an already-running BT for the same quest on this level.
            foreach (BtInstance existing in state.Trees.Values)
            {
                if (!existing.Destroyed && existing.QuestId == row.Id && existing.LevelId == row.LevelId)
                    return existing.BtId;
            }
            // Destroy any stale BT from a previous Mainline level before starting the new one.
            foreach (BtInstance old in state.Trees.Values.Where(t => !t.Destroyed).ToList())
                DestroyTree(session, state, old);

            JObject cfg = BtConfigCache.GetOrAdd(row.Id, _ => JObject.Parse(row.BtConfig));
            int rootId = cfg.Value<int>("rni");
            JObject nodesObj = (JObject)cfg["n"]!;
            Dictionary<int, JObject> nodes = new();
            foreach (JProperty prop in nodesObj.Properties())
                nodes[int.Parse(prop.Name)] = (JObject)prop.Value;

            BtInstance bt = new()
            {
                BtId = ++state.NextBtId,
                QuestId = row.Id,
                BtType = BtTypeQuest,
                LevelId = row.LevelId,
                RootNodeId = rootId,
                Nodes = nodes,
            };
            state.Trees[bt.BtId] = bt;

            // 1. Replicate the BehaviorTree container onto the client (RepBtHandler -> ReplicateTree).
            Push(session, "RepBt", BuildRepBt(bt));
            // 2. Create root node before RpcBtStart so XBtUiShowModule.Start() finds a non-null root.
            bt.NodeStates[rootId] = NodeRunning;
            bool rootIsObjective = bt.Nodes.TryGetValue(rootId, out JObject? rootNode)
                && rootNode.Value<int>("$btHash") is not (HashSequence or HashParallel or HashAction or HashSucceed or HashFail);
            Push(session, "RpcCreateBtNode", BuildCreateBtNode(bt, rootId, NodeRunning, rootIsObjective ? ObjEnter : null));
            // 3. Start the tree (RpcBtStartHandler).
            Push(session, "RpcBtStart", BuildBtStart(bt));
            // 4. Execute root node (already created on client).
            EnterNode(session, state, bt, rootId, alreadyCreated: true);
            return bt.BtId;
        }

        internal static bool HandleXRpc(Session session, string name, byte[] args, out int code)
        {
            code = 0;
            switch (name)
            {
                case "RpcBtObjectiveCompleteRequest":
                    code = HandleObjectiveCompleteRequest(session, args);
                    return true;
                case "RpcDramaFinishNotify":
                    if (BigWorldMainlineModule.IsMainlineWorld(session.BigWorldWorldId))
                    {
                        HandleDramaFinishNotify(session, args);
                        return true;
                    }
                    return false;
                case "RpcUiClosedNotify":
                    if (BigWorldMainlineModule.IsMainlineWorld(session.BigWorldWorldId))
                    {
                        HandleSingleStringObjectiveNotify(session, args, HashObjUiClosed, "un");
                        return true;
                    }
                    return false;
                case "RpcNarrativeCompleteNotify":
                    if (BigWorldMainlineModule.IsMainlineWorld(session.BigWorldWorldId))
                    {
                        HandleSingleIntObjectiveNotify(session, args, HashObjNarrativeComplete, "ni");
                        return true;
                    }
                    return false;
                case "RpcShortMessageReadComplete":
                    if (BigWorldMainlineModule.IsMainlineWorld(session.BigWorldWorldId))
                    {
                        HandleSingleIntObjectiveNotify(session, args, HashObjReadShortMessage, "smi");
                        return true;
                    }
                    return false;
                default:
                    return false;
            }
        }

        private static void HandleDramaFinishNotify(Session session, byte[] args)
        {
            object?[] values;
            try { values = MessagePackSerializer.Deserialize<object?[]>(args, Packet.InboundOptions); }
            catch (MessagePackSerializationException) { return; }
            if (values.Length < 1 || values[0] is not string dramaName || string.IsNullOrEmpty(dramaName))
                return;
            CompleteMatchingObjective(session, HashObjDramaPlayFinish,
                node => string.Equals(node.Value<string>("dn"), dramaName, StringComparison.Ordinal));
        }

        private static void HandleSingleStringObjectiveNotify(Session session, byte[] args, int targetHash, string field)
        {
            object?[] values;
            try { values = MessagePackSerializer.Deserialize<object?[]>(args, Packet.InboundOptions); }
            catch (MessagePackSerializationException) { return; }
            if (values.Length < 1 || values[0] is not string value || string.IsNullOrEmpty(value))
                return;
            CompleteMatchingObjective(session, targetHash,
                node => string.Equals(node.Value<string>(field), value, StringComparison.Ordinal));
        }

        private static void HandleSingleIntObjectiveNotify(Session session, byte[] args, int targetHash, string field)
        {
            object?[] values;
            try { values = MessagePackSerializer.Deserialize<object?[]>(args, Packet.InboundOptions); }
            catch (MessagePackSerializationException) { return; }
            if (values.Length < 1)
                return;
            int id = BigWorldXRpc.ToInt(values[0]);
            CompleteMatchingObjective(session, targetHash, node => node.Value<int>(field) == id);
        }

        internal static void OnInteract(Session session, int targetType, int placeId, int optionId)
        {
            CompleteMatchingObjective(session, HashObjInteractComplete, node =>
            {
                if (node["ta"] is not JArray targets)
                    return false;
                foreach (JToken t in targets)
                {
                    if (t is not JObject target)
                        continue;
                    int tt = target.Value<int?>("TargetType") ?? target.Value<int?>("ActorType") ?? 0;
                    int pid = target.Value<int?>("TargetPlaceId") ?? target.Value<int?>("PlaceId") ?? 0;
                    int oid = target.Value<int?>("OptionId") ?? 0;
                    if (pid == placeId && (tt == 0 || tt == targetType) && (oid == 0 || oid == optionId))
                        return true;
                }
                return false;
            });
        }

        private static void CompleteMatchingObjective(Session session, int targetHash, Func<JObject, bool> predicate)
        {
            if (!States.TryGetValue(session, out SessionState? state))
                return;
            foreach (BtInstance bt in state.Trees.Values.Where(t => !t.Destroyed).ToList())
            {
                foreach ((int nid, int objState) in bt.ObjectiveStates.ToList())
                {
                    if (objState != ObjInProgress || !bt.Nodes.TryGetValue(nid, out JObject? node))
                        continue;
                    if (node.Value<int>("$btHash") == targetHash && predicate(node))
                        CompleteObjectiveNode(session, state, bt, nid);
                }
            }
        }

        private static int HandleObjectiveCompleteRequest(Session session, byte[] args)
        {
            if (!TryParseObjectiveCompleteRequest(args, out int btId, out int objectiveId))
                return BigWorldModule.CodeInvalidRequest;
            if (!States.TryGetValue(session, out SessionState? state)
                || !state.Trees.TryGetValue(btId, out BtInstance? bt)
                || bt.Destroyed)
                return 0; // Tree already finished/destroyed (e.g. level transition).
            CompleteObjectiveNode(session, state, bt, objectiveId);
            return 0;
        }

        internal static void OnCombatSignal(Session session, int signalId)
        {
            if (signalId <= 0 || !States.TryGetValue(session, out SessionState? state))
                return;
            foreach (BtInstance bt in state.Trees.Values.Where(t => !t.Destroyed).ToList())
            {
                foreach ((int nid, int objState) in bt.ObjectiveStates.ToList())
                {
                    if (objState != ObjInProgress || !bt.Nodes.TryGetValue(nid, out JObject? node))
                        continue;
                    if (node.Value<int>("$btHash") != HashObjWaitCombatSignal)
                        continue;
                    if (node["we"] is not JArray entries || entries.Count == 0)
                        continue;
                    bool matchedAny = false;
                    if (!bt.MatchedSignals.TryGetValue(nid, out HashSet<int>? matched))
                        bt.MatchedSignals[nid] = matched = [];
                    for (int i = 0; i < entries.Count; i++)
                    {
                        if (entries[i] is JObject entry && entry.Value<int>("si") == signalId)
                        {
                            matched.Add(i);
                            matchedAny = true;
                        }
                    }
                    if (!matchedAny)
                        continue;
                    // cm (CompleteMode): 0 = Any (complete on first matched entry), 1 = All (all entries matched).
                    int completeMode = node.Value<int?>("cm") ?? 0;
                    if (completeMode == 0 || matched.Count >= entries.Count)
                        CompleteObjectiveNode(session, state, bt, nid);
                }
            }
        }

        internal static void SetIntVar(Session session, string key, int value)
        {
            if (!States.TryGetValue(session, out SessionState? state))
                return;
            foreach (BtInstance bt in state.Trees.Values.Where(t => !t.Destroyed).ToList())
            {
                bt.IntVars[key] = value;
                foreach ((int nid, int objState) in bt.ObjectiveStates.ToList())
                {
                    if (objState != ObjInProgress || !bt.Nodes.TryGetValue(nid, out JObject? node))
                        continue;
                    if (node.Value<int>("$btHash") == HashObjCheckIntVar && CheckIntVarCondition(bt, node))
                        CompleteObjectiveNode(session, state, bt, nid);
                }
            }
        }

        // EIntCheckType (7.0 dump.cs, matching BigWorldQuestRuntime): 1 GreaterThan, 2 GreaterThanAndEquals,
        // 3 Equals, 4 LessThanAndEquals, 5 LessThan.
        private static bool CheckIntVarCondition(BtInstance bt, JObject node)
        {
            string key = node.Value<string>("k") ?? string.Empty;
            int expected = node.Value<int>("v");
            int cmp = node.Value<int>("ct");
            int actual = bt.IntVars.GetValueOrDefault(key);
            return cmp switch
            {
                1 => actual > expected,
                2 => actual >= expected,
                3 => actual == expected,
                4 => actual <= expected,
                5 => actual < expected,
                _ => false,
            };
        }

        private static void EnterNode(Session session, SessionState state, BtInstance bt, int nodeId, bool alreadyCreated = false)
        {
            if (bt.Destroyed || !bt.Nodes.TryGetValue(nodeId, out JObject? node))
                return;
            int hash = node.Value<int>("$btHash");
            bt.NodeStates[nodeId] = NodeRunning;

            bool isObjective = hash is not (HashSequence or HashParallel or HashAction or HashSucceed or HashFail);
            if (isObjective)
                bt.ObjectiveStates[nodeId] = ObjEnter;

            if (!alreadyCreated)
                Push(session, "RpcCreateBtNode", BuildCreateBtNode(bt, nodeId, NodeRunning, isObjective ? ObjEnter : null));

            switch (hash)
            {
                case HashSequence:
                {
                    List<int> children = ChildrenOf(node);
                    if (children.Count == 0)
                    {
                        FinishNode(session, state, bt, nodeId, NodeFinishedSuccess);
                        return;
                    }
                    bt.SeqIndex[nodeId] = 0;
                    EnterNode(session, state, bt, children[0]);
                    return;
                }
                case HashParallel:
                {
                    List<int> children = ChildrenOf(node);
                    if (children.Count == 0)
                    {
                        FinishNode(session, state, bt, nodeId, NodeFinishedSuccess);
                        return;
                    }
                    bt.ParallelDone[nodeId] = 0;
                    foreach (int child in children)
                    {
                        if (bt.Destroyed)
                            return;
                        EnterNode(session, state, bt, child);
                    }
                    return;
                }
                case HashAction or HashSucceed or HashFail:
                {
                    JArray actions = node["ac"] as JArray ?? new JArray();
                    int levelId = NodeLevelId(bt, node);
                    LevelActionContext ctx = hash switch
                    {
                        HashSucceed => new BtSucceedActionContext(bt.BtId, bt.QuestId, bt.BtType, nodeId, levelId),
                        HashFail => new BtFailActionContext(bt.BtId, bt.QuestId, bt.BtType, nodeId, levelId),
                        _ => new BtActionNodeContext(bt.BtId, bt.QuestId, bt.BtType, nodeId, levelId),
                    };
                    int finalState = hash == HashFail ? NodeFinishedFailure : NodeFinishedSuccess;
                    BigWorldLevelActions.Run(session, actions, ctx, () => FinishNode(session, state, bt, nodeId, finalState));
                    return;
                }
                default:
                {
                    // Objective node: ScriptEnter -> enteac -> InProgress + StartUpComplete -> wait for completion -> ScriptExit -> exitac -> Finished.
                    bt.ObjectiveStates[nodeId] = ObjScriptEnter;
                    Push(session, "RpcUpdateBtNodeState", BuildUpdateBtNodeState(bt, nodeId, NodeRunning, ObjScriptEnter));
                    JArray enterActions = node["enteac"] as JArray ?? new JArray();
                    int levelId = NodeLevelId(bt, node);
                    BigWorldLevelActions.Run(session, enterActions,
                        new BtObjectiveActionContext(bt.BtId, bt.QuestId, bt.BtType, nodeId, ObjScriptEnter, levelId),
                        () => OnObjectiveEnterDone(session, state, bt, nodeId));
                    return;
                }
            }
        }

        private static void OnObjectiveEnterDone(Session session, SessionState state, BtInstance bt, int nodeId)
        {
            if (bt.Destroyed || bt.ObjectiveStates.GetValueOrDefault(nodeId) != ObjScriptEnter)
                return;
            bt.ObjectiveStates[nodeId] = ObjInProgress;
            Push(session, "RpcUpdateBtNodeState", BuildUpdateBtNodeState(bt, nodeId, NodeRunning, ObjInProgress));
            Push(session, "RpcBtObjectiveStartUpComplete", BuildObjectiveStartUpComplete(bt, nodeId));

            if (!bt.Nodes.TryGetValue(nodeId, out JObject? node))
                return;
            int hash = node.Value<int>("$btHash");
            if (hash == HashObjEnterLevel && node.Value<int>("tli") == BigWorldModule.ActiveLevelId(session))
            {
                CompleteObjectiveNode(session, state, bt, nodeId);
                return;
            }
            if (hash == HashObjCheckIntVar && CheckIntVarCondition(bt, node))
            {
                CompleteObjectiveNode(session, state, bt, nodeId);
                return;
            }
            if (hash == HashObjTimeOut)
            {
                float seconds = node.Value<float>("ti");
                if (seconds <= 0f)
                {
                    CompleteObjectiveNode(session, state, bt, nodeId);
                }
                else
                {
                    BigWorldLevelActions.Schedule(TimeSpan.FromSeconds(seconds), () =>
                    {
                        if (!session.IsAuthenticated || session.player is null)
                            return;
                        lock (Session.GetPlayerOperationLock(session.player.PlayerData.Id))
                        {
                            if (!bt.Destroyed && bt.ObjectiveStates.GetValueOrDefault(nodeId) == ObjInProgress)
                                CompleteObjectiveNode(session, state, bt, nodeId);
                        }
                    });
                }
            }
        }

        private static void CompleteObjectiveNode(Session session, SessionState state, BtInstance bt, int nodeId)
        {
            if (bt.Destroyed || bt.ObjectiveStates.GetValueOrDefault(nodeId) != ObjInProgress || !bt.Nodes.TryGetValue(nodeId, out JObject? node))
                return;
            bt.NodeStates[nodeId] = NodeFinishingSuccess;
            bt.ObjectiveStates[nodeId] = ObjScriptExit;
            Push(session, "RpcUpdateBtNodeState", BuildUpdateBtNodeState(bt, nodeId, NodeFinishingSuccess, ObjScriptExit));

            JArray exitActions = node["exitac"] as JArray ?? new JArray();
            int levelId = NodeLevelId(bt, node);
            BigWorldLevelActions.Run(session, exitActions,
                new BtObjectiveActionContext(bt.BtId, bt.QuestId, bt.BtType, nodeId, ObjScriptExit, levelId),
                () => OnObjectiveExitDone(session, state, bt, nodeId));
        }

        private static void OnObjectiveExitDone(Session session, SessionState state, BtInstance bt, int nodeId)
        {
            if (bt.Destroyed || bt.ObjectiveStates.GetValueOrDefault(nodeId) != ObjScriptExit)
                return;
            bt.ObjectiveStates[nodeId] = ObjFinished;
            FinishNode(session, state, bt, nodeId, NodeFinishedSuccess, ObjFinished);
        }

        private static void FinishNode(Session session, SessionState state, BtInstance bt, int nodeId, int nodeState, int? objectiveState = null)
        {
            if (bt.Destroyed || !bt.Nodes.TryGetValue(nodeId, out JObject? node))
                return;
            bt.NodeStates[nodeId] = nodeState;
            Push(session, "RpcUpdateBtNodeState", BuildUpdateBtNodeState(bt, nodeId, nodeState, objectiveState));

            if (nodeId == bt.RootNodeId)
            {
                DestroyTree(session, state, bt);
                return;
            }
            int parentId = node.Value<int>("pi");
            if (parentId <= 0 || !bt.Nodes.TryGetValue(parentId, out JObject? parent) || bt.NodeStates.GetValueOrDefault(parentId) != NodeRunning)
                return;

            int parentHash = parent.Value<int>("$btHash");
            if (parentHash == HashSequence)
            {
                if (nodeState == NodeFinishedFailure)
                {
                    FinishNode(session, state, bt, parentId, NodeFinishedFailure);
                    return;
                }
                List<int> children = ChildrenOf(parent);
                int nextIdx = bt.SeqIndex.GetValueOrDefault(parentId) + 1;
                if (nextIdx < children.Count)
                {
                    bt.SeqIndex[parentId] = nextIdx;
                    EnterNode(session, state, bt, children[nextIdx]);
                }
                else
                {
                    FinishNode(session, state, bt, parentId, NodeFinishedSuccess);
                }
            }
            else if (parentHash == HashParallel)
            {
                List<int> children = ChildrenOf(parent);
                int need = parent.Value<int?>("ncc") is > 0 and var n ? n : children.Count;
                int done = bt.ParallelDone.GetValueOrDefault(parentId) + 1;
                bt.ParallelDone[parentId] = done;
                if (done >= need)
                    FinishNode(session, state, bt, parentId, NodeFinishedSuccess);
            }
        }

        private static void DestroyTree(Session session, SessionState state, BtInstance bt)
        {
            if (bt.Destroyed)
                return;
            bt.Destroyed = true;
            state.Trees.Remove(bt.BtId);
            Push(session, "RpcUpdateBtState", BuildUpdateBtState(bt, BtFinished));
            Push(session, "RpcDestroyBt", BuildDestroyBt(bt));
        }

        private static List<int> ChildrenOf(JObject node) =>
            node["chs"] is JArray arr ? arr.Values<int>().ToList() : [];

        private static int NodeLevelId(BtInstance bt, JObject node) =>
            node.Value<int?>("li") is > 0 and var li ? li : bt.LevelId;

        private static void Push(Session session, string rpcName, byte[] content) =>
            session.SendPush("XRpcCommon", BigWorldXRpc.Common(rpcName, content, 0));

        #region Wire Builders (7.0 dump.cs StatusSyncFight.LevelManager.BehaviorTree)

        private static void WriteBtKey(ref MessagePackWriter w, BtInstance bt)
        {
            w.WriteMapHeader(3);
            w.Write("i"); BigWorldXRpc.WriteInt(ref w, bt.BtId);
            w.Write("hi"); BigWorldXRpc.WriteInt(ref w, bt.QuestId);
            w.Write("t"); BigWorldXRpc.WriteInt(ref w, bt.BtType);
        }

        // RepBt {i, s, nrs, fnis, ctx = XLevelLogicLaunchQuestContext {QuestId, ObjectiveId, ObjectiveState}}
        private static byte[] BuildRepBt(BtInstance bt) => BigWorldModule.Pack((ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(5);
            w.Write("i"); BigWorldXRpc.WriteInt(ref w, bt.BtId);
            w.Write("s"); BigWorldXRpc.WriteInt(ref w, BtInActive);
            w.Write("nrs"); w.WriteMapHeader(0);
            w.Write("fnis"); w.WriteArrayHeader(0);
            w.Write("ctx");
            w.Write("XLevelLogicLaunchQuestContext");
            w.WriteMapHeader(3);
            w.Write("QuestId"); BigWorldXRpc.WriteInt(ref w, bt.QuestId);
            w.Write("ObjectiveId"); BigWorldXRpc.WriteInt(ref w, 0);
            w.Write("ObjectiveState"); BigWorldXRpc.WriteInt(ref w, 0);
        });

        private static byte[] BuildBtStart(BtInstance bt) => BigWorldModule.Pack((ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(1);
            w.Write("i"); WriteBtKey(ref w, bt);
        });

        private static byte[] BuildCreateBtNode(BtInstance bt, int nodeId, int nodeState, int? objectiveState) => BigWorldModule.Pack((ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(2);
            w.Write("bk"); WriteBtKey(ref w, bt);
            w.Write("n");
            w.WriteMapHeader(3);
            w.Write("i"); BigWorldXRpc.WriteInt(ref w, nodeId);
            w.Write("s"); BigWorldXRpc.WriteInt(ref w, nodeState);
            w.Write("obj");
            if (objectiveState is { } os)
            {
                w.WriteMapHeader(3);
                w.Write("s"); BigWorldXRpc.WriteInt(ref w, os);
                w.Write("p"); w.WriteNil();
                w.Write("npi"); w.WriteMapHeader(0);
            }
            else
            {
                w.WriteNil();
            }
        });

        private static byte[] BuildUpdateBtNodeState(BtInstance bt, int nodeId, int nodeState, int? objectiveState) => BigWorldModule.Pack((ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(4);
            w.Write("bk"); WriteBtKey(ref w, bt);
            w.Write("ni"); BigWorldXRpc.WriteInt(ref w, nodeId);
            w.Write("s"); BigWorldXRpc.WriteInt(ref w, nodeState);
            w.Write("objs");
            if (objectiveState is { } os) BigWorldXRpc.WriteInt(ref w, os);
            else w.WriteNil();
        });

        private static byte[] BuildObjectiveStartUpComplete(BtInstance bt, int objectiveId) => BigWorldModule.Pack((ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(2);
            w.Write("k"); WriteBtKey(ref w, bt);
            w.Write("oi"); BigWorldXRpc.WriteInt(ref w, objectiveId);
        });

        private static byte[] BuildUpdateBtState(BtInstance bt, int btState) => BigWorldModule.Pack((ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(2);
            w.Write("i"); WriteBtKey(ref w, bt);
            w.Write("s"); BigWorldXRpc.WriteInt(ref w, btState);
        });

        private static byte[] BuildDestroyBt(BtInstance bt) => BigWorldModule.Pack((ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(1);
            w.Write("i"); WriteBtKey(ref w, bt);
        });

        // RpcBtObjectiveCompleteRequest {k: RpcBtKey{i, hi, t}, oi: int}
        private static bool TryParseObjectiveCompleteRequest(byte[] args, out int btId, out int objectiveId)
        {
            btId = objectiveId = 0;
            try
            {
                MessagePackReader reader = new(args);
                bool haveKey = false, haveObj = false;
                for (int n = reader.ReadMapHeader(); n > 0; n--)
                {
                    switch (reader.ReadString())
                    {
                        case "k":
                            for (int kn = reader.ReadMapHeader(); kn > 0; kn--)
                            {
                                if (reader.ReadString() == "i") { btId = reader.ReadInt32(); haveKey = true; }
                                else reader.Skip();
                            }
                            break;
                        case "oi":
                            objectiveId = reader.ReadInt32();
                            haveObj = true;
                            break;
                        default:
                            reader.Skip();
                            break;
                    }
                }
                return haveKey && haveObj;
            }
            catch (Exception ex) when (ex is MessagePackSerializationException or EndOfStreamException or InvalidOperationException)
            {
                return false;
            }
        }

        #endregion
    }
}
