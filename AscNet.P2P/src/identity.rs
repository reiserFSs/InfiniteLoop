use std::collections::{BTreeMap, BTreeSet, HashMap};
use std::fs;
use std::path::Path;

use anyhow::{Context, Result};
use iroh::{EndpointId, SecretKey};
use serde::{Deserialize, Serialize};
use tracing::warn;

use crate::protocol::PeerProfile;

const KEY_FILE: &str = "node.key";
const PEERS_FILE: &str = "peers.json";
const CHAT_HISTORY_FILE: &str = "chat_history.json";
const LEADERBOARD_SCORES_FILE: &str = "leaderboard_scores.json";
const PENDING_APPLIES_FILE: &str = "pending_applies.json";
const PROFILE_FILE: &str = "profile.json";
const PEER_PROFILES_FILE: &str = "peer_profiles.json";

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct StoredPeerProfile {
    pub profile: PeerProfile,
    #[serde(default)]
    pub updated_at: i64,
}

/// Loads a persistent Ed25519 secret key from `<data_dir>/node.key`, generating one on first run.
pub fn load_or_create_key(data_dir: &Path) -> Result<SecretKey> {
    fs::create_dir_all(data_dir)
        .with_context(|| format!("failed to create P2P data dir {}", data_dir.display()))?;
    let path = data_dir.join(KEY_FILE);
    if path.exists() {
        let hex_key = fs::read(&path)
            .with_context(|| format!("failed to read {}", path.display()))?;
        let parsed = hex::decode(hex_key.trim_ascii())
            .ok()
            .and_then(|bytes| <[u8; 32]>::try_from(bytes).ok());
        if let Some(arr) = parsed {
            return Ok(SecretKey::from_bytes(&arr));
        }
        // A power cut can leave the file empty. The old identity is gone either way; without a new one this node would
        // never start again.
        let aside = data_dir.join("node.key.invalid");
        warn!("{} is not a key: set aside, a new identity is made", path.display());
        if aside.exists() {
            fs::remove_file(&aside)
                .with_context(|| format!("failed to remove stale {}", aside.display()))?;
        }
        fs::rename(&path, &aside)
            .with_context(|| format!("failed to set aside {}", path.display()))?;
    }
    let key = SecretKey::generate();
    let tmp = data_dir.join("node.key.tmp");
    let key_hex = hex::encode(key.to_bytes());
    #[cfg(unix)]
    {
        use std::io::Write;
        use std::os::unix::fs::OpenOptionsExt;
        let mut file = fs::OpenOptions::new()
            .write(true)
            .create(true)
            .truncate(true)
            .mode(0o600)
            .open(&tmp)
            .with_context(|| format!("failed to create {}", tmp.display()))?;
        file.write_all(key_hex.as_bytes())
            .with_context(|| format!("failed to write {}", tmp.display()))?;
        file.sync_all()
            .with_context(|| format!("failed to write {}", tmp.display()))?;
    }
    #[cfg(not(unix))]
    {
        fs::write(&tmp, key_hex.as_bytes())
            .with_context(|| format!("failed to write {}", tmp.display()))?;
    }
    fs::rename(&tmp, &path)
        .with_context(|| format!("failed to commit {}", path.display()))?;
    Ok(key)
}

pub fn load_peers(data_dir: &Path) -> Result<BTreeSet<EndpointId>> {
    let path = data_dir.join(PEERS_FILE);
    if !path.exists() {
        return Ok(BTreeSet::new());
    }
    let text = fs::read(&path)
        .map(|bytes| String::from_utf8_lossy(&bytes).into_owned())
        .with_context(|| format!("failed to read {}", path.display()))?;
    let raw: Vec<String> = serde_json::from_str(&text).unwrap_or_else(|err| {
        warn!("{} is damaged and starts empty again: {err}", path.display());
        Vec::new()
    });
    let mut out = BTreeSet::new();
    for item in raw {
        if let Ok(id) = item.parse::<EndpointId>() {
            out.insert(id);
        }
    }
    Ok(out)
}

pub fn save_peers(data_dir: &Path, peers: &BTreeSet<EndpointId>) -> Result<()> {
    fs::create_dir_all(data_dir)?;
    let list: Vec<String> = peers.iter().map(|id| id.to_string()).collect();
    let json = serde_json::to_string_pretty(&list)?;
    write_durably(&data_dir.join(PEERS_FILE), json.as_bytes())
}

/// Replaces a file in one step and only once the new content is on the disk, so that a power cut leaves the old or the
/// new one and never an empty one.
pub fn write_durably(path: &Path, content: &[u8]) -> Result<()> {
    use std::io::Write;
    let tmp = path.with_extension("json.tmp");
    let mut file = fs::File::create(&tmp).with_context(|| format!("failed to create {}", tmp.display()))?;
    file.write_all(content)?;
    file.sync_all()?;
    drop(file);
    fs::rename(&tmp, path).with_context(|| format!("failed to commit {}", path.display()))
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
struct StoredPendingApplies {
    #[serde(default)]
    friend: BTreeMap<String, i64>,
    #[serde(default)]
    mentor: BTreeMap<String, i64>,
}

pub type PendingApplies = HashMap<EndpointId, i64>;

/// Who was asked to be a friend or mentor and when. Their answer may come after a restart of this device.
pub fn load_pending_applies(data_dir: &Path) -> (PendingApplies, PendingApplies) {
    let stored: StoredPendingApplies = fs::read(data_dir.join(PENDING_APPLIES_FILE))
        .ok()
        .and_then(|bytes| serde_json::from_slice(&bytes).ok())
        .unwrap_or_default();
    let parse = |map: BTreeMap<String, i64>| {
        map.into_iter().filter_map(|(id, at)| Some((id.parse().ok()?, at))).collect()
    };
    (parse(stored.friend), parse(stored.mentor))
}

pub fn save_pending_applies(data_dir: &Path, friend: &PendingApplies, mentor: &PendingApplies) -> Result<()> {
    let text = |map: &PendingApplies| map.iter().map(|(id, at)| (id.to_string(), *at)).collect();
    let stored = StoredPendingApplies { friend: text(friend), mentor: text(mentor) };
    write_durably(&data_dir.join(PENDING_APPLIES_FILE), &serde_json::to_vec(&stored)?)
}

pub fn load_chat_history(data_dir: &Path) -> Result<BTreeMap<i32, Vec<String>>> {
    let path = data_dir.join(CHAT_HISTORY_FILE);
    if !path.exists() {
        return Ok(BTreeMap::new());
    }
    let text = fs::read_to_string(&path)
        .with_context(|| format!("failed to read {}", path.display()))?;
    let raw: BTreeMap<i32, Vec<String>> = serde_json::from_str(&text)
        .with_context(|| format!("invalid JSON in {}", path.display()))?;
    Ok(raw)
}

pub fn save_chat_history(data_dir: &Path, history: &BTreeMap<i32, Vec<String>>) -> Result<()> {
    fs::create_dir_all(data_dir)?;
    let json = serde_json::to_string(history)?;
    let tmp = data_dir.join("chat_history.json.tmp");
    fs::write(&tmp, json)?;
    fs::rename(&tmp, data_dir.join(CHAT_HISTORY_FILE))?;
    Ok(())
}

pub fn load_leaderboard_scores(data_dir: &Path) -> Result<Vec<String>> {
    let path = data_dir.join(LEADERBOARD_SCORES_FILE);
    if !path.exists() {
        return Ok(Vec::new());
    }
    let text = fs::read_to_string(&path)
        .with_context(|| format!("failed to read {}", path.display()))?;
    let raw: Vec<String> = serde_json::from_str(&text)
        .with_context(|| format!("invalid JSON in {}", path.display()))?;
    Ok(raw)
}

pub fn save_leaderboard_scores(data_dir: &Path, envelopes_hex: &[String]) -> Result<()> {
    fs::create_dir_all(data_dir)?;
    let json = serde_json::to_string(envelopes_hex)?;
    let tmp = data_dir.join("leaderboard_scores.json.tmp");
    fs::write(&tmp, json)?;
    fs::rename(&tmp, data_dir.join(LEADERBOARD_SCORES_FILE))?;
    Ok(())
}

pub fn load_local_profile(data_dir: &Path) -> Result<Option<PeerProfile>> {
    let path = data_dir.join(PROFILE_FILE);
    if !path.exists() {
        return Ok(None);
    }
    let text = fs::read_to_string(&path)
        .with_context(|| format!("failed to read {}", path.display()))?;
    let profile: PeerProfile = serde_json::from_str(&text)
        .with_context(|| format!("invalid JSON in {}", path.display()))?;
    if !profile.is_meaningful() {
        return Ok(None);
    }
    Ok(Some(profile))
}

pub fn save_local_profile(data_dir: &Path, profile: &PeerProfile) -> Result<()> {
    fs::create_dir_all(data_dir)?;
    let json = serde_json::to_string_pretty(profile)?;
    let tmp = data_dir.join("profile.json.tmp");
    fs::write(&tmp, json)?;
    fs::rename(&tmp, data_dir.join(PROFILE_FILE))?;
    Ok(())
}

pub fn load_peer_profiles(data_dir: &Path) -> Result<BTreeMap<EndpointId, StoredPeerProfile>> {
    let path = data_dir.join(PEER_PROFILES_FILE);
    if !path.exists() {
        return Ok(BTreeMap::new());
    }
    let text = fs::read_to_string(&path)
        .with_context(|| format!("failed to read {}", path.display()))?;
    let raw: BTreeMap<String, StoredPeerProfile> = serde_json::from_str(&text)
        .with_context(|| format!("invalid JSON in {}", path.display()))?;
    let mut out = BTreeMap::new();
    for (key, mut stored) in raw {
        if !stored.profile.is_meaningful() {
            continue;
        }
        if let Ok(id) = key.parse::<EndpointId>() {
            stored.updated_at = stored.updated_at.max(0);
            out.insert(id, stored);
        }
    }
    Ok(out)
}

pub fn save_peer_profiles(
    data_dir: &Path,
    profiles: &BTreeMap<EndpointId, StoredPeerProfile>,
) -> Result<()> {
    fs::create_dir_all(data_dir)?;
    let mut raw: BTreeMap<String, StoredPeerProfile> = BTreeMap::new();
    for (id, stored) in profiles {
        if !stored.profile.is_meaningful() {
            continue;
        }
        raw.insert(
            id.to_string(),
            StoredPeerProfile {
                profile: stored.profile.clone(),
                updated_at: stored.updated_at.max(0),
            },
        );
    }
    let json = serde_json::to_string(&raw)?;
    let tmp = data_dir.join("peer_profiles.json.tmp");
    fs::write(&tmp, json)?;
    fs::rename(&tmp, data_dir.join(PEER_PROFILES_FILE))?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp_dir(name: &str) -> std::path::PathBuf {
        let dir = std::env::temp_dir().join(format!("ascnet-p2p-{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        dir
    }

    #[test]
    fn identity_survives_restarts_and_a_damaged_file_does_not_stop_the_node() {
        let dir = temp_dir("identity");
        let first = load_or_create_key(&dir).unwrap().public();
        assert_eq!(load_or_create_key(&dir).unwrap().public(), first);

        fs::write(dir.join(KEY_FILE), b"").unwrap();
        let second = load_or_create_key(&dir).unwrap().public();
        assert_ne!(second, first);
        assert_eq!(load_or_create_key(&dir).unwrap().public(), second);

        save_peers(&dir, &BTreeSet::from([first])).unwrap();
        assert_eq!(load_peers(&dir).unwrap(), BTreeSet::from([first]));
        fs::write(dir.join(PEERS_FILE), [0u8, 159]).unwrap();
        assert!(load_peers(&dir).unwrap().is_empty());
        fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn local_profile_roundtrips_utf8_and_ignores_empty() {
        let temp_dir = std::env::temp_dir().join(format!(
            "ascnet-p2p-profile-test-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let profile = PeerProfile {
            name: "露西亚".into(),
            level: 120,
            guild_name: "GrayRaven".into(),
            ..Default::default()
        };
        assert_eq!(load_local_profile(&temp_dir).expect("load missing profile"), None);

        save_local_profile(&temp_dir, &profile).expect("save profile");
        assert!(!temp_dir.join("profile.json.tmp").exists());
        assert_eq!(load_local_profile(&temp_dir).expect("load profile"), Some(profile));

        save_local_profile(&temp_dir, &PeerProfile::default()).expect("save empty profile");
        assert_eq!(load_local_profile(&temp_dir).expect("load empty profile"), None);

        let _ = fs::remove_dir_all(&temp_dir);
    }

    #[test]
    fn peer_profiles_roundtrip_utf8_and_skip_invalid() {
        let temp_dir = std::env::temp_dir().join(format!(
            "ascnet-p2p-peer-profiles-test-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        assert!(load_peer_profiles(&temp_dir)
            .expect("load missing peer profiles")
            .is_empty());

        let valid_id = SecretKey::from_bytes(&[11u8; 32]).public();
        let empty_id = SecretKey::from_bytes(&[12u8; 32]).public();
        let stored_valid = StoredPeerProfile {
            profile: PeerProfile {
                name: "丽芙".into(),
                level: 115,
                head_portrait_id: 9000001,
                head_frame_id: 9000002,
                sign: "你好指挥官".into(),
                ..Default::default()
            },
            updated_at: 1_766_400_000,
        };
        let mut input = BTreeMap::new();
        input.insert(valid_id, stored_valid.clone());
        input.insert(
            empty_id,
            StoredPeerProfile {
                profile: PeerProfile::default(),
                updated_at: 1_766_400_001,
            },
        );
        save_peer_profiles(&temp_dir, &input).expect("save peer profiles");
        assert!(!temp_dir.join("peer_profiles.json.tmp").exists());

        // Inject an invalid peer key into the file to ensure loader skips it cleanly.
        let path = temp_dir.join(PEER_PROFILES_FILE);
        let mut raw: BTreeMap<String, serde_json::Value> =
            serde_json::from_str(&fs::read_to_string(&path).expect("read saved")).expect("parse");
        raw.insert(
            "not-an-endpoint-id".into(),
            serde_json::json!({"profile":{"name":"Ghost","level":99},"updated_at":100}),
        );
        fs::write(&path, serde_json::to_string(&raw).expect("encode")).expect("write");

        let loaded = load_peer_profiles(&temp_dir).expect("load peer profiles");
        assert_eq!(loaded.len(), 1);
        assert_eq!(loaded.get(&valid_id), Some(&stored_valid));
        assert!(!loaded.contains_key(&empty_id));

        let _ = fs::remove_dir_all(&temp_dir);
    }

    #[test]
    fn leaderboard_scores_roundtrip_and_missing_returns_empty() {
        let temp_dir = std::env::temp_dir().join(format!(
            "ascnet-p2p-lb-scores-test-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        assert!(load_leaderboard_scores(&temp_dir)
            .expect("load missing leaderboard scores")
            .is_empty());

        let envelopes = vec!["deadbeef01".to_string(), "cafebabe02".to_string()];
        save_leaderboard_scores(&temp_dir, &envelopes).expect("save leaderboard scores");
        assert!(!temp_dir.join("leaderboard_scores.json.tmp").exists());
        assert_eq!(
            load_leaderboard_scores(&temp_dir).expect("load saved leaderboard scores"),
            envelopes
        );

        let _ = fs::remove_dir_all(&temp_dir);
    }
}
