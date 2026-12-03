"""The manifest model (sync-protocol.md §6.2; security.md MEDIA-5): what it accepts, and above all
what it refuses, because every accepted value reaches the filesystem or an mpv option."""

import copy
import json
from typing import Any

import pytest

from signora_common.manifest import (
    ManifestError,
    cache_name,
    manifest_hash,
    parse_manifest,
)

HEX_A = "a" * 64
HEX_B = "b" * 64
HEX_F = "f" * 64


def good() -> dict[str, Any]:
    """The example of sync-protocol.md §6.1, with real-looking checksums."""
    return {
        "schemaVersion": 1,
        "deploymentId": "0193a1c2-7d00-7e4b-9a51-6b0f3f8c2a10",
        "deploymentVersion": 5,
        "campaignId": "0193a1c2-6a00-7c11-8f2e-1d2a3b4c5d6e",
        "createdAt": "2026-11-15T10:00:00.000Z",
        "display": {"rotation": 90, "width": 1920, "height": 1080},
        "fallback": {"checksum": f"sha256:{HEX_F}", "mimeType": "image/jpeg", "sizeBytes": 183211},
        "items": [
            {
                "id": "0193a1c2-8100-7000-8000-000000000001",
                "advertisementId": "0193a1c2-5000-7000-8000-0000000000a1",
                "type": "image",
                "asset": {
                    "checksum": f"sha256:{HEX_A}",
                    "mimeType": "image/jpeg",
                    "sizeBytes": 1234567,
                    "width": 1080,
                    "height": 1920,
                    "durationMs": None,
                    "rendition": "image_1080p",
                },
                "durationSeconds": 15,
                "fit": "contain",
                "background": "#000000",
            },
            {
                "id": "0193a1c2-8100-7000-8000-000000000002",
                "advertisementId": "0193a1c2-5000-7000-8000-0000000000a2",
                "type": "video",
                "asset": {
                    "checksum": f"sha256:{HEX_B}",
                    "mimeType": "video/mp4",
                    "sizeBytes": 9876543,
                    "width": 1080,
                    "height": 1920,
                    "durationMs": 20000,
                    "rendition": "h264_1080p30",
                },
                "durationSeconds": None,
                "fit": "cover",
                "background": "#aBc012",
            },
        ],
    }


def encode(value: dict[str, Any]) -> bytes:
    return json.dumps(value, separators=(",", ":")).encode()


def edit(path: str, value: object) -> dict[str, Any]:
    """`good()` with the field at a dotted path (digits index lists) replaced."""
    manifest = good()
    node: Any = manifest
    *parents, last = path.split(".")
    for part in parents:
        node = node[int(part)] if part.isdigit() else node[part]
    node[int(last) if last.isdigit() else last] = value
    return manifest


def test_the_example_parses() -> None:
    manifest = parse_manifest(encode(good()))
    assert manifest.display.rotation == 90
    assert [item.type for item in manifest.items] == ["image", "video"]
    assert manifest.items[0].duration_seconds == 15
    assert manifest.items[1].duration_seconds is None
    assert manifest.fallback is not None
    assert manifest.items[1].asset.cache_name == f"{HEX_B}.mp4"


def test_assets_are_distinct_files_in_order_with_the_fallback_last() -> None:
    value = good()
    value["items"].append(copy.deepcopy(value["items"][0]))  # the same asset twice
    assets = parse_manifest(encode(value)).assets()
    assert list(assets) == [HEX_A, HEX_B, HEX_F]
    assert assets[HEX_F].cache_name == f"{HEX_F}.jpg"
    assert assets[HEX_A].size_bytes == 1234567


def test_unknown_fields_are_ignored_and_campaign_may_be_absent() -> None:
    value = good()
    value["somethingNew"] = {"x": 1}
    value["items"][0]["extra"] = True
    del value["campaignId"]
    assert parse_manifest(encode(value)).campaign_id is None


@pytest.mark.parametrize("version", [0, 2, 99, -1])
def test_an_unknown_schema_version_is_unsupported(version: int) -> None:
    value = good()
    value["schemaVersion"] = version
    value["items"] = "a newer shape"  # not looked at
    with pytest.raises(ManifestError) as error:
        parse_manifest(encode(value))
    assert error.value.code == "manifest_invalid"
    assert error.value.reason == "unsupported_schema"


@pytest.mark.parametrize(
    "raw", [b"", b"not json", b"[]", b'"x"', b"null", b"{}", b'{"schemaVersion":"1"}']
)
def test_garbage_is_manifest_invalid(raw: bytes) -> None:
    with pytest.raises(ManifestError) as error:
        parse_manifest(raw)
    assert error.value.reason != "unsupported_schema"


BAD = [
    # checksums: the path of a cache file comes from these (MEDIA-5)
    ("items.0.asset.checksum", f"sha256:{'../' * 21}x"),
    ("items.0.asset.checksum", f"sha256:{'A' * 64}"),
    ("items.0.asset.checksum", f"sha256:{HEX_A[:-1]}"),
    ("items.0.asset.checksum", f"sha256:{HEX_A}/../../etc/passwd"),
    ("items.0.asset.checksum", f"sha256:{HEX_A}\n"),
    ("items.0.asset.checksum", HEX_A),
    ("fallback.checksum", "sha256:../../../etc/passwd"),
    # values that reach an mpv option string (the per-file options are comma separated)
    ("items.0.background", "#000000,vf=lavfi=[x]"),
    ("items.0.background", "#00000"),
    ("items.0.background", "#GGGGGG"),
    ("items.0.background", "red"),
    ("items.0.background", "#000000\n"),
    ("items.0.fit", "contain,loop=inf"),
    ("items.0.fit", "fill"),
    ("items.0.fit", "Contain"),
    # types and MIME types
    ("items.0.type", "html"),
    ("items.0.asset.mimeType", "text/html"),
    ("items.0.asset.mimeType", "image/gif"),
    ("items.0.asset.mimeType", "video/mp4"),  # an image item with a video MIME type
    ("items.1.asset.mimeType", "image/jpeg"),  # a video item with an image MIME type
    ("items.0.asset.rendition", "../x"),
    # durations
    ("items.0.durationSeconds", None),
    ("items.0.durationSeconds", 0),
    ("items.0.durationSeconds", -3),
    ("items.0.durationSeconds", 1.5),
    ("items.0.durationSeconds", "15"),
    ("items.0.durationSeconds", True),
    ("items.1.durationSeconds", 10),
    ("items.1.asset.durationMs", 0),
    # sizes and geometry
    ("items.0.asset.sizeBytes", 0),
    ("items.0.asset.sizeBytes", -1),
    ("items.0.asset.sizeBytes", "5"),
    ("items.0.asset.width", 0),
    ("display.rotation", 45),
    ("display.rotation", 90.0),
    ("display.width", 0),
    # structure
    ("items", []),
    ("items.0.id", "not-a-uuid"),
    ("items.0.id", "0193A1C2-8100-7000-8000-000000000001"),  # not lowercase
    ("deploymentId", "{0193a1c2-7d00-7e4b-9a51-6b0f3f8c2a10}"),
    ("deploymentVersion", 0),
    ("createdAt", "2026-11-15T10:00:00+02:00"),  # not UTC
    ("createdAt", "yesterday"),
    ("fallback.mimeType", "video/mp4"),
]


@pytest.mark.parametrize(("path", "value"), BAD, ids=[f"{p}={v!r}"[:60] for p, v in BAD])
def test_invalid_values_are_refused(path: str, value: object) -> None:
    with pytest.raises(ManifestError) as error:
        parse_manifest(encode(edit(path, value)))
    assert error.value.reason != "unsupported_schema"
    # The reason names a field and an error type, never the offending text.
    assert "passwd" not in str(error.value) and "vf=" not in str(error.value)


def test_a_missing_required_field_is_refused() -> None:
    value = good()
    del value["items"][0]["fit"]
    with pytest.raises(ManifestError):
        parse_manifest(encode(value))


def test_one_checksum_cannot_mean_two_files() -> None:
    value = good()
    value["items"][1]["asset"]["checksum"] = f"sha256:{HEX_A}"  # an mp4 claiming the jpg's hash
    with pytest.raises(ManifestError):
        parse_manifest(encode(value))
    value = good()
    value["fallback"]["checksum"] = f"sha256:{HEX_A}"  # same hash, different size
    with pytest.raises(ManifestError):
        parse_manifest(encode(value))


def test_too_many_items_are_refused() -> None:
    value = good()
    value["items"] = [value["items"][0]] * 10_001
    with pytest.raises(ManifestError):
        parse_manifest(encode(value))


def test_cache_names_come_from_the_hex_and_the_mime_type_only() -> None:
    assert cache_name(f"sha256:{HEX_A}", "image/jpeg") == f"{HEX_A}.jpg"
    assert cache_name(f"sha256:{HEX_A}", "image/png") == f"{HEX_A}.png"
    assert cache_name(f"sha256:{HEX_A}", "video/mp4") == f"{HEX_A}.mp4"
    with pytest.raises(KeyError):
        cache_name(f"sha256:{HEX_A}", "text/html")


def test_manifest_hash_is_over_the_exact_bytes() -> None:
    assert manifest_hash(b"{}") == (
        "sha256:44136fa355b3678a1146ad16f7e8649e94fb4fc21fe77e8310c060f61caaff8a"
    )
    # Whitespace changes the identity: bytes are stored and served as they are.
    assert manifest_hash(b"{ }") != manifest_hash(b"{}")
