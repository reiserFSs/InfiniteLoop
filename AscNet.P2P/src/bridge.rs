use std::net::SocketAddr;
use std::sync::Arc;

use anyhow::Result;
use iroh::EndpointId;
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::net::{TcpListener, TcpStream};
use tokio::sync::{mpsc, Semaphore};
use tracing::{info, warn};

use crate::node::P2PNode;
use crate::protocol::{BridgeCommand, BridgeEvent, MAX_WIRE_BYTES};

const MAX_CONCURRENT_COMMANDS: usize = 16;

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
    let mut lines = BufReader::new(read_half).lines();
    let mut events = node.subscribe_events();
    let (reply_tx, mut reply_rx) = mpsc::channel::<BridgeEvent>(256);
    let cmd_slots = Arc::new(Semaphore::new(MAX_CONCURRENT_COMMANDS));
    let showcase_slots = Arc::new(Semaphore::new(8));

    write_event(
        &mut write_half,
        &BridgeEvent::Ready {
            node_id: node.id().to_string(),
            synthetic_uid: node.synthetic_uid(),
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
            maybe_line = lines.next_line() => {
                let Some(line) = maybe_line? else {
                    break;
                };
                if line.len() > MAX_WIRE_BYTES {
                    write_event(
                        &mut write_half,
                        &BridgeEvent::Error {
                            message: format!("command line exceeds {MAX_WIRE_BYTES} bytes"),
                        },
                    )
                    .await?;
                    continue;
                }
                if line.trim().is_empty() {
                    continue;
                }
                match serde_json::from_str::<BridgeCommand>(&line) {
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
                    Ok(cmd) => {
                        let Ok(permit) = Arc::clone(&cmd_slots).try_acquire_owned() else {
                            let _ = reply_tx.try_send(BridgeEvent::Error {
                                message: "too many concurrent P2P commands".into(),
                            });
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
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("send_dm to {peer_id} failed: {err:#}"),
                }),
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
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("send_friend_apply '{peer_id}' failed: {err:#}"),
                }),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::SendFriendAccept { peer_id } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node.send_friend_accept(id).await {
                Ok(()) => None,
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("send_friend_accept '{peer_id}' failed: {err:#}"),
                }),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::SendFriendRefuse { peer_id } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node.send_friend_refuse(id).await {
                Ok(()) => None,
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("send_friend_refuse '{peer_id}' failed: {err:#}"),
                }),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::SendFriendDelete { peer_id } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node.send_friend_delete(id).await {
                Ok(()) => None,
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("send_friend_delete '{peer_id}' failed: {err:#}"),
                }),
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
        BridgeCommand::SendMentorApply {
            peer_id,
            is_teacher_applying,
        } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node.send_mentor_apply(id, is_teacher_applying).await {
                Ok(()) => None,
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("send_mentor_apply '{peer_id}' failed: {err:#}"),
                }),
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
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("send_mentor_accept '{peer_id}' failed: {err:#}"),
                }),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::SendMentorRefuse { peer_id } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node.send_mentor_refuse(id).await {
                Ok(()) => None,
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("send_mentor_refuse '{peer_id}' failed: {err:#}"),
                }),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::SendMentorDismiss { peer_id } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node.send_mentor_dismiss(id).await {
                Ok(()) => None,
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("send_mentor_dismiss '{peer_id}' failed: {err:#}"),
                }),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::SendMentorChat { peer_id, msg } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node.send_mentor_chat(id, msg).await {
                Ok(()) => None,
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("send_mentor_chat '{peer_id}' failed: {err:#}"),
                }),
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
        BridgeCommand::SendGuildApply { peer_id, guild_key } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node.send_guild_apply(id, guild_key).await {
                Ok(()) => None,
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("send_guild_apply '{peer_id}' failed: {err:#}"),
                }),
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
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("send_guild_apply_ack '{peer_id}' failed: {err:#}"),
                }),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::SendGuildLeave { peer_id, guild_key } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node.send_guild_leave(id, guild_key).await {
                Ok(()) => None,
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("send_guild_leave '{peer_id}' failed: {err:#}"),
                }),
            },
            Err(err) => Some(BridgeEvent::Error {
                message: format!("invalid peer_id '{peer_id}': {err}"),
            }),
        },
        BridgeCommand::SendGuildKick { peer_id, guild_key } => match peer_id.parse::<EndpointId>() {
            Ok(id) => match node.send_guild_kick(id, guild_key).await {
                Ok(()) => None,
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("send_guild_kick '{peer_id}' failed: {err:#}"),
                }),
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
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("send_guild_invite '{peer_id}' failed: {err:#}"),
                }),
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
                Err(err) => Some(BridgeEvent::Error {
                    message: format!("send_guild_invite_ack '{peer_id}' failed: {err:#}"),
                }),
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
        BridgeCommand::Status => Some(node.status().await),
    }
}
