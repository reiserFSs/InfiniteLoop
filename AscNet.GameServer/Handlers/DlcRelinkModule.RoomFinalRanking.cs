using AscNet.Common;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.GameServer.Game;
using AscNet.GameServer.P2P;
using AscNet.Table.V2.share.dlcworld.dlcrelink;
using MessagePack;
using MongoDB.Driver;

namespace AscNet.GameServer.Handlers;

public static partial class DlcRelinkModule
{
    /// <summary>Optional test override for FinalRankingVoteEnabled (null = read DlcRelinkConfig.tsv).</summary>
    public static bool? FinalRankingVoteEnabledOverride { get; set; }

    [RequestPacketHandler("DlcRelinkSetMatchSubModeRequest")]
    public static void HandleSetMatchSubMode(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkSetMatchSubModeRequest>();
        var state = EnsureState(session.player, Clock(), out _);
        long playerId = session.player.PlayerData.Id;

        if (!ValidateSubModeAndLevels(session, state, req.SubMode, req.PreferredLevelIds, out var resolvedLevels, out int valErr))
        {
            session.SendResponse(new DlcRelinkSetMatchSubModeResponse { Code = valErr }, packet.Id);
            return;
        }

        if (!DlcRoomModule.TryMutateRoomAndCollectPushes(playerId, (room, pushes) =>
        {
            if (room.LeaderId != playerId)
                return CodeMatchPlayerNotLeader;
            if (room.State == DlcRoomModule.RoomStateMatch)
                return CodeRelinkPlayerIsMatching;
            if (room.PrepStage != PrepStageNone)
                return CodeRelinkPrepareLocked;

            if (room.IsRemoteShadow)
            {
                DlcRoomModule.SendGuestActionToHostLocked(room, "set_sub_mode", new { sub_mode = req.SubMode, preferred_level_ids = resolvedLevels });
                return CodeSuccess;
            }

            ApplySetMatchSubModeInternalLocked(room, req.SubMode, resolvedLevels, pushes);
            return CodeSuccess;
        }, out int roomErr, out var deferredPushes))
        {
            session.SendResponse(new DlcRelinkSetMatchSubModeResponse { Code = roomErr }, packet.Id);
            return;
        }

        DlcRoomModule.FlushPushes(deferredPushes);
        session.SendResponse(new DlcRelinkSetMatchSubModeResponse { Code = CodeSuccess }, packet.Id);
    }

    internal static void ApplyRemoteSetMatchSubModeLocked(
        Session hostSession,
        DlcRoomModule.DlcRoomInstance room,
        int subMode,
        List<int> preferredLevelIds,
        List<Action> deferredPushes)
    {
        var hostState = EnsureState(hostSession.player, Clock(), out _);
        if (!ValidateSubModeAndLevels(hostSession, hostState, subMode, preferredLevelIds, out var resolvedLevels, out _))
            return;
        ApplySetMatchSubModeInternalLocked(room, subMode, resolvedLevels, deferredPushes);
    }

    private static void ApplySetMatchSubModeInternalLocked(
        DlcRoomModule.DlcRoomInstance room,
        int subMode,
        List<int> resolvedLevels,
        List<Action> deferredPushes)
    {
        bool clearedExactMatch = false;
        room.SubMode = subMode;
        room.PreferredLevelIds = new List<int>(resolvedLevels);
        room.LevelId = resolvedLevels.Count > 0 ? resolvedLevels[0] : 0;
        if (subMode != RoomSubModeRank && room.FinalRankingExactMatch)
        {
            room.FinalRankingExactMatch = false;
            clearedExactMatch = true;
        }

        DlcRoomModule.EnqueueRoomBroadcastLocked(room, new NotifyDlcRelinkSetSubMode
        {
            SubMode = subMode,
            PreferredLevelIds = new List<int>(resolvedLevels)
        }, deferredPushes);
        if (clearedExactMatch)
        {
            DlcRoomModule.EnqueueRoomBroadcastLocked(room, new NotifyDlcRelinkFinalRankingExactMatchChanged
            {
                Enable = false,
                Reason = 1
            }, deferredPushes);
        }
        if (room.IsRecruitPublished)
            DlcRoomModule.PublishRoomRecruitLocked(room, active: true);
        DlcRoomModule.BroadcastP2PRoomStateLocked(room, clearedExactMatch
            ? new DlcRoomModule.P2PRelinkRoomEventWire { Kind = "exact_match_changed", BoolValue = false, IntValue = 1 }
            : null);
    }

    [RequestPacketHandler("DlcRelinkCreateRoomAndSetMatchSubModeRequest")]
    public static void HandleCreateRoomAndSetMatchSubMode(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkCreateRoomAndSetMatchSubModeRequest>();
        var state = EnsureState(session.player, Clock(), out _);

        if (!ValidateSubModeAndLevels(session, state, req.SubMode, req.PreferredLevelIds, out var resolvedLevels, out int valErr))
        {
            session.SendResponse(new DlcRelinkCreateRoomAndSetMatchSubModeResponse { Code = valErr }, packet.Id);
            return;
        }

        int levelId = resolvedLevels.Count > 0 ? resolvedLevels[0] : 0;
        var (_, roomDto, deferredPushes) = DlcRoomModule.CreateRoomInternal(
            session,
            ActiveActivity.WorldId,
            levelId,
            isOnline: true,
            autoMatch: true,
            subMode: req.SubMode,
            preferredLevelIds: resolvedLevels,
            needMatchTeammate: true);

        DlcRoomModule.FlushPushes(deferredPushes);
        session.SendPush(new DlcRoomDataNotify
        {
            RoomData = roomDto
        });
        session.SendResponse(new DlcRelinkCreateRoomAndSetMatchSubModeResponse { Code = CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcRelinkQuitAndCreateRoomRequest")]
    public static void HandleQuitAndCreateRoom(Session session, Packet.Request packet)
    {
        var (_, roomDto, deferredPushes) = DlcRoomModule.CreateRoomInternal(
            session,
            ActiveActivity.WorldId,
            levelId: 0,
            isOnline: true,
            autoMatch: true,
            subMode: RoomSubModeCasual,
            preferredLevelIds: new List<int>(),
            needMatchTeammate: true);

        DlcRoomModule.FlushPushes(deferredPushes);
        session.SendPush(new DlcRoomDataNotify
        {
            RoomData = roomDto
        });
        session.SendResponse(new DlcRelinkQuitAndCreateRoomResponse { Code = CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcRelinkSetNeedMatchTeammateRequest")]
    public static void HandleSetNeedMatchTeammate(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkSetNeedMatchTeammateRequest>();
        long playerId = session.player.PlayerData.Id;

        if (!DlcRoomModule.TryMutateRoomAndCollectPushes(playerId, (room, pushes) =>
        {
            if (room.LeaderId != playerId)
                return CodeMatchPlayerNotLeader;
            if (room.State == DlcRoomModule.RoomStateMatch)
                return CodeRelinkPlayerIsMatching;
            if (room.PrepStage != PrepStageNone)
                return CodeRelinkPrepareLocked;

            if (room.IsRemoteShadow)
            {
                DlcRoomModule.SendGuestActionToHostLocked(room, "set_need_match", new { enable = req.Enable });
                return CodeSuccess;
            }

            ApplySetNeedMatchTeammateLocked(room, req.Enable, pushes);
            return CodeSuccess;
        }, out int err, out var deferredPushes))
        {
            session.SendResponse(new DlcRelinkSetNeedMatchTeammateResponse { Code = err }, packet.Id);
            return;
        }

        DlcRoomModule.FlushPushes(deferredPushes);
        session.SendResponse(new DlcRelinkSetNeedMatchTeammateResponse { Code = CodeSuccess }, packet.Id);
    }

    internal static void ApplySetNeedMatchTeammateLocked(DlcRoomModule.DlcRoomInstance room, bool enable, List<Action> deferredPushes)
    {
        bool clearedExactMatch = false;
        room.NeedMatchTeammate = enable;
        if (!enable && room.FinalRankingExactMatch)
        {
            room.FinalRankingExactMatch = false;
            clearedExactMatch = true;
        }

        DlcRoomModule.EnqueueRoomBroadcastLocked(room, new NotifyDlcRelinkNeedMatchTeammateChanged { Enable = enable }, deferredPushes);
        if (clearedExactMatch)
        {
            DlcRoomModule.EnqueueRoomBroadcastLocked(room, new NotifyDlcRelinkFinalRankingExactMatchChanged
            {
                Enable = false,
                Reason = 2
            }, deferredPushes);
        }
        if (room.IsRecruitPublished)
            DlcRoomModule.PublishRoomRecruitLocked(room, active: true);
        DlcRoomModule.BroadcastP2PRoomStateLocked(room, clearedExactMatch
            ? new DlcRoomModule.P2PRelinkRoomEventWire { Kind = "exact_match_changed", BoolValue = false, IntValue = 2 }
            : null);
    }

    [RequestPacketHandler("DlcRelinkFinalRankingSetExactMatchRequest")]
    public static void HandleFinalRankingSetExactMatch(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkFinalRankingSetExactMatchRequest>();
        long playerId = session.player.PlayerData.Id;

        if (!DlcRoomModule.TryMutateRoomAndCollectPushes(playerId, (room, pushes) =>
        {
            if (room.LeaderId != playerId)
                return CodeMatchPlayerNotLeader;
            if (room.State == DlcRoomModule.RoomStateMatch)
                return CodeRelinkPlayerIsMatching;
            if (room.PrepStage != PrepStageNone)
                return CodeFinalRankingPrepLocked;
            if (room.SubMode != RoomSubModeRank)
                return CodeFinalRankingExactMatchNotRankMode;

            if (room.IsRemoteShadow)
            {
                DlcRoomModule.SendGuestActionToHostLocked(room, "set_exact_match", new { enable = req.Enable });
                return CodeSuccess;
            }

            return ApplySetExactMatchLocked(room, req.Enable, pushes);
        }, out int err, out var deferredPushes))
        {
            session.SendResponse(new DlcRelinkFinalRankingSetExactMatchResponse { Code = err }, packet.Id);
            return;
        }

        DlcRoomModule.FlushPushes(deferredPushes);
        session.SendResponse(new DlcRelinkFinalRankingSetExactMatchResponse { Code = CodeSuccess }, packet.Id);
    }

    internal static int ApplySetExactMatchLocked(DlcRoomModule.DlcRoomInstance room, bool enable, List<Action> deferredPushes)
    {
        if (room.SubMode != RoomSubModeRank)
            return CodeFinalRankingExactMatchNotRankMode;

        if (enable)
        {
            if (!room.NeedMatchTeammate)
                return CodeFinalRankingExactMatchNeedMatchTeammate;

            int? expectedRankId = null;
            foreach (var member in room.Members)
            {
                int memberRankId = member.Session?.player is { } memberPlayer
                    ? EnsureState(memberPlayer, Clock(), out _).FinalRankingId
                    : member.FinalRankingId;
                if (memberRankId <= 0)
                    return CodeFinalRankingExactMatchRankNotSame;
                expectedRankId ??= memberRankId;
                if (memberRankId != expectedRankId.Value)
                    return CodeFinalRankingExactMatchRankNotSame;
            }
        }

        room.FinalRankingExactMatch = enable;
        DlcRoomModule.EnqueueRoomBroadcastLocked(room, new NotifyDlcRelinkFinalRankingExactMatchChanged
        {
            Enable = enable,
            Reason = 0
        }, deferredPushes);
        if (room.IsRecruitPublished)
            DlcRoomModule.PublishRoomRecruitLocked(room, active: true);
        DlcRoomModule.BroadcastP2PRoomStateLocked(room, new DlcRoomModule.P2PRelinkRoomEventWire
        {
            Kind = "exact_match_changed",
            BoolValue = enable,
            IntValue = 0
        });
        return CodeSuccess;
    }

    [RequestPacketHandler("DlcRelinkCasualPrepConfirmRequest")]
    public static void HandleCasualPrepConfirm(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkCasualPrepConfirmRequest>();
        HandlePrepConfirmInternal(session, packet.Id, isRank: false, confirm: req.Confirm);
    }

    [RequestPacketHandler("DlcRelinkFinalRankingPrepConfirmRequest")]
    public static void HandleFinalRankingPrepConfirm(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkFinalRankingPrepConfirmRequest>();
        HandlePrepConfirmInternal(session, packet.Id, isRank: true, confirm: req.Confirm);
    }

    private static void HandlePrepConfirmInternal(Session session, int packetId, bool isRank, bool confirm)
    {
        long playerId = session.player.PlayerData.Id;
        if (!DlcRoomModule.TryMutateRoomAndCollectPushes(playerId, (room, pushes) =>
        {
            if (room.IsRemoteShadow)
            {
                long nowUnix = Clock().ToUnixTimeSeconds();
                int expectedSubMode = isRank ? RoomSubModeRank : RoomSubModeCasual;
                if (room.SubMode != expectedSubMode || room.PrepStage == PrepStageNone || room.PrepStage == PrepStageVote)
                    return isRank ? CodeFinalRankingPrepNotStarted : CodeRelinkPrepareNotStarted;
                if (room.PrepStage == PrepStageLock || (room.LockTime > 0 && nowUnix >= room.LockTime))
                    return isRank ? CodeFinalRankingPrepLocked : CodeRelinkPrepareLocked;
                if (!DlcRoomModule.SendGuestActionToHostLocked(room, "prep_confirm", new { is_rank = isRank, confirm }))
                    return CodeRelinkPlayerNotInTheRoom;

                // Optimistically update local shadow confirm set and emit ConfirmChange before Response so
                // client OnBtnReadyFightClick's callback immediately sees IsSelfPrepConfirmed() == confirm.
                if (confirm)
                    room.ConfirmedPlayerIds.Add(playerId);
                else
                    room.ConfirmedPlayerIds.Remove(playerId);
                var confirmedSnapshot = room.ConfirmedPlayerIds.OrderBy(id => id).ToList();
                if (isRank)
                    DlcRoomModule.EnqueueRoomBroadcastLocked(room, new NotifyDlcRelinkFinalRankingPrepConfirmChange { ConfirmedPlayerIds = confirmedSnapshot }, pushes);
                else
                    DlcRoomModule.EnqueueRoomBroadcastLocked(room, new NotifyDlcRelinkCasualPrepConfirmChange { ConfirmedPlayerIds = confirmedSnapshot }, pushes);
                return CodeSuccess;
            }
            return ApplyPrepConfirmLocked(room, playerId, isRank, confirm, pushes);
        }, out int err, out var deferredPushes))
        {
            if (isRank)
                session.SendResponse(new DlcRelinkFinalRankingPrepConfirmResponse { Code = err }, packetId);
            else
                session.SendResponse(new DlcRelinkCasualPrepConfirmResponse { Code = err }, packetId);
            return;
        }

        DlcRoomModule.FlushPushes(deferredPushes);
        if (isRank)
            session.SendResponse(new DlcRelinkFinalRankingPrepConfirmResponse { Code = CodeSuccess }, packetId);
        else
            session.SendResponse(new DlcRelinkCasualPrepConfirmResponse { Code = CodeSuccess }, packetId);
    }

    internal static int ApplyPrepConfirmLocked(
        DlcRoomModule.DlcRoomInstance room,
        long actorId,
        bool isRank,
        bool confirm,
        List<Action> deferredPushes)
    {
        long nowUnix = Clock().ToUnixTimeSeconds();
        int expectedSubMode = isRank ? RoomSubModeRank : RoomSubModeCasual;
        int notStartedCode = isRank ? CodeFinalRankingPrepNotStarted : CodeRelinkPrepareNotStarted;
        int lockedCode = isRank ? CodeFinalRankingPrepLocked : CodeRelinkPrepareLocked;

        if (room.SubMode != expectedSubMode || room.PrepStage == PrepStageNone || room.PrepStage == PrepStageVote)
            return notStartedCode;
        if (room.PrepStage == PrepStageLock || (room.LockTime > 0 && nowUnix >= room.LockTime))
            return lockedCode;

        if (confirm)
            room.ConfirmedPlayerIds.Add(actorId);
        else
            room.ConfirmedPlayerIds.Remove(actorId);

        var confirmedSnapshot = room.ConfirmedPlayerIds.OrderBy(id => id).ToList();
        bool triggeredLock = false;

        // If all room members confirmed, lock early (keeping a 5s final countdown window).
        if (room.Members.Count > 0 && room.Members.All(m => room.ConfirmedPlayerIds.Contains(m.PlayerId)))
        {
            room.PrepStage = PrepStageLock;
            int totalSec = ConfigInt("RelinkPrepCountdownSeconds", 0, 30);
            int lockSec = ConfigInt("RelinkPrepLockSeconds", 0, 25);
            int tailSec = Math.Max(1, totalSec - lockSec);
            room.LockTime = nowUnix;
            room.PrepEndTime = nowUnix + tailSec;
            triggeredLock = true;
        }

        if (isRank)
        {
            DlcRoomModule.EnqueueRoomBroadcastLocked(room, new NotifyDlcRelinkFinalRankingPrepConfirmChange
            {
                ConfirmedPlayerIds = confirmedSnapshot
            }, deferredPushes);
            if (triggeredLock)
            {
                DlcRoomModule.EnqueueRoomBroadcastLocked(room, new NotifyDlcRelinkFinalRankingPrepLock
                {
                    LockTime = room.LockTime,
                    PrepEndTime = room.PrepEndTime
                }, deferredPushes);
            }
        }
        else
        {
            DlcRoomModule.EnqueueRoomBroadcastLocked(room, new NotifyDlcRelinkCasualPrepConfirmChange
            {
                ConfirmedPlayerIds = confirmedSnapshot
            }, deferredPushes);
            if (triggeredLock)
            {
                DlcRoomModule.EnqueueRoomBroadcastLocked(room, new NotifyDlcRelinkCasualPrepLock
                {
                    LockTime = room.LockTime,
                    PrepEndTime = room.PrepEndTime
                }, deferredPushes);
            }
        }

        DlcRoomModule.BroadcastP2PRoomStateLocked(room);
        if (triggeredLock)
            DlcRoomModule.SchedulePrepLaunchLocked(room);
        return CodeSuccess;
    }

    [RequestPacketHandler("DlcRelinkFinalRankingVoteOrderRequest")]
    public static void HandleFinalRankingVoteOrder(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkFinalRankingVoteOrderRequest>();
        long playerId = session.player.PlayerData.Id;
        var votes = req.Votes ?? new List<DlcRelinkFinalRankingVoteItem>();

        if (!DlcRoomModule.TryMutateRoomAndCollectPushes(playerId, (room, pushes) =>
        {
            if (room.IsRemoteShadow)
            {
                if (room.SubMode != RoomSubModeRank || room.PrepStage != PrepStageVote)
                    return CodeFinalRankingVoteNotOpen;
                if (votes.Count == 0)
                    return CodeFinalRankingDataError;
                DlcRoomModule.SendGuestActionToHostLocked(room, "vote_order", new { votes });
                return CodeSuccess;
            }
            return ApplyFinalRankingVoteOrderLocked(room, playerId, votes, pushes);
        }, out int err, out var deferredPushes))
        {
            session.SendResponse(new DlcRelinkFinalRankingVoteOrderResponse { Code = err }, packet.Id);
            return;
        }

        DlcRoomModule.FlushPushes(deferredPushes);
        session.SendResponse(new DlcRelinkFinalRankingVoteOrderResponse { Code = CodeSuccess }, packet.Id);
    }

    internal static int ApplyFinalRankingVoteOrderLocked(
        DlcRoomModule.DlcRoomInstance room,
        long actorId,
        List<DlcRelinkFinalRankingVoteItem> votes,
        List<Action> deferredPushes)
    {
        if (room.SubMode != RoomSubModeRank || room.PrepStage != PrepStageVote)
            return CodeFinalRankingVoteNotOpen;
        if (room.VotedPlayerIds.Contains(actorId))
            return CodeFinalRankingVoteAlreadyDone;
        if (votes.Count == 0)
            return CodeFinalRankingDataError;

        var validNodeIds = new HashSet<int>(room.FinalRankingNodes.Select(n => n.NodeId));
        var seenNodeIds = new HashSet<int>();
        var seenIndices = new HashSet<int>();
        foreach (var v in votes)
        {
            if (!validNodeIds.Contains(v.NodeId)
                || v.OrderIndex < 0
                || v.OrderIndex >= room.FinalRankingNodes.Count
                || !seenNodeIds.Add(v.NodeId)
                || !seenIndices.Add(v.OrderIndex))
            {
                return CodeFinalRankingDataError;
            }
        }

        room.VotedPlayerIds.Add(actorId);
        room.VotesByPlayer[actorId] = votes
            .Select(v => new DlcRelinkFinalRankingVoteItem { NodeId = v.NodeId, OrderIndex = v.OrderIndex })
            .ToList();

        if (room.Members.All(m => room.VotedPlayerIds.Contains(m.PlayerId)))
        {
            ResolveFinalRankingVotes(room);
            var enterPrepPush = TransitionRoomToFinalRankingPrep(room, Clock().ToUnixTimeSeconds());
            DlcRoomModule.EnqueueRoomBroadcastLocked(room, new DlcRoomStateNotify { State = DlcRoomModule.RoomStateRelinkFinalRankingPrepare }, deferredPushes);
            DlcRoomModule.EnqueueRoomBroadcastLocked(room, enterPrepPush, deferredPushes);
            DlcRoomModule.BroadcastP2PRoomStateLocked(room);
            DlcRoomModule.SchedulePrepLaunchLocked(room);
        }

        return CodeSuccess;
    }

    [RequestPacketHandler("DlcRelinkFinalRankingSkipVoteRequest")]
    public static void HandleFinalRankingSkipVote(Session session, Packet.Request packet)
    {
        long playerId = session.player.PlayerData.Id;
        if (!DlcRoomModule.TryMutateRoomAndCollectPushes(playerId, (room, pushes) =>
        {
            if (room.IsRemoteShadow)
            {
                if (room.SubMode != RoomSubModeRank || room.PrepStage != PrepStageVote)
                    return CodeFinalRankingVoteNotOpen;
                DlcRoomModule.SendGuestActionToHostLocked(room, "skip_vote", new { });
                return CodeSuccess;
            }
            return ApplyFinalRankingSkipVoteLocked(room, playerId, pushes);
        }, out int err, out var deferredPushes))
        {
            session.SendResponse(new DlcRelinkFinalRankingSkipVoteResponse { Code = err }, packet.Id);
            return;
        }

        DlcRoomModule.FlushPushes(deferredPushes);
        session.SendResponse(new DlcRelinkFinalRankingSkipVoteResponse { Code = CodeSuccess }, packet.Id);
    }

    internal static int ApplyFinalRankingSkipVoteLocked(
        DlcRoomModule.DlcRoomInstance room,
        long actorId,
        List<Action> deferredPushes)
    {
        if (room.SubMode != RoomSubModeRank || room.PrepStage != PrepStageVote)
            return CodeFinalRankingVoteNotOpen;
        if (room.VotedPlayerIds.Contains(actorId))
            return CodeFinalRankingVoteAlreadyDone;

        room.VotedPlayerIds.Add(actorId);
        if (room.Members.All(m => room.VotedPlayerIds.Contains(m.PlayerId)))
        {
            ResolveFinalRankingVotes(room);
            var enterPrepPush = TransitionRoomToFinalRankingPrep(room, Clock().ToUnixTimeSeconds());
            DlcRoomModule.EnqueueRoomBroadcastLocked(room, new DlcRoomStateNotify { State = DlcRoomModule.RoomStateRelinkFinalRankingPrepare }, deferredPushes);
            DlcRoomModule.EnqueueRoomBroadcastLocked(room, enterPrepPush, deferredPushes);
            DlcRoomModule.BroadcastP2PRoomStateLocked(room);
            DlcRoomModule.SchedulePrepLaunchLocked(room);
        }

        return CodeSuccess;
    }

    [RequestPacketHandler("DlcRelinkFinalRankingQueryRankRequest")]
    public static void HandleFinalRankingQueryRank(Session session, Packet.Request packet)
    {
        var state = EnsureState(session.player, Clock(), out _);
        long playerId = session.player.PlayerData.Id;
        int activityId = state.ActivityId;
        uint localSyntheticUid = P2PBridge.SyntheticUid;
        string localNodeId = P2PBridge.NodeId ?? string.Empty;

        if (P2PBridge.IsEnabled && P2PBridge.IsConnected)
            P2PBridge.QueryLeaderboard(P2PBridge.RelinkFinalRankingBoard, activityId);

        // AscNet policy (missing-retail): merge local MongoDB entries with P2P-federated FinalRanking records.
        var localEntries = DlcRelinkFinalRankingEntry.Collection
            .Find(Builders<DlcRelinkFinalRankingEntry>.Filter.Eq(e => e.ActivityId, activityId))
            .ToList();

        var mergedByKey = new Dictionary<string, DlcRelinkFinalRankingEntry>(StringComparer.Ordinal);
        foreach (var entry in localEntries)
        {
            string mergeKey = entry.PlayerIds.Count > 0
                ? BuildCanonicalTeamMergeKey(entry.PlayerIds, playerId, localSyntheticUid)
                : (!string.IsNullOrEmpty(entry.MemberKey) ? entry.MemberKey : entry.Id);
            UpsertBetterMergedEntry(mergedByKey, mergeKey, entry);
        }

        if (P2PBridge.IsEnabled)
        {
            foreach (var remote in P2PBridge.GetRelinkFinalRankingScores(activityId))
            {
                var rf = remote.RelinkFinalRanking;
                if (rf is null || rf.Players.Count == 0)
                    continue;
                string recId = !string.IsNullOrEmpty(rf.MemberKey) ? rf.MemberKey : $"{remote.PeerId}:{remote.Uid}";
                var mappedRemotePlayers = rf.Players.Select(p =>
                {
                    bool matchesLocalNode = !string.IsNullOrEmpty(localNodeId)
                        && !string.IsNullOrEmpty(p.PeerId)
                        && string.Equals(p.PeerId, localNodeId, StringComparison.OrdinalIgnoreCase);
                    long pid = p.PlayerId > 0 ? p.PlayerId : (long)remote.Uid;
                    if (matchesLocalNode && localSyntheticUid > 0)
                        pid = localSyntheticUid;
                    return new DlcRelinkRankPlayerRecord
                    {
                        PlayerId = pid,
                        Name = p.Name,
                        CharacterId = p.CharacterId,
                        StyleType = p.StyleType,
                        HeadPortraitId = p.HeadPortraitId,
                        HeadFrameId = p.HeadFrameId,
                        TeamId = p.TeamId > 0 ? p.TeamId : 1
                    };
                }).ToList();
                var remotePlayerIds = mappedRemotePlayers.Select(p => p.PlayerId).Distinct().ToList();
                bool senderIsMember = rf.Players.Any(p =>
                    p.PlayerId == remote.Uid
                    || (!string.IsNullOrEmpty(p.PeerId) && string.Equals(p.PeerId, remote.PeerId, StringComparison.OrdinalIgnoreCase)));
                string mergeKey = senderIsMember
                    ? BuildCanonicalTeamMergeKey(remotePlayerIds, playerId, localSyntheticUid)
                    : $"peer:{remote.PeerId}:{remote.Uid}";
                var remoteEntry = new DlcRelinkFinalRankingEntry
                {
                    Id = DlcRelinkFinalRankingEntry.BuildId(activityId, recId),
                    ActivityId = activityId,
                    MemberKey = recId,
                    PlayerIds = remotePlayerIds,
                    Score = remote.Score,
                    ChallengeRankId = rf.ChallengeRankId,
                    FinishTime = rf.FinishTime,
                    RecordTime = remote.Timestamp,
                    PlayerInfos = mappedRemotePlayers
                };
                UpsertBetterMergedEntry(mergedByKey, mergeKey, remoteEntry);
            }
        }

        // Deterministic tie-break: ChallengeRankId desc, Score desc, FinishTime asc, RecordId asc, RecordTime asc.
        var allEntries = mergedByKey.Values
            .OrderByDescending(e => e.ChallengeRankId)
            .ThenByDescending(e => e.Score)
            .ThenBy(e => e.FinishTime > 0 ? e.FinishTime : int.MaxValue)
            .ThenBy(e => e.MemberKey, StringComparer.Ordinal)
            .ThenBy(e => e.RecordTime)
            .ToList();

        var localPlayerData = session.player.PlayerData;
        var topTeams = allEntries.Take(100)
            .Select(e => BuildRankTeamDtoFromEntry(e, localPlayerData, localSyntheticUid))
            .ToList();

        int selfRank = 0;
        DlcRelinkFinalRankingRankTeamInfo? selfTopTeam = null;
        for (int i = 0; i < allEntries.Count; i++)
        {
            if (allEntries[i].PlayerIds.Contains(playerId)
                || (localSyntheticUid > 0 && allEntries[i].PlayerIds.Contains(localSyntheticUid)))
            {
                selfRank = i + 1;
                selfTopTeam = BuildRankTeamDtoFromEntry(allEntries[i], localPlayerData, localSyntheticUid);
                break;
            }
        }

        session.SendResponse(new DlcRelinkFinalRankingQueryRankResponse
        {
            Code = CodeSuccess,
            TotalCount = allEntries.Count,
            RankTeamInfos = topTeams,
            SelfTopRankTeamInfos = selfTopTeam,
            SelfRank = selfRank
        }, packet.Id);
    }

    private static string BuildCanonicalTeamMergeKey(IReadOnlyList<long> playerIds, long localPlayerId, uint localSyntheticUid) =>
        string.Join("_", playerIds
            .Select(id => localSyntheticUid > 0 && id == localPlayerId ? (long)localSyntheticUid : id)
            .Distinct()
            .OrderBy(id => id));

    private static void UpsertBetterMergedEntry(
        Dictionary<string, DlcRelinkFinalRankingEntry> map,
        string key,
        DlcRelinkFinalRankingEntry candidate)
    {
        if (!map.TryGetValue(key, out var existing))
        {
            map[key] = candidate;
            return;
        }
        int candFinish = candidate.FinishTime > 0 ? candidate.FinishTime : int.MaxValue;
        int prevFinish = existing.FinishTime > 0 ? existing.FinishTime : int.MaxValue;
        bool isBetter = candidate.ChallengeRankId > existing.ChallengeRankId
            || (candidate.ChallengeRankId == existing.ChallengeRankId && candidate.Score > existing.Score)
            || (candidate.ChallengeRankId == existing.ChallengeRankId && candidate.Score == existing.Score && candFinish < prevFinish)
            || (candidate.ChallengeRankId == existing.ChallengeRankId && candidate.Score == existing.Score && candFinish == prevFinish && candidate.RecordTime < existing.RecordTime);
        if (isBetter)
            map[key] = candidate;
    }

    [RequestPacketHandler("DlcRelinkLikeRequest")]
    public static void HandleLike(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkLikeRequest>();
        long fromId = session.player.PlayerData.Id;
        if (req.PlayerId <= 0)
        {
            session.SendResponse(new DlcRelinkLikeResponse { Code = CodeMatchPlayerNotFound }, packet.Id);
            return;
        }
        if (req.PlayerId == fromId)
        {
            session.SendResponse(new DlcRelinkLikeResponse { Code = CodeRelinkPlayerLikeSelf }, packet.Id);
            return;
        }

        var notify = new DlcRelinkLikeNotify
        {
            FromPlayerId = fromId,
            TargetPlayerId = req.PlayerId
        };

        if (DlcRoomModule.TryMutateRoomAndCollectPushes(fromId, (room, pushes) =>
        {
            if (room.IsRemoteShadow)
            {
                uint targetWire = req.PlayerId == fromId && P2PBridge.SyntheticUid > 0
                    ? P2PBridge.SyntheticUid
                    : (uint)Math.Clamp(req.PlayerId, 0, uint.MaxValue);
                DlcRoomModule.SendGuestActionToHostLocked(room, "like", new { target_wire_uid = targetWire });
                return CodeSuccess;
            }
            DlcRoomModule.EnqueueRoomBroadcastLocked(room, notify, pushes);
            DlcRoomModule.BroadcastP2PRoomStateLocked(room, new DlcRoomModule.P2PRelinkRoomEventWire
            {
                Kind = "like",
                FromWireUid = DlcRoomModule.ResolveWireUidForMemberLocked(room, fromId),
                TargetWireUid = DlcRoomModule.ResolveWireUidForMemberLocked(room, req.PlayerId)
            });
            return CodeSuccess;
        }, out _, out var deferredPushes))
        {
            DlcRoomModule.FlushPushes(deferredPushes);
        }
        else
        {
            session.SendPush(notify);
        }

        session.SendResponse(new DlcRelinkLikeResponse { Code = CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcRoomAnnounceRecruitRequest")]
    public static void HandleAnnounceRecruit(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRoomAnnounceRecruitRequest>();
        if (!EnsureCanModifyBuild(session, out int buildErr))
        {
            session.SendResponse(new DlcRoomAnnounceRecruitResponse { Code = buildErr }, packet.Id);
            return;
        }

        var state = EnsureState(session.player, Clock(), out _);
        long playerId = session.player.PlayerData.Id;
        var channels = (req.ChannelList ?? new List<int>())
            .Where(c => c is (int)ChatChannelType.World or (int)ChatChannelType.Guild)
            .Distinct()
            .ToList();
        if (channels.Count == 0)
        {
            session.SendResponse(new DlcRoomAnnounceRecruitResponse { Code = CodeRelinkMatchParamError }, packet.Id);
            return;
        }

        if (channels.Contains((int)ChatChannelType.Guild) && GuildModule.FindMembership(playerId) is null)
        {
            channels.Remove((int)ChatChannelType.Guild);
            if (channels.Count == 0)
            {
                session.SendResponse(new DlcRoomAnnounceRecruitResponse { Code = 20033016 }, packet.Id);
                return;
            }
        }

        int resolvedPreferredLevelId = 0;
        if (req.SubMode == RoomSubModeRank)
        {
            if (!ValidateSubModeAndLevels(session, state, RoomSubModeRank, null, out _, out int rankErr))
            {
                session.SendResponse(new DlcRoomAnnounceRecruitResponse { Code = rankErr }, packet.Id);
                return;
            }
        }
        else if (req.SubMode == RoomSubModeCasual)
        {
            if (req.PreferredLevelId <= 0)
            {
                session.SendResponse(new DlcRoomAnnounceRecruitResponse { Code = CodeRelinkLevelNotExist }, packet.Id);
                return;
            }
            if (!ValidateSubModeAndLevels(session, state, RoomSubModeCasual, [req.PreferredLevelId], out var resolvedLevels, out int casErr))
            {
                session.SendResponse(new DlcRoomAnnounceRecruitResponse { Code = casErr }, packet.Id);
                return;
            }
            resolvedPreferredLevelId = resolvedLevels[0];
        }
        else
        {
            session.SendResponse(new DlcRoomAnnounceRecruitResponse { Code = CodeRelinkMatchParamError }, packet.Id);
            return;
        }

        string title = (req.Title ?? string.Empty).Trim();

        if (!DlcRoomModule.TryMutateRoom(playerId, room =>
        {
            if (room.LeaderId != playerId || room.IsRemoteShadow)
                return CodeMatchPlayerNotLeader;
            if (room.State == DlcRoomModule.RoomStateFight)
                return CodeMatchRoomInFight;
            if (room.State == DlcRoomModule.RoomStateMatch)
                return CodeRelinkPlayerIsMatching;
            if (room.PrepStage != PrepStageNone)
                return CodeRelinkPrepareLocked;

            room.PendingRecruit = new DlcRoomModule.DlcRoomPendingRecruit
            {
                Title = title,
                ChannelList = channels,
                AbilityLimit = Math.Max(0, req.AbilityLimit),
                SubMode = req.SubMode,
                PreferredLevelId = resolvedPreferredLevelId
            };
            return CodeSuccess;
        }, out int err))
        {
            session.SendResponse(new DlcRoomAnnounceRecruitResponse { Code = err }, packet.Id);
            return;
        }

        session.SendResponse(new DlcRoomAnnounceRecruitResponse
        {
            Code = CodeSuccess,
            ChannelList = channels
        }, packet.Id);
    }

    [RequestPacketHandler("DlcRoomAnnounceRecruitActRequest")]
    public static void HandleAnnounceRecruitAct(Session session, Packet.Request packet)
    {
        long playerId = session.player.PlayerData.Id;
        DlcRoomRecruitInfo? recruitInfo = null;
        List<int>? channels = null;

        if (!DlcRoomModule.TryMutateRoomAndCollectPushes(playerId, (room, pushes) =>
        {
            if (room.LeaderId != playerId || room.IsRemoteShadow)
                return CodeMatchPlayerNotLeader;
            if (room.State == DlcRoomModule.RoomStateFight)
                return CodeMatchRoomInFight;
            if (room.State == DlcRoomModule.RoomStateMatch)
                return CodeRelinkPlayerIsMatching;
            if (room.PrepStage != PrepStageNone)
                return CodeRelinkPrepareLocked;
            if (room.PendingRecruit is null)
                return CodeRelinkMatchParamError;

            if (P2PBridge.IsEnabled && P2PBridge.IsConnected
                && string.IsNullOrEmpty(room.HostPeerId) && !string.IsNullOrEmpty(P2PBridge.NodeId))
            {
                room.HostPeerId = P2PBridge.NodeId;
                room.NodeId = P2PBridge.NodeId;
            }

            var pending = room.PendingRecruit;
            List<int> nextPreferred = pending.SubMode == RoomSubModeCasual && pending.PreferredLevelId > 0
                ? [pending.PreferredLevelId]
                : [];
            int nextLevelId = nextPreferred.Count > 0 ? nextPreferred[0] : 0;
            int nextAbilityLimit = Math.Max(0, pending.AbilityLimit);

            bool subModeOrLevelsChanged = room.SubMode != pending.SubMode
                || !room.PreferredLevelIds.SequenceEqual(nextPreferred);
            bool infoChanged = room.LevelId != nextLevelId || room.AbilityLimit != nextAbilityLimit;
            bool clearedExactMatch = false;

            room.RecruitVersion++;
            room.SubMode = pending.SubMode;
            room.PreferredLevelIds = nextPreferred;
            room.LevelId = nextLevelId;
            room.AbilityLimit = nextAbilityLimit;
            if (pending.SubMode != RoomSubModeRank && room.FinalRankingExactMatch)
            {
                room.FinalRankingExactMatch = false;
                clearedExactMatch = true;
            }

            if (subModeOrLevelsChanged)
            {
                DlcRoomModule.EnqueueRoomBroadcastLocked(room, new NotifyDlcRelinkSetSubMode
                {
                    SubMode = room.SubMode,
                    PreferredLevelIds = new List<int>(room.PreferredLevelIds)
                }, pushes);
            }
            if (clearedExactMatch)
            {
                DlcRoomModule.EnqueueRoomBroadcastLocked(room, new NotifyDlcRelinkFinalRankingExactMatchChanged
                {
                    Enable = false,
                    Reason = 1
                }, pushes);
            }
            if (infoChanged)
                DlcRoomModule.EnqueueRoomBroadcastLocked(room, DlcRoomModule.BuildInfoChangeNotify(room), pushes);
            if (subModeOrLevelsChanged || infoChanged || clearedExactMatch)
            {
                DlcRoomModule.BroadcastP2PRoomStateLocked(room, clearedExactMatch
                    ? new DlcRoomModule.P2PRelinkRoomEventWire { Kind = "exact_match_changed", BoolValue = false, IntValue = 1 }
                    : null);
            }

            string nodeId = !string.IsNullOrEmpty(room.NodeId)
                ? room.NodeId
                : (!string.IsNullOrEmpty(P2PBridge.NodeId) ? P2PBridge.NodeId : DlcRoomModule.DefaultNodeId);
            recruitInfo = new DlcRoomRecruitInfo
            {
                NodeId = nodeId,
                RoomId = room.RoomId,
                Title = pending.Title,
                World = room.WorldId,
                Level = nextLevelId,
                CurNum = room.Members.Count,
                MaxNum = DlcRoomModule.RelinkMaxRoomPlayers,
                AbilityLimit = room.AbilityLimit,
                Version = room.RecruitVersion,
                SubMode = room.SubMode
            };
            channels = new List<int>(pending.ChannelList);
            room.PendingRecruit = null;
            return CodeSuccess;
        }, out int err, out var deferredPushes))
        {
            session.SendResponse(new DlcRoomAnnounceRecruitActResponse { Code = err }, packet.Id);
            return;
        }

        DlcRoomModule.FlushPushes(deferredPushes);

        if (recruitInfo is not null && channels is not null)
        {
            bool postedWorld = false;
            if (channels.Contains((int)ChatChannelType.World))
            {
                NotifyChatMessage worldMsg = ChatModule.BuildNotifyChatMessage(session, new ChatData
                {
                    ChannelType = ChatChannelType.World,
                    MsgType = ChatMsgType.DlcRoomRecruit,
                    Content = recruitInfo.Title,
                    DlcRoomRecruitInfo = recruitInfo
                });
                ChatModule.PublishLocalWorldRecruitChat(session, worldMsg);
                postedWorld = true;
            }

            if (channels.Contains((int)ChatChannelType.Guild))
            {
                NotifyChatMessage guildMsg = ChatModule.BuildNotifyChatMessage(session, new ChatData
                {
                    ChannelType = ChatChannelType.Guild,
                    MsgType = ChatMsgType.DlcRoomRecruit,
                    Content = recruitInfo.Title,
                    DlcRoomRecruitInfo = recruitInfo
                });
                try
                {
                    GuildModule.SendGuildChat(session, guildMsg);
                }
                catch (ServerCodeException ex) when (!postedWorld)
                {
                    session.SendResponse(new DlcRoomAnnounceRecruitActResponse { Code = ex.Code }, packet.Id);
                    return;
                }
                catch (Exception ex)
                {
                    session.log.Warn($"Relink guild recruitment chat failed: {ex.Message}");
                }
            }
        }

        session.SendResponse(new DlcRoomAnnounceRecruitActResponse { Code = CodeSuccess }, packet.Id);
    }

    // ---- Prep / Vote Flow Transition (called from DlcRoomModule.HandleMatchRoom inside RoomLock) ----

    internal static void StartPrepAfterMatchLocked(
        Session leaderSession,
        DlcRoomModule.DlcRoomInstance room,
        List<Action> deferredPushes,
        long excludePlayerId = 0)
    {
        bool wasMatching = room.State == DlcRoomModule.RoomStateMatch;
        long nowUnix = Clock().ToUnixTimeSeconds();
        if (room.SubMode == RoomSubModeRank)
        {
            var leaderState = EnsureState(leaderSession.player, Clock(), out _);
            int challengeRankId = ComputeRoomChallengeRankId(room, leaderState.FinalRankingId);
            var nodes = BuildFinalRankingNodes(challengeRankId);

            bool voteEnabled = FinalRankingVoteEnabledOverride ?? (ConfigInt("FinalRankingVoteEnabled", 0, 0) != 0);
            if (voteEnabled && nodes.Count > 1)
            {
                room.State = DlcRoomModule.RoomStateRelinkFinalRankingVoting;
                room.PrepStage = PrepStageVote;
                room.ChallengeRankId = challengeRankId;
                room.FinalRankingNodes = nodes;
                room.VoteStartTime = nowUnix;
                room.VotedPlayerIds.Clear();
                room.VotesByPlayer.Clear();
                room.ConfirmedPlayerIds.Clear();

                if (wasMatching)
                {
                    DlcRoomModule.EnqueueRoomBroadcastLocked(room, new DlcMatchNotify
                    {
                        Code = CodeSuccess,
                        RoomData = DlcRoomModule.BuildRoomDataDtoLocked(room)
                    }, deferredPushes, excludePlayerId);
                }
                DlcRoomModule.EnqueueRoomBroadcastLocked(room, new DlcRoomStateNotify { State = DlcRoomModule.RoomStateRelinkFinalRankingVoting }, deferredPushes, excludePlayerId);
                DlcRoomModule.EnqueueRoomBroadcastLocked(room, new NotifyDlcRelinkFinalRankingStart
                {
                    ChallengeRankId = challengeRankId,
                    Nodes = nodes.Select(CloneNode).ToList(),
                    VoteStartTime = nowUnix
                }, deferredPushes, excludePlayerId);
            }
            else
            {
                room.ChallengeRankId = challengeRankId;
                room.FinalRankingNodes = nodes;
                var enterPrep = TransitionRoomToFinalRankingPrep(room, nowUnix);
                if (wasMatching)
                {
                    DlcRoomModule.EnqueueRoomBroadcastLocked(room, new DlcMatchNotify
                    {
                        Code = CodeSuccess,
                        RoomData = DlcRoomModule.BuildRoomDataDtoLocked(room)
                    }, deferredPushes, excludePlayerId);
                }
                DlcRoomModule.EnqueueRoomBroadcastLocked(room, new DlcRoomStateNotify { State = DlcRoomModule.RoomStateRelinkFinalRankingPrepare }, deferredPushes, excludePlayerId);
                DlcRoomModule.EnqueueRoomBroadcastLocked(room, enterPrep, deferredPushes, excludePlayerId);
                DlcRoomModule.SchedulePrepLaunchLocked(room);
            }
        }
        else
        {
            int totalSec = ConfigInt("RelinkPrepCountdownSeconds", 0, 30);
            int lockSec = ConfigInt("RelinkPrepLockSeconds", 0, 25);
            room.State = DlcRoomModule.RoomStateMatchSucceed;
            room.PrepStage = PrepStagePrep;
            room.PrepStartTime = nowUnix;
            room.LockTime = nowUnix + lockSec;
            room.PrepEndTime = nowUnix + totalSec;
            room.ConfirmedPlayerIds.Clear();

            if (wasMatching)
            {
                DlcRoomModule.EnqueueRoomBroadcastLocked(room, new DlcMatchNotify
                {
                    Code = CodeSuccess,
                    RoomData = DlcRoomModule.BuildRoomDataDtoLocked(room)
                }, deferredPushes, excludePlayerId);
            }
            DlcRoomModule.EnqueueRoomBroadcastLocked(room, new DlcRoomStateNotify { State = DlcRoomModule.RoomStateMatchSucceed }, deferredPushes, excludePlayerId);
            DlcRoomModule.EnqueueRoomBroadcastLocked(room, new NotifyDlcRelinkCasualEnterPrep
            {
                PrepStartTime = room.PrepStartTime,
                LockTime = room.LockTime,
                PrepEndTime = room.PrepEndTime
            }, deferredPushes, excludePlayerId);
            DlcRoomModule.SchedulePrepLaunchLocked(room);
        }
    }

    private static NotifyDlcRelinkFinalRankingEnterPrep TransitionRoomToFinalRankingPrep(DlcRoomModule.DlcRoomInstance room, long nowUnix)
    {
        int totalSec = ConfigInt("RelinkPrepCountdownSeconds", 0, 30);
        int lockSec = ConfigInt("RelinkPrepLockSeconds", 0, 25);
        room.State = DlcRoomModule.RoomStateRelinkFinalRankingPrepare;
        room.PrepStage = PrepStagePrep;
        room.PrepStartTime = nowUnix;
        room.LockTime = nowUnix + lockSec;
        room.PrepEndTime = nowUnix + totalSec;
        room.ConfirmedPlayerIds.Clear();

        return new NotifyDlcRelinkFinalRankingEnterPrep
        {
            ChallengeRankId = room.ChallengeRankId,
            Nodes = room.FinalRankingNodes.Select(CloneNode).ToList(),
            PrepStartTime = room.PrepStartTime,
            LockTime = room.LockTime,
            PrepEndTime = room.PrepEndTime
        };
    }

    private static int ComputeRoomChallengeRankId(DlcRoomModule.DlcRoomInstance room, int fallbackRankId)
    {
        if (room.Members.Count == 0)
            return fallbackRankId;
        int sum = 0;
        int count = 0;
        foreach (var member in room.Members)
        {
            int rankId = member.Session?.player is { } memberPlayer
                ? EnsureState(memberPlayer, Clock(), out _).FinalRankingId
                : member.FinalRankingId;
            if (rankId <= 0)
                continue;
            sum += rankId;
            count++;
        }
        if (count == 0)
            return fallbackRankId;
        int avg = (int)Math.Round((double)sum / count, MidpointRounding.AwayFromZero);
        return FinalRankings.Value.ContainsKey(avg) ? avg : fallbackRankId;
    }

    internal static int GetCharacterTotalScore(PlayerDlcRelinkState state, int characterId)
    {
        if (!state.Characters.TryGetValue(characterId, out var ch))
            ch = state.Characters.Values.FirstOrDefault();
        if (ch is null)
            return 0;
        return GetCharacterEquipTotalAbility(state, ch) + GetCharacterTalentScore(ch, ch.StyleType);
    }

    // AscNet policy (missing-retail): assign LevelType==2 stages from DlcRelinkLevel to each node in the rank's NodeGroup.
    private static List<DlcRelinkFinalRankingNode> BuildFinalRankingNodes(int challengeRankId)
    {
        if (!FinalRankings.Value.TryGetValue(challengeRankId, out var rankCfg))
            rankCfg = FinalRankingsSorted.Value.First();

        var nodeConfigs = FinalRankingNodesByGroup.Value.TryGetValue(rankCfg.NodeGroup, out var list)
            ? list
            : new List<DlcRelinkFinalRankingNodeTable>();

        var rankLevels = Levels.Value.Values
            .Where(l => l.LevelType == 2)
            .OrderBy(l => l.LevelId)
            .ToList();

        var result = new List<DlcRelinkFinalRankingNode>(nodeConfigs.Count);
        for (int i = 0; i < nodeConfigs.Count; i++)
        {
            var nc = nodeConfigs[i];
            int levelId = nc.NodeType == NodeTypeHidden
                ? FinalRankingHiddenLevelId
                : (rankLevels.Count > 0 ? rankLevels[i % rankLevels.Count].LevelId : 0);
            result.Add(new DlcRelinkFinalRankingNode
            {
                NodeId = nc.NodeId,
                LevelId = levelId,
                OrderIndex = i
            });
        }
        return result;
    }

    private static void ResolveFinalRankingVotes(DlcRoomModule.DlcRoomInstance room)
    {
        if (room.VotesByPlayer.Count == 0 || room.FinalRankingNodes.Count <= 1)
            return;

        // Average desired OrderIndex across all voters; ties broken by original OrderIndex.
        var scoreSum = new Dictionary<int, double>();
        var voteCount = new Dictionary<int, int>();
        foreach (var node in room.FinalRankingNodes)
        {
            scoreSum[node.NodeId] = 0;
            voteCount[node.NodeId] = 0;
        }

        foreach (var (_, voteList) in room.VotesByPlayer)
        {
            foreach (var v in voteList)
            {
                if (!scoreSum.ContainsKey(v.NodeId))
                    continue;
                scoreSum[v.NodeId] += v.OrderIndex;
                voteCount[v.NodeId]++;
            }
        }

        var sorted = room.FinalRankingNodes
            .OrderBy(n => voteCount[n.NodeId] > 0 ? scoreSum[n.NodeId] / voteCount[n.NodeId] : n.OrderIndex)
            .ThenBy(n => n.OrderIndex)
            .ToList();

        for (int i = 0; i < sorted.Count; i++)
            sorted[i].OrderIndex = i;

        room.FinalRankingNodes = sorted;
    }

    private static DlcRelinkFinalRankingNode CloneNode(DlcRelinkFinalRankingNode n) => new()
    {
        NodeId = n.NodeId,
        LevelId = n.LevelId,
        OrderIndex = n.OrderIndex
    };

    internal static bool ValidateSubModeAndLevels(
        Session session,
        PlayerDlcRelinkState state,
        int subMode,
        List<int>? preferredLevelIds,
        out List<int> resolvedLevels,
        out int errorCode)
    {
        resolvedLevels = new List<int>();
        if (subMode == RoomSubModeRank)
        {
            if (!IsFinalRankingOpen(session, state, out errorCode))
                return false;
            return true;
        }

        if (subMode is not (RoomSubModeCasual or RoomSubModeTraining))
        {
            errorCode = CodeRelinkMatchParamError;
            return false;
        }

        var inputLevels = (preferredLevelIds ?? new List<int>()).Where(id => id > 0).Distinct().ToList();
        foreach (int levelId in inputLevels)
        {
            if (!Levels.Value.TryGetValue(levelId, out var levelCfg))
            {
                errorCode = CodeRelinkLevelNotExist;
                return false;
            }
            if (!Chapters.Value.TryGetValue(levelCfg.ChapterId, out var chapterCfg))
            {
                errorCode = CodeRelinkChapterNotExist;
                return false;
            }
            bool isTutorialChapter = chapterCfg.IsTutorial == 1;
            if (subMode == RoomSubModeTraining && !isTutorialChapter)
            {
                errorCode = CodeRelinkMatchParamError;
                return false;
            }
            if (subMode == RoomSubModeCasual && (isTutorialChapter || levelCfg.LevelType == 2))
            {
                errorCode = CodeRelinkMatchParamError;
                return false;
            }
            if (chapterCfg.Condition is > 0 && !IsConditionSatisfied(session, state, chapterCfg.Condition.Value))
            {
                errorCode = CodeRelinkChapterConditionError;
                return false;
            }
            if (levelCfg.PreLevelId > 0 && !CheckChapterPassCount(state, 0, levelCfg.PreLevelId, 1))
            {
                errorCode = CodeRelinkPreLevelNotPass;
                return false;
            }
            if (levelCfg.Condition is > 0 && !IsConditionSatisfied(session, state, levelCfg.Condition.Value))
            {
                errorCode = CodeRelinkLevelConditionError;
                return false;
            }
            resolvedLevels.Add(levelId);
        }

        errorCode = CodeSuccess;
        return true;
    }

    // ---- Solo / Tutorial Battle Enter & Settle (integrator hook for DlcModule) ----

    public static void EnterDlcFight(Session session, Packet.Request packet, DlcSingleEnterFightRequest request)
    {
        var state = EnsureState(session.player, Clock(), out _);
        if (!OwnsDlcWorld(request.WorldId))
        {
            session.SendResponse(nameof(DlcSingleEnterFightResponse),
                MessagePackSerializer.Serialize(new DlcRelinkSingleEnterFightResponse { Code = CodeRelinkMatchParamError }),
                packet.Id);
            return;
        }
        int levelId = request.LevelId ?? 0;
        if (levelId <= 0 || !Levels.Value.TryGetValue(levelId, out var levelCfg))
        {
            session.SendResponse(nameof(DlcSingleEnterFightResponse),
                MessagePackSerializer.Serialize(new DlcRelinkSingleEnterFightResponse { Code = CodeRelinkLevelNotExist }),
                packet.Id);
            return;
        }
        if (!Chapters.Value.TryGetValue(levelCfg.ChapterId, out var chCfg))
        {
            session.SendResponse(nameof(DlcSingleEnterFightResponse),
                MessagePackSerializer.Serialize(new DlcRelinkSingleEnterFightResponse { Code = CodeRelinkChapterNotExist }),
                packet.Id);
            return;
        }
        if (levelCfg.LevelType == 2 && !IsFinalRankingOpen(session, state, out int rankErr))
        {
            session.SendResponse(nameof(DlcSingleEnterFightResponse),
                MessagePackSerializer.Serialize(new DlcRelinkSingleEnterFightResponse { Code = rankErr }),
                packet.Id);
            return;
        }
        if (chCfg.Condition is > 0 && !IsConditionSatisfied(session, state, chCfg.Condition.Value))
        {
            session.SendResponse(nameof(DlcSingleEnterFightResponse),
                MessagePackSerializer.Serialize(new DlcRelinkSingleEnterFightResponse { Code = CodeRelinkChapterConditionError }),
                packet.Id);
            return;
        }
        if (levelCfg.PreLevelId > 0 && !CheckChapterPassCount(state, 0, levelCfg.PreLevelId, 1))
        {
            session.SendResponse(nameof(DlcSingleEnterFightResponse),
                MessagePackSerializer.Serialize(new DlcRelinkSingleEnterFightResponse { Code = CodeRelinkPreLevelNotPass }),
                packet.Id);
            return;
        }
        if (levelCfg.Condition is > 0 && !IsConditionSatisfied(session, state, levelCfg.Condition.Value))
        {
            session.SendResponse(nameof(DlcSingleEnterFightResponse),
                MessagePackSerializer.Serialize(new DlcRelinkSingleEnterFightResponse { Code = CodeRelinkLevelConditionError }),
                packet.Id);
            return;
        }

        int charId = state.FightCharacterId;
        int styleType = state.Characters[charId].StyleType;
        if (levelCfg.LockCharacterId > 0 && CharactersByConfigId.Value.TryGetValue(levelCfg.LockCharacterId, out var lockCfg))
        {
            charId = lockCfg.CharacterId;
            styleType = lockCfg.StyleType;
        }

        bool isTeaching = chCfg.IsTutorial == 1;
        long nowUnix = Clock().ToUnixTimeSeconds();
        int seed = unchecked((int)(session.player.PlayerData.Id * 131 + levelId * 17 + nowUnix));
        string roomId = $"relink-single-{session.player.PlayerData.Id}-{nowUnix}";
        string fightUid = $"relink-fight-{session.player.PlayerData.Id}-{nowUnix}";

        state.PendingSingleFight = new DlcRelinkPendingSingleFightRecord
        {
            WorldId = request.WorldId,
            LevelId = levelId,
            CharacterId = charId,
            StyleType = styleType,
            RoomId = roomId,
            FightUid = fightUid,
            Seed = seed,
            StartedAt = nowUnix
        };
        session.player.Save();

        var worldData = new DlcRelinkWorldData
        {
            Online = false,
            RoomId = roomId,
            WorldId = request.WorldId,
            LevelId = levelId,
            IsTeaching = isTeaching,
            WorldType = DlcWorldTypeRelink,
            ServerControllerSeed = seed,
            IsSingleOnline = false,
            Players = new List<DlcRelinkWorldPlayerData>
            {
                new()
                {
                    Id = session.player.PlayerData.Id,
                    Name = session.player.PlayerData.Name ?? string.Empty,
                    IsLeader = true,
                    HeadPortraitId = (int)session.player.PlayerData.CurrHeadPortraitId,
                    HeadFrameId = (int)session.player.PlayerData.CurrHeadFrameId,
                    OriginalLeaderId = session.player.PlayerData.Id,
                    NpcList = new List<DlcRoomWorldNpcData>
                    {
                        BuildRoomWorldNpcDto(session.player, state, charId, styleType)
                    }
                }
            }
        };

        session.SendResponse(nameof(DlcSingleEnterFightResponse),
            MessagePackSerializer.Serialize(new DlcRelinkSingleEnterFightResponse
            {
                Code = CodeSuccess,
                WorldData = worldData
            }),
            packet.Id);
    }

    public static void SettleDlcFight(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcSingleFightSettleRequest>();
        var report = req?.DlcReportWorldResult?.DlcFightSettleData;
        var state = EnsureState(session.player, Clock(), out _);

        int levelId = report?.WorldData?.LevelId ?? state.PendingSingleFight?.LevelId ?? 0;
        int worldId = report?.WorldData?.WorldId ?? state.PendingSingleFight?.WorldId ?? ActiveActivity.WorldId;
        if (!OwnsDlcWorld(worldId) || !Levels.Value.TryGetValue(levelId, out var levelCfg))
        {
            session.SendResponse(nameof(DlcSingleFightSettleResponse),
                MessagePackSerializer.Serialize(new DlcRelinkSingleFightSettleResponse { Code = CodeRelinkLevelNotExist }),
                packet.Id);
            return;
        }

        // SettleState.None (0) is normal settlement for both wins and losses; IsPlayerWin is the authoritative win flag.
        bool isWin = report is not null && report.IsPlayerWin;
        int finishTime = report is not null && report.FinishTime > 0
            ? (int)report.FinishTime
            : Math.Max(1, (int)(Clock().ToUnixTimeSeconds() - (state.PendingSingleFight?.StartedAt ?? Clock().ToUnixTimeSeconds())));

        int charId = state.PendingSingleFight?.CharacterId is > 0 ? state.PendingSingleFight.CharacterId : state.FightCharacterId;
        var ch = state.Characters[charId];
        int styleType = state.PendingSingleFight?.StyleType is > 0 ? state.PendingSingleFight.StyleType : ch.StyleType;

        // Snapshot pre-EXP NPC DTO before ApplyCharacterExp so client settlement UI animates beforeLevel -> afterLevel.
        var preSettleNpcDto = BuildRoomWorldNpcDto(session.player, state, charId, styleType);

        var changedRelink = new Dictionary<int, int>();
        var changedInv = new List<Item>();
        var createdEquips = new List<DlcRelinkEquipData>();
        var rewardGoods = new List<DlcRelinkRewardGoods>();
        bool isNewRecord = false;
        int gainedExp = 0;

        if (!state.Levels.TryGetValue(levelId, out var levelInfo))
        {
            levelInfo = new DlcRelinkLevelRecord { Level = levelId };
            state.Levels[levelId] = levelInfo;
        }
        levelInfo.FightTimes++;

        if (isWin)
        {
            bool isFirstPass = !levelInfo.FirstPass;
            levelInfo.FirstPass = true;
            levelInfo.PassCount++;

            if (levelInfo.GoodFinishTime <= 0 || finishTime < levelInfo.GoodFinishTime)
            {
                levelInfo.GoodFinishTime = finishTime;
                isNewRecord = true;
            }

            if (levelId == GetTeachingLevelId())
                state.FinishedTutorial = true;

            if (!ch.StylePassInfos.TryGetValue(styleType, out var stylePass))
            {
                stylePass = new DlcRelinkCharacterStylePassRecord { StyleType = styleType };
                ch.StylePassInfos[styleType] = stylePass;
            }
            stylePass.LevelPassCounts[levelId] = stylePass.LevelPassCounts.GetValueOrDefault(levelId, 0) + 1;

            gainedExp = isFirstPass ? levelCfg.FirstExp : levelCfg.Exp;
            if (gainedExp > 0)
            {
                int maxLevel = CharacterMaxLevels.Value.GetValueOrDefault(ch.CharacterId, 100);
                ApplyCharacterExp(session, state, ch, gainedExp, maxLevel, out _);
            }

            int storeCoin = isFirstPass ? levelCfg.FirstCoin : levelCfg.Coin;
            int gameplayCoin = isFirstPass ? levelCfg.FirstGold : levelCfg.Gold;
            var currencyGrants = new Dictionary<int, int>();
            if (storeCoin > 0)
                currencyGrants[StoreCoinItemId] = storeCoin;
            if (gameplayCoin > 0)
                currencyGrants[GameplayCoinItemId] = gameplayCoin;

            GrantItems(session, state, currencyGrants, changedRelink, changedInv, rewardGoods);

            // Roll table-driven drops (FirstDropIds on first pass, UpDropIds while weekly boosts remain, else DropIds).
            var (dropIds, consumesBoost, _) = DlcFight.DlcFightSettlement.ResolveDropGroupsForStage(
                levelCfg,
                RoomSubModeCasual,
                challengeRankId: 0,
                isFirstPass,
                state.CasualDropUpTimesUsed,
                state.RankDropUpTimesUsed);
            if (consumesBoost)
                state.CasualDropUpTimesUsed++;
            if (dropIds is not null && dropIds.Count > 0)
            {
                var rng = CreateDeterministicRng(session.player.PlayerData.Id, levelId, levelInfo.PassCount);
                RollDrops(session, state, dropIds, rng, changedRelink, changedInv, createdEquips, rewardGoods);
            }
        }

        string fightUid = state.PendingSingleFight?.FightUid ?? $"relink-fight-{session.player.PlayerData.Id}-{Clock().ToUnixTimeSeconds()}";
        string roomId = state.PendingSingleFight?.RoomId ?? string.Empty;
        state.PendingSingleFight = null;
        session.player.Save();

        FlushItemPushes(session, changedRelink, changedInv);
        if (createdEquips.Count > 0)
            session.SendPush(new NotifyDlcRelinkNewEquip { EquipDatas = createdEquips });
        session.SendPush(new NotifyDlcRelinkCharacterData
        {
            Character = new List<DlcRelinkCharacterData> { BuildCharacterDto(ch) }
        });
        session.SendPush(new NotifyDlcRelinkData { DlcRelinkData = BuildActivityDto(state) });

        int equLevel = GetCharacterEquipTotalAbility(state, ch);
        int talentScore = GetCharacterTalentScore(ch, styleType);
        var settleData = new DlcRelinkFightSettleData
        {
            ResultData = new DlcRelinkFightResultData
            {
                WorldData = new DlcRelinkWorldData
                {
                    WorldId = worldId,
                    LevelId = levelId,
                    RoomId = roomId,
                    WorldType = DlcWorldTypeRelink,
                    IsTeaching = levelId == GetTeachingLevelId(),
                    Players = new List<DlcRelinkWorldPlayerData>
                    {
                        new()
                        {
                            Id = session.player.PlayerData.Id,
                            Name = session.player.PlayerData.Name ?? string.Empty,
                            IsLeader = true,
                            HeadPortraitId = (int)session.player.PlayerData.CurrHeadPortraitId,
                            HeadFrameId = (int)session.player.PlayerData.CurrHeadFrameId,
                            NpcList = new List<DlcRoomWorldNpcData> { preSettleNpcDto }
                        }
                    }
                },
                IsPlayerWin = isWin,
                SettleState = report?.SettleState ?? 0,
                FinishTime = finishTime,
                FightUid = fightUid,
                PlayerData = new Dictionary<long, DlcRelinkFightResultPlayerData>
                {
                    [session.player.PlayerData.Id] = new()
                    {
                        PlayerId = session.player.PlayerData.Id,
                        IsWin = isWin,
                        IsSettled = true,
                        SettleTime = finishTime,
                        RelinkResultData = new DlcRelinkFightResultPlayerRelinkData
                        {
                            FinalRankingFailLevelId = 0,
                            EquLevel = equLevel,
                            Score = levelInfo.Score,
                            CharacterId = ch.CharacterId,
                            StyleType = styleType
                        }
                    }
                }
            },
            RelinkSettleResult = new DlcRelinkSettleResult
            {
                IsNewRecord = isNewRecord,
                RewardGoodsList = rewardGoods,
                SettleResults = new List<DlcRelinkPlayerSettleResult>
                {
                    new()
                    {
                        PlayerId = session.player.PlayerData.Id,
                        Name = session.player.PlayerData.Name ?? string.Empty,
                        HeadPortraitId = (int)session.player.PlayerData.CurrHeadPortraitId,
                        HeadFrameId = (int)session.player.PlayerData.CurrHeadFrameId,
                        EquLevel = equLevel,
                        TalentScore = talentScore,
                        TotalScore = equLevel + talentScore,
                        Score = levelInfo.Score,
                        IncrExp = gainedExp,
                        CharacterId = ch.CharacterId,
                        StyleType = styleType
                    }
                }
            }
        };

        session.SendResponse(nameof(DlcSingleFightSettleResponse),
            MessagePackSerializer.Serialize(new DlcRelinkSingleFightSettleResponse
            {
                Code = CodeSuccess,
                DlcFightSettleData = settleData
            }),
            packet.Id);
    }

    /// <summary>
    /// Records a FinalRanking completion (score/rank progression + local leaderboard upsert + Top-5 personal list + P2P publish).
    /// AscNet policy (missing-retail): derives score delta from DlcRelinkFinalRanking BaseWinScore/BaseLoseScore and ProtectNum.
    /// </summary>
    public static DlcRelinkFinalRankingSettleResult RecordFinalRankingResult(
        Session session,
        int challengeRankId,
        bool isWin,
        int finishTimeSeconds,
        long teamScore) =>
        RecordFinalRankingResult(session, challengeRankId, isWin, finishTimeSeconds, teamScore, teamMembers: null, publishToP2P: true, isTainted: false);

    /// <summary>
    /// Team-aware FinalRanking settlement &amp; P2P leaderboard publisher (1-3 members).
    /// Host passes <c>publishToP2P: true</c>; Guests persist local personal progression with <c>publishToP2P: false</c>.
    /// </summary>
    public static DlcRelinkFinalRankingSettleResult RecordFinalRankingResult(
        Session session,
        int challengeRankId,
        bool isWin,
        int finishTimeSeconds,
        long teamScore,
        IReadOnlyList<DlcRelinkRankPlayerRecord>? teamMembers,
        bool publishToP2P = true,
        bool isTainted = false)
    {
        var state = EnsureState(session.player, Clock(), out _);
        int beforeRankId = state.FinalRankingId;
        int beforeScore = state.FinalRankingScore;
        int upperLimit = ConfigInt("FinalRankingScoreUpperLimit", 0, 9999);

        var currentRankCfg = FinalRankings.Value.TryGetValue(beforeRankId, out var rCfg)
            ? rCfg
            : FinalRankingsSorted.Value.First();

        int delta = isWin ? currentRankCfg.BaseWinScore : -currentRankCfg.BaseLoseScore;
        int afterScore = Math.Clamp(beforeScore + delta, 0, upperLimit);
        int afterRankId = ResolveRankIdForScore(afterScore);
        bool protectTriggered = false;

        if (!isWin && afterRankId < beforeRankId && state.FinalRankingProtectNum > 0)
        {
            state.FinalRankingProtectNum--;
            afterRankId = beforeRankId;
            afterScore = Math.Max(afterScore, currentRankCfg.RankScore);
            protectTriggered = true;
        }
        else if (afterRankId > beforeRankId && FinalRankings.Value.TryGetValue(afterRankId, out var promotedCfg))
        {
            state.FinalRankingProtectNum = promotedCfg.ProtectNum;
        }

        state.FinalRankingId = afterRankId;
        state.FinalRankingScore = afterScore;
        if (afterRankId > state.FinalRankingHistoryMaxRankId)
            state.FinalRankingHistoryMaxRankId = afterRankId;

        if (isWin)
        {
            long playerId = session.player.PlayerData.Id;
            var ch = state.Characters[state.FightCharacterId];
            long nowUnix = Clock().ToUnixTimeSeconds();

            List<DlcRelinkRankPlayerRecord> members;
            if (teamMembers is { Count: > 0 })
            {
                members = teamMembers
                    .Take(DlcRoomModule.RelinkMaxRoomPlayers)
                    .Select((m, idx) =>
                    {
                        bool isLocal = m.PlayerId == playerId;
                        string resolvedName = m.Name ?? string.Empty;
                        int resolvedPortrait = m.HeadPortraitId;
                        int resolvedFrame = m.HeadFrameId;
                        if (isLocal)
                        {
                            if (!string.IsNullOrWhiteSpace(session.player.PlayerData.Name))
                                resolvedName = session.player.PlayerData.Name;
                            if (resolvedPortrait <= 0 && session.player.PlayerData.CurrHeadPortraitId > 0)
                                resolvedPortrait = (int)session.player.PlayerData.CurrHeadPortraitId;
                            if (resolvedFrame <= 0 && session.player.PlayerData.CurrHeadFrameId > 0)
                                resolvedFrame = (int)session.player.PlayerData.CurrHeadFrameId;
                        }
                        else if (P2PBridge.IsEnabled
                                 && m.PlayerId > 0
                                 && m.PlayerId <= uint.MaxValue
                                 && P2PBridge.TryGetPeerRecord((uint)m.PlayerId, out var peerRec)
                                 && peerRec.Profile is { } peerProf)
                        {
                            if (string.IsNullOrWhiteSpace(resolvedName) && !string.IsNullOrWhiteSpace(peerProf.Name))
                                resolvedName = P2PBridge.FormatPeerDisplayName(peerRec.PeerId, peerProf.Name);
                            if (resolvedPortrait <= 0 && peerProf.HeadPortraitId > 0)
                                resolvedPortrait = (int)peerProf.HeadPortraitId;
                            if (resolvedFrame <= 0 && peerProf.HeadFrameId > 0)
                                resolvedFrame = (int)peerProf.HeadFrameId;
                        }
                        return new DlcRelinkRankPlayerRecord
                        {
                            PlayerId = m.PlayerId,
                            Name = resolvedName,
                            CharacterId = m.CharacterId,
                            StyleType = m.StyleType > 0 ? m.StyleType : 1,
                            HeadPortraitId = resolvedPortrait,
                            HeadFrameId = resolvedFrame,
                            TeamId = m.TeamId > 0 ? m.TeamId : idx + 1
                        };
                    })
                    .ToList();
            }
            else
            {
                members =
                [
                    new DlcRelinkRankPlayerRecord
                    {
                        PlayerId = playerId,
                        Name = session.player.PlayerData.Name ?? string.Empty,
                        CharacterId = ch.CharacterId,
                        StyleType = ch.StyleType,
                        HeadPortraitId = (int)session.player.PlayerData.CurrHeadPortraitId,
                        HeadFrameId = (int)session.player.PlayerData.CurrHeadFrameId,
                        TeamId = 1
                    }
                ];
            }

            string memberKey = members.Count == 1
                ? members[0].PlayerId.ToString()
                : string.Join("_", members.Select(m => m.PlayerId).OrderBy(id => id));
            int effectiveChallengeRankId = challengeRankId > 0 ? challengeRankId : afterRankId;
            int effectiveFinishTime = Math.Max(1, finishTimeSeconds);

            var teamRecord = new DlcRelinkRankTeamRecord
            {
                MemberKey = memberKey,
                Score = teamScore,
                ChallengeRankId = effectiveChallengeRankId,
                FinishTime = effectiveFinishTime,
                RecordTime = nowUnix,
                PlayerInfos = members
            };

            state.FinalRankingTopTeams.Add(teamRecord);
            state.FinalRankingTopTeams = state.FinalRankingTopTeams
                .OrderByDescending(t => t.ChallengeRankId)
                .ThenByDescending(t => t.Score)
                .ThenBy(t => t.FinishTime)
                .Take(5)
                .ToList();

            if (!isTainted)
            {
                string entryId = DlcRelinkFinalRankingEntry.BuildId(state.ActivityId, memberKey);
                var existing = DlcRelinkFinalRankingEntry.Collection
                    .Find(Builders<DlcRelinkFinalRankingEntry>.Filter.Eq(e => e.Id, entryId))
                    .FirstOrDefault();

                bool isBetter = existing is null
                    || teamRecord.ChallengeRankId > existing.ChallengeRankId
                    || (teamRecord.ChallengeRankId == existing.ChallengeRankId && teamRecord.Score > existing.Score)
                    || (teamRecord.ChallengeRankId == existing.ChallengeRankId && teamRecord.Score == existing.Score && teamRecord.FinishTime < existing.FinishTime);

                if (isBetter)
                {
                    var entry = new DlcRelinkFinalRankingEntry
                    {
                        Id = entryId,
                        ActivityId = state.ActivityId,
                        MemberKey = memberKey,
                        PlayerIds = members.Select(m => m.PlayerId).Distinct().ToList(),
                        Score = teamRecord.Score,
                        ChallengeRankId = teamRecord.ChallengeRankId,
                        FinishTime = teamRecord.FinishTime,
                        RecordTime = teamRecord.RecordTime,
                        PlayerInfos = teamRecord.PlayerInfos
                    };
                    DlcRelinkFinalRankingEntry.Collection.ReplaceOne(
                        Builders<DlcRelinkFinalRankingEntry>.Filter.Eq(e => e.Id, entryId),
                        entry,
                        new ReplaceOptions { IsUpsert = true });
                }
            }

            if (publishToP2P && !isTainted && P2PBridge.IsEnabled && P2PBridge.IsConnected)
            {
                PublishFinalRankingTeamScoreIfEligible(
                    session,
                    state,
                    effectiveChallengeRankId,
                    teamScore,
                    effectiveFinishTime,
                    nowUnix,
                    memberKey,
                    members);
            }
        }

        session.player.Save();
        session.SendPush(new NotifyDlcRelinkFinalRankingData
        {
            FinalRankingId = state.FinalRankingId,
            FinalRankingScore = state.FinalRankingScore,
            FinalRankingProtectNum = state.FinalRankingProtectNum
        });
        DlcRoomModule.SyncRoomRankAndProfile(session, state);

        return new DlcRelinkFinalRankingSettleResult
        {
            BeforeRankId = beforeRankId,
            AfterRankId = afterRankId,
            BeforeScore = beforeScore,
            AfterScore = afterScore,
            IsProtectTriggered = protectTriggered
        };
    }

    internal static bool IsValidP2PFinalRankingScore(
        int activityId,
        int challengeRankId,
        long score,
        P2PRelinkFinalRankingRecord? record,
        IReadOnlyList<int>? characterIds)
    {
        if (score <= 0 || score > int.MaxValue)
            return false;
        if (!Activities.Value.Any(a => a.Id == activityId))
            return false;
        if (challengeRankId <= 0 || !FinalRankings.Value.ContainsKey(challengeRankId))
            return false;
        if (record is null || record.ChallengeRankId != challengeRankId)
            return false;
        if (record.FinishTime is < 1 or > 86_400)
            return false;
        if (record.Players is null || record.Players.Count is < 1 or > DlcRoomModule.RelinkMaxRoomPlayers)
            return false;
        foreach (var p in record.Players)
        {
            int cfgId = p.CharacterId * 10 + p.StyleType;
            if (p.CharacterId <= 0 || p.StyleType <= 0 || !CharactersByConfigId.Value.ContainsKey(cfgId))
                return false;
        }
        if (characterIds is not null)
        {
            foreach (int cid in characterIds)
            {
                if (cid > 0 && !CharactersByCharId.Value.ContainsKey(cid))
                    return false;
            }
        }
        return true;
    }

    internal static List<string> ValidateRelinkFinalRankingLegitimacy(Session session, PlayerDlcRelinkState state)
    {
        var violations = CompetitiveLegitimacy.ValidateAllOwned(session);
        if (state.Characters.TryGetValue(state.FightCharacterId, out var ch))
        {
            int maxLv = CharacterMaxLevels.Value.GetValueOrDefault(ch.CharacterId, 100);
            if (ch.Level < 1 || ch.Level > maxLv)
                violations.Add($"relink character {ch.CharacterId}: level {ch.Level} outside 1..{maxLv}");

            int maxTalentPts = 0;
            for (int lv = 1; lv <= Math.Min(ch.Level, maxLv); lv++)
                maxTalentPts += GetCharacterLevelTalentPoint(ch.CharacterId, lv);
            if (ch.TotalTalentPoint < 0 || ch.TotalTalentPoint > maxTalentPts)
                violations.Add($"relink character {ch.CharacterId}: totalTalentPoint {ch.TotalTalentPoint} exceeds cap {maxTalentPts}");

            if (ch.TalentTrees.TryGetValue(ch.StyleType, out var tree))
            {
                if (tree.UsedTalentPoints > ch.TotalTalentPoint)
                    violations.Add($"relink character {ch.CharacterId}: usedTalentPoints {tree.UsedTalentPoints} exceeds total {ch.TotalTalentPoint}");
                foreach (var (tid, t) in tree.Talents)
                {
                    int maxT = TalentMaxLevels.Value.GetValueOrDefault(tid, 0);
                    if (t.Level < 0 || (t.Level > 0 && (maxT <= 0 || t.Level > maxT || !Talents.Value.ContainsKey((tid, t.Level)))))
                        violations.Add($"relink character {ch.CharacterId}: invalid talent {tid} level {t.Level}");
                }
            }

            foreach (var (slot, eqUid) in ch.Equip)
            {
                if (slot < 0 || slot > MaxEquipSlotIndex)
                    violations.Add($"relink character {ch.CharacterId}: invalid equip slot {slot}");
                var eq = state.Equips.FirstOrDefault(e => e.Uid == eqUid);
                if (eq is null || !Equips.Value.ContainsKey(eq.TemplateId))
                    violations.Add($"relink character {ch.CharacterId}: missing or invalid equip #{eqUid}");
            }
        }
        else
        {
            violations.Add($"relink character {state.FightCharacterId} missing from state");
        }
        return violations;
    }

    internal static void PublishCurrentFinalRankingScoresIfEligible(Session session)
    {
        if (!P2PBridge.IsEnabled || !P2PBridge.IsConnected || session.player is null)
            return;
        var state = EnsureState(session.player, Clock(), out _);
        if (ValidateRelinkFinalRankingLegitimacy(session, state).Count > 0)
            return;

        long playerId = session.player.PlayerData.Id;
        var entries = DlcRelinkFinalRankingEntry.Collection
            .Find(Builders<DlcRelinkFinalRankingEntry>.Filter.Eq(e => e.ActivityId, state.ActivityId))
            .ToList()
            .Where(e => e.PlayerIds.Contains(playerId) && e.Score > 0 && e.ChallengeRankId > 0)
            .GroupBy(e => e.ChallengeRankId)
            .Select(g => g
                .OrderByDescending(e => e.Score)
                .ThenBy(e => e.FinishTime > 0 ? e.FinishTime : int.MaxValue)
                .First());

        foreach (var entry in entries)
        {
            PublishFinalRankingTeamScoreIfEligible(
                session,
                state,
                entry.ChallengeRankId,
                entry.Score,
                Math.Max(1, entry.FinishTime),
                entry.RecordTime,
                entry.MemberKey,
                entry.PlayerInfos);
        }
    }

    private static void PublishFinalRankingTeamScoreIfEligible(
        Session session,
        PlayerDlcRelinkState state,
        int challengeRankId,
        long teamScore,
        int finishTimeSeconds,
        long recordTime,
        string memberKey,
        IReadOnlyList<DlcRelinkRankPlayerRecord> members)
    {
        if (teamScore <= 0 || teamScore > int.MaxValue || members.Count == 0)
            return;
        var violations = ValidateRelinkFinalRankingLegitimacy(session, state);
        if (violations.Count > 0)
        {
            session.log.Warn($"Relink FinalRanking P2P publish suppressed (legitimacy violation): {violations[0]}");
            return;
        }

        string localNodeId = P2PBridge.NodeId ?? string.Empty;
        uint localSyntheticUid = P2PBridge.SyntheticUid;
        long localPlayerId = session.player.PlayerData.Id;
        var wirePlayers = new List<P2PRelinkFinalRankingPlayer>(members.Count);
        foreach (var m in members.Take(DlcRoomModule.RelinkMaxRoomPlayers))
        {
            bool isLocal = m.PlayerId == localPlayerId;
            string peerId = isLocal
                ? localNodeId
                : (m.PlayerId > 0 && m.PlayerId <= uint.MaxValue && P2PBridge.TryGetPeerIdByUid((uint)m.PlayerId, out string remotePeer)
                    ? remotePeer
                    : (DlcRoomModule.TryGetPeerIdForMember(localPlayerId, m.PlayerId, out string roomPeer)
                        ? roomPeer
                        : string.Empty));
            long wirePlayerId = isLocal && localSyntheticUid > 0 ? localSyntheticUid : m.PlayerId;
            string resolvedName = isLocal && !string.IsNullOrWhiteSpace(session.player.PlayerData.Name)
                ? session.player.PlayerData.Name
                : m.Name;
            int resolvedPortrait = isLocal && session.player.PlayerData.CurrHeadPortraitId > 0
                ? (int)session.player.PlayerData.CurrHeadPortraitId
                : m.HeadPortraitId;
            int resolvedFrame = isLocal && session.player.PlayerData.CurrHeadFrameId > 0
                ? (int)session.player.PlayerData.CurrHeadFrameId
                : m.HeadFrameId;
            if (!isLocal
                && m.PlayerId > 0
                && m.PlayerId <= uint.MaxValue
                && P2PBridge.TryGetPeerRecord((uint)m.PlayerId, out var peerRec)
                && peerRec.Profile is { } peerProf)
            {
                if (string.IsNullOrWhiteSpace(resolvedName) && !string.IsNullOrWhiteSpace(peerProf.Name))
                    resolvedName = P2PBridge.FormatPeerDisplayName(peerRec.PeerId, peerProf.Name);
                if (resolvedPortrait <= 0 && peerProf.HeadPortraitId > 0)
                    resolvedPortrait = (int)peerProf.HeadPortraitId;
                if (resolvedFrame <= 0 && peerProf.HeadFrameId > 0)
                    resolvedFrame = (int)peerProf.HeadFrameId;
            }
            wirePlayers.Add(new P2PRelinkFinalRankingPlayer
            {
                PlayerId = wirePlayerId,
                PeerId = peerId,
                Name = resolvedName,
                CharacterId = m.CharacterId,
                StyleType = m.StyleType,
                HeadPortraitId = resolvedPortrait,
                HeadFrameId = resolvedFrame,
                TeamId = m.TeamId > 0 ? m.TeamId : 1
            });
        }

        string wireMemberKey = wirePlayers.Count == 1
            ? (localSyntheticUid > 0 ? localSyntheticUid.ToString() : memberKey)
            : string.Join("_", wirePlayers.Select(p => p.PlayerId).OrderBy(id => id));

        var record = new P2PRelinkFinalRankingRecord
        {
            ChallengeRankId = challengeRankId,
            FinishTime = Math.Clamp(finishTimeSeconds, 1, 86_400),
            MemberKey = wireMemberKey,
            Players = wirePlayers
        };
        var charIds = wirePlayers.Select(p => p.CharacterId).Where(id => id > 0).Distinct().ToList();
        P2PBridge.PublishScore(
            P2PBridge.RelinkFinalRankingBoard,
            state.ActivityId,
            challengeRankId,
            teamScore,
            charIds,
            session,
            recordTime > 0 ? recordTime : Clock().ToUnixTimeSeconds(),
            arenaRecords: null,
            relinkFinalRanking: record);
    }

    private static int ResolveRankIdForScore(int score)
    {
        int resolved = FinalRankingsSorted.Value.First().RankId;
        foreach (var rank in FinalRankingsSorted.Value)
        {
            if (score >= rank.RankScore)
                resolved = rank.RankId;
        }
        return resolved;
    }

    private static DlcRelinkFinalRankingRankTeamInfo BuildRankTeamDtoFromEntry(
        DlcRelinkFinalRankingEntry entry,
        PlayerData? localPlayerData = null,
        uint localSyntheticUid = 0) => new()
    {
        MemberKey = entry.MemberKey,
        Score = entry.Score,
        ChallengeRankId = entry.ChallengeRankId,
        FinishTime = entry.FinishTime,
        RecordTime = entry.RecordTime,
        PlayerInfos = entry.PlayerInfos.Select(p =>
        {
            long displayPlayerId = p.PlayerId;
            string displayName = p.Name;
            int displayPortrait = p.HeadPortraitId;
            int displayFrame = p.HeadFrameId;

            bool isLocal = localPlayerData is not null
                && (p.PlayerId == localPlayerData.Id || (localSyntheticUid > 0 && p.PlayerId == localSyntheticUid));
            if (isLocal)
            {
                displayPlayerId = localPlayerData!.Id;
                if (!string.IsNullOrWhiteSpace(localPlayerData.Name))
                    displayName = localPlayerData.Name;
                if (localPlayerData.CurrHeadPortraitId > 0)
                    displayPortrait = (int)localPlayerData.CurrHeadPortraitId;
                if (localPlayerData.CurrHeadFrameId > 0)
                    displayFrame = (int)localPlayerData.CurrHeadFrameId;
            }
            else if (P2PBridge.IsEnabled
                     && p.PlayerId > 0
                     && p.PlayerId <= uint.MaxValue
                     && P2PBridge.TryGetPeerRecord((uint)p.PlayerId, out var peerRec)
                     && peerRec.Profile is { } peerProf)
            {
                bool isFallbackName = string.IsNullOrWhiteSpace(displayName)
                    || string.Equals(displayName, "Peer", StringComparison.Ordinal)
                    || displayName.StartsWith("Peer-", StringComparison.Ordinal);
                if (isFallbackName && !string.IsNullOrWhiteSpace(peerProf.Name))
                    displayName = P2PBridge.FormatPeerDisplayName(peerRec.PeerId, peerProf.Name);
                if (displayPortrait <= 0 && peerProf.HeadPortraitId > 0)
                    displayPortrait = (int)peerProf.HeadPortraitId;
                if (displayFrame <= 0 && peerProf.HeadFrameId > 0)
                    displayFrame = (int)peerProf.HeadFrameId;
            }

            return new DlcRelinkFinalRankingRankPlayerInfo
            {
                PlayerId = displayPlayerId,
                Name = displayName,
                CharacterId = p.CharacterId,
                StyleType = p.StyleType,
                HeadPortraitId = displayPortrait,
                HeadFrameId = displayFrame,
                TeamId = p.TeamId
            };
        }).ToList()
    };

    /// <summary>
    /// Rolls <c>DlcRelinkDropGroup</c> -> <c>DlcRelinkRewardGroup</c> entries while honoring each reward row's
    /// <c>LimitNum</c> (per-roll draw cap; &lt;= 0 means unlimited). Guarantees fixed-set drop groups like
    /// Chapter 1 first-clear <c>2038</c> (<c>ExtractNum=3</c>, 3 rows with <c>LimitNum=1</c>) award every entry once.
    /// </summary>
    internal static List<DlcRelinkRewardGroupTable> RollDropGroupRows(List<int> dropGroupIds, Random rng)
    {
        var pickedRows = new List<DlcRelinkRewardGroupTable>();
        foreach (int dropGroupId in dropGroupIds)
        {
            if (!DropGroups.Value.TryGetValue(dropGroupId, out var dropRows))
                continue;
            foreach (var drop in dropRows)
            {
                if (drop.ExtractNum <= 0 || !RewardGroups.Value.TryGetValue(drop.RewardGroupId, out var rewardRows) || rewardRows.Count == 0)
                    continue;

                int[] remaining = new int[rewardRows.Count];
                for (int i = 0; i < rewardRows.Count; i++)
                    remaining[i] = rewardRows[i].LimitNum > 0 ? rewardRows[i].LimitNum : int.MaxValue;

                for (int draw = 0; draw < drop.ExtractNum; draw++)
                {
                    int totalWeight = 0;
                    for (int i = 0; i < rewardRows.Count; i++)
                    {
                        if (remaining[i] > 0 && rewardRows[i].BaseWeight > 0)
                            totalWeight += rewardRows[i].BaseWeight;
                    }
                    if (totalWeight <= 0)
                        break;

                    int roll = rng.Next(totalWeight);
                    int acc = 0;
                    int pickedIdx = -1;
                    for (int i = 0; i < rewardRows.Count; i++)
                    {
                        if (remaining[i] <= 0 || rewardRows[i].BaseWeight <= 0)
                            continue;
                        acc += rewardRows[i].BaseWeight;
                        if (roll < acc)
                        {
                            pickedIdx = i;
                            break;
                        }
                    }
                    if (pickedIdx < 0)
                        break;

                    if (remaining[pickedIdx] < int.MaxValue)
                        remaining[pickedIdx]--;
                    pickedRows.Add(rewardRows[pickedIdx]);
                }
            }
        }
        return pickedRows;
    }

    // AscNet policy (missing-retail): weighted rolls over DlcRelinkDropGroup -> DlcRelinkRewardGroup.
    private static void RollDrops(
        Session session,
        PlayerDlcRelinkState state,
        List<int> dropGroupIds,
        Random rng,
        Dictionary<int, int> changedRelink,
        List<Item> changedInv,
        List<DlcRelinkEquipData> createdEquips,
        List<DlcRelinkRewardGoods> outRewards)
    {
        int maxBag = ConfigInt("EquipMaxNumForOverflow", 0, 1050);
        var itemGrants = new Dictionary<int, int>();

        foreach (var picked in RollDropGroupRows(dropGroupIds, rng))
        {
            if (picked.RewardType == 1 && Equips.Value.ContainsKey(picked.RewardId))
            {
                int equipCount = Math.Max(1, picked.RewardNum);
                for (int n = 0; n < equipCount && state.Equips.Count < maxBag; n++)
                {
                    var eq = CreateEquipRecord(state, picked.RewardId, rng);
                    createdEquips.Add(BuildEquipDto(eq));
                    outRewards.Add(new DlcRelinkRewardGoods
                    {
                        EquipUid = eq.Uid
                    });
                }
            }
            else if (picked.RewardType is 2 or 3 && picked.RewardId > 0 && picked.RewardNum > 0)
            {
                itemGrants[picked.RewardId] = itemGrants.GetValueOrDefault(picked.RewardId, 0) + picked.RewardNum;
            }
        }

        if (itemGrants.Count > 0)
            GrantItems(session, state, itemGrants, changedRelink, changedInv, outRewards);
    }
}
