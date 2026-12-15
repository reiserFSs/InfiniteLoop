using AscNet.Common.Database;
using AscNet.Common.Database.Models;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.client.race;
using AscNet.Table.V2.share.chat;
using AscNet.Table.V2.share.race;
using MessagePack;
using MongoDB.Bson;
using MongoDB.Driver;
using Newtonsoft.Json.Linq;

namespace AscNet.Test;

internal partial class Program
{
    private static void ValidateRaceCompatibility()
    {
        Func<DateTimeOffset> previousClock = RaceModule.UtcNow;
        try
        {
            RaceModule.ResetTransientStateForTests();
            ActivityChatModule.ResetForTests();

            ValidateRaceTablesAndScheduleFixture();
            ValidateRaceLoginAndRoundProgression();
            ValidateRaceSingleRoundGuessAndRewards();
            ValidateRaceSeasonRolloverAndPayout();
            ValidateRaceGlobalGuessTitlesAndSkinBoundary();
            ValidateRaceRankingsNewsAndDanmakuWire();
            ValidateActivityChatLifecycleAndBroadcast();

            Console.WriteLine("Race & ActivityChat compatibility: login pushes, schedule/results, guesses/rewards, titles, rankings, integer-keyed danmaku, activity chat broadcast, and BSON reload passed.");
        }
        finally
        {
            RaceModule.UtcNow = previousClock;
            RaceModule.ResetTransientStateForTests();
            ActivityChatModule.ResetForTests();
        }
    }

    private static void ValidateRaceTablesAndScheduleFixture()
    {
        List<RaceActivityTable> activities = TableReaderV2.Parse<RaceActivityTable>();
        List<RaceRoundClientTable> rounds = TableReaderV2.Parse<RaceRoundClientTable>();
        List<RaceTimelineTable> timelines = TableReaderV2.Parse<RaceTimelineTable>();
        List<RaceTitleTable> titles = TableReaderV2.Parse<RaceTitleTable>();
        List<ChatActivityChannelTable> chatChannels = TableReaderV2.Parse<ChatActivityChannelTable>();

        AssertEqual(1, activities.Count, "RaceActivity row count");
        AssertEqual(2, activities[0].Id, "RaceActivity.Id");
        AssertEqual(50950, activities[0].TimeId, "RaceActivity.TimeId");
        AssertEqual(97068, activities[0].ItemId, "RaceActivity.ItemId");
        AssertEqual(6, activities[0].TitleWearLimit, "RaceActivity.TitleWearLimit");
        AssertEqual(1, activities[0].ChatGroupId, "RaceActivity.ChatGroupId");
        AssertEqual(11, rounds.Count, "RaceRoundClient 11 rounds");
        AssertEqual(true, timelines.Count > 100, "RaceTimeline rows loaded");
        AssertEqual(true, titles.Any(t => t.Type == RaceTitleType.Wear), "RaceTitle manual wear titles exist");
        AssertEqual(2, chatChannels.Count, "ChatActivityChannel Race1/Race2 count");

        DateTimeOffset anchor = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        List<TimeLimitCtrlConfigList> limits = RaceModule.BuildTimeLimits(anchor).ToList();
        AssertEqual(true, limits.Any(l => l.Id == 50950 && l.StartTime <= anchor.ToUnixTimeSeconds() && l.EndTime > anchor.ToUnixTimeSeconds()),
            "BuildTimeLimits covers TimeId 50950");

        Dictionary<int, RaceRoundEtcdConfig> etcd = RaceModule.BuildRoundConfigs(anchor);
        AssertEqual(11, etcd.Count, "Etcd round configs cover all 11 rounds");
        AssertEqual(RaceFormat.PointsRace, etcd[1].TypeId, "Round 1 is PointsRace");
        AssertEqual(RaceFormat.Eliminator, etcd[9].TypeId, "Round 9 is Eliminator");
        AssertEqual(RaceFormat.Eliminator, etcd[11].TypeId, "Round 11 is Grand Final Eliminator");
        AssertEqual(1, etcd[11].PromotionNum, "Grand Final promotes 1 champion");
    }

    private static void ValidateRaceLoginAndRoundProgression()
    {
        DateTimeOffset baseAnchor = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        (long seasonStart, _) = RaceModule.GetSeasonWindow(baseAnchor);
        DateTimeOffset round1GuessTime = DateTimeOffset.FromUnixTimeSeconds(seasonStart + 60);
        RaceModule.UtcNow = () => round1GuessTime;

        using RaceTestActor actor = new("login-progression");
        RaceModule.SendLoginNotifies(actor.Session);

        List<Packet.Push> loginPushes =
        [
            actor.ReadPush("NotifyRaceRoundConfig"),
            actor.ReadPush("NotifyRaceTimelineConfig"),
            actor.ReadPush("NotifyRacePlayerDataDb")
        ];
        AssertEqual(nameof(NotifyRaceRoundConfig), loginPushes[0].Name, "Login push 1 is NotifyRaceRoundConfig");
        AssertEqual(nameof(NotifyRaceTimelineConfig), loginPushes[1].Name, "Login push 2 is NotifyRaceTimelineConfig");
        AssertEqual(nameof(NotifyRacePlayerDataDb), loginPushes[2].Name, "Login push 3 is NotifyRacePlayerDataDb");

        NotifyRaceRoundConfig roundConfigPush = MessagePackSerializer.Deserialize<NotifyRaceRoundConfig>(loginPushes[0].Content);
        AssertEqual(11, roundConfigPush.RaceRoundConfigDict.Count, "Login round config count");

        NotifyRaceTimelineConfig timelinePush = MessagePackSerializer.Deserialize<NotifyRaceTimelineConfig>(loginPushes[1].Content);
        AssertEqual(TableReaderV2.Parse<RaceTimelineTable>().Count, timelinePush.RaceTimelineConfigDict.Count, "Login timeline config count");

        NotifyRacePlayerDataDb playerDbPush = MessagePackSerializer.Deserialize<NotifyRacePlayerDataDb>(loginPushes[2].Content);
        AssertEqual(2, playerDbPush.RaceDataDb.ActivityId, "Login player db ActivityId");
        AssertEqual(1, playerDbPush.RoundId, "Login player db RoundId at round 1 guess window");

        // Explicit RaceGetMainPlainRequest at Round 1 guess window.
        RaceGetMainPlainResponse mainPlain = actor.CallTyped<RaceGetMainPlainResponse>(
            nameof(RaceGetMainPlainRequest), new RaceGetMainPlainRequest(), expectedCode: 0);
        AssertEqual(2, mainPlain.RaceDataDb.ActivityId, "RaceGetMainPlain ActivityId");
        AssertEqual(1, mainPlain.RoundId, "RaceGetMainPlain RoundId");

        // Distinct input 1: Round 1 open (0 finished results).
        RaceGetAllRoundResultResponse earlyResults = actor.CallTyped<RaceGetAllRoundResultResponse>(
            nameof(RaceGetAllRoundResultRequest), new RaceGetAllRoundResultRequest(), expectedCode: 0);
        AssertEqual(1, earlyResults.CurRoundId, "Early CurRoundId");
        AssertEqual(0, earlyResults.Results.Count, "Early finished round count");
        AssertEqual(true, earlyResults.CurEnterRaceCharacterIds.Count >= 6, "Early current round participants");

        // Distinct input 2: After Round 1 finishes (Round 1 finished with 5-column PointsRace RankResult; Round 2 current).
        long round1End = roundConfigPush.RaceRoundConfigDict[1].StartTimeLong + 3600;
        RaceModule.UtcNow = () => DateTimeOffset.FromUnixTimeSeconds(round1End);
        RaceGetAllRoundResultResponse midResults = actor.CallTyped<RaceGetAllRoundResultResponse>(
            nameof(RaceGetAllRoundResultRequest), new RaceGetAllRoundResultRequest(), expectedCode: 0);
        AssertEqual(2, midResults.CurRoundId, "Mid CurRoundId");
        AssertEqual(1, midResults.Results.Count, "Mid finished round count");
        AssertEqual(true, midResults.Results.ContainsKey(1), "Round 1 present in finished results");
        AssertEqual(5, midResults.Results[1].RankResult[0].Count, "PointsRace RankResult row has 5 elements");

        // Distinct input 3: After Round 11 finishes (all 11 finished; CurRoundId == -1; Eliminator 3-column rows).
        long afterFinal = roundConfigPush.RaceRoundConfigDict[11].StartTimeLong + 3600;
        RaceModule.UtcNow = () => DateTimeOffset.FromUnixTimeSeconds(afterFinal);
        RaceGetAllRoundResultResponse endResults = actor.CallTyped<RaceGetAllRoundResultResponse>(
            nameof(RaceGetAllRoundResultRequest), new RaceGetAllRoundResultRequest(), expectedCode: 0);
        AssertEqual(-1, endResults.CurRoundId, "All-finished CurRoundId == -1");
        AssertEqual(11, endResults.Results.Count, "All 11 rounds finished");
        AssertEqual(3, endResults.Results[11].RankResult[0].Count, "Grand Final Eliminator RankResult row has 3 elements");
        AssertEqual(1, endResults.Results[11].PromotionCharacterIds.Count, "Grand Final has 1 champion");
    }

    private static void ValidateRaceSingleRoundGuessAndRewards()
    {
        DateTimeOffset baseAnchor = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        (long seasonStart, _) = RaceModule.GetSeasonWindow(baseAnchor);
        Dictionary<int, RaceRoundEtcdConfig> etcd = RaceModule.BuildRoundConfigs(baseAnchor);

        // First peek at round 1 deterministic winners by jumping past round 1 with a scout actor.
        RaceModule.UtcNow = () => DateTimeOffset.FromUnixTimeSeconds(etcd[1].StartTimeLong + 3600);
        int winningCharId;
        int losingCharId;
        int winningTeamOpt;
        using (RaceTestActor scout = new("round1-scout"))
        {
            RaceGuessSingleRoundResultResponse scoutResult = scout.CallTyped<RaceGuessSingleRoundResultResponse>(
                nameof(RaceGuessSingleRoundResultRequest),
                new RaceGuessSingleRoundResultRequest { RoundId = 1 },
                expectedCode: 0);

            RaceGuessResultEntry charEntry = scoutResult.Results.Single(r => r.GuessId == 1001);
            winningCharId = charEntry.ResultGuessResults[0].CharacterId;
            RaceGuessResultEntry teamEntry = scoutResult.Results.Single(r => r.GuessId == 1002);
            winningTeamOpt = teamEntry.ResultGuessResults[0].OptionId;

            RaceGetAllRoundResultResponse scoutRounds = scout.CallTyped<RaceGetAllRoundResultResponse>(
                nameof(RaceGetAllRoundResultRequest), new RaceGetAllRoundResultRequest(), expectedCode: 0);
            losingCharId = scoutRounds.Results[1].EnterRaceCharacterIds
                .Select(t => t.CharacterId)
                .First(id => id != winningCharId);
        }

        // Now rewind to Round 1 guess window for two distinct players (winner vs loser).
        RaceModule.UtcNow = () => DateTimeOffset.FromUnixTimeSeconds(seasonStart + 60);
        using RaceTestActor winner = new("round1-winner");
        using RaceTestActor loser = new("round1-loser");

        // Failure boundaries while round 1 is still open.
        winner.CallTyped<RaceGuessSingleRoundResultResponse>(
            nameof(RaceGuessSingleRoundResultRequest),
            new RaceGuessSingleRoundResultRequest { RoundId = 1 },
            expectedCode: 20320005); // RaceRoundNotEnd
        winner.CallTyped<RaceGuessSingleRoundResponse>(
            nameof(RaceGuessSingleRoundRequest),
            new RaceGuessSingleRoundRequest { GuessId = 99999, CharacterId = winningCharId, GuessOpt = 0 },
            expectedCode: 20320014); // RaceGuessIdNotConfig
        winner.CallTyped<RaceGuessSingleRoundResponse>(
            nameof(RaceGuessSingleRoundRequest),
            new RaceGuessSingleRoundRequest { GuessId = 1001, CharacterId = 36, GuessOpt = 0 }, // char 36 not in Group 1
            expectedCode: 20320033); // RaceSelectCharacterError
        winner.CallTyped<RaceGuessSingleRoundResponse>(
            nameof(RaceGuessSingleRoundRequest),
            new RaceGuessSingleRoundRequest { GuessId = 1002, CharacterId = 0, GuessOpt = 999999 },
            expectedCode: 20320022); // RaceGuessNotExistOpt

        // Valid guesses: winner picks winning racer + winning team; loser picks losing racer + losing team.
        int losingTeamOpt = winningTeamOpt == 100201 ? 100202 : 100201;

        RaceGuessSingleRoundResponse winCharResp = winner.CallTyped<RaceGuessSingleRoundResponse>(
            nameof(RaceGuessSingleRoundRequest),
            new RaceGuessSingleRoundRequest { GuessId = 1001, CharacterId = winningCharId, GuessOpt = 0 },
            expectedCode: 0);
        AssertEqual(winningCharId, winCharResp.CharacterId, "Winner character guess echoed");
        AssertEqual(true, winner.Pushes.Any(p => p.Name == nameof(NotifyRaceTitleInfo)), "Character supporter title pushed");

        RaceGuessSingleRoundResponse winTeamResp = winner.CallTyped<RaceGuessSingleRoundResponse>(
            nameof(RaceGuessSingleRoundRequest),
            new RaceGuessSingleRoundRequest { GuessId = 1002, CharacterId = 0, GuessOpt = winningTeamOpt },
            expectedCode: 0);
        AssertEqual(winningTeamOpt, winTeamResp.GuessOpt, "Winner team guess echoed");
        AssertEqual(true, winner.Pushes.Any(p => p.Name == nameof(NotifyRaceTitleWearChange)), "Team title auto-wear pushed");

        loser.CallTyped<RaceGuessSingleRoundResponse>(
            nameof(RaceGuessSingleRoundRequest),
            new RaceGuessSingleRoundRequest { GuessId = 1001, CharacterId = losingCharId, GuessOpt = 0 },
            expectedCode: 0);
        loser.CallTyped<RaceGuessSingleRoundResponse>(
            nameof(RaceGuessSingleRoundRequest),
            new RaceGuessSingleRoundRequest { GuessId = 1002, CharacterId = 0, GuessOpt = losingTeamOpt },
            expectedCode: 0);

        // Support rate query: verify CharacterSupportDict uses non-zero char keys for 1001 and key 0 Option2SupportRateDict for 1002.
        RaceCurRoundSupportRateResponse support = winner.CallTyped<RaceCurRoundSupportRateResponse>(
            nameof(RaceCurRoundSupportRateRequest), new RaceCurRoundSupportRateRequest(), expectedCode: 0);
        AssertEqual(1, support.RoundId, "Support rate RoundId");
        RaceGuessSupportInfo charSupport = support.RaceGuessSupportInfos.Single(s => s.GuessId == 1001);
        AssertEqual(false, charSupport.CharacterSupportDict.ContainsKey(0), "Character guess support has no key 0");
        AssertEqual(100, charSupport.CharacterSupportDict.Values.Sum(v => v.SupportRate), "Character support rates sum to 100");
        RaceGuessSupportInfo teamSupport = support.RaceGuessSupportInfos.Single(s => s.GuessId == 1002);
        AssertEqual(true, teamSupport.CharacterSupportDict.ContainsKey(0), "Team guess support uses key 0");
        AssertEqual(100, teamSupport.CharacterSupportDict[0].Option2SupportRateDict.Values.Sum(), "Team option support sums to 100");

        // Advance clock into Round 1 live window -> guessing rejected with RaceGuessTimeEnd (20320008).
        RaceModule.UtcNow = () => DateTimeOffset.FromUnixTimeSeconds(etcd[1].StartTimeLong + 5);
        winner.CallTyped<RaceGuessSingleRoundResponse>(
            nameof(RaceGuessSingleRoundRequest),
            new RaceGuessSingleRoundRequest { GuessId = 1001, CharacterId = winningCharId, GuessOpt = 0 },
            expectedCode: 20320008);

        // Advance clock past Round 1 finish -> evaluate results and claim rewards.
        RaceModule.UtcNow = () => DateTimeOffset.FromUnixTimeSeconds(etcd[1].StartTimeLong + 3600);
        RaceGuessSingleRoundResultResponse winResult = winner.CallTyped<RaceGuessSingleRoundResultResponse>(
            nameof(RaceGuessSingleRoundResultRequest),
            new RaceGuessSingleRoundResultRequest { RoundId = 1 },
            expectedCode: 0);
        AssertEqual(RaceGuessState.GuessSuccess, winResult.Results.Single(r => r.GuessId == 1001).PlayerGuessInfo!.GuessState,
            "Winner char guess state is GuessSuccess (2)");
        AssertEqual(RaceGuessState.GuessSuccess, winResult.Results.Single(r => r.GuessId == 1002).PlayerGuessInfo!.GuessState,
            "Winner team guess state is GuessSuccess (2)");

        RaceGuessSingleRoundResultResponse loseResult = loser.CallTyped<RaceGuessSingleRoundResultResponse>(
            nameof(RaceGuessSingleRoundResultRequest),
            new RaceGuessSingleRoundResultRequest { RoundId = 1 },
            expectedCode: 0);
        AssertEqual(RaceGuessState.GuessFail, loseResult.Results.Single(r => r.GuessId == 1001).PlayerGuessInfo!.GuessState,
            "Loser char guess state is GuessFail (3)");

        int raceCurrencyId = TableReaderV2.Parse<AscNet.Table.V2.share.race.RaceActivityTable>().Single().ItemId;
        long beforeCurrency = winner.CurrencyCount(raceCurrencyId);
        RaceGuessSingleRoundGainRewardResponse claimResp = winner.CallTyped<RaceGuessSingleRoundGainRewardResponse>(
            nameof(RaceGuessSingleRoundGainRewardRequest),
            new RaceGuessSingleRoundGainRewardRequest { RoundId = 1 },
            expectedCode: 0);
        AssertEqual(1500, claimResp.ItemCount, "Winner round 1 reward is 1000 + 500");
        AssertEqual(beforeCurrency + 1500, winner.CurrencyCount(raceCurrencyId), $"Inventory item {raceCurrencyId} increased by 1500");
        AssertEqual(true, winner.Pushes.Any(p => p.Name == nameof(NotifyItemDataList)), "NotifyItemDataList sent before response");

        // Repeat claim rejected with RaceHasGainThisGuess (20320021) and zero balance change.
        winner.CallTyped<RaceGuessSingleRoundGainRewardResponse>(
            nameof(RaceGuessSingleRoundGainRewardRequest),
            new RaceGuessSingleRoundGainRewardRequest { RoundId = 1 },
            expectedCode: 20320021);
        AssertEqual(beforeCurrency + 1500, winner.CurrencyCount(raceCurrencyId), $"Duplicate claim must not double-grant item {raceCurrencyId}");

        // Loser cannot claim reward (RaceNotExistReward = 20320055).
        loser.CallTyped<RaceGuessSingleRoundGainRewardResponse>(
            nameof(RaceGuessSingleRoundGainRewardRequest),
            new RaceGuessSingleRoundGainRewardRequest { RoundId = 1 },
            expectedCode: 20320055);

        // Save + MongoDB BSON reload verification.
        RaceData reloaded = RaceData.Reload(winner.PlayerId)
            ?? throw new InvalidDataException("Winner RaceData disappeared after Save().");
        AssertEqual(1500L, reloaded.Score, "Reloaded winner score");
        AssertEqual(true, reloaded.RoundGuesses[1].IsSee, "Reloaded round 1 IsSee");
        AssertEqual(true, reloaded.RoundGuesses[1].Guesses[1001].IsGain, "Reloaded round 1 guess 1001 IsGain");
        AssertEqual(true, reloaded.Titles.ContainsKey(3), "Reloaded winner owns Prediction Master title (3)");
        AssertEqual(3, reloaded.GuessTitleId, "Reloaded winner auto-equips GuessTitleId 3");
    }

    private static void ValidateRaceSeasonRolloverAndPayout()
    {
        DateTimeOffset baseAnchor = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        (long seasonStart, long seasonEnd) = RaceModule.GetSeasonWindow(baseAnchor);
        long seasonN = RaceModule.GetSeasonIndex(baseAnchor);
        Dictionary<int, RaceRoundEtcdConfig> etcdN = RaceModule.BuildRoundConfigs(baseAnchor);

        // Discover deterministic round 1 winners.
        RaceModule.UtcNow = () => DateTimeOffset.FromUnixTimeSeconds(etcdN[1].StartTimeLong + 3600);
        int winningCharId;
        int winningTeamOpt;
        using (RaceTestActor scout = new("rollover-scout"))
        {
            RaceGuessSingleRoundResultResponse scoutResult = scout.CallTyped<RaceGuessSingleRoundResultResponse>(
                nameof(RaceGuessSingleRoundResultRequest),
                new RaceGuessSingleRoundResultRequest { RoundId = 1 },
                expectedCode: 0);
            winningCharId = scoutResult.Results.Single(r => r.GuessId == 1001).ResultGuessResults[0].CharacterId;
            winningTeamOpt = scoutResult.Results.Single(r => r.GuessId == 1002).ResultGuessResults[0].OptionId;
        }

        int raceCurrencyId = TableReaderV2.Parse<RaceActivityTable>().Single().ItemId;
        RaceModule.UtcNow = () => DateTimeOffset.FromUnixTimeSeconds(seasonStart + 60);
        using RaceTestActor actor = new("season-rollover");

        // Season N: guess, finish round 1, claim real currency payout.
        actor.CallTyped<RaceGuessSingleRoundResponse>(
            nameof(RaceGuessSingleRoundRequest),
            new RaceGuessSingleRoundRequest { GuessId = 1001, CharacterId = winningCharId, GuessOpt = 0 },
            expectedCode: 0);
        actor.CallTyped<RaceGuessSingleRoundResponse>(
            nameof(RaceGuessSingleRoundRequest),
            new RaceGuessSingleRoundRequest { GuessId = 1002, CharacterId = 0, GuessOpt = winningTeamOpt },
            expectedCode: 0);

        RaceModule.UtcNow = () => DateTimeOffset.FromUnixTimeSeconds(etcdN[1].StartTimeLong + 3600);
        long balanceBeforeSeasonN = actor.CurrencyCount(raceCurrencyId);
        RaceGuessSingleRoundGainRewardResponse claimN = actor.CallTyped<RaceGuessSingleRoundGainRewardResponse>(
            nameof(RaceGuessSingleRoundGainRewardRequest),
            new RaceGuessSingleRoundGainRewardRequest { RoundId = 1 },
            expectedCode: 0);
        AssertEqual(1500, claimN.ItemCount, "Season N ItemCount == 1500");
        AssertEqual(balanceBeforeSeasonN + 1500, actor.CurrencyCount(raceCurrencyId), "Season N currency payout applied");

        RaceData afterN = RaceData.Reload(actor.PlayerId)!;
        AssertEqual(seasonN, afterN.SeasonIndex, "Season N SeasonIndex persisted");
        AssertEqual(1500L, afterN.Score, "Season N Score == 1500");

        // Advance into Season N+1 (14 days later).
        DateTimeOffset seasonNPlus1Start = DateTimeOffset.FromUnixTimeSeconds(seasonEnd + 60);
        Dictionary<int, RaceRoundEtcdConfig> etcdNext = RaceModule.BuildRoundConfigs(seasonNPlus1Start);
        RaceModule.UtcNow = () => seasonNPlus1Start;

        // Per-season state MUST reset cleanly while permanent Titles remain intact.
        RaceGetMainPlainResponse mainNext = actor.CallTyped<RaceGetMainPlainResponse>(
            nameof(RaceGetMainPlainRequest), new RaceGetMainPlainRequest(), expectedCode: 0);
        AssertEqual(1, mainNext.RoundId, "Season N+1 starts at Round 1");
        AssertEqual(0, mainNext.RaceDataDb.RoundGuessDict.Count, "Season N+1 resets stale RoundGuessDict");
        AssertEqual(0, mainNext.RaceDataDb.GlobalGuessDict.Count, "Season N+1 resets stale GlobalGuessDict");
        AssertEqual(false, mainNext.RaceDataDb.IsSeeGlobal, "Season N+1 resets IsSeeGlobal");
        AssertEqual(true, mainNext.RaceDataDb.TitleDict.ContainsKey(3), "Season N+1 preserves permanent titles");

        // Season N+1: guess and claim Round 1 again -> MUST pay out ANOTHER real 1500 currency (not silent 0)!
        actor.CallTyped<RaceGuessSingleRoundResponse>(
            nameof(RaceGuessSingleRoundRequest),
            new RaceGuessSingleRoundRequest { GuessId = 1001, CharacterId = winningCharId, GuessOpt = 0 },
            expectedCode: 0);
        actor.CallTyped<RaceGuessSingleRoundResponse>(
            nameof(RaceGuessSingleRoundRequest),
            new RaceGuessSingleRoundRequest { GuessId = 1002, CharacterId = 0, GuessOpt = winningTeamOpt },
            expectedCode: 0);

        RaceModule.UtcNow = () => DateTimeOffset.FromUnixTimeSeconds(etcdNext[1].StartTimeLong + 3600);
        RaceGuessSingleRoundGainRewardResponse claimNext = actor.CallTyped<RaceGuessSingleRoundGainRewardResponse>(
            nameof(RaceGuessSingleRoundGainRewardRequest),
            new RaceGuessSingleRoundGainRewardRequest { RoundId = 1 },
            expectedCode: 0);
        AssertEqual(1500, claimNext.ItemCount, "Season N+1 ItemCount == 1500");
        AssertEqual(balanceBeforeSeasonN + 3000, actor.CurrencyCount(raceCurrencyId),
            "Season N+1 claim key is season-scoped and pays real currency (+3000 total)");

        RaceData afterNext = RaceData.Reload(actor.PlayerId)!;
        AssertEqual(seasonN + 1, afterNext.SeasonIndex, "Season N+1 SeasonIndex persisted");
        AssertEqual(1500L, afterNext.Score, "Season N+1 Score reset and accumulated cleanly");

        // Global guess blocked once Grand Final (Round 11) starts (before it finishes).
        RaceModule.UtcNow = () => DateTimeOffset.FromUnixTimeSeconds(etcdNext[11].StartTimeLong + 5);
        actor.CallTyped<RaceGuessGlobalResponse>(
            nameof(RaceGuessGlobalRequest),
            new RaceGuessGlobalRequest { GuessId = 3001, CharacterId = winningCharId, GuessOpt = 0 },
            expectedCode: 20320017);
    }

    private static void ValidateRaceGlobalGuessTitlesAndSkinBoundary()
    {
        DateTimeOffset baseAnchor = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        (long seasonStart, _) = RaceModule.GetSeasonWindow(baseAnchor);
        Dictionary<int, RaceRoundEtcdConfig> etcd = RaceModule.BuildRoundConfigs(baseAnchor);

        // Discover Grand Final winning character and team deterministically.
        RaceModule.UtcNow = () => DateTimeOffset.FromUnixTimeSeconds(etcd[11].StartTimeLong + 3600);
        int champCharId;
        int champTeamOpt;
        using (RaceTestActor scout = new("global-scout"))
        {
            RaceGuessGlobalResultResponse scoutGlobal = scout.CallTyped<RaceGuessGlobalResultResponse>(
                nameof(RaceGuessGlobalResultRequest), new RaceGuessGlobalResultRequest(), expectedCode: 0);
            champCharId = scoutGlobal.Results.Single(r => r.GuessId == 3001).ResultGuessResults[0].CharacterId;
            champTeamOpt = scoutGlobal.Results.Single(r => r.GuessId == 3002).ResultGuessResults[0].OptionId;
        }

        RaceModule.UtcNow = () => DateTimeOffset.FromUnixTimeSeconds(seasonStart + 60);
        using RaceTestActor actor = new("global-and-titles");

        // Global result rejected before all matches end (20320019).
        actor.CallTyped<RaceGuessGlobalResultResponse>(
            nameof(RaceGuessGlobalResultRequest), new RaceGuessGlobalResultRequest(), expectedCode: 20320019);

        // Global support rates work before finish.
        RaceGlobalRoundSupportRateResponse globalSupport = actor.CallTyped<RaceGlobalRoundSupportRateResponse>(
            nameof(RaceGlobalRoundSupportRateRequest), new RaceGlobalRoundSupportRateRequest(), expectedCode: 0);
        AssertEqual(2, globalSupport.RaceGuessSupportInfos.Count, "Global support infos count (3001, 3002)");

        // Place winning global guesses.
        actor.CallTyped<RaceGuessGlobalResponse>(
            nameof(RaceGuessGlobalRequest),
            new RaceGuessGlobalRequest { GuessId = 3001, CharacterId = champCharId, GuessOpt = 0 },
            expectedCode: 0);
        actor.CallTyped<RaceGuessGlobalResponse>(
            nameof(RaceGuessGlobalRequest),
            new RaceGuessGlobalRequest { GuessId = 3002, CharacterId = 0, GuessOpt = champTeamOpt },
            expectedCode: 0);

        // Skin reward boundary: RaceActivity.SkinRewardId == 0 in 7.0 -> 20320026.
        actor.CallTyped<RaceGainSkinRewardResponse>(
            nameof(RaceGainSkinRewardRequest), new RaceGainSkinRewardRequest(), expectedCode: 20320026);

        // Advance past Grand Final -> evaluate global results (upgrades team title to Level 2 Champion!) & claim once.
        RaceModule.UtcNow = () => DateTimeOffset.FromUnixTimeSeconds(etcd[11].StartTimeLong + 3600);
        RaceGuessGlobalResultResponse globalResult = actor.CallTyped<RaceGuessGlobalResultResponse>(
            nameof(RaceGuessGlobalResultRequest), new RaceGuessGlobalResultRequest(), expectedCode: 0);
        AssertEqual(RaceGuessState.GuessSuccess, globalResult.Results.Single(r => r.GuessId == 3001).PlayerGuessInfo!.GuessState,
            "Global racer guess succeeded");
        AssertEqual(RaceGuessState.GuessSuccess, globalResult.Results.Single(r => r.GuessId == 3002).PlayerGuessInfo!.GuessState,
            "Global team guess succeeded");

        int expectedTeamTitleId = champTeamOpt == 100202 ? 2 : 1;
        RaceData afterGlobalResult = RaceData.Reload(actor.PlayerId)!;
        AssertEqual(2, afterGlobalResult.Titles[expectedTeamTitleId].Level, "Global winning team title upgraded to Champion Level 2");

        int globalCurrencyId = TableReaderV2.Parse<AscNet.Table.V2.share.race.RaceActivityTable>().Single().ItemId;
        long beforeGlobalCurrency = actor.CurrencyCount(globalCurrencyId);
        RaceGuessGlobalGainRewardResponse globalClaim = actor.CallTyped<RaceGuessGlobalGainRewardResponse>(
            nameof(RaceGuessGlobalGainRewardRequest), new RaceGuessGlobalGainRewardRequest(), expectedCode: 0);
        AssertEqual(1500, globalClaim.ItemCount, "Global reward is 1000 + 500");
        AssertEqual(beforeGlobalCurrency + 1500, actor.CurrencyCount(globalCurrencyId), $"Global claim granted 1500 item {globalCurrencyId}");

        // Repeat global claim rejected.
        actor.CallTyped<RaceGuessGlobalGainRewardResponse>(
            nameof(RaceGuessGlobalGainRewardRequest), new RaceGuessGlobalGainRewardRequest(), expectedCode: 20320021);

        // Title wear validation: unlock 7 manual Type==3 titles (101..107) and test every boundary!
        RaceData titleData = RaceData.FromPlayerId(actor.PlayerId, 2);
        for (int tId = 101; tId <= 107; tId++)
            titleData.Titles[tId] = new RaceStoredTitleInfo { TitleId = tId, Level = 1 };
        titleData.Save();

        // Reject > 6 manual titles (TitleWearLimit == 6 -> 20320074).
        actor.CallTyped<RaceWearTitleResponse>(
            nameof(RaceWearTitleRequest),
            new RaceWearTitleRequest { TitleIds = [101, 102, 103, 104, 105, 106, 107] },
            expectedCode: 20320074);

        // Reject duplicate title id (20320075).
        actor.CallTyped<RaceWearTitleResponse>(
            nameof(RaceWearTitleRequest),
            new RaceWearTitleRequest { TitleIds = [101, 101] },
            expectedCode: 20320075);

        // Reject unowned title id (20320073).
        actor.CallTyped<RaceWearTitleResponse>(
            nameof(RaceWearTitleRequest),
            new RaceWearTitleRequest { TitleIds = [125] },
            expectedCode: 20320073);

        // Reject non-manual Type==1/2 title (20320076).
        actor.CallTyped<RaceWearTitleResponse>(
            nameof(RaceWearTitleRequest),
            new RaceWearTitleRequest { TitleIds = [expectedTeamTitleId] },
            expectedCode: 20320076);

        // Accept 6 valid manual Type==3 titles: RaceWearTitleResponse MUST arrive BEFORE NotifyRaceTitleWearChange
        // so XRaceAgency's version check succeeds without tripping MarkTitleWearDirty().
        RaceWearTitleResponse wearResp = actor.CallTyped<RaceWearTitleResponse>(
            nameof(RaceWearTitleRequest),
            new RaceWearTitleRequest { TitleIds = [101, 102, 103, 104, 105, 106] },
            expectedCode: 0);
        AssertEqual(0, actor.Pushes.Count, "No NotifyRaceTitleWearChange may arrive before RaceWearTitleResponse");
        AssertEqual(6, wearResp.WearTitleIds.Count, "RaceWearTitleResponse returns 6 worn titles");
        Packet.Push wearPush = actor.ReadPush("NotifyRaceTitleWearChange after RaceWearTitleResponse");
        AssertEqual(nameof(NotifyRaceTitleWearChange), wearPush.Name, "Trailing push is NotifyRaceTitleWearChange");
        NotifyRaceTitleWearChange wearPushDto = MessagePackSerializer.Deserialize<NotifyRaceTitleWearChange>(wearPush.Content);
        AssertEqual(6, wearPushDto.RaceTitle.RaceTitleInfos.Count, "NotifyRaceTitleWearChange carries 6 manual titles");
        AssertEqual(expectedTeamTitleId, wearPushDto.RaceTitle.RaceTeamTitleInfo!.TitleId, "NotifyRaceTitleWearChange preserves team title");

        RaceData reloadedTitles = RaceData.Reload(actor.PlayerId)!;
        AssertEqual(6, reloadedTitles.WearTitleIds.Count, "Reloaded WearTitleIds count");
        AssertEqual(106, reloadedTitles.WearTitleIds[5], "Reloaded WearTitleIds order preserved");

        RaceGetMainPlainResponse mainAfterTitles = actor.CallTyped<RaceGetMainPlainResponse>(
            nameof(RaceGetMainPlainRequest), new RaceGetMainPlainRequest(), expectedCode: 0);
        AssertEqual(-1, mainAfterTitles.RoundId, "RaceGetMainPlain all-finished RoundId == -1");
        AssertEqual(6, mainAfterTitles.RaceDataDb.WearTitleIds.Count, "RaceGetMainPlain reflects 6 worn titles");
        AssertEqual(expectedTeamTitleId, mainAfterTitles.RaceDataDb.WearTeamTitleId, "RaceGetMainPlain reflects WearTeamTitleId");
    }

    private static void ValidateRaceRankingsNewsAndDanmakuWire()
    {
        DateTimeOffset baseAnchor = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        Dictionary<int, RaceRoundEtcdConfig> etcd = RaceModule.BuildRoundConfigs(baseAnchor);
        // Set clock to Round 1 finished, Round 2 open.
        RaceModule.UtcNow = () => DateTimeOffset.FromUnixTimeSeconds(etcd[1].StartTimeLong + 3600);

        using RaceTestActor highScorer = new("rank-high");
        using RaceTestActor lowScorer = new("rank-low");

        RaceData highData = RaceData.FromPlayerId(highScorer.PlayerId, 2);
        highData.Score = 9500;
        highData.Titles[1] = new RaceStoredTitleInfo { TitleId = 1, Level = 2 };
        highData.WearTeamTitleId = 1;
        highData.Save();

        RaceData lowData = RaceData.FromPlayerId(lowScorer.PlayerId, 2);
        lowData.Score = 1200;
        lowData.Save();

        // Server ranking query verifies distinct scores, ordering, and RaceTitle snapshot.
        RaceRankQueryResponse rankResp = highScorer.CallTyped<RaceRankQueryResponse>(
            nameof(RaceRankQueryRequest), new RaceRankQueryRequest(), expectedCode: 0);
        AssertEqual(true, rankResp.TotalCount >= 2, "Server rank includes at least 2 players");
        AssertEqual(1, rankResp.SelfRank, "High scorer is rank 1");
        AssertEqual(9500L, rankResp.SelfRankPlayer!.Score, "High scorer self score");
        AssertEqual(1, rankResp.SelfRankPlayer.RaceTitle!.RaceTeamTitleInfo!.TitleId, "Rank snapshot carries RaceTitle");
        AssertEqual(2, rankResp.SelfRankPlayer.RaceTitle.RaceTeamTitleInfo.Level, "Rank snapshot carries Champion level");

        // Guild rank without guild -> RaceNotInGuild (20320027).
        lowScorer.CallTyped<RaceGuildRankQueryResponse>(
            nameof(RaceGuildRankQueryRequest), new RaceGuildRankQueryRequest(), expectedCode: 20320027);

        // Guild rank with an actual active guild filters to guild members only.
        using RaceTestActor guildMember = new("rank-guild-member");
        RaceData guildMemberData = RaceData.FromPlayerId(guildMember.PlayerId, 2);
        guildMemberData.Score = 5000;
        guildMemberData.Save();

        Guild testGuild = new()
        {
            Id = 880_001,
            Name = "StellarGuild",
            LeaderId = guildMember.PlayerId,
            MemberIds = [guildMember.PlayerId],
            Active = true,
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };
        Guild.collection.ReplaceOne(
            Builders<Guild>.Filter.Eq(g => g.Id, testGuild.Id),
            testGuild,
            new ReplaceOptions { IsUpsert = true });
        GuildModule.InvalidateMembershipCache(guildMember.PlayerId);
        try
        {
            RaceGuildRankQueryResponse guildRankResp = guildMember.CallTyped<RaceGuildRankQueryResponse>(
                nameof(RaceGuildRankQueryRequest), new RaceGuildRankQueryRequest(), expectedCode: 0);
            AssertEqual(1, guildRankResp.TotalCount, "Guild rank filters to 1 guild member");
            AssertEqual(1, guildRankResp.SelfRank, "Guild rank self rank");
            AssertEqual("StellarGuild", guildRankResp.SelfRankPlayer!.GuildName, "Guild rank GuildName populated");
        }
        finally
        {
            Guild.collection.DeleteOne(Builders<Guild>.Filter.Eq(g => g.Id, testGuild.Id));
            GuildModule.InvalidateMembershipCache(guildMember.PlayerId);
        }

        // News query verifies stable deterministic IDs across round transitions (no duplicate client bulletins).
        RaceModule.UtcNow = () => DateTimeOffset.FromUnixTimeSeconds(etcd[1].StartTimeLong - 60);
        RaceGetNewsResponse newsBeforeRound1 = highScorer.CallTyped<RaceGetNewsResponse>(
            nameof(RaceGetNewsRequest), new RaceGetNewsRequest(), expectedCode: 0);
        AssertEqual(11, newsBeforeRound1.NewsConfigs.Count, "Pre-round-1 news count: 11 pre-race records");
        Dictionary<int, int> preIdsBefore = newsBeforeRound1.NewsConfigs.ToDictionary(n => n.RaceId, n => n.Id);

        RaceModule.UtcNow = () => DateTimeOffset.FromUnixTimeSeconds(etcd[1].StartTimeLong + 3600);
        RaceGetNewsResponse newsResp = highScorer.CallTyped<RaceGetNewsResponse>(
            nameof(RaceGetNewsRequest), new RaceGetNewsRequest(), expectedCode: 0);
        AssertEqual(12, newsResp.NewsConfigs.Count, "News count: 11 pre-race + 1 post-race");
        foreach (XRaceEventRecord pre in newsResp.NewsConfigs.Where(n => n.IsBefore))
            AssertEqual(preIdsBefore[pre.RaceId], pre.Id, $"Pre-race news Id for round {pre.RaceId} stays stable after round 1 ends");
        XRaceEventRecord postRound1 = newsResp.NewsConfigs.Single(n => n.RaceId == 1 && !n.IsBefore);
        AssertEqual(12, postRound1.Id, "Post-race round 1 news Id == 12");
        AssertEqual(true, !string.IsNullOrEmpty(postRound1.Decs), "Finished round 1 has post-race news with Decs");

        // Playback rank result for finished Round 1 succeeds; unfinished Round 2 returns RaceReportNotExist (20320029).
        RaceGetRacePlaybackRankResultResponse playbackRank = highScorer.CallTyped<RaceGetRacePlaybackRankResultResponse>(
            nameof(RaceGetPlaybackRankResultRequest),
            new RaceGetPlaybackRankResultRequest { RoundId = 1 },
            expectedCode: 0);
        AssertEqual(true, playbackRank.RankResults.Count >= 6, "Finished round playback rank results populated");
        highScorer.CallTyped<RaceGetRacePlaybackRankResultResponse>(
            nameof(RaceGetPlaybackRankResultRequest),
            new RaceGetPlaybackRankResultRequest { RoundId = 2 },
            expectedCode: 20320029);

        // Unregistered sender rejected with RaceDanmakuNotRegistered (20320079) and emits NO push.
        highScorer.CallTyped<RaceSendDanmakuResponse>(
            nameof(RaceSendDanmakuRequest),
            new RaceSendDanmakuRequest { DanmakuId = 61 },
            expectedCode: 20320079);
        AssertEqual(0, highScorer.Pushes.Count, "Unregistered danmaku sender receives no XRaceNotifyDanmaku push");

        // CRITICAL WIRE TEST: Live registration + Danmaku send + INTEGER-KEYED XRaceNotifyDanmaku verification!
        RaceRegisterRaceLiveResponse liveReg = highScorer.CallTyped<RaceRegisterRaceLiveResponse>(
            nameof(RaceRegisterRaceLiveRequest), new RaceRegisterRaceLiveRequest(), expectedCode: 0);
        AssertEqual(true, liveReg.ServerTimeMs > 0, "RegisterRaceLive returns ServerTimeMs");

        // Invalid danmaku id rejected (20320080).
        highScorer.CallTyped<RaceSendDanmakuResponse>(
            nameof(RaceSendDanmakuRequest),
            new RaceSendDanmakuRequest { DanmakuId = 999999 },
            expectedCode: 20320080);

        // Character-restricted danmaku for non-participating character in Round 2 (Group 1) rejected (20320081).
        // Danmaku 30 requires character 36 (Group 2), not in Group 1.
        highScorer.CallTyped<RaceSendDanmakuResponse>(
            nameof(RaceSendDanmakuRequest),
            new RaceSendDanmakuRequest { DanmakuId = 30 },
            expectedCode: 20320081);

        // Valid universal danmaku 61 ("Go go go!!") succeeds and emits integer-keyed XRaceNotifyDanmaku!
        highScorer.CallTyped<RaceSendDanmakuResponse>(
            nameof(RaceSendDanmakuRequest),
            new RaceSendDanmakuRequest { DanmakuId = 61 },
            expectedCode: 0);

        Packet.Push danmakuPush = highScorer.Pushes.Single(p => p.Name == nameof(XRaceNotifyDanmaku));
        // Inspect raw MessagePack framing directly: MUST be a 2-element integer-keyed array, NOT a string map!
        MessagePackReader reader = new(danmakuPush.Content);
        AssertEqual(MessagePackType.Array, reader.NextMessagePackType, "XRaceNotifyDanmaku MUST be MessagePack Array (integer-keyed)");
        AssertEqual(2, reader.ReadArrayHeader(), "XRaceNotifyDanmaku array length == 2");
        AssertEqual(2, reader.ReadInt32(), "XRaceNotifyDanmaku[0] == RoundId (2)");
        AssertEqual(MessagePackType.Array, reader.NextMessagePackType, "XRaceNotifyDanmaku[1] is DanmakuRangeList array");

        JToken danmakuJson = JToken.Parse(MessagePackSerializer.ConvertToJson(danmakuPush.Content));
        AssertEqual(JTokenType.Array, danmakuJson.Type, "XRaceNotifyDanmaku JSON representation is array");
        AssertEqual(2, danmakuJson[0]!.Value<int>(), "XRaceNotifyDanmaku JSON[0] is RoundId 2");
        AssertEqual(1, danmakuJson[1]![0]!["Counts"]!["61"]!.Value<int>(), "XRaceNotifyDanmaku JSON[1][0].Counts['61'] == 1");

        // RaceGetDanmakuRequest returns stored danmaku bucket for Round 2 and rejects unknown round.
        RaceGetDanmakuResponse getDanmaku = highScorer.CallTyped<RaceGetDanmakuResponse>(
            nameof(RaceGetDanmakuRequest),
            new RaceGetDanmakuRequest { RoundId = 2 },
            expectedCode: 0);
        AssertEqual(true, getDanmaku.DanmakuRangeList.Any(r => r.Counts.GetValueOrDefault(61) >= 1),
            "RaceGetDanmakuRequest returns sent danmaku 61");
        highScorer.CallTyped<RaceGetDanmakuResponse>(
            nameof(RaceGetDanmakuRequest),
            new RaceGetDanmakuRequest { RoundId = 999 },
            expectedCode: 20320006);

        // Danmaku pool is capped at DanmakuPoolMaxCount (100) and isolated by season.
        for (int i = 0; i < 105; i++)
        {
            highScorer.CallTyped<RaceSendDanmakuResponse>(
                nameof(RaceSendDanmakuRequest),
                new RaceSendDanmakuRequest { DanmakuId = 61 },
                expectedCode: 0);
        }
        RaceGetDanmakuResponse cappedDanmaku = highScorer.CallTyped<RaceGetDanmakuResponse>(
            nameof(RaceGetDanmakuRequest),
            new RaceGetDanmakuRequest { RoundId = 2 },
            expectedCode: 0);
        int totalStoredDanmaku = cappedDanmaku.DanmakuRangeList.Sum(r => r.Counts.Values.Sum());
        AssertEqual(100, totalStoredDanmaku, "Danmaku pool capped at DanmakuPoolMaxCount (100)");

        // Season rollover isolates DanmakuCounts (Season N+1 Round 2 starts empty).
        (_, long seasonEndUnix) = RaceModule.GetSeasonWindow(baseAnchor);
        RaceModule.UtcNow = () => DateTimeOffset.FromUnixTimeSeconds(seasonEndUnix + 60);
        RaceGetDanmakuResponse nextSeasonDanmaku = highScorer.CallTyped<RaceGetDanmakuResponse>(
            nameof(RaceGetDanmakuRequest),
            new RaceGetDanmakuRequest { RoundId = 2 },
            expectedCode: 0);
        AssertEqual(0, nextSeasonDanmaku.DanmakuRangeList.Count, "Season N+1 Danmaku pool starts empty");

        highScorer.CallTyped<RaceUnregisterRaceLiveResponse>(
            nameof(RaceUnregisterRaceLiveRequest), new RaceUnregisterRaceLiveRequest(), expectedCode: 0);
    }

    private static void ValidateActivityChatLifecycleAndBroadcast()
    {
        ActivityChatModule.ResetForTests();

        using RaceTestActor sender = new("chat-sender");
        using RaceTestActor listenerSame = new("chat-listener-same");
        using RaceTestActor listenerOther = new("chat-listener-other");

        // Equip a Race title on sender so we verify RaceTitle snapshot attachment on ActivityChat messages!
        RaceData senderRace = RaceData.FromPlayerId(sender.PlayerId, 2);
        senderRace.Titles[1] = new RaceStoredTitleInfo { TitleId = 1, Level = 1 };
        senderRace.Titles[101] = new RaceStoredTitleInfo { TitleId = 101, Level = 1 };
        senderRace.WearTeamTitleId = 1;
        senderRace.WearTitleIds = [101];
        senderRace.Save();

        // Default channel assignment (empty ChannelId -> "Race1").
        JoinActivityChatChannelResponse join1 = sender.CallTyped<JoinActivityChatChannelResponse>(
            nameof(JoinActivityChatChannelRequest),
            new JoinActivityChatChannelRequest { GroupId = 1, ChannelId = "" },
            expectedCode: 0);
        AssertEqual("Race1", join1.ChannelId, "Empty ChannelId assigns default Race1");

        JoinActivityChatChannelResponse joinListenerSame = listenerSame.CallTyped<JoinActivityChatChannelResponse>(
            nameof(JoinActivityChatChannelRequest),
            new JoinActivityChatChannelRequest { GroupId = 1, ChannelId = "Race1" },
            expectedCode: 0);
        AssertEqual("Race1", joinListenerSame.ChannelId, "Explicit Race1 join");

        JoinActivityChatChannelResponse joinListenerOther = listenerOther.CallTyped<JoinActivityChatChannelResponse>(
            nameof(JoinActivityChatChannelRequest),
            new JoinActivityChatChannelRequest { GroupId = 1, ChannelId = "Race2" },
            expectedCode: 0);
        AssertEqual("Race2", joinListenerOther.ChannelId, "Explicit Race2 join");

        // Invalid channel -> ChatActivityChannelNotExist (20033020); invalid group -> ChatActivityChannelGroupMismatch (20033022).
        sender.CallTyped<JoinActivityChatChannelResponse>(
            nameof(JoinActivityChatChannelRequest),
            new JoinActivityChatChannelRequest { GroupId = 1, ChannelId = "Race999" },
            expectedCode: 20033020);
        sender.CallTyped<JoinActivityChatChannelResponse>(
            nameof(JoinActivityChatChannelRequest),
            new JoinActivityChatChannelRequest { GroupId = 999, ChannelId = "" },
            expectedCode: 20033022);

        // Non-activity chat (World = 2) returns false from TryHandleActivitySendChat so ChatModule handles it.
        Packet.Request worldPkt = new()
        {
            Id = 500,
            Name = nameof(SendChatRequest),
            Content = MessagePackSerializer.Serialize(new ActivitySendChatRequest
            {
                ChatData = new ActivityChatData
                {
                    ChannelType = (int)ChatChannelType.World,
                    MsgType = (int)ChatMsgType.Normal,
                    Content = "world hello"
                }
            })
        };
        AssertEqual(false, ActivityChatModule.TryHandleActivitySendChat(sender.Session, worldPkt),
            "TryHandleActivitySendChat ignores non-Activity ChannelType");

        // Activity chat (ChannelType = 9) sends SendChatResponse + broadcasts NotifyActivityChat to Race1 subscribers ONLY!
        Packet.Request activityPkt = new()
        {
            Id = 501,
            Name = nameof(SendChatRequest),
            Content = MessagePackSerializer.Serialize(new ActivitySendChatRequest
            {
                ChatData = new ActivityChatData
                {
                    ChannelType = ActivityChatModule.ActivityChannelType,
                    MsgType = (int)ChatMsgType.Normal,
                    Content = "Go Stellar Wander!",
                    ChannelId = "Race1"
                },
                TargetIdList = [sender.PlayerId]
            })
        };
        AssertEqual(true, ActivityChatModule.TryHandleActivitySendChat(sender.Session, activityPkt),
            "TryHandleActivitySendChat handles ChannelType=9");

        // Sender receives NotifyActivityChat push + SendChatResponse (exact wire name "SendChatResponse").
        Packet.Push senderPush = sender.ReadPush("sender NotifyActivityChat");
        AssertEqual(nameof(NotifyActivityChat), senderPush.Name, "Sender received NotifyActivityChat");
        NotifyActivityChat senderNotify = MessagePackSerializer.Deserialize<NotifyActivityChat>(senderPush.Content);
        AssertEqual("Race1", senderNotify.ChannelId, "NotifyActivityChat ChannelId");
        AssertEqual(1, senderNotify.ChatMessages.Count, "NotifyActivityChat message count");
        AssertEqual("Go Stellar Wander!", senderNotify.ChatMessages[0].Content, "NotifyActivityChat content");
        AssertEqual(1, senderNotify.ChatMessages[0].RaceTitle!.RaceTeamTitleInfo!.TitleId, "ActivityChat carries sender TeamTitle");
        AssertEqual(101, senderNotify.ChatMessages[0].RaceTitle!.RaceTitleInfos[0].TitleId, "ActivityChat carries sender WearTitle");

        Packet senderRespPkt = sender.Harness.ReadPacket("sender SendChatResponse");
        AssertEqual(Packet.ContentType.Response, senderRespPkt.Type, "Sender response packet type");
        Packet.Response senderResp = MessagePackSerializer.Deserialize<Packet.Response>(senderRespPkt.Content);
        AssertEqual("SendChatResponse", senderResp.Name, "Wire response name is SendChatResponse");
        ActivitySendChatResponse sendRespDto = MessagePackSerializer.Deserialize<ActivitySendChatResponse>(senderResp.Content);
        AssertEqual(0, sendRespDto.Code, "SendChatResponse Code == 0");
        AssertEqual("Go Stellar Wander!", sendRespDto.ChatData!.Content, "SendChatResponse echoes ChatData");

        // Same-channel listener receives NotifyActivityChat.
        Packet.Push samePush = listenerSame.ReadPush("same-channel NotifyActivityChat");
        AssertEqual(nameof(NotifyActivityChat), samePush.Name, "Same-channel listener got NotifyActivityChat");
        NotifyActivityChat sameNotify = MessagePackSerializer.Deserialize<NotifyActivityChat>(samePush.Content);
        AssertEqual(sender.PlayerId, sameNotify.ChatMessages[0].SenderId, "Same-channel listener sees sender id");

        // Other-channel listener ("Race2") receives NOTHING.
        AssertEqual(false, listenerOther.Harness.TryReadAvailablePacket("other-channel silence", out _),
            "Race2 listener must not receive Race1 messages");

        // Leave channel + verify sending to unsubscribed channel fails with ChatActivityChannelNotJoined (20033021).
        sender.CallTyped<LeaveActivityChatChannelResponse>(
            nameof(LeaveActivityChatChannelRequest),
            new LeaveActivityChatChannelRequest { ChannelId = "Race1" },
            expectedCode: 0);
        AssertEqual((string?)null, ActivityChatModule.GetSubscribedChannelId(sender.PlayerId, 1),
            "Subscription cleared after LeaveActivityChatChannelRequest");

        Packet.Request unjoinedPkt = new()
        {
            Id = 502,
            Name = nameof(SendChatRequest),
            Content = MessagePackSerializer.Serialize(new ActivitySendChatRequest
            {
                ChatData = new ActivityChatData
                {
                    ChannelType = ActivityChatModule.ActivityChannelType,
                    MsgType = (int)ChatMsgType.Normal,
                    Content = "should fail unjoined",
                    ChannelId = "Race1"
                }
            })
        };
        AssertEqual(true, ActivityChatModule.TryHandleActivitySendChat(sender.Session, unjoinedPkt),
            "TryHandleActivitySendChat handles unjoined rejection");
        Packet unjoinedRespPkt = sender.Harness.ReadPacket("unjoined SendChatResponse");
        Packet.Response unjoinedResp = MessagePackSerializer.Deserialize<Packet.Response>(unjoinedRespPkt.Content);
        ActivitySendChatResponse unjoinedDto = MessagePackSerializer.Deserialize<ActivitySendChatResponse>(unjoinedResp.Content);
        AssertEqual(20033021, unjoinedDto.Code, "Sending after leaving channel returns ChatActivityChannelNotJoined (20033021)");

        // CloseChannel pushes NotifyActivityChatChannelClose to remaining Race1 subscriber (listenerSame).
        ActivityChatModule.CloseChannel("Race1");
        Packet.Push closePush = listenerSame.ReadPush("NotifyActivityChatChannelClose");
        AssertEqual(nameof(NotifyActivityChatChannelClose), closePush.Name, "CloseChannel emits NotifyActivityChatChannelClose");
        NotifyActivityChatChannelClose closeDto = MessagePackSerializer.Deserialize<NotifyActivityChatChannelClose>(closePush.Content);
        AssertEqual("Race1", closeDto.ChannelId, "Closed channel id is Race1");

        // Rejoining closed Race1 fails (20033020), while empty ChannelId auto-selects still-open Race2!
        sender.CallTyped<JoinActivityChatChannelResponse>(
            nameof(JoinActivityChatChannelRequest),
            new JoinActivityChatChannelRequest { GroupId = 1, ChannelId = "Race1" },
            expectedCode: 20033020);
        JoinActivityChatChannelResponse fallbackJoin = sender.CallTyped<JoinActivityChatChannelResponse>(
            nameof(JoinActivityChatChannelRequest),
            new JoinActivityChatChannelRequest { GroupId = 1, ChannelId = "" },
            expectedCode: 0);
        AssertEqual("Race2", fallbackJoin.ChannelId, "Closed Race1 causes default join to pick Race2");
    }

    private sealed class RaceTestActor : IDisposable
    {
        private static long nextPlayerId = 9_700_000;
        private int nextPacketId;

        public long PlayerId { get; }
        public LoopbackSessionHarness Harness { get; }
        public Session Session => Harness.Session;
        public List<Packet.Push> Pushes { get; } = [];

        public RaceTestActor(string name)
        {
            PlayerId = Interlocked.Increment(ref nextPlayerId);
            Player player = CreateDrawCompatibilityPlayer(PlayerId);
            player.Id = ObjectId.GenerateNewId();
            player.PlayerData.Name = $"Race_{name}_{PlayerId}";
            Player.collection.DeleteOne(Builders<Player>.Filter.Eq(p => p.PlayerData.Id, PlayerId));
            Player.collection.InsertOne(player);

            Character character = CreateDrawCompatibilityCharacter(PlayerId);
            character.Id = ObjectId.GenerateNewId();
            Character.collection.DeleteOne(Builders<Character>.Filter.Eq(c => c.Uid, PlayerId));
            Character.collection.InsertOne(character);

            Inventory inventory = CreateDrawCompatibilityInventory(PlayerId, []);
            inventory.Id = ObjectId.GenerateNewId();
            Inventory.collection.DeleteOne(Builders<Inventory>.Filter.Eq(i => i.Uid, PlayerId));
            Inventory.collection.InsertOne(inventory);

            RaceData.collection.DeleteOne(Builders<RaceData>.Filter.Eq(r => r.PlayerId, PlayerId));
            Harness = new LoopbackSessionHarness(character, player, inventory, $"race-{name}", startClientLoop: false);
            Session.stage = CreateLoginAccountCompatibilityStage(PlayerId);
        }

        public long CurrencyCount(int itemId)
            => Session.inventory.Items.Where(i => i.Id == itemId).Sum(i => i.Count);

        public Packet.Push ReadPush(string context)
        {
            Packet packet = Harness.ReadPacket(context);
            AssertEqual(Packet.ContentType.Push, packet.Type, $"{context} packet type");
            return MessagePackSerializer.Deserialize<Packet.Push>(packet.Content);
        }

        public TResponse CallTyped<TResponse>(string requestName, object request, int expectedCode)
        {
            Pushes.Clear();
            int id = ++nextPacketId;
            InvokeRegisteredRequestHandler(requestName, Session, id, request);

            for (int i = 0; i < 64; i++)
            {
                Packet packet = Harness.ReadPacket($"{requestName} packet {i}");
                if (packet.Type == Packet.ContentType.Push)
                {
                    Pushes.Add(MessagePackSerializer.Deserialize<Packet.Push>(packet.Content));
                    continue;
                }

                AssertEqual(Packet.ContentType.Response, packet.Type, $"{requestName} response type");
                Packet.Response response = MessagePackSerializer.Deserialize<Packet.Response>(packet.Content);
                AssertEqual(id, response.Id, $"{requestName} packet id");
                JObject json = JObject.Parse(MessagePackSerializer.ConvertToJson(response.Content));
                AssertEqual(expectedCode, RequiredValue<int>(json, "Code", JTokenType.Integer, requestName),
                    $"{requestName} Code");
                return MessagePackSerializer.Deserialize<TResponse>(response.Content);
            }

            throw new InvalidDataException($"{requestName}: no response received within 64 packets.");
        }

        public void Dispose()
        {
            RaceModule.ClearLiveSession(PlayerId);
            ActivityChatModule.ClearSessionSubscriptions(PlayerId);
            Harness.Dispose();
        }
    }
}
