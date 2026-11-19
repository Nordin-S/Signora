#!/usr/bin/env python3
"""Hardware-spike measurement run (player-spec.md §11). Python stdlib only, runs on the Pi.

Starts mpv with the renderer's invocation (player-spec.md §7.2) and loops the given files. Drop
counters are observed over JSON IPC (every change, summed across mpv's per-file resets); every
--interval seconds (default 2) it also samples system CPU, mpv CPU, RSS and file descriptors, SoC
temperature and the throttle flags. Writes <out>.csv (samples) and <out>.json (summary).

  measure.py --label S1-gpu --vo gpu --hwdec v4l2m2m-copy --seconds 3600 media/land-12M.mp4
"""

import argparse
import csv
import json
import os
import socket
import subprocess
import sys
import time

SOCKET = "/tmp/spike-mpv.sock"
CLOCK_TICKS = os.sysconf("SC_CLK_TCK")
# Observed rather than polled: mpv resets these at every file start (each loop pass too), and a
# poll every few seconds would miss drops just before a reset.
COUNTERS = {
    "frame-drop-count": "frame_drops",
    "decoder-frame-drop-count": "decoder_drops",
    "mistimed-frame-count": "mistimed",
}


class Ipc:
    def __init__(self, path: str):
        deadline = time.monotonic() + 5
        while True:
            try:
                self.sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
                self.sock.connect(path)
                break
            except OSError:
                if time.monotonic() > deadline:
                    raise
                time.sleep(0.1)
        self.sock.settimeout(5)
        self.buffer = b""
        self.next_id = 0
        self.totals = dict.fromkeys(COUNTERS.values(), 0)
        self.last = dict.fromkeys(COUNTERS.values(), 0)
        for number, name in enumerate(COUNTERS, 1):
            self.command("observe_property", number, name)

    def command(self, *args):
        self.next_id += 1
        request = {"command": list(args), "request_id": self.next_id}
        self.sock.sendall(json.dumps(request).encode() + b"\n")
        while True:
            while b"\n" not in self.buffer:
                chunk = self.sock.recv(65536)
                if not chunk:
                    raise ConnectionError("mpv closed the IPC connection")
                self.buffer += chunk
            line, self.buffer = self.buffer.split(b"\n", 1)
            message = json.loads(line)
            if message.get("event") == "property-change":
                self._count(message)
            elif message.get("request_id") == self.next_id:
                return message.get("data") if message.get("error") == "success" else None

    def _count(self, message):
        key = COUNTERS.get(message.get("name"))
        if key is None:
            return
        value = message.get("data")
        # A reset shows as the property going away (between files) or dropping to a lower value.
        if value is None or value < self.last[key]:
            self.totals[key] += self.last[key]
        self.last[key] = value or 0

    def total(self, key: str) -> int:
        return self.totals[key] + self.last[key]

    def get(self, name: str):
        return self.command("get_property", name)


def cpu_times():
    with open("/proc/stat") as f:
        fields = [int(v) for v in f.readline().split()[1:]]
    idle = fields[3] + fields[4]
    return sum(fields), idle


def process_stats(pid: int):
    with open(f"/proc/{pid}/stat") as f:
        fields = f.read().rsplit(")", 1)[1].split()
    ticks = int(fields[11]) + int(fields[12])  # utime + stime
    with open(f"/proc/{pid}/status") as f:
        rss_kb = next(int(line.split()[1]) for line in f if line.startswith("VmRSS:"))
    return ticks, rss_kb


def vcgencmd(*args) -> str:
    return subprocess.run(["vcgencmd", *args], capture_output=True, text=True).stdout.strip()


def temperature() -> float:
    return float(vcgencmd("measure_temp").split("=")[1].rstrip("'C"))


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--label", required=True)
    parser.add_argument("--vo", default="gpu")
    parser.add_argument("--hwdec", default="auto-safe")
    parser.add_argument("--rotate", default="0")
    parser.add_argument("--seconds", type=int, default=60)
    parser.add_argument("--interval", type=int, default=2)
    parser.add_argument("--image-seconds", default="5")
    parser.add_argument("--out", default="results")
    parser.add_argument("--extra", action="append", default=[], help="extra mpv option, repeatable")
    parser.add_argument("files", nargs="+")
    args = parser.parse_args()

    vo = ["--vo=gpu", "--gpu-context=drm"] if args.vo == "gpu" else \
         ["--vo=gpu-next", "--gpu-context=drm"] if args.vo == "gpu-next" else [f"--vo={args.vo}"]
    command = [
        "mpv", "--idle=no", "--no-terminal", "--really-quiet", f"--input-ipc-server={SOCKET}",
        *vo, "--drm-connector=HDMI-A-1", f"--hwdec={args.hwdec}",
        "--fullscreen", "--osd-level=0", "--no-osc", "--no-input-default-bindings", "--input-vo-keyboard=no",
        "--cursor-autohide=always", "--keep-open=no", "--loop-playlist=inf", "--prefetch-playlist=yes",
        f"--image-display-duration={args.image_seconds}", f"--video-rotate={args.rotate}",
        "--audio-device=auto", "--volume=100", "--config=no", "--load-scripts=no", "--ytdl=no",
        *args.extra, *args.files,
    ]
    os.makedirs(args.out, exist_ok=True)
    base = os.path.join(args.out, args.label)
    mpv = subprocess.Popen(command, stderr=open(base + ".mpv.log", "w"))
    ipc = Ipc(SOCKET)

    rows = []
    started = time.monotonic()
    version = ipc.get("mpv-version")
    total0, idle0 = cpu_times()
    ticks0, _ = process_stats(mpv.pid)
    sampled_at = time.monotonic()
    seen = {}
    try:
        while time.monotonic() - started < args.seconds and mpv.poll() is None:
            time.sleep(args.interval)
            try:
                total, idle = cpu_times()
                ticks, rss_kb = process_stats(mpv.pid)
                fds = len(os.listdir(f"/proc/{mpv.pid}/fd"))
                now = time.monotonic()
                row = {
                    "t": round(now - started, 1),
                    "file": os.path.basename(ipc.get("path") or ""),
                    "frame_drops": ipc.get("frame-drop-count"),
                    "decoder_drops": ipc.get("decoder-frame-drop-count"),
                    "mistimed": ipc.get("mistimed-frame-count"),
                    "vf_fps": ipc.get("estimated-vf-fps"),
                    "hwdec": ipc.get("hwdec-current"),
                    "codec": ipc.get("video-codec"),
                    "cpu_system_pct": round(100 * (1 - (idle - idle0) / (total - total0)), 1),
                    # Percent of one core, like top, over the real time since the last sample.
                    "cpu_mpv_pct": round(100 * (ticks - ticks0) / CLOCK_TICKS / (now - sampled_at), 1),
                    "rss_mb": round(rss_kb / 1024, 1),
                    # A leak here ends playback at the descriptor limit (1024 by default).
                    "fds": fds,
                    "temp_c": temperature(),
                    "throttled": vcgencmd("get_throttled").split("=")[1],
                }
            except (FileNotFoundError, ProcessLookupError, ConnectionError, TimeoutError):
                break  # mpv went away mid-sample: keep what was measured
            total0, idle0, ticks0, sampled_at = total, idle, ticks, now
            for key in COUNTERS.values():
                row[key + "_total"] = ipc.total(key)
            rows.append(row)
            if row["file"]:
                seen[row["file"]] = row["hwdec"]
            print(json.dumps(row), flush=True)
    finally:
        if mpv.poll() is None:
            mpv.terminate()
        mpv.wait(10)

    with open(base + ".csv", "w", newline="") as f:
        writer = csv.DictWriter(f, fieldnames=list(rows[0]) if rows else ["t"])
        writer.writeheader()
        writer.writerows(rows)

    def stat(key, fn):
        values = [r[key] for r in rows if isinstance(r[key], (int, float))]
        return fn(values) if values else None

    summary = {
        "label": args.label, "mpv": version, "vo": args.vo, "hwdec": args.hwdec, "rotate": args.rotate,
        "seconds": rows[-1]["t"] if rows else 0, "exit_code": mpv.returncode, "files": args.files,
        "hwdec_by_file": seen,
        "frame_drops_total": rows[-1]["frame_drops_total"] if rows else None,
        "decoder_drops_total": rows[-1]["decoder_drops_total"] if rows else None,
        "mistimed_total": rows[-1]["mistimed_total"] if rows else None,
        "cpu_system_avg": stat("cpu_system_pct", lambda v: round(sum(v) / len(v), 1)),
        "cpu_system_max": stat("cpu_system_pct", max),
        "cpu_mpv_avg": stat("cpu_mpv_pct", lambda v: round(sum(v) / len(v), 1)),
        "temp_max": stat("temp_c", max),
        "rss_first_mb": rows[0]["rss_mb"] if rows else None,
        "rss_last_mb": rows[-1]["rss_mb"] if rows else None,
        "fds_first": rows[0]["fds"] if rows else None,
        "fds_last": rows[-1]["fds"] if rows else None,
        "throttled": sorted({r["throttled"] for r in rows}),
    }
    with open(base + ".json", "w") as f:
        json.dump(summary, f, indent=2)
    print(json.dumps(summary, indent=2))
    return 0 if mpv.returncode in (0, -15, None) else 1


if __name__ == "__main__":
    sys.exit(main())
