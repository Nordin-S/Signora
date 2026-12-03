import json
from collections.abc import Callable
from datetime import UTC, datetime, timedelta, timezone
from uuid import UUID
from zoneinfo import ZoneInfo

import pytest

from signora_common.ipc import (
    MAX_ACK_EVENT_IDS,
    MAX_LINE_BYTES,
    Ack,
    Activate,
    Activated,
    ActivationFailed,
    Display,
    Hello,
    ItemError,
    MessageTooLarge,
    Network,
    PlayEnded,
    PlayStarted,
    ShowBlack,
    ShowIdle,
    ShowPairing,
    ShowPairingUnavailable,
    Status,
    decode_agent_message,
    decode_renderer_message,
    encode,
)

MANIFEST = "sha256:" + "9f2c" * 16
ASSET = "sha256:" + "abc1" * 16
EVENT = UUID("0193a1c2-9000-7000-8000-000000000001")
ITEM = UUID("0193a1c2-8100-7000-8000-000000000001")
AD = UUID("0193a1c2-5000-7000-8000-0000000000a1")
DEPLOYMENT = UUID("0193a1c2-7d00-7e4b-9a51-6b0f3f8c2a10")
T0 = datetime(2026, 11, 15, 10, 0, 0, tzinfo=UTC)
T1 = datetime(2026, 11, 15, 10, 0, 15, 3000, tzinfo=UTC)

HELLO = Hello(renderer_version="1.0.0", mpv_version="0.40.0", pid=812)
STATUS = Status(
    state="playing",
    manifest_hash=MANIFEST,
    item_id=ITEM,
    display=Display(connected=True, width=1920, height=1080, refresh_hz=60.0),
)
PLAY_STARTED = PlayStarted(event_id=EVENT, item_id=ITEM, started_at=T0)
PLAY_ENDED = PlayEnded(
    id=EVENT,
    deployment_id=DEPLOYMENT,
    manifest_hash=MANIFEST,
    item_id=ITEM,
    advertisement_id=AD,
    asset_checksum=ASSET,
    started_at=T0,
    ended_at=T1,
    duration_ms=15003,
    status="completed",
    error_code=None,
    clock_synced=True,
)
ITEM_ERROR = ItemError(item_id=ITEM, checksum=ASSET, code="decode_failed", detail="mpv: end-file")
ETHERNET = Network(kind="ethernet", address="10.0.0.12", ssid=None)
PAIRING = ShowPairing(
    display_code="7KQ3-M9XD",
    claim_url="https://app.example.com/devices/claim#code=7KQ3M9XD",
    expires_at=T0,
    network=Network(kind="ethernet", address="10.0.0.12", ssid=None),
    dashboard_hint="app.example.com",
)
IDLE = ShowIdle(device_name="Lobby", rotation=90, network=ETHERNET)
ACK = Ack(event_ids=[EVENT])

RENDERER_MESSAGES = [
    HELLO,
    STATUS,
    Status(
        state="pairing",
        manifest_hash=None,
        item_id=None,
        display=Display(connected=False, width=None, height=None, refresh_hz=None),
    ),
    Activated(manifest_hash=MANIFEST),
    ActivationFailed(manifest_hash=MANIFEST, reason="first item failed to open"),
    PLAY_STARTED,
    PLAY_ENDED,
    ITEM_ERROR,
]
UNAVAILABLE = ShowPairingUnavailable(retry_at=T0, network=ETHERNET)
AGENT_MESSAGES = [Activate(manifest_hash=MANIFEST), PAIRING, UNAVAILABLE, IDLE, ShowBlack(), ACK]


def line(obj: object) -> bytes:
    return json.dumps(obj).encode() + b"\n"


def changed(message: object, *, drop: tuple[str, ...] = (), **fields: object) -> bytes:
    """The message's wire form with fields dropped or replaced (camelCase names)."""
    wire = json.loads(encode(message))  # type: ignore[arg-type]
    for name in drop:
        del wire[name]
    wire.update(fields)
    return line(wire)


@pytest.mark.parametrize("message", RENDERER_MESSAGES, ids=lambda m: m.type)
def test_renderer_messages_round_trip(message: object) -> None:
    assert decode_renderer_message(encode(message)) == message  # type: ignore[arg-type]


@pytest.mark.parametrize("message", AGENT_MESSAGES, ids=lambda m: m.type)
def test_agent_messages_round_trip(message: object) -> None:
    assert decode_agent_message(encode(message)) == message  # type: ignore[arg-type]


def test_wire_format_is_one_camel_case_json_line() -> None:
    encoded = encode(ITEM_ERROR)

    assert encoded.endswith(b"\n")
    assert encoded.count(b"\n") == 1
    assert json.loads(encoded) == {
        "type": "item_error",
        "itemId": str(ITEM),
        "checksum": ASSET,
        "code": "decode_failed",
        "detail": "mpv: end-file",
    }


def test_decodes_the_documented_play_ended_shape() -> None:
    # api-spec.md §8.6, plus the message type.
    documented = {
        "type": "play_ended",
        "id": str(EVENT),
        "deploymentId": str(DEPLOYMENT),
        "manifestHash": MANIFEST,
        "itemId": str(ITEM),
        "advertisementId": str(AD),
        "assetChecksum": ASSET,
        "startedAt": "2026-11-15T10:00:00.000Z",
        "endedAt": "2026-11-15T10:00:15.003Z",
        "durationMs": 15003,
        "status": "completed",
        "errorCode": None,
        "clockSynced": True,
    }

    assert decode_renderer_message(line(documented)) == PLAY_ENDED


def test_each_side_rejects_the_other_sides_messages() -> None:
    with pytest.raises(ValueError):
        decode_renderer_message(encode(Activate(manifest_hash=MANIFEST)))
    with pytest.raises(ValueError):
        decode_agent_message(encode(Activated(manifest_hash=MANIFEST)))


# Timestamps


def test_timestamps_are_encoded_in_utc_with_z() -> None:
    assert json.loads(encode(PLAY_STARTED))["startedAt"] == "2026-11-15T10:00:00Z"
    assert json.loads(encode(PLAY_ENDED))["endedAt"] == "2026-11-15T10:00:15.003000Z"


def test_a_zero_offset_is_accepted_and_re_encoded_as_z() -> None:
    decoded = decode_renderer_message(changed(PLAY_STARTED, startedAt="2026-11-15T10:00:00+00:00"))

    assert decoded == PLAY_STARTED
    assert b'"startedAt":"2026-11-15T10:00:00Z"' in encode(decoded)


def test_a_zone_at_offset_zero_is_encoded_as_z() -> None:
    london_winter = datetime(2026, 11, 15, 10, 0, tzinfo=ZoneInfo("Europe/London"))

    message = PlayStarted(event_id=EVENT, item_id=ITEM, started_at=london_winter)

    assert json.loads(encode(message))["startedAt"] == "2026-11-15T10:00:00Z"


def test_building_a_message_with_a_non_utc_time_fails() -> None:
    with pytest.raises(ValueError, match="UTC"):
        PlayStarted(
            event_id=EVENT,
            item_id=ITEM,
            started_at=datetime(2026, 11, 15, 15, 0, tzinfo=timezone(timedelta(hours=5))),
        )


def _network(kind: str, address: str | None = None, ssid: str | None = None) -> bytes:
    return changed(PAIRING, network={"kind": kind, "address": address, "ssid": ssid})


def _display(connected: bool, mode: tuple[int, int, float] | tuple[None, None, None]) -> bytes:
    width, height, refresh_hz = mode
    display = {"connected": connected, "width": width, "height": height, "refreshHz": refresh_hz}
    return changed(STATUS, display=display)


def _activate(manifest_hash: str) -> bytes:
    return line({"type": "activate", "manifestHash": manifest_hash})


R, A = decode_renderer_message, decode_agent_message
_NET = {"kind": "ethernet", "address": "10.0.0.12", "ssid": None}

# Each case: (decoder, line). Every line is a valid message with one thing wrong.
INVALID: dict[str, tuple[Callable[[bytes], object], bytes]] = {
    # strict types: no coercion
    "pid as string": (R, changed(HELLO, pid="812")),
    "pid as bool": (R, changed(HELLO, pid=True)),
    "pid as float": (R, changed(HELLO, pid=812.0)),
    "durationMs as string": (R, changed(PLAY_ENDED, durationMs="15003")),
    "clockSynced as int": (R, changed(PLAY_ENDED, clockSynced=1)),
    "rotation as float": (A, changed(IDLE, rotation=90.0)),
    "rotation as string": (A, changed(IDLE, rotation="90")),
    "rotation off the four": (A, changed(IDLE, rotation=45)),
    # aliases only
    "snake_case key": (R, changed(HELLO, drop=("rendererVersion",), renderer_version="1.0.0")),
    "unknown field": (A, line({"type": "show_black", "extra": 1})),
    "unknown type": (A, line({"type": "screenshot"})),
    "no type": (A, line({})),
    "not json": (A, b"not json\n"),
    # timestamps
    "time as number": (R, changed(PLAY_STARTED, startedAt=1763200800)),
    "time without zone": (R, changed(PLAY_STARTED, startedAt="2026-11-15T10:00:00")),
    "time at +05:00": (R, changed(PLAY_STARTED, startedAt="2026-11-15T15:00:00+05:00")),
    "expiresAt at -02:00": (A, changed(PAIRING, expiresAt="2026-11-15T08:00:00-02:00")),
    # UUIDs: canonical lowercase 8-4-4-4-12 only
    "braced UUID": (R, changed(PLAY_STARTED, eventId=f"{{{EVENT}}}")),
    "dashless UUID": (R, changed(PLAY_STARTED, eventId=EVENT.hex)),
    "uppercase UUID": (R, changed(PLAY_STARTED, eventId=str(EVENT).upper())),
    "URN UUID": (R, changed(PLAY_STARTED, eventId=EVENT.urn)),
    "ack ID not a UUID": (A, changed(ACK, eventIds=["1"])),
    # checksums (security.md MEDIA-5)
    "uppercase checksum": (A, _activate(MANIFEST.upper())),
    "short checksum": (A, _activate("sha256:9f2c")),
    "bare hex checksum": (A, _activate("9f2c" * 16)),
    "traversal checksum": (A, _activate("sha256:../../identity/device_key")),
    "checksum with newline": (A, _activate(MANIFEST + "\n")),
    # repeated keys
    "repeated type": (A, b'{"type": "show_black", "type": "ack", "eventIds": []}\n'),
    "repeated nested key": (
        A,
        changed(PAIRING).replace(b'"kind": "ethernet"', b'"kind": "ethernet", "kind": "none"'),
    ),
    # display and status rules
    "disconnected display with a mode": (R, _display(False, (1920, 1080, 60.0))),
    "connected display without a mode": (R, _display(True, (None, None, None))),
    "playing without itemId": (R, changed(STATUS, itemId=None)),
    "playing without manifestHash": (R, changed(STATUS, manifestHash=None)),
    "idle with manifestHash": (R, changed(STATUS, state="idle", itemId=None)),
    "fallback with itemId": (R, changed(STATUS, state="fallback")),
    "unknown state": (R, changed(STATUS, state="desktop")),
    # bounded text without control characters
    "detail with newline": (R, changed(ITEM_ERROR, detail="a\nb")),
    "detail with escape": (R, changed(ITEM_ERROR, detail="\x1b[2J")),
    "detail with C1 control": (R, changed(ITEM_ERROR, detail="a\x85b")),
    "detail too long": (R, changed(ITEM_ERROR, detail="x" * 501)),
    "reason too long": (R, changed(RENDERER_MESSAGES[4], reason="x" * 501)),
    "errorCode too long": (R, changed(PLAY_ENDED, errorCode="x" * 65)),
    "version with tab": (R, changed(HELLO, mpvVersion="0.40\t")),
    "empty device name": (A, changed(IDLE, deviceName="")),
    "device name too long": (A, changed(IDLE, deviceName="x" * 101)),
    "device name with newline": (A, changed(IDLE, deviceName="Lobby\nHacked")),
    # pairing screen fields
    "display code lowercase": (A, changed(PAIRING, displayCode="7kq3-m9xd")),
    "display code without dash": (A, changed(PAIRING, displayCode="7KQ3M9XD")),
    "display code with I": (A, changed(PAIRING, displayCode="7KQ3-M9XI")),
    "display code too long": (A, changed(PAIRING, displayCode="7KQ3-M9XD0")),
    "claim URL over ftp": (A, changed(PAIRING, claimUrl="ftp://app.example.com/devices/claim")),
    "claim URL over http with user info": (A, changed(PAIRING, claimUrl="http://u@10.0.0.5/x")),
    "claim URL without host": (A, changed(PAIRING, claimUrl="https:///devices/claim")),
    "claim URL with user info": (A, changed(PAIRING, claimUrl="https://u:p@app.example.com/x")),
    "claim URL with space": (A, changed(PAIRING, claimUrl="https://app.example.com/a b")),
    "claim URL not a URL": (A, changed(PAIRING, claimUrl="u")),
    "hint with path": (A, changed(PAIRING, dashboardHint="app.example.com/x")),
    "hint with space": (A, changed(PAIRING, dashboardHint="app example.com")),
    "hint with leading dash": (A, changed(PAIRING, dashboardHint="-app.example.com")),
    "address out of range": (A, _network("ethernet", address="10.0.0.256")),
    "address with leading zero": (A, _network("ethernet", address="010.0.0.12")),
    "address is IPv6": (A, _network("ethernet", address="fe80::1")),
    "ssid with newline": (A, _network("wifi", ssid="Cafe\nFree")),
    "ssid too long": (A, _network("wifi", ssid="x" * 33)),
    "idle without network": (A, changed(IDLE, drop=("network",))),
    "idle with bad address": (A, changed(IDLE, network={**_NET, "address": "10.0.0.256"})),
    "unavailable without retryAt": (A, changed(UNAVAILABLE, drop=("retryAt",))),
    "unavailable retryAt not UTC": (A, changed(UNAVAILABLE, retryAt="2026-11-15T08:00:00-02:00")),
    # an ack fits one line
    "ack over 1,000 IDs": (A, changed(ACK, eventIds=[str(EVENT)] * (MAX_ACK_EVENT_IDS + 1))),
    # framing: one message per line
    "CRLF terminator": (A, encode(ShowBlack()).replace(b"\n", b"\r\n")),
    "blank line after": (A, encode(ShowBlack()) + b"\n"),
    "line break inside": (A, b'{"type":\n"show_black"}\n'),
}


@pytest.mark.parametrize(("decode", "payload"), INVALID.values(), ids=INVALID.keys())
def test_rejects_invalid_messages(decode: Callable[[bytes], object], payload: bytes) -> None:
    with pytest.raises(ValueError):
        decode(payload)


VALID_VARIANTS: dict[str, tuple[Callable[[bytes], object], bytes]] = {
    "fallback image of a manifest": (R, changed(STATUS, state="fallback", itemId=None)),
    "fallback without a manifest": (
        R,
        changed(STATUS, state="fallback", itemId=None, manifestHash=None),
    ),
    "black": (R, changed(STATUS, state="black", itemId=None, manifestHash=None)),
    "Wi-Fi network": (A, _network("wifi", address="192.168.1.20", ssid="Café")),
    "no network": (A, _network("none")),
    "single-label hint": (A, changed(PAIRING, dashboardHint="localhost")),
    "claim URL over http on the LAN": (
        A,
        changed(PAIRING, claimUrl="http://10.0.0.5:5173/devices/claim#code=7KQ3M9XD"),
    ),
}


@pytest.mark.parametrize(("decode", "payload"), VALID_VARIANTS.values(), ids=VALID_VARIANTS.keys())
def test_accepts_valid_variants(decode: Callable[[bytes], object], payload: bytes) -> None:
    decode(payload)


def test_an_ack_of_the_maximum_size_fits_one_line() -> None:
    message = Ack(event_ids=[EVENT] * MAX_ACK_EVENT_IDS)

    assert decode_agent_message(encode(message)) == message


def test_rejects_a_line_over_64_kib_before_parsing() -> None:
    oversized = b'{"type": "ack", "eventIds": []' + b" " * MAX_LINE_BYTES + b"}\n"

    with pytest.raises(MessageTooLarge):
        decode_agent_message(oversized)


def test_accepts_a_line_of_exactly_64_kib() -> None:
    prefix = b'{"type": "show_black"'
    exact = prefix + b" " * (MAX_LINE_BYTES - len(prefix) - 2) + b"}\n"
    assert len(exact) == MAX_LINE_BYTES

    assert decode_agent_message(exact) == ShowBlack()


def test_refuses_to_encode_a_message_over_64_kib() -> None:
    # Validation caps every field, so only an unvalidated model can get this large.
    message = ActivationFailed.model_construct(manifest_hash=MANIFEST, reason="x" * MAX_LINE_BYTES)

    with pytest.raises(MessageTooLarge):
        encode(message)
