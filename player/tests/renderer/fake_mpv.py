"""A stand-in for mpv's JSON IPC, run as a subprocess by the renderer tests (no mpv, no display).

It takes mpv's command line, serves `--input-ipc-server`, sends an event line before every reply,
and writes each command it receives to `<socket>.log` so tests can read them back. It keeps a
playlist like mpv does (`loadfile` with `replace`, `append` and `append-play`, `playlist-clear`,
`playlist-remove`, the `playlist` property) and plays it, looping, with the events a renderer
follows: `start-file`, `file-loaded`, `playback-restart`, `end-file` (reasons `eof`, `stop`,
`error`). A `seek` sends another `playback-restart`.

What a file does is read from the file itself, so tests choose it with the media they write:

* a missing or empty file, or contents starting with `GONE`, fails to load
  (`file_error` "loading failed");
* contents starting with `BAD` fail to decode ("unrecognized file format");
* a video (`.mp4`) plays for the seconds written in it (default 0.2), `time-pos` advancing;
  contents `STALL` play forever with `time-pos` stuck at 0.5;
* contents `SLOWBAD <seconds>` send `file-loaded` and, that long after, `end-file` with an error
  ("no audio or video data played"), like a corrupt video mpv needs seconds to give up on;
  contents `HANG` send `file-loaded` and then nothing, `time-pos` stuck at 0;
* an image plays for its `image-display-duration` option (forever when unset, as for the screens).

`FAKE_MPV_SPEED` divides every duration, so a test need not wait whole seconds. Like mpv, it goes
idle once a whole playlist of entries failed in a row.
"""

import asyncio
import itertools
import json
import os
import sys
import time
from pathlib import Path

socket = Path(next(a for a in sys.argv if a.startswith("--input-ipc-server=")).split("=", 1)[1])
log = socket.with_name(socket.name + ".log")
SPEED = float(os.environ.get("FAKE_MPV_SPEED", "1"))
LOOP = "--loop-playlist=inf" in sys.argv

writers: list[asyncio.StreamWriter] = []
playlist: list[dict] = []  # {"id", "path", "options"}
ids = itertools.count(1)
current: dict | None = None  # the entry that plays
player: asyncio.Task | None = None
failures = 0
playing_since = 0.0
stalled = False
hung = False
is_video = False


def emit(event: str, **fields: object) -> None:
    line = json.dumps({"event": event, **fields}).encode() + b"\n"
    for writer in writers:
        writer.write(line)


def options_of(text: str) -> dict[str, str]:
    return dict(part.split("=", 1) for part in text.split(",")) if text else {}


async def play(entry: dict) -> None:
    global failures, playing_since, stalled, hung, is_video
    emit("start-file", playlist_entry_id=entry["id"])
    path = Path(entry["path"])
    data = path.read_bytes() if path.is_file() else b""
    error = None
    if not data or data.startswith(b"GONE"):
        error = "loading failed"
    elif data.startswith(b"BAD"):
        error = "unrecognized file format"
    if error:
        failures += 1
        emit("end-file", reason="error", playlist_entry_id=entry["id"], file_error=error)
        await advance(entry)
        return
    if data.startswith(b"SLOWBAD"):
        emit("file-loaded")
        await asyncio.sleep(float(data.split()[1]) / SPEED)
        failures += 1
        emit(
            "end-file",
            reason="error",
            playlist_entry_id=entry["id"],
            file_error="no audio or video data played",
        )
        await advance(entry)
        return
    failures = 0
    playing_since, stalled = time.monotonic(), data == b"STALL"
    hung = data == b"HANG"
    is_video = path.suffix == ".mp4"
    emit("file-loaded")
    emit("playback-restart")
    if is_video:
        seconds = None if stalled or hung else float(data) if data.strip().isdigit() else 0.2
    else:
        seconds = options_of(entry["options"]).get("image-display-duration")
        seconds = float(seconds) if seconds else None
    if seconds is not None:
        await asyncio.sleep(seconds / SPEED)
        emit("end-file", reason="eof", playlist_entry_id=entry["id"])
        await advance(entry)
    else:
        await asyncio.Event().wait()


async def advance(entry: dict) -> None:
    """What mpv does when an entry ends: the next one, wrapping when looping, else idle."""
    global current, player
    if failures >= len(playlist) > 0:
        current = player = None  # every entry failed in a row: mpv gives up
        return
    index = next((i for i, e in enumerate(playlist) if e["id"] == entry["id"]), None)
    if index is None:
        current = player = None
        return
    if index + 1 < len(playlist):
        nxt = playlist[index + 1]
    elif LOOP and playlist:
        nxt = playlist[0]
    else:
        current = player = None
        return
    start(nxt)


def start(entry: dict) -> None:
    global current, player
    current = entry
    player = asyncio.create_task(play(entry))


def stop_current(reason: str) -> None:
    global current, player
    if player is not None:
        player.cancel()
        player = None
    if current is not None:
        emit("end-file", reason=reason, playlist_entry_id=current["id"])
        current = None


def add(path: str, options: str) -> dict:
    entry = {"id": next(ids), "path": path, "options": options}
    playlist.append(entry)
    return entry


def answer(command: list[object]) -> tuple[str, object]:
    global playlist, failures
    match command:
        case ["loadfile", path, "replace"] | ["loadfile", path, "replace", _, _]:
            options = str(command[4]) if len(command) == 5 else ""
            stop_current("stop")
            playlist, failures = [], 0
            entry = add(str(path), options)
            start(entry)
            return "success", {"playlist_entry_id": entry["id"]}
        case ["loadfile", path, "append" | "append-play" as flag, _, options]:
            entry = add(str(path), str(options))
            if flag == "append-play" and current is None:
                start(entry)
            return "success", {"playlist_entry_id": entry["id"]}
        case ["seek", _, "absolute"] if current is not None:
            emit("playback-restart")  # like mpv: a seek restarts playback
            return "success", None
        case ["playlist-next"] if current is not None:
            entry = current
            stop_current("stop")
            index = playlist.index(entry) + 1
            if index < len(playlist) or LOOP:
                start(playlist[index % len(playlist)])
            return "success", None
        case ["playlist-clear"]:
            playlist = [e for e in playlist if current is not None and e["id"] == current["id"]]
            return "success", None
        case ["playlist-remove", int(index)] if 0 <= index < len(playlist):
            if current is not None and playlist[index]["id"] == current["id"]:
                return "error running command", None
            del playlist[index]
            return "success", None
        case ["get_property", "playlist"]:
            return "success", [
                {
                    "id": e["id"],
                    "filename": e["path"],
                    **({"current": True} if e is current else {}),
                }
                for e in playlist
            ]
        case ["get_property", "playlist-count"]:
            return "success", len(playlist)
        case ["get_property", "playlist/0/id"] if playlist:
            return "success", playlist[0]["id"]
        case ["get_property", "playlist-pos"]:
            index = next((i for i, e in enumerate(playlist) if e is current), None)
            return ("success", index) if index is not None else ("success", -1)
        case ["get_property", "idle-active"]:
            return "success", current is None
        case ["get_property", "mpv-version"]:
            return "success", "mpv v0.40.0"
        case ["get_property", "path"]:
            return ("success", current["path"]) if current else ("property unavailable", None)
        case ["get_property", "vo-configured"]:
            return "success", current is not None
        case ["get_property", "time-pos"]:
            if current is None or not is_video:
                return "property unavailable", None
            return "success", 0.0 if hung else 0.5 if stalled else (
                time.monotonic() - playing_since
            ) * SPEED
        case ["get_property", "display-width"]:
            return "success", 1920
        case ["get_property", "display-height"]:
            return "success", 1080
        case ["get_property", "display-fps"]:
            return "success", 60.0
        case ["get_property", _]:
            return "property unavailable", None
    return "invalid parameter", None


async def serve(reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
    writers.append(writer)
    while line := await reader.readline():
        request = json.loads(line)
        with log.open("a") as file:
            file.write(json.dumps(request["command"]) + "\n")
        error, data = answer(request["command"])
        writer.write(b'{"event":"property-change","name":"x"}\n')
        writer.write(
            json.dumps({"request_id": request["request_id"], "error": error, "data": data}).encode()
            + b"\n"
        )
        await writer.drain()


async def main() -> None:
    socket.unlink(missing_ok=True)
    server = await asyncio.start_unix_server(serve, socket)
    async with server:
        await server.serve_forever()


asyncio.run(main())
