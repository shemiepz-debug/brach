#!/usr/bin/env node
'use strict';
/**
 * Copies the data from your OLD Branch Ops server (Railway) to the NEW one (Render).
 * Needs Node 18+.  Non-destructive: anything that already exists on the new server is skipped.
 *
 *   node scripts/import-from-old-server.js OLD_URL OLD_KEY NEW_URL NEW_KEY
 *   e.g.
 *   node scripts/import-from-old-server.js https://brach-ops-production.up.railway.app 123123 https://YOUR-SERVICE.onrender.com 123123
 */
const [oldUrl, oldKey, newUrl, newKey] = process.argv.slice(2);
if (!oldUrl || !oldKey || !newUrl || !newKey) {
  console.error('Usage: node scripts/import-from-old-server.js OLD_URL OLD_KEY NEW_URL NEW_KEY');
  process.exit(2);
}
const O = oldUrl.replace(/\/+$/, ''), N = newUrl.replace(/\/+$/, '');
const oh = { 'X-Access-Key': oldKey }, nh = { 'X-Access-Key': newKey };

async function j(url, opt, what) {
  const r = await fetch(url, opt);
  if (!r.ok) throw new Error(`${what}: HTTP ${r.status} ${(await r.text()).slice(0, 200)}`);
  return r;
}

(async () => {
  console.log('Reading the old server...');
  const old = await (await j(O + '/api/state?since=0', { headers: oh }, 'old /api/state')).json();
  const oldFiles = (await (await j(O + '/api/files', { headers: oh }, 'old /api/files')).json()).files;
  const cur = await (await j(N + '/api/state?since=0', { headers: nh }, 'new /api/state')).json();
  const curFiles = (await (await j(N + '/api/files', { headers: nh }, 'new /api/files')).json()).files;
  console.log(`Old server: ${Object.keys(old.keys).length} data keys, ${Object.keys(oldFiles).length} files`);
  console.log(`New server: ${Object.keys(cur.keys).length} data keys, ${Object.keys(curFiles).length} files\n`);

  let k1 = 0, k2 = 0;
  for (const [k, e] of Object.entries(old.keys)) {
    if (cur.keys[k]) { k2++; continue; }
    const r = await (await j(N + '/api/state', {
      method: 'POST', headers: { ...nh, 'Content-Type': 'application/json' },
      body: JSON.stringify({ changes: { [k]: { v: e.v, base: 0 } } }),
    }, 'save ' + k)).json();
    if (r.accepted && r.accepted[k]) k1++; else k2++;
  }
  console.log(`Data keys: ${k1} copied, ${k2} already there (skipped)`);

  let f1 = 0, f2 = 0, bytes = 0;
  for (const id of Object.keys(oldFiles)) {
    if (curFiles[id]) { f2++; continue; }
    const g = await j(O + '/api/files/' + encodeURIComponent(id), { headers: oh }, 'download ' + id);
    const type = g.headers.get('content-type') || '';
    const buf = Buffer.from(await g.arrayBuffer());
    await j(N + '/api/files/' + encodeURIComponent(id), {
      method: 'PUT', headers: { ...nh, 'X-File-Type': type, 'Content-Type': 'application/octet-stream' }, body: buf,
    }, 'upload ' + id);
    f1++; bytes += buf.length;
    if (f1 % 10 === 0) console.log(`  ...${f1} files`);
  }
  console.log(`Files: ${f1} copied (${(bytes / 1048576).toFixed(1)} MB), ${f2} already there (skipped)`);
  console.log('\nDone. Run again any time: it only adds what is missing.');
})().catch((e) => { console.error('\nFAILED:', e.message); process.exit(1); });
