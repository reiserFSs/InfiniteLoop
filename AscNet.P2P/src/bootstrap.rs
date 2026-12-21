use std::sync::Arc;
use std::time::Duration;

use anyhow::{bail, Result};
use iroh::EndpointId;
use serde::{Deserialize, Serialize};
use tokio::task::JoinHandle;
use tracing::{debug, info, warn};

use crate::node::P2PNode;

const MAX_BOOTSTRAP_BODY_BYTES: usize = 64 * 1024;

#[derive(Debug, Serialize)]
struct AnnounceBody<'a> {
    node_id: &'a str,
}

#[derive(Debug, Deserialize)]
struct PeersResponse {
    #[serde(default)]
    peers: Vec<String>,
}

/// Builds the bootstrap HTTP client after ensuring a rustls CryptoProvider is installed.
pub fn build_bootstrap_client() -> Result<reqwest::Client> {
    let _ = rustls::crypto::ring::default_provider().install_default();
    Ok(reqwest::Client::builder()
        .timeout(Duration::from_secs(10))
        .user_agent("ascnet-p2p/0.1")
        .build()?)
}

/// Spawns a background task that periodically announces this node's public EndpointId
/// to a stateless HTTP bootstrap rendezvous service and seeds gossip topics with active peers.
pub fn spawn_bootstrap_loop(node: Arc<P2PNode>, base_url: String) -> JoinHandle<()> {
    let base = base_url.trim_end_matches('/').to_string();
    tokio::spawn(async move {
        let client = match build_bootstrap_client() {
            Ok(c) => c,
            Err(err) => {
                warn!("failed to build bootstrap HTTP client: {err:#}");
                return;
            }
        };

        let mut interval = tokio::time::interval(Duration::from_secs(180));
        loop {
            interval.tick().await;
            if let Err(err) = sync_once(&client, &node, &base).await {
                debug!("bootstrap sync against {base} failed: {err:#}");
            }
        }
    })
}

async fn sync_once(client: &reqwest::Client, node: &P2PNode, base: &str) -> Result<()> {
    let self_id = node.id();
    let self_str = self_id.to_string();

    let announce_resp = client
        .post(format!("{base}/announce"))
        .json(&AnnounceBody { node_id: &self_str })
        .send()
        .await?;
    if !announce_resp.status().is_success() {
        debug!(
            "bootstrap announce to {base} returned HTTP {}",
            announce_resp.status()
        );
    }

    let resp = client.get(format!("{base}/peers")).send().await?;
    if !resp.status().is_success() {
        return Ok(());
    }
    if resp.content_length().is_some_and(|len| len > MAX_BOOTSTRAP_BODY_BYTES as u64) {
        bail!("bootstrap /peers response exceeded {MAX_BOOTSTRAP_BODY_BYTES} bytes");
    }
    let bytes = resp.bytes().await?;
    if bytes.len() > MAX_BOOTSTRAP_BODY_BYTES {
        bail!("bootstrap /peers response exceeded {MAX_BOOTSTRAP_BODY_BYTES} bytes");
    }
    let body: PeersResponse = serde_json::from_slice(&bytes)?;
    let peers: Vec<EndpointId> = body
        .peers
        .iter()
        .filter_map(|s| s.parse::<EndpointId>().ok())
        .filter(|id| *id != self_id)
        .take(64)
        .collect();

    if !peers.is_empty() {
        info!("bootstrap discovered {} active peer(s) from {base}", peers.len());
        node.register_bootstrap_peers(peers).await?;
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn bootstrap_client_builds_with_rustls_provider() {
        assert!(build_bootstrap_client().is_ok());
    }
}
