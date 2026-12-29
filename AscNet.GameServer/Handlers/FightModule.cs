using AscNet.Common;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers.Drops;
using AscNet.Table.V2.share.config;
using AscNet.Table.V2.share.equip;
using AscNet.Table.V2.share.partner;
using AscNet.Table.V2.share.team;
using AscNet.Table.V2.share.character;
using AscNet.Table.V2.share.character.enhanceskill;
using AscNet.Table.V2.share.character.skill;
using AscNet.Table.V2.share.fuben;
using AscNet.Table.V2.share.fashion;
using AscNet.Table.V2.share.fuben.mainline2;
using MainLineChapterTable = AscNet.Table.V2.share.fuben.mainline.ChapterTable;
using AscNet.Table.V2.share.item;
using AscNet.Table.V2.share.reward;
using AscNet.Table.V2.share.robot;
using AscNet.GameServer.Game;
using MessagePack;

namespace AscNet.GameServer.Handlers
{
    #region MsgPackScheme
#pragma warning disable CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider declaring as nullable.
    public enum RewardType
    {
        Item = 1,
        Character = 2,
        Equip = 3,
        Fashion = 4,
        BaseEquip = 5,
        Furniture = 9,
        HeadPortrait = 10,
        DormCharacter = 11,
        ChatEmoji = 12,
        WeaponFashion = 13,
        Collection = 14,
        Background = 15,
        Pokemon = 16,
        Partner = 17,
        Nameplate = 18,
        RankScore = 20,
        Medal = 21,
        DrawTicket = 22,
        ChatBoard = 26,
        FashionColor = 34,
        RelinkItem = 35,
        MainUiSkin = 36,
        BigWorldMainlineItem = 37,
        CommanderItem = 38,
        SkyTower = 39
    }

    [MessagePackObject(true)]
    public class Operation
    {
        public bool? MoveOperated { get; set; }
        public int MoveOperation { get; set; }
        public int CameraRotationX { get; set; }
        public int CameraRotationY { get; set; }
        public int CameraInput { get; set; }
        public long IncId { get; set; }
        public int[] ClickOperation { get; set; }
        public int[] SpecialOperation { get; set; }
    }

    [MessagePackObject(true)]
    public class NpcHp
    {
        public int CharacterId { get; set; }
        public int NpcId { get; set; }
        public int Type { get; set; }
        public int Level { get; set; }
        public List<int> BuffIds { get; set; }
        public Dictionary<int, dynamic> AttrTable { get; set; }
    }

    [MessagePackObject(true)]
    public partial class NpcDpsTable
    {
        public long Value { get; set; }
        public long MaxValue { get; set; }
        public int RoleId { get; set; }
        public int NpcId { get; set; }
        public int CharacterId { get; set; }
        public long DamageTotal { get; set; }
        public long DamageNormal { get; set; }
        public List<long> DamageMagic { get; set; } = new();
        public long BreakEndure { get; set; }
        public long Cure { get; set; }
        public long Hurt { get; set; }
        public int Type { get; set; }
        public int Level { get; set; }
        public List<int> BuffIds { get; set; } = new();
        public dynamic AttrTable { get; set; }
    }

    [MessagePackObject(true)]
    public class FightSettleResult
    {
        public bool IsWin { get; set; }
        public bool IsForceExit { get; set; }
        public uint StageId { get; set; }
        public int StageLevel { get; set; }
        public long FightId { get; set; }
        public int RebootCount { get; set; }
        public int AddStars { get; set; }
        public int Achievement { get; set; }
        public long StartFrame { get; set; }
        public long SettleFrame { get; set; }
        public long PauseFrame { get; set; }
        public long ExSkillPauseFrame { get; set; }
        public long SettleCode { get; set; }
        public int DodgeTimes { get; set; }
        public int NormalAttackTimes { get; set; }
        public int ConsumeBallTimes { get; set; }
        public int StuntSkillTimes { get; set; }
        public int PauseTimes { get; set; }
        public int HighestCombo { get; set; }
        public int DamagedTimes { get; set; }
        public int MatrixTimes { get; set; }
        public long HighestDamage { get; set; }
        public long TotalDamage { get; set; }
        public long TotalDamaged { get; set; }
        public long TotalCure { get; set; }
        public long[] PlayerIds { get; set; }
        public dynamic[] PlayerData { get; set; }
        public dynamic? IntToIntRecord { get; set; }
        public Dictionary<string, int>? StringToIntRecord { get; set; } = new();
        public Dictionary<int, Dictionary<int, int>> DamageSourceDic { get; set; } = new();
        public Dictionary<string, List<int>> StringToListIntRecord { get; set; } = new();
        public Dictionary<long, Operation> Operations { get; set; }
        public long[] Codes { get; set; }
        public long LeftTime { get; set; }
        public Dictionary<int, NpcHp> NpcHpInfo { get; set; }
        public Dictionary<int, NpcDpsTable> NpcDpsTable { get; set; }
        public dynamic[] EventSet { get; set; }
        public long DeathTotalMyTeam { get; set; }
        public long DeathTotalEnemy { get; set; }
        public Dictionary<int, int> DeathRecord { get; set; } = new();
        public dynamic[] GroupDropDatas { get; set; }
        public dynamic? EpisodeFightResults { get; set; }
        public dynamic? CustomData { get; set; }
    }

    [MessagePackObject(true)]
    public class FightSettleRequest
    {
        public FightSettleResult Result { get; set; }
    }

    [MessagePackObject(true)]
    public sealed class TeamSetTeamRequestWire
    {
        [MessagePackObject(true)]
        public sealed class TeamDataWire
        {
            public int TeamId { get; set; }
            public int TeamType { get; set; }
            public int CaptainPos { get; set; }
            public Dictionary<int, long>? TeamData { get; set; }
            public int FirstFightPos { get; set; }
            public string? TeamName { get; set; }
            public int SelectedGeneralSkill { get; set; }
            public int EnterCgIndex { get; set; }
            public int SettleCgIndex { get; set; }
        }

        public TeamDataWire? TeamData { get; set; }
    }

    [MessagePackObject(true)]
    public sealed class FightSettleHeaderRequest
    {
        public FightSettleHeaderResult? Result { get; set; }
    }

    [MessagePackObject(true)]
    public sealed class FightSettleHeaderResult
    {
        public bool IsWin { get; set; }
        public bool IsForceExit { get; set; }
        public uint StageId { get; set; }
        public long FightId { get; set; }
        public long LeftTime { get; set; }
        public int RebootCount { get; set; }
    }

    [MessagePackObject(true)]
    public class EnterStoryRequest
    {
        public int StageId { get; set; }
    }

    [MessagePackObject(true)]
    public class EnterStoryResponse
    {
        public int Code { get; set; }
    }

    [MessagePackObject(true)]
    public class FightRebootRequest
    {
        public int FightId { get; set; }
        public int RebootCount { get; set; }
    }

    [MessagePackObject(true)]
    public class FightRebootResponse
    {
        public int Code { get; set; }
    }

    [MessagePackObject(true)]
    public class FightRestartRequest
    {
        public int FightId { get; set; }
    }

    [MessagePackObject(true)]
    public class FightRestartResponse
    {
        public int Code { get; set; }
        public int Seed { get; set; }
    }

    [MessagePackObject(true)]
    public class KcpConfirmRequest
    {
    }

    [MessagePackObject(true)]
    public class KcpConfirmResponse
    {
    }

    [MessagePackObject(true)]
    public class JoinFightRequest
    {
        public long FightId { get; set; }
        public int PlayerId { get; set; }
        public string Token { get; set; }
    }

    [MessagePackObject(true)]
    public class JoinFightResponse
    {
        public int Code { get; set; }
        public int Port { get; set; }
        public uint Conv { get; set; }
        public object? FightData { get; set; }
    }

    [MessagePackObject(true)]
    public class FightHeartbeatRequest
    {
        public int Frame { get; set; }
    }

    [MessagePackObject(true)]
    public class FightHeartbeatResponse
    {
        public int Code { get; set; }
    }

    [MessagePackObject(true)]
    public class FightReconnectRequest
    {
        public long FightId { get; set; }
        public int PlayerId { get; set; }
        public int Frame { get; set; }
    }

    [MessagePackObject(true)]
    public class FightReconnectResponse
    {
        public int Code { get; set; }
        public int Port { get; set; }
        public uint Conv { get; set; }
        public List<dynamic> Operations { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class LoadCompleteRequest
    {
    }

    [MessagePackObject(true)]
    public class LoadCompleteResponse
    {
        public int Code { get; set; }
    }

    [MessagePackObject(true)]
    public class CheckCodeRequest
    {
        public int Frame { get; set; }
        public int Code { get; set; }
    }

    [MessagePackObject(true)]
    public class CheckCodeResponse
    {
        public int Code { get; set; }
    }

    [MessagePackObject(true)]
    public class SegmentCheckFightResponse
    {
        public int Code { get; set; }
    }

    [MessagePackObject(true)]
    public class LeaveFightRequest
    {
    }

    [MessagePackObject(true)]
    public class LeaveFightResponse
    {
        public int Code { get; set; }
    }
#pragma warning restore CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider declaring as nullable.
    #endregion

    /// One client version's enhance-skill inputs: the authored groups of a character and the
    /// authored skills of a group. Premade deployments resolve both from the robot row's version.
    internal sealed class EnhanceSkillSource(Func<int, IReadOnlyList<int>> groupIds, Func<int, IReadOnlyList<int>> skillIds)
    {
        // Live tables shipped with the server, used by every deployment from the live Robot table.
        internal static EnhanceSkillSource Live { get; } = new(
            characterId => TableReaderV2.Parse<EnhanceSkillTable>()
                .Find(row => row.CharacterId == characterId)?.SkillGroupId ?? [],
            groupId => TableReaderV2.Parse<EnhanceSkillGroupTable>()
                .Find(row => row.Id == groupId)?.SkillId ?? []);

        internal IReadOnlyList<int> GroupIds(int characterId) => groupIds(characterId);
        internal IReadOnlyList<int> SkillIds(int groupId) => skillIds(groupId);
    }

    internal class FightModule
    {
        private const int TeamManagerSetTeamParaError = 20004003;
        private const int FightAuthorizationError = 1033;
        internal enum TeamPrefabValidationFailure
        {
            None,
            MissingPayload,
            InvalidTeamId,
            InvalidTeamName,
            InvalidTeamShape,
            InvalidMetadata,
            InvalidPositions,
            UnknownCharacter,
            DuplicateCharacter,
            InvalidGeneralSkill,
            InvalidNestedPosition,
            UnknownEquip,
            InvalidEquip,
            DuplicateEquip,
            UnknownPartner,
            DuplicatePartner,
            MissingPartnerSkillData,
            InvalidPartnerSkillTypes,
            InvalidPartnerMainSkillCount,
            UnknownPartnerSkillConfig,
            UnknownPartnerQuality,
            LockedPartnerMainSkill,
            InvalidPartnerPassiveLimit,
            TooManyPartnerPassiveSkills,
            DuplicatePartnerPassiveSkills,
            InvalidPartnerPassiveSkill,
            InvalidTags,
            InvalidSwitchSkill
        }

        private static readonly Lazy<HashSet<uint>> MainLine2AchievementStageIds = new(() => TableReaderV2.Parse<MainLine2StageTable>()
            .Select(stage => (uint)stage.Id)
            .ToHashSet());
        private static readonly Lazy<IReadOnlyDictionary<uint, int>> MainLineChapterIdsByStageId = new(() =>
            TableReaderV2.Parse<MainLineChapterTable>()
                .SelectMany(chapter => chapter.StageId
                    .Where(stageId => stageId > 0)
                    .Select(stageId => (StageId: (uint)stageId, chapter.ChapterId)))
                .ToDictionary(entry => entry.StageId, entry => entry.ChapterId));
        private static readonly Lazy<IReadOnlyList<StageTable>> HiddenStageUnlockTargets = new(() =>
            TableReaderV2.Parse<StageTable>()
                .Where(stage => stage.StageId > 0 && stage.UnlockEventId.Any(eventId => eventId > 0))
                .ToArray());
        // Stage.tsv encodes every stage-unlock event as <producerStageId><digit>; PreEventId is the
        // list of prior events consumed by a stage, not the events a stage is allowed to emit.
        private static readonly Lazy<HashSet<int>> KnownStageUnlockEventIds = new(() =>
            TableReaderV2.Parse<StageTable>()
                .SelectMany(stage => stage.UnlockEventId.Concat(stage.PreEventId))
                .Where(eventId => eventId > 0)
                .ToHashSet());
        private static readonly Lazy<IReadOnlyDictionary<int, int[]>> ProducedUnlockEventsByStageId = new(() =>
            KnownStageUnlockEventIds.Value
                .GroupBy(eventId => eventId / 10)
                .ToDictionary(group => group.Key, group => group.ToArray()));
        private static readonly Lazy<IReadOnlyDictionary<uint, int[]>> StageFightEventsByStageId = new(() =>
            TableReaderV2.Parse<StageFightEventTable>()
                .Where(row => row.StageId > 0 && row.FightEventIds is { Count: > 0 })
                .ToDictionary(
                    row => (uint)row.StageId,
                    row => row.FightEventIds.Where(id => id > 0).Distinct().ToArray()));

        internal static IReadOnlyList<int> BuildStageFightEventIds(uint stageId) =>
            StageFightEventsByStageId.Value.TryGetValue(stageId, out int[]? eventIds) ? eventIds : [];


        private static readonly Lazy<IReadOnlyDictionary<string, int>> TeamConfigValues = new(() =>
            TableReaderV2.Parse<TeamConfigTable>().ToDictionary(row => row.Key, row => row.Value));
        private static readonly Lazy<HashSet<int>> TeamPrefabTagIds = new(() =>
            TableReaderV2.Parse<TeamPrefabTagTable>().Select(row => row.Id).ToHashSet());
        private static readonly Lazy<IReadOnlyDictionary<uint, EquipTable>> EquipRowsById = new(() =>
            TableReaderV2.Parse<EquipTable>().ToDictionary(row => (uint)row.Id));
        private static readonly Lazy<IReadOnlyDictionary<int, EquipResonanceTable>> EquipResonanceRowsById = new(() =>
            TableReaderV2.Parse<EquipResonanceTable>().ToDictionary(row => row.Id));
        private static readonly Lazy<IReadOnlyDictionary<(int PoolId, int CharacterId), HashSet<int>>> WeaponSkillIdsByPoolAndCharacter = new(() =>
            TableReaderV2.Parse<WeaponSkillPoolTable>()
                .GroupBy(row => (row.PoolId, row.CharacterId))
                .ToDictionary(
                    group => group.Key,
                    group => group.SelectMany(row => row.SkillId).Where(skillId => skillId > 0).ToHashSet()));
        private static readonly Lazy<IReadOnlyDictionary<int, CharacterSkillTable>> CharacterSkillRowsById = new(() =>
            TableReaderV2.Parse<CharacterSkillTable>().ToDictionary(row => row.CharacterId));
        private static readonly Lazy<IReadOnlyDictionary<int, CharacterSkillGroupTable>> CharacterSkillGroupRowsById = new(() =>
            TableReaderV2.Parse<CharacterSkillGroupTable>().ToDictionary(row => row.Id));
        private static readonly Lazy<IReadOnlyDictionary<int, CharacterGeneralSkillTable>> CharacterGeneralSkillRowsById = new(() =>
            TableReaderV2.Parse<CharacterGeneralSkillTable>().ToDictionary(row => row.Id));
        private static readonly Lazy<IReadOnlyDictionary<int, PartnerSkillTable>> PartnerSkillRowsById = new(() =>
            TableReaderV2.Parse<PartnerSkillTable>().ToDictionary(row => row.PartnerId));
        private static readonly Lazy<IReadOnlyDictionary<int, PartnerMainSkillGroupTable>> PartnerMainSkillGroupRowsById = new(() =>
            TableReaderV2.Parse<PartnerMainSkillGroupTable>().ToDictionary(row => row.Id));
        private static readonly Lazy<IReadOnlyDictionary<int, PartnerPassiveSkillGroupTable>> PartnerPassiveSkillGroupRowsById = new(() =>
            TableReaderV2.Parse<PartnerPassiveSkillGroupTable>().ToDictionary(row => row.Id));
        private static readonly Lazy<IReadOnlyDictionary<(int PartnerId, int Quality), PartnerQualityTable>> PartnerQualityRowsByIdAndQuality = new(() =>
            TableReaderV2.Parse<PartnerQualityTable>()
                .ToDictionary(row => (row.PartnerId, row.Quality)));

        private static int TeamMaxPosition => TeamConfigValues.Value["TeamMaxPos"];
        private static int TeamPrefabLimit => TeamConfigValues.Value["MaxTeamPrefab"];

        [RequestPacketHandler("KcpConfirmRequest")]
        public static void KcpConfirmRequestHandler(Session session, Packet.Request packet)
        {
            session.SendResponse(new KcpConfirmResponse(), packet.Id);
        }

        [RequestPacketHandler("JoinFightRequest")]
        public static void JoinFightRequestHandler(Session session, Packet.Request packet)
        {
            _ = packet.Deserialize<JoinFightRequest>();
            session.SendResponse(new JoinFightResponse
            {
                Code = 1023
            }, packet.Id);
        }

        [RequestPacketHandler("FightHeartbeatRequest")]
        public static void FightHeartbeatRequestHandler(Session session, Packet.Request packet)
        {
            _ = packet.Deserialize<FightHeartbeatRequest>();
            session.SendResponse(new FightHeartbeatResponse(), packet.Id);
        }

        [RequestPacketHandler("FightReconnectRequest")]
        public static void FightReconnectRequestHandler(Session session, Packet.Request packet)
        {
            _ = packet.Deserialize<FightReconnectRequest>();
            session.SendResponse(new FightReconnectResponse
            {
                Code = 1033
            }, packet.Id);
        }

        [RequestPacketHandler("LoadCompleteRequest")]
        public static void LoadCompleteRequestHandler(Session session, Packet.Request packet)
        {
            BigWorld.BigWorldModule.SendPendingStartFightNotify(session);
            session.SendResponse(new LoadCompleteResponse(), packet.Id);
            BigWorld.BigWorldModule.SendPendingLoadCompleteXRpc(session);
        }

        [RequestPacketHandler("CheckCodeRequest")]
        public static void CheckCodeRequestHandler(Session session, Packet.Request packet)
        {
            _ = packet.Deserialize<CheckCodeRequest>();
            session.SendResponse(new CheckCodeResponse(), packet.Id);
        }

        [RequestPacketHandler("SegmentCheckFightRequest")]
        public static void SegmentCheckFightRequestHandler(Session session, Packet.Request packet)
        {
            session.SendResponse(new SegmentCheckFightResponse(), packet.Id);
        }

        [RequestPacketHandler("LeaveFightRequest")]
        public static void LeaveFightRequestHandler(Session session, Packet.Request packet)
        {
            if (TheatreModule.TryLeaveFight(session, out LeaveFightResponse theatreResponse, packet.Id)
                || Theatre3Module.TryLeaveFight(session, out theatreResponse)
                || BiancaTheatreModule.TryLeaveFight(session, out theatreResponse)
                || Theatre4Module.TryLeaveFight(session, out theatreResponse, packet.Id))
            {
                session.SendResponse(theatreResponse, packet.Id);
                return;
            }
            CerberusGameModule.CancelFight(session);
            session.ClearActiveFight();
            session.SendResponse(new LeaveFightResponse(), packet.Id);
        }

        [RequestPacketHandler("PreFightRequest")]
        public static void PreFightRequestHandler(Session session, Packet.Request packet)
        {
            PreFightRequest req = packet.Deserialize<PreFightRequest>();
            if (req.PreFightData is null)
            {
                session.SendResponse(new PreFightResponse { Code = 20003027 }, packet.Id);
                return;
            }
            int cerberusRecoveryCode = CerberusGameModule.RecoverPendingFight(session);
            if (cerberusRecoveryCode != 0)
            {
                session.SendResponse(new PreFightResponse { Code = cerberusRecoveryCode }, packet.Id);
                return;
            }
            if (TheatreModule.TryPreFight(session, req, out PreFightResponse originalTheatreResponse))
            {
                session.SendResponse(originalTheatreResponse, packet.Id);
                return;
            }
            if (GuildBossModule.TryPreFight(session, req, out PreFightResponse guildBossResponse)
                || GuildWarModule.TryPreFight(session, req, out guildBossResponse))
            {
                session.SendResponse(guildBossResponse, packet.Id);
                return;
            }
            if (Theatre3Module.TryPreFight(session, req, out PreFightResponse theatreResponse)
                || BiancaTheatreModule.TryPreFight(session, req, out theatreResponse)
                || Theatre4Module.TryPreFight(session, req, out theatreResponse, packet.Id))
            {
                session.SendResponse(theatreResponse, packet.Id);
                return;
            }
            int towerPreFightCode = TowerModule.ValidatePreFight(session, req.PreFightData);
            if (towerPreFightCode != 0)
            {
                session.SendResponse(new PreFightResponse { Code = towerPreFightCode }, packet.Id);
                return;
            }
            bool isCourseStage = CourseModule.IsStage(req.PreFightData.StageId);
            int courseCode = isCourseStage
                && (req.PreFightData.ChallengeCount != 1 || req.PreFightData.SpeedrunStageId != 0)
                    ? CourseModule.InvalidStage
                    : CourseModule.ValidatePreFight(session, req.PreFightData.StageId);
            if (courseCode != 0)
            {
                session.SendResponse(new PreFightResponse { Code = courseCode }, packet.Id);
                return;
            }
            int cerberusCode = CerberusGameModule.IsStage(req.PreFightData.StageId)
                ? CerberusGameModule.ValidatePreFight(session, req.PreFightData) : 0;
            if (cerberusCode != 0)
            {
                session.SendResponse(new PreFightResponse { Code = cerberusCode }, packet.Id);
                return;
            }
            int maintainerActionCode = MaintainerActionModule.ValidatePreFight(session, req.PreFightData);
            if (maintainerActionCode != 0)
            {
                session.SendResponse(new PreFightResponse { Code = maintainerActionCode }, packet.Id);
                return;
            }
            int explorePreFightCode = ExploreModule.ValidatePreFight(session, req.PreFightData);
            if (explorePreFightCode != 0)
            {
                session.SendResponse(new PreFightResponse { Code = explorePreFightCode }, packet.Id);
                return;
            }
            int trpgBossPreFightCode = TRPGModule.ValidateBossPreFight(session, req.PreFightData.StageId);
            if (trpgBossPreFightCode != 0)
            {
                session.SendResponse(new PreFightResponse { Code = trpgBossPreFightCode }, packet.Id);
                return;
            }
            StrongholdModule.Reconcile(session);
            if (StrongholdModule.TryAuthorizePreFight(session.player, req.PreFightData.StageId, out int strongholdCode))
            {
                if (strongholdCode != 0)
                {
                    session.SendResponse(new PreFightResponse { Code = strongholdCode }, packet.Id);
                    return;
                }
            }
            if (BfrtModule.TryAuthorizePreFight(session.player, req.PreFightData.StageId, out int bfrtCode)
                && bfrtCode != 0)
            {
                session.SendResponse(new PreFightResponse { Code = bfrtCode }, packet.Id);
                return;
            }
            StageTable? stageTable = ResolveStageTable(req.PreFightData.StageId, out bool isCurrentStudyStage);
            if (TransfiniteTowerModule.ApplyPreFight(session, req.PreFightData, out int towerCode) && towerCode != 0)
            {
                session.SendResponse(new PreFightResponse { Code = towerCode }, packet.Id);
                return;
            }
            if (stageTable is null
                && !BossModule.IsStage(req.PreFightData.StageId)
                && !BossInshotModule.IsStage(req.PreFightData.StageId)
                && !(ArenaModule.IsArenaStage(req.PreFightData.StageId) && req.PreFightData.SelectAreaId > 0)
                && !RepeatChallengeModule.IsStage(req.PreFightData.StageId)
                && !MainLineLuosaitaPayloadFactory.HasCapturedStageProgress((int)req.PreFightData.StageId))
            {
                string cardIds = req.PreFightData.CardIds is null
                    ? "<null>"
                    : string.Join(",", req.PreFightData.CardIds);
                session.log.Warn($"[STAGE-PROBE] PreFightStageTableMissing stageId={req.PreFightData.StageId} challengeCount={req.PreFightData.ChallengeCount} cardIds={cardIds}");
            }

            StageLevelControlTable? levelControl = ResolveStageLevelControl(
                req.PreFightData.StageId,
                (int)session.player.PlayerData.Level);

            PreFightResponse rsp = new()
            {
                Code = 0,
                FightData = new()
                {
                    Online = false,
                    FightId = (uint)Random.Shared.NextInt64(
                        Math.Clamp(req.PreFightData.StageId, 1u, (uint)int.MaxValue),
                        (long)int.MaxValue + 1),
                    OnlineMode = 0,
                    Seed = (uint)Random.Shared.NextInt64(0, uint.MaxValue),
                    StageId = req.PreFightData.StageId,
                    RebootId = stageTable?.RebootId ?? 0,
                    PassTimeLimit = stageTable?.PassTimeLimit ?? 0,
                    // Table-derived default. The mode hooks below replace it when the mode owns a
                    // different authority: Arcade towers force it on for blank-authored rows.
                    // The generic restart handler checks fight identity only, so do not re-gate
                    // this flag against the table.
                    Restartable = Convert.ToInt32(stageTable?.Restartable) != 0,
                    StarsMark = 0,
                    MonsterLevel = levelControl?.MonsterLevel ?? new(),
                    NormalEventIds = stageTable?.NormalEventId
                        ?.Where(eventId => eventId > 0)
                        .Distinct()
                        .Select(eventId => (dynamic)eventId)
                        .ToList() ?? []
                }
            };
            int normalReplayEventId = stageTable?.NormalEventIdOnPassed ?? 0;
            if (stageTable is not null
                && normalReplayEventId > 0
                && session.stage?.Stages.GetValueOrDefault(req.PreFightData.StageId)?.Passed == true
                && stageTable.NormalEventId?.Contains(normalReplayEventId) != true)
            {
                rsp.FightData.NormalEventIds.Add(normalReplayEventId);
            }

            // Arena Forge (AscNet policy): when armed for this Reform Balance stage, hydrate custom waves
            // and bypass Reform selection validation and schedule locks.
            bool isArenaForge = ArenaForgeModule.TryApplyPreFight(session, req.PreFightData, rsp.FightData, out ArenaForgeSpec? arenaForgeSpec);
            if (!isArenaForge)
            {
                // Central table-derived ordinary event-stage availability gate: a stage that maps
                // to an activity TimeId via the fuben/miniactivity tables must be inside its
                // authoritative schedule window before a session fight may be created. Module-gated
                // stages (transfinite, fashion, boss, arena, etc.) are absent from the ordinary
                // index and remain governed by their own PreFight gates below.
                if (ActivityScheduleService.StageTimeId((int)req.PreFightData.StageId) is int stageTimeId
                    && !ActivityScheduleService.IsOpen(stageTimeId, DateTimeOffset.UtcNow))
                {
                    rsp.Code = FashionStoryModule.StageLocked; // FubenManagerStageLocked
                    session.SendResponse(rsp, packet.Id);
                    return;
                }

                if (ReformModule.TryApplyPreFight(session, req.PreFightData, rsp.FightData, out int reformCode) && reformCode != 0)
                {
                    rsp.Code = reformCode;
                    session.SendResponse(rsp, packet.Id);
                    return;
                }
            }

            if (SimulateTrainModule.TryApplyPreFight(req.PreFightData, rsp.FightData, DateTimeOffset.UtcNow, out int simulateTrainCode)
                && simulateTrainCode != 0)
            {
                rsp.Code = simulateTrainCode;
                session.SendResponse(rsp, packet.Id);
                return;
            }

            if (TransfiniteModule.ApplyPreFight(session, req.PreFightData, out int transfiniteCode))
            {
                rsp.Code = transfiniteCode;
                session.SendResponse(rsp, packet.Id);
                return;
            }
            bool preserveRandomFashionRoll = TransfiniteModule.IsRetryPreFight(
                session,
                req.PreFightData.StageId);

            bool isFashionStage = FashionStoryModule.TryValidateStage(
                session, (int)req.PreFightData.StageId, out int fashionCode);
            if (isFashionStage)
            {
                bool isTrialStage = FashionStoryModule.IsTrialStage(session, (int)req.PreFightData.StageId);
                if (fashionCode != 0 || !isTrialStage)
                {
                    rsp.Code = fashionCode != 0 ? fashionCode : FashionStoryModule.StageLocked;
                    session.SendResponse(rsp, packet.Id);
                    return;
                }

                req.PreFightData.ChallengeCount = 1;
                req.PreFightData.CardIds = [];
            }
            if (AwarenessModule.ApplyPreFight(session, req.PreFightData, out int awarenessCode))
            {
                if (awarenessCode != 0)
                {
                    rsp.Code = awarenessCode;
                    session.SendResponse(rsp, packet.Id);
                    return;
                }
            }
            if (AssignModule.ApplyPreFight(session, req.PreFightData, out int assignCode))
            {
                if (assignCode != 0)
                {
                    rsp.Code = assignCode;
                    session.SendResponse(rsp, packet.Id);
                    return;
                }
            }


            if (BossInshotModule.ValidatePreFightRequest(session, req.PreFightData, out int bossInshotValidationCode)
                && bossInshotValidationCode != 0)
            {
                rsp.Code = bossInshotValidationCode;
                session.SendResponse(rsp, packet.Id);
                return;
            }

            RepeatChallengeModule.ApplyPreFight(session.player, rsp.FightData, req.PreFightData.ChallengeCount);
            int arenaHydratedChallengeId = 0;
            int arenaHydratedActivityNo = 0;
            if (req.PreFightData.SelectAreaId > 0
                && !ArenaModule.ApplyPreFight(session, req.PreFightData, rsp, out arenaHydratedChallengeId, out arenaHydratedActivityNo))
            {
                rsp.Code = 20044029;
                session.SendResponse(rsp, packet.Id);
                return;
            }


            rsp.FightData.RoleData.Add(new()
            {
                Id = (uint)session.player.PlayerData.Id,
                Camp = 1,
                Name = session.player.PlayerData.Name,
                IsRobot = false,
                CaptainIndex = req.PreFightData.CaptainPos > 0 ? req.PreFightData.CaptainPos - 1 : 0,
                FirstFightPos = req.PreFightData.FirstFightPos > 0 ? req.PreFightData.FirstFightPos - 1 : 0,
                EnterCgIndex = req.PreFightData.EnterCgIndex - 1,
                SettleCgIndex = req.PreFightData.SettleCgIndex - 1,
                NpcData = new()
            });

            IReadOnlyList<uint> cardIdsToDeploy = req.PreFightData.CardIds ?? [];
            List<int> requestedRobotIds = req.PreFightData.RobotIds?
                .Where(robotId => robotId > 0)
                .ToList() ?? [];
            List<int> robotIds;
            if (CurrentClientStudyTables.TryGetConfiguredRobotIds(req.PreFightData.StageId, out IReadOnlyList<int> configuredStudyRobotIds))
            {
                List<int> validRequestedRobotIds = requestedRobotIds
                    .Where(configuredStudyRobotIds.Contains)
                    .ToList();
                robotIds = validRequestedRobotIds.Count > 0
                    ? validRequestedRobotIds
                    : configuredStudyRobotIds.ToList();
            }
            else if (BossInshotModule.IsStage(req.PreFightData.StageId)
                || TransfiniteTowerModule.IsBattleStage(req.PreFightData.StageId)
                || CerberusGameModule.IsStage(req.PreFightData.StageId)
                || ReformModule.IsBalanceStage(req.PreFightData.StageId)
                || BountyChallengeModule.IsStage(req.PreFightData.StageId))
            {
                robotIds = requestedRobotIds;
            }
            else
            {
                robotIds = stageTable?.RobotId ?? requestedRobotIds;
            }


            Dictionary<int, RobotTable> robotRowsToDeploy = new();
            if (robotIds.Count > 0)
            {
                List<int> deployableRobotIds = new(robotIds.Count);
                foreach (int robotId in robotIds)
                {
                    RobotTable? robot = ResolveRobotTable(robotId, isCurrentStudyStage);
                    if (robot?.CharacterId is not > 0)
                        continue;

                    deployableRobotIds.Add(robotId);
                    robotRowsToDeploy.TryAdd(robotId, robot);
                }
                robotIds = deployableRobotIds;
            }

            if (robotIds.Count == 0 && !cardIdsToDeploy.Any(cardId => cardId > 0))
            {
                int currentTeamId = (int)session.player.PlayerData.CurrTeamId;
                if (session.player.TeamGroups.TryGetValue(currentTeamId, out TeamGroupDatum? teamGroup))
                {
                    cardIdsToDeploy = teamGroup.TeamData
                        .OrderBy(member => member.Key)
                        .Select(member => (uint)member.Value)
                        .ToList();
                }
            }

            Dictionary<int, dynamic> playerNpcData = rsp.FightData.RoleData
                .First(role => role.Id == session.player.PlayerData.Id)
                .NpcData;

            long currentUnixTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            List<CharacterData> deployedCharacters = new();
            for (int i = 0; i < cardIdsToDeploy.Count; i++)
            {
                uint cardId = cardIdsToDeploy[i];
                if (cardId == 0)
                    continue;
                CharacterData? characterData = session.character.Characters.FirstOrDefault(x => x.Id == cardId);
                bool isOwnedCharacter = characterData is not null;
                if (characterData is null)
                    continue;
                IEnumerable<EquipData> equips = session.character.Equips.Where(equip => equip.CharacterId == cardId).ToList();
                int weaponFashionId = session.character.WeaponFashions
                    .Find(fashion =>
                        (fashion.ExpireTime == 0 || fashion.ExpireTime > currentUnixTime)
                        && fashion.UseCharacterList.Contains((int)characterData.Id))
                    ?.Id ?? 0;
                if (isOwnedCharacter)
                    characterData = ApplyRandomFashion(session, characterData, preserveRandomFashionRoll, ref weaponFashionId);
                deployedCharacters.Add(characterData);


                PartnerData? partner = session.character.Partners.FirstOrDefault(x => x.CharacterId == characterData.Id);
                playerNpcData.Add(i, new
                {
                    Character = characterData,
                    Equips = equips,
                    WeaponFashionId = weaponFashionId,
                    Partner = partner,
                    IsRobot = false,
                    RobotId = 0,
                    IsNpc = false,
                    CharacterCareer = ResolveCharacterCareer((int)characterData.Id),
                    CharacterSkillPlus = BuildBattleSkillPlus(session, characterData),
                    FightEventsWithLevel = AwarenessModule.LeveledEvents(session.player, equips),
                    AwarenessSetPositions = AwarenessModule.SetPositions(session.player),
                    MagicIds = new Dictionary<int, int>()
                });
            }

            int deployedCharacterCount = playerNpcData.Count;
            if (robotIds.Count > 0
                && (stageTable is null || req.PreFightData.CardIds is null || deployedCharacterCount == 0
                    || deployedCharacterCount + robotIds.Count == 3
                    || TransfiniteTowerModule.IsBattleStage(req.PreFightData.StageId)
                    || CerberusGameModule.IsStage(req.PreFightData.StageId)
                    || ReformModule.IsBalanceStage(req.PreFightData.StageId)
                    || BountyChallengeModule.IsStage(req.PreFightData.StageId)))
            {
                int npcKey = 0;
                foreach (var robotId in robotIds)
                {
                    RobotTable? robot = robotRowsToDeploy.GetValueOrDefault(robotId);
                    if (robot is null)
                    {
                        session.log.Warn($"[STAGE-PROBE] PreFightRobotTableMissing stageId={req.PreFightData.StageId} robotId={robotId}");
                        continue;
                    }

                    if (CerberusGameModule.IsStage(req.PreFightData.StageId))
                    {
                        // RobotIds and CardIds are parallel positional arrays in XCerberusGameTeam.
                        var positionalRobots = req.PreFightData.RobotIds
                            ?? throw new InvalidOperationException("Validated Cerberus deployment has no robot slots.");
                        npcKey = positionalRobots.IndexOf(robotId);
                        if (playerNpcData.ContainsKey(npcKey))
                            throw new InvalidOperationException("Cerberus deployment overlaps an owned character.");
                    }
                    else if (BountyChallengeModule.IsStage(req.PreFightData.StageId)
                        && req.PreFightData.RobotIds is { Count: > 0 } bountyRobots)
                    {
                        int slot = bountyRobots.IndexOf(robotId);
                        if (slot >= 0 && !playerNpcData.ContainsKey(slot))
                            npcKey = slot;
                    }
                    while (playerNpcData.ContainsKey(npcKey))
                        npcKey++;

                    // Legacy Study stages deploy version-frozen 4.6 premise rows, so their enhance
                    // inputs come from the same frozen version instead of the live tables.
                    (CharacterData robotCharacterData, List<EquipData> equips) = isCurrentStudyStage
                        ? BuildRobotDeployment(robot, CurrentClientStudyTables.EnhanceSkills)
                        : BuildRobotDeployment(robot);
                    deployedCharacters.Add(robotCharacterData);
                    playerNpcData.Add(npcKey, new
                    {
                        Character = robotCharacterData,
                        Equips = equips,
                        WeaponFashionId = robot.WeaponFashion ?? 0,
                        Partner = BuildRobotPartner(robot),
                        IsRobot = true,
                        RobotId = robotId,
                        IsNpc = false,
                        CharacterCareer = ResolveCharacterCareer(robot.CharacterId),
                        FightEventsWithLevel = new List<object>(),
                        AwarenessSetPositions = new List<int>(),
                        CharacterSkillPlus = new Dictionary<int, int>(),
                        MagicIds = new Dictionary<int, int>()
                    });
                    npcKey++;
                }
            }
            foreach (dynamic npc in playerNpcData.Values)
            {
                Dictionary<int, int> magicIds = npc.MagicIds;
                foreach (var magic in BuildCharacterMagicIds(deployedCharacters, (CharacterData)npc.Character))
                    magicIds[magic.Key] = magic.Value;
            }
            foreach (int stageFightEventId in BuildStageFightEventIds(req.PreFightData.StageId))
            {
                if (!rsp.FightData.EventIds.Any(existing => Convert.ToInt32((object)existing) == stageFightEventId))
                    rsp.FightData.EventIds.Add((dynamic)stageFightEventId);
            }
            // xfuben/XFubenAgency.lua:1062 nils PreFightData.GeneralSkill for Stage.IsBanGeneralSkill stages.
            if (req.PreFightData.GeneralSkill > 0
                && Convert.ToInt32(stageTable?.IsBanGeneralSkill) == 0
                && !BountyChallengeModule.IsGeneralSkillClosed(session, req.PreFightData.StageId)
                && IsValidGeneralSkill(req.PreFightData.GeneralSkill, deployedCharacters))
            {
                rsp.FightData.EventIds.AddRange(GeneralSkillFightEventIds(req.PreFightData.GeneralSkill, deployedCharacters));
            }
            TowerModule.ApplyPreFight(session, req.PreFightData, rsp.FightData);
            TRPGModule.ApplyPreFight(session, stageTable, rsp.FightData);
            StrongholdModule.ApplyPreFight(session, req.PreFightData, rsp.FightData);


            bool isBossInshotFight = BossInshotModule.TryPreparePreFight(
                session,
                req.PreFightData,
                rsp,
                out int bossInshotCode,
                out PendingBossInshotFight? pendingBossInshotFight);
            if (isBossInshotFight)
            {
                if (bossInshotCode != 0)
                {
                    rsp.Code = bossInshotCode;
                    session.SendResponse(rsp, packet.Id);
                    return;
                }
            }

            if (BossModule.IsStage(req.PreFightData.StageId)
                && !BossModule.ApplyPreFight(session, req.PreFightData, rsp))
            {
                rsp.Code = 1;
                session.SendResponse(rsp, packet.Id);
                return;
            }

            if (BountyChallengeModule.TryPreparePreFight(session, req.PreFightData, rsp, out int bountyChallengeCode)
                && bountyChallengeCode != 0)
            {
                rsp.Code = bountyChallengeCode;
                session.SendResponse(rsp, packet.Id);
                return;
            }

            if (!TransfiniteModule.TryCommitPreFight(session, req.PreFightData.StageId, rsp.FightData, out int transfiniteCommitCode))
            {

                rsp.Code = transfiniteCommitCode;
                session.SendResponse(rsp, packet.Id);
                return;
            }
            if (!TransfiniteTowerModule.TryCommitPreFight(session, req.PreFightData, rsp.FightData, out int towerCommitCode))
            {
                rsp.Code = towerCommitCode;
                session.SendResponse(rsp, packet.Id);
                return;
            }

            if (isCourseStage)
                CourseModule.CancelPendingResult(session);
            // Retain the resolved deployment, including a server-selected default team.
            req.PreFightData.CardIds = cardIdsToDeploy.ToList();
            rsp.FightData.FightId = CerberusGameModule.RecordFightStarted(session, req, rsp.FightData.FightId);
            FightBinding fightBinding = arenaForgeSpec is not null
                ? new FightBinding.ArenaForge(arenaForgeSpec)
                : pendingBossInshotFight is not null
                    ? new FightBinding.BossInshot(pendingBossInshotFight)
                    : FightBinding.Standard.Instance;
            session.BeginFight(
                new Fight(req, rsp.FightData.FightId, arenaChallengeId: arenaHydratedChallengeId, arenaActivityNo: arenaHydratedActivityNo),
                fightBinding);
            session.SendResponse(rsp, packet.Id);
        }

        /// <summary>
        /// XRobot:InitPartner: the CUB a premade robot carries, from Robot.RobotPartnerId. Id is the
        /// RobotPartner row id, the main skill is the group's skill for the robot character's element
        /// (XPartnerMainSkillGroup:GetSkillIdByElement), and every authored passive is worn.
        /// </summary>
        internal static PartnerData? BuildRobotPartner(RobotTable robot)
        {
            int robotPartnerId = Convert.ToInt32(robot.RobotPartnerId);
            if (robotPartnerId <= 0)
                return null;

            RobotPartnerTable config = TableReaderV2.Parse<RobotPartnerTable>().First(row => row.Id == robotPartnerId);
            PartnerMainSkillGroupTable mainGroup = TableReaderV2.Parse<PartnerMainSkillGroupTable>()
                .First(row => row.Id == config.MainSkillGroup);
            int element = TableReaderV2.Parse<CharacterTable>().First(row => row.Id == robot.CharacterId).Element;
            int elementIndex = mainGroup.Element.IndexOf(element);
            int mainSkillId = mainGroup.SkillId.ElementAtOrDefault(elementIndex < 0 ? 0 : elementIndex);

            List<PartnerSkillData> skills = [new() { Id = mainSkillId, Level = config.MainSkillLevel, IsWear = true, Type = 1 }];
            List<int> passiveLevels = config.PassiveSkillLevel ?? [];
            for (int i = 0; i < (config.PassiveSkillId?.Count ?? 0); i++)
            {
                if (config.PassiveSkillId![i] > 0)
                    skills.Add(new() { Id = config.PassiveSkillId[i], Level = Math.Max(passiveLevels.ElementAtOrDefault(i), 1), IsWear = true, Type = 2 });
            }

            return new PartnerData
            {
                Id = robotPartnerId,
                TemplateId = config.PartnerId,
                CharacterId = robot.CharacterId,
                Level = config.Level,
                BreakThrough = config.BreakThrough,
                Quality = config.Quality,
                StarSchedule = config.StarSchedule,
                SkillList = skills,
                UnlockSkillGroup = [mainSkillId]
            };
        }

        internal static (CharacterData Character, List<EquipData> Equips) BuildRobotDeployment(RobotTable robot)
            => BuildRobotDeployment(robot, EnhanceSkillSource.Live);

        /// <param name="enhanceSkills">
        /// Enhance-skill inputs of the robot row's own client version. Premade rows served from a
        /// version-frozen catalog must be deployed with that version's inputs, never the live ones.
        /// </param>
        internal static (CharacterData Character, List<EquipData> Equips) BuildRobotDeployment(RobotTable robot, EnhanceSkillSource enhanceSkills)
        {
            CharacterSkillTable? characterSkill = TableReaderV2.Parse<CharacterSkillTable>().Find(x => x.CharacterId == robot.CharacterId);
            // XRobot:GenarateRobotSkillList deploys only the group's first skill; the other entries of a
            // switch group (e.g. Leia 143321/143328) are alternates the player swaps in, never both at once.
            // XRobot:GenarateRobotSkillList deploys only the group's first skill; the other entries of a
            // switch group (e.g. Leia 143321/143328) are alternates the player swaps in, never both at once.
            IEnumerable<int> skills = characterSkill?.SkillGroupId
                .Select(x => TableReaderV2.Parse<CharacterSkillGroupTable>().Find(y => y.Id == x)?.SkillId.FirstOrDefault() ?? 0)
                .Where(id => id > 0) ?? new List<int>();
            HashSet<int> removedSkillIds = robot.RemoveSkillId?.ToHashSet() ?? [];
            CharacterTable? character = TableReaderV2.Parse<CharacterTable>().Find(row => row.Id == robot.CharacterId);
            uint fashionId = (uint)(robot.FashionId > 0 ? robot.FashionId : character?.DefaultNpcFashtionId ?? 0);
            List<EquipData> equips =
            [
                new()
                {
                    TemplateId = (uint)Convert.ToInt32(robot.WeaponId),
                    Level = Convert.ToInt32(robot.WeaponLevel),
                    Breakthrough = Convert.ToInt32(robot.WeaponBeakThrough),
                    ResonanceInfo = BuildRobotResonance(Convert.ToString(robot.WeaponResonance), Convert.ToString(robot.WeaponResonanceType), robot.CharacterId)
                }
            ];
            int waferCount = Math.Min(
                robot.WaferId?.Count ?? 0,
                Math.Min(robot.WaferLevel?.Count ?? 0, robot.WaferBreakThrough?.Count ?? 0));
            for (int i = 0; i < waferCount; i++)
            {
                EquipData equip = new()
                {
                    TemplateId = (uint)Convert.ToInt32(robot.WaferId?.ElementAtOrDefault(i) ?? 0),
                    Level = Convert.ToInt32(robot.WaferLevel?.ElementAtOrDefault(i) ?? 0),
                    Breakthrough = Convert.ToInt32(robot.WaferBreakThrough?.ElementAtOrDefault(i) ?? 0),
                    ResonanceInfo = BuildRobotResonance(
                        Convert.ToString(robot.WaferResonance?.ElementAtOrDefault(i)),
                        Convert.ToString(robot.WaferResonanceType?.ElementAtOrDefault(i)),
                        robot.CharacterId)
                };
                int awakeCount = Convert.ToInt32(robot.WaferAwakeCount?.ElementAtOrDefault(i) ?? 0);
                for (int slot = 1; slot <= awakeCount; slot++)
                    equip.AwakeSlotList.Add(slot);
                equips.Add(equip);
            }
            CharacterData data = new()
            {
                Id = (uint)Convert.ToInt32(robot.CharacterId),
                Level = Convert.ToInt32(robot.CharacterLevel),
                Quality = Convert.ToInt32(robot.CharacterQuality),
                InitQuality = Convert.ToInt32(robot.CharacterQuality),
                Star = Convert.ToInt32(robot.CharacterStar),
                Grade = Convert.ToInt32(robot.CharacterGrade),
                SkillList = skills.Where(id => !removedSkillIds.Contains(id))
                    .Select(id => new CharacterSkill
                    {
                        Id = (uint)id,
                        Level = Math.Min(Convert.ToInt32(robot.SkillLevel), TableReaderV2.Parse<CharacterSkillLevelEffectTable>()
                            .Where(row => row.SkillId == id).Select(row => row.Level).DefaultIfEmpty(1).Max())
                    }).ToList(),
                EnhanceSkillList = BuildRobotEnhanceSkills(robot, enhanceSkills),
                FashionId = fashionId,
                TrustLv = 1,
                Ability = robot.ShowAbility ?? 0,
                LiberateLv = robot.LiberateLv ?? 0,
                CharacterHeadInfo = new() { HeadFashionId = fashionId }
            };
            return (data, equips);
        }

        /// <summary>One active skill per owned enhance group; a removed skill or an absent level yields none.</summary>
        internal static List<CharacterSkill> BuildRobotEnhanceSkills(RobotTable robot, EnhanceSkillSource enhanceSkills)
        {
            List<CharacterSkill> enhanceSkillList = [];
            if (robot.EnhanceSkillLevel <= 0)
                return enhanceSkillList;

            HashSet<int> removedSkillIds = robot.RemoveSkillId?.ToHashSet() ?? [];
            foreach (int groupId in enhanceSkills.GroupIds(robot.CharacterId).Where(id => id > 0).Distinct())
            {
                // The client's XEnhanceSkillGroup activates the group's first configured skill.
                int skillId = enhanceSkills.SkillIds(groupId).FirstOrDefault(id => id > 0);
                if (skillId <= 0 || removedSkillIds.Contains(skillId))
                    continue;

                int maxLevel = Character.EnhanceSkillMaxLevel(skillId);
                enhanceSkillList.Add(new CharacterSkill
                {
                    Id = (uint)skillId,
                    Level = Math.Clamp(robot.EnhanceSkillLevel, 1, Math.Max(1, maxLevel))
                });
            }
            return enhanceSkillList;
        }

        private static List<ResonanceInfo> BuildRobotResonance(string? templates, string? types, int characterId)
        {
            List<ResonanceInfo> result = [];
            if (string.IsNullOrEmpty(templates) || string.IsNullOrEmpty(types))
                return result;
            string[] templateIds = templates.Split('|');
            string[] resonanceTypes = types.Split('|');
            for (int i = 0; i < templateIds.Length; i++)
            {
                if (i >= resonanceTypes.Length
                    || !int.TryParse(templateIds[i], out int templateId) || templateId <= 0
                    || !int.TryParse(resonanceTypes[i], out int type) || type <= 0)
                    break;
                result.Add(new ResonanceInfo
                {
                    Slot = i + 1,
                    Type = (EquipResonanceType)type,
                    CharacterId = characterId,
                    TemplateId = templateId
                });
            }
            return result;
        }
        private static int ResolveCharacterCareer(int characterId) =>
            TableReaderV2.Parse<CharacterTable>()
                .FirstOrDefault(row => row.Id == characterId)?.Career ?? 0;

        // XCharacterAgency.GetSkillPlus: every Assign chapter with an occupant adds +1 to the owned
        // character's matching-type skills. Trial robots send {} (retail captures).
        internal static Dictionary<int, int> BuildCharacterSkillPlus(Session session, CharacterData character) =>
            AscNet.GameServer.Game.CharacterPower.GetAssignmentLevels(session, character);

        internal static Dictionary<int, int> BuildCharacterSkillPlus(Player player, CharacterData character) =>
            AscNet.GameServer.Game.CharacterPower.GetAssignmentLevels(player, character);

        // What battle gets: Border Pact levels, lowered where base + gear bonuses + Border Pact would pass the skill's
        // ceiling (35 or its last effect row). Caps for editing use the raw BuildCharacterSkillPlus.
        internal static Dictionary<int, int> BuildBattleSkillPlus(Session session, CharacterData character) =>
            AscNet.Common.Database.Character.ClampSkillPlus(session.character.Equips, character, BuildCharacterSkillPlus(session, character));

        // Server-side MagicIds retail sends beside observation effects: the persisted liberation-ball
        // MagicList (Config HigherLiberateLvMagicId 199954|199956|199955), every capture matches it.
        internal static Dictionary<int, int> BuildCharacterMagicIds(IEnumerable<CharacterData> team, CharacterData character)
        {
            List<CharacterData> teamList = team as List<CharacterData> ?? team.ToList();
            Dictionary<int, int> magicIds = BuildObservationMagicIds(teamList, character);
            foreach ((int magicId, int level) in BuildElementTransformMagicIds(teamList, character))
                magicIds[magicId] = Math.Max(magicIds.GetValueOrDefault(magicId), level);
            foreach (CharacterSkill magic in character.MagicList)
                magicIds[(int)magic.Id] = magic.Level;
            return magicIds;
        }

        // Mirrors XTeam:GetElementActiveTransform (Share/Character/CharacterElementTransform.tab):
        // when TriggerCharacterId is deployed with exactly DifferentElementCount off-element teammates
        // matching SourceElementIds & SourceCareerIds (and only one rule matches the team), those
        // teammates receive BuffIds as level-1 fight magics (e.g. Chaos converting Kamui: Aeternion to Nihil).
        internal static Dictionary<int, int> BuildElementTransformMagicIds(
            IReadOnlyList<CharacterData> team,
            CharacterData member)
        {
            List<CharacterElementTransformTable> configs = TableReaderV2.Parse<CharacterElementTransformTable>();
            if (configs.Count == 0 || team.Count < 2)
                return [];

            List<CharacterTable> characters = TableReaderV2.Parse<CharacterTable>();
            CharacterElementTransformTable? activeConfig = null;
            HashSet<uint>? activeTargets = null;

            foreach (CharacterElementTransformTable config in configs)
            {
                if (config.TriggerCharacterId <= 0 || config.TransformElementId <= 0 || config.DifferentElementCount <= 0)
                    continue;

                CharacterTable? trigger = null;
                foreach (CharacterData candidate in team)
                {
                    if (candidate.Id == (uint)config.TriggerCharacterId)
                    {
                        trigger = characters.Find(row => row.Id == candidate.Id);
                        break;
                    }
                }
                if (trigger is null || trigger.Element <= 0)
                    continue;

                List<CharacterTable> targets = [];
                foreach (CharacterData candidate in team)
                {
                    if (candidate.Id == (uint)trigger.Id)
                        continue;
                    CharacterTable? row = characters.Find(entry => entry.Id == candidate.Id);
                    if (row is not null && row.Element != trigger.Element)
                        targets.Add(row);
                }
                if (targets.Count != config.DifferentElementCount)
                    continue;

                if (targets.Any(row => !config.SourceElementIds.Contains(row.Element)
                        || !config.SourceCareerIds.Contains(row.Career)))
                    continue;

                if (activeConfig is not null)
                    return []; // At most one element-transform rule may match a team.

                activeConfig = config;
                activeTargets = targets.Select(row => (uint)row.Id).ToHashSet();
            }

            if (activeConfig is null || activeTargets is null || !activeTargets.Contains(member.Id))
                return [];

            Dictionary<int, int> magicIds = new();
            foreach (int buffId in activeConfig.BuffIds)
            {
                if (buffId > 0)
                    magicIds[buffId] = 1;
            }
            return magicIds;
        }

        internal static Dictionary<int, int> BuildObservationMagicIds(
            IEnumerable<CharacterData> team,
            CharacterData observer)
        {
            const int observation = 7, physical = 1;
            List<CharacterTable> characters = TableReaderV2.Parse<CharacterTable>();
            if (characters.Find(row => row.Id == observer.Id)?.Career != observation)
                return [];

            List<CharacterObsTransformTable> transforms = TableReaderV2.Parse<CharacterObsTransformTable>();
            int observerCount = 0, physicalCount = 0, configuredCareerCount = 0, matchedCount = 0;
            int activeCareer = 0, activeElement = 0;
            bool observerDeployed = false;
            foreach (CharacterData member in team)
            {
                CharacterTable? character = characters.Find(row => row.Id == member.Id);
                if (character is null)
                    continue;
                if (character.Career == observation)
                {
                    observerCount++;
                    observerDeployed |= member.Id == observer.Id;
                    continue;
                }
                if (character.Element == physical)
                    physicalCount++;
                if (transforms.Any(row => row.SourceCareer == character.Career))
                    configuredCareerCount++;
                CharacterObsTransformTable? match = transforms.Find(row =>
                    row.SourceCareer == character.Career && row.SourceElement == character.Element);
                if (character.Element != physical && match is { TransformCareer: > 0 })
                {
                    matchedCount++;
                    activeCareer = match.TransformCareer;
                    activeElement = character.Element;
                }
            }

            if (!observerDeployed || observerCount != 1 || physicalCount > 1
                || configuredCareerCount >= 2 || matchedCount != 1)
                return [];

            Dictionary<int, int> magicIds = new();
            List<CharacterObsTriggerMagicTable> configs = TableReaderV2.Parse<CharacterObsTriggerMagicTable>();
            foreach (CharacterSkill skill in observer.SkillList)
            {
                foreach (CharacterObsTriggerMagicTable config in configs)
                {
                    if (config.SkillId != skill.Id)
                        continue;
                    int index = -1;
                    for (int i = 0; i < config.Level.Count; i++)
                    {
                        if (config.ObservationCareer.ElementAtOrDefault(i) == activeCareer
                            && config.ObservationElement.ElementAtOrDefault(i) == activeElement
                            && config.Level[i] <= skill.Level
                            && !string.IsNullOrWhiteSpace(config.MagicList.ElementAtOrDefault(i))
                            && (index < 0 || config.Level[i] > config.Level[index]))
                            index = i;
                    }
                    if (index < 0)
                        continue;
                    foreach (string id in config.MagicList[index].Split('|', StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (int.TryParse(id, out int magicId) && magicId > 0)
                            magicIds[magicId] = Math.Max(magicIds.GetValueOrDefault(magicId), skill.Level);
                    }
                }
            }
            return magicIds;
        }

        private static CharacterData ApplyRandomFashion(
            Session session,
            CharacterData character,
            bool preserve,
            ref int weaponFashionId)
        {
            if (!character.RandomFashion)
            {
                session.RandomFashionRolls.Remove(character.Id);
                return character;
            }

            if (preserve
                && session.RandomFashionRolls.TryGetValue(character.Id, out var preserved))
            {
                weaponFashionId = preserved.WeaponFashionId;
                return CloneCharacterWithFashion(character, preserved.FashionId);
            }

            HashSet<int> characterFashionIds = TableReaderV2.Parse<FashionTable>()
                .Where(row => row.CharacterId == character.Id)
                .Select(row => row.Id)
                .ToHashSet();
            List<FashionList> pool = session.character.Fashions
                .Where(fashion => !fashion.IsLock
                    && fashion.IsRandom
                    && fashion.Id > 0
                    && fashion.Id <= int.MaxValue
                    && characterFashionIds.Contains((int)fashion.Id))
                .ToList();
            session.RandomFashionRolls.TryGetValue(character.Id, out var previous);
            uint excludedFashionId = previous.FashionId != 0
                ? previous.FashionId
                : character.FashionId;
            List<FashionList> candidates = pool
                .Where(fashion => fashion.Id != excludedFashionId)
                .ToList();
            if (candidates.Count == 0)
            {
                if (previous.FashionId != 0
                    && pool.Any(fashion => fashion.Id == previous.FashionId))
                {
                    weaponFashionId = previous.WeaponFashionId;
                    return CloneCharacterWithFashion(character, previous.FashionId);
                }

                session.RandomFashionRolls.Remove(character.Id);
                return character;
            }

            FashionList selected = candidates[Random.Shared.Next(candidates.Count)];
            int selectedWeaponFashionId = selected.WeaponFashionId is >= 0 and <= int.MaxValue
                ? (int)selected.WeaponFashionId
                : weaponFashionId;
            if (selectedWeaponFashionId != 0
                && !session.character.WeaponFashions.Any(fashion =>
                    fashion.Id == selectedWeaponFashionId
                    && (fashion.ExpireTime == 0
                        || fashion.ExpireTime > DateTimeOffset.UtcNow.ToUnixTimeSeconds())))
            {
                selectedWeaponFashionId = weaponFashionId;
            }

            uint selectedFashionId = checked((uint)selected.Id);
            session.RandomFashionRolls[character.Id] = (selectedFashionId, selectedWeaponFashionId);
            weaponFashionId = selectedWeaponFashionId;
            return CloneCharacterWithFashion(character, selectedFashionId);
        }

        private static CharacterData CloneCharacterWithFashion(CharacterData source, uint fashionId) => new()
        {
            Id = source.Id,
            Level = source.Level,
            Exp = source.Exp,
            Quality = source.Quality,
            InitQuality = source.InitQuality,
            Star = source.Star,
            Grade = source.Grade,
            SkillList = source.SkillList,
            EnhanceSkillList = source.EnhanceSkillList,
            MagicList = source.MagicList,
            FashionId = fashionId,
            CreateTime = source.CreateTime,
            TrustLv = source.TrustLv,
            TrustExp = source.TrustExp,
            Ability = source.Ability,
            LiberateLv = source.LiberateLv,
            CharacterHeadInfo = source.CharacterHeadInfo,
            LiberateAureoleId = source.LiberateAureoleId,
            NewFlag = source.NewFlag,
            RandomFashion = source.RandomFashion,
            CollectState = source.CollectState,
            IsEnhanceSkillNotice = source.IsEnhanceSkillNotice,
            CharacterType = source.CharacterType
        };

        [RequestPacketHandler("FightRebootRequest")]
        public static void HandleFightRebootRequestHandler(Session session, Packet.Request packet)
        {
            FightRebootRequest req = packet.Deserialize<FightRebootRequest>();
            if (TheatreModule.TryReboot(session, req, out FightRebootResponse theatreResponse)
                || Theatre3Module.TryReboot(session, req, out theatreResponse)
                || BiancaTheatreModule.TryReboot(session, req, out theatreResponse)
                || Theatre4Module.TryReboot(session, req, out theatreResponse, packet.Id))
            {
                session.SendResponse(theatreResponse, packet.Id);
                return;
            }
            session.SendResponse(new FightRebootResponse
            {
                Code = session.fight is not null && session.fight.FightId == unchecked((uint)req.FightId)
                    ? 0 : 20003040
            }, packet.Id);
        }

        [RequestPacketHandler("FightRestartRequest")]
        public static void HandleFightRestartRequestHandler(Session session, Packet.Request packet)
        {
            FightRestartRequest req = packet.Deserialize<FightRestartRequest>();
            if (TheatreModule.TryRestart(session, req, out FightRestartResponse theatreResponse, packet.Id)
                || Theatre3Module.TryRestart(session, req, out theatreResponse, packet.Id)
                || BiancaTheatreModule.TryRestart(session, req, out theatreResponse)
                || Theatre4Module.TryRestart(session, req, out theatreResponse, packet.Id))
            {
                session.SendResponse(theatreResponse, packet.Id);
                return;
            }
            if (session.fight is null || session.fight.FightId != unchecked((uint)req.FightId))
            {
                session.SendResponse(new FightRestartResponse { Code = FightAuthorizationError }, packet.Id);
                return;
            }

            session.SendResponse(new FightRestartResponse
            {
                Code = 0,
                Seed = (int)Random.Shared.NextInt64(int.MinValue, (long)int.MaxValue + 1)
            }, packet.Id);
        }

        [RequestPacketHandler("EnterStoryRequest")]
        public static void HandleEnterStoryRequestHandler(Session session, Packet.Request packet)
        {
            EnterStoryRequest req = packet.Deserialize<EnterStoryRequest>();
            EnterStoryResponse response = new();

            if (CerberusGameModule.TryEnterStory(session, req, out EnterStoryResponse cerberusResponse))
            {
                session.SendResponse(cerberusResponse, packet.Id);
                return;
            }
            if (TowerModule.TryEnterStory(session, req, out EnterStoryResponse towerResponse))
            {
                session.SendResponse(towerResponse, packet.Id);
                return;
            }

            StageTable? stageTable = TableReaderV2.Parse<StageTable>().FirstOrDefault(stage => stage.StageId == req.StageId);
            if (req.StageId <= 0 || stageTable is null)
            {
                response.Code = FashionStoryModule.StageNotFound;
                session.SendResponse(response, packet.Id);
                return;
            }

            bool isFashionStage = FashionStoryModule.TryValidateStage(session, req.StageId, out int validationCode);
            if (isFashionStage
                && (validationCode != 0 || FashionStoryModule.IsTrialStage(session, req.StageId)))
            {
                response.Code = validationCode != 0 ? validationCode : FashionStoryModule.StageLocked;
                session.SendResponse(response, packet.Id);
                return;
            }

            // MainLine2 routes by detail type; other story UIs use STORY = 2 / STORYEGG = 3.
            MainLine2StageTable? mainLineStage = TableReaderV2.Parse<MainLine2StageTable>()
                .FirstOrDefault(stage => stage.Id == req.StageId);
            bool isStoryStage = mainLineStage is not null
                ? mainLineStage.StageDetailType is 1 or 2
                : stageTable.StageType is 2 or 3;
            if (!isStoryStage)
            {
                response.Code = FashionStoryModule.StageNotFound;
                session.SendResponse(response, packet.Id);
                return;
            }

            if (!session.stage.Stages.TryGetValue(req.StageId, out StageDatum? stageData) || !stageData.Passed)
            {
                stageData = new StageDatum
                {
                    StageId = req.StageId,
                    Passed = true,
                    CreateTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    BestCardIds = [],
                    LastCardIds = []
                };
                session.stage.AddStage(stageData);
                session.stage.Save();
                TaskModule.RecordStageClear(session, req.StageId, 1, 0, true);
            }

            session.SendPush(new NotifyStageData { StageList = [stageData] });
            SendMainLineLuosaitaSectionInfoIfCaptured(session, req.StageId);
            session.SendResponse(response, packet.Id);
        }

        [RequestPacketHandler("TeamSetTeamRequest")]
        public static void HandleTeamSetTeamRequestHandler(Session session, Packet.Request packet)
        {
            TeamSetTeamRequestWire? req = packet.Deserialize<TeamSetTeamRequestWire>();
            if (req?.TeamData is not { } teamData)
            {
                session.SendResponse(new TeamSetTeamResponse { Code = 1 }, packet.Id);
                return;
            }

            session.player.TeamGroups ??= new();
            int teamId = teamData.TeamId > 0 ? teamData.TeamId : (int)session.player.PlayerData.CurrTeamId;
            long teamType = teamData.TeamType > 0
                ? teamData.TeamType
                : (session.player.TeamGroups.TryGetValue(teamId, out TeamGroupDatum? existing) && existing.TeamType > 0
                    ? existing.TeamType
                    : 1);

            int selectedGeneralSkill = teamData.SelectedGeneralSkill > 0
                && CharacterGeneralSkillRowsById.Value.ContainsKey(teamData.SelectedGeneralSkill)
                ? teamData.SelectedGeneralSkill
                : 0;

            session.player.TeamGroups[teamId] = new()
            {
                CaptainPos = teamData.CaptainPos,
                FirstFightPos = teamData.FirstFightPos,
                TeamId = teamId,
                TeamType = teamType,
                TeamName = teamData.TeamName,
                TeamData = teamData.TeamData ?? new(),
                SelectedGeneralSkill = selectedGeneralSkill,
                EnterCgIndex = Math.Max(0, teamData.EnterCgIndex),
                SettleCgIndex = Math.Max(0, teamData.SettleCgIndex)
            };
            session.player.Save();

            session.SendResponse(new TeamSetTeamResponse(), packet.Id);
        }

        [RequestPacketHandler("TeamPrefabSetTeamRequest")]
        public static void TeamPrefabSetTeamRequestHandler(Session session, Packet.Request packet)
        {
            TeamPrefabSetTeamRequest? request = packet.Deserialize<TeamPrefabSetTeamRequest>();
            if (!TryNormalizeTeamPrefab(
                    session,
                    request?.TeamPrefabData,
                    out TeamPrefabData teamPrefab,
                    out TeamPrefabValidationFailure failure))
            {
                string detail = IsPartnerSkillValidationFailure(failure)
                    ? DescribePartnerSkillData(session, request?.TeamPrefabData)
                    : string.Empty;
                session.log.Warn(
                    $"TeamPrefabSetTeam rejected TeamId={request?.TeamPrefabData?.TeamId}: {failure}{detail}");
                SendInvalidTeamPrefabResponse(session, packet.Id);
                return;
            }

            session.player.NormalizeTeamPrefabs();
            List<TeamPrefabData> teamPrefabs = session.player.TeamPrefabs;
            int existingIndex = teamPrefabs.FindIndex(value => value.TeamId == teamPrefab.TeamId);
            if (existingIndex < 0 && teamPrefabs.Count >= TeamPrefabLimit)
            {
                SendInvalidTeamPrefabResponse(session, packet.Id);
                return;
            }

            if (existingIndex < 0)
                teamPrefabs.Add(teamPrefab);
            else
                teamPrefabs[existingIndex] = teamPrefab;

            session.player.TeamPrefabs = teamPrefabs;
            session.player.Save();
            session.SendResponse(new TeamPrefabSetTeamResponse(), packet.Id);
        }

        [RequestPacketHandler("TeamPrefabDelRequest")]
        public static void TeamPrefabDelRequestHandler(Session session, Packet.Request packet)
        {
            TeamPrefabDelRequest? request = packet.Deserialize<TeamPrefabDelRequest>();
            session.player.NormalizeTeamPrefabs();
            int index = request is null
                ? -1
                : session.player.TeamPrefabs.FindIndex(team => team.TeamId == request.TeamId);
            if (index < 0)
            {
                session.SendResponse(new TeamPrefabDelResponse { Code = TeamManagerSetTeamParaError }, packet.Id);
                return;
            }

            session.player.TeamPrefabs.RemoveAt(index);
            session.player.Save();
            session.SendResponse(new TeamPrefabDelResponse(), packet.Id);
        }

        [RequestPacketHandler("TeamPrefabMoveForwardRequest")]
        public static void TeamPrefabMoveForwardRequestHandler(Session session, Packet.Request packet)
        {
            TeamPrefabMoveForwardRequest? request = packet.Deserialize<TeamPrefabMoveForwardRequest>();
            session.player.NormalizeTeamPrefabs();
            int index = request is null
                ? -1
                : session.player.TeamPrefabs.FindIndex(team => team.TeamId == request.TeamId);
            if (index < 0)
            {
                session.SendResponse(new TeamPrefabMoveForwardResponse { Code = TeamManagerSetTeamParaError }, packet.Id);
                return;
            }

            if (index > 0)
                (session.player.TeamPrefabs[index - 1], session.player.TeamPrefabs[index]) =
                    (session.player.TeamPrefabs[index], session.player.TeamPrefabs[index - 1]);
            session.player.Save();
            session.SendResponse(new TeamPrefabMoveForwardResponse(), packet.Id);
        }

        [RequestPacketHandler("TeamPrefabSetTagsRequest")]
        public static void TeamPrefabSetTagsRequestHandler(Session session, Packet.Request packet)
        {
            TeamPrefabSetTagsRequest? request = packet.Deserialize<TeamPrefabSetTagsRequest>();
            session.player.NormalizeTeamPrefabs();
            int index = request is null
                ? -1
                : session.player.TeamPrefabs.FindIndex(team => team.TeamId == request.TeamId);
            if (index < 0)
            {
                session.SendResponse(new TeamPrefabSetTagsResponse { Code = TeamManagerSetTeamParaError }, packet.Id);
                return;
            }

            TeamPrefabData source = session.player.TeamPrefabs[index];
            TeamPrefabData candidate = new()
            {
                TeamType = source.TeamType,
                TeamId = source.TeamId,
                CaptainPos = source.CaptainPos,
                FirstFightPos = source.FirstFightPos,
                EnterCgIndex = source.EnterCgIndex,
                SettleCgIndex = source.SettleCgIndex,
                TeamData = source.TeamData,
                TeamName = source.TeamName,
                SelectedGeneralSkill = source.SelectedGeneralSkill,
                PartnerData = source.PartnerData,
                EquipData = source.EquipData,
                TagsSet = request!.Tags ?? [],
                SwitchSkills = source.SwitchSkills
            };
            if (!TryNormalizeTeamPrefab(session, candidate, out TeamPrefabData normalized, out _))
            {
                session.SendResponse(new TeamPrefabSetTagsResponse { Code = TeamManagerSetTeamParaError }, packet.Id);
                return;
            }

            session.player.TeamPrefabs[index] = normalized;
            session.player.Save();
            session.SendResponse(new TeamPrefabSetTagsResponse(), packet.Id);
        }

        [RequestPacketHandler("TeamPrefabUpdateEquipRequest")]
        public static void TeamPrefabUpdateEquipRequestHandler(Session session, Packet.Request packet)
        {
            TeamPrefabUpdateEquipRequest? request = packet.Deserialize<TeamPrefabUpdateEquipRequest>();
            session.player.NormalizeTeamPrefabs();
            int index = request is null
                ? -1
                : session.player.TeamPrefabs.FindIndex(team => team.TeamId == request.TeamId);
            if (index < 0 || request!.TeamPrefabEquipData is null)
            {
                session.SendResponse(new TeamPrefabUpdateEquipResponse { Code = TeamManagerSetTeamParaError }, packet.Id);
                return;
            }

            TeamPrefabData source = session.player.TeamPrefabs[index];
            if (!source.TeamData.ContainsKey(request.TeamPos))
            {
                session.SendResponse(new TeamPrefabUpdateEquipResponse { Code = TeamManagerSetTeamParaError }, packet.Id);
                return;
            }

            Dictionary<int, TeamPrefabEquipData?> equipData = source.EquipData
                .ToDictionary(pair => pair.Key, pair => pair.Value);
            equipData[request.TeamPos] = request.TeamPrefabEquipData;
            TeamPrefabData candidate = new()
            {
                TeamType = source.TeamType,
                TeamId = source.TeamId,
                CaptainPos = source.CaptainPos,
                FirstFightPos = source.FirstFightPos,
                EnterCgIndex = source.EnterCgIndex,
                SettleCgIndex = source.SettleCgIndex,
                TeamData = source.TeamData,
                TeamName = source.TeamName,
                SelectedGeneralSkill = source.SelectedGeneralSkill,
                PartnerData = source.PartnerData,
                EquipData = equipData,
                TagsSet = source.TagsSet,
                SwitchSkills = source.SwitchSkills
            };
            if (!TryNormalizeTeamPrefab(session, candidate, out TeamPrefabData normalized, out _))
            {
                session.SendResponse(new TeamPrefabUpdateEquipResponse { Code = TeamManagerSetTeamParaError }, packet.Id);
                return;
            }

            session.player.TeamPrefabs[index] = normalized;
            session.player.Save();
            session.SendResponse(new TeamPrefabUpdateEquipResponse(), packet.Id);
        }

        [RequestPacketHandler("TeamPrefabSetPartnerRequest")]
        public static void TeamPrefabSetPartnerRequestHandler(Session session, Packet.Request packet)
        {
            TeamPrefabSetPartnerRequest? request = packet.Deserialize<TeamPrefabSetPartnerRequest>();
            session.player.NormalizeTeamPrefabs();
            List<TeamPrefabData> teamPrefabs = session.player.TeamPrefabs;
            int teamPrefabIndex = request is null
                ? -1
                : teamPrefabs.FindIndex(value => value.TeamId == request.TeamId);
            if (request is null
                || teamPrefabIndex < 0
                || !teamPrefabs[teamPrefabIndex].TeamData.TryGetValue(
                    request.TeamPos,
                    out int characterId)
                || characterId <= 0)
            {
                SendInvalidTeamPrefabPartnerResponse(session, packet.Id);
                return;
            }

            TeamPrefabData source = teamPrefabs[teamPrefabIndex];
            Dictionary<int, TeamPrefabPartnerData?> partnerData = source.PartnerData?
                .ToDictionary(pair => pair.Key, pair => pair.Value)
                ?? [];
            partnerData[request.TeamPos] = request.TeamPrefabPartnerData;
            TeamPrefabData candidate = new()
            {
                TeamType = source.TeamType,
                TeamId = source.TeamId,
                CaptainPos = source.CaptainPos,
                FirstFightPos = source.FirstFightPos,
                EnterCgIndex = source.EnterCgIndex,
                SettleCgIndex = source.SettleCgIndex,
                TeamData = source.TeamData,
                TeamName = source.TeamName,
                SelectedGeneralSkill = source.SelectedGeneralSkill,
                PartnerData = partnerData,
                EquipData = source.EquipData,
                TagsSet = source.TagsSet,
                SwitchSkills = source.SwitchSkills
            };
            if (!TryNormalizeTeamPrefab(
                    session,
                    candidate,
                    out TeamPrefabData normalized,
                    out TeamPrefabValidationFailure failure))
            {
                string detail = IsPartnerSkillValidationFailure(failure)
                    ? DescribePartnerSkillData(session, candidate)
                    : string.Empty;
                session.log.Warn(
                    $"TeamPrefabSetPartner rejected TeamId={request.TeamId}, TeamPos={request.TeamPos}: " +
                    $"{failure}{detail}");
                SendInvalidTeamPrefabPartnerResponse(session, packet.Id);
                return;
            }

            teamPrefabs[teamPrefabIndex] = normalized;
            session.player.TeamPrefabs = teamPrefabs;
            session.player.Save();
            session.SendResponse(new TeamPrefabSetPartnerResponse(), packet.Id);
        }

        private static void SendInvalidTeamPrefabPartnerResponse(Session session, int packetId)
        {
            session.SendResponse(
                new TeamPrefabSetPartnerResponse { Code = TeamManagerSetTeamParaError },
                packetId);
        }

        private static bool IsPartnerSkillValidationFailure(TeamPrefabValidationFailure failure)
        {
            return failure is TeamPrefabValidationFailure.MissingPartnerSkillData
                or TeamPrefabValidationFailure.InvalidPartnerSkillTypes
                or TeamPrefabValidationFailure.InvalidPartnerMainSkillCount
                or TeamPrefabValidationFailure.UnknownPartnerSkillConfig
                or TeamPrefabValidationFailure.UnknownPartnerQuality
                or TeamPrefabValidationFailure.LockedPartnerMainSkill
                or TeamPrefabValidationFailure.InvalidPartnerPassiveLimit
                or TeamPrefabValidationFailure.TooManyPartnerPassiveSkills
                or TeamPrefabValidationFailure.DuplicatePartnerPassiveSkills
                or TeamPrefabValidationFailure.InvalidPartnerPassiveSkill;
        }

        private static string DescribePartnerSkillData(Session session, TeamPrefabData? source)
        {
            if (source?.PartnerData is null)
                return "; PartnerData=null";

            List<string> entries = new();
            foreach ((int position, TeamPrefabPartnerData? presetPartner) in source.PartnerData.OrderBy(pair => pair.Key))
            {
                if (presetPartner is null)
                {
                    entries.Add($"pos={position},value=null");
                    continue;
                }

                PartnerData? ownedPartner = session.character.Partners
                    .FirstOrDefault(partner => partner.Id == presetPartner.PartnerId);
                int? passiveLimit = null;
                if (ownedPartner is not null
                    && PartnerQualityRowsByIdAndQuality.Value.TryGetValue(
                        (ownedPartner.TemplateId, ownedPartner.Quality),
                        out PartnerQualityTable? qualityRow))
                {
                    passiveLimit = qualityRow.SkillColumnCount;
                }

                string mainSkills = presetPartner.SkillData?.TryGetValue(1, out List<int>? main) == true
                    ? main is null ? "null" : $"[{string.Join(',', main)}]"
                    : "missing";
                string passiveSkills = presetPartner.SkillData?.TryGetValue(2, out List<int>? passive) == true
                    ? passive is null ? "null" : $"[{string.Join(',', passive)}]"
                    : "missing";
                entries.Add(
                    $"pos={position},partner={presetPartner.PartnerId},template={ownedPartner?.TemplateId},"
                    + $"quality={ownedPartner?.Quality},passiveLimit={passiveLimit},"
                    + $"main={mainSkills},passive={passiveSkills}");
            }

            return $"; PartnerData={string.Join(" | ", entries)}";
        }

        [RequestPacketHandler("TeamPrefabUpdateMetadataRequest")]
        public static void TeamPrefabUpdateMetadataRequestHandler(Session session, Packet.Request packet)
        {
            TeamPrefabUpdateMetadataRequest? request = packet.Deserialize<TeamPrefabUpdateMetadataRequest>();
            TeamPrefabMetadata? metadata = request?.PrefabTeamInfo;
            List<TeamPrefabData> teamPrefabs = session.player.TeamPrefabs ?? [];
            int teamPrefabIndex = request is null
                ? -1
                : teamPrefabs.FindIndex(value => value?.TeamId == request.TeamId);
            if (metadata is null || teamPrefabIndex < 0)
            {
                SendInvalidTeamPrefabMetadataResponse(session, packet.Id);
                return;
            }

            TeamPrefabData teamPrefab = teamPrefabs[teamPrefabIndex];
            TeamPrefabData metadataCandidate = new()
            {
                TeamId = teamPrefab.TeamId,
                TeamData = teamPrefab.TeamData,
                TeamName = metadata.TeamName,
                CaptainPos = metadata.CaptainPos,
                FirstFightPos = metadata.FirstFightPos,
                EnterCgIndex = metadata.EnterCgIndex,
                SettleCgIndex = metadata.SettleCgIndex,
                SelectedGeneralSkill = metadata.SelectedGeneralSkill
            };
            if (!TryValidateTeamPrefabMetadata(
                    session,
                    metadataCandidate,
                    validateGeneralSkillRequirements: false,
                    out _,
                    out _,
                    out _,
                    out TeamPrefabValidationFailure failure))
            {
                session.log.Warn(
                    $"TeamPrefabUpdateMetadata rejected TeamId={request!.TeamId}: {failure}");
                SendInvalidTeamPrefabMetadataResponse(session, packet.Id);
                return;
            }

            teamPrefab.TeamName = metadata.TeamName;
            teamPrefab.CaptainPos = metadata.CaptainPos;
            teamPrefab.FirstFightPos = metadata.FirstFightPos;
            teamPrefab.EnterCgIndex = metadata.EnterCgIndex;
            teamPrefab.SettleCgIndex = metadata.SettleCgIndex;
            teamPrefab.SelectedGeneralSkill = metadata.SelectedGeneralSkill;
            session.player.Save();
            session.SendResponse(new TeamPrefabUpdateMetadataResponse(), packet.Id);
        }

        [RequestPacketHandler("TeamPrefabApplyRequest")]
        public static void TeamPrefabApplyRequestHandler(Session session, Packet.Request packet)
        {
            TeamPrefabApplyRequest? request = packet.Deserialize<TeamPrefabApplyRequest>();
            TeamPrefabData? source = request is null
                ? null
                : (session.player.TeamPrefabs ?? [])
                    .FirstOrDefault(value => value?.TeamId == request.TeamId);
            if (!TryNormalizeTeamPrefab(
                    session,
                    source,
                    out TeamPrefabData teamPrefab,
                    out TeamPrefabValidationFailure failure))
            {
                session.log.Warn($"TeamPrefabApply rejected TeamId={request?.TeamId}: {failure}");
                SendInvalidTeamPrefabApplyResponse(session, packet.Id);
                return;
            }

            Dictionary<uint, EquipData> ownedEquipsById = session.character.Equips
                .GroupBy(equip => equip.Id)
                .ToDictionary(group => group.Key, group => group.First());
            Dictionary<int, PartnerData> ownedPartnersById = session.character.Partners
                .GroupBy(partner => partner.Id)
                .ToDictionary(group => group.Key, group => group.First());
            Dictionary<int, CharacterData> ownedCharactersById = session.character.Characters
                .GroupBy(character => (int)character.Id)
                .ToDictionary(group => group.Key, group => group.First());
            List<(int CharacterId, EquipData Equip, TeamPrefabEquipEntry Preset)> equipPlan = new();
            List<(int CharacterId, PartnerData Partner, TeamPrefabPartnerData Preset)> partnerPlan = new();

            foreach ((int position, int characterId) in teamPrefab.TeamData.OrderBy(pair => pair.Key))
            {
                if (characterId <= 0)
                    continue;

                if (teamPrefab.EquipData.TryGetValue(position, out TeamPrefabEquipData? equipData)
                    && equipData is not null)
                {
                    foreach (TeamPrefabEquipEntry presetEquip in equipData.EquipDataDict
                                 .OrderBy(pair => pair.Key)
                                 .Select(pair => pair.Value))
                    {
                        if (!ownedEquipsById.TryGetValue(presetEquip.EquipId, out EquipData? equip))
                        {
                            session.log.Warn(
                                $"TeamPrefabApply rejected stale equip TeamId={teamPrefab.TeamId} " +
                                $"EquipId={presetEquip.EquipId}");
                            SendInvalidTeamPrefabApplyResponse(session, packet.Id);
                            return;
                        }
                        equipPlan.Add((characterId, equip, presetEquip));
                    }
                }

                if (teamPrefab.PartnerData.TryGetValue(position, out TeamPrefabPartnerData? presetPartner)
                    && presetPartner is { PartnerId: > 0 })
                {
                    if (!ownedPartnersById.TryGetValue(presetPartner.PartnerId, out PartnerData? partner))
                    {
                        session.log.Warn(
                            $"TeamPrefabApply rejected stale partner TeamId={teamPrefab.TeamId} " +
                            $"PartnerId={presetPartner.PartnerId}");
                        SendInvalidTeamPrefabApplyResponse(session, packet.Id);
                        return;
                    }
                    partnerPlan.Add((characterId, partner, presetPartner));
                }
            }

            if (!TeamPrefabPlanKeepsWeaponsEquipped(session.character, equipPlan))
            {
                session.log.Warn(
                    $"TeamPrefabApply rejected TeamId={teamPrefab.TeamId}: a preset weapon transfer " +
                    "has no replacement weapon to hand back");
                SendInvalidTeamPrefabApplyResponse(session, packet.Id);
                return;
            }

            HashSet<uint> affectedEquipIds = [];
            foreach ((int characterId, EquipData equip, _) in equipPlan)
                ApplyTeamPrefabEquip(session.character, characterId, equip, affectedEquipIds);

            HashSet<int> targetCharacterIds = teamPrefab.TeamData.Values
                .Where(characterId => characterId > 0)
                .ToHashSet();
            Dictionary<int, int> desiredPartnerByCharacter = partnerPlan
                .ToDictionary(entry => entry.CharacterId, entry => entry.Partner.Id);
            HashSet<int> affectedPartnerIds = new();
            bool carryChanged = false;
            foreach (PartnerData partner in session.character.Partners)
            {
                if (partner.CharacterId <= 0
                    || !targetCharacterIds.Contains(partner.CharacterId)
                    || (desiredPartnerByCharacter.TryGetValue(
                            partner.CharacterId,
                            out int desiredPartnerId)
                        && desiredPartnerId == partner.Id))
                {
                    continue;
                }

                partner.CharacterId = 0;
                session.character.NormalizePartnerMainSkillForCarrier(partner);
                affectedPartnerIds.Add(partner.Id);
                carryChanged = true;
            }

            foreach ((int characterId, PartnerData partner, TeamPrefabPartnerData preset) in partnerPlan)
            {
                if (partner.CharacterId != characterId)
                {
                    partner.CharacterId = characterId;
                    carryChanged = true;
                }
                ApplyTeamPrefabPartnerSkills(session.character, partner, preset.SkillData);
                affectedPartnerIds.Add(partner.Id);
            }

            foreach ((int position, int skillId) in teamPrefab.SwitchSkills)
            {
                if (teamPrefab.TeamData.TryGetValue(position, out int characterId)
                    && characterId > 0
                    && ownedCharactersById.TryGetValue(characterId, out CharacterData? character))
                {
                    ApplyTeamPrefabCharacterSwitchSkill(character, skillId);
                }
            }

            foreach ((int characterId, EquipData equip, TeamPrefabEquipEntry preset) in equipPlan)
            {
                if (EquipRowsById.Value[equip.TemplateId].Site != 0)
                    continue;
                foreach ((int slot, int skillId) in preset.ResonanceDict ?? [])
                {
                    ResonanceInfo? resonance = equip.ResonanceInfo.LastOrDefault(value => value.Slot == slot);
                    if (resonance is not null)
                        resonance.TemplateId = skillId;
                }
                if (preset.WeaponOverrunSuitId > 0)
                    equip.WeaponOverrunData.ChoseSuit = preset.WeaponOverrunSuitId;
            }

            session.character.Save();
            session.SendPush(new NotifyPartnerDataList
            {
                PartnerDataList = session.character.Partners
                    .Where(partner => affectedPartnerIds.Contains(partner.Id))
                    .OrderBy(partner => partner.Id)
                    .ToList(),
                OperateTypes = carryChanged ? [2, 3] : [2]
            });
            session.SendPush(new NotifyEquipDataList
            {
                EquipDataList = session.character.Equips.Where(equip => affectedEquipIds.Contains(equip.Id)).ToList()
            });
            session.SendResponse(new TeamPrefabApplyRequestResponse(), packet.Id);
        }

        private static void SendInvalidTeamPrefabApplyResponse(Session session, int packetId)
        {
            session.SendResponse(
                new TeamPrefabApplyRequestResponse { Code = TeamManagerSetTeamParaError },
                packetId);
        }

        private static void ApplyTeamPrefabEquip(
            AscNet.Common.Database.Character character,
            int characterId,
            EquipData selectedEquip,
            HashSet<uint> affectedEquipIds)
        {
            EquipTable selectedRow = EquipRowsById.Value[selectedEquip.TemplateId];
            int previousCharacterId = selectedEquip.CharacterId;
            EquipData? previousEquip = character.Equips.FirstOrDefault(candidate =>
                candidate.Id != selectedEquip.Id
                && candidate.CharacterId == characterId
                && EquipRowsById.Value.TryGetValue(candidate.TemplateId, out EquipTable? candidateRow)
                && candidateRow.Site == selectedRow.Site);
            if (previousEquip is not null)
            {
                previousEquip.CharacterId = selectedRow.Site == 0 ? previousCharacterId : 0;
                affectedEquipIds.Add(previousEquip.Id);
            }

            selectedEquip.CharacterId = characterId;
            affectedEquipIds.Add(selectedEquip.Id);
        }

        // ApplyTeamPrefabEquip assigns a weapon to the preset's character and hands the weapon it
        // displaces back to the incoming weapon's previous owner (site 0 only; every other site goes to
        // the inventory). Replay those ownership changes on a simulated map before mutating anything and
        // reject the whole preset when a worn weapon would move to a character with no weapon of that
        // slot to hand back: the pushed snapshot clears the weapon's previous slot and never reinstalls a
        // spare, so that state would leave the client without a weapon preview.
        private static bool TeamPrefabPlanKeepsWeaponsEquipped(
            AscNet.Common.Database.Character character,
            IReadOnlyList<(int CharacterId, EquipData Equip, TeamPrefabEquipEntry Preset)> equipPlan)
        {
            Dictionary<uint, int> ownerByEquipId = new();
            foreach (EquipData equip in character.Equips)
            {
                if (EquipRowsById.Value.TryGetValue(equip.TemplateId, out EquipTable? row) && row.Site == 0)
                    ownerByEquipId[equip.Id] = equip.CharacterId;
            }

            foreach ((int characterId, EquipData equip, _) in equipPlan)
            {
                if (!EquipRowsById.Value.TryGetValue(equip.TemplateId, out EquipTable? selectedRow)
                    || selectedRow.Site != 0
                    || !ownerByEquipId.TryGetValue(equip.Id, out int previousCharacterId))
                {
                    continue;
                }

                EquipData? displacedEquip = character.Equips.FirstOrDefault(candidate =>
                    candidate.Id != equip.Id
                    && EquipRowsById.Value.TryGetValue(candidate.TemplateId, out EquipTable? candidateRow)
                    && candidateRow.Site == 0
                    && ownerByEquipId.TryGetValue(candidate.Id, out int candidateOwner)
                    && candidateOwner == characterId);
                if (previousCharacterId > 0 && previousCharacterId != characterId && displacedEquip is null)
                    return false;

                ownerByEquipId[equip.Id] = characterId;
                if (displacedEquip is not null)
                    ownerByEquipId[displacedEquip.Id] = previousCharacterId;
            }

            return true;
        }

        internal static void ApplyTeamPrefabPartnerSkills(
            AscNet.Common.Database.Character character,
            PartnerData partner,
            IReadOnlyDictionary<int, List<int>>? skillData)
        {
            if (skillData?.TryGetValue(1, out List<int>? selectedMainSkills) == true
                && selectedMainSkills is { Count: 1 }
                && partner.SkillList.FirstOrDefault(skill => skill.Type == 1) is PartnerSkillData mainSkill)
            {
                mainSkill.Id = selectedMainSkills[0];
                mainSkill.IsWear = true;
            }

            HashSet<int> selectedPassiveSkills = skillData?.TryGetValue(
                    2,
                    out List<int>? passiveSkills) == true
                ? (passiveSkills ?? []).ToHashSet()
                : [];
            foreach (PartnerSkillData passiveSkill in partner.SkillList.Where(skill => skill.Type == 2))
                passiveSkill.IsWear = selectedPassiveSkills.Contains(passiveSkill.Id);

            character.NormalizePartnerMainSkillForCarrier(partner);
        }

        private static void ApplyTeamPrefabCharacterSwitchSkill(
            CharacterData character,
            int skillId)
        {
            if (!CharacterSkillRowsById.Value.TryGetValue(
                    (int)character.Id,
                    out CharacterSkillTable? characterSkill))
            {
                return;
            }

            CharacterSkillGroupTable? selectedGroup = characterSkill.SkillGroupId
                .Where(CharacterSkillGroupRowsById.Value.ContainsKey)
                .Select(groupId => CharacterSkillGroupRowsById.Value[groupId])
                .FirstOrDefault(group => group.SkillId.Count > 1 && group.SkillId.Contains(skillId));
            if (selectedGroup is null)
                return;

            HashSet<uint> groupSkillIds = selectedGroup.SkillId
                .Where(value => value > 0)
                .Select(value => (uint)value)
                .ToHashSet();
            List<CharacterSkill>? currentSkills = character.SkillList;
            CharacterSkill? current = currentSkills?
                .LastOrDefault(skill => groupSkillIds.Contains(skill.Id));
            if (current is null || current.Id == (uint)skillId)
                return;

            List<CharacterSkill> updatedSkills = new();
            bool inserted = false;
            foreach (CharacterSkill skill in currentSkills!)
            {
                if (!groupSkillIds.Contains(skill.Id))
                {
                    updatedSkills.Add(skill);
                }
                else if (!inserted)
                {
                    updatedSkills.Add(new CharacterSkill
                    {
                        Id = (uint)skillId,
                        Level = current.Level
                    });
                    inserted = true;
                }
            }
            character.SkillList = updatedSkills;
        }

        private static void SendInvalidTeamPrefabMetadataResponse(Session session, int packetId)
        {
            session.SendResponse(
                new TeamPrefabUpdateMetadataResponse { Code = TeamManagerSetTeamParaError },
                packetId);
        }

        private static bool TryValidateTeamPrefabMetadata(
            Session session,
            TeamPrefabData source,
            bool validateGeneralSkillRequirements,
            out int[] positions,
            out Dictionary<int, CharacterData> ownedCharactersById,
            out int[] memberIds,
            out TeamPrefabValidationFailure failure)
        {
            positions = [];
            ownedCharactersById = [];
            memberIds = [];
            failure = TeamPrefabValidationFailure.None;
            if (source.TeamId <= 0)
            {
                failure = TeamPrefabValidationFailure.InvalidTeamId;
                return false;
            }
            if (string.IsNullOrWhiteSpace(source.TeamName) || source.TeamName.Any(char.IsControl))
            {
                failure = TeamPrefabValidationFailure.InvalidTeamName;
                return false;
            }
            if (source.TeamData is null || source.TeamData.Count != TeamMaxPosition)
            {
                failure = TeamPrefabValidationFailure.InvalidTeamShape;
                return false;
            }
            if (source.EnterCgIndex < 0
                || source.EnterCgIndex > TeamMaxPosition
                || source.SettleCgIndex < 0
                || source.SettleCgIndex > TeamMaxPosition
                || source.SelectedGeneralSkill < 0)
            {
                failure = TeamPrefabValidationFailure.InvalidMetadata;
                return false;
            }

            positions = source.TeamData.Keys.Order().ToArray();
            if (!positions.SequenceEqual(Enumerable.Range(1, TeamMaxPosition))
                || source.CaptainPos < 1 || source.CaptainPos > TeamMaxPosition
                || source.FirstFightPos < 1 || source.FirstFightPos > TeamMaxPosition)
            {
                failure = TeamPrefabValidationFailure.InvalidPositions;
                return false;
            }

            Dictionary<int, CharacterData> ownedCharacters = session.character.Characters
                .GroupBy(character => (int)character.Id)
                .ToDictionary(group => group.Key, group => group.First());
            int[] members = source.TeamData.Values.Where(characterId => characterId > 0).ToArray();
            ownedCharactersById = ownedCharacters;
            memberIds = members;
            if (source.TeamData.Values.Any(characterId => characterId < 0)
                || members.Any(characterId => !ownedCharacters.ContainsKey(characterId)))
            {
                failure = TeamPrefabValidationFailure.UnknownCharacter;
                return false;
            }
            if (members.Length != members.Distinct().Count())
            {
                failure = TeamPrefabValidationFailure.DuplicateCharacter;
                return false;
            }
            if (source.SelectedGeneralSkill != 0
                && !CharacterGeneralSkillRowsById.Value.ContainsKey(source.SelectedGeneralSkill))
            {
                failure = TeamPrefabValidationFailure.InvalidGeneralSkill;
                return false;
            }
            if (validateGeneralSkillRequirements
                && !IsValidGeneralSkill(
                    source.SelectedGeneralSkill,
                    members.Select(characterId => ownedCharacters[characterId])))
            {
                failure = TeamPrefabValidationFailure.InvalidGeneralSkill;
                return false;
            }
            return true;
        }

        private static bool TryNormalizeTeamPrefab(
            Session session,
            TeamPrefabData? source,
            out TeamPrefabData normalized,
            out TeamPrefabValidationFailure failure)
        {
            normalized = null!;
            failure = TeamPrefabValidationFailure.None;
            if (source is null)
            {
                failure = TeamPrefabValidationFailure.MissingPayload;
                return false;
            }
            if (!TryValidateTeamPrefabMetadata(
                    session,
                    source,
                    validateGeneralSkillRequirements: true,
                    out int[] positions,
                    out Dictionary<int, CharacterData> ownedCharactersById,
                    out int[] memberIds,
                    out failure))
            {
                return false;
            }

            HashSet<int> validPositions = positions.ToHashSet();
            if ((source.PartnerData?.Keys.Any(position => !validPositions.Contains(position)) ?? false)
                || (source.EquipData?.Keys.Any(position => !validPositions.Contains(position)) ?? false)
                || (source.SwitchSkills?.Keys.Any(position => !validPositions.Contains(position)) ?? false))
            {
                failure = TeamPrefabValidationFailure.InvalidNestedPosition;
                return false;
            }

            Dictionary<uint, EquipData> ownedEquipsById = session.character.Equips
                .GroupBy(equip => equip.Id)
                .ToDictionary(group => group.Key, group => group.First());
            HashSet<uint> presetEquipIds = new();
            foreach ((int position, TeamPrefabEquipData? equipData) in source.EquipData ?? [])
            {
                foreach ((int slot, TeamPrefabEquipEntry equip) in equipData?.EquipDataDict
                             ?? Enumerable.Empty<KeyValuePair<int, TeamPrefabEquipEntry>>())
                {
                    if (equip is null)
                    {
                        failure = TeamPrefabValidationFailure.InvalidEquip;
                        return false;
                    }
                    if (equip.EquipId == 0)
                        continue;
                    if (source.TeamData[position] == 0
                        || !ownedEquipsById.TryGetValue(equip.EquipId, out EquipData? ownedEquip)
                        || ownedEquip.IsRecycle)
                    {
                        failure = TeamPrefabValidationFailure.UnknownEquip;
                        return false;
                    }
                    if (!EquipRowsById.Value.TryGetValue(ownedEquip.TemplateId, out EquipTable? equipRow)
                        || !IsValidTeamPrefabEquipEntry(
                            source.TeamData[position],
                            slot,
                            ownedEquip,
                            equipRow,
                            equip))
                    {
                        failure = TeamPrefabValidationFailure.InvalidEquip;
                        return false;
                    }
                    if (!presetEquipIds.Add(equip.EquipId))
                    {
                        failure = TeamPrefabValidationFailure.DuplicateEquip;
                        return false;
                    }
                }
            }

            Dictionary<int, PartnerData> ownedPartnersById = session.character.Partners
                .GroupBy(partner => partner.Id)
                .ToDictionary(group => group.Key, group => group.First());
            HashSet<int> presetPartnerIds = new();
            foreach ((int position, TeamPrefabPartnerData? partnerData) in source.PartnerData ?? [])
            {
                int partnerId = partnerData?.PartnerId ?? 0;
                if (partnerId == 0)
                    continue;
                if (partnerId < 0
                    || source.TeamData[position] == 0
                    || !ownedPartnersById.TryGetValue(partnerId, out PartnerData? ownedPartner))
                {
                    failure = TeamPrefabValidationFailure.UnknownPartner;
                    return false;
                }
                if (!presetPartnerIds.Add(partnerId))
                {
                    failure = TeamPrefabValidationFailure.DuplicatePartner;
                    return false;
                }
                if (!IsValidPartnerSkillData(
                        ownedPartner,
                        partnerData!.SkillData,
                        out TeamPrefabValidationFailure partnerFailure))
                {
                    failure = partnerFailure;
                    return false;
                }
            }

            List<int> tags = source.TagsSet?.ToList() ?? [];
            if (tags.Any(tagId => !TeamPrefabTagIds.Value.Contains(tagId))
                || tags.Count != tags.Distinct().Count())
            {
                failure = TeamPrefabValidationFailure.InvalidTags;
                return false;
            }

            Dictionary<int, int> switchSkills = source.SwitchSkills?
                .OrderBy(pair => pair.Key)
                .ToDictionary(pair => pair.Key, pair => pair.Value)
                ?? [];
            foreach ((int position, int skillId) in switchSkills)
            {
                int characterId = source.TeamData[position];
                if (skillId <= 0
                    || !ownedCharactersById.TryGetValue(characterId, out CharacterData? character)
                    || !IsValidCharacterSwitchSkill(character, skillId))
                {
                    failure = TeamPrefabValidationFailure.InvalidSwitchSkill;
                    return false;
                }
            }

            Dictionary<int, int> teamDataByPosition = new();
            Dictionary<int, TeamPrefabPartnerData?> partnerDataByPosition = new();
            Dictionary<int, TeamPrefabEquipData?> equipDataByPosition = new();
            foreach (int position in positions)
            {
                int characterId = source.TeamData[position];
                teamDataByPosition[position] = characterId;
                if (characterId == 0)
                {
                    partnerDataByPosition[position] = null;
                    equipDataByPosition[position] = null;
                    continue;
                }

                TeamPrefabPartnerData? sourcePartner = null;
                source.PartnerData?.TryGetValue(position, out sourcePartner);
                partnerDataByPosition[position] = sourcePartner is null || sourcePartner.PartnerId == 0
                    ? new TeamPrefabPartnerData()
                    : new TeamPrefabPartnerData
                    {
                        PartnerId = sourcePartner.PartnerId,
                        SkillData = sourcePartner.SkillData?
                            .OrderBy(pair => pair.Key)
                            .ToDictionary(pair => pair.Key, pair => pair.Value?.ToList() ?? [])
                    };

                TeamPrefabEquipData? sourceEquip = null;
                source.EquipData?.TryGetValue(position, out sourceEquip);
                equipDataByPosition[position] = sourceEquip is null
                    ? null
                    : new TeamPrefabEquipData
                    {
                        EquipDataDict = sourceEquip.EquipDataDict?
                            .Where(pair => pair.Value is not null && pair.Value.EquipId > 0)
                            .OrderBy(pair => pair.Key)
                            .ToDictionary(
                                pair => pair.Key,
                                pair => new TeamPrefabEquipEntry
                                {
                                    EquipId = pair.Value.EquipId,
                                    ResonanceDict = pair.Value.ResonanceDict?
                                        .OrderBy(resonance => resonance.Key)
                                        .ToDictionary(resonance => resonance.Key, resonance => resonance.Value),
                                    WeaponOverrunSuitId = pair.Value.WeaponOverrunSuitId
                                })
                            ?? []
                    };
            }

            normalized = new TeamPrefabData
            {
                TeamType = TeamKind.Prefab,
                TeamId = source.TeamId,
                CaptainPos = source.CaptainPos,
                FirstFightPos = source.FirstFightPos,
                EnterCgIndex = source.EnterCgIndex,
                SettleCgIndex = source.SettleCgIndex,
                TeamData = teamDataByPosition,
                TeamName = source.TeamName,
                SelectedGeneralSkill = source.SelectedGeneralSkill,
                PartnerData = partnerDataByPosition,
                EquipData = equipDataByPosition,
                TagsSet = tags,
                SwitchSkills = switchSkills
            };
            return true;
        }

        internal static int GeneralSkillFightEventId(int generalSkillId) =>
            CharacterGeneralSkillRowsById.Value.GetValueOrDefault(generalSkillId)?.FightEventId ?? 0;

        /// <summary>
        /// Retail appends the selected General Skill (effect/affix) fight event once per deployed member that
        /// owns a qualifying skill or enhance skill: captures 12130304/30202041 (GS 6, two qualifying members)
        /// send [5006, 5006], while one-member teams send a single event. Skip-check rows add one.
        /// </summary>
        internal static List<dynamic> GeneralSkillFightEventIds(int generalSkillId, IEnumerable<CharacterData> characters)
        {
            if (!CharacterGeneralSkillRowsById.Value.TryGetValue(generalSkillId, out CharacterGeneralSkillTable? generalSkill)
                || (generalSkill.FightEventId ?? 0) <= 0)
            {
                return [];
            }

            int count = generalSkill.IsSkipSkillCheck > 0
                ? 1
                : characters.Count(character => CharacterMeetsGeneralSkill(character, generalSkill));
            List<dynamic> eventIds = [];
            for (int i = 0; i < count; i++)
                eventIds.Add(generalSkill.FightEventId!.Value);
            return eventIds;
        }

        private static bool CharacterMeetsGeneralSkill(CharacterData character, CharacterGeneralSkillTable generalSkill) =>
            MeetsGeneralSkillRequirement(character.SkillList, generalSkill.SkillId, generalSkill.SkillLevel)
            || MeetsGeneralSkillRequirement(character.EnhanceSkillList, generalSkill.EnhanceSkillId, generalSkill.EnhanceSkillLevel);

        private static bool IsValidCharacterSwitchSkill(CharacterData character, int skillId)
        {
            if (!CharacterSkillRowsById.Value.TryGetValue((int)character.Id, out CharacterSkillTable? skillRow))
                return false;

            return skillRow.SkillGroupId
                .Where(CharacterSkillGroupRowsById.Value.ContainsKey)
                .Select(groupId => CharacterSkillGroupRowsById.Value[groupId])
                .Any(group => group.SkillId.Count > 1 && group.SkillId.Contains(skillId));
        }

        internal static bool IsValidGeneralSkill(
            int generalSkillId,
            IEnumerable<CharacterData> characters)
        {
            if (generalSkillId == 0)
                return true;
            if (!CharacterGeneralSkillRowsById.Value.TryGetValue(
                    generalSkillId,
                    out CharacterGeneralSkillTable? generalSkill))
            {
                return false;
            }
            if (generalSkill.IsSkipSkillCheck > 0)
                return true;

            return characters.Any(character => CharacterMeetsGeneralSkill(character, generalSkill));
        }

        private static bool MeetsGeneralSkillRequirement(
            IReadOnlyList<CharacterSkill>? characterSkills,
            IReadOnlyList<int> requiredSkillIds,
            IReadOnlyList<int> requiredLevels)
        {
            if (characterSkills is null)
                return false;

            for (int index = 0; index < requiredSkillIds.Count; index++)
            {
                int requiredSkillId = requiredSkillIds[index];
                int requiredLevel = requiredLevels.ElementAtOrDefault(index);
                if (characterSkills.Any(skill =>
                        skill.Id == (uint)requiredSkillId && skill.Level >= requiredLevel))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsValidTeamPrefabEquipEntry(
            int characterId,
            int slot,
            EquipData ownedEquip,
            EquipTable equipRow,
            TeamPrefabEquipEntry presetEquip)
        {
            if (equipRow.Site != slot)
                return false;

            if (slot != 0)
            {
                return (presetEquip.ResonanceDict is null || presetEquip.ResonanceDict.Count == 0)
                    && presetEquip.WeaponOverrunSuitId == 0;
            }

            if (presetEquip.WeaponOverrunSuitId < 0
                || (presetEquip.WeaponOverrunSuitId > 0
                    && !(ownedEquip.WeaponOverrunData?.ActiveSuits?.Contains(
                        presetEquip.WeaponOverrunSuitId) ?? false)))
            {
                return false;
            }

            IReadOnlyDictionary<int, int>? resonanceSkills = presetEquip.ResonanceDict;
            if (resonanceSkills is null || resonanceSkills.Count == 0)
                return true;
            if (resonanceSkills.Values.Any(skillId => skillId <= 0)
                || !EquipResonanceRowsById.Value.TryGetValue(
                    (int)ownedEquip.TemplateId,
                    out EquipResonanceTable? resonanceRow))
            {
                return false;
            }

            HashSet<(int CharacterId, int SkillId)> selectedSkillsByCharacter = [];
            foreach ((int resonanceSlot, int skillId) in resonanceSkills)
            {
                int poolId = resonanceSlot > 0
                    ? resonanceRow.WeaponSkillPoolId.ElementAtOrDefault(resonanceSlot - 1)
                    : 0;
                ResonanceInfo? ownedResonance = (ownedEquip.ResonanceInfo ?? [])
                    .LastOrDefault(value => value.Slot == resonanceSlot);
                int resonanceCharacterId = ownedResonance?.CharacterId > 0
                    ? ownedResonance.CharacterId
                    : characterId;
                bool isConfiguredSkill = poolId > 0
                    && WeaponSkillIdsByPoolAndCharacter.Value.TryGetValue(
                        (poolId, resonanceCharacterId),
                        out HashSet<int>? allowedSkillIds)
                    && allowedSkillIds.Contains(skillId);
                if (ownedResonance is null
                    || !selectedSkillsByCharacter.Add((resonanceCharacterId, skillId))
                    || (ownedResonance.TemplateId != skillId && !isConfiguredSkill))
                {
                    return false;
                }
            }

            return true;
        }

        internal static bool IsValidPartnerSkillData(
            PartnerData partner,
            IReadOnlyDictionary<int, List<int>>? skillData,
            out TeamPrefabValidationFailure failure)
        {
            failure = TeamPrefabValidationFailure.None;
            if (skillData is null)
            {
                failure = TeamPrefabValidationFailure.MissingPartnerSkillData;
                return false;
            }
            if (skillData.Keys.Any(type => type is not (1 or 2)))
            {
                failure = TeamPrefabValidationFailure.InvalidPartnerSkillTypes;
                return false;
            }
            if (!skillData.TryGetValue(1, out List<int>? mainSkills)
                || mainSkills is null
                || mainSkills.Count != 1
                || mainSkills[0] <= 0)
            {
                failure = TeamPrefabValidationFailure.InvalidPartnerMainSkillCount;
                return false;
            }
            if (partner.SkillList is null
                || !partner.SkillList.Any(skill => skill.Type == 1)
                || !PartnerSkillRowsById.Value.TryGetValue(
                    partner.TemplateId,
                    out PartnerSkillTable? skillRow))
            {
                failure = TeamPrefabValidationFailure.UnknownPartnerSkillConfig;
                return false;
            }
            if (!PartnerQualityRowsByIdAndQuality.Value.TryGetValue(
                    (partner.TemplateId, partner.Quality),
                    out PartnerQualityTable? qualityRow))
            {
                failure = TeamPrefabValidationFailure.UnknownPartnerQuality;
                return false;
            }

            HashSet<int> unlockedGroups = (partner.UnlockSkillGroup ?? []).ToHashSet();
            HashSet<int> availableMainSkillIds = new();
            foreach (int groupId in skillRow.MainSkillGroupId.Where(unlockedGroups.Contains))
            {
                if (!PartnerMainSkillGroupRowsById.Value.TryGetValue(
                        groupId,
                        out PartnerMainSkillGroupTable? group))
                {
                    continue;
                }

                int defaultMainSkillId = group.SkillId.FirstOrDefault();
                if (defaultMainSkillId > 0)
                    availableMainSkillIds.Add(defaultMainSkillId);
            }
            if (!availableMainSkillIds.Contains(mainSkills[0]))
            {
                failure = TeamPrefabValidationFailure.LockedPartnerMainSkill;
                return false;
            }

            List<int> passiveSkills = [];
            if (skillData.TryGetValue(2, out List<int>? requestedPassiveSkills)
                && requestedPassiveSkills is not null)
            {
                passiveSkills = requestedPassiveSkills;
            }
            if (qualityRow.SkillColumnCount < 0)
            {
                failure = TeamPrefabValidationFailure.InvalidPartnerPassiveLimit;
                return false;
            }
            if (passiveSkills.Count > qualityRow.SkillColumnCount)
            {
                failure = TeamPrefabValidationFailure.TooManyPartnerPassiveSkills;
                return false;
            }
            if (passiveSkills.Count != passiveSkills.Distinct().Count())
            {
                failure = TeamPrefabValidationFailure.DuplicatePartnerPassiveSkills;
                return false;
            }

            HashSet<int> configuredPassiveSkillIds = new();
            foreach (int groupId in skillRow.PassiveSkillGroupId)
            {
                if (PartnerPassiveSkillGroupRowsById.Value.TryGetValue(
                        groupId,
                        out PartnerPassiveSkillGroupTable? group)
                    && group.SkillId > 0)
                {
                    configuredPassiveSkillIds.Add(group.SkillId);
                }
            }
            HashSet<int> ownedPassiveSkillIds = partner.SkillList
                .Where(skill => skill.Type == 2)
                .Select(skill => skill.Id)
                .ToHashSet();
            if (passiveSkills.Any(skillId =>
                    !configuredPassiveSkillIds.Contains(skillId)
                    || !ownedPassiveSkillIds.Contains(skillId)))
            {
                failure = TeamPrefabValidationFailure.InvalidPartnerPassiveSkill;
                return false;
            }

            return true;
        }

        private static void SendInvalidTeamPrefabResponse(Session session, int packetId)
        {
            session.SendResponse(
                new TeamPrefabSetTeamResponse { Code = TeamManagerSetTeamParaError },
                packetId);
        }

        [RequestPacketHandler("EnterChallengeRequest")]
        public static void HandleEnterChallengeRequestHandler(Session session, Packet.Request packet)
        {
            session.SendResponse(new EnterChallengeResponse(), packet.Id);
        }

        private static bool TryRecoverFailedFightSettle(Session session, Packet.Request packet, out FightSettleRequest request)
        {
            request = null!;
            try
            {
                FightSettleHeaderResult? header = packet.Deserialize<FightSettleHeaderRequest>().Result;
                if (header is null || header.IsWin && !header.IsForceExit)
                    return false;

                FightSettleResult result = new()
                {
                    IsWin = false,
                    IsForceExit = header.IsForceExit,
                    StageId = header.StageId,
                    FightId = header.FightId,
                    RebootCount = header.RebootCount,
                    LeftTime = header.LeftTime
                };
                if (!TheatreModule.IsCombatStage(result.StageId)
                    && !TheatreModule.IsCombatStage(session.fight?.PreFight.PreFightData.StageId ?? 0)
                    && !Theatre3Module.IsCombatStage(result.StageId)
                    && !Theatre4Module.IsCombatStage(result.StageId)
                    && !Theatre4Module.IsCombatStage(session.fight?.PreFight.PreFightData.StageId ?? 0)
                    && !BiancaTheatreModule.IsCombatStage(result.StageId) && !IsAuthorizedFightSettle(session, result))
                    return false;

                request = new FightSettleRequest { Result = result };
                return true;
            }
            catch (MessagePackSerializationException)
            {
                return false;
            }
        }

        private static void ClearFailedFightSettle(Session session)
        {
            if (TheatreModule.IsCombatStage(session.fight?.PreFight.PreFightData.StageId ?? 0)
                || Theatre4Module.IsCombatStage(session.fight?.PreFight.PreFightData.StageId ?? 0))
                return;
            CerberusGameModule.CancelFight(session);
            session.ClearActiveFight();
        }

        [RequestPacketHandler("FightSettleRequest")]
        public static void FightSettleRequestHandler(Session session, Packet.Request packet)
        {
            FightSettleRequest? req;
            try
            {
                req = packet.Deserialize<FightSettleRequest>();
            }
            catch (MessagePackSerializationException)
            {
                if (TryRecoverFailedFightSettle(session, packet, out req))
                {
                    if (CerberusGameModule.TrySettleFight(session, req.Result, out FightSettleResponse cerberusFailedResponse))
                    {
                        session.SendResponse(cerberusFailedResponse, packet.Id);
                        return;
                    }
                    if (TheatreModule.TrySettleFight(session, req.Result, out FightSettleResponse originalTheatreFailedResponse, packet.Id)
                        || Theatre4Module.TrySettleFight(session, req.Result, out originalTheatreFailedResponse, packet.Id))
                    {
                        session.SendResponse(originalTheatreFailedResponse, packet.Id);
                        return;
                    }
                    if (GuildBossModule.TrySettleFight(session, req.Result, out FightSettleResponse guildFailedResponse)
                        || GuildWarModule.TrySettleFight(session, req.Result, out guildFailedResponse))
                    {
                        session.ClearActiveFight();
                        session.SendResponse(guildFailedResponse, packet.Id);
                        return;
                    }
                    if (Theatre3Module.TrySettleFight(session, req.Result, out FightSettleResponse theatreFailedResponse)
                        || BiancaTheatreModule.TrySettleFight(session, req.Result, out theatreFailedResponse))
                    {
                        session.ClearActiveFight();
                        session.SendResponse(theatreFailedResponse, packet.Id);
                        return;
                    }
                    uint stageId = ResolveFightSettleStageId(session, req);
                    if (TransfiniteTowerModule.TrySettle(session, req.Result, stageId, out FightSettleResponse towerFailedResponse))
                    {
                        session.ClearActiveFight();
                        session.SendResponse(towerFailedResponse, packet.Id);
                        return;
                    }
                    session.log.Warn($"Recovered failed fight settlement with malformed optional telemetry for stage {stageId}.");
                    if (stageId <= int.MaxValue)
                        TRPGModule.OnPunishFightSettled(session, (int)stageId, isWin: false);
                    ClearFailedFightSettle(session);
                    session.SendResponse(BuildFailedFightSettleResponse(stageId, req), packet.Id);
                    return;
                }
                ClearFailedFightSettle(session);
                session.SendResponse(new FightSettleResponse { Code = FightAuthorizationError }, packet.Id);
                return;
            }
            if (req?.Result is null)
            {
                ClearFailedFightSettle(session);
                session.SendResponse(new FightSettleResponse { Code = FightAuthorizationError }, packet.Id);
                return;
            }
            if (CerberusGameModule.TrySettleFight(session, req.Result, out FightSettleResponse cerberusResponse))
            {
                session.SendResponse(cerberusResponse, packet.Id);
                return;
            }
            if (TheatreModule.TrySettleFight(session, req.Result, out FightSettleResponse originalTheatreResponse, packet.Id)
                || Theatre4Module.TrySettleFight(session, req.Result, out originalTheatreResponse, packet.Id))
            {
                session.SendResponse(originalTheatreResponse, packet.Id);
                return;
            }
            if (GuildBossModule.TrySettleFight(session, req.Result, out FightSettleResponse guildResponse)
                || GuildWarModule.TrySettleFight(session, req.Result, out guildResponse))
            {
                session.ClearActiveFight();
                session.SendResponse(guildResponse, packet.Id);
                return;
            }
            if (Theatre3Module.TrySettleFight(session, req.Result, out FightSettleResponse theatreResponse)
                || BiancaTheatreModule.TrySettleFight(session, req.Result, out theatreResponse))
            {
                session.ClearActiveFight();
                session.SendResponse(theatreResponse, packet.Id);
                return;
            }
            int fashionCode = 0;
            bool isFashionStage = req.Result.StageId <= int.MaxValue
                && FashionStoryModule.TryValidateStage(
                    session,
                    (int)req.Result.StageId,
                    out fashionCode);
            if (isFashionStage
                && (fashionCode != 0
                    || session.fight?.PreFight.PreFightData.StageId != req.Result.StageId))
            {
                session.SendResponse(new FightSettleResponse
                {
                    Code = fashionCode != 0 ? fashionCode : FashionStoryModule.PreFightStageNotFound
                }, packet.Id);
                return;
            }
            if (!IsAuthorizedFightSettle(session, req.Result))
            {
                session.SendResponse(new FightSettleResponse { Code = FightAuthorizationError }, packet.Id);
                return;
            }
            bool isCourseStage = CourseModule.IsStage(req.Result.StageId);
            int courseCode = CourseModule.ValidateBattleResult(req.Result);
            if (courseCode != 0)
            {
                session.SendResponse(new FightSettleResponse { Code = courseCode }, packet.Id);
                return;
            }
            if (session.player.Stronghold.PendingStageId == (int)req.Result.StageId)
            {
                StrongholdFightResult strongholdResult = StrongholdModule.Settle(session.player, req.Result.IsWin, session);
                // The fought group is the last result line; earlier lines are FinishRelatedId groups it finished.
                int settledGroupId = strongholdResult.GroupFightResultInfos.LastOrDefault()?.GroupId ?? 0;
                StrongholdGroupInfo? groupInfo = session.player.Stronghold.GroupInfos
                    .FirstOrDefault(group => group.Id == settledGroupId);
                if (groupInfo is not null)
                    session.SendPush(new NotifyUpdateStrongholdGroupData { GroupInfo = groupInfo });
                bool groupFinished = settledGroupId > 0 && session.player.Stronghold.FinishGroupIds.Contains(settledGroupId);
                if (groupFinished)
                {
                    session.SendPush(new NotifyStrongholdFinishGroupId
                    {
                        FinishGroupIds = session.player.Stronghold.FinishGroupIds.ToList(),
                        ElectricEnergy = session.player.Stronghold.ElectricEnergy,
                        FinishGroupInfos = session.player.Stronghold.FinishGroupInfos.ToList(),
                        HistoryFinishGroupInfos = session.player.Stronghold.HistoryFinishGroupInfos.ToList()
                    });
                    foreach (StrongholdFightResultInfo line in strongholdResult.GroupFightResultInfos)
                        session.SendPush(new NotifyDeleteStrongholdGroupData { Id = line.GroupId });
                }
                session.SendPush(new NotifyStrongholdEnduranceData { Endurance = session.player.Stronghold.Endurance });
                FightSettleResponse.FightSettleResponseSettle settle = new()
                {
                    IsWin = req.Result.IsWin,
                    StageId = req.Result.StageId,
                    StrongholdFightResult = strongholdResult
                };
                session.TryTakeFightForSettle(unchecked((uint)req.Result.FightId));
                session.SendResponse(new FightSettleResponse { Code = 0, Settle = settle }, packet.Id);
                return;
            }
            StageTable? stageTable = ResolveStageTable(req.Result.StageId, out _);
            uint responseStageId = ResolveFightSettleStageId(session, req);
            if (TransfiniteTowerModule.TrySettle(session, req.Result, responseStageId, out FightSettleResponse towerResponse))
            {
                session.TryTakeFightForSettle(unchecked((uint)req.Result.FightId));
                session.SendResponse(towerResponse, packet.Id);
                return;
            }
            if (stageTable is null
                && !BossModule.IsStage(req.Result.StageId)
                && !BossInshotModule.IsStage(req.Result.StageId)
                && !(ArenaModule.IsArenaStage(req.Result.StageId)
                    && session.fight?.PreFight.PreFightData.SelectAreaId > 0)
                && !RepeatChallengeModule.IsStage(req.Result.StageId)
                && !MainLineLuosaitaPayloadFactory.HasCapturedStageProgress((int)req.Result.StageId))
            {
                session.log.Warn($"[STAGE-PROBE] FightSettleStageTableMissing stageId={req.Result.StageId} fightId={req.Result.FightId}");
            }

            StageLevelControlTable? levelControl = ResolveStageLevelControl(
                req.Result.StageId,
                (int)session.player.PlayerData.Level);
            int challengeCount = session.fight?.PreFight.PreFightData.ChallengeCount ?? 1;
            ExploreModule.TrySettle(session, req.Result);
            StageDatum? previousStageData = session.stage?.Stages.TryGetValue(responseStageId, out StageDatum? existingStageData) == true ? existingStageData : null;
            StageDatum? previousSourceStageData = responseStageId == req.Result.StageId
                ? previousStageData
                : session.stage?.Stages.GetValueOrDefault(req.Result.StageId);
            bool isQuickClear = responseStageId != req.Result.StageId;
            if (CerberusGameModule.IsStage(responseStageId))
            {
                session.SendResponse(new FightSettleResponse { Code = FightAuthorizationError }, packet.Id);
                return;
            }
            bool isFirstClear = ArenaModule.IsArenaStage(req.Result.StageId)
                ? !session.player.SimulatedBattlefield.ArenaStageMaxPoints.ContainsKey(req.Result.StageId)
                : previousStageData is null || !previousStageData.Passed;
            bool isSuccessfulSettle = req.Result.IsWin && !req.Result.IsForceExit;
            // Arcade Anima owns its star mask and its manual stage claims; everything else stays generic.
            bool isTowerStage = TowerModule.OwnsStage(req.Result.StageId);
            // A quick clear settles the stage named by SpeedrunStageId instead of the fought stage, so the fought
            // and the effective stage must agree on Arcade ownership: otherwise a forged speedrun target could
            // mark an Arcade stage passed without a fight (or clear an Arcade fight into an unrelated stage).
            if (isTowerStage != TowerModule.OwnsStage(responseStageId))
            {
                session.SendResponse(new FightSettleResponse { Code = TowerModule.CombatAuthorizationError }, packet.Id);
                return;
            }
            if (TransfiniteModule.TrySettle(session, req.Result, out FightSettleResponse transfiniteResponse))
            {
                session.TryTakeFightForSettle(unchecked((uint)req.Result.FightId));
                session.SendResponse(transfiniteResponse, packet.Id);
                return;
            }
            if (AwarenessModule.TrySettle(session, req.Result, out FightSettleResponse awarenessResponse))
            {
                session.TryTakeFightForSettle(unchecked((uint)req.Result.FightId));
                if (awarenessResponse.Code == 0 && awarenessResponse.Settle?.IsWin == true)
                {
                    session.SendPush(new NotifyArchiveMonsterRecord());
                    TaskModule.SendTaskSync(session);
                }
                session.SendResponse(awarenessResponse, packet.Id);
                return;
            }
            ArenaForgeSpec? arenaForgeSpec = session.FightContext is ActiveFightContext.Active { Binding: FightBinding.ArenaForge arenaForge }
                ? arenaForge.Spec
                : null;
            if (arenaForgeSpec is null)
            {
                int reformSettleCode = ReformModule.ValidateSettle(session, req.Result);
                if (reformSettleCode != 0)
                {
                    session.SendResponse(new FightSettleResponse { Code = reformSettleCode }, packet.Id);
                    return;
                }
            }
            if (AssignModule.TrySettle(session, req.Result, out FightSettleResponse assignResponse))
            {
                session.TryTakeFightForSettle(unchecked((uint)req.Result.FightId));
                if (assignResponse.Code == 0 && assignResponse.Settle?.IsWin == true)
                {
                    session.SendPush(new NotifyArchiveMonsterRecord());
                    TaskModule.SendTaskSync(session);
                }
                session.SendResponse(assignResponse, packet.Id);
                return;
            }
            int trpgBossSettleCode = TRPGModule.ValidateBossSettle(session, req.Result);
            if (trpgBossSettleCode != 0)
            {
                session.SendResponse(new FightSettleResponse { Code = trpgBossSettleCode }, packet.Id);
                return;
            }
            if (!req.Result.IsForceExit
                && BossModule.TryBuildFightSettle(session, req.Result, out BossSingleFightResult? bossSingleResult))
            {
                FightSettleResponse response = new()
                {
                    Code = 0,
                    Settle = new()
                    {
                        IsWin = true,
                        StageId = req.Result.StageId,
                        LeftTime = checked((int)req.Result.LeftTime),
                        NpcHpInfo = req.Result.NpcHpInfo,
                        // Pain Cage attempts are committed by BossSingleSaveScoreRequest, not generic settlement.
                        ChallengeCount = 0,
                        BossSingleFightResult = bossSingleResult
                    }
                };
                session.SendResponse(response, packet.Id);
                return;
            }
            if (!isSuccessfulSettle
                && !req.Result.IsForceExit
                && ArenaModule.IsArenaStage(req.Result.StageId)
                && session.fight?.PreFight.PreFightData.SelectAreaId > 0
                && ArenaModule.RecordFightResult(session, req.Result) is ArenaResult arenaDeathResult)
            {
                TaskModule.RecordArenaResult(session, arenaDeathResult.Point, isFirstClear);
                session.TryTakeFightForSettle(unchecked((uint)req.Result.FightId));
                session.SendResponse(new FightSettleResponse
                {
                    Code = 0,
                    Settle = new()
                    {
                        IsWin = true,
                        StageId = req.Result.StageId,
                        LeftTime = checked((int)req.Result.LeftTime),
                        NpcHpInfo = req.Result.NpcHpInfo,
                        RewardGoodsList = null!,
                        MultiRewardGoodsList = null!,
                        ChallengeCount = 0,
                        ArenaResult = arenaDeathResult
                    }
                }, packet.Id);
                return;
            }

            if (!isSuccessfulSettle)
            {
                ClearFailedFightSettle(session);
                session.SendResponse(BuildFailedFightSettleResponse(responseStageId, req), packet.Id);
                return;
            }
            long towerEarnedStars = 0;
            if (isTowerStage && !TowerModule.TryReadSettleStars(req.Result, out towerEarnedStars))
            {
                // A payload the native result cannot produce must not rewrite stars; the accepted fight stays
                // open so the client can retry instead of reading a fabricated success.
                session.SendResponse(new FightSettleResponse { Code = TowerModule.CombatAuthorizationError }, packet.Id);
                return;
            }
            if (BossInshotModule.TrySettle(session, req.Result, out FightSettleResponse bossInshotResponse))
            {
                if (bossInshotResponse.Code == 0)
                {
                    session.SendPush(BossInshotModule.BuildNotifyBossInshotData(session.player));
                    session.SendPush(new NotifyArchiveMonsterRecord());
                    TaskModule.SendTaskSync(session);
                }
                session.SendResponse(bossInshotResponse, packet.Id);
                return;
            }

            if (session.stage is null)
                throw new InvalidOperationException("Generic fight settlement requires initialized stage data.");

            int teamExp = stageTable is null ? 0 : GetStageTeamExp(stageTable, isFirstClear) * challengeCount;
            int cardExp = stageTable is null ? 0 : GetStageCardExp(stageTable, isFirstClear) * challengeCount;

            List<int> rewardIds = new();
            void AddRewardId(int? rewardId)
            {
                if (rewardId is > 0 && !rewardIds.Contains(rewardId.Value))
                    rewardIds.Add(rewardId.Value);
            }

            // Arcade Anima first clears are manual claims (CharacterTowerGetStageRewardRequest) against the
            // claim ledger, so settlement must not also deliver the stage/level-control reward ids. No Arcade
            // row authors FinishDropId/FinishRewardShow/TeamExp/CardExp, so nothing else is withheld.
            if (stageTable is not null && !isTowerStage)
            {
                if (isFirstClear)
                {
                    AddRewardId(stageTable.FinishDropId);
                    AddRewardId(stageTable.FirstRewardId);
                    AddRewardId(levelControl?.FinishDropId);
                    AddRewardId(levelControl?.FirstRewardId);
                }
                else
                {
                    AddRewardId(stageTable.FinishDropId);
                    AddRewardId(levelControl?.FinishDropId);
                }
            }
            if (ExploreModule.TryGetStageRewardId(req.Result.StageId, out int exploreRewardId))
                AddRewardId(exploreRewardId);


            List<List<RewardGoods>> multiRewards = new();
            List<RewardApplicationResult> deferredRewardApplications = [];
            List<RewardTable> rewardTables = TableReaderV2.Parse<RewardTable>()
                .Where(x => rewardIds.Contains(x.Id))
                .ToList();
            if (stageTable is not null && !isTowerStage && rewardTables.Count == 0)
            {
                rewardIds.Clear();
                if (isFirstClear)
                {
                    AddRewardId(stageTable.FinishRewardShow);
                    AddRewardId(stageTable.FirstRewardShow);
                    AddRewardId(levelControl?.FinishRewardShow);
                    AddRewardId(levelControl?.FirstRewardShow);
                }
                else
                {
                    AddRewardId(stageTable.FinishRewardShow);
                    AddRewardId(levelControl?.FinishRewardShow);
                }

                rewardTables.AddRange(TableReaderV2.Parse<RewardTable>().Where(x => rewardIds.Contains(x.Id)));
            }
            RepeatChallengeModule.TryGetSettlementGoods(req.Result.StageId, out List<RewardGoodsTable> repeatChallengeRewards);

            NotifyItemDataList notifyItemData = new();
            if (teamExp > 0)
            {
                notifyItemData.ItemDataList.Add(session.inventory.Do(Inventory.TeamExp, teamExp));
            }

            for (int i = 0; i < challengeCount; i++)
            {
                IEnumerable<RewardGoodsTable> rewardGoods = repeatChallengeRewards.Count > 0
                    ? repeatChallengeRewards
                    : rewardTables
                        .SelectMany(x => x.SubIds)
                        .Select(x => TableReaderV2.Parse<RewardGoodsTable>().FirstOrDefault(y => y.Id == x))
                        .OfType<RewardGoodsTable>();

                RewardApplicationResult application = RewardHandler.ApplyRewards(rewardGoods, session);
                deferredRewardApplications.Add(application);
                multiRewards.Add(new List<RewardGoods>(application.RewardGoods));
            }

            session.ExpSanityCheck();
            NotifyCharacterDataList? deferredCharacterData = null;

            if (cardExp > 0 && session.fight?.PreFight.PreFightData.CardIds is { } fightingCards)
            {
                NotifyCharacterDataList charData = new();
                
                foreach (uint characterId in fightingCards.Where(id => id > 0).Distinct())
                {
                    var character = session.character.AddCharacterExp(checked((int)characterId), cardExp, (int)session.player.PlayerData.Level);
                    if (character is not null)
                        charData.CharacterDataList.Add(character);
                }
                
                deferredCharacterData = charData;
            }

            List<long> bestCardIds = req.Result.NpcDpsTable?
                .Where(x => x.Value.CharacterId > 0)
                .Select(x => (long)x.Value.CharacterId)
                .ToList() ?? [];
            int requestedAchievement = IsMainLine2AchievementStage(req.Result.StageId) || IsMainLine2AchievementStage(responseStageId)
                ? Math.Max(0, req.Result.Achievement)
                : 0;
            long stageStarsMark = isCourseStage
                ? req.Result.AddStars
                : isTowerStage
                    ? (previousStageData?.StarsMark ?? 0L) | towerEarnedStars
                    : (previousStageData?.StarsMark ?? 0L) | (isQuickClear ? 0L : 7L);
            long stageAchievement = (previousStageData?.Achievement ?? 0L) | (long)requestedAchievement;
            StageDatum stageData = BuildFightSettleStageDatum(
                responseStageId,
                stageStarsMark,
                stageAchievement,
                bestCardIds,
                isQuickClear,
                previousStageData,
                challengeCount);
            // Keep Arcade progress unpublished until the preceding document saves have succeeded.
            if (!isTowerStage)
                session.stage.AddStage(stageData);

            if (isQuickClear && MainLineLuosaitaPayloadFactory.HasCapturedStageProgress((int)req.Result.StageId))
            {
                StageDatum? previousLuosaitaProgressStageData = session.stage.Stages.TryGetValue(req.Result.StageId, out StageDatum? existingLuosaitaProgressStageData) ? existingLuosaitaProgressStageData : null;
                StageDatum luosaitaProgressStageData = BuildFightSettleStageDatum(
                    req.Result.StageId,
                    (previousLuosaitaProgressStageData?.StarsMark ?? 0L) | 7L,
                    (previousLuosaitaProgressStageData?.Achievement ?? 0L) | (long)requestedAchievement,
                    bestCardIds,
                    false,
                    previousLuosaitaProgressStageData);
                session.stage.AddStage(luosaitaProgressStageData);
            }

            ArenaResult? arenaResult = ArenaModule.IsArenaStage(req.Result.StageId)
                && session.fight?.PreFight.PreFightData.SelectAreaId > 0
                    ? ArenaModule.RecordFightResult(session, req.Result)
                    : null;
            if (arenaResult is not null)
            {
                TaskModule.RecordArenaResult(session, arenaResult.Point, isFirstClear);
            }

            NotifyArchiveMonsterRecord? simulateTrainArchiveRecord = SimulateTrainModule.RecordArchiveKill(
                session.player,
                session.fight?.PreFight.PreFightData,
                req.Result);
            bool updatedRepeatChallenge = RepeatChallengeModule.RecordStageClear(session.player, req.Result.StageId, challengeCount);
            bool updatedTrial = req.Result.IsWin && req.Result.StageId <= int.MaxValue
                && TrialModule.RecordStageClear(session.player, (int)req.Result.StageId);
            BfrtModule.Settle(session, req.Result.StageId, req.Result.IsWin);
            BountyChallengeModule.OnFightSettled(session, req.Result);
            if (isSuccessfulSettle)
            {
                TRPGModule.OnStageCleared(session, req.Result.StageId);
                TrpgMaze.OnStageWon(session, checked((int)req.Result.StageId));
            }
            if (req.Result.StageId <= int.MaxValue)
                TRPGModule.OnPunishFightSettled(session, (int)req.Result.StageId, isSuccessfulSettle);
            TRPGBossFightResult? trpgBossResult = TRPGModule.RecordBossSettle(session, req.Result);
            if (MainLineChapterIdsByStageId.Value.TryGetValue(responseStageId, out int mainLineChapterId))
            {
                session.player.FubenMainLineData ??= new();
                session.player.FubenMainLineData.LastPassStage ??= new();
                session.player.FubenMainLineData.LastPassStage[mainLineChapterId] = responseStageId;
            }
            Session.SaveAllParallel(
                session.player.Save,
                session.inventory.Save,
                session.character.Save);
            List<int>? addedUnlockEvents = null;
            List<object>? unlockStagesBefore = null;
            if (!isTowerStage
                && stageTable is not null
                && req.Result.EventSet is { Length: > 0 })
            {
                foreach (object? rawEventId in req.Result.EventSet)
                {
                    if (!TryReadProtocolInteger(rawEventId, out int eventId)
                        || !IsStageUnlockEventForStage(stageTable.StageId, eventId))
                    {
                        continue;
                    }

                    session.stage.UnlockEvents ??= new();
                    if (session.stage.UnlockEvents.Contains(eventId))
                        continue;

                    unlockStagesBefore ??= BuildUnlockedHideStages(session.stage);
                    session.stage.UnlockEvents.Add(eventId);
                    (addedUnlockEvents ??= new()).Add(eventId);
                }
            }
            // Arcade Anima progress is read back by the mode claim ledger and replayed from Stage.Stages on
            // relog, so a mode win must not be answered before that write is acknowledged. A failed write
            // restores the pre-settle datum, so no retry can see a first-clear/pass count the database never
            // stored and no claim can read an unsaved Passed flag; the accepted fight stays authorized.
            if (isTowerStage)
            {
                try
                {
                    session.stage.AddStage(stageData);
                    session.stage.SaveChecked();
                }
                catch
                {
                    if (previousStageData is null)
                        session.stage.Stages.Remove(stageData.StageId);
                    else
                        session.stage.AddStage(previousStageData);
                    throw;
                }
            }
            else if (addedUnlockEvents is not null)
            {
                try
                {
                    session.stage.SaveChecked();
                }
                catch
                {
                    foreach (int eventId in addedUnlockEvents)
                        session.stage.UnlockEvents.Remove(eventId);
                    if (previousStageData is null)
                        session.stage.Stages.Remove(stageData.StageId);
                    else
                        session.stage.AddStage(previousStageData);
                    if (responseStageId != req.Result.StageId)
                    {
                        if (previousSourceStageData is null)
                            session.stage.Stages.Remove(req.Result.StageId);
                        else
                            session.stage.AddStage(previousSourceStageData);
                    }
                    throw;
                }
            }
            else
            {
                session.stage.Save();
            }
            List<object>? unlockStagesAfter = addedUnlockEvents is null
                ? null
                : BuildUnlockedHideStages(session.stage);
            BossModule.PushActivityProgress(session, stageData.StageId);
            CourseModule.RecordBattleResult(session, req.Result);
            foreach (RewardApplicationResult application in deferredRewardApplications)
                application.SendPushes(session);
            if (notifyItemData.ItemDataList.Count > 0)
                session.SendPush(notifyItemData);
            if (deferredCharacterData is not null
                && deferredCharacterData.CharacterDataList.Count > 0)
            {
                session.SendPush(deferredCharacterData);
            }

            ArenaResult? arenaForgeResult = arenaForgeSpec is not null
                ? ArenaForgeModule.RecordSettle(session, arenaForgeSpec, req.Result)
                : null;

            FightSettleResponse fightSettleResponse = new()
            {
                Code = 0,
                Settle = new()
                {
                    IsWin = req.Result.IsWin,
                    StageId = stageData.StageId,
                    StarsMark = (int)stageData.StarsMark,
                    Achievement = requestedAchievement,
                    RewardGoodsList = multiRewards.Count > 0 ? multiRewards.First() : [],
                    LeftTime = (int)req.Result.LeftTime,
                    NpcHpInfo = req.Result.NpcHpInfo,
                    MultiRewardGoodsList = multiRewards,
                    ChallengeCount = isQuickClear ? 0 : challengeCount,
                    ArenaResult = arenaResult ?? arenaForgeResult,
                    SimulateTrainFightResult = SimulateTrainModule.BuildFightResult(
                        session.fight?.PreFight.PreFightData,
                        req.Result),
                    ReformFightResult = arenaForgeSpec is null ? ReformModule.RecordWin(session, req.Result) : null,
                    TRPGBossFightResult = trpgBossResult,
                }
            };

            if (isSuccessfulSettle && arenaResult is not null
                && session.fight?.PreFight.PreFightData.CardIds is { } acceptedCards)
            {
                TaskModule.RecordStageParticipation(session, checked((int)req.Result.StageId),
                    acceptedCards.Select(id => checked((int)id)).ToArray(), challengeCount);
            }
            if (isSuccessfulSettle)
                MaintainerActionModule.RecordFightWin(session, req.Result);
            session.TryTakeFightForSettle(unchecked((uint)req.Result.FightId));
            session.SendPush(new NotifyStageData() { StageList = new() { stageData } });
            if (isSuccessfulSettle && (isFirstClear || TableReaderV2.Parse<AscNet.Table.V2.share.fuben.experiment.ExperimentClaimTable>().Any(claim => claim.StageId == stageData.StageId)))
                AccountModule.PushNewlyFinishedExperiments(session, stageData.StageId);
            if (unlockStagesBefore is not null && unlockStagesAfter is not null)
            {
                foreach (object hiddenStageId in unlockStagesAfter)
                {
                    if (hiddenStageId is not int targetStageId || unlockStagesBefore.Contains(hiddenStageId))
                        continue;
                    session.SendPush(new NotifyUnlockHideStage { UnlockHideStage = targetStageId });
                }
            }
            if (simulateTrainArchiveRecord is not null)
                session.SendPush(simulateTrainArchiveRecord);
            StudyProgressModule.SendTeachingStageUpdate(session, stageData);
            SendMainLineLuosaitaSectionInfoIfCaptured(session, (int)req.Result.StageId);
            if (updatedRepeatChallenge)
                session.SendPush(RepeatChallengeModule.BuildExpChange(session.player));
            if (updatedTrial)
                session.SendPush(TrialModule.BuildLoginData(session.player));
            // Generic fights do not deduct ActionPoint; sweep and special-mode owners record their own costs.
            TaskModule.RecordStageClear(session, (int)responseStageId, challengeCount, 0, isFirstClear);
            GuideModule.CompleteOpenedGuideOnStageSettle(session, [req.Result.StageId, responseStageId]);
            if (isSuccessfulSettle)
                session.SendPush(WheelchairManualModule.BuildPayload(session, DateTimeOffset.UtcNow));
            session.SendResponse(fightSettleResponse, packet.Id);
        }

        private static IReadOnlyDictionary<int, StageTable> StagesById =>
            TableReaderV2.GetOrBuildIndex<StageTable, int>("StageId", static stage => stage.StageId);
        private static IReadOnlyDictionary<int, IReadOnlyList<StageLevelControlTable>> StageLevelControlsByStageId =>
            TableReaderV2.GetOrBuildLookup<StageLevelControlTable, int>("StageId", static control => control.StageId);
        private static IReadOnlyDictionary<int, RobotTable> RobotsById =>
            TableReaderV2.GetOrBuildIndex<RobotTable, int>("Id", static robot => robot.Id);

        private static StageTable? ResolveStageTable(uint stageId, out bool isCurrentStudyStage)
        {
            isCurrentStudyStage = CurrentClientStudyTables.TryGetStage(stageId, out StageTable currentStage);
            if (isCurrentStudyStage)
                return currentStage;
            return stageId <= int.MaxValue ? StagesById.GetValueOrDefault((int)stageId) : null;
        }

        internal static StageLevelControlTable? ResolveStageLevelControl(uint stageId, int playerLevel)
        {
            IReadOnlyList<StageLevelControlTable>? controls;
            if (!CurrentClientStudyTables.TryGetStageLevelControls(stageId, out controls))
            {
                if (stageId > int.MaxValue || !StageLevelControlsByStageId.TryGetValue((int)stageId, out controls))
                    return null;
            }
            if (controls.Count == 0)
                return null;
            StageLevelControlTable best = controls[0];
            int bestDiff = Math.Abs(playerLevel - best.MaxLevel);
            for (int i = 1; i < controls.Count; i++)
            {
                int diff = Math.Abs(playerLevel - controls[i].MaxLevel);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    best = controls[i];
                }
            }
            return best;
        }
        internal static bool IsStageUnlockEventForStage(int stageId, int eventId)
        {
            return stageId > 0
                && eventId > 0
                && eventId / 10 == stageId
                && KnownStageUnlockEventIds.Value.Contains(eventId);
        }

        internal static List<int> GrantUnlockEventsForStages(AscNet.Common.Database.Stage stage, IEnumerable<StageTable> stages)
        {
            List<object> before = BuildUnlockedHideStages(stage);
            stage.UnlockEvents ??= new();
            bool addedAny = false;
            foreach (StageTable row in stages)
            {
                foreach (int eventId in row.UnlockEventId)
                {
                    if (eventId > 0 && stage.UnlockEvents.Add(eventId))
                        addedAny = true;
                }
                if (ProducedUnlockEventsByStageId.Value.TryGetValue(row.StageId, out int[]? produced))
                {
                    foreach (int eventId in produced)
                    {
                        if (stage.UnlockEvents.Add(eventId))
                            addedAny = true;
                    }
                }
            }
            if (!addedAny)
                return [];

            return BuildUnlockedHideStages(stage)
                .OfType<int>()
                .Where(stageId => !before.Contains(stageId))
                .ToList();
        }

        internal static List<object> BuildUnlockedHideStages(Stage? stage)
        {
            List<object> unlockedStages = new();
            if (stage?.UnlockEvents is not { Count: > 0 } events)
                return unlockedStages;

            // Hidden-event grants and ordinary stage prerequisites are separate client gates.
            foreach (StageTable target in HiddenStageUnlockTargets.Value)
            {
                bool eventUnlocked = true;
                foreach (int eventId in target.UnlockEventId)
                {
                    if (eventId > 0 && !events.Contains(eventId))
                    {
                        eventUnlocked = false;
                        break;
                    }
                }
                if (eventUnlocked)
                    unlockedStages.Add(target.StageId);
            }

            return unlockedStages;
        }

        private static RobotTable? ResolveRobotTable(int robotId, bool isCurrentStudyStage)
        {
            if (isCurrentStudyStage)
                return CurrentClientStudyTables.TryGetRobot(robotId, out RobotTable currentRobot) ? currentRobot : null;

            return RobotsById.GetValueOrDefault(robotId);
        }

        private static bool IsMainLine2AchievementStage(uint stageId)
        {
            return MainLine2AchievementStageIds.Value.Contains(stageId);
        }

        private static bool IsAuthorizedFightSettle(Session session, FightSettleResult result)
        {
            return session.fight is { } fight
                && result.FightId >= int.MinValue
                && result.FightId <= uint.MaxValue
                && fight.FightId == unchecked((uint)result.FightId)
                && fight.PreFight.PreFightData.StageId == result.StageId;
        }

        private static uint ResolveFightSettleStageId(Session session, FightSettleRequest req)
        {
            uint speedrunStageId = session.fight?.PreFight.PreFightData.SpeedrunStageId ?? 0;
            return speedrunStageId != 0 ? speedrunStageId : req.Result.StageId;
        }

        private static FightSettleResponse BuildFailedFightSettleResponse(uint stageId, FightSettleRequest req)
        {
            return new FightSettleResponse
            {
                Code = 0,
                Settle = new()
                {
                    IsWin = false,
                    StageId = stageId,
                    StarsMark = 0,
                    Achievement = 0,
                    RewardGoodsList = null!,
                    LeftTime = (int)req.Result.LeftTime,
                    NpcHpInfo = req.Result.NpcHpInfo,
                    MultiRewardGoodsList = null!,
                    ChallengeCount = 0
                }
            };
        }

        internal static StageDatum BuildFightSettleStageDatum(
            uint stageId,
            long starsMark,
            long achievement,
            List<long> bestCardIds,
            bool isQuickClear,
            StageDatum? previousStageData,
            int challengeCount = 1)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long today = TaskModule.CurrentDailyResetPeriod(now);
            long previousToday = previousStageData is not null
                && previousStageData.RefreshTime > 0
                && TaskModule.CurrentDailyResetPeriod(previousStageData.RefreshTime) == today
                ? previousStageData.PassTimesToday
                : 0;
            return new StageDatum
            {
                StageId = stageId,
                StarsMark = starsMark,
                Achievement = achievement,
                Passed = true,
                PassTimesToday = isQuickClear ? previousToday : previousToday + Math.Max(1, challengeCount),
                PassTimesTotal = (previousStageData?.PassTimesTotal ?? 0) + (isQuickClear ? 0 : Math.Max(1, challengeCount)),
                BuyCount = previousStageData?.BuyCount ?? 0,
                Score = previousStageData?.Score ?? 0,
                LastPassTime = isQuickClear ? (previousStageData?.LastPassTime ?? 0) : now,
                RefreshTime = isQuickClear ? (previousStageData?.RefreshTime ?? 0) : now,
                CreateTime = previousStageData is not null && previousStageData.CreateTime > 0 ? previousStageData.CreateTime : now,
                BestRecordTime = previousStageData?.BestRecordTime ?? 0,
                LastRecordTime = previousStageData?.LastRecordTime ?? 0,
                BestCardIds = isQuickClear
                    ? (previousStageData?.BestCardIds ?? [])
                    : (bestCardIds.Count > 0 ? bestCardIds : (previousStageData?.BestCardIds ?? [])),
                LastCardIds = isQuickClear
                    ? (previousStageData?.LastCardIds ?? [])
                    : bestCardIds
            };
        }

        private static void SendMainLineLuosaitaSectionInfoIfCaptured(Session session, int stageId)
        {
            if (!MainLineLuosaitaPayloadFactory.TryBuildStageProgressSectionInfo(stageId, out MainLineLuosaitaSectionInfo sectionInfo))
                return;

            session.SendPush(new NotifyMainLineLuosaitaSectionInfo
            {
                SectionInfo = sectionInfo
            });
        }
        private static int GetStageTeamExp(StageTable stageTable, bool isFirstClear)
        {
            int stageExp = stageTable.TeamExp ?? 0;
            if (isFirstClear)
            {
                return stageTable.FirstTeamExp ?? stageExp;
            }

            return stageExp;
        }

        private static int GetStageCardExp(StageTable stageTable, bool isFirstClear)
        {
            int stageExp = stageTable.CardExp ?? 0;
            if (isFirstClear)
            {
                return stageTable.FirstCardExp ?? stageExp;
            }

            return stageExp;
        }
        private static bool TryReadProtocolInteger(object? value, out int result)
        {
            switch (value)
            {
                case sbyte typed:
                    result = typed;
                    return true;
                case byte typed:
                    result = typed;
                    return true;
                case short typed:
                    result = typed;
                    return true;
                case ushort typed:
                    result = typed;
                    return true;
                case int typed:
                    result = typed;
                    return true;
                case uint typed when typed <= int.MaxValue:
                    result = (int)typed;
                    return true;
                case long typed when typed is >= int.MinValue and <= int.MaxValue:
                    result = (int)typed;
                    return true;
                case ulong typed when typed <= int.MaxValue:
                    result = (int)typed;
                    return true;
                default:
                    result = 0;
                    return false;
            }
        }
    }
}
