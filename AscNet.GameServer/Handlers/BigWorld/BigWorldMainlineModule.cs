using System.Security.Cryptography;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Game;
using AscNet.Table.V2.client.bigworld.fuben.bigworldmainline.message;
using AscNet.Table.V2.share.bigworld.common;
using AscNet.Table.V2.share.bigworld.fuben.bigworldmainline;
using AscNet.Table.V2.share.bigworld.fuben.bigworldmainline.item;
using AscNet.Table.V2.share.bigworld.fuben.bigworldmainline.stage;
using AscNet.Table.V2.share.bigworld.fuben.bigworldmainline.teamsyspreset;
using AscNet.Table.V2.share.condition;
using AscNet.Table.V2.share.fuben.mainline2;
using AscNet.Table.V2.share.reward;
using AscNet.Table.V2.share.statussyncfight.level;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using BigWorldStageTable = AscNet.Table.V2.share.bigworld.fuben.StageTable;

namespace AscNet.GameServer.Handlers.BigWorld
{
    // PGR 7.0.0 BigWorld Mainline (UniverseType = 2): stage entry/story/save, achievements/treasures,
    // message read states, persistent + temporary item bag, 5 consumable slots, isolated Mainline album,
    // and RewardType.BigWorldMainlineItem (37) grants.
    public static class BigWorldMainlineModule
    {
        // CodeText ids (Resources/table/share/text/CodeText.tsv).
        private const int CodeInvalidRequest = 4;
        private const int CodeMainlineBagNotFound = 25210002;
        private const int CodeMainlineItemTemplateNotFound = 25210003;
        private const int CodeMainlineItemCountNotEnough = 25210005;
        private const int CodeMainlineRewardGroupNotFound = 25210006;
        private const int CodeMainlineRewardConfigNotFound = 25210007;
        private const int CodeRequestLevelMismatch = 25210013;
        private const int CodeInvalidConsumablesSlotIndex = 25211001;
        private const int CodeConsumablesSlotChangeFailed = 25211002;
        private const int CodeChapterHasOtherStageSave = 25212001;
        private const int CodeChapterConfigNotFound = 25212002;
        private const int CodeChapterNotOpen = 25212003;
        private const int CodeStageConfigNotFound = 25212004;
        private const int CodeStageNotStory = 25212007;
        private const int CodeBigWorldStagePreStageNotPass = 25212009;
        private const int CodeBigWorldStageNotUnlock = 25212010;
        private const int CodeAchievementCfgNotFound = 25212013;
        private const int CodeStageTypeNotMatch = 25212014;
        private const int CodeAchievementNotBelongToStage = 25212015;
        private const int CodeAchievementAlreadyCompleted = 25212016;
        private const int CodeMainConfigNotFound = 25212017;
        private const int CodeAchievementRewardCfgNotFound = 25212018;
        private const int CodeAchievementRewardAlreadyReceived = 25212019;
        private const int CodeAchievementCountNotEnough = 25212020;
        private const int CodeTreasureCfgNotFound = 25212021;

        private const int CodeMessageNotFound = 20219016;
        private const int CodeMessageRepeatStateError = 20219019;
        private const int CodeMessageStateError = 20219020;

        private const int CodeAlbumFull = 25200094;
        private const int CodeAlbumInvalidDeleteIds = 25200095;
        private const int CodeAlbumPhotoRemarkIsNullOrEmpty = 25200096;
        private const int CodeAlbumPhotoRemarkInvalid = 25200097;
        private const int CodeAlbumPhotoRemarkTooLong = 25200098;
        private const int CodeAlbumPhotoNotFound = 25200099;

        // XMainLineBWEnumConst.
        private const int ChapterDifficultyNormal = 1;
        private const int StageTypeNormal = 1;
        private const int StageTypeHardMode = 2;
        private const int StageTypeTraining = 3;
        private const int StageDetailTypeMovie = 1;
        private const int StageDetailTypeCg = 2;
        private const int AchievementTypeNormal = 1;
        private const int AchievementTypeSpecial = 2;
        private const int MessageStateRead = 1;
        private const int MessageStateAllRead = 2;

        // XArrangeConfigs.Types.BigWorldMainlineItem = 37 => templateId / 1_000_000 == 36.
        private const int MainlineItemTemplateBucket = 36;
        private const int InstanceLevelType = 2;

        private static readonly Lazy<Dictionary<int, int>> WorldUniverseTypes = new(() =>
            TableReaderV2.Parse<BigWorldUniverseTypeTable>().ToDictionary(row => row.WorldId, row => row.UniverseType));
        private static readonly Lazy<Dictionary<string, string>> BigWorldConfig = new(() =>
            TableReaderV2.Parse<BigWorldConfigTable>().ToDictionary(row => row.Key, row => row.Value));
        private static readonly Lazy<Dictionary<string, int>> MainlineConfig = new(() =>
            TableReaderV2.Parse<BigWorldMainlineConfigTable>()
                .ToDictionary(row => row.Key, row => row.Values));
        private static readonly Lazy<Dictionary<int, BigWorldMainlineChapterTable>> Chapters = new(() =>
            TableReaderV2.Parse<BigWorldMainlineChapterTable>().ToDictionary(row => row.ChapterId));
        private static readonly Lazy<ILookup<int, BigWorldMainlineChapterTable>> ChaptersByMain = new(() =>
            Chapters.Value.Values.OrderBy(row => row.ChapterId).ToLookup(row => row.MainId));
        private static readonly Lazy<Dictionary<int, BigWorldMainlineStageTable>> Stages = new(() =>
            TableReaderV2.Parse<BigWorldMainlineStageTable>().ToDictionary(row => row.StageId));
        private static readonly Lazy<Dictionary<int, BigWorldStageTable>> BigWorldStages = new(() =>
            TableReaderV2.Parse<BigWorldStageTable>().ToDictionary(row => row.StageId));
        private static readonly Lazy<Dictionary<int, BigWorldStageLevelTable>> BigWorldStageLevels = new(() =>
            TableReaderV2.Parse<BigWorldStageLevelTable>().ToDictionary(row => row.StageId));
        private static readonly Lazy<Dictionary<int, BigWorldStageTeamPresetConfigTable>> StageTeamPresets = new(() =>
            TableReaderV2.Parse<BigWorldStageTeamPresetConfigTable>().ToDictionary(row => row.StageId));
        private static readonly Lazy<Dictionary<int, BigWorldTeamSysPresetTable>> TeamSysPresets = new(() =>
            TableReaderV2.Parse<BigWorldTeamSysPresetTable>().ToDictionary(row => row.TeamSysPresetId));
        private static readonly Lazy<Dictionary<int, HashSet<int>>> StageLevelIdsByWorld = new(() =>
            BigWorldStageLevels.Value.Values
                .GroupBy(row => row.WorldId)
                .ToDictionary(
                    group => group.Key,
                    group => group.SelectMany(r => r.LevelIds)
                        .Concat(group.Select(r => r.StartLevelId))
                        .Where(id => id > 0)
                        .ToHashSet()));
        private static readonly Lazy<Dictionary<int, BigWorldMainlineAchievementTable>> Achievements = new(() =>
            TableReaderV2.Parse<BigWorldMainlineAchievementTable>().ToDictionary(row => row.Id));
        private static readonly Lazy<Dictionary<int, BigWorldMainlineAchievementRewardTable>> AchievementRewards = new(() =>
            TableReaderV2.Parse<BigWorldMainlineAchievementRewardTable>().ToDictionary(row => row.Id));
        private static readonly Lazy<Dictionary<int, BigWorldMainlineChallengeRewardTable>> ChallengeRewards = new(() =>
            TableReaderV2.Parse<BigWorldMainlineChallengeRewardTable>().ToDictionary(row => row.StageId));
        private static readonly Lazy<Dictionary<int, MainLine2MainTable>> MainLine2Mains = new(() =>
            TableReaderV2.Parse<MainLine2MainTable>().ToDictionary(row => row.Id));
        private static readonly Lazy<Dictionary<int, ConditionTable>> MainConditions = new(() =>
            TableReaderV2.Parse<ConditionTable>().ToDictionary(row => row.Id));
        private static readonly Lazy<HashSet<int>> ValidMessagePositionIds = new(() =>
            TableReaderV2.Parse<BigWorldMainlineMessageGroupsTable>()
                .Select(row => row.MessagePositionIds)
                .Where(id => id > 0)
                .ToHashSet());
        private static readonly Lazy<Dictionary<int, DlcMainlineQuestItemRewardGroupTable>> ItemRewardGroups = new(() =>
            TableReaderV2.Parse<DlcMainlineQuestItemRewardGroupTable>().ToDictionary(row => row.GroupId));
        private static readonly Lazy<Dictionary<int, DlcMainlineQuestItemRewardTable>> ItemRewards = new(() =>
            TableReaderV2.Parse<DlcMainlineQuestItemRewardTable>().ToDictionary(row => row.RewardId));
        private static readonly Lazy<Dictionary<int, DlcMainlineQuestItemRewardGoodsTable>> ItemRewardGoods = new(() =>
            TableReaderV2.Parse<DlcMainlineQuestItemRewardGoodsTable>().ToDictionary(row => row.SubId));
        private static readonly Lazy<HashSet<int>> KnownRewardItemIds = new(() =>
            ItemRewardGoods.Value.Values.Select(row => row.ItemId).Where(id => id > 0).ToHashSet());

        private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        internal static List<Theatre5WorldNpcData> BuildStageTeam(Player player, int levelId)
        {
            int activeStageId = BigWorldMainlineData.FindByPlayerId(player.PlayerData.Id)?.ActiveStageId ?? 0;
            if (activeStageId > 0
                && BigWorldStageLevels.Value.TryGetValue(activeStageId, out BigWorldStageLevelTable? stageLevel)
                && (stageLevel.StartLevelId == levelId || stageLevel.LevelIds.Contains(levelId))
                && StageTeamPresets.Value.TryGetValue(activeStageId, out BigWorldStageTeamPresetConfigTable? presetLink)
                && TeamSysPresets.Value.TryGetValue(presetLink.TeamSysPresetId, out BigWorldTeamSysPresetTable? preset))
            {
                List<Theatre5WorldNpcData> team = [];
                if (preset.AddTrialPlayerSelfNpcId > 0)
                    team.Add(BigWorldTrialTeam.Build(player, preset.AddTrialPlayerSelfNpcId, team.Count));
                if (preset.AddTrialPlayerNpcIds is > 0 and var trialId)
                    team.Add(BigWorldTrialTeam.Build(player, trialId, team.Count));
                if (preset.IsEnableCommander == 1 || team.Count == 0)
                    team.Add(BigWorldCharacterModule.BuildCommandantNpc(player, team.Count, BigWorldModule.UniverseTypeMainline));
                return team;
            }
            return BigWorldCharacterModule.BuildMainlineNpcList(player);
        }

        internal static bool IsMainlineWorld(int worldId) =>
            WorldUniverseTypes.Value.TryGetValue(worldId, out int universeType)
            && universeType == BigWorldModule.UniverseTypeMainline;

        internal static int CurrentLevelId(Player player)
        {
            BigWorldMainlineData? data = BigWorldMainlineData.FindByPlayerId(player.PlayerData.Id);
            if (data is { LastLevelId: > 0 })
                return data.LastLevelId;
            int defaultWorldId = DefaultMainlineWorldId();
            return defaultWorldId > 0 ? BigWorldModule.DefaultLevelOf(defaultWorldId) : 0;
        }

        private static int DefaultMainlineWorldId() =>
            WorldUniverseTypes.Value
                .Where(entry => entry.Value == BigWorldModule.UniverseTypeMainline)
                .Select(entry => entry.Key)
                .OrderBy(id => id)
                .FirstOrDefault();

        private static int DefaultMainId() =>
            Chapters.Value.Values
                .Select(row => row.MainId)
                .OrderBy(id => id)
                .FirstOrDefault();

        private static int ConsumablesSlotMaxCount() =>
            MainlineConfig.Value.TryGetValue("MainlineConsumablesSlotMaxCount", out int value) && value > 0
                ? value
                : 5;

        private static int BigWorldConfigInt(string key) => int.Parse(BigWorldConfig.Value[key]);

        private static bool IsConfiguredMainId(int mainId) => mainId > 0 && ChaptersByMain.Value[mainId].Any();

        private static bool IsTrainingStage(BigWorldMainlineStageTable stage) =>
            stage.MainlineStageType == StageTypeTraining
            || (Chapters.Value.TryGetValue(stage.ChapterId, out BigWorldMainlineChapterTable? chapter)
                && chapter.TrainingStageId > 0
                && chapter.TrainingStageId == stage.StageId);

        // Matches XMainLineBWConfigModel:HasChapterStageSave (story chapter, normal stage, non-training, !SkipStageSave).
        private static bool HasChapterStageSave(BigWorldMainlineStageTable stage)
        {
            if (IsTrainingStage(stage) || stage.MainlineStageType == StageTypeHardMode || stage.SkipStageSave == 1)
                return false;
            return Chapters.Value.TryGetValue(stage.ChapterId, out BigWorldMainlineChapterTable? chapter)
                && chapter.Difficult == ChapterDifficultyNormal;
        }

        private static bool IsStoryOnlyStage(BigWorldMainlineStageTable stage) =>
            stage.StageDetailType is StageDetailTypeMovie or StageDetailTypeCg;

        // XMainLineBWQueryModel:IsChapterUnlocked evaluates BigWorldMainlineChapter.OpenCondition via XConditionManager (Condition.tsv).
        private static bool CheckOpenCondition(Session session, int conditionId) =>
            MainConditions.Value.TryGetValue(conditionId, out ConditionTable? condition)
                ? LifeTreeModule.ConditionSatisfied(session, condition)
                : BigWorldConditionService.Check(session.player, conditionId);

        private static bool IsValidMainlineItemTemplate(int templateId) =>
            templateId > 0 && (templateId / 1_000_000 == MainlineItemTemplateBucket || KnownRewardItemIds.Value.Contains(templateId));

        private static BigWorldMainlineMainRecord GetOrCreateMainRecord(BigWorldMainlineData data, int mainId)
        {
            if (!data.Mains.TryGetValue(mainId, out BigWorldMainlineMainRecord? record))
            {
                record = new BigWorldMainlineMainRecord { Id = mainId };
                data.Mains[mainId] = record;
            }
            return record;
        }

        private static BigWorldMainlineStageRecord GetOrCreateStageRecord(BigWorldMainlineData data, int stageId)
        {
            if (!data.Stages.TryGetValue(stageId, out BigWorldMainlineStageRecord? record))
            {
                record = new BigWorldMainlineStageRecord { StageId = stageId };
                data.Stages[stageId] = record;
            }
            return record;
        }

        private static BigWorldStageData ToStageDto(BigWorldMainlineStageRecord record) => new()
        {
            StageId = record.StageId,
            Passed = record.Passed,
            CompletedAchievementIds = record.CompletedAchievementIds.ToList(),
            PendingCompletedAchievementIds = record.PendingCompletedAchievementIds.Count > 0
                ? record.PendingCompletedAchievementIds.ToList()
                : null,
            LowestPassTime = record.LowestPassTime > 0 ? record.LowestPassTime : null,
            CompletedChallengeTaskIds = record.CompletedChallengeTaskIds.Count > 0
                ? record.CompletedChallengeTaskIds.ToDictionary(entry => entry.Key, entry => entry.Value.ToList())
                : null
        };

        private static BigWorldMainlineMainData ToMainDto(BigWorldMainlineMainRecord record) => new()
        {
            Id = record.Id,
            IsAchievementGet = record.IsAchievementGet,
            TreasureIdx = record.TreasureIdx
        };

        #region Login & Reward Static Helpers (for AccountModule / RewardHandler wiring)

        public static List<BigWorldStageData> BuildLoginStageDataList(Player player)
        {
            BigWorldMainlineData? data = BigWorldMainlineData.FindByPlayerId(player.PlayerData.Id);
            if (data is null || data.Stages.Count == 0)
                return [];
            return data.Stages.Values
                .OrderBy(stage => stage.StageId)
                .Select(ToStageDto)
                .ToList();
        }

        public static List<BigWorldMainlineMainData> BuildLoginMainDataList(Player player)
        {
            BigWorldMainlineData? data = BigWorldMainlineData.FindByPlayerId(player.PlayerData.Id);
            if (data is null || data.Mains.Count == 0)
                return [];
            return data.Mains.Values
                .OrderBy(main => main.Id)
                .Select(ToMainDto)
                .ToList();
        }

        // Verified against en-7.0/lua/matrix/xmanager/xloginmanager.lua:1094 -> XMainLineBWAgency:OnLoginMessageState,
        // which wraps data.BigWorldMainlineMessageState directly as { MessageState = messageStates }.
        public static Dictionary<int, int> BuildLoginMessageState(Player player)
        {
            BigWorldMainlineData? data = BigWorldMainlineData.FindByPlayerId(player.PlayerData.Id);
            return data is null ? new Dictionary<int, int>() : new Dictionary<int, int>(data.MessageStates);
        }

        // Non-persisting load for multi-document reward transactions; avoids inserting a row until Save().
        public static BigWorldMainlineData LoadOrCreateForTransaction(long playerId) =>
            BigWorldMainlineData.FindByPlayerId(playerId) ?? new BigWorldMainlineData { PlayerId = playerId };

        public static BigWorldMainlineData Snapshot(BigWorldMainlineData source) =>
            BsonSerializer.Deserialize<BigWorldMainlineData>(source.ToBson());

        // Grants RewardType.BigWorldMainlineItem (37) into the player's persistent Mainline item bag.
        public static bool GrantMainlineItem(Player player, int templateId, int count) =>
            GrantMainlineItem(player, templateId, count, 0, save: true);

        public static bool GrantMainlineItem(Player player, int templateId, int count, int mainlineId, bool save = true)
        {
            if (count <= 0 || !IsValidMainlineItemTemplate(templateId))
                return false;

            BigWorldMainlineData data = save
                ? BigWorldMainlineData.LoadOrCreate(player.PlayerData.Id)
                : LoadOrCreateForTransaction(player.PlayerData.Id);
            if (!GrantMainlineItem(data, templateId, count, mainlineId))
                return false;
            if (save)
                data.Save();
            return true;
        }

        // Non-saving overload for transactional RewardHandler staging (caller owns persistence and rollback).
        public static bool GrantMainlineItem(BigWorldMainlineData data, int templateId, int count, int mainlineId = 0)
        {
            if (count <= 0 || !IsValidMainlineItemTemplate(templateId))
                return false;

            int targetMainId = mainlineId > 0 ? mainlineId
                : data.ActiveMainId > 0 ? data.ActiveMainId
                : DefaultMainId();
            if (!IsConfiguredMainId(targetMainId))
                return false;

            BigWorldMainlineMainRecord main = GetOrCreateMainRecord(data, targetMainId);
            long updated = (long)main.ItemBag.GetValueOrDefault(templateId) + count;
            main.ItemBag[templateId] = updated > int.MaxValue ? int.MaxValue : (int)updated;
            return true;
        }

        #endregion

        #region World Enter / GetEnterWorldData / Leave (UniverseType = 2)

        internal static void HandleEnterWorld(Session session, BigWorldEnterWorldRequest request, int packetId)
        {
            BigWorldP2PHub.OnLeaveHub(session, sendDespawns: false);
            int worldId = request.WorldId > 0 ? request.WorldId : DefaultMainlineWorldId();
            if (!IsMainlineWorld(worldId) || !BigWorldModule.IsBigWorld(worldId))
            {
                session.SendResponse(new BigWorldEnterWorldResponse { Code = CodeInvalidRequest }, packetId);
                return;
            }

            BigWorldMainlineData data = BigWorldMainlineData.LoadOrCreate(session.player.PlayerData.Id);
            int levelId = request.LevelId > 0 ? request.LevelId
                : data.LastWorldId == worldId && data.LastLevelId > 0 ? data.LastLevelId
                : BigWorldModule.DefaultLevelOf(worldId);

            if (!IsValidMainlineLevel(worldId, levelId))
            {
                session.SendResponse(new BigWorldEnterWorldResponse { Code = BigWorldModule.CodeLevelNotFound }, packetId);
                return;
            }

            bool newWorld = !session.player.BigWorldState.EnteredWorldIds.Contains(worldId);
            if (newWorld)
            {
                session.player.BigWorldState.EnteredWorldIds.Add(worldId);
                session.player.Save();
            }

            int activeMainId = data.ActiveMainId > 0 ? data.ActiveMainId : DefaultMainId();
            data.LastWorldId = worldId;
            data.LastLevelId = levelId;
            data.ActiveMainId = activeMainId;
            if (data.ActiveStageId > 0 && Stages.Value.TryGetValue(data.ActiveStageId, out BigWorldMainlineStageTable? activeStage)
                && HasChapterStageSave(activeStage)
                && Chapters.Value.TryGetValue(activeStage.ChapterId, out BigWorldMainlineChapterTable? activeChapter))
            {
                BigWorldMainlineMainRecord mainSave = GetOrCreateMainRecord(data, activeChapter.MainId);
                mainSave.SavedStageId = activeStage.StageId;
                mainSave.SavedLevelId = levelId;
            }

            InitializeTempBagForEntry(data, activeMainId);
            data.Save();

            ResetMainlineLevelActorOverrides(session.player, levelId);
            BigWorldLevelActions.Reset(session);
            BigWorldBtRuntime.Reset(session);
            session.BigWorldWorldId = worldId;

            BigWorldEnterWorldResponse response = new()
            {
                UniverseType = BigWorldModule.UniverseTypeMainline,
                EnterResultData = BigWorldModule.BuildMainlineEnterResultData(session, worldId, levelId),
                MainlinePlayerData = BuildMainlinePlayerData(session.player, data),
                DlcQuestBag = BigWorldQuestModule.BuildQuestBag(session.player)
            };
            session.SendResponse(response, packetId);

            SendEnterPushes(session, data, activeMainId, worldId, newWorld);
        }

        internal static void HandleGetEnterWorldData(Session session, int packetId)
        {
            BigWorldMainlineData data = BigWorldMainlineData.LoadOrCreate(session.player.PlayerData.Id);
            int worldId = session.BigWorldWorldId;
            int levelId = data.LastLevelId > 0 ? data.LastLevelId : BigWorldModule.DefaultLevelOf(worldId);
            session.SendResponse(new BigWorldGetEnterWorldDataResponse
            {
                UniverseType = BigWorldModule.UniverseTypeMainline,
                EnterResultData = BigWorldModule.BuildMainlineEnterResultData(session, worldId, levelId),
                MainlinePlayerData = BuildMainlinePlayerData(session.player, data),
                DlcQuestBag = BigWorldQuestModule.BuildQuestBag(session.player)
            }, packetId);
        }

        internal static void OnLeaveWorld(Session session)
        {
            BigWorldMainlineData? data = BigWorldMainlineData.FindByPlayerId(session.player.PlayerData.Id);
            if (data is null)
                return;
            data.HasActiveTempBag = false;
            data.TempItems.Clear();
            data.Save();
        }

        internal static void TransferMainlineLevel(Session session, int levelId)
        {
            BigWorldMainlineData data = BigWorldMainlineData.LoadOrCreate(session.player.PlayerData.Id);
            data.LastLevelId = levelId;
            if (data.ActiveStageId > 0 && Stages.Value.TryGetValue(data.ActiveStageId, out BigWorldMainlineStageTable? activeStage)
                && HasChapterStageSave(activeStage)
                && Chapters.Value.TryGetValue(activeStage.ChapterId, out BigWorldMainlineChapterTable? activeChapter))
            {
                BigWorldMainlineMainRecord mainSave = GetOrCreateMainRecord(data, activeChapter.MainId);
                mainSave.SavedStageId = activeStage.StageId;
                mainSave.SavedLevelId = levelId;
            }
            data.Save();
            ResetMainlineLevelActorOverrides(session.player, levelId);
            BigWorldBtRuntime.ClearMainlineTrialTeam(session);
            BigWorldMobSpawner.Reset(session);
            BigWorldPresentScriptFlow.Reset(session);
            BigWorldActionHandlers.ResetV70State(session);
        }

        // Story 45 instance levels (ShouldSaveInstLevelProgress = 0) restart their BT from Node 1 on every entry,
        // so transient actor load/unload/interactable/AI overrides from prior runs must not carry over.
        private static void ResetMainlineLevelActorOverrides(Player player, int levelId)
        {
            if (!BigWorldModule.Levels.Value.TryGetValue(levelId, out var cfg) || cfg.ShouldSaveInstLevelProgress != 0)
                return;
            int removed = player.BigWorldState.ActorOverrides.RemoveAll(o => o.LevelId == levelId)
                + player.BigWorldState.ActorAiOverrides.RemoveAll(o => o.LevelId == levelId);
            if (removed > 0)
                player.Save();
        }

        internal static void CompleteAchievementFromLevelAction(Session session, int achievementId)
        {
            if (achievementId <= 0)
                return;
            BigWorldMainlineData data = BigWorldMainlineData.LoadOrCreate(session.player.PlayerData.Id);
            if (data.ActiveStageId > 0)
                CompleteStageAchievement(session, data.ActiveStageId, achievementId, out _);
        }

        internal static void HandleFinishMainlineInstLevel(
            Session session,
            bool isWin,
            bool isLastLevelInStage,
            int settleType = 0,
            IReadOnlyList<int>? settleObjectiveIds = null)
        {
            if (!isLastLevelInStage)
                return;
            BigWorldMainlineData data = BigWorldMainlineData.LoadOrCreate(session.player.PlayerData.Id);
            if (data.ActiveStageId <= 0)
                return;
            if (Stages.Value.TryGetValue(data.ActiveStageId, out BigWorldMainlineStageTable? stage))
            {
                if (stage.MainlineStageType == StageTypeHardMode)
                {
                    long elapsedMs = (long)Math.Max(0D, (DateTime.UtcNow - session.BigWorldFightStartedAt).TotalMilliseconds);
                    Dictionary<int, List<int>>? completedChallengeTasks =
                        isWin && settleType == 1 && settleObjectiveIds is { Count: > 0 }
                            ? BigWorldBtRuntime.EvaluateHardModeSettleObjectives(session, settleObjectiveIds)
                            : null;
                    FinishHardModeStage(session, stage.StageId, isWin, elapsedMs, completedChallengeTasks, out _, out _);
                    return;
                }
                if (isWin)
                    FinishStage(session, stage.StageId, out _);
                return;
            }
            if (BigWorldStages.Value.ContainsKey(data.ActiveStageId) && isWin)
                FinishStage(session, data.ActiveStageId, out _);
        }

        private static bool IsValidMainlineLevel(int worldId, int levelId)
        {
            if (!BigWorldModule.Levels.Value.TryGetValue(levelId, out LevelTable? level))
                return false;
            return (StageLevelIdsByWorld.Value.TryGetValue(worldId, out HashSet<int>? mapped) && mapped.Contains(levelId))
                || BigWorldModule.IsWorldLevel(worldId, levelId)
                || level.LevelType == InstanceLevelType;
        }

        private static int ValidateBigWorldStageUnlocked(Session session, BigWorldMainlineData data, BigWorldStageTable stage)
        {
            if (stage.PreStageId > 0
                && !(data.Stages.TryGetValue(stage.PreStageId, out BigWorldMainlineStageRecord? pre) && pre.Passed))
                return CodeBigWorldStagePreStageNotPass;
            if (stage.UnlockCondition > 0 && !CheckOpenCondition(session, stage.UnlockCondition))
                return CodeBigWorldStageNotUnlock;
            return 0;
        }

        private static BigWorldMainlinePlayerData BuildMainlinePlayerData(Player player, BigWorldMainlineData data)
        {
            BigWorldPlayerState bwState = player.BigWorldState;
            return new BigWorldMainlinePlayerData
            {
                BigWorldGuideData = data.GuideData.ToList(),
                CustomParamMarkData = data.CustomParamMarkData.ToList(),
                FovData = new BigWorldFovData
                {
                    FovType = data.FovType > 0 ? data.FovType : BigWorldConfigInt("DefaultPerspective"),
                    LevelFovDatas = new Dictionary<int, int>(data.LevelFovDatas)
                },
                BigWorldHelpCourseList = bwState.HelpCourses
                    .Select(course => new BigWorldHelpCourseData { Id = course.Id, IsRead = course.IsRead, CreateTime = course.CreateTime })
                    .ToList(),
                BigWorldMessageDict = bwState.Messages.ToDictionary(pair => pair.Key, pair => new BigWorldMessageData
                {
                    MessageId = pair.Key,
                    State = pair.Value.State,
                    IsGetReward = pair.Value.IsGetReward,
                    CreateTime = pair.Value.CreateTime,
                    StepRecordList = pair.Value.StepIds.Select(id => new BigWorldMessageStepRecord { LatestStepId = id }).ToList()
                }),
                TraceQuestData = new BigWorldTraceQuestData
                {
                    IsEnabled = true,
                    CurrentTraceQuestId = bwState.TraceQuestId,
                    LastTraceQuestId = bwState.LastTraceQuestId,
                    CurrentTraceReadyQuestId = bwState.TraceReadyQuestId
                }
            };
        }

        private static void InitializeTempBagForEntry(BigWorldMainlineData data, int mainId)
        {
            data.HasActiveTempBag = true;
            data.TempItems.Clear();
            // AscNet policy: without BigWorldMainlineStageItemLimit.tsv, the in-stage temp bag starts empty
            // while persistent items live in ItemDict (the client sums Temp.Count + Temp.ExtraTempCount + Save.Count).
            _ = mainId;
        }

        private static void SendEnterPushes(Session session, BigWorldMainlineData data, int mainId, int worldId, bool newWorld)
        {
            session.SendPush(new NotifyBigWorldAlbumUpdate
            {
                UniverseType = BigWorldModule.UniverseTypeMainline,
                AlbumData = new BigWorldAlbumData
                {
                    PhotoIdSequence = data.AlbumPhotoIdSequence,
                    PhotoDatas = VisiblePhotos(data),
                    TaskHidePhotoData = TaskPhotos(data)
                }
            });

            BigWorldMainlineMainRecord main = GetOrCreateMainRecord(data, mainId);
            session.SendPush(new NotifyBigWorldMainlineTempItemBagUpdate
            {
                TempItems = BuildTempItemsDto(data),
                ConsumablesSlots = new Dictionary<int, int>(main.ConsumablesSlots)
            });

            if (newWorld)
                session.SendPush(new NotifyNewEnteredBigWorldId { WorldId = worldId });
        }

        #endregion

        #region Stage Entry, Story Clear, and Stage Save (4 Requests)

        [RequestPacketHandler("BigWorldEnterStageRequest")]
        public static void BigWorldEnterStageRequestHandler(Session session, Packet.Request packet)
        {
            BigWorldEnterStageRequest request = packet.Deserialize<BigWorldEnterStageRequest>();
            if (!Stages.Value.TryGetValue(request.StageId, out BigWorldMainlineStageTable? stage))
            {
                if (!BigWorldStages.Value.TryGetValue(request.StageId, out BigWorldStageTable? bwStage))
                {
                    session.SendResponse(new BigWorldEnterStageResponse { Code = CodeStageConfigNotFound }, packet.Id);
                    return;
                }
                if (request.ChapterId > 0)
                {
                    session.SendResponse(new BigWorldEnterStageResponse { Code = CodeChapterConfigNotFound }, packet.Id);
                    return;
                }
                if (bwStage.IsStory != 0 || !BigWorldStageLevels.Value.ContainsKey(bwStage.StageId))
                {
                    session.SendResponse(new BigWorldEnterStageResponse { Code = CodeStageTypeNotMatch }, packet.Id);
                    return;
                }

                BigWorldMainlineData bwData = BigWorldMainlineData.LoadOrCreate(session.player.PlayerData.Id);
                int unlockCode = ValidateBigWorldStageUnlocked(session, bwData, bwStage);
                if (unlockCode != 0)
                {
                    session.SendResponse(new BigWorldEnterStageResponse { Code = unlockCode }, packet.Id);
                    return;
                }

                bool isNewBwEntry = !bwData.Stages.ContainsKey(bwStage.StageId);
                BigWorldMainlineStageRecord bwRecord = GetOrCreateStageRecord(bwData, bwStage.StageId);
                bwData.ActiveStageId = bwStage.StageId;
                bwData.Save();

                if (isNewBwEntry)
                    session.SendPush(new NotifyBigWorldStageData { StageList = [ToStageDto(bwRecord)] });

                session.SendResponse(new BigWorldEnterStageResponse { Code = 0, LevelId = 0 }, packet.Id);
                return;
            }

            if (request.ChapterId > 0 && request.ChapterId != stage.ChapterId)
            {
                session.SendResponse(new BigWorldEnterStageResponse { Code = CodeChapterConfigNotFound }, packet.Id);
                return;
            }

            if (!Chapters.Value.TryGetValue(stage.ChapterId, out BigWorldMainlineChapterTable? chapter))
            {
                session.SendResponse(new BigWorldEnterStageResponse { Code = CodeChapterConfigNotFound }, packet.Id);
                return;
            }

            if (chapter.OpenCondition > 0 && !CheckOpenCondition(session, chapter.OpenCondition))
            {
                session.SendResponse(new BigWorldEnterStageResponse { Code = CodeChapterNotOpen }, packet.Id);
                return;
            }

            BigWorldMainlineData data = BigWorldMainlineData.LoadOrCreate(session.player.PlayerData.Id);
            BigWorldMainlineMainRecord main = GetOrCreateMainRecord(data, chapter.MainId);
            bool saveable = HasChapterStageSave(stage);

            if (saveable && main.SavedStageId > 0 && main.SavedStageId != stage.StageId)
            {
                session.SendResponse(new BigWorldEnterStageResponse { Code = CodeChapterHasOtherStageSave }, packet.Id);
                return;
            }

            int resumeLevelId = saveable && main.SavedStageId == stage.StageId ? main.SavedLevelId : 0;

            bool isNewStageEntry = !data.Stages.ContainsKey(stage.StageId);
            BigWorldMainlineStageRecord stageRecord = GetOrCreateStageRecord(data, stage.StageId);

            data.ActiveStageId = stage.StageId;
            data.ActiveMainId = chapter.MainId;
            if (saveable)
                main.SavedStageId = stage.StageId;
            data.Save();

            if (isNewStageEntry)
                session.SendPush(new NotifyBigWorldStageData { StageList = [ToStageDto(stageRecord)] });

            // LevelId = 0 tells the client to use BigWorldStageLevel.StartLevelId (xbigworldgameplayprocess.lua:99).
            session.SendResponse(new BigWorldEnterStageResponse { Code = 0, LevelId = resumeLevelId }, packet.Id);
        }

        [RequestPacketHandler("BigWorldEnterStoryRequest")]
        public static void BigWorldEnterStoryRequestHandler(Session session, Packet.Request packet)
        {
            BigWorldEnterStoryRequest request = packet.Deserialize<BigWorldEnterStoryRequest>();
            if (!Stages.Value.TryGetValue(request.StageId, out BigWorldMainlineStageTable? stage))
            {
                if (!BigWorldStages.Value.TryGetValue(request.StageId, out BigWorldStageTable? bwStage))
                {
                    session.SendResponse(new BigWorldEnterStoryResponse { Code = CodeStageConfigNotFound }, packet.Id);
                    return;
                }
                if (bwStage.IsStory == 0)
                {
                    session.SendResponse(new BigWorldEnterStoryResponse { Code = CodeStageNotStory }, packet.Id);
                    return;
                }

                BigWorldMainlineData bwData = BigWorldMainlineData.LoadOrCreate(session.player.PlayerData.Id);
                int unlockCode = ValidateBigWorldStageUnlocked(session, bwData, bwStage);
                if (unlockCode != 0)
                {
                    session.SendResponse(new BigWorldEnterStoryResponse { Code = unlockCode }, packet.Id);
                    return;
                }

                BigWorldMainlineStageRecord bwRecord = GetOrCreateStageRecord(bwData, bwStage.StageId);
                bwRecord.Passed = true;
                bwData.Save();
                session.BigWorldStagePassVersion++;

                session.SendPush(new NotifyBigWorldStageData { StageList = [ToStageDto(bwRecord)] });
                TaskModule.SendStoryTaskSync(session);
                TaskModule.SendAffectionStoryTaskSync(session);
                session.SendResponse(new BigWorldEnterStoryResponse { Code = 0 }, packet.Id);
                return;
            }

            if (!IsStoryOnlyStage(stage) || IsTrainingStage(stage))
            {
                session.SendResponse(new BigWorldEnterStoryResponse { Code = CodeStageNotStory }, packet.Id);
                return;
            }

            if (Chapters.Value.TryGetValue(stage.ChapterId, out BigWorldMainlineChapterTable? chapter)
                && chapter.OpenCondition > 0
                && !CheckOpenCondition(session, chapter.OpenCondition))
            {
                session.SendResponse(new BigWorldEnterStoryResponse { Code = CodeChapterNotOpen }, packet.Id);
                return;
            }

            BigWorldMainlineData data = BigWorldMainlineData.LoadOrCreate(session.player.PlayerData.Id);
            BigWorldMainlineStageRecord record = GetOrCreateStageRecord(data, stage.StageId);
            record.Passed = true;
            data.Save();
            session.BigWorldStagePassVersion++;

            session.SendPush(new NotifyBigWorldStageData { StageList = [ToStageDto(record)] });
            TaskModule.SendStoryTaskSync(session);
            session.SendResponse(new BigWorldEnterStoryResponse { Code = 0 }, packet.Id);
        }

        [RequestPacketHandler("BigWorldMainlineGetStageSaveRequest")]
        public static void BigWorldMainlineGetStageSaveRequestHandler(Session session, Packet.Request packet)
        {
            // xmainlinebwagency.lua:297: request field is named ChapterId but carries MainId.
            BigWorldMainlineGetStageSaveRequest request = packet.Deserialize<BigWorldMainlineGetStageSaveRequest>();
            if (!IsConfiguredMainId(request.ChapterId))
            {
                session.SendResponse(new BigWorldMainlineGetStageSaveResponse { Code = CodeMainConfigNotFound }, packet.Id);
                return;
            }

            BigWorldMainlineData? data = BigWorldMainlineData.FindByPlayerId(session.player.PlayerData.Id);
            int savedStageId = data is not null && data.Mains.TryGetValue(request.ChapterId, out BigWorldMainlineMainRecord? main)
                ? main.SavedStageId
                : 0;
            session.SendResponse(new BigWorldMainlineGetStageSaveResponse { Code = 0, StageId = savedStageId }, packet.Id);
        }

        [RequestPacketHandler("BigWorldMainlineDeleteStageSaveRequest")]
        public static void BigWorldMainlineDeleteStageSaveRequestHandler(Session session, Packet.Request packet)
        {
            // xmainlinebwagency.lua:507: ChapterId carries MainId; deleting also clears PendingCompletedAchievementIds.
            BigWorldMainlineDeleteStageSaveRequest request = packet.Deserialize<BigWorldMainlineDeleteStageSaveRequest>();
            if (!IsConfiguredMainId(request.ChapterId))
            {
                session.SendResponse(new BigWorldMainlineDeleteStageSaveResponse { Code = CodeMainConfigNotFound }, packet.Id);
                return;
            }

            BigWorldMainlineData data = BigWorldMainlineData.LoadOrCreate(session.player.PlayerData.Id);
            if (data.Mains.TryGetValue(request.ChapterId, out BigWorldMainlineMainRecord? main) && main.SavedStageId > 0)
            {
                int clearedStageId = main.SavedStageId;
                main.SavedStageId = 0;
                main.SavedLevelId = 0;
                if (data.Stages.TryGetValue(clearedStageId, out BigWorldMainlineStageRecord? stageRecord))
                    stageRecord.PendingCompletedAchievementIds.Clear();
                if (data.ActiveStageId == clearedStageId)
                    data.ActiveStageId = 0;
                data.Save();
            }

            session.SendResponse(new BigWorldMainlineDeleteStageSaveResponse { Code = 0 }, packet.Id);
        }

        #endregion

        #region Achievements, Treasures, and Message States (3 Requests)

        [RequestPacketHandler("BigWorldMainlineReceiveAchievementRequest")]
        public static void BigWorldMainlineReceiveAchievementRequestHandler(Session session, Packet.Request packet)
        {
            BigWorldMainlineReceiveAchievementRequest request = packet.Deserialize<BigWorldMainlineReceiveAchievementRequest>();
            if (!IsConfiguredMainId(request.MainId))
            {
                session.SendResponse(new BigWorldMainlineReceiveAchievementResponse { Code = CodeMainConfigNotFound }, packet.Id);
                return;
            }

            BigWorldMainlineAchievementRewardTable? rewardCfg = ResolveAchievementRewardConfig(request.MainId);
            if (rewardCfg is null || rewardCfg.ClearRewardId <= 0)
            {
                session.SendResponse(new BigWorldMainlineReceiveAchievementResponse { Code = CodeAchievementRewardCfgNotFound }, packet.Id);
                return;
            }

            BigWorldMainlineData data = BigWorldMainlineData.LoadOrCreate(session.player.PlayerData.Id);
            BigWorldMainlineMainRecord main = GetOrCreateMainRecord(data, request.MainId);
            if (main.IsAchievementGet)
            {
                session.SendResponse(new BigWorldMainlineReceiveAchievementResponse { Code = CodeAchievementRewardAlreadyReceived }, packet.Id);
                return;
            }

            int completedCount = CountCompletedAchievements(data, request.MainId);
            if (completedCount < rewardCfg.Count)
            {
                session.SendResponse(new BigWorldMainlineReceiveAchievementResponse { Code = CodeAchievementCountNotEnough }, packet.Id);
                return;
            }

            List<RewardGoodsTable> goods = RewardHandler.GetRewardGoods(rewardCfg.ClearRewardId);
            if (goods.Count == 0)
            {
                session.SendResponse(new BigWorldMainlineReceiveAchievementResponse { Code = CodeAchievementRewardCfgNotFound }, packet.Id);
                return;
            }

            // Persist claim state before granting rewards so a failed grant cannot become repeatable.
            main.IsAchievementGet = true;
            data.Save();

            RewardApplicationResult applied = RewardHandler.ApplyRewardsOnceAndPersist(
                [new RewardGrant($"bw_mainline_achievement:{request.MainId}:{rewardCfg.Id}", goods)],
                session);
            applied.SendPushes(session);

            session.SendResponse(new BigWorldMainlineReceiveAchievementResponse
            {
                Code = 0,
                RewardGoodsList = applied.RewardGoods
            }, packet.Id);
        }

        [RequestPacketHandler("BigWorldMainlineReceiveTreasureRequest")]
        public static void BigWorldMainlineReceiveTreasureRequestHandler(Session session, Packet.Request packet)
        {
            BigWorldMainlineReceiveTreasureRequest request = packet.Deserialize<BigWorldMainlineReceiveTreasureRequest>();
            if (!IsConfiguredMainId(request.MainId))
            {
                session.SendResponse(new BigWorldMainlineReceiveTreasureResponse { Code = CodeMainConfigNotFound }, packet.Id);
                return;
            }

            // BigWorldMainlineTreasure has 0 rows in 7.0.0 client data; reject cleanly without inventing tiers.
            session.SendResponse(new BigWorldMainlineReceiveTreasureResponse { Code = CodeTreasureCfgNotFound }, packet.Id);
        }

        [RequestPacketHandler("BigWorldMainlineMessageStateUpdateRequest")]
        public static void BigWorldMainlineMessageStateUpdateRequestHandler(Session session, Packet.Request packet)
        {
            BigWorldMainlineMessageStateUpdateRequest request = packet.Deserialize<BigWorldMainlineMessageStateUpdateRequest>();
            if (!ValidMessagePositionIds.Value.Contains(request.Id))
            {
                session.SendResponse(new BigWorldMainlineMessageStateUpdateResponse { Code = CodeMessageNotFound }, packet.Id);
                return;
            }

            if (request.State is not (MessageStateRead or MessageStateAllRead))
            {
                session.SendResponse(new BigWorldMainlineMessageStateUpdateResponse { Code = CodeMessageStateError }, packet.Id);
                return;
            }

            BigWorldMainlineData data = BigWorldMainlineData.LoadOrCreate(session.player.PlayerData.Id);
            int current = data.MessageStates.GetValueOrDefault(request.Id);
            if (request.State == current)
            {
                session.SendResponse(new BigWorldMainlineMessageStateUpdateResponse { Code = CodeMessageRepeatStateError }, packet.Id);
                return;
            }
            if (request.State < current)
            {
                session.SendResponse(new BigWorldMainlineMessageStateUpdateResponse { Code = CodeMessageStateError }, packet.Id);
                return;
            }

            data.MessageStates[request.Id] = request.State;
            data.Save();
            session.SendResponse(new BigWorldMainlineMessageStateUpdateResponse { Code = 0 }, packet.Id);
        }

        private static BigWorldMainlineAchievementRewardTable? ResolveAchievementRewardConfig(int mainId)
        {
            if (MainLine2Mains.Value.TryGetValue(mainId, out MainLine2MainTable? mainLine2)
                && mainLine2.AchievementId > 0
                && AchievementRewards.Value.TryGetValue(mainLine2.AchievementId, out BigWorldMainlineAchievementRewardTable? linked))
                return linked;

            // AscNet policy: BigWorldMainlineMain.tsv is absent from Resources/table; when only one
            // BigWorldMainlineAchievementReward row matches this MainId's authored normal+special achievement count,
            // resolve it directly from the authoritative BigWorldMainlineAchievementReward + Stage tables.
            int authoredCount = CountAuthoredAchievements(mainId);
            List<BigWorldMainlineAchievementRewardTable> matching = AchievementRewards.Value.Values
                .Where(row => row.Count == authoredCount)
                .ToList();
            if (matching.Count == 1)
                return matching[0];
            return AchievementRewards.Value.Count == 1 ? AchievementRewards.Value.Values.First() : null;
        }

        private static int CountAuthoredAchievements(int mainId)
        {
            HashSet<int> ids = [];
            foreach (BigWorldMainlineChapterTable chapter in ChaptersByMain.Value[mainId])
            {
                foreach (int stageId in chapter.StageIds)
                {
                    if (!Stages.Value.TryGetValue(stageId, out BigWorldMainlineStageTable? stage))
                        continue;
                    foreach (int achievementId in stage.AchievementIds)
                    {
                        if (Achievements.Value.TryGetValue(achievementId, out BigWorldMainlineAchievementTable? cfg)
                            && cfg.Type is AchievementTypeNormal or AchievementTypeSpecial)
                            ids.Add(achievementId);
                    }
                }
            }
            return ids.Count;
        }

        // Matches XMainLineBWQueryModel:GetMainAchievementProgress / GetStageAchievementMap.
        private static int CountCompletedAchievements(BigWorldMainlineData data, int mainId)
        {
            int count = 0;
            foreach (BigWorldMainlineChapterTable chapter in ChaptersByMain.Value[mainId])
            {
                foreach (int stageId in chapter.StageIds)
                {
                    if (!Stages.Value.TryGetValue(stageId, out BigWorldMainlineStageTable? stage)
                        || !data.Stages.TryGetValue(stageId, out BigWorldMainlineStageRecord? record))
                        continue;
                    foreach (int achievementId in stage.AchievementIds)
                    {
                        if (record.CompletedAchievementIds.Contains(achievementId)
                            && Achievements.Value.TryGetValue(achievementId, out BigWorldMainlineAchievementTable? cfg)
                            && cfg.Type is AchievementTypeNormal or AchievementTypeSpecial)
                            count++;
                    }
                }
            }
            return count;
        }

        #endregion

        #region Item Bag, Temporary Items, and Consumable Slots (3 Requests)

        [RequestPacketHandler("BigWorldMainlineItemBagDataRequest")]
        public static void BigWorldMainlineItemBagDataRequestHandler(Session session, Packet.Request packet)
        {
            BigWorldMainlineItemBagDataRequest request = packet.Deserialize<BigWorldMainlineItemBagDataRequest>();
            if (!IsConfiguredMainId(request.MainlineId))
            {
                session.SendResponse(new BigWorldMainlineItemBagDataResponse { Code = CodeMainlineBagNotFound }, packet.Id);
                return;
            }

            BigWorldMainlineData data = BigWorldMainlineData.LoadOrCreate(session.player.PlayerData.Id);
            BigWorldMainlineMainRecord main = GetOrCreateMainRecord(data, request.MainlineId);

            bool inMainlineStage = data.HasActiveTempBag && IsMainlineWorld(session.BigWorldWorldId);
            session.SendResponse(new BigWorldMainlineItemBagDataResponse
            {
                Code = 0,
                ItemDict = main.ItemBag.ToDictionary(
                    entry => entry.Key,
                    entry => new BigWorldMainlineItem { Id = entry.Key, Count = entry.Value }),
                TempItems = inMainlineStage ? BuildTempItemsDto(data) : null,
                ConsumablesSlots = new Dictionary<int, int>(main.ConsumablesSlots)
            }, packet.Id);
        }

        [RequestPacketHandler("BigWorldMainlineConsumablesSlotChangeRequest")]
        public static void BigWorldMainlineConsumablesSlotChangeRequestHandler(Session session, Packet.Request packet)
        {
            BigWorldMainlineConsumablesSlotChangeRequest request = packet.Deserialize<BigWorldMainlineConsumablesSlotChangeRequest>();
            int maxSlots = ConsumablesSlotMaxCount();
            if (request.SlotId < 1 || request.SlotId > maxSlots)
            {
                session.SendResponse(new BigWorldMainlineConsumablesSlotChangeResponse { Code = CodeInvalidConsumablesSlotIndex }, packet.Id);
                return;
            }

            BigWorldMainlineData data = BigWorldMainlineData.LoadOrCreate(session.player.PlayerData.Id);
            if (!ValidateSlotRequestLevel(session, data, request.LevelId))
            {
                session.SendResponse(new BigWorldMainlineConsumablesSlotChangeResponse { Code = CodeRequestLevelMismatch }, packet.Id);
                return;
            }

            int mainId = ResolveActiveMainId(data);
            BigWorldMainlineMainRecord main = GetOrCreateMainRecord(data, mainId);

            if (request.ItemId <= 0)
            {
                // Client sends -1 (XMainLineBWItemControl:UnEquipItem) or 0 to clear a slot.
                main.ConsumablesSlots.Remove(request.SlotId);
                data.Save();
                session.SendResponse(new BigWorldMainlineConsumablesSlotChangeResponse
                {
                    Code = 0,
                    ConsumablesSlots = new Dictionary<int, int>(main.ConsumablesSlots)
                }, packet.Id);
                return;
            }

            if (!IsValidMainlineItemTemplate(request.ItemId))
            {
                session.SendResponse(new BigWorldMainlineConsumablesSlotChangeResponse { Code = CodeMainlineItemTemplateNotFound }, packet.Id);
                return;
            }

            if (GetTotalItemCount(data, main, request.ItemId) <= 0)
            {
                session.SendResponse(new BigWorldMainlineConsumablesSlotChangeResponse { Code = CodeMainlineItemCountNotEnough }, packet.Id);
                return;
            }

            // Remove the item from any other slot first (matches XUiMainLineEquipCostPopup:OnBtnReplaceClick two-step move).
            int? previousSlot = main.ConsumablesSlots
                .Where(entry => entry.Value == request.ItemId && entry.Key != request.SlotId)
                .Select(entry => (int?)entry.Key)
                .FirstOrDefault();
            if (previousSlot.HasValue)
                main.ConsumablesSlots.Remove(previousSlot.Value);

            main.ConsumablesSlots[request.SlotId] = request.ItemId;
            data.Save();

            session.SendResponse(new BigWorldMainlineConsumablesSlotChangeResponse
            {
                Code = 0,
                ConsumablesSlots = new Dictionary<int, int>(main.ConsumablesSlots)
            }, packet.Id);
        }

        [RequestPacketHandler("BigWorldMainlineConsumablesSlotBatchChangeRequest")]
        public static void BigWorldMainlineConsumablesSlotBatchChangeRequestHandler(Session session, Packet.Request packet)
        {
            BigWorldMainlineConsumablesSlotBatchChangeRequest request = packet.Deserialize<BigWorldMainlineConsumablesSlotBatchChangeRequest>();
            if (request.ConsumablesSlotChanges is null || request.ConsumablesSlotChanges.Count == 0)
            {
                session.SendResponse(new BigWorldMainlineConsumablesSlotBatchChangeResponse { Code = CodeConsumablesSlotChangeFailed }, packet.Id);
                return;
            }

            int maxSlots = ConsumablesSlotMaxCount();
            foreach (int slotId in request.ConsumablesSlotChanges.Keys)
            {
                if (slotId < 1 || slotId > maxSlots)
                {
                    session.SendResponse(new BigWorldMainlineConsumablesSlotBatchChangeResponse { Code = CodeInvalidConsumablesSlotIndex }, packet.Id);
                    return;
                }
            }

            BigWorldMainlineData data = BigWorldMainlineData.LoadOrCreate(session.player.PlayerData.Id);
            if (!ValidateSlotRequestLevel(session, data, request.LevelId))
            {
                session.SendResponse(new BigWorldMainlineConsumablesSlotBatchChangeResponse { Code = CodeRequestLevelMismatch }, packet.Id);
                return;
            }

            int mainId = ResolveActiveMainId(data);
            BigWorldMainlineMainRecord main = GetOrCreateMainRecord(data, mainId);

            // Validate every change atomically before mutating.
            HashSet<int> assignedPositiveItems = [];
            foreach ((int _, int itemId) in request.ConsumablesSlotChanges)
            {
                if (itemId <= 0)
                    continue;
                if (!IsValidMainlineItemTemplate(itemId))
                {
                    session.SendResponse(new BigWorldMainlineConsumablesSlotBatchChangeResponse { Code = CodeMainlineItemTemplateNotFound }, packet.Id);
                    return;
                }
                if (GetTotalItemCount(data, main, itemId) <= 0)
                {
                    session.SendResponse(new BigWorldMainlineConsumablesSlotBatchChangeResponse { Code = CodeMainlineItemCountNotEnough }, packet.Id);
                    return;
                }
                if (!assignedPositiveItems.Add(itemId))
                {
                    session.SendResponse(new BigWorldMainlineConsumablesSlotBatchChangeResponse { Code = CodeConsumablesSlotChangeFailed }, packet.Id);
                    return;
                }
            }

            Dictionary<int, int> updated = new(main.ConsumablesSlots);
            // Clear any unchanged slot that currently holds an item being moved by this batch.
            foreach (int slot in updated.Keys.ToList())
            {
                if (!request.ConsumablesSlotChanges.ContainsKey(slot) && assignedPositiveItems.Contains(updated[slot]))
                    updated.Remove(slot);
            }
            foreach ((int slotId, int itemId) in request.ConsumablesSlotChanges)
            {
                if (itemId <= 0)
                    updated.Remove(slotId);
                else
                    updated[slotId] = itemId;
            }

            main.ConsumablesSlots = updated;
            data.Save();

            session.SendResponse(new BigWorldMainlineConsumablesSlotBatchChangeResponse
            {
                Code = 0,
                ConsumablesSlots = new Dictionary<int, int>(main.ConsumablesSlots)
            }, packet.Id);
        }

        private static bool ValidateSlotRequestLevel(Session session, BigWorldMainlineData data, int levelId)
        {
            if (levelId <= 0)
                return false;
            if (IsMainlineWorld(session.BigWorldWorldId) && data.LastLevelId > 0)
                return levelId == data.LastLevelId;
            return BigWorldModule.Levels.Value.ContainsKey(levelId);
        }

        private static int ResolveActiveMainId(BigWorldMainlineData data) =>
            data.ActiveMainId > 0 && IsConfiguredMainId(data.ActiveMainId) ? data.ActiveMainId : DefaultMainId();

        // Client XMainLineBWItemModel:GetCurrentBackpack sums Temp.Count + Temp.ExtraTempCount + Save.Count.
        private static int GetTotalItemCount(BigWorldMainlineData data, BigWorldMainlineMainRecord main, int itemId)
        {
            long total = main.ItemBag.GetValueOrDefault(itemId);
            if (data.HasActiveTempBag && data.TempItems.TryGetValue(itemId, out BigWorldMainlineTempItemRecord? temp))
                total += (long)temp.Count + temp.ExtraTempCount;
            return total > int.MaxValue ? int.MaxValue : (int)Math.Max(0, total);
        }

        private static Dictionary<int, BigWorldMainlineTempItem> BuildTempItemsDto(BigWorldMainlineData data) =>
            data.TempItems.ToDictionary(
                entry => entry.Key,
                entry => new BigWorldMainlineTempItem
                {
                    Id = entry.Value.Id,
                    Count = entry.Value.Count,
                    BaseCount = entry.Value.BaseCount,
                    ExtraTempCount = entry.Value.ExtraTempCount
                });

        #endregion

        #region Mainline Album (4 Requests, UniverseType = 2)

        [RequestPacketHandler("BigWorldMainlineAlbumDataRequest")]
        public static void BigWorldMainlineAlbumDataRequestHandler(Session session, Packet.Request packet)
        {
            BigWorldMainlineData data = BigWorldMainlineData.LoadOrCreate(session.player.PlayerData.Id);
            session.SendResponse(new BigWorldMainlineAlbumDataResponse
            {
                Code = 0,
                PhotoDatas = VisiblePhotos(data),
                TaskPhotoData = TaskPhotos(data)
            }, packet.Id);
        }

        [RequestPacketHandler("BigWorldMainlineAlbumAddPhotoRequest")]
        public static void BigWorldMainlineAlbumAddPhotoRequestHandler(Session session, Packet.Request packet)
        {
            BigWorldMainlineAlbumAddPhotoRequest request = packet.Deserialize<BigWorldMainlineAlbumAddPhotoRequest>();
            BigWorldMainlineData data = BigWorldMainlineData.LoadOrCreate(session.player.PlayerData.Id);

            if (!request.IsTaskHidePhoto && data.AlbumPhotos.Count(photo => !photo.IsTaskHidePhoto) >= BigWorldConfigInt("AlbumCapacity"))
            {
                session.SendResponse(new BigWorldMainlineAlbumAddPhotoResponse { Code = CodeAlbumFull }, packet.Id);
                return;
            }

            int refId = Math.Max(0, request.PhotoRefId);
            BigWorldAlbumPhoto photo = new()
            {
                Id = ++data.AlbumPhotoIdSequence,
                CheckSalt = RandomNumberGenerator.GetInt32(1, int.MaxValue),
                IsTaskHidePhoto = request.IsTaskHidePhoto,
                TaskHideUniqueId = refId,
                MessageRefId = refId,
                CreateTime = Now
            };
            if (photo.IsTaskHidePhoto && photo.TaskHideUniqueId > 0)
                data.AlbumPhotos.RemoveAll(old => old.IsTaskHidePhoto && old.TaskHideUniqueId == photo.TaskHideUniqueId);
            data.AlbumPhotos.Add(photo);
            data.Save();

            BigWorldPhotoData dto = ToPhotoData(photo);
            session.SendResponse(new BigWorldMainlineAlbumAddPhotoResponse { Code = 0, PhotoData = dto }, packet.Id);
        }

        [RequestPacketHandler("BigWorldMainlineAlbumDeletePhotoRequest")]
        public static void BigWorldMainlineAlbumDeletePhotoRequestHandler(Session session, Packet.Request packet)
        {
            BigWorldMainlineAlbumDeletePhotoRequest request = packet.Deserialize<BigWorldMainlineAlbumDeletePhotoRequest>();
            List<int> ids = request.PhotoIds ?? [];
            BigWorldMainlineData data = BigWorldMainlineData.LoadOrCreate(session.player.PlayerData.Id);
            if (ids.Count == 0 || ids.Any(id => !data.AlbumPhotos.Any(photo => photo.Id == id)))
            {
                session.SendResponse(new BigWorldMainlineAlbumDeletePhotoResponse { Code = CodeAlbumInvalidDeleteIds }, packet.Id);
                return;
            }

            data.AlbumPhotos.RemoveAll(photo => ids.Contains(photo.Id));
            data.Save();
            session.SendResponse(new BigWorldMainlineAlbumDeletePhotoResponse { Code = 0 }, packet.Id);
        }

        [RequestPacketHandler("BigWorldMainlineAlbumUpdatePhotoRequest")]
        public static void BigWorldMainlineAlbumUpdatePhotoRequestHandler(Session session, Packet.Request packet)
        {
            BigWorldMainlineAlbumUpdatePhotoRequest request = packet.Deserialize<BigWorldMainlineAlbumUpdatePhotoRequest>();
            BigWorldMainlineData data = BigWorldMainlineData.LoadOrCreate(session.player.PlayerData.Id);
            BigWorldAlbumPhoto? photo = data.AlbumPhotos.FirstOrDefault(row => row.Id == request.PhotoId);

            int code = photo is null ? CodeAlbumPhotoNotFound
                : string.IsNullOrWhiteSpace(request.Remark) ? CodeAlbumPhotoRemarkIsNullOrEmpty
                : request.Remark.Length > BigWorldConfigInt("AlbumMaxRemarkLength") ? CodeAlbumPhotoRemarkTooLong
                : request.Remark.Any(char.IsControl) ? CodeAlbumPhotoRemarkInvalid
                : 0;
            if (code == 0)
            {
                photo!.Remark = request.Remark;
                data.Save();
            }

            session.SendResponse(new BigWorldMainlineAlbumUpdatePhotoResponse { Code = code }, packet.Id);
        }

        private static List<BigWorldPhotoData> VisiblePhotos(BigWorldMainlineData data) =>
            data.AlbumPhotos.Where(photo => !photo.IsTaskHidePhoto).Select(ToPhotoData).ToList();

        private static Dictionary<int, BigWorldPhotoData> TaskPhotos(BigWorldMainlineData data) =>
            data.AlbumPhotos.Where(photo => photo.IsTaskHidePhoto).ToDictionary(photo => photo.Id, ToPhotoData);

        private static BigWorldPhotoData ToPhotoData(BigWorldAlbumPhoto photo) => new()
        {
            Id = photo.Id,
            CheckSalt = photo.CheckSalt,
            IsTaskHidePhoto = photo.IsTaskHidePhoto,
            PhotoRefId = photo.MessageRefId,
            MessageRefId = photo.MessageRefId,
            Remark = photo.Remark,
            CreateTime = photo.CreateTime
        };

        #endregion

        #region Stage Settlement, Achievements, and Temp Item Runtime Helpers

        // Records a mid-stage achievement as pending and pushes NotifyBigWorldMainlineCompleteAchievement.
        public static bool CompleteStageAchievement(Session session, int stageId, int achievementId, out int errorCode)
        {
            if (!Stages.Value.TryGetValue(stageId, out BigWorldMainlineStageTable? stage))
            {
                errorCode = CodeStageConfigNotFound;
                return false;
            }
            if (!Achievements.Value.ContainsKey(achievementId))
            {
                errorCode = CodeAchievementCfgNotFound;
                return false;
            }
            if (!stage.AchievementIds.Contains(achievementId))
            {
                errorCode = CodeAchievementNotBelongToStage;
                return false;
            }

            BigWorldMainlineData data = BigWorldMainlineData.LoadOrCreate(session.player.PlayerData.Id);
            BigWorldMainlineStageRecord record = GetOrCreateStageRecord(data, stageId);
            if (record.CompletedAchievementIds.Contains(achievementId) || record.PendingCompletedAchievementIds.Contains(achievementId))
            {
                errorCode = CodeAchievementAlreadyCompleted;
                return false;
            }

            record.PendingCompletedAchievementIds.Add(achievementId);
            data.Save();

            session.SendPush(new NotifyBigWorldMainlineCompleteAchievement
            {
                StageId = stageId,
                AchievementId = achievementId
            });
            errorCode = 0;
            return true;
        }

        // Settles a normal or training stage (pushes NotifyBigWorldStageData + NotifyBigWorldStageFinish).
        internal static bool HasPassedStage(Session session, int stageId) =>
            HasPassedStage(session.player, stageId);

        internal static bool HasPassedStage(Player player, int stageId)
        {
            if (!Stages.Value.ContainsKey(stageId) && !BigWorldStages.Value.ContainsKey(stageId))
                return false;
            BigWorldMainlineData? data = BigWorldMainlineData.FindByPlayerId(player.PlayerData.Id);
            return data is not null && data.Stages.TryGetValue(stageId, out BigWorldMainlineStageRecord? record) && record.Passed;
        }

        internal static bool HasCompletedChallengeTask(Player player, int stageId, int questId, int objectiveId)
        {
            if (stageId <= 0 || questId <= 0 || objectiveId <= 0 || !Stages.Value.ContainsKey(stageId))
                return false;
            BigWorldMainlineData? data = BigWorldMainlineData.FindByPlayerId(player.PlayerData.Id);
            return data is not null
                && data.Stages.TryGetValue(stageId, out BigWorldMainlineStageRecord? record)
                && record.CompletedChallengeTaskIds.TryGetValue(questId, out List<int>? objs)
                && objs.Contains(objectiveId);
        }

        public static bool FinishStage(Session session, int stageId, out int errorCode)
        {
            if (!Stages.Value.TryGetValue(stageId, out BigWorldMainlineStageTable? stage))
            {
                if (!BigWorldStages.Value.TryGetValue(stageId, out BigWorldStageTable? bwStage))
                {
                    errorCode = CodeStageConfigNotFound;
                    return false;
                }
                if (bwStage.IsStory != 0)
                {
                    errorCode = CodeStageTypeNotMatch;
                    return false;
                }

                BigWorldMainlineData bwData = BigWorldMainlineData.LoadOrCreate(session.player.PlayerData.Id);
                BigWorldMainlineStageRecord bwRecord = GetOrCreateStageRecord(bwData, stageId);
                bwRecord.Passed = true;
                if (bwData.ActiveStageId == stageId)
                    bwData.ActiveStageId = 0;
                bwData.Save();
                session.BigWorldStagePassVersion++;

                session.SendPush(new NotifyBigWorldStageData { StageList = [ToStageDto(bwRecord)] });
                session.SendPush(new NotifyBigWorldStageFinish { Code = 0, StageId = stageId });
                TaskModule.SendStoryTaskSync(session);
                TaskModule.SendAffectionStoryTaskSync(session);
                errorCode = 0;
                return true;
            }
            if (stage.MainlineStageType == StageTypeHardMode)
            {
                errorCode = CodeStageTypeNotMatch;
                return false;
            }

            if (IsTrainingStage(stage))
            {
                session.SendPush(new NotifyBigWorldStageFinish { Code = 0, StageId = stageId });
                errorCode = 0;
                return true;
            }

            BigWorldMainlineData data = BigWorldMainlineData.LoadOrCreate(session.player.PlayerData.Id);
            BigWorldMainlineStageRecord record = GetOrCreateStageRecord(data, stageId);
            record.Passed = true;
            PromotePendingAchievements(record);

            if (Chapters.Value.TryGetValue(stage.ChapterId, out BigWorldMainlineChapterTable? chapter)
                && data.Mains.TryGetValue(chapter.MainId, out BigWorldMainlineMainRecord? main)
                && main.SavedStageId == stageId)
            {
                main.SavedStageId = 0;
                main.SavedLevelId = 0;
            }
            if (data.ActiveStageId == stageId)
                data.ActiveStageId = 0;
            data.Save();
            session.BigWorldStagePassVersion++;

            session.SendPush(new NotifyBigWorldStageData { StageList = [ToStageDto(record)] });
            session.SendPush(new NotifyBigWorldStageFinish { Code = 0, StageId = stageId });
            TaskModule.SendStoryTaskSync(session);
            errorCode = 0;
            return true;
        }

        // Settles a HardMode (Challenge) stage (pushes rewards, NotifyBigWorldStageData, and NotifyBigWorldMainlineHardModeStageFinish).
        public static bool FinishHardModeStage(
            Session session,
            int stageId,
            bool isWin,
            long passTimeMs,
            IReadOnlyDictionary<int, List<int>>? completedChallengeTasks,
            out List<RewardGoods> rewards,
            out int errorCode)
        {
            rewards = [];
            if (!Stages.Value.TryGetValue(stageId, out BigWorldMainlineStageTable? stage))
            {
                errorCode = CodeStageConfigNotFound;
                return false;
            }
            if (stage.MainlineStageType != StageTypeHardMode)
            {
                errorCode = CodeStageTypeNotMatch;
                return false;
            }
            if (passTimeMs < 0)
            {
                errorCode = CodeInvalidRequest;
                return false;
            }

            if (!isWin)
            {
                session.SendPush(new NotifyBigWorldMainlineHardModeStageFinish
                {
                    StageId = stageId,
                    IsWin = false,
                    PassTime = passTimeMs,
                    RewardGoodsList = []
                });
                errorCode = 0;
                return true;
            }

            BigWorldMainlineData data = BigWorldMainlineData.LoadOrCreate(session.player.PlayerData.Id);
            BigWorldMainlineStageRecord record = GetOrCreateStageRecord(data, stageId);
            record.Passed = true;
            session.BigWorldStagePassVersion++;
            if (passTimeMs > 0 && (record.LowestPassTime <= 0 || passTimeMs < record.LowestPassTime))
                record.LowestPassTime = passTimeMs;
            PromotePendingAchievements(record);

            List<RewardGrant> grants = [];
            List<RewardGoodsTable> repeatableGoods = [];
            if (ChallengeRewards.Value.TryGetValue(stageId, out BigWorldMainlineChallengeRewardTable? challengeCfg))
            {
                if (!record.FirstPassRewardClaimed && challengeCfg.FirstPassRewardId > 0)
                {
                    List<RewardGoodsTable> firstGoods = RewardHandler.GetRewardGoods(challengeCfg.FirstPassRewardId);
                    if (firstGoods.Count > 0)
                    {
                        record.FirstPassRewardClaimed = true;
                        grants.Add(new RewardGrant($"bw_mainline_challenge_first:{stageId}", firstGoods));
                    }
                }
                if (challengeCfg.NormalPassRewardId > 0)
                    repeatableGoods.AddRange(RewardHandler.GetRewardGoods(challengeCfg.NormalPassRewardId));

                int questId = challengeCfg.ChallengeQuestIds;
                int objectiveId = challengeCfg.ChallengeQuestObjectiveIds;
                if (questId > 0 && objectiveId > 0)
                {
                    if (completedChallengeTasks is not null
                        && completedChallengeTasks.TryGetValue(questId, out List<int>? reportedObjectives)
                        && reportedObjectives.Contains(objectiveId))
                    {
                        if (!record.CompletedChallengeTaskIds.TryGetValue(questId, out List<int>? savedObjectives))
                            record.CompletedChallengeTaskIds[questId] = savedObjectives = [];
                        if (!savedObjectives.Contains(objectiveId))
                            savedObjectives.Add(objectiveId);
                    }

                    bool taskDone = record.CompletedChallengeTaskIds.TryGetValue(questId, out List<int>? existingObjectives)
                        && existingObjectives.Contains(objectiveId);
                    if (taskDone
                        && !record.ClaimedChallengeRewardIndices.Contains(0)
                        && challengeCfg.ChallengeRewardIds > 0)
                    {
                        List<RewardGoodsTable> taskGoods = RewardHandler.GetRewardGoods(challengeCfg.ChallengeRewardIds);
                        if (taskGoods.Count > 0)
                        {
                            record.ClaimedChallengeRewardIndices.Add(0);
                            grants.Add(new RewardGrant($"bw_mainline_challenge_task:{stageId}:0", taskGoods));
                        }
                    }
                }
            }

            // Persist stage & claim flags before applying rewards.
            data.Save();

            if (grants.Count > 0)
            {
                RewardApplicationResult onceResult = RewardHandler.ApplyRewardsOnceAndPersist(grants, session);
                onceResult.SendPushes(session);
                rewards.AddRange(onceResult.RewardGoods);
            }
            if (repeatableGoods.Count > 0)
            {
                RewardApplicationResult repeatResult = RewardHandler.ApplyRewards(repeatableGoods, session);
                Session.SaveAllParallel(session.inventory.Save, session.character.Save, session.player.Save);
                repeatResult.SendPushes(session);
                rewards.AddRange(repeatResult.RewardGoods);
            }

            session.SendPush(new NotifyBigWorldStageData { StageList = [ToStageDto(record)] });
            session.SendPush(new NotifyBigWorldMainlineHardModeStageFinish
            {
                StageId = stageId,
                IsWin = true,
                PassTime = passTimeMs,
                RewardGoodsList = rewards
            });
            TaskModule.SendStoryTaskSync(session);
            errorCode = 0;
            return true;
        }

        // Grants a DlcMainlineQuestItemRewardGroup into the active in-stage temporary bag and pushes NotifyBigWorldMainlineTempItemBagUpdate.
        public static bool GrantTempQuestItemRewardGroup(Session session, int groupId, out int errorCode)
        {
            BigWorldMainlineData data = BigWorldMainlineData.LoadOrCreate(session.player.PlayerData.Id);
            return GrantTempQuestItemRewardGroup(session, data, groupId, out errorCode, save: true);
        }

        internal static bool GrantTempQuestItemRewardGroup(
            Session session,
            BigWorldMainlineData data,
            int groupId,
            out int errorCode,
            bool save)
        {
            if (!ItemRewardGroups.Value.TryGetValue(groupId, out DlcMainlineQuestItemRewardGroupTable? group))
            {
                errorCode = CodeMainlineRewardGroupNotFound;
                return false;
            }

            List<DlcMainlineQuestItemRewardGoodsTable> resolvedGoods = [];
            int rewardId = group.MainlineRewardIds;
            if (!ItemRewards.Value.TryGetValue(rewardId, out DlcMainlineQuestItemRewardTable? reward))
            {
                errorCode = CodeMainlineRewardConfigNotFound;
                return false;
            }
            foreach (int subId in reward.SubIds)
            {
                if (!ItemRewardGoods.Value.TryGetValue(subId, out DlcMainlineQuestItemRewardGoodsTable? goods))
                {
                    errorCode = CodeMainlineRewardConfigNotFound;
                    return false;
                }
                resolvedGoods.Add(goods);
            }

            data.HasActiveTempBag = true;
            foreach (DlcMainlineQuestItemRewardGoodsTable goods in resolvedGoods)
            {
                if (!data.TempItems.TryGetValue(goods.ItemId, out BigWorldMainlineTempItemRecord? temp))
                {
                    temp = new BigWorldMainlineTempItemRecord { Id = goods.ItemId };
                    data.TempItems[goods.ItemId] = temp;
                }
                long nextCount = (long)temp.Count + goods.ItemCount;
                temp.Count = nextCount > int.MaxValue ? int.MaxValue : (int)nextCount;
            }

            int mainId = ResolveActiveMainId(data);
            BigWorldMainlineMainRecord main = GetOrCreateMainRecord(data, mainId);
            if (save)
                data.Save();

            session.SendPush(new NotifyBigWorldMainlineTempItemBagUpdate
            {
                TempItems = BuildTempItemsDto(data),
                ConsumablesSlots = new Dictionary<int, int>(main.ConsumablesSlots)
            });
            errorCode = 0;
            return true;
        }

        private static void PromotePendingAchievements(BigWorldMainlineStageRecord record)
        {
            foreach (int achievementId in record.PendingCompletedAchievementIds)
            {
                if (!record.CompletedAchievementIds.Contains(achievementId))
                    record.CompletedAchievementIds.Add(achievementId);
            }
            record.PendingCompletedAchievementIds.Clear();
        }

        #endregion
    }
}
