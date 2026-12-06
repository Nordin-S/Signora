# Signora Operations Runbook

Numbered procedures for the person who runs a production install. Each one says when to use it, the steps, and how to check that it worked. The design lives in the other docs and is linked, not copied.

Placeholders: `app.example.com` and `device.example.com` are the two public hostnames, `<prod-host>` is the VM that runs the stack over the VPN, `/opt/signora` is the clone on it: a real path, not a placeholder, because the backup unit expects it. Run `docker compose` commands in `/opt/signora`, where `.env` and `secrets/` are.

Contents: [1 Deploy, upgrade, roll back](#1-deploy-upgrade-roll-back) · [2 Backups](#2-backups) · [3 Rotate secrets](#3-rotate-secrets) · [4 Incidents](#4-incidents) · [5 Devices](#5-devices) · [6 Player releases](#6-player-releases) · [7 Platform admin](#7-platform-admin) · [8 Host maintenance](#8-host-maintenance) · [9 External security check](#9-external-security-check) · [Gaps](#gaps)

Related: [infrastructure.md](infrastructure.md) (stack, Cloudflare, storage, backups), [security.md](security.md) (threat model), [api-spec.md](api-spec.md), [player-spec.md](player-spec.md), [sync-protocol.md](sync-protocol.md).

## 1. Deploy, upgrade, roll back

Images are built on the host from a `v*` tag, with no registry ([infrastructure.md §4](infrastructure.md#4-images), [§10](infrastructure.md#10-deploy-and-upgrade)).

### 1.1 First deploy or upgrade

Use for the first start and for every new release.

1. Take a backup first when the release has a migration: `sudo systemctl start signora-backup.service` and wait for it to finish (`journalctl -u signora-backup.service -n 5`).
2. Build from the tag. The script refuses a tag that is not `v*`, a checkout that is not at the tag and a dirty tree.
   ```bash
   cd /opt/signora
   git fetch --tags
   git checkout v1.3.0
   infrastructure/deploy/build.sh v1.3.0
   ```
3. Pin the version in `.env`, so a later plain `up -d` does not change it (compose refuses to start when `SIGNORA_VERSION` is unset).
   ```bash
   sed -i '/^#\?SIGNORA_VERSION=/d' .env && echo SIGNORA_VERSION=v1.3.0 >> .env
   ```
4. Start. `migrate` runs first as `signora_owner`; `api` and `worker` start only after it exits 0.
   ```bash
   docker compose up -d
   docker compose ps          # postgres, api, cloudflared healthy; migrate exited (0)
   ```

First deploy only: put `.env` (from `.env.production.example`) and `secrets/` in place first (directory `0700`, files `0444`, [infrastructure.md §3](infrastructure.md#3-docker-composeyml-production)), and set up the backup timer ([§8.1](infrastructure.md#81-how-the-backup-works)).

### 1.2 Checks after a deploy

1. `docker compose logs --tail 30 migrate` ends without an error. A migration failure leaves `api` and `worker` stopped, so the old tag is not running either: see 1.3.
2. Readiness (the image has no `curl`, so the check uses the same shell trick as the compose healthcheck; it prints `HTTP/1.0 200`):
   ```bash
   docker compose exec api bash -c "exec 3<>/dev/tcp/127.0.0.1/8081 && printf 'GET /health/ready HTTP/1.0\r\n\r\n' >&3 && head -n 1 <&3"
   ```
3. Public path through the tunnel (from anywhere): `curl -fsS https://app.example.com/healthz` prints `ok`.
4. Check-ins: open the dashboard, Devices. Online devices go back to `online` within 30 s to 90 s of the restart ([database-schema.md](database-schema.md) derives `offline` after 90 s without a check-in). A few seconds of connection errors during the restart are normal: devices back off and keep playing.
5. Worker: `docker compose ps` shows `worker` healthy (within ~2 min of the start), and `docker compose logs --tail 30 worker` shows no repeated errors. Optional: upload a small image and check that it reaches `ready`.
6. Sign in on the dashboard as an admin and open one page of each kind (Devices, Media, System if you are a platform admin).

### 1.3 Roll back

Use when the new version misbehaves. Migrations are **additive within a release** (the old API still runs on the new schema, [infrastructure.md §10](infrastructure.md#10-deploy-and-upgrade)), so a rollback is the previous tag.

1. Check out the previous tag, set it and start. Its images are still on the host: never `docker image prune -a` them away. No rebuild is needed. The checkout matters: `docker-compose.yml` belongs to its release (v0.2.0 added a worker healthcheck that a v0.1.0 worker fails).
   ```bash
   git checkout v1.2.0
   sed -i 's/^SIGNORA_VERSION=.*/SIGNORA_VERSION=v1.2.0/' .env
   docker compose up -d
   docker compose ps
   ```
2. Repeat 1.2.
3. Restore from backup only after a bad destructive migration (it dropped or rewrote data): see 2.3. A destructive change ships a release after the code stopped using the column, so this should not happen.

Verify: `docker compose images api` shows the previous tag.

## 2. Backups

Nightly `age`-encrypted `pg_dump` to the `signora-backups` bucket. The private age identity is offline. RPO 24 h, RTO 4 h ([infrastructure.md §8](infrastructure.md#8-backups-and-recovery)).

### 2.1 Check that backups are current

Use weekly, and after any host or token change.

1. On the host: `systemctl list-timers signora-backup.timer`, `systemctl --failed`, `cat /var/lib/signora-backup/last-success` (timestamp, object name, size of the last upload).
2. From the bucket, as root (this reads the host's own token; `AWS_DEFAULT_REGION=auto` is required for R2):
   ```bash
   sudo bash -c 'set -a; . /etc/signora/backup.env; export AWS_DEFAULT_REGION=auto AWS_REQUEST_CHECKSUM_CALCULATION=when_required AWS_RESPONSE_CHECKSUM_VALIDATION=when_required
     aws s3 ls "s3://$BACKUP_BUCKET/daily/" --endpoint-url "$BACKUP_ENDPOINT" | tail -3
     aws s3 ls "s3://$BACKUP_BUCKET/monthly/" --endpoint-url "$BACKUP_ENDPOINT" | tail -3'
   ```
3. The newest `daily/` object must be younger than about 26 hours (the timer runs 02:30 UTC plus up to 15 min). Older: run `sudo systemctl start signora-backup.service`, read `journalctl -u signora-backup.service -n 50`, and fix the cause. The usual ones: the bucket token expired or was rotated (see 3.2), `/etc/signora/backup.env` is not root-owned with mode `0600`, postgres is not ready.

### 2.2 Restore drill (every quarter, and before go-live)

Proves that a backup can be read and restored. It never touches the live database: it starts a throwaway compose project `signora-restoretest` ([infrastructure.md §8.2](infrastructure.md#82-restoring-and-the-restore-drill)).

1. Take a fresh backup, so the row counts can match: `sudo systemctl start signora-backup.service`.
2. Fetch the age identity from offline storage and put it on the host for the run only:
   ```bash
   scp signora-backup.key <prod-host>:/tmp/ && ssh <prod-host> 'sudo install -m 0600 -o root /tmp/signora-backup.key /root/signora-backup.key && rm /tmp/signora-backup.key'
   ```
3. Give the script a read credential (an R2 token with Object Read on `signora-backups`, or the host's own token) and run it as root:
   ```bash
   export AWS_ACCESS_KEY_ID=... AWS_SECRET_ACCESS_KEY=... BACKUP_ENDPOINT=https://<account-id>.r2.cloudflarestorage.com BACKUP_BUCKET=signora-backups
   sudo -E infrastructure/backup/restore-drill.sh daily/signora-<timestamp>.dump.age /root/signora-backup.key
   ```
4. It must end with `drill passed: N tables, …`. The script (`compare-counts.sh`) lists every table that differs and by how much. It passes when only the continuously written tables differ and have fewer rows restored than live (the rows written since the dump): `audit_log`, `device_heartbeat`, `device_log_upload` and the `playback_event` partitions; `device_access_token`, `device_auth_challenge` and `device_pairing`, which the worker prunes, may differ either way. Any other difference (another table, more rows restored than live, a table on one side only) prints `FAIL` lines and exits 1: that is a failed drill; paste the output into the ops log either way. `KEEP=1` keeps the throwaway project for a look (remove it with `docker compose -p signora-restoretest down -v`).
5. `sudo shred -u /root/signora-backup.key`. Write the date and result in the ops log.

Never point the drill or `restore.sh` at the `signora-dev` project.

### 2.3 Disaster restore

Use when the live database is lost or corrupt. Devices keep playing meanwhile.

1. Stop the writers: `docker compose stop api worker`.
2. Put the age identity on the host (as in 2.2 step 2) and set the read credential variables (as in 2.2 step 3).
3. Drop the live database and restore into it. `restore.sh` refuses an existing database, and a failed restore drops the half-filled one again.
   ```bash
   docker compose exec -T postgres psql -U postgres -d postgres -c 'DROP DATABASE signora'
   sudo -E infrastructure/backup/restore.sh daily/signora-<timestamp>.dump.age /root/signora-backup.key signora signora
   sudo shred -u /root/signora-backup.key
   docker compose up -d
   ```
4. Run the checks in 1.2. Devices reconnect on their own at the next check-in. Work done after the dump (up to 24 h) is lost: tell the users.

If the whole VM is lost: rebuild it, restore `.env` and `secrets/` from the password manager, deploy (1.1; a fresh `pgdata` creates the roles and an empty `signora`), then do steps 1 to 4 above. Devices need no re-pairing if the database came back; after a rebuild without data, re-pair them (5.2).

## 3. Rotate secrets

Secrets are files in `secrets/` (directory `0700`, files `0444`). Compose reads them at container start, so after changing a file the containers must be **recreated**: `docker compose up -d --force-recreate <service>` (a plain `up -d` does not notice a changed secret file). Type new values with `read -rs` rather than on the command line, so they stay out of shell history. Print the prompt with `printf`, not `read -p`, which means something else in zsh (read from a coprocess):

```bash
printf 'New value: '; read -rs NEW; echo; printf '%s' "$NEW" > secrets/<file>.new && chmod 0444 secrets/<file>.new && mv secrets/<file>.new secrets/<file>; unset NEW
```

Rotate after a suspected leak, when someone with access leaves, and on the schedule you set for the install.

### 3.1 Tunnel token (`secrets/cloudflare_tunnel_token`)

Whoever holds the token can run a connector and answer device requests (security.md OPS-1).

1. In the Cloudflare dashboard, open the `signora-prod` tunnel and refresh its token (or create a new tunnel and move the public hostnames, if your plan has no refresh). Copy the new token.
2. Write it to `secrets/cloudflare_tunnel_token` with the command above.
3. `docker compose up -d --force-recreate cloudflared`.
4. Verify: `docker compose ps` shows `cloudflared` healthy, and `curl -fsS https://app.example.com/healthz` works.
5. **Check the connector list** (tunnel page, Connectors): after a minute only the connector of the production VM is listed. Any other connector is a rogue one: keep the token revoked, then work out how it leaked.

### 3.2 R2 tokens

There are two tokens: the media bucket token (API and worker) and the backup bucket token (host). Both are R2 API tokens scoped to one bucket ([infrastructure.md §6](infrastructure.md#6-object-storage-r2), [§8.1](infrastructure.md#81-how-the-backup-works)).

1. Media token. Create a new Object Read & Write token scoped to `signora-media`. Put the access key ID in `.env` (`Storage__AccessKeyId=`) and the secret in `secrets/storage_secret_key`. Then:
   ```bash
   docker compose up -d --force-recreate api worker
   ```
   Verify: open a media preview in the dashboard (a presigned GET) and upload a small image to `ready`. Then delete the old token in Cloudflare.
2. Backup token. Create a new Object Read & Write token scoped to `signora-backups`. Edit `/etc/signora/backup.env` (`AWS_ACCESS_KEY_ID`, `AWS_SECRET_ACCESS_KEY`; keep owner root and mode `0600`). Run `sudo systemctl start signora-backup.service` and check the new object with 2.1. Then delete the old token.

### 3.3 OIDC client secret (Google) (`secrets/oidc_client_secret`)

1. In the Google Cloud console, create a new secret for the OAuth client (or reset it) and copy it.
2. Write it to `secrets/oidc_client_secret`, then `docker compose up -d --force-recreate api` (the worker does not use it).
3. Verify: sign in on `https://app.example.com` in a private window. Sessions that exist keep working.
4. Disable the old secret in the console. If Cloudflare Access protects the dashboard, its own IdP secret is separate: rotate it in the Zero Trust settings.

### 3.4 Database passwords

Three roles: `signora_app` (api, worker), `signora_owner` (migrations) and `postgres` (superuser, used only on first init and over the local socket by the backup). `01-roles.sh` reads the passwords only on an empty volume, so on a running database change the role **and** the secret file ([infrastructure.md §3](infrastructure.md#3-docker-composeyml-production)).

1. Change the role with psql's own prompt, so the password is not in argv or logs (run `\password signora_app`, or `signora_owner`, then `\q`):
   ```bash
   docker compose exec postgres psql -U postgres -d signora
   ```
2. Write the same value to `secrets/postgres_app_password` (or `postgres_owner_password`).
3. `signora_app`: `docker compose up -d --force-recreate api worker`. Existing connections stay valid until they close, so there is no gap. `signora_owner`: nothing to restart, `migrate` reads it at the next deploy; run a deploy (1.1) or `docker compose run --rm migrate` to prove it. `postgres`: change the role the same way and update `secrets/postgres_superuser_password`; nothing reads it again unless the volume is re-initialised.
4. Verify with 1.2 steps 2 and 3.

### 3.5 Data Protection keys

The API's cookie-signing key ring is in the `data_protection_key` table. It rotates itself every 90 days, so there is nothing to do on a schedule. The keys are stored unencrypted (security.md WEB-8, R11).

To log everyone out after a suspected key leak (the keys are readable by anyone with database access or an unencrypted dump), delete the ring and restart the API. The app role cannot delete rows, so use the superuser:

```bash
docker compose exec postgres psql -U postgres -d signora -c 'DELETE FROM data_protection_key'
docker compose restart api
```

The API creates a new key on start, and every session and antiforgery cookie becomes invalid: users sign in again. Gap: this is not a tested procedure; try it on staging first.

## 4. Incidents

Screens keep playing from their cache in every case below. Work from the outside in: is the site reachable, is the tunnel up, is the API healthy, is the database up.

### 4.1 API down

Symptoms: the dashboard does not load, devices go `offline` after 90 s, `/healthz` fails.

1. `curl -sS -o /dev/null -w '%{http_code}\n' https://app.example.com/healthz` (expect `200`). A Cloudflare error page (`502`, `1033`) means the tunnel is not connected: go to step 3.
2. On the host: `docker compose ps`. Look at `api`, `worker`, `postgres`, `cloudflared`.
3. Start what is missing and read why it stopped:
   ```bash
   docker compose logs --tail 100 api        # JSON lines; look for the first error after the last start
   docker compose logs --tail 50 postgres cloudflared
   docker compose up -d
   ```
   `api` stays unready (503 on `/health/ready`) when migrations are not applied or the database is unreachable. A `migrate` that exited non-zero blocks `api` and `worker`: read `docker compose logs migrate`.
4. A bad release is the usual cause right after a deploy: roll back (1.3).
5. Verify with 1.2.

### 4.2 Many devices offline

1. Check the dashboard Devices page: all offline at once points at the server side, a few at their network or power.
2. All offline: run 4.1. If the site is up but devices fail, the device hostname is the suspect: `curl -sS -o /dev/null -w '%{http_code}\n' -X POST https://device.example.com/device/v1/check-in` should answer `401` (no token). Anything else (a challenge page, `403`, `5xx`) means a Cloudflare rule is in the way: check the WAF rules ([infrastructure.md §5.4](infrastructure.md#54-waf)), that Bot Fight Mode is off, and that no Access policy covers `device.example.com` ([§5.2](infrastructure.md#52-zone-settings), [§5.3](infrastructure.md#53-access-dashboard-only-optional)). A recent change to these is the first thing to undo.
3. Some offline: group them (same location or network). Ask someone on site to check power and the network, or issue `reboot` from the dashboard for those that still check in (5.3).
4. Devices need no action when the server comes back: they retry with backoff and catch up at the next 30 s check-in.

### 4.3 Storage unreachable

Symptoms: uploads or previews fail with `503 storage_unavailable` (the management host adds `Retry-After: 5`); media stuck in `processing` or `failed` with `storage_error`; devices cannot download new media. Playing screens are not affected ([api-spec.md §5](api-spec.md#5-errors)).

1. `503 storage_unavailable` is transient: a network error, a timeout, an S3 5xx or `429`. Check Cloudflare's status page for R2, and from the host `docker compose logs --tail 50 api worker` for the underlying error.
2. A generic `500 internal_error` on storage calls is **not** transient: wrong or expired credentials, wrong bucket (403, NoSuchBucket). Check the media token (3.2) and `Storage__*` in `.env`.
3. Self-hosted S3 behind a Cloudflare-proxied hostname: the first `HEAD` of every object with a file extension answers `403` until a Cache Rule **bypasses the cache for that hostname** ([infrastructure.md §6.1](infrastructure.md#61-fully-self-hosted-storage), #215). If that rule is missing or was removed, add it again. R2's own endpoint is not affected.
4. Failed assets: when storage is back, use `reprocess` on the asset (Media page). Assets that were `ready` keep their rendition.
5. Verify: upload a small image and watch it reach `ready`.

### 4.4 Disk filling up

Two levels: the VM's disk, and the Proxmox thin pool under it (admin over the VPN; do not touch other guests).

1. On the VM, find what grows:
   ```bash
   df -h /
   docker system df
   sudo du -xh --max-depth=1 /var/lib/docker | sort -h | tail
   docker compose exec postgres psql -U postgres -d signora -c "SELECT relname, pg_size_pretty(pg_total_relation_size(oid)) FROM pg_class WHERE relkind='r' AND relnamespace='public'::regnamespace ORDER BY pg_total_relation_size(oid) DESC LIMIT 5"
   ```
   Usual suspects: `pgdata` (proof-of-play rows dominate, [database-schema.md §6](database-schema.md#6-size-estimates-300-devices)), `worker-scratch` (a stuck transcode), old image tags and build cache, and `/var/lib/signora-backup` (one staged dump at most).
2. Free space without losing data: `docker builder prune -f`; remove images of old versions you will not roll back to (keep the current and the previous tag: `docker image rm signora-api:<old> signora-worker:<old> signora-migrate:<old>`); `docker compose restart worker` clears a stuck scratch directory. Container logs are already capped (10 MB x 5 per container). Do not delete anything under `pgdata` by hand.
3. Out of room for good: grow the VM's virtual disk in Proxmox and the filesystem inside it, after checking step 4 first.
4. On the Proxmox node, check the thin pool that backs the VM disks. A full thin pool freezes **every** guest, so act at 80 %:
   ```bash
   lvs pve/data        # look at Data% and Meta%
   ```
   Free space in the pool by removing old snapshots or unused disks of guests you own. Never touch the other guests. To return blocks the VM freed, run `sudo fstrim -av` in the VM (it reaches the pool only when the virtual disk has discard enabled).
5. Verify: `df -h /`, `lvs pve/data` back below 80 %, 1.2 steps 2 and 3.

Gap: nothing alerts on disk or thin-pool use; see [Gaps](#gaps).

### 4.5 A device stuck in fallback

The device showed the fallback image (or the standby screen) because every item in its playlist failed to play ([player-spec.md §7.3](player-spec.md#73-manifest--mpv)). It retries the playlist every 5 minutes, so it recovers by itself when the cause goes away.

1. Dashboard, the device's page: read its status, the sync state and the last playback error (`lastPlaybackError`, with the item and the error code such as `open_failed` or `decode_failed`).
2. Same error on one device only: a damaged cache file or a hardware problem. The agent re-verifies the checksum of a failing item and downloads it again by itself ([sync-protocol.md §13.1](sync-protocol.md#131-re-verifying-a-suspect-cache-file)). Wait one check-in, then request logs (5.4) and look at the renderer's messages.
3. Same error on every device that plays this deployment: the content is the problem. Fix the advertisement (reprocess it, or replace it) and **redeploy**; or redeploy the previous deployment (rollback in the dashboard).
4. Nothing changes: issue `reboot` (5.3). If it still falls back after the reboot, treat the device as broken (power, SD card, display cable) and get someone on site.
5. Verify: the device page shows `playing` and the right item within a minute of the redeploy or reboot.

### 4.6 Worker unhealthy

Symptoms: `docker compose ps` shows `worker` as `unhealthy`; uploads stay `processing` (infrastructure.md §3: no fresh Hangfire server heartbeat for 90 s or more).

1. `docker compose logs --tail 100 worker` (JSON lines): look for Hangfire heartbeat or database errors (`Checking the Hangfire server heartbeat failed`).
2. `docker compose ps postgres`: if the database is down or restarting, fix that first (4.1 step 3).
3. `docker compose restart worker`; Docker does not restart an unhealthy container by itself. Verify with 1.2 step 5. Jobs that were running are picked up again.

## 5. Devices

### 5.1 Revoke a device

Use for a lost or stolen device, or one that left the install. Admin role needed.

1. Dashboard, the device's page, Revoke (confirm). Its credential stops working at once (tokens are stored hashed). Its open commands expire, and it appears as `revoked`.
2. At its next check-in the device gets `403 device_revoked`, wipes its identity and cached content and goes back to pairing ([player-spec.md §6.2](player-spec.md#62-top-level-state-machine)). A device that is offline stays as it is until it reconnects.
3. A revoked key is never accepted again, so the device cannot pair back by accident (security.md PAIR-8).

### 5.2 Re-pair a device

Use for a replacement SD card or board, a wiped device, or a revoked device that goes back into service. The generic image has no identity: pairing makes one ([sync-protocol.md](sync-protocol.md)).

1. The device shows a pairing screen with a code (8 characters, valid 15 minutes, a new one appears when it expires) and a QR code. If it does not, check its network (the idle screen footer shows the network line) and that the device hostname answers (4.2 step 2).
2. Dashboard, Devices, Add device (or scan the QR with a phone). Enter the code. To keep an old device's name, location and rotation, claim **into the existing device**, choosing it as the target (`deviceId` in the claim); the old row must be revoked or pending. Otherwise a new device is created.
3. Deploy again if the device had content (a claimed device starts empty).
4. Verify: the device shows its name on the idle screen within a minute, then its content after the deploy.

The code is only on the device's screen: someone on site has to read it. Gap: no remote way to see a code.

### 5.3 Reboot a device

1. Dashboard, the device's page, Reboot, confirm (`POST /api/v1/devices/{id}/commands` with `{"type":"reboot"}`, Admin role, [api-spec.md §4.2](api-spec.md#42-devices)).
2. The device takes the command at its next check-in (within 30 s), so it reboots shortly after. A command expires after 24 h; at most 5 can be open per device (`409 too_many_commands` otherwise). A revoked or never-claimed device gets `409`.
3. Verify: the command shows `succeeded` in the list on the device page, and the device is back `online` within a few minutes.

### 5.4 Request and read the device logs

1. Dashboard, the device's page, Request logs (choose how many hours back, 1 to 168, default 24). It is an `upload_logs` command, so the same rules as 5.3 apply.
2. After the next check-in the device uploads a gzip of its journal (at most 10 MiB, JSON lines from `journalctl -o json`). The command shows `succeeded` and a download link. Only Administrators see and download the bundles; every download is audited. Bundles are kept for 30 days and may hold IP addresses and device names: do not forward them.
3. Read it:
   ```bash
   zcat signora-device-logs.jsonl.gz | jq -r '[.SYSLOG_IDENTIFIER, .MESSAGE] | @tsv' | less
   zcat signora-device-logs.jsonl.gz | jq -r 'select(.SYSLOG_IDENTIFIER=="signora-agent" or .SYSLOG_IDENTIFIER=="signora-renderer") | .MESSAGE' | tail -100
   ```
   (The file name is whatever the browser saved. `jq` must be installed.)
4. A command that ends `failed` shows its `error` text in the list.

## 6. Player releases

Releases are built and signed on the owner's release machine, never on the server or in CI. The server never holds a signing key (D28, [player-spec.md §9](player-spec.md#9-release-bundle), security.md REL-3). Both public keys are in the image; a device accepts a signature by either. This is the short form: read §9 for the key procedure and what each script refuses.

### 6.1 Build, sign, upload, publish

1. Bump `version` in the three `pyproject.toml` files (`player/common`, `player/agent`, `player/renderer`), relock, and merge it (PR into `dev`):
   ```bash
   cd player && uv lock
   ```
2. On the release machine, from a clean checkout of the merged commit, tag it and build. The tag must be `player-v<version>` and point at `HEAD`.
   ```bash
   git tag player-v1.4.0
   player/release/build-bundle.sh 1.4.0              # writes player/dist/signora-player-1.4.0-linux-aarch64.tar.zst and .sha256
   ```
3. Sign (it asks for the key's passphrase on the terminal; the key stays outside the repository):
   ```bash
   player/release/sign-release.sh player/dist/signora-player-1.4.0-linux-aarch64.tar.zst \
     --key ~/signora-keys/release-2026.pem --key-id release-2026 --notes "What changed"
   ```
   It writes `release.json` next to the bundle.
4. Dashboard, System (platform admins only), add the release: choose `release.json` and the bundle. The page checks size and SHA-256 in the browser, creates the release and uploads the bundle straight to storage ([api-spec.md §4.7](api-spec.md#47-player-releases-platform-admins)). A failed upload leaves it **not published**; delete it there (confirm) and add it again.
5. Publish it in the list (confirm). Publishing makes it `current` and retires the previous one.
6. Verify: devices pick it up at their next check-in and update themselves. After a few minutes, the Devices page shows the new player version. The device confirms health within 180 s or rolls back to the old release by itself, and then reports the version as failed ([sync-protocol.md §12](sync-protocol.md#12-player-self-update)). Do the first release on one test device (set it up before publishing, or publish when only that device is online) when the change is risky.

### 6.2 Roll back a release

Use when a published release misbehaves on devices that confirmed it (one that fails to start rolls back by itself and is blocked on that device for 24 h).

1. Dashboard, System, publish the previous release again (it is listed as retired; republishing a retired release is the rollback).
2. Devices on the bad version see a different `current` and install the older bundle on their next check-in.
3. Verify as in 6.1 step 6. Fix forward with a new, higher version: a version number is not reused (`409 version_exists`).

### 6.3 Key trouble

Lost primary key: sign with the offline recovery key and make the next image carry a new pair (security.md REL-5, player-spec.md §9). Suspected leak of a key: stop publishing, then follow REL-5 before the next release.

## 7. Platform admin

The platform admin flag opens the System page (player releases). The bootstrap owner has it. There is no endpoint or UI for it (security.md REL-7); grant or revoke it with SQL ([infrastructure.md, Platform admin](infrastructure.md#platform-admin)).

1. Grant or revoke (the owner role works as in the doc; the superuser over the container's socket needs no password):
   ```bash
   docker compose exec postgres psql -U postgres -d signora -c "UPDATE app_user SET is_platform_admin = true WHERE lower(email) = lower('person@example.com')"    # grant; use false to revoke
   ```
   It must print `UPDATE 1`. `UPDATE 0` means the person has not signed in yet (no `app_user` row) or the email differs.
2. It takes effect within 60 s without a restart (the API re-reads membership every minute, [api-spec.md §2](api-spec.md#2-conventions)).
3. This change is not audited: write it in the install's change log.
4. Verify: the person sees System in the navigation (a reload after a minute).

## 8. Host maintenance

### 8.1 OS updates

The Debian 13 VM takes security updates with `unattended-upgrades`.

1. Check it is on: `systemctl status unattended-upgrades` and `sudo unattended-upgrade --dry-run -d | tail`.
2. Check whether a reboot is waiting: `ls /var/run/reboot-required` (and `cat /var/run/reboot-required.pkgs`). Plan the reboot (8.2). A Docker engine update restarts containers: run 1.2 afterwards.
3. Images (postgres, cloudflared) are pinned by tag and digest in `docker-compose.yml`. They change only with a release (1.1), never with `apt`.

### 8.2 Reboot the VM

1. Pick a quiet time. Devices keep playing from their cache while the server is away, and they catch up at their first 30 s check-in after it is back. Nothing has to be done on the devices.
2. If a release has a migration, do not reboot in the middle of a deploy.
3. `sudo reboot` (or restart it from Proxmox). Containers have `restart: unless-stopped`, so they come back with Docker. Wait about two minutes.
4. Run 1.2. If `api` is not healthy (it may have started before postgres was ready), `docker compose up -d` fixes that.
5. The backup timer is `Persistent=true`: a run missed while the VM was off happens at boot. Check 2.1 the next day.

### 8.3 While the server is down

What a device does ([sync-protocol.md](sync-protocol.md), [player-spec.md §6.2](player-spec.md#62-top-level-state-machine)): keeps playing the active deployment from its local cache, with no network needed; retries check-in with backoff; keeps proof-of-play events (up to 200,000, about 35 days) and uploads them when it reconnects; shows nothing different to the audience. Only a `403 device_revoked` makes it wipe. Nothing queued on the server is lost: new deployments and commands arrive at the next check-in.

### 8.4 Host settings and expected log lines

- The host carries `/etc/sysctl.d/90-signora-quic.conf` (`net.core.rmem_max` and `wmem_max` = 7500000), so `cloudflared` gets its QUIC UDP buffer ([infrastructure.md §10](infrastructure.md#host-setup-udp-buffers-for-cloudflared)). Rebuilt VM: create it again and run `sudo sysctl --system`. Check with `/usr/sbin/sysctl net.core.rmem_max` (`/usr/sbin` is not on the `signora` user's PATH over SSH).
- `cloudflared` logs `No ingress rules were defined in provided config`. That is expected: the tunnel is remotely managed, so the routes come from Cloudflare, not from a local file. Occasional `Serve tunnel error` / `no recent network activity` lines followed by a reconnect are normal QUIC churn.

## 9. External security check

Verifies spec §19 "Security" from outside the network: DNS and TLS, origin not reachable directly, device and app host split, health not public, CSP and HSTS ([infrastructure.md §9.1](infrastructure.md#91-external-security-check)). Run it after Cloudflare or network changes and before a go-live. It is read-only, except `--rate-limit`.

1. Open a GitHub Codespace (it is outside the house and the host's network) and install the tools:
   ```bash
   sudo apt-get update && sudo apt-get install -y dnsutils nmap     # curl and openssl are present
   ```
2. Run it with the public IPs of the site and the VM (look them up from the site network with `curl ifconfig.me`; only scan addresses you own):
   ```bash
   infrastructure/checks/external-check.sh --app app.example.com --device device.example.com \
     --origin-ip <site public IP> --origin-ip <VM public IP>
   ```
   With Cloudflare Access on the app host, the APP-* checks need a short-lived service token: create it and the Service Auth policy first ([infrastructure.md §5.3](infrastructure.md#53-access-dashboard-only-optional)), then export it in the Codespace shell (type the secret at a `read -s` prompt, so it stays out of the history) before running the script:
   ```bash
   export CF_ACCESS_CLIENT_ID=<id>.access; read -rs CF_ACCESS_CLIENT_SECRET; export CF_ACCESS_CLIENT_SECRET
   ```
   Delete the token in Zero Trust when the run is done (step 5). Optional: `--media-url '<expired presigned GET URL>'` (a media URL older than 15 minutes) and `--rate-limit`. The latter sends pairing requests until the app answers `429` and locks the Codespace's IP out for the printed `Retry-After`. A production player has no SSH, so take the URL from the dashboard: DevTools → Network on the Media page, a thumbnail request's redirect to the bucket (`X-Amz-Signature` in the query). It is signed the same way and lives 15 minutes, like a device's.

   The full port scan of an origin that drops packets takes about 1–4 minutes (1000 packets/s, 10-minute timeout; a timeout is a SKIP). The Codespace's `openssl` cannot offer TLS 1.0/1.1, so TLS-APP and TLS-DEV use `nmap --script ssl-enum-ciphers` instead.
3. Read the output: PASS, FAIL or SKIP per check, then each §19 Security item with its checks. It exits 1 on any FAIL. A FAIL `APP-ACCESS` means Cloudflare Access rejected the service token (`401`: unknown, expired or wrong secret; `403`: no Service Auth policy on the app allows it). A SKIP never counts as a pass: install the missing tool or pass the missing option. Without a service token and with Cloudflare Access on the app host, only `/healthz` is bypassed, so the SPA and API checks SKIP. Items marked `EVIDENCE ONLY` (revocation, audit) are not verified by the script.
4. Save the output in the ops log. Fix any FAIL, then rerun.
5. If you made a service token: delete it in Zero Trust → Access → Service auth, remove it from the policy, and close the Codespace shell (`unset CF_ACCESS_CLIENT_SECRET`).

## Gaps

Things a procedure needs that do not exist yet, or that nobody has run.

- **No alerting.** Nothing notifies on a failed backup, a full disk or thin pool, or an offline fleet. The external uptime check on `/healthz` is the only monitor ([infrastructure.md §9](infrastructure.md#9-observability)). Backups are checked by hand (2.1).
- **Tunnel token refresh** (3.1) and the Google secret steps (3.3) are written from the design, not yet followed; button names in the consoles may differ.
- **Data Protection key reset** (3.5) is untested.
- **No audit for platform admin changes** (7): by design (security.md REL-7), recorded by hand.
- **No remote way to see a pairing code** (5.2).
- **Cloudflare is configured by hand** (no Terraform yet): [infrastructure.md §5](infrastructure.md#5-cloudflare) is the record. After a change in the dashboard, update it in the same go.
- **The acceptance of #223** (each procedure followed once) is done during the M7 demo and corrected then.
