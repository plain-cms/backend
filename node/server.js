// plain-backend (Node) — a minimal backend for the plain CMS.
// Vanilla node:http + better-sqlite3, no framework. Implements the sales-analytics
// contract: POST /events (view/click beacons) and GET /reports (aggregated counts).
// Schema changes are plain SQL files in migrations/, run once each on startup.
import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import crypto from 'node:crypto';
import Database from 'better-sqlite3';

const DB_PATH = process.env.DATABASE_PATH || 'plain-backend.db';
const ADMIN_TOKEN = process.env.ADMIN_TOKEN || ''; // static shared-secret Bearer (fallback)
const ADMIN_REPO = process.env.ADMIN_REPO || '';   // "owner/name": GitHub mode — caller needs push access
const PORT = Number(process.env.PORT) || 5610;
// Optional comma-separated hosts (e.g. "example.com"): when set, POST /feedback must carry a
// matching Origin (subdomains included). Empty = any origin.
const FEEDBACK_ORIGINS = (process.env.FEEDBACK_ORIGINS || '').split(',').map((h) => h.trim().toLowerCase()).filter(Boolean);

const db = new Database(DB_PATH);
db.pragma('journal_mode = WAL');
migrate(db);

const server = http.createServer(async (req, res) => {
  // Beacons are cross-origin and carry no cookies/credentials — allow any origin.
  res.setHeader('Access-Control-Allow-Origin', '*');
  res.setHeader('Access-Control-Allow-Methods', 'GET, POST, OPTIONS');
  res.setHeader('Access-Control-Allow-Headers', 'Content-Type, Authorization');
  if (req.method === 'OPTIONS') return end(res, 204);

  const url = new URL(req.url, 'http://localhost');
  const route = `${req.method} ${url.pathname}`;

  if (route === 'GET /health') return json(res, 200, { status: 'ok' });

  // POST /events — one view/click beacon. Public. Parses the raw body as JSON, so
  // application/json and text/plain (navigator.sendBeacon) both work.
  if (route === 'POST /events') {
    let e;
    try { e = JSON.parse(await readBody(req)); } catch { return end(res, 400); }
    const type = (e?.type || '').trim();
    if (type !== 'view' && type !== 'click') return end(res, 400);
    if (!e.page || typeof e.page !== 'string') return end(res, 400);
    db.prepare('INSERT INTO events (type, page, cta, referrer, created_at) VALUES (?, ?, ?, ?, ?)').run(
      type,
      trunc(e.page, 512),
      type === 'click' ? trunc(e.cta, 128) : null,
      type === 'view' ? trunc(e.ref, 512) : null,
      new Date().toISOString());
    return end(res, 204);
  }

  // GET /reports — aggregated counts per page + per CTA over ?days (default 30).
  // Admin-gated (GitHub push access or static token; see authorized()).
  if (route === 'GET /reports') {
    if (!(await authorized(req))) return end(res, 401);
    const days = Math.min(365, Math.max(1, Number(url.searchParams.get('days')) || 30));
    const cutoff = new Date(Date.now() - days * 86400000).toISOString();
    const rows = db.prepare(
      "SELECT page, SUM(type = 'view') AS views, SUM(type = 'click') AS clicks FROM events WHERE created_at >= ? GROUP BY page").all(cutoff);
    const ctaRows = db.prepare(
      "SELECT page, cta, COUNT(*) AS clicks FROM events WHERE type = 'click' AND cta IS NOT NULL AND created_at >= ? GROUP BY page, cta").all(cutoff);
    const byPage = new Map(rows.map((r) => [r.page, { page: r.page, views: r.views || 0, clicks: r.clicks || 0, ctas: [] }]));
    for (const c of ctaRows) byPage.get(c.page)?.ctas.push({ cta: c.cta, clicks: c.clicks });
    const pages = [...byPage.values()].sort((a, b) => b.views - a.views);
    for (const p of pages) p.ctas.sort((a, b) => b.clicks - a.clicks);
    return json(res, 200, { range: `${days}d`, pages });
  }

  // POST /contact — a contact-form submission (name/email/message as form data,
  // urlencoded or multipart). JSON for the inline fetch path, a page for no-JS.
  if (route === 'POST /contact') {
    const f = parseForm(req.headers['content-type'] || '', await readBody(req));
    const email = (f.email || '').trim();
    const message = (f.message || '').trim();
    if (!email || !message) return end(res, 400);
    db.prepare('INSERT INTO contacts (name, email, message, created_at) VALUES (?, ?, ?, ?)').run(
      trunc(f.name, 200), trunc(email, 320), trunc(message, 5000), new Date().toISOString());
    if ((req.headers.accept || '').includes('application/json')) return json(res, 200, { ok: true });
    res.statusCode = 200;
    res.setHeader('Content-Type', 'text/html');
    return res.end(THANKS_HTML);
  }

  // POST /feedback — one message from the widget (JSON: message, email?, page?). Public.
  if (route === 'POST /feedback') {
    let f;
    try { f = JSON.parse(await readBody(req)); } catch { return end(res, 400); }
    const message = (f?.message || '').trim();
    if (!message) return end(res, 400);
    const spam = feedbackSpamReason(f, message, req);
    if (spam) {
      // Answer exactly like a success so a bot can't tell it was filtered.
      console.warn(`feedback dropped (${spam}) from ${clientIp(req)}`);
      return end(res, 204);
    }
    db.prepare('INSERT INTO feedback (message, email, page, created_at) VALUES (?, ?, ?, ?)').run(
      trunc(message, 5000), trunc(f.email, 320), trunc(f.page, 512), new Date().toISOString());
    return end(res, 204);
  }

  // GET /feedback — recent messages for the owner. Admin-gated (see authorized()).
  if (route === 'GET /feedback') {
    if (!(await authorized(req))) return end(res, 401);
    const limit = Math.min(500, Math.max(1, Number(url.searchParams.get('limit')) || 100));
    const items = db.prepare('SELECT message, email, page, created_at AS createdAt FROM feedback ORDER BY id DESC LIMIT ?').all(limit);
    return json(res, 200, { items });
  }

  end(res, 404);
});

server.listen(PORT, () => console.log(`plain-backend (node) listening on :${PORT}, db ${DB_PATH}`));

// --- helpers ---------------------------------------------------------------

/** Run each migrations/*.sql once, tracked in schema_versions (like DbUp). */
function migrate(database) {
  database.exec('CREATE TABLE IF NOT EXISTS schema_versions (name TEXT PRIMARY KEY, applied_at TEXT NOT NULL)');
  const dir = path.join(path.dirname(fileURLToPath(import.meta.url)), 'migrations');
  const done = new Set(database.prepare('SELECT name FROM schema_versions').all().map((r) => r.name));
  for (const file of fs.readdirSync(dir).filter((f) => f.endsWith('.sql')).sort()) {
    if (done.has(file)) continue;
    database.exec(fs.readFileSync(path.join(dir, file), 'utf8'));
    database.prepare('INSERT INTO schema_versions (name, applied_at) VALUES (?, ?)').run(file, new Date().toISOString());
    console.log(`migrated: ${file}`);
  }
}

const readBody = (req) => new Promise((resolve) => { let b = ''; req.on('data', (c) => (b += c)); req.on('end', () => resolve(b)); });
const end = (res, code) => { res.statusCode = code; res.end(); };
const json = (res, code, obj) => { res.statusCode = code; res.setHeader('Content-Type', 'application/json'); res.end(JSON.stringify(obj)); };
const trunc = (s, max) => (typeof s === 'string' ? (s.length <= max ? s : s.slice(0, max)) : null);

// --- feedback spam guard ----------------------------------------------------
// The widget sends a hidden honeypot (`website`, always empty for people) and `elapsedMs`
// (time since the panel opened). Scripts that POST straight to the API send neither.
const FEEDBACK_MIN_MS = 3000;
const feedbackHits = new Map(); // ip -> timestamps (ms) of accepted messages, last 24h

function feedbackSpamReason(f, message, req) {
  if (f.website) return 'honeypot';
  if (typeof f.elapsedMs !== 'number' || f.elapsedMs < FEEDBACK_MIN_MS) return 'too fast or not from the widget';
  if (FEEDBACK_ORIGINS.length && !originAllowed(req.headers.origin)) return `origin ${req.headers.origin || 'missing'}`;
  if ((message.match(/(https?:\/\/|www\.)\S+/gi) || []).length >= 2) return 'links';
  const dayAgo = new Date(Date.now() - 86400000).toISOString();
  if (db.prepare('SELECT 1 FROM feedback WHERE message = ? AND created_at >= ? LIMIT 1').get(trunc(message, 5000), dayAgo)) return 'duplicate';
  const ip = clientIp(req);
  const now = Date.now();
  const hits = (feedbackHits.get(ip) || []).filter((t) => now - t < 86400000);
  if (hits.filter((t) => now - t < 600000).length >= 3 || hits.length >= 20) return 'rate limit';
  hits.push(now);
  feedbackHits.set(ip, hits);
  if (feedbackHits.size > 10000) feedbackHits.delete(feedbackHits.keys().next().value);
  return null;
}

function originAllowed(origin) {
  let host;
  try { host = new URL(origin).hostname.toLowerCase(); } catch { return false; }
  return FEEDBACK_ORIGINS.some((h) => host === h || host.endsWith(`.${h}`));
}

const clientIp = (req) => String(req.headers['x-forwarded-for'] || '').split(',')[0].trim() || req.socket.remoteAddress || 'unknown';

// --- admin auth (GET /reports + GET /feedback) ------------------------------
// ADMIN_REPO set → GitHub mode: the caller's Bearer must be a GitHub token whose user has
// push access to that repo (verified live against GitHub, cached ~60s). else ADMIN_TOKEN →
// static shared-secret. else → open (submissions/beacons are public anyway).
const authCache = new Map(); // sha256(token) -> { ok, exp }

async function authorized(req) {
  if (ADMIN_REPO) {
    const header = req.headers.authorization || '';
    if (!header.startsWith('Bearer ')) return false;
    const token = header.slice(7).trim();
    if (!token) return false;
    const key = crypto.createHash('sha256').update(token).digest('hex');
    const hit = authCache.get(key);
    if (hit && hit.exp > Date.now()) return hit.ok;
    const ok = await githubHasPush(token);
    authCache.set(key, { ok, exp: Date.now() + 60000 });
    return ok;
  }
  if (ADMIN_TOKEN) return req.headers.authorization === `Bearer ${ADMIN_TOKEN}`;
  return true;
}

// True if the token has push access to ADMIN_REPO, or (App-token-safe fallback) is the repo
// owner's. Fails closed on any network/parse error.
async function githubHasPush(token) {
  const repo = await githubGet(`https://api.github.com/repos/${ADMIN_REPO}`, token);
  if (repo?.permissions?.push === true) return true;
  const user = await githubGet('https://api.github.com/user', token);
  return !!user && String(user.login || '').toLowerCase() === ADMIN_REPO.split('/')[0].toLowerCase();
}

async function githubGet(url, token) {
  try {
    const res = await fetch(url, { headers: {
      Authorization: `Bearer ${token}`,
      'User-Agent': 'plain-backend/2.0',
      Accept: 'application/vnd.github+json',
      'X-GitHub-Api-Version': '2022-11-28',
    } });
    return res.ok ? await res.json() : null;
  } catch { return null; }
}

const THANKS_HTML = '<!doctype html><meta charset="utf-8"><title>Thanks</title><p>Thanks — your message was received.</p>';

/** Parse a request body into fields — JSON, urlencoded, or (simple text) multipart. */
function parseForm(contentType, body) {
  if (contentType.includes('application/json')) { try { return JSON.parse(body); } catch { return {}; } }
  if (contentType.includes('application/x-www-form-urlencoded')) return Object.fromEntries(new URLSearchParams(body));
  const boundary = contentType.match(/boundary=(.+)$/)?.[1];
  if (!boundary) return {};
  const fields = {};
  for (const part of body.split(`--${boundary}`)) {
    const name = part.match(/name="([^"]+)"/)?.[1];
    const value = part.match(/\r\n\r\n([\s\S]*?)\r\n$/)?.[1];
    if (name && value !== undefined) fields[name] = value;
  }
  return fields;
}
