from pathlib import Path

import pytest

from signora_common.ipc import Display
from signora_renderer.health import display, watchdog_ok

SCREEN = Path("/var/lib/signora/screens/pairing.png")


def test_watchdog_when_the_loaded_screen_is_up() -> None:
    assert watchdog_ok(answered=True, playing=str(SCREEN), vo_configured=True, loaded=SCREEN)


@pytest.mark.parametrize(
    ("answered", "playing", "vo_configured", "loaded"),
    [
        (False, str(SCREEN), True, SCREEN),  # mpv did not answer in time
        (True, None, True, SCREEN),  # nothing playing (the file failed)
        (True, "/other.png", True, SCREEN),  # not what was loaded
        (True, str(SCREEN), False, SCREEN),  # no video output yet
        (True, str(SCREEN), None, SCREEN),
        (True, None, False, None),  # nothing loaded yet
    ],
)
def test_no_watchdog_otherwise(
    answered: bool, playing: object, vo_configured: object, loaded: Path | None
) -> None:
    assert not watchdog_ok(
        answered=answered, playing=playing, vo_configured=vo_configured, loaded=loaded
    )


def test_display_from_mpv() -> None:
    assert display(1920, 1080, 60) == Display(
        connected=True, width=1920, height=1080, refresh_hz=60.0
    )
    assert display(3840, 2160, 59.94).refresh_hz == 59.94


@pytest.mark.parametrize(
    ("width", "height", "fps"),
    [(None, None, None), (1920, 1080, None), (0, 0, 0.0), ("1920", 1080, 60.0)],
)
def test_display_unknown_counts_as_disconnected(width: object, height: object, fps: object) -> None:
    assert display(width, height, fps) == Display(
        connected=False, width=None, height=None, refresh_hz=None
    )


def test_watchdog_while_an_item_loads_needs_only_mpv_to_answer() -> None:
    assert watchdog_ok(answered=True, playing=None, vo_configured=False, loaded=None, loading=True)
    assert not watchdog_ok(
        answered=False, playing=None, vo_configured=False, loaded=None, loading=True
    )
