use std::collections::{BTreeMap, HashMap, HashSet};
use std::fmt;
use std::fs;
use std::path::{Path, PathBuf};

use anyhow::{anyhow, bail, Context, Result};
use serde::Deserialize;

pub const MIN_WORLD_CHANNEL: i32 = 1;
pub const MAX_WORLD_CHANNEL: i32 = 8;
pub const DEFAULT_P2P_ADDR: &str = "127.0.0.1:2336";
pub const DEFAULT_GM_PEER_ID: &str =
    "79c2b698bd97a48723a312e54795574b5b36da3c46320c374b0d3c134f2acaf2";

#[derive(Clone, Deserialize)]
pub struct ChannelTarget {
    pub channel_id: String,
    #[serde(default)]
    pub webhook_url: Option<String>,
}

impl fmt::Debug for ChannelTarget {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("ChannelTarget")
            .field("channel_id", &self.channel_id)
            .field("webhook_url", &self.webhook_url.as_ref().map(|_| "<redacted>"))
            .finish()
    }
}

#[derive(Debug, Clone, Deserialize)]
struct RawConfig {
    #[serde(default = "default_p2p_addr")]
    p2p_addr: String,
    #[serde(default)]
    bot_token: String,
    #[serde(default)]
    discord_channel_id: String,
    #[serde(default)]
    webhook_url: Option<String>,
    #[serde(default = "default_pgr_channels")]
    pgr_channels: Vec<i32>,
    #[serde(default = "default_true")]
    show_channel_tag: bool,
    #[serde(default = "default_bridge_name")]
    bridge_name: String,
    #[serde(default = "default_bridge_level")]
    bridge_level: i32,
    #[serde(default = "default_bridge_icon")]
    bridge_icon: i32,
    #[serde(default)]
    bridge_head_frame_id: i32,
    #[serde(default = "default_bridge_sign")]
    bridge_sign: String,
    #[serde(default)]
    gm_peer_ids: Option<Vec<String>>,
    #[serde(default = "default_true")]
    relay_stickers: bool,
    #[serde(default)]
    stickers_dir: Option<String>,
    /// Optional explicit per-channel override map (PGR ch 1..=8 -> Discord target).
    #[serde(default)]
    channels: BTreeMap<String, ChannelTarget>,
}

fn default_p2p_addr() -> String {
    DEFAULT_P2P_ADDR.to_string()
}

fn default_pgr_channels() -> Vec<i32> {
    (MIN_WORLD_CHANNEL..=MAX_WORLD_CHANNEL).collect()
}

fn default_bridge_name() -> String {
    "Discord".to_string()
}

fn default_bridge_level() -> i32 {
    120
}

fn default_bridge_icon() -> i32 {
    9000001
}

fn default_bridge_sign() -> String {
    "Discord <-> World Chat Relay".to_string()
}

fn default_true() -> bool {
    true
}

#[derive(Clone)]
pub struct BridgeConfig {
    pub p2p_addr: String,
    pub bot_token: String,
    pub show_channel_tag: bool,
    pub bridge_name: String,
    pub bridge_level: i32,
    pub bridge_icon: i32,
    pub bridge_head_frame_id: i32,
    pub bridge_sign: String,
    pub gm_peer_ids: HashSet<String>,
    pub relay_stickers: bool,
    pub stickers_dir: Option<PathBuf>,
    /// PGR world channel (1..=8) -> Discord channel target
    pub pgr_to_discord: BTreeMap<i32, ChannelTarget>,
    /// Discord channel snowflake -> one or more PGR world channels (1..=7)
    pub discord_to_pgr: HashMap<String, Vec<i32>>,
}

impl fmt::Debug for BridgeConfig {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("BridgeConfig")
            .field("p2p_addr", &self.p2p_addr)
            .field("bot_token", &"<redacted>")
            .field("show_channel_tag", &self.show_channel_tag)
            .field("bridge_name", &self.bridge_name)
            .field("bridge_level", &self.bridge_level)
            .field("bridge_icon", &self.bridge_icon)
            .field("bridge_head_frame_id", &self.bridge_head_frame_id)
            .field("relay_stickers", &self.relay_stickers)
            .field("stickers_dir", &self.stickers_dir)
            .field("pgr_to_discord", &self.pgr_to_discord)
            .finish()
    }
}

fn validate_channel_id(id: &str, label: &str) -> Result<String> {
    let trimmed = id.trim();
    if trimmed.is_empty() || !trimmed.chars().all(|c| c.is_ascii_digit()) {
        bail!("invalid Discord channel_id '{trimmed}' for {label}");
    }
    Ok(trimmed.to_string())
}

fn validate_webhook_url(url: Option<String>, label: &str) -> Result<Option<String>> {
    let Some(raw) = url else {
        return Ok(None);
    };
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return Ok(None);
    }
    if !trimmed.starts_with("https://discord.com/api/webhooks/")
        && !trimmed.starts_with("https://discordapp.com/api/webhooks/")
    {
        bail!("invalid Discord webhook_url for {label}");
    }
    Ok(Some(trimmed.to_string()))
}

impl BridgeConfig {
    pub fn load(path: Option<&Path>) -> Result<Self> {
        let mut raw = if let Some(path) = path {
            let text = fs::read_to_string(path)
                .with_context(|| format!("failed to read config {}", path.display()))?;
            serde_json::from_str::<RawConfig>(&text)
                .with_context(|| format!("invalid JSON in {}", path.display()))?
        } else {
            RawConfig {
                p2p_addr: default_p2p_addr(),
                bot_token: String::new(),
                discord_channel_id: String::new(),
                webhook_url: None,
                pgr_channels: default_pgr_channels(),
                show_channel_tag: true,
                bridge_name: default_bridge_name(),
                bridge_level: default_bridge_level(),
                bridge_icon: default_bridge_icon(),
                bridge_head_frame_id: 0,
                bridge_sign: default_bridge_sign(),
                gm_peer_ids: None,
                relay_stickers: true,
                stickers_dir: None,
                channels: BTreeMap::new(),
            }
        };

        if let Ok(env_token) = std::env::var("DISCORD_BOT_TOKEN") {
            let trimmed = env_token.trim();
            if !trimmed.is_empty() {
                raw.bot_token = trimmed.to_string();
            }
        }
        if let Ok(env_channel) = std::env::var("DISCORD_CHANNEL_ID") {
            let trimmed = env_channel.trim();
            if !trimmed.is_empty() {
                raw.discord_channel_id = trimmed.to_string();
            }
        }
        if let Ok(env_wh) = std::env::var("DISCORD_WEBHOOK_URL") {
            let trimmed = env_wh.trim();
            if !trimmed.is_empty() {
                raw.webhook_url = Some(trimmed.to_string());
            }
        }
        if let Ok(env_addr) = std::env::var("ASCNET_P2P_ADDR") {
            let trimmed = env_addr.trim();
            if !trimmed.is_empty() {
                raw.p2p_addr = trimmed.to_string();
            }
        }
        if let Ok(env_channels) = std::env::var("ASCNET_DISCORD_CHANNELS") {
            for pair in env_channels.split(',').map(str::trim).filter(|s| !s.is_empty()) {
                let (pgr_str, disc_id) = pair.split_once(':').ok_or_else(|| {
                    anyhow!("ASCNET_DISCORD_CHANNELS entry '{pair}' must be '<pgr_ch>:<discord_channel_id>'")
                })?;
                raw.channels.insert(
                    pgr_str.trim().to_string(),
                    ChannelTarget {
                        channel_id: disc_id.trim().to_string(),
                        webhook_url: None,
                    },
                );
            }
        }
        if let Ok(env_stickers) = std::env::var("ASCNET_STICKERS_DIR") {
            let trimmed = env_stickers.trim();
            if !trimmed.is_empty() {
                raw.stickers_dir = Some(trimmed.to_string());
            }
        }
        if let Ok(env_gms) = std::env::var("ASCNET_GM_PEER_IDS") {
            let ids: Vec<String> = env_gms
                .split(',')
                .map(|s| s.trim().to_ascii_lowercase())
                .filter(|s| !s.is_empty())
                .collect();
            if !ids.is_empty() {
                raw.gm_peer_ids = Some(ids);
            }
        }

        Self::from_raw(raw)
    }

    fn from_raw(raw: RawConfig) -> Result<Self> {
        let bot_token = raw.bot_token.trim().to_string();
        if bot_token.is_empty() {
            bail!("missing bot_token (set in config JSON or DISCORD_BOT_TOKEN env var)");
        }

        let mut pgr_to_discord = BTreeMap::new();
        let mut discord_to_pgr: HashMap<String, Vec<i32>> = HashMap::new();

        if !raw.discord_channel_id.trim().is_empty() {
            let channel_id = validate_channel_id(&raw.discord_channel_id, "discord_channel_id")?;
            let webhook_url = validate_webhook_url(raw.webhook_url, "webhook_url")?;
            if raw.pgr_channels.is_empty() {
                bail!("pgr_channels must contain at least one channel ({MIN_WORLD_CHANNEL}..={MAX_WORLD_CHANNEL})");
            }
            for ch in raw.pgr_channels {
                if !(MIN_WORLD_CHANNEL..=MAX_WORLD_CHANNEL).contains(&ch) {
                    bail!(
                        "PGR channel {ch} out of range ({MIN_WORLD_CHANNEL}..={MAX_WORLD_CHANNEL})"
                    );
                }
                pgr_to_discord.insert(
                    ch,
                    ChannelTarget {
                        channel_id: channel_id.clone(),
                        webhook_url: webhook_url.clone(),
                    },
                );
            }
        }

        for (k, target) in raw.channels {
            let ch: i32 = k
                .trim()
                .parse()
                .with_context(|| format!("invalid PGR channel key '{k}' (expected {MIN_WORLD_CHANNEL}..={MAX_WORLD_CHANNEL})"))?;
            if !(MIN_WORLD_CHANNEL..=MAX_WORLD_CHANNEL).contains(&ch) {
                bail!("PGR channel {ch} out of range ({MIN_WORLD_CHANNEL}..={MAX_WORLD_CHANNEL})");
            }
            let channel_id = validate_channel_id(&target.channel_id, &format!("PGR channel {ch}"))?;
            let webhook_url =
                validate_webhook_url(target.webhook_url, &format!("PGR channel {ch}"))?;
            pgr_to_discord.insert(
                ch,
                ChannelTarget {
                    channel_id,
                    webhook_url,
                },
            );
        }

        if pgr_to_discord.is_empty() {
            bail!("set discord_channel_id (or channels map) in config JSON or DISCORD_CHANNEL_ID env var");
        }

        for (&ch, target) in &pgr_to_discord {
            let list = discord_to_pgr.entry(target.channel_id.clone()).or_default();
            if !list.contains(&ch) {
                list.push(ch);
            }
        }

        let gm_peer_ids: HashSet<String> = match raw.gm_peer_ids {
            Some(list) => list
                .into_iter()
                .map(|s| s.trim().to_ascii_lowercase())
                .filter(|s| !s.is_empty())
                .collect(),
            None => HashSet::from([DEFAULT_GM_PEER_ID.to_string()]),
        };

        let stickers_dir = raw
            .stickers_dir
            .as_deref()
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .map(PathBuf::from)
            .or_else(|| {
                let default_dir = PathBuf::from("/var/lib/ascnet-discord-bridge/stickers");
                default_dir.is_dir().then_some(default_dir)
            });

        Ok(Self {
            p2p_addr: raw.p2p_addr,
            bot_token,
            show_channel_tag: raw.show_channel_tag,
            bridge_name: raw.bridge_name,
            bridge_level: raw.bridge_level.max(1),
            bridge_icon: raw.bridge_icon.max(0),
            bridge_head_frame_id: raw.bridge_head_frame_id.max(0),
            bridge_sign: raw.bridge_sign,
            gm_peer_ids,
            relay_stickers: raw.relay_stickers,
            stickers_dir,
            pgr_to_discord,
            discord_to_pgr,
        })
    }

    pub fn is_gm_peer(&self, peer_id: &str) -> bool {
        self.gm_peer_ids.contains(&peer_id.trim().to_ascii_lowercase())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn single_discord_channel_funnels_all_seven_pgr_channels() {
        let json = r#"{
            "bot_token": "tok-123",
            "discord_channel_id": "111111111111111111",
            "webhook_url": "https://discord.com/api/webhooks/1/secret-tok"
        }"#;
        let raw: RawConfig = serde_json::from_str(json).unwrap();
        let cfg = BridgeConfig::from_raw(raw).unwrap();
        assert_eq!(cfg.pgr_to_discord.len(), 8);
        assert_eq!(cfg.bridge_head_frame_id, 0);
        assert_eq!(
            cfg.discord_to_pgr.get("111111111111111111"),
            Some(&vec![1, 2, 3, 4, 5, 6, 7, 8])
        );
        assert!(cfg.is_gm_peer(DEFAULT_GM_PEER_ID));
        let dbg = format!("{cfg:?}");
        assert!(!dbg.contains("tok-123") && !dbg.contains("secret-tok"));

        let oob_json = r#"{
            "bot_token": "tok-123",
            "discord_channel_id": "111111111111111111",
            "pgr_channels": [1, 9]
        }"#;
        let oob: RawConfig = serde_json::from_str(oob_json).unwrap();
        assert!(BridgeConfig::from_raw(oob).is_err());
    }
}
