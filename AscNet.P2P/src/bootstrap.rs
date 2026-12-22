use std::net::SocketAddr;
use std::sync::Arc;
use std::time::Duration;

use anyhow::{bail, Result};
use iroh::dns::DnsResolver;
use iroh::EndpointId;
use reqwest::dns::{Addrs, Name, Resolve, Resolving};
use serde::{Deserialize, Serialize};
use tokio::task::JoinHandle;
use tracing::{debug, info, warn};

use crate::node::P2PNode;

const MAX_BOOTSTRAP_BODY_BYTES: usize = 64 * 1024;
const DNS_TIMEOUT: Duration = Duration::from_secs(5);

#[derive(Debug, Serialize)]
struct AnnounceBody<'a> {
    node_id: &'a str,
}

#[derive(Debug, Deserialize)]
struct PeersResponse {
    #[serde(default)]
    peers: Vec<String>,
}

/// Resolves names the way the iroh endpoint does: the system's name servers first, then public ones.
#[derive(Debug, Clone)]
struct EndpointResolver(DnsResolver);

impl Resolve for EndpointResolver {
    fn resolve(&self, name: Name) -> Resolving {
        let resolver = self.0.clone();
        Box::pin(async move {
            let addrs: Vec<SocketAddr> = resolver
                .lookup_ipv4_ipv6(name.as_str(), DNS_TIMEOUT)
                .await?
                .map(|ip| SocketAddr::new(ip, 0))
                .collect();
            Ok(Box::new(addrs.into_iter()) as Addrs)
        })
    }
}

/// Builds the bootstrap HTTP client after ensuring a rustls CryptoProvider is installed.
///
/// The Android runtime is a bare Ubuntu inside Termux: libc often cannot resolve names there and it has no CA
/// certificates, so this uses the endpoint's resolver and the root certificates compiled in, as iroh's relays do.
pub fn build_bootstrap_client(resolver: DnsResolver) -> Result<reqwest::Client> {
    let _ = rustls::crypto::ring::default_provider().install_default();
    let roots = rustls::RootCertStore {
        roots: webpki_roots::TLS_SERVER_ROOTS.to_vec(),
    };
    let tls = rustls::ClientConfig::builder()
        .with_root_certificates(roots)
        .with_no_client_auth();
    Ok(reqwest::Client::builder()
        .tls_backend_preconfigured(tls)
        .dns_resolver(EndpointResolver(resolver))
        .timeout(Duration::from_secs(10))
        .user_agent("ascnet-p2p/0.1")
        .build()?)
}

/// Spawns a background task that periodically announces this node's public EndpointId
/// to a stateless HTTP bootstrap rendezvous service and seeds gossip topics with active peers.
pub fn spawn_bootstrap_loop(node: Arc<P2PNode>, base_url: String) -> JoinHandle<()> {
    let base = base_url.trim_end_matches('/').to_string();
    tokio::spawn(async move {
        let client = match node.dns_resolver().and_then(build_bootstrap_client) {
            Ok(c) => c,
            Err(err) => {
                warn!("failed to build bootstrap HTTP client: {err:#}");
                return;
            }
        };

        let mut interval = tokio::time::interval(Duration::from_secs(180));
        // Logged only when it changes: a phone can be without a network for hours.
        let mut reachable = None;
        loop {
            interval.tick().await;
            match sync_once(&client, &node, &base).await {
                Ok(()) if reachable != Some(true) => {
                    info!("meeting server reached");
                    reachable = Some(true);
                }
                Ok(()) => {}
                Err(err) if reachable != Some(false) => {
                    warn!("meeting server not reached, trying again every 3 minutes: {err:#}");
                    reachable = Some(false);
                }
                Err(err) => debug!("bootstrap sync against {base} failed: {err:#}"),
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
        debug!("bootstrap poll returned {} active peer(s) from {base}", peers.len());
        node.register_bootstrap_peers(peers).await?;
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn bootstrap_client_builds_with_rustls_provider() {
        assert!(build_bootstrap_client(DnsResolver::new()).is_ok());
    }
}
