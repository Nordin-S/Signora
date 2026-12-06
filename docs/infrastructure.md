# Signora Infrastructure v1.0

Server-side runtime: containers, networks, secrets, configuration, Cloudflare, object storage, backups, and local development.

## 1. Environments

| Environment | Where | Ingress | Storage | IdP |
| --- | --- | --- | --- | --- |
| `dev` | Developer machine | `localhost` (API on host via `dotnet watch`, Vite dev server) | Local S3 container | `mock-oauth2-server` container |
| `staging` | Same shape as production, separate host or VM | Its own tunnel and hostnames (`app.staging.example.com`, `device.staging.example.com`) | Separate R2 bucket | Real IdP, separate client |
| `production` | A VM on a private hypervisor (or bare metal), Docker Engine + Compose v2. Admin goes over a VPN, and the tunnel runs inside the VM. | Cloudflare Tunnel only | R2 | Real IdP |

Production host minimums for hundreds of devices: 4 vCPU, 8 GB RAM, 100 GB SSD for PostgreSQL (proof-of-play dominates, database-schema.md §6), and 50 GB scratch for transcoding. Video transcoding is the main CPU consumer. One worker transcodes one file at a time by default.

## 2. Container topology

```mermaid
flowchart LR
  subgraph edge[network: edge]
    CFD[cloudflared]
    API[api :8080 public, :8081 health]
  end
  subgraph internal[network: internal, internal: true]
    PG[(postgres)]
    MIG[migrate - one-shot]
  end
  subgraph egress[network: egress]
    WK[worker]
  end
  CFD -->|http://api:8080| API
  API --> PG
  WK --> PG
  MIG --> PG
  API -.->|HTTPS| R2[(R2)]
  WK -.->|HTTPS| R2
  API -.->|HTTPS| IDP[OIDC provider]
```

`api` is on `internal` and `edge`, `worker` on `internal` and `egress`, `cloudflared` on `edge` only, and `postgres` and `migrate` on `internal` only.

- **No `ports:` in production compose.** The host publishes nothing. Only `cloudflared` dials out. CI fails when the file publishes a port.
- `internal` is `internal: true` and has no route to the internet. PostgreSQL sits only on it (OPS-2).
- `edge` holds only `cloudflared` and `api`, with a fixed private subnet (`SIGNORA_EDGE_SUBNET`, default `172.30.42.0/24`) and a fixed address for `cloudflared` in it (`SIGNORA_CLOUDFLARED_IP`, default `172.30.42.10`); change both in `.env` together if they clash with another network on the host. `cloudflared` reaches `api` on it, and `api` reaches R2 and the IdP through it. The client address header (`CF-Connecting-IP`) is trusted from `cloudflared`'s address alone, set as a /32 in `Signora__ForwardedHeaders__KnownNetworks__0` on `api`: the subnet also holds the bridge gateway, which is the host, so trusting the whole subnet would trust the host. The settings take effect with #192, which implements them.
- `worker` also joins `egress`, because it needs R2.
- Host firewall: default deny inbound. Admin SSH to the host goes over the VPN (or a separate Access-protected tunnel route), never a public port.

## 3. `docker-compose.yml` (production)

The file is `docker-compose.yml` at the repository root; read it there rather than a copy here. Its shape:

- `x-app` (api, worker) and `x-hardened` (every container the project builds or runs except `postgres`): `read_only`, `tmpfs: [/tmp]`, `no-new-privileges`, `cap_drop: [ALL]`, `json-file` log rotation. The three images run as the non-root `app` user, `cloudflared` as its own non-root user.
- The `api` keeps its ASP.NET Core Data Protection key ring in PostgreSQL (`data_protection_key`, database-schema.md §2.10), not on its read-only filesystem and not in a volume: sessions, OIDC login state and antiforgery tokens survive a restart or redeploy, and the nightly backup (§8) carries the ring. The keys are not encrypted at rest (security.md WEB-8, R11).
- Images: `signora-<name>:${SIGNORA_VERSION}`, local names built by `infrastructure/deploy/build.sh` (§4). `postgres` and `cloudflared` are pinned by version and digest. Bump them deliberately, with a PR.
- `api` has a health check on `/health/ready` (port 8081) and `cloudflared` starts after it is healthy. `worker` gets no OIDC client secret (it never signs anyone in).
- `worker` has no port, so its health check reads a file: a hosted service (`WorkerLiveness`) touches `/tmp/worker-alive` every 30 s (the first touch comes 30 s after start), but only while Hangfire's own server heartbeat (`hangfire.server`, written every 30 s) is at most 60 s old for both of this process's servers (`media` and `maintenance`, named per process). A stale or missing heartbeat, or a failed lookup, leaves the file alone. The compose check passes while the file is under 90 s old (`find -newermt`; the image has no curl), every 30 s, unhealthy after 3 failures, with a 60 s start period, so a normal start is healthy after about 30 to 60 s. A stuck Hangfire server therefore turns the worker unhealthy within about 4 minutes. `restart: unless-stopped` covers a crash, but Docker does not restart an unhealthy container: `docker compose ps` shows it: restart it with `docker compose restart worker`.
- `worker` runs under CPU and memory limits (`deploy.resources.limits`; security.md MEDIA-1) and keeps its scratch space in a named volume.
- Settings (host names, IdP, bucket) come from `.env` (`.env.production.example` lists them); secrets come from `secrets:`.


Notes:
- **Secrets** are files in `./secrets/` (git-ignored). Compose bind-mounts them with their host owner and mode, and the containers run as other users (`app`, `postgres`, `cloudflared`), so the directory is `0700` and the files are `0444`: only the deploy user can reach them on the host. `Signora.Core` reads every `*File` setting from its file at startup. For example, `Database__PasswordFile` is added to the connection string as `Password`. No secret ever sits in an environment variable, the tunnel token included: `cloudflared` reads it from its secret file. The tunnel token deserves the same care as the database password: whoever holds it can run a connector for the tunnel and answer device requests (security.md OPS-1). Check the tunnel's connector list after any suspected leak, and rotate the token.
- **Migrations** run once per deploy in `migrate`, an EF Core migration bundle (`efbundle`) image, as `signora_owner`. `api` and `worker` start only after it exits 0, and they run as `signora_app`, which cannot change the schema.
- `infrastructure/database/init/01-roles.sh` runs on the first database init only. It creates `signora_owner` and `signora_app` with passwords read from `/run/secrets/*`, creates the `signora` database owned by `signora_owner`, and creates the `hangfire` schema owned by `signora_app`. The worker installs and upgrades Hangfire's tables there at startup, and the API does the same on its first enqueue if it starts first (Hangfire.PostgreSql installs under a lock and is idempotent; database-schema.md §1). The end-to-end database (`signora_e2e`) gets the same schema from `apps/web/e2e/prepare.ts`. The first migration grants `signora_app` its table privileges.
- The `migrate` image is the EF Core bundle: `dotnet ef migrations bundle --project packages/shared/Signora.Core`, run as `efbundle --connection "<signora_owner connection string>"`. `infrastructure/docker/migrate-entrypoint.sh` reads the password from `MIGRATE_PASSWORD_FILE` and passes it to the bundle.

## 4. Images

| Image | Base | Contents |
| --- | --- | --- |
| `signora-api` | `mcr.microsoft.com/dotnet/aspnet:10.0` (Ubuntu 24.04) | Published `Signora.Api` + SPA build in `wwwroot`. Runs as the non-root `app` user. |
| `signora-worker` | `mcr.microsoft.com/dotnet/runtime:10.0` (Ubuntu 24.04) + `ffmpeg`, `libvips-tools` | Published `Signora.Worker`. Build-time check: `ffmpeg -filters` includes `zscale` (HDR tonemapping) and `vips --version` ≥ 8.15. |
| `signora-migrate` | `mcr.microsoft.com/dotnet/runtime-deps:10.0` | Self-contained `efbundle` + entrypoint script |

The Dockerfiles are `infrastructure/docker/{api,worker,migrate}.Dockerfile`. Base images are pinned by version and digest (the `10.0.x` runtime tags match the SDK image's). The SDK image is newer than `global.json`'s `10.0.1xx` band, which Microsoft no longer publishes, so the Dockerfiles relax the roll-forward to `latestFeature` inside the build. The worker's build fails when the distribution's `ffmpeg` and `libvips` fall short of the checks in the table.

The api image clears `ASPNETCORE_HTTP_PORTS` (`ENV ASPNETCORE_HTTP_PORTS=`): the aspnet base image sets it to 8080, while `appsettings.json` `Urls` binds 8080 and 8081, and Kestrel would log "Overriding HTTP_PORTS" at every start. The worker has no Kestrel and never logged it.

**Images are built on the production host** from a `v*` tag, with no registry and no image build in GitHub Actions (blueprint D30): `infrastructure/deploy/build.sh vX.Y.Z` refuses a tag that is not `v*`, a checkout that is not at the tag and a dirty tree, builds from `git archive` of the tag, and tags each image `vX.Y.Z` and with the commit SHA. Production pins `SIGNORA_VERSION`. CI checks only that `docker-compose.yml` is valid; a build check on the self-hosted runner could be added later.

### 4.1 Media pipeline (worker job `ProcessMediaAsset`)

0. **Untrusted input** (security.md MEDIA-1). Every `ffprobe` and `ffmpeg` call on an original gets `-protocol_whitelist file -format_whitelist mov` before its `-i` (the MP4/MOV demuxer, the only allowed video container), so playlist formats such as HLS or concat cannot read other files or reach the network. Images are opened only with the JPEG, PNG and WebP loaders: the file's signature is checked before libvips sees it, `vipsheader` must report `jpegload`, `pngload` or `webpload`, and every external run gets `VIPS_BLOCK_UNTRUSTED=1` in its environment. Arguments are passed as a list (no shell), and paths are always the job's own scratch files, never upload names. The worker container has CPU and memory limits, and every external run has a timeout: 60 s for `ffprobe` and `vipsheader`, 2 minutes for an image conversion, and 8× the source duration plus 10 minutes for a transcode. The M2 benchmark (#85) transcoded a 59.9 s 4K60 HDR10+ HEVC source in 4 min 47 s, about 4.8× its duration, on a 12-core desktop; 8× leaves room for slower hosts and for the 30-minute maximum. A timeout fails the asset with `failure_code=processing_timeout` and is not retried; `reprocess` runs it again.
1. Download the original to `/scratch/<assetId>/<runId>/` (a directory per run, so a duplicate run never deletes another's files) and check its length against `size_bytes` (MEDIA-6). Probe it: `ffprobe -v error -show_streams -show_format -of json` for video, `vipsheader -a` for images. Store a trimmed `probe`, on failure too once there is one.
2. Validate: allowed container/codec readable; video duration ≤ `Media:MaxVideoSeconds` (default 1800), checked against the container's claim and again against the rendition, which the transcode stops one second past the limit (`-t`), so an understated duration cannot make it run on; image ≤ 100 MP; at least one video stream for `kind=video`. Failures set `status=failed` with a `failure_code` (below). Validation failures are not retried. Network-side storage errors and transient database errors get 3 retries with backoff (5 s, 30 s, 2 min) inside the job; storage that stays unreachable fails the asset with `storage_error`. Local disk errors (a full scratch volume) are `internal_error`. Hangfire itself does not retry the job. The asset leaves `processing` with every outcome the database can record; only a database that stays down through the retries leaves it `processing` (the Hangfire job shows as failed), and `reprocess` recovers it (api-spec.md §4.3). A run that finds its asset deleted or no longer `processing` (a duplicate) does nothing.

   A failed **reprocess** of an asset that was `ready` sets `failed` with its `failure_code` but keeps the earlier `media_rendition` row, `thumbnail_key` and `processed_at`: deployed manifests snapshot that rendition, and the thumbnail still shows the asset.
3. Checksum the original (streaming SHA-256).
4. Produce the rendition:
   - **Video → `h264_1080p30`.** The box is 1920×1080 for landscape sources and 1080×1920 for portrait (after the rotation side-data is applied). There is no upscaling. Frame rate: keep it if ≤ 30, halve it if 50/60, else cap at 30. HDR (`smpte2084`/`arib-std-b67`) is tonemapped to BT.709 SDR. Interlaced sources are deinterlaced (`bwdif`).
     ```
     ffmpeg -hide_banner -nostdin -y -protocol_whitelist file -format_whitelist mov -i in \
       -map 0:V:0 -map 0:a:0? -map_metadata -1 -map_chapters -1 \
       -vf "[hdr:zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv,]
            [interlaced:bwdif,]scale='min(BOXW,iw)':'min(BOXH,ih)':force_original_aspect_ratio=decrease:force_divisible_by=2,
            fps=RATE,format=yuv420p" \
       -c:v libx264 -preset medium -profile:v high -level:v 4.1 -crf 20 -maxrate 12M -bufsize 24M -g RATE*2 \
       -c:a aac -b:a 128k -ar 48000 -ac 2 \
       -movflags +faststart -t MAX+1 out.mp4
     ```
     (Bracketed filter parts are included only when they apply. `0:V` skips attached pictures (cover art), as the probe does. `MAX` is `Media:MaxVideoSeconds`. The job adds `-v error`, so a long transcode prints no progress.)
   - **Image → `image_1080p`.** `vips thumbnail in out.jpg[Q=88,strip,optimize_coding] 1920 --height 1080 --size down` for landscape, with the box swapped for portrait. EXIF orientation is applied automatically. Sources with alpha produce PNG (`[compression=6,strip]`) instead.
   - **Thumbnail.** 480 px wide WebP (never enlarged), made from the rendition, so it is already upright and tonemapped: `vips thumbnail rendition thumb.webp[strip] 480 --height 1920 --size down`. For video, the rendition's frame at `min(1 s, duration/2)`, taken with `ffmpeg -ss T … -frames:v 1 frame.png`.
5. Hash the outputs. Upload to `renditions/<org>/<sha256>.<ext>` and `thumbnails/<org>/<assetId>.webp`. Upsert `media_rendition`, then set `status=ready` and `processed_at`, in one transaction and only while the asset is still `processing`. When it no longer is: if it was deleted meanwhile, nothing is recorded, its new thumbnail object is deleted, and so is the new rendition object unless a `media_rendition` row still names that checksum; if a concurrent run finished it, both runs' objects are the same output and stay. The previous rendition object of a reprocess stays (database-schema.md §4.3).
6. Delete the run's scratch directory in a `finally` block (and `/scratch/<assetId>/` once empty).

`failure_code` values: `original_missing` (no object at `storage_key`), `size_mismatch` (the downloaded original is not `size_bytes` long: the object was replaced after `complete`, security.md MEDIA-6), `unsupported_format` (not MP4/MOV, or not JPEG/PNG/WebP), `unsupported_codec`, `no_video_stream`, `too_long`, `too_large` (over 100 MP), `corrupt` (the decoder gave up), `processing_timeout`, `storage_error` (retries exhausted; `reprocess` runs it again) and `internal_error` (a bug, local disk, or the database; the Hangfire job shows as failed). `failure_message` is a short sentence for the dashboard; tool output goes only to the worker log.

The worker runs one Hangfire server per queue (`media`; `maintenance` together with `default`), so media work never delays maintenance, with Hangfire.PostgreSql's sliding invisibility timeout: a transcode can outlast the fixed 30-minute timeout, after which the job would be fetched again.

After step 5 the job queues the rotations the organization uses today: each distinct rotation other than 0 among the organization's devices that are not revoked (a query through the tenant filter, with the job's `TenantContext` set to the asset's organization), queued as in database-schema.md §2.6.1 (§4.2). The asset is `ready` once its rotation-0 rendition exists; a rotated rendition that fails never fails the asset.

### 4.2 Rotated renditions (D26)

The device never rotates media, so a device with `rotation` 90, 180 or 270 plays renditions turned clockwise by that angle (player-spec.md §7.4 has the convention). Each is made from the **rotation-0 rendition** (not the original), so it is a fixed function of that rendition's checksum: a deployment resolves to the same files for every rotation, before and after a reprocess, and the transcode is a quick 1080p one. Video keeps §4.1 step 4's encoder settings, with `RATE` taken from the base rendition's frame rate and `-c:a copy` for the audio, but no scaling, frame-rate or HDR filters. Images keep `image_1080p`'s output options (`[Q=88,strip,optimize_coding]`, or the PNG options for alpha). One operation is added:

| Rotation | Video (`-vf`) | Image |
| --- | --- | --- |
| 90 | `transpose=clock,format=yuv420p` | `vips rot … d90` |
| 180 | `hflip,vflip,format=yuv420p` | `vips rot … d180` |
| 270 | `transpose=cclock,format=yuv420p` | `vips rot … d270` |

A landscape video's 90° rendition is a 1080×1920 file, which the Pi 4 decodes on its zero-copy path without drops (spike S2, `player/spike/results/pi4/S2-prerotated.json`). The renderer's fit needs no change: fitting a rotated file into the landscape output gives the same picture as fitting the original into the rotated screen.

**Queue.** `rotated_rendition` rows are the queue (database-schema.md §2.4). They are queued (the upsert in database-schema.md §2.6.1) in the same transaction as their cause:
- `ProcessMediaAsset`, for the rotations in use (§4.1);
- an assignment (deploy, redeploy, or a display change that re-resolves the open deployment) whose device rotation lacks renditions; it also writes `device_pending_assignment` (database-schema.md §2.6.1);
- a change of `organization.fallback_asset_id`, for every rotation in use. A device whose rotation is not in use then (created or turned later) has none until an assignment for it queues the fallback's rendition along with the items.

**`ProcessRotations`** (queue `media`) is enqueued after each of those commits and by **`ScheduleRotations`**, a cheap recurring job on `maintenance` that runs every minute, requeues expired claims (below) and enqueues one when rows are queued. At most one `ProcessRotations` job is waiting or running at any time: every enqueue goes through one guard (`RotationScheduling`), which keeps the last job's id in a Hangfire hash and, under a Hangfire distributed lock, enqueues only when that job is neither enqueued nor processing. A run handles at most one row and, while rows are still queued, enqueues its successor last (its own processing state does not count), behind the uploads (`ProcessMediaAsset`) enqueued meanwhile, so uploads interleave with a rotation backlog instead of waiting behind it. A row queued just as a run ends without a successor waits for the next tick, at most a minute. Concurrent runs would still be safe, since `SKIP LOCKED` and the claim guard on every write keep them apart, so the job needs no `DisableConcurrentExecution`. It claims the oldest `queued` row in a short transaction (`FOR UPDATE SKIP LOCKED`, set `processing`, `claimed_at` (read once the row is locked), `attempts + 1`), renders and uploads outside any transaction to `renditions/<org>/<sha256>.<ext>`, then marks the row `ready`, or `failed` with a `failure_code` (timeouts as in §4.1: 8× the duration plus 10 minutes for video, 2 minutes for images). A `processing` row whose claim is older than its timeout plus a margin goes back to `queued`, or to `failed` (`worker_crashed`) after its third claim. Such a row means a dead worker. The margin is 5 minutes plus the storage retries of the download and the upload (2 × 2 min 35 s). A worker that shuts down mid-render puts its row back to `queued` (`claimed_at` cleared, `attempts − 1`, guarded by its claim), so a deploy spends no claim. A row whose base rendition object is gone fails with `base_missing`, as does one whose organization has no rendition with that checksum; other failures take §4.1's codes (`corrupt`, `storage_error` after the same retries, `internal_error`). The base rendition is the worker's own output but is opened with §4.1 step 0's hardening all the same. A run that finds its claim gone when it finishes (requeued after expiry, or purged) records nothing; if the row is gone, it deletes its object unless a rendition row names that checksum. Then, on every run that claimed a row, and on every `ScheduleRotations` tick, it resolves pending assignments (database-schema.md §2.6.1 has the locking): each `preparing` row whose renditions are all `ready` is assigned like a deploy and deleted; one with a `failed` rendition becomes `failed`. A new cause for a failed rendition (a reprocess, deploy, redeploy or display change) queues it again and puts the pending row back to `preparing`: a deploy or display change replaces the row (so it starts `preparing`), and for any other cause the resolver does it, since it scans `failed` rows too and returns one to `preparing` when none of its renditions is failed any more. A rendition row that is missing altogether is queued by the resolver. The resolver runs each row in its own context and transaction, so one row that errors is logged and does not stop the others. These scans span organizations, so they live in `Signora.Core/CrossTenant/`; the work on each row runs under that row's `TenantContext`.

Hangfire queues are `media` (worker count 1, configurable) and `maintenance` (worker count 1).

## 5. Cloudflare

### 5.1 DNS and Tunnel

The tunnel is a **remotely managed tunnel** named `signora-prod`. Its routes, like the zone settings and rules below, are set in the Cloudflare dashboard (or its API). Terraform (`infrastructure/cloudflare/`) is deferred: one install with a handful of rules does not need it yet, and this section is the record of what is configured.

| Public hostname | Path | Service | Origin settings |
| --- | --- | --- | --- |
| `app.example.com` | — | `http://api:8080` | defaults (Host header preserved) |
| `device.example.com` | — | `http://api:8080` | defaults |
| catch-all | — | `http_status:404` | — |

The equivalent locally managed config, for reference and for testing:

```yaml
tunnel: signora-prod
ingress:
  - hostname: app.example.com
    service: http://api:8080
  - hostname: device.example.com
    service: http://api:8080
  - service: http_status:404
```

The DNS records are proxied CNAMEs to `<tunnel-id>.cfargotunnel.com`, created automatically by the public-hostname routes.

### 5.2 Zone settings

| Setting | Value | Why |
| --- | --- | --- |
| SSL/TLS | Edge certificates, min TLS 1.2, Always Use HTTPS on | |
| HSTS | Zone-wide HSTS **off**; a Response Header Transform Rule sets `Strict-Transport-Security: max-age=15552000` (6 months, no `includeSubDomains`, no preload) when `http.host eq "app.example.com"` | The zone setting applies to every hostname of the zone, and the zone may hold other sites. The device host needs no HSTS (the agent only speaks HTTPS) |
| Bot Fight Mode | **Off** | On Free/Pro plans it is zone-wide and cannot be skipped per hostname. It would challenge the Python agent. |
| Browser Integrity Check | Off for `device.example.com`: Configuration Rule `http.host eq "device.example.com"` with Browser Integrity Check off and Automatic HTTPS Rewrites off | The agent is not a browser |
| Challenges | No rule may challenge `device.example.com` (the WAF rules in §5.4 only block) | Devices cannot solve challenges. Configuration Rules no longer offer a Security Level setting (seen 2026-12), so there is nothing else to turn off |
| Caching | Default. `/api/*` and `/device/*` are dynamic (no cache). SPA assets are cached by extension. | |
| Compression | Default; no rule needed for `device.example.com` | Device responses carry `Cache-Control: no-transform`, which Cloudflare honours. Before #165, Cloudflare compressed the manifest and weakened its ETag, and devices refused it; the #149 demo needed a Compression Rule as a stopgap. |
| Max upload | Proxied bodies are limited to 100 MB (Free/Pro) | That is why media uploads go straight to R2 (D3), and device logs are capped at 10 MiB |

### 5.3 Access (dashboard only, optional)

- Self-hosted Access application on `app.example.com`, with a policy allowing the organization's IdP group, email domain or listed emails. Session 24 h. With a single login method, turn on instant auth (auto-redirect to the IdP), so users skip the Access login page.
- A separate self-hosted application on `app.example.com/healthz` with a **Bypass** policy for everyone, for external uptime checks. The more specific path wins over the application above.
- Access login methods are set in Zero Trust → Settings → Authentication. With Google as the app's IdP (§7), add Google there too, with **its own** OAuth client whose redirect URI is `https://<team>.cloudflareaccess.com/cdn-cgi/access/callback`; do not reuse the app's client.
- **Never** put `device.example.com` behind interactive Access. If a future Access policy is required there, devices must present a service token (`CF-Access-Client-Id`/`Secret`) *in addition to* their device token. That is not needed in the MVP.
- **Service token for the external check** (§9.1): Zero Trust → Access → Service auth → *Create service token* with the shortest duration offered (revoke it right after the run in any case), and add a policy of action **Service Auth** (not Allow) to the dashboard application that includes that token. The check sends it to the app host only (`CF-Access-Client-Id`/`CF-Access-Client-Secret`), from the environment. After the run, delete the token (Service auth → the token → Delete) and remove it from the policy; the secret is shown once and is not stored anywhere else. It never goes to `device.example.com` or an origin IP.
- With Access enabled, users authenticate twice (Access, then app OIDC) unless both use the same IdP with SSO. Configure the same IdP for both.

### 5.4 WAF

| Rule | Expression (summary) | Action |
| --- | --- | --- |
| Device host is device-only | `http.host eq "device.example.com" and not starts_with(http.request.uri.path, "/device/v1/")` | Block |
| App host never serves device API | `http.host eq "app.example.com" and starts_with(http.request.uri.path, "/device/")` | Block |
| Pairing/challenge rate limit | `http.request.uri.path in {"/device/v1/pairing" "/device/v1/token/challenge"}`, per IP (and colo), 100 req / 10 s | Block 10 s |

These duplicate the app's own checks (api-spec.md §7) as an outer layer. The app stays correct without them.

The first two are custom rules; the third is a rate limiting rule. On the Free plan a rate limiting rule can match only the URI path (no host, so it applies to every hostname of the zone; the app host already blocks `/device/` by the second rule), the period is 10 s and the block lasts 10 s. A paid plan allows the host condition and a longer block. The app's own per-IP limit (api-spec.md §7) is the one that matters; this rule only sheds floods before they reach the tunnel. `infrastructure/checks/external-check.sh --rate-limit` exercises the app's limit (§9.1).

## 6. Object storage (R2)

| Item | Value |
| --- | --- |
| Bucket | `signora-media` (staging: `signora-media-staging`). Public access **off**, `r2.dev` **off**, no custom domain in the MVP. |
| Location | Jurisdiction or location hint chosen at creation (e.g. EU jurisdiction for EU customers). It cannot be changed later. |
| Endpoint | `https://<account-id>.r2.cloudflarestorage.com` (S3 API). Presigned URLs work only on this endpoint. |
| Credentials | One R2 API token, **Object Read & Write**, scoped to this bucket only |
| SDK settings | `AWSSDK.S3` 4.x in `Signora.Core.Storage.ObjectStorage`: `ServiceURL` = endpoint, `AuthenticationRegion = "auto"`, `ForcePathStyle = true`, and `RequestChecksumCalculation`/`ResponseChecksumValidation` = `WHEN_REQUIRED` (SDK 4.x adds CRC checksums to every request by default). Server-side uploads set `DisablePayloadSigning` over HTTPS, because R2 does not support the streaming SigV4 payload signature; over plain HTTP (dev Garage) the SDK signs the payload in chunks. |

Key layout:

```
originals/<orgId>/<assetId>                 uploaded files (kept for re-processing)
renditions/<orgId>/<sha256>.<ext>           device-facing files
thumbnails/<orgId>/<assetId>.webp
logs/<orgId>/<deviceId>/<logId>.jsonl.gz    device log bundles
releases/<releaseId>/signora-player-<version>-linux-aarch64.tar.zst
```

CORS, so the browser can upload directly:

```json
[
  {
    "AllowedOrigins": ["https://app.example.com"],
    "AllowedMethods": ["PUT"],
    "AllowedHeaders": ["content-type"],
    "ExposeHeaders": ["ETag"],
    "MaxAgeSeconds": 3600
  }
]
```

`GET`s for previews and thumbnails are plain `<img>`/`<video>` loads of presigned URLs and need no CORS.

Lifecycle rules: `logs/` expires after 30 days; incomplete multipart uploads abort after 1 day (defensive, since MVP uploads are single-PUT).

Presigned URL lifetimes: device media 15 min; dashboard previews and thumbnails 15 min; upload PUT 1 h; release download 15 min; log download 5 min.

### 6.1 Fully self-hosted storage

The code depends only on the S3 API (presign GET/PUT, HEAD, GET, PUT, DELETE). For a fully self-hosted deployment, swap the endpoint, credentials and `ForcePathStyle`. Two caveats:
- Browsers and devices must reach the store's presigned URLs directly. If it is exposed through Cloudflare Tunnel (e.g. `media.example.com`), the 100 MB proxied upload limit applies to dashboard uploads on Free/Pro plans.
- If it is exposed through a Cloudflare-proxied hostname (a tunnel), add a Cache Rule that bypasses the cache for that hostname. Otherwise Cloudflare answers the first `HEAD` of every object whose key has a file extension (`….tar.zst`, `….mp4`) with `403` and an S3 error body (#215, reproduced against the dev Garage behind a tunnel; the origin is fine when reached directly, and the second `HEAD`, or a `GET` first, succeeds). No SDK setting changes this. The API answers that 403 as a generic `500 internal_error` (a 403 from the store is not a transient failure, api-spec.md §5), so until the rule exists the user sees the generic error once and a second click works; the Cache Rule removes it. The R2 S3 endpoint (`<account>.r2.cloudflarestorage.com`) is not a proxied zone hostname and is expected not to be affected (checked on production 2026-12-03: the first `HEAD` of a new key with an extension succeeded, so R2 needs no Cache Rule).
- **Use Garage, not MinIO** (blueprint D25). MinIO stopped publishing community binaries and images in October 2025, put the community edition into maintenance mode in December 2025, and archived the repository in 2026. Garage (AGPL-3.0, Rust) is what local development runs (§11), so the code is exercised against it. SeaweedFS is another option. The choice is deployment-only, with no code change.
- Garage settings that matter for Signora: set `s3_region = "auto"`, so the S3 client config matches R2. Set the bucket CORS through the S3 API (`PutBucketCors`), because the `garage` CLI has no CORS command. Garage access keys look like `GK` + 24 hex characters.

## 7. Configuration reference

Settings are environment variables (`__` separates sections). Defaults are shown. `Signora__Hosts__*` are required outside Development: the API refuses to start without them.

| Key | Example / default | Used by |
| --- | --- | --- |
| `Signora__Hosts__App` | `app.example.com` | api (RequireHost, cookie, CORS-free same origin) |
| `Signora__Hosts__Device` | `device.example.com` | api |
| `Signora__ForwardedHeaders__Header` | `CF-Connecting-IP` | api (the request header that carries the client IP) |
| `Signora__ForwardedHeaders__KnownNetworks__0` | `172.30.42.10/32` | api (CIDRs of proxies whose header is trusted; indexed list, `__1`, ...). Unset or empty: the header is ignored and the connection address is the client IP, as in Development. The production compose trusts only `cloudflared`'s static address on the `edge` network, as a /32 (`${SIGNORA_CLOUDFLARED_IP:-172.30.42.10}/32`), not the whole subnet, which also holds the bridge gateway (the host). Outside Development the API logs a warning at startup when the list is empty; behind another proxy, list its network (api-spec.md §2, security.md NET-1) |
| `Signora__RateLimits__AuthPerMinute` | `30` | api (`/auth/*` per client IP, api-spec.md §7; Development only, ignored elsewhere, where it is always 30: the end-to-end tests raise it; must be a positive integer or startup fails) |
| `Signora__RateLimits__ApiPerMinute` | `600` | api (`/api/v1/*` per user, api-spec.md §7; Development only, ignored elsewhere, where it is always 600: the end-to-end tests raise it; must be a positive integer or startup fails) |
| `Signora__PublicAppUrl` | `https://app.example.com` | api (OIDC `redirect_uri` and post-logout redirect; required, https outside Development) |
| `Signora__Player__CheckInIntervalSeconds` | `30` | api (check-in `config`; also `InventoryIntervalSeconds` `900`, `PlaybackUploadIntervalSeconds` `300`) |
| `Bootstrap__OrganizationName` | `Example AB` | api (first start only) |
| `Bootstrap__OwnerEmail` | `owner@example.com` | api (first start only; this user also becomes platform admin, §10) |
| `Oidc__Authority` | `https://auth.example.com/application/o/signora/` (Authentik) or `https://accounts.google.com` (Google) | api |
| `Oidc__ClientId` | `signora-dashboard` | api |
| `Oidc__ClientSecretFile` | `/run/secrets/oidc_client_secret` | api (required outside Development; without it in Development the dashboard is a public client with PKCE only) |
| `Storage__ServiceUrl` | `https://<account>.r2.cloudflarestorage.com` | api, worker |
| `Storage__Bucket` | `signora-media` | api, worker |
| `Storage__AccessKeyId` | — | api, worker |
| `Storage__SecretAccessKeyFile` | `/run/secrets/storage_secret_key` | api, worker (a relative path is resolved against the app's content root; Development uses the committed dev key) |
| `Storage__ForcePathStyle` | `true` | api, worker |
| `Media__MaxUploadBytes` | `2147483648` | api |
| `Media__MaxVideoSeconds` | `1800` | worker |
| `Media__ScratchPath` | `/scratch` | worker |
| `Media__WorkerCount` | `1` | worker (Hangfire workers on the `media` queue) |
| `Device__CheckInIntervalSeconds` | `30` | api (sent in check-in `config`) |
| `Device__InventoryIntervalSeconds` | `900` | api |
| `Device__PlaybackUploadIntervalSeconds` | `300` | api |
| `Device__OnlineThresholdSeconds` | `90` | api |
| `Device__PairingCodeLifetimeMinutes` | `15` | api |
| `Device__AccessTokenLifetimeMinutes` | `15` | api |
| `Retention__HeartbeatDays` | `30` | worker |
| `Retention__PlaybackMonths` | `13` | worker |

**IdP client registration** (one confidential client for the dashboard, e.g. an Authentik OAuth2/OpenID provider):
- Redirect URI `<PublicAppUrl>/auth/callback`. Post-logout redirect URI `<PublicAppUrl>/signed-out`.
- Authorization code flow with PKCE (`S256`). Scopes `openid profile email`.
- The ID token must carry `email` and `email_verified`, because the API does not call the userinfo endpoint. In Authentik, enable "Include claims in id_token". An email the IdP does not mark verified never binds a pre-created user (database-schema.md §2.1).

**Google** (the first production install): in Google Cloud → APIs & Services, an OAuth consent screen of type **External**, published (in "Testing" only listed test users can sign in), with the scopes `openid`, `email` and `profile` only (non-sensitive, so no verification review), and an OAuth client of type **Web application** with the redirect URI above. Google puts `email` and `email_verified` in the ID token for the `email` scope. Google has no end-session endpoint, so signing out ends the Signora session only: the Google session (and the Access session, §5.3) stays, and the next sign-in may not ask for a password. Who may sign in is decided by Signora's own users (database-schema.md §2.1), not by the consent screen.

## 8. Backups and recovery

| What | How | Retention |
| --- | --- | --- |
| PostgreSQL | Nightly `pg_dump -Fc` by a systemd timer on the host (`infrastructure/backup/`), encrypted with `age` to a public recipient, uploaded to a **separate** bucket `signora-backups`, which bucket lock rules keep from being deleted or overwritten | 30 daily, 12 monthly (lock + lifecycle rules) |
| Originals | Live in R2 (11 nines durability). Renditions and thumbnails can be regenerated with `reprocess`. | — |
| Secrets, `.env`, compose | Password manager / ops vault | — |

The dump covers everything the server needs in PostgreSQL, including the ASP.NET Core Data Protection key ring (the `data_protection_key` table), so no file outside the database has to be backed up for the app to come back.

### 8.1 How the backup works

`infrastructure/backup/backup.sh` (run by `signora-backup.timer`, daily 02:30 UTC plus up to 15 min random delay, `Persistent=true` so a run missed while the host was off happens at boot):

1. `docker compose exec -T postgres pg_dump -Fc` as the `postgres` superuser over the container's local socket. `signora_owner` cannot read the `hangfire` schema (owned by `signora_app`), and the dump must be complete.
2. The stream goes through `age -r <recipient>` into a staging file in `/var/lib/signora-backup/` (mode 0700). Only ciphertext touches the disk.
3. Only if `pg_dump` succeeded (the script uses `pipefail`), the file is uploaded with `aws s3 cp` to `daily/signora-<UTC timestamp>.dump.age`, and the first successful backup of each UTC month (a `monthly-YYYY-MM` marker in the state directory) also to `monthly/`. A failed dump leaves nothing in the bucket, because a truncated object could not be removed during its lock period. The script only issues PutObject (multipart for big dumps): no list, head, get or delete. Before dumping it waits up to 5 min for postgres to be ready.
4. On success it writes `/var/lib/signora-backup/last-success`. On any failure the script exits non-zero. The unit retries after 15 min (`Restart=on-failure`, at most 3 starts in 3 h) and stays `failed` once the retries are used up, so it shows in `systemctl --failed`.

Host setup (once):

```bash
apt install age awscli          # Debian 13 packages both; the AWS CLI must be v2 (the dev stack tests 2.40)
age-keygen -o signora-backup.key   # on the OWNER's machine, not on the host; keep it offline (password manager + paper copy)
install -d -m 0700 /etc/signora
install -m 0600 /opt/signora/infrastructure/backup/backup.env.example /etc/signora/backup.env   # edit: endpoint, bucket, token, the age1... public recipient
cp /opt/signora/infrastructure/backup/signora-backup.{service,timer} /etc/systemd/system/       # edit the /opt/signora path if the clone is elsewhere
systemctl daemon-reload && systemctl enable --now signora-backup.timer
systemctl start signora-backup.service && journalctl -u signora-backup.service -n 20   # first run by hand
```

`/etc/signora/backup.env` (owned by root, mode 0600 or 0400; the script refuses anything else) holds the bucket token and the **public** recipient. The private age identity does not stay on the host: it is copied there only for a restore or drill and removed afterwards with `shred -u` (the scripts remind you). Losing it makes every backup unreadable, so keep two copies offline. Without it nobody, not even someone with the bucket, can read a dump (OPS-3).

Bucket and token (R2, created in #222): bucket `signora-backups`, separate from `signora-media`, with its own API token. R2 has no write-only token: bucket-scoped tokens are Object Read & Write or Object Read only, so the host gets **Object Read & Write scoped to `signora-backups` only**, and deletion is prevented by **bucket lock rules**: prefix `daily/` locked for 30 days and `monthly/` for 366 days. Lifecycle rules (R2 dashboard → bucket → Settings) expire `daily/` after 30 days and `monthly/` after 366 days, so the lock never outlasts the expiry. What a host compromise can do: list and download the ciphertext (useless without the offline identity) and add objects; it cannot delete or overwrite a locked object during its lock period. It could still fill the bucket with junk (cost, not loss) and, after the lock, nothing more than the lifecycle rule does anyway. Garage (dev) implements neither lifecycle nor lock rules, so a Garage bucket keeps everything; its "write" key permission includes delete, so the delete check is R2 only (#222: a delete of a locked object is refused).

Checking that backups are current (the timer's own record is enough; no bucket access needed): `systemctl list-timers signora-backup.timer` (next and last run), `systemctl --failed` (the unit is listed after a failed run), `journalctl -u signora-backup.service -n 20`, and `cat /var/lib/signora-backup/last-success` (timestamp, object name and size of the last upload). The bucket token can also `aws s3 ls s3://signora-backups/daily/ --endpoint-url <endpoint>`.

### 8.2 Restoring and the restore drill

`infrastructure/backup/restore.sh <object-key> <age-identity> [project] [database]` downloads the object, decrypts it, creates the database (owned by `signora_owner`; it refuses an existing one) and `pg_restore`s into it as the superuser, so owners and grants come back as dumped. Run it on the host (it drives the host's compose project). The owner supplies a **read** credential at restore time as environment variables (it is not stored on the host; the host's own token would also work), and copies the age identity onto the host for the run only:

```bash
export AWS_ACCESS_KEY_ID=... AWS_SECRET_ACCESS_KEY=... BACKUP_ENDPOINT=https://<account-id>.r2.cloudflarestorage.com BACKUP_BUCKET=signora-backups
aws s3 ls s3://signora-backups/daily/ --endpoint-url "$BACKUP_ENDPOINT"     # pick an object; needs AWS_DEFAULT_REGION=auto
```

**Drill** (each quarter, and before go-live; needs `age`, `aws` and the identity on the host. Copy the identity to a root-only file such as `/root/signora-backup.key` (`install -m 0600`), run, then `shred -u` it):

1. Run a backup right before (`systemctl start signora-backup.service`) so the live counts can match.
2. `infrastructure/backup/restore-drill.sh daily/signora-<timestamp>.dump.age /root/signora-backup.key`. It starts a throwaway compose project `signora-restoretest` (own volume, no published ports, never `signora-dev` or the live project), restores into it, compares row counts per table between the live database (`SOURCE_PROJECT`, default `signora`) and the restored one (the `hangfire` schema is skipped) with `compare-counts.sh`, and removes the project (`KEEP=1` keeps it for a look). Tables written continuously may have fewer rows restored than live, the rows added since the dump: `audit_log`, `device_heartbeat`, `device_log_upload` and the `playback_event` partitions; `device_access_token`, `device_auth_challenge` and `device_pairing` (pruned by the worker) may differ either way. Every difference is printed with its size. Anything else differing, a continuous table with more rows restored than live, or a table on one side only fails the drill (exit 1). `infrastructure/backup/test-compare-counts.sh` shows both outcomes with canned counts.
3. Optional, the full check: start the api and worker against the restored database in staging and confirm that devices reconnect.
4. `shred -u /root/signora-backup.key`, then write the date and result in the ops log.

**Disaster restore** (the live database is lost or corrupt): stop `api` and `worker` (`docker compose stop api worker`), `DROP DATABASE signora` in the live postgres (as `postgres`), run `infrastructure/backup/restore.sh <key> <identity> signora signora` (a failed restore drops the half-filled database again), `shred -u` the identity, then `docker compose up -d`. If the whole host is lost, first redeploy per §10 with the saved `secrets/` and `.env` (a fresh `postgres` volume creates the roles and an empty `signora`, which the step above drops), then restore.

Devices have no server state to lose: if the database is lost entirely, they keep playing, and they are re-paired after a rebuild.

Recovery point and time objectives for the MVP: RPO 24 h, RTO 4 h. Screens are unaffected by server outages (offline-first), which is what makes these generous targets acceptable.

## 9. Observability

- **Logs:** JSON to stdout, via Docker `json-file` with rotation. Read with `docker compose logs`. Every request log carries `traceId`, `organizationId` and `deviceId` (device API). Shipping logs elsewhere is a later decision.
- **Health:** `/health/ready` on 8081 inside the network; `/healthz` publicly for an external uptime monitor (for example a free monitoring service pinging `https://app.example.com/healthz` every minute). `worker` has a compose health check (§3): `docker compose ps` shows it `healthy`, and `unhealthy` when no Hangfire server heartbeat is fresh (runbook 4.6).
- **Device fleet:** the dashboard is the monitoring tool (statuses, alerts, desired vs reported). Server-side metrics (Prometheus or OpenTelemetry) are deferred until there is a measured need.

### 9.1 External security check

`infrastructure/checks/external-check.sh` verifies spec §19 "Security" from outside the network (security.md §7, M7: OPS-1, OPS-2, WEB-3, PAIR-7). It needs `curl`, `openssl`, `dig` and, for the origin scan, `nmap`; a check whose tool is missing prints SKIP with the reason, never PASS. It is read-only, except `--rate-limit`, which sends pairing requests until the app answers `429` (empty bodies, so nothing is stored; the API audits one `device.pairing_rejected` row) and locks the caller's IP out for the `Retry-After` it prints. The expected statuses sit at the top of the script (`403` for a WAF block, `401` without a session or token, `404` for `/health/*` on the public host).

Run it from a GitHub Codespace, which is outside the house and the host:

```bash
sudo apt-get update && sudo apt-get install -y dnsutils nmap   # curl and openssl are present
infrastructure/checks/external-check.sh --app app.example.com --device device.example.com \
  --origin-ip <house public IP> [--origin-ip <VM public IP>] \
  [--media-url '<expired presigned GET URL>'] [--rate-limit]
```

The output lists PASS, FAIL or SKIP per check, then every §19 Security item with its check results and the evidence elsewhere (test names, docs); items marked `EVIDENCE ONLY` (revocation, audit) are not verified by the script. It exits 1 on any FAIL. Notes:

- `--origin-ip` scans all 65535 TCP ports (`--nmap-ports` narrows it); only scan addresses you own. The scan sends 1000 packets/s (`--min-rate 1000`, at most 3 passes with `--max-retries 2`), so an origin that drops packets takes about 1–4 minutes (computed from those settings: 65535 / 1000 ≈ 66 s per pass; not measured against a real dropping host), well inside its 10-minute `--host-timeout`. No verdict (timeout, nmap error) is a SKIP, never a PASS. The old default (`-T4`) took ~25 min against the house's origin. Ask the ISP or `curl ifconfig.me` from the house for the public IP.
- `--media-url` must already be expired (a URL from `/device/v1/media-urls` older than 15 minutes); the script skips a URL that is still valid.
- TLS-APP and TLS-DEV try `openssl s_client -tls1` and `-tls1_1`. When that openssl cannot offer them (OpenSSL 3.x, e.g. in a Codespace), the script runs `nmap --script ssl-enum-ciphers -p 443`: PASS when only TLS 1.2 and 1.3 are offered, FAIL when TLS 1.0, 1.1 or SSLv3 is, SKIP when nmap lists no version.
- With Cloudflare Access on `app`, only `/healthz` is bypassed, so APP-HSTS, APP-HEADERS, APP-API-401, APP-DEVICE-BLOCKED and APP-HEALTH SKIP, unless a service token (§5.3) is in the environment: `CF_ACCESS_CLIENT_ID` and `CF_ACCESS_CLIENT_SECRET` (both or neither; never options). The script passes them to curl through a private config file, sends them to the app host only, and never prints them. If Access still redirects with the token set, the checks SKIP and the output says why.
- The script does not run in CI (it needs the production hostnames). `infrastructure/checks/test/run-local.sh` tests its logic against a local stub, once passing and once with deliberate faults.

## 10. Deploy and upgrade

```bash
# on the host, in a clone of the repository with .env and secrets/ in place
git fetch --tags
git checkout v1.3.0
infrastructure/deploy/build.sh v1.3.0
sed -i '/^#\?SIGNORA_VERSION=/d' .env && echo SIGNORA_VERSION=v1.3.0 >> .env   # a later plain `up -d` must not change the version
docker compose up -d                          # migrate runs first; api/worker restart after it succeeds
docker compose ps                             # api and worker healthy (worker: within ~2 min), migrate exited 0
```

`SIGNORA_VERSION` is deliberately unset in the example `.env`: compose refuses to start without it. The three images have `pull_policy: never`, so a missing tag fails instead of reaching for a registry.

- Migrations must be **additive** within a release, so the old API version can still run during the restart. Destructive changes ship in a later release, after the code that stopped using the columns.
- During an API restart (seconds), devices see connection errors and back off. Screens are unaffected.
- Rollback: set the previous `SIGNORA_VERSION` in `.env` and run `up -d`. The previous tag's images are still on the host (do not `docker image prune` them away), so nothing is rebuilt. Additive migrations make that safe. Restore from backup only for a bad destructive migration.

### Host setup: UDP buffers for cloudflared

`cloudflared` speaks QUIC and wants a 7 MiB UDP receive buffer; Debian's default `net.core.rmem_max` is 212992, so it logs `failed to sufficiently increase receive buffer size`. Raise the limit on the host (a container cannot, and compose is not the place for it) with a drop-in, once per VM:

```bash
printf 'net.core.rmem_max=7500000\nnet.core.wmem_max=7500000\n' | sudo tee /etc/sysctl.d/90-signora-quic.conf
sudo sysctl --system
/usr/sbin/sysctl net.core.rmem_max net.core.wmem_max   # both 7500000; then `docker compose restart cloudflared`
```

### Platform admin

The bootstrap owner (`Bootstrap__OwnerEmail`) is created with `app_user.is_platform_admin = true` and sees the System page (player releases). In a self-hosted install that user is the platform operator. No other API code path sets the flag, and there is no endpoint or UI for it (security.md REL-7). An install bootstrapped before this change (or a second operator) is granted, or revoked, by SQL by an operator (as the owner role):

```sql
UPDATE app_user SET is_platform_admin = true  WHERE lower(email) = lower('owner@example.com');  -- grant
UPDATE app_user SET is_platform_admin = false WHERE lower(email) = lower('owner@example.com');  -- revoke
```

The API re-reads the flag with the membership at most every 60 s (api-spec.md §2), so a grant or revoke takes effect within a minute without a restart. Record a manual grant in the change log of the install: it is not audited.

## 11. Local development

`docker-compose.dev.yml` (repo root) runs only the dependencies. Apps run on the host for fast reloads. Images are pinned by exact tag and digest. Every port binds to `127.0.0.1`. `.env.example` documents each setting; the compose file has the same defaults, so no `.env` is needed unless something collides.

| Service | Image | Host address | Notes |
| --- | --- | --- | --- |
| `postgres` | `postgres:18.7` | `127.0.0.1:${POSTGRES_PORT:-5432}` | Same init script as production (§3): `signora_owner` and `signora_app`, with dev passwords from `infrastructure/dev/secrets/`. The superuser is `postgres`/`postgres`. |
| `s3` | `dxflrs/garage:v2.5.0` | `http://localhost:9000` | `--single-node --default-bucket` creates the layout, the access key and bucket `signora-media` on first start. Config: `infrastructure/dev/garage.toml` |
| `s3-init` | `amazon/aws-cli:2.40.3` | — | One-shot in the `init` profile, run with `docker compose run --rm -T s3-init`. It sets the §6 bucket CORS (`PUT` from `WEB_ORIGIN`, default `http://localhost:5173`, and from the e2e origin `http://localhost:5180`) and exits 0. Idempotent. It stays out of `up --wait`, which fails when a container exits while it waits, even with code 0. |
| `oidc` | `ghcr.io/navikt/mock-oauth2-server:6.1.5` | `http://localhost:8090` | Issuer `http://localhost:8090/default`. It accepts any client. |

`docker compose -f docker-compose.dev.yml up -d --wait` returns once everything is healthy; then `docker compose -f docker-compose.dev.yml run --rm -T s3-init` sets the bucket CORS, without which browser uploads fail (`npm run e2e` runs both). A stack created before s3-init moved to its profile keeps an exited `signora-dev-s3-init-1`; `docker rm signora-dev-s3-init-1` removes it. `down -v` resets all dev data, and the init script runs again on the next `up`. Migrations are not applied automatically in dev: run `dotnet ef database update` as `signora_owner` (CLAUDE.md → Commands).

| Component | Command | Notes |
| --- | --- | --- |
| API | `dotnet watch --project apps/api/Signora.Api` | `ASPNETCORE_ENVIRONMENT=Development`: both host bindings accept `localhost`, the device API is served at `http://localhost:5080/device/v1`, health at `http://localhost:8081/health/live` |
| Worker | `dotnet watch --project apps/worker/Signora.Worker` | Needs local `ffmpeg` (with libx264 and zscale) and `vips` ≥ 8.15 on the PATH; scratch in `/tmp/signora-scratch` (`appsettings.Development.json`). The `Signora.Core.Tests` media tests need them too, plus libx265 for the HDR fixture |
| End-to-end | `npm run e2e` in `apps/web` | Recreates the `signora_e2e` database, builds the SPA, then Playwright starts the API on :5180, which serves the build like in production (D2) with its security headers and CSP, and a fresh worker on `signora_e2e` (never reused: a running worker on another database would not see the e2e jobs), and runs the `phone` and `desktop` projects (`apps/web/e2e/`). The media tests upload from the browser straight to the dev bucket, which needs the s3-init CORS for the e2e origin (prepare.ts runs s3-init), and the worker processes them, so `ffmpeg` (with libx264 and zscale) and `vips` ≥ 8.15 must be on the PATH, as for the worker; the tests make their fixtures with `ffmpeg` too. CI runs the same and installs both. |
| Web | `npm run dev` in `apps/web` | Vite proxies `/api`, `/auth` and `/healthz` to the API (`SIGNORA_API_URL`, default `http://localhost:5080`) |
| Player | `uv run signora-agent --config signora.dev.toml --data-dir ./.player-data --run-dir ./.player-data/run` and `uv run signora-renderer --windowed --data-dir ./.player-data --run-dir ./.player-data/run` in `player/` | Dev mode: `signora.dev.toml` points the agent at `http://localhost:5080` with `allow_insecure_http`, mpv in a desktop window, data and socket dirs outside `/var/lib` and `/run` (player-spec.md §7.1). Both take the same `--run-dir`: the agent listens on `agent.sock` there and the renderer connects to it. |

### CI on a self-hosted runner

When the Actions minutes are used up (2026-11-26, #173), CI runs on the owner's machine: a GitHub Actions runner registered to the repository, with the default labels (`self-hosted`, `Linux`, `X64`). The repository variable `CI_RUNNER=self-hosted` moves every job there (`runs-on: ${{ vars.CI_RUNNER || 'ubuntu-24.04' }}`); deleting the variable (`gh variable delete CI_RUNNER`) moves them back, with no code change. Jobs run one at a time, and only while the machine is on.

- **Setup**: unpack the runner (github.com/actions/runner releases) into `~/actions-runner`, register it with `./config.sh --unattended --url https://github.com/<owner>/Signora --token <token> --name <host>` (the token from `gh api -X POST repos/<owner>/Signora/actions/runners/registration-token -q .token`, valid 1 h), and start it as a user unit: `systemd-run --user --unit=signora-ci-runner --working-directory=$HOME/actions-runner ./run.sh` (stop with `systemctl --user stop signora-ci-runner`).
- **The runner's `~/actions-runner/.env`** sets what the jobs cannot assume on a workstation: `DOTNET_INSTALL_DIR` (a user directory: `setup-dotnet` installs to `/usr/share/dotnet` otherwise), `SIGNORA_DEV_STACK_ROOT` (the main checkout: e2e drives its dev stack, `.env` included, instead of starting a second `signora-dev` project from the runner's checkout) and `SIGNORA_E2E_LOCK` (the main checkout's `.git/signora-e2e.lock`, the lock that local runs and agents take).
- **No sudo**: the apt and `playwright install --with-deps` steps run only on GitHub-hosted runners. The machine must have `ffmpeg` (zscale) and `vips` ≥ 8.15, as for local development, and the jobs check them.
- **Trust**: jobs run as the owner, with Docker. That is acceptable only because the repository is private and every PR comes from its owner. Never point a public repository at this runner.

### Watched demo on a development Pi

This is a development-only exception to "only Cloudflare Tunnel exposes the app": the demo binds the API to the LAN and publishes it to a tailnet.

Until the image (M5), a Pi running Raspberry Pi OS Lite 13 (trixie, 64-bit, which ships Python 3.13), ideally with the player-spec.md §2.5 boot settings, gets the player from the checkout with `player/dev/install-pi.sh <ssh-target> <api-base-url> <dashboard-hint> [ssh options]`. It builds the wheels, exports the locked requirements, copies the matching `uv` for aarch64 (checked against its published SHA-256), and runs `player/dev/setup-pi.sh` as root on the Pi. That script creates the users, the `/var/lib/signora` layout and a release venv on the system Python 3.13, writes `/boot/firmware/signora/signora.toml` (`allow_insecure_http = true`), installs `mpv` if it is missing, masks `getty@tty1`, installs the units from `player/systemd/` and starts them (player-spec.md §3–§5). A rerun installs a new release, moves `previous` to the old one, deletes older releases, and keeps the device's key and state.

For the phone to claim it, `player/dev/run-demo-api.sh <tailnet-host> <lan-ip>` runs the API with two listeners:
- **App host** (SPA, `/api/v1`, `/auth`) on `127.0.0.1:5080`, published with the mock IdP (`:8443`) by `tailscale serve`, so only the tailnet can reach them. The session cookies are `Secure`, so the phone needs HTTPS. The mock IdP signs anyone in as the owner, so it must never be reachable from the LAN or the internet.
- **Device host** on `<lan-ip>:5081` over plain http for the Pi. In Development the API also accepts `localhost` as both hosts, so this listener answers app routes to any request sending `Host: localhost`. Only the firewall keeps it private: open it for the Pi's address only, and close it again afterwards.

Known snags:
- **Tailscale setup:** HTTPS certificates must be enabled for the tailnet, and the user needs `sudo tailscale set --operator=$USER` once.
- **The owner's login binding:** the dev owner is bound to the issuer and subject of their first login. A login through the tailnet issuer is a different identity and gets "no access". Clear `app_user.oidc_issuer`/`oidc_subject` for the owner before and after the demo so the next login binds again.
- **Curly quotes on iOS:** Smart Punctuation turns the mock IdP's claims JSON into curly quotes, so the claims are silently dropped (`unknown_user`). Turn it off for the demo.

- **Media from the Pi (M4 on):** the Pi downloads from S3 through presigned URLs, which are signed for `Storage:ServiceUrl`, and the dev bucket listens on `127.0.0.1:9000` only. For the demo, forward the LAN address to it (`socat TCP-LISTEN:9000,bind=<lan-ip>,reuseaddr,fork TCP:127.0.0.1:9000`) and start the API with `Storage__ServiceUrl=http://<lan-ip>:9000`; open the firewall for the Pi on 9000 as well as 5081. The worker keeps `localhost:9000`. Browser uploads then go to that LAN URL too, so they work from `http://localhost:5173` but not from the tailnet's HTTPS origin (mixed content): upload from the desktop.
- **No phone needed after pairing:** when the claim flow is not what is being shown (M4 on), run the API on `localhost:5080` plus the device listener (`Urls`, `Signora__Hosts__Device=<lan-ip>:5081`) and use the dashboard at `http://localhost:5173`. The owner's localhost login binding stays as it is.
- **`install-pi.sh` dashboard hint:** a bare host name; `localhost:5173` is refused by the agent (`dashboard_hint must be a hostname`).
- **Boot text on a stock card:** Raspberry Pi Imager's cloud-init and the console on tty1 print text during boot. On a development Pi, `sudo touch /etc/cloud/cloud-init.disabled` and `console=tty3` in `/boot/firmware/cmdline.txt` (player-spec.md §2.5).

The M1 run (#49) and the M4 run (#123) used this setup.

Commands will be added to `CLAUDE.md` as each component is scaffolded.
