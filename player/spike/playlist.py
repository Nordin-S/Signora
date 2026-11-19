#!/usr/bin/env python3
"""Hardware-spike playlist run (player-spec.md §7.3, §11 S2/S3). Python stdlib only, runs on the Pi.

Starts mpv idle with the renderer's invocation plus a board profile, then appends each item the way
the controller will: `loadfile <path> append-play -1 <per-file options>`. Logs every mpv event with
a monotonic timestamp and reports, per transition, the gap from `end-file` of one entry to
`playback-restart` (first frame shown) of the next.

  playlist.py --label S3 --profile profiles/pi4.conf --passes 2 items/s3.json
"""

import argparse
import json
import os
import socket
import subprocess
import sys
import time

SOCKET = "/tmp/spike-playlist.sock"

# player-spec.md §7.3
FITS = {
    "contain": "keepaspect=yes,panscan=0",
    "cover": "keepaspect=yes,panscan=1.0",
    "stretch": "keepaspect=no",
    "native": "keepaspect=yes,video-unscaled=downscale-big",
}


def connect(path: str) -> socket.socket:
    deadline = time.monotonic() + 5
    while True:
        try:
            sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
            sock.connect(path)
            return sock
        except OSError:
            if time.monotonic() > deadline:
                raise
            time.sleep(0.1)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--label", required=True)
    parser.add_argument("--profile", required=True, help="file with one mpv option per line")
    parser.add_argument("--rotate", default="0")
    parser.add_argument("--passes", type=int, default=1, help="times through the playlist")
    parser.add_argument("--out", default="results")
    parser.add_argument("items", help='JSON list of {"file", "fit", "background", "seconds"}')
    args = parser.parse_args()

    with open(args.profile) as f:
        profile = [line.strip() for line in f if line.strip() and not line.startswith("#")]
    with open(args.items) as f:
        items = json.load(f)

    command = [
        "mpv", "--idle=yes", "--no-terminal", "--really-quiet", f"--input-ipc-server={SOCKET}",
        *profile, "--drm-connector=HDMI-A-1",
        "--fullscreen", "--osd-level=0", "--no-osc", "--no-input-default-bindings", "--input-vo-keyboard=no",
        "--cursor-autohide=always", "--keep-open=no", "--loop-playlist=inf", "--prefetch-playlist=yes",
        # mpv ≥ 0.39 defaults --background to "tiles": a checkerboard behind transparent images.
        "--background=color",
        "--image-display-duration=inf", f"--video-rotate={args.rotate}",
        "--audio-device=auto", "--volume=100", "--config=no", "--load-scripts=no", "--ytdl=no",
    ]
    os.makedirs(args.out, exist_ok=True)
    base = os.path.join(args.out, args.label)
    mpv = subprocess.Popen(command, stderr=open(base + ".mpv.log", "w"))
    sock = connect(SOCKET)
    reader = sock.makefile("rb")
    started = time.monotonic()

    def send(*cmd):
        sock.sendall(json.dumps({"command": list(cmd)}).encode() + b"\n")

    entries = {}  # playlist_entry_id -> item index
    for index, item in enumerate(items):
        options = [FITS[item["fit"]], f"background-color={item.get('background', '#000000')}"]
        if item["file"].endswith((".jpg", ".png")):
            options.append(f"image-display-duration={item['seconds']}")
        # mpv ≥ 0.38: loadfile <url> <flags> <index> <options>; index -1 means "append" (D12 relies on it).
        sock.sendall(json.dumps({
            "command": ["loadfile", item["file"], "append-play", -1, ",".join(options)],
            "request_id": index + 1,
        }).encode() + b"\n")

    events = []
    replies = {}
    total = len(items) * args.passes
    # Generous: every item at its length plus 10 s, per pass.
    deadline = started + args.passes * sum(item.get("seconds", 60) + 10 for item in items)
    restarts = 0
    try:
        for raw in reader:
            message = json.loads(raw)
            now = round(time.monotonic() - started, 3)
            if "request_id" in message:
                replies[message["request_id"]] = message
                if message.get("error") == "success" and message.get("data"):
                    entries[message["data"]["playlist_entry_id"]] = message["request_id"] - 1
                continue
            if "event" not in message:
                continue
            message["t"] = now
            events.append(message)
            if message["event"] == "start-file":
                item = entries.get(message.get("playlist_entry_id"))
                message["item"] = item
            if message["event"] == "end-file" and message.get("reason") == "error":
                print("item error:", json.dumps(message), flush=True)
            if message["event"] == "playback-restart":
                restarts += 1
                if restarts > total:
                    break
            if time.monotonic() > deadline:
                print("deadline reached before the playlist finished", flush=True)
                break
    finally:
        try:
            send("quit")
        except OSError:
            pass  # mpv is already gone; its log and the events below say why
        try:
            mpv.wait(10)
        except subprocess.TimeoutExpired:
            mpv.kill()

    # Gap: end-file of one entry → the next playback-restart (first frame of the next entry).
    transitions = []
    current = None
    ended_at = None
    for event in events:
        if event["event"] == "start-file":
            current = event.get("item")
        elif event["event"] == "end-file":
            ended_at = (event["t"], current)
        elif event["event"] == "playback-restart" and ended_at is not None:
            previous = items[ended_at[1]]["file"] if ended_at[1] is not None else None
            transitions.append({
                "from": previous,
                "to": items[current]["file"] if current is not None else None,
                "to_fit": items[current]["fit"] if current is not None else None,
                "gap_ms": round((event["t"] - ended_at[0]) * 1000),
            })
            ended_at = None

    loadfile_errors = {k: v for k, v in replies.items() if v.get("error") != "success"}
    summary = {
        "label": args.label,
        "profile": profile,
        "rotate": args.rotate,
        "loadfile_errors": loadfile_errors,
        "item_errors": [e for e in events if e["event"] == "end-file" and e.get("reason") == "error"],
        "transitions": transitions,
        "gap_ms_max": max((t["gap_ms"] for t in transitions), default=None),
    }
    with open(base + ".events.json", "w") as f:
        json.dump(events, f, indent=1)
    with open(base + ".json", "w") as f:
        json.dump(summary, f, indent=2)
    print(json.dumps(summary, indent=2))
    return 0


if __name__ == "__main__":
    sys.exit(main())
