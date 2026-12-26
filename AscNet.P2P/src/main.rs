use std::net::{IpAddr, Ipv4Addr, SocketAddr};
use std::path::PathBuf;
use std::sync::Arc;

use anyhow::Result;
use ascnet_p2p::bridge::serve_bridge;
use ascnet_p2p::node::P2PNode;
use tracing::info;

const DEFAULT_BOOTSTRAP_URL: &str = "https://ascnet-p2p-bootstrap.8roku8.workers.dev";

#[tokio::main]
async fn main() -> Result<()> {
    let _ = rustls::crypto::ring::default_provider().install_default();
    tracing_subscriber::fmt()
        .with_env_filter(
            tracing_subscriber::EnvFilter::try_from_default_env()
                .unwrap_or_else(|_| "ascnet_p2p=info,iroh::protocol=error,warn".into()),
        )
        .init();

    let mut port: u16 = 2336;
    let mut data_dir = PathBuf::from(".runtime/p2p");
    let mut bootstrap_url = match std::env::var("ASCNET_P2P_BOOTSTRAP_URL") {
        Ok(val) => {
            let trimmed = val.trim();
            if trimmed.is_empty() || trimmed.eq_ignore_ascii_case("none") {
                None
            } else {
                Some(trimmed.to_string())
            }
        }
        Err(_) => Some(DEFAULT_BOOTSTRAP_URL.to_string()),
    };
    let mut args = std::env::args().skip(1);
    while let Some(arg) = args.next() {
        match arg.as_str() {
            "--port" => {
                let val = args
                    .next()
                    .ok_or_else(|| anyhow::anyhow!("--port requires a value"))?;
                port = val.parse()?;
            }
            "--data-dir" => {
                let val = args
                    .next()
                    .ok_or_else(|| anyhow::anyhow!("--data-dir requires a value"))?;
                data_dir = PathBuf::from(val);
            }
            "--bootstrap-url" => {
                let val = args
                    .next()
                    .ok_or_else(|| anyhow::anyhow!("--bootstrap-url requires a value"))?;
                let trimmed = val.trim();
                if trimmed.is_empty() || trimmed.eq_ignore_ascii_case("none") {
                    bootstrap_url = None;
                } else {
                    bootstrap_url = Some(trimmed.to_string());
                }
            }
            "--help" | "-h" => {
                println!(
                    "ascnet-p2p --port <2336> --data-dir <.runtime/p2p> [--bootstrap-url <url|none>]"
                );
                return Ok(());
            }
            other => {
                anyhow::bail!("unknown argument: {other}");
            }
        }
    }

    let node = Arc::new(tokio::time::timeout(
        std::time::Duration::from_secs(45),
        P2PNode::start(Some(data_dir)),
    ).await.map_err(|_| anyhow::anyhow!("P2P initialization timed out"))??);
    if let Some(url) = bootstrap_url {
        ascnet_p2p::bootstrap::spawn_bootstrap_loop(Arc::clone(&node), url);
    }
    let friends = Arc::clone(&node);
    tokio::spawn(async move {
        let mut interval = tokio::time::interval(std::time::Duration::from_secs(60));
        loop {
            interval.tick().await;
            friends.reach_saved_peers().await;
        }
    });
    let present = Arc::clone(&node);
    tokio::spawn(async move {
        loop {
            tokio::time::sleep(std::time::Duration::from_secs(60)).await;
            present.check_online_peers().await;
        }
    });
    let undelivered = Arc::clone(&node);
    tokio::spawn(async move {
        for round in 1u32.. {
            tokio::time::sleep(std::time::Duration::from_secs(30)).await;
            // Friends who come back are noticed by the rounds above. Others are tried now and then.
            ascnet_p2p::bridge::deliver_waiting(&undelivered, round % 20 == 1).await;
        }
    });
    let waiting = Arc::clone(&node);
    tokio::spawn(async move {
        let started = std::time::Instant::now();
        waiting.wait_network().await;
        info!("network ready after {} s", started.elapsed().as_secs());
    });
    let bind = SocketAddr::new(IpAddr::V4(Ipv4Addr::LOCALHOST), port);
    serve_bridge(node, bind).await
}
