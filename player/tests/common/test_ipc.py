import json
from datetime import UTC, datetime
from uuid import UUID

import pytest

from signora_common.ipc import (
    MAX_LINE_BYTES,
    Ack,
    Activate,
    Activated,
    ActivationFailed,
    Display,
    Hello,
    ItemError,
    MessageTooLarge,
    PairingNetwork,
    PlayEnded,
    PlayStarted,
    ShowBlack,
    ShowIdle,
    ShowPairing,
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
DISPLAY = Display(connected=True, width=1920, height=1080, refresh_hz=60.0)

RENDERER_MESSAGES = [
    Hello(renderer_version="1.0.0", mpv_version="0.40.0", pid=812),
    Status(state="playing", manifest_hash=MANIFEST, item_id=ITEM, display=DISPLAY),
    Status(
        state="pairing",
        manifest_hash=None,
        item_id=None,
        display=Display(connected=False, width=None, height=None, refresh_hz=None),
    ),
    Activated(manifest_hash=MANIFEST),
    ActivationFailed(manifest_hash=MANIFEST, reason="first item failed to open"),
    PlayStarted(event_id=EVENT, item_id=ITEM, started_at=T0),
    PlayEnded(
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
    ),
    ItemError(item_id=ITEM, checksum=ASSET, code="decode_failed", detail="mpv: end-file error"),
]

AGENT_MESSAGES = [
    Activate(manifest_hash=MANIFEST),
    ShowPairing(
        display_code="7KQ3-M9XD",
        claim_url="https://app.example.com/devices/claim#code=7KQ3M9XD",
        expires_at=T0,
        network=PairingNetwork(kind="ethernet", address="10.0.0.12", ssid=None),
        dashboard_hint="app.example.com",
    ),
    ShowIdle(device_name="Lobby", rotation=90),
    ShowBlack(),
    Ack(event_ids=[EVENT]),
]


@pytest.mark.parametrize("message", RENDERER_MESSAGES, ids=lambda m: m.type)
def test_renderer_messages_round_trip(message: object) -> None:
    assert decode_renderer_message(encode(message)) == message  # type: ignore[arg-type]


@pytest.mark.parametrize("message", AGENT_MESSAGES, ids=lambda m: m.type)
def test_agent_messages_round_trip(message: object) -> None:
    assert decode_agent_message(encode(message)) == message  # type: ignore[arg-type]


def test_wire_format_is_one_camel_case_json_line() -> None:
    line = encode(
        ItemError(item_id=ITEM, checksum=ASSET, code="open_failed", detail="line 1\nline 2")
    )

    assert line.endswith(b"\n")
    assert line.count(b"\n") == 1
    assert json.loads(line) == {
        "type": "item_error",
        "itemId": str(ITEM),
        "checksum": ASSET,
        "code": "open_failed",
        "detail": "line 1\nline 2",
    }


def test_timestamps_are_utc_iso_8601_with_z() -> None:
    wire = json.loads(encode(PlayStarted(event_id=EVENT, item_id=ITEM, started_at=T0)))

    assert wire["startedAt"] == "2026-11-15T10:00:00Z"


def test_decodes_the_documented_play_ended_shape() -> None:
    # api-spec.md §8.6, plus the message type.
    line = json.dumps(
        {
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
    ).encode()

    assert decode_renderer_message(line) == RENDERER_MESSAGES[6]


def test_each_side_rejects_the_other_sides_messages() -> None:
    with pytest.raises(ValueError):
        decode_renderer_message(encode(Activate(manifest_hash=MANIFEST)))
    with pytest.raises(ValueError):
        decode_agent_message(encode(Activated(manifest_hash=MANIFEST)))


@pytest.mark.parametrize(
    "payload",
    [
        b"not json",
        b"{}",
        b'{"type": "screenshot"}',
        # unknown field
        b'{"type": "show_black", "extra": 1}',
        # checksums: uppercase, short, bare hex, path traversal (security.md MEDIA-5)
        b'{"type": "activate", "manifestHash": "sha256:' + b"9F2C" * 16 + b'"}',
        b'{"type": "activate", "manifestHash": "sha256:9f2c"}',
        b'{"type": "activate", "manifestHash": "' + b"9f2c" * 16 + b'"}',
        b'{"type": "activate", "manifestHash": "sha256:../../identity/device_key"}',
        b'{"type": "activate", "manifestHash": "sha256:' + b"9f2c" * 16 + b'\\n"}',
        # rotation outside the four values
        b'{"type": "show_idle", "deviceName": "Lobby", "rotation": 45}',
        # timestamp without a time zone
        b'{"type": "show_pairing", "displayCode": "7KQ3-M9XD", "claimUrl": "u",'
        b' "expiresAt": "2026-11-15T10:00:00", "dashboardHint": "h",'
        b' "network": {"kind": "none", "address": null, "ssid": null}}',
        # event IDs must be UUIDs
        b'{"type": "ack", "eventIds": ["1"]}',
    ],
)
def test_agent_side_rejects_invalid_messages(payload: bytes) -> None:
    with pytest.raises(ValueError):
        decode_agent_message(payload)


def test_rejects_unknown_renderer_state() -> None:
    line = encode(Status(state="idle", manifest_hash=None, item_id=None, display=DISPLAY))

    with pytest.raises(ValueError):
        decode_renderer_message(line.replace(b'"idle"', b'"desktop"'))


def test_rejects_a_line_over_64_kib_before_parsing() -> None:
    line = b'{"type": "ack", "eventIds": []' + b" " * MAX_LINE_BYTES + b"}\n"

    with pytest.raises(MessageTooLarge):
        decode_agent_message(line)


def test_accepts_a_line_of_exactly_64_kib() -> None:
    prefix = b'{"type": "show_black"'
    line = prefix + b" " * (MAX_LINE_BYTES - len(prefix) - 2) + b"}\n"
    assert len(line) == MAX_LINE_BYTES

    assert decode_agent_message(line) == ShowBlack()


def test_refuses_to_encode_a_message_over_64_kib() -> None:
    message = Ack(event_ids=[EVENT] * 2000)  # about 78 KB

    with pytest.raises(MessageTooLarge):
        encode(message)
