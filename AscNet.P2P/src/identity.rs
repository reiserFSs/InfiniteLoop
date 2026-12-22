use std::collections::{BTreeMap, BTreeSet};
use std::fs;
use std::path::Path;

use anyhow::{Context, Result};
use iroh::{EndpointId, SecretKey};

use crate::protocol::PeerProfile;

const KEY_FILE: &str = "node.key";
const PEERS_FILE: &str = "peers.json";
const CHAT_HISTORY_FILE: &str = "chat_history.json";
const PROFILE_FILE: &str = "profile.json";

/// Loads a persistent Ed25519 secret key from `<data_dir>/node.key`, generating one on first run.
pub fn load_or_create_key(data_dir: &Path) -> Result<SecretKey> {
    fs::create_dir_all(data_dir)
        .with_context(|| format!("failed to create P2P data dir {}", data_dir.display()))?;
    let path = data_dir.join(KEY_FILE);
    if path.exists() {
        let hex_key = fs::read_to_string(&path)
            .with_context(|| format!("failed to read {}", path.display()))?;
        let bytes = hex::decode(hex_key.trim())
            .with_context(|| format!("invalid hex key in {}", path.display()))?;
        let arr: [u8; 32] = bytes
            .try_into()
            .map_err(|_| anyhow::anyhow!("{} must contain 32-byte key", path.display()))?;
        return Ok(SecretKey::from_bytes(&arr));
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
    let text = fs::read_to_string(&path)
        .with_context(|| format!("failed to read {}", path.display()))?;
    let raw: Vec<String> = serde_json::from_str(&text)
        .with_context(|| format!("invalid JSON in {}", path.display()))?;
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
    let tmp = data_dir.join("peers.json.tmp");
    fs::write(&tmp, json)?;
    fs::rename(&tmp, data_dir.join(PEERS_FILE))?;
    Ok(())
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

pub fn load_local_profile(data_dir: &Path) -> Result<Option<PeerProfile>> {
    let path = data_dir.join(PROFILE_FILE);
    if !path.exists() {
        return Ok(None);
    }
    let text = fs::read_to_string(&path)
        .with_context(|| format!("failed to read {}", path.display()))?;
    let profile: PeerProfile = serde_json::from_str(&text)
        .with_context(|| format!("invalid JSON in {}", path.display()))?;
    if profile.name.trim().is_empty() && profile.level == 0 {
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

#[cfg(test)]
mod tests {
    use super::*;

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
}
