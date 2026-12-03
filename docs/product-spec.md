# **Technical Product Specification — Digital Signage Platform**

Product Requirements & Architecture · Draft v1.0

The goal is to create a digital signage platform that allows users to centrally manage advertising content and distribute it securely to Raspberry Pi-powered TVs.

**ScreenPilot** is a working product name and can change.

## **1. Product vision**

**ScreenPilot** is a self-hosted or privately hosted digital signage platform that enables businesses to manage advertising content across multiple physical displays from a central web application.

The platform consists of two primary components:

- **ScreenPilot Cloud:** A web-based management portal where users manage organizations, devices, advertisements, media, playlists, schedules, and display configurations.
- **ScreenPilot Player:** A lightweight Raspberry Pi application/daemon that securely connects to the management platform, downloads assigned content, maintains a local cache, and plays advertisements on connected TVs.

The platform should prioritize:

- Reliable playback without continuous internet connectivity.
- Secure remote device management.
- Easy deployment of advertising campaigns across multiple displays.
- Centralized control over what plays, where, and when.
- Efficient media distribution and local storage.
- Simple installation and maintenance of Raspberry Pi devices.

## **2. Product objectives**

| Objective | Description |
| --- | --- |
| Central management | Manage all displays from one web interface |
| Remote deployment | Assign content to one or multiple devices |
| Reliable playback | Continue playing cached content offline |
| Flexible advertising | Images and videos with configurable durations |
| Device management | Register, monitor, configure, and revoke devices |
| Security | Private infrastructure access using Cloudflare Tunnel |
| Scalability | Support multiple organizations and increasing device counts |
| Operational simplicity | Devices should require minimal maintenance |

### **Initial MVP success criteria**

- An administrator can register and activate a Raspberry Pi.
- A user can upload images and videos.
- A user can create a playlist with ordered advertisements.
- Each playlist item supports a configurable playback duration.
- A playlist can be deployed to one or many TVs.
- A Raspberry Pi downloads and validates the deployment.
- The player starts playback automatically after reboot.
- Playback continues when the network or control plane is unavailable.
- Devices report their health and deployment status.
- Administrators can remotely revoke device access.

## **3. System architecture**

### **3.1 High-level architecture**

The architecture is divided into three logical layers:

1. Management and control plane.
2. Media distribution and storage.
3. Raspberry Pi playback infrastructure.

```mermaid
flowchart LR
  U[Administrator / user browser] -->|HTTPS| EDGE
  subgraph EDGE[Cloudflare edge]
    DNS[DNS / TLS]
    ACC[Cloudflare Access - dashboard only]
  end
  EDGE -->|tunnel, dialled out by the server| T[cloudflared]
  subgraph PRIV[Private application host]
    T --> WEB[Web dashboard]
    T --> API[Backend API]
    API --> DB[(PostgreSQL)]
    API --> JOBS[Background jobs: transcode, thumbnails, cleanup]
    JOBS --> DB
  end
  API -->|presign| OBJ[(Object storage: R2 / S3)]
  JOBS --> OBJ
  subgraph PI[Raspberry Pi at each screen]
    AG[Player agent] --> CACHE[(Local media cache)]
    REN[Renderer] --> CACHE
    REN -->|HDMI| TV[TV]
  end
  AG -->|HTTPS check-in, outbound only| EDGE
  AG -->|presigned GET, outbound only| OBJ
```

### **3.2 Recommended deployment model**

Recommended

&#32;Private application infrastructure + Cloudflare Tunnel + outbound device connections.

| Component | Recommended technology |
| --- | --- |
| Frontend | React + TypeScript |
| UI framework | Tailwind CSS + shadcn/ui |
| Backend | ASP.NET Core / .NET |
| Database | PostgreSQL |
| ORM | Entity Framework Core |
| Background jobs | Hangfire or equivalent |
| Media processing | FFmpeg / ffprobe in the worker: validation, transcoding, thumbnails |
| Media storage | Cloudflare R2 via the S3 API; any S3-compatible store (e.g. Garage) when fully self-hosted |
| Ingress | Cloudflare Tunnel |
| Authentication | OIDC / Authentik / compatible identity provider |
| Device player | Python |
| Raspberry Pi OS | Raspberry Pi OS Lite |
| Playback | mpv or GStreamer on KMS/DRM with hardware decode; Chromium kiosk only for future HTML content |
| Deployment | Docker Compose |
| Monitoring | Application health endpoints + structured logs |

Chosen stack: **.NET for the backend and Python for the Raspberry Pi agent**. This gives a mature backend, straightforward API development, and a practical Linux-based player.

## **4. Cloudflare Tunnel and security architecture**

This is a critical part of the product.

### **4.1 Network architecture**

The application should be hosted on private infrastructure, without exposing its server IP directly to the internet.

The intended network flow:

1. The application server runs privately.
2. `cloudflared` establishes an outbound connection to Cloudflare.
3. Cloudflare routes authorized HTTPS requests through the established tunnel.
4. The application itself is not exposed through a direct inbound port.
5. Raspberry Pi devices connect outbound to the public application hostname over HTTPS.
6. The Raspberry Pi does not need inbound ports or port forwarding.

#### **Example hostnames**

| Hostname | Purpose |
| --- | --- |
| `app.example.com` | Management dashboard |
| `api.example.com` | Device and application API |
| `media.example.com` | Not needed in the MVP: R2 presigned URLs are served from the R2 S3 endpoint, not a custom domain |
| `auth.example.com` | Authentication, if separately hosted |

These are examples. Serving the dashboard and management API from one hostname (`app.example.com` and `app.example.com/api`) avoids CORS and keeps session cookies first-party. Keep the device API on its own hostname so it can carry its own Access and rate-limit rules.

### **4.2 Cloudflare Tunnel configuration**

The application server should run a Cloudflare Tunnel connector.

Example configuration:

```
tunnel: screenpilot
credentials-file: /etc/cloudflared/credentials.json

ingress:
  - hostname: app.example.com
    service: http://frontend:3000

  - hostname: api.example.com
    service: http://backend:8080

  - service: http_status:404
```

Prefer a remotely managed tunnel (`cloudflared tunnel run --token …`, with routes defined in the Cloudflare dashboard or Terraform) over a locally managed credentials file. The file above shows the equivalent routing.

Important:

- Only Cloudflare Tunnel should expose the application.
- Backend and database ports should not be published to the host.
- PostgreSQL should only be reachable from internal Docker networks.
- Dashboard access should be protected by application authentication and optionally Cloudflare Access.
- Device API access must use device-specific credentials, not browser sessions.
- Tunnel credentials must never be distributed to Raspberry Pi devices.
- Cloudflare Access protects the dashboard hostname only. The device API must not sit behind interactive Access login; if Access is applied there, devices present an Access service token in addition to their own credential.

### **4.3 Important distinction: Cloudflare Tunnel versus device connectivity**

Cloudflare Tunnel primarily protects **inbound access to private infrastructure**.

It does not automatically make every Raspberry Pi connection private or authenticated.

The Raspberry Pi player should communicate with the API using:

- HTTPS/TLS.
- Device-specific authentication.
- Device authorization and revocation.
- Signed media download URLs or authenticated media access.
- Rate limiting.
- Request validation.

Media is delivered from object storage, not through the application server, which keeps media traffic off the control plane. The backend issues short-lived presigned GET URLs (15 minutes) on request; devices never hold storage credentials. On R2, presigned URLs work only on the S3 API endpoint (`<account>.r2.cloudflarestorage.com`), not on a custom domain; expiring links on a custom domain would need a Worker or WAF token validation instead.

Because the URLs expire, they are not stored in the deployment manifest (14.3). The manifest names assets by checksum, and the device asks for download URLs only when it is about to fetch.

### **4.4 Device security model**

Each Raspberry Pi must have its own unique identity.

The device lifecycle should be:

1. A generic player image with no secrets boots, and the agent generates an Ed25519 key pair. The private key never leaves the device.
2. The agent calls the unauthenticated pairing endpoint and receives a short pairing code (8 characters, 15-minute expiry). The TV displays it full-screen alongside a QR code that opens the claim page with the code pre-filled, so an installer at the screen can claim it from a phone without typing.
3. An administrator enters the code in ScreenPilot Cloud and gives the device a name, location and organization.
4. The backend binds the device's public key to the new device record.
5. The agent obtains short-lived access tokens (15 minutes) by signing a server challenge with its private key, and sends them with every API request.
6. Revoking the device removes its key binding; it loses access when its current token expires.

This device-initiated flow needs no keyboard or SSH session at the screen, and the image can be flashed in bulk. Pre-creating a device and pairing it with an administrator-issued code stays available for scripted provisioning. Because the device proves possession of a key rather than holding a long-lived bearer token, it can re-authenticate after any length of time offline.

Security requirements:

- Pairing codes expire after 15 minutes.
- Pairing codes can be claimed only once, and the pairing endpoint is rate-limited per IP.
- The private key is readable only by the agent's service user (mode 0600), and the generic image carries no identity until a device pairs.
- Device credentials must be revocable.
- Revocation takes effect within one access-token lifetime (at most 15 minutes).
- Tokens must never be embedded in images or public configuration files.
- Device communication must be authenticated and encrypted.
- The device should not accept arbitrary commands from unauthenticated sources.

## **5. Product modules**

The application should be divided into the following functional modules.

| Module | Responsibility |
| --- | --- |
| Authentication | Login, sessions, permissions |
| Organizations | Customer and tenant management |
| Devices | Raspberry Pi registration and lifecycle |
| Media Library | Upload and organize images/videos |
| Advertisements | Configure individual ad playback |
| Playlists | Ordered collections of advertisements |
| Campaigns | Assign playlists to devices or groups |
| Deployment | Publish configuration to devices |
| Device Agent | Download, synchronize, and playback |
| Monitoring | Device status and health |
| Audit Log | Track administrative changes |

### **5.1 Organization and user management**

The system should support organizations from the beginning, even if the initial deployment contains only one organization.

An organization owns:

- Users.
- Devices.
- Device groups.
- Media assets.
- Advertisements.
- Playlists.
- Campaigns.

User roles:

| Role | Permissions |
| --- | --- |
| Owner | Full organization access |
| Administrator | Manage devices, media, playlists, campaigns |
| Editor | Manage media and playlists |
| Viewer | Read-only access |

All organization-owned resources must be isolated by tenant.

## **6. Device management**

### **6.1 Device registration**

An administrator should be able to:

- Create a device manually.
- Assign a friendly name.
- Assign a location.
- Assign a device group (Phase 2).
- Configure screen rotation (0°, 90°, 180°, 270°).
- Override the resolution the player detects from the display.
- Claim a device by its on-screen pairing code.
- View activation status.

Example:

```
Device:
  Name: Entrance TV
  Location: Stockholm Office
  Group: Reception
  Rotation: 0
  Resolution: 1920x1080 (detected)
  Status: Online
```

### **6.2 Device dashboard**

The dashboard should show:

| Field | Description |
| --- | --- |
| Device name | Friendly name |
| Device ID | Unique identifier |
| Status | Online / Offline / Pending |
| Last seen | Last successful heartbeat |
| Current campaign | Active deployment |
| Current playlist | Currently assigned playlist |
| Current ad | Currently playing ad |
| Software version | Installed player version |
| Storage | Available local disk |
| CPU / Memory | Device health metrics |
| Last synchronization | Last successful content sync |

Device status should be calculated based on heartbeat timestamps.

Initial proposal:

- Online: heartbeat received within 90 seconds.
- Offline: no heartbeat for more than 90 seconds.
- Pending: device has not been activated.
- Revoked: device credentials have been invalidated.
- Degraded: online, but the last sync or playback report contains an error.

## **7. Media library and advertisements**

This is one of the core product capabilities.

### **7.1 Media library**

Users can upload:

- Images: JPEG, PNG, WebP.
- Video: MP4 or MOV in any codec FFmpeg can read, up to a configurable size limit (default 2 GB). Uploads are converted into playback renditions (below); the original is kept for re-processing.

Every uploaded asset should contain:

- Asset ID
- Filename
- MIME type
- File size
- Width
- Height
- Duration (for videos)
- Thumbnail
- Upload timestamp
- Processing status
- Storage location
- Checksum
- Renditions (transcoded outputs per target profile)

A background job probes every upload with ffprobe and normalizes it before it can be deployed: video becomes an H.264 1080p30 MP4 rendition (optionally HEVC for 4K screens), images are resized to the largest target resolution, and thumbnails are generated. Devices only ever receive renditions, so they never meet a file they cannot decode.

This matters on the hardware: Pi 4 decodes H.264 in hardware, while Pi 5 has no H.264 decoder and decodes it on the CPU (fine at 1080p), with HEVC as its only hardware-decoded codec.

### **7.2 Advertisement configuration**

An advertisement represents a media asset plus playback configuration.

Example:

```
{
  "name": "Summer Promotion",
  "mediaAssetId": "asset_123",
  "mediaType": "image",
  "durationSeconds": 15,
  "format": "contain",
  "backgroundColor": "#000000"
}
```

#### **Advertisement properties**

| Property | Description |
| --- | --- |
| Name | Advertisement name |
| Media | Image or video |
| Duration | Playback duration in seconds |
| Orientation | Not set per ad: rotation belongs to the device. The editor warns when the media's aspect ratio does not match the target screens |
| Format | Contain / Cover / Stretch |
| Background | Background color |
| Enabled | Whether the ad can be used |
| Thumbnail | Preview image |

#### **Image advertisements**

For image advertisements:

- The configured duration determines how long the image is displayed.
- The image should remain visible for the configured number of seconds.
- The player should automatically transition to the next advertisement.
- Images must be scaled according to the configured display format.

#### **Video advertisements**

For video advertisements:

- The video should play from beginning to end.
- Playback should normally use the video's natural duration.
- The configured duration should default to the video's duration.
- Fixed-duration video playback (cut or loop to a set length) is Phase 2; in the MVP, playlist duration overrides apply to images only.
- Videos should not be stretched or distorted.
- Video playback must support automatic transition to the next playlist item.

**Recommended MVP behavior:** Image ads use their configured duration; video ads play to completion. Allow an optional maximum duration later.

### **7.3 Media formatting**

The player should support the following rendering modes:

| Mode | Behavior |
| --- | --- |
| Contain | Fit entire content; preserve aspect ratio |
| Cover | Fill screen; crop overflow |
| Stretch | Fill screen; distortion allowed |
| Native | Use original dimensions where appropriate |

The rendering mode should be configurable per advertisement or inherited from the device.

## **8. Playlist management**

A playlist is an ordered sequence of advertisements.

### **8.1 Playlist functionality**

Users should be able to:

- Create playlists.
- Rename playlists.
- Add advertisements.
- Remove advertisements.
- Reorder advertisements.
- Configure per-playlist-item duration overrides.
- Preview the playlist.
- Assign playlists to devices or device groups.
- Deploy the playlist to screens (section 9); editing a playlist changes nothing on screen until it is deployed again.

Example: the **Reception** playlist, 4 items, 60-second loop.

| # | Advertisement | Type | Duration |
| --- | --- | --- | --- |
| 1 | Coffee Promotion | Image | 15 s |
| 2 | Lunch Menu | Video | 20 s (natural length) |
| 3 | Special Offer | Image | 10 s |
| 4 | Hotel Services | Image | 15 s |

### **8.2 Playlist behavior**

The player should:

1. Load the assigned playlist.
2. Play items in their configured order.
3. Transition automatically between items.
4. Restart from the beginning when the playlist ends.
5. Continue looping indefinitely.
6. Skip an item that fails to play, report the error, and continue with the next item.
7. Report playback status to the backend.
8. Show the organization's fallback screen when the playlist is empty or every item fails: the organization's own image, or by default the Signora wallpaper, which the organization can replace in its settings; never show a desktop, terminal or error dialog.
9. Before pairing, show the pairing code; after pairing but before the first deployment, show an idle screen with the device name.

The playlist should support item-level overrides without modifying the underlying advertisement.

For example, an advertisement may have a default duration of 15 seconds but be played for 20 seconds in a particular playlist.

## **9. Campaigns and deployment**

A campaign represents the content deployed to a target audience of devices.

### **9.1 Deployment model**

Users should be able to deploy a playlist to:

- A single device.
- Multiple selected devices.
- A device group.
- All devices within an organization.

The deployment should include:

- Playlist.
- Device-specific display configuration.
- Media asset references.
- Content version.
- Scheduling information (future feature).
- Playback configuration.

### **9.2 Deployment workflow**

1. **Create playlist**: select and order advertisements.
2. **Select devices**: choose TVs (device groups arrive in Phase 2).
3. **Publish deployment**: the server snapshots an immutable deployment and sets it as each target device's desired state.
4. **Player synchronizes**: at its next check-in the device sees the new desired state, downloads missing assets and verifies them.
5. **Deployment becomes active**: the player switches to the new content atomically and reports the result.

### **9.3 Deployment reliability**

A deployment must never leave a device with incomplete content.

The player should:

- Download all missing media first.
- Validate checksums.
- Validate playlist references.
- Store the new deployment separately from the active deployment.
- Activate the new deployment only after successful synchronization.
- Keep the previous deployment available for rollback.

This is especially important if a device loses connectivity during deployment.

### 9.4 Assignment rules

Each device has exactly one desired deployment at a time. The server stores it in `DeviceDeployment` (desired state), and the device reports what it is actually playing (reported state). The dashboard shows both; they differ only while a sync is running or after it failed.

- Deploying a campaign to a device replaces that device's desired deployment. Before publishing, the UI lists which screens will change and what they currently play.
- A deployment is an immutable snapshot of the playlist, advertisements, renditions and display settings at publish time. Later edits reach screens only through a new deployment.
- Rollback means deploying the previous snapshot again; the device usually has its media cached already.
- Phase 2 adds group targeting and schedules. Precedence then becomes: emergency override, then a scheduled campaign, then the default campaign; on a tie, the most specific target wins (device over group over organization).

## **10. Raspberry Pi player architecture**

The Raspberry Pi application should be treated as a separate product component.

Suggested name: **ScreenPilot Player**.

### **10.1 Player responsibilities**

The player is responsible for:

- Device activation.
- API authentication.
- Periodic heartbeat.
- Configuration synchronization.
- Media downloads.
- Media integrity verification.
- Local media cache.
- Playlist playback.
- Screen orientation.
- Automatic startup.
- Playback recovery.
- Offline operation.
- Remote software updates.
- Diagnostics and logging.

### **10.2 Internal architecture**

```mermaid
flowchart LR
  subgraph PI[Raspberry Pi - systemd]
    subgraph AGENT[screenpilot-agent.service]
      APIC[API client] --> SYNC[Sync manager]
      SYNC --> CACHE[(Media cache, content-addressed)]
      SYNC --> STAGE[Staged deployment]
      HEALTH[Health monitor] --> APIC
      STATE[(SQLite: state and event buffer)]
    end
    STAGE -->|atomic switch of the active link| ACTIVE[Active deployment]
    subgraph RENDER[screenpilot-renderer.service]
      PLAY[Playback engine] --> OUT[KMS / DRM output]
    end
    ACTIVE --> PLAY
    CACHE --> PLAY
    PLAY -->|status and proof-of-play events over a Unix socket| STATE
  end
  OUT -->|HDMI| TV[TV]
```

### **10.3 Recommended implementation**

The player runs as two separate processes:

#### **A. ScreenPilot Agent**

A system service responsible for:

- API communication.
- Device authentication.
- Synchronization.
- Media downloads.
- Local configuration.
- Heartbeats.
- Health reporting.
- Update management.

#### **B. ScreenPilot Renderer**

A fullscreen playback process responsible for:

- Rendering advertisements.
- Playing videos.
- Displaying images.
- Managing transitions.
- Applying orientation.
- Reporting current playback.

This separation prevents API or synchronization problems from directly interfering with the playback engine.

The two processes share only the filesystem and a local Unix socket. The agent stages a deployment and atomically switches the `active` link; the renderer watches that link, plays only from the local cache and never touches the network, and sends playback status and proof-of-play events back over the socket. Both run as systemd services with `Restart=always` and a `WatchdogSec` keep-alive, so a hung renderer is restarted within the 10-second recovery target.

### **10.4 Raspberry Pi software**

Recommended:

- Raspberry Pi OS Lite 64-bit.
- systemd.
- Python agent.
- SQLite for local metadata.
- mpv or GStreamer playback directly on KMS/DRM, with no desktop environment.
- Local filesystem cache.
- Watchdog for process recovery.
- Power-loss resilience: read-only root filesystem (overlayfs), cache and state on a separate writable partition, SQLite in WAL mode, and write-then-rename for every file the agent changes.

Video should not be played through Chromium. Chromium's hardware video decode on Raspberry Pi is limited: on Pi 5 it decodes in software and does not accept HEVC without a custom build. mpv (or GStreamer) plays both images and video straight to KMS/DRM, uses hardware decode where the board has it, supports gapless playlists, and removes the need for a compositor.

Chromium, under the `cage` kiosk compositor, stays an option for future HTML templates and multi-zone layouts.

**Important:** Hardware decoding and codec support must be validated against the selected Raspberry Pi model. Target Raspberry Pi 4 and Pi 5, and run a one-week playback spike on both before fixing the renderer choice.

## **11. Device synchronization protocol**

This is one of the most important architectural decisions.

The player should use a **pull-based synchronization model** rather than requiring the cloud to initiate connections to the Raspberry Pi.

This works naturally with Cloudflare Tunnel because the device only needs outbound connectivity.

### **11.1 Synchronization cycle**

The player periodically:

1. Send a check-in: active deployment, playback state and health.
2. Read the response: the desired deployment ID and its ETag, plus any pending commands.
3. If the desired deployment differs from the active one, fetch its manifest.
4. Work out which assets (by checksum) are missing from the cache.
5. Request presigned URLs for those assets and download them, resuming partial files with HTTP range requests.
6. Verify each file's SHA-256 checksum and stage the deployment.
7. Activate it atomically and report the result.

### **11.2 Proposed heartbeat**

Example:

```
{
  "deviceId": "device_123",
  "playerVersion": "1.0.0",
  "activeDeploymentId": "dep_42",
  "clockSynced": true,
  "status": "playing",
  "currentAdvertisementId": "ad_456",
  "uptimeSeconds": 86400,
  "cpuUsage": 15,
  "memoryUsage": 42,
  "diskFreeBytes": 12000000000
}
```

The backend should use heartbeat information to update the device dashboard.

### **11.3 Synchronization intervals**

Initial recommendations:

| Operation | Interval |
| --- | --- |
| Check-in: heartbeat, health metrics and desired-state check in one request | 30 seconds |
| Software update check | Carried in the check-in response |
| Full device inventory (OS, hardware, display EDID) | 15 minutes, and after every boot |
| Proof-of-play upload | 5 minutes, batched |

These intervals should be configurable centrally.

For faster deployment updates, the player may use a persistent outbound WebSocket connection or Server-Sent Events.

However, the MVP should not depend on persistent connections for correctness.

**Recommended MVP:** HTTPS polling, one 30-second check-in that costs almost nothing when nothing changed (the deployment fetch answers \`304 Not Modified\`).

## **12. Offline operation**

Offline playback should be a first-class feature, not an afterthought.

The Raspberry Pi should retain:

- The active deployment.
- The previous deployment.
- All required media files.
- Device configuration.
- Playback metadata.

When the internet connection is unavailable:

- Continue playing the active playlist.
- Do not stop playback because the API is unavailable.
- Do not delete cached media.
- Continue recording local diagnostics.
- Resume synchronization when connectivity returns.

The player should distinguish between:

- Temporary API failure.
- Media download failure.
- Invalid deployment.
- Playback failure.
- Device storage failure.

**Time.** A Raspberry Pi keeps no time across power loss by default (Pi 5 has an RTC but needs an added battery), so a device that boots offline starts with the wrong clock. The player syncs time over NTP (systemd-timesyncd or chrony), reports `clockSynced` in its check-in, and flags proof-of-play events recorded before sync. Phase 2 schedules are evaluated on the device in its configured time zone; without a synced clock the device keeps playing its default playlist.

### **12.1 Cache management**

The local cache should be content-addressed using asset checksums.

Example:

```
/var/lib/screenpilot/
├── agent/
│   ├── config.json
│   └── device.json
├── cache/
│   ├── sha256/
│   │   ├── a12f...mp4
│   │   └── b34c...jpg
│   └── thumbnails/
├── deployments/
│   ├── 41/
│   └── 42/
├── active/
│   └── deployment.json
├── database/
│   └── player.db
└── logs/
```

A media asset should only be downloaded once per unique checksum.

Cache cleanup must never remove media referenced by the active deployment.

Eviction: keep every asset of the active and previous deployments, and delete other assets least-recently-used first when free space on the cache partition drops below 15%. If a new deployment does not fit, keep playing the current one and report `insufficient_storage`.

## **13. Database design**

Below is a proposed logical data model.

### **13.1 Core entities**

| Entity | Purpose |
| --- | --- |
| Organization | Tenant/customer |
| User | Application user |
| Membership | User's organization role |
| Device | Registered Raspberry Pi |
| DeviceGroup | Group of devices |
| DeviceGroupMembership | Device/group relationship |
| MediaAsset | Uploaded media |
| MediaRendition | Transcoded output of an asset for one target profile |
| Advertisement | Media plus ad configuration |
| Playlist | Ordered collection |
| PlaylistItem | Advertisement reference and playback overrides |
| Campaign | Playlist deployment definition |
| CampaignTarget | Devices or groups assigned |
| Deployment | Immutable published configuration |
| DeviceDeployment | Deployment version assigned to a device |
| DeviceHeartbeat | Device health snapshots |
| PlaybackEvent | Proof-of-play record |
| DeviceCredential | Device public key, status and rotation history |
| AuditLog | Administrative history |

### **13.2 Entity relationships**

```mermaid
erDiagram
  ORGANIZATION ||--o{ MEMBERSHIP : has
  USER ||--o{ MEMBERSHIP : has
  ORGANIZATION ||--o{ DEVICE : owns
  ORGANIZATION ||--o{ DEVICE_GROUP : owns
  ORGANIZATION ||--o{ MEDIA_ASSET : owns
  ORGANIZATION ||--o{ ADVERTISEMENT : owns
  ORGANIZATION ||--o{ PLAYLIST : owns
  ORGANIZATION ||--o{ CAMPAIGN : owns
  DEVICE_GROUP ||--o{ DEVICE_GROUP_MEMBERSHIP : contains
  DEVICE ||--o{ DEVICE_GROUP_MEMBERSHIP : belongs_to
  MEDIA_ASSET ||--o{ MEDIA_RENDITION : has
  MEDIA_ASSET ||--o{ ADVERTISEMENT : used_by
  PLAYLIST ||--o{ PLAYLIST_ITEM : contains
  ADVERTISEMENT ||--o{ PLAYLIST_ITEM : referenced_by
  PLAYLIST ||--o{ CAMPAIGN : played_by
  CAMPAIGN ||--o{ CAMPAIGN_TARGET : targets
  CAMPAIGN ||--o{ DEPLOYMENT : publishes
  DEPLOYMENT ||--o{ DEVICE_DEPLOYMENT : assigned_as
  DEVICE ||--o{ DEVICE_DEPLOYMENT : receives
  DEVICE ||--o{ DEVICE_CREDENTIAL : authenticates_with
  DEVICE ||--o{ DEVICE_HEARTBEAT : reports
  DEVICE ||--o{ PLAYBACK_EVENT : records
```

### **13.3 Important database requirements**

- All organization-owned records must contain an `organization_id`.
- Every entity has a UUIDv7 identifier (time-ordered, which keeps primary-key indexes compact).
- All timestamps should be stored in UTC.
- Playlist ordering should use an explicit position field.
- Published deployments should be immutable.
- Device credentials should never be stored as plaintext.
- Media checksums should be indexed.
- Audit logs should record security-sensitive operations.
- Tenant isolation is enforced in one place, with EF Core global query filters on organization\_id, and covered by automated cross-tenant access tests.
- A deployment stores its resolved manifest as a JSON snapshot plus a content hash; the hash doubles as the device API's ETag.
- Proof-of-play events carry a device-generated UUID, so retried uploads are idempotent.

## **14. API specification**

The backend should expose a versioned REST API.

The management API (dashboard, session-authenticated) and the device API (players, device-token-authenticated) are separate route groups: `/api/v1/…` and `/device/v1/…`. Separate prefixes keep auth schemes, rate limits and Cloudflare rules from mixing, and stop `/devices/me` colliding with `/devices/{id}`. The tables below are illustrative; the full contract will be an OpenAPI document.

Base URL:

```
https://api.example.com/api/v1
```

### **14.1 Management API**

| Method | Endpoint | Description |
| --- | --- | --- |
| GET | `/organizations` | List organizations |
| GET | `/devices` | List devices |
| POST | `/devices` | Create device |
| GET | `/devices/{id}` | Get device |
| PATCH | `/devices/{id}` | Update device |
| POST | `/devices/claim` | Claim a device by its pairing code |
| POST | `/devices/{id}/revoke` | Revoke device |
| GET | `/media` | List media |
| POST | `/media/upload` | Upload media |
| GET | `/advertisements` | List advertisements |
| POST | `/advertisements` | Create advertisement |
| PATCH | `/advertisements/{id}` | Update advertisement |
| GET | `/playlists` | List playlists |
| POST | `/playlists` | Create playlist |
| PUT | `/playlists/{id}` | Update playlist |
| GET | `/campaigns` | List campaigns |
| POST | `/campaigns` | Create campaign |
| POST | `/campaigns/{id}/deploy` | Deploy campaign |
| GET | /deployments/{id} | Deployment status per device (desired vs reported) |

### **14.2 Device API**

| Method | Endpoint | Description |
| --- | --- | --- |
| POST | /device/v1/pairing | Start pairing with the device's public key; returns a pairing code (unauthenticated, rate-limited) |
| POST | /device/v1/token | Exchange a signed challenge for a 15-minute access token |
| POST | /device/v1/check-in | Heartbeat and health; returns desired deployment ID, ETag and pending commands |
| GET | /device/v1/deployments/{id} | Deployment manifest (supports If-None-Match) |
| POST | /device/v1/media-urls | Presigned download URLs for a list of asset checksums |
| POST | /device/v1/sync-status | Report sync progress or failure |
| POST | /device/v1/playback-events | Upload batched proof-of-play events |
| GET | /device/v1/release | Signed player release assigned to this device |
| POST | /device/v1/logs | Upload diagnostic logs |

Device APIs must be authenticated independently from the web application.

### **14.3 Deployment manifest**

Example:

```json
{
  "deploymentId": "dep_42",
  "contentHash": "sha256:9f2c...",
  "createdAt": "2026-11-15T10:00:00Z",
  "display": {
    "rotation": 0,
    "width": 1920,
    "height": 1080,
    "fit": "contain",
    "background": "#000000"
  },
  "fallback": { "assetId": "asset_logo", "checksum": "sha256:77aa..." },
  "items": [
    {
      "id": "item_1",
      "advertisementId": "ad_1",
      "type": "image",
      "asset": {
        "assetId": "asset_1",
        "rendition": "image_1080p",
        "checksum": "sha256:abc123...",
        "size": 1234567,
        "mime": "image/jpeg"
      },
      "durationSeconds": 15,
      "fit": "contain"
    },
    {
      "id": "item_2",
      "advertisementId": "ad_2",
      "type": "video",
      "asset": {
        "assetId": "asset_2",
        "rendition": "h264_1080p30",
        "checksum": "sha256:def456...",
        "size": 9876543,
        "mime": "video/mp4"
      },
      "durationSeconds": null,
      "fit": "contain"
    }
  ]
}
```

The manifest is immutable and contains no URLs. The device fetches it with `If-None-Match`, compares asset checksums with its cache, and requests presigned URLs (`/device/v1/media-urls`) only for missing files. `display` is resolved per device at publish time, so devices with different rotations get different manifests from the same campaign.

## **15. User interface specification**

The web application should be organized around a simple administrative workflow.

### **15.1 Main navigation**

Primary navigation: Dashboard · Devices · Media Library · Advertisements · Playlists · Campaigns · Settings.

On the phone tab bar, Media Library is shortened to "Media" to fit the tab width (§15.7).

### **15.2 Dashboard**

The dashboard should display:

- Total devices.
- Online devices.
- Offline devices.
- Active campaigns.
- Total media assets.
- Recent deployments.
- Device alerts.
- Failed synchronization events.

### **15.3 Devices page**

The device list should support:

- Search.
- Filtering by status.
- Filtering by group.
- Filtering by location.
- Bulk selection.
- Bulk campaign assignment.
- Bulk configuration changes.

### **15.4 Advertisement editor**

The editor should provide:

- Media selection.
- Image/video preview.
- Playback duration.
- Aspect-ratio check against the target screens.
- Scaling mode.
- Background color.
- Save and preview.

### **15.5 Playlist editor**

The playlist editor should provide:

- Drag-and-drop ordering.
- Advertisement preview.
- Item duration overrides.
- Total playlist duration.
- Playback simulation.
- Save, then deploy from the Campaigns page.

### **15.6 Deployment page**

The deployment page should display:

- Selected campaign.
- Selected devices.
- Deployment version.
- Devices synchronized.
- Devices pending.
- Devices failed.
- Current active deployment per device.

### **15.7 Responsive, mobile-first UI**

The dashboard is built **mobile-first**: styles start at phone width and enhance upward. It must be **fully usable on both phones and desktop**. No feature is desktop-only, but each task has a primary form factor.

Primary on phone. These must be fast and comfortable one-handed at 360 px:

- Claim a device from the TV's pairing screen (scan the QR code or type the code).
- Check device status, health and what is playing.
- Reboot, request logs, or revoke a device.
- See dashboard alerts and failed syncs.
- Deploy an existing campaign to selected devices.
- Upload a photo or video from the camera roll.

Primary on desktop. These must still work on a phone, but are optimized for a large screen:

- Playlist editing with drag-and-drop ordering.
- Bulk device selection and bulk changes.
- Large media uploads and library management.
- Audit log and deployment history.

UI rules:

| Rule | Requirement |
| --- | --- |
| Widths | Works from 360 px to 2560 px with no horizontal page scroll; tested at 360, 768, 1280 and 1920 px |
| Navigation | Bottom tab bar or drawer on small screens, sidebar from `lg` up |
| Tables | Become card lists below `md`; sorting and filters stay available |
| Touch | Touch targets at least 44×44 px; no hover-only actions or information |
| Drag-and-drop | Works with touch, mouse and keyboard; "move up/down" fallback controls |
| Input | Correct mobile keyboards (`inputmode`, `autocomplete`); the pairing code field accepts lowercase, dashes and spaces |
| Media | Previews and thumbnails sized for the viewport; uploads show progress and survive screen lock where the browser allows |
| Performance | Usable on a mid-range phone over 4G: initial route JS under 200 KB gzipped; lists paginated |
| Accessibility | WCAG 2.2 AA contrast and focus visibility; all actions reachable by keyboard |

## **16. Non-functional requirements**

These requirements are important for ensuring the product is reliable in production.

| Category | Requirement |
| --- | --- |
| Availability | Playback continues independently of cloud availability |
| Security | HTTPS/TLS for all remote communication |
| Authentication | Individual device credentials |
| Authorization | Role-based access control |
| Tenant isolation | No cross-organization data access |
| Performance | Dashboard API responses generally under 500 ms |
| Usability | Mobile-first responsive dashboard, fully usable on phone and desktop (15.7) |
| Scalability | Support hundreds of devices initially |
| Reliability | Automatic player restart on crash |
| Storage | Media integrity verification |
| Maintainability | Versioned APIs and structured logging |
| Observability | Device heartbeat, errors, sync status |
| Recovery | Previous deployment retained |
| Deployment | Atomic activation of new content |

### **16.1 Initial performance targets**

These are proposed engineering targets, not guarantees.

- Dashboard loads within 2 seconds under normal conditions.
- Device configuration synchronization completes within 30 seconds of a published change, excluding media transfer.
- Player recovers from a renderer crash within 10 seconds.
- Player automatically starts after reboot.
- Device continues playback indefinitely without internet connectivity (acceptance test: 72 hours offline, including a reboot).
- Player can recover after a power interruption without manual intervention.

### **16.2 Device resource requirements**

Initial Raspberry Pi target:

- Raspberry Pi 4 or Raspberry Pi 5.
- 2 GB RAM minimum recommended.
- 32 GB storage minimum.
- High-endurance microSD, or an NVMe SSD on Pi 5: signage runs 24/7 and writes logs continuously.
- Ethernet or Wi-Fi.
- HDMI output.
- Hardware video decode: H.264 on Pi 4; HEVC only on Pi 5, where H.264 is decoded on the CPU.

## **17. Scheduling and future features**

These features should be considered in the product roadmap but do not need to block the MVP.

| Feature | Description |
| --- | --- |
| Campaign scheduling | Start and end dates |
| Daypart scheduling | Different content at different times |
| Playlist scheduling | Different playlists during the day |
| Device groups | Manage displays by location |
| Screen preview | Remote screenshot of a device |
| Display power schedule | Turn TVs on and off on a schedule via HDMI-CEC |
| Emergency override | Immediately replace current content |
| Content templates | Reusable advertisement layouts |
| Multi-zone layouts | Multiple content areas on one TV |
| Analytics | Playback counts and campaign reporting |
| Proof of play | Verify that ads were actually played |
| Remote terminal | Secure device diagnostics |
| OTA updates | Remotely update player software |
| Multi-user collaboration | Organization-level permissions |
| Billing | Subscription plans and device limits |

#### **One feature I would strongly recommend**

**Proof of Play**

The player should record playback events locally and periodically upload them.

This creates the foundation for:

- Advertisement playback reports.
- Campaign verification.
- Playback statistics.
- Advertiser reporting.
- Future monetization.

For example:

```
{
  "deviceId": "device_123",
  "advertisementId": "ad_456",
  "deploymentId": "dep_42",
  "startedAt": "2026-11-15T10:00:00Z",
  "completedAt": "2026-11-15T10:00:15Z",
  "status": "completed"
}
```

These events should be buffered locally when offline.

## **18. MVP scope and implementation roadmap**

I would deliberately keep the first release relatively focused.

### **Phase 1 — MVP**

Must have

| Feature | Included |
| --- | --- |
| User login | Yes |
| Organization | Single organization initially, tenant-ready |
| Device registration | Yes |
| Device activation | On-screen pairing code |
| Device revocation | Yes |
| Device dashboard | Yes |
| Media uploads | Images and MP4 |
| Advertisement editor | Duration, orientation, scaling |
| Playlist editor | Ordering and duration overrides |
| Deployment | Single device and multiple devices |
| Raspberry Pi agent | Yes |
| Raspberry Pi renderer | Yes |
| Player self-update | Signed releases, automatic rollback on failed start |
| Media transcoding | H.264 1080p renditions and thumbnails |
| Offline playback | Yes |
| Automatic startup | Yes |
| Heartbeat | Yes |
| Synchronization | Pull-based |
| Cloudflare Tunnel | Yes |
| Local media cache | Yes |
| Proof of Play | Basic event recording |
| Scheduling | No |
| Advanced analytics | No |
| Remote screenshots | No |

### **Phase 2 — Production features**

- Device groups.
- Campaign scheduling.
- Time-based playlists.
- Remote screenshots.
- Staged (canary) rollouts of player updates; basic self-update ships in the MVP, since devices in the field cannot otherwise be fixed without a site visit.
- Advanced monitoring.
- Playback analytics.
- Improved device diagnostics.
- Emergency content override.
- Multiple screens per player and synchronized playback (see below).

#### **Multiple screens and video walls (direction, not committed)**

Raised during the M4 demo (#123). Nothing in the MVP is built for these; this records the direction so the MVP does not build against it.

- **Independent screens on one player:** the Pi 4 and Pi 5 have two HDMI outputs, and one box driving two TVs (for example a menu board and a promotion screen) halves the hardware. The renderer would run one mpv per connector. The data model would change from "a device is one screen" to "a device has one or more screens", with deployments, rotation, status and proof of play per screen; existing devices get one screen each. Whether the boards can decode two videos at once is open: spike #140.
- **Loose synchronized playback across players:** players showing the same deployment play the same item at the same moment. The manifest carries a fixed start time and each player computes its position in the loop from its NTP-synced clock, with no player-to-player traffic, so it works offline. Items line up within about a frame to a few hundred milliseconds: enough for a row of screens in a shop, not for a video wall. A skipped item keeps its time slot, and a device without a synced clock does not take part.
- **Video walls:** one picture split across screens. Signora does not synchronize players frame by frame for this. Instead one player plays the whole picture, and the displays' own video-wall (tiling) mode or a video-wall controller splits it. This already works with the MVP; at most it needs a "wall" hint for content resolution.

### **Phase 3 — Commercial platform**

- Multi-tenant SaaS.
- Billing and subscription plans.
- Customer self-service onboarding.
- Device limits per subscription.
- Advanced user permissions.
- Advertising campaign reporting.
- Multi-zone signage.
- API integrations.

## **19. MVP acceptance criteria**

The MVP should not be considered complete until these scenarios work.

#### **Device onboarding**

- [ ] Administrator creates a device.
- [ ] Device shows a pairing code and a QR code on its screen.
- [ ] Administrator claims the device with that code, by typing it or by scanning the QR code on a phone.
- [ ] Device appears online in the dashboard.
- [ ] Administrator can revoke the device.
- [ ] Revoked device can no longer synchronize once its current token expires (at most 15 minutes).

#### **Advertisement management**

- [ ] User uploads an image.
- [ ] User uploads a video.
- [ ] User creates an advertisement.
- [ ] User configures image duration.
- [ ] User previews the advertisement.
- [ ] User saves the advertisement.

#### **Playlist management**

- [ ] User creates a playlist.
- [ ] User adds advertisements.
- [ ] User changes ordering.
- [ ] User configures duration overrides.
- [ ] User deploys the playlist.

#### **Deployment**

- [ ] User assigns a playlist to one device.
- [ ] User assigns a playlist to multiple devices.
- [ ] Devices receive the deployment.
- [ ] Missing media is downloaded.
- [ ] Media checksums are verified.
- [ ] New deployment activates atomically.
- [ ] Previous deployment remains available.

#### **Playback**

- [ ] Images play for the configured duration.
- [ ] Videos play to completion.
- [ ] Playlist loops continuously.
- [ ] Portrait and landscape orientations work.
- [ ] Content formatting works correctly.
- [ ] Playback automatically resumes after reboot.
- [ ] Playback survives internet disconnection.
- [ ] Playback recovers from renderer crashes.
- [ ] Pulling power mid-sync leaves the active deployment intact and playing after reboot.

#### Player updates

- A new player release installs remotely without a site visit.
- A release that fails its post-start health check rolls back automatically.

#### **Responsive UI**

- [ ] Every phone-primary task in 15.7 completes at 360 px width on a touch device.
- [ ] Every desktop-primary task in 15.7 is possible at 360 px width.
- [ ] No page scrolls horizontally at 360 px.

#### **Security**

- [ ] Application is accessible through Cloudflare Tunnel.
- [ ] No direct application server inbound exposure exists.
- [ ] Database is inaccessible from the public internet.
- [ ] Devices use unique credentials.
- [ ] Device credentials can be revoked.
- [ ] Organization access is enforced.
- [ ] Media download links expire.
- [ ] Administrative operations are audited.

## **20. Architectural principles**

Seven decisions shape the architecture and should be fixed before implementation starts.

**1. Use a pull-based device architecture**

The Raspberry Pi initiates all communication. No inbound ports, remote port forwarding, or direct device exposure.

**2. Separate control plane and media plane**

The API manages deployments and configuration. Object storage distributes media independently.

**3. Treat deployments as immutable versions**

Every publication creates a version. Devices synchronize and activate versions atomically.

**4. Make offline playback mandatory**

The cloud is a management system, not a dependency for displaying advertisements.

**5. Design the player as an independent product**

The agent should be independently deployable, updateable, observable, and recoverable.

**6. Normalize media on the server**

Transcode and resize every upload into known-good renditions, so devices never meet a file they cannot decode.

**7. Reconcile desired and reported state**

The server records what each device should play and the device reports what it plays. Every screen problem shows up as a difference between the two.

## **21. Suggested repository structure**

I would use a monorepo.

```
screenpilot/
│
├── apps/
│   ├── web/                    # React dashboard
│   ├── api/                    # ASP.NET Core API
│   └── worker/                 # Background processing
│
├── player/
│   ├── agent/                  # Raspberry Pi daemon
│   ├── renderer/               # Playback engine
│   ├── installer/              # Device provisioning
│   └── systemd/                # Service definitions
│
├── packages/
│   ├── contracts/               # API schemas
│   ├── shared/                  # Shared utilities
│   └── design-system/            # UI components
│
├── infrastructure/
│   ├── docker/
│   ├── cloudflare/
│   ├── database/
│   └── deployment/
│
├── docs/
│   ├── product-spec.md
│   ├── architecture.md
│   ├── api-spec.md
│   ├── player-spec.md
│   └── security.md
│
└── docker-compose.yml
```

## **22. Decisions I would make before implementation**

There are a few important product decisions worth finalizing.

| Decision | My recommendation |
| --- | --- |
| Backend | ASP.NET Core |
| Frontend | React + TypeScript |
| Database | PostgreSQL |
| Media storage | Cloudflare R2 |
| Infrastructure access | Cloudflare Tunnel |
| Admin authentication | OIDC + optional Cloudflare Access |
| Device authentication | Per-device Ed25519 key, 15-minute access tokens |
| Device communication | HTTPS polling: 30-second check-in, ETag on manifests |
| Device player | Python |
| Rendering | mpv on KMS/DRM (confirm after the hardware spike) |
| Local player database | SQLite |
| Playback | Offline-first |
| Deployment | Immutable versions |
| Installation | One generic image, on-screen pairing code |
| Initial hardware | Raspberry Pi 4 / 5 |
| Media processing | FFmpeg renditions, H.264 1080p30 baseline |

### **What I would build first**

I would start with the following vertical slice:

1. **Pair a Raspberry Pi**: show the pairing code, claim the device, establish authenticated API connectivity.
2. **Upload an advertisement**: upload an image and configure its playback duration.
3. **Create a playlist**: add advertisements and set their order.
4. **Deploy to a TV**: synchronize content and activate the playlist.
5. **Verify offline playback**: disconnect the network, reboot, and confirm playback continues.
6. **Update the player remotely**: ship a new agent release and confirm it rolls back automatically when it fails to start.

This proves the entire product architecture before investing in advanced features.

## 23. Open questions

| Question | Why it matters | Proposed default |
| --- | --- | --- |
| Renderer: mpv / GStreamer or Chromium? | The video decode path differs between Pi 4 and Pi 5 | mpv. Confirmed on the Pi 4 by the playback spike (#13) with a zero-copy profile (player-spec §7.2); GStreamer `kmssink` also passed as the control. Pi 5 pending (#29). Rotation happens on the server (blueprint D26) |
| 4K content in the MVP? | Needs HEVC renditions and Pi 5 hardware | No; 1080p only |
| Device groups in the MVP? | Group targeting needs assignment precedence rules (9.4) | No; explicit device selection, groups in Phase 2 |
| Who builds and flashes SD images? | Decides provisioning tooling | One generic signed image with no per-device secrets |
| Proof-of-play retention | Storage cost versus advertiser reporting | 13 months |
| Fully self-hosted media option? | R2 ties the media plane to Cloudflare | Code against the S3 API; R2 by default, Garage supported (blueprint D25) |

Next documents, in order: PostgreSQL schema, OpenAPI contract, player state machine, security threat model, then the epic and story breakdown.
