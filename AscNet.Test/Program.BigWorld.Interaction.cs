using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer;
using MessagePack;

namespace AscNet.Test
{
    internal partial class Program
    {
        // --big-world-interaction-only: RpcPlayerInteractRequest. Oracle: retail babylonia.pcap requests 440/220/384 (elevator options:
        // Start -> XRpcTeleportResetOnGroundRequest -> ClientExecute(ActorInteract ctx, [0,0]) -> client Finish -> Finish) and 635 (NPC without actions).
        private static void ValidateBigWorldInteraction()
        {
            const long playerId = 99_921;
            using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForDailySignInCompatibility(out _, out _, out _);
            Player player = CreateDrawCompatibilityPlayer(playerId);
            using LoopbackSessionHarness harness = new(CreateDrawCompatibilityCharacter(playerId), player,
                CreateDrawCompatibilityInventory(playerId, []), "big-world-interaction");
            BigWorldCoreClient client = new(harness);

            BigWorldEnterWorldResponse enter = client.Call<BigWorldEnterWorldResponse>("BigWorldEnterWorldRequest", new BigWorldEnterWorldRequest());
            AssertEqual(0, enter.Code, "enter");
            object?[] level = MessagePackSerializer.Deserialize<object?[]>(enter.EnterResultData!.LevelData!);
            int playerNpcUuid = (int)BwInt(((object?[])((object?[])level[2]!)[0]!).Cast<object?[]>()
                .First(r => (string)r[0]! == "XNpc" && BwInt(r[9]) == playerId)[5]);

            object[] Interact(int uuid, int placeId, int type, int optionId, int levelId = 4001, int launcher = -1) => new object[] { "RpcPlayerInteractRequest",
                MessagePackSerializer.Serialize(new object[] { (int)playerId, 1, launcher == -1 ? playerNpcUuid : launcher, uuid, placeId, type, levelId, optionId }), (byte)1, levelId, (byte)15 };
            List<object?[]> Rpcs() => client.Pushes.Where(push => push.Name.StartsWith("XRpc")).Select(push => MessagePackSerializer.Deserialize<object?[]>(push.Content)).ToList();
            string[] Names() => Rpcs().Select(rpc => (string)rpc[0]!).ToArray();
            object?[] Push(string rpc) => Rpcs().Single(p => (string)p[0]! == rpc);
            // RpcLevelActionClientExecute map {ActionListId, LaunchContext, StartIndex, EndIndex}: LaunchContext is the union type name string
            // followed by its field map (no array header; retail pcap 1171).
            (int ListId, int Start, int End, string ContextType, IDictionary<object, object> Context, byte[] ContextBytes) ParseExecute(byte[] args)
            {
                MessagePackReader reader = new(args);
                int list = 0, start = -1, end = -1;
                string type = "";
                IDictionary<object, object> fields = new Dictionary<object, object>();
                byte[] raw = [];
                for (int i = reader.ReadMapHeader(); i > 0; i--)
                {
                    switch (reader.ReadString())
                    {
                        case "ActionListId": list = reader.ReadInt32(); break;
                        case "StartIndex": start = reader.ReadInt32(); break;
                        case "EndIndex": end = reader.ReadInt32(); break;
                        case "LaunchContext":
                            long from = reader.Consumed;
                            type = reader.ReadString()!;
                            fields = (IDictionary<object, object>)MessagePackSerializer.Deserialize<object>(ref reader, Packet.InboundOptions)!;
                            raw = args[(int)from..(int)reader.Consumed];
                            break;
                        default: throw new InvalidDataException("unexpected ClientExecute key");
                    }
                }
                return (list, start, end, type, fields, raw);
            }
            object?[] FinishFor(byte[] executeArgs)
            {
                var execute = ParseExecute(executeArgs);
                System.Buffers.ArrayBufferWriter<byte> buffer = new();
                MessagePackWriter writer = new(buffer);
                writer.WriteMapHeader(4);
                writer.Write("ActionListId"); writer.Write(execute.ListId);
                writer.Write("StartIndex"); writer.Write(execute.Start);
                writer.Write("EndIndex"); writer.Write(execute.End);
                writer.Write("Context"); writer.WriteRaw(execute.ContextBytes);
                writer.Flush();
                return ["RpcLevelActionClientExecuteFinish", buffer.WrittenMemory.ToArray(), (byte)1, 0, (byte)15];
            }

            // Quest 2002 (Ready on entry): objectives before 2002034 done, so 2002034 (InteractComplete on scene object 100066) is in progress.
            List<int> questOrder = TableReaderV2.Parse<AscNet.Table.V2.share.statussyncfight.quest.DlcQuestObjectiveTable>().Where(o => o.StepId == 200201)
                .OrderBy(o => Convert.ToInt32(o.Order)).Select(o => o.Id).ToList();
            void FinishObjectivesBefore(int objectiveId, int fromObjectiveId = 0) => AssertEqual(0, client.Call<DlcQuestUpdateResponse>("DlcQuestUpdateRequest", new DlcQuestUpdateRequest
            {
                QuestStepObjectiveList = questOrder.SkipWhile(id => id != fromObjectiveId && fromObjectiveId != 0).TakeWhile(id => id != objectiveId).Select(id => new Theatre5DlcQuestStepObjective { Id = id, ObjectiveState = 6 }).ToList()
            }).Code, $"objectives before {objectiveId} finished");
            FinishObjectivesBefore(2002034);

            // ---- Elevator scene objects (option 1 = TeleportPlayer): Start, ActorAction, ClientExecute, then Finish only after the client Finish.
            foreach ((int placeId, int uuid) in new[] { (100066, 61), (100123, 62) })
            {
                AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", Interact(uuid, placeId, 2, 1)).Code, $"elevator {placeId} interact");
                AssertEqual("RpcNpcInteractStartNotify,XRpcTeleportResetOnGroundRequest,RpcLevelActionClientExecute", string.Join(",", Names()), $"elevator {placeId} push order");
                object?[] start = MessagePackSerializer.Deserialize<object?[]>((byte[])Push("RpcNpcInteractStartNotify")[1]!);
                AssertEqual((uuid, placeId, 2, 1), ((int)BwInt(start[0]), (int)BwInt(start[1]), (int)BwInt(start[2]), (int)BwInt(start[3])), $"elevator {placeId} Start args");
                object?[] reset = Push("XRpcTeleportResetOnGroundRequest");
                AssertEqual((4001L, (long)playerNpcUuid, 1L), (BwInt(reset[3]), BwInt(reset[5]), BwInt(reset[4])), $"elevator {placeId} reset on ground: level, player uuid, target controller");
                var execute = ParseExecute((byte[])Push("RpcLevelActionClientExecute")[1]!);
                AssertEqual(true, execute.ContextType.EndsWith("LaunchActorInteractContext"), $"elevator {placeId} launch context type");
                AssertEqual((playerNpcUuid, 1, 2, placeId, 4001, 1), ((int)BwInt(execute.Context["LauncherUUID"]), (int)BwInt(execute.Context["LauncherControllerId"]), (int)BwInt(execute.Context["ActorType"]),
                    (int)BwInt(execute.Context["ActorPlaceId"]), (int)BwInt(execute.Context["LevelId"]), (int)BwInt(execute.Context["OptionId"])), $"elevator {placeId} ActorInteract context");
                // Retail: the lone ServerThenClient TeleportPlayer at index 0 is segment [0,0] (inclusive end).
                AssertEqual((0, 0), (execute.Start, execute.End), $"elevator {placeId} client segment");

                object?[] finish = FinishFor((byte[])Push("RpcLevelActionClientExecute")[1]!);
                client.Call<XRpcCommonResponse>("XRpcCommon", finish);
                // 2002034 targets scene object 100066 only: its interaction progresses the quest after Finish; the other elevator does not.
                AssertEqual(placeId == 100066 ? "RpcNpcInteractFinishNotify,RpcQuestObjectiveProgressNotify" : "RpcNpcInteractFinishNotify",
                    string.Join(",", Names().Where(n => n is "RpcNpcInteractFinishNotify" or "RpcQuestObjectiveProgressNotify")), $"elevator {placeId} Finish after the client Finish, then quest progress");
                AssertEqual("RpcNpcInteractFinishNotify", Names().First(), $"elevator {placeId} Finish is first after the client Finish");
            }

            // ---- NPC without option actions: Start + Finish at once, nothing else.
            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", Interact(70, 100318, 1, 1)).Code, "plain NPC interact");
            AssertEqual("RpcNpcInteractStartNotify,RpcNpcInteractFinishNotify", string.Join(",", Names()), "plain NPC Start+Finish");

            // ---- NPC whose option plays a drama (client-only action, no teleport): no reset-on-ground; Finish after the client Finish.
            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", Interact(71, 100002, 1, 1)).Code, "drama NPC interact");
            AssertEqual("RpcNpcInteractStartNotify,RpcLevelActionClientExecute", string.Join(",", Names()), "drama NPC Start, ClientExecute");
            client.Call<XRpcCommonResponse>("XRpcCommon", FinishFor((byte[])Push("RpcLevelActionClientExecute")[1]!));
            AssertEqual("RpcNpcInteractFinishNotify", string.Join(",", Names()), "drama NPC Finish after the client Finish");

            // ---- Quest NPC 700003 (2002036 InteractComplete): Start + Finish, then quest progress (retail request 635).
            FinishObjectivesBefore(2002036, fromObjectiveId: 2002046); // 2002034 already closed by the elevator
            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", Interact(1103, 700003, 1, 1)).Code, "quest NPC interact");
            string[] npcNames = Names();
            AssertEqual("RpcNpcInteractStartNotify,RpcNpcInteractFinishNotify,RpcQuestObjectiveProgressNotify", string.Join(",", npcNames.Take(3)), "quest NPC Start, Finish, progress");

            // ---- Collectable still grants exactly once.
            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", Interact(95, 100017, 2, 1)).Code, "chest interact");
            AssertEqual("RpcSceneObjectCollectNotify,RpcNpcInteractStartNotify,RpcNpcInteractFinishNotify", string.Join(",", Names()), "chest push order");
            AssertEqual(1, client.Pushed<NotifyBigWorldBoxData>(nameof(NotifyBigWorldBoxData)).BoxRewardedCnt, "chest counted");
            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", Interact(95, 100017, 2, 1)).Code, "chest interact again");
            AssertEqual("RpcNpcInteractStartNotify,RpcNpcInteractFinishNotify", string.Join(",", Names()), "second chest interact grants nothing");

            // ---- Invalid requests are rejected without pushes.
            foreach ((string what, object[] request) in new (string, object[])[]
            {
                ("unknown option", Interact(61, 100066, 2, 99)),
                ("unknown scene object", Interact(61, 123_456, 2, 1)),
                ("unknown npc", Interact(61, 123_456, 1, 1)),
                ("scene object placeId under the npc type", Interact(61, 100066, 1, 1)),
                ("unknown actor type", Interact(61, 100066, 7, 1)),
                ("wrong level", Interact(61, 100066, 2, 1, levelId: 4003)),
                ("foreign launcher", Interact(61, 100066, 2, 1, launcher: 12_345)),
            })
            {
                AssertEqual(4, client.Call<XRpcCommonResponse>("XRpcCommon", request).Code, $"{what} rejected");
                AssertEqual(0, client.Pushes.Count, $"{what}: no pushes");
            }
            // ---- Big-map teleport (RpcPlayerSwitchLevelRequest [Controller, Level, TargetLevel, Pos, Rot, PinLevel, PinId]).
            // Pin 100008 (4001, plain scene object 100010) teleports to 4003; pin 100010 (4001) is bound to teleporter 100121 and
            // targets its own level (TeleportLevelId 0).
            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", Interact(95, 100017, 2, 1)).Code, "(reset pushes)");
            BigWorldPlayerState bw = harness.Session.player.BigWorldState;
            object[] Teleport(int level, int target, double[] pos, double yaw, int pinLevel, int pinId) => new object[] { "RpcPlayerSwitchLevelRequest",
                MessagePackSerializer.Serialize(new object[] { 1, level, target, pos.Select(v => (float)v).ToArray(),
                    new[] { 0f, (float)Math.Sin(yaw * Math.PI / 360), 0f, (float)Math.Cos(yaw * Math.PI / 360) }, pinLevel, pinId }), (byte)1, level, (byte)15 };
            void Rejected(string what, object[] request)
            {
                (int levelBefore, double? xBefore) = (bw.LastLevelId, bw.LastPosition?.X);
                AssertEqual(4, client.Call<XRpcCommonResponse>("XRpcCommon", request).Code, $"{what} rejected");
                AssertEqual((0, levelBefore, xBefore), (client.Pushes.Count, bw.LastLevelId, bw.LastPosition?.X), $"{what}: no switch, state kept");
            }
            Rejected("inactive teleporter pin", Teleport(4001, 4001, [594.03, 150.83, 1295.72], -146, 4001, 100010));
            Rejected("current level mismatch", Teleport(4003, 4003, [18.43, 1.144, 17.55], -95, 4001, 100008));
            Rejected("target is not the pin's", Teleport(4001, 4005, [18.43, 1.144, 17.55], -95, 4001, 100008));
            Rejected("unknown pin", Teleport(4001, 4003, [18.43, 1.144, 17.55], -95, 4001, 123_456));
            Rejected("NaN position", new object[] { "RpcPlayerSwitchLevelRequest",
                MessagePackSerializer.Serialize(new object[] { 1, 4001, 4003, new[] { float.NaN, 0f, 0f }, new[] { 0f, 0f, 0f, 1f }, 4001, 100008 }), (byte)1, 4001, (byte)15 });
            Rejected("Infinity quaternion", new object[] { "RpcPlayerSwitchLevelRequest",
                MessagePackSerializer.Serialize(new object[] { 1, 4001, 4003, new[] { 18.43f, 1.144f, 17.55f }, new[] { 0f, float.PositiveInfinity, 0f, 1f }, 4001, 100008 }), (byte)1, 4001, (byte)15 });
            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", Teleport(4001, 4003, [18.43, 1.144, 17.55], -95, 4001, 100008)).Code, "teleport to the lounge");
            AssertEqual(true, client.Pushes.First().Name == "XRpcCommon" && (string)MessagePackSerializer.Deserialize<object?[]>(client.Pushes[0].Content)[0]! == "RpcPlayerSwitchLevelNotify", "lounge switch notify first");
            AssertEqual((4003, 18.43, 17.55, true), (bw.LastLevelId, Math.Round(bw.LastPosition!.X, 2), Math.Round(bw.LastPosition.Z, 2), Math.Abs(bw.LastRotationY!.Value - 265) < 0.1), "lounge pose persisted");
            Rejected("inactive teleporter pin from the lounge", Teleport(4003, 4001, [594.03, 150.83, 1295.72], -146, 4001, 100010));
            bw.TeleporterData[4001] = [100121];
            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", Teleport(4003, 4001, [594.03, 150.83, 1295.72], -146, 4001, 100010)).Code, "teleport to activated teleporter");
            object?[] back = MessagePackSerializer.Deserialize<object?[]>(client.Pushes[0].Content);
            AssertEqual(("RpcPlayerSwitchLevelNotify", 4003L, 4001L), ((string)back[0]!, BwInt(((object?[])MessagePackSerializer.Deserialize<object?[]>((byte[])back[1]!)[4]!)[0]), BwInt(((object?[])MessagePackSerializer.Deserialize<object?[]>((byte[])back[1]!)[5]!)[0])), "switch back leaves 4003, enters 4001");
            AssertEqual((4001, 594.03, 1295.72, true), (bw.LastLevelId, Math.Round(bw.LastPosition!.X, 2), Math.Round(bw.LastPosition.Z, 2), Math.Abs(bw.LastRotationY!.Value - 214) < 0.1), "teleporter pose persisted");
            // Same-level teleports are executed by the client locally: acknowledged, nothing pushed or moved.
            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", Teleport(4001, 4001, [594.03, 150.83, 1295.72], -146, 4001, 100010)).Code, "same-level teleport");
            AssertEqual(0, client.Pushes.Count, "same-level teleport: no pushes");

            // ---- Kuroro Cafe (level 4004) & Shopping Street (level 4005) pinless enter/exit (CMD_TELEPORT_PLAYER / CMD_TELEPORT_PLAYER_TO_LAST_LEVEL).
            Rejected("pinless teleport to non-sub-level hub 4003", Teleport(4001, 4003, [18.43, 1.144, 17.55], -95, 0, 0));
            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", Teleport(4001, 4004, [575.52, 144.59, 1338.37], 0, 0, 0)).Code, "pinless enter cafe 4004");
            object?[] cafeSwitch = MessagePackSerializer.Deserialize<object?[]>(client.Pushes[0].Content);
            object?[] cafeSwitchArgs = MessagePackSerializer.Deserialize<object?[]>((byte[])cafeSwitch[1]!);
            AssertEqual(("RpcPlayerSwitchLevelNotify", 4001L, 4004L), ((string)cafeSwitch[0]!, BwInt(((object?[])cafeSwitchArgs[4]!)[0]), BwInt(((object?[])cafeSwitchArgs[5]!)[0])), "cafe enter switches 4001 -> 4004");
            AssertEqual(true, MessagePackSerializer.ConvertToJson((byte[])cafeSwitchArgs[3]!).Contains("XGameplayCafe", StringComparison.Ordinal), "cafe 4004 LevelData replicates XGameplayCafe");
            AssertEqual((4004, 4001, 594.03, 1295.72), (bw.SubLevelId, bw.LastLevelId, Math.Round(bw.LastPosition!.X, 2), Math.Round(bw.LastPosition.Z, 2)), "cafe sub-level preserves open-world LastLevelId and LastPosition");
            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] { "RpcPlayerEnterLevelComplete", MessagePackSerializer.Serialize(Array.Empty<object>()), (byte)1, 4004, (byte)15 }).Code, "cafe 4004 loaded");
            AssertEqual(true, Names().Contains("RpcBeginUpdateLevel"), "cafe 4004 load complete pushes RpcBeginUpdateLevel");
            // Movement inside sub-level 4004 must not clobber the preserved open-world LastPosition.
            int cafePlayerNpcUuid = AscNet.GameServer.Handlers.BigWorld.BigWorldActors.TeamNpcUuid(harness.Session, 4004, bw.CurNpcPos);
            AssertEqual(0, client.Call<XRpcComponentActionResponse>("XRpcComponentAction", new object[] { "XRpcNpcPositionAndRotation",
                MessagePackSerializer.Serialize(new object[] { 10.0, 2.0, 30.0, 0.0, 0.0, 0.0, 1.0 }), (byte)1, 4004, (byte)0, cafePlayerNpcUuid }).Code, "cafe npc move acked");
            AssertEqual((594.03, 1295.72), (Math.Round(bw.LastPosition!.X, 2), Math.Round(bw.LastPosition.Z, 2)), "cafe npc movement does not overwrite open-world pose");
            // Sub-level chaining (4004 -> 4005) and direct BigWorldEnterWorld into a sub-level must be rejected.
            Rejected("pinless sub-level chaining 4004 -> 4005", Teleport(4004, 4005, [0, 0, 0], 0, 0, 0));
            AssertEqual(20290019, client.Call<BigWorldEnterWorldResponse>("BigWorldEnterWorldRequest", new BigWorldEnterWorldRequest { WorldId = 400, LevelId = 4004 }).Code, "direct BigWorldEnterWorld into 4004 rejected");
            // Relogging from inside gameplay sub-level 4004 restores open-world 4001 at the preserved pre-Cafe pose.
            BigWorldEnterWorldResponse relogFromCafe = client.Call<BigWorldEnterWorldResponse>("BigWorldEnterWorldRequest", new BigWorldEnterWorldRequest { WorldId = 0, LevelId = 0 });
            AssertEqual((0, 4001, 0, 594.03, 1295.72), (relogFromCafe.Code, relogFromCafe.EnterResultData!.WorldData.LevelId, bw.SubLevelId,
                Math.Round(bw.LastPosition!.X, 2), Math.Round(bw.LastPosition.Z, 2)), "relog while in cafe 4004 spawns in 4001 at preserved open-world pose");
            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] { "RpcPlayerEnterLevelComplete", MessagePackSerializer.Serialize(Array.Empty<object>()), (byte)1, 4001, (byte)15 }).Code, "relog 4001 loaded");

            // Re-enter cafe 4004, set Quest 2003 at objective 200301391 (EnterLevel 4001 -> 200301392 Drama_2003151 + LoadNpc 500016..500030),
            // and verify exiting 4004 -> 4001 holds LoadNpc and Drama_2003151 until RpcPlayerEnterLevelComplete for 4001 arrives.
            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", Teleport(4001, 4004, [575.52, 144.59, 1338.37], 0, 0, 0)).Code, "re-enter cafe 4004");
            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] { "RpcPlayerEnterLevelComplete", MessagePackSerializer.Serialize(Array.Empty<object>()), (byte)1, 4004, (byte)15 }).Code, "re-enter cafe 4004 loaded");
            Rejected("pinless exit from cafe to wrong level 4003", Teleport(4004, 4003, [18.43, 1.144, 17.55], -95, 0, 0));
            Theatre5DlcQuest q2003 = bw.QuestData.ActiveQuests[2003] = new Theatre5DlcQuest
            {
                QuestId = 2003,
                DynamicData = new Theatre5DlcQuestDynamicData
                {
                    QuestState = 2,
                    Steps = new Dictionary<int, Theatre5DlcQuestStep>
                    {
                        [200301] = new Theatre5DlcQuestStep
                        {
                            StepId = 200301, StepState = 1,
                            Objectives = TableReaderV2.Parse<AscNet.Table.V2.share.statussyncfight.quest.DlcQuestObjectiveTable>()
                                .Where(o => o.StepId == 200301)
                                .OrderBy(o => Convert.ToInt32(o.Order))
                                .ToDictionary(o => o.Id, o => new Theatre5DlcQuestStepObjective
                                {
                                    Id = o.Id,
                                    ObjectiveState = Convert.ToInt32(o.Order) < 40 ? 6 : o.Id == 200301391 ? 3 : 0
                                })
                        }
                    }
                }
            };
            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", Teleport(4004, 4001, [594.03, 150.83, 1295.72], -146, 0, 0)).Code, "pinless exit cafe 4004 -> 4001");
            object?[] cafeExit = MessagePackSerializer.Deserialize<object?[]>(client.Pushes[0].Content);
            object?[] cafeExitArgs = MessagePackSerializer.Deserialize<object?[]>((byte[])cafeExit[1]!);
            AssertEqual(("RpcPlayerSwitchLevelNotify", 4004L, 4001L), ((string)cafeExit[0]!, BwInt(((object?[])cafeExitArgs[4]!)[0]), BwInt(((object?[])cafeExitArgs[5]!)[0])), "cafe exit switches 4004 -> 4001");
            AssertEqual((0, 4001), (bw.SubLevelId, bw.LastLevelId), "returned to 4001 after cafe exit");
            AssertEqual((6, 2), (q2003.DynamicData!.Steps[200301].Objectives[200301391].ObjectiveState, q2003.DynamicData.Steps[200301].Objectives[200301392].ObjectiveState), "200301391 finished and 200301392 held in ScriptEnter before 4001 loads");
            AssertEqual(false, client.Pushes.Any(p => p.Name == "XRpcActorReplicate"), "200301392 LoadNpc not pushed before 4001 RpcPlayerEnterLevelComplete");
            AssertEqual(false, client.XRpcPushes("XRpcCommon").Any(r => (string)r[0]! == "RpcPlayQuestDramaRequest"), "200301392 Drama_2003151 not pushed before 4001 RpcPlayerEnterLevelComplete");
            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] { "RpcPlayerEnterLevelComplete", MessagePackSerializer.Serialize(Array.Empty<object>()), (byte)1, 4001, (byte)15 }).Code, "post-cafe 4001 loaded");
            AssertEqual(true, client.Pushes.Any(p => p.Name == "XRpcActorReplicate") && AscNet.GameServer.Handlers.BigWorld.BigWorldActors.TryGetUuid(harness.Session, 4001, 1, 500016, out _), "200301392 LoadNpc delivered after 4001 loaded");
            List<object?[]> postCafeRpcs = client.XRpcPushes("XRpcCommon");
            AssertEqual(false, postCafeRpcs.Any(r => (string)r[0]! == "RpcPlayQuestDramaRequest"),
                "200301392 (7.0 BT quest 2003) does not emit duplicate legacy RpcPlayQuestDramaRequest");
            AssertEqual(true, postCafeRpcs.Any(r => (string)r[0]! == "RpcUpdateBtNodeState"
                && MessagePackSerializer.Deserialize<Dictionary<object, object?>>((byte[])r[1]!) is var m
                && BwInt(m["ni"]) == 200301392 && m["objs"] is not null && BwInt(m["objs"]) == 3),
                "200301392 BT objective transitions to InProgress (3) after 4001 loaded (client XBtObjectiveDramaPlayFinish.RunClient plays Drama_2003151)");
            bw.QuestData.ActiveQuests.Remove(2003);

            // Shopping Street (4005) symmetry and non-default hub return (4003 -> 4004 -> 4003).
            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", Teleport(4001, 4005, [0, 0, 0], 0, 0, 0)).Code, "pinless enter shopping street 4005");
            AssertEqual((4005, 4001), (bw.SubLevelId, bw.LastLevelId), "shopping street sub-level preserves 4001");
            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", Teleport(4005, 4001, [594.03, 150.83, 1295.72], -146, 0, 0)).Code, "pinless exit shopping street 4005 -> 4001");
            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", Teleport(4001, 4003, [18.43, 1.144, 17.55], -95, 4001, 100008)).Code, "teleport to lounge 4003");
            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", Teleport(4003, 4004, [575.52, 144.59, 1338.37], 0, 0, 0)).Code, "enter cafe 4004 from lounge 4003");
            Rejected("pinless exit from cafe entered via 4003 cannot target 4001", Teleport(4004, 4001, [594.03, 150.83, 1295.72], -146, 0, 0));
            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", Teleport(4004, 4003, [18.43, 1.144, 17.55], -95, 0, 0)).Code, "pinless exit cafe 4004 -> lounge 4003");
            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", Teleport(4003, 4001, [594.03, 150.83, 1295.72], -146, 4001, 100010)).Code, "return to 4001 before Space Leap");

            // ---- Space Leap (instance 4008, quest 5001): cogs are touch-collected (RpcTriggerInteractNotify) and scored by the step's
            // StatisticModule (collectable type 2000 -> Score +20 and GoldCount +1, 2001 -> Score +100); a cog is collected once;
            // the death zone trigger (host 300026) counts DeathCount; 50010201 (Score >= 300) completes and counts a Star.
            AssertEqual(0, client.Call<EnterInstLevelResponse>("EnterInstLevelRequest", new EnterInstLevelRequest { WorldId = 400, InstLevelId = 4008 }).Code, "enter Space Leap");
            Rejected("pinless sub-level entry rejected while inside instance 4008", Teleport(4008, 4004, [575.52, 144.59, 1338.37], 0, 0, 0));
            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] { "RpcPlayerEnterLevelComplete", MessagePackSerializer.Serialize(Array.Empty<object>()), (byte)1, 4008, (byte)15 }).Code, "Space Leap loaded");
            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", Interact(1, 300001, 1, 1, levelId: 4008)).Code, "start the run");
            var runtime = AscNet.GameServer.Handlers.BigWorld.BigWorldQuestRuntime.GetVar;
            int Var(string key) => (int)(runtime(harness.Session.player, 5001, 1, key) ?? -1);
            int CogUuid(int placeId) => AscNet.GameServer.Handlers.BigWorld.BigWorldActors.TryGetUuid(harness.Session, 4008, 2, placeId, out int uuid) ? uuid : -1;
            object[] Touch(int uuid, int state = 1) => new object[] { "RpcTriggerInteractNotify", MessagePackSerializer.Serialize(new object[] { 2, playerNpcUuid, 1, state, 1 }), (byte)1, 4008, (byte)0, uuid };
            AssertEqual((0, 0, 0, 0, true), (Var("Score"), Var("GoldCount"), Var("DeathCount"), Var("Star"), CogUuid(300012) > 0 && CogUuid(300037) > 0), "run started: vars zero, cogs loaded");
            int normal = CogUuid(300012), large = CogUuid(300037);
            AssertEqual(0, client.Call<XRpcComponentActionResponse>("XRpcComponentAction", Touch(normal)).Code, "touch a cog");
            AssertEqual(("RpcSceneObjectCollectNotify", normal, 20, 1), (Names().Single(n => n == "RpcSceneObjectCollectNotify"),
                (int)BwInt(Rpcs().Single(p => (string)p[0]! == "RpcSceneObjectCollectNotify")[5]), Var("Score"), Var("GoldCount")), "normal cog: collected, +20 Score, +1 GoldCount");
            AssertEqual(true, Rpcs().Any(p => (string)p[0]! == "RpcQuestSyncVars" && BwInt(MessagePackSerializer.Deserialize<object?[]>((byte[])p[1]!)[0]) == 5001), "vars synced to the client");
            client.Call<XRpcComponentActionResponse>("XRpcComponentAction", Touch(normal));
            string[] repeatEnter = Names();
            client.Call<XRpcComponentActionResponse>("XRpcComponentAction", Touch(normal, 2));
            AssertEqual((20, 1, "", ""), (Var("Score"), Var("GoldCount"), string.Join(",", repeatEnter), string.Join(",", Names())), "repeat touch and exit add nothing and push nothing");
            AssertEqual(false, AscNet.GameServer.Handlers.BigWorld.BigWorldActors.LoadedOverride(harness.Session.player.BigWorldState, 4008, 2, 300012), "collected cog persisted as unloaded");
            client.Call<XRpcComponentActionResponse>("XRpcComponentAction", Touch(large));
            AssertEqual((120, 1), (Var("Score"), Var("GoldCount")), "large cog: +100 Score, no GoldCount");
            foreach (int placeId in Enumerable.Range(300013, 13))
                client.Call<XRpcComponentActionResponse>("XRpcComponentAction", Touch(CogUuid(placeId)));
            Theatre5DlcQuestStepObjective star1 = harness.Session.player.BigWorldState.QuestData.ActiveQuests[5001].DynamicData!.Steps[500102].Objectives[50010201];
            AssertEqual((380, 14, 6, 1), (Var("Score"), Var("GoldCount"), star1.ObjectiveState, Var("Star")), "Score >= 300 completes 50010201 and counts a Star");
            client.Call<XRpcComponentActionResponse>("XRpcComponentAction", Touch(CogUuid(300026)));
            client.Call<XRpcComponentActionResponse>("XRpcComponentAction", Touch(CogUuid(300026)));
            AssertEqual(2, Var("DeathCount"), "every death zone entry counts");
            // Reaching the goal sets DoSettle = 1; the end step's CheckIntVar (EIntCheckType 2 = >=, DoSettle >= 1) must then close
            // and run its exit list (settle; the client half finishes the quest). Live: it stayed InProgress because CheckType 2
            // was read as ">", so Path I never finished and Path II never unlocked.
            // The Drama_5001_001 option 1002 (Path II) is gated on CheckLevelPlayCompleted 4001001, option 1003 (Path III) on 4001002.
            AssertEqual(false, harness.Session.player.BigWorldState.LevelPlayDatas.ContainsKey(4001001), "Path II still locked before Path I is settled");
            AscNet.GameServer.Handlers.BigWorld.BigWorldQuestRuntime.OnClientComplete(harness.Session, 5001, 50010301);
            // The exit list has a WaitTime: let the deferred remainder run.
            var steps = harness.Session.player.BigWorldState.QuestData.ActiveQuests[5001].DynamicData!.Steps;
            for (int i = 0; i < 40 && !steps.ContainsKey(500104); i++)
            {
                Thread.Sleep(25);
                AscNet.GameServer.Handlers.BigWorld.BigWorldQuestRuntime.Tick(harness.Session);
            }
            var settle = steps[500104].Objectives[50010402];
            AssertEqual((1, true), (Var("DoSettle"), settle.ObjectiveState > 3), "goal reached: DoSettle >= 1 closes the settle objective");
            // Live: Path II stayed locked after a cleared Path I because the settle objective's ObjectiveEnter fixes (FullyClear,
            // CompleteLevelPlay) only ran on a level reload; they run as the objective opens. The run scored 3 stars: full clear.
            AssertEqual((true, true, false), (harness.Session.player.BigWorldState.LevelPlayDatas.TryGetValue(4001001, out BigWorldLevelPlayData? pathI), pathI?.IsFullCleared ?? false,
                harness.Session.player.BigWorldState.LevelPlayDatas.ContainsKey(4001002)), "settling Path I clears level play 4001001 (unlocks Path II), not 4001002");

            // ---- Re-entering Path I after a finished run (the user's sequence). Live: the old run's settle list was still pending when the
            // player left; the next entry relaunched that run, its exit list unloaded the cogs, settled and finished quest 5001 the moment
            // the level loaded, and the finished quest left Path I without a start. A visit must start a fresh run.
            BigWorldPlayerState sl = harness.Session.player.BigWorldState;
            Theatre5DlcQuestInfo quests = sl.QuestData;
            var questRuntime = AscNet.GameServer.Handlers.BigWorld.BigWorldQuestRuntime.Tick;
            void FinishRun()
            {
                // Pushes are collected per call: an inert request pumps the ones the deferred lists emitted, then the client half is acked.
                for (int i = 0; i < 60 && !quests.FinishedQuests.Contains(5001); i++)
                {
                    Thread.Sleep(25);
                    questRuntime(harness.Session);
                    client.Call<XRpcCommonResponse>("XRpcCommon", new object[] { "RpcRLObjectLoadCompleted", MessagePackSerializer.Serialize(new object[] { 1 }), (byte)1, 0, (byte)15 });
                    foreach (object?[] execute in Rpcs().Where(p => (string)p[0]! == "RpcLevelActionClientExecute").ToList())
                        client.Call<XRpcCommonResponse>("XRpcCommon", FinishFor((byte[])execute[1]!));
                }
            }
            Theatre5DlcVector3 LuaStart = new() { X = 243.7F, Y = 37F, Z = 322.7F };
            void EnterPathI()
            {
                client.Pushes.Clear();
                AssertEqual(0, client.Call<EnterInstLevelResponse>("EnterInstLevelRequest", new EnterInstLevelRequest { WorldId = 400, InstLevelId = 4008, TargetPos = LuaStart }).Code, "enter Path I");
                AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] { "RpcPlayerEnterLevelComplete", MessagePackSerializer.Serialize(Array.Empty<object>()), (byte)1, 4008, (byte)15 }).Code, "Path I loaded");
                Thread.Sleep(50);
                questRuntime(harness.Session);
            }
            void AssertFreshRun(string label, double y = 37.0)
            {
                Theatre5DlcQuestDynamicData run = quests.ActiveQuests[5001].DynamicData!;
                AssertEqual((4008, 2, "500101", 3, 0), (sl.InstLevelId, run.QuestState, string.Join(",", run.Steps.Keys), run.Steps[500101].Objectives[50010101].ObjectiveState,
                    run.FinishedObjectiveIds.Count), $"{label}: fresh run at the start step");
                AssertEqual((-1, -1, -1, (bool?)null, 243.7, y, 322.7), (Var("Score"), Var("DoSettle"), Var("DeathCount"),
                    AscNet.GameServer.Handlers.BigWorld.BigWorldActors.LoadedOverride(sl, 4008, 2, 300012),
                    Math.Round(sl.InstPosition!.X, 1), Math.Round(sl.InstPosition.Y, 1), Math.Round(sl.InstPosition.Z, 1)), $"{label}: no vars, the old run's cog unloads dropped, entry pose");
            }

            // Path I run 1 stopped at the goal: its settle list is pending (the client half never ran) when the player leaves.
            int countBefore = sl.InstLevelFinishedCounts.GetValueOrDefault(4008);
            AssertEqual(0, client.Call<LeaveInstLevelResponse>("LeaveInstLevelRequest", new LeaveInstLevelRequest()).Code, "leave Path I mid-settle");
            EnterPathI();
            AssertFreshRun("after leaving mid-settle");
            AssertEqual(false, Rpcs().Any(p => (string)p[0]! == "RpcLevelActionClientExecute"), "the old run's settle list did not run on re-entry");
            AssertEqual(countBefore, sl.InstLevelFinishedCounts.GetValueOrDefault(4008), "re-entry does not finish the level again");

            // Run 2 to the goal: it settles and finishes normally (the settle record keeps the best score).
            int bestBefore = sl.InstSettleRecords.TryGetValue(4008, out BigWorldInstSettleRecord? firstRecord) ? firstRecord.BestScore : 0;
            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", Interact(1, 300001, 1, 1, levelId: 4008)).Code, "start run 2");
            Thread.Sleep(50);
            questRuntime(harness.Session);
            AssertEqual((0, 0), (Var("Score"), Var("DeathCount")), "run 2 vars start at zero");
            AscNet.GameServer.Handlers.BigWorld.BigWorldQuestRuntime.OnClientComplete(harness.Session, 5001, 50010301);
            FinishRun();
            BigWorldInstSettleRecord run2 = sl.InstSettleRecords[4008];
            AssertEqual((true, false, countBefore + 1, true, Math.Max(bestBefore, run2.Score)), (quests.FinishedQuests.Contains(5001), quests.ActiveQuests.ContainsKey(5001),
                sl.InstLevelFinishedCounts.GetValueOrDefault(4008), run2.IsWin, run2.BestScore), "run 2 settled and finished quest 5001");

            // The settle UI's restart button (DlcReChallengeInstRequest): a fresh run at the level's start pose without leaving.
            client.Pushes.Clear();
            AssertEqual(0, client.Call<DlcReChallengeInstResponse>("DlcReChallengeInstRequest", null).Code, "re-challenge");
            object?[] reenterArgs = MessagePackSerializer.Deserialize<object?[]>((byte[])Rpcs().Single(p => (string)p[0]! == "RpcPlayerSwitchLevelNotify")[1]!);
            AssertEqual((4008L, 4008L, 4008L, false, 243.7, 36.6, 322.7), (BwInt(reenterArgs[1]), BwInt(((object?[])reenterArgs[4]!)[0]), BwInt(((object?[])reenterArgs[5]!)[0]), sl.InstLevelFinished,
                Math.Round(sl.InstPosition!.X, 1), Math.Round(sl.InstPosition.Y, 1), Math.Round(sl.InstPosition.Z, 1)), "re-challenge reloads the level at its start pose");
            AssertEqual(0, client.Call<XRpcCommonResponse>("XRpcCommon", new object[] { "RpcPlayerEnterLevelComplete", MessagePackSerializer.Serialize(Array.Empty<object>()), (byte)1, 4008, (byte)15 }).Code, "re-challenge loaded");
            Thread.Sleep(50);
            questRuntime(harness.Session);
            AssertFreshRun("after re-challenge", 36.6);
            AssertEqual(countBefore + 1, sl.InstLevelFinishedCounts.GetValueOrDefault(4008), "re-challenge keeps the finish history");

            // ---- Standing PlayerSelfNpc on Commandant's Lounge (4003) with a constructs-only team:
            // BuildRepLevel appends PlayerSelfNpc outside TeamUuids; RpcSwitchPlayerSelfNpcIn activates it.
            {
                const long selfNpcPlayerId = 99_922;
                Player selfPlayer = CreateDrawCompatibilityPlayer(selfNpcPlayerId);
                using LoopbackSessionHarness selfHarness = new(CreateDrawCompatibilityCharacter(selfNpcPlayerId), selfPlayer,
                    CreateDrawCompatibilityInventory(selfNpcPlayerId, []), "big-world-player-self-npc");
                BigWorldCoreClient selfClient = new(selfHarness);
                AssertEqual(0, selfClient.Call<BigWorldEnterWorldResponse>("BigWorldEnterWorldRequest", new BigWorldEnterWorldRequest()).Code, "self-npc enter world");

                BigWorldPlayerState selfState = selfPlayer.BigWorldState;
                selfState.Teams[selfState.CurrentTeamId] =
                [
                    new BigWorldTeamMemberState { CharacterId = 1021006, Pos = 0 },
                    new BigWorldTeamMemberState { CharacterId = 1531005, Pos = 1 },
                ];
                int teamCount = selfState.Teams[selfState.CurrentTeamId].Count;
                AssertEqual(0, selfClient.Call<XRpcCommonResponse>("XRpcCommon", Teleport(4001, 4003, [18.43, 1.144, 17.55], -95, 4001, 100008)).Code, "self-npc teleport to lounge 4003");
                int selfUuid = AscNet.GameServer.Handlers.BigWorld.BigWorldModule.PlayerNpcUuid(teamCount);
                int teamUuid = AscNet.GameServer.Handlers.BigWorld.BigWorldActors.TeamNpcUuid(selfHarness.Session, 4003, selfState.CurNpcPos);
                AssertEqual(true, selfUuid != teamUuid, "appended PlayerSelfNpc has its own uuid");
                AssertEqual(teamCount, AscNet.GameServer.Handlers.BigWorld.BigWorldActors.GetPlayerTeamUuids(selfHarness.Session, 4003).Count, "GetPlayerTeamUuids excludes backstage appended PlayerSelfNpc");
                AssertEqual(true, AscNet.GameServer.Handlers.BigWorld.BigWorldActors.IsPlayerTeamUuid(selfHarness.Session, 4003, selfUuid), "PlayerSelfNpc recognized as player team uuid");
                AssertEqual(teamUuid, AscNet.GameServer.Handlers.BigWorld.BigWorldActors.ActivePlayerNpcUuid(selfHarness.Session, 4003, selfState.CurNpcPos), "before switch-in active uuid is team member");

                AssertEqual(0, selfClient.Call<XRpcCommonResponse>("XRpcCommon",
                    new object[] { "RpcSwitchPlayerSelfNpcIn", MessagePackSerializer.Serialize(new object[] { 4003 }), (byte)1, 4003, (byte)15 }).Code, "RpcSwitchPlayerSelfNpcIn 4003");
                AssertEqual(selfUuid, AscNet.GameServer.Handlers.BigWorld.BigWorldActors.ActivePlayerNpcUuid(selfHarness.Session, 4003, selfState.CurNpcPos), "after switch-in active uuid is PlayerSelfNpc");

                List<AscNet.Table.V2.share.statussyncfight.quest.DlcQuestObjectiveTable> q2002 = TableReaderV2.Parse<AscNet.Table.V2.share.statussyncfight.quest.DlcQuestObjectiveTable>()
                    .Where(row => row.QuestId == 2002).OrderBy(row => row.StepId).ThenBy(row => Convert.ToInt32(row.Order)).ToList();
                foreach (IGrouping<int, AscNet.Table.V2.share.statussyncfight.quest.DlcQuestObjectiveTable> step in q2002.TakeWhile(row => row.Id != 2002054).GroupBy(row => row.StepId))
                    AssertEqual(0, selfClient.Call<DlcQuestUpdateResponse>("DlcQuestUpdateRequest", new DlcQuestUpdateRequest
                        { QuestStepObjectiveList = step.Select(row => new Theatre5DlcQuestStepObjective { Id = row.Id, ObjectiveState = 6 }).ToList() }).Code, $"self-npc 2002 step {step.Key}");
                var photoWallObj = selfState.QuestData.ActiveQuests[2002].DynamicData!.Steps[200202].Objectives[2002054];
                AssertEqual(3, photoWallObj.ObjectiveState, "self-npc 2002054 in progress");
                AssertEqual(0, selfClient.Call<XRpcCommonResponse>("XRpcCommon",
                    new object[] { "RpcPlayerEnterLevelComplete", MessagePackSerializer.Serialize(Array.Empty<object>()), (byte)1, 4003, (byte)15 }).Code, "self-npc lounge 4003 loaded");

                AssertEqual(true, AscNet.GameServer.Handlers.BigWorld.BigWorldActors.TryGetUuid(selfHarness.Session, 4003, 2, 1, out int photoWallUuid), "lounge photo wall anchor uuid");
                selfClient.Pushes.Clear();
                AssertEqual(0, selfClient.Call<XRpcCommonResponse>("XRpcCommon",
                    new object[] { "RpcPlayerInteractRequest", MessagePackSerializer.Serialize(new object[] { (int)selfNpcPlayerId, 1, selfUuid, photoWallUuid, 1, 2, 4003, 1 }), (byte)1, 4003, (byte)15 }).Code, "PlayerSelfNpc interact photo wall");
                string[] selfInteractPushes = selfClient.Pushes.Where(p => p.Name.StartsWith("XRpc")).Select(p => (string)MessagePackSerializer.Deserialize<object?[]>(p.Content)[0]!).ToArray();
                AssertEqual(true, selfInteractPushes.Contains("RpcNpcInteractStartNotify") && selfInteractPushes.Contains("RpcNpcInteractFinishNotify"), "PlayerSelfNpc interact pushed Start and Finish");
                AssertEqual(6, photoWallObj.ObjectiveState, "PlayerSelfNpc photo wall interaction completes 2002054");

                selfClient.Call<XRpcComponentActionResponse>("XRpcComponentAction",
                    new object[] { "XRpcNpcPositionAndRotation", MessagePackSerializer.Serialize(new object[] { 12.5f, 1.25f, 14.75f, 0f, 0f, 0f, 1f, 0, 0, 0, 0 }), (byte)1, 4003, (byte)0, selfUuid });
                AssertEqual(true, AscNet.GameServer.Handlers.BigWorld.BigWorldActors.TryGetPlayerPosition(selfHarness.Session, 4003, out (double X, double Y, double Z) selfLivePos), "PlayerSelfNpc live pose tracked");
                AssertEqual((12.5, 1.25, 14.75), (Math.Round(selfLivePos.X, 2), Math.Round(selfLivePos.Y, 2), Math.Round(selfLivePos.Z, 2)), "PlayerSelfNpc live pose coordinates");
                AssertEqual((12.5, 1.25, 14.75), (Math.Round(selfState.LastPosition!.X, 2), Math.Round(selfState.LastPosition.Y, 2), Math.Round(selfState.LastPosition.Z, 2)), "PlayerSelfNpc LastPosition updated");

                selfClient.Pushes.Clear();
                AssertEqual(4, selfClient.Call<XRpcCommonResponse>("XRpcCommon",
                    new object[] { "RpcPlayerInteractRequest", MessagePackSerializer.Serialize(new object[] { (int)selfNpcPlayerId, 1, 12_345, photoWallUuid, 1, 2, 4003, 1 }), (byte)1, 4003, (byte)15 }).Code, "foreign launcher still rejected");
                AssertEqual(0, selfClient.Pushes.Count, "foreign launcher pushes nothing");

                AssertEqual(0, selfClient.Call<XRpcCommonResponse>("XRpcCommon",
                    new object[] { "RpcSwitchPlayerSelfNpcOut", MessagePackSerializer.Serialize(new object[] { 4003 }), (byte)1, 4003, (byte)15 }).Code, "RpcSwitchPlayerSelfNpcOut 4003");
                AssertEqual(teamUuid, AscNet.GameServer.Handlers.BigWorld.BigWorldActors.ActivePlayerNpcUuid(selfHarness.Session, 4003, selfState.CurNpcPos), "after switch-out active uuid returns to team member");

                // Adding Commandant via in-world team swap updates PlayerSelfUuid to the new team member's UUID.
                AssertEqual(0, selfClient.Call<AscNet.GameServer.Handlers.BigWorld.BigWorldTeamChangeResponse>(
                    nameof(AscNet.GameServer.Handlers.BigWorld.BigWorldTeamChangeRequest),
                    new AscNet.GameServer.Handlers.BigWorld.BigWorldTeamChangeRequest
                    {
                        ChangeTeam = new BigWorldTeamData
                        {
                            TeamId = selfState.CurrentTeamId,
                            CharacterList =
                            [
                                new BigWorldTeamCharacter { CharacterId = 2011001, Pos = 0 },
                            ],
                        },
                    }).Code, "team swap adding commandant");
                int swappedCmdUuid = AscNet.GameServer.Handlers.BigWorld.BigWorldActors.TeamNpcUuid(selfHarness.Session, 4003, 0);
                AssertEqual(true, swappedCmdUuid != selfUuid, "team swap allocated new commandant uuid");
                AssertEqual(0, selfClient.Call<XRpcCommonResponse>("XRpcCommon",
                    new object[] { "RpcSwitchPlayerSelfNpcIn", MessagePackSerializer.Serialize(new object[] { 4003 }), (byte)1, 4003, (byte)15 }).Code, "RpcSwitchPlayerSelfNpcIn after swap");
                AssertEqual(swappedCmdUuid, AscNet.GameServer.Handlers.BigWorld.BigWorldActors.ActivePlayerNpcUuid(selfHarness.Session, 4003, 0), "after team swap PlayerSelfUuid tracks swapped-in commandant");
            }

            Console.WriteLine("BigWorld interaction validation passed.");
        }
    }
}
