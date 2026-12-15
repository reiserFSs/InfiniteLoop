using MessagePack;

namespace AscNet.Common.MsgPack
{
    public static class RaceFormat
    {
        public const int PointsRace = 1;
        public const int Eliminator = 2;
    }

    public static class RaceGuessState
    {
        // Verified against 7.0 Lua XEnumConst.Race.GuessState (xenumconst.lua).
        public const int WaitOpen = 1;
        public const int GuessSuccess = 2;
        public const int GuessFail = 3;
    }

    public static class RaceTitleType
    {
        // Verified against 7.0 Lua XRaceEnum.TitleType (xraceenum.lua).
        public const int SupportTeam = 1;
        public const int Guess = 2;
        public const int Wear = 3;
    }

    public static class RacePropertyType
    {
        // Verified against 7.0 Lua XEnumConst.Race.PropertyType (xenumconst.lua).
        public const int Rank = 1;
        public const int Times = 2;
        public const int Time = 3;
        public const int Speed = 4;
    }

    [MessagePackObject(true)]
    public class RaceRoundEtcdConfig
    {
        public int Id { get; set; }
        public int TypeId { get; set; }
        public int StartTimeId { get; set; }
        public int CharacterGroupId { get; set; }
        public int PromotionNum { get; set; }
        public List<int> FromRoundIds { get; set; } = new();
        public List<int> Guess { get; set; } = new();
        public int PointGroupId { get; set; }
        public int Seed { get; set; }
        public int MapId { get; set; }
        public long StartTimeLong { get; set; }
    }

    [MessagePackObject(true)]
    public class XRaceTimeLineConfigProtocol
    {
        public int Id { get; set; }
        public int MatchId { get; set; }
        public int Time { get; set; }
        public int Type { get; set; }
        public int CamChangeTime { get; set; }
        public List<int> FollowTarget { get; set; } = new();
        public List<int> LookAtTarget { get; set; } = new();
        public List<float> Position { get; set; } = new();
        public List<float> EulerAngles { get; set; } = new();
        public int CueId { get; set; }
        public int CueBreak { get; set; }
        public string Text { get; set; } = string.Empty;
        public int DamakuID { get; set; }
        public int DamakuCount { get; set; }
    }

    [MessagePackObject(true)]
    public class XRaceTitleInfo
    {
        public int TitleId { get; set; }
        public int Level { get; set; }
    }

    [MessagePackObject(true)]
    public class XRaceTitle
    {
        public XRaceTitleInfo? RaceTeamTitleInfo { get; set; }
        public XRaceTitleInfo? RaceGuessTitleInfo { get; set; }
        public List<XRaceTitleInfo> RaceTitleInfos { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class RaceGuessFinalResult
    {
        public int CharacterId { get; set; }
        public int OtherCharacterId { get; set; }
        public int OptionId { get; set; }
        public int RankParam { get; set; }
        public int SpeedParam { get; set; }
        public int TimeParam { get; set; }
        public int TimesParam { get; set; }
    }

    [MessagePackObject(true)]
    public class RaceRoundGuessInfo
    {
        public int CharacterId { get; set; }
        public int OptionId { get; set; }
        public int GuessState { get; set; } = AscNet.Common.MsgPack.RaceGuessState.WaitOpen;
        public bool IsGain { get; set; }
        public int TaskFinishCount { get; set; }
        public RaceGuessFinalResult? RaceGuessFinalResult { get; set; }
    }

    [MessagePackObject(true)]
    public class RaceRoundPlayerGuessData
    {
        public bool IsSee { get; set; }
        public Dictionary<int, RaceRoundGuessInfo> RaceRoundGuessInfoDict { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class XRaceDataDb
    {
        public int ActivityId { get; set; }
        public Dictionary<int, RaceRoundPlayerGuessData> RoundGuessDict { get; set; } = new();
        public Dictionary<int, RaceRoundGuessInfo> GlobalGuessDict { get; set; } = new();
        public bool IsSeeGlobal { get; set; }
        public bool IsGainSkinReward { get; set; }
        public Dictionary<int, XRaceTitleInfo> TitleDict { get; set; } = new();
        public int WearTeamTitleId { get; set; }
        public int GuessTitleId { get; set; }
        public List<int> WearTitleIds { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class RaceCharacterTrackInfo
    {
        public int CharacterId { get; set; }
        public int RaceId { get; set; }
    }

    [MessagePackObject(true)]
    public class RaceRoundResult
    {
        public int RoundId { get; set; }
        // PointsRace rows: [inRank, charId, cumulativeTimeMs, cumulativePoints, outRank].
        // Eliminator rows: [rank, charId, timeMs].
        public List<List<int>> RankResult { get; set; } = new();
        public int Time { get; set; }
        public List<RaceCharacterTrackInfo> EnterRaceCharacterIds { get; set; } = new();
        public List<int> PromotionCharacterIds { get; set; } = new();
        public List<int> LoseCharacterIds { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class RaceGuessResultEntry
    {
        public int GuessId { get; set; }
        public RaceRoundGuessInfo? PlayerGuessInfo { get; set; }
        public List<RaceGuessFinalResult> ResultGuessResults { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class RaceGuessCharacterSupportInfo
    {
        public int SupportRate { get; set; }
        public Dictionary<int, int> Option2SupportRateDict { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class RaceGuessSupportInfo
    {
        public int GuessId { get; set; }
        public Dictionary<int, RaceGuessCharacterSupportInfo> CharacterSupportDict { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class XRaceRankPlayerInfo
    {
        public long Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string GuildName { get; set; } = string.Empty;
        public int HeadPortraitId { get; set; }
        public int HeadFrameId { get; set; }
        public long Score { get; set; }
        public XRaceTitle? RaceTitle { get; set; }
    }

    [MessagePackObject(true)]
    public class XRaceEventRecord
    {
        public int Id { get; set; }
        public int RaceId { get; set; }
        public bool IsBefore { get; set; }
        public string Title { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Icon { get; set; } = string.Empty;
        public string IconBg { get; set; } = string.Empty;
        // Field name is spelled "Decs" in 7.0 Lua (xracemodel.lua / xuigridracepopupeventrecord*.lua).
        public string Decs { get; set; } = string.Empty;
    }

    [MessagePackObject(true)]
    public class RaceDanmakuRange
    {
        public int RangeId { get; set; }
        public Dictionary<int, int> Counts { get; set; } = new();
    }

    #region Requests and Responses

    [MessagePackObject(true)]
    public class RaceGetMainPlainRequest { }

    [MessagePackObject(true)]
    public class RaceGetMainPlainResponse
    {
        public int Code { get; set; }
        public XRaceDataDb RaceDataDb { get; set; } = new();
        public int RoundId { get; set; }
    }

    [MessagePackObject(true)]
    public class RaceGetAllRoundResultRequest { }

    [MessagePackObject(true)]
    public class RaceGetAllRoundResultResponse
    {
        public int Code { get; set; }
        public Dictionary<int, RaceRoundResult> Results { get; set; } = new();
        public List<RaceCharacterTrackInfo> CurEnterRaceCharacterIds { get; set; } = new();
        public int CurRoundId { get; set; }
    }

    [MessagePackObject(true)]
    public class RaceGuessSingleRoundRequest
    {
        public int GuessId { get; set; }
        public int CharacterId { get; set; }
        public int GuessOpt { get; set; }
    }

    [MessagePackObject(true)]
    public class RaceGuessSingleRoundResponse
    {
        public int Code { get; set; }
        public int GuessId { get; set; }
        public int CharacterId { get; set; }
        public int GuessOpt { get; set; }
    }

    [MessagePackObject(true)]
    public class RaceGuessSingleRoundResultRequest
    {
        public int RoundId { get; set; }
    }

    [MessagePackObject(true)]
    public class RaceGuessSingleRoundResultResponse
    {
        public int Code { get; set; }
        public List<RaceGuessResultEntry> Results { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class RaceGuessSingleRoundGainRewardRequest
    {
        public int RoundId { get; set; }
    }

    [MessagePackObject(true)]
    public class RaceGuessSingleRoundGainRewardResponse
    {
        public int Code { get; set; }
        public int ItemCount { get; set; }
    }

    [MessagePackObject(true)]
    public class RaceGuessGlobalRequest
    {
        public int GuessId { get; set; }
        public int CharacterId { get; set; }
        public int GuessOpt { get; set; }
    }

    [MessagePackObject(true)]
    public class RaceGuessGlobalResponse
    {
        public int Code { get; set; }
        public int GuessId { get; set; }
        public int CharacterId { get; set; }
        public int GuessOpt { get; set; }
    }

    [MessagePackObject(true)]
    public class RaceGuessGlobalResultRequest { }

    [MessagePackObject(true)]
    public class RaceGuessGlobalResultResponse
    {
        public int Code { get; set; }
        public List<RaceGuessResultEntry> Results { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class RaceGuessGlobalGainRewardRequest { }

    [MessagePackObject(true)]
    public class RaceGuessGlobalGainRewardResponse
    {
        public int Code { get; set; }
        public int ItemCount { get; set; }
    }

    [MessagePackObject(true)]
    public class RaceGainSkinRewardRequest { }

    [MessagePackObject(true)]
    public class RaceGainSkinRewardResponse
    {
        public int Code { get; set; }
        public List<RewardGoods> Results { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class RaceCurRoundSupportRateRequest { }

    [MessagePackObject(true)]
    public class RaceCurRoundSupportRateResponse
    {
        public int Code { get; set; }
        public int RoundId { get; set; }
        public List<RaceGuessSupportInfo> RaceGuessSupportInfos { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class RaceGlobalRoundSupportRateRequest { }

    [MessagePackObject(true)]
    public class RaceGlobalRoundSupportRateResponse
    {
        public int Code { get; set; }
        public List<RaceGuessSupportInfo> RaceGuessSupportInfos { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class RaceRankQueryRequest { }

    [MessagePackObject(true)]
    public class RaceRankQueryResponse
    {
        public int Code { get; set; }
        public List<XRaceRankPlayerInfo> RankPlayerInfos { get; set; } = new();
        public XRaceRankPlayerInfo? SelfRankPlayer { get; set; }
        public int SelfRank { get; set; }
        public int TotalCount { get; set; }
    }

    [MessagePackObject(true)]
    public class RaceGuildRankQueryRequest { }

    [MessagePackObject(true)]
    public class RaceGuildRankQueryResponse
    {
        public int Code { get; set; }
        public List<XRaceRankPlayerInfo> RankPlayerInfos { get; set; } = new();
        public XRaceRankPlayerInfo? SelfRankPlayer { get; set; }
        public int SelfRank { get; set; }
        public int TotalCount { get; set; }
    }

    [MessagePackObject(true)]
    public class RaceWearTitleRequest
    {
        public List<int>? TitleIds { get; set; }
    }

    [MessagePackObject(true)]
    public class RaceWearTitleResponse
    {
        public int Code { get; set; }
        public List<int> WearTitleIds { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class RaceGetDanmakuRequest
    {
        public int RoundId { get; set; }
    }

    [MessagePackObject(true)]
    public class RaceGetDanmakuResponse
    {
        public int Code { get; set; }
        public List<RaceDanmakuRange> DanmakuRangeList { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class RaceSendDanmakuRequest
    {
        public int DanmakuId { get; set; }
    }

    [MessagePackObject(true)]
    public class RaceSendDanmakuResponse
    {
        public int Code { get; set; }
    }

    [MessagePackObject(true)]
    public class RaceGetNewsRequest { }

    [MessagePackObject(true)]
    public class RaceGetNewsResponse
    {
        public int Code { get; set; }
        public List<XRaceEventRecord> NewsConfigs { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class RaceRegisterRaceLiveRequest { }

    [MessagePackObject(true)]
    public class RaceRegisterRaceLiveResponse
    {
        public int Code { get; set; }
        public long ServerTimeMs { get; set; }
        public List<object> SectorInfos { get; set; } = new();
        public List<object> RankResults { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class RaceUnregisterRaceLiveRequest { }

    [MessagePackObject(true)]
    public class RaceUnregisterRaceLiveResponse
    {
        public int Code { get; set; }
    }

    [MessagePackObject(true)]
    public class RaceGetRacePlaybackReportHashRequest
    {
        public int RoundId { get; set; }
    }

    [MessagePackObject(true)]
    public class RaceGetRacePlaybackReportHashResponse
    {
        public int Code { get; set; }
        public string ReportHash { get; set; } = string.Empty;
    }

    [MessagePackObject(true)]
    public class RaceGetRacePlaybackRequest
    {
        public int RoundId { get; set; }
        public int FrameIdx { get; set; }
        public int FrameCount { get; set; }
    }

    [MessagePackObject(true)]
    public class RaceGetRacePlaybackResponse
    {
        public int Code { get; set; }
        public object? SectorInfo { get; set; }
    }

    [MessagePackObject(true)]
    public class RaceGetPlaybackRankResultRequest
    {
        public int RoundId { get; set; }
    }

    [MessagePackObject(true)]
    public class RaceGetRacePlaybackRankResultResponse
    {
        public int Code { get; set; }
        public List<List<int>> RankResults { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class RaceTestGetRaceReportRequest
    {
        public string? ReportName { get; set; }
    }

    [MessagePackObject(true)]
    public class RaceTestGetRaceReportResponse
    {
        public int Code { get; set; }
        public object? Report { get; set; }
    }

    #endregion

    #region Server Pushes

    [MessagePackObject(true)]
    public class NotifyRacePlayerDataDb
    {
        public XRaceDataDb RaceDataDb { get; set; } = new();
        public int RoundId { get; set; }
    }

    [MessagePackObject(true)]
    public class NotifyRaceRoundConfig
    {
        public Dictionary<int, RaceRoundEtcdConfig> RaceRoundConfigDict { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class NotifyRaceTimelineConfig
    {
        public Dictionary<int, XRaceTimeLineConfigProtocol> RaceTimelineConfigDict { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class NotifyRaceRoundStart
    {
        public int RoundId { get; set; }
    }

    [MessagePackObject(true)]
    public class NotifyRaceRoundEnd
    {
        public int RoundId { get; set; }
    }

    [MessagePackObject(true)]
    public class NotifyRaceTitleInfo
    {
        public XRaceTitleInfo TitleInfo { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class NotifyRaceTitleWearChange
    {
        public XRaceTitle RaceTitle { get; set; } = new();
    }

    // CRITICAL WIRE CONTRACT: XRaceNetWorkControl:_OnNotifyDanmaku reads data[1] (RoundId) and
    // data[2] (DanmakuRangeList) — integer-keyed MessagePack array, NOT string-keyed map.
    [MessagePackObject]
    public class XRaceNotifyDanmaku
    {
        [Key(0)]
        public int RoundId { get; set; }

        [Key(1)]
        public List<RaceDanmakuRange> DanmakuRangeList { get; set; } = new();
    }

    #endregion
}
