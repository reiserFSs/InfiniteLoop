using System.Buffers;
using System.Globalization;
using AscNet.Common.MsgPack;
using AscNet.Common.MsgPack.DlcFight;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers.BigWorld;
using AscNet.Table.V2.share.statussyncfight;
using MessagePack;

namespace AscNet.GameServer.Handlers.DlcFight;

/// <summary>
/// Builds authoritative 7.0 Relink <see cref="DlcFightWorldData"/>, <c>RepFight</c>, <c>RepLevel</c>,
/// and <c>RpcPlayerSwitchLevelNotify</c> payloads.
/// Key 7.0 invariants:
/// - Host receives <c>IsLocalDebug = true</c> so <c>XLevel.InitLevelMasterControl</c> spawns <c>XLevelProcess</c> (UUID 1)
///   and the 9 Relink gameplay actors; Guests receive <c>IsLocalDebug = false</c>.
/// - <c>XLevel.PostInit</c> skips creating <c>XSceneObjectManager</c> and <c>XDecisionClusterManager</c> when
///   <c>Fight.IsOnline == true</c>, so <c>RepLevel.ActorRepList</c> MUST pre-seed both under <c>MasterControllerId</c> (1)
///   (UUID 17 &amp; 33) and advance Master's <c>RepController.IncId = 2</c> so <c>LoadLevelConfigGroup</c> succeeds
///   and UUID 1 remains free for <c>XLevelProcess</c> on both initial entry and FinalRanking stage switches.
/// - <c>ServerControllerData</c> MUST use <c>Id = 15, PlayerId = 0</c>; player controllers use <c>Id = 1..N</c>.
/// </summary>
internal static class DlcFightSnapshotBuilder
{
    internal const int LevelEnterTypeNormal = 1;
    internal const int LevelEnterTypeSwitchLevel = 2;
    internal const byte MasterControllerId = 1;

    // XController.GenerateUUID packs (incId << 4) | controllerId; seeding both online-only level managers
    // under MasterControllerId (1) uses IncId 1..2 -> UUID 17 & 33, leaving UUID 1 free for XLevelProcess
    // and starting Host's runtime GenerateUUID sequence at (3 << 4) | 1 = 49.
    internal const int SceneObjectManagerIncId = 1;
    internal const int DecisionClusterManagerIncId = 2;
    internal const int InitialMasterControllerIncId = DecisionClusterManagerIncId;
    internal const int SceneObjectManagerUuid = (SceneObjectManagerIncId << 4) | MasterControllerId;         // 17
    internal const int DecisionClusterManagerUuid = (DecisionClusterManagerIncId << 4) | MasterControllerId; // 33

    // Engine start-up payloads (non-nil required by 7.0 XSceneObjectManager / XDecisionClusterManager / XActor.DeserializeOther).
    private static readonly byte[] EmptyComponentListBytes = BigWorldModule.Pack((ref MessagePackWriter w) => w.WriteArrayHeader(0));
    private static readonly byte[] EmptySceneObjectManagerBytes = BigWorldModule.Pack((ref MessagePackWriter w) =>
    {
        w.WriteArrayHeader(1);
        w.WriteArrayHeader(0); // RepSceneObjectManager.SceneObjectUuids = []
    });
    private static readonly byte[] EmptyDecisionClusterManagerBytes = BigWorldModule.Pack((ref MessagePackWriter w) =>
    {
        w.WriteArrayHeader(3);
        w.WriteMapHeader(0); // Clusters = {}
        w.WriteMapHeader(0); // ClusterIdMap = {}
        w.Write(0);          // RequestFactoryType = 0 (Npc)
    });

    private static readonly Lazy<List<FightConfigTable>> FightConfig = new(() => TableReaderV2.Parse<FightConfigTable>());

    internal static DlcFightWorldData BuildWorldDataForPeer(DlcFightSession fight, byte targetControllerId)
    {
        bool isHost = targetControllerId == MasterControllerId;
        var players = new List<DlcFightWorldPlayerData>(fight.Participants.Count);
        var playerSeeds = new Dictionary<int, int>(fight.Participants.Count);

        foreach (var p in fight.Participants.OrderBy(x => x.ControllerId))
        {
            long wirePlayerId = fight.ResolvePlayerIdForViewer(p.ControllerId, targetControllerId);
            int seedKey = unchecked((int)wirePlayerId);
            playerSeeds[seedKey] = p.Seed;

            players.Add(new DlcFightWorldPlayerData
            {
                Id = wirePlayerId,
                Name = p.Name,
                Master = p.ControllerId == MasterControllerId,
                IsLeader = p.IsLeader,
                CurNpcPos = 0,
                HeadPortraitId = p.HeadPortraitId,
                HeadFrameId = p.HeadFrameId,
                OriginalLeaderId = fight.ResolvePlayerIdForViewer(MasterControllerId, targetControllerId),
                NpcList = new List<DlcRoomWorldNpcData> { BuildFightWorldNpcData(p.NpcData) }
            });
        }

        DlcRelinkWorldFinalRankingData? finalRankingData = null;
        if (fight.SubMode == DlcRelinkModule.RoomSubModeRank && fight.FinalRankingNodes.Count > 0)
        {
            finalRankingData = new DlcRelinkWorldFinalRankingData
            {
                ChallengeRankId = fight.ChallengeRankId,
                NodeOrder = fight.FinalRankingNodes
                    .OrderBy(n => n.OrderIndex)
                    .Select(n => new DlcRelinkFinalRankingNode
                    {
                        NodeId = n.NodeId,
                        LevelId = n.LevelId,
                        OrderIndex = n.OrderIndex
                    })
                    .ToList()
            };
        }

        return new DlcFightWorldData
        {
            Online = true,
            RoomId = fight.RoomId,
            WorldId = fight.WorldId,
            LevelId = fight.CurrentLevelId,
            MissionId = 0,
            ReviveId = 0,
            IsTeaching = fight.CurrentLevelId == DlcRelinkModule.GetTeachingLevelId(),
            IsLocalDebug = isHost,
            WorldType = DlcRelinkModule.DlcWorldTypeRelink,
            ServerControllerSeed = fight.ServerSeed,
            PlayerSeeds = playerSeeds,
            OpenRpcMerge = false,
            IsSingleOnline = false,
            Players = players,
            FinalRankingData = finalRankingData
        };
    }

    private static DlcRoomWorldNpcData BuildFightWorldNpcData(DlcRoomWorldNpcData? src)
    {
        if (src is null)
            return new DlcRoomWorldNpcData();

        bool hasBuildInputs = src.TalentTreeData is not null || src.RelinkEquips is { Count: > 0 };
        Dictionary<int, int> magicId2Level = hasBuildInputs
            ? DlcFightRelinkAttribs.ComputeBornMagicLevels(src)
            : (src.MagicId2Level is { Count: > 0 } existing
                ? new Dictionary<int, int>(existing)
                : new Dictionary<int, int>());

        return new DlcRoomWorldNpcData
        {
            Id = src.Id,
            Level = src.Level,
            Character = src.Character,
            MagicId2Level = magicId2Level,
            RelinkEquips = src.RelinkEquips,
            RelinkEquLevel = src.RelinkEquLevel,
            RelinkTalentScore = src.RelinkTalentScore,
            TalentTreeData = src.TalentTreeData,
            FinalRankingId = src.FinalRankingId,
            FinalRankingScore = src.FinalRankingScore
        };
    }

    /// <summary>
    /// 7.0 <c>RepFight</c> (12 positional keys): [Time, UpdateTimeEnable, IsFinished, IsSettled,
    /// FloatConfigDict, ResultData, TrialCurNpcPos, TrialNpcAddMode, InitialQuests, NavPoints, Links, FightTimeScale].
    /// </summary>
    internal static byte[] BuildFightSerializeData(
        DlcFightWorldData worldData,
        float fightTime = 0f,
        string? fightUid = null)
    {
        List<FightConfigTable> gravity = FightConfig.Value
            .Where(row => row.Type == "float" && (row.Key == "JumpGravity" || row.Key == "FreeFallGravity"))
            .ToList();

        ArrayBufferWriter<byte> buffer = new();
        MessagePackWriter writer = new(buffer);
        writer.WriteArrayHeader(12);
        writer.Write(fightTime);      // [0] Time
        writer.Write(false);          // [1] UpdateTimeEnable
        writer.Write(false);          // [2] IsFinished
        writer.Write(false);          // [3] IsSettled
        writer.WriteMapHeader(gravity.Count); // [4] FloatConfigDict
        foreach (FightConfigTable row in gravity)
        {
            writer.Write(row.Key);
            writer.Write(float.Parse(row.Value, CultureInfo.InvariantCulture));
        }
        WriteRepResultData(ref writer, worldData, fightUid); // [5] ResultData
        writer.Write(0);              // [6] TrialCurNpcPos
        writer.Write(0);              // [7] TrialNpcAddMode
        // [8] RepInitialQuests: [ [], [] ]
        writer.WriteArrayHeader(2);
        writer.WriteArrayHeader(0);
        writer.WriteArrayHeader(0);
        // [9] ExistingNavPoints: [ [], [], [] ]
        writer.WriteArrayHeader(3);
        for (int i = 0; i < 3; i++)
            writer.WriteArrayHeader(0);
        // [10] ExistingLinks: [ [], [] ]
        writer.WriteArrayHeader(2);
        for (int i = 0; i < 2; i++)
            writer.WriteArrayHeader(0);
        writer.WriteNil();            // [11] FightTimeScale
        writer.Flush();
        return buffer.WrittenMemory.ToArray();
    }

    // 7.0 MessagePack-CSharp AOT formatters (XDlcFightResultDataFormatter / XDlcFightResultPlayerDataFormatter)
    // unconditionally overwrite every field on the newly constructed object with stack locals initialized to null,
    // clobbering .ctor()-allocated collections whenever their map keys are omitted. Emit all 24 / 15 keys explicitly
    // so CustomData, NpcSettleInfos, BossSettlementData, etc. stay non-null during XFightResult.RecordCustomData & Settle.
    private static void WriteRepResultData(ref MessagePackWriter writer, DlcFightWorldData worldData, string? fightUid)
    {
        writer.WriteMapHeader(24);

        writer.Write("IsPlayerWin");
        writer.Write(false);

        writer.Write("FinishTime");
        writer.Write(0);

        writer.Write("ChapterId");
        writer.Write(0);

        writer.Write("WorldData");
        writer.WriteRaw(MessagePackSerializer.Serialize(worldData));

        writer.Write("PlayerData");
        writer.WriteMapHeader(worldData.Players.Count);
        foreach (var p in worldData.Players)
        {
            int pid = unchecked((int)p.Id);
            BigWorldXRpc.WriteInt(ref writer, pid);
            WriteRepResultPlayerData(ref writer, pid);
        }

        writer.Write("ReJoinWorldExpireTime");
        writer.WriteMapHeader(0);

        writer.Write("StartFightTime");
        writer.Write(0L);

        writer.Write("SettleTime");
        writer.Write(0L);

        writer.Write("LeftTime");
        writer.Write(0);

        writer.Write("SettleState");
        writer.Write(0);

        writer.Write("AliveInFightPlayerIds");
        writer.WriteArrayHeader(0);

        writer.Write("RemainBeforeSettlePlayerIds");
        writer.WriteArrayHeader(0);

        writer.Write("NpcSettleInfos");
        writer.WriteMapHeader(0);

        writer.Write("CustomData");
        writer.WriteMapHeader(0);

        writer.Write("DlcMatchServerNodeId");
        writer.Write(string.Empty);

        writer.Write("FightUid");
        writer.Write(fightUid ?? string.Empty);

        writer.Write("RoomData");
        writer.Write(ReadOnlySpan<byte>.Empty);

        writer.Write("RoomId");
        writer.Write(worldData.RoomId ?? string.Empty);

        writer.Write("PlayerSourceRoomIds");
        writer.WriteMapHeader(0);

        writer.Write("OpenCheatDetector");
        writer.Write(false);

        writer.Write("RecordDataDict");
        writer.WriteMapHeader(0);

        writer.Write("AutoChessCheckData");
        writer.WriteNil();

        writer.Write("Theatre6CheckData");
        writer.WriteNil();

        writer.Write("ArenaChallengeCheckData");
        writer.WriteNil();
    }

    private static void WriteRepResultPlayerData(ref MessagePackWriter writer, int playerId)
    {
        writer.WriteMapHeader(15);

        writer.Write("PlayerId");
        BigWorldXRpc.WriteInt(ref writer, playerId);

        writer.Write("Level");
        writer.Write(0);

        writer.Write("IsWin");
        writer.Write(false);

        writer.Write("IsSettled");
        writer.Write(false);

        writer.Write("SettleTime");
        writer.Write(0);

        writer.Write("DeathCount");
        writer.Write(0);

        writer.Write("HitHurt");
        writer.Write(0L);

        writer.Write("ResurrectionCount");
        writer.Write(0);

        writer.Write("ResurrectionPlayerCount");
        writer.Write(0);

        writer.Write("State");
        writer.Write(0);

        writer.Write("HealthPercentage");
        writer.Write(0);

        writer.Write("BossSettlementData");
        writer.WriteMapHeader(0);

        writer.Write("UnlockBadge");
        writer.WriteArrayHeader(0);

        writer.Write("MultiplayerResultPlayerData");
        writer.WriteNil();

        writer.Write("RelinkResultData");
        writer.WriteNil();
    }

    /// <summary>
    /// 7.0 <c>RepLevel</c> (12 positional keys): [LevelId, ControllerRepList, ActorRepList ([XSceneObjectManager, XDecisionClusterManager]),
    /// ServerControllerData (Id=15, PlayerId=0), MasterControllerId (1), SubModulesData ([]),
    /// LevelEnterType, LevelTimeScale, NpcTimeScale, NpcTimeScaleWhiteList, LevelTime, RelinkElapsedTime].
    /// </summary>
    internal static byte[] BuildLevelSerializeData(
        DlcFightSession fight,
        byte targetControllerId,
        int levelId,
        int levelEnterType,
        float levelTime = 0f,
        float relinkElapsedTime = 0f)
    {
        var activeParticipants = fight.Participants
            .Where(p => !p.HasLeft)
            .OrderBy(p => p.ControllerId)
            .ToList();

        ArrayBufferWriter<byte> buffer = new();
        MessagePackWriter writer = new(buffer);
        writer.WriteArrayHeader(12);
        BigWorldXRpc.WriteInt(ref writer, levelId); // [0] LevelId

        // [1] ControllerRepList
        writer.WriteArrayHeader(activeParticipants.Count);
        foreach (var p in activeParticipants)
        {
            long viewerPlayerId = fight.ResolvePlayerIdForViewer(p.ControllerId, targetControllerId);
            bool isMaster = p.ControllerId == MasterControllerId;
            WriteRepController(
                ref writer,
                levelId,
                isMaster: isMaster,
                id: p.ControllerId,
                playerId: unchecked((int)viewerPlayerId),
                incId: isMaster ? InitialMasterControllerIncId : 0,
                alive: true,
                name: p.Name);
        }

        // [2] XRpcActorReplicateList: seed online-only managers (XSceneObjectManager + XDecisionClusterManager);
        // XLevelProcess (UUID 1) stays unseeded so InitLevelMasterControl creates it without collision.
        writer.WriteArrayHeader(1);
        writer.WriteArrayHeader(2);
        WriteOnlineLevelManagerReplicate(
            ref writer,
            actorTypeName: "XSceneObjectManager",
            content: EmptySceneObjectManagerBytes,
            levelId: levelId,
            actorUuid: SceneObjectManagerUuid,
            controllerIncId: SceneObjectManagerIncId);
        WriteOnlineLevelManagerReplicate(
            ref writer,
            actorTypeName: "XDecisionClusterManager",
            content: EmptyDecisionClusterManagerBytes,
            levelId: levelId,
            actorUuid: DecisionClusterManagerUuid,
            controllerIncId: DecisionClusterManagerIncId);

        // [3] ServerControllerData (Id = 15, PlayerId = 0)
        WriteRepController(
            ref writer,
            levelId,
            isMaster: false,
            id: DlcFightXRpcCodec.ServerControllerId,
            playerId: 0,
            incId: 0,
            alive: true,
            name: null);

        BigWorldXRpc.WriteInt(ref writer, MasterControllerId); // [4] MasterControllerId
        writer.WriteArrayHeader(0);                           // [5] SubModulesData
        BigWorldXRpc.WriteInt(ref writer, levelEnterType);    // [6] LevelEnterType (1=Normal, 2=SwitchLevel)
        writer.WriteNil();                                    // [7] LevelTimeScale
        writer.WriteNil();                                    // [8] NpcTimeScale
        writer.WriteArrayHeader(0);                           // [9] NpcTimeScaleWhiteList
        writer.Write(levelTime);                              // [10] LevelTime
        writer.Write(relinkElapsedTime);                      // [11] RelinkElapsedTime
        writer.Flush();
        return buffer.WrittenMemory.ToArray();
    }

    /// <summary>
    /// Builds <c>RpcPlayerSwitchLevelNotify</c> args:
    /// [0] ControllerId, [1] TargetLevelId, [2] NpcTravelInfos ([]), [3] LevelData (RepLevel),
    /// [4] RpcControllerLeaveLevel ([oldLevelId, ctrlId]), [5] RpcControllerEnterLevel ([targetLevelId, ctrlId]).
    /// </summary>
    internal static byte[] BuildSwitchLevelNotifyArgs(
        byte controllerId,
        int oldLevelId,
        int targetLevelId,
        byte[] levelSerializeData)
    {
        return BigWorldModule.Pack((ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(6);
            BigWorldXRpc.WriteInt(ref w, controllerId);
            BigWorldXRpc.WriteInt(ref w, targetLevelId);
            w.WriteArrayHeader(0); // NpcTravelInfos (empty; Relink spawns fresh per-stage team via CreateTeamPlayerNpcs)
            w.Write(levelSerializeData);
            w.WriteArrayHeader(2);
            BigWorldXRpc.WriteInt(ref w, oldLevelId);
            BigWorldXRpc.WriteInt(ref w, controllerId);
            w.WriteArrayHeader(2);
            BigWorldXRpc.WriteInt(ref w, targetLevelId);
            BigWorldXRpc.WriteInt(ref w, controllerId);
        });
    }

    private static void WriteRepController(
        ref MessagePackWriter writer,
        int levelId,
        bool isMaster,
        int id,
        int playerId,
        int incId,
        bool alive,
        string? name)
    {
        writer.WriteArrayHeader(7);
        BigWorldXRpc.WriteInt(ref writer, levelId);
        writer.Write(isMaster);
        BigWorldXRpc.WriteInt(ref writer, id);
        BigWorldXRpc.WriteInt(ref writer, playerId);
        BigWorldXRpc.WriteInt(ref writer, incId);
        writer.Write(alive);
        if (name is null)
            writer.WriteNil();
        else
            writer.Write(name);
    }

    private static void WriteOnlineLevelManagerReplicate(
        ref MessagePackWriter writer,
        string actorTypeName,
        byte[] content,
        int levelId,
        int actorUuid,
        int controllerIncId)
    {
        writer.WriteArrayHeader(10);
        writer.Write(actorTypeName);                        // [0] ActorType
        writer.Write(content);                              // [1] Content (non-nil MsgPack bytes)
        writer.Write(MasterControllerId);                   // [2] ControllerId = 1
        BigWorldXRpc.WriteInt(ref writer, levelId);         // [3] LevelId (matches RepLevel.LevelId)
        writer.Write(true);                                 // [4] IsAI
        BigWorldXRpc.WriteInt(ref writer, actorUuid);       // [5] ActorUUID ((incId << 4) | 1)
        writer.Write(0);                                    // [6] ParentUUID
        writer.Write(EmptyComponentListBytes);              // [7] Components (non-nil empty list 0x90)
        BigWorldXRpc.WriteInt(ref writer, controllerIncId); // [8] ControllerIncId
        writer.Write(0);                                    // [9] PlayerId
    }
}
