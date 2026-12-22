# P2P Federated Multiplayer (Design Note)

> Status: Implemented as opt-in Layer 0/1 + Guild Dorm P2P + Babylonia public hub P2P (`AscNet.P2P`, `AscNet.GameServer/P2P/P2PBridge.cs`, `BigWorldP2PHub.cs`, `Mods/babylonia-social`, and launcher Offline/Online toggle). Co-op combat rooms remain future work.
>
> Crypto model: direct peer RPCs (`PqDirectEnvelope`) use ephemeral FIPS-203 ML-KEM-1024 + AES-256-GCM + Ed25519 signatures for end-to-end post-quantum confidentiality and sender authenticity. Public gossip topics (`GossipSealedEnvelope`: World Chat, leaderboards, Guild Dorm) use Ed25519 sender authentication and sliding anti-replay protection over iroh QUIC TLS 1.3 hop-by-hop transport encryption; their framing key is derived from public topic headers, so topic subscribers can decode broadcast payloads.

## Goal

Enable multiplayer social, leaderboards, co-op, and shared-instance modes across local AscNet installs **without anyone hosting a public game server**. Every player continues to run their own local AscNet + local MongoDB and keeps full ownership of their save.

## Core Boundary (Why P2P + Minimal Signaling)

- **Central coordination server is game-agnostic:** holds zero Kuro tables/assets, zero game logic, and zero authoritative player accounts/saves. Its only job is peer discovery/presence, room/channel signaling, NAT traversal (STUN), and encrypted relay fallback when hole-punching fails.
- **Local AscNet stays authoritative for the player's own save:** progression, inventory, characters, and rewards are always written locally by each player's own AscNet instance.
- **Transport candidate:** Rust `iroh` (QUIC + NAT hole-punching + DERP-style relay fallback + Ed25519 peer identities) or equivalent WebSocket-signaled QUIC/WebRTC transport, usable across Windows, macOS, and Android.

## Architecture Layers

### Layer 0 — Identity, Signaling & Transport
- **Peer identity:** each local AscNet install generates a persistent Ed25519 keypair (`PeerId`) linked to its local profile. Friends add each other by `PeerId` or short-lived invite code.
- **Central broker (minimal, stateless/ephemeral):**
  - Peer presence & room/channel rendezvous (channel ID / room code -> active peer endpoints).
  - Encrypted relay fallback for strict NATs (broker never sees plaintext payloads).
  - Optional ephemeral signed-digest relay for async leaderboards/announcements.
- **Local bridge:** an opt-in sidecar or module in AscNet / `AscNet.Launcher` exposes peer messaging to `AscNet.GameServer` handlers while keeping offline solo play identical when disabled.

### Layer 1 — Async Social, Chat & Community Boards
No real-time lockstep required; easiest first milestone.

- **In-game Chat & Social** (`ChatModule.cs`, `ChatSocialModule.cs`, `SocialModule.cs`, `MentorModule.cs`):
  - Bridge P2P pub/sub channels (world/region/custom rooms) and E2E-encrypted DMs straight into existing in-game chat pushes.
  - Serve public profile snapshots, showcase characters, support constructs, and dorm visit snapshots directly from each peer.
- **Leaderboards** (`ArenaModule.cs`, `BossModule.cs`, `TransfiniteModule.cs`, `ArenaForgeModule.cs`):
  - Peers exchange signed score entries (bracket/season, stage, score, team snapshot, timestamp).
  - Because players own their local MongoDB, boards should support **friend-group / private rooms** and explicit trust separation (e.g., friend-only vs. public boards, sanity bounds on team/damage/time, and an explicit sandbox/GM-modified indicator rather than pretending local DBs are tamper-proof).
- **Arena Forge sharing** (`ArenaForgeModule.cs`):
  - Share custom encounter specs/wave presets peer-to-peer or via room codes, with per-preset leaderboards.

### Layer 2 — Live Peer-Hosted Instances (Ephemeral Rooms)
One peer acts as the ephemeral room host for the session; no persistent save state is shared across MongoDB instances.

- **Babylonia (`BigWorld/` / StatusSync):**
  - Implemented for the public hub levels (`4001` Commercial District A, `5001` Commercial District B, `6001` F.O.S.) over per-level gossip topics (`ascnet/v1/bigworld/{level_id}`), keeping quests, progression, followers (Lucia), and private/instanced levels local.
  - Replicates each remote peer's active controlled avatar (coating/Commandant DIY + weapon) and native `XRpcNpcPositionAndRotation` movement updates up to 24 visible peers (friends/guildmates first, then nearest distance with hysteresis), plus Babylonia Hub Chat (`ChatChannelType.Room`) and the zero-diff `Mods/babylonia-social` mod for in-world chat opening and overhead player nameplates.
- **Guild Dorm (`GuildDormModule.cs` / `GuildDormRoomService`):**
  - Replicate peer avatars, movement, notes, and furniture interactions across a shared room instance.
- **Co-op & Arena Forge Co-op (`CoopModule.cs`, `ArenaForgeModule.cs`):**
  - Implement room lifecycle (`CreateRoomRequest`, `MatchRoomRequest`, ready/load/sync) coordinated by the room host over P2P.
  - Extend the same co-op room transport to custom **Arena Forge** encounters so friends can co-op custom boss/wave setups.
  - Each peer validates and settles its own local rewards on completion.

## Open Questions for Next Iteration (Post-5.0)

1. **Transport & packaging:** embed the P2P node directly inside `AscNet.Launcher` (Rust, easy `iroh` integration across PC/macOS) vs. a standalone sidecar shared by PC, macOS, and Android.
2. **Trust & moderation:** friend-only rooms first vs. public channels/boards (rate limiting, mute/block lists, anti-spam, GM-flag separation on leaderboards).
3. **First playable slice:** recommended order is **Layer 0 -> In-game Chat + Friend Profiles + Arena Forge preset/score sharing -> Babylonia shared lobby -> Co-op combat rooms**.
