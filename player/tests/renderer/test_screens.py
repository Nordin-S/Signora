import io
from collections.abc import Iterator
from datetime import UTC, datetime, timedelta
from itertools import combinations
from pathlib import Path

import pytest
import segno
from PIL import Image

from signora_common.ipc import Network, ShowPairing, ShowPairingUnavailable
from signora_renderer import screens

T0 = datetime(2026, 11, 20, 10, 0, 0, tzinfo=UTC)
NET = Network(kind="wifi", address="10.0.0.7", ssid="Office")
PAIRING = ShowPairing(
    display_code="7KQ3-M9XD",
    claim_url="https://app.example.com/devices/claim#code=7KQ3M9XD",
    expires_at=T0 + timedelta(minutes=15),
    network=Network(kind="ethernet", address="10.0.0.12", ssid=None),
    dashboard_hint="app.example.com",
)
LONG_HOST = ".".join(["a" * 63] * 4)[:253]


@pytest.fixture(params=["dejavu", "builtin"])
def fonts(request: pytest.FixtureRequest, monkeypatch: pytest.MonkeyPatch) -> Iterator[None]:
    """Layout must hold with the image's DejaVu fonts (when installed) and Pillow's fallback."""
    if request.param == "builtin":
        monkeypatch.setattr(screens, "FONT_DIR", Path("/nonexistent"))
    elif not (screens.FONT_DIR / screens.SANS).exists():
        pytest.skip("DejaVu fonts not installed")
    screens._font.cache_clear()
    yield
    screens._font.cache_clear()


def assert_laid_out(rendered: screens.Rendered) -> None:
    width, height = rendered.logical_size
    for name, (left, top, right, bottom) in rendered.boxes.items():
        assert 0 <= left < right <= width and 0 <= top < bottom <= height, name
    # The version box sits inside the footer's by design.
    separate = {n: b for n, b in rendered.boxes.items() if n != "footer_version"}
    for (a, box_a), (b, box_b) in combinations(separate.items(), 2):
        overlap = box_a[0] < box_b[2] and box_b[0] < box_a[2] and box_a[1] < box_b[3]
        assert not (overlap and box_b[1] < box_a[3]), f"{a} overlaps {b}"


def has_ink(image: Image.Image, box: tuple[int, int, int, int]) -> bool:
    """Whether anything but the background is drawn inside `box`."""
    region = image.crop(box).convert("RGB")
    return any(colour != screens.BACKGROUND for _, colour in region.getcolors(1 << 20) or [])


@pytest.mark.usefixtures("fonts")
def test_pairing_screen_lays_out_every_element_without_overlap() -> None:
    rendered = screens.render_pairing(PAIRING, 15, "signora-3fa9c1", "1.0.0")

    assert rendered.image.size == (1920, 1080)
    assert set(rendered.boxes) == {
        "wordmark",
        "label",
        "code",
        "instructions",
        "countdown",
        "qr",
        "footer",
        "footer_version",
    }
    assert_laid_out(rendered)


@pytest.mark.usefixtures("fonts")
def test_pairing_code_is_about_a_fifth_of_the_screen_height() -> None:
    rendered = screens.render_pairing(PAIRING, 15, "signora-3fa9c1", "1.0.0")

    _left, top, right, bottom = rendered.boxes["code"]
    assert bottom - top >= 0.12 * 1080  # cap height of a ~20 % font
    assert right <= rendered.boxes["qr"][0]


def test_qr_code_encodes_the_claim_url_scannably() -> None:
    rendered = screens.render_pairing(PAIRING, 15, "signora-3fa9c1", "1.0.0")
    left, top, right, bottom = rendered.boxes["qr"]
    tile = rendered.image.crop((left, top, right, bottom)).convert("L")

    expected = segno.make(PAIRING.claim_url, error="m", boost_error=False, micro=False)
    matrix = list(expected.matrix_iter(border=4))
    modules = len(matrix)
    side = right - left
    assert side == bottom - top
    assert side % modules == 0  # whole pixels per module
    assert side >= 0.35 * 1080  # at least 35 % of the short edge (§7.4)
    assert expected.error == "M"
    scale = side // modules
    for y, row in enumerate(matrix):
        for x, dark in enumerate(row):
            pixel = tile.getpixel((x * scale + scale // 2, y * scale + scale // 2))
            assert pixel == (0 if dark else 255), (x, y)
    # The quiet zone (first 4 modules) is white.
    assert not any(any(row) for row in matrix[:4])


def test_qr_code_stays_at_least_35_percent_for_a_long_url() -> None:
    long = PAIRING.model_copy(
        update={"claim_url": "https://app.example.com/devices/claim#code=" + "X" * 600}
    )

    rendered = screens.render_pairing(long, 15, "signora-3fa9c1", "1.0.0")

    left, _top, right, _ = rendered.boxes["qr"]
    assert right - left >= 0.35 * 1080
    assert_laid_out(rendered)


@pytest.mark.usefixtures("fonts")
def test_long_dashboard_hint_wraps_inside_the_text_column() -> None:
    long = PAIRING.model_copy(update={"dashboard_hint": LONG_HOST})

    rendered = screens.render_pairing(long, 15, "signora-3fa9c1", "1.0.0")

    assert rendered.boxes["instructions"][2] <= rendered.boxes["qr"][0]
    assert_laid_out(rendered)


@pytest.mark.usefixtures("fonts")
@pytest.mark.parametrize("rotation", [0, 90, 180, 270])
def test_idle_screen_is_laid_out_for_each_rotation(rotation: int) -> None:
    rendered = screens.render_idle("Lobby TV", NET, "signora-3fa9c1", "1.0.0", rotation)

    assert rendered.image.size == (1920, 1080)
    portrait = rotation in (90, 270)
    assert rendered.logical_size == ((1080, 1920) if portrait else (1920, 1080))
    assert set(rendered.boxes) == {"wordmark", "name", "waiting", "footer", "footer_version"}
    assert_laid_out(rendered)


@pytest.mark.parametrize(
    ("rotation", "undo"),
    [
        (90, Image.Transpose.ROTATE_90),
        (180, Image.Transpose.ROTATE_180),
        (270, Image.Transpose.ROTATE_270),
    ],
)
def test_idle_screen_is_turned_clockwise(rotation: int, undo: Image.Transpose) -> None:
    # A short footer, so it stays clear of the corner opposite the wordmark.
    short = Network(kind="wifi", address=None, ssid=None)
    rendered = screens.render_idle("Lobby TV", short, "h", "1.0.0", rotation)

    # Turning the output counter-clockwise by the rotation gives back the logical layout.
    upright = rendered.image.transpose(undo)
    assert upright.size == rendered.logical_size
    assert has_ink(upright, rendered.boxes["wordmark"])
    width, height = rendered.logical_size
    left, top, right, bottom = rendered.boxes["wordmark"]
    mirrored = (width - right, height - bottom, width - left, height - top)
    assert not has_ink(upright, mirrored)


@pytest.mark.usefixtures("fonts")
@pytest.mark.parametrize("rotation", [0, 90])
def test_longest_device_name_fits(rotation: int) -> None:
    rendered = screens.render_idle("W" * 100, NET, "signora-3fa9c1", "1.0.0", rotation)

    assert_laid_out(rendered)


def test_idle_footer_carries_the_network_line() -> None:
    with_wifi = screens.render_idle("Lobby TV", NET, "signora-3fa9c1", "1.0.0", 0)
    no_network = screens.render_idle(
        "Lobby TV", Network(kind="none", address=None, ssid=None), "signora-3fa9c1", "1.0.0", 0
    )

    # The longer network line makes the footer wider; nothing else changes.
    assert no_network.boxes["footer"][2] > with_wifi.boxes["footer"][2]
    assert no_network.boxes["name"] == with_wifi.boxes["name"]


LONG_SSID_NET = Network(kind="wifi", address="192.168.100.200", ssid="S" * 32)


@pytest.mark.usefixtures("fonts")
@pytest.mark.parametrize("rotation", [0, 90, 180, 270])
def test_idle_footer_keeps_the_whole_version_with_a_long_ssid(rotation: int) -> None:
    rendered = screens.render_idle(
        "Lobby TV", LONG_SSID_NET, "signora-890b89", "10.20.30", rotation
    )

    assert_laid_out(rendered)
    size = rendered.logical_size
    margin = round(0.08 * min(size))
    left, _, right, _ = rendered.boxes["footer_version"]
    assert margin <= left and right <= size[0] - margin
    font = screens._font(screens.SANS, round(0.026 * min(size)))
    # The box is as wide as the full text: nothing was cut or replaced by an ellipsis.
    assert right - left >= font.getlength("Signora Player 10.20.30") - 2
    assert rendered.boxes["footer"][2] <= size[0] - margin


@pytest.mark.usefixtures("fonts")
def test_footer_is_two_lines_only_when_it_does_not_fit() -> None:
    short = screens.render_idle("Lobby TV", NET, "signora-3fa9c1", "1.0.0", 0)
    portrait = screens.render_idle("Lobby TV", LONG_SSID_NET, "signora-890b89", "1.0.0", 90)

    short_portrait = screens.render_idle("Lobby TV", NET, "signora-3fa9c1", "1.0.0", 90)

    one, two = short.boxes["footer"], portrait.boxes["footer"]
    assert (two[3] - two[1]) > 1.5 * (one[3] - one[1])
    narrow = short_portrait.boxes["footer"]
    assert narrow[3] - narrow[1] == one[3] - one[1]


@pytest.mark.usefixtures("fonts")
@pytest.mark.parametrize("rotation", [0, 90])
def test_footer_with_a_long_hostname_still_ends_in_the_version(rotation: int) -> None:
    rendered = screens.render_idle("Lobby TV", LONG_SSID_NET, LONG_HOST, "1.0.0", rotation)

    assert_laid_out(rendered)
    size = rendered.logical_size
    assert rendered.boxes["footer_version"][2] <= size[0] - round(0.08 * min(size))


@pytest.mark.usefixtures("fonts")
def test_footer_with_an_absurdly_long_version_stays_inside_the_margin() -> None:
    rendered = screens.render_idle("Lobby TV", LONG_SSID_NET, "signora-890b89", "9" * 80, 90)

    assert_laid_out(rendered)
    size = rendered.logical_size
    assert rendered.boxes["footer_version"][2] <= size[0] - round(0.08 * min(size))


@pytest.mark.usefixtures("fonts")
def test_footer_without_a_hostname_has_no_dangling_separator() -> None:
    rendered = screens.render_idle("Lobby TV", LONG_SSID_NET, "", "1.0.0", 90)

    with_host = screens.render_idle("Lobby TV", LONG_SSID_NET, "h", "1.0.0", 90)
    # No hostname, no separator before the version: it starts earlier than with a 1-char host.
    left, with_left = rendered.boxes["footer_version"][0], with_host.boxes["footer_version"][0]
    assert left < with_left - 5


@pytest.mark.usefixtures("fonts")
def test_pairing_unavailable_screen_is_laid_out() -> None:
    unavailable = ShowPairingUnavailable(retry_at=T0 + timedelta(minutes=4), network=NET)

    rendered = screens.render_pairing_unavailable(unavailable, 4, LONG_HOST, "1.0.0")

    assert rendered.image.size == (1920, 1080)
    assert set(rendered.boxes) == {"wordmark", "title", "retry", "footer", "footer_version"}
    assert_laid_out(rendered)


@pytest.mark.parametrize(
    ("left", "minutes"),
    [
        (timedelta(seconds=30), 1),
        (timedelta(minutes=40), 40),
        (timedelta(0), 0),
        (timedelta(minutes=-1), 0),
        (timedelta(days=2), 60),
    ],
)
def test_retry_minutes(left: timedelta, minutes: int) -> None:
    assert screens.retry_minutes(T0 + left, T0) == minutes


def test_retrying_text() -> None:
    assert screens.retrying(3) == "Retrying in 3 minutes"
    assert screens.retrying(1) == "Retrying in 1 minute"
    assert screens.retrying(0) == "Retrying…"


def test_background_is_the_wallpapers_navy() -> None:
    wallpaper = Image.open(screens.ASSETS / "wallpaper.png").convert("RGB")

    assert wallpaper.getpixel((960, 1000)) == pytest.approx(screens.BACKGROUND, abs=6)
    for rendered in (
        screens.render_idle("Lobby TV", NET, "h", "1.0.0", 0),
        screens.render_pairing(PAIRING, 15, "h", "1.0.0"),
    ):
        assert rendered.image.getpixel((1919, 1079)) == screens.BACKGROUND


@pytest.mark.parametrize("rotation", [0, 90, 180, 270])
def test_standby_screen_for_each_rotation(rotation: int) -> None:
    rendered = screens.render_standby(rotation)

    assert rendered.image.size == (1920, 1080)
    portrait = rotation in (90, 270)
    assert rendered.logical_size == ((1080, 1920) if portrait else (1920, 1080))
    wallpaper = Image.open(screens.ASSETS / "wallpaper.png").convert("RGB")
    if portrait:
        # The logo centred on navy: the corners are plain navy, the middle is not.
        upright = rendered.image.transpose(
            Image.Transpose.ROTATE_90 if rotation == 90 else Image.Transpose.ROTATE_270
        )
        assert upright.getpixel((0, 0)) == screens.BACKGROUND
        assert upright.getpixel((1079, 1919)) == screens.BACKGROUND
        assert has_ink(upright, rendered.boxes["logo"])
        assert rendered.boxes["logo"] == (284, 704, 796, 1216)
    else:
        upright = (
            rendered.image.transpose(Image.Transpose.ROTATE_180) if rotation else rendered.image
        )
        assert upright.tobytes() == wallpaper.tobytes()


def test_package_assets_exist_with_the_expected_size() -> None:
    assert Image.open(screens.ASSETS / "wallpaper.png").size == (1920, 1080)
    logo = Image.open(screens.ASSETS / "logo.png")
    assert logo.size == (512, 512)
    assert logo.mode == "RGBA"


@pytest.mark.parametrize("rotation", [0, 90, 180, 270])
def test_header_shows_the_logo_next_to_the_wordmark(rotation: int) -> None:
    rendered = screens.render_idle("Lobby TV", NET, "h", "1.0.0", rotation)
    left, top, right, _ = rendered.boxes["wordmark"]
    upright = rendered.image
    if rotation:
        undo = {90: Image.Transpose.ROTATE_90, 180: Image.Transpose.ROTATE_180}
        upright = upright.transpose(undo.get(rotation, Image.Transpose.ROTATE_270))
    logo_size = round(0.1 * min(rendered.logical_size))
    # Coloured (blue) logo pixels sit in the left logo-sized square, text is near white.
    square = upright.crop((left, top, left + logo_size, top + logo_size)).convert("RGB")
    assert any(b > 150 and r < 120 for _, (r, _g, b) in square.getcolors(1 << 20) or [])
    assert right - left > logo_size  # the wordmark text follows the logo


def test_qr_code_has_no_logo_and_a_white_quiet_zone() -> None:
    rendered = screens.render_pairing(PAIRING, 15, "h", "1.0.0")
    left, top, right, bottom = rendered.boxes["qr"]
    tile = rendered.image.crop((left, top, right, bottom)).convert("RGB")

    # Only black and white pixels: nothing blue from the logo inside the code.
    assert {colour for _, colour in tile.getcolors(1 << 20)} == {(0, 0, 0), (255, 255, 255)}
    scale = (right - left) // segno.make(PAIRING.claim_url, error="m", micro=False).symbol_size(
        1, 4
    )[0]
    quiet = 4 * scale
    assert tile.crop((0, 0, tile.width, quiet)).getcolors() == [
        (tile.width * quiet, (255, 255, 255))
    ]
    assert right == 1920 - round(0.08 * 1080)


def test_png_round_trips() -> None:
    png = screens.render_idle("Lobby TV", NET, "signora-3fa9c1", "1.0.0", 90).png()

    assert Image.open(io.BytesIO(png)).size == (1920, 1080)


@pytest.mark.parametrize(
    ("left", "minutes"),
    [
        (timedelta(minutes=15), 15),
        (timedelta(minutes=14, seconds=1), 15),
        (timedelta(minutes=14), 14),
        (timedelta(seconds=1), 1),
        (timedelta(0), 0),
        (timedelta(minutes=-3), 0),
        (timedelta(days=180), 15),  # a clock far behind: never more than a code's lifetime
    ],
)
def test_minutes_left_round_up(left: timedelta, minutes: int) -> None:
    assert screens.minutes_left(T0 + left, T0) == minutes


def test_countdown_text() -> None:
    assert screens.countdown(15) == "Code expires in 15 minutes"
    assert screens.countdown(1) == "Code expires in 1 minute"
    assert screens.countdown(0) == "Code expired. Getting a new one…"


@pytest.mark.parametrize(
    ("network", "line"),
    [
        (Network(kind="ethernet", address="10.0.0.12", ssid=None), "Ethernet 10.0.0.12"),
        (Network(kind="ethernet", address=None, ssid=None), "Ethernet, no address"),
        (Network(kind="wifi", address="10.0.0.7", ssid="Office"), "Wi-Fi Office"),
        (Network(kind="wifi", address=None, ssid=None), "Wi-Fi"),
        (Network(kind="none", address=None, ssid=None), "No network: connect a cable"),
    ],
)
def test_network_line(network: Network, line: str) -> None:
    assert screens.network_line(network) == line


def test_wrap_breaks_a_word_wider_than_the_line() -> None:
    font = screens._font(screens.SANS, 40)

    lines = screens.wrap("go to " + LONG_HOST, font, 600)

    assert len(lines) > 2
    assert all(font.getlength(line) <= 600 for line in lines)
    assert "".join(lines).replace(" ", "") == ("goto" + LONG_HOST)


def test_a_long_word_shrinks_before_it_is_broken() -> None:
    name = "Receptionsskarmen123"  # one word, too wide at the largest size

    font, lines = screens._fit_lines(
        name, screens.SANS_BOLD, 920, largest=119, smallest=54, max_lines=3
    )

    assert lines == [name]
    assert font.size < 119


def test_a_word_broken_across_lines_is_cut_short_without_inventing_spaces() -> None:
    _, lines = screens._fit_lines(
        "W" * 100, screens.SANS_BOLD, 920, largest=119, smallest=54, max_lines=3
    )

    assert len(lines) == 3
    assert lines[-1].endswith("…")
    assert not any(" " in line for line in lines)


def test_cut_short_keeps_the_names_own_spaces() -> None:
    _, lines = screens._fit_lines(
        "Lobby " * 40, screens.SANS_BOLD, 920, largest=119, smallest=54, max_lines=3
    )

    assert lines[-1].startswith("Lobby Lobby") and lines[-1].endswith("…")
