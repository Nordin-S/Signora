"""Agent ↔ renderer IPC messages and framing (player-spec.md §8).

Newline-delimited JSON over `/run/signora/agent.sock`, one message per line, at most
`MAX_LINE_BYTES` per line including the newline. Field names are camelCase on the wire and
snake_case in Python. Agent and renderer ship in one release, so the decoders are strict: they
reject unknown message types, unknown or repeated keys, snake_case keys and values that would need
coercion.
"""

import ipaddress
import json
import re
from datetime import UTC, datetime, timedelta
from typing import Annotated, Any, Literal, Self
from urllib.parse import urlsplit
from uuid import UUID

from pydantic import (
    AfterValidator,
    AwareDatetime,
    BaseModel,
    BeforeValidator,
    ConfigDict,
    Field,
    NonNegativeInt,
    PlainSerializer,
    PositiveInt,
    StringConstraints,
    TypeAdapter,
    ValidationError,
    model_validator,
)
from pydantic.alias_generators import to_camel

MAX_LINE_BYTES = 64 * 1024
# An ack must fit in one line: 1,000 UUIDs are about 39 KB.
MAX_ACK_EVENT_IDS = 1000

# `sha256:` + 64 lowercase hex, as in the API and the manifest (sync-protocol.md §6.2).
Checksum = Annotated[str, StringConstraints(pattern=r"^sha256:[0-9a-f]{64}$")]

_UUID_TEXT = re.compile(r"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}")


def _canonical_uuid(value: object) -> object:
    # Pydantic also parses braced, dashless and URN forms; on the wire only the canonical one.
    if isinstance(value, str) and not _UUID_TEXT.fullmatch(value):
        raise ValueError("UUID must be lowercase 8-4-4-4-12 hex")
    return value


Uuid = Annotated[UUID, BeforeValidator(_canonical_uuid)]


def _require_utc(value: datetime) -> datetime:
    if value.utcoffset() != timedelta(0):
        raise ValueError("timestamp must be UTC")
    return value.astimezone(UTC)


def _format_utc(value: datetime) -> str:
    return value.astimezone(UTC).isoformat().removesuffix("+00:00") + "Z"


# ISO 8601 in UTC (`Z` or `+00:00` on input, `Z` on output); other offsets are rejected.
Timestamp = Annotated[
    AwareDatetime,
    AfterValidator(_require_utc),
    PlainSerializer(_format_utc, return_type=str, when_used="json"),
]

# One line of text without control characters (C0, DEL, C1), so nothing drawn on screen or
# logged can carry a newline or a terminal escape.
_NO_CONTROLS = r"^[^\x00-\x1f\x7f-\x9f]*$"


def _text(max_length: int, min_length: int = 0) -> Any:
    return Annotated[
        str,
        StringConstraints(min_length=min_length, max_length=max_length, pattern=_NO_CONTROLS),
    ]


Version = _text(100)
Ssid = _text(32)  # 802.11 caps an SSID at 32 bytes
DeviceName = _text(100, min_length=1)  # device.name (database-schema.md §2.2)
ErrorCode = _text(64)
Reason = _text(500)


def _ipv4(value: str) -> str:
    if str(ipaddress.IPv4Address(value)) != value:
        raise ValueError("IPv4 address must be in dotted-decimal form")
    return value


def _web_url(value: str) -> str:
    parts = urlsplit(value)
    # http too: the dev stack runs over plain http, and transport security is enforced where the
    # agent talks to the server (allow_insecure_http), not here.
    if (
        parts.scheme not in ("http", "https")
        or not parts.hostname
        or parts.username
        or parts.password
    ):
        raise ValueError("must be an http(s) URL with a host and no user info")
    return value


def _rotation(value: int) -> int:
    if value not in (0, 90, 180, 270):
        raise ValueError("rotation must be 0, 90, 180 or 270")
    return value


# An int, not a Literal: a Literal also matches 90.0, even in strict mode.
Rotation = Annotated[int, AfterValidator(_rotation)]

_HOST_LABEL = r"[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?"

# Crockford base32 without I L O U, shown as XXXX-XXXX (sync-protocol.md §3.2).
DisplayCode = Annotated[
    str, StringConstraints(pattern=r"^[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}$")
]
Ipv4 = Annotated[str, StringConstraints(max_length=15), AfterValidator(_ipv4)]
WebUrl = Annotated[
    str, StringConstraints(max_length=2048, pattern=r"^[\x21-\x7e]+$"), AfterValidator(_web_url)
]
Hostname = Annotated[
    str, StringConstraints(max_length=253, pattern=rf"^{_HOST_LABEL}(?:\.{_HOST_LABEL})*$")
]


class _Message(BaseModel):
    # Python code builds messages by field name; the decoders below accept aliases only.
    model_config = ConfigDict(
        alias_generator=to_camel,
        validate_by_name=True,
        validate_by_alias=True,
        serialize_by_alias=True,
        extra="forbid",
        frozen=True,
        strict=True,
    )


class Display(_Message):
    """The output. Mode fields are set exactly when a display is connected."""

    connected: bool
    width: PositiveInt | None
    height: PositiveInt | None
    refresh_hz: Annotated[float, Field(gt=0)] | None

    @model_validator(mode="after")
    def _mode_matches_connection(self) -> Self:
        mode = (self.width, self.height, self.refresh_hz)
        if self.connected and None in mode:
            raise ValueError("a connected display needs width, height and refreshHz")
        if not self.connected and mode != (None, None, None):
            raise ValueError("a disconnected display has no width, height or refreshHz")
        return self


class Network(_Message):
    """The network line on the pairing and idle screens (player-spec.md §7.4)."""

    kind: Literal["ethernet", "wifi", "none"]
    address: Ipv4 | None
    ssid: Ssid | None  # Wi-Fi only


# Renderer → agent


class Hello(_Message):
    type: Literal["hello"] = "hello"
    renderer_version: Version
    mpv_version: Version
    pid: PositiveInt


class Status(_Message):
    """Sent on every change and every 10 s.

    `playing` names the manifest and the item on screen. `fallback` shows no item, and names the
    manifest only when its fallback image is shown. `pairing`, `idle` and `black` name neither.
    """

    type: Literal["status"] = "status"
    state: Literal["pairing", "idle", "playing", "fallback", "black"]
    manifest_hash: Checksum | None
    item_id: Uuid | None
    display: Display

    @model_validator(mode="after")
    def _fields_match_state(self) -> Self:
        if self.state == "playing":
            if self.manifest_hash is None or self.item_id is None:
                raise ValueError("playing needs manifestHash and itemId")
        elif self.item_id is not None:
            raise ValueError(f"{self.state} has no itemId")
        elif self.state != "fallback" and self.manifest_hash is not None:
            raise ValueError(f"{self.state} has no manifestHash")
        return self


class Activated(_Message):
    """The first item of the activated manifest started."""

    type: Literal["activated"] = "activated"
    manifest_hash: Checksum


class ActivationFailed(_Message):
    type: Literal["activation_failed"] = "activation_failed"
    manifest_hash: Checksum
    reason: Reason


class PlayStarted(_Message):
    type: Literal["play_started"] = "play_started"
    event_id: Uuid
    item_id: Uuid
    started_at: Timestamp


class PlayEnded(_Message):
    """A proof-of-play event, field for field as uploaded (api-spec.md §8.6)."""

    type: Literal["play_ended"] = "play_ended"
    id: Uuid  # the eventId of the matching play_started
    deployment_id: Uuid
    manifest_hash: Checksum
    item_id: Uuid
    advertisement_id: Uuid
    asset_checksum: Checksum
    started_at: Timestamp
    ended_at: Timestamp
    duration_ms: NonNegativeInt
    status: Literal["completed", "interrupted", "failed"]
    error_code: ErrorCode | None
    clock_synced: bool


class ItemError(_Message):
    type: Literal["item_error"] = "item_error"
    item_id: Uuid
    checksum: Checksum
    code: Literal["open_failed", "decode_failed", "suspect_file"]
    detail: Reason | None


# Agent → renderer


class Activate(_Message):
    """Switch to the deployment `active` points at, at the next item boundary."""

    type: Literal["activate"] = "activate"
    manifest_hash: Checksum


class ShowPairing(_Message):
    type: Literal["show_pairing"] = "show_pairing"
    display_code: DisplayCode
    claim_url: WebUrl
    expires_at: Timestamp  # on the device's clock
    network: Network
    dashboard_hint: Hostname  # dashboard host for the "go to … → Devices → Add device" line


class ShowPairingUnavailable(_Message):
    """No pairing code to show: the server refused a new one (`429`) or could not be reached.
    The agent retries at `retryAt`, on the device's clock (sync-protocol.md §3.2)."""

    type: Literal["show_pairing_unavailable"] = "show_pairing_unavailable"
    retry_at: Timestamp
    network: Network


class ShowIdle(_Message):
    type: Literal["show_idle"] = "show_idle"
    device_name: DeviceName
    rotation: Rotation
    network: Network


class ShowBlack(_Message):
    type: Literal["show_black"] = "show_black"


class Ack(_Message):
    """Proof-of-play events the agent has persisted; the renderer drops them from its queue.
    The agent acks a backlog in batches of at most MAX_ACK_EVENT_IDS."""

    type: Literal["ack"] = "ack"
    event_ids: Annotated[list[Uuid], Field(max_length=MAX_ACK_EVENT_IDS)]


RendererMessage = Annotated[
    Hello | Status | Activated | ActivationFailed | PlayStarted | PlayEnded | ItemError,
    Field(discriminator="type"),
]
AgentMessage = Annotated[
    Activate | ShowPairing | ShowPairingUnavailable | ShowIdle | ShowBlack | Ack,
    Field(discriminator="type"),
]

_renderer_messages: TypeAdapter[RendererMessage] = TypeAdapter(RendererMessage)
_agent_messages: TypeAdapter[AgentMessage] = TypeAdapter(AgentMessage)


class LineSplitter:
    """Cuts a byte stream into lines of at most MAX_LINE_BYTES, newline included. A longer line
    is dropped whole, without buffering more than the limit."""

    def __init__(self) -> None:
        self._buffer = bytearray()
        self._skipping = False  # inside a line that is already too long
        self.dropped = 0

    def feed(self, data: bytes) -> list[bytes]:
        self._buffer += data
        lines: list[bytes] = []
        while (end := self._buffer.find(b"\n")) >= 0:
            line = bytes(self._buffer[: end + 1])
            del self._buffer[: end + 1]
            if self._skipping or len(line) > MAX_LINE_BYTES:
                self._skipping = False
                self.dropped += 1
            else:
                lines.append(line)
        if len(self._buffer) >= MAX_LINE_BYTES:
            self._skipping = True
            self._buffer.clear()
        return lines


def describe_error(error: ValueError) -> str:
    """A decoding error for the log: the failing fields, never their values (a value could be a
    pairing code)."""
    if isinstance(error, ValidationError):
        return "; ".join(
            f"{'.'.join(str(part) for part in item['loc']) or 'message'}: {item['type']}"
            for item in error.errors(include_input=False, include_url=False)
        )
    return str(error)  # framing and JSON errors name a position or size, not the content


class MessageTooLarge(ValueError):
    """A line over MAX_LINE_BYTES; the reader drops it without parsing."""


def encode(message: _Message) -> bytes:
    """One message as a single newline-terminated line of UTF-8 JSON."""
    line = message.model_dump_json().encode() + b"\n"
    if len(line) > MAX_LINE_BYTES:
        raise MessageTooLarge(f"message is {len(line)} bytes")
    return line


def decode_renderer_message(line: bytes) -> RendererMessage:
    """Parse a line the renderer sent (used by the agent). Raises ValueError when invalid."""
    return _renderer_messages.validate_json(
        _payload(line), strict=True, by_alias=True, by_name=False
    )


def decode_agent_message(line: bytes) -> AgentMessage:
    """Parse a line the agent sent (used by the renderer). Raises ValueError when invalid."""
    return _agent_messages.validate_json(_payload(line), strict=True, by_alias=True, by_name=False)


def _payload(line: bytes) -> bytes:
    if len(line) > MAX_LINE_BYTES:
        raise MessageTooLarge(f"line is {len(line)} bytes")
    payload = line.removesuffix(b"\n")
    if b"\n" in payload or b"\r" in payload:
        raise ValueError("a line holds one message and no other line breaks")
    # Pydantic keeps the last of repeated keys; refuse them instead.
    json.loads(payload, object_pairs_hook=_reject_duplicate_keys)
    return payload


def _reject_duplicate_keys(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    result = dict(pairs)
    if len(result) != len(pairs):
        raise ValueError("repeated key in a JSON object")
    return result
