"""A deployment on disk and its manifest as mpv options (player-spec.md §7.3, MEDIA-5)."""

import os
import uuid
from collections.abc import Callable
from pathlib import Path
from typing import Any

import pytest

from signora_common.manifest import manifest_hash, parse_manifest
from signora_renderer.playback import uuid7
from signora_renderer.playlist import (
    FIT_OPTIONS,
    DeploymentError,
    first_valid,
    item_options,
    loadfile_commands,
    read_deployment,
)

Build = Callable[..., Any]


def one_item(build: Build, tmp_path: Path, media: Any, **kwargs: Any) -> Any:
    return build(tmp_path, [media("image", b"jpeg", **kwargs)])


@pytest.mark.parametrize(
    ("fit", "options"),
    [
        ("contain", "keepaspect=yes,panscan=0"),
        ("cover", "keepaspect=yes,panscan=1.0"),
        ("stretch", "keepaspect=no"),
        ("native", "keepaspect=yes,video-unscaled=downscale-big"),
    ],
)
def test_fit_options_are_the_table_of_the_spec(
    fit: str, options: str, tmp_path: Path, build_deployment: Build, media: Any
) -> None:
    built = build_deployment(tmp_path, [media("image", b"jpeg", seconds=15, fit=fit)])
    item = read_deployment(tmp_path, "active").manifest.items[0]
    assert FIT_OPTIONS[fit] == options
    assert item_options(item) == f"{options},background-color=#000000,image-display-duration=15"
    assert built.hash.startswith("sha256:")


def test_a_video_has_no_duration_option(
    tmp_path: Path, build_deployment: Build, media: Any
) -> None:
    build_deployment(tmp_path, [media("video", b"1", fit="cover", background="#aBc012")])
    item = read_deployment(tmp_path, "active").manifest.items[0]
    assert item_options(item) == "keepaspect=yes,panscan=1.0,background-color=#aBc012"


@pytest.mark.parametrize(
    "update",
    [
        {"background": "#000000,volume=0"},
        {"background": "#00000"},
        {"background": "red"},
        {"background": "#000000\n"},
        {"fit": "contain,loop=inf"},
        {"fit": "cover\n"},
        {"duration_seconds": 5.5},
        {"duration_seconds": True},
        {"duration_seconds": 0},
        {"duration_seconds": 86_401},
    ],
)
def test_option_strings_refuse_values_the_manifest_model_would_have_refused(
    update: dict[str, Any], tmp_path: Path, build_deployment: Build, media: Any
) -> None:
    """The model validates these already; the option string re-checks them (MEDIA-5), so a
    value that reached it some other way still cannot add an option."""
    one_item(build_deployment, tmp_path, media)
    item = read_deployment(tmp_path, "active").manifest.items[0].model_copy(update=update)
    with pytest.raises(DeploymentError, match="item_options_invalid"):
        item_options(item)


def test_media_paths_come_from_the_checksum_and_the_mime_type(
    tmp_path: Path, build_deployment: Build, media: Any
) -> None:
    built = build_deployment(
        tmp_path, [media("image", b"one"), media("video", b"2"), media("image", b"one")]
    )
    deployment = read_deployment(tmp_path, "active")
    commands = loadfile_commands(deployment, first="replace")
    assert [c[:3] for c in commands] == [
        ["loadfile", str(built.paths[0]), "replace"],
        ["loadfile", str(built.paths[1]), "append-play"],
        ["loadfile", str(built.paths[0]), "append-play"],  # the same file twice: one file
    ]
    assert all(c[3] == -1 for c in commands)
    assert built.paths[1].suffix == ".mp4"
    assert deployment.fallback == built.fallback


def test_no_fallback_file_means_no_fallback_image(
    tmp_path: Path, build_deployment: Build, media: Any
) -> None:
    built = build_deployment(tmp_path, [media("image", b"one")])
    assert built.fallback is not None
    built.fallback.unlink()  # the fallback is optional: the deployment still plays
    assert read_deployment(tmp_path, "active").fallback is None
    build_deployment(tmp_path, [media("image", b"two")], fallback=None)
    assert read_deployment(tmp_path, "active").fallback is None


def test_reads_a_good_deployment_through_the_symlink(
    tmp_path: Path, build_deployment: Build, media: Any
) -> None:
    built = one_item(build_deployment, tmp_path, media)
    deployment = read_deployment(tmp_path, "active")
    assert deployment.hash == built.hash
    assert deployment.manifest.items[0].id == uuid.UUID(built.item_ids[0])


def test_a_deployment_that_is_not_ready_is_refused(
    tmp_path: Path, build_deployment: Build, media: Any
) -> None:
    built = one_item(build_deployment, tmp_path, media)
    (tmp_path / "deployments" / built.hex / "ready").unlink()
    with pytest.raises(DeploymentError, match="not_ready"):
        read_deployment(tmp_path, "active")


def test_a_manifest_that_does_not_hash_to_its_directory_is_refused(
    tmp_path: Path, build_deployment: Build, media: Any
) -> None:
    built = one_item(build_deployment, tmp_path, media)
    manifest = tmp_path / "deployments" / built.hex / "manifest.json"
    manifest.write_bytes(manifest.read_bytes() + b" ")
    with pytest.raises(DeploymentError, match="manifest_hash_mismatch"):
        read_deployment(tmp_path, "active")


def test_an_invalid_manifest_is_refused_without_its_text(tmp_path: Path) -> None:
    body = b'{"schemaVersion":1,"note":"secret text"}'
    digest = manifest_hash(body).removeprefix("sha256:")
    directory = tmp_path / "deployments" / digest
    directory.mkdir(parents=True)
    (directory / "manifest.json").write_bytes(body)
    (directory / "ready").write_bytes(b"")
    os.symlink(f"deployments/{digest}", tmp_path / "active")
    with pytest.raises(DeploymentError) as error:
        read_deployment(tmp_path, "active")
    assert error.value.reason.startswith("manifest_invalid: ")
    assert "secret" not in error.value.reason


def test_a_missing_or_resized_file_is_refused(
    tmp_path: Path, build_deployment: Build, media: Any
) -> None:
    built = one_item(build_deployment, tmp_path, media)
    built.paths[0].write_bytes(b"truncated")
    with pytest.raises(DeploymentError, match="file_missing"):
        read_deployment(tmp_path, "active")
    built.paths[0].unlink()
    with pytest.raises(DeploymentError, match="file_missing"):
        read_deployment(tmp_path, "active")


def test_a_symlinked_media_file_is_refused(
    tmp_path: Path, build_deployment: Build, media: Any
) -> None:
    built = one_item(build_deployment, tmp_path, media)
    elsewhere = tmp_path / "elsewhere"
    elsewhere.write_bytes(built.paths[0].read_bytes())
    built.paths[0].unlink()
    built.paths[0].symlink_to(elsewhere)
    with pytest.raises(DeploymentError, match="file_missing"):
        read_deployment(tmp_path, "active")


@pytest.mark.parametrize(
    "target",
    [
        "../../etc",
        "deployments/..",
        "deployments/" + "A" * 64,
        "deployments/" + "a" * 63,
        "elsewhere/" + "a" * 64,
        "/etc/" + "a" * 64,
    ],
)
def test_a_link_must_name_a_deployment_directory(target: str, tmp_path: Path) -> None:
    os.symlink(target, tmp_path / "active")
    with pytest.raises(DeploymentError, match="active_invalid"):
        read_deployment(tmp_path, "active")


def test_a_missing_link_is_unreadable(tmp_path: Path) -> None:
    with pytest.raises(DeploymentError, match="active_unreadable"):
        read_deployment(tmp_path, "active")


def test_boot_check_falls_back_to_previous(
    tmp_path: Path, build_deployment: Build, media: Any, point: Callable[..., None]
) -> None:
    assert first_valid(tmp_path) is None
    good = build_deployment(tmp_path, [media("image", b"good")], link="previous")
    bad = build_deployment(tmp_path, [media("image", b"bad")])
    assert first_valid(tmp_path).hash == bad.hash  # type: ignore[union-attr]
    (tmp_path / "deployments" / bad.hex / "ready").unlink()  # a power cut before `ready`
    assert first_valid(tmp_path).hash == good.hash  # type: ignore[union-attr]
    point(tmp_path, "previous", "0" * 64)  # neither is valid
    assert first_valid(tmp_path) is None


def test_the_manifest_the_tests_build_is_the_one_the_model_accepts(
    tmp_path: Path, build_deployment: Build, media: Any
) -> None:
    built = one_item(build_deployment, tmp_path, media)
    data = (tmp_path / "deployments" / built.hex / "manifest.json").read_bytes()
    assert parse_manifest(data).items[0].duration_seconds == 1


def test_uuid7_has_the_version_and_variant_bits_and_orders_by_time() -> None:
    ids = [uuid7() for _ in range(50)]
    assert all(i.version == 7 and i.variant == uuid.RFC_4122 for i in ids)
    assert len(set(ids)) == 50
    millis = [i.int >> 80 for i in ids]
    assert millis == sorted(millis)
