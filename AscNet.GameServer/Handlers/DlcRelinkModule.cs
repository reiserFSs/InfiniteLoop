using System.Globalization;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Game;
using AscNet.Table.V2.client.dlcworld.dlcrelink;
using AscNet.Table.V2.share.condition;
using AscNet.Table.V2.share.dlcworld.dlcrelink;
using AscNet.Table.V2.share.item;

namespace AscNet.GameServer.Handlers;

/// <summary>
/// DlcRelink 7.0 ("Hyperlink Array", WorldId 902, WorldType 6, ActivityId 2, TimeId 52921).
/// Authoritative: share/dlcworld/dlcrelink/* and client/dlcworld/dlcrelink/* tables, CodeText 2530xxxx / 20045xxx,
/// Condition 8640xx, and the 7.0 client Lua contract (xmodule/xdlcrelink/*, xmodule/xdlcroom/*).
/// AscNet policy (not retail parity; authorized by AGENTS.md missing-retail policy):
/// - Equipment compose/absorb factor rolls, drop rolls, local FinalRanking leaderboard, room/prep simulation, and
///   solo/tutorial settlement rewards use deterministic server algorithms over the authoritative DlcRelink tables.
/// - DlcRelinkTalentTree.tsv is absent from the 7.0 loose table dump, so row UnlockPoint thresholds default to 0 on
///   the server while PreTalentId, ExclusiveTalent, Condition, UsePoint, UseCoin, PaidCostBitmap, and MaxLevel remain
///   enforced from the authoritative DlcRelinkTalent/TalentGroup/TalentTreeNode tables.
/// </summary>
public static partial class DlcRelinkModule
{
    public const int DlcWorldTypeRelink = 6;
    public const int RewardTypeItem = 1;
    public const int RewardTypeRelinkItem = 35;

    public const int StoreCoinItemId = 97070;
    public const int GameplayCoinItemId = 97072;

    public const int RelinkItemMinId = 34000000;
    public const int RelinkItemMaxId = 34999999;

    public const int MaxEquipSlotIndex = 5;
    public const int MainFactorInheritSlotIndex = 0;
    public const int FinalRankingHiddenLevelId = -1;

    // XEnumConst.DlcRelink.TalentState
    public const int TalentStateInactive = 0;
    public const int TalentStateActive = 1;
    public const int TalentStateSuspended = 2;

    // XEnumConst.DlcRelink.ItemType
    public const int ItemTypeShard = 0;
    public const int ItemTypeExpBook = 1;
    public const int ItemTypeEquipMaterial = 2;
    public const int ItemTypeTalentPoint = 3;

    // XEnumConst.DlcRelink.AbsorbMaterialEffectType
    public const int AbsorbEffectDoubleProb = 1;
    public const int AbsorbEffectFactorLevelUp = 2;
    public const int AbsorbEffectInheritSlot = 3;
    public const int AbsorbEffectResetFactorLevel = 4;

    // XEnumConst.DlcRelink.EquipRuleType
    public const int EquipRuleLock = 1;
    public const int EquipRuleDiscard = 2;

    // XEnumConst.DlcRelink.RoomSubMode
    public const int RoomSubModeCasual = 0;
    public const int RoomSubModeRank = 1;
    public const int RoomSubModeTraining = 10;

    // XEnumConst.DlcRelink.FinalRankingNodeType
    public const int NodeTypeOpen = 1;
    public const int NodeTypeHidden = 2;
    public const int NodeTypeFixed = 3;

    // XEnumConst.DlcRelink.PrepStage
    public const int PrepStageNone = 0;
    public const int PrepStageVote = 1;
    public const int PrepStagePrep = 2;
    public const int PrepStageLock = 3;

    // Official CodeText 2530xxxx / 20045xxx constants.
    internal const int CodeSuccess = 0;
    internal const int CodeMatchRoomIsFull = 20045004;
    internal const int CodeMatchRoomNotFound = 20045006;
    internal const int CodeMatchRoomInFight = 20045008;
    internal const int CodeMatchPlayerNotInMatchPool = 20045010;
    internal const int CodeMatchPlayerNotInRoom = 20045012;
    internal const int CodeMatchPlayerStateError = 20045014;
    internal const int CodeMatchPlayerNotLeader = 20045015;
    internal const int CodeMatchCanNotTransferLeaderToYourSelf = 20045016;
    internal const int CodeMatchPlayerNotFound = 20045017;
    internal const int CodeMatchRoomLeaderForceLeave = 20045018;
    internal const int CodeMatchPlayerIsMatching = 20045023;
    internal const int CodeMatchRoomSucceedNotDoIt = 20045045;
    internal const int CodeMatchRoomEnterWorldNotReady = 20045048;
    internal const int CodeRelinkActivityNotOpen = 25300001;
    internal const int CodeRelinkEquipTemplateNotFound = 25300002;
    internal const int CodeRelinkEquipTypeNotFound = 25300003;
    internal const int CodeRelinkEquipNotOwned = 25300004;
    internal const int CodeRelinkEquipAlreadyLocked = 25300006;
    internal const int CodeRelinkEquipUnlocked = 25300007;
    internal const int CodeRelinkEquipAlreadyWorn = 25300008;
    internal const int CodeRelinkEquipSlotNotMatch = 25300009;
    internal const int CodeRelinkEquipNotWorn = 25300010;
    internal const int CodeRelinkEquipSlotNotExist = 25300011;
    internal const int CodeRelinkEquipSlotNotEnough = 25300012;
    internal const int CodeRelinkCharacterDataNotFound = 25300013;
    internal const int CodeRelinkEquipBagIsFull = 25300014;
    internal const int CodeRelinkEquipPresetNameInvalid = 25300015;
    internal const int CodeRelinkEquipPresetNameTooLong = 25300016;
    internal const int CodeRelinkEquipPresetNotFound = 25300017;
    internal const int CodeRelinkEquipComposeTemplateNotFound = 25300018;
    internal const int CodeRelinkEquipComposeNotUnlocked = 25300019;
    internal const int CodeRelinkEquipComposePoolTemplateNotFound = 25300020;
    internal const int CodeRelinkEquipComposeCountIllegal = 25300022;
    internal const int CodeRelinkEquipBreakTemplateNotFound = 25300023;
    internal const int CodeRelinkNotEnoughCoin = 25300028;
    internal const int CodeRelinkNotExistCharacterId = 25300030;
    internal const int CodeRelinkCharacterStyleLocked = 25300032;
    internal const int CodeRelinkEmojiWheelOverLimit = 25300033;
    internal const int CodeRelinkEmojiWheelRepeat = 25300034;
    internal const int CodeRelinkEmojiNotExist = 25300035;
    internal const int CodeRelinkLevelNotExist = 25300039;
    internal const int CodeRelinkPreLevelNotPass = 25300041;
    internal const int CodeRelinkChapterNotExist = 25300042;
    internal const int CodeRelinkChapterConditionError = 25300045;
    internal const int CodeRelinkLevelConditionError = 25300046;
    internal const int CodeRelinkSetEmojiParamError = 25300053;
    internal const int CodeRelinkPlayerIsReady = 25300054;
    internal const int CodeRelinkStyleTypeError = 25300064;
    internal const int CodeRelinkSameStyleTypeError = 25300065;
    internal const int CodeRelinkCharacterNotExistStyleType = 25300066;
    internal const int CodeRelinkMainEquipNotAllowAbsorb = 25300067;
    internal const int CodeRelinkDeputyFactorIsEmpty = 25300068;
    internal const int CodeRelinkFactorSlotIsMax = 25300069;
    internal const int CodeRelinkFactorSlotNotFind = 25300070;
    internal const int CodeRelinkMatchParamError = 25300076;
    internal const int CodeRelinkConditionError = 25300077;
    internal const int CodeRelinkEquipCannotAbsorbSelf = 25300082;
    internal const int CodeRelinkPlayerLikeSelf = 25300091;
    internal const int CodeRelinkPlayerNotInTheRoom = 25300092;
    internal const int CodeRelinkPlayerIsMatching = 25300093;
    internal const int CodeRelinkAbsorbedEquipTypeNotMatch = 25300096;
    internal const int CodeRelinkTargetingComposeNeedEquipType = 25300097;
    internal const int CodeRelinkNoEquipToCompose = 25300098;
    internal const int CodeRelinkAbsorbMaterialInheritNumNotEnough = 25300100;
    internal const int CodeRelinkInheritFactorSlotNotExist = 25300101;
    internal const int CodeRelinkFactorSlotNoFactor = 25300102;
    internal const int CodeFinalRankingNotInOpenTime = 25300103;
    internal const int CodeFinalRankingConditionNotMet = 25300104;
    internal const int CodeFinalRankingDataError = 25300105;
    internal const int CodeFinalRankingVoteNotOpen = 25300107;
    internal const int CodeFinalRankingVoteAlreadyDone = 25300110;
    internal const int CodeFinalRankingRoomDissolvedByLeave = 25300111;
    internal const int CodeFinalRankingExactMatchRankNotSame = 25300113;
    internal const int CodeFinalRankingExactMatchNotRankMode = 25300114;
    internal const int CodeFinalRankingPrepNotStarted = 25300115;
    internal const int CodeFinalRankingPrepLocked = 25300116;
    internal const int CodeRelinkPrepareRoomDissolvedByLeave = 25300117;
    internal const int CodeRelinkPrepareNotStarted = 25300118;
    internal const int CodeRelinkPrepareLocked = 25300119;
    internal const int CodeRelinkAbsorbEquipIsEmpty = 25300122;
    internal const int CodeRelinkAbsorbEquipOverLimit = 25300123;
    internal const int CodeRelinkAbsorbEquipDuplicated = 25300124;
    internal const int CodeFinalRankingExactMatchNeedMatchTeammate = 25300125;
    internal const int CodeRelinkTalentTreeNotExist = 25301001;
    internal const int CodeRelinkTalentNotInTree = 25301002;
    internal const int CodeRelinkTalentNotExist = 25301003;
    internal const int CodeRelinkTalentNotActivated = 25301004;
    internal const int CodeRelinkTalentMaxLevel = 25301005;
    internal const int CodeRelinkTalentPreNotActivated = 25301007;
    internal const int CodeRelinkTalentExclusive = 25301009;
    internal const int CodeRelinkTalentPointNotEnough = 25301010;
    internal const int CodeRelinkTalentCoinNotEnough = 25301011;
    internal const int CodeRelinkItemTemplateNotFound = 25301101;
    internal const int CodeRelinkItemCountNotEnough = 25301102;
    internal const int CodeRelinkItemParamError = 25301104;
    internal const int CodeRelinkCharacterReachMaxLevel = 25301201;
    internal const int CodeRelinkCharacterNotExist = 25301202;
    internal const int CodeRelinkInvalidExpBook = 25301203;
    internal const int CodeRelinkExpBookNotEnough = 25301204;

    /// <summary>Test seam for deterministic clock checks; production uses wall clock.</summary>
    public static Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    // ---- Authoritative Table Caches ----

    private static readonly Lazy<List<DlcRelinkActivityTable>> Activities = new(() =>
        TableReaderV2.Parse<DlcRelinkActivityTable>().OrderBy(r => r.Id).ToList());

    private static readonly Lazy<DlcRelinkActivityTable> ActiveActivityCache = new(() =>
        Activities.Value.LastOrDefault(r => r.TimeId > 0) ?? Activities.Value.Last());

    private static readonly Lazy<Dictionary<string, DlcRelinkConfigTable>> Configs = new(() =>
        TableReaderV2.Parse<DlcRelinkConfigTable>().ToDictionary(r => r.Key, StringComparer.Ordinal));

    private static readonly Lazy<Dictionary<int, DlcRelinkChapterTable>> Chapters = new(() =>
        TableReaderV2.Parse<DlcRelinkChapterTable>().ToDictionary(r => r.ChapterId));

    private static readonly Lazy<Dictionary<int, DlcRelinkLevelTable>> Levels = new(() =>
        TableReaderV2.Parse<DlcRelinkLevelTable>().ToDictionary(r => r.LevelId));

    private static readonly Lazy<Dictionary<int, DlcRelinkCharacterTable>> CharactersByConfigId = new(() =>
        TableReaderV2.Parse<DlcRelinkCharacterTable>().ToDictionary(r => r.Id));

    private static readonly Lazy<Dictionary<int, List<DlcRelinkCharacterTable>>> CharactersByCharId = new(() =>
        TableReaderV2.Parse<DlcRelinkCharacterTable>()
            .GroupBy(r => r.CharacterId)
            .ToDictionary(g => g.Key, g => g.OrderBy(r => r.StyleType).ToList()));

    private static readonly Lazy<Dictionary<(int CharacterId, int Level), DlcRelinkCharacterLevelTable>> CharacterLevels = new(() =>
        TableReaderV2.Parse<DlcRelinkCharacterLevelTable>().ToDictionary(r => (r.CharacterId, r.Level)));

    private static readonly Lazy<Dictionary<int, int>> CharacterMaxLevels = new(() =>
        TableReaderV2.Parse<DlcRelinkCharacterLevelTable>()
            .GroupBy(r => r.CharacterId)
            .ToDictionary(g => g.Key, g => g.Max(r => r.Level)));

    private static readonly Lazy<Dictionary<int, DlcRelinkEquipTable>> Equips = new(() =>
        TableReaderV2.Parse<DlcRelinkEquipTable>().ToDictionary(r => r.Id));

    private static readonly Lazy<Dictionary<int, DlcRelinkEquipQualityTable>> EquipQualities = new(() =>
        TableReaderV2.Parse<DlcRelinkEquipQualityTable>().ToDictionary(r => r.Quality));

    private static readonly Lazy<Dictionary<int, DlcRelinkFactorDescTable>> FactorDescs = new(() =>
        TableReaderV2.Parse<DlcRelinkFactorDescTable>().ToDictionary(r => r.Id));

    private static readonly Lazy<Dictionary<int, DlcRelinkComposeTable>> Composes = new(() =>
        TableReaderV2.Parse<DlcRelinkComposeTable>().ToDictionary(r => r.Id));

    private static readonly Lazy<Dictionary<int, DlcRelinkComposePoolTable>> ComposePools = new(() =>
        TableReaderV2.Parse<DlcRelinkComposePoolTable>().ToDictionary(r => r.Id));

    private static readonly Lazy<Dictionary<int, DlcRelinkBreakTable>> Breaks = new(() =>
        TableReaderV2.Parse<DlcRelinkBreakTable>().ToDictionary(r => r.BreakId));

    private static readonly Lazy<Dictionary<int, DlcRelinkItemTable>> RelinkItemsTable = new(() =>
        TableReaderV2.Parse<DlcRelinkItemTable>().ToDictionary(r => r.Id));

    private static readonly Lazy<Dictionary<int, DlcRelinkAbsorbMaterialEffectTable>> AbsorbEffects = new(() =>
        TableReaderV2.Parse<DlcRelinkAbsorbMaterialEffectTable>().ToDictionary(r => r.Id));

    private static readonly Lazy<Dictionary<(int TalentId, int Level), DlcRelinkTalentTable>> Talents = new(() =>
        TableReaderV2.Parse<DlcRelinkTalentTable>().ToDictionary(r => (r.TalentId, r.Level)));

    private static readonly Lazy<Dictionary<int, int>> TalentMaxLevels = new(() =>
        TableReaderV2.Parse<DlcRelinkTalentMaxLevelTable>().ToDictionary(r => r.TalentId, r => r.MaxLevel));

    private static readonly Lazy<Dictionary<int, DlcRelinkTalentGroupTable>> TalentGroups = new(() =>
        TableReaderV2.Parse<DlcRelinkTalentGroupTable>().ToDictionary(r => r.Id));

    private static readonly Lazy<Dictionary<int, List<DlcRelinkTalentGroupTable>>> TalentGroupsByTreeId = new(() =>
        BuildTalentGroupsByTreeId());

    private static readonly Lazy<Dictionary<int, DlcRelinkTalentTemplateTable>> TalentTemplates = new(() =>
        TableReaderV2.Parse<DlcRelinkTalentTemplateTable>().ToDictionary(r => r.Id));

    private static readonly Lazy<Dictionary<int, DlcRelinkFinalRankingTable>> FinalRankings = new(() =>
        TableReaderV2.Parse<DlcRelinkFinalRankingTable>().ToDictionary(r => r.RankId));

    private static readonly Lazy<List<DlcRelinkFinalRankingTable>> FinalRankingsSorted = new(() =>
        TableReaderV2.Parse<DlcRelinkFinalRankingTable>().OrderBy(r => r.RankId).ToList());

    private static readonly Lazy<Dictionary<int, List<DlcRelinkFinalRankingNodeTable>>> FinalRankingNodesByGroup = new(() =>
        TableReaderV2.Parse<DlcRelinkFinalRankingNodeTable>()
            .GroupBy(r => r.NodeGroupId)
            .ToDictionary(g => g.Key, g => g.OrderBy(r => r.NodeId).ToList()));

    private static readonly Lazy<Dictionary<int, DlcRelinkTextEmojiTable>> TextEmojis = new(() =>
        TableReaderV2.Parse<DlcRelinkTextEmojiTable>().ToDictionary(r => r.Id));

    private static readonly Lazy<Dictionary<int, List<DlcRelinkDropGroupTable>>> DropGroups = new(() =>
        TableReaderV2.Parse<DlcRelinkDropGroupTable>()
            .GroupBy(r => r.DropGroupId)
            .ToDictionary(g => g.Key, g => g.OrderBy(r => r.Id).ToList()));

    private static readonly Lazy<Dictionary<int, List<DlcRelinkRewardGroupTable>>> RewardGroups = new(() =>
        TableReaderV2.Parse<DlcRelinkRewardGroupTable>()
            .GroupBy(r => r.RewardGroupId)
            .ToDictionary(g => g.Key, g => g.OrderBy(r => r.Id).ToList()));

    private static readonly Lazy<Dictionary<int, ConditionTable>> ConditionsTable = new(() =>
        TableReaderV2.Parse<ConditionTable>().ToDictionary(r => r.Id));

    private static readonly Lazy<Dictionary<int, ItemTable>> GlobalItemsTable = new(() =>
        TableReaderV2.Parse<ItemTable>().ToDictionary(r => r.Id));

    internal static DlcRelinkActivityTable ActiveActivity => ActiveActivityCache.Value;

    private static Dictionary<int, List<DlcRelinkTalentGroupTable>> BuildTalentGroupsByTreeId()
    {
        var groupNodes = TableReaderV2.Parse<DlcRelinkTalentGroupNodeTable>().ToDictionary(r => r.TalentGroup);
        var treeNodes = TableReaderV2.Parse<DlcRelinkTalentTreeNodeTable>().ToDictionary(r => r.TreeId);
        var groupsById = TalentGroups.Value;
        var result = new Dictionary<int, List<DlcRelinkTalentGroupTable>>();

        foreach (var (treeId, treeNode) in treeNodes)
        {
            var list = new List<DlcRelinkTalentGroupTable>();
            int rowCount = treeNode.NodeIds?.Count ?? 0;
            // DlcRelinkTalentTree.tsv is absent from loose 7.0 bytes; authoritative TalentGroupNode keys are TreeId * 1000 + rowIndex (1..9).
            for (int row = 1; row <= rowCount; row++)
            {
                int talentGroupId = treeId * 1000 + row;
                if (!groupNodes.TryGetValue(talentGroupId, out var groupNode) || groupNode.NodeIds is null)
                    continue;
                foreach (int nodeId in groupNode.NodeIds)
                {
                    if (groupsById.TryGetValue(nodeId, out var rowEntry))
                        list.Add(rowEntry);
                }
            }
            result[treeId] = list;
        }
        return result;
    }

    internal static int ConfigInt(string key, int index = 0, int fallback = 0)
    {
        if (Configs.Value.TryGetValue(key, out var row) && row.Param is not null && index >= 0 && index < row.Param.Count)
            return row.Param[index];
        return fallback;
    }

    internal static int GetTeachingLevelId() => ConfigInt("TutorialLevelId", 0, 9021);

    // ---- Static Integrator Helpers ----

    /// <summary>
    /// Integrator hook for AccountModule login sequence. Pushes NotifyDlcRelinkData.
    /// </summary>
    public static void SendLoginNotify(Session session)
    {
        var state = EnsureState(session.player, Clock(), out bool mutated);
        if (mutated)
            session.player.Save();

        session.SendPush(new NotifyDlcRelinkData
        {
            DlcRelinkData = BuildActivityDto(state)
        });
    }

    /// <summary>
    /// Integrator hook for AccountModule TimeLimitCtrl list (emits open windows for DlcRelink TimeId 52921 and FinalRanking TimeId 52922
    /// under AscNet missing-retail calendar policy).
    /// </summary>
    public static IEnumerable<TimeLimitCtrlConfigList> BuildTimeLimits(DateTimeOffset now)
    {
        long start = now.AddDays(-7).ToUnixTimeSeconds();
        long end = now.AddDays(365).ToUnixTimeSeconds();
        var ids = new HashSet<long>();
        if (ActiveActivity.TimeId > 0)
            ids.Add(ActiveActivity.TimeId);
        int rankTimeId = ConfigInt("FinalRankingOpenTimeId");
        if (rankTimeId > 0)
            ids.Add(rankTimeId);
        foreach (var ch in Chapters.Value.Values)
        {
            if (ch.TimeId > 0)
                ids.Add(ch.TimeId);
        }

        foreach (long id in ids.OrderBy(x => x))
        {
            yield return new TimeLimitCtrlConfigList
            {
                Id = id,
                StartTime = start,
                EndTime = end
            };
        }
    }

    /// <summary>Returns true if templateId belongs to the RelinkItem range (RewardType = 35, 34000000..34999999).</summary>
    public static bool IsRelinkItem(int templateId) =>
        templateId is >= RelinkItemMinId and <= RelinkItemMaxId && RelinkItemsTable.Value.ContainsKey(templateId);

    /// <summary>
    /// Integrator hook for RewardHandler (RewardType.RelinkItem = 35).
    /// Credits the item into player.DlcRelink.RelinkItems capped at DlcRelinkItem.MaxCount and persists.
    /// Returns the actual granted quantity.
    /// </summary>
    public static int GrantRelinkItem(Player player, int templateId, int count) =>
        GrantRelinkItem(player, templateId, count, session: null, save: true);

    /// <summary>
    /// Session-aware overload that persists and pushes NotifyDlcRelinkItem when a live session is provided.
    /// </summary>
    public static int GrantRelinkItem(Player player, int templateId, int count, Session? session) =>
        GrantRelinkItem(player, templateId, count, session, save: true);

    /// <summary>
    /// Transactional overload for RewardHandler: when save == false, stages the mutation in memory without
    /// calling player.Save() or emitting a push so callers can persist atomically, roll back via
    /// SnapshotRelinkItems/RestoreRelinkItems, and emit pushes via PushRelinkItems after persistence succeeds.
    /// </summary>
    public static int GrantRelinkItem(Player player, int templateId, int count, Session? session, bool save)
    {
        if (count <= 0)
            return 0;
        if (!RelinkItemsTable.Value.TryGetValue(templateId, out var itemCfg))
            throw new InvalidDataException($"Unknown DlcRelinkItem templateId {templateId}.");

        var state = EnsureState(player, Clock(), out _);
        int maxCount = itemCfg.MaxCount > 0 ? itemCfg.MaxCount : int.MaxValue;
        int current = state.RelinkItems.GetValueOrDefault(templateId, 0);
        int next = (int)Math.Min(maxCount, (long)current + count);
        int granted = next - current;
        if (granted <= 0)
            return 0;

        state.RelinkItems[templateId] = next;
        if (save)
        {
            player.Save();
            if (session is not null)
            {
                session.SendPush(new NotifyDlcRelinkItem
                {
                    ChangedItems = new Dictionary<int, int> { [templateId] = next }
                });
            }
        }
        return granted;
    }

    /// <summary>Returns a rollback snapshot of player.DlcRelink.RelinkItems for transactional reward batches.</summary>
    public static Dictionary<int, int> SnapshotRelinkItems(Player player) =>
        player.DlcRelink?.RelinkItems is not null
            ? new Dictionary<int, int>(player.DlcRelink.RelinkItems)
            : new Dictionary<int, int>();

    /// <summary>Restores player.DlcRelink.RelinkItems from a rollback snapshot taken before a failed batch.</summary>
    public static void RestoreRelinkItems(Player player, Dictionary<int, int> snapshot)
    {
        if (player.DlcRelink is null)
            return;
        player.DlcRelink.RelinkItems = snapshot is not null
            ? new Dictionary<int, int>(snapshot)
            : new Dictionary<int, int>();
    }

    /// <summary>Pushes current NotifyDlcRelinkItem balances for post-commit sync and RewardHandler replay.</summary>
    public static void PushRelinkItems(Session session, Player player, IEnumerable<int>? templateIds = null)
    {
        var state = EnsureState(player, Clock(), out _);
        var changed = new Dictionary<int, int>();
        if (templateIds is not null)
        {
            foreach (int templateId in templateIds)
                changed[templateId] = state.RelinkItems.GetValueOrDefault(templateId, 0);
        }
        if (changed.Count == 0)
        {
            foreach (var (id, count) in state.RelinkItems)
                changed[id] = count;
        }
        if (changed.Count > 0)
        {
            session.SendPush(new NotifyDlcRelinkItem { ChangedItems = changed });
        }
    }

    /// <summary>Integrator hook for DlcModule single-fight routing (WorldId 902).</summary>
    public static bool OwnsDlcWorld(int worldId) => worldId > 0 && worldId == ActiveActivity.WorldId;

    /// <summary>Integrator hook for DlcModule settle routing.</summary>
    public static bool OwnsDlcSettleWorld(Packet.Request packet)
    {
        try
        {
            var probe = packet.Deserialize<DlcSettleOwnershipProbe>();
            int worldId = probe?.DlcReportWorldResult?.DlcFightSettleData?.WorldData?.WorldId ?? 0;
            return OwnsDlcWorld(worldId);
        }
        catch
        {
            return false;
        }
    }

    // ---- State Initialization & Normalization ----

    internal static PlayerDlcRelinkState EnsureState(Player player, DateTimeOffset now, out bool mutated)
    {
        mutated = false;
        var state = player.DlcRelink;
        if (state is null)
        {
            state = new PlayerDlcRelinkState();
            player.DlcRelink = state;
            mutated = true;
        }

        var activity = ActiveActivity;
        if (state.ActivityId != activity.Id)
        {
            state.ActivityId = activity.Id;
            mutated = true;
        }

        if (state.NextEquipUid < 1)
        {
            state.NextEquipUid = 1;
            mutated = true;
        }

        // Ensure all activity BattleCharacterIds exist with valid default style & talent tree shells.
        if (activity.BattleCharacterIds is not null)
        {
            foreach (int charId in activity.BattleCharacterIds)
            {
                if (!state.Characters.TryGetValue(charId, out var ch) || ch is null)
                {
                    ch = CreateDefaultCharacterRecord(charId);
                    state.Characters[charId] = ch;
                    mutated = true;
                }
                else
                {
                    if (ch.CharacterId != charId)
                    {
                        ch.CharacterId = charId;
                        mutated = true;
                    }
                    if (ch.Level < 1)
                    {
                        ch.Level = 1;
                        mutated = true;
                    }
                    if (EnsureCharacterTrees(ch))
                        mutated = true;
                }
            }

            if (state.FightCharacterId <= 0 || !state.Characters.ContainsKey(state.FightCharacterId))
            {
                state.FightCharacterId = activity.BattleCharacterIds.FirstOrDefault();
                mutated = true;
            }
        }

        int initialRankId = FinalRankingsSorted.Value.FirstOrDefault()?.RankId ?? 1;
        if (state.FinalRankingId <= 0)
        {
            state.FinalRankingId = initialRankId;
            mutated = true;
        }
        if (state.FinalRankingHistoryMaxRankId <= 0)
        {
            state.FinalRankingHistoryMaxRankId = state.FinalRankingId;
            mutated = true;
        }

        long nowUnix = now.ToUnixTimeSeconds();
        long currentWeek = TaskModule.CurrentWeeklyResetPeriod(nowUnix);
        if (state.DropUpResetWeek != currentWeek)
        {
            state.DropUpResetWeek = currentWeek;
            state.CasualDropUpTimesUsed = 0;
            state.RankDropUpTimesUsed = 0;
            mutated = true;
        }

        long currentDay = TaskModule.CurrentDailyResetPeriod(nowUnix);
        if (state.DailyResetDay != currentDay)
        {
            state.DailyResetDay = currentDay;
            mutated = true;
        }

        return state;
    }

    private static DlcRelinkCharacterRecord CreateDefaultCharacterRecord(int characterId)
    {
        int defaultStyle = 1;
        if (CharactersByCharId.Value.TryGetValue(characterId, out var styles) && styles.Count > 0)
            defaultStyle = styles.FirstOrDefault(s => s.IsDefaultTag == 1)?.StyleType ?? styles[0].StyleType;

        var ch = new DlcRelinkCharacterRecord
        {
            CharacterId = characterId,
            StyleType = defaultStyle,
            Level = 1,
            Exp = 0,
            TotalTalentPoint = GetCharacterLevelTalentPoint(characterId, 1)
        };
        EnsureCharacterTrees(ch);
        return ch;
    }

    private static bool EnsureCharacterTrees(DlcRelinkCharacterRecord ch)
    {
        bool changed = false;
        if (!CharactersByCharId.Value.TryGetValue(ch.CharacterId, out var styles))
            return false;

        foreach (var styleCfg in styles)
        {
            if (!ch.TalentTrees.TryGetValue(styleCfg.StyleType, out var tree) || tree is null)
            {
                ch.TalentTrees[styleCfg.StyleType] = new DlcRelinkTalentTreeRecord
                {
                    TreeId = styleCfg.TreeId,
                    UsedTalentPoints = 0
                };
                changed = true;
            }
            else if (tree.TreeId != styleCfg.TreeId)
            {
                tree.TreeId = styleCfg.TreeId;
                changed = true;
            }
        }
        return changed;
    }

    // ---- Condition Evaluation (Condition.tsv 8640xx + formula) ----

    internal static bool IsConditionSatisfied(Session session, PlayerDlcRelinkState state, int conditionId)
    {
        if (conditionId <= 0)
            return true;
        if (!ConditionsTable.Value.TryGetValue(conditionId, out var cfg))
            return false;

        if (!string.IsNullOrWhiteSpace(cfg.Formula))
            return EvaluateFormula(session, state, cfg.Formula);

        int p0 = cfg.Params is { Count: > 0 } ? cfg.Params[0] : 0;
        int p1 = cfg.Params is { Count: > 1 } ? cfg.Params[1] : 0;
        int p2 = cfg.Params is { Count: > 2 } ? cfg.Params[2] : 0;
        int p3 = cfg.Params is { Count: > 3 } ? cfg.Params[3] : 0;
        int p4 = cfg.Params is { Count: > 4 } ? cfg.Params[4] : 0;

        return cfg.Type switch
        {
            23002 => CheckChapterPassCount(state, p0, p1, p2),
            23003 => CheckCharacterLevel(state, p0, p1),
            23004 => CheckUseCharacterPassLevelTimes(state, p0, p1, p2, p3, p4),
            23005 => true,
            23006 => (DlcRoomModule.GetRoomForPlayer(session.player.PlayerData.Id) is not null) == (p0 == 1),
            23009 => state.FinalRankingHistoryMaxRankId >= p0,
            23010 => CheckChapterFirstPassCount(state, p0, p1),
            23011 => (DlcRoomModule.IsPlayerRoomLeader(session.player.PlayerData.Id) ? 1 : 0) == p0,
            _ => GuildModule.ConditionSatisfied(session, conditionId, new HashSet<int>())
        };
    }

    private static bool EvaluateFormula(Session session, PlayerDlcRelinkState state, string formula)
    {
        string[] orParts = formula.Split('|', StringSplitOptions.RemoveEmptyEntries);
        foreach (string orPart in orParts)
        {
            string[] andParts = orPart.Split('&', StringSplitOptions.RemoveEmptyEntries);
            bool allTrue = true;
            foreach (string rawId in andParts)
            {
                if (int.TryParse(rawId.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int subId)
                    && !IsConditionSatisfied(session, state, subId))
                {
                    allTrue = false;
                    break;
                }
            }
            if (allTrue)
                return true;
        }
        return false;
    }

    private static bool CheckChapterPassCount(PlayerDlcRelinkState state, int chapterId, int levelId, int count)
    {
        int total = 0;
        foreach (var (_, info) in state.Levels)
        {
            if (levelId != 0 && info.Level != levelId)
                continue;
            if (!Levels.Value.TryGetValue(info.Level, out var levelCfg))
                continue;
            if (chapterId != 0 && levelCfg.ChapterId != chapterId)
                continue;
            total += info.PassCount;
        }
        if (levelId == GetTeachingLevelId() && state.FinishedTutorial && total < 1)
            total = 1;
        return total >= count;
    }

    private static bool CheckUseCharacterPassLevelTimes(
        PlayerDlcRelinkState state,
        int characterId,
        int styleType,
        int chapterId,
        int levelId,
        int times)
    {
        int total = 0;
        foreach (var (cid, ch) in state.Characters)
        {
            if (characterId != 0 && cid != characterId)
                continue;
            foreach (var (sType, passInfo) in ch.StylePassInfos)
            {
                if (styleType != 0 && sType != styleType)
                    continue;
                foreach (var (lvId, passCount) in passInfo.LevelPassCounts)
                {
                    if (levelId != 0 && lvId != levelId)
                        continue;
                    if (chapterId != 0 && (!Levels.Value.TryGetValue(lvId, out var lvCfg) || lvCfg.ChapterId != chapterId))
                        continue;
                    total += passCount;
                }
            }
        }
        return total >= times;
    }

    private static bool CheckCharacterLevel(PlayerDlcRelinkState state, int characterId, int needLevel)
    {
        if (characterId > 0)
            return state.Characters.TryGetValue(characterId, out var ch) && ch.Level >= needLevel;

        int maxLevel = state.Characters.Values.Count > 0 ? state.Characters.Values.Max(c => c.Level) : 0;
        return maxLevel >= needLevel;
    }

    private static bool CheckChapterFirstPassCount(PlayerDlcRelinkState state, int chapterId, int needCount)
    {
        if (chapterId <= 0 || needCount <= 0)
            return false;
        if (!Chapters.Value.TryGetValue(chapterId, out var chapter) || chapter.LevelIds is null)
            return false;

        int count = 0;
        foreach (int levelId in chapter.LevelIds)
        {
            if (state.Levels.TryGetValue(levelId, out var info) && info.FirstPass)
                count++;
        }
        return count >= needCount;
    }

    internal static bool IsFinalRankingOpen(Session session, PlayerDlcRelinkState state, out int errorCode)
    {
        int timeId = ConfigInt("FinalRankingOpenTimeId");
        // Enforce explicit schedule when registered; under AscNet missing-retail policy an unscheduled 7.0 TimeId defaults open.
        if (timeId > 0 && ActivityScheduleService.TryGet(timeId, out var schedule) && !schedule.IsOpen(Clock()))
        {
            errorCode = CodeFinalRankingNotInOpenTime;
            return false;
        }
        if (Configs.Value.TryGetValue("FinalRankingOpenCondition", out var condRow) && condRow.Param is not null)
        {
            foreach (int condId in condRow.Param)
            {
                if (condId > 0 && !IsConditionSatisfied(session, state, condId))
                {
                    errorCode = CodeFinalRankingConditionNotMet;
                    return false;
                }
            }
        }
        errorCode = CodeSuccess;
        return true;
    }

    // ---- Shared Currency / Item Helpers ----

    internal static bool HasCost(Session session, PlayerDlcRelinkState state, int itemId, int count)
    {
        if (count <= 0)
            return true;
        if (IsRelinkItem(itemId))
            return state.RelinkItems.GetValueOrDefault(itemId, 0) >= count;

        var invItem = session.inventory.Items.FirstOrDefault(i => i.Id == itemId);
        return (invItem?.Count ?? 0) >= count;
    }

    internal static void ConsumeCosts(
        Session session,
        PlayerDlcRelinkState state,
        Dictionary<int, int> costs,
        Dictionary<int, int> changedRelinkItems,
        List<Item> changedInventoryItems)
    {
        foreach (var (itemId, count) in costs)
        {
            if (count <= 0)
                continue;
            if (IsRelinkItem(itemId))
            {
                int next = Math.Max(0, state.RelinkItems.GetValueOrDefault(itemId, 0) - count);
                state.RelinkItems[itemId] = next;
                changedRelinkItems[itemId] = next;
            }
            else
            {
                var updated = session.inventory.Do(itemId, -count);
                changedInventoryItems.Add(updated);
            }
        }
    }

    internal static void GrantItems(
        Session session,
        PlayerDlcRelinkState state,
        Dictionary<int, int> grants,
        Dictionary<int, int> changedRelinkItems,
        List<Item> changedInventoryItems,
        List<DlcRelinkRewardGoods> outRewards)
    {
        foreach (var (itemId, count) in grants)
        {
            if (count <= 0)
                continue;
            if (IsRelinkItem(itemId))
            {
                var itemCfg = RelinkItemsTable.Value[itemId];
                int maxCount = itemCfg.MaxCount > 0 ? itemCfg.MaxCount : int.MaxValue;
                int current = state.RelinkItems.GetValueOrDefault(itemId, 0);
                int next = (int)Math.Min(maxCount, (long)current + count);
                state.RelinkItems[itemId] = next;
                changedRelinkItems[itemId] = next;
                outRewards.Add(new DlcRelinkRewardGoods
                {
                    RewardGoods = new RewardGoods
                    {
                        RewardType = RewardTypeRelinkItem,
                        TemplateId = itemId,
                        Count = count
                    }
                });
            }
            else
            {
                var updated = session.inventory.Do(itemId, count);
                changedInventoryItems.Add(updated);
                outRewards.Add(new DlcRelinkRewardGoods
                {
                    RewardGoods = new RewardGoods
                    {
                        RewardType = RewardTypeItem,
                        TemplateId = itemId,
                        Count = count
                    }
                });
            }
        }
    }

    internal static void FlushItemPushes(Session session, Dictionary<int, int> changedRelinkItems, List<Item> changedInventoryItems)
    {
        if (changedInventoryItems.Count > 0)
        {
            session.inventory.Save();
            session.SendPush(new NotifyItemDataList
            {
                ItemDataList = changedInventoryItems
            });
        }
        if (changedRelinkItems.Count > 0)
        {
            session.SendPush(new NotifyDlcRelinkItem
            {
                ChangedItems = changedRelinkItems
            });
        }
    }

    // ---- Equipment Construction & Ability Helpers ----

    internal static int GetEquipMaxDeputySlotCount(int templateId)
    {
        if (!Equips.Value.TryGetValue(templateId, out var equipCfg))
            return 0;
        int baseSlots = EquipQualities.Value.TryGetValue(equipCfg.Quality, out var qualityCfg)
            ? qualityCfg.DeputyFactorNum
            : 0;
        if (equipCfg.Type == 1)
        {
            int extra = ConfigInt("CoreEquipExtraFactorSlotNum", equipCfg.Quality - 1, 0);
            return baseSlots + extra;
        }
        return baseSlots;
    }

    internal static int GetMaxMainFactorLevel(int templateId, out int maxIndex)
    {
        maxIndex = 0;
        if (!Equips.Value.TryGetValue(templateId, out var cfg) || cfg.MainFactorLevel is null || cfg.MainFactorLevel.Count == 0)
            return 0;

        int maxLevel = cfg.MainFactorLevel[0];
        for (int i = 1; i < cfg.MainFactorLevel.Count; i++)
        {
            if (cfg.MainFactorLevel[i] > maxLevel)
            {
                maxLevel = cfg.MainFactorLevel[i];
                maxIndex = i;
            }
        }
        return maxLevel;
    }

    internal static int GetFactorAbilityForLevel(int templateId, int level)
    {
        if (!Equips.Value.TryGetValue(templateId, out var cfg) || cfg.FactorAbility is null || cfg.FactorAbility.Count == 0)
            return 0;
        if (cfg.MainFactorLevel is not null)
        {
            for (int i = 0; i < cfg.MainFactorLevel.Count && i < cfg.FactorAbility.Count; i++)
            {
                if (cfg.MainFactorLevel[i] == level)
                    return cfg.FactorAbility[i];
            }
        }
        GetMaxMainFactorLevel(templateId, out int maxIndex);
        return maxIndex < cfg.FactorAbility.Count ? cfg.FactorAbility[maxIndex] : cfg.FactorAbility[^1];
    }

    internal static int RecalculateEquipAbility(DlcRelinkEquipRecord equip)
    {
        if (!Equips.Value.TryGetValue(equip.TemplateId, out var cfg))
            return 0;

        int total = cfg.Ability;
        foreach (var attr in equip.MainFactors)
            total += GetFactorAbilityForLevel(attr.EquipTemplate, attr.Level);

        foreach (var (_, slot) in equip.AttributeSlots)
        {
            foreach (var attr in slot.Attributes)
                total += GetFactorAbilityForLevel(attr.EquipTemplate, attr.Level);
        }

        equip.EquipAbility = total;
        return total;
    }

    // AscNet policy (missing-retail): deterministic weighted main-factor level roll using DlcRelinkEquip.LevelWeights.
    internal static int RollMainFactorLevel(DlcRelinkEquipTable equipCfg, Random rng)
    {
        if (equipCfg.MainFactorLevel is null || equipCfg.MainFactorLevel.Count == 0)
            return 1;
        if (equipCfg.LevelWeights is null || equipCfg.LevelWeights.Count == 0)
            return equipCfg.MainFactorLevel[0];

        int count = Math.Min(equipCfg.MainFactorLevel.Count, equipCfg.LevelWeights.Count);
        int totalWeight = 0;
        for (int i = 0; i < count; i++)
            totalWeight += Math.Max(0, equipCfg.LevelWeights[i]);

        if (totalWeight <= 0)
            return equipCfg.MainFactorLevel[0];

        int roll = rng.Next(totalWeight);
        int acc = 0;
        for (int i = 0; i < count; i++)
        {
            acc += Math.Max(0, equipCfg.LevelWeights[i]);
            if (roll < acc)
                return equipCfg.MainFactorLevel[i];
        }
        return equipCfg.MainFactorLevel[count - 1];
    }

    internal static DlcRelinkEquipRecord CreateEquipRecord(PlayerDlcRelinkState state, int templateId, Random rng)
    {
        var cfg = Equips.Value[templateId];
        long uid = state.NextEquipUid++;
        int rolledLevel = RollMainFactorLevel(cfg, rng);

        var equip = new DlcRelinkEquipRecord
        {
            Uid = uid,
            TemplateId = templateId,
            MainFactors = cfg.MainFactorId > 0
                ? new List<DlcRelinkEquipAttributeRecord>
                {
                    new()
                    {
                        FactorId = cfg.MainFactorId,
                        Level = rolledLevel,
                        EquipTemplate = templateId,
                        IsActive = true
                    }
                }
                : new List<DlcRelinkEquipAttributeRecord>()
        };

        ApplyAutoMarkRules(state, equip, cfg);
        RecalculateEquipAbility(equip);
        state.Equips.Add(equip);
        return equip;
    }

    private static void ApplyAutoMarkRules(PlayerDlcRelinkState state, DlcRelinkEquipRecord equip, DlcRelinkEquipTable cfg)
    {
        bool matchesLock = MatchesMarkRule(state.EquipsMarkSettings.GetValueOrDefault(EquipRuleLock), equip, cfg);
        bool matchesDiscard = MatchesMarkRule(state.EquipsMarkSettings.GetValueOrDefault(EquipRuleDiscard), equip, cfg);
        if (matchesLock)
        {
            equip.IsLocked = true;
            equip.IsDiscarded = false;
        }
        else if (matchesDiscard)
        {
            equip.IsDiscarded = true;
            equip.IsLocked = false;
        }
    }

    private static bool MatchesMarkRule(DlcRelinkEquipMarkSettingRecord? rule, DlcRelinkEquipRecord equip, DlcRelinkEquipTable cfg)
    {
        if (rule is null)
            return false;
        bool hasAny = rule.EquipTypes != 0 || rule.QualityTypes != 0 || rule.FactorIds.Count > 0;
        if (!hasAny)
            return false;
        if (rule.EquipTypes != 0 && (rule.EquipTypes & (1 << cfg.Type)) == 0)
            return false;
        if (rule.QualityTypes != 0 && (rule.QualityTypes & (1 << cfg.Quality)) == 0)
            return false;
        if (rule.FactorIds.Count > 0 && !equip.MainFactors.Any(f => rule.FactorIds.Contains(f.FactorId)))
            return false;
        return true;
    }

    internal static int GetCharacterLevelTalentPoint(int characterId, int level) =>
        CharacterLevels.Value.TryGetValue((characterId, level), out var row) ? row.TalentPoint : 0;

    internal static int GetCharacterEquipTotalAbility(PlayerDlcRelinkState state, DlcRelinkCharacterRecord ch)
    {
        int total = 0;
        foreach (var (_, uid) in ch.Equip)
        {
            var equip = state.Equips.FirstOrDefault(e => e.Uid == uid);
            if (equip is not null)
                total += equip.EquipAbility;
        }
        return total;
    }

    internal static int GetCharacterTalentScore(DlcRelinkCharacterRecord ch, int styleType)
    {
        if (!ch.TalentTrees.TryGetValue(styleType, out var tree))
            return 0;
        int total = 0;
        foreach (var (_, talent) in tree.Talents)
        {
            if (talent.State == TalentStateActive && talent.Level > 0
                && Talents.Value.TryGetValue((talent.TalentId, talent.Level), out var row))
            {
                total += row.Score;
            }
        }
        return total;
    }

    internal static int GetCharacterNpcId(int characterId, int styleType)
    {
        int configId = characterId * 10 + styleType;
        return CharactersByConfigId.Value.TryGetValue(configId, out var row) ? row.NpcId : 0;
    }

    // ---- DTO Mappers (DB models never go on wire) ----

    internal static DlcRelinkActivityData BuildActivityDto(PlayerDlcRelinkState state)
    {
        var dto = new DlcRelinkActivityData
        {
            ActivityId = state.ActivityId,
            FightCharacterId = state.FightCharacterId,
            FinishedTutorial = state.FinishedTutorial,
            EmojiWheelIds = new List<int>(state.EmojiWheelIds),
            CasualDropUpTimesUsed = state.CasualDropUpTimesUsed,
            RankDropUpTimesUsed = state.RankDropUpTimesUsed,
            FinalRankingId = state.FinalRankingId,
            FinalRankingHistoryMaxRankId = state.FinalRankingHistoryMaxRankId,
            FinalRankingScore = state.FinalRankingScore,
            FinalRankingProtectNum = state.FinalRankingProtectNum
        };

        foreach (var (charId, ch) in state.Characters)
            dto.Characters[charId] = BuildCharacterDto(ch);

        foreach (var equip in state.Equips)
            dto.EquipsDatas.Add(BuildEquipDto(equip));

        foreach (var (ruleType, setting) in state.EquipsMarkSettings)
        {
            dto.EquipsMarkSettingDatas[ruleType] = new DlcRelinkEquipMarkSettingData
            {
                EquipTypes = setting.EquipTypes,
                QualityTypes = setting.QualityTypes,
                FactorIds = new List<int>(setting.FactorIds)
            };
        }

        foreach (var (levelId, info) in state.Levels)
        {
            dto.LevelDict[levelId] = new DlcRelinkLevelInfo
            {
                Level = info.Level,
                FirstPass = info.FirstPass,
                Score = info.Score,
                GoodFinishTime = info.GoodFinishTime,
                PassCount = info.PassCount,
                FightTimes = info.FightTimes
            };
        }

        foreach (var (presetId, preset) in state.EquipPresets)
            dto.EquipPresetSets[presetId] = BuildEquipPresetDto(preset);

        foreach (var (itemId, count) in state.RelinkItems)
        {
            dto.RelinkItemDatas[itemId] = new DlcRelinkItemData
            {
                Id = itemId,
                Count = count
            };
        }

        foreach (var team in state.FinalRankingTopTeams)
            dto.FinalRankingTopRankTeamInfoList.Add(BuildRankTeamDto(team));

        return dto;
    }

    internal static DlcRelinkCharacterData BuildCharacterDto(DlcRelinkCharacterRecord ch)
    {
        var dto = new DlcRelinkCharacterData
        {
            CharacterId = ch.CharacterId,
            StyleType = ch.StyleType,
            Level = ch.Level,
            Exp = ch.Exp,
            TotalTalentPoint = ch.TotalTalentPoint,
            Equip = new Dictionary<int, long>(ch.Equip)
        };

        foreach (var (styleType, pass) in ch.StylePassInfos)
        {
            dto.CharacterStyleTypePassInfoDict[styleType] = new DlcRelinkCharacterPassInfo
            {
                CharacterId = ch.CharacterId,
                StyleType = styleType,
                LevelAndPassCountDict = new Dictionary<int, int>(pass.LevelPassCounts)
            };
        }

        foreach (var (styleType, tree) in ch.TalentTrees)
            dto.TalentTreeDataDict[styleType] = BuildTalentTreeDto(tree);

        return dto;
    }

    internal static DlcRelinkTalentTreeData BuildTalentTreeDto(DlcRelinkTalentTreeRecord tree)
    {
        var dto = new DlcRelinkTalentTreeData
        {
            TreeId = tree.TreeId,
            UsedTalentPoints = tree.UsedTalentPoints
        };
        foreach (var (talentId, rec) in tree.Talents)
        {
            dto.Talents[talentId] = new DlcRelinkTalentData
            {
                TalentId = rec.TalentId,
                Level = rec.Level,
                State = rec.State,
                UsedPoints = rec.UsedPoints,
                PaidCostBitmap = rec.PaidCostBitmap is not null ? (byte[])rec.PaidCostBitmap.Clone() : null
            };
        }
        return dto;
    }

    internal static DlcRelinkEquipData BuildEquipDto(DlcRelinkEquipRecord equip)
    {
        var dto = new DlcRelinkEquipData
        {
            Uid = equip.Uid,
            IsLocked = equip.IsLocked,
            IsDiscarded = equip.IsDiscarded,
            TemplateId = equip.TemplateId,
            EquipAbility = equip.EquipAbility,
            MainFactors = equip.MainFactors.Select(BuildEquipAttrDto).ToList()
        };
        foreach (var (slotId, slot) in equip.AttributeSlots)
        {
            dto.AttributeSlots[slotId] = new DlcRelinkEquipAttributeSlot
            {
                Attributes = slot.Attributes.Select(BuildEquipAttrDto).ToList()
            };
        }
        return dto;
    }

    internal static DlcRelinkEquipAttribute BuildEquipAttrDto(DlcRelinkEquipAttributeRecord attr) => new()
    {
        FactorId = attr.FactorId,
        Level = attr.Level,
        EquipTemplate = attr.EquipTemplate,
        IsActive = attr.IsActive,
        SecondFactors = attr.SecondFactors.Select(BuildEquipAttrDto).ToList()
    };

    internal static DlcRelinkEquipPreset BuildEquipPresetDto(DlcRelinkEquipPresetRecord preset) => new()
    {
        Slot2EquipUid = new Dictionary<int, long>(preset.Slot2EquipUid),
        Name = preset.Name
    };

    internal static DlcRelinkFinalRankingRankTeamInfo BuildRankTeamDto(DlcRelinkRankTeamRecord team) => new()
    {
        MemberKey = team.MemberKey,
        Score = team.Score,
        ChallengeRankId = team.ChallengeRankId,
        FinishTime = team.FinishTime,
        RecordTime = team.RecordTime,
        PlayerInfos = team.PlayerInfos.Select(p => new DlcRelinkFinalRankingRankPlayerInfo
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

    internal static DlcRoomWorldNpcData BuildRoomWorldNpcDto(
        Player player,
        PlayerDlcRelinkState state,
        int? overrideCharacterId = null,
        int? overrideStyleType = null)
    {
        int charId = overrideCharacterId is > 0 ? overrideCharacterId.Value : state.FightCharacterId;
        if (!state.Characters.TryGetValue(charId, out var ch))
            ch = state.Characters.Values.First();
        int styleType = overrideStyleType is > 0 ? overrideStyleType.Value : ch.StyleType;

        var equips = new Dictionary<int, DlcRelinkEquipData>();
        foreach (var (slot, uid) in ch.Equip)
        {
            var equip = state.Equips.FirstOrDefault(e => e.Uid == uid);
            if (equip is not null)
                equips[slot] = BuildEquipDto(equip);
        }

        ch.TalentTrees.TryGetValue(styleType, out var activeTree);

        var npc = new DlcRoomWorldNpcData
        {
            Id = GetCharacterNpcId(ch.CharacterId, styleType),
            Level = ch.Level,
            Character = new DlcRoomCharacterBrief
            {
                Id = ch.CharacterId,
                StyleType = styleType,
                Exp = ch.Exp
            },
            RelinkEquips = equips,
            RelinkEquLevel = GetCharacterEquipTotalAbility(state, ch),
            RelinkTalentScore = GetCharacterTalentScore(ch, styleType),
            TalentTreeData = activeTree is not null ? BuildTalentTreeDto(activeTree) : null,
            FinalRankingId = state.FinalRankingId,
            FinalRankingScore = state.FinalRankingScore
        };
        npc.MagicId2Level = DlcFight.DlcFightRelinkAttribs.ComputeBornMagicLevels(npc);
        return npc;
    }

    internal static bool EnsureCanModifyBuild(Session session, out int errorCode)
    {
        if (DlcRoomModule.IsPlayerMatching(session.player.PlayerData.Id))
        {
            errorCode = CodeRelinkPlayerIsMatching;
            return false;
        }
        if (DlcRoomModule.IsPlayerReady(session.player.PlayerData.Id))
        {
            errorCode = CodeRelinkPlayerIsReady;
            return false;
        }
        if (DlcRoomModule.IsPlayerPrepLocked(session.player.PlayerData.Id, Clock().ToUnixTimeSeconds()))
        {
            errorCode = CodeRelinkPrepareLocked;
            return false;
        }
        errorCode = CodeSuccess;
        return true;
    }

    internal static void SyncRoomPlayerIfInRoom(Session session, PlayerDlcRelinkState state)
    {
        DlcRoomModule.BroadcastPlayerSync(session, state);
    }
}
