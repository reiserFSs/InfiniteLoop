using System.Buffers;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.P2P;
using AscNet.Table.V2.share.bigworld.common.photograph;
using AscNet.Table.V2.share.statussyncfight;
using AscNet.Table.V2.share.statussyncfight.level.sceneconfig;
using MessagePack;

namespace AscNet.GameServer.Handlers.BigWorld
{
    // Engine mode (temporary experiment switch, see README "BigWorld engine mode"):
    //   ASCNET_BIGWORLD_ENGINE=offline    -> WorldData.Online=false, no FightData/LevelData (client-hosted engine).
    //   ASCNET_BIGWORLD_ENGINE=online-min -> (default) Online=true/IsSingleOnline=true with a generated RepFight and
    //                                        minimal RepLevel; AscNet answers the StatusSync XRpc channel.
    internal static partial class BigWorldModule
    {
        private const string EngineVariable = "ASCNET_BIGWORLD_ENGINE";
        // RepController ids (retail LevelData: player controller 1 is master, server controller 15).
        private const int MasterControllerId = BigWorldXRpc.PlayerControllerId;

        internal static bool IsOnline => ResolveEngineMode() == "online-min";

        private static string ResolveEngineMode()
        {
            string? value = Environment.GetEnvironmentVariable(EngineVariable);
            if (string.IsNullOrWhiteSpace(value) || value.Equals("online-min", StringComparison.OrdinalIgnoreCase))
                return "online-min";
            if (value.Equals("offline", StringComparison.OrdinalIgnoreCase))
                return "offline";
            throw new InvalidOperationException($"{EngineVariable}={value} is not supported; use 'offline' or 'online-min'.");
        }

        private static readonly Lazy<List<FightConfigTable>> FightConfig = new(() => TableReaderV2.Parse<FightConfigTable>());

        internal static readonly Lazy<Dictionary<int, string>> PhotographPoseActions = new(() =>
        {
            Dictionary<int, string> map = new();
            foreach (BigWorldPhotographActionsTable row in TableReaderV2.Parse<BigWorldPhotographActionsTable>())
            {
                if (row.Id > 0 && !string.IsNullOrWhiteSpace(row.AnimationName))
                    map[row.Id] = row.AnimationName;
            }
            return map;
        });

        internal static readonly Lazy<int> DefaultPhotographIdleActionId = new(() =>
            PhotographPoseActions.Value
                .Where(kv => string.Equals(kv.Value, "Stand1", StringComparison.Ordinal))
                .OrderBy(kv => kv.Key)
                .Select(kv => kv.Key)
                .FirstOrDefault());

        #region EnterResultData

        private static BigWorldEnterResultData BuildEnterResultData(Session session, int worldId, int levelId,
            Theatre5DlcVector3? targetPos = null, Theatre5DlcVector3? targetRot = null, bool isMainline = false)
        {
            Player player = session.player;
            BigWorldPlayerState state = player.BigWorldState;
            int playerId = checked((int)player.PlayerData.Id);
            bool online = IsOnline;
            List<Theatre5WorldNpcData> npcs = isMainline
                ? BigWorldMainlineModule.BuildStageTeam(player, levelId)
                : BuildNpcList(player);
            int curNpcPos;
            if (isMainline)
            {
                curNpcPos = 0;
            }
            else
            {
                // The client indexes its team by CurNpcPos (XController.CurNpc): a stale position outside the team throws there.
                state.CurNpcPos = Math.Clamp(state.CurNpcPos, 0, Math.Max(0, npcs.Count - 1));
                curNpcPos = state.CurNpcPos;
            }

            bool openWorldPose = !isMainline && levelId == state.LastLevelId && state.InstLevelId == 0 && state.SubLevelId == 0 && state.LastPosition is not null;
            // A resumed instance spawns at its saved pose (an explicit transfer target wins).
            if (!isMainline && levelId == state.InstLevelId && targetPos is null)
            {
                targetPos = ToDlcVector(state.InstPosition);
                targetRot = state.InstRotationY is double yaw ? new Theatre5DlcVector3 { Y = (float)yaw } : null;
            }
            Theatre5WorldData world = new()
            {
                Online = online,
                RoomId = null!,
                WorldId = worldId,
                LevelId = levelId,
                WorldType = BigWorlds.Value[worldId].WorldType,
                IsSingleOnline = true,
                QuestData = isMainline ? new Theatre5DlcQuestInfo() : BigWorldQuestModule.BuildWorldQuestData(session),
                Players =
                [
                    new Theatre5WorldPlayerData
                    {
                        Id = playerId,
                        Master = true,
                        CurNpcPos = curNpcPos,
                        Name = player.PlayerData.Name,
                        NpcList = npcs,
                        BornData = new Theatre5WorldPlayerBornData
                        {
                            Position = openWorldPose ? ToDlcVector(state.LastPosition) : targetPos,
                            EulerAngles = openWorldPose
                                ? new Theatre5DlcVector3 { Y = (float)(GetRotationY(state) ?? 0D) }
                                : targetRot,
                            LastLevelId = isMainline ? levelId : state.LastLevelId,
                            LastWorldId = isMainline ? worldId : state.LastWorldId
                        }
                    }
                ]
            };

            (BigWorldVector3 Position, double? RotationY)? spawnPose = isMainline ? LevelPose(levelId) : null;
            session.BigWorldFightStartedAt = DateTime.UtcNow;
            return new BigWorldEnterResultData
            {
                WorldData = world,
                FightData = online ? BuildRepFight(player, world, isMainline) : null,
                LevelData = online ? BuildRepLevel(session, levelId, npcs, spawnPose, curNpcPos) : null
            };
        }

        // The commandant NPC (BigWorldConfig PlayerMale/FemaleCharacterId) is the player's own avatar (retail IsPlayerSelf).
        internal static List<Theatre5WorldNpcData> BuildNpcList(Player player)
        {
            HashSet<int> commandantIds = [ConfigInt("PlayerMaleCharacterId"), ConfigInt("PlayerFemaleCharacterId")];
            List<Theatre5WorldNpcData> npcs = BigWorldCharacterModule.BuildWorldNpcList(player);
            foreach (Theatre5WorldNpcData npc in npcs)
                npc.IsPlayerSelf = npc.Character is { } character && commandantIds.Contains(character.Id);
            return BigWorldTrialTeam.Apply(player, npcs);
        }

        // AscNet policy: actor UUIDs follow the retail layout (sequence << 4 | server controller 15; XLevelProcess is 1).
        // Level managers take sequences 1..4, player team NPCs the sequences after them.
        internal const int ManagerSequenceCount = 4, LevelProcessUuid = 1;
        private static readonly byte[] EmptyComponentList = [0x90];
        // 7.0 XPlayer.Init component order (all 7 Deserialize methods accept nil snapshots).
        private static readonly byte[] PlayerComponentList = Pack((ref MessagePackWriter w) =>
        {
            string[] names =
            [
                "XPlayerOpLockComponent",
                "XPlayerComboAttackComponent",
                "XPlayerBreakPursuitComponent",
                "XPlayerPowerTimeComponent",
                "XPlayerPtRateComponent",
                "XPlayerHaru2ActionStateComponent",
                "XPlayerSuperQteComponent",
            ];
            w.WriteArrayHeader(names.Length);
            foreach (string name in names)
            {
                w.WriteArrayHeader(2);
                w.WriteNil();
                w.Write(name);
            }
        });
        internal static int ServerUuid(int sequence) => (sequence << 4) | BigWorldXRpc.ServerControllerId;
        internal static int PlayerNpcUuid(int index) => ServerUuid(ManagerSequenceCount + index + 1);
        // XGameplayManager's gameplay actor (manager sequence 4): parent of the scene objects the gameplay creates.
        internal static int GameplayUuid => ServerUuid(ManagerSequenceCount);

        // RepFight (7.0, 12 keys): [Time, UpdateTimeEnable, IsFinished, IsSettled, FloatConfigDict, ResultData,
        // TrialCurNpcPos, TrialNpcAddMode, InitialQuests, ExistingNavPoints (3 lists), ExistingLinks (2 lists), FightTimeScale].
        private static byte[] BuildRepFight(Player player, Theatre5WorldData world, bool isMainline = false)
        {
            int playerId = world.Players[0].Id;
            ArrayBufferWriter<byte> buffer = new();
            MessagePackWriter writer = new(buffer);
            writer.WriteArrayHeader(12);
            writer.Write(0F); // Time: the snapshot is the fight start.
            writer.Write(false); // UpdateTimeEnable
            writer.Write(false); // IsFinished
            writer.Write(false); // IsSettled
            // FloatConfigDict: FightConfig float rows for the EGravityType values (Jump, FreeFall) -> "<Type>Gravity".
            List<FightConfigTable> gravity = FightConfig.Value
                .Where(row => row.Type == "float" && (row.Key == "JumpGravity" || row.Key == "FreeFallGravity"))
                .ToList();
            writer.WriteMapHeader(gravity.Count);
            foreach (FightConfigTable row in gravity)
            {
                writer.Write(row.Key);
                writer.Write(float.Parse(row.Value, System.Globalization.CultureInfo.InvariantCulture));
            }
            writer.WriteRaw(MessagePackSerializer.Serialize(new Theatre5DlcFightResultData
            {
                WorldData = world,
                PlayerData = { [playerId] = new Theatre5DlcFightResultPlayerData { PlayerId = playerId } }
            }));
            // TrialCurNpcPos: XController.InitCurNpcPos [DUMP48 0x1B033F0] takes the controlled position from here when
            // TrialNpcAddMode != 0 (else from WorldData CurNpcPos); a position outside the team made CurNpc throw KeyNotFound
            // in the client (live 20:05 log), so it is always the controlled member's index.
            writer.Write(isMainline || player.BigWorldState.TrialAddMode == 0 ? 0 : player.BigWorldState.CurNpcPos);
            writer.Write(isMainline ? 0 : player.BigWorldState.TrialAddMode); // TrialNpcAddMode: ETrialNpcAddMode
            BigWorldXRpc.WriteValue(ref writer, isMainline ? new object[] { Array.Empty<object>(), Array.Empty<int>() } : BigWorldQuestModule.BuildRepInitialQuests(player));
            writer.WriteArrayHeader(3);
            for (int i = 0; i < 3; i++)
                writer.WriteArrayHeader(0);
            writer.WriteArrayHeader(2);
            for (int i = 0; i < 2; i++)
                writer.WriteArrayHeader(0);
            writer.WriteNil(); // FightTimeScale (7.0 key 11)
            writer.Flush();
            return buffer.WrittenMemory.ToArray();
        }

        // XNpc replication: RepComponent list = [snapshot bin | nil, ComponentName] in engine order. XActor.DeserializeOther
        // creates each named component and deserializes a non-nil snapshot; components whose formatter rejects nil must
        // carry one. Sources per AGENTS.md "BigWorld engine-default exception":
        //   state  - XNpcMoveComponent (saved position/facing)
        //   table  - XAttribComponent (DlcWorldAttrib row = Npc.AttribId), XFightScriptComponent (Npc.ScriptId),
        //            XPartComponent (Part rows)
        //   engine default - every other snapshot below: identical for every fresh spawn of a player-controlled XNpc in
        //            retail replication; backstage team members carry only the components before the first ActiveOnly
        //            entry (16 components from XNpcFSMComponent through XNpcAudioComponent; XEnhancedInputComponent has
        //            no client AFightAddComponentHandler and is constructed locally).
        //            Listing the rest with nil crashes the client's replicate path (XVarComponent rejects nil).
        private const string DefaultNpcFsmHex = "92c40993ff00c404930002c001";

        private static readonly (string Name, string? DefaultHex, bool ActiveOnly)[] NpcComponents =
        [
            ("XNpcFSMComponent", DefaultNpcFsmHex, false),
            ("XNpcTimeComponent", "95ca00000000ca00000000ca3f80000090c0", false),
            ("XAttribComponent", null, false),
            ("XNpcMoveComponent", null, false),
            // table: joint-hide counts from Npc.BornMagic (BuildModelSnapshot), not a constant.
            ("XNpcModelComponent", null, false),
            ("XEffectComponent", null, false),
            ("XBehaviorComponent", "960090808090948201010000000202000000800000", false),
            // ponytail: born-magic buffs (Npc.BornMagic) are not replicated; the engine starts with no buffs.
            ("XBuffComponent", "929000", false),
            ("XOnAirComponent", "93c200ca00000000", false),
            ("XFightScriptComponent", null, false),
            ("XNpcAnimatorComponent", null, false),
            ("XNpcColliderComponent", "91c2", false),
            ("XNpcNodeComponent", null, false),
            ("XNpcTriggerComponent", null, false),
            ("XNpcDeathComponent", "920000", false),
            ("XNpcAudioComponent", "91ca3f800000", false),
            ("XVarComponent", "93908080", true),
            ("XPartComponent", null, true),
            ("XThreatComponent", "95909090ca00000000c2", true),
            // 7.0 RepParalysisComponent [State, CustomEnterAnimation, GravityClosedByParalysis, IsExiting, SkipLoopAnimation, SkipExitAnimation] - engine default.
            ("XParalysisComponent", "9600c0c2c2c2c2", true),
            ("XFocusComponent", null, true),
            ("XSkillActionComponent", "9200c0", true),
            // 7.0 XSkillExtendBuffComponent: Serialize returns nil when empty; Deserialize returns on nil.
            ("XSkillExtendBuffComponent", null, true),
            // MsgPack nil (0xC0) inside a non-null snapshot avoids NRE in MessagePackBinary.IsNil while setting
            // _cacheProto = null so 7.0 XSkillComponent.Init / XNpcSkillComponent.Init load the NPC's default skills
            // and input templates from client tables (an empty "9190" RepSkillComponent skips table init).
            ("XSkillComponent", "c0", true),
            ("XNpcSkillComponent", "c0", true),
            ("XHitComponent", "9ec2c2c2c2c404930000c0c404930000c092ca00000000ca0000000093ca00000000ca00000000ca00000000c200008201800280c290", true),
            // 7.0 RepThrowComponent (built by BuildDefaultThrowSnapshot) - engine default.
            ("XThrowComponent", null, true),
            ("XProtectorComponent", "93908080", true),
            ("XNpcResilienceComponent", "9294c200ca000000000094c200ca0000000000", true),
            // 7.0 RepNpcReviveComponent (replaced XNpcRebootComponent): [ReviveType 0, ReviveId 0, GuardianAngels [], IsReviveSucceed false, SubReviveType -1].
            ("XNpcReviveComponent", "95000090c2ff", true),
            // 7.0 XRepCapabilityComponent [Capabilities []] - engine default.
            ("XCapabilityComponent", "9190", true),
            ("XNpcInputControlComponent", null, true),
            ("XNpcSearchTargetComponent", "920101", true),
            ("XNpcLockTargetComponent", null, true),
            ("XInputHandleComponent", null, true),
            ("XNpcFightInfoRecorderComponent", "9700ca00000000ca0000000000000000", true),
        ];
        private static readonly int BackstageComponentCount = Array.FindIndex(NpcComponents, c => c.ActiveOnly);
        private static readonly Lazy<Dictionary<int, AscNet.Table.V2.share.statussyncfight.npc.NpcTable>> DlcNpcs = new(() =>
            TableReaderV2.Parse<AscNet.Table.V2.share.statussyncfight.npc.NpcTable>().ToDictionary(r => r.Id));
        private static readonly Lazy<Dictionary<int, AscNet.Table.V2.share.statussyncfight.npc.NpcScriptInitTable>> NpcScriptInits = new(() =>
            TableReaderV2.Parse<AscNet.Table.V2.share.statussyncfight.npc.NpcScriptInitTable>().ToDictionary(r => r.Id));
        private static readonly Lazy<Dictionary<int, AscNet.Table.V2.share.statussyncfight.equip.EquipTable>> DlcEquips = new(() =>
            TableReaderV2.Parse<AscNet.Table.V2.share.statussyncfight.equip.EquipTable>().ToDictionary(r => r.Id));
        private static readonly Lazy<Dictionary<int, AscNet.Table.V2.share.statussyncfight.MagicTable>> FightMagics = new(() =>
            TableReaderV2.Parse<AscNet.Table.V2.share.statussyncfight.MagicTable>().ToDictionary(r => r.Id));
        private static readonly Lazy<Dictionary<int, int>> BuffMagics = new(() =>
            TableReaderV2.Parse<AscNet.Table.V2.share.statussyncfight.BuffTable>().ToDictionary(r => r.Id, r => r.Magic));

        // XRepNpcModelComponent.JointHideCountDict: hidden model joints -> hide count. HideJoint magics bump the count; the
        // engine runs them when Npc.BornMagic AddBuff magics add their buffs (Buff.Magic on add). Empty -> engine dict never
        // created -> [nil] (commandant). Retail parity: 3001 {Engine01,Engine02}, 3029 {SGHide}, 3031 {Chain}.
        // Level-instance DisableJointList (client ConfigGroup key 30; e.g. retail place 700004 EngineLeg) is not in LevelNpc.tsv.
        internal static Dictionary<string, int> HiddenJoints(AscNet.Table.V2.share.statussyncfight.npc.NpcTable config)
        {
            Dictionary<string, int> hidden = [];
            void Hide(int magicId)
            {
                if (!FightMagics.Value.TryGetValue(magicId, out var magic)) return;
                if (magic.Name == "HideJoint") hidden[magic.Level] = hidden.GetValueOrDefault(magic.Level) + 1;
            }
            foreach (int born in config.BornMagic.Where(id => id != 0).Distinct())
            {
                if (!FightMagics.Value.TryGetValue(born, out var magic)) continue;
                if (magic.Name == "AddBuff" && BuffMagics.Value.TryGetValue(int.Parse(magic.Level), out int buffMagic)) Hide(buffMagic);
                else Hide(born);
            }
            return hidden;
        }

        internal static byte[] BuildModelSnapshot(AscNet.Table.V2.share.statussyncfight.npc.NpcTable config) => Pack((ref MessagePackWriter w) =>
        {
            Dictionary<string, int> hidden = HiddenJoints(config);
            w.WriteArrayHeader(1);
            if (hidden.Count == 0) { w.WriteNil(); w.Flush(); return; }
            w.WriteMapHeader(hidden.Count);
            foreach ((string joint, int count) in hidden) { w.Write(joint); w.Write(count); }
            w.Flush();
        });
        private static readonly Lazy<ILookup<int, AscNet.Table.V2.share.statussyncfight.part.PartTable>> DlcParts = new(() =>
            TableReaderV2.Parse<AscNet.Table.V2.share.statussyncfight.part.PartTable>().ToLookup(r => r.Npc));
        private static readonly Lazy<Dictionary<int, AscNet.Table.V2.share.dlcworld.DlcWorldAttribTable>> DlcAttribs = new(() =>
            TableReaderV2.Parse<AscNet.Table.V2.share.dlcworld.DlcWorldAttribTable>().ToDictionary(r => r.Id));
        // DlcWorldAttrib's shipped column order is ENpcAttrib order (156 attributes in 7.0, verified against XDlcFightEnum.lua).
        private static readonly Lazy<(string Name, System.Reflection.PropertyInfo? Property)[]> AttribColumns = new(() =>
            File.ReadLines(JsonSnapshot.ResolvePath(AscNet.Table.V2.share.dlcworld.DlcWorldAttribTable.File)).First()
                .Split('\t').Skip(1)
                .Select(name => (name, typeof(AscNet.Table.V2.share.dlcworld.DlcWorldAttribTable).GetProperty(name)))
                .ToArray());
        private static readonly Lazy<Dictionary<string, int>> AttribIndexByName = new(() =>
        {
            Dictionary<string, int> map = new(StringComparer.Ordinal);
            var cols = AttribColumns.Value;
            for (int i = 0; i < cols.Length; i++)
                map[cols[i].Name] = i;
            return map;
        });

        internal static bool TryGetAttribIndex(string name, out int index) =>
            AttribIndexByName.Value.TryGetValue(name, out index);

        // Authoritative base value of an ENpcAttrib index for an Npc.tsv template from DlcWorldAttrib.tsv
        // (enlarged float speed columns are scaled by 1000 to match StatusSyncFight's integer representation).
        internal static int GetNpcBaseAttribValue(int npcTemplateId, int attribIndex)
        {
            var columns = AttribColumns.Value;
            if (attribIndex < 0 || attribIndex >= columns.Length
                || !DlcNpcs.Value.TryGetValue(npcTemplateId, out var fightNpc)
                || !DlcAttribs.Value.TryGetValue(fightNpc.AttribId, out var attrib))
                return 0;
            object? raw = columns[attribIndex].Property?.GetValue(attrib);
            return raw is double or float
                ? (int)Math.Round(Convert.ToDouble(raw) * 1000, MidpointRounding.AwayFromZero)
                : Convert.ToInt32(raw ?? 0);
        }

        private static readonly HashSet<int> CommandantNpcIds = BuildCommandantNpcIds();

        internal static bool IsCommandantNpc(int npcId) => CommandantNpcIds.Contains(npcId);

        private static HashSet<int> BuildCommandantNpcIds()
        {
            List<AscNet.Table.V2.share.bigworld.common.character.BigWorldCharacterTable> commandants = TableReaderV2
                .Parse<AscNet.Table.V2.share.bigworld.common.character.BigWorldCharacterTable>()
                .Where(r => r.IsCommandant == 1).ToList();
            HashSet<int> charIds = commandants.Select(r => r.Id).ToHashSet();
            HashSet<int> npcIds = commandants.Select(r => r.NpcId).ToHashSet();
            foreach (var mapped in TableReaderV2.Parse<AscNet.Table.V2.share.bigworld.common.character.BigWorldUniverseTypeNpcTable>())
                if (charIds.Contains(mapped.CharacterId))
                    npcIds.Add(mapped.NpcId);
            return npcIds;
        }

        // pose: where the team stands (level switch target); null = the saved open-world pose.
        internal static byte[] BuildNpcComponents(Player player, Theatre5WorldNpcData npc, int actorUuid, bool isBackstage,
            (BigWorldVector3 Position, double? RotationY)? pose = null)
        {
            AscNet.Table.V2.share.statussyncfight.npc.NpcTable config = DlcNpcs.Value.TryGetValue(npc.Id, out var row)
                ? row : throw new InvalidDataException($"BigWorld NPC {npc.Id} has no statussyncfight Npc row.");
            ArrayBufferWriter<byte> buffer = new();
            MessagePackWriter writer = new(buffer);
            // NPCs with NeedFightLogicType 1 (the commandants 3004/3005) run fight logic even backstage: XNpcMoveComponent
            // .ControllerMove and XNpc.SwitchOut -> AbortSkill call XNpcFSMComponent.IsNpcDoSkill, which dereferences
            // XSkillActionComponent [DUMP48 0x1D84540 get_NeedFightLogic 0x1D6C680; live log: actor NRE every frame +
            // RpcSwitchPlayerNpc NRE in SwitchOut]. They keep the full component list; other members use the 16-component
            // backstage layout.
            int baseCount = !isBackstage || config.NeedFightLogicType == 1 ? NpcComponents.Length : BackstageComponentCount;
            // 7.0 XNpc.Init (0x28226d9..0x2822705) adds XSkillBallChargeComponent when IsPlayer && SkillBallLayerCount >= 1.
            // Deserialize(null) throws NRE on proto.LayerCount, so emit RepSkillBallChargeComponent [LayerCount, nil].
            bool hasSkillBallCharge = config.SkillBallLayerCount >= 1;
            // 7.0 XNpc.Init (0x28224fa..0x282252d, 0x2822858..0x28228e3) adds XAIComponent, XStateTreeComponent, and
            // XNpcDecisionClusterComponent for fight NPCs with BaseNpcId > 0 and StateTreeId > 0.
            bool hasFightStateTree = baseCount == NpcComponents.Length
                && config.NeedFightLogicType == 1
                && config.BaseNpcId > 0
                && config.StateTreeId > 0;
            writer.WriteArrayHeader(baseCount + (hasSkillBallCharge ? 1 : 0) + (hasFightStateTree ? 3 : 0));
            foreach ((string name, string? defaultHex, _) in NpcComponents.Take(baseCount))
            {
                writer.WriteArrayHeader(2);
                byte[]? snapshot = name switch
                {
                    "XAttribComponent" => BuildAttribSnapshot(config.AttribId),
                    "XNpcMoveComponent" => BuildMoveSnapshot(pose ?? CurrentPose(player.BigWorldState)),
                    "XFightScriptComponent" => BuildFightScriptSnapshot(config.ScriptId),
                    "XNpcAnimatorComponent" => BuildAnimatorSnapshot(CommandantNpcIds.Contains(npc.Id)),
                    "XPartComponent" => BuildPartSnapshot(config, actorUuid),
                    "XNpcModelComponent" => BuildModelSnapshot(config),
                    "XThrowComponent" => DefaultThrowSnapshot,
                    _ => defaultHex is null ? null : Convert.FromHexString(defaultHex),
                };
                if (snapshot is null) writer.WriteNil(); else writer.Write(snapshot);
                writer.Write(name);
                if (hasFightStateTree && name == "XVarComponent")
                {
                    writer.WriteArrayHeader(2);
                    writer.Write(BuildAiComponentSnapshot(aiEnabled: true));
                    writer.Write("XAIComponent");
                }
            }
            if (hasSkillBallCharge)
            {
                writer.WriteArrayHeader(2);
                writer.Write(Pack((ref MessagePackWriter w) =>
                {
                    w.WriteArrayHeader(2);
                    BigWorldXRpc.WriteInt(ref w, config.SkillBallLayerCount);
                    w.WriteNil();
                }));
                writer.Write("XSkillBallChargeComponent");
            }
            if (hasFightStateTree)
            {
                writer.WriteArrayHeader(2);
                writer.WriteNil();
                writer.Write("XStateTreeComponent");
                writer.WriteArrayHeader(2);
                writer.WriteNil();
                writer.Write("XNpcDecisionClusterComponent");
            }
            writer.Flush();
            return buffer.WrittenMemory.ToArray();
        }

        private static readonly Lazy<HashSet<int>> PlayableSkyGardenNpcIds = new(() =>
        {
            HashSet<int> ids = [];
            foreach (var row in TableReaderV2.Parse<AscNet.Table.V2.share.bigworld.common.character.BigWorldCharacterTable>())
                if (row.NpcId > 0) ids.Add(row.NpcId);
            foreach (var mapped in TableReaderV2.Parse<AscNet.Table.V2.share.bigworld.common.character.BigWorldUniverseTypeNpcTable>())
                if (mapped.UniverseType == UniverseTypeSkyGarden && mapped.NpcId > 0) ids.Add(mapped.NpcId);
            ids.RemoveWhere(id => !DlcNpcs.Value.TryGetValue(id, out var npc) || !DlcAttribs.Value.ContainsKey(npc.AttribId));
            return ids;
        });

        internal static bool IsValidRemotePlayerNpcId(int npcId) => PlayableSkyGardenNpcIds.Value.Contains(npcId);

        internal static byte[] BuildRemotePlayerNpcReplicate(
            int levelId,
            Theatre5WorldNpcData npcData,
            uint peerUid,
            int uuid,
            int sequence,
            float x,
            float y,
            float z,
            float qx,
            float qy,
            float qz,
            float qw)
        {
            AscNet.Table.V2.share.statussyncfight.npc.NpcTable fightNpc = DlcNpcs.Value[npcData.Id];
            Placement at = new([qx, qy, qz, qw], x, y, z, 0, null, false, false);
            byte[] repNpc = BuildRepNpc(
                npcData, npcData.Id, 0, 0, camp: 1,
                isPlayer: false, isBackstage: false, rolePartModels: null, actorSignificance: 1,
                damageAttribSourceNpcUuid: unchecked((int)peerUid));
            byte[] components = BuildLevelNpcComponents(
                uuid, at, fightNpc, interactable: false, idle: true,
                aiEnabled: false, ignoreAllNpcCollisions: true);
            return Pack((ref MessagePackWriter w) =>
            {
                w.WriteArrayHeader(10);
                w.Write("XNpc");
                w.Write(repNpc);
                w.Write(BigWorldXRpc.ServerControllerId);
                BigWorldXRpc.WriteInt(ref w, levelId);
                w.Write(false); // IsAI
                BigWorldXRpc.WriteInt(ref w, uuid);
                w.Write(0); // ParentUUID
                w.Write(components);
                BigWorldXRpc.WriteInt(ref w, sequence);
                w.Write(0); // PlayerId
            });
        }

        internal static byte[] BuildNpcPositionAndRotationArgs(
            float x, float y, float z,
            float qx, float qy, float qz, float qw,
            int posSyncType, int rotSyncType, int moveType, int onAirType, bool isOnMovePlatform, int msgId) =>
            Pack((ref MessagePackWriter w) =>
            {
                // 7.0 XRpcNpcPositionAndRotationFormatter: header 10 with inline Vector3 (3 floats) + Quaternion (4 floats).
                w.WriteArrayHeader(10);
                w.Write(x); w.Write(y); w.Write(z);
                w.Write(qx); w.Write(qy); w.Write(qz); w.Write(qw);
                BigWorldXRpc.WriteInt(ref w, posSyncType);
                BigWorldXRpc.WriteInt(ref w, rotSyncType);
                BigWorldXRpc.WriteInt(ref w, moveType);
                BigWorldXRpc.WriteInt(ref w, onAirType);
                w.Write(isOnMovePlatform);
                w.Write(0); // MapPinLevelId
                w.Write(0); // MapPinId
                BigWorldXRpc.WriteInt(ref w, msgId);
            });

        internal static bool TryParseNpcPositionAndRotation(byte[] argsPayload, out BigWorldNpcPoseUpdate pose)
        {
            pose = default;
            try
            {
                MessagePackReader reader = new(argsPayload);
                int count = reader.ReadArrayHeader();
                if (count < 7)
                    return false;
                if (!TryReadSingle(ref reader, out float x) || !TryReadSingle(ref reader, out float y) || !TryReadSingle(ref reader, out float z)
                    || !TryReadSingle(ref reader, out float qx) || !TryReadSingle(ref reader, out float qy)
                    || !TryReadSingle(ref reader, out float qz) || !TryReadSingle(ref reader, out float qw))
                    return false;
                if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z)
                    || !float.IsFinite(qx) || !float.IsFinite(qy) || !float.IsFinite(qz) || !float.IsFinite(qw))
                    return false;
                int posSync = !reader.End && TryReadInt(ref reader, out int ps) ? ps : 0;
                int rotSync = !reader.End && TryReadInt(ref reader, out int rs) ? rs : 0;
                int moveType = !reader.End && TryReadInt(ref reader, out int mt) ? mt : 0;
                int onAirType = !reader.End && TryReadInt(ref reader, out int oa) ? oa : 0;
                bool onPlatform = !reader.End && TryReadBool(ref reader, out bool op) && op;
                pose = new BigWorldNpcPoseUpdate(x, y, z, qx, qy, qz, qw, posSync, rotSync, moveType, onAirType, onPlatform);
                return true;
            }
            catch (MessagePackSerializationException)
            {
                return false;
            }
        }

        private static bool TryReadSingle(ref MessagePackReader reader, out float value)
        {
            value = 0f;
            if (reader.End) return false;
            switch (reader.NextMessagePackType)
            {
                case MessagePackType.Float:
                    value = reader.ReadSingle();
                    return true;
                case MessagePackType.Integer:
                    value = reader.ReadInt64();
                    return true;
                default:
                    return false;
            }
        }

        private static bool TryReadInt(ref MessagePackReader reader, out int value)
        {
            value = 0;
            if (reader.End) return false;
            if (reader.NextMessagePackType == MessagePackType.Integer)
            {
                value = reader.ReadInt32();
                return true;
            }
            reader.Skip();
            return false;
        }

        private static bool TryReadBool(ref MessagePackReader reader, out bool value)
        {
            value = false;
            if (reader.End) return false;
            if (reader.NextMessagePackType == MessagePackType.Boolean)
            {
                value = reader.ReadBoolean();
                return true;
            }
            reader.Skip();
            return false;
        }

        internal static IReadOnlyList<int> NpcWeaponEquipIds(int npcId) =>
            DlcNpcs.Value.TryGetValue(npcId, out var config) && config.WeaponEquipId is { Count: > 0 }
                ? config.WeaponEquipId.Where(id => id > 0).ToArray()
                : [];

        // 7.0 XEquip actor replicate: XNpc.OnCreateComplete (0x2826036) skips CreateEquip when IsReplicate == true,
        // expecting XEquip actors to be replicated with ParentUUID = ownerNpcUuid. XRepEquip (7 keys):
        // [TemplateId, UserId, IsHide, VehicleMissileUUID, DefaultActionIndex, VehicleStopType, ActionMode].
        // XEquip.Init (0x25ed410) adds 5 components; 0xC0 on Model/Action sets _cacheProto = null so PostInit uses table defaults;
        // XEquipTimeComponent carries the 7.0 RepTimeComponent engine default (PostInit dereferences TimeComponent when DefaultActionMode == 1).
        private static readonly byte[] DefaultEquipComponents = Pack((ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(5);
            byte[] nilSnap = [0xC0];
            w.WriteArrayHeader(2); w.Write(nilSnap); w.Write("XEquipModelComponent");
            w.WriteArrayHeader(2); w.Write(nilSnap); w.Write("XEquipActionComponent");
            // XEquipAnimatorComponent inherits AAnimatorComponent.Deserialize -> XRepAnimatorComponent [0, nil, 0f, {}] (engine default).
            w.WriteArrayHeader(2); w.Write(Convert.FromHexString("9400c0ca0000000080")); w.Write("XEquipAnimatorComponent");
            w.WriteArrayHeader(2); w.WriteNil(); w.Write("XEquipNodeComponent");
            w.WriteArrayHeader(2); w.Write(Convert.FromHexString("95ca00000000ca00000000ca3f80000090c0")); w.Write("XEquipTimeComponent");
        });

        internal static byte[] BuildEquipReplicate(int levelId, int equipId, int ownerNpcUuid, int equipUuid, int controllerId, int incId, int playerId) =>
            Pack((ref MessagePackWriter w) =>
            {
                bool defaultHide = DlcEquips.Value.TryGetValue(equipId, out var eq) && eq.DefaultHide == 1;
                w.WriteArrayHeader(10);
                w.Write("XEquip");
                w.Write(Pack((ref MessagePackWriter c) =>
                {
                    c.WriteArrayHeader(7);
                    BigWorldXRpc.WriteInt(ref c, equipId);
                    BigWorldXRpc.WriteInt(ref c, ownerNpcUuid);
                    c.Write(defaultHide); // IsHide (Template.DefaultHide)
                    c.Write(0);           // VehicleMissileUUID
                    c.Write(0);           // DefaultActionIndex
                    c.Write(0);           // VehicleStopType
                    c.Write(0);           // ActionMode
                }));
                w.Write(controllerId);
                BigWorldXRpc.WriteInt(ref w, levelId);
                w.Write(false); // IsAI
                BigWorldXRpc.WriteInt(ref w, equipUuid);
                BigWorldXRpc.WriteInt(ref w, ownerNpcUuid); // ParentUUID
                w.Write(DefaultEquipComponents);
                w.Write(incId);
                BigWorldXRpc.WriteInt(ref w, playerId);
            });

        // Replicated player NPCs run XFightScriptProxy.GainControl (isGainControl = true), skipping their Lua
        // ScriptInit(false) attrib additives and initial magics (e.g. HeavyEnergy max, skill ball counts, buffs).
        // Replay those table-extracted ScriptInit effects via native RpcAddAttribAdditive / RpcMagic pushes.
        internal static bool TryGetAddBuffId(int magicId, out int buffTemplateId)
        {
            buffTemplateId = 0;
            return FightMagics.Value.TryGetValue(magicId, out var magic)
                && string.Equals(magic.Name, "AddBuff", StringComparison.Ordinal)
                && int.TryParse(magic.Level, out buffTemplateId)
                && buffTemplateId > 0;
        }

        internal static void SendNpcScriptInit(Session session, int levelId, int actorUuid, int npcId)
        {
            if (DlcNpcs.Value.TryGetValue(npcId, out var config)
                && config.ScriptId > 0
                && NpcScriptInits.Value.TryGetValue(config.ScriptId, out var init))
            {
                if (!string.IsNullOrEmpty(init.AttribAdditives))
                {
                    foreach (string entry in init.AttribAdditives.Split('|', StringSplitOptions.RemoveEmptyEntries))
                    {
                        string[] parts = entry.Split(':');
                        if (parts.Length == 3 && int.TryParse(parts[0], out int attrib) && int.TryParse(parts[1], out int value) && int.TryParse(parts[2], out int percent))
                            session.SendPush("XRpcComponentAction", BigWorldXRpc.ComponentAction(
                                "RpcAddAttribAdditive", BigWorldXRpc.Args(attrib, value, percent), levelId, actorUuid, BigWorldXRpc.PlayerControllerId));
                    }
                }
                if (!string.IsNullOrEmpty(init.Magics))
                {
                    foreach (string entry in init.Magics.Split('|', StringSplitOptions.RemoveEmptyEntries))
                    {
                        string[] parts = entry.Split(':');
                        if (parts.Length == 3 && int.TryParse(parts[0], out int magicId) && int.TryParse(parts[1], out int level) && int.TryParse(parts[2], out int count))
                        {
                            byte[] args = BigWorldXRpc.Args(levelId, (int)BigWorldXRpc.PlayerControllerId, actorUuid, actorUuid, 0, level, magicId, false, false, 0, null, 0, 0);
                            int times = Math.Max(1, count);
                            for (int i = 0; i < times; i++)
                                session.SendPush("XRpcCommon", BigWorldXRpc.Common("RpcMagic", args, levelId));
                        }
                    }
                }
            }
            CommanderModule.ApplyCultivationToNpc(session, levelId, actorUuid, npcId);
        }

        // The team's saved pose in its current level: the instance pose inside an instance (a resumed instance otherwise put
        // the team at open-world coordinates: live 4008 spawned in the sky), else the open-world pose.
        // A player without a saved pose (first entry) stands at the level's authored start (Level.tsv PositionX/Y/Z, RotationY):
        // XNpcMoveComponent.Deserialize throws on a nil snapshot, so a team actor always needs one.
        internal static (BigWorldVector3 Position, double? RotationY)? LevelPose(int levelId) =>
            Levels.Value.TryGetValue(levelId, out AscNet.Table.V2.share.statussyncfight.level.LevelTable? level)
                ? (new BigWorldVector3 { X = level.PositionX, Y = level.PositionY, Z = level.PositionZ }, level.RotationY)
                : null;

        internal static (BigWorldVector3 Position, double? RotationY)? CurrentPose(BigWorldPlayerState state)
        {
            int levelId = CurrentLevelId(state);
            if (state.InstLevelId != 0 && state.InstPosition is { } inst)
                return (inst, state.InstRotationY);
            if (state.InstLevelId == 0 && state.SubLevelId == 0 && state.LastPosition is { } open)
                return (open, state.LastRotationY);
            return LevelPose(levelId);
        }

        internal delegate void PackBody(ref MessagePackWriter writer);

        internal static byte[] Pack(PackBody body)
        {
            ArrayBufferWriter<byte> buffer = new();
            MessagePackWriter writer = new(buffer);
            body(ref writer);
            writer.Flush();
            return buffer.WrittenMemory.ToArray();
        }

        // 7.0 RepThrowComponent engine start-up state (RepThrowComponent..ctor: Identity=nil, EndedIdentity=nil,
        // Sequence=0, flags=false, Gravity=None(0), InterruptHitId=0, Motion=new XThrowMotion() (23 keys), Animation=nil, IK=[]).
        // XThrowComponent.Deserialize uses XBinaryTool (XMsgPackCustomResolver), where UnityEngine.Vector3 and
        // UnityEngine.Quaternion are encoded as bare consecutive floats with NO array header.
        private static readonly byte[] DefaultThrowSnapshot = Pack((ref MessagePackWriter w) =>
        {
            static void WriteVec3Zero(ref MessagePackWriter w) { w.Write(0f); w.Write(0f); w.Write(0f); }
            static void WriteQuatZero(ref MessagePackWriter w) { w.Write(0f); w.Write(0f); w.Write(0f); w.Write(0f); }
            w.WriteArrayHeader(12);
            w.WriteNil(); w.WriteNil(); w.Write(0);
            w.Write(false); w.Write(false); w.Write(false); w.Write(false);
            w.Write(0); w.Write(0);
            w.WriteArrayHeader(23);
            w.Write(false); w.Write(false);
            WriteVec3Zero(ref w); WriteVec3Zero(ref w);
            w.Write(0f); w.Write(0f);
            WriteQuatZero(ref w); WriteQuatZero(ref w);
            w.Write(0f); w.Write(0f);
            WriteVec3Zero(ref w);
            w.Write(false); w.Write(false);
            w.WriteNil(); w.WriteNil();
            WriteVec3Zero(ref w); WriteVec3Zero(ref w);
            w.Write(0f); w.Write(0f);
            w.Write(false);
            w.WriteNil(); w.WriteNil();
            w.Write(0f);
            w.WriteNil();
            w.WriteArrayHeader(0);
            w.Flush();
        });

        // 7.0 XRepMoveComponent (7 keys): [Position, Rotation, FollowController, GuideController, HeightLimit, FlyMoveController, SkillTurnPos].
        private static byte[]? BuildMoveSnapshot((BigWorldVector3 Position, double? RotationY)? pose)
        {
            if (pose is not { } value)
                return null;
            (BigWorldVector3 pos, double? rotationY) = value;
            double halfYaw = (rotationY ?? 0) * Math.PI / 360;
            return Pack((ref MessagePackWriter w) =>
            {
                w.WriteArrayHeader(7);
                w.WriteArrayHeader(3);
                w.Write((float)pos.X); w.Write((float)pos.Y); w.Write((float)pos.Z);
                w.WriteArrayHeader(4);
                w.Write(0f); w.Write((float)Math.Sin(halfYaw)); w.Write(0f); w.Write((float)Math.Cos(halfYaw));
                w.WriteNil(); w.WriteNil(); w.Write(0f);
                w.WriteNil(); // FlyMoveController (7.0 key 5)
                w.WriteArrayHeader(3); w.Write(0f); w.Write(0f); w.Write(0f); // SkillTurnPos (7.0 key 6)
                w.Flush();
            });
        }

        // [{3: {ScriptId: [ScriptId, 3, nil]}}, {3: {ScriptId: true}}]; slot key 3 is the engine's script slot (engine
        // default); no script -> [{}, {}] as retail sends for script-less NPCs.
        private static byte[] BuildFightScriptSnapshot(int scriptId) => Pack((ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(2);
            if (scriptId <= 0) { w.WriteMapHeader(0); w.WriteMapHeader(0); w.Flush(); return; }
            w.WriteMapHeader(1); w.Write(3); w.WriteMapHeader(1); w.Write(scriptId);
            w.WriteArrayHeader(3); w.Write(scriptId); w.Write(3); w.WriteNil();
            w.WriteMapHeader(1); w.Write(3); w.WriteMapHeader(1); w.Write(scriptId); w.Write(true);
            w.Flush();
        });

        // [0, "Stand1", 0.0, {speed scales}] - engine defaults; commandants also carry the first-person scales.
        private static byte[] BuildAnimatorSnapshot(bool commandant) => Pack((ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(4);
            w.Write(0); w.Write("Stand1"); w.Write(0f);
            string[] scales = commandant
                ? ["WalkSpeed", "RunSpeed", "FPRunSpeed", "FPWalkSpeed", "FPSprintSpeed"]
                : ["WalkSpeed", "RunSpeed"];
            w.WriteMapHeader(scales.Length);
            foreach (string scale in scales) { w.Write(scale); w.Write(1f); }
            w.Flush();
        });

        // [[[PartId, PartUuid, []] ...], [], []]. Part UUID = actor UUID << 8 | (index + 1) (retail: 991 -> 253697).
        // Client XPartComponent.CreateParts looks up Part.tsv strictly by npc.Id and creates a single default part [0]
        // when no rows exist; falling back to AttribId emits foreign PartIds that resolve to null Template (PartId 0)
        // and crash 7.0 XSearchTargetManager.AddSearchTarget with a duplicate key.
        private static byte[] BuildPartSnapshot(AscNet.Table.V2.share.statussyncfight.npc.NpcTable npc, int actorUuid)
        {
            List<int> partIds = DlcParts.Value[npc.Id].Select(r => r.PartId).ToList();
            if (partIds.Count == 0) partIds.Add(0);
            return Pack((ref MessagePackWriter w) =>
            {
                w.WriteArrayHeader(3);
                w.WriteArrayHeader(partIds.Count);
                for (int i = 0; i < partIds.Count; i++)
                {
                    w.WriteArrayHeader(3); w.Write(partIds[i]); w.Write((actorUuid << 8) | (i + 1)); w.WriteArrayHeader(0);
                }
                w.WriteArrayHeader(0); w.WriteArrayHeader(0);
                w.Flush();
            });
        }

        // XAttribComponent: raw binary, one 21-byte record per ENpcAttrib (16 zero bytes, int32 LE value, AllowNegative
        // byte), then one int32 per ENpcEnergy (XEnergy.SIZE = 4). Values come from the DlcWorldAttrib row: integer
        // columns raw, float columns as round(value * 1000) (verified on all 105 records of the retail 4.5 snapshot
        // against row 1002).
        private const string AttribFlags105 = // AllowNegative for ENpcAttrib 0..104 as retail replicates it (engine template)
            "011111111111111111111111111110000111111100000111000000000000110000011111111111111111110110111111101111111";
        // Attributes added after the 4.5 capture: non-negative per 7.0 XDlcActivityAgency:DlcGetNonnegativeAttribs();
        // every other new attribute allows negatives.
        private static readonly HashSet<string> NewNonNegativeAttribs =
            ["HeavyEnergy", "TransformSkillEnergy1", "TransformSkillEnergy2", "HealTakenAmpP", "ExtraDmgP"];
        // ENpcEnergy order (7.0 XDlcFightEnum.lua: 15 entries, 0..14). Initial energy = attribute value for the entries
        // retail spawns full, else 0 (engine default observed in the 4.5 snapshot: Life, Dodge, Jump and custom groups full).
        private static readonly (int Attrib, bool StartsFull)[] NpcEnergies =
        [
            (0, true), (40, false), (41, false), (44, true), (45, true), (48, true), (49, true), (50, true), (51, true),
            (86, false), (89, false), (97, false), (137, false), (148, false), (149, false),
        ];
        private static byte[] BuildAttribSnapshot(int attribId)
        {
            var row = DlcAttribs.Value.TryGetValue(attribId, out var found)
                ? found : throw new InvalidDataException($"DlcWorldAttrib {attribId} does not exist.");
            var columns = AttribColumns.Value;
            byte[] block = new byte[columns.Length * 21 + NpcEnergies.Length * 4];
            int[] values = new int[columns.Length];
            for (int i = 0; i < columns.Length; i++)
            {
                object? raw = columns[i].Property?.GetValue(row);
                values[i] = raw is double or float
                    ? (int)Math.Round(Convert.ToDouble(raw) * 1000, MidpointRounding.AwayFromZero)
                    : Convert.ToInt32(raw ?? 0);
                BitConverter.TryWriteBytes(block.AsSpan(i * 21 + 16), values[i]);
                block[i * 21 + 20] = (byte)(i < AttribFlags105.Length ? AttribFlags105[i] - '0' : NewNonNegativeAttribs.Contains(columns[i].Name) ? 0 : 1);
            }
            int tail = columns.Length * 21;
            for (int i = 0; i < NpcEnergies.Length; i++)
                BitConverter.TryWriteBytes(block.AsSpan(tail + i * 4), NpcEnergies[i].StartsFull ? values[NpcEnergies[i].Attrib] : 0);
            return block;
        }

        // XNpcTravelInfo.Energies: the initial energy record of the NPC's attribute row (tail of its XAttribComponent snapshot).
        internal static List<int> InitialEnergies(int npcId)
        {
            byte[] block = BuildAttribSnapshot(DlcNpcs.Value[npcId].AttribId);
            int tail = block.Length - NpcEnergies.Length * 4;
            return Enumerable.Range(0, NpcEnergies.Length).Select(i => BitConverter.ToInt32(block, tail + i * 4)).ToList();
        }

        // RepLevel (dump.cs D:764482): [LevelId, [player RepController], XRpcActorReplicateList, ServerControllerData,
        // MasterControllerId] + the installed client's level-module list (retail key 5). Replicates follow retail creation
        // order: XSceneObjectManager and its scene objects, the other level managers (XLevel.PostEnterLevel resolves its
        // scene config groups through them), then the player's team NPCs.
        // Level NPCs follow the scene objects (default-loaded NPCs only; deferred ones need the script runtime).
        // pose: team position for a level switch (the switch target); null = saved open-world pose (world entry).
        internal static byte[] BuildRepLevel(Session session, int levelId, List<Theatre5WorldNpcData> npcs,
            (BigWorldVector3 Position, double? RotationY)? pose = null, int? curNpcPos = null)
        {
            BigWorldP2PHub.OnLeaveHub(session, sendDespawns: false);
            Player player = session.player;
            int activePos = curNpcPos ?? player.BigWorldState.CurNpcPos;
            int squadCount = npcs.Count;
            // A team without the commandant (constructs only) still gets the standing, backstage IsPlayerSelf actor outside the team
            // (Pos = team size): XDrama.ClonePlayerNpc needs XController.PlayerSelfNpc or every drama with the player fails to start.
            if (!npcs.Any(npc => npc.IsPlayerSelf))
                npcs = [.. npcs, BigWorldCharacterModule.BuildCommandantNpc(player, npcs.Count)];
            int playerId = checked((int)player.PlayerData.Id);
            List<LevelSceneObjectTable> sceneObjects = ReplicatedSceneObjects(player, levelId);
            List<LevelNpcTable> levelNpcs = ReplicatedLevelNpcs(player, levelId);
            int SceneObjectUuid(int index) => ServerUuid(ManagerSequenceCount + npcs.Count + index + 1);
            int LevelNpcUuid(int index) => ServerUuid(ManagerSequenceCount + npcs.Count + sceneObjects.Count + index + 1);
            int playerActorSequence = ManagerSequenceCount + npcs.Count + sceneObjects.Count + levelNpcs.Count + 1;
            int decisionClusterSequence = playerActorSequence + 1;
            int playerActorUuid = ServerUuid(playerActorSequence);
            int decisionClusterUuid = ServerUuid(decisionClusterSequence);
            int lastSequence = decisionClusterSequence;
            List<(int EquipId, int OwnerNpcUuid, int EquipUuid)> teamEquips = [];
            for (int index = 0; index < npcs.Count; index++)
                foreach (int equipId in NpcWeaponEquipIds(npcs[index].Id))
                    teamEquips.Add((equipId, PlayerNpcUuid(index), ServerUuid(++lastSequence)));
            BigWorldActors.OnLevelSnapshot(session, levelId, lastSequence,
                sceneObjects.Select((so, i) => (so.PlaceId, SceneObjectUuid(i))),
                levelNpcs.Select((npc, i) => (npc.PlaceId, LevelNpcUuid(i))));
            (BigWorldVector3 Position, double? RotationY)? initialPose = pose
                ?? (BigWorldMainlineModule.IsMainlineWorld(session.BigWorldWorldId) ? LevelPose(levelId) : CurrentPose(player.BigWorldState) ?? LevelPose(levelId));
            if (initialPose is { Position: { } ip })
                BigWorldActors.SetPlayerPosition(session, levelId, ip.X, ip.Y, ip.Z);
            BigWorldActors.SetInitialTeamMembers(session, levelId, npcs.Select((npc, i) => (PlayerNpcUuid(i), npc.Id)));
            BigWorldActors.InitLiveTeamActors(session, levelId, npcs.Select((npc, i) => (PlayerNpcUuid(i), npc)), squadCount);
            ArrayBufferWriter<byte> buffer = new();
            MessagePackWriter writer = new(buffer);
            writer.WriteArrayHeader(12);
            BigWorldXRpc.WriteInt(ref writer, levelId);
            writer.WriteArrayHeader(1);
            WriteRepController(ref writer, levelId, isMaster: true, BigWorldXRpc.PlayerControllerId, playerId, incId: 0, player.PlayerData.Name);

            writer.WriteArrayHeader(1); // XRpcActorReplicateList [RpcActorReplicateList]
            string? gameplay = GameplayActors.Value.GetValueOrDefault(levelId);
            writer.WriteArrayHeader(5 + (gameplay is null ? 0 : 1) + sceneObjects.Count + levelNpcs.Count + 1 + npcs.Count + teamEquips.Count);
            int sceneObjectManager = ServerUuid(1), gameplayManager = ServerUuid(2), playTimer = ServerUuid(3), gameplayUuid = GameplayUuid;
            // XDecisionClusterManager (7.0 RepDecisionClusterManager [Clusters {}, ClusterIdMap {}, RequestFactoryType Npc=0]):
            // player-controlled (ControllerId=1) so Update() ticks clusters and issues AI attack tokens to enemies;
            // precedes level NPCs so XNpcDecisionClusterComponent.PostInit binds a live manager.
            writer.WriteArrayHeader(10);
            writer.Write("XDecisionClusterManager");
            writer.Write(Convert.FromHexString("93808000"));
            writer.Write(BigWorldXRpc.PlayerControllerId);
            BigWorldXRpc.WriteInt(ref writer, levelId);
            writer.Write(false); // IsAI
            BigWorldXRpc.WriteInt(ref writer, decisionClusterUuid);
            writer.Write(0); // ParentUUID
            writer.Write(EmptyComponentList);
            writer.Write(0); // ControllerIncId
            BigWorldXRpc.WriteInt(ref writer, playerId);
            // XSceneObjectManager [SceneObjectUuids]
            WriteManagerReplicate(ref writer, "XSceneObjectManager", levelId, sceneObjectManager, lastSequence,
                Pack((ref MessagePackWriter w) =>
                {
                    w.WriteArrayHeader(1);
                    w.WriteArrayHeader(sceneObjects.Count);
                    for (int i = 0; i < sceneObjects.Count; i++)
                        w.Write(SceneObjectUuid(i));
                }), EmptyComponentList);
            for (int i = 0; i < sceneObjects.Count; i++)
                writer.WriteRaw(BuildSceneObjectReplicate(player, levelId, sceneObjects[i], SceneObjectUuid(i), BigWorldXRpc.PlayerControllerId, 0,
                    BigWorldActionHandlers.TryGetSceneObjectCustomState(session, levelId, sceneObjects[i].PlaceId, out int customState) ? customState : null,
                    BigWorldActionHandlers.GetRoadDynamicAppearState(session, levelId, sceneObjects[i].PlaceId)));
            for (int i = 0; i < levelNpcs.Count; i++)
                writer.WriteRaw(BuildLevelNpcReplicate(player, levelId, levelNpcs[i], LevelNpcUuid(i), BigWorldXRpc.PlayerControllerId, 0));
            // XGameplayManager [[GameplayUuids]]
            WriteManagerReplicate(ref writer, "XGameplayManager", levelId, gameplayManager, lastSequence,
                Pack((ref MessagePackWriter w) =>
                {
                    w.WriteArrayHeader(1);
                    w.WriteArrayHeader(gameplay is null ? 0 : 1);
                    if (gameplay is not null) w.Write(gameplayUuid);
                }), EmptyComponentList);
            // XLevelPlayTimer [Time, State, IsPaused, Elapsed] - engine start-up state.
            WriteManagerReplicate(ref writer, "XLevelPlayTimer", levelId, playTimer, lastSequence,
                Convert.FromHexString("94ca0000000000c2ca00000000"), EmptyComponentList);
            // XLevelProcess (7.0 RepLevelProcess, 9 keys): [ScriptMemoryInt, ScriptMemoryFloat, EffectReps, NpcIgnoredObstacles,
            // InactiveObstacles, CollisionIgnoreStatesNpcVsSceneCollider, CollisionIgnoreStatesActorVsActor,
            // RubikCubeTeamScore, RubikCubePlayerScoreMap] - engine start-up state (LevelId & manager UUIDs removed in 7.0).
            WriteManagerReplicate(ref writer, "XLevelProcess", levelId, LevelProcessUuid, lastSequence,
                Pack((ref MessagePackWriter w) =>
                {
                    w.WriteArrayHeader(9);
                    w.WriteMapHeader(0); w.WriteMapHeader(0); w.WriteMapHeader(0); w.WriteMapHeader(0);
                    w.WriteArrayHeader(0); w.WriteMapHeader(0); w.WriteMapHeader(0); w.Write(0); w.WriteMapHeader(0);
                }),
                BuildLevelProcessComponents(levelId));
            // Serialization is AGameplayBigWorldActor's (no subclass override): nil content, no components, as retail's
            // XGameplayBigWorldMain in 4001. The client-side gameplay builds its own content: XGameplayDormitory creates the
            // photo wall / frame wall / photos / adorns / goods itself as local-only scene objects (placeId 0) from
            // XSkyGardenDormAgency:OnFightGetGamePlayData [DUMP48 XSceneObjectGenerator.Generate isOnlyLocal=1 at
            // 0x1BFA554, 0x1BF9DDA, 0x1BFAADF, 0x1BFB389, 0x1BFB923], so the server replicates none of them.
            if (gameplay is not null)
                WriteManagerReplicate(ref writer, gameplay, levelId, gameplayUuid, lastSequence, null, EmptyComponentList);

            // 7.0 XPlayer actor (XPlayer.PostInit binds OriginController.SetPlayer(this)); must precede team XNpc
            // replicates so character Lua scripts (e.g. Haru2GetPTState) see a non-null Controller.Player.
            writer.WriteArrayHeader(10);
            writer.Write("XPlayer");
            writer.WriteNil();
            writer.Write(BigWorldXRpc.PlayerControllerId);
            BigWorldXRpc.WriteInt(ref writer, levelId);
            writer.Write(false); // IsAI
            BigWorldXRpc.WriteInt(ref writer, playerActorUuid);
            writer.Write(0); // ParentUUID
            writer.Write(PlayerComponentList);
            writer.Write(0); // ControllerIncId
            BigWorldXRpc.WriteInt(ref writer, playerId);

            for (int index = 0; index < npcs.Count; index++)
            {
                writer.WriteArrayHeader(10);
                writer.Write("XNpc");
                writer.Write(BuildRepNpc(npcs[index], isBackstage: index != activePos));
                writer.Write(BigWorldXRpc.PlayerControllerId);
                BigWorldXRpc.WriteInt(ref writer, levelId);
                writer.Write(false); // IsAI
                BigWorldXRpc.WriteInt(ref writer, PlayerNpcUuid(index));
                writer.Write(0); // ParentUUID
                writer.Write(BuildNpcComponents(player, npcs[index], PlayerNpcUuid(index), isBackstage: index != activePos, pose));
                writer.Write(0); // ControllerIncId
                BigWorldXRpc.WriteInt(ref writer, playerId);
            }
            foreach ((int equipId, int ownerNpcUuid, int equipUuid) in teamEquips)
                writer.WriteRaw(BuildEquipReplicate(levelId, equipId, ownerNpcUuid, equipUuid, BigWorldXRpc.PlayerControllerId, 0, playerId));

            WriteRepController(ref writer, levelId, isMaster: false, BigWorldXRpc.ServerControllerId, playerId: 0, incId: lastSequence, name: null);
            writer.Write(MasterControllerId);
            // Level modules: XLevelClearPlaceModule with no executed clear-place records (AscNet does not run level actions).
            writer.WriteArrayHeader(1);
            writer.WriteArrayHeader(2);
            writer.Write("XLevelClearPlaceModule");
            writer.Write(MessagePackSerializer.Serialize(new Dictionary<string, int[]> { ["ExecutedClearPlaceRecords"] = [] }));
            // 7.0 RepLevel keys 6..11: LevelEnterType, LevelTimeScale, NpcTimeScale, NpcTimeScaleWhiteList, LevelTime, RelinkElapsedTime.
            writer.Write(0);
            writer.WriteNil();
            writer.WriteNil();
            writer.WriteArrayHeader(0);
            writer.Write(0f);
            writer.Write(0f);
            writer.Flush();
            return buffer.WrittenMemory.ToArray();
        }

        // XGameplay*.NeedCreate(levelId): each BigWorld gameplay actor exists only in the level(s) its config names
        // (GameplayLevelId / GameplayLevelIdsStr). Retail 4001 replicates XGameplayBigWorldMain; the lounge (4003) needs
        // XGameplayDormitory, whose client half loads the room skin (DormitorySkins.LevelGroupId). The configs name
        // disjoint levels, so a level has at most one (manager sequence 4).
        private static readonly Lazy<Dictionary<int, string>> GameplayActors = new(() =>
        {
            (string Actor, IEnumerable<(string Key, string Value)> Rows)[] configs =
            [
                ("XGameplayBigWorldMain", TableReaderV2.Parse<AscNet.Table.V2.share.statussyncfight.gameplay.bigworldmain.BigWorldMainConfigTable>().Select(r => (r.Key, $"{r.Value}"))),
                ("XGameplayDormitory", TableReaderV2.Parse<AscNet.Table.V2.share.statussyncfight.gameplay.dormitory.DormitoryConfigTable>().Select(r => (r.Key, $"{r.Value}"))),
                ("XGameplayCafe", TableReaderV2.Parse<AscNet.Table.V2.share.statussyncfight.gameplay.cafe.ConfigTable>().Select(r => (r.Key, $"{r.Value}"))),
                ("XGameplayShoppingStreet", TableReaderV2.Parse<AscNet.Table.V2.share.statussyncfight.gameplay.sgstreet.SgStreetConfigTable>().Select(r => (r.Key, $"{r.Value}"))),
                ("XGameplayUAV", TableReaderV2.Parse<AscNet.Table.V2.share.statussyncfight.gameplay.sguav.SkyGardenUAVConfigTable>().Select(r => (r.Key, $"{r.Value}"))),
                ("XGameplayHeavyArtilleryFire", TableReaderV2.Parse<AscNet.Table.V2.share.statussyncfight.gameplay.sgheavyartilleryfire.SgHeavyArtilleryFireConfigTable>().Select(r => (r.Key, $"{r.Value}"))),
                ("XGameplayShoppingStreetShow", TableReaderV2.Parse<AscNet.Table.V2.share.statussyncfight.gameplay.sgstreetshow.SgStreetShowConfigTable>().Select(r => (r.Key, $"{r.Value}"))),
                ("XGameplayFlyCombat", TableReaderV2.Parse<AscNet.Table.V2.share.statussyncfight.gameplay.flycombat.FlyCombatConfigTable>().Select(r => (r.Key, $"{r.Value}"))),
            ];
            Dictionary<int, string> byLevel = new();
            foreach ((string actor, IEnumerable<(string Key, string Value)> rows) in configs)
                foreach ((string key, string value) in rows.Where(r => r.Key is "GameplayLevelId" or "GameplayLevelIdsStr" or "GameplayLevelIds"))
                    foreach (string level in value.Split('|', StringSplitOptions.RemoveEmptyEntries))
                        if (int.TryParse(level, out int parsedLevel) && parsedLevel > 0 && !byLevel.TryAdd(parsedLevel, actor))
                            throw new InvalidDataException($"Level {level} has two BigWorld gameplay actors ({byLevel[parsedLevel]}, {actor}).");
            // FlyCombatConfig.tsv binds Drama_100101_001 (level 100101) alongside GameplayLevelIds = 6018|0|9999996|100108.
            foreach (var row in TableReaderV2.Parse<AscNet.Table.V2.share.statussyncfight.gameplay.flycombat.FlyCombatConfigTable>())
            {
                if (row.Key == "DramaName" && row.Value is string dn && dn.StartsWith("Drama_", StringComparison.Ordinal))
                {
                    string[] parts = dn.Split('_');
                    if (parts.Length >= 2 && int.TryParse(parts[1], out int dramaLevelId) && dramaLevelId > 0)
                        byLevel.TryAdd(dramaLevelId, "XGameplayFlyCombat");
                }
            }
            return byLevel;
        });

        // Server-controlled replicate (7.0 XRpcActorReplicate): [Name, Content, ControllerId 15, LevelId, IsAI, UUID,
        // ParentUUID, Components, ControllerIncId (server controller's last sequence), PlayerId 0].
        private static void WriteManagerReplicate(ref MessagePackWriter writer, string name, int levelId, int uuid, int incId, byte[]? content, byte[] components)
        {
            writer.WriteArrayHeader(10);
            writer.Write(name);
            if (content is null) writer.WriteNil(); else writer.Write(content);
            writer.Write(BigWorldXRpc.ServerControllerId);
            BigWorldXRpc.WriteInt(ref writer, levelId);
            writer.Write(true);
            BigWorldXRpc.WriteInt(ref writer, uuid);
            writer.Write(0);
            writer.Write(components);
            writer.Write(incId);
            writer.Write(0);
        }

        private static readonly Lazy<Dictionary<int, AscNet.Table.V2.share.statussyncfight.sceneobject.SceneObjectBaseTable>> SceneObjectBases = new(() =>
            TableReaderV2.Parse<AscNet.Table.V2.share.statussyncfight.sceneobject.SceneObjectBaseTable>().ToDictionary(r => r.Id));
        private static readonly Lazy<HashSet<int>> BasesWithActions = new(() =>
            TableReaderV2.Parse<AscNet.Table.V2.share.statussyncfight.sceneobject.SceneObjectActionTable>().Select(r => r.SceneObjectBase).ToHashSet());

        // Server-owned scene objects of the level: its config groups' objects that the client does not create itself
        // (IsOnlyClient; records whose IsOnlyClient could not be recovered (-1) are not replicated), minus collected
        // collectables. Initially loaded: not DeferLoading; level actions (LoadSceneObject/UnloadSceneObject, persisted as
        // actor overrides) override that default. Reproduces the retail level 4001 replication for a fresh player.
        private static List<LevelSceneObjectTable> ReplicatedSceneObjects(Player player, int levelId)
        {
            HashSet<int> collected = player.BigWorldState.ClaimedSceneObjects.Where(c => c.LevelId == levelId).Select(c => c.PlaceId).ToHashSet();
            return SceneObjectsOf(levelId).Values
                .Where(so => so.IsOnlyClient == 0 && !(so.CollectRewardId > 0 && collected.Contains(so.PlaceId))
                    && (BigWorldActors.LoadedOverride(player.BigWorldState, levelId, BigWorldActors.SceneObjectType, so.PlaceId) ?? so.DeferLoading == 0))
                .ToList();
        }

        // LevelSceneObject.ComponentFlags bitmask (imported by Scripts/import_bigworld_v70.py from XTableSceneObjectNew).
        private const int SceneObjectFlagCustomState = 1;
        private const int SceneObjectFlagRoadDynamicAppear = 2;
        private const int SceneObjectFlagAirWall = 4;
        private const int SceneObjectFlagLevelEffectWords = 8;
        private const int SceneObjectFlagConditionAction = 16;
        private const int SceneObjectFlagCombatZone = 32;
        private const int SceneObjectFlagBaseInfo = 64;
        private const int SceneObjectFlagTrajectory = 128;

        // [Effect nil, Var [SyncNoteKeys, {}, {}], LevelAudio [1.0]] - engine start-up state plus any level logic BB sync keys.
        private static readonly byte[] DefaultLevelProcessComponents =
            Convert.FromHexString("9392c0b058456666656374436f6d706f6e656e7492c40493908080ad58566172436f6d706f6e656e7492c40691ca3f800000b4584c6576656c417564696f436f6d706f6e656e74");

        private static byte[] BuildLevelProcessComponents(int levelId)
        {
            IReadOnlyList<int> syncKeys = BigWorldBtRuntime.LevelSyncNoteKeys(levelId);
            if (syncKeys.Count == 0)
                return DefaultLevelProcessComponents;
            byte[] varSnap = Pack((ref MessagePackWriter vw) =>
            {
                vw.WriteArrayHeader(3);
                vw.WriteArrayHeader(syncKeys.Count);
                foreach (int key in syncKeys)
                    BigWorldXRpc.WriteInt(ref vw, key);
                vw.WriteMapHeader(0);
                vw.WriteMapHeader(0);
            });
            return Pack((ref MessagePackWriter w) =>
            {
                w.WriteArrayHeader(3);
                w.WriteArrayHeader(2); w.WriteNil(); w.Write("XEffectComponent");
                w.WriteArrayHeader(2); w.Write(varSnap); w.Write("XVarComponent");
                w.WriteArrayHeader(2); w.Write(Convert.FromHexString("91ca3f800000")); w.Write("XLevelAudioComponent");
            });
        }

        // XSceneObject RepComponent list in engine order. Presence follows the object's config (teleporter, interactable,
        // collectable, space audio, and 7.0 ComponentFlags) and its base's actions; snapshots are the model
        // (SceneObjectBase.Model), the placement (config position/rotation) and engine start-up state.
        private static byte[] BuildSceneObjectComponents(LevelSceneObjectTable so, bool interactable, bool beScanned, int customState,
            (bool Completed, bool IsActive) roadAppearState = default)
        {
            var baseRow = SceneObjectBases.Value[so.BaseId];
            bool teleporter = so.IsTeleporter == 1;
            List<(string Name, byte[]? Snapshot)> components =
            [
                ("XTimeComponent", Convert.FromHexString("95ca00000000ca00000000ca3f80000090c0")),
                ("XSceneObjectNodeComponent", null),
                // [State, Animation ("Born"; teleporters drive their own), Time, Params]
                ("XSceneObjectAnimatorComponent", Pack((ref MessagePackWriter w) =>
                {
                    w.WriteArrayHeader(4); w.Write(0);
                    if (teleporter) w.WriteNil(); else w.Write("Born");
                    w.Write(0f); w.WriteMapHeader(0);
                })),
                ("XSceneObjectModelComponent", Pack((ref MessagePackWriter w) => { w.WriteArrayHeader(2); w.Write(baseRow.Model); w.Write(true); })),
                ("XSceneObjectMoveComponent", BuildSceneObjectMoveSnapshot(so)),
                ("XSceneObjectColliderComponent", null),
                ("XEffectComponent", null),
                ("XFightScriptComponent", BuildFightScriptSnapshot(baseRow.ScriptId ?? 0)),
                teleporter ? ("XSceneObjectTeleporterComponent", null) : ("XSceneObjectStateComponent", Convert.FromHexString("9101")),
            ];
            if (BasesWithActions.Value.Contains(so.BaseId))
                components.Add(("XSceneObjectActionComponent", Convert.FromHexString("9100")));
            components.Add(("XSceneObjectTriggerComponent", null));
            if ((so.ComponentFlags & SceneObjectFlagTrajectory) != 0)
                components.Add(("XSceneObjectTrajectoryComponent", Convert.FromHexString("91c0")));
            if (so.Interactable == 1)
                components.Add(("XSceneObjectInteractableComponent", Convert.FromHexString(interactable ? "91c3" : "91c2")));
            if (so.CollectWay > 0) // the config's CollectableComponent: reward chests and reward-less jumper coins (CollectWay 2)
                components.Add(("XSceneObjectCollectableComponent", null));
            // RepBeScannedComponent [CurBeScanned]. Presence follows the config's BeScannedComponent: every retail 4001 chest
            // carries the treasure-box variant ([false]) and no other 4001 object has one (LevelSceneObject.BeScanned matches
            // all 59 rows); other objects use XSceneObjectBeScannedComponent with the same base-class snapshot. Position after
            // Collectable is AscNet policy (no retail sample of the object variant; the client adds components by name).
            if (so.BeScanned == 1)
                components.Add((so.CollectRewardId > 0 ? "XSceneTreasureBoxBeScannedComponent" : "XSceneObjectBeScannedComponent",
                    Convert.FromHexString(beScanned ? "91c3" : "91c2")));
            if (so.SpaceAudio == 1)
                components.Add(("XSpaceAudioComponent", null));
            if ((so.ComponentFlags & SceneObjectFlagCustomState) != 0 || so.InitialCustomState > 0 || customState > 0)
            {
                components.Add(("XSceneObjectCustomStateComponent", Pack((ref MessagePackWriter w) =>
                {
                    w.WriteArrayHeader(1);
                    BigWorldXRpc.WriteInt(ref w, customState);
                })));
            }
            if ((so.ComponentFlags & SceneObjectFlagLevelEffectWords) != 0)
                components.Add(("XLevelEffectWordsComponent", Convert.FromHexString("9100")));
            if ((so.ComponentFlags & SceneObjectFlagBaseInfo) != 0)
                components.Add(("XSceneObjectBaseInfoComponent", null));
            if ((so.ComponentFlags & SceneObjectFlagConditionAction) != 0)
                components.Add(("XSceneObjectConditionActionComponent", null));
            if ((so.ComponentFlags & SceneObjectFlagRoadDynamicAppear) != 0)
            {
                components.Add(("XRoadDynamicAppearComponent", Pack((ref MessagePackWriter w) =>
                {
                    w.WriteArrayHeader(2);
                    w.Write(roadAppearState.Completed);
                    w.Write(roadAppearState.IsActive);
                })));
            }
            if ((so.ComponentFlags & SceneObjectFlagAirWall) != 0)
                components.Add(("XSceneObjectAirWallComponent", null));
            if ((so.ComponentFlags & SceneObjectFlagCombatZone) != 0)
                components.Add(("XCombatZoneComponent", null));
            return Pack((ref MessagePackWriter w) =>
            {
                w.WriteArrayHeader(components.Count);
                foreach ((string name, byte[]? snapshot) in components)
                {
                    w.WriteArrayHeader(2);
                    if (snapshot is null) w.WriteNil(); else w.Write(snapshot);
                    w.Write(name);
                }
            });
        }

        // Euler (Unity order Z, X, Y: yaw * pitch * roll) -> quaternion [X, Y, Z, W] in float32 arithmetic like the engine,
        // with correctly rounded sin/cos (MathF is 1 ulp off) and signed zeros normalised to +0 as retail sends them
        // (bit-identical to all 50 retail level 4001 scene objects; double arithmetic matched only 32).
        internal static float[] EulerToQuaternion(double x, double y, double z)
        {
            const float halfDegree = MathF.PI / 180f * 0.5f;
            float hy = (float)y * halfDegree, hp = (float)x * halfDegree, hr = (float)z * halfDegree;
            static float Cos(float a) => (float)Math.Cos(a);
            static float Sin(float a) => (float)Math.Sin(a);
            float cy = Cos(hy), sy = Sin(hy), cp = Cos(hp), sp = Sin(hp), cr = Cos(hr), sr = Sin(hr);
            return
            [
                cy * sp * cr + sy * cp * sr + 0f,
                sy * cp * cr - cy * sp * sr + 0f,
                cy * cp * sr - sy * sp * cr + 0f,
                cy * cp * cr + sy * sp * sr + 0f,
            ];
        }

        // 7.0 RepSceneObjectMoveComponent (13 keys): [Position, Rotation, 0, false, false, SpawnPosition, SpawnRotation,
        // -1, -1, 0.0, MoveSpeed, IsMovePaused, ShouldPauseMoveAtNextNode] from the config placement.
        private static byte[] BuildSceneObjectMoveSnapshot(LevelSceneObjectTable so)
        {
            float[] q = EulerToQuaternion(so.RotX, so.RotY, so.RotZ);
            return Pack((ref MessagePackWriter w) =>
            {
                w.WriteArrayHeader(13);
                for (int copy = 0; copy < 2; copy++)
                {
                    w.WriteArrayHeader(3); w.Write((float)so.PosX); w.Write((float)so.PosY); w.Write((float)so.PosZ);
                    w.WriteArrayHeader(4); w.Write(q[0]); w.Write(q[1]); w.Write(q[2]); w.Write(q[3]);
                    if (copy == 0) { w.Write(0); w.Write(false); w.Write(false); }
                }
                w.Write(-1); w.Write(-1); w.Write(0f);
                w.Write(0f); w.Write(false); w.Write(false);
            });
        }

        private static readonly Lazy<ILookup<(string, int), LevelNpcTable>> LevelNpcsByGroup = new(() =>
            TableReaderV2.Parse<LevelNpcTable>().ToLookup(r => (r.Sector, r.ConfigGroupId)));
        private static readonly Lazy<Dictionary<int, AscNet.Table.V2.share.statussyncfight.npc.LevelNpcBaseTable>> LevelNpcBases = new(() =>
            TableReaderV2.Parse<AscNet.Table.V2.share.statussyncfight.npc.LevelNpcBaseTable>().ToDictionary(r => r.Id));

        // NPCs of the level's config groups the client does not create itself (IsOnlyClient). Initially loaded: not deferred.
        // Level actions (LoadNpc/UnloadNpc, persisted as actor overrides) override the table default either way.
        private static List<LevelNpcTable> ReplicatedLevelNpcs(Player player, int levelId)
        {
            if (!Levels.Value.TryGetValue(levelId, out AscNet.Table.V2.share.statussyncfight.level.LevelTable? level))
                return [];
            return level.ConfigGroups.SelectMany(groupId => LevelNpcsByGroup.Value[GroupKey(level, groupId)])
                .GroupBy(npc => npc.PlaceId).Select(group => group.First())
                .Where(npc => npc.IsOnlyClient == 0
                    && (BigWorldActors.LoadedOverride(player.BigWorldState, levelId, BigWorldActors.NpcType, npc.PlaceId) ?? npc.DeferLoading == 0))
                .ToList();
        }

        internal static LevelNpcTable? LevelNpcOf(int levelId, int placeId) =>
            Levels.Value.TryGetValue(levelId, out AscNet.Table.V2.share.statussyncfight.level.LevelTable? level)
                ? level.ConfigGroups.Concat(level.DeferredConfigGroups).SelectMany(groupId => LevelNpcsByGroup.Value[GroupKey(level, groupId)]).FirstOrDefault(npc => npc.PlaceId == placeId)
                : null;

        internal static int LevelNpcMaxLife(int levelId, int placeId) => LevelNpcAttribMax(levelId, placeId, attribType: 0);

        // Authoritative max value of an ENpcAttrib index (e.g. 0 = Life, 89 = OverDrive) from DlcWorldAttribTable.
        internal static int LevelNpcAttribMax(int levelId, int placeId, int attribType)
        {
            var columns = AttribColumns.Value;
            if (attribType < 0 || attribType >= columns.Length
                || LevelNpcOf(levelId, placeId) is not { } npc
                || !LevelNpcBases.Value.TryGetValue(npc.BaseId, out var levelBase)
                || !DlcNpcs.Value.TryGetValue(levelBase.FightNpcId, out var fightNpc)
                || !DlcAttribs.Value.TryGetValue(fightNpc.AttribId, out var attrib))
                return 0;
            object? raw = columns[attribType].Property?.GetValue(attrib);
            return raw is double or float
                ? (int)Math.Round(Convert.ToDouble(raw) * 1000, MidpointRounding.AwayFromZero)
                : Convert.ToInt32(raw ?? 0);
        }

        internal static bool IsCombatEnemyLevelNpc(int levelId, LevelNpcTable npc) =>
            Levels.Value.TryGetValue(levelId, out var level)
            && string.Equals(level.SectorName, "newscene0700", StringComparison.OrdinalIgnoreCase)
            && LevelNpcBases.Value.TryGetValue(npc.BaseId, out var levelBase)
            && DlcNpcs.Value.TryGetValue(levelBase.FightNpcId, out var fightNpc)
            && fightNpc.NeedFightLogicType == 1
            && fightNpc.ScriptId > 0;

        // Server-controlled XRpcActorReplicate / enter-snapshot entry of a level NPC (7.0 XRpcBase order):
        // [Name, Content, ControllerId, LevelId, IsAI, UUID, ParentUUID, Components, ControllerIncId, PlayerId].
        // Enter snapshot: player-controlled replica (controller 1, IsAI, inc 0). Level-action LoadNpc: server controller 15,
        // ControllerIncId = the uuid's sequence, followed by RpcActorChangeController to 1 (retail 1574/1572).
        internal static byte[] BuildLevelNpcReplicate(Player player, int levelId, LevelNpcTable npc, int uuid, int controllerId, int incId)
        {
            var levelBase = LevelNpcBases.Value[npc.BaseId];
            var fightNpc = FightNpcOf(levelBase, $"Level NPC {npc.PlaceId}");
            bool isCombatEnemy = IsCombatEnemyLevelNpc(levelId, npc);
            bool aiEnabled = BigWorldActionHandlers.ActorAiEnabled(player.BigWorldState, levelId, BigWorldActors.NpcType, npc.PlaceId);
            bool interactable = BigWorldActors.InteractableOverride(player.BigWorldState, levelId, BigWorldActors.NpcType, npc.PlaceId) ?? true;
            (BigWorldVector3 Position, BigWorldVector4 Rotation)? pose = BigWorldActors.NpcPose(player.BigWorldState, levelId, npc.PlaceId);
            Placement placement = pose is { } tracked
                ? new([(float)tracked.Rotation.X, (float)tracked.Rotation.Y, (float)tracked.Rotation.Z, (float)tracked.Rotation.W],
                    tracked.Position.X, tracked.Position.Y, tracked.Position.Z, npc.ScriptId, npc.DefaultAction, npc.DisableGravity == 1, npc.CanInteract == 1, npc.DecisionClusterId)
                : new(EulerToQuaternion(npc.RotX, npc.RotY, npc.RotZ), npc.PosX, npc.PosY, npc.PosZ, npc.ScriptId, npc.DefaultAction, npc.DisableGravity == 1, npc.CanInteract == 1, npc.DecisionClusterId);
            return Pack((ref MessagePackWriter w) =>
            {
                w.WriteArrayHeader(10);
                w.Write("XNpc");
                w.Write(BuildLevelRepNpc(npc, levelBase, BigWorldActionHandlers.NpcTipIconQuestId(player.BigWorldState, levelId, npc.PlaceId),
                    camp: isCombatEnemy ? EnemyCamp : 4));
                w.Write(controllerId);
                BigWorldXRpc.WriteInt(ref w, levelId);
                w.Write(aiEnabled); // IsAI (SetActorAIEnabled)
                BigWorldXRpc.WriteInt(ref w, uuid);
                w.Write(0);
                w.Write(BuildLevelNpcComponents(uuid, placement, fightNpc, interactable, idle: isCombatEnemy,
                    BigWorldActionHandlers.NpcFollowSave(player.BigWorldState, levelId, npc.PlaceId),
                    BigWorldActionHandlers.NpcFollowPaused(player.BigWorldState, levelId, npc.PlaceId),
                    BigWorldActionHandlers.NpcGuideSave(player.BigWorldState, levelId, npc.PlaceId),
                    aiEnabled: aiEnabled));
                w.Write(incId);
                w.Write(0);
            });
        }

        private static AscNet.Table.V2.share.statussyncfight.npc.NpcTable FightNpcOf(AscNet.Table.V2.share.statussyncfight.npc.LevelNpcBaseTable levelBase, string what) =>
            DlcNpcs.Value.TryGetValue(levelBase.FightNpcId, out var found)
                ? found : throw new InvalidDataException($"{what}: FightNpcId {levelBase.FightNpcId} has no Npc row.");

        // Static BoxColliders (rocks, cliffs, boundary walls) of a level's scene, keyed (Sector, scene file = Level.Prefab's name):
        // the solid geometry the status-sync simulation collides with [DUMP48 share/statussyncfight/scenecollider]. Terrain is not in it.
        private static readonly Lazy<ILookup<(string, string), AscNet.Table.V2.share.statussyncfight.scenecollider.SceneColliderTable>> SceneBoxes = new(() =>
            TableReaderV2.Parse<AscNet.Table.V2.share.statussyncfight.scenecollider.SceneColliderTable>().ToLookup(r => (r.Sector, r.Scene)));

        // True when the world point lies within `margin` of any static box of the level's scene (the box's half extents are Size * Scale / 2,
        // rotated by its quaternion). A character spawned there stands in rock or in the foot of a cliff and cannot be hit.
        internal static bool InSceneSolid(int levelId, double x, double y, double z, double margin)
        {
            var level = Levels.Value[levelId];
            foreach (var box in SceneBoxes.Value[((level.SectorName ?? string.Empty).ToLowerInvariant(), Path.GetFileNameWithoutExtension(level.Prefab))])
            {
                // Offset into box space: rotate by the inverse (conjugate) quaternion, v + w t + q x t with t = 2 q x v.
                double vx = x - box.PosX, vy = y - box.PosY, vz = z - box.PosZ, qx = -box.QuatX, qy = -box.QuatY, qz = -box.QuatZ;
                double tx = 2 * (qy * vz - qz * vy), ty = 2 * (qz * vx - qx * vz), tz = 2 * (qx * vy - qy * vx);
                double lx = vx + box.QuatW * tx + (qy * tz - qz * ty), ly = vy + box.QuatW * ty + (qz * tx - qx * tz), lz = vz + box.QuatW * tz + (qx * ty - qy * tx);
                if (Math.Abs(lx) <= Math.Abs(box.SizeX * box.ScaleX) / 2 + margin && Math.Abs(ly) <= Math.Abs(box.SizeY * box.ScaleY) / 2 + margin
                    && Math.Abs(lz) <= Math.Abs(box.SizeZ * box.ScaleZ) / 2 + margin)
                    return true;
            }
            return false;
        }

        // ENpcCampType.Camp2: the monster camp of level-spawned fighters (Level_90005_Logic.lua GenerateNpc(monsterId, Camp2) next to the
        // player's Camp1; ENpcCampType values are bit flags, Camp1 = 1, Camp2 = 2). The shipped NpcCampRelationship table is empty, so
        // XNpcUtility.CheckTargetType treats every camp sharing no bit with the player's as enemy [DUMP48 0x1D9D100].
        private const int EnemyCamp = 2;

        // A KillEnemyGroup member (DlcQuestObjective NpcBaseId = LevelNpcBase.Id): no LevelNpc placement, so no level instance id, script
        // override, default action or interaction; hostile camp; the template's fight layout and idle FSM. Server controller like a
        // LoadNpc replicate (the caller follows with RpcActorChangeController to the player's client, which simulates it).
        internal static byte[] BuildEnemyReplicate(int levelId, int levelBaseId, (double X, double Y, double Z) position, double yawDegrees, int uuid, int incId)
        {
            var levelBase = LevelNpcBases.Value[levelBaseId];
            var fightNpc = FightNpcOf(levelBase, $"Enemy NPC base {levelBaseId}");
            Placement placement = new(EulerToQuaternion(0, yawDegrees, 0), position.X, position.Y, position.Z, 0, null, false, false);
            return Pack((ref MessagePackWriter w) =>
            {
                w.WriteArrayHeader(10);
                w.Write("XNpc");
                w.Write(BuildRepNpc(null, levelBase.FightNpcId, levelBase.Id, 0, EnemyCamp, isPlayer: false, isBackstage: false, levelBase.RolePartModelIds, actorSignificance: 1));
                w.Write(BigWorldXRpc.ServerControllerId);
                BigWorldXRpc.WriteInt(ref w, levelId);
                w.Write(true); // IsAI
                BigWorldXRpc.WriteInt(ref w, uuid);
                w.Write(0);
                w.Write(BuildLevelNpcComponents(uuid, placement, fightNpc, interactable: false, idle: true, null, false, null));
                w.Write(incId);
                w.Write(0);
            });
        }

        internal static byte[] BuildMobSpawnerNpcReplicate(int levelId, int npcTemplateId, int attribIdOverride, int camp, int decisionClusterId, (double X, double Y, double Z) position, double yawDegrees, int uuid, int incId)
        {
            if (!DlcNpcs.Value.TryGetValue(npcTemplateId, out var fightNpc))
                throw new InvalidDataException($"MobSpawner NPC template {npcTemplateId} has no Npc row.");
            int effectiveCamp = camp > 0 ? camp : EnemyCamp;
            Placement placement = new(EulerToQuaternion(0, yawDegrees, 0), position.X, position.Y, position.Z, 0, null, false, false, decisionClusterId);
            return Pack((ref MessagePackWriter w) =>
            {
                w.WriteArrayHeader(10);
                w.Write("XNpc");
                w.Write(BuildRepNpc(null, npcTemplateId, 0, 0, effectiveCamp, isPlayer: false, isBackstage: false, null, actorSignificance: 1));
                w.Write(BigWorldXRpc.ServerControllerId);
                BigWorldXRpc.WriteInt(ref w, levelId);
                w.Write(true); // IsAI
                BigWorldXRpc.WriteInt(ref w, uuid);
                w.Write(0);
                w.Write(BuildLevelNpcComponents(uuid, placement, fightNpc, interactable: false, idle: true, null, false, null, aiEnabled: true, attribIdOverride: attribIdOverride));
                w.Write(incId);
                w.Write(0);
            });
        }

        internal static byte[] BuildSceneObjectReplicate(Player player, int levelId, LevelSceneObjectTable so, int uuid, int controllerId, int incId, int? customStateOverride = null,
            (bool Completed, bool IsActive) roadAppearState = default)
        {
            HashSet<int> activatedTeleporters = player.BigWorldState.TeleporterData.TryGetValue(levelId, out List<int>? activated) ? [.. activated] : [];
            bool interactable = BigWorldActors.InteractableOverride(player.BigWorldState, levelId, BigWorldActors.SceneObjectType, so.PlaceId) ?? true;
            int customState = customStateOverride ?? so.InitialCustomState;
            return Pack((ref MessagePackWriter w) =>
            {
                w.WriteArrayHeader(10);
                w.Write("XSceneObject");
                // [BaseId, PlaceId, -1, Flags, 1]; flag 2 marks an activated teleporter (engine defaults otherwise).
                w.Write(Pack((ref MessagePackWriter c) =>
                {
                    c.WriteArrayHeader(5);
                    c.Write(so.BaseId); c.Write(so.PlaceId); c.Write(-1);
                    if (so.IsTeleporter == 1 && activatedTeleporters.Contains(so.PlaceId)) { c.WriteArrayHeader(1); c.Write(2); }
                    else c.WriteArrayHeader(0);
                    c.Write(1);
                }));
                w.Write(controllerId);
                BigWorldXRpc.WriteInt(ref w, levelId);
                w.Write(true);
                BigWorldXRpc.WriteInt(ref w, uuid);
                w.Write(0);
                w.Write(BuildSceneObjectComponents(so, interactable, BigWorldActors.BeScannedOverride(player.BigWorldState, levelId, so.PlaceId), customState, roadAppearState));
                w.Write(incId);
                w.Write(0);
            });
        }

        // Level-placed XNpc RepComponent list (retail order, 18 components). Table/config: Attrib (Npc.AttribId of the base's
        // FightNpcId), Move (placement), Animator animation (DefaultAction), FightScript (config ScriptId, else Npc.ScriptId),
        // Interactable (CanInteract). The rest are engine start-up state identical for every retail level NPC.
        // XRepMoveComponent key 2 = XRepNpcFollowMoveController [FollowMode (ENpcFollowMode), FollowModeParams (msgpack of
        // XRepNpc{Directly,Relative,NodeLock}FollowMode), IsForceTeleportEnabled, ForceTeleportRange] (dump.cs D:759904..). Level
        // actions 14001/14004/.. persist the mode as XNpcSaveData; without it here a relog re-replicates the NPC standing still.
        private static void WriteFollowController(ref MessagePackWriter w, Theatre5NpcSaveData? follow, bool paused)
        {
            // XRepNpcFollowMoveController keys 0..4; key 4 PausedCount = 14010 pause, tether = FollowMode 4 + XRepNpcTetherFollowMode [DUMP48 D:818069/818193].
            if (follow?.TetherFollowModeSaveData is { } t)
            {
                w.WriteArrayHeader(5); w.Write(4);
                w.Write(Pack((ref MessagePackWriter p) =>
                {
                    p.WriteArrayHeader(11);
                    p.Write(t.IsPlayerBecomeFollower ?? false); p.Write(t.IsFollowPlayer ?? false); p.Write(t.FollowTargetNpcPlaceId);
                    p.Write(t.LeadExpRotRadius); p.Write(t.ExpReachTime);
                    p.WriteArrayHeader(3); p.Write(t.TargetPosOffset?.X ?? 0f); p.Write(t.TargetPosOffset?.Y ?? 0f); p.Write(t.TargetPosOffset?.Z ?? 0f);
                    p.Write(t.NpcAnimAlignRadius); p.Write(t.ChaseRadius); p.Write(t.HandType); p.WriteNil(); p.WriteNil();
                }));
                w.Write(t.IsForceTeleportEnabled ?? false); w.Write(t.ForceTeleportRange); w.Write(paused ? 1 : 0);
            }
            else if (follow?.RelativeFollowModeSaveData is { } r)
            {
                w.WriteArrayHeader(5); w.Write(2);
                w.Write(Pack((ref MessagePackWriter p) =>
                {
                    p.WriteArrayHeader(10);
                    p.Write(r.IsFollowPlayer ?? false); p.Write(r.FollowTargetNpcPlaceId); p.Write(r.TargetAngle); p.Write(r.TargetRadius);
                    p.Write(r.ChaseRadius); p.Write(r.MaxIdleLagDistance); p.Write(r.IdleLookAtTargetDelayTime); p.Write(r.UseNavMesh ?? false);
                    p.Write(r.NormalFollowRadius); p.Write(r.StartFollowDelayTime);
                }));
                w.Write(r.IsForceTeleportEnabled ?? false); w.Write(r.ForceTeleportRange); w.Write(paused ? 1 : 0);
            }
            else if (follow?.DirectlyFollowModeSaveData is { } d)
            {
                w.WriteArrayHeader(5); w.Write(1);
                w.Write(Pack((ref MessagePackWriter p) =>
                {
                    p.WriteArrayHeader(7);
                    p.Write(d.IsFollowPlayer ?? false); p.Write(d.FollowTargetNpcPlaceId); p.Write(d.MaxIdleRange); p.Write(d.StartFollowRange);
                    p.Write(d.UseNavMesh ?? false); p.Write(d.IdleLookAtTarget ?? false); p.Write(d.ExpectedMovingRotateAngularSpeed);
                }));
                w.Write(false); w.Write(0f); w.Write(paused ? 1 : 0);
            }
            else if (follow?.NodeLockFollowModeSaveData is { } n)
            {
                w.WriteArrayHeader(5); w.Write(3);
                w.Write(Pack((ref MessagePackWriter p) =>
                {
                    p.WriteArrayHeader(4);
                    p.Write(n.IsFollowMasterPlayer ?? false); p.Write(n.FollowTargetNpcPlaceId); p.Write(n.LockJointName);
                    p.WriteArrayHeader(3); p.Write(n.PosOffset?.X ?? 0f); p.Write(n.PosOffset?.Y ?? 0f); p.Write(n.PosOffset?.Z ?? 0f);
                }));
                w.Write(false); w.Write(0f); w.Write(paused ? 1 : 0);
            }
            else
                w.WriteNil();
        }

        // XRepMoveComponent key 3 = XRepNpcGuideMoveController [TargetPosition XFloat3, UseNavMesh, OutOfRouteRange, StartGuideRange,
        // ReachTargetPositionRange, WaitDramaCaptionName, WaitDramaCaptionPlayProbability, IdleTurningDelayTime,
        // GuideMoveTypeMatchesTarget, GuideMoveType] [DUMP48 D:818233]; XNpcMoveComponent.StartGuideByRep restarts the walk on replicate.
        // Level action 14004 only runs on the live client (ServerThenClient), so a relog needs the saved guide here or the NPC stands still.
        private static void WriteGuideController(ref MessagePackWriter w, Theatre5NpcGuideMoveSaveData? g)
        {
            if (g is null) { w.WriteNil(); return; }
            w.WriteArrayHeader(13);
            w.WriteArrayHeader(3); w.Write(g.TargetPosition?.X ?? 0f); w.Write(g.TargetPosition?.Y ?? 0f); w.Write(g.TargetPosition?.Z ?? 0f);
            w.Write(g.UseNavMesh ?? false); w.Write(g.OutOfRouteRange); w.Write(g.StartGuideRange); w.Write(g.ReachTargetPositionRange);
            if (string.IsNullOrEmpty(g.WaitDramaCaptionName)) w.WriteNil(); else w.Write(g.WaitDramaCaptionName);
            w.Write(g.WaitDramaCaptionPlayProbability); w.Write(g.IdleTurningDelayTime); w.Write(g.GuideMoveTypeMatchesTarget ?? false); w.Write(g.GuideMoveType);
            w.Write(false); w.WriteNil(); w.Write(0); // 7.0 keys 10..12: MoveByPath, PathPtList, PathPtIndex
        }

        private readonly record struct Placement(float[] Rotation, double X, double Y, double Z, int ScriptId, string? DefaultAction, bool DisableGravity, bool CanInteract, int DecisionClusterId = 0);

        // XNpc.Init [DUMP48 0x1D59DC0]: the 16 common components, then for NeedFightLogic (Npc.NeedFightLogicType 1 = ENpcNeedFightLogicType.Need)
        // XVar and the fight set Part, Threat, Paralysis, Focus, SkillAction, Skill, NpcSkill, Hit, Protector, Resilience, Reboot (XAI only
        // for a level instance with an AI config; InputControl/SearchTarget/LockTarget/InputHandle/FightInfoRecorder are IsPlayer-only),
        // then Interactable (instance CanInteract) and Perform (every non-player NPC in BigWorld). Without the fight set a fight NPC
        // throws in XNpcMoveComponent.ControllerMove -> XNpcFSMComponent.IsNpcDoSkill every frame (live 4033 cannon, place 2) and
        // cannot cast skills. The fight set's snapshots are the engine defaults of NpcComponents (identical for a fresh spawn).
        private static readonly string[] FightLogicComponents =
        [
            "XVarComponent", "XPartComponent", "XThreatComponent", "XParalysisComponent", "XFocusComponent", "XSkillActionComponent",
            "XSkillExtendBuffComponent", "XSkillComponent", "XNpcSkillComponent", "XHitComponent", "XThrowComponent", "XProtectorComponent",
            "XNpcResilienceComponent", "XNpcReviveComponent", "XCapabilityComponent",
        ];

        // 7.0 RepAIComponent ([MessagePackObject(True)]): enables AI, FightStateTree, and LevelPlayStateTree on client-simulated NPCs.
        private static byte[] BuildAiComponentSnapshot(bool aiEnabled) => Pack((ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(7);
            w.Write("AIEnabled"); w.Write(aiEnabled);
            w.Write("FightStateTreeEnabled"); w.Write(aiEnabled);
            w.Write("AIVotes"); w.Write(0u);
            w.Write("FightTreeVotes"); w.Write(0u);
            w.Write("Data"); w.WriteNil();
            w.Write("LevelPlayStateTreeEnabled"); w.Write(aiEnabled);
            w.Write("LevelPlayTreeVotes"); w.Write(0u);
        });

        // idle: spawned without a level placement or as a combat enemy (no Perform default action), so the action FSM starts in
        // Idle (the player's engine default snapshot) instead of the placed NPCs' Perform state.
        private static byte[] BuildLevelNpcComponents(int uuid, Placement at, AscNet.Table.V2.share.statussyncfight.npc.NpcTable fightNpc, bool interactable,
            bool idle, Theatre5NpcSaveData? follow = null, bool followPaused = false, Theatre5NpcGuideMoveSaveData? guide = null, bool aiEnabled = true, int attribIdOverride = 0,
            bool ignoreAllNpcCollisions = false)
        {
            float[] q = at.Rotation;
            int attribId = attribIdOverride > 0 && DlcAttribs.Value.ContainsKey(attribIdOverride) ? attribIdOverride : fightNpc.AttribId;
            List<(string Name, byte[]? Snapshot)> components =
            [
                ("XNpcFSMComponent", Convert.FromHexString(idle ? DefaultNpcFsmHex : "92c40e93ff0dc409930002c404930002c001")),
                ("XNpcTimeComponent", Convert.FromHexString("95ca00000000ca00000000ca3f80000090c0")),
                ("XAttribComponent", BuildAttribSnapshot(attribId)),
                ("XNpcMoveComponent", Pack((ref MessagePackWriter w) =>
                {
                    w.WriteArrayHeader(7);
                    w.WriteArrayHeader(3); w.Write((float)at.X); w.Write((float)at.Y); w.Write((float)at.Z);
                    w.WriteArrayHeader(4); w.Write(q[0]); w.Write(q[1]); w.Write(q[2]); w.Write(q[3]);
                    WriteFollowController(ref w, follow, followPaused);
                    WriteGuideController(ref w, guide);
                    w.Write(0f);
                    w.WriteNil();
                    w.WriteArrayHeader(3); w.Write(0f); w.Write(0f); w.Write(0f);
                })),
                ("XNpcModelComponent", BuildModelSnapshot(fightNpc)),
                ("XEffectComponent", null),
                ("XBehaviorComponent", Convert.FromHexString("960090808090948201010000000202000000800000")),
                ("XBuffComponent", Convert.FromHexString("929000")),
                ("XOnAirComponent", Convert.FromHexString("93c200cabf800000")),
                ("XFightScriptComponent", BuildFightScriptSnapshot(at.ScriptId > 0 ? at.ScriptId : fightNpc.ScriptId)),
                // ponytail: speed-scale keys inferred from one sample (the gravity-disabled NPC lacks RunSpeed).
                ("XNpcAnimatorComponent", Pack((ref MessagePackWriter w) =>
                {
                    w.WriteArrayHeader(4); w.Write(0);
                    if (string.IsNullOrEmpty(at.DefaultAction)) w.WriteNil(); else w.Write(at.DefaultAction);
                    w.Write(0f);
                    w.WriteMapHeader(at.DisableGravity ? 1 : 2);
                    w.Write("WalkSpeed"); w.Write(1f);
                    if (!at.DisableGravity) { w.Write("RunSpeed"); w.Write(1f); }
                })),
                ("XNpcColliderComponent", Convert.FromHexString(ignoreAllNpcCollisions ? "91c3" : "91c2")),
                ("XNpcNodeComponent", null),
                ("XNpcTriggerComponent", null),
                ("XNpcDeathComponent", Convert.FromHexString("920000")),
                ("XNpcAudioComponent", Convert.FromHexString("91ca3f800000")),
            ];
            if (fightNpc.NeedFightLogicType == 1)
                foreach (string name in FightLogicComponents)
                {
                    (string _, string? defaultHex, bool _) = NpcComponents.Single(c => c.Name == name);
                    byte[]? snap = name switch
                    {
                        "XPartComponent" => BuildPartSnapshot(fightNpc, uuid),
                        "XThrowComponent" => DefaultThrowSnapshot,
                        _ => defaultHex is null ? null : Convert.FromHexString(defaultHex),
                    };
                    components.Add((name, snap));
                    // 7.0 XNpc.Init adds XAIComponent right after XVarComponent and before XPartComponent for non-player fight NPCs.
                    if (name == "XVarComponent")
                        components.Add(("XAIComponent", BuildAiComponentSnapshot(aiEnabled)));
                }
            if (at.CanInteract)
                components.Add(("XNpcInteractableComponent", Convert.FromHexString(interactable ? "91c3" : "91c2")));
            components.Add(("XNpcPerformComponent", null));
            // 7.0 XNpc.Init adds StateTree + DecisionCluster AI components after XNpcPerformComponent for combat NPCs.
            if (fightNpc.NeedFightLogicType == 1)
            {
                components.Add(("XStateTreeComponent", null));
                // 7.0 XNpcDecisionClusterComponent.PostInit skips AIConfig when IsReplicate == true, expecting
                // RepNpcDecisionClusterComponent [ClusterId] from the snapshot so TryInitClusterId/SetClusterId registers the NPC.
                byte[]? clusterSnapshot = at.DecisionClusterId > 0
                    ? Pack((ref MessagePackWriter w) => { w.WriteArrayHeader(1); BigWorldXRpc.WriteInt(ref w, at.DecisionClusterId); })
                    : null;
                components.Add(("XNpcDecisionClusterComponent", clusterSnapshot));
                components.Add(("XLevelPlayStateTreeComponent", null));
            }
            return Pack((ref MessagePackWriter w) =>
            {
                w.WriteArrayHeader(components.Count);
                foreach ((string name, byte[]? snapshot) in components)
                {
                    w.WriteArrayHeader(2);
                    if (snapshot is null) w.WriteNil(); else w.Write(snapshot);
                    w.Write(name);
                }
            });
        }

        // RepController (dump.cs D:764398) [LevelId, IsMaster, Id, PlayerId, IncId, Alive, PlayerName].
        private static void WriteRepController(ref MessagePackWriter writer, int levelId, bool isMaster, int id, int playerId, int incId, string? name)
        {
            writer.WriteArrayHeader(7);
            BigWorldXRpc.WriteInt(ref writer, levelId);
            writer.Write(isMaster);
            BigWorldXRpc.WriteInt(ref writer, id);
            BigWorldXRpc.WriteInt(ref writer, playerId);
            BigWorldXRpc.WriteInt(ref writer, incId);
            writer.Write(true);
            if (name is null)
                writer.WriteNil();
            else
                writer.Write(name);
        }

        private const int NpcFlagCount = 103, CameraCollisionTypeCount = 2;

        // XRepNpc (dump.cs D:16124, 23 keys). Player team NPC: NpcData, player camp 1. Level-placed NPC (retail): no NpcData,
        // template = LevelNpcBase.FightNpcId, level base/instance ids, neutral camp 4, role part models from LevelNpcBase.
        internal static byte[] BuildRepNpc(Theatre5WorldNpcData npc, bool isBackstage) =>
            BuildRepNpc(npc, npc.Id, 0, 0, camp: 1, isPlayer: true, isBackstage, rolePartModels: null, actorSignificance: 1);

        private static byte[] BuildLevelRepNpc(LevelNpcTable npc, AscNet.Table.V2.share.statussyncfight.npc.LevelNpcBaseTable levelBase, int tipIconQuestId, int camp = 4) =>
            BuildRepNpc(null, levelBase.FightNpcId, npc.BaseId, npc.PlaceId, camp: camp, isPlayer: false, isBackstage: false,
                levelBase.RolePartModelIds, npc.ActorSignificance, tipIconQuestId);

        private static byte[] BuildRepNpc(Theatre5WorldNpcData? npcData, int templateId, int levelBaseId, int levelInstId, int camp,
            bool isPlayer, bool isBackstage, IReadOnlyList<string>? rolePartModels, int actorSignificance, int tipIconQuestId = 0, int damageAttribSourceNpcUuid = 0)
        {
            ArrayBufferWriter<byte> buffer = new();
            MessagePackWriter writer = new(buffer);
            writer.WriteArrayHeader(damageAttribSourceNpcUuid != 0 ? 28 : 23);
            if (npcData is null) writer.WriteNil(); else writer.WriteRaw(MessagePackSerializer.Serialize(npcData)); // NpcData
            BigWorldXRpc.WriteInt(ref writer, templateId); // TemplateId
            writer.Write(levelBaseId); // LevelBaseTableId
            writer.Write(levelInstId); // LevelInstTableId
            writer.Write(camp); // Camp
            writer.Write(isPlayer); // IsPlayer
            writer.Write(isBackstage); // IsBackState: team members other than CurNpcPos wait backstage
            // Flags: one counter per ENpcFlag (ENpcFlag.End = 103 in 7.0 XDlcFightEnum.lua), all clear
            // at spawn; XNpc.CheckFlag indexes it directly.
            writer.WriteArrayHeader(NpcFlagCount);
            for (int i = 0; i < NpcFlagCount; i++)
                writer.Write(0);
            writer.WriteArrayHeader(0); // WeaponEquipIds
            writer.WriteArrayHeader(0); // SpearEquipIds
            // CameraCollisionEnabledArr: one bool per ECameraCollisionType (2), enabled at spawn (engine default).
            writer.WriteArrayHeader(CameraCollisionTypeCount);
            for (int i = 0; i < CameraCollisionTypeCount; i++)
                writer.Write(true);
            writer.Write(0); // CameraConfigId: Level default camera
            // HideFlags: ENpcHideFlags.Backstage (2, dump48 D:814003) for team members waiting backstage (retail
            // babylonia.pcap 979); without it they render visible in their unanimated bind pose.
            writer.Write(isBackstage ? 2 : 0);
            // RolePartModelData: {PartModelId: nil} per LevelNpcBase.RolePartModelIds, nil without parts.
            List<string> parts = rolePartModels?.Where(part => !string.IsNullOrEmpty(part)).ToList() ?? [];
            if (parts.Count == 0) writer.WriteNil();
            else
            {
                writer.WriteMapHeader(parts.Count);
                foreach (string part in parts) { writer.Write(part); writer.WriteNil(); }
            }
            writer.Write(2); // GravityType: EGravityType.FreeFall (7.0: None=0, Jump=1, FreeFall=2)
            writer.Write(FightFloat("JumpGravity"));
            writer.Write(FightFloat("FreeFallGravity"));
            writer.Write(false); // CtrlBackstageByStreaming
            writer.Write(tipIconQuestId); // TipIconQuestId (level NPCs: SetNpcQuestTipIconActive state)
            writer.Write(actorSignificance); // ActorSignificance (player: Level1; level NPCs: config)
            writer.Write(0); // KillerNpcUUID
            writer.Write(0); // KillerMagicId
            writer.WriteArrayHeader(0); // SpecialStates
            if (damageAttribSourceNpcUuid != 0)
            {
                writer.Write(0); // TranslateDamageMagicTarget
                BigWorldXRpc.WriteInt(ref writer, damageAttribSourceNpcUuid); // DamageAttribSourceNpcUUID (XLua-wrapped int tag for P2P peer UID)
                writer.Write(0); // SpawnerPlaceId (must stay 0 or XNpc.SetSpawner logs a missing spawner error)
                writer.Write(0); // SpawnerGroupId
                writer.Write(0); // SpawnerWaveNumber
            }
            writer.Flush();
            return buffer.WrittenMemory.ToArray();
        }

        private static float FightFloat(string key) =>
            float.Parse(FightConfig.Value.Single(row => row.Key == key).Value, System.Globalization.CultureInfo.InvariantCulture);

        #endregion

        #region LoadComplete bootstrap

        internal static void SendPendingStartFightNotify(Session session)
        {
            if (!session.PendingBigWorldStartFightNotify)
                return;
            session.PendingBigWorldStartFightNotify = false;
            session.SendPush(new StartFightNotify());
        }

        internal static void SetCombatState(Session session, int levelId, bool inCombat)
        {
            int playerId = checked((int)session.player.PlayerData.Id);
            session.SendPush("XRpcCommon", BigWorldXRpc.Common("RpcSetCombatState",
                MessagePackSerializer.Serialize(new Dictionary<string, object>
                {
                    ["PlayerId"] = playerId,
                    ["IsInCombat"] = inCombat,
                    ["SourceId"] = 0L,
                }), levelId));
        }

        // Online-mode server engine bootstrap after LoadCompleteResponse (retail order: ecology state, RL-object check,
        // [quest nav points], combat state, begin update).
        internal static void SendPendingLoadCompleteXRpc(Session session)
        {
            if (!session.PendingBigWorldLoadCompleteXRpc)
                return;
            session.PendingBigWorldLoadCompleteXRpc = false;
            int levelId = ActiveLevelId(session);
            // No ecology-construct clear state is persisted: both dictionaries are empty.
            session.SendPush("XRpcCommon", BigWorldXRpc.Common("RpcEcologyConstructClearStateUpdateNotify",
                BigWorldXRpc.Args(new Dictionary<int, int>(), new Dictionary<int, int>()), 0));
            session.SendPush("XRpcCommon", BigWorldXRpc.Common("RpcBeginCheckRLObjectCompleted", BigWorldXRpc.Args(), levelId));
            // The world is entered out of combat until hostile enemies spawn.
            SetCombatState(session, levelId, inCombat: false);
            float elapsed = (float)Math.Max(0D, (DateTime.UtcNow - session.BigWorldFightStartedAt).TotalSeconds);
            session.SendPush("XRpcCommon", BigWorldXRpc.Common("RpcBeginUpdateLevel", BigWorldXRpc.Args(elapsed), levelId));
        }

        #endregion

        #region XRpc

        [RequestPacketHandler("XRpcCommon")]
        public static void XRpcCommonRequestHandler(Session session, Packet.Request packet)
        {
            if (!BigWorldXRpc.TryRead(packet.Content, out string rpcName, out byte[] args, out int levelId, out _))
            {
                session.SendResponse(new XRpcCommonResponse { Code = CodeInvalidRequest }, packet.Id);
                return;
            }
            // A server-run level switch (RpcPlayerSwitchLevelNotify) has no LoadComplete: its level-start pushes go out when
            // the client reports the new level loaded; without them the client never leaves the loading screen.
            if (rpcName == "RpcPlayerEnterLevelComplete")
                SendPendingLoadCompleteXRpc(session);
            if (rpcName == "XRpcRemoveActor" && args.Length > 0)
            {
                try
                {
                    object?[] decoded = MessagePackSerializer.Deserialize<object?[]>(args, Packet.InboundOptions);
                    if (decoded is { Length: >= 2 })
                    {
                        int removeLevelId = TryReadActorInt(decoded[0], out int lvl) && lvl > 0
                            ? lvl
                            : (levelId > 0 ? levelId : ActiveLevelId(session));
                        if (TryReadActorInt(decoded[1], out int actorId) && actorId > 0)
                            BigWorldActors.UntrackClientChildActor(session, removeLevelId, actorId);
                    }
                }
                catch (MessagePackSerializationException) { }
            }
            // RpcResumeFight releases the suspended action lists AFTER its response (retail 1777 follows resp 719).
            int? resumeCount = null;
            Action? afterResponse = null;
            int code = rpcName switch
            {
                "RpcPlayerInteractRequest" => HandlePlayerInteract(session, args),
                "RpcSwitchPlayerNpcRequest" => HandleSwitchPlayerNpc(session, args),
                "RpcSwitchPlayerSelfNpcIn" => HandleSwitchPlayerSelfNpc(session, args, levelId, active: true),
                "RpcSwitchPlayerSelfNpcOut" => HandleSwitchPlayerSelfNpc(session, args, levelId, active: false),
                "RpcChangeCharStayStateRequest" => HandleChangeCharStayState(session, args),
                "RpcSwitchCharRequest" => HandleSwitchChar(session, args),
                "RpcPlayerSwitchLevelRequest" => HandlePlayerSwitchLevel(session, args, out afterResponse),
                "RpcLevelActionClientExecuteFinish" => BigWorldLevelActions.HandleClientExecuteFinish(session, args),
                "RpcPauseFight" => HandlePauseCount(session, args, out _, pause: true),
                "RpcResumeFight" => HandlePauseCount(session, args, out resumeCount, pause: false),
                _ when BigWorldBtRuntime.HandleXRpc(session, rpcName, args, out int btCode) => btCode,
                _ => BigWorldQuestModule.TryHandleXRpc(session, rpcName, args, levelId) ? 0 : AcknowledgeEngineRpc(session, rpcName)
            };
            if (rpcName == "RpcPlayerEnterLevelComplete")
            {
                int enteredLevelId = levelId > 0 ? levelId : ActiveLevelId(session);
                bool isMainline = BigWorldMainlineModule.IsMainlineWorld(session.BigWorldWorldId);
                Action? prev = afterResponse;
                afterResponse = () =>
                {
                    prev?.Invoke();
                    foreach ((int teamUuid, int teamNpcId) in BigWorldActors.InitialTeamMembers(session, enteredLevelId))
                        SendNpcScriptInit(session, enteredLevelId, teamUuid, teamNpcId);
                    if (isMainline)
                        BigWorldBtRuntime.OnMainlineLevelEntered(session, enteredLevelId);
                    else
                        BigWorldP2PHub.OnLevelEntered(session, enteredLevelId);
                };
            }
            session.SendResponse(new XRpcCommonResponse { Code = code }, packet.Id);
            if (resumeCount is { } count)
                BigWorldLevelActions.OnPauseCount(session, count);
            afterResponse?.Invoke();
            BigWorldQuestRuntime.Tick(session);
        }

        // 7.0 RpcSwitchPlayerSelfNpcIn/Out [LevelId]: toggles the standing PlayerSelfNpc avatar on ForceUsePlayerSelfNpc levels.
        private static int HandleSwitchPlayerSelfNpc(Session session, byte[] args, int envelopeLevelId, bool active)
        {
            int targetLevel = envelopeLevelId > 0 ? envelopeLevelId : ActiveLevelId(session);
            if (args.Length > 0)
            {
                try
                {
                    object?[] values = MessagePackSerializer.Deserialize<object?[]>(args, Packet.InboundOptions);
                    if (values.Length > 0 && TryReadActorInt(values[0], out int payloadLevel) && payloadLevel > 0)
                        targetLevel = payloadLevel;
                }
                catch (MessagePackSerializationException) { }
            }
            BigWorldActors.SetPlayerSelfNpcActive(session, targetLevel, active);
            return 0;
        }

        // RpcPauseFight/RpcResumeFight [PauseCount]: the client's pause count after the change. Pause applies at once;
        // Resume is applied by the caller after the response.
        private static int HandlePauseCount(Session session, byte[] args, out int? resumeCount, bool pause)
        {
            resumeCount = null;
            object?[] values = MessagePackSerializer.Deserialize<object?[]>(args, Packet.InboundOptions);
            if (values.Length < 1)
                return CodeInvalidRequest;
            int count = BigWorldXRpc.ToInt(values[0]);
            if (pause) BigWorldLevelActions.OnPauseCount(session, count);
            else resumeCount = count;
            return 0;
        }

        [RequestPacketHandler("XRpcComponentAction")]
        public static void XRpcComponentActionRequestHandler(Session session, Packet.Request packet)
        {
            if (!BigWorldXRpc.TryRead(packet.Content, out string rpcName, out byte[] args, out int levelId, out int actorUuid))
            {
                session.SendResponse(new XRpcComponentActionResponse { Code = CodeInvalidRequest }, packet.Id);
                return;
            }
            if (rpcName == "XRpcNpcPositionAndRotation")
                PersistNpcPosition(session, args, levelId, actorUuid);
            else if (rpcName == "RpcChangeActorScannedStateNotify")
                PersistBeScanned(session, args, levelId, actorUuid);
            else if (rpcName == "RpcTriggerInteractNotify")
                HandleTriggerInteractNotify(session, args, levelId, actorUuid);
            else if (rpcName == "RpcSceneObjectConditionActionExecuteRequest")
                HandleSceneObjectConditionActionExecute(session, args, levelId, actorUuid);
            else if (rpcName == "RpcRoadDynamicAppearCompletedRequest")
            {
                if (BigWorldActors.TryGetPlaceId(session, levelId, BigWorldActors.SceneObjectType, actorUuid, out int roadPlaceId))
                    BigWorldActionHandlers.MarkRoadDynamicAppearCompleted(session, levelId, roadPlaceId);
            }
            else if (rpcName == "RpcVarNoteSetRequest")
                BigWorldBtRuntime.HandleVarNoteSetRequest(session, levelId, actorUuid, args);
            else if (rpcName is "RpcSetEnergy" or "RpcSetEnergyRequest" or "RpcChangeEnergyFloatRequest" or "RpcChangeAttrib" or "RpcChangeAttribRequest")
                BigWorldBtRuntime.HandleEnergyChangeComponentRpc(session, levelId, actorUuid, rpcName, args);
            else if (BigWorldMainlineModule.IsMainlineWorld(session.BigWorldWorldId)
                && rpcName is "XRpcSkillActionCastSkillAction" or "XRpcSkillActionCastSkillActionToPosition"
                    or "RpcCastSkillActionToSearchTarget" or "RpcCastSkillActionToSceneObject")
            {
                int skillActionId = 0;
                if (args.Length > 0)
                {
                    try
                    {
                        object?[] decoded = MessagePackSerializer.Deserialize<object?[]>(args, Packet.InboundOptions);
                        if (decoded.Length > 0 && decoded[0] is not null)
                            skillActionId = BigWorldXRpc.ToInt(decoded[0]);
                    }
                    catch (MessagePackSerializationException) { }
                }
                BigWorldBtRuntime.OnNpcCombatStatisticEvent(
                    session,
                    levelId > 0 ? levelId : ActiveLevelId(session),
                    actorUuid,
                    BigWorldBtRuntime.EventCastSkill | BigWorldBtRuntime.EventExecuteEnemy,
                    skillActionId);
                AcknowledgeEngineRpc(session, rpcName);
            }
            else
                AcknowledgeEngineRpc(session, rpcName);
            session.SendResponse(new XRpcComponentActionResponse(), packet.Id);
            BigWorldQuestRuntime.Tick(session);
        }

        // RpcChangeActorScannedStateNotify [BeScanned] (RpcChangeActorScannedStateNotify.Key 0).
        private static void PersistBeScanned(Session session, byte[] argsPayload, int levelId, int actorUuid)
        {
            object?[] args = MessagePackSerializer.Deserialize<object?[]>(argsPayload, Packet.InboundOptions);
            if (args.Length >= 1 && args[0] is bool beScanned)
                BigWorldActors.SetBeScanned(session, levelId, actorUuid, beScanned);
        }

        // Client actor-level XRpcs (XRpcNpcSetActiveNotify, XRpcTeleportResetOnGround ...): engine state the client
        // simulates; retail answers each with XRpcActorActionResponse {Code 0} (babylonia.pcap 221/222/385).
        [RequestPacketHandler("XRpcActorAction")]
        public static void XRpcActorActionRequestHandler(Session session, Packet.Request packet)
        {
            if (!BigWorldXRpc.TryRead(packet.Content, out string rpcName, out byte[] args, out int envLevelId, out int actorUuid))
            {
                session.SendResponse(new XRpcActorActionResponse { Code = CodeInvalidRequest }, packet.Id);
                return;
            }
            if (BigWorldMainlineModule.IsMainlineWorld(session.BigWorldWorldId))
            {
                if (rpcName is "XRpcNpcDieRequest" or "XRpcNpcDie" or "XRpcNpcDeath")
                {
                    int targetUuid = actorUuid;
                    if (rpcName == "XRpcNpcDieRequest" && args.Length > 0)
                    {
                        try
                        {
                            object?[] decoded = MessagePackSerializer.Deserialize<object?[]>(args, Packet.InboundOptions);
                            if (decoded.Length > 0 && decoded[0] is not null)
                                targetUuid = BigWorldXRpc.ToInt(decoded[0]);
                        }
                        catch (MessagePackSerializationException) { }
                    }
                    int deathLevelId = envLevelId > 0 ? envLevelId : ActiveLevelId(session);
                    BigWorldBtRuntime.OnNpcDeath(session, deathLevelId, targetUuid);
                    BigWorldMobSpawner.OnNpcDied(session, deathLevelId, targetUuid);
                    BigWorldPresentScriptFlow.OnNpcDied(session, deathLevelId, targetUuid);
                }
            }
            else
            {
                BigWorldQuestRuntime.HandleNpcDeath(session, rpcName, args, actorUuid);
                if (rpcName == "XRpcNpcSyncBehavior")
                {
                    int behaviorLevelId = envLevelId > 0 ? envLevelId : ActiveLevelId(session);
                    if (BigWorldP2PHub.IsPublicHubLevel(behaviorLevelId))
                    {
                        int curNpcPos;
                        lock (Session.GetPlayerOperationLock(session.player.PlayerData.Id))
                            curNpcPos = session.player.BigWorldState.CurNpcPos;
                        if (actorUuid > 0
                            && actorUuid == BigWorldActors.ActivePlayerNpcUuid(session, behaviorLevelId, curNpcPos)
                            && TryParseNpcSyncBehavior(args, out P2PBigWorldBehavior behavior))
                        {
                            BigWorldP2PHub.OnLocalBehavior(session, behaviorLevelId, behavior);
                        }
                    }
                }
            }
            if (rpcName == "RpcMissileDestroy" && actorUuid > 0)
                BigWorldActors.UntrackClientChildActor(session, envLevelId > 0 ? envLevelId : ActiveLevelId(session), actorUuid);
            AcknowledgeEngineRpc(session, rpcName);
            session.SendResponse(new XRpcActorActionResponse(), packet.Id);
        }

        // 7.0 XRpcNpcSyncBehavior [BehaviorType, Float3?, Int?, Float?, String?]
        // (XRpcNpcSyncBehaviorFormatter 0x180bb3c80; each XFloat3 is a 3-float array via XFloat3Formatter 0x180bbfdc0).
        internal static bool TryParseNpcSyncBehavior(byte[] argsPayload, out P2PBigWorldBehavior behavior)
        {
            behavior = null!;
            if (argsPayload is not { Length: > 0 })
                return false;
            try
            {
                MessagePackReader reader = new(argsPayload);
                int count = reader.ReadArrayHeader();
                if (count < 1 || count > 8)
                    return false;
                int behaviorType = reader.ReadInt32();

                List<float[]> float3 = [];
                if (count >= 2 && !reader.TryReadNil())
                {
                    int n = reader.ReadArrayHeader();
                    if (n < 0 || n > 4)
                        return false;
                    for (int i = 0; i < n; i++)
                    {
                        if (reader.ReadArrayHeader() != 3)
                            return false;
                        float x = reader.ReadSingle();
                        float y = reader.ReadSingle();
                        float z = reader.ReadSingle();
                        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
                            return false;
                        float3.Add([x, y, z]);
                    }
                }

                List<int> ints = [];
                if (count >= 3 && !reader.TryReadNil())
                {
                    int n = reader.ReadArrayHeader();
                    if (n < 0 || n > 8)
                        return false;
                    for (int i = 0; i < n; i++)
                        ints.Add(reader.ReadInt32());
                }

                List<float> floats = [];
                if (count >= 4 && !reader.TryReadNil())
                {
                    int n = reader.ReadArrayHeader();
                    if (n < 0 || n > 8)
                        return false;
                    for (int i = 0; i < n; i++)
                    {
                        float f = reader.ReadSingle();
                        if (!float.IsFinite(f))
                            return false;
                        floats.Add(f);
                    }
                }

                List<string> strings = [];
                if (count >= 5 && !reader.TryReadNil())
                {
                    int n = reader.ReadArrayHeader();
                    if (n < 0 || n > 4)
                        return false;
                    for (int i = 0; i < n; i++)
                    {
                        string s = reader.ReadString() ?? string.Empty;
                        if (s.Length > 64)
                            return false;
                        strings.Add(s);
                    }
                }

                behavior = new P2PBigWorldBehavior
                {
                    BehaviorType = behaviorType,
                    Float3 = float3,
                    Ints = ints,
                    Floats = floats,
                    Strings = strings,
                };
                return true;
            }
            catch (Exception ex) when (ex is MessagePackSerializationException or InvalidOperationException or EndOfStreamException)
            {
                return false;
            }
        }

        internal static byte[] BuildNpcSyncBehaviorArgs(P2PBigWorldBehavior behavior) => Pack((ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(5);
            BigWorldXRpc.WriteInt(ref w, behavior.BehaviorType);
            if (behavior.Float3 is { Count: > 0 } float3)
            {
                w.WriteArrayHeader(float3.Count);
                foreach (float[] v in float3)
                {
                    w.WriteArrayHeader(3);
                    w.Write(v[0]);
                    w.Write(v[1]);
                    w.Write(v[2]);
                }
            }
            else
            {
                w.WriteNil();
            }

            if (behavior.Ints is { Count: > 0 } ints)
            {
                w.WriteArrayHeader(ints.Count);
                foreach (int v in ints)
                    BigWorldXRpc.WriteInt(ref w, v);
            }
            else
            {
                w.WriteNil();
            }

            if (behavior.Floats is { Count: > 0 } floats)
            {
                w.WriteArrayHeader(floats.Count);
                foreach (float v in floats)
                    w.Write(v);
            }
            else
            {
                w.WriteNil();
            }

            if (behavior.Strings is { Count: > 0 } strings)
            {
                w.WriteArrayHeader(strings.Count);
                foreach (string s in strings)
                    w.Write(s);
            }
            else
            {
                w.WriteNil();
            }
        });

        // Client-created actors (7.0 XRpcActorReplicate [Type, Rep, ControllerId, LevelId, IsAI, UUID, ParentUUID, Components,
        // ControllerIncId, PlayerId]): the controlling client replicates actors it spawns itself,
        // e.g. the heavy-artillery shells (XMissile) in 4033. The client simulates them alone (single player), so the server
        // validates the envelope against the session and acknowledges with XRpcActorReplicateResponse {Code}; nothing
        // is persisted or relayed. AscNet policy [INF]: no retail capture shows this request (babylonia.pcap has no shots).
        [RequestPacketHandler("XRpcActorReplicate")]
        public static void XRpcActorReplicateRequestHandler(Session session, Packet.Request packet)
        {
            object?[]? rep = null;
            try { rep = MessagePackSerializer.Deserialize<object?[]>(packet.Content, Packet.InboundOptions); }
            catch (MessagePackSerializationException) { }
            double level = 0;
            bool valid = rep is { Length: >= 10 } && rep[0] is string { Length: > 0 }
                && session.BigWorldWorldId != 0
                && BigWorldXRpc.TryToDouble(rep[2], out double controller) && (int)controller == BigWorldXRpc.PlayerControllerId
                && BigWorldXRpc.TryToDouble(rep[3], out level) && (int)level == ActiveLevelId(session)
                && rep[4] is bool;
            if (valid && rep is not null)
            {
                int childUuid = TryReadActorInt(rep[5], out int u) ? u : 0;
                int parentUuid = TryReadActorInt(rep[6], out int p) ? p : 0;
                int launcherUuid = 0;
                if (rep[0] is "XMissile" && rep[1] is byte[] { Length: > 0 } content)
                {
                    try
                    {
                        object?[]? missile = MessagePackSerializer.Deserialize<object?[]>(content, Packet.InboundOptions);
                        if (missile is { Length: > 1 } && TryReadActorInt(missile[1], out int l))
                            launcherUuid = l;
                    }
                    catch (MessagePackSerializationException) { }
                }
                if (childUuid > 0 && (parentUuid > 0 || launcherUuid > 0))
                    BigWorldActors.TrackClientChildActor(session, (int)level, childUuid, parentUuid, launcherUuid);
            }
            session.SendResponse(new XRpcActorReplicateResponse { Code = valid ? 0 : CodeInvalidRequest }, packet.Id);
        }

        // Client-simulated combat/engine RPCs (RpcPauseFight, RepBuff, RpcPlayerEnterLevelComplete ...) carry no state
        // AscNet persists; retail acknowledges every client XRpc with Code 0.
        private static bool TryReadActorInt(object? raw, out int value)
        {
            if (BigWorldXRpc.TryToDouble(raw, out double d) && double.IsFinite(d) && d >= int.MinValue && d <= int.MaxValue)
            {
                value = (int)d;
                return true;
            }
            value = 0;
            return false;
        }
        private static int AcknowledgeEngineRpc(Session session, string rpcName)
        {
            session.log.Debug($"BigWorld XRpc {rpcName} acknowledged (client-simulated).");
            return 0;
        }

        // 7.0 RpcSwitchPlayerNpcRequest [LevelId, CharacterId, NpcId, IsTrial, Vector3 Position (3 bare inline floats via
        // XMsgPackCustomResolver), CamBlendTime, KeyId, OutState] -> RpcSwitchPlayerNpc [LevelId, Pos, Position, CamBlendTime,
        // KeyId, OutState].
        private static int HandleSwitchPlayerNpc(Session session, byte[] argsPayload)
        {
            int levelId, characterId, keyId = 0, outState = 0;
            float posX = 0f, posY = 0f, posZ = 0f, camBlendTime = 0f;
            try
            {
                MessagePackReader reader = new(argsPayload);
                int count = reader.ReadArrayHeader();
                if (count < 3)
                    return CodeInvalidRequest;
                levelId = reader.ReadInt32();
                characterId = reader.ReadInt32();
                _ = reader.ReadInt32(); // NpcId
                if (count >= 4 && !reader.End)
                    _ = reader.ReadBoolean(); // IsTrial
                if (count >= 5 && !reader.End)
                {
                    posX = reader.ReadSingle();
                    posY = reader.ReadSingle();
                    posZ = reader.ReadSingle();
                }
                if (count >= 6 && !reader.End)
                    camBlendTime = reader.ReadSingle();
                if (count >= 7 && !reader.End)
                    keyId = reader.ReadInt32();
                if (count >= 8 && !reader.End)
                    outState = reader.ReadInt32();
            }
            catch (MessagePackSerializationException)
            {
                return CodeInvalidRequest;
            }
            bool isMainline = BigWorldMainlineModule.IsMainlineWorld(session.BigWorldWorldId);
            List<Theatre5WorldNpcData> npcs = isMainline
                ? BigWorldTrialTeam.BuildEffectiveMainlineTeam(session)
                : BuildNpcList(session.player);
            int pos = npcs.FindIndex(npc => npc.Character?.Id == characterId);
            if (pos < 0 || levelId != ActiveLevelId(session))
                return CodeInvalidRequest;
            if (isMainline)
            {
                BigWorldBtRuntime.SetMainlineCurNpcPos(session, pos);
            }
            else
            {
                session.player.BigWorldState.CurNpcPos = pos;
                session.player.Save();
            }
            if (float.IsFinite(posX) && float.IsFinite(posY) && float.IsFinite(posZ)
                && (posX != 0f || posY != 0f || posZ != 0f))
                BigWorldActors.SetPlayerPosition(session, levelId, posX, posY, posZ);
            byte[] pushArgs = Pack((ref MessagePackWriter w) =>
            {
                w.WriteArrayHeader(6);
                BigWorldXRpc.WriteInt(ref w, levelId);
                BigWorldXRpc.WriteInt(ref w, pos);
                w.Write(posX); w.Write(posY); w.Write(posZ);
                w.Write(camBlendTime);
                BigWorldXRpc.WriteInt(ref w, keyId);
                BigWorldXRpc.WriteInt(ref w, outState);
            });
            session.SendPush("XRpcCommon", BigWorldXRpc.Common("RpcSwitchPlayerNpc", pushArgs, levelId));
            if (!isMainline)
                BigWorldP2PHub.OnLocalAvatarChanged(session);
            return 0;
        }

        private static int FindTeamNpcPos(List<Theatre5WorldNpcData> team, int characterId, int npcId, bool isTrial)
        {
            int pos = team.FindIndex(npc =>
                npc.Character?.Id == characterId && npc.Id == npcId && (npc.TrialId > 0) == isTrial);
            if (pos >= 0 || (characterId > 0 && npcId > 0))
                return pos;
            if (characterId == 0)
                return npcId > 0 ? team.FindIndex(npc => npc.Id == npcId && (npc.TrialId > 0) == isTrial) : -1;
            return team.FindIndex(npc => npc.Character?.Id == characterId && (npc.TrialId > 0) == isTrial);
        }

        // 7.0 RpcChangeCharStayStateRequest [LevelId, CharacterId, NpcId, IsTrial, State, Vector3 Position (3 bare inline
        // floats), RequestId] -> RpcChangeCharStayStateResponse [LevelId, Pos, State, Position, RequestId, Success].
        private static int HandleChangeCharStayState(Session session, byte[] argsPayload)
        {
            int levelId, characterId, npcId, state, requestId = 0;
            bool isTrial;
            float posX = 0f, posY = 0f, posZ = 0f;
            try
            {
                MessagePackReader reader = new(argsPayload);
                int count = reader.ReadArrayHeader();
                if (count < 5)
                    return CodeInvalidRequest;
                levelId = reader.ReadInt32();
                characterId = reader.ReadInt32();
                npcId = reader.ReadInt32();
                isTrial = reader.ReadBoolean();
                state = reader.ReadInt32();
                if (count >= 6 && !reader.End)
                {
                    posX = reader.ReadSingle();
                    posY = reader.ReadSingle();
                    posZ = reader.ReadSingle();
                }
                if (count >= 7 && !reader.End)
                    requestId = reader.ReadInt32();
            }
            catch (Exception ex) when (ex is MessagePackSerializationException or InvalidOperationException or EndOfStreamException)
            {
                return CodeInvalidRequest;
            }
            if (levelId != ActiveLevelId(session))
                return CodeInvalidRequest;
            bool isMainline = BigWorldMainlineModule.IsMainlineWorld(session.BigWorldWorldId);
            List<Theatre5WorldNpcData> team = isMainline
                ? BigWorldTrialTeam.BuildEffectiveMainlineTeam(session)
                : BuildNpcList(session.player);
            int pos = FindTeamNpcPos(team, characterId, npcId, isTrial);
            if (!float.IsFinite(posX) || !float.IsFinite(posY) || !float.IsFinite(posZ))
            {
                posX = 0f;
                posY = 0f;
                posZ = 0f;
            }
            byte[] pushArgs = Pack((ref MessagePackWriter w) =>
            {
                w.WriteArrayHeader(6);
                BigWorldXRpc.WriteInt(ref w, levelId);
                BigWorldXRpc.WriteInt(ref w, pos >= 0 ? pos : -1);
                BigWorldXRpc.WriteInt(ref w, state);
                w.Write(posX); w.Write(posY); w.Write(posZ);
                BigWorldXRpc.WriteInt(ref w, requestId);
                w.Write(pos >= 0);
            });
            session.SendPush("XRpcCommon", BigWorldXRpc.Common("RpcChangeCharStayStateResponse", pushArgs, levelId));
            return 0;
        }

        // 7.0 RpcSwitchCharRequest [LevelId, ContextId, KeyId, OutCharacterId, OutNpcId, OutIsTrial, InCharacterId, InNpcId,
        // InIsTrial, OutState, Vector3 Position (3 bare inline floats), CamBlendTime, ...] -> RpcSwitchCharResponse
        // [LevelId, ContextId, KeyId, OutPos, InPos, OutState, Position, CamBlendTime, Success].
        private static int HandleSwitchChar(Session session, byte[] argsPayload)
        {
            int levelId, contextId, keyId, outCharacterId, outNpcId, inCharacterId, inNpcId, outState = 0;
            bool outIsTrial, inIsTrial;
            float posX = 0f, posY = 0f, posZ = 0f, camBlendTime = 0f;
            try
            {
                MessagePackReader reader = new(argsPayload);
                int count = reader.ReadArrayHeader();
                if (count < 9)
                    return CodeInvalidRequest;
                levelId = reader.ReadInt32();
                contextId = reader.ReadInt32();
                keyId = reader.ReadInt32();
                outCharacterId = reader.ReadInt32();
                outNpcId = reader.ReadInt32();
                outIsTrial = reader.ReadBoolean();
                inCharacterId = reader.ReadInt32();
                inNpcId = reader.ReadInt32();
                inIsTrial = reader.ReadBoolean();
                if (count >= 10 && !reader.End)
                    outState = reader.ReadInt32();
                if (count >= 11 && !reader.End)
                {
                    posX = reader.ReadSingle();
                    posY = reader.ReadSingle();
                    posZ = reader.ReadSingle();
                }
                if (count >= 12 && !reader.End)
                    camBlendTime = reader.ReadSingle();
            }
            catch (Exception ex) when (ex is MessagePackSerializationException or InvalidOperationException or EndOfStreamException)
            {
                return CodeInvalidRequest;
            }
            if (levelId != ActiveLevelId(session))
                return CodeInvalidRequest;
            bool isMainline = BigWorldMainlineModule.IsMainlineWorld(session.BigWorldWorldId);
            List<Theatre5WorldNpcData> team = isMainline
                ? BigWorldTrialTeam.BuildEffectiveMainlineTeam(session)
                : BuildNpcList(session.player);
            int outPos = FindTeamNpcPos(team, outCharacterId, outNpcId, outIsTrial);
            int inPos = FindTeamNpcPos(team, inCharacterId, inNpcId, inIsTrial);
            bool success = inPos >= 0;
            if (success)
            {
                if (isMainline)
                {
                    BigWorldBtRuntime.SetMainlineCurNpcPos(session, inPos);
                }
                else
                {
                    session.player.BigWorldState.CurNpcPos = inPos;
                    session.player.Save();
                }
                if (float.IsFinite(posX) && float.IsFinite(posY) && float.IsFinite(posZ)
                    && (posX != 0f || posY != 0f || posZ != 0f))
                    BigWorldActors.SetPlayerPosition(session, levelId, posX, posY, posZ);
            }
            if (!float.IsFinite(posX) || !float.IsFinite(posY) || !float.IsFinite(posZ))
            {
                posX = 0f;
                posY = 0f;
                posZ = 0f;
            }
            if (!float.IsFinite(camBlendTime))
                camBlendTime = 0f;
            byte[] pushArgs = Pack((ref MessagePackWriter w) =>
            {
                w.WriteArrayHeader(9);
                BigWorldXRpc.WriteInt(ref w, levelId);
                BigWorldXRpc.WriteInt(ref w, contextId);
                BigWorldXRpc.WriteInt(ref w, keyId);
                BigWorldXRpc.WriteInt(ref w, outPos >= 0 ? outPos : -1);
                BigWorldXRpc.WriteInt(ref w, inPos >= 0 ? inPos : -1);
                BigWorldXRpc.WriteInt(ref w, outState);
                w.Write(posX); w.Write(posY); w.Write(posZ);
                w.Write(camBlendTime);
                w.Write(success);
            });
            session.SendPush("XRpcCommon", BigWorldXRpc.Common("RpcSwitchCharResponse", pushArgs, levelId));
            if (success && !isMainline)
                BigWorldP2PHub.OnLocalAvatarChanged(session);
            return 0;
        }

        // XRpcNpcPositionAndRotation [X, Y, Z, QX, QY, QZ, QW, PosSyncType, RotSyncType, MoveType, OnAirType, ...] [DUMP48
        // XRpcNpcPositionAndRotation]. Only the controlled team member on the ground is saved: an airborne report (OnAirType
        // != OnGround; live: a character that fell through a missing floor reported y=-62) or a backstage member's pose would
        // be what a relog respawns at; the previous grounded pose (else the level entry pose) stays.
        private static void PersistNpcPosition(Session session, byte[] argsPayload, int levelId, int actorUuid)
        {
            if (!TryParseNpcPositionAndRotation(argsPayload, out BigWorldNpcPoseUpdate pose))
                return;
            if (BigWorldMainlineModule.IsMainlineWorld(session.BigWorldWorldId))
            {
                int activePos = BigWorldBtRuntime.GetMainlineCurNpcPos(session);
                if (actorUuid == BigWorldActors.ActivePlayerNpcUuid(session, levelId, activePos))
                    BigWorldActors.SetPlayerPosition(session, levelId, pose.X, pose.Y, pose.Z);
                return;
            }
            BigWorldPlayerState state = session.player.BigWorldState;
            bool playerNpc = BigWorldActors.IsPlayerTeamUuid(session, levelId, actorUuid);
            if (!playerNpc)
            {
                BigWorldActors.TrackNpcPose(session, levelId, actorUuid, new BigWorldVector3 { X = pose.X, Y = pose.Y, Z = pose.Z },
                    new BigWorldVector4 { X = pose.Qx, Y = pose.Qy, Z = pose.Qz, W = pose.Qw });
                return;
            }
            if (actorUuid != BigWorldActors.ActivePlayerNpcUuid(session, levelId, state.CurNpcPos))
                return;
            BigWorldActors.SetPlayerPosition(session, levelId, pose.X, pose.Y, pose.Z);
            // Publish only the single active controlled player avatar (excluding follower LevelNpcs like Lucia & backstage team).
            BigWorldP2PHub.OnLocalPose(session, levelId, pose);
            if (pose.OnAirType != 0)
                return;
            // AscNet policy [INF]: the pose inside an instance is kept apart (InstPosition) so a relog resumes the instance
            // while leaving it still returns to the saved open-world pose.
            if (state.InstLevelId != 0)
            {
                if (levelId != state.InstLevelId)
                    return;
                state.InstPosition = new BigWorldVector3 { X = pose.X, Y = pose.Y, Z = pose.Z };
                state.InstRotationY = QuaternionYaw(pose.Qx, pose.Qy, pose.Qz, pose.Qw);
                session.player.Save();
                return;
            }
            if (state.SubLevelId != 0 || levelId != state.LastLevelId || DisablesPlayerTransformSync(levelId))
                return;
            state.LastPosition = new BigWorldVector3 { X = pose.X, Y = pose.Y, Z = pose.Z };
            state.LastRotation = new BigWorldVector4 { X = pose.Qx, Y = pose.Qy, Z = pose.Qz, W = pose.Qw };
            state.LastRotationY = QuaternionYaw(pose.Qx, pose.Qy, pose.Qz, pose.Qw);
            session.player.Save();
        }

        #endregion
    }
}
