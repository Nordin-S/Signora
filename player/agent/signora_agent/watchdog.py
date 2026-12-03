"""Wedge detection for systemd's watchdog (player-spec.md §6.3).

Every operation that could hang (an HTTP request, a blocking call in a thread: sysfs, statvfs,
subprocesses, the wipe) runs inside `busy()`. The agent sends `WATCHDOG=1` only while no such
operation has been running for longer than `WEDGED_AFTER`, so systemd restarts an agent that is
stuck, not only one whose event loop stopped. Sleeping between operations is not being busy.

Real monotonic time, not the agent's Clock: this is about the process, not the protocol.
"""

import asyncio
import contextlib
import itertools
import time
from collections.abc import Callable, Iterator
from typing import Any

WEDGED_AFTER = 120.0

_running: dict[int, tuple[str, float]] = {}
_ids = itertools.count()


@contextlib.contextmanager
def busy(what: str) -> Iterator[None]:
    key = next(_ids)
    _running[key] = (what, time.monotonic())
    try:
        yield
    finally:
        del _running[key]


async def blocking(what: str, function: Callable[..., Any], *args: Any) -> Any:
    """`function(*args)` in a thread, watched."""
    with busy(what):
        return await asyncio.to_thread(function, *args)


def wedged(now: float | None = None) -> str | None:
    """The name of an operation running for over WEDGED_AFTER, if any."""
    now = time.monotonic() if now is None else now
    for what, started in list(_running.values()):
        if now - started > WEDGED_AFTER:
            return what
    return None
