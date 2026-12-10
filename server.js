'use strict';
/**
 * Branch Ops Tracker - sync server (Render + PostgreSQL)
 *
 * Implements the API that index.html talks to:
 *   GET    /api/ping            public; { app, configured }
 *   GET    /api/auth            key check
 *   GET    /api/state?since=N   changed keys since revision N
 *   POST   /api/state           push changes (optimistic concurrency)
 *   GET    /api/files           list uploaded files
 *   PUT    /api/files/:id       upload a file
 *   GET    /api/files/:id       download a file
 *   DELETE /api/files/:id       delete a file
 * plus keep-alive endpoints for an external pinger:
 *   GET /health   (also /healthz)   JSON, does NOT touch the database
 *   GET /ping                       plain "pong"
 *
 * Environment variables: see .env.example
 */
const path = require('path');
const fs = require('fs');
const crypto = require('crypto');
const express = require('express');
const db = require('./db');

const PORT = Number(process.env.PORT) || 10000; // Render sets PORT (default 10000)
const ACCESS_KEY = String(process.env.ACCESS_KEY || '').trim();
const MAX_FILE_MB = Number(process.env.MAX_FILE_MB) || 60;
const SERVE_APP = String(process.env.SERVE_APP || 'true').toLowerCase() !== 'false';
const TRUST_PROXY_HOPS = process.env.TRUST_PROXY_HOPS === undefined ? 1 : Number(process.env.TRUST_PROXY_HOPS);
const INDEX_PATH = path.join(__dirname, 'index.html');

if (!process.env.DATABASE_URL) {
  console.error(
    '\nFATAL: DATABASE_URL is not set.\n' +
      'Render\'s free disk is wiped on every restart, so this server stores everything in PostgreSQL.\n' +
      'Create a free Neon database and put its connection string in the DATABASE_URL environment variable.\n'
  );
  process.exit(1);
}

const app = express();
app.disable('x-powered-by');
app.set('trust proxy', TRUST_PROXY_HOPS);

/* ------------------------------------------------------------------ CORS */
// The app runs from file://, 127.0.0.1 or another origin, so cross-origin calls must be allowed.
// Requests are authenticated by the X-Access-Key header (no cookies), so "*" is safe here.
app.use((req, res, next) => {
  res.set({
    'Access-Control-Allow-Origin': '*',
    'Access-Control-Allow-Methods': 'GET, POST, PUT, DELETE, OPTIONS',
    'Access-Control-Allow-Headers':
      req.get('access-control-request-headers') ||
      'X-Access-Key, X-File-Type, Content-Type, X-BranchOps, X-BranchOps-Token',
    'Access-Control-Max-Age': '86400',
    'X-Content-Type-Options': 'nosniff',
  });
  if (req.method === 'OPTIONS') return res.sendStatus(204);
  next();
});

/* ------------------------------------------------- keep-alive / health */
// Point UptimeRobot / cron-job.org at /health. It never queries the database, so pinging it
// does not wake a sleeping Neon compute (that would burn Neon's free compute hours).
app.get(['/health', '/healthz'], async (req, res) => {
  res.set('Cache-Control', 'no-store');
  const body = {
    status: 'ok',
    uptimeSeconds: Math.round(process.uptime()),
    dbReady: db.isReady(),
    time: new Date().toISOString(),
  };
  if (req.query.db === '1') {
    // Deep check (use occasionally, not from the 14-minute pinger).
    try {
      await db.ping();
      body.db = 'ok';
    } catch (e) {
      body.status = 'degraded';
      body.db = 'error';
      return res.status(503).json(body);
    }
  }
  res.json(body);
});

app.get('/ping', (req, res) => {
  res.set('Cache-Control', 'no-store').type('text/plain').send('pong');
});

/* ---------------------------------------------------------- authentication */
const sha = (s) => crypto.createHash('sha256').update(String(s)).digest();
const keyOk = (given) => ACCESS_KEY !== '' && crypto.timingSafeEqual(sha(given), sha(ACCESS_KEY));

// Brute-force guard: an IP that tries 10 DIFFERENT wrong keys within 10 minutes is locked out
// for 10 minutes. Repeating the same wrong key (a device with an old key retrying every few
// seconds) counts once, so one stale device cannot lock everybody out.
const WINDOW_MS = 10 * 60 * 1000;
const MAX_DISTINCT_WRONG = 10;
const fails = new Map(); // ip -> { first, keys:Set, lockedUntil }

function isLocked(ip) {
  const f = fails.get(ip);
  return !!f && f.lockedUntil > Date.now();
}
function recordFail(ip, key) {
  const now = Date.now();
  let f = fails.get(ip);
  if (!f || (f.lockedUntil <= now && now - f.first > WINDOW_MS)) {
    f = { first: now, keys: new Set(), lockedUntil: 0 };
    fails.set(ip, f);
  }
  f.keys.add(sha(key).toString('hex'));
  if (f.keys.size >= MAX_DISTINCT_WRONG) {
    f.lockedUntil = now + WINDOW_MS;
    console.warn(`[auth] ${ip} locked out for 10 minutes after ${f.keys.size} different wrong keys`);
  }
}
setInterval(() => {
  const now = Date.now();
  for (const [ip, f] of fails) if (f.lockedUntil <= now && now - f.first > WINDOW_MS) fails.delete(ip);
}, 5 * 60 * 1000).unref();

function auth(req, res, next) {
  if (!ACCESS_KEY) return res.status(503).json({ error: 'ACCESS_KEY is not set on the server' });
  if (isLocked(req.ip)) return res.status(429).json({ error: 'Too many wrong keys. Wait 10 minutes.' });
  const key = req.get('x-access-key') || '';
  if (keyOk(key)) return next();
  recordFail(req.ip, key);
  if (isLocked(req.ip)) return res.status(429).json({ error: 'Too many wrong keys. Wait 10 minutes.' });
  res.status(401).json({ error: 'The access key was refused' });
}

const dbReady = (req, res, next) =>
  db.isReady() ? next() : res.status(503).set('Retry-After', '5').json({ error: 'Database is starting, retry shortly' });

/* ---------------------------------------------------------------- API */
const api = express.Router();
api.use((req, res, next) => {
  res.set('Cache-Control', 'no-store');
  next();
});

api.get('/ping', (req, res) => {
  res.json({ ok: true, app: 'branch-ops-sync', configured: ACCESS_KEY !== '', time: Date.now() });
});

api.get('/auth', auth, (req, res) => res.json({ ok: true }));

api.get('/state', auth, dbReady, async (req, res, next) => {
  try {
    const since = Math.max(0, parseInt(req.query.since, 10) || 0);
    const { rev, rows } = await db.getState(since);
    // Values are stored as the exact JSON text the app sent, so they are embedded as-is.
    const keys = rows.map((r) => `${JSON.stringify(r.k)}:{"v":${r.v},"rev":${r.rev}}`).join(',');
    res.type('application/json').send(`{"rev":${rev},"keys":{${keys}}}`);
  } catch (e) {
    next(e);
  }
});

api.post('/state', auth, dbReady, express.json({ limit: '50mb' }), async (req, res, next) => {
  try {
    const changes = req.body && req.body.changes;
    if (!changes || typeof changes !== 'object' || Array.isArray(changes)) {
      return res.status(400).json({ error: 'Expected { changes: { key: { v, base } } }' });
    }
    const list = [];
    for (const [k, c] of Object.entries(changes)) {
      if (!k || k.length > 200 || !c || typeof c !== 'object' || !('v' in c)) {
        return res.status(400).json({ error: `Bad change for key "${String(k).slice(0, 50)}"` });
      }
      list.push({ k, v: JSON.stringify(c.v === undefined ? null : c.v), base: Number(c.base) || 0 });
    }
    const { accepted, conflicts } = await db.applyChanges(list);
    const conf = conflicts.map((x) => `${JSON.stringify(x.k)}:{"v":${x.v},"rev":${x.rev}}`).join(',');
    res.type('application/json').send(`{"accepted":${JSON.stringify(accepted)},"conflicts":{${conf}}}`);
  } catch (e) {
    next(e);
  }
});

api.get('/files', auth, dbReady, async (req, res, next) => {
  try {
    res.json({ files: await db.listFiles() });
  } catch (e) {
    next(e);
  }
});

const validId = (id) => typeof id === 'string' && id.length > 0 && id.length <= 200;
const safeType = (t) =>
  typeof t === 'string' && /^[\w.+-]+\/[\w.+-]+(\s*;\s*[\w.+-]+=["\w.+-]+)*$/.test(t) && t.length <= 200
    ? t
    : '';

api.put(
  '/files/:id',
  auth,
  dbReady,
  express.raw({ type: () => true, limit: `${MAX_FILE_MB}mb` }),
  async (req, res, next) => {
    try {
      const id = req.params.id;
      if (!validId(id)) return res.status(400).json({ error: 'Bad file id' });
      const buf = Buffer.isBuffer(req.body) ? req.body : Buffer.alloc(0);
      const t = await db.putFile(id, safeType(req.get('x-file-type')), buf);
      res.json({ ok: true, t });
    } catch (e) {
      next(e);
    }
  }
);

api.get('/files/:id', auth, dbReady, async (req, res, next) => {
  try {
    if (!validId(req.params.id)) return res.status(400).json({ error: 'Bad file id' });
    const f = await db.getFile(req.params.id);
    if (!f) return res.status(404).json({ error: 'File not found' });
    res.set({
      'Content-Type': f.type || 'application/octet-stream',
      'Content-Length': String(f.data.length),
      'Content-Disposition': 'attachment',
      'Content-Security-Policy': "default-src 'none'; sandbox",
    });
    res.end(f.data);
  } catch (e) {
    next(e);
  }
});

api.delete('/files/:id', auth, dbReady, async (req, res, next) => {
  try {
    if (!validId(req.params.id)) return res.status(400).json({ error: 'Bad file id' });
    await db.deleteFile(req.params.id);
    res.json({ ok: true });
  } catch (e) {
    next(e);
  }
});

// Handy for watching the 1 GB free-database limit.
api.get('/stats', auth, dbReady, async (req, res, next) => {
  try {
    res.json(await db.stats());
  } catch (e) {
    next(e);
  }
});

api.use((req, res) => res.status(404).json({ error: 'Not found' }));
app.use('/api', api);

/* ------------------------------------------------ the web app itself */
// Serves index.html so phones / browsers can open the app straight from this server
// (the app then connects to the same origin). Disable with SERVE_APP=false.
if (SERVE_APP && fs.existsSync(INDEX_PATH)) {
  const sendApp = (req, res) => {
    res.set('Cache-Control', 'no-cache');
    res.sendFile(INDEX_PATH);
  };
  app.get(['/', '/index.html'], sendApp);
} else {
  app.get('/', (req, res) => res.json({ app: 'branch-ops-sync', status: 'ok', health: '/health' }));
}

app.use((req, res) => res.status(404).json({ error: 'Not found' }));

// eslint-disable-next-line no-unused-vars
app.use((err, req, res, next) => {
  if (err && err.type === 'entity.too.large') {
    return res.status(413).json({ error: `Upload too large (limit ${MAX_FILE_MB} MB for files, 50 MB for data)` });
  }
  if (err && (err.type === 'entity.parse.failed' || err instanceof SyntaxError)) {
    return res.status(400).json({ error: 'Invalid JSON' });
  }
  console.error(`[error] ${req.method} ${req.originalUrl}:`, err && err.stack ? err.stack : err);
  if (res.headersSent) return;
  res.status(500).json({ error: 'Server error' });
});

/* -------------------------------------------------------------- start */
const server = app.listen(PORT, '0.0.0.0', () => {
  console.log(`[server] listening on port ${PORT} (access key ${ACCESS_KEY ? 'set' : 'NOT SET'})`);
});
// Render's proxy keeps connections open; stay open longer than it does to avoid sporadic 502s.
server.keepAliveTimeout = 65 * 1000;
server.headersTimeout = 66 * 1000;

// The port is open (so /health answers immediately) while the database finishes connecting.
db.init().catch((e) => {
  console.error('[db] FATAL: could not initialise the database:', e.message);
  console.error('     Check DATABASE_URL (Neon connection string) and that the database is reachable.');
  process.exit(1);
});

process.on('unhandledRejection', (e) => console.error('[unhandledRejection]', e));

let stopping = false;
async function shutdown(sig) {
  if (stopping) return;
  stopping = true;
  console.log(`[server] ${sig} received, shutting down`);
  const force = setTimeout(() => process.exit(0), 10000);
  force.unref();
  server.close(async () => {
    await db.close();
    process.exit(0);
  });
}
process.on('SIGTERM', () => shutdown('SIGTERM'));
process.on('SIGINT', () => shutdown('SIGINT'));
