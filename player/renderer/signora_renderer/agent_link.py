"""The renderer's connection to the agent (player-spec.md §8): the renderer is the client.

The link reconnects for as long as the renderer runs and never blocks playback (§7.5). Each
connection starts with the greeting (`hello`, then the current `status`). Invalid lines are
dropped; the log names the failing fields but never their values, which could hold a pairing code.
"""

import asyncio
import logging
from collections.abc import Callable, Iterable
from pathlib import Path
from typing import NoReturn

from pydantic import ValidationError

from signora_common.ipc import (
    MAX_LINE_BYTES,
    AgentMessage,
    RendererMessage,
    decode_agent_message,
    encode,
)

log = logging.getLogger(__name__)

RECONNECT_DELAY = 1.0
# An agent that stops reading must not grow the renderer's memory: past this many unsent
# bytes the connection is dropped and made again.
MAX_WRITE_BUFFER = 1024 * 1024


class LineSplitter:
    """Cuts a byte stream into lines of at most MAX_LINE_BYTES, newline included. A longer line
    is dropped whole, without buffering more than the limit."""

    def __init__(self) -> None:
        self._buffer = bytearray()
        self._skipping = False  # inside a line that is already too long
        self.dropped = 0

    def feed(self, data: bytes) -> list[bytes]:
        self._buffer += data
        lines: list[bytes] = []
        while (end := self._buffer.find(b"\n")) >= 0:
            line = bytes(self._buffer[: end + 1])
            del self._buffer[: end + 1]
            if self._skipping or len(line) > MAX_LINE_BYTES:
                self._skipping = False
                self.dropped += 1
            else:
                lines.append(line)
        if len(self._buffer) >= MAX_LINE_BYTES:
            self._skipping = True
            self._buffer.clear()
        return lines


class AgentLink:
    def __init__(self, socket: Path) -> None:
        self._socket = socket
        self._writer: asyncio.StreamWriter | None = None

    @property
    def connected(self) -> bool:
        return self._writer is not None

    def send(self, message: RendererMessage) -> None:
        """Queues one message; dropped while the agent is not connected."""
        writer = self._writer
        if writer is None or writer.is_closing():
            return
        if writer.transport.get_write_buffer_size() > MAX_WRITE_BUFFER:
            log.warning("the agent is not reading; dropping the connection")
            self._writer = None
            # abort, not close: close would wait for the unread buffer to drain. The reader then
            # sees the end, and run() connects again.
            writer.transport.abort()
            return
        writer.write(encode(message))

    async def run(
        self,
        on_message: Callable[[AgentMessage], None],
        greeting: Callable[[], Iterable[RendererMessage]],
    ) -> NoReturn:
        reported = False
        while True:
            try:
                reader, writer = await asyncio.open_unix_connection(self._socket)
            except Exception as error:
                if not reported:
                    log.info("agent not reachable yet (%s); retrying", error.strerror or error)
                    reported = True
                await asyncio.sleep(RECONNECT_DELAY)
                continue
            log.info("connected to the agent")
            reported = False
            self._writer = writer
            try:
                for message in greeting():
                    self.send(message)
                await self._read(reader, on_message)
            except Exception as error:  # whatever happens, connect again
                log.warning("agent connection failed: %s", type(error).__name__)
            finally:
                self._writer = None
                writer.close()
            log.info("agent connection closed; reconnecting")
            await asyncio.sleep(RECONNECT_DELAY)

    async def _read(
        self, reader: asyncio.StreamReader, on_message: Callable[[AgentMessage], None]
    ) -> None:
        lines = LineSplitter()
        while data := await reader.read(MAX_LINE_BYTES):
            dropped = lines.dropped
            for line in lines.feed(data):
                try:
                    on_message(decode_agent_message(line))
                except ValueError as error:
                    log.warning("dropped an invalid message from the agent: %s", _describe(error))
                except Exception as error:  # e.g. RecursionError from deeply nested JSON
                    log.warning("dropped a message from the agent: %s", type(error).__name__)
            if lines.dropped > dropped:
                log.warning("dropped a message from the agent over %d bytes", MAX_LINE_BYTES)


def _describe(error: ValueError) -> str:
    if isinstance(error, ValidationError):
        return "; ".join(
            f"{'.'.join(str(part) for part in item['loc']) or 'message'}: {item['type']}"
            for item in error.errors(include_input=False, include_url=False)
        )
    return str(error)  # framing and JSON errors name a position or size, not the content
