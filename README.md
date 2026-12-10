<p align="center">
  <img src="art/signora-logo.png" alt="Signora" width="240">
</p>

# Signora

Signora is a self-hosted digital signage platform. You manage ads, playlists and deployments in a central web app, and Raspberry Pi players download that content and play it on TVs. Players keep playing when they are offline.

- **Signora Cloud** is the web dashboard, API and media worker. It runs on one host with Docker Compose and is reached only through a Cloudflare Tunnel.
- **Signora Player** runs on a Raspberry Pi. Its agent syncs content and its renderer drives mpv on KMS/DRM. It ships as a generic image with a read-only root and signed self-updates.

**Status:** milestones M0–M7 are done (MVP). The project is now in its pilot phase. Server releases are tagged `vX.Y.Z` and player releases `player-vX.Y.Z`.

## How it works

```
Browser ───── app.example.com ─────┐                     ┌──► PostgreSQL ◄── worker
                                   ├─► Cloudflare ─► api ┤                    (FFmpeg,
Raspberry Pi ─ device.example.com ─┘     Tunnel          └──► presigned URLs   libvips)
     │                                                                          │
     └──── presigned GET (15 min) ─────► S3 storage (R2 / Garage) ◄── renditions┘
```

- **Devices pull.** The Pi opens every connection: a check-in every 30 s with an ETag. Devices have no inbound ports.
- **Control plane and media plane are separate.** The API never streams media. Devices download renditions straight from object storage through short-lived presigned URLs.
- **Deployments are immutable.** Publishing snapshots a playlist into a content-hashed manifest. Rollback means redeploying an earlier snapshot.
- **Playback works offline.** The renderer plays only from a local, content-addressed cache and never touches the network.
- **Media is normalized on the server.** Devices receive H.264 1080p30 MP4 and resized images, never the originals.
- **Devices have their own identity.** Each device generates an Ed25519 key that never leaves it, and exchanges signed challenges for 15-minute opaque tokens.

## Repository layout

| Path | What |
| --- | --- |
| `apps/web/` | Dashboard: React, TypeScript, Vite, Tailwind CSS, shadcn/ui (mobile-first) |
| `apps/api/Signora.Api/` | ASP.NET Core (.NET 10) API: `/api/v1` (session auth) and `/device/v1` (device tokens) |
| `apps/worker/Signora.Worker/` | Hangfire worker: ffprobe/FFmpeg transcodes, libvips thumbnails |
| `packages/shared/Signora.Core/` | Shared .NET core: EF Core 10 DbContext, entities, migrations, domain services |
| `packages/contracts/` | Generated OpenAPI document (committed; CI checks for drift) |
| `player/` | uv workspace: `common/`, `agent/`, `renderer/`, plus `image/` (pi-gen), `release/` (bundle + signing) and `systemd/` |
| `infrastructure/` | Dev compose support, production images, backups, external security checks |
| `tests/` | .NET test projects (xUnit v3, Testcontainers) |
| `docs/` | Specs, design and runbook (see below) |

## Getting started (development)

You need Docker Engine with Compose v2, the .NET 10 SDK, Node ≥ 26, and `ffmpeg` plus `vips` ≥ 8.15 on the PATH for the worker. The player additionally needs [uv](https://docs.astral.sh/uv/) ≥ 0.11.8 and mpv.

```bash
# 1. Dev dependencies: PostgreSQL 18, Garage (S3) and a mock OIDC provider, on 127.0.0.1
docker compose -f docker-compose.dev.yml up -d --wait
docker compose -f docker-compose.dev.yml run --rm -T s3-init

# 2. Database
dotnet tool restore
dotnet ef database update --project packages/shared/Signora.Core \
  --connection "Host=localhost;Port=5432;Database=signora;Username=signora_owner;Password=signora_owner_dev"

# 3. API (:5080) and worker
dotnet run --project apps/api/Signora.Api
dotnet run --project apps/worker/Signora.Worker

# 4. Dashboard (:5173)
cd apps/web && npm ci && npm run dev
```

Open http://localhost:5173 and sign in at the mock IdP with the username `owner` and these claims:

```json
{"email": "owner@example.com", "email_verified": true, "name": "Dev Owner"}
```

To run a player against the local API:

```bash
cd player && uv sync --locked
uv run signora-agent --config signora.dev.toml --data-dir ./.player-data --run-dir ./.player-data/run
uv run signora-renderer --windowed --data-dir ./.player-data --run-dir ./.player-data/run
```

[`CLAUDE.md`](CLAUDE.md) has the full command reference: migrations, end-to-end tests, release bundles, signing, building the Pi image, and installing on a development Pi.

## Checks

These are the same checks CI runs (`.github/workflows/ci.yml`). Run the groups that your change touches:

```bash
# .NET (repo root)
dotnet restore --locked-mode && dotnet format --verify-no-changes --no-restore \
  && dotnet build --no-restore -c Release && dotnet test --no-build -c Release

# Web (apps/web)
npm run api:types && npm run lint && npm run typecheck && npm test && npm run build

# Player (player/)
uv sync --locked && uv run ruff check && uv run ruff format --check && uv run pytest

# End-to-end (apps/web; Playwright, phone + desktop; needs Docker)
npm run e2e
```

## Documentation

| Document | Covers |
| --- | --- |
| [`docs/technical-blueprint.md`](docs/technical-blueprint.md) | Start here: scope, decision log, milestones |
| [`docs/product-spec.md`](docs/product-spec.md) | Requirements and acceptance criteria (uses the earlier name "ScreenPilot") |
| [`docs/api-spec.md`](docs/api-spec.md) | Management and device APIs |
| [`docs/database-schema.md`](docs/database-schema.md) | Schema, tenant isolation |
| [`docs/sync-protocol.md`](docs/sync-protocol.md) | Check-in, manifests, downloads, proof-of-play |
| [`docs/player-spec.md`](docs/player-spec.md) | Agent, renderer, image, releases and self-update |
| [`docs/infrastructure.md`](docs/infrastructure.md) | Hosting, ingress, storage, backups, CI |
| [`docs/security.md`](docs/security.md) | Threat model |
| [`docs/runbook.md`](docs/runbook.md) | Operations procedures |

## Contributing

Work is tracked in GitHub issues by milestone and on the Signora project board. Branch from `dev` (`feature/<issue>-<name>`, `fix/<issue>-<name>`), open PRs into `dev` with `Closes #<issue>`, and merge only when the checks are green. `main` holds released history only. See the **Workflow** and **Git** sections of [`CLAUDE.md`](CLAUDE.md).
