"""The renderer's supervisor (player-spec.md §7.1, §7.5).

One asyncio loop owns mpv: it starts it, plays the active deployment (`playback.py`) or shows the
screen the agent asks for, respawns mpv the moment its IPC connection drops, and every second sends
systemd `WATCHDOG=1` if mpv answered and shows what is expected. The agent link runs beside it and
never blocks the screen.
"""

import argparse
import asyncio
import contextlib
import logging
import os
import signal
import socket
import sys
import time
from collections.abc import Awaitable, Callable, Coroutine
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
    ShowPairingUnavailable,
    Status,
)
from signora_common.systemd import sd_notify
from signora_renderer import health, screens
from signora_renderer.agent_link import AgentLink
from signora_renderer.mpv import (
    SCRIPT_OPTIONS,
    Mpv,
    MpvError,
    arguments,
    board,
    profile_options,
    read_board_model,
    supported,
)
from signora_renderer.playback import Event, Playback

log = logging.getLogger("signora_renderer")

_UNKNOWN_DISPLAY = Display(connected=False, width=None, height=None, refresh_hz=None)

# Respawn attempts back off up to this delay; the watchdog is withheld meanwhile, so systemd
# restarts the whole renderer if mpv does not come back within WatchdogSec.
RESPAWN_MAX_DELAY = 2.0
# A screen is rewritten under the same name (atomic_write: a new inode), and reloaded with
# `loadfile <path> replace`. It plays no video frames, so it needs the redraw after
# `playback-restart` (#177). `prefetch-playlist=no` is kept for it: with the global
# `--prefetch-playlist=yes` and `--loop-playlist=inf` mpv would open the single entry's path
# again for the next pass, which for a replaced file is never wanted.
SCREEN_OPTIONS = "prefetch-playlist=no"
RESEND_BATCH = 100  # unacknowledged events written per round when the agent connects


class Fatal(Exception):
    """The renderer cannot go on; systemd restarts it."""


# The standby screen keeps its wire name: `show_black` and status `black` (player-spec.md §7.4).
_STATE = {"standby": "black"}


@dataclass(frozen=True)
class _Screen:
    name: str  # the PNG's name in screens/; the `status` state is _STATE.get(name, name)
    key: object  # what the PNG shows: a new key means a new render
    render: Callable[[], screens.Rendered]


@dataclass(frozen=True)
class _MpvClosed:
    mpv: Mpv


@dataclass(frozen=True)
class _MpvEvent:
    mpv: Mpv
    event: Event


@dataclass(frozen=True)
class _LinkEnded:
    error: BaseException | None


class Controller:
    def __init__(
        self,
        *,
        data_dir: Path,
        start_mpv: Callable[[], Awaitable[Mpv]],
        link: AgentLink,
        notify: Callable[[str], None],
        hostname: str,
        version: str,
        now: Callable[[], datetime] = lambda: datetime.now(UTC),
        monotonic: Callable[[], float] = time.monotonic,
        probe_clock: Callable[[], Awaitable[bool]] = health.clock_synced,
    ) -> None:
        self._screens = data_dir / "screens"
        self._start_mpv = start_mpv
        self._link = link
        self._notify = notify
        self._hostname = hostname
        self._version = version
        self._now = now
        self._monotonic = monotonic
        self._probe_clock = probe_clock
        self._clock_synced = False  # until the first probe says otherwise
        self._playback = Playback(
            data_dir=data_dir,
            send=link.send,
            now=now,
            monotonic=monotonic,
            clock_synced=lambda: self._clock_synced,
        )
        self._resend_task: asyncio.Task[None] | None = None
        self._display = _UNKNOWN_DISPLAY
        self._inbox: asyncio.Queue[AgentMessage | _MpvClosed | _MpvEvent | _LinkEnded] = (
            asyncio.Queue()
        )
        # Nothing to play yet: standby until the agent asks for pairing or idle (§7.5 step 2).
        self._request: ShowPairing | ShowPairingUnavailable | ShowIdle | ShowBlack = ShowBlack()
        self._standby_rotation = 0  # the standby screen follows the last show_idle
        self._rendered: dict[str, object] = {}  # screen name → key of the PNG on disk
        self._redraw_entry: int | None = None  # the screen's playlist entry, until it is redrawn
        self._redraw_ready = False  # that entry has started: its `playback-restart` is next
        self._shown: tuple[str, object] | None = None  # (name, key) mpv was last told to load
        self._loaded: Path | None = None  # that PNG's path
        self._stale_since: float | None = None  # when the screen on show stopped matching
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
        if self._resend_task is not None:
            self._resend_task.cancel()
        self._resend_task = asyncio.create_task(self._resend())
        greeting: list[RendererMessage] = [hello, self._status]
        # An agent that restarted has not seen the item on screen start.
        if (started := self._playback.current_start()) is not None:
            greeting.append(started)
        return greeting

    async def _resend(self) -> None:
        """Sends the events the agent has not acknowledged, in batches the link can hold."""
        done: set[object] = set()
        while self._link.connected:
            batch = [e for e in self._playback.unacked() if e.id not in done][:RESEND_BATCH]
            if not batch:
                return
            for event in batch:
                self._link.send(event)
                done.add(event.id)
            try:
                await self._link.drain()
            except (ConnectionError, OSError):
                return  # the next connection starts over

    async def run(self) -> NoReturn:
        loop = asyncio.get_running_loop()
        self._screens.mkdir(parents=True, exist_ok=True)
        link: asyncio.Task[NoReturn] | None = None
        clock = asyncio.create_task(self._watch_clock())
        try:
            await self._spawn()
            self._notify("READY=1")
            link = asyncio.create_task(self._link.run(self.receive, self.greeting))
            link.add_done_callback(self._link_done)
            next_tick = loop.time()
            while True:
                if loop.time() >= next_tick:
                    await self._tick()
                    next_tick = loop.time() + health.INTERVAL
                    continue
                due = self._playback.due()
                if due is not None and self._monotonic() >= due:
                    await self._guarded(self._playback.settle())
                    await self._show()
                    self._report(loop.time())
                    continue
                wait = next_tick - loop.time()
                if due is not None:
                    wait = min(wait, due - self._monotonic())
                try:
                    item = await asyncio.wait_for(self._inbox.get(), max(wait, 0.0))
                except TimeoutError:
                    continue
                match item:
                    case _MpvClosed(mpv) if mpv is self._mpv:
                        await self._respawn()
                    case _MpvClosed():
                        pass  # an mpv already replaced
                    case _MpvEvent(mpv, event):
                        if mpv is self._mpv:
                            await self._guarded(self._playback.on_event(event))
                            await self._redraw_screen(event)
                            await self._show()
                            self._report(loop.time())
                    case _LinkEnded(error):
                        raise Fatal(f"the agent link stopped: {error!r}")
                    case _:
                        await self._handle(item)
                        await self._show()
                        self._report(loop.time())
        finally:
            clock.cancel()
            if self._resend_task is not None:
                self._resend_task.cancel()
            if link is not None:
                link.remove_done_callback(self._link_done)
                # The item on screen ends as `interrupted`; give the agent a moment to read it.
                self._playback.shutdown()
                with contextlib.suppress(ConnectionError, OSError, TimeoutError):
                    await asyncio.wait_for(self._link.drain(), 1.0)
                link.cancel()
            if self._mpv is not None:
                await self._mpv.stop()

    async def _watch_clock(self) -> None:
        while True:
            self._clock_synced = await self._probe_clock()
            await asyncio.sleep(health.CLOCK_PROBE_INTERVAL)

    async def _guarded(self, work: Coroutine[Any, Any, None]) -> None:
        """Runs a playback step. An mpv that fails a command is repaired on the next tick (or
        respawned, when it is gone); the controller itself keeps running."""
        try:
            await work
        except (MpvError, TimeoutError, OSError) as error:
            log.warning("playback: %s", error or type(error).__name__)
            self._playback.broken = True
        if self._playback.owns_screen:
            self._shown = self._loaded = None  # mpv shows content, not one of the screens

    def _link_done(self, task: asyncio.Task[NoReturn]) -> None:
        # The link reconnects forever and catches every error, so ending is a bug.
        error = None if task.cancelled() else task.exception()
        log.critical("the agent link stopped", exc_info=error)
        self._inbox.put_nowait(_LinkEnded(error))

    async def _handle(self, message: AgentMessage) -> None:
        match message:
            case ShowIdle():
                # Sent at every check-in, also while content plays: it only sets the screen for
                # when nothing does.
                self._request = message
                self._standby_rotation = message.rotation
            case ShowPairing() | ShowPairingUnavailable() | ShowBlack():
                # The device has no content any more (pairing again, wiped): stop playing.
                self._request = message
                if not isinstance(message, ShowBlack):
                    self._standby_rotation = 0  # a new claim has its own rotation
                self._playback.stop()
            case Activate(manifest_hash=manifest_hash):
                await self._guarded(self._playback.activate(manifest_hash))
            case Ack(event_ids=event_ids):
                self._playback.ack(event_ids)

    async def _spawn(self) -> None:
        mpv = await self._start_mpv()
        try:
            version = await mpv.get_property("mpv-version")
        except BaseException:
            await mpv.stop()
            raise
        self._mpv = mpv
        self._shown = self._loaded = None
        self._redraw_entry, self._redraw_ready = None, False
        self._mpv_version = str(version or "unknown").removeprefix("mpv ").removeprefix("v")[:100]
        self._watcher = asyncio.create_task(self._watch(mpv))

        def on_event(message: dict[str, Any]) -> None:
            name = message.get("event")
            if isinstance(name, str):
                event = Event(name, message, self._now(), self._monotonic())
                self._inbox.put_nowait(_MpvEvent(mpv, event))

        mpv.on_event = on_event
        await self._guarded(self._playback.attach(mpv))
        await self._show()

    async def _watch(self, mpv: Mpv) -> None:
        await mpv.closed.wait()
        self._inbox.put_nowait(_MpvClosed(mpv))

    async def _respawn(self) -> None:
        """Starts mpv again at once, and keeps trying with a short backoff while it fails."""
        assert self._mpv is not None
        log.warning("mpv is gone (exit status %s); starting it again", self._mpv.process.returncode)
        self._playback.mpv_lost()
        await self._mpv.stop()
        delay = 0.1
        while True:
            try:
                await self._spawn()
                return
            except Exception as error:
                log.error("could not start mpv (%s); retrying in %.1f s", error, delay)
            await asyncio.sleep(delay)
            delay = min(delay * 2, RESPAWN_MAX_DELAY)

    def _screen(self) -> _Screen:
        hostname, version = self._hostname, self._version
        rotation = self._standby_rotation
        standby = _Screen(
            "standby", ("standby", rotation), lambda: screens.render_standby(rotation)
        )
        if self._playback.mode == "fallback_black":  # nothing plays and there is no fallback image
            return standby
        match self._request:
            case ShowPairing() as pairing:
                minutes = screens.minutes_left(pairing.expires_at, self._now())
                return _Screen(
                    "pairing",
                    (pairing, minutes),
                    lambda: screens.render_pairing(pairing, minutes, hostname, version),
                )
            case ShowPairingUnavailable() as unavailable:
                minutes = screens.retry_minutes(unavailable.retry_at, self._now())
                # A pairing screen too: its state is `pairing`, and it replaces pairing.png.
                return _Screen(
                    "pairing",
                    (unavailable, minutes),
                    lambda: screens.render_pairing_unavailable(
                        unavailable, minutes, hostname, version
                    ),
                )
            case ShowIdle() as idle:
                return _Screen(
                    "idle",
                    idle,
                    lambda: screens.render_idle(
                        idle.device_name, idle.network, hostname, version, idle.rotation
                    ),
                )
            case ShowBlack():
                return standby

    async def _redraw_screen(self, event: Event) -> None:
        """Once per screen load: the `seek` that makes mpv draw the still image (#177). Only the
        screen's own entry counts, not the events of a file loaded before it."""
        if self._redraw_entry is None:
            return
        if event.name == "start-file":
            self._redraw_ready = event.data.get("playlist_entry_id") == self._redraw_entry
        elif event.name == "playback-restart" and self._redraw_ready:
            self._redraw_entry, self._redraw_ready = None, False
            if self._mpv is not None and self._loaded is not None:
                await self._mpv.redraw(str(self._loaded))

    async def _show(self) -> None:
        """Renders the requested screen if its content changed, and loads it if it was
        re-rendered or another screen is shown. A failure is retried on the next tick."""
        assert self._mpv is not None
        if self._playback.owns_screen:
            self._shown = self._loaded = None  # mpv shows content, not one of the screens
            self._redraw_entry = None
            return
        screen = self._screen()
        path = self._screens / f"{screen.name}.png"
        try:
            if self._rendered.get(screen.name) != screen.key or not path.exists():
                self._rendered.pop(screen.name, None)
                await asyncio.to_thread(_write_png, path, screen.render)
                self._rendered[screen.name] = screen.key
            if self._shown != (screen.name, screen.key):
                reply = await self._mpv.command(
                    "loadfile", str(path), "replace", -1, SCREEN_OPTIONS
                )
                entry = reply.get("playlist_entry_id") if isinstance(reply, dict) else None
                self._redraw_entry = entry if type(entry) is int else None
                self._redraw_ready = False
                self._shown, self._loaded = (screen.name, screen.key), path
        except (OSError, MpvError) as error:  # TimeoutError is an OSError
            log.warning("could not show the %s screen: %s", screen.name, error)

    def _up_to_date(self, now: float) -> bool:
        """Whether the screen on show is the one requested, allowing STALE_GRACE for a change
        to land. Past that, the watchdog is withheld and systemd restarts the renderer."""
        screen = self._screen()
        if self._playback.owns_screen or self._shown == (screen.name, screen.key):
            self._stale_since = None
            return True
        if self._stale_since is None:
            self._stale_since = now
        return now - self._stale_since < health.STALE_GRACE

    def _resend_stale(self) -> None:
        """Events the agent left unacknowledged for a minute go out again (the agent ignores
        what it stored already), a batch per tick."""
        if self._link.connected:
            for event in self._playback.stale_unacked(RESEND_BATCH):
                self._link.send(event)

    async def _tick(self) -> None:
        assert self._mpv is not None
        self._resend_stale()
        await self._guarded(self._playback.tick())
        await self._show()
        names = (
            "path",
            "vo-configured",
            "display-width",
            "display-height",
            "display-fps",
            "time-pos",
        )
        try:
            values: list[Any] = await asyncio.wait_for(
                asyncio.gather(*(self._mpv.get_property(name) for name in names)), health.INTERVAL
            )
        except (MpvError, TimeoutError):
            return  # no answer: no watchdog ping, and nothing new to report
        playing, vo_configured, width, height, fps, position = values
        now = asyncio.get_running_loop().time()
        self._display = health.display(width, height, fps)
        up_to_date = self._up_to_date(now)
        if self._playback.owns_screen:
            watched = self._playback.watched_path()
            loaded = Path(watched) if watched is not None else None
            up_to_date = up_to_date and not self._playback.stalled(position)
        else:
            loaded = self._loaded
        if up_to_date and health.watchdog_ok(
            answered=True,
            playing=playing,
            vo_configured=vo_configured,
            loaded=loaded,
            loading=self._playback.owns_screen and self._playback.loading(),
        ):
            self._notify("WATCHDOG=1")
        self._report(now)

    def _report(self, now: float) -> None:
        """Sends `status` when it changed, and at least every STATUS_INTERVAL."""
        fields = self._playback.status()
        if fields is None and self._playback.owns_screen:
            # An item is loading: what the last status said stays true until it is on screen.
            fields = (self._status.state, self._status.manifest_hash, self._status.item_id)
        if fields is None:
            # What is on screen, not what was asked for.
            name = self._shown[0] if self._shown is not None else "standby"
            fields = (_STATE.get(name, name), None, None)
        state, manifest_hash, item_id = fields
        status = Status(
            state=state,  # type: ignore[arg-type]  # a screen name is a state
            manifest_hash=manifest_hash,
            item_id=item_id,
            display=self._display,
        )
        if status != self._status or now - self._status_sent_at >= health.STATUS_INTERVAL:
            self._status = status
            self._status_sent_at = now
            self._link.send(status)


def _write_png(path: Path, render: Callable[[], screens.Rendered]) -> None:
    atomic_write(path, render().png())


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
    except (MpvError, OSError, Fatal) as error:
        # A missing or unstartable mpv, an unknown board, an unwritable screens/ directory.
        log.error("%s", error)
        sys.exit(1)
    except (KeyboardInterrupt, asyncio.CancelledError):
        pass


async def _run(windowed: bool, data_dir: Path, run_dir: Path) -> None:
    data_dir = data_dir.absolute()  # mpv gets absolute media paths
    profile = None if windowed else profile_options(board(read_board_model()))
    run_dir.mkdir(parents=True, exist_ok=True)
    mpv_socket = run_dir / "mpv.sock"
    scripts = await asyncio.to_thread(supported, SCRIPT_OPTIONS)
    controller = Controller(
        data_dir=data_dir,
        start_mpv=lambda: Mpv.start(arguments(mpv_socket, profile, scripts), mpv_socket),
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
