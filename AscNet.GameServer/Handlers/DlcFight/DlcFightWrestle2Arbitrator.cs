using AscNet.Common.Util;
using AscNet.GameServer.Handlers.BigWorld;
using AscNet.Table.V2.share.statussyncfight.gameplay.relink;
using MessagePack;

namespace AscNet.GameServer.Handlers.DlcFight;

/// <summary>
/// Faithful server-authoritative port of 7.0 <c>StatusSyncFight.XWrestle2LocalServer</c>.
/// All clash parameters, QTE windows, advantage deltas, punish thresholds, and action durations come
/// from authoritative <c>Wrestle2Config.tsv</c>, <c>Counter2Config.tsv</c>, and <c>Wrestle2Action.tsv</c>.
/// </summary>
internal sealed class DlcFightWrestle2Arbitrator
{
    public const int FlowNone = 0;
    public const int FlowTWrestle = 1;
    public const int FlowNonTParry = 2;

    public const int StageNone = 0;
    public const int StageEnterPerform = 1;
    public const int StageEnterDash = 2;
    public const int StageClash = 3;
    public const int StagePunish = 4;
    public const int StageEndPerform = 5;

    public const int SettleNone = 0;
    public const int SettleSuccess = 1;
    public const int SettleFail = 2;
    public const int SettleAbort = 3;

    public const int FailNone = 0;
    public const int FailPlayerAdvantageEmpty = 1;
    public const int FailTimeoutBossHigher = 2;
    public const int FailHpReachOne = 3;

    public const int AbortNone = 0;
    public const int AbortBossMissing = 1;
    public const int AbortTRoleMissing = 2;
    public const int AbortBossDead = 3;
    public const int AbortTRoleDead = 4;
    public const int AbortTRoleOffline = 5;
    public const int AbortBossControllerChanged = 6;

    public const int NonTParryOpNone = 0;
    public const int NonTParryOpEnter = 1;
    public const int NonTParryOpAdd = 2;
    public const int NonTParryOpEnd = 3;

    private static readonly Lazy<Dictionary<int, Wrestle2ConfigTable>> Wrestle2Configs = new(() =>
        TableReaderV2.Parse<Wrestle2ConfigTable>().ToDictionary(r => r.Id));

    private static readonly Lazy<List<Counter2ConfigTable>> Counter2Configs = new(() =>
        TableReaderV2.Parse<Counter2ConfigTable>());

    private static readonly Lazy<Dictionary<int, double>> ActionDurations = new(() =>
        TableReaderV2.Parse<Wrestle2ActionTable>()
            .ToDictionary(r => r.Id, r => Math.Max(0.0, r.BeforeTime + r.CastTime + r.AfterTime)));

    private readonly Action<string, byte[], int> _broadcastActorAction;
    private readonly Func<double> _getNowSeconds;
    private readonly Func<int, int> _resolveNpcTemplateId;
    private readonly Func<int, byte> _resolveActorControllerId;

    private int _flowType = FlowNone;
    private int _bossUuid;
    private int _roleUuid;
    private int _wrestleId;
    private Wrestle2ConfigTable? _wrestleCfg;
    private Counter2ConfigTable? _counterCfg;

    private int _stage = StageNone;
    private int _punishTierIndex = -1;
    private float _playerAdvantage;
    private int[] _punishCounts = [];
    private double[] _punishThresholds = [];
    private bool _isActiveEnter;
    private int _nonTParryCount;

    private double _performDeadline;
    private double _activeQteJudgeDeadline;
    private double _dashDeadline;
    private double _clashStartTime;
    private double _lastBossPressTime;
    private double _lastClickTime = double.NegativeInfinity;
    private double _punishDeadline;
    private double _endPerformDeadline;
    private float _lastPunishCheck;

    public int ActorUuid { get; set; }
    public int FlowType => _flowType;
    public int Stage => _stage;
    public float PlayerAdvantage => _playerAdvantage;
    public int NonTParryCount => _nonTParryCount;
    public bool IsActive => _flowType != FlowNone;

    public DlcFightWrestle2Arbitrator(
        Action<string, byte[], int> broadcastActorAction,
        Func<double> getNowSeconds,
        Func<int, int> resolveNpcTemplateId,
        Func<int, byte> resolveActorControllerId)
    {
        _broadcastActorAction = broadcastActorAction;
        _getNowSeconds = getNowSeconds;
        _resolveNpcTemplateId = resolveNpcTemplateId;
        _resolveActorControllerId = resolveActorControllerId;
    }

    public void ResetForStage()
    {
        ActorUuid = 0;
        ResetInternal();
    }

    private void ResetInternal()
    {
        _flowType = FlowNone;
        _bossUuid = 0;
        _roleUuid = 0;
        _wrestleId = 0;
        _wrestleCfg = null;
        _counterCfg = null;
        _stage = StageNone;
        _punishTierIndex = -1;
        _playerAdvantage = 0f;
        _punishCounts = [];
        _punishThresholds = [];
        _isActiveEnter = false;
        _nonTParryCount = 0;
        _performDeadline = 0;
        _activeQteJudgeDeadline = 0;
        _dashDeadline = 0;
        _clashStartTime = 0;
        _lastBossPressTime = 0;
        _lastClickTime = double.NegativeInfinity;
        _punishDeadline = 0;
        _endPerformDeadline = 0;
        _lastPunishCheck = 0f;
    }

    public bool TryHandleRpc(byte senderControllerId, string rpcName, byte[] args, int actorUuid)
    {
        if (actorUuid > 0 && ActorUuid == 0 && rpcName.StartsWith("RpcWrestle2", StringComparison.Ordinal))
            ActorUuid = actorUuid;

        switch (rpcName)
        {
            case "RpcWrestle2ReqEnter":
                HandleReqEnter(args, actorUuid);
                return true;
            case "RpcWrestle2ReqActiveQTE":
                HandleReqActiveQte(senderControllerId, args, actorUuid);
                return true;
            case "RpcWrestle2ReqClickAdvantage":
                HandleReqClickAdvantage(senderControllerId, args, actorUuid);
                return true;
            case "RpcWrestle2ReqChangeAdvantage":
                HandleReqChangeAdvantage(senderControllerId, args, actorUuid);
                return true;
            case "RpcWrestle2NonTParryReq":
                HandleNonTParryReq(args, actorUuid);
                return true;
            case "RpcWrestle2CounterQteButton":
                // Relay Counter QTE button visibility state to all clients on the wrestle2 actor.
                Broadcast("RpcWrestle2CounterQteButton", args, actorUuid);
                return true;
            default:
                return false;
        }
    }

    public void Tick()
    {
        if (_flowType != FlowTWrestle || _wrestleCfg is null)
            return;

        double now = _getNowSeconds();
        switch (_stage)
        {
            case StageEnterPerform:
                double enterTarget = _isActiveEnter ? _activeQteJudgeDeadline : _performDeadline;
                if (now >= enterTarget)
                    EnterDash(now);
                break;

            case StageEnterDash:
                if (now >= _dashDeadline)
                    EnterClash(now);
                break;

            case StageClash:
                TickBossPressure(now);
                break;

            case StagePunish:
                TickBossPressure(now);
                if (_stage == StagePunish && now >= _punishDeadline)
                {
                    if (!TrySettle(now) && !TryTriggerPunish(now))
                    {
                        _stage = StageClash;
                        _punishTierIndex = -1;
                        BroadcastTWrestleState();
                    }
                }
                break;

            case StageEndPerform:
                if (now >= _endPerformDeadline)
                    ResetClashAndBroadcast();
                break;
        }
    }

    public void OnActorDied(int deadActorUuid)
    {
        if (_flowType != FlowTWrestle || _stage is StageNone or StageEndPerform)
            return;
        if (deadActorUuid == _bossUuid)
            Settle(SettleAbort, FailNone, AbortBossDead, _getNowSeconds());
        else if (deadActorUuid == _roleUuid)
            Settle(SettleAbort, FailNone, AbortTRoleDead, _getNowSeconds());
    }

    public void OnTRoleHpReachOne(int actorUuid)
    {
        if (_flowType == FlowTWrestle && _stage is StageClash or StagePunish && actorUuid == _roleUuid)
            Settle(SettleFail, FailHpReachOne, AbortNone, _getNowSeconds());
    }

    public void OnControllerDisconnected(byte controllerId)
    {
        if (_flowType != FlowTWrestle || _stage is StageNone or StageEndPerform)
            return;
        if (_roleUuid > 0 && _resolveActorControllerId(_roleUuid) == controllerId)
            Settle(SettleAbort, FailNone, AbortTRoleOffline, _getNowSeconds());
    }

    private void HandleNonTParryReq(byte[] args, int actorUuid)
    {
        if (!TryReadNonTParryReq(args, out int op, out int param, out int bossUuid, out int triggerRoleUuid))
            return;

        switch (op)
        {
            case NonTParryOpEnter:
                if (_flowType == FlowTWrestle)
                    return;
                _flowType = FlowNonTParry;
                _bossUuid = bossUuid;
                _roleUuid = triggerRoleUuid;
                Wrestle2ConfigTable? cfg = ResolveWrestleConfigForBoss(bossUuid);
                _wrestleCfg = cfg;
                _wrestleId = cfg?.Id ?? 0;
                _nonTParryCount = cfg?.NonTParryCountInitValue ?? 3;
                BroadcastFlowState(actorUuid);
                BroadcastNonTParryState(actorUuid);
                break;

            case NonTParryOpAdd:
                if (_flowType != FlowNonTParry)
                    return;
                _nonTParryCount = Math.Max(0, _nonTParryCount + param);
                BroadcastNonTParryState(actorUuid);
                break;

            case NonTParryOpEnd:
                if (_flowType != FlowNonTParry)
                    return;
                _flowType = FlowNone;
                _bossUuid = 0;
                _roleUuid = 0;
                _wrestleId = 0;
                _wrestleCfg = null;
                _nonTParryCount = 0;
                BroadcastNonTParryState(actorUuid);
                BroadcastFlowState(actorUuid);
                break;
        }
    }

    private void HandleReqEnter(byte[] args, int actorUuid)
    {
        if (_flowType == FlowTWrestle)
            return;

        if (!TryReadThreeInts(args, out int bossUuid, out int tRoleUuid, out int wrestleId))
            return;

        if (!Wrestle2Configs.Value.TryGetValue(wrestleId, out var wrestleCfg))
            wrestleCfg = ResolveWrestleConfigForBoss(bossUuid) ?? Wrestle2Configs.Value.Values.OrderBy(r => r.Id).First();

        int roleNpcId = _resolveNpcTemplateId(tRoleUuid);
        Counter2ConfigTable? counterCfg = ResolveCounterConfig(roleNpcId, wrestleCfg.Id);

        double now = _getNowSeconds();
        _flowType = FlowTWrestle;
        _bossUuid = bossUuid;
        _roleUuid = tRoleUuid;
        _wrestleId = wrestleCfg.Id;
        _wrestleCfg = wrestleCfg;
        _counterCfg = counterCfg;

        _stage = StageEnterPerform;
        _punishTierIndex = -1;
        _playerAdvantage = 0f;
        _isActiveEnter = false;
        _nonTParryCount = 0;
        _lastClickTime = double.NegativeInfinity;

        _punishThresholds = ExtractPunishThresholds(wrestleCfg);
        _punishCounts = new int[_punishThresholds.Length];

        double bossEnterDur = GetActionDuration(wrestleCfg.BossEnterActionID);
        double roleEnterDur = counterCfg is not null ? GetActionDuration(counterCfg.EnterActionID) : 0.0;
        double activeJudge = counterCfg?.ActiveQteJudgeTime ?? 0.0;
        _performDeadline = now + Math.Max(bossEnterDur, roleEnterDur);
        _activeQteJudgeDeadline = now + activeJudge;

        BroadcastFlowState(actorUuid);
        BroadcastTWrestleState(actorUuid);
    }

    private void HandleReqActiveQte(byte senderControllerId, byte[] args, int actorUuid)
    {
        if (_flowType != FlowTWrestle || _stage != StageEnterPerform)
            return;

        if (!TryReadOneInt(args, out int playerUuid) || playerUuid != _roleUuid)
            return;

        if (!IsAuthorizedRoleActorController(senderControllerId))
            return;

        if (_getNowSeconds() > _activeQteJudgeDeadline)
            return;

        if (!_isActiveEnter)
        {
            _isActiveEnter = true;
            BroadcastTWrestleState(actorUuid);
        }
    }

    private void HandleReqClickAdvantage(byte senderControllerId, byte[] args, int actorUuid)
    {
        if (_flowType != FlowTWrestle || _wrestleCfg is null || _stage is not (StageClash or StagePunish))
            return;

        if (!TryReadOneInt(args, out int playerUuid) || playerUuid != _roleUuid)
            return;

        if (!IsAuthorizedRoleActorController(senderControllerId))
            return;

        if (_playerAdvantage <= 0f || _playerAdvantage >= 100f)
            return;

        double now = _getNowSeconds();
        if (now - _lastClickTime < _wrestleCfg.PlayerClickMinInterval)
            return;

        _lastClickTime = now;
        ApplyAdvantageDelta((float)_wrestleCfg.PlayerClickGainValue, now, actorUuid);
    }

    private void HandleReqChangeAdvantage(byte senderControllerId, byte[] args, int actorUuid)
    {
        if (_flowType != FlowTWrestle || _wrestleCfg is null || _stage is not (StageClash or StagePunish))
            return;

        if (senderControllerId != DlcFightSnapshotBuilder.MasterControllerId && !IsAuthorizedRoleActorController(senderControllerId))
            return;

        if (!TryReadOneFloat(args, out float delta) || !float.IsFinite(delta))
            return;

        ApplyAdvantageDelta(delta, _getNowSeconds(), actorUuid);
    }

    private bool IsAuthorizedRoleActorController(byte senderControllerId)
    {
        byte owner = _resolveActorControllerId(_roleUuid);
        return owner == 0 || owner == senderControllerId;
    }

    private void ApplyAdvantageDelta(float delta, double now, int actorUuid)
    {
        float prev = _playerAdvantage;
        float next = Math.Clamp(prev + delta, 0f, 100f);
        if (Math.Abs(next - prev) < 1e-6f)
            return;

        _playerAdvantage = next;
        bool triggeredPunish = false;
        if (next < prev && _stage == StageClash)
            triggeredPunish = TryTriggerPunish(now);

        if (!triggeredPunish)
            BroadcastTWrestleState(actorUuid);

        TrySettle(now);
    }

    private void EnterDash(double now)
    {
        if (_wrestleCfg is null)
            return;
        _stage = StageEnterDash;
        int bossDashAction = _isActiveEnter ? _wrestleCfg.DashActiveAction : _wrestleCfg.DashCounterFailEnterAction;
        int roleDashAction = _counterCfg is not null
            ? (_isActiveEnter ? _counterCfg.DashActiveAction : _counterCfg.DashCounterFailEnterAction)
            : 0;
        _dashDeadline = now + Math.Max(GetActionDuration(bossDashAction), GetActionDuration(roleDashAction));
        BroadcastTWrestleState();
    }

    private void EnterClash(double now)
    {
        if (_wrestleCfg is null)
            return;
        _stage = StageClash;
        _punishTierIndex = -1;
        _playerAdvantage = (float)(_isActiveEnter ? _wrestleCfg.ActiveEnterInitialAdvantage : _wrestleCfg.PassiveEnterInitialAdvantage);
        _playerAdvantage = Math.Clamp(_playerAdvantage, 0f, 100f);
        _clashStartTime = now;
        _lastBossPressTime = now;
        _lastPunishCheck = _playerAdvantage;
        BroadcastTWrestleState();
    }

    private void TickBossPressure(double now)
    {
        if (_wrestleCfg is null)
            return;

        double interval = _wrestleCfg.BossAutoGainInterval;
        bool changed = false;
        if (interval > 0.0)
        {
            while (now - _lastBossPressTime >= interval)
            {
                _lastBossPressTime += interval;
                float prev = _playerAdvantage;
                float next = Math.Clamp(prev - (float)_wrestleCfg.BossAutoGainValue, 0f, 100f);
                if (Math.Abs(next - prev) >= 1e-6f)
                {
                    _playerAdvantage = next;
                    changed = true;
                }
                if (_playerAdvantage <= 0f)
                    break;
            }
        }

        if (changed)
        {
            bool enteredPunish = _stage == StageClash && TryTriggerPunish(now);
            if (!enteredPunish)
                BroadcastTWrestleState();
        }

        TrySettle(now);
    }

    private bool TryTriggerPunish(double now)
    {
        float prev = _lastPunishCheck;
        float cur = _playerAdvantage;
        _lastPunishCheck = cur;
        if (cur >= prev || _punishThresholds.Length == 0)
            return false;

        int bestIdx = -1;
        double lowestThreshold = double.MaxValue;
        for (int i = 0; i < _punishThresholds.Length; i++)
        {
            double thr = _punishThresholds[i];
            if (_punishCounts[i] == 0 && prev > thr && cur <= thr)
            {
                _punishCounts[i] = 1;
                if (thr < lowestThreshold)
                {
                    lowestThreshold = thr;
                    bestIdx = i;
                }
            }
        }

        if (bestIdx < 0)
            return false;

        _stage = StagePunish;
        _punishTierIndex = bestIdx;
        // 7.0 Counter2Config.PunishActionIDList is empty; server has no Animator clip length so use action dur (0 if none).
        _punishDeadline = now;
        BroadcastTWrestleState();
        return true;
    }

    private bool TrySettle(double now)
    {
        if (_wrestleCfg is null || _stage is not (StageClash or StagePunish))
            return false;

        if (_playerAdvantage >= 100f)
        {
            Settle(SettleSuccess, FailNone, AbortNone, now);
            return true;
        }
        if (_playerAdvantage <= 0f)
        {
            Settle(SettleFail, FailPlayerAdvantageEmpty, AbortNone, now);
            return true;
        }
        if (now - _clashStartTime >= _wrestleCfg.MaxClashDuration)
        {
            Settle(SettleFail, FailTimeoutBossHigher, AbortNone, now);
            return true;
        }
        return false;
    }

    private void Settle(int result, int failReason, int abortReason, double now)
    {
        Broadcast("RpcWrestle2Settle", BigWorldXRpc.Args(result, failReason, abortReason), ActorUuid);
        if (result == SettleAbort || _wrestleCfg is null)
        {
            ResetClashAndBroadcast();
            return;
        }

        bool success = result == SettleSuccess;
        double bossEndDur = GetActionDuration(success ? _wrestleCfg.BossSuccessActionID : _wrestleCfg.BossFailActionID);
        if (success && _counterCfg is not null)
            bossEndDur += _counterCfg.EndBossDelayTime;

        double roleEndDur = _counterCfg is not null
            ? GetActionDuration(success ? _counterCfg.SuccessActionID : _counterCfg.FailActionID)
            : 0.0;
        if (!success)
            roleEndDur += _wrestleCfg.EndRoleDelayTime;

        _stage = StageEndPerform;
        _punishTierIndex = -1;
        _endPerformDeadline = now + Math.Max(bossEndDur, roleEndDur);
        BroadcastTWrestleState();
    }

    private void ResetClashAndBroadcast()
    {
        int uuid = ActorUuid;
        ResetInternal();
        BroadcastTWrestleState(uuid);
        BroadcastFlowState(uuid);
    }

    private void BroadcastFlowState(int actorUuid = 0) =>
        Broadcast("RpcWrestle2FlowState", BigWorldXRpc.Args(_flowType, _bossUuid, _wrestleId, _roleUuid), actorUuid);

    private void BroadcastTWrestleState(int actorUuid = 0)
    {
        byte[] payload = BigWorldModule.Pack((ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(5);
            BigWorldXRpc.WriteInt(ref w, _stage);
            BigWorldXRpc.WriteInt(ref w, _punishTierIndex);
            w.Write(_playerAdvantage);
            w.WriteArrayHeader(_punishCounts.Length);
            for (int i = 0; i < _punishCounts.Length; i++)
                BigWorldXRpc.WriteInt(ref w, _punishCounts[i]);
            w.Write(_isActiveEnter);
        });
        Broadcast("RpcWrestle2TWrestleState", payload, actorUuid);
    }

    private void BroadcastNonTParryState(int actorUuid = 0) =>
        Broadcast("RpcWrestle2NonTParryState", BigWorldXRpc.Args(_nonTParryCount), actorUuid);

    private void Broadcast(string rpcName, byte[] args, int actorUuid)
    {
        int uuid = actorUuid > 0 ? actorUuid : ActorUuid;
        if (uuid > 0)
            _broadcastActorAction(rpcName, args, uuid);
    }

    private Wrestle2ConfigTable? ResolveWrestleConfigForBoss(int bossUuid)
    {
        int bossNpcId = _resolveNpcTemplateId(bossUuid);
        if (bossNpcId > 0)
        {
            var match = Wrestle2Configs.Value.Values.FirstOrDefault(r => r.BossNpcId == bossNpcId);
            if (match is not null)
                return match;
        }
        return Wrestle2Configs.Value.Values.OrderBy(r => r.Id).FirstOrDefault();
    }

    private static Counter2ConfigTable? ResolveCounterConfig(int npcId, int wrestleId)
    {
        var list = Counter2Configs.Value;
        return list.FirstOrDefault(r => r.NpcId == npcId && r.WrestleId == wrestleId)
            ?? list.FirstOrDefault(r => r.NpcId == npcId && r.WrestleId == 0)
            ?? list.FirstOrDefault(r => r.NpcId == npcId)
            ?? list.FirstOrDefault();
    }

    private static double GetActionDuration(int actionId) =>
        actionId > 0 && ActionDurations.Value.TryGetValue(actionId, out double dur) ? dur : 0.0;

    private static double[] ExtractPunishThresholds(Wrestle2ConfigTable cfg)
    {
        return cfg.PunishThresholdList is { } threshold && threshold > 0.0
            ? [threshold]
            : [];
    }

    private static bool TryReadOneInt(byte[] args, out int v0)
    {
        v0 = 0;
        try
        {
            MessagePackReader r = new(args);
            if (r.ReadArrayHeader() < 1)
                return false;
            v0 = DlcFightXRpcCodec.ReadInt32Safe(ref r);
            return true;
        }
        catch { return false; }
    }

    private static bool TryReadOneFloat(byte[] args, out float v0)
    {
        v0 = 0f;
        try
        {
            MessagePackReader r = new(args);
            if (r.ReadArrayHeader() < 1)
                return false;
            v0 = DlcFightXRpcCodec.ReadFloatSafe(ref r);
            return true;
        }
        catch { return false; }
    }

    private static bool TryReadThreeInts(byte[] args, out int v0, out int v1, out int v2)
    {
        v0 = v1 = v2 = 0;
        try
        {
            MessagePackReader r = new(args);
            if (r.ReadArrayHeader() < 3)
                return false;
            v0 = DlcFightXRpcCodec.ReadInt32Safe(ref r);
            v1 = DlcFightXRpcCodec.ReadInt32Safe(ref r);
            v2 = DlcFightXRpcCodec.ReadInt32Safe(ref r);
            return true;
        }
        catch { return false; }
    }

    private static bool TryReadNonTParryReq(byte[] args, out int op, out int param, out int bossUuid, out int triggerRoleUuid)
    {
        op = param = bossUuid = triggerRoleUuid = 0;
        try
        {
            MessagePackReader r = new(args);
            int count = r.ReadArrayHeader();
            if (count < 2)
                return false;
            op = DlcFightXRpcCodec.ReadInt32Safe(ref r);
            param = DlcFightXRpcCodec.ReadInt32Safe(ref r);
            if (count >= 3) bossUuid = DlcFightXRpcCodec.ReadInt32Safe(ref r);
            if (count >= 4) triggerRoleUuid = DlcFightXRpcCodec.ReadInt32Safe(ref r);
            return true;
        }
        catch { return false; }
    }
}
