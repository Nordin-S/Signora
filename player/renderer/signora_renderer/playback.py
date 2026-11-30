"""Playing the active deployment (player-spec.md §7.3; sync-protocol.md §8.2, §11).

`Playback` turns a deployment into mpv's playlist and follows mpv's `start-file`, `file-loaded` and
`end-file` events. It reports to the agent: `activated` when the first item of a requested
deployment is on screen, `play_started` and `play_ended` for every item, `item_error` for a file
that does not play. It never touches the network: the files are in the cache, found by checksum.

The controller calls it from its single loop, so none of these methods runs concurrently with
another. mpv's replies and events arrive in order, and an event is handled only after the command
that registered its playlist entry has returned.
"""

import asyncio
import logging
import os
import re
import time
from collections.abc import Callable
from dataclasses import dataclass
from datetime import datetime, timedelta
from pathlib import Path
from typing import Any, Literal
from uuid import UUID

from signora_common.ipc import (
    Activated,
    ActivationFailed,
    ItemError,
    PlayEnded,
    PlayStarted,
    RendererMessage,
)
from signora_common.manifest import Item
from signora_renderer.mpv import Mpv, MpvError
from signora_renderer.playlist import (
    FALLBACK_OPTIONS,
    Deployment,
    DeploymentError,
    first_valid,
    loadfile_commands,
    read_deployment,
)

log = logging.getLogger(__name__)

FALLBACK_RETRY = 300.0  # the fallback screen retries the playlist this often (§7.3)
VIDEO_STALL = 10.0  # a video whose time does not advance for this long is stalled (§7.5)
MAX_UNACKED = 10_000  # play_ended events kept for the agent (§8)
RESEND_AFTER = 60.0  # an event still unacknowledged this long is sent again, at most this often
LOAD_TIMEOUT = 5.0  # a `loadfile` of a large playlist is answered well within this
# An item is on screen, not merely loaded, once it has played without an error for IMAGE_SETTLE
# seconds (an image) or its `time-pos` passed VIDEO_MIN_POSITION (a video, polled every
# VIDEO_POLL seconds). mpv reports `file-loaded` for a corrupt file and its `end-file` error
# follows within moments (a corrupt video: seconds); a file that is not on screen by
# ITEM_LOAD_TIMEOUT counts as failed (§7.3).
IMAGE_SETTLE = 0.5
VIDEO_POLL = 0.25
VIDEO_MIN_POSITION = 0.3
ITEM_LOAD_TIMEOUT = 10.0
IDLE_CONFIRMATIONS = 2  # consecutive ticks mpv must be idle with items expected before it counts

Mode = Literal["off", "items", "fallback_image", "fallback_black"]

_CONTROLS = re.compile(r"[\x00-\x1f\x7f-\x9f]")


def uuid7() -> UUID:
    """A UUIDv7 (RFC 9562): 48 bits of Unix milliseconds, then random bits. Python 3.14 has one;
    the player is pinned to 3.13."""
    millis = time.time_ns() // 1_000_000 & (1 << 48) - 1
    random = int.from_bytes(os.urandom(10))
    value = millis << 80 | 0x7 << 76 | (random >> 68) << 64 | 0b10 << 62 | random & (1 << 62) - 1
    return UUID(int=value)


@dataclass(frozen=True)
class Event:
    """One mpv event, stamped when it was read."""

    name: str
    data: dict[str, Any]
    wall: datetime
    mono: float


@dataclass(frozen=True)
class _Entry:
    deployment: Deployment
    item: Item | None  # None: the fallback image
    path: str


@dataclass
class _Play:
    """The entry mpv is playing."""

    event_id: UUID
    entry_id: int
    entry: _Entry
    started_at: datetime
    started_mono: float
    clock_synced: bool
    loaded: bool = False  # mpv sent `file-loaded` (not yet proof that it is on screen)
    next_check: float = 0.0  # when to look whether it is on screen (monotonic)
    redrawn: bool = False  # a still image: the redraw after its `playback-restart` was sent
    confirmed: bool = False  # it is on screen: it played without an error long enough
    last_position: object = None
    last_progress: float = 0.0


def _text(value: object, limit: int) -> str | None:
    """`value` as one line without control characters, at most `limit` characters."""
    if not isinstance(value, str) or not value:
        return None
    return _CONTROLS.sub(" ", value)[:limit]


class Playback:
    def __init__(
        self,
        *,
        data_dir: Path,
        send: Callable[[RendererMessage], None],
        now: Callable[[], datetime],
        monotonic: Callable[[], float],
        clock_synced: Callable[[], bool],
    ) -> None:
        self._data_dir = data_dir
        self._send = send
        self._now = now
        self._monotonic = monotonic
        self._clock_synced = clock_synced
        self.mode: Mode = "off"
        self.broken = False  # an mpv command failed halfway: the next tick plays again
        self._mpv: Mpv | None = None
        self._current: Deployment | None = None  # on screen (or in the fallback)
        self._pending: Deployment | None = None  # queued, no item on screen yet
        self._awaiting: str | None = None  # a hash the agent asked for and has no answer to yet
        self._resume: Deployment | None = None  # what to play again after an mpv restart
        # No content any more (pairing again, wiped): nothing from disk plays until an
        # `activate` succeeds, not even after an mpv restart.
        self._stopped = False
        self._entries: dict[int, _Entry] = {}  # playlist_entry_id → what it plays
        self._stale: int | None = None  # the entry of the old deployment that is finishing
        self._playing: _Play | None = None
        self._streak = 0  # consecutive failed items of the newest deployment
        self._good: set[str] = set()  # checksums that were on screen in this deployment
        self._gap_since: float | None = None  # when no item was playing and none was expected
        self._idle_ticks = 0  # consecutive ticks mpv was idle while items were expected
        self._fallback_since = 0.0
        self._unacked: dict[UUID, PlayEnded] = {}
        self._sent_at: dict[UUID, float] = {}  # event id → when it was last sent (monotonic)

    # What the controller needs to know

    @property
    def owns_screen(self) -> bool:
        """mpv shows an item or the fallback image, not one of the controller's screens."""
        return self.mode in ("items", "fallback_image")

    def status(self) -> tuple[str, str | None, UUID | None] | None:
        """`(state, manifestHash, itemId)` for `status`, or None while nothing new is on screen."""
        play = self._playing
        if self.mode == "items" and play and play.confirmed and play.entry.item is not None:
            return "playing", play.entry.deployment.hash, play.entry.item.id
        if self.mode == "fallback_image" and self._current is not None:
            return "fallback", self._current.hash, None
        if self.mode == "fallback_black":
            return "fallback", None, None
        return None

    def watched_path(self) -> str | None:
        """The file mpv should have open (for the watchdog), if one is known."""
        if self.mode == "fallback_image" and self._current and self._current.fallback:
            return str(self._current.fallback)
        if self.mode == "items" and self._playing and self._playing.confirmed:
            return self._playing.entry.path
        return None

    def loading(self) -> bool:
        """Whether an item is on its way to the screen and has time left (for the watchdog: mpv
        answers IPC, and a slow load of a corrupt file is not a hang). Bounded by
        ITEM_LOAD_TIMEOUT, after which the item fails or the watchdog is withheld."""
        if self.mode != "items":
            self._gap_since = None
            return False
        now = self._monotonic()
        play = self._playing
        if play is None:
            if self._gap_since is None:
                self._gap_since = now
            return now - self._gap_since <= ITEM_LOAD_TIMEOUT
        self._gap_since = None
        if play.entry.item is None or play.confirmed:
            return False
        return now - play.started_mono <= ITEM_LOAD_TIMEOUT

    def due(self) -> float | None:
        """When `settle` has to run next (monotonic), or None when no item is waiting to be
        on screen."""
        play = self._playing
        if self.mode != "items" or play is None or play.entry.item is None or play.confirmed:
            return None
        timeout_at = play.started_mono + ITEM_LOAD_TIMEOUT
        return min(timeout_at, play.next_check) if play.loaded else timeout_at

    async def settle(self) -> None:
        """Called when `due()` has passed: confirms the item on screen, or fails it when it was
        not on screen in time and moves mpv on."""
        play = self._playing
        due = self.due()
        if play is None or due is None or self._monotonic() < due:
            return
        now = self._monotonic()
        if now >= play.started_mono + ITEM_LOAD_TIMEOUT:
            log.warning("an item did not come on screen within %d s", ITEM_LOAD_TIMEOUT)
            self._playing = None
            await self._item_failed(play, "load timeout", now, skip=True)
            return
        item = play.entry.item
        assert item is not None
        if item.type == "image":
            self._confirm(play)
            return
        assert self._mpv is not None
        play.next_check = now + VIDEO_POLL  # also when the poll below fails or mpv is gone
        try:
            position = await self._mpv.get_property("time-pos")
        except (MpvError, TimeoutError):
            return  # inconclusive: ask again; a dead mpv is handled by the controller
        if self._playing is not play:
            return  # the item ended while mpv answered
        if isinstance(position, int | float) and position >= VIDEO_MIN_POSITION:
            self._confirm(play)

    def stalled(self, position: object) -> bool:
        """Whether the video on screen stopped advancing (`position` is mpv's `time-pos`)."""
        play = self._playing
        if play is None or not play.confirmed or play.entry.item is None:
            return False
        if play.entry.item.type != "video":
            return False
        if position != play.last_position:
            play.last_position = position
            play.last_progress = self._monotonic()
        return self._monotonic() - play.last_progress > VIDEO_STALL

    def unacked(self) -> list[PlayEnded]:
        return list(self._unacked.values())

    def stale_unacked(self, limit: int) -> list[PlayEnded]:
        """Up to `limit` events the agent has not acknowledged for `RESEND_AFTER` seconds since
        they were last sent, marked as sent now: the agent may have failed to store them (a full
        disk) or have no database yet, and it only asks again when it reconnects."""
        now = self._monotonic()
        due = [
            event
            for event in self._unacked.values()
            if now - self._sent_at.get(event.id, float("-inf")) >= RESEND_AFTER
        ][:limit]
        for event in due:
            self._sent_at[event.id] = now
        return due

    def current_start(self) -> PlayStarted | None:
        """The `play_started` of the item on screen, for an agent that connects after it."""
        play = self._playing
        if play is None or play.entry.item is None:
            return None
        return PlayStarted(
            event_id=play.event_id, item_id=play.entry.item.id, started_at=play.started_at
        )

    def ack(self, event_ids: list[UUID]) -> None:
        for event_id in event_ids:
            self._unacked.pop(event_id, None)
            self._sent_at.pop(event_id, None)

    # mpv's lifecycle

    async def attach(self, mpv: Mpv) -> None:
        """A new mpv is up: play what was playing, else `active`, else `previous` (§7.5 step 2)."""
        self._mpv = mpv
        self.broken = False
        self._entries.clear()
        self._stale = None
        self._playing = None
        self.mode = "off"
        target = self._resume
        self._resume = None
        if target is None and not self._stopped:
            target = await asyncio.to_thread(first_valid, self._data_dir)
        if target is not None:
            await self._begin(target)

    def mpv_lost(self) -> None:
        """mpv exited: the item it played was cut; the deployment starts again at item 0."""
        self._interrupt()
        self._resume = self._pending or self._current
        self._current = self._pending = None
        self._entries.clear()
        self._stale = None
        self._mpv = None
        self.mode = "off"

    def stop(self) -> None:
        """No content to show any more (the device is pairing again or was wiped): the item on
        screen is cut and nothing plays until the next `activate`. The caller loads a screen."""
        self._interrupt()
        self._current = self._pending = self._resume = None
        self._stopped = True
        self._awaiting = None
        self._entries.clear()
        self._stale = None
        self.mode = "off"

    def shutdown(self) -> None:
        """The renderer is stopping: report the item on screen as interrupted."""
        self._interrupt()

    async def tick(self) -> None:
        """Once a second: repair a failed load, and retry the playlist from the fallback."""
        if self._mpv is None:
            return
        target = self._pending or self._current
        if target is None:
            return
        if self.mode == "items" and not self.broken and await self._idle_with_items():
            log.warning("mpv is idle with items expected: every entry failed")
            await self._all_failed(target)
            return
        if self.broken:
            self.broken = False
            await self._begin(target)
        elif (
            self.mode in ("fallback_image", "fallback_black")
            and self._monotonic() - self._fallback_since >= FALLBACK_RETRY
        ):
            log.info("retrying the playlist after %d s on the fallback", FALLBACK_RETRY)
            await self._begin(target)

    async def _idle_with_items(self) -> bool:
        """Whether mpv has been idle for IDLE_CONFIRMATIONS ticks in a row although items are
        expected: it stops looping once every entry of its playlist failed."""
        assert self._mpv is not None
        try:
            idle = self._playing is None and await self._mpv.get_property("idle-active") is True
        except (MpvError, TimeoutError):
            return False  # inconclusive: neither counts nor resets
        if idle:
            self._idle_ticks += 1
        else:
            self._idle_ticks = 0
        if self._idle_ticks < IDLE_CONFIRMATIONS:
            return False
        self._idle_ticks = 0
        return True

    # Activation

    async def activate(self, requested: str) -> None:
        """`activate`: switch to the deployment `active` points at, at the next item boundary."""
        try:
            deployment = await asyncio.to_thread(read_deployment, self._data_dir, "active")
            if deployment.hash != requested:
                raise DeploymentError("active_mismatch")
        except DeploymentError as error:
            log.warning("cannot activate: %s", error.reason)
            self._fail(requested, error.reason)
            if self._mpv is not None and self.mode == "off" and not self._stopped:
                target = await asyncio.to_thread(first_valid, self._data_dir)
                if target is not None:
                    await self._begin(target)
            return
        if self._mpv is None:
            self._fail(requested, "mpv_unavailable")
            return
        if (
            self.mode == "items"
            and self._pending is None
            and self._current is not None
            and self._current.hash == requested
        ):
            self._send(Activated(manifest_hash=requested))  # it is on screen already
            return
        if self._pending is not None and self._pending.hash == requested:
            self._awaiting = requested  # on its way
            return
        self._awaiting = requested
        self._stopped = False
        try:
            if self.mode == "items" and self._current is not None:
                await self._queue(deployment)
            else:
                await self._begin(deployment)
        except (MpvError, TimeoutError, OSError) as error:
            log.warning("could not load the deployment into mpv: %s", error)
            self._fail(requested, "mpv_error")
            self.broken = True

    def _fail(self, manifest_hash: str, reason: str) -> None:
        if self._awaiting == manifest_hash:
            self._awaiting = None
        self._send(ActivationFailed(manifest_hash=manifest_hash, reason=reason))

    def _reset_watch(self) -> None:
        self._gap_since = None
        self._idle_ticks = 0

    async def _begin(self, deployment: Deployment) -> None:
        """Plays `deployment` from its first item now, replacing whatever mpv shows."""
        self._interrupt()
        self._entries.clear()
        self._stale = None
        self._pending, self._current = deployment, None
        self.mode = "items"
        self._reset_watch()
        self._streak = 0
        self._good = set()
        await self._load(deployment, first="replace")

    async def _queue(self, deployment: Deployment) -> None:
        """Queues `deployment` behind the item on screen (decision D12): mpv moves on into it
        when that item ends."""
        mpv = self._mpv
        assert mpv is not None
        await mpv.command("playlist-clear")  # keeps the entry on screen
        # Which entry survived is read after the clear: the item may have ended just before it,
        # and then the survivor is the next old entry. Single properties only: the whole
        # `playlist` of a large deployment would not fit mpv.py's read limit.
        shown = None
        if await mpv.get_property("playlist-count") not in (None, 0):
            shown = await mpv.get_property("playlist/0/id")
        self._entries = {i: e for i, e in self._entries.items() if i == shown}
        self._stale = shown if isinstance(shown, int) else None
        self._pending = deployment
        self._reset_watch()
        self._streak = 0
        self._good = set()
        await self._load(deployment, first="append-play")

    async def _load(self, deployment: Deployment, *, first: str) -> None:
        mpv = self._mpv
        assert mpv is not None
        commands = loadfile_commands(deployment, first=first)
        replies = await asyncio.gather(
            *(mpv.command(*command, timeout=LOAD_TIMEOUT) for command in commands)
        )
        for item, reply in zip(deployment.manifest.items, replies, strict=True):
            entry_id = reply.get("playlist_entry_id") if isinstance(reply, dict) else None
            if type(entry_id) is not int:
                raise MpvError("loadfile did not name its playlist entry")
            self._entries[entry_id] = _Entry(deployment, item, deployment.path(item))

    # mpv events

    async def on_event(self, event: Event) -> None:
        match event.name:
            case "start-file":
                self._started(event)
            case "file-loaded":
                self._file_loaded(event)
            case "playback-restart":
                await self._restarted()
            case "end-file":
                await self._ended(event)

    def _started(self, event: Event) -> None:
        if self._playing is not None:  # an item that ended without an end-file
            self._finish(self._playing, "interrupted", None, event.mono)
            self._playing = None
        entry_id = event.data.get("playlist_entry_id")
        entry = self._entries.get(entry_id) if type(entry_id) is int else None
        if entry is None or type(entry_id) is not int:
            return  # a screen, or an entry of a playlist that was replaced
        self._playing = _Play(
            event_id=uuid7(),
            entry_id=entry_id,
            entry=entry,
            started_at=event.wall,
            started_mono=event.mono,
            clock_synced=self._clock_synced(),
            last_progress=event.mono,
        )
        if entry.item is not None:
            self._send(
                PlayStarted(
                    event_id=self._playing.event_id, item_id=entry.item.id, started_at=event.wall
                )
            )

    def _file_loaded(self, event: Event) -> None:
        play = self._playing
        if play is None or play.loaded:
            return
        play.loaded = True
        play.next_check = event.mono + IMAGE_SETTLE
        play.last_progress = event.mono

    async def _restarted(self) -> None:
        """A still image (an image item or the fallback) is decoded: make mpv draw once more,
        or the TV shows it stale (#177). The `seek` brings its own `playback-restart`,
        which `redrawn` ignores. Videos keep drawing frames and need nothing."""
        play = self._playing
        if play is None or play.redrawn or not play.loaded:
            return
        item = play.entry.item
        if item is not None and item.type != "image":
            return
        play.redrawn = True
        assert self._mpv is not None
        await self._mpv.redraw(play.entry.path)

    def _confirm(self, play: _Play) -> None:
        """The item is on screen: it counts as good, ends the failure streak and, as the first
        item of the requested deployment, activates it (§7.3)."""
        play.confirmed = True
        play.last_progress = self._monotonic()
        item = play.entry.item
        if item is None:
            return
        self._good.add(item.asset.checksum)
        deployment = play.entry.deployment
        if deployment is self._pending:
            self._streak = 0
            self._current, self._pending = deployment, None
            if self._awaiting == deployment.hash:
                self._awaiting = None
                self._send(Activated(manifest_hash=deployment.hash))
        elif deployment is self._current:
            self._streak = 0

    async def _ended(self, event: Event) -> None:
        entry_id = event.data.get("playlist_entry_id")
        reason = event.data.get("reason")
        play = self._playing
        if play is not None and play.entry_id == entry_id:
            self._playing = None
            await self._item_ended(play, reason, event)
        if type(entry_id) is int and entry_id == self._stale:
            self._stale = None
            await self._remove(entry_id)

    async def _item_ended(self, play: _Play, reason: object, event: Event) -> None:
        item = play.entry.item
        if reason == "eof":
            if not play.confirmed and play.loaded:
                self._confirm(play)  # it played to the end: it was on screen
            self._finish(play, "completed", None, event.mono)
            return
        if reason != "error":
            self._finish(play, "interrupted", None, event.mono)
            return
        if item is None:  # the fallback image itself does not open: black instead
            log.warning("the fallback image failed to open")
            self._entries.clear()
            self.mode = "fallback_black"
            return
        await self._item_failed(play, event.data.get("file_error"), event.mono)

    async def _item_failed(
        self, play: _Play, file_error: object, mono: float, *, skip: bool = False
    ) -> None:
        """An item did not play: report it, count it, and go to the fallback when every item of
        the deployment failed in a row. `skip` moves mpv on to the next entry (it has not given
        up on this one by itself)."""
        item = play.entry.item
        assert item is not None
        checksum = item.asset.checksum
        if checksum in self._good:
            code = "suspect_file"  # it was on screen before: the file may have gone bad
        elif file_error != "loading failed":
            code = "decode_failed"
        else:
            code = "open_failed"
        self._send(
            ItemError(item_id=item.id, checksum=checksum, code=code, detail=_text(file_error, 500))
        )
        self._finish(play, "failed", code, mono)
        deployment = play.entry.deployment
        if deployment is not (self._pending or self._current):
            if skip:  # an entry of the outgoing deployment: mpv still has to move on
                await self._mpv_command("playlist-next")
            return
        self._streak += 1
        if self._streak >= len(deployment.manifest.items):
            await self._all_failed(deployment)
        elif skip:
            await self._mpv_command("playlist-next")

    async def _all_failed(self, deployment: Deployment) -> None:
        log.warning("every item of the deployment failed")
        if deployment is self._pending:
            if self._awaiting == deployment.hash:
                self._fail(deployment.hash, "all_items_failed")
            if self._current is not None:
                await self._begin(self._current)  # back to what played before
                return
        await self._fallback(deployment)

    async def _fallback(self, deployment: Deployment) -> None:
        """Nothing in `deployment` plays: the organization's fallback image, else black."""
        self._current, self._pending = deployment, None
        self._entries.clear()
        self._stale = None
        self._reset_watch()
        self._fallback_since = self._monotonic()
        if deployment.fallback is None:
            self.mode = "fallback_black"  # the controller shows standby.png
            return
        self.mode = "fallback_image"
        path = str(deployment.fallback)
        reply = await self._mpv_command("loadfile", path, "replace", -1, FALLBACK_OPTIONS)
        entry_id = reply.get("playlist_entry_id") if isinstance(reply, dict) else None
        if type(entry_id) is int:
            self._entries[entry_id] = _Entry(deployment, None, path)

    async def _mpv_command(self, *command: Any) -> Any:
        assert self._mpv is not None
        return await self._mpv.command(*command, timeout=LOAD_TIMEOUT)

    async def _remove(self, entry_id: int) -> None:
        """Drops the finished entry of the old deployment from mpv's playlist, so the loop
        does not play it again."""
        assert self._mpv is not None
        # The old entry survived `playlist-clear` alone, so it is entry 0.
        first = await self._mpv.get_property("playlist/0/id")
        if first == entry_id and await self._mpv.get_property("playlist-pos") != 0:
            await self._mpv.command("playlist-remove", 0)
        self._entries.pop(entry_id, None)

    # Proof of play

    def _interrupt(self) -> None:
        play = self._playing
        if play is not None:
            self._playing = None
            self._finish(play, "interrupted", None, self._monotonic())

    def _finish(
        self,
        play: _Play,
        status: Literal["completed", "interrupted", "failed"],
        error_code: str | None,
        mono: float,
    ) -> None:
        item = play.entry.item
        if item is None:
            return
        duration_ms = max(0, round((mono - play.started_mono) * 1000))
        deployment = play.entry.deployment
        self._emit_ended(
            PlayEnded(
                id=play.event_id,
                deployment_id=deployment.manifest.deployment_id,
                manifest_hash=deployment.hash,
                item_id=item.id,
                advertisement_id=item.advertisement_id,
                asset_checksum=item.asset.checksum,
                started_at=play.started_at,
                ended_at=play.started_at + timedelta(milliseconds=duration_ms),
                duration_ms=duration_ms,
                status=status,
                error_code=error_code,
                clock_synced=play.clock_synced,
            )
        )

    def _emit_ended(self, event: PlayEnded) -> None:
        if len(self._unacked) >= MAX_UNACKED:
            oldest = next(iter(self._unacked))
            del self._unacked[oldest]
            self._sent_at.pop(oldest, None)
            log.warning("the agent has not acknowledged %d events; dropped the oldest", MAX_UNACKED)
        self._unacked[event.id] = event
        self._sent_at[event.id] = self._monotonic()
        self._send(event)
