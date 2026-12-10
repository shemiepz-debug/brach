# Branch Ops Tracker – Render deployment

Sync server (Node + Express) on **Render free tier**, data in **Neon PostgreSQL** (free).
Nothing is stored on Render's disk, which is wiped on every restart.

| File | Purpose |
|---|---|
| `server.js`, `db.js` | The sync API the app uses, plus `/health` and `/ping` |
| `render.yaml` | Render Blueprint (build/start commands, health check, env vars) |
| `package.json`, `package-lock.json` | Dependencies (`express`, `pg`) |
| `Dockerfile` | Only needed if the Render service uses the Docker runtime |
| `scripts/smoke-test.js` | Post-deploy check |
| `scripts/import-from-old-server.js` | Copies your existing data from the old Railway server |
| `index.html` + desktop files | The app (now points at Render) |

## 1. Create the database (Neon)
1. Sign up at neon.com, create a project. Choose region **AWS Europe (Frankfurt)** to match Render's `frankfurt`.
2. Click **Connect**, copy the connection string (`postgresql://…neon.tech/neondb?sslmode=require`). This is `DATABASE_URL`.
3. Free limit is 1 GB: staff documents are stored in it. Check usage anytime via `GET /api/stats`.

## 2. Push to GitHub
```bash
git rm -f --ignore-unmatch railway.json railway.toml nixpacks.toml Procfile   # old Railway files, if your repo has them
git add .
git commit -m "Migrate from Railway to Render (Postgres storage, /health)"
git push
```
If your repo already has a `server.js`/`package.json` from Railway, these files replace them.

## 3. Deploy on Render
1. Render dashboard → **New → Blueprint** → connect GitHub → choose the repo.
2. When prompted, enter:
   - `DATABASE_URL` = the Neon string
   - `ACCESS_KEY` = the shared key. **It must equal `DEFAULT_KEY` in `index.html`** (currently `123123`).
3. **Apply**. The build runs `npm ci --omit=dev`, starts `node server.js`, and goes live when `/health` returns 200.
4. Open **Settings** on the service and copy its URL. It must be exactly `https://branchops-sync-kw.onrender.com`.
   If Render added a suffix, change the `SERVER_URL` line in `index.html` (search `const SERVER_URL`) and push again.
5. Verify:
   ```bash
   node scripts/smoke-test.js https://branchops-sync-kw.onrender.com YOUR_ACCESS_KEY --full
   ```
   The first request may take about a minute while the free service wakes up.

Without a Blueprint: New → Web Service, Runtime Node, Build `npm ci --omit=dev`, Start `node server.js`, Health Check Path `/health`, Instance Type Free, plus the env vars above.

## 4. Keep-alive ping (every 14 minutes)
Free services sleep after 15 minutes without inbound traffic. Ping `https://branchops-sync-kw.onrender.com/health` (it does not touch the database, so Neon can still sleep).

**cron-job.org (free, supports 14 minutes):**
1. Create an account → **Create cronjob**.
2. URL: `https://branchops-sync-kw.onrender.com/health`
3. Schedule: **Custom** → crontab `*/14 * * * *` (or "every 14 minutes").
4. Request method GET; save and enable. Check the first run shows HTTP 200.

**UptimeRobot:** the free plan's shortest interval is **5 minutes**, which also works. Add an HTTP(s) monitor for the same URL.

Notes:
- 744 hours in a 31-day month fits Render's 750 free instance hours, but the hours are shared by all free services in your workspace.
- Only external traffic counts as activity. A self-ping from inside the server does not prevent spin-down.

## 5. Move your existing data from Railway
Your live data is on the Railway server (its volume). Two ways to bring it over; do this **before** you switch Railway off.

**A. Copy server to server (recommended, needs Node 18+ on any PC):**
```bash
node scripts/import-from-old-server.js https://brach-ops-production.up.railway.app OLD_KEY https://YOUR-SERVICE.onrender.com NEW_KEY
```
`OLD_KEY` is the Railway `ACCESS_KEY`, `NEW_KEY` is the Render one. It copies all data and documents, skips anything already on Render, and is safe to run again.

**B. Through the app:** the new `index.html` moves a device that still has the Railway address saved over to Render by itself, and uploads that device's data and files. Open the new app first on your most complete PC.

Then:
- Rebuild the EXE (`Build-All-Portable-And-Setup.bat`) and reinstall on each PC. An old install keeps the old `index.html`.
- Phones/browsers: open `https://YOUR-SERVICE.onrender.com/` (served when `SERVE_APP=true`).
- When every device shows "Synced", delete the Railway project and `railway.json`.

## Backups
The server saves a snapshot of all data once a day for 14 days (table `state_backups`, like the old `/data/backups`). In Neon → SQL Editor: `SELECT day, rev, length(data) FROM state_backups ORDER BY day DESC;`. Keep taking Full backups from the app too.

## Environment variables
| Name | Required | Meaning |
|---|---|---|
| `DATABASE_URL` | yes | Neon connection string. The server refuses to start without it. |
| `ACCESS_KEY` | yes | Shared key checked on every API call |
| `NODE_VERSION` | set in render.yaml | 22 |
| `SERVE_APP` | no (true) | Serve `index.html` at `/` |
| `MAX_FILE_MB` | no (60) | Largest single file |

## Security: please read
`index.html` contains `DEFAULT_KEY='123123'` and auto-connects with it. Anyone who knows the server URL, or has the page, can read all synced data (civil IDs, passports, staff passwords). This was already true on Railway. To harden:
1. Set `DEFAULT_KEY=''` in `index.html` so each device asks for the key once.
2. Set a long random `ACCESS_KEY` in Render.
3. Rebuild and reinstall the app. If you keep `SERVE_APP=true`, the page itself is public, so keep the key out of it.

## Troubleshooting
- **Deploy fails with "DATABASE_URL is not set"**: add it under Environment and redeploy.
- **App says "access key was refused"**: `ACCESS_KEY` on Render differs from the key in the app.
- **First sync after idle is slow**: the free service is waking up (about 1 minute).
- **Logs**: Render → service → Logs. Database errors are prefixed `[db]`.
