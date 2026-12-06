# Signora Security Threat Model v1.0

A STRIDE pass over Signora's MVP design (technical-blueprint.md §8). It lists what is worth protecting, who might attack it, and each threat at each trust boundary, with the countermeasure the design already has, a gap, or an accepted risk.

- **Scope:** the MVP as specified in the other docs: pairing and device tokens, the device API, media URLs, player releases, a physically stolen device, the dashboard and management API, and the server and its operations. The pairing and device side gets full depth because M1 builds it; the rest gets one pass each.
- **How to use it:** each threat has an ID (`PAIR-3`). An issue that implements a countermeasure cites the IDs it covers and turns them into acceptance criteria and tests (§7). Gaps (§5) were fixed in the owning doc in the same change as this document; the milestone column says where the code lands.
- **Review it** when a trust boundary changes: a new endpoint group, a new kind of device-supplied data, multi-tenant SaaS, push channels, or anything in §6 moving out of "accepted".

## 1. Assets

| Asset | Where | Why it matters |
| --- | --- | --- |
| **Control of screen content** | The deployment chain: playlists → manifests → media URLs → device cache | Whoever controls it puts arbitrary images and video on public screens. The most damaging realistic outcome. |
| **Code execution on devices** | Player releases, the mpv invocation, the agent's file handling | Turns a screen into a foothold in the venue's network. |
| Device private keys | `/var/lib/signora/identity/device_key.pem`, one per device | Proves a device's identity; lets its holder fetch that device's content and report as it. |
| Device access tokens | Agent memory; `sha256` in `device_access_token` | 15-minute bearer credential for the device API. |
| Release signing keys | Primary: passphrase-encrypted file on the release machine. Recovery: offline only (D28) | Sign the code every device runs. |
| Dashboard sessions | `__Host-signora` cookie; the Data Protection key ring in `data_protection_key` (WEB-8) | Act as a user: deploy content, claim and revoke devices. |
| Tenant data | PostgreSQL, R2 | Media, playlists, device inventory, proof of play, audit log. |
| Server secrets | `./secrets/` on the host: database passwords, R2 key, OIDC client secret, tunnel token | Each opens a whole plane: the tunnel token alone lets its holder answer device requests (§4.7). |
| Venue network credentials | Wi-Fi profiles on the device's data partition | Leak with a stolen device. |
| Proof-of-play integrity | `playback_event` | Billing and reporting depend on it. |
| Availability of playback | Each device | Screens must keep playing through server outages and attacks on the server. |

## 2. Adversaries

| Adversary | Can | Cannot (by assumption) |
| --- | --- | --- |
| Internet attacker | Reach `app.example.com` and `device.example.com` through Cloudflare, from many IPs | Reach the host, the database or port 8081 (no inbound ports, infrastructure.md §2) |
| Passer-by at a screen | See and photograph the pairing code and QR code; place a sticker over the screen | Open the case unnoticed (assumed for screens in staffed areas) |
| Thief with the device | Read and modify the SD card, attach a keyboard and HDMI, run the device on another network | — |
| Malicious or compromised org member | Everything their role allows (api-spec.md §3.1) | Act outside their role or organization |
| Compromised device | Everything its credential allows on `/device/v1` | Read another device's or organization's data (D20, tenant filter) |
| Compromised server (API, worker, database or tunnel) | Change any content, any manifest, any release metadata | Sign a release (the server never holds the key) |
| Malicious media file | Whatever a parser bug in FFmpeg, libvips or mpv allows | — |

## 3. Trust boundaries

```mermaid
flowchart LR
  subgraph venue[Venue network]
    subgraph pi[Raspberry Pi]
      AG[agent<br/>user signora]
      RE[renderer + mpv<br/>user signora-renderer]
      AG <-->|B6 Unix socket| RE
    end
  end
  B[Browser<br/>org member] -->|B1 HTTPS + cookie| CF
  AG -->|B2 HTTPS + device token| CF
  CF[Cloudflare edge<br/>TLS, WAF] -->|B3 tunnel| API
  subgraph host[Server host, no inbound ports]
    API[api] --> PG[(PostgreSQL)]
    WK[worker<br/>FFmpeg, libvips] --> PG
  end
  B -->|B4 presigned PUT| R2[(R2)]
  AG -->|B4 presigned GET| R2
  WK <-->|untrusted media| R2
  REL[Release machine<br/>offline signing key] -->|B5 signed bundle| R2
  API --> IDP[OIDC provider]
```

| # | Boundary | What crosses it | Trust rule |
| --- | --- | --- | --- |
| B1 | Browser → API | Cookie-authenticated management calls, including device management (`/api/v1/devices`: create, update, claim, revoke) | Server re-reads role and tenant on every request; antiforgery on unsafe methods; device changes need Admin, and claims are rate-limited per user (PAIR-1) |
| B2 | Device → API | Unauthenticated pairing and token calls; token-authenticated device calls | Everything a device sends is untrusted input, including what a paired device sends |
| B3 | Cloudflare → API | All public traffic, over the tunnel | The API takes the client IP from `CF-Connecting-IP` only on a connection from a configured trusted proxy network (the production compose trusts only `cloudflared`'s static `edge` address, as a /32); on any other connection the header is ignored (NET-1); the per-IP limits (PAIR-6, PAIR-7, `/auth/*`) are only as good as this configuration, so the API warns at startup when it is missing |
| B4 | Clients → object storage | Presigned PUT (uploads) and GET (media, releases) | Short-lived, scoped URLs; devices verify every file's checksum |
| B5 | Release machine → devices | Release bundles | Devices trust only the release signature, never the server |
| B6 | Agent ↔ renderer | Local IPC | The renderer runs with fewer rights than the agent and writes only `screens/` |

## 4. Threats

Status: **Covered** (the design handles it; the reference is the spec to implement and test), **Gap** (changed in this document's PR, see §5), **Accepted** (see §6).

### 4.1 Pairing and claim (M1)

| ID | STRIDE | Threat | Countermeasure | Status |
| --- | --- | --- | --- | --- |
| PAIR-1 | S | Guessing an open pairing code to claim a stranger's screen | 40-bit codes, 15-minute expiry, single use; claim needs Admin and is limited to 10/min and 50/day per user; one `404 pairing_code_invalid` for unknown, expired and claimed codes (api-spec.md §4.2, §7) | Covered |
| PAIR-2 | S | Reading the code off the screen (or photographing it) and claiming it first | Only Admins of the instance can claim. After a claim the screen shows the claimed device name, so the installer sees a wrong claim at once; `device.claimed` is audited; revoke and re-pair undo it | Accepted (R7) |
| PAIR-3 | S | Typing the code of the neighbouring screen | Same as PAIR-2: the idle screen names the device it was claimed as | Covered |
| PAIR-4 | T | Pairing with a public key the attacker does not hold (someone else's) | Harmless: tokens need a signature from the private key | Covered |
| PAIR-5 | E | Getting an attacker-held device claimed into an organization (social engineering) | Needs an Admin to type the attacker's code. A claimed device only receives what is deployed to it | Accepted (R7) |
| PAIR-6 | D | Flooding `/device/v1/pairing` to fill the table or exhaust codes | Per-IP and WAF rate limits; `PruneAuthArtifacts` deletes unclaimed pairings after 24 h; 2⁴⁰ code space | Covered |
| PAIR-7 | D | **Legitimate installs hit the device limits.** An unclaimed screen asks for a code every 15 min and polls challenge + token every 5 s, so the old 10/hour pairing and 60/min token limits per IP stalled any site with 3 or more unclaimed screens behind one NAT | App and WAF limits sized for 25 unclaimed screens per IP: pairing 120/hour (burst 30), challenge + token 900/min, WAF 100 requests per 10 s | **Gap G1** |
| PAIR-8 | S | A **revoked** key starts a new pairing and gets claimed again | A claim of a pairing whose key has a credential in any organization, revoked or active, fails with the usual `404 pairing_code_invalid` (`POST /api/v1/devices/claim`, api-spec.md §4.2); the device learns it is revoked from its own signed `/token` poll. `/pairing` itself stays silent, so it reveals nothing | Covered (G2) |
| PAIR-9 | T, D | Unauthenticated `deviceInfo` is unbounded and later shown to Admins | Only the documented fields, bounded strings, 4 KB total; rendered as text | **Gap G3** |
| PAIR-10 | I | The code leaks through the QR flow (URL logs, referrers) | The code is in the URL fragment and in `sessionStorage` only (D24) | Covered |
| PAIR-11 | S | A sticker with a different QR code over the screen sends the installer to a phishing page | The typed code and the dashboard hostname are on screen too; the claim page is only on `app.example.com` | Accepted (R7) |
| PAIR-12 | R, D | Rate-limit hits flood the append-only audit log (`device.pairing_rejected`) | Audit a rejection at most once per client IP per hour | **Gap G4** |

### 4.2 Device tokens (M1)

| ID | STRIDE | Threat | Countermeasure | Status |
| --- | --- | --- | --- | --- |
| TOK-1 | S | Replaying a signed challenge | Challenges are single use (atomic `consumed_at`), valid 60 s (sync-protocol.md §3.3) | Covered |
| TOK-2 | S | Using the device key's signature for something else | Domain-separated signed message `signora-device-token-v1\n…` | Covered |
| TOK-3 | S | Forged or malleable signatures, or a degenerate public key | Strict Ed25519 verification (canonical encodings, low-order keys rejected) through a vetted library; public keys checked at pairing | **Gap G5** |
| TOK-4 | I | Probing pairing state or key existence without the key | `409`/`410`/`403` only after the signature verifies; `401 unknown_key` reveals only that a fingerprint is unknown. `/pairing` answers `409 device_has_credential` for a bound key, which needs the public key: the API never returns public keys, so only the device and the database hold them | Covered |
| TOK-5 | I | Token theft from logs, disk or the wire | TLS; logs redact tokens (blueprint §6); the agent keeps the token in memory only; the server stores only `sha256(token)` | Covered (G6) |
| TOK-6 | E | A stolen token used after revocation | Revocation deletes the device's token rows in the same transaction: the next request fails (D4) | Covered |
| TOK-7 | D | Challenge flooding | 900/min per IP for challenge + token together (sized by PAIR-7) plus WAF; challenges pruned every 15 min | Covered |
| TOK-8 | R, D | A revoked key hammering `/token` floods the audit log (`device.token_denied`) | Audit at most once per credential per hour | **Gap G4** |

### 4.3 Device API after pairing (M1, M4)

| ID | STRIDE | Threat | Countermeasure | Status |
| --- | --- | --- | --- | --- |
| DEV-1 | I | A device reads another device's or tenant's manifests or media | The tenant comes from the token; manifests resolve through the device's own `device_deployment` (`404` otherwise); media URLs only for checksums its manifests reference (D20): the open deployment, the ones it reports as active or previous and its `config.fallback`; any other checksum is `denied` without saying whether it exists | Covered |
| DEV-2 | E | Device routes reached through the app hostname, or the reverse | `RequireHost` per route group, plus WAF rules as an outer layer (D1, infrastructure.md §5.4) | Covered |
| DEV-3 | T, I | Check-in inventory (hostname, EDID, SSID) carries markup or huge strings into the dashboard | Bounded fields; rendered as text, never as HTML | **Gap G3** |
| DEV-4 | D | Log upload abuse: a compromised device uploads 10 MiB repeatedly into R2 | `/logs` takes one upload per `upload_logs` command delivered to that device (unique `command_id`); a retry, also a concurrent one, gets the existing `logId`, and the loser's object is deleted. Only an Administrator can issue commands (at most 5 open per device), so an upload needs a command someone issued (api-spec.md §8.7). The agent also runs each command once (`executed_command`, sync-protocol.md §10), so a redelivery uploads nothing | Covered (G7) |
| DEV-5 | T | Proof-of-play events pointing at another device's deployment, or at ads the device was never given | An event's deployment must have been assigned to the device, and its item, ad and checksum must be one item of that deployment; others are rejected and counted | **Gap G8** |
| DEV-6 | T | A device lies about its own plays or health | Device reports are self-asserted by design | Accepted (R5) |
| DEV-7 | D | Unbounded request bodies | 1 MB JSON limit, 10 MiB logs (counted while the body streams in, so a body over the cap is refused at the first byte over it and never buffered whole: api-spec.md §8.7), batch caps, at most 20 `commandResults` with bounded `error` strings (api-spec.md §2, §8) | Covered |

### 4.4 Media plane (M2, M4)

| ID | STRIDE | Threat | Countermeasure | Status |
| --- | --- | --- | --- | --- |
| MEDIA-1 | E, I | A crafted upload exploits FFmpeg or libvips, or uses an FFmpeg playlist demuxer (HLS, concat) to read local files such as `/run/secrets/*` into a rendition, or to fetch internal URLs | Input format and protocol allowlists on every `ffprobe`/`ffmpeg` call, untrusted libvips loaders blocked, worker hardening (infrastructure.md §4.1) | **Gap G9** |
| MEDIA-2 | I | A presigned URL leaks | 15-minute GET URLs, never stored, never logged with their query (blueprint §6). `ObjectStorage` logs nothing, and its `PresignedUrl` prints itself redacted; `/device/v1/media-urls` answers with `Cache-Control: no-store` and is tested at trace level; an expired URL is refused (tested against Garage). The dashboard's thumbnail and preview 302s bypass the framework's redirect logging (tested at trace level) | Covered |
| MEDIA-3 | I | A device keeps a media URL after revocation or unassignment | Valid until it expires (≤ 15 min); the content is shown on screens anyway | Accepted (R6) |
| MEDIA-4 | T | Tampered or truncated file reaches the screen | The device verifies size and SHA-256 before staging; the checksum came from a hash-verified manifest | Covered |
| MEDIA-5 | E | A manifest value injects mpv options (the per-file option string is comma-separated) or a path (`../`) on the device | The agent and renderer accept only validated values: checksum regex, `fit` enum, `#RRGGBB` colours, numeric durations; file paths come from the checksum, never from the manifest. Covered by `signora_common.manifest` and its tests (#119). The renderer finds a deployment by the 64 hex characters of the `active` link's target, never by following it, builds media paths from checksum and MIME type (`Deployment.path`), builds the per-file option string from the `fit` table and re-checks the colour and duration formats (`playlist.item_options`, #121) | Covered; G10 closed |
| MEDIA-6 | E | An upload is too large or a declared size lies | `uploads` refuses a declared size over `Media:MaxUploadBytes`; `complete` checks the object's size against it and deletes a mismatch (tested against Garage); the worker validates duration and pixel count (infrastructure.md §4.1). The presigned PUT stays valid for its hour, so the object can be replaced after `complete`: the worker checks the downloaded original's length against `size_bytes` and fails a mismatch as `size_mismatch`, not retried (infrastructure.md §4.1, tested) | Covered |
| MEDIA-7 | T, D | The renderer (a less trusted process behind B6) sends `item_error` `suspect_file` with a crafted or repeated checksum to make the agent delete good media, hash endlessly or re-download in a loop | The agent acts only on `sha256:<64 hex>` of a file that `active` or `previous` names, verifies one checksum at a time (at most 16 queued), debounces repeats (10 min after a good or unreadable file; none while a repair is pending), never deletes a file before a verified replacement exists (a mismatch only flags it), and keeps a file after a transient read error (sync-protocol.md §13.1) | Covered |

### 4.5 Player releases (M6)

| ID | STRIDE | Threat | Countermeasure | Status |
| --- | --- | --- | --- | --- |
| REL-1 | T, E | A compromised server pushes code | The device installs only bundles signed with a key the server never holds, checked against public keys in the read-only image (sync-protocol.md §12). Accepted: the 1 h presigned PUT outlives publish, so an admin or leaked URL can overwrite the live bundle; devices reject it (checksum) and block that version for 24 h, no code runs. Publish a new version instead. The key is unique per release (`releases/<id>/…`), so the PUT of a deleted release cannot overwrite a re-created one; an upload still running when its release is deleted leaves an orphan object nothing serves (removed by hand, api-spec.md §4.7) | Covered |
| REL-2 | T, E | A signed bundle with `../` or absolute paths, or links, writes outside its release directory | Extract with Python's `tarfile` `filter="data"`, into the release's own temporary directory, after the agent itself refused absolute and `..` names, hard links, devices, FIFOs, escaping or absolute symlinks and anything below a symlink (sync-protocol.md §12 step 4; `tests/agent/test_updater.py`) | Covered |
| REL-3 | T | The signing key leaks from the release machine | Signed offline, never in CI or on the server (D28): the primary key is a passphrase-encrypted file outside the repository and is decrypted only while `sign-release.sh` runs; the script signs only a clean build of a tagged commit; the recovery key stays offline | **Gap G11** |
| REL-4 | T | A compromised server or platform admin rolls devices back to an old, vulnerable signed release, or withholds updates | The signature covers the version, but devices accept any signed version | Accepted (R3) |
| REL-5 | T | Loss or compromise of the release key itself | A lost primary key is replaced by the offline recovery key, whose public key is already in every image (D28). Revoking a leaked key needs a new image (keys live in the read-only root). The 2026 recovery key was made on the release machine with the network off (no separate offline machine, player-spec.md §9), so malware already on that machine could take both keys. Its encrypted copy has been on offline media only since 2026-12-01, so losing the machine no longer loses both | Accepted (R4) |
| REL-6 | D | A broken release bricks screens | Update guard rolls back unconfirmed releases (D14) | Covered |
| REL-7 | E | A normal member or a stolen session gains platform admin and publishes a release | No API code path sets the flag, or accepts it in a request, except the first-start bootstrap, which makes the bootstrap owner (the operator of a self-hosted install) a platform admin and audits it as the platform event `user.platform_admin_granted`. Any other grant is SQL by an operator, and there is no endpoint or UI for it. Residual risk: the API connects as `signora_app`, which may UPDATE `app_user`, so a future write path or an injection could set the flag; there are no column grants (YAGNI) and review and tests are the guard. It is revoked by SQL too (`UPDATE app_user SET is_platform_admin = false ...`, infrastructure.md §10) and takes effect within the 60 s claims cache. A manual grant is not audited. Even a platform admin cannot make devices run unsigned code (REL-1). | Covered by code review and tests (`LoginTests`, `PlayerReleaseTests`); residual risk as described |

### 4.6 Physical device (M1, M5)

| ID | STRIDE | Threat | Countermeasure | Status |
| --- | --- | --- | --- | --- |
| PHYS-1 | S, I | A thief reads the private key from the SD card and impersonates the device | Revoke it: immediate (D4). The impersonator gets only that device's content and can only report as that device | Accepted (R1) |
| PHYS-2 | I | The venue's Wi-Fi password leaks from a stolen device | Stored in NetworkManager keyfiles on the data partition. Recommend a separate, isolated network for screens | Accepted (R1) |
| PHYS-3 | E | A keyboard on a production device reaches a login prompt (getty on another VT or the serial console), or reboots it | Production images start no getty anywhere (`getty@`, `serial-getty@` and `autovt@` masked, `NAutoVTs=0`, no `console=serial0`), have no SSH server and no login user, and lock every account; no key combination reboots (Ctrl+Alt+Del masked with its burst action off, Magic SysRq off) (player-spec.md §2.1; built by #147 and #166, proven on the Pi in #149) | **Gap G12** |
| PHYS-4 | T | The card is modified (boot config, `api_base_url`, root filesystem) and put back | No secure boot or disk encryption in the MVP | Accepted (R1) |
| PHYS-5 | I | A revoked device keeps its cache | On `403 device_revoked` the device wipes identity, deployments and cache (D9) | Covered |

### 4.7 Dashboard, management API and operations (M0, M7)

| ID | STRIDE | Threat | Countermeasure | Status |
| --- | --- | --- | --- | --- |
| WEB-1 | S | Session theft or fixation | `__Host-` cookie, `Secure`, `HttpOnly`, `SameSite=Lax`, new session on login (api-spec.md §3) | Covered |
| WEB-2 | T | CSRF on claim, revoke, deploy or a device command | Antiforgery header on every unsafe `/api/v1` method, `POST /devices/{id}/commands` among them | Covered |
| WEB-3 | T, I | XSS (which would also read the pairing code in `sessionStorage`) or clickjacking of claim and revoke buttons | React escaping, and security headers: a strict CSP, `frame-ancestors 'none'`, `nosniff`, `Referrer-Policy` | Covered (G13) |
| WEB-4 | E | Privilege retained after demotion | Role re-read every request, cached 60 s | Covered |
| WEB-5 | E | Cross-tenant access through the management API | Global query filters in one place plus the cross-tenant suite; foreign-key IDs from a request are resolved through a tenant-filtered query before they are written (database-schema.md §3) | Covered |
| WEB-6 | S | Open redirect through `returnUrl` | Local paths only (api-spec.md §3), checked at `/auth/login` and again when a denied login redirects to `/no-access?returnUrl=` (#178); tested in `AuthorizationTests`, `LoginTests` and the claim e2e | Covered |
| WEB-7 | S | An unverified IdP email binds to a pre-created user | Only `email_verified` binds (infrastructure.md §7) | Covered |
| WEB-8 | S, I | Whoever reads the **Data Protection key ring** (`data_protection_key`, database-schema.md §2.10) can forge a session or antiforgery cookie for any user. Readers: the database, an unencrypted dump, and the **worker**, which connects as `signora_app` too, so a worker compromise (MEDIA-1) reaches the ring | The keys are not encrypted at rest (no certificate to manage). The database has no published port (OPS-2), and backups are `age`-encrypted (OPS-3) | Accepted (R11) |
| WEB-9 | D | A signed-in user (or a stolen session) floods the management API and starves the database for everyone | `/api/v1/*` is limited to 600 / min per user (`signora:user_id`), the claim to 10 / min and 50 / day (PAIR-1); the 429 is `rate_limited` with `Retry-After` (api-spec.md §7). Unauthenticated requests are a 401 before the limiter, so they cannot use up a user's budget. Tested in `ApiUserRateLimitTests` (#228) | Covered |
| OPS-1 | T, S | The **tunnel token** leaks: its holder can run a connector, receive device traffic and serve manifests and media URLs of its choice | Token in a Docker secret file, not in `.env` or the environment; check the tunnel's connectors and rotate the token after a suspected leak | **Gap G14** |
| OPS-2 | E | Database reachable from outside | Internal-only Docker network, no published ports (infrastructure.md §2) | Covered |
| OPS-3 | I | Backups leak | `age`-encrypted to a public recipient, nothing written to disk in plaintext; the private identity is offline and only on the host for a restore, then shredded; separate bucket whose bucket lock rules stop a host compromise deleting or overwriting backups. The host token (R2 has no write-only token) can list and download ciphertext, which is unreadable without the identity (infrastructure.md §8) | Covered |
| OPS-4 | T | A compromised server or Cloudflare account changes screen content | Content is not signed end to end; the server is the authority for content | Accepted (R2) |
| OPS-5 | R | Audit rows altered or deleted | `signora_app` has `SELECT, INSERT` only on `audit_log` (database-schema.md §1) | Covered |

### 4.8 Network (M7)

| ID | STRIDE | Threat | Countermeasure | Status |
| --- | --- | --- | --- | --- |
| NET-1 | S, D, R | A client names any IP in `CF-Connecting-IP`, through another proxy or by reaching the API port directly: it gets around the per-IP limits (PAIR-6, PAIR-7) and writes false IPs into the audit log | The header is honoured only on a connection from a configured trusted proxy network, otherwise the connection address is the client IP; one place computes it (api-spec.md §2). Tests: `ClientIpTests` | Covered by #192 (the middleware) and #217 (the production compose that configures it) |

## 5. Gaps and where they were fixed

Each gap's design change is in the named doc as of this document's PR. The code lands with the milestone shown; the issue that builds that feature cites the threat IDs.

| Gap | Threats | Change | Doc | Lands in |
| --- | --- | --- | --- | --- |
| G1 | PAIR-7 | Device limits sized for 25 unclaimed screens per IP: pairing 120/hour (burst 30), challenge + token 900/min, WAF 100 per 10 s | api-spec.md §7; infrastructure.md §5.4 | M1 (app), M7 (WAF) |
| G2 | PAIR-8 | A claim never binds a key with a revoked credential (`404 pairing_code_invalid`) | api-spec.md §4.2; sync-protocol.md §3.2 | M1 (#43, closed) |
| G3 | PAIR-9, DEV-3 | `deviceInfo` and `inventory`: documented fields only, string length caps, 4 KB and 16 KB totals; device-supplied text is rendered as text only | api-spec.md §8.1, §8.2 | M1 |
| G4 | PAIR-12, TOK-8 | `device.pairing_rejected` at most once per client IP per hour; `device.token_denied` at most once per credential per hour | api-spec.md §6 | M1 |
| G5 | TOK-3 | Strict Ed25519 verification through a vetted library; public keys that are not valid, non-low-order points are rejected at pairing (`400`) | api-spec.md §8.1 | M1 |
| G6 | TOK-5 | The agent keeps access tokens in memory only | sync-protocol.md §3.3 | M1 (#46) |
| G7 | DEV-4 | `/logs` requires an `upload_logs` command delivered to the calling device; one upload each, retries idempotent | api-spec.md §8.7; database-schema.md §2.3 | M7 (#50: fixed) |
| G8 | DEV-5 | Playback events must match an item of a deployment assigned to the device; others are rejected and counted | api-spec.md §8.6 | M4 (#117) |
| G9 | MEDIA-1 | `ffprobe`/`ffmpeg` with `-protocol_whitelist file` and `-format_whitelist` (the allowed upload formats); only the JPEG, PNG and WebP libvips loaders, untrusted ones blocked; CPU and memory limits on the worker, a timeout on every run (`processing_timeout`, not retried) | infrastructure.md §4.1 | M2 |
| G10 | MEDIA-5 | Device-side validation of every manifest value used in a path or an mpv option | sync-protocol.md §6.2; player-spec.md §7.3 | M1 (agent paths), M4 (renderer, #121: closed) |
| G11 | REL-2, REL-3 | Safe tar extraction (done, #195); offline signing with an encrypted primary key and an offline recovery key (D28) | player-spec.md §9; sync-protocol.md §12 | M6 (REL-3 with #197) |
| G12 | PHYS-3 | Production images: no getty on any VT or serial console, `NAutoVTs=0`, every account locked | player-spec.md §2.1 | M5 (#147 builds it; closed when #149 proves it on the Pi) |
| G13 | WEB-3 | Security headers on every response, CSP on the SPA | api-spec.md §2 | M1 (#34) |
| G14 | OPS-1 | `cloudflared` reads the tunnel token from a Docker secret (`TUNNEL_TOKEN_FILE`) | infrastructure.md §3 | M7 (#217: in `docker-compose.yml`; verified from outside with the production deployment) |

## 6. Accepted risks

| # | Risk | Why it is accepted | Revisit when |
| --- | --- | --- | --- |
| R1 | **Physical access compromises that device.** The SD card holds the private key and Wi-Fi profiles in the clear, and its boot and root files can be changed. | Raspberry Pi 4 has no TPM; secure boot and disk encryption add provisioning cost the MVP cannot carry. The damage is limited to one device's identity, revocable at once, and to its venue's Wi-Fi (recommend an isolated screen network). | Pi 5 secure boot is evaluated, or devices go into unattended public spaces |
| R2 | **The server is the authority for content.** A compromised server, database, tunnel or Cloudflare account can change what screens show (not the code they run). | End-to-end content signing would need a second key outside the server for every publish. | Customers need content integrity independent of the operator |
| R3 | **Release downgrade and freeze.** A compromised server or platform admin can make devices install an older signed release, or withhold updates. | Needs a signed minimum version or TUF-style metadata. Only signed code can run, so the exposure is limited to known-vulnerable old releases. | Before the first release with a security fix |
| R4 | **Release key compromise needs re-imaging.** Public keys live in the read-only image. | A remote key-revocation path is complex. The primary key is encrypted and used offline, and the recovery key covers its loss (G11, D28). | Fleet size makes re-imaging impractical |
| R5 | **Device reports are self-asserted.** A compromised device can forge its own proof of play and health. | No hardware attestation on a Pi. It cannot forge another device's reports (G8). | Proof of play is used for billing |
| R6 | **Media URLs outlive revocation** by up to 15 minutes. | The media is public screen content. | Confidential content appears on screens |
| R7 | **Pairing trusts the person at the screen and the Admin.** A passer-by cannot claim a screen, but an Admin can claim the wrong screen or be phished with a sticker. | Single-organization MVP: Admins are trusted insiders, and the claimed name shows on screen right away. | Multi-tenant SaaS (codes then cross organizations) |
| R8 | **No certificate pinning on devices.** TLS relies on the system CA store and Cloudflare's certificates. | Pinning breaks on Cloudflare certificate rotation. | — |
| R9 | **One R2 token** (read and write on the media bucket) is shared by the API and the worker. | Scoping per process adds operational cost for little gain at this size. | The worker gets its own host |
| R10 | **The migration password is on the `efbundle` command line** inside the `migrate` container (`--connection` is its only input; no environment variable is read). | The container lives seconds, runs on an internal network, and anyone who can read its process list on the host already has the Docker socket, which is root-equivalent. The password is `signora_owner`'s, used only by migrations. | The host has other users, or the bundle accepts a connection from a file or the environment |
| R11 | **The Data Protection keys are stored in the clear** in `data_protection_key`, so anyone who can read the database or an unencrypted dump can forge session cookies (WEB-8). The worker is a second reader: it connects as `signora_app`, so a worker compromise (MEDIA-1) can read the ring and forge sessions. | At-rest encryption needs a certificate or key whose own storage would sit next to the database anyway. A compromised worker already has read and write on all tenant data as `signora_app`, so the ring adds little; a separate database role for the worker is deferred to the RLS/role-split work before multi-tenant. The database is internal-only (OPS-2), and backups are `age`-encrypted (OPS-3). A forged cookie still goes through the role check on every request (WEB-4). | The RLS/role-split work before multi-tenant, key custody moves to a KMS, or the database is shared with other operators |

## 7. Test obligations

What each milestone's issues must prove, by threat ID. "Test" means an automated test unless it says "on the Pi".

| Milestone | Must prove |
| --- | --- |
| M1 | PAIR-1 (one error for unknown, expired and claimed codes; claim rate limit), PAIR-3 (on the Pi: claimed name on screen), PAIR-6/7 (25 screens behind one IP pair and get claimed without a `429`), PAIR-8 (a revoked key's new pairing cannot be claimed), PAIR-9 and DEV-3 (oversized fields rejected, unknown fields dropped), PAIR-12 and TOK-8 (one audit row per window), TOK-1 (a challenge works once; concurrent use succeeds once), TOK-2, TOK-3 (non-canonical signature and low-order key rejected), TOK-4 (no pairing state without a valid signature), TOK-6 (revoke → next request `401`, next token `403`, device wipes, on the Pi), DEV-1 and DEV-2 (cross-tenant and cross-host cases for every `/device/v1` route), G6, G13 (header test on the SPA and API; the mobile navigation sheet works under the CSP) |
| M2 | MEDIA-1 (an HLS playlist and a concat file uploaded as video fail validation without reading local files), MEDIA-6 |
| M3 | WEB-2 (deploy, deploy-preview and redeploy refuse a request without the antiforgery header), DEV-1 (a manifest is built per device from the deploying tenant's snapshot: another tenant's campaign and devices answer `404` and `400`, with cross-tenant cases for both endpoints), WEB-5 (`GET /deployments`, `GET /deployments/{id}` and `POST /deployments/{id}/redeploy` answer another tenant's deployment with `404` and its devices with `400`, with cross-tenant cases), WEB-2 and WEB-5 for devices (`POST /devices/bulk-update` answers another tenant's device with `400` and changes nothing, with a cross-tenant case), MEDIA-5 (a manifest holds only ids, checksums, MIME types, numbers, the `fit` enum and `#rrggbb` colours; a playlist that would need anything else blocks the deploy) |
| M4 | DEV-1, DEV-7 and MEDIA-2 for the media URLs (another device's, another tenant's and unknown checksums are `denied` alike, the fallback is allowed, 101 checksums are `400`, the URL is not logged), DEV-1 and DEV-7 for the manifest fetch and the sync status (another device's or tenant's manifest is `404 deployment_not_assigned`, a report never changes another device's or a superseded row, bounded strings), DEV-5 (an event naming another deployment's item is rejected), MEDIA-4, MEDIA-5 (a manifest with `,`-bearing colours or traversal checksums is `manifest_invalid`), DEV-3 and WEB-5 for the dashboard and the device list (`GET /dashboard` and the list `desired`: device names, error codes and sync messages are rendered as text only, covered by the web test "renders device-supplied text as text, never as markup" in `dashboard.test.tsx`; another tenant's data never counts, with a cross-tenant case); MEDIA-7 (a malformed or unreferenced `suspect_file` checksum is ignored, a bad file stays until a verified download replaces it, repeats cost no re-hash or second download, a transient read error keeps the file; `tests/agent/test_sync.py`) |
| M5 | PHYS-3 (on the Pi: keyboard, VT switching and serial give no prompt) |
| M6 | REL-1 (bad signature, wrong key ID, unsafe key ID: `tests/agent/test_updater.py`; the API only stores the signature: `/api/v1/system/player-releases` answers `403` to anyone without the platform-admin claim, with cross-tenant cases, a publish checks the stored object's size, `DELETE` is refused for a published release and a recreated version gets its own key; `PlayerReleaseTests`), REL-2 (traversal, absolute, link, device and below-symlink entries refused; a kill at any point of an install leaves a bootable `current`: `test_updater.py`, `test_updater_crash.py`), REL-6 |
| M7 | NET-1 (a request from an untrusted address with `CF-Connecting-IP` is keyed and audited by its connection address; from a trusted proxy network the header is used), WEB-9 (the 601st `/api/v1` request of a user in a minute is `429 rate_limited` with `Retry-After`, another user is not limited, unauthenticated requests are `401` and not counted; `ApiUserRateLimitTests`), OPS-1, OPS-2 and §19 "Security", verified from outside the network; `infrastructure/checks/external-check.sh` (infrastructure.md §9.1) runs from a Codespace and covers OPS-2 (no open port on the origin IPs), OPS-1 (only the tunnel reaches the app), WEB-3 (headers and CSP on the SPA), the WAF part of PAIR-7/G1 (pairing `429` with `Retry-After`) and the §19 mapping |
