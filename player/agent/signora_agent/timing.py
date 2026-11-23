"""Time, randomness and backoff (sync-protocol.md §2), behind one object so tests can drive them."""

import asyncio
import random
import time
from datetime import UTC, datetime


class Clock:
    def __init__(self, rng: random.Random | None = None) -> None:
        self.rng = rng or random.Random()

    def monotonic(self) -> float:
        return time.monotonic()

    def now(self) -> datetime:
        """The device's wall clock, which may be wrong before NTP syncs (player-spec.md §10)."""
        return datetime.now(UTC)

    async def sleep(self, seconds: float) -> None:
        await asyncio.sleep(max(0.0, seconds))

    def jittered(self, seconds: float) -> float:
        """Every interval is jittered ±10 % (thundering herd)."""
        return seconds * self.rng.uniform(0.9, 1.1)


class Backoff:
    """Exponential backoff with full jitter: `min(cap, base · 2^n) · random(0.5, 1.0)`, or the
    server's `Retry-After` when it sent one."""

    def __init__(self, clock: Clock, base: float, cap: float) -> None:
        self._clock = clock
        self._base = base
        self._cap = cap
        self._attempt = 0

    def next(self, retry_after: float | None = None) -> float:
        if retry_after is not None:
            delay = retry_after * self._clock.rng.uniform(0.9, 1.1)  # jittered ±10 % too
        else:
            exponent = min(self._attempt, 32)  # 2^32 · base is past any cap
            delay = min(self._cap, self._base * 2**exponent) * self._clock.rng.uniform(0.5, 1.0)
        self._attempt += 1
        return delay

    def reset(self) -> None:
        self._attempt = 0


# sync-protocol.md §2
CHECK_IN_BACKOFF = (30.0, 300.0)
TOKEN_BACKOFF = (5.0, 120.0)
PLAYBACK_BACKOFF = (30.0, 300.0)  # the proof-of-play upload, like the check-in
