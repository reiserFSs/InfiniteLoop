use std::collections::{HashSet, VecDeque};
use std::sync::Arc;
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use anyhow::Result;
use serde::{Deserialize, Serialize};
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::net::TcpStream;
use tokio::sync::mpsc;
use tracing::{debug, info, warn};

use crate::config::BridgeConfig;

const MAX_SEEN_MSG_IDS: usize = 2_048;
const MAX_LINE_BYTES: usize = 128 * 1024;

#[derive(Debug, Clone)]
pub struct InboundPgrChat {
    pub channel: i32,
    pub from_peer: String,
    pub msg_type: i32,
    pub nick_name: String,
    pub guild_name: String,
    pub icon: i32,
    pub head_frame_id: i32,
    pub nameplate_id: i32,
    pub content: String,
}

#[derive(Debug, Clone)]
pub struct OutboundPgrChat {
    pub channels: Vec<i32>,
    pub nick_name: String,
    pub content: String,
}

#[derive(Debug, Clone, Serialize)]
struct BridgeProfile {
    name: String,
    level: i32,
    head_portrait_id: u32,
    head_frame_id: u32,
    sign: String,
}

#[derive(Debug, Deserialize)]
struct IncomingEvent {
    event: String,
    #[serde(default)]
    node_id: Option<String>,
    #[serde(default)]
    channel: Option<i32>,
    #[serde(default)]
    from_peer: Option<String>,
    #[serde(default)]
    msg_id: Option<String>,
    #[serde(default)]
    msg: Option<IncomingChatPayload>,
    #[serde(default)]
    message: Option<String>,
}

#[derive(Debug, Deserialize)]
struct IncomingChatPayload {
    #[serde(default)]
    msg_type: i32,
    #[serde(default)]
    content: String,
    #[serde(default)]
    nick_name: String,
    #[serde(default)]
    guild_name: String,
    #[serde(default)]
    icon: i32,
    #[serde(default)]
    head_frame_id: i32,
    #[serde(default)]
    nameplate_id: i32,
    #[serde(default)]
    profile: Option<IncomingProfile>,
}

#[derive(Debug, Deserialize)]
struct IncomingProfile {
    #[serde(default)]
    name: String,
    #[serde(default)]
    guild_name: String,
    #[serde(default)]
    head_portrait_id: u32,
    #[serde(default)]
    head_frame_id: u32,
    #[serde(default)]
    nameplate_id: i32,
}

struct SeenMsgCache {
    order: VecDeque<String>,
    set: HashSet<String>,
}

impl SeenMsgCache {
    fn new() -> Self {
        Self {
            order: VecDeque::with_capacity(MAX_SEEN_MSG_IDS),
            set: HashSet::with_capacity(MAX_SEEN_MSG_IDS),
        }
    }

    fn insert_if_new(&mut self, id: &str) -> bool {
        if id.is_empty() {
            return true;
        }
        if self.set.contains(id) {
            return false;
        }
        if self.order.len() >= MAX_SEEN_MSG_IDS {
            if let Some(oldest) = self.order.pop_front() {
                self.set.remove(&oldest);
            }
        }
        let owned = id.to_string();
        self.set.insert(owned.clone());
        self.order.push_back(owned);
        true
    }
}

fn unix_now_secs() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_secs() as i64)
        .unwrap_or(0)
}

async fn write_json_line(
    writer: &mut tokio::net::tcp::OwnedWriteHalf,
    value: &serde_json::Value,
) -> Result<()> {
    let mut line = serde_json::to_string(value)?;
    line.push('\n');
    writer.write_all(line.as_bytes()).await?;
    writer.flush().await?;
    Ok(())
}

pub async fn run_p2p_loop(
    config: Arc<BridgeConfig>,
    to_discord: mpsc::Sender<InboundPgrChat>,
    mut from_discord: mpsc::Receiver<OutboundPgrChat>,
) {
    let mut seen = SeenMsgCache::new();
    let mut backoff = Duration::from_secs(1);

    loop {
        match tokio::time::timeout(Duration::from_secs(10), TcpStream::connect(&config.p2p_addr)).await {
            Ok(Ok(stream)) => {
                info!("connected to ascnet-p2p bridge at {}", config.p2p_addr);
                backoff = Duration::from_secs(1);
                if let Err(err) =
                    run_connected(&config, stream, &mut seen, &to_discord, &mut from_discord).await
                {
                    warn!("ascnet-p2p bridge connection ended: {err:#}");
                }
            }
            Ok(Err(err)) => {
                warn!(
                    "ascnet-p2p bridge unavailable at {} ({err}); retrying in {}s",
                    config.p2p_addr,
                    backoff.as_secs()
                );
            }
            Err(_) => {
                warn!(
                    "ascnet-p2p bridge connect to {} timed out; retrying in {}s",
                    config.p2p_addr,
                    backoff.as_secs()
                );
            }
        }

        // Drop stale Discord messages while P2P is offline so reconnect doesn't burst old lines.
        let mut dropped = 0usize;
        while from_discord.try_recv().is_ok() {
            dropped += 1;
        }
        if dropped > 0 {
            debug!("dropped {dropped} Discord->PGR message(s) while P2P bridge was disconnected");
        }

        tokio::time::sleep(backoff).await;
        backoff = (backoff * 2).min(Duration::from_secs(30));
    }
}

async fn run_connected(
    config: &BridgeConfig,
    stream: TcpStream,
    seen: &mut SeenMsgCache,
    to_discord: &mpsc::Sender<InboundPgrChat>,
    from_discord: &mut mpsc::Receiver<OutboundPgrChat>,
) -> Result<()> {
    let (read_half, mut write_half) = stream.into_split();
    let mut lines = BufReader::new(read_half).lines();
    let mut self_node_id: Option<String> = None;

    let profile = BridgeProfile {
        name: config.bridge_name.clone(),
        level: config.bridge_level,
        head_portrait_id: config.bridge_icon as u32,
        head_frame_id: config.bridge_head_frame_id as u32,
        sign: config.bridge_sign.clone(),
    };

    write_json_line(
        &mut write_half,
        &serde_json::json!({
            "op": "hello",
            "profile": profile,
        }),
    )
    .await?;

    for &channel in config.pgr_to_discord.keys() {
        write_json_line(
            &mut write_half,
            &serde_json::json!({
                "op": "join_channel",
                "channel": channel,
                "bootstrap_peers": [],
            }),
        )
        .await?;
    }
    info!(
        "joined PGR world chat channel(s): {:?}",
        config.pgr_to_discord.keys().collect::<Vec<_>>()
    );

    loop {
        tokio::select! {
            maybe_line = lines.next_line() => {
                let Some(line) = maybe_line? else {
                    anyhow::bail!("EOF from ascnet-p2p");
                };
                if line.len() > MAX_LINE_BYTES {
                    debug!("skipping oversized P2P bridge line ({} bytes)", line.len());
                    continue;
                }
                let trimmed = line.trim();
                if trimmed.is_empty() {
                    continue;
                }
                let Ok(ev) = serde_json::from_str::<IncomingEvent>(trimmed) else {
                    continue;
                };
                match ev.event.as_str() {
                    "ready" => {
                        if let Some(id) = ev.node_id {
                            info!("ascnet-p2p ready (node_id={id})");
                            self_node_id = Some(id);
                        }
                    }
                    "world_chat" => {
                        let Some(channel) = ev.channel else { continue };
                        if !config.pgr_to_discord.contains_key(&channel) {
                            continue;
                        }
                        let Some(from_peer) = ev.from_peer else { continue };
                        if self_node_id
                            .as_deref()
                            .is_some_and(|self_id| self_id.eq_ignore_ascii_case(&from_peer))
                        {
                            continue;
                        }
                        if let Some(ref msg_id) = ev.msg_id {
                            if !seen.insert_if_new(msg_id) {
                                continue;
                            }
                        }
                        let Some(msg) = ev.msg else { continue };
                        let profile = msg.profile;
                        let nick_name = if !msg.nick_name.trim().is_empty() {
                            msg.nick_name
                        } else {
                            profile
                                .as_ref()
                                .map(|p| p.name.clone())
                                .unwrap_or_default()
                        };
                        let guild_name = if !msg.guild_name.trim().is_empty() {
                            msg.guild_name
                        } else {
                            profile
                                .as_ref()
                                .map(|p| p.guild_name.clone())
                                .unwrap_or_default()
                        };
                        let icon = if msg.icon > 0 {
                            msg.icon
                        } else {
                            profile
                                .as_ref()
                                .and_then(|p| i32::try_from(p.head_portrait_id).ok())
                                .unwrap_or(0)
                        };
                        let head_frame_id = if msg.head_frame_id > 0 {
                            msg.head_frame_id
                        } else {
                            profile
                                .as_ref()
                                .and_then(|p| i32::try_from(p.head_frame_id).ok())
                                .unwrap_or(0)
                        };
                        let nameplate_id = if msg.nameplate_id > 0 {
                            msg.nameplate_id
                        } else {
                            profile.as_ref().map(|p| p.nameplate_id).unwrap_or(0)
                        };
                        let inbound = InboundPgrChat {
                            channel,
                            from_peer,
                            msg_type: msg.msg_type,
                            nick_name,
                            guild_name,
                            icon,
                            head_frame_id,
                            nameplate_id,
                            content: msg.content,
                        };
                        if to_discord.try_send(inbound).is_err() {
                            warn!("dropping PGR->Discord chat message: outbound queue full");
                        }
                    }
                    "world_chat_history" => {
                        debug!("ignoring world_chat_history replay on reconnect");
                    }
                    "error" => {
                        if let Some(msg) = ev.message {
                            warn!("ascnet-p2p error: {msg}");
                        }
                    }
                    _ => {}
                }
            }
            maybe_out = from_discord.recv() => {
                let Some(out) = maybe_out else {
                    return Ok(());
                };
                let now = unix_now_secs();
                for ch in out.channels {
                    if !config.pgr_to_discord.contains_key(&ch) {
                        continue;
                    }
                    let cmd = serde_json::json!({
                        "op": "publish_chat",
                        "channel": ch,
                        "msg": {
                            "msg_type": 1,
                            "content": out.content,
                            "nick_name": out.nick_name,
                            "icon": config.bridge_icon,
                            "head_frame_id": config.bridge_head_frame_id,
                            "nameplate_id": 0,
                            "chat_board_id": 0,
                            "medal_id": 0,
                            "guild_name": "",
                            "create_time": now,
                            "profile": profile,
                        }
                    });
                    write_json_line(&mut write_half, &cmd).await?;
                }
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn seen_msg_cache_dedups_and_evicts_oldest() {
        let mut cache = SeenMsgCache::new();
        assert!(cache.insert_if_new("m1"));
        assert!(!cache.insert_if_new("m1"));
        for i in 0..MAX_SEEN_MSG_IDS {
            assert!(cache.insert_if_new(&format!("fill-{i}")));
        }
        assert!(cache.insert_if_new("m1"));
    }

    #[test]
    fn incoming_chat_payload_prefers_message_fields_and_falls_back_to_profile() {
        let raw = r#"{
            "event": "world_chat",
            "channel": 1,
            "from_peer": "peer1",
            "msg_id": "m1",
            "msg": {
                "msg_type": 1,
                "content": "hello",
                "nick_name": "",
                "guild_name": "",
                "icon": 0,
                "head_frame_id": 0,
                "nameplate_id": 0,
                "profile": {
                    "name": "FallbackName",
                    "guild_name": "GrayRaven",
                    "head_portrait_id": 9010103,
                    "head_frame_id": 9090008,
                    "nameplate_id": 17064501
                }
            }
        }"#;
        let ev: IncomingEvent = serde_json::from_str(raw).unwrap();
        let msg = ev.msg.unwrap();
        let profile = msg.profile.unwrap();
        assert_eq!(profile.name, "FallbackName");
        assert_eq!(profile.guild_name, "GrayRaven");
        assert_eq!(profile.head_portrait_id, 9010103);
        assert_eq!(profile.head_frame_id, 9090008);
        assert_eq!(profile.nameplate_id, 17064501);
    }
}
