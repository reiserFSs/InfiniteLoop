use std::collections::BTreeSet;
use std::net::SocketAddr;
use std::sync::Arc;
use std::time::Duration;

use ascnet_p2p::bridge::{deliver_waiting, serve_bridge};
use ascnet_p2p::node::P2PNode;
use ascnet_p2p::protocol::BridgeEvent;
use iroh::address_lookup::memory::MemoryLookup;
use iroh::endpoint::presets;
use iroh::{Endpoint, SecretKey};
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::net::TcpStream;

async fn loopback_node(seed: u8, lookup: MemoryLookup) -> P2PNode {
    stored_node(seed, lookup, None).await
}

async fn stored_node(seed: u8, lookup: MemoryLookup, dir: Option<std::path::PathBuf>) -> P2PNode {
    endpoint_node(seed, lookup, dir, false).await
}

async fn endpoint_node(seed: u8, lookup: MemoryLookup, dir: Option<std::path::PathBuf>, inbox: bool) -> P2PNode {
    let secret = SecretKey::from_bytes(&[seed; 32]);
    let endpoint = Endpoint::builder(presets::Minimal)
        .secret_key(secret.clone())
        .address_lookup(lookup)
        .bind()
        .await
        .expect("bind loopback endpoint");
    P2PNode::from_endpoint_with_inbox(endpoint, secret, dir, BTreeSet::new(), inbox).expect("build node")
}

async fn connect_bridge(node: Arc<P2PNode>) -> TcpStream {
    let free = std::net::TcpListener::bind("127.0.0.1:0").expect("free port");
    let addr: SocketAddr = free.local_addr().expect("free port address");
    drop(free);
    tokio::spawn(serve_bridge(node, addr));
    for _ in 0..50 {
        if let Ok(stream) = TcpStream::connect(addr).await {
            return stream;
        }
        tokio::time::sleep(Duration::from_millis(20)).await;
    }
    panic!("bridge did not start");
}

fn dm(peer: &str, content: &str) -> String {
    let msg = serde_json::json!({"msg_type": 1, "content": content, "nick_name": "A"});
    serde_json::json!({"op": "send_dm", "peer_id": peer, "msg": msg}).to_string() + "\n"
}

async fn inbox_batch(bridge: &mut BufReader<TcpStream>) -> Vec<ascnet_p2p::protocol::InboundDelivery> {
    bridge.get_mut().write_all(b"{\"op\":\"read_inbound\",\"after\":0}\n").await.unwrap();
    tokio::time::timeout(Duration::from_secs(5), async {
        let mut line = String::new();
        loop {
            line.clear();
            assert!(bridge.read_line(&mut line).await.unwrap() > 0);
            if let Ok(BridgeEvent::InboundPending { deliveries }) = serde_json::from_str(&line) {
                return deliveries;
            }
        }
    }).await.unwrap()
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn incoming_messages_wait_on_disk_until_the_game_server_acknowledges_them() {
    let dir = std::env::temp_dir().join(format!("ascnet-inbox-{}-{}", std::process::id(), rand::random::<u64>()));
    std::fs::create_dir_all(&dir).unwrap();
    let lookup = MemoryLookup::new();
    let sender = loopback_node(41, lookup.clone()).await;
    let receiver = endpoint_node(42, MemoryLookup::new(), Some(dir.clone()), true).await;
    lookup.add_endpoint_info(receiver.addr());
    let payload = serde_json::from_value(serde_json::json!({"msg_type":1,"content":"while logged out","nick_name":"A"})).unwrap();
    sender.send_dm(receiver.addr(), payload).await.unwrap();
    sender.send_friend_apply(receiver.addr()).await.unwrap();
    drop(receiver);

    let receiver = Arc::new(endpoint_node(42, MemoryLookup::new(), Some(dir.clone()), true).await);
    let mut bridge = BufReader::new(connect_bridge(receiver.clone()).await);
    let first = inbox_batch(&mut bridge).await;
    assert!(matches!(&first[0].payload, BridgeEvent::DirectChat { msg, .. } if msg.content == "while logged out"));
    assert!(matches!(&first[1].payload, BridgeEvent::FriendApply { .. }));
    let ids: Vec<u64> = first.iter().map(|delivery| delivery.id).collect();
    assert_eq!(inbox_batch(&mut bridge).await.iter().map(|d| d.id).collect::<Vec<_>>(), ids);
    let ack = serde_json::json!({"op":"ack_inbound", "ids":ids}).to_string() + "\n";
    bridge.get_mut().write_all(ack.as_bytes()).await.unwrap();
    assert!(inbox_batch(&mut bridge).await.is_empty());

    bridge.get_mut().write_all(b"{\"op\":\"status\"}\n").await.unwrap();
    tokio::time::timeout(Duration::from_secs(5), async {
        let mut line = String::new();
        loop {
            line.clear();
            assert!(bridge.read_line(&mut line).await.unwrap() > 0);
            if matches!(serde_json::from_str::<BridgeEvent>(&line), Ok(BridgeEvent::Status { .. })) {
                break;
            }
        }
    }).await.unwrap();
    lookup.add_endpoint_info(receiver.addr());
    sender.send_friend_apply(receiver.addr()).await.unwrap();
    tokio::time::timeout(Duration::from_secs(5), async {
        let mut line = String::new();
        loop {
            line.clear();
            assert!(bridge.read_line(&mut line).await.unwrap() > 0);
            if matches!(serde_json::from_str::<BridgeEvent>(&line), Ok(BridgeEvent::FriendApply { .. })) {
                break;
            }
        }
    }).await.unwrap();
    assert!(inbox_batch(&mut bridge).await.is_empty());
    drop(bridge);
    drop(receiver);
    std::fs::remove_dir_all(dir).unwrap();
}

/// The game server fires commands without waiting, so what it sends in a burst has to arrive complete and in order.
#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn a_burst_of_commands_arrives_complete_and_in_order() {
    let lookup_a = MemoryLookup::new();
    let lookup_b = MemoryLookup::new();
    let node_a = Arc::new(loopback_node(31, lookup_a.clone()).await);
    let node_b = loopback_node(32, lookup_b.clone()).await;
    lookup_a.add_endpoint_info(node_b.addr());
    lookup_b.add_endpoint_info(node_a.addr());
    node_b.join_channel(1, vec![node_a.id()]).await.expect("b joins");
    node_a.join_channel(1, vec![node_b.id()]).await.expect("a joins");
    tokio::time::sleep(Duration::from_millis(500)).await;

    let mut events = node_b.subscribe_events();
    let mut bridge = connect_bridge(Arc::clone(&node_a)).await;
    let mut burst = String::new();
    for i in 0..60 {
        let msg = serde_json::json!({"msg_type": 1, "content": format!("w{i}"), "nick_name": "A"});
        burst += &(serde_json::json!({"op": "publish_chat", "channel": 1, "msg": msg}).to_string() + "\n");
        burst += &dm(&node_b.id().to_string(), &format!("d{i}"));
    }
    bridge.write_all(burst.as_bytes()).await.expect("send burst");

    let mut world = Vec::new();
    let mut direct = Vec::new();
    let _ = tokio::time::timeout(Duration::from_secs(20), async {
        while world.len() < 60 || direct.len() < 60 {
            match events.recv().await.expect("event") {
                BridgeEvent::WorldChat { msg, .. } => world.push(msg.content),
                BridgeEvent::DirectChat { msg, .. } => direct.push(msg.content),
                _ => {}
            }
        }
    })
    .await;
    assert_eq!(world, (0..60).map(|i| format!("w{i}")).collect::<Vec<_>>());
    assert_eq!(direct, (0..60).map(|i| format!("d{i}")).collect::<Vec<_>>());
}

/// Messages to someone who is offline wait for a connection attempt to time out. Nothing else may wait with them.
#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn an_unreachable_peer_does_not_hold_up_other_commands() {
    let lookup_a = MemoryLookup::new();
    let lookup_b = MemoryLookup::new();
    let node_a = Arc::new(loopback_node(33, lookup_a.clone()).await);
    let node_b = loopback_node(34, lookup_b.clone()).await;
    lookup_a.add_endpoint_info(node_b.addr());
    lookup_b.add_endpoint_info(node_a.addr());
    // An address that swallows packets, so the attempt runs into its timeout instead of failing at once.
    let offline = SecretKey::from_bytes(&[35; 32]).public();
    let silent = std::net::UdpSocket::bind("127.0.0.1:0").expect("silent socket");
    lookup_a.add_endpoint_info(
        iroh::EndpointAddr::new(offline).with_ip_addr(silent.local_addr().expect("silent address")),
    );

    let mut events = node_b.subscribe_events();
    let mut bridge = connect_bridge(Arc::clone(&node_a)).await;
    let mut burst = String::new();
    for i in 0..40 {
        burst += &dm(&offline.to_string(), &format!("lost{i}"));
    }
    burst += &dm(&node_b.id().to_string(), "delivered");
    burst += "{\"op\":\"status\"}\n";
    bridge.write_all(burst.as_bytes()).await.expect("send burst");

    tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let BridgeEvent::DirectChat { msg, .. } = events.recv().await.expect("event") {
                assert_eq!(msg.content, "delivered");
                break;
            }
        }
    })
    .await
    .expect("message to a reachable peer");
    let mut lines = BufReader::new(bridge).lines();
    tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            let line = lines.next_line().await.expect("read").expect("bridge open");
            if line.contains("\"event\":\"status\"") {
                break;
            }
        }
    })
    .await
    .expect("status answer");
}

async fn wait_until(what: &str, mut done: impl FnMut() -> bool) {
    for _ in 0..1_200 {
        if done() {
            return;
        }
        tokio::time::sleep(Duration::from_millis(25)).await;
    }
    panic!("{what}");
}

/// What is sent to someone offline reaches them once they are back, in order, also when this device restarted between.
#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn what_an_offline_peer_missed_arrives_after_restarts_on_both_sides() {
    let dir = std::env::temp_dir().join(format!("ascnet-outbox-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&dir);
    std::fs::create_dir_all(&dir).expect("data dir");
    let offline = SecretKey::from_bytes(&[37; 32]).public();
    let peer = offline.to_string();
    {
        let node = Arc::new(stored_node(36, MemoryLookup::new(), Some(dir.clone())).await);
        let mut bridge = connect_bridge(Arc::clone(&node)).await;
        let burst = dm(&peer, "first")
            + &serde_json::json!({"op": "send_friend_apply", "peer_id": peer}).to_string() + "\n"
            + &serde_json::json!({"op": "send_friend_delete", "peer_id": peer}).to_string() + "\n"
            + &serde_json::json!({"op": "send_friend_apply", "peer_id": peer}).to_string() + "\n"
            + &dm(&peer, "second");
        bridge.write_all(burst.as_bytes()).await.expect("send burst");
        // The two messages and the last word on the friendship.
        wait_until("commands wait", || {
            let waiting = node.outbox().waiting_for(&peer);
            waiting.len() == 3 && serde_json::to_string(&waiting[2].command).unwrap().contains("second")
        })
        .await;
    }

    let lookup_a = MemoryLookup::new();
    let lookup_b = MemoryLookup::new();
    let node_a = Arc::new(stored_node(36, lookup_a.clone(), Some(dir.clone())).await);
    let node_b = loopback_node(37, lookup_b.clone()).await;
    lookup_a.add_endpoint_info(node_b.addr());
    lookup_b.add_endpoint_info(node_a.addr());
    let mut events = node_b.subscribe_events();
    deliver_waiting(&node_a, true).await;
    let mut got = Vec::new();
    tokio::time::timeout(Duration::from_secs(10), async {
        while got.len() < 3 {
            match events.recv().await.expect("event") {
                BridgeEvent::DirectChat { msg, .. } => got.push(msg.content),
                BridgeEvent::FriendApply { .. } => got.push("apply".into()),
                _ => {}
            }
        }
    })
    .await
    .expect("missed commands arrive");
    assert_eq!(got, ["first", "apply", "second"]);
    assert!(node_a.outbox().peers().is_empty());

    // The acceptance comes after another restart and still counts as the answer to the delivered application.
    drop(node_a);
    let lookup_a = MemoryLookup::new();
    let node_a = stored_node(36, lookup_a.clone(), Some(dir.clone())).await;
    let mut events = node_a.subscribe_events();
    node_b.send_friend_accept(node_a.addr()).await.expect("accept is sent");
    tokio::time::timeout(Duration::from_secs(5), async {
        while !matches!(events.recv().await.expect("event"), BridgeEvent::FriendAccepted { .. }) {}
    })
    .await
    .expect("acceptance is heard");
    let _ = std::fs::remove_dir_all(&dir);
}
