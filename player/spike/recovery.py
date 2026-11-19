#!/usr/bin/env python3
"""Hardware-spike recovery test S5 (player-spec.md §7.5, §11). Python stdlib only, runs on the Pi.

serve: a stand-in for the renderer controller, run by spike-renderer.service (Type=notify,
       WatchdogSec=5, Restart=always, RestartSec=1, like signora-renderer.service). It spawns mpv
       with a board profile, loops one video, respawns mpv at once when it exits, and sends
       WATCHDOG=1 every second only while mpv answers IPC and playback time advances. Each time a
       new mpv shows its first frame (`playback-restart`), it writes the time to PICTURE.
drive: kills mpv, kills the controller, or SIGSTOPs the controller, --runs times, and measures the
       time from the kill until PICTURE is newer than it. Pass: every run back within 10 s.

  sudo recovery.py drive --mode mpv-kill --runs 100
"""

import argparse
import json
import os
import signal
import socket
import subprocess
import sys
import time

UNIT = "spike-renderer.service"
PICTURE = "/run/spike/picture"
SOCKET = "/run/spike/mpv.sock"


def sd_notify(message: str):
    path = os.environ.get("NOTIFY_SOCKET")
    if not path:
        return
    if path.startswith("@"):
        path = "\0" + path[1:]
    with socket.socket(socket.AF_UNIX, socket.SOCK_DGRAM) as sock:
        sock.sendto(message.encode(), path)


def write_atomic(path: str, text: str):
    tmp = path + ".tmp"
    with open(tmp, "w") as f:
        f.write(text)
    os.replace(tmp, path)


class Mpv:
    def __init__(self, profile: list[str], file: str):
        try:
            os.unlink(SOCKET)
        except FileNotFoundError:
            pass
        self.process = subprocess.Popen([
            "mpv", "--idle=yes", "--no-terminal", "--really-quiet", f"--input-ipc-server={SOCKET}",
            *profile, "--drm-connector=HDMI-A-1", "--fullscreen", "--osd-level=0", "--no-osc",
            "--no-input-default-bindings", "--input-vo-keyboard=no", "--keep-open=no",
            "--loop-playlist=inf", "--background=color", "--config=no", "--load-scripts=no", "--ytdl=no",
        ], stderr=subprocess.DEVNULL)
        deadline = time.monotonic() + 3  # player-spec §7.5: connect IPC, retry for 3 s
        while True:
            try:
                self.sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
                self.sock.connect(SOCKET)
                break
            except OSError:
                if time.monotonic() > deadline or self.process.poll() is not None:
                    raise RuntimeError("mpv IPC did not come up")
                time.sleep(0.05)
        self.sock.setblocking(False)
        self.buffer = b""
        self.send(["observe_property", 1, "playback-time"])
        self.send(["loadfile", file, "replace"])
        self.playback_time = None
        self.advanced_at = time.monotonic()
        self.shown = False

    def send(self, command):
        self.sock.sendall(json.dumps({"command": command}).encode() + b"\n")

    def pump(self) -> bool:
        """Reads pending events. False when the connection is gone."""
        try:
            while True:
                chunk = self.sock.recv(65536)
                if not chunk:
                    return False
                self.buffer += chunk
        except BlockingIOError:
            pass
        except OSError:
            return False
        *lines, self.buffer = self.buffer.split(b"\n")
        for line in lines:
            message = json.loads(line)
            # Only this mpv's first frame counts as "picture back": a later playback-restart is
            # the loop wrapping, which must not be mistaken for a recovery.
            if message.get("event") == "playback-restart" and not self.shown:
                self.shown = True
                write_atomic(PICTURE, repr(time.time()))
            if message.get("event") == "property-change" and message.get("name") == "playback-time":
                value = message.get("data")
                if value is not None and value != self.playback_time:
                    self.playback_time = value
                    self.advanced_at = time.monotonic()
        return True

    def healthy(self) -> bool:
        return self.process.poll() is None and time.monotonic() - self.advanced_at < 10


def serve(args):
    with open(args.profile) as f:
        profile = [line.strip() for line in f if line.strip() and not line.startswith("#")]
    os.makedirs(os.path.dirname(PICTURE), exist_ok=True)
    mpv = Mpv(profile, args.file)
    sd_notify("READY=1")
    while True:
        time.sleep(0.05)
        alive = mpv.pump()
        if not alive or mpv.process.poll() is not None:
            mpv.process.kill()
            mpv.process.wait()
            mpv = Mpv(profile, args.file)  # respawn at once (player-spec §7.5)
            continue
        if mpv.healthy():
            sd_notify("WATCHDOG=1")


def main_pid() -> int:
    out = subprocess.run(["systemctl", "show", "-p", "MainPID", "--value", UNIT], capture_output=True, text=True)
    return int(out.stdout.strip() or 0)


def mpv_pid(controller: int) -> int:
    out = subprocess.run(["pgrep", "-P", str(controller), "-x", "mpv"], capture_output=True, text=True)
    return int(out.stdout.split()[0]) if out.stdout.strip() else 0


def picture_time() -> float:
    try:
        with open(PICTURE) as f:
            return float(f.read())
    except (FileNotFoundError, ValueError):
        return 0.0


def drive(args):
    results = []
    for run in range(1, args.runs + 1):
        # Settle: a picture must be up and the controller running before each kill.
        deadline = time.time() + 30
        while not (main_pid() and mpv_pid(main_pid()) and picture_time()):
            if time.time() > deadline:
                sys.exit("renderer never came up")
            time.sleep(0.2)
        time.sleep(args.settle)
        controller = main_pid()
        target = mpv_pid(controller) if args.mode == "mpv-kill" else controller
        killed_at = time.time()
        os.kill(target, signal.SIGSTOP if args.mode == "controller-stop" else signal.SIGKILL)
        while picture_time() <= killed_at:
            if time.time() - killed_at > args.timeout:
                break
            time.sleep(0.05)
        recovered = picture_time() > killed_at
        seconds = round(picture_time() - killed_at, 2) if recovered else None
        results.append(seconds)
        print(json.dumps({"run": run, "mode": args.mode, "recovery_s": seconds}), flush=True)

    done = [r for r in results if r is not None]
    summary = {
        "mode": args.mode,
        "runs": len(results),
        "recovered": len(done),
        "within_10s": sum(1 for r in done if r <= 10),
        "max_s": max(done, default=None),
        "avg_s": round(sum(done) / len(done), 2) if done else None,
    }
    os.makedirs(args.out, exist_ok=True)
    with open(os.path.join(args.out, f"S5-{args.mode}.json"), "w") as f:
        json.dump({**summary, "results": results}, f, indent=2)
    print(json.dumps(summary, indent=2))


def main():
    parser = argparse.ArgumentParser()
    sub = parser.add_subparsers(dest="command", required=True)
    s = sub.add_parser("serve")
    s.add_argument("--profile", required=True)
    s.add_argument("--file", required=True)
    d = sub.add_parser("drive")
    d.add_argument("--mode", choices=["mpv-kill", "controller-kill", "controller-stop"], required=True)
    d.add_argument("--runs", type=int, default=100)
    d.add_argument("--settle", type=float, default=3)
    d.add_argument("--timeout", type=float, default=30)
    d.add_argument("--out", default="results")
    args = parser.parse_args()
    serve(args) if args.command == "serve" else drive(args)


if __name__ == "__main__":
    main()
