use std::collections::BTreeSet;
use std::time::Duration;

use ascnet_p2p::node::P2PNode;
use ascnet_p2p::protocol::{BridgeEvent, ChatPayload, DormPeerState, PeerProfile, ScoreEntry};
use iroh::address_lookup::memory::MemoryLookup;
use iroh::endpoint::presets;
use iroh::{Endpoint, SecretKey};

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

#[tokio::test]
async fn two_nodes_exchange_profile_dm_and_world_chat() {
    let lookup_a = MemoryLookup::new();
    let lookup_b = MemoryLookup::new();

    let node_a = loopback_node(11, lookup_a.clone()).await;
    let node_b = loopback_node(22, lookup_b.clone()).await;

    lookup_a.add_endpoint_info(node_b.addr());
    lookup_b.add_endpoint_info(node_a.addr());

    let profile_a = PeerProfile {
        name: "Lucia".into(),
        level: 120,
        honor_level: 10,
        head_portrait_id: 9_000_001,
        head_frame_id: 9_000_001,
        medal_id: 0,
        sign: "Gray Raven".into(),
        likes: 42,
        guild_name: "Babylonia".into(),
    };
    node_a.set_local_profile(profile_a.clone()).await;

    // 1. Direct profile fetch over QUIC.
    let fetched = node_b
        .fetch_profile(node_a.addr())
        .await
        .expect("fetch_profile");
    assert_eq!(fetched, profile_a);

    // 2. Direct DM over QUIC.
    let mut events_b = node_b.subscribe_events();
    let dm = ChatPayload {
        msg_type: 1,
        content: "hello from A".into(),
        nick_name: "Lucia".into(),
        icon: 9_000_001,
        create_time: 1_700_000_000,
        profile: Some(profile_a.clone()),
        ..Default::default()
    };
    node_a.send_dm(node_b.addr(), dm.clone()).await.expect("send_dm");

    let ev = tokio::time::timeout(Duration::from_secs(5), events_b.recv())
        .await
        .expect("dm timeout")
        .expect("dm event");
    match ev {
        BridgeEvent::DirectChat {
            from_peer,
            from_uid,
            msg,
        } => {
            assert_eq!(from_peer, node_a.id().to_string());
            assert_eq!(from_uid, node_a.synthetic_uid());
            assert_eq!(msg.content, "hello from A");
        }
        other => panic!("expected DirectChat, got {other:?}"),
    }

    // 3. World Chat Channel 1 over iroh-gossip.
    node_a.join_channel(1, vec![]).await.expect("a join ch1");
    node_b
        .join_channel(1, vec![node_a.id()])
        .await
        .expect("b join ch1");

    // Wait briefly for gossip mesh to form between A and B.
    tokio::time::sleep(Duration::from_millis(300)).await;

    let world_msg = ChatPayload {
        msg_type: 1,
        content: "world chat ch1".into(),
        nick_name: "Lucia".into(),
        icon: 9_000_001,
        create_time: 1_700_000_001,
        profile: Some(profile_a.clone()),
        ..Default::default()
    };
    node_a
        .publish_chat(1, world_msg)
        .await
        .expect("publish_chat");

    let got_world = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            match events_b.recv().await.expect("world recv") {
                BridgeEvent::WorldChat {
                    channel,
                    from_peer,
                    from_uid,
                    msg,
                } => return (channel, from_peer, from_uid, msg),
                _ => continue,
            }
        }
    })
    .await
    .expect("world chat timeout");

    assert_eq!(got_world.0, 1);
    assert_eq!(got_world.1, node_a.id().to_string());
    assert_eq!(got_world.2, node_a.synthetic_uid());
    assert_eq!(got_world.3.content, "world chat ch1");

    // 4. Native friend request -> accept -> delete over QUIC.
    let mut events_a = node_a.subscribe_events();
    let profile_b = PeerProfile {
        name: "Luna".into(),
        level: 100,
        ..Default::default()
    };
    node_b.set_local_profile(profile_b.clone()).await;

    node_a
        .send_friend_apply(node_b.addr())
        .await
        .expect("send_friend_apply");
    let ev_apply = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::FriendApply { from_uid, profile, .. } = events_b.recv().await.expect("apply recv") {
                return (from_uid, profile);
            }
        }
    })
    .await
    .expect("friend_apply timeout");
    assert_eq!(ev_apply.0, node_a.synthetic_uid());
    assert_eq!(ev_apply.1.name, "Lucia");

    node_b
        .send_friend_accept(node_a.addr())
        .await
        .expect("send_friend_accept");
    let ev_accept = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::FriendAccepted { from_uid, profile, .. } = events_a.recv().await.expect("accept recv") {
                return (from_uid, profile);
            }
        }
    })
    .await
    .expect("friend_accept timeout");
    assert_eq!(ev_accept.0, node_b.synthetic_uid());
    assert_eq!(ev_accept.1.name, "Luna");

    node_a
        .send_friend_delete(node_b.addr())
        .await
        .expect("send_friend_delete");
    let ev_del = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::FriendDeleted { from_uid, .. } = events_b.recv().await.expect("delete recv") {
                return from_uid;
            }
        }
    })
    .await
    .expect("friend_delete timeout");
    assert_eq!(ev_del, node_a.synthetic_uid());

    // 5. Leaderboard score gossip (War Zone) over iroh-gossip.
    node_a.join_leaderboards(vec![]).await.expect("a join lb");
    node_b
        .join_leaderboards(vec![node_a.id()])
        .await
        .expect("b join lb");
    tokio::time::sleep(Duration::from_millis(300)).await;

    node_a
        .publish_score(ScoreEntry {
            board: "warzone".into(),
            bracket: 15,
            sub_key: 100,
            score: 5_120_000,
            character_ids: vec![1441003, 1061004, 1321003],
            timestamp: 1_700_000_100,
            profile: Some(profile_a),
        })
        .await
        .expect("publish_score");

    let ev_score = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::ScoreUpdate { from_uid, entry, .. } = events_b.recv().await.expect("score recv") {
                return (from_uid, entry);
            }
        }
    })
    .await
    .expect("score_update timeout");
    assert_eq!(ev_score.0, node_a.synthetic_uid());
    assert_eq!(ev_score.1.board, "warzone");
    assert_eq!(ev_score.1.score, 5_120_000);

    // 6. Mentor apply -> accept -> chat -> dismiss over QUIC.
    node_a
        .send_mentor_apply(node_b.addr(), true)
        .await
        .expect("send_mentor_apply");
    let ev_m_apply = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::MentorApply { from_uid, is_teacher_applying, .. } = events_b.recv().await.expect("m_apply") {
                return (from_uid, is_teacher_applying);
            }
        }
    })
    .await
    .expect("mentor_apply timeout");
    assert_eq!(ev_m_apply, (node_a.synthetic_uid(), true));

    node_b
        .send_mentor_accept(node_a.addr(), false)
        .await
        .expect("send_mentor_accept");
    let ev_m_accept = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::MentorAccepted { from_uid, is_teacher_accepting, .. } = events_a.recv().await.expect("m_accept") {
                return (from_uid, is_teacher_accepting);
            }
        }
    })
    .await
    .expect("mentor_accept timeout");
    assert_eq!(ev_m_accept, (node_b.synthetic_uid(), false));

    node_a
        .send_mentor_chat(
            node_b.addr(),
            ChatPayload {
                msg_type: 1,
                content: "good job student".into(),
                nick_name: "Lucia".into(),
                ..Default::default()
            },
        )
        .await
        .expect("send_mentor_chat");
    let ev_m_chat = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::MentorChat { from_uid, msg, .. } = events_b.recv().await.expect("m_chat") {
                return (from_uid, msg.content);
            }
        }
    })
    .await
    .expect("mentor_chat timeout");
    assert_eq!(ev_m_chat, (node_a.synthetic_uid(), "good job student".to_string()));

    node_a
        .send_mentor_dismiss(node_b.addr())
        .await
        .expect("send_mentor_dismiss");
    let ev_m_dismiss = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::MentorDismissed { from_uid, .. } = events_b.recv().await.expect("m_dismiss") {
                return from_uid;
            }
        }
    })
    .await
    .expect("mentor_dismiss timeout");
    assert_eq!(ev_m_dismiss, node_a.synthetic_uid());

    // 7. Guild Dorm gossip sync, action, note, and exit (signed, replay-checked gossip over QUIC TLS 1.3).
    node_a
        .join_dorm(1, 1, vec![node_b.id()])
        .await
        .expect("a join dorm");
    node_b
        .join_dorm(1, 1, vec![node_a.id()])
        .await
        .expect("b join dorm");
    tokio::time::sleep(Duration::from_millis(250)).await;

    node_a
        .publish_dorm_sync(DormPeerState {
            theme_id: 1,
            channel_id: 1,
            player_name: "Lucia".into(),
            character_id: 1021001,
            x: 3.5,
            y: 0.0,
            z: -2.25,
            angle: 90.0,
            state: 1,
        })
        .await
        .expect("publish_dorm_sync");
    let ev_dorm_sync = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::DormSync { from_uid, state, .. } = events_b.recv().await.expect("dorm_sync") {
                return (from_uid, state);
            }
        }
    })
    .await
    .expect("dorm_sync timeout");
    assert_eq!(ev_dorm_sync.0, node_a.synthetic_uid());
    assert_eq!(ev_dorm_sync.1.character_id, 1021001);
    assert!((ev_dorm_sync.1.x - 3.5).abs() < 0.001);

    node_a.publish_dorm_action(1, 1, 101).await.expect("publish_dorm_action");
    let ev_dorm_act = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::DormAction { from_uid, action_id, .. } = events_b.recv().await.expect("dorm_act") {
                return (from_uid, action_id);
            }
        }
    })
    .await
    .expect("dorm_action timeout");
    assert_eq!(ev_dorm_act, (node_a.synthetic_uid(), 101));

    node_a.publish_dorm_note(1, 1, 7).await.expect("publish_dorm_note");
    let ev_dorm_note = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::DormNote { from_uid, note, .. } = events_b.recv().await.expect("dorm_note") {
                return (from_uid, note);
            }
        }
    })
    .await
    .expect("dorm_note timeout");
    assert_eq!(ev_dorm_note, (node_a.synthetic_uid(), 7));

    node_a.publish_dorm_exit(1, 1).await.expect("publish_dorm_exit");
    let ev_dorm_exit = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::DormExit { from_uid, .. } = events_b.recv().await.expect("dorm_exit") {
                return from_uid;
            }
        }
    })
    .await
    .expect("dorm_exit timeout");
    assert_eq!(ev_dorm_exit, node_a.synthetic_uid());

    node_a.shutdown().await.expect("shutdown a");
    node_b.shutdown().await.expect("shutdown b");
}

#[tokio::test]
async fn auto_fetches_profile_on_bootstrap_peer_discovery() {
    let lookup_a = MemoryLookup::new();
    let lookup_b = MemoryLookup::new();

    let node_a = loopback_node(33, lookup_a.clone()).await;
    let node_b = loopback_node(44, lookup_b.clone()).await;

    lookup_a.add_endpoint_info(node_b.addr());
    lookup_b.add_endpoint_info(node_a.addr());

    node_b
        .set_local_profile(PeerProfile {
            name: "Liv".into(),
            level: 100,
            ..Default::default()
        })
        .await;

    let mut events_a = node_a.subscribe_events();
    node_a
        .register_bootstrap_peers(vec![node_b.id()])
        .await
        .expect("register bootstrap peer");

    let target_peer = node_b.id().to_string();
    let (uid, name, online) = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::PeerProfile {
                peer_id,
                uid,
                profile,
                online,
            } = events_a.recv().await.expect("peer profile event")
            {
                if peer_id == target_peer {
                    return (uid, profile.name, online);
                }
            }
        }
    })
    .await
    .expect("auto profile fetch timeout");

    assert_eq!(uid, node_b.synthetic_uid());
    assert_eq!(name, "Liv");
    assert!(online);

    node_a.shutdown().await.expect("shutdown a");
    node_b.shutdown().await.expect("shutdown b");
}
