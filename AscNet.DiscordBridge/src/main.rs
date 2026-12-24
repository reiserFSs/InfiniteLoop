mod avatars;
mod config;
mod discord;
mod format;
mod p2p_client;

use std::path::PathBuf;
use std::sync::Arc;

use anyhow::{bail, Result};
use tokio::sync::mpsc;
use tracing::info;

use crate::avatars::{run_avatar_http_server, run_cloudflared_watcher, AvatarStore};
use crate::config::BridgeConfig;
use crate::discord::{run_gateway_loop, run_pgr_to_discord_worker, DiscordRest};
use crate::p2p_client::{run_p2p_loop, InboundPgrChat, OutboundPgrChat};

async fn wait_for_shutdown() -> Result<()> {
    #[cfg(unix)]
    {
        use tokio::signal::unix::{signal, SignalKind};
        let mut sigterm = signal(SignalKind::terminate())?;
        tokio::select! {
            res = tokio::signal::ctrl_c() => res?,
            _ = sigterm.recv() => {}
        }
        Ok(())
    }
    #[cfg(not(unix))]
    {
        tokio::signal::ctrl_c().await?;
        Ok(())
    }
}

#[tokio::main(flavor = "multi_thread", worker_threads = 2)]
async fn main() -> Result<()> {
    let _ = rustls::crypto::ring::default_provider().install_default();
    tracing_subscriber::fmt()
        .with_env_filter(
            tracing_subscriber::EnvFilter::try_from_default_env()
                .unwrap_or_else(|_| "ascnet_discord_bridge=info,warn".into()),
        )
        .init();

    let mut config_path: Option<PathBuf> = std::env::var("ASCNET_DISCORD_CONFIG")
        .ok()
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty())
        .map(PathBuf::from);

    let mut args = std::env::args().skip(1);
    while let Some(arg) = args.next() {
        match arg.as_str() {
            "--config" | "-c" => {
                let val = args
                    .next()
                    .ok_or_else(|| anyhow::anyhow!("--config requires a file path"))?;
                config_path = Some(PathBuf::from(val));
            }
            "--help" | "-h" => {
                println!(
                    "ascnet-discord-bridge [--config <discord-bridge.json>]\n\
                     Env overrides: DISCORD_BOT_TOKEN, DISCORD_CHANNEL_ID, DISCORD_WEBHOOK_URL, ASCNET_P2P_ADDR, ASCNET_STICKERS_DIR, ASCNET_AVATARS_DIR, ASCNET_AVATAR_LISTEN_ADDR, ASCNET_AVATAR_BASE_URL, ASCNET_CLOUDFLARED_METRICS_URL, ASCNET_GM_PEER_IDS"
                );
                return Ok(());
            }
            other => bail!("unknown argument: {other}"),
        }
    }

    let config = Arc::new(BridgeConfig::load(config_path.as_deref())?);
    let rest = Arc::new(DiscordRest::new(Arc::clone(&config))?);
    let avatars = Arc::new(AvatarStore::load(&config));

    let (pgr_to_discord_tx, pgr_to_discord_rx) = mpsc::channel::<InboundPgrChat>(256);
    let (discord_to_pgr_tx, discord_to_pgr_rx) = mpsc::channel::<OutboundPgrChat>(256);

    info!(
        "starting ascnet-discord-bridge (p2p={}, channels={:?})",
        config.p2p_addr,
        config.pgr_to_discord.keys().collect::<Vec<_>>()
    );

    let avatar_http_handle = match config.avatar_listen_addr.clone() {
        Some(addr) if avatars.has_portraits() => Some(tokio::spawn(run_avatar_http_server(
            Arc::clone(&avatars),
            addr,
        ))),
        _ => None,
    };
    let cf_watcher_handle = match (
        config.avatar_base_url.as_ref(),
        config.cloudflared_metrics_url.clone(),
    ) {
        (None, Some(metrics_url)) if avatars.has_portraits() => Some(tokio::spawn(
            run_cloudflared_watcher(Arc::clone(&avatars), metrics_url),
        )),
        _ => None,
    };
    let init_rest = Arc::clone(&rest);
    let init_handle = tokio::spawn(async move {
        init_rest.init_webhooks().await;
    });
    let p2p_handle = tokio::spawn(run_p2p_loop(
        Arc::clone(&config),
        pgr_to_discord_tx,
        discord_to_pgr_rx,
    ));
    let worker_handle = tokio::spawn(run_pgr_to_discord_worker(
        Arc::clone(&config),
        Arc::clone(&rest),
        Arc::clone(&avatars),
        pgr_to_discord_rx,
    ));
    let gateway_handle = tokio::spawn(run_gateway_loop(
        Arc::clone(&config),
        Arc::clone(&rest),
        discord_to_pgr_tx,
    ));

    wait_for_shutdown().await?;
    info!("shutting down ascnet-discord-bridge");
    if let Some(h) = avatar_http_handle {
        h.abort();
    }
    if let Some(h) = cf_watcher_handle {
        h.abort();
    }
    init_handle.abort();
    p2p_handle.abort();
    worker_handle.abort();
    gateway_handle.abort();
    Ok(())
}
