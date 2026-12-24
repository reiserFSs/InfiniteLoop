use std::collections::{HashMap, VecDeque};
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::time::{Duration, Instant};

use anyhow::{anyhow, Result};
use futures_util::{SinkExt, StreamExt};
use reqwest::multipart::{Form, Part};
use reqwest::StatusCode;
use serde::Deserialize;
use serde_json::{json, Value};
use tokio::io::AsyncReadExt;
use tokio::sync::{mpsc, RwLock};
use tokio::time::MissedTickBehavior;
use tokio_tungstenite::tungstenite::Message;
use tracing::{debug, error, info, warn};

use crate::avatars::AvatarStore;
use crate::config::BridgeConfig;
use crate::format::{
    format_discord_author, format_discord_message, format_pgr_content, format_pgr_title_line,
    parse_sticker_id, prepend_title_line, sanitize_webhook_username,
};
use crate::p2p_client::{InboundPgrChat, OutboundPgrChat};

const DISCORD_API_BASE: &str = "https://discord.com/api/v10";
const DEFAULT_GATEWAY_URL: &str = "wss://gateway.discord.gg/?v=10&encoding=json";
const USER_AGENT: &str = "DiscordBot (https://github.com/reiserFSs/InfiniteLoop, 0.1.0)";
const WEBHOOK_NAME: &str = "AscNet World Chat";

// GUILD_MESSAGES (1 << 9) | MESSAGE_CONTENT (1 << 15): avoids GUILD_CREATE bursts on low-RSS Pi 4.
const GATEWAY_INTENTS: u64 = (1 << 9) | (1 << 15);
const GATEWAY_CONNECT_TIMEOUT: Duration = Duration::from_secs(15);
const WEBHOOK_RETRY_COOLDOWN: Duration = Duration::from_secs(300);

const RATE_WINDOW: Duration = Duration::from_secs(10);
const MAX_MSGS_PER_PEER_PER_WINDOW: usize = 6;
const MAX_RATE_TRACKED_PEERS: usize = 2_048;
const MAX_STICKER_BYTES: usize = 2 * 1024 * 1024;
const TITLE_GROUP_WINDOW: Duration = Duration::from_secs(300);
const MAX_GROUPED_MESSAGES: usize = 8;

#[derive(Debug, Clone)]
struct LastWebhookHeader {
    webhook_id: Option<String>,
    username: String,
    avatar_url: Option<String>,
    title_line: Option<String>,
    group_started: Instant,
    grouped_count: usize,
}

fn extract_webhook_id(webhook_url: &str) -> Option<String> {
    let rest = webhook_url.split("/webhooks/").nth(1)?;
    let id = rest.split('/').next()?;
    if !id.is_empty() && id.chars().all(|c| c.is_ascii_digit()) {
        Some(id.to_string())
    } else {
        None
    }
}

#[derive(Debug, Deserialize)]
struct GatewayBotResponse {
    url: String,
}

#[derive(Debug, Deserialize)]
struct WebhookInfo {
    id: String,
    #[serde(default)]
    name: Option<String>,
    #[serde(default)]
    token: Option<String>,
}

struct PeerRateLimiter {
    windows: HashMap<String, VecDeque<Instant>>,
}

impl PeerRateLimiter {
    fn new() -> Self {
        Self {
            windows: HashMap::new(),
        }
    }

    fn allow(&mut self, peer_id: &str) -> bool {
        let now = Instant::now();
        if !self.windows.contains_key(peer_id) && self.windows.len() >= MAX_RATE_TRACKED_PEERS {
            self.windows.retain(|_, q| {
                while q.front().is_some_and(|t| now.saturating_duration_since(*t) > RATE_WINDOW) {
                    q.pop_front();
                }
                !q.is_empty()
            });
            if self.windows.len() >= MAX_RATE_TRACKED_PEERS {
                return false;
            }
        }
        let q = self.windows.entry(peer_id.to_string()).or_default();
        while q.front().is_some_and(|t| now.saturating_duration_since(*t) > RATE_WINDOW) {
            q.pop_front();
        }
        if q.len() >= MAX_MSGS_PER_PEER_PER_WINDOW {
            return false;
        }
        q.push_back(now);
        true
    }
}

pub struct DiscordRest {
    client: reqwest::Client,
    config: Arc<BridgeConfig>,
    /// Discord channel_id -> resolved webhook URL
    webhooks: RwLock<HashMap<String, String>>,
    /// Cooldown for retrying auto-webhook discovery after transient failures
    webhook_retry_at: RwLock<HashMap<String, Instant>>,
    /// Last successful webhook header per Discord channel for grouped title dedup
    last_webhook_headers: std::sync::Mutex<HashMap<String, LastWebhookHeader>>,
}

impl DiscordRest {
    pub fn new(config: Arc<BridgeConfig>) -> Result<Self> {
        let mut roots = rustls::RootCertStore::empty();
        roots.extend(webpki_roots::TLS_SERVER_ROOTS.iter().cloned());
        let tls = rustls::ClientConfig::builder_with_provider(Arc::new(
            rustls::crypto::ring::default_provider(),
        ))
        .with_safe_default_protocol_versions()?
        .with_root_certificates(roots)
        .with_no_client_auth();

        let client = reqwest::Client::builder()
            .user_agent(USER_AGENT)
            .use_preconfigured_tls(tls)
            .timeout(Duration::from_secs(15))
            .build()?;

        let mut initial_webhooks = HashMap::new();
        for target in config.pgr_to_discord.values() {
            if let Some(ref url) = target.webhook_url {
                initial_webhooks.insert(target.channel_id.clone(), url.clone());
            }
        }

        Ok(Self {
            client,
            config,
            webhooks: RwLock::new(initial_webhooks),
            webhook_retry_at: RwLock::new(HashMap::new()),
            last_webhook_headers: std::sync::Mutex::new(HashMap::new()),
        })
    }

    fn should_omit_title(
        &self,
        channel_id: &str,
        webhook_url: &str,
        username: &str,
        avatar_url: Option<&str>,
        title_line: Option<&str>,
    ) -> bool {
        let Some(title) = title_line else {
            return false;
        };
        let Some(wh_id) = extract_webhook_id(webhook_url) else {
            return false;
        };
        let Ok(guard) = self.last_webhook_headers.lock() else {
            return false;
        };
        let Some(last) = guard.get(channel_id) else {
            return false;
        };
        last.webhook_id.as_deref() == Some(wh_id.as_str())
            && last.username == username
            && last.avatar_url.as_deref() == avatar_url
            && last.title_line.as_deref() == Some(title)
            && last.group_started.elapsed() < TITLE_GROUP_WINDOW
            && last.grouped_count < MAX_GROUPED_MESSAGES
    }

    fn record_webhook_post(
        &self,
        channel_id: &str,
        webhook_url: &str,
        username: &str,
        avatar_url: Option<&str>,
        title_line: Option<&str>,
        title_omitted: bool,
    ) {
        let Ok(mut guard) = self.last_webhook_headers.lock() else {
            return;
        };
        let webhook_id = extract_webhook_id(webhook_url);
        let now = Instant::now();
        if let Some(last) = guard.get_mut(channel_id) {
            if last.webhook_id.is_some()
                && last.webhook_id == webhook_id
                && last.username == username
                && last.avatar_url.as_deref() == avatar_url
                && last.title_line.as_deref() == title_line
                && last.group_started.elapsed() < TITLE_GROUP_WINDOW
                && last.grouped_count < MAX_GROUPED_MESSAGES
            {
                last.grouped_count += 1;
                return;
            }
        }
        if title_omitted {
            // The message just sent omitted the title, but the group was interrupted or expired
            // while in flight — do not start a fresh title-suppression group.
            guard.remove(channel_id);
            return;
        }
        guard.insert(
            channel_id.to_string(),
            LastWebhookHeader {
                webhook_id,
                username: username.to_string(),
                avatar_url: avatar_url.map(str::to_string),
                title_line: title_line.map(str::to_string),
                group_started: now,
                grouped_count: 1,
            },
        );
    }

    fn clear_webhook_header(&self, channel_id: &str) {
        if let Ok(mut guard) = self.last_webhook_headers.lock() {
            guard.remove(channel_id);
        }
    }

    pub fn clear_all_webhook_headers(&self) {
        if let Ok(mut guard) = self.last_webhook_headers.lock() {
            guard.clear();
        }
    }

    pub fn on_gateway_message(&self, msg: &Value) {
        let Some(channel_id) = msg.get("channel_id").and_then(Value::as_str) else {
            return;
        };
        if !self.config.discord_to_pgr.contains_key(channel_id) {
            return;
        }
        let Ok(mut guard) = self.last_webhook_headers.lock() else {
            return;
        };
        let Some(last) = guard.get(channel_id) else {
            return;
        };
        let incoming_wh = msg.get("webhook_id").and_then(Value::as_str);
        let incoming_author = msg
            .pointer("/author/username")
            .and_then(Value::as_str)
            .unwrap_or("");
        let is_same_webhook_echo = incoming_wh.is_some()
            && incoming_wh == last.webhook_id.as_deref()
            && incoming_author == last.username;
        if !is_same_webhook_echo {
            guard.remove(channel_id);
        }
    }

    fn auth_header(&self) -> String {
        format!("Bot {}", self.config.bot_token)
    }

    pub async fn fetch_gateway_url(&self) -> String {
        let url = format!("{DISCORD_API_BASE}/gateway/bot");
        match self
            .client
            .get(&url)
            .header("Authorization", self.auth_header())
            .send()
            .await
        {
            Ok(resp) if resp.status().is_success() => {
                if let Ok(body) = resp.json::<GatewayBotResponse>().await {
                    return append_gateway_query(&body.url);
                }
            }
            Ok(resp) => {
                warn!("GET /gateway/bot returned HTTP {}", resp.status());
            }
            Err(err) => {
                warn!("GET /gateway/bot failed: {}", err.without_url());
            }
        }
        DEFAULT_GATEWAY_URL.to_string()
    }

    /// Pre-resolves or creates webhooks for all unique configured Discord channels without webhook_url.
    pub async fn init_webhooks(&self) {
        for (channel_id, pgr_channels) in &self.config.discord_to_pgr {
            if self.webhooks.read().await.contains_key(channel_id) {
                continue;
            }
            match self.ensure_webhook(channel_id).await {
                Ok(url) => {
                    info!(
                        "resolved Discord webhook for PGR CH{pgr_channels:?} -> channel {channel_id}"
                    );
                    self.webhooks
                        .write()
                        .await
                        .insert(channel_id.clone(), url);
                }
                Err(err) => {
                    self.webhook_retry_at
                        .write()
                        .await
                        .insert(channel_id.clone(), Instant::now() + WEBHOOK_RETRY_COOLDOWN);
                    warn!(
                        "could not auto-create webhook for PGR CH{pgr_channels:?} (channel {channel_id}): {err:#}; will fall back to bot messages until next retry (grant Manage Webhooks or set webhook_url for per-player names)"
                    );
                }
            }
        }
    }

    async fn maybe_resolve_webhook(&self, channel_id: &str) -> Option<String> {
        if let Some(url) = self.webhooks.read().await.get(channel_id).cloned() {
            return Some(url);
        }
        let now = Instant::now();
        if self
            .webhook_retry_at
            .read()
            .await
            .get(channel_id)
            .is_some_and(|next| now < *next)
        {
            return None;
        }
        match self.ensure_webhook(channel_id).await {
            Ok(url) => {
                self.webhook_retry_at.write().await.remove(channel_id);
                self.webhooks
                    .write()
                    .await
                    .insert(channel_id.to_string(), url.clone());
                Some(url)
            }
            Err(err) => {
                self.webhook_retry_at
                    .write()
                    .await
                    .insert(channel_id.to_string(), now + WEBHOOK_RETRY_COOLDOWN);
                debug!("webhook lookup for channel {channel_id} failed: {err:#}");
                None
            }
        }
    }

    async fn ensure_webhook(&self, channel_id: &str) -> Result<String> {
        let list_url = format!("{DISCORD_API_BASE}/channels/{channel_id}/webhooks");
        let resp = self
            .client
            .get(&list_url)
            .header("Authorization", self.auth_header())
            .send()
            .await
            .map_err(|e| anyhow!("{}", e.without_url()))?;
        if resp.status().is_success() {
            if let Ok(list) = resp.json::<Vec<WebhookInfo>>().await {
                if let Some(wh) = list.into_iter().find(|w| {
                    w.name.as_deref() == Some(WEBHOOK_NAME)
                        && w.token.as_deref().is_some_and(|t| !t.is_empty())
                }) {
                    let token = wh.token.unwrap();
                    return Ok(format!("{DISCORD_API_BASE}/webhooks/{}/{token}", wh.id));
                }
            }
        } else {
            let status = resp.status();
            let text = resp.text().await.unwrap_or_default();
            return Err(anyhow!("list webhooks HTTP {status}: {text}"));
        }

        let create_resp = self
            .client
            .post(&list_url)
            .header("Authorization", self.auth_header())
            .json(&json!({ "name": WEBHOOK_NAME }))
            .send()
            .await
            .map_err(|e| anyhow!("{}", e.without_url()))?;
        if !create_resp.status().is_success() {
            let status = create_resp.status();
            let text = create_resp.text().await.unwrap_or_default();
            return Err(anyhow!("create webhook HTTP {status}: {text}"));
        }
        let created: WebhookInfo = create_resp.json().await?;
        let token = created
            .token
            .filter(|t| !t.is_empty())
            .ok_or_else(|| anyhow!("created webhook missing token"))?;
        Ok(format!("{DISCORD_API_BASE}/webhooks/{}/{token}", created.id))
    }

    async fn post_with_rate_limit(
        &self,
        url: &str,
        target_label: &str,
        use_bot_auth: bool,
        body: &Value,
    ) -> Result<StatusCode> {
        for attempt in 0..2 {
            let mut req = self.client.post(url).json(body);
            if use_bot_auth {
                req = req.header("Authorization", self.auth_header());
            }
            let resp = req
                .send()
                .await
                .map_err(|e| anyhow!("{}", e.without_url()))?;
            let status = resp.status();
            if status == StatusCode::TOO_MANY_REQUESTS && attempt == 0 {
                let wait_secs = extract_retry_after(resp).await;
                debug!("Discord rate limited ({target_label}); waiting {wait_secs:.2}s");
                tokio::time::sleep(Duration::from_secs_f64(wait_secs)).await;
                continue;
            }
            if !status.is_success() {
                let text = resp.text().await.unwrap_or_default();
                warn!("Discord POST {target_label} returned {status}: {text}");
            }
            return Ok(status);
        }
        Ok(StatusCode::TOO_MANY_REQUESTS)
    }

    pub async fn send_player_message(
        &self,
        channel_id: &str,
        username: &str,
        avatar_url: Option<&str>,
        title_line: Option<&str>,
        content: &str,
    ) -> Result<()> {
        if let Some(wh_url) = self.maybe_resolve_webhook(channel_id).await {
            let omit_title =
                self.should_omit_title(channel_id, &wh_url, username, avatar_url, title_line);
            let effective_title = if omit_title { None } else { title_line };
            let webhook_content = prepend_title_line(content.to_string(), effective_title);
            let mut payload = json!({
                "username": username,
                "content": webhook_content,
                "allowed_mentions": { "parse": [] }
            });
            if let Some(url) = avatar_url {
                payload["avatar_url"] = json!(url);
            }
            let label = format!("webhook(channel={channel_id})");
            let status = self
                .post_with_rate_limit(&wh_url, &label, false, &payload)
                .await?;
            if status.is_success() {
                self.record_webhook_post(
                    channel_id,
                    &wh_url,
                    username,
                    avatar_url,
                    title_line,
                    omit_title,
                );
                return Ok(());
            }
            if status == StatusCode::NOT_FOUND || status == StatusCode::UNAUTHORIZED {
                self.clear_webhook_header(channel_id);
                self.webhooks.write().await.remove(channel_id);
                if let Ok(new_url) = self.ensure_webhook(channel_id).await {
                    self.webhooks
                        .write()
                        .await
                        .insert(channel_id.to_string(), new_url.clone());
                    let retry_content = prepend_title_line(content.to_string(), title_line);
                    payload["content"] = json!(retry_content);
                    let retry_status = self
                        .post_with_rate_limit(&new_url, &label, false, &payload)
                        .await?;
                    if retry_status.is_success() {
                        self.record_webhook_post(
                            channel_id,
                            &new_url,
                            username,
                            avatar_url,
                            title_line,
                            false,
                        );
                        return Ok(());
                    }
                } else {
                    self.webhook_retry_at
                        .write()
                        .await
                        .insert(channel_id.to_string(), Instant::now() + WEBHOOK_RETRY_COOLDOWN);
                }
            }
        }

        // Fallback to plain bot message if webhook unavailable or failed.
        self.clear_webhook_header(channel_id);
        let msg_url = format!("{DISCORD_API_BASE}/channels/{channel_id}/messages");
        let label = format!("channel_message(channel={channel_id})");
        let fallback_body = prepend_title_line(content.to_string(), title_line);
        let fallback_text = if fallback_body.starts_with("-# ") {
            format!("**{username}**:\n{fallback_body}")
        } else {
            format!("**{username}**: {fallback_body}")
        };
        let fallback_payload = json!({
            "content": fallback_text,
            "allowed_mentions": { "parse": [] }
        });
        let _ = self
            .post_with_rate_limit(&msg_url, &label, true, &fallback_payload)
            .await?;
        Ok(())
    }

    async fn post_multipart_with_rate_limit(
        &self,
        url: &str,
        target_label: &str,
        use_bot_auth: bool,
        payload_json: &str,
        bytes: &[u8],
        filename: &str,
        mime: &str,
    ) -> Result<StatusCode> {
        for attempt in 0..2 {
            let json_part = Part::text(payload_json.to_string()).mime_str("application/json")?;
            let file_part = Part::bytes(bytes.to_vec())
                .file_name(filename.to_string())
                .mime_str(mime)?;
            let form = Form::new()
                .part("payload_json", json_part)
                .part("files[0]", file_part);
            let mut req = self.client.post(url).multipart(form);
            if use_bot_auth {
                req = req.header("Authorization", self.auth_header());
            }
            let resp = req
                .send()
                .await
                .map_err(|e| anyhow!("{}", e.without_url()))?;
            let status = resp.status();
            if status == StatusCode::TOO_MANY_REQUESTS && attempt == 0 {
                let wait_secs = extract_retry_after(resp).await;
                debug!("Discord rate limited ({target_label}); waiting {wait_secs:.2}s");
                tokio::time::sleep(Duration::from_secs_f64(wait_secs)).await;
                continue;
            }
            if !status.is_success() {
                let text = resp.text().await.unwrap_or_default();
                warn!("Discord multipart POST {target_label} returned {status}: {text}");
            }
            return Ok(status);
        }
        Ok(StatusCode::TOO_MANY_REQUESTS)
    }

    pub async fn send_player_sticker(
        &self,
        channel_id: &str,
        username: &str,
        avatar_url: Option<&str>,
        title_line: Option<&str>,
        file_path: &Path,
        mime: &str,
        filename: &str,
    ) -> Result<bool> {
        let Some(bytes) = read_bounded_sticker(file_path).await? else {
            return Ok(false);
        };

        if let Some(wh_url) = self.maybe_resolve_webhook(channel_id).await {
            let omit_title =
                self.should_omit_title(channel_id, &wh_url, username, avatar_url, title_line);
            let effective_title = if omit_title { None } else { title_line };
            let mut payload = json!({
                "username": username,
                "allowed_mentions": { "parse": [] }
            });
            if let Some(url) = avatar_url {
                payload["avatar_url"] = json!(url);
            }
            if let Some(line) = effective_title {
                payload["content"] = json!(line);
            }
            let payload_json = serde_json::to_string(&payload)?;
            let label = format!("webhook_sticker(channel={channel_id})");
            let status = self
                .post_multipart_with_rate_limit(
                    &wh_url,
                    &label,
                    false,
                    &payload_json,
                    &bytes,
                    filename,
                    mime,
                )
                .await?;
            if status.is_success() {
                self.record_webhook_post(
                    channel_id,
                    &wh_url,
                    username,
                    avatar_url,
                    title_line,
                    omit_title,
                );
                return Ok(true);
            }
            if status == StatusCode::NOT_FOUND || status == StatusCode::UNAUTHORIZED {
                self.clear_webhook_header(channel_id);
                self.webhooks.write().await.remove(channel_id);
                if let Ok(new_url) = self.ensure_webhook(channel_id).await {
                    self.webhooks
                        .write()
                        .await
                        .insert(channel_id.to_string(), new_url.clone());
                    if let Some(line) = title_line {
                        payload["content"] = json!(line);
                    }
                    let retry_json = serde_json::to_string(&payload)?;
                    let retry_status = self
                        .post_multipart_with_rate_limit(
                            &new_url,
                            &label,
                            false,
                            &retry_json,
                            &bytes,
                            filename,
                            mime,
                        )
                        .await?;
                    if retry_status.is_success() {
                        self.record_webhook_post(
                            channel_id,
                            &new_url,
                            username,
                            avatar_url,
                            title_line,
                            false,
                        );
                        return Ok(true);
                    }
                } else {
                    self.webhook_retry_at
                        .write()
                        .await
                        .insert(channel_id.to_string(), Instant::now() + WEBHOOK_RETRY_COOLDOWN);
                }
            }
        }

        self.clear_webhook_header(channel_id);
        let msg_url = format!("{DISCORD_API_BASE}/channels/{channel_id}/messages");
        let label = format!("channel_sticker(channel={channel_id})");
        let fallback_content = match title_line {
            Some(line) if !line.is_empty() => format!("**{username}**:\n{line}"),
            _ => format!("**{username}**:"),
        };
        let fallback_json = serde_json::to_string(&json!({
            "content": fallback_content,
            "allowed_mentions": { "parse": [] }
        }))?;
        let status = self
            .post_multipart_with_rate_limit(
                &msg_url,
                &label,
                true,
                &fallback_json,
                &bytes,
                filename,
                mime,
            )
            .await?;
        Ok(status.is_success())
    }
}

async fn read_bounded_sticker(file_path: &Path) -> Result<Option<Vec<u8>>> {
    let file = tokio::fs::File::open(file_path).await?;
    let mut bytes = Vec::new();
    file.take((MAX_STICKER_BYTES + 1) as u64)
        .read_to_end(&mut bytes)
        .await?;
    if bytes.is_empty() || bytes.len() > MAX_STICKER_BYTES {
        return Ok(None);
    }
    Ok(Some(bytes))
}

async fn resolve_sticker_file(
    stickers_dir: &Path,
    emoji_id: u32,
) -> Option<(PathBuf, &'static str, String)> {
    for (ext, mime) in [
        ("png", "image/png"),
        ("webp", "image/webp"),
        ("gif", "image/gif"),
    ] {
        let filename = format!("{emoji_id}.{ext}");
        let path = stickers_dir.join(&filename);
        if let Ok(meta) = tokio::fs::metadata(&path).await {
            if meta.is_file() && meta.len() > 0 && meta.len() <= MAX_STICKER_BYTES as u64 {
                return Some((path, mime, filename));
            }
        }
    }
    None
}

async fn extract_retry_after(resp: reqwest::Response) -> f64 {
    let header_val = resp
        .headers()
        .get("retry-after")
        .and_then(|v| v.to_str().ok())
        .and_then(|s| s.parse::<f64>().ok())
        .filter(|v| v.is_finite());
    let body_val = resp
        .json::<Value>()
        .await
        .ok()
        .and_then(|v| v.get("retry_after").and_then(|r| r.as_f64()))
        .filter(|v| v.is_finite());
    body_val.or(header_val).unwrap_or(1.0).clamp(0.25, 10.0)
}

fn append_gateway_query(base: &str) -> String {
    let trimmed = base.trim_end_matches('/');
    if trimmed.contains('?') {
        trimmed.to_string()
    } else {
        format!("{trimmed}/?v=10&encoding=json")
    }
}

/// Consumes inbound PGR world chat messages and relays them to Discord webhooks.
pub async fn run_pgr_to_discord_worker(
    config: Arc<BridgeConfig>,
    rest: Arc<DiscordRest>,
    avatars: Arc<AvatarStore>,
    mut rx: mpsc::Receiver<InboundPgrChat>,
) {
    let mut limiter = PeerRateLimiter::new();
    while let Some(msg) = rx.recv().await {
        let Some(target) = config.pgr_to_discord.get(&msg.channel) else {
            continue;
        };
        let show_tag = config.show_channel_tag
            && config
                .discord_to_pgr
                .get(&target.channel_id)
                .is_some_and(|chs| chs.len() > 1);
        let guild_opt = config
            .show_guild_tag
            .then_some(msg.guild_name.as_str());
        let title_line = config
            .show_title
            .then(|| avatars.title_for(msg.nameplate_id))
            .flatten()
            .and_then(format_pgr_title_line);

        if msg.msg_type == 2 {
            if !config.relay_stickers {
                continue;
            }
            if !limiter.allow(&msg.from_peer) {
                debug!("rate-limited PGR peer {} on CH{}", msg.from_peer, msg.channel);
                continue;
            }
            let username = sanitize_webhook_username(
                &msg.nick_name,
                &msg.from_peer,
                config.is_gm_peer(&msg.from_peer),
                show_tag.then_some(msg.channel),
                guild_opt,
            );
            let avatar_url = avatars.avatar_url(msg.icon, msg.head_frame_id).await;
            if let (Some(dir), Some(emoji_id)) =
                (config.stickers_dir.as_deref(), parse_sticker_id(&msg.content))
            {
                if let Some((path, mime, filename)) = resolve_sticker_file(dir, emoji_id).await {
                    match rest
                        .send_player_sticker(
                            &target.channel_id,
                            &username,
                            avatar_url.as_deref(),
                            title_line.as_deref(),
                            &path,
                            mime,
                            &filename,
                        )
                        .await
                    {
                        Ok(true) => continue,
                        Ok(false) => {}
                        Err(err) => {
                            warn!(
                                "failed to relay PGR CH{} sticker {emoji_id} to Discord channel {}: {err:#}",
                                msg.channel, target.channel_id
                            );
                            continue;
                        }
                    }
                }
            }
            if let Err(err) = rest
                .send_player_message(
                    &target.channel_id,
                    &username,
                    avatar_url.as_deref(),
                    title_line.as_deref(),
                    "*[Sticker]*",
                )
                .await
            {
                warn!(
                    "failed to relay PGR CH{} sticker fallback to Discord channel {}: {err:#}",
                    msg.channel, target.channel_id
                );
            }
            continue;
        }

        let Some(content) = format_pgr_content(msg.msg_type, &msg.content, config.relay_stickers)
        else {
            continue;
        };
        if !limiter.allow(&msg.from_peer) {
            debug!("rate-limited PGR peer {} on CH{}", msg.from_peer, msg.channel);
            continue;
        }
        let username = sanitize_webhook_username(
            &msg.nick_name,
            &msg.from_peer,
            config.is_gm_peer(&msg.from_peer),
            show_tag.then_some(msg.channel),
            guild_opt,
        );
        let avatar_url = avatars.avatar_url(msg.icon, msg.head_frame_id).await;
        if let Err(err) = rest
            .send_player_message(
                &target.channel_id,
                &username,
                avatar_url.as_deref(),
                title_line.as_deref(),
                &content,
            )
            .await
        {
            warn!(
                "failed to relay PGR CH{} message to Discord channel {}: {err:#}",
                msg.channel, target.channel_id
            );
        }
    }
}

#[derive(Default)]
struct GatewaySession {
    session_id: Option<String>,
    resume_url: Option<String>,
    seq: Option<u64>,
    established: bool,
}

enum SessionEnd {
    Resume,
    Fresh,
    Fatal(String),
}

/// Connects to Discord Gateway v10, maintains heartbeats/resume, and forwards `MESSAGE_CREATE` to P2P.
pub async fn run_gateway_loop(
    config: Arc<BridgeConfig>,
    rest: Arc<DiscordRest>,
    to_p2p: mpsc::Sender<OutboundPgrChat>,
) {
    let mut session = GatewaySession::default();
    let mut backoff = Duration::from_secs(2);
    let mut failed_resumes = 0u32;

    loop {
        let attempting_resume = session.session_id.is_some() && session.resume_url.is_some();
        let url = match (&session.session_id, &session.resume_url) {
            (Some(_), Some(resume)) => append_gateway_query(resume),
            _ => rest.fetch_gateway_url().await,
        };
        session.established = false;

        info!("connecting to Discord Gateway: {url}");
        match run_gateway_session(&config, &rest, &url, &mut session, &to_p2p).await {
            Ok(SessionEnd::Resume) => {
                if session.established {
                    backoff = Duration::from_secs(2);
                    failed_resumes = 0;
                } else {
                    if attempting_resume {
                        failed_resumes += 1;
                        if failed_resumes >= 2 {
                            session.session_id = None;
                            session.resume_url = None;
                            session.seq = None;
                            failed_resumes = 0;
                        }
                    }
                    backoff = (backoff * 2).min(Duration::from_secs(60));
                }
                tokio::time::sleep(backoff).await;
            }
            Ok(SessionEnd::Fresh) => {
                session.session_id = None;
                session.resume_url = None;
                session.seq = None;
                failed_resumes = 0;
                if session.established {
                    backoff = Duration::from_secs(2);
                }
                tokio::time::sleep(backoff).await;
                backoff = (backoff * 2).min(Duration::from_secs(60));
            }
            Ok(SessionEnd::Fatal(reason)) => {
                error!("fatal Discord Gateway error: {reason}; stopping gateway reconnects until restart");
                std::future::pending::<()>().await;
            }
            Err(err) => {
                if session.established {
                    backoff = Duration::from_secs(2);
                    failed_resumes = 0;
                } else if attempting_resume {
                    failed_resumes += 1;
                    if failed_resumes >= 2 {
                        session.session_id = None;
                        session.resume_url = None;
                        session.seq = None;
                        failed_resumes = 0;
                    }
                }
                warn!(
                    "Discord Gateway disconnected: {err:#}; reconnecting in {}s",
                    backoff.as_secs()
                );
                tokio::time::sleep(backoff).await;
                backoff = (backoff * 2).min(Duration::from_secs(60));
            }
        }
    }
}

async fn run_gateway_session(
    config: &BridgeConfig,
    rest: &DiscordRest,
    url: &str,
    session: &mut GatewaySession,
    to_p2p: &mpsc::Sender<OutboundPgrChat>,
) -> Result<SessionEnd> {
    let (ws, _) = tokio::time::timeout(
        GATEWAY_CONNECT_TIMEOUT,
        tokio_tungstenite::connect_async(url),
    )
    .await
    .map_err(|_| anyhow!("gateway WebSocket connect timed out"))??;
    let (mut write, mut read) = ws.split();

    // First frame from Discord must be OP 10 Hello.
    let hello_interval_ms = tokio::time::timeout(GATEWAY_CONNECT_TIMEOUT, async {
        loop {
            let Some(frame) = read.next().await else {
                return Err(anyhow!("gateway closed before Hello"));
            };
            match frame? {
                Message::Text(text) => {
                    let payload: Value = serde_json::from_str(&text)?;
                    if payload.get("op").and_then(Value::as_u64) == Some(10) {
                        let ms = payload
                            .pointer("/d/heartbeat_interval")
                            .and_then(Value::as_u64)
                            .unwrap_or(41_250);
                        return Ok(Ok(ms));
                    }
                }
                Message::Close(cf) => {
                    return Ok(Err(classify_close(
                        cf.map(|c| (c.code.into(), c.reason.to_string())),
                    )));
                }
                _ => {}
            }
        }
    })
    .await
    .map_err(|_| anyhow!("timed out waiting for Discord Gateway Hello"))??;

    let hello_interval_ms = match hello_interval_ms {
        Ok(ms) => ms,
        Err(end) => return Ok(end),
    };

    // Send Identify or Resume.
    if let (Some(sid), Some(seq)) = (&session.session_id, session.seq) {
        let resume = json!({
            "op": 6,
            "d": {
                "token": config.bot_token,
                "session_id": sid,
                "seq": seq
            }
        });
        write.send(Message::Text(resume.to_string().into())).await?;
        info!("sent Discord Gateway Resume (seq={seq})");
    } else {
        let identify = json!({
            "op": 2,
            "d": {
                "token": config.bot_token,
                "intents": GATEWAY_INTENTS,
                "properties": {
                    "os": std::env::consts::OS,
                    "browser": "ascnet-discord-bridge",
                    "device": "ascnet-discord-bridge"
                }
            }
        });
        write
            .send(Message::Text(identify.to_string().into()))
            .await?;
    }

    let interval_dur = Duration::from_millis(hello_interval_ms.max(5_000));
    let mut heartbeat_tick =
        tokio::time::interval_at(tokio::time::Instant::now() + interval_dur / 2, interval_dur);
    heartbeat_tick.set_missed_tick_behavior(MissedTickBehavior::Delay);
    let mut awaiting_ack = false;

    loop {
        tokio::select! {
            _ = heartbeat_tick.tick() => {
                if awaiting_ack {
                    warn!("Discord Gateway heartbeat ACK missed; reconnecting");
                    let _ = write.close().await;
                    return Ok(SessionEnd::Resume);
                }
                let hb = json!({ "op": 1, "d": session.seq });
                write.send(Message::Text(hb.to_string().into())).await?;
                awaiting_ack = true;
            }
            maybe_frame = read.next() => {
                let Some(frame) = maybe_frame else {
                    return Ok(SessionEnd::Resume);
                };
                match frame? {
                    Message::Text(text) => {
                        let Ok(payload) = serde_json::from_str::<Value>(&text) else {
                            continue;
                        };
                        if let Some(s) = payload.get("s").and_then(Value::as_u64) {
                            session.seq = Some(s);
                        }
                        match payload.get("op").and_then(Value::as_u64) {
                            Some(0) => {
                                handle_dispatch(config, rest, &payload, session, to_p2p);
                            }
                            Some(1) => {
                                let hb = json!({ "op": 1, "d": session.seq });
                                write.send(Message::Text(hb.to_string().into())).await?;
                            }
                            Some(7) => {
                                info!("Discord Gateway requested reconnect");
                                let _ = write.close().await;
                                return Ok(SessionEnd::Resume);
                            }
                            Some(9) => {
                                let resumable = payload.get("d").and_then(Value::as_bool).unwrap_or(false);
                                warn!("Discord Gateway invalid session (resumable={resumable})");
                                let _ = write.close().await;
                                return Ok(if resumable { SessionEnd::Resume } else { SessionEnd::Fresh });
                            }
                            Some(11) => {
                                awaiting_ack = false;
                            }
                            _ => {}
                        }
                    }
                    Message::Ping(data) => {
                        write.send(Message::Pong(data)).await?;
                    }
                    Message::Close(cf) => {
                        return Ok(classify_close(cf.map(|c| (c.code.into(), c.reason.to_string()))));
                    }
                    _ => {}
                }
            }
        }
    }
}

fn classify_close(close: Option<(u16, String)>) -> SessionEnd {
    let Some((code, reason)) = close else {
        return SessionEnd::Resume;
    };
    warn!("Discord Gateway closed with code {code}: {reason}");
    match code {
        4004 => SessionEnd::Fatal("Invalid bot token (code 4004)".into()),
        4010..=4013 => SessionEnd::Fatal(format!(
            "Invalid gateway configuration (code {code}: {reason})"
        )),
        4014 => SessionEnd::Fatal(
            "Disallowed intents (code 4014) — enable 'Message Content Intent' in Discord Developer Portal -> Bot".into(),
        ),
        4007 | 4009 => SessionEnd::Fresh,
        _ => SessionEnd::Resume,
    }
}

fn handle_dispatch(
    config: &BridgeConfig,
    rest: &DiscordRest,
    payload: &Value,
    session: &mut GatewaySession,
    to_p2p: &mpsc::Sender<OutboundPgrChat>,
) {
    let event_type = payload.get("t").and_then(Value::as_str).unwrap_or("");
    let Some(d) = payload.get("d") else { return };

    match event_type {
        "READY" => {
            rest.clear_all_webhook_headers();
            session.session_id = d.get("session_id").and_then(Value::as_str).map(str::to_string);
            session.resume_url = d
                .get("resume_gateway_url")
                .and_then(Value::as_str)
                .map(str::to_string);
            session.established = true;
            let bot_user = d
                .pointer("/user/username")
                .and_then(Value::as_str)
                .unwrap_or("unknown");
            info!(
                "Discord Gateway READY as '{bot_user}' (bridging {} channel(s))",
                config.pgr_to_discord.len()
            );
        }
        "RESUMED" => {
            session.established = true;
            info!("Discord Gateway session resumed");
        }
        "MESSAGE_CREATE" => {
            rest.on_gateway_message(d);
            if let Some(out) = parse_discord_message(config, d) {
                if to_p2p.try_send(out).is_err() {
                    warn!("dropping Discord->PGR chat message: outbound queue full");
                }
            }
        }
        _ => {}
    }
}

fn extract_display_name(member: Option<&Value>, author: &Value) -> String {
    if let Some(nick) = member
        .and_then(|m| m.get("nick"))
        .and_then(Value::as_str)
        .filter(|s| !s.trim().is_empty())
    {
        return nick.to_string();
    }
    if let Some(global) = author
        .get("global_name")
        .and_then(Value::as_str)
        .filter(|s| !s.trim().is_empty())
    {
        return global.to_string();
    }
    author
        .get("username")
        .and_then(Value::as_str)
        .unwrap_or("User")
        .to_string()
}

fn parse_discord_message(config: &BridgeConfig, d: &Value) -> Option<OutboundPgrChat> {
    let channel_id = d.get("channel_id").and_then(Value::as_str)?;
    let pgr_channels = config.discord_to_pgr.get(channel_id)?;

    // Ignore webhooks (including our own PGR->Discord relay!) and bots.
    if d.get("webhook_id").is_some_and(|v| !v.is_null()) {
        return None;
    }
    let author = d.get("author")?;
    if author.get("bot").and_then(Value::as_bool).unwrap_or(false) {
        return None;
    }

    // Only relay standard chat messages (0 = DEFAULT) and replies (19 = REPLY).
    let msg_type = d.get("type").and_then(Value::as_u64).unwrap_or(0);
    if msg_type != 0 && msg_type != 19 {
        return None;
    }

    let raw_author = extract_display_name(d.get("member"), author);
    let nick_name = format_discord_author(&raw_author);

    let mut mentions = HashMap::new();
    if let Some(arr) = d.get("mentions").and_then(Value::as_array) {
        for m in arr {
            if let Some(id) = m.get("id").and_then(Value::as_str) {
                let name = extract_display_name(m.get("member"), m);
                mentions.insert(id.to_string(), name);
            }
        }
    }

    let attachments: Vec<(String, Option<String>)> = d
        .get("attachments")
        .and_then(Value::as_array)
        .map(|arr| {
            arr.iter()
                .map(|a| {
                    let filename = a
                        .get("filename")
                        .and_then(Value::as_str)
                        .unwrap_or("")
                        .to_string();
                    let content_type = a
                        .get("content_type")
                        .and_then(Value::as_str)
                        .map(str::to_string);
                    (filename, content_type)
                })
                .collect()
        })
        .unwrap_or_default();

    let stickers: Vec<String> = d
        .get("sticker_items")
        .and_then(Value::as_array)
        .map(|arr| {
            arr.iter()
                .filter_map(|s| s.get("name").and_then(Value::as_str).map(str::to_string))
                .collect()
        })
        .unwrap_or_default();

    let reply_author = d
        .get("referenced_message")
        .and_then(|rm| rm.get("author"))
        .map(|ra| extract_display_name(None, ra));

    let raw_content = d.get("content").and_then(Value::as_str).unwrap_or("");
    let content = format_discord_message(
        raw_content,
        &mentions,
        &attachments,
        &stickers,
        reply_author.as_deref(),
    )?;

    Some(OutboundPgrChat {
        channels: pgr_channels.clone(),
        nick_name,
        content,
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::config::ChannelTarget;
    use std::collections::{BTreeMap, HashSet};

    fn test_config() -> BridgeConfig {
        let mut pgr_to_discord = BTreeMap::new();
        pgr_to_discord.insert(
            1,
            ChannelTarget {
                channel_id: "999".into(),
                webhook_url: None,
            },
        );
        BridgeConfig {
            p2p_addr: "127.0.0.1:2336".into(),
            bot_token: "test".into(),
            show_channel_tag: true,
            show_guild_tag: true,
            show_title: true,
            bridge_name: "Discord".into(),
            bridge_level: 120,
            bridge_icon: 9000001,
            bridge_head_frame_id: 0,
            bridge_sign: String::new(),
            gm_peer_ids: HashSet::new(),
            relay_stickers: true,
            stickers_dir: None,
            avatars_dir: None,
            avatar_listen_addr: None,
            avatar_base_url: None,
            cloudflared_metrics_url: None,
            pgr_to_discord,
            discord_to_pgr: HashMap::from([("999".into(), vec![1, 2, 3, 4, 5, 6, 7])]),
        }
    }

    #[test]
    fn ignores_bots_webhooks_and_unmapped_channels() {
        let cfg = test_config();
        let webhook_msg = json!({
            "channel_id": "999",
            "webhook_id": "555",
            "type": 0,
            "author": { "username": "Lucia", "bot": false },
            "content": "echo"
        });
        assert!(parse_discord_message(&cfg, &webhook_msg).is_none());

        let bot_msg = json!({
            "channel_id": "999",
            "type": 0,
            "author": { "username": "Bot", "bot": true },
            "content": "beep"
        });
        assert!(parse_discord_message(&cfg, &bot_msg).is_none());

        let unmapped = json!({
            "channel_id": "888",
            "type": 0,
            "author": { "username": "Alice", "bot": false },
            "content": "wrong channel"
        });
        assert!(parse_discord_message(&cfg, &unmapped).is_none());

        let user_msg = json!({
            "channel_id": "999",
            "type": 0,
            "member": { "nick": "ServerAlice" },
            "author": { "username": "alice", "global_name": "GlobalAlice", "bot": false },
            "content": "hello <@42>",
            "mentions": [{ "id": "42", "global_name": "Lucia", "username": "lucia" }]
        });
        let parsed = parse_discord_message(&cfg, &user_msg).expect("should parse");
        assert_eq!(parsed.channels, vec![1, 2, 3, 4, 5, 6, 7]);
        assert_eq!(parsed.nick_name, "[Discord] ServerAlice");
        assert_eq!(parsed.content, "hello @Lucia");
    }

    #[test]
    fn rate_limiter_caps_burst_per_peer() {
        let mut limiter = PeerRateLimiter::new();
        for _ in 0..MAX_MSGS_PER_PEER_PER_WINDOW {
            assert!(limiter.allow("peerA"));
        }
        assert!(!limiter.allow("peerA"));
        assert!(limiter.allow("peerB"));
    }

    #[tokio::test]
    async fn sticker_resolution_and_bounded_read_enforce_size_limits() {
        let temp_dir = std::env::temp_dir().join(format!(
            "ascnet-discord-sticker-test-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        tokio::fs::create_dir_all(&temp_dir).await.unwrap();

        let png_path = temp_dir.join("11000001.png");
        tokio::fs::write(&png_path, b"\x89PNG\r\n\x1a\n1234").await.unwrap();
        let resolved = resolve_sticker_file(&temp_dir, 11000001).await.expect("resolve png");
        assert_eq!(resolved.1, "image/png");
        assert_eq!(resolved.2, "11000001.png");
        assert_eq!(
            read_bounded_sticker(&resolved.0).await.unwrap().unwrap().len(),
            12
        );

        let webp_path = temp_dir.join("11000002.webp");
        tokio::fs::write(&webp_path, b"RIFF1234WEBP").await.unwrap();
        let resolved_webp = resolve_sticker_file(&temp_dir, 11000002).await.expect("resolve webp");
        assert_eq!(resolved_webp.1, "image/webp");

        // 0-byte and oversized (> 2 MiB) files must be rejected by both resolve and bounded read.
        let empty_path = temp_dir.join("11000003.png");
        tokio::fs::write(&empty_path, b"").await.unwrap();
        assert!(resolve_sticker_file(&temp_dir, 11000003).await.is_none());
        assert!(read_bounded_sticker(&empty_path).await.unwrap().is_none());

        let huge_path = temp_dir.join("11000004.png");
        tokio::fs::write(&huge_path, vec![0u8; MAX_STICKER_BYTES + 16])
            .await
            .unwrap();
        assert!(resolve_sticker_file(&temp_dir, 11000004).await.is_none());
        assert!(read_bounded_sticker(&huge_path).await.unwrap().is_none());

        let _ = tokio::fs::remove_dir_all(&temp_dir).await;
    }

    #[test]
    fn grouped_title_dedup_omits_duplicates_and_resets_on_interruption() {
        let rest = DiscordRest::new(Arc::new(test_config())).unwrap();
        let wh_url = "https://discord.com/api/webhooks/777/secret";
        let wh_url_new = "https://discord.com/api/webhooks/888/secret";
        let av1 = Some("https://avatars.example.com/avatar/9010103/9090008.png?v=2");
        let av2 = Some("https://avatars.example.com/avatar/9000001.png");
        let title = Some("-# Night Sovereign");

        assert!(!rest.should_omit_title("999", wh_url, "[CH1] reiserFS", av1, title));
        rest.record_webhook_post("999", wh_url, "[CH1] reiserFS", av1, title, false);
        assert!(rest.should_omit_title("999", wh_url, "[CH1] reiserFS", av1, title));

        // Own webhook echo on gateway must NOT clear grouping
        rest.on_gateway_message(&json!({
            "channel_id": "999",
            "webhook_id": "777",
            "author": { "username": "[CH1] reiserFS" }
        }));
        assert!(rest.should_omit_title("999", wh_url, "[CH1] reiserFS", av1, title));

        // Different player, title, webhook ID, or avatar_url does NOT omit
        assert!(!rest.should_omit_title("999", wh_url, "[CH1] Lucia", av1, title));
        assert!(!rest.should_omit_title("999", wh_url, "[CH1] reiserFS", av1, Some("-# Overlord")));
        assert!(!rest.should_omit_title("999", wh_url_new, "[CH1] reiserFS", av1, title));
        assert!(!rest.should_omit_title("999", wh_url, "[CH1] reiserFS", av2, title));

        // Discord user posting in the same channel resets grouping
        rest.on_gateway_message(&json!({
            "channel_id": "999",
            "author": { "username": "Yami", "bot": false }
        }));
        assert!(!rest.should_omit_title("999", wh_url, "[CH1] reiserFS", av1, title));

        // An in-flight omitted-title POST finishing after interruption must NOT fabricate a new group
        rest.record_webhook_post("999", wh_url, "[CH1] reiserFS", av1, title, true);
        assert!(!rest.should_omit_title("999", wh_url, "[CH1] reiserFS", av1, title));

        // Untitled message resets a prior titled group
        rest.record_webhook_post("999", wh_url, "[CH1] reiserFS", av1, title, false);
        assert!(rest.should_omit_title("999", wh_url, "[CH1] reiserFS", av1, title));
        rest.record_webhook_post("999", wh_url, "[CH1] reiserFS", av1, None, false);
        assert!(!rest.should_omit_title("999", wh_url, "[CH1] reiserFS", av1, title));

        // Consecutive cap re-shows title after MAX_GROUPED_MESSAGES
        rest.record_webhook_post("999", wh_url, "[CH1] reiserFS", av1, title, false);
        for _ in 1..MAX_GROUPED_MESSAGES {
            assert!(rest.should_omit_title("999", wh_url, "[CH1] reiserFS", av1, title));
            rest.record_webhook_post("999", wh_url, "[CH1] reiserFS", av1, title, true);
        }
        assert!(!rest.should_omit_title("999", wh_url, "[CH1] reiserFS", av1, title));
    }
}
