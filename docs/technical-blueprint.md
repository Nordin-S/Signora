# Signora Technical Blueprint v1.0

Development blueprint for the Signora MVP (Phase 1). It turns `product-spec.md` into concrete tables, endpoints, protocols, containers and device software.

`product-spec.md` still uses the old working name "ScreenPilot". Everything here uses **Signora**.

| Document | Contents |
| --- | --- |
| [database-schema.md](database-schema.md) | PostgreSQL DDL, tenant isolation, retention, derived device status |
| [api-spec.md](api-spec.md) | Management and device API: conventions, auth, endpoints, payloads, errors, rate limits |
| [sync-protocol.md](sync-protocol.md) | Device pairing, tokens, check-in, manifest v1, media fetch, staging and activation, proof-of-play, updates, failure matrix |
| [player-spec.md](player-spec.md) | Raspberry Pi image, partitions, systemd units, agent and renderer internals, self-update, hardware spike |
| [infrastructure.md](infrastructure.md) | Docker Compose, networks, secrets, Cloudflare Tunnel/Access/WAF, R2, backups, local development |
| [security.md](security.md) | Threat model: assets, adversaries, trust boundaries, threats with their countermeasures, accepted risks, test obligations per milestone |

Reading order for implementers: this file, then `sync-protocol.md` (the hinge between server and device), then the rest as needed.

**Status.** v1.0 is a design baseline. When implementation contradicts it, fix whichever is wrong in the same change. Once EF Core migrations and the generated OpenAPI document exist, they become authoritative for the schema and the contract, and the matching sections here shrink to rationale.

## 1. Scope

In scope: Phase 1 of the product spec (section 18) and every acceptance criterion in section 19. Out of scope: everything in the YAGNI list in `CLAUDE.md`. The blueprint deliberately leaves no "hooks" for deferred features. Where a later phase will need a change, the change is noted, not pre-built.

## 2. System overview

```mermaid
flowchart LR
  B[Browser] -->|HTTPS app.example.com| CF
  P[Pi agent] -->|HTTPS device.example.com| CF
  subgraph CF[Cloudflare]
    ACC[Access: app host only]
    WAF[WAF + rate limits]
  end
  CF -->|Tunnel| CFD[cloudflared]
  subgraph HOST[Docker host: no published ports]
    CFD --> API[api: ASP.NET Core<br/>SPA + /api/v1 + /device/v1]
    API --> PG[(PostgreSQL 18)]
    WK[worker: Hangfire<br/>ffmpeg + libvips] --> PG
  end
  API -->|presign only| R2[(R2 bucket)]
  WK -->|read originals, write renditions| R2
  B -->|presigned PUT upload,<br/>presigned GET preview| R2
  P -->|presigned GET media + releases| R2
  P --> CACHE[(SD card / NVMe cache)] --> REN[renderer: mpv on KMS/DRM] -->|HDMI| TV[TV]
```

Processes: `api`, `worker`, `postgres`, `cloudflared` on the server; `signora-agent`, `signora-renderer` and the image-provided `signora-update-guard` on each Pi. Nothing else.

## 3. Technology baseline

| Area | Choice | Notes |
| --- | --- | --- |
| Backend runtime | .NET 10 (LTS), ASP.NET Core minimal APIs | One solution, three projects (section 5) |
| ORM / DB | EF Core 10 + Npgsql, PostgreSQL 18 | PG 18 for native `uuidv7()`; app also generates UUIDv7 with `Guid.CreateVersion7()` |
| Jobs | Hangfire + Hangfire.PostgreSql | Same database, separate `hangfire` schema |
| Object storage | AWSSDK.S3 against R2 (`region=auto`, path-style) | Any S3-compatible store; see infrastructure.md for the self-hosted caveat |
| Ed25519 verify (server) | BouncyCastle.Cryptography | Pure managed. Drop it if the .NET version in use ships native Ed25519 |
| Media tools | ffmpeg/ffprobe, libvips (`vips`) | Installed in the worker image |
| Frontend | React + TypeScript, Vite, Tailwind CSS, shadcn/ui, TanStack Query, React Router, dnd-kit | Mobile-first (D23). Typed client from OpenAPI via `openapi-typescript` + `openapi-fetch`. |
| Backend tests | xUnit v3 on Microsoft Testing Platform (`dotnet test`), `WebApplicationFactory` for API tests | Testcontainers PostgreSQL arrives with the database baseline |
| Frontend tests | Vitest + Testing Library; Playwright end-to-end with phone (360×780, touch) and desktop (1280×800) projects | Both projects run in CI |
| Admin auth | OIDC authorization code + PKCE, server-side cookie session | Any OIDC provider; Authentik is the reference |
| Player | Python 3.13 (bundled CPython), httpx, cryptography, pydantic, psutil, Pillow | Bundled interpreter decouples the player from the OS Python |
| Playback | mpv on KMS/DRM, controlled over its JSON IPC, with a per-board profile | Confirmed on the Pi 4 by the hardware spike (#13, player-spec.md §7.2); Pi 5 pending (#29) |
| Device OS | Raspberry Pi OS Lite 64-bit (current Debian-based release at image build time) | Read-only overlay root, separate data partition |

## 4. Decision log

Decisions made in this blueprint. Items marked **Δ** change or refine `product-spec.md`. The spec should be updated to match when these are accepted.

| # | Decision | Rationale |
| --- | --- | --- |
| D1 Δ | Hostnames: `app.example.com` serves the dashboard and `/api/v1`; `device.example.com` serves `/device/v1` only. Both route to the same `api` container, which enforces host-to-route mapping. | Spec §4.1 asks for same-origin dashboard + API and a separate device hostname. One process is enough at this scale. |
| D2 Δ | The API container serves the built SPA. No separate frontend container. | One fewer container and proxy config, and cookies stay first-party. |
| D3 Δ | Media uploads go **browser → R2 directly** via a presigned PUT: `POST /media/uploads`, PUT to R2, then `POST /media/{id}/complete`. Replaces `POST /media/upload`. | Cloudflare caps proxied request bodies at 100 MB on Free/Pro plans, and the upload limit is 2 GB. It also keeps media off the control plane. |
| D4 Δ | Device access tokens are **opaque random tokens, stored SHA-256-hashed**, valid 15 minutes. Not JWTs. | Revocation becomes immediate (deleting the rows), with no signing keys to manage. A per-request lookup is trivial for hundreds of devices. |
| D5 Δ | The token exchange is two calls: `POST /device/v1/token/challenge`, then `POST /device/v1/token`. | Spec §4.4 asks for a server challenge. A single-use stored challenge prevents replay. |
| D6 Δ | A deployment has **one manifest per distinct display configuration** (`deployment_manifest`). Manifests are stored as exact bytes; the ETag is `sha256` of those bytes, and the body carries no hash of itself. | Spec §14.3 resolves display settings per device. Exact bytes let the device verify the body against the ETag. |
| D7 Δ | Editing a device's display settings re-resolves the manifest of its current desired deployment. The deployment stays the same, the manifest changes. The device compares **manifest hashes**, not deployment IDs. Since D26 a new rotation needs that rotation's renditions: once they exist the manifest points at them and the device downloads them before it activates; until then the change waits as a pending assignment and the device keeps its current manifest. | Rotating a screen should not require redeploying a campaign. Content snapshots stay immutable. |
| D8 Δ | Full inventory (OS, hardware, EDID) rides in the check-in every 15 minutes. No separate endpoint. | One less endpoint, same data. |
| D9 | When a device learns it is revoked, it stops playback, deletes its key, deployments and cache, and returns to the pairing screen. | Revocation is used for stolen or decommissioned screens. Re-pairing then needs a fresh admin claim. |
| D10 | A device belongs to at most one campaign. Deploying campaign B to a device removes it from every other campaign's targets. | Matches "exactly one desired deployment" (§9.4) and keeps "current campaign" truthful. |
| D11 | Rollback is `POST /deployments/{id}/redeploy`, which re-assigns an existing deployment. It creates no copy. | The device usually still has it cached, and history stays linear. |
| D12 | The renderer switches to a new deployment at the next item boundary. It does not cut the current ad. | Proof-of-play stays clean, and the switch is still atomic per item. The agent's activation wait allows for it: 60 s plus the longest item on screen (sync-protocol.md §8.2). |
| D13 | If the renderer cannot play any item of a newly activated deployment, the agent switches back to the previous one and reports `activation_failed`. | Bad content never blanks a screen. |
| D14 | Player releases ship as signed `tar.zst` bundles with an embedded CPython, installed as A/B directories on the data partition. A root-owned guard from the image rolls back unconfirmed releases. There is one global "current" release. | MVP self-update with automatic rollback (§18). Canary and per-device pinning are Phase 2. |
| D15 | `device_state` holds the latest check-in, updated in place. `device_heartbeat` samples history every 5 minutes. `playback_event` is partitioned monthly. | 300 devices × 2 check-ins/min is fine as updates, wasteful as an append-only log. Thirteen-month proof-of-play retention needs cheap partition drops. |
| D16 Δ | `GET /api/v1/organization` (the current one) replaces `GET /organizations`. Users are pre-created by email and bound to their OIDC subject on first login. | A single organization in the MVP; no invite system needed. |
| D17 | MVP device commands are `reboot` and `upload_logs` only. | The spec's check-in returns pending commands, and logs need a trigger. Nothing else is needed yet. |
| D18 | `device.location` is free text. | Filtering by location only needs text. A location entity is Phase 2 alongside groups. |
| D19 | Device logs live in journald (persistent, capped). `upload_logs` sends a compressed export. | No custom log files to rotate. |
| D20 | `/device/v1/media-urls` signs only checksums referenced by the device's desired manifest, the manifests whose hash it reports as active or previous (of deployments it has held), and the fallback in its `config.fallback` (rotated for the device, D26). | One device cannot pull another tenant's media. |
| D21 | Uploads use a single presigned PUT, up to 2 GB. | Ad videos are usually far smaller. Switch to S3 multipart only if large uploads prove unreliable. |
| D22 | The OpenAPI contract is code-first: generated at build time, committed as `packages/contracts/openapi.json`, and CI fails on drift. | Lowest-friction way to keep the web client and agent fixtures honest. |
| D23 Δ | The dashboard is mobile-first and fully usable on phone and desktop, with phone-primary and desktop-primary tasks defined in `product-spec.md` §15.7. Playwright runs every end-to-end test at both sizes. | Installers claim and check screens standing next to the TV. Retrofitting responsiveness costs far more than starting with it. |
| D24 Δ | The pairing screen shows a QR code for `https://app.example.com/devices/claim#code=<code>`. The server builds it and returns it as `claimUrl`. The code travels in the URL **fragment**, which never reaches servers, proxies or logs. The SPA keeps it in `sessionStorage` across the login redirect. | A scan-to-claim flow on a phone, with no typing. It exposes nothing new, because the code is already on screen. |
| D25 Δ | The local S3 store is **Garage** (single-node mode, region `auto`). For fully self-hosted media, Garage is the documented example instead of MinIO; any S3-compatible store still works (infrastructure.md §6.1). | MinIO stopped publishing community images in October 2025 and archived its community repository in 2026. Spec §4 and §23 named MinIO and now name Garage. |
| D26 Δ | **The server pre-rotates** content for rotated screens: rotated renditions of video and images, chosen for `device.rotation` when the manifest is resolved. The device never rotates media; it only draws its own screens (pairing, idle) rotated. Settled in #30: a rotated rendition is made from the rotation-0 rendition and keyed by its checksum, so a deployment's content stays fixed for every rotation. Rotations in use are queued when an asset is processed, missing ones when a deploy, a display change or the fallback needs them. 180° is pre-rotated too (one rule), and the Pi 5 uses the same path. A device whose renditions are not ready keeps its current assignment and plays on; the new one waits as a pending assignment. Design: database-schema.md §2.4 and §2.6.1, infrastructure.md §4.2, sync-protocol.md §9. | The Pi 4 can only rotate video 90° on the GPU, which drops frames at 1080p30 (spike #13, S2); its display planes do 0°/180° only and its ISP only flips. Normalizing on the server is principle 6 anyway. A rotation change now needs new files, which refines D7. |
| D27 Δ | The M5 exit demo runs the offline test for **4 hours** with a reboot in the middle, not 72. The 72-hour run (spec §19) and the 7-day renderer soak (#31) move to after M7 and run on the Pi in the pilot store with real campaigns. That one Pi runs the development image with Tailscale for remote access; production images keep no SSH (remote diagnostics is Phase 2, #163). | It catches the same failure kinds that show early (offline boot, token expiry, buffered proof of play, the reconnect upload) without holding the only test Pi for three days. The MVP should reach a test customer first; the long runs belong to the finished product, and a store gives them real content and real network conditions. |
| D28 Δ | Player releases are **signed offline on the release machine**, not in CI. The image carries two public keys: the primary release key and an offline recovery key (player-spec.md §9). Replaces signing in a protected CI `release` environment. | GitHub's required reviewers for environments are not available for private repositories on the current plan, and CI runs on the owner's machine (self-hosted runner), so a CI secret would add no protection. The recovery key means a lost primary key does not strand the fleet on its image. A cloud KMS or HSM can take over signing for the SaaS, using the recovery key for the switch. |
| D29 | The player image reserves a **second root slot**: an empty 6 GiB partition between `rootfs` and `SIGNORA_DATA`. First boot grows `rootfs` from its built 3 GiB to a fixed 6 GiB too (partition and ext4), and makes the table in one write with the slot and the data partition (player-spec.md §2.2). The slot is never formatted, mounted or filled. The OS updater itself (A/B with RAUC, Mender or our own) is Phase 2; a future OS image must fit 6 GiB (about 2x today's root). MBR is kept: `bootfs`, `rootfs`, the slot and `SIGNORA_DATA` use all four primary slots. Minimum card 32 GB (data about 17 GiB), as in product-spec.md; first boot refuses less than 8 GiB of data. | Today the OS changes only by re-imaging (D14 covers the app only), and the data partition takes the rest of the card, so a deployed Pi would have no room for a second root and every screen would need a site visit. A slot as big as today's root could not take a larger future OS, so both roots get a fixed 6 GiB. Reserving the space costs about 9 GiB more of the card than before, and must land before the first customer Pi ships. A GPT move (more partitions, labels) would need its own image-format change. |
| D30 Δ | Server images (`signora-api`, `signora-worker`, `signora-migrate`) are **built on the production host from a `v*` git tag** by `infrastructure/deploy/build.sh`, with local image names. There is no registry and no image build in GitHub Actions. Replaces building and pushing to GHCR in CI (infrastructure.md §4, §10). | Saves Actions minutes and needs no registry credentials or token to leak. The host builds from `git archive` of the tag, so the images match the tag exactly, and the previous tag's images stay on the host for rollback. Costs a few minutes of host CPU per release. |

## 5. Repository layout (as it will be created)

```
Signora/
├── Signora.slnx
├── apps/
│   ├── api/Signora.Api/            # ASP.NET Core host: SPA, /api/v1, /device/v1, health
│   ├── worker/Signora.Worker/      # Hangfire server: media pipeline, maintenance jobs
│   └── web/                        # React SPA (Vite); build output copied into the api image
├── packages/
│   ├── shared/Signora.Core/        # EF Core DbContext, entities, domain services, storage client
│   └── contracts/openapi.json      # Generated, committed
├── tests/
│   ├── Signora.Core.Tests/
│   └── Signora.Api.Tests/          # Integration tests on Testcontainers PostgreSQL, incl. cross-tenant suite
├── player/
│   ├── pyproject.toml              # uv workspace root: one uv.lock, one release artifact
│   ├── agent/signora_agent/        # each member (agent, renderer, common) has its own pyproject.toml
│   ├── renderer/signora_renderer/
│   ├── common/signora_common/      # Paths, IPC protocol, manifest model
│   ├── tests/
│   ├── systemd/                    # Unit files, tmpfiles.d, polkit rules
│   └── image/                      # Image build (pi-gen stage), first-boot scripts, update guard
├── infrastructure/
│   ├── docker/                     # Dockerfiles
│   ├── database/init/              # Role bootstrap script
│   └── cloudflare/                 # Terraform (deferred: set by hand, infrastructure.md §5)
├── docker-compose.yml
├── docker-compose.dev.yml
└── docs/
```

Directories are created only when code lands in them. `Signora.Core` is the only shared .NET project. The API and the worker both reference it, and neither has further internal layers.

## 6. Cross-cutting rules

- **IDs**: UUIDv7 everywhere. The API renders them as plain UUID strings. Checksums render as `sha256:<64 hex>` in the API and as bare hex on disk and in the database.
- **Time**: `timestamptz` and ISO 8601 with `Z` everywhere. The server is authoritative for time. The device reports `clockSynced`.
- **Tenant isolation**: EF Core global query filters, set from the session (management API) or the access token (device API). A save interceptor stamps and validates `organization_id`. Every tenant-owned endpoint gets a cross-tenant test (database-schema.md §3).
- **Audit**: every mutating management call and every security event writes `audit_log` in the same transaction.
- **Errors**: RFC 9457 problem details with a stable `code` (api-spec.md §5).
- **UI**: mobile-first, following the rules in `product-spec.md` §15.7. A UI change is done only when it passes the Playwright phone and desktop projects.
- **Work tracking**: GitHub milestones M0–M7 and the "Signora" project board. The docs own the design and the issues own the state of the work (`CLAUDE.md`, "Workflow").
- **Logging**: structured JSON to stdout (`AddJsonConsole`) on the server, journald on devices. No secrets, tokens, pairing codes or presigned URLs in logs. Use `Signora.Core.Logging.Redact`: codes appear masked (`AB**-****`), tokens as a SHA-256 fingerprint (`sha256:1a2b3c4d`), URLs without query or user info. The JSON console formatter is configured in `appsettings.json` (`Logging:Console:FormatterName = json`, scopes on, so every request log carries `TraceId`).

## 7. Milestones

Each milestone is a vertical slice that ends in a demo on real hardware and maps to the spec's acceptance criteria (§19). Run the hardware spike (player-spec.md §11) during M0–M1.

| Milestone | Delivers | Exit criteria |
| --- | --- | --- |
| **M0 Foundations** | Solution and web scaffolding with a responsive app shell, dev compose, CI (build, test, OpenAPI drift, Playwright phone + desktop), migrations baseline, OIDC login, bootstrap owner and org, audit log, tenant filter + cross-tenant test harness | Owner logs in locally on a phone-size and a desktop viewport. CI is green. A cross-tenant test fails when the filter is removed. |
| **M1 Pair a Pi** | Pairing, token and check-in endpoints. Agent identity, pairing and check-in. Renderer pairing screen with QR code, and idle screen. Devices page, claim (typed and QR), revoke, derived status. | §19 "Device onboarding" passes on a Pi 4 and a Pi 5, including scan-to-claim from a phone |
| **M2 Media and ads** | Presigned upload, worker pipeline (probe, transcode, thumbnails), media library, advertisement editor with preview and aspect warning | §19 "Advertisement management" passes. A 1 GB HDR phone video becomes a working H.264 rendition. |
| **M3 Playlists and deploy** | Playlist editor (`If-Match`), campaigns, deploy preview, deployment snapshot and manifests, deployment status page, redeploy | §19 "Playlist management" passes. A deploy to 3 devices with 2 rotations yields 2 manifests. |
| **M4 Sync and playback** | Manifest fetch with ETag, media URLs, resumable download + verify, staging, atomic activation, renderer playlists with fit (media arrives rotated, D26), sync status, proof-of-play | §19 "Deployment" and "Playback" pass, except the offline and power items |
| **M5 Resilience** | Production image (overlay root, data partition, watchdogs, boot config), cache eviction, activation fallback | 4-hour offline test with a reboot (D27; the 72-hour run waits until after M7). 20 random power pulls mid-sync with zero broken screens. |
| **M6 Updates** | Release build + offline signing (D28), release endpoints, updater, update guard | A remote update installs. A deliberately broken release rolls back by itself. |
| **M7 Hardening** | Rate limits, Cloudflare WAF/Access rules, backups, security checklist, runbooks | §19 "Security" passes, verified from outside the network |

## 8. Next documents

1. ~~Security threat model~~: done, `security.md`.
2. Epic and story breakdown from the milestones above, one milestone at a time. Issues cite the threat IDs they cover (`security.md` §7).
3. ~~Operations runbook~~: written, `runbook.md` (procedures are verified during the M7 demo, #222 and #224).
