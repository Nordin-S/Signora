"""The agent's side of agent.sock (player-spec.md §8): the agent is the server.

One renderer connection at a time; a new one replaces the old. The agent remembers the screen it
asked for and sends it again on every connection, so a restarted renderer is back on the right
screen at once. Invalid lines are dropped and logged by field name only.
"""

import asyncio
import contextlib
import logging
import os
from pathlib import Path

from signora_common.ipc import (
    MAX_LINE_BYTES,
    AgentMessage,
    Hello,
    LineSplitter,
    ShowBlack,
    ShowIdle,
    ShowPairing,
    ShowPairingUnavailable,
    Status,
    decode_renderer_message,
    describe_error,
    encode,
)

log = logging.getLogger(__name__)

Screen = ShowPairing | ShowPairingUnavailable | ShowIdle | ShowBlack

# As on the renderer's side: a peer that stops reading is dropped past this many unsent bytes.
MAX_WRITE_BUFFER = 1024 * 1024


class RendererLink:
    def __init__(self, socket: Path) -> None:
        self._socket = socket
        self._server: asyncio.Server | None = None
        self._writer: asyncio.StreamWriter | None = None
        self.screen: Screen | None = None
        self.hello: Hello | None = None
        self.status: Status | None = None  # the latest, while the renderer is connected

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
        """Asks for `screen`; sent only when it differs from the last request."""
        if screen == self.screen:
            return
        self.screen = screen
        self._send(screen)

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
                    case _:
                        # Activation and proof of play arrive with deployments (M4).
                        log.debug("ignored %s from the renderer", message.type)
            if lines.dropped > dropped:
                log.warning("dropped a renderer message over %d bytes", MAX_LINE_BYTES)
