"""The real agent for the crash-safety test (test_crash.py), started as its own process.

It is `signora_agent.main` with three changes of test setup, none of them in the production code:
no random wait before the first check-in, no `timedatectl` call, and a small fake partition for
the cache (`SIGNORA_CRASH_QUOTA` bytes minus what `cache/` holds), so that a few deployments fill
it and eviction runs."""

import contextlib
import os
import sys
from pathlib import Path

from signora_agent import cache, checkin, system
from signora_agent.main import main

QUOTA = int(os.environ["SIGNORA_CRASH_QUOTA"])


def disk_usage(path: Path) -> tuple[int, int]:
    used = 0
    for file in path.parent.rglob("*"):
        with contextlib.suppress(OSError):  # renamed or removed meanwhile
            used += file.stat().st_size if file.is_file() else 0
    return QUOTA - used, QUOTA


checkin.FIRST_CHECK_IN_SPREAD = 0.0
cache._disk_usage = disk_usage
system.clock_synced = lambda: False

main(sys.argv[1:])
