"""The renderer's supervisor (player-spec.md §7.1, §7.5).

One asyncio loop owns mpv: it starts it, shows what the agent asks for, respawns mpv the moment
its IPC connection drops, and every second sends systemd `WATCHDOG=1` if mpv answered and shows
the expected screen. The agent link runs beside it and never blocks the screen.
"""

import argparse
import asyncio
import contextlib
import logging
import os
import signal
import socket
import sys
from collections.abc import Awaitable, Callable
from dataclasses import dataclass
from datetime import UTC, datetime
from importlib import metadata
from pathlib import Path
from typing import Any, NoReturn

from signora_common.fs import atomic_write
from signora_common.ipc import (
    Ack,
    Activate,
    AgentMessage,
    Display,
    Hello,
    RendererMessage,
    ShowBlack,
    ShowIdle,
    ShowPairing,
    Status,
)
from signora_renderer import health, screens
from signora_renderer.agent_link import AgentLink
from signora_renderer.mpv import (
    Mpv,
    MpvError,
    arguments,
    board,
    profile_options,
    read_board_model,
)

log = logging.getLogger("signora_renderer")

_UNKNOWN_DISPLAY = Display(connected=False, width=None, height=None, refresh_hz=None)


@dataclass(frozen=True)
class _Screen:
    name: str  # the PNG's name in screens/ and the `status` state
    key: object  # what the PNG shows: a new key means a new render
    render: Callable[[], screens.Rendered]


@dataclass(frozen=True)
class _MpvClosed:
    mpv: Mpv


class Controller:
    def __init__(
        self,
        *,
        screens_dir: Path,
        start_mpv: Callable[[], Awaitable[Mpv]],
        link: AgentLink,
        notify: Callable[[str], None],
        hostname: str,
        version: str,
        now: Callable[[], datetime] = lambda: datetime.now(UTC),
    ) -> None:
        self._screens = screens_dir
        self._start_mpv = start_mpv
        self._link = link
        self._notify = notify
        self._hostname = hostname
        self._version = version
        self._now = now
        self._inbox: asyncio.Queue[AgentMessage | _MpvClosed] = asyncio.Queue()
        # Nothing to play yet: black until the agent asks for pairing or idle (§7.5 step 2).
        self._request: ShowPairing | ShowIdle | ShowBlack = ShowBlack()
        self._rendered: dict[str, object] = {}
        self._loaded: Path | None = None
        self._mpv: Mpv | None = None
        self._mpv_version = ""
        self._watcher: asyncio.Task[None] | None = None
        self._status = Status(
            state="black", manifest_hash=None, item_id=None, display=_UNKNOWN_DISPLAY
        )
        self._status_sent_at = float("-inf")

    def receive(self, message: AgentMessage) -> None:
        self._inbox.put_nowait(message)

    def greeting(self) -> list[RendererMessage]:
        hello = Hello(
            renderer_version=self._version, mpv_version=self._mpv_version, pid=os.getpid()
        )
        self._status_sent_at = asyncio.get_running_loop().time()
        return [hello, self._status]

    async def run(self) -> NoReturn:
        loop = asyncio.get_running_loop()
        self._screens.mkdir(parents=True, exist_ok=True)
        link: asyncio.Task[NoReturn] | None = None
        try:
            await self._spawn()
            self._notify("READY=1")
            link = asyncio.create_task(self._link.run(self.receive, self.greeting))
            next_tick = loop.time()
            while True:
                if loop.time() >= next_tick:
                    await self._tick()
                    next_tick = loop.time() + health.INTERVAL
                    continue
                try:
                    item = await asyncio.wait_for(self._inbox.get(), next_tick - loop.time())
                except TimeoutError:
                    continue
                if isinstance(item, _MpvClosed):
                    if item.mpv is self._mpv:
                        await self._respawn()
                else:
                    self._handle(item)
                    await self._show()
        finally:
            if link is not None:
                link.cancel()
            if self._mpv is not None:
                await self._mpv.stop()

    def _handle(self, message: AgentMessage) -> None:
        match message:
            case ShowPairing() | ShowIdle() | ShowBlack():
                self._request = message
            case Activate():
                log.warning("ignored activate: this renderer does not play deployments yet")
            case Ack():
                pass  # no proof-of-play events are queued before deployments play

    async def _spawn(self) -> None:
        mpv = await self._start_mpv()
        self._mpv = mpv
        self._loaded = None
        version = await mpv.get_property("mpv-version")
        self._mpv_version = str(version or "unknown").removeprefix("mpv ").removeprefix("v")[:100]
        self._watcher = asyncio.create_task(self._watch(mpv))
        await self._show()

    async def _watch(self, mpv: Mpv) -> None:
        await mpv.closed.wait()
        self._inbox.put_nowait(_MpvClosed(mpv))

    async def _respawn(self) -> None:
        assert self._mpv is not None
        log.warning("mpv is gone (exit status %s); starting it again", self._mpv.process.returncode)
        await self._mpv.stop()
        await self._spawn()

    def _screen(self) -> _Screen:
        hostname, version = self._hostname, self._version
        match self._request:
            case ShowPairing() as pairing:
                minutes = screens.minutes_left(pairing.expires_at, self._now())
                return _Screen(
                    "pairing",
                    (pairing, minutes),
                    lambda: screens.render_pairing(pairing, minutes, hostname, version),
                )
            case ShowIdle() as idle:
                return _Screen(
                    "idle",
                    idle,
                    lambda: screens.render_idle(idle.device_name, hostname, version, idle.rotation),
                )
            case ShowBlack():
                return _Screen("black", "black", screens.render_black)

    async def _show(self) -> None:
        """Renders the requested screen if its content changed, and loads it if it is not the
        one on screen. A failure is retried on the next tick."""
        assert self._mpv is not None
        screen = self._screen()
        path = self._screens / f"{screen.name}.png"
        try:
            if self._rendered.get(screen.name) != screen.key or not path.exists():
                self._rendered.pop(screen.name, None)
                await asyncio.to_thread(_write_png, path, screen.render)
                self._rendered[screen.name] = screen.key
                self._loaded = None
            if self._loaded != path:
                await self._mpv.command("loadfile", str(path), "replace")
                self._loaded = path
        except (OSError, MpvError, TimeoutError) as error:
            log.warning("could not show the %s screen: %s", screen.name, error)

    async def _tick(self) -> None:
        assert self._mpv is not None
        await self._show()
        names = ("path", "vo-configured", "display-width", "display-height", "display-fps")
        try:
            values: list[Any] = await asyncio.wait_for(
                asyncio.gather(*(self._mpv.get_property(name) for name in names)), health.INTERVAL
            )
        except (MpvError, TimeoutError):
            return  # no answer: no watchdog ping, and nothing new to report
        playing, vo_configured, width, height, fps = values
        if health.watchdog_ok(
            answered=True, playing=playing, vo_configured=vo_configured, loaded=self._loaded
        ):
            self._notify("WATCHDOG=1")
        state = self._screen().name
        status = Status(
            state=state,  # type: ignore[arg-type]  # a screen name is a state
            manifest_hash=None,
            item_id=None,
            display=health.display(width, height, fps),
        )
        now = asyncio.get_running_loop().time()
        if status != self._status or now - self._status_sent_at >= health.STATUS_INTERVAL:
            self._status = status
            self._status_sent_at = now
            self._link.send(status)


def _write_png(path: Path, render: Callable[[], screens.Rendered]) -> None:
    atomic_write(path, render().png())


def sd_notify(state: str) -> None:
    """Tells systemd `state` (READY=1, WATCHDOG=1) when it runs us as a Type=notify service."""
    address = os.environ.get("NOTIFY_SOCKET")
    if not address:
        return
    if address.startswith("@"):
        address = "\0" + address[1:]
    try:
        with socket.socket(socket.AF_UNIX, socket.SOCK_DGRAM | socket.SOCK_CLOEXEC) as sock:
            sock.sendto(state.encode(), address)
    except OSError as error:
        log.warning("sd_notify failed: %s", error)


def main(argv: list[str] | None = None) -> None:
    parser = argparse.ArgumentParser(prog="signora-renderer", description=__doc__)
    parser.add_argument(
        "--windowed",
        action="store_true",
        help="development: mpv in a desktop window instead of on HDMI-A-1 through KMS/DRM",
    )
    parser.add_argument("--data-dir", type=Path, default=Path("/var/lib/signora"))
    parser.add_argument("--run-dir", type=Path, default=Path("/run/signora"))
    args = parser.parse_args(argv)
    logging.basicConfig(level=logging.INFO, format="%(levelname)s %(name)s: %(message)s")
    try:
        asyncio.run(_run(args.windowed, args.data_dir, args.run_dir))
    except MpvError as error:
        log.error("%s", error)
        sys.exit(1)
    except (KeyboardInterrupt, asyncio.CancelledError):
        pass


async def _run(windowed: bool, data_dir: Path, run_dir: Path) -> None:
    profile = None if windowed else profile_options(board(read_board_model()))
    run_dir.mkdir(parents=True, exist_ok=True)
    mpv_socket = run_dir / "mpv.sock"
    controller = Controller(
        screens_dir=data_dir / "screens",
        start_mpv=lambda: Mpv.start(arguments(mpv_socket, profile), mpv_socket),
        link=AgentLink(run_dir / "agent.sock"),
        notify=sd_notify,
        hostname=socket.gethostname(),
        version=metadata.version("signora-renderer"),
    )
    task = asyncio.current_task()
    assert task is not None
    for signum in (signal.SIGTERM, signal.SIGINT):
        asyncio.get_running_loop().add_signal_handler(signum, task.cancel)
    with contextlib.suppress(asyncio.CancelledError):
        await controller.run()
