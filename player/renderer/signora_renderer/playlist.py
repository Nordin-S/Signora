"""A deployment on disk, and its manifest as mpv `loadfile` calls (player-spec.md §7.3).

Only values that passed `signora_common.manifest` reach mpv, and the colour and duration formats
are checked once more where the option string is built (security.md MEDIA-5). A media path is
built from the asset's checksum and MIME type, never from manifest text, and a deployment is
found by the 64 hex characters of a symlink's target, never by following the target.
"""

import os
import re
import stat
from dataclasses import dataclass
from pathlib import Path, PurePath
from typing import Any

from signora_common.manifest import (
    Item,
    Manifest,
    ManifestError,
    cache_name,
    manifest_hash,
    parse_manifest,
)

# A manifest of MAX_ITEMS items is about 7 MB; anything past this is not one.
MAX_MANIFEST_BYTES = 16 * 1024 * 1024
MAX_REASON = 500

# Manifest `fit` → per-file options (player-spec.md §7.3). The only source of fit options.
FIT_OPTIONS = {
    "contain": "keepaspect=yes,panscan=0",
    "cover": "keepaspect=yes,panscan=1.0",
    "stretch": "keepaspect=no",
    "native": "keepaspect=yes,video-unscaled=downscale-big",
}
# The organization fallback image: centred in black, shown until the playlist plays again.
FALLBACK_OPTIONS = f"loop-file=inf,{FIT_OPTIONS['contain']},background-color=#000000"

_COLOR = re.compile(r"#[0-9A-Fa-f]{6}")
_DIRECTORY = re.compile(r"[0-9a-f]{64}")


class DeploymentError(Exception):
    """A deployment that cannot be played. `reason` is a short code (never manifest text), fit
    for `activation_failed.reason`."""

    def __init__(self, reason: str) -> None:
        super().__init__(reason)
        self.reason = reason[:MAX_REASON]


@dataclass(frozen=True)
class Deployment:
    hash: str  # sha256:<hex>, the manifest's identity
    manifest: Manifest
    cache: Path  # cache/sha256/
    fallback: Path | None  # the fallback image, when the manifest names one that is cached

    def path(self, item: Item) -> str:
        """The item's file in the content-addressed cache."""
        return str(self.cache / item.asset.cache_name)


def item_options(item: Item) -> str:
    """The per-file option string of one item: fit, background and, for an image, its duration."""
    fit = FIT_OPTIONS.get(item.fit)
    if fit is None or not _COLOR.fullmatch(item.background):
        raise DeploymentError("item_options_invalid")
    options = [fit, f"background-color={item.background}"]
    if item.type == "image":
        seconds = item.duration_seconds
        if type(seconds) is not int or not 1 <= seconds <= 86_400:
            raise DeploymentError("item_options_invalid")
        options.append(f"image-display-duration={seconds}")
    return ",".join(options)


def loadfile_commands(
    deployment: Deployment, *, first: str, rest: str = "append-play"
) -> list[list[Any]]:
    """One `loadfile <path> <flag> -1 <options>` per item, in playback order. The first uses
    `first` (`replace` starts at once, `append-play` queues behind what plays)."""
    return [
        [
            "loadfile",
            deployment.path(item),
            first if index == 0 else "append-play",
            -1,
            item_options(item),
        ]
        for index, item in enumerate(deployment.manifest.items)
    ]


def read_deployment(data_dir: Path, link: str) -> Deployment:
    """The deployment the symlink `data_dir/<link>` (`active` or `previous`) points at, fully
    checked (sync-protocol.md §8.2 boot check): marked `ready`, manifest bytes that hash to the
    directory name and parse, and every referenced file cached with its size. Blocking."""
    try:
        target = os.readlink(data_dir / link)
    except OSError:
        raise DeploymentError(f"{link}_unreadable") from None
    target_path = PurePath(target)
    if target_path.parent.name != "deployments" or not _DIRECTORY.fullmatch(target_path.name):
        raise DeploymentError(f"{link}_invalid")
    return read_directory(data_dir, target_path.name)


def read_directory(data_dir: Path, name: str) -> Deployment:
    if not _DIRECTORY.fullmatch(name):
        raise DeploymentError("directory_invalid")
    directory = data_dir / "deployments" / name
    if not (directory / "ready").is_file():
        raise DeploymentError("not_ready")
    try:
        with (directory / "manifest.json").open("rb") as file:
            data = file.read(MAX_MANIFEST_BYTES + 1)
    except OSError:
        raise DeploymentError("manifest_unreadable") from None
    if len(data) > MAX_MANIFEST_BYTES:
        raise DeploymentError("manifest_too_large")
    if manifest_hash(data) != f"sha256:{name}":
        raise DeploymentError("manifest_hash_mismatch")
    try:
        manifest = parse_manifest(data)
    except ManifestError as error:
        raise DeploymentError(f"manifest_invalid: {error.reason}") from None
    cache = data_dir / "cache" / "sha256"
    checked: set[str] = set()
    for item in manifest.items:
        asset = item.asset
        if asset.checksum not in checked:
            if not _cached(cache / asset.cache_name, asset.size_bytes):
                raise DeploymentError("file_missing")
            checked.add(asset.checksum)
        item_options(item)  # the option strings are built from validated values only
    fallback = None
    if manifest.fallback is not None:
        candidate = cache / cache_name(manifest.fallback.checksum, manifest.fallback.mime_type)
        if _cached(candidate, manifest.fallback.size_bytes):
            fallback = candidate
    return Deployment(hash=f"sha256:{name}", manifest=manifest, cache=cache, fallback=fallback)


def _cached(path: Path, size: int) -> bool:
    try:
        info = path.lstat()
    except OSError:
        return False
    return stat.S_ISREG(info.st_mode) and info.st_size == size


def first_valid(data_dir: Path) -> Deployment | None:
    """`active`, else `previous`, else nothing (player-spec.md §7.5 step 2)."""
    for link in ("active", "previous"):
        try:
            return read_deployment(data_dir, link)
        except DeploymentError:
            continue
    return None
