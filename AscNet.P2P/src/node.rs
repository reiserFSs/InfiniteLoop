use std::collections::{BTreeMap, BTreeSet, HashMap};
use std::path::PathBuf;
use std::sync::atomic::{AtomicU64, AtomicUsize, Ordering};
use std::sync::Arc;
use std::time::{Duration, Instant};

use anyhow::{anyhow, bail, Context, Result};
use bytes::Bytes;
use futures_lite::StreamExt;
use iroh::endpoint::{presets, Connection, ReadToEndError};
use iroh::protocol::{AcceptError, ProtocolHandler, Router};
use iroh::{Endpoint, EndpointAddr, EndpointId, SecretKey};
use iroh_gossip::{Event as GossipEvent, Gossip, GossipSender};
use tokio::sync::{broadcast, RwLock, Semaphore};
use tokio::task::JoinHandle;
use tracing::{debug, info, warn};

use crate::crypto::{
    CryptoEngine, GossipSealedEnvelope, OpenDirectError, PqDirectEnvelope, PqKeyAnnouncement,
    MAX_DIRECT_PLAINTEXT_BYTES,
};
use crate::fight::{FightManager, FightProtocol};
use crate::identity;
use crate::protocol::{
    bigworld_hub_topic, channel_topic, gossip_msg_id, guild_directory_topic, guild_dorm_topic,
    guild_topic, is_public_bigworld_hub, leaderboard_topic, relink_recruit_topic,
    synthetic_guild_id, synthetic_uid, BigWorldBehaviorPayload, BigWorldPeerState, BridgeEvent,
    ChatPayload, DirectWireMessage, DormPeerState, GossipWireMessage, GuildMemberStatsPayload,
    GuildSnapshot, GuildSummary, LeaderboardSnapshotItem, PeerProfile, PeerSummary,
    RelinkFightPeer, RelinkRecruitListing, ScoreEntry, WorldChatHistoryItem, DIRECT_ALPN,
    FIGHT_ALPN, MAX_WIRE_BYTES,
};
use ml_kem::{EncapsulationKey, MlKem1024};
use serde::{Deserialize, Serialize};

const MAX_CACHED_PEERS: usize = 2_048;
const MAX_JOINED_GUILD_TOPICS: usize = 16;
const MAX_PENDING_APPLIES: usize = 512;
/// As long as an answer may wait for this player to come back.
const PENDING_APPLY_TTL_SECS: i64 = 2 * crate::outbox::OUTBOX_TTL_SECS;
const DIRECT_RPC_TIMEOUT: Duration = Duration::from_secs(15);
const PROFILE_PROBE_TIMEOUT: Duration = Duration::from_secs(20);
const PROFILE_PROBE_COOLDOWN: Duration = Duration::from_secs(300);
const PROFILE_STALE_REFRESH: Duration = Duration::from_secs(600);
/// A peer that has gone does not say so. One not heard from is asked again after `PROFILE_STALE_REFRESH` and counts as
/// offline after this.
const ONLINE_TTL: Duration = Duration::from_secs(900);
const ONLINE_CHECKS_AT_ONCE: usize = 8;
const MAX_ONLINE_CHECK_GROUPS: usize = 8;
const PROFILE_UPDATED_AT_PERSIST_INTERVAL_SECS: i64 = 300;
const PROFILE_DUPLICATE_BROADCAST_TTL: Duration = Duration::from_secs(300);

#[derive(Debug)]
pub(crate) struct RetryableDirectError(pub anyhow::Error);

impl std::fmt::Display for RetryableDirectError {
    fn fmt(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(formatter, "{:#}", self.0)
    }
}

impl std::error::Error for RetryableDirectError {}

fn unix_now_secs() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_secs() as i64)
        .unwrap_or(0)
}

fn unix_now_ms() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_millis() as i64)
        .unwrap_or(0)
}

#[derive(Debug, Clone)]
struct CachedPeerProfile {
    profile: PeerProfile,
    updated_at: i64,
    persisted_at: i64,
    probed_at: Option<Instant>,
}

fn evict_one_profile(profiles: &mut BTreeMap<EndpointId, CachedPeerProfile>) {
    if let Some(oldest) = profiles
        .iter()
        .min_by_key(|(_, c)| (c.profile.is_meaningful(), c.updated_at))
        .map(|(k, _)| *k)
    {
        profiles.remove(&oldest);
    }
}
const DIRECTORY_REANNOUNCE_COOLDOWN: Duration = Duration::from_secs(10);
const MAX_BOOTSTRAP_PROBES_PER_CYCLE: usize = 16;
const MAX_CONCURRENT_PROFILE_PROBES: usize = 4;
const MIN_WORLD_CHANNEL: i32 = 1;
const MAX_WORLD_CHANNEL: i32 = 8;
const MAX_CHANNEL_HISTORY: usize = 50;
const HISTORY_MAX_AGE_MS: u64 = 7 * 86_400 * 1000;
const HISTORY_PROBE_COOLDOWN: Duration = Duration::from_secs(60);
const HISTORY_PROBE_TIMEOUT: Duration = Duration::from_secs(15);
const MAX_HISTORY_ENVELOPE_BYTES: usize = 8_192;
const MAX_HISTORY_RESPONSE_HEX_BYTES: usize = 50_000;
const MAX_HISTORY_PROBES_ON_JOIN: usize = 4;
const LEADERBOARD_MAX_AGE_MS: u64 = 14 * 86_400 * 1000;
const MAX_LEADERBOARD_ENTRIES: usize = 1_024;
// 16 KiB padded gossip bucket (16,384B) + 125B wire header + 16B GCM tag = 16,525B.
const MAX_LEADERBOARD_ENVELOPE_BYTES: usize = 16_640;
const MAX_LEADERBOARD_RESPONSE_HEX_BYTES: usize = 64_000;
const MAX_LEADERBOARD_SYNC_PAGES: usize = 64;
const LEADERBOARD_PROBE_COOLDOWN: Duration = Duration::from_secs(60);
const LEADERBOARD_PROBE_TIMEOUT: Duration = Duration::from_secs(30);
const LEADERBOARD_PAGE_TIMEOUT: Duration = Duration::from_secs(10);
const MAX_LEADERBOARD_PROBES_ON_JOIN: usize = 4;
const MAX_PENDING_SHOWCASE: usize = 64;
const SHOWCASE_LOCAL_TIMEOUT: Duration = Duration::from_secs(4);
const MAX_SHOWCASE_PAYLOAD_BYTES: usize = 60_000;
const SHOWCASE_ERROR_TRANSIENT: i32 = -1;
const MAX_BIGWORLD_PARTS: usize = 32;
const MAX_BIGWORLD_BEHAVIOR_FLOAT3: usize = 4;
const MAX_BIGWORLD_BEHAVIOR_INTS: usize = 8;
const MAX_BIGWORLD_BEHAVIOR_FLOATS: usize = 8;
const MAX_BIGWORLD_BEHAVIOR_STRINGS: usize = 4;
const MAX_BIGWORLD_BEHAVIOR_STRING_LEN: usize = 64;
const MAX_RELINK_ID_LEN: usize = 128;
const MAX_RELINK_ACTION_LEN: usize = 64;
const MAX_RELINK_FINAL_RANKING_PLAYERS: usize = 3;
const MAX_RELINK_FINISH_TIME_SECS: i32 = 86_400;
const RELINK_RECRUIT_REANNOUNCE_COOLDOWN: Duration = Duration::from_secs(5);
const RELINK_ROOM_PING_INTERVAL: Duration = Duration::from_secs(5);
const RELINK_ROOM_PING_TIMEOUT: Duration = Duration::from_secs(5);
const RELINK_ROOM_PING_MAX_MISSES: u8 = 3;
const MAX_WATCHED_RELINK_ROOMS: usize = 8;
const MAX_RELINK_PAYLOAD_BYTES: usize = MAX_DIRECT_PLAINTEXT_BYTES - 4_096;

fn is_finite_vec3(v: &[f32; 3]) -> bool {
    v[0].is_finite() && v[1].is_finite() && v[2].is_finite()
}

fn is_valid_bigworld_pose(state: &BigWorldPeerState) -> bool {
    state.x.is_finite()
        && state.y.is_finite()
        && state.z.is_finite()
        && state.qx.is_finite()
        && state.qy.is_finite()
        && state.qz.is_finite()
        && state.qw.is_finite()
        && state.pose_action_id >= 0
        && state.sit_pos.as_ref().is_none_or(is_finite_vec3)
        && state.sit_rot.as_ref().is_none_or(is_finite_vec3)
}

fn is_allowed_bigworld_behavior_type(behavior_type: i32) -> bool {
    // Allowlisted crash-safe visual ENpcBehaviorType values only: DoRideEnd(10), DoJump(11),
    // DoBehavior2ScriptEvent(33), DoSitDown(36), DoSitUp(37).
    // Excludes SetAnimatorLayer(13)/SetEquipAnimatorLayer(14) (unbounded client indexing),
    // SetDamageAttribSource(41), and all combat/camera/material/link behaviors.
    matches!(behavior_type, 10 | 11 | 33 | 36 | 37)
}

const BIGWORLD_PHOTO_POSE_MSG_TYPE: i32 = 9001;

fn is_valid_bigworld_behavior(b: &BigWorldBehaviorPayload) -> bool {
    if !is_allowed_bigworld_behavior_type(b.behavior_type) {
        return false;
    }
    if b.float3.len() > MAX_BIGWORLD_BEHAVIOR_FLOAT3
        || b.ints.len() > MAX_BIGWORLD_BEHAVIOR_INTS
        || b.floats.len() > MAX_BIGWORLD_BEHAVIOR_FLOATS
        || b.strings.len() > MAX_BIGWORLD_BEHAVIOR_STRINGS
    {
        return false;
    }
    let shape_ok = match b.behavior_type {
        10 | 37 => true,
        11 => !b.ints.is_empty(),
        33 => b.ints.len() == 3 && b.ints[0] > 0 && b.ints[1] == BIGWORLD_PHOTO_POSE_MSG_TYPE,
        36 => b.float3.len() >= 2,
        _ => false,
    };
    if !shape_ok {
        return false;
    }
    b.float3.iter().all(is_finite_vec3)
        && b.floats.iter().all(|f| f.is_finite())
        && b.strings.iter().all(|s| s.len() <= MAX_BIGWORLD_BEHAVIOR_STRING_LEN)
}

fn is_valid_showcase_section(section: &str) -> bool {
    matches!(
        section,
        "detail" | "characters" | "fashions" | "weapon_fashions" | "titles" | "character_info"
    )
}

#[derive(Debug, Clone)]
struct StoredChatEntry {
    msg_id: String,
    timestamp_ms: i64,
    from_peer: EndpointId,
    msg: ChatPayload,
    envelope_hex: String,
}

fn is_valid_world_channel(channel: i32) -> bool {
    (MIN_WORLD_CHANNEL..=MAX_WORLD_CHANNEL).contains(&channel)
}

fn is_slash_command(msg: &ChatPayload) -> bool {
    msg.msg_type == 1 && msg.content.trim_start_matches(['\r', '\n']).starts_with('/')
}

fn pack_channel_history_hex(entries: &[StoredChatEntry]) -> Vec<String> {
    let mut selected = Vec::new();
    let mut used_bytes = 0usize;
    for entry in entries.iter().rev() {
        // Reserve 3 bytes per element for JSON quotes + comma separator.
        let cost = entry.envelope_hex.len().saturating_add(3);
        if used_bytes.saturating_add(cost) > MAX_HISTORY_RESPONSE_HEX_BYTES {
            break;
        }
        used_bytes = used_bytes.saturating_add(cost);
        selected.push(entry.envelope_hex.clone());
    }
    selected.reverse();
    selected
}

type LeaderboardScoreKey = (String, i32, i32, EndpointId);

#[derive(Debug, Clone)]
struct StoredScoreEntry {
    from_peer: EndpointId,
    envelope_timestamp_ms: i64,
    entry: ScoreEntry,
    envelope_hex: String,
}

fn is_valid_score_entry(entry: &ScoreEntry) -> bool {
    if entry.board.is_empty()
        || entry.board.len() > 64
        || entry.score <= 0
        || entry.score > i32::MAX as i64
        || entry.character_ids.len() > 16
        || entry.arena_records.len() > 16
    {
        return false;
    }
    if !entry.arena_records.is_empty() {
        let mut seen_areas = std::collections::HashSet::with_capacity(entry.arena_records.len());
        let mut sum: i64 = 0;
        for rec in &entry.arena_records {
            if rec.area_id <= 0 || rec.point <= 0 || !seen_areas.insert(rec.area_id) {
                return false;
            }
            let Some(next) = sum.checked_add(rec.point as i64) else {
                return false;
            };
            sum = next;
        }
        if sum > entry.score {
            return false;
        }
    }
    let is_relink_board = entry.board.starts_with("relink_final_ranking");
    if is_relink_board {
        let Some(fr) = &entry.relink_final_ranking else {
            return false;
        };
        if fr.challenge_rank_id <= 0
            || entry.sub_key != fr.challenge_rank_id
            || fr.finish_time <= 0
            || fr.finish_time > MAX_RELINK_FINISH_TIME_SECS
            || fr.players.is_empty()
            || fr.players.len() > MAX_RELINK_FINAL_RANKING_PLAYERS
            || fr.member_key.len() > MAX_RELINK_ID_LEN
        {
            return false;
        }
        for p in &fr.players {
            if p.character_id <= 0 || p.name.len() > 64 || p.peer_id.len() > MAX_RELINK_ID_LEN {
                return false;
            }
        }
    } else if entry.relink_final_ranking.is_some() {
        return false;
    }
    true
}

fn is_leaderboard_envelope_fresh(envelope_timestamp_ms: i64, now_ms: i64) -> bool {
    let max_age = LEADERBOARD_MAX_AGE_MS as i64;
    envelope_timestamp_ms <= now_ms.saturating_add(300_000)
        && now_ms.saturating_sub(envelope_timestamp_ms) <= max_age
}

fn is_better_score_entry(prev: &StoredScoreEntry, next: &ScoreEntry, next_env_ts_ms: i64) -> bool {
    if next.score != prev.entry.score {
        return next.score > prev.entry.score;
    }
    if let (Some(prev_fr), Some(next_fr)) = (
        prev.entry.relink_final_ranking.as_ref(),
        next.relink_final_ranking.as_ref(),
    ) {
        if next_fr.finish_time != prev_fr.finish_time {
            return next_fr.finish_time < prev_fr.finish_time;
        }
    }
    if next.timestamp != prev.entry.timestamp {
        return next.timestamp < prev.entry.timestamp;
    }
    if prev.entry.arena_records.is_empty() && !next.arena_records.is_empty() {
        return true;
    }
    next_env_ts_ms > prev.envelope_timestamp_ms
        && next.arena_records.len() >= prev.entry.arena_records.len()
}

fn validate_relink_recruit_listing(from_peer: &EndpointId, listing: &RelinkRecruitListing) -> bool {
    !listing.room_id.is_empty()
        && listing.room_id.len() <= MAX_RELINK_ID_LEN
        && listing.world_id > 0
        && listing.host_peer_id == from_peer.to_string()
        && listing.preferred_levels.len() <= 32
        && (0..=3).contains(&listing.member_count)
        && (0..=3).contains(&listing.max_members)
        && listing.host_name.len() <= 64
}

fn parse_relink_json(payload_json: &str) -> Result<serde_json::Value> {
    let trimmed = payload_json.trim();
    if trimmed.is_empty() {
        return Ok(serde_json::Value::Null);
    }
    if trimmed.len() > MAX_RELINK_PAYLOAD_BYTES {
        bail!("relink payload_json exceeds MAX_RELINK_PAYLOAD_BYTES ({MAX_RELINK_PAYLOAD_BYTES})");
    }
    serde_json::from_str(trimmed).context("invalid relink payload_json")
}

fn relink_json_to_string(val: &serde_json::Value) -> String {
    if val.is_null() {
        String::new()
    } else {
        serde_json::to_string(val).unwrap_or_default()
    }
}

fn is_valid_relink_id(id: &str) -> bool {
    !id.is_empty() && id.len() <= MAX_RELINK_ID_LEN
}

fn pack_leaderboard_snapshot_page_hex(
    entries: &BTreeMap<LeaderboardScoreKey, StoredScoreEntry>,
    now_ms: i64,
    cursor: usize,
) -> (Vec<String>, Option<usize>) {
    let mut ordered: Vec<&StoredScoreEntry> = entries
        .values()
        .filter(|e| is_leaderboard_envelope_fresh(e.envelope_timestamp_ms, now_ms))
        .collect();
    ordered.sort_by(|a, b| {
        b.envelope_timestamp_ms
            .cmp(&a.envelope_timestamp_ms)
            .then_with(|| a.entry.board.cmp(&b.entry.board))
            .then_with(|| a.entry.bracket.cmp(&b.entry.bracket))
            .then_with(|| a.entry.sub_key.cmp(&b.entry.sub_key))
            .then_with(|| a.from_peer.cmp(&b.from_peer))
    });
    let mut selected = Vec::new();
    let mut used_bytes = 0usize;
    let mut idx = cursor.min(ordered.len());
    while idx < ordered.len() {
        // Reserve 3 bytes per element for JSON quotes + comma separator.
        let cost = ordered[idx].envelope_hex.len().saturating_add(3);
        if cost > MAX_LEADERBOARD_RESPONSE_HEX_BYTES {
            idx += 1;
            continue;
        }
        if !selected.is_empty() && used_bytes.saturating_add(cost) > MAX_LEADERBOARD_RESPONSE_HEX_BYTES
        {
            break;
        }
        used_bytes = used_bytes.saturating_add(cost);
        selected.push(ordered[idx].envelope_hex.clone());
        idx += 1;
    }
    let next_cursor = (idx < ordered.len()).then_some(idx);
    (selected, next_cursor)
}

fn pack_leaderboard_snapshot_hex(
    entries: &BTreeMap<LeaderboardScoreKey, StoredScoreEntry>,
    now_ms: i64,
) -> Vec<String> {
    pack_leaderboard_snapshot_page_hex(entries, now_ms, 0).0
}

fn guild_key_owned_by(guild_key: &str, peer: &EndpointId) -> bool {
    let Some((host_str, source_str)) = guild_key.split_once(':') else {
        return false;
    };
    host_str == peer.to_string() && source_str.parse::<u32>().is_ok_and(|id| id > 0)
}

fn validate_guild_summary(from_peer: &EndpointId, summary: &GuildSummary) -> bool {
    let host = from_peer.to_string();
    summary.source_guild_id > 0
        && summary.host_peer_id == host
        && summary.guild_key == format!("{host}:{}", summary.source_guild_id)
        && summary.guild_id == synthetic_guild_id(from_peer, summary.source_guild_id)
}

fn sanitize_log_name(name: &str) -> String {
    name.chars()
        .filter(|c| !c.is_control())
        .take(32)
        .collect()
}

fn write_len_prefixed(out: &mut Vec<u8>, bytes: &[u8]) -> Result<()> {
    let len = u32::try_from(bytes.len()).context("wire field length exceeds u32")?;
    out.extend_from_slice(&len.to_le_bytes());
    out.extend_from_slice(bytes);
    Ok(())
}

fn read_exact<'a>(cursor: &mut &'a [u8], len: usize) -> Result<&'a [u8]> {
    if cursor.len() < len {
        bail!("truncated direct frame");
    }
    let (head, tail) = cursor.split_at(len);
    *cursor = tail;
    Ok(head)
}

fn read_len_prefixed(cursor: &mut &[u8]) -> Result<Vec<u8>> {
    let len_bytes: [u8; 4] = read_exact(cursor, 4)?.try_into().unwrap();
    let len = u32::from_le_bytes(len_bytes) as usize;
    if len > MAX_WIRE_BYTES {
        bail!("direct frame field exceeds MAX_WIRE_BYTES");
    }
    Ok(read_exact(cursor, len)?.to_vec())
}

fn encode_key_ann(out: &mut Vec<u8>, ann: &PqKeyAnnouncement) -> Result<()> {
    out.push(ann.version);
    out.extend_from_slice(&ann.sender_id);
    write_len_prefixed(out, &ann.kem_ek)?;
    write_len_prefixed(out, &ann.signature)?;
    Ok(())
}

fn decode_key_ann(cursor: &mut &[u8]) -> Result<PqKeyAnnouncement> {
    let version = read_exact(cursor, 1)?[0];
    let sender_id: [u8; 32] = read_exact(cursor, 32)?.try_into().unwrap();
    let kem_ek = read_len_prefixed(cursor)?;
    let signature = read_len_prefixed(cursor)?;
    Ok(PqKeyAnnouncement {
        version,
        sender_id,
        kem_ek,
        signature,
    })
}

/// Babylonia-PQ-v1 outer frame on direct QUIC streams.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(tag = "frame", rename_all = "snake_case")]
enum DirectFrame {
    PqKeyExchange {
        ann: PqKeyAnnouncement,
    },
    Sealed {
        env: PqDirectEnvelope,
    },
    RekeyRequired {
        ann: PqKeyAnnouncement,
    },
}

impl DirectFrame {
    /// Compact binary wire framing so max-bucket 65,536B envelopes stay well below `MAX_WIRE_BYTES`.
    fn to_wire_bytes(&self) -> Result<Vec<u8>> {
        let mut out = Vec::new();
        match self {
            Self::PqKeyExchange { ann } => {
                out.push(1);
                encode_key_ann(&mut out, ann)?;
            }
            Self::RekeyRequired { ann } => {
                out.push(2);
                encode_key_ann(&mut out, ann)?;
            }
            Self::Sealed { env } => {
                out.push(3);
                out.push(env.version);
                out.extend_from_slice(&env.sender_id);
                out.extend_from_slice(&env.recipient_id);
                out.extend_from_slice(&env.timestamp_ms.to_le_bytes());
                out.extend_from_slice(&env.nonce);
                write_len_prefixed(&mut out, &env.kem_ct)?;
                write_len_prefixed(&mut out, &env.ciphertext)?;
                write_len_prefixed(&mut out, &env.signature)?;
            }
        }
        Ok(out)
    }

    fn from_wire_bytes(raw: &[u8]) -> Result<Self> {
        let mut cursor = raw;
        let tag = read_exact(&mut cursor, 1)?[0];
        let frame = match tag {
            1 => Self::PqKeyExchange {
                ann: decode_key_ann(&mut cursor)?,
            },
            2 => Self::RekeyRequired {
                ann: decode_key_ann(&mut cursor)?,
            },
            3 => {
                let version = read_exact(&mut cursor, 1)?[0];
                let sender_id: [u8; 32] = read_exact(&mut cursor, 32)?.try_into().unwrap();
                let recipient_id: [u8; 32] = read_exact(&mut cursor, 32)?.try_into().unwrap();
                let timestamp_ms = i64::from_le_bytes(read_exact(&mut cursor, 8)?.try_into().unwrap());
                let nonce: [u8; 12] = read_exact(&mut cursor, 12)?.try_into().unwrap();
                let kem_ct = read_len_prefixed(&mut cursor)?;
                let ciphertext = read_len_prefixed(&mut cursor)?;
                let signature = read_len_prefixed(&mut cursor)?;
                Self::Sealed {
                    env: PqDirectEnvelope {
                        version,
                        sender_id,
                        recipient_id,
                        timestamp_ms,
                        nonce,
                        kem_ct,
                        ciphertext,
                        signature,
                    },
                }
            }
            other => bail!("unknown direct frame tag: {other}"),
        };
        if !cursor.is_empty() {
            bail!("trailing bytes in direct frame");
        }
        Ok(frame)
    }
}

struct ActiveChannel {
    sender: GossipSender,
    task: JoinHandle<()>,
}

struct SharedState {
    inbox: Option<crate::inbox::Inbox>,
    legacy_bridge_clients: AtomicUsize,
    data_dir: Option<PathBuf>,
    crypto: Arc<CryptoEngine>,
    peer_kem_keys: RwLock<HashMap<EndpointId, (EncapsulationKey<MlKem1024>, Instant)>>,
    local_profile: RwLock<PeerProfile>,
    profile_persist_lock: tokio::sync::Mutex<()>,
    last_profile_broadcast: RwLock<HashMap<i32, (PeerProfile, Instant)>>,
    local_hosted_guild: RwLock<Option<GuildSummary>>,
    last_directory_announce: RwLock<Option<Instant>>,
    local_relink_recruit: RwLock<Option<RelinkRecruitListing>>,
    last_relink_recruit_announce: RwLock<Option<Instant>>,
    known_guilds: RwLock<HashMap<String, (GuildSummary, Instant)>>,
    saved_peers: RwLock<BTreeSet<EndpointId>>,
    bootstrap_peers: RwLock<BTreeSet<EndpointId>>,
    peer_profiles: RwLock<BTreeMap<EndpointId, CachedPeerProfile>>,
    peer_profiles_persist_lock: tokio::sync::Mutex<()>,
    online_peers: RwLock<HashMap<EndpointId, Instant>>,
    profile_probe_attempts: RwLock<HashMap<EndpointId, Instant>>,
    history_probe_attempts: RwLock<HashMap<(EndpointId, i32), Instant>>,
    channel_history: RwLock<BTreeMap<i32, Vec<StoredChatEntry>>>,
    history_persist_lock: tokio::sync::Mutex<()>,
    leaderboard_probe_attempts: RwLock<HashMap<EndpointId, Instant>>,
    leaderboard_scores: RwLock<BTreeMap<LeaderboardScoreKey, StoredScoreEntry>>,
    leaderboard_persist_lock: tokio::sync::Mutex<()>,
    leaderboard_probe_slots: Arc<Semaphore>,
    probe_slots: Arc<Semaphore>,
    pending_friend_applies: RwLock<HashMap<EndpointId, i64>>,
    pending_mentor_applies: RwLock<HashMap<EndpointId, i64>>,
    pending_showcase_replies: RwLock<HashMap<String, tokio::sync::oneshot::Sender<(i32, String)>>>,
    showcase_seq: AtomicU64,
    events: broadcast::Sender<BridgeEvent>,
}

struct LegacyBridge<'a>(&'a AtomicUsize);

impl Drop for LegacyBridge<'_> {
    fn drop(&mut self) {
        self.0.fetch_sub(1, Ordering::Relaxed);
    }
}

impl SharedState {
    async fn insert_profile(&self, id: EndpointId, profile: PeerProfile) {
        let now = Instant::now();
        let now_unix = unix_now_secs();
        let should_persist = {
            let mut profiles = self.peer_profiles.write().await;
            if !profile.is_meaningful() {
                if profiles.get(&id).is_some_and(|c| c.profile.is_meaningful()) {
                    return;
                }
                if profiles.len() >= MAX_CACHED_PEERS && !profiles.contains_key(&id) {
                    evict_one_profile(&mut profiles);
                }
                profiles.insert(
                    id,
                    CachedPeerProfile {
                        profile,
                        updated_at: now_unix,
                        persisted_at: 0,
                        probed_at: None,
                    },
                );
                false
            } else {
                let (should_persist, persisted_at) = match profiles.get(&id) {
                    Some(c)
                        if c.profile == profile
                            && now_unix.saturating_sub(c.persisted_at)
                                < PROFILE_UPDATED_AT_PERSIST_INTERVAL_SECS =>
                    {
                        (false, c.persisted_at)
                    }
                    _ => (true, now_unix),
                };
                if profiles.len() >= MAX_CACHED_PEERS && !profiles.contains_key(&id) {
                    evict_one_profile(&mut profiles);
                }
                profiles.insert(
                    id,
                    CachedPeerProfile {
                        profile,
                        updated_at: now_unix,
                        persisted_at,
                        probed_at: Some(now),
                    },
                );
                should_persist
            }
        };
        if should_persist {
            self.persist_peer_profiles().await;
        }
    }

    async fn insert_profile_if_absent(&self, id: EndpointId, profile: PeerProfile, updated_at: i64) -> bool {
        if !profile.is_meaningful() {
            return false;
        }
        let mut profiles = self.peer_profiles.write().await;
        if profiles.get(&id).is_some_and(|c| c.profile.is_meaningful()) {
            return false;
        }
        if profiles.len() >= MAX_CACHED_PEERS && !profiles.contains_key(&id) {
            evict_one_profile(&mut profiles);
        }
        let ts = updated_at.max(0);
        profiles.insert(
            id,
            CachedPeerProfile {
                profile,
                updated_at: ts,
                persisted_at: ts,
                probed_at: None,
            },
        );
        true
    }

    async fn mark_online(&self, id: EndpointId) -> bool {
        let now = Instant::now();
        let is_new = {
            let mut online = self.online_peers.write().await;
            let is_new = !online.contains_key(&id);
            if is_new && online.len() >= MAX_CACHED_PEERS {
                if let Some(oldest) = online.iter().min_by_key(|(_, ts)| **ts).map(|(k, _)| *k) {
                    online.remove(&oldest);
                }
            }
            online.insert(id, now);
            is_new
        };
        if is_new {
            self.announce_presence(id, true).await;
        }
        is_new
    }

    /// Tells the game server that a peer it already knows came or went.
    async fn announce_presence(&self, id: EndpointId, online: bool) {
        let known = self
            .peer_profiles
            .read()
            .await
            .get(&id)
            .filter(|c| c.profile.is_meaningful())
            .map(|c| c.profile.clone());
        if let Some(profile) = known {
            let _ = self.events.send(BridgeEvent::PeerProfile {
                peer_id: id.to_string(),
                uid: synthetic_uid(&id),
                online,
                profile,
            });
        }
    }

    /// Drops the peers not heard from for `ttl` from the online list.
    async fn expire_online(&self, ttl: Duration) {
        let now = Instant::now();
        let mut gone = Vec::new();
        self.online_peers.write().await.retain(|id, seen| {
            let keep = now.saturating_duration_since(*seen) < ttl;
            if !keep {
                gone.push(*id);
            }
            keep
        });
        for id in gone {
            debug!("peer is offline: {id}");
            self.announce_presence(id, false).await;
            let _ = self.events.send(BridgeEvent::PeerDisconnected {
                peer_id: id.to_string(),
                uid: synthetic_uid(&id),
                reason: "online_timeout".to_string(),
            });
        }
    }

    /// The online peers not heard from for `quiet`, longest silence first.
    async fn quiet_peers(&self, quiet: Duration) -> Vec<EndpointId> {
        let now = Instant::now();
        let mut found: Vec<(Instant, EndpointId)> = self
            .online_peers
            .read()
            .await
            .iter()
            .filter(|(_, seen)| now.saturating_duration_since(**seen) >= quiet)
            .map(|(id, seen)| (*seen, *id))
            .collect();
        found.sort();
        found.into_iter().map(|(_, id)| id).collect()
    }

    async fn try_claim_profile_probe(&self, id: EndpointId) -> bool {
        let now = Instant::now();
        if self
            .peer_profiles
            .read()
            .await
            .get(&id)
            .is_some_and(|c| {
                c.profile.is_meaningful()
                    && c.probed_at
                        .is_some_and(|ts| now.saturating_duration_since(ts) < PROFILE_STALE_REFRESH)
            })
        {
            return false;
        }
        let mut attempts = self.profile_probe_attempts.write().await;
        if attempts
            .get(&id)
            .is_some_and(|ts| now.saturating_duration_since(*ts) < PROFILE_PROBE_COOLDOWN)
        {
            return false;
        }
        attempts.retain(|_, ts| now.saturating_duration_since(*ts) < PROFILE_PROBE_COOLDOWN);
        if attempts.len() >= MAX_CACHED_PEERS && !attempts.contains_key(&id) {
            if let Some(oldest) = attempts.iter().min_by_key(|(_, ts)| **ts).map(|(k, _)| *k) {
                attempts.remove(&oldest);
            }
        }
        attempts.insert(id, now);
        true
    }

    async fn update_known_guild(&self, summary: GuildSummary) {
        let now = Instant::now();
        let mut guilds = self.known_guilds.write().await;
        if !summary.active {
            guilds.remove(&summary.guild_key);
            return;
        }
        if guilds.len() >= MAX_CACHED_PEERS && !guilds.contains_key(&summary.guild_key) {
            if let Some(oldest) = guilds
                .iter()
                .min_by_key(|(_, (_, ts))| *ts)
                .map(|(k, _)| k.clone())
            {
                guilds.remove(&oldest);
            }
        }
        guilds.insert(summary.guild_key.clone(), (summary, now));
    }

    async fn try_claim_history_probe(&self, id: EndpointId, channel: i32) -> bool {
        let now = Instant::now();
        let key = (id, channel);
        let mut attempts = self.history_probe_attempts.write().await;
        if attempts
            .get(&key)
            .is_some_and(|ts| now.saturating_duration_since(*ts) < HISTORY_PROBE_COOLDOWN)
        {
            return false;
        }
        attempts.retain(|_, ts| now.saturating_duration_since(*ts) < HISTORY_PROBE_COOLDOWN);
        if attempts.len() >= MAX_CACHED_PEERS && !attempts.contains_key(&key) {
            if let Some(oldest) = attempts.iter().min_by_key(|(_, ts)| **ts).map(|(k, _)| *k) {
                attempts.remove(&oldest);
            }
        }
        attempts.insert(key, now);
        true
    }

    async fn try_claim_leaderboard_probe(&self, id: EndpointId) -> bool {
        let now = Instant::now();
        let mut attempts = self.leaderboard_probe_attempts.write().await;
        if attempts
            .get(&id)
            .is_some_and(|ts| now.saturating_duration_since(*ts) < LEADERBOARD_PROBE_COOLDOWN)
        {
            return false;
        }
        attempts.retain(|_, ts| now.saturating_duration_since(*ts) < LEADERBOARD_PROBE_COOLDOWN);
        if attempts.len() >= MAX_CACHED_PEERS && !attempts.contains_key(&id) {
            if let Some(oldest) = attempts.iter().min_by_key(|(_, ts)| **ts).map(|(k, _)| *k) {
                attempts.remove(&oldest);
            }
        }
        attempts.insert(id, now);
        true
    }

    async fn persist_local_profile(&self) {
        let Some(dir) = self.data_dir.clone() else {
            return;
        };
        // Snapshot after acquiring the persist lock so concurrent updates cannot overwrite a newer profile.
        let _persist_guard = self.profile_persist_lock.lock().await;
        let snapshot = self.local_profile.read().await.clone();
        if !snapshot.is_meaningful() {
            return;
        }
        match tokio::task::spawn_blocking(move || identity::save_local_profile(&dir, &snapshot)).await {
            Ok(Ok(())) => {}
            Ok(Err(err)) => warn!("failed to persist P2P local profile: {err:#}"),
            Err(err) => warn!("failed to join P2P local profile persist task: {err}"),
        }
    }

    async fn persist_peer_profiles(&self) {
        let Some(dir) = self.data_dir.clone() else {
            return;
        };
        // Snapshot after acquiring the persist lock so concurrent updates cannot overwrite a newer cache.
        let _persist_guard = self.peer_profiles_persist_lock.lock().await;
        let snapshot: BTreeMap<EndpointId, identity::StoredPeerProfile> = {
            let guard = self.peer_profiles.read().await;
            guard
                .iter()
                .filter(|(_, c)| c.profile.is_meaningful())
                .map(|(&id, c)| {
                    (
                        id,
                        identity::StoredPeerProfile {
                            profile: c.profile.clone(),
                            updated_at: c.updated_at.max(0),
                        },
                    )
                })
                .collect()
        };
        match tokio::task::spawn_blocking(move || identity::save_peer_profiles(&dir, &snapshot)).await {
            Ok(Ok(())) => {}
            Ok(Err(err)) => warn!("failed to persist P2P peer profiles: {err:#}"),
            Err(err) => warn!("failed to join P2P peer profiles persist task: {err}"),
        }
    }

    async fn persist_channel_history(&self) {
        let Some(dir) = self.data_dir.clone() else {
            return;
        };
        // Serialize snapshot + atomic temp-file write so concurrent tasks cannot race on chat_history.json.tmp.
        let _persist_guard = self.history_persist_lock.lock().await;
        let encoded: BTreeMap<i32, Vec<String>> = {
            let guard = self.channel_history.read().await;
            guard
                .iter()
                .filter(|(_, entries)| !entries.is_empty())
                .map(|(&ch, entries)| {
                    (
                        ch,
                        entries.iter().map(|e| e.envelope_hex.clone()).collect(),
                    )
                })
                .collect()
        };
        match tokio::task::spawn_blocking(move || identity::save_chat_history(&dir, &encoded)).await {
            Ok(Ok(())) => {}
            Ok(Err(err)) => warn!("failed to persist P2P chat history: {err:#}"),
            Err(err) => warn!("failed to join P2P chat history persist task: {err}"),
        }
    }

    async fn record_channel_envelope(
        &self,
        channel: i32,
        env: &GossipSealedEnvelope,
        from_peer: EndpointId,
        msg: ChatPayload,
        persist: bool,
    ) -> Option<WorldChatHistoryItem> {
        if !is_valid_world_channel(channel) || is_slash_command(&msg) {
            return None;
        }
        let wire = env.to_wire_bytes().ok()?;
        if wire.len() > MAX_HISTORY_ENVELOPE_BYTES {
            return None;
        }
        let msg_id = gossip_msg_id(&env.sender_id, env.timestamp_ms, &env.nonce);
        let envelope_hex = hex::encode(&wire);
        let inserted = {
            let mut guard = self.channel_history.write().await;
            let entries = guard.entry(channel).or_default();
            if entries.iter().any(|e| e.msg_id == msg_id) {
                return None;
            }
            entries.push(StoredChatEntry {
                msg_id: msg_id.clone(),
                timestamp_ms: env.timestamp_ms,
                from_peer,
                msg: msg.clone(),
                envelope_hex,
            });
            entries.sort_by(|a, b| a.timestamp_ms.cmp(&b.timestamp_ms).then_with(|| a.msg_id.cmp(&b.msg_id)));
            if entries.len() > MAX_CHANNEL_HISTORY {
                let excess = entries.len() - MAX_CHANNEL_HISTORY;
                entries.drain(0..excess);
            }
            entries.iter().any(|e| e.msg_id == msg_id)
        };
        if !inserted {
            return None;
        }
        if persist {
            self.persist_channel_history().await;
        }
        Some(WorldChatHistoryItem {
            from_peer: from_peer.to_string(),
            from_uid: synthetic_uid(&from_peer),
            msg_id,
            msg,
        })
    }

    async fn channel_history_items(&self, channel: Option<i32>) -> Vec<(i32, Vec<WorldChatHistoryItem>)> {
        let guard = self.channel_history.read().await;
        let to_items = |entries: &Vec<StoredChatEntry>| -> Vec<WorldChatHistoryItem> {
            entries
                .iter()
                .map(|e| WorldChatHistoryItem {
                    from_peer: e.from_peer.to_string(),
                    from_uid: synthetic_uid(&e.from_peer),
                    msg_id: e.msg_id.clone(),
                    msg: e.msg.clone(),
                })
                .collect()
        };
        match channel {
            Some(ch) => guard
                .get(&ch)
                .filter(|entries| !entries.is_empty())
                .map(|entries| vec![(ch, to_items(entries))])
                .unwrap_or_default(),
            None => guard
                .iter()
                .filter(|(_, entries)| !entries.is_empty())
                .map(|(&ch, entries)| (ch, to_items(entries)))
                .collect(),
        }
    }

    async fn persist_leaderboard_scores(&self) {
        let Some(dir) = self.data_dir.clone() else {
            return;
        };
        let _persist_guard = self.leaderboard_persist_lock.lock().await;
        let now_ms = unix_now_ms();
        let encoded: Vec<String> = {
            let guard = self.leaderboard_scores.read().await;
            guard
                .values()
                .filter(|e| is_leaderboard_envelope_fresh(e.envelope_timestamp_ms, now_ms))
                .map(|e| e.envelope_hex.clone())
                .collect()
        };
        match tokio::task::spawn_blocking(move || identity::save_leaderboard_scores(&dir, &encoded)).await {
            Ok(Ok(())) => {}
            Ok(Err(err)) => warn!("failed to persist P2P leaderboard scores: {err:#}"),
            Err(err) => warn!("failed to join P2P leaderboard scores persist task: {err}"),
        }
    }

    async fn record_score_envelope(
        &self,
        env: &GossipSealedEnvelope,
        from_peer: EndpointId,
        entry: ScoreEntry,
        persist: bool,
    ) -> bool {
        if !is_valid_score_entry(&entry) {
            return false;
        }
        let Ok(wire) = env.to_wire_bytes() else {
            return false;
        };
        if wire.len() > MAX_LEADERBOARD_ENVELOPE_BYTES {
            return false;
        }
        let envelope_hex = hex::encode(&wire);
        let key: LeaderboardScoreKey = (entry.board.clone(), entry.bracket, entry.sub_key, from_peer);
        let updated = {
            let mut guard = self.leaderboard_scores.write().await;
            if let Some(prev) = guard.get(&key) {
                if !is_better_score_entry(prev, &entry, env.timestamp_ms) {
                    return false;
                }
            } else if guard.len() >= MAX_LEADERBOARD_ENTRIES {
                let oldest = guard
                    .iter()
                    .min_by_key(|(_, e)| e.envelope_timestamp_ms)
                    .map(|(k, e)| (k.clone(), e.envelope_timestamp_ms));
                if let Some((oldest_key, oldest_ts)) = oldest {
                    if env.timestamp_ms < oldest_ts {
                        return false;
                    }
                    guard.remove(&oldest_key);
                }
            }
            guard.insert(
                key,
                StoredScoreEntry {
                    from_peer,
                    envelope_timestamp_ms: env.timestamp_ms,
                    entry,
                    envelope_hex,
                },
            );
            true
        };
        if updated && persist {
            self.persist_leaderboard_scores().await;
        }
        updated
    }

    async fn leaderboard_remote_snapshot(&self, self_id: EndpointId) -> Vec<(String, u32, ScoreEntry)> {
        let now_ms = unix_now_ms();
        let guard = self.leaderboard_scores.read().await;
        guard
            .values()
            .filter(|e| {
                e.from_peer != self_id
                    && is_leaderboard_envelope_fresh(e.envelope_timestamp_ms, now_ms)
            })
            .map(|e| (e.from_peer.to_string(), synthetic_uid(&e.from_peer), e.entry.clone()))
            .collect()
    }

    async fn insert_kem_key(&self, id: EndpointId, ek: EncapsulationKey<MlKem1024>) {
        let now = Instant::now();
        let mut keys = self.peer_kem_keys.write().await;
        if keys.len() >= MAX_CACHED_PEERS && !keys.contains_key(&id) {
            if let Some(oldest) = keys
                .iter()
                .min_by_key(|(_, (_, ts))| *ts)
                .map(|(k, _)| *k)
            {
                keys.remove(&oldest);
            }
        }
        keys.insert(id, (ek, now));
    }

    async fn record_pending(&self, map: &RwLock<HashMap<EndpointId, i64>>, id: EndpointId) {
        let now = crate::outbox::unix_now();
        let mut guard = map.write().await;
        guard.retain(|_, at| now - *at <= PENDING_APPLY_TTL_SECS);
        if guard.len() >= MAX_PENDING_APPLIES && !guard.contains_key(&id) {
            if let Some(oldest) = guard.iter().min_by_key(|(_, at)| **at).map(|(k, _)| *k) {
                guard.remove(&oldest);
            }
        }
        guard.insert(id, now);
        drop(guard);
        self.save_pending_applies().await;
    }

    fn receive_delivery(&self, event: BridgeEvent) -> DirectWireMessage {
        if self.legacy_bridge_clients.load(Ordering::Relaxed) != 0 {
            match self.events.send(event) {
                Ok(_) => return DirectWireMessage::Ack,
                Err(err) => return self.store_delivery(err.0),
            }
        }
        self.store_delivery(event)
    }

    fn store_delivery(&self, event: BridgeEvent) -> DirectWireMessage {
        match &self.inbox {
            Some(inbox) => {
                if let Err(err) = inbox.push(event) {
                    warn!("could not store inbound P2P delivery: {err:#}");
                    return DirectWireMessage::RetryLater;
                }
                let _ = self.events.send(BridgeEvent::InboundReady);
            }
            None => { let _ = self.events.send(event); }
        }
        DirectWireMessage::Ack
    }

    async fn receive_application_reply(
        &self, map: &RwLock<HashMap<EndpointId, i64>>, id: &EndpointId, event: BridgeEvent,
    ) -> (DirectWireMessage, bool) {
        let now = crate::outbox::unix_now();
        let mut pending = map.write().await;
        let Some(&asked_at) = pending.get(id) else { return (DirectWireMessage::Ack, false); };
        let valid = now - asked_at <= PENDING_APPLY_TTL_SECS;
        let reply = if valid { self.receive_delivery(event) } else { DirectWireMessage::Ack };
        if !matches!(reply, DirectWireMessage::Ack) {
            return (reply, false);
        }
        pending.remove(id);
        drop(pending);
        self.save_pending_applies().await;
        (reply, valid)
    }

    async fn save_pending_applies(&self) {
        let Some(dir) = &self.data_dir else {
            return;
        };
        let friend = self.pending_friend_applies.write().await;
        let mentor = self.pending_mentor_applies.write().await;
        if let Err(err) = identity::save_pending_applies(dir, &friend, &mentor) {
            warn!("failed to save pending applies: {err:#}");
        }
    }
}

impl std::fmt::Debug for SharedState {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("SharedState")
            .field("data_dir", &self.data_dir)
            .field("crypto", &self.crypto)
            .finish()
    }
}

#[derive(Debug, Clone)]
struct DirectProtocol {
    state: Arc<SharedState>,
}

impl ProtocolHandler for DirectProtocol {
    async fn accept(&self, connection: Connection) -> Result<(), AcceptError> {
        let remote_id = connection.remote_id();
        self.state.mark_online(remote_id).await;
        let (mut send, mut recv) = tokio::time::timeout(
            DIRECT_RPC_TIMEOUT,
            connection.accept_bi(),
        )
        .await
        .map_err(|_| AcceptError::from_err(std::io::Error::new(std::io::ErrorKind::TimedOut, "accept_bi timeout")))??;
        let raw = tokio::time::timeout(
            DIRECT_RPC_TIMEOUT,
            recv.read_to_end(MAX_WIRE_BYTES),
        )
        .await
        .map_err(|_| AcceptError::from_err(std::io::Error::new(std::io::ErrorKind::TimedOut, "read timeout")))?
        .map_err(AcceptError::from_err)?;
        let frame = DirectFrame::from_wire_bytes(&raw)
            .map_err(|e| AcceptError::from_err(std::io::Error::other(e.to_string())))?;
        let reply_frame = match frame {
            DirectFrame::PqKeyExchange { ann } => {
                let ek = CryptoEngine::verify_key_announcement(&remote_id, &ann)
                    .map_err(|e| AcceptError::from_err(std::io::Error::other(e.to_string())))?;
                self.state.insert_kem_key(remote_id, ek).await;
                DirectFrame::PqKeyExchange {
                    ann: self.state.crypto.key_announcement(),
                }
            }
            DirectFrame::RekeyRequired { .. } => DirectFrame::PqKeyExchange {
                ann: self.state.crypto.key_announcement(),
            },
            DirectFrame::Sealed { env } => {
                let remote_ek = self
                    .state
                    .peer_kem_keys
                    .read()
                    .await
                    .get(&remote_id)
                    .map(|(ek, _)| ek.clone());
                let Some(remote_ek) = remote_ek else {
                    let encoded = DirectFrame::RekeyRequired {
                        ann: self.state.crypto.key_announcement(),
                    }
                    .to_wire_bytes()
                    .map_err(|e| AcceptError::from_err(std::io::Error::other(e.to_string())))?;
                    send.write_all(&encoded)
                        .await
                        .map_err(AcceptError::from_err)?;
                    send.finish().map_err(AcceptError::from_err)?;
                    let _ = tokio::time::timeout(Duration::from_secs(5), connection.closed()).await;
                    return Ok(());
                };
                let plaintext = match self.state.crypto.open_direct(&remote_id, &env) {
                    Ok(pt) => pt,
                    Err(OpenDirectError::DecryptFailed(_)) => {
                        let encoded = DirectFrame::RekeyRequired {
                            ann: self.state.crypto.key_announcement(),
                        }
                        .to_wire_bytes()
                        .map_err(|e| AcceptError::from_err(std::io::Error::other(e.to_string())))?;
                        send.write_all(&encoded)
                            .await
                            .map_err(AcceptError::from_err)?;
                        send.finish().map_err(AcceptError::from_err)?;
                        let _ = tokio::time::timeout(Duration::from_secs(5), connection.closed()).await;
                        return Ok(());
                    }
                    Err(OpenDirectError::Rejected(err)) => {
                        return Err(AcceptError::from_err(std::io::Error::other(err.to_string())));
                    }
                };
                let msg: DirectWireMessage =
                    serde_json::from_slice(&plaintext).map_err(AcceptError::from_err)?;
                let reply = self.handle_direct_message(remote_id, msg).await;
                let reply_bytes = serde_json::to_vec(&reply).map_err(AcceptError::from_err)?;
                let reply_env = self
                    .state
                    .crypto
                    .seal_direct(&remote_id, &remote_ek, &reply_bytes)
                    .map_err(|e| AcceptError::from_err(std::io::Error::other(e.to_string())))?;
                DirectFrame::Sealed { env: reply_env }
            }
        };
        let encoded = reply_frame
            .to_wire_bytes()
            .map_err(|e| AcceptError::from_err(std::io::Error::other(e.to_string())))?;
        send.write_all(&encoded)
            .await
            .map_err(AcceptError::from_err)?;
        send.finish().map_err(AcceptError::from_err)?;
        let _ = tokio::time::timeout(Duration::from_secs(5), connection.closed()).await;
        Ok(())
    }
}

impl DirectProtocol {
    async fn handle_direct_message(
        &self,
        remote_id: EndpointId,
        msg: DirectWireMessage,
    ) -> DirectWireMessage {
        match msg {
            DirectWireMessage::GetProfile => {
                let profile = self.state.local_profile.read().await.clone();
                DirectWireMessage::Profile { profile }
            }
            DirectWireMessage::DirectChat { msg } => {
                if let Some(ref prof) = msg.profile {
                    self.state.insert_profile(remote_id, prof.clone()).await;
                }
                self.state.receive_delivery(BridgeEvent::DirectChat {
                    from_peer: remote_id.to_string(),
                    from_uid: synthetic_uid(&remote_id),
                    msg,
                })
            }
            DirectWireMessage::Profile { profile } => {
                self.state.insert_profile(remote_id, profile.clone()).await;
                let _ = self.state.events.send(BridgeEvent::PeerProfile {
                    peer_id: remote_id.to_string(),
                    uid: synthetic_uid(&remote_id),
                    online: true,
                    profile,
                });
                DirectWireMessage::Ack
            }
            DirectWireMessage::FriendApply { profile } => {
                self.state.insert_profile(remote_id, profile.clone()).await;
                self.state.receive_delivery(BridgeEvent::FriendApply {
                    from_peer: remote_id.to_string(),
                    from_uid: synthetic_uid(&remote_id),
                    profile,
                })
            }
            DirectWireMessage::FriendAccept { profile } => {
                let (reply, applied) = self.state.receive_application_reply(
                    &self.state.pending_friend_applies, &remote_id,
                    BridgeEvent::FriendAccepted {
                        from_peer: remote_id.to_string(),
                        from_uid: synthetic_uid(&remote_id),
                        profile: profile.clone(),
                    },
                ).await;
                if applied {
                    self.state.insert_profile(remote_id, profile.clone()).await;
                    let mut peers = self.state.saved_peers.write().await;
                    peers.insert(remote_id);
                    if let Some(dir) = &self.state.data_dir {
                        let _ = identity::save_peers(dir, &peers);
                    }
                    drop(peers);
                }
                reply
            }
            DirectWireMessage::FriendRefuse => {
                self.state.receive_delivery(BridgeEvent::FriendRefused {
                    from_peer: remote_id.to_string(),
                    from_uid: synthetic_uid(&remote_id),
                })
            }
            DirectWireMessage::FriendDelete => {
                self.state.receive_delivery(BridgeEvent::FriendDeleted {
                    from_peer: remote_id.to_string(),
                    from_uid: synthetic_uid(&remote_id),
                })
            }
            DirectWireMessage::MentorApply {
                profile,
                is_teacher_applying,
            } => {
                self.state.insert_profile(remote_id, profile.clone()).await;
                self.state.receive_delivery(BridgeEvent::MentorApply {
                    from_peer: remote_id.to_string(),
                    from_uid: synthetic_uid(&remote_id),
                    is_teacher_applying,
                    profile,
                })
            }
            DirectWireMessage::MentorAccept {
                profile,
                is_teacher_accepting,
            } => {
                let (reply, applied) = self.state.receive_application_reply(
                    &self.state.pending_mentor_applies, &remote_id,
                    BridgeEvent::MentorAccepted {
                        from_peer: remote_id.to_string(),
                        from_uid: synthetic_uid(&remote_id),
                        is_teacher_accepting,
                        profile: profile.clone(),
                    },
                ).await;
                if applied {
                    self.state.insert_profile(remote_id, profile.clone()).await;
                    let mut peers = self.state.saved_peers.write().await;
                    peers.insert(remote_id);
                    if let Some(dir) = &self.state.data_dir {
                        let _ = identity::save_peers(dir, &peers);
                    }
                    drop(peers);
                }
                reply
            }
            DirectWireMessage::MentorRefuse => {
                self.state.receive_delivery(BridgeEvent::MentorRefused {
                    from_peer: remote_id.to_string(),
                    from_uid: synthetic_uid(&remote_id),
                })
            }
            DirectWireMessage::MentorDismiss => {
                self.state.receive_delivery(BridgeEvent::MentorDismissed {
                    from_peer: remote_id.to_string(),
                    from_uid: synthetic_uid(&remote_id),
                })
            }
            DirectWireMessage::MentorChat { msg } => {
                if let Some(ref prof) = msg.profile {
                    self.state.insert_profile(remote_id, prof.clone()).await;
                }
                self.state.receive_delivery(BridgeEvent::MentorChat {
                    from_peer: remote_id.to_string(),
                    from_uid: synthetic_uid(&remote_id),
                    msg,
                })
            }
            DirectWireMessage::GuildApply { guild_key, profile } => {
                self.state.insert_profile(remote_id, profile.clone()).await;
                self.state.receive_delivery(BridgeEvent::GuildApply {
                    from_peer: remote_id.to_string(),
                    from_uid: synthetic_uid(&remote_id),
                    guild_key,
                    profile,
                })
            }
            DirectWireMessage::GuildApplyAck {
                guild_key,
                approved,
                snapshot,
            } => {
                let valid_key = guild_key_owned_by(&guild_key, &remote_id);
                let valid_snap = snapshot
                    .as_ref()
                    .is_none_or(|s| {
                        s.summary.guild_key == guild_key
                            && validate_guild_summary(&remote_id, &s.summary)
                    });
                if valid_key && valid_snap {
                    return self.state.receive_delivery(BridgeEvent::GuildApplyAck {
                        from_peer: remote_id.to_string(),
                        guild_key,
                        approved,
                        snapshot,
                    });
                }
                DirectWireMessage::Ack
            }
            DirectWireMessage::GuildMemberLeave { guild_key } => {
                self.state.receive_delivery(BridgeEvent::GuildMemberLeft {
                    from_peer: remote_id.to_string(),
                    from_uid: synthetic_uid(&remote_id),
                    guild_key,
                })
            }
            DirectWireMessage::GuildMemberKick { guild_key } => {
                if guild_key_owned_by(&guild_key, &remote_id) {
                    return self.state.receive_delivery(BridgeEvent::GuildMemberKicked {
                        from_peer: remote_id.to_string(),
                        guild_key,
                    });
                }
                DirectWireMessage::Ack
            }
            DirectWireMessage::GuildInvite { summary, inviter } => {
                if summary.active && validate_guild_summary(&remote_id, &summary) {
                    self.state.insert_profile(remote_id, inviter.clone()).await;
                    self.state.update_known_guild(summary.clone()).await;
                    return self.state.receive_delivery(BridgeEvent::GuildInvite {
                        from_peer: remote_id.to_string(),
                        from_uid: synthetic_uid(&remote_id),
                        summary,
                        inviter,
                    });
                }
                DirectWireMessage::Ack
            }
            DirectWireMessage::GuildInviteAck {
                guild_key,
                accepted,
                profile,
            } => {
                self.state.insert_profile(remote_id, profile.clone()).await;
                self.state.receive_delivery(BridgeEvent::GuildInviteAck {
                    from_peer: remote_id.to_string(),
                    from_uid: synthetic_uid(&remote_id),
                    guild_key,
                    accepted,
                    profile,
                })
            }
            DirectWireMessage::GuildStateSync { snapshot } => {
                if validate_guild_summary(&remote_id, &snapshot.summary) {
                    self.state.update_known_guild(snapshot.summary.clone()).await;
                    let _ = self.state.events.send(BridgeEvent::GuildStateSync {
                        from_peer: remote_id.to_string(),
                        snapshot,
                    });
                }
                DirectWireMessage::Ack
            }
            DirectWireMessage::GetChannelHistory { channel } => {
                let envelopes_hex = if is_valid_world_channel(channel) {
                    let guard = self.state.channel_history.read().await;
                    guard
                        .get(&channel)
                        .map(|entries| pack_channel_history_hex(entries))
                        .unwrap_or_default()
                } else {
                    Vec::new()
                };
                DirectWireMessage::ChannelHistory {
                    channel,
                    envelopes_hex,
                }
            }
            DirectWireMessage::GetLeaderboardSnapshot => {
                let now_ms = unix_now_ms();
                let envelopes_hex = {
                    let guard = self.state.leaderboard_scores.read().await;
                    pack_leaderboard_snapshot_hex(&guard, now_ms)
                };
                DirectWireMessage::LeaderboardSnapshot { envelopes_hex }
            }
            DirectWireMessage::GetLeaderboardSnapshotPage { cursor } => {
                let now_ms = unix_now_ms();
                let (envelopes_hex, next_cursor) = {
                    let guard = self.state.leaderboard_scores.read().await;
                    pack_leaderboard_snapshot_page_hex(&guard, now_ms, cursor)
                };
                DirectWireMessage::LeaderboardSnapshotPage {
                    envelopes_hex,
                    next_cursor,
                }
            }
            DirectWireMessage::GetProfileShowcase {
                section,
                character_id,
            } => {
                if !is_valid_showcase_section(&section) {
                    return DirectWireMessage::ProfileShowcase {
                        section,
                        character_id,
                        code: 5,
                        payload: None,
                    };
                }
                let seq = self.state.showcase_seq.fetch_add(1, Ordering::Relaxed) + 1;
                let request_id = format!("sc-{seq}");
                let (tx, rx) = tokio::sync::oneshot::channel::<(i32, String)>();
                {
                    let mut pending = self.state.pending_showcase_replies.write().await;
                    if pending.len() >= MAX_PENDING_SHOWCASE {
                        return DirectWireMessage::ProfileShowcase {
                            section,
                            character_id,
                            code: SHOWCASE_ERROR_TRANSIENT,
                            payload: None,
                        };
                    }
                    pending.insert(request_id.clone(), tx);
                }
                let _ = self.state.events.send(BridgeEvent::ProfileShowcaseRequest {
                    request_id: request_id.clone(),
                    from_peer: remote_id.to_string(),
                    from_uid: synthetic_uid(&remote_id),
                    section: section.clone(),
                    character_id,
                });
                let (code, payload) = match tokio::time::timeout(SHOWCASE_LOCAL_TIMEOUT, rx).await {
                    Ok(Ok((c, json))) if json.len() <= MAX_SHOWCASE_PAYLOAD_BYTES => {
                        if c == 0 && !json.is_empty() {
                            match serde_json::from_str::<serde_json::Value>(&json) {
                                Ok(val) => (c, Some(val)),
                                Err(_) => (SHOWCASE_ERROR_TRANSIENT, None),
                            }
                        } else {
                            (c, None)
                        }
                    }
                    _ => {
                        self.state.pending_showcase_replies.write().await.remove(&request_id);
                        (SHOWCASE_ERROR_TRANSIENT, None)
                    }
                };
                let reply = DirectWireMessage::ProfileShowcase {
                    section: section.clone(),
                    character_id,
                    code,
                    payload,
                };
                let fits = serde_json::to_vec(&reply)
                    .map(|bytes| bytes.len() <= MAX_DIRECT_PLAINTEXT_BYTES)
                    .unwrap_or(false);
                if fits {
                    reply
                } else {
                    DirectWireMessage::ProfileShowcase {
                        section,
                        character_id,
                        code: SHOWCASE_ERROR_TRANSIENT,
                        payload: None,
                    }
                }
            }
            DirectWireMessage::RelinkRoomJoin {
                room_id,
                profile,
                payload,
            } => {
                if is_valid_relink_id(&room_id) {
                    self.state.insert_profile(remote_id, profile.clone()).await;
                    let _ = self.state.events.send(BridgeEvent::RelinkRoomJoin {
                        from_peer: remote_id.to_string(),
                        from_uid: synthetic_uid(&remote_id),
                        room_id,
                        profile,
                        payload_json: relink_json_to_string(&payload),
                    });
                }
                DirectWireMessage::Ack
            }
            DirectWireMessage::RelinkRoomJoinAck {
                room_id,
                accepted,
                code,
                payload,
            } => {
                if is_valid_relink_id(&room_id) {
                    let _ = self.state.events.send(BridgeEvent::RelinkRoomJoinAck {
                        from_peer: remote_id.to_string(),
                        from_uid: synthetic_uid(&remote_id),
                        room_id,
                        accepted,
                        code,
                        payload_json: relink_json_to_string(&payload),
                    });
                }
                DirectWireMessage::Ack
            }
            DirectWireMessage::RelinkRoomLeave { room_id, reason } => {
                if is_valid_relink_id(&room_id) {
                    let _ = self.state.events.send(BridgeEvent::RelinkRoomLeave {
                        from_peer: remote_id.to_string(),
                        from_uid: synthetic_uid(&remote_id),
                        room_id,
                        reason,
                    });
                }
                DirectWireMessage::Ack
            }
            DirectWireMessage::RelinkRoomKick { room_id, reason } => {
                if is_valid_relink_id(&room_id) {
                    let _ = self.state.events.send(BridgeEvent::RelinkRoomKick {
                        from_peer: remote_id.to_string(),
                        from_uid: synthetic_uid(&remote_id),
                        room_id,
                        reason,
                    });
                }
                DirectWireMessage::Ack
            }
            DirectWireMessage::RelinkRoomInvite {
                room_id,
                world_id,
                sub_mode,
                inviter,
                payload,
            } => {
                if is_valid_relink_id(&room_id) && world_id > 0 {
                    self.state.insert_profile(remote_id, inviter.clone()).await;
                    let _ = self.state.events.send(BridgeEvent::RelinkRoomInvite {
                        from_peer: remote_id.to_string(),
                        from_uid: synthetic_uid(&remote_id),
                        room_id,
                        world_id,
                        sub_mode,
                        inviter,
                        payload_json: relink_json_to_string(&payload),
                    });
                }
                DirectWireMessage::Ack
            }
            DirectWireMessage::RelinkRoomAction {
                room_id,
                action,
                payload,
            } => {
                if is_valid_relink_id(&room_id)
                    && !action.is_empty()
                    && action.len() <= MAX_RELINK_ACTION_LEN
                {
                    let _ = self.state.events.send(BridgeEvent::RelinkRoomAction {
                        from_peer: remote_id.to_string(),
                        from_uid: synthetic_uid(&remote_id),
                        room_id,
                        action,
                        payload_json: relink_json_to_string(&payload),
                    });
                }
                DirectWireMessage::Ack
            }
            DirectWireMessage::RelinkRoomState {
                room_id,
                seq,
                is_delta,
                payload,
            } => {
                if is_valid_relink_id(&room_id) {
                    let _ = self.state.events.send(BridgeEvent::RelinkRoomState {
                        from_peer: remote_id.to_string(),
                        from_uid: synthetic_uid(&remote_id),
                        room_id,
                        seq,
                        is_delta,
                        payload_json: relink_json_to_string(&payload),
                    });
                }
                DirectWireMessage::Ack
            }
            DirectWireMessage::RelinkFightStart {
                room_id,
                fight_id,
                payload,
            } => {
                if is_valid_relink_id(&room_id) && is_valid_relink_id(&fight_id) {
                    let _ = self.state.events.send(BridgeEvent::RelinkFightStart {
                        from_peer: remote_id.to_string(),
                        from_uid: synthetic_uid(&remote_id),
                        room_id,
                        fight_id,
                        payload_json: relink_json_to_string(&payload),
                    });
                }
                DirectWireMessage::Ack
            }
            DirectWireMessage::RelinkRoomPing { .. } => DirectWireMessage::Ack,
            DirectWireMessage::ProfileShowcase { .. }
            | DirectWireMessage::ChannelHistory { .. }
            | DirectWireMessage::LeaderboardSnapshot { .. }
            | DirectWireMessage::LeaderboardSnapshotPage { .. }
            | DirectWireMessage::Ack | DirectWireMessage::RetryLater => DirectWireMessage::Ack,
        }
    }
}

pub struct P2PNode {
    endpoint: Endpoint,
    gossip: Gossip,
    router: Router,
    state: Arc<SharedState>,
    fights: Arc<FightManager>,
    outbox: crate::outbox::Outbox,
    channels: RwLock<HashMap<i32, ActiveChannel>>,
    leaderboard: RwLock<Option<ActiveChannel>>,
    guild_directory: RwLock<Option<ActiveChannel>>,
    relink_recruit: RwLock<Option<ActiveChannel>>,
    guild_topics: RwLock<HashMap<String, ActiveChannel>>,
    dorm_rooms: RwLock<HashMap<(String, i32, i32), ActiveChannel>>,
    bigworld_hubs: RwLock<HashMap<i32, ActiveChannel>>,
    watched_relink_rooms: RwLock<HashMap<String, JoinHandle<()>>>,
}

impl P2PNode {
    pub async fn start(data_dir: Option<PathBuf>) -> Result<Self> {
        info!("P2P loading identity");
        let secret_key = match &data_dir {
            Some(dir) => identity::load_or_create_key(dir)?,
            None => SecretKey::generate(),
        };
        let saved_peers = match &data_dir {
            Some(dir) => identity::load_peers(dir)?,
            None => BTreeSet::new(),
        };

        info!("P2P binding network endpoint");
        let endpoint = Endpoint::builder(presets::N0)
            .secret_key(secret_key.clone())
            .bind()
            .await
            .context("failed to bind iroh endpoint")?;

        info!("P2P loading saved state");
        Self::from_endpoint_with_inbox(endpoint, secret_key, data_dir, saved_peers, true)
    }

    pub fn from_endpoint(
        endpoint: Endpoint,
        secret_key: SecretKey,
        data_dir: Option<PathBuf>,
        saved_peers: BTreeSet<EndpointId>,
    ) -> Result<Self> {
        Self::from_endpoint_with_inbox(endpoint, secret_key, data_dir, saved_peers, false)
    }

    pub fn from_endpoint_with_inbox(
        endpoint: Endpoint,
        secret_key: SecretKey,
        data_dir: Option<PathBuf>,
        saved_peers: BTreeSet<EndpointId>,
        store_inbound: bool,
    ) -> Result<Self> {
        let inbox = if store_inbound {
            data_dir.as_deref().map(crate::inbox::Inbox::load).transpose()?
        } else {
            None
        };
        let (events, _) = broadcast::channel(2_048);
        let crypto = Arc::new(CryptoEngine::new(secret_key));
        let mut initial_history: BTreeMap<i32, Vec<StoredChatEntry>> = BTreeMap::new();
        if let Some(dir) = &data_dir {
            match identity::load_chat_history(dir) {
                Ok(raw) => {
                    for (channel, envelopes_hex) in raw {
                        if !is_valid_world_channel(channel) {
                            continue;
                        }
                        let topic_id = channel_topic(channel);
                        let mut entries: Vec<StoredChatEntry> = Vec::new();
                        for hex_env in envelopes_hex.into_iter().take(MAX_CHANNEL_HISTORY * 4) {
                            if hex_env.len() > MAX_HISTORY_ENVELOPE_BYTES * 2 {
                                continue;
                            }
                            let Ok(wire) = hex::decode(&hex_env) else {
                                continue;
                            };
                            if wire.len() > MAX_HISTORY_ENVELOPE_BYTES {
                                continue;
                            }
                            let Ok(env) = GossipSealedEnvelope::from_wire_bytes(&wire) else {
                                continue;
                            };
                            let Ok((from_peer, plaintext)) =
                                crypto.open_historical_gossip(&topic_id, &env, HISTORY_MAX_AGE_MS)
                            else {
                                continue;
                            };
                            let Ok(GossipWireMessage::WorldChat {
                                channel: msg_channel,
                                msg,
                            }) = serde_json::from_slice::<GossipWireMessage>(&plaintext)
                            else {
                                continue;
                            };
                            if msg_channel != channel || is_slash_command(&msg) {
                                continue;
                            }
                            let msg_id = gossip_msg_id(&env.sender_id, env.timestamp_ms, &env.nonce);
                            if entries.iter().any(|e| e.msg_id == msg_id) {
                                continue;
                            }
                            entries.push(StoredChatEntry {
                                msg_id,
                                timestamp_ms: env.timestamp_ms,
                                from_peer,
                                msg,
                                envelope_hex: hex_env,
                            });
                        }
                        entries.sort_by(|a, b| {
                            a.timestamp_ms
                                .cmp(&b.timestamp_ms)
                                .then_with(|| a.msg_id.cmp(&b.msg_id))
                        });
                        if entries.len() > MAX_CHANNEL_HISTORY {
                            let excess = entries.len() - MAX_CHANNEL_HISTORY;
                            entries.drain(0..excess);
                        }
                        if !entries.is_empty() {
                            initial_history.insert(channel, entries);
                        }
                    }
                }
                Err(err) => {
                    warn!("failed to load P2P chat history: {err:#}");
                }
            }
        }
        let mut initial_leaderboard_scores: BTreeMap<LeaderboardScoreKey, StoredScoreEntry> =
            BTreeMap::new();
        if let Some(dir) = &data_dir {
            match identity::load_leaderboard_scores(dir) {
                Ok(raw) => {
                    let topic_id = leaderboard_topic();
                    for hex_env in raw.into_iter().take(MAX_LEADERBOARD_ENTRIES * 4) {
                        if hex_env.len() > MAX_LEADERBOARD_ENVELOPE_BYTES * 2 {
                            continue;
                        }
                        let Ok(wire) = hex::decode(&hex_env) else {
                            continue;
                        };
                        if wire.len() > MAX_LEADERBOARD_ENVELOPE_BYTES {
                            continue;
                        }
                        let Ok(env) = GossipSealedEnvelope::from_wire_bytes(&wire) else {
                            continue;
                        };
                        let Ok((from_peer, plaintext)) =
                            crypto.open_historical_gossip(&topic_id, &env, LEADERBOARD_MAX_AGE_MS)
                        else {
                            continue;
                        };
                        let Ok(GossipWireMessage::ScoreUpdate { entry }) =
                            serde_json::from_slice::<GossipWireMessage>(&plaintext)
                        else {
                            continue;
                        };
                        if !is_valid_score_entry(&entry) {
                            continue;
                        }
                        let key: LeaderboardScoreKey =
                            (entry.board.clone(), entry.bracket, entry.sub_key, from_peer);
                        if let Some(prev) = initial_leaderboard_scores.get(&key) {
                            if !is_better_score_entry(prev, &entry, env.timestamp_ms) {
                                continue;
                            }
                        }
                        initial_leaderboard_scores.insert(
                            key,
                            StoredScoreEntry {
                                from_peer,
                                envelope_timestamp_ms: env.timestamp_ms,
                                entry,
                                envelope_hex: hex_env,
                            },
                        );
                    }
                    if initial_leaderboard_scores.len() > MAX_LEADERBOARD_ENTRIES {
                        let mut by_age: Vec<(LeaderboardScoreKey, i64)> = initial_leaderboard_scores
                            .iter()
                            .map(|(k, e)| (k.clone(), e.envelope_timestamp_ms))
                            .collect();
                        by_age.sort_by_key(|(_, ts)| *ts);
                        let excess = initial_leaderboard_scores.len() - MAX_LEADERBOARD_ENTRIES;
                        for (k, _) in by_age.into_iter().take(excess) {
                            initial_leaderboard_scores.remove(&k);
                        }
                    }
                }
                Err(err) => {
                    warn!("failed to load P2P leaderboard scores: {err:#}");
                }
            }
        }
        let initial_profile = if let Some(dir) = &data_dir {
            match identity::load_local_profile(dir) {
                Ok(Some(profile)) => profile,
                Ok(None) => PeerProfile::default(),
                Err(err) => {
                    warn!("failed to load P2P local profile: {err:#}");
                    PeerProfile::default()
                }
            }
        } else {
            PeerProfile::default()
        };
        let self_id = endpoint.id();
        let mut initial_peer_profiles: BTreeMap<EndpointId, CachedPeerProfile> = BTreeMap::new();
        let mut loaded_from_disk: BTreeSet<EndpointId> = BTreeSet::new();
        if let Some(dir) = &data_dir {
            match identity::load_peer_profiles(dir) {
                Ok(loaded) => {
                    for (id, stored) in loaded {
                        if id == self_id || !stored.profile.is_meaningful() {
                            continue;
                        }
                        let ts = stored.updated_at.max(0);
                        loaded_from_disk.insert(id);
                        initial_peer_profiles.insert(
                            id,
                            CachedPeerProfile {
                                profile: stored.profile,
                                updated_at: ts,
                                persisted_at: ts,
                                probed_at: None,
                            },
                        );
                    }
                    if initial_peer_profiles.len() > MAX_CACHED_PEERS {
                        let mut by_age: Vec<(EndpointId, i64)> = initial_peer_profiles
                            .iter()
                            .map(|(&id, c)| (id, c.updated_at))
                            .collect();
                        by_age.sort_by_key(|(_, ts)| *ts);
                        let excess = initial_peer_profiles.len() - MAX_CACHED_PEERS;
                        for (id, _) in by_age.into_iter().take(excess) {
                            initial_peer_profiles.remove(&id);
                            loaded_from_disk.remove(&id);
                        }
                    }
                }
                Err(err) => {
                    warn!("failed to load P2P peer profiles: {err:#}");
                }
            }
        }
        // Seed any peer missing from peer_profiles.json using the newest persisted chat history entry.
        for entries in initial_history.values() {
            for entry in entries.iter().rev() {
                if entry.from_peer == self_id || loaded_from_disk.contains(&entry.from_peer) {
                    continue;
                }
                let Some(ref prof) = entry.msg.profile else {
                    continue;
                };
                if !prof.is_meaningful() {
                    continue;
                }
                let entry_ts = (entry.timestamp_ms / 1000).max(0);
                if let Some(existing) = initial_peer_profiles.get_mut(&entry.from_peer) {
                    if entry_ts > existing.updated_at {
                        existing.profile = prof.clone();
                        existing.updated_at = entry_ts;
                        existing.persisted_at = entry_ts;
                    }
                    continue;
                }
                if initial_peer_profiles.len() >= MAX_CACHED_PEERS {
                    continue;
                }
                initial_peer_profiles.insert(
                    entry.from_peer,
                    CachedPeerProfile {
                        profile: prof.clone(),
                        updated_at: entry_ts,
                        persisted_at: entry_ts,
                        probed_at: None,
                    },
                );
            }
        }
        // Also seed any peer missing from peer_profiles.json using persisted leaderboard scores.
        for stored in initial_leaderboard_scores.values() {
            if stored.from_peer == self_id || loaded_from_disk.contains(&stored.from_peer) {
                continue;
            }
            let Some(ref prof) = stored.entry.profile else {
                continue;
            };
            if !prof.is_meaningful() {
                continue;
            }
            let entry_ts = (stored.envelope_timestamp_ms / 1000).max(0);
            if let Some(existing) = initial_peer_profiles.get_mut(&stored.from_peer) {
                if entry_ts > existing.updated_at {
                    existing.profile = prof.clone();
                    existing.updated_at = entry_ts;
                    existing.persisted_at = entry_ts;
                }
                continue;
            }
            if initial_peer_profiles.len() >= MAX_CACHED_PEERS {
                continue;
            }
            initial_peer_profiles.insert(
                stored.from_peer,
                CachedPeerProfile {
                    profile: prof.clone(),
                    updated_at: entry_ts,
                    persisted_at: entry_ts,
                    probed_at: None,
                },
            );
        }
        let (pending_friend_applies, pending_mentor_applies) =
            data_dir.as_deref().map(identity::load_pending_applies).unwrap_or_default();
        let outbox = crate::outbox::Outbox::load(data_dir.clone());
        let state = Arc::new(SharedState {
            inbox,
            legacy_bridge_clients: AtomicUsize::new(0),
            data_dir,
            crypto,
            peer_kem_keys: RwLock::new(HashMap::new()),
            local_profile: RwLock::new(initial_profile),
            profile_persist_lock: tokio::sync::Mutex::new(()),
            last_profile_broadcast: RwLock::new(HashMap::new()),
            local_hosted_guild: RwLock::new(None),
            last_directory_announce: RwLock::new(None),
            local_relink_recruit: RwLock::new(None),
            last_relink_recruit_announce: RwLock::new(None),
            known_guilds: RwLock::new(HashMap::new()),
            saved_peers: RwLock::new(saved_peers),
            bootstrap_peers: RwLock::new(BTreeSet::new()),
            peer_profiles: RwLock::new(initial_peer_profiles),
            peer_profiles_persist_lock: tokio::sync::Mutex::new(()),
            online_peers: RwLock::new(HashMap::new()),
            profile_probe_attempts: RwLock::new(HashMap::new()),
            history_probe_attempts: RwLock::new(HashMap::new()),
            channel_history: RwLock::new(initial_history),
            history_persist_lock: tokio::sync::Mutex::new(()),
            leaderboard_probe_attempts: RwLock::new(HashMap::new()),
            leaderboard_scores: RwLock::new(initial_leaderboard_scores),
            leaderboard_persist_lock: tokio::sync::Mutex::new(()),
            leaderboard_probe_slots: Arc::new(Semaphore::new(MAX_LEADERBOARD_PROBES_ON_JOIN)),
            probe_slots: Arc::new(Semaphore::new(MAX_CONCURRENT_PROFILE_PROBES)),
            pending_friend_applies: RwLock::new(pending_friend_applies),
            pending_mentor_applies: RwLock::new(pending_mentor_applies),
            pending_showcase_replies: RwLock::new(HashMap::new()),
            showcase_seq: AtomicU64::new(0),
            events,
        });

        let fights = Arc::new(FightManager::new(
            endpoint.clone(),
            state.events.clone(),
        ));
        let gossip = Gossip::builder()
            .max_message_size(128 * 1024)
            .spawn(endpoint.clone());
        let direct = DirectProtocol {
            state: Arc::clone(&state),
        };
        let fight_proto = FightProtocol::new(Arc::clone(&fights));
        let router = Router::builder(endpoint.clone())
            .accept(iroh_gossip::ALPN, gossip.clone())
            .accept(DIRECT_ALPN, direct)
            .accept(FIGHT_ALPN, fight_proto)
            .spawn();

        Ok(Self {
            endpoint,
            gossip,
            router,
            state,
            fights,
            outbox,
            channels: RwLock::new(HashMap::new()),
            leaderboard: RwLock::new(None),
            guild_directory: RwLock::new(None),
            relink_recruit: RwLock::new(None),
            guild_topics: RwLock::new(HashMap::new()),
            dorm_rooms: RwLock::new(HashMap::new()),
            bigworld_hubs: RwLock::new(HashMap::new()),
            watched_relink_rooms: RwLock::new(HashMap::new()),
        })
    }

    pub fn id(&self) -> EndpointId {
        self.endpoint.id()
    }

    pub fn synthetic_uid(&self) -> u32 {
        synthetic_uid(&self.endpoint.id())
    }

    pub fn dns_resolver(&self) -> Result<iroh::dns::DnsResolver> {
        Ok(self.endpoint.dns_resolver()?.clone())
    }

    /// Whether other players can reach this node now: it has a home relay.
    pub fn network_ready(&self) -> bool {
        self.endpoint.addr().relay_urls().next().is_some()
    }

    /// Waits until this node has a home relay, however long the network stays away.
    pub async fn wait_network(&self) {
        self.endpoint.online().await;
    }

    pub fn addr(&self) -> EndpointAddr {
        self.endpoint.addr()
    }

    pub fn subscribe_events(&self) -> broadcast::Receiver<BridgeEvent> {
        self.state.events.subscribe()
    }

    pub fn read_inbound(&self, after: u64) -> BridgeEvent {
        let deliveries = self.state.inbox.as_ref().map_or_else(Vec::new, |inbox| inbox.read(after));
        BridgeEvent::InboundPending { deliveries }
    }

    pub fn has_inbound_queue(&self) -> bool {
        self.state.inbox.is_some()
    }

    pub(crate) fn legacy_bridge(&self) -> impl Drop + '_ {
        let clients = &self.state.legacy_bridge_clients;
        clients.fetch_add(1, Ordering::Relaxed);
        LegacyBridge(clients)
    }

    pub fn ack_inbound(&self, ids: &[u64]) {
        if let Some(inbox) = &self.state.inbox {
            inbox.ack(ids);
        }
    }

    pub async fn reply_profile_showcase(&self, request_id: String, code: i32, payload_json: String) {
        if let Some(tx) = self.state.pending_showcase_replies.write().await.remove(&request_id) {
            if payload_json.len() <= MAX_SHOWCASE_PAYLOAD_BYTES {
                let _ = tx.send((code, payload_json));
            } else {
                let _ = tx.send((SHOWCASE_ERROR_TRANSIENT, String::new()));
            }
        }
    }

    pub async fn fetch_profile_showcase(
        &self,
        target: impl Into<EndpointAddr>,
        request_id: String,
        section: String,
        character_id: i64,
    ) -> Result<BridgeEvent> {
        let addr = target.into();
        let peer_id = addr.id;
        if !is_valid_showcase_section(&section) {
            return Ok(BridgeEvent::ProfileShowcaseResponse {
                request_id,
                from_peer: peer_id.to_string(),
                from_uid: synthetic_uid(&peer_id),
                section,
                character_id,
                code: 5,
                payload_json: String::new(),
            });
        }
        let reply = self
            .direct_rpc(
                addr,
                &DirectWireMessage::GetProfileShowcase {
                    section: section.clone(),
                    character_id,
                },
            )
            .await?;
        match reply {
            DirectWireMessage::ProfileShowcase {
                section: reply_section,
                character_id: reply_char_id,
                code,
                payload,
            } => {
                let payload_json = payload
                    .map(|v| serde_json::to_string(&v))
                    .transpose()
                    .unwrap_or(None)
                    .unwrap_or_default();
                let fits = payload_json.len() <= MAX_SHOWCASE_PAYLOAD_BYTES;
                let safe_payload = if fits { payload_json } else { String::new() };
                let safe_code = if fits { code } else { SHOWCASE_ERROR_TRANSIENT };
                Ok(BridgeEvent::ProfileShowcaseResponse {
                    request_id,
                    from_peer: peer_id.to_string(),
                    from_uid: synthetic_uid(&peer_id),
                    section: reply_section,
                    character_id: reply_char_id,
                    code: safe_code,
                    payload_json: safe_payload,
                })
            }
            other => Err(anyhow!("unexpected showcase reply: {other:?}")),
        }
    }

    pub async fn channel_history_snapshot(
        &self,
        channel: Option<i32>,
    ) -> Vec<(i32, Vec<WorldChatHistoryItem>)> {
        self.state.channel_history_items(channel).await
    }

    pub async fn leaderboard_scores_snapshot(&self) -> Vec<(String, u32, ScoreEntry)> {
        self.state.leaderboard_remote_snapshot(self.id()).await
    }

    pub async fn query_leaderboard(
        &self,
        board: Option<&str>,
        bracket: Option<i32>,
        sub_key: Option<i32>,
        include_self: bool,
    ) -> Vec<LeaderboardSnapshotItem> {
        let now_ms = unix_now_ms();
        let self_id = self.id();
        let guard = self.state.leaderboard_scores.read().await;
        let mut matched: Vec<&StoredScoreEntry> = guard
            .values()
            .filter(|e| {
                (include_self || e.from_peer != self_id)
                    && is_leaderboard_envelope_fresh(e.envelope_timestamp_ms, now_ms)
                    && board.is_none_or(|b| e.entry.board == b)
                    && bracket.is_none_or(|b| e.entry.bracket == b)
                    && sub_key.is_none_or(|s| e.entry.sub_key == s)
            })
            .collect();
        matched.sort_by(|a, b| {
            b.entry
                .score
                .cmp(&a.entry.score)
                .then_with(|| {
                    let a_ft = a
                        .entry
                        .relink_final_ranking
                        .as_ref()
                        .map_or(i32::MAX, |r| r.finish_time);
                    let b_ft = b
                        .entry
                        .relink_final_ranking
                        .as_ref()
                        .map_or(i32::MAX, |r| r.finish_time);
                    a_ft.cmp(&b_ft)
                })
                .then_with(|| a.entry.timestamp.cmp(&b.entry.timestamp))
                .then_with(|| a.from_peer.cmp(&b.from_peer))
        });
        matched
            .into_iter()
            .map(|e| LeaderboardSnapshotItem {
                from_peer: e.from_peer.to_string(),
                from_uid: synthetic_uid(&e.from_peer),
                entry: e.entry.clone(),
            })
            .collect()
    }

    pub async fn set_local_profile(&self, profile: PeerProfile) {
        if profile.name.trim().is_empty() && profile.level == 0 {
            return;
        }
        let changed = {
            let mut guard = self.state.local_profile.write().await;
            if *guard == profile {
                false
            } else {
                *guard = profile;
                true
            }
        };
        if changed {
            self.state.persist_local_profile().await;
        }
    }

    pub async fn update_profile(&self, profile: PeerProfile) -> bool {
        if profile.name.trim().is_empty() && profile.level == 0 {
            return false;
        }
        let changed = {
            let mut guard = self.state.local_profile.write().await;
            if *guard == profile {
                false
            } else {
                *guard = profile.clone();
                true
            }
        };
        let channels: Vec<(i32, GossipSender)> = self
            .channels
            .read()
            .await
            .iter()
            .map(|(&ch, active)| (ch, active.sender.clone()))
            .collect();
        let broadcast = if channels.is_empty() {
            false
        } else {
            self.broadcast_profile_to_channels(&channels, &profile).await
        };
        if changed {
            self.state.persist_local_profile().await;
        }
        broadcast
    }

    async fn broadcast_profile_to_channels(
        &self,
        channels: &[(i32, GossipSender)],
        profile: &PeerProfile,
    ) -> bool {
        if profile.name.trim().is_empty() && profile.level == 0 {
            return false;
        }
        let now = Instant::now();
        let targets: Vec<(i32, GossipSender)> = {
            let last = self.state.last_profile_broadcast.read().await;
            channels
                .iter()
                .filter(|(ch, _)| {
                    !last.get(ch).is_some_and(|(prev, ts)| {
                        prev == profile
                            && now.saturating_duration_since(*ts) < PROFILE_DUPLICATE_BROADCAST_TTL
                    })
                })
                .cloned()
                .collect()
        };
        if targets.is_empty() {
            return false;
        }

        let wire = GossipWireMessage::ProfileUpdate {
            profile: profile.clone(),
        };
        let Ok(plaintext) = serde_json::to_vec(&wire) else {
            return false;
        };

        let mut sent_channels = Vec::new();
        for (channel, sender) in targets {
            let Ok(env) = self
                .state
                .crypto
                .seal_gossip(&channel_topic(channel), &plaintext)
            else {
                continue;
            };
            let Ok(wire_bytes) = env.to_wire_bytes() else {
                continue;
            };
            if sender.broadcast(Bytes::from(wire_bytes)).await.is_ok() {
                sent_channels.push(channel);
            }
        }

        if !sent_channels.is_empty() {
            let mut last = self.state.last_profile_broadcast.write().await;
            for channel in sent_channels {
                last.insert(channel, (profile.clone(), now));
            }
            true
        } else {
            false
        }
    }

    /// Registers ephemeral peers discovered from a stateless HTTP bootstrap service
    /// and seeds World Chat Channel 1 + Leaderboards (including already-joined topics).
    pub async fn register_bootstrap_peers(&self, peers: Vec<EndpointId>) -> Result<()> {
        let filtered: Vec<EndpointId> = peers
            .into_iter()
            .filter(|peer| *peer != self.id())
            .collect();
        if filtered.is_empty() {
            return Ok(());
        }
        let mut newly_discovered = Vec::new();
        let total_known = {
            let mut bp = self.state.bootstrap_peers.write().await;
            for peer in &filtered {
                if bp.len() >= 256 {
                    break;
                }
                if bp.insert(*peer) {
                    newly_discovered.push(*peer);
                }
            }
            bp.len()
        };
        if !newly_discovered.is_empty() {
            info!(
                "bootstrap discovered {} new peer(s) ({total_known} known)",
                newly_discovered.len()
            );
        }
        if !self.channels.read().await.contains_key(&1) {
            let _ = self.join_channel(1, filtered.clone()).await;
        }
        let channel_senders: Vec<GossipSender> = self
            .channels
            .read()
            .await
            .values()
            .map(|a| a.sender.clone())
            .collect();
        for sender in channel_senders {
            let _ = sender.join_peers(filtered.clone()).await;
        }
        let lb_sender = self.leaderboard.read().await.as_ref().map(|a| a.sender.clone());
        if let Some(sender) = lb_sender {
            let _ = sender.join_peers(filtered.clone()).await;
        } else {
            let _ = self.join_leaderboards(filtered.clone()).await;
        }
        let dir_sender = self.guild_directory.read().await.as_ref().map(|a| a.sender.clone());
        if let Some(sender) = dir_sender {
            let _ = sender.join_peers(filtered.clone()).await;
        } else {
            let _ = self.join_guild_directory(filtered.clone()).await;
        }
        let recruit_sender = self.relink_recruit.read().await.as_ref().map(|a| a.sender.clone());
        if let Some(sender) = recruit_sender {
            let _ = sender.join_peers(filtered.clone()).await;
        } else {
            let _ = self.join_relink_recruit(filtered.clone()).await;
        }
        let guild_senders: Vec<GossipSender> = self
            .guild_topics
            .read()
            .await
            .values()
            .map(|a| a.sender.clone())
            .collect();
        for sender in guild_senders {
            let _ = sender.join_peers(filtered.clone()).await;
        }
        let dorm_senders: Vec<GossipSender> = self
            .dorm_rooms
            .read()
            .await
            .values()
            .map(|a| a.sender.clone())
            .collect();
        for sender in dorm_senders {
            let _ = sender.join_peers(filtered.clone()).await;
        }
        let bw_senders: Vec<GossipSender> = self
            .bigworld_hubs
            .read()
            .await
            .values()
            .map(|a| a.sender.clone())
            .collect();
        for sender in bw_senders {
            let _ = sender.join_peers(filtered.clone()).await;
        }
        let mut seen = BTreeSet::new();
        let mut unique_peers = Vec::new();
        for peer in newly_discovered.into_iter().chain(filtered.into_iter()) {
            if seen.insert(peer) {
                unique_peers.push(peer);
            }
        }
        let mut spawned = 0usize;
        let mut lb_spawned = 0usize;
        for peer in unique_peers {
            if spawned < MAX_BOOTSTRAP_PROBES_PER_CYCLE
                && spawn_profile_probe(self.endpoint.clone(), Arc::clone(&self.state), peer).await
            {
                spawned += 1;
            }
            if lb_spawned < MAX_LEADERBOARD_PROBES_ON_JOIN
                && spawn_leaderboard_probe(self.endpoint.clone(), Arc::clone(&self.state), peer).await
            {
                lb_spawned += 1;
            }
            if spawned >= MAX_BOOTSTRAP_PROBES_PER_CYCLE
                && lb_spawned >= MAX_LEADERBOARD_PROBES_ON_JOIN
            {
                break;
            }
        }
        Ok(())
    }

    async fn collect_bootstrap(&self, extra: Vec<EndpointId>) -> Vec<EndpointId> {
        let mut set: BTreeSet<EndpointId> = self.state.saved_peers.read().await.clone();
        set.extend(self.state.bootstrap_peers.read().await.iter().copied());
        set.extend(extra);
        set.remove(&self.id());
        set.into_iter().collect()
    }

    pub async fn add_peer(&self, peer_id: EndpointId) -> Result<Option<PeerProfile>> {
        if peer_id == self.id() {
            return Err(anyhow!("cannot add self as peer"));
        }
        {
            let mut peers = self.state.saved_peers.write().await;
            peers.insert(peer_id);
            if let Some(dir) = &self.state.data_dir {
                identity::save_peers(dir, &peers)?;
            }
        }
        // Best-effort live profile exchange; peer may be offline right now.
        match self.fetch_profile(peer_id).await {
            Ok(profile) => Ok(Some(profile)),
            Err(err) => {
                debug!("peer {peer_id} added (offline or unreachable: {err:#})");
                Ok(None)
            }
        }
    }

    /// Looks again for saved friends that are offline or have not yet been live-probed in this session.
    /// Active gossip topics are re-joined with those peers so they are offered again when they come online.
    pub async fn reach_saved_peers(&self) {
        let saved = self.state.saved_peers.read().await.clone();
        let missing: Vec<EndpointId> = {
            let known = self.state.peer_profiles.read().await;
            let online = self.state.online_peers.read().await;
            saved
                .iter()
                .filter(|id| {
                    !online.contains_key(*id)
                        || !known
                            .get(*id)
                            .is_some_and(|c| c.profile.is_meaningful() && c.probed_at.is_some())
                })
                .copied()
                .collect()
        };
        if missing.is_empty() || !self.network_ready() {
            return;
        }
        let mut senders: Vec<GossipSender> = self
            .channels
            .read()
            .await
            .values()
            .map(|active| active.sender.clone())
            .collect();
        if let Some(active) = self.leaderboard.read().await.as_ref() {
            senders.push(active.sender.clone());
        }
        if let Some(active) = self.guild_directory.read().await.as_ref() {
            senders.push(active.sender.clone());
        }
        if let Some(active) = self.relink_recruit.read().await.as_ref() {
            senders.push(active.sender.clone());
        }
        senders.extend(
            self.guild_topics
                .read()
                .await
                .values()
                .map(|active| active.sender.clone()),
        );
        senders.extend(
            self.dorm_rooms
                .read()
                .await
                .values()
                .map(|active| active.sender.clone()),
        );
        senders.extend(
            self.bigworld_hubs
                .read()
                .await
                .values()
                .map(|active| active.sender.clone()),
        );
        for sender in senders {
            let _ = sender.join_peers(missing.clone()).await;
        }
        for peer in missing {
            spawn_profile_probe(self.endpoint.clone(), Arc::clone(&self.state), peer).await;
        }
    }

    /// Asks the peers that went quiet whether they are still there, then drops those that have not been heard from.
    pub async fn check_online_peers(&self) {
        let quiet = self.state.quiet_peers(PROFILE_STALE_REFRESH).await;
        for group in quiet.chunks(ONLINE_CHECKS_AT_ONCE).take(MAX_ONLINE_CHECK_GROUPS) {
            let mut checks = tokio::task::JoinSet::new();
            for &peer in group {
                if !self.state.try_claim_profile_probe(peer).await {
                    continue;
                }
                let endpoint = self.endpoint.clone();
                let state = Arc::clone(&self.state);
                checks.spawn(async move {
                    let _ = tokio::time::timeout(
                        PROFILE_PROBE_TIMEOUT,
                        fetch_profile_with(&endpoint, &state, peer.into()),
                    )
                    .await;
                });
            }
            while checks.join_next().await.is_some() {}
        }
        self.state.expire_online(ONLINE_TTL).await;
    }

    pub async fn remove_peer(&self, peer_id: EndpointId) -> Result<()> {
        let mut peers = self.state.saved_peers.write().await;
        peers.remove(&peer_id);
        if let Some(dir) = &self.state.data_dir {
            identity::save_peers(dir, &peers)?;
        }
        self.state.online_peers.write().await.remove(&peer_id);
        Ok(())
    }

    pub async fn join_channel(
        &self,
        channel: i32,
        extra_bootstrap: Vec<EndpointId>,
    ) -> Result<()> {
        if self.channels.read().await.contains_key(&channel) {
            return Ok(());
        }
        let peers = self.collect_bootstrap(extra_bootstrap).await;

        let topic_id = channel_topic(channel);
        let topic = self.gossip.subscribe(topic_id, peers).await?;
        let (sender, mut receiver) = topic.split();
        let state = Arc::clone(&self.state);
        let endpoint = self.endpoint.clone();
        let self_id = self.id();

        let task = tokio::spawn(async move {
            while let Some(item) = receiver.next().await {
                match item {
                    Ok(GossipEvent::Received(msg)) => {
                        let Ok(env) = GossipSealedEnvelope::from_wire_bytes(&msg.content) else {
                            continue;
                        };
                        let Ok((from_peer, plaintext)) = state.crypto.open_gossip(&topic_id, &env) else {
                            continue;
                        };
                        if from_peer == self_id {
                            continue;
                        }
                        match serde_json::from_slice::<GossipWireMessage>(&plaintext) {
                            Ok(GossipWireMessage::WorldChat {
                                channel: msg_channel,
                                msg,
                            }) if msg_channel == channel => {
                                if is_slash_command(&msg) {
                                    continue;
                                }
                                let msg_id =
                                    gossip_msg_id(&env.sender_id, env.timestamp_ms, &env.nonce);
                                if let Some(ref prof) = msg.profile {
                                    state.insert_profile(from_peer, prof.clone()).await;
                                }
                                state.mark_online(from_peer).await;
                                state
                                    .record_channel_envelope(
                                        channel,
                                        &env,
                                        from_peer,
                                        msg.clone(),
                                        true,
                                    )
                                    .await;
                                let _ = state.events.send(BridgeEvent::WorldChat {
                                    channel,
                                    from_peer: from_peer.to_string(),
                                    from_uid: synthetic_uid(&from_peer),
                                    msg_id,
                                    msg,
                                });
                            }
                            Ok(GossipWireMessage::ProfileUpdate { profile }) => {
                                if !profile.is_meaningful() {
                                    continue;
                                }
                                state.insert_profile(from_peer, profile.clone()).await;
                                state.mark_online(from_peer).await;
                                let _ = state.events.send(BridgeEvent::PeerProfile {
                                    peer_id: from_peer.to_string(),
                                    uid: synthetic_uid(&from_peer),
                                    online: true,
                                    profile,
                                });
                            }
                            _ => {}
                        }
                    }
                    Ok(GossipEvent::NeighborUp(peer)) => {
                        if state.mark_online(peer).await {
                            info!("peer joined gossip mesh: {peer} (uid={})", synthetic_uid(&peer));
                        }
                        spawn_profile_probe(endpoint.clone(), Arc::clone(&state), peer).await;
                        spawn_history_probe(endpoint.clone(), Arc::clone(&state), peer, channel).await;
                    }
                    Ok(GossipEvent::NeighborDown(peer)) => {
                        debug!("peer left gossip mesh: {peer}");
                    }
                    Ok(_) => {}
                    Err(err) => {
                        warn!("gossip channel {channel} error: {err:#}");
                        break;
                    }
                }
            }
        });

        let sender_for_profile = sender.clone();
        if let Some(prev) = self
            .channels
            .write()
            .await
            .insert(channel, ActiveChannel { sender, task })
        {
            prev.task.abort();
        }
        // Broadcast current local profile once the channel is registered so pre-join Hello/UpdateProfile isn't dropped.
        let local_profile = self.state.local_profile.read().await.clone();
        let _ = self
            .broadcast_profile_to_channels(&[(channel, sender_for_profile)], &local_profile)
            .await;
        for (ch, messages) in self.state.channel_history_items(Some(channel)).await {
            let _ = self.state.events.send(BridgeEvent::WorldChatHistory {
                channel: ch,
                messages,
            });
        }
        let mut candidates: Vec<EndpointId> = self
            .state
            .online_peers
            .read()
            .await
            .keys()
            .copied()
            .collect();
        for peer in self.state.saved_peers.read().await.iter() {
            if !candidates.contains(peer) {
                candidates.push(*peer);
            }
        }
        for peer in self.state.bootstrap_peers.read().await.iter() {
            if !candidates.contains(peer) {
                candidates.push(*peer);
            }
        }
        for peer in candidates
            .into_iter()
            .filter(|id| *id != self.id())
            .take(MAX_HISTORY_PROBES_ON_JOIN)
        {
            spawn_history_probe(self.endpoint.clone(), Arc::clone(&self.state), peer, channel).await;
        }
        Ok(())
    }

    pub async fn leave_channel(&self, channel: i32) {
        if let Some(active) = self.channels.write().await.remove(&channel) {
            active.task.abort();
        }
    }

    pub async fn publish_chat(&self, channel: i32, msg: ChatPayload) -> Result<()> {
        if is_slash_command(&msg) {
            return Ok(());
        }
        if !self.channels.read().await.contains_key(&channel) {
            self.join_channel(channel, Vec::new()).await?;
        }
        let msg_for_history = msg.clone();
        let wire = GossipWireMessage::WorldChat { channel, msg };
        let env = self
            .state
            .crypto
            .seal_gossip(&channel_topic(channel), &serde_json::to_vec(&wire)?)?;
        let payload = Bytes::from(env.to_wire_bytes()?);
        let guard = self.channels.read().await;
        let active = guard
            .get(&channel)
            .ok_or_else(|| anyhow!("channel {channel} not joined"))?;
        active.sender.broadcast(payload).await?;
        drop(guard);
        self.state
            .record_channel_envelope(channel, &env, self.id(), msg_for_history, true)
            .await;
        Ok(())
    }

    pub fn outbox(&self) -> &crate::outbox::Outbox {
        &self.outbox
    }

    pub async fn is_online(&self, peer: &EndpointId) -> bool {
        self.state.online_peers.read().await.contains_key(peer)
    }

    pub async fn send_dm(
        &self,
        target: impl Into<EndpointAddr>,
        msg: ChatPayload,
    ) -> Result<()> {
        let reply = self
            .direct_rpc(target, &DirectWireMessage::DirectChat { msg })
            .await?;
        match reply {
            DirectWireMessage::Ack => Ok(()),
            other => Err(anyhow!("unexpected DM reply: {other:?}")),
        }
    }

    pub async fn send_friend_apply(&self, target: impl Into<EndpointAddr>) -> Result<()> {
        let addr: EndpointAddr = target.into();
        let peer_id = addr.id;
        let profile = self.state.local_profile.read().await.clone();
        match self.direct_rpc(addr, &DirectWireMessage::FriendApply { profile }).await? {
            DirectWireMessage::Ack => {
                self.state.record_pending(&self.state.pending_friend_applies, peer_id).await;
                Ok(())
            }
            other => Err(anyhow!("unexpected friend_apply reply: {other:?}")),
        }
    }

    pub async fn send_friend_accept(&self, target: impl Into<EndpointAddr>) -> Result<()> {
        let addr: EndpointAddr = target.into();
        let peer_id = addr.id;
        let profile = self.state.local_profile.read().await.clone();
        match self.direct_rpc(addr, &DirectWireMessage::FriendAccept { profile }).await? {
            DirectWireMessage::Ack => {
                let mut peers = self.state.saved_peers.write().await;
                peers.insert(peer_id);
                if let Some(dir) = &self.state.data_dir {
                    identity::save_peers(dir, &peers)?;
                }
                Ok(())
            }
            other => Err(anyhow!("unexpected friend_accept reply: {other:?}")),
        }
    }

    pub async fn send_friend_refuse(&self, target: impl Into<EndpointAddr>) -> Result<()> {
        match self.direct_rpc(target, &DirectWireMessage::FriendRefuse).await? {
            DirectWireMessage::Ack => Ok(()),
            other => Err(anyhow!("unexpected friend_refuse reply: {other:?}")),
        }
    }

    pub async fn send_friend_delete(&self, target: impl Into<EndpointAddr>) -> Result<()> {
        match self.direct_rpc(target, &DirectWireMessage::FriendDelete).await? {
            DirectWireMessage::Ack => Ok(()),
            other => Err(anyhow!("unexpected friend_delete reply: {other:?}")),
        }
    }

    pub async fn join_leaderboards(&self, extra_bootstrap: Vec<EndpointId>) -> Result<()> {
        if self.leaderboard.read().await.is_some() {
            if !extra_bootstrap.is_empty() {
                let filtered: Vec<EndpointId> = extra_bootstrap
                    .into_iter()
                    .filter(|p| *p != self.id())
                    .collect();
                if let Some(sender) = self.leaderboard.read().await.as_ref().map(|a| a.sender.clone()) {
                    let _ = sender.join_peers(filtered.clone()).await;
                }
                for peer in filtered.into_iter().take(MAX_LEADERBOARD_PROBES_ON_JOIN) {
                    spawn_leaderboard_probe(self.endpoint.clone(), Arc::clone(&self.state), peer).await;
                }
            }
            return Ok(());
        }
        let peers = self.collect_bootstrap(extra_bootstrap).await;

        let topic_id = leaderboard_topic();
        let topic = self.gossip.subscribe(topic_id, peers.clone()).await?;
        let (sender, mut receiver) = topic.split();
        let state = Arc::clone(&self.state);
        let endpoint = self.endpoint.clone();
        let self_id = self.id();

        let task = tokio::spawn(async move {
            while let Some(item) = receiver.next().await {
                match item {
                    Ok(GossipEvent::Received(msg)) => {
                        let Ok(env) = GossipSealedEnvelope::from_wire_bytes(&msg.content) else {
                            continue;
                        };
                        let Ok((from_peer, plaintext)) = state.crypto.open_gossip(&topic_id, &env) else {
                            continue;
                        };
                        if from_peer == self_id {
                            continue;
                        }
                        if let Ok(GossipWireMessage::ScoreUpdate { entry }) =
                            serde_json::from_slice::<GossipWireMessage>(&plaintext)
                        {
                            if !is_valid_score_entry(&entry) {
                                continue;
                            }
                            if let Some(ref prof) = entry.profile {
                                state.insert_profile(from_peer, prof.clone()).await;
                            }
                            state.mark_online(from_peer).await;
                            state
                                .record_score_envelope(&env, from_peer, entry.clone(), true)
                                .await;
                            let _ = state.events.send(BridgeEvent::ScoreUpdate {
                                from_peer: from_peer.to_string(),
                                from_uid: synthetic_uid(&from_peer),
                                entry,
                                historical: false,
                            });
                        }
                    }
                    Ok(GossipEvent::NeighborUp(peer)) => {
                        if state.mark_online(peer).await {
                            info!("peer joined gossip mesh: {peer} (uid={})", synthetic_uid(&peer));
                        }
                        spawn_profile_probe(endpoint.clone(), Arc::clone(&state), peer).await;
                        spawn_leaderboard_probe(endpoint.clone(), Arc::clone(&state), peer).await;
                    }
                    Ok(GossipEvent::NeighborDown(peer)) => {
                        debug!("peer left gossip mesh: {peer}");
                    }
                    Ok(_) => {}
                    Err(err) => {
                        warn!("leaderboard gossip error: {err:#}");
                        break;
                    }
                }
            }
        });

        if let Some(prev) = self
            .leaderboard
            .write()
            .await
            .replace(ActiveChannel { sender, task })
        {
            prev.task.abort();
        }
        let mut probed = 0usize;
        for peer in peers {
            if probed >= MAX_LEADERBOARD_PROBES_ON_JOIN {
                break;
            }
            if spawn_leaderboard_probe(self.endpoint.clone(), Arc::clone(&self.state), peer).await {
                probed += 1;
            }
        }
        Ok(())
    }

    pub async fn publish_score(&self, entry: ScoreEntry) -> Result<()> {
        if !is_valid_score_entry(&entry) {
            bail!("invalid leaderboard score entry");
        }
        if self.leaderboard.read().await.is_none() {
            self.join_leaderboards(Vec::new()).await?;
        }
        let wire = GossipWireMessage::ScoreUpdate {
            entry: entry.clone(),
        };
        let env = self
            .state
            .crypto
            .seal_gossip(&leaderboard_topic(), &serde_json::to_vec(&wire)?)?;
        let payload = Bytes::from(env.to_wire_bytes()?);
        self.state
            .record_score_envelope(&env, self.id(), entry, true)
            .await;
        let guard = self.leaderboard.read().await;
        let active = guard
            .as_ref()
            .ok_or_else(|| anyhow!("leaderboard topic not joined"))?;
        active.sender.broadcast(payload).await?;
        Ok(())
    }

    pub async fn send_mentor_apply(
        &self,
        target: impl Into<EndpointAddr>,
        is_teacher_applying: bool,
    ) -> Result<()> {
        let addr: EndpointAddr = target.into();
        let peer_id = addr.id;
        let profile = self.state.local_profile.read().await.clone();
        match self
            .direct_rpc(
                addr,
                &DirectWireMessage::MentorApply {
                    profile,
                    is_teacher_applying,
                },
            )
            .await?
        {
            DirectWireMessage::Ack => {
                self.state.record_pending(&self.state.pending_mentor_applies, peer_id).await;
                Ok(())
            }
            other => Err(anyhow!("unexpected mentor_apply reply: {other:?}")),
        }
    }

    pub async fn send_mentor_accept(
        &self,
        target: impl Into<EndpointAddr>,
        is_teacher_accepting: bool,
    ) -> Result<()> {
        let addr: EndpointAddr = target.into();
        let peer_id = addr.id;
        let profile = self.state.local_profile.read().await.clone();
        match self
            .direct_rpc(
                addr,
                &DirectWireMessage::MentorAccept {
                    profile,
                    is_teacher_accepting,
                },
            )
            .await?
        {
            DirectWireMessage::Ack => {
                let mut peers = self.state.saved_peers.write().await;
                peers.insert(peer_id);
                if let Some(dir) = &self.state.data_dir {
                    identity::save_peers(dir, &peers)?;
                }
                Ok(())
            }
            other => Err(anyhow!("unexpected mentor_accept reply: {other:?}")),
        }
    }

    pub async fn send_mentor_refuse(&self, target: impl Into<EndpointAddr>) -> Result<()> {
        match self.direct_rpc(target, &DirectWireMessage::MentorRefuse).await? {
            DirectWireMessage::Ack => Ok(()),
            other => Err(anyhow!("unexpected mentor_refuse reply: {other:?}")),
        }
    }

    pub async fn send_mentor_dismiss(&self, target: impl Into<EndpointAddr>) -> Result<()> {
        match self.direct_rpc(target, &DirectWireMessage::MentorDismiss).await? {
            DirectWireMessage::Ack => Ok(()),
            other => Err(anyhow!("unexpected mentor_dismiss reply: {other:?}")),
        }
    }

    pub async fn send_mentor_chat(
        &self,
        target: impl Into<EndpointAddr>,
        msg: ChatPayload,
    ) -> Result<()> {
        match self
            .direct_rpc(target, &DirectWireMessage::MentorChat { msg })
            .await?
        {
            DirectWireMessage::Ack => Ok(()),
            other => Err(anyhow!("unexpected mentor_chat reply: {other:?}")),
        }
    }

    pub async fn fetch_profile(
        &self,
        target: impl Into<EndpointAddr>,
    ) -> Result<PeerProfile> {
        fetch_profile_with(&self.endpoint, &self.state, target.into()).await
    }

    async fn direct_rpc(
        &self,
        target: impl Into<EndpointAddr>,
        req: &DirectWireMessage,
    ) -> Result<DirectWireMessage> {
        match direct_rpc_with(&self.endpoint, &self.state, target.into(), req).await? {
            DirectWireMessage::RetryLater => Err(RetryableDirectError(anyhow!("peer asked to retry later")).into()),
            reply => Ok(reply),
        }
    }

    pub async fn status(&self) -> BridgeEvent {
        let channels: Vec<i32> = self.channels.read().await.keys().copied().collect();
        let saved = self.state.saved_peers.read().await;
        let profiles = self.state.peer_profiles.read().await;
        let online = self.state.online_peers.read().await;
        let mut all_ids: BTreeSet<EndpointId> = saved.clone();
        all_ids.extend(profiles.keys().copied());
        let peers = all_ids
            .into_iter()
            .map(|id| {
                let meaningful = profiles.get(&id).filter(|c| c.profile.is_meaningful());
                PeerSummary {
                    peer_id: id.to_string(),
                    uid: synthetic_uid(&id),
                    online: online.contains_key(&id),
                    profile: meaningful.map(|c| c.profile.clone()),
                    updated_at: meaningful.map(|c| c.updated_at).unwrap_or(0),
                }
            })
            .collect();
        BridgeEvent::Status {
            node_id: self.id().to_string(),
            synthetic_uid: self.synthetic_uid(),
            network: self.network_ready(),
            channels,
            peers,
        }
    }

    pub async fn join_guild_directory(&self, extra_bootstrap: Vec<EndpointId>) -> Result<()> {
        if self.guild_directory.read().await.is_some() {
            return Ok(());
        }
        let peers = self.collect_bootstrap(extra_bootstrap).await;
        let topic_id = guild_directory_topic();
        let topic = self.gossip.subscribe(topic_id, peers).await?;
        let (sender, mut receiver) = topic.split();
        let dir_sender_for_task = sender.clone();
        let state = Arc::clone(&self.state);
        let endpoint = self.endpoint.clone();
        let self_id = self.id();

        let task = tokio::spawn(async move {
            while let Some(item) = receiver.next().await {
                match item {
                    Ok(GossipEvent::Received(msg)) => {
                        let Ok(env) = GossipSealedEnvelope::from_wire_bytes(&msg.content) else {
                            continue;
                        };
                        let Ok((from_peer, plaintext)) = state.crypto.open_gossip(&topic_id, &env) else {
                            continue;
                        };
                        if from_peer == self_id {
                            continue;
                        }
                        if let Ok(GossipWireMessage::GuildAnnounce { summary }) =
                            serde_json::from_slice::<GossipWireMessage>(&plaintext)
                        {
                            if !validate_guild_summary(&from_peer, &summary) {
                                continue;
                            }
                            state.update_known_guild(summary.clone()).await;
                            state.mark_online(from_peer).await;
                            let _ = state.events.send(BridgeEvent::GuildAnnounce {
                                from_peer: from_peer.to_string(),
                                summary,
                            });
                        }
                    }
                    Ok(GossipEvent::NeighborUp(peer)) => {
                        if state.mark_online(peer).await {
                            info!("peer joined gossip mesh: {peer} (uid={})", synthetic_uid(&peer));
                        }
                        spawn_profile_probe(endpoint.clone(), Arc::clone(&state), peer).await;
                        let hosted = state.local_hosted_guild.read().await.clone();
                        if let Some(summary) = hosted {
                            let now = Instant::now();
                            let should_send = {
                                let mut last = state.last_directory_announce.write().await;
                                let due = last.is_none_or(|ts| {
                                    now.saturating_duration_since(ts) >= DIRECTORY_REANNOUNCE_COOLDOWN
                                });
                                if due {
                                    *last = Some(now);
                                }
                                due
                            };
                            if should_send {
                                if let Ok(pt) = serde_json::to_vec(&GossipWireMessage::GuildAnnounce { summary }) {
                                    if let Ok(env) = state.crypto.seal_gossip(&topic_id, &pt) {
                                        if let Ok(bytes) = env.to_wire_bytes() {
                                            let _ = dir_sender_for_task.broadcast(Bytes::from(bytes)).await;
                                        }
                                    }
                                }
                            }
                        }
                    }
                    Ok(GossipEvent::NeighborDown(peer)) => {
                        debug!("peer left gossip mesh: {peer}");
                    }
                    Ok(_) => {}
                    Err(err) => {
                        warn!("guild directory gossip error: {err:#}");
                        break;
                    }
                }
            }
        });

        let prev = self
            .guild_directory
            .write()
            .await
            .replace(ActiveChannel { sender, task });
        if let Some(old) = prev {
            old.task.abort();
        }
        Ok(())
    }

    pub async fn publish_guild_announce(&self, mut summary: GuildSummary) -> Result<()> {
        if summary.source_guild_id == 0 {
            return Err(anyhow!("source_guild_id must be non-zero"));
        }
        let self_id = self.id();
        summary.host_peer_id = self_id.to_string();
        summary.guild_key = format!("{self_id}:{}", summary.source_guild_id);
        summary.guild_id = synthetic_guild_id(&self_id, summary.source_guild_id);

        if summary.active {
            *self.state.local_hosted_guild.write().await = Some(summary.clone());
        } else {
            let mut hosted = self.state.local_hosted_guild.write().await;
            if hosted
                .as_ref()
                .is_some_and(|g| g.guild_key == summary.guild_key)
            {
                *hosted = None;
            }
        }
        if self.guild_directory.read().await.is_none() {
            self.join_guild_directory(Vec::new()).await?;
        }
        let sender = self
            .guild_directory
            .read()
            .await
            .as_ref()
            .map(|a| a.sender.clone())
            .ok_or_else(|| anyhow!("guild directory topic not joined"))?;
        let wire = GossipWireMessage::GuildAnnounce { summary };
        let env = self
            .state
            .crypto
            .seal_gossip(&guild_directory_topic(), &serde_json::to_vec(&wire)?)?;
        sender.broadcast(Bytes::from(env.to_wire_bytes()?)).await?;
        *self.state.last_directory_announce.write().await = Some(Instant::now());
        Ok(())
    }

    pub async fn join_guild(
        &self,
        guild_key: String,
        extra_bootstrap: Vec<EndpointId>,
    ) -> Result<()> {
        if guild_key.trim().is_empty() {
            return Err(anyhow!("guild_key cannot be empty"));
        }
        let mut extra = extra_bootstrap;
        if let Some((host_str, _)) = guild_key.split_once(':') {
            if let Ok(host_id) = host_str.parse::<EndpointId>() {
                if host_id != self.id() {
                    extra.push(host_id);
                }
            }
        }
        let mut seen = std::collections::HashSet::new();
        extra.retain(|id| *id != self.id() && seen.insert(*id));
        if let Some(existing) = self.guild_topics.read().await.get(&guild_key).map(|a| a.sender.clone()) {
            if !extra.is_empty() {
                let _ = existing.join_peers(extra).await;
            }
            return Ok(());
        }
        if self.guild_topics.read().await.len() >= MAX_JOINED_GUILD_TOPICS {
            return Err(anyhow!("too many joined guild topics"));
        }
        let peers = self.collect_bootstrap(extra).await;
        let topic_id = guild_topic(&guild_key);
        let topic = self.gossip.subscribe(topic_id, peers).await?;
        let (sender, mut receiver) = topic.split();
        let state = Arc::clone(&self.state);
        let endpoint = self.endpoint.clone();
        let self_id = self.id();
        let gk = guild_key.clone();

        let task = tokio::spawn(async move {
            while let Some(item) = receiver.next().await {
                match item {
                    Ok(GossipEvent::Received(msg)) => {
                        let Ok(env) = GossipSealedEnvelope::from_wire_bytes(&msg.content) else {
                            continue;
                        };
                        let Ok((from_peer, plaintext)) = state.crypto.open_gossip(&topic_id, &env) else {
                            continue;
                        };
                        if from_peer == self_id {
                            continue;
                        }
                        match serde_json::from_slice::<GossipWireMessage>(&plaintext) {
                            Ok(GossipWireMessage::GuildStateSync { snapshot })
                                if guild_key_owned_by(&gk, &from_peer)
                                    && snapshot.summary.guild_key == gk
                                    && validate_guild_summary(&from_peer, &snapshot.summary) =>
                            {
                                state.update_known_guild(snapshot.summary.clone()).await;
                                state.mark_online(from_peer).await;
                                let _ = state.events.send(BridgeEvent::GuildStateSync {
                                    from_peer: from_peer.to_string(),
                                    snapshot,
                                });
                            }
                            Ok(GossipWireMessage::GuildDisbanded { guild_key: mgk })
                                if mgk == gk && guild_key_owned_by(&gk, &from_peer) =>
                            {
                                state.known_guilds.write().await.remove(&gk);
                                let _ = state.events.send(BridgeEvent::GuildDisbanded {
                                    from_peer: from_peer.to_string(),
                                    guild_key: gk.clone(),
                                });
                            }
                            Ok(GossipWireMessage::GuildMemberLeft { guild_key: mgk })
                                if mgk == gk =>
                            {
                                state.mark_online(from_peer).await;
                                let _ = state.events.send(BridgeEvent::GuildMemberLeft {
                                    from_peer: from_peer.to_string(),
                                    from_uid: synthetic_uid(&from_peer),
                                    guild_key: gk.clone(),
                                });
                            }
                            Ok(GossipWireMessage::GuildChat {
                                guild_key: mgk,
                                msg,
                                guild_rank_level,
                            }) if mgk == gk => {
                                if let Some(ref prof) = msg.profile {
                                    state.insert_profile(from_peer, prof.clone()).await;
                                }
                                state.mark_online(from_peer).await;
                                let _ = state.events.send(BridgeEvent::GuildChat {
                                    guild_key: gk.clone(),
                                    from_peer: from_peer.to_string(),
                                    from_uid: synthetic_uid(&from_peer),
                                    msg,
                                    guild_rank_level,
                                });
                            }
                            Ok(GossipWireMessage::GuildMemberStats {
                                guild_key: mgk,
                                stats,
                            }) if mgk == gk => {
                                if let Some(ref prof) = stats.profile {
                                    state.insert_profile(from_peer, prof.clone()).await;
                                }
                                state.mark_online(from_peer).await;
                                let _ = state.events.send(BridgeEvent::GuildMemberStats {
                                    guild_key: gk.clone(),
                                    from_peer: from_peer.to_string(),
                                    from_uid: synthetic_uid(&from_peer),
                                    stats,
                                });
                            }
                            _ => {}
                        }
                    }
                    Ok(GossipEvent::NeighborUp(peer)) => {
                        if state.mark_online(peer).await {
                            info!("peer joined gossip mesh: {peer} (uid={})", synthetic_uid(&peer));
                        }
                        spawn_profile_probe(endpoint.clone(), Arc::clone(&state), peer).await;
                    }
                    Ok(GossipEvent::NeighborDown(peer)) => {
                        debug!("peer left gossip mesh: {peer}");
                    }
                    Ok(_) => {}
                    Err(err) => {
                        warn!("guild topic {gk} gossip error: {err:#}");
                        break;
                    }
                }
            }
        });

        let prev = self
            .guild_topics
            .write()
            .await
            .insert(guild_key, ActiveChannel { sender, task });
        if let Some(old) = prev {
            old.task.abort();
        }
        Ok(())
    }

    pub async fn leave_guild(&self, guild_key: String) {
        if let Some(active) = self.guild_topics.write().await.remove(&guild_key) {
            active.task.abort();
        }
    }

    async fn publish_guild_wire(&self, guild_key: &str, wire: GossipWireMessage) -> Result<()> {
        if !self.guild_topics.read().await.contains_key(guild_key) {
            self.join_guild(guild_key.to_string(), Vec::new()).await?;
        }
        let sender = self
            .guild_topics
            .read()
            .await
            .get(guild_key)
            .map(|a| a.sender.clone())
            .ok_or_else(|| anyhow!("guild topic {guild_key} not joined"))?;
        let env = self
            .state
            .crypto
            .seal_gossip(&guild_topic(guild_key), &serde_json::to_vec(&wire)?)?;
        sender.broadcast(Bytes::from(env.to_wire_bytes()?)).await?;
        Ok(())
    }

    pub async fn publish_guild_state(&self, mut snapshot: GuildSnapshot) -> Result<()> {
        if snapshot.summary.source_guild_id == 0 {
            return Err(anyhow!("source_guild_id must be non-zero"));
        }
        let self_id = self.id();
        snapshot.summary.host_peer_id = self_id.to_string();
        snapshot.summary.guild_key = format!("{self_id}:{}", snapshot.summary.source_guild_id);
        snapshot.summary.guild_id = synthetic_guild_id(&self_id, snapshot.summary.source_guild_id);
        let gk = snapshot.summary.guild_key.clone();
        if snapshot.summary.active {
            *self.state.local_hosted_guild.write().await = Some(snapshot.summary.clone());
        }
        self.publish_guild_wire(&gk, GossipWireMessage::GuildStateSync { snapshot })
            .await
    }

    pub async fn publish_guild_disband(&self, guild_key: String) -> Result<()> {
        let self_id = self.id();
        if !guild_key_owned_by(&guild_key, &self_id) {
            return Err(anyhow!("cannot disband guild not owned by this node"));
        }
        let source_id: u32 = guild_key
            .split_once(':')
            .and_then(|(_, s)| s.parse().ok())
            .ok_or_else(|| anyhow!("invalid guild_key"))?;
        let inactive = GuildSummary {
            guild_key: guild_key.clone(),
            host_peer_id: self_id.to_string(),
            guild_id: synthetic_guild_id(&self_id, source_id),
            source_guild_id: source_id,
            active: false,
            ..Default::default()
        };
        let _ = self.publish_guild_announce(inactive).await;
        if self.guild_topics.read().await.contains_key(&guild_key) {
            let _ = self
                .publish_guild_wire(
                    &guild_key,
                    GossipWireMessage::GuildDisbanded {
                        guild_key: guild_key.clone(),
                    },
                )
                .await;
            self.leave_guild(guild_key).await;
        }
        Ok(())
    }

    pub async fn publish_guild_chat(
        &self,
        guild_key: String,
        msg: ChatPayload,
        guild_rank_level: i32,
    ) -> Result<()> {
        self.publish_guild_wire(
            &guild_key,
            GossipWireMessage::GuildChat {
                guild_key: guild_key.clone(),
                msg,
                guild_rank_level,
            },
        )
        .await
    }

    pub async fn publish_guild_member_stats(
        &self,
        guild_key: String,
        stats: GuildMemberStatsPayload,
    ) -> Result<()> {
        self.publish_guild_wire(
            &guild_key,
            GossipWireMessage::GuildMemberStats {
                guild_key: guild_key.clone(),
                stats,
            },
        )
        .await
    }

    pub async fn send_guild_apply(
        &self,
        target: impl Into<EndpointAddr>,
        guild_key: String,
    ) -> Result<()> {
        let profile = self.state.local_profile.read().await.clone();
        match self
            .direct_rpc(target, &DirectWireMessage::GuildApply { guild_key, profile })
            .await?
        {
            DirectWireMessage::Ack => Ok(()),
            other => Err(anyhow!("unexpected guild_apply reply: {other:?}")),
        }
    }

    pub async fn send_guild_apply_ack(
        &self,
        target: impl Into<EndpointAddr>,
        guild_key: String,
        approved: bool,
        mut snapshot: Option<GuildSnapshot>,
    ) -> Result<()> {
        let self_id = self.id();
        if let Some(ref mut snap) = snapshot {
            snap.summary.host_peer_id = self_id.to_string();
            snap.summary.guild_key = guild_key.clone();
            snap.summary.guild_id = synthetic_guild_id(&self_id, snap.summary.source_guild_id);
        }
        match self
            .direct_rpc(
                target,
                &DirectWireMessage::GuildApplyAck {
                    guild_key,
                    approved,
                    snapshot,
                },
            )
            .await?
        {
            DirectWireMessage::Ack => Ok(()),
            other => Err(anyhow!("unexpected guild_apply_ack reply: {other:?}")),
        }
    }

    /// Tells the other members over the guild's topic. The host also gets [`Self::send_guild_leave`].
    pub async fn announce_guild_leave(&self, guild_key: String) {
        if self.guild_topics.read().await.contains_key(&guild_key) {
            let _ = self
                .publish_guild_wire(
                    &guild_key,
                    GossipWireMessage::GuildMemberLeft {
                        guild_key: guild_key.clone(),
                    },
                )
                .await;
        }
    }

    pub async fn send_guild_leave(
        &self,
        target: impl Into<EndpointAddr>,
        guild_key: String,
    ) -> Result<()> {
        match self
            .direct_rpc(target, &DirectWireMessage::GuildMemberLeave { guild_key })
            .await?
        {
            DirectWireMessage::Ack => Ok(()),
            other => Err(anyhow!("unexpected guild_leave reply: {other:?}")),
        }
    }

    pub async fn send_guild_kick(
        &self,
        target: impl Into<EndpointAddr>,
        guild_key: String,
    ) -> Result<()> {
        match self
            .direct_rpc(target, &DirectWireMessage::GuildMemberKick { guild_key })
            .await?
        {
            DirectWireMessage::Ack => Ok(()),
            other => Err(anyhow!("unexpected guild_kick reply: {other:?}")),
        }
    }

    pub async fn send_guild_invite(
        &self,
        target: impl Into<EndpointAddr>,
        mut summary: GuildSummary,
        inviter: PeerProfile,
    ) -> Result<()> {
        let self_id = self.id();
        summary.host_peer_id = self_id.to_string();
        summary.guild_key = format!("{self_id}:{}", summary.source_guild_id);
        summary.guild_id = synthetic_guild_id(&self_id, summary.source_guild_id);
        summary.active = true;
        match self
            .direct_rpc(target, &DirectWireMessage::GuildInvite { summary, inviter })
            .await?
        {
            DirectWireMessage::Ack => Ok(()),
            other => Err(anyhow!("unexpected guild_invite reply: {other:?}")),
        }
    }

    pub async fn send_guild_invite_ack(
        &self,
        target: impl Into<EndpointAddr>,
        guild_key: String,
        accepted: bool,
        profile: PeerProfile,
    ) -> Result<()> {
        match self
            .direct_rpc(
                target,
                &DirectWireMessage::GuildInviteAck {
                    guild_key,
                    accepted,
                    profile,
                },
            )
            .await?
        {
            DirectWireMessage::Ack => Ok(()),
            other => Err(anyhow!("unexpected guild_invite_ack reply: {other:?}")),
        }
    }

    pub async fn join_dorm(
        &self,
        guild_key: String,
        theme_id: i32,
        channel_id: i32,
        extra_bootstrap: Vec<EndpointId>,
    ) -> Result<()> {
        let mut extra = extra_bootstrap;
        if let Some((host_str, _)) = guild_key.split_once(':') {
            if let Ok(host_id) = host_str.parse::<EndpointId>() {
                if host_id != self.id() {
                    extra.push(host_id);
                }
            }
        }
        let mut seen = std::collections::HashSet::new();
        extra.retain(|id| *id != self.id() && seen.insert(*id));
        let key = (guild_key.clone(), theme_id, channel_id);
        if let Some(existing) = self.dorm_rooms.read().await.get(&key).map(|a| a.sender.clone()) {
            if !extra.is_empty() {
                let _ = existing.join_peers(extra).await;
            }
            return Ok(());
        }
        let peers = self.collect_bootstrap(extra).await;

        let topic_id = guild_dorm_topic(&guild_key, theme_id, channel_id);
        let topic = self.gossip.subscribe(topic_id, peers).await?;
        let (sender, mut receiver) = topic.split();
        let state = Arc::clone(&self.state);
        let endpoint = self.endpoint.clone();
        let self_id = self.id();
        let gk = guild_key.clone();

        let task = tokio::spawn(async move {
            while let Some(item) = receiver.next().await {
                match item {
                    Ok(GossipEvent::Received(msg)) => {
                        let Ok(env) = GossipSealedEnvelope::from_wire_bytes(&msg.content) else {
                            continue;
                        };
                        let Ok((from_peer, plaintext)) = state.crypto.open_gossip(&topic_id, &env) else {
                            continue;
                        };
                        if from_peer == self_id {
                            continue;
                        }
                        match serde_json::from_slice::<GossipWireMessage>(&plaintext) {
                            Ok(GossipWireMessage::DormSync { state: dorm_state })
                                if dorm_state.guild_key == gk
                                    && dorm_state.theme_id == theme_id
                                    && dorm_state.channel_id == channel_id =>
                            {
                                state.mark_online(from_peer).await;
                                let _ = state.events.send(BridgeEvent::DormSync {
                                    from_peer: from_peer.to_string(),
                                    from_uid: synthetic_uid(&from_peer),
                                    state: dorm_state,
                                });
                            }
                            Ok(GossipWireMessage::DormAction {
                                guild_key: mgk,
                                theme_id: mt,
                                channel_id: mc,
                                action_id,
                            }) if mgk == gk && mt == theme_id && mc == channel_id => {
                                state.mark_online(from_peer).await;
                                let _ = state.events.send(BridgeEvent::DormAction {
                                    from_peer: from_peer.to_string(),
                                    from_uid: synthetic_uid(&from_peer),
                                    guild_key: gk.clone(),
                                    theme_id,
                                    channel_id,
                                    action_id,
                                });
                            }
                            Ok(GossipWireMessage::DormNote {
                                guild_key: mgk,
                                theme_id: mt,
                                channel_id: mc,
                                note,
                            }) if mgk == gk && mt == theme_id && mc == channel_id => {
                                state.mark_online(from_peer).await;
                                let _ = state.events.send(BridgeEvent::DormNote {
                                    from_peer: from_peer.to_string(),
                                    from_uid: synthetic_uid(&from_peer),
                                    guild_key: gk.clone(),
                                    theme_id,
                                    channel_id,
                                    note,
                                });
                            }
                            Ok(GossipWireMessage::DormExit {
                                guild_key: mgk,
                                theme_id: mt,
                                channel_id: mc,
                            }) if mgk == gk && mt == theme_id && mc == channel_id => {
                                let _ = state.events.send(BridgeEvent::DormExit {
                                    from_peer: from_peer.to_string(),
                                    from_uid: synthetic_uid(&from_peer),
                                    guild_key: gk.clone(),
                                    theme_id,
                                    channel_id,
                                });
                            }
                            _ => {}
                        }
                    }
                    Ok(GossipEvent::NeighborUp(peer)) => {
                        if state.mark_online(peer).await {
                            info!("peer joined gossip mesh: {peer} (uid={})", synthetic_uid(&peer));
                        }
                        spawn_profile_probe(endpoint.clone(), Arc::clone(&state), peer).await;
                        let _ = state.events.send(BridgeEvent::DormNeighborUp {
                            guild_key: gk.clone(),
                            theme_id,
                            channel_id,
                        });
                    }
                    Ok(GossipEvent::NeighborDown(peer)) => {
                        debug!("peer left gossip mesh: {peer}");
                    }
                    Ok(_) => {}
                    Err(err) => {
                        warn!("guild dorm ({gk}, {theme_id}, {channel_id}) gossip error: {err:#}");
                        break;
                    }
                }
            }
        });

        let prev = self
            .dorm_rooms
            .write()
            .await
            .insert(key, ActiveChannel { sender, task });
        if let Some(old) = prev {
            old.task.abort();
        }
        Ok(())
    }

    pub async fn leave_dorm(&self, guild_key: String, theme_id: i32, channel_id: i32) {
        if let Some(active) = self
            .dorm_rooms
            .write()
            .await
            .remove(&(guild_key, theme_id, channel_id))
        {
            active.task.abort();
        }
    }

    async fn publish_dorm_wire(
        &self,
        guild_key: &str,
        theme_id: i32,
        channel_id: i32,
        wire: GossipWireMessage,
    ) -> Result<()> {
        let key = (guild_key.to_string(), theme_id, channel_id);
        if !self.dorm_rooms.read().await.contains_key(&key) {
            self.join_dorm(guild_key.to_string(), theme_id, channel_id, Vec::new())
                .await?;
        }
        let sender = self
            .dorm_rooms
            .read()
            .await
            .get(&key)
            .map(|a| a.sender.clone())
            .ok_or_else(|| anyhow!("dorm room ({guild_key}, {theme_id}, {channel_id}) not joined"))?;
        let env = self.state.crypto.seal_gossip(
            &guild_dorm_topic(guild_key, theme_id, channel_id),
            &serde_json::to_vec(&wire)?,
        )?;
        sender.broadcast(Bytes::from(env.to_wire_bytes()?)).await?;
        Ok(())
    }

    pub async fn publish_dorm_sync(&self, state: DormPeerState) -> Result<()> {
        let (gk, t, c) = (state.guild_key.clone(), state.theme_id, state.channel_id);
        self.publish_dorm_wire(&gk, t, c, GossipWireMessage::DormSync { state })
            .await
    }

    pub async fn publish_dorm_action(
        &self,
        guild_key: String,
        theme_id: i32,
        channel_id: i32,
        action_id: i32,
    ) -> Result<()> {
        self.publish_dorm_wire(
            &guild_key,
            theme_id,
            channel_id,
            GossipWireMessage::DormAction {
                guild_key: guild_key.clone(),
                theme_id,
                channel_id,
                action_id,
            },
        )
        .await
    }

    pub async fn publish_dorm_note(
        &self,
        guild_key: String,
        theme_id: i32,
        channel_id: i32,
        note: i32,
    ) -> Result<()> {
        self.publish_dorm_wire(
            &guild_key,
            theme_id,
            channel_id,
            GossipWireMessage::DormNote {
                guild_key: guild_key.clone(),
                theme_id,
                channel_id,
                note,
            },
        )
        .await
    }

    pub async fn publish_dorm_exit(
        &self,
        guild_key: String,
        theme_id: i32,
        channel_id: i32,
    ) -> Result<()> {
        self.publish_dorm_wire(
            &guild_key,
            theme_id,
            channel_id,
            GossipWireMessage::DormExit {
                guild_key: guild_key.clone(),
                theme_id,
                channel_id,
            },
        )
        .await
    }

    pub async fn join_bigworld(
        &self,
        level_id: i32,
        extra_bootstrap: Vec<EndpointId>,
    ) -> Result<()> {
        if !is_public_bigworld_hub(level_id) {
            bail!("level {level_id} is not a public Babylonia hub");
        }
        if self.bigworld_hubs.read().await.contains_key(&level_id) {
            return Ok(());
        }
        let peers = self.collect_bootstrap(extra_bootstrap).await;
        let topic_id = bigworld_hub_topic(level_id);
        let topic = self.gossip.subscribe(topic_id, peers).await?;
        let (sender, mut receiver) = topic.split();
        let state = Arc::clone(&self.state);
        let endpoint = self.endpoint.clone();
        let self_id = self.id();

        let task = tokio::spawn(async move {
            while let Some(item) = receiver.next().await {
                match item {
                    Ok(GossipEvent::Received(msg)) => {
                        let Ok(env) = GossipSealedEnvelope::from_wire_bytes(&msg.content) else {
                            continue;
                        };
                        let Ok((from_peer, plaintext)) = state.crypto.open_gossip(&topic_id, &env) else {
                            continue;
                        };
                        if from_peer == self_id {
                            continue;
                        }
                        match serde_json::from_slice::<GossipWireMessage>(&plaintext) {
                            Ok(GossipWireMessage::BigWorldSync { state: mut bw_state })
                                if bw_state.level_id == level_id
                                    && bw_state.npc_id > 0
                                    && is_valid_bigworld_pose(&bw_state) =>
                            {
                                if bw_state.parts.len() > MAX_BIGWORLD_PARTS {
                                    bw_state.parts.truncate(MAX_BIGWORLD_PARTS);
                                }
                                state.mark_online(from_peer).await;
                                let _ = state.events.send(BridgeEvent::BigWorldSync {
                                    from_peer: from_peer.to_string(),
                                    from_uid: synthetic_uid(&from_peer),
                                    state: bw_state,
                                });
                            }
                            Ok(GossipWireMessage::BigWorldExit { level_id: msg_level })
                                if msg_level == level_id =>
                            {
                                let _ = state.events.send(BridgeEvent::BigWorldExit {
                                    from_peer: from_peer.to_string(),
                                    from_uid: synthetic_uid(&from_peer),
                                    level_id,
                                });
                            }
                            Ok(GossipWireMessage::BigWorldChat {
                                level_id: msg_level,
                                msg,
                            }) if msg_level == level_id && !is_slash_command(&msg) => {
                                if let Some(ref prof) = msg.profile {
                                    state.insert_profile(from_peer, prof.clone()).await;
                                }
                                state.mark_online(from_peer).await;
                                let _ = state.events.send(BridgeEvent::BigWorldChat {
                                    level_id,
                                    from_peer: from_peer.to_string(),
                                    from_uid: synthetic_uid(&from_peer),
                                    msg,
                                });
                            }
                            Ok(GossipWireMessage::BigWorldBehavior {
                                level_id: msg_level,
                                behavior,
                            }) if msg_level == level_id && is_valid_bigworld_behavior(&behavior) => {
                                state.mark_online(from_peer).await;
                                let _ = state.events.send(BridgeEvent::BigWorldBehavior {
                                    level_id,
                                    from_peer: from_peer.to_string(),
                                    from_uid: synthetic_uid(&from_peer),
                                    behavior,
                                });
                            }
                            _ => {}
                        }
                    }
                    Ok(GossipEvent::NeighborUp(peer)) => {
                        if state.mark_online(peer).await {
                            info!("peer joined gossip mesh: {peer} (uid={})", synthetic_uid(&peer));
                        }
                        spawn_profile_probe(endpoint.clone(), Arc::clone(&state), peer).await;
                    }
                    Ok(GossipEvent::NeighborDown(peer)) => {
                        debug!("peer left gossip mesh: {peer}");
                    }
                    Ok(_) => {}
                    Err(err) => {
                        warn!("bigworld hub {level_id} gossip error: {err:#}");
                        break;
                    }
                }
            }
        });

        let prev = self
            .bigworld_hubs
            .write()
            .await
            .insert(level_id, ActiveChannel { sender, task });
        if let Some(old) = prev {
            old.task.abort();
        }
        Ok(())
    }

    pub async fn leave_bigworld(&self, level_id: i32) {
        if let Some(active) = self.bigworld_hubs.write().await.remove(&level_id) {
            active.task.abort();
        }
    }

    async fn publish_bigworld_wire(&self, level_id: i32, wire: GossipWireMessage) -> Result<()> {
        if !is_public_bigworld_hub(level_id) {
            bail!("level {level_id} is not a public Babylonia hub");
        }
        if !self.bigworld_hubs.read().await.contains_key(&level_id) {
            self.join_bigworld(level_id, Vec::new()).await?;
        }
        let sender = self
            .bigworld_hubs
            .read()
            .await
            .get(&level_id)
            .map(|a| a.sender.clone())
            .ok_or_else(|| anyhow!("bigworld hub {level_id} not joined"))?;
        let env = self
            .state
            .crypto
            .seal_gossip(&bigworld_hub_topic(level_id), &serde_json::to_vec(&wire)?)?;
        sender.broadcast(Bytes::from(env.to_wire_bytes()?)).await?;
        Ok(())
    }

    pub async fn publish_bigworld_sync(&self, mut state: BigWorldPeerState) -> Result<()> {
        if !is_public_bigworld_hub(state.level_id) {
            bail!("level {} is not a public Babylonia hub", state.level_id);
        }
        if state.npc_id <= 0 || !is_valid_bigworld_pose(&state) {
            bail!("invalid bigworld peer state");
        }
        if state.parts.len() > MAX_BIGWORLD_PARTS {
            state.parts.truncate(MAX_BIGWORLD_PARTS);
        }
        let level_id = state.level_id;
        self.publish_bigworld_wire(level_id, GossipWireMessage::BigWorldSync { state })
            .await
    }

    pub async fn publish_bigworld_exit(&self, level_id: i32) -> Result<()> {
        if !is_public_bigworld_hub(level_id) {
            return Ok(());
        }
        let sender = self
            .bigworld_hubs
            .read()
            .await
            .get(&level_id)
            .map(|a| a.sender.clone());
        let Some(sender) = sender else {
            return Ok(());
        };
        let wire = GossipWireMessage::BigWorldExit { level_id };
        let env = self
            .state
            .crypto
            .seal_gossip(&bigworld_hub_topic(level_id), &serde_json::to_vec(&wire)?)?;
        sender.broadcast(Bytes::from(env.to_wire_bytes()?)).await?;
        Ok(())
    }

    pub async fn publish_bigworld_chat(&self, level_id: i32, msg: ChatPayload) -> Result<()> {
        if !is_public_bigworld_hub(level_id) {
            bail!("level {level_id} is not a public Babylonia hub");
        }
        if is_slash_command(&msg) {
            return Ok(());
        }
        self.publish_bigworld_wire(level_id, GossipWireMessage::BigWorldChat { level_id, msg })
            .await
    }

    pub async fn publish_bigworld_behavior(
        &self,
        level_id: i32,
        behavior: BigWorldBehaviorPayload,
    ) -> Result<()> {
        if !is_public_bigworld_hub(level_id) {
            bail!("level {level_id} is not a public Babylonia hub");
        }
        if !is_valid_bigworld_behavior(&behavior) {
            bail!("invalid bigworld behavior payload");
        }
        self.publish_bigworld_wire(
            level_id,
            GossipWireMessage::BigWorldBehavior { level_id, behavior },
        )
        .await
    }

    pub async fn join_relink_recruit(&self, extra_bootstrap: Vec<EndpointId>) -> Result<()> {
        if self.relink_recruit.read().await.is_some() {
            if !extra_bootstrap.is_empty() {
                let filtered: Vec<EndpointId> = extra_bootstrap
                    .into_iter()
                    .filter(|p| *p != self.id())
                    .collect();
                if let Some(sender) = self.relink_recruit.read().await.as_ref().map(|a| a.sender.clone()) {
                    let _ = sender.join_peers(filtered).await;
                }
            }
            return Ok(());
        }
        let peers = self.collect_bootstrap(extra_bootstrap).await;
        let topic_id = relink_recruit_topic();
        let topic = self.gossip.subscribe(topic_id, peers).await?;
        let (sender, mut receiver) = topic.split();
        let recruit_sender_for_task = sender.clone();
        let state = Arc::clone(&self.state);
        let endpoint = self.endpoint.clone();
        let self_id = self.id();

        let task = tokio::spawn(async move {
            while let Some(item) = receiver.next().await {
                match item {
                    Ok(GossipEvent::Received(msg)) => {
                        let Ok(env) = GossipSealedEnvelope::from_wire_bytes(&msg.content) else {
                            continue;
                        };
                        let Ok((from_peer, plaintext)) = state.crypto.open_gossip(&topic_id, &env) else {
                            continue;
                        };
                        if from_peer == self_id {
                            continue;
                        }
                        if let Ok(GossipWireMessage::RelinkRecruit { listing }) =
                            serde_json::from_slice::<GossipWireMessage>(&plaintext)
                        {
                            if !validate_relink_recruit_listing(&from_peer, &listing) {
                                continue;
                            }
                            state.mark_online(from_peer).await;
                            let _ = state.events.send(BridgeEvent::RelinkRecruit {
                                from_peer: from_peer.to_string(),
                                from_uid: synthetic_uid(&from_peer),
                                listing,
                            });
                        }
                    }
                    Ok(GossipEvent::NeighborUp(peer)) => {
                        if state.mark_online(peer).await {
                            info!("peer joined gossip mesh: {peer} (uid={})", synthetic_uid(&peer));
                        }
                        spawn_profile_probe(endpoint.clone(), Arc::clone(&state), peer).await;
                        let hosted = state.local_relink_recruit.read().await.clone();
                        if let Some(listing) = hosted {
                            let now = Instant::now();
                            let should_send = {
                                let mut last = state.last_relink_recruit_announce.write().await;
                                let due = last.is_none_or(|ts| {
                                    now.saturating_duration_since(ts)
                                        >= RELINK_RECRUIT_REANNOUNCE_COOLDOWN
                                });
                                if due {
                                    *last = Some(now);
                                }
                                due
                            };
                            if should_send {
                                if let Ok(pt) =
                                    serde_json::to_vec(&GossipWireMessage::RelinkRecruit { listing })
                                {
                                    if let Ok(env) = state.crypto.seal_gossip(&topic_id, &pt) {
                                        if let Ok(bytes) = env.to_wire_bytes() {
                                            let _ = recruit_sender_for_task
                                                .broadcast(Bytes::from(bytes))
                                                .await;
                                        }
                                    }
                                }
                            }
                        }
                    }
                    Ok(GossipEvent::NeighborDown(peer)) => {
                        debug!("peer left relink recruit gossip mesh: {peer}");
                    }
                    Ok(_) => {}
                    Err(err) => {
                        warn!("relink recruit gossip error: {err:#}");
                        break;
                    }
                }
            }
        });

        let prev = self
            .relink_recruit
            .write()
            .await
            .replace(ActiveChannel { sender, task });
        if let Some(old) = prev {
            old.task.abort();
        }
        Ok(())
    }

    pub async fn leave_relink_recruit(&self) {
        *self.state.local_relink_recruit.write().await = None;
        if let Some(active) = self.relink_recruit.write().await.take() {
            active.task.abort();
        }
    }

    pub async fn publish_relink_recruit(&self, mut listing: RelinkRecruitListing) -> Result<()> {
        let self_id = self.id();
        listing.host_peer_id = self_id.to_string();
        if listing.updated_at <= 0 {
            listing.updated_at = unix_now_secs();
        }
        if !validate_relink_recruit_listing(&self_id, &listing) {
            bail!("invalid relink recruit listing");
        }
        if listing.active {
            *self.state.local_relink_recruit.write().await = Some(listing.clone());
        } else {
            let mut hosted = self.state.local_relink_recruit.write().await;
            if hosted
                .as_ref()
                .is_some_and(|l| l.room_id == listing.room_id)
            {
                *hosted = None;
            }
        }
        if self.relink_recruit.read().await.is_none() {
            self.join_relink_recruit(Vec::new()).await?;
        }
        let sender = self
            .relink_recruit
            .read()
            .await
            .as_ref()
            .map(|a| a.sender.clone())
            .ok_or_else(|| anyhow!("relink recruit topic not joined"))?;
        let wire = GossipWireMessage::RelinkRecruit { listing };
        let env = self
            .state
            .crypto
            .seal_gossip(&relink_recruit_topic(), &serde_json::to_vec(&wire)?)?;
        sender.broadcast(Bytes::from(env.to_wire_bytes()?)).await?;
        *self.state.last_relink_recruit_announce.write().await = Some(Instant::now());
        Ok(())
    }

    pub async fn send_relink_room_join(
        &self,
        target: impl Into<EndpointAddr>,
        room_id: String,
        payload_json: String,
    ) -> Result<()> {
        if !is_valid_relink_id(&room_id) {
            bail!("invalid room_id");
        }
        let payload = parse_relink_json(&payload_json)?;
        let profile = self.state.local_profile.read().await.clone();
        match self
            .direct_rpc(
                target,
                &DirectWireMessage::RelinkRoomJoin {
                    room_id,
                    profile,
                    payload,
                },
            )
            .await?
        {
            DirectWireMessage::Ack => Ok(()),
            other => Err(anyhow!("unexpected relink_room_join reply: {other:?}")),
        }
    }

    pub async fn send_relink_room_join_ack(
        &self,
        target: impl Into<EndpointAddr>,
        room_id: String,
        accepted: bool,
        code: i32,
        payload_json: String,
    ) -> Result<()> {
        if !is_valid_relink_id(&room_id) {
            bail!("invalid room_id");
        }
        let payload = parse_relink_json(&payload_json)?;
        match self
            .direct_rpc(
                target,
                &DirectWireMessage::RelinkRoomJoinAck {
                    room_id,
                    accepted,
                    code,
                    payload,
                },
            )
            .await?
        {
            DirectWireMessage::Ack => Ok(()),
            other => Err(anyhow!("unexpected relink_room_join_ack reply: {other:?}")),
        }
    }

    pub async fn send_relink_room_leave(
        &self,
        target: impl Into<EndpointAddr>,
        room_id: String,
        reason: i32,
    ) -> Result<()> {
        if !is_valid_relink_id(&room_id) {
            bail!("invalid room_id");
        }
        match self
            .direct_rpc(target, &DirectWireMessage::RelinkRoomLeave { room_id, reason })
            .await?
        {
            DirectWireMessage::Ack => Ok(()),
            other => Err(anyhow!("unexpected relink_room_leave reply: {other:?}")),
        }
    }

    pub async fn send_relink_room_kick(
        &self,
        target: impl Into<EndpointAddr>,
        room_id: String,
        reason: i32,
    ) -> Result<()> {
        if !is_valid_relink_id(&room_id) {
            bail!("invalid room_id");
        }
        match self
            .direct_rpc(target, &DirectWireMessage::RelinkRoomKick { room_id, reason })
            .await?
        {
            DirectWireMessage::Ack => Ok(()),
            other => Err(anyhow!("unexpected relink_room_kick reply: {other:?}")),
        }
    }

    pub async fn send_relink_room_invite(
        &self,
        target: impl Into<EndpointAddr>,
        room_id: String,
        world_id: i32,
        sub_mode: i32,
        payload_json: String,
    ) -> Result<()> {
        if !is_valid_relink_id(&room_id) || world_id <= 0 {
            bail!("invalid relink_room_invite arguments");
        }
        let payload = parse_relink_json(&payload_json)?;
        let inviter = self.state.local_profile.read().await.clone();
        match self
            .direct_rpc(
                target,
                &DirectWireMessage::RelinkRoomInvite {
                    room_id,
                    world_id,
                    sub_mode,
                    inviter,
                    payload,
                },
            )
            .await?
        {
            DirectWireMessage::Ack => Ok(()),
            other => Err(anyhow!("unexpected relink_room_invite reply: {other:?}")),
        }
    }

    pub async fn send_relink_room_action(
        &self,
        target: impl Into<EndpointAddr>,
        room_id: String,
        action: String,
        payload_json: String,
    ) -> Result<()> {
        if !is_valid_relink_id(&room_id)
            || action.is_empty()
            || action.len() > MAX_RELINK_ACTION_LEN
        {
            bail!("invalid relink_room_action arguments");
        }
        let payload = parse_relink_json(&payload_json)?;
        match self
            .direct_rpc(
                target,
                &DirectWireMessage::RelinkRoomAction {
                    room_id,
                    action,
                    payload,
                },
            )
            .await?
        {
            DirectWireMessage::Ack => Ok(()),
            other => Err(anyhow!("unexpected relink_room_action reply: {other:?}")),
        }
    }

    pub async fn send_relink_room_state(
        &self,
        target: impl Into<EndpointAddr>,
        room_id: String,
        seq: u64,
        is_delta: bool,
        payload_json: String,
    ) -> Result<()> {
        if !is_valid_relink_id(&room_id) {
            bail!("invalid room_id");
        }
        let payload = parse_relink_json(&payload_json)?;
        match self
            .direct_rpc(
                target,
                &DirectWireMessage::RelinkRoomState {
                    room_id,
                    seq,
                    is_delta,
                    payload,
                },
            )
            .await?
        {
            DirectWireMessage::Ack => Ok(()),
            other => Err(anyhow!("unexpected relink_room_state reply: {other:?}")),
        }
    }

    pub async fn send_relink_fight_start(
        &self,
        target: impl Into<EndpointAddr>,
        room_id: String,
        fight_id: String,
        payload_json: String,
    ) -> Result<()> {
        if !is_valid_relink_id(&room_id) || !is_valid_relink_id(&fight_id) {
            bail!("invalid room_id or fight_id");
        }
        let payload = parse_relink_json(&payload_json)?;
        match self
            .direct_rpc(
                target,
                &DirectWireMessage::RelinkFightStart {
                    room_id,
                    fight_id,
                    payload,
                },
            )
            .await?
        {
            DirectWireMessage::Ack => Ok(()),
            other => Err(anyhow!("unexpected relink_fight_start reply: {other:?}")),
        }
    }

    pub async fn watch_relink_room(&self, room_id: String, peers: Vec<EndpointId>) -> Result<()> {
        self.watch_relink_room_with_interval(
            room_id,
            peers,
            RELINK_ROOM_PING_INTERVAL,
            RELINK_ROOM_PING_TIMEOUT,
        )
        .await
    }

    pub async fn watch_relink_room_with_interval(
        &self,
        room_id: String,
        peers: Vec<EndpointId>,
        ping_interval: Duration,
        ping_timeout: Duration,
    ) -> Result<()> {
        if !is_valid_relink_id(&room_id) {
            bail!("invalid room_id");
        }
        let self_id = self.id();
        let mut unique: Vec<EndpointId> = Vec::new();
        for peer in peers {
            if peer != self_id && !unique.contains(&peer) && unique.len() < 8 {
                unique.push(peer);
            }
        }
        {
            let mut guard = self.watched_relink_rooms.write().await;
            guard.retain(|_, handle| !handle.is_finished());
            if let Some(old) = guard.remove(&room_id) {
                old.abort();
            }
            if unique.is_empty() {
                return Ok(());
            }
            if guard.len() >= MAX_WATCHED_RELINK_ROOMS {
                bail!("too many watched relink rooms");
            }
        }

        let endpoint = self.endpoint.clone();
        let state = Arc::clone(&self.state);
        let rid = room_id.clone();
        let task = tokio::spawn(async move {
            let mut misses: HashMap<EndpointId, u8> =
                unique.into_iter().map(|id| (id, 0u8)).collect();
            let mut ticker = tokio::time::interval(ping_interval);
            ticker.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
            ticker.tick().await;
            while !misses.is_empty() {
                ticker.tick().await;
                let current_peers: Vec<EndpointId> = misses.keys().copied().collect();
                let mut dropped = Vec::new();
                for peer in current_peers {
                    let res = tokio::time::timeout(
                        ping_timeout,
                        direct_rpc_with(
                            &endpoint,
                            &state,
                            peer.into(),
                            &DirectWireMessage::RelinkRoomPing {
                                room_id: rid.clone(),
                            },
                        ),
                    )
                    .await;
                    match res {
                        Ok(Ok(DirectWireMessage::Ack)) => {
                            state.mark_online(peer).await;
                            if let Some(count) = misses.get_mut(&peer) {
                                *count = 0;
                            }
                        }
                        _ => {
                            let count = misses.entry(peer).or_insert(0);
                            *count = count.saturating_add(1);
                            if *count >= RELINK_ROOM_PING_MAX_MISSES {
                                dropped.push(peer);
                            }
                        }
                    }
                }
                for peer in dropped {
                    misses.remove(&peer);
                    let peer_str = peer.to_string();
                    let uid = synthetic_uid(&peer);
                    let _ = state.events.send(BridgeEvent::RelinkRoomPeerDisconnected {
                        room_id: rid.clone(),
                        peer_id: peer_str,
                        uid,
                        reason: "ping_timeout".to_string(),
                    });
                }
            }
        });
        if let Some(old) = self.watched_relink_rooms.write().await.insert(room_id, task) {
            old.abort();
        }
        Ok(())
    }

    pub async fn unwatch_relink_room(&self, room_id: &str) {
        if let Some(task) = self.watched_relink_rooms.write().await.remove(room_id) {
            task.abort();
        }
    }

    pub fn emit_relink_room_peer_disconnected(
        &self,
        room_id: String,
        peer_id: EndpointId,
        reason: &str,
    ) {
        let peer_str = peer_id.to_string();
        let uid = synthetic_uid(&peer_id);
        let _ = self.state.events.send(BridgeEvent::RelinkRoomPeerDisconnected {
            room_id,
            peer_id: peer_str,
            uid,
            reason: reason.to_string(),
        });
    }

    pub async fn join_relink_fight(
        &self,
        fight_id: String,
        local_ctrl_id: u8,
        peers: Vec<RelinkFightPeer>,
    ) -> Result<()> {
        self.fights
            .join_fight(fight_id, local_ctrl_id, peers)
            .await
    }

    pub async fn leave_relink_fight(&self, fight_id: &str) {
        self.fights.leave_fight(fight_id).await;
    }

    pub async fn send_relink_fight_frame(
        &self,
        fight_id: &str,
        from_ctrl_id: u8,
        to_ctrl_id: u8,
        packet_name: String,
        payload: Vec<u8>,
    ) -> Result<()> {
        self.fights
            .send_frame(fight_id, from_ctrl_id, to_ctrl_id, packet_name, payload)
            .await
    }

    pub async fn shutdown(self) -> Result<()> {
        self.state.probe_slots.close();
        for (_, task) in self.watched_relink_rooms.write().await.drain() {
            task.abort();
        }
        self.fights.shutdown().await;
        for (_, active) in self.channels.write().await.drain() {
            active.task.abort();
        }
        if let Some(active) = self.leaderboard.write().await.take() {
            active.task.abort();
        }
        if let Some(active) = self.guild_directory.write().await.take() {
            active.task.abort();
        }
        if let Some(active) = self.relink_recruit.write().await.take() {
            active.task.abort();
        }
        for (_, active) in self.guild_topics.write().await.drain() {
            active.task.abort();
        }
        for (_, active) in self.dorm_rooms.write().await.drain() {
            active.task.abort();
        }
        for (_, active) in self.bigworld_hubs.write().await.drain() {
            active.task.abort();
        }
        self.router.shutdown().await?;
        Ok(())
    }
}

async fn direct_frame_rpc_with(
    endpoint: &Endpoint,
    target: EndpointAddr,
    frame: &DirectFrame,
) -> Result<DirectFrame> {
    let encoded = frame.to_wire_bytes()?;
    ensure_direct_frame_size(&encoded)?;
    let (conn, mut recv) = async {
        let conn = tokio::time::timeout(DIRECT_RPC_TIMEOUT, endpoint.connect(target, DIRECT_ALPN))
            .await.context("direct_frame_rpc connect timeout")??;
        let (mut send, recv) = tokio::time::timeout(DIRECT_RPC_TIMEOUT, conn.open_bi())
            .await.context("direct_frame_rpc open_bi timeout")??;
        tokio::time::timeout(DIRECT_RPC_TIMEOUT, send.write_all(&encoded))
            .await.context("direct_frame_rpc write timeout")??;
        send.finish()?;
        Ok((conn, recv))
    }.await.map_err(RetryableDirectError)?;
    let raw = tokio::time::timeout(DIRECT_RPC_TIMEOUT, recv.read_to_end(MAX_WIRE_BYTES))
        .await.context("direct_frame_rpc read timeout").map_err(RetryableDirectError)?
        .map_err(|err| match err {
            ReadToEndError::TooLong => anyhow::Error::from(err),
            ReadToEndError::Read(_) => RetryableDirectError(err.into()).into(),
        })?;
    let reply = DirectFrame::from_wire_bytes(&raw)?;
    conn.close(0u32.into(), b"done");
    Ok(reply)
}

fn ensure_direct_frame_size(encoded: &[u8]) -> Result<()> {
    anyhow::ensure!(encoded.len() <= MAX_WIRE_BYTES, "direct frame exceeds wire size limit");
    Ok(())
}

async fn ensure_peer_kem_key_with(
    endpoint: &Endpoint,
    state: &SharedState,
    target: EndpointAddr,
) -> Result<EncapsulationKey<MlKem1024>> {
    let peer_id = target.id;
    if let Some(ek) = state
        .peer_kem_keys
        .read()
        .await
        .get(&peer_id)
        .map(|(ek, _)| ek.clone())
    {
        return Ok(ek);
    }
    let reply = direct_frame_rpc_with(
        endpoint,
        target,
        &DirectFrame::PqKeyExchange {
            ann: state.crypto.key_announcement(),
        },
    )
    .await?;
    match reply {
        DirectFrame::PqKeyExchange { ann } => {
            let ek = CryptoEngine::verify_key_announcement(&peer_id, &ann)?;
            state.insert_kem_key(peer_id, ek.clone()).await;
            Ok(ek)
        }
        other => Err(anyhow!("unexpected PQ key exchange reply: {other:?}")),
    }
}

async fn direct_rpc_with(
    endpoint: &Endpoint,
    state: &SharedState,
    addr: EndpointAddr,
    req: &DirectWireMessage,
) -> Result<DirectWireMessage> {
    let peer_id = addr.id;
    let plaintext = serde_json::to_vec(req)?;
    let mut peer_ek = ensure_peer_kem_key_with(endpoint, state, addr.clone()).await?;

    for attempt in 0..2 {
        let env = state.crypto.seal_direct(&peer_id, &peer_ek, &plaintext)?;
        let reply_frame =
            direct_frame_rpc_with(endpoint, addr.clone(), &DirectFrame::Sealed { env }).await?;
        match reply_frame {
            DirectFrame::Sealed { env: reply_env } => {
                let reply_pt = state.crypto.open_direct(&peer_id, &reply_env)?;
                return Ok(serde_json::from_slice(&reply_pt)?);
            }
            DirectFrame::RekeyRequired { ann } if attempt == 0 => {
                let ek = CryptoEngine::verify_key_announcement(&peer_id, &ann)?;
                state.insert_kem_key(peer_id, ek.clone()).await;
                let _ = direct_frame_rpc_with(
                    endpoint,
                    addr.clone(),
                    &DirectFrame::PqKeyExchange {
                        ann: state.crypto.key_announcement(),
                    },
                )
                .await?;
                peer_ek = ek;
            }
            other => return Err(anyhow!("unexpected direct frame reply: {other:?}")),
        }
    }
    Err(anyhow!("direct PQ RPC failed after rekey retry"))
}

async fn fetch_profile_with(
    endpoint: &Endpoint,
    state: &SharedState,
    addr: EndpointAddr,
) -> Result<PeerProfile> {
    let peer_id = addr.id;
    let reply = direct_rpc_with(endpoint, state, addr, &DirectWireMessage::GetProfile).await?;
    match reply {
        DirectWireMessage::Profile { profile } => {
            state.insert_profile(peer_id, profile.clone()).await;
            state.mark_online(peer_id).await;
            let _ = state.events.send(BridgeEvent::PeerProfile {
                peer_id: peer_id.to_string(),
                uid: synthetic_uid(&peer_id),
                online: true,
                profile: profile.clone(),
            });
            Ok(profile)
        }
        other => Err(anyhow!("unexpected profile reply: {other:?}")),
    }
}

async fn spawn_profile_probe(endpoint: Endpoint, state: Arc<SharedState>, peer_id: EndpointId) -> bool {
    if peer_id == endpoint.id() {
        return false;
    }
    let Ok(permit) = Arc::clone(&state.probe_slots).try_acquire_owned() else {
        return false;
    };
    if !state.try_claim_profile_probe(peer_id).await {
        drop(permit);
        return false;
    }
    tokio::spawn(async move {
        let _permit = permit;
        match tokio::time::timeout(
            PROFILE_PROBE_TIMEOUT,
            fetch_profile_with(&endpoint, &state, peer_id.into()),
        )
        .await
        {
            Ok(Ok(profile)) => {
                info!(
                    "peer profile synced: {peer_id} (uid={}, name={:?})",
                    synthetic_uid(&peer_id),
                    sanitize_log_name(&profile.name)
                );
            }
            Ok(Err(err)) => {
                debug!("background profile probe for {peer_id} failed: {err:#}");
            }
            Err(_) => {
                debug!("background profile probe for {peer_id} timed out");
            }
        }
    });
    true
}

async fn fetch_channel_history_with(
    endpoint: &Endpoint,
    state: &SharedState,
    addr: EndpointAddr,
    channel: i32,
) -> Result<usize> {
    if !is_valid_world_channel(channel) {
        return Ok(0);
    }
    let reply = direct_rpc_with(
        endpoint,
        state,
        addr,
        &DirectWireMessage::GetChannelHistory { channel },
    )
    .await?;
    let DirectWireMessage::ChannelHistory {
        channel: reply_channel,
        envelopes_hex,
    } = reply
    else {
        return Err(anyhow!("unexpected channel history reply: {reply:?}"));
    };
    if reply_channel != channel {
        return Ok(0);
    }
    let topic_id = channel_topic(channel);
    let mut newly_added = Vec::new();
    let mut profiles_inserted = false;
    for hex_env in envelopes_hex.into_iter().take(MAX_CHANNEL_HISTORY) {
        if hex_env.len() > MAX_HISTORY_ENVELOPE_BYTES * 2 {
            continue;
        }
        let Ok(wire) = hex::decode(&hex_env) else {
            continue;
        };
        if wire.len() > MAX_HISTORY_ENVELOPE_BYTES {
            continue;
        }
        let Ok(env) = GossipSealedEnvelope::from_wire_bytes(&wire) else {
            continue;
        };
        let Ok((from_peer, plaintext)) =
            state
                .crypto
                .open_historical_gossip(&topic_id, &env, HISTORY_MAX_AGE_MS)
        else {
            continue;
        };
        let Ok(GossipWireMessage::WorldChat {
            channel: msg_channel,
            msg,
        }) = serde_json::from_slice::<GossipWireMessage>(&plaintext)
        else {
            continue;
        };
        if msg_channel != channel || is_slash_command(&msg) {
            continue;
        }
        if from_peer != endpoint.id() {
            if let Some(ref prof) = msg.profile {
                if state
                    .insert_profile_if_absent(from_peer, prof.clone(), (env.timestamp_ms / 1000).max(0))
                    .await
                {
                    profiles_inserted = true;
                }
            }
        }
        if let Some(item) = state
            .record_channel_envelope(channel, &env, from_peer, msg, false)
            .await
        {
            newly_added.push(item);
        }
    }
    if profiles_inserted {
        state.persist_peer_profiles().await;
    }
    let count = newly_added.len();
    if count > 0 {
        state.persist_channel_history().await;
        newly_added.sort_by_key(|item| item.msg.create_time);
        let _ = state.events.send(BridgeEvent::WorldChatHistory {
            channel,
            messages: newly_added,
        });
    }
    Ok(count)
}

async fn spawn_history_probe(
    endpoint: Endpoint,
    state: Arc<SharedState>,
    peer_id: EndpointId,
    channel: i32,
) -> bool {
    if peer_id == endpoint.id() || !is_valid_world_channel(channel) {
        return false;
    }
    let Ok(permit) = Arc::clone(&state.probe_slots).try_acquire_owned() else {
        return false;
    };
    if !state.try_claim_history_probe(peer_id, channel).await {
        drop(permit);
        return false;
    }
    tokio::spawn(async move {
        let _permit = permit;
        match tokio::time::timeout(
            HISTORY_PROBE_TIMEOUT,
            fetch_channel_history_with(&endpoint, &state, peer_id.into(), channel),
        )
        .await
        {
            Ok(Ok(count)) if count > 0 => {
                info!("synced {count} historical world chat message(s) for ch{channel} from {peer_id}");
            }
            Ok(Ok(_)) => {}
            Ok(Err(err)) => {
                debug!("background history sync for ch{channel} from {peer_id} failed: {err:#}");
            }
            Err(_) => {
                debug!("background history sync for ch{channel} from {peer_id} timed out");
            }
        }
    });
    true
}

async fn fetch_leaderboard_snapshot_with(
    endpoint: &Endpoint,
    state: &SharedState,
    target: EndpointAddr,
) -> Result<usize> {
    let mut envelopes_hex: Vec<String> = Vec::new();
    match direct_rpc_with(
        endpoint,
        state,
        target.clone(),
        &DirectWireMessage::GetLeaderboardSnapshotPage { cursor: 0 },
    )
    .await
    {
        Ok(DirectWireMessage::LeaderboardSnapshotPage {
            envelopes_hex: first_page,
            mut next_cursor,
        }) => {
            let mut prev_cursor = 0usize;
            envelopes_hex.extend(first_page);
            for _ in 1..MAX_LEADERBOARD_SYNC_PAGES {
                let Some(cursor) = next_cursor else {
                    break;
                };
                if cursor <= prev_cursor || envelopes_hex.len() >= MAX_LEADERBOARD_ENTRIES {
                    break;
                }
                prev_cursor = cursor;
                match tokio::time::timeout(
                    LEADERBOARD_PAGE_TIMEOUT,
                    direct_rpc_with(
                        endpoint,
                        state,
                        target.clone(),
                        &DirectWireMessage::GetLeaderboardSnapshotPage { cursor },
                    ),
                )
                .await
                {
                    Ok(Ok(DirectWireMessage::LeaderboardSnapshotPage {
                        envelopes_hex: page,
                        next_cursor: next,
                    })) => {
                        if page.is_empty() {
                            break;
                        }
                        envelopes_hex.extend(page);
                        next_cursor = next;
                    }
                    Ok(Ok(_)) | Ok(Err(_)) | Err(_) => break,
                }
            }
        }
        Ok(DirectWireMessage::LeaderboardSnapshot {
            envelopes_hex: legacy,
        }) => {
            envelopes_hex = legacy;
        }
        Ok(other) => {
            return Err(anyhow!("unexpected leaderboard snapshot reply: {other:?}"));
        }
        Err(err) => {
            let msg = format!("{err:#}").to_ascii_lowercase();
            if msg.contains("timeout") || msg.contains("timed out") {
                return Err(err);
            }
            // Fallback for older peers that only implement GetLeaderboardSnapshot.
            let reply = direct_rpc_with(
                endpoint,
                state,
                target,
                &DirectWireMessage::GetLeaderboardSnapshot,
            )
            .await?;
            let DirectWireMessage::LeaderboardSnapshot {
                envelopes_hex: legacy,
            } = reply
            else {
                return Err(anyhow!("unexpected leaderboard snapshot reply: {reply:?}"));
            };
            envelopes_hex = legacy;
        }
    }
    let topic_id = leaderboard_topic();
    let self_id = endpoint.id();
    let mut accepted_count = 0usize;
    let mut newly_added_remote: Vec<(EndpointId, ScoreEntry)> = Vec::new();
    let mut profiles_inserted = false;
    for hex_env in envelopes_hex.into_iter().take(MAX_LEADERBOARD_ENTRIES) {
        if hex_env.len() > MAX_LEADERBOARD_ENVELOPE_BYTES * 2 {
            continue;
        }
        let Ok(wire) = hex::decode(&hex_env) else {
            continue;
        };
        if wire.len() > MAX_LEADERBOARD_ENVELOPE_BYTES {
            continue;
        }
        let Ok(env) = GossipSealedEnvelope::from_wire_bytes(&wire) else {
            continue;
        };
        let Ok((from_peer, plaintext)) =
            state
                .crypto
                .open_historical_gossip(&topic_id, &env, LEADERBOARD_MAX_AGE_MS)
        else {
            continue;
        };
        let Ok(GossipWireMessage::ScoreUpdate { entry }) =
            serde_json::from_slice::<GossipWireMessage>(&plaintext)
        else {
            continue;
        };
        if !is_valid_score_entry(&entry) {
            continue;
        }
        if from_peer != self_id {
            if let Some(ref prof) = entry.profile {
                if state
                    .insert_profile_if_absent(from_peer, prof.clone(), (env.timestamp_ms / 1000).max(0))
                    .await
                {
                    profiles_inserted = true;
                }
            }
        }
        if state
            .record_score_envelope(&env, from_peer, entry.clone(), false)
            .await
        {
            accepted_count += 1;
            if from_peer != self_id {
                newly_added_remote.push((from_peer, entry));
            }
        }
    }
    if profiles_inserted {
        state.persist_peer_profiles().await;
    }
    if accepted_count > 0 {
        state.persist_leaderboard_scores().await;
    }
    for (from_peer, entry) in newly_added_remote {
        let _ = state.events.send(BridgeEvent::ScoreUpdate {
            from_peer: from_peer.to_string(),
            from_uid: synthetic_uid(&from_peer),
            entry,
            historical: true,
        });
    }
    Ok(accepted_count)
}

async fn spawn_leaderboard_probe(
    endpoint: Endpoint,
    state: Arc<SharedState>,
    peer_id: EndpointId,
) -> bool {
    if peer_id == endpoint.id() {
        return false;
    }
    let Ok(permit) = Arc::clone(&state.leaderboard_probe_slots).try_acquire_owned() else {
        return false;
    };
    if !state.try_claim_leaderboard_probe(peer_id).await {
        drop(permit);
        return false;
    }
    tokio::spawn(async move {
        let _permit = permit;
        match tokio::time::timeout(
            LEADERBOARD_PROBE_TIMEOUT,
            fetch_leaderboard_snapshot_with(&endpoint, &state, peer_id.into()),
        )
        .await
        {
            Ok(Ok(count)) if count > 0 => {
                info!("synced {count} persisted leaderboard score(s) from {peer_id}");
            }
            Ok(Ok(_)) => {}
            Ok(Err(err)) => {
                debug!("background leaderboard sync from {peer_id} failed: {err:#}");
            }
            Err(_) => {
                debug!("background leaderboard sync from {peer_id} timed out");
            }
        }
    });
    true
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn max_bucket_direct_frame_binary_encoding_fits_max_wire_bytes() {
        let frame = DirectFrame::Sealed {
            env: PqDirectEnvelope {
                version: 1,
                sender_id: [0x11u8; 32],
                recipient_id: [0x22u8; 32],
                timestamp_ms: 1_700_000_000_000,
                nonce: [0x33u8; 12],
                kem_ct: vec![0x44u8; 1568],
                ciphertext: vec![0x55u8; 65536 + 16],
                signature: vec![0x66u8; 64],
            },
        };
        let wire = frame.to_wire_bytes().expect("encode");
        assert!(wire.len() < MAX_WIRE_BYTES, "wire len {} >= MAX_WIRE_BYTES {}", wire.len(), MAX_WIRE_BYTES);
        let decoded = DirectFrame::from_wire_bytes(&wire).expect("decode");
        match decoded {
            DirectFrame::Sealed { env } => {
                assert_eq!(env.ciphertext.len(), 65536 + 16);
                assert_eq!(env.kem_ct.len(), 1568);
                assert_eq!(env.signature.len(), 64);
            }
            _ => panic!("expected Sealed frame"),
        }
    }

    #[test]
    fn channel_history_packing_fits_max_pq_bucket() {
        let entries: Vec<StoredChatEntry> = (0..60)
            .map(|i| StoredChatEntry {
                msg_id: format!("id-{i:02}"),
                timestamp_ms: 1_700_000_000_000 + i as i64 * 1000,
                from_peer: SecretKey::generate().public(),
                msg: ChatPayload {
                    msg_type: 1,
                    content: format!("msg {i}"),
                    nick_name: "Lucia".into(),
                    ..Default::default()
                },
                envelope_hex: "aa".repeat(900), // 1800 hex chars each
            })
            .collect();
        let packed = pack_channel_history_hex(&entries);
        assert!(!packed.is_empty() && packed.len() < entries.len());
        let encoded = serde_json::to_vec(&DirectWireMessage::ChannelHistory {
            channel: 1,
            envelopes_hex: packed,
        })
        .expect("serialize");
        assert!(encoded.len() < 65_536 - 4, "encoded len {} exceeds max bucket", encoded.len());
    }

    #[tokio::test]
    async fn channel_history_dedups_caps_skips_slash_and_persists_verified_only() {
        let temp_dir = std::env::temp_dir().join(format!(
            "ascnet-p2p-chat-hist-{}",
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        std::fs::create_dir_all(&temp_dir).unwrap();
        let key = SecretKey::generate();
        let peer_id = key.public();
        let crypto = Arc::new(CryptoEngine::new(key));
        let (events, _) = broadcast::channel(64);
        let state = SharedState {
            inbox: None,
            legacy_bridge_clients: AtomicUsize::new(0),
            data_dir: Some(temp_dir.clone()),
            crypto: Arc::clone(&crypto),
            peer_kem_keys: RwLock::new(HashMap::new()),
            local_profile: RwLock::new(PeerProfile::default()),
            profile_persist_lock: tokio::sync::Mutex::new(()),
            last_profile_broadcast: RwLock::new(HashMap::new()),
            local_hosted_guild: RwLock::new(None),
            last_directory_announce: RwLock::new(None),
            local_relink_recruit: RwLock::new(None),
            last_relink_recruit_announce: RwLock::new(None),
            known_guilds: RwLock::new(HashMap::new()),
            saved_peers: RwLock::new(BTreeSet::new()),
            bootstrap_peers: RwLock::new(BTreeSet::new()),
            peer_profiles: RwLock::new(BTreeMap::new()),
            peer_profiles_persist_lock: tokio::sync::Mutex::new(()),
            online_peers: RwLock::new(HashMap::new()),
            profile_probe_attempts: RwLock::new(HashMap::new()),
            history_probe_attempts: RwLock::new(HashMap::new()),
            channel_history: RwLock::new(BTreeMap::new()),
            history_persist_lock: tokio::sync::Mutex::new(()),
            leaderboard_probe_attempts: RwLock::new(HashMap::new()),
            leaderboard_scores: RwLock::new(BTreeMap::new()),
            leaderboard_persist_lock: tokio::sync::Mutex::new(()),
            leaderboard_probe_slots: Arc::new(Semaphore::new(4)),
            probe_slots: Arc::new(Semaphore::new(4)),
            pending_friend_applies: RwLock::new(HashMap::new()),
            pending_mentor_applies: RwLock::new(HashMap::new()),
            pending_showcase_replies: RwLock::new(HashMap::new()),
            showcase_seq: AtomicU64::new(0),
            events,
        };

        let topic = channel_topic(1);
        let now_ms = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_millis() as i64;

        // Slash command must be skipped.
        let slash_msg = ChatPayload {
            msg_type: 1,
            content: "/help".into(),
            nick_name: "Tester".into(),
            create_time: now_ms / 1000,
            ..Default::default()
        };
        let slash_env = crypto
            .seal_gossip_at_for_test(
                &topic,
                &serde_json::to_vec(&GossipWireMessage::WorldChat {
                    channel: 1,
                    msg: slash_msg.clone(),
                })
                .unwrap(),
                now_ms - 5_000,
            )
            .unwrap();
        assert!(state
            .record_channel_envelope(1, &slash_env, peer_id, slash_msg, true)
            .await
            .is_none());

        // Add 55 valid messages (out of order by timestamp) + 1 duplicate.
        let mut first_env = None;
        let mut first_msg = None;
        for i in (0..55i64).rev() {
            let msg = ChatPayload {
                msg_type: 1,
                content: format!("hello {i}"),
                nick_name: "Tester".into(),
                create_time: (now_ms / 1000) - (55 - i),
                ..Default::default()
            };
            let env = crypto
                .seal_gossip_at_for_test(
                    &topic,
                    &serde_json::to_vec(&GossipWireMessage::WorldChat {
                        channel: 1,
                        msg: msg.clone(),
                    })
                    .unwrap(),
                    now_ms - (55 - i) * 1000,
                )
                .unwrap();
            if first_env.is_none() {
                first_env = Some(env.clone());
                first_msg = Some(msg.clone());
            }
            let res = state
                .record_channel_envelope(1, &env, peer_id, msg, false)
                .await;
            assert_eq!(res.is_some(), i >= 5, "unexpected admission for message i={i}");
        }
        assert!(state
            .record_channel_envelope(1, first_env.as_ref().unwrap(), peer_id, first_msg.unwrap(), false)
            .await
            .is_none());
        state.persist_channel_history().await;

        let items = state.channel_history_items(Some(1)).await;
        assert_eq!(items.len(), 1);
        assert_eq!(items[0].1.len(), MAX_CHANNEL_HISTORY);
        assert_eq!(items[0].1[0].msg.content, "hello 5");
        assert_eq!(items[0].1[49].msg.content, "hello 54");

        // Append a tampered envelope to chat_history.json and verify load drops it.
        let mut saved = identity::load_chat_history(&temp_dir).unwrap();
        let mut bad_wire = GossipSealedEnvelope::from_wire_bytes(
            &hex::decode(&saved[&1][0]).unwrap(),
        )
        .unwrap();
        bad_wire.ciphertext[0] ^= 0xAA;
        saved
            .get_mut(&1)
            .unwrap()
            .push(hex::encode(bad_wire.to_wire_bytes().unwrap()));
        identity::save_chat_history(&temp_dir, &saved).unwrap();

        let reloaded_raw = identity::load_chat_history(&temp_dir).unwrap();
        let mut valid_count = 0usize;
        for h in &reloaded_raw[&1] {
            let env = GossipSealedEnvelope::from_wire_bytes(&hex::decode(h).unwrap()).unwrap();
            if crypto
                .open_historical_gossip(&topic, &env, HISTORY_MAX_AGE_MS)
                .is_ok()
            {
                valid_count += 1;
            }
        }
        assert_eq!(valid_count, MAX_CHANNEL_HISTORY);
        let _ = std::fs::remove_dir_all(&temp_dir);
    }

    #[tokio::test]
    async fn peer_profile_eviction_prefers_empty_and_persists_after_interval() {
        let temp_dir = std::env::temp_dir().join(format!(
            "ascnet-p2p-profile-evict-test-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        std::fs::create_dir_all(&temp_dir).unwrap();
        let key = SecretKey::generate();
        let crypto = Arc::new(CryptoEngine::new(key));
        let (events, _) = broadcast::channel(64);
        let state = SharedState {
            inbox: None,
            legacy_bridge_clients: AtomicUsize::new(0),
            data_dir: Some(temp_dir.clone()),
            crypto,
            peer_kem_keys: RwLock::new(HashMap::new()),
            local_profile: RwLock::new(PeerProfile::default()),
            profile_persist_lock: tokio::sync::Mutex::new(()),
            last_profile_broadcast: RwLock::new(HashMap::new()),
            local_hosted_guild: RwLock::new(None),
            last_directory_announce: RwLock::new(None),
            local_relink_recruit: RwLock::new(None),
            last_relink_recruit_announce: RwLock::new(None),
            known_guilds: RwLock::new(HashMap::new()),
            saved_peers: RwLock::new(BTreeSet::new()),
            bootstrap_peers: RwLock::new(BTreeSet::new()),
            peer_profiles: RwLock::new(BTreeMap::new()),
            peer_profiles_persist_lock: tokio::sync::Mutex::new(()),
            online_peers: RwLock::new(HashMap::new()),
            profile_probe_attempts: RwLock::new(HashMap::new()),
            history_probe_attempts: RwLock::new(HashMap::new()),
            channel_history: RwLock::new(BTreeMap::new()),
            history_persist_lock: tokio::sync::Mutex::new(()),
            leaderboard_probe_attempts: RwLock::new(HashMap::new()),
            leaderboard_scores: RwLock::new(BTreeMap::new()),
            leaderboard_persist_lock: tokio::sync::Mutex::new(()),
            leaderboard_probe_slots: Arc::new(Semaphore::new(4)),
            probe_slots: Arc::new(Semaphore::new(4)),
            pending_friend_applies: RwLock::new(HashMap::new()),
            pending_mentor_applies: RwLock::new(HashMap::new()),
            pending_showcase_replies: RwLock::new(HashMap::new()),
            showcase_seq: AtomicU64::new(0),
            events,
        };

        let meaningful_id = SecretKey::from_bytes(&[21u8; 32]).public();
        let empty_id = SecretKey::from_bytes(&[22u8; 32]).public();
        let now_unix = unix_now_secs();
        let profile = PeerProfile {
            name: "Alpha".into(),
            level: 100,
            ..Default::default()
        };

        // 0. The game server hears when a known peer comes and goes. A stranger without a profile is not reported.
        {
            let mut events = state.events.subscribe();
            state.peer_profiles.write().await.insert(
                meaningful_id,
                CachedPeerProfile {
                    profile: profile.clone(),
                    updated_at: now_unix,
                    persisted_at: now_unix,
                    probed_at: None,
                },
            );
            assert!(state.mark_online(meaningful_id).await);
            assert!(state.mark_online(empty_id).await);
            assert!(!state.mark_online(meaningful_id).await);
            state.expire_online(Duration::from_secs(60)).await;
            assert!(state.online_peers.read().await.contains_key(&meaningful_id));
            assert_eq!(state.quiet_peers(Duration::ZERO).await, vec![empty_id, meaningful_id]);
            state.expire_online(Duration::ZERO).await;
            assert!(state.online_peers.read().await.is_empty());
            let mut seen = Vec::new();
            while let Ok(event) = events.try_recv() {
                if let BridgeEvent::PeerProfile { peer_id, online, .. } = event {
                    assert_eq!(peer_id, meaningful_id.to_string());
                    seen.push(online);
                }
            }
            assert_eq!(seen, [true, false]);
            state.peer_profiles.write().await.clear();
        }

        // 1. Eviction must prefer newer empty placeholder over older meaningful peer.
        {
            let mut map = state.peer_profiles.write().await;
            map.insert(
                meaningful_id,
                CachedPeerProfile {
                    profile: profile.clone(),
                    updated_at: now_unix - 10_000,
                    persisted_at: now_unix - 10_000,
                    probed_at: None,
                },
            );
            map.insert(
                empty_id,
                CachedPeerProfile {
                    profile: PeerProfile::default(),
                    updated_at: now_unix,
                    persisted_at: 0,
                    probed_at: None,
                },
            );
            evict_one_profile(&mut map);
            assert!(map.contains_key(&meaningful_id));
            assert!(!map.contains_key(&empty_id));
        }

        // 2. Frequent unchanged profile refreshes still persist once persisted_at lags >= interval,
        //    even though updated_at was recently bumped in memory.
        {
            let mut map = state.peer_profiles.write().await;
            map.insert(
                meaningful_id,
                CachedPeerProfile {
                    profile: profile.clone(),
                    updated_at: now_unix - 5,
                    persisted_at: now_unix - PROFILE_UPDATED_AT_PERSIST_INTERVAL_SECS - 1,
                    probed_at: None,
                },
            );
        }
        state.insert_profile(meaningful_id, profile.clone()).await;
        let loaded = identity::load_peer_profiles(&temp_dir).expect("load persisted profiles");
        let saved = loaded.get(&meaningful_id).expect("meaningful peer persisted");
        assert!(saved.updated_at >= now_unix);
        assert_eq!(saved.profile, profile);

        let _ = std::fs::remove_dir_all(&temp_dir);
    }

    #[test]
    fn leaderboard_snapshot_packing_fits_max_pq_bucket() {
        let now_ms = unix_now_ms();
        let mut map: BTreeMap<LeaderboardScoreKey, StoredScoreEntry> = BTreeMap::new();
        for i in 0..50i32 {
            let peer = SecretKey::generate().public();
            let entry = ScoreEntry {
                board: "warzone".into(),
                bracket: 101 + (i % 6),
                sub_key: 486,
                score: 1_000_000 + i as i64,
                timestamp: (now_ms / 1000) - i as i64,
                ..Default::default()
            };
            map.insert(
                (entry.board.clone(), entry.bracket, entry.sub_key, peer),
                StoredScoreEntry {
                    from_peer: peer,
                    envelope_timestamp_ms: now_ms - (i as i64 * 1_000),
                    entry,
                    envelope_hex: "bb".repeat(900), // 1800 hex chars each
                },
            );
        }
        let packed = pack_leaderboard_snapshot_hex(&map, now_ms);
        assert!(!packed.is_empty() && packed.len() < map.len());
        let encoded = serde_json::to_vec(&DirectWireMessage::LeaderboardSnapshot {
            envelopes_hex: packed,
        })
        .expect("serialize leaderboard snapshot");
        assert!(
            encoded.len() <= MAX_DIRECT_PLAINTEXT_BYTES,
            "encoded leaderboard snapshot {} exceeds MAX_DIRECT_PLAINTEXT_BYTES {}",
            encoded.len(),
            MAX_DIRECT_PLAINTEXT_BYTES
        );

        // Paginated snapshot covers every single entry across pages without gaps or duplicates.
        let mut collected = Vec::new();
        let mut cursor = 0usize;
        let mut pages = 0usize;
        loop {
            let (page, next) = pack_leaderboard_snapshot_page_hex(&map, now_ms, cursor);
            assert!(!page.is_empty());
            let page_encoded = serde_json::to_vec(&DirectWireMessage::LeaderboardSnapshotPage {
                envelopes_hex: page.clone(),
                next_cursor: next,
            })
            .expect("serialize leaderboard snapshot page");
            assert!(
                page_encoded.len() <= MAX_DIRECT_PLAINTEXT_BYTES,
                "page {pages} size {} exceeds MAX_DIRECT_PLAINTEXT_BYTES {}",
                page_encoded.len(),
                MAX_DIRECT_PLAINTEXT_BYTES
            );
            collected.extend(page);
            pages += 1;
            match next {
                Some(next_cur) => {
                    assert!(next_cur > cursor, "cursor must strictly advance");
                    cursor = next_cur;
                }
                None => break,
            }
        }
        assert!(pages >= 2, "expected multiple pages, got {pages}");
        assert_eq!(collected.len(), map.len(), "pagination must deliver every fresh entry");

        // Cursor past end returns empty page and None.
        let (empty_page, end_next) = pack_leaderboard_snapshot_page_hex(&map, now_ms, map.len() + 5);
        assert!(empty_page.is_empty());
        assert_eq!(end_next, None);

        // Oversized entry is skipped without stalling pagination.
        let mut with_oversized = map.clone();
        let big_peer = SecretKey::generate().public();
        with_oversized.insert(
            ("warzone".into(), 16, 496, big_peer),
            StoredScoreEntry {
                from_peer: big_peer,
                envelope_timestamp_ms: now_ms + 1_000,
                entry: ScoreEntry {
                    board: "warzone".into(),
                    bracket: 16,
                    sub_key: 496,
                    score: 999,
                    character_ids: vec![],
                    arena_records: vec![],
                    timestamp: now_ms / 1000,
                    profile: None,
                    relink_final_ranking: None,
                },
                envelope_hex: "cc".repeat(MAX_LEADERBOARD_RESPONSE_HEX_BYTES + 10),
            },
        );
        let (after_skip, _) = pack_leaderboard_snapshot_page_hex(&with_oversized, now_ms, 0);
        assert!(!after_skip.is_empty(), "oversized head entry must be skipped, not stall pagination");
    }

    #[test]
    fn score_entry_structural_validation_rejects_malformed_or_overflow() {
        let valid = ScoreEntry {
            board: "warzone".into(),
            bracket: 16,
            sub_key: 496,
            score: 133_597_219,
            character_ids: vec![1021001],
            arena_records: vec![crate::protocol::ArenaAreaRecord {
                area_id: 14,
                point: 38_558_794,
                select_environment: 0,
                character_list: vec![1021001],
                head_fashion_ids: vec![],
                head_fashion_types: vec![],
                ability_list: vec![],
                partner_list: vec![],
                quality_list: vec![],
            }],
            timestamp: 1_700_000_000,
            profile: None,
            relink_final_ranking: None,
        };
        assert!(is_valid_score_entry(&valid));

        let mut overflow = valid.clone();
        overflow.score = (i32::MAX as i64) + 1;
        assert!(!is_valid_score_entry(&overflow));

        let mut dup_area = valid.clone();
        dup_area.arena_records.push(dup_area.arena_records[0].clone());
        assert!(!is_valid_score_entry(&dup_area));

        let mut sum_exceeds = valid.clone();
        sum_exceeds.score = 10_000_000;
        assert!(!is_valid_score_entry(&sum_exceeds));

        // Non-relink boards must reject relink_final_ranking attachment (prevents tie-break abuse).
        let mut cross_board = valid.clone();
        cross_board.relink_final_ranking = Some(crate::protocol::RelinkFinalRankingRecord {
            challenge_rank_id: 1001,
            finish_time: 1,
            member_key: "spoof".into(),
            players: vec![crate::protocol::RelinkRankPlayerInfo {
                player_id: 1,
                character_id: 1021001,
                ..Default::default()
            }],
        });
        assert!(!is_valid_score_entry(&cross_board));

        // Relink FinalRanking boards must enforce sub_key == challenge_rank_id.
        let mut mismatched_sub = ScoreEntry {
            board: "relink_final_ranking".into(),
            bracket: 1,
            sub_key: 9999,
            score: 100_000,
            relink_final_ranking: cross_board.relink_final_ranking.clone(),
            ..Default::default()
        };
        assert!(!is_valid_score_entry(&mismatched_sub));
        mismatched_sub.sub_key = 1001;
        assert!(is_valid_score_entry(&mismatched_sub));
    }

    #[tokio::test]
    async fn leaderboard_16k_bucket_envelope_records_and_packs_within_direct_limit() {
        let key = SecretKey::generate();
        let peer_id = key.public();
        let crypto = Arc::new(CryptoEngine::new(key));
        let (events, _) = broadcast::channel(16);
        let state = SharedState {
            inbox: None,
            legacy_bridge_clients: AtomicUsize::new(0),
            data_dir: None,
            crypto: Arc::clone(&crypto),
            peer_kem_keys: RwLock::new(HashMap::new()),
            local_profile: RwLock::new(PeerProfile::default()),
            profile_persist_lock: tokio::sync::Mutex::new(()),
            last_profile_broadcast: RwLock::new(HashMap::new()),
            local_hosted_guild: RwLock::new(None),
            last_directory_announce: RwLock::new(None),
            local_relink_recruit: RwLock::new(None),
            last_relink_recruit_announce: RwLock::new(None),
            known_guilds: RwLock::new(HashMap::new()),
            saved_peers: RwLock::new(BTreeSet::new()),
            bootstrap_peers: RwLock::new(BTreeSet::new()),
            peer_profiles: RwLock::new(BTreeMap::new()),
            peer_profiles_persist_lock: tokio::sync::Mutex::new(()),
            online_peers: RwLock::new(HashMap::new()),
            profile_probe_attempts: RwLock::new(HashMap::new()),
            history_probe_attempts: RwLock::new(HashMap::new()),
            channel_history: RwLock::new(BTreeMap::new()),
            history_persist_lock: tokio::sync::Mutex::new(()),
            leaderboard_probe_attempts: RwLock::new(HashMap::new()),
            leaderboard_scores: RwLock::new(BTreeMap::new()),
            leaderboard_persist_lock: tokio::sync::Mutex::new(()),
            leaderboard_probe_slots: Arc::new(Semaphore::new(4)),
            probe_slots: Arc::new(Semaphore::new(4)),
            pending_friend_applies: RwLock::new(HashMap::new()),
            pending_mentor_applies: RwLock::new(HashMap::new()),
            pending_showcase_replies: RwLock::new(HashMap::new()),
            showcase_seq: AtomicU64::new(0),
            events,
        };
        let entry = ScoreEntry {
            board: "warzone".into(),
            bracket: 16,
            sub_key: 486,
            score: 7_000_000,
            character_ids: vec![1021001, 1021002, 1021003],
            arena_records: (0..12)
                .map(|i| crate::protocol::ArenaAreaRecord {
                    area_id: 20100 + i,
                    point: 500_000 + i * 1000,
                    select_environment: 2,
                    character_list: vec![1021001, 1021002, 1021003],
                    head_fashion_ids: vec![1021001, 1021002, 1021003],
                    head_fashion_types: vec![1, 1, 1],
                    ability_list: vec![8100, 8000, 7900],
                    partner_list: vec![1001, 1002, 1003],
                    quality_list: vec![6, 6, 6],
                })
                .collect(),
            timestamp: unix_now_secs(),
            profile: Some(PeerProfile {
                name: "HeavyWarZonePeer".into(),
                level: 120,
                sign: "x".repeat(2048),
                ..Default::default()
            }),
            relink_final_ranking: None,
        };
        let pt = serde_json::to_vec(&GossipWireMessage::ScoreUpdate {
            entry: entry.clone(),
        })
        .unwrap();
        assert!(pt.len() > 4096, "plaintext {} should force 16 KiB bucket", pt.len());
        let env = crypto.seal_gossip(&leaderboard_topic(), &pt).unwrap();
        let wire_len = env.to_wire_bytes().unwrap().len();
        assert!(
            wire_len > 16_384 && wire_len <= MAX_LEADERBOARD_ENVELOPE_BYTES,
            "16 KiB bucket wire len {wire_len} must be accepted"
        );
        assert!(state.record_score_envelope(&env, peer_id, entry, false).await);
        let guard = state.leaderboard_scores.read().await;
        let packed = pack_leaderboard_snapshot_hex(&guard, unix_now_ms());
        assert_eq!(packed.len(), 1);
        let encoded = serde_json::to_vec(&DirectWireMessage::LeaderboardSnapshot {
            envelopes_hex: packed,
        })
        .unwrap();
        assert!(encoded.len() <= MAX_DIRECT_PLAINTEXT_BYTES);
    }

    #[tokio::test]
    async fn leaderboard_persistence_keeps_best_verifies_signatures_and_drops_tampered() {
        let temp_dir = std::env::temp_dir().join(format!(
            "ascnet-p2p-lb-persist-{}",
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        std::fs::create_dir_all(&temp_dir).unwrap();

        let key_self = SecretKey::generate();
        let key_peer = SecretKey::generate();
        let peer_id = key_peer.public();
        let crypto_self = Arc::new(CryptoEngine::new(key_self.clone()));
        let crypto_peer = CryptoEngine::new(key_peer);
        let (events, _) = broadcast::channel(64);
        let state = SharedState {
            inbox: None,
            legacy_bridge_clients: AtomicUsize::new(0),
            data_dir: Some(temp_dir.clone()),
            crypto: Arc::clone(&crypto_self),
            peer_kem_keys: RwLock::new(HashMap::new()),
            local_profile: RwLock::new(PeerProfile::default()),
            profile_persist_lock: tokio::sync::Mutex::new(()),
            last_profile_broadcast: RwLock::new(HashMap::new()),
            local_hosted_guild: RwLock::new(None),
            last_directory_announce: RwLock::new(None),
            local_relink_recruit: RwLock::new(None),
            last_relink_recruit_announce: RwLock::new(None),
            known_guilds: RwLock::new(HashMap::new()),
            saved_peers: RwLock::new(BTreeSet::new()),
            bootstrap_peers: RwLock::new(BTreeSet::new()),
            peer_profiles: RwLock::new(BTreeMap::new()),
            peer_profiles_persist_lock: tokio::sync::Mutex::new(()),
            online_peers: RwLock::new(HashMap::new()),
            profile_probe_attempts: RwLock::new(HashMap::new()),
            history_probe_attempts: RwLock::new(HashMap::new()),
            channel_history: RwLock::new(BTreeMap::new()),
            history_persist_lock: tokio::sync::Mutex::new(()),
            leaderboard_probe_attempts: RwLock::new(HashMap::new()),
            leaderboard_scores: RwLock::new(BTreeMap::new()),
            leaderboard_persist_lock: tokio::sync::Mutex::new(()),
            leaderboard_probe_slots: Arc::new(Semaphore::new(4)),
            probe_slots: Arc::new(Semaphore::new(4)),
            pending_friend_applies: RwLock::new(HashMap::new()),
            pending_mentor_applies: RwLock::new(HashMap::new()),
            pending_showcase_replies: RwLock::new(HashMap::new()),
            showcase_seq: AtomicU64::new(0),
            events,
        };

        let topic = leaderboard_topic();
        let now_ms = unix_now_ms();
        let seal_peer = |entry: &ScoreEntry, at_ms: i64| {
            crypto_peer
                .seal_gossip_at_for_test(
                    &topic,
                    &serde_json::to_vec(&GossipWireMessage::ScoreUpdate {
                        entry: entry.clone(),
                    })
                    .unwrap(),
                    at_ms,
                )
                .unwrap()
        };

        let wz_low = ScoreEntry {
            board: "warzone".into(),
            bracket: 106,
            sub_key: 486,
            score: 1_500_000,
            timestamp: (now_ms / 1000) - 200,
            profile: Some(PeerProfile {
                name: "LegendPeer".into(),
                level: 120,
                ..Default::default()
            }),
            ..Default::default()
        };
        let wz_high = ScoreEntry {
            score: 2_300_000,
            timestamp: (now_ms / 1000) - 100,
            ..wz_low.clone()
        };
        let wz_equal_later = ScoreEntry {
            timestamp: (now_ms / 1000) - 50,
            ..wz_high.clone()
        };
        let ppc_entry = ScoreEntry {
            board: "ppc:486".into(),
            bracket: 7,
            sub_key: 0,
            score: 1_900_000,
            character_ids: vec![1021001, 1021002, 1021003],
            timestamp: (now_ms / 1000) - 80,
            profile: wz_low.profile.clone(),
            ..Default::default()
        };

        assert!(state
            .record_score_envelope(&seal_peer(&wz_low, now_ms - 5_000), peer_id, wz_low, false)
            .await);
        assert!(state
            .record_score_envelope(&seal_peer(&wz_high, now_ms - 4_000), peer_id, wz_high.clone(), false)
            .await);
        assert!(
            !state
                .record_score_envelope(
                    &seal_peer(&wz_equal_later, now_ms - 3_000),
                    peer_id,
                    wz_equal_later,
                    false
                )
                .await,
            "equal score with newer timestamp must not overwrite earlier tie-break"
        );
        assert!(state
            .record_score_envelope(&seal_peer(&ppc_entry, now_ms - 2_000), peer_id, ppc_entry.clone(), true)
            .await);

        // Inject tampered, cross-topic, expired (>14d), and garbage hex on disk; reload must drop all four.
        let mut on_disk = identity::load_leaderboard_scores(&temp_dir).expect("load saved");
        assert_eq!(on_disk.len(), 2);
        let mut tampered_bytes = hex::decode(&on_disk[0]).unwrap();
        let last = tampered_bytes.len() - 1;
        tampered_bytes[last] ^= 0xFF;
        on_disk.push(hex::encode(tampered_bytes));
        let cross_topic_env = crypto_peer
            .seal_gossip_at_for_test(
                &channel_topic(1),
                &serde_json::to_vec(&GossipWireMessage::ScoreUpdate {
                    entry: ppc_entry.clone(),
                })
                .unwrap(),
                now_ms - 1_000,
            )
            .unwrap();
        on_disk.push(hex::encode(cross_topic_env.to_wire_bytes().unwrap()));
        let expired_env = seal_peer(&ppc_entry, now_ms - (LEADERBOARD_MAX_AGE_MS as i64) - 60_000);
        on_disk.push(hex::encode(expired_env.to_wire_bytes().unwrap()));
        on_disk.push("not-valid-hex!".into());
        identity::save_leaderboard_scores(&temp_dir, &on_disk).expect("write tampered");

        // Reload via crypto verification (mirroring P2PNode::from_endpoint).
        let reloaded = identity::load_leaderboard_scores(&temp_dir).expect("reload");
        let mut verified = Vec::new();
        for hex_env in reloaded {
            let Ok(wire) = hex::decode(&hex_env) else {
                continue;
            };
            let Ok(env) = GossipSealedEnvelope::from_wire_bytes(&wire) else {
                continue;
            };
            if let Ok((from_peer, pt)) =
                crypto_self.open_historical_gossip(&topic, &env, LEADERBOARD_MAX_AGE_MS)
            {
                if let Ok(GossipWireMessage::ScoreUpdate { entry }) =
                    serde_json::from_slice::<GossipWireMessage>(&pt)
                {
                    verified.push((from_peer, entry));
                }
            }
        }
        assert_eq!(verified.len(), 2);
        assert!(verified.iter().any(|(p, e)| *p == peer_id && e.board == "warzone" && e.score == 2_300_000));
        assert!(verified.iter().any(|(p, e)| *p == peer_id && e.board == "ppc:486" && e.score == 1_900_000));

        let _ = std::fs::remove_dir_all(&temp_dir);
    }

    #[test]
    fn relink_max_payload_json_fits_direct_wire_bucket() {
        // A RelinkRoomState with a payload at MAX_RELINK_PAYLOAD_BYTES must still serialize below MAX_DIRECT_PLAINTEXT_BYTES.
        let fill_len = MAX_RELINK_PAYLOAD_BYTES.saturating_sub(24);
        let payload_json = format!(r#"{{"pad":"{}"}}"#, "a".repeat(fill_len));
        let parsed = parse_relink_json(&payload_json).expect("within MAX_RELINK_PAYLOAD_BYTES");
        let wire = DirectWireMessage::RelinkRoomState {
            room_id: "relink-1".into(),
            seq: 42,
            is_delta: false,
            payload: parsed,
        };
        let encoded = serde_json::to_vec(&wire).expect("serialize RelinkRoomState");
        assert!(
            encoded.len() <= MAX_DIRECT_PLAINTEXT_BYTES,
            "RelinkRoomState encoded {} > MAX_DIRECT_PLAINTEXT_BYTES {}",
            encoded.len(),
            MAX_DIRECT_PLAINTEXT_BYTES
        );
        // Oversized payload_json beyond MAX_RELINK_PAYLOAD_BYTES must be rejected cleanly.
        let too_big = format!(r#"{{"pad":"{}"}}"#, "a".repeat(MAX_RELINK_PAYLOAD_BYTES));
        assert!(parse_relink_json(&too_big).is_err());
    }

    #[tokio::test]
    async fn store_delivery_emits_inbound_ready_signal() {
        let temp_dir = std::env::temp_dir().join(format!(
            "ascnet-p2p-inbound-ready-{}",
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        std::fs::create_dir_all(&temp_dir).unwrap();
        let inbox = crate::inbox::Inbox::load(&temp_dir).expect("load inbox");
        let key = SecretKey::generate();
        let crypto = Arc::new(CryptoEngine::new(key));
        let (events, mut rx) = broadcast::channel(16);
        let state = SharedState {
            inbox: Some(inbox),
            legacy_bridge_clients: AtomicUsize::new(0),
            data_dir: Some(temp_dir.clone()),
            crypto,
            peer_kem_keys: RwLock::new(HashMap::new()),
            local_profile: RwLock::new(PeerProfile::default()),
            profile_persist_lock: tokio::sync::Mutex::new(()),
            last_profile_broadcast: RwLock::new(HashMap::new()),
            local_hosted_guild: RwLock::new(None),
            last_directory_announce: RwLock::new(None),
            local_relink_recruit: RwLock::new(None),
            last_relink_recruit_announce: RwLock::new(None),
            known_guilds: RwLock::new(HashMap::new()),
            saved_peers: RwLock::new(BTreeSet::new()),
            bootstrap_peers: RwLock::new(BTreeSet::new()),
            peer_profiles: RwLock::new(BTreeMap::new()),
            peer_profiles_persist_lock: tokio::sync::Mutex::new(()),
            online_peers: RwLock::new(HashMap::new()),
            profile_probe_attempts: RwLock::new(HashMap::new()),
            history_probe_attempts: RwLock::new(HashMap::new()),
            channel_history: RwLock::new(BTreeMap::new()),
            history_persist_lock: tokio::sync::Mutex::new(()),
            leaderboard_probe_attempts: RwLock::new(HashMap::new()),
            leaderboard_scores: RwLock::new(BTreeMap::new()),
            leaderboard_persist_lock: tokio::sync::Mutex::new(()),
            leaderboard_probe_slots: Arc::new(Semaphore::new(4)),
            probe_slots: Arc::new(Semaphore::new(4)),
            pending_friend_applies: RwLock::new(HashMap::new()),
            pending_mentor_applies: RwLock::new(HashMap::new()),
            pending_showcase_replies: RwLock::new(HashMap::new()),
            showcase_seq: AtomicU64::new(0),
            events,
        };

        state.store_delivery(BridgeEvent::GuildMemberKicked {
            from_peer: "host".into(),
            guild_key: "host:10000000".into(),
        });

        let signalled = rx.try_recv().expect("inbound_ready signal");
        assert!(matches!(signalled, BridgeEvent::InboundReady));
        assert_eq!(state.inbox.as_ref().unwrap().read(0).len(), 1);
        let _ = std::fs::remove_dir_all(&temp_dir);
    }
}
