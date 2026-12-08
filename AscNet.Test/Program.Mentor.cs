using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer;
using AscNet.GameServer.Game;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.mentorship;
using AscNet.Table.V2.share.reward;
using AscNet.Table.V2.share.task;
using MessagePack;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using System.Reflection;

namespace AscNet.Test;

internal partial class Program
{
    public static void ValidateMentorCompatibility()
    {
        PacketFactory.LoadPacketHandlers();

        using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForBiancaCompatibility(
            out RecordingMongoCollectionProxy<Player> playerSaves,
            out _,
            out _,
            out _);

        IMongoCollection<Guild> originalGuildCollection = Guild.collection;
        IMongoCollection<Guild> emptyGuildCollection = DispatchProxy.Create<IMongoCollection<Guild>, RecordingMongoCollectionProxy<Guild>>();
        ((RecordingMongoCollectionProxy<Guild>)(object)emptyGuildCollection).FindResults = [];
        Guild.collection = emptyGuildCollection;

        List<LoopbackSessionHarness> harnesses = [];
        try
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Dictionary<int, TaskTable> tasksById = TableReaderV2.Parse<TaskTable>().ToDictionary(t => t.Id);
            HashSet<int> weeklyTaskIds = tasksById.Values.Where(t => t.Type == MentorModule.TaskTypeWeekly).Select(t => t.Id).ToHashSet();

            LoopbackSessionHarness CreateAccount(long uid, string name, uint level)
            {
                Player player = CreateDrawCompatibilityPlayer(uid);
                player.PlayerData.Name = name;
                player.PlayerData.Level = level;
                player.PlayerData.LastLoginTime = now;
                player.PlayerData.AppearanceSettingInfo = new();
                Character character = CreateDrawCompatibilityCharacter(uid);
                AscNet.Common.Database.Inventory inventory = CreateDrawCompatibilityInventory(uid, []);
                LoopbackSessionHarness harness = new(character, player, inventory, $"mentor-test-{uid}", startClientLoop: false);
                harness.Session.stage = CreateLoginAccountCompatibilityStage(uid);
                _ = TaskModule.BuildLoginTasks(harness.Session);
                Server.Instance.Sessions.TryAdd(harness.Session.id, harness.Session);
                harnesses.Add(harness);
                return harness;
            }

            const long lowId = 99_700;
            const long teacherId = 99_701;
            const long studentId = 99_702;
            const long student2Id = 99_703;

            LoopbackSessionHarness lowH = CreateAccount(lowId, "MentorLow", 10);
            LoopbackSessionHarness teacherH = CreateAccount(teacherId, "MentorTeacher", 85);
            LoopbackSessionHarness studentH = CreateAccount(studentId, "MentorStudentA", 35);
            LoopbackSessionHarness student2H = CreateAccount(student2Id, "MentorStudentB", 65);

            Player low = lowH.Session.player;
            Player teacher = teacherH.Session.player;
            Player student = studentH.Session.player;
            Player student2 = student2H.Session.player;
            playerSaves.FindResults = [low, teacher, student, student2];

            int packetId = 70_000;

            T Call<T>(LoopbackSessionHarness harness, string requestName, object? request, out List<Packet.Push> selfPushes)
            {
                int id = ++packetId;
                selfPushes = [];
                InvokeRegisteredRequestHandler(requestName, harness.Session, id, request);
                while (true)
                {
                    Packet packet = harness.ReadPacket(requestName);
                    if (packet.Type == Packet.ContentType.Push)
                    {
                        selfPushes.Add(MessagePackSerializer.Deserialize<Packet.Push>(packet.Content));
                        continue;
                    }
                    Packet.Response wire = MessagePackSerializer.Deserialize<Packet.Response>(packet.Content);
                    AssertEqual(id, wire.Id, $"{requestName} response id");
                    AssertEqual(requestName.Replace("Request", "Response"), wire.Name, $"{requestName} response name");
                    return MessagePackSerializer.Deserialize<T>(wire.Content);
                }
            }

            List<Packet.Push> DrainPushes(LoopbackSessionHarness harness, int waitForAtLeast = 1)
            {
                List<Packet.Push> result = [];
                int waitedMs = 0;
                while (true)
                {
                    while (harness.TryReadAvailablePacket("mentor drain", out Packet packet))
                    {
                        AssertEqual(Packet.ContentType.Push, packet.Type, "drained packet must be push");
                        result.Add(MessagePackSerializer.Deserialize<Packet.Push>(packet.Content));
                    }
                    if (result.Count >= waitForAtLeast || waitedMs >= 200)
                        break;
                    Thread.Sleep(5);
                    waitedMs += 5;
                }
                // Brief settle for back-to-back pushes in the same handler call.
                if (result.Count > 0)
                {
                    Thread.Sleep(10);
                    while (harness.TryReadAvailablePacket("mentor drain tail", out Packet packet))
                    {
                        AssertEqual(Packet.ContentType.Push, packet.Type, "drained tail packet must be push");
                        result.Add(MessagePackSerializer.Deserialize<Packet.Push>(packet.Content));
                    }
                }
                return result;
            }

            T RequirePush<T>(List<Packet.Push> pushes, string name, string label)
            {
                Packet.Push? match = pushes.LastOrDefault(p => p.Name == name);
                AssertEqual(true, match is not null, $"{label}: expected push {name}");
                return MessagePackSerializer.Deserialize<T>(match!.Content);
            }

            // ================================================================
            // 1. Identity & Startup Pushes
            // ================================================================
            MentorModule.SendLoginPushes(lowH.Session);
            List<Packet.Push> lowLoginPushes = DrainPushes(lowH);
            NotifyMentorData lowData = RequirePush<NotifyMentorData>(lowLoginPushes, nameof(NotifyMentorData), "low login");
            AssertEqual(MentorModule.TypeNone, lowData.PlayerType, "Lv 10 PlayerType = None");
            AssertEqual(0, lowData.Students.Count, "Lv 10 has no SystemTask/Students");
            AssertEqual(0, low.Mentor!.SystemTask.Count, "Lv 10 SystemTask empty");
            NotifyMentorChat lowChat = RequirePush<NotifyMentorChat>(lowLoginPushes, nameof(NotifyMentorChat), "low login chat");
            AssertEqual(0, lowChat.ChatMessages.Count, "Lv 10 chat history empty");

            MentorModule.SendLoginPushes(studentH.Session);
            List<Packet.Push> studentLoginPushes = DrainPushes(studentH);
            NotifyMentorData studentData = RequirePush<NotifyMentorData>(studentLoginPushes, nameof(NotifyMentorData), "student login");
            AssertEqual(MentorModule.TypeStudent, studentData.PlayerType, "Lv 35 PlayerType = Student");
            AssertEqual(35, studentData.WeeklyLevel, "Lv 35 WeeklyLevel = 35");
            AssertEqual(1, studentData.Students.Count, "solo student includes self in Students");
            AssertEqual(studentId, studentData.Students[0].PlayerId, "solo student entry matches self");
            AssertEqual(5, studentData.Students[0].SystemTask.Count, "Lv 35 rolled 5 SystemTask rows");
            AssertEqual(true, studentData.Students[0].SystemTask.All(t => weeklyTaskIds.Contains(t.TaskId) && t.Status == MentorModule.TaskStatusInit),
                "all rolled SystemTasks are Type-30 Init tasks");

            MentorModule.SendLoginPushes(student2H.Session);
            List<Packet.Push> student2LoginPushes = DrainPushes(student2H);
            NotifyMentorData student2Data = RequirePush<NotifyMentorData>(student2LoginPushes, nameof(NotifyMentorData), "student2 login");
            AssertEqual(MentorModule.TypeStudent, student2Data.PlayerType, "Lv 65 PlayerType = Student");
            AssertEqual(65, student2Data.WeeklyLevel, "Lv 65 WeeklyLevel = 65");
            AssertEqual(5, student2Data.Students[0].SystemTask.Count, "Lv 65 rolled 5 SystemTask rows");

            MentorModule.SendLoginPushes(teacherH.Session);
            List<Packet.Push> teacherLoginPushes = DrainPushes(teacherH);
            NotifyMentorData teacherData = RequirePush<NotifyMentorData>(teacherLoginPushes, nameof(NotifyMentorData), "teacher login");
            AssertEqual(MentorModule.TypeTeacher, teacherData.PlayerType, "Lv 85 PlayerType = Teacher");
            AssertEqual(0, teacherData.Students.Count, "fresh teacher has 0 students");

            Dictionary<string, object> teacherProfileDetail = (Dictionary<string, object>)ProfileModule.Detail(teacher, teacherH.Session.character, student)["MentorDetail"]!;
            AssertEqual(MentorModule.TypeTeacher, (int)teacherProfileDetail["MentorType"], "ProfileModule Teacher MentorType");
            AssertEqual(0L, (long)teacherProfileDetail["MentorId"], "ProfileModule Teacher MentorId");
            Dictionary<string, object> studentProfileDetailBefore = (Dictionary<string, object>)ProfileModule.Detail(student, studentH.Session.character, teacher)["MentorDetail"]!;
            AssertEqual(MentorModule.TypeStudent, (int)studentProfileDetailBefore["MentorType"], "ProfileModule Student MentorType");
            AssertEqual(0L, (long)studentProfileDetailBefore["MentorId"], "ProfileModule Student MentorId before link");

            // ================================================================
            // 2. Declaration, Discovery, Apply & Accept
            // ================================================================
            PublishAnnouncementResponse lowPub = Call<PublishAnnouncementResponse>(lowH, nameof(PublishAnnouncementRequest),
                new PublishAnnouncementRequest { Tags = [1], OnlineTags = [1], Announcement = "Too low" }, out _);
            AssertEqual(20106021, lowPub.Code, "Lv 10 cannot publish announcement");

            PublishAnnouncementResponse teacherPub = Call<PublishAnnouncementResponse>(teacherH, nameof(PublishAnnouncementRequest),
                new PublishAnnouncementRequest { Tags = [1, 3], OnlineTags = [4], Announcement = "Active mentor" }, out _);
            AssertEqual(0, teacherPub.Code, "teacher PublishAnnouncement succeeds");

            GetMentorSpecifyPlayerInfoResponse specResp = Call<GetMentorSpecifyPlayerInfoResponse>(studentH, nameof(GetMentorSpecifyPlayerInfoRequest),
                new GetMentorSpecifyPlayerInfoRequest { Id = teacherId }, out _);
            AssertEqual(0, specResp.Code, "GetMentorSpecifyPlayerInfo succeeds");
            AssertEqual(teacherId, specResp.PlayerInfo!.PlayerId, "specify PlayerId");
            AssertEqual("Active mentor", specResp.PlayerInfo.Announcement, "specify Announcement");
            AssertEqual(true, specResp.PlayerInfo.Tag.SequenceEqual([1, 3]), "specify Tags");
            AssertEqual(true, specResp.PlayerInfo.OnlineTag.SequenceEqual([4]), "specify OnlineTags");

            GetMentorPlayerInfoListResponse listResp = Call<GetMentorPlayerInfoListResponse>(studentH, nameof(GetMentorPlayerInfoListRequest),
                new GetMentorPlayerInfoListRequest { Ids = [teacherId, student2Id] }, out _);
            AssertEqual(0, listResp.Code, "GetMentorPlayerInfoList succeeds");
            AssertEqual(2, listResp.PlayerInfoList.Count, "GetMentorPlayerInfoList returns 2 players");
            AssertEqual("Active mentor", listResp.PlayerInfoList.Single(p => p.PlayerId == teacherId).Announcement, "list preserves teacher announcement");

            GetMentorRecommendPlayerListResponse studentRec = Call<GetMentorRecommendPlayerListResponse>(studentH, nameof(GetMentorRecommendPlayerListRequest),
                new GetMentorRecommendPlayerListRequest(), out _);
            AssertEqual(0, studentRec.Code, "student GetMentorRecommendPlayerList succeeds");
            AssertEqual(true, studentRec.RecommendList.Any(p => p.PlayerId == teacherId), "student recommend includes teacher");
            AssertEqual(false, studentRec.RecommendList.Any(p => p.PlayerId == lowId || p.PlayerId == studentId || p.PlayerId == student2Id),
                "student recommend excludes non-teachers");

            GetMentorRecommendPlayerListResponse teacherRec = Call<GetMentorRecommendPlayerListResponse>(teacherH, nameof(GetMentorRecommendPlayerListRequest),
                new GetMentorRecommendPlayerListRequest(), out _);
            AssertEqual(0, teacherRec.Code, "teacher GetMentorRecommendPlayerList succeeds");
            AssertEqual(true, teacherRec.RecommendList.Any(p => p.PlayerId == studentId) && teacherRec.RecommendList.Any(p => p.PlayerId == student2Id),
                "teacher recommend includes both students");
            AssertEqual(false, teacherRec.RecommendList.Any(p => p.PlayerId == lowId || p.PlayerId == teacherId),
                "teacher recommend excludes low-level and self");

            // Apply -> online NotifyAddMentorApply -> reject -> ApplyCd cooldown
            ApplyMentorResponse apply1 = Call<ApplyMentorResponse>(studentH, nameof(ApplyMentorRequest),
                new ApplyMentorRequest { TargetPlayerId = [teacherId] }, out _);
            AssertEqual(0, apply1.Code, "student ApplyMentor succeeds");
            AssertEqual(true, teacher.Mentor!.ApplyList.Any(a => a.ApplyId == studentId), "teacher ApplyList contains student");
            NotifyAddMentorApply applyPush = RequirePush<NotifyAddMentorApply>(DrainPushes(teacherH), nameof(NotifyAddMentorApply), "teacher apply push");
            AssertEqual(studentId, applyPush.ApplyId, "NotifyAddMentorApply ApplyId");
            AssertEqual(true, applyPush.CreateTime > 0, "NotifyAddMentorApply CreateTime");

            OperationApplyMentorResponse rejectResp = Call<OperationApplyMentorResponse>(teacherH, nameof(OperationApplyMentorRequest),
                new OperationApplyMentorRequest { TargetPlayerId = [studentId], IsAccept = false }, out _);
            AssertEqual(0, rejectResp.Code, "teacher rejects apply");
            AssertEqual(0, teacher.Mentor.ApplyList.Count, "reject removes ApplyList entry");

            ApplyMentorResponse applyDuringCd = Call<ApplyMentorResponse>(studentH, nameof(ApplyMentorRequest),
                new ApplyMentorRequest { TargetPlayerId = [teacherId] }, out _);
            AssertEqual(20106007, applyDuringCd.Code, "re-apply blocked by ApplyCd");

            // Clear reject cooldown, re-apply, and accept
            teacher.Mentor.RejectedApplyCooldowns.Clear();
            ApplyMentorResponse apply2 = Call<ApplyMentorResponse>(studentH, nameof(ApplyMentorRequest),
                new ApplyMentorRequest { TargetPlayerId = [teacherId] }, out _);
            AssertEqual(0, apply2.Code, "student re-apply after cooldown succeeds");
            _ = RequirePush<NotifyAddMentorApply>(DrainPushes(teacherH), nameof(NotifyAddMentorApply), "second apply push");

            OperationApplyMentorResponse acceptResp = Call<OperationApplyMentorResponse>(teacherH, nameof(OperationApplyMentorRequest),
                new OperationApplyMentorRequest { TargetPlayerId = [studentId], IsAccept = true }, out List<Packet.Push> teacherAcceptPushes);
            AssertEqual(0, acceptResp.Code, "teacher accepts student");
            AssertEqual(teacherId, student.Mentor!.TeacherId, "student linked to teacher");
            AssertEqual(1, teacher.Mentor.MonthlyStudentCount, "MonthlyStudentCount incremented to 1");
            AssertEqual(true, teacher.Mentor.Students.Any(s => s.PlayerId == studentId && !s.IsGraduate), "teacher Students has student");
            AssertEqual(true, teacher.Mails.Any(m => m.GroupId == 60002), "teacher receives mail 60002");
            AssertEqual(true, student.Mails.Any(m => m.GroupId == 60001), "student receives mail 60001");

            NotifyAddStudent addStudentPush = RequirePush<NotifyAddStudent>(teacherAcceptPushes, nameof(NotifyAddStudent), "teacher NotifyAddStudent");
            AssertEqual(studentId, addStudentPush.Student.PlayerId, "NotifyAddStudent PlayerId");
            NotifyMentorStudentMonthlyCountUpdate monthlyPush = RequirePush<NotifyMentorStudentMonthlyCountUpdate>(
                teacherAcceptPushes, nameof(NotifyMentorStudentMonthlyCountUpdate), "teacher monthly count push");
            AssertEqual(1, monthlyPush.Count, "NotifyMentorStudentMonthlyCountUpdate Count = 1");

            List<Packet.Push> studentAcceptPushes = DrainPushes(studentH);
            NotifyAddTeacher addTeacherPush = RequirePush<NotifyAddTeacher>(studentAcceptPushes, nameof(NotifyAddTeacher), "student NotifyAddTeacher");
            AssertEqual(teacherId, addTeacherPush.Teacher.PlayerId, "NotifyAddTeacher TeacherId");
            AssertEqual(true, addTeacherPush.Students.Any(s => s.PlayerId == studentId), "NotifyAddTeacher includes student");

            Dictionary<string, object> studentProfileDetailLinked = (Dictionary<string, object>)ProfileModule.Detail(student, studentH.Session.character, teacher)["MentorDetail"]!;
            AssertEqual(MentorModule.TypeStudent, (int)studentProfileDetailLinked["MentorType"], "ProfileModule linked student MentorType");
            AssertEqual(teacherId, (long)studentProfileDetailLinked["MentorId"], "ProfileModule linked student MentorId");

            // Link student2 to teacher for schoolmate, distinct weekly tier, and dismissal checks
            AssertEqual(0, Call<ApplyMentorResponse>(student2H, nameof(ApplyMentorRequest),
                new ApplyMentorRequest { TargetPlayerId = [teacherId] }, out _).Code, "student2 apply");
            _ = DrainPushes(teacherH);
            AssertEqual(0, Call<OperationApplyMentorResponse>(teacherH, nameof(OperationApplyMentorRequest),
                new OperationApplyMentorRequest { TargetPlayerId = [student2Id], IsAccept = true }, out _).Code, "teacher accepts student2");
            AssertEqual(2, teacher.Mentor.MonthlyStudentCount, "MonthlyStudentCount = 2");
            NotifyAddStudent schoolmatePush = RequirePush<NotifyAddStudent>(DrainPushes(studentH), nameof(NotifyAddStudent), "schoolmate push to student1");
            AssertEqual(student2Id, schoolmatePush.Student.PlayerId, "schoolmate push identifies student2");
            _ = DrainPushes(student2H);

            // ================================================================
            // 3. Message Board & Mentor Chat
            // ================================================================
            MentorPublishMessageBoardResponse boardResp = Call<MentorPublishMessageBoardResponse>(teacherH, nameof(MentorPublishMessageBoardRequest),
                new MentorPublishMessageBoardRequest { Message = "Welcome to Gray Raven!" }, out List<Packet.Push> teacherBoardPushes);
            AssertEqual(0, boardResp.Code, "teacher publishes message board");
            AssertEqual("Welcome to Gray Raven!", teacher.Mentor.Message!.MessageText, "teacher Message persisted");
            AssertEqual("Welcome to Gray Raven!", RequirePush<NotifyMentorMemberMessageUpdate>(
                teacherBoardPushes, nameof(NotifyMentorMemberMessageUpdate), "teacher board push").Message.MessageText, "teacher board push text");
            AssertEqual("Welcome to Gray Raven!", RequirePush<NotifyMentorMemberMessageUpdate>(
                DrainPushes(studentH), nameof(NotifyMentorMemberMessageUpdate), "student1 board push").Message.MessageText, "student1 board push text");
            AssertEqual("Welcome to Gray Raven!", RequirePush<NotifyMentorMemberMessageUpdate>(
                DrainPushes(student2H), nameof(NotifyMentorMemberMessageUpdate), "student2 board push").Message.MessageText, "student2 board push text");

            SendChatResponse teacherChatResp = Call<SendChatResponse>(teacherH, nameof(SendChatRequest), new SendChatRequest
            {
                ChatData = new ChatData
                {
                    ChannelType = ChatChannelType.Mentor,
                    MsgType = ChatMsgType.Normal,
                    Content = "Hello students"
                }
            }, out List<Packet.Push> teacherChatSelfPushes);
            AssertEqual(0, teacherChatResp.Code, "teacher Mentor chat succeeds");
            NotifyChatMessage teacherChatPushOnSelf = RequirePush<NotifyChatMessage>(teacherChatSelfPushes, nameof(NotifyChatMessage), "teacher chat self push");
            AssertEqual(ChatChannelType.Mentor, teacherChatPushOnSelf.ChannelType, "teacher chat ChannelType = Mentor");
            AssertEqual(MentorModule.TypeTeacher, teacherChatPushOnSelf.MentorType, "teacher chat MentorType = 1");
            NotifyChatMessage teacherChatOnStudent = RequirePush<NotifyChatMessage>(DrainPushes(studentH), nameof(NotifyChatMessage), "teacher chat on student1");
            AssertEqual(MentorModule.TypeTeacher, teacherChatOnStudent.MentorType, "student1 sees teacher MentorType = 1");
            AssertEqual("Hello students", teacherChatOnStudent.Content, "student1 sees teacher chat content");
            _ = DrainPushes(student2H);

            SendChatResponse studentChatResp = Call<SendChatResponse>(studentH, nameof(SendChatRequest), new SendChatRequest
            {
                ChatData = new ChatData
                {
                    ChannelType = ChatChannelType.Mentor,
                    MsgType = ChatMsgType.Normal,
                    Content = "Hello instructor"
                }
            }, out List<Packet.Push> studentChatSelfPushes);
            AssertEqual(0, studentChatResp.Code, "student Mentor chat succeeds");
            AssertEqual(MentorModule.TypeStudent, RequirePush<NotifyChatMessage>(studentChatSelfPushes, nameof(NotifyChatMessage), "student chat self").MentorType,
                "student chat MentorType = 2");
            NotifyChatMessage studentChatOnTeacher = RequirePush<NotifyChatMessage>(DrainPushes(teacherH), nameof(NotifyChatMessage), "student chat on teacher");
            AssertEqual(MentorModule.TypeStudent, studentChatOnTeacher.MentorType, "teacher sees student MentorType = 2");
            AssertEqual("Hello instructor", studentChatOnTeacher.Content, "teacher sees student chat content");
            _ = DrainPushes(student2H);

            // Relog persistence of NotifyMentorChat
            MentorModule.SendLoginPushes(studentH.Session);
            NotifyMentorChat relogChat = RequirePush<NotifyMentorChat>(DrainPushes(studentH), nameof(NotifyMentorChat), "relog NotifyMentorChat");
            AssertEqual(2, relogChat.ChatMessages.Count, "relog NotifyMentorChat has 2 messages");
            AssertEqual(MentorModule.TypeTeacher, relogChat.ChatMessages[0].MentorType, "relog msg 0 MentorType = 1");
            AssertEqual("Hello students", relogChat.ChatMessages[0].Content, "relog msg 0 content");
            AssertEqual(MentorModule.TypeStudent, relogChat.ChatMessages[1].MentorType, "relog msg 1 MentorType = 2");
            AssertEqual("Hello instructor", relogChat.ChatMessages[1].Content, "relog msg 1 content");
            _ = DrainPushes(teacherH);
            _ = DrainPushes(student2H);

            // ================================================================
            // 4. Weekly Tasks, Swap, Rewards & 96006 Memory Gift
            // ================================================================
            MentorGetChangeDailyTaskResponse candidatesResp = Call<MentorGetChangeDailyTaskResponse>(teacherH, nameof(MentorGetChangeDailyTaskRequest),
                new MentorGetChangeDailyTaskRequest { StudentId = studentId }, out _);
            AssertEqual(0, candidatesResp.Code, "MentorGetChangeDailyTask succeeds");
            AssertEqual(5, candidatesResp.TaskIds.Count, "5 swap candidates returned");
            AssertEqual(true, candidatesResp.TaskIds.All(weeklyTaskIds.Contains), "all swap candidates are Type-30 tasks");

            int oldTaskId = student.Mentor.SystemTask[0].TaskId;
            int newTaskId = candidatesResp.TaskIds[0];
            MentorChangeDailyTaskResponse swapResp = Call<MentorChangeDailyTaskResponse>(teacherH, nameof(MentorChangeDailyTaskRequest),
                new MentorChangeDailyTaskRequest { StudentId = studentId, OldTaskId = oldTaskId, NewTaskId = newTaskId }, out List<Packet.Push> teacherSwapPushes);
            AssertEqual(0, swapResp.Code, "MentorChangeDailyTask succeeds");
            AssertEqual(1, teacher.Mentor.DailyChangeTaskCount, "DailyChangeTaskCount incremented to 1");
            AssertEqual(newTaskId, student.Mentor.SystemTask[0].TaskId, "SystemTask swapped to newTaskId");
            AssertEqual(true, student.Mentor.SystemTask[0].HasChange, "swapped task HasChange = true");
            NotifyMentorStudentDailyTaskChange teacherSwapPush = RequirePush<NotifyMentorStudentDailyTaskChange>(
                teacherSwapPushes, nameof(NotifyMentorStudentDailyTaskChange), "teacher swap push");
            AssertEqual(studentId, teacherSwapPush.StudentId, "teacher swap push StudentId");
            NotifyStudentDailyTaskChange studentSwapPush = RequirePush<NotifyStudentDailyTaskChange>(
                DrainPushes(studentH), nameof(NotifyStudentDailyTaskChange), "student swap push");
            AssertEqual(true, studentSwapPush.SystemTask.Any(t => t.TaskId == newTaskId && t.HasChange), "student swap push shows HasChange");

            // Receive & abandon
            int taskA = newTaskId;
            int taskB = student.Mentor.SystemTask[1].TaskId;
            AssertEqual(0, Call<StudentReceiveDailyTaskResponse>(studentH, nameof(StudentReceiveDailyTaskRequest),
                new StudentReceiveDailyTaskRequest { TaskId = taskA }, out _).Code, "receive taskA");
            AssertEqual(MentorModule.TaskStatusReceived, student.Mentor.WeeklyTask.Single(t => t.TaskId == taskA).Status, "taskA Status = Received");
            _ = DrainPushes(teacherH);

            AssertEqual(0, Call<StudentReceiveDailyTaskResponse>(studentH, nameof(StudentReceiveDailyTaskRequest),
                new StudentReceiveDailyTaskRequest { TaskId = taskB }, out _).Code, "receive taskB");
            _ = DrainPushes(teacherH);

            AssertEqual(0, Call<StudentDeleteDailyTaskResponse>(studentH, nameof(StudentDeleteDailyTaskRequest),
                new StudentDeleteDailyTaskRequest { TaskId = taskB }, out _).Code, "delete taskB");
            AssertEqual(false, student.Mentor.WeeklyTask.Any(t => t.TaskId == taskB), "taskB removed from WeeklyTask");
            AssertEqual(MentorModule.TaskStatusInit, student.Mentor.SystemTask.Single(t => t.TaskId == taskB).Status, "taskB reverted to Init");
            _ = DrainPushes(teacherH);

            // Complete taskA via FinishTaskRequest
            TaskTable taskARow = tasksById[taskA];
            student.MissionProgress.ConditionCounters[taskARow.Condition] = Math.Max(1, taskARow.Result ?? 1);
            FinishTaskResponse finishTaskAResp = Call<FinishTaskResponse>(studentH, nameof(FinishTaskRequest),
                new FinishTaskRequest { TaskId = taskA }, out List<Packet.Push> studentFinishPushes);
            AssertEqual(0, finishTaskAResp.Code, "FinishTaskRequest on Type-30 taskA succeeds");
            AssertEqual(MentorModule.TaskStatusCompleted, student.Mentor.WeeklyTask.Single(t => t.TaskId == taskA).Status, "taskA Status = Completed");
            AssertEqual(1, student.Mentor.WeeklyTaskCompleteCount, "WeeklyTaskCompleteCount = 1");
            AssertEqual(1, RequirePush<NotifyStudentWeeklyTaskProgress>(studentFinishPushes, nameof(NotifyStudentWeeklyTaskProgress), "weekly progress push").WeeklyTaskCompleteCount,
                "NotifyStudentWeeklyTaskProgress count = 1");
            AssertEqual(MentorModule.TaskStatusCompleted, RequirePush<NotifyStudentWeeklyTaskChange>(studentFinishPushes, nameof(NotifyStudentWeeklyTaskChange), "student weekly change")
                .WeeklyTask.Single(t => t.TaskId == taskA).Status, "student weekly change push Status = 2");
            AssertEqual(MentorModule.TaskStatusCompleted, RequirePush<NotifyMentorStudentWeeklyTaskChange>(DrainPushes(teacherH), nameof(NotifyMentorStudentWeeklyTaskChange), "teacher weekly change")
                .WeeklyTask.Single(t => t.TaskId == taskA).Status, "teacher weekly change push Status = 2");

            // Student weekly progress reward (Lv 35 tier -> 40761; distinct Lv 65 tier on student2 -> 40762)
            StudentGetTaskProgressRewardResponse progReward1 = Call<StudentGetTaskProgressRewardResponse>(studentH, nameof(StudentGetTaskProgressRewardRequest),
                new StudentGetTaskProgressRewardRequest { Index = 1 }, out _);
            AssertEqual(0, progReward1.Code, "student1 weekly progress reward 1 succeeds");
            List<RewardGoodsTable> expectedTier0 = RewardHandler.GetRewardGoods(40761);
            AssertEqual(expectedTier0.Count, progReward1.RewardGoodsList.Count, "student1 tier-0 reward count matches 40761");
            AssertEqual(20106051, Call<StudentGetTaskProgressRewardResponse>(studentH, nameof(StudentGetTaskProgressRewardRequest),
                new StudentGetTaskProgressRewardRequest { Index = 1 }, out _).Code, "duplicate weekly progress reward rejected");

            int s2Task = student2.Mentor!.SystemTask[0].TaskId;
            AssertEqual(0, Call<StudentReceiveDailyTaskResponse>(student2H, nameof(StudentReceiveDailyTaskRequest),
                new StudentReceiveDailyTaskRequest { TaskId = s2Task }, out _).Code, "student2 receive weekly task");
            _ = DrainPushes(teacherH);
            TaskTable s2TaskRow = tasksById[s2Task];
            student2.MissionProgress.ConditionCounters[s2TaskRow.Condition] = Math.Max(1, s2TaskRow.Result ?? 1);
            AssertEqual(0, Call<FinishTaskResponse>(student2H, nameof(FinishTaskRequest),
                new FinishTaskRequest { TaskId = s2Task }, out _).Code, "student2 finish weekly task");
            _ = DrainPushes(teacherH);
            StudentGetTaskProgressRewardResponse progReward2 = Call<StudentGetTaskProgressRewardResponse>(student2H, nameof(StudentGetTaskProgressRewardRequest),
                new StudentGetTaskProgressRewardRequest { Index = 1 }, out _);
            AssertEqual(0, progReward2.Code, "student2 weekly progress reward 1 succeeds");
            List<RewardGoodsTable> expectedTier60 = RewardHandler.GetRewardGoods(40762);
            AssertEqual(expectedTier60.Count, progReward2.RewardGoodsList.Count, "student2 tier-60 reward count matches 40762");
            AssertEqual(expectedTier60[0].Count, progReward2.RewardGoodsList[0].Count, "student2 tier-60 reward amount matches 40762");

            // Teacher claims MasterWeeklyTaskReward (40763), Status 2 -> 3
            MentorGetWeeklyTaskRewardResponse masterWeeklyResp = Call<MentorGetWeeklyTaskRewardResponse>(teacherH, nameof(MentorGetWeeklyTaskRewardRequest),
                new MentorGetWeeklyTaskRewardRequest { StudentId = studentId, TaskId = taskA }, out _);
            AssertEqual(0, masterWeeklyResp.Code, "MentorGetWeeklyTaskReward succeeds");
            AssertEqual(RewardHandler.GetRewardGoods(40763).Count, masterWeeklyResp.RewardGoodsList.Count, "MasterWeeklyTaskReward matches 40763");
            AssertEqual(MentorModule.TaskStatusGetReward, student.Mentor.WeeklyTask.Single(t => t.TaskId == taskA).Status, "taskA Status = GetReward (3)");
            _ = DrainPushes(studentH);

            // Teacher 96006 activation gift -> MentorGiveEquip -> StudentReceiveEquip
            AssertEqual(20106076, Call<MentorGiveEquipResponse>(teacherH, nameof(MentorGiveEquipRequest),
                new MentorGiveEquipRequest { StudentId = studentId, TaskId = taskA }, out _).Code, "MentorGiveEquip rejected without 96006");

            teacherH.Session.inventory.Do(AscNet.Common.Database.Inventory.DailyActiveness, 100);
            MentorModule.CheckTeacherDailyActivation(teacherH.Session);
            List<Packet.Push> activationPushes = DrainPushes(teacherH);
            NotifyMentorActivationReward actPush = RequirePush<NotifyMentorActivationReward>(activationPushes, nameof(NotifyMentorActivationReward), "teacher activation push");
            AssertEqual(96006, actPush.ItemId, "activation item id = 96006");
            AssertEqual(3, actPush.Count, "activation grant count = 3");
            AssertEqual(3L, teacherH.Session.inventory.Items.Single(i => i.Id == 96006).Count, "teacher inventory has 3x 96006");

            MentorGiveEquipResponse giveResp = Call<MentorGiveEquipResponse>(teacherH, nameof(MentorGiveEquipRequest),
                new MentorGiveEquipRequest { StudentId = studentId, TaskId = taskA }, out _);
            AssertEqual(0, giveResp.Code, "MentorGiveEquip succeeds");
            AssertEqual(2L, teacherH.Session.inventory.Items.Single(i => i.Id == 96006).Count, "1x 96006 consumed");
            MentorTaskRecord taskARec = student.Mentor.WeeklyTask.Single(t => t.TaskId == taskA);
            AssertEqual(MentorModule.TaskStatusGiveEquip, taskARec.Status, "taskA Status = GiveEquip (4)");
            AssertEqual(40802, taskARec.RewardId, "taskA RewardId = 40802");
            _ = DrainPushes(studentH);

            StudentReceiveEquipResponse recvEquipResp = Call<StudentReceiveEquipResponse>(studentH, nameof(StudentReceiveEquipRequest),
                new StudentReceiveEquipRequest { TaskId = taskA }, out _);
            AssertEqual(0, recvEquipResp.Code, "StudentReceiveEquip succeeds");
            AssertEqual(RewardHandler.GetRewardGoods(40802).Count, recvEquipResp.RewardGoodsList.Count, "StudentReceiveEquip grants 40802");
            AssertEqual(MentorModule.TaskStatusReceiveEquip, taskARec.Status, "taskA Status = ReceiveEquip (5)");
            _ = DrainPushes(teacherH);

            // ================================================================
            // 5. Graduation, Thank-You Gift, Challenge & Stage Rewards, NameList
            // ================================================================
            MentorGetNameListResponse studentNameList = Call<MentorGetNameListResponse>(studentH, nameof(MentorGetNameListRequest),
                new MentorGetNameListRequest(), out _);
            AssertEqual(0, studentNameList.Code, "student MentorGetNameList succeeds");
            AssertEqual(teacherId, studentNameList.StudentNameList.MyTeacher!.PlayerId, "MyTeacher = teacherId");
            AssertEqual(true, studentNameList.StudentNameList.MySchoolmate.Any(s => s.PlayerId == student2Id), "MySchoolmate includes student2");

            MentorGetNameListResponse teacherNameList = Call<MentorGetNameListResponse>(teacherH, nameof(MentorGetNameListRequest),
                new MentorGetNameListRequest(), out _);
            AssertEqual(0, teacherNameList.Code, "teacher MentorGetNameList succeeds");
            AssertEqual(2, teacherNameList.StudentNameList.MyStudents.Count, "teacher MyStudents has 2 students");

            // Level up student to 80 and satisfy challenge task 40750
            student.PlayerData.Level = 80;
            student.MissionProgress.ConditionCounters[40750] = 1;
            MentorModule.OnPlayerLevelChanged(studentH.Session);
            _ = DrainPushes(studentH);
            NotifyMemberLevelChange levelPushOnTeacher = RequirePush<NotifyMemberLevelChange>(DrainPushes(teacherH), nameof(NotifyMemberLevelChange), "teacher level push");
            AssertEqual(studentId, levelPushOnTeacher.MemberId, "NotifyMemberLevelChange MemberId");
            AssertEqual(80, levelPushOnTeacher.Level, "NotifyMemberLevelChange Level = 80");
            _ = DrainPushes(student2H);

            // Thank-you gift
            MentorStudentSendRewardResponse giftResp = Call<MentorStudentSendRewardResponse>(studentH, nameof(MentorStudentSendRewardRequest),
                new MentorStudentSendRewardRequest { MentorId = teacherId }, out _);
            AssertEqual(0, giftResp.Code, "MentorStudentSendReward succeeds");
            AssertEqual(1, student.Mentor.SendGiftCount, "SendGiftCount = 1");
            AssertEqual(true, teacher.Mails.Any(m => m.GroupId == 60010), "teacher receives mail 60010");
            _ = DrainPushes(teacherH);
            AssertEqual(20106078, Call<MentorStudentSendRewardResponse>(studentH, nameof(MentorStudentSendRewardRequest),
                new MentorStudentSendRewardRequest { MentorId = teacherId }, out _).Code, "2nd MentorStudentSendReward rejected");

            // Graduation
            MentorGraduateResponse gradResp = Call<MentorGraduateResponse>(studentH, nameof(MentorGraduateRequest),
                new MentorGraduateRequest(), out List<Packet.Push> studentGradPushes);
            AssertEqual(0, gradResp.Code, "MentorGraduate succeeds");
            AssertEqual(RewardHandler.GetRewardGoods(40750).Count, gradResp.RewardGoodsList.Count, "GraduateRewardId 40750 granted");
            AssertEqual(true, student.Mentor.HasGraduated, "student HasGraduated = true");
            AssertEqual(MentorModule.TypeTeacher, student.Mentor.PlayerType, "graduated student becomes Teacher");
            AssertEqual(1, teacher.Mentor.GraduateStudentCount, "teacher GraduateStudentCount = 1");
            AssertEqual(true, teacher.Mentor.Students.Single(s => s.PlayerId == studentId).IsGraduate, "teacher record marked IsGraduate");
            AssertEqual(MentorModule.TypeTeacher, RequirePush<NotifyMentorChangeData>(studentGradPushes, nameof(NotifyMentorChangeData), "student grad change push").PlayerType,
                "student NotifyMentorChangeData PlayerType = Teacher");
            NotifyStudentGraduate gradPushOnTeacher = RequirePush<NotifyStudentGraduate>(DrainPushes(teacherH), nameof(NotifyStudentGraduate), "teacher grad push");
            AssertEqual(studentId, gradPushOnTeacher.Student.PlayerId, "NotifyStudentGraduate PlayerId");
            AssertEqual(true, gradPushOnTeacher.Student.IsGraduate, "NotifyStudentGraduate IsGraduate = true");
            _ = DrainPushes(student2H);

            // Refresh graduate task list
            MentorRefreshGraduateTaskResponse refreshResp = Call<MentorRefreshGraduateTaskResponse>(teacherH, nameof(MentorRefreshGraduateTaskRequest),
                new MentorRefreshGraduateTaskRequest(), out _);
            AssertEqual(0, refreshResp.Code, "MentorRefreshGraduateTask succeeds");
            AssertEqual(true, refreshResp.Students.Any(s => s.PlayerId == studentId && s.IsGraduate), "refresh includes graduated student");

            // Challenge reward 40750 -> 40764
            MentorGetChallengeRewardResponse challResp = Call<MentorGetChallengeRewardResponse>(teacherH, nameof(MentorGetChallengeRewardRequest),
                new MentorGetChallengeRewardRequest { StudentId = studentId, TaskId = 40750 }, out _);
            AssertEqual(0, challResp.Code, "MentorGetChallengeReward 40750 succeeds");
            AssertEqual(RewardHandler.GetRewardGoods(40764).Count, challResp.RewardGoodsList.Count, "Challenge reward matches 40764");
            AssertEqual(20106046, Call<MentorGetChallengeRewardResponse>(teacherH, nameof(MentorGetChallengeRewardRequest),
                new MentorGetChallengeRewardRequest { StudentId = studentId, TaskId = 40750 }, out _).Code, "duplicate challenge reward rejected");
            AssertEqual(20106045, Call<MentorGetChallengeRewardResponse>(teacherH, nameof(MentorGetChallengeRewardRequest),
                new MentorGetChallengeRewardRequest { StudentId = studentId, TaskId = 40751 }, out _).Code, "unachieved challenge reward rejected");

            // Stage reward milestone Index = 1 -> 40773
            MentorGetStageRewardResponse stageResp = Call<MentorGetStageRewardResponse>(teacherH, nameof(MentorGetStageRewardRequest),
                new MentorGetStageRewardRequest { Index = 1 }, out _);
            AssertEqual(0, stageResp.Code, "MentorGetStageReward Index 1 succeeds");
            AssertEqual(RewardHandler.GetRewardGoods(40773).Count, stageResp.RewardGoodsList.Count, "Stage reward matches 40773");
            AssertEqual(20106041, Call<MentorGetStageRewardResponse>(teacherH, nameof(MentorGetStageRewardRequest),
                new MentorGetStageRewardRequest { Index = 1 }, out _).Code, "duplicate stage reward rejected");
            AssertEqual(20106042, Call<MentorGetStageRewardResponse>(teacherH, nameof(MentorGetStageRewardRequest),
                new MentorGetStageRewardRequest { Index = 2 }, out _).Code, "unreached stage reward rejected");

            // ================================================================
            // 6. Dismissal & BSON Persistence
            // ================================================================
            student2.PlayerData.LastLoginTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            TickMentorResponse kickStudentResp = Call<TickMentorResponse>(teacherH, nameof(TickMentorRequest),
                new TickMentorRequest { TargetPlayerId = student2Id }, out List<Packet.Push> teacherKickPushes);
            AssertEqual(0, kickStudentResp.Code, "teacher TickMentor succeeds");
            AssertEqual(0L, student2.Mentor.TeacherId, "student2 TeacherId cleared");
            AssertEqual(false, teacher.Mentor.Students.Any(s => s.PlayerId == student2Id), "student2 removed from teacher Students");
            AssertEqual(true, teacher.Mentor.TickPunishUntil > DateTimeOffset.UtcNow.ToUnixTimeSeconds(), "teacher TickPunishTime cooldown applied");
            AssertEqual(true, student2.Mails.Any(m => m.GroupId == 60003), "student2 receives kick mail 60003");
            AssertEqual(student2Id, RequirePush<NotifyDeleteStudent>(teacherKickPushes, nameof(NotifyDeleteStudent), "teacher delete push").Student.PlayerId,
                "teacher receives NotifyDeleteStudent");
            List<Packet.Push> student2KickPushes = DrainPushes(student2H);
            _ = RequirePush<NotifyDoTickMentor>(student2KickPushes, nameof(NotifyDoTickMentor), "student2 NotifyDoTickMentor");

            // Student-initiated dismissal -> teacher receives mail 60004
            teacher.Mentor.TickPunishUntil = 0;
            AssertEqual(0, Call<ApplyMentorResponse>(student2H, nameof(ApplyMentorRequest),
                new ApplyMentorRequest { TargetPlayerId = [teacherId] }, out _).Code, "student2 re-apply for student-kick test");
            _ = DrainPushes(teacherH);
            AssertEqual(0, Call<OperationApplyMentorResponse>(teacherH, nameof(OperationApplyMentorRequest),
                new OperationApplyMentorRequest { TargetPlayerId = [student2Id], IsAccept = true }, out _).Code, "teacher re-accepts student2");
            _ = DrainPushes(student2H);
            teacher.PlayerData.LastLoginTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            TickMentorResponse kickTeacherResp = Call<TickMentorResponse>(student2H, nameof(TickMentorRequest),
                new TickMentorRequest { TargetPlayerId = teacherId }, out _);
            AssertEqual(0, kickTeacherResp.Code, "student2 TickMentor (leave teacher) succeeds");
            AssertEqual(true, teacher.Mails.Any(m => m.GroupId == 60004), "teacher receives kick mail 60004");
            AssertEqual(true, student2.Mentor.TickPunishUntil > DateTimeOffset.UtcNow.ToUnixTimeSeconds(), "student2 TickPunishTime cooldown applied");
            _ = DrainPushes(teacherH);

            // BSON round-trip persistence
            teacher.Mentor.RejectedApplyCooldowns[lowId] = now + 300;
            byte[] teacherBson = teacher.ToBson();
            Player teacherRoundTrip = BsonSerializer.Deserialize<Player>(teacherBson);
            AssertEqual(MentorModule.TypeTeacher, teacherRoundTrip.Mentor!.PlayerType, "BSON Teacher PlayerType");
            AssertEqual("Active mentor", teacherRoundTrip.Mentor.Announcement, "BSON Announcement");
            AssertEqual(true, teacherRoundTrip.Mentor.Tag.SequenceEqual([1, 3]), "BSON Tag");
            AssertEqual(true, teacherRoundTrip.Mentor.OnlineTag.SequenceEqual([4]), "BSON OnlineTag");
            AssertEqual("Welcome to Gray Raven!", teacherRoundTrip.Mentor.Message!.MessageText, "BSON Message");
            AssertEqual(1, teacherRoundTrip.Mentor.GraduateStudentCount, "BSON GraduateStudentCount");
            AssertEqual(true, teacherRoundTrip.Mentor.StageReward.Contains(1), "BSON StageReward");
            AssertEqual(true, teacherRoundTrip.Mentor.ClaimedStudentChallengeRewards.Contains($"mentor-challenge:{studentId}:40750"), "BSON ClaimedStudentChallengeRewards");
            AssertEqual(2, teacherRoundTrip.Mentor.MentorChatHistory.Count, "BSON MentorChatHistory");
            AssertEqual(now + 300, teacherRoundTrip.Mentor.RejectedApplyCooldowns[lowId], "BSON RejectedApplyCooldowns");

            byte[] studentBson = student.ToBson();
            Player studentRoundTrip = BsonSerializer.Deserialize<Player>(studentBson);
            AssertEqual(true, studentRoundTrip.Mentor!.HasGraduated, "BSON Student HasGraduated");
            AssertEqual(MentorModule.TypeTeacher, studentRoundTrip.Mentor.PlayerType, "BSON Student graduated PlayerType");
            AssertEqual(1, studentRoundTrip.Mentor.SendGiftCount, "BSON Student SendGiftCount");
            AssertEqual(true, studentRoundTrip.Mentor.WeeklyTaskReward.Contains(1), "BSON Student WeeklyTaskReward");
            AssertEqual(2, studentRoundTrip.Mentor.MentorChatHistory.Count, "BSON Student MentorChatHistory");

            Console.WriteLine("PASS: ValidateMentorCompatibility");
        }
        finally
        {
            foreach (LoopbackSessionHarness h in harnesses)
            {
                Server.Instance.Sessions.TryRemove(h.Session.id, out _);
                h.Dispose();
            }
            Guild.collection = originalGuildCollection;
        }
    }
}
