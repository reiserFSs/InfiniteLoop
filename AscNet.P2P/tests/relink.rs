use std::collections::BTreeSet;
use std::net::SocketAddr;
use std::sync::Arc;
use std::time::Duration;

use ascnet_p2p::base64_util;
use ascnet_p2p::bridge::serve_bridge;
use ascnet_p2p::node::P2PNode;
use ascnet_p2p::protocol::{
    BridgeEvent, PeerProfile, RelinkFightPeer, RelinkFinalRankingRecord, RelinkRankPlayerInfo,
    RelinkRecruitListing, ScoreEntry,
};
use iroh::address_lookup::memory::MemoryLookup;
use iroh::endpoint::presets;
use iroh::{Endpoint, SecretKey};
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::net::TcpStream;

async fn loopback_node(seed: u8, lookup: MemoryLookup) -> P2PNode {
    let secret = SecretKey::from_bytes(&[seed; 32]);
    let endpoint = Endpoint::builder(presets::Minimal)
        .secret_key(secret.clone())
        .address_lookup(lookup)
        .bind()
        .await
        .expect("bind loopback endpoint");
    P2PNode::from_endpoint(endpoint, secret, None, BTreeSet::new()).expect("build node")
}

async fn connect_bridge(node: Arc<P2PNode>) -> (TcpStream, tokio::task::JoinHandle<()>) {
    let free = std::net::TcpListener::bind("127.0.0.1:0").expect("free port");
    let addr: SocketAddr = free.local_addr().expect("free port address");
    drop(free);
    let handle = tokio::spawn(async move {
        let _ = serve_bridge(node, addr).await;
    });
    for _ in 0..50 {
        if let Ok(stream) = TcpStream::connect(addr).await {
            return (stream, handle);
        }
        tokio::time::sleep(Duration::from_millis(20)).await;
    }
    panic!("bridge did not start");
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn relink_phase1_rooms_recruit_gossip_final_ranking_and_disconnect() {
    let lookup_host = MemoryLookup::new();
    let lookup_guest = MemoryLookup::new();

    let host = loopback_node(201, lookup_host.clone()).await;
    let guest = loopback_node(202, lookup_guest.clone()).await;
    lookup_host.add_endpoint_info(guest.addr());
    lookup_guest.add_endpoint_info(host.addr());

    let host_profile = PeerProfile {
        name: "HostLucia".into(),
        level: 120,
        head_portrait_id: 9_000_001,
        ..Default::default()
    };
    let guest_profile = PeerProfile {
        name: "GuestAlpha".into(),
        level: 115,
        head_portrait_id: 9_000_002,
        ..Default::default()
    };
    host.set_local_profile(host_profile.clone()).await;
    guest.set_local_profile(guest_profile.clone()).await;

    let mut host_events = host.subscribe_events();
    let mut guest_events = guest.subscribe_events();

    // 1. Relink recruit gossip topic: advertise public room + delist.
    host.join_relink_recruit(vec![guest.id()])
        .await
        .expect("host join recruit");
    guest
        .join_relink_recruit(vec![host.id()])
        .await
        .expect("guest join recruit");
    tokio::time::sleep(Duration::from_millis(300)).await;

    let listing = RelinkRecruitListing {
        host_peer_id: "spoofed-ignored".into(),
        room_id: "relink-room-902-1".into(),
        world_id: 902,
        sub_mode: 2,
        preferred_levels: vec![9002, 90009],
        member_count: 1,
        max_members: 3,
        ability_limit: 7000,
        need_match_teammate: true,
        final_ranking_exact_match: false,
        host_rank_id: 1001,
        host_name: "HostLucia".into(),
        active: true,
        updated_at: 1_766_500_000,
    };
    host.publish_relink_recruit(listing.clone())
        .await
        .expect("publish recruit");

    let recv_listing = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::RelinkRecruit {
                from_peer, listing, ..
            } = guest_events.recv().await.expect("guest recv recruit")
            {
                return (from_peer, listing);
            }
        }
    })
    .await
    .expect("recruit gossip timeout");
    assert_eq!(recv_listing.0, host.id().to_string());
    assert_eq!(recv_listing.1.host_peer_id, host.id().to_string());
    assert_eq!(recv_listing.1.room_id, "relink-room-902-1");
    assert_eq!(recv_listing.1.world_id, 902);
    assert_eq!(recv_listing.1.preferred_levels, vec![9002, 90009]);
    assert!(recv_listing.1.active);

    // Delist (active: false) propagates cleanly.
    let mut delist = listing.clone();
    delist.active = false;
    host.publish_relink_recruit(delist)
        .await
        .expect("publish delist");
    tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::RelinkRecruit { listing, .. } =
                guest_events.recv().await.expect("guest recv delist")
            {
                if !listing.active {
                    assert_eq!(listing.room_id, "relink-room-902-1");
                    break;
                }
            }
        }
    })
    .await
    .expect("delist gossip timeout");

    // Ephemeral Relink room commands must never be queued in the persistent disk outbox.
    assert!(!ascnet_p2p::outbox::Outbox::accepts(
        &ascnet_p2p::protocol::BridgeCommand::SendRelinkRoomJoin {
            peer_id: host.id().to_string(),
            room_id: "relink-room-902-1".into(),
            payload_json: "{}".into(),
        }
    ));
    assert!(!ascnet_p2p::outbox::Outbox::accepts(
        &ascnet_p2p::protocol::BridgeCommand::SendRelinkFightStart {
            peer_id: host.id().to_string(),
            room_id: "relink-room-902-1".into(),
            fight_id: "f1".into(),
            payload_json: "{}".into(),
        }
    ));

    // 2. Direct PQ Relink Room RPC lifecycle: invite -> join -> join_ack -> action -> state -> fight_start -> kick -> leave.
    host.send_relink_room_invite(
        guest.addr(),
        "relink-room-902-1".into(),
        902,
        2,
        r#"{"preferred_levels":[9002]}"#.into(),
    )
    .await
    .expect("send_relink_room_invite");
    tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::RelinkRoomInvite {
                from_peer,
                room_id,
                world_id,
                sub_mode,
                inviter,
                payload_json,
                ..
            } = guest_events.recv().await.expect("guest recv invite")
            {
                assert_eq!(from_peer, host.id().to_string());
                assert_eq!(room_id, "relink-room-902-1");
                assert_eq!(world_id, 902);
                assert_eq!(sub_mode, 2);
                assert_eq!(inviter.name, "HostLucia");
                assert_eq!(payload_json, r#"{"preferred_levels":[9002]}"#);
                break;
            }
        }
    })
    .await
    .expect("invite timeout");

    guest
        .send_relink_room_join(
            host.addr(),
            "relink-room-902-1".into(),
            r#"{"character_id":1021001,"ability":8100}"#.into(),
        )
        .await
        .expect("send_relink_room_join");
    tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::RelinkRoomJoin {
                from_peer,
                room_id,
                profile,
                payload_json,
                ..
            } = host_events.recv().await.expect("host recv join")
            {
                assert_eq!(from_peer, guest.id().to_string());
                assert_eq!(room_id, "relink-room-902-1");
                assert_eq!(profile.name, "GuestAlpha");
                assert!(payload_json.contains("1021001"));
                break;
            }
        }
    })
    .await
    .expect("join timeout");

    host.send_relink_room_join_ack(
        guest.addr(),
        "relink-room-902-1".into(),
        true,
        0,
        r#"{"room_id":"relink-room-902-1","members":[1,2]}"#.into(),
    )
    .await
    .expect("send_relink_room_join_ack");
    tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::RelinkRoomJoinAck {
                room_id,
                accepted,
                code,
                payload_json,
                ..
            } = guest_events.recv().await.expect("guest recv ack")
            {
                assert_eq!(room_id, "relink-room-902-1");
                assert!(accepted);
                assert_eq!(code, 0);
                assert!(payload_json.contains("members"));
                break;
            }
        }
    })
    .await
    .expect("join_ack timeout");

    guest
        .send_relink_room_action(
            host.addr(),
            "relink-room-902-1".into(),
            "ready".into(),
            r#"{"ready":true}"#.into(),
        )
        .await
        .expect("send_relink_room_action");
    tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::RelinkRoomAction {
                action,
                payload_json,
                ..
            } = host_events.recv().await.expect("host recv action")
            {
                assert_eq!(action, "ready");
                assert_eq!(payload_json, r#"{"ready":true}"#);
                break;
            }
        }
    })
    .await
    .expect("action timeout");

    host.send_relink_room_state(
        guest.addr(),
        "relink-room-902-1".into(),
        4,
        true,
        r#"{"ready_ids":[1,2]}"#.into(),
    )
    .await
    .expect("send_relink_room_state");
    tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::RelinkRoomState {
                seq,
                is_delta,
                payload_json,
                ..
            } = guest_events.recv().await.expect("guest recv state")
            {
                assert_eq!(seq, 4);
                assert!(is_delta);
                assert_eq!(payload_json, r#"{"ready_ids":[1,2]}"#);
                break;
            }
        }
    })
    .await
    .expect("state timeout");

    host.send_relink_fight_start(
        guest.addr(),
        "relink-room-902-1".into(),
        "fight-902-1".into(),
        r#"{"level_id":9002,"seed":42}"#.into(),
    )
    .await
    .expect("send_relink_fight_start");
    tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::RelinkFightStart {
                room_id,
                fight_id,
                payload_json,
                ..
            } = guest_events.recv().await.expect("guest recv fight_start")
            {
                assert_eq!(room_id, "relink-room-902-1");
                assert_eq!(fight_id, "fight-902-1");
                assert!(payload_json.contains("9002"));
                break;
            }
        }
    })
    .await
    .expect("fight_start timeout");

    host.send_relink_room_kick(guest.addr(), "relink-room-902-1".into(), 7)
        .await
        .expect("send_relink_room_kick");
    tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::RelinkRoomKick { room_id, reason, .. } =
                guest_events.recv().await.expect("guest recv kick")
            {
                assert_eq!(room_id, "relink-room-902-1");
                assert_eq!(reason, 7);
                break;
            }
        }
    })
    .await
    .expect("kick timeout");

    guest
        .send_relink_room_leave(host.addr(), "relink-room-902-1".into(), 1)
        .await
        .expect("send_relink_room_leave");
    tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::RelinkRoomLeave { room_id, reason, .. } =
                host_events.recv().await.expect("host recv leave")
            {
                assert_eq!(room_id, "relink-room-902-1");
                assert_eq!(reason, 1);
                break;
            }
        }
    })
    .await
    .expect("leave timeout");

    // 3. FinalRanking signed leaderboard sync, validation, distinct rank query, and finish_time tie-break.
    host.join_leaderboards(vec![guest.id()])
        .await
        .expect("host join lb");
    guest
        .join_leaderboards(vec![host.id()])
        .await
        .expect("guest join lb");
    tokio::time::sleep(Duration::from_millis(300)).await;

    // Invalid: missing relink_final_ranking on relink_final_ranking board must be rejected.
    assert!(host
        .publish_score(ScoreEntry {
            board: "relink_final_ranking".into(),
            bracket: 1,
            sub_key: 1001,
            score: 50_000,
            ..Default::default()
        })
        .await
        .is_err());

    // Invalid: 4 players exceeds 1..=3 team cap.
    let four_players: Vec<RelinkRankPlayerInfo> = (1..=4)
        .map(|i| RelinkRankPlayerInfo {
            player_id: i,
            character_id: 1021000 + i as i32,
            ..Default::default()
        })
        .collect();
    assert!(host
        .publish_score(ScoreEntry {
            board: "relink_final_ranking".into(),
            bracket: 1,
            sub_key: 1001,
            score: 50_000,
            relink_final_ranking: Some(RelinkFinalRankingRecord {
                challenge_rank_id: 1001,
                finish_time: 100,
                member_key: "bad".into(),
                players: four_players,
            }),
            ..Default::default()
        })
        .await
        .is_err());

    let team_players = vec![
        RelinkRankPlayerInfo {
            player_id: 10001,
            peer_id: host.id().to_string(),
            name: "HostLucia".into(),
            character_id: 1021001,
            style_type: 1,
            head_portrait_id: 9_000_001,
            head_frame_id: 9_000_001,
            team_id: 1,
        },
        RelinkRankPlayerInfo {
            player_id: 10002,
            peer_id: guest.id().to_string(),
            name: "GuestAlpha".into(),
            character_id: 1031001,
            style_type: 2,
            head_portrait_id: 9_000_002,
            head_frame_id: 9_000_002,
            team_id: 1,
        },
    ];

    let rank_1001_slow = ScoreEntry {
        board: "relink_final_ranking".into(),
        bracket: 1,
        sub_key: 1001,
        score: 120_000,
        character_ids: vec![1021001, 1031001],
        arena_records: vec![],
        timestamp: 1_766_500_010,
        profile: Some(host_profile.clone()),
        relink_final_ranking: Some(RelinkFinalRankingRecord {
            challenge_rank_id: 1001,
            finish_time: 140,
            member_key: "10001_10002".into(),
            players: team_players.clone(),
        }),
    };
    let rank_1001_fast = ScoreEntry {
        timestamp: 1_766_500_020,
        relink_final_ranking: Some(RelinkFinalRankingRecord {
            challenge_rank_id: 1001,
            finish_time: 95,
            member_key: "10001_10002".into(),
            players: team_players.clone(),
        }),
        ..rank_1001_slow.clone()
    };
    let rank_1002_entry = ScoreEntry {
        board: "relink_final_ranking".into(),
        bracket: 1,
        sub_key: 1002,
        score: 210_000,
        character_ids: vec![1021001],
        arena_records: vec![],
        timestamp: 1_766_500_030,
        profile: Some(host_profile),
        relink_final_ranking: Some(RelinkFinalRankingRecord {
            challenge_rank_id: 1002,
            finish_time: 80,
            member_key: "10001".into(),
            players: vec![team_players[0].clone()],
        }),
    };

    host.publish_score(rank_1001_slow)
        .await
        .expect("publish slow 1001");
    host.publish_score(rank_1001_fast.clone())
        .await
        .expect("publish fast 1001");
    host.publish_score(rank_1002_entry.clone())
        .await
        .expect("publish 1002");

    // Wait until guest receives all three updates and stores the better 95s finish_time for 1001.
    tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            let q1001 = guest
                .query_leaderboard(Some("relink_final_ranking"), Some(1), Some(1001), false)
                .await;
            let q1002 = guest
                .query_leaderboard(Some("relink_final_ranking"), Some(1), Some(1002), false)
                .await;
            if q1001.len() == 1
                && q1001[0]
                    .entry
                    .relink_final_ranking
                    .as_ref()
                    .is_some_and(|r| r.finish_time == 95)
                && q1002.len() == 1
            {
                assert_eq!(q1001[0].entry, rank_1001_fast);
                assert_eq!(q1002[0].entry, rank_1002_entry);
                break;
            }
            tokio::time::sleep(Duration::from_millis(50)).await;
        }
    })
    .await
    .expect("final ranking query timeout");

    // 4. Room watcher detects abrupt guest disconnect.
    let guest_id = guest.id();
    host.watch_relink_room_with_interval(
        "relink-room-902-1".into(),
        vec![guest_id],
        Duration::from_millis(120),
        Duration::from_millis(200),
    )
    .await
    .expect("watch room");

    guest.shutdown().await.expect("shutdown guest");

    // Room watcher emits room-scoped disconnect only (no spurious global PeerDisconnected).
    tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            match host_events.recv().await.expect("host recv disc") {
                BridgeEvent::RelinkRoomPeerDisconnected {
                    room_id,
                    peer_id,
                    reason,
                    ..
                } if room_id == "relink-room-902-1" && peer_id == guest_id.to_string() => {
                    assert_eq!(reason, "ping_timeout");
                    break;
                }
                BridgeEvent::PeerDisconnected { peer_id, .. }
                    if peer_id == guest_id.to_string() =>
                {
                    panic!("room watcher must not emit global PeerDisconnected");
                }
                _ => {}
            }
        }
    })
    .await
    .expect("room disconnect event timeout");

    host.shutdown().await.expect("shutdown host");
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn relink_phase3_fight_stream_ordering_routing_large_bridge_burst_and_disconnect() {
    let lookup_1 = MemoryLookup::new();
    let lookup_2 = MemoryLookup::new();
    let lookup_3 = MemoryLookup::new();

    let host = Arc::new(loopback_node(211, lookup_1.clone()).await);
    let guest_a = Arc::new(loopback_node(212, lookup_2.clone()).await);
    let guest_b = Arc::new(loopback_node(213, lookup_3.clone()).await);

    for (l, a, b) in [
        (&lookup_1, guest_a.addr(), guest_b.addr()),
        (&lookup_2, host.addr(), guest_b.addr()),
        (&lookup_3, host.addr(), guest_a.addr()),
    ] {
        l.add_endpoint_info(a);
        l.add_endpoint_info(b);
    }

    let fight_id = "relink-fight-coop-902";
    let mut host_events = host.subscribe_events();
    let mut guest_a_events = guest_a.subscribe_events();
    let mut guest_b_events = guest_b.subscribe_events();

    // Join 3-player fight: Host=1, GuestA=2, GuestB=3.
    host.join_relink_fight(
        fight_id.into(),
        1,
        vec![
            RelinkFightPeer {
                peer_id: guest_a.id().to_string(),
                ctrl_id: 2,
            },
            RelinkFightPeer {
                peer_id: guest_b.id().to_string(),
                ctrl_id: 3,
            },
        ],
    )
    .await
    .expect("host join fight");
    guest_a
        .join_relink_fight(
            fight_id.into(),
            2,
            vec![
                RelinkFightPeer {
                    peer_id: host.id().to_string(),
                    ctrl_id: 1,
                },
                RelinkFightPeer {
                    peer_id: guest_b.id().to_string(),
                    ctrl_id: 3,
                },
            ],
        )
        .await
        .expect("guest_a join fight");
    guest_b
        .join_relink_fight(
            fight_id.into(),
            3,
            vec![
                RelinkFightPeer {
                    peer_id: host.id().to_string(),
                    ctrl_id: 1,
                },
                RelinkFightPeer {
                    peer_id: guest_a.id().to_string(),
                    ctrl_id: 2,
                },
            ],
        )
        .await
        .expect("guest_b join fight");

    // 1. Targeted vs broadcast routing.
    // Broadcast from Host (to_ctrl_id == 0) reaches BOTH GuestA and GuestB.
    host.send_relink_fight_frame(
        fight_id,
        1,
        0,
        "XRpcActorReplicateList".into(),
        b"broadcast-from-host".to_vec(),
    )
    .await
    .expect("host broadcast");
    // Targeted from Host (to_ctrl_id == 2) reaches ONLY GuestA.
    host.send_relink_fight_frame(
        fight_id,
        1,
        2,
        "XRpcCommon".into(),
        b"only-for-guest-a".to_vec(),
    )
    .await
    .expect("host targeted to 2");
    // Targeted from GuestA to Host (to_ctrl_id == 1) reaches ONLY Host.
    guest_a
        .send_relink_fight_frame(
            fight_id,
            2,
            1,
            "XRpcMagic".into(),
            b"boss-hit-to-host".to_vec(),
        )
        .await
        .expect("guest_a targeted to 1");
    // Broadcast sentinel from Host (to_ctrl_id == 0) so GuestB proves it did not receive targeted frame.
    host.send_relink_fight_frame(
        fight_id,
        1,
        0,
        "XRpcSentinel".into(),
        b"sentinel".to_vec(),
    )
    .await
    .expect("host sentinel");

    // Verify Host received GuestA's XRpcMagic.
    tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::RelinkFightFrame {
                from_ctrl_id,
                to_ctrl_id,
                packet_name,
                payload_b64,
                ..
            } = host_events.recv().await.expect("host recv")
            {
                assert_eq!(from_ctrl_id, 2);
                assert_eq!(to_ctrl_id, 1);
                assert_eq!(packet_name, "XRpcMagic");
                assert_eq!(
                    base64_util::decode(&payload_b64, 1024).unwrap(),
                    b"boss-hit-to-host"
                );
                break;
            }
        }
    })
    .await
    .expect("host magic timeout");

    // Verify GuestA received all 3 frames in order: broadcast, targeted, sentinel.
    let mut a_packets = Vec::new();
    tokio::time::timeout(Duration::from_secs(5), async {
        while a_packets.len() < 3 {
            if let BridgeEvent::RelinkFightFrame { packet_name, .. } =
                guest_a_events.recv().await.expect("guest_a recv")
            {
                a_packets.push(packet_name);
            }
        }
    })
    .await
    .expect("guest_a routing timeout");
    assert_eq!(
        a_packets,
        vec!["XRpcActorReplicateList", "XRpcCommon", "XRpcSentinel"]
    );

    // Verify GuestB received ONLY broadcast + sentinel (never the targeted XRpcCommon or XRpcMagic).
    let mut b_packets = Vec::new();
    tokio::time::timeout(Duration::from_secs(5), async {
        while b_packets.len() < 2 {
            if let BridgeEvent::RelinkFightFrame { packet_name, .. } =
                guest_b_events.recv().await.expect("guest_b recv")
            {
                b_packets.push(packet_name);
            }
        }
    })
    .await
    .expect("guest_b routing timeout");
    assert_eq!(b_packets, vec!["XRpcActorReplicateList", "XRpcSentinel"]);

    // 2. High-rate burst throughput & strict FIFO ordering (200 frames Host -> GuestA).
    for i in 0u32..200 {
        host.send_relink_fight_frame(
            fight_id,
            1,
            2,
            "XRpcComponentAction".into(),
            i.to_le_bytes().to_vec(),
        )
        .await
        .expect("send burst frame");
    }
    let mut burst_received = Vec::with_capacity(200);
    let mut last_seq = 0u64;
    tokio::time::timeout(Duration::from_secs(10), async {
        while burst_received.len() < 200 {
            if let BridgeEvent::RelinkFightFrame {
                seq,
                packet_name,
                payload_b64,
                ..
            } = guest_a_events.recv().await.expect("burst recv")
            {
                if packet_name == "XRpcComponentAction" {
                    assert!(seq > last_seq, "fight seq must strictly increase");
                    last_seq = seq;
                    let raw = base64_util::decode(&payload_b64, 64).unwrap();
                    burst_received.push(u32::from_le_bytes(raw.try_into().unwrap()));
                }
            }
        }
    })
    .await
    .expect("200-frame burst timeout");
    assert_eq!(burst_received, (0u32..200).collect::<Vec<_>>());

    // 3. Large XRpcActorReplicate payload (512 KiB raw -> ~683 KiB base64 JSON) over TCP NDJSON bridges!
    let (mut host_bridge, host_bridge_task) = connect_bridge(Arc::clone(&host)).await;
    let (guest_a_bridge, guest_a_bridge_task) = connect_bridge(Arc::clone(&guest_a)).await;
    let mut guest_a_lines = BufReader::with_capacity(64 * 1024, guest_a_bridge).lines();

    let large_payload: Vec<u8> = (0..512 * 1024).map(|i| ((i * 31) % 251) as u8).collect();
    let large_b64 = base64_util::encode(&large_payload);
    assert!(
        large_b64.len() > 600_000,
        "base64 payload must exceed legacy 256 KiB MAX_WIRE_BYTES"
    );
    let cmd = serde_json::json!({
        "op": "send_relink_fight_frame",
        "fight_id": fight_id,
        "from_ctrl_id": 1,
        "to_ctrl_id": 2,
        "packet_name": "XRpcActorReplicate",
        "payload_b64": large_b64,
    })
    .to_string()
        + "\n";
    host_bridge
        .write_all(cmd.as_bytes())
        .await
        .expect("write large NDJSON fight frame");
    host_bridge.flush().await.expect("flush large NDJSON");

    tokio::time::timeout(Duration::from_secs(10), async {
        loop {
            let line = guest_a_lines
                .next_line()
                .await
                .expect("read bridge line")
                .expect("bridge open");
            if let Ok(BridgeEvent::RelinkFightFrame {
                packet_name,
                payload_b64,
                ..
            }) = serde_json::from_str::<BridgeEvent>(&line)
            {
                if packet_name == "XRpcActorReplicate" {
                    let decoded = base64_util::decode(&payload_b64, 1024 * 1024).unwrap();
                    assert_eq!(decoded.len(), large_payload.len());
                    assert_eq!(decoded, large_payload);
                    break;
                }
            }
        }
    })
    .await
    .expect("large NDJSON fight frame timeout");

    // Non-fight command > 256 KiB must still be rejected cleanly on the NDJSON bridge.
    let oversized_non_fight = serde_json::json!({
        "op": "publish_chat",
        "channel": 1,
        "msg": { "msg_type": 1, "content": "x".repeat(300_000), "nick_name": "Big" }
    })
    .to_string()
        + "\n";
    let mut host_bridge_lines = BufReader::new(host_bridge);
    host_bridge_lines
        .get_mut()
        .write_all(oversized_non_fight.as_bytes())
        .await
        .expect("write oversized chat");
    let mut err_line = String::new();
    tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            err_line.clear();
            assert!(host_bridge_lines.read_line(&mut err_line).await.unwrap() > 0);
            if let Ok(BridgeEvent::Error { message }) = serde_json::from_str(&err_line) {
                assert!(message.contains("exceeds"));
                break;
            }
        }
    })
    .await
    .expect("oversized non-fight error timeout");
    drop(host_bridge_lines);
    drop(guest_a_lines);
    host_bridge_task.abort();
    guest_a_bridge_task.abort();
    tokio::time::sleep(Duration::from_millis(50)).await;

    // 4. Graceful leave (GuestB leaves -> Host sees reason="left").
    let guest_b_id = guest_b.id();
    guest_b.leave_relink_fight(fight_id).await;
    tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::RelinkFightPeerLeft {
                fight_id: fid,
                peer_id,
                ctrl_id,
                reason,
                ..
            } = host_events.recv().await.expect("host recv left")
            {
                if peer_id == guest_b_id.to_string() {
                    assert_eq!(fid, fight_id);
                    assert_eq!(ctrl_id, 3);
                    assert_eq!(reason, "left");
                    break;
                }
            }
        }
    })
    .await
    .expect("graceful fight leave timeout");

    // 5. Abrupt disconnect (GuestA drops endpoint -> Host sees reason="disconnected" + PeerDisconnected).
    let guest_a_id = guest_a.id();
    Arc::try_unwrap(guest_a)
        .ok()
        .expect("unique guest_a")
        .shutdown()
        .await
        .expect("shutdown guest_a");

    let mut saw_fight_disc = false;
    let mut saw_peer_disc = false;
    tokio::time::timeout(Duration::from_secs(10), async {
        while !saw_fight_disc || !saw_peer_disc {
            match host_events.recv().await.expect("host recv abrupt disc") {
                BridgeEvent::RelinkFightPeerLeft {
                    fight_id: fid,
                    peer_id,
                    ctrl_id,
                    reason,
                    ..
                } if fid == fight_id && peer_id == guest_a_id.to_string() => {
                    assert_eq!(ctrl_id, 2);
                    assert_eq!(reason, "disconnected");
                    saw_fight_disc = true;
                }
                BridgeEvent::PeerDisconnected { peer_id, .. }
                    if peer_id == guest_a_id.to_string() =>
                {
                    saw_peer_disc = true;
                }
                _ => {}
            }
        }
    })
    .await
    .expect("abrupt fight disconnect timeout");

    Arc::try_unwrap(guest_b)
        .ok()
        .expect("unique guest_b")
        .shutdown()
        .await
        .expect("shutdown guest_b");
    Arc::try_unwrap(host)
        .ok()
        .expect("unique host")
        .shutdown()
        .await
        .expect("shutdown host");
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn relink_phase3_dial_before_join_rejoin_and_spoof_rejection() {
    let lookup_host = MemoryLookup::new();
    let lookup_guest = MemoryLookup::new();
    let lookup_rogue = MemoryLookup::new();

    let host = loopback_node(221, lookup_host.clone()).await;
    let guest = loopback_node(222, lookup_guest.clone()).await;
    let rogue_secret = SecretKey::from_bytes(&[223u8; 32]);
    let rogue_ep = Endpoint::builder(presets::Minimal)
        .secret_key(rogue_secret)
        .address_lookup(lookup_rogue.clone())
        .bind()
        .await
        .expect("bind rogue endpoint");

    lookup_host.add_endpoint_info(guest.addr());
    lookup_guest.add_endpoint_info(host.addr());
    lookup_rogue.add_endpoint_info(host.addr());
    lookup_host.add_endpoint_info(rogue_ep.addr());

    let fight_id = "relink-race-rejoin-902";
    let mut guest_events = guest.subscribe_events();

    // 1. Host joins and sends frame BEFORE guest calls join_relink_fight (tests pinned wait_for_fight wakeup).
    host.join_relink_fight(
        fight_id.into(),
        1,
        vec![RelinkFightPeer {
            peer_id: guest.id().to_string(),
            ctrl_id: 2,
        }],
    )
    .await
    .expect("host join");
    host.send_relink_fight_frame(
        fight_id,
        1,
        2,
        "XRpcActorReplicate".into(),
        b"early-actor".to_vec(),
    )
    .await
    .expect("host early send");

    tokio::time::sleep(Duration::from_millis(120)).await;
    guest
        .join_relink_fight(
            fight_id.into(),
            2,
            vec![RelinkFightPeer {
                peer_id: host.id().to_string(),
                ctrl_id: 1,
            }],
        )
        .await
        .expect("guest delayed join");

    tokio::time::timeout(Duration::from_secs(3), async {
        loop {
            if let BridgeEvent::RelinkFightFrame {
                packet_name,
                payload_b64,
                ..
            } = guest_events.recv().await.expect("guest recv early")
            {
                assert_eq!(packet_name, "XRpcActorReplicate");
                assert_eq!(
                    base64_util::decode(&payload_b64, 64).unwrap(),
                    b"early-actor"
                );
                break;
            }
        }
    })
    .await
    .expect("early dial-before-join frame must wake immediately");

    // 2. Unauthorized rogue peer attempting to open a FIGHT_ALPN stream to host must be rejected.
    let rogue_conn = rogue_ep
        .connect(host.addr(), ascnet_p2p::protocol::FIGHT_ALPN)
        .await
        .expect("rogue connect");
    let mut rogue_send = rogue_conn.open_uni().await.expect("rogue open_uni");
    let mut header = Vec::new();
    header.push(1u8);
    header.extend_from_slice(&(fight_id.len() as u16).to_le_bytes());
    header.extend_from_slice(fight_id.as_bytes());
    header.push(2u8); // trying to impersonate ctrl_id 2
    let _ = rogue_send.write_all(&header).await;
    let _ = rogue_send.finish();
    // Host must NOT emit any frame from rogue_ep; verify live guest still communicates cleanly.
    let mut host_events = host.subscribe_events();
    guest
        .send_relink_fight_frame(fight_id, 2, 1, "XRpcMagic".into(), b"legit-hit".to_vec())
        .await
        .expect("guest legit send");
    tokio::time::timeout(Duration::from_secs(3), async {
        loop {
            if let BridgeEvent::RelinkFightFrame {
                from_peer,
                packet_name,
                ..
            } = host_events.recv().await.expect("host recv")
            {
                assert_eq!(from_peer, guest.id().to_string());
                assert_eq!(packet_name, "XRpcMagic");
                break;
            }
        }
    })
    .await
    .expect("legit frame after rogue probe");

    // 3. Rejoin the same fight_id cleanly without stale Leave poisoning the new session.
    host.leave_relink_fight(fight_id).await;
    guest.leave_relink_fight(fight_id).await;
    tokio::time::sleep(Duration::from_millis(50)).await;

    host.join_relink_fight(
        fight_id.into(),
        1,
        vec![RelinkFightPeer {
            peer_id: guest.id().to_string(),
            ctrl_id: 2,
        }],
    )
    .await
    .expect("host rejoin");
    guest
        .join_relink_fight(
            fight_id.into(),
            2,
            vec![RelinkFightPeer {
                peer_id: host.id().to_string(),
                ctrl_id: 1,
            }],
        )
        .await
        .expect("guest rejoin");
    host.send_relink_fight_frame(fight_id, 1, 2, "XRpcCommon".into(), b"after-rejoin".to_vec())
        .await
        .expect("send after rejoin");

    tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::RelinkFightFrame {
                packet_name,
                payload_b64,
                ..
            } = guest_events.recv().await.expect("guest recv rejoin")
            {
                if packet_name == "XRpcCommon" {
                    assert_eq!(
                        base64_util::decode(&payload_b64, 64).unwrap(),
                        b"after-rejoin"
                    );
                    break;
                }
            }
        }
    })
    .await
    .expect("rejoin frame timeout");

    rogue_ep.close().await;
    guest.shutdown().await.expect("shutdown guest");
    host.shutdown().await.expect("shutdown host");
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn relink_phase3_leave_flushes_queued_terminal_frames_before_peer_left() {
    let lookup_host = MemoryLookup::new();
    let lookup_guest = MemoryLookup::new();

    let host = loopback_node(225, lookup_host.clone()).await;
    let guest = loopback_node(226, lookup_guest.clone()).await;
    lookup_host.add_endpoint_info(guest.addr());
    lookup_guest.add_endpoint_info(host.addr());

    let fight_id = "relink-terminal-flush-902";
    let mut guest_events = guest.subscribe_events();

    host.join_relink_fight(
        fight_id.into(),
        1,
        vec![RelinkFightPeer {
            peer_id: guest.id().to_string(),
            ctrl_id: 2,
        }],
    )
    .await
    .expect("host join");
    guest
        .join_relink_fight(
            fight_id.into(),
            2,
            vec![RelinkFightPeer {
                peer_id: host.id().to_string(),
                ctrl_id: 1,
            }],
        )
        .await
        .expect("guest join");

    // Ensure the QUIC stream is established first with an initial frame.
    host.send_relink_fight_frame(fight_id, 1, 2, "XRpcReady".into(), b"ok".to_vec())
        .await
        .expect("send ready");
    tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::RelinkFightFrame { packet_name, .. } =
                guest_events.recv().await.expect("guest recv ready")
            {
                if packet_name == "XRpcReady" {
                    break;
                }
            }
        }
    })
    .await
    .expect("ready frame timeout");

    // Immediately queue terminal frames and call leave_relink_fight with zero sleep.
    for (name, payload) in [
        ("RpcFinishFight", &b"finish"[..]),
        ("FightFinishNotify", &b"notify"[..]),
        ("ControlHostAbort", &b"abort"[..]),
    ] {
        host.send_relink_fight_frame(fight_id, 1, 0, name.into(), payload.to_vec())
            .await
            .expect("send terminal frame");
    }
    host.leave_relink_fight(fight_id).await;

    let mut observed = Vec::new();
    tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            match guest_events.recv().await.expect("guest recv terminal") {
                BridgeEvent::RelinkFightFrame {
                    fight_id: fid,
                    packet_name,
                    ..
                } if fid == fight_id => {
                    observed.push(packet_name);
                }
                BridgeEvent::RelinkFightPeerLeft {
                    fight_id: fid,
                    ctrl_id,
                    reason,
                    ..
                } if fid == fight_id => {
                    assert_eq!(ctrl_id, 1);
                    assert_eq!(reason, "left");
                    observed.push("LEFT".into());
                    break;
                }
                _ => {}
            }
        }
    })
    .await
    .expect("terminal flush + leave timeout");

    assert_eq!(
        observed,
        vec![
            "RpcFinishFight",
            "FightFinishNotify",
            "ControlHostAbort",
            "LEFT"
        ]
    );

    guest.shutdown().await.expect("shutdown guest");
    host.shutdown().await.expect("shutdown host");
}
