# Signora API Specification v1.0

Two APIs live in one ASP.NET Core process, separated by hostname, route prefix and auth scheme:

| API | Host | Prefix | Auth | Clients |
| --- | --- | --- | --- | --- |
| Management | `app.example.com` | `/api/v1` | OIDC cookie session + antiforgery | React dashboard |
| Device | `device.example.com` | `/device/v1` | `Authorization: Bearer <device access token>` | Signora Player agent |

Each route group is bound with `RequireHost(...)`. A management route requested on the device host (or the reverse) returns `404`. Host names come from `Signora:Hosts:App` and `Signora:Hosts:Device`, which are required outside Development. In Development both groups also accept `localhost`. Cloudflare WAF rules enforce the same split at the edge (infrastructure.md §5.4).

The behaviour of device endpoints (when to call what, retries, state transitions) lives in [sync-protocol.md](sync-protocol.md). This document defines the shapes.

## 1. Contract workflow

- **Code-first.** Endpoints are declared with minimal APIs and typed results. `Microsoft.AspNetCore.OpenApi` generates `packages/contracts/openapi.json` at build time.
- The generated file is committed. CI regenerates it and fails on any diff.
- The dashboard uses `openapi-typescript` types with `openapi-fetch`.
- The agent hand-writes pydantic models for the device API. Contract tests validate the agent's request and response fixtures against the device-API part of `openapi.json`.
- Breaking changes need a new prefix (`/device/v2`). Additive changes (new optional fields, new endpoints) do not. Clients ignore unknown fields.

## 2. Conventions

| Topic | Rule |
| --- | --- |
| Format | JSON, UTF-8, camelCase. `null` fields are included, not omitted. |
| IDs | UUIDv7 strings |
| Checksums | `"sha256:<64 lowercase hex>"` |
| Time | RFC 3339 UTC, e.g. `2026-11-15T10:00:00.000Z` |
| Pagination | `?limit=50&cursor=<opaque>` with default 50, max 200. The response is `{ "items": [...], "nextCursor": "..." \| null }`. Cursors encode `(sort key, id)`. |
| Concurrency | Single-resource GETs return `ETag` (row `xmin`). `PUT /playlists/{id}` **requires** `If-Match` (`428` without it). `PATCH` honors it when present. A mismatch returns `412 precondition_failed`. |
| Validation | `400` with problem details plus `errors: { field: [messages] }` |
| Caching | API responses (`/api/v1`, `/device/v1`) send `Cache-Control: private, no-cache`. SPA hashed assets get `public, max-age=31536000, immutable`; `index.html` gets `no-cache`. |
| Client IP | Taken from `CF-Connecting-IP`. Trusted because only `cloudflared` can reach the API. |
| Request size | 1 MB max on all JSON endpoints, 10 MB on `/device/v1/logs` |

## 3. Management API authentication

- `GET /auth/login?returnUrl=/devices` → 302 to the IdP (authorization code + PKCE, `response_mode=query`, scopes `openid profile email`). `returnUrl` must be a local path. Anything else (another origin, `//host`, `/\host`, control characters, a path under `/auth`) becomes `/`.
- `GET /auth/callback` handles the OIDC callback, binds the user (database-schema.md §2.1), sets the cookie and redirects to `returnUrl`. A denied login redirects to the SPA's `/no-access` page. A failed or cancelled one (an IdP error, an expired or replayed callback) redirects to `/signed-out?error=sign_in_failed`.
- `POST /auth/logout` is a form POST, so the browser can follow the redirect. It carries the antiforgery token as the form field `__RequestVerificationToken` (or the header). It clears the session and redirects to the IdP's end-session endpoint with `client_id` and `post_logout_redirect_uri=<PublicAppUrl>/signed-out`, and no `state` (the IdP returns straight to the SPA). No ID token is kept, so there is no `id_token_hint`. The session is cleared first: if the IdP cannot be reached, or publishes no `end_session_endpoint`, the browser still goes to `/signed-out`, signed out locally. Without a session it redirects straight to `/signed-out`.
- The redirect URIs are built from `Signora:PublicAppUrl` (infrastructure.md §7), not from the request, which arrives over plain HTTP from `cloudflared`. The API treats every request as HTTPS, which is true behind the tunnel and holds for `http://localhost` in development, because browsers count it as a secure context.
- Cookie: `__Host-signora`, `Secure`, `HttpOnly`, `SameSite=Lax`, 12 h sliding expiry. The session holds only the user ID and organization ID. The role (and `is_platform_admin`) is re-read from `membership` on every request (cached for 60 s), so demotions apply quickly. A user who is disabled or no longer a member is signed out on their next request after the cache expires.
- CSRF: ASP.NET Core antiforgery. `GET /api/v1/me` also sets the `XSRF-TOKEN` cookie (readable by JS, `Secure`, `SameSite=Strict`) next to the HttpOnly cookie token `__Host-signora-af`. Unsafe methods (anything but GET, HEAD, OPTIONS and TRACE) on `/api/v1` must send the `XSRF-TOKEN` value in `X-XSRF-TOKEN`. Without it they get `400 antiforgery_failed`. Tokens are bound to the user, not the role. `/me` responses are `Cache-Control: no-cache, no-store`.
- An unauthenticated `/api/v1/*` request gets `401` (never a redirect). The SPA then navigates to `/auth/login?returnUrl=<current URL>`. Every `/api/v1` endpoint requires at least Viewer. A role below an endpoint's minimum gets `403 forbidden`.

### 3.1 Roles

Roles are cumulative: Viewer < Editor < Administrator < Owner.

| Capability | Viewer | Editor | Admin | Owner |
| --- | :-: | :-: | :-: | :-: |
| Read everything except members and audit log | ✓ | ✓ | ✓ | ✓ |
| Media, advertisements, playlists: create, update, delete | | ✓ | ✓ | ✓ |
| Devices: create, claim, update, revoke, commands | | | ✓ | ✓ |
| Campaigns, deploy, redeploy | | | ✓ | ✓ |
| Read audit log | | | ✓ | ✓ |
| Organization settings, members | | | | ✓ |
| Player releases (`/api/v1/system/*`) | `app_user.is_platform_admin` only, independent of role | | | |

## 4. Management API endpoints

`Min role` is the lowest role allowed. Every mutating endpoint writes an audit entry (§6).

### 4.1 Session and organization

| Method | Path | Min role | Description |
| --- | --- | --- | --- |
| GET | `/api/v1/me` | Viewer | Current user, role, organization; sets antiforgery cookie |
| GET | `/api/v1/organization` | Viewer | Current organization |
| PATCH | `/api/v1/organization` | Owner | `name`, `defaultFit`, `defaultBackgroundColor`, `fallbackAssetId` |
| GET | `/api/v1/members` | Owner | List members |
| POST | `/api/v1/members` | Owner | `{ email, role }`. Pre-creates the user if needed. |
| PATCH | `/api/v1/members/{id}` | Owner | `{ role }`. The last owner cannot be demoted. |
| DELETE | `/api/v1/members/{id}` | Owner | Remove membership. The last owner cannot be removed. |
| GET | `/api/v1/dashboard` | Viewer | Summary (§4.8) |
| GET | `/api/v1/audit-log` | Admin | `?targetType&targetId&actorUserId&from&to` paginated |

```json
// GET /api/v1/organization   (ETag: "<xmin>")
{ "id": "0193...", "name": "Example AB", "defaultFit": "contain", "defaultBackgroundColor": "#000000", "fallbackAssetId": null }

// GET /api/v1/me
{
  "user": { "id": "0193...", "email": "admin@example.com", "displayName": "Admin", "isPlatformAdmin": false },
  "organization": { "id": "0193...", "name": "Example AB" },
  "role": "owner"
}
```

### 4.2 Devices

| Method | Path | Min role | Description |
| --- | --- | --- | --- |
| GET | `/api/v1/devices` | Viewer | `?q&status&location&campaignId&limit&cursor`. `status` takes several values: `online,degraded`. Default excludes `revoked`. |
| POST | `/api/v1/devices` | Admin | Create a pending device: `name, location, rotation, resolutionOverride, defaultFit` |
| GET | `/api/v1/devices/{id}` | Viewer | Device detail |
| PATCH | `/api/v1/devices/{id}` | Admin | Any field of create. Display changes re-resolve the desired manifest (D7). |
| POST | `/api/v1/devices/bulk-update` | Admin | `{ deviceIds[≤500], changes: { location?, rotation?, defaultFit? } }` |
| POST | `/api/v1/devices/claim` | Admin | Claim by pairing code (below) |
| POST | `/api/v1/devices/{id}/revoke` | Admin | Revoke (database-schema.md §2.2) |
| POST | `/api/v1/devices/{id}/commands` | Admin | `{ type: "reboot" \| "upload_logs", payload: { sinceHours?: 24 } }` |
| GET | `/api/v1/devices/{id}/commands` | Viewer | Recent commands (last 50) |
| GET | `/api/v1/devices/{id}/heartbeats` | Viewer | `?from&to` (max 7 days), sampled health history |
| GET | `/api/v1/devices/{id}/log-uploads` | Admin | List of uploaded diagnostic bundles |
| GET | `/api/v1/devices/{id}/log-uploads/{logId}/download` | Admin | 302 to a presigned GET (5 min) |

**Claim**

```json
// POST /api/v1/devices/claim
{
  "code": "7KQ3-M9XD",          // case, dashes and spaces ignored; Crockford decoding (O→0, I/L→1)
  "deviceId": null,             // claim into an existing pending/revoked device, or
  "name": "Entrance TV",        // create a new device with these fields (required when deviceId is null)
  "location": "Stockholm Office",
  "rotation": 0
}
// 201 → Device detail
// 404 pairing_code_invalid   (unknown, expired or already claimed: one error, no oracle)
// 409 device_has_credential  (deviceId already has an active credential)
```

**Claim page (SPA route `/devices/claim`)**: reads `#code=` from the URL fragment, pre-fills the form, and removes the fragment with `history.replaceState`. If the user is not logged in, the SPA stores the code in `sessionStorage` before redirecting to `/auth/login?returnUrl=/devices/claim` and restores it afterwards. The code never travels in a query string, so it never reaches server, proxy or Cloudflare logs.

Claiming creates the `device_credential` (status `active`) from the pairing's public key, sets `device.activated_at` (first time) and clears `revoked_at`. It also deletes the other open pairings for the same fingerprint. Claim attempts are rate-limited per user (§7).

**Device detail**

```json
{
  "id": "0193a1c2-...",
  "name": "Entrance TV",
  "location": "Stockholm Office",
  "status": "online",                      // pending | online | offline | degraded | revoked
  "lastSeenAt": "2026-11-15T10:00:00.000Z",
  "activatedAt": "2026-11-01T08:12:00.000Z",
  "revokedAt": null,
  "display": {
    "rotation": 0,
    "resolutionOverride": null,            // or { "width": 1920, "height": 1080 }
    "defaultFit": null,
    "detected": { "connected": true, "width": 3840, "height": 2160, "refreshHz": 30 },
    "effective": { "width": 1920, "height": 1080 }  // what manifests resolve to (sync-protocol.md §6.3)
  },
  "desired": {                             // null when nothing assigned
    "deploymentId": "0193...", "deploymentVersion": 4,
    "campaign": { "id": "0193...", "name": "Reception" },
    "playlist": { "id": "0193...", "name": "Reception" },
    "manifestHash": "sha256:9f2c...",
    "assignedAt": "2026-11-15T09:58:00.000Z",
    "status": "downloading",               // pending | downloading | staged | active | failed
    "progress": { "bytesDone": 12000000, "bytesTotal": 48000000, "filesDone": 2, "filesTotal": 4 },
    "error": null                          // or { "code": "insufficient_storage", "message": "..." }
  },
  "reported": {
    "playerStatus": "playing",             // pairing | idle | playing | fallback | error
    "deploymentId": "0193...",
    "manifestHash": "sha256:41ab...",
    "inSync": false,                       // reported.manifestHash == desired.manifestHash
    "currentAdvertisement": { "id": "0193...", "name": "Coffee Promotion", "startedAt": "..." },
    "lastSyncAt": "2026-11-14T16:00:00.000Z",
    "clockSynced": true
  },
  "health": {
    "cpuPercent": 15, "memoryPercent": 42, "cpuTempC": 61.5, "throttled": false,
    "diskFreeBytes": 12000000000, "diskTotalBytes": 27000000000, "uptimeSeconds": 86400
  },
  "player": { "version": "1.0.0", "targetVersion": "1.0.0", "updateState": null },
  "inventory": { "model": "Raspberry Pi 5 Model B Rev 1.0", "os": "Debian GNU/Linux 13", "kernel": "6.12.x", "serial": "…", "edid": { "manufacturer": "SAM", "model": "…" } },
  "createdAt": "2026-11-01T08:00:00.000Z"
}
```

The list endpoint returns the same object without `inventory`, `display.detected`, or `desired.progress`.

### 4.3 Media library

| Method | Path | Min role | Description |
| --- | --- | --- | --- |
| POST | `/api/v1/media/uploads` | Editor | Start an upload. Returns a presigned PUT. |
| POST | `/api/v1/media/{id}/complete` | Editor | Verify the object exists with the declared size, set `processing`, enqueue the pipeline |
| GET | `/api/v1/media` | Viewer | `?q&kind&status&limit&cursor` |
| GET | `/api/v1/media/{id}` | Viewer | Asset detail incl. renditions and `usedBy` counts |
| PATCH | `/api/v1/media/{id}` | Editor | `{ name }` |
| DELETE | `/api/v1/media/{id}` | Editor | Soft delete. `409 in_use` if referenced. |
| POST | `/api/v1/media/{id}/reprocess` | Editor | Re-run the pipeline (failed assets, or after a profile change) |
| GET | `/api/v1/media/{id}/thumbnail` | Viewer | 302 to a presigned GET (15 min, `Cache-Control: private, max-age=600`) |
| GET | `/api/v1/media/{id}/preview` | Viewer | 302 to the rendition's presigned GET (for `<img>`/`<video>`) |

```json
// POST /api/v1/media/uploads
{ "filename": "summer.mp4", "mimeType": "video/mp4", "sizeBytes": 734003200 }
// 201
{
  "asset": { "id": "0193...", "status": "uploading", ... },
  "upload": {
    "method": "PUT",
    "url": "https://<account>.r2.cloudflarestorage.com/signora-media/originals/<org>/<id>?X-Amz-...",
    "headers": { "Content-Type": "video/mp4" },
    "expiresAt": "2026-11-15T11:00:00.000Z"   // 1 h, enough for 2 GB on slow links
  }
}
// 400 unsupported_media_type | file_too_large (limit: Media:MaxUploadBytes, default 2 GiB)
```

The browser PUTs the file with `XMLHttpRequest` (for progress events) and then calls `/complete`. The asset becomes `ready` or `failed` asynchronously. The dashboard polls `GET /media/{id}` every 3 s while the asset is `processing`.

```json
// Media asset
{
  "id": "0193...", "name": "summer.mp4", "kind": "video", "mimeType": "video/mp4",
  "sizeBytes": 734003200, "width": 3840, "height": 2160, "durationMs": 20000,
  "status": "ready", "failure": null,             // or { "code": "unsupported_codec", "message": "..." }
  "renditions": [
    { "profile": "h264_1080p30", "checksum": "sha256:def4...", "sizeBytes": 31457280,
      "mimeType": "video/mp4", "width": 1920, "height": 1080, "durationMs": 20000 }
  ],
  "usedBy": { "advertisements": 2 },
  "createdAt": "...", "processedAt": "..."
}
```

### 4.4 Advertisements

| Method | Path | Min role | Description |
| --- | --- | --- | --- |
| GET | `/api/v1/advertisements` | Viewer | `?q&kind&enabled&limit&cursor` |
| POST | `/api/v1/advertisements` | Editor | Create |
| GET | `/api/v1/advertisements/{id}` | Viewer | Detail incl. `aspectWarnings` |
| PATCH | `/api/v1/advertisements/{id}` | Editor | Update |
| DELETE | `/api/v1/advertisements/{id}` | Editor | `409 in_use` if in a playlist |

```json
// POST /api/v1/advertisements
{
  "name": "Summer Promotion",
  "mediaAssetId": "0193...",          // must be ready
  "durationSeconds": 15,              // required for image, must be null for video
  "fit": "contain",                   // null = inherit (device default, then organization default)
  "backgroundColor": "#000000",       // null = inherit
  "enabled": true
}
// 201 → Advertisement, including:
"aspectWarnings": [
  { "deviceCount": 3, "screen": "1080x1920 (portrait)", "media": "1920x1080 (landscape)" }
]
```

`aspectWarnings` compares the media's aspect ratio with the effective orientation of devices whose desired deployment contains this ad, plus all devices when the ad is new. It is advisory only.

### 4.5 Playlists

| Method | Path | Min role | Description |
| --- | --- | --- | --- |
| GET | `/api/v1/playlists` | Viewer | List with `itemCount`, `totalDurationSeconds` |
| POST | `/api/v1/playlists` | Editor | `{ name, items[] }` |
| GET | `/api/v1/playlists/{id}` | Viewer | Detail with items (ETag) |
| PUT | `/api/v1/playlists/{id}` | Editor | Replace name + full item list. **Requires `If-Match`.** |
| DELETE | `/api/v1/playlists/{id}` | Editor | `409 in_use` if a campaign uses it |

```json
// PUT /api/v1/playlists/{id}   If-Match: "48213"
{
  "name": "Reception",
  "items": [                                  // order = position; ids of existing items optional
    { "id": "0193...", "advertisementId": "0193...", "durationSecondsOverride": null },
    { "advertisementId": "0193...", "durationSecondsOverride": 20 }
  ]
}
// 200 → Playlist detail with new ETag
{
  "id": "0193...", "name": "Reception",
  "items": [
    { "id": "0193...", "position": 0,
      "advertisement": { "id": "0193...", "name": "Coffee Promotion", "kind": "image", "enabled": true },
      "durationSecondsOverride": null,
      "effectiveDurationSeconds": 15 }        // video items: rendition length, rounded up
  ],
  "totalDurationSeconds": 60,
  "warnings": [ { "code": "advertisement_disabled", "itemId": "0193..." } ],
  "usedByCampaigns": [ { "id": "0193...", "name": "Reception" } ]
}
```

Playback simulation in the editor runs client-side, from `effectiveDurationSeconds` and the preview URLs.

### 4.6 Campaigns and deployment

| Method | Path | Min role | Description |
| --- | --- | --- | --- |
| GET | `/api/v1/campaigns` | Viewer | List with target count, latest deployment |
| POST | `/api/v1/campaigns` | Admin | `{ name, playlistId, deviceIds[] }` |
| GET | `/api/v1/campaigns/{id}` | Viewer | Detail with targets and deployment history |
| PATCH | `/api/v1/campaigns/{id}` | Admin | `{ name?, playlistId?, deviceIds? }`. Changes nothing on screen. |
| DELETE | `/api/v1/campaigns/{id}` | Admin | `409 in_use` if any device's desired deployment belongs to it |
| POST | `/api/v1/campaigns/{id}/deploy-preview` | Admin | What a deploy would change |
| POST | `/api/v1/campaigns/{id}/deploy` | Admin | Publish |
| GET | `/api/v1/deployments` | Viewer | `?campaignId&limit&cursor` |
| GET | `/api/v1/deployments/{id}` | Viewer | Per-device desired vs reported |
| POST | `/api/v1/deployments/{id}/redeploy` | Admin | Rollback: re-assign this deployment |

```json
// POST /api/v1/campaigns/{id}/deploy-preview   (same body as deploy)
{ "deviceIds": null }                          // null = campaign's current targets
// 200
{
  "playlist": { "id": "0193...", "name": "Reception", "itemCount": 4, "totalDurationSeconds": 60 },
  "blocking": [],                              // e.g. { "code": "media_not_ready", "advertisementId": ... }
  "changes": [
    { "device": { "id": "...", "name": "Entrance TV", "status": "online" },
      "currently": { "campaign": "Lunch", "deploymentVersion": 2 },   // null = nothing
      "willPlay":  { "campaign": "Reception", "deploymentVersion": 5 },
      "movesFromCampaign": { "id": "...", "name": "Lunch" },           // D10
      "downloadBytesEstimate": 41943040 }
  ],
  "skipped": [ { "deviceId": "...", "reason": "device_revoked" } ]
}

// POST /api/v1/campaigns/{id}/deploy
{ "deviceIds": ["0193...", "0193..."] }
// 201 → Deployment status (below)
// 409 deploy_blocked { blocking: [...] }   playlist empty, ad disabled, media not ready, or rendition missing
```

**Deploy transaction** (single DB transaction, `SERIALIZABLE` retry on conflict):

1. Load the playlist → items → advertisements → assets → renditions. Fail with `deploy_blocked` if the playlist is empty, any ad is disabled, or any asset is not `ready`.
2. Build `snapshot`, insert `deployment` (`version = max + 1`).
3. For each target device (activated and not revoked): resolve the display (sync-protocol.md §6.3), serialize the manifest, hash it, and upsert `deployment_manifest`.
4. Supersede open `device_deployment` rows for those devices and insert new `pending` rows.
5. Move those devices into this campaign's targets (removing them from others).
6. Write an audit entry (`deployment.published`, with device IDs and versions).

Devices pick up the change at their next check-in (≤ 30 s).

```json
// GET /api/v1/deployments/{id}
{
  "id": "0193...", "version": 5, "campaign": { "id": "...", "name": "Reception" },
  "createdAt": "...", "createdBy": { "id": "...", "email": "..." },
  "itemCount": 4, "totalBytes": 48000000,
  "summary": { "total": 12, "active": 9, "pending": 1, "downloading": 1, "failed": 1, "superseded": 0 },
  "devices": [
    { "device": { "id": "...", "name": "Entrance TV", "status": "online" },
      "manifestHash": "sha256:9f2c...",
      "status": "active",                       // or superseded (row closed by a later deployment)
      "progress": null, "error": null,
      "reportedManifestHash": "sha256:9f2c...", "activatedAt": "..." }
  ]
}

// POST /api/v1/deployments/{id}/redeploy
{ "deviceIds": ["0193..."] }                   // null = devices this deployment was originally assigned to
// 201 → Deployment status. 409 media_purged if a rendition no longer exists.
```

### 4.7 Player releases (platform admins)

| Method | Path | Description |
| --- | --- | --- |
| GET | `/api/v1/system/player-releases` | List |
| POST | `/api/v1/system/player-releases` | `{ version, sha256, sizeBytes, signature, signingKeyId, notes }` → returns a presigned PUT for the artifact |
| POST | `/api/v1/system/player-releases/{id}/publish` | Verify the object exists and its size matches, then make it `current` (previous current → `retired`) |

CI builds and signs the artifact and emits `release.json` with the fields above. A platform admin publishes it from the dashboard's System page: the page reads `release.json`, PUTs the artifact straight to R2, then calls publish. CI never holds server credentials, and the server never holds the signing key (player-spec.md §9).

### 4.8 Dashboard

```json
// GET /api/v1/dashboard
{
  "devices": { "total": 42, "online": 38, "offline": 2, "degraded": 1, "pending": 1 },
  "activeCampaigns": 5,              // campaigns with ≥ 1 open device_deployment
  "mediaAssets": 120,
  "recentDeployments": [ { "id": "...", "campaign": "Reception", "version": 5, "createdAt": "...", "summary": { ... } } ],
  "alerts": [                        // derived, not stored
    { "type": "device_offline", "deviceId": "...", "deviceName": "Lobby", "since": "..." },
    { "type": "sync_failed", "deviceId": "...", "code": "insufficient_storage", "since": "..." },
    { "type": "display_disconnected", "deviceId": "...", "since": "..." },
    { "type": "update_failed", "deviceId": "...", "version": "1.2.0" }
  ]
}
```

## 5. Errors

Problem details (RFC 9457) with a stable machine-readable `code`:

```json
{
  "type": "https://signora.dev/errors/in_use",
  "title": "Resource is in use",
  "status": 409,
  "code": "in_use",
  "detail": "Advertisement is used by 2 playlists.",
  "traceId": "4bf92f3577b34da6a3ce929d0e0e4736",
  "references": [ { "type": "playlist", "id": "0193..." } ]
}
```

| Status | Codes |
| --- | --- |
| 400 | `validation_failed`, `unsupported_media_type`, `file_too_large`, `antiforgery_failed` (mgmt) |
| 401 | `unauthenticated` (mgmt) · `token_invalid`, `token_expired`, `unknown_key`, `challenge_invalid` (device) |
| 403 | `forbidden` · `device_revoked`, `asset_not_allowed` (device) |
| 404 | `not_found`, `pairing_code_invalid` · `deployment_not_assigned` (device) |
| 405 | `method_not_allowed` |
| 409 | `in_use`, `deploy_blocked`, `media_purged`, `device_has_credential`, `upload_incomplete` · `pairing_pending` (device) |
| 410 | `pairing_expired` (device) |
| 412 / 428 | `precondition_failed` / `precondition_required` |
| 413 | `payload_too_large` |
| 429 | `rate_limited` (includes `Retry-After`) |
| 500 | `internal_error` (no exception details in the response; the `traceId` finds the log entry) |
| 503 | `unavailable` (includes `Retry-After`; devices back off, sync-protocol.md §2) |

`type` is always `https://signora.dev/errors/<code>`. An endpoint sets a specific `code`. Otherwise the status picks the generic one: the first code in its row, so any 400 without a specific code (malformed JSON included) is `validation_failed`. `traceId` is the bare 32-hex W3C trace ID, the same value the JSON logs carry in their `TraceId` scope.

## 6. Audit actions

`auth.login`, `auth.login_denied`, `organization.updated`, `member.added|updated|removed`, `device.created|updated|bulk_updated|claimed|revoked`, `device.command_issued`, `device.pairing_rejected` (rate limit hit), `media.uploaded|deleted|reprocessed`, `advertisement.created|updated|deleted`, `playlist.created|updated|deleted`, `campaign.created|updated|deleted`, `deployment.published|redeployed`, `release.created|published`. Device-originated: `device.token_denied` (revoked key attempted), `device.update_rolled_back`.

`details` records changed field names with old and new values for settings. It never records secrets, tokens, pairing codes or presigned URLs.

Writing entries (`AuditTrail` in `Signora.Core`):
- `Record(action, entity, details?)` adds the row to the same DbContext as the change. The caller's `SaveChanges` therefore commits or rolls back both together. Call it before saving. For a modified entity, `details.changes` is filled from the change tracker as `{"changes": {"name": {"old": "A", "new": "B"}}}`. It lists only fields whose value actually changed, uses camelCase names and snake_case enum values, and leaves out row versions, timestamps and secret-like fields. Detail keys are camelCased. `Record(action, targetType?, targetId?, details?)` covers events without a tracked entity, such as a denied login. Changes made with `ExecuteUpdate`/`ExecuteDelete` must pass their details explicitly.
- A guard throws if any key the caller passes in `details`, at any depth, contains `token`, `secret`, `password`, `code` or `url` (case-insensitive). Actions must look like `device.revoked`.
- The entry's `organization_id` is the request's tenant (database-schema.md §3), or NULL without one. The actor comes from the request: the principal's `signora:user_id` and `signora:device_id` claims give the identity. Without an identity (a denied login, a rejected pairing), `/device/v1` requests are device actors and the rest are user actors. The IP is taken from `CF-Connecting-IP`, falling back to the connection address in local development. The user agent is cut to 512 characters.

## 7. Rate limits

ASP.NET Core rate limiting middleware, with partitions by the key shown. A Cloudflare WAF rate limit adds an outer layer on the pairing and challenge endpoints (infrastructure.md §5.4).

| Endpoint | Key | Limit |
| --- | --- | --- |
| `POST /device/v1/pairing` | client IP | 10 / hour (burst 3) |
| `POST /device/v1/token/challenge`, `/token` | client IP | 60 / min |
| `POST /device/v1/token` | key fingerprint | 20 / min |
| Other `/device/v1/*` | device ID | 120 / min |
| `POST /api/v1/devices/claim` | user | 10 / min, 50 / day |
| Other `/api/v1/*` | user | 600 / min |
| `/auth/*` | client IP | 30 / min |

## 8. Device API endpoints

All device payloads are versioned with the `/device/v1` prefix. Every request sends `User-Agent: Signora-Player/<version> (<model>)`. Requests other than `pairing`, `token/challenge` and `token` require a bearer token.

| Method | Path | Purpose |
| --- | --- | --- |
| POST | `/device/v1/pairing` | Start pairing; get an on-screen code |
| POST | `/device/v1/token/challenge` | Get a single-use challenge |
| POST | `/device/v1/token` | Exchange a signed challenge for an access token (also reports pairing progress) |
| POST | `/device/v1/check-in` | Heartbeat, health, inventory, command results → desired state, commands, config |
| GET | `/device/v1/deployments/{deploymentId}` | This device's manifest for that deployment (`If-None-Match`) |
| POST | `/device/v1/media-urls` | Presigned GET URLs for checksums |
| POST | `/device/v1/sync-status` | Progress and outcome of a sync |
| POST | `/device/v1/playback-events` | Batched proof-of-play |
| GET | `/device/v1/release` | The current signed player release |
| POST | `/device/v1/logs` | Upload a diagnostic bundle |

### 8.1 Pairing and tokens

```json
// POST /device/v1/pairing
{
  "publicKey": "base64url(32-byte raw Ed25519 public key)",
  "deviceInfo": { "model": "Raspberry Pi 5 Model B Rev 1.0", "serial": "…", "macs": ["dc:a6:32:…"],
                  "playerVersion": "1.0.0", "hostname": "signora-3f9a1c" }
}
// 201
{ "pairingId": "0193...", "code": "7KQ3M9XD", "displayCode": "7KQ3-M9XD", "expiresAt": "...", "pollIntervalSeconds": 5,
  "claimUrl": "https://app.example.com/devices/claim#code=7KQ3M9XD" }   // QR target (D24); fragment never reaches servers
// 409 device_has_credential   key already bound: call /token instead
// 429 rate_limited

// POST /device/v1/token/challenge   (empty body)
// 201
{ "challengeId": "0193...", "nonce": "base64url(32 bytes)", "expiresAt": "..." }   // 60 s, single use

// POST /device/v1/token
{ "challengeId": "0193...", "keyFingerprint": "<64 hex>", "signature": "base64url(64-byte Ed25519 signature)" }
// 200
{ "accessToken": "base64url(32 random bytes)", "expiresInSeconds": 900, "deviceId": "0193...", "organizationId": "0193..." }
// 409 pairing_pending { "pairingExpiresAt": "..." }   key known, code shown, not yet claimed
// 410 pairing_expired                                  latest pairing for this key expired unclaimed
// 403 device_revoked                                   key's credential is revoked
// 401 unknown_key | challenge_invalid
```

Signed message (UTF-8): `"signora-device-token-v1\n" + challengeId + "\n" + nonce + "\n" + keyFingerprint`, where `nonce` is the base64url string exactly as received.

The pairing-state responses (`409`, `410`) are only returned after the signature verifies against the public key on the pairing row. Nobody can probe pairing state without the private key.

### 8.2 Check-in

```json
// POST /device/v1/check-in
{
  "playerVersion": "1.0.0",
  "bootId": "5c1e…",                       // /proc/sys/kernel/random/boot_id
  "uptimeSeconds": 86400,
  "clockSynced": true,
  "deviceTime": "2026-11-15T10:00:00.120Z",
  "status": "playing",                     // pairing | idle | playing | fallback | error
  "active":   { "deploymentId": "0193...", "manifestHash": "sha256:41ab..." },   // or null
  "previous": { "deploymentId": "0193...", "manifestHash": "sha256:12cd..." },   // or null
  "currentItem": { "itemId": "0193...", "advertisementId": "0193...", "startedAt": "..." },  // or null
  "sync": {                                // latest sync state; repeats the last sync-status report
    "state": "failed",                     // idle | downloading | staged | failed
    "deploymentId": "0193...", "manifestHash": "sha256:9f2c...",
    "errorCode": "insufficient_storage", "errorMessage": "needs 4.1 GB, 2.3 GB available"
  },
  "lastPlaybackError": { "code": "decode_failed", "at": "...", "itemId": "0193..." },  // or null
  "health": {
    "cpuPercent": 15.2, "memoryPercent": 42.0, "cpuTempC": 61.5, "throttledFlags": 0,
    "diskFreeBytes": 12000000000, "diskTotalBytes": 27000000000, "droppedPlaybackEvents": 0,
    "display": { "connected": true, "width": 1920, "height": 1080, "refreshHz": 60.0 }
  },
  "update": { "pendingVersion": null, "failedVersion": null, "failedAt": null },
  "inventory": null,                       // object every 15 min and after boot (below)
  "commandResults": [ { "commandId": "0193...", "status": "succeeded", "result": { "logId": "0193..." } } ]
}

// "inventory" when present:
{ "model": "...", "serial": "...", "os": "Debian GNU/Linux 13 (trixie)", "kernel": "6.12.x",
  "rendererVersion": "1.0.0", "mpvVersion": "0.40.0",
  "network": [ { "name": "eth0", "mac": "...", "ipv4": ["10.0.0.12"], "wifiSsid": null, "signalDbm": null } ],
  "edid": { "manufacturer": "SAM", "model": "LS43...", "serial": "...", "preferredMode": "3840x2160@60" },
  "modes": ["3840x2160@60", "1920x1080@60", "..."] }

// 200
{
  "serverTime": "2026-11-15T10:00:00.250Z",
  "desired": { "deploymentId": "0193...", "manifestHash": "sha256:9f2c..." },   // or null: show idle screen
  "release": { "version": "1.0.0" },        // current release; agent compares
  "commands": [ { "id": "0193...", "type": "upload_logs", "payload": { "sinceHours": 24 } } ],
  "config": {
    "checkInIntervalSeconds": 30,
    "inventoryIntervalSeconds": 900,
    "playbackUploadIntervalSeconds": 300,
    "fallback": { "checksum": "sha256:77aa...", "mimeType": "image/jpeg" }  // or null (black)
  }
}
```

The server marks returned commands `delivered`. Commands stay `delivered` until a `commandResults` entry arrives or they expire.

### 8.3 Manifest

```
GET /device/v1/deployments/0193...
If-None-Match: "9f2c..."

200  ETag: "9f2c..."  Content-Type: application/json   body: exact manifest bytes (sync-protocol.md §6)
304  (unchanged)
404  deployment_not_assigned   (not this device's open deployment, active or previous)
```

The server resolves the manifest for (deployment, calling device) through the device's open `device_deployment`. For deployments the device reports as active or previous, it uses the most recent `device_deployment` row (needed for re-verification).

### 8.4 Media URLs

```json
// POST /device/v1/media-urls
{ "checksums": ["sha256:abc1...", "sha256:def4..."] }            // max 100
// 200
{ "urls": [ { "checksum": "sha256:abc1...", "url": "https://...r2.cloudflarestorage.com/...", "sizeBytes": 1234567,
             "expiresAt": "2026-11-15T10:15:00.000Z" } ],
  "denied": [] }                                                // checksums not allowed (D20)
```

### 8.5 Sync status

```json
// POST /device/v1/sync-status        → 204
{
  "deploymentId": "0193...", "manifestHash": "sha256:9f2c...",
  "state": "downloading",              // downloading | staged | active | failed
  "bytesDone": 12000000, "bytesTotal": 48000000, "filesDone": 2, "filesTotal": 4,
  "errorCode": null, "errorMessage": null
}
```

Reports for a manifest that is not the device's open desired manifest are accepted and ignored (`204`), so races with a newer deploy are harmless.

### 8.6 Playback events

```json
// POST /device/v1/playback-events
{ "events": [ {
    "id": "0193...",                         // UUIDv7 generated by the renderer
    "deploymentId": "0193...", "manifestHash": "sha256:9f2c...",
    "itemId": "0193...", "advertisementId": "0193...", "assetChecksum": "sha256:abc1...",
    "startedAt": "...", "endedAt": "...", "durationMs": 15003,
    "status": "completed",                   // completed | interrupted | failed
    "errorCode": null, "clockSynced": true
} ] }                                        // 1..1000 events
// 200 { "accepted": 998, "duplicates": 2 }
```

### 8.7 Release and logs

```json
// GET /device/v1/release
// 200
{ "version": "1.1.0", "sha256": "<hex>", "sizeBytes": 48123456, "signature": "base64", "signingKeyId": "release-2026",
  "url": "https://...presigned...", "urlExpiresAt": "..." }
// 204 no current release
```

```
POST /device/v1/logs?commandId=0193...
Content-Type: application/gzip           (gzipped JSON lines from journalctl -o json)
Content-Length: ≤ 10 MiB
→ 201 { "logId": "0193..." }
```

## 9. Health endpoints

| Path | Port | Exposure | Purpose |
| --- | --- | --- | --- |
| `/healthz` | 8080, app host | Public | Liveness for external uptime checks; `200 ok`, no details |
| `/health/live` | 8081 | Internal only | Process alive |
| `/health/ready` | 8081 | Internal only | DB reachable, migrations applied, storage credentials valid |

Port 8081 is never routed by the tunnel. The `/health/*` endpoints match on the connection's local port, not the `Host` header, so they cannot be reached through 8080, and port 8081 serves nothing else. The API listens on both ports (`Urls` in `appsettings.json`). The database check reports unhealthy if PostgreSQL is unreachable or a migration has not been applied. The storage check arrives with the media pipeline. In local development the API listens on `5080` (app) and `8081` (health).
