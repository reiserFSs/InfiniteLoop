use std::collections::BTreeMap;
use std::fs;
use std::io;
use std::path::{Path, PathBuf};
use std::sync::Mutex;

use anyhow::{ensure, Context, Result};

use crate::identity::write_durably;
use crate::outbox::{unix_now, OUTBOX_TTL_SECS};
use crate::protocol::{BridgeEvent, InboundDelivery};

const CAPACITY: usize = 500;
const MAX_PER_PEER: usize = 50;
const BATCH_SIZE: usize = 16;

pub struct Inbox {
    dir: PathBuf,
    state: Mutex<(u64, BTreeMap<u64, InboundDelivery>)>,
}

impl Inbox {
    pub fn load(root: &Path) -> Result<Self> {
        let dir = root.join("inbound");
        let mut builder = fs::DirBuilder::new();
        #[cfg(unix)]
        {
            use std::os::unix::fs::DirBuilderExt;
            builder.mode(0o700);
        }
        builder.recursive(true).create(&dir)?;
        let mut deliveries = BTreeMap::new();
        let mut last = 0;
        for file in fs::read_dir(&dir)? {
            let path = match file {
                Ok(file) => file.path(),
                Err(err) => {
                    tracing::warn!("could not inspect inbound P2P file: {err}");
                    continue;
                }
            };
            let Some(id) = path.file_stem().and_then(|s| s.to_str()).and_then(|s| s.parse::<u64>().ok()) else {
                continue;
            };
            last = last.max(id);
            if path.extension().is_none_or(|ext| ext != "json") { continue; }
            let record = fs::read(&path).map_err(anyhow::Error::from)
                .and_then(|bytes| Ok(serde_json::from_slice::<InboundDelivery>(&bytes)?));
            match record {
                Ok(record) if record.id == id && sender(&record.payload).is_some() => {
                    deliveries.insert(id, record);
                }
                Ok(_) => tracing::warn!("skipping inbound P2P file with mismatched ID or event: {id}"),
                Err(err) => tracing::warn!("skipping unreadable inbound P2P delivery {id}: {err}"),
            }
        }
        Ok(Self { dir, state: Mutex::new((last, deliveries)) })
    }

    fn file(&self, id: u64) -> PathBuf {
        self.dir.join(format!("{id}.json"))
    }

    fn remove(&self, items: &mut BTreeMap<u64, InboundDelivery>, id: u64) {
        if !items.contains_key(&id) {
            return;
        }
        match fs::remove_file(self.file(id)) {
            Ok(()) => { items.remove(&id); }
            Err(err) if err.kind() == io::ErrorKind::NotFound => { items.remove(&id); }
            Err(err) => tracing::warn!("failed to remove inbound P2P delivery {id}: {err}"),
        }
    }

    fn expire(&self, items: &mut BTreeMap<u64, InboundDelivery>, now: i64) {
        let expired: Vec<_> = items.values().filter(|item| now - item.received_at > OUTBOX_TTL_SECS)
            .map(|item| item.id).collect();
        for id in expired {
            self.remove(items, id);
        }
    }

    pub fn push(&self, payload: BridgeEvent) -> Result<()> {
        let mut state = self.state.lock().unwrap();
        let (last, items) = &mut *state;
        let now = unix_now();
        self.expire(items, now);
        ensure!(items.len() < CAPACITY, "inbound P2P queue is full");
        let from_peer = sender(&payload).context("expected a direct P2P delivery")?;
        ensure!(items.values().filter(|item| sender(&item.payload) == Some(from_peer)).count() < MAX_PER_PEER,
            "inbound P2P queue is full for this peer");
        let id = last.checked_add(1).context("inbound P2P delivery ID overflow")?;
        let item = InboundDelivery { id, received_at: now, payload };
        write_durably(&self.file(id), &serde_json::to_vec(&item)?)?;
        *last = id;
        items.insert(id, item);
        Ok(())
    }

    pub fn read(&self, after: u64) -> Vec<InboundDelivery> {
        let mut state = self.state.lock().unwrap();
        let now = unix_now();
        let items = &mut state.1;
        self.expire(items, now);
        let later = items.range((std::ops::Bound::Excluded(after), std::ops::Bound::Unbounded))
            .map(|(_, item)| item);
        later.chain(items.range(..=after).map(|(_, item)| item))
            .filter(|item| now - item.received_at <= OUTBOX_TTL_SECS)
            .take(BATCH_SIZE).cloned().collect()
    }

    pub fn ack(&self, ids: &[u64]) {
        let mut state = self.state.lock().unwrap();
        for &id in ids.iter().take(BATCH_SIZE) {
            self.remove(&mut state.1, id);
        }
    }
}

fn sender(event: &BridgeEvent) -> Option<&str> {
    match event {
        BridgeEvent::DirectChat { from_peer, .. }
        | BridgeEvent::FriendApply { from_peer, .. }
        | BridgeEvent::FriendAccepted { from_peer, .. }
        | BridgeEvent::FriendRefused { from_peer, .. }
        | BridgeEvent::FriendDeleted { from_peer, .. }
        | BridgeEvent::MentorApply { from_peer, .. }
        | BridgeEvent::MentorAccepted { from_peer, .. }
        | BridgeEvent::MentorRefused { from_peer, .. }
        | BridgeEvent::MentorDismissed { from_peer, .. }
        | BridgeEvent::MentorChat { from_peer, .. }
        | BridgeEvent::GuildApply { from_peer, .. }
        | BridgeEvent::GuildApplyAck { from_peer, .. }
        | BridgeEvent::GuildMemberLeft { from_peer, .. }
        | BridgeEvent::GuildMemberKicked { from_peer, .. }
        | BridgeEvent::GuildInvite { from_peer, .. }
        | BridgeEvent::GuildInviteAck { from_peer, .. } => Some(from_peer),
        _ => None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn corrupt_files_do_not_stop_recovery_or_reuse_ids_and_each_peer_has_its_own_limit() {
        let root = std::env::temp_dir().join(format!("ascnet-inbox-test-{}", rand::random::<u64>()));
        let event = |peer: &str| BridgeEvent::FriendApply {
            from_peer: peer.into(), from_uid: 1, profile: Default::default(),
        };
        let inbox = Inbox::load(&root).unwrap();
        for _ in 0..MAX_PER_PEER {
            inbox.push(event("first")).unwrap();
        }
        let corrupt_id = MAX_PER_PEER as u64 + 4;
        fs::write(inbox.file(corrupt_id), b"{truncated").unwrap();
        let inbox = Inbox::load(&root).unwrap();
        assert!(inbox.push(event("first")).is_err());
        inbox.push(event("second")).unwrap();
        let deliveries = inbox.read(corrupt_id);
        assert_eq!(deliveries[0].id, corrupt_id + 1);
        assert_eq!(sender(&deliveries[0].payload), Some("second"));
        fs::remove_dir_all(root).unwrap();
    }
}
