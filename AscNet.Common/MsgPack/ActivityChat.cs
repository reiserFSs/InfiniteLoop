using MessagePack;

namespace AscNet.Common.MsgPack
{
    [MessagePackObject(true)]
    public class JoinActivityChatChannelRequest
    {
        public int GroupId { get; set; }
        public string? ChannelId { get; set; }
    }

    [MessagePackObject(true)]
    public class JoinActivityChatChannelResponse
    {
        public int Code { get; set; }
        public string ChannelId { get; set; } = string.Empty;
    }

    [MessagePackObject(true)]
    public class LeaveActivityChatChannelRequest
    {
        public string? ChannelId { get; set; }
    }

    [MessagePackObject(true)]
    public class LeaveActivityChatChannelResponse
    {
        public int Code { get; set; }
    }

    [MessagePackObject(true)]
    public class ActivityChatData
    {
        public int MessageId { get; set; }
        public int ChannelType { get; set; }
        public int MsgType { get; set; }
        public long SenderId { get; set; }
        public int Icon { get; set; }
        public int HeadFrameId { get; set; }
        public string NickName { get; set; } = string.Empty;
        public long TargetId { get; set; }
        public long CreateTime { get; set; }
        public string? Content { get; set; }
        public string? CustomContent { get; set; }
        public int GiftId { get; set; }
        public int GiftCount { get; set; }
        public int GiftStatus { get; set; }
        public bool IsRead { get; set; }
        public int CurrMedalId { get; set; }
        public object? BabelTowerTitleInfo { get; set; }
        public int GuildRankLevel { get; set; }
        public string GuildName { get; set; } = string.Empty;
        public int MentorType { get; set; }
        public int CollectWordId { get; set; }
        public int NameplateId { get; set; }
        public int ChatBoardId { get; set; }
        public string? ChannelId { get; set; }
        public XRaceTitle? RaceTitle { get; set; }
    }

    [MessagePackObject(true)]
    public class ActivitySendChatRequest
    {
        public ActivityChatData? ChatData { get; set; }
        public List<long>? TargetIdList { get; set; }
    }

    [MessagePackObject(true)]
    public class ActivitySendChatResponse
    {
        public int Code { get; set; }
        public long RefreshTime { get; set; }
        public ActivityChatData? ChatData { get; set; }
    }

    [MessagePackObject(true)]
    public class NotifyActivityChat
    {
        public string ChannelId { get; set; } = string.Empty;
        public List<ActivityChatData> ChatMessages { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class NotifyActivityChatChannelClose
    {
        public string ChannelId { get; set; } = string.Empty;
    }
}
