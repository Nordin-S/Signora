"""Watchdog decisions and the display report (player-spec.md §7.5, §8)."""

import asyncio
import contextlib
from pathlib import Path

from signora_common.ipc import Display

INTERVAL = 1.0  # health loop period; mpv must answer within it
STATUS_INTERVAL = 10.0  # `status` goes out on every change and at least this often
# How long the screen on show may lag the one requested (a render or load failing) before the
# watchdog is withheld, so systemd restarts the renderer.
STALE_GRACE = 5.0


def watchdog_ok(
    *,
    answered: bool,
    playing: object,
    vo_configured: object,
    loaded: Path | None,
    loading: bool = False,
) -> bool:
    """`WATCHDOG=1` only while mpv answers IPC in time and shows the screen the controller
    loaded: its `path` is that file and its video output is up. A screen is a still image, so
    there is no playback time to watch. While an item is loading (`loading`, bounded by the
    playback's own load timeout) mpv answering IPC is enough: a corrupt video takes it seconds to
    give up, longer than the watchdog interval."""
    if loading:
        return answered
    return answered and loaded is not None and playing == str(loaded) and vo_configured is True


def display(width: object, height: object, fps: object) -> Display:
    """The output as mpv reports it. Until mpv's video output knows its mode (or when it cannot
    tell), the display counts as not connected."""
    if (
        isinstance(width, int)
        and isinstance(height, int)
        and isinstance(fps, int | float)
        and width > 0
        and height > 0
        and fps > 0
    ):
        return Display(connected=True, width=width, height=height, refresh_hz=float(fps))
    return Display(connected=False, width=None, height=None, refresh_hz=None)


CLOCK_PROBE_INTERVAL = 60.0
_CLOCK_PROBE_TIMEOUT = 5.0


async def clock_synced() -> bool:
    """Whether NTP has set the clock (`timedatectl`, as the agent reports it). False when it
    cannot tell, which flags proof-of-play events as unsynced."""
    try:
        process = await asyncio.create_subprocess_exec(
            "timedatectl",
            "show",
            "-p",
            "NTPSynchronized",
            "--value",
            stdout=asyncio.subprocess.PIPE,
            stderr=asyncio.subprocess.DEVNULL,
            stdin=asyncio.subprocess.DEVNULL,
        )
    except OSError:
        return False
    try:
        output, _ = await asyncio.wait_for(process.communicate(), _CLOCK_PROBE_TIMEOUT)
    except TimeoutError:
        return False
    finally:
        if process.returncode is None:  # timed out or cancelled: no process is left behind
            with contextlib.suppress(ProcessLookupError):
                process.kill()
            await process.wait()
    return process.returncode == 0 and output.strip() == b"yes"
