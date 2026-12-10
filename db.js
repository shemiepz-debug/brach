'use strict';
/**
 * Storage layer: PostgreSQL only (Neon, Supabase, Render Postgres, ...).
 *
 * Nothing is ever written to the local disk. Render's free web services have an
 * ephemeral filesystem that is wiped on every restart, redeploy and spin-down, so
 * both the synced app data (kv) and the uploaded staff documents (files) live in
 * the database.
 *
 * Values in `kv.v` are stored as TEXT (the exact JSON the app sent), not JSONB.
 * JSONB re-orders object keys, and the app compares values by their JSON text, so
 * re-ordered keys would make every device think the record had been edited.
 */
const { Pool } = require('pg');

let pool = null;
let ready = false;

const SCHEMA = `
CREATE TABLE IF NOT EXISTS kv (
  k    TEXT PRIMARY KEY,
  v    TEXT NOT NULL,
  rev  BIGINT NOT NULL
);
CREATE INDEX IF NOT EXISTS kv_rev_idx ON kv (rev);

CREATE TABLE IF NOT EXISTS meta (
  name TEXT PRIMARY KEY,
  val  BIGINT NOT NULL
);
INSERT INTO meta (name, val) VALUES ('rev', 0) ON CONFLICT (name) DO NOTHING;

CREATE TABLE IF NOT EXISTS files (
  id    TEXT PRIMARY KEY,
  type  TEXT NOT NULL DEFAULT '',
  size  INTEGER NOT NULL,
  t     BIGINT NOT NULL,
  data  BYTEA NOT NULL
);

CREATE TABLE IF NOT EXISTS state_backups (
  day   DATE PRIMARY KEY,
  rev   BIGINT NOT NULL,
  data  TEXT NOT NULL
);
`;

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

function poolConfig(raw) {
  let u;
  try {
    u = new URL(raw);
  } catch {
    throw new Error('DATABASE_URL is not a valid connection string (expected postgresql://user:password@host/dbname)');
  }
  const local = ['localhost', '127.0.0.1', '::1', '[::1]'].includes(u.hostname);
  // sslmode / channel_binding are libpq options; node-postgres warns about them.
  // SSL is configured explicitly below instead.
  ['sslmode', 'channel_binding', 'uselibpqcompat'].forEach((p) => u.searchParams.delete(p));
  const useSsl = process.env.DATABASE_SSL ? process.env.DATABASE_SSL !== 'false' : !local;
  return {
    connectionString: u.toString(),
    ssl: useSsl ? { rejectUnauthorized: true } : false,
    max: 5,
    idleTimeoutMillis: 30000,
    connectionTimeoutMillis: 20000, // allows for a Neon compute waking from scale-to-zero
    keepAlive: true,
  };
}

const TRANSIENT_CODES = new Set([
  'ECONNRESET', 'ETIMEDOUT', 'ECONNREFUSED', 'EPIPE', 'ENOTFOUND', 'EAI_AGAIN',
  '57P01', '57P02', '57P03', '08000', '08001', '08003', '08004', '08006', '53300', '40001', '40P01',
]);

function isTransient(e) {
  if (!e) return false;
  if (e.code && TRANSIENT_CODES.has(e.code)) return true;
  return /terminated unexpectedly|timeout exceeded when trying to connect|Connection terminated|Client has encountered a connection error|the database system is (starting up|shutting down)/i.test(
    String(e.message || '')
  );
}

/** Retries only connection-level failures (never a logic error). */
async function run(fn, tries = 3) {
  let last;
  for (let i = 0; i < tries; i++) {
    try {
      return await fn();
    } catch (e) {
      last = e;
      if (!isTransient(e) || i === tries - 1) throw e;
      await sleep(300 * 2 ** i + Math.random() * 200);
    }
  }
  throw last;
}

const query = (text, params) => run(() => pool.query(text, params));

function tx(fn) {
  return run(async () => {
    const c = await pool.connect();
    let broken = false;
    try {
      await c.query('BEGIN');
      const out = await fn(c);
      await c.query('COMMIT');
      return out;
    } catch (e) {
      broken = isTransient(e);
      try {
        await c.query('ROLLBACK');
      } catch {
        broken = true;
      }
      throw e;
    } finally {
      c.release(broken); // true => destroy the connection instead of re-pooling it
    }
  });
}

async function init() {
  if (!process.env.DATABASE_URL) throw new Error('DATABASE_URL is not set');
  pool = new Pool(poolConfig(process.env.DATABASE_URL));
  // Without this handler an error on an idle connection (Neon suspending its
  // compute, a network blip) would crash the whole Node process.
  pool.on('error', (e) => console.error('[db] idle connection error (ignored):', e.message));

  for (let attempt = 1; ; attempt++) {
    try {
      await pool.query(SCHEMA);
      break;
    } catch (e) {
      if (attempt >= 8) throw e;
      const wait = Math.min(2000 * attempt, 10000);
      console.error(`[db] schema setup failed (${e.message}); retry ${attempt}/7 in ${wait / 1000}s`);
      await sleep(wait);
    }
  }
  ready = true;
  console.log('[db] connected, schema ready');
}

const isReady = () => ready;

async function ping() {
  await query('SELECT 1');
}

/** All keys changed after revision `since`, plus the current global revision. */
async function getState(since) {
  const r = await query("SELECT val FROM meta WHERE name = 'rev'");
  const rev = Number(r.rows[0].val);
  const { rows } = await query('SELECT k, v, rev FROM kv WHERE rev > $1 ORDER BY rev', [since]);
  return { rev, rows: rows.map((x) => ({ k: x.k, v: x.v, rev: Number(x.rev) })) };
}

/**
 * Optimistic-concurrency write. Each change carries the revision the client last
 * saw for that key (`base`). If it still matches (or the key does not exist yet)
 * the change is accepted and gets a new revision; otherwise the current server
 * value is returned as a conflict so the client can merge it.
 *
 * The meta row is locked first, so writers are serialised and can never deadlock.
 */
function applyChanges(list) {
  return tx(async (c) => {
    const m = await c.query("SELECT val FROM meta WHERE name = 'rev' FOR UPDATE");
    let rev = Number(m.rows[0].val);
    const startRev = rev;
    const accepted = {};
    const conflicts = [];

    // One snapshot of the whole state per day, last 14 kept (same as the original server's state-YYYY-MM-DD.json).
    const today = await c.query('SELECT 1 FROM state_backups WHERE day = CURRENT_DATE');
    if (!today.rowCount) {
      await c.query(
        `INSERT INTO state_backups (day, rev, data)
         SELECT CURRENT_DATE, $1::bigint,
                '{' || string_agg(to_json(k)::text || ':{"v":' || v || ',"rev":' || rev || '}', ',') || '}'
         FROM kv HAVING count(*) > 0
         ON CONFLICT (day) DO NOTHING`,
        [rev]
      );
      await c.query("DELETE FROM state_backups WHERE day < CURRENT_DATE - 14");
    }

    for (const ch of list) {
      const cur = (await c.query('SELECT v, rev FROM kv WHERE k = $1', [ch.k])).rows[0];
      if (cur && Number(cur.rev) > ch.base) {
        conflicts.push({ k: ch.k, v: cur.v, rev: Number(cur.rev) });
      } else if (cur && cur.v === ch.v) {
        accepted[ch.k] = Number(cur.rev); // nothing actually changed
      } else {
        rev += 1;
        await c.query(
          `INSERT INTO kv (k, v, rev) VALUES ($1, $2, $3)
           ON CONFLICT (k) DO UPDATE SET v = EXCLUDED.v, rev = EXCLUDED.rev`,
          [ch.k, ch.v, rev]
        );
        accepted[ch.k] = rev;
      }
    }
    if (rev !== startRev) await c.query("UPDATE meta SET val = $1 WHERE name = 'rev'", [rev]);
    return { accepted, conflicts };
  });
}

async function listFiles() {
  const { rows } = await query('SELECT id, type, size, t FROM files');
  const out = {};
  for (const r of rows) out[r.id] = { t: Number(r.t), size: r.size, type: r.type };
  return out;
}

async function getFile(id) {
  const { rows } = await query('SELECT type, t, data FROM files WHERE id = $1', [id]);
  return rows[0] ? { type: rows[0].type, t: Number(rows[0].t), data: rows[0].data } : null;
}

async function putFile(id, type, buf) {
  const { rows } = await query(
    `INSERT INTO files (id, type, size, t, data) VALUES ($1, $2, $3, $4, $5)
     ON CONFLICT (id) DO UPDATE
       SET type = EXCLUDED.type, size = EXCLUDED.size, data = EXCLUDED.data,
           t = GREATEST(EXCLUDED.t, files.t + 1)
     RETURNING t`,
    [id, type, buf.length, Date.now(), buf]
  );
  return Number(rows[0].t);
}

async function deleteFile(id) {
  await query('DELETE FROM files WHERE id = $1', [id]);
}

async function stats() {
  const [k, f, d] = await Promise.all([
    query('SELECT count(*)::int AS n FROM kv'),
    query('SELECT count(*)::int AS n, COALESCE(sum(size), 0)::bigint AS bytes FROM files'),
    query('SELECT pg_database_size(current_database())::bigint AS bytes'),
  ]);
  return {
    keys: k.rows[0].n,
    files: f.rows[0].n,
    fileBytes: Number(f.rows[0].bytes),
    databaseBytes: Number(d.rows[0].bytes),
  };
}

async function close() {
  if (pool) await pool.end().catch(() => {});
}

module.exports = {
  init, isReady, ping, getState, applyChanges,
  listFiles, getFile, putFile, deleteFile, stats, close,
};
