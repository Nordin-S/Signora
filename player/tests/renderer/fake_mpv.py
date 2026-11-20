"""A stand-in for mpv's JSON IPC, run as a subprocess by the renderer tests (no mpv, no display).

It takes mpv's command line, serves `--input-ipc-server`, answers `loadfile` and `get_property`
like mpv does, sends an event line before every reply, and writes each command it receives to
`<socket>.log` so tests can read them back.
"""

import asyncio
import json
import sys
from pathlib import Path

socket = Path(next(a for a in sys.argv if a.startswith("--input-ipc-server=")).split("=", 1)[1])
log = socket.with_name(socket.name + ".log")
state: dict[str, object] = {"path": None}


def answer(command: list[object]) -> tuple[str, object]:
    match command:
        case ["loadfile", path, *_]:
            state["path"] = path
            return "success", {"playlist_entry_id": 1}
        case ["get_property", "mpv-version"]:
            return "success", "mpv v0.40.0"
        case ["get_property", "path"]:
            return ("success", state["path"]) if state["path"] else ("property unavailable", None)
        case ["get_property", "vo-configured"]:
            return "success", state["path"] is not None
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
