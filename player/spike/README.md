# Hardware playback spike

Test kit and results for the renderer spike (player-spec.md §11): Pi 4 in #13, Pi 5 in #29. Throwaway
scripts, Python stdlib only on the Pi. The real renderer lives in `player/renderer/` from M1/M4.

## Kit

| File | What it does |
| --- | --- |
| `make-media.sh` | Builds `media/` on a workstation with ffmpeg, using the worker's rendition settings (infrastructure.md §4.1): 60 s H.264 1080p30 landscape and portrait at 12 Mbit/s, a 20 Mbit/s stress file, 10 s cuts, and JPEG/PNG images. Fine noise keeps the encoder at its rate cap; every frame shows its number |
| `measure.py` | Runs mpv with the renderer's invocation, loops files and samples drops, hwdec, CPU, mpv RSS, file descriptors, temperature and throttling (S1, S7, S8) |
| `playlist.py` | Drives mpv like the controller (`loadfile … append-play -1 <options>`, fits and backgrounds from §7.3) and measures each transition from `end-file` to the next `playback-restart` (S2, S3) |
| `recovery.py`, `spike-renderer.service` | A stand-in controller under the renderer's systemd settings, and a driver that kills mpv, kills the controller or SIGSTOPs it and times the picture's return (S5) |
| `profiles/` | Board profiles: `pi4.conf` is the chosen one; `pi4-gpu-copy.conf` is the old default, kept for comparison |
| `results/pi4/` | The Pi 4 result files quoted below |

Setup: Raspberry Pi OS Lite 64-bit, the boot settings from player-spec.md §2.5, then
`apt install mpv socat gstreamer1.0-tools gstreamer1.0-plugins-{base,good,bad} sysstat`. Copy this
directory and `media/` to `~/spike` and run the scripts there.

```bash
python3 measure.py --label S1 --vo gpu --hwdec v4l2m2m --seconds 3600 --interval 5 \
  --extra=--gpu-hwdec-interop=drmprime-overlay --extra=--drm-draw-plane=overlay \
  --extra=--drm-drmprime-video-plane=primary media/land-20M.mp4
python3 playlist.py --label S3 --profile profiles/pi4.conf --passes 2 items/s3.json
sudo cp spike-renderer.service /etc/systemd/system/ && sudo systemctl daemon-reload
sudo systemctl start spike-renderer && sudo python3 recovery.py drive --mode mpv-kill --runs 100
```

## Pi 4 results (#13, 2026-11-19)

Raspberry Pi 4 Model B rev 1.5 (4 GB), heatsinks in a closed case (no fan), Wi-Fi, a 1080p monitor.
Raspberry Pi OS trixie, kernel 6.18.50, firmware 2026-09-14, mpv 0.40.0 with libplacebo 7.349,
GStreamer 1.26.2.

**Chosen profile** (`profiles/pi4.conf`): zero-copy H.264, the frame scanned out on the primary plane,
mpv drawing on the overlay plane above it.

```
--vo=gpu --gpu-context=drm --hwdec=v4l2m2m --gpu-hwdec-interop=drmprime-overlay
--drm-draw-plane=overlay --drm-drmprime-video-plane=primary
```

| Test | Result | Numbers |
| --- | --- | --- |
| S1 H.264 1080p30, 20 Mbit/s, 1 h | **Pass** | 0 dropped frames (VO and decoder), counted from every counter change (`S1-rerun-20M.json`; the first run, `S1-swap-20M.json`, polled every 5 s and could have missed drops just before a loop reset); system CPU 5.0 % avg, 8.5 % peak; 61.8 °C peak, never throttled; mpv RSS 129 → 172 MB, flat after warm-up; 45 file descriptors throughout |
| S2 portrait on a rotated screen | **Fails on the device → solved on the server (D26)** | Zero-copy path: video black, image not rotated. GPU path (`pi4-gpu-copy`): rotated but stutters. Display planes support only 0°/180° and reflections; the ISP only flips. Follow-up #30: a pre-rotated 1080×1920 file (`portrait-12M`, no `video-rotate`) on the chosen profile: 0 dropped frames in 60 s, 1 at startup in a watched 30 s run, 5 % system CPU, 57 °C; the picture checked by eye (`S2-prerotated*.json`) |
| S3 transitions, fits, backgrounds | **Partial**: visual pass, gap not met | No console or desktop flash; all four fits and background colours correct (checked by eye). The < 200 ms gap is **not met** by mpv's events: `end-file` → next first frame median 244 ms, max 350 ms (image → video, decoder start). The previous frame stays on screen meanwhile; the on-screen gap was not measured (needs a camera) |
| S4 4K TV forced to 1080p60 | Not run | No 4K screen; moved to #29 |
| S5 recovery, 100 runs each | **Pass** | mpv killed: 1.15 s avg, 1.32 s max. Controller killed: 2.35 s avg, 2.47 s max. Controller SIGSTOPped (watchdog 5 s): 7.58 s avg, 7.74 s max. All 300 within 10 s |
| S6 monitor off/on, HDMI unplug/replug | **Pass** | Picture back as soon as the monitor syncs; no mpv or controller restart (`video=HDMI-A-1:…D` keeps the output on) |
| S7 7-day soak | Not run | Skipped by decision; S1 showed no memory or descriptor growth. Soak of the real renderer: #31 |
| S8 output comparison | **Done** | See below |

**S8, 30 s of `land-12M` each** (`results/pi4/m-*.json`, `leak-gpu-next.json`, `swap-overlay.json`):

| `--vo` / `--hwdec` | Dropped frames | System CPU | Notes |
| --- | --- | --- | --- |
| gpu / v4l2m2m-copy (old default) | ~14 per s | 10 % | GPU upload cannot keep up |
| gpu / v4l2m2m | 561 | 8 % | |
| gpu-next / v4l2m2m-copy | 130 | 19 % | |
| gpu-next / v4l2m2m | 2 (startup) | 8 % | Leaks one dmabuf fd per frame: stops drawing at ~1,000 frames ("Too many open files") |
| drm / v4l2m2m(-copy) | 33–138 | 73–74 % | Software scaling |
| gpu / no (software decode) | 299 | 43 % | |
| gpu / v4l2m2m, drmprime-overlay, default planes | 3 | 4.5 % | **Black screen**: vc4 rejects every atomic commit (EINVAL); counters look fine |
| **gpu / v4l2m2m, drmprime-overlay, planes swapped** | **0** | **5 %** | Chosen |
| GStreamer `v4l2h264dec ! kmssink` (control) | 0 | 2 % | Also passes; same plane and format (YU12) |

Other findings for the renderer (player-spec.md §7.2–7.3):
- mpv 0.40 defaults `--background` to `tiles`; `--background=color` is needed for `background-color`.
- `loadfile <url> <flags> <index> <options>` (index before options) works; per-file options apply.
- mpv accepts any per-file option in `loadfile` and only logs a bad one when the file starts.
- With passive cooling the board idles at 44 °C and plays 1080p30 at 57–62 °C.
