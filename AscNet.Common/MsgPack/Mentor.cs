using MessagePack;
using MongoDB.Bson.Serialization.Attributes;

namespace AscNet.Common.MsgPack
{
    [MessagePackObject(true)]
    public class MentorTaskSchedule
    {
        public int Id { get; set; }
        public int Value { get; set; }
    }

    [MessagePackObject(true)]
    public class MentorTask
    {
        public int TaskId { get; set; }
        public int State { get; set; }
        public List<MentorTaskSchedule> Schedule { get; set; } = new();
        public int Status { get; set; }
        public int RewardId { get; set; }
        public List<object> EquipList { get; set; } = new();
        public bool HasChange { get; set; }
    }

    [MessagePackObject(true)]
    public class MentorPlayerInfo
    {
        public long PlayerId { get; set; }
        public string PlayerName { get; set; } = string.Empty;
        public int Level { get; set; }
        public int HeadPortraitId { get; set; }
        public int HeadFrameId { get; set; }
        public bool IsGraduate { get; set; }
        public List<int> Tag { get; set; } = new();
        public List<int> OnlineTag { get; set; } = new();
        public string Announcement { get; set; } = string.Empty;
        public int StudentCount { get; set; }
        public List<MentorTask> StudentTask { get; set; } = new();
        public bool IsOnline { get; set; }
        public List<MentorTask> SystemTask { get; set; } = new();
        public List<MentorTask> WeeklyTask { get; set; } = new();
        public int KizunaAmount { get; set; }
        public long JoinTime { get; set; }
        public long ReachTime { get; set; }
        public long LastLoginTime { get; set; }
        public int SendGiftCount { get; set; }
    }

    [MessagePackObject(true)]
    [BsonIgnoreExtraElements]
    public class MentorMessage
    {
        [BsonElement("message_text")]
        public string MessageText { get; set; } = string.Empty;

        [BsonElement("publish_time")]
        public long PublishTime { get; set; }
    }

    [MessagePackObject(true)]
    [BsonIgnoreExtraElements]
    public class MentorApply
    {
        [BsonElement("apply_id")]
        public long ApplyId { get; set; }

        [BsonElement("create_time")]
        public long CreateTime { get; set; }
    }

    [MessagePackObject(true)]
    public class MentorNameNode
    {
        public long PlayerId { get; set; }
        public string PlayerName { get; set; } = string.Empty;
        public int HeadPortraitId { get; set; }
        public int HeadFrameId { get; set; }
        public bool IsGraduate { get; set; }
    }

    [MessagePackObject(true)]
    public class MentorNameList
    {
        public MentorNameNode? MyTeacher { get; set; }
        public List<MentorNameNode> MySchoolmate { get; set; } = new();
        public List<MentorNameNode> MyStudents { get; set; } = new();
    }

    [MessagePackObject(true)]
    [BsonIgnoreExtraElements]
    public class MentorChatMessage
    {
        [BsonElement("message_id")]
        public int MessageId { get; set; }
        [BsonElement("channel_type")]
        public int ChannelType { get; set; }
        [BsonElement("msg_type")]
        public int MsgType { get; set; }
        [BsonElement("sender_id")]
        public long SenderId { get; set; }
        [BsonElement("target_id")]
        public long TargetId { get; set; }
        [BsonElement("icon")]
        public int Icon { get; set; }
        [BsonElement("head_frame_id")]
        public int HeadFrameId { get; set; }
        [BsonElement("create_time")]
        public long CreateTime { get; set; }
        [BsonElement("nick_name")]
        public string NickName { get; set; } = string.Empty;
        [BsonElement("nameplate_id")]
        public int NameplateId { get; set; }
        [BsonElement("content")]
        public string? Content { get; set; }
        [BsonElement("custom_content")]
        public string? CustomContent { get; set; }
        [BsonElement("gift_id")]
        public int GiftId { get; set; }
        [BsonElement("gift_count")]
        public int GiftCount { get; set; }
        [BsonElement("gift_status")]
        public int GiftStatus { get; set; }
        [BsonElement("curr_medal_id")]
        public int CurrMedalId { get; set; }
        [BsonElement("guild_rank_level")]
        public int GuildRankLevel { get; set; }
        [BsonElement("guild_name")]
        public string GuildName { get; set; } = string.Empty;
        [BsonElement("mentor_type")]
        public int MentorType { get; set; }
        [BsonElement("collect_word_id")]
        public int CollectWordId { get; set; }
        [BsonElement("chat_board_id")]
        public int ChatBoardId { get; set; }
    }

    // --- Requests & Responses (22 RPCs) ---

    [MessagePackObject(true)]
    public class GetMentorPlayerInfoListRequest
    {
        public List<long> Ids { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class GetMentorPlayerInfoListResponse
    {
        public int Code { get; set; }
        public List<MentorPlayerInfo> PlayerInfoList { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class GetMentorSpecifyPlayerInfoRequest
    {
        public long Id { get; set; }
    }

    [MessagePackObject(true)]
    public class GetMentorSpecifyPlayerInfoResponse
    {
        public int Code { get; set; }
        public MentorPlayerInfo? PlayerInfo { get; set; }
    }

    [MessagePackObject(true)]
    public class GetMentorRecommendPlayerListRequest
    {
    }

    [MessagePackObject(true)]
    public class GetMentorRecommendPlayerListResponse
    {
        public int Code { get; set; }
        public List<MentorPlayerInfo> RecommendList { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class PublishAnnouncementRequest
    {
        public List<int> Tags { get; set; } = new();
        public List<int> OnlineTags { get; set; } = new();
        public string Announcement { get; set; } = string.Empty;
    }

    [MessagePackObject(true)]
    public class PublishAnnouncementResponse
    {
        public int Code { get; set; }
    }

    [MessagePackObject(true)]
    public class ApplyMentorRequest
    {
        public List<long> TargetPlayerId { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class ApplyMentorResponse
    {
        public int Code { get; set; }
    }

    [MessagePackObject(true)]
    public class OperationApplyMentorRequest
    {
        public List<long> TargetPlayerId { get; set; } = new();
        public bool IsAccept { get; set; }
    }

    [MessagePackObject(true)]
    public class OperationApplyMentorResponse
    {
        public int Code { get; set; }
    }

    [MessagePackObject(true)]
    public class TickMentorRequest
    {
        public long TargetPlayerId { get; set; }
    }

    [MessagePackObject(true)]
    public class TickMentorResponse
    {
        public int Code { get; set; }
    }

    [MessagePackObject(true)]
    public class MentorGraduateRequest
    {
    }

    [MessagePackObject(true)]
    public class MentorGraduateResponse
    {
        public int Code { get; set; }
        public List<RewardGoods> RewardGoodsList { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class MentorGetChallengeRewardRequest
    {
        public long StudentId { get; set; }
        public int TaskId { get; set; }
    }

    [MessagePackObject(true)]
    public class MentorGetChallengeRewardResponse
    {
        public int Code { get; set; }
        public List<RewardGoods> RewardGoodsList { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class MentorGetStageRewardRequest
    {
        public int Index { get; set; }
    }

    [MessagePackObject(true)]
    public class MentorGetStageRewardResponse
    {
        public int Code { get; set; }
        public List<RewardGoods> RewardGoodsList { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class MentorRefreshGraduateTaskRequest
    {
    }

    [MessagePackObject(true)]
    public class MentorRefreshGraduateTaskResponse
    {
        public int Code { get; set; }
        public List<MentorPlayerInfo> Students { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class StudentGetTaskProgressRewardRequest
    {
        public int Index { get; set; }
    }

    [MessagePackObject(true)]
    public class StudentGetTaskProgressRewardResponse
    {
        public int Code { get; set; }
        public List<RewardGoods> RewardGoodsList { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class StudentReceiveDailyTaskRequest
    {
        public int TaskId { get; set; }
    }

    [MessagePackObject(true)]
    public class StudentReceiveDailyTaskResponse
    {
        public int Code { get; set; }
    }

    [MessagePackObject(true)]
    public class StudentDeleteDailyTaskRequest
    {
        public int TaskId { get; set; }
    }

    [MessagePackObject(true)]
    public class StudentDeleteDailyTaskResponse
    {
        public int Code { get; set; }
    }

    [MessagePackObject(true)]
    public class MentorGetChangeDailyTaskRequest
    {
        public long StudentId { get; set; }
    }

    [MessagePackObject(true)]
    public class MentorGetChangeDailyTaskResponse
    {
        public int Code { get; set; }
        public List<int> TaskIds { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class MentorChangeDailyTaskRequest
    {
        public int OldTaskId { get; set; }
        public int NewTaskId { get; set; }
        public long StudentId { get; set; }
    }

    [MessagePackObject(true)]
    public class MentorChangeDailyTaskResponse
    {
        public int Code { get; set; }
    }

    [MessagePackObject(true)]
    public class MentorGiveEquipRequest
    {
        public long StudentId { get; set; }
        public int TaskId { get; set; }
    }

    [MessagePackObject(true)]
    public class MentorGiveEquipResponse
    {
        public int Code { get; set; }
    }

    [MessagePackObject(true)]
    public class StudentReceiveEquipRequest
    {
        public int TaskId { get; set; }
    }

    [MessagePackObject(true)]
    public class StudentReceiveEquipResponse
    {
        public int Code { get; set; }
        public List<RewardGoods> RewardGoodsList { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class MentorGetWeeklyTaskRewardRequest
    {
        public long StudentId { get; set; }
        public int TaskId { get; set; }
    }

    [MessagePackObject(true)]
    public class MentorGetWeeklyTaskRewardResponse
    {
        public int Code { get; set; }
        public List<RewardGoods> RewardGoodsList { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class MentorGetNameListRequest
    {
    }

    [MessagePackObject(true)]
    public class MentorGetNameListResponse
    {
        public int Code { get; set; }
        public MentorNameList StudentNameList { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class MentorPublishMessageBoardRequest
    {
        public string Message { get; set; } = string.Empty;
    }

    [MessagePackObject(true)]
    public class MentorPublishMessageBoardResponse
    {
        public int Code { get; set; }
    }

    [MessagePackObject(true)]
    public class MentorStudentSendRewardRequest
    {
        public long MentorId { get; set; }
    }

    [MessagePackObject(true)]
    public class MentorStudentSendRewardResponse
    {
        public int Code { get; set; }
    }

    // --- Server Pushes (21 additional; NotifyMentorData & NotifyMentorChat live in Types.cs) ---

    [MessagePackObject(true)]
    public class NotifyAddMentorApply
    {
        public long ApplyId { get; set; }
        public long CreateTime { get; set; }
    }

    [MessagePackObject(true)]
    public class NotifyAddStudent
    {
        public MentorPlayerInfo Student { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class NotifyDeleteStudent
    {
        public MentorPlayerInfo Student { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class NotifyMentorChangeData
    {
        public int PlayerType { get; set; }
        public MentorPlayerInfo Teacher { get; set; } = new();
        public List<MentorPlayerInfo> Students { get; set; } = new();
        public List<MentorApply> ApplyList { get; set; } = new();
        public List<int> Tag { get; set; } = new();
        public List<int> OnlineTag { get; set; } = new();
        public string Announcement { get; set; } = string.Empty;
        public int GraduateStudentCount { get; set; }
        public List<int> StageReward { get; set; } = new();
        public List<int> WeeklyTaskReward { get; set; } = new();
        public int DailyChangeTaskCount { get; set; }
        public int WeeklyTaskCompleteCount { get; set; }
        public int WeeklyLevel { get; set; }
        public int MonthlyStudentCount { get; set; }
        public MentorMessage? Message { get; set; }
        public int WeeklyActivation { get; set; }
    }

    [MessagePackObject(true)]
    public class NotifyStudentGraduate
    {
        public MentorPlayerInfo Student { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class NotifyMentorMemberWeeklyReset
    {
        public int WeeklyLevel { get; set; }
    }

    [MessagePackObject(true)]
    public class NotifyMemberLevelChange
    {
        public long MemberId { get; set; }
        public int Level { get; set; }
    }

    [MessagePackObject(true)]
    public class NotifyMentorMemberMessageUpdate
    {
        public MentorMessage Message { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class NotifyMemberOnlineStatusChange
    {
        public long MemberId { get; set; }
        public bool Online { get; set; }
        public long LastLoginTime { get; set; }
    }

    [MessagePackObject(true)]
    public class NotifyAddTeacher
    {
        public MentorPlayerInfo Teacher { get; set; } = new();
        public List<MentorPlayerInfo> Students { get; set; } = new();
        public MentorMessage? Message { get; set; }
    }

    [MessagePackObject(true)]
    public class NotifyDoTickMentor
    {
    }

    [MessagePackObject(true)]
    public class NotifyStudentDailyTaskChange
    {
        public List<MentorTask> SystemTask { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class NotifyStudentWeeklyTaskChange
    {
        public List<MentorTask> WeeklyTask { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class NotifyStudentWeeklyTaskProgress
    {
        public int WeeklyTaskCompleteCount { get; set; }
    }

    [MessagePackObject(true)]
    public class NotifyStudentDailyReset
    {
        public List<MentorTask> SystemTask { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class NotifyIGraduate
    {
        public List<RewardGoods> RewardGoodsList { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class NotifyMentorStudentDailyTaskChange
    {
        public long StudentId { get; set; }
        public List<MentorTask> SystemTask { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class NotifyMentorStudentWeeklyTaskChange
    {
        public long StudentId { get; set; }
        public List<MentorTask> WeeklyTask { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class MentorStudentDailyResetEntry
    {
        public long StudentId { get; set; }
        public List<MentorTask> MentorTask { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class NotifyTeacherDailyReset
    {
        public List<MentorStudentDailyResetEntry> StudentMentorTasks { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class NotifyMentorStudentMonthlyCountUpdate
    {
        public int Count { get; set; }
    }

    [MessagePackObject(true)]
    public class NotifyMentorActivationReward
    {
        public int ItemId { get; set; }
        public int Count { get; set; }
    }
}
