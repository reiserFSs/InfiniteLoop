/**
 * AscNet.P2P Stateless Rendezvous / Bootstrap Cloudflare Worker.
 *
 * Stores ONLY ephemeral active iroh EndpointIds (64-hex-char Ed25519 public keys)
 * with a 10-minute TTL so newly launched Online nodes can seed World Chat / Leaderboards /
 * Guild Dorm gossip meshes without manual peer copying.
 *
 * Zero game state, zero user accounts, zero message relay.
 *
 * Optional KV binding: `PEERS_KV` (falls back to per-isolate memory map for local dev).
 */

const NODE_ID_RE = /^[0-9a-f]{64}$/;
const HEX_CHARS = "0123456789abcdef";
const TTL_SECONDS = 600;
const MAX_RETURNED_PEERS = 32;
const KV_SAMPLE_POOL = 256;
const MAX_MEM_PEERS = 2048;
const RATE_LIMIT_MAX_ANNOUNCES = 10;
const RATE_LIMIT_WINDOW_MS = TTL_SECONDS * 1000;
const MAX_RATE_IPS = 4096;
const memPeers = new Map();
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
    entry = { resetAt: now + RATE_LIMIT_WINDOW_MS, ids: new Set() };
    ipAnnounces.set(ip, entry);
  }
  if (entry.ids.has(nodeId)) return true;
  if (entry.ids.size >= RATE_LIMIT_MAX_ANNOUNCES) return false;
  entry.ids.add(nodeId);
  return true;
}

function sampleRandom(arr, count) {
  for (let i = arr.length - 1; i > 0; i--) {
    const j = Math.floor(Math.random() * (i + 1));
    [arr[i], arr[j]] = [arr[j], arr[i]];
  }
  return arr.slice(0, count);
}

export default {
  async fetch(request, env) {
    const url = new URL(request.url);
    const headers = {
      "content-type": "application/json; charset=utf-8",
      "cache-control": "no-store",
    };

    if (request.method === "POST" && url.pathname === "/announce") {
      let body;
      try {
        body = await request.json();
      } catch {
        return new Response(JSON.stringify({ error: "invalid json" }), { status: 400, headers });
      }
      const nodeId = typeof body?.node_id === "string" ? body.node_id.trim().toLowerCase() : "";
      if (!NODE_ID_RE.test(nodeId)) {
        return new Response(JSON.stringify({ error: "invalid node_id" }), { status: 400, headers });
      }
      const now = Date.now();
      const clientIp = request.headers.get("cf-connecting-ip") || "unknown";
      if (!checkRateLimit(clientIp, nodeId, now)) {
        return new Response(JSON.stringify({ error: "rate limited" }), { status: 429, headers });
      }

      if (env?.PEERS_KV) {
        await env.PEERS_KV.put(`peer:${nodeId}`, "1", { expirationTtl: TTL_SECONDS });
      } else {
        if (memPeers.size >= MAX_MEM_PEERS && !memPeers.has(nodeId)) {
          for (const [k, exp] of memPeers.entries()) {
            if (exp <= now || memPeers.size >= MAX_MEM_PEERS) {
              memPeers.delete(k);
              if (memPeers.size < MAX_MEM_PEERS) break;
            }
          }
        }
        memPeers.set(nodeId, now + TTL_SECONDS * 1000);
      }
      return new Response(JSON.stringify({ ok: true }), { status: 200, headers });
    }

    if (request.method === "GET" && url.pathname === "/peers") {
      let pool = [];
      if (env?.PEERS_KV) {
        const nibble = HEX_CHARS[Math.floor(Math.random() * HEX_CHARS.length)];
        let list = await env.PEERS_KV.list({ prefix: `peer:${nibble}`, limit: KV_SAMPLE_POOL });
        pool = list.keys.map((k) => k.name.slice(5)).filter((id) => NODE_ID_RE.test(id));
        if (pool.length < MAX_RETURNED_PEERS) {
          list = await env.PEERS_KV.list({ prefix: "peer:", limit: KV_SAMPLE_POOL });
          const fallback = list.keys.map((k) => k.name.slice(5)).filter((id) => NODE_ID_RE.test(id));
          pool = Array.from(new Set([...pool, ...fallback]));
        }
      } else {
        const now = Date.now();
        for (const [id, exp] of memPeers.entries()) {
          if (exp <= now) {
            memPeers.delete(id);
          } else {
            pool.push(id);
          }
        }
      }
      const peers = sampleRandom(pool, MAX_RETURNED_PEERS);
      return new Response(JSON.stringify({ peers }), { status: 200, headers });
    }

    return new Response(JSON.stringify({ error: "not found" }), { status: 404, headers });
  },
};
