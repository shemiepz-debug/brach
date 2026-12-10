#!/usr/bin/env node
'use strict';
/**
 * Post-deploy check. Needs Node 18+ (built-in fetch).
 *
 *   node scripts/smoke-test.js https://branchops-sync.onrender.com YOUR_ACCESS_KEY
 *   node scripts/smoke-test.js https://branchops-sync.onrender.com YOUR_ACCESS_KEY --full
 *
 * Default run is read-only. --full also writes one throw-away key ("__smoke__", ignored by
 * the app) and one throw-away file (deleted again) to prove saving works end to end.
 * The first request can take ~1 minute while a sleeping free service wakes up.
 */
const [base0, key, ...flags] = process.argv.slice(2);
if (!base0 || !key) {
  console.error('Usage: node scripts/smoke-test.js <https://your-service.onrender.com> <ACCESS_KEY> [--full]');
  process.exit(2);
}
const base = base0.replace(/\/+$/, '');
const full = flags.includes('--full');
let failed = 0;

async function step(name, fn) {
  const t0 = Date.now();
  try {
    const note = await fn();
    console.log(`  ok    ${name}${note ? ' - ' + note : ''} (${Date.now() - t0} ms)`);
  } catch (e) {
    failed++;
    console.log(`  FAIL  ${name} - ${e.message}`);
  }
}
const must = (cond, msg) => {
  if (!cond) throw new Error(msg);
};
const H = { 'X-Access-Key': key };

(async () => {
  console.log(`Testing ${base}${full ? ' (full, with writes)' : ' (read-only)'}\n`);

  await step('GET /health', async () => {
    const r = await fetch(base + '/health');
    must(r.ok, 'status ' + r.status);
    const j = await r.json();
    must(j.status === 'ok', 'unexpected body');
    return `dbReady=${j.dbReady}`;
  });
  await step('GET /ping', async () => {
    const r = await fetch(base + '/ping');
    must(r.ok && (await r.text()) === 'pong', 'status ' + r.status);
  });
  await step('GET /health?db=1 (database reachable)', async () => {
    const r = await fetch(base + '/health?db=1');
    must(r.ok, 'status ' + r.status + ' - check DATABASE_URL');
  });
  await step('GET /api/ping (app identity + ACCESS_KEY configured)', async () => {
    const j = await (await fetch(base + '/api/ping')).json();
    must(j.app === 'branch-ops-sync', 'not a Branch Ops server');
    must(j.configured === true, 'ACCESS_KEY is not set on the server');
  });
  await step('GET /api/auth with your key', async () => {
    const r = await fetch(base + '/api/auth', { headers: H });
    must(r.status !== 401, 'key refused - ACCESS_KEY on Render differs from the key you passed');
    must(r.ok, 'status ' + r.status);
  });
  await step('GET /api/state', async () => {
    const r = await fetch(base + '/api/state?since=0', { headers: H });
    must(r.ok, 'status ' + r.status);
    const j = await r.json();
    return `revision ${j.rev}, ${Object.keys(j.keys).length} keys`;
  });
  await step('GET /api/files', async () => {
    const r = await fetch(base + '/api/files', { headers: H });
    must(r.ok, 'status ' + r.status);
    return `${Object.keys((await r.json()).files).length} files`;
  });
  await step('GET /api/stats', async () => {
    const r = await fetch(base + '/api/stats', { headers: H });
    must(r.ok, 'status ' + r.status);
    const s = await r.json();
    return `database ${(s.databaseBytes / 1048576).toFixed(1)} MB of 1024 MB (Neon free)`;
  });

  if (full) {
    let rev0 = 0;
    await step('POST /api/state saves a value', async () => {
      const cur = await (await fetch(base + '/api/state?since=0', { headers: H })).json();
      rev0 = (cur.keys.__smoke__ || {}).rev || 0;
      const r = await fetch(base + '/api/state', {
        method: 'POST',
        headers: { ...H, 'Content-Type': 'application/json' },
        body: JSON.stringify({ changes: { __smoke__: { v: { b: 2, a: 1, at: Date.now() }, base: rev0 } } }),
      });
      must(r.ok, 'status ' + r.status);
      const j = await r.json();
      must(j.accepted.__smoke__ > rev0, 'change was not accepted: ' + JSON.stringify(j));
    });
    await step('stale write is reported as a conflict', async () => {
      const r = await fetch(base + '/api/state', {
        method: 'POST',
        headers: { ...H, 'Content-Type': 'application/json' },
        body: JSON.stringify({ changes: { __smoke__: { v: 'stale', base: 0 } } }),
      });
      const j = await r.json();
      must(j.conflicts.__smoke__, 'expected a conflict');
    });
    await step('file upload / download / delete', async () => {
      const id = '__smoke_file__';
      const body = Buffer.from('%PDF-smoke-test');
      let r = await fetch(`${base}/api/files/${id}`, {
        method: 'PUT',
        headers: { ...H, 'X-File-Type': 'application/pdf', 'Content-Type': 'application/octet-stream' },
        body,
      });
      must(r.ok, 'PUT status ' + r.status);
      r = await fetch(`${base}/api/files/${id}`, { headers: H });
      must(r.ok && r.headers.get('content-type') === 'application/pdf', 'GET status/type ' + r.status);
      must(Buffer.from(await r.arrayBuffer()).equals(body), 'downloaded bytes differ');
      r = await fetch(`${base}/api/files/${id}`, { method: 'DELETE', headers: H });
      must(r.ok, 'DELETE status ' + r.status);
    });
  }

  console.log(failed ? `\n${failed} check(s) FAILED` : '\nAll checks passed');
  process.exit(failed ? 1 : 0);
})();
