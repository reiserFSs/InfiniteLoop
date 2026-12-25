using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.Table.V2.share.statussyncfight.level.sceneconfig;
using Newtonsoft.Json.Linq;

namespace AscNet.GameServer.Handlers.BigWorld
{
    // Server implementations of native level actions, keyed by ELevelActionType. Every ServerOnly / ServerThenClient
    // type of LevelActionExecMode.tsv is registered (ServerThenClient handlers are the server half only; the runner
    // dispatches the client half). Registration is split by concern over the partial class files.
    internal static partial class BigWorldActionHandlers
    {
        internal static readonly Dictionary<int, Action<ActionEnv>> Table = Build();

        private static Dictionary<int, Action<ActionEnv>> Build()
        {
            Dictionary<int, Action<ActionEnv>> table = new();
            RegisterCore(table);
            RegisterTeamInstance(table);
            RegisterWorldState(table);
            RegisterV70(table);
            return table;
        }

        private static void RegisterCore(Dictionary<int, Action<ActionEnv>> t)
        {
            t[1001] = ActivateTeleporter;
            t[3000] = CalculateVar;
            t[5001] = EnableActorInteractable;
            t[12000] = e => BigWorldActors.LoadLevelNpcs(e.Session, e.LevelId, PlaceIds(e));
            t[12001] = e => BigWorldActors.LoadSceneObjects(e.Session, e.LevelId, PlaceIds(e));
            t[19002] = SetVar;
            t[19010] = e =>
            {
                int objId = e.Params.Value<int>("QuestObjectiveId");
                int navId = e.Params.Value<int>("NavPointId");
                bool active = e.Params.Value<bool>("Active");
                if (e.Context is BtActionContextBase)
                    BigWorldBtRuntime.SetNavPointActive(e.Session, objId, navId, active);
                else
                    BigWorldQuestRuntime.SetNavPointActive(e.Session, objId, navId, active);
            };
            t[21000] = e => BigWorldQuestRuntime.UnderTakeSelfQuest(e.Session, RequireQuest(e).QuestId);
            t[21001] = e => BigWorldActors.UnloadLevelNpcs(e.Session, e.LevelId, PlaceIds(e));
            t[21002] = e => BigWorldActors.UnloadSceneObjects(e.Session, e.LevelId, PlaceIds(e));
            t[21003] = e => BigWorldQuestRuntime.UnlockBranchQuestResult(e.Session, e.Params.Value<int>("BranchQuestResultId"),
                e.Params.Value<int?>("QuestId"));
        }

        private static readonly Lazy<Dictionary<(int LevelId, int ActorGroupId), int[]>> ActorGroupsByLevel = new(() =>
        {
            ILookup<(string, int), LevelActorGroupTable> byGroup = TableReaderV2.Parse<LevelActorGroupTable>()
                .ToLookup(row => (row.Sector ?? string.Empty, row.ConfigGroupId));
            Dictionary<(int, int), int[]> map = new();
            foreach (var level in BigWorldModule.Levels.Value.Values)
            {
                foreach (int cfgGroupId in level.ConfigGroups.Concat(level.DeferredConfigGroups))
                {
                    foreach (LevelActorGroupTable row in byGroup[BigWorldModule.GroupKey(level, cfgGroupId)])
                    {
                        if (string.IsNullOrWhiteSpace(row.ObjectIds))
                            continue;
                        int[] ids = row.ObjectIds.Split(',', StringSplitOptions.RemoveEmptyEntries)
                            .Select(s => int.TryParse(s.Trim(), out int v) ? v : 0)
                            .Where(v => v > 0)
                            .ToArray();
                        map[(level.Id, row.ActorGroupId)] = ids;
                    }
                }
            }
            return map;
        });

        private static IEnumerable<int> PlaceIds(ActionEnv e)
        {
            if (e.Params.Value<bool?>("UseCommonPlaceIdParam") == true && e.Params["PlaceIdParam"] is JObject param)
            {
                int type = param.Value<int>("PlaceIdType");
                if (type == 0)
                {
                    int pid = param.Value<int>("PlaceId");
                    return pid > 0 ? [pid] : [];
                }
                if (type == 1 && param["PlaceIds"] is JArray arr)
                    return arr.Values<int>().Where(id => id > 0);
                if (type == 2)
                {
                    int gid = param.Value<int>("GroupId");
                    return gid > 0 && ActorGroupsByLevel.Value.TryGetValue((e.LevelId, gid), out int[]? ids) ? ids : [];
                }
                return [];
            }
            return e.Params["PlaceIdList"] is JArray list ? list.Values<int>() : [];
        }

        private static QuestActionContext RequireQuest(ActionEnv e) => e.Context as QuestActionContext
            ?? throw new InvalidDataException($"Level action {e.ActionType} needs a quest context, got {e.Context.GetType().Name}.");

        // 5001 EnableActorInteractableComponent [PlaceId, ActorType, Enable, UseCommonPlaceIdParam, PlaceIdParam]; retail: RpcSetInteractableCmpEnableRequest.
        private static void EnableActorInteractable(ActionEnv e)
        {
            int actorType = e.Params.Value<int>("ActorType");
            bool enable = e.Params.Value<bool>("Enable");
            if (e.Params.Value<bool?>("UseCommonPlaceIdParam") == true)
            {
                foreach (int pid in PlaceIds(e))
                    BigWorldActors.SetInteractable(e.Session, e.LevelId, actorType, pid, enable);
                return;
            }
            BigWorldActors.SetInteractable(e.Session, e.LevelId, actorType, e.Params.Value<int>("PlaceId"), enable);
        }

        // 1001 ActivateTeleporter: persisted activation + NotifyBigWorldActivateTeleporter (BigWorldModule) and, when the
        // scene object is live in the level, its RpcActiveTeleporterNotify (retail 1574/1575 order: notify, component push).
        private static void ActivateTeleporter(ActionEnv e)
        {
            foreach (int placeId in e.Params["SceneObjectPlaceIdList"]!.Values<int>())
                if (BigWorldModule.ActivateTeleporter(e.Session, e.LevelId, placeId)
                    && BigWorldActors.TryGetUuid(e.Session, e.LevelId, BigWorldActors.SceneObjectType, placeId, out int uuid))
                    e.Session.SendPush("XRpcComponentAction", BigWorldXRpc.ComponentAction("RpcActiveTeleporterNotify", BigWorldXRpc.Args(), e.LevelId, uuid));
        }

        private const int IntVar = 1, FloatVar = 2, BoolVar = 3; // EVarType

        // 19002 SetVar [Key, VarType, Bool/Int/FloatValue] -> the quest's var block (QuestRuntime persists it).
        private static void SetVar(ActionEnv e)
        {
            int varType = e.Params.Value<int>("VarType");
            object value = varType switch
            {
                IntVar => e.Params.Value<int?>("IntValue") ?? throw new InvalidDataException("SetVar Int without IntValue."),
                FloatVar => e.Params.Value<float?>("FloatValue") ?? throw new InvalidDataException("SetVar Float without FloatValue."),
                BoolVar => e.Params.Value<bool?>("BoolValue") ?? throw new InvalidDataException("SetVar Bool without BoolValue."),
                _ => throw new InvalidDataException($"SetVar VarType {varType} is not supported (Vector vars are not editable in configs)."),
            };
            if (e.Context is BtActionContextBase)
            {
                if (varType == IntVar)
                    BigWorldBtRuntime.SetIntVar(e.Session, e.Params.Value<string>("Key")!, (int)value);
                return;
            }
            BigWorldQuestRuntime.SetVar(e.Session, RequireQuest(e).QuestId, varType, e.Params.Value<string>("Key")!, value);
        }

        // 3000 CalculateVar: Result = Left <MathOp> Right (EVarMathOp 1 + 2 - 3 x 4 /); operands are var refs or literals,
        // unset vars read as the type default (XVarBlock.GetValueOrDefault); the result is stored in the ResultVarToken's type.
        private static void CalculateVar(ActionEnv e)
        {
            BtActionContextBase? bt = e.Context as BtActionContextBase;
            int questId = bt is null ? RequireQuest(e).QuestId : 0;
            int? btId = bt?.BtId;
            double left = Operand(e, questId, btId, (JObject)e.Params["LeftVarToken"]!);
            double right = Operand(e, questId, btId, (JObject)e.Params["RightVarToken"]!);
            double result = e.Params.Value<int>("MathOp") switch
            {
                1 => left + right,
                2 => left - right,
                3 => left * right,
                4 => right == 0 ? throw new InvalidDataException("CalculateVar division by zero.") : left / right,
                var op => throw new InvalidDataException($"CalculateVar MathOp {op} is not supported."),
            };
            JObject target = (JObject)e.Params["ResultVarToken"]!;
            int type = target.Value<int>("VarType");
            if (bt is not null)
            {
                if (type == IntVar)
                    BigWorldBtRuntime.SetIntVar(e.Session, target.Value<string>("StrKey")!, (int)result);
                return;
            }
            object stored = type switch
            {
                IntVar => (int)result,
                FloatVar => (float)result,
                BoolVar => result != 0,
                _ => throw new InvalidDataException($"CalculateVar result VarType {type} is not supported."),
            };
            BigWorldQuestRuntime.SetVar(e.Session, questId, type, target.Value<string>("StrKey")!, stored);
        }

        private static double Operand(ActionEnv e, int questId, int? btId, JObject token)
        {
            if (token["Literal"] is JObject literal)
                return literal["Value"] is { Type: JTokenType.Boolean } flag ? (flag.Value<bool>() ? 1 : 0) : literal.Value<double>("Value");
            if (btId is { } activeBtId)
                return BigWorldBtRuntime.GetIntVar(e.Session, activeBtId, token.Value<string>("StrKey")!);
            object? value = BigWorldQuestRuntime.GetVar(e.Session.player, questId, token.Value<int>("VarType"), token.Value<string>("StrKey")!);
            return value switch { null => 0, bool b => b ? 1 : 0, _ => Convert.ToDouble(value) };
        }
    }
}
