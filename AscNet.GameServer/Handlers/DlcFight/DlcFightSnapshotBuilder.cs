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
/// - <c>RepLevel.ActorRepList</c> MUST be non-null with an empty inner list (<c>[ [] ]</c>) on both initial entry
///   and FinalRanking stage switches so UUID 1 does not collide in <c>XActorGroup.Add</c>.
/// - <c>ServerControllerData</c> MUST use <c>Id = 15, PlayerId = 0</c>; player controllers use <c>Id = 1..N</c>.
/// </summary>
internal static class DlcFightSnapshotBuilder
{
    internal const int LevelEnterTypeNormal = 1;
    internal const int LevelEnterTypeSwitchLevel = 2;
    internal const byte MasterControllerId = 1;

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
                NpcList = new List<DlcRoomWorldNpcData> { p.NpcData }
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

    /// <summary>
    /// 7.0 <c>RepFight</c> (12 positional keys): [Time, UpdateTimeEnable, IsFinished, IsSettled,
    /// FloatConfigDict, ResultData, TrialCurNpcPos, TrialNpcAddMode, InitialQuests, NavPoints, Links, FightTimeScale].
    /// </summary>
    internal static byte[] BuildFightSerializeData(DlcFightWorldData worldData, float fightTime = 0f)
    {
        var resultData = new DlcFightRepResultData
        {
            WorldData = worldData
        };
        foreach (var p in worldData.Players)
        {
            int pid = unchecked((int)p.Id);
            resultData.PlayerData[pid] = new DlcFightResultPlayerData { PlayerId = pid };
        }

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
        writer.WriteRaw(MessagePackSerializer.Serialize(resultData)); // [5] ResultData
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

    /// <summary>
    /// 7.0 <c>RepLevel</c> (12 positional keys): [LevelId, ControllerRepList, ActorRepList ([[]]),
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
            WriteRepController(
                ref writer,
                levelId,
                isMaster: p.ControllerId == MasterControllerId,
                id: p.ControllerId,
                playerId: unchecked((int)viewerPlayerId),
                incId: 0,
                alive: true,
                name: p.Name);
        }

        // [2] XRpcActorReplicateList: non-null with empty inner list so InitLevelMasterControl creates UUID 1 cleanly.
        writer.WriteArrayHeader(1);
        writer.WriteArrayHeader(0);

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
}
