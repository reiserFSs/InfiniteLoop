use std::collections::BTreeSet;
use std::time::Duration;

use ascnet_p2p::node::P2PNode;
use ascnet_p2p::protocol::{
    synthetic_guild_id, ArenaAreaRecord, BridgeEvent, ChatPayload, DormPeerState,
    GuildMemberSummary, GuildSnapshot, GuildSummary, PeerProfile, ScoreEntry,
};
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
        ..Default::default()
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
                    ..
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
            arena_records: vec![],
            timestamp: 1_700_000_100,
            profile: Some(profile_a),
            relink_final_ranking: None,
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
    let dorm_guild_key = format!("{}:10000001", node_a.id());
    node_a
        .join_dorm(dorm_guild_key.clone(), 1, 1, vec![node_b.id()])
        .await
        .expect("a join dorm");
    node_b
        .join_dorm(dorm_guild_key.clone(), 1, 1, vec![node_a.id()])
        .await
        .expect("b join dorm");
    tokio::time::sleep(Duration::from_millis(250)).await;

    node_a
        .publish_dorm_sync(DormPeerState {
            guild_key: dorm_guild_key.clone(),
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
    assert_eq!(ev_dorm_sync.1.guild_key, dorm_guild_key);
    assert_eq!(ev_dorm_sync.1.character_id, 1021001);
    assert!((ev_dorm_sync.1.x - 3.5).abs() < 0.001);

    node_a
        .publish_dorm_action(dorm_guild_key.clone(), 1, 1, 101)
        .await
        .expect("publish_dorm_action");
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

    node_a
        .publish_dorm_note(dorm_guild_key.clone(), 1, 1, 7)
        .await
        .expect("publish_dorm_note");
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

    node_a
        .publish_dorm_exit(dorm_guild_key.clone(), 1, 1)
        .await
        .expect("publish_dorm_exit");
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

#[tokio::test]
async fn live_profile_update_gossips_without_chat() {
    let lookup_a = MemoryLookup::new();
    let lookup_b = MemoryLookup::new();

    let node_a = loopback_node(55, lookup_a.clone()).await;
    let node_b = loopback_node(66, lookup_b.clone()).await;

    lookup_a.add_endpoint_info(node_b.addr());
    lookup_b.add_endpoint_info(node_a.addr());

    node_a.join_channel(1, vec![]).await.expect("a join ch1");
    node_b
        .join_channel(1, vec![node_a.id()])
        .await
        .expect("b join ch1");
    tokio::time::sleep(Duration::from_millis(300)).await;

    let mut events_b = node_b.subscribe_events();
    let updated = PeerProfile {
        name: "AlphaUpdated".into(),
        level: 120,
        honor_level: 15,
        head_portrait_id: 9_010_203,
        head_frame_id: 9_020_304,
        medal_id: 7,
        nameplate_id: 17_050_101,
        sign: "Crimson".into(),
        likes: 99,
        guild_name: "Ascendants".into(),
    };

    assert!(node_a.update_profile(updated.clone()).await);
    // Identical consecutive update is deduplicated.
    assert!(!node_a.update_profile(updated.clone()).await);

    let target_peer = node_a.id().to_string();
    let got_profile = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::PeerProfile {
                peer_id,
                uid,
                online,
                profile,
            } = events_b.recv().await.expect("profile update event")
            {
                if peer_id == target_peer && profile.name == "AlphaUpdated" {
                    return (uid, online, profile);
                }
            }
        }
    })
    .await
    .expect("live profile update timeout");

    assert_eq!(got_profile.0, node_a.synthetic_uid());
    assert!(got_profile.1);
    assert_eq!(got_profile.2, updated);

    let BridgeEvent::Status { peers, .. } = node_b.status().await else {
        panic!("expected status event");
    };
    let summary = peers
        .into_iter()
        .find(|p| p.peer_id == target_peer)
        .expect("node_a in status peers");
    assert_eq!(summary.profile, Some(updated));

    // Blank ProfileUpdate must not overwrite a valid cached profile.
    node_a
        .set_local_profile(PeerProfile {
            name: "   ".into(),
            level: 0,
            ..Default::default()
        })
        .await;
    assert!(!node_a.update_profile(PeerProfile::default()).await);

    node_a.shutdown().await.expect("shutdown a");
    node_b.shutdown().await.expect("shutdown b");
}

#[tokio::test]
async fn hello_before_join_channel_broadcasts_on_join() {
    let lookup_a = MemoryLookup::new();
    let lookup_b = MemoryLookup::new();

    let node_a = loopback_node(77, lookup_a.clone()).await;
    let node_b = loopback_node(88, lookup_b.clone()).await;

    lookup_a.add_endpoint_info(node_b.addr());
    lookup_b.add_endpoint_info(node_a.addr());

    node_b
        .join_channel(1, vec![node_a.id()])
        .await
        .expect("b join ch1");
    let mut events_b = node_b.subscribe_events();

    let pre_join_profile = PeerProfile {
        name: "PreJoinVera".into(),
        level: 118,
        nameplate_id: 17_050_103,
        ..Default::default()
    };
    // Called before node_a joins Channel 1: returns false (not sent yet) but persists local_profile.
    assert!(!node_a.update_profile(pre_join_profile.clone()).await);

    node_a
        .join_channel(1, vec![node_b.id()])
        .await
        .expect("a join ch1");

    let target_peer = node_a.id().to_string();
    let got = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::PeerProfile {
                peer_id,
                profile,
                ..
            } = events_b.recv().await.expect("pre-join profile event")
            {
                if peer_id == target_peer && profile.name == "PreJoinVera" {
                    return profile;
                }
            }
        }
    })
    .await
    .expect("pre-join profile broadcast timeout");

    assert_eq!(got, pre_join_profile);

    node_a.shutdown().await.expect("shutdown a");
    node_b.shutdown().await.expect("shutdown b");
}

#[tokio::test]
async fn federated_guild_directory_lifecycle_and_dorm_isolation() {
    let lookup_a = MemoryLookup::new();
    let lookup_b = MemoryLookup::new();

    let node_a = loopback_node(91, lookup_a.clone()).await;
    let node_b = loopback_node(92, lookup_b.clone()).await;

    lookup_a.add_endpoint_info(node_b.addr());
    lookup_b.add_endpoint_info(node_a.addr());

    let mut events_a = node_a.subscribe_events();
    let mut events_b = node_b.subscribe_events();

    let profile_a = PeerProfile {
        name: "AlphaHost".into(),
        level: 120,
        ..Default::default()
    };
    let profile_b = PeerProfile {
        name: "BetaMember".into(),
        level: 100,
        ..Default::default()
    };
    node_a.set_local_profile(profile_a.clone()).await;
    node_b.set_local_profile(profile_b.clone()).await;

    // 1. Directory discovery.
    node_a
        .join_guild_directory(vec![node_b.id()])
        .await
        .expect("a join dir");
    node_b
        .join_guild_directory(vec![node_a.id()])
        .await
        .expect("b join dir");
    tokio::time::sleep(Duration::from_millis(300)).await;

    let expected_gid = synthetic_guild_id(&node_a.id(), 10_000_001);
    let expected_key = format!("{}:10000001", node_a.id());
    let summary = GuildSummary {
        source_guild_id: 10_000_001,
        name: "GrayRaven".into(),
        icon_id: 1,
        level: 3,
        option: 1,
        min_level: 1,
        member_count: 1,
        max_members: 40,
        leader_name: "AlphaHost".into(),
        active: true,
        ..Default::default()
    };
    node_a
        .publish_guild_announce(summary.clone())
        .await
        .expect("announce guild");

    let got_ann = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::GuildAnnounce { from_peer, summary } =
                events_b.recv().await.expect("dir recv")
            {
                return (from_peer, summary);
            }
        }
    })
    .await
    .expect("guild announce timeout");
    assert_eq!(got_ann.0, node_a.id().to_string());
    assert_eq!(got_ann.1.guild_key, expected_key);
    assert_eq!(got_ann.1.guild_id, expected_gid);
    assert!((50_000_000..=99_999_999).contains(&got_ann.1.guild_id));

    // 2. Apply -> Ack with snapshot.
    node_b
        .send_guild_apply(node_a.addr(), expected_key.clone())
        .await
        .expect("send_guild_apply");
    let got_apply = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::GuildApply {
                from_peer,
                guild_key,
                profile,
                ..
            } = events_a.recv().await.expect("apply recv")
            {
                return (from_peer, guild_key, profile);
            }
        }
    })
    .await
    .expect("guild apply timeout");
    assert_eq!(got_apply.0, node_b.id().to_string());
    assert_eq!(got_apply.1, expected_key);
    assert_eq!(got_apply.2.name, "BetaMember");

    let mut snap_summary = got_ann.1.clone();
    snap_summary.member_count = 2;
    let snapshot = GuildSnapshot {
        summary: snap_summary,
        members: vec![
            GuildMemberSummary {
                peer_id: node_a.id().to_string(),
                uid: node_a.synthetic_uid(),
                rank: 1,
                profile: profile_a,
                ..Default::default()
            },
            GuildMemberSummary {
                peer_id: node_b.id().to_string(),
                uid: node_b.synthetic_uid(),
                rank: 4,
                profile: profile_b,
                ..Default::default()
            },
        ],
        news: Vec::new(),
    };
    node_a
        .send_guild_apply_ack(node_b.addr(), expected_key.clone(), true, Some(snapshot))
        .await
        .expect("send_guild_apply_ack");
    let got_ack = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::GuildApplyAck {
                guild_key,
                approved,
                snapshot,
                ..
            } = events_b.recv().await.expect("ack recv")
            {
                return (guild_key, approved, snapshot);
            }
        }
    })
    .await
    .expect("guild ack timeout");
    assert_eq!(got_ack.0, expected_key);
    assert!(got_ack.1);
    assert_eq!(got_ack.2.unwrap().members.len(), 2);

    // 3. Per-guild chat.
    node_a
        .join_guild(expected_key.clone(), vec![node_b.id()])
        .await
        .expect("a join guild");
    node_b
        .join_guild(expected_key.clone(), vec![node_a.id()])
        .await
        .expect("b join guild");
    tokio::time::sleep(Duration::from_millis(250)).await;

    node_a
        .publish_guild_chat(
            expected_key.clone(),
            ChatPayload {
                msg_type: 1,
                content: "welcome to GrayRaven".into(),
                nick_name: "AlphaHost".into(),
                ..Default::default()
            },
            1,
        )
        .await
        .expect("guild chat");
    let got_chat = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::GuildChat {
                guild_key,
                msg,
                guild_rank_level,
                ..
            } = events_b.recv().await.expect("guild chat recv")
            {
                return (guild_key, msg.content, guild_rank_level);
            }
        }
    })
    .await
    .expect("guild chat timeout");
    assert_eq!(got_chat, (expected_key.clone(), "welcome to GrayRaven".into(), 1));

    // 3b. Shadow member publishes contribution stats over guild gossip -> host receives GuildMemberStats.
    node_b
        .publish_guild_member_stats(
            expected_key.clone(),
            ascnet_p2p::protocol::GuildMemberStatsPayload {
                contribute_in_7_days: 420,
                contribute_act: 275,
                contribute_history: 900,
                popularity: 18,
                last_login_time: 1_700_000_500,
                online_flag: 1,
                profile: None,
            },
        )
        .await
        .expect("publish guild member stats");
    let got_stats = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::GuildMemberStats {
                guild_key,
                from_peer,
                stats,
                ..
            } = events_a.recv().await.expect("guild stats recv")
            {
                return (guild_key, from_peer, stats);
            }
        }
    })
    .await
    .expect("guild member stats timeout");
    assert_eq!(got_stats.0, expected_key);
    assert_eq!(got_stats.1, node_b.id().to_string());
    assert_eq!(got_stats.2.contribute_act, 275);
    assert_eq!(got_stats.2.contribute_in_7_days, 420);

    // 4. Per-guild dorm isolation: node_b listens on a DIFFERENT guild_key on same (theme=1, channel=1).
    let other_guild_key = format!("{}:99999999", node_b.id());
    node_a
        .join_dorm(expected_key.clone(), 1, 1, vec![node_b.id()])
        .await
        .expect("a join dorm");
    node_b
        .join_dorm(other_guild_key, 1, 1, vec![node_a.id()])
        .await
        .expect("b join other dorm");
    tokio::time::sleep(Duration::from_millis(200)).await;
    node_a
        .publish_dorm_sync(DormPeerState {
            guild_key: expected_key.clone(),
            theme_id: 1,
            channel_id: 1,
            player_name: "AlphaHost".into(),
            character_id: 1021001,
            ..Default::default()
        })
        .await
        .expect("a publish dorm");
    let leaked = tokio::time::timeout(Duration::from_millis(450), async {
        loop {
            if let BridgeEvent::DormSync { .. } = events_b.recv().await.expect("recv") {
                return true;
            }
        }
    })
    .await;
    assert!(leaked.is_err(), "dorm sync must not leak across different guild_keys");

    // 4b. Joining the matching dorm with empty extra_bootstrap derives host_id from guild_key and emits DormNeighborUp.
    node_b
        .join_dorm(expected_key.clone(), 1, 1, vec![])
        .await
        .expect("b join matching dorm via host_id in guild_key");
    let got_neighbor = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::DormNeighborUp {
                guild_key,
                theme_id,
                channel_id,
            } = events_a.recv().await.expect("dorm neighbor recv")
            {
                return (guild_key, theme_id, channel_id);
            }
        }
    })
    .await
    .expect("dorm neighbor_up timeout");
    assert_eq!(got_neighbor, (expected_key.clone(), 1, 1));

    // 5. Leave & kick.
    node_b
        .send_guild_leave(node_a.addr(), expected_key.clone())
        .await
        .expect("send_guild_leave");
    let got_leave = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::GuildMemberLeft {
                from_peer,
                guild_key,
                ..
            } = events_a.recv().await.expect("leave recv")
            {
                return (from_peer, guild_key);
            }
        }
    })
    .await
    .expect("guild leave timeout");
    assert_eq!(got_leave, (node_b.id().to_string(), expected_key.clone()));

    node_a
        .send_guild_kick(node_b.addr(), expected_key.clone())
        .await
        .expect("send_guild_kick");
    let got_kick = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::GuildMemberKicked {
                from_peer,
                guild_key,
            } = events_b.recv().await.expect("kick recv")
            {
                return (from_peer, guild_key);
            }
        }
    })
    .await
    .expect("guild kick timeout");
    assert_eq!(got_kick, (node_a.id().to_string(), expected_key));

    node_a.shutdown().await.expect("shutdown a");
    node_b.shutdown().await.expect("shutdown b");
}

#[tokio::test]
async fn profile_showcase_rpc_and_arena_lineup_gossip() {
    let lookup_a = MemoryLookup::new();
    let lookup_b = MemoryLookup::new();
    let node_a = std::sync::Arc::new(loopback_node(61, lookup_a.clone()).await);
    let node_b = loopback_node(62, lookup_b.clone()).await;
    lookup_a.add_endpoint_info(node_b.addr());
    lookup_b.add_endpoint_info(node_a.addr());

    let mut events_a = node_a.subscribe_events();
    let mut events_b = node_b.subscribe_events();

    // Invalid section returns code 5 immediately without contacting peer.
    let invalid = node_a
        .fetch_profile_showcase(node_b.id(), "req-invalid".into(), "invalid_section".into(), 0)
        .await
        .expect("invalid section handled");
    match invalid {
        BridgeEvent::ProfileShowcaseResponse { code, .. } => assert_eq!(code, 5),
        other => panic!("unexpected event {other:?}"),
    }

    // Live direct PQ RPC showcase round-trip.
    let responder = std::sync::Arc::clone(&node_a);
    let node_b_id = node_b.id().to_string();
    let reply_task = tokio::spawn(async move {
        let req_id = tokio::time::timeout(Duration::from_secs(5), async {
            loop {
                if let BridgeEvent::ProfileShowcaseRequest {
                    request_id,
                    from_peer,
                    section,
                    character_id,
                    ..
                } = events_a.recv().await.expect("showcase req recv")
                {
                    assert_eq!(section, "character_info");
                    assert_eq!(character_id, 1021001);
                    assert_eq!(from_peer, node_b_id);
                    return request_id;
                }
            }
        })
        .await
        .expect("showcase request timeout");
        responder
            .reply_profile_showcase(req_id, 0, "{\"Code\":0,\"WeaponFashionId\":999}".into())
            .await;
    });

    let resp = node_b
        .fetch_profile_showcase(node_a.addr(), "req-1".into(), "character_info".into(), 1021001)
        .await
        .expect("fetch_profile_showcase");
    reply_task.await.expect("reply task panicked");
    match resp {
        BridgeEvent::ProfileShowcaseResponse {
            request_id,
            code,
            payload_json,
            section,
            character_id,
            ..
        } => {
            assert_eq!(request_id, "req-1");
            assert_eq!(section, "character_info");
            assert_eq!(character_id, 1021001);
            assert_eq!(code, 0);
            assert_eq!(payload_json, "{\"Code\":0,\"WeaponFashionId\":999}");
        }
        other => panic!("unexpected showcase response {other:?}"),
    }

    // ScoreEntry.arena_records gossip round-trip.
    node_a
        .join_leaderboards(vec![node_b.id()])
        .await
        .expect("join lb a");
    node_b
        .join_leaderboards(vec![node_a.id()])
        .await
        .expect("join lb b");
    tokio::time::sleep(Duration::from_millis(250)).await;
    let entry = ScoreEntry {
        board: "warzone".into(),
        bracket: 20,
        sub_key: 100,
        score: 1_500_000,
        character_ids: vec![1021001, 1031001, 1041001],
        arena_records: vec![ArenaAreaRecord {
            area_id: 101,
            point: 500_000,
            select_environment: 1,
            character_list: vec![1021001, 1031001, 0],
            head_fashion_ids: vec![111, 222, 0],
            head_fashion_types: vec![1, 1, 0],
            ability_list: vec![7500, 7200, 0],
            partner_list: vec![8001, 0, 0],
            quality_list: vec![6, 5, 0],
        }],
        timestamp: 1_700_000_500,
        profile: None,
        relink_final_ranking: None,
    };
    node_a
        .publish_score(entry.clone())
        .await
        .expect("publish_score");
    let got_score = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::ScoreUpdate { entry: recv, .. } =
                events_b.recv().await.expect("score recv")
            {
                return recv;
            }
        }
    })
    .await
    .expect("score update timeout");
    assert_eq!(got_score.arena_records, entry.arena_records);

    // ~50 KB quote-heavy JSON payload (which would exceed 65,532B if double-escaped as a string) round-trips cleanly.
    let mut big_items = serde_json::Map::new();
    for i in 0..900 {
        big_items.insert(
            format!("key_{i:04}"),
            serde_json::Value::String(format!("quoted_\"value\"_{i:04}_abcdefghijklmnop")),
        );
    }
    let big_json = serde_json::to_string(&serde_json::Value::Object(big_items)).expect("big json");
    assert!(
        big_json.len() > 46_000 && big_json.len() < 59_000,
        "unexpected big_json size: {}",
        big_json.len()
    );
    let mut events_a_big = node_a.subscribe_events();
    let responder_big = std::sync::Arc::clone(&node_a);
    let big_json_reply = big_json.clone();
    let reply_big = tokio::spawn(async move {
        let req_id = tokio::time::timeout(Duration::from_secs(5), async {
            loop {
                if let BridgeEvent::ProfileShowcaseRequest { request_id, section, .. } =
                    events_a_big.recv().await.expect("big req recv")
                {
                    if section == "characters" {
                        return request_id;
                    }
                }
            }
        })
        .await
        .expect("big showcase req timeout");
        responder_big
            .reply_profile_showcase(req_id, 0, big_json_reply)
            .await;
    });
    let big_resp = node_b
        .fetch_profile_showcase(node_a.addr(), "req-big".into(), "characters".into(), 0)
        .await
        .expect("fetch big showcase");
    reply_big.await.expect("reply big panicked");
    match big_resp {
        BridgeEvent::ProfileShowcaseResponse {
            request_id,
            code,
            payload_json,
            ..
        } => {
            assert_eq!(request_id, "req-big");
            assert_eq!(code, 0);
            let parsed_sent: serde_json::Value = serde_json::from_str(&big_json).unwrap();
            let parsed_recv: serde_json::Value = serde_json::from_str(&payload_json).unwrap();
            assert_eq!(parsed_recv, parsed_sent);
        }
        other => panic!("unexpected big showcase response {other:?}"),
    }

    // Oversized (>60KB) reply returns transient error code -1 and empty payload without dropping the QUIC stream.
    let huge_json = format!("{{\"blob\":\"{}\"}}", "x".repeat(61_000));
    let mut events_a_huge = node_a.subscribe_events();
    let responder_huge = std::sync::Arc::clone(&node_a);
    let reply_huge = tokio::spawn(async move {
        let req_id = tokio::time::timeout(Duration::from_secs(5), async {
            loop {
                if let BridgeEvent::ProfileShowcaseRequest { request_id, section, .. } =
                    events_a_huge.recv().await.expect("huge req recv")
                {
                    if section == "titles" {
                        return request_id;
                    }
                }
            }
        })
        .await
        .expect("huge showcase req timeout");
        responder_huge
            .reply_profile_showcase(req_id, 0, huge_json)
            .await;
    });
    let huge_resp = node_b
        .fetch_profile_showcase(node_a.addr(), "req-huge".into(), "titles".into(), 0)
        .await
        .expect("fetch huge showcase");
    reply_huge.await.expect("reply huge panicked");
    match huge_resp {
        BridgeEvent::ProfileShowcaseResponse {
            request_id,
            code,
            payload_json,
            ..
        } => {
            assert_eq!(request_id, "req-huge");
            assert_eq!(code, -1);
            assert!(payload_json.is_empty());
        }
        other => panic!("unexpected huge showcase response {other:?}"),
    }

    node_b.shutdown().await.expect("shutdown b");
}

#[tokio::test]
async fn local_profile_persists_across_restart_and_ignores_empty_update() {
    let temp_dir = std::env::temp_dir().join(format!(
        "ascnet-p2p-profile-restart-{}-{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos()
    ));
    let _ = std::fs::remove_dir_all(&temp_dir);

    let make_node = |seed: u8, lookup: MemoryLookup, data_dir: Option<std::path::PathBuf>| async move {
        let secret = SecretKey::from_bytes(&[seed; 32]);
        let endpoint = Endpoint::builder(presets::Minimal)
            .secret_key(secret.clone())
            .address_lookup(lookup)
            .bind()
            .await
            .expect("bind loopback endpoint");
        P2PNode::from_endpoint(endpoint, secret, data_dir, BTreeSet::new()).expect("build node")
    };

    let lookup_a = MemoryLookup::new();
    let node_a1 = make_node(71, lookup_a.clone(), Some(temp_dir.clone())).await;
    let saved = PeerProfile {
        name: "露西亚".into(),
        level: 120,
        guild_name: "GrayRaven".into(),
        ..Default::default()
    };
    let _ = node_a1.update_profile(saved.clone()).await;
    // Empty profile updates must not overwrite the persisted profile.
    assert!(!node_a1.update_profile(PeerProfile::default()).await);
    node_a1.shutdown().await.expect("shutdown a1");

    // Restart a fresh node on the same data_dir with no update_profile call.
    let lookup_a2 = MemoryLookup::new();
    let lookup_b = MemoryLookup::new();
    let node_a2 = make_node(71, lookup_a2.clone(), Some(temp_dir.clone())).await;
    let node_b = make_node(72, lookup_b.clone(), None).await;
    lookup_a2.add_endpoint_info(node_b.addr());
    lookup_b.add_endpoint_info(node_a2.addr());

    let fetched = node_b
        .fetch_profile(node_a2.addr())
        .await
        .expect("fetch persisted profile");
    assert_eq!(fetched, saved);

    node_a2.shutdown().await.expect("shutdown a2");
    node_b.shutdown().await.expect("shutdown b");
    let _ = std::fs::remove_dir_all(&temp_dir);
}

#[tokio::test]
async fn guild_invite_and_ack_round_trip() {
    let lookup_a = MemoryLookup::new();
    let lookup_b = MemoryLookup::new();
    let node_a = loopback_node(81, lookup_a.clone()).await;
    let node_b = loopback_node(82, lookup_b.clone()).await;
    lookup_a.add_endpoint_info(node_b.addr());
    lookup_b.add_endpoint_info(node_a.addr());

    let mut events_a = node_a.subscribe_events();
    let mut events_b = node_b.subscribe_events();

    let inviter = PeerProfile {
        name: "Leader".into(),
        level: 120,
        guild_name: "GrayRaven".into(),
        ..Default::default()
    };
    let invitee = PeerProfile {
        name: "Recruit".into(),
        level: 95,
        ..Default::default()
    };
    let summary = GuildSummary {
        source_guild_id: 7,
        name: "GrayRaven".into(),
        level: 3,
        min_level: 20,
        member_count: 1,
        max_members: 30,
        leader_name: "Leader".into(),
        active: true,
        ..Default::default()
    };
    let expected_key = format!("{}:7", node_a.id());
    let expected_id = synthetic_guild_id(&node_a.id(), 7);

    node_a
        .send_guild_invite(node_b.addr(), summary, inviter.clone())
        .await
        .expect("send_guild_invite");

    let got_invite = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::GuildInvite {
                from_peer,
                from_uid,
                summary,
                inviter,
            } = events_b.recv().await.expect("guild_invite recv")
            {
                return (from_peer, from_uid, summary, inviter);
            }
        }
    })
    .await
    .expect("guild_invite timeout");
    assert_eq!(got_invite.0, node_a.id().to_string());
    assert_eq!(got_invite.1, node_a.synthetic_uid());
    assert_eq!(got_invite.2.guild_key, expected_key);
    assert_eq!(got_invite.2.guild_id, expected_id);
    assert_eq!(got_invite.3.name, inviter.name);

    node_b
        .send_guild_invite_ack(node_a.addr(), expected_key.clone(), true, invitee.clone())
        .await
        .expect("send_guild_invite_ack");

    let got_ack = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::GuildInviteAck {
                from_peer,
                from_uid,
                guild_key,
                accepted,
                profile,
            } = events_a.recv().await.expect("guild_invite_ack recv")
            {
                return (from_peer, from_uid, guild_key, accepted, profile);
            }
        }
    })
    .await
    .expect("guild_invite_ack timeout");
    assert_eq!(got_ack.0, node_b.id().to_string());
    assert_eq!(got_ack.1, node_b.synthetic_uid());
    assert_eq!(got_ack.2, expected_key);
    assert!(got_ack.3);
    assert_eq!(got_ack.4.name, invitee.name);

    node_a.shutdown().await.expect("shutdown a");
    node_b.shutdown().await.expect("shutdown b");
}

#[tokio::test]
async fn peer_profile_persists_across_restart_while_peer_offline() {
    let temp_dir = std::env::temp_dir().join(format!(
        "ascnet-p2p-peer-profile-restart-{}-{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos()
    ));
    let _ = std::fs::remove_dir_all(&temp_dir);

    let make_node = |seed: u8, lookup: MemoryLookup, data_dir: Option<std::path::PathBuf>| async move {
        let secret = SecretKey::from_bytes(&[seed; 32]);
        let endpoint = Endpoint::builder(presets::Minimal)
            .secret_key(secret.clone())
            .address_lookup(lookup)
            .bind()
            .await
            .expect("bind loopback endpoint");
        P2PNode::from_endpoint(endpoint, secret, data_dir, BTreeSet::new()).expect("build node")
    };

    let lookup_a = MemoryLookup::new();
    let lookup_b = MemoryLookup::new();
    let node_a1 = make_node(85, lookup_a.clone(), Some(temp_dir.clone())).await;
    let node_b1 = make_node(86, lookup_b.clone(), None).await;
    lookup_a.add_endpoint_info(node_b1.addr());
    lookup_b.add_endpoint_info(node_a1.addr());

    let peer_b_id = node_b1.id();
    let peer_b_str = peer_b_id.to_string();
    let original_profile = PeerProfile {
        name: "露西亚·深红".into(),
        level: 108,
        head_portrait_id: 9000007,
        head_frame_id: 9000008,
        medal_id: 42,
        sign: "Offline test".into(),
        ..Default::default()
    };
    node_b1.set_local_profile(original_profile.clone()).await;
    node_a1.add_peer(peer_b_id).await.expect("add peer b");
    let fetched = node_a1
        .fetch_profile(node_b1.addr())
        .await
        .expect("fetch initial profile");
    assert_eq!(fetched, original_profile);
    assert!(temp_dir.join("peer_profiles.json").exists());

    // Empty profile updates must not overwrite cached remote profile.
    node_b1.set_local_profile(PeerProfile::default()).await;
    let _ = node_a1
        .fetch_profile(node_b1.addr())
        .await
        .expect("fetch empty profile");
    let BridgeEvent::Status { peers, .. } = node_a1.status().await else {
        panic!("expected status event");
    };
    let before_restart = peers
        .into_iter()
        .find(|p| p.peer_id == peer_b_str)
        .expect("peer b before restart");
    assert_eq!(before_restart.profile, Some(original_profile.clone()));
    assert!(before_restart.updated_at > 0);

    // Shut down both nodes; restart only A while B stays offline.
    node_b1.shutdown().await.expect("shutdown b1");
    node_a1.shutdown().await.expect("shutdown a1");

    // add_peer and fetch_profile can straddle a 1-second boundary; unchanged refreshes throttle disk writes,
    // so compare post-restart updated_at against what was persisted on disk once A has shut down.
    let persisted_before_restart = ascnet_p2p::identity::load_peer_profiles(&temp_dir)
        .expect("load persisted peer profiles")
        .get(&peer_b_id)
        .expect("persisted peer b before restart")
        .updated_at;
    assert!(persisted_before_restart > 0 && persisted_before_restart <= before_restart.updated_at);

    let lookup_a2 = MemoryLookup::new();
    let node_a2 = make_node(85, lookup_a2.clone(), Some(temp_dir.clone())).await;
    let BridgeEvent::Status { peers, .. } = node_a2.status().await else {
        panic!("expected status event after restart");
    };
    let offline_summary = peers
        .into_iter()
        .find(|p| p.peer_id == peer_b_str)
        .expect("peer b after restart");
    assert!(!offline_summary.online);
    assert_eq!(offline_summary.profile, Some(original_profile));
    assert_eq!(offline_summary.updated_at, persisted_before_restart);

    // When B comes back online with an updated profile, A must refresh it (probed_at was None).
    let lookup_b2 = MemoryLookup::new();
    let node_b2 = make_node(86, lookup_b2.clone(), None).await;
    let updated_profile = PeerProfile {
        name: "LuciaUpdated".into(),
        level: 120,
        head_portrait_id: 9000009,
        head_frame_id: 9000010,
        ..Default::default()
    };
    node_b2.set_local_profile(updated_profile.clone()).await;
    lookup_a2.add_endpoint_info(node_b2.addr());
    lookup_b2.add_endpoint_info(node_a2.addr());

    let mut events_a2 = node_a2.subscribe_events();
    node_a2
        .join_channel(1, vec![node_b2.id()])
        .await
        .expect("a2 join ch1");
    node_b2
        .join_channel(1, vec![node_a2.id()])
        .await
        .expect("b2 join ch1");

    let refreshed = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::PeerProfile {
                peer_id, profile, ..
            } = events_a2.recv().await.expect("refresh event")
            {
                if peer_id == peer_b_str && profile.name == "LuciaUpdated" {
                    return profile;
                }
            }
        }
    })
    .await
    .expect("refreshed profile timeout");
    assert_eq!(refreshed, updated_profile);

    node_a2.shutdown().await.expect("shutdown a2");
    node_b2.shutdown().await.expect("shutdown b2");
    let _ = std::fs::remove_dir_all(&temp_dir);
}

#[tokio::test]
async fn history_seeding_preserves_disk_peer_profile_even_when_updated_at_zero() {
    let temp_dir = std::env::temp_dir().join(format!(
        "ascnet-p2p-history-disk-precedence-{}-{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos()
    ));
    let _ = std::fs::remove_dir_all(&temp_dir);

    let secret_a = SecretKey::from_bytes(&[95u8; 32]);
    let secret_b = SecretKey::from_bytes(&[96u8; 32]);
    let peer_b_id = secret_b.public();
    let peer_b_str = peer_b_id.to_string();

    let disk_profile = PeerProfile {
        name: "DiskWins".into(),
        level: 120,
        ..Default::default()
    };
    let mut disk_map = std::collections::BTreeMap::new();
    disk_map.insert(
        peer_b_id,
        ascnet_p2p::identity::StoredPeerProfile {
            profile: disk_profile.clone(),
            updated_at: 0,
        },
    );
    ascnet_p2p::identity::save_peer_profiles(&temp_dir, &disk_map).expect("save disk profiles");

    // Seed a signed chat history entry from B carrying an older/different profile and newer timestamp.
    let crypto_b = ascnet_p2p::crypto::CryptoEngine::new(secret_b);
    let wire = ascnet_p2p::protocol::GossipWireMessage::WorldChat {
        channel: 1,
        msg: ChatPayload {
            msg_type: 1,
            content: "hello from history".into(),
            nick_name: "StaleHistory".into(),
            create_time: 1_766_400_000,
            profile: Some(PeerProfile {
                name: "StaleHistory".into(),
                level: 10,
                ..Default::default()
            }),
            ..Default::default()
        },
    };
    let env = crypto_b
        .seal_gossip(
            &ascnet_p2p::protocol::channel_topic(1),
            &serde_json::to_vec(&wire).expect("encode wire"),
        )
        .expect("seal gossip");
    let mut history_map = std::collections::BTreeMap::new();
    history_map.insert(
        1,
        vec![hex::encode(env.to_wire_bytes().expect("encode env"))],
    );
    ascnet_p2p::identity::save_chat_history(&temp_dir, &history_map).expect("save history");

    let lookup_a = MemoryLookup::new();
    let endpoint = Endpoint::builder(presets::Minimal)
        .secret_key(secret_a.clone())
        .address_lookup(lookup_a)
        .bind()
        .await
        .expect("bind loopback endpoint");
    let node_a =
        P2PNode::from_endpoint(endpoint, secret_a, Some(temp_dir.clone()), BTreeSet::new())
            .expect("build node");

    let BridgeEvent::Status { peers, .. } = node_a.status().await else {
        panic!("expected status event");
    };
    let summary = peers
        .into_iter()
        .find(|p| p.peer_id == peer_b_str)
        .expect("peer b in status");
    assert_eq!(summary.profile, Some(disk_profile));
    assert_eq!(summary.updated_at, 0);

    node_a.shutdown().await.expect("shutdown a");
    let _ = std::fs::remove_dir_all(&temp_dir);
}

#[tokio::test]
async fn bigworld_hub_sync_chat_and_exit_isolation() {
    let lookup_a = MemoryLookup::new();
    let lookup_b = MemoryLookup::new();
    let lookup_c = MemoryLookup::new();

    let node_a = loopback_node(101, lookup_a.clone()).await;
    let node_b = loopback_node(102, lookup_b.clone()).await;
    let node_c = loopback_node(103, lookup_c.clone()).await;

    lookup_a.add_endpoint_info(node_b.addr());
    lookup_a.add_endpoint_info(node_c.addr());
    lookup_b.add_endpoint_info(node_a.addr());
    lookup_b.add_endpoint_info(node_c.addr());
    lookup_c.add_endpoint_info(node_a.addr());
    lookup_c.add_endpoint_info(node_b.addr());

    // Private/instanced level 4003 (Lounge) must be rejected.
    assert!(node_a.join_bigworld(4003, vec![]).await.is_err());

    let mut events_b = node_b.subscribe_events();
    let mut events_c = node_c.subscribe_events();

    node_a
        .join_bigworld(4001, vec![node_b.id()])
        .await
        .expect("a join 4001");
    node_b
        .join_bigworld(4001, vec![node_a.id()])
        .await
        .expect("b join 4001");
    node_c
        .join_bigworld(5001, vec![node_a.id()])
        .await
        .expect("c join 5001");
    tokio::time::sleep(Duration::from_millis(300)).await;

    let sync_state = ascnet_p2p::protocol::BigWorldPeerState {
        level_id: 4001,
        player_name: "CommandantA".into(),
        npc_id: 3004,
        character_id: 1001,
        fashion_id: 100101,
        is_player_self: true,
        gender: 1,
        parts: vec![(101, 1), (102, 2)],
        x: 573.1,
        y: 144.6,
        z: 1340.2,
        qx: 0.0,
        qy: 0.5,
        qz: 0.0,
        qw: 0.866,
        move_type: 1,
        on_air_type: 0,
        ..Default::default()
    };
    node_a
        .publish_bigworld_sync(sync_state.clone())
        .await
        .expect("publish sync");

    let got_sync = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::BigWorldSync {
                from_peer,
                from_uid,
                state,
            } = events_b.recv().await.expect("b recv sync")
            {
                return (from_peer, from_uid, state);
            }
        }
    })
    .await
    .expect("bigworld sync timeout");
    assert_eq!(got_sync.0, node_a.id().to_string());
    assert_eq!(got_sync.1, node_a.synthetic_uid());
    assert_eq!(got_sync.2, sync_state);

    // Slash command in Babylonia hub chat must be dropped; normal message must arrive.
    node_a
        .publish_bigworld_chat(
            4001,
            ChatPayload {
                msg_type: 1,
                content: "/help".into(),
                nick_name: "CommandantA".into(),
                ..Default::default()
            },
        )
        .await
        .expect("publish slash chat");
    node_a
        .publish_bigworld_chat(
            4001,
            ChatPayload {
                msg_type: 1,
                content: "Meet at Commercial District A!".into(),
                nick_name: "CommandantA".into(),
                ..Default::default()
            },
        )
        .await
        .expect("publish hub chat");

    let got_chat = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::BigWorldChat {
                level_id,
                from_peer,
                msg,
                ..
            } = events_b.recv().await.expect("b recv chat")
            {
                return (level_id, from_peer, msg);
            }
        }
    })
    .await
    .expect("bigworld chat timeout");
    assert_eq!(got_chat.0, 4001);
    assert_eq!(got_chat.1, node_a.id().to_string());
    assert_eq!(got_chat.2.content, "Meet at Commercial District A!");

    // Forbidden behaviors (SetAnimatorLayer=13, SetEquipAnimatorLayer=14, SetDamageAttribSource=41),
    // malformed shapes (DoJump=11 empty ints, DoBehavior2ScriptEvent=33 wrong msgType), and NaN float3 must be rejected.
    for bad in [
        ascnet_p2p::protocol::BigWorldBehaviorPayload {
            behavior_type: 41,
            ints: vec![123],
            ..Default::default()
        },
        ascnet_p2p::protocol::BigWorldBehaviorPayload {
            behavior_type: 13,
            ints: vec![-1],
            ..Default::default()
        },
        ascnet_p2p::protocol::BigWorldBehaviorPayload {
            behavior_type: 14,
            ints: vec![999, 0, -1],
            ..Default::default()
        },
        ascnet_p2p::protocol::BigWorldBehaviorPayload {
            behavior_type: 11,
            ..Default::default()
        },
        ascnet_p2p::protocol::BigWorldBehaviorPayload {
            behavior_type: 33,
            ints: vec![31000101, 1234, 0],
            ..Default::default()
        },
        ascnet_p2p::protocol::BigWorldBehaviorPayload {
            behavior_type: 36,
            float3: vec![[f32::NAN, 0.0, 0.0], [0.0, 90.0, 0.0]],
            ..Default::default()
        },
    ] {
        assert!(node_a.publish_bigworld_behavior(4001, bad).await.is_err());
    }
    let sit_behavior = ascnet_p2p::protocol::BigWorldBehaviorPayload {
        behavior_type: 36,
        float3: vec![[573.1, 144.6, 1340.2], [0.0, 180.0, 0.0]],
        ..Default::default()
    };
    node_a
        .publish_bigworld_behavior(4001, sit_behavior.clone())
        .await
        .expect("publish sit behavior");
    let got_behavior = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::BigWorldBehavior {
                level_id,
                from_peer,
                behavior,
                ..
            } = events_b.recv().await.expect("b recv behavior")
            {
                return (level_id, from_peer, behavior);
            }
        }
    })
    .await
    .expect("bigworld behavior timeout");
    assert_eq!(got_behavior.0, 4001);
    assert_eq!(got_behavior.1, node_a.id().to_string());
    assert_eq!(got_behavior.2, sit_behavior);

    node_a
        .publish_bigworld_exit(4001)
        .await
        .expect("publish exit");
    let got_exit = tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::BigWorldExit {
                from_peer,
                level_id,
                ..
            } = events_b.recv().await.expect("b recv exit")
            {
                return (from_peer, level_id);
            }
        }
    })
    .await
    .expect("bigworld exit timeout");
    assert_eq!(got_exit.0, node_a.id().to_string());
    assert_eq!(got_exit.1, 4001);

    // Node C in hub 5001 must not receive any 4001 BigWorld events.
    let c_got_anything = tokio::time::timeout(Duration::from_millis(300), async {
        loop {
            match events_c.recv().await {
                Ok(
                    BridgeEvent::BigWorldSync { .. }
                    | BridgeEvent::BigWorldChat { .. }
                    | BridgeEvent::BigWorldBehavior { .. }
                    | BridgeEvent::BigWorldExit { .. },
                ) => return true,
                Ok(_) => continue,
                Err(_) => return false,
            }
        }
    })
    .await;
    assert!(c_got_anything.is_err(), "hub 5001 must not receive hub 4001 traffic");

    node_a.shutdown().await.expect("shutdown a");
    node_b.shutdown().await.expect("shutdown b");
    node_c.shutdown().await.expect("shutdown c");
}

#[tokio::test]
async fn leaderboard_scores_persist_across_restart_and_sync_to_late_joiner() {
    let temp_dir = std::env::temp_dir().join(format!(
        "ascnet-p2p-lb-sync-{}-{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos()
    ));
    let _ = std::fs::remove_dir_all(&temp_dir);

    let make_node = |seed: u8, lookup: MemoryLookup, data_dir: Option<std::path::PathBuf>| async move {
        let secret = SecretKey::from_bytes(&[seed; 32]);
        let endpoint = Endpoint::builder(presets::Minimal)
            .secret_key(secret.clone())
            .address_lookup(lookup)
            .bind()
            .await
            .expect("bind loopback endpoint");
        P2PNode::from_endpoint(endpoint, secret, data_dir, BTreeSet::new()).expect("build node")
    };

    let lookup_a1 = MemoryLookup::new();
    let node_a1 = make_node(111, lookup_a1.clone(), Some(temp_dir.clone())).await;
    let peer_a_id = node_a1.id();
    let peer_a_str = peer_a_id.to_string();

    let wz_score = ScoreEntry {
        board: "warzone".into(),
        bracket: 106,
        sub_key: 486,
        score: 3_450_000,
        character_ids: vec![1021001, 1021002, 1021003],
        arena_records: vec![ArenaAreaRecord {
            area_id: 20101,
            point: 1_250_000,
            select_environment: 2,
            character_list: vec![1021001, 1021002, 1021003],
            head_fashion_ids: vec![1021001, 0, 0],
            head_fashion_types: vec![1, 0, 0],
            ability_list: vec![8100, 7900, 7700],
            partner_list: vec![0, 0, 0],
            quality_list: vec![6, 5, 5],
        }],
        timestamp: 1_766_400_123,
        profile: Some(PeerProfile {
            name: "LegendAlice".into(),
            level: 120,
            head_portrait_id: 9000011,
            head_frame_id: 9000012,
            guild_name: "GrayRaven".into(),
            ..Default::default()
        }),
        relink_final_ranking: None,
    };
    let ppc_score = ScoreEntry {
        board: "ppc:486".into(),
        bracket: 7,
        sub_key: 0,
        score: 1_890_000,
        character_ids: vec![1021001, 1021002, 1021003],
        arena_records: Vec::new(),
        timestamp: 1_766_400_200,
        profile: wz_score.profile.clone(),
        relink_final_ranking: None,
    };

    // Publish both scores while no other node is online.
    node_a1
        .publish_score(wz_score.clone())
        .await
        .expect("publish wz score");
    node_a1
        .publish_score(ppc_score.clone())
        .await
        .expect("publish ppc score");
    assert!(temp_dir.join("leaderboard_scores.json").exists());
    // Self scores must never be echoed as remote entries to the local GameServer.
    assert!(node_a1.leaderboard_scores_snapshot().await.is_empty());

    // Restart node A from the same data directory.
    node_a1.shutdown().await.expect("shutdown a1");
    let lookup_a2 = MemoryLookup::new();
    let node_a2 = make_node(111, lookup_a2.clone(), Some(temp_dir.clone())).await;
    assert!(node_a2.leaderboard_scores_snapshot().await.is_empty());

    // Node C joins later (was never online when A published) and syncs A's persisted snapshot.
    let lookup_c = MemoryLookup::new();
    let node_c = make_node(112, lookup_c.clone(), None).await;
    lookup_c.add_endpoint_info(node_a2.addr());
    lookup_a2.add_endpoint_info(node_c.addr());

    let mut events_c = node_c.subscribe_events();
    node_c
        .join_leaderboards(vec![peer_a_id])
        .await
        .expect("c join leaderboards");

    let mut got_wz: Option<ScoreEntry> = None;
    let mut got_ppc: Option<ScoreEntry> = None;
    tokio::time::timeout(Duration::from_secs(10), async {
        while got_wz.is_none() || got_ppc.is_none() {
            if let BridgeEvent::ScoreUpdate {
                from_peer,
                entry,
                historical,
                ..
            } = events_c.recv().await.expect("c recv score")
            {
                assert_eq!(from_peer, peer_a_str);
                assert!(historical, "synced snapshot entries must be marked historical");
                if entry.board == "warzone" {
                    got_wz = Some(entry);
                } else if entry.board == "ppc:486" {
                    got_ppc = Some(entry);
                }
            }
        }
    })
    .await
    .expect("late joiner leaderboard sync timeout");

    assert_eq!(got_wz.as_ref(), Some(&wz_score));
    assert_eq!(got_ppc.as_ref(), Some(&ppc_score));

    let c_snapshot = node_c.leaderboard_scores_snapshot().await;
    assert_eq!(c_snapshot.len(), 2);

    // Offline profile backfill from signed leaderboard entry.
    let BridgeEvent::Status { peers, .. } = node_c.status().await else {
        panic!("expected status");
    };
    let peer_a_summary = peers
        .into_iter()
        .find(|p| p.peer_id == peer_a_str)
        .expect("peer a profile backfilled");
    assert_eq!(peer_a_summary.profile, wz_score.profile);

    node_a2.shutdown().await.expect("shutdown a2");
    node_c.shutdown().await.expect("shutdown c");
    let _ = std::fs::remove_dir_all(&temp_dir);
}
