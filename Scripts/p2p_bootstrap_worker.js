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
 *      peer table in RAM (0 KV ops, 0 storage writes; 100k req/day on Workers Free tier).
 *   2. `PEERS_KV` (legacy): wrapped in try/catch so KV daily quota errors fall back to
 *      per-isolate memory instead of returning HTTP 500 (Cloudflare 1101).
 *   3. Per-isolate memory map fallback for local dev or dashboard-only deploys.
 *
 * Deploy with: `npx wrangler deploy -c Scripts/p2p_bootstrap_wrangler.toml`
 */

const NODE_ID_RE = /^[0-9a-f]{64}$/;
const HEX_CHARS = "0123456789abcdef";
const TTL_SECONDS = 600;
const TTL_MS = TTL_SECONDS * 1000;
const MAX_RETURNED_PEERS = 32;
const KV_SAMPLE_POOL = 256;
const MAX_MEM_PEERS = 2048;
const MAX_ANNOUNCE_BODY_BYTES = 4096;
const RATE_LIMIT_MAX_ANNOUNCES = 10;
const MAX_RATE_IPS = 4096;

const JSON_HEADERS = {
  "content-type": "application/json; charset=utf-8",
  "cache-control": "no-store",
};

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

  return { announce, listPeers, checkRateLimit };
}

function sampleRandom(arr, count) {
  for (let i = arr.length - 1; i > 0; i--) {
    const j = Math.floor(Math.random() * (i + 1));
    [arr[i], arr[j]] = [arr[j], arr[i]];
  }
  return arr.slice(0, count);
}

const fallbackStore = createPeerStore();

export class PeerRegistry {
  constructor() {
    this.store = createPeerStore();
  }

  async fetch(request) {
    const url = new URL(request.url);
    const now = Date.now();

    if (request.method === "POST" && url.pathname === "/announce") {
      let body;
      try {
        body = await request.json();
      } catch {
        return new Response(JSON.stringify({ error: "invalid json" }), { status: 400, headers: JSON_HEADERS });
      }
      const nodeId = typeof body?.node_id === "string" ? body.node_id.trim().toLowerCase() : "";
      if (!NODE_ID_RE.test(nodeId)) {
        return new Response(JSON.stringify({ error: "invalid node_id" }), { status: 400, headers: JSON_HEADERS });
      }
      const clientIp = typeof body?.client_ip === "string" && body.client_ip ? body.client_ip : "unknown";
      if (!this.store.announce(clientIp, nodeId, now)) {
        return new Response(JSON.stringify({ error: "rate limited" }), { status: 429, headers: JSON_HEADERS });
      }
      return new Response(JSON.stringify({ ok: true }), { status: 200, headers: JSON_HEADERS });
    }

    if (request.method === "GET" && url.pathname === "/peers") {
      const peers = this.store.listPeers(now);
      return new Response(JSON.stringify({ peers }), { status: 200, headers: JSON_HEADERS });
    }

    return new Response(JSON.stringify({ error: "not found" }), { status: 404, headers: JSON_HEADERS });
  }
}

export default {
  async fetch(request, env) {
    const url = new URL(request.url);

    if (request.method === "POST" && url.pathname === "/announce") {
      const contentLength = Number(request.headers.get("content-length"));
      if (Number.isFinite(contentLength) && contentLength > MAX_ANNOUNCE_BODY_BYTES) {
        return new Response(JSON.stringify({ error: "payload too large" }), { status: 413, headers: JSON_HEADERS });
      }
      let raw;
      try {
        raw = await request.text();
      } catch {
        return new Response(JSON.stringify({ error: "invalid json" }), { status: 400, headers: JSON_HEADERS });
      }
      if (raw.length > MAX_ANNOUNCE_BODY_BYTES) {
        return new Response(JSON.stringify({ error: "payload too large" }), { status: 413, headers: JSON_HEADERS });
      }
      let body;
      try {
        body = JSON.parse(raw);
      } catch {
        return new Response(JSON.stringify({ error: "invalid json" }), { status: 400, headers: JSON_HEADERS });
      }
      const nodeId = typeof body?.node_id === "string" ? body.node_id.trim().toLowerCase() : "";
      if (!NODE_ID_RE.test(nodeId)) {
        return new Response(JSON.stringify({ error: "invalid node_id" }), { status: 400, headers: JSON_HEADERS });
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
        } catch {
          // Fall through to in-memory isolate fallback rather than returning 500.
        }
      }

      const now = Date.now();
      if (!fallbackStore.announce(clientIp, nodeId, now)) {
        return new Response(JSON.stringify({ error: "rate limited" }), { status: 429, headers: JSON_HEADERS });
      }
      if (env?.PEERS_KV) {
        try {
          await env.PEERS_KV.put(`peer:${nodeId}`, "1", { expirationTtl: TTL_SECONDS });
        } catch {
          // KV free-tier quota exceeded or transient error; already recorded in fallbackStore.
        }
      }
      return new Response(JSON.stringify({ ok: true }), { status: 200, headers: JSON_HEADERS });
    }

    if (request.method === "GET" && url.pathname === "/peers") {
      if (env?.PEERS_DO) {
        try {
          const stub = env.PEERS_DO.get(env.PEERS_DO.idFromName("global"));
          const res = await stub.fetch("https://peers.internal/peers");
          if (res.status < 500) return res;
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
          return new Response(JSON.stringify({ peers }), { status: 200, headers: JSON_HEADERS });
        } catch {
          // KV free-tier quota exceeded or transient error; fall back to isolate memory.
        }
      }

      const peers = fallbackStore.listPeers(Date.now());
      return new Response(JSON.stringify({ peers }), { status: 200, headers: JSON_HEADERS });
    }

    return new Response(JSON.stringify({ error: "not found" }), { status: 404, headers: JSON_HEADERS });
  },
};
