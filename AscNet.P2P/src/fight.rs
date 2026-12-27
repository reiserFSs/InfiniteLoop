//! Direct low-latency binary fight-frame transport for Relink co-op (Phase 3) over `FIGHT_ALPN`.
//!
//! Each peer pair in an active fight maintains persistent unidirectional QUIC streams (TLS 1.3 +
//! mutual Ed25519 identity authentication provided by iroh). Combat frames never traverse gossipsub.

use std::collections::{HashMap, HashSet};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::time::Duration;

use anyhow::{anyhow, bail, Context, Result};
use iroh::endpoint::Connection;
use iroh::protocol::{AcceptError, ProtocolHandler};
use iroh::{Endpoint, EndpointId};
use tokio::sync::{broadcast, mpsc, Notify, RwLock, Semaphore};
use tokio::task::JoinHandle;
use tracing::{debug, warn};

use crate::base64_util;
use crate::protocol::{
    synthetic_uid, BridgeEvent, RelinkFightPeer, FIGHT_ALPN, MAX_FIGHT_FRAME_PAYLOAD_BYTES,
};

const FIGHT_WIRE_VERSION: u8 = 1;
const FRAME_TYPE_DATA: u8 = 1;
const FRAME_TYPE_PING: u8 = 2;
const FRAME_TYPE_LEAVE: u8 = 3;

pub const MAX_FIGHT_ID_LEN: usize = 128;
pub const MAX_PACKET_NAME_LEN: usize = 128;
const MAX_FIGHT_PEERS: usize = 8;
const MAX_ACTIVE_FIGHTS: usize = 8;
const MAX_PENDING_INBOUND_STREAMS: usize = 16;
const MAX_PENDING_INBOUND_PER_PEER: usize = 2;
const FIGHT_OUTBOUND_QUEUE: usize = 2_048;

const FIGHT_CONNECT_TIMEOUT: Duration = Duration::from_secs(10);
const FIGHT_WRITE_TIMEOUT: Duration = Duration::from_secs(5);
const FIGHT_PING_INTERVAL: Duration = Duration::from_secs(2);
const FIGHT_READ_TIMEOUT: Duration = Duration::from_secs(8);
const FIGHT_JOIN_WAIT_TIMEOUT: Duration = Duration::from_secs(5);
const FIGHT_LEAVE_FLUSH_TIMEOUT: Duration = Duration::from_millis(400);

enum FightOutbound {
    Frame {
        seq: u64,
        from_ctrl_id: u8,
        to_ctrl_id: u8,
        packet_name: Arc<str>,
        payload: Arc<Vec<u8>>,
    },
    Leave,
}

struct FightPeerHandle {
    ctrl_id: u8,
    tx: mpsc::Sender<FightOutbound>,
    left_reported: Arc<AtomicBool>,
    inbound_active: Arc<AtomicBool>,
    sender_task: JoinHandle<()>,
}

struct ActiveFight {
    local_ctrl_id: u8,
    next_seq: AtomicU64,
    peers_by_id: HashMap<EndpointId, FightPeerHandle>,
    peer_by_ctrl: HashMap<u8, EndpointId>,
    leaving: Arc<AtomicBool>,
}

struct PendingPeerGuard {
    map: Arc<Mutex<HashMap<EndpointId, usize>>>,
    peer: EndpointId,
}

impl Drop for PendingPeerGuard {
    fn drop(&mut self) {
        let mut guard = self.map.lock().unwrap();
        if let Some(count) = guard.get_mut(&self.peer) {
            *count = count.saturating_sub(1);
            if *count == 0 {
                guard.remove(&self.peer);
            }
        }
    }
}

struct InboundActiveGuard {
    flag: Arc<AtomicBool>,
}

impl Drop for InboundActiveGuard {
    fn drop(&mut self) {
        self.flag.store(false, Ordering::SeqCst);
    }
}

pub struct FightManager {
    endpoint: Endpoint,
    events: broadcast::Sender<BridgeEvent>,
    fights: RwLock<HashMap<String, Arc<ActiveFight>>>,
    join_notify: Notify,
    pending_inbound_slots: Arc<Semaphore>,
    pending_by_peer: Arc<Mutex<HashMap<EndpointId, usize>>>,
}

impl std::fmt::Debug for FightManager {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("FightManager")
            .field("self_id", &self.endpoint.id())
            .finish()
    }
}

impl FightManager {
    pub fn new(endpoint: Endpoint, events: broadcast::Sender<BridgeEvent>) -> Self {
        Self {
            endpoint,
            events,
            fights: RwLock::new(HashMap::new()),
            join_notify: Notify::new(),
            pending_inbound_slots: Arc::new(Semaphore::new(MAX_PENDING_INBOUND_STREAMS)),
            pending_by_peer: Arc::new(Mutex::new(HashMap::new())),
        }
    }

    fn try_claim_pending_peer(&self, peer: EndpointId) -> Option<PendingPeerGuard> {
        let mut guard = self.pending_by_peer.lock().unwrap();
        let entry = guard.entry(peer).or_insert(0);
        if *entry >= MAX_PENDING_INBOUND_PER_PEER {
            return None;
        }
        *entry += 1;
        Some(PendingPeerGuard {
            map: Arc::clone(&self.pending_by_peer),
            peer,
        })
    }

    pub async fn join_fight(
        self: &Arc<Self>,
        fight_id: String,
        local_ctrl_id: u8,
        peers: Vec<RelinkFightPeer>,
    ) -> Result<()> {
        if fight_id.is_empty() || fight_id.len() > MAX_FIGHT_ID_LEN {
            bail!("invalid fight_id length");
        }
        if local_ctrl_id == 0 {
            bail!("local_ctrl_id must be non-zero");
        }
        if peers.len() > MAX_FIGHT_PEERS {
            bail!("too many peers in fight (max {MAX_FIGHT_PEERS})");
        }

        let self_id = self.endpoint.id();
        let mut parsed_peers: Vec<(EndpointId, u8)> = Vec::with_capacity(peers.len());
        let mut seen_ids = HashSet::new();
        let mut seen_ctrls = HashSet::new();
        seen_ctrls.insert(local_ctrl_id);

        for peer in peers {
            let id = peer
                .peer_id
                .parse::<EndpointId>()
                .with_context(|| format!("invalid fight peer_id '{}'", peer.peer_id))?;
            if id == self_id {
                continue;
            }
            if peer.ctrl_id == 0 {
                bail!("remote fight peer ctrl_id must be non-zero");
            }
            if !seen_ids.insert(id) {
                bail!("duplicate peer_id in join_relink_fight");
            }
            if !seen_ctrls.insert(peer.ctrl_id) {
                bail!("duplicate ctrl_id {} in join_relink_fight", peer.ctrl_id);
            }
            parsed_peers.push((id, peer.ctrl_id));
        }

        // Hold the write lock across capacity check, old-session removal, and new-session insert
        // so concurrent join_fight calls cannot exceed MAX_ACTIVE_FIGHTS or leak tasks.
        let replaced = {
            let mut guard = self.fights.write().await;
            if !guard.contains_key(&fight_id) && guard.len() >= MAX_ACTIVE_FIGHTS {
                bail!("too many active fights (max {MAX_ACTIVE_FIGHTS})");
            }
            let old = guard.remove(&fight_id);
            if let Some(ref prev) = old {
                // Immediately abort replaced session tasks so stale senders cannot race a new session.
                prev.leaving.store(true, Ordering::SeqCst);
                for peer in prev.peers_by_id.values() {
                    peer.sender_task.abort();
                }
            }

            let leaving = Arc::new(AtomicBool::new(false));
            let mut peers_by_id = HashMap::with_capacity(parsed_peers.len());
            let mut peer_by_ctrl = HashMap::with_capacity(parsed_peers.len());

            for (peer_id, ctrl_id) in parsed_peers {
                let (tx, rx) = mpsc::channel::<FightOutbound>(FIGHT_OUTBOUND_QUEUE);
                let left_reported = Arc::new(AtomicBool::new(false));
                let inbound_active = Arc::new(AtomicBool::new(false));
                let manager = Arc::clone(self);
                let fid = fight_id.clone();
                let left_flag = Arc::clone(&left_reported);
                let leaving_flag = Arc::clone(&leaving);
                let sender_task = tokio::spawn(async move {
                    run_peer_sender(
                        manager,
                        fid,
                        local_ctrl_id,
                        peer_id,
                        ctrl_id,
                        rx,
                        left_flag,
                        leaving_flag,
                    )
                    .await;
                });
                peer_by_ctrl.insert(ctrl_id, peer_id);
                peers_by_id.insert(
                    peer_id,
                    FightPeerHandle {
                        ctrl_id,
                        tx,
                        left_reported,
                        inbound_active,
                        sender_task,
                    },
                );
            }

            let active = Arc::new(ActiveFight {
                local_ctrl_id,
                next_seq: AtomicU64::new(0),
                peers_by_id,
                peer_by_ctrl,
                leaving,
            });
            guard.insert(fight_id, active);
            old
        };
        drop(replaced);
        self.join_notify.notify_waiters();
        Ok(())
    }

    pub async fn leave_fight(&self, fight_id: &str) {
        let removed = self.fights.write().await.remove(fight_id);
        if let Some(fight) = removed {
            Self::teardown_fight(fight).await;
        }
    }

    async fn teardown_fight(fight: Arc<ActiveFight>) {
        fight.leaving.store(true, Ordering::SeqCst);
        for peer in fight.peers_by_id.values() {
            let _ = peer.tx.try_send(FightOutbound::Leave);
        }
        // Give outbound tasks a bounded window to flush FRAME_TYPE_LEAVE, then abort any stuck tasks.
        let deadline = tokio::time::Instant::now() + FIGHT_LEAVE_FLUSH_TIMEOUT;
        while tokio::time::Instant::now() < deadline {
            if fight.peers_by_id.values().all(|p| p.sender_task.is_finished()) {
                return;
            }
            tokio::time::sleep(Duration::from_millis(10)).await;
        }
        for peer in fight.peers_by_id.values() {
            peer.sender_task.abort();
        }
    }

    pub async fn send_frame(
        &self,
        fight_id: &str,
        from_ctrl_id: u8,
        to_ctrl_id: u8,
        packet_name: String,
        payload: Vec<u8>,
    ) -> Result<()> {
        if fight_id.is_empty() || fight_id.len() > MAX_FIGHT_ID_LEN {
            bail!("invalid fight_id");
        }
        if packet_name.is_empty() || packet_name.len() > MAX_PACKET_NAME_LEN {
            bail!("invalid packet_name length");
        }
        if payload.len() > MAX_FIGHT_FRAME_PAYLOAD_BYTES {
            bail!(
                "fight frame payload exceeds limit ({} > {MAX_FIGHT_FRAME_PAYLOAD_BYTES})",
                payload.len()
            );
        }

        let fight = self
            .fights
            .read()
            .await
            .get(fight_id)
            .cloned()
            .ok_or_else(|| anyhow!("not joined to fight '{fight_id}'"))?;

        let sender_ctrl = if from_ctrl_id == 0 {
            fight.local_ctrl_id
        } else {
            if from_ctrl_id != fight.local_ctrl_id {
                bail!(
                    "from_ctrl_id {} does not match local_ctrl_id {}",
                    from_ctrl_id,
                    fight.local_ctrl_id
                );
            }
            from_ctrl_id
        };

        // No loopback to self.
        if to_ctrl_id == fight.local_ctrl_id {
            return Ok(());
        }

        let seq = fight.next_seq.fetch_add(1, Ordering::Relaxed) + 1;
        let name: Arc<str> = Arc::from(packet_name);
        let payload = Arc::new(payload);

        if to_ctrl_id == 0 {
            let targets: Vec<mpsc::Sender<FightOutbound>> = fight
                .peers_by_id
                .values()
                .filter(|p| !p.left_reported.load(Ordering::Relaxed))
                .map(|p| p.tx.clone())
                .collect();
            for tx in targets {
                let msg = FightOutbound::Frame {
                    seq,
                    from_ctrl_id: sender_ctrl,
                    to_ctrl_id: 0,
                    packet_name: Arc::clone(&name),
                    payload: Arc::clone(&payload),
                };
                if tx.try_send(msg).is_err() {
                    debug!("fight {fight_id} broadcast frame {seq} dropped for congested/closed peer");
                }
            }
        } else {
            let Some(&peer_id) = fight.peer_by_ctrl.get(&to_ctrl_id) else {
                debug!("fight {fight_id} targeted ctrl_id {to_ctrl_id} not in peer table");
                return Ok(());
            };
            let Some(handle) = fight.peers_by_id.get(&peer_id) else {
                return Ok(());
            };
            if handle.left_reported.load(Ordering::Relaxed) {
                return Ok(());
            }
            let msg = FightOutbound::Frame {
                seq,
                from_ctrl_id: sender_ctrl,
                to_ctrl_id,
                packet_name: name,
                payload,
            };
            if handle.tx.try_send(msg).is_err() {
                debug!("fight {fight_id} targeted frame {seq} dropped for congested/closed peer {peer_id}");
            }
        }

        Ok(())
    }

    pub async fn shutdown(&self) {
        let active: Vec<Arc<ActiveFight>> = {
            let mut guard = self.fights.write().await;
            guard.drain().map(|(_, f)| f).collect()
        };
        for fight in active {
            fight.leaving.store(true, Ordering::SeqCst);
            for peer in fight.peers_by_id.values() {
                peer.sender_task.abort();
            }
        }
    }

    fn emit_peer_left(
        &self,
        fight_id: &str,
        peer_id: EndpointId,
        ctrl_id: u8,
        left_reported: &AtomicBool,
        leaving: &AtomicBool,
        reason: &str,
    ) {
        if leaving.load(Ordering::SeqCst) {
            return;
        }
        if left_reported.swap(true, Ordering::SeqCst) {
            return;
        }
        let peer_str = peer_id.to_string();
        let uid = synthetic_uid(&peer_id);
        let _ = self.events.send(BridgeEvent::RelinkFightPeerLeft {
            fight_id: fight_id.to_string(),
            peer_id: peer_str.clone(),
            uid,
            ctrl_id,
            reason: reason.to_string(),
        });
        if reason == "disconnected" {
            let _ = self.events.send(BridgeEvent::PeerDisconnected {
                peer_id: peer_str,
                uid,
                reason: "fight_disconnected".to_string(),
            });
        }
    }

    async fn wait_for_fight(
        &self,
        fight_id: &str,
        remote_id: EndpointId,
        header_ctrl_id: u8,
    ) -> Option<Arc<ActiveFight>> {
        let deadline = tokio::time::Instant::now() + FIGHT_JOIN_WAIT_TIMEOUT;
        loop {
            // Register listener before reading `self.fights` so a concurrent `join_fight` cannot lose the wakeup.
            let notified = self.join_notify.notified();
            tokio::pin!(notified);
            notified.as_mut().enable();
            {
                let guard = self.fights.read().await;
                if let Some(fight) = guard.get(fight_id) {
                    if let Some(peer) = fight.peers_by_id.get(&remote_id) {
                        if peer.ctrl_id == header_ctrl_id {
                            return Some(Arc::clone(fight));
                        }
                    }
                    return None;
                }
            }
            if tokio::time::timeout_at(deadline, notified).await.is_err() {
                return None;
            }
        }
    }
}

fn encode_stream_header(fight_id: &str, local_ctrl_id: u8) -> Vec<u8> {
    let fid = fight_id.as_bytes();
    let mut buf = Vec::with_capacity(1 + 2 + fid.len() + 1);
    buf.push(FIGHT_WIRE_VERSION);
    buf.extend_from_slice(&(fid.len() as u16).to_le_bytes());
    buf.extend_from_slice(fid);
    buf.push(local_ctrl_id);
    buf
}

fn encode_data_frame(
    seq: u64,
    from_ctrl_id: u8,
    to_ctrl_id: u8,
    packet_name: &str,
    payload: &[u8],
) -> Vec<u8> {
    let name = packet_name.as_bytes();
    let mut buf = Vec::with_capacity(1 + 8 + 1 + 1 + 2 + name.len() + 4 + payload.len());
    buf.push(FRAME_TYPE_DATA);
    buf.extend_from_slice(&seq.to_le_bytes());
    buf.push(from_ctrl_id);
    buf.push(to_ctrl_id);
    buf.extend_from_slice(&(name.len() as u16).to_le_bytes());
    buf.extend_from_slice(name);
    buf.extend_from_slice(&(payload.len() as u32).to_le_bytes());
    buf.extend_from_slice(payload);
    buf
}

#[allow(clippy::too_many_arguments)]
async fn run_peer_sender(
    manager: Arc<FightManager>,
    fight_id: String,
    local_ctrl_id: u8,
    peer_id: EndpointId,
    peer_ctrl_id: u8,
    mut rx: mpsc::Receiver<FightOutbound>,
    left_reported: Arc<AtomicBool>,
    leaving: Arc<AtomicBool>,
) {
    let deadline = tokio::time::Instant::now() + FIGHT_CONNECT_TIMEOUT;
    let conn = loop {
        if leaving.load(Ordering::SeqCst) {
            return;
        }
        match tokio::time::timeout_at(deadline, manager.endpoint.connect(peer_id, FIGHT_ALPN)).await
        {
            Ok(Ok(conn)) => break conn,
            Ok(Err(err)) => {
                if tokio::time::Instant::now() >= deadline {
                    debug!("fight {fight_id} connect to {peer_id} failed: {err:#}");
                    manager.emit_peer_left(
                        &fight_id,
                        peer_id,
                        peer_ctrl_id,
                        &left_reported,
                        &leaving,
                        "disconnected",
                    );
                    return;
                }
                tokio::time::sleep(Duration::from_millis(100)).await;
            }
            Err(_) => {
                debug!("fight {fight_id} connect to {peer_id} timed out");
                manager.emit_peer_left(
                    &fight_id,
                    peer_id,
                    peer_ctrl_id,
                    &left_reported,
                    &leaving,
                    "disconnected",
                );
                return;
            }
        }
    };

    if leaving.load(Ordering::SeqCst) {
        conn.close(0u32.into(), b"leave");
        return;
    }

    let Ok(Ok(mut send)) = tokio::time::timeout(FIGHT_CONNECT_TIMEOUT, conn.open_uni()).await else {
        manager.emit_peer_left(
            &fight_id,
            peer_id,
            peer_ctrl_id,
            &left_reported,
            &leaving,
            "disconnected",
        );
        return;
    };

    if leaving.load(Ordering::SeqCst) {
        conn.close(0u32.into(), b"leave");
        return;
    }

    let header = encode_stream_header(&fight_id, local_ctrl_id);
    if tokio::time::timeout(FIGHT_WRITE_TIMEOUT, send.write_all(&header))
        .await
        .ok()
        .and_then(|r| r.ok())
        .is_none()
    {
        manager.emit_peer_left(
            &fight_id,
            peer_id,
            peer_ctrl_id,
            &left_reported,
            &leaving,
            "disconnected",
        );
        return;
    }

    let mut ping = tokio::time::interval(FIGHT_PING_INTERVAL);
    ping.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
    ping.tick().await;

    let mut graceful = false;
    loop {
        tokio::select! {
            biased;
            maybe_msg = rx.recv() => {
                match maybe_msg {
                    Some(FightOutbound::Frame { seq, from_ctrl_id, to_ctrl_id, packet_name, payload }) => {
                        let wire = encode_data_frame(seq, from_ctrl_id, to_ctrl_id, &packet_name, &payload);
                        let timeout = if leaving.load(Ordering::SeqCst) {
                            FIGHT_LEAVE_FLUSH_TIMEOUT
                        } else {
                            FIGHT_WRITE_TIMEOUT
                        };
                        if tokio::time::timeout(timeout, send.write_all(&wire))
                            .await
                            .ok()
                            .and_then(|r| r.ok())
                            .is_none()
                        {
                            break;
                        }
                    }
                    Some(FightOutbound::Leave) | None => {
                        graceful = true;
                        let _ = tokio::time::timeout(
                            FIGHT_LEAVE_FLUSH_TIMEOUT,
                            send.write_all(&[FRAME_TYPE_LEAVE]),
                        )
                        .await;
                        let _ = send.finish();
                        let _ = tokio::time::timeout(FIGHT_LEAVE_FLUSH_TIMEOUT, send.stopped()).await;
                        conn.close(0u32.into(), b"leave");
                        break;
                    }
                }
            }
            _ = ping.tick() => {
                if leaving.load(Ordering::SeqCst) {
                    continue;
                }
                if tokio::time::timeout(FIGHT_WRITE_TIMEOUT, send.write_all(&[FRAME_TYPE_PING]))
                    .await
                    .ok()
                    .and_then(|r| r.ok())
                    .is_none()
                {
                    break;
                }
            }
        }
    }

    if !graceful && !leaving.load(Ordering::SeqCst) {
        manager.emit_peer_left(
            &fight_id,
            peer_id,
            peer_ctrl_id,
            &left_reported,
            &leaving,
            "disconnected",
        );
    }
}

#[derive(Debug, Clone)]
pub struct FightProtocol {
    manager: Arc<FightManager>,
}

impl FightProtocol {
    pub fn new(manager: Arc<FightManager>) -> Self {
        Self { manager }
    }
}

impl ProtocolHandler for FightProtocol {
    async fn accept(&self, connection: Connection) -> Result<(), AcceptError> {
        let remote_id = connection.remote_id();
        let Some(peer_guard) = self.manager.try_claim_pending_peer(remote_id) else {
            return Err(AcceptError::from_err(std::io::Error::other(
                "too many pending fight streams from this peer",
            )));
        };
        let Ok(permit) = Arc::clone(&self.manager.pending_inbound_slots).try_acquire_owned() else {
            return Err(AcceptError::from_err(std::io::Error::other(
                "too many pending fight streams",
            )));
        };

        let mut recv = tokio::time::timeout(FIGHT_CONNECT_TIMEOUT, connection.accept_uni())
            .await
            .map_err(|_| {
                AcceptError::from_err(std::io::Error::new(
                    std::io::ErrorKind::TimedOut,
                    "fight accept_uni timeout",
                ))
            })??;

        let mut head = [0u8; 3];
        tokio::time::timeout(FIGHT_CONNECT_TIMEOUT, recv.read_exact(&mut head))
            .await
            .map_err(|_| {
                AcceptError::from_err(std::io::Error::new(
                    std::io::ErrorKind::TimedOut,
                    "fight header timeout",
                ))
            })?
            .map_err(AcceptError::from_err)?;

        if head[0] != FIGHT_WIRE_VERSION {
            return Err(AcceptError::from_err(std::io::Error::other(
                "unsupported fight wire version",
            )));
        }
        let fid_len = u16::from_le_bytes([head[1], head[2]]) as usize;
        if fid_len == 0 || fid_len > MAX_FIGHT_ID_LEN {
            return Err(AcceptError::from_err(std::io::Error::other(
                "invalid fight_id length",
            )));
        }
        let mut fid_buf = vec![0u8; fid_len + 1];
        tokio::time::timeout(FIGHT_CONNECT_TIMEOUT, recv.read_exact(&mut fid_buf))
            .await
            .map_err(|_| {
                AcceptError::from_err(std::io::Error::new(
                    std::io::ErrorKind::TimedOut,
                    "fight id read timeout",
                ))
            })?
            .map_err(AcceptError::from_err)?;

        let header_ctrl_id = fid_buf[fid_len];
        let fight_id = String::from_utf8(fid_buf[..fid_len].to_vec())
            .map_err(|_| AcceptError::from_err(std::io::Error::other("invalid fight_id utf8")))?;

        let Some(fight) = self
            .manager
            .wait_for_fight(&fight_id, remote_id, header_ctrl_id)
            .await
        else {
            return Err(AcceptError::from_err(std::io::Error::other(
                "unauthorized or unknown fight session",
            )));
        };
        drop(permit);
        drop(peer_guard);

        let Some(peer_handle) = fight.peers_by_id.get(&remote_id) else {
            return Ok(());
        };
        // Enforce at most one active inbound stream per (fight_id, remote_id) so duplicate streams
        // cannot allocate extra payload buffers or disconnect the live peer on close.
        if peer_handle.inbound_active.swap(true, Ordering::SeqCst) {
            return Err(AcceptError::from_err(std::io::Error::other(
                "duplicate active fight stream for peer",
            )));
        }
        let _active_guard = InboundActiveGuard {
            flag: Arc::clone(&peer_handle.inbound_active),
        };

        let expected_ctrl_id = peer_handle.ctrl_id;
        let left_reported = Arc::clone(&peer_handle.left_reported);
        let leaving = Arc::clone(&fight.leaving);
        let from_peer_str = remote_id.to_string();
        let from_uid = synthetic_uid(&remote_id);

        loop {
            if leaving.load(Ordering::SeqCst) {
                break;
            }
            let mut ftype = [0u8; 1];
            match tokio::time::timeout(FIGHT_READ_TIMEOUT, recv.read_exact(&mut ftype)).await {
                Ok(Ok(())) => {}
                Ok(Err(_)) | Err(_) => {
                    self.manager.emit_peer_left(
                        &fight_id,
                        remote_id,
                        expected_ctrl_id,
                        &left_reported,
                        &leaving,
                        "disconnected",
                    );
                    break;
                }
            }

            match ftype[0] {
                FRAME_TYPE_PING => continue,
                FRAME_TYPE_LEAVE => {
                    self.manager.emit_peer_left(
                        &fight_id,
                        remote_id,
                        expected_ctrl_id,
                        &left_reported,
                        &leaving,
                        "left",
                    );
                    break;
                }
                FRAME_TYPE_DATA => {
                    let mut meta = [0u8; 8 + 1 + 1 + 2];
                    if tokio::time::timeout(FIGHT_READ_TIMEOUT, recv.read_exact(&mut meta))
                        .await
                        .ok()
                        .and_then(|r| r.ok())
                        .is_none()
                    {
                        self.manager.emit_peer_left(
                            &fight_id,
                            remote_id,
                            expected_ctrl_id,
                            &left_reported,
                            &leaving,
                            "disconnected",
                        );
                        break;
                    }
                    let seq = u64::from_le_bytes(meta[0..8].try_into().unwrap());
                    let from_ctrl_id = meta[8];
                    let to_ctrl_id = meta[9];
                    let name_len = u16::from_le_bytes([meta[10], meta[11]]) as usize;
                    if name_len == 0 || name_len > MAX_PACKET_NAME_LEN {
                        warn!("fight {fight_id} peer {remote_id} sent invalid packet_name len {name_len}");
                        self.manager.emit_peer_left(
                            &fight_id,
                            remote_id,
                            expected_ctrl_id,
                            &left_reported,
                            &leaving,
                            "disconnected",
                        );
                        break;
                    }
                    let mut name_and_plen = vec![0u8; name_len + 4];
                    if tokio::time::timeout(FIGHT_READ_TIMEOUT, recv.read_exact(&mut name_and_plen))
                        .await
                        .ok()
                        .and_then(|r| r.ok())
                        .is_none()
                    {
                        self.manager.emit_peer_left(
                            &fight_id,
                            remote_id,
                            expected_ctrl_id,
                            &left_reported,
                            &leaving,
                            "disconnected",
                        );
                        break;
                    }
                    let Ok(packet_name) = String::from_utf8(name_and_plen[..name_len].to_vec()) else {
                        warn!("fight {fight_id} peer {remote_id} sent invalid UTF-8 packet_name");
                        self.manager.emit_peer_left(
                            &fight_id,
                            remote_id,
                            expected_ctrl_id,
                            &left_reported,
                            &leaving,
                            "disconnected",
                        );
                        break;
                    };
                    let payload_len = u32::from_le_bytes(
                        name_and_plen[name_len..name_len + 4].try_into().unwrap(),
                    ) as usize;
                    if payload_len > MAX_FIGHT_FRAME_PAYLOAD_BYTES {
                        warn!(
                            "fight {fight_id} peer {remote_id} sent oversized frame {payload_len} > {MAX_FIGHT_FRAME_PAYLOAD_BYTES}"
                        );
                        self.manager.emit_peer_left(
                            &fight_id,
                            remote_id,
                            expected_ctrl_id,
                            &left_reported,
                            &leaving,
                            "disconnected",
                        );
                        break;
                    }
                    let mut payload = vec![0u8; payload_len];
                    if payload_len > 0
                        && tokio::time::timeout(FIGHT_READ_TIMEOUT, recv.read_exact(&mut payload))
                            .await
                            .ok()
                            .and_then(|r| r.ok())
                            .is_none()
                    {
                        self.manager.emit_peer_left(
                            &fight_id,
                            remote_id,
                            expected_ctrl_id,
                            &left_reported,
                            &leaving,
                            "disconnected",
                        );
                        break;
                    }
                    // Reject spoofed controller IDs or frames targeted to another peer.
                    if from_ctrl_id != expected_ctrl_id {
                        warn!(
                            "fight {fight_id} peer {remote_id} spoofed from_ctrl_id {from_ctrl_id} (expected {expected_ctrl_id})"
                        );
                        continue;
                    }
                    if to_ctrl_id != 0 && to_ctrl_id != fight.local_ctrl_id {
                        continue;
                    }
                    let payload_b64 = base64_util::encode(&payload);
                    let _ = self.manager.events.send(BridgeEvent::RelinkFightFrame {
                        fight_id: fight_id.clone(),
                        from_peer: from_peer_str.clone(),
                        from_uid,
                        seq,
                        from_ctrl_id,
                        to_ctrl_id,
                        packet_name,
                        payload_b64,
                    });
                }
                other => {
                    warn!("fight {fight_id} peer {remote_id} sent unknown frame type {other}");
                    self.manager.emit_peer_left(
                        &fight_id,
                        remote_id,
                        expected_ctrl_id,
                        &left_reported,
                        &leaving,
                        "disconnected",
                    );
                    break;
                }
            }
        }

        Ok(())
    }
}
