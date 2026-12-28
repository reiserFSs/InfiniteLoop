using MessagePack;

namespace AscNet.Common.MsgPack;

// DlcRelink 7.0 wire DTOs verified against en-7.0/lua/matrix/xmodule/xdlcrelink/*.

[MessagePackObject(true)]
public sealed class DlcRelinkActivityData
{
    public int ActivityId { get; set; }
    public int FightCharacterId { get; set; }
    public bool FinishedTutorial { get; set; }
    public Dictionary<int, DlcRelinkCharacterData> Characters { get; set; } = new();
    public List<DlcRelinkEquipData> EquipsDatas { get; set; } = new();
    public Dictionary<int, DlcRelinkEquipMarkSettingData> EquipsMarkSettingDatas { get; set; } = new();
    public Dictionary<int, DlcRelinkLevelInfo> LevelDict { get; set; } = new();
    public List<int> EmojiWheelIds { get; set; } = new();
    public Dictionary<int, DlcRelinkEquipPreset> EquipPresetSets { get; set; } = new();
    public int CasualDropUpTimesUsed { get; set; }
    public int RankDropUpTimesUsed { get; set; }
    public Dictionary<int, DlcRelinkItemData> RelinkItemDatas { get; set; } = new();
    public int FinalRankingId { get; set; }
    public int FinalRankingHistoryMaxRankId { get; set; }
    public int FinalRankingScore { get; set; }
    public int FinalRankingProtectNum { get; set; }
    public List<DlcRelinkFinalRankingRankTeamInfo> FinalRankingTopRankTeamInfoList { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class DlcRelinkCharacterData
{
    public int CharacterId { get; set; }
    public int StyleType { get; set; }
    public int Level { get; set; } = 1;
    public long Exp { get; set; }
    public int TotalTalentPoint { get; set; }
    public Dictionary<int, DlcRelinkCharacterPassInfo> CharacterStyleTypePassInfoDict { get; set; } = new();
    public Dictionary<int, long> Equip { get; set; } = new();
    public Dictionary<int, DlcRelinkTalentTreeData> TalentTreeDataDict { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class DlcRelinkCharacterPassInfo
{
    public int CharacterId { get; set; }
    public int StyleType { get; set; }
    public Dictionary<int, int> LevelAndPassCountDict { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class DlcRelinkTalentTreeData
{
    public int TreeId { get; set; }
    public int UsedTalentPoints { get; set; }
    public Dictionary<int, DlcRelinkTalentData> Talents { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class DlcRelinkTalentData
{
    public int TalentId { get; set; }
    public int Level { get; set; }
    public int State { get; set; }
    public int UsedPoints { get; set; }
    public byte[]? PaidCostBitmap { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkItemData
{
    public int Id { get; set; }
    public int Count { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkEquipData
{
    public long Uid { get; set; }
    public bool IsLocked { get; set; }
    public bool IsDiscarded { get; set; }
    public int TemplateId { get; set; }
    public int EquipAbility { get; set; }
    public List<DlcRelinkEquipAttribute> MainFactors { get; set; } = new();
    public Dictionary<int, DlcRelinkEquipAttributeSlot> AttributeSlots { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class DlcRelinkEquipAttribute
{
    public int FactorId { get; set; }
    public int Level { get; set; }
    public int EquipTemplate { get; set; }
    public bool IsActive { get; set; } = true;
    public List<DlcRelinkEquipAttribute> SecondFactors { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class DlcRelinkEquipAttributeSlot
{
    public List<DlcRelinkEquipAttribute> Attributes { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class DlcRelinkLevelInfo
{
    public int Level { get; set; }
    public bool FirstPass { get; set; }
    public int Score { get; set; }
    public int GoodFinishTime { get; set; }
    public int PassCount { get; set; }
    public int FightTimes { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkEquipPreset
{
    public Dictionary<int, long> Slot2EquipUid { get; set; } = new();
    public string Name { get; set; } = string.Empty;
}

[MessagePackObject(true)]
public sealed class DlcRelinkEquipMarkSettingData
{
    public int EquipTypes { get; set; }
    public int QualityTypes { get; set; }
    public List<int> FactorIds { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class DlcRelinkEquipModRuleSetting
{
    public int RuleType { get; set; }
    public int EquipType { get; set; }
    public int EquipQuality { get; set; }
    public List<int>? EquipFactorIds { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkAbsorbEquipInfo
{
    public long EquipUid { get; set; }
    public List<int>? InheritSlotsIndex { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkRewardGoods
{
    public RewardGoods? RewardGoods { get; set; }
    public long EquipUid { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkFinalRankingRankPlayerInfo
{
    public long PlayerId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int CharacterId { get; set; }
    public int StyleType { get; set; }
    public int HeadPortraitId { get; set; }
    public int HeadFrameId { get; set; }
    public int TeamId { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkFinalRankingRankTeamInfo
{
    public string MemberKey { get; set; } = string.Empty;
    public long Score { get; set; }
    public List<DlcRelinkFinalRankingRankPlayerInfo> PlayerInfos { get; set; } = new();
    public int ChallengeRankId { get; set; }
    public int FinishTime { get; set; }
    public long RecordTime { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkFinalRankingNode
{
    public int NodeId { get; set; }
    public int LevelId { get; set; }
    public int OrderIndex { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkFinalRankingVoteItem
{
    public int NodeId { get; set; }
    public int OrderIndex { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkFinalRankingSettleResult
{
    public int BeforeRankId { get; set; }
    public int AfterRankId { get; set; }
    public int BeforeScore { get; set; }
    public int AfterScore { get; set; }
    public bool IsProtectTriggered { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkPlayerSettleResult
{
    public long PlayerId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int HeadPortraitId { get; set; }
    public int HeadFrameId { get; set; }
    public int EquLevel { get; set; }
    public int TalentScore { get; set; }
    public int TotalScore { get; set; }
    public int Score { get; set; }
    public int IncrExp { get; set; }
    public Dictionary<int, bool> BattleTitle { get; set; } = new();
    public int StyleType { get; set; }
    public int CharacterId { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkSettleResult
{
    public List<DlcRelinkPlayerSettleResult> SettleResults { get; set; } = new();
    public List<DlcRelinkRewardGoods> RewardGoodsList { get; set; } = new();
    public bool IsNewRecord { get; set; }
    public DlcRelinkFinalRankingSettleResult? FinalRankingSettle { get; set; }
}

// ---- Requests & Responses ----

[MessagePackObject(true)]
public sealed class DlcRelinkSwitchStyleTypeRequest
{
    public int CharacterId { get; set; }
    public int StyleType { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkSwitchStyleTypeResponse
{
    public int Code { get; set; }
    public int CharacterId { get; set; }
    public int StyleType { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkSwitchBattleCharacterRequest
{
    public int Id { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkSwitchBattleCharacterResponse
{
    public int Code { get; set; }
    public int CharacterId { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkSetEmojiWheelRequest
{
    public List<int>? EmojiWheelIds { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkSetEmojiWheelResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkUseExpBooksRequest
{
    public int CharacterId { get; set; }
    public Dictionary<int, int>? ExpBooks { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkUseExpBooksResponse
{
    public int Code { get; set; }
    public int NewLevel { get; set; }
    public int GainedTalentPoint { get; set; }
    public Dictionary<int, int> ReturnedBooks { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class DlcRelinkWearEquipRequest
{
    public int CharacterId { get; set; }
    public int SlotIndex { get; set; }
    public long EquipUid { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkWearEquipResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkWearMultiEquipRequest
{
    public int CharacterId { get; set; }
    public Dictionary<int, long>? SlotId2EquipUid { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkWearMultiEquipResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkUnwearEquipRequest
{
    public int CharacterId { get; set; }
    public int SlotIndex { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkUnwearEquipResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkLockEquipRequest
{
    public long EquipUid { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkLockEquipResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkUnlockEquipRequest
{
    public long EquipUid { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkUnlockEquipResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkSetEquipModRuleRequest
{
    public List<DlcRelinkEquipModRuleSetting>? Settings { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkSetEquipModRuleResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkEquipDiscardSignRequest
{
    public long EquipUid { get; set; }
    public bool Sign { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkEquipDiscardSignResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkRecordEquipPresetRequest
{
    public Dictionary<int, long>? EquipPreset { get; set; }
    public int EquipPresetId { get; set; }
    public string? Name { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkRecordEquipPresetResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkDeleteEquipPresetRequest
{
    public int EquipPresetId { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkDeleteEquipPresetResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkUseEquipPresetRequest
{
    public int EquipPresetId { get; set; }
    public int CharacterId { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkUseEquipPresetResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkPinEquipPresetRequest
{
    public int EquipPresetId { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkPinEquipPresetResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkEquipComposeRequest
{
    public int ComposeId { get; set; }
    public int Count { get; set; }
    public int SelectedFactorId { get; set; }
    public int EquipType { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkEquipComposeResponse
{
    public int Code { get; set; }
    public List<DlcRelinkRewardGoods> EquipRewardGoodsList { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class DlcRelinkEquipBreakRequest
{
    public List<long>? EquipUidList { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkEquipBreakResponse
{
    public int Code { get; set; }
    public List<DlcRelinkRewardGoods> BreakRewardGoodsList { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class DlcRelinkEquipAbsorbRequest
{
    public long EquipUid { get; set; }
    public int MaterialId { get; set; }
    public List<DlcRelinkAbsorbEquipInfo>? AbsorbEquipList { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkEquipAbsorbResponse
{
    public int Code { get; set; }
    public DlcRelinkEquipData? EquipData { get; set; }
    public List<DlcRelinkEquipAttributeSlot> NewFactorSlots { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class DlcRelinkEquipRemoveFactorRequest
{
    public long Uid { get; set; }
    public int SlotId { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkEquipRemoveFactorResponse
{
    public int Code { get; set; }
    public DlcRelinkEquipData? EquipData { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkActivateTalentRequest
{
    public int CharacterId { get; set; }
    public int StyleType { get; set; }
    public int TalentId { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkActivateTalentResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkDeactivateTalentRequest
{
    public int CharacterId { get; set; }
    public int StyleType { get; set; }
    public int TalentId { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkDeactivateTalentResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkOneKeyUpgradeTalentRequest
{
    public int CharacterId { get; set; }
    public int StyleType { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkOneKeyUpgradeTalentResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkOneKeyResetTalentRequest
{
    public int CharacterId { get; set; }
    public int StyleType { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkOneKeyResetTalentResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkSetMatchSubModeRequest
{
    public int SubMode { get; set; }
    public List<int>? PreferredLevelIds { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkSetMatchSubModeResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkCreateRoomAndSetMatchSubModeRequest
{
    public int SubMode { get; set; }
    public List<int>? PreferredLevelIds { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkCreateRoomAndSetMatchSubModeResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkQuitAndCreateRoomRequest
{
}

[MessagePackObject(true)]
public sealed class DlcRelinkQuitAndCreateRoomResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkSetNeedMatchTeammateRequest
{
    public bool Enable { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkSetNeedMatchTeammateResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkCasualPrepConfirmRequest
{
    public bool Confirm { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkCasualPrepConfirmResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkFinalRankingQueryRankRequest
{
}

[MessagePackObject(true)]
public sealed class DlcRelinkFinalRankingQueryRankResponse
{
    public int Code { get; set; }
    public int TotalCount { get; set; }
    public List<DlcRelinkFinalRankingRankTeamInfo> RankTeamInfos { get; set; } = new();
    public DlcRelinkFinalRankingRankTeamInfo? SelfTopRankTeamInfos { get; set; }
    public int SelfRank { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkFinalRankingVoteOrderRequest
{
    public List<DlcRelinkFinalRankingVoteItem>? Votes { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkFinalRankingVoteOrderResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkFinalRankingSkipVoteRequest
{
}

[MessagePackObject(true)]
public sealed class DlcRelinkFinalRankingSkipVoteResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkFinalRankingPrepConfirmRequest
{
    public bool Confirm { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkFinalRankingPrepConfirmResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkFinalRankingSetExactMatchRequest
{
    public bool Enable { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkFinalRankingSetExactMatchResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkLikeRequest
{
    public long PlayerId { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRelinkLikeResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRoomAnnounceRecruitRequest
{
    public string? Title { get; set; }
    public List<int>? ChannelList { get; set; }
    public int AbilityLimit { get; set; }
    public int SubMode { get; set; }
    public int PreferredLevelId { get; set; }
}

[MessagePackObject(true)]
public sealed class DlcRoomAnnounceRecruitResponse
{
    public int Code { get; set; }
    public List<int> ChannelList { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class DlcRoomAnnounceRecruitActRequest
{
}

[MessagePackObject(true)]
public sealed class DlcRoomAnnounceRecruitActResponse
{
    public int Code { get; set; }
}

// ---- Server Pushes ----

[MessagePackObject(true)]
public sealed class NotifyDlcRelinkData
{
    public DlcRelinkActivityData DlcRelinkData { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class NotifyDlcRelinkNewEquip
{
    public List<DlcRelinkEquipData> EquipDatas { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class NotifyDlcRelinkRemoveEquip
{
    public List<long> EquipUids { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class NotifyDlcRelinkEquipPreset
{
    public Dictionary<int, DlcRelinkEquipPreset> EquipPresetSets { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class NotifyDlcRelinkCharacterData
{
    public List<DlcRelinkCharacterData> Character { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class NotifyDlcRelinkDailyReset
{
}

[MessagePackObject(true)]
public sealed class DlcRelinkLikeNotify
{
    public long FromPlayerId { get; set; }
    public long TargetPlayerId { get; set; }
}

[MessagePackObject(true)]
public sealed class NotifyDlcRelinkItem
{
    public Dictionary<int, int> ChangedItems { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class NotifyDlcRelinkTalentTreeData
{
    public int CharacterId { get; set; }
    public int StyleType { get; set; }
    public DlcRelinkTalentTreeData TalentTreeData { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class NotifyDlcRelinkFinalRankingStart
{
    public int ChallengeRankId { get; set; }
    public List<DlcRelinkFinalRankingNode> Nodes { get; set; } = new();
    public long VoteStartTime { get; set; }
}

[MessagePackObject(true)]
public sealed class NotifyDlcRelinkFinalRankingEnterPrep
{
    public int ChallengeRankId { get; set; }
    public List<DlcRelinkFinalRankingNode> Nodes { get; set; } = new();
    public long PrepStartTime { get; set; }
    public long LockTime { get; set; }
    public long PrepEndTime { get; set; }
}

[MessagePackObject(true)]
public sealed class NotifyDlcRelinkFinalRankingData
{
    public int FinalRankingId { get; set; }
    public int FinalRankingScore { get; set; }
    public int FinalRankingProtectNum { get; set; }
}

[MessagePackObject(true)]
public sealed class NotifyDlcRelinkCasualEnterPrep
{
    public long PrepStartTime { get; set; }
    public long LockTime { get; set; }
    public long PrepEndTime { get; set; }
}

[MessagePackObject(true)]
public sealed class NotifyDlcRelinkFinalRankingPrepConfirmChange
{
    public List<long> ConfirmedPlayerIds { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class NotifyDlcRelinkCasualPrepConfirmChange
{
    public List<long> ConfirmedPlayerIds { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class NotifyDlcRelinkFinalRankingPrepLock
{
    public long LockTime { get; set; }
    public long PrepEndTime { get; set; }
}

[MessagePackObject(true)]
public sealed class NotifyDlcRelinkCasualPrepLock
{
    public long LockTime { get; set; }
    public long PrepEndTime { get; set; }
}

[MessagePackObject(true)]
public sealed class NotifyDlcRelinkSetSubMode
{
    public int SubMode { get; set; }
    public List<int> PreferredLevelIds { get; set; } = new();
}

[MessagePackObject(true)]
public sealed class NotifyDlcRelinkFinalRankingExactMatchChanged
{
    public bool Enable { get; set; }
    public int Reason { get; set; }
}

[MessagePackObject(true)]
public sealed class NotifyDlcRelinkNeedMatchTeammateChanged
{
    public bool Enable { get; set; }
}
