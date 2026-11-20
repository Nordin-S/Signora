"""Watchdog decisions and the display report (player-spec.md §7.5, §8)."""

from pathlib import Path

from signora_common.ipc import Display

INTERVAL = 1.0  # health loop period; mpv must answer within it
STATUS_INTERVAL = 10.0  # `status` goes out on every change and at least this often
# How long the screen on show may lag the one requested (a render or load failing) before the
# watchdog is withheld, so systemd restarts the renderer.
STALE_GRACE = 5.0


def watchdog_ok(
    *, answered: bool, playing: object, vo_configured: object, loaded: Path | None
) -> bool:
    """`WATCHDOG=1` only while mpv answers IPC in time and shows the screen the controller
    loaded: its `path` is that file and its video output is up. A screen is a still image, so
    there is no playback time to watch."""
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
