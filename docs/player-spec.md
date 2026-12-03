# Signora Player Specification v1.0

The software on each Raspberry Pi: the OS image, partitions, services, the agent, the renderer, and self-update. The wire protocol is in [sync-protocol.md](sync-protocol.md).

## 1. Hardware baseline

| Item | Requirement |
| --- | --- |
| Board | Raspberry Pi 4 Model B or Raspberry Pi 5, ≥ 2 GB RAM |
| Storage | ≥ 32 GB high-endurance microSD (A2), or NVMe on Pi 5. First boot refuses a card that leaves under 8 GiB for data (§2.2) |
| Power | Official PSU. Under-voltage is reported (`throttledFlags`) and shows as an alert. |
| Output | HDMI port 0 (`HDMI-A-1`). Dual-screen is out of scope. |
| Network | Ethernet preferred. Wi-Fi supported via a boot-partition file. |
| Cooling | Passive case or fan. Pi 5 needs active cooling for 24/7 video. |

Codec reality: Pi 4 decodes H.264 in hardware and also has HEVC hardware decode. Pi 5 has no H.264 hardware decoder and decodes it on the CPU, which is fine at 1080p30; HEVC is its only hardware-decoded codec. The MVP rendition is H.264 1080p30 for both boards. The spike (§11) must confirm Pi 5 CPU headroom and Pi 4 handling of portrait 1080×1920 H.264.

## 2. Image

### 2.1 Build

- Built with **pi-gen**, using a custom stage in `player/image/`, from the current Raspberry Pi OS Lite 64-bit release. `rpi-image-gen` is the alternative to evaluate once it fits.
- Built locally with a script (pi-gen in Docker; user decision 2026-11-23, #147), because arm64 CI runners cost money for a private repository and a pi-gen build takes about 40 minutes on an x86 laptop (qemu). Whether CI builds it is decided with the M6 release pipeline. The output is one image `signora-player-<imageVersion>-arm64.img.xz` plus its SHA-256, **signed** with the release key once M6 brings signing (unsigned in M5).
- The image contains **no per-device secrets and no identity**. Anyone may flash it.
- Command: `player/image/build-image.sh <imageVersion> <bundle.tar.zst> [--api-base-url URL] [--dashboard-hint HOST] [--wifi-country CC]` (#147, #148). It runs pi-gen's `arm64` branch, pinned by commit in the script, in Docker (privileged; on an x86 host it needs qemu-user binfmt for aarch64 with the `F` flag), with `player/image/stage-signora/` after stage2 (only that stage is exported). The stage installs the packages below, the units from `player/systemd/` plus `signora-firstboot.service` (§2.2), `signora-update-guard.service` and the watchdog drop-in, the polkit rule (§3), the boot settings and splash (§2.5), journald's settings (§2.3) and `signora.toml` (§2.4), and unpacks the bundle into `/usr/lib/signora/bootstrap-release/`. The root filesystem holds no player data: `/var/lib/signora` is only the data partition's mount point. pi-gen's first user (`signora-dev`) never has a password: production deletes it. `IMAGE_FLAVOR=dev` with `--ssh-key FILE` makes a development image (§2.5). No image carries Wi-Fi credentials: they come from the boot partition at first boot (§2.4, #148).

**No console in production** (security.md PHYS-3): `getty@.service` and `serial-getty@.service` are masked, `logind.conf` sets `NAutoVTs=0` and `ReserveVT=0`, `cmdline.txt` has no `console=serial0`, and every account (root included) is locked. A keyboard or serial cable gets no login prompt. A keyboard cannot reboot the player either (#166; the #149 demo found Ctrl+Alt+Del did): `ctrl-alt-del.target` is masked, `CtrlAltDelBurstAction=none` (a `system.conf.d` drop-in), and `kernel.sysrq = 0` (a `sysctl.d` drop-in), in both images. Development images keep the tty2 getty and SSH (§2.5).

Packages added (without recommends): `mpv`, `ffmpeg` libs (pulled by mpv), `fonts-dejavu-core`, `zstd`, `jq` (the update guard, §5), `polkitd`, `ca-certificates`, `plymouth` (boot splash, §2.5) and `overlayroot` (read-only root, §2.2; both in the initramfs); time comes from the base's `systemd-timesyncd`. Removed or disabled: `getty@tty1`, pi-gen's first-boot root resize (`resize` in `cmdline.txt`, `rpi-resize.service`), the first-boot user wizard (pi-gen's export stage installs `userconf-pi`, but `DISABLE_FIRST_BOOT_USER_RENAME=1` never enables it), `cloud-init` (and `rpi-cloud-init-mods`), `rpi-connect-lite`, Bluetooth (`bluez`), `avahi-daemon`, swap (`rpi-swap`), `apt-daily*` timers. Lite has no desktop. OS updates arrive by re-imaging in the MVP (§12).

### 2.2 Partitions

| # | Label | FS | Size | Mount | Mode |
| --- | --- | --- | --- | --- | --- |
| 1 | `bootfs` | FAT32 | 512 MB | `/boot/firmware` | read-only after first boot (`ro` in fstab) |
| 2 | `rootfs` | ext4 | 6 GiB (built at about 3 GiB, grown by first boot) | `/` | read-only lower layer under overlayfs (RAM upper) |
| 3 | reserved root slot | none (type `0xda`) | 6 GiB | never mounted | empty, never written (D29) |
| 4 | `SIGNORA_DATA` | ext4 | rest of the card | `/var/lib/signora` | read-write, `noatime,commit=30` |

The root is grown once, at first boot (D29): the image builds it at about 3 GiB and first boot makes it 6 GiB (the partition and its ext4), the same size as the reserved slot, so that a future A/B OS image up to 6 GiB fits either root. After that it is read-only and OS updates arrive by re-imaging (§12). The data partition gets the rest of the card. `build-image.sh` fails the build if the built root is already over 6 GiB, so the growth cannot fail at first boot for that reason.

**Reserved root slot (D29, #191).** Partition 3 is empty space of 6 GiB, the size of the grown `rootfs`, kept so that a later A/B OS update (RAUC, Mender or our own, Phase 2, §12) can be delivered through self-update: the data partition takes the rest of the card, so a deployed card would otherwise have no room for a second root and every screen would need a site visit. Both roots are a fixed 6 GiB, about twice today's 3 GiB, so a future OS image must fit 6 GiB. Nothing uses the slot today: it has no file system, no `fstab` line and no `overlayroot` mention, and the agent's disk report (`statvfs` of `/var/lib/signora`, §6.6) and the cache (§6.5) see only partition 4. First boot makes it; the image does not ship it, so the flashed image and its download stay small. The table is MBR, as pi-gen builds it, which allows four primary partitions: `bootfs`, `rootfs`, the slot and `SIGNORA_DATA` fill it exactly, so a fifth partition is not possible without moving to GPT. MBR has no partition labels, so the slot is recognized by its position (partition 3, between `rootfs` and `SIGNORA_DATA`) and its type byte `0xda` (non-filesystem data); a future updater changes the type when it first writes a root into it. Because an earlier flash or the old layout can leave an ext4 exactly where the slot starts, first boot zeroes the first 4 MiB of the slot (synced before the table write, and again on every re-run while the slot has type `0xda`), or a second `LABEL=SIGNORA_DATA` would make `fstab` ambiguous.

**Smallest supported card: 32 GB** (about 29.7 GiB in practice; product-spec.md asks for the same). With `bootfs` 0.5 GiB and two roots of 6 GiB, the data partition is about 17 GiB. First boot refuses (before changing the table) a card that leaves under 8 GiB for data, which excludes 16 GB cards (about 2 GiB). The cache rule of §6.5 holds on 17 GiB: it keeps 15 % (about 2.6 GiB) free, leaving about 14.5 GiB for releases (about 200 MB each, two or three kept) and media; `insufficient_storage` is reported when an active plus previous deployment does not fit.

First boot (`signora-firstboot.service` running `/usr/lib/signora/firstboot.sh`, before the network, the clock and the player units; it reboots when it succeeds):
1. Write the whole new table in one `sfdisk` call (`firstboot-partitions.sh`): partition 2 grown to 6 GiB, the slot as partition 3 (6 GiB, type `0xda`) and the data partition as partition 4 (the rest of the card), all starts on 1 MiB boundaries; the dump's disk identifier is kept, so `root=PARTUUID=…-02` still matches. Before writing anything it stops if the data partition would be under 8 GiB or the root is over 6 GiB, and it zeroes the first 4 MiB of the slot. One call writes the MBR sector once, so a power cut leaves the old table or the new one, never a half-made layout; a re-run finds the new table, wipes the slot again (the table write can reach the disk without the wipe; safe while the slot has type `0xda`) and changes nothing else, and any other table (a partition 3 that is not the slot, a fifth partition) stops first boot. Then tell the kernel (`partx --update` for the grown partition 2 whenever its size differs, `partx --add` for 3 and 4) and grow the root's ext4 online (`resize2fs`, on every run: after a cut between the table write and `resize2fs` the partition is full size with a small file system, and `resize2fs` does nothing when there is nothing to grow). The overlay root is enabled only in step 5, so `/` is still the real root here. Finally `mkfs.ext4 -L SIGNORA_DATA -m 1` on partition 4.
2. Create the directory skeleton (§4), copy the bootstrap release from `/usr/lib/signora/bootstrap-release/` to `releases/<version>/`, create the `current` symlink, seed each bind-mount source in `system/` from what the image has at that path, and only then add the data partition and the bind mounts of §2.3 to `/etc/fstab`, so no boot meets a bind mount without its source.
3. Import network config from `/boot/firmware/signora/` (§2.4).
4. Set hostname `signora-<last 6 hex digits of the CPU serial>`.
5. Mount the boot partition `ro` in `fstab`, commit the machine id and (development images, the only ones with `sshd`) the SSH host keys, which would otherwise be made again in RAM at every boot. Only then enable the overlay root (`overlayroot=tmpfs:recurse=0`; `recurse=0` leaves the data partition and the bind mounts alone) and the Wi-Fi country (§2.4) in a single rewrite of `cmdline.txt`, the last change before the marker: a rename on FAT is not crash-atomic, so `cmdline.txt` is replaced once, not once per setting. Then write the marker `/var/lib/signora/.initialized` and reboot.

The unit runs while the marker is missing (`ConditionPathExists=!`). Every step checks what is already done, so a power cut anywhere is followed by a full re-run: the file system counts as made by this flash only once its `.formatted` holds the token first boot wrote to `/etc/signora/firstboot-token` on the root before formatting (otherwise it is formatted again; a reflash brings a new root and so a new token), copies go to a temporary name and are renamed, and `cmdline.txt`, `fstab`, `hostname` and `hosts` are replaced by rename. A boot that finds the overlay root already active (a cut between the `cmdline.txt` rewrite and the marker) only writes the marker, which is safe because everything else was on disk before that rewrite. The unit has no `RemainAfterExit`, because `SuccessAction=reboot` acts only when the unit stops. With the overlay root, `systemd-remount-fs.service` fails at every boot: it tries to remount `/` with the options of overlayroot's generated fstab line, which `mount` rejects. That is harmless, because the root is already mounted as intended. If first boot fails, the unit fails, nothing reboots, and the player units find no release and keep failing behind the retained splash. Its log stays in the root's persistent journal (`/var/log/journal`; once first boot succeeds, the bind mount hides it, and the overlay root shows it under `/media/root-ro/var/log/journal`).

### 2.3 Persistent paths on a read-only root

The overlay upper layer is RAM, so anything that must survive reboot is bind-mounted from the data partition through `fstab` `bind` entries:

| System path | Backing path | Why |
| --- | --- | --- |
| `/var/log/journal` | `/var/lib/signora/system/journal` | Persistent journald (capped) |
| `/var/lib/systemd/timesync` | `/var/lib/signora/system/timesync` | Clock file. Keeps the boot clock near-correct without an RTC, so TLS works before NTP syncs. |
| `/etc/NetworkManager/system-connections` | `/var/lib/signora/system/nm-connections` | Wi-Fi profiles |
| `/var/lib/NetworkManager` | `/var/lib/signora/system/nm-state` | Leases |

journald: `Storage=persistent`, `SystemMaxUse=256M`, `SyncIntervalSec=5m`, `RateLimitBurst=2000`.

### 2.4 Boot partition configuration

`/boot/firmware/signora/` is editable from any PC before first boot:

```toml
# /boot/firmware/signora/signora.toml
api_base_url = "https://device.example.com"
dashboard_hint = "app.example.com"     # shown on the pairing screen
# allow_insecure_http = false          # dev images only
```

```toml
wifi_country = "SE"                    # ISO 3166 alpha-2; needed for Wi-Fi (regulatory domain)
```

```
/boot/firmware/signora/wifi.nmconnection   optional NetworkManager keyfile; imported at first boot, then deleted
```

`build-image.sh --wifi-country CC` writes `wifi_country` into the image's `signora.toml`; without it the file has the line commented out, to uncomment and edit on the boot partition before first boot. Edit that line rather than adding a second one: TOML forbids duplicate keys, and the agent would refuse the file. First boot (§2.2) moves `wifi.nmconnection` to `/var/lib/signora/system/nm-connections/` (root, 0600) and deletes it from the boot partition, so the Wi-Fi password does not stay on the FAT partition. Wi-Fi stays off until a regulatory country is set: Raspberry Pi OS blocks WLAN through rfkill until then, and pi-gen's NetworkManager state has `WirelessEnabled=false`. With `wifi_country`, first boot sets `cfg80211.ieee80211_regdom=CC` in `cmdline.txt` (as `raspi-config` does; step 5 of §2.2), unblocks WLAN (`rfkill unblock wifi`, so systemd-rfkill's saved state on the root is unblocked), and sets `WirelessEnabled=true` in NetworkManager's state (user decision 2026-11-24, #148). Without it the profile is still imported, the journal says why Wi-Fi stays off, and a reflash is the way to add the country. The agent ignores `wifi_country`.

**Wi-Fi retry (#236).** A player is headless, its PSK is system-owned and there is no secret agent. A transient reject (the Pi 4's brcmfmac chip answers some associations with `ASSOC-REJECT status_code=16`) would make NetworkManager treat the PSK as wrong, ask for new secrets, fail with `no-secrets` and stop trying until a reboot. Two layers prevent that, both from the image (the agent is unprivileged and the release bundle cannot change units):

1. First boot (`firstboot-wifi.sh`) writes `auth-retries=0` (retry authentication forever), `autoconnect-retries=0` (never give up autoconnecting) and `autoconnect=true` into `[connection]`, `id=signora-wifi` (the name the retry brings up, whatever id the supplied keyfile had; line endings are normalised to LF, the file stays 0600) and `psk-flags=0` (system-owned, never ask an agent) into the security section, `[wifi-security]` or `[802-11-wireless-security]` (only when the keyfile has one, so an open network stays open) before the profile goes to `nm-connections/`. Values a user-supplied keyfile already sets for these keys are replaced.
2. `signora-wifi-retry.timer` (90 s after boot, then 60 s after each run) runs `wifi-retry.sh`, which does nothing without a `signora-wifi` profile (Ethernet-only players) and nothing unless the Wi-Fi device is `disconnected` (not while NetworkManager is connecting or connected, nor with the radio off). Otherwise it runs `nmcli connection up signora-wifi`; an attempt waits up to 45 s, and after three failures in a row it tries only on every fifth tick (about every 5 min); any state other than `disconnected` resets the count. NetworkManager can still block a profile on `no-secrets` despite the keys above (the block is cleared by an explicit activation), so the timer is the guarantee.

A router restart, a router that refuses the player for a few minutes, or a transient reject therefore recovers without a reboot.

### 2.5 Boot and display settings

`cmdline.txt` additions: `quiet loglevel=3 logo.nologo vt.global_cursor_default=0 consoleblank=0 video=HDMI-A-1:1920x1080@60D`. The `D` forces the connector on, so the Pi outputs even if the TV was off at boot.

Nothing may write text to the screen from power-on to the first frame. `quiet` is not enough: the kernel console still owns tty1, the console the TV shows, and early boot units write to it. In the #123 demo the boot partition's `systemd-fsck` printed two lines (twice, as the console redrew at the KMS mode switch), and cloud-init printed its stages. So `cmdline.txt` sets `console=tty3` in place of `console=tty1`: the console moves to a VT that is never shown, and the journal still has everything. The image does not ship cloud-init (Raspberry Pi Imager installs it on a stock card). The acceptance check is a watched reboot: the boot splash (below), then content, with no text. The screen still goes black two or three times while the firmware, then the kernel and then mpv set the mode; that is expected.

**Boot splash.** From power-on until the renderer's first screen, the TV shows the Signora wallpaper, not black: Plymouth with a `script` theme (`/usr/share/plymouth/themes/signora/`) that draws the wallpaper from the same master (`art/Signora-wallpaper.png`; #142 does the renderer side), scaled to the screen, and nothing else: no messages, no progress (#148). It is in the initramfs, so it shows from early boot, and `cmdline.txt` has `splash plymouth.ignore-serial-consoles`. A drop-in makes `plymouth-quit.service` run `plymouth quit --retain-splash`, and the renderer is ordered after it, so the wallpaper stays until mpv takes the screen and shows its first frame (the standby wallpaper, §7.4). The firmware's rainbow splash stays off (`disable_splash=1`). On the Pi 4 (watched, 2026-11-24): HDMI signal, a black mode switch, the wallpaper about 6–10 s, then the player; no text. It is part of the watched-reboot acceptance check above.

`config.txt`: `disable_splash=1`, `dtoverlay=vc4-kms-v3d`, `hdmi_enable_4kp60=0`, and `max_framebuffers=1` (Pi 4).

`/etc/systemd/system.conf.d/watchdog.conf`: `RuntimeWatchdogSec=15`, `RebootWatchdogSec=2min`. This enables the SoC hardware watchdog, so a kernel or system hang reboots the Pi.

SSH is disabled in production images (`openssh-server` is removed). Development images (`IMAGE_FLAVOR=dev`) enable SSH with key-only auth for `signora-dev` (passwordless sudo), set `allow_insecure_http = true`, and keep a getty on tty2. `config.txt` also gets `dtoverlay=disable-bt` (Bluetooth is removed).

## 3. Users and permissions

| User | Groups | Runs | Can |
| --- | --- | --- | --- |
| `signora` | `signora`, `video`, `systemd-journal` | `signora-agent` | Read/write `/var/lib/signora`. Read throttling with `vcgencmd` (`/dev/vcio` is `root:video`, #63). Read the whole journal for the `upload_logs` command (kernel entries and other units' need `systemd-journal`, #220; the journal holds nothing secret: the agent logs no tokens, and the image has no other service that does; a device flashed from an image before #220 lacks the group, cannot be fixed by a release because the units and `/etc/group` sit on the read-only root, and answers `upload_logs` with `journal_forbidden` until it is reflashed). Use polkit for `reboot`, and for restarting `signora-agent`, `signora-renderer`, and `signora-update-guard`. |
| `signora-renderer` | `signora`, `video`, `render`, `audio` | `signora-renderer` + mpv | Read `/var/lib/signora/{active,previous,deployments,cache,releases}`; own the DRM device |
| root | — | `signora-update-guard`, `signora-firstboot` | Image-provided scripts only |

Polkit rule `/etc/polkit-1/rules.d/50-signora.rules`:

```js
polkit.addRule(function (action, subject) {
  if (subject.user !== "signora") return;
  if (action.id === "org.freedesktop.login1.reboot" ||
      action.id === "org.freedesktop.login1.reboot-multiple-sessions") return polkit.Result.YES;
  if (action.id === "org.freedesktop.systemd1.manage-units") {
    var unit = action.lookup("unit"), verb = action.lookup("verb");
    var units = ["signora-agent.service", "signora-renderer.service", "signora-update-guard.service"];
    if (units.indexOf(unit) >= 0 && (verb === "restart" || verb === "start")) return polkit.Result.YES;
  }
});
```

Directory modes: `/var/lib/signora` is `signora:signora 0750`, with `cache/`, `deployments/` and `releases/` at `2750` (setgid, group-readable). `identity/` is `0700`, and `state/` is `0700`. `screens/` is owned by `signora-renderer`, because it is the only path the renderer writes.

## 4. Filesystem layout (data partition)

```
/var/lib/signora/
├── identity/
│   ├── device_key.pem          Ed25519 private key, 0600
│   └── device.json             {deviceId, organizationId, keyFingerprint, pairedAt}
├── state/
│   ├── agent.db (+ -wal, -shm) SQLite, WAL
│   └── agent-config.json       last check-in's `config` (intervals, fallback) and `device` (name, rotation for the idle screen)
├── cache/
│   ├── sha256/<hex>.<ext>      media, content-addressed (ext: jpg | png | mp4)
│   └── tmp/<hex>.part          in-progress downloads
├── deployments/<manifestHex>/{manifest.json,ready}
├── active   -> deployments/<manifestHex>
├── previous -> deployments/<manifestHex>
├── screens/                    rendered pairing/idle PNGs (regenerated, safe to delete)
├── releases/
│   ├── 1.0.0/  1.1.0/          extracted bundles
│   ├── current  -> 1.1.0
│   ├── previous -> 1.0.0
│   ├── state.json              {current, previous, pending, pendingSince, failed:{version:{at,reason}}} (sync-protocol.md §12)
│   ├── confirmed-1.1.0         health confirmation marker
│   └── tmp/
└── system/                     bind-mount sources (§2.3)
```

Runtime: `/run/signora/` (tmpfiles.d `d /run/signora 0770 signora signora -`) holds `agent.sock` and `mpv.sock`.

Every file the agent writes uses **write tmp → fsync → rename → fsync dir**, through `signora_common.fs.atomic_write()`. Symlinks are switched with `symlink(tmp) → rename`.

## 5. systemd units

The two player units below are kept as files in `player/systemd/`, together with `signora.tmpfiles` (creates `/run/signora`, `0770 signora:signora`, so the renderer reaches `agent.sock` through the group). Change the files and this section together. Until the image (M5), `player/dev/install-pi.sh` installs them on a development Pi.

```ini
# /etc/systemd/system/signora-agent.service
[Unit]
Description=Signora agent
Wants=network-online.target
After=network-online.target signora-firstboot.service
RequiresMountsFor=/var/lib/signora
StartLimitIntervalSec=0

[Service]
Type=notify
NotifyAccess=main
User=signora
Group=signora
ExecStart=/var/lib/signora/releases/current/bin/signora-agent
Restart=always
RestartSec=2
WatchdogSec=60
TimeoutStopSec=15
ProtectSystem=strict
ReadWritePaths=/var/lib/signora /run/signora
ProtectHome=yes
PrivateTmp=yes
NoNewPrivileges=yes
ProtectKernelTunables=yes
ProtectControlGroups=yes
RestrictAddressFamilies=AF_UNIX AF_INET AF_INET6 AF_NETLINK
LockPersonality=yes
MemoryMax=300M

[Install]
WantedBy=multi-user.target
```

```ini
# /etc/systemd/system/signora-renderer.service
[Unit]
Description=Signora renderer
After=systemd-user-sessions.service signora-firstboot.service
RequiresMountsFor=/var/lib/signora
Conflicts=getty@tty1.service
StartLimitIntervalSec=0

[Service]
Type=notify
NotifyAccess=main
User=signora-renderer
Group=signora
SupplementaryGroups=video render audio
ExecStart=/var/lib/signora/releases/current/bin/signora-renderer
Restart=always
RestartSec=1
WatchdogSec=5
TimeoutStopSec=5
TTYPath=/dev/tty1
TTYReset=yes
TTYVHangup=yes
StandardInput=tty-force
StandardOutput=journal
StandardError=journal
ProtectSystem=strict
ReadOnlyPaths=/var/lib/signora
ReadWritePaths=/var/lib/signora/screens /run/signora
NoNewPrivileges=yes
MemoryMax=600M

[Install]
WantedBy=multi-user.target
```

```ini
# /etc/systemd/system/signora-update-guard.service   (image-provided, never updated by OTA)
[Unit]
Description=Signora player update guard
After=signora-firstboot.service
RequiresMountsFor=/var/lib/signora
ConditionPathExists=/var/lib/signora/releases/state.json

[Service]
Type=oneshot
ExecStart=/usr/lib/signora/update-guard.sh
TimeoutStartSec=240

[Install]
WantedBy=multi-user.target
```

`update-guard.sh` (POSIX sh plus `jq`, a package of the image; the timeout is `SIGNORA_GUARD_TIMEOUT`, 180 s, only tests change it) is a no-op unless `state.json.pending` is set; a missing or unreadable `state.json` counts as no trial. When it is set, the guard waits up to 180 s for `confirmed-<pending>` (not at all when the `current` link does not name the pending release: the agent never switched it, so nothing is on trial). On success it clears `pending`. On timeout it switches `current` back to the `previous` that `state.json` names (a no-op when the link already names it, and never to a directory that does not exist), records `failed` (`health_timeout`, the 16 newest kept), clears `pending`, and restarts both services (`--no-block`). With no usable `previous` it leaves the links alone, still records the failure and clears `pending`, and exits 1. A rollback target must be a `MAJOR.MINOR.PATCH` name with an executable `bin/signora-agent`. It restarts the services only when it moved `current`. When `/run/systemd/timesync/synchronized` is absent (the clock is not set yet) it flags the failure `clockSynced: false` and the agent restamps it (sync-protocol.md §12). Every write is tmp + `sync` + rename + `sync` of the directory, in the order link, `state.json`, restart, so a cut at any point and a second run (the boot) end on a working release with `pending` cleared. `TimeoutStartSec=240` covers the 180 s wait plus the rollback; the unit is `Type=oneshot` without `RemainAfterExit`, so the agent can start it again, and it is not ordered against the agent or renderer (both start at boot in parallel, and the trial is timed from the guard's start). The guard unit has no watchdog. Tests: `player/tests/test_update_guard.py` (a stub `systemctl`/`sleep`, and a cut before every command of the script).

Also shipped: `signora-firstboot.service` (oneshot, `ConditionPathExists=!/var/lib/signora/.initialized`).

## 6. Agent (`signora_agent`)

### 6.1 Structure

Single process, `asyncio`, Python 3.13.

```
signora_agent/
├── main.py           startup, top-level state machine (§6.2), wipe, sd_notify (READY/WATCHDOG)
├── config.py         signora.toml + server config, persisted
├── identity.py       key generation/loading, fingerprint, signing
├── api.py            httpx.AsyncClient wrapper: User-Agent, timeouts, problem-details error mapping
├── timing.py         clock, jitter and backoff (protocol §2)
├── pairing.py        pairing loop (§3.2 of protocol), token exchange and refresh (§3.3)
├── checkin.py        check-in loop, health and inventory collection
├── sync.py           sync state machine, planning, activation
├── download.py       resumable, hashed downloads
├── cache.py          cache index, eviction, verification
├── ipc.py            Unix-socket server for the renderer
├── playback.py       event buffer + uploader
├── commands.py       reboot, upload_logs
├── updater.py        release lookup, download, verify, install, confirmation (sync-protocol.md §12)
├── releases.py       releases/state.json, links, signature check, safe extraction
├── system.py         metrics (/proc, psutil, vcgencmd), timedatectl, DRM connector, EDID
└── db.py             SQLite schema + migrations (PRAGMA user_version)
```

Dependencies (locked with `uv`): `httpx`, `cryptography`, `pydantic`, `psutil`. The updater unpacks with the image's `zstd` binary (fixed arguments) into `tarfile`; Python 3.13 has no zstd module. The stdlib covers `sqlite3`, `asyncio` and `tomllib`. sd_notify is a 10-line datagram-socket helper (`signora_common.systemd`, shared with the renderer), not a dependency. M1 has `main`, `config`, `identity`, `api`, `timing`, `pairing`, `checkin`, `ipc` and `system`; M4 adds `sync`, `download`, `cache` and `db` (#119: manifest to fully cached) and `deployments` and `activation` (#120: staging, the `active`/`previous` links, the boot check, gc and the activation wait; they plug into `SyncEngine`'s `stage` and `on_cached`); the others arrive with their milestones. The manifest model is shared with the renderer as `signora_common.manifest` (`parse_manifest`, the only way in; its docstring lists what a consumer may rely on).

The agent takes `--config` (default `/boot/firmware/signora/signora.toml`), `--data-dir` and `--run-dir`. In `Authenticating` it first shows the idle screen with the name from `agent-config.json`, if it has one, so a paired device that starts offline still shows its name. Every check-in is clamped to the API's limits before sending (strings to 200 characters without control or format characters, list and inventory sizes; api-spec.md §8.2), because a check-in over a limit is rejected whole.

### 6.2 Top-level state machine

```mermaid
stateDiagram-v2
  [*] --> Boot
  Boot --> NeedKey: no identity/device_key.pem
  Boot --> Authenticating: key present
  NeedKey --> Pairing: generate key
  Pairing --> Pairing: code expired (new code, same key)
  Pairing --> Authenticating: token 200
  Authenticating --> Running: token 200
  Authenticating --> Pairing: 409 pairing_pending / 410 / 401 unknown_key
  Authenticating --> Wipe: 403 device_revoked
  Running --> Wipe: 403 device_revoked
  Running --> Pairing: token refresh gets 409 / 410 / 401 unknown_key
  Wipe --> NeedKey
```

Network failures never change the top-level state. In `Authenticating`, the agent works offline: it keeps the renderer playing `active` and retries with backoff.

Entering `Pairing` forgets the last server config and device name (`state/agent-config.json`), so the idle screen never shows a previous claim's name (security.md PAIR-3). Once the token arrives, the spent code leaves the screen: black until the first check-in names the device. Pairing deadlines (code expiry, next retry) are kept on the monotonic clock; every screen refresh (at least every 5 s) turns them into wall-clock `expiresAt`/`retryAt` again, so an NTP correction while a code is shown does not end its countdown early. A refresh resends the screen only when that time moved by over 2 s. The 5 s poll and `Retry-After` delays are jittered ±10 % like every other interval.

### 6.3 Tasks in `Running`

| Task | Trigger | Notes |
| --- | --- | --- |
| check-in | interval (30 s ±10 %) | Builds the payload from `system.py` and the latest renderer status |
| sync | check-in result | One instance at a time. Can be cancelled by a newer desired hash. |
| playback uploader | 5 min, and on reconnect | Batches of 1000 |
| inventory | 15 min and after boot | Stashed, sent with the next check-in |
| commands | check-in result | Persisted before execution |
| updater | check-in result | Never runs while a sync is `Activating` |
| ipc server | always | Accepts one renderer connection, replaces it on reconnect |
| watchdog | 20 s | Sends `WATCHDOG=1` only if the event loop is responsive and no task has been wedged for over 120 s: every HTTP request and every blocking call run in a thread (sysfs, statvfs, subprocesses, the wipe) is tracked while it runs, and one running for over 120 s withholds the ping (`signora_agent.watchdog`) |

### 6.4 SQLite schema (`state/agent.db`)

```sql
PRAGMA journal_mode = WAL;      -- set once
PRAGMA synchronous = NORMAL;    -- per connection
PRAGMA user_version = 1;

CREATE TABLE kv (key TEXT PRIMARY KEY, value TEXT NOT NULL, updated_at TEXT NOT NULL);
-- keys: last_sync_report, last_checkin_at, dropped_playback_events, schema_compat,
--       pending_reboot_command = {"id": <command id>, "bootId": <boot it was asked in>,
--                                 "at": <wall clock>, "mono": <monotonic seconds, that boot>}

CREATE TABLE cache_entry (
  checksum     TEXT PRIMARY KEY,        -- hex
  ext          TEXT NOT NULL,
  size_bytes   INTEGER NOT NULL,
  added_at     TEXT NOT NULL,
  last_used_at TEXT NOT NULL,           -- bumped when a manifest using it is activated
  repair       INTEGER NOT NULL DEFAULT 0  -- 1: failed re-verification, a download will replace it (sync-protocol.md §13.1)
);

CREATE TABLE manifest_attempt (
  manifest_hash   TEXT PRIMARY KEY,
  deployment_id   TEXT NOT NULL,
  attempts        INTEGER NOT NULL,
  last_error_code TEXT,
  next_attempt_at TEXT NOT NULL
);

CREATE TABLE playback_event (
  id         TEXT PRIMARY KEY,          -- UUIDv7 from the renderer
  payload    TEXT NOT NULL,             -- JSON as sent to the server
  created_at TEXT NOT NULL
);

CREATE TABLE executed_command (id TEXT PRIMARY KEY, executed_at TEXT NOT NULL);

CREATE TABLE command_result (   -- results not yet taken by a check-in that returned 200 (sync-protocol.md §10)
  command_id TEXT PRIMARY KEY,
  status     TEXT NOT NULL,     -- succeeded | failed
  result     TEXT NOT NULL,     -- JSON: {} | {"logId"} | {"error"}
  created_at TEXT NOT NULL
);
```

Only the tables a milestone needs exist, each added by its own migration step (`db.MIGRATIONS`, `PRAGMA user_version`): `kv`, `cache_entry`, `manifest_attempt` and `playback_event` so far; `executed_command` and `command_result` are created by `CREATE TABLE IF NOT EXISTS` on every open (`db.ADDITIVE`) and leave `user_version` at 3, because an agent that sees a newer version than its own refuses to start, which would brick every shipped agent after a rollback (#220).

**Rolling back across schema versions.** Migrations are additive by default (new tables and columns that an older agent never reads or writes), and an agent opens a database with a newer `user_version` instead of refusing it, unless the `kv` row `schema_compat` (the oldest schema version that can still use the database; `db.COMPAT_FLOOR` is what this code writes, it only rises) is above its own version. A migration that breaks older readers (drops or renames something they use, changes the meaning of a column) must raise `COMPAT_FLOOR` to its own step number; rolling back past it is then refused, and that is the price of the change, so it belongs in the issue and the release notes. A file that is not a database (SQLITE_NOTADB or SQLITE_CORRUPT) is deleted and recreated, because nearly everything in it can be rebuilt (only proof-of-play events not uploaded yet are lost); any other error (busy, full, I/O) fails startup and systemd restarts the agent. SQLite holds no media metadata beyond the cache index. The filesystem is the source of truth for what is cached. At startup the agent reconciles `cache_entry` with `cache/sha256/`: it drops rows without files (or with a file of the wrong size), indexes files named `<64 hex>.<ext>` that have no row (they were verified before the rename, so a lost index never costs the cache), deletes other files, and deletes `tmp/` parts older than 7 days.

### 6.5 Cache eviction

```
protected = assets(active) ∪ assets(previous) ∪ assets(staging) ∪ {fallback}
target_free = 15 % of partition
while free < target_free + needed:
    victim = oldest last_used_at in cache_entry where checksum ∉ protected
    if none: break → insufficient_storage (if still short of needed)
    unlink file, delete row
```

Eviction runs only inside the manifest sync's planning (the best-effort `config.fallback` fetch never evicts: it is skipped when it does not fit). Nothing deletes media in the background.

- `protected` is read from the `active` and `previous` links and a staging deployment's directory on disk (never from memory), plus the manifest being synced (its files are protected from the start of planning, before any directory exists) and the cached `config.fallback`. A file a protected manifest names stays even when it is flagged for repair (sync-protocol.md §13.1); an unprotected flagged file may go.
- If a linked manifest cannot be read, the protected set is unknown and nothing is evicted (the sync then fails with `insufficient_storage` if short).
- Each victim's file is unlinked first, the directory is fsynced, and only then are the rows deleted. A crash in between leaves a row without a file, which `reconcile` drops; the reverse order would leave a file without a row, which `reconcile` would index again with a fresh age. Each eviction is logged (checksum prefix, size). A database error while deleting rows stops the eviction and is logged; `reconcile` drops the leftover rows.
- Still short after everything unprotected is gone → `insufficient_storage`, message "needs N bytes, M available" (M after eviction; bytes of a partial download already in `cache/tmp` do not count as needed); playback continues.

### 6.6 Health collection

| Field | Source |
| --- | --- |
| cpuPercent, memoryPercent | `psutil` (cpu over the last interval) |
| cpuTempC | `/sys/class/thermal/thermal_zone0/temp` |
| throttledFlags | `vcgencmd get_throttled` (bitmask: under-voltage, throttled, ...) |
| disk | `os.statvfs("/var/lib/signora")` |
| clockSynced | `timedatectl show -p NTPSynchronized --value` |
| display | `/sys/class/drm/card*-HDMI-A-1/{status,modes}` + renderer-reported current mode |
| edid | parse `/sys/class/drm/card*-HDMI-A-1/edid` (manufacturer, product, serial, preferred mode) |
| bootId | `/proc/sys/kernel/random/boot_id` |

## 7. Renderer (`signora_renderer`)

### 7.1 Structure

A Python controller (asyncio) that supervises **one long-lived mpv process** and drives it over mpv's JSON IPC (`/run/signora/mpv.sock`). The controller never touches the network.

```
signora_renderer/
├── main.py         supervisor, sd_notify, startup content selection
├── mpv.py          spawn mpv, JSON IPC client (commands, property observe, events)
├── playlist.py     deployment on disk (boot check) and manifest → `loadfile` calls with per-file options
├── playback.py     follows mpv's events: activation, play events, skipping, fallback, the unacked queue
├── screens.py      Pillow-rendered pairing / idle / message screens
├── agent_link.py   Unix-socket client to the agent, outbound event queue (≤ 10,000, in memory)
├── health.py       stall detection, watchdog decisions
└── profiles/       mpv profile per board (§7.2), shipped as package data
```

Dependencies: `pydantic` (shared manifest model from `signora_common`), `Pillow`, and `segno` (pure-Python QR encoder) for the pairing screen.

Command line: `signora-renderer [--windowed] [--data-dir /var/lib/signora] [--run-dir /run/signora]`. `--data-dir` holds `screens/` (and, from M4, the deployments it reads); `--run-dir` holds `agent.sock` and `mpv.sock`. `--windowed` is for development on a workstation: mpv opens a desktop window instead of driving `HDMI-A-1` (infrastructure.md §11). Unix socket paths are limited to 107 bytes, so keep a dev `--run-dir` short.

### 7.2 mpv invocation

```
mpv --idle=yes --no-terminal --really-quiet --input-ipc-server=/run/signora/mpv.sock
    <profiles/<board>.conf> --drm-connector=HDMI-A-1 [--drm-mode=<WxH@R>]
    --fullscreen --osd-level=0 --osc=no --no-input-default-bindings --input-vo-keyboard=no
    --cursor-autohide=always --keep-open=no --loop-playlist=inf --prefetch-playlist=yes
    --image-display-duration=inf --background=color
    --audio-device=auto --volume=100
    --config=no --load-scripts=no --ytdl=no
    --load-console=no --load-stats-overlay=no --load-select=no --load-auto-profiles=no
    --load-positioning=no --load-commands=no --load-context-menu=no --load-osd-console=no
```

`--load-scripts=no` skips only the user's script directories; the `--load-*=no` options switch off mpv's built-in scripts (a `lua/console` process showed up in the journal, #176), so no unused script runs on the player. mpv refuses to start on an option it does not know, so the renderer checks them against `mpv --list-options` once at startup and leaves out any this mpv version lacks.

The video output and decoder options live in a per-board profile file, `signora_renderer/profiles/<board>.conf` (one option per line, `#` comment lines), shipped in the release as package data, so they can change without code changes. The board comes from `/proc/device-tree/model` (`Raspberry Pi 4…` → `pi4`, `Raspberry Pi 5…` → `pi5`); a board without a profile is a startup error. `--windowed` leaves out the profile, `--drm-connector` and `--fullscreen`, so mpv picks the desktop's video output. The Pi 4 profile comes from the hardware spike (#13, mpv 0.40.0 on Raspberry Pi OS trixie): zero-copy H.264 decode, with the decoded frame scanned out on the **primary** plane and mpv's drawing surface on the overlay plane above it:

```
--vo=gpu --gpu-context=drm --hwdec=v4l2m2m --gpu-hwdec-interop=drmprime-overlay
--drm-draw-plane=overlay --drm-drmprime-video-plane=primary
```

Every other combination failed on the Pi 4. Frames copied back to the GPU (`v4l2m2m-copy`, the earlier default) drop 4–14 frames per second. `gpu-next` with zero-copy leaks one file descriptor per frame and stops drawing after about 1,000 frames. The default overlay plane assignment is rejected by the vc4 driver on every commit (EINVAL), so the screen stays black. `--vo=drm` and software decoding cost 40–75 % CPU and still drop frames. The Pi 5 profile follows from #29.

The device never rotates media (D26). In the zero-copy path the GPU never touches the video, and neither the display planes (0°/180° only) nor the ISP can turn it 90°, so rotated screens get pre-rotated renditions from the server.

mpv 0.40 notes: `--background` defaults to `tiles`, a checkerboard behind transparent images, so `--background=color` is required for `background-color` to show. `loadfile <url> <flags> <index> <options>` takes the index before the options (mpv ≥ 0.38).

### 7.3 Manifest → mpv

Each item becomes one `loadfile <path> <flag> -1 <per-file-options>` call (`playlist.py`). The first call of a playlist that starts at once uses `replace`, every other call and a queued playlist `append-play`.

| Manifest `fit` | Per-file options |
| --- | --- |
| `contain` | `keepaspect=yes,panscan=0` |
| `cover` | `keepaspect=yes,panscan=1.0` |
| `stretch` | `keepaspect=no` |
| `native` | `keepaspect=yes,video-unscaled=downscale-big` |

Always added: `background-color=<item.background>`, and for images `image-display-duration=<durationSeconds>`. Videos keep the global `inf`, which mpv ignores for video, so they play to end. The files are already rotated for the screen (D26); the renderer applies no rotation. Resolution comes from `--drm-mode` (restart mpv on change).

mpv accepts any per-file option string in `loadfile` and reports a bad option only when the file starts (it logs the error and plays the file without it). The controller builds the options from this table only, so a typo is a code bug caught by tests, not something to handle at runtime. The option string is comma-separated, so a manifest value that carried a `,` could add options of its own: the controller uses only values that passed manifest validation (sync-protocol.md §6.2), re-checks the colour and duration formats before formatting them, and takes the file path from the checksum (security.md MEDIA-5).

**Activation (D12):** on `activate`, the controller reads `active` (not `previous`: the agent rolls back by sending `activate` for the previous hash), checks that it is the requested hash and that it passes the boot check of sync-protocol.md §8.2 (`ready`, the manifest bytes hash to the directory name, the manifest parses, each referenced file is cached with its size), else it answers `activation_failed` with a short reason code (`active_unreadable`, `active_invalid`, `active_mismatch`, `directory_invalid`, `not_ready`, `manifest_unreadable`, `manifest_too_large`, `manifest_hash_mismatch`, `manifest_invalid: …`, `file_missing`, `item_options_invalid`, `all_items_failed`, `mpv_unavailable`, `mpv_error`). It then runs `playlist-clear` (which keeps the current entry playing) and appends the new entries. When the current entry ends, mpv continues into the new list, and the controller removes the finished old entry from mpv's playlist so the loop never plays it again. `activated` goes out when the first entry of the new manifest is **on screen** (see *On screen* below), not at `file-loaded` and not when it merely started: mpv sends `file-loaded` for a corrupt file and its `end-file` error right behind it, so an item that fails does not activate. A second `activate` before that replaces the queued list. An `activate` for the hash already on screen is answered with `activated` at once. If the current entry is a screen, the fallback image or nothing, the controller uses `loadfile … replace` immediately. If every item of the new list fails, `activation_failed` (`all_items_failed`) goes out and the previous deployment starts again from item 0 without waiting for the agent.

**On screen:** an item counts as on screen (`status playing`, `activated`, and for the failure streak and `suspect_file` it "played fine") once `file-loaded` was not followed by an `end-file` error and either an image has been shown for `IMAGE_SETTLE` (0.5 s) or a video's `time-pos` reached 0.3 s (polled every 0.25 s); an item that ends at `eof` first counts as on screen too. The controller wakes for these checks by itself, not only at the 1 s health tick. An item that is not on screen `ITEM_LOAD_TIMEOUT` (10 s) after `start-file` has failed: `item_error` `decode_failed` with detail `load timeout`, counted like any failure, and the controller sends `playlist-next` so mpv moves on.

**Still images are redrawn (#177):** on KMS/DRM a still image loaded with prefetch off can stay behind the previous frame until mpv draws again (§7.4). Image items, loaded with prefetch on, were not affected in the Pi test. The renderer still redraws every still image once, screens, fallback and image items alike: one cheap `seek`, harmless where it is not needed. After the `playback-restart` that follows an image's `file-loaded`, the controller sends `seek 0 absolute` once for that entry (images by the item `type` in the manifest; the fallback image is always one; a video gets none). The `playback-restart` the `seek` causes is ignored. In mpv the `seek` restarts the per-file `image-display-duration` countdown, so an image's time on screen counts from the redraw and runs over by the redraw delay (normally milliseconds). The `seek` acts on whatever mpv plays when it arrives, so the controller first reads `path` and skips the `seek` when mpv has already moved on to another entry (a late event). The first failed `seek` of a process is logged at warning, later ones at debug; none is fatal. The desktop window of the tests draws on its own, so only the Pi shows the problem.

**Item tracking:** the controller keeps `playlist_entry_id → item` from the `loadfile` replies. It handles `start-file`, `file-loaded`, `playback-restart` and `end-file` (with `reason` and `file_error`) after the command that registered the entry returned. `start-file` emits `play_started` with a new UUIDv7 (the player is pinned to Python 3.13, which has none: `playback.uuid7`) and the `clockSynced` of that moment (the renderer probes `timedatectl` every 60 s; false until the first probe). `end-file` emits `play_ended`: `eof` is `completed`, `error` is `failed`, anything else (`stop`, `quit`, `redirect`) is `interrupted`. `ended_at` is `started_at` plus the monotonic duration, so a clock step cannot make an event end before it starts. An item cut by a switch to a screen, an mpv restart or shutdown is `interrupted`.

**Errors:** `end-file reason=error` → `item_error` + `play_ended failed` (`errorCode` is the same code). `loading failed` is `open_failed`, any other `file_error` `decode_failed`. mpv advances on its own. If `items` consecutive entries fail (the whole list; an item that is on screen resets the count, one that merely loaded does not), the controller loads the fallback image (`loop-file=inf`, fit `contain` on black), sends `status fallback` (with the manifest hash) and starts the playlist again from item 0 every 5 min. Without a cached fallback image the fallback screen is the standby screen (`standby.png`) and `status` is `fallback` without a manifest hash. A failure on an entry whose checksum was on screen earlier in this deployment (not one that merely loaded) gets `suspect_file`. The agent re-verifies the checksum of every item error (`open_failed`, `decode_failed` and `suspect_file`; sync-protocol.md §13.1), because a cached file can also be damaged before it was ever on screen. mpv stops looping and goes idle once every entry of its playlist failed; the streak normally reaches the list length first, and as a safety net the controller treats `idle-active` seen on two consecutive health ticks while items are expected as "every item failed" too. For a pending activation that means `activation_failed` (`all_items_failed`) and the previous deployment starts again; for the current deployment the fallback. The renderer sends the error again on every pass while the file is bad or missing, and learns nothing when the file is repaired: the file keeps its path, and the next pass plays it.

**Screens and content:** `show_idle` is sent at every check-in, also while content plays, so it only sets the screen shown when nothing plays. `show_pairing`, `show_pairing_unavailable` and `show_black` mean the device has no content any more (pairing again, wiped): the item on screen is reported `interrupted`, playback stops and the screen shows; the next successful `activate` plays again (until then not even an mpv restart plays `active` from disk).

### 7.4 Screens

Pillow renders PNGs at 1920×1080, the mode the image forces (§2.5; mpv scales them to any other mode), laid out in logical orientation (portrait when rotation is 90 or 270) and then turned **clockwise** by the rotation (D26), into `screens/` (`pairing.png`, `idle.png`, `standby.png`, written with `atomic_write`). Clockwise is the convention for `device.rotation` everywhere, as in mpv's `video-rotate` and ffmpeg's `transpose=clock`: at 90 the logical top edge is drawn along the panel's right edge, for a screen mounted turned 90° counter-clockwise. The idle screen takes `show_idle.rotation`. The pairing screen is always landscape, because a device has no rotation before it is claimed. Screens play as images (`loadfile <png> replace -1 prefetch-playlist=no`) with `image-display-duration=inf`. The per-file `prefetch-playlist=no` keeps mpv from opening the single entry's path again for the next pass (the global `--prefetch-playlist=yes` with `--loop-playlist=inf`); a PNG is rewritten with `atomic_write` (a new inode), so that second opening would be of the old file. Content keeps the global prefetch (gapless video). **Redraw (#177):** on the Pi's KMS/DRM output (mpv 0.40) a still image is not presented until mpv draws again. mpv decodes the frame and sends `playback-restart`, but the display keeps the previous frame. A still image loaded with prefetch off can stay behind the previous frame until mpv draws again; this was seen for every screen on the Pi 4. Content entries, loaded with prefetch on, were not affected in the Pi test (a deployment of three image items and one of a single image both showed on time). Without help, a new pairing code, countdown, name or rotation, or standby → idle, reaches the TV only with the next change, while `path`, `vo-configured` and the watchdog all look right. The controller therefore sends `seek 0 absolute` once per screen load, after that entry's `playback-restart`. It takes the entry from the `loadfile` reply and matches it at `start-file`, so the events of the file it replaced do not count. The `seek` brings its own `playback-restart`, which sends nothing more. As for items, the `seek` is skipped when mpv's `path` is no longer the screen, and a failed one is logged and ignored. The seek restarts the screen's (infinite) display timer, which changes nothing. Videos keep drawing frames and need no redraw. Each PNG is re-rendered only when its content changes (for the pairing screen: a new message, or the countdown's minute), and reloaded when it was re-rendered or another screen was shown. Text uses DejaVu Sans and DejaVu Sans Mono Bold (`fonts-dejavu-core`); without them (a workstation) Pillow's built-in font stands in.

**Branding** (#142). The renderer package ships two images, copied from the masters in `art/` (repository root): the Signora wallpaper (1920×1080) and the Signora logo (512×512, transparent), as `signora_renderer/assets/wallpaper.png` and `logo.png` (lossless re-saves, about 1.2 MB and 0.2 MB, shipped as package data). Every screen uses the wallpaper's dark navy as its background colour, and the pairing, idle and pairing-unavailable screens show the logo with the "Signora" wordmark in their header instead of the text-only wordmark. The QR code stays black on white with its quiet zone, and no logo goes inside it. The wallpaper itself is never drawn behind text: its own wordmark fills the middle of the screen.

| Screen | Content |
| --- | --- |
| Pairing | Signora logo and wordmark; the code in ~20 % screen-height monospace; a QR code of `claimUrl` (D24), at least 35 % of the short screen edge, error correction level M, quiet zone 4 modules, black on white, so it scans from about 2 m; "Scan with your phone, or go to *app.example.com* → Devices → Add device and enter this code"; expiry countdown ("Code expires in 14 minutes", rounded up, clamped to the 15-minute code lifetime and updated each minute; at 0 "Code expired. Getting a new one…" until the agent sends the next code); network line ("Ethernet 10.0.0.12" / "Wi-Fi *ssid*" / "No network: connect a cable"), hostname, player version |
| Idle | Device name, the name it was claimed as (security.md PAIR-3), wrapped and shrunk to fit; "Waiting for content"; small footer: network line, hostname and player version |
| Pairing unavailable | No code to show (`show_pairing_unavailable`): "Pairing temporarily unavailable" and "Retrying in N minutes" (rounded up, capped at 60, updated each minute; at 0 "Retrying…"); footer: network line, hostname, player version. Landscape, written to `pairing.png`, `status.state` `pairing` |
| Standby | The Signora wallpaper, full screen. In portrait (rotation 90 or 270) the logo centred on the navy background, since the landscape wallpaper does not fit. It takes the rotation of the last `show_idle` (landscape before any `show_idle` since the last pairing screen). A full-screen PNG, so mpv's video output stays up and never uncovers the console. Shown for `show_black` (the IPC message and the `black` status keep their names): a wipe, between pairing and the first check-in, a first deployment that failed, the first start with nothing valid |
| Fallback | The organization fallback image (from cache), else the standby screen |

The footer (network line, hostname, player version) is one line when it fits. When it does not (a long Wi-Fi name or hostname, more likely at the 1080 px portrait width, #179), it is two: the network line, then hostname and version. Only the network line and the hostname are cut short with an ellipsis, never the version.

The screens never show a terminal, a stack trace or a dialog.

### 7.5 Startup and watchdog

1. Start mpv and connect IPC (retry for 3 s).
2. If `active` is valid (§8.2 of protocol), play it. Else if `previous` is valid, play it. Else show the standby screen until the agent says otherwise. After an mpv restart the deployment on screen starts again at item 0.
3. Connect to the agent socket in the background. Agent absence never blocks playback.
4. Health loop every 1 s: an IPC round-trip (`get_property` of `path`, `vo-configured` and the display mode). It sends `WATCHDOG=1` only if IPC answered within 1 s **and** either an image is on screen (for a screen: `path` is the PNG the controller loaded and `vo-configured` is true) or video playback time (`time-pos`) advanced within the last 10 s. While content plays, `path` must be the file of the item on screen (or the fallback image). While an item is loading (`start-file` seen or an item expected, not yet on screen), mpv answering IPC within 1 s is enough, for at most `ITEM_LOAD_TIMEOUT` (10 s): a corrupt video can take mpv about 5 s to give up, longer than `WatchdogSec=5`. After that the item has failed, and a mpv that still shows nothing stops the pings, so a hung mpv is still killed. The `status` display comes from mpv's `display-width`, `display-height` and `display-fps`; until the video output reports them, `connected` is false. `status.state` names the screen mpv was last told to load, not the one requested. If the requested screen cannot be rendered or loaded (a full disk, an IPC error), the old one stays up and the controller retries every tick; after 5 s it also withholds `WATCHDOG=1`, so systemd restarts the renderer. If mpv exits, the controller respawns it immediately (in under 1 s) and resumes at item 0; while mpv fails to start it retries with a backoff of 0.1 s doubling to 2 s, without watchdog pings. An mpv that cannot be started at all when the renderer starts (missing binary, unknown board) is one logged error and exit status 1. The agent link catches every error per message (dropped) and per connection (reconnect); if it ever ended anyway, the renderer would exit and be restarted. If the controller itself wedges, systemd kills it after 5 s and restarts it 1 s later, well inside the 10 s recovery target.

## 8. Agent ↔ renderer IPC

Newline-delimited JSON over `/run/signora/agent.sock` (agent listens, mode 0660, group `signora`). Messages carry `type` and are at most 64 KiB per line, newline included. The models and the framing live in `signora_common.ipc`.

| Direction | `type` | Fields |
| --- | --- | --- |
| R → A | `hello` | `rendererVersion`, `mpvVersion`, `pid` |
| R → A | `status` | `state` (`pairing`/`idle`/`playing`/`fallback`/`black`), `manifestHash`, `itemId`, `display {width,height,refreshHz,connected}` (sent on change and every 10 s) |
| R → A | `activated` | `manifestHash` |
| R → A | `activation_failed` | `manifestHash`, `reason` |
| R → A | `play_started` | `eventId`, `itemId`, `startedAt` (sent again after `hello` and `status` on every connection while an item is on screen) |
| R → A | `play_ended` | full proof-of-play event (sync-protocol.md §11); sent again at every connection and, while unacknowledged, every 60 s (at most 100 per second) |
| R → A | `item_error` | `itemId`, `checksum`, `code` (`open_failed`/`decode_failed`/`suspect_file`), `detail` |
| A → R | `activate` | `manifestHash` (renderer reads `active`) |
| A → R | `show_pairing` | `displayCode`, `claimUrl`, `expiresAt`, `network`, `dashboardHint` |
| A → R | `show_pairing_unavailable` | `retryAt`, `network` |
| A → R | `show_idle` | `deviceName`, `rotation`, `network` |
| A → R | `show_black` | — |
| A → R | `ack` | `eventIds` (proof-of-play events the agent committed to SQLite, at most 1000 per message; renderer drops them from its queue) |

Field rules:
- Names are camelCase. Checksums and manifest hashes use the API form `sha256:<64 lowercase hex>`. IDs are canonical lowercase UUIDs (`8-4-4-4-12`). Times are ISO 8601 in UTC: `Z` (or `+00:00` on input), any other offset is rejected, and the encoder always writes `Z`.
- `status`: `playing` requires `manifestHash` and `itemId`. `fallback` has no `itemId`, and has a `manifestHash` only when the fallback image comes from that manifest. `pairing`, `idle` and `black` have neither. `display.width`, `height` and `refreshHz` are set exactly when `connected` is true and are `null` otherwise.
- `play_ended` carries the event's fields flat, named exactly as in api-spec.md §8.6 (so its ID field is `id`, the `eventId` of the matching `play_started`). The agent uploads it unchanged.
- `item_error.detail` and `play_ended.errorCode` may be `null`. `show_idle.rotation` is 0, 90, 180 or 270.
- `show_pairing.expiresAt` is on the **device's clock**. A Pi 4 has no RTC and may not be synced on first boot, so the agent translates the server's `expiresAt` with the `Date` header of the same `/pairing` response: `expiresAt = local_now + (server expiresAt − Date)`. The renderer compares it with its own clock and clamps the countdown to the 15-minute code lifetime.
- `show_pairing_unavailable` replaces the pairing screen when the agent has no valid code: `/pairing` answered `429` or failed, and the last code (if any) has expired (sync-protocol.md §3.2). `retryAt` is when the agent tries again, on the device's clock.
- `show_idle.rotation` comes from the check-in's `device.rotation` and lays out only the idle screen.
- `network` (on `show_pairing`, `show_pairing_unavailable` and `show_idle`) is `{kind, address, ssid}`: `kind` is `ethernet`, `wifi` or `none`, `address` the interface's IPv4 address (dotted decimal) or `null`, `ssid` the Wi-Fi network or `null`. The renderer turns it into the network line of §7.4. `displayCode` is `XXXX-XXXX` in the code alphabet (sync-protocol.md §3.2), `claimUrl` an `http` or `https` URL with a host and without user info (transport security is enforced on the agent's server connection, not here), and `dashboardHint` the dashboard hostname (`app.example.com`).
- Text is one line without control characters and bounded: versions 100, `deviceName` 1–100 (as `device.name`), `ssid` 32, `errorCode` 64, `reason` and `detail` 500 characters.
- `ack` names at most 1,000 event IDs, so it fits one line. The agent acknowledges a larger backlog in batches.
- Agent and renderer ship in one release, so the decoders are strict: each side rejects unknown `type`s, unknown or repeated keys, snake_case keys, values that would need coercion (`"12"` or `true` for a number, `90.0` for `rotation`, a number for a time) and out-of-range values, and drops the message. A line holds exactly one message: a `\r` or a second `\n` makes it invalid.

If the agent stops reading, the renderer drops the connection once 1 MiB is waiting to be sent, and connects again. The renderer keeps unacknowledged `play_ended` events in memory, up to 10,000 (the oldest is dropped past that), and resends them on reconnect in batches of 100, waiting for each batch to leave the socket, so a full queue (about 7 MB) never trips the 1 MiB limit. `play_started` and `item_error` are not queued. The agent deduplicates by the event `id`. An `activate` for a hash that `active` no longer names (the agent switched again) is answered with `activation_failed` (`active_mismatch`); the agent ignores an answer for a hash it is not waiting for.

## 9. Release bundle

```
signora-player-<version>-linux-aarch64.tar.zst
├── VERSION
├── COMMIT                       full SHA of the source commit (sign-release.sh checks it against the tag)
├── bin/signora-agent            #!/bin/sh exec "$(dirname "$0")/../python/bin/python3" -B -I -m signora_agent "$@"
├── bin/signora-renderer
├── python/                      python-build-standalone CPython 3.13 (aarch64, install_only)
└── site-packages/               locked deps + signora_agent, signora_renderer, signora_common
                                 (mpv profiles in signora_renderer/profiles/{pi4,pi5}.conf)
```

- Build: one script, `player/release/build-bundle.sh <version>` (#146), on any workstation (x86 or arm64). Releases are built and signed on the owner's machine, not in CI (D28). It needs GNU tar (`--sort=name`), GNU sed, sha256sum, zstd, curl, git and uv, and refuses a dirty `player/` tree. The result is packed with `tar` + `zstd` and hashed.
- Signing (D28): offline, on the release machine, never in CI or on the server. `player/release/sign-release.sh <bundle>` checks that the bundle was built from a clean checkout of a commit tagged `player-v<version>`, signs `"signora-release-v1\n{version}\n{sha256}"` with the Ed25519 **primary** release key and emits `release.json` (api-spec.md §4.7). The primary private key is a passphrase-encrypted file outside the repository, with an encrypted backup off the machine. A second, **recovery** key pair is made at the same time; its private key is kept offline only (never on the release machine's disk unencrypted) and is used only if the primary key is lost. Both public keys live in the image at `/etc/signora/release-keys/<keyId>.pub` as PEM `SubjectPublicKeyInfo` files (`openssl pkey -pubout`), and the agent accepts a signature by any key there (security.md REL-3, REL-5). `release.json` carries the signature as standard base64 of the 64 raw bytes and `signingKeyId` as `[A-Za-z0-9][A-Za-z0-9_-]{0,63}` (the API's rule: no dots).
- Signing tool and key procedure (#197): `sign-release.sh <bundle> --key <private.pem> --key-id <keyId> [--notes TEXT] [--output-dir DIR]` writes `release.json` (`version`, `sha256`, `sizeBytes`, `signature`, `signingKeyId`, `notes`; atomically) next to the bundle. It refuses uncommitted changes under `player/` (not the whole repository), a missing tag `player-v<version>`, a tag that is not at `HEAD`, a bundle whose `COMMIT` file (the full SHA `build-bundle.sh` records from its clean `player/` tree; the device ignores it) is missing or is not the tag's commit, a bundle whose file name and inner `VERSION` disagree, a `.sha256` file that is missing or does not match, an unsafe key ID, a private key inside the repository, and a key whose public half `player/image/release-keys/<keyId>.pub` does not verify the fresh signature. Notes are at most 2000 characters, with no control characters except line breaks and tabs (the API's rule; JSON-escaped in `release.json`). **Tool choice: `openssl` 3** (`pkeyutl -sign -rawin` signs Ed25519 over the raw message): it is on every release machine, adds no dependency, and prompts for the passphrase itself on the terminal, so the passphrase is never in argv, the environment or a file, and the decrypted key never touches the disk. (Python `cryptography` would need the passphrase through our own code.) The agent's verifier (`releases.py`) is `cryptography`; a test signs with the script and verifies with it.
  - Owner's steps, once (the session never sees the keys or passphrases). Primary key, on the release machine, outside the repository:
    ```bash
    umask 077; mkdir -p ~/signora-keys player/image/release-keys
    openssl genpkey -algorithm ed25519 -aes-256-cbc -out ~/signora-keys/release-2026.pem   # prompts for a passphrase
    openssl pkey -in ~/signora-keys/release-2026.pem -pubout -out player/image/release-keys/release-2026.pub
    ```
    Recovery key, on an offline machine or a live system without network; the private key goes to offline media (encrypted USB or paper in a safe), never on the release machine:
    ```bash
    openssl genpkey -algorithm ed25519 -aes-256-cbc -out recovery-2026.pem
    openssl pkey -in recovery-2026.pem -pubout -out recovery-2026.pub   # carry only this file back
    ```
    Without a separate offline machine (the 2026 keys were made this way): make the recovery key on the release machine with the network off (`nmcli networking off`), in RAM (`/dev/shm`, tmpfs) and with its own passphrase, copy only the encrypted `.pem` to offline media, then `rm -rf` the RAM copy and turn the network back on. This still covers loss of the primary key, but not malware already on the release machine, which could take both keys (security.md REL-5). State of the 2026 keys (since 2026-12-01): the encrypted `recovery-2026.pem` is only on an offline USB stick, its copy on the release machine deleted; the same stick holds an encrypted backup of `release-2026.pem`, whose working copy stays at `~/signora-keys/` on the release machine. A second copy of the recovery key in another place (paper or a second stick) is still to do: until then, losing the stick loses the recovery key.
    Copy `recovery-2026.pub` to `player/image/release-keys/`, commit both `.pub` files, and keep an encrypted backup of `release-2026.pem` off the machine. Key IDs are the file names without `.pub` (`release-2026`, `recovery-2026`; rotate by adding a new pair with a new year, see REL-5). Release: `build-bundle.sh <v>` from a clean tagged commit, then `sign-release.sh player/dist/signora-player-<v>-linux-aarch64.tar.zst --key ~/signora-keys/release-2026.pem --key-id release-2026` and enter the passphrase.
  - Image: `build-image.sh` copies every `player/image/release-keys/*.pub` to `/etc/signora/release-keys/<keyId>.pub` (root, 0644) and checks that each is an Ed25519 public key with a valid key ID. A **production** build refuses fewer than two keys, two copies of the same key and `--release-key`, so it fails until the owner has committed both public keys. A **dev** image takes the committed keys (zero or more) plus any number of `--release-key <file>.pub` (key ID = file name): to test self-update on a Pi, make a throwaway key with the commands above, pass its `.pub` to the dev image build, and sign test releases with the throwaway private key (with `--pubkey <id>.pub` for the script's own check; the dev key is never trusted by a production image).
- Size target: under 60 MB compressed (the first unsigned bundle is 59.8 MB with bytecode, 53 MB without: little headroom, so check the size when adding dependencies).
- Contents: the python-build-standalone release, file and SHA-256 are pinned in the script and checked before use. The locked third-party wheels (`uv export --locked`, so a stale `uv.lock` fails the build) are installed with `uv pip install --target --python-platform aarch64-manylinux_2_34 --only-binary :all: --require-hashes`, so a dependency without an aarch64 wheel fails the build instead of building for the host. The three workspace packages are built as wheels and installed non-editable (package data included). `python -I` ignores `PYTHONPATH`, so `python/lib/python3.13/site-packages/signora.pth` points at `../../../../site-packages`. Console-script wrappers and uv's install records (build paths) are dropped.
- Version: `<version>` must equal the `version` of `signora-common`, `signora-agent` and `signora-renderer` in their `pyproject.toml`, because the agent and renderer report `importlib.metadata` versions. The pyproject files are the single source of truth: a release is bumping them, relocking and committing, then building. Plain `MAJOR.MINOR.PATCH` (no prerelease form until one is needed).
- Bytecode: the build precompiles the standard library and `site-packages` with the build host's Python 3.13 and `--invalidation-mode unchecked-hash` (deterministic, no timestamps; paths relative to the bundle root), and the launchers pass `-B`. A release is therefore never written to at run time (releases are verified, and the bootstrap one is on the read-only root), and the renderer does not recompile on every start. Launcher form: `exec "$(dirname "$0")/../python/bin/python3" -B -I -m signora_agent "$@"`.
- Reproducible: sorted entries, owner 0/0, mtime `SOURCE_DATE_EPOCH` (default: HEAD commit time), `zstd -19 -T1`. Files sit at the archive root (`./VERSION`, `./bin/…`), so it unpacks straight into `releases/<version>/`.

## 10. Time

- NTP via the base image's time daemon. The clock file is persistent (§2.3), so after power loss the clock starts at the last-saved time, not 1970.
- The agent reports `clockSynced` every check-in. The renderer stamps it on every event.
- Phase 2 scheduling evaluates on-device time and needs a synced clock. Until then, playback ignores time entirely.

## 11. Hardware spike (one week, both boards)

Run before M4 locks the renderer. Each board loops a test playlist 24/7 for 7 days on a 1080p TV and a 4K TV.

| # | Test | Pass criteria |
| --- | --- | --- |
| S1 | H.264 1080p30 landscape, 20 Mbit/s max | No dropped frames over 1 h (`mpv` `frame-drop-count`); Pi 5 CPU < 60 %, temp < 75 °C with the specified cooling |
| S2 | H.264 1080×1920 portrait on a rotated screen | Decodes on Pi 4 (hardware or software fallback) with < 1 % drops. Pi 4 outcome: the device cannot rotate 1080p30 smoothly, so the server pre-rotates (D26). A pre-rotated 1080×1920 file plays on the zero-copy path: 0 drops in 60 s, 1 at start in a watched 30 s run, 5 % CPU (#30) |
| S3 | Image ↔ video transitions, all four fits, background colors | No flash of console or desktop; transition gap < 200 ms |
| S4 | 4K TV forced to 1080p60 via `video=` | Correct mode, no overscan surprises |
| S5 | Kill mpv / the controller / SIGSTOP the controller | Picture back within 10 s, every time (100 runs) |
| S6 | TV off/on, HDMI unplug/replug | Picture returns without a reboot |
| S7 | 7-day soak | RSS growth < 10 %, zero renderer restarts not caused by tests |
| S8 | Compare `--vo=gpu`, `--vo=drm`, `--vo=gpu-next`, and GStreamer `kmssink` as the control | Pick the simplest option that passes S1–S7 on both boards |

Outputs: the chosen `--vo`/`--hwdec` per board in `profiles/*.conf`, the decoding limits measured, and an update to `product-spec.md` §23.

**Pi 4 results (#13):** the kit and the full results are in `player/spike/README.md`. S1, S5, S6 and S8 pass with the profile in §7.2. S3 passes by eye (no flash, fits and colours right) but not its 200 ms gap: mpv's events put image → video switches at up to 350 ms, while the previous frame stays on screen; S2 led to D26; S4 moves to the Pi 5 spike (#29); S7 was skipped and is covered by a soak of the real renderer (#31).

## 12. Deferred on the device (YAGNI)

Each of these is a later decision, deliberately not implemented now:
- OS package updates in the field (MVP: re-image; the read-only root makes drift impossible). The A/B updater is Phase 2; only its space is reserved now: the empty root slot of §2.2 (D29), so a later updater can arrive through self-update without a site visit
- remote shell
- screenshots
- CEC power control
- dual HDMI
- multi-zone layouts
- HTML content and Chromium
- local schedules
- per-device release pinning or canary
- key rotation

## 13. Testing

| Level | What | How |
| --- | --- | --- |
| Unit | Manifest validation, planning and eviction, backoff, IPC framing, atomic write | pytest |
| Agent integration | Full sync against a fake device API + local S3 (respx or a small FastAPI test server, plus Garage in Docker) | pytest-asyncio. Fault injection: truncated downloads, 400 and 403 on URLs (expired, as Garage and R2 answer), hash mismatch, ENOSPC via a small loop-mounted filesystem. |
| Renderer integration | mpv with `--vo=null` (headless) or `--vo=gpu` windowed on a dev machine | Asserts on the IPC event sequence |
| Crash safety | Kill -9 the agent at randomized points during sync (100 runs), then assert the invariants: `active` valid, no partial files in `cache/sha256` | Scripted, runs in CI on x86 |
| Hardware-in-the-loop | Pi 4 and Pi 5 on a lab network; power cuts by hand, timed by whoever runs the test (no smart plug yet) | 20 power cuts mid-sync and a 72 h offline run before each release candidate. The M5 demo (#149) runs the offline test for 4 h only (blueprint D27); the first 72 h run and the 7-day soak (#31) come after M7, on the Pi in the pilot store. Nightly runs wait for a smart plug. |
