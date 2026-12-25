using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.Table.V2.share.statussyncfight.level;
using AscNet.Table.V2.share.statussyncfight.levelplay;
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
        internal const int BtTypeLevelPlay = 1;

        // ELevelPlayState (7.0 dump.cs)
        internal const int LevelPlayNone = 0, LevelPlayReady = 1, LevelPlayActivating = 2, LevelPlayRunning = 3, LevelPlayDeactivating = 4, LevelPlayCompleted = 5;

        // EBtState (7.0 dump.cs)
        internal const int BtInActive = 0, BtRunning = 1, BtFinished = 4;

        // EBtNodeState (7.0 dump.cs)
        internal const int NodeRunning = 1, NodeFinishingSuccess = 2, NodeFinishedSuccess = 4, NodeFinishedFailure = 5;

        // ENpcCombatStatisticEvent (7.0 dump.cs)
        internal const int EventCastSkill = 1, EventExecuteEnemy = 2, EventHitBySkill = 4, EventCounterSuccess = 8, EventBlockSuccess = 16;

        // EQuestObjectiveState (7.0 dump.cs)
        internal const int ObjEnter = 1, ObjScriptEnter = 2, ObjInProgress = 3, ObjScriptExit = 5, ObjFinished = 6;

        // XConfigBtNode union hashes from 7.0 QuestData_* / LevelPlay_* BtConfig.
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
        private const int HashObjCheckLevelPlayState = -1424157608;
        private const int HashObjCheckNpcAttrib = 1019614304;
        private const int HashObjDlcAvgFinish = 1590181737;

        internal static readonly Lazy<Dictionary<int, DlcQuestBtTable>> QuestsById = new(() =>
            TableReaderV2.Parse<DlcQuestBtTable>().ToDictionary(r => r.Id));

        private static readonly Lazy<Dictionary<int, DlcLevelPlayBtTable>> LevelPlaysById = new(() =>
            TableReaderV2.Parse<DlcLevelPlayBtTable>().ToDictionary(r => r.Id));

        private static readonly Lazy<ILookup<int, DlcLevelPlayBtTable>> LevelPlaysByLevel = new(() =>
            TableReaderV2.Parse<DlcLevelPlayBtTable>().ToLookup(r => r.LevelId));

        private static readonly Lazy<Dictionary<int, LevelLogicScriptFlowTable>> LogicFlowsByLevel = new(() =>
            TableReaderV2.Parse<LevelLogicScriptFlowTable>().ToDictionary(r => r.LevelId));

        private static readonly ConcurrentDictionary<int, JObject> LevelPlayBtConfigCache = new();

        internal static IReadOnlyList<int> LevelSyncNoteKeys(int levelId) =>
            LogicFlowsByLevel.Value.TryGetValue(levelId, out LevelLogicScriptFlowTable? flow) && flow.ReturnBbKey > 0
                ? [flow.ReturnBbKey]
                : [];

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
        private static readonly ConcurrentDictionary<int, QuestBtSchema> SchemaCache = new();

        internal sealed record QuestBtSchema(int RootNodeId, HashSet<int> NodeIds, Dictionary<int, int> ParentByNodeId)
        {
            // Returns top-down ancestor chain [RootNodeId, ..., nodeId] (including intermediate composites).
            internal List<int> AncestorChain(int nodeId)
            {
                List<int> chain = [];
                HashSet<int> seen = [];
                int cur = nodeId;
                while (cur > 0 && NodeIds.Contains(cur) && seen.Add(cur))
                {
                    chain.Add(cur);
                    if (cur == RootNodeId)
                        break;
                    cur = ParentByNodeId.TryGetValue(cur, out int parent) ? parent : 0;
                }
                chain.Reverse();
                return chain;
            }
        }

        internal static bool TryGetQuestBtSchema(int questId, out QuestBtSchema schema)
        {
            if (SchemaCache.TryGetValue(questId, out schema!))
                return true;
            if (!QuestsById.Value.TryGetValue(questId, out DlcQuestBtTable? row))
                return false;
            JObject cfg = BtConfigCache.GetOrAdd(row.Id, _ => JObject.Parse(row.BtConfig));
            int rootId = cfg.Value<int>("rni");
            HashSet<int> ids = [];
            Dictionary<int, int> parents = [];
            if (cfg["n"] is JObject nodesObj)
                foreach (JProperty prop in nodesObj.Properties())
                    if (int.TryParse(prop.Name, out int nid))
                    {
                        ids.Add(nid);
                        int pi = (prop.Value as JObject)?.Value<int?>("pi") ?? 0;
                        if (pi > 0)
                            parents[nid] = pi;
                    }
            schema = SchemaCache.GetOrAdd(questId, new QuestBtSchema(rootId, ids, parents));
            return true;
        }

        // Builds 7.0 RepQuest.BehaviorTree (Key 4) from a SkyGarden quest's persisted DynamicData and DlcQuestBt.tsv.
        internal static BigWorldXRpc.RawMsgPack? BuildSkyGardenRepBt(Theatre5DlcQuest quest)
        {
            if (!TryGetQuestBtSchema(quest.QuestId, out QuestBtSchema schema))
                return null;
            Theatre5DlcQuestDynamicData dyn = quest.DynamicData ??= new();
            int btState = dyn.QuestState switch
            {
                BigWorldQuestRuntime.QuestInProgress => BtRunning,
                BigWorldQuestRuntime.QuestFinished => BtFinished,
                _ => BtInActive,
            };

            List<(int NodeId, int NodeState, int? ObjState, byte[]? Progress)> nodeReps = [];
            HashSet<int> addedNodes = [];
            void AddCompositeWithAncestors(int targetId)
            {
                foreach (int nid in schema.AncestorChain(targetId))
                    if (addedNodes.Add(nid))
                        nodeReps.Add((nid, NodeRunning, null, null));
            }
            List<(int StepId, Theatre5DlcQuestStep Step)> activeSteps = dyn.Steps
                .Where(kv => kv.Value.StepState == BigWorldQuestRuntime.StepInProgress && schema.NodeIds.Contains(kv.Key))
                .OrderBy(kv => kv.Key)
                .Select(kv => (kv.Key, kv.Value))
                .ToList();

            if ((btState == BtRunning || activeSteps.Count > 0) && schema.NodeIds.Contains(schema.RootNodeId))
            {
                AddCompositeWithAncestors(schema.RootNodeId);
                foreach ((int stepId, Theatre5DlcQuestStep step) in activeSteps)
                {
                    AddCompositeWithAncestors(stepId);
                    foreach ((int objId, Theatre5DlcQuestStepObjective obj) in step.Objectives.OrderBy(kv => kv.Key))
                    {
                        if (obj.ObjectiveState is < ObjEnter or >= ObjFinished || !schema.NodeIds.Contains(objId))
                            continue;
                        // Ensure any composite nodes between stepId and objId are also replicated.
                        foreach (int anc in schema.AncestorChain(objId))
                            if (anc != objId && addedNodes.Add(anc))
                                nodeReps.Add((anc, NodeRunning, null, null));
                        if (addedNodes.Add(objId))
                        {
                            BigWorldQuestModule.Objectives.Value.TryGetValue(objId, out DlcQuestObjectiveTable? cfg);
                            int ns = obj.ObjectiveState == ObjScriptExit ? NodeFinishingSuccess : NodeRunning;
                            nodeReps.Add((objId, ns, obj.ObjectiveState, BigWorldQuestModule.Progress(cfg, obj)));
                        }
                    }
                }
            }

            HashSet<int> finishedNodes = [];
            foreach (int objId in dyn.FinishedObjectiveIds)
                if (schema.NodeIds.Contains(objId))
                    finishedNodes.Add(objId);
            foreach ((int stepId, Theatre5DlcQuestStep step) in dyn.Steps)
                if (step.StepState == BigWorldQuestRuntime.StepFinished && schema.NodeIds.Contains(stepId))
                    finishedNodes.Add(stepId);

            byte[] raw = BigWorldModule.Pack((ref MessagePackWriter w) =>
            {
                w.WriteMapHeader(5);
                w.Write("i"); BigWorldXRpc.WriteInt(ref w, quest.QuestId);
                w.Write("s"); BigWorldXRpc.WriteInt(ref w, btState);
                w.Write("nrs");
                w.WriteMapHeader(nodeReps.Count);
                foreach ((int nid, int ns, int? os, byte[]? prog) in nodeReps)
                {
                    BigWorldXRpc.WriteInt(ref w, nid);
                    w.WriteMapHeader(3);
                    w.Write("i"); BigWorldXRpc.WriteInt(ref w, nid);
                    w.Write("s"); BigWorldXRpc.WriteInt(ref w, ns);
                    w.Write("obj");
                    if (os is { } objState)
                    {
                        w.WriteMapHeader(3);
                        w.Write("s"); BigWorldXRpc.WriteInt(ref w, objState);
                        w.Write("p");
                        if (prog is null) w.WriteNil(); else w.Write(prog);
                        w.Write("npi"); w.WriteMapHeader(0);
                    }
                    else
                    {
                        w.WriteNil();
                    }
                }
                w.Write("fnis");
                w.WriteArrayHeader(finishedNodes.Count);
                foreach (int nid in finishedNodes.OrderBy(id => id))
                    BigWorldXRpc.WriteInt(ref w, nid);
                w.Write("ctx");
                w.Write("XLevelLogicLaunchQuestContext");
                w.WriteMapHeader(3);
                w.Write("QuestId"); BigWorldXRpc.WriteInt(ref w, quest.QuestId);
                w.Write("ObjectiveId"); BigWorldXRpc.WriteInt(ref w, 0);
                w.Write("ObjectiveState"); BigWorldXRpc.WriteInt(ref w, 0);
            });
            return new BigWorldXRpc.RawMsgPack(raw);
        }

        internal static void PushQuestBtStart(Session session, int questId) =>
            Push(session, "RpcBtStart", BigWorldModule.Pack((ref MessagePackWriter w) =>
            {
                w.WriteMapHeader(1);
                w.Write("i"); WriteBtKey(ref w, questId, questId, BtTypeQuest);
            }));

        internal static void PushQuestBtState(Session session, int questId, int btState) =>
            Push(session, "RpcUpdateBtState", BigWorldModule.Pack((ref MessagePackWriter w) =>
            {
                w.WriteMapHeader(2);
                w.Write("i"); WriteBtKey(ref w, questId, questId, BtTypeQuest);
                w.Write("s"); BigWorldXRpc.WriteInt(ref w, btState);
            }));

        internal static void PushQuestBtCreateNode(Session session, int questId, int nodeId, int nodeState, int? objectiveState, byte[]? progress = null) =>
            Push(session, "RpcCreateBtNode", BigWorldModule.Pack((ref MessagePackWriter w) =>
            {
                w.WriteMapHeader(2);
                w.Write("bk"); WriteBtKey(ref w, questId, questId, BtTypeQuest);
                w.Write("n");
                w.WriteMapHeader(3);
                w.Write("i"); BigWorldXRpc.WriteInt(ref w, nodeId);
                w.Write("s"); BigWorldXRpc.WriteInt(ref w, nodeState);
                w.Write("obj");
                if (objectiveState is { } os)
                {
                    w.WriteMapHeader(3);
                    w.Write("s"); BigWorldXRpc.WriteInt(ref w, os);
                    w.Write("p");
                    if (progress is null) w.WriteNil(); else w.Write(progress);
                    w.Write("npi"); w.WriteMapHeader(0);
                }
                else
                {
                    w.WriteNil();
                }
            }));

        internal static void PushQuestBtUpdateNodeState(Session session, int questId, int nodeId, int nodeState, int? objectiveState) =>
            Push(session, "RpcUpdateBtNodeState", BigWorldModule.Pack((ref MessagePackWriter w) =>
            {
                w.WriteMapHeader(4);
                w.Write("bk"); WriteBtKey(ref w, questId, questId, BtTypeQuest);
                w.Write("ni"); BigWorldXRpc.WriteInt(ref w, nodeId);
                w.Write("s"); BigWorldXRpc.WriteInt(ref w, nodeState);
                w.Write("objs");
                if (objectiveState is { } os) BigWorldXRpc.WriteInt(ref w, os);
                else w.WriteNil();
            }));

        internal static void PushQuestBtObjectiveStartUpComplete(Session session, int questId, int objectiveId) =>
            Push(session, "RpcBtObjectiveStartUpComplete", BigWorldModule.Pack((ref MessagePackWriter w) =>
            {
                w.WriteMapHeader(2);
                w.Write("k"); WriteBtKey(ref w, questId, questId, BtTypeQuest);
                w.Write("oi"); BigWorldXRpc.WriteInt(ref w, objectiveId);
            }));

        internal static void PushQuestBtObjectiveRecover(Session session, int questId, int objectiveId) =>
            Push(session, "RpcBtObjectiveRecover", BigWorldModule.Pack((ref MessagePackWriter w) =>
            {
                w.WriteMapHeader(2);
                w.Write("k"); WriteBtKey(ref w, questId, questId, BtTypeQuest);
                w.Write("oi"); BigWorldXRpc.WriteInt(ref w, objectiveId);
            }));

        internal static void PushQuestBtObjectiveProgress(Session session, int questId, int objectiveId, byte[] progressData) =>
            Push(session, "RpcBtObjectiveProgressNotify", BigWorldModule.Pack((ref MessagePackWriter w) =>
            {
                w.WriteMapHeader(3);
                w.Write("k"); WriteBtKey(ref w, questId, questId, BtTypeQuest);
                w.Write("oi"); BigWorldXRpc.WriteInt(ref w, objectiveId);
                w.Write("pd"); w.Write(progressData);
            }));

        internal static void PushQuestBtObjectiveAddNavPoints(Session session, int questId, int objectiveId, List<(int ConfigId, int NavId)> navs) =>
            Push(session, "RpcBtObjectiveAddNavPoints", BigWorldModule.Pack((ref MessagePackWriter w) =>
            {
                w.WriteMapHeader(3);
                w.Write("k"); WriteBtKey(ref w, questId, questId, BtTypeQuest);
                w.Write("oi"); BigWorldXRpc.WriteInt(ref w, objectiveId);
                w.Write("npim");
                w.WriteMapHeader(navs.Count);
                foreach ((int configId, int navId) in navs)
                {
                    BigWorldXRpc.WriteInt(ref w, configId);
                    BigWorldXRpc.WriteInt(ref w, navId);
                }
            }));

        internal static void PushQuestBtDestroy(Session session, int questId) =>
            Push(session, "RpcDestroyBt", BigWorldModule.Pack((ref MessagePackWriter w) =>
            {
                w.WriteMapHeader(1);
                w.Write("i"); WriteBtKey(ref w, questId, questId, BtTypeQuest);
            }));

        private sealed class BtInstance
        {
            public int BtId;
            public int QuestId;
            public int QuestType;
            public int NavPointStyleId;
            public int BtType;
            public int LevelId;
            public int RootNodeId;
            public Dictionary<int, JObject> Nodes = new();
            public Dictionary<int, int> NodeStates = new();
            public Dictionary<int, int> ObjectiveStates = new();
            public Dictionary<int, int> SeqIndex = new();
            public Dictionary<int, int> ParallelDone = new();
            public Dictionary<int, int> ParallelFailed = new();
            public Dictionary<int, HashSet<int>> MatchedSignals = new();
            public Dictionary<string, int> IntVars = new();
            public HashSet<int> DeadNpcPlaceIds = new();
            public HashSet<(int TargetType, int PlaceId, int OptionId)> CompletedInteracts = new();
            public Dictionary<int, List<(int ConfigId, int NavId)>> NavPoints = new();
            public HashSet<int> TriggeredFailNodes = new();
            public bool Destroyed;
        }

        private sealed class LevelPlayRuntime
        {
            public int Id;
            public int LevelId;
            public int State = LevelPlayReady;
            public bool Enabled = true;
            public int ActiveBtId;
        }

        private sealed class SessionState
        {
            public int NextBtId;
            public int NextNavSeq = 100_000;
            public readonly Dictionary<int, BtInstance> Trees = new();
            public readonly Dictionary<(int LevelId, int LevelPlayId), LevelPlayRuntime> LevelPlays = new();
            public readonly Dictionary<(int LevelId, int PlaceId, int AttribType), (int Cur, int Max)> NpcAttribs = new();
            public List<int> MainlineTrialNpcIds = [];
            public int MainlineTrialAddMode;
            public int MainlineCurNpcPos;
            public bool InCombat;
            public readonly HashSet<int> LiveEnemyUuids = [];
            public readonly HashSet<int> DeadPlayerUuids = [];
        }

        private static readonly ConditionalWeakTable<Session, SessionState> States = new();

        private static SessionState StateOf(Session session) => States.GetOrCreateValue(session);

        internal static void Reset(Session session)
        {
            if (States.TryGetValue(session, out SessionState? state))
            {
                foreach (BtInstance bt in state.Trees.Values)
                    bt.Destroyed = true;
                state.DeadPlayerUuids.Clear();
            }
            States.Remove(session);
        }

        internal static void ClearDeadPlayerUuids(Session session)
        {
            if (States.TryGetValue(session, out SessionState? state))
                state.DeadPlayerUuids.Clear();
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

        internal static void OnEnemySpawned(Session session, int levelId, int uuid)
        {
            if (uuid <= 0)
                return;
            SessionState state = StateOf(session);
            state.LiveEnemyUuids.Add(uuid);
            if (!state.InCombat)
            {
                state.InCombat = true;
                BigWorldModule.SetCombatState(session, levelId, inCombat: true);
            }
        }

        internal static void OnEnemyRemoved(Session session, int levelId, int uuid)
        {
            if (uuid <= 0 || !States.TryGetValue(session, out SessionState? state))
                return;
            if (state.LiveEnemyUuids.Remove(uuid) && state.InCombat && state.LiveEnemyUuids.Count == 0)
            {
                state.InCombat = false;
                BigWorldModule.SetCombatState(session, levelId, inCombat: false);
            }
        }

        // Called on RpcPlayerEnterLevelComplete when in Mainline world (UniverseType = 2).
        internal static void OnMainlineLevelEntered(Session session, int levelId)
        {
            SessionState state = StateOf(session);
            state.NpcAttribs.Clear();
            PushLevelPlayModuleSnapshot(session, state, levelId);
            if (!QuestsByLevel.Value.TryGetValue((BigWorldModule.UniverseTypeMainline, levelId), out DlcQuestBtTable? row))
                return;
            StartQuestBt(session, row);
        }

        private static LevelPlayRuntime GetOrInitLevelPlay(SessionState state, DlcLevelPlayBtTable cfg)
        {
            (int, int) key = (cfg.LevelId, cfg.Id);
            if (!state.LevelPlays.TryGetValue(key, out LevelPlayRuntime? rt))
            {
                rt = new LevelPlayRuntime
                {
                    Id = cfg.Id,
                    LevelId = cfg.LevelId,
                    State = LevelPlayReady,
                    Enabled = cfg.InitialDisable == 0,
                };
                state.LevelPlays[key] = rt;
            }
            return rt;
        }

        private static void PushLevelPlayModuleSnapshot(Session session, SessionState state, int levelId)
        {
            List<DlcLevelPlayBtTable> configs = LevelPlaysByLevel.Value[levelId].ToList();
            if (configs.Count == 0)
                return;
            List<Dictionary<string, object>> reps = new(configs.Count);
            foreach (DlcLevelPlayBtTable cfg in configs)
            {
                LevelPlayRuntime rt = GetOrInitLevelPlay(state, cfg);
                // Reset any interrupted Running/Activating LevelPlay back to Ready on level enter.
                if (rt.State is LevelPlayActivating or LevelPlayRunning or LevelPlayDeactivating)
                {
                    rt.State = LevelPlayReady;
                    rt.ActiveBtId = 0;
                }
                reps.Add(new Dictionary<string, object>
                {
                    ["Id"] = rt.Id,
                    ["State"] = rt.State,
                    ["Enabled"] = rt.Enabled,
                });
            }
            byte[] payload = MessagePackSerializer.Serialize(new Dictionary<string, object>
            {
                ["LevelId"] = levelId,
                ["RepLevelPlays"] = reps,
            });
            session.SendPush("XRpcCommon", BigWorldXRpc.Common("RepLevelPlayModule", payload, levelId, target: 0));
        }

        internal static void SetLevelPlayEnabled(Session session, int levelId, int levelPlayId, bool enabled)
        {
            if (levelPlayId <= 0)
                return;
            SessionState state = StateOf(session);
            int targetLevel = levelId;
            if (LevelPlaysById.Value.TryGetValue(levelPlayId, out DlcLevelPlayBtTable? cfg))
            {
                targetLevel = cfg.LevelId > 0 ? cfg.LevelId : levelId;
                LevelPlayRuntime rt = GetOrInitLevelPlay(state, cfg);
                rt.Enabled = enabled;
            }
            else
            {
                (int, int) key = (targetLevel, levelPlayId);
                if (!state.LevelPlays.TryGetValue(key, out LevelPlayRuntime? rt))
                    state.LevelPlays[key] = rt = new LevelPlayRuntime { Id = levelPlayId, LevelId = targetLevel };
                rt.Enabled = enabled;
            }
            byte[] payload = MessagePackSerializer.Serialize(new Dictionary<string, object>
            {
                ["LevelPlayId"] = levelPlayId,
                ["LevelId"] = targetLevel,
                ["Enabled"] = enabled,
            });
            session.SendPush("XRpcCommon", BigWorldXRpc.Common("RpcLevelPlaySetEnableNotify", payload, targetLevel, target: 0));
        }

        private static void PushLevelPlayStateNotify(Session session, int levelId, int levelPlayId, int lpState)
        {
            byte[] payload = MessagePackSerializer.Serialize(new Dictionary<string, object>
            {
                ["LevelPlayId"] = levelPlayId,
                ["LevelId"] = levelId,
                ["State"] = lpState,
            });
            session.SendPush("XRpcCommon", BigWorldXRpc.Common("RpcLevelPlaySetStateNotify", payload, levelId, target: 0));
        }

        private static bool TryParseLevelPlayRequest(byte[] args, out int levelPlayId, out int levelId)
        {
            levelPlayId = levelId = 0;
            try
            {
                MessagePackReader reader = new(args);
                int count = reader.ReadMapHeader();
                for (int i = 0; i < count; i++)
                {
                    switch (reader.ReadString())
                    {
                        case "LevelPlayId": levelPlayId = reader.ReadInt32(); break;
                        case "LevelId": levelId = reader.ReadInt32(); break;
                        default: reader.Skip(); break;
                    }
                }
                return levelPlayId > 0;
            }
            catch (Exception ex) when (ex is MessagePackSerializationException or EndOfStreamException or InvalidOperationException)
            {
                return false;
            }
        }

        private static int HandleLevelPlayActivateRequest(Session session, byte[] args)
        {
            if (!TryParseLevelPlayRequest(args, out int levelPlayId, out int levelId)
                || !LevelPlaysById.Value.TryGetValue(levelPlayId, out DlcLevelPlayBtTable? cfg))
                return BigWorldModule.CodeInvalidRequest;
            int lpLevelId = cfg.LevelId > 0 ? cfg.LevelId : levelId;
            if (levelId > 0 && lpLevelId != levelId)
                return BigWorldModule.CodeInvalidRequest;

            SessionState state = StateOf(session);
            LevelPlayRuntime rt = GetOrInitLevelPlay(state, cfg);
            if (!rt.Enabled || rt.State != LevelPlayReady)
                return 0;

            rt.State = LevelPlayActivating;
            JArray startActions = ParseActionArray(cfg.StartActionsJson);
            BigWorldLevelActions.Run(session, startActions, new LevelPlayActionContext(lpLevelId, levelPlayId, LevelPlayActivating), () =>
            {
                if (rt.State != LevelPlayActivating)
                    return;
                if (string.IsNullOrWhiteSpace(cfg.BtConfig))
                {
                    CompleteLevelPlay(session, state, cfg, rt);
                    return;
                }
                StartLevelPlayBt(session, state, cfg, rt);
            });
            return 0;
        }

        private static int HandleLevelPlayDeactivateRequest(Session session, byte[] args)
        {
            if (!TryParseLevelPlayRequest(args, out int levelPlayId, out int levelId)
                || !LevelPlaysById.Value.TryGetValue(levelPlayId, out DlcLevelPlayBtTable? cfg))
                return BigWorldModule.CodeInvalidRequest;
            int lpLevelId = cfg.LevelId > 0 ? cfg.LevelId : levelId;
            if (levelId > 0 && lpLevelId != levelId)
                return BigWorldModule.CodeInvalidRequest;
            SessionState state = StateOf(session);
            LevelPlayRuntime rt = GetOrInitLevelPlay(state, cfg);
            if (rt.State is not (LevelPlayActivating or LevelPlayRunning))
                return 0;

            rt.State = LevelPlayDeactivating;
            if (rt.ActiveBtId > 0 && state.Trees.TryGetValue(rt.ActiveBtId, out BtInstance? bt) && !bt.Destroyed)
                DestroyTree(session, state, bt, succeeded: false);
            rt.ActiveBtId = 0;

            JArray stopActions = ParseActionArray(cfg.StopActionsJson);
            BigWorldLevelActions.Run(session, stopActions, new LevelPlayActionContext(lpLevelId, levelPlayId, LevelPlayDeactivating), () =>
            {
                if (rt.State != LevelPlayDeactivating)
                    return;
                rt.State = LevelPlayReady;
                PushLevelPlayStateNotify(session, lpLevelId, levelPlayId, LevelPlayReady);
            });
            return 0;
        }

        private static void StartLevelPlayBt(Session session, SessionState state, DlcLevelPlayBtTable cfg, LevelPlayRuntime rt)
        {
            JObject btCfg = LevelPlayBtConfigCache.GetOrAdd(cfg.Id, _ => JObject.Parse(cfg.BtConfig!));
            int rootId = btCfg.Value<int>("rni");
            JObject nodesObj = (JObject)btCfg["n"]!;
            Dictionary<int, JObject> nodes = new();
            foreach (JProperty prop in nodesObj.Properties())
                nodes[int.Parse(prop.Name)] = (JObject)prop.Value;

            BtInstance bt = new()
            {
                BtId = ++state.NextBtId,
                QuestId = cfg.Id,
                QuestType = cfg.QuestType,
                NavPointStyleId = cfg.NavPointStyleId,
                BtType = BtTypeLevelPlay,
                LevelId = cfg.LevelId,
                RootNodeId = rootId,
                Nodes = nodes,
            };
            state.Trees[bt.BtId] = bt;
            rt.ActiveBtId = bt.BtId;
            rt.State = LevelPlayRunning;

            Push(session, "RepBt", BuildRepBtStandalone(bt));
            PushLevelPlayStateNotify(session, cfg.LevelId, cfg.Id, LevelPlayRunning);
            bt.NodeStates[rootId] = NodeRunning;
            bool rootIsObjective = bt.Nodes.TryGetValue(rootId, out JObject? rootNode)
                && rootNode.Value<int>("$btHash") is not (HashSequence or HashParallel or HashAction or HashSucceed or HashFail);
            Push(session, "RpcCreateBtNode", BuildCreateBtNode(bt, rootId, NodeRunning, rootIsObjective ? ObjEnter : null));
            Push(session, "RpcUpdateBtState", BuildUpdateBtState(bt, BtRunning));
            Push(session, "RpcBtStart", BuildBtStart(bt));
            EnterNode(session, state, bt, rootId, alreadyCreated: true);
        }

        private static void CompleteLevelPlay(Session session, SessionState state, DlcLevelPlayBtTable cfg, LevelPlayRuntime rt)
        {
            rt.ActiveBtId = 0;
            rt.State = LevelPlayCompleted;
            PushLevelPlayStateNotify(session, cfg.LevelId, cfg.Id, LevelPlayCompleted);
            JArray completeActions = ParseActionArray(cfg.CompleteActionsJson);
            if (completeActions.Count > 0)
            {
                BigWorldLevelActions.Run(session, completeActions, new LevelPlayActionContext(cfg.LevelId, cfg.Id, LevelPlayCompleted),
                    () => OnLevelPlayStateChanged(session, state, cfg.Id, LevelPlayCompleted));
            }
            else
            {
                OnLevelPlayStateChanged(session, state, cfg.Id, LevelPlayCompleted);
            }
        }

        private static void OnLevelPlayStateChanged(Session session, SessionState state, int levelPlayId, int lpState)
        {
            foreach (BtInstance bt in state.Trees.Values.Where(t => !t.Destroyed).ToList())
            {
                foreach ((int nid, int objState) in bt.ObjectiveStates.ToList())
                {
                    if (objState != ObjInProgress || !bt.Nodes.TryGetValue(nid, out JObject? node))
                        continue;
                    if (node.Value<int>("$btHash") == HashObjCheckLevelPlayState
                        && node.Value<int>("lpi") == levelPlayId
                        && node.Value<int>("lps") == lpState)
                    {
                        CompleteObjectiveNode(session, state, bt, nid);
                    }
                }
            }
        }

        private static JArray ParseActionArray(string? json) =>
            string.IsNullOrWhiteSpace(json) ? new JArray() : JArray.Parse(json);

        internal static void HandleVarNoteSetRequest(Session session, int levelId, int actorUuid, byte[] args)
        {
            if (!BigWorldMainlineModule.IsMainlineWorld(session.BigWorldWorldId)
                || actorUuid != BigWorldModule.LevelProcessUuid)
                return;
            object?[] values;
            try { values = MessagePackSerializer.Deserialize<object?[]>(args, Packet.InboundOptions); }
            catch (MessagePackSerializationException) { return; }
            if (values.Length < 3)
                return;
            int key = BigWorldXRpc.ToInt(values[0]);
            int varType = BigWorldXRpc.ToInt(values[1]);
            if (varType != 1) // EVarType.Int
                return;
            if (values[2] is not byte[] { Length: > 0 } bytes)
                return;
            int intVal;
            try { intVal = MessagePackSerializer.Deserialize<int>(bytes, Packet.InboundOptions); }
            catch (MessagePackSerializationException) { return; }
            int effLevel = levelId > 0 ? levelId : BigWorldModule.ActiveLevelId(session);
            if (!LogicFlowsByLevel.Value.TryGetValue(effLevel, out LevelLogicScriptFlowTable? flow)
                || flow.ReturnBbKey <= 0 || key != flow.ReturnBbKey || intVal == 0
                || string.IsNullOrEmpty(flow.ReturnVarKey))
                return;
            if (IsAnyObjectiveInProgress(session, flow.QuestId, [flow.ReturnNodeId]))
                SetIntVar(session, flow.ReturnVarKey, 1);
        }

        internal static void ResetNpcAttribs(Session session, int levelId, int placeId)
        {
            if (!States.TryGetValue(session, out SessionState? state))
                return;
            foreach (var key in state.NpcAttribs.Keys.Where(k => k.LevelId == levelId && k.PlaceId == placeId).ToList())
                state.NpcAttribs.Remove(key);
        }

        internal static void HandleEnergyChangeComponentRpc(Session session, int levelId, int actorUuid, string rpcName, byte[] args)
        {
            if (!BigWorldMainlineModule.IsMainlineWorld(session.BigWorldWorldId))
                return;
            object?[] values;
            try { values = MessagePackSerializer.Deserialize<object?[]>(args, Packet.InboundOptions); }
            catch (MessagePackSerializationException) { return; }
            if (values.Length < 2)
                return;
            int attribType = BigWorldXRpc.ToInt(values[0]);
            int effLevel = levelId > 0 ? levelId : BigWorldModule.ActiveLevelId(session);
            if (!BigWorldActors.TryGetPlaceId(session, effLevel, BigWorldActors.NpcType, actorUuid, out int placeId))
                return;
            int maxVal = BigWorldModule.LevelNpcAttribMax(effLevel, placeId, attribType);
            if (maxVal <= 0)
                return;
            SessionState state = StateOf(session);
            (int, int, int) key = (effLevel, placeId, attribType);
            int cur = state.NpcAttribs.TryGetValue(key, out var prev) ? prev.Cur : (attribType == 0 ? maxVal : 0);
            if (rpcName is "RpcSetEnergy" or "RpcSetEnergyRequest")
                cur = Math.Clamp(BigWorldXRpc.ToInt(values[1]), 0, maxVal);
            else if (BigWorldXRpc.TryToDouble(values[1], out double delta))
                cur = Math.Clamp(cur + (int)Math.Round(delta), 0, maxVal);
            state.NpcAttribs[key] = (cur, maxVal);
            EvaluateNpcAttribObservers(session, state, effLevel, placeId, attribType, cur, maxVal);
        }

        private static void EvaluateNpcAttribObservers(Session session, SessionState state, int levelId, int placeId, int attribType, int curVal, int maxVal)
        {
            if (maxVal <= 0)
                return;
            int pct = (int)((long)curVal * 100L / maxVal);
            if (attribType == 0
                && LogicFlowsByLevel.Value.TryGetValue(levelId, out LevelLogicScriptFlowTable? flow)
                && flow.BossPlaceId == placeId
                && pct <= flow.FinishPercent
                && !string.IsNullOrEmpty(flow.FinishVarKey)
                && IsAnyObjectiveInProgress(session, flow.QuestId, [flow.BattleNodeId]))
            {
                SetIntVar(session, flow.FinishVarKey, 1);
            }
            foreach (BtInstance bt in state.Trees.Values.Where(t => !t.Destroyed && t.LevelId == levelId).ToList())
            {
                foreach ((int nid, int objState) in bt.ObjectiveStates.ToList())
                {
                    if (objState != ObjInProgress || !bt.Nodes.TryGetValue(nid, out JObject? node))
                        continue;
                    if (node.Value<int>("$btHash") != HashObjCheckNpcAttrib
                        || node.Value<int>("npi") != placeId
                        || node.Value<int>("at") != attribType)
                        continue;
                    int actual = node.Value<bool>("ip") ? pct : curVal;
                    if (CompareInt(actual, node.Value<int>("ct"), node.Value<int>("cv")))
                        CompleteObjectiveNode(session, state, bt, nid);
                }
            }
        }

        private static bool CompareInt(int actual, int cmp, int expected) => cmp switch
        {
            1 => actual > expected,
            2 => actual >= expected,
            3 => actual == expected,
            4 => actual <= expected,
            5 => actual < expected,
            _ => false,
        };

        internal static int StartQuestBt(Session session, DlcQuestBtTable row)
        {
            SessionState state = StateOf(session);
            // Avoid duplicating an already-running BT for the same quest on this level.
            foreach (BtInstance existing in state.Trees.Values)
            {
                if (!existing.Destroyed && existing.BtType == BtTypeQuest && existing.QuestId == row.Id && existing.LevelId == row.LevelId)
                    return existing.BtId;
            }
            // Destroy any stale BT from a previous Mainline level before starting the new one.
            foreach (BtInstance old in state.Trees.Values.Where(t => !t.Destroyed).ToList())
                DestroyTree(session, state, old, succeeded: false);
            state.LiveEnemyUuids.Clear();
            state.DeadPlayerUuids.Clear();
            state.InCombat = false;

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
                QuestType = row.QuestType,
                NavPointStyleId = row.QuestType,
                BtType = BtTypeQuest,
                LevelId = row.LevelId,
                RootNodeId = rootId,
                Nodes = nodes,
            };
            state.Trees[bt.BtId] = bt;

            // 1. Activate the quest container with its embedded RepBt so XQuest.Deserialize binds quest.Tree
            //    via XBehaviorTreeManager.ReplicateTree.
            Push(session, "RpcActivateQuests", BuildActivateQuest(bt));
            // 2. Move quest to InProgress so XQuest.SetState fires CMD_QUEST_UNDERTAKEN before XBtUiShowModule.Start(),
            //    allowing xtrack.lua to auto-track the instance quest and enable XBtTrackModule.
            Push(session, "RpcQuestUpdate", BigWorldXRpc.Args(bt.QuestId, BigWorldQuestRuntime.QuestInProgress));
            // 3. Create root node before RpcBtStart so XBtUiShowModule.Start() finds a non-null root.
            bt.NodeStates[rootId] = NodeRunning;
            bool rootIsObjective = bt.Nodes.TryGetValue(rootId, out JObject? rootNode)
                && rootNode.Value<int>("$btHash") is not (HashSequence or HashParallel or HashAction or HashSucceed or HashFail);
            Push(session, "RpcCreateBtNode", BuildCreateBtNode(bt, rootId, NodeRunning, rootIsObjective ? ObjEnter : null));
            // 4. Transition tree state InActive -> Running (RpcBtStart only runs StartModules; XBehaviorTree.Tick requires Running).
            Push(session, "RpcUpdateBtState", BuildUpdateBtState(bt, BtRunning));
            // 5. Start the tree modules (XBtUiShowModule / XBtTrackModule).
            Push(session, "RpcBtStart", BuildBtStart(bt));
            // 6. Execute root node (already created on client).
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
                case "RpcLevelPlayActivateRequest":
                    code = HandleLevelPlayActivateRequest(session, args);
                    return true;
                case "RpcLevelPlayDeactivateRequest":
                    code = HandleLevelPlayDeactivateRequest(session, args);
                    return true;
                case "RpcDamageNotify":
                    // Life deltas arrive authoritatively via XAttribComponent.ChangeEnergy (RpcChangeAttrib / RpcChangeAttribRequest),
                    // so acknowledging RpcDamageNotify avoids double-subtracting damage.
                    if (!BigWorldMainlineModule.IsMainlineWorld(session.BigWorldWorldId))
                        return false;
                    HandleDamageNotify(session, args);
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
                case "RpcCombatSignalNotify":
                    HandleCombatSignalNotify(session, args);
                    return true;
                default:
                    return false;
            }
        }

        private static void HandleCombatSignalNotify(Session session, byte[] args)
        {
            int levelId = 0, signalId = 0, placeId = 0, actorType = 0;
            try
            {
                MessagePackReader reader = new(args);
                if (reader.End || reader.TryReadNil())
                    return;
                for (int n = reader.ReadMapHeader(); n > 0; n--)
                {
                    switch (reader.ReadString())
                    {
                        case "LevelId":
                            levelId = reader.ReadInt32();
                            break;
                        case "SignalId":
                            signalId = reader.ReadInt32();
                            break;
                        case "ActorPlaceId":
                            if (!reader.TryReadNil())
                            {
                                for (int an = reader.ReadMapHeader(); an > 0; an--)
                                {
                                    switch (reader.ReadString())
                                    {
                                        case "PlaceId": placeId = reader.ReadInt32(); break;
                                        case "ActorType": actorType = reader.ReadInt32(); break;
                                        default: reader.Skip(); break;
                                    }
                                }
                            }
                            break;
                        default:
                            reader.Skip();
                            break;
                    }
                }
            }
            catch (Exception ex) when (ex is MessagePackSerializationException or EndOfStreamException or InvalidOperationException)
            {
                return;
            }
            if (levelId <= 0)
                levelId = BigWorldModule.ActiveLevelId(session);
            OnCombatSignal(session, levelId, signalId, placeId, actorType);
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
            BigWorldPresentScriptFlow.OnDramaFinish(session, BigWorldModule.ActiveLevelId(session), dramaName);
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
            int activeLevelId = BigWorldModule.ActiveLevelId(session);
            if (States.TryGetValue(session, out SessionState? state))
            {
                foreach (BtInstance bt in state.Trees.Values.Where(t => !t.Destroyed && (activeLevelId <= 0 || t.LevelId == activeLevelId)))
                    bt.CompletedInteracts.Add((targetType, placeId, optionId));
            }
            CompleteMatchingObjective(session, HashObjInteractComplete, node => MatchesInteractNode(node, targetType, placeId, optionId));
        }

        private static bool MatchesInteractNode(JObject node, int targetType, int placeId, int optionId)
        {
            if (node["ta"] is JObject targetMap)
            {
                // 7.0 BtConfig encodes TargetArgs as { "<targetType>": { "<placeId>": <optionId> } } (optionId 0 = any).
                if (targetMap[targetType.ToString()] is JObject placeMap
                    && placeMap[placeId.ToString()] is JToken optTok)
                {
                    int requiredOpt = optTok.Value<int>();
                    return requiredOpt == 0 || requiredOpt == optionId;
                }
                return false;
            }
            if (node["ta"] is JArray targets)
            {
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
            }
            return false;
        }

        private static void HandleDamageNotify(Session session, byte[] args)
        {
            object?[] values;
            int dmgLevelId, launcherUuid, targetUuid, skillActionId;
            try
            {
                values = MessagePackSerializer.Deserialize<object?[]>(args, Packet.InboundOptions);
                if (values.Length <= 10 || values[10] is null)
                    return;
                dmgLevelId = BigWorldXRpc.ToInt(values[0]);
                launcherUuid = BigWorldXRpc.ToInt(values[1]);
                targetUuid = BigWorldXRpc.ToInt(values[2]);
                skillActionId = BigWorldXRpc.ToInt(values[10]);
            }
            catch (MessagePackSerializationException)
            {
                return;
            }
            if (dmgLevelId <= 0)
                dmgLevelId = BigWorldModule.ActiveLevelId(session);
            if (skillActionId <= 0 || targetUuid <= 0 || launcherUuid <= 0 || launcherUuid == targetUuid)
                return;
            if (!BigWorldActors.IsPlayerTeamUuid(session, dmgLevelId, targetUuid)
                || BigWorldActors.IsPlayerTeamUuid(session, dmgLevelId, launcherUuid))
                return;
            OnNpcCombatStatisticEvent(session, dmgLevelId, targetUuid, EventHitBySkill, skillActionId);
        }

        internal static void OnNpcCombatStatisticEvent(Session session, int levelId, int actorUuid, int eventKindMask, int skillActionId)
        {
            if (levelId <= 0 || actorUuid <= 0 || eventKindMask == 0 || !States.TryGetValue(session, out SessionState? state))
                return;
            foreach (BtInstance bt in state.Trees.Values.Where(t => !t.Destroyed).ToList())
            {
                foreach ((int nid, int nodeState) in bt.NodeStates.ToList())
                {
                    if (bt.Destroyed || nodeState != NodeRunning || bt.NodeStates.GetValueOrDefault(nid) != NodeRunning)
                        continue;
                    if (!bt.Nodes.TryGetValue(nid, out JObject? node)
                        || NodeLevelId(bt, node) != levelId
                        || (node["sm"] as JObject)?["Items"] is not JArray items)
                        continue;
                    foreach (JToken tok in items)
                    {
                        if (bt.Destroyed || bt.NodeStates.GetValueOrDefault(nid) != NodeRunning)
                            break;
                        if (tok is not JObject item || (string?)item["$type"] != "XConfigQuestStatisticItemNpcCombat")
                            continue;
                        if ((item.Value<int>("EventKind") & eventKindMask) == 0)
                            continue;
                        int npcPlaceId = item.Value<int>("NpcPlaceId");
                        if (npcPlaceId == 0)
                        {
                            if (!BigWorldActors.IsPlayerTeamUuid(session, levelId, actorUuid))
                                continue;
                        }
                        else if (!BigWorldActors.TryGetPlaceId(session, levelId, BigWorldActors.NpcType, actorUuid, out int pid) || pid != npcPlaceId)
                        {
                            continue;
                        }
                        if (item["SkillActionIds"] is JArray skillIds && skillIds.Count > 0
                            && (skillActionId <= 0 || !skillIds.Values<int>().Contains(skillActionId)))
                            continue;
                        if (item["VarRef"] is not JObject varRef || varRef.Value<int>("VarType") != 1)
                            continue;
                        string? strKey = varRef.Value<string>("StrKey");
                        if (string.IsNullOrEmpty(strKey))
                            continue;
                        int add = (item["AddValue"] as JObject)?.Value<int?>("Value") ?? 1;
                        SetIntVar(session, state, bt, strKey, bt.IntVars.GetValueOrDefault(strKey) + add);
                    }
                }
            }
        }

        internal static void OnNpcDeath(Session session, int levelId, int actorUuid)
        {
            OnEnemyRemoved(session, levelId, actorUuid);
            if (BigWorldActors.IsPlayerTeamUuid(session, levelId, actorUuid))
            {
                if (States.TryGetValue(session, out SessionState? pState))
                {
                    pState.DeadPlayerUuids.Add(actorUuid);
                    List<int> teamUuids = BigWorldActors.GetPlayerTeamUuids(session, levelId);
                    if (teamUuids.Count > 0 && teamUuids.All(u => pState.DeadPlayerUuids.Contains(u)))
                        TriggerPlayerTeamDieFailNodes(session, pState, levelId);
                }
                return;
            }
            if (!BigWorldActors.TryGetPlaceId(session, levelId, BigWorldActors.NpcType, actorUuid, out int placeId))
                return;
            BigWorldRewardDistribution.OnLevelNpcDied(session, levelId, placeId);
            if (!States.TryGetValue(session, out SessionState? state))
                return;
            int maxLife = BigWorldModule.LevelNpcMaxLife(levelId, placeId);
            if (maxLife > 0)
            {
                state.NpcAttribs[(levelId, placeId, 0)] = (0, maxLife);
                EvaluateNpcAttribObservers(session, state, levelId, placeId, 0, 0, maxLife);
            }
            foreach (BtInstance bt in state.Trees.Values.Where(t => !t.Destroyed && t.LevelId == levelId).ToList())
            {
                bt.DeadNpcPlaceIds.Add(placeId);
                foreach ((int nid, int objState) in bt.ObjectiveStates.ToList())
                {
                    if (objState != ObjInProgress || !bt.Nodes.TryGetValue(nid, out JObject? node))
                        continue;
                    if (node.Value<int>("$btHash") != HashObjKillEnemy)
                        continue;
                    if (BuildObjectiveProgress(bt, nid, node) is { } progress)
                        Push(session, "RpcBtObjectiveProgressNotify", BuildObjectiveProgressNotify(bt, nid, progress));
                    if (IsKillEnemyComplete(bt, node))
                        CompleteObjectiveNode(session, state, bt, nid);
                }
            }
        }

        private static bool IsKillEnemyComplete(BtInstance bt, JObject node)
        {
            List<int> required = [];
            if (node["eel"] is JArray eel)
                required.AddRange(eel.Values<int>().Where(id => id > 0));
            if (node["tlel"] is JArray tlel)
                required.AddRange(tlel.Values<int>().Where(id => id > 0));
            return required.Count > 0 && required.All(id => bt.DeadNpcPlaceIds.Contains(id));
        }

        private static void CompleteMatchingObjective(Session session, int targetHash, Func<JObject, bool> predicate)
        {
            if (!States.TryGetValue(session, out SessionState? state))
                return;
            int activeLevelId = BigWorldModule.ActiveLevelId(session);
            foreach (BtInstance bt in state.Trees.Values.Where(t => !t.Destroyed).ToList())
            {
                foreach ((int nid, int objState) in bt.ObjectiveStates.ToList())
                {
                    if (objState != ObjInProgress || !bt.Nodes.TryGetValue(nid, out JObject? node))
                        continue;
                    if (activeLevelId > 0 && NodeLevelId(bt, node) != activeLevelId)
                        continue;
                    if (node.Value<int>("$btHash") == targetHash && predicate(node))
                        CompleteObjectiveNode(session, state, bt, nid);
                }
            }
        }

        private static int HandleObjectiveCompleteRequest(Session session, byte[] args)
        {
            if (!TryParseObjectiveCompleteRequest(args, out int btId, out int hostId, out int btType, out int objectiveId))
                return BigWorldModule.CodeInvalidRequest;
            if (States.TryGetValue(session, out SessionState? state)
                && state.Trees.TryGetValue(btId, out BtInstance? bt)
                && !bt.Destroyed)
            {
                CompleteObjectiveNode(session, state, bt, objectiveId);
                return 0;
            }
            if (!BigWorldMainlineModule.IsMainlineWorld(session.BigWorldWorldId) && btType == BtTypeQuest && hostId > 0)
                BigWorldQuestRuntime.OnClientBtObjectiveComplete(session, hostId, objectiveId);
            return 0;
        }

        internal static void OnCombatSignal(Session session, int levelId, int signalId, int placeId = 0, int actorType = 0)
        {
            if (signalId <= 0 || !States.TryGetValue(session, out SessionState? state))
                return;
            foreach (BtInstance bt in state.Trees.Values.Where(t => !t.Destroyed).ToList())
            {
                foreach ((int nid, int objState) in bt.ObjectiveStates.ToList())
                {
                    if (bt.Destroyed)
                        break;
                    if (objState != ObjInProgress || !bt.Nodes.TryGetValue(nid, out JObject? node))
                        continue;
                    if (node.Value<int>("$btHash") != HashObjWaitCombatSignal)
                        continue;
                    if (levelId > 0 && NodeLevelId(bt, node) != levelId)
                        continue;
                    if (node["we"] is not JArray entries || entries.Count == 0)
                        continue;
                    HashSet<int>? matched = bt.MatchedSignals.GetValueOrDefault(nid);
                    bool matchedAny = false;
                    for (int i = 0; i < entries.Count; i++)
                    {
                        if (entries[i] is not JObject entry || entry.Value<int>("si") != signalId)
                            continue;
                        if (entry["api"] is JObject api)
                        {
                            if (api.Value<int>("PlaceId") is > 0 and var reqPid && placeId != reqPid)
                                continue;
                            if (api.Value<int>("ActorType") is > 0 and var reqType && actorType != reqType)
                                continue;
                        }
                        if (matched is null)
                            bt.MatchedSignals[nid] = matched = [];
                        matched.Add(i);
                        matchedAny = true;
                    }
                    if (!matchedAny || matched is null)
                        continue;
                    // EBtWaitCombatSignalCompleteMode: All = 0, Any = 1.
                    int completeMode = node.Value<int?>("cm") ?? 0;
                    if (BuildObjectiveProgress(bt, nid, node) is { } progress)
                        Push(session, "RpcBtObjectiveProgressNotify", BuildObjectiveProgressNotify(bt, nid, progress));
                    if (completeMode == 1 || matched.Count >= entries.Count)
                        CompleteObjectiveNode(session, state, bt, nid);
                }
            }
        }

        internal static int GetIntVar(Session session, int btId, string key)
        {
            if (!States.TryGetValue(session, out SessionState? state))
                return 0;
            if (state.Trees.TryGetValue(btId, out BtInstance? bt) && !bt.Destroyed && bt.IntVars.TryGetValue(key, out int value))
                return value;
            foreach (BtInstance other in state.Trees.Values)
            {
                if (!other.Destroyed && other.IntVars.TryGetValue(key, out int fallback))
                    return fallback;
            }
            return 0;
        }

        internal static void SetIntVar(Session session, string key, int value)
        {
            if (!States.TryGetValue(session, out SessionState? state))
                return;
            foreach (BtInstance bt in state.Trees.Values.Where(t => !t.Destroyed).ToList())
                SetIntVar(session, state, bt, key, value);
        }

        private static void SetIntVar(Session session, SessionState state, BtInstance bt, string key, int value)
        {
            bt.IntVars[key] = value;
            Push(session, "RpcBtSyncVars", BigWorldXRpc.Args(
                bt.BtId,
                new object?[] { new Dictionary<int, byte[]> { [1] = BigWorldXRpc.VarModifySet(key, value) } }));
            foreach ((int nid, int objState) in bt.ObjectiveStates.ToList())
            {
                if (objState != ObjInProgress || !bt.Nodes.TryGetValue(nid, out JObject? node))
                    continue;
                if (node.Value<int>("$btHash") == HashObjCheckIntVar && CheckIntVarCondition(bt, node))
                    CompleteObjectiveNode(session, state, bt, nid);
            }
        }

        // EIntCheckType (7.0 dump.cs, matching BigWorldQuestRuntime): 1 GreaterThan, 2 GreaterThanAndEquals,
        // 3 Equals, 4 LessThanAndEquals, 5 LessThan.
        private static bool CheckIntVarCondition(BtInstance bt, JObject node)
        {
            bool raw = CompareInt(bt.IntVars.GetValueOrDefault(node.Value<string>("k") ?? string.Empty), node.Value<int>("ct"), node.Value<int>("v"));
            return node.Value<bool>("in") ? !raw : raw;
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

            if (node["plcg"] is JObject plcg && !EvaluatePreLoadConditionGroup(session, plcg))
            {
                FinishNode(session, state, bt, nodeId, NodeFinishedFailure, allowRollback: false);
                return;
            }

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
                    bt.ParallelFailed[nodeId] = 0;
                    foreach (int child in children)
                    {
                        if (bt.Destroyed || bt.NodeStates.GetValueOrDefault(nodeId) != NodeRunning)
                            return;
                        EnterNode(session, state, bt, child);
                    }
                    return;
                }
                case HashAction or HashSucceed or HashFail:
                {
                    if (hash == HashFail && HasFailTrigger(node))
                        return; // Stays running until its fail condition triggers (foptd/fot/fopet/foto).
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

            if (!bt.Nodes.TryGetValue(nodeId, out JObject? node))
            {
                Push(session, "RpcBtObjectiveStartUpComplete", BuildObjectiveStartUpComplete(bt, nodeId));
                return;
            }
            int hash = node.Value<int>("$btHash");
            int objLevelId = NodeLevelId(bt, node);
            bool completesNow =
                (hash == HashObjEnterLevel && node.Value<int>("tli") == BigWorldModule.ActiveLevelId(session))
                || (hash == HashObjCheckIntVar && CheckIntVarCondition(bt, node))
                || (hash == HashObjInteractComplete && bt.CompletedInteracts.Any(c => MatchesInteractNode(node, c.TargetType, c.PlaceId, c.OptionId)))
                || (hash == HashObjKillEnemy && IsKillEnemyComplete(bt, node))
                || (hash == HashObjMobSpawnerState
                    && BigWorldMobSpawner.TryGetState(session, objLevelId, node.Value<int>("spi"), out int curSpState)
                    && curSpState == node.Value<int>("s"))
                || (hash == HashObjMobSpawnerWaveState
                    && BigWorldMobSpawner.TryGetWaveState(session, objLevelId, node.Value<int>("spi"), node.Value<int>("wn"), out int curWaveState)
                    && curWaveState == node.Value<int>("s"))
                || (hash == HashObjCheckLevelPlayState
                    && LevelPlaysById.Value.TryGetValue(node.Value<int>("lpi"), out DlcLevelPlayBtTable? lpCfg)
                    && GetOrInitLevelPlay(state, lpCfg).State == node.Value<int>("lps"))
                || (hash == HashObjTimeOut && node.Value<float>("ti") <= 0f);

            if (!completesNow)
                AddObjectiveNavs(session, state, bt, nodeId, node);
            Push(session, "RpcBtObjectiveStartUpComplete", BuildObjectiveStartUpComplete(bt, nodeId));

            if (completesNow)
            {
                CompleteObjectiveNode(session, state, bt, nodeId);
                return;
            }
            if (hash == HashObjTimeOut)
            {
                float seconds = node.Value<float>("ti");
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

        private static void CompleteObjectiveNode(Session session, SessionState state, BtInstance bt, int nodeId)
        {
            if (bt.Destroyed || bt.ObjectiveStates.GetValueOrDefault(nodeId) != ObjInProgress || !bt.Nodes.TryGetValue(nodeId, out JObject? node))
                return;
            RemoveObjectiveNavs(session, bt, nodeId);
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

        private static void FinishNode(Session session, SessionState state, BtInstance bt, int nodeId, int nodeState, int? objectiveState = null, bool allowRollback = true)
        {
            if (bt.Destroyed || !bt.Nodes.TryGetValue(nodeId, out JObject? node))
                return;
            bt.NodeStates[nodeId] = nodeState;
            Push(session, "RpcUpdateBtNodeState", BuildUpdateBtNodeState(bt, nodeId, nodeState, objectiveState));

            if (nodeState == NodeFinishedSuccess && bt.BtType == BtTypeQuest && bt.QuestId > 0)
            {
                RecordMainlineBtNodeFinished(session.player, bt.QuestId, nodeId);
                BigWorldRewardDistribution.OnBtNodeCompleted(session, bt.QuestId, nodeId);
                CommanderModule.TryAutoUnlockSkills(session);
            }

            if (nodeState == NodeFinishedFailure && allowRollback && node.Value<bool>("isp"))
            {
                RollbackSavePoint(session, state, bt, nodeId);
                return;
            }

            if (nodeId == bt.RootNodeId)
            {
                DestroyTree(session, state, bt, succeeded: nodeState == NodeFinishedSuccess);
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
                    FinishNode(session, state, bt, parentId, NodeFinishedFailure, allowRollback: allowRollback);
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
                List<int> requiredChildren = children
                    .Where(cid => !bt.Nodes.TryGetValue(cid, out JObject? ch)
                        || (ch.Value<bool?>("opt") != true && ch.Value<int>("$btHash") != HashFail))
                    .ToList();
                bool isOptionalChild = node.Value<bool?>("opt") == true;
                if (isOptionalChild && requiredChildren.Count > 0)
                    return; // Optional parallel branches (e.g. Q70102 N29/N30) do not satisfy required parallel completion count.
                int effectiveCount = requiredChildren.Count > 0 ? requiredChildren.Count : children.Count;
                int need = parent.Value<int?>("ncc") is > 0 and var n ? Math.Min(n, effectiveCount) : effectiveCount;
                if (nodeState == NodeFinishedSuccess)
                {
                    int done = bt.ParallelDone.GetValueOrDefault(parentId) + 1;
                    bt.ParallelDone[parentId] = done;
                    if (done >= need)
                    {
                        foreach (int sibling in children)
                            if (sibling != nodeId)
                                CancelRunningSubtree(session, bt, sibling);
                        FinishNode(session, state, bt, parentId, NodeFinishedSuccess);
                    }
                    else if (done + bt.ParallelFailed.GetValueOrDefault(parentId) >= effectiveCount)
                    {
                        foreach (int sibling in children)
                            if (sibling != nodeId)
                                CancelRunningSubtree(session, bt, sibling);
                        FinishNode(session, state, bt, parentId, NodeFinishedFailure, allowRollback: allowRollback);
                    }
                }
                else
                {
                    int failed = bt.ParallelFailed.GetValueOrDefault(parentId) + 1;
                    bt.ParallelFailed[parentId] = failed;
                    int done = bt.ParallelDone.GetValueOrDefault(parentId);
                    if ((node.Value<int>("$btHash") == HashFail && allowRollback) || (done + failed >= effectiveCount && done < need))
                    {
                        foreach (int sibling in children)
                            if (sibling != nodeId)
                                CancelRunningSubtree(session, bt, sibling);
                        FinishNode(session, state, bt, parentId, NodeFinishedFailure, allowRollback: allowRollback);
                    }
                }
            }
        }

        private static bool HasFailTrigger(JObject node) =>
            node.Value<bool>("foptd")
            || node.Value<bool>("fot")
            || node["fopet"] is JObject
            || node["foto"] is JObject;

        private static void TriggerPlayerTeamDieFailNodes(Session session, SessionState state, int levelId)
        {
            foreach (BtInstance bt in state.Trees.Values.ToList())
            {
                if (bt.Destroyed)
                    continue;
                foreach (int nodeId in bt.NodeStates.Keys.ToList())
                {
                    if (bt.Destroyed || bt.NodeStates.GetValueOrDefault(nodeId) != NodeRunning || bt.TriggeredFailNodes.Contains(nodeId))
                        continue;
                    if (!bt.Nodes.TryGetValue(nodeId, out JObject? node)
                        || node.Value<int>("$btHash") != HashFail
                        || !node.Value<bool>("foptd")
                        || NodeLevelId(bt, node) != levelId)
                        continue;
                    bt.TriggeredFailNodes.Add(nodeId);
                    JArray actions = node["ac"] as JArray ?? new JArray();
                    BigWorldLevelActions.Run(session, actions,
                        new BtFailActionContext(bt.BtId, bt.QuestId, bt.BtType, nodeId, levelId),
                        () => FinishNode(session, state, bt, nodeId, NodeFinishedFailure));
                }
            }
        }

        internal static void OnPlayerEnterTrigger(Session session, int levelId, int actorType, int placeId, int triggerId)
        {
            if (levelId <= 0 || actorType <= 0 || placeId <= 0 || triggerId <= 0 || !States.TryGetValue(session, out SessionState? state))
                return;
            foreach (BtInstance bt in state.Trees.Values.ToList())
            {
                if (bt.Destroyed)
                    continue;
                foreach (int nodeId in bt.NodeStates.Keys.ToList())
                {
                    if (bt.Destroyed || bt.NodeStates.GetValueOrDefault(nodeId) != NodeRunning || bt.TriggeredFailNodes.Contains(nodeId))
                        continue;
                    if (!bt.Nodes.TryGetValue(nodeId, out JObject? node)
                        || node.Value<int>("$btHash") != HashFail
                        || NodeLevelId(bt, node) != levelId
                        || node["fopet"] is not JObject fopet
                        || fopet.Value<int>("api") != placeId
                        || fopet.Value<int>("at") != actorType
                        || fopet.Value<int>("ti") != triggerId)
                        continue;
                    bt.TriggeredFailNodes.Add(nodeId);
                    JArray actions = node["ac"] as JArray ?? new JArray();
                    BigWorldLevelActions.Run(session, actions,
                        new BtFailActionContext(bt.BtId, bt.QuestId, bt.BtType, nodeId, levelId),
                        () => FinishNode(session, state, bt, nodeId, NodeFinishedFailure));
                }
            }
        }

        // Rolls back a failed SavePoint (isp == true) using the client's RpcBtRollbackBegin -> RpcDestroyBt ->
        // RpcBtRollbackEnd -> RpcBtStart sequence so client _nodes, _finishedNodeIds, and navpoint maps reset cleanly.
        private static void RollbackSavePoint(Session session, SessionState state, BtInstance bt, int savePointNodeId)
        {
            if (bt.Destroyed || !bt.Nodes.TryGetValue(savePointNodeId, out JObject? spNode))
                return;
            int levelId = NodeLevelId(bt, spNode);
            Push(session, "RpcBtRollbackBegin", BuildBtRollbackBegin(bt));
            Push(session, "RpcDestroyBt", BuildDestroyBt(bt));

            HashSet<int> toUnload = [];
            void ResetSubtree(int nid)
            {
                if (!bt.Nodes.TryGetValue(nid, out JObject? n))
                    return;
                foreach (int child in ChildrenOf(n))
                    ResetSubtree(child);
                if (n["enteac"] is JArray enterActions)
                {
                    foreach (JToken tok in enterActions)
                    {
                        if (tok is JObject act && act.Value<int>("ActionType") == 12001 && act["Params"] is JObject p)
                        {
                            HashSet<int> whitelist = (p["AutoUnloadWhiteList"] as JArray ?? [])
                                .Select(x => x.Value<int>())
                                .ToHashSet();
                            foreach (JToken pidTok in p["PlaceIdList"] as JArray ?? [])
                            {
                                int pid = pidTok.Value<int>();
                                if (pid > 0 && !whitelist.Contains(pid)
                                    && BigWorldActors.TryGetUuid(session, levelId, BigWorldActors.SceneObjectType, pid, out _))
                                    toUnload.Add(pid);
                            }
                        }
                    }
                }
                bt.NavPoints.Remove(nid); // Client already destroyed navpoints via RpcDestroyBt.
                bt.NodeStates.Remove(nid);
                bt.ObjectiveStates.Remove(nid);
                bt.SeqIndex.Remove(nid);
                bt.ParallelDone.Remove(nid);
                bt.ParallelFailed.Remove(nid);
                bt.MatchedSignals.Remove(nid);
                bt.TriggeredFailNodes.Remove(nid);
            }
            ResetSubtree(savePointNodeId);
            if (toUnload.Count > 0)
                BigWorldActors.UnloadSceneObjects(session, levelId, toUnload);
            state.DeadPlayerUuids.Clear();

            List<int> ancestors = [];
            HashSet<int> seenAnc = [];
            int cur = spNode.Value<int>("pi");
            while (cur > 0 && seenAnc.Add(cur) && bt.Nodes.TryGetValue(cur, out JObject? ancNode))
            {
                ancestors.Add(cur);
                if (cur == bt.RootNodeId)
                    break;
                cur = ancNode.Value<int>("pi");
            }
            ancestors.Reverse();
            List<int> finishedIds = bt.NodeStates
                .Where(kv => kv.Value == NodeFinishedSuccess)
                .Select(kv => kv.Key)
                .ToList();
            Push(session, "RpcBtRollbackEnd", BuildBtRollbackEnd(bt, ancestors, finishedIds));
            Push(session, "RpcBtStart", BuildBtStart(bt));
            EnterNode(session, state, bt, savePointNodeId);
        }

        private static void CancelRunningSubtree(Session session, BtInstance bt, int nodeId)
        {
            if (!bt.NodeStates.TryGetValue(nodeId, out int st) || st is not (NodeRunning or NodeFinishingSuccess))
                return;
            if (bt.Nodes.TryGetValue(nodeId, out JObject? node))
            {
                foreach (int child in ChildrenOf(node))
                    CancelRunningSubtree(session, bt, child);
            }
            RemoveObjectiveNavs(session, bt, nodeId);
            bt.ObjectiveStates.Remove(nodeId);
            bt.NodeStates[nodeId] = NodeFinishedFailure;
        }

        private static bool EvaluatePreLoadConditionGroup(Session session, JObject plcg)
        {
            if (plcg["ConditionLists"] is not JArray lists || lists.Count == 0)
                return true;
            bool isOrGroup = plcg.Value<int>("LogicOp") == 1;
            bool anyEvaluated = false;
            foreach (JToken listTok in lists)
            {
                if (listTok is not JObject listObj || listObj["Conditions"] is not JArray conds || conds.Count == 0)
                    continue;
                anyEvaluated = true;
                bool listResult = EvaluateConditionList(session, listObj);
                if (isOrGroup && listResult)
                    return true;
                if (!isOrGroup && !listResult)
                    return false;
            }
            return !anyEvaluated || !isOrGroup;
        }

        private static bool EvaluateConditionList(Session session, JObject listObj)
        {
            JArray conds = (JArray)listObj["Conditions"]!;
            bool isOr = listObj.Value<int>("LogicOp") == 1;
            foreach (JToken condTok in conds)
            {
                if (condTok is not JObject c)
                    continue;
                int condType = c.Value<int>("CondType");
                bool raw = condType switch
                {
                    27 => BigWorldConditionService.Check(session.player, c["Params"]?.Value<int>("ConditionId") ?? 0),
                    _ => true,
                };
                bool res = c.Value<bool>("InvertResult") ? !raw : raw;
                if (isOr && res)
                    return true;
                if (!isOr && !res)
                    return false;
            }
            return !isOr;
        }

        internal static void OnMobSpawnerStateChanged(Session session, int levelId, int spawnerPlaceId, int spawnerState)
        {
            if (!States.TryGetValue(session, out SessionState? state))
                return;
            foreach (BtInstance bt in state.Trees.Values.ToList())
            {
                if (bt.Destroyed)
                    continue;
                foreach (int nodeId in bt.ObjectiveStates.Where(kv => kv.Value == ObjInProgress).Select(kv => kv.Key).ToList())
                {
                    if (bt.Nodes.TryGetValue(nodeId, out JObject? node)
                        && node.Value<int>("$btHash") == HashObjMobSpawnerState
                        && NodeLevelId(bt, node) == levelId
                        && node.Value<int>("spi") == spawnerPlaceId
                        && node.Value<int>("s") == spawnerState)
                    {
                        CompleteObjectiveNode(session, state, bt, nodeId);
                    }
                }
            }
        }

        internal static void OnMobSpawnerWaveStateChanged(Session session, int levelId, int spawnerPlaceId, int waveNumber, int waveState)
        {
            if (!States.TryGetValue(session, out SessionState? state))
                return;
            foreach (BtInstance bt in state.Trees.Values.ToList())
            {
                if (bt.Destroyed)
                    continue;
                foreach (int nodeId in bt.ObjectiveStates.Where(kv => kv.Value == ObjInProgress).Select(kv => kv.Key).ToList())
                {
                    if (bt.Nodes.TryGetValue(nodeId, out JObject? node)
                        && node.Value<int>("$btHash") == HashObjMobSpawnerWaveState
                        && NodeLevelId(bt, node) == levelId
                        && node.Value<int>("spi") == spawnerPlaceId
                        && node.Value<int>("wn") == waveNumber
                        && node.Value<int>("s") == waveState)
                    {
                        CompleteObjectiveNode(session, state, bt, nodeId);
                    }
                }
            }
        }

        private static void DestroyTree(Session session, SessionState state, BtInstance bt, bool succeeded = true)
        {
            if (bt.Destroyed)
                return;
            bt.Destroyed = true;
            foreach (int nid in bt.NavPoints.Keys.ToList())
                RemoveObjectiveNavs(session, bt, nid);
            state.Trees.Remove(bt.BtId);
            Push(session, "RpcUpdateBtState", BuildUpdateBtState(bt, BtFinished));
            Push(session, "RpcDestroyBt", BuildDestroyBt(bt));
            if (bt.BtType == BtTypeQuest)
            {
                // XMainLineBW never listens to EVENT_QUEST_FINISH; RpcQuestUpdate(Finished) triggers a spurious
                // "mission complete" popup via XQuest.OnFinish. RpcRemoveQuest removes it cleanly.
                if (!BigWorldMainlineModule.IsMainlineWorld(session.BigWorldWorldId))
                    Push(session, "RpcQuestUpdate", BigWorldXRpc.Args(bt.QuestId, BigWorldQuestRuntime.QuestFinished));
                Push(session, "RpcRemoveQuest", BigWorldXRpc.Args(bt.QuestId));
            }
            else if (bt.BtType == BtTypeLevelPlay && LevelPlaysById.Value.TryGetValue(bt.QuestId, out DlcLevelPlayBtTable? lpCfg))
            {
                LevelPlayRuntime rt = GetOrInitLevelPlay(state, lpCfg);
                if (rt.ActiveBtId == bt.BtId)
                    rt.ActiveBtId = 0;
                if (succeeded && rt.State == LevelPlayRunning)
                    CompleteLevelPlay(session, state, lpCfg, rt);
                else if (rt.State == LevelPlayRunning)
                {
                    rt.State = LevelPlayReady;
                    PushLevelPlayStateNotify(session, lpCfg.LevelId, lpCfg.Id, LevelPlayReady);
                }
            }
        }

        internal static Dictionary<int, List<int>>? EvaluateHardModeSettleObjectives(Session session, IReadOnlyList<int> objectiveIds)
        {
            if (objectiveIds.Count == 0 || !States.TryGetValue(session, out SessionState? state))
                return null;
            int activeLevelId = BigWorldModule.ActiveLevelId(session);
            BtInstance? bt = state.Trees.Values.FirstOrDefault(t => !t.Destroyed && t.BtType == BtTypeQuest
                && (activeLevelId <= 0 || t.LevelId == activeLevelId));
            if (bt is null)
                return null;
            List<int> achieved = [];
            foreach (int objId in objectiveIds)
            {
                if (!bt.Nodes.TryGetValue(objId, out JObject? node))
                    continue;
                bool ok = node.Value<bool>("in")
                    ? bt.NodeStates.TryGetValue(objId, out int runSt) && runSt == NodeRunning
                    : bt.NodeStates.TryGetValue(objId, out int finSt) && finSt == NodeFinishedSuccess;
                if (ok)
                    achieved.Add(objId);
            }
            return achieved.Count > 0 ? new Dictionary<int, List<int>> { [bt.QuestId] = achieved } : null;
        }

        internal static void SetNavPointActive(Session session, int objectiveId, int navPointId, bool active)
        {
            if (!States.TryGetValue(session, out SessionState? state))
                return;
            const int navHideIntentional = 2; // ENavPointHideFlags.Intentional
            foreach (BtInstance bt in state.Trees.Values.Where(t => !t.Destroyed))
            {
                if (!bt.NavPoints.TryGetValue(objectiveId, out List<(int ConfigId, int NavId)>? navs))
                    continue;
                foreach ((int cfgId, int navId) in navs)
                {
                    if (cfgId == navPointId)
                        Push(session, "RpcSetNavPointActive", BigWorldXRpc.Args(navId, active, navHideIntentional, true));
                }
            }
        }

        // Spawns 7.0 ARpcAddQuestNavPoint entries for tpa/taa and binds them to the BT objective node via
        // RpcBtObjectiveAddNavPoints {k, oi, npim: {configId -> navId}} so XBtTrackModule displays the waypoint.
        private static void AddObjectiveNavs(Session session, SessionState state, BtInstance bt, int nodeId, JObject node)
        {
            if (bt.NavPoints.ContainsKey(nodeId))
                return;
            int levelId = NodeLevelId(bt, node);
            bool isOptional = node.Value<bool?>("opt") == true;
            bool dontNeedPathPrompt = node.Value<bool?>("dnpp") == true;
            int questType = bt.QuestType;
            int navStyleId = bt.NavPointStyleId;
            List<(int ConfigId, int NavId)> added = [];

            static List<float> Vec3(JToken? tok) => tok is JArray arr && arr.Count >= 3
                ? [(float)arr[0], (float)arr[1], (float)arr[2]]
                : [0f, 0f, 0f];

            void Spawn(string rpc, JToken arg, object target)
            {
                int configId = arg.Value<int?>("Id") ?? 0;
                int navId = ((++state.NextNavSeq) << 4) | BigWorldXRpc.ServerControllerId;
                bool initHide = arg.Value<bool?>("InitHide") ?? false;
                object? hideFlags = initHide ? (byte)2 : null;
                Push(session, rpc, BigWorldXRpc.Args(
                    navId, levelId, bt.QuestId, navStyleId,
                    Vec3(arg["DisplayOffset"]), arg.Value<bool?>("ShowEffect") ?? false, arg.Value<bool?>("ForceMapPinActive") ?? false,
                    nodeId, initHide, (float)(arg.Value<double?>("Radius") ?? 0), arg.Value<int?>("FloorNum") ?? 0,
                    hideFlags, dontNeedPathPrompt, arg.Value<string?>("EffectName"), bt.BtId, isOptional, questType, target));
                added.Add((configId, navId));
            }

            foreach (JToken arg in node["tpa"] as JArray ?? [])
                Spawn("RpcAddQuestNavPoint", arg, Vec3(arg["Position"]));
            foreach (JToken arg in node["taa"] as JArray ?? [])
            {
                string? rpc = arg.Value<int?>("TargetType") switch
                {
                    BigWorldActors.NpcType => "RpcAddQuestNavPointForLevelNpc",
                    BigWorldActors.SceneObjectType => "RpcAddQuestNavPointForLevelSceneObject",
                    _ => null,
                };
                if (rpc is not null)
                    Spawn(rpc, arg, arg.Value<int?>("PlaceId") ?? 0);
            }
            if (added.Count == 0)
                return;
            bt.NavPoints[nodeId] = added;
            Push(session, "RpcBtObjectiveAddNavPoints", BuildObjectiveAddNavPoints(bt, nodeId, added));
        }

        private static void RemoveObjectiveNavs(Session session, BtInstance bt, int nodeId)
        {
            if (!bt.NavPoints.Remove(nodeId, out List<(int ConfigId, int NavId)>? navs))
                return;
            foreach ((_, int navId) in navs)
                Push(session, "RpcRemoveNavPoint", BigWorldXRpc.Args(navId));
        }

        internal static bool IsAnyObjectiveInProgress(Session session, int btHostId, IEnumerable<int> objectiveIds)
        {
            if (btHostId <= 0 || !States.TryGetValue(session, out SessionState? state))
                return false;
            HashSet<int> targets = objectiveIds.Where(id => id > 0).ToHashSet();
            if (targets.Count == 0)
                return false;
            foreach (BtInstance bt in state.Trees.Values)
            {
                if (bt.Destroyed || bt.QuestId != btHostId)
                    continue;
                foreach (int nid in targets)
                    if (bt.ObjectiveStates.TryGetValue(nid, out int st) && st == ObjInProgress)
                        return true;
            }
            return false;
        }

        private static void RecordMainlineBtNodeFinished(AscNet.Common.Database.Player player, int questId, int nodeId)
        {
            AscNet.Common.Database.BigWorldMainlineData data = AscNet.Common.Database.BigWorldMainlineData.LoadOrCreate(player.PlayerData.Id);
            if (!data.FinishedBtNodes.TryGetValue(questId, out List<int>? list))
            {
                list = [];
                data.FinishedBtNodes[questId] = list;
            }
            if (!list.Contains(nodeId))
            {
                list.Add(nodeId);
                data.Save();
            }
        }

        private static List<int> ChildrenOf(JObject node) =>
            node["chs"] is JArray arr ? arr.Values<int>().ToList() : [];

        private static int NodeLevelId(BtInstance bt, JObject node) =>
            node.Value<int?>("li") is > 0 and var li ? li : bt.LevelId;

        private static void Push(Session session, string rpcName, byte[] content) =>
            session.SendPush("XRpcCommon", BigWorldXRpc.Common(rpcName, content, 0));

        #region Wire Builders (7.0 dump.cs StatusSyncFight.LevelManager.BehaviorTree)

        private static void WriteBtKey(ref MessagePackWriter w, BtInstance bt) =>
            WriteBtKey(ref w, bt.BtId, bt.QuestId, bt.BtType);

        private static void WriteBtKey(ref MessagePackWriter w, int btId, int hostId, int btType)
        {
            w.WriteMapHeader(3);
            w.Write("i"); BigWorldXRpc.WriteInt(ref w, btId);
            w.Write("hi"); BigWorldXRpc.WriteInt(ref w, hostId);
            w.Write("t"); BigWorldXRpc.WriteInt(ref w, btType);
        }

        // RpcActivateQuests [ [ RepQuest [Id, State, Steps, FinishedObjectiveIds, RepBt] ] ]
        private static byte[] BuildActivateQuest(BtInstance bt) => BigWorldModule.Pack((ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(1);
            w.WriteArrayHeader(1);
            w.WriteArrayHeader(5);
            BigWorldXRpc.WriteInt(ref w, bt.QuestId);
            BigWorldXRpc.WriteInt(ref w, BigWorldQuestRuntime.QuestReady);
            w.WriteArrayHeader(0);
            w.WriteArrayHeader(0);
            WriteRepBt(ref w, bt);
        });

        private static byte[] BuildRepBtStandalone(BtInstance bt) => BigWorldModule.Pack((ref MessagePackWriter w) => WriteRepBt(ref w, bt));

        // RepBt {i, s, nrs, fnis, ctx} where ctx is XLevelLogicLaunchQuestContext (BtType=0) or XLevelLogicLaunchLevelPlayContext (BtType=1).
        private static void WriteRepBt(ref MessagePackWriter w, BtInstance bt, int btState = BtInActive,
            IReadOnlyList<int>? runningNodes = null, IReadOnlyList<int>? finishedNodeIds = null)
        {
            w.WriteMapHeader(5);
            w.Write("i"); BigWorldXRpc.WriteInt(ref w, bt.BtId);
            w.Write("s"); BigWorldXRpc.WriteInt(ref w, btState);
            w.Write("nrs");
            if (runningNodes is { Count: > 0 })
            {
                w.WriteMapHeader(runningNodes.Count);
                foreach (int nid in runningNodes)
                {
                    BigWorldXRpc.WriteInt(ref w, nid);
                    w.WriteMapHeader(3);
                    w.Write("i"); BigWorldXRpc.WriteInt(ref w, nid);
                    w.Write("s"); BigWorldXRpc.WriteInt(ref w, NodeRunning);
                    w.Write("obj"); w.WriteNil();
                }
            }
            else
            {
                w.WriteMapHeader(0);
            }
            w.Write("fnis");
            if (finishedNodeIds is { Count: > 0 })
            {
                w.WriteArrayHeader(finishedNodeIds.Count);
                foreach (int fid in finishedNodeIds)
                    BigWorldXRpc.WriteInt(ref w, fid);
            }
            else
            {
                w.WriteArrayHeader(0);
            }
            w.Write("ctx");
            if (bt.BtType == BtTypeLevelPlay)
            {
                w.Write("XLevelLogicLaunchLevelPlayContext");
                w.WriteMapHeader(3);
                w.Write("LevelId"); BigWorldXRpc.WriteInt(ref w, bt.LevelId);
                w.Write("LevelPlayId"); BigWorldXRpc.WriteInt(ref w, bt.QuestId);
                w.Write("State"); BigWorldXRpc.WriteInt(ref w, LevelPlayRunning);
            }
            else
            {
                w.Write("XLevelLogicLaunchQuestContext");
                w.WriteMapHeader(3);
                w.Write("QuestId"); BigWorldXRpc.WriteInt(ref w, bt.QuestId);
                w.Write("ObjectiveId"); BigWorldXRpc.WriteInt(ref w, 0);
                w.Write("ObjectiveState"); BigWorldXRpc.WriteInt(ref w, 0);
            }
        }

        private static byte[] BuildBtRollbackBegin(BtInstance bt) => BigWorldModule.Pack((ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(1);
            w.Write("BtKey"); WriteBtKey(ref w, bt);
        });

        private static byte[] BuildBtRollbackEnd(BtInstance bt, IReadOnlyList<int> runningAncestors, IReadOnlyList<int> finishedNodeIds) => BigWorldModule.Pack((ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(1);
            w.Write("TreeRep"); WriteRepBt(ref w, bt, BtRunning, runningAncestors, finishedNodeIds);
        });

        // Serializes 7.0 RepQuestObjective*Progress for XBtObjective* subclasses that override DeserializeProgress.
        private static byte[]? BuildObjectiveProgress(BtInstance bt, int nodeId, JObject? node)
        {
            if (node is null)
                return null;
            return node.Value<int>("$btHash") switch
            {
                // RepQuestObjectiveInteractCompleteProgress [Count]
                HashObjInteractComplete => BigWorldXRpc.Args(
                    bt.CompletedInteracts.Count(c => MatchesInteractNode(node, c.TargetType, c.PlaceId, c.OptionId))),
                // RepQuestObjectiveNarrativeCompleteProgress [Count]
                HashObjNarrativeComplete => BigWorldXRpc.Args(0),
                // RepQuestObjectiveWaitCombatSignalProgress [ReceivedCount, TotalCount]
                HashObjWaitCombatSignal => BigWorldXRpc.Args(
                    bt.MatchedSignals.TryGetValue(nodeId, out HashSet<int>? matched) ? matched.Count : 0,
                    (node.Value<int?>("cm") ?? 0) == 1 ? 1 : Math.Max(1, (node["we"] as JArray)?.Count ?? 0)),
                // RepQuestObjectiveKillEnemyProgress ([MessagePackObject(True)]: KilledEnemies, TotalCount)
                HashObjKillEnemy => BigWorldModule.Pack((ref MessagePackWriter w) =>
                {
                    List<int> required = [];
                    if (node["eel"] is JArray eel) required.AddRange(eel.Values<int>().Where(id => id > 0));
                    if (node["tlel"] is JArray tlel) required.AddRange(tlel.Values<int>().Where(id => id > 0));
                    List<int> killed = required.Where(id => bt.DeadNpcPlaceIds.Contains(id)).Distinct().ToList();
                    w.WriteMapHeader(2);
                    w.Write("KilledEnemies");
                    w.WriteArrayHeader(killed.Count);
                    foreach (int id in killed) BigWorldXRpc.WriteInt(ref w, id);
                    w.Write("TotalCount");
                    BigWorldXRpc.WriteInt(ref w, required.Count);
                }),
                _ => null,
            };
        }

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
                bt.Nodes.TryGetValue(nodeId, out JObject? node);
                byte[]? progress = BuildObjectiveProgress(bt, nodeId, node);
                w.WriteMapHeader(3);
                w.Write("s"); BigWorldXRpc.WriteInt(ref w, os);
                w.Write("p");
                if (progress is null) w.WriteNil(); else w.Write(progress);
                w.Write("npi"); w.WriteMapHeader(0);
            }
            else
            {
                w.WriteNil();
            }
        });

        private static byte[] BuildObjectiveProgressNotify(BtInstance bt, int objectiveId, byte[] progressData) => BigWorldModule.Pack((ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(3);
            w.Write("k"); WriteBtKey(ref w, bt);
            w.Write("oi"); BigWorldXRpc.WriteInt(ref w, objectiveId);
            w.Write("pd"); w.Write(progressData);
        });

        private static byte[] BuildObjectiveAddNavPoints(BtInstance bt, int objectiveId, List<(int ConfigId, int NavId)> navs) => BigWorldModule.Pack((ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(3);
            w.Write("k"); WriteBtKey(ref w, bt);
            w.Write("oi"); BigWorldXRpc.WriteInt(ref w, objectiveId);
            w.Write("npim");
            w.WriteMapHeader(navs.Count);
            foreach ((int configId, int navId) in navs)
            {
                BigWorldXRpc.WriteInt(ref w, configId);
                BigWorldXRpc.WriteInt(ref w, navId);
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
        private static bool TryParseObjectiveCompleteRequest(byte[] args, out int btId, out int hostId, out int btType, out int objectiveId)
        {
            btId = hostId = btType = objectiveId = 0;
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
                                switch (reader.ReadString())
                                {
                                    case "i": btId = reader.ReadInt32(); haveKey = true; break;
                                    case "hi": hostId = reader.ReadInt32(); break;
                                    case "t": btType = reader.ReadInt32(); break;
                                    default: reader.Skip(); break;
                                }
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
