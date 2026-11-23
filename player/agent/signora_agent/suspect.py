"""Re-verifying a cache file the renderer doubts (sync-protocol.md §13; player-spec.md §7.3).

The renderer sends `item_error` with `suspect_file` when a file that played before fails, and
again on every pass of the playlist while the file stays bad or missing. The link hands each
checksum to `report`; `run` (one task, one checksum at a time) re-hashes the file. A file that
hashes right stays. A file that does not is flagged for repair (it stays in place until a
verified download replaces it) and the sync engine is told to fetch it. While the flag is set,
repeats are skipped without a hash however long the repair takes (the flag is in SQLite, so it
survives a restart); a file that verified OK, was missing or could not be read is not looked at
again for `RECHECK_AFTER`.

The renderer's input is untrusted: a checksum is acted on only when it has the right format and
`active` or `previous` names that file, and at most `MAX_PENDING` wait their turn.
"""

import asyncio
import logging
import re
from collections.abc import Callable

from signora_agent.cache import Cache
from signora_agent.timing import Clock
from signora_agent.watchdog import blocking

log = logging.getLogger(__name__)

RECHECK_AFTER = 600.0  # seconds a handled checksum is ignored (verified OK, or dropped)
MAX_PENDING = 16

_CHECKSUM = re.compile(r"^sha256:([0-9a-f]{64})$")


class SuspectFiles:
    def __init__(
        self,
        cache: Cache,
        clock: Clock,
        referenced: Callable[[], set[str]],  # blocking: hex of the files active/previous name
        on_repair: Callable[[str], None],  # hex of a file that is bad or gone: fetch it again
    ) -> None:
        self._cache, self._clock = cache, clock
        self._referenced, self._on_repair = referenced, on_repair
        self._pending: dict[str, None] = {}  # in arrival order
        self._current: str | None = None
        self._handled: dict[str, float] = {}  # hex -> monotonic time it was verified or dropped
        self._wake = asyncio.Event()

    def report(self, checksum: str) -> None:
        """Queues `checksum` (`sha256:<hex>`) unless it is malformed, already waiting or being
        verified, handled recently, or the queue is full."""
        match = _CHECKSUM.match(checksum)
        if match is None:
            log.warning("ignored a suspect file with a malformed checksum")
            return
        hex_digest = match.group(1)
        if hex_digest in self._pending or hex_digest == self._current:
            return
        handled = self._handled.get(hex_digest)
        if handled is not None and self._clock.monotonic() - handled < RECHECK_AFTER:
            return
        if len(self._pending) >= MAX_PENDING:
            log.warning("too many suspect files waiting; ignored one")
            return
        self._pending[hex_digest] = None
        self._wake.set()

    async def run(self) -> None:
        while True:
            while not self._pending:
                self._wake.clear()
                await self._wake.wait()
            self._current = next(iter(self._pending))
            del self._pending[self._current]
            try:
                await self._check(self._current)
            except Exception as error:  # one bad checksum never ends the worker
                log.warning("could not verify a cache file: %s", type(error).__name__)
            finally:
                self._current = None

    async def _check(self, hex_digest: str) -> None:
        if hex_digest not in await blocking("verify", self._referenced):
            log.warning("ignored a suspect file that no deployment names")
            return
        if await blocking("verify", self._cache.flagged, hex_digest):
            return  # a repair is pending, persisted: no new hash however long it takes
        verdict = await self._cache.verify(hex_digest)
        if verdict != "bad":  # a flagged file is skipped by the check above
            now = self._clock.monotonic()
            self._handled = {k: at for k, at in self._handled.items() if now - at < RECHECK_AFTER}
            self._handled[hex_digest] = now
        match verdict:
            case "ok":
                log.info(
                    "suspect file %s… is intact; the renderer keeps skipping it", hex_digest[:12]
                )
            case "bad" | "missing":
                self._on_repair(hex_digest)
            case "error":
                log.warning("could not read suspect file %s…; left as it is", hex_digest[:12])
