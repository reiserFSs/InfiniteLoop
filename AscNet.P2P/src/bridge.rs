use std::collections::{HashMap, VecDeque};
use std::net::SocketAddr;
use std::sync::{Arc, Mutex};

use anyhow::Result;
use iroh::EndpointId;
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::net::{TcpListener, TcpStream};
use tokio::sync::{mpsc, Semaphore};
use tracing::{info, warn};

use crate::base64_util;
use crate::node::{P2PNode, RetryableDirectError};
use crate::outbox::Outbox;
use crate::protocol::{
    BridgeCommand, BridgeEvent, MAX_BRIDGE_LINE_BYTES, MAX_FIGHT_FRAME_PAYLOAD_BYTES,
    MAX_WIRE_BYTES,
};

/// Peers talked to at once. An offline one keeps its place until the connection attempt times out.
const MAX_CONCURRENT_PEERS: usize = 32;
const MAX_QUEUED_PER_PEER: usize = 64;
const MAX_QUEUED_IN_ORDER: usize = 1_024;
const MAX_QUEUED_FIGHT_COMMANDS: usize = 2_048;
/// Beyond this many waiting commands a movement update is dropped: the next one replaces it anyway.
const MAX_QUEUED_BEFORE_DROPPING_MOVEMENT: usize = 256;

/// Reads a single `\n`-terminated line up to `max_bytes`. If a line exceeds `max_bytes`, drains the
/// remainder up to `\n` without allocating unbounded memory and returns `Ok(Some(Err(len)))`.
async fn read_bounded_line<R: tokio::io::AsyncBufRead + Unpin>(
    reader: &mut R,
    max_bytes: usize,
) -> std::io::Result<Option<std::result::Result<String, usize>>> {
    let mut buf = Vec::new();
    let mut overflow_len: Option<usize> = None;
    loop {
        let available = reader.fill_buf().await?;
        if available.is_empty() {
            if buf.is_empty() && overflow_len.is_none() {
                return Ok(None);
            }
            break;
        }
        let newline_pos = available.iter().position(|&b| b == b'\n');
        let take = newline_pos.map_or(available.len(), |pos| pos + 1);
        if let Some(total) = overflow_len.as_mut() {
            *total = total.saturating_add(take);
        } else if buf.len().saturating_add(take) > max_bytes {
            let total = buf.len().saturating_add(take);
            buf.clear();
            buf.shrink_to_fit();
            overflow_len = Some(total);
        } else {
            buf.extend_from_slice(&available[..take]);
        }
        reader.consume(take);
        if newline_pos.is_some() {
            break;
        }
    }
    if let Some(total) = overflow_len {
        return Ok(Some(Err(total)));
    }
    while matches!(buf.last(), Some(b'\n' | b'\r')) {
        buf.pop();
    }
    String::from_utf8(buf)
        .map(|s| Some(Ok(s)))
        .map_err(|err| std::io::Error::new(std::io::ErrorKind::InvalidData, err))
}

fn is_fight_command(cmd: &BridgeCommand) -> bool {
    matches!(
        cmd,
        BridgeCommand::JoinRelinkFight { .. }
            | BridgeCommand::LeaveRelinkFight { .. }
            | BridgeCommand::SendRelinkFightFrame { .. }
    )
}

/// The peer a command opens a connection to, or `None` for one that is done locally or over gossip.
fn target_peer(cmd: &BridgeCommand) -> Option<&str> {
    match cmd {
        BridgeCommand::SendDm { peer_id, .. }
        | BridgeCommand::AddPeer { peer_id }
        | BridgeCommand::RemovePeer { peer_id }
        | BridgeCommand::GetProfile { peer_id }
        | BridgeCommand::SendFriendApply { peer_id }
        | BridgeCommand::SendFriendAccept { peer_id }
        | BridgeCommand::SendFriendRefuse { peer_id }
        | BridgeCommand::SendFriendDelete { peer_id }
        | BridgeCommand::SendMentorApply { peer_id, .. }
        | BridgeCommand::SendMentorAccept { peer_id, .. }
        | BridgeCommand::SendMentorRefuse { peer_id }
        | BridgeCommand::SendMentorDismiss { peer_id }
        | BridgeCommand::SendMentorChat { peer_id, .. }
        | BridgeCommand::SendGuildApply { peer_id, .. }
        | BridgeCommand::SendGuildApplyAck { peer_id, .. }
        | BridgeCommand::SendGuildLeave { peer_id, .. }
        | BridgeCommand::SendGuildKick { peer_id, .. }
        | BridgeCommand::SendGuildInvite { peer_id, .. }
        | BridgeCommand::SendGuildInviteAck { peer_id, .. }
        | BridgeCommand::SendRelinkRoomJoin { peer_id, .. }
        | BridgeCommand::SendRelinkRoomJoinAck { peer_id, .. }
        | BridgeCommand::SendRelinkRoomLeave { peer_id, .. }
        | BridgeCommand::SendRelinkRoomKick { peer_id, .. }
        | BridgeCommand::SendRelinkRoomInvite { peer_id, .. }
        | BridgeCommand::SendRelinkRoomAction { peer_id, .. }
        | BridgeCommand::SendRelinkRoomState { peer_id, .. }
        | BridgeCommand::SendRelinkFightStart { peer_id, .. } => Some(peer_id),
        _ => None,
    }
}

fn is_movement(cmd: &BridgeCommand) -> bool {
    matches!(
        cmd,
        BridgeCommand::PublishDormSync { .. } | BridgeCommand::PublishBigWorldSync { .. }
    )
}

/// Runs the commands for one peer in the order they came, and different peers side by side, so that one that is
/// offline holds up nobody else.
struct PeerLanes {
    node: Arc<P2PNode>,
    replies: mpsc::Sender<BridgeEvent>,
    waiting: Mutex<HashMap<String, VecDeque<BridgeCommand>>>,
    slots: Semaphore,
}

impl PeerLanes {
    fn submit(self: &Arc<Self>, peer: String, cmd: BridgeCommand) -> bool {
        let mut waiting = self.waiting.lock().unwrap();
        if let Some(queue) = waiting.get_mut(&peer) {
            if queue.len() >= MAX_QUEUED_PER_PEER {
                return false;
            }
            queue.push_back(cmd);
            return true;
        }
        waiting.insert(peer.clone(), VecDeque::from([cmd]));
        drop(waiting);
        let lanes = Arc::clone(self);
        tokio::spawn(async move {
            while let Some(cmd) = lanes.next(&peer) {
                let Ok(_slot) = lanes.slots.acquire().await else {
                    break;
                };
                if let Some(reply) = deliver(&lanes.node, &peer, Some(cmd)).await {
                    let reply = match reply {
                        BridgeEvent::RetryableSend { message } => BridgeEvent::Error { message },
                        other => other,
                    };
                    let _ = lanes.replies.send(reply).await;
                }
            }
        });
        true
    }

    /// The next command for this peer. Its lane is removed once none is left.
    fn next(&self, peer: &str) -> Option<BridgeCommand> {
        let mut waiting = self.waiting.lock().unwrap();
        let cmd = waiting.get_mut(peer).and_then(VecDeque::pop_front);
        if cmd.is_none() {
            waiting.remove(peer);
        }
        cmd
    }
}

/// Runs a command for one peer after what still waits for them.
async fn deliver(node: &P2PNode, peer: &str, cmd: Option<BridgeCommand>) -> Option<BridgeEvent> {
    if peer.parse::<EndpointId>().is_err() {
        return dispatch_command(node, cmd?).await;
    }
    let lock = node.outbox().peer_lock(peer);
    let _in_order = lock.lock().await;
    let cmd = match cmd {
        Some(cmd) if !Outbox::accepts(&cmd) => return dispatch_command(node, cmd).await,
        Some(cmd) if node.outbox().waiting_for(peer).is_empty() => {
            let reply = dispatch_command(node, cmd.clone()).await;
            if matches!(reply, Some(BridgeEvent::RetryableSend { .. })) {
                node.outbox().put(peer, cmd);
            }
            return reply;
        }
        cmd => cmd,
    };
    if let Some(cmd) = cmd {
        node.outbox().put(peer, cmd);
    }
    drain_waiting(node.outbox(), peer, |cmd| dispatch_command(node, cmd)).await
}

async fn drain_waiting<F>(
    outbox: &Outbox,
    peer: &str,
    mut send: impl FnMut(BridgeCommand) -> F,
) -> Option<BridgeEvent>
where
    F: std::future::Future<Output = Option<BridgeEvent>>,
{
    let mut rejected = None;
    for waiting in outbox.waiting_for(peer) {
        match send(waiting.command).await {
            Some(error @ BridgeEvent::RetryableSend { .. }) => return Some(error),
            Some(error @ BridgeEvent::Error { .. }) => {
                if let BridgeEvent::Error { message } = &error {
                    warn!("discarding rejected outbound P2P delivery {}: {message}", waiting.id);
                }
                rejected = Some(error);
            }
            _ => {}
        }
        outbox.remove(peer, waiting.id);
    }
    rejected
}

fn send_failure(error: anyhow::Error, operation: &str, peer: &str) -> BridgeEvent {
    let message = format!("{operation} to '{peer}' failed: {error:#}");
    if error.is::<RetryableDirectError>() {
        BridgeEvent::RetryableSend { message }
    } else {
        BridgeEvent::Error { message }
    }
}

const RELINK_SEND_RETRY_DELAY: std::time::Duration = std::time::Duration::from_millis(250);

async fn retry_once_on_retryable<F, Fut>(mut f: F) -> Result<()>
where
    F: FnMut() -> Fut,
    Fut: std::future::Future<Output = Result<()>>,
{
    match f().await {
        Ok(()) => Ok(()),
        Err(err) if err.is::<RetryableDirectError>() => {
            tokio::time::sleep(RELINK_SEND_RETRY_DELAY).await;
            f().await
        }
        Err(err) => Err(err),
    }
}

fn send_relink_failure(
    node: &P2PNode,
    error: anyhow::Error,
    operation: &str,
    room_id: &str,
    peer_id: EndpointId,
    peer_str: &str,
) -> BridgeEvent {
    if error.is::<RetryableDirectError>() {
        node.emit_relink_room_peer_disconnected(room_id.to_string(), peer_id, "send_failed");
    }
    send_failure(error, operation, peer_str)
}

/// Sends what waits for peers that are online, or for all of them.
pub async fn deliver_waiting(node: &Arc<P2PNode>, also_offline: bool) {
    node.outbox().expire();
    let slots = Arc::new(Semaphore::new(MAX_CONCURRENT_PEERS));
    let mut sending = tokio::task::JoinSet::new();
    for peer in node.outbox().peers() {
        let online = match peer.parse::<EndpointId>() {
            Ok(id) => node.is_online(&id).await,
            Err(_) => false,
        };
        if !online && !also_offline {
            continue;
        }
        let node = Arc::clone(node);
        let slots = Arc::clone(&slots);
        sending.spawn(async move {
            let _slot = slots.acquire_owned().await;
            deliver(&node, &peer, None).await;
        });
    }
    while sending.join_next().await.is_some() {}
}

/// Runs the local loopback NDJSON TCP bridge for `AscNet.GameServer`.
pub async fn serve_bridge(node: Arc<P2PNode>, bind_addr: SocketAddr) -> Result<()> {
    let listener = TcpListener::bind(bind_addr).await?;
    info!(
        "AscNet.P2P bridge listening on {} (node_id={}, uid={})",
        listener.local_addr()?,
        node.id(),
        node.synthetic_uid()
    );
    loop {
        let (stream, peer_addr) = listener.accept().await?;
        let node = Arc::clone(&node);
        tokio::spawn(async move {
            if let Err(err) = handle_client(node, stream).await {
                warn!("bridge client {peer_addr} disconnected: {err:#}");
            }
        });
    }
}

async fn write_event(writer: &mut tokio::net::tcp::OwnedWriteHalf, event: &BridgeEvent) -> Result<()> {
    let mut line = serde_json::to_string(event)?;
    line.push('\n');
    writer.write_all(line.as_bytes()).await?;
    writer.flush().await?;
    Ok(())
}

async fn handle_client(node: Arc<P2PNode>, stream: TcpStream) -> Result<()> {
    let (read_half, mut write_half) = stream.into_split();
    let mut reader = BufReader::with_capacity(64 * 1024, read_half);
    let mut events = node.subscribe_events();
    let mut legacy = None;
    let (reply_tx, mut reply_rx) = mpsc::channel::<BridgeEvent>(512);
    let peer_lanes = Arc::new(PeerLanes {
        node: Arc::clone(&node),
        replies: reply_tx.clone(),
        waiting: Mutex::new(HashMap::new()),
        slots: Semaphore::new(MAX_CONCURRENT_PEERS),
    });
    // Everything else runs one after another: a join has to come before what is published there, a leave after it.
    let (ordered_tx, mut ordered_rx) = mpsc::channel::<BridgeCommand>(MAX_QUEUED_IN_ORDER);
    let ordered_node = Arc::clone(&node);
    let ordered_replies = reply_tx.clone();
    tokio::spawn(async move {
        while let Some(cmd) = ordered_rx.recv().await {
            if let Some(reply) = dispatch_command(&ordered_node, cmd).await {
                let _ = ordered_replies.send(reply).await;
            }
        }
    });
    // Dedicated FIFO lane for real-time Relink fight commands so combat frames never wait on chat/gossip.
    let (fight_tx, mut fight_rx) = mpsc::channel::<BridgeCommand>(MAX_QUEUED_FIGHT_COMMANDS);
    let fight_node = Arc::clone(&node);
    let fight_replies = reply_tx.clone();
    tokio::spawn(async move {
        while let Some(cmd) = fight_rx.recv().await {
            if let Some(reply) = dispatch_command(&fight_node, cmd).await {
                let _ = fight_replies.send(reply).await;
            }
        }
    });
    let showcase_slots = Arc::new(Semaphore::new(8));

    write_event(
        &mut write_half,
        &BridgeEvent::Ready {
            node_id: node.id().to_string(),
            synthetic_uid: node.synthetic_uid(),
            inbound_queue: node.has_inbound_queue(),
        },
    )
    .await?;
    for (channel, messages) in node.channel_history_snapshot(None).await {
        write_event(
            &mut write_half,
            &BridgeEvent::WorldChatHistory { channel, messages },
        )
        .await?;
    }
    for (from_peer, from_uid, entry) in node.leaderboard_scores_snapshot().await {
        write_event(
            &mut write_half,
            &BridgeEvent::ScoreUpdate {
                from_peer,
                from_uid,
                entry,
                historical: true,
            },
        )
        .await?;
    }

    loop {
        tokio::select! {
            maybe_line = read_bounded_line(&mut reader, MAX_BRIDGE_LINE_BYTES) => {
                let Some(line_result) = maybe_line? else {
                    break;
                };
                let line = match line_result {
                    Ok(line) => line,
                    Err(_) => {
                        write_event(
                            &mut write_half,
                            &BridgeEvent::Error {
                                message: format!("command line exceeds {MAX_BRIDGE_LINE_BYTES} bytes"),
                            },
                        )
                        .await?;
                        continue;
                    }
                };
                if line.trim().is_empty() {
                    continue;
                }
                match serde_json::from_str::<BridgeCommand>(&line) {
                    Ok(cmd) if line.len() > MAX_WIRE_BYTES && !matches!(cmd, BridgeCommand::SendRelinkFightFrame { .. }) => {
                        write_event(
                            &mut write_half,
                            &BridgeEvent::Error {
                                message: format!("command line exceeds {MAX_WIRE_BYTES} bytes"),
                            },
                        )
                        .await?;
                        continue;
                    }
                    Ok(cmd @ BridgeCommand::Status { inbound_queue }) => {
                        if inbound_queue {
                            legacy = None;
                        } else if legacy.is_none() {
                            legacy = Some(node.legacy_bridge());
                        }
                        let _ = ordered_tx.try_send(cmd);
                    }
                    Ok(cmd @ (BridgeCommand::ReadInbound { .. } | BridgeCommand::AckInbound { .. })) => {
                        legacy = None;
                        if let Some(reply) = dispatch_command(&node, cmd).await {
                            write_event(&mut write_half, &reply).await?;
                        }
                    }
                    Ok(BridgeCommand::ReplyProfileShowcase {
                        request_id,
                        code,
                        payload_json,
                    }) => {
                        node.reply_profile_showcase(request_id, code, payload_json).await;
                        continue;
                    }
                    Ok(cmd @ BridgeCommand::GetProfileShowcase { .. }) => {
                        let Ok(permit) = Arc::clone(&showcase_slots).try_acquire_owned() else {
                            if let BridgeCommand::GetProfileShowcase {
                                request_id,
                                peer_id,
                                section,
                                character_id,
                            } = cmd
                            {
                                let _ = reply_tx.try_send(BridgeEvent::ProfileShowcaseResponse {
                                    request_id,
                                    from_peer: peer_id,
                                    from_uid: 0,
                                    section,
                                    character_id,
                                    code: -1,
                                    payload_json: String::new(),
                                });
                            }
                            continue;
                        };
                        let node_ref = Arc::clone(&node);
                        let tx = reply_tx.clone();
                        tokio::spawn(async move {
                            let _permit = permit;
                            if let Some(reply) = dispatch_command(&node_ref, cmd).await {
                                let _ = tx.send(reply).await;
                            }
                        });
                    }
                    Ok(cmd) if is_fight_command(&cmd) => {
                        if fight_tx.try_send(cmd).is_err() {
                            let _ = reply_tx.try_send(BridgeEvent::Error {
                                message: "too many waiting fight commands".into(),
                            });
                        }
                    }
                    Ok(cmd) => {
                        let accepted = if let Some(peer) = target_peer(&cmd).map(str::to_owned) {
                            if let BridgeCommand::SendGuildLeave { guild_key, .. } = &cmd {
                                // The members hear it over the guild's topic, which the next command leaves.
                                let _ = ordered_tx.try_send(BridgeCommand::AnnounceGuildLeave {
                                    guild_key: guild_key.clone(),
                                });
                            }
                            peer_lanes.submit(peer, cmd)
                        } else {
                            let waiting = ordered_tx.max_capacity() - ordered_tx.capacity();
                            if is_movement(&cmd) && waiting >= MAX_QUEUED_BEFORE_DROPPING_MOVEMENT {
                                continue;
                            }
                            ordered_tx.try_send(cmd).is_ok()
                        };
                        if !accepted {
                            let _ = reply_tx.try_send(BridgeEvent::Error {
                                message: "too many waiting P2P commands".into(),
                            });
                        }
                    }
                    Err(err) => {
                        write_event(
                            &mut write_half,
                            &BridgeEvent::Error {
                                message: format!("invalid command JSON: {err}"),
                            },
                        )
                        .await?;
                    }
                }
            }
            Some(reply) = reply_rx.recv() => {
                write_event(&mut write_half, &reply).await?;
            }
            event = events.recv() => {
                match event {
                    Ok(ev) => write_event(&mut write_half, &ev).await?,
                    Err(tokio::sync::broadcast::error::RecvError::Lagged(n)) => {
                        warn!("bridge client lagged by {n} events");
                    }
                    Err(tokio::sync::broadcast::error::RecvError::Closed) => break,
                }
            }
        }
    }
    Ok(())
}

async fn dispatch_command(node: &P2PNode, cmd: BridgeCommand) -> Option<BridgeEvent> {
    match cmd {
        BridgeCommand::Hello { profile } => {
            node.update_profile(profile).await;
            let _ = node.join_leaderboards(Vec::new()).await;
            Some(BridgeEvent::Ready {
                node_id: node.id().to_string(),
                synthetic_uid: node.synthetic_uid(),
                inbound_queue: node.has_inbound_queue(),
            })
        }
        BridgeCommand::UpdateProfile { profile } => {
            node.update_profile(profile).await;
            let _ = node.join_leaderboards(Vec::new()).await;
            None
        }
        BridgeCommand::JoinChannel {
            channel,
            bootstrap_peers,
        } => {
            let parsed: Vec<EndpointId> = bootstrap_peers
                .iter()
                .filter_map(|s| s.parse::<EndpointId>().ok())
                .collect();
            match node.join_channel(channel, parsed).await {
                Ok(()) => None,
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("join_channel {channel} failed: {err:#}"),
                }),
            }
        }
        BridgeCommand::LeaveChannel { channel } => {
            node.leave_channel(channel).await;
            None
        }
        BridgeCommand::PublishChat { channel, msg } => {
            match node.publish_chat(channel, msg).await {
                Ok(()) => None,
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("publish_chat {channel} failed: {err:#}"),
                }),
            }
        }
        BridgeCommand::SendDm { peer_id, msg } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node.send_dm(id, msg).await {
                Ok(()) => None,
                Err(err) => Some(send_failure(err, "send_dm", &peer_id)),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::AddPeer { peer_id } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node.add_peer(id).await {
                Ok(_) => Some(node.status().await),
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("add_peer '{peer_id}' failed: {err:#}"),
                }),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::RemovePeer { peer_id } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node.remove_peer(id).await {
                Ok(()) => Some(node.status().await),
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("remove_peer '{peer_id}' failed: {err:#}"),
                }),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::GetProfile { peer_id } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node.fetch_profile(id).await {
                Ok(_) => None, // fetch_profile already broadcasts PeerProfile event
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("get_profile '{peer_id}' failed: {err:#}"),
                }),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::SendFriendApply { peer_id } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node.send_friend_apply(id).await {
                Ok(()) => None,
                Err(err) => Some(send_failure(err, "send_friend_apply", &peer_id)),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::SendFriendAccept { peer_id } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node.send_friend_accept(id).await {
                Ok(()) => None,
                Err(err) => Some(send_failure(err, "send_friend_accept", &peer_id)),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::SendFriendRefuse { peer_id } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node.send_friend_refuse(id).await {
                Ok(()) => None,
                Err(err) => Some(send_failure(err, "send_friend_refuse", &peer_id)),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::SendFriendDelete { peer_id } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node.send_friend_delete(id).await {
                Ok(()) => None,
                Err(err) => Some(send_failure(err, "send_friend_delete", &peer_id)),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::PublishScore { entry } => match node.publish_score(entry).await {
            Ok(()) => None,
            Err(err) => Some(BridgeEvent::Error {
                message: format!("publish_score failed: {err:#}"),
            }),
        },
        BridgeCommand::QueryLeaderboard {
            board,
            bracket,
            sub_key,
            include_self,
        } => {
            let entries = node
                .query_leaderboard(board.as_deref(), bracket, sub_key, include_self)
                .await;
            Some(BridgeEvent::LeaderboardSnapshot { entries })
        }
        BridgeCommand::SendMentorApply {
            peer_id,
            is_teacher_applying,
        } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node.send_mentor_apply(id, is_teacher_applying).await {
                Ok(()) => None,
                Err(err) => Some(send_failure(err, "send_mentor_apply", &peer_id)),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::SendMentorAccept {
            peer_id,
            is_teacher_accepting,
        } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node.send_mentor_accept(id, is_teacher_accepting).await {
                Ok(()) => None,
                Err(err) => Some(send_failure(err, "send_mentor_accept", &peer_id)),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::SendMentorRefuse { peer_id } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node.send_mentor_refuse(id).await {
                Ok(()) => None,
                Err(err) => Some(send_failure(err, "send_mentor_refuse", &peer_id)),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::SendMentorDismiss { peer_id } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node.send_mentor_dismiss(id).await {
                Ok(()) => None,
                Err(err) => Some(send_failure(err, "send_mentor_dismiss", &peer_id)),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::SendMentorChat { peer_id, msg } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node.send_mentor_chat(id, msg).await {
                Ok(()) => None,
                Err(err) => Some(send_failure(err, "send_mentor_chat", &peer_id)),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::JoinDorm {
            guild_key,
            theme_id,
            channel_id,
            bootstrap_peers,
        } => {
            let parsed: Vec<EndpointId> = bootstrap_peers
                .iter()
                .filter_map(|s| s.parse::<EndpointId>().ok())
                .collect();
            match node.join_dorm(guild_key, theme_id, channel_id, parsed).await {
                Ok(()) => None,
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("join_dorm ({theme_id}, {channel_id}) failed: {err:#}"),
                }),
            }
        }
        BridgeCommand::LeaveDorm {
            guild_key,
            theme_id,
            channel_id,
        } => {
            node.leave_dorm(guild_key, theme_id, channel_id).await;
            None
        }
        BridgeCommand::PublishDormSync { state } => match node.publish_dorm_sync(state).await {
            Ok(()) => None,
            Err(err) => Some(BridgeEvent::Error {
                message: format!("publish_dorm_sync failed: {err:#}"),
            }),
        },
        BridgeCommand::PublishDormAction {
            guild_key,
            theme_id,
            channel_id,
            action_id,
        } => match node
            .publish_dorm_action(guild_key, theme_id, channel_id, action_id)
            .await
        {
            Ok(()) => None,
            Err(err) => Some(BridgeEvent::Error {
                message: format!("publish_dorm_action failed: {err:#}"),
            }),
        },
        BridgeCommand::PublishDormNote {
            guild_key,
            theme_id,
            channel_id,
            note,
        } => match node
            .publish_dorm_note(guild_key, theme_id, channel_id, note)
            .await
        {
            Ok(()) => None,
            Err(err) => Some(BridgeEvent::Error {
                message: format!("publish_dorm_note failed: {err:#}"),
            }),
        },
        BridgeCommand::PublishDormExit {
            guild_key,
            theme_id,
            channel_id,
        } => match node.publish_dorm_exit(guild_key, theme_id, channel_id).await {
            Ok(()) => None,
            Err(err) => Some(BridgeEvent::Error {
                message: format!("publish_dorm_exit failed: {err:#}"),
            }),
        },
        BridgeCommand::JoinBigWorld {
            level_id,
            bootstrap_peers,
        } => {
            let parsed: Vec<EndpointId> = bootstrap_peers
                .iter()
                .filter_map(|s| s.parse::<EndpointId>().ok())
                .collect();
            match node.join_bigworld(level_id, parsed).await {
                Ok(()) => None,
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("join_bigworld ({level_id}) failed: {err:#}"),
                }),
            }
        }
        BridgeCommand::LeaveBigWorld { level_id } => {
            node.leave_bigworld(level_id).await;
            None
        }
        BridgeCommand::PublishBigWorldSync { state } => match node.publish_bigworld_sync(state).await {
            Ok(()) => None,
            Err(err) => Some(BridgeEvent::Error {
                message: format!("publish_bigworld_sync failed: {err:#}"),
            }),
        },
        BridgeCommand::PublishBigWorldExit { level_id } => match node.publish_bigworld_exit(level_id).await {
            Ok(()) => None,
            Err(err) => Some(BridgeEvent::Error {
                message: format!("publish_bigworld_exit failed: {err:#}"),
            }),
        },
        BridgeCommand::PublishBigWorldChat { level_id, msg } => {
            match node.publish_bigworld_chat(level_id, msg).await {
                Ok(()) => None,
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("publish_bigworld_chat failed: {err:#}"),
                }),
            }
        }
        BridgeCommand::PublishBigWorldBehavior { level_id, behavior } => {
            match node.publish_bigworld_behavior(level_id, behavior).await {
                Ok(()) => None,
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("publish_bigworld_behavior failed: {err:#}"),
                }),
            }
        }
        BridgeCommand::PublishGuildAnnounce { summary } => {
            match node.publish_guild_announce(summary).await {
                Ok(()) => None,
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("publish_guild_announce failed: {err:#}"),
                }),
            }
        }
        BridgeCommand::JoinGuild {
            guild_key,
            bootstrap_peers,
        } => {
            let parsed: Vec<EndpointId> = bootstrap_peers
                .iter()
                .filter_map(|s| s.parse::<EndpointId>().ok())
                .collect();
            match node.join_guild(guild_key, parsed).await {
                Ok(()) => None,
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("join_guild failed: {err:#}"),
                }),
            }
        }
        BridgeCommand::LeaveGuild { guild_key } => {
            node.leave_guild(guild_key).await;
            None
        }
        BridgeCommand::AnnounceGuildLeave { guild_key } => {
            node.announce_guild_leave(guild_key).await;
            None
        }
        BridgeCommand::PublishGuildState { snapshot } => {
            match node.publish_guild_state(snapshot).await {
                Ok(()) => None,
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("publish_guild_state failed: {err:#}"),
                }),
            }
        }
        BridgeCommand::PublishGuildDisband { guild_key } => {
            match node.publish_guild_disband(guild_key).await {
                Ok(()) => None,
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("publish_guild_disband failed: {err:#}"),
                }),
            }
        }
        BridgeCommand::PublishGuildChat {
            guild_key,
            msg,
            guild_rank_level,
        } => match node.publish_guild_chat(guild_key, msg, guild_rank_level).await {
            Ok(()) => None,
            Err(err) => Some(BridgeEvent::Error {
                message: format!("publish_guild_chat failed: {err:#}"),
            }),
        },
        BridgeCommand::PublishGuildMemberStats { guild_key, stats } => {
            match node.publish_guild_member_stats(guild_key, stats).await {
                Ok(()) => None,
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("publish_guild_member_stats failed: {err:#}"),
                }),
            }
        }
        BridgeCommand::SendGuildApply { peer_id, guild_key } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node.send_guild_apply(id, guild_key).await {
                Ok(()) => None,
                Err(err) => Some(send_failure(err, "send_guild_apply", &peer_id)),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::SendGuildApplyAck {
            peer_id,
            guild_key,
            approved,
            snapshot,
        } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node
                .send_guild_apply_ack(id, guild_key, approved, snapshot)
                .await
            {
                Ok(()) => None,
                Err(err) => Some(send_failure(err, "send_guild_apply_ack", &peer_id)),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::SendGuildLeave { peer_id, guild_key } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node.send_guild_leave(id, guild_key).await {
                Ok(()) => None,
                Err(err) => Some(send_failure(err, "send_guild_leave", &peer_id)),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::SendGuildKick { peer_id, guild_key } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node.send_guild_kick(id, guild_key).await {
                Ok(()) => None,
                Err(err) => Some(send_failure(err, "send_guild_kick", &peer_id)),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::SendGuildInvite {
            peer_id,
            summary,
            inviter,
        } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node.send_guild_invite(id, summary, inviter).await {
                Ok(()) => None,
                Err(err) => Some(send_failure(err, "send_guild_invite", &peer_id)),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::SendGuildInviteAck {
            peer_id,
            guild_key,
            accepted,
            profile,
        } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node
                .send_guild_invite_ack(id, guild_key, accepted, profile)
                .await
            {
                Ok(()) => None,
                Err(err) => Some(send_failure(err, "send_guild_invite_ack", &peer_id)),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::GetProfileShowcase {
            request_id,
            peer_id,
            section,
            character_id,
        } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node
                .fetch_profile_showcase(id, request_id.clone(), section.clone(), character_id)
                .await
            {
                Ok(ev) => Some(ev),
                Err(_) => Some(BridgeEvent::ProfileShowcaseResponse {
                    request_id,
                    from_peer: peer_id,
                    from_uid: crate::protocol::synthetic_uid(&id),
                    section,
                    character_id,
                    code: -1,
                    payload_json: String::new(),
                }),
            },
            Err(_) => Some(BridgeEvent::ProfileShowcaseResponse {
                request_id,
                from_peer: peer_id,
                from_uid: 0,
                section,
                character_id,
                code: 20037001,
                payload_json: String::new(),
            }),
        },
        BridgeCommand::ReplyProfileShowcase {
            request_id,
            code,
            payload_json,
        } => {
            node.reply_profile_showcase(request_id, code, payload_json).await;
            None
        }
        BridgeCommand::JoinRelinkRecruit { bootstrap_peers } => {
            let parsed: Vec<EndpointId> = bootstrap_peers
                .iter()
                .filter_map(|s| s.parse::<EndpointId>().ok())
                .collect();
            match node.join_relink_recruit(parsed).await {
                Ok(()) => None,
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("join_relink_recruit failed: {err:#}"),
                }),
            }
        }
        BridgeCommand::LeaveRelinkRecruit => {
            node.leave_relink_recruit().await;
            None
        }
        BridgeCommand::PublishRelinkRecruit { listing } => {
            match node.publish_relink_recruit(listing).await {
                Ok(()) => None,
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("publish_relink_recruit failed: {err:#}"),
                }),
            }
        }
        BridgeCommand::SendRelinkRoomJoin {
            peer_id,
            room_id,
            payload_json,
        } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match retry_once_on_retryable(|| {
                node.send_relink_room_join(id, room_id.clone(), payload_json.clone())
            })
            .await
            {
                Ok(()) => None,
                Err(err) => Some(send_relink_failure(
                    node,
                    err,
                    "send_relink_room_join",
                    &room_id,
                    id,
                    &peer_id,
                )),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::SendRelinkRoomJoinAck {
            peer_id,
            room_id,
            accepted,
            code,
            payload_json,
        } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match retry_once_on_retryable(|| {
                node.send_relink_room_join_ack(
                    id,
                    room_id.clone(),
                    accepted,
                    code,
                    payload_json.clone(),
                )
            })
            .await
            {
                Ok(()) => None,
                Err(err) if accepted => Some(send_relink_failure(
                    node,
                    err,
                    "send_relink_room_join_ack",
                    &room_id,
                    id,
                    &peer_id,
                )),
                Err(err) => Some(send_failure(err, "send_relink_room_join_ack", &peer_id)),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::SendRelinkRoomLeave {
            peer_id,
            room_id,
            reason,
        } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node
                .send_relink_room_leave(id, room_id, reason)
                .await
            {
                Ok(()) => None,
                Err(err) => Some(send_failure(err, "send_relink_room_leave", &peer_id)),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::SendRelinkRoomKick {
            peer_id,
            room_id,
            reason,
        } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node
                .send_relink_room_kick(id, room_id, reason)
                .await
            {
                Ok(()) => None,
                Err(err) => Some(send_failure(err, "send_relink_room_kick", &peer_id)),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::SendRelinkRoomInvite {
            peer_id,
            room_id,
            world_id,
            sub_mode,
            payload_json,
        } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node
                .send_relink_room_invite(id, room_id, world_id, sub_mode, payload_json)
                .await
            {
                Ok(()) => None,
                Err(err) => Some(send_failure(err, "send_relink_room_invite", &peer_id)),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::SendRelinkRoomAction {
            peer_id,
            room_id,
            action,
            payload_json,
        } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match retry_once_on_retryable(|| {
                node.send_relink_room_action(
                    id,
                    room_id.clone(),
                    action.clone(),
                    payload_json.clone(),
                )
            })
            .await
            {
                Ok(()) => None,
                // Do not unilaterally dissolve an active room on a transient send error;
                // watch_relink_room owns liveness detection so Guest/Host never desync asymmetrically.
                Err(err) => Some(send_failure(err, "send_relink_room_action", &peer_id)),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::SendRelinkRoomState {
            peer_id,
            room_id,
            seq,
            is_delta,
            payload_json,
        } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match retry_once_on_retryable(|| {
                node.send_relink_room_state(
                    id,
                    room_id.clone(),
                    seq,
                    is_delta,
                    payload_json.clone(),
                )
            })
            .await
            {
                Ok(()) => None,
                Err(err) => Some(send_failure(err, "send_relink_room_state", &peer_id)),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::SendRelinkFightStart {
            peer_id,
            room_id,
            fight_id,
            payload_json,
        } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match retry_once_on_retryable(|| {
                node.send_relink_fight_start(
                    id,
                    room_id.clone(),
                    fight_id.clone(),
                    payload_json.clone(),
                )
            })
            .await
            {
                Ok(()) => None,
                Err(err) => Some(send_relink_failure(
                    node,
                    err,
                    "send_relink_fight_start",
                    &room_id,
                    id,
                    &peer_id,
                )),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::WatchRelinkRoom { room_id, peers } => {
            let parsed: Vec<EndpointId> = peers
                .iter()
                .filter_map(|s| s.parse::<EndpointId>().ok())
                .collect();
            match node.watch_relink_room(room_id, parsed).await {
                Ok(()) => None,
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("watch_relink_room failed: {err:#}"),
                }),
            }
        }
        BridgeCommand::UnwatchRelinkRoom { room_id } => {
            node.unwatch_relink_room(&room_id).await;
            None
        }
        BridgeCommand::JoinRelinkFight {
            fight_id,
            local_ctrl_id,
            peers,
        } => match node.join_relink_fight(fight_id, local_ctrl_id, peers).await {
            Ok(()) => None,
            Err(err) => Some(BridgeEvent::Error {
                message: format!("join_relink_fight failed: {err:#}"),
            }),
        },
        BridgeCommand::LeaveRelinkFight { fight_id } => {
            node.leave_relink_fight(&fight_id).await;
            None
        }
        BridgeCommand::SendRelinkFightFrame {
            fight_id,
            from_ctrl_id,
            to_ctrl_id,
            packet_name,
            payload_b64,
        } => match base64_util::decode(&payload_b64, MAX_FIGHT_FRAME_PAYLOAD_BYTES) {
            Ok(payload) => match node
                .send_relink_fight_frame(&fight_id, from_ctrl_id, to_ctrl_id, packet_name, payload)
                .await
            {
                Ok(()) => None,
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("send_relink_fight_frame failed: {err:#}"),
                }),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid fight frame payload_b64: {err:#}"),
            }),
        },
        BridgeCommand::ReadInbound { after } => Some(node.read_inbound(after)),
        BridgeCommand::AckInbound { ids } => {
            node.ack_inbound(&ids);
            None
        }
        BridgeCommand::Status { .. } => Some(node.status().await),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::protocol::ChatPayload;

    #[tokio::test]
    async fn a_failed_send_waits_for_recovery_without_losing_its_place() {
        let outbox = Outbox::load(None);
        let peer = "receiver";
        for content in ["first", "second"] {
            outbox.put(
                peer,
                BridgeCommand::SendDm {
                    peer_id: peer.to_owned(),
                    msg: ChatPayload { content: content.into(), ..Default::default() },
                },
            );
        }

        for _ in 0..6 {
            let result = drain_waiting(&outbox, peer, |cmd| {
                let BridgeCommand::SendDm { msg, .. } = cmd else {
                    panic!("expected a direct message");
                };
                assert_eq!(msg.content, "first");
                std::future::ready(Some(BridgeEvent::RetryableSend { message: "connection timed out".into() }))
            }).await;
            assert!(matches!(result, Some(BridgeEvent::RetryableSend { .. })));
            assert_eq!(outbox.waiting_for(peer).len(), 2);
        }

        let mut delivered = Vec::new();
        let result = drain_waiting(&outbox, peer, |cmd| {
            let BridgeCommand::SendDm { msg, .. } = cmd else {
                panic!("expected a direct message");
            };
            delivered.push(msg.content);
            std::future::ready(None)
        }).await;
        assert!(result.is_none());
        assert_eq!(delivered, ["first", "second"]);
        assert!(outbox.waiting_for(peer).is_empty());
    }

    #[tokio::test]
    async fn a_permanently_rejected_send_does_not_block_the_next_one() {
        let outbox = Outbox::load(None);
        let peer = "receiver";
        for content in ["oversize", "valid"] {
            outbox.put(peer, BridgeCommand::SendDm {
                peer_id: peer.into(),
                msg: ChatPayload { content: content.into(), ..Default::default() },
            });
        }
        let mut sent = Vec::new();
        let result = drain_waiting(&outbox, peer, |cmd| {
            let BridgeCommand::SendDm { msg, .. } = cmd else { panic!("expected a direct message") };
            let reply = if msg.content == "oversize" {
                Some(send_failure(anyhow::anyhow!("invalid payload"), "send_dm", peer))
            } else {
                sent.push(msg.content);
                None
            };
            std::future::ready(reply)
        }).await;
        assert!(matches!(result, Some(BridgeEvent::Error { .. })));
        assert_eq!(sent, ["valid"]);
        assert!(outbox.waiting_for(peer).is_empty());
    }

    #[tokio::test]
    async fn read_bounded_line_drains_oversized_line_and_recovers_on_next_line() {
        let mut raw = vec![b'a'; 128];
        raw.push(b'\n');
        raw.extend_from_slice(b"{\"op\":\"status\"}\n");
        let mut reader = BufReader::new(std::io::Cursor::new(raw));
        let first = read_bounded_line(&mut reader, 64)
            .await
            .expect("io ok")
            .expect("some line");
        assert!(first.is_err(), "oversized line must report Err(len)");
        let second = read_bounded_line(&mut reader, 64)
            .await
            .expect("io ok")
            .expect("second line")
            .expect("valid second line");
        assert_eq!(second, r#"{"op":"status"}"#);
        assert!(read_bounded_line(&mut reader, 64).await.unwrap().is_none());
    }
}
