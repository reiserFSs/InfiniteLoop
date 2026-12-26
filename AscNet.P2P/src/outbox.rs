//! What could not be delivered because the other player was offline. It is kept on disk and sent once they are back.

use std::collections::HashMap;
use std::path::PathBuf;
use std::sync::{Arc, Mutex};
use std::time::{SystemTime, UNIX_EPOCH};

use serde::{Deserialize, Serialize};
use tracing::warn;

use crate::identity;
use crate::protocol::BridgeCommand;

const OUTBOX_FILE: &str = "outbox.json";
const MAX_PER_PEER: usize = 50;
const MAX_TOTAL: usize = 500;
pub const OUTBOX_TTL_SECS: i64 = 7 * 86_400;

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Waiting {
    pub id: u64,
    pub peer: String,
    pub queued_at: i64,
    pub command: BridgeCommand,
}

pub struct Outbox {
    path: Option<PathBuf>,
    state: Mutex<(u64, Vec<Waiting>)>,
    peers: Mutex<HashMap<String, Arc<tokio::sync::Mutex<()>>>>,
}

pub fn unix_now() -> i64 {
    SystemTime::now().duration_since(UNIX_EPOCH).map_or(0, |d| d.as_secs() as i64)
}

/// The matter a command settles. A later command on the same matter replaces a waiting one; messages all stay.
/// `None` for commands that are not worth sending late.
fn matter(cmd: &BridgeCommand) -> Option<Option<String>> {
    match cmd {
        BridgeCommand::SendDm { .. } | BridgeCommand::SendMentorChat { .. } => Some(None),
        BridgeCommand::SendFriendApply { .. }
        | BridgeCommand::SendFriendAccept { .. }
        | BridgeCommand::SendFriendRefuse { .. }
        | BridgeCommand::SendFriendDelete { .. } => Some(Some("friend".into())),
        BridgeCommand::SendMentorApply { .. }
        | BridgeCommand::SendMentorAccept { .. }
        | BridgeCommand::SendMentorRefuse { .. }
        | BridgeCommand::SendMentorDismiss { .. } => Some(Some("mentor".into())),
        BridgeCommand::SendGuildApply { guild_key, .. }
        | BridgeCommand::SendGuildApplyAck { guild_key, .. }
        | BridgeCommand::SendGuildLeave { guild_key, .. }
        | BridgeCommand::SendGuildKick { guild_key, .. }
        | BridgeCommand::SendGuildInviteAck { guild_key, .. } => Some(Some(format!("guild {guild_key}"))),
        BridgeCommand::SendGuildInvite { summary, .. } => Some(Some(format!("invite {}", summary.guild_key))),
        _ => None,
    }
}

impl Outbox {
    pub fn load(data_dir: Option<PathBuf>) -> Self {
        let path = data_dir.map(|dir| dir.join(OUTBOX_FILE));
        let items: Vec<Waiting> = path
            .as_ref()
            .and_then(|path| std::fs::read(path).ok())
            .and_then(|bytes| {
                serde_json::from_slice(&bytes)
                    .map_err(|err| warn!("{OUTBOX_FILE} is damaged and starts empty again: {err}"))
                    .ok()
            })
            .unwrap_or_default();
        let last_id = items.iter().map(|item| item.id).max().unwrap_or(0);
        Self { path, state: Mutex::new((last_id, items)), peers: Mutex::new(HashMap::new()) }
    }

    pub fn accepts(cmd: &BridgeCommand) -> bool {
        matter(cmd).is_some()
    }

    /// Held while something is sent to this peer, so that waiting commands and new ones keep their order.
    pub fn peer_lock(&self, peer: &str) -> Arc<tokio::sync::Mutex<()>> {
        let mut peers = self.peers.lock().unwrap();
        peers.retain(|_, lock| Arc::strong_count(lock) > 1);
        Arc::clone(peers.entry(peer.to_owned()).or_default())
    }

    pub fn put(&self, peer: &str, command: BridgeCommand) {
        let Some(matter_of_new) = matter(&command) else {
            return;
        };
        self.change(|last_id, items| {
            let Some(id) = last_id.checked_add(1) else {
                warn!("outbound P2P delivery ID exhausted");
                return;
            };
            if matter_of_new.is_some() {
                items.retain(|w| w.peer != peer || matter(&w.command) != Some(matter_of_new.clone()));
            }
            let of_peer = items.iter().filter(|w| w.peer == peer).count();
            if of_peer >= MAX_PER_PEER {
                if let Some(oldest) = items.iter().position(|w| w.peer == peer) {
                    items.remove(oldest);
                }
            } else if items.len() >= MAX_TOTAL {
                items.remove(0);
            }
            *last_id = id;
            items.push(Waiting { id, peer: peer.to_owned(), queued_at: unix_now(), command });
        });
    }

    pub fn waiting_for(&self, peer: &str) -> Vec<Waiting> {
        let now = unix_now();
        let state = self.state.lock().unwrap();
        let items = &state.1;
        items.iter().filter(|w| w.peer == peer && now - w.queued_at <= OUTBOX_TTL_SECS).cloned().collect()
    }

    pub fn peers(&self) -> Vec<String> {
        let mut peers: Vec<String> = self.state.lock().unwrap().1.iter().map(|w| w.peer.clone()).collect();
        peers.sort();
        peers.dedup();
        peers
    }

    pub fn remove(&self, peer: &str, id: u64) {
        self.change(|_, items| items.retain(|w| w.id != id || w.peer != peer));
    }

    pub fn expire(&self) {
        let now = unix_now();
        if self.state.lock().unwrap().1.iter().any(|w| now - w.queued_at > OUTBOX_TTL_SECS) {
            self.change(|_, items| items.retain(|w| now - w.queued_at <= OUTBOX_TTL_SECS));
        }
    }

    fn change(&self, change: impl FnOnce(&mut u64, &mut Vec<Waiting>)) {
        let mut state = self.state.lock().unwrap();
        let (last_id, items) = &mut *state;
        change(last_id, items);
        if let Some(path) = &self.path {
            let saved = serde_json::to_vec(&*items)
                .map_err(anyhow::Error::from)
                .and_then(|json| identity::write_durably(path, &json));
            if let Err(err) = saved {
                warn!("failed to save {OUTBOX_FILE}: {err:#}");
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn completed_send_cannot_remove_a_new_delivery_for_another_peer() {
        let outbox = Outbox::load(None);
        outbox.put("first", BridgeCommand::SendFriendDelete { peer_id: "first".into() });
        let first_id = outbox.waiting_for("first")[0].id;
        outbox.remove("first", first_id);
        outbox.put("second", BridgeCommand::SendFriendDelete { peer_id: "second".into() });
        let second_id = outbox.waiting_for("second")[0].id;
        assert!(second_id > first_id);
        outbox.remove("first", second_id);
        assert_eq!(outbox.waiting_for("second").len(), 1);
    }
}
