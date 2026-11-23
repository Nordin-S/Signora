"""The content-addressed media cache (player-spec.md §4, §6.4; sync-protocol.md §7).

`cache/sha256/<hex>.<ext>` holds verified media, `cache/tmp/<hex>.part` in-progress downloads.
Both names are built from a checksum's hex and its MIME type's extension, never from other text
(security.md MEDIA-5). `cache_entry` is the index; the filesystem is the truth, and `reconcile`
makes the two agree at startup. A verified file is deleted only to repair a mismatch or by
`make_room`, which sync planning calls (player-spec.md §6.5); nothing evicts in the background.

All methods block (files, SQLite): call them through `watchdog.blocking`, except `verify`, which
is a coroutine that does its own threading.
"""

import hashlib
import logging
import os
import re
import shutil
import sqlite3
import time
from collections.abc import Callable, Iterable
from pathlib import Path
from typing import Any, Literal

from signora_agent.db import Database
from signora_agent.timing import Clock
from signora_agent.watchdog import blocking
from signora_common.fs import fsync_dir
from signora_common.manifest import EXTENSIONS, AssetRef

log = logging.getLogger(__name__)

Verdict = Literal["ok", "bad", "missing", "error"]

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
            "SELECT ext, size_bytes, repair FROM cache_entry WHERE checksum = ?", (ref.hex,)
        )
        if not rows:
            return False
        if rows[0][2]:
            return False  # flagged by `verify`: the file stays until a download replaces it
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
        """Indexes a file that was just verified and renamed into place. A row that was flagged
        for repair is replaced, which clears the flag."""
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

    async def verify(self, hex_digest: str) -> Verdict:
        """Re-hashes a cached file (sync-protocol.md §13.1) and returns what it found:

        - `ok`: it hashes to its name.
        - `bad`: a completed hash differs. The row is flagged `repair` and the file stays, so the
          renderer and the boot check keep working until a verified download replaces it.
        - `missing`: no such file (or no usable row); the row is dropped, as `has` would.
        - `error`: any other I/O error. Nothing changes: a transient error must not cost a file.

        The hash runs in a thread one chunk at a time, so the event loop stays free and a cancel
        (shutdown) stops between chunks with nothing half done."""
        rows = await blocking(
            "cache",
            self._db.run,
            "SELECT ext, added_at FROM cache_entry WHERE checksum = ?",
            (hex_digest,),
        )
        if not rows or rows[0][0] not in EXTENSIONS.values():
            await blocking("cache", self.drop, hex_digest)
            return "missing"
        verdict = await _rehash(self.media_dir / f"{hex_digest}.{rows[0][0]}", hex_digest)
        if verdict == "bad":
            log.warning(
                "cache file %s… failed re-verification; flagged for repair", hex_digest[:12]
            )
            # Only the row that was hashed: a download that replaced the file meanwhile reset it.
            await blocking(
                "cache",
                self._db.run,
                "UPDATE cache_entry SET repair = 1 WHERE checksum = ? AND added_at = ?",
                (hex_digest, rows[0][1]),
            )
        elif verdict == "missing":
            await blocking("cache", self.drop, hex_digest)
        return verdict

    def flagged(self, hex_digest: str) -> bool:
        """The file failed re-verification and its repair is pending."""
        rows = self._db.run("SELECT repair FROM cache_entry WHERE checksum = ?", (hex_digest,))
        return bool(rows and rows[0][0])

    def repairs(self) -> set[str]:
        return {row[0] for row in self._db.run("SELECT checksum FROM cache_entry WHERE repair = 1")}

    def free_for_download(self) -> int:
        """Bytes a sync may add without taking the partition below its free reserve."""
        free, total = self._disk_usage(self.media_dir)
        return free - int(total * FREE_RESERVE)

    def make_room(self, needed: int, protected: set[str] | None) -> int:
        """Evicts least recently used files until `free_for_download() >= needed` (player-spec.md
        §6.5) and returns what is available afterwards, which is still short when everything
        unprotected is gone. `protected` is the hex of files that must stay; None means the
        caller could not tell, and nothing is evicted.

        Each victim's file is unlinked first (the directory is then synced) and its row deleted
        second: a crash in between leaves a row without a file, which `reconcile` (and `has`)
        drop. The other order would leave a file without a row, which
        `reconcile` would index again."""
        available = self.free_for_download()
        if available >= needed or protected is None:
            return available
        rows = self._db.run(
            "SELECT checksum, ext, size_bytes FROM cache_entry ORDER BY last_used_at, added_at"
        )
        victims: list[tuple[str, int]] = []
        for checksum, ext, size in rows:
            if checksum in protected or ext not in EXTENSIONS.values():
                continue
            try:
                (self.media_dir / f"{checksum}.{ext}").unlink(missing_ok=True)
            except OSError as error:
                log.warning("could not evict %s…: %s", checksum[:12], os.strerror(error.errno or 0))
                continue
            victims.append((checksum, size))
            available = self.free_for_download()
            if available >= needed:
                break
        if victims:
            # The unlinks must be durable before the rows go: after a power cut a surviving file
            # without a row would be indexed again as the newest.
            try:
                fsync_dir(self.media_dir)
                for checksum, size in victims:
                    self._db.run("DELETE FROM cache_entry WHERE checksum = ?", (checksum,))
                    log.info("evicted cache file %s… (%d bytes)", checksum[:12], size)
            except (OSError, sqlite3.Error) as error:
                # Rows without files are dropped by `reconcile` and `has`; the sync goes on.
                log.warning("could not finish an eviction: %s", error)
        return available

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


async def _rehash(path: Path, hex_digest: str) -> Verdict:
    digest = hashlib.sha256()

    def feed(file: Any) -> bool:
        chunk = file.read(VERIFY_CHUNK)
        digest.update(chunk)
        return bool(chunk)

    try:
        with path.open("rb") as file:
            while await blocking("verify cache file", feed, file):
                pass
    except FileNotFoundError:
        return "missing"
    except OSError as error:
        log.warning(
            "could not read cache file %s…: %s", hex_digest[:12], os.strerror(error.errno or 0)
        )
        return "error"
    return "ok" if digest.hexdigest() == hex_digest else "bad"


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
