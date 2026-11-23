"""The content-addressed media cache (player-spec.md §4, §6.4; sync-protocol.md §7).

`cache/sha256/<hex>.<ext>` holds verified media, `cache/tmp/<hex>.part` in-progress downloads.
Both names are built from a checksum's hex and its MIME type's extension, never from other text
(security.md MEDIA-5). `cache_entry` is the index; the filesystem is the truth, and `reconcile`
makes the two agree at startup. Eviction is M5: nothing here deletes a verified file except to
repair a mismatch.

All methods block (files, SQLite): call them through `watchdog.blocking`, except `verify`, which
is a coroutine that does its own threading.
"""

import hashlib
import logging
import os
import re
import shutil
import time
from collections.abc import Callable, Iterable
from pathlib import Path
from typing import Any

from signora_agent.db import Database
from signora_agent.timing import Clock
from signora_agent.watchdog import blocking
from signora_common.manifest import EXTENSIONS, AssetRef

log = logging.getLogger(__name__)

# Eviction keeps this share of the partition free (sync-protocol.md §7); a sync that cannot fit
# without going below it fails with `insufficient_storage`.
FREE_RESERVE = 0.15
STALE_PART_SECONDS = 7 * 24 * 3600
VERIFY_CHUNK = 4 * 1024 * 1024  # `verify` reads and hashes this much per thread hop

_MEDIA_FILE = re.compile(rf"^[0-9a-f]{{64}}\.({'|'.join(EXTENSIONS.values())})$")
_PART_FILE = re.compile(r"^[0-9a-f]{64}\.part$")


class Cache:
    def __init__(
        self,
        data_dir: Path,
        db: Database,
        clock: Clock,
        disk_usage: Callable[[Path], tuple[int, int]] | None = None,
    ) -> None:
        self.media_dir = data_dir / "cache" / "sha256"
        self.tmp_dir = data_dir / "cache" / "tmp"
        self._db, self._clock = db, clock
        self._disk_usage = disk_usage or _disk_usage

    def ensure_dirs(self) -> None:
        for directory in (self.media_dir, self.tmp_dir):
            directory.mkdir(mode=0o750, parents=True, exist_ok=True)

    def path(self, ref: AssetRef) -> Path:
        return self.media_dir / ref.cache_name

    def part(self, ref: AssetRef) -> Path:
        return self.tmp_dir / f"{ref.hex}.part"

    def has(self, ref: AssetRef) -> bool:
        """The file is in the index and on disk with the manifest's size. Trusted by size: the
        full hash was checked when it was downloaded (sync-protocol.md §7). A file of the wrong
        size is corrupt and removed, so the next plan fetches it again."""
        rows = self._db.run(
            "SELECT ext, size_bytes FROM cache_entry WHERE checksum = ?", (ref.hex,)
        )
        if not rows:
            return False
        path = self.path(ref)
        try:
            ok = rows[0][0] == EXTENSIONS[ref.mime_type] and path.stat().st_size == ref.size_bytes
        except OSError:
            ok = False
        if not ok:
            log.warning("cache entry %s… does not match its file; dropping it", ref.hex[:12])
            self.drop(ref.hex)
        return ok

    def known(self, checksum: str, mime_type: str) -> AssetRef | None:
        """A cached file by checksum alone, with the size the index recorded (the fallback from
        `config` carries no size). Dropped like `has` when file and row disagree."""
        hex_digest = checksum.removeprefix("sha256:")
        rows = self._db.run("SELECT size_bytes FROM cache_entry WHERE checksum = ?", (hex_digest,))
        if not rows:
            return None
        ref = AssetRef(checksum=checksum, mime_type=mime_type, size_bytes=rows[0][0])
        return ref if self.has(ref) else None

    def add(self, ref: AssetRef) -> None:
        """Indexes a file that was just verified and renamed into place."""
        now = self._clock.now().isoformat()
        self._db.run(
            "INSERT OR REPLACE INTO cache_entry"
            " (checksum, ext, size_bytes, added_at, last_used_at) VALUES (?, ?, ?, ?, ?)",
            (ref.hex, EXTENSIONS[ref.mime_type], ref.size_bytes, now, now),
        )

    def touch(self, refs: Iterable[AssetRef]) -> None:
        """Marks files as used now: a manifest that uses them was activated (player-spec §6.4)."""
        now = self._clock.now().isoformat()
        for ref in refs:
            self._db.run(
                "UPDATE cache_entry SET last_used_at = ? WHERE checksum = ?", (now, ref.hex)
            )

    def drop(self, hex_digest: str) -> None:
        """Removes a file and its row."""
        rows = self._db.run("SELECT ext FROM cache_entry WHERE checksum = ?", (hex_digest,))
        for (ext,) in rows:
            if ext in EXTENSIONS.values():
                (self.media_dir / f"{hex_digest}.{ext}").unlink(missing_ok=True)
        self._db.run("DELETE FROM cache_entry WHERE checksum = ?", (hex_digest,))

    async def verify(self, hex_digest: str) -> bool:
        """Re-hashes a cached file (sync-protocol.md §13). False, after dropping it, when the file
        is missing, unindexed or does not hash to its name; the next sync plan fetches it again.
        The hash runs in a thread one chunk at a time, so the event loop stays free and a cancel
        (shutdown) stops between chunks without leaving a thread or half a drop behind."""
        rows = await blocking(
            "cache", self._db.run, "SELECT ext FROM cache_entry WHERE checksum = ?", (hex_digest,)
        )
        ok = False
        if rows and rows[0][0] in EXTENSIONS.values():
            ok = await _rehash(self.media_dir / f"{hex_digest}.{rows[0][0]}", hex_digest)
        if not ok:
            log.warning("cache file %s… failed re-verification; dropping it", hex_digest[:12])
            await blocking("cache", self.drop, hex_digest)
        return ok

    def free_for_download(self) -> int:
        """Bytes a sync may add without taking the partition below its free reserve."""
        free, total = self._disk_usage(self.media_dir)
        return free - int(total * FREE_RESERVE)

    def reconcile(self) -> None:
        """Startup (player-spec.md §6.4): drop rows without a (right-sized) file, index files
        named `<hex>.<ext>` that have no row, delete other files, delete `tmp/` parts older than
        7 days and anything in `tmp/` that is not a part."""
        self.ensure_dirs()
        rows = self._db.run("SELECT checksum, ext, size_bytes FROM cache_entry")
        indexed = set()
        for checksum, ext, size in rows:
            path = self.media_dir / f"{checksum}.{ext}"
            try:
                good = ext in EXTENSIONS.values() and path.stat().st_size == size
            except OSError:
                good = False
            if good:
                indexed.add(path.name)
            else:
                log.warning("cache entry %s… has no usable file; dropping it", str(checksum)[:12])
                self._db.run("DELETE FROM cache_entry WHERE checksum = ?", (checksum,))
                path.unlink(missing_ok=True)
        now_text = self._clock.now().isoformat()
        for path in self.media_dir.iterdir():
            if path.name in indexed:
                continue
            if _MEDIA_FILE.match(path.name) and path.is_file() and not path.is_symlink():
                # Renamed into place only after verification, so a lost index (or a power cut
                # between rename and insert) never costs the file: index it again.
                hex_digest, ext = path.name.split(".")
                self._db.run(
                    "INSERT OR REPLACE INTO cache_entry"
                    " (checksum, ext, size_bytes, added_at, last_used_at) VALUES (?, ?, ?, ?, ?)",
                    (hex_digest, ext, path.stat().st_size, now_text, now_text),
                )
            else:
                log.warning("deleting cache file with an unexpected name %s", path.name[:80])
                _remove(path)
        now = time.time()
        for path in self.tmp_dir.iterdir():
            stale = not _PART_FILE.match(path.name) or _age(path, now) > STALE_PART_SECONDS
            if stale:
                _remove(path)


def _disk_usage(path: Path) -> tuple[int, int]:
    usage = shutil.disk_usage(path)
    return usage.free, usage.total


async def _rehash(path: Path, hex_digest: str) -> bool:
    digest = hashlib.sha256()

    def feed(file: Any) -> bool:
        chunk = file.read(VERIFY_CHUNK)
        digest.update(chunk)
        return bool(chunk)

    try:
        with path.open("rb") as file:
            while await blocking("verify cache file", feed, file):
                pass
    except OSError:
        return False
    return digest.hexdigest() == hex_digest


def _age(path: Path, now: float) -> float:
    try:
        return now - path.lstat().st_mtime
    except OSError:
        return 0.0


def _remove(path: Path) -> None:
    try:
        if path.is_dir() and not path.is_symlink():
            shutil.rmtree(path)
        else:
            path.unlink(missing_ok=True)
    except OSError as error:
        log.warning("could not delete %s: %s", path.name[:80], os.strerror(error.errno or 0))
