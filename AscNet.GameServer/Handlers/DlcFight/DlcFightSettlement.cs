using System.Security.Cryptography;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.MsgPack.DlcFight;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers.BigWorld;
using AscNet.Table.V2.share.dlcworld.dlcrelink;
using MessagePack;

namespace AscNet.GameServer.Handlers.DlcFight;

internal sealed record DlcFightLocalSettleSummary(
    List<XDlcRelinkReward> DropRewards,
    DlcBossSettleResponse BossSettlePush,
    DlcRelinkFinalRankingSettleResult? FinalRankingSettle);

/// <summary>
/// Table-driven Relink online fight drop rolling, reward persistence, FinalRanking recording,
/// and <see cref="DlcBossSettleResponse"/> / <see cref="RelinkFightDropNotify"/> construction.
/// </summary>
internal static class DlcFightSettlement
{
    internal const int SettleStateNone = 0;
    internal const int SettleStateForceExit = 1;

    private static readonly Lazy<Dictionary<int, DlcRelinkLevelTable>> Levels = new(() =>
        TableReaderV2.Parse<DlcRelinkLevelTable>().ToDictionary(r => r.LevelId));

    private static readonly Lazy<Dictionary<int, DlcRelinkFinalRankingTable>> FinalRankings = new(() =>
        TableReaderV2.Parse<DlcRelinkFinalRankingTable>().ToDictionary(r => r.RankId));

    private static readonly Lazy<Dictionary<int, DlcRelinkFinalRankingNodeTable>> FinalRankingNodesById = new(() =>
        TableReaderV2.Parse<DlcRelinkFinalRankingNodeTable>().ToDictionary(r => r.NodeId));

    private static readonly Lazy<Dictionary<int, DlcRelinkEquipTable>> Equips = new(() =>
        TableReaderV2.Parse<DlcRelinkEquipTable>().ToDictionary(r => r.Id));

    private static readonly Lazy<Dictionary<int, int>> CharacterMaxLevels = new(() =>
        TableReaderV2.Parse<DlcRelinkCharacterLevelTable>()
            .GroupBy(r => r.CharacterId)
            .ToDictionary(g => g.Key, g => g.Max(r => r.Level)));

    internal static bool TryGetLevelConfig(int levelId, out DlcRelinkLevelTable cfg) =>
        Levels.Value.TryGetValue(levelId, out cfg!);

    /// <summary>
    /// Preview/stage-clear drop list for <see cref="RelinkFightDropNotify"/> (non-mutating; final persistence
    /// occurs once per player at fight settle). Returns authoritative currency + rolled drop items for the cleared stage.
    /// </summary>
    internal static List<XDlcRelinkReward> PreviewStageDrops(
        long playerId,
        int levelId,
        int subMode,
        int challengeRankId,
        bool isFirstPass,
        int passOrdinal,
        int casualDropUpUsed = 0,
        int rankDropUpUsed = 0)
    {
        var rewards = new List<XDlcRelinkReward>();
        if (!Levels.Value.TryGetValue(levelId, out var levelCfg))
            return rewards;

        int storeCoin = isFirstPass ? levelCfg.FirstCoin : levelCfg.Coin;
        int gameplayCoin = isFirstPass ? levelCfg.FirstGold : levelCfg.Gold;
        if (storeCoin > 0)
            rewards.Add(new XDlcRelinkReward { Id = DlcRelinkModule.StoreCoinItemId, Type = DlcRelinkModule.RewardTypeItem, Count = storeCoin });
        if (gameplayCoin > 0)
            rewards.Add(new XDlcRelinkReward { Id = DlcRelinkModule.GameplayCoinItemId, Type = DlcRelinkModule.RewardTypeItem, Count = gameplayCoin });

        var (dropGroupIds, _, _) = ResolveDropGroupsForStage(
            levelCfg,
            subMode,
            challengeRankId,
            isFirstPass,
            casualDropUpUsed,
            rankDropUpUsed);
        if (dropGroupIds is { Count: > 0 })
        {
            Random rng = CreateDeterministicRng(playerId, levelId, Math.Max(1, passOrdinal));
            foreach (var rolled in RollDropPreviews(dropGroupIds, rng))
                rewards.Add(rolled);
        }

        return rewards;
    }

    /// <summary>
    /// Builds 12-arg <c>RpcGameplayDropPlay</c> args for <c>XGameplayDrop</c>.
    /// [0] NpcUuid, [1] Duration, [2] DropPower, [3] DropRatio, [4] Direction, [5] AngleRange,
    /// [6] StartPoint, [7] MinDistance, [8] MaxDistance, [9] HoriSpeedMultiplier, [10] VertSpeedMultiplier, [11] MaxEffectNum.
    /// AscNet policy (missing-retail): neutral radial scatter parameters used because online drop physics args
    /// are normally synthesized by the proprietary game server rather than a client TSV.
    /// </summary>
    internal static byte[] BuildGameplayDropPlayArgs(int sourceNpcUuid, float durationSeconds, int rewardCount)
    {
        return BigWorldModule.Pack((ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(12);
            BigWorldXRpc.WriteInt(ref w, sourceNpcUuid);
            w.Write(durationSeconds);
            w.Write(1.0f);
            w.Write(1.0f);
            w.Write(0.0f);
            w.Write(360.0f);
            w.Write(string.Empty);
            w.Write(2.0f);
            w.Write(6.0f);
            w.Write(1.0f);
            w.Write(1.0f);
            BigWorldXRpc.WriteInt(ref w, Math.Clamp(rewardCount, 1, 20));
        });
    }

    /// <summary>
    /// Computes team FinalRanking score from cleared stages, difficulty rank, and clear time
    /// (AscNet policy: strictly positive deterministic score derived from authoritative rank &amp; clear time).
    /// </summary>
    internal static long ComputeFinalRankingTeamScore(int challengeRankId, int clearedStages, int finishTimeSeconds)
    {
        int baseScore = FinalRankings.Value.TryGetValue(challengeRankId, out var rankCfg)
            ? Math.Max(100, rankCfg.RankScore + rankCfg.BaseWinScore * 10)
            : 1000;
        int stageBonus = Math.Max(1, clearedStages) * 500;
        int speedBonus = Math.Max(0, 1800 - Math.Clamp(finishTimeSeconds, 1, 1800));
        return baseScore + stageBonus + speedBonus;
    }

    /// <summary>
    /// Persists an online Relink fight outcome for a local player on their authenticated main <see cref="Session"/>,
    /// pushes inventory/character/relink updates + <see cref="DlcBossSettleResponse"/>, and (on FinalRanking fights)
    /// records rank progression &amp; optional P2P leaderboard publication (Host publishes, Guests persist locally).
    /// </summary>
    internal static DlcFightLocalSettleSummary? SettleLocalPlayer(
        Session mainSession,
        DlcFightSettleDescriptor desc,
        bool publishFinalRankingToP2P)
    {
        if (mainSession.State is not SessionState.Authenticated)
            return null;

        DlcFightLocalSettleSummary? summary = null;
        bool executed = mainSession.TryExecuteLocked(() =>
        {
            summary = SettleLocalPlayerLocked(mainSession, desc, publishFinalRankingToP2P);
        });
        return executed ? summary : null;
    }

    private static DlcFightLocalSettleSummary SettleLocalPlayerLocked(
        Session session,
        DlcFightSettleDescriptor desc,
        bool publishFinalRankingToP2P)
    {
        var state = DlcRelinkModule.EnsureState(session.player, DlcRelinkModule.Clock(), out _);
        long localPlayerId = session.player.PlayerData.Id;
        int primaryLevelId = desc.FinalLevelId > 0 ? desc.FinalLevelId : desc.InitialLevelId;
        Levels.Value.TryGetValue(primaryLevelId, out var primaryLevelCfg);

        int charId = desc.LocalCharacterId > 0 && state.Characters.ContainsKey(desc.LocalCharacterId)
            ? desc.LocalCharacterId
            : state.FightCharacterId;
        var ch = state.Characters[charId];
        int styleType = desc.LocalStyleType > 0 ? desc.LocalStyleType : ch.StyleType;

        var preSettleNpcDto = DlcRelinkModule.BuildRoomWorldNpcDto(session.player, state, charId, styleType);

        var changedRelink = new Dictionary<int, int>();
        var changedInv = new List<Item>();
        var createdEquips = new List<DlcRelinkEquipData>();
        var rewardGoods = new List<DlcRelinkRewardGoods>();
        var dropPreview = new List<XDlcRelinkReward>();
        bool isNewRecord = false;
        int totalGainedExp = 0;

        List<int> stageIds = desc.ClearedLevelIds.Count > 0
            ? desc.ClearedLevelIds
            : (primaryLevelId > 0 ? new List<int> { primaryLevelId } : new List<int>());

        int finishTime = Math.Max(1, desc.FinishTimeSeconds);
        bool isForceExit = desc.SettleState == SettleStateForceExit;
        bool isWin = !isForceExit && desc.IsWin;

        if (!isForceExit)
        {
            for (int stageIdx = 0; stageIdx < stageIds.Count; stageIdx++)
            {
                int stageLevelId = stageIds[stageIdx];
                if (!Levels.Value.TryGetValue(stageLevelId, out var levelCfg))
                    continue;

                if (!state.Levels.TryGetValue(stageLevelId, out var levelInfo))
                {
                    levelInfo = new DlcRelinkLevelRecord { Level = stageLevelId };
                    state.Levels[stageLevelId] = levelInfo;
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

                    if (stageLevelId == DlcRelinkModule.GetTeachingLevelId())
                        state.FinishedTutorial = true;

                    if (!ch.StylePassInfos.TryGetValue(styleType, out var stylePass))
                    {
                        stylePass = new DlcRelinkCharacterStylePassRecord { StyleType = styleType };
                        ch.StylePassInfos[styleType] = stylePass;
                    }
                    stylePass.LevelPassCounts[stageLevelId] = stylePass.LevelPassCounts.GetValueOrDefault(stageLevelId, 0) + 1;

                    int gainedExp = isFirstPass ? levelCfg.FirstExp : levelCfg.Exp;
                    if (gainedExp > 0)
                    {
                        int maxLevel = CharacterMaxLevels.Value.GetValueOrDefault(ch.CharacterId, 100);
                        DlcRelinkModule.ApplyCharacterExp(session, state, ch, gainedExp, maxLevel, out _);
                        totalGainedExp += gainedExp;
                    }

                    int storeCoin = isFirstPass ? levelCfg.FirstCoin : levelCfg.Coin;
                    int gameplayCoin = isFirstPass ? levelCfg.FirstGold : levelCfg.Gold;
                    var currencyGrants = new Dictionary<int, int>();
                    if (storeCoin > 0)
                    {
                        currencyGrants[DlcRelinkModule.StoreCoinItemId] = storeCoin;
                        dropPreview.Add(new XDlcRelinkReward { Id = DlcRelinkModule.StoreCoinItemId, Type = DlcRelinkModule.RewardTypeItem, Count = storeCoin });
                    }
                    if (gameplayCoin > 0)
                    {
                        currencyGrants[DlcRelinkModule.GameplayCoinItemId] = gameplayCoin;
                        dropPreview.Add(new XDlcRelinkReward { Id = DlcRelinkModule.GameplayCoinItemId, Type = DlcRelinkModule.RewardTypeItem, Count = gameplayCoin });
                    }

                    DlcRelinkModule.GrantItems(session, state, currencyGrants, changedRelink, changedInv, rewardGoods);

                    bool isCostUpNode = IsFinalRankingStageCostUp(desc.FinalRankingNodes, stageIdx, stageIds.Count);
                    var (dropIds, consumesBoost, isRankBoost) = ResolveDropGroupsForStage(
                        levelCfg,
                        desc.SubMode,
                        desc.ChallengeRankId,
                        isFirstPass,
                        state.CasualDropUpTimesUsed,
                        state.RankDropUpTimesUsed,
                        isCostUpNode);
                    if (consumesBoost)
                    {
                        if (isRankBoost)
                            state.RankDropUpTimesUsed++;
                        else
                            state.CasualDropUpTimesUsed++;
                    }
                    if (dropIds is { Count: > 0 })
                    {
                        var rng = CreateDeterministicRng(localPlayerId, stageLevelId, levelInfo.PassCount);
                        RollAndGrantDrops(session, state, dropIds, rng, changedRelink, changedInv, createdEquips, rewardGoods, dropPreview);
                    }
                }
                else if (stageLevelId == primaryLevelId)
                {
                    // Table-driven partial defeat currency when boss lost HP% >= LoserEffectBossHpPercent.
                    int minHpPct = DlcRelinkModule.ConfigInt("LoserEffectBossHpPercent", 0, 15);
                    int maxMulPct = DlcRelinkModule.ConfigInt("LoserRewardMaxPercent", 0, 80);
                    if (desc.BossLostHpPercent >= minHpPct && maxMulPct > 0)
                    {
                        int pct = Math.Clamp(desc.BossLostHpPercent, minHpPct, maxMulPct);
                        var partialGrants = new Dictionary<int, int>();
                        int coin = (int)Math.Floor(levelCfg.Coin * (pct / 100.0));
                        int gold = (int)Math.Floor(levelCfg.Gold * (pct / 100.0));
                        if (coin > 0) partialGrants[DlcRelinkModule.StoreCoinItemId] = coin;
                        if (gold > 0) partialGrants[DlcRelinkModule.GameplayCoinItemId] = gold;
                        if (partialGrants.Count > 0)
                            DlcRelinkModule.GrantItems(session, state, partialGrants, changedRelink, changedInv, rewardGoods);
                    }
                }
            }

            session.player.Save();
        }

        DlcRelinkFinalRankingSettleResult? finalRankingSettle = null;
        if (!isForceExit && desc.SubMode == DlcRelinkModule.RoomSubModeRank)
        {
            long teamScore = desc.TeamScore > 0
                ? desc.TeamScore
                : ComputeFinalRankingTeamScore(desc.ChallengeRankId, stageIds.Count, finishTime);
            finalRankingSettle = DlcRelinkModule.RecordFinalRankingResult(
                session,
                desc.ChallengeRankId,
                isWin,
                finishTime,
                teamScore,
                teamMembers: desc.RankTeamMembers,
                publishToP2P: publishFinalRankingToP2P,
                isTainted: false);
        }

        if (!isForceExit)
        {
            DlcRelinkModule.FlushItemPushes(session, changedRelink, changedInv);
            if (createdEquips.Count > 0)
                session.SendPush(new NotifyDlcRelinkNewEquip { EquipDatas = createdEquips });
            session.SendPush(new NotifyDlcRelinkCharacterData
            {
                Character = new List<DlcRelinkCharacterData> { DlcRelinkModule.BuildCharacterDto(ch) }
            });
            session.SendPush(new NotifyDlcRelinkData { DlcRelinkData = DlcRelinkModule.BuildActivityDto(state) });
        }

        int equLevel = DlcRelinkModule.GetCharacterEquipTotalAbility(state, ch);
        int talentScore = DlcRelinkModule.GetCharacterTalentScore(ch, styleType);
        int primaryScore = state.Levels.TryGetValue(primaryLevelId, out var primaryRec) ? primaryRec.Score : 0;

        var worldPlayers = new List<DlcRelinkWorldPlayerData>(desc.Roster.Count);
        var settleResults = new List<DlcRelinkPlayerSettleResult>(desc.Roster.Count);
        var resultPlayers = new Dictionary<long, DlcRelinkFightResultPlayerData>(desc.Roster.Count);
        int failLevelId = (!isWin && desc.SubMode == DlcRelinkModule.RoomSubModeRank) ? primaryLevelId : 0;

        foreach (var member in desc.Roster)
        {
            bool isSelf = member.ControllerId == desc.LocalControllerId;
            long displayId = isSelf ? localPlayerId : member.DisplayPlayerId;
            int memberEquLevel = isSelf ? equLevel : member.NpcData.RelinkEquLevel;
            int memberScore = isSelf ? primaryScore : 0;
            int memberCharId = isSelf ? ch.CharacterId : member.NpcData.Character.Id;
            int memberStyleType = isSelf ? styleType : member.NpcData.Character.StyleType;

            worldPlayers.Add(new DlcRelinkWorldPlayerData
            {
                Id = displayId,
                Name = isSelf ? (session.player.PlayerData.Name ?? member.Name) : member.Name,
                IsLeader = member.IsLeader,
                HeadPortraitId = isSelf ? (int)session.player.PlayerData.CurrHeadPortraitId : member.HeadPortraitId,
                HeadFrameId = isSelf ? (int)session.player.PlayerData.CurrHeadFrameId : member.HeadFrameId,
                OriginalLeaderId = desc.LeaderDisplayPlayerId,
                NpcList = new List<DlcRoomWorldNpcData> { isSelf ? preSettleNpcDto : member.NpcData }
            });

            settleResults.Add(new DlcRelinkPlayerSettleResult
            {
                PlayerId = displayId,
                Name = isSelf ? (session.player.PlayerData.Name ?? member.Name) : member.Name,
                HeadPortraitId = isSelf ? (int)session.player.PlayerData.CurrHeadPortraitId : member.HeadPortraitId,
                HeadFrameId = isSelf ? (int)session.player.PlayerData.CurrHeadFrameId : member.HeadFrameId,
                EquLevel = memberEquLevel,
                TalentScore = isSelf ? talentScore : member.NpcData.RelinkTalentScore,
                TotalScore = isSelf ? (equLevel + talentScore) : (member.NpcData.RelinkEquLevel + member.NpcData.RelinkTalentScore),
                Score = memberScore,
                IncrExp = isSelf ? totalGainedExp : 0,
                CharacterId = memberCharId,
                StyleType = memberStyleType
            });

            resultPlayers[displayId] = new DlcRelinkFightResultPlayerData
            {
                PlayerId = displayId,
                IsWin = isWin,
                IsSettled = true,
                SettleTime = finishTime,
                RelinkResultData = new DlcRelinkFightResultPlayerRelinkData
                {
                    FinalRankingFailLevelId = failLevelId,
                    EquLevel = memberEquLevel,
                    Score = memberScore,
                    CharacterId = memberCharId,
                    StyleType = memberStyleType
                }
            };
        }

        var flatRewardGoods = rewardGoods
            .Where(r => r.RewardGoods is not null)
            .Select(r => r.RewardGoods!)
            .ToList();

        var bossSettlePush = new DlcBossSettleResponse
        {
            SettleData = new DlcBossSettleData
            {
                ResultData = new DlcRelinkFightResultData
                {
                    WorldData = new DlcRelinkWorldData
                    {
                        Online = true,
                        WorldId = desc.WorldId,
                        LevelId = primaryLevelId,
                        RoomId = desc.RoomId,
                        WorldType = DlcRelinkModule.DlcWorldTypeRelink,
                        IsTeaching = primaryLevelId == DlcRelinkModule.GetTeachingLevelId(),
                        Players = worldPlayers
                    },
                    IsPlayerWin = isWin,
                    // XEnumConst.DlcWorld.SettleState: None=0 for both normal win and normal defeat; ForceExit=1 only for voluntary early quit.
                    SettleState = desc.SettleState,
                    FinishTime = finishTime,
                    FightUid = desc.FightId,
                    PlayerData = resultPlayers
                },
                RelinkSettleResult = new DlcRelinkSettleResult
                {
                    IsNewRecord = isNewRecord,
                    RewardGoodsList = rewardGoods,
                    SettleResults = settleResults,
                    FinalRankingSettle = finalRankingSettle
                },
                RewardGoodsList = flatRewardGoods
            }
        };

        session.SendPush(bossSettlePush);
        return new DlcFightLocalSettleSummary(dropPreview, bossSettlePush, finalRankingSettle);
    }

    internal static bool IsFinalRankingStageCostUp(
        IReadOnlyList<DlcRelinkFinalRankingNode>? nodes,
        int stageIndex,
        int totalStages)
    {
        if (nodes is { Count: > 0 })
        {
            var ordered = nodes.OrderBy(n => n.OrderIndex).ToList();
            if (stageIndex >= 0 && stageIndex < ordered.Count
                && FinalRankingNodesById.Value.TryGetValue(ordered[stageIndex].NodeId, out var nodeCfg))
            {
                return nodeCfg.CostUp != 0;
            }
        }
        return totalStages > 0 && stageIndex == totalStages - 1;
    }

    internal static (List<int>? DropGroupIds, bool ConsumesBoost, bool IsRankBoost) ResolveDropGroupsForStage(
        DlcRelinkLevelTable levelCfg,
        int subMode,
        int challengeRankId,
        bool isFirstPass,
        int casualDropUpUsed,
        int rankDropUpUsed,
        bool isFinalRankingCostUpNode = true)
    {
        if (subMode == DlcRelinkModule.RoomSubModeRank)
        {
            int rankMax = DlcRelinkModule.ConfigInt("FinalRankDropUpTimes", 0, 15);
            List<int>? boostedRankDrops = challengeRankId > 0
                && FinalRankings.Value.TryGetValue(challengeRankId, out var rankCfg)
                && rankCfg.DropGroupIds is { Count: > 0 }
                    ? rankCfg.DropGroupIds
                    : levelCfg.UpDropIds;
            // AscNet policy: all cleared stages of a boosted FinalRanking run roll boosted drops,
            // while RankDropUpTimesUsed increments only on authoritative CostUp == 1 nodes (1 per run).
            if (rankMax > 0 && rankDropUpUsed < rankMax && boostedRankDrops is { Count: > 0 })
                return (boostedRankDrops, isFinalRankingCostUpNode, true);
            return (levelCfg.DropIds, false, false);
        }

        if (isFirstPass && levelCfg.FirstDropIds is { Count: > 0 })
            return (levelCfg.FirstDropIds, false, false);

        if (!isFirstPass && levelCfg.UpDropIds is { Count: > 0 })
        {
            int casualMax = DlcRelinkModule.ConfigInt("CasualDropUpTimes", 0, 20);
            if (casualMax > 0 && casualDropUpUsed < casualMax)
                return (levelCfg.UpDropIds, true, false);
        }

        return (levelCfg.DropIds, false, false);
    }

    private static List<XDlcRelinkReward> RollDropPreviews(List<int> dropGroupIds, Random rng)
    {
        var rewards = new List<XDlcRelinkReward>();
        foreach (var picked in DlcRelinkModule.RollDropGroupRows(dropGroupIds, rng))
        {
            if (picked.RewardType == 1 && Equips.Value.ContainsKey(picked.RewardId))
            {
                int equipCount = Math.Max(1, picked.RewardNum);
                for (int n = 0; n < equipCount; n++)
                    rewards.Add(new XDlcRelinkReward { Id = picked.RewardId, Type = 1, Count = 1 });
            }
            else if (picked.RewardType is 2 or 3 && picked.RewardId > 0 && picked.RewardNum > 0)
            {
                rewards.Add(new XDlcRelinkReward
                {
                    Id = picked.RewardId,
                    Type = DlcRelinkModule.IsRelinkItem(picked.RewardId) ? DlcRelinkModule.RewardTypeRelinkItem : DlcRelinkModule.RewardTypeItem,
                    Count = picked.RewardNum
                });
            }
        }
        return rewards;
    }

    private static void RollAndGrantDrops(
        Session session,
        PlayerDlcRelinkState state,
        List<int> dropGroupIds,
        Random rng,
        Dictionary<int, int> changedRelink,
        List<Item> changedInv,
        List<DlcRelinkEquipData> createdEquips,
        List<DlcRelinkRewardGoods> outRewards,
        List<XDlcRelinkReward> outPreview)
    {
        int maxBag = DlcRelinkModule.ConfigInt("EquipMaxNumForOverflow", 0, 1050);
        var itemGrants = new Dictionary<int, int>();

        foreach (var picked in DlcRelinkModule.RollDropGroupRows(dropGroupIds, rng))
        {
            if (picked.RewardType == 1 && Equips.Value.ContainsKey(picked.RewardId))
            {
                int equipCount = Math.Max(1, picked.RewardNum);
                for (int n = 0; n < equipCount && state.Equips.Count < maxBag; n++)
                {
                    var eq = DlcRelinkModule.CreateEquipRecord(state, picked.RewardId, rng);
                    createdEquips.Add(DlcRelinkModule.BuildEquipDto(eq));
                    outRewards.Add(new DlcRelinkRewardGoods { EquipUid = eq.Uid });
                    outPreview.Add(new XDlcRelinkReward { Id = picked.RewardId, Type = 1, Count = 1 });
                }
            }
            else if (picked.RewardType is 2 or 3 && picked.RewardId > 0 && picked.RewardNum > 0)
            {
                itemGrants[picked.RewardId] = itemGrants.GetValueOrDefault(picked.RewardId, 0) + picked.RewardNum;
                outPreview.Add(new XDlcRelinkReward
                {
                    Id = picked.RewardId,
                    Type = DlcRelinkModule.IsRelinkItem(picked.RewardId) ? DlcRelinkModule.RewardTypeRelinkItem : DlcRelinkModule.RewardTypeItem,
                    Count = picked.RewardNum
                });
            }
        }

        if (itemGrants.Count > 0)
            DlcRelinkModule.GrantItems(session, state, itemGrants, changedRelink, changedInv, outRewards);
    }

    private static Random CreateDeterministicRng(long playerId, long saltA, long saltB)
    {
        Span<byte> buf = stackalloc byte[24];
        BitConverter.TryWriteBytes(buf[..8], playerId);
        BitConverter.TryWriteBytes(buf[8..16], saltA);
        BitConverter.TryWriteBytes(buf[16..24], saltB);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(buf, hash);
        int seed = BitConverter.ToInt32(hash[..4]);
        return new Random(seed);
    }
}

internal sealed class DlcFightSettleRosterEntry
{
    public byte ControllerId { get; init; }
    public long DisplayPlayerId { get; init; }
    public string Name { get; init; } = string.Empty;
    public bool IsLeader { get; init; }
    public int HeadPortraitId { get; init; }
    public int HeadFrameId { get; init; }
    public DlcRoomWorldNpcData NpcData { get; init; } = new();
}

internal sealed class DlcFightSettleDescriptor
{
    public string FightId { get; init; } = string.Empty;
    public string RoomId { get; init; } = string.Empty;
    public int WorldId { get; init; }
    public int InitialLevelId { get; init; }
    public int FinalLevelId { get; init; }
    public int SubMode { get; init; }
    public int ChallengeRankId { get; init; }
    public bool IsWin { get; init; }
    public int SettleState { get; init; }
    public int FinishTimeSeconds { get; init; }
    public int BossLostHpPercent { get; init; }
    public long TeamScore { get; init; }
    public byte LocalControllerId { get; init; }
    public int LocalCharacterId { get; init; }
    public int LocalStyleType { get; init; }
    public long LeaderDisplayPlayerId { get; init; }
    public List<int> ClearedLevelIds { get; init; } = new();
    public List<DlcRelinkFinalRankingNode> FinalRankingNodes { get; init; } = new();
    public List<DlcFightSettleRosterEntry> Roster { get; init; } = new();
    public List<DlcRelinkRankPlayerRecord> RankTeamMembers { get; init; } = new();
}
