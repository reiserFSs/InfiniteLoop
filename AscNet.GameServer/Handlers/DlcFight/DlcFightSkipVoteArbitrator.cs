using AscNet.GameServer.Handlers.BigWorld;

namespace AscNet.GameServer.Handlers.DlcFight;

/// <summary>
/// Server-authoritative <c>XGamePlaySkipVote</c> arbitrator for online Relink fights.
/// Mirrors 7.0 <c>XGamePlaySkipVote.ReqVote</c>: handles <c>RpcSkipVoteBegin</c>, <c>RpcSkipVoteReq</c>,
/// <c>RpcSkipVoteEnd</c> and broadcasts <c>RpcSkipVoteState [Active, VotedCount, TargetCount, IsPassed]</c>.
/// Voters are keyed by authenticated <c>ControllerId</c> so shared local DB UIDs (e.g. 10001 across peers)
/// never collide and peers cannot spoof another teammate's vote.
/// </summary>
internal sealed class DlcFightSkipVoteArbitrator
{
    private readonly Action<string, byte[], int> _broadcastActorAction;
    private readonly Func<int> _getActiveControllerCount;

    private bool _active;
    private int _targetCount;
    private readonly HashSet<byte> _voterControllers = new();

    public int ActorUuid { get; set; }
    public bool IsActive => _active;
    public int VotedCount => _voterControllers.Count;
    public int TargetCount => _targetCount;

    public DlcFightSkipVoteArbitrator(
        Action<string, byte[], int> broadcastActorAction,
        Func<int> getActiveControllerCount)
    {
        _broadcastActorAction = broadcastActorAction;
        _getActiveControllerCount = getActiveControllerCount;
    }

    public void ResetForStage()
    {
        ActorUuid = 0;
        _active = false;
        _targetCount = 0;
        _voterControllers.Clear();
    }

    public bool TryHandleRpc(byte senderControllerId, string rpcName, byte[] args, int actorUuid)
    {
        if (actorUuid > 0 && ActorUuid == 0 && rpcName.StartsWith("RpcSkipVote", StringComparison.Ordinal))
            ActorUuid = actorUuid;

        switch (rpcName)
        {
            case "RpcSkipVoteBegin":
                if (senderControllerId == DlcFightSnapshotBuilder.MasterControllerId)
                    HandleBegin(actorUuid);
                return true;
            case "RpcSkipVoteReq":
                HandleVoteReq(senderControllerId, actorUuid);
                return true;
            case "RpcSkipVoteEnd":
                if (senderControllerId == DlcFightSnapshotBuilder.MasterControllerId)
                    HandleEnd(actorUuid);
                return true;
            default:
                return false;
        }
    }

    private void HandleBegin(int actorUuid)
    {
        _active = true;
        _voterControllers.Clear();
        _targetCount = Math.Max(1, _getActiveControllerCount());
        BroadcastState(actorUuid, active: true, votedCount: 0, targetCount: _targetCount, isPassed: false);
    }

    private void HandleVoteReq(byte senderControllerId, int actorUuid)
    {
        if (!_active || senderControllerId == 0)
            return;

        if (!_voterControllers.Add(senderControllerId))
            return;

        if (_voterControllers.Count >= _targetCount)
        {
            int voted = _voterControllers.Count;
            int target = _targetCount;
            _active = false;
            BroadcastState(actorUuid, active: false, votedCount: voted, targetCount: target, isPassed: true);
        }
        else
        {
            BroadcastState(actorUuid, active: true, votedCount: _voterControllers.Count, targetCount: _targetCount, isPassed: false);
        }
    }

    private void HandleEnd(int actorUuid)
    {
        if (!_active)
            return;
        _active = false;
        BroadcastState(actorUuid, active: false, votedCount: _voterControllers.Count, targetCount: _targetCount, isPassed: false);
    }

    public void OnControllerDisconnected(byte disconnectedControllerId)
    {
        if (!_active)
            return;

        _voterControllers.Remove(disconnectedControllerId);
        int nextTarget = Math.Max(1, _getActiveControllerCount());
        _targetCount = nextTarget;

        int targetUuid = ActorUuid;
        if (targetUuid <= 0)
            return;

        if (_voterControllers.Count >= _targetCount)
        {
            _active = false;
            BroadcastState(targetUuid, active: false, votedCount: _voterControllers.Count, targetCount: _targetCount, isPassed: true);
        }
        else
        {
            BroadcastState(targetUuid, active: true, votedCount: _voterControllers.Count, targetCount: _targetCount, isPassed: false);
        }
    }

    private void BroadcastState(int actorUuid, bool active, int votedCount, int targetCount, bool isPassed)
    {
        int uuid = actorUuid > 0 ? actorUuid : ActorUuid;
        if (uuid <= 0)
            return;
        byte[] payload = BigWorldXRpc.Args(active, votedCount, targetCount, isPassed);
        _broadcastActorAction("RpcSkipVoteState", payload, uuid);
    }
}
