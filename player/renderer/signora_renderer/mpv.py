"""One mpv process and its JSON IPC connection (player-spec.md §7.2).

mpv answers each `{"command": [...], "request_id": n}` line with a line carrying the same
`request_id`, and interleaves event lines (`{"event": ...}`). The reader hands `start-file`,
`file-loaded` and `end-file` to `on_event` and drops the rest.
"""

import asyncio
import contextlib
import json
import logging
import subprocess
from collections.abc import Callable
from importlib import resources
from pathlib import Path
from typing import Any

log = logging.getLogger(__name__)

CONNECT_TIMEOUT = 3.0  # player-spec.md §7.5: connect IPC, retry for 3 s
COMMAND_TIMEOUT = 1.0
_READ_LIMIT = 1024 * 1024

# The events playback follows (player-spec.md §7.3).
PLAYBACK_EVENTS = frozenset({"start-file", "file-loaded", "playback-restart", "end-file"})

# Board → profile file in signora_renderer/profiles/. The Pi 5 profile follows from #29.
_BOARDS = {"Raspberry Pi 4": "pi4", "Raspberry Pi 5": "pi5"}


_redraw_warned = False


class MpvError(Exception):
    """mpv refused a command, or the IPC connection is gone."""


def board(model: str) -> str:
    """The profile name for a device-tree model string (`/proc/device-tree/model`)."""
    for prefix, name in _BOARDS.items():
        if model.startswith(prefix):
            return name
    raise MpvError(f"no mpv profile for {model!r}")


def profile_options(name: str) -> list[str]:
    """The options in `profiles/<name>.conf`: one per line, `#` starts a comment line."""
    path = resources.files(__package__).joinpath("profiles", f"{name}.conf")
    try:
        text = path.read_text()
    except FileNotFoundError:
        raise MpvError(f"no mpv profile {name}.conf") from None
    lines = (line.strip() for line in text.splitlines())
    return [line for line in lines if line and not line.startswith("#")]


# `--load-scripts=no` skips only the user's script directories. These turn off mpv's built-in
# Lua scripts (a console, a stats overlay, a selector, ...) and the on-screen controller, so no
# unused script runs on the player. An option an older mpv does not know makes it refuse to
# start, so `supported()` filters them against `mpv --list-options`.
SCRIPT_OPTIONS = [
    "--osc=no",
    "--load-console=no",
    "--load-stats-overlay=no",
    "--load-select=no",
    "--load-auto-profiles=no",
    "--load-positioning=no",
    "--load-commands=no",
    "--load-context-menu=no",
    "--load-osd-console=no",
]


def supported(options: list[str]) -> list[str]:
    """The `options` this mpv knows (`mpv --list-options`); all of them when it cannot say."""
    try:
        listing = subprocess.run(
            ["mpv", "--list-options"], capture_output=True, text=True, timeout=5, check=True
        ).stdout
    except (OSError, subprocess.SubprocessError):
        return options
    known = {line.split()[0] for line in listing.splitlines() if line.startswith(" --")}
    kept = [o for o in options if o.split("=", 1)[0] in known]
    for option in set(options) - set(kept):
        log.info("this mpv has no %s", option.split("=", 1)[0])
    return kept


def arguments(
    socket: Path, profile: list[str] | None, script_options: list[str] = SCRIPT_OPTIONS
) -> list[str]:
    """The mpv command line. With a board profile mpv drives HDMI-A-1 directly (KMS/DRM);
    without one (`--windowed`) it opens a window on the workstation's desktop."""
    output = [*profile, "--drm-connector=HDMI-A-1", "--fullscreen"] if profile is not None else []
    return [
        "mpv",
        "--idle=yes",
        "--no-terminal",
        "--really-quiet",
        f"--input-ipc-server={socket}",
        *output,
        "--osd-level=0",
        *script_options,
        "--no-input-default-bindings",
        "--input-vo-keyboard=no",
        "--cursor-autohide=always",
        "--keep-open=no",
        "--loop-playlist=inf",
        "--prefetch-playlist=yes",
        "--image-display-duration=inf",
        "--background=color",
        "--audio-device=auto",
        "--volume=100",
        "--config=no",
        "--load-scripts=no",  # only the user's script directories; the built-ins are SCRIPT_OPTIONS
        "--ytdl=no",
    ]


class Mpv:
    """A running mpv. `closed` is set as soon as its IPC connection ends (mpv exited)."""

    def __init__(
        self,
        process: asyncio.subprocess.Process,
        reader: asyncio.StreamReader,
        writer: asyncio.StreamWriter,
    ) -> None:
        self.process = process
        self.closed = asyncio.Event()
        self.on_event: Callable[[dict[str, Any]], None] | None = None
        self._writer = writer
        self._pending: dict[int, asyncio.Future[Any]] = {}
        self._next_id = 0
        self._reading = asyncio.create_task(self._read(reader))

    @classmethod
    async def start(cls, args: list[str], socket: Path) -> "Mpv":
        """Spawns mpv and connects to its IPC socket. Raises MpvError when it does not come up."""
        socket.unlink(missing_ok=True)  # a socket left by an mpv that was killed
        # stdin stays the service's tty (tty1), as in the spike; --no-terminal keeps mpv off it.
        process = await asyncio.create_subprocess_exec(*args)
        deadline = asyncio.get_running_loop().time() + CONNECT_TIMEOUT
        while True:
            try:
                reader, writer = await asyncio.open_unix_connection(socket, limit=_READ_LIMIT)
                return cls(process, reader, writer)
            except OSError:
                if process.returncode is not None or asyncio.get_running_loop().time() > deadline:
                    await _kill(process)
                    raise MpvError("mpv IPC did not come up") from None
                await asyncio.sleep(0.05)

    async def command(self, *args: Any, timeout: float = COMMAND_TIMEOUT) -> Any:
        """Runs one IPC command and returns its `data`. Raises MpvError on an mpv error, and
        TimeoutError when mpv does not answer in time."""
        if self.closed.is_set():
            raise MpvError("mpv is gone")
        self._next_id += 1
        request_id = self._next_id
        future = asyncio.get_running_loop().create_future()
        self._pending[request_id] = future
        try:
            line = json.dumps({"command": list(args), "request_id": request_id})
            self._writer.write(line.encode() + b"\n")
            return await asyncio.wait_for(future, timeout)
        finally:
            self._pending.pop(request_id, None)

    async def get_property(self, name: str) -> Any:
        """A property's value, or None while mpv has none (`property unavailable`)."""
        try:
            return await self.command("get_property", name)
        except MpvError as error:
            if str(error) == "property unavailable":
                return None
            raise

    async def redraw(self, path: str) -> None:
        """Makes mpv draw `path` once more: `seek 0 absolute`. On KMS/DRM mpv 0.40 keeps the
        previous frame until it draws again (#177). The seek acts on whatever mpv plays when it
        arrives, so it is skipped when mpv has moved on from `path` (a late event). A failure is
        logged at warning once per process (a future mpv that rejects image seeks must show in the
        journal) and at debug after that."""
        global _redraw_warned
        try:
            if await self.get_property("path") != path:
                log.debug("redraw skipped: mpv is no longer on %s", path)
                return
            await self.command("seek", 0, "absolute")
        except (MpvError, OSError) as error:  # TimeoutError is an OSError
            level = logging.DEBUG if _redraw_warned else logging.WARNING
            _redraw_warned = True
            log.log(level, "redraw failed: %s", error)

    async def stop(self) -> None:
        self._reading.cancel()
        self._writer.close()
        await _kill(self.process)
        self.closed.set()

    async def _read(self, reader: asyncio.StreamReader) -> None:
        try:
            while line := await reader.readline():
                self._dispatch(line)
        except (OSError, ValueError) as error:  # ValueError: a line over the read limit
            log.warning("mpv IPC failed: %s", error)
        finally:
            self.closed.set()
            for future in self._pending.values():
                if not future.done():
                    future.set_exception(MpvError("mpv is gone"))

    def _dispatch(self, line: bytes) -> None:
        try:
            message = json.loads(line)
        except ValueError:
            log.warning("mpv sent a line that is not JSON")
            return
        if not isinstance(message, dict):
            return
        if "request_id" not in message:
            if self.on_event is not None and message.get("event") in PLAYBACK_EVENTS:
                self.on_event(message)
            return
        future = self._pending.get(message["request_id"])
        if future is None or future.done():
            return
        if message.get("error") == "success":
            future.set_result(message.get("data"))
        else:
            future.set_exception(MpvError(str(message.get("error"))))


async def _kill(process: asyncio.subprocess.Process) -> None:
    if process.returncode is None:
        with contextlib.suppress(ProcessLookupError):
            process.terminate()
        try:
            await asyncio.wait_for(process.wait(), 2)
        except TimeoutError:
            with contextlib.suppress(ProcessLookupError):
                process.kill()
            await process.wait()


def read_board_model() -> str:
    """The device-tree model, e.g. `Raspberry Pi 4 Model B Rev 1.5`."""
    try:
        return Path("/proc/device-tree/model").read_text().rstrip("\0")
    except OSError:
        raise MpvError("not a Raspberry Pi (no /proc/device-tree/model)") from None
