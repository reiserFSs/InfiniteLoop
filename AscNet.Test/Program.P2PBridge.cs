using AscNet.Common.MsgPack;
using AscNet.GameServer.Handlers;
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
            using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForDailySignInCompatibility(out _, out _, out _);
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
            localPlayer.Social.Applications[1300000002u] = 1_700_000_000u;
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

            // Non-member guild_chat must be rejected; member chat uses authoritative rank from P2PMembers.
            P2PBridge.HandleEventLine($$"""{"event":"guild_chat","guild_key":"{{remoteKey}}","from_peer":"outsiderPeer","from_uid":1300000099,"guild_rank_level":1,"msg":{"msg_type":1,"content":"impostor msg","nick_name":"Outsider","create_time":1700000099} }""");
            P2PBridge.HandleEventLine($$"""{"event":"guild_chat","guild_key":"{{remoteKey}}","from_peer":"{{verifiedGmNodeId}}","from_uid":1300000020,"guild_rank_level":4,"msg":{"msg_type":1,"content":"hello guild","nick_name":"reiserFS","create_time":1700000100} }""");
            Newtonsoft.Json.Linq.JObject chatRsp = GuildRpc(harness, "GuildListChatRequest", new Dictionary<string, object>());
            AssertEqual(0, chatRsp.Value<int>("Code"), "shadow GuildListChatRequest succeeds");
            var chatEntries = (chatRsp["ChatList"] as Newtonsoft.Json.Linq.JArray)?.Select(c => Newtonsoft.Json.Linq.JObject.Parse(c?.ToString() ?? "{}")).ToList() ?? [];
            AssertEqual(false, chatEntries.Any(c => c.Value<string>("Content") == "impostor msg"), "non-member guild_chat rejected");
            AssertEqual(true, chatEntries.Any(c => c.Value<string>("Content") == "hello guild" && (c.Value<string>("NickName") ?? "").Contains("[GM]") && c.Value<int>("GuildRankLevel") == 1),
                "shadow guild chat history stores verified GM guild chat with authoritative rank");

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
            P2PBridge.HandleEventLine($$"""{"event":"score_update","from_peer":"currWeekPeer","from_uid":1300000210,"entry":{"board":"ppc:{{activityNo}}","bracket":7,"sub_key":0,"score":1500000,"character_ids":[1021001,1021002,0,1021003,1021004],"timestamp":1700000100,"profile":{"name":"CurrentWeek","level":120} } }""");
            // Equal score with NEWER timestamp must NOT overwrite earlier tie-break timestamp or team.
            P2PBridge.HandleEventLine($$"""{"event":"score_update","from_peer":"currWeekPeer","from_uid":1300000210,"entry":{"board":"ppc:{{activityNo}}","bracket":7,"sub_key":0,"score":1500000,"character_ids":[1021999],"timestamp":1700000999,"profile":{"name":"CurrentWeek","level":120} } }""");
            P2PBridge.HandleEventLine($$"""{"event":"score_update","from_peer":"oldWeekPeer","from_uid":1300000211,"entry":{"board":"ppc:{{activityNo - 1}}","bracket":7,"sub_key":0,"score":9999999,"character_ids":[1021001],"timestamp":1700000050,"profile":{"name":"OldWeek","level":120} } }""");

            P2PScoreRecord cachedCurr = P2PBridge.GetLeaderboardScores($"ppc:{activityNo}", 7, 0).Single(s => s.Uid == 1300000210u);
            AssertEqual(1700000100L, cachedCurr.Timestamp, "equal-score newer score_update preserves earlier tie-break timestamp");
            AssertEqual(1021001, cachedCurr.CharacterIds[0], "equal-score newer score_update preserves PB character_ids");

            // Earlier timestamp with equal score wins tie-break and updates.
            P2PBridge.HandleEventLine($$"""{"event":"score_update","from_peer":"tiePeer","from_uid":1300000215,"entry":{"board":"ppc:{{activityNo}}","bracket":7,"sub_key":0,"score":1500000,"character_ids":[1021005],"timestamp":1700000080,"profile":{"name":"TieWinner","level":120} } }""");

            InvokeRegisteredRequestHandler(nameof(BossSingleGetRankRequest), harness.Session, 88_101,
                new BossSingleGetRankRequest { Level = 7, SectionId = 0 });
            BossSingleGetRankResponse ppcRankRsp = ReadResponsePayload<BossSingleGetRankResponse>(harness, 88_101, nameof(BossSingleGetRankResponse), "P2P PPC GetRank");
            AssertEqual(0, ppcRankRsp.Code, "PPC GetRank succeeds");
            AssertEqual(0, ppcRankRsp.RankNum, "PPC GetRank RankNum is 0 when local score is 0");
            var rankRows = ppcRankRsp.RankList.Select(r => Newtonsoft.Json.Linq.JObject.FromObject(r)).ToList();
            AssertEqual(true, rankRows.Any(r => r.Value<string>("Name") == "CurrentWeek"), "PPC GetRank includes current week peer");
            AssertEqual(false, rankRows.Any(r => r.Value<string>("Name") == "OldWeek"), "PPC GetRank excludes previous week peer");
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
            P2PBridge.HandleEventLine($$"""{"event":"score_update","from_peer":"chalPeer","from_uid":1300000212,"entry":{"board":"ppc_challenge:{{activityNo}}","bracket":9,"sub_key":0,"score":2200000,"character_ids":[1021001,1021002,1021003,1021004,0],"timestamp":1700000120,"profile":{"name":"IntensivePeer","level":120,"head_portrait_id":9000001,"head_frame_id":9000002} } }""");
            P2PBridge.HandleEventLine($$"""{"event":"score_update","from_peer":"oldChalPeer","from_uid":1300000213,"entry":{"board":"ppc_challenge:{{activityNo - 1}}","bracket":9,"sub_key":0,"score":8888888,"character_ids":[1021001],"timestamp":1700000050,"profile":{"name":"OldIntensive","level":120} } }""");

            InvokeRegisteredRequestHandler(nameof(BossSingleGetChallengeRankRequest), harness.Session, 88_103,
                new BossSingleGetChallengeRankRequest { StageId = 0 });
            BossSingleGetChallengeRankResponse chalRankRsp = ReadResponsePayload<BossSingleGetChallengeRankResponse>(harness, 88_103, nameof(BossSingleGetChallengeRankResponse), "P2P PPC ChallengeGetRank");
            var chalRows = chalRankRsp.RankList.Select(r => Newtonsoft.Json.Linq.JObject.FromObject(r)).ToList();
            AssertEqual(true, chalRows.Any(r => r.Value<string>("Name") == "IntensivePeer"), "PPC ChallengeGetRank includes current week peer");
            AssertEqual(false, chalRows.Any(r => r.Value<string>("Name") == "OldIntensive"), "PPC ChallengeGetRank excludes previous week peer");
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
        }
        finally
        {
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
}
