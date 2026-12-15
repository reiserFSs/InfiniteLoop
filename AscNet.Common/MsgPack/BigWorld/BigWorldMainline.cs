using MessagePack;

namespace AscNet.Common.MsgPack
{
    // PGR 7.0.0 BigWorld Mainline (UniverseType = 2) wire contracts,
    // verified against en-7.0/lua xmainlinebw*, xmainlinebwitem*, xbigworldgameplay*, xbigworldalbum*.
#pragma warning disable CS8618

    // XBigWorldAgency:UpdatePlayerData + XMainLineBWGamePlayAgency:OnUpdatePlayerData.
    public partial class BigWorldMainlinePlayerData
    {
        public List<int> BigWorldGuideData { get; set; } = new();
        public List<int> CustomParamMarkData { get; set; } = new();
        public BigWorldFovData FovData { get; set; } = new();
        public List<BigWorldHelpCourseData> BigWorldHelpCourseList { get; set; } = new();
        public Dictionary<int, BigWorldMessageData> BigWorldMessageDict { get; set; } = new();
        public BigWorldTraceQuestData TraceQuestData { get; set; } = new();
    }

    // Login & stage-sync DTOs (XBigWorldGamePlayModel / XMainLineBWRuntimeModel / XMainLineBWMessageModel).
    [MessagePackObject(true)]
    public class BigWorldStageData
    {
        public int StageId { get; set; }
        public bool Passed { get; set; }
        public List<int> CompletedAchievementIds { get; set; } = new();
        public List<int>? PendingCompletedAchievementIds { get; set; }
        public long? LowestPassTime { get; set; }
        public Dictionary<int, List<int>>? CompletedChallengeTaskIds { get; set; }
    }

    [MessagePackObject(true)]
    public class BigWorldMainlineMainData
    {
        public int Id { get; set; }
        public bool IsAchievementGet { get; set; }
        public int TreasureIdx { get; set; }
    }

    [MessagePackObject(true)]
    public class BigWorldMainlineMessageState
    {
        public Dictionary<int, int> MessageState { get; set; } = new();
    }

    // Stage entry & pure AVG story completion (xbigworldgameplayprocess.lua:39, 88).
    [MessagePackObject(true)]
    public class BigWorldEnterStageRequest
    {
        public int ChapterId { get; set; }
        public int StageId { get; set; }
    }

    [MessagePackObject(true)]
    public class BigWorldEnterStageResponse
    {
        public int Code { get; set; }
        public int LevelId { get; set; }
    }

    [MessagePackObject(true)]
    public class BigWorldEnterStoryRequest
    {
        public int StageId { get; set; }
    }

    [MessagePackObject(true)]
    public class BigWorldEnterStoryResponse
    {
        public int Code { get; set; }
    }

    // Stage save management (xmainlinebwagency.lua:298, 507; ChapterId carries MainId).
    [MessagePackObject(true)]
    public class BigWorldMainlineGetStageSaveRequest
    {
        public int ChapterId { get; set; }
    }

    [MessagePackObject(true)]
    public class BigWorldMainlineGetStageSaveResponse
    {
        public int Code { get; set; }
        public int StageId { get; set; }
    }

    [MessagePackObject(true)]
    public class BigWorldMainlineDeleteStageSaveRequest
    {
        public int ChapterId { get; set; }
    }

    [MessagePackObject(true)]
    public class BigWorldMainlineDeleteStageSaveResponse
    {
        public int Code { get; set; }
    }

    // Mainline achievement & treasure rewards (xmainlinebwchaptercontrol.lua:262, 280).
    [MessagePackObject(true)]
    public class BigWorldMainlineReceiveAchievementRequest
    {
        public int MainId { get; set; }
    }

    [MessagePackObject(true)]
    public class BigWorldMainlineReceiveAchievementResponse
    {
        public int Code { get; set; }
        public List<RewardGoods> RewardGoodsList { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class BigWorldMainlineReceiveTreasureRequest
    {
        public int MainId { get; set; }
    }

    [MessagePackObject(true)]
    public class BigWorldMainlineReceiveTreasureResponse
    {
        public int Code { get; set; }
        public int RewardIdx { get; set; }
        public List<RewardGoods> RewardGoodsList { get; set; } = new();
    }

    // Interactive message position read state (xmainlinebwagency.lua:809-810).
    [MessagePackObject(true)]
    public class BigWorldMainlineMessageStateUpdateRequest
    {
        public int Id { get; set; }
        public int State { get; set; }
    }

    [MessagePackObject(true)]
    public class BigWorldMainlineMessageStateUpdateResponse
    {
        public int Code { get; set; }
    }

    // Mainline item bag, temporary in-stage items, and 5 consumable slots (xmainlinebwitemagency.lua).
    [MessagePackObject(true)]
    public class BigWorldMainlineItem
    {
        public int Id { get; set; }
        public int Count { get; set; }
    }

    [MessagePackObject(true)]
    public class BigWorldMainlineTempItem
    {
        public int Id { get; set; }
        public int Count { get; set; }
        public int BaseCount { get; set; }
        public int ExtraTempCount { get; set; }
    }

    [MessagePackObject(true)]
    public class BigWorldMainlineItemBagDataRequest
    {
        public int MainlineId { get; set; }
    }

    [MessagePackObject(true)]
    public class BigWorldMainlineItemBagDataResponse
    {
        public int Code { get; set; }
        public Dictionary<int, BigWorldMainlineItem> ItemDict { get; set; } = new();
        public Dictionary<int, BigWorldMainlineTempItem>? TempItems { get; set; }
        public Dictionary<int, int> ConsumablesSlots { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class BigWorldMainlineConsumablesSlotChangeRequest
    {
        public int LevelId { get; set; }
        public int SlotId { get; set; }
        public int ItemId { get; set; }
    }

    [MessagePackObject(true)]
    public class BigWorldMainlineConsumablesSlotChangeResponse
    {
        public int Code { get; set; }
        public Dictionary<int, int> ConsumablesSlots { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class BigWorldMainlineConsumablesSlotBatchChangeRequest
    {
        public int LevelId { get; set; }
        public Dictionary<int, int>? ConsumablesSlotChanges { get; set; }
    }

    [MessagePackObject(true)]
    public class BigWorldMainlineConsumablesSlotBatchChangeResponse
    {
        public int Code { get; set; }
        public Dictionary<int, int> ConsumablesSlots { get; set; } = new();
    }

    // Mainline album RPCs (xbigworldalbumagency.lua:13-18; UniverseType = 2 isolated bucket).
    [MessagePackObject(true)]
    public class BigWorldMainlineAlbumDataRequest
    {
    }

    [MessagePackObject(true)]
    public class BigWorldMainlineAlbumDataResponse
    {
        public int Code { get; set; }
        public List<BigWorldPhotoData> PhotoDatas { get; set; } = new();
        public Dictionary<int, BigWorldPhotoData> TaskPhotoData { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class BigWorldMainlineAlbumAddPhotoRequest
    {
        public bool IsTaskHidePhoto { get; set; }
        public int PhotoRefId { get; set; }
    }

    [MessagePackObject(true)]
    public class BigWorldMainlineAlbumAddPhotoResponse
    {
        public int Code { get; set; }
        public BigWorldPhotoData? PhotoData { get; set; }
    }

    [MessagePackObject(true)]
    public class BigWorldMainlineAlbumDeletePhotoRequest
    {
        public List<int>? PhotoIds { get; set; }
    }

    [MessagePackObject(true)]
    public class BigWorldMainlineAlbumDeletePhotoResponse
    {
        public int Code { get; set; }
    }

    [MessagePackObject(true)]
    public class BigWorldMainlineAlbumUpdatePhotoRequest
    {
        public int PhotoId { get; set; }
        public string? Remark { get; set; }
    }

    [MessagePackObject(true)]
    public class BigWorldMainlineAlbumUpdatePhotoResponse
    {
        public int Code { get; set; }
    }

    // Server pushes (xbigworldgameplayagency.lua:65-66, xmainlinebwgameplayagency.lua:103-104, xmainlinebwitemagency.lua:19).
    [MessagePackObject(true)]
    public class NotifyBigWorldStageData
    {
        public List<BigWorldStageData> StageList { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class NotifyBigWorldStageFinish
    {
        public int Code { get; set; }
        public int StageId { get; set; }
    }

    [MessagePackObject(true)]
    public class NotifyBigWorldMainlineCompleteAchievement
    {
        public int StageId { get; set; }
        public int AchievementId { get; set; }
    }

    [MessagePackObject(true)]
    public class NotifyBigWorldMainlineHardModeStageFinish
    {
        public int StageId { get; set; }
        public bool IsWin { get; set; }
        public long PassTime { get; set; }
        public List<RewardGoods>? RewardGoodsList { get; set; }
    }

    [MessagePackObject(true)]
    public class NotifyBigWorldMainlineTempItemBagUpdate
    {
        public Dictionary<int, BigWorldMainlineTempItem>? TempItems { get; set; }
        public Dictionary<int, int> ConsumablesSlots { get; set; } = new();
    }

#pragma warning restore CS8618
}
