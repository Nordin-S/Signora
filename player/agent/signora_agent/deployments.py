"""Deployments on disk: staging, the `active` and `previous` links, the boot check and gc
(sync-protocol.md §8; player-spec.md §4).

    deployments/<manifestHex>/manifest.json   exact bytes as received
    deployments/<manifestHex>/ready           empty marker, written last
    active   -> deployments/<manifestHex>
    previous -> deployments/<manifestHex>

Every step is one atomic filesystem operation (`atomic_write`, or `symlink(tmp)` then `rename`)
followed by an fsync of the directory, so a power cut at any point leaves `active` pointing at a
complete deployment: the old one or the new one.

The in-memory `active` and `previous` are what the agent reports: they change when the renderer
confirmed a switch, not when the link moves. All methods block (files): call them through
`watchdog.blocking`.
"""

import logging
import os
import re
import shutil
import stat
import threading
from dataclasses import dataclass
from pathlib import Path, PurePath

from signora_agent.sync import CachedManifest
from signora_common.fs import atomic_write, fsync_dir
from signora_common.manifest import Manifest, ManifestError, hex_of, manifest_hash, parse_manifest

log = logging.getLogger(__name__)

ACTIVE, PREVIOUS = "active", "previous"
MAX_MANIFEST_BYTES = 16 * 1024 * 1024  # as the renderer reads it (playlist.py)
_NAME = re.compile(r"[0-9a-f]{64}")


class StagingError(Exception):
    """A file the manifest names is missing or has the wrong size: the sync must fetch it again."""


@dataclass(frozen=True)
class Deployed:
    """A complete deployment on disk, as the check-in names it (api-spec.md §8.2)."""

    deployment_id: str
    manifest_hash: str
    longest_item_seconds: float  # the longest an item of it stays on screen

    def block(self) -> dict[str, str]:
        return {"deploymentId": self.deployment_id, "manifestHash": self.manifest_hash}


@dataclass(frozen=True)
class Switch:
    """What `Deployments.switch` changed, so that `revert` can undo exactly that."""

    changed: bool
    old_target: str | None  # `active` before, as a link target
    old_previous: str | None  # `previous` before


def longest_item_seconds(manifest: Manifest) -> float:
    return max(
        (item.asset.duration_ms or 0) / 1000 if item.type == "video" else item.duration_seconds or 0
        for item in manifest.items
    )


def _target(name: str) -> str:
    return f"deployments/{name}"


def _name_of(target: str | None) -> str | None:
    """The directory name a link target names, or None when it is not `deployments/<64 hex>`."""
    if target is None:
        return None
    path = PurePath(target)
    if path.parent.name == "deployments" and _NAME.fullmatch(path.name):
        return path.name
    return None


class Deployments:
    def __init__(self, data_dir: Path) -> None:
        self._data_dir = data_dir
        self._root = data_dir / "deployments"
        self._media = data_dir / "cache" / "sha256"
        # What the links name (the truth `switch` and `revert` work from) ...
        self.active: Deployed | None = None
        self.previous: Deployed | None = None
        # ... and whether the renderer confirmed `active` in this run. Only a confirmed
        # deployment is reported (api-spec.md §8.2).
        self.confirmed = False
        # Held by every operation that moves a link and by the protected-set snapshot, so that the
        # snapshot never sees `active` and `previous` from different moments (a `fall_back`
        # between the two reads would leave the deployment about to play unprotected). Every
        # change after a snapshot only promotes a deployment it already protects: `fall_back`
        # and `boot_check` move `previous` to `active`, `switch` moves `active` to `previous` and
        # a staged deployment (held, and the sync's own manifest) to `active`, `revert` restores
        # what a snapshot saw, and removing a link protects nothing new.
        self._links = threading.RLock()
        self._staging: str | None = None  # the directory being staged or activated: gc keeps it

    # Reading

    def _link_target(self, link: str) -> str | None:
        try:
            return os.readlink(self._data_dir / link)
        except OSError:
            return None

    def _inspect(self, name: str) -> Deployed | None:
        """The deployment in `deployments/<name>` when it passes the boot check (§8.2): `ready`,
        manifest bytes that hash to the name and parse, every item's file cached with its size
        (as the renderer checks it; the manifest's own fallback image is optional there)."""
        directory = self._root / name
        try:
            if not (directory / "ready").is_file():
                return None
            with (directory / "manifest.json").open("rb") as file:
                data = file.read(MAX_MANIFEST_BYTES + 1)
            if len(data) > MAX_MANIFEST_BYTES or manifest_hash(data) != f"sha256:{name}":
                return None
            manifest = parse_manifest(data)
            for item in manifest.items:
                if not self._has(item.asset.cache_name, item.asset.size_bytes):
                    return None
        except (OSError, ManifestError):
            return None
        return Deployed(
            str(manifest.deployment_id), f"sha256:{name}", longest_item_seconds(manifest)
        )

    def _has(self, cache_name: str, size: int) -> bool:
        try:
            info = (self._media / cache_name).lstat()
        except OSError:
            return False
        return stat.S_ISREG(info.st_mode) and info.st_size == size

    def _read_link(self, link: str) -> Deployed | None:
        name = _name_of(self._link_target(link))
        return self._inspect(name) if name else None

    def reported(self) -> tuple[Deployed | None, Deployed | None]:
        """(`active`, `previous`) as the check-in names them: nothing until the renderer has
        confirmed `active` in this run."""
        return (self.active, self.previous) if self.confirmed else (None, None)

    def referenced_checksums(self) -> set[str]:
        """The hex of every file `active` and `previous` name (items and fallback)."""
        found: set[str] = set()
        for deployed in (self.active, self.previous):
            if deployed is None:
                continue
            try:
                with (self._root / hex_of(deployed.manifest_hash) / "manifest.json").open(
                    "rb"
                ) as file:
                    manifest = parse_manifest(file.read(MAX_MANIFEST_BYTES + 1))
            except (OSError, ManifestError):
                continue
            found.update(ref.hex for ref in manifest.assets().values())
        return found

    def protected_checksums(self) -> set[str] | None:
        """The hex of every file that `active`, `previous` and a staging deployment name (items
        and fallback), read from the links and manifests on disk, never from memory (player-spec
        §6.5). None when a linked manifest cannot be read: the caller cannot tell what is safe
        and must evict nothing. A link that does not exist protects nothing."""
        with self._links:
            names = {_name_of(self._link_target(link)) for link in (ACTIVE, PREVIOUS)}
            staging = self._staging
        found: set[str] = set()
        for name in names | {staging}:
            if name is None:
                continue
            try:
                with (self._root / name / "manifest.json").open("rb") as file:
                    manifest = parse_manifest(file.read(MAX_MANIFEST_BYTES + 1))
            except FileNotFoundError:
                if name == staging:
                    continue  # not written yet: sync passes the manifest it is syncing itself
                return None
            except (OSError, ManifestError):
                return None
            found.update(ref.hex for ref in manifest.assets().values())
        return found

    # Operations that move links hold `_links` for their whole length.

    def boot_check(self) -> None:
        with self._links:
            return self._boot_check()

    def forget_all(self) -> None:
        with self._links:
            return self._forget_all()

    def fall_back(self) -> Deployed | None:
        with self._links:
            return self._fall_back()

    def switch(self, name_hash: str) -> Switch:
        with self._links:
            return self._switch(name_hash)

    def revert(self, switch: Switch) -> None:
        with self._links:
            return self._revert(switch)

    # Boot check

    def _boot_check(self) -> None:
        """`active` that is not a complete deployment falls back to `previous`; neither valid
        leaves no link, so the renderer shows idle or the fallback. Then gc."""
        active, previous = self._read_link(ACTIVE), self._read_link(PREVIOUS)
        if active is None:
            if previous is not None:
                log.warning("active is not a complete deployment; falling back to previous")
                self._point(ACTIVE, _target(hex_of(previous.manifest_hash)))
                active, previous = previous, None  # one deployment is not its own rollback
            else:
                self._unlink(ACTIVE)
        if previous is None:
            self._unlink(PREVIOUS)
        self.active, self.previous, self.confirmed = active, previous, False
        self.gc()

    def _forget_all(self) -> None:
        """A device that paired again has no content (player-spec.md §7.3): no links, nothing
        reported, gc removes the directories."""
        self._unlink(ACTIVE)
        self._unlink(PREVIOUS)
        self.active = self.previous = None
        self.confirmed = False
        self.gc()

    def _fall_back(self) -> Deployed | None:
        """`active` failed on the renderer: `previous` becomes `active` (and is no longer a
        rollback target), or, without one, no link is left. Returns the new `active`."""
        if self.previous is not None:
            self._point(ACTIVE, _target(hex_of(self.previous.manifest_hash)))
            self.active, self.previous = self.previous, None
            self._unlink(PREVIOUS)
        else:
            self._unlink(ACTIVE)
            self.active = None
        self.confirmed = False
        return self.active

    # Staging

    def stage(self, cached: CachedManifest) -> None:
        """`stage(m)` (§8.2): manifest.json, every referenced file present with the right size,
        then `ready` last. Raises StagingError (naming the file's hex) when a file is missing or
        has the wrong size, OSError when the disk fails."""
        name = hex_of(cached.manifest_hash)
        self.hold(cached.manifest_hash)
        try:
            directory = self._root / name
            directory.mkdir(mode=0o750, parents=True, exist_ok=True)
            fsync_dir(self._root)
            atomic_write(directory / "manifest.json", cached.raw, 0o640)
            for ref in cached.assets.values():
                if not self._has(ref.cache_name, ref.size_bytes):
                    raise StagingError(ref.hex)
            atomic_write(directory / "ready", b"", 0o640)
        finally:
            self.end_staging()

    def hold(self, name_hash: str) -> None:
        """gc keeps this deployment's directory while it is staged or being activated."""
        self._staging = hex_of(name_hash)

    def end_staging(self) -> None:
        self._staging = None

    # Activation

    def _switch(self, name_hash: str) -> Switch:
        """`previous` ← the old `active`, `active` ← the deployment, each by symlink and rename,
        then fsync of the data directory (§8.2)."""
        target = _target(hex_of(name_hash))
        # From the confirmed in-memory state, not from the links: after a switch that failed half
        # way, the links may name the new deployment while memory still names the old one, and
        # the old one is what a revert must restore.
        old = _target(hex_of(self.active.manifest_hash)) if self.active else None
        previous = _target(hex_of(self.previous.manifest_hash)) if self.previous else None
        switch = Switch(old != target, old, previous)
        try:
            if old is not None and switch.changed:
                self._point(PREVIOUS, old)
            self._point(ACTIVE, target)
        except OSError:
            try:
                self.revert(switch)  # best effort: the next switch or revert starts from memory
            except OSError as error:
                log.error("could not undo a partial switch: %s", error.strerror)
            raise
        return switch

    def _revert(self, switch: Switch) -> None:
        """Undoes `switch`: `active` back to the old deployment (or none), then `previous` to what
        it was. Between the two steps `previous` equals `active`, which is still complete."""
        if not switch.changed:
            return
        if switch.old_target is not None:
            self._point(ACTIVE, switch.old_target)
        else:
            self._unlink(ACTIVE)
        if switch.old_previous is not None:
            self._point(PREVIOUS, switch.old_previous)
        else:
            self._unlink(PREVIOUS)

    def confirm(self, deployed: Deployed, switch: Switch) -> None:
        """The renderer has the new deployment on screen: report it."""
        if switch.changed and self.active is not None:
            self.previous = self.active
        self.active = deployed
        self.confirmed = True

    def _point(self, link: str, target: str) -> None:
        path = self._data_dir / link
        tmp = self._data_dir / f".{link}.tmp"
        tmp.unlink(missing_ok=True)
        os.symlink(target, tmp)
        os.replace(tmp, path)
        fsync_dir(self._data_dir)

    def _unlink(self, link: str) -> None:
        path = self._data_dir / link
        if os.path.lexists(path):
            path.unlink()
            fsync_dir(self._data_dir)

    # gc

    def gc(self) -> None:
        """Deletes every `deployments/*` entry except what `active`, `previous` and a staging
        deployment name. Reads the links from disk, never from memory."""
        keep = {_name_of(self._link_target(link)) for link in (ACTIVE, PREVIOUS)}
        keep.add(self._staging)
        try:
            entries = list(self._root.iterdir())
        except FileNotFoundError:
            return
        for entry in entries:
            if entry.name in keep:
                continue
            try:
                if entry.is_dir() and not entry.is_symlink():
                    shutil.rmtree(entry)
                else:
                    entry.unlink()
            except OSError as error:
                log.warning("could not delete deployment %s: %s", entry.name[:12], error.strerror)
