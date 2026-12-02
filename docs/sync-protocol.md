# Signora Device Synchronization Protocol v1.0

How a Signora Player becomes a trusted device, learns what to play, fetches it, switches to it safely, and reports back. Payload shapes are in [api-spec.md §8](api-spec.md#8-device-api-endpoints). Device-side implementation is in [player-spec.md](player-spec.md).

## 1. Principles

1. **The device pulls.** Every connection is outbound HTTPS from the Pi. The server never connects to a device.
2. **Desired vs reported.** The server says which manifest a device *should* play (`desired.manifestHash`). The device says what it *does* play (`active.manifestHash`). The protocol drives the two toward equality.
3. **Content-addressed and immutable.** Manifests are immutable and identified by the SHA-256 of their bytes. Media files are identified by the SHA-256 of their content. Anything with a known hash can be cached forever and verified locally.
4. **Playback never waits for the network.** The renderer only reads local files. Every protocol failure leaves the current content playing.
5. **Idempotent everywhere.** Every request can be retried safely: check-in is a state report, the manifest is a GET, sync status is last-write-wins, and playback events carry their own IDs.

## 2. Transport

| Aspect | Rule |
| --- | --- |
| Base URL | `api_base_url` from `/boot/firmware/signora/signora.toml`, e.g. `https://device.example.com` |
| TLS | System CA store, TLS ≥ 1.2, hostname verification on. HTTP is refused unless the dev flag `allow_insecure_http = true` is set (development images only). |
| Timeouts | Connect 10 s. Read 30 s for API calls, 60 s idle for media downloads. Activation: 60 s plus the longest item of the outgoing manifest (§8.2). |
| User-Agent | `Signora-Player/<version> (<model>)` |
| Compression | Requests: JSON bodies are sent uncompressed (the largest, a check-in with inventory, stays under about 20 KB), so the server decompresses nothing a device sends. The log upload is the one exception: its body is a gzip file (`Content-Type: application/gzip`, api-spec.md §8.7). Responses: `Accept-Encoding: gzip`. |
| Retries | Only on network errors, `429`, `502`, `503`, `504`. Honor `Retry-After`. Otherwise use exponential backoff with full jitter: `min(cap, base · 2^n) · random(0.5, 1.0)`. |
| Backoff | Check-in: base 30 s, cap 5 min. Downloads: base 5 s, cap 5 min. Token: base 5 s, cap 2 min. Proof-of-play upload: base 30 s, cap 5 min, and it retries every failure but `400` (§11). |
| Thundering herd | The first check-in after boot waits `random(0, 10)` s. Every interval is jittered ±10 %. |
| Clock | The device never validates server timestamps against its own clock. `serverTime` is used only to log skew. |

## 3. Device identity and pairing

### 3.1 Key material

- On first boot (no `/var/lib/signora/identity/device_key.pem`), the agent generates an **Ed25519** key pair with `cryptography`. It writes the private key as PKCS#8 PEM, mode `0600`, owner `signora`, using write-then-rename.
- `keyFingerprint = hex(sha256(raw 32-byte public key))`
- The private key never leaves the device and never appears in logs, inventory or uploads.

### 3.2 Pairing sequence

```mermaid
sequenceDiagram
  autonumber
  participant R as Renderer (TV)
  participant A as Agent
  participant S as Server
  participant U as Admin (dashboard)
  A->>S: POST /device/v1/pairing {publicKey, deviceInfo}
  S-->>A: 201 {code, displayCode, expiresAt, claimUrl}
  A->>R: show_pairing {displayCode, claimUrl, expiresAt, network}
  loop every 5 s until claimed or expired
    A->>S: POST /token/challenge
    S-->>A: {challengeId, nonce}
    A->>S: POST /token {challengeId, keyFingerprint, signature}
    S-->>A: 409 pairing_pending
  end
  U->>S: POST /api/v1/devices/claim {code, name, ...}
  S->>S: create device_credential(active) from pairing.public_key
  A->>S: POST /token (signed)
  S-->>A: 200 {accessToken, deviceId, organizationId}
  A->>A: write identity/device.json
  A->>S: POST /check-in
  S-->>A: 200 {..., device: {name, rotation}}
  A->>R: show_idle {deviceName}
```

Rules:
- **Device name:** the idle screen shows `device.name` from the latest check-in response (api-spec.md §8.2), so a rename in the dashboard reaches the screen within one check-in interval.
- **QR code:** the renderer encodes `claimUrl` as a QR code next to the typed code (decision D24). The code is in the URL fragment, so scanning it sends nothing new to any server.
- **Code format:** 8 symbols of Crockford base32 (`0-9 A-Z` without `I L O U`, so about 40 bits). Shown on screen as `XXXX-XXXX`. Codes are unique among unclaimed pairings, and the server retries generation on collision.
- **Expiry:** 15 minutes. The device may not have a synced clock yet (no RTC), so the agent passes `expiresAt` to the renderer on its own clock: `local_now + (expiresAt − Date)`, with `Date` from the same response (player-spec.md §8). On `410 pairing_expired`, the agent calls `/pairing` again with the **same key** and gets a new code. The screen updates without a flicker to black.
- **Single use:** the claim sets `claimed_at` and the code stops matching. Other open pairings for that fingerprint are deleted.
- **Rate limits:** see api-spec.md §7. If pairing returns `429`, the screen shows the last code until it expires, then "Pairing temporarily unavailable, retrying" with the retry time.
- **Already bound:** `/pairing` with a key that already has an active credential returns `409 device_has_credential`, and the agent goes straight to `/token`. This covers an agent that lost `device.json` but kept its key.
- **Revoked keys** are never bound again (security.md PAIR-8). `/pairing` does not reveal revocation (it is unauthenticated): it creates a pairing as usual, but a claim of that pairing returns `404 pairing_code_invalid`, and the agent's next signed `/token` poll gets `403 device_revoked` and wipes as in §3.4.

### 3.3 Access tokens

- Challenge: 32 random bytes, valid 60 s, single use (`consumed_at` is set atomically with `UPDATE … SET consumed_at = @now WHERE id = @id AND consumed_at IS NULL AND expires_at > @now`, where `@now` is the API's clock passed as a parameter, the same clock that set `expires_at`).
- Signature input: `"signora-device-token-v1\n{challengeId}\n{nonce}\n{keyFingerprint}"` (UTF-8). The domain-separation prefix prevents the key from signing anything else usable.
- Token: 32 random bytes, base64url. The server stores `sha256(token)` in `device_access_token`, hashing the base64url string's ASCII bytes exactly as sent in `Authorization: Bearer`, with `expires_at = now + 15 min` and updates `device_credential.last_used_at`.
- The agent refreshes when 80 % of the lifetime has passed (12 min), or immediately on `401 token_expired | token_invalid`. It refreshes at most once per failed request, so a broken token cannot cause a loop.
- Every authenticated request validates the token by hash lookup joined to an `active` credential. **Revocation is immediate** (decision D4).
- The agent keeps the token in memory only, never on disk or in logs. After a restart it signs a new challenge (security.md TOK-5).

### 3.4 Revocation as seen by the device

1. The next authenticated request returns `401 token_invalid`.
2. The agent refreshes the token. `POST /token` returns `403 device_revoked`.
3. The agent asks the renderer for a black screen, deletes `identity/`, `deployments/`, `cache/`, the `active`/`previous` links and the agent database, and restarts into first boot. That generates a new key and shows a new pairing code (decision D9).

`403 device_revoked` is the **only** response that wipes a device. Every other `4xx` or `5xx` keeps the current content playing.

## 4. Check-in cycle

```mermaid
sequenceDiagram
  autonumber
  participant A as Agent
  participant S as Server
  participant O as Object storage
  A->>S: POST /check-in {active, sync, health, ...}
  S-->>A: {desired, release, commands, config}
  alt desired.manifestHash == active.manifestHash
    Note over A: nothing to do
  else differs and not in backoff for that hash
    A->>S: GET /deployments/{id} (If-None-Match)
    S-->>A: 200 manifest (ETag = sha256 of body)
    A->>A: verify sha256(body) == ETag == desired.manifestHash
    A->>A: plan: missing checksums, space check, eviction
    A->>S: POST /media-urls {missing checksums}
    S-->>A: presigned URLs (15 min)
    A->>O: GET (Range resume) each missing file
    A->>A: verify sha256 + size, move into cache
    A->>S: POST /sync-status {staged}
    A->>A: atomic switch of active link, notify renderer
    A->>S: POST /sync-status {active}
  end
```

**Cadence.** Check-ins run every `checkInIntervalSeconds` (30 s), jittered, on a timer that is independent of sync work. A long download never delays check-ins, so the dashboard keeps showing the device online with progress.

**Desired is null.** No deployment is assigned. The agent keeps whatever is active (if anything) and the renderer keeps playing it. A device with nothing active shows the idle screen. Unassigning content from a screen is a Phase 2 feature: the MVP has no "clear" action, so redeploy something else instead.

**Config.** Intervals and the fallback reference in `config` take effect immediately and are persisted. `config.fallback` is the fallback rendition for the device's current rotation, or `null` while that rotated rendition is not `ready` (D26). The manifest's own `fallback` is a manifest asset like an item: it is part of the plan and gates the sync (the server only builds a manifest once that rendition is ready). `config.fallback` is best effort and never gates or aborts a sync: a change to it alone neither cancels a running sync nor re-syncs a finished manifest. It is fetched as a separate step when the engine is otherwise idle (also with `desired` null), verified like any file, with its own retry backoff (1 min doubling to 60 min, in memory). Its errors are logged, never reported as a sync failure. It never evicts (it is skipped when it does not fit); once cached it is protected from eviction.

**Server side of a check-in.** In one transaction it: updates `device_state`; samples into `device_heartbeat` (database-schema.md §2.3); applies `commandResults`; marks open `device_deployment` rows `active` when `active.manifestHash` equals their manifest hash; reads the desired manifest, pending commands and the current release. Target latency is 20 ms or less at p95.

## 5. Sync state machine (device)

```mermaid
stateDiagram-v2
  [*] --> Idle
  Idle --> FetchingManifest: desired ≠ active
  FetchingManifest --> Planning: manifest verified
  FetchingManifest --> Failed: manifest_invalid / hash mismatch
  Planning --> Downloading: missing files fit
  Planning --> Staged: nothing missing
  Planning --> Failed: insufficient_storage
  Downloading --> Staged: all files verified
  Downloading --> Failed: download_failed / checksum_mismatch (after retries)
  Staged --> Activating
  Activating --> Idle: renderer confirmed (active = desired)
  Activating --> Failed: activation_failed (reverted to previous)
  Failed --> Idle: backoff elapsed or desired changed
  FetchingManifest --> Idle: desired changed (abort)
  Downloading --> Idle: desired changed (abort, keep verified files)
```

- **One sync at a time.** If `desired` changes mid-sync, the current sync is aborted. Files already verified stay in the cache, because they are content-addressed and harmless. The new sync starts from `FetchingManifest`.
- **Failure backoff** is per manifest hash, stored in SQLite (`manifest_attempt`): 1 min, 5 min, 15 min, then every 60 min. A different desired hash resets it. `insufficient_storage` retries every 15 min, because space may free up as other manifests age out.
- **Error codes** (`sync-status` `errorCode`): `manifest_invalid` (hash or ETag mismatch, bad schema, a manifest for another deployment), `insufficient_storage`, `download_failed` (10 attempts per file, a denied checksum, or a manifest that cannot be fetched: 404, 5xx, network), `checksum_mismatch`, `storage_error` (an `OSError` on the data partition; not retried within the sync). A token that cannot be had is not reported; the check-in loop handles it. The backoff is stored as a wall-clock time and capped at 60 min when read, so a clock that stepped back cannot park a manifest.
- **Display-only changes** (same assets, new fit, background or resolution) go `Planning → Staged → Activating` in a second or so. A rotation change points the manifest at that rotation's renditions (D26), so the device downloads them like new content first.

## 6. Manifest format v1

### 6.1 Example

```json
{
  "schemaVersion": 1,
  "deploymentId": "0193a1c2-7d00-7e4b-9a51-6b0f3f8c2a10",
  "deploymentVersion": 5,
  "campaignId": "0193a1c2-6a00-7c11-8f2e-1d2a3b4c5d6e",
  "createdAt": "2026-11-15T10:00:00.000Z",
  "display": { "rotation": 90, "width": 1920, "height": 1080 },
  "fallback": { "checksum": "sha256:77aa...", "mimeType": "image/jpeg", "sizeBytes": 183211 },
  "items": [
    {
      "id": "0193a1c2-8100-7000-8000-000000000001",
      "advertisementId": "0193a1c2-5000-7000-8000-0000000000a1",
      "type": "image",
      "asset": { "checksum": "sha256:abc1...", "mimeType": "image/jpeg", "sizeBytes": 1234567,
                 "width": 1080, "height": 1920, "durationMs": null, "rendition": "image_1080p" },
      "durationSeconds": 15,
      "fit": "contain",
      "background": "#000000"
    },
    {
      "id": "0193a1c2-8100-7000-8000-000000000002",
      "advertisementId": "0193a1c2-5000-7000-8000-0000000000a2",
      "type": "video",
      "asset": { "checksum": "sha256:def4...", "mimeType": "video/mp4", "sizeBytes": 9876543,
                 "width": 1080, "height": 1920, "durationMs": 20000, "rendition": "h264_1080p30" },
      "durationSeconds": null,
      "fit": "contain",
      "background": "#000000"
    }
  ]
}
```

### 6.2 Rules

- **Serialization:** System.Text.Json with properties in declaration order, no indentation, `null`s included, UTF-8. The stored bytes are served verbatim. The device computes `sha256(body)` and requires it to equal the `ETag` and `desired.manifestHash`. Any mismatch is `manifest_invalid`, and the manifest is discarded. A weak ETag (`W/"<hex>"` for the API's `"<hex>"`) is accepted: a proxy that compresses a response weakens its ETag (Cloudflare does, #165), and the binding check is `sha256(body) == desired.manifestHash`, from the authenticated check-in. The API sends `Cache-Control: no-transform` on every device response (api-spec.md §2), so a proxy should not touch the bytes at all.
- **Fully resolved:** every item carries its final `durationSeconds` (images) or `null` (video: play to end), plus its final `fit` and `background`. The renderer needs no inheritance logic.
- **No URLs, no secrets.** Assets are referenced by checksum only.
- **Validation on device** (pydantic): `schemaVersion == 1`; at least one item; every checksum is `sha256:` + 64 lowercase hex; types and mime types come from the allowed set; `fit` is one of the four values; `background` matches `^#[0-9A-Fa-f]{6}$`; image items have an integer `durationSeconds` of 1 or more; video items have `null`. Cache paths are built from the checksum hex and the mime type's extension only, never from other manifest text, and every value that reaches mpv has passed these checks (security.md MEDIA-5). Unknown fields are ignored. An unknown `schemaVersion` is `manifest_invalid` with message `unsupported_schema`, and the device keeps playing.
- **Ordering:** `items` order is playback order. Item `id`s are the snapshotted `playlist_item` IDs and stay stable across redeploys of the same deployment.
- **The same asset may appear twice.** It is downloaded once.

### 6.3 Display resolution (server, at publish or display change)

| Field | Resolution |
| --- | --- |
| `rotation` | `device.rotation`. Item and fallback checksums refer to the renditions rotated for it (D26); the device rotates only its own screens |
| `width`/`height` | `device.resolution_override_*` if set. Otherwise the detected mode if it fits within 1920×1080. Otherwise (no mode detected, 4K, or any larger or wider mode such as 1920×1200 or 2560×1080) it falls back to 1920×1080, the mode the player forces at boot (player-spec.md §2.5; 4K TVs are driven at 1080p in the MVP). This is the *output mode* in landscape terms; media arrives already rotated (D26). |
| item `fit` | `advertisement.fit` → `device.default_fit` → `organization.default_fit` (the snapshot's copy, as of the publish) |
| item `background` | `advertisement.background_color` → `organization.default_background_color` (the snapshot's copy, as of the publish) |
| `fallback` | `organization.fallback_asset_id`'s `image_1080p` rendition for the device's rotation (its `rotated_rendition` for 90, 180 and 270), or `null` (the player's standby screen, the Signora wallpaper). A missing rotated fallback makes the assignment wait like a missing item (§9) |

## 7. Media fetch

1. **Plan.** `missing = distinct(item checksums ∪ fallback) − files present in cache with matching size`. Cached files are trusted by size, except files flagged for repair, which count as missing. Their full hash was verified on download, and the renderer's item errors trigger re-verification (§13.1).
2. **Space.** `needed = Σ size(missing)`. Run eviction (player-spec.md §6.5) until `free − needed ≥ 15 % of partition`. If that is impossible without touching protected files, fail with `insufficient_storage` (message carries needed and available bytes) and keep playing.
3. **URLs.** `POST /media-urls` in batches of 100. Request URLs lazily: one batch at a time, refreshing when a URL is within 2 min of `expiresAt` or a GET returns `400` or `403` (R2 refuses an expired URL with `403`, Garage with `400`).
4. **Download.** Up to 2 files in parallel, smallest first, so that small manifests activate fast. Each downloads into `cache/tmp/<hex>.part`:
   - If a `.part` exists, re-hash it, then `GET` with `Range: bytes=<partSize>-`. On `206`, append. On `200` (range ignored), truncate and restart. On `416`, verify what is there.
   - Hash while streaming, and `fsync` the `.part` every 16 MiB written: written bytes otherwise sit in the page cache for about 30 s, and a power cut would lose all of them (#167; the #149 demo lost an 89 MB part that way). At the end, require `size == sizeBytes` and `sha256 == checksum`, then `fsync(file)`, `rename` to `cache/sha256/<hex>.<ext>`, `fsync(dir)`, and insert a `cache_entry` row.
   - On a checksum mismatch, delete the part and retry once from zero. A second mismatch is `checksum_mismatch` (likely a storage or proxy problem).
5. **Progress.** `POST /sync-status {downloading, bytesDone, ...}` at most every 10 s, and on every file completion.

Downloads go directly to object storage (R2's S3 endpoint), never through the tunnel. The agent sends no auth headers to storage, because the presigned URL is the authorization.

## 8. Staging and activation

### 8.1 On-disk layout (data partition, `/var/lib/signora`)

```
deployments/<manifestHex>/manifest.json   exact bytes as received
deployments/<manifestHex>/ready           empty marker, written last
active   -> deployments/<manifestHex>      symlink
previous -> deployments/<manifestHex>      symlink
cache/sha256/<hex>.<ext>                   media, content-addressed
```

### 8.2 Activation algorithm

```
stage(m):
  write deployments/<m>/manifest.json   (tmp + fsync + rename + fsync dir)
  verify every referenced file exists with the right size
  write deployments/<m>/ready           (tmp + fsync + rename + fsync dir)
  report staged

activate(m):
  old = readlink(active)                          # may be none
  if old: symlink(old, previous.tmp); rename(previous.tmp, previous)
  symlink(deployments/<m>, active.tmp); rename(active.tmp, active); fsync(/var/lib/signora)
  send renderer {"type":"activate","manifestHash":m}
  wait ≤ 60 s + min(longest item of the outgoing manifest, 1 h) for renderer "activated" (first item
       on screen) or "activation_failed"; answers for other hashes are ignored
  on activated:  report active; record last_sync; gc_deployments()
  on failure or timeout: active ← old (symlink + rename; no link if there was none), previous ← what
                         it was before, send activate(old), report failed(activation_failed),
                         mark m failed (backoff)                                          # decision D13
```

- `rename(2)` of a symlink is atomic. After a power cut at any point, `active` points either to the old or the new complete deployment.
- **Boot check:** if `active` points to a directory without `ready`, with a manifest whose hash does not match its directory name, or with a file missing from the cache, the agent and the renderer both fall back to `previous` (the agent moves `active` to it; an invalid `previous` link is dropped). With neither valid, the agent removes the links and the renderer shows idle or fallback.
- **Renderer switch** happens at the next item boundary (decision D12). A long video delays the switch by at most its remaining length. "Activated" is reported when the first item of the new manifest is on screen (mpv's `file-loaded`). So the agent's wait is 60 s plus the longest item of the manifest that is on screen (a video's `durationMs`, an image's `durationSeconds`; at most 1 h of it), and 60 s without an active manifest or while the renderer shows a screen or the fallback (its last `status` is not `playing`).
- **The reported `active` follows the renderer, not the link.** The links move first, but the check-in's `active` and `previous` change only when `activated` arrived, so the server never marks a deployment active that is not on screen. A renderer that connects (or reconnects mid-activation) is sent `activate` for the manifest the agent wants played, and answers it; `show_pairing` and `show_black` withdraw that until the next `activate`.
- **A failed activation re-verifies the manifest's files.** After the revert and the `failed` report, for `all_items_failed` only (a `timeout` or `mpv_unavailable` is about the renderer, and a corrupt or slow-failing item ends in `all_items_failed`) and once a cut boot resume has been restarted, the agent re-hashes (SHA-256, in a thread, one file at a time, smallest first; a new `desired` or a shutdown stops it) every file of that manifest that is not already flagged for repair, including files `active` or `previous` name (a file of `active` may never have been on screen), and flags a bad one for repair (§13.1), so the retry after the backoff downloads it again. A file damaged in the cache before its first play would otherwise fail every retry. An intact manifest is not downloaded again. A boot-resume failure does not run this check (its manifest is the deployment on disk, and the item errors of §13.1 cover it).
- **Rollback restores both links.** `active` goes back to the old deployment and `previous` to what it was before the switch (not left equal to `active`). The switch works from the confirmed in-memory state, so a switch or revert that failed half way on disk is corrected by the next one. Without an old deployment (a first deployment that failed or timed out) the agent sends `show_black`, so a renderer that started it stops; the next `show_idle` brings back the idle screen. A revert that cannot write is `storage_error` (failed report, backoff).
- **Nothing is reported active before the renderer confirmed it in this run.** At boot the agent asks the renderer to play `active` and waits like for any activation; on `activation_failed` it falls back to `previous` (which then stops being a rollback target) or to idle, and reports `activation_failed` with backoff for each hash that failed (the report only while that hash is the desired one, or none is known yet). No answer in time, or `mpv_unavailable`, is about the renderer, not the deployment: the links stay and the agent asks again after 5 s (the renderer plays `active` by itself once it runs). No answer at all three times over means the renderer is stuck on that deployment: the fourth timeout falls back like a refusal. This resume runs beside the sync loop, so a new deployment downloads meanwhile, and its activation replaces a resume that is still waiting: it asks the renderer itself and, if it fails, rolls back to the deployment on disk, which the resume then confirms again. A boot failure found before the first check-in answer is reported and backed off; that first answer drops the report if it wants another manifest or none. A device that paired again has no content: both links are dropped, gc removes the directories, and nothing is activated or reported until the new server sends a `desired` manifest (player-spec.md §7.3). A persisted `staged` or `failed` sync report (the agent restores it at boot) for the hash that is `active` and that the renderer just confirmed is stale (the power was cut during the activation wait): the confirmation replaces it with an `active` report, sent and persisted, so the check-in shows `idle`. A report for any other hash stays until its sync ends.
- **`staged` is reported after the directory and its `ready` marker are written** (§5 order), not when the downloads are verified.
- **One activation at a time.** It is not aborted by a newer `desired`: the engine finishes (or rolls back) and then syncs the newer manifest. A shutdown during the wait puts the old links back too, so a stopped agent never leaves a deployment active that nobody saw on screen. Answers for hashes the agent no longer waits on (a superseded `activate` is answered `active_mismatch`) are ignored; on `all_items_failed` the renderer has restarted the old deployment itself, so `activate(old)` is answered at once.
- **Backoff covers activation.** A manifest's attempts are forgotten only when it is active, so repeated activation failures back off 1, 5, 15, then 60 min like any failed sync.
- `gc_deployments()` deletes `deployments/*` directories other than `active`, `previous` and the one currently staging. It runs at boot and after each successful activation, reading the links from disk. A failed activation's directory stays until the next success.
- Activation also bumps `cache_entry.last_used_at` of the manifest's files and records `kv.last_sync_at`.

## 9. Server-side deployment state

```mermaid
stateDiagram-v2
  [*] --> pending: deploy / redeploy / display change
  pending --> downloading: sync-status downloading
  pending --> staged: sync-status staged
  pending --> failed
  pending --> active: sync-status active, or check-in active.manifestHash matches
  downloading --> downloading: progress
  downloading --> staged
  downloading --> failed
  downloading --> active: sync-status active, or check-in active.manifestHash matches
  staged --> staged
  staged --> downloading: re-download after a failed check
  staged --> failed
  staged --> active: sync-status active, or check-in active.manifestHash matches
  failed --> failed: error updated
  failed --> downloading: device retries
  failed --> staged: retry with everything cached
  failed --> active: device retries and succeeds
  active --> pending: display change re-resolves manifest
  pending --> [*]: superseded
  downloading --> [*]: superseded
  staged --> [*]: superseded
  active --> [*]: superseded
  failed --> [*]: superseded
```

An `active` row ignores every report but a repeated `active`; every other row accepts every report (the arrows above are the ones a player sends). Superseding closes the row (`superseded_at`) and does not change its last status, which keeps history readable.

**Waiting for rotated renditions** (D26). An assignment whose device rotation lacks renditions creates no row here. It waits in `device_pending_assignment` (`preparing`, or `failed` with `rendition_failed`) while the open row, its manifest and the device's sync stay exactly as they were, so the device keeps playing and can still fetch what it plays (D20). When the renditions are ready, the worker makes the assignment as a deploy would: a new `pending` row, or the open row repointed for a display change (D7). The dashboard shows "Preparing media" for such a device. After a rotation change the device draws its own screens in the new rotation at once (`device.rotation` in the check-in), while its content stays in the old rotation until the new renditions arrive.

## 10. Commands

| Type | Payload | Device action | Result |
| --- | --- | --- | --- |
| `upload_logs` | `{ sinceHours: 1..168 }` (default 24) | `journalctl -o json --since -<h>h` for the units `signora-*` and `systemd-timesyncd`, and for the kernel (`_TRANSPORT=kernel`), merged by timestamp → gzip, capped at 10 MiB (oldest entries cut) → `POST /logs` | `{ logId }` or `{ error }` |
| `reboot` | `{}` | Report `succeeded` in the **next** check-in, *then* `systemctl reboot` via polkit. Persisted as `pending_reboot_command` (`{ id, bootId, at, mono }`) so the result is sent before rebooting. | `{}` |

Commands are executed once each: the agent records executed command IDs in SQLite and ignores redelivery. Unknown types return `failed` with `{ error: "unsupported_command" }`.

**On the wire** (api-spec.md §8.2 has the shapes). Each check-in answer carries the `commands` the server takes out of `pending` for that device (`{ id, type, payload }`, oldest first, at most 5): the server delivers each command once and never again, even to concurrent check-ins of the same device, so a command whose answer was lost in transit is simply never seen by the agent and expires after 24 hours. The agent reports each command in `commandResults` of a *later* check-in: `{ commandId, status: "succeeded" | "failed", result? }`, with `result` `{ logId }` or `{ error }` (the error at most 200 characters). The agent keeps an unsent result in SQLite and repeats it in every check-in until one has returned `200`; the server applies a result only to a `delivered` command of that device and ignores the repeat. Only `logId` and `error` are read, and the server stores `logId` from its own record of the upload.

**`upload_logs` order.** (1) Record the command ID as executed. (2) `POST /logs?commandId=<id>` (api-spec.md §8.7): `201` or `200` gives the `logId`; `404` means the command is no longer this device's to answer (expired, or revoked and re-claimed), so report nothing and drop it; `413` means the bundle was over the cap, so cut older entries and retry once, then report `failed` with `{ error: "too_large" }`; `409 upload_in_progress` means another upload for the command is running (an earlier try of this agent that the server has not finished with), so wait and retry like a network error; a network error or `5xx` retries with the backoff of §2 until the command expires. (3) Report `succeeded` with `{ logId }`, or `failed` with `{ error }`. A retried upload for the same command is safe: the server returns the first `logId`.

**How the agent does it** (`commands.py`, #220). The journal is two `journalctl` calls (`--reverse`, newest first) merged by `__REALTIME_TIMESTAMP`: `-u … -k` in one call matches nothing (matches of different fields are ANDed) and `-k` also means "this boot only". Entries are streamed line by line (one over 256 KiB is dropped) and gzipped in members of 512 KiB of text, so memory stays bounded. Reading stops at the 10 MiB cap or at the 90 s deadline and keeps what it has: the **newest** entries, never nothing. The bundle is written oldest first (chronological inside and across members; the concatenation of the members is one gzip file). A bundle cut short is not marked in the result (the server reads only `logId` and `error`); the agent logs it. Errors reported as `failed`: `journal_forbidden` (journalctl says it has insufficient permissions, or that it is not showing other users' messages: the account is not in `systemd-journal`, as on a device from an earlier image, which needs a reflash), `journal_empty` (no entry at all: an empty bundle is never a success), `journal_timeout` (the deadline passed before one entry was read), `journal_failed`, `journal_unavailable`; then `too_large`, `upload_refused` (any other `4xx`), `invalid_response`, `upload_timeout` (not accepted 24 hours after the command *arrived*, when it has expired) and `interrupted_by_reboot` (below). The upload runs in its own task, one command at a time, so a slow upload never delays a check-in. The request is not counted by the watchdog (player-spec.md §6.3): the body goes out in 64 KiB chunks, so httpx's write timeout catches a stalled connection, and an overall limit of 15 minutes per try ends a stuck one (retried like a network error). It is not persisted beyond the executed id: an agent restart during an upload loses that command, which expires on the server and can be issued again (the rule for a power cut above).

**`reboot` order** is as in the table above: the `succeeded` result is sent in the next check-in, then the device reboots. The agent persists `pending_reboot_command` (the command id, the boot id, the arrival time as wall clock and as monotonic time) in the same SQLite transaction that records the command as executed and stores its `succeeded` result. Only after a check-in that carried the result returned `200` does it run `systemctl reboot`. The boot id makes it once: a record from an earlier boot is dropped at the next check-in instead of rebooting again, and a record in the current boot (killed between the `200` and the reboot, or a failed `systemctl`) reboots on the next check-in. A boot id that cannot be read right now keeps the record and decides later; a device that cannot read it when the command arrives fails the command with `boot_id_unavailable`. A record older than a command lives (24 hours on the monotonic clock of that boot, which an NTP step does not move) is dropped without rebooting. **Uploads never hold a due reboot back for more than 5 minutes:** while one runs or is queued the reboot waits; 45 s before the five minutes are over the agent stops the running and queued uploads and stores `failed` with `{ error: "interrupted_by_reboot" }` for each (an upload that has stored its result already keeps it), these results get that one check-in, and then the device reboots whether or not it returned `200` (the results stay in SQLite and go up after the boot). A database error while reading or clearing results, or while checking for a reboot, is logged: no results are sent that time, none are lost, and the check-in loop goes on. A command delivered but never executed because the device lost power first is not redelivered; an administrator issues it again.

## 11. Proof of play

1. The renderer emits `play_ended` over IPC for every item that started, with `status` set to `completed` (natural end or image duration elapsed), `interrupted` (switch, shutdown or restart) or `failed` (decode or open error). The event ID is a UUIDv7 generated at `start-file`.
2. The agent appends the events of one socket read to SQLite (`playback_event` buffer, `INSERT OR IGNORE` by `id`) in one transaction, and sends the IPC `ack` only after it committed, in batches of at most 1000 ids. A crash between commit and `ack` loses nothing (the renderer sends the events again at its next connection) and doubles nothing (a repeated `id` is ignored). Events the database could not take are not acked and stay with the renderer, which sends every event still unacknowledged after 60 s again (at most once per 60 s each, a batch of at most 100 per second), at every connection and from then on. The agent opens its database as soon as the device has an identity, before the first token, so an offline boot loses nothing; while a device is pairing there is none and nothing is acked. Resent events are ignored by id.
3. Every `playbackUploadIntervalSeconds` (5 min, bounded to 30 s..1 h, jittered ±10 %), and again after a failure with the backoff of §2, the agent uploads the oldest ≤ 1000 events and deletes them on `200` (accepted, duplicates and rejected alike: the answer covers the whole batch). It repeats until the buffer is empty. One loop, one request at a time. Proof of play is an explicit exception to §2's retry list: any failure except a `400` (a network error, `401` after one token refresh, `403`, `404`, `429`, `5xx`) keeps the batch and backs off, because losing events to a misconfigured server costs more than retrying. A `400` means the server refused the whole batch, which a retry would not change: the agent deletes it and counts its events as dropped, so it cannot block the queue.
4. The buffer is capped at 200,000 events (about 35 days at one event per 15 s). On overflow the oldest are dropped in the same transaction as the insert. The running total is kept in SQLite (`kv.dropped_playback_events`) and reported in `health` as `droppedPlaybackEvents`. The check-in also carries `currentItem` (the item `status` names, with the `startedAt` of its `play_started` and the advertisement from the manifest on disk; the renderer sends the `play_started` of the item on screen again when it connects, so an agent restart does not blank it) and `lastPlaybackError` (the last `item_error`, with the agent's time; both are kept for the life of the agent process, across sessions).
5. `clockSynced` is recorded per event at start time.

## 12. Player self-update

Steps 1-6 are the agent (`signora_agent.updater`, `signora_agent.releases`); steps 7-8 are the guard. Whatever is read from the server is checked before it is used: `version` is `MAJOR.MINOR.PATCH` (each part `0` or without a leading zero, at most 9 digits; anywhere else is ignored), `sha256` is 64 lowercase hex, `sizeBytes` is 1 to 512 MiB, `signingKeyId` is `[A-Za-z0-9][A-Za-z0-9_-]{0,63}` (as the API checks it), and `url` is `https` (`http` only with `allow_insecure_http`) without user info.

1. The check-in returns `release.version`. If it differs from the running version, no release is pending (`state.json`, below) and that version has not failed within the last 24 h, the agent calls `GET /release`. The version in that answer is the one installed (the server may have published again since). A `204` or the running version ends it. The release `current` names is the running one only while the agent runs from it; an agent without a `releases/current` link (a development setup) never updates itself.
2. The agent downloads `url` into `releases/tmp/<version>.tar.zst.part`, with resume (the media path of §7: `Range`, `fsync` every 16 MiB, a fresh URL from `GET /release` when storage answers `400` or `403`), and verifies `sizeBytes` and `sha256` while it streams. A mismatch deletes the part and downloads once more; a second one is a bad release (`checksum_mismatch`). An object shorter than `sizeBytes` (the stream ends short and the `Range` request for the rest answers `416`) or longer than it counts as a mismatch too.
3. Only then it verifies `signature` (Ed25519, standard base64 of the 64 bytes) over `"signora-release-v1\n{version}\n{sha256}"` with the public key in `/etc/signora/release-keys/<signingKeyId>.pub` (a PEM `SubjectPublicKeyInfo` file, as `openssl pkey -pubout` writes it). Every key in that directory is trusted (D28); the ID names the file, so an ID that is not a plain file name is refused without opening anything. An unknown or unreadable key, a key that is not Ed25519, or a wrong signature means the release is never installed (`signature_invalid`).
4. It extracts into `releases/<version>.tmp/` (`zstd -d` into `tarfile`'s stream reader, `filter="data"`), then checks that `VERSION` equals the version and `bin/signora-agent` and `bin/signora-renderer` are executable files, `fsync`s every file and directory, and renames the directory to `releases/<version>/` (security.md REL-2). Before the filter, every entry is checked: absolute names, `..`, hard links, devices, FIFOs, symlinks that are absolute or resolve outside the release, and any entry below a symlink refuse the whole bundle (`bad_archive`), as do more than 1 GiB unpacked, more than 100,000 entries and trailing data after the archive. Symlinks inside the release stay allowed: the bundled Python has about a thousand. The unpacking runs in batches, so a stuck disk shows to the watchdog.
5. It switches to the new release in an order that survives a kill between any two steps: (a) `releases/state.json` (below) with `current = <version>`, `previous = <the release that runs>` and `pending = <version>`, `pendingSince = <now>`, (b) the `previous` link, (c) the `current` link, each `symlink(tmp) → rename → fsync` with a relative target (`current -> 1.1.0`). An old `confirmed-<version>` is removed first, and a leftover `releases/<version>/` that neither link names (a release the guard rolled back, or one published before a kill) is deleted before unpacking, whatever `state.json` says. Then it starts `signora-update-guard.service` and restarts `signora-renderer` and `signora-agent` (all `systemctl … --no-block`, allowed by polkit, player-spec.md §3). After (a) alone, or after (b), the old release still boots and the guard (started by the old agent, below, or at boot) sees that `current` does not name `pending`: it rolls back at once to the `previous` it finds in `state.json`, which is the old release (the link is left alone and nothing restarts; it records a failure and clears `pending`); after (c) the new release runs under the guard.
6. The new agent confirms health once it has (a) completed a check-in **and** (b) received a renderer `status` showing `playing`, `idle` or `pairing` (not `fallback` or `black`), both within 180 s of its start, and only when `state.json` still has `pending` equal to its own version. Confirmation writes `releases/confirmed-<version>` (an empty file, `atomic_write`) and then deletes every release directory other than the ones `current`, `previous` and `state.json` name (names of the form `MAJOR.MINOR.PATCH` only, plus `*.tmp` leftovers and other `confirmed-*` markers). An agent that starts while `pending` is set, whether it names another release (a kill after 5(a) or 5(b)) or the agent's own (a kill after 5(c) before the guard started, or a `systemctl start` of the guard that failed), starts `signora-update-guard.service` itself, because it never updates while a trial is pending; starting a guard that already runs does nothing. The guard must therefore cope with being started when the links were never switched: rolling back to `previous` from `state.json` is then a no-op for the link that still records the failure and clears `pending`. An agent that is not healthy in time writes nothing and leaves the rollback to the guard. The agent never writes `state.json` while `pending` is set and never starts an update then.
7. `signora-update-guard` (root, from the image) waits for that file. On timeout it points `current` back at the `previous` named in `state.json`, records the failure under `failed` (reason `health_timeout`), clears `pending` and `pendingSince`, and restarts both services (only when it moved `current`: otherwise the running release is the right one and a restart would blank the screen). Release names in `state.json` are used only when they are `MAJOR.MINOR.PATCH` (what the agent writes; the bootstrap release is named after its `VERSION`), and a rollback target needs an executable `bin/signora-agent`; with none the guard leaves the links, records the failure, clears `pending` and exits non-zero. If the `current` link does not name the pending release (step 5 was cut short), the guard does not wait and rolls back at once; a link that already names `previous` is left alone. The old agent reports `update.failedVersion` at its next check-in.
8. The guard also runs at boot when `pending` is set, which covers a power cut during the trial.

**`releases/state.json`** is the contract between the agent and the guard. It is replaced whole (tmp + rename), by whoever changes it:

```json
{
  "current": "1.1.0",
  "previous": "1.0.0",
  "pending": "1.1.0",
  "pendingSince": "2026-12-01T10:00:00Z",
  "failed": { "1.2.0": { "at": "2026-12-01T09:00:00Z", "reason": "signature_invalid" } }
}
```

- `current`, `previous`: release directory names under `releases/`, or `null`. They name what the links name once step 5 has finished; the guard's rollback sets the `current` link to `previous` as written **here** (never the other way round), so it is right after any partial switch. The first update creates the file with the running release as `previous`. A bootstrap release may have any directory name; the agent only ever writes `MAJOR.MINOR.PATCH` names itself.
- `pending`, `pendingSince`: the release on trial and when it started (UTC, `Z`), or `null`. Only the agent sets them, only the guard clears them. A missing file, or `pending: null`, means no trial.
- `failed`: version → `{at, reason}`, `at` in UTC with `Z`. The agent writes `signature_invalid`, `checksum_mismatch` and `bad_archive` (never `pending` at the same time); the guard writes `health_timeout`. The guard may run before the clock is set (the root is read-only, so a boot starts at the image's date): when `/run/systemd/timesync/synchronized` is absent it adds `"clockSynced": false` to its entry. Such an entry counts as a failure within the last 24 h, whatever its `at`; the agent, once its own clock is synced (`NTPSynchronized`), replaces `at` with its now and drops the flag, before it next decides on an update. A version that failed less than 24 h ago (measured either way from the device clock, which may have been wrong) is not downloaded again. At most the 16 newest entries are kept. The check-in's `update.failedVersion` and `failedAt` are the newest entry, unless it is the running version (it ran after all); `update.pendingVersion` is `pending`. Reasons are not sent.
- An unreadable or invalid file is treated as empty. Unknown keys and malformed entries are dropped when the agent next writes the file.

Failures that may pass (network, the server, a full or broken disk, an invalid description from the server) are not recorded: the agent waits (30 s doubling up to 5 min, or an hour after a disk error) and the next check-in tries again. A cancelled or killed update leaves `.part` for resuming and at worst a `<version>.tmp` directory, which the next attempt (or a confirmation) removes; `current` never points at a partial tree.

There is one global current release (decision D14). A downgrade is just a different current version.

## 13. Failure matrix

| Failure | Detection | Device behavior | Reported as |
| --- | --- | --- | --- |
| No network / DNS / TLS failure | request error | Keep playing. Check-in backs off up to 5 min. | Server: `offline` after 90 s |
| Server `5xx` / `503` | status | Same as above, honoring `Retry-After` | — |
| Token rejected (`401`) | status | Refresh once. If refresh fails non-terminally, back off. | — |
| Device revoked (`403 device_revoked`) | `/token` | Wipe and re-pair (§3.4) | Server: `revoked` |
| Manifest hash mismatch / invalid | verify | Discard, keep playing, backoff | `sync failed manifest_invalid` |
| Presigned URL expired mid-download | `400` or `403` from storage | Fetch a new URL, resume | — |
| Download stalls | 60 s no bytes | Abort the request, resume with backoff | progress stops; `download_failed` after 10 attempts |
| Checksum mismatch | verify | Retry once, then fail | `checksum_mismatch` |
| Not enough space | planning | Evict LRU. If still short, fail and keep playing. | `insufficient_storage` |
| Disk I/O error / read-only remount | `OSError` | Keep playing from memory and cache if possible | `status=error`, `storage_error` |
| Item fails to play | renderer `item_error` | Skip to the next item, record a `failed` event | `lastPlaybackError` → `degraded` |
| All items fail | renderer | Show fallback | `status=fallback` → `degraded` |
| New deployment unplayable | `activation_failed` from the renderer, or no answer within 60 s + the longest item on screen | Revert to the old deployment (D13) | `activation_failed` |
| Cached file corrupt | renderer `item_error` (`suspect_file`, `decode_failed` or `open_failed`) | Agent re-hashes that file (§13.1). On a mismatch: flag it for repair and download a verified replacement over it. The bad file stays until then. | `lastPlaybackError` (the item error's code) and the check-in `sync` block; no `sync-status` for the deployment on screen |
| Renderer hung | systemd watchdog (5 s) | Restart within 10 s, resume from item 0 | `interrupted` event |
| Agent crash | systemd | Restart. Playback unaffected. | gap in check-ins |
| Power loss mid-sync | boot check (§8.2) | Old or new complete deployment plays; `.part` downloads resume from the last 16 MiB sync (§7 step 4), so at most 16 MiB of a file is fetched again | — |
| Clock not synced | `timedatectl` | Normal operation. Events flagged. | `clockSynced=false` |
| HDMI disconnected / TV off | DRM connector status | Keep the renderer running and re-probe every 10 s | `display.connected=false` → `degraded` |
| Bad player release | guard timeout | Automatic rollback (§12) | `update.failedVersion` |

### 13.1 Re-verifying a suspect cache file

Cached files are trusted by size (§7), so only the renderer can notice a file that went bad. When the renderer sends `item_error` with any code (`suspect_file`, `decode_failed`, `open_failed`), the agent re-verifies the item's file. The message always carries the checksum. Every cached file passed its hash at download, so a decode or open failure is as likely a cache fault as a bad rendition, also for a file that was never on screen:

1. **Filter.** The checksum must be `sha256:<64 lowercase hex>` and a file that `active` or `previous` names (items and fallback); anything else is ignored and logged. At most 16 checksums wait, and they are verified one at a time. A checksum whose repair is pending (step 3) is skipped at once.
2. **Verify.** `Cache.verify` re-hashes the file in a thread, one 4 MiB chunk per hop, so the event loop stays free and shutdown stops it between chunks. It never deletes anything:
   - hashes right: nothing changes;
   - a completed hash differs: the `cache_entry` row is flagged `repair = 1` (SQLite, so it survives a restart). **The file stays in place**, so the boot check (§8.2) and the renderer keep working, and a rollback target is not lost, until a verified replacement exists;
   - the file is missing (`FileNotFoundError`): the row is dropped, as the planner does anyway;
   - any other `OSError` (a transient `EIO`, say): logged, nothing changes, nothing is flagged.
3. **Debounce.** A checksum that was handled is not looked at again for 10 minutes (`RECHECK_AFTER`): it verified OK, was missing or could not be read. When it verified OK and the error is `decode_failed` or `open_failed`, the window is 1 hour (`RECHECK_OK_AFTER`), so an intact but undecodable rendition is not re-read on every pass. A flagged checksum is skipped for as long as its flag is set, however long the repair takes. The renderer repeats its `item_error` on every pass while a file is bad or missing, so these repeats cost no hash and no second download. A file that goes bad again within that window is caught by the next error after it.
4. **Repair.** The planner (§7 step 1) treats a flagged file like a missing one. When the desired manifest names it, the engine plans that manifest once more, although its hash is already active, and downloads the file through the usual path (`.part`, verify, `rename` over the bad file, new `cache_entry` row, which clears the flag). Nothing is staged or activated and no other file is touched. A failed repair backs off like any sync (§5). A flag that is still set at startup is repaired as soon as a desired manifest names the file.
5. **Reporting.** The deployment row stays `active` (§9): a repair sends **no** `sync-status` for the deployment on screen. It shows in the check-in: `lastPlaybackError` (the item error's code) and the `sync` block, which says `downloading` while the repair runs and is `idle` again afterwards.
6. **Recovery on screen.** There is no message to the renderer. It skips the bad item meanwhile (player-spec.md §7.3), and the file has the same content-addressed path after the repair, so the next pass of the playlist plays it. If every item failed, the renderer is on the fallback screen and starts the playlist again every 5 minutes.

A bad file that only `previous` names stays flagged and in place; it is repaired when a desired manifest names it. Nothing is planned again for it.

## 14. Compatibility and versioning

- The device API path version (`/device/v1`) changes only for breaking changes. The server keeps the previous version alive until no device reports a player version that needs it.
- The manifest `schemaVersion` is independent of the API version. Players reject unknown versions safely (§6.2). The server only produces `schemaVersion: 1` until all devices report a player that understands the next one.
- The server records `playerVersion` from every check-in. A future minimum-version policy can refuse very old players with `426`. That is not needed in the MVP, since one global release keeps the fleet uniform.
