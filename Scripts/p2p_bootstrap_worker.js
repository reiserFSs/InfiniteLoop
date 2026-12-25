/**
 * AscNet.P2P Stateless Rendezvous / Bootstrap Cloudflare Worker.
 *
 * Stores ONLY ephemeral active iroh EndpointIds (64-hex-char Ed25519 public keys)
 * with a 10-minute TTL so newly launched Online nodes can seed World Chat / Leaderboards /
 * Guild Dorm / Babylonia gossip meshes without manual peer copying.
 *
 * Zero game state, zero user accounts, zero message relay.
 *
 * Storage priority:
 *   1. `PEERS_DO` (recommended): single global SQLite-class Durable Object keeping the
 *      peer table in RAM with throttled SQLite persistence (~1 row write/peer every 6 min;
 *      100k req/day and 100k SQL rows written/day on Workers Free tier, survives eviction).
 *   2. `PEERS_KV` (legacy): wrapped in try/catch so KV daily quota errors fall back to
 *      per-isolate memory instead of returning HTTP 500 (Cloudflare 1101).
 *   3. Per-isolate memory map fallback for local dev or dashboard-only deploys.
 *
 * Deploy with: `npx wrangler deploy -c Scripts/p2p_bootstrap_wrangler.toml`
 */

import { DurableObject } from "cloudflare:workers";

const NODE_ID_RE = /^[0-9a-f]{64}$/;
const HEX_CHARS = "0123456789abcdef";
const TTL_SECONDS = 600;
const TTL_MS = TTL_SECONDS * 1000;
const SQL_REFRESH_THRESHOLD_MS = 300 * 1000;
const SQL_PRUNE_INTERVAL_MS = 300 * 1000;
const MAX_RETURNED_PEERS = 32;
const KV_SAMPLE_POOL = 256;
const MAX_MEM_PEERS = 2048;
const MAX_ANNOUNCE_BODY_BYTES = 4096;
const RATE_LIMIT_MAX_ANNOUNCES = 10;
const MAX_RATE_IPS = 4096;

function jsonResponse(payload, status, backend) {
  const headers = {
    "content-type": "application/json; charset=utf-8",
    "cache-control": "no-store",
  };
  if (backend) headers["x-bootstrap-backend"] = backend;
  return new Response(JSON.stringify(payload), { status, headers });
}

function createPeerStore() {
  const peers = new Map();
  const ipAnnounces = new Map();

  function checkRateLimit(ip, nodeId, now) {
    let entry = ipAnnounces.get(ip);
    if (!entry || entry.resetAt <= now) {
      if (ipAnnounces.size >= MAX_RATE_IPS && !ipAnnounces.has(ip)) {
        for (const [k, v] of ipAnnounces.entries()) {
          if (v.resetAt <= now) ipAnnounces.delete(k);
          if (ipAnnounces.size < MAX_RATE_IPS) break;
        }
        if (ipAnnounces.size >= MAX_RATE_IPS) return false;
      }
      entry = { resetAt: now + TTL_MS, ids: new Set() };
      ipAnnounces.set(ip, entry);
    }
    if (entry.ids.has(nodeId)) return true;
    if (entry.ids.size >= RATE_LIMIT_MAX_ANNOUNCES) return false;
    entry.ids.add(nodeId);
    return true;
  }

  function announce(clientIp, nodeId, now) {
    if (!checkRateLimit(clientIp, nodeId, now)) return false;
    if (peers.has(nodeId)) {
      peers.delete(nodeId);
    } else if (peers.size >= MAX_MEM_PEERS) {
      for (const [k, exp] of peers.entries()) {
        if (exp <= now) peers.delete(k);
      }
      while (peers.size >= MAX_MEM_PEERS) {
        const oldest = peers.keys().next().value;
        if (oldest === undefined) break;
        peers.delete(oldest);
      }
    }
    peers.set(nodeId, now + TTL_MS);
    return true;
  }

  function listPeers(now) {
    const pool = [];
    for (const [id, exp] of peers.entries()) {
      if (exp <= now) {
        peers.delete(id);
      } else {
        pool.push(id);
      }
    }
    return sampleRandom(pool, MAX_RETURNED_PEERS);
  }

  function seed(nodeId, expiresAt) {
    if (peers.size >= MAX_MEM_PEERS && !peers.has(nodeId)) return;
    peers.set(nodeId, expiresAt);
  }

  return { announce, listPeers, checkRateLimit, seed };
}

function sampleRandom(arr, count) {
  for (let i = arr.length - 1; i > 0; i--) {
    const j = Math.floor(Math.random() * (i + 1));
    [arr[i], arr[j]] = [arr[j], arr[i]];
  }
  return arr.slice(0, count);
}

const fallbackStore = createPeerStore();

export class PeerRegistry extends DurableObject {
  constructor(ctx, env) {
    super(ctx, env);
    this.sql = ctx?.storage?.sql ?? null;
    this.store = createPeerStore();
    this.sqlPersistedExpiry = new Map();
    this.lastPruneAt = 0;

    if (this.sql && ctx?.blockConcurrencyWhile) {
      ctx.blockConcurrencyWhile(async () => {
        try {
          this.sql.exec(
            "CREATE TABLE IF NOT EXISTS peers (node_id TEXT PRIMARY KEY, expires_at INTEGER NOT NULL)"
          );
          const now = Date.now();
          const rows = this.sql
            .exec(
              "SELECT node_id, expires_at FROM peers WHERE expires_at > ? ORDER BY expires_at DESC LIMIT ?",
              now,
              MAX_MEM_PEERS
            )
            .toArray();
          // Seed oldest-first so Map insertion order matches chronological LRU eviction.
          for (let i = rows.length - 1; i >= 0; i--) {
            const row = rows[i];
            const id = typeof row.node_id === "string" ? row.node_id : "";
            const exp = Number(row.expires_at);
            if (NODE_ID_RE.test(id) && Number.isFinite(exp) && exp > now) {
              this.store.seed(id, exp);
              this.sqlPersistedExpiry.set(id, exp);
            }
          }
        } catch {
          this.sql = null;
        }
      });
    }
  }

  async fetch(request) {
    const url = new URL(request.url);
    const now = Date.now();
    let backend = this.sql ? "do-sql" : "do-mem";

    if (request.method === "POST" && url.pathname === "/announce") {
      let body;
      try {
        body = await request.json();
      } catch {
        return jsonResponse({ error: "invalid json" }, 400, backend);
      }
      const nodeId = typeof body?.node_id === "string" ? body.node_id.trim().toLowerCase() : "";
      if (!NODE_ID_RE.test(nodeId)) {
        return jsonResponse({ error: "invalid node_id" }, 400, backend);
      }
      const clientIp = typeof body?.client_ip === "string" && body.client_ip ? body.client_ip : "unknown";
      if (!this.store.announce(clientIp, nodeId, now)) {
        return jsonResponse({ error: "rate limited" }, 429, backend);
      }
      if (this.sql) {
        const persistedExp = this.sqlPersistedExpiry.get(nodeId) ?? 0;
        const newExp = now + TTL_MS;
        if (persistedExp - now < SQL_REFRESH_THRESHOLD_MS) {
          if (this.sqlPersistedExpiry.size >= MAX_MEM_PEERS && !this.sqlPersistedExpiry.has(nodeId)) {
            for (const [k, exp] of this.sqlPersistedExpiry.entries()) {
              if (exp <= now) this.sqlPersistedExpiry.delete(k);
            }
          }
          if (this.sqlPersistedExpiry.size < MAX_MEM_PEERS || this.sqlPersistedExpiry.has(nodeId)) {
            try {
              this.sql.exec(
                "INSERT OR REPLACE INTO peers (node_id, expires_at) VALUES (?, ?)",
                nodeId,
                newExp
              );
              this.sqlPersistedExpiry.set(nodeId, newExp);
              if (now - this.lastPruneAt >= SQL_PRUNE_INTERVAL_MS) {
                this.lastPruneAt = now;
                this.sql.exec("DELETE FROM peers WHERE expires_at <= ?", now);
                for (const [k, exp] of this.sqlPersistedExpiry.entries()) {
                  if (exp <= now) this.sqlPersistedExpiry.delete(k);
                }
              }
            } catch {
              // Keep RAM cache serving even if SQLite write quota is ever exceeded.
              backend = "do-mem";
            }
          }
        }
      }
      return jsonResponse({ ok: true }, 200, backend);
    }

    if (request.method === "GET" && url.pathname === "/peers") {
      const peers = this.store.listPeers(now);
      return jsonResponse({ peers }, 200, backend);
    }

    return jsonResponse({ error: "not found" }, 404, backend);
  }
}

export default {
  async fetch(request, env) {
    const url = new URL(request.url);

    if (request.method === "POST" && url.pathname === "/announce") {
      const contentLength = Number(request.headers.get("content-length"));
      if (Number.isFinite(contentLength) && contentLength > MAX_ANNOUNCE_BODY_BYTES) {
        return jsonResponse({ error: "payload too large" }, 413);
      }
      let raw;
      try {
        raw = await request.text();
      } catch {
        return jsonResponse({ error: "invalid json" }, 400);
      }
      if (raw.length > MAX_ANNOUNCE_BODY_BYTES) {
        return jsonResponse({ error: "payload too large" }, 413);
      }
      let body;
      try {
        body = JSON.parse(raw);
      } catch {
        return jsonResponse({ error: "invalid json" }, 400);
      }
      const nodeId = typeof body?.node_id === "string" ? body.node_id.trim().toLowerCase() : "";
      if (!NODE_ID_RE.test(nodeId)) {
        return jsonResponse({ error: "invalid node_id" }, 400);
      }
      const clientIp = request.headers.get("cf-connecting-ip") || "unknown";

      if (env?.PEERS_DO) {
        try {
          const stub = env.PEERS_DO.get(env.PEERS_DO.idFromName("global"));
          const res = await stub.fetch("https://peers.internal/announce", {
            method: "POST",
            headers: { "content-type": "application/json" },
            body: JSON.stringify({ node_id: nodeId, client_ip: clientIp }),
          });
          if (res.status < 500) return res;
          res.body?.cancel()?.catch(() => {});
        } catch {
          // Fall through to in-memory isolate fallback rather than returning 500.
        }
      }

      const now = Date.now();
      if (!fallbackStore.announce(clientIp, nodeId, now)) {
        return jsonResponse({ error: "rate limited" }, 429, "memory");
      }
      let backend = "memory";
      if (env?.PEERS_KV) {
        try {
          await env.PEERS_KV.put(`peer:${nodeId}`, "1", { expirationTtl: TTL_SECONDS });
          backend = "kv";
        } catch {
          // KV free-tier quota exceeded or transient error; already recorded in fallbackStore.
        }
      }
      return jsonResponse({ ok: true }, 200, backend);
    }

    if (request.method === "GET" && url.pathname === "/peers") {
      if (env?.PEERS_DO) {
        try {
          const stub = env.PEERS_DO.get(env.PEERS_DO.idFromName("global"));
          const res = await stub.fetch("https://peers.internal/peers");
          if (res.status < 500) return res;
          res.body?.cancel()?.catch(() => {});
        } catch {
          // Fall through to in-memory isolate fallback rather than returning 500.
        }
      }

      if (env?.PEERS_KV) {
        try {
          const nibble = HEX_CHARS[Math.floor(Math.random() * HEX_CHARS.length)];
          let list = await env.PEERS_KV.list({ prefix: `peer:${nibble}`, limit: KV_SAMPLE_POOL });
          let pool = list.keys.map((k) => k.name.slice(5)).filter((id) => NODE_ID_RE.test(id));
          if (pool.length < MAX_RETURNED_PEERS) {
            list = await env.PEERS_KV.list({ prefix: "peer:", limit: KV_SAMPLE_POOL });
            const fallback = list.keys.map((k) => k.name.slice(5)).filter((id) => NODE_ID_RE.test(id));
            pool = Array.from(new Set([...pool, ...fallback]));
          }
          if (pool.length < MAX_RETURNED_PEERS) {
            pool = Array.from(new Set([...pool, ...fallbackStore.listPeers(Date.now())]));
          }
          const peers = sampleRandom(pool, MAX_RETURNED_PEERS);
          return jsonResponse({ peers }, 200, "kv");
        } catch {
          // KV free-tier quota exceeded or transient error; fall back to isolate memory.
        }
      }

      const peers = fallbackStore.listPeers(Date.now());
      return jsonResponse({ peers }, 200, "memory");
    }

    return jsonResponse({ error: "not found" }, 404);
  },
};
