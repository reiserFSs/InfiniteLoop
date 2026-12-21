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

            // Recommend list surfaces non-friended P2P peers.
            List<GetPlayerInfoListResponse.GetPlayerInfoListResponsePlayerInfo> rec = P2PBridge.GetRemoteRecommendList(localPlayer, 10);
            AssertEqual(true, rec.Any(p => p.Id == 1300000001u && p.Name == "Lucia"), "remote peerA appears in recommendations");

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
            P2PBridge.HandleEventLine("""{"event":"dorm_sync","from_peer":"peerA","from_uid":1300000001,"state":{"theme_id":1,"channel_id":1,"player_name":"Lucia","character_id":1021001,"x":2.5,"y":0.0,"z":-1.5,"angle":45.0,"state":1}}""");
            P2PBridge.HandleEventLine("""{"event":"dorm_action","from_peer":"peerA","from_uid":1300000001,"theme_id":1,"channel_id":1,"action_id":101}""");
            P2PBridge.HandleEventLine("""{"event":"dorm_note","from_peer":"peerA","from_uid":1300000001,"theme_id":1,"channel_id":1,"note":7}""");
            P2PBridge.HandleEventLine("""{"event":"dorm_exit","from_peer":"peerA","from_uid":1300000001,"theme_id":1,"channel_id":1}""");
        }
        finally
        {
            P2PBridge.ResetForTests();
        }
    }
}
