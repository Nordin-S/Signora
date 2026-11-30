"""The agent's side of agent.sock (player-spec.md §8): the agent is the server.

One renderer connection at a time; a new one replaces the old. The agent remembers the screen it
asked for and the manifest it wants played, and sends both again on every connection, so a
restarted renderer is back on the right screen and deployment at once (a renderer that reconnects
mid-activation gets the same `activate` again and answers it). Invalid lines are dropped and
logged by field name only.
"""

import asyncio
import contextlib
import logging
import os
from collections.abc import Callable
from dataclasses import dataclass
from datetime import datetime
from pathlib import Path
from typing import TYPE_CHECKING
from uuid import UUID

from signora_agent.timing import Clock
from signora_common.ipc import (
    MAX_ACK_EVENT_IDS,
    MAX_LINE_BYTES,
    Ack,
    Activate,
    Activated,
    ActivationFailed,
    AgentMessage,
    Hello,
    ItemError,
    LineSplitter,
    PlayEnded,
    PlayStarted,
    ShowBlack,
    ShowIdle,
    ShowPairing,
    ShowPairingUnavailable,
    Status,
    decode_renderer_message,
    describe_error,
    encode,
)

if TYPE_CHECKING:
    from signora_agent.playback import ProofOfPlay

log = logging.getLogger(__name__)


@dataclass(frozen=True)
class ItemErrorReport:
    code: str
    at: datetime
    item_id: UUID


@dataclass
class PlaybackState:
    """What the renderer last said about playback, for the check-in. It lives as long as the
    link (the agent process), not a session: a session restart forgets nothing, and a renderer
    that reconnects says again which item is on screen."""

    started: tuple[UUID, datetime] | None = None  # the latest play_started
    error: ItemErrorReport | None = None  # the latest item_error


Screen = ShowPairing | ShowPairingUnavailable | ShowIdle | ShowBlack

# As on the renderer's side: a peer that stops reading is dropped past this many unsent bytes.
MAX_WRITE_BUFFER = 1024 * 1024


class RendererLink:
    def __init__(self, socket: Path, clock: Clock | None = None) -> None:
        self._socket = socket
        self._clock = clock or Clock()
        self.state = PlaybackState()
        self._server: asyncio.Server | None = None
        self._writer: asyncio.StreamWriter | None = None
        self.screen: Screen | None = None
        self.hello: Hello | None = None
        self.status: Status | None = None  # the latest, while the renderer is connected
        self.wanted: str | None = None  # the manifest the renderer should play (`active`)
        # Where proof of play goes; set while a session has its database. Without it the events
        # are not acked, so the renderer keeps them for the next connection.
        self.playback: ProofOfPlay | None = None
        # Told the `sha256:<hex>` of any `item_error` and whether the file may never have played
        # (`decode_failed`, `open_failed`).
        self.on_suspect: Callable[[str, bool], None] | None = None
        self._waiting: tuple[str, asyncio.Future[Activated | ActivationFailed]] | None = None

    @property
    def connected(self) -> bool:
        return self._writer is not None

    async def start(self) -> None:
        self._socket.parent.mkdir(parents=True, exist_ok=True)
        with contextlib.suppress(FileNotFoundError):
            self._socket.unlink()  # left over from a previous run
        self._server = await asyncio.start_unix_server(self._serve, self._socket)
        # The renderer runs as another user in the signora group (player-spec.md §3).
        os.chmod(self._socket, 0o660)

    async def close(self) -> None:
        if self._writer is not None:
            self._writer.close()
        if self._server is not None:
            self._server.close()
            await self._server.wait_closed()

    def show(self, screen: Screen) -> None:
        """Asks for `screen`; sent only when it differs from the last request. Pairing and black
        mean the device has no content any more (player-spec.md §7.3): nothing is wanted played
        until the next `activate`."""
        if not isinstance(screen, ShowIdle):
            self.wanted = None
        if screen == self.screen:
            return
        self.screen = screen
        self._send(screen)

    def activate(self, manifest_hash: str) -> None:
        """Asks the renderer to play `active` (it must be that deployment), at the next item
        boundary; sent again on every connection. Answers are ignored."""
        self.stop_waiting()
        self.wanted = manifest_hash
        self._send(Activate(manifest_hash=manifest_hash))

    def stop_playback(self) -> None:
        """Nothing is to play (a first deployment that failed): the renderer stops whatever it
        started, and the next `show_idle` brings back the idle screen. Sent even when the last
        screen asked for was black already."""
        self.stop_waiting()
        self.wanted = None
        self.screen = ShowBlack()
        self._send(self.screen)

    def activate_and_wait(self, manifest_hash: str) -> asyncio.Future[Activated | ActivationFailed]:
        """`activate`, and a future for the renderer's answer to exactly this hash. An answer for
        any other hash (a superseded `activate` is answered `active_mismatch`) is ignored. The
        caller ends the wait with `stop_waiting`."""
        self.activate(manifest_hash)
        waiter: asyncio.Future[Activated | ActivationFailed] = (
            asyncio.get_running_loop().create_future()
        )
        self._waiting = (manifest_hash, waiter)
        return waiter

    def stop_waiting(self) -> None:
        self._waiting = None

    def _answered(self, message: Activated | ActivationFailed) -> None:
        waiting = self._waiting
        if waiting is None or waiting[0] != message.manifest_hash:
            log.debug("ignored %s for a manifest nobody waits for", message.type)
            return
        if not waiting[1].done():
            waiting[1].set_result(message)

    def _send(self, message: AgentMessage) -> None:
        writer = self._writer
        if writer is None or writer.is_closing():
            return
        if writer.transport.get_write_buffer_size() > MAX_WRITE_BUFFER:
            log.warning("the renderer is not reading; dropping its connection")
            writer.transport.abort()
            return
        writer.write(encode(message))

    async def _serve(self, reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
        if self._writer is not None:
            log.info("a new renderer connection replaces the old one")
            self._writer.close()
        self._writer = writer
        self.hello = self.status = None
        log.info("renderer connected")
        try:
            if self.screen is not None:
                self._send(self.screen)
            if self.wanted is not None:
                self._send(Activate(manifest_hash=self.wanted))
            await self._read(reader)
        except Exception as error:
            log.warning("renderer connection failed: %s", type(error).__name__)
        finally:
            if self._writer is writer:
                self._writer = None
                self.hello = self.status = None
                log.info("renderer disconnected")
            writer.close()

    async def _read(self, reader: asyncio.StreamReader) -> None:
        lines = LineSplitter()
        while data := await reader.read(MAX_LINE_BYTES):
            dropped = lines.dropped
            ended: list[PlayEnded] = []
            for line in lines.feed(data):
                try:
                    message = decode_renderer_message(line)
                except ValueError as error:
                    log.warning("dropped an invalid renderer message: %s", describe_error(error))
                    continue
                except Exception as error:  # e.g. RecursionError from deeply nested JSON
                    log.warning("dropped a renderer message: %s", type(error).__name__)
                    continue
                match message:
                    case Hello():
                        self.hello = message
                        log.info(
                            "renderer %s with mpv %s", message.renderer_version, message.mpv_version
                        )
                    case Status():
                        self.status = message
                    case Activated() | ActivationFailed():
                        self._answered(message)
                    case PlayStarted():
                        self.state.started = (message.item_id, message.started_at)
                    case ItemError():
                        self._item_error(message)
                    case PlayEnded():
                        ended.append(message)
            if ended:
                await self._ack(ended)
            if lines.dropped > dropped:
                log.warning("dropped a renderer message over %d bytes", MAX_LINE_BYTES)

    def _item_error(self, message: ItemError) -> None:
        self.state.error = ItemErrorReport(message.code, self._clock.now(), message.item_id)
        log.warning("item %s failed to play: %s", message.item_id, message.code)
        # sync-protocol.md §13.1: any item error may be a cache fault, also for a file that was
        # never on screen, so the agent re-hashes that file (suspect.py).
        if self.on_suspect is not None:
            self.on_suspect(message.checksum, message.code != "suspect_file")

    async def _ack(self, events: list[PlayEnded]) -> None:
        """Persists what one read brought, then acks it: the ack never goes out before the
        commit, so an event the renderer dropped from its queue is on disk."""
        playback = self.playback
        if playback is None:
            log.debug("no database yet; %d play events stay with the renderer", len(events))
            return
        ids = await playback.store(events)
        for start in range(0, len(ids), MAX_ACK_EVENT_IDS):
            self._send(Ack(event_ids=ids[start : start + MAX_ACK_EVENT_IDS]))
