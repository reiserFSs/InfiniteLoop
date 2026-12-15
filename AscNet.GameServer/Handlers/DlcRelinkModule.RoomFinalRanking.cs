using AscNet.Common.Database;
using AscNet.Common.MsgPack;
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

        bool clearedExactMatch = false;
        DlcRoomModule.DlcRoomInstance? targetRoom = null;

        if (!DlcRoomModule.TryMutateRoom(playerId, room =>
        {
            if (room.LeaderId != playerId)
                return CodeMatchPlayerNotLeader;
            if (room.State == DlcRoomModule.RoomStateMatch)
                return CodeRelinkPlayerIsMatching;
            if (room.PrepStage != PrepStageNone)
                return CodeRelinkPrepareLocked;

            room.SubMode = req.SubMode;
            room.PreferredLevelIds = new List<int>(resolvedLevels);
            room.LevelId = resolvedLevels.Count > 0 ? resolvedLevels[0] : 0;
            if (req.SubMode != RoomSubModeRank && room.FinalRankingExactMatch)
            {
                room.FinalRankingExactMatch = false;
                clearedExactMatch = true;
            }
            targetRoom = room;
            return CodeSuccess;
        }, out int roomErr))
        {
            session.SendResponse(new DlcRelinkSetMatchSubModeResponse { Code = roomErr }, packet.Id);
            return;
        }

        DlcRoomModule.BroadcastToRoom(targetRoom!, new NotifyDlcRelinkSetSubMode
        {
            SubMode = req.SubMode,
            PreferredLevelIds = resolvedLevels
        });
        if (clearedExactMatch)
        {
            DlcRoomModule.BroadcastToRoom(targetRoom!, new NotifyDlcRelinkFinalRankingExactMatchChanged
            {
                Enable = false,
                Reason = 1
            });
        }

        session.SendResponse(new DlcRelinkSetMatchSubModeResponse { Code = CodeSuccess }, packet.Id);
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
        bool clearedExactMatch = false;
        DlcRoomModule.DlcRoomInstance? targetRoom = null;

        if (!DlcRoomModule.TryMutateRoom(playerId, room =>
        {
            if (room.LeaderId != playerId)
                return CodeMatchPlayerNotLeader;
            if (room.State == DlcRoomModule.RoomStateMatch)
                return CodeRelinkPlayerIsMatching;
            if (room.PrepStage != PrepStageNone)
                return CodeRelinkPrepareLocked;

            room.NeedMatchTeammate = req.Enable;
            if (!req.Enable && room.FinalRankingExactMatch)
            {
                room.FinalRankingExactMatch = false;
                clearedExactMatch = true;
            }
            targetRoom = room;
            return CodeSuccess;
        }, out int err))
        {
            session.SendResponse(new DlcRelinkSetNeedMatchTeammateResponse { Code = err }, packet.Id);
            return;
        }

        DlcRoomModule.BroadcastToRoom(targetRoom!, new NotifyDlcRelinkNeedMatchTeammateChanged
        {
            Enable = req.Enable
        });
        if (clearedExactMatch)
        {
            DlcRoomModule.BroadcastToRoom(targetRoom!, new NotifyDlcRelinkFinalRankingExactMatchChanged
            {
                Enable = false,
                Reason = 2
            });
        }

        session.SendResponse(new DlcRelinkSetNeedMatchTeammateResponse { Code = CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcRelinkFinalRankingSetExactMatchRequest")]
    public static void HandleFinalRankingSetExactMatch(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkFinalRankingSetExactMatchRequest>();
        long playerId = session.player.PlayerData.Id;
        DlcRoomModule.DlcRoomInstance? targetRoom = null;

        if (!DlcRoomModule.TryMutateRoom(playerId, room =>
        {
            if (room.LeaderId != playerId)
                return CodeMatchPlayerNotLeader;
            if (room.State == DlcRoomModule.RoomStateMatch)
                return CodeRelinkPlayerIsMatching;
            if (room.PrepStage != PrepStageNone)
                return CodeFinalRankingPrepLocked;
            if (room.SubMode != RoomSubModeRank)
                return CodeFinalRankingExactMatchNotRankMode;

            if (req.Enable)
            {
                if (!room.NeedMatchTeammate)
                    return CodeFinalRankingExactMatchNeedMatchTeammate;

                int? expectedRankId = null;
                foreach (var member in room.Members)
                {
                    var memberPlayer = member.Session?.player;
                    if (memberPlayer is null)
                        return CodeFinalRankingExactMatchRankNotSame;
                    var memberState = EnsureState(memberPlayer, Clock(), out _);
                    if (memberState.FinalRankingId <= 0)
                        return CodeFinalRankingExactMatchRankNotSame;
                    expectedRankId ??= memberState.FinalRankingId;
                    if (memberState.FinalRankingId != expectedRankId.Value)
                        return CodeFinalRankingExactMatchRankNotSame;
                }
            }

            room.FinalRankingExactMatch = req.Enable;
            targetRoom = room;
            return CodeSuccess;
        }, out int err))
        {
            session.SendResponse(new DlcRelinkFinalRankingSetExactMatchResponse { Code = err }, packet.Id);
            return;
        }

        DlcRoomModule.BroadcastToRoom(targetRoom!, new NotifyDlcRelinkFinalRankingExactMatchChanged
        {
            Enable = req.Enable,
            Reason = 0
        });

        session.SendResponse(new DlcRelinkFinalRankingSetExactMatchResponse { Code = CodeSuccess }, packet.Id);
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
        long nowUnix = Clock().ToUnixTimeSeconds();
        int expectedSubMode = isRank ? RoomSubModeRank : RoomSubModeCasual;
        int notStartedCode = isRank ? CodeFinalRankingPrepNotStarted : CodeRelinkPrepareNotStarted;
        int lockedCode = isRank ? CodeFinalRankingPrepLocked : CodeRelinkPrepareLocked;

        DlcRoomModule.DlcRoomInstance? targetRoom = null;
        List<long> confirmedSnapshot = new();
        bool triggeredLock = false;
        long lockTime = 0;
        long prepEndTime = 0;

        if (!DlcRoomModule.TryMutateRoom(playerId, room =>
        {
            if (room.SubMode != expectedSubMode || room.PrepStage == PrepStageNone || room.PrepStage == PrepStageVote)
                return notStartedCode;
            if (room.PrepStage == PrepStageLock || (room.LockTime > 0 && nowUnix >= room.LockTime))
                return lockedCode;

            if (confirm)
                room.ConfirmedPlayerIds.Add(playerId);
            else
                room.ConfirmedPlayerIds.Remove(playerId);

            confirmedSnapshot = room.ConfirmedPlayerIds.OrderBy(id => id).ToList();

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
                lockTime = room.LockTime;
                prepEndTime = room.PrepEndTime;
            }

            targetRoom = room;
            return CodeSuccess;
        }, out int err))
        {
            if (isRank)
                session.SendResponse(new DlcRelinkFinalRankingPrepConfirmResponse { Code = err }, packetId);
            else
                session.SendResponse(new DlcRelinkCasualPrepConfirmResponse { Code = err }, packetId);
            return;
        }

        if (isRank)
        {
            DlcRoomModule.BroadcastToRoom(targetRoom!, new NotifyDlcRelinkFinalRankingPrepConfirmChange
            {
                ConfirmedPlayerIds = confirmedSnapshot
            });
            if (triggeredLock)
            {
                DlcRoomModule.BroadcastToRoom(targetRoom!, new NotifyDlcRelinkFinalRankingPrepLock
                {
                    LockTime = lockTime,
                    PrepEndTime = prepEndTime
                });
            }
            session.SendResponse(new DlcRelinkFinalRankingPrepConfirmResponse { Code = CodeSuccess }, packetId);
        }
        else
        {
            DlcRoomModule.BroadcastToRoom(targetRoom!, new NotifyDlcRelinkCasualPrepConfirmChange
            {
                ConfirmedPlayerIds = confirmedSnapshot
            });
            if (triggeredLock)
            {
                DlcRoomModule.BroadcastToRoom(targetRoom!, new NotifyDlcRelinkCasualPrepLock
                {
                    LockTime = lockTime,
                    PrepEndTime = prepEndTime
                });
            }
            session.SendResponse(new DlcRelinkCasualPrepConfirmResponse { Code = CodeSuccess }, packetId);
        }
    }

    [RequestPacketHandler("DlcRelinkFinalRankingVoteOrderRequest")]
    public static void HandleFinalRankingVoteOrder(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkFinalRankingVoteOrderRequest>();
        long playerId = session.player.PlayerData.Id;
        DlcRoomModule.DlcRoomInstance? targetRoom = null;
        bool enterPrepNow = false;
        NotifyDlcRelinkFinalRankingEnterPrep? enterPrepPush = null;

        if (!DlcRoomModule.TryMutateRoom(playerId, room =>
        {
            if (room.SubMode != RoomSubModeRank || room.PrepStage != PrepStageVote)
                return CodeFinalRankingVoteNotOpen;
            if (room.VotedPlayerIds.Contains(playerId))
                return CodeFinalRankingVoteAlreadyDone;

            var votes = req.Votes ?? new List<DlcRelinkFinalRankingVoteItem>();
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

            room.VotedPlayerIds.Add(playerId);
            room.VotesByPlayer[playerId] = votes
                .Select(v => new DlcRelinkFinalRankingVoteItem { NodeId = v.NodeId, OrderIndex = v.OrderIndex })
                .ToList();

            if (room.Members.All(m => room.VotedPlayerIds.Contains(m.PlayerId)))
            {
                ResolveFinalRankingVotes(room);
                enterPrepPush = TransitionRoomToFinalRankingPrep(room, Clock().ToUnixTimeSeconds());
                enterPrepNow = true;
            }

            targetRoom = room;
            return CodeSuccess;
        }, out int err))
        {
            session.SendResponse(new DlcRelinkFinalRankingVoteOrderResponse { Code = err }, packet.Id);
            return;
        }

        if (enterPrepNow && enterPrepPush is not null)
        {
            DlcRoomModule.BroadcastToRoom(targetRoom!, new DlcRoomStateNotify { State = DlcRoomModule.RoomStateRelinkFinalRankingPrepare });
            DlcRoomModule.BroadcastToRoom(targetRoom!, enterPrepPush);
        }

        session.SendResponse(new DlcRelinkFinalRankingVoteOrderResponse { Code = CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcRelinkFinalRankingSkipVoteRequest")]
    public static void HandleFinalRankingSkipVote(Session session, Packet.Request packet)
    {
        long playerId = session.player.PlayerData.Id;
        DlcRoomModule.DlcRoomInstance? targetRoom = null;
        bool enterPrepNow = false;
        NotifyDlcRelinkFinalRankingEnterPrep? enterPrepPush = null;

        if (!DlcRoomModule.TryMutateRoom(playerId, room =>
        {
            if (room.SubMode != RoomSubModeRank || room.PrepStage != PrepStageVote)
                return CodeFinalRankingVoteNotOpen;
            if (room.VotedPlayerIds.Contains(playerId))
                return CodeFinalRankingVoteAlreadyDone;

            room.VotedPlayerIds.Add(playerId);
            if (room.Members.All(m => room.VotedPlayerIds.Contains(m.PlayerId)))
            {
                ResolveFinalRankingVotes(room);
                enterPrepPush = TransitionRoomToFinalRankingPrep(room, Clock().ToUnixTimeSeconds());
                enterPrepNow = true;
            }

            targetRoom = room;
            return CodeSuccess;
        }, out int err))
        {
            session.SendResponse(new DlcRelinkFinalRankingSkipVoteResponse { Code = err }, packet.Id);
            return;
        }

        if (enterPrepNow && enterPrepPush is not null)
        {
            DlcRoomModule.BroadcastToRoom(targetRoom!, new DlcRoomStateNotify { State = DlcRoomModule.RoomStateRelinkFinalRankingPrepare });
            DlcRoomModule.BroadcastToRoom(targetRoom!, enterPrepPush);
        }

        session.SendResponse(new DlcRelinkFinalRankingSkipVoteResponse { Code = CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcRelinkFinalRankingQueryRankRequest")]
    public static void HandleFinalRankingQueryRank(Session session, Packet.Request packet)
    {
        var state = EnsureState(session.player, Clock(), out _);
        long playerId = session.player.PlayerData.Id;
        int activityId = state.ActivityId;

        // AscNet policy (missing-retail): local server leaderboard stored in dlc_relink_final_ranking_entries.
        var allEntries = DlcRelinkFinalRankingEntry.Collection
            .Find(Builders<DlcRelinkFinalRankingEntry>.Filter.Eq(e => e.ActivityId, activityId))
            .ToList()
            .OrderByDescending(e => e.ChallengeRankId)
            .ThenByDescending(e => e.Score)
            .ThenBy(e => e.FinishTime > 0 ? e.FinishTime : int.MaxValue)
            .ThenBy(e => e.RecordTime)
            .ThenBy(e => e.MemberKey, StringComparer.Ordinal)
            .ToList();

        var topTeams = allEntries.Take(100).Select(BuildRankTeamDtoFromEntry).ToList();

        int selfRank = 0;
        DlcRelinkFinalRankingRankTeamInfo? selfTopTeam = null;
        for (int i = 0; i < allEntries.Count; i++)
        {
            if (allEntries[i].PlayerIds.Contains(playerId))
            {
                selfRank = i + 1;
                selfTopTeam = BuildRankTeamDtoFromEntry(allEntries[i]);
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

        var room = DlcRoomModule.GetRoomForPlayer(fromId);
        if (room is not null)
            DlcRoomModule.BroadcastToRoom(room, notify);
        else
            session.SendPush(notify);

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
        var channels = (req.ChannelList ?? new List<int>()).Where(c => c > 0).Distinct().ToList();
        if (channels.Count == 0)
        {
            session.SendResponse(new DlcRoomAnnounceRecruitResponse { Code = CodeRelinkMatchParamError }, packet.Id);
            return;
        }

        if (req.SubMode == RoomSubModeRank)
        {
            if (!IsFinalRankingOpen(session, state, out int rankErr))
            {
                session.SendResponse(new DlcRoomAnnounceRecruitResponse { Code = rankErr }, packet.Id);
                return;
            }
        }
        else if (req.SubMode == RoomSubModeCasual)
        {
            if (req.PreferredLevelId <= 0 || !Levels.Value.ContainsKey(req.PreferredLevelId))
            {
                session.SendResponse(new DlcRoomAnnounceRecruitResponse { Code = CodeRelinkLevelNotExist }, packet.Id);
                return;
            }
        }
        else
        {
            session.SendResponse(new DlcRoomAnnounceRecruitResponse { Code = CodeRelinkMatchParamError }, packet.Id);
            return;
        }

        string title = (req.Title ?? string.Empty).Trim();

        if (!DlcRoomModule.TryMutateRoom(playerId, room =>
        {
            if (room.LeaderId != playerId)
                return CodeMatchPlayerNotLeader;
            if (room.State == DlcRoomModule.RoomStateMatch)
                return CodeRelinkPlayerIsMatching;

            room.RecruitVersion++;
            room.AbilityLimit = Math.Max(0, req.AbilityLimit);
            room.PendingRecruit = new DlcRoomModule.DlcRoomPendingRecruit
            {
                Title = title,
                ChannelList = channels,
                AbilityLimit = room.AbilityLimit,
                SubMode = req.SubMode,
                PreferredLevelId = req.PreferredLevelId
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
        if (!DlcRoomModule.TryMutateRoom(playerId, room =>
        {
            if (room.LeaderId != playerId)
                return CodeMatchPlayerNotLeader;
            if (room.PendingRecruit is null)
                return CodeRelinkMatchParamError;

            room.PendingRecruit = null;
            return CodeSuccess;
        }, out int err))
        {
            session.SendResponse(new DlcRoomAnnounceRecruitActResponse { Code = err }, packet.Id);
            return;
        }

        session.SendResponse(new DlcRoomAnnounceRecruitActResponse { Code = CodeSuccess }, packet.Id);
    }

    // ---- Prep / Vote Flow Transition (called from DlcRoomModule.HandleMatchRoom inside RoomLock) ----

    internal static void StartPrepAfterMatchLocked(
        Session leaderSession,
        DlcRoomModule.DlcRoomInstance room,
        List<Action> deferredPushes)
    {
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

                DlcRoomModule.EnqueueRoomBroadcastLocked(room, new DlcRoomStateNotify { State = DlcRoomModule.RoomStateRelinkFinalRankingVoting }, deferredPushes);
                DlcRoomModule.EnqueueRoomBroadcastLocked(room, new NotifyDlcRelinkFinalRankingStart
                {
                    ChallengeRankId = challengeRankId,
                    Nodes = nodes.Select(CloneNode).ToList(),
                    VoteStartTime = nowUnix
                }, deferredPushes);
            }
            else
            {
                room.ChallengeRankId = challengeRankId;
                room.FinalRankingNodes = nodes;
                var enterPrep = TransitionRoomToFinalRankingPrep(room, nowUnix);
                DlcRoomModule.EnqueueRoomBroadcastLocked(room, new DlcRoomStateNotify { State = DlcRoomModule.RoomStateRelinkFinalRankingPrepare }, deferredPushes);
                DlcRoomModule.EnqueueRoomBroadcastLocked(room, enterPrep, deferredPushes);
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

            DlcRoomModule.EnqueueRoomBroadcastLocked(room, new DlcRoomStateNotify { State = DlcRoomModule.RoomStateMatchSucceed }, deferredPushes);
            DlcRoomModule.EnqueueRoomBroadcastLocked(room, new NotifyDlcRelinkCasualEnterPrep
            {
                PrepStartTime = room.PrepStartTime,
                LockTime = room.LockTime,
                PrepEndTime = room.PrepEndTime
            }, deferredPushes);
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
            var memberPlayer = member.Session?.player;
            if (memberPlayer is null)
                continue;
            sum += Math.Max(1, EnsureState(memberPlayer, Clock(), out _).FinalRankingId);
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

            // Roll table-driven drops (FirstDropIds on first pass, else DropIds).
            var dropIds = isFirstPass && levelCfg.FirstDropIds is { Count: > 0 }
                ? levelCfg.FirstDropIds
                : levelCfg.DropIds;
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
                FightUid = fightUid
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
    /// Records a FinalRanking completion (score/rank progression + local leaderboard upsert + Top-5 personal list).
    /// AscNet policy (missing-retail): derives score delta from DlcRelinkFinalRanking BaseWinScore/BaseLoseScore and ProtectNum.
    /// </summary>
    public static DlcRelinkFinalRankingSettleResult RecordFinalRankingResult(
        Session session,
        int challengeRankId,
        bool isWin,
        int finishTimeSeconds,
        long teamScore)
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
            string memberKey = playerId.ToString();

            var playerRecord = new DlcRelinkRankPlayerRecord
            {
                PlayerId = playerId,
                Name = session.player.PlayerData.Name ?? string.Empty,
                CharacterId = ch.CharacterId,
                StyleType = ch.StyleType,
                HeadPortraitId = (int)session.player.PlayerData.CurrHeadPortraitId,
                HeadFrameId = (int)session.player.PlayerData.CurrHeadFrameId,
                TeamId = 1
            };

            var teamRecord = new DlcRelinkRankTeamRecord
            {
                MemberKey = memberKey,
                Score = teamScore,
                ChallengeRankId = challengeRankId > 0 ? challengeRankId : afterRankId,
                FinishTime = Math.Max(1, finishTimeSeconds),
                RecordTime = nowUnix,
                PlayerInfos = new List<DlcRelinkRankPlayerRecord> { playerRecord }
            };

            state.FinalRankingTopTeams.Add(teamRecord);
            state.FinalRankingTopTeams = state.FinalRankingTopTeams
                .OrderByDescending(t => t.ChallengeRankId)
                .ThenByDescending(t => t.Score)
                .ThenBy(t => t.FinishTime)
                .Take(5)
                .ToList();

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
                    PlayerIds = new List<long> { playerId },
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

        session.player.Save();
        session.SendPush(new NotifyDlcRelinkFinalRankingData
        {
            FinalRankingId = state.FinalRankingId,
            FinalRankingScore = state.FinalRankingScore
        });

        return new DlcRelinkFinalRankingSettleResult
        {
            BeforeRankId = beforeRankId,
            AfterRankId = afterRankId,
            BeforeScore = beforeScore,
            AfterScore = afterScore,
            IsProtectTriggered = protectTriggered
        };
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

    private static DlcRelinkFinalRankingRankTeamInfo BuildRankTeamDtoFromEntry(DlcRelinkFinalRankingEntry entry) => new()
    {
        MemberKey = entry.MemberKey,
        Score = entry.Score,
        ChallengeRankId = entry.ChallengeRankId,
        FinishTime = entry.FinishTime,
        RecordTime = entry.RecordTime,
        PlayerInfos = entry.PlayerInfos.Select(p => new DlcRelinkFinalRankingRankPlayerInfo
        {
            PlayerId = p.PlayerId,
            Name = p.Name,
            CharacterId = p.CharacterId,
            StyleType = p.StyleType,
            HeadPortraitId = p.HeadPortraitId,
            HeadFrameId = p.HeadFrameId,
            TeamId = p.TeamId
        }).ToList()
    };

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

        foreach (int dropGroupId in dropGroupIds)
        {
            if (!DropGroups.Value.TryGetValue(dropGroupId, out var dropRows))
                continue;
            foreach (var drop in dropRows)
            {
                if (drop.ExtractNum <= 0 || !RewardGroups.Value.TryGetValue(drop.RewardGroupId, out var rewardRows) || rewardRows.Count == 0)
                    continue;

                int totalWeight = rewardRows.Sum(r => Math.Max(0, r.BaseWeight));
                if (totalWeight <= 0)
                    continue;

                for (int draw = 0; draw < drop.ExtractNum; draw++)
                {
                    int roll = rng.Next(totalWeight);
                    int acc = 0;
                    DlcRelinkRewardGroupTable picked = rewardRows[0];
                    foreach (var rr in rewardRows)
                    {
                        acc += Math.Max(0, rr.BaseWeight);
                        if (roll < acc)
                        {
                            picked = rr;
                            break;
                        }
                    }

                    if (picked.RewardType == 1 && Equips.Value.ContainsKey(picked.RewardId))
                    {
                        if (state.Equips.Count < maxBag)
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
            }
        }

        if (itemGrants.Count > 0)
            GrantItems(session, state, itemGrants, changedRelink, changedInv, outRewards);
    }
}
