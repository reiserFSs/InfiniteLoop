//! Babylonia-PQ-v1: Application-layer cryptography layered inside iroh's QUIC TLS 1.3 transport.
//!
//! - Direct streams (`PqDirectEnvelope`): ephemeral FIPS-203 ML-KEM-1024 (NIST Level 5) KEM +
//!   BLAKE3 KDF + AES-256-GCM AEAD + Ed25519 detached signature + fixed-size bucket padding +
//!   sliding anti-replay nonce window. Provides end-to-end post-quantum confidentiality and
//!   sender authenticity between peers.
//! - Gossip topics (`GossipSealedEnvelope`): public-topic envelope with Ed25519 sender signature,
//!   integrity-checked epoch/nonce AEAD framing (keyed from public wire fields, NOT confidential
//!   against other topic subscribers), fixed-size bucket padding, and sliding anti-replay window.
//!   Transport confidentiality is provided hop-by-hop by iroh QUIC TLS 1.3.

use std::collections::{HashMap, VecDeque};
use std::sync::Mutex;
use std::time::{SystemTime, UNIX_EPOCH};

use aes_gcm::aead::{Aead, KeyInit, Payload};
use aes_gcm::Aes256Gcm;
use anyhow::{anyhow, bail, Context, Result};
use iroh::{EndpointId, SecretKey, Signature};
use iroh_gossip::TopicId;
use ml_kem::kem::{Decapsulate, Encapsulate, KeyExport};
use ml_kem::{DecapsulationKey, EncapsulationKey, Kem, MlKem1024};
use rand::Rng;
use serde::{Deserialize, Serialize};
use zeroize::Zeroizing;

pub const PROTOCOL_VERSION: u8 = 1;
const KEM_BIND_CTX: &[u8] = b"ascnet/babylonia-pq-v1/kem-bind";
const DIRECT_KEY_CTX: &str = "ascnet/babylonia-pq-v1/direct-aead-key";
const DIRECT_AAD_CTX: &[u8] = b"ascnet/babylonia-pq-v1/direct-aad";
const DIRECT_SIG_CTX: &[u8] = b"ascnet/babylonia-pq-v1/direct-sig";
const GOSSIP_KEY_CTX: &str = "ascnet/babylonia-pq-v1/gossip-epoch";
const GOSSIP_AAD_CTX: &[u8] = b"ascnet/babylonia-pq-v1/gossip-aad";
const GOSSIP_SIG_CTX: &[u8] = b"ascnet/babylonia-pq-v1/gossip-sig";

const MAX_CLOCK_SKEW_MS: u64 = 120_000;
const GOSSIP_EPOCH_SECS: i64 = 300;
const REPLAY_MAX_PER_SENDER: usize = 2_048;
const REPLAY_MAX_SENDERS: usize = 2_048;
const BUCKETS: &[usize] = &[256, 1024, 4096, 16384, 65536, 131072];
pub(crate) const MAX_DIRECT_PLAINTEXT_BYTES: usize = 131_072 - 4;

/// Distinguishes a decryption/decapsulation mismatch (which may warrant a PQ rekey after peer restart)
/// from hard security rejections (bad signature, replay, clock skew, version mismatch).
#[derive(Debug)]
pub enum OpenDirectError {
    DecryptFailed(anyhow::Error),
    Rejected(anyhow::Error),
}

impl std::fmt::Display for OpenDirectError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::DecryptFailed(e) | Self::Rejected(e) => write!(f, "{e:#}"),
        }
    }
}

impl std::error::Error for OpenDirectError {}

/// Signed ML-KEM-1024 public key announcement binding a peer's ephemeral PQ key to its Ed25519 identity.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PqKeyAnnouncement {
    pub version: u8,
    pub sender_id: [u8; 32],
    pub kem_ek: Vec<u8>,
    pub signature: Vec<u8>,
}

/// Authenticated, post-quantum encrypted, padded direct peer-to-peer envelope.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PqDirectEnvelope {
    pub version: u8,
    pub sender_id: [u8; 32],
    pub recipient_id: [u8; 32],
    pub timestamp_ms: i64,
    pub nonce: [u8; 12],
    pub kem_ct: Vec<u8>,
    pub ciphertext: Vec<u8>,
    pub signature: Vec<u8>,
}

/// Authenticated, epoch-ratcheted, padded gossip envelope.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct GossipSealedEnvelope {
    pub version: u8,
    pub sender_id: [u8; 32],
    pub epoch: i64,
    pub timestamp_ms: i64,
    pub nonce: [u8; 12],
    pub ciphertext: Vec<u8>,
    pub signature: Vec<u8>,
}

const GOSSIP_WIRE_HEADER_LEN: usize = 1 + 32 + 8 + 8 + 12 + 64;

impl GossipSealedEnvelope {
    /// Compact binary wire encoding (avoids JSON byte-array bloat on gossip relays).
    pub fn to_wire_bytes(&self) -> Result<Vec<u8>> {
        if self.signature.len() != 64 {
            bail!("invalid gossip signature length");
        }
        let mut out = Vec::with_capacity(GOSSIP_WIRE_HEADER_LEN + self.ciphertext.len());
        out.push(self.version);
        out.extend_from_slice(&self.sender_id);
        out.extend_from_slice(&self.epoch.to_le_bytes());
        out.extend_from_slice(&self.timestamp_ms.to_le_bytes());
        out.extend_from_slice(&self.nonce);
        out.extend_from_slice(&self.signature);
        out.extend_from_slice(&self.ciphertext);
        Ok(out)
    }

    pub fn from_wire_bytes(raw: &[u8]) -> Result<Self> {
        if raw.len() < GOSSIP_WIRE_HEADER_LEN + 16 {
            bail!("gossip envelope too short");
        }
        let version = raw[0];
        let sender_id: [u8; 32] = raw[1..33].try_into().unwrap();
        let epoch = i64::from_le_bytes(raw[33..41].try_into().unwrap());
        let timestamp_ms = i64::from_le_bytes(raw[41..49].try_into().unwrap());
        let nonce: [u8; 12] = raw[49..61].try_into().unwrap();
        let signature = raw[61..125].to_vec();
        let ciphertext = raw[125..].to_vec();
        Ok(Self {
            version,
            sender_id,
            epoch,
            timestamp_ms,
            nonce,
            ciphertext,
            signature,
        })
    }
}

/// Per-sender bounded sliding anti-replay cache so one noisy sender cannot evict another's entries.
/// Expired senders are purged on overflow; active senders within the skew window are never evicted.
#[derive(Debug, Default)]
struct ReplayWindow {
    by_sender: HashMap<[u8; 32], SenderReplayState>,
}

#[derive(Debug)]
struct SenderReplayState {
    seen: HashMap<[u8; 12], i64>,
    order: VecDeque<[u8; 12]>,
    last_seen_ms: i64,
}

impl ReplayWindow {
    fn check_and_insert(&mut self, sender: [u8; 32], nonce: [u8; 12], now_ms: i64) -> Result<()> {
        if !self.by_sender.contains_key(&sender) {
            if self.by_sender.len() >= REPLAY_MAX_SENDERS {
                self.by_sender
                    .retain(|_, st| now_ms.abs_diff(st.last_seen_ms) <= MAX_CLOCK_SKEW_MS);
            }
            if self.by_sender.len() >= REPLAY_MAX_SENDERS {
                bail!("P2P anti-replay cache full for active senders");
            }
            self.by_sender.insert(
                sender,
                SenderReplayState {
                    seen: HashMap::new(),
                    order: VecDeque::new(),
                    last_seen_ms: now_ms,
                },
            );
        }
        let state = self.by_sender.get_mut(&sender).expect("sender inserted");
        state.last_seen_ms = now_ms;
        // Expire entries older than the replay window first.
        while let Some(front) = state.order.front() {
            if let Some(&ts) = state.seen.get(front) {
                if now_ms.abs_diff(ts) > MAX_CLOCK_SKEW_MS {
                    let old = state.order.pop_front().unwrap();
                    state.seen.remove(&old);
                    continue;
                }
            }
            break;
        }
        if state.seen.contains_key(&nonce) {
            bail!("replayed P2P envelope detected");
        }
        while state.order.len() >= REPLAY_MAX_PER_SENDER {
            if let Some(oldest) = state.order.pop_front() {
                state.seen.remove(&oldest);
            }
        }
        state.seen.insert(nonce, now_ms);
        state.order.push_back(nonce);
        Ok(())
    }
}

/// Per-node post-quantum & authenticated envelope engine.
pub struct CryptoEngine {
    signing_key: SecretKey,
    self_id: EndpointId,
    kem_dk: DecapsulationKey<MlKem1024>,
    kem_ek_bytes: Vec<u8>,
    kem_announcement: PqKeyAnnouncement,
    direct_replay: Mutex<ReplayWindow>,
    gossip_replay: Mutex<ReplayWindow>,
}

impl std::fmt::Debug for CryptoEngine {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("CryptoEngine")
            .field("self_id", &self.self_id)
            .field("kem_ek_len", &self.kem_ek_bytes.len())
            .finish()
    }
}

impl CryptoEngine {
    pub fn new(signing_key: SecretKey) -> Self {
        let self_id = signing_key.public();
        let (kem_dk, kem_ek) = MlKem1024::generate_keypair_from_rng(&mut rand::rng());
        let kem_ek_bytes = kem_ek.to_bytes().to_vec();
        let bind_hash = kem_bind_hash(self_id.as_bytes(), &kem_ek_bytes);
        let signature = signing_key.sign(&bind_hash).to_bytes().to_vec();
        let kem_announcement = PqKeyAnnouncement {
            version: PROTOCOL_VERSION,
            sender_id: *self_id.as_bytes(),
            kem_ek: kem_ek_bytes.clone(),
            signature,
        };
        Self {
            signing_key,
            self_id,
            kem_dk,
            kem_ek_bytes,
            kem_announcement,
            direct_replay: Mutex::new(ReplayWindow::default()),
            gossip_replay: Mutex::new(ReplayWindow::default()),
        }
    }

    pub fn key_announcement(&self) -> PqKeyAnnouncement {
        self.kem_announcement.clone()
    }

    /// Verifies a peer's signed ML-KEM-1024 public key announcement against `expected_peer`.
    pub fn verify_key_announcement(
        expected_peer: &EndpointId,
        ann: &PqKeyAnnouncement,
    ) -> Result<EncapsulationKey<MlKem1024>> {
        if ann.version != PROTOCOL_VERSION {
            bail!("unsupported PQ key version {}", ann.version);
        }
        if &ann.sender_id != expected_peer.as_bytes() {
            bail!("PQ key announcement sender mismatch");
        }
        let sig_bytes: [u8; 64] = ann
            .signature
            .as_slice()
            .try_into()
            .map_err(|_| anyhow!("invalid Ed25519 signature length"))?;
        let sig = Signature::from_bytes(&sig_bytes);
        let bind_hash = kem_bind_hash(&ann.sender_id, &ann.kem_ek);
        expected_peer
            .verify(&bind_hash, &sig)
            .context("PQ key announcement signature verification failed")?;

        let ek_arr = ann
            .kem_ek
            .as_slice()
            .try_into()
            .map_err(|_| anyhow!("invalid ML-KEM-1024 encapsulation key length"))?;
        EncapsulationKey::<MlKem1024>::new(&ek_arr)
            .map_err(|e| anyhow!("invalid ML-KEM-1024 encapsulation key: {e:?}"))
    }

    /// Seals `plaintext` for `recipient` using ML-KEM-1024 + BLAKE3 + AES-256-GCM + Ed25519 + bucket padding.
    pub fn seal_direct(
        &self,
        recipient: &EndpointId,
        recipient_ek: &EncapsulationKey<MlKem1024>,
        plaintext: &[u8],
    ) -> Result<PqDirectEnvelope> {
        let padded = pad_bucket(plaintext)?;
        let (kem_ct, kem_ss) = recipient_ek.encapsulate_with_rng(&mut rand::rng());
        let kem_ct_bytes = kem_ct.to_vec();
        let ss_bytes: Zeroizing<[u8; 32]> = Zeroizing::new(kem_ss.into());

        let mut nonce = [0u8; 12];
        rand::rng().fill_bytes(&mut nonce);
        let timestamp_ms = now_ms();

        let aad = direct_aad(
            self.self_id.as_bytes(),
            recipient.as_bytes(),
            timestamp_ms,
            &nonce,
            &kem_ct_bytes,
        );
        let aead_key = derive_direct_key(&ss_bytes, self.self_id.as_bytes(), recipient.as_bytes(), &nonce);
        let cipher = Aes256Gcm::new_from_slice(aead_key.as_slice())
            .map_err(|_| anyhow!("AES-256-GCM key init failed"))?;
        let ciphertext = cipher
            .encrypt(
                (&nonce).into(),
                Payload {
                    msg: &padded,
                    aad: &aad,
                },
            )
            .map_err(|_| anyhow!("AES-256-GCM direct encryption failed"))?;

        let sig_hash = direct_sig_hash(&aad, &ciphertext);
        let signature = self.signing_key.sign(&sig_hash).to_bytes().to_vec();

        Ok(PqDirectEnvelope {
            version: PROTOCOL_VERSION,
            sender_id: *self.self_id.as_bytes(),
            recipient_id: *recipient.as_bytes(),
            timestamp_ms,
            nonce,
            kem_ct: kem_ct_bytes,
            ciphertext,
            signature,
        })
    }

    /// Verifies and decrypts a direct PQ envelope from `expected_sender`.
    pub fn open_direct(
        &self,
        expected_sender: &EndpointId,
        env: &PqDirectEnvelope,
    ) -> std::result::Result<Vec<u8>, OpenDirectError> {
        if env.version != PROTOCOL_VERSION {
            return Err(OpenDirectError::Rejected(anyhow!(
                "unsupported PQ envelope version {}",
                env.version
            )));
        }
        if &env.sender_id != expected_sender.as_bytes() {
            return Err(OpenDirectError::Rejected(anyhow!(
                "direct envelope sender mismatch"
            )));
        }
        if &env.recipient_id != self.self_id.as_bytes() {
            return Err(OpenDirectError::Rejected(anyhow!(
                "direct envelope recipient mismatch"
            )));
        }
        let now = now_ms();
        if now.abs_diff(env.timestamp_ms) > MAX_CLOCK_SKEW_MS {
            return Err(OpenDirectError::Rejected(anyhow!(
                "direct envelope timestamp outside replay window"
            )));
        }

        let aad = direct_aad(
            &env.sender_id,
            &env.recipient_id,
            env.timestamp_ms,
            &env.nonce,
            &env.kem_ct,
        );
        let sig_bytes: [u8; 64] = env
            .signature
            .as_slice()
            .try_into()
            .map_err(|_| OpenDirectError::Rejected(anyhow!("invalid direct envelope signature length")))?;
        let sig = Signature::from_bytes(&sig_bytes);
        let sig_hash = direct_sig_hash(&aad, &env.ciphertext);
        expected_sender
            .verify(&sig_hash, &sig)
            .map_err(|e| OpenDirectError::Rejected(anyhow!("direct envelope Ed25519 signature verification failed: {e}")))?;

        {
            let mut replay = self.direct_replay.lock().expect("direct replay lock poisoned");
            replay
                .check_and_insert(env.sender_id, env.nonce, now)
                .map_err(OpenDirectError::Rejected)?;
        }

        let ct_arr = env
            .kem_ct
            .as_slice()
            .try_into()
            .map_err(|_| OpenDirectError::DecryptFailed(anyhow!("invalid ML-KEM-1024 ciphertext length")))?;
        let kem_ss = self.kem_dk.decapsulate(&ct_arr);
        let ss_bytes: Zeroizing<[u8; 32]> = Zeroizing::new(kem_ss.into());

        let aead_key = derive_direct_key(&ss_bytes, &env.sender_id, &env.recipient_id, &env.nonce);
        let cipher = Aes256Gcm::new_from_slice(aead_key.as_slice())
            .map_err(|_| OpenDirectError::DecryptFailed(anyhow!("AES-256-GCM key init failed")))?;
        let padded = cipher
            .decrypt(
                (&env.nonce).into(),
                Payload {
                    msg: &env.ciphertext,
                    aad: &aad,
                },
            )
            .map_err(|_| OpenDirectError::DecryptFailed(anyhow!("AES-256-GCM direct decryption failed")))?;

        unpad_bucket(&padded).map_err(OpenDirectError::Rejected)
    }

    /// Seals a gossip payload with 5-minute epoch-ratcheted AES-256-GCM + Ed25519 signature + bucket padding.
    pub fn seal_gossip(&self, topic: &TopicId, plaintext: &[u8]) -> Result<GossipSealedEnvelope> {
        let padded = pad_bucket(plaintext)?;
        let mut nonce = [0u8; 12];
        rand::rng().fill_bytes(&mut nonce);
        let timestamp_ms = now_ms();
        let epoch = (timestamp_ms / 1000) / GOSSIP_EPOCH_SECS;

        let aad = gossip_aad(topic.as_bytes(), self.self_id.as_bytes(), epoch, timestamp_ms, &nonce);
        let aead_key = derive_gossip_key(topic.as_bytes(), epoch, &nonce);
        let cipher = Aes256Gcm::new_from_slice(aead_key.as_slice())
            .map_err(|_| anyhow!("AES-256-GCM key init failed"))?;
        let ciphertext = cipher
            .encrypt(
                (&nonce).into(),
                Payload {
                    msg: &padded,
                    aad: &aad,
                },
            )
            .map_err(|_| anyhow!("AES-256-GCM gossip encryption failed"))?;

        let sig_hash = gossip_sig_hash(&aad, &ciphertext);
        let signature = self.signing_key.sign(&sig_hash).to_bytes().to_vec();

        Ok(GossipSealedEnvelope {
            version: PROTOCOL_VERSION,
            sender_id: *self.self_id.as_bytes(),
            epoch,
            timestamp_ms,
            nonce,
            ciphertext,
            signature,
        })
    }

    /// Verifies and decrypts a gossip envelope, returning `(verified_sender, plaintext)`.
    pub fn open_gossip(
        &self,
        topic: &TopicId,
        env: &GossipSealedEnvelope,
    ) -> Result<(EndpointId, Vec<u8>)> {
        if env.version != PROTOCOL_VERSION {
            bail!("unsupported gossip envelope version {}", env.version);
        }
        let sender = EndpointId::from_bytes(&env.sender_id)
            .context("invalid gossip envelope sender_id")?;
        let now = now_ms();
        if now.abs_diff(env.timestamp_ms) > MAX_CLOCK_SKEW_MS {
            bail!("gossip envelope timestamp outside replay window");
        }
        let current_epoch = (now / 1000) / GOSSIP_EPOCH_SECS;
        if current_epoch.abs_diff(env.epoch) > 1 {
            bail!("gossip envelope epoch out of window");
        }

        let aad = gossip_aad(topic.as_bytes(), &env.sender_id, env.epoch, env.timestamp_ms, &env.nonce);
        let sig_bytes: [u8; 64] = env
            .signature
            .as_slice()
            .try_into()
            .map_err(|_| anyhow!("invalid gossip signature length"))?;
        let sig = Signature::from_bytes(&sig_bytes);
        let sig_hash = gossip_sig_hash(&aad, &env.ciphertext);
        sender
            .verify(&sig_hash, &sig)
            .context("gossip envelope Ed25519 signature verification failed")?;

        {
            let mut replay = self.gossip_replay.lock().expect("gossip replay lock poisoned");
            replay.check_and_insert(env.sender_id, env.nonce, now)?;
        }

        let aead_key = derive_gossip_key(topic.as_bytes(), env.epoch, &env.nonce);
        let cipher = Aes256Gcm::new_from_slice(aead_key.as_slice())
            .map_err(|_| anyhow!("AES-256-GCM key init failed"))?;
        let padded = cipher
            .decrypt(
                (&env.nonce).into(),
                Payload {
                    msg: &env.ciphertext,
                    aad: &aad,
                },
            )
            .map_err(|_| anyhow!("AES-256-GCM gossip decryption failed"))?;

        let plaintext = unpad_bucket(&padded)?;
        Ok((sender, plaintext))
    }

    /// Verifies and decrypts a stored/synced gossip envelope without touching the live replay window.
    pub fn open_historical_gossip(
        &self,
        topic: &TopicId,
        env: &GossipSealedEnvelope,
        max_age_ms: u64,
    ) -> Result<(EndpointId, Vec<u8>)> {
        if env.version != PROTOCOL_VERSION {
            bail!("unsupported gossip envelope version {}", env.version);
        }
        let sender = EndpointId::from_bytes(&env.sender_id)
            .context("invalid gossip envelope sender_id")?;
        let now = now_ms();
        if env.timestamp_ms < 0 {
            bail!("historical gossip timestamp is negative");
        }
        if env.timestamp_ms > now.saturating_add(MAX_CLOCK_SKEW_MS as i64) {
            bail!("historical gossip timestamp is in the future");
        }
        if env.timestamp_ms < now && now.saturating_sub(env.timestamp_ms) as u64 > max_age_ms {
            bail!("historical gossip envelope expired");
        }
        let expected_epoch = (env.timestamp_ms / 1000) / GOSSIP_EPOCH_SECS;
        if env.epoch != expected_epoch {
            bail!("historical gossip epoch does not match timestamp");
        }

        let aad = gossip_aad(topic.as_bytes(), &env.sender_id, env.epoch, env.timestamp_ms, &env.nonce);
        let sig_bytes: [u8; 64] = env
            .signature
            .as_slice()
            .try_into()
            .map_err(|_| anyhow!("invalid gossip signature length"))?;
        let sig = Signature::from_bytes(&sig_bytes);
        let sig_hash = gossip_sig_hash(&aad, &env.ciphertext);
        sender
            .verify(&sig_hash, &sig)
            .context("historical gossip Ed25519 signature verification failed")?;

        let aead_key = derive_gossip_key(topic.as_bytes(), env.epoch, &env.nonce);
        let cipher = Aes256Gcm::new_from_slice(aead_key.as_slice())
            .map_err(|_| anyhow!("AES-256-GCM key init failed"))?;
        let padded = cipher
            .decrypt(
                (&env.nonce).into(),
                Payload {
                    msg: &env.ciphertext,
                    aad: &aad,
                },
            )
            .map_err(|_| anyhow!("AES-256-GCM historical gossip decryption failed"))?;

        let plaintext = unpad_bucket(&padded)?;
        Ok((sender, plaintext))
    }

    #[cfg(test)]
    pub fn seal_gossip_at_for_test(
        &self,
        topic: &TopicId,
        plaintext: &[u8],
        timestamp_ms: i64,
    ) -> Result<GossipSealedEnvelope> {
        let padded = pad_bucket(plaintext)?;
        let mut nonce = [0u8; 12];
        rand::rng().fill_bytes(&mut nonce);
        let epoch = (timestamp_ms / 1000) / GOSSIP_EPOCH_SECS;

        let aad = gossip_aad(topic.as_bytes(), self.self_id.as_bytes(), epoch, timestamp_ms, &nonce);
        let aead_key = derive_gossip_key(topic.as_bytes(), epoch, &nonce);
        let cipher = Aes256Gcm::new_from_slice(aead_key.as_slice())
            .map_err(|_| anyhow!("AES-256-GCM key init failed"))?;
        let ciphertext = cipher
            .encrypt(
                (&nonce).into(),
                Payload {
                    msg: &padded,
                    aad: &aad,
                },
            )
            .map_err(|_| anyhow!("AES-256-GCM gossip encryption failed"))?;
        let sig_hash = gossip_sig_hash(&aad, &ciphertext);
        let signature = self.signing_key.sign(&sig_hash).to_bytes().to_vec();
        Ok(GossipSealedEnvelope {
            version: PROTOCOL_VERSION,
            sender_id: *self.self_id.as_bytes(),
            epoch,
            timestamp_ms,
            nonce,
            ciphertext,
            signature,
        })
    }
}

fn now_ms() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_millis() as i64
}

fn pad_bucket(plaintext: &[u8]) -> Result<Vec<u8>> {
    let needed = 4usize
        .checked_add(plaintext.len())
        .ok_or_else(|| anyhow!("plaintext too large"))?;
    let target = BUCKETS
        .iter()
        .copied()
        .find(|&b| b >= needed)
        .ok_or_else(|| anyhow!("plaintext exceeds maximum 128 KiB padded bucket"))?;
    let mut out = vec![0u8; target];
    out[..4].copy_from_slice(&(plaintext.len() as u32).to_le_bytes());
    out[4..4 + plaintext.len()].copy_from_slice(plaintext);
    if target > needed {
        rand::rng().fill_bytes(&mut out[needed..]);
    }
    Ok(out)
}

fn unpad_bucket(padded: &[u8]) -> Result<Vec<u8>> {
    if padded.len() < 4 {
        bail!("padded payload too short");
    }
    let len = u32::from_le_bytes([padded[0], padded[1], padded[2], padded[3]]) as usize;
    if 4 + len > padded.len() {
        bail!("invalid padded payload length {len} > {}", padded.len() - 4);
    }
    Ok(padded[4..4 + len].to_vec())
}

fn kem_bind_hash(sender_id: &[u8; 32], kem_ek: &[u8]) -> [u8; 32] {
    let mut h = blake3::Hasher::new();
    h.update(KEM_BIND_CTX);
    h.update(&[PROTOCOL_VERSION]);
    h.update(sender_id);
    h.update(kem_ek);
    *h.finalize().as_bytes()
}

fn derive_direct_key(
    kem_ss: &[u8; 32],
    sender_id: &[u8; 32],
    recipient_id: &[u8; 32],
    nonce: &[u8; 12],
) -> Zeroizing<[u8; 32]> {
    let mut ikm = Zeroizing::new([0u8; 32 + 32 + 32 + 12]);
    ikm[0..32].copy_from_slice(kem_ss);
    ikm[32..64].copy_from_slice(sender_id);
    ikm[64..96].copy_from_slice(recipient_id);
    ikm[96..108].copy_from_slice(nonce);
    Zeroizing::new(blake3::derive_key(DIRECT_KEY_CTX, &ikm[..]))
}

fn direct_aad(
    sender_id: &[u8; 32],
    recipient_id: &[u8; 32],
    timestamp_ms: i64,
    nonce: &[u8; 12],
    kem_ct: &[u8],
) -> [u8; 32] {
    let mut h = blake3::Hasher::new();
    h.update(DIRECT_AAD_CTX);
    h.update(&[PROTOCOL_VERSION]);
    h.update(sender_id);
    h.update(recipient_id);
    h.update(&timestamp_ms.to_le_bytes());
    h.update(nonce);
    h.update(kem_ct);
    *h.finalize().as_bytes()
}

fn direct_sig_hash(aad: &[u8; 32], ciphertext: &[u8]) -> [u8; 32] {
    let mut h = blake3::Hasher::new();
    h.update(DIRECT_SIG_CTX);
    h.update(aad);
    h.update(ciphertext);
    *h.finalize().as_bytes()
}

fn derive_gossip_key(topic: &[u8; 32], epoch: i64, nonce: &[u8; 12]) -> Zeroizing<[u8; 32]> {
    let mut ikm = [0u8; 32 + 8 + 12];
    ikm[0..32].copy_from_slice(topic);
    ikm[32..40].copy_from_slice(&epoch.to_le_bytes());
    ikm[40..52].copy_from_slice(nonce);
    Zeroizing::new(blake3::derive_key(GOSSIP_KEY_CTX, &ikm))
}

fn gossip_aad(
    topic: &[u8; 32],
    sender_id: &[u8; 32],
    epoch: i64,
    timestamp_ms: i64,
    nonce: &[u8; 12],
) -> [u8; 32] {
    let mut h = blake3::Hasher::new();
    h.update(GOSSIP_AAD_CTX);
    h.update(&[PROTOCOL_VERSION]);
    h.update(topic);
    h.update(sender_id);
    h.update(&epoch.to_le_bytes());
    h.update(&timestamp_ms.to_le_bytes());
    h.update(nonce);
    *h.finalize().as_bytes()
}

fn gossip_sig_hash(aad: &[u8; 32], ciphertext: &[u8]) -> [u8; 32] {
    let mut h = blake3::Hasher::new();
    h.update(GOSSIP_SIG_CTX);
    h.update(aad);
    h.update(ciphertext);
    *h.finalize().as_bytes()
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::protocol::channel_topic;

    #[test]
    fn pq_direct_roundtrip_padding_tamper_and_replay() {
        let alice_sk = SecretKey::generate();
        let bob_sk = SecretKey::generate();
        let alice_id = alice_sk.public();
        let bob_id = bob_sk.public();

        let alice = CryptoEngine::new(alice_sk);
        let bob = CryptoEngine::new(bob_sk);

        let bob_ann = bob.key_announcement();
        let bob_ek = CryptoEngine::verify_key_announcement(&bob_id, &bob_ann)
            .expect("valid PQ key announcement");

        let msg = b"Babylonia PQ-v1 direct secret payload";
        let env = alice.seal_direct(&bob_id, &bob_ek, msg).expect("seal");
        // Ciphertext is padded to 256B bucket + 16B GCM tag = 272B
        assert_eq!(env.ciphertext.len(), 256 + 16);

        let opened = bob.open_direct(&alice_id, &env).expect("open");
        assert_eq!(opened, msg);

        // Replay must be rejected
        assert!(bob.open_direct(&alice_id, &env).is_err());

        // Tampered ciphertext must fail Ed25519 signature verification
        let mut tampered = alice.seal_direct(&bob_id, &bob_ek, msg).expect("seal 2");
        tampered.ciphertext[0] ^= 0xFF;
        assert!(bob.open_direct(&alice_id, &tampered).is_err());

        // Wrong expected sender must be rejected
        let env3 = alice.seal_direct(&bob_id, &bob_ek, msg).expect("seal 3");
        assert!(bob.open_direct(&bob_id, &env3).is_err());

        // Large 128 KiB bucket roundtrip (> 64 KiB plaintext for 3-player Relink room snapshots)
        let large_msg = vec![0x42u8; 90_000];
        let large_env = alice.seal_direct(&bob_id, &bob_ek, &large_msg).expect("seal 128k");
        assert_eq!(large_env.ciphertext.len(), 131_072 + 16);
        let large_opened = bob.open_direct(&alice_id, &large_env).expect("open 128k");
        assert_eq!(large_opened, large_msg);
    }

    #[test]
    fn gossip_sealed_roundtrip_tamper_and_replay() {
        let alice = CryptoEngine::new(SecretKey::generate());
        let bob = CryptoEngine::new(SecretKey::generate());
        let topic = channel_topic(1);

        let payload = b"{\"kind\":\"world_chat\",\"channel\":1}";
        let env = alice.seal_gossip(&topic, payload).expect("seal gossip");
        assert_eq!(env.ciphertext.len(), 256 + 16);

        let (sender, opened) = bob.open_gossip(&topic, &env).expect("open gossip");
        assert_eq!(sender, alice.self_id);
        assert_eq!(opened, payload);

        // Replay rejected
        assert!(bob.open_gossip(&topic, &env).is_err());

        // Wrong topic rejected
        let env2 = alice.seal_gossip(&topic, payload).expect("seal gossip 2");
        assert!(bob.open_gossip(&channel_topic(2), &env2).is_err());

        // Extreme i64::MIN timestamp must be cleanly rejected (no overflow panic or bypass)
        let mut extreme = alice.seal_gossip(&topic, payload).expect("seal gossip 3");
        extreme.timestamp_ms = i64::MIN;
        assert!(bob.open_gossip(&topic, &extreme).is_err());
        extreme.timestamp_ms = now_ms();
        extreme.epoch = i64::MIN;
        assert!(bob.open_gossip(&topic, &extreme).is_err());
    }

    #[test]
    fn replay_window_does_not_evict_active_senders() {
        let mut window = ReplayWindow::default();
        let now = 1_000_000i64;
        let leg_sender = [0xAAu8; 32];
        let leg_nonce = [0x01u8; 12];
        window
            .check_and_insert(leg_sender, leg_nonce, now)
            .expect("initial insert");
        for i in 1..REPLAY_MAX_SENDERS {
            let mut s = [0u8; 32];
            s[..8].copy_from_slice(&(i as u64).to_le_bytes());
            window
                .check_and_insert(s, [0x02u8; 12], now)
                .expect("fill active senders");
        }
        // New unknown sender while all slots are active must be rejected rather than evicting leg_sender.
        assert!(window.check_and_insert([0xFFu8; 32], [0x03u8; 12], now).is_err());
        // Original sender's nonce must still be rejected as a replay.
        assert!(window.check_and_insert(leg_sender, leg_nonce, now).is_err());
        // Once expired past MAX_CLOCK_SKEW_MS, new sender is admitted.
        assert!(window
            .check_and_insert([0xFFu8; 32], [0x03u8; 12], now + MAX_CLOCK_SKEW_MS as i64 + 1)
            .is_ok());
    }

    #[test]
    fn historical_gossip_verifies_signed_old_and_rejects_invalid() {
        let alice = CryptoEngine::new(SecretKey::generate());
        let bob = CryptoEngine::new(SecretKey::generate());
        let topic = channel_topic(1);
        let payload = b"{\"kind\":\"world_chat\",\"channel\":1}";
        let one_day_ms: u64 = 86_400 * 1000;
        let seven_days_ms: u64 = 7 * one_day_ms;

        // 1-day-old signed envelope succeeds and does not reject repeat reads.
        let old_ts = now_ms() - one_day_ms as i64;
        let env = alice
            .seal_gossip_at_for_test(&topic, payload, old_ts)
            .expect("seal old");
        let (sender, opened) = bob
            .open_historical_gossip(&topic, &env, seven_days_ms)
            .expect("open old");
        assert_eq!(sender, alice.self_id);
        assert_eq!(opened, payload);
        assert!(bob
            .open_historical_gossip(&topic, &env, seven_days_ms)
            .is_ok());

        // Forged ciphertext rejected.
        let mut forged = env.clone();
        forged.ciphertext[0] ^= 0xFF;
        assert!(bob
            .open_historical_gossip(&topic, &forged, seven_days_ms)
            .is_err());

        // Wrong topic rejected.
        assert!(bob
            .open_historical_gossip(&channel_topic(2), &env, seven_days_ms)
            .is_err());

        // Mismatched epoch rejected.
        let mut bad_epoch = env.clone();
        bad_epoch.epoch += 1;
        assert!(bob
            .open_historical_gossip(&topic, &bad_epoch, seven_days_ms)
            .is_err());

        // Slight future clock skew within MAX_CLOCK_SKEW_MS is accepted (no u64 wrap-around).
        let skew_env = alice
            .seal_gossip_at_for_test(&topic, payload, now_ms() + 60_000)
            .expect("seal near future");
        assert!(bob
            .open_historical_gossip(&topic, &skew_env, seven_days_ms)
            .is_ok());

        // Negative timestamp rejected.
        let neg_env = alice
            .seal_gossip_at_for_test(&topic, payload, -1_000)
            .expect("seal negative");
        assert!(bob
            .open_historical_gossip(&topic, &neg_env, seven_days_ms)
            .is_err());

        // Future timestamp beyond MAX_CLOCK_SKEW_MS rejected.
        let future_env = alice
            .seal_gossip_at_for_test(&topic, payload, now_ms() + MAX_CLOCK_SKEW_MS as i64 + 60_000)
            .expect("seal future");
        assert!(bob
            .open_historical_gossip(&topic, &future_env, seven_days_ms)
            .is_err());

        // Expired timestamp rejected.
        let expired_env = alice
            .seal_gossip_at_for_test(&topic, payload, now_ms() - (seven_days_ms as i64 + 60_000))
            .expect("seal expired");
        assert!(bob
            .open_historical_gossip(&topic, &expired_env, seven_days_ms)
            .is_err());
    }
}
