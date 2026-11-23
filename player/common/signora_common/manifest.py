"""Manifest v1: the immutable snapshot of what a screen plays (sync-protocol.md §6).

The agent fetches and verifies the manifest's bytes (`sha256(body) == ETag ==
desired.manifestHash`) and then parses them here; the renderer parses the same bytes from
`deployments/<hex>/manifest.json`.
`parse_manifest` is the only way in: every value that reaches the filesystem or mpv has passed the
checks of sync-protocol.md §6.2 (security.md MEDIA-5), so a consumer may use the parsed fields
without checking them again.

What a consumer may rely on after parsing:

* `schemaVersion == 1`, at least one and at most `MAX_ITEMS` items, in playback order.
* Every checksum is `sha256:` + 64 lowercase hex. Build cache paths only with `Asset.cache_name`
  (or `cache_name(checksum, mime_type)`): `<hex>.<jpg|png|mp4>`, never from other manifest text.
* `type` is `image` or `video` and the asset's MIME type belongs to it. Images carry an integer
  `duration_seconds` of at least 1, videos carry `None` (play to the end).
* `fit` is one of four words and `background` is `#RRGGBB`. Neither contains a comma, a quote or
  a newline, so an mpv option string built from these fields cannot be split.
* One checksum always means one MIME type and one size, also when it appears twice.

Unknown fields are ignored (a newer server may add some); known fields are strict: no coercion
(`"5"` is not 5, `1.0` is not 1). Field names are camelCase on the wire and snake_case in Python.
"""

import hashlib
import json
from typing import Annotated, Literal, Self

from pydantic import (
    BaseModel,
    ConfigDict,
    Field,
    StringConstraints,
    ValidationError,
    model_validator,
)
from pydantic.alias_generators import to_camel

from signora_common.ipc import Checksum, Rotation, Timestamp, Uuid

SCHEMA_VERSION = 1
MAX_ITEMS = 10_000
MAX_SIZE_BYTES = 1 << 40  # 1 TiB: a sanity bound, far above any rendition

# The allowed MIME types and the extension each one gets in the cache (player-spec.md §4).
EXTENSIONS = {"image/jpeg": "jpg", "image/png": "png", "video/mp4": "mp4"}
_IMAGE_TYPES = frozenset({"image/jpeg", "image/png"})

MimeType = Literal["image/jpeg", "image/png", "video/mp4"]
Fit = Literal["contain", "cover", "stretch", "native"]
Background = Annotated[str, StringConstraints(pattern=r"^#[0-9A-Fa-f]{6}$")]
Rendition = Annotated[str, StringConstraints(pattern=r"^[a-z0-9_]{1,32}$")]
SizeBytes = Annotated[int, Field(gt=0, le=MAX_SIZE_BYTES)]
Pixels = Annotated[int, Field(gt=0, le=100_000)]


class ManifestError(Exception):
    """The manifest is unusable. The agent reports it as `manifest_invalid`; `reason` is
    `unsupported_schema` for an unknown `schemaVersion` and a short description otherwise. It
    never carries manifest text."""

    code = "manifest_invalid"

    def __init__(self, reason: str) -> None:
        super().__init__(reason)
        self.reason = reason


def hex_of(checksum: str) -> str:
    """`sha256:<hex>` → `<hex>`. The checksum must already be validated."""
    return checksum.removeprefix("sha256:")


def manifest_hash(data: bytes) -> str:
    """`sha256:<hex>` of the exact bytes: the manifest's identity (ETag, `desired.manifestHash`)."""
    return "sha256:" + hashlib.sha256(data).hexdigest()


def cache_name(checksum: str, mime_type: str) -> str:
    """The file name in `cache/sha256/`: checksum hex + the MIME type's extension, nothing else."""
    return f"{hex_of(checksum)}.{EXTENSIONS[mime_type]}"


class _Model(BaseModel):
    model_config = ConfigDict(
        alias_generator=to_camel,
        validate_by_name=True,
        validate_by_alias=True,
        extra="ignore",
        frozen=True,
        strict=True,
    )


class Display(_Model):
    rotation: Rotation
    width: Pixels
    height: Pixels


class Fallback(_Model):
    checksum: Checksum
    mime_type: Literal["image/jpeg", "image/png"]
    size_bytes: SizeBytes


class Asset(_Model):
    checksum: Checksum
    mime_type: MimeType
    size_bytes: SizeBytes
    width: Pixels
    height: Pixels
    duration_ms: Annotated[int, Field(gt=0, le=86_400_000)] | None
    rendition: Rendition

    @property
    def cache_name(self) -> str:
        return cache_name(self.checksum, self.mime_type)


class Item(_Model):
    id: Uuid
    advertisement_id: Uuid
    type: Literal["image", "video"]
    asset: Asset
    duration_seconds: Annotated[int, Field(ge=1, le=86_400)] | None
    fit: Fit
    background: Background

    @model_validator(mode="after")
    def _consistent(self) -> Self:
        if self.type == "image":
            if self.asset.mime_type not in _IMAGE_TYPES:
                raise ValueError("an image item needs an image MIME type")
            if self.duration_seconds is None:
                raise ValueError("an image item needs durationSeconds")
        else:
            if self.asset.mime_type != "video/mp4":
                raise ValueError("a video item needs video/mp4")
            if self.duration_seconds is not None:
                raise ValueError("a video item plays to its end: durationSeconds is null")
        return self


class AssetRef(BaseModel):
    """One file of a manifest as the agent needs it: what to fetch and where it lives."""

    model_config = ConfigDict(frozen=True)

    checksum: str  # sha256:<hex>
    mime_type: str
    size_bytes: int

    @property
    def hex(self) -> str:
        return hex_of(self.checksum)

    @property
    def cache_name(self) -> str:
        return cache_name(self.checksum, self.mime_type)


class Manifest(_Model):
    schema_version: Literal[1]
    deployment_id: Uuid
    deployment_version: Annotated[int, Field(ge=1)]
    campaign_id: Uuid | None = None
    created_at: Timestamp
    display: Display
    fallback: Fallback | None
    items: Annotated[list[Item], Field(min_length=1, max_length=MAX_ITEMS)]

    @model_validator(mode="after")
    def _one_meaning_per_checksum(self) -> Self:
        self.assets()
        return self

    def assets(self) -> dict[str, AssetRef]:
        """The distinct files of the manifest (items, then fallback) by checksum hex. The same
        asset on several items is one file."""
        found: dict[str, AssetRef] = {}
        pairs = [(i.asset.checksum, i.asset.mime_type, i.asset.size_bytes) for i in self.items]
        if self.fallback:
            f = self.fallback
            pairs.append((f.checksum, f.mime_type, f.size_bytes))
        for checksum, mime_type, size in pairs:
            ref = AssetRef(checksum=checksum, mime_type=mime_type, size_bytes=size)
            if found.setdefault(ref.hex, ref) != ref:
                raise ValueError("one checksum with two MIME types or sizes")
        return found


def parse_manifest(data: bytes) -> Manifest:
    """The manifest in `data` (the exact bytes the server stored). Raises ManifestError."""
    try:
        raw = json.loads(data)
    except ValueError:
        raise ManifestError("not JSON") from None
    if not isinstance(raw, dict):
        raise ManifestError("not an object")
    version = raw.get("schemaVersion")
    if isinstance(version, int) and not isinstance(version, bool) and version != SCHEMA_VERSION:
        raise ManifestError("unsupported_schema")
    try:
        return Manifest.model_validate_json(data)
    except ValidationError as error:
        # Field paths and error types only: the message must not carry manifest text.
        first = error.errors()[0]
        where = ".".join(str(part) for part in first["loc"])
        raise ManifestError(f"invalid {where}: {first['type']}") from None
