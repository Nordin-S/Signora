# CLAUDE.md

Guidance for Claude Code when working in this repository.

## Project

**Signora** is a self-hosted / privately hosted digital signage platform: a central web app manages ads, playlists and deployments, and Raspberry Pi players pull that content and play it on TVs, offline-first.

- The source of truth for requirements is `docs/product-spec.md`. It still uses the earlier working name **ScreenPilot**; read "ScreenPilot" as "Signora" everywhere (ScreenPilot Cloud = Signora Cloud, ScreenPilot Player = Signora Player, `screenpilot-agent.service` = `signora-agent.service`, `/var/lib/screenpilot` = `/var/lib/signora`).
- Status: **pre-implementation**. Only the spec exists. The next documents, in order, are: PostgreSQL schema, OpenAPI contract, player state machine, security threat model, then epics/stories.
- When the spec and code disagree, flag it rather than silently picking one. When a decision changes, update the spec in the same change.

## Components

| Component | Tech | Planned path |
| --- | --- | --- |
| Web dashboard | React + TypeScript, Tailwind CSS, shadcn/ui | `apps/web/` |
| Backend API | ASP.NET Core, EF Core, PostgreSQL | `apps/api/` |
| Worker | Hangfire (or equivalent), FFmpeg/ffprobe | `apps/worker/` |
| Player agent | Python, SQLite (WAL), systemd | `player/agent/` |
| Player renderer | mpv on KMS/DRM (pending hardware spike) | `player/renderer/` |
| Media storage | S3 API: Cloudflare R2 default, MinIO for full self-hosting | — |
| Ingress | Cloudflare Tunnel (`cloudflared`) | `infrastructure/cloudflare/` |
| Auth | OIDC (e.g. Authentik), optional Cloudflare Access on the dashboard | — |
| Local dev / deploy | Docker Compose | `docker-compose.yml` |

Full planned layout: spec section 21. Create directories only when there is code to put in them.

## Commands

None yet. Add build, test, lint and run commands here as each component is scaffolded.

## Architectural principles (do not violate)

1. **Pull-based devices.** The Pi initiates every connection. No inbound ports, no port forwarding, no server-initiated connections to devices. Push channels (WebSocket/SSE) may only ever be an optimization, never required for correctness.
2. **Separate control plane and media plane.** The API never streams media. Devices download from object storage via short-lived (15 min) presigned GET URLs requested per checksum. URLs are never stored in manifests.
3. **Immutable deployments.** Publishing snapshots playlist + ads + renditions + per-device display settings into an immutable manifest with a content hash (also the ETag). Editing a playlist changes nothing on screen until redeployed. Rollback = redeploy the previous snapshot.
4. **Offline playback is mandatory.** The cloud is a management system, not a playback dependency. The renderer never touches the network and plays only from the local cache.
5. **The player is an independent product.** Agent and renderer are separate systemd services (`Restart=always`, `WatchdogSec`) sharing only the filesystem and a Unix socket.
6. **Normalize media on the server.** Devices only ever receive renditions (H.264 1080p30 MP4, resized images), never originals.
7. **Reconcile desired vs reported state.** The server stores what each device should play (`DeviceDeployment`); the device reports what it plays. Surface the difference in the UI.

## Invariants and conventions

**Security**
- Device identity: Ed25519 key pair generated on the device; private key never leaves it (mode 0600). Devices get 15-minute access tokens by signing a server challenge. No long-lived bearer tokens, ever.
- Pairing codes: 8 chars, 15-minute expiry, single use, pairing endpoint rate-limited per IP.
- The generic player image contains no secrets. Tunnel credentials never go to devices.
- Only Cloudflare Tunnel exposes the app. Do not publish backend or database ports to the host; PostgreSQL stays on internal Docker networks.
- Cloudflare Access protects the dashboard only, never with interactive login on the device API.
- Audit-log security-sensitive and administrative operations.

**API**
- Management API: `/api/v1/…` (session auth). Device API: `/device/v1/…` (device-token auth). Never mix auth schemes or share route groups.
- Dashboard and management API share one hostname (no CORS, first-party cookies). The device API has its own hostname.
- The OpenAPI document in `packages/contracts/` will be the contract; the spec tables are illustrative.

**Data**
- UUIDv7 for every primary key. All timestamps UTC. Explicit `position` field for ordering.
- Every organization-owned row has `organization_id`. Tenant isolation is enforced in **one place** (EF Core global query filters) and covered by cross-tenant access tests. Do not hand-roll per-query tenant filters.
- Media checksums (SHA-256) are indexed. Device credentials are never stored in plaintext.
- Proof-of-play events carry a device-generated UUID so retried uploads are idempotent.

**Player**
- Content-addressed cache by SHA-256. Download each checksum once. Resume with HTTP range requests and verify every file before staging.
- Stage a new deployment separately, then switch the `active` link atomically. Keep the previous deployment for rollback.
- Never evict media referenced by the active or previous deployment. Evict LRU when the cache partition is under 15% free. If a deployment does not fit, keep playing and report `insufficient_storage`.
- Power-loss safe: read-only root (overlayfs), writable data partition, SQLite WAL, write-then-rename for every file the agent changes.
- Never show a desktop, terminal or error dialog on screen. Show the pairing code, idle screen or fallback screen instead.
- Skip failing items, report them and keep looping.
- Report `clockSynced` and flag proof-of-play events recorded before NTP sync.

## YAGNI

This is an MVP. Build only what Phase 1 (spec section 18) and the acceptance criteria (section 19) need. Each item below is explicitly **out of scope** until a later phase pulls it in. Do not add code paths, tables, flags, abstractions or "hooks for later" for them.

**Deferred features (Phase 2+)**
- Device groups and group targeting (`DeviceGroup` tables can wait; target explicit devices only).
- Campaign, daypart and playlist scheduling; precedence rules; emergency override.
- Fixed-duration video (cut or loop). In the MVP, videos play to completion and duration overrides apply to images only.
- 4K / HEVC renditions. 1080p H.264 only.
- Remote screenshots, remote terminal, HDMI-CEC power schedules.
- WebSocket/SSE push. HTTPS polling (30 s check-in + ETag) only.
- Staged/canary player rollouts. Basic signed self-update with automatic rollback **is** in the MVP.
- Analytics and reporting beyond basic proof-of-play recording.
- Content templates, multi-zone layouts, HTML content, and Chromium/`cage` in the player.
- Multi-tenant SaaS, billing, subscription limits, self-service onboarding. The MVP runs one organization, but stays tenant-ready (`organization_id` + global query filters, nothing more).
- Advanced permissions beyond the four roles (Owner, Administrator, Editor, Viewer).

**General rules**
- No speculative abstractions: no plugin systems, generic repositories over EF Core, provider interfaces with one implementation, or config options nobody has asked for. Exception: code media storage against the S3 API, because R2 and MinIO are both required.
- No microservices beyond the spec's processes (web, api, worker, agent, renderer). No message brokers, caches (Redis etc.) or extra infrastructure until a measured need appears.
- No premature optimization. Targets are "hundreds of devices" and "dashboard API under 500 ms". Measure before optimizing.
- Prefer the boring, built-in option (ASP.NET Core and .NET standard library, Python stdlib, systemd features) over a new dependency.
- Three similar lines beat a premature helper. Extract on the third real use, not the first.
- If a feature seems necessary but is listed as deferred, raise it with the user instead of building it.

## Open decisions

Check spec section 23 before relying on any of these: renderer choice (mpv vs GStreamer, pending a one-week Pi 4/Pi 5 spike), 4K in MVP (default no), groups in MVP (default no), image provisioning (one generic signed image), proof-of-play retention (13 months), self-hosted media (S3 API, MinIO supported).

## Git workflow

- `main`: releasable history only. Do not commit directly.
- `dev`: integration branch. Branch features from `dev` (`feature/<short-name>`, `fix/<short-name>`) and merge back into `dev` via PR. Merge `dev` into `main` to release.
- Commit or push only when asked.
