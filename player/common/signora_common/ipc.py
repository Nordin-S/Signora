"""Agent ↔ renderer IPC messages and framing (player-spec.md §8).

Newline-delimited JSON over `/run/signora/agent.sock`, one message per line, at most
`MAX_LINE_BYTES` per line including the newline. Field names are camelCase on the wire and
snake_case in Python. Agent and renderer ship in one release, so both sides reject unknown message
types and unknown fields instead of ignoring them.
"""

from typing import Annotated, Literal
from uuid import UUID

from pydantic import (
    AwareDatetime,
    BaseModel,
    ConfigDict,
    Field,
    NonNegativeInt,
    PositiveInt,
    StringConstraints,
    TypeAdapter,
)
from pydantic.alias_generators import to_camel

MAX_LINE_BYTES = 64 * 1024

# `sha256:` + 64 lowercase hex, as in the API and the manifest (sync-protocol.md §6.2).
Checksum = Annotated[str, StringConstraints(pattern=r"^sha256:[0-9a-f]{64}$")]


class _Message(BaseModel):
    model_config = ConfigDict(
        alias_generator=to_camel,
        validate_by_name=True,
        validate_by_alias=True,
        serialize_by_alias=True,
        extra="forbid",
        frozen=True,
    )


class Display(_Message):
    """The connected output. Mode fields are null while no display is connected."""

    connected: bool
    width: PositiveInt | None
    height: PositiveInt | None
    refresh_hz: Annotated[float, Field(gt=0)] | None


class PairingNetwork(_Message):
    """The network line on the pairing screen (player-spec.md §7.4)."""

    kind: Literal["ethernet", "wifi", "none"]
    address: str | None  # IPv4 address of the interface, if it has one
    ssid: str | None  # Wi-Fi only


# Renderer → agent


class Hello(_Message):
    type: Literal["hello"] = "hello"
    renderer_version: str
    mpv_version: str
    pid: PositiveInt


class Status(_Message):
    """Sent on every change and every 10 s."""

    type: Literal["status"] = "status"
    state: Literal["pairing", "idle", "playing", "fallback", "black"]
    manifest_hash: Checksum | None
    item_id: UUID | None
    display: Display


class Activated(_Message):
    """The first item of the activated manifest started."""

    type: Literal["activated"] = "activated"
    manifest_hash: Checksum


class ActivationFailed(_Message):
    type: Literal["activation_failed"] = "activation_failed"
    manifest_hash: Checksum
    reason: str


class PlayStarted(_Message):
    type: Literal["play_started"] = "play_started"
    event_id: UUID
    item_id: UUID
    started_at: AwareDatetime


class PlayEnded(_Message):
    """A proof-of-play event, field for field as uploaded (api-spec.md §8.6)."""

    type: Literal["play_ended"] = "play_ended"
    id: UUID  # the eventId of the matching play_started
    deployment_id: UUID
    manifest_hash: Checksum
    item_id: UUID
    advertisement_id: UUID
    asset_checksum: Checksum
    started_at: AwareDatetime
    ended_at: AwareDatetime
    duration_ms: NonNegativeInt
    status: Literal["completed", "interrupted", "failed"]
    error_code: str | None
    clock_synced: bool


class ItemError(_Message):
    type: Literal["item_error"] = "item_error"
    item_id: UUID
    checksum: Checksum
    code: Literal["open_failed", "decode_failed", "suspect_file"]
    detail: str | None


# Agent → renderer


class Activate(_Message):
    """Switch to the deployment `active` points at, at the next item boundary."""

    type: Literal["activate"] = "activate"
    manifest_hash: Checksum


class ShowPairing(_Message):
    type: Literal["show_pairing"] = "show_pairing"
    display_code: str
    claim_url: str
    expires_at: AwareDatetime
    network: PairingNetwork
    dashboard_hint: str  # dashboard host for the "go to … → Devices → Add device" line


class ShowIdle(_Message):
    type: Literal["show_idle"] = "show_idle"
    device_name: str
    rotation: Literal[0, 90, 180, 270]


class ShowBlack(_Message):
    type: Literal["show_black"] = "show_black"


class Ack(_Message):
    """Proof-of-play events the agent has persisted; the renderer drops them from its queue."""

    type: Literal["ack"] = "ack"
    event_ids: list[UUID]


RendererMessage = Annotated[
    Hello | Status | Activated | ActivationFailed | PlayStarted | PlayEnded | ItemError,
    Field(discriminator="type"),
]
AgentMessage = Annotated[
    Activate | ShowPairing | ShowIdle | ShowBlack | Ack,
    Field(discriminator="type"),
]

_renderer_messages: TypeAdapter[RendererMessage] = TypeAdapter(RendererMessage)
_agent_messages: TypeAdapter[AgentMessage] = TypeAdapter(AgentMessage)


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
    return _renderer_messages.validate_json(_payload(line))


def decode_agent_message(line: bytes) -> AgentMessage:
    """Parse a line the agent sent (used by the renderer). Raises ValueError when invalid."""
    return _agent_messages.validate_json(_payload(line))


def _payload(line: bytes) -> bytes:
    if len(line) > MAX_LINE_BYTES:
        raise MessageTooLarge(f"line is {len(line)} bytes")
    return line.removesuffix(b"\n")
