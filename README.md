# Branch Ops Tracker – Render deployment

Sync server (Node + Express) on **Render free tier**, data in **Neon PostgreSQL** (free).
Nothing is stored on Render's disk, which is wiped on every restart.

| File | Purpose |
|---|---|
| `server.js`, `db.js` | The sync API the app uses, plus `/health` and `/ping` |
| `render.yaml` | Render Blueprint (build/start commands, health check, env vars) |
| `package.json`, `package-lock.json` | Dependencies (`express`, `pg`) |
| `scripts/smoke-test.js` | Post-deploy check |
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

## 5. Move the app and data
- The server starts empty. Open the **new** app on your most complete PC first. It uploads its data and files, and the other devices then merge in.
- A device that still has the old Railway address saved switches to Render automatically on first start.
- Rebuild the EXE (`Build-All-Portable-And-Setup.bat`) and reinstall on each PC. An old install keeps the old `index.html`.
- Phones/browsers: open `https://branchops-sync-kw.onrender.com/` (served when `SERVE_APP=true`).
- Once every device has synced, delete the Railway project. You can also remove the migration block in `SY.boot()` in `index.html`.

## Environment variables
| Name | Required | Meaning |
|---|---|---|
| `DATABASE_URL` | yes | Neon connection string. The server refuses to start without it. |
| `ACCESS_KEY` | yes | Shared key checked on every API call |
| `NODE_VERSION` | set in render.yaml | 22 |
| `SERVE_APP` | no (true) | Serve `index.html` at `/` |
| `MAX_FILE_MB` | no (25) | Largest single file |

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
