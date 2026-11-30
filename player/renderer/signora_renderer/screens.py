"""The renderer's own screens, drawn with Pillow (player-spec.md §7.4).

Each screen is laid out in logical orientation (portrait when the rotation is 90 or 270) and then
turned clockwise by the rotation (D26), so the PNG matches the 1920x1080 output and mpv shows it
unscaled. The text comes from validated IPC messages: one line, no control characters, bounded.
"""

import io
import math
from dataclasses import dataclass, field
from datetime import datetime
from functools import cache
from pathlib import Path

import segno
from PIL import Image, ImageDraw, ImageFont

from signora_common.ipc import Network, ShowPairing, ShowPairingUnavailable

# The mode the image forces on HDMI-A-1 (player-spec.md §2.5); mpv scales to any other mode.
OUTPUT_SIZE = (1920, 1080)

# fonts-dejavu-core is in the image (player-spec.md §2.1). Without it (a workstation), Pillow's
# built-in scalable font stands in.
FONT_DIR = Path("/usr/share/fonts/truetype/dejavu")
SANS = "DejaVuSans.ttf"
SANS_BOLD = "DejaVuSans-Bold.ttf"
MONO_BOLD = "DejaVuSansMono-Bold.ttf"

# The wallpaper's dark navy (player-spec.md §7.4, Branding).
BACKGROUND = (1, 11, 38)
TEXT = (242, 244, 247)
MUTED = (150, 160, 175)
ACCENT = (255, 196, 61)

# Pairing QR code (§7.4): at least 35 % of the short screen edge, EC level M, quiet zone 4.
QR_MIN_SHARE = 0.35
QR_TARGET_SHARE = 0.45
QR_BORDER = 4

# A pairing code is valid for 15 minutes (sync-protocol.md §3.2).
CODE_LIFETIME_MINUTES = 15

# Clockwise rotation (like mpv's video-rotate) → Pillow's counter-clockwise transpose.
_TRANSPOSE = {
    90: Image.Transpose.ROTATE_270,
    180: Image.Transpose.ROTATE_180,
    270: Image.Transpose.ROTATE_90,
}

Box = tuple[int, int, int, int]  # left, top, right, bottom


@dataclass
class Rendered:
    """A screen as shown (`image`, already rotated) and where each element sits in the logical,
    unrotated layout (`boxes`)."""

    image: Image.Image
    logical_size: tuple[int, int]
    boxes: dict[str, Box] = field(default_factory=dict)

    def png(self) -> bytes:
        buffer = io.BytesIO()
        # Flat colours compress well even at level 1, which keeps a Pi 4 render fast.
        self.image.save(buffer, "PNG", compress_level=1)
        return buffer.getvalue()


ASSETS = Path(__file__).parent / "assets"


@cache
def _asset(name: str) -> Image.Image:
    with Image.open(ASSETS / name) as image:
        image.load()
        return image.copy()


def render_standby(rotation: int = 0) -> Rendered:
    """The wallpaper full screen; in portrait the logo centred on navy, since the landscape
    wallpaper does not fit. A full-screen PNG keeps mpv's video output up (player-spec.md §7.4)."""
    if rotation in (90, 270):
        width, height = OUTPUT_SIZE[::-1]
        canvas = _Canvas(width, height)
        logo = _asset("logo.png")
        canvas.paste("logo", logo, ((width - logo.width) // 2, (height - logo.height) // 2), logo)
    else:
        width, height = OUTPUT_SIZE
        canvas = _Canvas(width, height)
        canvas.image.paste(_asset("wallpaper.png").convert("RGB"))
    return canvas.finish(rotation)


def render_pairing(
    pairing: ShowPairing, minutes_left: int, hostname: str, version: str
) -> Rendered:
    """Code, QR code of the claim URL, how to claim, countdown, network line and footer.

    The device has no rotation before it is claimed, so this screen is always landscape.
    """
    width, height = OUTPUT_SIZE
    canvas = _Canvas(width, height)
    margin = round(0.08 * height)

    qr = _qr_image(pairing.claim_url, height)
    qr_left = width - margin - qr.width
    qr_top = (height - qr.height) // 2
    canvas.paste("qr", qr, (qr_left, qr_top))

    _wordmark(canvas, margin)
    footer_top = _footer(
        canvas, margin, [network_line(pairing.network), hostname, f"Signora Player {version}"]
    )

    column = qr_left - 2 * margin  # text column left of the QR code
    label = _font(SANS, round(0.035 * height))
    # The code fills about 20 % of the screen height, unless the column is narrower.
    code = _fit_font(MONO_BOLD, pairing.display_code, column, round(0.2 * height))
    body, instructions = _fit_lines(
        # No-break spaces keep the menu path together.
        f"Scan with your phone, or go to {pairing.dashboard_hint} →\u00a0Devices →\u00a0Add"
        "\u00a0device and enter this code",
        SANS,
        column,
        largest=round(0.037 * height),
        smallest=round(0.025 * height),
        max_lines=3,
    )
    countdown_font = _font(SANS_BOLD, round(0.033 * height))

    blocks = [
        ("label", ["Pairing code"], label, MUTED, round(0.01 * height)),
        ("code", [pairing.display_code], code, TEXT, round(0.04 * height)),
        ("instructions", instructions, body, TEXT, round(0.035 * height)),
        ("countdown", [countdown(minutes_left)], countdown_font, ACCENT, 0),
    ]
    total = sum(_block_height(lines, font) + gap for _, lines, font, _, gap in blocks)
    y = max(canvas.boxes["wordmark"][3] + margin // 2, (height - total) // 2)
    y = min(y, footer_top - margin // 2 - total)
    for name, lines, font, colour, gap in blocks:
        y = canvas.lines(name, (margin, y), lines, font, colour) + gap
    return canvas.finish(0)


def render_pairing_unavailable(
    unavailable: ShowPairingUnavailable, minutes_left: int, hostname: str, version: str
) -> Rendered:
    """No code to show (sync-protocol.md §3.2): what is wrong, when the agent retries, and the
    network line, so an installer can tell a missing cable from a busy server. Landscape, like
    the pairing screen."""
    width, height = OUTPUT_SIZE
    canvas = _Canvas(width, height)
    margin = round(0.08 * height)
    _wordmark(canvas, margin)
    _footer(
        canvas, margin, [network_line(unavailable.network), hostname, f"Signora Player {version}"]
    )

    title = _font(SANS_BOLD, round(0.055 * height))
    retry = _font(SANS, round(0.037 * height))
    gap = round(0.03 * height)
    total = _block_height(["W"], title) + gap + _block_height(["W"], retry)
    y = (height - total) // 2
    y = canvas.lines(
        "title", (margin, y), ["Pairing temporarily unavailable"], title, TEXT, centre=width // 2
    )
    canvas.lines(
        "retry", (margin, y + gap), [retrying(minutes_left)], retry, MUTED, centre=width // 2
    )
    return canvas.finish(0)


def retrying(minutes: int) -> str:
    if minutes <= 0:
        return "Retrying…"
    return f"Retrying in {minutes} minute{'s' if minutes != 1 else ''}"


def render_idle(
    device_name: str, network: Network, hostname: str, version: str, rotation: int
) -> Rendered:
    """The name the device was claimed as, so an installer sees a wrong claim at once (PAIR-3)."""
    width, height = OUTPUT_SIZE if rotation in (0, 180) else OUTPUT_SIZE[::-1]
    canvas = _Canvas(width, height)
    short = min(width, height)
    margin = round(0.08 * short)
    column = width - 2 * margin

    _wordmark(canvas, margin)
    _footer(canvas, margin, [network_line(network), hostname, f"Signora Player {version}"])

    name_font, name_lines = _fit_lines(
        device_name,
        SANS_BOLD,
        column,
        largest=round(0.11 * short),
        smallest=round(0.05 * short),
        max_lines=3,
    )
    waiting = _font(SANS, round(0.04 * short))
    gap = round(0.03 * short)
    total = _block_height(name_lines, name_font) + gap + _block_height(["W"], waiting)
    y = (height - total) // 2
    y = canvas.lines("name", (margin, y), name_lines, name_font, TEXT, centre=width // 2) + gap
    canvas.lines("waiting", (margin, y), ["Waiting for content"], waiting, MUTED, centre=width // 2)
    return canvas.finish(rotation)


def minutes_left(expires_at: datetime, now: datetime) -> int:
    """Whole minutes until the code expires, rounded up, so the countdown reaches 0 at expiry.

    The agent puts `expiresAt` on the device's clock (player-spec.md §8); clamping to a code's
    lifetime still keeps a clock that jumps from showing an absurd countdown.
    """
    minutes = math.ceil((expires_at - now).total_seconds() / 60)
    return min(max(0, minutes), CODE_LIFETIME_MINUTES)


def retry_minutes(retry_at: datetime, now: datetime) -> int:
    """Whole minutes until the agent retries pairing, rounded up; the agent caps a retry at an
    hour, so a clock that jumps cannot show more."""
    minutes = math.ceil((retry_at - now).total_seconds() / 60)
    return min(max(0, minutes), 60)


def countdown(minutes: int) -> str:
    if minutes <= 0:
        return "Code expired. Getting a new one…"
    return f"Code expires in {minutes} minute{'s' if minutes != 1 else ''}"


def network_line(network: Network) -> str:
    match network.kind:
        case "ethernet":
            return f"Ethernet {network.address}" if network.address else "Ethernet, no address"
        case "wifi":
            return f"Wi-Fi {network.ssid}" if network.ssid else "Wi-Fi"
        case "none":
            return "No network: connect a cable"


def wrap(text: str, font: ImageFont.FreeTypeFont, width: int) -> list[str]:
    """Greedy word wrap to `width` pixels; a word wider than a line is broken by characters."""
    lines: list[str] = []
    line = ""
    for word in text.split(" "):
        candidate = f"{line} {word}" if line else word
        if font.getlength(candidate) <= width:
            line = candidate
            continue
        if line:
            lines.append(line)
        line = ""
        for char in word:
            if line and font.getlength(line + char) > width:
                lines.append(line)
                line = ""
            line += char
    if line:
        lines.append(line)
    return lines


def _qr_image(data: str, short_edge: int) -> Image.Image:
    """Black modules on white with a 4-module quiet zone, scaled by a whole number of pixels."""
    code = segno.make(data, error="m", boost_error=False, micro=False)
    modules = code.symbol_size(scale=1, border=QR_BORDER)[0]
    scale = max(
        math.floor(QR_TARGET_SHARE * short_edge / modules),
        math.ceil(QR_MIN_SHARE * short_edge / modules),
    )
    tile = Image.new("L", (modules, modules), 255)
    tile.putdata([0 if dark else 255 for row in code.matrix_iter(border=QR_BORDER) for dark in row])
    return tile.resize((modules * scale, modules * scale), Image.Resampling.NEAREST).convert("RGB")


@cache
def _logo(size: int) -> Image.Image:
    return _asset("logo.png").resize((size, size), Image.Resampling.LANCZOS)


def _wordmark(canvas: "_Canvas", margin: int) -> None:
    """The logo and "Signora" in the header; recorded as one box."""
    short = min(canvas.width, canvas.height)
    logo = _logo(round(0.1 * short))
    canvas.paste("wordmark", logo, (margin, margin), logo)
    font = _font(SANS_BOLD, round(0.055 * short))
    gap = round(0.02 * short)
    middle = margin + logo.height // 2
    text_at = (margin + logo.width + gap, middle)
    canvas.draw.text(text_at, "Signora", font=font, fill=TEXT, anchor="lm")
    text_box = canvas.draw.textbbox(text_at, "Signora", font=font, anchor="lm")
    canvas.boxes["wordmark"] = _union(canvas.boxes["wordmark"], text_box)


def _footer(canvas: "_Canvas", margin: int, parts: list[str]) -> int:
    """Muted text at the bottom (network line, hostname, player version); returns its top.

    One line when it fits. Otherwise (a long Wi-Fi name, or the narrow portrait layout) two:
    the network line, then hostname and version. Only the network line and the hostname are cut
    short with an ellipsis, never the version, which is what support asks for.
    """
    font = _font(SANS, round(0.026 * min(canvas.width, canvas.height)))
    width = canvas.width - 2 * margin
    separator = " · "
    parts = [part for part in parts if part]
    version = parts[-1]
    one_line = separator.join(parts)
    if font.getlength(one_line) <= width:
        lines, prefix = [one_line], one_line.removesuffix(version)
    else:
        hostname = separator.join(parts[1:-1])
        room = width - font.getlength(version + separator)
        if hostname and room >= font.getlength("…"):
            prefix = _ellipsize(hostname, font, round(room)) + separator
        else:
            prefix = ""
        # Last resort for an absurdly long version: nothing may cross the right margin.
        version = _ellipsize(version, font, width)
        lines = [_ellipsize(parts[0], font, width), prefix + version]
    top = canvas.height - margin - _block_height(lines, font)
    canvas.lines("footer", (margin, top), lines, font, MUTED)
    last_top = top + (len(lines) - 1) * _line_height(font)
    x = margin + round(font.getlength(prefix))
    canvas.boxes["footer_version"] = canvas.draw.textbbox((x, last_top), version, font=font)
    return top


def _fit_lines(
    text: str, name: str, width: int, *, largest: int, smallest: int, max_lines: int
) -> tuple[ImageFont.FreeTypeFont, list[str]]:
    """The largest size at which `text` wraps into at most two lines without breaking a word;
    below `smallest`, up to `max_lines` lines (words broken if need be) with the last one cut
    short."""
    size = largest
    while size > smallest:
        font = _font(name, size)
        lines = wrap(text, font, width)
        if len(lines) <= 2 and all(font.getlength(word) <= width for word in text.split(" ")):
            return font, lines
        size = math.floor(size * 0.9)
    font = _font(name, smallest)
    lines = wrap(text, font, width)
    if len(lines) > max_lines:
        rest = _remainder(text, lines[: max_lines - 1])
        lines = [*lines[: max_lines - 1], _ellipsize(rest, font, width)]
    return font, lines


def _remainder(text: str, lines: list[str]) -> str:
    """`text` after the leading `lines` of its wrap, with its own spacing (a word broken across
    lines has no space in it)."""
    rest = text.lstrip(" ")
    for line in lines:
        rest = rest.removeprefix(line).lstrip(" ")
    return rest


def _fit_font(name: str, text: str, width: int, size: int) -> ImageFont.FreeTypeFont:
    font = _font(name, size)
    while size > 1 and font.getlength(text) > width:
        size -= 2
        font = _font(name, size)
    return font


def _ellipsize(text: str, font: ImageFont.FreeTypeFont, width: int) -> str:
    if font.getlength(text) <= width:
        return text
    while text and font.getlength(text + "…") > width:
        text = text[:-1]
    return text + "…"


def _block_height(lines: list[str], font: ImageFont.FreeTypeFont) -> int:
    return len(lines) * _line_height(font)


def _line_height(font: ImageFont.FreeTypeFont) -> int:
    ascent, descent = font.getmetrics()
    return round((ascent + descent) * 1.15)


@cache
def _font(name: str, size: int) -> ImageFont.FreeTypeFont:
    try:
        return ImageFont.truetype(FONT_DIR / name, size)
    except OSError:
        return ImageFont.load_default(size)  # type: ignore[return-value]


class _Canvas:
    """An image in logical orientation that records the box of each element it draws."""

    def __init__(self, width: int, height: int) -> None:
        self.width, self.height = width, height
        self.image = Image.new("RGB", (width, height), BACKGROUND)
        self.draw = ImageDraw.Draw(self.image)
        self.boxes: dict[str, Box] = {}

    def paste(
        self, name: str, image: Image.Image, at: tuple[int, int], mask: Image.Image | None = None
    ) -> None:
        self.image.paste(image, at, mask)
        self.boxes[name] = (at[0], at[1], at[0] + image.width, at[1] + image.height)

    def lines(
        self,
        name: str,
        at: tuple[int, int],
        lines: list[str],
        font: ImageFont.FreeTypeFont,
        colour: tuple[int, int, int],
        centre: int | None = None,
    ) -> int:
        """Draws `lines` from `at` (or centred on x = `centre`); returns the y below them."""
        x, y = at
        box: Box | None = None
        for line in lines:
            if centre is None:
                xy, anchor = (x, y), "la"
            else:
                xy, anchor = (centre, y), "ma"
            self.draw.text(xy, line, font=font, fill=colour, anchor=anchor)
            drawn = self.draw.textbbox(xy, line, font=font, anchor=anchor)
            box = drawn if box is None else _union(box, drawn)
            y += _line_height(font)
        if box is not None:
            self.boxes[name] = box
        return y

    def finish(self, rotation: int) -> Rendered:
        image = self.image.transpose(_TRANSPOSE[rotation]) if rotation else self.image
        return Rendered(image, (self.width, self.height), self.boxes)


def _union(a: Box, b: Box) -> Box:
    return (min(a[0], b[0]), min(a[1], b[1]), max(a[2], b[2]), max(a[3], b[3]))
