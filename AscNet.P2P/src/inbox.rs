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
        for file in fs::read_dir(&dir)? {
            let path = file?.path();
            let Some(id) = path.file_stem().and_then(|s| s.to_str()).and_then(|s| s.parse::<u64>().ok()) else {
                continue;
            };
            if path.extension().is_some_and(|ext| ext == "json") {
                let record: InboundDelivery = serde_json::from_slice(&fs::read(&path)?)
                    .with_context(|| format!("reading P2P delivery {id}"))?;
                ensure!(record.id == id, "P2P delivery ID does not match its file");
                deliveries.insert(id, record);
            }
        }
        let last = deliveries.last_key_value().map_or(0, |(&id, _)| id);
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
