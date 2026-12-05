# CLAUDE.md

Guidance for Claude Code when working in this repository.

## Project

**Signora** is a self-hosted / privately hosted digital signage platform: a central web app manages ads, playlists and deployments, and Raspberry Pi players pull that content and play it on TVs, offline-first.

- The source of truth for requirements is `docs/product-spec.md`. It still uses the earlier working name **ScreenPilot**; read "ScreenPilot" as "Signora" everywhere (ScreenPilot Cloud = Signora Cloud, ScreenPilot Player = Signora Player, `screenpilot-agent.service` = `signora-agent.service`, `/var/lib/screenpilot` = `/var/lib/signora`).
- Status: **M0 done** (foundations, CI, auth, tenant harness, Pi 4 spike). M1 (pair a Pi) is next; its issues are created per milestone from the blueprint.
- **Technical blueprint**: start at `docs/technical-blueprint.md` (scope, decision log D1–D26, milestones M0–M7). Concrete design lives in `docs/database-schema.md`, `docs/api-spec.md`, `docs/sync-protocol.md`, `docs/player-spec.md` and `docs/infrastructure.md`; the threat model in `docs/security.md`. Implement against these. Decisions marked Δ in the log refine `product-spec.md` and take precedence over it.
- **Operations runbook**: `docs/runbook.md` has the numbered procedures (deploy, rollback, backups, secrets, incidents, devices, player releases, host maintenance).
- When the docs and the code disagree, flag it rather than silently picking one. When a decision changes, update the affected doc in the same change.

## Components

| Component | Tech | Planned path |
| --- | --- | --- |
| Web dashboard | React + TypeScript, Vite, Tailwind CSS, shadcn/ui (served by the API container) | `apps/web/` |
| Backend API | .NET 10 ASP.NET Core, EF Core 10, PostgreSQL 18 | `apps/api/Signora.Api/` |
| Worker | Hangfire, FFmpeg/ffprobe, libvips | `apps/worker/Signora.Worker/` |
| Shared .NET core | DbContext, entities, domain services | `packages/shared/Signora.Core/` |
| API contract | Generated OpenAPI, committed | `packages/contracts/openapi.json` |
| Player agent | Python 3.13 (bundled), SQLite (WAL), systemd | `player/agent/` |
| Player renderer | Python controller driving mpv on KMS/DRM with a per-board profile (Pi 4 confirmed by the spike, #13; Pi 5 pending, #29) | `player/renderer/` |
| Media storage | S3 API: Cloudflare R2 default; Garage in dev and for full self-hosting (D25) | `infrastructure/dev/` |
| Ingress | Cloudflare Tunnel (`cloudflared`) | `infrastructure/cloudflare/` |
| Auth | OIDC (e.g. Authentik), optional Cloudflare Access on the dashboard | — |
| Local dev / deploy | Docker Compose | `docker-compose.dev.yml` (dev dependencies), `docker-compose.yml` (production) |

Full planned layout: `docs/technical-blueprint.md` §5 (refines spec §21). Create directories only when there is code to put in them.

## Commands

Add commands here as each component is scaffolded.

**Dev dependencies** (repo root, Docker Engine + Compose v2): PostgreSQL 18, Garage (S3) and mock-oauth2-server, all on 127.0.0.1. Settings are in `.env.example`; the defaults work without a `.env`. If a local PostgreSQL already uses 5432, set `POSTGRES_PORT` in `.env`.

```bash
docker compose -f docker-compose.dev.yml up -d --wait   # start and wait until healthy
docker compose -f docker-compose.dev.yml run --rm -T s3-init   # bucket CORS: browser uploads fail without it (one-shot, idempotent; rerun after down -v)
docker compose -f docker-compose.dev.yml ps -a          # status
docker compose -f docker-compose.dev.yml down           # stop, keep data; add -v to wipe the database and bucket
# PostgreSQL localhost:5432, db signora: signora_app/signora_app_dev (apps), signora_owner/signora_owner_dev (migrations), postgres/postgres (superuser)
# S3 http://localhost:9000 (bucket signora-media, region auto) · OIDC issuer http://localhost:8090/default
```

The roles come from `infrastructure/database/init/01-roles.sh`, which runs only on an empty volume: after a change to it, `down -v` and `up` again.

**Database** (EF Core 10; the DbContext and migrations live in `packages/shared/Signora.Core/Data/`; `dotnet tool restore` once for `dotnet ef`):

```bash
OWNER="Host=localhost;Port=5432;Database=signora;Username=signora_owner;Password=signora_owner_dev"
dotnet ef database update --project packages/shared/Signora.Core --connection "$OWNER"   # apply migrations to the dev database
dotnet ef migrations add <Name> --project packages/shared/Signora.Core --output-dir Data/Migrations
dotnet ef migrations bundle --project packages/shared/Signora.Core -o artifacts/efbundle --force   # the migrate job; run: artifacts/efbundle --connection "$OWNER"
git checkout packages/shared/Signora.Core/packages.lock.json   # the bundle re-restores Core for your RID and rewrites its lock file; never commit that
```

Migrations always run as `signora_owner` (the first migration refuses any other role, because the grants to `signora_app` are `signora_owner`'s default privileges), and the apps always connect as `signora_app` (`/health/ready` is 503 until migrations are applied). Hand-written SQL in a migration (grants, expression indexes) goes through `migrationBuilder.Sql`. After adding a migration, check that the generated DDL still matches `docs/database-schema.md`. Database tests use Testcontainers (`tests/Signora.Core.Tests/Database/PostgresFixture.cs`) and need Docker.

**Production images** (infrastructure.md §3, §4, §10; built on the host, no registry): `infrastructure/deploy/build.sh vX.Y.Z` from a clean checkout of the tag builds `signora-{api,worker,migrate}:vX.Y.Z`; `SIGNORA_VERSION=vX.Y.Z docker compose up -d` runs them with `.env` (from `.env.production.example`) and `secrets/`. To try it locally use another project name (`docker compose -p signora-prodtest …`), never the `signora-dev` project, and `down -v` afterwards.

**Backups** (infrastructure.md §8; `infrastructure/backup/`): `backup.sh` runs nightly from `signora-backup.timer` and uploads an `age`-encrypted `pg_dump` to the `signora-backups` bucket. The restore drill (needs `age`, `aws` and the offline identity): `infrastructure/backup/restore-drill.sh daily/<object> <identity>` restores into the throwaway project `signora-restoretest` and compares row counts. Never point it at `signora-dev`. Shellcheck the scripts before pushing (`docker run --rm -v "$PWD/infrastructure/backup:/mnt" koalaman/shellcheck:stable /mnt/*.sh`).

**Media tools**: the worker and the media tests (`tests/Signora.Core.Tests/Media/`) run the real `ffmpeg`/`ffprobe` (with libx264, libx265 and the `zscale` filter) and `vips`/`vipsheader` (≥ 8.15) from the PATH. Install them locally (Debian/Ubuntu: `apt install ffmpeg libvips-tools`; Arch: `pacman -S ffmpeg libvips`); without them the media tests fail. CI installs the same packages in the `.NET` job.

**.NET** (repo root, .NET 10 SDK; `global.json` pins the 10.0.1xx SDK band (`latestPatch`, so CI and local use the same band) and opts `dotnet test` into Microsoft Testing Platform):

```bash
dotnet build                                      # whole Signora.slnx; warnings are errors
dotnet test                                       # xUnit v3 test projects under tests/ (a test project is added with its first test)
dotnet format --verify-no-changes                 # .editorconfig rules; run `dotnet format` to fix
dotnet run --project apps/api/Signora.Api         # API on http://localhost:5080 (GET /healthz → ok); health on :8081 (/health/live, /health/ready)
dotnet run --project apps/worker/Signora.Worker   # Hangfire server on the dev database; stops on Ctrl+C / SIGTERM
```

**API contract** (api-spec.md §1): `dotnet build` regenerates `packages/contracts/openapi.json`. Commit it with the endpoint change, then run `npm run api:types` in `apps/web` and commit `src/api/schema.d.ts`. CI fails when either file is stale. The web app calls the API only through the typed client in `apps/web/src/api/client.ts`.

Package versions live only in `Directory.Packages.props` (central package management); `<PackageReference>` items carry no `Version`. Shared build settings are in `Directory.Build.props`. Each project commits a `packages.lock.json`: run `dotnet restore` after changing packages (or after a rebase that touched them) and commit the lock files, because CI restores with `--locked-mode`.

**CI** (`.github/workflows/ci.yml`): runs on every PR and on pushes to `main` (not on pushes to `dev`: a PR merges only from an up-to-date base with green checks). A `Changes` job picks the jobs a PR needs from its files, the same mapping as **Verify** below. Skipped jobs don't count as failing. Actions minutes are limited, so push a PR once its local checks pass and send review fixes in one push. When they run out, the repository variable `CI_RUNNER=self-hosted` moves every job to a runner on the owner's machine (infrastructure.md §11, "CI on a self-hosted runner"); `gh variable delete CI_RUNNER` moves them back. The jobs run the checks listed under **Verify**; run them locally before pushing. The `End-to-end` job also uploads traces and screenshots when it fails.

**Web** (`apps/web`, Node ≥ 26, the version CI tests):

```bash
npm ci                 # install from lockfile
npm run dev            # Vite dev server on :5173; proxies /api, /auth, /healthz to SIGNORA_API_URL (default http://localhost:5080)
npm run lint           # oxlint, warnings fail
npm run typecheck      # tsc -b
npm test               # Vitest (jsdom); npm run test:watch while developing
npm run build          # typecheck + production build to dist/
npx shadcn@4.23.0 add <component>   # add shadcn/ui components into src/components/ui (vendored; lint-exempt for fast-refresh rule)
npm run e2e            # Playwright, projects phone (360×780, touch) + desktop (1280×800); needs Docker and the .NET SDK
npx playwright test --project phone --ui   # rerun without preparing again; `npm run e2e:prepare` resets the database and rebuilds the SPA (close the UI first: a reused API would not bootstrap again)
npx playwright install chromium            # once, and after a Playwright upgrade
```

`npm run e2e` starts the dev dependencies (from the main checkout, also in a worktree), recreates the `signora_e2e` database (migrated as `signora_owner`), and builds the SPA, then Playwright starts the API on :5180 (Development, bootstrap owner `owner@example.com`), which serves the build as in production, under its security headers and CSP, and a fresh worker on `signora_e2e` (the media tests need `ffmpeg` and `vips` ≥ 8.15 on the PATH, as for the worker). This port differs from `dotnet run` and `npm run dev`, so a running dev setup is left alone. E2e tests import `test` from `apps/web/e2e/support.ts`, which fails a test on any CSP violation, sign in through the mock IdP with `signInAtIdp` and call `expectNoHorizontalScroll` on every page they visit. Locators must target what is visible at the project's width (the bottom bar on phones, the sidebar on desktop).

**Signing in locally** (dev stack, migrated database, API and `npm run dev`): open http://localhost:5173. On first start the API creates the organization "Signora Dev" with owner `owner@example.com` (`Bootstrap` in `apps/api/Signora.Api/appsettings.Development.json`). The mock IdP's login form takes a username (the subject) and the ID token's claims as JSON. The first login binds the owner to that username, so keep using the same one (for example `owner`). Sign in as the owner with `{"email": "owner@example.com", "email_verified": true, "name": "Dev Owner"}`; any other email gets "no access". The bootstrap owner is also a platform admin, so the System page is available; for a database bootstrapped before that, run `UPDATE app_user SET is_platform_admin = true WHERE lower(email) = lower('owner@example.com')` as `signora_owner` (infrastructure.md §10); the System page appears within 60 s (claims cache) without signing in again. Tests drive the same mock in Testcontainers (`tests/Signora.Api.Tests/Auth/`).

**Player** (`player/`, uv ≥ 0.11.8; uv installs the pinned Python 3.13 itself, so the system Python does not matter):

```bash
uv sync --locked          # create player/.venv from uv.lock (fails if the lock is stale)
uv run ruff check         # lint; `uv run ruff check --fix` to fix
uv run ruff format --check   # formatting; `uv run ruff format` to fix
uv run pytest             # tests under player/tests
uv add --package signora-agent <pkg>   # add a dependency to one member, then commit uv.lock
uv run signora-agent --config signora.dev.toml --data-dir ./.player-data --run-dir ./.player-data/run   # agent against the local API (dotnet run, :5080); listens on agent.sock in --run-dir
uv run signora-renderer --windowed --data-dir ./.player-data --run-dir ./.player-data/run   # renderer in a desktop window (needs mpv); Ctrl+C stops it and its mpv
SIGNORA_PLAYER_IT=1 uv run pytest tests/agent/test_integration.py   # agent against the real API: own PostgreSQL + mock IdP containers and `dotnet run` on free ports; needs Docker and the .NET SDK
SIGNORA_CRASH_RUNS=100 uv run pytest tests/agent/test_crash.py   # crash safety: the real agent as its own process, kill -9 at random points of a sync (default 8 runs, as CI; 100 take ~3 min); a failure names the seed, SIGNORA_CRASH_SEED=<n> repeats the choices
```

Release bundle (unsigned; the image's bootstrap release, player-spec.md §9): `player/release/build-bundle.sh <version> [output-dir]` (output defaults to `player/dist/`, git-ignored) writes `signora-player-<version>-linux-aarch64.tar.zst` and its `.sha256`. Needs `uv`, `curl`, `zstd`, `git`, GNU `tar` (`--sort=name`) and GNU `sed`, a clean `player/` tree, and `<version>` equal to the version in the three packages' `pyproject.toml` (bump, relock, commit, build); it caches the checksum-verified python-build-standalone download under `${XDG_CACHE_HOME:-~/.cache}/signora` and takes about two minutes. `SIGNORA_PLAYER_BUNDLE=1 uv run pytest tests/test_release_bundle.py` also builds one for real and checks it; without the variable only the stub-interpreter tests run.

Signing (player-spec.md §9, D28; the owner holds the keys): `player/release/sign-release.sh <bundle> --key <private.pem> --key-id <id>` signs a bundle built from a clean commit tagged `player-v<version>` and writes `release.json`; the key procedure is in §9. A production `build-image.sh` needs two public keys in `player/image/release-keys/`; a dev image takes `--release-key <id>.pub` for self-update tests.

Image (player-spec.md §2.1, unsigned until M6): `player/image/build-image.sh <imageVersion> <bundle.tar.zst> [--api-base-url URL] [--dashboard-hint HOST] [--wifi-country CC] [--output DIR]` writes `signora-player-<imageVersion>-arm64.img.xz` (plus `.sha256` and the package list `.info`) to `player/dist/`. It runs pinned pi-gen in a privileged Docker container (on x86 it needs qemu-user binfmt for aarch64 with the `F` flag) and takes about 40 minutes; build the bundle first (from a clean tree, e.g. a `git worktree` of `dev`). A production build refuses uncommitted changes in `player/image`, `player/systemd` or `art/`. Development image: `IMAGE_FLAVOR=dev … --ssh-key ~/.ssh/<key>.pub` (SSH as `signora-dev`, key only). For Wi-Fi, copy a NetworkManager keyfile to `signora/wifi.nmconnection` on the boot partition before first boot and set `wifi_country` (player-spec.md §2.4). First boot creates the data partition, makes the root read-only and reboots once (§2.2); on a dev image, `sudo overlayroot-chroot` changes the root for good. Flash with Raspberry Pi Imager ("Use custom", **no** OS customisation: that would add cloud-init) or `xzcat … | dd`. The build shares `/dev` with its container, so the desktop may auto-mount the build's loop partitions as `bootfs`/`rootfs`; the card then mounts as `bootfs2` or similar. Find the card with `lsblk` before copying to it, and unmount it (`udisksctl unmount`) before pulling it, or the FAT stays dirty and a copied file can be lost.

On a development Pi: `player/dev/install-pi.sh <ssh-target> <api-base-url> <dashboard-hint> [ssh options]` installs both services, and `player/dev/run-demo-api.sh <tailnet-host> <lan-ip>` serves the API for a watched demo (infrastructure.md §11, "Watched demo on a development Pi").

Delete `.player-data/identity` to pair the dev agent again as a new device. `--run-dir` paths must stay short: a Unix socket path holds at most 107 bytes.

`player/` is a uv workspace: `common/` (`signora_common`), `agent/` (`signora_agent`) and `renderer/` (`signora_renderer`) each have a `pyproject.toml` with the dependencies player-spec.md §6.1 and §7.1 list, and share one `uv.lock`. `.python-version` and `requires-python = "==3.13.*"` pin the interpreter. Whole files the agent writes go through `signora_common.fs.atomic_write()` (player-spec.md §4); resumable downloads (`cache/tmp/*.part`, verified, then renamed), SQLite (WAL) and symlink switches (`symlink(tmp) → rename`) are handled separately. Agent ↔ renderer messages go through `signora_common.ipc`. `player/spike/` is the hardware spike, kept as it ran and excluded from ruff. The CI `Player` job runs the four commands above with the same uv version.

## Verify

`/verify` runs these; `.github/workflows/ci.yml` runs the same ones, so change both together. Compare against `origin/dev` and run the groups the changed paths need:

| Changed | Run |
| --- | --- |
| `apps/api/`, `apps/worker/`, `packages/` (except contracts), `tests/`, `infrastructure/`, `Signora.slnx`, `Directory.*.props`, `global.json`, `dotnet-tools.json`, `.editorconfig`, compose and `.env*.example` files | .NET, End-to-end |
| `apps/web/` | Web, End-to-end |
| `packages/contracts/` | .NET, Web, End-to-end |
| `player/` | Player |
| `docs/`, `*.md`, `art/` | nothing to run; check the docs still match the code |
| anything else, including `.github/` | all |

- **.NET** (repo root): `dotnet restore --locked-mode && dotnet format --verify-no-changes --no-restore && dotnet build --no-restore -c Release && dotnet test --no-build -c Release`. Then `git status --porcelain -- packages/contracts` must print nothing (OpenAPI drift).
- **Web** (`apps/web`): `npm run api:types`, then `git status --porcelain -- src/api` must print nothing; `npm run lint`, `npm run typecheck`, `npm test`, `npm run build`.
- **Player** (`player/`): `uv sync --locked && uv run ruff check && uv run ruff format --check && uv run pytest`.
- **End-to-end** (`apps/web`, needs Docker; several minutes): `flock "$(git rev-parse --path-format=absolute --git-common-dir)/signora-e2e.lock" npm run e2e`. Inside herdr, run it in a pane (`/herd run e2e …`). A UI change is verified when both projects (`phone`, `desktop`) pass.
- **Backup scripts** (`infrastructure/backup/`): the shellcheck command under **Backups**.
- A change at a trust boundary also needs tests for the threat IDs it covers (**Security**, `docs/security.md` §7).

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
- Device identity: Ed25519 key pair generated on the device; private key never leaves it (mode 0600). Devices get 15-minute **opaque** access tokens (stored SHA-256-hashed, so revocation is immediate) by signing a single-use server challenge. No long-lived bearer tokens, ever.
- The server never holds the player release signing key. Releases are signed offline on the owner's release machine (D28) and verified on the device.
- Pairing codes: 8 chars, 15-minute expiry, single use, pairing endpoint rate-limited per IP.
- The generic player image contains no secrets. Tunnel credentials never go to devices.
- Only Cloudflare Tunnel exposes the app. Do not publish backend or database ports to the host; PostgreSQL stays on internal Docker networks.
- Cloudflare Access protects the dashboard only, never with interactive login on the device API.
- Audit-log security-sensitive and administrative operations.
- `docs/security.md` is the threat model. An issue that touches a trust boundary cites the threat IDs it covers and tests them (§7 there). A new endpoint group, a new kind of device-supplied data or a change to an accepted risk updates it in the same PR.

**API**
- Management API: `/api/v1/…` (session auth). Device API: `/device/v1/…` (device-token auth). Never mix auth schemes or share route groups.
- Hostnames: `app.example.com` (SPA + `/api/v1`) and `device.example.com` (`/device/v1` only), both served by one `api` process that enforces the split with `RequireHost`.
- Media uploads go browser → R2 via presigned PUT, never through the API or tunnel (Cloudflare caps proxied bodies at 100 MB).
- Manifests are stored and served as exact bytes; the ETag is their SHA-256, and devices compare manifest hashes, not deployment IDs.
- The OpenAPI document is code-first: generated at build into `packages/contracts/openapi.json`, committed, and CI fails on drift.

**Data**
- UUIDv7 for every primary key. All timestamps UTC. Explicit `position` field for ordering.
- Every organization-owned row has `organization_id`. Tenant isolation is enforced in **one place** (EF Core global query filters) and covered by cross-tenant access tests. Do not hand-roll per-query tenant filters.
- Tenant-owned entities implement `ITenantOwned`. Every new `/api/v1` endpoint gets a case in `tests/Signora.Api.Tests/CrossTenant/CrossTenantEndpoints.cs`; a test fails otherwise. `IgnoreQueryFilters()` belongs only in `Signora.Core/CrossTenant/` (database-schema.md §3).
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
- No speculative abstractions: no plugin systems, generic repositories over EF Core, provider interfaces with one implementation, or config options nobody has asked for. Exception: code media storage against the S3 API, because R2 and a self-hosted store (Garage) are both required.
- No microservices beyond the spec's processes (web, api, worker, agent, renderer). No message brokers, caches (Redis etc.) or extra infrastructure until a measured need appears.
- No premature optimization. Targets are "hundreds of devices" and "dashboard API under 500 ms". Measure before optimizing.
- Prefer the boring, built-in option (ASP.NET Core and .NET standard library, Python stdlib, systemd features) over a new dependency.
- Three similar lines beat a premature helper. Extract on the third real use, not the first.
- If a feature seems necessary but is listed as deferred, raise it with the user instead of building it.

## Open decisions

Check spec section 23 before relying on any of these: renderer choice (mpv, confirmed on the Pi 4; Pi 5 pending, #29; rotation happens on the server, D26), 4K in MVP (default no), groups in MVP (default no), image provisioning (one generic signed image), proof-of-play retention (13 months), self-hosted media (S3 API; Garage, not MinIO, per D25).

## Frontend

- **Mobile-first and fully usable on desktop.** Write base styles for phone width and add `sm:`/`md:`/`lg:` enhancements upward. Never start from desktop and patch down.
- Follow the rules in `docs/product-spec.md` §15.7: 360 px minimum with no horizontal scroll, 44 px touch targets, no hover-only actions, tables become cards below `md`, and drag-and-drop works by touch and keyboard with move up/down fallbacks.
- Every end-to-end test runs in both Playwright projects (`phone`, `desktop`). A UI change is done when both pass.

## Workflow

Work is tracked on GitHub: milestones **M0–M7** (from `docs/technical-blueprint.md` §7), labels `area:api|web|player|infra|docs`, and the **Signora** project board (Todo → In progress → In review → Done).

- **The docs own the design, the issues own the state of the work.** Issues link to doc sections instead of copying them. If an issue reveals a design change, update the doc in the same PR.
- **Picking work:** take a Todo issue in the current milestone with no open blockers (check its "Depends on" list and blocked-by links). Assign it to yourself and move it to In progress **before** starting. Never work an issue that is assigned to someone else or already In progress. With parallel agents, the lead claims issues for them (see **Parallel agents**).
- **Reading an issue:** `gh issue view <n>`, then read the doc sections it links.
- **Branches:** from `dev`, named `feature/<issue>-<short-name>`, `fix/<issue>-<short-name>` or `docs/<short-name>`. Use one issue per branch and one branch per agent; use a git worktree when agents run in parallel on one machine.
- **PRs:** target `dev` and include `Closes #<issue>`. Move the issue to In review when the PR opens. After merging, close the issue and move it to Done by hand: `Closes #` only auto-closes on merges into the default branch (`main`), not `dev`.
- **New work found mid-task:** open a new issue (with milestone and labels) instead of widening the current PR.

## Parallel agents

From M1, work can run as a team under `/lead`: the lead (the session the user talks to) runs at most two implementers and one reviewer in herdr panes, each implementer in its own worktree. This section adds Signora's rules to that skill.

**Lead**
- Picks issues with no open blockers that touch different areas (split along contract seams: device API, agent, renderer, web pages). Schema work is serialized: at most one open issue or PR adds an EF migration at a time. Two issues that change the same doc section never run together either.
- Starts implementers from an up-to-date `dev`, after claiming each issue for its implementer (assignee + In progress). The brief names the issue and its branch, and says to follow this section.
- Owns everything shared or outward-facing: questions to the user, design decisions, the Raspberry Pi (one physical device; hardware tests need the user's eyes), the shared dev database, merging, closing issues and moving them to Done.
- Runs the shared long-lived processes (`dotnet run` for the API, the worker, `npm run dev`) in named herdr panes (`/herd run`), so the user can see them and implementers can read their logs without starting their own.
- Merges one PR at a time. After each merge, it has every other open PR rebased onto `dev` (by its implementer via `herdr agent prompt`, or itself), with shared files regenerated as below, the checks re-run and the branch pushed with `--force-with-lease`. A PR is merged only from an up-to-date base with green checks.

**Implementer agent**
- Works only on its issue, in its own worktree. The lead creates the worktree on a new branch from a freshly fetched `origin/dev`. It never edits another agent's branch, merges, closes issues or touches `main`.
- Never starts long-running servers (`npm run dev`, `dotnet run`) or runs `docker compose` itself: ports and the dev stack are shared. `npm run e2e` reuses the main checkout's stack (compose project `signora-dev`) from any worktree.
- Never applies migrations to the shared dev database (`dotnet ef database update` without a throwaway `--connection`). Database tests use Testcontainers and can run in parallel; the lead updates the dev database after a merge.
- Runs end-to-end tests only under the lock, because they share port 5180 and the `signora_e2e` database, and Playwright would reuse another worktree's server: `flock "$(git rev-parse --path-format=absolute --git-common-dir)/signora-e2e.lock" npm run e2e`.
- When the issue needs a design decision the docs don't settle, stops and reports to the lead instead of guessing. New work found on the way becomes a new issue, as usual.
- Finishes as `/lead` says (`/go local`, the lead's review, then `/go` when told), moves its issue to In review once the PR is open, and also reports doc changes and new issues.

**Shared files after a rebase.** Regenerate, never hand-merge. In a rebase, `--ours` is `dev`:
- `packages/contracts/openapi.json`: `dotnet build`; then `apps/web/src/api/schema.d.ts`: `npm run api:types`.
- Lock files: take `dev`'s copy (`git checkout --ours <file>`), then `dotnet restore --force-evaluate` or `npm install`, and check the diff for unrelated version bumps.
- An EF migration whose base moved (the lead serializes schema work, so this is rare): `dotnet ef migrations remove`, then add it again on the rebased branch, so the model snapshot stays linear.
- Append-only registries (`CrossTenantEndpoints.cs`, endpoint `Map…` chains, the navigation list): keep both sides of a conflict.

## Git

- `main`: releasable history only. Do not commit directly.
- `dev`: integration branch. Every change lands via PR into `dev`. Merge `dev` into `main` to release.
- **CI must be green before merging.** Branch protection is not available for this private repo on the current GitHub plan, so this is a manual rule: check `gh pr checks <n>` and never merge a PR with a failing or pending check.
- Commit or push only when asked. `/go` counts: it verifies, commits, pushes and opens the PR into `dev`, following **Workflow**.
