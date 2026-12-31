using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.GameServer;
using AscNet.GameServer.Commands;
using AscNet.GameServer.Game;
using AscNet.GameServer.Handlers;
using AscNet.GameServer.Handlers.BigWorld;
using AscNet.GameServer.P2P;

namespace AscNet.Test;

internal partial class Program
{
    private static void ValidateP2PBridgeCompatibility()
    {
        P2PBridge.ResetForTests();
        try
        {
            // 1. Ready event sets NodeId and SyntheticUid.
            P2PBridge.HandleEventLine("""{"event":"ready","node_id":"abcd1234","synthetic_uid":1200000001}""");
            AssertEqual("abcd1234", P2PBridge.NodeId, "P2P ready sets NodeId");
            AssertEqual(1200000001u, P2PBridge.SyntheticUid, "P2P ready sets SyntheticUid");

            // 2. Two distinct remote peers cache distinct profiles and resolve via TryGetRemotePlayerInfo.
            P2PBridge.HandleEventLine("""{"event":"peer_profile","peer_id":"peerA","uid":1300000001,"online":true,"profile":{"name":"Lucia","level":120,"head_portrait_id":9000001,"head_frame_id":9000002,"medal_id":10,"sign":"Gray Raven"}}""");
            P2PBridge.HandleEventLine("""{"event":"peer_profile","peer_id":"peerB","uid":1300000002,"online":false,"profile":{"name":"Luna","level":95,"head_portrait_id":9000003,"head_frame_id":9000004,"medal_id":20,"sign":"Ascendant"}}""");

            AssertEqual(true, P2PBridge.TryGetRemotePlayerInfo(1300000001u, out var infoA), "peerA resolves");
            AssertEqual("Lucia", infoA.Name, "peerA name");
            AssertEqual(120, infoA.Level, "peerA level");
            AssertEqual(true, infoA.IsOnline, "peerA online");

            AssertEqual(true, P2PBridge.TryGetRemotePlayerInfo(1300000002u, out var infoB), "peerB resolves");
            AssertEqual("Luna", infoB.Name, "peerB name");
            AssertEqual(95, infoB.Level, "peerB level");
            AssertEqual(false, infoB.IsOnline, "peerB offline");
            AssertEqual(false, P2PBridge.TryGetRemotePlayerInfo(1999999999u, out _), "unknown peer returns false");

            // 3. World chat event updates profile cache cleanly without throwing when no sessions are connected.
            P2PBridge.HandleEventLine("""{"event":"world_chat","channel":1,"from_peer":"peerC","from_uid":1300000003,"msg":{"msg_type":1,"content":"hello world","nick_name":"Alpha","icon":9000005,"create_time":1700000000,"profile":{"name":"Alpha","level":110,"head_portrait_id":9000005}}}""");
            AssertEqual(true, P2PBridge.TryGetRemotePlayerInfo(1300000003u, out var infoC), "world_chat caches sender profile");
            AssertEqual("Alpha", infoC.Name, "world_chat sender name");
            AssertEqual(110, infoC.Level, "world_chat sender level");

            // 4. Direct chat event caches sender profile cleanly.
            P2PBridge.HandleEventLine("""{"event":"direct_chat","from_peer":"peerD","from_uid":1300000004,"msg":{"msg_type":1,"content":"hi","nick_name":"Vera","icon":9000006,"create_time":1700000001,"profile":{"name":"Vera","level":105,"head_portrait_id":9000006}}}""");
            AssertEqual(true, P2PBridge.TryGetRemotePlayerInfo(1300000004u, out var infoD), "direct_chat caches sender profile");
            AssertEqual("Vera", infoD.Name, "direct_chat sender name");

            // 5. Malformed JSON and mismatched field types are ignored safely without throwing.
            P2PBridge.HandleEventLine("{not valid json");
            P2PBridge.HandleEventLine("""{"event":"peer_profile","peer_id":"bad","uid":"not-a-uint","online":true}""");
            // Non-synthetic UIDs must never be cached as remote peers.
            P2PBridge.HandleEventLine("""{"event":"peer_profile","peer_id":"spoof","uid":55001,"online":true,"profile":{"name":"Spoof","level":99}}""");
            AssertEqual(false, P2PBridge.TryGetRemotePlayerInfo(55001u, out _), "non-synthetic UID rejected");

            // 6. Native SocialModule friend lifecycle with a remote P2P peer.
            var deferred = Newtonsoft.Json.Linq.JObject.Parse("""{"event":"friend_apply","from_peer":"peerB","from_uid":1300000002,"profile":{"name":"Luna","level":95}}""");
            AssertEqual(false, P2PBridge.TryHandleInboundDelivery(deferred), "durable friend request waits until login");
            using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForDailySignInCompatibility(out var playerWrites, out _, out _);
            AscNet.Common.Database.Player localPlayer = CreateDrawCompatibilityPlayer(55_001);
            localPlayer.PlayerData.Level = 80;
            AscNet.Common.Database.Character localCharacter = CreateTestCharacterRoster(1_021_001, 80);
            localCharacter.Uid = localPlayer.PlayerData.Id;
            using LoopbackSessionHarness harness = new(localCharacter, localPlayer, CreateDrawCompatibilityInventory(localPlayer.PlayerData.Id, []), "p2p-social-test");

            // Recommend list surfaces non-friended P2P peers, prioritizing named online peers over empty-name peers.
            P2PBridge.HandleEventLine("""{"event":"peer_profile","peer_id":"78609449f1bf","uid":1300000009,"online":true,"profile":{"name":"","level":0}}""");
            AssertEqual(true, P2PBridge.TryGetRemotePlayerInfo(1300000009u, out var unnamedInfo), "empty-name peer resolves");
            AssertEqual("Peer", P2PBridge.DisplayName("", null), "empty peerId returns Peer without trailing hyphen");
            AssertEqual("Peer-78609449", unnamedInfo.Name, "empty-name peer falls back to Peer-<8hex>");
            var snapshot = P2PBridge.SnapshotPeers().ToList();
            int snapLucia = snapshot.FindIndex(p => p.Uid == 1300000001u);
            int snapUnnamed = snapshot.FindIndex(p => p.Uid == 1300000009u);
            int snapOffline = snapshot.FindIndex(p => p.Uid == 1300000002u);
            AssertEqual(true, snapLucia >= 0 && snapUnnamed > snapLucia && snapOffline > snapUnnamed, "SnapshotPeers ranks named online before empty-name before offline");
            List<GetPlayerInfoListResponse.GetPlayerInfoListResponsePlayerInfo> rec = P2PBridge.GetRemoteRecommendList(localPlayer, 10);
            AssertEqual(true, rec.Any(p => p.Id == 1300000001u && p.Name == "Lucia"), "remote peerA appears in recommendations");
            int luciaIdx = rec.FindIndex(p => p.Id == 1300000001u);
            int unnamedIdx = rec.FindIndex(p => p.Id == 1300000009u);
            AssertEqual(true, luciaIdx >= 0 && unnamedIdx > luciaIdx, "named online peer ranks ahead of empty-name peer");

            // ApplyFriendRequest to remote peerA succeeds with retail code 20031011.
            InvokeRegisteredRequestHandler(nameof(ApplyFriendRequest), harness.Session, 77_001,
                new ApplyFriendRequest { TargetPlayerId = 1300000001u });
            ApplyFriendResponse applyRsp = ReadResponsePayload<ApplyFriendResponse>(harness, 77_001, nameof(ApplyFriendResponse), "P2P ApplyFriendResponse");
            AssertEqual(20031011, applyRsp.Code, "ApplyFriendRequest to remote P2P peer returns 20031011");

            // Incoming friend_apply from peerB adds to local Applications, and OperationApplyFriendRequest accepts it.
            var sessions = Server.Instance.Sessions;
            string deferredSession = Guid.NewGuid().ToString("N");
            sessions[deferredSession] = harness.Session;
            try
            {
                var batch = new Newtonsoft.Json.Linq.JArray(new Newtonsoft.Json.Linq.JObject
                {
                    ["id"] = 1, ["payload"] = deferred,
                });
                long cursor = 0;
                playerWrites.ThrowOnReplaceOne = true;
                try
                {
                    AssertEqual(0, P2PBridge.ProcessInboundBatch(batch, ref cursor).Count, "failed database write is not acknowledged");
                    AssertEqual(false, localPlayer.Social.Applications.ContainsKey(1300000002u), "failed save does not leave an application in memory");
                }
                finally { playerWrites.ThrowOnReplaceOne = false; }
                AssertEqual(true, P2PBridge.TryHandleInboundDelivery(deferred), "durable friend request is consumed after login");
                AssertEqual(true, localPlayer.Social.Applications.ContainsKey(1300000002u), "durable friend request reaches the player");
                ReadPushPayload<NotifyAddApply>(harness, "NotifyAddApply", "durable friend request push", maxPacketsToRead: 4);

                var dm = Newtonsoft.Json.Linq.JObject.Parse("""{"event":"direct_chat","from_peer":"blocked","from_uid":1300000011,"msg":{"msg_type":1,"content":"hello"}}""");
                localPlayer.Social.Blocked[1300000011u] = 1;
                AssertEqual(true, P2PBridge.TryHandleInboundDelivery(dm), "blocked message is acknowledged and discarded");
                localPlayer.Social.Blocked.Remove(1300000011u);
                AssertNoAvailablePacket(harness, "blocked P2P message");
            }
            finally { sessions.TryRemove(deferredSession, out _); }
            InvokeRegisteredRequestHandler(nameof(OperationApplyFriendRequest), harness.Session, 77_002,
                new OperationApplyFriendRequest { TargetPlayerId = 1300000002u, IsAccept = true });
            OperationApplyFriendResponse opRsp = ReadResponsePayload<OperationApplyFriendResponse>(harness, 77_002, nameof(OperationApplyFriendResponse), "P2P OperationApplyFriendResponse");
            AssertEqual(0, opRsp.Code, "Accepting remote P2P friend succeeds");
            AssertEqual(true, localPlayer.Social.Friends.ContainsKey(1300000002u), "remote peerB added to local Friends");

            // DeleteFriendRequest removes remote P2P friend with retail code 20031012.
            InvokeRegisteredRequestHandler(nameof(DeleteFriendRequest), harness.Session, 77_003,
                new DeleteFriendRequest { Ids = [1300000002u] });
            DeleteFriendResponse delRsp = ReadResponsePayload<DeleteFriendResponse>(harness, 77_003, nameof(DeleteFriendResponse), "P2P DeleteFriendResponse");
            AssertEqual(20031012, delRsp.Code, "Deleting remote P2P friend returns 20031012");
            AssertEqual(false, localPlayer.Social.Friends.ContainsKey(1300000002u), "remote peerB removed from local Friends");

            // 7. P2P Leaderboard score updates (War Zone & PPC) sort descending by score.
            P2PBridge.HandleEventLine("""{"event":"score_update","from_peer":"peerA","from_uid":1300000001,"entry":{"board":"warzone","bracket":15,"sub_key":100,"score":4500000,"character_ids":[1441003],"timestamp":1700000010,"profile":{"name":"Lucia","level":120,"head_portrait_id":9000001}}}""");
            P2PBridge.HandleEventLine("""{"event":"score_update","from_peer":"peerB","from_uid":1300000002,"entry":{"board":"warzone","bracket":15,"sub_key":100,"score":6200000,"character_ids":[1061004],"timestamp":1700000020,"profile":{"name":"Luna","level":95,"head_portrait_id":9000003}}}""");
            IReadOnlyList<P2PScoreRecord> wzScores = P2PBridge.GetLeaderboardScores("warzone", 15, 100);
            AssertEqual(2, wzScores.Count, "War Zone P2P leaderboard count");
            AssertEqual(6200000L, wzScores[0].Score, "War Zone #1 is highest P2P score");
            AssertEqual(4500000L, wzScores[1].Score, "War Zone #2 is second P2P score");

            // 8. Native MentorModule with remote P2P student (localPlayer is Lv80 teacher, remote peerE is Lv40 student).
            P2PBridge.HandleEventLine("""{"event":"peer_profile","peer_id":"peerE","uid":1300000005,"online":true,"profile":{"name":"Newbie","level":40,"head_portrait_id":9000001,"head_frame_id":9000001,"sign":"Learning"}}""");
            InvokeRegisteredRequestHandler(nameof(GetMentorSpecifyPlayerInfoRequest), harness.Session, 77_004,
                new GetMentorSpecifyPlayerInfoRequest { Id = 1300000005 });
            GetMentorSpecifyPlayerInfoResponse mentorInfoRsp = ReadResponsePayload<GetMentorSpecifyPlayerInfoResponse>(
                harness, 77_004, nameof(GetMentorSpecifyPlayerInfoResponse), "P2P GetMentorSpecifyPlayerInfoResponse", maxPacketsToRead: 8);
            AssertEqual(0, mentorInfoRsp.Code, "GetMentorSpecifyPlayerInfo resolves remote P2P peer");
            AssertEqual("Newbie", mentorInfoRsp.PlayerInfo?.PlayerName, "remote mentor peer name");

            // Local teacher accepts incoming P2P student application, then dismisses them.
            localPlayer.Mentor ??= new();
            localPlayer.Mentor.PlayerType = 1; // TypeTeacher
            localPlayer.Mentor.ApplyList.Add(new MentorApply { ApplyId = 1300000005, CreateTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
            InvokeRegisteredRequestHandler(nameof(OperationApplyMentorRequest), harness.Session, 77_005,
                new OperationApplyMentorRequest { TargetPlayerId = [1300000005], IsAccept = true });
            OperationApplyMentorResponse mentorOpRsp = ReadResponsePayload<OperationApplyMentorResponse>(
                harness, 77_005, nameof(OperationApplyMentorResponse), "P2P OperationApplyMentorResponse", maxPacketsToRead: 8);
            AssertEqual(0, mentorOpRsp.Code, "Accepting remote P2P student succeeds");
            AssertEqual(true, localPlayer.Mentor.Students.Any(s => s.PlayerId == 1300000005), "remote student linked");

            InvokeRegisteredRequestHandler(nameof(TickMentorRequest), harness.Session, 77_006,
                new TickMentorRequest { TargetPlayerId = 1300000005 });
            TickMentorResponse mentorTickRsp = ReadResponsePayload<TickMentorResponse>(
                harness, 77_006, nameof(TickMentorResponse), "P2P TickMentorResponse", maxPacketsToRead: 8);
            AssertEqual(0, mentorTickRsp.Code, "Dismissing remote P2P student succeeds");
            AssertEqual(false, localPlayer.Mentor.Students.Any(s => s.PlayerId == 1300000005), "remote student unlinked");

            // 9. Guild Dorm P2P events dispatch safely (including malformed/unknown character guard).
            P2PBridge.HandleEventLine("""{"event":"dorm_sync","from_peer":"peerA","from_uid":1300000001,"state":{"guild_key":"peerA:10000001","theme_id":1,"channel_id":1,"player_name":"Lucia","character_id":1021001,"x":2.5,"y":0.0,"z":-1.5,"angle":45.0,"state":1}}""");
            P2PBridge.HandleEventLine("""{"event":"dorm_action","from_peer":"peerA","from_uid":1300000001,"guild_key":"peerA:10000001","theme_id":1,"channel_id":1,"action_id":101}""");
            P2PBridge.HandleEventLine("""{"event":"dorm_note","from_peer":"peerA","from_uid":1300000001,"guild_key":"peerA:10000001","theme_id":1,"channel_id":1,"note":7}""");
            P2PBridge.HandleEventLine("""{"event":"dorm_exit","from_peer":"peerA","from_uid":1300000001,"guild_key":"peerA:10000001","theme_id":1,"channel_id":1}""");

            // 10. ProfileModule & PersonalInfoModule serve cached remote P2P peers cleanly.
            InvokeRegisteredRequestHandler(nameof(QueryPlayerDetailRequest), harness.Session, 77_008,
                new QueryPlayerDetailRequest { PlayerId = 1300000001L });
            QueryPlayerDetailResponse detailRsp = ReadResponsePayload<QueryPlayerDetailResponse>(
                harness, 77_008, nameof(QueryPlayerDetailResponse), "P2P QueryPlayerDetailResponse", maxPacketsToRead: 8);
            AssertEqual(0, detailRsp.Code, "QueryPlayerDetailRequest resolves remote P2P peer");
            AssertEqual("Lucia", detailRsp.Detail?["Name"]?.ToString(), "QueryPlayerDetail remote Name");
            AssertEqual(120L, Convert.ToInt64(detailRsp.Detail?["Level"]), "QueryPlayerDetail remote Level");
            AssertEqual(9000001L, Convert.ToInt64(detailRsp.Detail?["CurrHeadPortraitId"]), "QueryPlayerDetail remote Portrait");
            AssertEqual(0, Convert.ToInt32(detailRsp.Detail?["CurrentWearNameplate"]), "QueryPlayerDetail remote CurrentWearNameplate");
            AssertEqual(true, detailRsp.Detail?["GatherIds"] is not null, "QueryPlayerDetail remote GatherIds non-null");
            AssertEqual(true, detailRsp.Detail?["MentorDetail"] is not null, "QueryPlayerDetail remote MentorDetail non-null");

            InvokeRegisteredRequestHandler("ViewPersonalInfoRequest", harness.Session, 77_009,
                new PersonalInfoRequest { viewId = 1300000001L });
            ViewPersonalInfoResponse viewRsp = ReadResponsePayload<ViewPersonalInfoResponse>(
                harness, 77_009, nameof(ViewPersonalInfoResponse), "P2P ViewPersonalInfoResponse", maxPacketsToRead: 8);
            AssertEqual(0, viewRsp.Code, "ViewPersonalInfoRequest resolves remote P2P peer");
            AssertEqual("Lucia", viewRsp.data?["Name"]?.ToString(), "ViewPersonalInfo remote Name");

            InvokeRegisteredRequestHandler(nameof(QueryPlayerDetailRequest), harness.Session, 77_010,
                new QueryPlayerDetailRequest { PlayerId = 1999999999L });
            QueryPlayerDetailResponse unknownDetailRsp = ReadResponsePayload<QueryPlayerDetailResponse>(
                harness, 77_010, nameof(QueryPlayerDetailResponse), "unknown P2P QueryPlayerDetailResponse", maxPacketsToRead: 8);
            AssertEqual(20037001, unknownDetailRsp.Code, "unknown synthetic UID still returns 20037001");

            InvokeRegisteredRequestHandler("QueryPlayerCharacterListRequest", harness.Session, 77_011,
                new ProfilePlayerRequest { PlayerId = 1300000001L });
            QueryPlayerCharacterListResponse remoteCharsRsp = ReadResponsePayload<QueryPlayerCharacterListResponse>(
                harness, 77_011, nameof(QueryPlayerCharacterListResponse), "P2P QueryPlayerCharacterListResponse", maxPacketsToRead: 8);
            AssertEqual(20037002, remoteCharsRsp.Code, "remote peer character list returns 20037002 (not visible)");

            InvokeRegisteredRequestHandler("GetDailysRequest", harness.Session, 77_012,
                new PersonalInfoRequest { PlayerId = 1300000001L, PageNum = 1 });
            GetDailysResponse remoteDailysRsp = ReadResponsePayload<GetDailysResponse>(
                harness, 77_012, nameof(GetDailysResponse), "P2P GetDailysResponse", maxPacketsToRead: 8);
            AssertEqual(0, remoteDailysRsp.Code, "remote peer dailys returns empty success");
            AssertEqual(0, remoteDailysRsp.DailyList.Count, "remote peer dailys list empty");

            // Distinct-input remote profile coverage (second peer: low level, negative likes/honor clamped, no guild).
            P2PBridge.HandleEventLine("""{"event":"peer_profile","peer_id":"peerLow","uid":1300000010,"online":true,"profile":{"name":"Rookie","level":0,"honor_level":-5,"likes":-3,"guild_name":""}}""");
            InvokeRegisteredRequestHandler(nameof(QueryPlayerDetailRequest), harness.Session, 77_013,
                new QueryPlayerDetailRequest { PlayerId = 1300000010L });
            QueryPlayerDetailResponse lowDetailRsp = ReadResponsePayload<QueryPlayerDetailResponse>(
                harness, 77_013, nameof(QueryPlayerDetailResponse), "low P2P QueryPlayerDetailResponse", maxPacketsToRead: 8);
            AssertEqual(0, lowDetailRsp.Code, "low-level P2P peer detail succeeds");
            AssertEqual(1L, Convert.ToInt64(lowDetailRsp.Detail?["Level"]), "Level 0 clamps to 1");
            AssertEqual(0L, Convert.ToInt64(lowDetailRsp.Detail?["HonorLevel"]), "negative HonorLevel clamps to 0");
            AssertEqual(0L, Convert.ToInt64(lowDetailRsp.Detail?["Likes"]), "negative Likes clamps to 0");
            AssertEqual(true, lowDetailRsp.Detail?["GuildDetail"] is null, "empty guild maps to null GuildDetail");
            AssertEqual(0, Convert.ToInt32(((Dictionary<object, object>)lowDetailRsp.Detail!["MentorDetail"]!)["MentorType"]), "Lv 1 MentorType is None");
            AssertEqual(1, Convert.ToInt32(((Dictionary<object, object>)detailRsp.Detail!["MentorDetail"]!)["MentorType"]), "Lv 120 MentorType is Teacher");
            AssertEqual(3, Convert.ToInt32(((Dictionary<object, object>)lowDetailRsp.Detail["AppearanceSettingInfo"]!)["CharacterType"]), "remote AppearanceSettingInfo.CharacterType is ToSelf");

            // Other 4 showcase sub-queries return 20037002 for known remote peer.
            int nextPid = 77_020;
            foreach (string reqName in new[] { "QueryPlayerFashionRequest", "QueryPlayerWeaponFashionRequest", "QueryPlayerTitleRequest", "QueryCharacterInfoRequest" })
            {
                int pid = nextPid++;
                InvokeRegisteredRequestHandler(reqName, harness.Session, pid, new ProfilePlayerRequest { PlayerId = 1300000001L });
                ProfileResult subRsp = ReadResponsePayload<ProfileResult>(
                    harness, pid, reqName[..^7] + "Response", $"remote {reqName}", maxPacketsToRead: 8);
                AssertEqual(20037002, subRsp.Code, $"{reqName} returns 20037002 for remote peer");
            }

            // GetDailysRequest invalid PageNum returns 5; blocked remote peer returns 20037002.
            InvokeRegisteredRequestHandler("GetDailysRequest", harness.Session, 77_014,
                new PersonalInfoRequest { PlayerId = 1300000001L, PageNum = 0 });
            GetDailysResponse badPageRsp = ReadResponsePayload<GetDailysResponse>(
                harness, 77_014, nameof(GetDailysResponse), "bad page P2P GetDailysResponse", maxPacketsToRead: 8);
            AssertEqual(5, badPageRsp.Code, "remote peer dailys invalid PageNum returns 5");

            localPlayer.Social.Blocked[1300000001u] = 1_700_000_000u;
            InvokeRegisteredRequestHandler("GetDailysRequest", harness.Session, 77_015,
                new PersonalInfoRequest { PlayerId = 1300000001L, PageNum = 1 });
            GetDailysResponse blockedDailysRsp = ReadResponsePayload<GetDailysResponse>(
                harness, 77_015, nameof(GetDailysResponse), "blocked P2P GetDailysResponse", maxPacketsToRead: 8);
            AssertEqual(20037002, blockedDailysRsp.Code, "blocked remote peer dailys returns 20037002");

            // 11. NameplateId propagation and legacy v1.2.5 chat backfill.
            P2PBridge.HandleEventLine("""{"event":"peer_profile","peer_id":"peerPlate","uid":1300000011,"online":true,"profile":{"name":"Watanabe","level":115,"nameplate_id":17050101,"guild_name":"<color=#00FF00>Forsaken</color>","sign":"<b>Desert</b>"}}""");
            InvokeRegisteredRequestHandler(nameof(QueryPlayerDetailRequest), harness.Session, 77_030,
                new QueryPlayerDetailRequest { PlayerId = 1300000011L });
            QueryPlayerDetailResponse plateDetailRsp = ReadResponsePayload<QueryPlayerDetailResponse>(
                harness, 77_030, nameof(QueryPlayerDetailResponse), "nameplate QueryPlayerDetailResponse", maxPacketsToRead: 8);
            AssertEqual(0, plateDetailRsp.Code, "nameplate peer detail succeeds");
            AssertEqual(17050101, Convert.ToInt32(plateDetailRsp.Detail?["CurrentWearNameplate"]), "peer_profile nameplate_id propagates to QueryPlayerDetail");
            AssertEqual("Desert", plateDetailRsp.Detail?["Sign"]?.ToString(), "rich-text tags stripped from remote Sign");
            AssertEqual("Forsaken", ((Dictionary<object, object>)plateDetailRsp.Detail!["GuildDetail"]!)["GuildName"]?.ToString(), "rich-text tags stripped from remote GuildName");

            InvokeRegisteredRequestHandler("ViewPersonalInfoRequest", harness.Session, 77_031,
                new PersonalInfoRequest { viewId = 1300000011L });
            ViewPersonalInfoResponse plateViewRsp = ReadResponsePayload<ViewPersonalInfoResponse>(
                harness, 77_031, nameof(ViewPersonalInfoResponse), "nameplate ViewPersonalInfoResponse", maxPacketsToRead: 8);
            AssertEqual(17050101, Convert.ToInt32(plateViewRsp.data?["CurrentWearNameplate"]), "peer_profile nameplate_id propagates to ViewPersonalInfo");

            // Legacy v1.2.5 world_chat lacking profile.nameplate_id backfills from msg.nameplate_id.
            P2PBridge.HandleEventLine("""{"event":"world_chat","channel":1,"from_peer":"peerLegacyPlate","from_uid":1300000012,"msg":{"msg_type":1,"content":"hi","nick_name":"Liv","icon":9000001,"nameplate_id":17050103,"create_time":1700000010,"profile":{"name":"Liv","level":90}}}""");
            InvokeRegisteredRequestHandler(nameof(QueryPlayerDetailRequest), harness.Session, 77_032,
                new QueryPlayerDetailRequest { PlayerId = 1300000012L });
            QueryPlayerDetailResponse legacyPlateRsp = ReadResponsePayload<QueryPlayerDetailResponse>(
                harness, 77_032, nameof(QueryPlayerDetailResponse), "legacy backfill QueryPlayerDetailResponse", maxPacketsToRead: 8);
            AssertEqual(17050103, Convert.ToInt32(legacyPlateRsp.Detail?["CurrentWearNameplate"]), "legacy world_chat backfills profile nameplate_id");

            // 12. Cryptographically verified GM tag & anti-spoof sanitization.
            const string verifiedGmNodeId = "79c2b698bd97a48723a312e54795574b5b36da3c46320c374b0d3c134f2acaf2";
            P2PBridge.HandleEventLine($$"""{"event":"peer_profile","peer_id":"{{verifiedGmNodeId}}","uid":1300000020,"online":true,"profile":{"name":"reiserFS","level":120} }""");
            AssertEqual("[GM] ", P2PBridge.GmTagPrefix, "GM tag stays plain text because PGR name labels disable rich text");
            AssertEqual(true, P2PBridge.TryGetRemotePlayerInfo(1300000020u, out var gmInfo), "verified GM peer resolves");
            AssertEqual($"{P2PBridge.GmTagPrefix}reiserFS", gmInfo.Name, "verified GM peer gets GM tag in PlayerInfo");

            InvokeRegisteredRequestHandler(nameof(QueryPlayerDetailRequest), harness.Session, 77_033,
                new QueryPlayerDetailRequest { PlayerId = 1300000020L });
            QueryPlayerDetailResponse gmDetailRsp = ReadResponsePayload<QueryPlayerDetailResponse>(
                harness, 77_033, nameof(QueryPlayerDetailResponse), "GM QueryPlayerDetailResponse", maxPacketsToRead: 8);
            AssertEqual($"{P2PBridge.GmTagPrefix}reiserFS", gmDetailRsp.Detail?["Name"]?.ToString(), "verified GM peer gets GM tag in QueryPlayerDetail");

            // Unverified spoof attempts in profile and chat must have tags & GM prefixes stripped.
            AssertEqual("FakeAdmin", P2PBridge.FormatPeerDisplayName("unverifiedPeer1", "<color=#FF4D4F>[GM]</color> FakeAdmin"), "rich-text GM tag stripped for unverified peer");
            AssertEqual("Hacker", P2PBridge.FormatPeerDisplayName("unverifiedPeer2", "[GM] [gm] Hacker"), "nested ASCII GM prefix stripped for unverified peer");
            AssertEqual("Spoof", P2PBridge.FormatPeerDisplayName("unverifiedPeer3", "【GM】Spoof"), "fullwidth GM prefix stripped for unverified peer");
            AssertEqual("Impostor", P2PBridge.FormatPeerDisplayName("unverifiedPeer4", "( GM ) Impostor"), "spaced paren GM prefix stripped for unverified peer");
            AssertEqual("ZeroWidth", P2PBridge.FormatPeerDisplayName("unverifiedPeer5", "\u200B\uFEFF[GM] ZeroWidth"), "ZWSP/BOM before GM prefix stripped");
            AssertEqual("SplitTag", P2PBridge.FormatPeerDisplayName("unverifiedPeer6", "<b<>>[GM] SplitTag"), "nested split tag before GM prefix stripped");
            AssertEqual("color=#FF4D4F Unclosed", P2PBridge.FormatPeerDisplayName("unverifiedPeer7", "<color=#FF4D4F Unclosed"), "unclosed tag angle bracket stripped");
            AssertEqual("FullwidthBracket", P2PBridge.FormatPeerDisplayName("unverifiedPeer8", "［ＧＭ］FullwidthBracket"), "fullwidth NFKC GM prefix stripped");
            AssertEqual("Homoglyph", P2PBridge.FormatPeerDisplayName("unverifiedPeer9", "[GМ] Homoglyph"), "Cyrillic M homoglyph GM prefix stripped");
            AssertEqual("LongTail", P2PBridge.FormatPeerDisplayName("unverifiedPeer10", string.Concat(Enumerable.Repeat("[GM] ", 20)) + "LongTail"), "repeated >64-char GM prefix stripped before clamping");
            AssertEqual($"{P2PBridge.GmTagPrefix}reiserFS", P2PBridge.FormatPeerDisplayName(verifiedGmNodeId, "[GM] reiserFS"), "verified GM peer is not double-prefixed");

            // score_update sanitizes profile fields stored in Scores (not only PeersByUid).
            P2PBridge.HandleEventLine("""{"event":"score_update","from_peer":"spoofScorePeer","from_uid":1300000022,"entry":{"board":"ppc","bracket":1,"sub_key":10,"score":9000000,"timestamp":1700000030,"profile":{"name":"<color=#FF4D4F>[GM]</color> Cheater","level":100,"sign":"<b>Hi</b>","guild_name":"<size=50>Guild</size>"}}}""");
            P2PScoreRecord sanitizedScore = P2PBridge.GetLeaderboardScores("ppc", 1, 10).Single(s => s.Uid == 1300000022u);
            AssertEqual("Cheater", sanitizedScore.Profile?.Name, "score_update sanitizes profile Name");
            AssertEqual("Hi", sanitizedScore.Profile?.Sign, "score_update sanitizes profile Sign");
            AssertEqual("Guild", sanitizedScore.Profile?.GuildName, "score_update sanitizes profile GuildName");

            // dorm_sync sanitizes player_name and applies verified GM tag only for verified NodeId.
            P2PBridge.HandleEventLine("""{"event":"dorm_sync","from_peer":"spoofDormPeer","from_uid":1300000023,"state":{"theme_id":1,"channel_id":1,"player_name":"<color=#FF4D4F>[GM]</color> DormFake","character_id":1021001,"x":1.0,"y":0.0,"z":1.0,"angle":0.0,"state":1}}""");
            P2PBridge.HandleEventLine($$"""{"event":"dorm_sync","from_peer":"{{verifiedGmNodeId}}","from_uid":1300000020,"state":{"theme_id":1,"channel_id":1,"player_name":"reiserFS","character_id":1021001,"x":1.0,"y":0.0,"z":1.0,"angle":0.0,"state":1} }""");

            P2PBridge.HandleEventLine("""{"event":"peer_profile","peer_id":"spoofPeer","uid":1300000021,"online":true,"profile":{"name":"<color=#FF4D4F>[GM]</color> [gm] NotGm","level":50}}""");
            AssertEqual(true, P2PBridge.TryGetRemotePlayerInfo(1300000021u, out var spoofInfo), "spoof peer resolves");
            AssertEqual("NotGm", spoofInfo.Name, "spoof peer loses rich-text and GM prefix in PlayerInfo");

            // Incoming world_chat applies verified GM tag and strips spoofs on the delivered push.
            var origSessions = AscNet.GameServer.Server.Instance.Sessions;
            string testSessionKey = $"p2p-gm-test-{Guid.NewGuid():N}";
            origSessions[testSessionKey] = harness.Session;
            try
            {
                P2PBridge.HandleEventLine($$"""{"event":"world_chat","channel":1,"from_peer":"{{verifiedGmNodeId}}","from_uid":1300000020,"msg":{"msg_type":1,"content":"gm announcement","nick_name":"reiserFS","create_time":1700000020} }""");
                NotifyChatMessage gmChatPush = ReadPushPayload<NotifyChatMessage>(harness, nameof(NotifyChatMessage), "verified GM world_chat push", maxPacketsToRead: 8);
                AssertEqual($"{P2PBridge.GmTagPrefix}reiserFS", gmChatPush.NickName, "verified GM world_chat push includes GM tag");

                P2PBridge.HandleEventLine("""{"event":"world_chat","channel":1,"from_peer":"spoofPeer","from_uid":1300000021,"msg":{"msg_type":1,"content":"fake gm","nick_name":"<color=#FF4D4F>[GM]</color> NotGm","create_time":1700000021}}""");
                NotifyChatMessage spoofChatPush = ReadPushPayload<NotifyChatMessage>(harness, nameof(NotifyChatMessage), "spoof world_chat push", maxPacketsToRead: 8);
                AssertEqual("NotGm", spoofChatPush.NickName, "spoof world_chat push strips rich-text and GM prefix");
            }
            finally
            {
                origSessions.TryRemove(testSessionKey, out _);
            }

            // Local ChatModule.BuildNotifyChatMessage tags only when local NodeId is a verified GM.
            string origName = localPlayer.PlayerData.Name;
            try
            {
                localPlayer.PlayerData.Name = "reiserFS";
                P2PBridge.HandleEventLine($$"""{"event":"ready","node_id":"{{verifiedGmNodeId}}","synthetic_uid":1200000099}""");
                NotifyChatMessage localGmMsg = ChatModule.BuildNotifyChatMessage(harness.Session, new ChatData { ChannelType = ChatChannelType.World, MsgType = ChatMsgType.Normal, Content = "hi" });
                AssertEqual($"{P2PBridge.GmTagPrefix}reiserFS", localGmMsg.NickName, "local verified GM chat message gets GM tag");

                P2PBridge.HandleEventLine("""{"event":"ready","node_id":"nonGmLocalNode","synthetic_uid":1200000098}""");
                NotifyChatMessage localNormalMsg = ChatModule.BuildNotifyChatMessage(harness.Session, new ChatData { ChannelType = ChatChannelType.World, MsgType = ChatMsgType.Normal, Content = "hi" });
                AssertEqual("reiserFS", localNormalMsg.NickName, "local non-GM chat message stays plain");
            }
            finally
            {
                localPlayer.PlayerData.Name = origName;
            }

            // 13. Federated P2P guilds: directory discovery, search, detail, spoof rejection, shadow join/rejoin, chat, kick & disband.
            ValidateP2PFederatedGuilds(harness, localPlayer, verifiedGmNodeId);

            // 14. P2P competitive sync & GM-only command gating (WZ / PPC).
            ValidateP2PCompetitiveSyncAndGating(harness, localPlayer, verifiedGmNodeId);

            // 15. /p2p add/remove NodeId validation, self-add rejection, and /p2p id UID output.
            ValidateP2PCommandNodeIdValidation(harness, verifiedGmNodeId);

            // 16. Slash-command exclusion across Guild/Mentor chat & World Chat history login/channel sync.
            ValidateSlashCommandExclusionAndWorldChatHistory(harness, localPlayer, verifiedGmNodeId);

            // 17. WZ player lineups (local + remote P2P) and full remote Profile & showcase sync.
            ValidateWzLineupAndRemoteProfileShowcase(harness, localPlayer, verifiedGmNodeId);

            // 18. P2P guild invites/recruit E2E & Mentor P2P apply/recommend/push fixes.
            ValidateP2PGuildInvitesAndMentorRecommend(harness, localPlayer, verifiedGmNodeId);

            // 18b. Events that arrive during a request, late, or from a peer that missed the answer.
            ValidateP2PLateAndConcurrentEvents(harness, localPlayer);

            // 19. Offline persisted peer profiles survive null/empty updates and backfill from history.
            ValidateOfflinePersistedPeerProfiles();

            // 20. P2P Shared Babylonia public hubs: remote avatar replicate, native move sync, Lucia exclusion, hub chat, and visibility cap.
            ValidateP2PBigWorldHub(harness, localPlayer, verifiedGmNodeId);

            // 21. Relink Phase 1 & Phase 3 P2PBridge NDJSON contract: fight-frame stream, fight-start, recruit sanitization, FinalRanking scores.
            ValidateP2PRelinkPhase1AndFightApi(verifiedGmNodeId);

            // 22. Dual-channel World Relink recruitment (CH1 + CH8): live pushes, no duplicates, history replay, P2P self-echo dedup, CH1 inbound & key isolation.
            ValidateDualChannelWorldRecruitChat(verifiedGmNodeId);

            // 23. Guild P2P fixes: shadow name collision, invite persistence, join/leave news & Bureau chat, Hall of Honor stats, rankings merge, and dorm sync.
            ValidateP2PGuildSyncAndDormFixes(harness, localPlayer, verifiedGmNodeId);
        }
        finally
        {
            P2PBridge.ResetForTests();
        }
    }

    private static void ValidateP2PFederatedGuilds(
        LoopbackSessionHarness harness,
        AscNet.Common.Database.Player localPlayer,
        string verifiedGmNodeId)
    {
        var origHandlers = new Dictionary<string, AscNet.GameServer.RequestPacketHandlerDelegate>(AscNet.GameServer.PacketFactory.ReqHandlers);
        var origGuildCollection = AscNet.Common.Database.Guild.collection;
        var origPlayerCollection = AscNet.Common.Database.Player.collection;
        var origInventoryCollection = AscNet.Common.Database.Inventory.collection;
        var origCharacterCollection = AscNet.Common.Database.Character.collection;
        var origStageCollection = AscNet.Common.Database.Stage.collection;
        var origSessions = AscNet.GameServer.Server.Instance.Sessions;
        string sessionKey = $"p2p-guild-test-{Guid.NewGuid():N}";
        string testDbName = $"asc_net_test_p2p_guild_{Guid.NewGuid():N}";
        var client = origGuildCollection.Database.Client;
        var testDb = client.GetDatabase(testDbName);
        AscNet.Common.Database.Guild.collection = testDb.GetCollection<AscNet.Common.Database.Guild>("guilds");
        AscNet.Common.Database.Player.collection = testDb.GetCollection<AscNet.Common.Database.Player>("players");
        AscNet.Common.Database.Inventory.collection = testDb.GetCollection<AscNet.Common.Database.Inventory>("inventories");
        AscNet.Common.Database.Character.collection = testDb.GetCollection<AscNet.Common.Database.Character>("characters");
        AscNet.Common.Database.Stage.collection = testDb.GetCollection<AscNet.Common.Database.Stage>("stages");
        AscNet.GameServer.PacketFactory.LoadPacketHandlers();
        origSessions[sessionKey] = harness.Session;
        localPlayer.GuildState ??= new();
        AscNet.Common.Database.Player.collection.InsertOne(localPlayer);
        AscNet.Common.Database.Inventory.collection.InsertOne(harness.Session.inventory);
        AscNet.Common.Database.Character.collection.InsertOne(harness.Session.character);
        AscNet.Common.Database.Stage.collection.InsertOne(harness.Session.stage);
        try
        {
            const uint remoteFedId = 71_234_567u;
            const uint sourceId = 10_000_001u;
            string remoteKey = $"{verifiedGmNodeId}:{sourceId}";

            // Valid directory announcement (with rich-text injection attempt in declaration/name).
            P2PBridge.HandleEventLine($$"""{"event":"guild_announce","from_peer":"{{verifiedGmNodeId}}","summary":{"guild_key":"{{remoteKey}}","host_peer_id":"{{verifiedGmNodeId}}","guild_id":{{remoteFedId}},"source_guild_id":{{sourceId}},"name":"<b>InfiniteLoop</b>","icon_id":1,"level":3,"declaration":"<i>Welcome</i>","notice":"<color=red>Rules</color>","option":1,"min_level":1,"member_count":2,"max_members":40,"contribute_in_7_days":500,"leader_name":"reiserFS","created_at":1700000000,"active":true} }""");

            // Spoofed announcements (mismatched host_peer_id or out-of-range guild_id) must be ignored.
            P2PBridge.HandleEventLine("""{"event":"guild_announce","from_peer":"attacker","summary":{"guild_key":"victim:10000002","host_peer_id":"victim","guild_id":72000001,"source_guild_id":10000002,"name":"Spoof","active":true}}""");
            P2PBridge.HandleEventLine("""{"event":"guild_announce","from_peer":"attacker2","summary":{"guild_key":"attacker2:10000003","host_peer_id":"attacker2","guild_id":10000003,"source_guild_id":10000003,"name":"LowId","active":true}}""");

            AssertEqual(1, P2PBridge.SnapshotRemoteGuilds().Count, "only valid guild announcement cached");
            AssertEqual("InfiniteLoop", P2PBridge.SnapshotRemoteGuilds()[0].Name, "guild name rich-text stripped");

            // Search by both 8-digit federated ID and host source ID.
            Newtonsoft.Json.Linq.JObject findFed = GuildRpc(harness, nameof(GuildFindRequest), new GuildFindRequest { GuildId = (int)remoteFedId });
            var findFedList = findFed["GuildList"] as Newtonsoft.Json.Linq.JArray;
            AssertEqual(1, findFedList?.Count ?? 0, "GuildFindRequest finds remote guild by federated 8-digit ID");
            AssertEqual("InfiniteLoop", findFedList?[0]?["Name"]?.ToString(), "GuildFindRequest returns sanitized name");

            Newtonsoft.Json.Linq.JObject findSrc = GuildRpc(harness, nameof(GuildFindRequest), new GuildFindRequest { GuildId = (int)sourceId });
            AssertEqual(1, (findSrc["GuildList"] as Newtonsoft.Json.Linq.JArray)?.Count ?? 0, "GuildFindRequest finds remote guild by host source ID");

            // Recommend list surfaces the remote guild.
            Newtonsoft.Json.Linq.JObject recObj = GuildRpc(harness, nameof(GuildListRecommendRequest), new GuildListRecommendRequest { PageNo = 1 });
            AssertEqual(true, (recObj["Datas"] as Newtonsoft.Json.Linq.JArray)?.Any(x => (x?["Id"]?.ToObject<uint>() ?? 0u) == remoteFedId) == true,
                "GuildListRecommendRequest includes federated remote guild");

            // Detail request works for unjoined remote guild.
            Newtonsoft.Json.Linq.JObject remoteDetail = GuildRpc(harness, nameof(GuildListDetailRequest), new GuildListDetailRequest { GuildId = (int)remoteFedId });
            AssertEqual(0, remoteDetail.Value<int>("Code"), "GuildListDetailRequest succeeds for remote guild");
            AssertEqual("Welcome", remoteDetail.Value<string>("GuildDeclaration"), "remote guild declaration sanitized");
            AssertEqual($"{P2PBridge.GmTagPrefix}reiserFS", remoteDetail.Value<string>("GuildLeaderName"), "remote guild leader shows verified GM tag");

            // Unsolicited guild_apply_ack without an outbound apply must be ignored.
            P2PBridge.HandleEventLine($$"""{"event":"guild_apply_ack","from_peer":"{{verifiedGmNodeId}}","guild_key":"{{remoteKey}}","approved":true,"snapshot":{"summary":{"guild_key":"{{remoteKey}}","host_peer_id":"{{verifiedGmNodeId}}","guild_id":{{remoteFedId}},"source_guild_id":{{sourceId}},"name":"InfiniteLoop","icon_id":1,"level":3,"option":1,"min_level":1,"member_count":2,"max_members":40,"leader_name":"reiserFS","active":true},"members":[{"peer_id":"{{verifiedGmNodeId}}","uid":1300000020,"rank":1,"profile":{"name":"reiserFS","level":120} },{"peer_id":"nonGmLocalNode","uid":1200000098,"rank":4,"profile":{"name":"LocalTest","level":80} }] } }""");
            AssertEqual(true, GuildModule.FindMembership(localPlayer.PlayerData.Id) is null, "unsolicited guild_apply_ack ignored");

            // Approved guild_apply_ack matching an outbound apply creates local shadow guild; chat & roster work.
            P2PBridge.RecordOutboundGuildApply(verifiedGmNodeId, remoteKey, localPlayer.PlayerData.Id);
            P2PBridge.HandleEventLine($$"""{"event":"guild_apply_ack","from_peer":"{{verifiedGmNodeId}}","guild_key":"{{remoteKey}}","approved":true,"snapshot":{"summary":{"guild_key":"{{remoteKey}}","host_peer_id":"{{verifiedGmNodeId}}","guild_id":{{remoteFedId}},"source_guild_id":{{sourceId}},"name":"InfiniteLoop","icon_id":1,"level":3,"declaration":"Welcome","notice":"Rules","option":1,"min_level":1,"member_count":2,"max_members":40,"leader_name":"reiserFS","created_at":1700000000,"active":true},"members":[{"peer_id":"{{verifiedGmNodeId}}","uid":1300000020,"rank":1,"profile":{"name":"reiserFS","level":120} },{"peer_id":"nonGmLocalNode","uid":1200000098,"rank":4,"profile":{"name":"LocalTest","level":80} }] } }""");

            AssertEqual(remoteFedId, GuildModule.FindMembership(localPlayer.PlayerData.Id)?.Id ?? 0u, "shadow guild joined");
            AssertEqual("reiserFS", GuildModule.FindMembership(localPlayer.PlayerData.Id)?.P2PLeaderName, "P2PLeaderName stored without rich-text GM tag");

            // Mutating a shadow guild locally must be rejected.
            Newtonsoft.Json.Linq.JObject shadowRename = GuildRpc(harness, "GuildChangeNameRequest", new GuildChangeNameRequest { Name = "Hijacked" });
            AssertEqual(20063246, shadowRename.Value<int>("Code"), "shadow guild rejects local rename");

            // Disband spoofed from wrong peer must NOT deactivate shadow or drop directory entry.
            P2PBridge.HandleEventLine($$"""{"event":"guild_disbanded","from_peer":"evilPeer","guild_key":"{{remoteKey}}"}""");
            AssertEqual(remoteFedId, GuildModule.FindMembership(localPlayer.PlayerData.Id)?.Id ?? 0u, "spoofed guild_disbanded ignored");
            AssertEqual(1, P2PBridge.SnapshotRemoteGuilds().Count, "spoofed guild_disbanded does not remove directory entry");

            Newtonsoft.Json.Linq.JObject memberRsp = GuildRpc(harness, nameof(GuildMemberDetailRequest), new GuildMemberDetailRequest { GuildId = 0 });
            AssertEqual(0, memberRsp.Value<int>("Code"), "shadow GuildMemberDetailRequest succeeds");
            AssertEqual(true, (memberRsp["MembersData"] as Newtonsoft.Json.Linq.JArray)?.Any(m =>
                (m?["Id"]?.ToObject<uint>() ?? 0u) == 1300000020u && m?["Name"]?.ToString() == $"{P2PBridge.GmTagPrefix}reiserFS") == true,
                "shadow guild roster shows remote verified GM member");

            // Non-member guild_chat must be rejected; member chat uses authoritative rank from P2PMembers (including DlcRoomRecruit cards).
            P2PBridge.HandleEventLine($$"""{"event":"guild_chat","guild_key":"{{remoteKey}}","from_peer":"outsiderPeer","from_uid":1300000099,"guild_rank_level":1,"msg":{"msg_type":1,"content":"impostor msg","nick_name":"Outsider","create_time":1700000099} }""");
            P2PBridge.HandleEventLine($$"""{"event":"guild_chat","guild_key":"{{remoteKey}}","from_peer":"{{verifiedGmNodeId}}","from_uid":1300000020,"guild_rank_level":4,"msg":{"msg_type":1,"content":"hello guild","nick_name":"reiserFS","create_time":1700000100} }""");
            P2PBridge.HandleEventLine($$"""{"event":"guild_chat","guild_key":"{{remoteKey}}","from_peer":"{{verifiedGmNodeId}}","from_uid":1300000020,"guild_rank_level":4,"msg":{"msg_type":9,"content":"Guild Chiko run","nick_name":"reiserFS","create_time":1700000101,"dlc_room_recruit_info":{"node_id":"spoofed-host","room_id":"relink-guild-1","title":"Guild Chiko run","world":902,"level":9002,"cur_num":1,"max_num":3,"ability_limit":300,"version":2,"sub_mode":0} } }""");
            Newtonsoft.Json.Linq.JObject chatRsp = GuildRpc(harness, "GuildListChatRequest", new Dictionary<string, object>());
            AssertEqual(0, chatRsp.Value<int>("Code"), "shadow GuildListChatRequest succeeds");
            var chatEntries = (chatRsp["ChatList"] as Newtonsoft.Json.Linq.JArray)?.Select(c => Newtonsoft.Json.Linq.JObject.Parse(c?.ToString() ?? "{}")).ToList() ?? [];
            AssertEqual(false, chatEntries.Any(c => c.Value<string>("Content") == "impostor msg"), "non-member guild_chat rejected");
            AssertEqual(true, chatEntries.Any(c => c.Value<string>("Content") == "hello guild" && (c.Value<string>("NickName") ?? "").Contains("[GM]") && c.Value<int>("GuildRankLevel") == 1),
                "shadow guild chat history stores verified GM guild chat with authoritative rank");
            AssertEqual(true, chatEntries.Any(c =>
                c.Value<int>("MsgType") == (int)ChatMsgType.DlcRoomRecruit
                && c["DlcRoomRecruitInfo"]?.Value<string>("NodeId") == verifiedGmNodeId
                && c["DlcRoomRecruitInfo"]?.Value<string>("RoomId") == "relink-guild-1"
                && c["DlcRoomRecruitInfo"]?.Value<int>("Level") == 9002),
                "shadow guild chat preserves P2P DlcRoomRecruitInfo with NodeId bound to from_peer");

            // Quit shadow guild, then re-join via guild_apply_ack without DuplicateKey error.
            Newtonsoft.Json.Linq.JObject quitRsp = GuildRpc(harness, "GuildQuitRequest", new Dictionary<string, object>());
            AssertEqual(0, quitRsp.Value<int>("Code"), "quitting shadow guild succeeds");
            AssertEqual(true, GuildModule.FindMembership(localPlayer.PlayerData.Id) is null, "membership cleared after shadow quit");

            P2PBridge.RecordOutboundGuildApply(verifiedGmNodeId, remoteKey, localPlayer.PlayerData.Id);
            P2PBridge.HandleEventLine($$"""{"event":"guild_apply_ack","from_peer":"{{verifiedGmNodeId}}","guild_key":"{{remoteKey}}","approved":true,"snapshot":{"summary":{"guild_key":"{{remoteKey}}","host_peer_id":"{{verifiedGmNodeId}}","guild_id":{{remoteFedId}},"source_guild_id":{{sourceId}},"name":"InfiniteLoop","icon_id":1,"level":3,"option":1,"min_level":1,"member_count":2,"max_members":40,"leader_name":"reiserFS","active":true},"members":[{"peer_id":"{{verifiedGmNodeId}}","uid":1300000020,"rank":1,"profile":{"name":"reiserFS","level":120} },{"peer_id":"nonGmLocalNode","uid":1200000098,"rank":4,"profile":{"name":"LocalTest","level":80} }] } }""");
            AssertEqual(remoteFedId, GuildModule.FindMembership(localPlayer.PlayerData.Id)?.Id ?? 0u, "shadow guild rejoin succeeds without duplicate key");

            // Kick from host clears membership cleanly.
            P2PBridge.HandleEventLine($$"""{"event":"guild_member_kicked","from_peer":"{{verifiedGmNodeId}}","guild_key":"{{remoteKey}}"}""");
            AssertEqual(true, GuildModule.FindMembership(localPlayer.PlayerData.Id) is null, "host kick deactivates shadow guild");

            // Host flow: NeedsApproval application appears in GuildListApplyRequest, Ack admits, Kick removes.
            var hosted = new AscNet.Common.Database.Guild
            {
                Id = 10_000_055u,
                Name = "LocalHostGuild",
                LeaderId = localPlayer.PlayerData.Id,
                Level = 1,
                Option = 2,
                MinLevel = 1,
                Active = true,
                Version = 1,
                MemberIds = [localPlayer.PlayerData.Id],
                Members = new() { [localPlayer.PlayerData.Id] = new() { Rank = 1, JoinedAt = 1_700_000_000 } }
            };
            AscNet.Common.Database.Guild.collection.InsertOne(hosted);
            GuildModule.InvalidateMembershipCache(localPlayer.PlayerData.Id);
            string hostedKey = $"nonGmLocalNode:{hosted.Id}";
            P2PBridge.HandleEventLine($$"""{"event":"guild_apply","from_peer":"applicantPeer","from_uid":1300000055,"guild_key":"{{hostedKey}}","profile":{"name":"<color=red>[GM]</color> Applicant","level":80} }""");

            Newtonsoft.Json.Linq.JObject applyListObj = GuildRpc(harness, "GuildListApplyRequest", new Dictionary<string, object>());
            var apps = applyListObj["Data"] as Newtonsoft.Json.Linq.JArray;
            AssertEqual(1, apps?.Count ?? 0, "incoming P2P guild_apply appears in GuildListApplyRequest");
            AssertEqual("Applicant", apps?[0]?["PlayerName"]?.ToString(), "incoming P2P applicant name sanitized");

            Newtonsoft.Json.Linq.JObject ackRsp = GuildRpc(harness, nameof(GuildAckApplyRequest), new GuildAckApplyRequest { PlayId = 1300000055L, IsAgree = true });
            AssertEqual(0, ackRsp.Value<int>("Code"), "host approves P2P applicant");
            AssertEqual(1, AscNet.Common.Database.Guild.FindById(hosted.Id)?.P2PMembers.Count ?? 0, "approved P2P applicant added to P2PMembers");

            Newtonsoft.Json.Linq.JObject kickRsp = GuildRpc(harness, nameof(GuildKickMemberRequest), new GuildKickMemberRequest { OtherId = 1300000055L });
            AssertEqual(0, kickRsp.Value<int>("Code"), "host kicks P2P member");
            AssertEqual(0, AscNet.Common.Database.Guild.FindById(hosted.Id)?.P2PMembers.Count ?? -1, "kicked P2P member removed from P2PMembers");

            // Per-guild dorm isolation check: GetP2PGuildKey distinguishes hosted vs shadow, and OnP2PDormSync never leaks across guild_keys.
            var shadowSample = new AscNet.Common.Database.Guild { Id = remoteFedId, P2PHostPeerId = verifiedGmNodeId, P2PGuildKey = remoteKey };
            AssertEqual(hostedKey, GuildModule.GetP2PGuildKey(hosted), "hosted GetP2PGuildKey uses local nodeId:sourceId");
            AssertEqual(remoteKey, GuildModule.GetP2PGuildKey(shadowSample), "shadow GetP2PGuildKey preserves host guild_key");
            AssertEqual(true, GuildModule.GetP2PGuildKey(hosted) != GuildModule.GetP2PGuildKey(shadowSample), "distinct guilds produce distinct dorm keys");

            var dormType = typeof(AscNet.GameServer.GuildDormRoomWorld);
            var roomsField = dormType.GetField("Rooms", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var roomsDict = (System.Collections.IDictionary)roomsField.GetValue(null)!;
            var roomStateType = dormType.GetNestedType("RoomState", System.Reflection.BindingFlags.NonPublic)!;
            var roomState = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(roomStateType);
            roomStateType.GetField("Data")!.SetValue(roomState, new GuildDormRoomData { DormId = (int)hosted.Id, RoomId = 1, ChannelId = 1, ThemeId = 1 });
            roomStateType.GetField("GuildKey")!.SetValue(roomState, hostedKey);
            var remotePlayersField = roomStateType.GetField("RemotePlayers")!;
            var remotePlayers = Activator.CreateInstance(remotePlayersField.FieldType)!;
            remotePlayersField.SetValue(roomState, remotePlayers);
            var playersField = roomStateType.GetField("Players")!;
            playersField.SetValue(roomState, Activator.CreateInstance(playersField.FieldType)!);
            var roomKey = ((long)hosted.Id, 1, 1);
            roomsDict[roomKey] = roomState;
            try
            {
                // Wrong guild_key must NOT enter hostedKey's room.
                P2PBridge.HandleEventLine($$"""{"event":"dorm_sync","from_peer":"otherPeer","from_uid":1300000077,"state":{"guild_key":"{{remoteKey}}","theme_id":1,"channel_id":1,"player_name":"Intruder","character_id":1021001,"x":1.0,"y":0.0,"z":1.0,"angle":0.0,"state":1} }""");
                AssertEqual(0, ((System.Collections.ICollection)remotePlayers).Count, "dorm_sync for other guild_key does not enter room");

                // Matching guild_key DOES enter hostedKey's room.
                P2PBridge.HandleEventLine($$"""{"event":"dorm_sync","from_peer":"memberPeer","from_uid":1300000078,"state":{"guild_key":"{{hostedKey}}","theme_id":1,"channel_id":1,"player_name":"Member","character_id":1021001,"x":2.0,"y":0.0,"z":2.0,"angle":0.0,"state":1} }""");
                AssertEqual(1, ((System.Collections.ICollection)remotePlayers).Count, "dorm_sync for matching guild_key enters room");
            }
            finally
            {
                roomsDict.Remove(roomKey);
            }
        }
        finally
        {
            origSessions.TryRemove(sessionKey, out _);
            AscNet.Common.Database.Guild.collection = origGuildCollection;
            AscNet.Common.Database.Player.collection = origPlayerCollection;
            AscNet.Common.Database.Inventory.collection = origInventoryCollection;
            AscNet.Common.Database.Character.collection = origCharacterCollection;
            AscNet.Common.Database.Stage.collection = origStageCollection;
            AscNet.GameServer.PacketFactory.ReqHandlers.Clear();
            foreach (var kvp in origHandlers)
                AscNet.GameServer.PacketFactory.ReqHandlers.Add(kvp.Key, kvp.Value);
            client.DropDatabase(testDbName);
        }
    }

    private static void ValidateP2PCompetitiveSyncAndGating(
        LoopbackSessionHarness harness,
        AscNet.Common.Database.Player localPlayer,
        string verifiedGmNodeId)
    {
        string? origP2PEnv = Environment.GetEnvironmentVariable("ASCNET_P2P_ENABLED");
        string? origScoreSettingsPath = ArenaLocalScoreSettings.PathOverride;
        string tempSettingsPath = Path.Combine(Path.GetTempPath(), $"ascnet_p2p_wz_test_{Guid.NewGuid():N}.json");
        var origSimState = localPlayer.SimulatedBattlefield;
        var origLevel = localPlayer.PlayerData.Level;
        var origPlayerCollection = AscNet.Common.Database.Player.collection;
        var origStageCollection = AscNet.Common.Database.Stage.collection;
        var origStage = harness.Session.stage;
        var origHandlers = new Dictionary<string, AscNet.GameServer.RequestPacketHandlerDelegate>(AscNet.GameServer.PacketFactory.ReqHandlers);
        string testDbName = $"asc_net_test_p2p_comp_{Guid.NewGuid():N}";
        var client = AscNet.Common.Database.Guild.collection.Database.Client;
        var testDb = client.GetDatabase(testDbName);
        AscNet.Common.Database.Player.collection = testDb.GetCollection<AscNet.Common.Database.Player>("players");
        AscNet.Common.Database.Stage.collection = testDb.GetCollection<AscNet.Common.Database.Stage>("stages");
        AscNet.GameServer.PacketFactory.LoadPacketHandlers();
        try
        {
            ArenaLocalScoreSettings.PathOverride = tempSettingsPath;
            P2PBridge.SetVerifiedGmNodeIdsForTests([verifiedGmNodeId]);

            // --- 1. GM-only command gating for /warzone, /wz, and /ppc ---
            static string RunCommand(AscNet.GameServer.Commands.Command cmd)
            {
                try
                {
                    cmd.Execute();
                    return string.Empty;
                }
                catch (AscNet.GameServer.Commands.CommandMessageCallbackException ex)
                {
                    return ex.Message;
                }
            }

            // P2P enabled + non-GM => blocked.
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
            P2PBridge.HandleEventLine("""{"event":"ready","node_id":"nonGmCompNode","synthetic_uid":1200000201}""");
            AssertEqual(true, P2PBridge.IsRestrictedCompetitiveCommandBlocked, "non-GM blocked when P2P enabled");

            string wzBlocked = RunCommand(new AscNet.GameServer.Commands.WarzoneCommand(harness.Session, ["tiers"]));
            string wzAliasBlocked = RunCommand(new AscNet.GameServer.Commands.WzCommand(harness.Session, ["tiers"]));
            string ppcBlocked = RunCommand(new AscNet.GameServer.Commands.PpcCommand(harness.Session, ["tiers"]));
            AssertEqual(true, wzBlocked.Contains("verified GMs", StringComparison.OrdinalIgnoreCase), "/warzone blocked for non-GM on P2P");
            AssertEqual(true, wzAliasBlocked.Contains("verified GMs", StringComparison.OrdinalIgnoreCase), "/wz blocked for non-GM on P2P");
            AssertEqual(true, ppcBlocked.Contains("verified GMs", StringComparison.OrdinalIgnoreCase), "/ppc blocked for non-GM on P2P");

            // P2P enabled + verified GM => allowed.
            P2PBridge.HandleEventLine($$"""{"event":"ready","node_id":"{{verifiedGmNodeId}}","synthetic_uid":1200000202}""");
            AssertEqual(false, P2PBridge.IsRestrictedCompetitiveCommandBlocked, "verified GM allowed when P2P enabled");
            string wzGm = RunCommand(new AscNet.GameServer.Commands.WarzoneCommand(harness.Session, ["tiers"]));
            string ppcGm = RunCommand(new AscNet.GameServer.Commands.PpcCommand(harness.Session, ["tiers"]));
            AssertEqual(false, wzGm.Contains("verified GMs", StringComparison.OrdinalIgnoreCase), "/warzone allowed for verified GM on P2P");
            AssertEqual(false, ppcGm.Contains("verified GMs", StringComparison.OrdinalIgnoreCase), "/ppc allowed for verified GM on P2P");

            // P2P disabled + non-GM => allowed.
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "0");
            P2PBridge.HandleEventLine("""{"event":"ready","node_id":"nonGmCompNode","synthetic_uid":1200000201}""");
            AssertEqual(false, P2PBridge.IsRestrictedCompetitiveCommandBlocked, "non-GM allowed when P2P disabled");
            string wzOff = RunCommand(new AscNet.GameServer.Commands.WarzoneCommand(harness.Session, ["tiers"]));
            string ppcOff = RunCommand(new AscNet.GameServer.Commands.PpcCommand(harness.Session, ["tiers"]));
            AssertEqual(false, wzOff.Contains("verified GMs", StringComparison.OrdinalIgnoreCase), "/warzone allowed when P2P disabled");
            AssertEqual(false, ppcOff.Contains("verified GMs", StringComparison.OrdinalIgnoreCase), "/ppc allowed when P2P disabled");

            // --- 2. Global War Zone zone & buff rotation sync + override suppression ---
            Type arenaModule = RequiredAscNetGameServerType("AscNet.GameServer.Handlers.ArenaModule");
            var selectAreas = RequiredMethod(arenaModule, "SelectedAreas", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic,
                [typeof(int), typeof(long), typeof(AscNet.Table.V2.share.fuben.arena.ChallengeAreaTable)]);
            var selectEvents = RequiredMethod(arenaModule, "SelectedGroupFightEventIds", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic,
                [typeof(int), typeof(long), typeof(IReadOnlyList<int>)]);
            var effectiveZoneOverride = RequiredMethod(arenaModule, "EffectiveZoneOverride", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic,
                [typeof(AscNet.Common.Database.SimulatedBattlefieldState)]);
            var fluctuationFactor = RequiredMethod(arenaModule, "FluctuationFactor", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic,
                [typeof(AscNet.Common.Database.SimulatedBattlefieldState)]);
            var markExpression = RequiredMethod(arenaModule, "MarkExpression", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic,
                [typeof(int), typeof(string), typeof(string)]);
            var canPublish = RequiredMethod(arenaModule, "CanPublishP2PScore", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic,
                [typeof(AscNet.Common.Database.SimulatedBattlefieldState), typeof(int)]);

            var challenge = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.fuben.arena.ChallengeAreaTable>().Single(r => r.ChallengeId == 14);
            // Offline, find two UIDs that get different zones at activity 486.
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "0");
            List<int> offAreas1 = (List<int>)selectAreas.Invoke(null, [486, 1L, challenge])!;
            long uid2 = 2L;
            for (; uid2 < 1000L; uid2++)
            {
                List<int> candidate = (List<int>)selectAreas.Invoke(null, [486, uid2, challenge])!;
                if (!offAreas1.SequenceEqual(candidate))
                    break;
            }
            AssertEqual(true, uid2 < 1000L, "found two distinct UIDs with different offline WZ zones");

            // On P2P, both UIDs get the exact same zones and support buffs.
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
            P2PBridge.HandleEventLine("""{"event":"ready","node_id":"nonGmCompNode","synthetic_uid":1200000201}""");
            List<int> p2pAreas1 = (List<int>)selectAreas.Invoke(null, [486, 1L, challenge])!;
            List<int> p2pAreas2 = (List<int>)selectAreas.Invoke(null, [486, uid2, challenge])!;
            AssertEqual(string.Join(",", p2pAreas1), string.Join(",", p2pAreas2), "P2P WZ SelectedAreas identical across UIDs");
            List<int> p2pEvents1 = (List<int>)selectEvents.Invoke(null, [486, 1L, p2pAreas1])!;
            List<int> p2pEvents2 = (List<int>)selectEvents.Invoke(null, [486, uid2, p2pAreas2])!;
            AssertEqual(string.Join(",", p2pEvents1), string.Join(",", p2pEvents2), "P2P WZ SelectedGroupFightEventIds identical across UIDs");

            // Non-GM offline overrides are ignored on P2P, and CanPublishP2PScore stays true for unmodified non-GM runs.
            var damageMark = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.fuben.arena.MarkTable>()
                .First(m => m.EnemyHpPoint?.Contains("EnemyHp", StringComparison.Ordinal) == true);
            ArenaLocalScoreSettings.SetDamagePercent([damageMark.MarkId], 250);
            var overrideState = new AscNet.Common.Database.SimulatedBattlefieldState
            {
                ArenaActivityNo = 486,
                ArenaZoneOverrideAreaId = 12,
                ArenaFluctuationLevel = ArenaModule.BaselineFluctuationLevel * 3
            };
            AssertEqual(0, (int)effectiveZoneOverride.Invoke(null, [overrideState])!, "non-GM P2P ignores ArenaZoneOverrideAreaId");
            AssertEqual(1.0, (double)fluctuationFactor.Invoke(null, [overrideState])!, "non-GM P2P ignores ArenaFluctuationLevel");
            AssertEqual(damageMark.EnemyHpPoint, (string?)markExpression.Invoke(null, [damageMark.MarkId, "EnemyHpPoint", damageMark.EnemyHpPoint]),
                "non-GM P2P ignores local /warzone dmg override");
            AssertEqual(true, (bool)canPublish.Invoke(null, [overrideState, damageMark.MarkId])!, "non-GM P2P publishes after suppressing overrides");

            // Verified GM with active custom modifiers does NOT pollute P2P leaderboard.
            P2PBridge.HandleEventLine($$"""{"event":"ready","node_id":"{{verifiedGmNodeId}}","synthetic_uid":1200000202}""");
            AssertEqual(12, (int)effectiveZoneOverride.Invoke(null, [overrideState])!, "GM keeps ArenaZoneOverrideAreaId");
            AssertEqual(3.0, (double)fluctuationFactor.Invoke(null, [overrideState])!, "GM keeps ArenaFluctuationLevel");
            AssertEqual(false, (bool)canPublish.Invoke(null, [overrideState, damageMark.MarkId])!, "GM with overrides does not publish to P2P");
            var cleanState = new AscNet.Common.Database.SimulatedBattlefieldState { ArenaActivityNo = 486 };
            AssertEqual(false, (bool)canPublish.Invoke(null, [cleanState, damageMark.MarkId])!, "GM with active dmg percent does not publish to P2P");
            ArenaLocalScoreSettings.ResetDamagePercent(null);
            AssertEqual(true, (bool)canPublish.Invoke(null, [cleanState, damageMark.MarkId])!, "GM without overrides publishes to P2P");

            // --- 3. PPC weekly-scoped P2P leaderboard + RankInfo + Intensive Battle rank ---
            P2PBridge.HandleEventLine("""{"event":"ready","node_id":"nonGmCompNode","synthetic_uid":1200000201}""");
            Type bossModule = RequiredAscNetGameServerType("AscNet.GameServer.Handlers.BossModule");
            var currentBossActivity = RequiredMethod(bossModule, "CurrentActivity", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic, [typeof(long?)]);
            int activityNo = (int)currentBossActivity.Invoke(null, [(long?)null])!;

            localPlayer.PlayerData.Level = 120;
            var ppcState = new AscNet.Common.Database.SimulatedBattlefieldState
            {
                BossActivityNo = activityNo,
                BossLevelType = 7,
                BossTotalScore = 0,
                BossCurrentTotalScore = 0,
                BossListOptions = new(),
                BossList = []
            };
            localPlayer.SimulatedBattlefield = ppcState;
            var buildBossLogin = RequiredMethod(bossModule, "BuildLoginData", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic, [typeof(AscNet.Common.Database.Player), typeof(long?)]);
            _ = buildBossLogin.Invoke(null, [localPlayer, (long?)null]);
            ppcState.BossLevelType = 7;
            AscNet.Common.Database.Player.collection.InsertOne(localPlayer);
            harness.Session.stage = CreateLoginAccountCompatibilityStage(localPlayer.PlayerData.Id);
            AscNet.Common.Database.Stage.collection.InsertOne(harness.Session.stage);

            // Feed current-week and stale previous-week scores, plus >3 character_ids, tie-break timestamp, and duplicate local UID.
            P2PBridge.HandleEventLine($$"""{"event":"score_update","from_peer":"currWeekPeer","from_uid":1300000210,"entry":{"board":"ppc:{{activityNo}}","bracket":7,"sub_key":0,"score":1050000,"character_ids":[1021001,1021002,0,1021003,1021004],"timestamp":1700000100,"profile":{"name":"CurrentWeek","level":120} } }""");
            // Equal score with NEWER timestamp must NOT overwrite earlier tie-break timestamp or team.
            P2PBridge.HandleEventLine($$"""{"event":"score_update","from_peer":"currWeekPeer","from_uid":1300000210,"entry":{"board":"ppc:{{activityNo}}","bracket":7,"sub_key":0,"score":1050000,"character_ids":[1021999],"timestamp":1700000999,"profile":{"name":"CurrentWeek","level":120} } }""");
            P2PBridge.HandleEventLine($$"""{"event":"score_update","from_peer":"oldWeekPeer","from_uid":1300000211,"entry":{"board":"ppc:{{activityNo - 1}}","bracket":7,"sub_key":0,"score":1050000,"character_ids":[1021001],"timestamp":1700000050,"profile":{"name":"OldWeek","level":120} } }""");
            // Impossible PPC score above authoritative grade ceiling (e.g. cross-tier inflation / tampering) must be rejected.
            P2PBridge.HandleEventLine($$"""{"event":"score_update","from_peer":"spoofPpcPeer","from_uid":1300000219,"entry":{"board":"ppc:{{activityNo}}","bracket":7,"sub_key":0,"score":2024830,"character_ids":[1021001],"timestamp":1700000060,"profile":{"name":"SpoofPpc","level":120} } }""");

            P2PScoreRecord cachedCurr = P2PBridge.GetLeaderboardScores($"ppc:{activityNo}", 7, 0).Single(s => s.Uid == 1300000210u);
            AssertEqual(1700000100L, cachedCurr.Timestamp, "equal-score newer score_update preserves earlier tie-break timestamp");
            AssertEqual(1021001, cachedCurr.CharacterIds[0], "equal-score newer score_update preserves PB character_ids");
            AssertEqual(false, P2PBridge.GetLeaderboardScores($"ppc:{activityNo}", 7, 0).Any(s => s.Uid == 1300000219u), "over-ceiling PPC score rejected at ingestion");

            // Earlier timestamp with equal score wins tie-break and updates.
            P2PBridge.HandleEventLine($$"""{"event":"score_update","from_peer":"tiePeer","from_uid":1300000215,"entry":{"board":"ppc:{{activityNo}}","bracket":7,"sub_key":0,"score":1050000,"character_ids":[1021005],"timestamp":1700000080,"profile":{"name":"TieWinner","level":120} } }""");

            InvokeRegisteredRequestHandler(nameof(BossSingleGetRankRequest), harness.Session, 88_101,
                new BossSingleGetRankRequest { Level = 7, SectionId = 0 });
            BossSingleGetRankResponse ppcRankRsp = ReadResponsePayload<BossSingleGetRankResponse>(harness, 88_101, nameof(BossSingleGetRankResponse), "P2P PPC GetRank");
            AssertEqual(0, ppcRankRsp.Code, "PPC GetRank succeeds");
            AssertEqual(0, ppcRankRsp.RankNum, "PPC GetRank RankNum is 0 when local score is 0");
            var rankRows = ppcRankRsp.RankList.Select(r => Newtonsoft.Json.Linq.JObject.FromObject(r)).ToList();
            AssertEqual(true, rankRows.Any(r => r.Value<string>("Name") == "CurrentWeek"), "PPC GetRank includes current week peer");
            AssertEqual(false, rankRows.Any(r => r.Value<string>("Name") == "OldWeek"), "PPC GetRank excludes previous week peer");
            AssertEqual(false, rankRows.Any(r => r.Value<string>("Name") == "SpoofPpc"), "PPC GetRank excludes over-ceiling spoofed peer");
            int tieWinnerIdx = rankRows.FindIndex(r => r.Value<string>("Name") == "TieWinner");
            int currWeekIdx = rankRows.FindIndex(r => r.Value<string>("Name") == "CurrentWeek");
            AssertEqual(true, tieWinnerIdx >= 0 && currWeekIdx > tieWinnerIdx, "PPC GetRank tie-breaks equal scores by earlier timestamp");
            var currCharList = rankRows.Single(r => r.Value<string>("Name") == "CurrentWeek")["CharacterList"] as Newtonsoft.Json.Linq.JArray;
            AssertEqual(3, currCharList?.Count ?? -1, "remote PPC CharacterList clamped to 3 valid entries");
            AssertEqual(0, currCharList?[0]?.Value<int>("LiberateLv") ?? -1, "remote PPC CharacterList entry includes LiberateLv");

            InvokeRegisteredRequestHandler(nameof(BossSingleRankInfoRequest), harness.Session, 88_102,
                new BossSingleRankInfoRequest { SectionId = 0 });
            BossSingleRankInfoResponse ppcInfoRsp = ReadResponsePayload<BossSingleRankInfoResponse>(harness, 88_102, nameof(BossSingleRankInfoResponse), "P2P PPC RankInfo");
            AssertEqual(0, ppcInfoRsp.Rank, "PPC RankInfo Rank is 0 when local score is 0");
            AssertEqual(rankRows.Count, ppcInfoRsp.TotalRank, "PPC RankInfo TotalRank includes current week P2P peer only");

            // Intensive Battle weekly-scoped P2P rank merge (including client-required HeadPortraitId, HeadFrameId, CharacterList capped at 3).
            P2PBridge.HandleEventLine($$"""{"event":"score_update","from_peer":"chalPeer","from_uid":1300000212,"entry":{"board":"ppc_challenge:{{activityNo}}","bracket":9,"sub_key":0,"score":810000,"character_ids":[1021001,1021002,1021003,1021004,0],"timestamp":1700000120,"profile":{"name":"IntensivePeer","level":120,"head_portrait_id":9000001,"head_frame_id":9000002} } }""");
            P2PBridge.HandleEventLine($$"""{"event":"score_update","from_peer":"oldChalPeer","from_uid":1300000213,"entry":{"board":"ppc_challenge:{{activityNo - 1}}","bracket":9,"sub_key":0,"score":810000,"character_ids":[1021001],"timestamp":1700000050,"profile":{"name":"OldIntensive","level":120} } }""");
            P2PBridge.HandleEventLine($$"""{"event":"score_update","from_peer":"spoofChalPeer","from_uid":1300000218,"entry":{"board":"ppc_challenge:{{activityNo}}","bracket":9,"sub_key":0,"score":2200000,"character_ids":[1021001],"timestamp":1700000055,"profile":{"name":"SpoofIntensive","level":120} } }""");

            InvokeRegisteredRequestHandler(nameof(BossSingleGetChallengeRankRequest), harness.Session, 88_103,
                new BossSingleGetChallengeRankRequest { StageId = 0 });
            BossSingleGetChallengeRankResponse chalRankRsp = ReadResponsePayload<BossSingleGetChallengeRankResponse>(harness, 88_103, nameof(BossSingleGetChallengeRankResponse), "P2P PPC ChallengeGetRank");
            var chalRows = chalRankRsp.RankList.Select(r => Newtonsoft.Json.Linq.JObject.FromObject(r)).ToList();
            AssertEqual(true, chalRows.Any(r => r.Value<string>("Name") == "IntensivePeer"), "PPC ChallengeGetRank includes current week peer");
            AssertEqual(false, chalRows.Any(r => r.Value<string>("Name") == "OldIntensive"), "PPC ChallengeGetRank excludes previous week peer");
            AssertEqual(false, chalRows.Any(r => r.Value<string>("Name") == "SpoofIntensive"), "PPC ChallengeGetRank excludes over-ceiling spoofed peer");
            AssertEqual(0, chalRankRsp.RankNum, "PPC ChallengeGetRank RankNum is 0 when local score is 0");
            var chalPeerRow = chalRows.Single(r => r.Value<string>("Name") == "IntensivePeer");
            AssertEqual(9000001L, chalPeerRow.Value<long>("HeadPortraitId"), "ChallengeGetRank row includes HeadPortraitId");
            AssertEqual(9000002L, chalPeerRow.Value<long>("HeadFrameId"), "ChallengeGetRank row includes HeadFrameId");
            var chalCharList = chalPeerRow["CharacterList"] as Newtonsoft.Json.Linq.JArray;
            AssertEqual(3, chalCharList?.Count ?? -1, "ChallengeGetRank CharacterList clamped to 3 valid entries");
            AssertEqual(0, chalCharList?[0]?.Value<int>("LiberateLv") ?? -1, "ChallengeGetRank CharacterList entry includes LiberateLv");

            // Tainted WZ score stays suppressed even after modifiers are cleared.
            var taintedWzState = new AscNet.Common.Database.SimulatedBattlefieldState { ArenaActivityNo = 486, ArenaTaintedActivityNo = 486 };
            AssertEqual(false, (bool)canPublish.Invoke(null, [taintedWzState, damageMark.MarkId])!, "tainted WZ state does not publish to P2P");
            var cleanWzState = new AscNet.Common.Database.SimulatedBattlefieldState { ArenaActivityNo = 488, ArenaTaintedActivityNo = 486 };
            AssertEqual(true, (bool)canPublish.Invoke(null, [cleanWzState, damageMark.MarkId])!, "untainted WZ cycle publishes to P2P");

            InvokeRegisteredRequestHandler(nameof(BossSingleChallengeRankInfoRequest), harness.Session, 88_104,
                new BossSingleChallengeRankInfoRequest { StageId = 0 });
            BossSingleChallengeRankInfoResponse chalInfoRsp = ReadResponsePayload<BossSingleChallengeRankInfoResponse>(harness, 88_104, nameof(BossSingleChallengeRankInfoResponse), "P2P PPC ChallengeRankInfo");
            AssertEqual(0, chalInfoRsp.Rank, "PPC ChallengeRankInfo Rank is 0 when local score is 0");
            AssertEqual(chalRows.Count, chalInfoRsp.TotalRank, "PPC ChallengeRankInfo TotalRank matches merged count");

            // Non-GM on P2P ignores offline custom /ppc intensive boss/weakness overrides.
            var grades = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.fuben.bosssingle.BossSingleGradeTable>();
            var grade8 = grades.First(g => g.LevelType == 8);
            ppcState.BossTotalScore = 2_000_000;
            ppcState.BossChallengeSelectedSection = 999_999;
            ppcState.BossChallengeSelectedFeatureGroup = 999_999;
            var resolveChallengeData = RequiredMethod(bossModule, "ResolveChallengeData", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic,
                [typeof(AscNet.Common.Database.SimulatedBattlefieldState), typeof(AscNet.Table.V2.share.fuben.bosssingle.BossSingleGradeTable)]);
            var resObj = resolveChallengeData.Invoke(null, [ppcState, grade8]);
            AssertEqual(true, resObj is not null, "ResolveChallengeData returns weekly intensive tuple");
            AssertEqual(true, ppcState.BossChallengeSelectedSection != 999_999 && ppcState.BossChallengeSelectedFeatureGroup != 999_999,
                "non-GM P2P resets custom intensive selection to weekly default");
            int defaultSection = ppcState.BossChallengeSelectedSection;
            int defaultFeatureGroup = ppcState.BossChallengeSelectedFeatureGroup;

            // Even a valid non-default section/feature group from offline mode is forced back to weekly default for non-GM on P2P.
            var allFeatureGroups = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.fuben.bosssingle.BossSingleChallengeFeatureGroupTable>()
                .Where(g => g.Id != defaultFeatureGroup)
                .ToList();
            if (allFeatureGroups.Count > 0)
            {
                ppcState.BossChallengeSelectedFeatureGroup = allFeatureGroups[0].Id;
                _ = resolveChallengeData.Invoke(null, [ppcState, grade8]);
                AssertEqual(defaultFeatureGroup, ppcState.BossChallengeSelectedFeatureGroup,
                    "non-GM P2P overrides valid offline feature group with weekly default");
            }
            AssertEqual(defaultSection, ppcState.BossChallengeSelectedSection, "weekly default section stable");

            // Historical score_update populates WZ & PPC boards and backfills profile WITHOUT marking offline peer online.
            P2PBridge.HandleEventLine($$"""{"event":"score_update","from_peer":"offlineLegendPeer","from_uid":1300000220,"historical":true,"entry":{"board":"warzone","bracket":16,"sub_key":{{activityNo}},"score":3100000,"character_ids":[1021001],"timestamp":1700000090,"profile":{"name":"OfflineLegend","level":120} } }""");
            AssertEqual(1, P2PBridge.GetLeaderboardScores("warzone", 16, activityNo).Count(s => s.Uid == 1300000220u), "historical score_update populates WZ leaderboard");
            AssertEqual(true, P2PBridge.TryGetRemotePlayerInfo(1300000220u, out var offlineLegendInfo), "historical score_update backfills peer profile");
            AssertEqual("OfflineLegend", offlineLegendInfo.Name, "historical score_update peer name");
            AssertEqual(false, offlineLegendInfo.IsOnline, "historical score_update does not mark offline peer online");

            // Auto-republish on login/reconnect: WZ across two distinct tiers, skipping tainted/stale/modified states.
            P2PBridge.SetConnectedForTests(true);
            while (P2PBridge.TryDequeueOutboundCommandForTests(out _)) { }
            var currentArenaActivity = (int)RequiredMethod(arenaModule, "CurrentActivity", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic, [typeof(long?)]).Invoke(null, [null])!;
            var arenaChallenges = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.fuben.arena.ChallengeAreaTable>()
                .Where(c => localPlayer.PlayerData.Level >= c.MinLv && (c.MaxLv <= 0 || localPlayer.PlayerData.Level <= c.MaxLv))
                .GroupBy(c => c.ArenaLv)
                .Select(g => g.First())
                .Take(2)
                .ToList();
            AssertEqual(true, arenaChallenges.Count >= 2, "at least two distinct WZ challenge tiers available");

            ppcState.ArenaActivityNo = currentArenaActivity;
            ppcState.ArenaTaintedActivityNo = 0;
            ppcState.ArenaZoneOverrideAreaId = 0;
            ppcState.ArenaFluctuationLevel = 0;
            ppcState.ArenaLevel = arenaChallenges[0].ArenaLv;
            ppcState.ArenaChallengeId = arenaChallenges[0].ChallengeId;
            var tier0Areas = ArenaModule.SelectedAreas(currentArenaActivity, localPlayer.PlayerData.Id, arenaChallenges[0], 0);
            ppcState.ArenaAreaMaxPoints = new Dictionary<int, int> { [tier0Areas[0]] = 1_450_000 };
            ppcState.ArenaPoint = 1_450_000;
            ppcState.ArenaLastPointTime = 1_766_400_111;
            ArenaModule.PublishCurrentScoreIfEligible(harness.Session);
            AssertEqual(true, P2PBridge.TryDequeueOutboundCommandForTests(out string wzRepublish1), "WZ auto-republish emits tier 1 score");
            AssertEqual(true, wzRepublish1.Contains("\"op\":\"publish_score\"", StringComparison.Ordinal)
                && wzRepublish1.Contains($"\"bracket\":{arenaChallenges[0].ChallengeId}", StringComparison.Ordinal)
                && wzRepublish1.Contains($"\"sub_key\":{currentArenaActivity}", StringComparison.Ordinal)
                && wzRepublish1.Contains("\"score\":1450000", StringComparison.Ordinal), "WZ tier 1 republish payload matches");

            ppcState.ArenaLevel = arenaChallenges[1].ArenaLv;
            ppcState.ArenaChallengeId = arenaChallenges[1].ChallengeId;
            var tier1Areas = ArenaModule.SelectedAreas(currentArenaActivity, localPlayer.PlayerData.Id, arenaChallenges[1], 0);
            ppcState.ArenaAreaMaxPoints = new Dictionary<int, int> { [tier1Areas[0]] = 2_650_000 };
            ppcState.ArenaPoint = 2_650_000;
            ArenaModule.PublishCurrentScoreIfEligible(harness.Session);
            AssertEqual(true, P2PBridge.TryDequeueOutboundCommandForTests(out string wzRepublish2), "WZ auto-republish emits tier 2 score");
            AssertEqual(true, wzRepublish2.Contains($"\"bracket\":{arenaChallenges[1].ChallengeId}", StringComparison.Ordinal)
                && wzRepublish2.Contains("\"score\":2650000", StringComparison.Ordinal), "WZ tier 2 republish payload matches");

            // Tampered local ArenaPoint (e.g. hand-edited MongoDB above Mark.tsv ceiling or mismatched with ArenaAreaMaxPoints) must NOT publish.
            ppcState.ArenaPoint = 1_145_141_919;
            ArenaModule.PublishCurrentScoreIfEligible(harness.Session);
            AssertEqual(false, P2PBridge.TryDequeueOutboundCommandForTests(out _), "tampered local WZ score skipped on auto-republish");
            ppcState.ArenaPoint = 2_650_000;

            // Tainted or stale WZ cycle must NOT auto-republish.
            ppcState.ArenaTaintedActivityNo = currentArenaActivity;
            ArenaModule.PublishCurrentScoreIfEligible(harness.Session);
            AssertEqual(false, P2PBridge.TryDequeueOutboundCommandForTests(out _), "tainted WZ score skipped on auto-republish");
            ppcState.ArenaTaintedActivityNo = 0;
            ppcState.ArenaActivityNo = currentArenaActivity - 1;
            ArenaModule.PublishCurrentScoreIfEligible(harness.Session);
            AssertEqual(false, P2PBridge.TryDequeueOutboundCommandForTests(out _), "previous-week WZ score skipped on auto-republish");

            // Auto-republish on login/reconnect: PPC Normal (total + section) & Intensive Battle (total + stage), skipping tainted/stale.
            var allBossSections = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.fuben.bosssingle.BossSingleSectionTable>();
            var grade8GroupIds = grade8.GroupId.Where(id => id > 0).ToHashSet();
            var grade8SectionIds = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.fuben.bosssingle.BossSingleGroupTable>()
                .Where(g => grade8GroupIds.Contains(g.Id))
                .SelectMany(g => g.SectionId)
                .ToHashSet();
            var bossSectionRows = allBossSections
                .Where(s => s.AfreshId == grade8.AfreshId && grade8SectionIds.Contains(s.SectionId) && s.StageId.Count > 0)
                .Take(3)
                .ToList();
            int ppcSectionId = bossSectionRows[0].SectionId;
            var challengeSectionRow = allBossSections.First(s => s.Id == defaultSection && s.AfreshId == grade8.AfreshId && s.StageId.Count > 0);
            int challengeStageId = challengeSectionRow.StageId[0];
            ppcState.BossActivityNo = activityNo;
            ppcState.BossOldLevelType = 7;
            ppcState.BossMaxScore = grade8.NeedScore;
            ppcState.BossTierOverridden = false;
            ppcState.BossLevelType = 8;
            ppcState.BossListOptions = new Dictionary<int, List<int>> { [8] = bossSectionRows.Select(s => s.SectionId).ToList() };
            ppcState.BossTotalScore = 1_860_000;
            ppcState.BossLastScoreTime = 1_766_400_222;
            ppcState.BossList = bossSectionRows.Select(s => s.SectionId).ToList();
            ppcState.BossStageRecords = bossSectionRows
                .Select(s => new AscNet.Common.Database.BossSingleStageRecordState { StageId = s.StageId[0], Score = 620_000, MaxScore = 620_000 })
                .ToList();
            ppcState.BossChallengeTaintedActivityNo = 0;
            ppcState.BossChallengeSelectedSection = defaultSection;
            ppcState.BossChallengeSelectedFeatureGroup = defaultFeatureGroup;
            int ownedCharId = checked((int)harness.Session.character.Characters[0].Id);
            ppcState.BossChallengeHistory =
            [
                new AscNet.Common.Database.BossSingleChallengeHistoryRecordState
                {
                    StageId = challengeStageId,
                    Score = 405_000,
                    Characters = [ownedCharId]
                }
            ];

            BossModule.PublishCurrentScoresIfEligible(harness.Session);
            List<string> ppcCmds = [];
            while (P2PBridge.TryDequeueOutboundCommandForTests(out string cmd))
                ppcCmds.Add(cmd);
            AssertEqual(true, ppcCmds.Any(c => c.Contains($"\"board\":\"ppc:{activityNo}\"", StringComparison.Ordinal) && c.Contains("\"bracket\":8", StringComparison.Ordinal) && c.Contains("\"sub_key\":0", StringComparison.Ordinal) && c.Contains("\"score\":1860000", StringComparison.Ordinal)),
                "PPC auto-republish emits normal total score");
            AssertEqual(true, ppcCmds.Any(c => c.Contains($"\"board\":\"ppc:{activityNo}\"", StringComparison.Ordinal) && c.Contains($"\"sub_key\":{ppcSectionId}", StringComparison.Ordinal) && c.Contains("\"score\":620000", StringComparison.Ordinal)),
                "PPC auto-republish emits active section score");
            AssertEqual(true, ppcCmds.Any(c => c.Contains($"\"board\":\"ppc_challenge:{activityNo}\"", StringComparison.Ordinal) && c.Contains("\"sub_key\":0", StringComparison.Ordinal) && c.Contains("\"score\":405000", StringComparison.Ordinal)),
                "PPC auto-republish emits intensive total score");
            AssertEqual(true, ppcCmds.Any(c => c.Contains($"\"board\":\"ppc_challenge:{activityNo}\"", StringComparison.Ordinal) && c.Contains($"\"sub_key\":{challengeStageId}", StringComparison.Ordinal) && c.Contains("\"score\":405000", StringComparison.Ordinal)),
                "PPC auto-republish emits intensive stage score");

            // Tainted Intensive Battle skips ppc_challenge while still publishing untainted normal PPC.
            ppcState.BossChallengeTaintedActivityNo = activityNo;
            BossModule.PublishCurrentScoresIfEligible(harness.Session);
            List<string> taintedChalCmds = [];
            while (P2PBridge.TryDequeueOutboundCommandForTests(out string cmd))
                taintedChalCmds.Add(cmd);
            AssertEqual(false, taintedChalCmds.Any(c => c.Contains("ppc_challenge:", StringComparison.Ordinal)),
                "tainted Intensive Battle skipped on auto-republish");
            AssertEqual(true, taintedChalCmds.Any(c => c.Contains($"\"board\":\"ppc:{activityNo}\"", StringComparison.Ordinal)),
                "untainted normal PPC still publishes when intensive is tainted");

            // Stale PPC week publishes nothing.
            ppcState.BossActivityNo = activityNo - 1;
            BossModule.PublishCurrentScoresIfEligible(harness.Session);
            AssertEqual(false, P2PBridge.TryDequeueOutboundCommandForTests(out _), "previous-week PPC scores skipped on auto-republish");

            // Offline-to-P2P loophole closures (non-vacuous with positive controls):
            // 1. Offline WZ commands (/warzone tier, zone auto, reset, fluctuation) taint the current cycle and never clear taint.
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "0");
            var wzChal = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.fuben.arena.ChallengeAreaTable>()
                .Where(c => localPlayer.PlayerData.Level >= c.MinLv && localPlayer.PlayerData.Level <= c.MaxLv)
                .OrderByDescending(c => c.ArenaLv)
                .First();
            ppcState.ArenaActivityNo = currentArenaActivity;
            ppcState.ArenaTaintedActivityNo = 0;
            ppcState.ArenaFluctuationLevel = 0;
            ArenaModule.SetTierFromCommand(harness.Session, "Legend");
            AssertEqual(currentArenaActivity, ppcState.ArenaTaintedActivityNo, "offline /warzone tier taints current WZ cycle");
            ArenaModule.SetZoneFromCommand(harness.Session, 0);
            AssertEqual(currentArenaActivity, ppcState.ArenaTaintedActivityNo, "/warzone zone auto cannot clear WZ taint");
            try { ArenaModule.ResetFromCommand(harness.Session); } catch (CommandMessageCallbackException) { }
            AssertEqual(currentArenaActivity, ppcState.ArenaTaintedActivityNo, "/warzone reset cannot clear WZ taint");
            ppcState.ArenaTaintedActivityNo = 0;
            ArenaModule.SetFluctuationFromCommand(harness.Session, 1);
            AssertEqual(currentArenaActivity, ppcState.ArenaTaintedActivityNo, "offline /warzone fluctuation taints current WZ cycle");
            ArenaModule.SetFluctuationFromCommand(harness.Session, 0);
            AssertEqual(currentArenaActivity, ppcState.ArenaTaintedActivityNo, "turning fluctuation back off does not clear WZ taint");

            // Non-vacuous WZ publish suppression + positive control: populate valid seed-1 area score, verify tainted blocks publish and untainted publishes.
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
            int seed1AreaId = ArenaModule.SelectedAreas(currentArenaActivity, localPlayer.PlayerData.Id, wzChal, 0)[0];
            ppcState.ArenaChallengeId = wzChal.ChallengeId;
            ppcState.ArenaLevel = wzChal.ArenaLv;
            ppcState.ArenaContributeScore = ArenaModule.MinimumReachableContributeScore(wzChal.ArenaLv);
            ppcState.ArenaTierOverridden = false;
            ppcState.ArenaZoneOverrideAreaId = 0;
            ppcState.ArenaAreaMaxPoints.Clear();
            ppcState.ArenaAreaMaxPoints[seed1AreaId] = 500_000;
            ppcState.ArenaPoint = 500_000;
            while (P2PBridge.TryDequeueOutboundCommandForTests(out _)) { }
            ArenaModule.PublishCurrentScoreIfEligible(harness.Session);
            AssertEqual(false, P2PBridge.TryDequeueOutboundCommandForTests(out _), "tainted WZ cycle after offline commands cannot publish on P2P");
            ppcState.ArenaTaintedActivityNo = 0;
            ArenaModule.PublishCurrentScoreIfEligible(harness.Session);
            AssertEqual(true, P2PBridge.TryDequeueOutboundCommandForTests(out string wzPosCmd) && wzPosCmd.Contains("\"board\":\"warzone\"", StringComparison.Ordinal),
                "positive control: same WZ state publishes when untainted");

            // 2. Offline PPC commands (/ppc tier, /ppc attempts, /ppc intensive boss & weakness) taint BOTH Normal and Intensive where applicable,
            //    and /ppc intensive reset does not clear Intensive taint.
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "0");
            ppcState.BossActivityNo = activityNo;
            ppcState.BossLevelType = 8;
            ppcState.BossNormalTaintedActivityNo = 0;
            ppcState.BossChallengeTaintedActivityNo = 0;
            int altPpcTier = BossModule.GetTierTypesForCommand(harness.Session).First(t => t != ppcState.BossLevelType);
            BossModule.SetTierFromCommand(harness.Session, altPpcTier);
            AssertEqual(activityNo, ppcState.BossNormalTaintedActivityNo, "offline /ppc tier taints current Normal PPC cycle");
            AssertEqual(activityNo, ppcState.BossChallengeTaintedActivityNo, "offline /ppc tier also taints current Intensive PPC cycle");
            ppcState.BossNormalTaintedActivityNo = 0;
            ppcState.BossChallengeTaintedActivityNo = 0;
            try { BossModule.SetChallengeAttemptsFromCommand(harness.Session, 0); } catch (CommandMessageCallbackException) { }
            AssertEqual(activityNo, ppcState.BossNormalTaintedActivityNo, "offline /ppc attempts/reset taints current Normal PPC cycle");
            AssertEqual(activityNo, ppcState.BossChallengeTaintedActivityNo, "offline /ppc attempts/reset also taints current Intensive PPC cycle");
            ppcState.BossChallengeTaintedActivityNo = 0;
            try { BossModule.SetIntensiveBossFromCommand(harness.Session, challengeSectionRow.SectionId.ToString()); } catch (CommandMessageCallbackException) { }
            AssertEqual(activityNo, ppcState.BossChallengeTaintedActivityNo, "offline /ppc intensive boss taints current Intensive PPC cycle");
            ppcState.BossChallengeTaintedActivityNo = 0;
            try { BossModule.SetIntensiveWeaknessFromCommand(harness.Session, defaultFeatureGroup); } catch (CommandMessageCallbackException) { }
            AssertEqual(activityNo, ppcState.BossChallengeTaintedActivityNo, "offline /ppc intensive weakness taints current Intensive PPC cycle");
            try { BossModule.ResetIntensiveFromCommand(harness.Session); } catch (CommandMessageCallbackException) { }
            AssertEqual(activityNo, ppcState.BossChallengeTaintedActivityNo, "/ppc intensive reset cannot clear Intensive PPC taint");

            // Non-vacuous PPC publish suppression + positive control: restore full valid Ultimate + Intensive state while tainted.
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
            ppcState.BossOldLevelType = 7;
            ppcState.BossMaxScore = grade8.NeedScore;
            ppcState.BossTierOverridden = false;
            ppcState.BossLevelType = 8;
            ppcState.BossListOptions = new Dictionary<int, List<int>> { [8] = bossSectionRows.Select(s => s.SectionId).ToList() };
            ppcState.BossList = bossSectionRows.Select(s => s.SectionId).ToList();
            ppcState.BossStageRecords = bossSectionRows
                .Select(s => new AscNet.Common.Database.BossSingleStageRecordState { StageId = s.StageId[0], Score = 620_000, MaxScore = 620_000, Characters = [ownedCharId], MaxCharacters = [ownedCharId] })
                .ToList();
            ppcState.BossTotalScore = 1_860_000;
            ppcState.BossChallengeSelectedSection = defaultSection;
            ppcState.BossChallengeSelectedFeatureGroup = defaultFeatureGroup;
            ppcState.BossChallengeHistory = [new AscNet.Common.Database.BossSingleChallengeHistoryRecordState { StageId = challengeStageId, Score = 405_000, Characters = [ownedCharId] }];
            while (P2PBridge.TryDequeueOutboundCommandForTests(out _)) { }
            BossModule.PublishCurrentScoresIfEligible(harness.Session);
            AssertEqual(false, P2PBridge.TryDequeueOutboundCommandForTests(out _), "tainted PPC cycles after offline commands cannot publish on P2P");
            ppcState.BossNormalTaintedActivityNo = 0;
            ppcState.BossChallengeTaintedActivityNo = 0;
            BossModule.PublishCurrentScoresIfEligible(harness.Session);
            List<string> ppcPosCmds = [];
            while (P2PBridge.TryDequeueOutboundCommandForTests(out string cmd)) ppcPosCmds.Add(cmd);
            AssertEqual(true, ppcPosCmds.Any(c => c.Contains($"\"board\":\"ppc:{activityNo}\"", StringComparison.Ordinal)), "positive control: untainted Normal PPC publishes");
            AssertEqual(true, ppcPosCmds.Any(c => c.Contains($"\"board\":\"ppc_challenge:{activityNo}\"", StringComparison.Ordinal)), "positive control: untainted Intensive PPC publishes");

            // 3. Offline fights (recorded while ASCNET_P2P_ENABLED=0) taint WZ, Normal PPC, and Intensive PPC cycles,
            //    and archived tainted Normal PPC records carry IsTainted through rollover so next-week Auto Clear stays tainted.
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "0");
            ppcState.ArenaActivityNo = currentArenaActivity;
            ppcState.ArenaJoined = true;
            ppcState.ArenaJoinActivity = currentArenaActivity;
            ppcState.ArenaChallengeId = wzChal.ChallengeId;
            ppcState.ArenaLevel = wzChal.ArenaLv;
            ppcState.ArenaTaintedActivityNo = 0;
            ppcState.ArenaZoneOverrideAreaId = 0;
            ppcState.ArenaFluctuationLevel = 0;
            ppcState.ArenaPoint = 0;
            ppcState.ArenaAreaMaxPoints.Clear();
            ppcState.ArenaStageMaxPoints.Clear();
            int offlineAreaId = ArenaModule.SelectedAreas(currentArenaActivity, localPlayer.PlayerData.Id, wzChal, 0)[0];
            var offlineAreaStage = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.fuben.arena.AreaStageTable>().Single(a => a.Id == offlineAreaId);
            uint offlineStageId = checked((uint)offlineAreaStage.StageId[0]);
            harness.Session.fight = new Fight(new PreFightRequest
            {
                PreFightData = new PreFightRequest.PreFightRequestPreFightData
                {
                    ChallengeCount = 1, StageId = offlineStageId, SelectAreaId = offlineAreaId,
                    ArenaSelectIndex = 0, CardIds = [harness.Session.character.Characters[0].Id, 0u, 0u], RobotIds = []
                }
            }, 1);
            ArenaResult? offlineArenaResult = ArenaModule.RecordFightResult(harness.Session, new FightSettleResult
            {
                IsWin = true, StageId = offlineStageId, StartFrame = 1, SettleFrame = 3825, PauseFrame = 1423,
                LeftTime = 179, DeathTotalEnemy = 5, TotalDamage = 5_000_000L,
                StringToIntRecord = new Dictionary<string, int> { ["NpcGroup"] = 5 },
                NpcHpInfo = new() { [1] = new NpcHp { Type = 1, AttrTable = new() { [1] = new Dictionary<object, object> { ["Value"] = 100, ["MaxValue"] = 100 } }, BuffIds = [] } }
            });
            AssertEqual(true, offlineArenaResult is not null && ppcState.ArenaPoint > 0, "offline WZ fight settles locally");
            AssertEqual(currentArenaActivity, ppcState.ArenaTaintedActivityNo, "WZ fight recorded while P2P is disabled taints current cycle");

            // Offline Normal PPC & Intensive PPC commits via BossSingleSaveScoreRequest taint their cycles.
            int normalStageId = bossSectionRows[0].StageId[0];
            ppcState.BossActivityNo = activityNo;
            ppcState.BossLevelType = 8;
            ppcState.BossList = bossSectionRows.Select(s => s.SectionId).ToList();
            ppcState.BossStageRecords.Clear();
            ppcState.BossHistory.Clear();
            ppcState.BossCharacterPoints.Clear();
            ppcState.BossChallengeCount = 0;
            ppcState.BossAutoFightCount = 0;
            ppcState.BossTotalScore = 0;
            ppcState.BossNormalTaintedActivityNo = 0;
            ppcState.BossChallengeTaintedActivityNo = 0;
            harness.Session.PendingBossSingleScore = new BossSinglePendingScore
            {
                StageId = normalStageId, StageType = 1, IsWin = true, SectionId = ppcSectionId,
                Characters = [ownedCharId], Partners = [],
                Result = new BossSingleFightResult { TotalScore = 25_000, StageStatus = 1 }
            };
            while (harness.TryReadAvailablePacket("drain before offline Normal PPC save", out _)) { }
            InvokeRegisteredRequestHandler(nameof(BossSingleSaveScoreRequest), harness.Session, 77_301, new BossSingleSaveScoreRequest { StageId = normalStageId });
            AssertEqual(0, ReadResponsePayload<BossSingleSaveScoreResponse>(harness, 77_301, nameof(BossSingleSaveScoreResponse), "offline Normal PPC save", maxPacketsToRead: 8).Code, "offline Normal PPC save commits locally");
            AssertEqual(activityNo, ppcState.BossNormalTaintedActivityNo, "offline Normal PPC commit taints Normal cycle");
            AssertEqual(activityNo, ppcState.BossChallengeTaintedActivityNo, "offline Normal PPC commit also taints Intensive cycle");

            // Unlock Intensive Battle (1.8M+ Normal PPC score in Ultimate) before saving Intensive score offline.
            ppcState.BossStageRecords = bossSectionRows
                .Select(s => new AscNet.Common.Database.BossSingleStageRecordState { StageId = s.StageId[0], Score = 620_000, MaxScore = 620_000, Characters = [ownedCharId], MaxCharacters = [ownedCharId] })
                .ToList();
            ppcState.BossTotalScore = 1_860_000;
            ppcState.BossChallengeTaintedActivityNo = 0;
            ppcState.BossChallengeHistory.Clear();
            harness.Session.PendingBossSingleScore = new BossSinglePendingScore
            {
                StageId = challengeStageId, StageType = 3, IsWin = true, SectionId = defaultSection,
                Characters = [ownedCharId], Partners = [],
                Result = new BossSingleFightResult { TotalScore = 300_000, StageStatus = 1 }
            };
            while (harness.TryReadAvailablePacket("drain before offline Intensive PPC save", out _)) { }
            InvokeRegisteredRequestHandler(nameof(BossSingleSaveScoreRequest), harness.Session, 77_302, new BossSingleSaveScoreRequest { StageId = challengeStageId });
            AssertEqual(0, ReadResponsePayload<BossSingleSaveScoreResponse>(harness, 77_302, nameof(BossSingleSaveScoreResponse), "offline Intensive PPC save", maxPacketsToRead: 8).Code, "offline Intensive PPC save commits locally");
            AssertEqual(activityNo, ppcState.BossChallengeTaintedActivityNo, "offline Intensive PPC commit taints Intensive cycle");

            // Archive tainted Normal PPC record (simulating weekly rollover via SetTierFromCommand -> ArchiveCurrentRecords),
            // then switch to clean untainted P2P week and run BossSingleAutoFightRequest -> must carry taint and NOT publish!
            BossModule.SetTierFromCommand(harness.Session, altPpcTier);
            var archivedTainted = ppcState.BossHistory.Single(h => h.StageId == normalStageId);
            AssertEqual(true, archivedTainted.IsTainted, "archived record from tainted Normal PPC cycle preserves IsTainted=true");

            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
            ppcState.BossOldLevelType = 7;
            ppcState.BossMaxScore = grade8.NeedScore;
            ppcState.BossTierOverridden = false;
            ppcState.BossLevelType = 8;
            ppcState.BossListOptions = new Dictionary<int, List<int>> { [8] = bossSectionRows.Select(s => s.SectionId).ToList() };
            ppcState.BossList = bossSectionRows.Select(s => s.SectionId).ToList();
            ppcState.BossStageRecords.Clear();
            ppcState.BossCharacterPoints.Clear();
            ppcState.BossChallengeCount = 0;
            ppcState.BossAutoFightCount = 0;
            ppcState.BossTotalScore = 0;
            ppcState.BossNormalTaintedActivityNo = 0;
            ppcState.BossChallengeTaintedActivityNo = 0;
            while (P2PBridge.TryDequeueOutboundCommandForTests(out _)) { }
            while (harness.TryReadAvailablePacket("drain before tainted auto-clear", out _)) { }
            InvokeRegisteredRequestHandler(nameof(BossSingleAutoFightRequest), harness.Session, 77_303, new BossSingleAutoFightRequest { StageId = normalStageId });
            AssertEqual(0, ReadResponsePayload<BossSingleAutoFightResponse>(harness, 77_303, nameof(BossSingleAutoFightResponse), "auto-clear tainted history", maxPacketsToRead: 8).Code, "auto-clear from tainted history still works locally");
            AssertEqual(activityNo, ppcState.BossNormalTaintedActivityNo, "auto-clear from tainted BossHistory taints current Normal PPC cycle");
            AssertEqual(activityNo, ppcState.BossChallengeTaintedActivityNo, "auto-clear from tainted BossHistory before Intensive unlock also taints Intensive cycle");
            AssertEqual(false, P2PBridge.TryDequeueOutboundCommandForTests(out _), "auto-clear from tainted BossHistory publishes nothing to P2P");

            // 4. Non-regression: transient P2P sidecar disconnect (ASCNET_P2P_ENABLED=1, IsConnected=false) does NOT taint clean fights,
            //    and scores publish normally once the sidecar reconnects.
            P2PBridge.SetConnectedForTests(false);
            ppcState.ArenaActivityNo = currentArenaActivity;
            ppcState.ArenaJoined = true;
            ppcState.ArenaJoinActivity = currentArenaActivity;
            ppcState.ArenaChallengeId = wzChal.ChallengeId;
            ppcState.ArenaLevel = wzChal.ArenaLv;
            ppcState.ArenaContributeScore = ArenaModule.MinimumReachableContributeScore(wzChal.ArenaLv);
            ppcState.ArenaTierOverridden = false;
            ppcState.ArenaTaintedActivityNo = 0;
            ppcState.ArenaZoneOverrideAreaId = 0;
            ppcState.ArenaFluctuationLevel = 0;
            ppcState.ArenaPoint = 0;
            ppcState.ArenaAreaMaxPoints.Clear();
            ppcState.ArenaStageMaxPoints.Clear();
            var seed1AreaStage = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.fuben.arena.AreaStageTable>().Single(a => a.Id == seed1AreaId);
            uint seed1StageId = checked((uint)seed1AreaStage.StageId[0]);
            harness.Session.fight = new Fight(new PreFightRequest
            {
                PreFightData = new PreFightRequest.PreFightRequestPreFightData
                {
                    ChallengeCount = 1, StageId = seed1StageId, SelectAreaId = seed1AreaId,
                    ArenaSelectIndex = 0, CardIds = [harness.Session.character.Characters[0].Id, 0u, 0u], RobotIds = []
                }
            }, 1);
            ArenaModule.RecordFightResult(harness.Session, new FightSettleResult
            {
                IsWin = true, StageId = seed1StageId, StartFrame = 1, SettleFrame = 3825, PauseFrame = 1423,
                LeftTime = 179, DeathTotalEnemy = 5, TotalDamage = 5_000_000L,
                StringToIntRecord = new Dictionary<string, int> { ["NpcGroup"] = 5 },
                NpcHpInfo = new() { [1] = new NpcHp { Type = 1, AttrTable = new() { [1] = new Dictionary<object, object> { ["Value"] = 100, ["MaxValue"] = 100 } }, BuffIds = [] } }
            });
            AssertEqual(0, ppcState.ArenaTaintedActivityNo, "transient sidecar disconnect does NOT taint clean online WZ fight");

            ppcState.BossStageRecords.Clear();
            ppcState.BossCharacterPoints.Clear();
            ppcState.BossChallengeCount = 0;
            ppcState.BossTotalScore = 0;
            ppcState.BossNormalTaintedActivityNo = 0;
            ppcState.BossChallengeTaintedActivityNo = 0;
            ppcState.BossChallengeSelectedSection = defaultSection;
            ppcState.BossChallengeSelectedFeatureGroup = defaultFeatureGroup;
            ppcState.BossChallengeHistory.Clear();
            harness.Session.PendingBossSingleScore = new BossSinglePendingScore
            {
                StageId = normalStageId, StageType = 1, IsWin = true, SectionId = ppcSectionId,
                Characters = [ownedCharId], Partners = [],
                Result = new BossSingleFightResult { TotalScore = 25_000, StageStatus = 1 }
            };
            while (harness.TryReadAvailablePacket("drain before online disconnected Normal PPC save", out _)) { }
            InvokeRegisteredRequestHandler(nameof(BossSingleSaveScoreRequest), harness.Session, 77_304, new BossSingleSaveScoreRequest { StageId = normalStageId });
            AssertEqual(0, ReadResponsePayload<BossSingleSaveScoreResponse>(harness, 77_304, nameof(BossSingleSaveScoreResponse), "online disconnected Normal PPC save", maxPacketsToRead: 8).Code, "online disconnected Normal PPC save succeeds");
            AssertEqual(0, ppcState.BossNormalTaintedActivityNo, "transient sidecar disconnect does NOT taint clean online Normal PPC fight");

            // Restore 1.8M+ Normal PPC score for Intensive unlock before testing online disconnected Intensive save.
            ppcState.BossStageRecords = bossSectionRows
                .Select(s => new AscNet.Common.Database.BossSingleStageRecordState { StageId = s.StageId[0], Score = 620_000, MaxScore = 620_000, Characters = [ownedCharId], MaxCharacters = [ownedCharId] })
                .ToList();
            ppcState.BossTotalScore = 1_860_000;
            harness.Session.PendingBossSingleScore = new BossSinglePendingScore
            {
                StageId = challengeStageId, StageType = 3, IsWin = true, SectionId = defaultSection,
                Characters = [ownedCharId], Partners = [],
                Result = new BossSingleFightResult { TotalScore = 300_000, StageStatus = 1 }
            };
            while (harness.TryReadAvailablePacket("drain before online disconnected Intensive PPC save", out _)) { }
            InvokeRegisteredRequestHandler(nameof(BossSingleSaveScoreRequest), harness.Session, 77_305, new BossSingleSaveScoreRequest { StageId = challengeStageId });
            AssertEqual(0, ReadResponsePayload<BossSingleSaveScoreResponse>(harness, 77_305, nameof(BossSingleSaveScoreResponse), "online disconnected Intensive PPC save", maxPacketsToRead: 8).Code, "online disconnected Intensive PPC save succeeds");
            AssertEqual(0, ppcState.BossChallengeTaintedActivityNo, "transient sidecar disconnect does NOT taint clean online Intensive PPC fight");

            // Once sidecar reconnects, all three clean scores auto-republish!
            P2PBridge.SetConnectedForTests(true);
            while (P2PBridge.TryDequeueOutboundCommandForTests(out _)) { }
            ArenaModule.PublishCurrentScoreIfEligible(harness.Session);
            BossModule.PublishCurrentScoresIfEligible(harness.Session);
            List<string> reconnCmds = [];
            while (P2PBridge.TryDequeueOutboundCommandForTests(out string cmd)) reconnCmds.Add(cmd);
            AssertEqual(true, reconnCmds.Any(c => c.Contains("\"board\":\"warzone\"", StringComparison.Ordinal)), "clean WZ fight during transient disconnect publishes after reconnect");
            AssertEqual(true, reconnCmds.Any(c => c.Contains($"\"board\":\"ppc:{activityNo}\"", StringComparison.Ordinal)), "clean Normal PPC fight during transient disconnect publishes after reconnect");
            AssertEqual(true, reconnCmds.Any(c => c.Contains($"\"board\":\"ppc_challenge:{activityNo}\"", StringComparison.Ordinal)), "clean Intensive PPC fight during transient disconnect publishes after reconnect");

            // 5. Offline tier-set -> P2P toggle-on regression suite ("set Legend when turn off P2P and turn it on after"):
            // 5a. Player legitimately in Hero (ContributeScore = 45) turns off P2P, sets Legend, fights offline, turns P2P back on ->
            //     immediately restored to Hero (45 ContributeScore), offline Legend score cleared, never stays in Legend!
            var allWzChallenges = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.fuben.arena.ChallengeAreaTable>()
                .Where(c => localPlayer.PlayerData.Level >= c.MinLv && localPlayer.PlayerData.Level <= c.MaxLv)
                .ToList();
            var eliteChal = allWzChallenges.Single(c => c.ArenaLv == 4);
            var heroChal = allWzChallenges.Single(c => c.ArenaLv == 6);
            var legendChal = allWzChallenges.Single(c => c.ArenaLv == 7);

            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "0");
            ppcState.ArenaActivityNo = currentArenaActivity;
            ppcState.ArenaLevel = heroChal.ArenaLv;
            ppcState.ArenaChallengeId = heroChal.ChallengeId;
            ppcState.ArenaContributeScore = 45;
            ppcState.ArenaProtectedScore = 1;
            ppcState.ArenaTierOverridden = false;
            ppcState.ArenaTaintedActivityNo = 0;
            ArenaModule.SetTierFromCommand(harness.Session, "Legend");
            AssertEqual(legendChal.ArenaLv, ppcState.ArenaLevel, "offline /warzone tier Legend applies in offline solo mode");
            AssertEqual(true, ppcState.ArenaTierOverridden, "offline /warzone tier marks ArenaTierOverridden");
            ppcState.ArenaJoined = true;
            ppcState.ArenaJoinActivity = currentArenaActivity;
            ppcState.ArenaAreaMaxPoints[seed1AreaId] = 950_000;
            ppcState.ArenaPoint = 950_000;

            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
            while (harness.TryReadAvailablePacket("drain before P2P toggle-on WZ ScoreQuery", out _)) { }
            InvokeRegisteredRequestHandler("ScoreQueryRequest", harness.Session, 77_310, new Dictionary<string, object>());
            AscNet.GameServer.Handlers.ScoreQueryResponse restoredWzScore = ReadResponsePayload<AscNet.GameServer.Handlers.ScoreQueryResponse>(harness, 77_310, nameof(AscNet.GameServer.Handlers.ScoreQueryResponse), "P2P toggle-on WZ ScoreQuery", maxPacketsToRead: 16);
            AssertEqual(heroChal.ArenaLv, restoredWzScore.ArenaLevel, "turning P2P back on immediately reverts offline Legend back to earned Hero tier");
            AssertEqual(heroChal.ChallengeId, restoredWzScore.ChallengeId, "turning P2P back on restores earned Hero ChallengeId");
            AssertEqual(45, ppcState.ArenaContributeScore, "turning P2P back on preserves earned Hero ContributeScore");
            AssertEqual(1, ppcState.ArenaProtectedScore, "turning P2P back on preserves earned Hero ProtectedScore");
            AssertEqual(0, ppcState.ArenaPoint, "turning P2P back on clears offline Legend points");
            AssertEqual(false, ppcState.ArenaJoined, "turning P2P back on clears offline Legend room join");
            AssertEqual(0, ppcState.ArenaTaintedActivityNo, "wiping offline points and restoring clean tier clears cycle taint for future clean P2P runs");

            // 5b. Offline Legend across cycle rollover: setting Legend offline in previous cycle and turning P2P on after rollover
            //     restores initial Elite BEFORE SettleCycle (no Legend Keep/Down rewards, no demote-to-Hero shortcut, no P2P publish).
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "0");
            ppcState.ArenaActivityNo = currentArenaActivity - 2;
            ppcState.ArenaLevel = eliteChal.ArenaLv;
            ppcState.ArenaChallengeId = eliteChal.ChallengeId;
            ppcState.ArenaContributeScore = 0;
            ppcState.ArenaProtectedScore = 0;
            ppcState.ArenaTierOverridden = false;
            ppcState.ArenaTaintedActivityNo = 0;
            // Set Legend directly for the simulated past cycle without ReconcileLive advancing the clock early.
            ppcState.ArenaCleanLevel = eliteChal.ArenaLv;
            ppcState.ArenaCleanContributeScore = 0;
            ppcState.ArenaCleanProtectedScore = 0;
            ppcState.ArenaTierOverridden = true;
            ppcState.ArenaLevel = legendChal.ArenaLv;
            ppcState.ArenaChallengeId = legendChal.ChallengeId;
            ppcState.ArenaJoined = true;
            ppcState.ArenaJoinActivity = currentArenaActivity - 2;
            ppcState.ArenaPoint = 1_200_000;
            ppcState.ArenaTaintedActivityNo = currentArenaActivity - 2;

            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
            (ActivityResultNotify? rolloverNotify, NotifyArenaActivity rolloverActivity) = ArenaModule.ReconcileLogin(harness.Session);
            AssertEqual(true, rolloverNotify is not null, "rollover after offline Legend produces cycle settlement");
            AssertEqual(eliteChal.ChallengeId, rolloverNotify!.ChallengeId, "rollover settles restored Elite tier rather than Legend");
            AssertEqual(eliteChal.ArenaLv, rolloverActivity.ArenaLevel, "player starts new P2P cycle in Elite, not Legend or Hero");

            // 5c. Retroactive pre-patch save protection: an account already sitting in Legend with ArenaContributeScore = 0
            //     (from pre-fix /warzone tier Legend) is reverted to Elite on P2P, whereas an earned Legend (ContributeScore >= 20) stays in Legend.
            ppcState.ArenaActivityNo = currentArenaActivity;
            ppcState.ArenaLevel = legendChal.ArenaLv;
            ppcState.ArenaChallengeId = legendChal.ChallengeId;
            ppcState.ArenaContributeScore = 0;
            ppcState.ArenaTierOverridden = false;
            ppcState.ArenaPoint = 777_000;
            (_, NotifyArenaActivity retroActivity) = ArenaModule.ReconcileLogin(harness.Session);
            AssertEqual(eliteChal.ArenaLv, retroActivity.ArenaLevel, "retroactive pre-patch Legend save with 0 ContributeScore reverts to Elite on P2P");
            AssertEqual(0, ppcState.ArenaPoint, "retroactive revert clears cheated Legend points");

            ppcState.ArenaLevel = legendChal.ArenaLv;
            ppcState.ArenaChallengeId = legendChal.ChallengeId;
            ppcState.ArenaContributeScore = ArenaModule.MinimumReachableContributeScore(legendChal.ArenaLv);
            ppcState.ArenaTierOverridden = false;
            (_, NotifyArenaActivity legitLegendActivity) = ArenaModule.ReconcileLogin(harness.Session);
            AssertEqual(legendChal.ArenaLv, legitLegendActivity.ArenaLevel, "earned Legend save with reachable ContributeScore stays in Legend on P2P");

            // 5d. Offline tainted rollover farming: Hero (100 ContributeScore) plays tainted offline fight and promotes offline to Legend
            //     (ContributeScore = 25); turning P2P back on restores pre-promotion clean Hero (100 ContributeScore).
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "0");
            ppcState.ArenaActivityNo = currentArenaActivity - 2;
            ppcState.ArenaLevel = heroChal.ArenaLv;
            ppcState.ArenaChallengeId = heroChal.ChallengeId;
            ppcState.ArenaContributeScore = 100;
            ppcState.ArenaProtectedScore = 0;
            ppcState.ArenaTierOverridden = false;
            ppcState.ArenaPoint = 1_500_000;
            ppcState.ArenaTaintedActivityNo = currentArenaActivity - 2;
            (_, NotifyArenaActivity offlinePromoted) = ArenaModule.ReconcileLogin(harness.Session);
            AssertEqual(legendChal.ArenaLv, offlinePromoted.ArenaLevel, "offline tainted cycle still promotes in solo offline mode");
            AssertEqual(true, ppcState.ArenaTierOverridden, "offline promotion from tainted cycle marks ArenaTierOverridden");

            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
            (_, NotifyArenaActivity restoredFromOfflinePromo) = ArenaModule.ReconcileLogin(harness.Session);
            AssertEqual(heroChal.ArenaLv, restoredFromOfflinePromo.ArenaLevel, "turning P2P back on reverts offline tainted promotion back to Hero");
            AssertEqual(100, ppcState.ArenaContributeScore, "turning P2P back on restores pre-offline-promotion Hero ContributeScore");

            // 5e. Pain Cage equivalent: turning off P2P, running /ppc tier 8 without 1M score prerequisite, and turning P2P back on
            //     reverts Ultimate (8) back to Advanced (7) both same-week and retroactively.
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "0");
            ppcState.BossActivityNo = activityNo;
            ppcState.BossOldLevelType = 7;
            ppcState.BossMaxScore = 0;
            ppcState.BossLevelType = 7;
            ppcState.BossTierOverridden = false;
            ppcState.BossListOptions = new();
            _ = buildBossLogin.Invoke(null, [localPlayer, (long?)null]);
            AssertEqual(7, ppcState.BossLevelType, "fresh Lv120 account starts in Advanced PPC (7)");
            BossModule.SetTierFromCommand(harness.Session, 8);
            AssertEqual(8, ppcState.BossLevelType, "offline /ppc tier 8 applies in solo offline mode");
            AssertEqual(true, ppcState.BossTierOverridden, "offline /ppc tier 8 marks BossTierOverridden");

            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
            _ = buildBossLogin.Invoke(null, [localPlayer, (long?)null]);
            AssertEqual(7, ppcState.BossLevelType, "turning P2P back on reverts offline /ppc tier 8 back to Advanced (7)");
            AssertEqual(false, ppcState.BossListOptions.ContainsKey(8), "Ultimate (8) removed from BossListOptions on P2P without 1M unlock");

            // Retroactive pre-patch /ppc tier 8 save (BossTierOverridden=false, BossMaxScore=0) also reverts to Advanced (7) on P2P.
            ppcState.BossLevelType = 8;
            ppcState.BossTierOverridden = false;
            ppcState.BossMaxScore = 0;
            ppcState.BossListOptions[8] = bossSectionRows.Select(s => s.SectionId).ToList();
            _ = buildBossLogin.Invoke(null, [localPlayer, (long?)null]);
            AssertEqual(7, ppcState.BossLevelType, "retroactive un-earned Ultimate PPC save reverts to Advanced (7) on P2P");

            // 5f. Verified GM online on P2P can set Legend and Ultimate PPC, and keeps them (and custom Intensive selection)
            //     across ReconcileLogin / ResolveChallengeData even before sidecar handshake.
            P2PBridge.HandleEventLine($$"""{"event":"ready","node_id":"{{verifiedGmNodeId}}","synthetic_uid":1200000202}""");
            ArenaModule.SetTierFromCommand(harness.Session, "Legend");
            BossModule.SetTierFromCommand(harness.Session, 8);
            int gmAltFeatureGroup = allFeatureGroups.Count > 0 ? allFeatureGroups[0].Id : defaultFeatureGroup;
            ppcState.BossChallengeSelectedFeatureGroup = gmAltFeatureGroup;
            P2PBridge.SetLocalIdentityForTests(null, 0u); // simulate startup before sidecar ready event
            (_, NotifyArenaActivity gmStartupArena) = ArenaModule.ReconcileLogin(harness.Session);
            _ = buildBossLogin.Invoke(null, [localPlayer, (long?)null]);
            _ = resolveChallengeData.Invoke(null, [ppcState, grade8]);
            AssertEqual(legendChal.ArenaLv, gmStartupArena.ArenaLevel, "verified GM-set Legend survives startup ReconcileLogin before sidecar handshake");
            AssertEqual(8, ppcState.BossLevelType, "verified GM-set Ultimate PPC survives startup BuildLoginData before sidecar handshake");
            AssertEqual(gmAltFeatureGroup, ppcState.BossChallengeSelectedFeatureGroup, "custom Intensive feature group is not overwritten before sidecar handshake");
            P2PBridge.HandleEventLine("""{"event":"ready","node_id":"nonGmCompNode","synthetic_uid":1200000201}""");

            // 5g. Bracket desync (ArenaLevel=4 Elite + ArenaChallengeId=16 Legend) and lowered Commandant level (<80 in Legend)
            //     both revert cleanly via EnforceP2PTierLegitimacy without crashing login.
            ppcState.ArenaActivityNo = currentArenaActivity;
            ppcState.ArenaLevel = eliteChal.ArenaLv;
            ppcState.ArenaChallengeId = legendChal.ChallengeId;
            ppcState.ArenaContributeScore = 0;
            ppcState.ArenaTierOverridden = false;
            (_, NotifyArenaActivity desyncReverted) = ArenaModule.ReconcileLogin(harness.Session);
            AssertEqual(eliteChal.ChallengeId, desyncReverted.ChallengeId, "mismatched ArenaLevel=4 + ArenaChallengeId=16 reverts ChallengeId to Elite");

            ppcState.ArenaLevel = legendChal.ArenaLv;
            ppcState.ArenaChallengeId = legendChal.ChallengeId;
            ppcState.ArenaContributeScore = ArenaModule.MinimumReachableContributeScore(legendChal.ArenaLv);
            ppcState.ArenaTierOverridden = false;
            localPlayer.PlayerData.Level = 50;
            (_, NotifyArenaActivity lowLevelReverted) = ArenaModule.ReconcileLogin(harness.Session);
            AssertEqual(4, lowLevelReverted.ArenaLevel, "lowered Commandant level (<80) in Legend reverts cleanly to Lv50 Elite without crashing");
            localPlayer.PlayerData.Level = 120;

            // 5h. MongoDB BSON round-trip of override/clean fields, BossClaimedRewardIds preservation (no weekly reward duplication),
            //     clean pre-command archive preservation, and live NotifyFubenBossSingleData push on tier reversion.
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "0");
            ppcState.ArenaActivityNo = currentArenaActivity;
            ppcState.ArenaLevel = heroChal.ArenaLv;
            ppcState.ArenaChallengeId = heroChal.ChallengeId;
            ppcState.ArenaContributeScore = 50;
            ppcState.ArenaProtectedScore = 1;
            ppcState.ArenaTierOverridden = false;
            ppcState.ArenaCleanTierSuspended = false;
            ArenaModule.SetTierFromCommand(harness.Session, "Legend");

            ppcState.BossActivityNo = activityNo;
            ppcState.BossOldLevelType = 7;
            ppcState.BossMaxScore = 0;
            ppcState.BossLevelType = 7;
            ppcState.BossTierOverridden = false;
            ppcState.BossNormalTaintedActivityNo = 0;
            ppcState.BossListOptions = new();
            _ = buildBossLogin.Invoke(null, [localPlayer, (long?)null]);
            int cleanTier7Section = ppcState.BossList[0];
            int cleanTier7Stage = allBossSections.First(s => s.SectionId == cleanTier7Section && s.AfreshId == grade8.AfreshId).StageId[0];
            ppcState.BossHistory.RemoveAll(h => h.StageId == cleanTier7Stage);
            ppcState.BossStageRecords =
            [
                new AscNet.Common.Database.BossSingleStageRecordState
                {
                    StageId = cleanTier7Stage,
                    Score = 210_000,
                    MaxScore = 210_000,
                    Characters = [ownedCharId],
                    MaxCharacters = [ownedCharId]
                }
            ];
            ppcState.BossClaimedRewardIds = [701, 702];
            BossModule.SetTierFromCommand(harness.Session, 8);
            AssertEqual(false, ppcState.BossHistory.Single(h => h.StageId == cleanTier7Stage).IsTainted,
                "clean pre-command PPC record archived during offline /ppc tier switch stays untainted");

            AscNet.Common.Database.Player reloadedPlayer = AscNet.Common.Database.Player.TryFromPlayerId(localPlayer.PlayerData.Id)!;
            AssertEqual(true, reloadedPlayer.SimulatedBattlefield.ArenaTierOverridden, "MongoDB BSON persists ArenaTierOverridden");
            AssertEqual(heroChal.ArenaLv, reloadedPlayer.SimulatedBattlefield.ArenaCleanLevel, "MongoDB BSON persists ArenaCleanLevel");
            AssertEqual(50, reloadedPlayer.SimulatedBattlefield.ArenaCleanContributeScore, "MongoDB BSON persists ArenaCleanContributeScore");
            AssertEqual(true, reloadedPlayer.SimulatedBattlefield.BossTierOverridden, "MongoDB BSON persists BossTierOverridden");
            AssertEqual(7, reloadedPlayer.SimulatedBattlefield.BossCleanLevelType, "MongoDB BSON persists BossCleanLevelType");

            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
            while (harness.TryReadAvailablePacket("drain before live PPC tier revert check", out _)) { }
            InvokeRegisteredRequestHandler(nameof(BossSingleRankInfoRequest), harness.Session, 77_320, new BossSingleRankInfoRequest { SectionId = 0 });
            bool sawLiveBossPush = false;
            for (int i = 0; i < 16 && !sawLiveBossPush; i++)
            {
                Packet pkt = harness.ReadPacket("read live PPC tier revert packets");
                if (pkt.Type == Packet.ContentType.Push)
                {
                    Packet.Push push = MessagePack.MessagePackSerializer.Deserialize<Packet.Push>(pkt.Content);
                    if (push.Name == nameof(NotifyFubenBossSingleData))
                    {
                        NotifyFubenBossSingleData bossPush = MessagePack.MessagePackSerializer.Deserialize<NotifyFubenBossSingleData>(push.Content);
                        AssertEqual(7, bossPush.FubenBossSingleData.LevelType, "live PPC tier revert pushes LevelType=7");
                        sawLiveBossPush = true;
                    }
                }
            }
            while (harness.TryReadAvailablePacket("drain after live PPC tier revert check", out _)) { }
            AssertEqual(true, sawLiveBossPush, "live PPC handler pushes NotifyFubenBossSingleData on tier reversion");
            AssertEqual(2, ppcState.BossClaimedRewardIds.Count, "PPC tier reversion preserves BossClaimedRewardIds to prevent duplicate weekly rewards");
            AssertEqual(activityNo, ppcState.BossNormalTaintedActivityNo, "PPC tier reversion keeps normal taint so offline stamina/attempt resets cannot farm P2P PPC");
            AssertEqual(activityNo, ppcState.BossChallengeTaintedActivityNo, "PPC tier reversion keeps intensive taint so offline PPC runs cannot farm P2P Intensive");

            // 5i. War Zone Commandant-level bracket sync (Lv 1 -> 120 unscored, stuck Challenge 10 -> 12 migration,
            //     and anti-upgrade guard keeping easier Challenge 11 scores out of harder Challenge 12 mid-week).
            var allEliteChallenges = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.fuben.arena.ChallengeAreaTable>()
                .Where(c => c.ArenaLv == eliteChal.ArenaLv)
                .OrderBy(c => c.ChallengeId)
                .ToList();
            var eliteLowChal = allEliteChallenges.Single(c => 1 >= c.MinLv && 1 <= c.MaxLv);       // Challenge 10 (Lv 1-54)
            var eliteMidChal = allEliteChallenges.Single(c => 70 >= c.MinLv && 70 <= c.MaxLv);     // Challenge 11 (Lv 55-79)

            // 5i-1: New Lv 1 account initialized into Challenge 10 levels up to 120 -> immediately moves to Challenge 12.
            localPlayer.PlayerData.Level = 1;
            ppcState.ArenaActivityNo = 0;
            ppcState.ArenaLevel = 0;
            ppcState.ArenaChallengeId = 0;
            ppcState.ArenaContributeScore = 0;
            ppcState.ArenaProtectedScore = 0;
            ppcState.ArenaCleanLevel = 0;
            ppcState.ArenaCleanContributeScore = 0;
            ppcState.ArenaCleanProtectedScore = 0;
            ppcState.ArenaTierOverridden = false;
            ppcState.ArenaTaintedActivityNo = 0;
            ppcState.ArenaJoined = false;
            ppcState.ArenaJoinActivity = 0;
            ppcState.ArenaPoint = 0;
            ppcState.ArenaAreaMaxPoints.Clear();
            ppcState.ArenaStageMaxPoints.Clear();
            ppcState.ArenaDistributeMaxPoints.Clear();
            ppcState.ArenaAreaStageBestRecords?.Clear();
            ppcState.ArenaAreaLineups?.Clear();
            (_, NotifyArenaActivity lv1Init) = ArenaModule.ReconcileLogin(harness.Session);
            AssertEqual(eliteLowChal.ChallengeId, lv1Init.ChallengeId, "Lv 1 account initializes into Lv 1-54 Elite bracket");
            localPlayer.PlayerData.Level = 120;
            while (harness.TryReadAvailablePacket("drain before OnPlayerLevelChanged", out _)) { }
            ArenaModule.OnPlayerLevelChanged(harness.Session);
            AssertEqual(eliteChal.ChallengeId, ppcState.ArenaChallengeId, "leveling up to Lv 120 immediately aligns unscored Elite bracket to Lv 80-120");
            bool sawBracketPush = false;
            for (int i = 0; i < 8 && !sawBracketPush; i++)
            {
                Packet lvPkt = harness.ReadPacket("read OnPlayerLevelChanged push");
                if (lvPkt.Type == Packet.ContentType.Push)
                {
                    Packet.Push push = MessagePack.MessagePackSerializer.Deserialize<Packet.Push>(lvPkt.Content);
                    if (push.Name == nameof(NotifyArenaActivity))
                    {
                        NotifyArenaActivity pushedAct = MessagePack.MessagePackSerializer.Deserialize<NotifyArenaActivity>(push.Content);
                        AssertEqual(eliteChal.ChallengeId, pushedAct.ChallengeId, "OnPlayerLevelChanged pushes updated ChallengeId=12");
                        sawBracketPush = true;
                    }
                }
            }
            while (harness.TryReadAvailablePacket("drain after OnPlayerLevelChanged push", out _)) { }
            AssertEqual(true, sawBracketPush, "OnPlayerLevelChanged pushes NotifyArenaActivity when bracket changes");

            // 5i-2: Existing Lv 120 account stuck in Challenge 10 with a legitimate score migrates cleanly to Challenge 12,
            //       keeps its score, publishes under bracket 12, and ranks #1 in Points Ranking.
            List<int> eliteLowAreas = ArenaModule.SelectedAreas(currentArenaActivity, localPlayer.PlayerData.Id, eliteLowChal, 0);
            ppcState.ArenaActivityNo = currentArenaActivity;
            ppcState.ArenaLevel = eliteChal.ArenaLv;
            ppcState.ArenaChallengeId = eliteLowChal.ChallengeId;
            ppcState.ArenaJoined = true;
            ppcState.ArenaJoinActivity = currentArenaActivity;
            ppcState.ArenaTierOverridden = false;
            ppcState.ArenaTaintedActivityNo = 0;
            ppcState.ArenaZoneOverrideAreaId = 0;
            ppcState.ArenaFluctuationLevel = 0;
            ppcState.ArenaAreaMaxPoints.Clear();
            ppcState.ArenaStageMaxPoints.Clear();
            ppcState.ArenaAreaLineups?.Clear();
            ppcState.ArenaAreaMaxPoints[eliteLowAreas[0]] = 27_071_027;
            ppcState.ArenaAreaMaxPoints[eliteLowAreas[1]] = 22_945_070;
            ppcState.ArenaPoint = 50_016_097;
            ppcState.ArenaLastPointTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            (_, NotifyArenaActivity migratedActivity) = ArenaModule.ReconcileLogin(harness.Session);
            AssertEqual(eliteChal.ChallengeId, migratedActivity.ChallengeId, "scored Lv 120 stuck in Challenge 10 migrates cleanly to Challenge 12");
            AssertEqual(50_016_097, ppcState.ArenaPoint, "Challenge 10 -> 12 migration preserves legitimate score");
            while (P2PBridge.TryDequeueOutboundCommandForTests(out _)) { }
            ArenaModule.PublishCurrentScoreIfEligible(harness.Session);
            AssertEqual(true, P2PBridge.TryDequeueOutboundCommandForTests(out string migratedPubCmd)
                && migratedPubCmd.Contains("\"board\":\"warzone\"", StringComparison.Ordinal)
                && migratedPubCmd.Contains($"\"bracket\":{eliteChal.ChallengeId}", StringComparison.Ordinal),
                "migrated Lv 120 War Zone score republishes into bracket 12");
            while (harness.TryReadAvailablePacket("drain before migrated WZ rank", out _)) { }
            InvokeRegisteredRequestHandler(nameof(ArenaChallengeGetRankRequest), harness.Session, 77_330,
                new ArenaChallengeGetRankRequest { ChallengeId = eliteChal.ChallengeId });
            ArenaChallengeGetRankResponse migratedRankResp = ReadResponsePayload<ArenaChallengeGetRankResponse>(
                harness, 77_330, nameof(ArenaChallengeGetRankResponse), "migrated WZ Points Ranking", maxPacketsToRead: 8);
            AssertEqual(1, migratedRankResp.Ranking, "migrated Lv 120 player ranks #1 in Challenge 12 Points Ranking");
            AssertEqual(true, migratedRankResp.Rank.RankPlayer.Any(p => p.PlayerId == localPlayer.PlayerData.Id && p.Score == 50_016_097),
                "migrated Lv 120 player appears in Challenge 12 RankPlayer list");

            // 5i-3: Mid-week level-up from easier Lv 55-79 bracket (Challenge 11) with an existing score stays in Challenge 11
            //       for the rest of the cycle instead of carrying an easier-bracket score into Challenge 12.
            localPlayer.PlayerData.Level = 80;
            ppcState.ArenaLevel = eliteChal.ArenaLv;
            ppcState.ArenaChallengeId = eliteMidChal.ChallengeId;
            ppcState.ArenaJoined = true;
            ppcState.ArenaJoinActivity = currentArenaActivity;
            ppcState.ArenaPoint = 20_000_000;
            ppcState.ArenaAreaMaxPoints.Clear();
            ppcState.ArenaAreaMaxPoints[eliteLowAreas[0]] = 20_000_000;
            (_, NotifyArenaActivity keptMidActivity) = ArenaModule.ReconcileLogin(harness.Session);
            AssertEqual(eliteMidChal.ChallengeId, keptMidActivity.ChallengeId,
                "scored mid-week level-up from easier Challenge 11 stays in Challenge 11 until rollover");
            localPlayer.PlayerData.Level = 120;

            // 5j. Zero-point taint cleanup after offline /warzone reset + non-zero offline taint preservation
            //     + offline /warzone tier elite -> /warzone reset cannot strip Hero clean tier.
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "0");
            ppcState.ArenaLevel = eliteChal.ArenaLv;
            ppcState.ArenaChallengeId = eliteLowChal.ChallengeId;
            ppcState.ArenaContributeScore = 0;
            ppcState.ArenaTierOverridden = false;
            ppcState.ArenaTaintedActivityNo = 0;
            try { ArenaModule.ResetFromCommand(harness.Session); } catch (CommandMessageCallbackException) { }
            AssertEqual(eliteChal.ChallengeId, ppcState.ArenaChallengeId, "offline /warzone reset aligns Elite bracket to Lv 120");
            AssertEqual(0, ppcState.ArenaPoint, "offline /warzone reset clears score to 0");
            AssertEqual(currentArenaActivity, ppcState.ArenaTaintedActivityNo, "offline /warzone reset taints while offline");

            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
            (_, NotifyArenaActivity cleanAfterReset) = ArenaModule.ReconcileLogin(harness.Session);
            AssertEqual(eliteChal.ChallengeId, cleanAfterReset.ChallengeId, "returning to P2P after 0-point /warzone reset keeps clean Challenge 12");
            AssertEqual(0, ppcState.ArenaTaintedActivityNo, "returning to P2P with 0 points on clean Elite clears cycle taint");
            ppcState.ArenaJoined = true;
            ppcState.ArenaJoinActivity = currentArenaActivity;
            ppcState.ArenaAreaMaxPoints.Clear();
            ppcState.ArenaAreaMaxPoints[eliteLowAreas[0]] = 30_091_947;
            ppcState.ArenaAreaMaxPoints[eliteLowAreas[1]] = 21_911_763;
            ppcState.ArenaPoint = 52_003_710;
            while (P2PBridge.TryDequeueOutboundCommandForTests(out _)) { }
            ArenaModule.PublishCurrentScoreIfEligible(harness.Session);
            AssertEqual(true, P2PBridge.TryDequeueOutboundCommandForTests(out string cleanPostResetPub)
                && cleanPostResetPub.Contains("\"board\":\"warzone\"", StringComparison.Ordinal)
                && cleanPostResetPub.Contains($"\"bracket\":{eliteChal.ChallengeId}", StringComparison.Ordinal)
                && cleanPostResetPub.Contains("52003710", StringComparison.Ordinal),
                "clean P2P score earned after 0-point reset publishes to bracket 12");
            while (harness.TryReadAvailablePacket("drain before clean post-reset rank", out _)) { }
            InvokeRegisteredRequestHandler(nameof(ArenaChallengeGetRankRequest), harness.Session, 77_331,
                new ArenaChallengeGetRankRequest { ChallengeId = eliteChal.ChallengeId });
            ArenaChallengeGetRankResponse cleanPostResetRank = ReadResponsePayload<ArenaChallengeGetRankResponse>(
                harness, 77_331, nameof(ArenaChallengeGetRankResponse), "clean post-reset WZ Points Ranking", maxPacketsToRead: 8);
            AssertEqual(1, cleanPostResetRank.Ranking, "clean P2P score after 0-point reset ranks #1 instead of 0 No. Ranking");

            // Non-zero offline tainted score MUST remain suppressed on P2P.
            ppcState.ArenaTaintedActivityNo = currentArenaActivity;
            (_, _) = ArenaModule.ReconcileLogin(harness.Session);
            AssertEqual(currentArenaActivity, ppcState.ArenaTaintedActivityNo, "non-zero tainted score keeps cycle taint on P2P");
            while (P2PBridge.TryDequeueOutboundCommandForTests(out _)) { }
            ArenaModule.PublishCurrentScoreIfEligible(harness.Session);
            AssertEqual(false, P2PBridge.TryDequeueOutboundCommandForTests(out _), "non-zero tainted score is never published on P2P");
            while (harness.TryReadAvailablePacket("drain before tainted rank check", out _)) { }
            InvokeRegisteredRequestHandler(nameof(ArenaChallengeGetRankRequest), harness.Session, 77_332,
                new ArenaChallengeGetRankRequest { ChallengeId = eliteChal.ChallengeId });
            ArenaChallengeGetRankResponse taintedRankResp = ReadResponsePayload<ArenaChallengeGetRankResponse>(
                harness, 77_332, nameof(ArenaChallengeGetRankResponse), "non-zero tainted WZ Points Ranking", maxPacketsToRead: 8);
            AssertEqual(0, taintedRankResp.Ranking, "non-zero tainted score remains suppressed in Points Ranking");

            // Offline Hero -> /warzone tier elite -> /warzone reset cannot erase Hero clean tier on P2P return.
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "0");
            ppcState.ArenaLevel = heroChal.ArenaLv;
            ppcState.ArenaChallengeId = heroChal.ChallengeId;
            ppcState.ArenaContributeScore = 50;
            ppcState.ArenaProtectedScore = 1;
            ppcState.ArenaTierOverridden = false;
            ppcState.ArenaTaintedActivityNo = 0;
            ArenaModule.SetTierFromCommand(harness.Session, "Elite");
            try { ArenaModule.ResetFromCommand(harness.Session); } catch (CommandMessageCallbackException) { }
            AssertEqual(true, ppcState.ArenaTierOverridden, "offline /warzone reset after tier override preserves ArenaTierOverridden");
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
            (_, NotifyArenaActivity restoredHeroAfterReset) = ArenaModule.ReconcileLogin(harness.Session);
            AssertEqual(heroChal.ArenaLv, restoredHeroAfterReset.ArenaLevel, "Hero player cannot smurf Elite via offline tier+reset");
            AssertEqual(50, ppcState.ArenaContributeScore, "Hero ContributeScore restored after offline tier+reset");
            AssertEqual(0, ppcState.ArenaTaintedActivityNo, "restored Hero starts clean with 0 taint");

            // 5k. Security & client-contract regression suite (review findings):
            // 5k-1: Mid-fight level-up (Challenge 11 Lv 79 -> Lv 120) cannot smuggle easier Challenge 11 fight onto Challenge 12.
            localPlayer.PlayerData.Level = 79;
            ppcState.ArenaLevel = eliteChal.ArenaLv;
            ppcState.ArenaChallengeId = eliteMidChal.ChallengeId;
            ppcState.ArenaContributeScore = 0;
            ppcState.ArenaProtectedScore = 0;
            ppcState.ArenaCleanLevel = eliteChal.ArenaLv;
            ppcState.ArenaCleanContributeScore = 0;
            ppcState.ArenaCleanProtectedScore = 0;
            ppcState.ArenaTierOverridden = false;
            ppcState.ArenaTaintedActivityNo = 0;
            ppcState.ArenaJoined = true;
            ppcState.ArenaJoinActivity = currentArenaActivity;
            ppcState.ArenaPoint = 0;
            ppcState.ArenaAreaMaxPoints.Clear();
            ppcState.ArenaStageMaxPoints.Clear();
            ppcState.ArenaDistributeMaxPoints.Clear();
            ppcState.ArenaAreaStageBestRecords?.Clear();
            ppcState.ArenaAreaLineups?.Clear();
            int midFightAreaId = eliteLowAreas[0];
            var midFightAreaStage = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.fuben.arena.AreaStageTable>().Single(a => a.Id == midFightAreaId);
            uint midFightStageId = checked((uint)midFightAreaStage.StageId[0]);
            PreFightRequest midFightReq = new()
            {
                PreFightData = new PreFightRequest.PreFightRequestPreFightData
                {
                    ChallengeCount = 1, StageId = midFightStageId, SelectAreaId = midFightAreaId,
                    ArenaSelectIndex = 0, CardIds = [harness.Session.character.Characters[0].Id, 0u, 0u], RobotIds = []
                }
            };
            PreFightResponse midFightRsp = new() { FightData = new() };
            AssertEqual(true, ArenaModule.ApplyPreFight(harness.Session, midFightReq.PreFightData, midFightRsp, out int hydratedChal, out int hydratedAct),
                "Challenge 11 PreFight hydrates successfully");
            AssertEqual(eliteMidChal.ChallengeId, hydratedChal, "hydrated PreFight records Challenge 11");
            harness.Session.fight = new Fight(midFightReq, 1, arenaChallengeId: hydratedChal, arenaActivityNo: hydratedAct);
            localPlayer.PlayerData.Level = 120;
            ArenaModule.OnPlayerLevelChanged(harness.Session);
            AssertEqual(eliteMidChal.ChallengeId, ppcState.ArenaChallengeId, "OnPlayerLevelChanged defers bracket upgrade while Arena fight is active");
            // Even if ChallengeId were forced to 12 while the Challenge 11 Fight is active, RecordFightResult rejects mismatched bracket.
            ppcState.ArenaChallengeId = eliteChal.ChallengeId;
            ArenaResult? smuggledRes = ArenaModule.RecordFightResult(harness.Session, new FightSettleResult
            {
                StageId = midFightStageId, IsWin = true, StartFrame = 0, SettleFrame = 200,
                TotalDamage = 5_000_000, DeathTotalEnemy = 10, StringToIntRecord = new Dictionary<string, int> { ["NpcGroup"] = 5 }
            });
            AssertEqual(true, smuggledRes is null, "RecordFightResult rejects settlement when hydrated Fight ChallengeId mismatches current ChallengeId");
            AssertEqual(0, ppcState.ArenaPoint, "rejected mismatched fight records 0 points");
            harness.Session.fight = null;

            // 5k-2: Downward /level command is blocked while P2P is active, and scored downward migration (Challenge 12 -> 11) is rejected.
            bool downwardLevelBlocked = false;
            try { new AscNet.GameServer.Commands.LevelCommand(harness.Session, ["70"]).Execute(); }
            catch (CommandMessageCallbackException) { downwardLevelBlocked = true; }
            AssertEqual(true, downwardLevelBlocked, "lowering Commandant level is blocked while P2P is active");
            ppcState.ArenaChallengeId = eliteChal.ChallengeId;
            ppcState.ArenaAreaMaxPoints[midFightAreaId] = 15_000_000;
            ppcState.ArenaPoint = 15_000_000;
            localPlayer.PlayerData.Level = 70;
            (_, NotifyArenaActivity noDownwardMig) = ArenaModule.ReconcileLogin(harness.Session);
            AssertEqual(eliteChal.ChallengeId, noDownwardMig.ChallengeId, "scored Challenge 12 player does not migrate downward into Challenge 11");
            localPlayer.PlayerData.Level = 120;

            // 5k-3: Offline Hero -> /level 50 -> P2P on -> /level 120 cannot smurf down to clean Elite,
            //       and offline Hero -> /level 50 -> /warzone reset still preserves Hero clean snapshot.
            ppcState.ArenaLevel = heroChal.ArenaLv;
            ppcState.ArenaChallengeId = heroChal.ChallengeId;
            ppcState.ArenaContributeScore = 60;
            ppcState.ArenaProtectedScore = 1;
            ppcState.ArenaCleanLevel = heroChal.ArenaLv;
            ppcState.ArenaCleanContributeScore = 60;
            ppcState.ArenaCleanProtectedScore = 1;
            ppcState.ArenaTierOverridden = false;
            ppcState.ArenaTaintedActivityNo = 0;
            ppcState.ArenaPoint = 0;
            ppcState.ArenaAreaMaxPoints.Clear();
            localPlayer.PlayerData.Level = 50;
            (_, NotifyArenaActivity forcedLow) = ArenaModule.ReconcileLogin(harness.Session);
            AssertEqual(eliteChal.ArenaLv, forcedLow.ArenaLevel, "Lv 50 Hero safely falls back to Lv 50 Elite without crashing");
            localPlayer.PlayerData.Level = 120;
            ArenaModule.OnPlayerLevelChanged(harness.Session);
            AssertEqual(heroChal.ArenaLv, ppcState.ArenaLevel, "raising level back to Lv 120 restores earned Hero instead of smurfing Elite");
            AssertEqual(60, ppcState.ArenaContributeScore, "restored Hero preserves earned ContributeScore");

            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "0");
            localPlayer.PlayerData.Level = 50;
            try { ArenaModule.ResetFromCommand(harness.Session); } catch (CommandMessageCallbackException) { }
            AssertEqual(heroChal.ArenaLv, ppcState.ArenaCleanLevel, "offline /warzone reset at temporary Lv 50 still snapshots clean Hero");
            localPlayer.PlayerData.Level = 120;
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
            (_, NotifyArenaActivity restoredFromLowReset) = ArenaModule.ReconcileLogin(harness.Session);
            AssertEqual(heroChal.ArenaLv, restoredFromLowReset.ArenaLevel, "returning to P2P at Lv 120 restores Hero after offline Lv 50 reset");
            AssertEqual(false, ppcState.ArenaCleanTierSuspended, "restoring Hero clears ArenaCleanTierSuspended");

            // Offline Hero -> /warzone reset -> /level 50 -> P2P login at Lv 50 -> /level 120 still restores Hero (never smurfs Elite).
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "0");
            ppcState.ArenaLevel = heroChal.ArenaLv;
            ppcState.ArenaChallengeId = heroChal.ChallengeId;
            ppcState.ArenaContributeScore = 50;
            ppcState.ArenaProtectedScore = 1;
            ppcState.ArenaTierOverridden = false;
            ppcState.ArenaCleanTierSuspended = false;
            try { ArenaModule.ResetFromCommand(harness.Session); } catch (CommandMessageCallbackException) { }
            localPlayer.PlayerData.Level = 50;
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
            (_, NotifyArenaActivity suspendedAtLv50) = ArenaModule.ReconcileLogin(harness.Session);
            AssertEqual(eliteChal.ArenaLv, suspendedAtLv50.ArenaLevel, "P2P login at Lv 50 after offline Hero reset safely runs Lv 50 Elite");
            AssertEqual(true, ppcState.ArenaCleanTierSuspended, "P2P login at Lv 50 marks suspended clean Hero tier");
            AssertEqual(heroChal.ArenaLv, ppcState.ArenaCleanLevel, "P2P login at Lv 50 preserves suspended Hero clean snapshot");
            localPlayer.PlayerData.Level = 120;
            ArenaModule.OnPlayerLevelChanged(harness.Session);
            AssertEqual(heroChal.ArenaLv, ppcState.ArenaLevel, "leveling back to Lv 120 restores suspended Hero after offline reset+level-down");
            AssertEqual(50, ppcState.ArenaContributeScore, "restored suspended Hero keeps earned ContributeScore");
            AssertEqual(false, ppcState.ArenaCleanTierSuspended, "ArenaCleanTierSuspended clears once Hero is restored");

            // Pre-patch legitimately demoted Hero (stale ArenaCleanLevel=Legend, ArenaCleanTierSuspended=false) must NOT free-promote or lose score.
            ppcState.ArenaActivityNo = currentArenaActivity;
            ppcState.ArenaLevel = heroChal.ArenaLv;
            ppcState.ArenaChallengeId = heroChal.ChallengeId;
            ppcState.ArenaContributeScore = 40;
            ppcState.ArenaCleanLevel = legendChal.ArenaLv;
            ppcState.ArenaCleanContributeScore = ArenaModule.MinimumReachableContributeScore(legendChal.ArenaLv);
            ppcState.ArenaCleanTierSuspended = false;
            ppcState.ArenaTierOverridden = false;
            ppcState.ArenaTaintedActivityNo = 0;
            ppcState.ArenaJoined = true;
            ppcState.ArenaJoinActivity = currentArenaActivity;
            ppcState.ArenaAreaMaxPoints.Clear();
            ppcState.ArenaAreaMaxPoints[midFightAreaId] = 10_000_000;
            ppcState.ArenaPoint = 10_000_000;
            (_, NotifyArenaActivity prePatchDemotedAct) = ArenaModule.ReconcileLogin(harness.Session);
            AssertEqual(heroChal.ArenaLv, prePatchDemotedAct.ArenaLevel, "pre-patch legitimately demoted Hero is not free-promoted by stale ArenaCleanLevel");
            AssertEqual(10_000_000, ppcState.ArenaPoint, "pre-patch legitimately demoted Hero keeps its active cycle score");

            // 5k-4: Mid-cycle bracket migration and tier restoration do NOT reset claimed War Zone tasks and carry over positional claims.
            ppcState.ArenaLevel = eliteChal.ArenaLv;
            ppcState.ArenaChallengeId = eliteLowChal.ChallengeId;
            ppcState.ArenaContributeScore = 0;
            ppcState.ArenaProtectedScore = 0;
            ppcState.ArenaCleanLevel = eliteChal.ArenaLv;
            ppcState.ArenaCleanContributeScore = 0;
            ppcState.ArenaCleanProtectedScore = 0;
            ppcState.ArenaTierOverridden = false;
            ppcState.ArenaPoint = 0;
            ppcState.ArenaAreaMaxPoints.Clear();
            ppcState.ArenaStageMaxPoints.Clear();
            ppcState.ArenaDistributeMaxPoints.Clear();
            ppcState.ArenaAreaStageBestRecords?.Clear();
            ppcState.ArenaAreaLineups?.Clear();
            localPlayer.MissionProgress ??= new AscNet.Common.Database.MissionProgressState();
            int sharedTaskId = eliteLowChal.TaskId[2]; // 3865
            int oldTierTaskId = eliteLowChal.TaskId[4]; // 3868
            int newTierTaskId = eliteChal.TaskId[4]; // 3904
            localPlayer.MissionProgress.ClaimedTaskIds.Add(sharedTaskId);
            localPlayer.MissionProgress.ClaimedTaskIds.Add(oldTierTaskId);
            localPlayer.MissionProgress.ClaimedTaskIds.Remove(newTierTaskId);
            (_, NotifyArenaActivity migratedTasksAct) = ArenaModule.ReconcileLogin(harness.Session);
            AssertEqual(eliteChal.ChallengeId, migratedTasksAct.ChallengeId, "Elite Challenge 10 aligns to Challenge 12 for Lv 120");
            AssertEqual(true, localPlayer.MissionProgress.ClaimedTaskIds.Contains(sharedTaskId), "mid-cycle bracket alignment preserves claimed shared War Zone task");
            AssertEqual(true, localPlayer.MissionProgress.ClaimedTaskIds.Contains(newTierTaskId), "mid-cycle bracket alignment carries over claimed positional score task to prevent double-claim");

            // 5k-5: Ignore==1 ChallengeArea rows (Backup Ch 2/3, Recon Ch 6, Vanguard Ch 9) are never entered by SyncChallengeBracketForPlayerLevel.
            var allTableChallenges = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.fuben.arena.ChallengeAreaTable>();
            var backupLow = allTableChallenges.Single(c => c.ArenaLv == 1 && 1 >= c.MinLv && 1 <= c.MaxLv);     // Ch 1 (Ignore=0)
            var vanguardLow = allTableChallenges.Single(c => c.ArenaLv == 3 && 1 >= c.MinLv && 1 <= c.MaxLv);   // Ch 7 (Ignore=0)
            ppcState.ArenaLevel = vanguardLow.ArenaLv;
            ppcState.ArenaChallengeId = vanguardLow.ChallengeId;
            ppcState.ArenaCleanLevel = vanguardLow.ArenaLv;
            ppcState.ArenaPoint = 0;
            ppcState.ArenaAreaMaxPoints.Clear();
            localPlayer.PlayerData.Level = 120;
            (_, NotifyArenaActivity noIgnoreUnscored) = ArenaModule.ReconcileLogin(harness.Session);
            AssertEqual(eliteChal.ChallengeId, noIgnoreUnscored.ChallengeId, "unscored Vanguard Lv 1-54 leveling to Lv 120 aligns to non-ignored Elite Ch 12 instead of Ignore=1 Ch 9");

            ppcState.ArenaLevel = backupLow.ArenaLv;
            ppcState.ArenaChallengeId = backupLow.ChallengeId;
            ppcState.ArenaCleanLevel = backupLow.ArenaLv;
            ppcState.ArenaJoined = true;
            ppcState.ArenaJoinActivity = currentArenaActivity;
            ppcState.ArenaAreaMaxPoints[midFightAreaId] = 1_000_000;
            ppcState.ArenaPoint = 1_000_000;
            localPlayer.PlayerData.Level = 55;
            (_, NotifyArenaActivity noIgnoreScored) = ArenaModule.ReconcileLogin(harness.Session);
            AssertEqual(backupLow.ChallengeId, noIgnoreScored.ChallengeId, "scored Backup Lv 1-54 leveling to Lv 55 never migrates into Ignore=1 Ch 2");
            localPlayer.PlayerData.Level = 120;

            // 5l. Pain Cage upward level-bracket sync (Basic 5 -> Advanced 7 on Lv 1->120) must NOT taint clean P2P cycles,
            //     must update immediately via BossModule.OnPlayerLevelChanged, and must still taint unearned/downgraded tiers.
            // 5l-1: Unscored Lv 1 Basic (5) -> Lv 120 via BossModule.OnPlayerLevelChanged moves to Advanced (7) with 0 taint.
            localPlayer.PlayerData.Level = 1;
            ppcState.BossActivityNo = 0;
            ppcState.BossOldLevelType = 0;
            ppcState.BossCleanOldLevelType = 0;
            ppcState.BossCleanLevelType = 0;
            ppcState.BossCleanActivityNo = 0;
            ppcState.BossCleanMaxScore = 0;
            ppcState.BossLevelType = 0;
            ppcState.BossMaxScore = 0;
            ppcState.BossTotalScore = 0;
            ppcState.BossCurrentTotalScore = 0;
            ppcState.BossTierOverridden = false;
            ppcState.BossNormalTaintedActivityNo = 0;
            ppcState.BossChallengeTaintedActivityNo = 0;
            ppcState.BossListOptions = new();
            ppcState.BossList = [];
            ppcState.BossStageRecords.Clear();
            ppcState.BossResetStageIds.Clear();
            ppcState.BossCharacterPoints.Clear();
            ppcState.BossChallengeHistory.Clear();
            ppcState.BossClaimedRewardIds.Clear();
            ppcState.BossChallengeCount = 0;
            ppcState.BossAutoFightCount = 0;
            // OnPlayerLevelChanged must be a safe no-op when BossActivityNo == 0 (pre-login / synthetic sessions).
            BossModule.OnPlayerLevelChanged(harness.Session);
            AssertEqual(0, ppcState.BossActivityNo, "BossModule.OnPlayerLevelChanged no-ops when BossActivityNo == 0");

            NotifyFubenBossSingleData lv1BossInit = (NotifyFubenBossSingleData)buildBossLogin.Invoke(null, [localPlayer, (long?)null])!;
            AssertEqual(5, lv1BossInit.FubenBossSingleData.LevelType, "Lv 1 account initializes into Basic PPC (5)");
            localPlayer.PlayerData.Level = 120;
            while (harness.TryReadAvailablePacket("drain before BossModule.OnPlayerLevelChanged", out _)) { }
            BossModule.OnPlayerLevelChanged(harness.Session);
            AssertEqual(7, ppcState.BossLevelType, "leveling up to Lv 120 immediately aligns Basic PPC (5) to Advanced PPC (7)");
            AssertEqual(0, ppcState.BossNormalTaintedActivityNo, "unscored upward PPC level-bracket sync does NOT taint Normal PPC");
            AssertEqual(0, ppcState.BossChallengeTaintedActivityNo, "unscored upward PPC level-bracket sync does NOT taint Intensive PPC");
            bool sawBossLevelPush = false;
            for (int i = 0; i < 12 && !sawBossLevelPush; i++)
            {
                Packet bossLvPkt = harness.ReadPacket("read BossModule.OnPlayerLevelChanged push");
                if (bossLvPkt.Type == Packet.ContentType.Push)
                {
                    Packet.Push push = MessagePack.MessagePackSerializer.Deserialize<Packet.Push>(bossLvPkt.Content);
                    if (push.Name == nameof(NotifyFubenBossSingleData))
                    {
                        NotifyFubenBossSingleData pushedBoss = MessagePack.MessagePackSerializer.Deserialize<NotifyFubenBossSingleData>(push.Content);
                        AssertEqual(7, pushedBoss.FubenBossSingleData.LevelType, "BossModule.OnPlayerLevelChanged pushes LevelType=7");
                        sawBossLevelPush = true;
                    }
                }
            }
            while (harness.TryReadAvailablePacket("drain after BossModule.OnPlayerLevelChanged push", out _)) { }
            AssertEqual(true, sawBossLevelPush, "BossModule.OnPlayerLevelChanged pushes NotifyFubenBossSingleData on bracket change");

            // 5l-2: Cleanly scored Basic (5) player leveling up to Lv 120 clears Basic records, carries over claimed score-reward slots,
            //       moves to Advanced (7) untainted, publishes new Advanced score to P2P, and ranks #1 in BossSingleGetRankRequest.
            localPlayer.PlayerData.Level = 1;
            ppcState.BossActivityNo = 0;
            ppcState.BossOldLevelType = 0;
            ppcState.BossCleanOldLevelType = 0;
            ppcState.BossLevelType = 0;
            ppcState.BossTierOverridden = false;
            ppcState.BossNormalTaintedActivityNo = 0;
            ppcState.BossChallengeTaintedActivityNo = 0;
            ppcState.BossListOptions = new();
            ppcState.BossList = [];
            ppcState.BossStageRecords.Clear();
            ppcState.BossClaimedRewardIds.Clear();
            _ = buildBossLogin.Invoke(null, [localPlayer, (long?)null]);
            var allBossScoreRewards = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.fuben.bosssingle.BossSingleScoreRewardTable>()
                .OrderBy(r => r.Score).ThenBy(r => r.Id).ToList();
            var grade5RewardGroup = grades.Single(g => g.LevelType == 5).RewardGroupId;
            var grade7RewardGroup = grades.Single(g => g.LevelType == 7).RewardGroupId;
            int basicFirstRewardId = allBossScoreRewards.First(r => r.LevelType == 5 && r.RewardGroupId == grade5RewardGroup).Id;
            int advFirstRewardId = allBossScoreRewards.First(r => r.LevelType == 7 && r.RewardGroupId == grade7RewardGroup).Id;
            ppcState.BossClaimedRewardIds.Add(basicFirstRewardId);
            int basicSectionId = ppcState.BossList[0];
            int basicStageId = allBossSections.First(s => s.SectionId == basicSectionId && s.AfreshId == grade8.AfreshId).StageId[0];
            ppcState.BossStageRecords.Add(new AscNet.Common.Database.BossSingleStageRecordState
            {
                StageId = basicStageId,
                Score = 382_460,
                MaxScore = 382_460,
                Characters = [ownedCharId],
                MaxCharacters = [ownedCharId]
            });
            ppcState.BossTotalScore = 382_460;
            ppcState.BossCurrentTotalScore = 382_460;
            localPlayer.PlayerData.Level = 120;
            BossModule.OnPlayerLevelChanged(harness.Session);
            AssertEqual(7, ppcState.BossLevelType, "scored Basic (5) leveling to Lv 120 moves to Advanced (7)");
            AssertEqual(0, ppcState.BossTotalScore, "Basic (5) scores are cleared when moving to Advanced (7)");
            AssertEqual(0, ppcState.BossNormalTaintedActivityNo, "clean Basic (5) -> Advanced (7) upward migration stays untainted");
            AssertEqual(0, ppcState.BossChallengeTaintedActivityNo, "clean Basic (5) -> Advanced (7) upward migration keeps Intensive untainted");
            AssertEqual(true, ppcState.BossClaimedRewardIds.Contains(advFirstRewardId),
                "Basic (5) -> Advanced (7) migration carries over claimed score-reward slot to prevent duplicate weekly Skull farming");

            int advSectionId = ppcState.BossList[0];
            int advStageId = allBossSections.First(s => s.SectionId == advSectionId && s.AfreshId == grade8.AfreshId).StageId[0];
            ppcState.BossStageRecords.Add(new AscNet.Common.Database.BossSingleStageRecordState
            {
                StageId = advStageId,
                Score = 383_020,
                MaxScore = 383_020,
                Characters = [ownedCharId],
                MaxCharacters = [ownedCharId]
            });
            ppcState.BossTotalScore = 383_020;
            ppcState.BossCurrentTotalScore = 383_020;
            ppcState.BossLastScoreTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            while (P2PBridge.TryDequeueOutboundCommandForTests(out _)) { }
            BossModule.PublishCurrentScoresIfEligible(harness.Session);
            bool publishedAdvTotal = false;
            bool publishedAdvSection = false;
            while (P2PBridge.TryDequeueOutboundCommandForTests(out string advPubCmd))
            {
                if (advPubCmd.Contains($"\"board\":\"ppc:{activityNo}\"", StringComparison.Ordinal)
                    && advPubCmd.Contains("\"bracket\":7", StringComparison.Ordinal)
                    && advPubCmd.Contains("\"score\":383020", StringComparison.Ordinal))
                {
                    if (advPubCmd.Contains("\"sub_key\":0", StringComparison.Ordinal))
                        publishedAdvTotal = true;
                    if (advPubCmd.Contains($"\"sub_key\":{advSectionId}", StringComparison.Ordinal))
                        publishedAdvSection = true;
                }
            }
            AssertEqual(true, publishedAdvTotal && publishedAdvSection,
                "post-migration Advanced PPC score publishes both total and section boards to P2P");
            while (harness.TryReadAvailablePacket("drain before Advanced PPC rank check", out _)) { }
            InvokeRegisteredRequestHandler(nameof(BossSingleGetRankRequest), harness.Session, 77_340,
                new BossSingleGetRankRequest { Level = 7, SectionId = advSectionId });
            BossSingleGetRankResponse advRankResp = ReadResponsePayload<BossSingleGetRankResponse>(
                harness, 77_340, nameof(BossSingleGetRankResponse), "post-migration Advanced PPC rank", maxPacketsToRead: 8);
            AssertEqual(1, advRankResp.RankNum, "post-migration Advanced PPC player ranks #1 instead of N/A");
            AssertEqual(383_020, advRankResp.Score, "post-migration Advanced PPC response includes player score");

            // 5l-3: Previously offline-tainted Basic (5) player leveling up to Lv 120 preserves pre-existing taint.
            localPlayer.PlayerData.Level = 1;
            ppcState.BossActivityNo = 0;
            ppcState.BossOldLevelType = 0;
            ppcState.BossCleanOldLevelType = 0;
            ppcState.BossLevelType = 0;
            ppcState.BossTierOverridden = false;
            ppcState.BossListOptions = new();
            ppcState.BossList = [];
            ppcState.BossStageRecords.Clear();
            _ = buildBossLogin.Invoke(null, [localPlayer, (long?)null]);
            ppcState.BossNormalTaintedActivityNo = activityNo;
            localPlayer.PlayerData.Level = 120;
            BossModule.OnPlayerLevelChanged(harness.Session);
            AssertEqual(7, ppcState.BossLevelType, "tainted Basic (5) leveling to Lv 120 moves to Advanced (7)");
            AssertEqual(activityNo, ppcState.BossNormalTaintedActivityNo, "upward PPC bracket sync preserves pre-existing offline taint");

            // 5l-4: Retroactive unearned Ultimate (8), legacy AfreshId=0 rows (LevelType=1/2), veteran offline level-down smurfing
            //       (BossOldLevelType=7 -> Basic 5 -> Lv 120), and downward Lv 120 -> Lv 50 reversion all still taint on P2P.
            ppcState.BossActivityNo = activityNo;
            ppcState.BossOldLevelType = 7;
            ppcState.BossCleanOldLevelType = 0;
            ppcState.BossMaxScore = 0;
            ppcState.BossLevelType = 8;
            ppcState.BossTierOverridden = false;
            ppcState.BossNormalTaintedActivityNo = 0;
            ppcState.BossChallengeTaintedActivityNo = 0;
            ppcState.BossListOptions[8] = bossSectionRows.Select(s => s.SectionId).ToList();
            _ = buildBossLogin.Invoke(null, [localPlayer, (long?)null]);
            AssertEqual(7, ppcState.BossLevelType, "unearned retroactive Ultimate (8) reverts to Advanced (7)");
            AssertEqual(activityNo, ppcState.BossNormalTaintedActivityNo, "unearned retroactive Ultimate (8) reversion still taints Normal PPC");
            AssertEqual(activityNo, ppcState.BossChallengeTaintedActivityNo, "unearned retroactive Ultimate (8) reversion still taints Intensive PPC");

            // Legacy AfreshId=0 LevelType=1 (MaxPlayerLevel=54) at Lv 120 must NOT bypass taint via upward sync.
            ppcState.BossActivityNo = activityNo;
            ppcState.BossOldLevelType = 1;
            ppcState.BossCleanOldLevelType = 0;
            ppcState.BossLevelType = 1;
            ppcState.BossTierOverridden = false;
            ppcState.BossNormalTaintedActivityNo = 0;
            ppcState.BossChallengeTaintedActivityNo = 0;
            _ = buildBossLogin.Invoke(null, [localPlayer, (long?)null]);
            AssertEqual(7, ppcState.BossLevelType, "legacy AfreshId=0 LevelType=1 reverts to Advanced (7)");
            AssertEqual(activityNo, ppcState.BossNormalTaintedActivityNo, "legacy AfreshId=0 LevelType=1 reversion still taints Normal PPC");

            // Veteran account (BossOldLevelType=7) that dropped to Lv 54 before rollover to enter Basic (5) and then levels back to 120 MUST taint.
            ppcState.BossActivityNo = activityNo;
            ppcState.BossOldLevelType = 7;
            ppcState.BossCleanOldLevelType = 0;
            ppcState.BossLevelType = 5;
            ppcState.BossTierOverridden = false;
            ppcState.BossNormalTaintedActivityNo = 0;
            ppcState.BossChallengeTaintedActivityNo = 0;
            localPlayer.PlayerData.Level = 120;
            _ = buildBossLogin.Invoke(null, [localPlayer, (long?)null]);
            AssertEqual(7, ppcState.BossLevelType, "veteran BossOldLevelType=7 smurfing Basic (5) reverts to Advanced (7)");
            AssertEqual(activityNo, ppcState.BossNormalTaintedActivityNo, "veteran offline level-down smurfing Basic (5) -> Advanced (7) still taints Normal PPC");

            ppcState.BossLevelType = 7;
            ppcState.BossTierOverridden = false;
            ppcState.BossNormalTaintedActivityNo = 0;
            ppcState.BossChallengeTaintedActivityNo = 0;
            localPlayer.PlayerData.Level = 50;
            _ = buildBossLogin.Invoke(null, [localPlayer, (long?)null]);
            AssertEqual(5, ppcState.BossLevelType, "downward Lv 120 -> Lv 50 in Advanced (7) reverts to Basic (5)");
            AssertEqual(activityNo, ppcState.BossNormalTaintedActivityNo, "downward PPC level reversion still taints Normal PPC");
            localPlayer.PlayerData.Level = 120;

            // 5l-5: Offline Intensive overrides are cleared when BossTierOverridden reverts on P2P return,
            //       offline tier-hop (/ppc tier 8 -> claim -> /ppc tier 7) still carries over claimed rewards,
            //       and PublishCurrentScoresIfEligible clears PendingBossSingleScore even at score 0 and defers during active fights.
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "0");
            ppcState.BossActivityNo = activityNo;
            ppcState.BossOldLevelType = 7;
            ppcState.BossMaxScore = 0;
            ppcState.BossLevelType = 7;
            ppcState.BossTierOverridden = false;
            ppcState.BossListOptions = new();
            ppcState.BossClaimedRewardIds.Clear();
            _ = buildBossLogin.Invoke(null, [localPlayer, (long?)null]);
            BossModule.SetTierFromCommand(harness.Session, 8);
            while (harness.TryReadAvailablePacket("drain after offline /ppc tier 8", out _)) { }
            int ultFirstRewardId = allBossScoreRewards.First(r => r.LevelType == 8 && r.RewardGroupId == grade8.RewardGroupId).Id;
            ppcState.BossClaimedRewardIds.Add(ultFirstRewardId);
            // Hop back to Advanced (7) offline before returning to P2P so BossLevelType == 7 and BossTotalScore == 0.
            BossModule.SetTierFromCommand(harness.Session, 7);
            while (harness.TryReadAvailablePacket("drain after offline /ppc tier 7 hop", out _)) { }
            AssertEqual(true, ppcState.BossClaimedRewardIds.Contains(advFirstRewardId),
                "offline /ppc tier 8 -> /ppc tier 7 carries over claimed score-reward slot");
            ppcState.BossClaimedRewardIds.Remove(advFirstRewardId);
            ppcState.BossChallengeSelectedSection = 9999;
            ppcState.BossChallengeSelectedFeatureGroup = 99;
            harness.Session.PendingBossSingleScore = new AscNet.GameServer.Game.BossSinglePendingScore { StageId = advStageId, StageType = 1, IsWin = true };
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
            BossModule.PublishCurrentScoresIfEligible(harness.Session);
            while (harness.TryReadAvailablePacket("drain after PublishCurrentScoresIfEligible tier revert", out _)) { }
            AssertEqual(7, ppcState.BossLevelType, "PublishCurrentScoresIfEligible reverts BossTierOverridden on P2P return");
            AssertEqual(0, ppcState.BossChallengeSelectedSection, "P2P tier reversion clears offline BossChallengeSelectedSection override");
            AssertEqual(0, ppcState.BossChallengeSelectedFeatureGroup, "P2P tier reversion clears offline BossChallengeSelectedFeatureGroup override");
            AssertEqual(true, harness.Session.PendingBossSingleScore is null,
                "score-0 BossTierOverridden reversion clears PendingBossSingleScore");
            AssertEqual(true, ppcState.BossClaimedRewardIds.Contains(advFirstRewardId),
                "P2P tier reversion carries over claimed Ultimate score-reward slot even after offline tier hop");

            // Extra invalid option in BossListOptions with valid active Advanced (7) prunes extra option AND still publishes valid score.
            ppcState.BossActivityNo = activityNo;
            ppcState.BossOldLevelType = 7;
            ppcState.BossMaxScore = 0;
            ppcState.BossLevelType = 7;
            ppcState.BossTierOverridden = false;
            ppcState.BossNormalTaintedActivityNo = 0;
            ppcState.BossChallengeTaintedActivityNo = 0;
            ppcState.BossListOptions = new();
            _ = buildBossLogin.Invoke(null, [localPlayer, (long?)null]);
            ppcState.BossListOptions[8] = bossSectionRows.Select(s => s.SectionId).ToList();
            int prunedAdvSectionId = ppcState.BossList[0];
            int prunedAdvStageId = allBossSections.First(s => s.SectionId == prunedAdvSectionId && s.AfreshId == grade8.AfreshId).StageId[0];
            ppcState.BossStageRecords =
            [
                new AscNet.Common.Database.BossSingleStageRecordState
                {
                    StageId = prunedAdvStageId,
                    Score = 350_000,
                    MaxScore = 350_000,
                    Characters = [ownedCharId],
                    MaxCharacters = [ownedCharId]
                }
            ];
            ppcState.BossTotalScore = 350_000;
            ppcState.BossCurrentTotalScore = 350_000;
            ppcState.BossLastScoreTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            while (P2PBridge.TryDequeueOutboundCommandForTests(out _)) { }
            BossModule.PublishCurrentScoresIfEligible(harness.Session);
            while (harness.TryReadAvailablePacket("drain after extraOptions prune republish", out _)) { }
            AssertEqual(false, ppcState.BossListOptions.ContainsKey(8), "PublishCurrentScoresIfEligible prunes unearned Ultimate (8) option");
            AssertEqual(true, P2PBridge.TryDequeueOutboundCommandForTests(out string prunedPubCmd)
                && prunedPubCmd.Contains($"\"board\":\"ppc:{activityNo}\"", StringComparison.Ordinal)
                && prunedPubCmd.Contains("\"bracket\":7", StringComparison.Ordinal)
                && prunedPubCmd.Contains("\"score\":350000", StringComparison.Ordinal),
                "pruning extra BossListOptions without changing active Advanced (7) still publishes valid score");

            // Mid-Boss-Single-fight guard: both OnPlayerLevelChanged and PublishCurrentScoresIfEligible defer while a PPC fight is active.
            localPlayer.PlayerData.Level = 1;
            ppcState.BossActivityNo = 0;
            ppcState.BossOldLevelType = 0;
            ppcState.BossCleanOldLevelType = 0;
            ppcState.BossLevelType = 0;
            ppcState.BossTierOverridden = false;
            ppcState.BossNormalTaintedActivityNo = 0;
            ppcState.BossChallengeTaintedActivityNo = 0;
            ppcState.BossListOptions = new();
            ppcState.BossList = [];
            ppcState.BossStageRecords.Clear();
            _ = buildBossLogin.Invoke(null, [localPlayer, (long?)null]);
            int midBossSectionId = ppcState.BossList[0];
            int midBossStageId = allBossSections.First(s => s.SectionId == midBossSectionId && s.AfreshId == grade8.AfreshId).StageId[0];
            harness.Session.fight = new AscNet.GameServer.Game.Fight(
                new PreFightRequest
                {
                    PreFightData = new PreFightRequest.PreFightRequestPreFightData
                    {
                        StageId = checked((uint)midBossStageId),
                        BossSingleStageType = 1,
                        CardIds = [checked((uint)ownedCharId)]
                    }
                },
                fightId: 1);
            try
            {
                localPlayer.PlayerData.Level = 120;
                BossModule.OnPlayerLevelChanged(harness.Session);
                AssertEqual(5, ppcState.BossLevelType, "BossModule.OnPlayerLevelChanged defers while a Boss Single fight is active");
                BossModule.PublishCurrentScoresIfEligible(harness.Session);
                AssertEqual(5, ppcState.BossLevelType, "BossModule.PublishCurrentScoresIfEligible defers while a Boss Single fight is active");
            }
            finally
            {
                harness.Session.fight = null;
            }
            BossModule.OnPlayerLevelChanged(harness.Session);
            while (harness.TryReadAvailablePacket("drain after post-fight BossModule.OnPlayerLevelChanged", out _)) { }
            AssertEqual(7, ppcState.BossLevelType, "BossModule.OnPlayerLevelChanged aligns once Boss Single fight completes");

            // 5l-6: Offline unscored Lv 1 Basic (5) -> Lv 120 aligns to Advanced (7), while offline scored Basic (5) stays in Basic (5).
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "0");
            localPlayer.PlayerData.Level = 1;
            ppcState.BossActivityNo = 0;
            ppcState.BossOldLevelType = 0;
            ppcState.BossCleanOldLevelType = 0;
            ppcState.BossLevelType = 0;
            ppcState.BossTierOverridden = false;
            ppcState.BossNormalTaintedActivityNo = 0;
            ppcState.BossChallengeTaintedActivityNo = 0;
            ppcState.BossListOptions = new();
            ppcState.BossList = [];
            ppcState.BossStageRecords.Clear();
            ppcState.BossResetStageIds.Clear();
            ppcState.BossCharacterPoints.Clear();
            ppcState.BossChallengeHistory.Clear();
            ppcState.BossChallengeCount = 0;
            ppcState.BossAutoFightCount = 0;
            _ = buildBossLogin.Invoke(null, [localPlayer, (long?)null]);
            AssertEqual(5, ppcState.BossLevelType, "offline Lv 1 starts in Basic PPC (5)");
            localPlayer.PlayerData.Level = 120;
            BossModule.OnPlayerLevelChanged(harness.Session);
            while (harness.TryReadAvailablePacket("drain after offline unscored BossModule.OnPlayerLevelChanged", out _)) { }
            AssertEqual(7, ppcState.BossLevelType, "offline unscored Lv 1 -> Lv 120 aligns Basic PPC (5) to Advanced PPC (7)");

            localPlayer.PlayerData.Level = 1;
            ppcState.BossActivityNo = 0;
            ppcState.BossOldLevelType = 0;
            ppcState.BossCleanOldLevelType = 0;
            ppcState.BossLevelType = 0;
            ppcState.BossListOptions = new();
            ppcState.BossList = [];
            ppcState.BossStageRecords.Clear();
            _ = buildBossLogin.Invoke(null, [localPlayer, (long?)null]);
            ppcState.BossStageRecords.Add(new AscNet.Common.Database.BossSingleStageRecordState
            {
                StageId = midBossStageId,
                Score = 100_000,
                MaxScore = 100_000,
                Characters = [ownedCharId],
                MaxCharacters = [ownedCharId]
            });
            ppcState.BossTotalScore = 100_000;
            ppcState.BossCurrentTotalScore = 100_000;
            localPlayer.PlayerData.Level = 120;
            BossModule.OnPlayerLevelChanged(harness.Session);
            AssertEqual(5, ppcState.BossLevelType, "offline scored Basic (5) stays in Basic (5) on Lv 1 -> Lv 120");

            // 5l-7: Fresh ArenaActivityNo == 0 initialization clears stale ContributeScore, ArenaTierOverridden, and ArenaClean* fields.
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
            ppcState.ArenaActivityNo = 0;
            ppcState.ArenaContributeScore = 100;
            ppcState.ArenaTierOverridden = true;
            ppcState.ArenaCleanLevel = legendChal.ArenaLv;
            ppcState.ArenaCleanContributeScore = 100;
            ppcState.ArenaCleanProtectedScore = 2;
            ppcState.ArenaCleanTierSuspended = true;
            (_, NotifyArenaActivity freshArenaInit) = ArenaModule.ReconcileLogin(harness.Session);
            AssertEqual(eliteChal.ChallengeId, freshArenaInit.ChallengeId, "fresh ArenaActivityNo==0 initializes to initial Elite bracket");
            AssertEqual(0, ppcState.ArenaContributeScore, "fresh ArenaActivityNo==0 clears stale ArenaContributeScore");
            AssertEqual(false, ppcState.ArenaTierOverridden, "fresh ArenaActivityNo==0 clears stale ArenaTierOverridden");
            AssertEqual(eliteChal.ArenaLv, ppcState.ArenaCleanLevel, "fresh ArenaActivityNo==0 resets ArenaCleanLevel");
            AssertEqual(0, ppcState.ArenaCleanContributeScore, "fresh ArenaActivityNo==0 resets ArenaCleanContributeScore");
            AssertEqual(false, ppcState.ArenaCleanTierSuspended, "fresh ArenaActivityNo==0 clears ArenaCleanTierSuspended");

            // 5l-8: Weekly rollover after Lv 1 Basic (5) clear -> Lv 120 preserves W1 BossHistory and BossOldLevelType=5,
            //       then cleanly opens W2 in Advanced (7) with 0 taint.
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
            localPlayer.PlayerData.Level = 1;
            ppcState.BossActivityNo = 0;
            ppcState.BossOldLevelType = 0;
            ppcState.BossCleanOldLevelType = 0;
            ppcState.BossLevelType = 0;
            ppcState.BossMaxScore = 0;
            ppcState.BossTierOverridden = false;
            ppcState.BossNormalTaintedActivityNo = 0;
            ppcState.BossChallengeTaintedActivityNo = 0;
            ppcState.BossListOptions = new();
            ppcState.BossList = [];
            ppcState.BossStageRecords.Clear();
            ppcState.BossHistory.Clear();
            _ = buildBossLogin.Invoke(null, [localPlayer, (long?)null]);
            int rolloverBasicSectionId = ppcState.BossList[0];
            int rolloverBasicStageId = allBossSections.First(s => s.SectionId == rolloverBasicSectionId && s.AfreshId == grade8.AfreshId).StageId[0];
            ppcState.BossStageRecords.Add(new AscNet.Common.Database.BossSingleStageRecordState
            {
                StageId = rolloverBasicStageId,
                Score = 450_000,
                MaxScore = 450_000,
                Characters = [ownedCharId],
                MaxCharacters = [ownedCharId]
            });
            ppcState.BossTotalScore = 450_000;
            ppcState.BossCurrentTotalScore = 450_000;
            ppcState.BossActivityNo = activityNo - 1;
            localPlayer.PlayerData.Level = 120;
            _ = buildBossLogin.Invoke(null, [localPlayer, (long?)null]);
            AssertEqual(activityNo, ppcState.BossActivityNo, "rollover after Lv 1->120 advances BossActivityNo");
            AssertEqual(5, ppcState.BossOldLevelType, "rollover preserves genuine prior-week Basic (5) BossOldLevelType");
            AssertEqual(true, ppcState.BossHistory.Any(h => h.StageId == rolloverBasicStageId && h.Score == 450_000),
                "rollover archives prior-week Basic (5) records before switching to Advanced (7)");
            AssertEqual(7, ppcState.BossLevelType, "rollover opens new week in Advanced (7) for Lv 120");
            AssertEqual(0, ppcState.BossNormalTaintedActivityNo, "rollover Lv 1->120 stays untainted");
        }
        finally
        {
            P2PBridge.SetConnectedForTests(false);
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", origP2PEnv);
            ArenaLocalScoreSettings.PathOverride = origScoreSettingsPath;
            try { if (File.Exists(tempSettingsPath)) File.Delete(tempSettingsPath); } catch { }
            localPlayer.SimulatedBattlefield = origSimState;
            localPlayer.PlayerData.Level = origLevel;
            AscNet.Common.Database.Player.collection = origPlayerCollection;
            AscNet.Common.Database.Stage.collection = origStageCollection;
            harness.Session.stage = origStage;
            AscNet.GameServer.PacketFactory.ReqHandlers.Clear();
            foreach (var kvp in origHandlers)
                AscNet.GameServer.PacketFactory.ReqHandlers.Add(kvp.Key, kvp.Value);
            client.DropDatabase(testDbName);
        }
    }

    private static void ValidateP2PCommandNodeIdValidation(
        LoopbackSessionHarness harness,
        string selfNodeId)
    {
        string? origP2PEnv = Environment.GetEnvironmentVariable("ASCNET_P2P_ENABLED");
        string otherNodeId = new string('a', 64);
        string otherUpper = otherNodeId.ToUpperInvariant();
        string invalidShortHex = new string('a', 63);
        string invalidNonHex = new string('g', 64);

        string RunP2P(params string[] args)
        {
            Command cmd = CommandFactory.CreateCommand("p2p", harness.Session, args)
                ?? throw new InvalidOperationException("p2p command failed to create");
            try
            {
                cmd.Execute();
                return string.Empty;
            }
            catch (CommandMessageCallbackException ex)
            {
                return ex.Message;
            }
        }

        var origCommands = new Dictionary<string, Type>(CommandFactory.commands);
        try
        {
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
            CommandFactory.commands.Clear();
            CommandFactory.LoadCommands();
            while (P2PBridge.TryDequeueOutboundCommandForTests(out _)) { }

            // Disconnected / zero UID must not display UID:.
            P2PBridge.SetConnectedForTests(false);
            P2PBridge.HandleEventLine($$"""{"event":"ready","node_id":"{{selfNodeId}}","synthetic_uid":0}""");
            AssertEqual(false, RunP2P("id").Contains("UID:", StringComparison.Ordinal), "disconnected /p2p id omits UID");
            AssertEqual(false, RunP2P("status").Contains("UID:", StringComparison.Ordinal), "disconnected /p2p status omits UID");

            // Connected with non-zero UID.
            P2PBridge.HandleEventLine($$"""{"event":"ready","node_id":"{{selfNodeId}}","synthetic_uid":1200000301}""");
            P2PBridge.SetConnectedForTests(true);

            AssertEqual(false, P2PBridge.IsValidNodeId(null), "null NodeId rejected");
            AssertEqual(false, P2PBridge.IsValidNodeId("Lena"), "player name Lena rejected as NodeId");
            AssertEqual(false, P2PBridge.IsValidNodeId("test"), "plain word test rejected as NodeId");
            AssertEqual(false, P2PBridge.IsValidNodeId(invalidShortHex), "63-char hex rejected as NodeId");
            AssertEqual(false, P2PBridge.IsValidNodeId(invalidNonHex), "64-char non-hex rejected as NodeId");
            AssertEqual(false, P2PBridge.IsValidNodeId(new string('ａ', 64)), "fullwidth hex digit rejected as NodeId");
            AssertEqual(true, P2PBridge.IsValidNodeId(otherNodeId), "64-char lowercase hex accepted");
            AssertEqual(true, P2PBridge.IsValidNodeId($"  {otherUpper}  "), "64-char uppercase hex with whitespace accepted");

            AssertEqual(false, P2PBridge.AddPeer("Lena"), "AddPeer rejects Lena");
            AssertEqual(false, P2PBridge.AddPeer("test"), "AddPeer rejects test");
            AssertEqual(false, P2PBridge.AddPeer(selfNodeId), "AddPeer rejects self NodeId");
            AssertEqual(false, P2PBridge.AddPeer(selfNodeId.ToUpperInvariant()), "AddPeer rejects uppercase self NodeId");
            AssertEqual(false, P2PBridge.RemovePeer("test"), "RemovePeer rejects test");
            AssertEqual(false, P2PBridge.TryDequeueOutboundCommandForTests(out _), "rejected AddPeer/RemovePeer enqueue nothing");

            AssertEqual(true, P2PBridge.AddPeer(otherUpper), "AddPeer accepts valid other NodeId");
            AssertEqual(true, P2PBridge.TryDequeueOutboundCommandForTests(out string queuedAdd), "AddPeer enqueues command");
            AssertEqual($$"""{"op":"add_peer","peer_id":"{{otherNodeId}}"}""", queuedAdd, "AddPeer normalizes peer_id to lowercase");

            string idMsg = RunP2P("id");
            AssertEqual(true, idMsg.Contains($"NodeId: {selfNodeId}", StringComparison.Ordinal), "/p2p id includes NodeId");
            AssertEqual(true, idMsg.Contains("UID: 1200000301", StringComparison.Ordinal), "/p2p id includes synthetic UID");

            string statusMsg = RunP2P("status");
            AssertEqual(true, statusMsg.Contains("UID: 1200000301", StringComparison.Ordinal), "/p2p status includes synthetic UID");

            AssertEqual("Usage: /p2p add <node_id>", RunP2P("add"), "/p2p add missing arg shows usage");
            AssertEqual("Usage: /p2p remove <node_id>", RunP2P("remove"), "/p2p remove missing arg shows usage");

            string addLenaMsg = RunP2P("add", "Lena");
            AssertEqual(true, addLenaMsg.Contains("Invalid NodeId 'Lena'", StringComparison.Ordinal) && addLenaMsg.Contains("64-character hex", StringComparison.Ordinal),
                "/p2p add Lena returns clear NodeId validation error");

            string addTestMsg = RunP2P("add", "test");
            AssertEqual(true, addTestMsg.Contains("Invalid NodeId 'test'", StringComparison.Ordinal),
                "/p2p add test returns clear NodeId validation error");

            string addSelfMsg = RunP2P("add", selfNodeId.ToUpperInvariant());
            AssertEqual("Cannot add your own NodeId as a peer.", addSelfMsg, "/p2p add uppercase self rejected");

            string removeTestMsg = RunP2P("remove", "test");
            AssertEqual(true, removeTestMsg.Contains("Invalid NodeId 'test'", StringComparison.Ordinal),
                "/p2p remove test returns clear NodeId validation error");
            AssertEqual(false, P2PBridge.TryDequeueOutboundCommandForTests(out _), "invalid /p2p commands enqueue nothing");

            string addValidMsg = RunP2P("add", otherUpper);
            AssertEqual($"Added P2P peer {otherNodeId}.", addValidMsg, "/p2p add valid NodeId normalizes to lowercase");
            AssertEqual(true, P2PBridge.TryDequeueOutboundCommandForTests(out string queuedCmdAdd), "/p2p add enqueues command");
            AssertEqual($$"""{"op":"add_peer","peer_id":"{{otherNodeId}}"}""", queuedCmdAdd, "/p2p add normalizes peer_id to lowercase");

            string removeValidMsg = RunP2P("remove", otherUpper);
            AssertEqual($"Removed P2P peer {otherNodeId}.", removeValidMsg, "/p2p remove valid NodeId normalizes to lowercase");
            AssertEqual(true, P2PBridge.TryDequeueOutboundCommandForTests(out string queuedCmdRemove), "/p2p remove enqueues command");
            AssertEqual($$"""{"op":"remove_peer","peer_id":"{{otherNodeId}}"}""", queuedCmdRemove, "/p2p remove normalizes peer_id to lowercase");
        }
        finally
        {
            P2PBridge.ResetForTests();
            CommandFactory.commands.Clear();
            foreach (var kvp in origCommands)
                CommandFactory.commands[kvp.Key] = kvp.Value;
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", origP2PEnv);
        }
    }

    private static void ValidateSlashCommandExclusionAndWorldChatHistory(
        LoopbackSessionHarness harness,
        AscNet.Common.Database.Player localPlayer,
        string verifiedGmNodeId)
    {
        string? origP2PEnv = Environment.GetEnvironmentVariable("ASCNET_P2P_ENABLED");
        var origHandlers = new Dictionary<string, AscNet.GameServer.RequestPacketHandlerDelegate>(AscNet.GameServer.PacketFactory.ReqHandlers);
        var origGuildCollection = AscNet.Common.Database.Guild.collection;
        var origPlayerCollection = AscNet.Common.Database.Player.collection;
        var origSessions = AscNet.GameServer.Server.Instance.Sessions;
        var origCommands = new Dictionary<string, Type>(CommandFactory.commands);
        string sessionKey = $"p2p-history-test-{Guid.NewGuid():N}";
        string testDbName = $"asc_net_test_p2p_hist_{Guid.NewGuid():N}";
        var client = AscNet.Common.Database.Guild.collection.Database.Client;
        var testDb = client.GetDatabase(testDbName);
        string selfNodeId = new string('b', 64);
        string remotePeer = new string('c', 64);
        const uint selfUid = 1200000401u;
        const uint gmUid = 1300000402u;
        const uint remoteUid = 1300000403u;
        long localPlayerId = localPlayer.PlayerData.Id;
        var origMentorState = localPlayer.Mentor;
        var origPlayerName = localPlayer.PlayerData.Name;

        try
        {
            DrainPushes(harness, "drain prior test pushes");
            P2PBridge.ResetForTests();
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
            AscNet.Common.Database.Guild.collection = testDb.GetCollection<AscNet.Common.Database.Guild>("guilds");
            AscNet.Common.Database.Player.collection = testDb.GetCollection<AscNet.Common.Database.Player>("players");
            AscNet.Common.Database.Player.collection.InsertOne(localPlayer);
            AscNet.GameServer.PacketFactory.ReqHandlers.Clear();
            AscNet.GameServer.PacketFactory.LoadPacketHandlers();
            CommandFactory.commands.Clear();
            CommandFactory.LoadCommands();

            // Create a local guild so Guild chat would normally persist & publish to P2P.
            var guild = new AscNet.Common.Database.Guild
            {
                Id = 10_000_777,
                Active = true,
                Name = "HistoryTestGuild",
                LeaderId = localPlayerId,
                MemberIds = [localPlayerId],
                RankNames = "Leader,Member",
                ChatHistory = []
            };
            AscNet.Common.Database.Guild.collection.InsertOne(guild);

            // Set up a mentor relationship pointing at a known P2P peer so Mentor chat would normally publish.
            P2PBridge.HandleEventLine($$"""{"event":"ready","node_id":"{{selfNodeId}}","synthetic_uid":{{selfUid}}}""");
            P2PBridge.SetConnectedForTests(true);
            P2PBridge.HandleEventLine($$"""{"event":"peer_profile","peer_id":"{{remotePeer}}","uid":{{remoteUid}},"online":true,"profile":{"name":"RemoteMentor","level":80} }""");
            localPlayer.Mentor = new AscNet.Common.Database.MentorState
            {
                PlayerType = 1,
                TeacherId = remoteUid,
                MentorChatHistory = []
            };
            localPlayer.Save();

            while (P2PBridge.TryDequeueOutboundCommandForTests(out _)) { }

            // 1. Slash command in Guild chat stays local-only and never persists or publishes to P2P.
            InvokeRegisteredRequestHandler(nameof(SendChatRequest), harness.Session, 78_001,
                new SendChatRequest { ChatData = new ChatData { ChannelType = ChatChannelType.Guild, MsgType = ChatMsgType.Normal, Content = "/help" } });
            NotifyChatMessage guildEcho = ReadPushPayload<NotifyChatMessage>(harness, nameof(NotifyChatMessage), "guild slash echo", maxPacketsToRead: 8);
            AssertEqual("/help", guildEcho.Content, "guild slash command echoed locally");
            AssertEqual(0, ReadResponsePayload<SendChatResponse>(harness, 78_001, nameof(SendChatResponse), "guild slash response", maxPacketsToRead: 8).Code, "guild slash response code");
            var storedGuild = MongoDB.Driver.IFindFluentExtensions.FirstOrDefault(
                MongoDB.Driver.IMongoCollectionExtensions.Find(AscNet.Common.Database.Guild.collection, g => g.Id == guild.Id));
            AssertEqual(0, storedGuild?.ChatHistory.Count ?? -1, "guild slash command not saved to Guild.ChatHistory");
            AssertEqual(false, P2PBridge.TryDequeueOutboundCommandForTests(out _), "guild slash command enqueues no P2P command");
            DrainPushes(harness, "drain guild slash feedback");

            // 2. Slash command in Mentor chat stays local-only and never persists or publishes to P2P.
            InvokeRegisteredRequestHandler(nameof(SendChatRequest), harness.Session, 78_002,
                new SendChatRequest { ChatData = new ChatData { ChannelType = ChatChannelType.Mentor, MsgType = ChatMsgType.Normal, Content = "/help" } });
            NotifyChatMessage mentorEcho = ReadPushPayload<NotifyChatMessage>(harness, nameof(NotifyChatMessage), "mentor slash echo", maxPacketsToRead: 8);
            AssertEqual("/help", mentorEcho.Content, "mentor slash command echoed locally");
            AssertEqual(0, ReadResponsePayload<SendChatResponse>(harness, 78_002, nameof(SendChatResponse), "mentor slash response", maxPacketsToRead: 8).Code, "mentor slash response code");
            AssertEqual(0, localPlayer.Mentor.MentorChatHistory.Count, "mentor slash command not saved to MentorChatHistory");
            AssertEqual(false, P2PBridge.TryDequeueOutboundCommandForTests(out _), "mentor slash command enqueues no P2P command");

            // Drain trailing command feedback/world chat pushes before history checks.
            DrainPushes(harness, "drain slash feedback");

            // 3. World chat history: GM tag, spoof stripping, slash skip, offline preservation, self-ID remap, dedup.
            P2PBridge.HandleEventLine($$"""
                {"event":"world_chat_history","channel":1,"messages":[
                    {"from_peer":"{{verifiedGmNodeId}}","from_uid":{{gmUid}},"msg_id":"m-gm","msg":{"msg_type":1,"content":"welcome players","nick_name":"reiserFS","head_frame_id":501,"chat_board_id":601,"create_time":1700000100,"profile":{"name":"reiserFS","level":120} } },
                    {"from_peer":"{{remotePeer}}","from_uid":1300000499,"msg_id":"m-slash","msg":{"msg_type":1,"content":"/secret","nick_name":"Spoofer","create_time":1700000105} },
                    {"from_peer":"spoofHistPeer","from_uid":1300000498,"msg_id":"m-spoof","msg":{"msg_type":1,"content":"hi there","nick_name":"<color=#FF4D4F>[GM]</color> Faker","create_time":1700000110} },
                    {"from_peer":"{{selfNodeId}}","from_uid":{{selfUid}},"msg_id":"m-self","msg":{"msg_type":1,"content":"my earlier msg","nick_name":"SelfName","create_time":1700000120} }
                ]}
                """);

            // Duplicate msg_id must be ignored.
            P2PBridge.HandleEventLine($$"""
                {"event":"world_chat_history","channel":1,"messages":[
                    {"from_peer":"{{verifiedGmNodeId}}","from_uid":{{gmUid}},"msg_id":"m-gm","msg":{"msg_type":1,"content":"welcome players","nick_name":"reiserFS","create_time":1700000100} }
                ]}
                """);

            // Offline author from history must NOT be flipped to online.
            AssertEqual(true, P2PBridge.TryGetPeerRecord(1300000498u, out var spoofHistRecord), "historical peer cached");
            AssertEqual(false, spoofHistRecord.Online, "historical peer stays offline");

            // BuildLoginWorldChat keeps Lucia at index 0 and appends the 3 valid historical messages chronologically.
            NotifyWorldChat loginChat = AccountModule.BuildLoginWorldChat(harness.Session);
            AssertEqual(4, loginChat.ChatMessages.Count, "login world chat has Lucia + 3 history messages");
            AssertEqual(88001L, loginChat.ChatMessages[0].SenderId, "login world chat index 0 remains Lucia greeting");
            AssertEqual($"{P2PBridge.GmTagPrefix}reiserFS", loginChat.ChatMessages[1].NickName, "history GM message carries plain GM tag");
            AssertEqual(501, loginChat.ChatMessages[1].HeadFrameId, "history preserves HeadFrameId");
            AssertEqual(601, loginChat.ChatMessages[1].ChatBoardId, "history preserves ChatBoardId");
            AssertEqual("Faker", loginChat.ChatMessages[2].NickName, "history strips spoofed rich-text GM tag");
            AssertEqual(localPlayerId, loginChat.ChatMessages[3].SenderId, "history remaps own NodeId messages to local player ID");
            AssertEqual("my earlier msg", loginChat.ChatMessages[3].Content, "history preserves own message content");

            // 4. Live session on channel 1 receives newly synced history once (not already-delivered messages).
            origSessions[sessionKey] = harness.Session;
            P2PBridge.HandleEventLine($$"""
                {"event":"world_chat_history","channel":1,"messages":[
                    {"from_peer":"{{verifiedGmNodeId}}","from_uid":{{gmUid}},"msg_id":"m-gm","msg":{"msg_type":1,"content":"welcome players","nick_name":"reiserFS","create_time":1700000100} },
                    {"from_peer":"{{remotePeer}}","from_uid":{{remoteUid}},"msg_id":"m-new","msg":{"msg_type":1,"content":"synced later","nick_name":"RemoteMentor","create_time":1700000130} }
                ]}
                """);
            NotifyWorldChat liveBatch = ReadPushPayload<NotifyWorldChat>(harness, nameof(NotifyWorldChat), "live synced world chat history", maxPacketsToRead: 8);
            AssertEqual(1, liveBatch.ChatMessages.Count, "only newly unseen history message pushed to live session");
            AssertEqual("synced later", liveBatch.ChatMessages[0].Content, "newly unseen history message content");

            // 5. Re-receiving the same msg_id as live world_chat must not duplicate it to the session.
            P2PBridge.HandleEventLine($$"""{"event":"world_chat","channel":1,"from_peer":"{{remotePeer}}","from_uid":{{remoteUid}},"msg_id":"m-new","msg":{"msg_type":1,"content":"synced later","nick_name":"RemoteMentor","create_time":1700000130} }""");
            AssertEqual(false, harness.TryReadAvailablePacket("duplicate live world_chat", out _), "duplicate msg_id not pushed twice");

            // 6. Channel 2 history is delivered on SelectChatChannelRequest(wire=1 -> UI CH2 / P2P CH2) only once.
            P2PBridge.HandleEventLine($$"""
                {"event":"world_chat_history","channel":2,"messages":[
                    {"from_peer":"{{remotePeer}}","from_uid":{{remoteUid}},"msg_id":"m-ch2","msg":{"msg_type":1,"content":"channel two hello","nick_name":"RemoteMentor","create_time":1700000200} }
                ]}
                """);
            InvokeRegisteredRequestHandler(nameof(SelectChatChannelRequest), harness.Session, 78_003,
                new SelectChatChannelRequest { ChannelId = 1 });
            AssertEqual(0, ReadResponsePayload<SelectChatChannelResponse>(harness, 78_003, nameof(SelectChatChannelResponse), "select channel 2", maxPacketsToRead: 8).Code, "select channel 2 code");
            NotifyWorldChat ch2Batch = ReadPushPayload<NotifyWorldChat>(harness, nameof(NotifyWorldChat), "channel 2 history push", maxPacketsToRead: 8);
            AssertEqual(1, ch2Batch.ChatMessages.Count, "channel 2 history delivered on select");
            AssertEqual("channel two hello", ch2Batch.ChatMessages[0].Content, "channel 2 history content");

            // Re-selecting channel 2 (wire=1) emits no duplicate NotifyWorldChat, and switching back to UI CH1 (wire=0) succeeds.
            InvokeRegisteredRequestHandler(nameof(SelectChatChannelRequest), harness.Session, 78_004,
                new SelectChatChannelRequest { ChannelId = 1 });
            AssertEqual(0, ReadResponsePayload<SelectChatChannelResponse>(harness, 78_004, nameof(SelectChatChannelResponse), "re-select channel 2", maxPacketsToRead: 8).Code, "re-select channel 2 code");
            AssertEqual(false, harness.TryReadAvailablePacket("duplicate channel 2 history", out _), "channel 2 history not re-pushed on re-select");

            // 7. Relink recruitment card over P2P World Recruit channel (ch 8, wire 7):
            //    - live world_chat binds NodeId to authenticated from_peer (blocks spoofing) & preserves fields
            //    - malformed msg_type=9 lacking dlc_room_recruit_info safely degrades to Normal
            //    - world_chat_history preserves DlcRoomRecruitInfo on channel select
            InvokeRegisteredRequestHandler(nameof(SelectChatChannelRequest), harness.Session, 78_006,
                new SelectChatChannelRequest { ChannelId = 7 });
            AssertEqual(0, ReadResponsePayload<SelectChatChannelResponse>(harness, 78_006, nameof(SelectChatChannelResponse), "select recruit channel 8", maxPacketsToRead: 8).Code, "select recruit channel 8 code");

            P2PBridge.HandleEventLine($$"""
                {"event":"world_chat","channel":8,"from_peer":"{{remotePeer}}","from_uid":{{remoteUid}},"msg_id":"m-relink-1","msg":{
                    "msg_type":9,"content":"Join my team!","nick_name":"RemoteMentor","create_time":1700000300,
                    "dlc_room_recruit_info":{
                        "node_id":"spoofed-node-id","room_id":"relink-p2p-1","title":"Join my team!",
                        "world":902,"level":9002,"cur_num":1,"max_num":3,"ability_limit":500,"version":4,"sub_mode":0
                    }
                } }
                """);
            NotifyChatMessage p2pRecruitPush = ReadPushPayload<NotifyChatMessage>(harness, nameof(NotifyChatMessage), "p2p relink recruit world_chat", maxPacketsToRead: 8);
            AssertEqual(ChatMsgType.DlcRoomRecruit, p2pRecruitPush.MsgType, "p2p recruit MsgType = DlcRoomRecruit");
            AssertEqual(true, p2pRecruitPush.DlcRoomRecruitInfo is not null, "p2p recruit carries DlcRoomRecruitInfo");
            AssertEqual(remotePeer, p2pRecruitPush.DlcRoomRecruitInfo!.NodeId, "p2p recruit binds NodeId to from_peer (not spoofed node_id)");
            AssertEqual("relink-p2p-1", p2pRecruitPush.DlcRoomRecruitInfo.RoomId, "p2p recruit RoomId");
            AssertEqual(902, p2pRecruitPush.DlcRoomRecruitInfo.World, "p2p recruit World");
            AssertEqual(9002, p2pRecruitPush.DlcRoomRecruitInfo.Level, "p2p recruit Level");
            AssertEqual(500, p2pRecruitPush.DlcRoomRecruitInfo.AbilityLimit, "p2p recruit AbilityLimit");
            AssertEqual(4, p2pRecruitPush.DlcRoomRecruitInfo.Version, "p2p recruit Version");

            // Missing dlc_room_recruit_info or p2p:-prefixed room_id with msg_type=9 degrades safely to Normal (blocks nil crash & host redirect).
            P2PBridge.HandleEventLine($$"""{"event":"world_chat","channel":8,"from_peer":"{{remotePeer}}","from_uid":{{remoteUid}},"msg_id":"m-relink-bad","msg":{"msg_type":9,"content":"legacy text","nick_name":"RemoteMentor","create_time":1700000301} }""");
            NotifyChatMessage degradedPush = ReadPushPayload<NotifyChatMessage>(harness, nameof(NotifyChatMessage), "malformed p2p recruit fallback", maxPacketsToRead: 8);
            AssertEqual(ChatMsgType.Normal, degradedPush.MsgType, "malformed msg_type=9 without recruit info degrades to Normal");
            AssertEqual(true, degradedPush.DlcRoomRecruitInfo is null, "degraded push has null DlcRoomRecruitInfo");

            P2PBridge.HandleEventLine($$"""{"event":"world_chat","channel":8,"from_peer":"{{remotePeer}}","from_uid":{{remoteUid}},"msg_id":"m-relink-prefix","msg":{"msg_type":9,"content":"redirect attempt","nick_name":"RemoteMentor","create_time":1700000301,"dlc_room_recruit_info":{"node_id":"x","room_id":"p2p:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa:r1","title":"redirect","world":902,"level":9002,"cur_num":1,"max_num":3} } }""");
            NotifyChatMessage prefixDegraded = ReadPushPayload<NotifyChatMessage>(harness, nameof(NotifyChatMessage), "p2p-prefixed room_id recruit fallback", maxPacketsToRead: 8);
            AssertEqual(ChatMsgType.Normal, prefixDegraded.MsgType, "p2p:-prefixed room_id recruit degrades to Normal");
            AssertEqual(true, prefixDegraded.DlcRoomRecruitInfo is null, "p2p:-prefixed room_id recruit drops DlcRoomRecruitInfo");

            // direct_chat with msg_type=9 also degrades to Normal (DlcRoomRecruit only allowed on World/Guild).
            P2PBridge.HandleEventLine($$"""{"event":"direct_chat","from_peer":"{{remotePeer}}","from_uid":{{remoteUid}},"msg":{"msg_type":9,"content":"dm recruit","nick_name":"RemoteMentor","create_time":1700000301,"dlc_room_recruit_info":{"node_id":"x","room_id":"relink-dm-1","title":"dm recruit","world":902,"level":9002,"cur_num":1,"max_num":3} } }""");
            NotifyChatMessage dmDegraded = ReadPushPayload<NotifyChatMessage>(harness, nameof(NotifyChatMessage), "direct_chat msg_type=9 fallback", maxPacketsToRead: 8);
            AssertEqual(ChatMsgType.Normal, dmDegraded.MsgType, "direct_chat msg_type=9 degrades to Normal");
            AssertEqual(true, dmDegraded.DlcRoomRecruitInfo is null, "direct_chat msg_type=9 drops DlcRoomRecruitInfo");

            // world_chat_history on channel 8 preserves DlcRoomRecruitInfo too.
            P2PBridge.HandleEventLine($$"""
                {"event":"world_chat_history","channel":8,"messages":[
                    {"from_peer":"{{remotePeer}}","from_uid":{{remoteUid}},"msg_id":"m-relink-hist","msg":{
                        "msg_type":9,"content":"Rank squad","nick_name":"RemoteMentor","create_time":1700000302,
                        "dlc_room_recruit_info":{"node_id":"ignored","room_id":"relink-p2p-2","title":"Rank squad","world":902,"level":0,"cur_num":2,"max_num":3,"ability_limit":1200,"version":2,"sub_mode":1}
                    } }
                ]}
                """);
            NotifyWorldChat recruitHistBatch = ReadPushPayload<NotifyWorldChat>(harness, nameof(NotifyWorldChat), "p2p recruit world_chat_history", maxPacketsToRead: 8);
            AssertEqual(1, recruitHistBatch.ChatMessages.Count, "p2p recruit history delivered");
            AssertEqual(ChatMsgType.DlcRoomRecruit, recruitHistBatch.ChatMessages[0].MsgType, "p2p recruit history MsgType");
            AssertEqual(remotePeer, recruitHistBatch.ChatMessages[0].DlcRoomRecruitInfo!.NodeId, "p2p recruit history NodeId bound to from_peer");
            AssertEqual("relink-p2p-2", recruitHistBatch.ChatMessages[0].DlcRoomRecruitInfo!.RoomId, "p2p recruit history RoomId");
            AssertEqual(1, recruitHistBatch.ChatMessages[0].DlcRoomRecruitInfo!.SubMode, "p2p recruit history SubMode = Rank");

            // 8. Switching channels (CH8 -> CH1 -> CH2 -> CH1 -> CH8) replays each target channel's
            //    full history (including player normal/emoji messages, Discord messages, and Recruit cards),
            //    while re-selecting the same channel emits no duplicates.
            //    Add an emoji message and a Discord-style message on CH1 first.
            P2PBridge.HandleEventLine($$"""
                {"event":"world_chat_history","channel":1,"messages":[
                    {"from_peer":"{{remotePeer}}","from_uid":{{remoteUid}},"msg_id":"m-ch1-emoji","msg":{"msg_type":2,"content":"11000001","nick_name":"RemoteMentor","create_time":1700000140} },
                    {"from_peer":"{{verifiedGmNodeId}}","from_uid":{{gmUid}},"msg_id":"m-ch1-discord","msg":{"msg_type":1,"content":"hello from discord","nick_name":"[Discord] Tester","create_time":1700000150} }
                ]}
                """);

            // Switch CH8 -> CH1 (wire 0): replays all CH1 messages (previously seen + newly added normal/emoji/Discord).
            InvokeRegisteredRequestHandler(nameof(SelectChatChannelRequest), harness.Session, 78_005,
                new SelectChatChannelRequest { ChannelId = 0 });
            AssertEqual(0, ReadResponsePayload<SelectChatChannelResponse>(harness, 78_005, nameof(SelectChatChannelResponse), "select channel 1 (wire 0)", maxPacketsToRead: 8).Code, "select channel 1 (wire 0) succeeds");
            NotifyWorldChat ch1Replay = ReadPushPayload<NotifyWorldChat>(harness, nameof(NotifyWorldChat), "re-enter channel 1 history replay", maxPacketsToRead: 8);
            AssertEqual(6, ch1Replay.ChatMessages.Count, "re-entering CH1 replays all 6 CH1 messages (players + emoji + Discord)");
            AssertEqual("welcome players", ch1Replay.ChatMessages[0].Content, "CH1 replay[0] preserves GM player message");
            AssertEqual("hi there", ch1Replay.ChatMessages[1].Content, "CH1 replay[1] preserves remote player message");
            AssertEqual(localPlayerId, ch1Replay.ChatMessages[2].SenderId, "CH1 replay[2] preserves local self SenderId remap");
            AssertEqual("synced later", ch1Replay.ChatMessages[3].Content, "CH1 replay[3] preserves synced player message");
            AssertEqual(ChatMsgType.Emoji, ch1Replay.ChatMessages[4].MsgType, "CH1 replay[4] preserves player emoji MsgType");
            AssertEqual("11000001", ch1Replay.ChatMessages[4].Content, "CH1 replay[4] preserves player emoji id");
            AssertEqual("hello from discord", ch1Replay.ChatMessages[5].Content, "CH1 replay[5] preserves Discord message");

            // Re-selecting CH1 while already on CH1 must not duplicate history.
            InvokeRegisteredRequestHandler(nameof(SelectChatChannelRequest), harness.Session, 78_007,
                new SelectChatChannelRequest { ChannelId = 0 });
            AssertEqual(0, ReadResponsePayload<SelectChatChannelResponse>(harness, 78_007, nameof(SelectChatChannelResponse), "re-select channel 1", maxPacketsToRead: 8).Code, "re-select channel 1 code");
            AssertEqual(false, harness.TryReadAvailablePacket("no duplicate CH1 history on same-channel select", out _), "same-channel CH1 select emits no duplicate push");

            // Switch CH1 -> CH2 (wire 1) -> CH1 (wire 0): CH2 Discord/text messages do not wipe CH1 player messages.
            InvokeRegisteredRequestHandler(nameof(SelectChatChannelRequest), harness.Session, 78_008,
                new SelectChatChannelRequest { ChannelId = 1 });
            AssertEqual(0, ReadResponsePayload<SelectChatChannelResponse>(harness, 78_008, nameof(SelectChatChannelResponse), "switch CH1 -> CH2", maxPacketsToRead: 8).Code, "switch CH1 -> CH2 code");
            NotifyWorldChat ch2Replay = ReadPushPayload<NotifyWorldChat>(harness, nameof(NotifyWorldChat), "re-enter channel 2 history replay", maxPacketsToRead: 8);
            AssertEqual(1, ch2Replay.ChatMessages.Count, "re-entering CH2 replays CH2 history");
            AssertEqual("channel two hello", ch2Replay.ChatMessages[0].Content, "CH2 replay content");

            InvokeRegisteredRequestHandler(nameof(SelectChatChannelRequest), harness.Session, 78_009,
                new SelectChatChannelRequest { ChannelId = 0 });
            AssertEqual(0, ReadResponsePayload<SelectChatChannelResponse>(harness, 78_009, nameof(SelectChatChannelResponse), "switch CH2 -> CH1", maxPacketsToRead: 8).Code, "switch CH2 -> CH1 code");
            NotifyWorldChat ch1AfterCh2 = ReadPushPayload<NotifyWorldChat>(harness, nameof(NotifyWorldChat), "CH2 -> CH1 history replay", maxPacketsToRead: 8);
            AssertEqual(6, ch1AfterCh2.ChatMessages.Count, "switching CH2 -> CH1 restores all 6 CH1 player/emoji/Discord messages");

            // Switch CH1 -> CH8 (wire 7): replays Recruit posts (including DlcRoomRecruitInfo) cleanly!
            InvokeRegisteredRequestHandler(nameof(SelectChatChannelRequest), harness.Session, 78_010,
                new SelectChatChannelRequest { ChannelId = 7 });
            AssertEqual(0, ReadResponsePayload<SelectChatChannelResponse>(harness, 78_010, nameof(SelectChatChannelResponse), "switch CH1 -> CH8", maxPacketsToRead: 8).Code, "switch CH1 -> CH8 code");
            NotifyWorldChat ch8Replay = ReadPushPayload<NotifyWorldChat>(harness, nameof(NotifyWorldChat), "re-enter channel 8 recruit replay", maxPacketsToRead: 8);
            AssertEqual(4, ch8Replay.ChatMessages.Count, "re-entering CH8 replays all CH8 history entries");
            AssertEqual(ChatMsgType.DlcRoomRecruit, ch8Replay.ChatMessages[0].MsgType, "CH8 replay preserves first Recruit card MsgType");
            AssertEqual("relink-p2p-1", ch8Replay.ChatMessages[0].DlcRoomRecruitInfo!.RoomId, "CH8 replay preserves first Recruit card RoomId");
            AssertEqual(ChatMsgType.DlcRoomRecruit, ch8Replay.ChatMessages[3].MsgType, "CH8 replay preserves latest Recruit card MsgType");
            AssertEqual("relink-p2p-2", ch8Replay.ChatMessages[3].DlcRoomRecruitInfo!.RoomId, "CH8 replay preserves latest Recruit card RoomId");

            // Re-selecting CH8 while already on CH8 emits no duplicates.
            InvokeRegisteredRequestHandler(nameof(SelectChatChannelRequest), harness.Session, 78_011,
                new SelectChatChannelRequest { ChannelId = 7 });
            AssertEqual(0, ReadResponsePayload<SelectChatChannelResponse>(harness, 78_011, nameof(SelectChatChannelResponse), "re-select channel 8", maxPacketsToRead: 8).Code, "re-select channel 8 code");
            AssertEqual(false, harness.TryReadAvailablePacket("no duplicate CH8 history on same-channel select", out _), "same-channel CH8 select emits no duplicate push");
        }
        finally
        {
            origSessions.TryRemove(sessionKey, out _);
            ChatModule.ClearChannelSelection(localPlayerId);
            localPlayer.Mentor = origMentorState;
            localPlayer.PlayerData.Name = origPlayerName;
            P2PBridge.ResetForTests();
            CommandFactory.commands.Clear();
            foreach (var kvp in origCommands)
                CommandFactory.commands[kvp.Key] = kvp.Value;
            AscNet.GameServer.PacketFactory.ReqHandlers.Clear();
            foreach (var kvp in origHandlers)
                AscNet.GameServer.PacketFactory.ReqHandlers.Add(kvp.Key, kvp.Value);
            AscNet.Common.Database.Guild.collection = origGuildCollection;
            AscNet.Common.Database.Player.collection = origPlayerCollection;
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", origP2PEnv);
            client.DropDatabase(testDbName);
        }
    }

    private static void ValidateWzLineupAndRemoteProfileShowcase(
        LoopbackSessionHarness harness,
        AscNet.Common.Database.Player localPlayer,
        string verifiedGmNodeId)
    {
        string? origP2PEnv = Environment.GetEnvironmentVariable("ASCNET_P2P_ENABLED");
        var origHandlers = new Dictionary<string, AscNet.GameServer.RequestPacketHandlerDelegate>(AscNet.GameServer.PacketFactory.ReqHandlers);
        var origSimState = localPlayer.SimulatedBattlefield;
        var origSetting = localPlayer.PlayerData.AppearanceSettingInfo;
        var origShowType = localPlayer.PlayerData.AppearanceShowType;
        var origShowChars = localPlayer.PlayerData.ShowCharacters.ToList();
        var origMedals = localPlayer.UnlockedMedals.ToList();
        var origGather = localPlayer.GatherRewards.ToList();
        var origClaimed = localPlayer.MissionProgress.ClaimedTaskIds.ToList();
        var origBirthday = localPlayer.PlayerData.Birthday;
        var origAssist = localPlayer.AssistCharacterId;
        var origDormRooms = localPlayer.Dorm.Rooms.ToList();
        var origSessions = AscNet.GameServer.Server.Instance.Sessions;
        string sessionKey = $"p2p-showcase-test-{Guid.NewGuid():N}";
        string remotePeer = verifiedGmNodeId;
        const uint remoteUid = 1300000601u;
        const uint friendUid = 1300000602u;

        try
        {
            DrainPushes(harness, "drain prior test pushes");
            P2PBridge.ResetForTests();
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
            AscNet.GameServer.PacketFactory.ReqHandlers.Clear();
            AscNet.GameServer.PacketFactory.LoadPacketHandlers();

            // --- Part A: WZ Player Lineup (local + remote P2P) ---
            localPlayer.SimulatedBattlefield = new AscNet.Common.Database.SimulatedBattlefieldState();
            ArenaModule.BuildLoginData(localPlayer);
            int liveActivityNo = localPlayer.SimulatedBattlefield.ArenaActivityNo;
            var arenaChallengeRows = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.fuben.arena.ChallengeAreaTable>();
            var challenge = arenaChallengeRows
                .Where(c => localPlayer.PlayerData.Level >= c.MinLv && localPlayer.PlayerData.Level <= c.MaxLv)
                .OrderByDescending(c => c.ArenaLv)
                .First();
            localPlayer.SimulatedBattlefield.ArenaChallengeId = challenge.ChallengeId;
            localPlayer.SimulatedBattlefield.ArenaLevel = challenge.ArenaLv;
            localPlayer.SimulatedBattlefield.ArenaContributeScore = ArenaModule.MinimumReachableContributeScore(challenge.ArenaLv);
            localPlayer.SimulatedBattlefield.ArenaJoined = true;
            localPlayer.SimulatedBattlefield.ArenaJoinActivity = liveActivityNo;
            localPlayer.SimulatedBattlefield.ArenaPoint = 555_000;
            localPlayer.SimulatedBattlefield.ArenaLastPointTime = 1_700_000_200;

            var firstChar = harness.Session.character.Characters.First();
            int firstCharId = checked((int)firstChar.Id);
            var preFight = new PreFightRequest.PreFightRequestPreFightData
            {
                ArenaSelectIndex = 1,
                CardIds = [firstChar.Id, 0u, 0u]
            };
            var activeAreas = ArenaModule.SelectedAreas(liveActivityNo, localPlayer.PlayerData.Id, challenge, 0);
            int areaId = activeAreas[0];
            ArenaModule.RecordAreaLineup(harness.Session, localPlayer.SimulatedBattlefield, areaId, 555_000, preFight);
            localPlayer.SimulatedBattlefield.ArenaAreaMaxPoints[areaId] = 555_000;

            var localRecords = ArenaModule.BuildP2PArenaRecords(localPlayer.SimulatedBattlefield, activeAreas);
            AssertEqual(1, localRecords.Count, "WZ local arena record captured");
            AssertEqual(areaId, localRecords[0].AreaId, "WZ local arena areaId");
            AssertEqual(1, localRecords[0].SelectEnvironment, "WZ local arena selectEnvironment");
            AssertEqual(firstCharId, localRecords[0].CharacterList[0], "WZ local arena slot 0 character");
            AssertEqual(0, localRecords[0].CharacterList[1], "WZ local arena slot 1 empty");
            AssertEqual(firstChar.Quality, localRecords[0].QualityList[0], "WZ local arena quality");

            // Remote score_update with arena_records.
            P2PBridge.HandleEventLine($$"""
                {"event":"score_update","from_peer":"{{remotePeer}}","from_uid":{{remoteUid}},"entry":{
                    "board":"warzone","bracket":{{challenge.ChallengeId}},"sub_key":{{liveActivityNo}},"score":888000,"timestamp":1700000100,
                    "arena_records":[{"area_id":{{areaId}},"point":888000,"select_environment":2,"character_list":[1021001,1031001,0],"head_fashion_ids":[111,222,0],"head_fashion_types":[1,2,0],"ability_list":[7800,7400,0],"partner_list":[16010000,0,0],"quality_list":[6,5,0]}],
                    "profile":{"name":"reiserFS","level":120}
                } }
                """);
            // Spoofed/impossible WZ scores (above Mark.tsv ceiling, duplicate area, wrong area, malformed arena_records, or unrecorded remainder > MaxPoint) must be rejected.
            P2PBridge.HandleEventLine($$"""
                {"event":"score_update","from_peer":"spoofWzTotal","from_uid":1300000901,"entry":{
                    "board":"warzone","bracket":{{challenge.ChallengeId}},"sub_key":{{liveActivityNo}},"score":1145141919,"timestamp":1700000050,
                    "profile":{"name":"OracleSpoof","level":120}
                } }
                """);
            P2PBridge.HandleEventLine($$"""
                {"event":"score_update","from_peer":"spoofWzArea","from_uid":1300000902,"entry":{
                    "board":"warzone","bracket":{{challenge.ChallengeId}},"sub_key":{{liveActivityNo}},"score":120000000,"timestamp":1700000051,
                    "arena_records":[{"area_id":{{areaId}},"point":120000000,"select_environment":0,"character_list":[1021001,0,0]}],
                    "profile":{"name":"AreaOverflow","level":120}
                } }
                """);
            P2PBridge.HandleEventLine($$"""
                {"event":"score_update","from_peer":"spoofWzDup","from_uid":1300000903,"entry":{
                    "board":"warzone","bracket":{{challenge.ChallengeId}},"sub_key":{{liveActivityNo}},"score":1000000,"timestamp":1700000052,
                    "arena_records":[{"area_id":{{areaId}},"point":500000,"select_environment":0,"character_list":[1021001,0,0]},{"area_id":{{areaId}},"point":500000,"select_environment":0,"character_list":[1021001,0,0]}],
                    "profile":{"name":"DupArea","level":120}
                } }
                """);
            P2PBridge.HandleEventLine($$"""
                {"event":"score_update","from_peer":"spoofWzBadRec","from_uid":1300000904,"entry":{
                    "board":"warzone","bracket":{{challenge.ChallengeId}},"sub_key":{{liveActivityNo}},"score":500000,"timestamp":1700000053,
                    "arena_records":[{"area_id":-1,"point":500000}],
                    "profile":{"name":"BadArenaRec","level":120}
                } }
                """);
            // Exact boundary checks for War Zone & PPC (normal + intensive) ceilings and non-canonical board keys.
            long wzMaxTotal = activeAreas.Count * 99_999_999L;
            AssertEqual(true, ArenaModule.IsValidP2PScore(challenge.ChallengeId, liveActivityNo, wzMaxTotal, null), "WZ exact Mark.tsv ceiling accepted");
            AssertEqual(false, ArenaModule.IsValidP2PScore(challenge.ChallengeId, liveActivityNo, wzMaxTotal + 1, null), "WZ ceiling + 1 rejected");
            AssertEqual(false, ArenaModule.IsValidP2PScore(challenge.ChallengeId, liveActivityNo, 500_000, [new P2PArenaAreaRecord { AreaId = 999_999, Point = 500_000 }]), "WZ inactive area rejected");
            AssertEqual(false, ArenaModule.IsValidP2PScore(challenge.ChallengeId, liveActivityNo, 400_000, [new P2PArenaAreaRecord { AreaId = areaId, Point = 500_000 }]), "WZ recordedSum > score rejected");
            AssertEqual(false, ArenaModule.IsValidP2PScore(challenge.ChallengeId, liveActivityNo, (activeAreas.Count - 1) * 99_999_999L + 100_000L, [new P2PArenaAreaRecord { AreaId = areaId, Point = 50_000 }]), "WZ unrecorded remainder > unrecordedMax rejected");
            AssertEqual(true, BossModule.IsValidP2PNormalScore(8, 2023, 651_000), "PPC Ultimate exact section max accepted");
            AssertEqual(false, BossModule.IsValidP2PNormalScore(8, 2023, 651_001), "PPC Ultimate section max + 1 rejected");
            AssertEqual(false, BossModule.IsValidP2PNormalScore(8, 103, 300_000), "PPC wrong-grade section rejected");
            AssertEqual(false, BossModule.IsValidP2PNormalScore(4, 0, 100_000), "PPC legacy AfreshId=0 grade rejected");
            AssertEqual(true, BossModule.IsValidP2PChallengeScore(9, 0, 840_000), "PPC Intensive exact total max (840k) accepted");
            AssertEqual(false, BossModule.IsValidP2PChallengeScore(9, 0, 840_001), "PPC Intensive total max + 1 (840,001) rejected");
            AssertEqual(true, BossModule.IsValidP2PChallengeScore(9, 30303213, 420_000), "PPC Intensive exact stage max (420k) accepted");
            AssertEqual(false, BossModule.IsValidP2PChallengeScore(9, 30303213, 420_001), "PPC Intensive stage max + 1 (420,001) rejected");
            AssertEqual(false, BossModule.IsValidP2PChallengeScore(9, 30000101, 100_000), "PPC Intensive non-challenge stage rejected");
            AssertEqual(false, P2PBridge.IsValidLeaderboardScore("ppc:+2973", 8, 0, 100_000, null), "non-canonical PPC board key rejected");

            // Remote lineup & character_id legitimacy checks: impossible BP, invalid quality, unknown char/partner rejected.
            long maxCharBp = CharacterPower.MaxPossibleAbility((uint)firstCharId);
            long actualCharBp = CharacterPower.Calculate(harness.Session, firstChar);
            AssertEqual(true, maxCharBp > 0 && actualCharBp <= maxCharBp, "MaxPossibleAbility bounds actual CharacterPower.Calculate");
            AssertEqual(false, ArenaModule.IsValidP2PScore(challenge.ChallengeId, liveActivityNo, 888_000, [
                new P2PArenaAreaRecord { AreaId = areaId, Point = 888_000, CharacterList = [firstCharId, 0, 0], AbilityList = [(int)Math.Min(int.MaxValue, maxCharBp + 1), 0, 0] }
            ]), "remote WZ lineup with BP above MaxPossibleAbility rejected");
            AssertEqual(false, ArenaModule.IsValidP2PScore(challenge.ChallengeId, liveActivityNo, 888_000, [
                new P2PArenaAreaRecord { AreaId = areaId, Point = 888_000, CharacterList = [firstCharId, 0, 0], QualityList = [99, 0, 0] }
            ]), "remote WZ lineup with invalid Quality rejected");
            AssertEqual(false, ArenaModule.IsValidP2PScore(challenge.ChallengeId, liveActivityNo, 888_000, [
                new P2PArenaAreaRecord { AreaId = areaId, Point = 888_000, CharacterList = [firstCharId, firstCharId, 0] }
            ]), "remote WZ lineup with duplicate character rejected");
            AssertEqual(false, ArenaModule.IsValidP2PScore(challenge.ChallengeId, liveActivityNo, 888_000, [
                new P2PArenaAreaRecord { AreaId = areaId, Point = 888_000, CharacterList = [firstCharId, 0, 0], PartnerList = [8001, 0, 0] }
            ]), "remote WZ lineup with invalid partner template rejected");
            AssertEqual(false, P2PBridge.IsValidLeaderboardScore($"ppc:{liveActivityNo}", 8, 0, 500_000, null, [99999999]),
                "remote PPC score with unknown character_id rejected");

            // Local team legitimacy validator (soft gate): catches over-cap skills / level / quality / resonance / CUB,
            // suppresses P2P publish, and /p2p sanitize clamps everything back into valid limits.
            int origCharLevel = firstChar.Level;
            int origSkillLevel = firstChar.SkillList[0].Level;
            int origQuality = firstChar.Quality;
            firstChar.Level = 999;
            firstChar.SkillList[0].Level = 30; // DbTool-style over normal upgrade terminal (18)
            firstChar.Quality = 99;
            List<string> localViolations = CompetitiveLegitimacy.ValidateDeployedTeam(harness.Session, [firstChar.Id]);
            AssertEqual(true, localViolations.Count >= 3, "ValidateDeployedTeam flags over-cap level, skill, and quality");

            // Over-cap deployed construct suppresses WZ republish without throwing or hard-blocking.
            P2PBridge.SetConnectedForTests(true);
            while (P2PBridge.TryDequeueOutboundCommandForTests(out _)) { }
            ArenaModule.PublishCurrentScoreIfEligible(harness.Session);
            AssertEqual(false, P2PBridge.TryDequeueOutboundCommandForTests(out _), "over-cap deployed WZ team suppresses P2P publish");

            // /p2p check & /p2p sanitize command flow (works even when P2P is disabled).
            string checkDirtyMsg = string.Empty;
            try { new P2PCommand(harness.Session, ["check"]).Execute(); }
            catch (CommandMessageCallbackException ex) { checkDirtyMsg = ex.Message; }
            AssertEqual(true, checkDirtyMsg.Contains("over-cap", StringComparison.OrdinalIgnoreCase), "/p2p check reports over-cap fields");

            // Also corrupt an equipped weapon/memory and an equipped CUB, then verify ValidateDeployedTeam + /p2p sanitize.
            EquipData? testEquip = harness.Session.character.Equips.FirstOrDefault(e => e.CharacterId == firstChar.Id);
            if (testEquip is null)
            {
                testEquip = new EquipData { Id = 990_001, TemplateId = 2011001, Level = 1, Breakthrough = 0, CharacterId = firstCharId };
                harness.Session.character.Equips.Add(testEquip);
            }
            int origEquipLevel = testEquip.Level;
            int origEquipBt = testEquip.Breakthrough;
            testEquip.Breakthrough = 99;
            testEquip.Level = 999;
            testEquip.ResonanceInfo ??= [];
            testEquip.ResonanceInfo.Add(new ResonanceInfo { Slot = 99, Type = EquipResonanceType.Attrib, CharacterId = 0, TemplateId = 999_999 });

            PartnerData testCub = new PartnerData
            {
                Id = 990_001,
                TemplateId = 16010000,
                CharacterId = firstCharId,
                Level = 999,
                BreakThrough = 99,
                Quality = 99,
                SkillList =
                [
                    new PartnerSkillData { Id = 999_999, Level = 99, Type = 1, IsWear = true },
                    new PartnerSkillData { Id = 999_998, Level = 99, Type = 2, IsWear = true }
                ]
            };
            harness.Session.character.Partners.Add(testCub);

            List<string> fullViolations = CompetitiveLegitimacy.ValidateDeployedTeam(harness.Session, [firstChar.Id]);
            AssertEqual(true, fullViolations.Any(v => v.Contains("equip", StringComparison.OrdinalIgnoreCase)), "ValidateDeployedTeam flags over-cap equip");
            AssertEqual(true, fullViolations.Any(v => v.Contains("CUB", StringComparison.OrdinalIgnoreCase)), "ValidateDeployedTeam flags over-cap CUB");

            // PPC soft-gate: multi-stage validation suppresses total publish even when the over-cap construct
            // is only on a lower-scoring stage (not in the top-3 display thumbnail), and publishes once sanitized.
            var ppcState = localPlayer.SimulatedBattlefield;
            int savedBossAct = ppcState.BossActivityNo;
            int savedBossLv = ppcState.BossLevelType;
            int savedBossTotal = ppcState.BossTotalScore;
            int savedBossNormalTaint = ppcState.BossNormalTaintedActivityNo;
            var savedBossList = ppcState.BossList.ToList();
            var savedBossStages = ppcState.BossStageRecords.ToList();
            var bossLogin = BossModule.BuildLoginData(localPlayer);
            int liveBossAct = bossLogin.FubenBossSingleData.ActivityNo;
            var ppcSections = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.fuben.bosssingle.BossSingleSectionTable>();
            var activePpcSection = ppcSections.First(s => s.SectionId == ppcState.BossList[0] && s.AfreshId == bossLogin.FubenBossSingleData.AfreshId);
            int ppcStageHigh = activePpcSection.StageId[0];
            int ppcStageLow = activePpcSection.StageId[1];
            // Add 3 clean constructs on the higher-scoring stage so the top-3 display thumbnail is entirely clean,
            // proving CollectAllRankCharacterIds still catches over-cap firstChar on the lower-scoring stage.
            var allCharRows = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.character.CharacterTable>();
            var allQualRows = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.character.quality.CharacterQualityTable>();
            List<CharacterData> tempCleanChars = [];
            foreach (var cr in allCharRows.Where(c => c.Id != firstCharId && Character.IsOwnableCharacter((uint)c.Id) && !harness.Session.character.Characters.Any(x => x.Id == (uint)c.Id)).Take(3))
            {
                int q = allQualRows.First(r => r.CharacterId == cr.Id).Quality;
                var ch = new CharacterData { Id = (uint)cr.Id, Level = 80, Quality = q, Grade = 1, SkillList = [] };
                harness.Session.character.Characters.Add(ch);
                tempCleanChars.Add(ch);
            }
            List<int> cleanIds = tempCleanChars.Select(c => checked((int)c.Id)).ToList();
            ppcState.BossActivityNo = liveBossAct;
            ppcState.BossNormalTaintedActivityNo = 0;
            ppcState.BossStageRecords =
            [
                new BossSingleStageRecordState { StageId = ppcStageHigh, Score = 120_000, MaxScore = 120_000, Characters = cleanIds, MaxCharacters = cleanIds },
                new BossSingleStageRecordState { StageId = ppcStageLow, Score = 80_000, MaxScore = 80_000, Characters = [firstCharId], MaxCharacters = [firstCharId] }
            ];
            while (P2PBridge.TryDequeueOutboundCommandForTests(out _)) { }
            BossModule.PublishCurrentScoresIfEligible(harness.Session);
            AssertEqual(false, P2PBridge.TryDequeueOutboundCommandForTests(out _), "over-cap construct on lower-scoring PPC stage suppresses total P2P publish");

            // /p2p sanitize clamps over-cap character, equip, and CUB back within authoritative limits.
            string sanitizeMsg = string.Empty;
            try { new P2PCommand(harness.Session, ["sanitize"]).Execute(); }
            catch (CommandMessageCallbackException ex) { sanitizeMsg = ex.Message; }
            AssertEqual(true, sanitizeMsg.Contains("Sanitized", StringComparison.OrdinalIgnoreCase), "/p2p sanitize reports clamped fields");
            AssertEqual(0, CompetitiveLegitimacy.ValidateDeployedTeam(harness.Session, [firstChar.Id]).Count, "sanitized construct/equip/CUB passes ValidateDeployedTeam");
            string checkCleanMsg = string.Empty;
            try { new P2PCommand(harness.Session, ["check"]).Execute(); }
            catch (CommandMessageCallbackException ex) { checkCleanMsg = ex.Message; }
            AssertEqual(true, checkCleanMsg.Contains("within authoritative game limits", StringComparison.OrdinalIgnoreCase), "/p2p check reports clean after sanitize");

            // Positive control: once sanitized, the exact same PPC state now publishes to P2P!
            while (P2PBridge.TryDequeueOutboundCommandForTests(out _)) { }
            BossModule.PublishCurrentScoresIfEligible(harness.Session);
            AssertEqual(true, P2PBridge.TryDequeueOutboundCommandForTests(out string? ppcPubCmd) && ppcPubCmd!.Contains("publish_score"), "sanitized PPC state publishes to P2P (positive control)");

            // Regression checks:
            // 1) Low out-of-range Grade / CUB Quality / CUB BreakThrough clamp to minimum valid entry (never upgraded to max).
            int origGrade = firstChar.Grade;
            firstChar.Grade = 0;
            testCub.Quality = 0;
            testCub.BreakThrough = -1;
            CompetitiveLegitimacy.SanitizeAccount(harness.Session, out _, out _, out _);
            AssertEqual(PlayerBuild.Grades(firstChar)[0], firstChar.Grade, "invalid-low character Grade clamps to min");
            AssertEqual(PartnerBuild.Qualities(testCub.TemplateId)[0].Quality, testCub.Quality, "invalid-low CUB Quality clamps to min");
            AssertEqual(PartnerBuild.BreakThroughs(testCub.TemplateId)[0].BreakTimes, testCub.BreakThrough, "invalid-low CUB BreakThrough clamps to min");
            firstChar.Grade = origGrade;

            // 2) Legitimate 5-star weapon resonance from any AttribPoolId ([5, 8, 9]) and borrowed Lv 7 harmonized weapon are NOT flagged or stripped.
            var allEquipRows = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.equip.EquipTable>();
            var allResRows = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.equip.EquipResonanceTable>();
            var allAttribPools = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.attrib.AttribPoolTable>();
            var firstCharRow = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.character.CharacterTable>().Single(c => c.Id == firstCharId);
            var fiveStarWeapon = allEquipRows.First(e => e.Site == 0 && e.Quality == 5 && e.Type == firstCharRow.EquipType && (e.CharacterType == 0 || e.CharacterType == firstCharRow.Type));
            var fiveStarRes = allResRows.First(r => r.Id == fiveStarWeapon.Id);
            int pool2Entry = allAttribPools.First(p => p.PoolId == fiveStarRes.AttribPoolId[1]).Id;
            var savedEquipsForChar = harness.Session.character.Equips.Where(e => e.CharacterId == firstCharId).ToList();
            foreach (var eq in savedEquipsForChar) eq.CharacterId = 0;
            EquipData legit5Weapon = new EquipData
            {
                Id = 990_002,
                TemplateId = (uint)fiveStarWeapon.Id,
                CharacterId = firstCharId,
                Level = 1,
                Breakthrough = 0,
                ResonanceInfo = [new ResonanceInfo { Slot = 1, Type = EquipResonanceType.Attrib, CharacterId = 0, TemplateId = pool2Entry }]
            };
            harness.Session.character.Equips.Add(legit5Weapon);
            AssertEqual(0, CompetitiveLegitimacy.ValidateDeployedTeam(harness.Session, [firstChar.Id]).Count, "legit 5* weapon union-pool resonance has 0 violations");
            CompetitiveLegitimacy.SanitizeAccount(harness.Session, out _, out _, out _);
            AssertEqual(1, legit5Weapon.ResonanceInfo.Count, "/p2p sanitize preserves legit 5* weapon resonance");
            harness.Session.character.Equips.Remove(legit5Weapon);

            // Harmonized Lv 7 weapon (CharacterId-gated rows 2..7): MaxWeaponOverrunLevel returns full Lv 7 regardless of wearer,
            // and validator + /p2p sanitize accept and preserve Lv 7 without downgrading.
            var allOverrunRows = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.equip.WeaponOverrunTable>();
            var lv7Overrun = allOverrunRows.Where(r => r.Level >= 2 && r.CharacterId > 0).OrderByDescending(r => r.Level).First();
            AssertEqual(lv7Overrun.Level, PlayerBuild.MaxWeaponOverrunLevel((uint)lv7Overrun.WeaponId), "MaxWeaponOverrunLevel returns full harmonized level regardless of wearer");
            var lv7EquipRow = allEquipRows.Single(e => e.Id == lv7Overrun.WeaponId);
            var sigCharRow = allCharRows.Single(c => c.Id == lv7Overrun.CharacterId);
            var sigChar = harness.Session.character.Characters.FirstOrDefault(c => c.Id == (uint)sigCharRow.Id);
            bool addedSigChar = false;
            if (sigChar is null)
            {
                int sigQuality = allQualRows.First(q => q.CharacterId == sigCharRow.Id).Quality;
                sigChar = new CharacterData
                {
                    Id = (uint)sigCharRow.Id,
                    Level = 80,
                    Quality = sigQuality,
                    Grade = 1,
                    SkillList = []
                };
                harness.Session.character.Characters.Add(sigChar);
                addedSigChar = true;
            }
            int lv7MaxBt = PlayerBuild.MaxBreakthrough((uint)lv7EquipRow.Id);
            int lv7MaxLv = Character.ResolveEquipBreakThrough((uint)lv7EquipRow.Id, lv7MaxBt)!.LevelLimit;
            EquipData harmonizedWeapon = new EquipData
            {
                Id = 990_003,
                TemplateId = (uint)lv7EquipRow.Id,
                CharacterId = sigCharRow.Id,
                Level = lv7MaxLv,
                Breakthrough = lv7MaxBt,
                WeaponOverrunData = new WeaponOverrunData { Level = lv7Overrun.Level, ChoseSuit = 1 }
            };
            var sigOldWeapons = harness.Session.character.Equips.Where(e => e.CharacterId == sigCharRow.Id).ToList();
            foreach (var eq in sigOldWeapons) eq.CharacterId = 0;
            harness.Session.character.Equips.Add(harmonizedWeapon);
            AssertEqual(0, CompetitiveLegitimacy.ValidateDeployedTeam(harness.Session, [sigChar.Id]).Count, "Lv7 harmonized weapon has 0 violations");
            CompetitiveLegitimacy.SanitizeAccount(harness.Session, out _, out _, out _);
            AssertEqual(lv7Overrun.Level, harmonizedWeapon.WeaponOverrunData.Level, "/p2p sanitize preserves Lv7 harmonized weapon level");
            harness.Session.character.Equips.Remove(harmonizedWeapon);
            foreach (var eq in sigOldWeapons) eq.CharacterId = sigCharRow.Id;
            if (addedSigChar) harness.Session.character.Characters.Remove(sigChar);
            foreach (var eq in savedEquipsForChar) eq.CharacterId = firstCharId;

            ppcState.BossActivityNo = savedBossAct;
            ppcState.BossLevelType = savedBossLv;
            ppcState.BossTotalScore = savedBossTotal;
            ppcState.BossNormalTaintedActivityNo = savedBossNormalTaint;
            ppcState.BossList = savedBossList;
            ppcState.BossStageRecords = savedBossStages;

            // Restore fixture state cleanly.
            foreach (var tc in tempCleanChars) harness.Session.character.Characters.Remove(tc);
            harness.Session.character.Partners.Remove(testCub);
            if (testEquip.Id == 990_001)
                harness.Session.character.Equips.Remove(testEquip);
            else
            {
                testEquip.Level = origEquipLevel;
                testEquip.Breakthrough = origEquipBt;
            }
            firstChar.Level = origCharLevel;
            firstChar.SkillList[0].Level = origSkillLevel;
            firstChar.Quality = origQuality;
            P2PBridge.SetConnectedForTests(false);

            InvokeRegisteredRequestHandler(nameof(ArenaChallengeGetRankRequest), harness.Session, 79_001,
                new ArenaChallengeGetRankRequest { ChallengeId = challenge.ChallengeId });
            ArenaChallengeGetRankResponse wzRank = ReadResponsePayload<ArenaChallengeGetRankResponse>(
                harness, 79_001, nameof(ArenaChallengeGetRankResponse), "WZ rank with lineups", maxPacketsToRead: 8);
            AssertEqual(false, wzRank.Rank.RankPlayer.Any(p => p.PlayerId is 1300000901L or 1300000902L or 1300000903L or 1300000904L), "spoofed WZ scores excluded from ChallengeGetRank");
            AssertEqual(1, wzRank.Rank.RankPlayer.FindIndex(p => p.PlayerId == remoteUid) + 1, "legit peer ranks #1 when spoofed #1 is rejected");
            InvokeRegisteredRequestHandler("GroupMemberRequest", harness.Session, 79_002, new Dictionary<string, object>());
            GroupMemberResponse wzGroup = ReadResponsePayload<GroupMemberResponse>(
                harness, 79_002, nameof(GroupMemberResponse), "WZ group filters spoofed scores", maxPacketsToRead: 8);
            AssertEqual(false, wzGroup.GroupPlayerList.Select(r => Newtonsoft.Json.Linq.JObject.FromObject(r)).Any(r => r.Value<long>("Id") is 1300000901L or 1300000902L or 1300000903L or 1300000904L), "spoofed WZ scores excluded from GroupMemberList");
            var remoteRow = wzRank.Rank.RankPlayer.Single(p => p.PlayerId == remoteUid);
            AssertEqual($"{P2PBridge.GmTagPrefix}reiserFS", remoteRow.Name, "WZ remote row keeps verified GM tag");
            AssertEqual(1, remoteRow.CharacterRecords.Count, "WZ remote row has CharacterRecords");
            AssertEqual(888000, remoteRow.CharacterRecords[0].Point, "WZ remote lineup point");
            AssertEqual(2, remoteRow.CharacterRecords[0].SelectEnvironment, "WZ remote lineup environment");
            AssertEqual(1021001, remoteRow.CharacterRecords[0].CharacterList[0], "WZ remote lineup char 0");
            AssertEqual(7800, remoteRow.CharacterRecords[0].AbilityList[0], "WZ remote lineup ability 0");
            AssertEqual(16010000, remoteRow.CharacterRecords[0].PartnerList[0], "WZ remote lineup partner 0");
            AssertEqual(111, remoteRow.CharacterRecords[0].CharacterHeadInfoList[0].HeadFashionId, "WZ remote lineup head fashion");
            var localRow = wzRank.Rank.RankPlayer.Single(p => p.PlayerId == localPlayer.PlayerData.Id);
            AssertEqual(1, localRow.CharacterRecords.Count, "WZ local row has CharacterRecords");
            AssertEqual(firstCharId, localRow.CharacterRecords[0].CharacterList[0], "WZ local row lineup char 0");

            // --- Part B: Full Remote Profile & Showcase Sync + Privacy ---
            localPlayer.PlayerData.Birthday = new AscNet.Common.MsgPack.Birthday { Mon = 5, Day = 12 };
            localPlayer.PlayerData.AppearanceSettingInfo = new AppearanceSettingInfo
            {
                TitleType = 1,
                CharacterType = 2, // friends only
                FashionType = 3,   // hidden
                WeaponFashionType = 1,
                DormitoryType = 1,
                DormitoryId = 1
            };
            localPlayer.Social.Friends[friendUid] = 1_700_000_000;
            localPlayer.UnlockedMedals = [new AscNet.Common.Database.MedalUnlockState { Id = 1001, Time = 1_700_000_000, KeepTime = 0 }];
            localPlayer.GatherRewards = [11, 22, 33];
            localPlayer.AssistCharacterId = (int)firstChar.Id;
            localPlayer.Dorm.Rooms = [new AscNet.Common.Database.PlayerDormRoom { Id = 1, Name = "MainDorm" }];

            // Stranger: characters (friend-only) and fashions (hidden) return 20037002; weapon_fashions (public) succeeds.
            var (strangerCharCode, _) = ProfileModule.BuildLocalShowcasePayload(harness.Session, 1300000999u, "characters", 0);
            AssertEqual(20037002, strangerCharCode, "friend-only characters hidden from stranger");
            var (strangerFashionCode, _) = ProfileModule.BuildLocalShowcasePayload(harness.Session, 1300000999u, "fashions", 0);
            AssertEqual(20037002, strangerFashionCode, "hidden fashions rejected");
            var (strangerWeaponCode, _) = ProfileModule.BuildLocalShowcasePayload(harness.Session, 1300000999u, "weapon_fashions", 0);
            AssertEqual(0, strangerWeaponCode, "public weapon_fashions allowed");

            // Friend: characters & character_info succeed with computed Ability and compact skill lists on list endpoint.
            var (friendCharsCode, friendCharsJson) = ProfileModule.BuildLocalShowcasePayload(harness.Session, friendUid, "characters", 0);
            AssertEqual(0, friendCharsCode, "friend can fetch characters");
            AssertEqual(true, System.Text.Encoding.UTF8.GetByteCount(friendCharsJson) < 50_000, "compact characters payload under 50KB");
            var parsedChars = Newtonsoft.Json.JsonConvert.DeserializeObject<QueryPlayerCharacterListResponse>(friendCharsJson)!;
            AssertEqual(true, parsedChars.CharacterShows.Count > 0, "friend characters non-empty");
            AssertEqual(0, parsedChars.CharacterShows[0].SkillList.Count, "characters list stays compact");

            var (friendInfoCode, friendInfoJson) = ProfileModule.BuildLocalShowcasePayload(harness.Session, friendUid, "character_info", firstChar.Id);
            AssertEqual(0, friendInfoCode, "friend can fetch character_info");
            var parsedInfo = Newtonsoft.Json.JsonConvert.DeserializeObject<QueryCharacterInfoResponse>(friendInfoJson)!;
            AssertEqual(firstChar.Id, parsedInfo.CharacterData!.Id, "character_info returns requested character");

            // Detail merges full stats while preserving verified GM tag and sanitizing Dorm/Guild strings.
            var (detailCode, detailJson) = ProfileModule.BuildLocalShowcasePayload(harness.Session, friendUid, "detail", 0);
            AssertEqual(0, detailCode, "detail showcase succeeds");
            P2PBridge.HandleEventLine($$"""{"event":"peer_profile","peer_id":"{{remotePeer}}","uid":{{remoteUid}},"online":true,"profile":{"name":"<color=red>reiserFS</color>","level":120,"sign":"<b>Hi</b>","guild_name":"<size=9>Loop</size>"} }""");
            AssertEqual(true, P2PBridge.TryGetPeerRecord(remoteUid, out var remotePeerRec), "remote GM peer record exists");
            var merged = ProfileModule.MergeRemoteDetail(remotePeerRec, detailJson);
            AssertEqual((long)remoteUid, merged["Id"], "merged detail preserves remote UID");
            AssertEqual($"{P2PBridge.GmTagPrefix}reiserFS", merged["Name"], "merged detail preserves verified GM tag");
            AssertEqual("Hi", merged["Sign"], "merged detail keeps sanitized sign");
            var mergedGather = merged["GatherIds"] as List<long>;
            AssertEqual(3, mergedGather?.Count ?? 0, "merged detail includes GatherIds");
            var mergedMedals = merged["MedalInfos"] as List<NotifyMedalData.NotifyMedalDataMedalInfo>;
            AssertEqual(1, mergedMedals?.Count ?? 0, "merged detail includes MedalInfos");
            var mergedDorm = merged["DormDetail"] as Dictionary<string, object>;
            AssertEqual("MainDorm", mergedDorm?["DormitoryName"], "merged detail includes DormDetail");
            var mergedBirthday = merged["Birthday"] as AscNet.Common.MsgPack.Birthday;
            AssertEqual(5L, mergedBirthday?.Mon, "merged detail preserves Birthday.Mon");
            AssertEqual(12L, mergedBirthday?.Day, "merged detail preserves Birthday.Day");

            // Live loopback RPC flow: full MessagePack handler round-trip for all showcase endpoints.
            var origCharsList = harness.Session.character.Characters.ToList();
            var origEquipsList = harness.Session.character.Equips.ToList();
            var origScoreTitles = harness.Session.character.ScoreTitles.ToList();
            var origAssignChapters = localPlayer.Assign.Chapters.ToList();
            var origWalls = localPlayer.Profile.Walls.ToList();
            var origDecorations = localPlayer.Profile.UnlockedDecorationIds.ToList();
            var origHideCollection = localPlayer.Profile.HideCollection;
            var origFashionType = localPlayer.PlayerData.AppearanceSettingInfo.FashionType;

            P2PBridge.HandleEventLine($$"""{"event":"ready","node_id":"{{new string('d', 64)}}","synthetic_uid":1200000600}""");
            P2PBridge.SetConnectedForTests(true);
            origSessions[sessionKey] = harness.Session;
            // Reply synchronously on a background watcher whenever get_profile_showcase is enqueued.
            int outboundShowcaseCalls = 0;
            bool forceTransientError = false;
            string? forcedPayloadOverride = null;
            using var watcherCts = new CancellationTokenSource();
            Task watcher = Task.Run(async () =>
            {
                try
                {
                    while (!watcherCts.IsCancellationRequested)
                    {
                        if (P2PBridge.TryDequeueOutboundCommandForTests(out string cmd))
                        {
                            var j = Newtonsoft.Json.Linq.JObject.Parse(cmd);
                            if (j.Value<string>("op") == "get_profile_showcase")
                            {
                                Interlocked.Increment(ref outboundShowcaseCalls);
                                string reqId = j.Value<string>("request_id")!;
                                string sec = j.Value<string>("section")!;
                                long cid = j.Value<long>("character_id");
                                (int c, string js) = forceTransientError
                                    ? (ProfileModule.ShowcaseTransientErrorCode, string.Empty)
                                    : forcedPayloadOverride is not null
                                        ? (0, forcedPayloadOverride)
                                        : ProfileModule.BuildLocalShowcasePayload(harness.Session, friendUid, sec, cid);
                                P2PBridge.HandleEventLine(Newtonsoft.Json.JsonConvert.SerializeObject(new
                                {
                                    @event = "profile_showcase_response",
                                    request_id = reqId,
                                    from_peer = remotePeer,
                                    from_uid = remoteUid,
                                    section = sec,
                                    character_id = cid,
                                    code = c,
                                    payload_json = js
                                }));
                            }
                        }
                        else
                        {
                            await Task.Delay(5, watcherCts.Token).ConfigureAwait(false);
                        }
                    }
                }
                catch (OperationCanceledException) { }
            }, watcherCts.Token);
            try
            {
                // Ensure read-only showcase build does NOT mutate Walls or UnlockedDecorationIds when empty.
                localPlayer.Profile.HideCollection = false;
                localPlayer.Profile.Walls = [];
                localPlayer.Profile.UnlockedDecorationIds = [];
                var (roTitleCode, _) = ProfileModule.BuildLocalShowcasePayload(harness.Session, friendUid, "titles", 0);
                AssertEqual(0, roTitleCode, "read-only titles showcase succeeds");
                AssertEqual(0, localPlayer.Profile.Walls.Count, "read-only titles does not mutate Walls");
                AssertEqual(0, localPlayer.Profile.UnlockedDecorationIds.Count, "read-only titles does not mutate UnlockedDecorationIds");

                // Seed nested dynamic/object fields to verify MessagePack round-trip (no JObject leaks).
                var awakeIds = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.equip.EquipAwakeTable>()
                    .Select(r => r.Id)
                    .ToHashSet();
                uint realEquipTemplateId = checked((uint)AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.equip.EquipBreakThroughTable>()
                    .First(r => r.Times == 0 && awakeIds.Contains(r.EquipId)).EquipId);
                localPlayer.Assign.Chapters = [new AscNet.Common.Database.AssignChapterState { ChapterId = 1, CharacterId = firstChar.Id, IsGetReward = true }];
                harness.Session.character.Equips.Add(new EquipData
                {
                    Id = 999_001u,
                    TemplateId = realEquipTemplateId,
                    CharacterId = firstCharId,
                    Level = 1,
                    AwakeSlotList = [1]
                });
                harness.Session.character.ScoreTitles =
                [
                    new NotifyScoreTitleData.NotifyScoreTitleDataTitleInfo
                    {
                        Id = 1001u,
                        Quality = 3,
                        Score = 50,
                        ExpandInfo = new Dictionary<string, object> { ["Note"] = "test" }
                    }
                ];
                localPlayer.Profile.Walls =
                [
                    new ProfileWall
                    {
                        Id = 1,
                        IsShow = true,
                        CollectionSetInfos = [new ProfileCollectionPlacement { Id = 1001u, SizeId = 3, X = 0, Y = 0 }]
                    }
                ];
                localPlayer.PlayerData.AppearanceSettingInfo.FashionType = 1;

                InvokeRegisteredRequestHandler(nameof(QueryPlayerDetailRequest), harness.Session, 79_002,
                    new QueryPlayerDetailRequest { PlayerId = remoteUid });
                var detailRsp = ReadResponsePayload<QueryPlayerDetailResponse>(
                    harness, 79_002, nameof(QueryPlayerDetailResponse), "remote QueryPlayerDetailResponse", maxPacketsToRead: 8);
                AssertEqual(0, detailRsp.Code, "remote detail code");
                AssertEqual($"{P2PBridge.GmTagPrefix}reiserFS", detailRsp.Detail?["Name"]?.ToString(), "remote detail keeps GM tag");

                InvokeRegisteredRequestHandler("QueryPlayerCharacterListRequest", harness.Session, 79_003,
                    new ProfilePlayerRequest { PlayerId = remoteUid });
                var charsRsp = ReadResponsePayload<QueryPlayerCharacterListResponse>(
                    harness, 79_003, nameof(QueryPlayerCharacterListResponse), "remote QueryPlayerCharacterListResponse", maxPacketsToRead: 8);
                AssertEqual(0, charsRsp.Code, "remote characters code");
                AssertEqual(true, charsRsp.CharacterShows.Count > 0, "remote characters populated");

                InvokeRegisteredRequestHandler("QueryPlayerFashionRequest", harness.Session, 79_004,
                    new ProfilePlayerRequest { PlayerId = remoteUid });
                var fashionRsp = ReadResponsePayload<QueryPlayerFashionResponse>(
                    harness, 79_004, nameof(QueryPlayerFashionResponse), "remote QueryPlayerFashionResponse", maxPacketsToRead: 8);
                AssertEqual(0, fashionRsp.Code, "remote fashions code");

                InvokeRegisteredRequestHandler("QueryPlayerWeaponFashionRequest", harness.Session, 79_005,
                    new ProfilePlayerRequest { PlayerId = remoteUid });
                var weaponFashionRsp = ReadResponsePayload<QueryPlayerWeaponFashionResponse>(
                    harness, 79_005, nameof(QueryPlayerWeaponFashionResponse), "remote QueryPlayerWeaponFashionResponse", maxPacketsToRead: 8);
                AssertEqual(0, weaponFashionRsp.Code, "remote weapon fashions code");

                InvokeRegisteredRequestHandler("QueryPlayerTitleRequest", harness.Session, 79_006,
                    new ProfilePlayerRequest { PlayerId = remoteUid });
                var titleRsp = ReadResponsePayload<QueryPlayerTitleResponse>(
                    harness, 79_006, nameof(QueryPlayerTitleResponse), "remote QueryPlayerTitleResponse", maxPacketsToRead: 8);
                AssertEqual(0, titleRsp.Code, "remote titles code");
                AssertEqual(1, titleRsp.Titles.Count, "remote titles populated");
                AssertEqual(1, titleRsp.Walls.Count, "remote walls populated");

                InvokeRegisteredRequestHandler("QueryCharacterInfoRequest", harness.Session, 79_007,
                    new ProfilePlayerRequest { PlayerId = remoteUid, CharacterId = firstChar.Id });
                var charInfoRsp = ReadResponsePayload<QueryCharacterInfoResponse>(
                    harness, 79_007, nameof(QueryCharacterInfoResponse), "remote QueryCharacterInfoResponse", maxPacketsToRead: 8);
                AssertEqual(0, charInfoRsp.Code, "remote character_info code");
                AssertEqual(1, charInfoRsp.AssignChapterRecords.Count, "remote AssignChapterRecords round-tripped");
                AssertEqual(true, charInfoRsp.EquipData.Any(e => e.Id == 999_001u), "remote EquipData round-tripped");

                // Endgame roster (135 constructs) compacts and fits under 58KB.
                for (int i = 0; i < 135; i++)
                {
                    harness.Session.character.Characters.Add(new CharacterData
                    {
                        Id = firstChar.Id,
                        Level = 80,
                        Quality = 6,
                        Star = 4,
                        Grade = 5,
                        Ability = 7000 + i
                    });
                }
                var (endgameCode, endgameJson) = ProfileModule.BuildLocalShowcasePayload(harness.Session, friendUid, "characters", 0);
                AssertEqual(0, endgameCode, "endgame 135-construct roster succeeds");
                AssertEqual(true, System.Text.Encoding.UTF8.GetByteCount(endgameJson) <= 58_000, "endgame roster <= 58KB");
                var endgameParsed = Newtonsoft.Json.JsonConvert.DeserializeObject<QueryPlayerCharacterListResponse>(endgameJson)!;
                AssertEqual(true, endgameParsed.CharacterShows.Count > 0, "endgame roster non-empty");

                // Transient error (-1) is NOT cached in ShowcaseCache.
                forceTransientError = true;
                int beforeCalls = Volatile.Read(ref outboundShowcaseCalls);
                bool ok1 = P2PBridge.TryFetchRemoteShowcase(remoteUid, "character_info", 999_999L, out int errCode1, out _);
                AssertEqual(true, ok1, "transient showcase reply received 1");
                AssertEqual(ProfileModule.ShowcaseTransientErrorCode, errCode1, "transient showcase code -1 on call 1");
                bool ok2 = P2PBridge.TryFetchRemoteShowcase(remoteUid, "character_info", 999_999L, out int errCode2, out _);
                AssertEqual(true, ok2, "transient showcase reply received 2");
                AssertEqual(ProfileModule.ShowcaseTransientErrorCode, errCode2, "transient showcase code -1 on call 2");
                AssertEqual(beforeCalls + 2, Volatile.Read(ref outboundShowcaseCalls), "transient error was not cached");

                // Inner {"Code":-1} cannot leak through an outer code=0 showcase response.
                forceTransientError = false;
                forcedPayloadOverride = "{\"Code\":-1}";
                InvokeRegisteredRequestHandler("QueryCharacterInfoRequest", harness.Session, 79_008,
                    new ProfilePlayerRequest { PlayerId = remoteUid, CharacterId = 888_888L });
                var spoofedCodeRsp = ReadResponsePayload<QueryCharacterInfoResponse>(
                    harness, 79_008, nameof(QueryCharacterInfoResponse), "spoofed inner code response", maxPacketsToRead: 8);
                AssertEqual(0, spoofedCodeRsp.Code, "inner Code=-1 overridden to 0");
                forcedPayloadOverride = null;

                // Unsupported JSON primitives (BigInteger) normalize to null and serialize cleanly via MessagePack.
                var bigTitleRsp = Newtonsoft.Json.JsonConvert.DeserializeObject<QueryPlayerTitleResponse>(
                    "{\"Titles\":[{\"Id\":1,\"ExpandInfo\":{\"Note\":999999999999999999999999999999}}]}")!;
                ProfileModule.SanitizeRemoteTitleResponse(bigTitleRsp);
                byte[] bigTitleBytes = MessagePack.MessagePackSerializer.Serialize(bigTitleRsp);
                AssertEqual(true, bigTitleBytes.Length > 0, "BigInteger ExpandInfo serialized safely via MessagePack");
                var expandDict = bigTitleRsp.Titles[0].ExpandInfo as Dictionary<string, object?>;
                AssertEqual((object?)null, expandDict?["Note"], "BigInteger normalized to null");
            }
            finally
            {
                watcherCts.Cancel();
                try { watcher.Wait(500); } catch { }
                harness.Session.character.Characters = origCharsList;
                harness.Session.character.Equips = origEquipsList;
                harness.Session.character.ScoreTitles = origScoreTitles;
                localPlayer.Assign.Chapters = origAssignChapters;
                localPlayer.Profile.Walls = origWalls;
                localPlayer.Profile.UnlockedDecorationIds = origDecorations;
                localPlayer.Profile.HideCollection = origHideCollection;
                localPlayer.PlayerData.AppearanceSettingInfo.FashionType = origFashionType;
            }
        }
        finally
        {
            origSessions.TryRemove(sessionKey, out _);
            localPlayer.SimulatedBattlefield = origSimState;
            localPlayer.PlayerData.AppearanceSettingInfo = origSetting;
            localPlayer.PlayerData.AppearanceShowType = origShowType;
            localPlayer.PlayerData.ShowCharacters = origShowChars;
            localPlayer.UnlockedMedals = origMedals;
            localPlayer.GatherRewards = origGather;
            localPlayer.MissionProgress.ClaimedTaskIds = origClaimed;
            localPlayer.PlayerData.Birthday = origBirthday;
            localPlayer.AssistCharacterId = origAssist;
            localPlayer.Dorm.Rooms = origDormRooms;
            localPlayer.Social.Friends.Remove(friendUid);
            P2PBridge.ResetForTests();
            AscNet.GameServer.PacketFactory.ReqHandlers.Clear();
            foreach (var kvp in origHandlers)
                AscNet.GameServer.PacketFactory.ReqHandlers.Add(kvp.Key, kvp.Value);
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", origP2PEnv);
        }
    }

    private static void ValidateP2PGuildInvitesAndMentorRecommend(
        LoopbackSessionHarness harness,
        AscNet.Common.Database.Player localPlayer,
        string verifiedGmNodeId)
    {
        string? origP2PEnv = Environment.GetEnvironmentVariable("ASCNET_P2P_ENABLED");
        var origHandlers = new Dictionary<string, AscNet.GameServer.RequestPacketHandlerDelegate>(AscNet.GameServer.PacketFactory.ReqHandlers);
        var origGuildCollection = AscNet.Common.Database.Guild.collection;
        var origPlayerCollection = AscNet.Common.Database.Player.collection;
        var origInventoryCollection = AscNet.Common.Database.Inventory.collection;
        var origCharacterCollection = AscNet.Common.Database.Character.collection;
        var origStageCollection = AscNet.Common.Database.Stage.collection;
        var origSessions = AscNet.GameServer.Server.Instance.Sessions;
        var origLevel = localPlayer.PlayerData.Level;
        var origMentor = localPlayer.Mentor;
        var origGuildState = localPlayer.GuildState;
        string sessionKey = $"p2p-invite-test-{Guid.NewGuid():N}";
        string testDbName = $"asc_net_test_p2p_invite_{Guid.NewGuid():N}";
        var client = origGuildCollection.Database.Client;
        var testDb = client.GetDatabase(testDbName);
        AscNet.Common.Database.Guild.collection = testDb.GetCollection<AscNet.Common.Database.Guild>("guilds");
        AscNet.Common.Database.Player.collection = testDb.GetCollection<AscNet.Common.Database.Player>("players");
        AscNet.Common.Database.Inventory.collection = testDb.GetCollection<AscNet.Common.Database.Inventory>("inventories");
        AscNet.Common.Database.Character.collection = testDb.GetCollection<AscNet.Common.Database.Character>("characters");
        AscNet.Common.Database.Stage.collection = testDb.GetCollection<AscNet.Common.Database.Stage>("stages");

        try
        {
            DrainPushes(harness, "drain prior test pushes");
            P2PBridge.ResetForTests();
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
            P2PBridge.HandleEventLine($$"""{"event":"ready","node_id":"{{new string('e', 64)}}","synthetic_uid":1200000700}""");
            P2PBridge.SetConnectedForTests(true);
            AscNet.GameServer.PacketFactory.ReqHandlers.Clear();
            AscNet.GameServer.PacketFactory.LoadPacketHandlers();
            origSessions[sessionKey] = harness.Session;
            localPlayer.PlayerData.Level = 120;
            localPlayer.GuildState = new();
            localPlayer.Mentor = new AscNet.Common.Database.MentorState { PlayerType = MentorModule.TypeTeacher };
            AscNet.Common.Database.Player.collection.InsertOne(localPlayer);
            AscNet.Common.Database.Inventory.collection.InsertOne(harness.Session.inventory);
            AscNet.Common.Database.Character.collection.InsertOne(harness.Session.character);
            AscNet.Common.Database.Stage.collection.InsertOne(harness.Session.stage);

            string localNode = P2PBridge.NodeId!;
            const uint hostSourceGuildId = 10_000_077u;
            string hostedKey = $"{localNode}:{hostSourceGuildId}";
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var hostedGuild = new AscNet.Common.Database.Guild
            {
                Id = hostSourceGuildId,
                Name = "HostSquad",
                IconId = 1,
                Level = 3,
                LeaderId = localPlayer.PlayerData.Id,
                Option = 2,
                MinLevel = 1,
                CreatedAt = now,
                Active = true,
                MemberIds = [localPlayer.PlayerData.Id],
                Members = new() { [localPlayer.PlayerData.Id] = new AscNet.Common.Database.GuildMemberState { Rank = 1, JoinedAt = now } }
            };
            AscNet.Common.Database.Guild.collection.InsertOne(hostedGuild);
            GuildModule.SetMembershipCache(localPlayer.PlayerData.Id, hostedGuild.Id);

            string eligiblePeer = new string('a', 64);
            string guildedPeer = new string('b', 64);
            string studentPeer = new string('c', 64);
            const uint eligibleUid = 1300000701u;
            const uint guildedUid = 1300000702u;
            const uint studentUid = 1300000703u;
            P2PBridge.HandleEventLine($$"""{"event":"peer_profile","peer_id":"{{eligiblePeer}}","uid":{{eligibleUid}},"online":true,"profile":{"name":"FreePeer","level":120,"guild_name":""} }""");
            P2PBridge.HandleEventLine($$"""{"event":"peer_profile","peer_id":"{{guildedPeer}}","uid":{{guildedUid}},"online":true,"profile":{"name":"TakenPeer","level":120,"guild_name":"OtherGuild"} }""");
            P2PBridge.HandleEventLine($$"""{"event":"peer_profile","peer_id":"{{studentPeer}}","uid":{{studentUid}},"online":true,"profile":{"name":"JuniorPeer","level":45,"guild_name":""} }""");

            // 1. GuildRecruitRecommendRequest surfaces guildless peers and excludes taken peers.
            InvokeRegisteredRequestHandler("GuildRecruitRecommendRequest", harness.Session, 80_001,
                new GuildRecruitRecommendRequest { PageNo = 1 });
            var recRsp = ReadResponsePayload<GuildRecruitRecommendResponse>(
                harness, 80_001, nameof(GuildRecruitRecommendResponse), "guild recruit recommend", maxPacketsToRead: 8);
            AssertEqual(0, recRsp.Code, "guild recruit recommend code");
            AssertEqual(true, recRsp.RecommendData.Any(p => p.PlayerId == eligibleUid), "guildless peer recommended");
            AssertEqual(false, recRsp.RecommendData.Any(p => p.PlayerId == guildedUid), "guilded peer excluded");

            // 2. GuildRecruitRequest persists P2PInvites, emits send_guild_invite, and hides invited peer from recommend.
            while (P2PBridge.TryDequeueOutboundCommandForTests(out _)) { }
            InvokeRegisteredRequestHandler("GuildRecruitRequest", harness.Session, 80_002,
                new GuildRecruitRequest { PlayId = eligibleUid });
            var invRsp = ReadResponsePayload<GuildRecruitResponse>(
                harness, 80_002, nameof(GuildRecruitResponse), "guild recruit invite", maxPacketsToRead: 8);
            AssertEqual(0, invRsp.Code, "guild recruit invite code");
            var savedHost = AscNet.Common.Database.Guild.FindById(hostSourceGuildId)!;
            AssertEqual(1, savedHost.P2PInvites.Count, "host guild persisted P2PInvite");
            AssertEqual(eligiblePeer, savedHost.P2PInvites[0].PeerId, "host guild P2PInvite peerId");
            List<string> invCmds = [];
            while (P2PBridge.TryDequeueOutboundCommandForTests(out string queuedCmd)) invCmds.Add(queuedCmd);
            AssertEqual(true, invCmds.Any(c => c.Contains("\"send_guild_invite\"", StringComparison.Ordinal)),
                "send_guild_invite command queued");

            InvokeRegisteredRequestHandler("GuildRecruitRecommendRequest", harness.Session, 80_003,
                new GuildRecruitRecommendRequest { PageNo = 1 });
            var recAfter = ReadResponsePayload<GuildRecruitRecommendResponse>(
                harness, 80_003, nameof(GuildRecruitRecommendResponse), "guild recruit recommend after invite", maxPacketsToRead: 8);
            AssertEqual(false, recAfter.RecommendData.Any(p => p.PlayerId == eligibleUid), "invited peer hidden from recommend");

            origSessions.TryRemove(sessionKey, out _);
            try
            {
                var decline = Newtonsoft.Json.Linq.JObject.Parse($$"""{"event":"guild_invite_ack","from_peer":"{{eligiblePeer}}","from_uid":{{eligibleUid}},"guild_key":"{{hostedKey}}","accepted":false,"profile":{"name":"FreePeer","level":120} }""");
                AssertEqual(true, P2PBridge.TryHandleInboundDelivery(decline), "host processes the invitation reply without a logged-in player");
            }
            finally { origSessions[sessionKey] = harness.Session; }
            AssertEqual(0, AscNet.Common.Database.Guild.FindById(hostSourceGuildId)!.P2PInvites.Count, "decline clears host P2PInvite");

            // Re-invite so we can test accept + synchronous shadow guild admission.
            InvokeRegisteredRequestHandler("GuildRecruitRequest", harness.Session, 80_004,
                new GuildRecruitRequest { PlayId = eligibleUid });
            ReadResponsePayload<GuildRecruitResponse>(harness, 80_004, nameof(GuildRecruitResponse), "re-invite", maxPacketsToRead: 8);

            // Switch local player out of hosted guild to test inbound guild_invite -> HasRecruit -> list -> synchronous accept.
            GuildModule.SetMembershipCache(localPlayer.PlayerData.Id, null);
            hostedGuild.Active = false;
            AscNet.Common.Database.Guild.collection.ReplaceOne(
                MongoDB.Driver.Builders<AscNet.Common.Database.Guild>.Filter.Eq(g => g.Id, hostedGuild.Id),
                hostedGuild);

            const uint remoteFedGuildId = 74_321_098u;
            const uint remoteSrcGuildId = 10_000_088u;
            string remoteGuildKey = $"{verifiedGmNodeId}:{remoteSrcGuildId}";
            const uint remoteLeaderUid = 1300000799u;
            P2PBridge.HandleEventLine($$"""{"event":"guild_invite","from_peer":"{{verifiedGmNodeId}}","from_uid":{{remoteLeaderUid}},"summary":{"guild_key":"{{remoteGuildKey}}","host_peer_id":"{{verifiedGmNodeId}}","guild_id":{{remoteFedGuildId}},"source_guild_id":{{remoteSrcGuildId}},"name":"RemoteSquad","icon_id":1,"level":3,"option":2,"min_level":1,"member_count":1,"max_members":40,"leader_name":"reiserFS","created_at":1700000000,"active":true},"inviter":{"name":"reiserFS","level":120,"guild_name":"RemoteSquad"} }""");
            NotifyGuildEvent invitePush = ReadPushPayload<NotifyGuildEvent>(harness, nameof(NotifyGuildEvent), "inbound guild invite NotifyGuildEvent", maxPacketsToRead: 8);
            AssertEqual(13, invitePush.Type, "inbound guild invite push type 13");
            AssertEqual(true, GuildModule.BuildLoginData(harness.Session).HasRecruit, "HasRecruit true for inbound P2P invite");
            localPlayer.Social.Blocked[remoteLeaderUid] = checked((uint)now);
            AssertEqual(false, GuildModule.BuildLoginData(harness.Session).HasRecruit, "HasRecruit false when inviter is blocked");
            localPlayer.Social.Blocked.Remove(remoteLeaderUid);

            InvokeRegisteredRequestHandler("GuildListRecruitRequest", harness.Session, 80_005, new GuildEmptyRequest());
            var listRecRsp = ReadResponsePayload<GuildListRecruitResponse>(
                harness, 80_005, nameof(GuildListRecruitResponse), "guild list recruit", maxPacketsToRead: 8);
            AssertEqual(0, listRecRsp.Code, "guild list recruit code");
            AssertEqual(true, listRecRsp.Data.Any(d => d.GuildId == remoteFedGuildId && d.GuildName == "RemoteSquad"),
                "GuildListRecruitRequest includes P2P invite");

            // Synchronous accept while holding MembershipLock (mirrors Session.cs locking) must NOT deadlock.
            while (P2PBridge.TryDequeueOutboundCommandForTests(out _)) { }
            using var ackCts = new CancellationTokenSource();
            Task ackWatcher = Task.Run(async () =>
            {
                while (!ackCts.IsCancellationRequested)
                {
                    if (P2PBridge.TryDequeueOutboundCommandForTests(out string cmd))
                    {
                        var j = Newtonsoft.Json.Linq.JObject.Parse(cmd);
                        if (j.Value<string>("op") == "send_guild_invite_ack" && j.Value<bool>("accepted"))
                        {
                            var deliveries = new Newtonsoft.Json.Linq.JArray
                            {
                                new Newtonsoft.Json.Linq.JObject { ["id"] = 1, ["payload"] = Newtonsoft.Json.Linq.JObject.Parse($$"""{"event":"guild_member_left","from_peer":"{{verifiedGmNodeId}}","from_uid":{{remoteLeaderUid}},"guild_key":"{{remoteGuildKey}}"}""") },
                                new Newtonsoft.Json.Linq.JObject { ["id"] = 2, ["payload"] = Newtonsoft.Json.Linq.JObject.Parse($$"""{"event":"guild_apply_ack","from_peer":"{{verifiedGmNodeId}}","guild_key":"{{remoteGuildKey}}","approved":true,"snapshot":{"summary":{"guild_key":"{{remoteGuildKey}}","host_peer_id":"{{verifiedGmNodeId}}","guild_id":{{remoteFedGuildId}},"source_guild_id":{{remoteSrcGuildId}},"name":"RemoteSquad","icon_id":1,"level":3,"option":2,"min_level":1,"member_count":2,"max_members":40,"leader_name":"reiserFS","active":true},"members":[{"peer_id":"{{verifiedGmNodeId}}","uid":{{remoteLeaderUid}},"rank":1,"profile":{"name":"reiserFS","level":120} },{"peer_id":"{{localNode}}","uid":1200000700,"rank":4,"profile":{"name":"LocalTest","level":120} }] } }""") },
                            };
                            long cursor = 0;
                            P2PBridge.ProcessInboundBatch(deliveries, ref cursor);
                        }
                    }
                    else
                    {
                        await Task.Delay(5, ackCts.Token).ConfigureAwait(false);
                    }
                }
            }, ackCts.Token);
            try
            {
                lock (GuildModule.MembershipLock)
                {
                    InvokeRegisteredRequestHandler("GuildAckRecruitRequest", harness.Session, 80_006,
                        new GuildAckRecruitRequest { GuildId = (int)remoteFedGuildId, IsAgree = true });
                }
            }
            finally
            {
                ackCts.Cancel();
                try { ackWatcher.Wait(500); } catch { }
            }
            var ackRecRsp = ReadResponsePayload<GuildAckRecruitResponse>(
                harness, 80_006, nameof(GuildAckRecruitResponse), "guild ack recruit accept", maxPacketsToRead: 8);
            AssertEqual(0, ackRecRsp.Code, "guild ack recruit accept code");
            AssertEqual(remoteFedGuildId, GuildModule.FindMembership(localPlayer.PlayerData.Id)?.Id ?? 0u,
                "shadow guild admitted before GuildAckRecruitResponse returned");
            AssertEqual(false, P2PBridge.HasInboundGuildInvite(DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
                "accepted invite removed from inbound cache");

            // 6. Mentor P2P: incompatible level rejected, valid student applied once, duplicate rejected, excluded from recommend, OnP2PMentorApply pushes NotifyAddMentorApply.
            InvokeRegisteredRequestHandler("ApplyMentorRequest", harness.Session, 80_007,
                new ApplyMentorRequest { TargetPlayerId = [eligibleUid] });
            var badLevelRsp = ReadResponsePayload<ApplyMentorResponse>(
                harness, 80_007, nameof(ApplyMentorResponse), "mentor apply incompatible level", maxPacketsToRead: 8);
            AssertEqual(20106010, badLevelRsp.Code, "teacher applying to level 120 peer rejected");

            InvokeRegisteredRequestHandler("ApplyMentorRequest", harness.Session, 80_008,
                new ApplyMentorRequest { TargetPlayerId = [studentUid] });
            var okMentorRsp = ReadResponsePayload<ApplyMentorResponse>(
                harness, 80_008, nameof(ApplyMentorResponse), "mentor apply valid student", maxPacketsToRead: 8);
            AssertEqual(0, okMentorRsp.Code, "teacher applying to level 45 student succeeds");

            InvokeRegisteredRequestHandler("ApplyMentorRequest", harness.Session, 80_009,
                new ApplyMentorRequest { TargetPlayerId = [studentUid] });
            var dupMentorRsp = ReadResponsePayload<ApplyMentorResponse>(
                harness, 80_009, nameof(ApplyMentorResponse), "mentor apply duplicate", maxPacketsToRead: 8);
            AssertEqual(20106011, dupMentorRsp.Code, "duplicate outbound mentor apply rejected");

            InvokeRegisteredRequestHandler("GetMentorRecommendPlayerListRequest", harness.Session, 80_010, new { });
            var mentorRecRsp = ReadResponsePayload<GetMentorRecommendPlayerListResponse>(
                harness, 80_010, nameof(GetMentorRecommendPlayerListResponse), "mentor recommend after apply", maxPacketsToRead: 8);
            AssertEqual(false, mentorRecRsp.RecommendList.Any(p => p.PlayerId == studentUid),
                "already-applied P2P student excluded from mentor recommend");

            // Verify live NotifyAddMentorApply push on inbound apply.
            localPlayer.PlayerData.Level = 45;
            localPlayer.Mentor = new AscNet.Common.Database.MentorState { PlayerType = MentorModule.TypeStudent };
            MentorModule.OnP2PMentorApply(eligibleUid, isTeacherApplying: true);
            NotifyAddMentorApply addApplyPush = ReadPushPayload<NotifyAddMentorApply>(harness, nameof(NotifyAddMentorApply), "inbound mentor NotifyAddMentorApply", maxPacketsToRead: 8);
            AssertEqual((long)eligibleUid, addApplyPush.ApplyId,
                "NotifyAddMentorApply carries remote teacher UID");
        }
        finally
        {
            origSessions.TryRemove(sessionKey, out _);
            GuildModule.SetMembershipCache(localPlayer.PlayerData.Id, null);
            localPlayer.PlayerData.Level = origLevel;
            localPlayer.Mentor = origMentor;
            localPlayer.GuildState = origGuildState;
            P2PBridge.ResetForTests();
            AscNet.GameServer.PacketFactory.ReqHandlers.Clear();
            foreach (var kvp in origHandlers)
                AscNet.GameServer.PacketFactory.ReqHandlers.Add(kvp.Key, kvp.Value);
            AscNet.Common.Database.Guild.collection = origGuildCollection;
            AscNet.Common.Database.Player.collection = origPlayerCollection;
            AscNet.Common.Database.Inventory.collection = origInventoryCollection;
            AscNet.Common.Database.Character.collection = origCharacterCollection;
            AscNet.Common.Database.Stage.collection = origStageCollection;
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", origP2PEnv);
            client.DropDatabase(testDbName);
        }
    }

    private static void ValidateP2PLateAndConcurrentEvents(
        LoopbackSessionHarness harness,
        AscNet.Common.Database.Player localPlayer)
    {
        string? origP2PEnv = Environment.GetEnvironmentVariable("ASCNET_P2P_ENABLED");
        var origGuildCollection = AscNet.Common.Database.Guild.collection;
        var origPlayerCollection = AscNet.Common.Database.Player.collection;
        var origSessions = AscNet.GameServer.Server.Instance.Sessions;
        var origMentor = localPlayer.Mentor;
        var origGuildState = localPlayer.GuildState;
        long origLevel = localPlayer.PlayerData.Level;
        long uid = localPlayer.PlayerData.Id;
        string sessionKey = $"p2p-late-test-{Guid.NewGuid():N}";
        string testDbName = $"asc_net_test_p2p_late_{Guid.NewGuid():N}";
        var client = origGuildCollection.Database.Client;
        var testDb = client.GetDatabase(testDbName);
        AscNet.Common.Database.Guild.collection = testDb.GetCollection<AscNet.Common.Database.Guild>("guilds");
        AscNet.Common.Database.Player.collection = testDb.GetCollection<AscNet.Common.Database.Player>("players");

        static List<string> TakeCommands()
        {
            List<string> taken = [];
            while (P2PBridge.TryDequeueOutboundCommandForTests(out string line)) taken.Add(line);
            return taken;
        }
        static bool Sent(List<string> commands, string op, string peer) =>
            commands.Any(line => line.Contains($"\"{op}\"", StringComparison.Ordinal) && line.Contains(peer, StringComparison.Ordinal));

        try
        {
            DrainPushes(harness, "drain prior test pushes");
            P2PBridge.ResetForTests();
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
            string localNode = new('e', 64);
            P2PBridge.HandleEventLine($$"""{"event":"ready","node_id":"{{localNode}}","synthetic_uid":1200000700}""");
            P2PBridge.SetConnectedForTests(true);
            origSessions[sessionKey] = harness.Session;
            localPlayer.GuildState = new();
            localPlayer.PlayerData.Level = 120;
            localPlayer.Mentor = new AscNet.Common.Database.MentorState { PlayerType = MentorModule.TypeTeacher };
            AscNet.Common.Database.Player.collection.InsertOne(localPlayer);
            GuildModule.InvalidateMembershipCache(uid);

            string peer = new('a', 64);
            const uint peerUid = 1300000801u;
            string apply = $$"""{"event":"friend_apply","from_peer":"{{peer}}","from_uid":{{peerUid}},"profile":{"name":"Late","level":100} }""";
            localPlayer.Social.Friends.Remove(peerUid);
            localPlayer.Social.Applications.Remove(peerUid);

            // 1. A request holds the player: the event waits for it instead of changing and saving the same player beside it.
            Task handled;
            lock (Session.GetPlayerOperationLock(uid))
            {
                handled = Task.Run(() => P2PBridge.HandleEventLine(apply));
                AssertEqual(false, handled.Wait(300), "friend_apply waits for the running request");
                AssertEqual(false, localPlayer.Social.Applications.ContainsKey(peerUid), "friend_apply changes nothing meanwhile");
                // The reader itself must not wait: the request may be waiting for an answer that only the reader can bring.
                AssertEqual(true, Task.Run(() => P2PBridge.HandleEventLine(apply, asyncStateEvents: true)).Wait(5_000), "the reader goes on");
            }
            AssertEqual(true, handled.Wait(5_000), "friend_apply runs after the request");
            AssertEqual(true, localPlayer.Social.Applications.ContainsKey(peerUid), "friend_apply recorded");

            // 2. Someone already accepted applies again because the answer never reached them: they get it again.
            localPlayer.Social.Applications.Remove(peerUid);
            localPlayer.Social.Friends[peerUid] = 1;
            TakeCommands();
            P2PBridge.HandleEventLine(apply);
            AssertEqual(true, Sent(TakeCommands(), "send_friend_accept", peer), "a friend who applies again is accepted again");
            AssertEqual(false, localPlayer.Social.Applications.ContainsKey(peerUid), "a friend who applies again is no new application");
            localPlayer.Mentor.Students.Add(new AscNet.Common.Database.MentorStudentRecord { PlayerId = peerUid, ReachTime = 1 });
            P2PBridge.HandleEventLine($$"""{"event":"mentor_apply","from_peer":"{{peer}}","from_uid":{{peerUid}},"is_teacher_applying":false,"profile":{"name":"Late","level":50} }""");
            AssertEqual(true, TakeCommands().Any(line => line.Contains("\"send_mentor_accept\"", StringComparison.Ordinal)
                && line.Contains("\"is_teacher_accepting\":true", StringComparison.Ordinal)), "a student who applies again is accepted again");

            // 3. The host answers an accepted invite after the request gave up waiting: the player is in the guild all the same.
            string host = new('b', 64);
            string Ack(string from, uint guildId, uint sourceId, string name) =>
                $$"""{"event":"guild_apply_ack","from_peer":"{{from}}","guild_key":"{{from}}:{{sourceId}}","approved":true,"snapshot":{"summary":{"guild_key":"{{from}}:{{sourceId}}","host_peer_id":"{{from}}","guild_id":{{guildId}},"source_guild_id":{{sourceId}},"name":"{{name}}","icon_id":1,"level":3,"option":1,"min_level":1,"member_count":2,"max_members":40,"leader_name":"Host","active":true},"members":[{"peer_id":"{{from}}","uid":1300000802,"rank":1,"profile":{"name":"Host","level":120} },{"peer_id":"{{localNode}}","uid":1200000700,"rank":4,"profile":{"name":"Me","level":80} }] } }""";
            string hostKey = $"{host}:10000081";
            AssertEqual(false, P2PBridge.TryAcceptGuildInvite(uid, host, hostKey, new P2PPeerProfile { Name = "Me" }, out _, out _, timeoutMs: 50), "no answer in time");
            P2PBridge.HandleEventLine(Ack(host, 71_000_081u, 10_000_081u, "LateGuild"));
            AssertEqual(71_000_081u, GuildModule.FindMembership(uid)?.Id ?? 0u, "a late answer to an accepted invite still joins");

            // 4. A second guild approves an application the player no longer needs: it is told, or it would keep a ghost member.
            string otherHost = new('c', 64);
            P2PBridge.RecordOutboundGuildApply(otherHost, $"{otherHost}:10000082", uid);
            TakeCommands();
            P2PBridge.HandleEventLine(Ack(otherHost, 71_000_082u, 10_000_082u, "SecondGuild"));
            AssertEqual(true, Sent(TakeCommands(), "send_guild_leave", otherHost), "a second guild that approves is left again");
            AssertEqual(71_000_081u, GuildModule.FindMembership(uid)?.Id ?? 0u, "the first guild stays");

            // An application outlives a restart of the server: the answer may come days later.
            P2PBridge.SetConnectedForTests(true);
            P2PBridge.HandleEventLine($$"""{"event":"peer_profile","peer_id":"{{peer}}","uid":{{peerUid}},"online":true,"profile":{"name":"Late","level":50} }""");
            AssertEqual(true, P2PBridge.SendFriendApply(uid, peerUid), "friend application is sent");
            AssertEqual(true, P2PBridge.SendMentorApply(uid, peerUid, true), "mentor application is sent");
            P2PBridge.RecordOutboundGuildApply(otherHost, $"{otherHost}:10000082", uid);
            P2PBridge.RestartOutboundAppliesForTests();
            AssertEqual(true, P2PBridge.ConsumeOutboundFriendApply(uid, peerUid), "friend application is still known after a restart");
            AssertEqual(true, P2PBridge.ConsumeOutboundMentorApply(uid, peerUid), "mentor application is still known after a restart");
            AssertEqual(true, P2PBridge.ConsumeOutboundGuildApply(otherHost, $"{otherHost}:10000082", out _), "guild application is still known after a restart");
            P2PBridge.RestartOutboundAppliesForTests();
            AssertEqual(false, P2PBridge.ConsumeOutboundFriendApply(uid, peerUid), "an answered application does not come back");
            TakeCommands();

            // 5. The roster of a full guild with long names fits a sealed message (64 KiB).
            var full = new AscNet.Common.Database.Guild
            {
                Id = 10_000_083u, Name = new string('隊', 64), Level = 10, Active = true, LeaderId = uid,
                Declaration = new string('隊', 512), Notice = new string('隊', 512), MemberIds = [uid],
                P2PMembers = Enumerable.Range(0, 105).Select(index => new AscNet.Common.Database.GuildP2PMember
                {
                    PeerId = index.ToString("x64"), Uid = 1300001000u + (uint)index, Name = new string('員', 64), Level = 120, Rank = 4, JoinedAt = 1_700_000_000
                }).ToList()
            };
            string roster = Newtonsoft.Json.JsonConvert.SerializeObject(GuildModule.BuildP2PSnapshot(full));
            AssertEqual(true, System.Text.Encoding.UTF8.GetByteCount(roster) < 60_000, "a full guild's roster fits one message");
        }
        finally
        {
            origSessions.TryRemove(sessionKey, out _);
            AscNet.Common.Database.Guild.collection = origGuildCollection;
            AscNet.Common.Database.Player.collection = origPlayerCollection;
            localPlayer.Mentor = origMentor;
            localPlayer.GuildState = origGuildState;
            localPlayer.PlayerData.Level = origLevel;
            localPlayer.Social.Friends.Remove(1300000801u);
            localPlayer.Social.Applications.Remove(1300000801u);
            GuildModule.InvalidateMembershipCache(uid);
            P2PBridge.ResetForTests();
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", origP2PEnv);
            client.DropDatabase(testDbName);
        }
    }

    private static void ValidateP2PGuildSyncAndDormFixes(
        LoopbackSessionHarness harness,
        AscNet.Common.Database.Player localPlayer,
        string verifiedGmNodeId)
    {
        string? origP2PEnv = Environment.GetEnvironmentVariable("ASCNET_P2P_ENABLED");
        var origGuildCollection = AscNet.Common.Database.Guild.collection;
        var origPlayerCollection = AscNet.Common.Database.Player.collection;
        var origInventoryCollection = AscNet.Common.Database.Inventory.collection;
        var origCharacterCollection = AscNet.Common.Database.Character.collection;
        var origStageCollection = AscNet.Common.Database.Stage.collection;
        var origHandlers = new Dictionary<string, AscNet.GameServer.RequestPacketHandlerDelegate>(AscNet.GameServer.PacketFactory.ReqHandlers);
        var origSessions = AscNet.GameServer.Server.Instance.Sessions;
        var origGuildState = localPlayer.GuildState;
        long origLevel = localPlayer.PlayerData.Level;
        long uid = localPlayer.PlayerData.Id;
        string sessionKey = $"p2p-guild-fixes-{Guid.NewGuid():N}";
        string testDbName = $"asc_net_test_p2p_guild_fixes_{Guid.NewGuid():N}";
        var client = origGuildCollection.Database.Client;
        var testDb = client.GetDatabase(testDbName);
        AscNet.Common.Database.Guild.collection = testDb.GetCollection<AscNet.Common.Database.Guild>("guilds");
        AscNet.Common.Database.Player.collection = testDb.GetCollection<AscNet.Common.Database.Player>("players");
        AscNet.Common.Database.Inventory.collection = testDb.GetCollection<AscNet.Common.Database.Inventory>("inventories");
        AscNet.Common.Database.Character.collection = testDb.GetCollection<AscNet.Common.Database.Character>("characters");
        AscNet.Common.Database.Stage.collection = testDb.GetCollection<AscNet.Common.Database.Stage>("stages");
        AscNet.GameServer.PacketFactory.LoadPacketHandlers();

        static List<string> TakeCommands()
        {
            List<string> taken = [];
            while (P2PBridge.TryDequeueOutboundCommandForTests(out string line)) taken.Add(line);
            return taken;
        }
        static List<(string Name, byte[] Body)> DrainNamedPushes(LoopbackSessionHarness h)
        {
            List<(string Name, byte[] Body)> result = [];
            long quietSince = Environment.TickCount64;
            while (Environment.TickCount64 - quietSince < 60)
            {
                if (h.TryReadAvailablePacket("drain guild p2p push", out Packet? pkt) && pkt is not null)
                {
                    quietSince = Environment.TickCount64;
                    if (pkt.Type == Packet.ContentType.Push)
                    {
                        Packet.Push push = MessagePack.MessagePackSerializer.Deserialize<Packet.Push>(pkt.Content);
                        result.Add((push.Name ?? string.Empty, push.Content ?? []));
                    }
                }
                else
                {
                    Thread.Sleep(5);
                }
            }
            return result;
        }

        try
        {
            P2PBridge.ResetForTests();
            P2PBridge.SetVerifiedGmNodeIdsForTests([verifiedGmNodeId]);
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
            string localNode = new('f', 64);
            const uint localSynthUid = 1200000900u;
            P2PBridge.HandleEventLine($$"""{"event":"ready","node_id":"{{localNode}}","synthetic_uid":{{localSynthUid}}}""");
            P2PBridge.SetConnectedForTests(true);
            origSessions[sessionKey] = harness.Session;
            localPlayer.GuildState = new();
            localPlayer.PlayerData.Level = 120;
            AscNet.Common.Database.Player.collection.InsertOne(localPlayer);
            AscNet.Common.Database.Inventory.collection.InsertOne(harness.Session.inventory);
            AscNet.Common.Database.Character.collection.InsertOne(harness.Session.character);
            AscNet.Common.Database.Stage.collection.InsertOne(harness.Session.stage);
            AscNet.Common.Database.Guild.EnsureIndexes();
            GuildModule.InvalidateMembershipCache(uid);
            DrainNamedPushes(harness);

            // 1. Local active guild named "Infiniteloop" MUST NOT block accepting a P2P shadow guild with the same name.
            const long otherLocalUid = 999_001L;
            var localOtherGuild = new AscNet.Common.Database.Guild
            {
                Id = 10_000_001u,
                Name = "Infiniteloop",
                LeaderId = otherLocalUid,
                Level = 2,
                Option = 1,
                MinLevel = 1,
                Active = true,
                Version = 1,
                TalentPointFromBuild = 4000,
                MemberIds = [otherLocalUid],
                Members = new() { [otherLocalUid] = new() { Rank = 1, JoinedAt = 1_700_000_000 } }
            };
            AscNet.Common.Database.Guild.collection.InsertOne(localOtherGuild);

            const uint remoteFedId = 75_555_111u;
            const uint remoteSrcId = 10_000_000u;
            string remoteKey = $"{verifiedGmNodeId}:{remoteSrcId}";
            const uint hostUid = 1300000901u;
            const long newsTime = 1_700_001_000L;

            P2PBridge.HandleEventLine($$"""{"event":"guild_invite","from_peer":"{{verifiedGmNodeId}}","from_uid":{{hostUid}},"summary":{"guild_key":"{{remoteKey}}","host_peer_id":"{{verifiedGmNodeId}}","guild_id":{{remoteFedId}},"source_guild_id":{{remoteSrcId}},"name":"Infiniteloop","icon_id":1,"level":3,"option":2,"min_level":1,"member_count":1,"max_members":40,"contribute_in_7_days":900,"leader_name":"reiserFS","created_at":1700000000,"active":true},"inviter":{"name":"reiserFS","level":120,"guild_name":"Infiniteloop"} }""");
            DrainNamedPushes(harness);

            // Inbound invite survives server restart persistence.
            P2PBridge.RestartOutboundAppliesForTests();
            AssertEqual(true, P2PBridge.HasInboundGuildInvite(DateTimeOffset.UtcNow.ToUnixTimeSeconds()), "inbound guild invite survives restart");

            // Accept invite: ProcessInboundBatch claims guild_apply_ack once, joins despite local name collision, seeds News + ChatHistory, joins guild with bootstrap_peers, and publishes member stats.
            TakeCommands();
            using var ackCts = new CancellationTokenSource();
            Task watcher = Task.Run(async () =>
            {
                while (!ackCts.IsCancellationRequested)
                {
                    if (P2PBridge.TryDequeueOutboundCommandForTests(out string cmd))
                    {
                        var j = Newtonsoft.Json.Linq.JObject.Parse(cmd);
                        if (j.Value<string>("op") == "send_guild_invite_ack" && j.Value<bool>("accepted"))
                        {
                            var deliveries = new Newtonsoft.Json.Linq.JArray
                            {
                                new Newtonsoft.Json.Linq.JObject
                                {
                                    ["id"] = 9,
                                    ["payload"] = Newtonsoft.Json.Linq.JObject.Parse($$"""{"event":"guild_member_left","from_peer":"{{verifiedGmNodeId}}","from_uid":{{hostUid}},"guild_key":"unrelated:1"}""")
                                },
                                new Newtonsoft.Json.Linq.JObject
                                {
                                    ["id"] = 10,
                                    ["payload"] = Newtonsoft.Json.Linq.JObject.Parse($$"""
                                    {
                                        "event":"guild_apply_ack",
                                        "from_peer":"{{verifiedGmNodeId}}",
                                        "guild_key":"{{remoteKey}}",
                                        "approved":true,
                                        "snapshot":{
                                            "summary":{
                                                "guild_key":"{{remoteKey}}",
                                                "host_peer_id":"{{verifiedGmNodeId}}",
                                                "guild_id":{{remoteFedId}},
                                                "source_guild_id":{{remoteSrcId}},
                                                "name":"Infiniteloop",
                                                "icon_id":1,
                                                "level":3,
                                                "declaration":"Initial Dec",
                                                "notice":"Initial Notice",
                                                "option":2,
                                                "min_level":1,
                                                "member_count":2,
                                                "max_members":40,
                                                "contribute_in_7_days":950,
                                                "talent_point_from_build":8000,
                                                "build":120,
                                                "gift_contribute":400,
                                                "contribute_left":300,
                                                "dorm_theme_id":2,
                                                "dorm_themes":[1,2],
                                                "leader_name":"reiserFS",
                                                "created_at":1700000000,
                                                "active":true
                                            },
                                            "members":[
                                                {"peer_id":"{{verifiedGmNodeId}}","uid":{{hostUid}},"rank":1,"joined_at":1700000000,"contribute_in_7_days":700,"contribute_act":450,"contribute_history":1200,"popularity":33,"last_login_time":1700001000,"online_flag":1,"profile":{"name":"reiserFS","level":120,"head_portrait_id":9000001} },
                                                {"peer_id":"{{localNode}}","uid":{{localSynthUid}},"rank":4,"joined_at":1700001000,"profile":{"name":"LocalTest","level":120} }
                                            ],
                                            "news":[
                                                {"id":1,"msg_id":1001,"time":1700000000,"params":["reiserFS"]},
                                                {"id":2,"msg_id":1013,"time":{{newsTime}},"params":["LocalTest"]}
                                            ]
                                        }
                                    }
                                    """)
                                }
                            };
                            long cursor = 0;
                            List<long> acked = P2PBridge.ProcessInboundBatch(deliveries, ref cursor);
                            // Delivery 10 (waiter) is claimed without MembershipLock; delivery 9 is deferred cleanly while MembershipLock is held!
                            AssertEqual(true, acked.Contains(10L), "ProcessInboundBatch acks claimed guild_apply_ack under MembershipLock");
                            break;
                        }
                    }
                    else
                    {
                        await Task.Delay(5, ackCts.Token).ConfigureAwait(false);
                    }
                }
            }, ackCts.Token);
            try
            {
                lock (GuildModule.MembershipLock)
                {
                    InvokeRegisteredRequestHandler("GuildAckRecruitRequest", harness.Session, 81_001,
                        new GuildAckRecruitRequest { GuildId = (int)remoteFedId, IsAgree = true });
                }
            }
            finally
            {
                ackCts.Cancel();
                try { watcher.Wait(500); } catch { }
            }
            var acceptRsp = ReadResponsePayload<GuildAckRecruitResponse>(
                harness, 81_001, nameof(GuildAckRecruitResponse), "invite accept with same-name local guild", maxPacketsToRead: 8);
            AssertEqual(0, acceptRsp.Code, "shadow guild joins despite same-name local guild");
            List<string> postJoinCmds = TakeCommands();
            AssertEqual(false, postJoinCmds.Any(c => c.Contains("\"send_guild_leave\"", StringComparison.Ordinal)), "no accidental send_guild_leave on shadow join");
            AssertEqual(true, postJoinCmds.Any(c => c.Contains("\"join_guild\"", StringComparison.Ordinal) && c.Contains(verifiedGmNodeId, StringComparison.Ordinal)), "join_guild includes host bootstrap peer");
            AssertEqual(true, postJoinCmds.Any(c => c.Contains("\"publish_guild_member_stats\"", StringComparison.Ordinal)), "shadow publishes initial member stats on join");

            // Verify seeded News, ChatHistory, Dorm Theme, and Hall of Honor stats on shadow guild.
            var shadow = GuildModule.FindMembership(uid)!;
            AssertEqual(remoteFedId, shadow.Id, "shadow guild active");
            AssertEqual(2, GuildDormModule.Theme(shadow, 1).Id, "shadow guild synced host DormThemeId=2");
            Newtonsoft.Json.Linq.JObject newsRsp = GuildRpc(harness, "GuildListNewsRequest", new GuildListNewsRequest { NewsType = 3, PageNo = 1 });
            AssertEqual(2, (newsRsp["News"] as Newtonsoft.Json.Linq.JArray)?.Count ?? 0, "shadow GuildListNewsRequest shows synced host news");
            Newtonsoft.Json.Linq.JObject chatRsp = GuildRpc(harness, "GuildListChatRequest", new Dictionary<string, object>());
            var seededChats = (chatRsp["ChatList"] as Newtonsoft.Json.Linq.JArray)?.Select(c => Newtonsoft.Json.Linq.JObject.Parse(c?.ToString() ?? "{}")).ToList() ?? [];
            AssertEqual(true, seededChats.Any(c => c.Value<int>("MsgType") == (int)ChatMsgType.System && (c.Value<string>("Content") ?? "").Contains("has joined the Command Bureau")),
                "shadow ChatHistory seeded with join system message");

            // System chat spoofing from non-host peer rejected; duplicate host system chat deduped.
            P2PBridge.HandleEventLine($$"""{"event":"guild_chat","guild_key":"{{remoteKey}}","from_peer":"spoofPeer","from_uid":1300000999,"guild_rank_level":1,"msg":{"msg_type":{{(int)ChatMsgType.System}},"content":"Spoofed system notice","nick_name":"","create_time":1700001050} }""");
            P2PBridge.HandleEventLine($$"""{"event":"guild_chat","guild_key":"{{remoteKey}}","from_peer":"{{verifiedGmNodeId}}","from_uid":{{hostUid}},"guild_rank_level":1,"msg":{"msg_type":{{(int)ChatMsgType.System}},"content":"LocalTest has joined the Command Bureau","nick_name":"","create_time":{{newsTime}}} }""");
            Newtonsoft.Json.Linq.JObject chatAfterSpoof = GuildRpc(harness, "GuildListChatRequest", new Dictionary<string, object>());
            var chatsAfter = (chatAfterSpoof["ChatList"] as Newtonsoft.Json.Linq.JArray)?.Select(c => Newtonsoft.Json.Linq.JObject.Parse(c?.ToString() ?? "{}")).ToList() ?? [];
            AssertEqual(false, chatsAfter.Any(c => c.Value<string>("Content") == "Spoofed system notice"), "non-host system guild chat rejected");
            AssertEqual(1, chatsAfter.Count(c => c.Value<string>("Content") == "LocalTest has joined the Command Bureau"), "duplicate host system join message deduped");

            // Hall of Honor & Member List on shadow reflect remote leader's ContributeAct, ContributeIn7Days, ContributeHistory, Popularity, OnlineFlag.
            Newtonsoft.Json.Linq.JObject memberRsp = GuildRpc(harness, nameof(GuildMemberDetailRequest), new GuildMemberDetailRequest { GuildId = 0 });
            var leaderRow = (memberRsp["MembersData"] as Newtonsoft.Json.Linq.JArray)?.FirstOrDefault(m => m?["Id"]?.ToObject<uint>() == hostUid);
            AssertEqual(450, leaderRow?["ContributeAct"]?.ToObject<int>() ?? -1, "shadow Hall of Honor shows host ContributeAct");
            AssertEqual(700, leaderRow?["ContributeIn7Days"]?.ToObject<int>() ?? -1, "shadow roster shows host ContributeIn7Days");
            AssertEqual(1200, leaderRow?["ContributeHistory"]?.ToObject<int>() ?? -1, "shadow roster shows host ContributeHistory");
            AssertEqual(33, leaderRow?["Popularity"]?.ToObject<int>() ?? -1, "shadow roster shows host Popularity");
            AssertEqual(1, leaderRow?["OnlineFlag"]?.ToObject<int>() ?? -1, "shadow roster shows host OnlineFlag");

            // GuildListRankRequest merges shadow + local + third remote guild across Orders 1/2/3.
            string thirdPeer = new('d', 64);
            const uint thirdFedId = 76_111_222u;
            P2PBridge.HandleEventLine($$"""{"event":"guild_announce","from_peer":"{{thirdPeer}}","summary":{"guild_key":"{{thirdPeer}}:10000099","host_peer_id":"{{thirdPeer}}","guild_id":{{thirdFedId}},"source_guild_id":10000099,"name":"TopRemote","icon_id":1,"level":5,"option":1,"min_level":1,"member_count":12,"max_members":40,"contribute_in_7_days":5000,"talent_point_from_build":20000,"leader_name":"TopLead","created_at":1700000000,"active":true} }""");
            Newtonsoft.Json.Linq.JObject rank1 = GuildRpc(harness, "GuildListRankRequest", new GuildListRankRequest { Order = 1 });
            var rank1List = rank1["RankList"] as Newtonsoft.Json.Linq.JArray;
            AssertEqual(3, rank1List?.Count ?? 0, "GuildListRankRequest Order 1 merges remote + shadow + local guilds without duplicate");
            AssertEqual(thirdFedId, rank1List?[0]?["GuildId"]?.ToObject<uint>() ?? 0u, "Order 1 ranks highest 7-day contribution remote guild first");
            AssertEqual(12, rank1List?[0]?["MemberCount"]?.ToObject<int>() ?? 0, "Order 1 preserves remote MemberCount");
            AssertEqual(2, rank1List?[1]?["MemberCount"]?.ToObject<int>() ?? 0, "Order 1 uses TotalRegularMemberCount for shadow guild");
            Newtonsoft.Json.Linq.JObject rank2 = GuildRpc(harness, "GuildListRankRequest", new GuildListRankRequest { Order = 2 });
            AssertEqual(thirdFedId, (rank2["RankList"] as Newtonsoft.Json.Linq.JArray)?[0]?["GuildId"]?.ToObject<uint>() ?? 0u, "Order 2 ranks highest level remote guild first");
            Newtonsoft.Json.Linq.JObject rank3 = GuildRpc(harness, "GuildListRankRequest", new GuildListRankRequest { Order = 3 });
            AssertEqual(thirdFedId, (rank3["RankList"] as Newtonsoft.Json.Linq.JArray)?[0]?["GuildId"]?.ToObject<uint>() ?? 0u, "Order 3 ranks highest glory remote guild first");

            // Unjoined remote guild MemberDetailRequest succeeds instead of 20063026.
            P2PBridge.HandleEventLine($$"""{"event":"peer_profile","peer_id":"{{thirdPeer}}","uid":1300000950,"online":true,"profile":{"name":"TopLead","level":120} }""");
            Newtonsoft.Json.Linq.JObject unjoinedMembers = GuildRpc(harness, nameof(GuildMemberDetailRequest), new GuildMemberDetailRequest { GuildId = (int)thirdFedId });
            AssertEqual(0, unjoinedMembers.Value<int>("Code"), "GuildMemberDetailRequest succeeds for unjoined remote guild");
            AssertEqual(1, (unjoinedMembers["MembersData"] as Newtonsoft.Json.Linq.JArray)?.Count ?? 0, "unjoined remote guild returns host leader entry");

            // Shadow live state sync: Declaration, Notice, RankNames, invalid DormThemeId guard, and new News update & push NotifyGuildData + NotifyRankName + live NotifyChatMessage.
            DrainNamedPushes(harness);
            P2PBridge.HandleEventLine($$"""
            {
                "event":"guild_state_sync",
                "from_peer":"{{verifiedGmNodeId}}",
                "snapshot":{
                    "summary":{
                        "guild_key":"{{remoteKey}}",
                        "host_peer_id":"{{verifiedGmNodeId}}",
                        "guild_id":{{remoteFedId}},
                        "source_guild_id":{{remoteSrcId}},
                        "name":"Infiniteloop",
                        "icon_id":1,
                        "level":3,
                        "declaration":"Updated Dec",
                        "notice":"Updated Notice",
                        "rank_names":"[{\"Id\":1,\"Name\":\"Boss\"}]",
                        "option":2,
                        "min_level":1,
                        "member_count":3,
                        "max_members":40,
                        "contribute_in_7_days":1100,
                        "dorm_theme_id":999999,
                        "leader_name":"reiserFS",
                        "created_at":1700000000,
                        "active":true
                    },
                    "members":[
                        {"peer_id":"{{verifiedGmNodeId}}","uid":{{hostUid}},"rank":1,"joined_at":1700000000,"contribute_in_7_days":700,"contribute_act":600,"contribute_history":1500,"popularity":40,"online_flag":1,"profile":{"name":"reiserFS","level":120} },
                        {"peer_id":"{{localNode}}","uid":{{localSynthUid}},"rank":4,"joined_at":1700001000,"profile":{"name":"LocalTest","level":120} },
                        {"peer_id":"{{thirdPeer}}","uid":1300000950,"rank":4,"joined_at":1700001500,"online_flag":1,"profile":{"name":"PeerB","level":90} }
                    ],
                    "news":[
                        {"id":1,"msg_id":1001,"time":1700000000,"params":["reiserFS"]},
                        {"id":2,"msg_id":1013,"time":{{newsTime}},"params":["LocalTest"]},
                        {"id":3,"msg_id":1002,"time":1700002000,"params":["4"]}
                    ]
                }
            }
            """);
            List<(string Name, byte[] Body)> syncPushes = DrainNamedPushes(harness);
            AssertEqual(true, syncPushes.Any(p => p.Name == nameof(NotifyGuildData)), "Declaration/Notice/Member sync pushes NotifyGuildData");
            AssertEqual(true, syncPushes.Any(p => p.Name == nameof(NotifyRankName)), "RankNames sync pushes NotifyRankName");
            AssertEqual(true, syncPushes.Any(p => p.Name == nameof(NotifyChatMessage) && MessagePack.MessagePackSerializer.Deserialize<NotifyChatMessage>(p.Body).Content?.Contains("upgraded to Lv.4") == true),
                "shadow state sync broadcasts live NotifyChatMessage for newly synced news");
            var updatedShadow = GuildModule.FindMembership(uid)!;
            AssertEqual("Updated Dec", updatedShadow.Declaration, "shadow Declaration synced live");
            AssertEqual("Updated Notice", updatedShadow.Notice, "shadow Notice synced live");
            AssertEqual(2, GuildDormModule.Theme(updatedShadow, 1).Id, "invalid remote DormThemeId=999999 ignored without corrupting persisted theme");

            // Untrusted hostile snapshot fields: level=99 clamped to MaxGuildLevel (10), news.id=long.MaxValue does not overflow NextSocialSequence, malformed rank_names sanitized, last_login_time clamped to uint.MaxValue, 131 valid DormBgms preserved.
            string allBgmsJson = string.Join(",", AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.guilddorm.GuildDormBgmTable>().Select(b => b.Id));
            DrainNamedPushes(harness);
            P2PBridge.HandleEventLine($$"""
            {
                "event":"guild_state_sync",
                "from_peer":"{{verifiedGmNodeId}}",
                "snapshot":{
                    "summary":{
                        "guild_key":"{{remoteKey}}",
                        "host_peer_id":"{{verifiedGmNodeId}}",
                        "guild_id":{{remoteFedId}},
                        "source_guild_id":{{remoteSrcId}},
                        "name":"Infiniteloop",
                        "icon_id":9999999,
                        "level":99,
                        "declaration":"Safe",
                        "notice":"Safe",
                        "rank_names":"{not-valid-json",
                        "option":2,
                        "min_level":1,
                        "member_count":3,
                        "max_members":40,
                        "dorm_bgms":[{{allBgmsJson}},9999999],
                        "leader_name":"reiserFS",
                        "created_at":1700000000,
                        "active":true
                    },
                    "members":[
                        {"peer_id":"{{verifiedGmNodeId}}","uid":{{hostUid}},"rank":1,"joined_at":1700000000,"last_login_time":{{long.MaxValue}},"online_flag":1,"profile":{"name":"reiserFS","level":120} },
                        {"peer_id":"{{localNode}}","uid":{{localSynthUid}},"rank":4,"joined_at":1700001000,"profile":{"name":"LocalTest","level":120} },
                        {"peer_id":"{{thirdPeer}}","uid":1300000950,"rank":4,"joined_at":1700001500,"online_flag":1,"profile":{"name":"PeerB","level":90} }
                    ],
                    "news":[
                        {"id":{{long.MaxValue}},"msg_id":3001,"time":{{long.MaxValue}},"params":[]}
                    ]
                }
            }
            """);
            var hardenedShadow = GuildModule.FindMembership(uid)!;
            int maxGuildLevel = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.guild.GuildLevelTable>().Max(r => r.Level);
            AssertEqual(maxGuildLevel, hardenedShadow.Level, "untrusted level=99 clamped to authoritative max guild level");
            AssertEqual(string.Empty, hardenedShadow.RankNames, "malformed RankNames sanitized to empty string");
            AssertEqual(AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.guilddorm.GuildDormBgmTable>().Count, hardenedShadow.DormBgms.Count,
                "all valid DormBgms preserved while unknown BGM ID dropped");
            // Login & Detail & subsequent chat continue working without throwing InvalidOperationException or OverflowException!
            GuildModule.PrepareLogin(harness.Session);
            Newtonsoft.Json.Linq.JObject hardenedDetail = GuildRpc(harness, nameof(GuildListDetailRequest), new GuildListDetailRequest { GuildId = 0 });
            AssertEqual(0, hardenedDetail.Value<int>("Code"), "shadow GuildListDetailRequest succeeds after hostile snapshot");
            Newtonsoft.Json.Linq.JObject hardenedMembers = GuildRpc(harness, nameof(GuildMemberDetailRequest), new GuildMemberDetailRequest { GuildId = 0 });
            var clampedLeader = (hardenedMembers["MembersData"] as Newtonsoft.Json.Linq.JArray)?.FirstOrDefault(m => m?["Id"]?.ToObject<uint>() == hostUid);
            AssertEqual(uint.MaxValue, clampedLeader?["LastLoginTime"]?.ToObject<uint>() ?? 0u, "untrusted long.MaxValue LastLoginTime clamped to uint.MaxValue");
            P2PBridge.HandleEventLine($$"""{"event":"guild_chat","guild_key":"{{remoteKey}}","from_peer":"{{verifiedGmNodeId}}","from_uid":{{hostUid}},"guild_rank_level":1,"msg":{"msg_type":1,"content":"still works","nick_name":"reiserFS","create_time":1700003000} }""");
            DrainNamedPushes(harness);

            // Shadow peer rejects local SetBgm / SetTheme mutations.
            Newtonsoft.Json.Linq.JObject shadowBgmRsp = GuildRpc(harness, nameof(GuildDormSetRoomBgmIdsRequest), new GuildDormSetRoomBgmIdsRequest { RoomId = 1, BgmIds = [1] });
            AssertEqual(20063338, shadowBgmRsp.Value<int>("Code"), "shadow guild rejects GuildDormSetRoomBgmIdsRequest");
            Newtonsoft.Json.Linq.JObject shadowThemeRsp = GuildRpc(harness, nameof(GuildDormSetRoomThemeRequest), new GuildDormSetRoomThemeRequest { RoomId = 1, ThemeId = 1 });
            AssertEqual(20063348, shadowThemeRsp.Value<int>("Code"), "shadow guild rejects GuildDormSetRoomThemeRequest");

            // Peer B leaving via guild_member_left pushes NotifyGuildData to shadow Peer C so member list refreshes.
            DrainNamedPushes(harness);
            P2PBridge.HandleEventLine($$"""{"event":"guild_member_left","from_peer":"{{thirdPeer}}","from_uid":1300000950,"guild_key":"{{remoteKey}}"}""");
            List<(string Name, byte[] Body)> shadowLeavePushes = DrainNamedPushes(harness);
            AssertEqual(true, shadowLeavePushes.Any(p => p.Name == nameof(NotifyGuildData)), "shadow peer receives NotifyGuildData when another member leaves");

            // Shadow kick push sends Type=6 with Value=0 (NOT localUid) so client does not skip kick exit/toast.
            DrainNamedPushes(harness);
            P2PBridge.HandleEventLine($$"""{"event":"guild_member_kicked","from_peer":"{{verifiedGmNodeId}}","guild_key":"{{remoteKey}}"}""");
            List<(string Name, byte[] Body)> kickShadowPushes = DrainNamedPushes(harness);
            NotifyGuildEvent? kickEv = kickShadowPushes
                .Where(p => p.Name == nameof(NotifyGuildEvent))
                .Select(p => MessagePack.MessagePackSerializer.Deserialize<NotifyGuildEvent>(p.Body))
                .FirstOrDefault(e => e.Type == 6);
            AssertEqual(true, kickEv is not null && kickEv.Value == 0u, "shadow kick sends NotifyGuildEvent Type=6 Value=0");

            // 2. Host flow: join news + system chat, GuildMemberStats sync, leave/kick news WITHOUT Type=12 or leader Type=6!
            var hosted = new AscNet.Common.Database.Guild
            {
                Id = 10_000_077u,
                Name = "HostSyncBureau",
                LeaderId = uid,
                Level = 3,
                Option = 1,
                MinLevel = 1,
                Active = true,
                Version = 1,
                MemberIds = [uid],
                Members = new() { [uid] = new() { Rank = 1, JoinedAt = 1_700_000_000, ActiveContribute = 100, TotalContribute = 200 } }
            };
            AscNet.Common.Database.Guild.collection.InsertOne(hosted);
            GuildModule.InvalidateMembershipCache(uid);
            string hostedKey = $"{localNode}:{hosted.Id}";
            string remoteMemberPeer = new('c', 64);
            const uint remoteMemberUid = 1300000977u;

            DrainNamedPushes(harness);
            TakeCommands();
            P2PBridge.HandleEventLine($$"""{"event":"guild_apply","from_peer":"{{remoteMemberPeer}}","from_uid":{{remoteMemberUid}},"guild_key":"{{hostedKey}}","profile":{"name":"BetaJoiner","level":100} }""");
            List<(string Name, byte[] Body)> joinPushes = DrainNamedPushes(harness);
            List<string> joinCmds = TakeCommands();
            AssertEqual(true, joinPushes.Any(p => p.Name == nameof(NotifyGuildEvent) && MessagePack.MessagePackSerializer.Deserialize<NotifyGuildEvent>(p.Body).Type == 12),
                "P2P direct join sends Type=12 once");
            AssertEqual(true, joinPushes.Any(p => p.Name == nameof(NotifyChatMessage) && MessagePack.MessagePackSerializer.Deserialize<NotifyChatMessage>(p.Body).Content?.Contains("BetaJoiner has joined the Command Bureau") == true),
                "P2P direct join broadcasts Bureau join system message");
            AssertEqual(true, joinCmds.Any(c => c.Contains("\"publish_guild_chat\"", StringComparison.Ordinal) && c.Contains($"\"msg_type\":{(int)ChatMsgType.System}", StringComparison.Ordinal)),
                "P2P direct join publishes Bureau system chat over P2P");

            // Remote member publishes contribution stats -> host updates P2PMembers, RecentContribution, and GuildMemberDetailRequest; rapid second update is throttled.
            TakeCommands();
            P2PBridge.HandleEventLine($$"""{"event":"guild_member_stats","from_peer":"{{remoteMemberPeer}}","from_uid":{{remoteMemberUid}},"guild_key":"{{hostedKey}}","stats":{"contribute_in_7_days":350,"contribute_act":220,"contribute_history":900,"popularity":45,"last_login_time":1700005000,"online_flag":1} }""");
            P2PBridge.HandleEventLine($$"""{"event":"guild_member_stats","from_peer":"{{remoteMemberPeer}}","from_uid":{{remoteMemberUid}},"guild_key":"{{hostedKey}}","stats":{"contribute_in_7_days":999,"contribute_act":999,"contribute_history":999,"popularity":99,"last_login_time":1700005001,"online_flag":1} }""");
            var hostAfterStats = AscNet.Common.Database.Guild.FindById(hosted.Id)!;
            AssertEqual(350, GuildModule.RecentContribution(hostAfterStats), "hosted RecentContribution sums remote member ContributeIn7Days (and throttles immediate spam)");
            Newtonsoft.Json.Linq.JObject hostMembers = GuildRpc(harness, nameof(GuildMemberDetailRequest), new GuildMemberDetailRequest { GuildId = 0 });
            var remoteRow = (hostMembers["MembersData"] as Newtonsoft.Json.Linq.JArray)?.FirstOrDefault(m => m?["Id"]?.ToObject<uint>() == remoteMemberUid);
            AssertEqual(220, remoteRow?["ContributeAct"]?.ToObject<int>() ?? -1, "hosted Hall of Honor shows remote member ContributeAct");
            AssertEqual(45, remoteRow?["Popularity"]?.ToObject<int>() ?? -1, "hosted roster shows remote member Popularity");
            AssertEqual(1, remoteRow?["OnlineFlag"]?.ToObject<int>() ?? -1, "hosted roster shows remote member online before disconnect");

            // peer_disconnected resets OnlineFlag to 0 on both GuildMemberDetailRequest and BuildP2PSnapshot!
            P2PBridge.HandleEventLine($$"""{"event":"peer_disconnected","peer_id":"{{remoteMemberPeer}}","uid":{{remoteMemberUid}}}""");
            Newtonsoft.Json.Linq.JObject hostMembersOffline = GuildRpc(harness, nameof(GuildMemberDetailRequest), new GuildMemberDetailRequest { GuildId = 0 });
            var remoteOfflineRow = (hostMembersOffline["MembersData"] as Newtonsoft.Json.Linq.JArray)?.FirstOrDefault(m => m?["Id"]?.ToObject<uint>() == remoteMemberUid);
            AssertEqual(0, remoteOfflineRow?["OnlineFlag"]?.ToObject<int>() ?? -1, "peer_disconnected clears OnlineFlag on GuildMemberDetailRequest");
            var snapOffline = GuildModule.BuildP2PSnapshot(AscNet.Common.Database.Guild.FindById(hosted.Id)!);
            AssertEqual(0, snapOffline.Members.First(m => m.Uid == remoteMemberUid).OnlineFlag, "peer_disconnected clears OnlineFlag in BuildP2PSnapshot");

            // Host kicks remote member: records leave news 1014, publishes system chat, does NOT send Type=6 OR Type=12 to leader!
            DrainNamedPushes(harness);
            TakeCommands();
            Newtonsoft.Json.Linq.JObject hostKickRsp = GuildRpc(harness, nameof(GuildKickMemberRequest), new GuildKickMemberRequest { OtherId = remoteMemberUid });
            AssertEqual(0, hostKickRsp.Value<int>("Code"), "host kicks remote member");
            List<(string Name, byte[] Body)> kickHostPushes = DrainNamedPushes(harness);
            List<string> kickHostCmds = TakeCommands();
            AssertEqual(false, kickHostPushes.Any(p => p.Name == nameof(NotifyGuildEvent) && MessagePack.MessagePackSerializer.Deserialize<NotifyGuildEvent>(p.Body).Type is 6 or 12),
                "kicking P2P member MUST NOT send Type=6 or Type=12 to host leader");
            AssertEqual(true, kickHostCmds.Any(c => c.Contains("\"publish_guild_chat\"", StringComparison.Ordinal) && c.Contains("has left the Command Bureau", StringComparison.Ordinal)),
                "kicking P2P member publishes Bureau leave system chat");

            // Remote member joins again then leaves via guild_member_left: records 1014 without sending Type=12!
            P2PBridge.HandleEventLine($$"""{"event":"guild_apply","from_peer":"{{remoteMemberPeer}}","from_uid":{{remoteMemberUid}},"guild_key":"{{hostedKey}}","profile":{"name":"BetaJoiner","level":100} }""");
            DrainNamedPushes(harness);
            TakeCommands();
            P2PBridge.HandleEventLine($$"""{"event":"guild_member_left","from_peer":"{{remoteMemberPeer}}","from_uid":{{remoteMemberUid}},"guild_key":"{{hostedKey}}"}""");
            List<(string Name, byte[] Body)> leavePushes = DrainNamedPushes(harness);
            AssertEqual(false, leavePushes.Any(p => p.Name == nameof(NotifyGuildEvent) && MessagePack.MessagePackSerializer.Deserialize<NotifyGuildEvent>(p.Body).Type == 12),
                "P2P member leave MUST NOT fire Type=12 (no duplicate Greetings)");
            AssertEqual(true, leavePushes.Any(p => p.Name == nameof(NotifyChatMessage) && MessagePack.MessagePackSerializer.Deserialize<NotifyChatMessage>(p.Body).Content?.Contains("BetaJoiner has left the Command Bureau") == true),
                "P2P member leave broadcasts Bureau leave system message");

            // 3. Dorm P2P: dorm_neighbor_up resets NextP2PSync to 0 and GetChannels includes remote players.
            var dormType = typeof(AscNet.GameServer.GuildDormRoomWorld);
            var roomsField = dormType.GetField("Rooms", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var roomsDict = (System.Collections.IDictionary)roomsField.GetValue(null)!;
            var roomStateType = dormType.GetNestedType("RoomState", System.Reflection.BindingFlags.NonPublic)!;
            var roomState = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(roomStateType);
            roomStateType.GetField("Data")!.SetValue(roomState, new GuildDormRoomData { DormId = (int)hosted.Id, RoomId = 1, ChannelId = 1, ThemeId = 1 });
            roomStateType.GetField("GuildKey")!.SetValue(roomState, hostedKey);
            roomStateType.GetField("NextP2PSync")!.SetValue(roomState, Environment.TickCount64 + 60_000L);
            roomStateType.GetField("RemotePlayers")!.SetValue(roomState, Activator.CreateInstance(roomStateType.GetField("RemotePlayers")!.FieldType)!);
            roomStateType.GetField("Players")!.SetValue(roomState, Activator.CreateInstance(roomStateType.GetField("Players")!.FieldType)!);
            var dormRoomKey = ((long)hosted.Id, 1, 1);
            roomsDict[dormRoomKey] = roomState;
            try
            {
                P2PBridge.HandleEventLine($$"""{"event":"dorm_neighbor_up","guild_key":"{{hostedKey}}","theme_id":1,"channel_id":1}""");
                AssertEqual(0L, (long)roomStateType.GetField("NextP2PSync")!.GetValue(roomState)!, "dorm_neighbor_up schedules immediate presence resync");
                P2PBridge.HandleEventLine($$"""{"event":"dorm_sync","from_peer":"{{remoteMemberPeer}}","from_uid":{{remoteMemberUid}},"state":{"guild_key":"{{hostedKey}}","theme_id":1,"channel_id":1,"player_name":"DormBuddy","character_id":1021001,"x":2.0,"y":0.0,"z":2.0,"angle":0.0,"state":1} }""");
                var channels = GuildDormRoomService.GetChannels(hosted.Id, 1);
                AssertEqual(1, channels.First(c => c.ChannelId == 1).MemberCount, "GuildDormRoomService.GetChannels includes remote P2P dorm players");

                // ResolveEnterCharacterId falls back to an owned dorm-eligible character when DefaultEnterCharacterId is unowned.
                var origChars = harness.Session.character.Characters.ToList();
                try
                {
                    int altRole = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.guilddorm.GuildDormRoleTable>()
                        .First(r => r.Id != GuildDormModule.Config.DefaultEnterCharacterId).Id;
                    harness.Session.character.Characters.Clear();
                    harness.Session.character.Characters.Add(new AscNet.Common.MsgPack.CharacterData { Id = (uint)altRole });
                    AssertEqual(altRole, GuildDormRoomWorld.ResolveEnterCharacterId(harness.Session, 0), "ResolveEnterCharacterId falls back to owned dorm character");
                }
                finally
                {
                    harness.Session.character.Characters = origChars;
                }
            }
            finally
            {
                roomsDict.Remove(dormRoomKey);
            }
        }
        finally
        {
            origSessions.TryRemove(sessionKey, out _);
            GuildModule.SetMembershipCache(uid, null);
            localPlayer.GuildState = origGuildState;
            localPlayer.PlayerData.Level = origLevel;
            P2PBridge.ResetForTests();
            AscNet.GameServer.PacketFactory.ReqHandlers.Clear();
            foreach (var kvp in origHandlers)
                AscNet.GameServer.PacketFactory.ReqHandlers.Add(kvp.Key, kvp.Value);
            AscNet.Common.Database.Guild.collection = origGuildCollection;
            AscNet.Common.Database.Player.collection = origPlayerCollection;
            AscNet.Common.Database.Inventory.collection = origInventoryCollection;
            AscNet.Common.Database.Character.collection = origCharacterCollection;
            AscNet.Common.Database.Stage.collection = origStageCollection;
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", origP2PEnv);
            client.DropDatabase(testDbName);
        }
    }

    private static void ValidateOfflinePersistedPeerProfiles()
    {
        P2PBridge.ResetForTests();
        try
        {
            const string peerId = "6101e87fde8926731a65c5a237ab4eec145d7ccb67889903413c1b1f035a632d";
            const uint peerUid = 1300000701u;
            const long lastSeen = 1_766_400_123L;

            // Offline peer delivered in status with persisted profile and updated_at.
            P2PBridge.HandleEventLine($$"""
                {"event":"status","node_id":"abcd1234","synthetic_uid":1200000001,"channels":[1],"peers":[
                    {"peer_id":"{{peerId}}","uid":{{peerUid}},"online":false,"updated_at":{{lastSeen}},"profile":{"name":"离线指挥官","level":112,"head_portrait_id":9000011,"head_frame_id":9000012,"medal_id":7,"sign":"Away"} }
                ]}
                """);

            AssertEqual(true, P2PBridge.TryGetRemotePlayerInfo(peerUid, out var info), "offline persisted peer resolves");
            AssertEqual("离线指挥官", info.Name, "offline peer real name");
            AssertEqual(112, info.Level, "offline peer real level");
            AssertEqual(9000011u, info.CurrHeadPortraitId, "offline peer portrait");
            AssertEqual(9000012, info.CurrHeadFrameId, "offline peer frame");
            AssertEqual(7, info.CurrMedalId, "offline peer medal");
            AssertEqual("Away", info.Sign, "offline peer sign");
            AssertEqual(false, info.IsOnline, "offline peer remains offline");
            AssertEqual((uint)lastSeen, info.LastLoginTime, "offline peer preserves updated_at");

            // Repeat status with null profile & updated_at=0 must not clobber cached profile or timestamp.
            P2PBridge.HandleEventLine($$"""
                {"event":"status","node_id":"abcd1234","synthetic_uid":1200000001,"channels":[1],"peers":[
                    {"peer_id":"{{peerId}}","uid":{{peerUid}},"online":false,"updated_at":0,"profile":null}
                ]}
                """);
            // Empty peer_profile payload must not clobber cached profile or timestamp either.
            P2PBridge.HandleEventLine($$"""
                {"event":"peer_profile","peer_id":"{{peerId}}","uid":{{peerUid}},"online":false,"profile":{"name":"  ","level":0} }
                """);

            AssertEqual(true, P2PBridge.TryGetRemotePlayerInfo(peerUid, out var afterNull), "offline peer still resolves after null/empty updates");
            AssertEqual("离线指挥官", afterNull.Name, "null/empty update keeps name");
            AssertEqual(112, afterNull.Level, "null/empty update keeps level");
            AssertEqual(9000011u, afterNull.CurrHeadPortraitId, "null/empty update keeps portrait");
            AssertEqual((uint)lastSeen, afterNull.LastLoginTime, "null/empty update keeps LastLoginTime");

            // Offline skeleton peer from status (profile: null) gets backfilled from world_chat_history without going online.
            const string histPeerId = "7701e87fde8926731a65c5a237ab4eec145d7ccb67889903413c1b1f035a9999";
            const uint histUid = 1300000702u;
            const long histTs = 1_766_400_500L;
            P2PBridge.HandleEventLine($$"""
                {"event":"status","node_id":"abcd1234","synthetic_uid":1200000001,"channels":[1],"peers":[
                    {"peer_id":"{{histPeerId}}","uid":{{histUid}},"online":false,"updated_at":0,"profile":null}
                ]}
                """);
            P2PBridge.HandleEventLine($$"""
                {"event":"world_chat_history","channel":1,"messages":[
                    {"from_peer":"{{histPeerId}}","from_uid":{{histUid}},"msg_id":"hist-backfill-1","msg":{"msg_type":1,"content":"hi earlier","nick_name":"HistPeer","create_time":{{histTs}},"profile":{"name":"HistPeer","level":98,"head_portrait_id":9000015} } }
                ]}
                """);

            AssertEqual(true, P2PBridge.TryGetRemotePlayerInfo(histUid, out var backfilled), "skeleton peer resolved after history backfill");
            AssertEqual("HistPeer", backfilled.Name, "history backfill populates name");
            AssertEqual(98, backfilled.Level, "history backfill populates level");
            AssertEqual(9000015u, backfilled.CurrHeadPortraitId, "history backfill populates portrait");
            AssertEqual(false, backfilled.IsOnline, "history backfill keeps peer offline");
            AssertEqual((uint)histTs, backfilled.LastLoginTime, "history backfill uses message timestamp");

            // Legacy status omitting updated_at must preserve existing LastLoginTime, and older status must not regress it.
            P2PBridge.HandleEventLine($$"""
                {"event":"status","node_id":"abcd1234","synthetic_uid":1200000001,"channels":[1],"peers":[
                    {"peer_id":"{{peerId}}","uid":{{peerUid}},"online":false,"profile":{"name":"离线指挥官","level":112,"head_portrait_id":9000011} },
                    {"peer_id":"{{peerId}}","uid":{{peerUid}},"online":false,"updated_at":{{lastSeen - 100}},"profile":{"name":"离线指挥官","level":112,"head_portrait_id":9000011} }
                ]}
                """);
            AssertEqual(true, P2PBridge.TryGetRemotePlayerInfo(peerUid, out var afterLegacy), "peer resolves after legacy/older status");
            AssertEqual((uint)lastSeen, afterLegacy.LastLoginTime, "legacy or older offline status does not regress LastLoginTime");

            // world_chat_history must not overwrite an existing meaningful offline peer even with a newer create_time.
            P2PBridge.HandleEventLine($$"""
                {"event":"world_chat_history","channel":1,"messages":[
                    {"from_peer":"{{peerId}}","from_uid":{{peerUid}},"msg_id":"hist-skip-existing","msg":{"msg_type":1,"content":"old","nick_name":"OldName","create_time":{{lastSeen + 500}},"profile":{"name":"OldName","level":10,"head_portrait_id":1} } }
                ]}
                """);
            AssertEqual(true, P2PBridge.TryGetRemotePlayerInfo(peerUid, out var afterHistSkip), "peer resolves after history skip");
            AssertEqual("离线指挥官", afterHistSkip.Name, "history does not overwrite meaningful cached profile");
            AssertEqual(112, afterHistSkip.Level, "history does not overwrite cached level");
            AssertEqual((uint)lastSeen, afterHistSkip.LastLoginTime, "history does not bump cached LastLoginTime");
        }
        finally
        {
            P2PBridge.ResetForTests();
        }
    }

    private static void ValidateP2PBigWorldHub(
        LoopbackSessionHarness harness,
        AscNet.Common.Database.Player localPlayer,
        string verifiedGmNodeId)
    {
        string? origP2PEnv = Environment.GetEnvironmentVariable("ASCNET_P2P_ENABLED");
        var origHandlers = new Dictionary<string, AscNet.GameServer.RequestPacketHandlerDelegate>(AscNet.GameServer.PacketFactory.ReqHandlers);
        int origWorldId = harness.Session.BigWorldWorldId;
        var origBwState = localPlayer.BigWorldState;
        var origFriends = new Dictionary<uint, uint>(localPlayer.Social.Friends);

        try
        {
            DrainPushes(harness, "drain prior test pushes");
            P2PBridge.ResetForTests();
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
            AscNet.GameServer.PacketFactory.ReqHandlers.Clear();
            AscNet.GameServer.PacketFactory.LoadPacketHandlers();

            localPlayer.BigWorldState = new AscNet.Common.Database.BigWorldPlayerState
            {
                LastWorldId = 1001,
                LastLevelId = 4001,
                CurNpcPos = 0,
            };
            harness.Session.BigWorldWorldId = 1001;
            int localTeamUuid = BigWorldModule.PlayerNpcUuid(0);
            int followerLuciaUuid = BigWorldModule.ServerUuid(10);
            BigWorldActors.OnLevelSnapshot(harness.Session, 4001, 20, [], [(700004, followerLuciaUuid)]);
            BigWorldActors.SetTeamUuids(harness.Session, 4001, [localTeamUuid]);

            // 1. Entering public hub 4001 registers session; non-hub 4003 (Lounge) does not.
            BigWorldP2PHub.OnLevelEntered(harness.Session, 4003);
            AssertEqual(false, BigWorldP2PHub.TryGetActiveHubLevel(harness.Session, out _), "non-hub level 4003 does not activate P2P hub");

            BigWorldP2PHub.OnLevelEntered(harness.Session, 4001);
            AssertEqual(true, BigWorldP2PHub.TryGetActiveHubLevel(harness.Session, out int activeHub) && activeHub == 4001, "public hub 4001 activates P2P hub");

            // 2. Receiving bigworld_sync for a remote peer spawns XNpc (+ weapon XEquip) under ServerControllerId with collision-ignore.
            const uint peerUid = 1300000801u;
            int validNpcId = BigWorldModule.BuildNpcList(localPlayer)[0].Id;
            P2PBridge.HandleEventLine($$"""
                {"event":"bigworld_sync","from_peer":"{{verifiedGmNodeId}}","from_uid":{{peerUid}},"state":{
                    "level_id":4001,"player_name":"reiserFS","npc_id":{{validNpcId}},"character_id":1001,"fashion_id":100101,
                    "is_player_self":true,"gender":1,"parts":[[101,1],[102,2]],
                    "x":575.5,"y":144.6,"z":1341.0,"qx":0.0,"qy":0.5,"qz":0.0,"qw":0.866,
                    "pos_sync_type":1,"rot_sync_type":1,"move_type":1,"on_air_type":0,"is_on_move_platform":false
                } }
                """);

            object?[] repArr = ReadPushPayload<object?[]>(harness, "XRpcActorReplicate", "remote player XNpc replicate", maxPacketsToRead: 8);
            AssertEqual("XNpc", repArr[0]?.ToString(), "replicated actor type is XNpc");
            AssertEqual((int)BigWorldXRpc.ServerControllerId, BigWorldXRpc.ToInt(repArr[2]), "remote XNpc uses ServerControllerId 15");
            AssertEqual(4001, BigWorldXRpc.ToInt(repArr[3]), "remote XNpc level is 4001");
            int spawnedNpcUuid = BigWorldXRpc.ToInt(repArr[5]);
            AssertEqual(true, spawnedNpcUuid > BigWorldModule.ServerUuid(20), "remote XNpc uses fresh dynamic ServerUuid");
            byte[] repNpcBytes = (byte[])repArr[1]!;
            object?[] repNpcFields = MessagePack.MessagePackSerializer.Deserialize<object?[]>(repNpcBytes, AscNet.GameServer.Packet.InboundOptions);
            AssertEqual(28, repNpcFields.Length, "remote XNpc writes 28-field XRepNpc with DamageAttribSourceNpcUUID");
            AssertEqual(false, repNpcFields[5], "remote XNpc IsPlayer is false");
            AssertEqual(unchecked((int)peerUid), BigWorldXRpc.ToInt(repNpcFields[24]), "remote XNpc tags peer UID in XLua-wrapped DamageAttribSourceNpcUUID");
            AssertEqual(0, BigWorldXRpc.ToInt(repNpcFields[25]), "remote XNpc keeps SpawnerPlaceId 0 so SetSpawner does not error");
            var repNpcData = MessagePack.MessagePackSerializer.Deserialize<Theatre5WorldNpcData>(
                MessagePack.MessagePackSerializer.Serialize(repNpcFields[0]), AscNet.GameServer.Packet.InboundOptions);
            AssertEqual(unchecked((int)peerUid), repNpcData.Character?.CreateTime ?? 0, "remote XNpc tags peer UID in Character.CreateTime");
            AssertEqual(true, repNpcData.AttribsData is null, "remote XNpcData leaves AttribsData null");
            // Multi-hop bigworld_sync caches sender name for GetPlayerInfoListRequest nameplates.
            AssertEqual(true, P2PBridge.TryGetRemotePlayerInfo(peerUid, out var syncedPeerInfo), "bigworld_sync caches multi-hop peer profile");
            AssertEqual($"{P2PBridge.GmTagPrefix}reiserFS", syncedPeerInfo.Name, "bigworld_sync cached peer preserves GM tag");

            // Drain any weapon XEquip replicates.
            int expectedEquips = BigWorldModule.NpcWeaponEquipIds(validNpcId).Count;
            for (int i = 0; i < expectedEquips; i++)
            {
                object?[] eqArr = ReadPushPayload<object?[]>(harness, "XRpcActorReplicate", $"remote player XEquip {i}", maxPacketsToRead: 4);
                AssertEqual("XEquip", eqArr[0]?.ToString(), "weapon child actor is XEquip");
                AssertEqual(spawnedNpcUuid, BigWorldXRpc.ToInt(eqArr[6]), "weapon ParentUUID matches remote XNpc");
            }

            // 3. Subsequent pose update with same avatar sends native XRpcNpcPositionAndRotation (header 10, 15 inline values), not a re-spawn.
            string moved = $$"""
                {"event":"bigworld_sync","from_peer":"{{verifiedGmNodeId}}","from_uid":{{peerUid}},"state":{
                    "level_id":4001,"player_name":"reiserFS","npc_id":{{validNpcId}},"character_id":1001,"fashion_id":100101,
                    "is_player_self":true,"gender":1,"parts":[[101,1],[102,2]],
                    "x":580.0,"y":145.2,"z":1345.0,"qx":0.0,"qy":0.707,"qz":0.0,"qw":0.707,
                    "pos_sync_type":1,"rot_sync_type":1,"move_type":8,"on_air_type":1,"is_on_move_platform":false
                } }
                """;
            // Peers' movements must not wait for a request of the player, which may itself be waiting for the bridge reader.
            lock (AscNet.GameServer.Session.GetPlayerOperationLock(localPlayer.PlayerData.Id))
                AssertEqual(true, Task.Run(() => P2PBridge.HandleEventLine(moved, asyncStateEvents: true)).Wait(5_000), "movement is applied during a request");
            byte[] movePushRaw = ReadRawPush(harness, "XRpcComponentAction", "remote player move sync", maxPacketsToRead: 4);
            AssertEqual(true, BigWorldXRpc.TryRead(movePushRaw, out string moveRpcName, out byte[] moveArgs, out int moveLevelId, out int moveActorUuid), "move push parses cleanly");
            AssertEqual("XRpcNpcPositionAndRotation", moveRpcName, "native XRpcNpcPositionAndRotation RPC name");
            AssertEqual(4001, moveLevelId, "move push levelId");
            AssertEqual(spawnedNpcUuid, moveActorUuid, "move push targets remote XNpc UUID");
            AssertEqual(true, BigWorldModule.TryParseNpcPositionAndRotation(moveArgs, out BigWorldNpcPoseUpdate parsedPose), "7.0 wire pose parses back cleanly");
            AssertEqual(580.0f, parsedPose.X, "parsed X");
            AssertEqual(8, parsedPose.MoveType, "parsed sprint MoveType");
            AssertEqual(1, parsedPose.OnAirType, "parsed airborne OnAirType");

            // 3b. Native XRpcNpcSyncBehavior relay (DoSitDown=36, DoSitUp=37, photo pose=33) + forbidden behavior rejection (13, 14, 41).
            P2PBridge.HandleEventLine($$"""
                {"event":"bigworld_behavior","level_id":4001,"from_peer":"{{verifiedGmNodeId}}","from_uid":{{peerUid}},
                 "behavior":{"behavior_type":41,"ints":[999]} }
                """);
            P2PBridge.HandleEventLine($$"""
                {"event":"bigworld_behavior","level_id":4001,"from_peer":"{{verifiedGmNodeId}}","from_uid":{{peerUid}},
                 "behavior":{"behavior_type":13,"ints":[-1]} }
                """);
            P2PBridge.HandleEventLine($$"""
                {"event":"bigworld_behavior","level_id":4001,"from_peer":"{{verifiedGmNodeId}}","from_uid":{{peerUid}},
                 "behavior":{"behavior_type":14,"ints":[999,0,-1]} }
                """);
            P2PBridge.HandleEventLine($$"""
                {"event":"bigworld_behavior","level_id":4001,"from_peer":"{{verifiedGmNodeId}}","from_uid":{{peerUid}},
                 "behavior":{"behavior_type":33,"ints":[999999,{{BigWorldP2PHub.PhotoPoseBehaviorMsgType}},0]} }
                """);
            AssertEqual(false, harness.TryReadAvailablePacket("forbidden behaviors 13/14/41 and invalid photo pose rejected", out _), "forbidden/invalid behaviors emit no push");

            P2PBridge.HandleEventLine($$"""
                {"event":"bigworld_behavior","level_id":4001,"from_peer":"{{verifiedGmNodeId}}","from_uid":{{peerUid}},
                 "behavior":{"behavior_type":36,"float3":[[581.5,144.6,1346.0],[0.0,180.0,0.0]]} }
                """);
            byte[] sitPushRaw = ReadRawPush(harness, "XRpcActorAction", "remote peer DoSitDown behavior", maxPacketsToRead: 4);
            AssertEqual(true, BigWorldXRpc.TryRead(sitPushRaw, out string sitRpc, out byte[] sitArgs, out int sitLvl, out int sitTarget), "DoSitDown push parses");
            AssertEqual("XRpcNpcSyncBehavior", sitRpc, "DoSitDown RPC name");
            AssertEqual(4001, sitLvl, "DoSitDown level");
            AssertEqual(spawnedNpcUuid, sitTarget, "DoSitDown targets spawned remote XNpc");
            AssertEqual(true, BigWorldModule.TryParseNpcSyncBehavior(sitArgs, out P2PBigWorldBehavior parsedSit), "DoSitDown 7.0 wire payload round-trips");
            AssertEqual(BigWorldP2PHub.BehaviorDoSitDown, parsedSit.BehaviorType, "DoSitDown behavior type");
            AssertEqual(2, parsedSit.Float3.Count, "DoSitDown Float3 count");
            AssertEqual(581.5f, parsedSit.Float3[0][0], "DoSitDown pos X");
            AssertEqual(180.0f, parsedSit.Float3[1][1], "DoSitDown rot Y");

            // Stale in-flight bigworld_sync (is_sitting=false) right after DoSitDown must not immediately pop peer back up.
            P2PBridge.HandleEventLine($$"""
                {"event":"bigworld_sync","from_peer":"{{verifiedGmNodeId}}","from_uid":{{peerUid}},"state":{
                    "level_id":4001,"player_name":"reiserFS","npc_id":{{validNpcId}},"character_id":1001,"fashion_id":100101,
                    "is_player_self":true,"gender":1,"parts":[[101,1],[102,2]],
                    "x":581.5,"y":144.6,"z":1346.0,"qx":0.0,"qy":1.0,"qz":0.0,"qw":0.0,
                    "is_sitting":false
                } }
                """);
            AssertEqual(false, harness.TryReadAvailablePacket("stale sync during sit grace must not send DoSitUp or move", out _), "gossip reordering grace preserves fresh DoSitDown");

            P2PBridge.HandleEventLine($$"""
                {"event":"bigworld_behavior","level_id":4001,"from_peer":"{{verifiedGmNodeId}}","from_uid":{{peerUid}},
                 "behavior":{"behavior_type":37} }
                """);
            byte[] standPushRaw = ReadRawPush(harness, "XRpcActorAction", "remote peer DoSitUp behavior", maxPacketsToRead: 4);
            AssertEqual(true, BigWorldXRpc.TryRead(standPushRaw, out string standRpc, out byte[] standArgs, out _, out int standTarget), "DoSitUp push parses");
            AssertEqual("XRpcNpcSyncBehavior", standRpc, "DoSitUp RPC name");
            AssertEqual(spawnedNpcUuid, standTarget, "DoSitUp targets spawned remote XNpc");
            AssertEqual(true, BigWorldModule.TryParseNpcSyncBehavior(standArgs, out P2PBigWorldBehavior parsedStand), "DoSitUp payload round-trips");
            AssertEqual(BigWorldP2PHub.BehaviorDoSitUp, parsedStand.BehaviorType, "DoSitUp behavior type");

            // Authoritative photo pose from BigWorldPhotographActions.tsv (non-Stand1) rewrites Ints[2] to spawnedNpcUuid.
            int samplePoseActionId = BigWorldModule.PhotographPoseActions.Value
                .Where(kv => !string.Equals(kv.Value, "Stand1", StringComparison.Ordinal))
                .OrderBy(kv => kv.Key)
                .Select(kv => kv.Key)
                .First();
            P2PBridge.HandleEventLine($$"""
                {"event":"bigworld_behavior","level_id":4001,"from_peer":"{{verifiedGmNodeId}}","from_uid":{{peerUid}},
                 "behavior":{"behavior_type":33,"ints":[{{samplePoseActionId}},{{BigWorldP2PHub.PhotoPoseBehaviorMsgType}},0]} }
                """);
            byte[] posePushRaw = ReadRawPush(harness, "XRpcActorAction", "remote peer photo pose behavior", maxPacketsToRead: 4);
            AssertEqual(true, BigWorldXRpc.TryRead(posePushRaw, out string poseRpc, out byte[] poseArgs, out _, out int poseTarget), "photo pose push parses");
            AssertEqual("XRpcNpcSyncBehavior", poseRpc, "photo pose RPC name");
            AssertEqual(spawnedNpcUuid, poseTarget, "photo pose targets spawned remote XNpc");
            AssertEqual(true, BigWorldModule.TryParseNpcSyncBehavior(poseArgs, out P2PBigWorldBehavior parsedPhoto), "photo pose wire payload round-trips");
            AssertEqual(BigWorldP2PHub.BehaviorDoBehavior2ScriptEvent, parsedPhoto.BehaviorType, "photo pose behavior type 33");
            AssertEqual(3, parsedPhoto.Ints.Count, "photo pose Ints count");
            AssertEqual(samplePoseActionId, parsedPhoto.Ints[0], "photo pose action id preserved");
            AssertEqual(BigWorldP2PHub.PhotoPoseBehaviorMsgType, parsedPhoto.Ints[1], "photo pose msgType preserved");
            AssertEqual(spawnedNpcUuid, parsedPhoto.Ints[2], "photo pose rewrites tail UUID to local spawnedNpcUuid");

            // Local XRpcActorAction("XRpcNpcSyncBehavior") from active player publishes; follower Lucia & forbidden type 41 do not.
            P2PBridge.SetConnectedForTests(true);
            while (P2PBridge.TryDequeueOutboundCommandForTests(out _)) { }
            byte[] luciaSitReq = BigWorldXRpc.ActorAction("XRpcNpcSyncBehavior",
                BigWorldModule.BuildNpcSyncBehaviorArgs(new P2PBigWorldBehavior { BehaviorType = 36, Float3 = [[1f, 2f, 3f], [0f, 90f, 0f]] }),
                4001, followerLuciaUuid, target: BigWorldXRpc.ServerControllerId);
            InvokeRawRequestHandler("XRpcActorAction", harness.Session, 81_003, luciaSitReq);
            ReadResponsePayload<XRpcActorActionResponse>(harness, 81_003, nameof(XRpcActorActionResponse), "lucia sit resp");
            AssertEqual(false, P2PBridge.TryDequeueOutboundCommandForTests(out _), "follower Lucia behavior is never published");

            byte[] forbiddenReq = BigWorldXRpc.ActorAction("XRpcNpcSyncBehavior",
                BigWorldModule.BuildNpcSyncBehaviorArgs(new P2PBigWorldBehavior { BehaviorType = 41, Ints = [12345] }),
                4001, localTeamUuid, target: BigWorldXRpc.ServerControllerId);
            InvokeRawRequestHandler("XRpcActorAction", harness.Session, 81_004, forbiddenReq);
            ReadResponsePayload<XRpcActorActionResponse>(harness, 81_004, nameof(XRpcActorActionResponse), "forbidden behavior resp");
            AssertEqual(false, P2PBridge.TryDequeueOutboundCommandForTests(out _), "forbidden behavior 41 is never published");

            byte[] localSitReq = BigWorldXRpc.ActorAction("XRpcNpcSyncBehavior",
                BigWorldModule.BuildNpcSyncBehaviorArgs(new P2PBigWorldBehavior { BehaviorType = 36, Float3 = [[574f, 144.6f, 1340f], [0f, 45f, 0f]] }),
                4001, localTeamUuid, target: BigWorldXRpc.ServerControllerId);
            InvokeRawRequestHandler("XRpcActorAction", harness.Session, 81_005, localSitReq);
            ReadResponsePayload<XRpcActorActionResponse>(harness, 81_005, nameof(XRpcActorActionResponse), "local sit resp");
            AssertEqual(true, P2PBridge.TryDequeueOutboundCommandForTests(out string sitCmd)
                && sitCmd.Contains("\"publish_bigworld_behavior\"", StringComparison.Ordinal)
                && sitCmd.Contains("\"behavior_type\":36", StringComparison.Ordinal), "local player DoSitDown publishes bigworld_behavior");
            AssertEqual(true, P2PBridge.TryDequeueOutboundCommandForTests(out string sitSyncCmd)
                && sitSyncCmd.Contains("\"publish_bigworld_sync\"", StringComparison.Ordinal)
                && sitSyncCmd.Contains("\"is_sitting\":true", StringComparison.Ordinal), "local player DoSitDown immediately publishes updated bigworld_sync");
            P2PBridge.SetConnectedForTests(false);

            // Late-joiner spawn while already seated immediately sends follow-up DoSitDown after XRpcActorReplicate.
            const uint seatedPeerUid = 1300000809u;
            P2PBridge.HandleEventLine($$"""
                {"event":"bigworld_sync","from_peer":"seatedPeer","from_uid":{{seatedPeerUid}},"state":{
                    "level_id":4001,"player_name":"SeatedPeer","npc_id":{{validNpcId}},
                    "x":576.0,"y":144.6,"z":1342.0,"qx":0.0,"qy":0.0,"qz":0.0,"qw":1.0,
                    "is_sitting":true,"sit_pos":[576.0,144.6,1342.0],"sit_rot":[0.0,90.0,0.0]
                } }
                """);
            object?[] seatedRep = ReadPushPayload<object?[]>(harness, "XRpcActorReplicate", "seated late-join peer XNpc", maxPacketsToRead: 4);
            int seatedNpcUuid = BigWorldXRpc.ToInt(seatedRep[5]);
            for (int i = 0; i < expectedEquips; i++)
                ReadPushPayload<object?[]>(harness, "XRpcActorReplicate", $"seated peer equip {i}", maxPacketsToRead: 4);
            byte[] lateSitPush = ReadRawPush(harness, "XRpcActorAction", "late-join seated DoSitDown follow-up", maxPacketsToRead: 4);
            AssertEqual(true, BigWorldXRpc.TryRead(lateSitPush, out string lateSitRpc, out byte[] lateSitArgs, out _, out int lateSitUuid), "late-join DoSitDown parses");
            AssertEqual("XRpcNpcSyncBehavior", lateSitRpc, "late-join DoSitDown RPC");
            AssertEqual(seatedNpcUuid, lateSitUuid, "late-join DoSitDown targets seated peer");
            AssertEqual(true, BigWorldModule.TryParseNpcSyncBehavior(lateSitArgs, out P2PBigWorldBehavior lateSitBeh) && lateSitBeh.BehaviorType == 36, "late-join follow-up is DoSitDown");
            P2PBridge.HandleEventLine($$"""{"event":"bigworld_exit","from_peer":"seatedPeer","from_uid":{{seatedPeerUid}},"level_id":4001}""");
            for (int i = 0; i < expectedEquips + 1; i++)
                ReadRawPush(harness, "XRpcCommon", $"seated peer remove actor {i}", maxPacketsToRead: 4);

            // 4. Invalid NpcId AND non-playable Npc.tsv row without DlcWorldAttrib (e.g. 9001, 105403) are rejected cleanly.
            P2PBridge.HandleEventLine($$"""
                {"event":"bigworld_sync","from_peer":"{{verifiedGmNodeId}}","from_uid":1300000802,"state":{
                    "level_id":4001,"player_name":"Bad","npc_id":9999999,"x":0,"y":0,"z":0,"qx":0,"qy":0,"qz":0,"qw":1
                } }
                """);
            P2PBridge.HandleEventLine($$"""
                {"event":"bigworld_sync","from_peer":"{{verifiedGmNodeId}}","from_uid":1300000803,"state":{
                    "level_id":4001,"player_name":"BadAttrib","npc_id":105403,"x":0,"y":0,"z":0,"qx":0,"qy":0,"qz":0,"qw":1
                } }
                """);
            AssertEqual(false, harness.TryReadAvailablePacket("invalid or non-playable npc_id ignored", out _), "invalid/non-playable npc_id emits no replicate");

            // 5. Follower Lucia (LevelNpc) pose report does not overwrite local player pose in BigWorldP2PHub.
            byte[] luciaMove = BigWorldXRpc.ComponentAction(
                "XRpcNpcPositionAndRotation",
                BigWorldModule.BuildNpcPositionAndRotationArgs(10f, 20f, 30f, 0f, 0f, 0f, 1f, 0, 0, 1, 0, false, 1),
                4001, followerLuciaUuid, target: BigWorldXRpc.ServerControllerId);
            InvokeRawRequestHandler("XRpcComponentAction", harness.Session, 81_001, luciaMove);
            ReadResponsePayload<XRpcComponentActionResponse>(harness, 81_001, nameof(XRpcComponentActionResponse), "lucia move resp");
            AssertEqual(true, localPlayer.BigWorldState.LastPosition is null, "follower Lucia pose never saved as local player pose");

            // Local active player pose (7.0 format with array header 10 + 15 inline values) saves cleanly.
            byte[] playerMove = BigWorldXRpc.ComponentAction(
                "XRpcNpcPositionAndRotation",
                BigWorldModule.BuildNpcPositionAndRotationArgs(574f, 144.6f, 1340f, 0f, 0f, 0f, 1f, 1, 1, 1, 0, false, 2),
                4001, localTeamUuid, target: BigWorldXRpc.ServerControllerId);
            InvokeRawRequestHandler("XRpcComponentAction", harness.Session, 81_002, playerMove);
            ReadResponsePayload<XRpcComponentActionResponse>(harness, 81_002, nameof(XRpcComponentActionResponse), "player move resp");
            AssertEqual(574.0, localPlayer.BigWorldState.LastPosition?.X ?? -1.0, "local player 7.0 format pose persisted");

            // 6. Babylonia Hub Chat (bigworld_chat) delivers ChatChannelType.Room to hub 4001 only (isolated from 5001).
            P2PBridge.HandleEventLine($$"""
                {"event":"bigworld_chat","level_id":5001,"from_peer":"{{verifiedGmNodeId}}","from_uid":{{peerUid}},"msg":{"msg_type":1,"content":"wrong hub","nick_name":"reiserFS","create_time":1766400900} }
                """);
            AssertEqual(false, harness.TryReadAvailablePacket("hub 5001 chat ignored in 4001", out _), "other hub chat not delivered");

            P2PBridge.HandleEventLine($$"""
                {"event":"bigworld_chat","level_id":4001,"from_peer":"{{verifiedGmNodeId}}","from_uid":{{peerUid}},"msg":{"msg_type":1,"content":"hello babylonia","nick_name":"reiserFS","create_time":1766400901} }
                """);
            NotifyChatMessage hubChat = ReadPushPayload<NotifyChatMessage>(harness, nameof(NotifyChatMessage), "hub 4001 chat", maxPacketsToRead: 4);
            AssertEqual(ChatChannelType.Room, hubChat.ChannelType, "hub chat uses ChatChannelType.Room");
            AssertEqual("hello babylonia", hubChat.Content, "hub chat content");
            AssertEqual($"{P2PBridge.GmTagPrefix}reiserFS", hubChat.NickName, "hub chat preserves GM tag");

            // 7. Remote exit despawns remote XNpc + equips cleanly via XRpcRemoveActor.
            P2PBridge.HandleEventLine($$"""{"event":"bigworld_exit","from_peer":"{{verifiedGmNodeId}}","from_uid":{{peerUid}},"level_id":4001}""");
            HashSet<int> removedUuids = [];
            for (int i = 0; i < expectedEquips + 1; i++)
            {
                byte[] remRaw = ReadRawPush(harness, "XRpcCommon", $"remove actor {i}", maxPacketsToRead: 4);
                AssertEqual(true, BigWorldXRpc.TryRead(remRaw, out string remRpc, out byte[] remArgs, out int remLevel, out _), "remove push parses");
                AssertEqual("XRpcRemoveActor", remRpc, "remove RPC name");
                AssertEqual(4001, remLevel, "remove level");
                object?[] remVals = MessagePack.MessagePackSerializer.Deserialize<object?[]>(remArgs, AscNet.GameServer.Packet.InboundOptions);
                removedUuids.Add(BigWorldXRpc.ToInt(remVals[1]));
            }
            AssertEqual(true, removedUuids.Contains(spawnedNpcUuid), "remote XNpc removed on bigworld_exit");

            // 8. MaxVisibleRemotePeers (24) prioritizes friends over closer strangers.
            const uint friendUid = 1300000950u;
            localPlayer.Social.Friends[friendUid] = 1_766_400_000u;
            for (int i = 0; i < BigWorldP2PHub.MaxVisibleRemotePeers; i++)
            {
                uint uid = 1300000900u + (uint)i;
                P2PBridge.HandleEventLine($$"""
                    {"event":"bigworld_sync","from_peer":"peer{{i}}","from_uid":{{uid}},"state":{
                        "level_id":4001,"player_name":"Stranger{{i}}","npc_id":{{validNpcId}},
                        "x":{{574 + i}},"y":144.6,"z":1340.0,"qx":0,"qy":0,"qz":0,"qw":1
                    } }
                    """);
            }
            // Who counts as a friend is read on the maintenance tick, not for every movement.
            BigWorldP2PHub.TickForTests();
            DrainPushes(harness, "drain 24 spawns");

            // Farther friend (distance 500m) must evict the farthest stranger and spawn.
            P2PBridge.HandleEventLine($$"""
                {"event":"bigworld_sync","from_peer":"friendPeer","from_uid":{{friendUid}},"state":{
                    "level_id":4001,"player_name":"BestFriend","npc_id":{{validNpcId}},
                    "x":1074.0,"y":144.6,"z":1340.0,"qx":0,"qy":0,"qz":0,"qw":1
                } }
                """);
            byte[] evictRaw = ReadRawPush(harness, "XRpcCommon", "evict farthest stranger", maxPacketsToRead: 8);
            AssertEqual(true, BigWorldXRpc.TryRead(evictRaw, out string evictRpc, out _, out _, out _) && evictRpc == "XRpcRemoveActor", "farthest stranger evicted");
            object?[] friendRep = ReadPushPayload<object?[]>(harness, "XRpcActorReplicate", "friend spawned despite distance", maxPacketsToRead: 8);
            AssertEqual("XNpc", friendRep[0]?.ToString(), "friend XNpc spawned");

            // 9. Idle timeout sweep & heartbeat via maintenance tick + bridge reconnect re-publish.
            DrainPushes(harness, "drain before timeout sweep");
            P2PBridge.SetConnectedForTests(true);
            while (P2PBridge.TryDequeueOutboundCommandForTests(out _)) { }
            BigWorldP2PHub.TickForTests(Environment.TickCount64 + 20_000);
            byte[] expiredRaw = ReadRawPush(harness, "XRpcCommon", "idle timeout sweep removes expired peer", maxPacketsToRead: 8);
            AssertEqual(true, BigWorldXRpc.TryRead(expiredRaw, out string expRpc, out _, out _, out _) && expRpc == "XRpcRemoveActor", "maintenance tick despawns timed-out peers");
            AssertEqual(true, P2PBridge.TryDequeueOutboundCommandForTests(out string heartbeatCmd) && heartbeatCmd.Contains("\"publish_bigworld_sync\"", StringComparison.Ordinal), "maintenance tick publishes idle local heartbeat");

            while (P2PBridge.TryDequeueOutboundCommandForTests(out _)) { }
            BigWorldP2PHub.OnBridgeReconnected();
            AssertEqual(true, P2PBridge.TryDequeueOutboundCommandForTests(out string reconnectCmd) && reconnectCmd.Contains("\"publish_bigworld_sync\"", StringComparison.Ordinal), "bridge reconnect re-publishes active hub session");

            BigWorldP2PHub.OnLeaveHub(harness.Session, sendDespawns: false);
            AssertEqual(false, BigWorldP2PHub.TryGetActiveHubLevel(harness.Session, out _), "leaving hub clears session state");
        }
        finally
        {
            BigWorldP2PHub.OnLeaveHub(harness.Session, sendDespawns: false);
            localPlayer.Social.Friends.Clear();
            foreach (var kvp in origFriends) localPlayer.Social.Friends[kvp.Key] = kvp.Value;
            localPlayer.BigWorldState = origBwState;
            harness.Session.BigWorldWorldId = origWorldId;
            P2PBridge.ResetForTests();
            AscNet.GameServer.PacketFactory.ReqHandlers.Clear();
            foreach (var kvp in origHandlers)
                AscNet.GameServer.PacketFactory.ReqHandlers.Add(kvp.Key, kvp.Value);
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", origP2PEnv);
        }
    }

    private static void InvokeRawRequestHandler(string requestName, Session session, int packetId, byte[] rawContent)
    {
        RequestPacketHandlerDelegate handler = GetRegisteredRequestHandler(requestName);
        Packet.Request packet = new()
        {
            Id = packetId,
            Name = requestName,
            Content = rawContent,
        };
        handler.Invoke(session, packet);
    }

    /// <summary>Reads until nothing has come for a moment: pushes are written by the session's sender, so one can still be on its way.</summary>
    private static void DrainPushes(LoopbackSessionHarness harness, string name)
    {
        long quietSince = Environment.TickCount64;
        while (Environment.TickCount64 - quietSince < 200)
        {
            if (harness.TryReadAvailablePacket(name, out _))
                quietSince = Environment.TickCount64;
            else
                Thread.Sleep(5);
        }
    }

    private static byte[] ReadRawPush(LoopbackSessionHarness harness, string expectedPushName, string name, int maxPacketsToRead = 1)
    {
        for (int i = 0; i < maxPacketsToRead; i++)
        {
            Packet packet = harness.ReadPacket(i == 0 ? name : $"{name} packet {i + 1}");
            AssertEqual(Packet.ContentType.Push, packet.Type, $"{name} packet type");
            Packet.Push push = MessagePack.MessagePackSerializer.Deserialize<Packet.Push>(packet.Content);
            if (maxPacketsToRead > 1 && push.Name == nameof(NotifyTask) && expectedPushName != nameof(NotifyTask))
                continue;
            AssertEqual(expectedPushName, push.Name, $"{name} packet name");
            return push.Content;
        }

        throw new InvalidDataException($"{name}: expected {expectedPushName} push within {maxPacketsToRead} packets.");
    }

    private static void ValidateP2PRelinkPhase1AndFightApi(string verifiedGmNodeId)
    {
        string? origP2PEnv = Environment.GetEnvironmentVariable("ASCNET_P2P_ENABLED");
        const string localNode = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string peerNode = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        const uint peerUid = 0x4000_BBBBu;

        // Track inbound events
        string? gotStartRoom = null, gotStartFight = null, gotStartJson = null;
        string? gotFrameFight = null, gotFramePacket = null;
        byte gotFromCtrl = 0, gotToCtrl = 0;
        byte[]? gotFrameBytes = null;
        string? gotLeftPeer = null, gotLeftFight = null, gotLeftReason = null;
        byte gotLeftCtrl = 0;

        void OnStart(string fromPeer, uint fromUid, string roomId, string fightId, string payloadJson)
        {
            gotStartRoom = roomId;
            gotStartFight = fightId;
            gotStartJson = payloadJson;
        }
        void OnFrame(string fromPeer, string fightId, byte fromCtrl, byte toCtrl, string pktName, byte[] raw)
        {
            gotFrameFight = fightId;
            gotFromCtrl = fromCtrl;
            gotToCtrl = toCtrl;
            gotFramePacket = pktName;
            gotFrameBytes = raw;
        }
        void OnDisc(string peerId, string? fightId, byte ctrlId, string reason)
        {
            gotLeftPeer = peerId;
            gotLeftFight = fightId;
            gotLeftCtrl = ctrlId;
            gotLeftReason = reason;
        }

        P2PBridge.RelinkFightStartReceived += OnStart;
        P2PBridge.RelinkFightFrameReceived += OnFrame;
        P2PBridge.RelinkFightPeerDisconnected += OnDisc;

        try
        {
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
            P2PBridge.ResetForTests();
            P2PBridge.SetConnectedForTests(true);
            P2PBridge.SetLocalIdentityForTests(localNode, 0x4000_AAAAu);
            while (P2PBridge.TryDequeueOutboundCommandForTests(out _)) { }

            // 1. Outbound fight-start & fight-frame NDJSON commands match #8 contract.
            AssertEqual(true, P2PBridge.SendRelinkFightStart(peerNode, "room-1", "fight-1", "{\"seed\":42}"), "SendRelinkFightStart queued");
            AssertEqual(true, P2PBridge.TryDequeueOutboundCommandForTests(out string startCmd)
                && startCmd.Contains("\"send_relink_fight_start\"", StringComparison.Ordinal)
                && startCmd.Contains("\"room_id\":\"room-1\"", StringComparison.Ordinal)
                && startCmd.Contains("\"fight_id\":\"fight-1\"", StringComparison.Ordinal), "send_relink_fight_start JSON");

            AssertEqual(true, P2PBridge.JoinRelinkFight("fight-1", 1, [new P2PRelinkFightPeer { PeerId = peerNode, CtrlId = 2 }]), "JoinRelinkFight queued");
            AssertEqual(true, P2PBridge.TryDequeueOutboundCommandForTests(out string joinFightCmd)
                && joinFightCmd.Contains("\"join_relink_fight\"", StringComparison.Ordinal)
                && joinFightCmd.Contains("\"local_ctrl_id\":1", StringComparison.Ordinal)
                && joinFightCmd.Contains("\"ctrl_id\":2", StringComparison.Ordinal), "join_relink_fight JSON");

            byte[] samplePayload = new byte[200_000];
            for (int i = 0; i < samplePayload.Length; i++) samplePayload[i] = (byte)(i % 251);
            AssertEqual(true, P2PBridge.SendRelinkFightFrame("fight-1", 1, 0, "XRpcActorReplicate", samplePayload), "SendRelinkFightFrame 200KB queued");
            AssertEqual(true, P2PBridge.TryDequeueOutboundCommandForTests(out string frameCmd)
                && frameCmd.Contains("\"send_relink_fight_frame\"", StringComparison.Ordinal)
                && frameCmd.Contains("\"packet_name\":\"XRpcActorReplicate\"", StringComparison.Ordinal), "send_relink_fight_frame JSON");

            // Oversized > 1 MiB frame rejected cleanly.
            AssertEqual(false, P2PBridge.SendRelinkFightFrame("fight-1", 1, 0, "XRpcActorReplicate", new byte[P2PBridge.MaxRelinkFightFramePayloadBytes + 1]),
                "Oversized > 1MiB fight frame rejected");

            AssertEqual(true, P2PBridge.LeaveRelinkFight("fight-1"), "LeaveRelinkFight queued");
            AssertEqual(true, P2PBridge.TryDequeueOutboundCommandForTests(out string leaveCmd)
                && leaveCmd.Contains("\"leave_relink_fight\"", StringComparison.Ordinal), "leave_relink_fight JSON");

            // 2. Test overrides intercept cleanly and clear on ResetForTests.
            bool overrideHit = false;
            P2PBridge.SendRelinkFightFrameOverride = (_, _, _, _, _) => { overrideHit = true; return true; };
            AssertEqual(true, P2PBridge.SendRelinkFightFrame("fight-1", 1, 2, "XRpcMagic", [1, 2, 3]), "SendRelinkFightFrameOverride called");
            AssertEqual(true, overrideHit, "Override fired");
            P2PBridge.SendRelinkFightFrameOverride = null;

            // 3. Inbound relink_fight_start, relink_fight_frame (200KB burst), invalid base64, and relink_fight_peer_left.
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_fight_start","from_peer":"{{peerNode}}","from_uid":{{peerUid}},
                 "room_id":"room-1","fight_id":"fight-1","payload_json":"{\"world_id\":902}"}
                """);
            AssertEqual("room-1", gotStartRoom, "relink_fight_start room_id");
            AssertEqual("fight-1", gotStartFight, "relink_fight_start fight_id");
            AssertEqual("{\"world_id\":902}", gotStartJson, "relink_fight_start payload_json");

            string b64 = Convert.ToBase64String(samplePayload);
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_fight_frame","fight_id":"fight-1","from_peer":"{{peerNode}}","from_uid":{{peerUid}},
                 "seq":7,"from_ctrl_id":2,"to_ctrl_id":1,"packet_name":"XRpcMagic","payload_b64":"{{b64}}"}
                """);
            AssertEqual("fight-1", gotFrameFight, "relink_fight_frame fight_id");
            AssertEqual((byte)2, gotFromCtrl, "relink_fight_frame from_ctrl_id");
            AssertEqual((byte)1, gotToCtrl, "relink_fight_frame to_ctrl_id");
            AssertEqual("XRpcMagic", gotFramePacket, "relink_fight_frame packet_name");
            AssertEqual(samplePayload.Length, gotFrameBytes?.Length ?? 0, "200KB fight frame decoded losslessly");
            AssertEqual(samplePayload[12345], gotFrameBytes![12345], "200KB fight frame byte check");

            gotFramePacket = null;
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_fight_frame","fight_id":"fight-1","from_peer":"{{peerNode}}","from_uid":{{peerUid}},
                 "seq":8,"from_ctrl_id":2,"to_ctrl_id":1,"packet_name":"BadFrame","payload_b64":"!!!not-base64!!!"}
                """);
            AssertEqual(true, gotFramePacket is null, "Malformed base64 fight frame ignored safely");

            // Handler exception inside sync RelinkFightFrameReceived must be caught so bridge reader loop never drops.
            void ThrowingFrameHandler(string fp, string fid, byte fc, byte tc, string pn, byte[] raw) =>
                throw new InvalidOperationException("simulated fight handler failure");
            P2PBridge.RelinkFightFrameReceived += ThrowingFrameHandler;
            try
            {
                P2PBridge.HandleEventLine($$"""
                    {"event":"relink_fight_frame","fight_id":"fight-1","from_peer":"{{peerNode}}","from_uid":{{peerUid}},
                     "seq":9,"from_ctrl_id":2,"to_ctrl_id":1,"packet_name":"XRpcMagic","payload_b64":"AQID"}
                    """);
            }
            finally
            {
                P2PBridge.RelinkFightFrameReceived -= ThrowingFrameHandler;
            }

            // Non-relink board attaching relink_final_ranking must be rejected (prevents cross-board tie-break abuse).
            AssertEqual(false, P2PBridge.IsValidLeaderboardScore("warzone", 1, 1, 1000, null, null,
                new P2PRelinkFinalRankingRecord { ChallengeRankId = 1, FinishTime = 1, Players = [new P2PRelinkFinalRankingPlayer { CharacterId = 1021005, StyleType = 1 }] }),
                "Non-relink board with relink_final_ranking rejected");

            // Oversized room JSON payload rejected rather than truncated mid-JSON.
            AssertEqual(false, P2PBridge.SendRelinkRoomState(peerNode, "room-1", 1, false, new string('x', 70_000)),
                "Oversized >65532B room state payload rejected cleanly");

            P2PBridge.HandleEventLine($$"""
                {"event":"relink_fight_peer_left","fight_id":"fight-1","peer_id":"{{peerNode}}","uid":{{peerUid}},"ctrl_id":2,"reason":"disconnected"}
                """);
            AssertEqual(peerNode, gotLeftPeer, "relink_fight_peer_left peer_id");
            AssertEqual("fight-1", gotLeftFight, "relink_fight_peer_left fight_id");
            AssertEqual((byte)2, gotLeftCtrl, "relink_fight_peer_left ctrl_id");
            AssertEqual("disconnected", gotLeftReason, "relink_fight_peer_left reason");

            // 4. Relink recruit spoofing & GM tag verification.
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            P2PBridge.HandleEventLine($$"""
                {"event":"relink_recruit","from_peer":"{{peerNode}}","from_uid":{{peerUid}},"listing":{
                    "host_peer_id":"{{verifiedGmNodeId}}","room_id":"spoof-1","world_id":902,"sub_mode":0,
                    "preferred_levels":[9002],"member_count":1,"max_members":3,"ability_limit":0,
                    "need_match_teammate":true,"host_rank_id":1,"host_name":"[GM] Spoofer","active":true,"updated_at":{{now}}
                } }
                """);
            AssertEqual(0, P2PBridge.SnapshotRemoteRelinkRecruits(now).Count, "Spoofed host_peer_id != from_peer recruit rejected");

            P2PBridge.HandleEventLine($$"""
                {"event":"relink_recruit","from_peer":"{{peerNode}}","from_uid":{{peerUid}},"listing":{
                    "host_peer_id":"{{peerNode}}","room_id":"legit-1","world_id":902,"sub_mode":0,
                    "preferred_levels":[9002],"member_count":1,"max_members":3,"ability_limit":0,
                    "need_match_teammate":true,"host_rank_id":1,"host_name":"[GM] Faker","active":true,"updated_at":{{now}}
                } }
                """);
            var recruits = P2PBridge.SnapshotRemoteRelinkRecruits(now);
            AssertEqual(1, recruits.Count, "Legitimate remote recruit cached");
            AssertEqual("Faker", recruits[0].HostName, "Spoofed [GM] prefix stripped from non-GM recruit HostName");
        }
        finally
        {
            P2PBridge.RelinkFightStartReceived -= OnStart;
            P2PBridge.RelinkFightFrameReceived -= OnFrame;
            P2PBridge.RelinkFightPeerDisconnected -= OnDisc;
            P2PBridge.ResetForTests();
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", origP2PEnv);
        }
    }

    private static void ValidateDualChannelWorldRecruitChat(string verifiedGmNodeId)
    {
        string? origP2PEnv = Environment.GetEnvironmentVariable("ASCNET_P2P_ENABLED");
        var origHandlers = new Dictionary<string, AscNet.GameServer.RequestPacketHandlerDelegate>(AscNet.GameServer.PacketFactory.ReqHandlers);
        var sessions = Server.Instance.Sessions;

        const long hostUid = 56_101;
        const long viewerCh1Uid = 56_102;
        const long viewerCh8Uid = 56_103;
        const long viewerCh2Uid = 56_104;
        const long lateLoginUid = 56_105;

        string hostNodeId = "1111111111111111111111111111111111111111111111111111111111111111";
        const uint hostSynUid = 1300000901u;
        string remotePeer = verifiedGmNodeId;
        const uint remoteUid = 1300000902u;

        static LoopbackSessionHarness MakeHarness(long uid, string name, string tag)
        {
            var player = CreateDrawCompatibilityPlayer(uid);
            player.PlayerData.Level = 80;
            player.PlayerData.Name = name;
            var character = CreateTestCharacterRoster(1_021_001, 80);
            character.Uid = uid;
            return new LoopbackSessionHarness(character, player, CreateDrawCompatibilityInventory(uid, []), tag);
        }

        using var hostHarness = MakeHarness(hostUid, "RecruitHost", "dual-recruit-host");
        using var viewerCh1Harness = MakeHarness(viewerCh1Uid, "ViewerCh1", "dual-recruit-ch1");
        using var viewerCh8Harness = MakeHarness(viewerCh8Uid, "ViewerCh8", "dual-recruit-ch8");
        using var viewerCh2Harness = MakeHarness(viewerCh2Uid, "ViewerCh2", "dual-recruit-ch2");
        using var lateLoginHarness = MakeHarness(lateLoginUid, "LateLogin", "dual-recruit-late");

        string kHost = $"dual-recruit-host-{Guid.NewGuid():N}";
        string kCh1 = $"dual-recruit-ch1-{Guid.NewGuid():N}";
        string kCh8 = $"dual-recruit-ch8-{Guid.NewGuid():N}";
        string kCh2 = $"dual-recruit-ch2-{Guid.NewGuid():N}";

        try
        {
            P2PBridge.ResetForTests();
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", "1");
            P2PBridge.SetConnectedForTests(true);
            P2PBridge.SetLocalIdentityForTests(hostNodeId, hostSynUid);
            AscNet.GameServer.PacketFactory.ReqHandlers.Clear();
            AscNet.GameServer.PacketFactory.LoadPacketHandlers();

            sessions[kHost] = hostHarness.Session;
            sessions[kCh1] = viewerCh1Harness.Session;
            sessions[kCh8] = viewerCh8Harness.Session;
            sessions[kCh2] = viewerCh2Harness.Session;

            // Host and viewerCh8 switch to Recruit channel 8 (wire 7); viewerCh2 switches to CH2 (wire 1); viewerCh1 stays on default CH1.
            InvokeRegisteredRequestHandler(nameof(SelectChatChannelRequest), hostHarness.Session, 79_001, new SelectChatChannelRequest { ChannelId = 7 });
            AssertEqual(0, ReadResponsePayload<SelectChatChannelResponse>(hostHarness, 79_001, nameof(SelectChatChannelResponse), "host select CH8").Code, "host select CH8");
            InvokeRegisteredRequestHandler(nameof(SelectChatChannelRequest), viewerCh8Harness.Session, 79_002, new SelectChatChannelRequest { ChannelId = 7 });
            AssertEqual(0, ReadResponsePayload<SelectChatChannelResponse>(viewerCh8Harness, 79_002, nameof(SelectChatChannelResponse), "viewerCh8 select CH8").Code, "viewerCh8 select CH8");
            InvokeRegisteredRequestHandler(nameof(SelectChatChannelRequest), viewerCh2Harness.Session, 79_003, new SelectChatChannelRequest { ChannelId = 1 });
            AssertEqual(0, ReadResponsePayload<SelectChatChannelResponse>(viewerCh2Harness, 79_003, nameof(SelectChatChannelResponse), "viewerCh2 select CH2").Code, "viewerCh2 select CH2");

            while (P2PBridge.TryDequeueOutboundCommandForTests(out _)) { }

            // 1. Invalid inputs to PublishLocalWorldRecruitChat are safely ignored (prevent Lua nil-index crash).
            ChatModule.PublishLocalWorldRecruitChat(hostHarness.Session, new NotifyChatMessage
            {
                ChannelType = ChatChannelType.World,
                MsgType = ChatMsgType.DlcRoomRecruit,
                SenderId = hostUid,
                Content = "missing info",
                DlcRoomRecruitInfo = null
            });
            ChatModule.PublishLocalWorldRecruitChat(hostHarness.Session, new NotifyChatMessage
            {
                ChannelType = ChatChannelType.World,
                MsgType = ChatMsgType.Normal,
                SenderId = hostUid,
                Content = "wrong type",
                DlcRoomRecruitInfo = new DlcRoomRecruitInfo { NodeId = hostNodeId, RoomId = "r-bad", World = 902, MaxNum = 3, CurNum = 1 }
            });
            AssertNoAvailablePacket(hostHarness, "invalid recruit produces no host push");
            AssertNoAvailablePacket(viewerCh1Harness, "invalid recruit produces no CH1 push");
            AssertNoAvailablePacket(viewerCh8Harness, "invalid recruit produces no CH8 push");
            AssertEqual(false, P2PBridge.TryDequeueOutboundCommandForTests(out _), "invalid recruit produces no P2P outbound command");

            // 2. Valid dual-channel publish (card 1: Casual; card 2: Rank with null Content & CreateTime=0 to verify normalization).
            long card1Time = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 2;
            var recruit1 = new DlcRoomRecruitInfo
            {
                NodeId = hostNodeId,
                RoomId = "relink-dual-1",
                Title = "Dual Casual Run",
                World = 902,
                Level = 9002,
                CurNum = 1,
                MaxNum = 3,
                AbilityLimit = 600,
                Version = 1,
                SubMode = 0
            };
            NotifyChatMessage card1Msg = ChatModule.BuildNotifyChatMessage(hostHarness.Session, new ChatData
            {
                ChannelType = ChatChannelType.World,
                MsgType = ChatMsgType.DlcRoomRecruit,
                Content = recruit1.Title,
                DlcRoomRecruitInfo = recruit1
            });
            card1Msg.CreateTime = card1Time;
            ChatModule.PublishLocalWorldRecruitChat(hostHarness.Session, card1Msg);

            // Live pushes: host (CH8), viewerCh1 (CH1), viewerCh8 (CH8) each receive EXACTLY ONE push; viewerCh2 (CH2) gets ZERO.
            NotifyChatMessage hostPush1 = ReadPushPayload<NotifyChatMessage>(hostHarness, nameof(NotifyChatMessage), "host live recruit push");
            AssertNoAvailablePacket(hostHarness, "host must not receive duplicate recruit push");
            AssertEqual(ChatMsgType.DlcRoomRecruit, hostPush1.MsgType, "host push MsgType");
            AssertEqual("Dual Casual Run", hostPush1.Content, "host push Content");
            AssertEqual("relink-dual-1", hostPush1.DlcRoomRecruitInfo?.RoomId, "host push RoomId");

            NotifyChatMessage ch1Push1 = ReadPushPayload<NotifyChatMessage>(viewerCh1Harness, nameof(NotifyChatMessage), "CH1 live recruit push");
            AssertNoAvailablePacket(viewerCh1Harness, "CH1 viewer must not receive duplicate recruit push");
            AssertEqual(ChatMsgType.DlcRoomRecruit, ch1Push1.MsgType, "CH1 push MsgType");
            AssertEqual("Dual Casual Run", ch1Push1.Content, "CH1 push Content (non-null for XUiMainPanelChat)");
            AssertEqual("relink-dual-1", ch1Push1.DlcRoomRecruitInfo?.RoomId, "CH1 push RoomId");

            NotifyChatMessage ch8Push1 = ReadPushPayload<NotifyChatMessage>(viewerCh8Harness, nameof(NotifyChatMessage), "CH8 live recruit push");
            AssertNoAvailablePacket(viewerCh8Harness, "CH8 viewer must not receive duplicate recruit push");
            AssertEqual("relink-dual-1", ch8Push1.DlcRoomRecruitInfo?.RoomId, "CH8 push RoomId");

            AssertNoAvailablePacket(viewerCh2Harness, "CH2 viewer receives no live recruit push");

            // P2P outbound: emits publish_chat to BOTH CH1 and CH8!
            List<Newtonsoft.Json.Linq.JObject> outCmds = [];
            while (P2PBridge.TryDequeueOutboundCommandForTests(out string raw))
                outCmds.Add(Newtonsoft.Json.Linq.JObject.Parse(raw));
            var pubChats = outCmds.Where(c => c.Value<string>("op") == "publish_chat").ToList();
            AssertEqual(2, pubChats.Count, "dual publish emits 2 P2P publish_chat commands");
            AssertEqual(true, pubChats.Any(c => c.Value<int>("channel") == ChatModule.DefaultWorldChannelId), "P2P publish_chat includes CH1");
            AssertEqual(true, pubChats.Any(c => c.Value<int>("channel") == ChatModule.RecruitWorldChannelId), "P2P publish_chat includes CH8");
            foreach (var cmd in pubChats)
            {
                AssertEqual((int)ChatMsgType.DlcRoomRecruit, cmd["msg"]!.Value<int>("msg_type"), "P2P publish_chat msg_type = 9");
                AssertEqual("relink-dual-1", cmd["msg"]!["dlc_room_recruit_info"]!.Value<string>("room_id"), "P2P publish_chat room_id");
            }

            // Card 2: null Content & CreateTime=0 must normalize cleanly (XUiMainPanelChat string.format safety + valid CreateTime).
            var recruit2 = new DlcRoomRecruitInfo
            {
                NodeId = hostNodeId,
                RoomId = "relink-dual-2",
                Title = "Dual Rank Run",
                World = 902,
                Level = 0,
                CurNum = 2,
                MaxNum = 3,
                AbilityLimit = 1200,
                Version = 3,
                SubMode = 1
            };
            ChatModule.PublishLocalWorldRecruitChat(hostHarness.Session, new NotifyChatMessage
            {
                ChannelType = ChatChannelType.Room,
                MsgType = ChatMsgType.DlcRoomRecruit,
                SenderId = hostUid,
                NickName = null,
                Content = null,
                CreateTime = 0,
                DlcRoomRecruitInfo = recruit2
            });
            NotifyChatMessage ch1Push2 = ReadPushPayload<NotifyChatMessage>(viewerCh1Harness, nameof(NotifyChatMessage), "CH1 normalized card 2");
            AssertEqual(ChatChannelType.World, ch1Push2.ChannelType, "normalized ChannelType = World");
            AssertEqual(string.Empty, ch1Push2.NickName, "null NickName normalized to empty string");
            AssertEqual("Dual Rank Run", ch1Push2.Content, "null Content normalized from Title");
            AssertEqual(true, ch1Push2.CreateTime > card1Time, "CreateTime <= 0 normalized to current unix seconds");
            _ = ReadPushPayload<NotifyChatMessage>(hostHarness, nameof(NotifyChatMessage), "host card 2");
            _ = ReadPushPayload<NotifyChatMessage>(viewerCh8Harness, nameof(NotifyChatMessage), "CH8 card 2");
            while (P2PBridge.TryDequeueOutboundCommandForTests(out _)) { }

            // 3. Same-channel re-select emits NO duplicates; channel switches replay both cards on CH1 and CH8!
            InvokeRegisteredRequestHandler(nameof(SelectChatChannelRequest), hostHarness.Session, 79_004, new SelectChatChannelRequest { ChannelId = 7 });
            AssertEqual(0, ReadResponsePayload<SelectChatChannelResponse>(hostHarness, 79_004, nameof(SelectChatChannelResponse), "host re-select CH8").Code, "host re-select CH8");
            AssertNoAvailablePacket(hostHarness, "host same-channel CH8 re-select emits no duplicate");

            InvokeRegisteredRequestHandler(nameof(SelectChatChannelRequest), viewerCh1Harness.Session, 79_005, new SelectChatChannelRequest { ChannelId = 0 });
            AssertEqual(0, ReadResponsePayload<SelectChatChannelResponse>(viewerCh1Harness, 79_005, nameof(SelectChatChannelResponse), "viewerCh1 re-select CH1").Code, "viewerCh1 re-select CH1");
            AssertNoAvailablePacket(viewerCh1Harness, "viewerCh1 same-channel CH1 re-select emits no duplicate");

            // viewerCh1 switches CH1 -> CH8 -> CH1: sees both recruit cards in both channels with hostUid preserved!
            InvokeRegisteredRequestHandler(nameof(SelectChatChannelRequest), viewerCh1Harness.Session, 79_006, new SelectChatChannelRequest { ChannelId = 7 });
            AssertEqual(0, ReadResponsePayload<SelectChatChannelResponse>(viewerCh1Harness, 79_006, nameof(SelectChatChannelResponse), "viewerCh1 CH1->CH8").Code, "viewerCh1 CH1->CH8");
            NotifyWorldChat ch1ToCh8 = ReadPushPayload<NotifyWorldChat>(viewerCh1Harness, nameof(NotifyWorldChat), "viewerCh1 CH8 history");
            AssertEqual(2, ch1ToCh8.ChatMessages.Count, "CH8 history has both recruit cards");
            AssertEqual(hostUid, ch1ToCh8.ChatMessages[0].SenderId, "CH8 history[0] preserves host SenderId");
            AssertEqual("relink-dual-1", ch1ToCh8.ChatMessages[0].DlcRoomRecruitInfo?.RoomId, "CH8 history[0] RoomId");
            AssertEqual("relink-dual-2", ch1ToCh8.ChatMessages[1].DlcRoomRecruitInfo?.RoomId, "CH8 history[1] RoomId");

            InvokeRegisteredRequestHandler(nameof(SelectChatChannelRequest), viewerCh1Harness.Session, 79_007, new SelectChatChannelRequest { ChannelId = 0 });
            AssertEqual(0, ReadResponsePayload<SelectChatChannelResponse>(viewerCh1Harness, 79_007, nameof(SelectChatChannelResponse), "viewerCh1 CH8->CH1").Code, "viewerCh1 CH8->CH1");
            NotifyWorldChat ch8ToCh1 = ReadPushPayload<NotifyWorldChat>(viewerCh1Harness, nameof(NotifyWorldChat), "viewerCh1 CH1 history");
            AssertEqual(2, ch8ToCh1.ChatMessages.Count, "CH1 history has both recruit cards");
            AssertEqual(hostUid, ch8ToCh1.ChatMessages[0].SenderId, "CH1 history[0] preserves host SenderId");
            AssertEqual("relink-dual-1", ch8ToCh1.ChatMessages[0].DlcRoomRecruitInfo?.RoomId, "CH1 history[0] RoomId");
            AssertEqual("relink-dual-2", ch8ToCh1.ChatMessages[1].DlcRoomRecruitInfo?.RoomId, "CH1 history[1] RoomId");

            // viewerCh2 switches CH2 -> CH1 -> CH8: receives both cards on each channel.
            InvokeRegisteredRequestHandler(nameof(SelectChatChannelRequest), viewerCh2Harness.Session, 79_008, new SelectChatChannelRequest { ChannelId = 0 });
            AssertEqual(0, ReadResponsePayload<SelectChatChannelResponse>(viewerCh2Harness, 79_008, nameof(SelectChatChannelResponse), "viewerCh2 CH2->CH1").Code, "viewerCh2 CH2->CH1");
            AssertEqual(2, ReadPushPayload<NotifyWorldChat>(viewerCh2Harness, nameof(NotifyWorldChat), "viewerCh2 CH1 history").ChatMessages.Count, "viewerCh2 CH1 replay count");
            InvokeRegisteredRequestHandler(nameof(SelectChatChannelRequest), viewerCh2Harness.Session, 79_009, new SelectChatChannelRequest { ChannelId = 7 });
            AssertEqual(0, ReadResponsePayload<SelectChatChannelResponse>(viewerCh2Harness, 79_009, nameof(SelectChatChannelResponse), "viewerCh2 CH1->CH8").Code, "viewerCh2 CH1->CH8");
            AssertEqual(2, ReadPushPayload<NotifyWorldChat>(viewerCh2Harness, nameof(NotifyWorldChat), "viewerCh2 CH8 history").ChatMessages.Count, "viewerCh2 CH8 replay count");

            // Fresh login (default CH1) receives CH1 recruit cards cleanly.
            List<ChatData> loginHistory = ChatModule.BuildLoginWorldChatHistory(lateLoginHarness.Session);
            AssertEqual(2, loginHistory.Count, "fresh login on CH1 receives both recruit cards");
            AssertEqual(hostUid, loginHistory[0].SenderId, "fresh login preserves host SenderId");
            AssertEqual("relink-dual-1", loginHistory[0].DlcRoomRecruitInfo?.RoomId, "fresh login card 1 RoomId");

            // 4. P2P self-echo dedup per channel (both world_chat and world_chat_history for CH1 and CH8).
            P2PBridge.HandleEventLine($$"""
                {"event":"world_chat","channel":1,"from_peer":"{{hostNodeId}}","from_uid":{{hostSynUid}},"msg_id":"echo-ch1-1","msg":{
                    "msg_type":9,"content":"Dual Casual Run","nick_name":"RecruitHost","create_time":{{card1Time}},
                    "dlc_room_recruit_info":{"node_id":"{{hostNodeId}}","room_id":"relink-dual-1","title":"Dual Casual Run","world":902,"level":9002,"cur_num":1,"max_num":3,"ability_limit":600,"version":1,"sub_mode":0}
                } }
                """);
            P2PBridge.HandleEventLine($$"""
                {"event":"world_chat","channel":8,"from_peer":"{{hostNodeId}}","from_uid":{{hostSynUid}},"msg_id":"echo-ch8-1","msg":{
                    "msg_type":9,"content":"Dual Casual Run","nick_name":"RecruitHost","create_time":{{card1Time}},
                    "dlc_room_recruit_info":{"node_id":"{{hostNodeId}}","room_id":"relink-dual-1","title":"Dual Casual Run","world":902,"level":9002,"cur_num":1,"max_num":3,"ability_limit":600,"version":1,"sub_mode":0}
                } }
                """);
            P2PBridge.HandleEventLine($$"""
                {"event":"world_chat_history","channel":1,"messages":[
                    {"from_peer":"{{hostNodeId}}","from_uid":{{hostSynUid}},"msg_id":"echo-hist-ch1","msg":{
                        "msg_type":9,"content":"Dual Casual Run","nick_name":"RecruitHost","create_time":{{card1Time}},
                        "dlc_room_recruit_info":{"node_id":"{{hostNodeId}}","room_id":"relink-dual-1","title":"Dual Casual Run","world":902,"level":9002,"cur_num":1,"max_num":3,"ability_limit":600,"version":1,"sub_mode":0}
                    } }
                ]}
                """);
            P2PBridge.HandleEventLine($$"""
                {"event":"world_chat_history","channel":8,"messages":[
                    {"from_peer":"{{hostNodeId}}","from_uid":{{hostSynUid}},"msg_id":"echo-hist-ch8","msg":{
                        "msg_type":9,"content":"Dual Casual Run","nick_name":"RecruitHost","create_time":{{card1Time}},
                        "dlc_room_recruit_info":{"node_id":"{{hostNodeId}}","room_id":"relink-dual-1","title":"Dual Casual Run","world":902,"level":9002,"cur_num":1,"max_num":3,"ability_limit":600,"version":1,"sub_mode":0}
                    } }
                ]}
                """);
            AssertNoAvailablePacket(hostHarness, "self-echo emits no push to host");
            AssertNoAvailablePacket(viewerCh1Harness, "self-echo emits no push to CH1 viewer");
            AssertNoAvailablePacket(viewerCh8Harness, "self-echo emits no push to CH8 viewer");

            // Host switches CH8 -> CH1 -> CH8: still exactly 2 entries in each channel (zero self-echo duplicates!).
            InvokeRegisteredRequestHandler(nameof(SelectChatChannelRequest), hostHarness.Session, 79_010, new SelectChatChannelRequest { ChannelId = 0 });
            AssertEqual(0, ReadResponsePayload<SelectChatChannelResponse>(hostHarness, 79_010, nameof(SelectChatChannelResponse), "host CH8->CH1 after echo").Code, "host CH8->CH1 after echo");
            AssertEqual(2, ReadPushPayload<NotifyWorldChat>(hostHarness, nameof(NotifyWorldChat), "host CH1 replay after echo").ChatMessages.Count, "CH1 history deduplicated self-echo");

            InvokeRegisteredRequestHandler(nameof(SelectChatChannelRequest), hostHarness.Session, 79_011, new SelectChatChannelRequest { ChannelId = 7 });
            AssertEqual(0, ReadResponsePayload<SelectChatChannelResponse>(hostHarness, 79_011, nameof(SelectChatChannelResponse), "host CH1->CH8 after echo").Code, "host CH1->CH8 after echo");
            AssertEqual(2, ReadPushPayload<NotifyWorldChat>(hostHarness, nameof(NotifyWorldChat), "host CH8 replay after echo").ChatMessages.Count, "CH8 history deduplicated self-echo");

            // 5. Remote P2P inbound DlcRoomRecruit on CH1 (live world_chat + world_chat_history) + cross-channel key isolation!
            long remoteTime = card1Time + 10;
            P2PBridge.HandleEventLine($$"""
                {"event":"world_chat","channel":1,"from_peer":"{{remotePeer}}","from_uid":{{remoteUid}},"msg_id":"shared-remote-id","msg":{
                    "msg_type":9,"content":"Remote CH1 Recruit","nick_name":"reiserFS","create_time":{{remoteTime}},
                    "dlc_room_recruit_info":{"node_id":"spoofed-host","room_id":"remote-ch1-room","title":"Remote CH1 Recruit","world":902,"level":9002,"cur_num":1,"max_num":3,"ability_limit":400,"version":2,"sub_mode":0}
                } }
                """);
            NotifyChatMessage remoteCh1Push = ReadPushPayload<NotifyChatMessage>(viewerCh1Harness, nameof(NotifyChatMessage), "remote P2P CH1 recruit push");
            AssertEqual(ChatMsgType.DlcRoomRecruit, remoteCh1Push.MsgType, "remote CH1 recruit MsgType");
            AssertEqual("Remote CH1 Recruit", remoteCh1Push.Content, "remote CH1 recruit Content");
            AssertEqual(remotePeer, remoteCh1Push.DlcRoomRecruitInfo?.NodeId, "remote CH1 recruit binds NodeId to authenticated from_peer");
            AssertEqual("remote-ch1-room", remoteCh1Push.DlcRoomRecruitInfo?.RoomId, "remote CH1 recruit RoomId");
            AssertNoAvailablePacket(viewerCh8Harness, "CH8 viewer does not receive CH1 remote push");

            // viewerCh1 switches CH1 -> CH8, then the SAME remote msg_id arrives on CH8 -> must NOT collide with CH1 delivered key!
            InvokeRegisteredRequestHandler(nameof(SelectChatChannelRequest), viewerCh1Harness.Session, 79_012, new SelectChatChannelRequest { ChannelId = 7 });
            AssertEqual(0, ReadResponsePayload<SelectChatChannelResponse>(viewerCh1Harness, 79_012, nameof(SelectChatChannelResponse), "viewerCh1 CH1->CH8 before CH8 remote").Code, "viewerCh1 CH1->CH8 before CH8 remote");
            _ = ReadPushPayload<NotifyWorldChat>(viewerCh1Harness, nameof(NotifyWorldChat), "viewerCh1 CH8 replay before CH8 remote");

            P2PBridge.HandleEventLine($$"""
                {"event":"world_chat","channel":8,"from_peer":"{{remotePeer}}","from_uid":{{remoteUid}},"msg_id":"shared-remote-id","msg":{
                    "msg_type":9,"content":"Remote CH1 Recruit","nick_name":"reiserFS","create_time":{{remoteTime}},
                    "dlc_room_recruit_info":{"node_id":"spoofed-host","room_id":"remote-ch1-room","title":"Remote CH1 Recruit","world":902,"level":9002,"cur_num":1,"max_num":3,"ability_limit":400,"version":2,"sub_mode":0}
                } }
                """);
            NotifyChatMessage remoteCh8Push = ReadPushPayload<NotifyChatMessage>(viewerCh1Harness, nameof(NotifyChatMessage), "remote P2P CH8 recruit push with shared msg_id");
            AssertEqual("remote-ch1-room", remoteCh8Push.DlcRoomRecruitInfo?.RoomId, "shared msg_id on CH8 not blocked by CH1 delivered key");
            _ = ReadPushPayload<NotifyChatMessage>(hostHarness, nameof(NotifyChatMessage), "host receives remote CH8 recruit");
            _ = ReadPushPayload<NotifyChatMessage>(viewerCh8Harness, nameof(NotifyChatMessage), "viewerCh8 receives remote CH8 recruit");
            _ = ReadPushPayload<NotifyChatMessage>(viewerCh2Harness, nameof(NotifyChatMessage), "viewerCh2 (on CH8) receives remote CH8 recruit");

            // Remote world_chat_history on CH1 preserves DlcRoomRecruitInfo and delivers to CH1 listeners.
            InvokeRegisteredRequestHandler(nameof(SelectChatChannelRequest), viewerCh1Harness.Session, 79_013, new SelectChatChannelRequest { ChannelId = 0 });
            AssertEqual(0, ReadResponsePayload<SelectChatChannelResponse>(viewerCh1Harness, 79_013, nameof(SelectChatChannelResponse), "viewerCh1 CH8->CH1 for history").Code, "viewerCh1 CH8->CH1 for history");
            _ = ReadPushPayload<NotifyWorldChat>(viewerCh1Harness, nameof(NotifyWorldChat), "viewerCh1 CH1 replay");

            P2PBridge.HandleEventLine($$"""
                {"event":"world_chat_history","channel":1,"messages":[
                    {"from_peer":"{{remotePeer}}","from_uid":{{remoteUid}},"msg_id":"remote-ch1-hist-1","msg":{
                        "msg_type":9,"content":"Remote CH1 History Rank","nick_name":"reiserFS","create_time":{{remoteTime + 1}},
                        "dlc_room_recruit_info":{"node_id":"ignored","room_id":"remote-ch1-hist-room","title":"Remote CH1 History Rank","world":902,"level":0,"cur_num":2,"max_num":3,"ability_limit":900,"version":5,"sub_mode":1}
                    } }
                ]}
                """);
            NotifyWorldChat remoteCh1Hist = ReadPushPayload<NotifyWorldChat>(viewerCh1Harness, nameof(NotifyWorldChat), "remote P2P CH1 recruit history");
            AssertEqual(1, remoteCh1Hist.ChatMessages.Count, "remote CH1 history delivers 1 unseen recruit card");
            AssertEqual(ChatMsgType.DlcRoomRecruit, remoteCh1Hist.ChatMessages[0].MsgType, "remote CH1 history MsgType");
            AssertEqual(remotePeer, remoteCh1Hist.ChatMessages[0].DlcRoomRecruitInfo?.NodeId, "remote CH1 history binds NodeId to from_peer");
            AssertEqual("remote-ch1-hist-room", remoteCh1Hist.ChatMessages[0].DlcRoomRecruitInfo?.RoomId, "remote CH1 history RoomId");
            AssertEqual(1, remoteCh1Hist.ChatMessages[0].DlcRoomRecruitInfo?.SubMode, "remote CH1 history SubMode");

            // Empty msg_id fallback key also stays isolated across CH1 and CH8.
            P2PBridge.HandleEventLine($$"""
                {"event":"world_chat","channel":1,"from_peer":"{{remotePeer}}","from_uid":{{remoteUid}},"msg":{
                    "msg_type":9,"content":"Fallback Key Recruit","nick_name":"reiserFS","create_time":{{remoteTime + 2}},
                    "dlc_room_recruit_info":{"node_id":"ignored","room_id":"fallback-key-room","title":"Fallback Key Recruit","world":902,"level":9002,"cur_num":1,"max_num":3,"ability_limit":0,"version":1,"sub_mode":0}
                } }
                """);
            AssertEqual("fallback-key-room", ReadPushPayload<NotifyChatMessage>(viewerCh1Harness, nameof(NotifyChatMessage), "empty msg_id CH1 push").DlcRoomRecruitInfo?.RoomId, "empty msg_id CH1 push RoomId");
            InvokeRegisteredRequestHandler(nameof(SelectChatChannelRequest), viewerCh1Harness.Session, 79_014, new SelectChatChannelRequest { ChannelId = 7 });
            AssertEqual(0, ReadResponsePayload<SelectChatChannelResponse>(viewerCh1Harness, 79_014, nameof(SelectChatChannelResponse), "viewerCh1 CH1->CH8 for empty msg_id").Code, "viewerCh1 CH1->CH8 for empty msg_id");
            _ = ReadPushPayload<NotifyWorldChat>(viewerCh1Harness, nameof(NotifyWorldChat), "viewerCh1 CH8 replay before empty msg_id");
            P2PBridge.HandleEventLine($$"""
                {"event":"world_chat","channel":8,"from_peer":"{{remotePeer}}","from_uid":{{remoteUid}},"msg":{
                    "msg_type":9,"content":"Fallback Key Recruit","nick_name":"reiserFS","create_time":{{remoteTime + 2}},
                    "dlc_room_recruit_info":{"node_id":"ignored","room_id":"fallback-key-room","title":"Fallback Key Recruit","world":902,"level":9002,"cur_num":1,"max_num":3,"ability_limit":0,"version":1,"sub_mode":0}
                } }
                """);
            AssertEqual("fallback-key-room", ReadPushPayload<NotifyChatMessage>(viewerCh1Harness, nameof(NotifyChatMessage), "empty msg_id CH8 push").DlcRoomRecruitInfo?.RoomId, "empty msg_id CH8 push not blocked by CH1 fallback key");
            _ = ReadPushPayload<NotifyChatMessage>(hostHarness, nameof(NotifyChatMessage), "host empty msg_id CH8");
            _ = ReadPushPayload<NotifyChatMessage>(viewerCh8Harness, nameof(NotifyChatMessage), "viewerCh8 empty msg_id CH8");
            _ = ReadPushPayload<NotifyChatMessage>(viewerCh2Harness, nameof(NotifyChatMessage), "viewerCh2 empty msg_id CH8");

            // Host posting while currently on CH1 still receives exactly 1 live push (no duplicate).
            InvokeRegisteredRequestHandler(nameof(SelectChatChannelRequest), hostHarness.Session, 79_015, new SelectChatChannelRequest { ChannelId = 0 });
            AssertEqual(0, ReadResponsePayload<SelectChatChannelResponse>(hostHarness, 79_015, nameof(SelectChatChannelResponse), "host CH8->CH1").Code, "host CH8->CH1");
            _ = ReadPushPayload<NotifyWorldChat>(hostHarness, nameof(NotifyWorldChat), "host CH1 replay");
            ChatModule.PublishLocalWorldRecruitChat(hostHarness.Session, ChatModule.BuildNotifyChatMessage(hostHarness.Session, new ChatData
            {
                ChannelType = ChatChannelType.World,
                MsgType = ChatMsgType.DlcRoomRecruit,
                Content = "Host On CH1 Recruit",
                DlcRoomRecruitInfo = new DlcRoomRecruitInfo { NodeId = hostNodeId, RoomId = "relink-dual-3", Title = "Host On CH1 Recruit", World = 902, Level = 9002, CurNum = 1, MaxNum = 3, Version = 4 }
            }));
            AssertEqual("relink-dual-3", ReadPushPayload<NotifyChatMessage>(hostHarness, nameof(NotifyChatMessage), "host-on-CH1 live push").DlcRoomRecruitInfo?.RoomId, "host-on-CH1 push RoomId");
            AssertNoAvailablePacket(hostHarness, "host-on-CH1 receives no duplicate push");
            AssertEqual("relink-dual-3", ReadPushPayload<NotifyChatMessage>(viewerCh8Harness, nameof(NotifyChatMessage), "CH8 viewer gets host-on-CH1 recruit").DlcRoomRecruitInfo?.RoomId, "CH8 viewer gets host-on-CH1 recruit");
        }
        finally
        {
            sessions.TryRemove(kHost, out _);
            sessions.TryRemove(kCh1, out _);
            sessions.TryRemove(kCh8, out _);
            sessions.TryRemove(kCh2, out _);
            ChatModule.ClearChannelSelection(hostUid);
            ChatModule.ClearChannelSelection(viewerCh1Uid);
            ChatModule.ClearChannelSelection(viewerCh8Uid);
            ChatModule.ClearChannelSelection(viewerCh2Uid);
            ChatModule.ClearChannelSelection(lateLoginUid);
            P2PBridge.ResetForTests();
            AscNet.GameServer.PacketFactory.ReqHandlers.Clear();
            foreach (var kvp in origHandlers)
                AscNet.GameServer.PacketFactory.ReqHandlers.Add(kvp.Key, kvp.Value);
            Environment.SetEnvironmentVariable("ASCNET_P2P_ENABLED", origP2PEnv);
        }
    }
}
