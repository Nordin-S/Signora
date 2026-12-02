# Signora Database Schema v1.0

PostgreSQL 18. This DDL is the **target** that EF Core migrations must produce. Once the first migration exists, the migrations are authoritative and this document keeps the rationale.

## 1. Conventions

- Primary keys are `uuid` UUIDv7. The app generates them with `Guid.CreateVersion7()`; the database default `uuidv7()` covers manual inserts.
- Timestamps are `timestamptz`, written in UTC. `created_at` / `updated_at` are set by a save interceptor, not by triggers.
- Enumerations use `text` + `CHECK`, not PostgreSQL enum types. Adding a value is then a plain migration, and EF Core maps them as string-converted enums.
- Checksums are lowercase hex `text` with a `CHECK` on the format, which keeps debugging easy.
- Every tenant-owned table has `organization_id uuid NOT NULL`. Tables without it are listed in §3.
- Optimistic concurrency uses PostgreSQL's `xmin` system column, mapped in EF Core as a `uint` row version. The management API exposes it as the ETag.
- Soft deletion (`deleted_at`) is used only where history must survive (`media_asset`). Everything else is hard-deleted, guarded by "in use" checks.
- Naming: snake_case tables in the singular, `<table>_<cols>_idx` / `_key` for indexes. EFCore.NamingConventions handles the mapping. Primary keys are `<table>_pkey`, foreign keys `<table>_<col>_fkey`, checks `<table>_<col>_check`, all named explicitly so they match the PostgreSQL defaults. A check over several columns is named `<table>_<purpose>_check` (`device_resolution_override_check`, `rotated_rendition_ready_check`).
- `UNIQUE (…)` in the DDL below is created as a unique index named `<table>_<cols>_key`, not as a table constraint (EF Core's mapping). Upserts therefore name the columns, `ON CONFLICT (cols)`, never `ON CONSTRAINT`. The exception is `playlist_item_position_key`, which must be a deferrable constraint.
- Every index is declared explicitly. EF Core's automatic index per foreign key is turned off, because a foreign key alone does not justify an index.

### Database roles

| Role | Used by | Privileges |
| --- | --- | --- |
| `signora_owner` | `migrate` job only | Owns the schema, runs DDL |
| `signora_app` | `api`, `worker` | `SELECT, INSERT, UPDATE, DELETE` on all tables, except `audit_log`: `SELECT, INSERT` only |

```sql
-- infrastructure/database/init (run once, as superuser, passwords read from Docker secrets)
CREATE ROLE signora_owner LOGIN PASSWORD :'owner_password';
CREATE ROLE signora_app   LOGIN PASSWORD :'app_password';
CREATE DATABASE signora OWNER signora_owner;
\connect signora
CREATE SCHEMA hangfire AUTHORIZATION signora_app;   -- Hangfire (worker or API, whichever is first) installs its own tables here
-- In the first migration:
ALTER DEFAULT PRIVILEGES FOR ROLE signora_owner IN SCHEMA public
  GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO signora_app;
```

## 2. Tables

### 2.1 Organizations and users

```sql
CREATE TABLE organization (
  id                        uuid PRIMARY KEY DEFAULT uuidv7(),
  name                      text NOT NULL CHECK (length(name) BETWEEN 1 AND 200),
  default_fit               text NOT NULL DEFAULT 'contain'
                              CHECK (default_fit IN ('contain','cover','stretch','native')),
  default_background_color  text NOT NULL DEFAULT '#000000'
                              CHECK (default_background_color ~ '^#[0-9a-f]{6}$'),
  fallback_asset_id         uuid NULL,              -- FK added after media_asset; image shown when nothing can play
  created_at                timestamptz NOT NULL DEFAULT now(),
  updated_at                timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE app_user (                                -- "user" is reserved in PostgreSQL
  id                 uuid PRIMARY KEY DEFAULT uuidv7(),
  email              text NOT NULL,                  -- stored lowercased
  display_name       text NULL,
  oidc_issuer        text NULL,                      -- NULL until first login
  oidc_subject       text NULL,
  is_platform_admin  boolean NOT NULL DEFAULT false, -- may publish player releases
  created_at         timestamptz NOT NULL DEFAULT now(),
  last_login_at      timestamptz NULL,
  disabled_at        timestamptz NULL,
  CONSTRAINT app_user_oidc_check CHECK ((oidc_issuer IS NULL) = (oidc_subject IS NULL))
);
CREATE UNIQUE INDEX app_user_email_key ON app_user (lower(email));
CREATE UNIQUE INDEX app_user_oidc_key  ON app_user (oidc_issuer, oidc_subject);

CREATE TABLE membership (
  id               uuid PRIMARY KEY DEFAULT uuidv7(),
  organization_id  uuid NOT NULL REFERENCES organization(id),
  user_id          uuid NOT NULL REFERENCES app_user(id) ON DELETE CASCADE,
  role             text NOT NULL CHECK (role IN ('owner','administrator','editor','viewer')),
  created_at       timestamptz NOT NULL DEFAULT now(),
  created_by       uuid NULL REFERENCES app_user(id) ON DELETE SET NULL
);
CREATE UNIQUE INDEX membership_organization_id_user_id_key ON membership (organization_id, user_id);
CREATE INDEX membership_user_id_idx ON membership (user_id);   -- role lookup on every request
```

**Login binding.** On OIDC callback, look up `(issuer, subject)`. If it is not found, look for an unbound user (`oidc_issuer IS NULL`) with the same email, compared lowercased, and bind it, but only if the ID token's `email_verified` is `true`. A user bound to another subject is never rebound. A disabled user, or one without a membership, is rejected too. A rejected login gets "no access" and is audited as `auth.login_denied` with a `reason` (`unknown_user`, `email_not_verified`, `disabled`, `no_membership`). A login's writes (the binding, or `last_login_at`) commit in one transaction with its audit entry. When two first logins race for one binding, the loser's row version check fails, and it retries once, finding the user by subject. If the other login committed its binding between the two lookups, the email lookup finds the user already bound to this same `(issuer, subject)`, and the login proceeds as an ordinary one. With several memberships, the oldest one is the session's organization until there is an organization switcher. The binding and the per-request role lookup run before the request has a tenant, so they live in `Signora.Core/CrossTenant/` (`LoginBinding`, `SessionLookup`).

**Bootstrap.** On first start, the `Bootstrap:OwnerEmail` and `Bootstrap:OrganizationName` settings create the organization and the owner (reusing an existing user with that email) if no organization exists, audited as `member.added` by the system actor. The owner is also made a platform admin (`is_platform_admin = true`, also for a reused user), audited as the platform event `user.platform_admin_granted` (`organization_id` NULL). Nothing else sets the flag; installs bootstrapped earlier get it by SQL (infrastructure.md §10). Bootstrap is skipped, with a log entry, while migrations are pending or the database is unreachable, and the API starts anyway. It runs again on the next start.

### 2.2 Devices and device identity

```sql
CREATE TABLE device (
  id                          uuid PRIMARY KEY DEFAULT uuidv7(),
  organization_id             uuid NOT NULL REFERENCES organization(id),
  name                        text NOT NULL CHECK (length(name) BETWEEN 1 AND 100),
  location                    text NULL CHECK (length(location) <= 200),
  rotation                    smallint NOT NULL DEFAULT 0 CHECK (rotation IN (0,90,180,270)),
  resolution_override_width   integer NULL,
  resolution_override_height  integer NULL,
  default_fit                 text NULL CHECK (default_fit IN ('contain','cover','stretch','native')),
  activated_at                timestamptz NULL,      -- first successful claim
  revoked_at                  timestamptz NULL,      -- cleared when re-claimed
  revoked_by                  uuid NULL REFERENCES app_user(id),
  created_at                  timestamptz NOT NULL DEFAULT now(),
  created_by                  uuid NULL REFERENCES app_user(id),
  updated_at                  timestamptz NOT NULL DEFAULT now(),
  CHECK ((resolution_override_width IS NULL) = (resolution_override_height IS NULL)),
  CHECK (resolution_override_width  IS NULL OR resolution_override_width  BETWEEN 320 AND 7680),
  CHECK (resolution_override_height IS NULL OR resolution_override_height BETWEEN 240 AND 4320)
);
CREATE INDEX device_org_name_idx     ON device (organization_id, name);
CREATE INDEX device_org_location_idx ON device (organization_id, location);

-- Pairing requests from unclaimed devices. Platform table; organization_id only records the claim (§3).
CREATE TABLE device_pairing (
  id               uuid PRIMARY KEY DEFAULT uuidv7(),
  code             text NOT NULL CHECK (code ~ '^[0-9A-HJKMNP-TV-Z]{8}$'),  -- Crockford base32
  public_key       bytea NOT NULL CHECK (length(public_key) = 32),          -- raw Ed25519
  key_fingerprint  text NOT NULL CHECK (key_fingerprint ~ '^[0-9a-f]{64}$'),-- sha256(public_key)
  device_info      jsonb NOT NULL DEFAULT '{}',   -- model, serial, MACs, player version (display only)
  requester_ip     inet NULL,
  created_at       timestamptz NOT NULL DEFAULT now(),
  expires_at       timestamptz NOT NULL,          -- created_at + 15 min
  claimed_at       timestamptz NULL,
  claimed_by       uuid NULL REFERENCES app_user(id),
  organization_id  uuid NULL REFERENCES organization(id),
  device_id        uuid NULL REFERENCES device(id)
);
CREATE UNIQUE INDEX device_pairing_open_code_key ON device_pairing (code) WHERE claimed_at IS NULL;
CREATE INDEX device_pairing_fingerprint_idx      ON device_pairing (key_fingerprint, created_at DESC);

CREATE TABLE device_credential (
  id               uuid PRIMARY KEY DEFAULT uuidv7(),
  organization_id  uuid NOT NULL REFERENCES organization(id),
  device_id        uuid NOT NULL REFERENCES device(id),
  algorithm        text NOT NULL DEFAULT 'ed25519' CHECK (algorithm = 'ed25519'),
  public_key       bytea NOT NULL CHECK (length(public_key) = 32),
  key_fingerprint  text NOT NULL UNIQUE CHECK (key_fingerprint ~ '^[0-9a-f]{64}$'),
  status           text NOT NULL CHECK (status IN ('active','revoked')),
  pairing_id       uuid NULL REFERENCES device_pairing(id) ON DELETE SET NULL,
  created_at       timestamptz NOT NULL DEFAULT now(),
  last_used_at     timestamptz NULL,
  revoked_at       timestamptz NULL,
  revoked_by       uuid NULL REFERENCES app_user(id)
);
CREATE UNIQUE INDEX device_credential_one_active_key ON device_credential (device_id) WHERE status = 'active';

-- Single-use challenges for the token exchange. NOT tenant-owned.
CREATE TABLE device_auth_challenge (
  id           uuid PRIMARY KEY DEFAULT uuidv7(),
  nonce        bytea NOT NULL CHECK (length(nonce) = 32),
  created_at   timestamptz NOT NULL DEFAULT now(),
  expires_at   timestamptz NOT NULL,              -- created_at + 60 s
  consumed_at  timestamptz NULL
);

-- Opaque 15-minute access tokens, stored as sha256(token), hashed over the base64url string's ASCII bytes.
CREATE TABLE device_access_token (
  token_hash       bytea PRIMARY KEY CHECK (length(token_hash) = 32),
  organization_id  uuid NOT NULL REFERENCES organization(id),
  device_id        uuid NOT NULL REFERENCES device(id),
  credential_id    uuid NOT NULL REFERENCES device_credential(id),
  created_at       timestamptz NOT NULL DEFAULT now(),
  expires_at       timestamptz NOT NULL
);
CREATE INDEX device_access_token_device_idx  ON device_access_token (device_id);
CREATE INDEX device_access_token_expires_idx ON device_access_token (expires_at);
```

**Revocation** happens in one transaction: set `device.revoked_at`, set the active `device_credential` to `revoked`, delete that device's `device_access_token` rows, supersede its open `device_deployment`, delete its `device_pending_assignment`, expire its open `device_command` rows (`pending` or `delivered` become `expired`, so a device claimed again never runs an old command), remove it from campaign targets, and write an audit row. The device's next request gets `401 token_invalid`. Its next token attempt gets `403 device_revoked`.

### 2.3 Device runtime state

```sql
-- Latest reported state. One row per device, updated by every check-in.
CREATE TABLE device_state (
  device_id                uuid PRIMARY KEY REFERENCES device(id) ON DELETE CASCADE,
  organization_id          uuid NOT NULL REFERENCES organization(id),
  last_seen_at             timestamptz NOT NULL,
  last_ip                  inet NULL,
  player_version           text NULL,
  boot_id                  text NULL,
  uptime_seconds           bigint NULL,
  clock_synced             boolean NULL,
  player_status            text NULL CHECK (player_status IN ('pairing','idle','playing','fallback','error')),
  active_deployment_id     uuid NULL,             -- reported; no FK (device may report stale ids)
  active_manifest_hash     text NULL,
  previous_manifest_hash   text NULL,
  current_item_id          uuid NULL,
  current_advertisement_id uuid NULL,
  current_item_started_at  timestamptz NULL,
  sync_state               text NULL CHECK (sync_state IN ('idle','downloading','staged','failed')),
  sync_error_code          text NULL,
  sync_error_message       text NULL,
  last_sync_at             timestamptz NULL,      -- last successful activation or no-op confirmation
  last_playback_error_at   timestamptz NULL,
  last_playback_error_code text NULL,
  update_state             jsonb NULL,            -- {pendingVersion, failedVersion, failedAt}
  cpu_percent              real NULL,
  memory_percent           real NULL,
  cpu_temp_c               real NULL,
  throttled_flags          integer NULL,          -- raw get_throttled bitmask
  disk_free_bytes          bigint NULL,
  disk_total_bytes         bigint NULL,
  display_connected        boolean NULL,
  display_width            integer NULL,          -- detected mode
  display_height           integer NULL,
  display_refresh_hz       real NULL,
  inventory                jsonb NULL,            -- OS, kernel, model, serial, EDID summary, network interfaces
  inventory_at             timestamptz NULL,
  last_heartbeat_at        timestamptz NULL,      -- recorded_at of the latest device_heartbeat sample
  updated_at               timestamptz NOT NULL DEFAULT now()
) WITH (fillfactor = 70);                         -- leaves room for HOT updates

-- Sampled history (at most one row per device per 5 minutes). Retention: 30 days.
CREATE TABLE device_heartbeat (
  id               uuid PRIMARY KEY DEFAULT uuidv7(),
  organization_id  uuid NOT NULL REFERENCES organization(id),
  device_id        uuid NOT NULL REFERENCES device(id) ON DELETE CASCADE,
  recorded_at      timestamptz NOT NULL,
  player_status    text NULL,
  cpu_percent      real NULL,
  memory_percent   real NULL,
  cpu_temp_c       real NULL,
  disk_free_bytes  bigint NULL,
  active_manifest_hash text NULL
);
CREATE INDEX device_heartbeat_device_time_idx ON device_heartbeat (device_id, recorded_at DESC);
CREATE INDEX device_heartbeat_time_idx        ON device_heartbeat (recorded_at);

CREATE TABLE device_command (
  id               uuid PRIMARY KEY DEFAULT uuidv7(),
  organization_id  uuid NOT NULL REFERENCES organization(id),
  device_id        uuid NOT NULL REFERENCES device(id) ON DELETE CASCADE,
  type             text NOT NULL CHECK (type IN ('reboot','upload_logs')),
  payload          jsonb NOT NULL DEFAULT '{}',
  status           text NOT NULL DEFAULT 'pending'
                     CHECK (status IN ('pending','delivered','succeeded','failed','expired')),
  result           jsonb NULL,
  created_at       timestamptz NOT NULL DEFAULT now(),
  created_by       uuid NULL REFERENCES app_user(id),
  expires_at       timestamptz NOT NULL,          -- created_at + 24 h
  delivered_at     timestamptz NULL,
  completed_at     timestamptz NULL
);
CREATE INDEX device_command_pending_idx ON device_command (device_id) WHERE status IN ('pending','delivered');

CREATE TABLE device_log_upload (
  id               uuid PRIMARY KEY DEFAULT uuidv7(),
  organization_id  uuid NOT NULL REFERENCES organization(id),
  device_id        uuid NOT NULL REFERENCES device(id) ON DELETE CASCADE,
  command_id       uuid NULL REFERENCES device_command(id) ON DELETE SET NULL,
  storage_key      text NOT NULL,                 -- logs/{org}/{device}/{id}.jsonl.gz (R2 lifecycle: 30 days)
  size_bytes       bigint NOT NULL,
  created_at       timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX device_log_upload_device_idx ON device_log_upload (device_id, created_at DESC);
CREATE UNIQUE INDEX device_log_upload_command_key ON device_log_upload (command_id);  -- one upload per command (api-spec.md §8.7)
```

**Commands** (D17, api-spec.md §4.2, §8.2). `payload` is `{}` for `reboot` and `{ "sinceHours": 1..168 }` for `upload_logs`; `result` is `null` until the device answers, then `{ "logId": "…" }`, `{ "error": "…" }` or `{}`. `expires_at` is `created_at + 24 h`. A device has at most 5 open commands (`pending` or `delivered` and not expired): issuing one locks the device row, counts, and inserts, so concurrent issues queue. The check-in's delivery selects `pending` rows of its device with `FOR UPDATE SKIP LOCKED` and sets `delivered` and `delivered_at` in its own transaction, which is what makes a command deliver once; it takes the device row `FOR SHARE` first (§4.2, lock order); its result handling locks the `delivered`, unexpired rows it names (`FOR UPDATE`), so a result and `ExpireCommands` cannot both win. The grants to `signora_app` come from `signora_owner`'s default privileges like any table. `device_log_upload.command_id` is unique and a retry of the unique violation is the idempotent path of `POST /device/v1/logs` (api-spec.md §8.7); the object is written to `storage_key` before the row, so a crash between the two leaves an unreferenced object that the 30-day lifecycle rule removes.

**Heartbeat sampling.** The check-in handler updates `device_state` every time. It inserts into `device_heartbeat` only when the device's last sample is more than 5 minutes old or `player_status` changed. That check uses `device_state.last_heartbeat_at` and the previous `player_status`, so it costs no extra query. When a sample is due, the handler moves `last_heartbeat_at` with an `UPDATE` guarded on the value it read and inserts the sample only if that update hit the row, so concurrent check-ins write one sample. The rest of the row is last writer wins.

### 2.4 Media

```sql
CREATE TABLE media_asset (
  id                 uuid PRIMARY KEY DEFAULT uuidv7(),
  organization_id    uuid NOT NULL REFERENCES organization(id),
  kind               text NOT NULL CHECK (kind IN ('image','video')),
  name               text NOT NULL,             -- editable display name, defaults to filename
  original_filename  text NOT NULL,
  mime_type          text NOT NULL CHECK (mime_type IN
                       ('image/jpeg','image/png','image/webp','video/mp4','video/quicktime')),
  size_bytes         bigint NOT NULL CHECK (size_bytes > 0),
  storage_key        text NOT NULL,             -- originals/{org}/{asset_id}
  checksum_sha256    text NULL CHECK (checksum_sha256 ~ '^[0-9a-f]{64}$'), -- of the original, set by worker
  width              integer NULL,              -- of the original (after EXIF/rotation metadata)
  height             integer NULL,
  duration_ms        integer NULL,              -- video only
  probe              jsonb NULL,                -- trimmed ffprobe/vips output, for support
  thumbnail_key      text NULL,                 -- thumbnails/{org}/{asset_id}.webp
  status             text NOT NULL DEFAULT 'uploading'
                       CHECK (status IN ('uploading','processing','ready','failed')),
  failure_code       text NULL,                 -- unsupported_format, too_long, corrupt, ... (infrastructure.md §4.1 lists them)
  failure_message    text NULL,
  uploaded_by        uuid NULL REFERENCES app_user(id),
  created_at         timestamptz NOT NULL DEFAULT now(),
  processed_at       timestamptz NULL,
  deleted_at         timestamptz NULL
);
CREATE INDEX media_asset_org_created_idx ON media_asset (organization_id, created_at DESC) WHERE deleted_at IS NULL;
CREATE INDEX media_asset_checksum_idx    ON media_asset (organization_id, checksum_sha256);

ALTER TABLE organization ADD CONSTRAINT organization_fallback_asset_id_fkey
  FOREIGN KEY (fallback_asset_id) REFERENCES media_asset(id);

CREATE TABLE media_rendition (
  id               uuid PRIMARY KEY DEFAULT uuidv7(),
  organization_id  uuid NOT NULL REFERENCES organization(id),
  media_asset_id   uuid NOT NULL REFERENCES media_asset(id) ON DELETE CASCADE, -- purged with the asset (§4.3)
  profile          text NOT NULL CHECK (profile IN ('h264_1080p30','image_1080p')),
  storage_key      text NOT NULL,               -- renditions/{org}/{checksum}.{ext}
  checksum_sha256  text NOT NULL CHECK (checksum_sha256 ~ '^[0-9a-f]{64}$'),
  size_bytes       bigint NOT NULL,
  mime_type        text NOT NULL CHECK (mime_type IN ('image/jpeg','image/png','video/mp4')),
  width            integer NOT NULL,
  height           integer NOT NULL,
  duration_ms      integer NULL,
  created_at       timestamptz NOT NULL DEFAULT now(),
  UNIQUE (media_asset_id, profile)
);
CREATE INDEX media_rendition_checksum_idx ON media_rendition (checksum_sha256);
```

```sql
-- Rotated renditions (D26). Derived from a rotation-0 rendition, keyed by its checksum, so they survive reprocessing
-- and a deployment's snapshot (which holds rotation-0 checksums) resolves to the same files at any later time.
CREATE TABLE rotated_rendition (
  id                 uuid PRIMARY KEY DEFAULT uuidv7(),
  organization_id    uuid NOT NULL REFERENCES organization(id),
  base_checksum      text NOT NULL CHECK (base_checksum ~ '^[0-9a-f]{64}$'), -- the rotation-0 rendition it is made from
  rotation           smallint NOT NULL CHECK (rotation IN (90,180,270)),     -- turned clockwise (player-spec.md §7.4)
  status             text NOT NULL DEFAULT 'queued' CHECK (status IN ('queued','processing','ready','failed')),
  claimed_at         timestamptz NULL,          -- set with 'processing'; an expired claim is requeued
  storage_key        text NULL,                 -- renditions/{org}/{checksum}.{ext}; set when ready
  checksum_sha256    text NULL CHECK (checksum_sha256 ~ '^[0-9a-f]{64}$'),
  size_bytes         bigint NULL,
  width              integer NULL,              -- of the file: a landscape video's 90° rendition is 1080×1920
  height             integer NULL,
  failure_code       text NULL,
  attempts           integer NOT NULL DEFAULT 0, -- claims since last queued; 3 claims without a result → failed (worker_crashed)
  created_at         timestamptz NOT NULL DEFAULT now(),
  completed_at       timestamptz NULL,
  UNIQUE (organization_id, base_checksum, rotation),
  CONSTRAINT rotated_rendition_ready_check CHECK (status <> 'ready' OR (storage_key IS NOT NULL AND checksum_sha256 IS NOT NULL AND size_bytes IS NOT NULL))
);
CREATE INDEX rotated_rendition_queued_idx ON rotated_rendition (created_at) WHERE status IN ('queued','processing');
CREATE INDEX rotated_rendition_checksum_idx ON rotated_rendition (checksum_sha256);
```

`rotated_rendition` is also the work queue: a row is inserted as `queued` in the same transaction as whatever needs it (infrastructure.md §4.2), so no request is lost between a commit and a job enqueue. MIME type and duration are those of the base rendition. The thumbnail is never rotated.

`organization` and `media_asset` reference each other (`fallback_asset_id`, `organization_id`), so a fallback is set in a separate save after its asset exists.

Rendition object keys are content-addressed within an organization, so re-processing identical output is idempotent. Reprocessing an asset (for example with a new ffmpeg profile) replaces the rendition row. Deployments that already captured the old checksum keep working, because purging the old object follows the rule in §4.3.

### 2.5 Advertisements and playlists

```sql
CREATE TABLE advertisement (
  id                uuid PRIMARY KEY DEFAULT uuidv7(),
  organization_id   uuid NOT NULL REFERENCES organization(id),
  name              text NOT NULL CHECK (length(name) BETWEEN 1 AND 200),
  media_asset_id    uuid NOT NULL REFERENCES media_asset(id),
  duration_seconds  integer NULL CHECK (duration_seconds BETWEEN 1 AND 3600), -- required for images, NULL for video (MVP)
  fit               text NULL CHECK (fit IN ('contain','cover','stretch','native')), -- NULL = inherit
  background_color  text NULL CHECK (background_color ~ '^#[0-9a-f]{6}$'),          -- NULL = inherit
  enabled           boolean NOT NULL DEFAULT true,
  created_at        timestamptz NOT NULL DEFAULT now(),
  created_by        uuid NULL REFERENCES app_user(id),
  updated_at        timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX advertisement_org_name_idx  ON advertisement (organization_id, name);
CREATE INDEX advertisement_media_idx     ON advertisement (media_asset_id);

CREATE TABLE playlist (
  id               uuid PRIMARY KEY DEFAULT uuidv7(),
  organization_id  uuid NOT NULL REFERENCES organization(id),
  name             text NOT NULL CHECK (length(name) BETWEEN 1 AND 200),
  created_at       timestamptz NOT NULL DEFAULT now(),
  created_by       uuid NULL REFERENCES app_user(id),
  updated_at       timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX playlist_org_name_idx ON playlist (organization_id, name);

CREATE TABLE playlist_item (
  id                         uuid PRIMARY KEY DEFAULT uuidv7(),
  organization_id            uuid NOT NULL REFERENCES organization(id),
  playlist_id                uuid NOT NULL REFERENCES playlist(id) ON DELETE CASCADE,
  advertisement_id           uuid NOT NULL REFERENCES advertisement(id),
  position                   integer NOT NULL CHECK (position >= 0),
  duration_seconds_override  integer NULL CHECK (duration_seconds_override BETWEEN 1 AND 3600), -- images only (MVP)
  CONSTRAINT playlist_item_position_key UNIQUE (playlist_id, position) DEFERRABLE INITIALLY DEFERRED
);
CREATE INDEX playlist_item_ad_idx ON playlist_item (advertisement_id);
```

The application enforces these rules, because they cross tables:
- Image advertisements need `duration_seconds`; it defaults to 10 in the editor. Video advertisements must leave it `NULL`.
- `duration_seconds_override` is rejected on items whose advertisement is a video. An advertisement whose items carry an override cannot be switched to a video (`PATCH /advertisements` answers `400` on `mediaAssetId`), so the rule holds after the fact too.
- `PUT /playlists/{id}` replaces the whole item list and rewrites `position` densely from 0. The deferred unique constraint lets that happen in one transaction. The playlist's `xmin` is the `If-Match` token, so the update also bumps `playlist.updated_at` to change it.

### 2.6 Campaigns and deployments

```sql
CREATE TABLE campaign (
  id               uuid PRIMARY KEY DEFAULT uuidv7(),
  organization_id  uuid NOT NULL REFERENCES organization(id),
  name             text NOT NULL CHECK (length(name) BETWEEN 1 AND 200),
  playlist_id      uuid NOT NULL REFERENCES playlist(id),
  created_at       timestamptz NOT NULL DEFAULT now(),
  created_by       uuid NULL REFERENCES app_user(id),
  updated_at       timestamptz NOT NULL DEFAULT now()
);

-- Intended audience. A device is a target of at most one campaign (decision D10).
CREATE TABLE campaign_target (
  campaign_id      uuid NOT NULL REFERENCES campaign(id) ON DELETE CASCADE,
  device_id        uuid NOT NULL REFERENCES device(id) ON DELETE CASCADE,
  organization_id  uuid NOT NULL REFERENCES organization(id),
  added_at         timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (campaign_id, device_id)
);
CREATE UNIQUE INDEX campaign_target_device_key ON campaign_target (device_id);

-- Immutable content snapshot, one per publish.
CREATE TABLE deployment (
  id               uuid PRIMARY KEY DEFAULT uuidv7(),
  organization_id  uuid NOT NULL REFERENCES organization(id),
  campaign_id      uuid NOT NULL REFERENCES campaign(id),
  version          integer NOT NULL,             -- 1, 2, 3 ... per campaign
  playlist_id      uuid NOT NULL,                -- as published; no FK, the playlist may be deleted later
  snapshot         jsonb NOT NULL,               -- resolved items + fallback, for UI and audit (§2.6.1)
  target_device_ids uuid[] NOT NULL,             -- devices the publish targeted, incl. those that waited (D26); redeploy default
  item_count       integer NOT NULL,
  total_bytes      bigint NOT NULL,              -- sum of distinct rendition sizes
  created_at       timestamptz NOT NULL DEFAULT now(),
  created_by       uuid NULL REFERENCES app_user(id),
  UNIQUE (campaign_id, version)
);
CREATE INDEX deployment_org_created_idx ON deployment (organization_id, created_at DESC);

-- One manifest per distinct display configuration within a deployment.
CREATE TABLE deployment_manifest (
  id               uuid PRIMARY KEY DEFAULT uuidv7(),
  organization_id  uuid NOT NULL REFERENCES organization(id),
  deployment_id    uuid NOT NULL REFERENCES deployment(id),
  content_hash     text NOT NULL CHECK (content_hash ~ '^[0-9a-f]{64}$'), -- sha256(manifest_json bytes); the ETag
  manifest_json    text NOT NULL,                -- exact bytes served to devices; never jsonb (would reorder keys)
  created_at       timestamptz NOT NULL DEFAULT now(),
  UNIQUE (deployment_id, content_hash)
);

-- Desired state per device, with history. Exactly one open row per device.
CREATE TABLE device_deployment (
  id               uuid PRIMARY KEY DEFAULT uuidv7(),
  organization_id  uuid NOT NULL REFERENCES organization(id),
  device_id        uuid NOT NULL REFERENCES device(id) ON DELETE CASCADE,
  deployment_id    uuid NOT NULL REFERENCES deployment(id),
  manifest_id      uuid NOT NULL REFERENCES deployment_manifest(id),
  status           text NOT NULL DEFAULT 'pending'
                     CHECK (status IN ('pending','downloading','staged','active','failed')),
  bytes_total      bigint NULL,
  bytes_done       bigint NULL,
  files_total      integer NULL,
  files_done       integer NULL,
  error_code       text NULL,
  error_message    text NULL,
  assigned_at      timestamptz NOT NULL DEFAULT now(),
  assigned_by      uuid NULL REFERENCES app_user(id),
  status_at        timestamptz NOT NULL DEFAULT now(),
  activated_at     timestamptz NULL,
  superseded_at    timestamptz NULL              -- set when replaced; row becomes history
);
CREATE UNIQUE INDEX device_deployment_open_key ON device_deployment (device_id) WHERE superseded_at IS NULL;
CREATE INDEX device_deployment_deployment_idx  ON device_deployment (deployment_id);

-- An assignment waiting for rotated renditions (D26). At most one per device; the open device_deployment row is
-- untouched until it resolves, so the device keeps playing and can still fetch what it plays.
CREATE TABLE device_pending_assignment (
  device_id        uuid PRIMARY KEY REFERENCES device(id) ON DELETE CASCADE,
  organization_id  uuid NOT NULL REFERENCES organization(id),
  deployment_id    uuid NOT NULL REFERENCES deployment(id),
  status           text NOT NULL DEFAULT 'preparing' CHECK (status IN ('preparing','failed')),
  error_code       text NULL,                    -- rendition_failed, internal_error
  assigned_at      timestamptz NOT NULL DEFAULT now(),
  assigned_by      uuid NULL REFERENCES app_user(id)
);
CREATE INDEX device_pending_assignment_deployment_idx ON device_pending_assignment (deployment_id);
```

#### 2.6.1 Snapshot vs manifest

- `deployment.snapshot` (jsonb) holds everything that is the same for all target devices: the ordered items with resolved advertisement fields (type, rotation-0 rendition, duration, and the advertisement's own `fit` and `background`, null to inherit), the fallback as its rotation-0 rendition (or null), and the organization's default fit and background as of the publish. It is written once and never updated, so re-resolving a manifest for a display change never reads the live playlist, advertisements or organization. The manifest's `createdAt` is the deployment's `created_at` cut to milliseconds, so a re-resolution repeats it. A fallback that is not a ready image with a rendition is stored as null.
- `deployment_manifest.manifest_json` is the snapshot combined with one device's display resolution (rotation, resolution, inherited fit and background), serialized deterministically. Format: sync-protocol.md §6.
- Manifest rows are immutable. A display change on a device inserts (or reuses) a manifest row for the same deployment and repoints that device's open `device_deployment` row. This is the one permitted in-place update besides status and progress (decision D7).
- **Rotated renditions** (D26). The snapshot holds rotation-0 rendition checksums. Resolving a manifest for rotation 90, 180 or 270 maps each of them, and the fallback's, to its `ready` `rotated_rendition` row. If any is missing, the assignment does not touch `device_deployment`: it upserts `device_pending_assignment` for the device and queues each missing `rotated_rendition`, in the same transaction. Queueing is `INSERT … ON CONFLICT (organization_id, base_checksum, rotation) DO UPDATE SET status = 'queued', attempts = 0, failure_code = NULL, claimed_at = NULL, completed_at = NULL WHERE rotated_rendition.status = 'failed'`, so an existing row is kept and a failed one is retried by any new cause.
- An assignment is a deploy or redeploy (for its deployment), or a display change. A display change re-resolves the deployment of the device's pending row if it has one, otherwise that of its open row, so a waiting deploy is never dropped. Either way the device's pending row is replaced, so the latest assignment wins, and one that is ready at once assigns at once.
- The resolver (infrastructure.md §4.2) assigns a pending row when its last rendition is ready and deletes it. If the pending deployment is the one in the device's open row, that row is repointed (a display change, D7); otherwise the open row is superseded and a new `pending` row inserted (a deploy); if a rendition failed, the row becomes `failed` (`rendition_failed`); a row the resolver cannot resolve at all (a snapshot that does not read, a deployment that is gone) becomes `failed` with `internal_error` and is logged once, while a transient database or network error leaves it for the next pass. It locks the device's pending row (`SELECT … FOR UPDATE`), runs under `SERIALIZABLE` like the deploy transaction, deletes only the row it read (same `deployment_id` and `assigned_at`), and skips (deleting the row) devices that are revoked or not activated. It locks the device row first and the pending row second (the deploy's order, §4.2); a deploy that replaced the row meanwhile surfaces as a serialization failure and the retry resolves the newer row. A manifest of the same bytes is reused, not inserted again. A display-change repoint whose manifest is the open row's changes nothing; otherwise the open row goes back to `pending` (progress and error cleared), as in sync-protocol.md §9. Revocation supersedes the open row and deletes the pending row (§2.2). A display change runs in the same `SERIALIZABLE` transaction that changed the device (the device locked, then its pending row): it replaces the pending row (keeping its `assigned_by` and `assigned_at`), queues the missing renditions and runs the resolver, so a manifest that is ready is assigned at once. A pending row whose deployment or snapshot cannot be read is dropped and the open row's deployment is re-resolved, so it never blocks a display change.

### 2.7 Proof of play

```sql
CREATE TABLE playback_event (
  id                uuid NOT NULL,               -- device-generated UUIDv7, idempotency key
  organization_id   uuid NOT NULL,
  device_id         uuid NOT NULL,
  deployment_id     uuid NOT NULL,
  manifest_hash     text NOT NULL,
  item_id           uuid NOT NULL,               -- playlist_item id as snapshotted
  advertisement_id  uuid NOT NULL,
  asset_checksum    text NOT NULL,
  started_at        timestamptz NOT NULL,
  ended_at          timestamptz NOT NULL,
  duration_ms       integer NOT NULL,
  status            text NOT NULL CHECK (status IN ('completed','interrupted','failed')),
  error_code        text NULL,
  clock_synced      boolean NOT NULL,
  received_at       timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id, started_at)
) PARTITION BY RANGE (started_at);

CREATE TABLE playback_event_default PARTITION OF playback_event DEFAULT;   -- catches unsynced-clock outliers
-- Monthly partitions, created ahead by the PartitionMaintenance job:
CREATE TABLE playback_event_2026_11 PARTITION OF playback_event
  FOR VALUES FROM ('2026-11-01') TO ('2026-12-01');

CREATE INDEX playback_event_ad_time_idx     ON playback_event (organization_id, advertisement_id, started_at);
CREATE INDEX playback_event_device_time_idx ON playback_event (device_id, started_at);
```

There are no foreign keys, so ingest stays cheap and history survives device or advertisement deletion. Inserts use `ON CONFLICT (id, started_at) DO NOTHING`, so a retried batch is a no-op. `PlaybackEvent` is a read-only EF entity (key `(id, started_at)`, `ITenantOwned`, so the tenant filter covers every reader) mapped with `ExcludeFromMigrations`: the migration `PlaybackEvents` creates the partitioned table in raw SQL, with the default partition and the current and next month's partitions, and ingest writes it with raw SQL (the device's token supplies `organization_id`). The status check is named `playback_event_status_check`. Events with `clock_synced = false` are stored as reported. Reports in later phases can filter or re-base them on `received_at`.

### 2.8 Audit log

```sql
CREATE TABLE audit_log (
  id               uuid PRIMARY KEY DEFAULT uuidv7(),
  organization_id  uuid NULL REFERENCES organization(id),   -- NULL for platform-level events
  occurred_at      timestamptz NOT NULL DEFAULT now(),
  actor_type       text NOT NULL CHECK (actor_type IN ('user','device','system')),
  actor_user_id    uuid NULL,
  actor_device_id  uuid NULL,
  action           text NOT NULL,                -- e.g. device.revoked (catalog: api-spec.md §6)
  target_type      text NULL,
  target_id        uuid NULL,
  details          jsonb NOT NULL DEFAULT '{}',  -- changed fields; never secrets
  ip               inet NULL,
  user_agent       text NULL
);
CREATE INDEX audit_log_org_time_idx ON audit_log (organization_id, occurred_at DESC);
CREATE INDEX audit_log_target_idx   ON audit_log (target_type, target_id);

REVOKE UPDATE, DELETE, TRUNCATE ON audit_log FROM signora_app;
```

### 2.9 Player releases (platform-level)

```sql
CREATE TABLE player_release (
  id               uuid PRIMARY KEY DEFAULT uuidv7(),
  version          text NOT NULL UNIQUE CHECK (version ~ '^\d+\.\d+\.\d+$'),
  storage_key      text NOT NULL,                -- releases/{id}/signora-player-{version}-linux-aarch64.tar.zst
  sha256           text NOT NULL CHECK (sha256 ~ '^[0-9a-f]{64}$'),
  size_bytes       bigint NOT NULL,
  signature        text NOT NULL,                -- base64 Ed25519, signed offline (D28, sync-protocol.md §12)
  signing_key_id   text NOT NULL,
  status           text NOT NULL DEFAULT 'uploaded' CHECK (status IN ('uploaded','current','retired')),
  notes            text NULL,
  created_at       timestamptz NOT NULL DEFAULT now(),
  created_by       uuid NULL REFERENCES app_user(id),
  published_at     timestamptz NULL
);
CREATE UNIQUE INDEX player_release_current_key ON player_release ((true)) WHERE status = 'current';
```

A release that is still `uploaded` can be deleted (hard delete, under the row lock; api-spec.md §4.7). Publishing locks (a transaction-level advisory lock, then the row) and moves the old `current` to `retired` before setting the new one, so the partial unique index only ever fires as a backstop. The EF migration creates the index by hand (EF cannot model an index over a constant) and `version` as a unique index named `player_release_version_key`. `audit_log` rows for `release.created|published|deleted` have `organization_id` NULL (§2.8); platform admins' query filter admits them, so the organization audit view filters `organization_id IS NOT NULL`.

The server never holds the release signing key, so a compromised server cannot push code to devices.

### 2.10 Data Protection keys (platform-level)

The API's ASP.NET Core Data Protection key ring (application name `Signora`), so cookies survive a restart of the read-only `api` container (infrastructure.md §3). The API's own `IXmlRepository` (`DataProtectionKeyRepository`) reads all rows ordered by `created_at` and inserts one per key or revocation element; the `Microsoft.AspNetCore.DataProtection.EntityFrameworkCore` package is not used, so only the API carries Data Protection.

```sql
CREATE TABLE data_protection_key (
  id            uuid PRIMARY KEY DEFAULT uuidv7(),
  friendly_name text NULL,
  xml           text NOT NULL,   -- the key element, unencrypted (security.md WEB-8, R11)
  created_at    timestamptz NOT NULL DEFAULT now()
);
```

No `organization_id` and no query filter. `signora_app` gets the default grants (§1); rows are only ever inserted (a new key, or the revocation of one). Keys last 90 days by default and a new one is created a few days before the old one expires, so the table stays tiny. The backup includes it. The worker connects as the same role and can therefore read the table (security.md WEB-8).

## 3. Tenant isolation

**Platform tables**, which have no tenant and bypass the tenant filter by design: `organization`, `app_user`, `device_pairing`, `device_auth_challenge`, `player_release`, `data_protection_key`. None has `organization_id` except `device_pairing`, whose nullable one only records the claim: the pairing and token endpoints read the row before there is a tenant. `audit_log` has a nullable `organization_id` and is filtered with `organization_id = current OR` (platform admins only) `IS NULL`.

Implementation in `Signora.Core` (`Tenancy/`):

1. `TenantContext` (scoped) exposes `OrganizationId` and `IsPlatformAdmin`. The API sets it from the principal's `signora:organization_id` claim, which the session (management) and the access token (device) both carry. Background jobs set it explicitly per organization. Once set, neither value can change within a unit of work. **Unset means no tenant:** tenant-owned queries return nothing, and tenant-owned writes throw. Any `/api/v1` request without a tenant gets `401 unauthenticated` from middleware, before routing and model binding. `organization` itself is read through `SignoraDbContext.CurrentOrganization`, which is empty without a tenant, never with a hand-written `Id == tenant` predicate.
2. `SignoraDbContext.OnModelCreating` applies the named filter `tenant` (`e.OrganizationId == Tenant.OrganizationId`) to every entity implementing `ITenantOwned`. `audit_log` gets its own `tenant` filter (above), with an explicit "tenant is set" check, because under EF Core's C# null semantics `NULL == NULL` is true. Model tests fail if an `ITenantOwned` entity has no filter, or if a table outside the list above lacks `organization_id`.
3. `TenantInterceptor` (a `SaveChangesInterceptor`) sets `OrganizationId` on added `ITenantOwned` entities that have none. It throws if an added, modified or deleted entity belongs to another organization, or if a modification moves a row to another organization. This covers entities that reach the context without a query (`Add`, `Attach`, `Update`). For `audit_log`, a new row with an organization must belong to the tenant, while NULL platform rows (denied logins, platform events) are always allowed. `AuditTrail` takes the organization from `TenantContext`. Bulk `ExecuteUpdate`/`ExecuteDelete` bypass interceptors: the filter still scopes their rows, but they must never set `organization_id`.
4. `IgnoreQueryFilters()` is allowed only in `Signora.Core/CrossTenant/` (pairing lookup, token validation, maintenance jobs). The folder is not `System/`, because a `Signora.Core.System` namespace would shadow `System` inside `Signora.Core`. A test scans `apps/` and `packages/` for any other use.
5. The cross-tenant suite (`tests/Signora.Api.Tests/CrossTenant/`) seeds two organizations and calls every management endpoint as a member of org A, using org B's IDs. Every call must return `404`. An endpoint without IDs, such as `GET /api/v1/organization`, asserts instead that it returns A and never B. Each new endpoint gets a case in `CrossTenantEndpoints`. A test fails if an `/api/v1` endpoint is mapped without one.
6. **Foreign keys stay inside the tenant.** Foreign keys reference `id` alone, not `(organization_id, id)`, so the database would accept a row pointing at another tenant's row. Every foreign-key value taken from a request (an advertisement's `media_asset_id`, a playlist item's `advertisement_id`, the organization's `fallback_asset_id`, …) is therefore resolved through a tenant-filtered query before it is written; an ID of another tenant then gets the same answer as an ID that does not exist. Each endpoint that accepts one tests it with the other organization's ID. No composite foreign keys.

## 4. Lifecycle, retention and maintenance jobs

### 4.1 Hangfire recurring jobs (worker)

| Job | Schedule | Action |
| --- | --- | --- |
| `PruneAuthArtifacts` | every 15 min | Delete expired `device_access_token`, consumed or expired `device_auth_challenge`, `device_pairing` rows unclaimed for 24 h |
| `ExpireCommands` | hourly | `pending`/`delivered` → `expired` after `expires_at`, locking the rows in id order with `SKIP LOCKED` (a row a check-in or revoke holds is left for the next hour); also deletes `device_log_upload` rows older than 30 days (`DeviceLogUpload.Retention`, the `logs/` lifecycle of infrastructure.md §6) |
| `PruneHeartbeats` | daily 03:10 UTC | Delete `device_heartbeat` older than 30 days |
| `PartitionMaintenance` | daily 03:20 UTC | Create `playback_event` partitions for the next 2 months; detach and drop partitions older than 13 months; delete default-partition rows older than 13 months by `received_at` |
| `PurgeStaleUploads` | daily 03:30 UTC | Assets in `uploading` for over 24 h: delete the object if present, then the row |
| `PurgeDeletedMedia` | daily 03:40 UTC | See §4.3 |
| `ScheduleRotations` | every minute | Requeue expired `rotated_rendition` claims; enqueue `ProcessRotations` (queue `media`, at most one waiting or running) when rows are queued. It is also enqueued after a commit that queued rows (infrastructure.md §4.2) |

`PartitionMaintenance` calls the database function `playback_event_maintain(months_ahead, retention_months)`, because the worker's role `signora_app` may neither create nor drop tables. The migration creates the function as `signora_owner` with `SECURITY DEFINER`, revokes `EXECUTE` from `PUBLIC` and grants it to `signora_app`. It runs with the owner's rights, so it trusts nothing the caller can shadow: `search_path = pg_catalog, public, pg_temp`, every table it touches schema-qualified, no temporary objects, and arguments checked inside (`months_ahead` 0..12, `retention_months` 13..120; it works from the database clock). It creates the partitions `playback_event_YYYY_MM` of this month and the next 2 (existing ones are left alone), detaches and drops those that end 13 months ago or earlier, and deletes default-partition rows whose `received_at` is that old. It is idempotent, and a transaction-level advisory lock makes overlapping runs take turns. When the default partition already holds rows in the range of a partition it creates (an unsynced clock ahead of time), it builds the month as a table of its own, moves those rows into it and attaches it (locking the parent before the default partition, the order an insert takes them in).

### 4.2 Deletion guards (API, `409 in_use`)

- Media asset: blocked while any advertisement references it, and while it is the organization's fallback (`organization.fallback_asset_id`; that foreign key stays `NO ACTION`, so the purge in §4.3 never meets a deleted fallback). Deleting sets `deleted_at` and hides it everywhere: `MediaAsset` has a second named query filter, `soft_delete` (`deleted_at IS NULL`), next to `tenant`. Two jobs in `Signora.Core/CrossTenant/` bypass it: the purge job (§4.3), with `IgnoreQueryFilters(["soft_delete"])`, which keeps the tenant filter, and `PurgeStaleUploads` (§4.1), with `IgnoreQueryFilters()`, because it runs without a tenant across every organization and also purges unfinished uploads that were deleted. The guard runs in one transaction: `DELETE /media/{id}` locks the asset row (`FOR UPDATE`), then checks the references, then sets `deleted_at`. Whatever starts referencing an asset (an advertisement's `media_asset_id`, and the organization's `fallback_asset_id`) resolves it with `FOR SHARE` in its own transaction, so either it commits first and the delete sees the reference, or it waits and then finds the asset deleted.
- Advertisement: blocked while any playlist item references it. `DELETE /advertisements/{id}` locks the row (`FOR UPDATE`, raw SQL that also filters `organization_id`), then checks `playlist_item`, then deletes. A playlist create or `PUT` resolves the advertisements of its items in id order with `FOR SHARE` in its own transaction (after locking its playlist), so either it commits first and the delete sees the item, or it waits and finds the advertisement gone. The same row lock serializes `PATCH /advertisements/{id}`: swapping to a video is refused while an item of the advertisement has `duration_seconds_override` (§2.5), and a playlist write that adds such an override waits for the PATCH and then fails the video check.
- Playlist: blocked while any campaign references it. `DELETE /playlists/{id}` and `PUT /playlists/{id}` lock the playlist row (`FOR UPDATE`) first; `DELETE` then checks `campaign`. Whatever starts referencing a playlist (a campaign create or update) resolves it with `FOR SHARE` in its own transaction. Lock order everywhere: devices (by id), then campaigns (by id), then the playlist, then advertisements (by id), then media assets; the commands of a device come last, after its device row and its other rows (below); a path takes only the ones it needs, and none takes them the other way round (a campaign write holds its devices and campaigns before it takes the playlist `FOR SHARE`, and so before a playlist write could hold it).
- Device commands: the one order is the device row, then the device's other rows, then its `device_command` rows by id. A check-in takes the device `FOR SHARE` first thing in its transaction (so it queues behind a revoke or a command issue, which take it `FOR UPDATE`, and not behind other check-ins), then locks the commands it answers (`FOR UPDATE`, by id) and then the ones it delivers (`SKIP LOCKED`, which never waits). Issuing a command and revoking lock the device first, so the revoke's update of the device's commands needs no ordering of its own: the device lock keeps check-ins and issues out. `ExpireCommands` takes no device lock and so never waits: it locks by id with `SKIP LOCKED`. `POST /device/v1/logs` locks no row; it serializes per command with a transaction-level advisory lock (`pg_try_advisory_xact_lock`, never waits).
- Campaign: blocked while any open `device_deployment` or `device_pending_assignment` points at one of its deployments. The guard runs in one transaction: `DELETE /campaigns/{id}` locks the campaign row (`FOR UPDATE`), then checks, then deletes; a deploy locks it `FOR UPDATE` before inserting a deployment (it also takes the next `version` and, when it changes the campaign's audience, gives it a new `updated_at`). A campaign with any deployment, open or not, is also blocked, because `deployment.campaign_id` keeps history. Campaign writes lock in the order devices (`FOR UPDATE`, by id: the requested ones and, for a PATCH, those the campaign targets now), campaigns (`FOR UPDATE`, by id: this one and every one a device moves out of, which also get a new `updated_at` so their ETag changes), playlist (`FOR SHARE`). Revocation locks the device first, too, and removes it from its campaign's targets (bumping that campaign's `updated_at`). `DELETE /campaigns/{id}` follows the same order (the devices its audience holds, then the campaign), because its cascade deletes the audience's rows. A deploy changes device targets (D10), so it takes the devices it targets (`FOR UPDATE`, by id) before its campaign and the campaigns a device moves out of (`FOR UPDATE`, by id), and never locks a campaign first; then the playlist, the advertisements (by id) and the assets (by id, including the organization's fallback asset, which the snapshot references) `FOR SHARE`. A redeploy (`POST /deployments/{id}/redeploy`) takes the same devices and campaigns in the same order, reads its snapshot from the deployment instead of the live playlist, and then locks the `media_rendition` rows of the snapshot's checksums (`FOR SHARE`, by id) to check that none was purged; it never takes the playlist, advertisements or assets. Devices come first so that a device's target cannot change while a writer holds it; a PATCH whose target list changed between the unlocked read that picks the devices and the campaign lock starts over.
- Device: not deletable in the MVP. Revoked devices are filtered out of the default list.

### 4.3 Purging media objects

A soft-deleted asset's objects (original, renditions, thumbnail) are deleted from storage only when no **open** `device_deployment`, no `device_pending_assignment`'s deployment snapshot and no device's reported active or previous manifest references the rendition checksum or a rotated rendition made from it. After that the asset row is hard-deleted (renditions cascade). A rendition object, and the `rotated_rendition` rows and objects made from it, are deleted only when no remaining asset has a rendition with the same checksum (identical uploads share them). The same job deletes `rotated_rendition` rows (and objects) whose base checksum no longer belongs to any asset's rendition and is referenced by no open, pending or reported manifest, which cleans up after reprocessing. It skips `processing` rows until the next run; a worker that finishes a row that is gone deletes the object it uploaded. Historic deployments can then no longer be redeployed; the redeploy endpoint checks for missing renditions and returns `409 media_purged`.

## 5. Derived device status

Status is never stored. It is computed in the query, with `@now` passed as a parameter and the thresholds coming from configuration (`Signora:DeviceStatus:OfflineAfter`, `PlaybackErrorWindow`; defaults as below):

```sql
CASE
  WHEN d.revoked_at IS NOT NULL                             THEN 'revoked'
  WHEN d.activated_at IS NULL                               THEN 'pending'
  WHEN s.last_seen_at IS NULL
    OR s.last_seen_at < @now - interval '90 seconds'        THEN 'offline'
  WHEN s.sync_state = 'failed'
    OR s.player_status IN ('fallback','error')
    OR s.last_playback_error_at > @now - interval '10 minutes'
    OR s.display_connected = false                          THEN 'degraded'
  ELSE                                                           'online'
END
```

EF Core expresses this as a LINQ projection in one place (`DeviceStatusProjection`), reused by the device list, the dashboard counts and the filters.

## 6. Size estimates (300 devices)

| Table | Growth | Retained size |
| --- | --- | --- |
| `device_state` | 300 rows, ~10 updates/s | negligible |
| `device_heartbeat` | ~86k rows/day | ~2.6 M rows (30 days), < 1 GB |
| `playback_event` | ~1.7 M rows/day at 15 s ads | ~660 M rows (13 months), ~120–150 GB with indexes |
| `audit_log` | hundreds/day | negligible |

Proof-of-play dominates storage. When it becomes a problem, add a daily aggregate table and shorten raw retention. That is a Phase 2 analytics decision, deliberately not pre-built.
