# AscNet.DiscordBridge

Minimal-RSS Rust relay bridging PGR World Chat channels `1–7` over AscNet P2P with Discord channels. Each in-game player posts under their own display name via per-channel Discord Webhooks, and Discord replies appear in-game as `[Discord] <DisplayName>`.

Because it connects to a local headless `ascnet-p2p` sidecar, running both on a Raspberry Pi 4 also gives the P2P mesh a 24/7 anchor peer for World Chat history and War Zone / PPC leaderboard snapshots.

## Discord Bot Setup
1. In the [Discord Developer Portal](https://discord.com/developers/applications), create an application and add a **Bot**.
2. Under **Bot → Privileged Gateway Intents**, enable **Message Content Intent**.
3. Invite the bot to your server with permissions: **View Channels**, **Send Messages**, **Read Message History**, and **Manage Webhooks** (or supply explicit `webhook_url` entries in `config.json`).

## Config
Copy `deploy/discord-bridge.example.json` to `/etc/ascnet-discord-bridge/config.json` (`chmod 600`), and set `bot_token` + `discord_channel_id` (all 7 PGR World Chat channels funnel into that one Discord channel by default, showing `[CH1] [Guild] PlayerName` in Discord and broadcasting Discord messages across CH1–CH7).

### Optional: Stickers, Avatars (PFP + Frame) & Titles
Extract client assets locally and copy them to `/var/lib/ascnet-discord-bridge/{stickers,avatars}`:
```bash
python3 Scripts/extract_pgr_stickers.py --install "<PGR game dir>" --out .runtime/pgr-stickers
python3 Scripts/extract_pgr_avatars.py --install "<PGR game dir>" --out .runtime/pgr-avatars
```
Set `avatar_listen_addr` (`127.0.0.1:2338`) plus either a permanent HTTPS `avatar_base_url` (e.g. a named Cloudflare Tunnel / reverse proxy) or `cloudflared_metrics_url` (`http://127.0.0.1:20241/quicktunnel`) with `deploy/ascnet-avatar-tunnel.service` to serve composited PFP+Frame PNGs to Discord webhooks.

## Cross-compiling for Raspberry Pi 4 (aarch64 Linux)
```bash
cargo zigbuild --manifest-path AscNet.P2P/Cargo.toml --target aarch64-unknown-linux-gnu.2.36 --release
cargo zigbuild --manifest-path AscNet.DiscordBridge/Cargo.toml --target aarch64-unknown-linux-gnu.2.36 --release
```

## Systemd (Pi 4)
Update `User=ascnet` in the two `.service` files to your Pi username, then:
```bash
sudo mkdir -p /var/lib/ascnet-p2p /etc/ascnet-discord-bridge
sudo cp deploy/discord-bridge.example.json /etc/ascnet-discord-bridge/config.json
sudo chown -R <user>:<user> /var/lib/ascnet-p2p /etc/ascnet-discord-bridge
sudo chmod 600 /etc/ascnet-discord-bridge/config.json
sudo cp deploy/ascnet-p2p.service deploy/ascnet-discord-bridge.service /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now ascnet-p2p ascnet-discord-bridge
journalctl -u ascnet-p2p -u ascnet-discord-bridge -f
```
