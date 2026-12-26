using System.Collections.Concurrent;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.Table.V2.share.mentorship;
using AscNet.Table.V2.share.reward;
using AscNet.Table.V2.share.task;
using MongoDB.Driver;

namespace AscNet.GameServer.Handlers
{
    internal static class MentorModule
    {
        // PlayerType values matching client XMentorSystemConfigs.MySelfType
        internal const int TypeNone = 0;
        internal const int TypeTeacher = 1;
        internal const int TypeStudent = 2;

        // Weekly task Status values matching client XMentorSystemConfigs.TaskStatus
        internal const int TaskStatusInit = 0;
        internal const int TaskStatusReceived = 1;
        internal const int TaskStatusCompleted = 2;
        internal const int TaskStatusGetReward = 3;
        internal const int TaskStatusGiveEquip = 4;
        internal const int TaskStatusReceiveEquip = 5;

        // Task.tsv types for Mentor System
        internal const int TaskTypeGrow = 28;
        internal const int TaskTypeGraduate = 29;
        internal const int TaskTypeWeekly = 30;

        // Authoritative CodeText.tsv error codes (20106001-20106083)
        private const int CodeMentorNotExist = 20106002;
        private const int CodeStudentNotExist = 20106003;
        private const int CodeMentorStudentFull = 20106005;
        private const int CodeMentorStudentApplyFull = 20106006;
        private const int CodeMentorApplyCd = 20106007;
        private const int CodeAckApplyNotApply = 20106008;
        private const int CodeAckApplyReachCapacity = 20106009;
        private const int CodeAckApplyStudentLevelError = 20106010;
        private const int CodeRepeatApply = 20106011;
        private const int CodeApplyListFull = 20106012;
        private const int CodeStudentDataError = 20106014;
        private const int CodeCannotApplyIsNotMentor = 20106015;
        private const int CodeCannotApplyToMyself = 20106016;
        private const int CodeYourStudentFull = 20106017;
        private const int CodeIsYourStudentAlready = 20106018;
        private const int CodeCannotSendAnnouncement = 20106021;
        private const int CodeNoAuthority = 20106022;
        private const int CodeDailyApplyCountTooMuch = 20106026;
        private const int CodeCannotTickMyself = 20106030;
        private const int CodeCannotApplyMentorForTheMoment = 20106031;
        private const int CodeCannotApplyStudentForTheMoment = 20106032;
        private const int CodeAddMemberFullForStudent = 20106034;
        private const int CodeAddMemberFullForTeacher = 20106035;
        private const int CodeAnnouncementTooLong = 20106036;
        private const int CodeGraduateConditionNotMet = 20106038;
        private const int CodeCannotGraduateMyself = 20106039;
        private const int CodeMasterStageNotExist = 20106040;
        private const int CodeAlreadyGetStageReward = 20106041;
        private const int CodeMasterStageNotReachCondition = 20106042;
        private const int CodeGetRewardAfterStudentGraduate = 20106043;
        private const int CodeGraduateTaskNotExist = 20106044;
        private const int CodeGraduateTaskNotAchieved = 20106045;
        private const int CodeCannotGetGraduateTaskRewardTwice = 20106046;
        private const int CodeOnlyTeacherCanRefreshGraduateTask = 20106048;
        private const int CodeStudentAlreadyGraduate = 20106049;
        private const int CodeTaskNotExist = 20106050;
        private const int CodeTaskAlreadyReceived = 20106051;
        private const int CodeTaskAlreadyCompleted = 20106052;
        private const int CodeChangeTaskCountTooMany = 20106053;
        private const int CodeGetTaskCountTooMany = 20106054;
        private const int CodeGetWeeklyTaskCountTooMany = 20106055;
        private const int CodeTaskNotInCache = 20106056;
        private const int CodeTaskStatusWrong = 20106061;
        private const int CodeCannotAgreeStudentForTheMoment = 20106068;
        private const int CodeApplyAlreadyTimeout = 20106069;
        private const int CodeMasterTaskExpire = 20106070;
        private const int CodeMonthlyStudentCountTooMany = 20106071;
        private const int CodeMonthlyStudentCountTooManyForMentor = 20106072;
        private const int CodeMessageBoardIsNull = 20106073;
        private const int CodeMessageBoardTooLong = 20106075;
        private const int CodeGiftNotEnough = 20106076;
        private const int CodeCanNotSendToMyself = 20106077;
        private const int CodeAlreadySendGift = 20106078;
        private const int CodeTaskAlreadyChange = 20106079;
        private const int CodeBlockByMentor = 20106081;
        private const int CodeBlockByStudent = 20106082;
        private const int CodeMentorChatNoRelation = 20033017;

        private static readonly object MentorLock = new();

        private static readonly Lazy<IReadOnlyDictionary<string, int>> ConfigByKey = new(() =>
            TableReaderV2.Parse<MentorConfigTable>().ToDictionary(row => row.Key, row => row.Value, StringComparer.Ordinal));

        private static readonly Lazy<HashSet<int>> ValidManifestoTags = new(() =>
            TableReaderV2.Parse<ManifestoTagTable>().Select(row => row.Id).ToHashSet());

        private static readonly Lazy<HashSet<int>> ValidOnlineTags = new(() =>
            TableReaderV2.Parse<OnlineTagTable>().Select(row => row.Id).ToHashSet());

        private static readonly Lazy<IReadOnlyDictionary<int, MasterStageRewardTable>> StageRewardsByCount = new(() =>
            TableReaderV2.Parse<MasterStageRewardTable>().ToDictionary(row => row.Count));

        private static readonly Lazy<IReadOnlyList<StudentWeeklyRewardTable>> StudentWeeklyRewards = new(() =>
            TableReaderV2.Parse<StudentWeeklyRewardTable>().ToArray());

        private static readonly Lazy<IReadOnlyDictionary<int, MasterWeeklyTaskRewardTable>> MasterWeeklyRewardsByTaskId = new(() =>
            TableReaderV2.Parse<MasterWeeklyTaskRewardTable>().ToDictionary(row => row.TaskId));

        private static readonly Lazy<IReadOnlyDictionary<int, StudentChallengeRewardTable>> ChallengeRewardsByTaskId = new(() =>
            TableReaderV2.Parse<StudentChallengeRewardTable>().ToDictionary(row => row.TaskId));

        private static readonly Lazy<IReadOnlyList<TaskTable>> GrowTasks = new(() =>
            TableReaderV2.Parse<TaskTable>().Where(row => row.Type == TaskTypeGrow).OrderBy(row => row.Id).ToArray());

        private static readonly Lazy<IReadOnlyList<TaskTable>> GraduateTasks = new(() =>
            TableReaderV2.Parse<TaskTable>().Where(row => row.Type == TaskTypeGraduate).OrderBy(row => row.Id).ToArray());

        private static readonly Lazy<IReadOnlyList<TaskTable>> WeeklyTasks = new(() =>
            TableReaderV2.Parse<TaskTable>().Where(row => row.Type == TaskTypeWeekly).OrderBy(row => row.Id).ToArray());

        private static readonly Lazy<IReadOnlyDictionary<int, TaskTable>> MentorTasksById = new(() =>
            TableReaderV2.Parse<TaskTable>()
                .Where(row => row.Type is TaskTypeGrow or TaskTypeGraduate or TaskTypeWeekly)
                .ToDictionary(row => row.Id));

        private static int Cfg(string key) => ConfigByKey.Value[key];

        internal static bool IsMentorTask(int taskId) => MentorTasksById.Value.ContainsKey(taskId);
        internal static bool IsMentorTask(TaskTable task) => task.Type is TaskTypeGrow or TaskTypeGraduate or TaskTypeWeekly;

        internal static MentorState EnsureState(Player player) => player.Mentor ??= new MentorState();

        private static long NowUnix() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        private static int CurrentMonthKey(long nowUnix)
        {
            DateTimeOffset utc = DateTimeOffset.FromUnixTimeSeconds(nowUnix);
            return utc.Year * 100 + utc.Month;
        }

        private static Player? LoadPlayer(long playerId, Session? currentSession = null)
        {
            if (playerId <= 0)
                return null;
            if (playerId <= uint.MaxValue && P2P.P2PBridge.IsSyntheticPeerUid((uint)playerId))
                return null;
            if (currentSession is not null && currentSession.player.PlayerData.Id == playerId)
                return currentSession.player;
            return Server.Instance.SessionFromUID(playerId)?.player ?? Player.TryFromPlayerId(playerId);
        }

        private static bool IsOnline(long playerId) => Server.Instance.SessionFromUID(playerId) is not null;

        internal static int ComputePlayerType(Player player)
        {
            MentorState state = EnsureState(player);
            int level = (int)player.PlayerData.Level;
            int beStudentLv = Cfg("BeStudentLv");
            int beMentorLv = Cfg("BeMentorLv");
            int autoGraduateLv = Cfg("AutoGraduateLv");

            if (level < beStudentLv)
                return TypeNone;
            if (state.HasGraduated)
                return TypeTeacher;
            if (level >= autoGraduateLv)
                return TypeTeacher;
            if (state.PlayerType == TypeTeacher && level >= beMentorLv)
                return TypeTeacher;
            if (level >= beMentorLv && state.TeacherId == 0 && state.PlayerType != TypeStudent)
                return TypeTeacher;
            return TypeStudent;
        }

        internal static Dictionary<string, object> BuildProfileDetail(Player player)
        {
            MentorState state = EnsureState(player);
            int type = ComputePlayerType(player);
            long mentorId = type == TypeStudent ? state.TeacherId : 0;
            return new Dictionary<string, object>
            {
                ["MentorType"] = type,
                ["MentorId"] = mentorId
            };
        }

        internal static Dictionary<string, object> BuildRemoteProfileDetail(int level)
        {
            int type = level >= Cfg("BeMentorLv") ? TypeTeacher
                : level >= Cfg("BeStudentLv") ? TypeStudent
                : TypeNone;
            return new Dictionary<string, object>
            {
                ["MentorType"] = type,
                ["MentorId"] = 0L
            };
        }

        internal static int GetChatMentorType(Player player) => ComputePlayerType(player);

        internal static void SendLoginPushes(Session session)
        {
            lock (MentorLock)
            {
                ReconcileStateLocked(session, pushNotifications: false);
                NotifyMentorData data = BuildNotifyMentorDataLocked(session.player, session);
                session.SendPush(data);
                MentorState state = EnsureState(session.player);
                session.SendPush(new NotifyMentorChat
                {
                    ChatMessages = state.MentorChatHistory.ToList()
                });
                BroadcastOnlineStatusLocked(session.player, online: true);
            }
        }

        internal static void OnPlayerLevelChanged(Session session)
        {
            lock (MentorLock)
            {
                Player player = session.player;
                int level = (int)player.PlayerData.Level;
                ReconcileStateLocked(session, pushNotifications: true);
                NotifyMemberLevelChange levelPush = new()
                {
                    MemberId = player.PlayerData.Id,
                    Level = level
                };
                foreach (long peerId in GetRelatedMemberIdsLocked(player))
                {
                    if (Server.Instance.SessionFromUID(peerId) is { } peerSession)
                        peerSession.SendPush(levelPush);
                }
            }
        }

        internal static void OnStudentWeeklyTaskCompleted(Session session, int taskId)
        {
            lock (MentorLock)
            {
                Player student = session.player;
                MentorState state = EnsureState(student);
                MentorTaskRecord? record = state.WeeklyTask.FirstOrDefault(t => t.TaskId == taskId);
                if (record is null || record.Status != TaskStatusReceived)
                    return;

                record.Status = TaskStatusCompleted;
                state.WeeklyTaskCompleteCount++;
                student.Save();

                List<MentorTask> wireWeekly = BuildMentorTaskList(student, state.WeeklyTask);
                session.SendPush(new NotifyStudentWeeklyTaskProgress { WeeklyTaskCompleteCount = state.WeeklyTaskCompleteCount });
                session.SendPush(new NotifyStudentWeeklyTaskChange { WeeklyTask = wireWeekly });

                if (state.TeacherId > 0 && Server.Instance.SessionFromUID(state.TeacherId) is { } teacherSession)
                {
                    teacherSession.SendPush(new NotifyMentorStudentWeeklyTaskChange
                    {
                        StudentId = student.PlayerData.Id,
                        WeeklyTask = wireWeekly
                    });
                }
            }
        }

        internal static void CheckTeacherDailyActivation(Session session)
        {
            lock (MentorLock)
            {
                Player player = session.player;
                MentorState state = EnsureState(player);
                ReconcileStateLocked(session, pushNotifications: true);
                if (state.PlayerType != TypeTeacher)
                    return;

                int threshold = Cfg("ActivationCount");
                int grantCount = Cfg("ActivationRewardCount");
                int itemId = Cfg("ActivationItemId");
                if (state.DailyActivationGrantedCount >= grantCount)
                    return;

                long dailyActiveness = session.inventory.Items.FirstOrDefault(i => i.Id == Inventory.DailyActiveness)?.Count ?? 0;
                if (dailyActiveness < threshold)
                    return;

                int toGrant = grantCount - state.DailyActivationGrantedCount;
                Item item = session.inventory.Do(itemId, toGrant);
                state.DailyActivationGrantedCount += toGrant;
                state.WeeklyActivation += toGrant;
                session.inventory.Save();
                player.Save();

                session.SendPush(new NotifyItemDataList { ItemDataList = [item] });
                session.SendPush(new NotifyMentorActivationReward
                {
                    ItemId = itemId,
                    Count = toGrant
                });
            }
        }

        internal static void SendMentorChat(Session session, NotifyChatMessage message)
        {
            lock (MentorLock)
            {
                Player sender = session.player;
                ReconcileStateLocked(session, pushNotifications: true);
                MentorState state = EnsureState(sender);
                List<long> recipients = GetMentorChatMemberIdsLocked(sender);
                if (recipients.Count <= 1)
                    throw new AscNet.Common.ServerCodeException("No mentor chat recipients", CodeMentorChatNoRelation);

                message.MentorType = state.PlayerType;
                MentorChatMessage record = ToMentorChatMessage(message);
                int maxCount = Cfg("MentorChatMaxCount");

                foreach (long memberId in recipients)
                {
                    if (memberId <= uint.MaxValue && P2P.P2PBridge.IsKnownPeerUid((uint)memberId))
                    {
                        P2P.P2PBridge.SendMentorChat(session, (uint)memberId, message);
                        continue;
                    }
                    Player? member = LoadPlayer(memberId, session);
                    if (member is null)
                        continue;
                    MentorState memberState = EnsureState(member);
                    memberState.MentorChatHistory.Add(record);
                    while (memberState.MentorChatHistory.Count > maxCount)
                        memberState.MentorChatHistory.RemoveAt(0);
                    member.Save();

                    if (Server.Instance.SessionFromUID(memberId) is { } memberSession)
                        memberSession.SendPush(message);
                }
            }
        }

        internal static void ReconcileState(Session session, bool pushNotifications)
        {
            lock (MentorLock)
            {
                ReconcileStateLocked(session, pushNotifications);
            }
        }

        private static bool ReconcileStateLocked(Session session, bool pushNotifications)
        {
            Player player = session.player;
            MentorState state = EnsureState(player);
            long now = NowUnix();
            long dayKey = TaskModule.CurrentDailyResetPeriod(now);
            long weekKey = TaskModule.CurrentWeeklyResetPeriod(now);
            int monthKey = CurrentMonthKey(now);
            bool changed = false;

            int oldType = state.PlayerType;
            int level = (int)player.PlayerData.Level;
            int graduateLv = Cfg("GraduateLv");
            int autoGraduateLv = Cfg("AutoGraduateLv");

            // Auto-graduation at AutoGraduateLv (83) for active students
            if (oldType == TypeStudent && !state.HasGraduated && level >= autoGraduateLv)
            {
                List<RewardGoods> rewards = GraduateStudentLocked(session, isAuto: true, pushNotifications);
                if (pushNotifications)
                    session.SendPush(new NotifyIGraduate { RewardGoodsList = rewards });
                return true;
            }

            int computedType = ComputePlayerType(player);
            if (state.PlayerType != computedType)
            {
                state.PlayerType = computedType;
                changed = true;
            }

            if (state.WeeklyLevel <= 0)
            {
                state.WeeklyLevel = level;
                changed = true;
            }

            // Prune expired ApplyList entries and reject cooldowns
            long applyTimeoutSec = Cfg("ApplyTimeout") * 60L;
            if (state.ApplyList.RemoveAll(a => now - a.CreateTime > applyTimeoutSec) > 0)
                changed = true;
            List<long> expiredCooldowns = state.RejectedApplyCooldowns.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList();
            foreach (long key in expiredCooldowns)
            {
                state.RejectedApplyCooldowns.Remove(key);
                changed = true;
            }

            // Prune expired retained graduates for teachers
            long retainSec = Cfg("GraduateStudentRetainDay") * 86_400L;
            if (state.Students.RemoveAll(s => s.IsGraduate && s.GraduateTime > 0 && now - s.GraduateTime > retainSec) > 0)
                changed = true;

            // Monthly reset
            if (state.MonthlyResetKey != monthKey)
            {
                state.MonthlyResetKey = monthKey;
                state.MonthlyStudentCount = 0;
                changed = true;
            }

            // Weekly reset (Monday 05:00 UTC via TaskModule.CurrentWeeklyResetPeriod)
            bool weeklyResetOccurred = false;
            if (state.WeeklyResetKey < 0)
            {
                state.WeeklyResetKey = weekKey;
                changed = true;
            }
            else if (state.WeeklyResetKey != weekKey)
            {
                weeklyResetOccurred = true;
                int sendEquipMailId = Cfg("StudentWeeklyResetSendEquipMailId");
                int activationRewardId = Cfg("ActivationRewardId");
                foreach (MentorTaskRecord task in state.WeeklyTask.Where(t => t.Status == TaskStatusGiveEquip))
                {
                    int rewardId = task.RewardId > 0 ? task.RewardId : activationRewardId;
                    DeliverMailLocked(player, sendEquipMailId, rewardId, $"mentor-weekly-equip:{weekKey}:{task.TaskId}", now);
                }

                state.WeeklyTaskCompleteCount = 0;
                state.WeeklyTaskReward.Clear();
                state.WeeklyTask.Clear();
                state.WeeklyLevel = level;
                state.WeeklyActivation = 0;
                state.WeeklyResetKey = weekKey;
                changed = true;

                // Clear unused ActivationItemId (96006) at weekly reset
                int activationItemId = Cfg("ActivationItemId");
                Item? activationItem = session.inventory.Items.FirstOrDefault(i => i.Id == activationItemId);
                if (activationItem is not null && activationItem.Count > 0)
                {
                    activationItem.Count = 0;
                    session.inventory.Save();
                    if (pushNotifications)
                        session.SendPush(new NotifyItemDataList { ItemDataList = [activationItem] });
                }
            }

            // Daily reset
            bool dailyResetOccurred = false;
            if (state.DailyResetKey < 0 || state.DailyResetKey != dayKey)
            {
                dailyResetOccurred = state.DailyResetKey >= 0;
                state.DailyResetKey = dayKey;
                state.DailyChangeTaskCount = 0;
                state.DailyReceivedTaskCount = 0;
                state.DailyActivationGrantedCount = 0;
                state.ChangeTaskCache.Clear();

                if (state.PlayerType == TypeStudent && !state.HasGraduated && level < graduateLv)
                    RollSystemTasks(player, state);
                else if (state.SystemTask.Count > 0)
                    state.SystemTask.Clear();
                changed = true;
            }
            else if (state.PlayerType == TypeStudent && !state.HasGraduated && level < graduateLv && state.SystemTask.Count == 0)
            {
                RollSystemTasks(player, state);
                changed = true;
            }
            else if ((state.PlayerType != TypeStudent || state.HasGraduated || level >= graduateLv) && state.SystemTask.Count > 0)
            {
                state.SystemTask.Clear();
                changed = true;
            }

            if (state.DailyApplyDay != dayKey)
            {
                state.DailyApplyDay = dayKey;
                state.DailyApplyCount = 0;
                changed = true;
            }

            if (changed)
                player.Save();

            if (pushNotifications)
            {
                if (oldType != state.PlayerType)
                    session.SendPush(BuildNotifyMentorChangeDataLocked(player, session));
                if (weeklyResetOccurred)
                    session.SendPush(new NotifyMentorMemberWeeklyReset { WeeklyLevel = state.WeeklyLevel });
                if (dailyResetOccurred)
                {
                    if (state.PlayerType == TypeStudent)
                        session.SendPush(new NotifyStudentDailyReset { SystemTask = BuildMentorTaskList(player, state.SystemTask) });
                    else if (state.PlayerType == TypeTeacher)
                        session.SendPush(BuildTeacherDailyResetLocked(player, session));
                }
            }

            return changed;
        }

        private static void RollSystemTasks(Player player, MentorState state)
        {
            int count = Cfg("SysReleaseTaskCount");
            HashSet<int> excluded = state.WeeklyTask.Select(t => t.TaskId).ToHashSet();
            List<int> pool = WeeklyTasks.Value.Select(t => t.Id).Where(id => !excluded.Contains(id)).ToList();
            if (pool.Count == 0)
                pool = WeeklyTasks.Value.Select(t => t.Id).ToList();

            int seed = HashCode.Combine(player.PlayerData.Id, state.DailyResetKey);
            Random rng = new(seed);
            List<int> picked = pool.OrderBy(_ => rng.Next()).Take(Math.Min(count, pool.Count)).ToList();
            state.SystemTask = picked.Select(id => new MentorTaskRecord
            {
                TaskId = id,
                Status = TaskStatusInit,
                RewardId = 0,
                HasChange = false
            }).ToList();
        }

        // --- 22 Request Handlers ---

        [RequestPacketHandler("GetMentorPlayerInfoListRequest")]
        public static void GetMentorPlayerInfoListHandler(Session session, Packet.Request packet)
        {
            GetMentorPlayerInfoListRequest req = packet.Deserialize<GetMentorPlayerInfoListRequest>();
            List<MentorPlayerInfo> list = [];
            lock (MentorLock)
            {
                ReconcileStateLocked(session, pushNotifications: true);
                foreach (long id in (req.Ids ?? []).Distinct())
                {
                    Player? target = LoadPlayer(id, session);
                    if (target is not null)
                        list.Add(BuildPlayerInfoLocked(target, studentRecord: null, session));
                    else if (id > 0 && id <= uint.MaxValue && P2P.P2PBridge.TryGetPeerRecord((uint)id, out P2P.P2PPeerRecord? remote))
                        list.Add(BuildRemoteMentorPlayerInfo(remote, studentRecord: null));
                }
            }
            session.SendResponse(new GetMentorPlayerInfoListResponse { Code = 0, PlayerInfoList = list }, packet.Id);
        }

        [RequestPacketHandler("GetMentorSpecifyPlayerInfoRequest")]
        public static void GetMentorSpecifyPlayerInfoHandler(Session session, Packet.Request packet)
        {
            GetMentorSpecifyPlayerInfoRequest req = packet.Deserialize<GetMentorSpecifyPlayerInfoRequest>();
            lock (MentorLock)
            {
                ReconcileStateLocked(session, pushNotifications: true);
                Player? target = LoadPlayer(req.Id, session);
                if (target is null)
                {
                    if (req.Id > 0 && req.Id <= uint.MaxValue && P2P.P2PBridge.TryGetPeerRecord((uint)req.Id, out P2P.P2PPeerRecord? remote))
                    {
                        session.SendResponse(new GetMentorSpecifyPlayerInfoResponse
                        {
                            Code = 0,
                            PlayerInfo = BuildRemoteMentorPlayerInfo(remote, studentRecord: null)
                        }, packet.Id);
                        return;
                    }
                    int notFound = EnsureState(session.player).PlayerType == TypeTeacher ? CodeStudentNotExist : CodeMentorNotExist;
                    session.SendResponse(new GetMentorSpecifyPlayerInfoResponse { Code = notFound }, packet.Id);
                    return;
                }
                session.SendResponse(new GetMentorSpecifyPlayerInfoResponse
                {
                    Code = 0,
                    PlayerInfo = BuildPlayerInfoLocked(target, studentRecord: null, session)
                }, packet.Id);
            }
        }

        [RequestPacketHandler("GetMentorRecommendPlayerListRequest")]
        public static void GetMentorRecommendPlayerListHandler(Session session, Packet.Request packet)
        {
            List<MentorPlayerInfo> list = [];
            lock (MentorLock)
            {
                ReconcileStateLocked(session, pushNotifications: true);
                Player caller = session.player;
                MentorState callerState = EnsureState(caller);
                if (callerState.PlayerType is TypeTeacher or TypeStudent)
                {
                    int maxRecommend = Cfg("MaxRecommendCount");
                    int maxScan = Cfg("MaxRecommendRecordCount");
                    int maxStudents = Cfg("MaxStudentCount");
                    int monthlyLimit = Cfg("MonthlyStudentCount");
                    int graduateLv = Cfg("GraduateLv");
                    long callerId = caller.PlayerData.Id;
                    uint callerUid = checked((uint)callerId);

                    // AscNet policy: surface live P2P peers with known profiles first, then fill remaining slots locally.
                    int beMentorLv = Cfg("BeMentorLv");
                    int beStudentLv = Cfg("BeStudentLv");
                    foreach (P2P.P2PPeerRecord remote in P2P.P2PBridge.SnapshotPeers())
                    {
                        if (list.Count >= maxRecommend) break;
                        if (!remote.Online) continue;
                        if (remote.Profile is null || (string.IsNullOrWhiteSpace(remote.Profile.Name) && remote.Profile.Level <= 0)) continue;
                        if (caller.Social.Blocked.ContainsKey(remote.Uid)) continue;
                        if (callerState.TeacherId == remote.Uid || callerState.Students.Any(s => s.PlayerId == remote.Uid)) continue;
                        if (P2P.P2PBridge.HasOutboundMentorApply(callerId, remote.Uid, Cfg("ApplyTimeout") * 60L)) continue;
                        int remoteLevel = Math.Max(1, remote.Profile.Level);
                        bool remoteEligible = callerState.PlayerType == TypeStudent
                            ? remoteLevel >= beMentorLv
                            : remoteLevel >= beStudentLv && remoteLevel < graduateLv;
                        if (!remoteEligible) continue;
                        list.Add(BuildRemoteMentorPlayerInfo(remote, studentRecord: null));
                    }

                    if (list.Count < maxRecommend)
                    {
                        List<Player> candidates = Player.collection
                            .Find(Builders<Player>.Filter.Ne(p => p.PlayerData.Id, callerId))
                            .Limit(maxScan)
                            .ToList();

                        List<Player> eligible = [];
                        foreach (Player candidate in candidates)
                        {
                            uint candUid = checked((uint)candidate.PlayerData.Id);
                            if (caller.Social.Blocked.ContainsKey(candUid) || candidate.Social.Blocked.ContainsKey(callerUid))
                                continue;
                            MentorState cState = EnsureState(candidate);
                            int cType = ComputePlayerType(candidate);
                            if (callerState.PlayerType == TypeStudent)
                            {
                                if (cType != TypeTeacher)
                                    continue;
                                if (CountActiveStudents(cState) >= maxStudents || cState.MonthlyStudentCount >= monthlyLimit)
                                    continue;
                                if (cState.ApplyList.Any(a => a.ApplyId == callerId))
                                    continue;
                            }
                            else
                            {
                                if (cType != TypeStudent || cState.HasGraduated || candidate.PlayerData.Level >= graduateLv)
                                    continue;
                                if (cState.TeacherId != 0)
                                    continue;
                                if (cState.ApplyList.Any(a => a.ApplyId == callerId))
                                    continue;
                            }
                            eligible.Add(candidate);
                        }

                        foreach (Player candidate in eligible
                                     .OrderByDescending(p => EnsureState(p).HasPublishedAnnouncement)
                                     .ThenByDescending(p => IsOnline(p.PlayerData.Id))
                                     .ThenByDescending(p => p.PlayerData.LastLoginTime)
                                     .Take(maxRecommend - list.Count))
                        {
                            list.Add(BuildPlayerInfoLocked(candidate, studentRecord: null, session));
                        }
                    }
                }
            }
            session.SendResponse(new GetMentorRecommendPlayerListResponse { Code = 0, RecommendList = list }, packet.Id);
        }

        [RequestPacketHandler("PublishAnnouncementRequest")]
        public static void PublishAnnouncementHandler(Session session, Packet.Request packet)
        {
            PublishAnnouncementRequest req = packet.Deserialize<PublishAnnouncementRequest>();
            int code = 0;
            lock (MentorLock)
            {
                ReconcileStateLocked(session, pushNotifications: true);
                Player player = session.player;
                MentorState state = EnsureState(player);
                if (state.PlayerType == TypeNone)
                {
                    code = CodeCannotSendAnnouncement;
                }
                else
                {
                    string announcement = req.Announcement ?? string.Empty;
                    List<int> tags = (req.Tags ?? []).Distinct().Where(ValidManifestoTags.Value.Contains).ToList();
                    List<int> onlineTags = (req.OnlineTags ?? []).Distinct().Where(ValidOnlineTags.Value.Contains).ToList();
                    if (announcement.Length > Cfg("AnnouncementMaxLength"))
                    {
                        code = CodeAnnouncementTooLong;
                    }
                    else if (tags.Count > Cfg("NormalLabelMaxCount") || onlineTags.Count > Cfg("TimeLabelMaxCount"))
                    {
                        code = CodeNoAuthority;
                    }
                    else
                    {
                        state.Tag = tags;
                        state.OnlineTag = onlineTags;
                        state.Announcement = announcement;
                        state.HasPublishedAnnouncement = true;
                        player.Save();
                    }
                }
            }
            session.SendResponse(new PublishAnnouncementResponse { Code = code }, packet.Id);
        }

        [RequestPacketHandler("ApplyMentorRequest")]
        public static void ApplyMentorHandler(Session session, Packet.Request packet)
        {
            ApplyMentorRequest req = packet.Deserialize<ApplyMentorRequest>();
            int code = 0;
            lock (MentorLock)
            {
                ReconcileStateLocked(session, pushNotifications: true);
                Player caller = session.player;
                MentorState callerState = EnsureState(caller);
                long now = NowUnix();
                long callerId = caller.PlayerData.Id;
                uint callerUid = checked((uint)callerId);

                if (callerState.PlayerType == TypeNone)
                {
                    code = CodeNoAuthority;
                }
                else if (callerState.TickPunishUntil > now)
                {
                    code = callerState.PlayerType == TypeStudent ? CodeCannotApplyMentorForTheMoment : CodeCannotApplyStudentForTheMoment;
                }
                else if (callerState.PlayerType == TypeStudent && callerState.TeacherId != 0)
                {
                    code = CodeAddMemberFullForStudent;
                }
                else if (callerState.PlayerType == TypeTeacher && CountActiveStudents(callerState) >= Cfg("MaxStudentCount"))
                {
                    code = CodeYourStudentFull;
                }
                else if (callerState.PlayerType == TypeTeacher && callerState.MonthlyStudentCount >= Cfg("MonthlyStudentCount"))
                {
                    code = CodeMonthlyStudentCountTooManyForMentor;
                }
                else
                {
                    int maxDaily = Cfg("MaxDailyApply");
                    int maxApply = Cfg("MaxApplyCount");
                    long applyTimeoutSec = Cfg("ApplyTimeout") * 60L;
                    int graduateLv = Cfg("GraduateLv");

                    foreach (long targetId in (req.TargetPlayerId ?? []).Distinct())
                    {
                        if (callerState.DailyApplyCount >= maxDaily)
                        {
                            code = CodeDailyApplyCountTooMuch;
                            break;
                        }
                        if (targetId == callerId)
                        {
                            code = CodeCannotApplyToMyself;
                            continue;
                        }
                        Player? target = LoadPlayer(targetId, session);
                        if (target is null)
                        {
                            if (targetId > 0 && targetId <= uint.MaxValue && P2P.P2PBridge.TryGetPeerRecord((uint)targetId, out P2P.P2PPeerRecord? remotePeer))
                            {
                                if (caller.Social.Blocked.ContainsKey((uint)targetId))
                                {
                                    code = callerState.PlayerType == TypeStudent ? CodeBlockByMentor : CodeBlockByStudent;
                                    continue;
                                }
                                int remoteLevel = Math.Max(1, remotePeer.Profile?.Level ?? 1);
                                if (callerState.PlayerType == TypeStudent)
                                {
                                    if (remoteLevel < Cfg("BeMentorLv"))
                                    {
                                        code = CodeCannotApplyIsNotMentor;
                                        continue;
                                    }
                                }
                                else if (remoteLevel < Cfg("BeStudentLv") || remoteLevel >= graduateLv)
                                {
                                    code = CodeAckApplyStudentLevelError;
                                    continue;
                                }
                                if (P2P.P2PBridge.HasOutboundMentorApply(callerId, (uint)targetId, applyTimeoutSec))
                                {
                                    code = CodeRepeatApply;
                                    continue;
                                }
                                callerState.DailyApplyCount++;
                                caller.Save();
                                P2P.P2PBridge.SendMentorApply(caller.PlayerData.Id, (uint)targetId, callerState.PlayerType == TypeTeacher);
                                code = 0;
                                continue;
                            }
                            code = callerState.PlayerType == TypeTeacher ? CodeStudentNotExist : CodeMentorNotExist;
                            continue;
                        }
                        uint targetUid = checked((uint)targetId);
                        if (caller.Social.Blocked.ContainsKey(targetUid) || target.Social.Blocked.ContainsKey(callerUid))
                        {
                            code = callerState.PlayerType == TypeStudent ? CodeBlockByMentor : CodeBlockByStudent;
                            continue;
                        }

                        MentorState targetState = EnsureState(target);
                        int targetType = ComputePlayerType(target);
                        targetState.ApplyList.RemoveAll(a => now - a.CreateTime > applyTimeoutSec);

                        if (callerState.PlayerType == TypeStudent)
                        {
                            if (targetType != TypeTeacher) { code = CodeCannotApplyIsNotMentor; continue; }
                            if (CountActiveStudents(targetState) >= Cfg("MaxStudentCount")) { code = CodeMentorStudentFull; continue; }
                            if (targetState.MonthlyStudentCount >= Cfg("MonthlyStudentCount")) { code = CodeMonthlyStudentCountTooMany; continue; }
                        }
                        else
                        {
                            if (targetType != TypeStudent || targetState.HasGraduated || target.PlayerData.Level >= graduateLv)
                            {
                                code = CodeAckApplyStudentLevelError;
                                continue;
                            }
                            if (targetState.TeacherId != 0) { code = CodeAddMemberFullForTeacher; continue; }
                        }

                        if (targetState.RejectedApplyCooldowns.TryGetValue(callerId, out long cdUntil) && cdUntil > now)
                        {
                            code = CodeMentorApplyCd;
                            continue;
                        }
                        if (targetState.ApplyList.Any(a => a.ApplyId == callerId))
                        {
                            code = CodeRepeatApply;
                            continue;
                        }
                        if (targetState.ApplyList.Count >= maxApply)
                        {
                            code = callerState.PlayerType == TypeStudent ? CodeMentorStudentApplyFull : CodeApplyListFull;
                            continue;
                        }

                        targetState.ApplyList.Add(new MentorApply { ApplyId = callerId, CreateTime = now });
                        target.Save();
                        callerState.DailyApplyCount++;
                        caller.Save();
                        code = 0;

                        if (Server.Instance.SessionFromUID(targetId) is { } targetSession)
                        {
                            targetSession.SendPush(new NotifyAddMentorApply
                            {
                                ApplyId = callerId,
                                CreateTime = now
                            });
                        }
                    }
                }
            }
            session.SendResponse(new ApplyMentorResponse { Code = code }, packet.Id);
        }

        [RequestPacketHandler("OperationApplyMentorRequest")]
        public static void OperationApplyMentorHandler(Session session, Packet.Request packet)
        {
            OperationApplyMentorRequest req = packet.Deserialize<OperationApplyMentorRequest>();
            int code = 0;
            lock (MentorLock)
            {
                ReconcileStateLocked(session, pushNotifications: true);
                Player caller = session.player;
                MentorState callerState = EnsureState(caller);
                long now = NowUnix();
                long applyTimeoutSec = Cfg("ApplyTimeout") * 60L;

                foreach (long targetId in (req.TargetPlayerId ?? []).Distinct())
                {
                    MentorApply? apply = callerState.ApplyList.FirstOrDefault(a => a.ApplyId == targetId);
                    if (apply is null)
                    {
                        code = CodeAckApplyNotApply;
                        continue;
                    }
                    callerState.ApplyList.Remove(apply);

                    if (now - apply.CreateTime > applyTimeoutSec)
                    {
                        caller.Save();
                        code = CodeApplyAlreadyTimeout;
                        continue;
                    }

                    if (!req.IsAccept)
                    {
                        int cdMinutes = callerState.PlayerType == TypeTeacher ? Cfg("ApplyCd") : Cfg("StudentRefuseApplyInterval");
                        if (cdMinutes > 0)
                            callerState.RejectedApplyCooldowns[targetId] = now + cdMinutes * 60L;
                        caller.Save();
                        if (targetId > 0 && targetId <= uint.MaxValue && P2P.P2PBridge.IsKnownPeerUid((uint)targetId))
                            P2P.P2PBridge.SendMentorRefuse((uint)targetId);
                        code = 0;
                        continue;
                    }

                    Player? target = LoadPlayer(targetId, session);
                    if (target is null)
                    {
                        if (targetId > 0 && targetId <= uint.MaxValue && (P2P.P2PBridge.IsKnownPeerUid((uint)targetId) || P2P.P2PBridge.IsSyntheticPeerUid((uint)targetId)))
                        {
                            if (callerState.PlayerType == TypeTeacher)
                            {
                                if (CountActiveStudents(callerState) >= Cfg("MaxStudentCount"))
                                {
                                    caller.Save();
                                    code = CodeYourStudentFull;
                                    continue;
                                }
                                if (!callerState.Students.Any(s => s.PlayerId == targetId))
                                {
                                    callerState.Students.Add(new MentorStudentRecord { PlayerId = targetId, ReachTime = now });
                                    callerState.MonthlyStudentCount++;
                                }
                            }
                            else if (callerState.PlayerType == TypeStudent)
                            {
                                if (callerState.TeacherId != 0)
                                {
                                    caller.Save();
                                    code = CodeAddMemberFullForStudent;
                                    continue;
                                }
                                callerState.TeacherId = targetId;
                            }
                            caller.Save();
                            session.SendPush(BuildNotifyMentorChangeDataLocked(caller, session));
                            P2P.P2PBridge.SendMentorAccept((uint)targetId, callerState.PlayerType == TypeTeacher);
                            code = 0;
                            continue;
                        }
                        caller.Save();
                        code = callerState.PlayerType == TypeTeacher ? CodeStudentNotExist : CodeMentorNotExist;
                        continue;
                    }

                    Player teacher, student;
                    if (callerState.PlayerType == TypeTeacher && ComputePlayerType(target) == TypeStudent)
                    {
                        teacher = caller;
                        student = target;
                    }
                    else if (callerState.PlayerType == TypeStudent && ComputePlayerType(target) == TypeTeacher)
                    {
                        teacher = target;
                        student = caller;
                    }
                    else
                    {
                        caller.Save();
                        code = CodeNoAuthority;
                        continue;
                    }

                    MentorState tState = EnsureState(teacher);
                    MentorState sState = EnsureState(student);
                    tState.PlayerType = TypeTeacher;
                    sState.PlayerType = TypeStudent;

                    if (tState.TickPunishUntil > now)
                    {
                        caller.Save();
                        code = teacher.PlayerData.Id == caller.PlayerData.Id ? CodeCannotApplyStudentForTheMoment : CodeCannotAgreeStudentForTheMoment;
                        continue;
                    }
                    if (sState.TickPunishUntil > now)
                    {
                        caller.Save();
                        code = CodeCannotApplyMentorForTheMoment;
                        continue;
                    }
                    if (sState.TeacherId != 0)
                    {
                        caller.Save();
                        code = student.PlayerData.Id == caller.PlayerData.Id ? CodeAddMemberFullForStudent : CodeAddMemberFullForTeacher;
                        continue;
                    }
                    if (sState.HasGraduated || student.PlayerData.Level >= Cfg("GraduateLv"))
                    {
                        caller.Save();
                        code = CodeAckApplyStudentLevelError;
                        continue;
                    }
                    if (tState.Students.Any(s => s.PlayerId == student.PlayerData.Id && !s.IsGraduate))
                    {
                        caller.Save();
                        code = CodeIsYourStudentAlready;
                        continue;
                    }
                    if (CountActiveStudents(tState) >= Cfg("MaxStudentCount"))
                    {
                        caller.Save();
                        code = teacher.PlayerData.Id == caller.PlayerData.Id ? CodeAckApplyReachCapacity : CodeMentorStudentFull;
                        continue;
                    }
                    if (tState.MonthlyStudentCount >= Cfg("MonthlyStudentCount"))
                    {
                        caller.Save();
                        code = teacher.PlayerData.Id == caller.PlayerData.Id ? CodeMonthlyStudentCountTooManyForMentor : CodeMonthlyStudentCountTooMany;
                        continue;
                    }

                    // Establish mentorship
                    List<long> existingSchoolmates = tState.Students.Where(s => !s.IsGraduate).Select(s => s.PlayerId).ToList();
                    MentorStudentRecord studentRecord = new()
                    {
                        PlayerId = student.PlayerData.Id,
                        JoinTime = now,
                        ReachTime = 0,
                        IsGraduate = false,
                        SendGiftCount = 0
                    };
                    tState.Students.RemoveAll(s => s.PlayerId == student.PlayerData.Id);
                    tState.Students.Add(studentRecord);
                    tState.MonthlyStudentCount++;

                    sState.TeacherId = teacher.PlayerData.Id;
                    sState.JoinTime = now;
                    sState.ReachTime = 0;
                    sState.SendGiftCount = 0;
                    sState.ApplyList.Clear();

                    teacher.Save();
                    student.Save();

                    DeliverMailLocked(teacher, Cfg("AddMentorTeacherMailId"), rewardId: 0, $"mentor-add-teacher:{student.PlayerData.Id}:{now}", now);
                    DeliverMailLocked(student, Cfg("AddMentorStudentMailId"), rewardId: 0, $"mentor-add-student:{teacher.PlayerData.Id}:{now}", now);

                    MentorPlayerInfo studentInfo = BuildPlayerInfoLocked(student, studentRecord, session);
                    MentorPlayerInfo teacherInfo = BuildPlayerInfoLocked(teacher, studentRecord: null, session);

                    if (Server.Instance.SessionFromUID(teacher.PlayerData.Id) is { } teacherSession)
                    {
                        teacherSession.SendPush(new NotifyAddStudent { Student = studentInfo });
                        teacherSession.SendPush(new NotifyMentorStudentMonthlyCountUpdate { Count = tState.MonthlyStudentCount });
                    }
                    if (Server.Instance.SessionFromUID(student.PlayerData.Id) is { } studentSession)
                    {
                        List<MentorPlayerInfo> allStudents = BuildStudentsListLocked(teacher, session);
                        studentSession.SendPush(new NotifyAddTeacher
                        {
                            Teacher = teacherInfo,
                            Students = allStudents,
                            Message = tState.Message
                        });
                    }
                    foreach (long schoolmateId in existingSchoolmates)
                    {
                        if (Server.Instance.SessionFromUID(schoolmateId) is { } smSession)
                            smSession.SendPush(new NotifyAddStudent { Student = studentInfo });
                    }

                    code = 0;
                }
            }
            session.SendResponse(new OperationApplyMentorResponse { Code = code }, packet.Id);
        }

        [RequestPacketHandler("TickMentorRequest")]
        public static void TickMentorHandler(Session session, Packet.Request packet)
        {
            TickMentorRequest req = packet.Deserialize<TickMentorRequest>();
            int code = 0;
            lock (MentorLock)
            {
                ReconcileStateLocked(session, pushNotifications: true);
                Player caller = session.player;
                MentorState callerState = EnsureState(caller);
                long callerId = caller.PlayerData.Id;
                long now = NowUnix();

                if (req.TargetPlayerId == callerId)
                {
                    code = CodeCannotTickMyself;
                }
                else
                {
                    Player? target = LoadPlayer(req.TargetPlayerId, session);
                    if (target is null)
                    {
                        if (req.TargetPlayerId > 0 && req.TargetPlayerId <= uint.MaxValue
                            && (P2P.P2PBridge.IsKnownPeerUid((uint)req.TargetPlayerId) || P2P.P2PBridge.IsSyntheticPeerUid((uint)req.TargetPlayerId)))
                        {
                            bool removed = false;
                            if (callerState.PlayerType == TypeTeacher)
                                removed = callerState.Students.RemoveAll(s => s.PlayerId == req.TargetPlayerId && !s.IsGraduate) > 0;
                            else if (callerState.PlayerType == TypeStudent && callerState.TeacherId == req.TargetPlayerId)
                            {
                                callerState.TeacherId = 0;
                                removed = true;
                            }
                            if (!removed)
                            {
                                code = CodeStudentNotExist;
                            }
                            else
                            {
                                caller.Save();
                                session.SendPush(BuildNotifyMentorChangeDataLocked(caller, session));
                                P2P.P2PBridge.SendMentorDismiss((uint)req.TargetPlayerId);
                                code = 0;
                            }
                        }
                        else
                        {
                            code = CodeStudentDataError;
                        }
                    }
                    else
                    {
                        Player? teacher = null;
                        Player? student = null;
                        bool teacherInitiated = false;

                        if (callerState.PlayerType == TypeTeacher
                            && callerState.Students.Any(s => s.PlayerId == req.TargetPlayerId && !s.IsGraduate))
                        {
                            teacher = caller;
                            student = target;
                            teacherInitiated = true;
                        }
                        else if (callerState.PlayerType == TypeStudent && callerState.TeacherId == req.TargetPlayerId)
                        {
                            teacher = target;
                            student = caller;
                            teacherInitiated = false;
                        }

                        if (teacher is null || student is null)
                        {
                            code = CodeStudentNotExist;
                        }
                        else
                        {
                            MentorState tState = EnsureState(teacher);
                            MentorState sState = EnsureState(student);
                            MentorStudentRecord? rec = tState.Students.FirstOrDefault(s => s.PlayerId == student.PlayerData.Id && !s.IsGraduate);

                            long afkLimitSec = Cfg("JudgeFailPassTime") * 60L;
                            if (now - target.PlayerData.LastLoginTime <= afkLimitSec)
                                callerState.TickPunishUntil = now + Cfg("TickPunishTime") * 60L;

                            MentorPlayerInfo deletedStudentInfo = BuildPlayerInfoLocked(student, rec, session);
                            tState.Students.RemoveAll(s => s.PlayerId == student.PlayerData.Id && !s.IsGraduate);
                            List<long> remainingSchoolmates = tState.Students.Where(s => !s.IsGraduate).Select(s => s.PlayerId).ToList();

                            sState.TeacherId = 0;
                            sState.JoinTime = 0;
                            sState.ReachTime = 0;
                            sState.SendGiftCount = 0;

                            teacher.Save();
                            student.Save();

                            if (teacherInitiated)
                                DeliverMailLocked(student, Cfg("KickStudentMailId"), rewardId: 0, $"mentor-kick-student:{teacher.PlayerData.Id}:{now}", now);
                            else
                                DeliverMailLocked(teacher, Cfg("KickTeacherMailId"), rewardId: 0, $"mentor-kick-teacher:{student.PlayerData.Id}:{now}", now);

                            if (Server.Instance.SessionFromUID(student.PlayerData.Id) is { } studentSession)
                                studentSession.SendPush(new NotifyDoTickMentor());
                            if (Server.Instance.SessionFromUID(teacher.PlayerData.Id) is { } teacherSession)
                                teacherSession.SendPush(new NotifyDeleteStudent { Student = deletedStudentInfo });
                            foreach (long smId in remainingSchoolmates)
                            {
                                if (Server.Instance.SessionFromUID(smId) is { } smSession)
                                    smSession.SendPush(new NotifyDeleteStudent { Student = deletedStudentInfo });
                            }
                        }
                    }
                }
            }
            session.SendResponse(new TickMentorResponse { Code = code }, packet.Id);
        }

        [RequestPacketHandler("MentorGraduateRequest")]
        public static void MentorGraduateHandler(Session session, Packet.Request packet)
        {
            MentorGraduateResponse response = new();
            lock (MentorLock)
            {
                ReconcileStateLocked(session, pushNotifications: true);
                Player player = session.player;
                MentorState state = EnsureState(player);
                if (state.PlayerType != TypeStudent)
                {
                    response.Code = CodeCannotGraduateMyself;
                }
                else if (state.HasGraduated)
                {
                    response.Code = CodeStudentAlreadyGraduate;
                }
                else if (player.PlayerData.Level < Cfg("GraduateLv"))
                {
                    response.Code = CodeGraduateConditionNotMet;
                }
                else
                {
                    response.RewardGoodsList = GraduateStudentLocked(session, isAuto: false, pushNotifications: true);
                }
            }
            session.SendResponse(response, packet.Id);
        }

        [RequestPacketHandler("MentorGetChallengeRewardRequest")]
        public static void MentorGetChallengeRewardHandler(Session session, Packet.Request packet)
        {
            MentorGetChallengeRewardRequest req = packet.Deserialize<MentorGetChallengeRewardRequest>();
            MentorGetChallengeRewardResponse response = new();
            lock (MentorLock)
            {
                ReconcileStateLocked(session, pushNotifications: true);
                Player teacher = session.player;
                MentorState tState = EnsureState(teacher);
                long now = NowUnix();

                if (tState.PlayerType != TypeTeacher)
                {
                    response.Code = CodeNoAuthority;
                }
                else if (!ChallengeRewardsByTaskId.Value.TryGetValue(req.TaskId, out StudentChallengeRewardTable? rewardRow))
                {
                    response.Code = CodeGraduateTaskNotExist;
                }
                else
                {
                    MentorStudentRecord? studentRec = tState.Students.FirstOrDefault(s => s.PlayerId == req.StudentId);
                    if (studentRec is null)
                    {
                        response.Code = CodeStudentNotExist;
                    }
                    else if (!studentRec.IsGraduate)
                    {
                        response.Code = CodeGetRewardAfterStudentGraduate;
                    }
                    else if (studentRec.GraduateTime > 0 && now - studentRec.GraduateTime > Cfg("GraduateStudentRetainDay") * 86_400L)
                    {
                        response.Code = CodeMasterTaskExpire;
                    }
                    else
                    {
                        string claimKey = $"mentor-challenge:{req.StudentId}:{req.TaskId}";
                        if (studentRec.ClaimedChallengeTaskIds.Contains(req.TaskId) || tState.ClaimedStudentChallengeRewards.Contains(claimKey))
                        {
                            response.Code = CodeCannotGetGraduateTaskRewardTwice;
                        }
                        else
                        {
                            Player? student = LoadPlayer(req.StudentId, session);
                            if (student is null)
                            {
                                response.Code = CodeStudentNotExist;
                            }
                            else
                            {
                                (int _, int _, int taskState) = EvaluateMentorTaskForPlayer(student, req.TaskId);
                                if (taskState is not (3 or 4))
                                {
                                    response.Code = CodeGraduateTaskNotAchieved;
                                }
                                else
                                {
                                    List<RewardGoodsTable> goods = RewardHandler.GetRewardGoods(rewardRow.RewardId);
                                    RewardApplicationResult app = RewardHandler.ApplyRewardsOnceAndPersist([new RewardGrant(claimKey, goods)], session);
                                    studentRec.ClaimedChallengeTaskIds.Add(req.TaskId);
                                    tState.ClaimedStudentChallengeRewards.Add(claimKey);
                                    teacher.Save();
                                    app.SendPushes(session);
                                    response.RewardGoodsList = app.RewardGoods;
                                }
                            }
                        }
                    }
                }
            }
            session.SendResponse(response, packet.Id);
        }

        [RequestPacketHandler("MentorGetStageRewardRequest")]
        public static void MentorGetStageRewardHandler(Session session, Packet.Request packet)
        {
            MentorGetStageRewardRequest req = packet.Deserialize<MentorGetStageRewardRequest>();
            MentorGetStageRewardResponse response = new();
            lock (MentorLock)
            {
                ReconcileStateLocked(session, pushNotifications: true);
                Player teacher = session.player;
                MentorState state = EnsureState(teacher);
                if (state.PlayerType != TypeTeacher)
                {
                    response.Code = CodeNoAuthority;
                }
                else if (!StageRewardsByCount.Value.TryGetValue(req.Index, out MasterStageRewardTable? row))
                {
                    response.Code = CodeMasterStageNotExist;
                }
                else if (state.StageReward.Contains(req.Index))
                {
                    response.Code = CodeAlreadyGetStageReward;
                }
                else if (state.GraduateStudentCount < row.Count)
                {
                    response.Code = CodeMasterStageNotReachCondition;
                }
                else
                {
                    List<RewardGoodsTable> goods = RewardHandler.GetRewardGoods(row.RewardId);
                    RewardApplicationResult app = RewardHandler.ApplyRewardsOnceAndPersist(
                        [new RewardGrant($"mentor-stage:{row.Count}", goods)], session);
                    state.StageReward.Add(req.Index);
                    teacher.Save();
                    app.SendPushes(session);
                    response.RewardGoodsList = app.RewardGoods;
                }
            }
            session.SendResponse(response, packet.Id);
        }

        [RequestPacketHandler("MentorRefreshGraduateTaskRequest")]
        public static void MentorRefreshGraduateTaskHandler(Session session, Packet.Request packet)
        {
            MentorRefreshGraduateTaskResponse response = new();
            lock (MentorLock)
            {
                ReconcileStateLocked(session, pushNotifications: true);
                Player teacher = session.player;
                if (EnsureState(teacher).PlayerType != TypeTeacher)
                {
                    response.Code = CodeOnlyTeacherCanRefreshGraduateTask;
                }
                else
                {
                    response.Students = BuildStudentsListLocked(teacher, session);
                }
            }
            session.SendResponse(response, packet.Id);
        }

        [RequestPacketHandler("StudentGetTaskProgressRewardRequest")]
        public static void StudentGetTaskProgressRewardHandler(Session session, Packet.Request packet)
        {
            StudentGetTaskProgressRewardRequest req = packet.Deserialize<StudentGetTaskProgressRewardRequest>();
            StudentGetTaskProgressRewardResponse response = new();
            lock (MentorLock)
            {
                ReconcileStateLocked(session, pushNotifications: true);
                Player student = session.player;
                MentorState state = EnsureState(student);
                if (state.PlayerType != TypeStudent)
                {
                    response.Code = CodeNoAuthority;
                }
                else
                {
                    int effectiveLevel = state.WeeklyLevel > 0 ? state.WeeklyLevel : (int)student.PlayerData.Level;
                    int tierLevel = StudentWeeklyRewards.Value
                        .Where(r => r.Level <= effectiveLevel)
                        .Select(r => r.Level)
                        .DefaultIfEmpty(0)
                        .Max();
                    StudentWeeklyRewardTable? row = StudentWeeklyRewards.Value
                        .FirstOrDefault(r => r.Level == tierLevel && r.Count == req.Index);
                    if (row is null)
                    {
                        response.Code = CodeTaskNotExist;
                    }
                    else if (state.WeeklyTaskReward.Contains(req.Index))
                    {
                        response.Code = CodeTaskAlreadyReceived;
                    }
                    else if (state.WeeklyTaskCompleteCount < row.Count)
                    {
                        response.Code = CodeMasterStageNotReachCondition;
                    }
                    else
                    {
                        List<RewardGoodsTable> goods = RewardHandler.GetRewardGoods(row.RewardId);
                        RewardApplicationResult app = RewardHandler.ApplyRewardsOnceAndPersist(
                            [new RewardGrant($"mentor-student-weekly:{state.WeeklyResetKey}:{row.Count}", goods)], session);
                        state.WeeklyTaskReward.Add(req.Index);
                        student.Save();
                        app.SendPushes(session);
                        response.RewardGoodsList = app.RewardGoods;
                    }
                }
            }
            session.SendResponse(response, packet.Id);
        }

        [RequestPacketHandler("StudentReceiveDailyTaskRequest")]
        public static void StudentReceiveDailyTaskHandler(Session session, Packet.Request packet)
        {
            StudentReceiveDailyTaskRequest req = packet.Deserialize<StudentReceiveDailyTaskRequest>();
            int code = 0;
            lock (MentorLock)
            {
                ReconcileStateLocked(session, pushNotifications: true);
                Player student = session.player;
                MentorState state = EnsureState(student);
                if (state.PlayerType != TypeStudent || state.HasGraduated || student.PlayerData.Level >= Cfg("GraduateLv"))
                {
                    code = CodeNoAuthority;
                }
                else
                {
                    MentorTaskRecord? sysTask = state.SystemTask.FirstOrDefault(t => t.TaskId == req.TaskId);
                    if (sysTask is null)
                    {
                        code = CodeTaskNotExist;
                    }
                    else if (sysTask.Status != TaskStatusInit || state.WeeklyTask.Any(t => t.TaskId == req.TaskId))
                    {
                        code = CodeTaskAlreadyReceived;
                    }
                    else if (state.DailyReceivedTaskCount >= Cfg("GetTaskCount"))
                    {
                        code = CodeGetTaskCountTooMany;
                    }
                    else if (state.WeeklyTask.Count >= Cfg("CompleteTaskCount"))
                    {
                        code = CodeGetWeeklyTaskCountTooMany;
                    }
                    else
                    {
                        sysTask.Status = TaskStatusReceived;
                        state.DailyReceivedTaskCount++;
                        state.WeeklyTask.Add(new MentorTaskRecord
                        {
                            TaskId = req.TaskId,
                            Status = TaskStatusReceived,
                            RewardId = 0,
                            HasChange = sysTask.HasChange
                        });
                        student.Save();

                        List<MentorTask> wireSys = BuildMentorTaskList(student, state.SystemTask);
                        List<MentorTask> wireWeekly = BuildMentorTaskList(student, state.WeeklyTask);
                        session.SendPush(new NotifyStudentDailyTaskChange { SystemTask = wireSys });
                        session.SendPush(new NotifyStudentWeeklyTaskChange { WeeklyTask = wireWeekly });
                        if (state.TeacherId > 0 && Server.Instance.SessionFromUID(state.TeacherId) is { } teacherSession)
                        {
                            teacherSession.SendPush(new NotifyMentorStudentDailyTaskChange { StudentId = student.PlayerData.Id, SystemTask = wireSys });
                            teacherSession.SendPush(new NotifyMentorStudentWeeklyTaskChange { StudentId = student.PlayerData.Id, WeeklyTask = wireWeekly });
                        }
                    }
                }
            }
            session.SendResponse(new StudentReceiveDailyTaskResponse { Code = code }, packet.Id);
        }

        [RequestPacketHandler("StudentDeleteDailyTaskRequest")]
        public static void StudentDeleteDailyTaskHandler(Session session, Packet.Request packet)
        {
            StudentDeleteDailyTaskRequest req = packet.Deserialize<StudentDeleteDailyTaskRequest>();
            int code = 0;
            lock (MentorLock)
            {
                ReconcileStateLocked(session, pushNotifications: true);
                Player student = session.player;
                MentorState state = EnsureState(student);
                if (state.PlayerType != TypeStudent)
                {
                    code = CodeNoAuthority;
                }
                else
                {
                    MentorTaskRecord? weeklyTask = state.WeeklyTask.FirstOrDefault(t => t.TaskId == req.TaskId);
                    if (weeklyTask is null)
                    {
                        code = CodeTaskNotExist;
                    }
                    else if (weeklyTask.Status != TaskStatusReceived)
                    {
                        code = CodeTaskAlreadyCompleted;
                    }
                    else
                    {
                        state.WeeklyTask.Remove(weeklyTask);
                        MentorTaskRecord? sysTask = state.SystemTask.FirstOrDefault(t => t.TaskId == req.TaskId);
                        if (sysTask is not null && sysTask.Status == TaskStatusReceived)
                            sysTask.Status = TaskStatusInit;
                        student.Save();

                        List<MentorTask> wireSys = BuildMentorTaskList(student, state.SystemTask);
                        List<MentorTask> wireWeekly = BuildMentorTaskList(student, state.WeeklyTask);
                        session.SendPush(new NotifyStudentDailyTaskChange { SystemTask = wireSys });
                        session.SendPush(new NotifyStudentWeeklyTaskChange { WeeklyTask = wireWeekly });
                        if (state.TeacherId > 0 && Server.Instance.SessionFromUID(state.TeacherId) is { } teacherSession)
                        {
                            teacherSession.SendPush(new NotifyMentorStudentDailyTaskChange { StudentId = student.PlayerData.Id, SystemTask = wireSys });
                            teacherSession.SendPush(new NotifyMentorStudentWeeklyTaskChange { StudentId = student.PlayerData.Id, WeeklyTask = wireWeekly });
                        }
                    }
                }
            }
            session.SendResponse(new StudentDeleteDailyTaskResponse { Code = code }, packet.Id);
        }

        [RequestPacketHandler("MentorGetChangeDailyTaskRequest")]
        public static void MentorGetChangeDailyTaskHandler(Session session, Packet.Request packet)
        {
            MentorGetChangeDailyTaskRequest req = packet.Deserialize<MentorGetChangeDailyTaskRequest>();
            MentorGetChangeDailyTaskResponse response = new();
            lock (MentorLock)
            {
                ReconcileStateLocked(session, pushNotifications: true);
                Player teacher = session.player;
                MentorState tState = EnsureState(teacher);
                if (tState.PlayerType != TypeTeacher || !tState.Students.Any(s => s.PlayerId == req.StudentId && !s.IsGraduate))
                {
                    response.Code = CodeStudentNotExist;
                }
                else
                {
                    Player? student = LoadPlayer(req.StudentId, session);
                    if (student is null)
                    {
                        response.Code = CodeStudentNotExist;
                    }
                    else
                    {
                        MentorState sState = EnsureState(student);
                        HashSet<int> excluded = sState.SystemTask.Select(t => t.TaskId)
                            .Concat(sState.WeeklyTask.Select(t => t.TaskId))
                            .ToHashSet();
                        List<int> pool = WeeklyTasks.Value.Select(t => t.Id).Where(id => !excluded.Contains(id)).ToList();
                        int displayCount = Cfg("MentorChangeTaskDisplayCount");
                        List<int> candidates = pool.OrderBy(_ => Random.Shared.Next()).Take(Math.Min(displayCount, pool.Count)).ToList();
                        tState.ChangeTaskCache[req.StudentId] = candidates;
                        teacher.Save();
                        response.TaskIds = candidates;
                    }
                }
            }
            session.SendResponse(response, packet.Id);
        }

        [RequestPacketHandler("MentorChangeDailyTaskRequest")]
        public static void MentorChangeDailyTaskHandler(Session session, Packet.Request packet)
        {
            MentorChangeDailyTaskRequest req = packet.Deserialize<MentorChangeDailyTaskRequest>();
            int code = 0;
            lock (MentorLock)
            {
                ReconcileStateLocked(session, pushNotifications: true);
                Player teacher = session.player;
                MentorState tState = EnsureState(teacher);
                if (tState.PlayerType != TypeTeacher || !tState.Students.Any(s => s.PlayerId == req.StudentId && !s.IsGraduate))
                {
                    code = CodeStudentNotExist;
                }
                else if (tState.DailyChangeTaskCount >= Cfg("ChangeTaskCount"))
                {
                    code = CodeChangeTaskCountTooMany;
                }
                else if (!tState.ChangeTaskCache.TryGetValue(req.StudentId, out List<int>? cached) || !cached.Contains(req.NewTaskId))
                {
                    code = CodeTaskNotInCache;
                }
                else
                {
                    Player? student = LoadPlayer(req.StudentId, session);
                    if (student is null)
                    {
                        code = CodeStudentNotExist;
                    }
                    else
                    {
                        MentorState sState = EnsureState(student);
                        MentorTaskRecord? oldTask = sState.SystemTask.FirstOrDefault(t => t.TaskId == req.OldTaskId);
                        if (oldTask is null)
                        {
                            code = CodeTaskNotExist;
                        }
                        else if (oldTask.Status != TaskStatusInit)
                        {
                            code = CodeTaskAlreadyReceived;
                        }
                        else if (oldTask.HasChange)
                        {
                            code = CodeTaskAlreadyChange;
                        }
                        else
                        {
                            oldTask.TaskId = req.NewTaskId;
                            oldTask.HasChange = true;
                            tState.DailyChangeTaskCount++;
                            tState.ChangeTaskCache.Remove(req.StudentId);
                            student.Save();
                            teacher.Save();

                            List<MentorTask> wireSys = BuildMentorTaskList(student, sState.SystemTask);
                            session.SendPush(new NotifyMentorStudentDailyTaskChange { StudentId = student.PlayerData.Id, SystemTask = wireSys });
                            if (Server.Instance.SessionFromUID(student.PlayerData.Id) is { } studentSession)
                                studentSession.SendPush(new NotifyStudentDailyTaskChange { SystemTask = wireSys });
                        }
                    }
                }
            }
            session.SendResponse(new MentorChangeDailyTaskResponse { Code = code }, packet.Id);
        }

        [RequestPacketHandler("MentorGiveEquipRequest")]
        public static void MentorGiveEquipHandler(Session session, Packet.Request packet)
        {
            MentorGiveEquipRequest req = packet.Deserialize<MentorGiveEquipRequest>();
            int code = 0;
            lock (MentorLock)
            {
                ReconcileStateLocked(session, pushNotifications: true);
                Player teacher = session.player;
                MentorState tState = EnsureState(teacher);
                if (tState.PlayerType != TypeTeacher || !tState.Students.Any(s => s.PlayerId == req.StudentId))
                {
                    code = CodeStudentNotExist;
                }
                else
                {
                    Player? student = LoadPlayer(req.StudentId, session);
                    if (student is null)
                    {
                        code = CodeStudentNotExist;
                    }
                    else
                    {
                        MentorState sState = EnsureState(student);
                        MentorTaskRecord? task = sState.WeeklyTask.FirstOrDefault(t => t.TaskId == req.TaskId);
                        if (task is null)
                        {
                            code = CodeTaskNotExist;
                        }
                        else if (task.Status is not (TaskStatusCompleted or TaskStatusGetReward))
                        {
                            code = CodeTaskStatusWrong;
                        }
                        else
                        {
                            int activationItemId = Cfg("ActivationItemId");
                            Item? giftItem = session.inventory.Items.FirstOrDefault(i => i.Id == activationItemId);
                            if (giftItem is null || giftItem.Count < 1)
                            {
                                code = CodeGiftNotEnough;
                            }
                            else
                            {
                                Item updatedItem = session.inventory.Do(activationItemId, -1);
                                task.Status = TaskStatusGiveEquip;
                                task.RewardId = Cfg("ActivationRewardId");
                                session.inventory.Save();
                                student.Save();

                                session.SendPush(new NotifyItemDataList { ItemDataList = [updatedItem] });
                                List<MentorTask> wireWeekly = BuildMentorTaskList(student, sState.WeeklyTask);
                                session.SendPush(new NotifyMentorStudentWeeklyTaskChange { StudentId = student.PlayerData.Id, WeeklyTask = wireWeekly });
                                if (Server.Instance.SessionFromUID(student.PlayerData.Id) is { } studentSession)
                                    studentSession.SendPush(new NotifyStudentWeeklyTaskChange { WeeklyTask = wireWeekly });
                            }
                        }
                    }
                }
            }
            session.SendResponse(new MentorGiveEquipResponse { Code = code }, packet.Id);
        }

        [RequestPacketHandler("StudentReceiveEquipRequest")]
        public static void StudentReceiveEquipHandler(Session session, Packet.Request packet)
        {
            StudentReceiveEquipRequest req = packet.Deserialize<StudentReceiveEquipRequest>();
            StudentReceiveEquipResponse response = new();
            lock (MentorLock)
            {
                ReconcileStateLocked(session, pushNotifications: true);
                Player student = session.player;
                MentorState state = EnsureState(student);
                if (state.PlayerType != TypeStudent)
                {
                    response.Code = CodeNoAuthority;
                }
                else
                {
                    MentorTaskRecord? task = state.WeeklyTask.FirstOrDefault(t => t.TaskId == req.TaskId);
                    if (task is null)
                    {
                        response.Code = CodeTaskNotExist;
                    }
                    else if (task.Status != TaskStatusGiveEquip)
                    {
                        response.Code = CodeTaskStatusWrong;
                    }
                    else
                    {
                        int rewardId = task.RewardId > 0 ? task.RewardId : Cfg("ActivationRewardId");
                        List<RewardGoodsTable> goods = RewardHandler.GetRewardGoods(rewardId);
                        RewardApplicationResult app = RewardHandler.ApplyRewardsOnceAndPersist(
                            [new RewardGrant($"mentor-receive-equip:{state.WeeklyResetKey}:{task.TaskId}", goods)], session);
                        task.Status = TaskStatusReceiveEquip;
                        student.Save();
                        app.SendPushes(session);
                        response.RewardGoodsList = app.RewardGoods;

                        List<MentorTask> wireWeekly = BuildMentorTaskList(student, state.WeeklyTask);
                        session.SendPush(new NotifyStudentWeeklyTaskChange { WeeklyTask = wireWeekly });
                        if (state.TeacherId > 0 && Server.Instance.SessionFromUID(state.TeacherId) is { } teacherSession)
                            teacherSession.SendPush(new NotifyMentorStudentWeeklyTaskChange { StudentId = student.PlayerData.Id, WeeklyTask = wireWeekly });
                    }
                }
            }
            session.SendResponse(response, packet.Id);
        }

        [RequestPacketHandler("MentorGetWeeklyTaskRewardRequest")]
        public static void MentorGetWeeklyTaskRewardHandler(Session session, Packet.Request packet)
        {
            MentorGetWeeklyTaskRewardRequest req = packet.Deserialize<MentorGetWeeklyTaskRewardRequest>();
            MentorGetWeeklyTaskRewardResponse response = new();
            lock (MentorLock)
            {
                ReconcileStateLocked(session, pushNotifications: true);
                Player teacher = session.player;
                MentorState tState = EnsureState(teacher);
                if (tState.PlayerType != TypeTeacher || !tState.Students.Any(s => s.PlayerId == req.StudentId))
                {
                    response.Code = CodeStudentNotExist;
                }
                else if (!MasterWeeklyRewardsByTaskId.Value.TryGetValue(req.TaskId, out MasterWeeklyTaskRewardTable? rewardRow))
                {
                    response.Code = CodeTaskNotExist;
                }
                else
                {
                    Player? student = LoadPlayer(req.StudentId, session);
                    if (student is null)
                    {
                        response.Code = CodeStudentNotExist;
                    }
                    else
                    {
                        MentorState sState = EnsureState(student);
                        MentorTaskRecord? task = sState.WeeklyTask.FirstOrDefault(t => t.TaskId == req.TaskId);
                        if (task is null)
                        {
                            response.Code = CodeTaskNotExist;
                        }
                        else if (task.Status != TaskStatusCompleted)
                        {
                            response.Code = CodeTaskStatusWrong;
                        }
                        else
                        {
                            List<RewardGoodsTable> goods = RewardHandler.GetRewardGoods(rewardRow.RewardId);
                            RewardApplicationResult app = RewardHandler.ApplyRewardsOnceAndPersist(
                                [new RewardGrant($"mentor-master-weekly:{tState.WeeklyResetKey}:{req.StudentId}:{req.TaskId}", goods)], session);
                            task.Status = TaskStatusGetReward;
                            student.Save();
                            app.SendPushes(session);
                            response.RewardGoodsList = app.RewardGoods;

                            List<MentorTask> wireWeekly = BuildMentorTaskList(student, sState.WeeklyTask);
                            session.SendPush(new NotifyMentorStudentWeeklyTaskChange { StudentId = student.PlayerData.Id, WeeklyTask = wireWeekly });
                            if (Server.Instance.SessionFromUID(student.PlayerData.Id) is { } studentSession)
                                studentSession.SendPush(new NotifyStudentWeeklyTaskChange { WeeklyTask = wireWeekly });
                        }
                    }
                }
            }
            session.SendResponse(response, packet.Id);
        }

        [RequestPacketHandler("MentorGetNameListRequest")]
        public static void MentorGetNameListHandler(Session session, Packet.Request packet)
        {
            MentorNameList nameList = new();
            lock (MentorLock)
            {
                ReconcileStateLocked(session, pushNotifications: true);
                Player player = session.player;
                MentorState state = EnsureState(player);
                if (state.PlayerType == TypeStudent && state.TeacherId > 0)
                {
                    Player? teacher = LoadPlayer(state.TeacherId, session);
                    if (teacher is not null)
                    {
                        nameList.MyTeacher = ToNameNode(teacher, isGraduate: false);
                        foreach (MentorStudentRecord rec in EnsureState(teacher).Students.Where(s => s.PlayerId != player.PlayerData.Id))
                        {
                            Player? sm = LoadPlayer(rec.PlayerId, session);
                            if (sm is not null)
                                nameList.MySchoolmate.Add(ToNameNode(sm, rec.IsGraduate));
                        }
                    }
                }
                else if (state.PlayerType == TypeTeacher)
                {
                    foreach (MentorStudentRecord rec in state.Students)
                    {
                        Player? st = LoadPlayer(rec.PlayerId, session);
                        if (st is not null)
                            nameList.MyStudents.Add(ToNameNode(st, rec.IsGraduate));
                    }
                }
            }
            session.SendResponse(new MentorGetNameListResponse { Code = 0, StudentNameList = nameList }, packet.Id);
        }

        [RequestPacketHandler("MentorPublishMessageBoardRequest")]
        public static void MentorPublishMessageBoardHandler(Session session, Packet.Request packet)
        {
            MentorPublishMessageBoardRequest req = packet.Deserialize<MentorPublishMessageBoardRequest>();
            int code = 0;
            lock (MentorLock)
            {
                ReconcileStateLocked(session, pushNotifications: true);
                Player teacher = session.player;
                MentorState state = EnsureState(teacher);
                string text = req.Message ?? string.Empty;
                if (state.PlayerType != TypeTeacher)
                {
                    code = CodeNoAuthority;
                }
                else if (string.IsNullOrWhiteSpace(text))
                {
                    code = CodeMessageBoardIsNull;
                }
                else if (text.Length > Cfg("MessageBoardMaxLen"))
                {
                    code = CodeMessageBoardTooLong;
                }
                else
                {
                    MentorMessage message = new() { MessageText = text, PublishTime = NowUnix() };
                    state.Message = message;
                    teacher.Save();

                    NotifyMentorMemberMessageUpdate push = new() { Message = message };
                    session.SendPush(push);
                    foreach (MentorStudentRecord rec in state.Students.Where(s => !s.IsGraduate))
                    {
                        if (Server.Instance.SessionFromUID(rec.PlayerId) is { } studentSession)
                            studentSession.SendPush(push);
                    }
                }
            }
            session.SendResponse(new MentorPublishMessageBoardResponse { Code = code }, packet.Id);
        }

        [RequestPacketHandler("MentorStudentSendRewardRequest")]
        public static void MentorStudentSendRewardHandler(Session session, Packet.Request packet)
        {
            MentorStudentSendRewardRequest req = packet.Deserialize<MentorStudentSendRewardRequest>();
            int code = 0;
            lock (MentorLock)
            {
                ReconcileStateLocked(session, pushNotifications: true);
                Player student = session.player;
                MentorState sState = EnsureState(student);
                if (req.MentorId == student.PlayerData.Id)
                {
                    code = CodeCanNotSendToMyself;
                }
                else if (sState.PlayerType != TypeStudent || sState.TeacherId != req.MentorId)
                {
                    code = CodeMentorNotExist;
                }
                else if (student.PlayerData.Level < Cfg("GraduateLv"))
                {
                    code = CodeGraduateConditionNotMet;
                }
                else if (sState.SendGiftCount > 0)
                {
                    code = CodeAlreadySendGift;
                }
                else
                {
                    Player? teacher = LoadPlayer(req.MentorId, session);
                    if (teacher is null)
                    {
                        code = CodeMentorNotExist;
                    }
                    else
                    {
                        long now = NowUnix();
                        sState.SendGiftCount = 1;
                        MentorState tState = EnsureState(teacher);
                        MentorStudentRecord? rec = tState.Students.FirstOrDefault(s => s.PlayerId == student.PlayerData.Id);
                        if (rec is not null)
                            rec.SendGiftCount = 1;
                        student.Save();
                        teacher.Save();
                        DeliverMailLocked(teacher, Cfg("GiftMailId"), rewardId: 0, $"mentor-student-gift:{student.PlayerData.Id}:{now}", now);
                    }
                }
            }
            session.SendResponse(new MentorStudentSendRewardResponse { Code = code }, packet.Id);
        }

        // --- Internal Helpers ---

        private static List<RewardGoods> GraduateStudentLocked(Session session, bool isAuto, bool pushNotifications)
        {
            Player student = session.player;
            MentorState sState = EnsureState(student);
            long now = NowUnix();
            long teacherId = sState.TeacherId;

            int gradRewardId = Cfg("GraduateRewardId");
            List<RewardGoodsTable> gradGoods = RewardHandler.GetRewardGoods(gradRewardId);
            RewardApplicationResult app = RewardHandler.ApplyRewardsOnceAndPersist(
                [new RewardGrant($"mentor-graduate:{student.PlayerData.Id}", gradGoods)], session);
            app.SendPushes(session);

            // Mail unclaimed growth & challenge task rewards
            HashSet<int> claimed = student.MissionProgress.ClaimedTaskIds.ToHashSet();
            int gradMailId = Cfg("GraduateMailId");
            int gradTaskMailId = Cfg("GraduateTaskMailId");
            foreach (TaskTable growTask in GrowTasks.Value)
            {
                if (!claimed.Contains(growTask.Id) && growTask.RewardId is > 0)
                {
                    student.MissionProgress.ClaimedTaskIds.Add(growTask.Id);
                    DeliverMailLocked(student, gradMailId, growTask.RewardId.Value, $"mentor-grad-grow:{growTask.Id}", now);
                }
            }
            foreach (TaskTable challTask in GraduateTasks.Value)
            {
                if (!claimed.Contains(challTask.Id) && challTask.RewardId is > 0)
                {
                    (int _, int _, int st) = EvaluateMentorTaskForPlayer(student, challTask.Id);
                    if (st == 3)
                    {
                        student.MissionProgress.ClaimedTaskIds.Add(challTask.Id);
                        DeliverMailLocked(student, gradTaskMailId, challTask.RewardId.Value, $"mentor-grad-chall:{challTask.Id}", now);
                    }
                }
            }

            sState.HasGraduated = true;
            sState.PlayerType = TypeTeacher;
            sState.TeacherId = 0;
            sState.ReachTime = now;
            sState.SystemTask.Clear();
            sState.WeeklyTask.Clear();
            sState.ApplyList.Clear();
            student.Save();

            if (teacherId > 0)
            {
                Player? teacher = LoadPlayer(teacherId, session);
                if (teacher is not null)
                {
                    MentorState tState = EnsureState(teacher);
                    MentorStudentRecord? rec = tState.Students.FirstOrDefault(s => s.PlayerId == student.PlayerData.Id);
                    if (rec is not null)
                    {
                        rec.IsGraduate = true;
                        rec.GraduateTime = now;
                        rec.ReachTime = now;
                    }
                    tState.GraduateStudentCount++;
                    teacher.Save();

                    MentorPlayerInfo gradInfo = BuildPlayerInfoLocked(student, rec, session);
                    NotifyStudentGraduate gradPush = new() { Student = gradInfo };
                    if (Server.Instance.SessionFromUID(teacherId) is { } teacherSession)
                        teacherSession.SendPush(gradPush);
                    foreach (MentorStudentRecord sm in tState.Students.Where(s => !s.IsGraduate && s.PlayerId != student.PlayerData.Id))
                    {
                        if (Server.Instance.SessionFromUID(sm.PlayerId) is { } smSession)
                            smSession.SendPush(gradPush);
                    }
                }
            }

            if (pushNotifications && !isAuto)
                session.SendPush(BuildNotifyMentorChangeDataLocked(student, session));

            return app.RewardGoods;
        }

        private static int CountActiveStudents(MentorState state) => state.Students.Count(s => !s.IsGraduate);

        private static NotifyMentorData BuildNotifyMentorDataLocked(Player player, Session? session)
        {
            MentorState state = EnsureState(player);
            (MentorPlayerInfo teacherInfo, List<MentorPlayerInfo> students, MentorMessage? message) = BuildHierarchyLocked(player, session);
            return new NotifyMentorData
            {
                PlayerType = state.PlayerType,
                Teacher = teacherInfo,
                Students = students,
                ApplyList = state.ApplyList.Select(a => new MentorApply { ApplyId = a.ApplyId, CreateTime = a.CreateTime }).ToList(),
                GraduateStudentCount = state.GraduateStudentCount,
                StageReward = state.StageReward.ToList(),
                WeeklyTaskReward = state.WeeklyTaskReward.ToList(),
                WeeklyTaskCompleteCount = state.WeeklyTaskCompleteCount,
                Tag = state.Tag.ToList(),
                OnlineTag = state.OnlineTag.ToList(),
                Announcement = state.Announcement,
                DailyChangeTaskCount = state.DailyChangeTaskCount,
                WeeklyLevel = state.WeeklyLevel,
                MonthlyStudentCount = state.MonthlyStudentCount,
                Message = message,
                WeeklyActivation = state.WeeklyActivation
            };
        }

        private static NotifyMentorChangeData BuildNotifyMentorChangeDataLocked(Player player, Session? session)
        {
            NotifyMentorData data = BuildNotifyMentorDataLocked(player, session);
            return new NotifyMentorChangeData
            {
                PlayerType = data.PlayerType,
                Teacher = data.Teacher,
                Students = data.Students,
                ApplyList = data.ApplyList,
                GraduateStudentCount = data.GraduateStudentCount,
                StageReward = data.StageReward,
                WeeklyTaskReward = data.WeeklyTaskReward,
                WeeklyTaskCompleteCount = data.WeeklyTaskCompleteCount,
                Tag = data.Tag,
                OnlineTag = data.OnlineTag,
                Announcement = data.Announcement,
                DailyChangeTaskCount = data.DailyChangeTaskCount,
                WeeklyLevel = data.WeeklyLevel,
                MonthlyStudentCount = data.MonthlyStudentCount,
                Message = data.Message,
                WeeklyActivation = data.WeeklyActivation
            };
        }

        private static (MentorPlayerInfo Teacher, List<MentorPlayerInfo> Students, MentorMessage? Message) BuildHierarchyLocked(Player player, Session? session)
        {
            MentorState state = EnsureState(player);
            if (state.PlayerType == TypeTeacher)
            {
                return (BuildPlayerInfoLocked(player, studentRecord: null, session), BuildStudentsListLocked(player, session), state.Message);
            }
            if (state.PlayerType == TypeStudent)
            {
                if (state.TeacherId > 0)
                {
                    Player? teacher = LoadPlayer(state.TeacherId, session);
                    if (teacher is not null)
                    {
                        MentorState tState = EnsureState(teacher);
                        return (
                            BuildPlayerInfoLocked(teacher, studentRecord: null, session),
                            BuildStudentsListLocked(teacher, session),
                            tState.Message
                        );
                    }
                    if (state.TeacherId <= uint.MaxValue && P2P.P2PBridge.TryGetPeerRecord((uint)state.TeacherId, out P2P.P2PPeerRecord? remoteTeacher))
                    {
                        return (
                            BuildRemoteMentorPlayerInfo(remoteTeacher, studentRecord: null),
                            [BuildPlayerInfoLocked(player, studentRecord: null, session)],
                            state.Message
                        );
                    }
                }
                // Solo student: include self in Students so client reads self SystemTask / WeeklyTask
                return (new MentorPlayerInfo(), [BuildPlayerInfoLocked(player, studentRecord: null, session)], state.Message);
            }
            return (new MentorPlayerInfo(), [], null);
        }

        private static List<MentorPlayerInfo> BuildStudentsListLocked(Player teacher, Session? session)
        {
            MentorState tState = EnsureState(teacher);
            List<MentorPlayerInfo> result = [];
            foreach (MentorStudentRecord rec in tState.Students)
            {
                Player? student = LoadPlayer(rec.PlayerId, session);
                if (student is not null)
                    result.Add(BuildPlayerInfoLocked(student, rec, session));
                else if (rec.PlayerId > 0 && rec.PlayerId <= uint.MaxValue && P2P.P2PBridge.TryGetPeerRecord((uint)rec.PlayerId, out P2P.P2PPeerRecord? remoteStudent))
                    result.Add(BuildRemoteMentorPlayerInfo(remoteStudent, rec));
            }
            return result;
        }

        private static NotifyTeacherDailyReset BuildTeacherDailyResetLocked(Player teacher, Session? session)
        {
            MentorState tState = EnsureState(teacher);
            List<MentorStudentDailyResetEntry> entries = [];
            foreach (MentorStudentRecord rec in tState.Students.Where(s => !s.IsGraduate))
            {
                Player? student = LoadPlayer(rec.PlayerId, session);
                if (student is not null)
                {
                    entries.Add(new MentorStudentDailyResetEntry
                    {
                        StudentId = student.PlayerData.Id,
                        MentorTask = BuildMentorTaskList(student, EnsureState(student).SystemTask)
                    });
                }
            }
            return new NotifyTeacherDailyReset { StudentMentorTasks = entries };
        }

        private static MentorPlayerInfo BuildPlayerInfoLocked(Player player, MentorStudentRecord? studentRecord, Session? session)
        {
            MentorState state = EnsureState(player);
            List<MentorTask> challengeTasks = GraduateTasks.Value.Select(t =>
            {
                (int condId, int val, int taskState) = EvaluateMentorTaskForPlayer(player, t.Id);
                bool claimedByTeacher = studentRecord?.ClaimedChallengeTaskIds.Contains(t.Id) ?? false;
                return new MentorTask
                {
                    TaskId = t.Id,
                    State = taskState,
                    Schedule = [new MentorTaskSchedule { Id = condId, Value = val }],
                    Status = claimedByTeacher ? TaskStatusGetReward : (taskState is 3 or 4 ? TaskStatusCompleted : TaskStatusInit),
                    RewardId = ChallengeRewardsByTaskId.Value.TryGetValue(t.Id, out StudentChallengeRewardTable? cr) ? cr.RewardId : 0
                };
            }).ToList();

            return new MentorPlayerInfo
            {
                PlayerId = player.PlayerData.Id,
                PlayerName = player.PlayerData.Name ?? string.Empty,
                Level = (int)player.PlayerData.Level,
                HeadPortraitId = (int)player.PlayerData.CurrHeadPortraitId,
                HeadFrameId = (int)player.PlayerData.CurrHeadFrameId,
                IsGraduate = studentRecord?.IsGraduate ?? state.HasGraduated,
                Tag = state.Tag.ToList(),
                OnlineTag = state.OnlineTag.ToList(),
                Announcement = state.Announcement,
                StudentCount = CountActiveStudents(state),
                StudentTask = challengeTasks,
                IsOnline = IsOnline(player.PlayerData.Id),
                SystemTask = BuildMentorTaskList(player, state.SystemTask),
                WeeklyTask = BuildMentorTaskList(player, state.WeeklyTask),
                KizunaAmount = 0,
                JoinTime = studentRecord?.JoinTime ?? state.JoinTime,
                ReachTime = studentRecord?.ReachTime ?? state.ReachTime,
                LastLoginTime = player.PlayerData.LastLoginTime,
                SendGiftCount = studentRecord?.SendGiftCount ?? state.SendGiftCount
            };
        }

        private static List<MentorTask> BuildMentorTaskList(Player player, List<MentorTaskRecord> records)
        {
            List<MentorTask> list = new(records.Count);
            foreach (MentorTaskRecord rec in records)
            {
                (int condId, int val, int taskState) = EvaluateMentorTaskForPlayer(player, rec.TaskId);
                list.Add(new MentorTask
                {
                    TaskId = rec.TaskId,
                    State = taskState,
                    Schedule = [new MentorTaskSchedule { Id = condId, Value = val }],
                    Status = rec.Status,
                    RewardId = rec.RewardId,
                    HasChange = rec.HasChange
                });
            }
            return list;
        }

        internal static (int ConditionId, int Value, int State) EvaluateMentorTaskForPlayer(Player player, int taskId)
        {
            if (!MentorTasksById.Value.TryGetValue(taskId, out TaskTable? task))
                return (taskId, 0, 1);

            int target = Math.Max(1, task.Result ?? 1);
            int condId = task.Condition;
            bool claimed = player.MissionProgress.ClaimedTaskIds.Contains(taskId);
            int value = player.MissionProgress.ConditionCounters.GetValueOrDefault(condId);

            // Snapshot level condition (10101) directly from player level
            IReadOnlyDictionary<int, ConditionTable> conditions =
                TableReaderV2.GetOrBuildIndex<ConditionTable, int>("Id", static c => c.Id);
            if (conditions.TryGetValue(condId, out ConditionTable? cond) && cond.Type == 10101)
                value = Math.Max(value, (int)player.PlayerData.Level);

            value = Math.Min(value, target);
            // XTaskManager.TaskState: 1=Active, 3=Achieved, 4=Finish.
            int state = claimed ? 4 : (value >= target ? 3 : 1);
            return (condId > 0 ? condId : taskId, value, state);
        }

        private static MentorNameNode ToNameNode(Player player, bool isGraduate) => new()
        {
            PlayerId = player.PlayerData.Id,
            PlayerName = player.PlayerData.Name ?? string.Empty,
            HeadPortraitId = (int)player.PlayerData.CurrHeadPortraitId,
            HeadFrameId = (int)player.PlayerData.CurrHeadFrameId,
            IsGraduate = isGraduate
        };

        private static List<long> GetRelatedMemberIdsLocked(Player player)
        {
            MentorState state = EnsureState(player);
            HashSet<long> ids = [];
            if (state.PlayerType == TypeTeacher)
            {
                foreach (MentorStudentRecord rec in state.Students)
                    ids.Add(rec.PlayerId);
            }
            else if (state.PlayerType == TypeStudent && state.TeacherId > 0)
            {
                ids.Add(state.TeacherId);
                Player? teacher = LoadPlayer(state.TeacherId);
                if (teacher is not null)
                {
                    foreach (MentorStudentRecord rec in EnsureState(teacher).Students)
                        if (rec.PlayerId != player.PlayerData.Id)
                            ids.Add(rec.PlayerId);
                }
            }
            return ids.ToList();
        }

        private static List<long> GetMentorChatMemberIdsLocked(Player player)
        {
            List<long> ids = GetRelatedMemberIdsLocked(player);
            ids.Insert(0, player.PlayerData.Id);
            return ids.Distinct().ToList();
        }

        private static void BroadcastOnlineStatusLocked(Player player, bool online)
        {
            NotifyMemberOnlineStatusChange push = new()
            {
                MemberId = player.PlayerData.Id,
                Online = online,
                LastLoginTime = player.PlayerData.LastLoginTime
            };
            foreach (long peerId in GetRelatedMemberIdsLocked(player))
            {
                if (Server.Instance.SessionFromUID(peerId) is { } peerSession)
                    peerSession.SendPush(push);
            }
        }

        private static MentorChatMessage ToMentorChatMessage(NotifyChatMessage msg) => new()
        {
            MessageId = msg.MessageId,
            ChannelType = (int)msg.ChannelType,
            MsgType = (int)msg.MsgType,
            SenderId = msg.SenderId,
            TargetId = msg.TargetId,
            Icon = msg.Icon,
            HeadFrameId = msg.HeadFrameId,
            CreateTime = msg.CreateTime,
            NickName = msg.NickName ?? string.Empty,
            NameplateId = msg.NameplateId,
            Content = msg.Content,
            CustomContent = msg.CustomContent,
            GiftId = msg.GiftId,
            GiftCount = msg.GiftCount,
            GiftStatus = (int)msg.GiftStatus,
            CurrMedalId = msg.CurrMedalId,
            GuildRankLevel = msg.GuildRankLevel,
            GuildName = msg.GuildName ?? string.Empty,
            MentorType = msg.MentorType,
            CollectWordId = msg.CollectWordId,
            ChatBoardId = msg.ChatBoardId
        };

        private static void DeliverMailLocked(Player recipient, int mailTemplateId, int rewardId, string uniqueKey, long now)
        {
            if (recipient.Mails.Any(m => m.Id == uniqueKey))
                return;

            List<PlayerMailRewardGoods>? mailRewards = null;
            if (rewardId > 0)
            {
                List<RewardGoodsTable> tableGoods = RewardHandler.GetRewardGoods(rewardId);
                if (tableGoods.Count > 0)
                {
                    mailRewards = [];
                    foreach (RewardGoodsTable g in tableGoods)
                    {
                        RewardType? type = RewardHandler.GetRewardType(g);
                        if (type is null)
                            continue;
                        mailRewards.Add(new PlayerMailRewardGoods
                        {
                            Id = g.Id,
                            RewardType = (int)type,
                            TemplateId = (uint)g.TemplateId,
                            Count = g.Count
                        });
                    }
                }
            }

            PlayerMail mail = new()
            {
                Id = uniqueKey,
                GroupId = mailTemplateId,
                Status = 0,
                SendName = "F.O.S. Command College",
                Title = $"Mentorship Notice ({mailTemplateId})",
                Content = string.Empty,
                CreateTime = now,
                SendTime = now,
                ExpireTime = now + 30L * 86_400L,
                RewardGoodsList = mailRewards is { Count: > 0 } ? mailRewards : null
            };
            recipient.Mails.Add(mail);
            recipient.Save();

            if (Server.Instance.SessionFromUID(recipient.PlayerData.Id) is { } recipientSession)
            {
                recipientSession.SendPush(new NotifyMails
                {
                    NewMailList = [MailModule.ToNotify(mail)]
                });
            }
        }

        private static MentorPlayerInfo BuildRemoteMentorPlayerInfo(P2P.P2PPeerRecord peer, MentorStudentRecord? studentRecord)
        {
            P2P.P2PPeerProfile? prof = peer.Profile;
            return new MentorPlayerInfo
            {
                PlayerId = peer.Uid,
                PlayerName = P2P.P2PBridge.DisplayName(peer.PeerId, prof),
                Level = Math.Max(1, prof?.Level ?? 1),
                HeadPortraitId = (int)(prof?.HeadPortraitId > 0 ? prof.HeadPortraitId : P2P.P2PBridge.DefaultHeadPortraitId),
                HeadFrameId = (int)(prof?.HeadFrameId > 0 ? prof.HeadFrameId : (uint)P2P.P2PBridge.DefaultHeadFrameId),
                IsGraduate = studentRecord?.IsGraduate ?? false,
                IsOnline = peer.Online,
                LastLoginTime = peer.UpdatedAt,
                ReachTime = studentRecord?.ReachTime ?? 0,
                Announcement = prof?.Sign ?? string.Empty
            };
        }

        // What a peer sends changes and saves the same player that a request may be working on, so it waits its turn.
        private static void ForEachPlayerLocked(Action<Session, Player> action)
        {
            foreach (Session session in Server.Instance.Sessions.Values)
                session.TryExecuteLocked(() =>
                {
                    lock (MentorLock)
                        action(session, session.player);
                });
        }

        internal static void OnP2PMentorApply(uint fromUid, bool isTeacherApplying)
        {
            long now = NowUnix();
            long applyTimeoutSec = Cfg("ApplyTimeout") * 60L;
            ForEachPlayerLocked((session, p) =>
            {
                MentorState state = EnsureState(p);
                if (p.Social.Blocked.ContainsKey(fromUid)) return;
                bool taken = isTeacherApplying
                    ? state.TeacherId == fromUid
                    : state.Students.Any(s => s.PlayerId == fromUid && !s.IsGraduate);
                if (taken)
                {
                    // Accepted before, but they never heard of it: they were offline or have started again since.
                    P2P.P2PBridge.SendMentorAccept(fromUid, isTeacherAccepting: !isTeacherApplying);
                    return;
                }
                int playerType = ComputePlayerType(p);
                bool compatible = isTeacherApplying ? playerType == TypeStudent : playerType == TypeTeacher;
                if (!compatible) return;
                if (playerType == TypeStudent && state.TeacherId != 0) return;
                if (playerType == TypeTeacher && (CountActiveStudents(state) >= Cfg("MaxStudentCount") || state.MonthlyStudentCount >= Cfg("MonthlyStudentCount"))) return;
                if (state.RejectedApplyCooldowns.TryGetValue(fromUid, out long cdUntil) && cdUntil > now) return;
                List<MentorApply> original = state.ApplyList;
                List<MentorApply> applications = original.Where(a => now - a.CreateTime <= applyTimeoutSec).ToList();
                if (applications.Any(a => a.ApplyId == fromUid) || applications.Count >= Cfg("MaxApplyCount")) return;
                applications.Add(new MentorApply { ApplyId = fromUid, CreateTime = now });
                state.ApplyList = applications;
                try { p.SaveChecked(); }
                catch { state.ApplyList = original; throw; }
                session.SendPush(new NotifyAddMentorApply { ApplyId = fromUid, CreateTime = now });
                session.SendPush(BuildNotifyMentorChangeDataLocked(p, session));
            });
        }

        internal static void OnP2PMentorAccepted(uint fromUid, bool isTeacherAccepting)
        {
            long now = NowUnix();
            ForEachPlayerLocked((session, p) =>
            {
                long playerId = p.PlayerData.Id;
                if (!P2P.P2PBridge.HasOutboundMentorApply(playerId, fromUid)) return;
                MentorState state = EnsureState(p);
                bool becomesStudent = isTeacherAccepting && state.PlayerType == TypeStudent && state.TeacherId == 0;
                bool becomesTeacher = !isTeacherAccepting && state.PlayerType == TypeTeacher && CountActiveStudents(state) < Cfg("MaxStudentCount");
                if (p.Social.Blocked.ContainsKey(fromUid) || (!becomesStudent && !becomesTeacher))
                {
                    P2P.P2PBridge.ConsumeOutboundMentorApply(playerId, fromUid);
                    return;
                }

                long teacherId = state.TeacherId;
                int monthlyCount = state.MonthlyStudentCount;
                List<MentorApply> applications = state.ApplyList;
                MentorStudentRecord? student = null;
                if (becomesStudent) state.TeacherId = fromUid;
                else if (state.Students.All(s => s.PlayerId != fromUid))
                {
                    student = new MentorStudentRecord { PlayerId = fromUid, ReachTime = now };
                    state.Students.Add(student);
                    state.MonthlyStudentCount++;
                }
                state.ApplyList = applications.Where(a => a.ApplyId != fromUid).ToList();
                try { p.SaveChecked(); }
                catch
                {
                    if (student is not null) state.Students.Remove(student);
                    state.TeacherId = teacherId;
                    state.MonthlyStudentCount = monthlyCount;
                    state.ApplyList = applications;
                    throw;
                }
                P2P.P2PBridge.ConsumeOutboundMentorApply(playerId, fromUid);
                session.SendPush(BuildNotifyMentorChangeDataLocked(p, session));
            });
        }

        internal static void OnP2PMentorRefused(uint fromUid)
        {
            ForEachPlayerLocked((session, p) =>
            {
                if (P2P.P2PBridge.ConsumeOutboundMentorApply(p.PlayerData.Id, fromUid))
                    session.SendPush(BuildNotifyMentorChangeDataLocked(p, session));
            });
        }

        internal static void OnP2PMentorDismissed(uint fromUid)
        {
            ForEachPlayerLocked((session, p) =>
            {
                MentorState state = EnsureState(p);
                long teacherId = state.TeacherId;
                List<MentorStudentRecord> students = state.Students;
                if (state.PlayerType == TypeStudent && state.TeacherId == fromUid)
                    state.TeacherId = 0;
                else if (state.PlayerType == TypeTeacher && students.Any(s => s.PlayerId == fromUid && !s.IsGraduate))
                    state.Students = students.Where(s => s.PlayerId != fromUid || s.IsGraduate).ToList();
                else return;

                try { p.SaveChecked(); }
                catch
                {
                    state.TeacherId = teacherId;
                    state.Students = students;
                    throw;
                }
                session.SendPush(BuildNotifyMentorChangeDataLocked(p, session));
            });
        }

        internal static void OnP2PMentorChat(uint fromUid, NotifyChatMessage message)
        {
            int maxCount = Cfg("MentorChatMaxCount");
            MentorChatMessage record = ToMentorChatMessage(message);
            ForEachPlayerLocked((session, p) =>
            {
                MentorState state = EnsureState(p);
                bool related = state.TeacherId == fromUid || state.Students.Any(s => s.PlayerId == fromUid && !s.IsGraduate);
                if (!related) return;
                List<MentorChatMessage> history = state.MentorChatHistory;
                state.MentorChatHistory = history.Append(record).TakeLast(maxCount).ToList();
                try { p.SaveChecked(); }
                catch { state.MentorChatHistory = history; throw; }
                session.SendPush(message);
            });
        }
    }
}
