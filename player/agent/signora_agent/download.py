"""Resumable, hashed downloads from object storage (sync-protocol.md §7, §13; MEDIA-2, MEDIA-4).

`UrlPool` asks `POST /media-urls` for presigned URLs, lazily and in batches. `Downloader.fetch`
downloads one file into `cache/tmp/<hex>.part`, resumes it with `Range`, hashes the bytes while they
stream in, and moves it into `cache/sha256/<hex>.<ext>` only after size and SHA-256 match.

Presigned URLs are the authorization: the storage client sends no credentials, and URLs never reach
a log or an exception message (MEDIA-2), only checksum prefixes do.
"""

import asyncio
import hashlib
import logging
import os
import re
from collections.abc import Awaitable, Callable
from dataclasses import dataclass
from pathlib import Path
from typing import Any, BinaryIO
from urllib.parse import urlsplit

import httpx
from pydantic import BaseModel, ConfigDict, Field, ValidationError
from pydantic.alias_generators import to_camel

from signora_agent.api import ApiError, Reply, Unreachable
from signora_agent.cache import Cache
from signora_agent.timing import Backoff, Clock
from signora_agent.watchdog import blocking
from signora_common.fs import fsync_dir
from signora_common.ipc import Checksum, Timestamp
from signora_common.manifest import AssetRef

log = logging.getLogger(__name__)

MEDIA_URLS = "/device/v1/media-urls"
BATCH_SIZE = 100  # api-spec.md §8.4
REFRESH_MARGIN = 120.0  # a URL within 2 min of its expiry is replaced before use
MAX_URL_LIFETIME = 3600.0  # a server that claims more is not believed
MAX_ATTEMPTS = 10  # per file, then `download_failed` (sync-protocol.md §13)
CHUNK_SIZE = 256 * 1024
# The part is synced every 16 MiB, so a power cut loses at most that much of a download: written
# bytes otherwise sit in the page cache for ~30 s, and a cut loses them all (#167).
SYNC_EVERY = 16 << 20
# Retries of one file: short, because the sync as a whole backs off by manifest (§5).
DOWNLOAD_BACKOFF = (2.0, 60.0)
# sync-protocol.md §13: a download that gets no bytes for 60 s is aborted and resumed.
STORAGE_TIMEOUT = httpx.Timeout(60.0, connect=10.0)

_CONTENT_RANGE = re.compile(r"^bytes (\d+)-(\d+)/(\d+|\*)$")


class DownloadFailed(Exception):
    """A file that cannot be had: ends the sync. `code` is the sync-status `errorCode`."""

    def __init__(self, code: str, message: str) -> None:
        super().__init__(f"{code}: {message}")
        self.code, self.message = code, message


class _Mismatch(Exception):
    """The bytes are the wrong size or hash."""


class _UrlRefused(Exception):
    """Storage answered 400 or 403: the URL expired or is not valid (R2 says 403, Garage 400)."""


class _Retry(Exception):
    """A failed attempt that may succeed later; the message names no URL."""


class _UrlEntry(BaseModel):
    model_config = ConfigDict(alias_generator=to_camel, validate_by_name=True, extra="ignore")

    checksum: Checksum
    url: str = Field(max_length=4096)
    size_bytes: int = Field(gt=0)
    expires_at: Timestamp


class _UrlReply(BaseModel):
    model_config = ConfigDict(extra="ignore")

    urls: list[_UrlEntry]
    denied: list[str] = []


@dataclass
class _Url:
    url: str
    size_bytes: int
    deadline: float  # monotonic


Digest = Any  # a hashlib sha256 object
Post = Callable[[str, dict[str, Any]], Awaitable[Reply]]


class UrlPool:
    """Presigned URLs by checksum. One `POST /media-urls` at a time, for the file asked for and the
    next ones waiting in `queue` (at most 100 per call), so a long manifest never holds URLs that
    expire before their turn."""

    def __init__(
        self,
        post: Post,
        clock: Clock,
        queue: Callable[[], list[AssetRef]],
        *,
        allow_http: bool,
    ) -> None:
        self._post, self._clock, self._queue = post, clock, queue
        self._allow_http = allow_http
        self._urls: dict[str, _Url] = {}
        self._lock = asyncio.Lock()

    def invalidate(self, ref: AssetRef) -> None:
        self._urls.pop(ref.hex, None)

    async def url_for(self, ref: AssetRef) -> str:
        entry = self._fresh(ref.hex)
        if entry is None:
            async with self._lock:
                entry = self._fresh(ref.hex)  # a batch another file triggered may have it
                if entry is None:
                    await self._fetch(ref)
                    entry = self._urls.get(ref.hex)  # just fetched: used even if it expires soon
        if entry is None:
            raise DownloadFailed("download_failed", "the server returned no URL")
        return entry.url

    async def size_of(self, ref: AssetRef) -> int:
        """The size the server knows for a file whose size the device does not (the fallback
        from `config`)."""
        await self.url_for(ref)
        return self._urls[ref.hex].size_bytes

    def _fresh(self, hex_digest: str) -> _Url | None:
        entry = self._urls.get(hex_digest)
        if entry and self._clock.monotonic() < entry.deadline - REFRESH_MARGIN:
            return entry
        return None

    async def _fetch(self, ref: AssetRef) -> None:
        self._urls.pop(ref.hex, None)  # a refresh that omits it must not fall back to this one
        batch = [ref]
        for other in self._queue():
            if len(batch) >= BATCH_SIZE:
                break
            if other.hex != ref.hex and self._fresh(other.hex) is None:
                batch.append(other)
        reply = await self._post(MEDIA_URLS, {"checksums": [item.checksum for item in batch]})
        try:
            parsed = _UrlReply.model_validate(reply.body)
        except ValidationError:
            raise DownloadFailed("download_failed", "malformed media-urls response") from None
        wanted = {item.checksum for item in batch}
        if ref.checksum in parsed.denied:
            raise DownloadFailed("download_failed", "the server denied this file")
        for entry in parsed.urls:
            if entry.checksum not in wanted:
                continue
            self._check_url(entry.url)
            now = reply.date or self._clock.now()  # the server's own clock for its own expiry
            lifetime = (entry.expires_at - now).total_seconds()
            deadline = self._clock.monotonic() + min(max(lifetime, 0.0), MAX_URL_LIFETIME)
            self._urls[entry.checksum.removeprefix("sha256:")] = _Url(
                entry.url, entry.size_bytes, deadline
            )

    def _check_url(self, url: str) -> None:
        parts = urlsplit(url)
        secure = parts.scheme == "https" or (parts.scheme == "http" and self._allow_http)
        if not secure or not parts.hostname or parts.username or parts.password:
            raise DownloadFailed("download_failed", "the server sent an unusable storage URL")


class Downloader:
    def __init__(
        self,
        cache: Cache,
        urls: UrlPool,
        client: httpx.AsyncClient,
        clock: Clock,
    ) -> None:
        self._cache, self._urls, self._client, self._clock = cache, urls, client, clock

    async def fetch(self, ref: AssetRef, progress: Callable[[int], None]) -> None:
        """Downloads `ref` into the cache, or raises DownloadFailed. `progress(n)` reports the
        bytes of this file now on disk (it goes back to 0 when a download restarts). A cancelled
        fetch leaves its `.part` behind: the next one resumes it."""
        backoff = Backoff(self._clock, *DOWNLOAD_BACKOFF)
        failures = mismatches = 0
        while True:
            refresh = False
            try:
                await self._attempt(ref, progress)
                return
            except _Mismatch:
                mismatches += 1
                await blocking("cache", _unlink, self._cache.part(ref))
                progress(0)
                if mismatches >= 2:
                    raise DownloadFailed(
                        "checksum_mismatch", f"{ref.hex[:12]}… failed verification twice"
                    ) from None
                log.warning("%s… failed verification; downloading it again", ref.hex[:12])
                continue
            except _UrlRefused:
                self._urls.invalidate(ref)
                refresh = True
            except (_Retry, Unreachable, ApiError) as error:
                log.warning("download of %s… failed: %s", ref.hex[:12], error)
            except (
                httpx.HTTPError,
                httpx.InvalidURL,
            ) as error:  # never str(error): it can carry the URL
                log.warning("download of %s… failed: %s", ref.hex[:12], type(error).__name__)
            except OSError as error:
                raise DownloadFailed("storage_error", os.strerror(error.errno or 0)) from None
            failures += 1
            if failures >= MAX_ATTEMPTS:
                raise DownloadFailed(
                    "download_failed", f"{ref.hex[:12]}… failed {MAX_ATTEMPTS} times"
                )
            if not refresh:  # a new URL is no reason to wait
                await self._clock.sleep(backoff.next())

    async def _attempt(self, ref: AssetRef, progress: Callable[[int], None]) -> None:
        url = await self._urls.url_for(ref)
        part = self._cache.part(ref)
        have, digest = await _rehash(part, ref.size_bytes)
        progress(have)
        if have < ref.size_bytes:
            headers = {"Range": f"bytes={have}-"} if have else {}
            async with self._client.stream("GET", url, headers=headers) as response:
                status = response.status_code
                if status in (400, 403):
                    raise _UrlRefused
                if status == 206:
                    start = _range_start(response.headers.get("Content-Range"))
                    if not have or start != have:
                        await blocking("cache", _unlink, part)
                        raise _Retry("storage answered with a range we did not ask for")
                elif status == 200:
                    have, digest = 0, hashlib.sha256()  # the range was ignored: from the top
                elif status == 416:
                    await blocking("cache", _unlink, part)  # our part does not fit the object
                    raise _Retry("range not satisfiable")
                else:
                    raise _Retry(f"HTTP {status}")
                have = await self._stream(response, part, have, digest, ref, progress)
        if have != ref.size_bytes:
            raise _Retry("the stream ended early")
        if digest.hexdigest() != ref.hex:
            raise _Mismatch
        await blocking("commit", self._commit, ref, part)

    async def _stream(
        self,
        response: httpx.Response,
        part: Path,
        have: int,
        digest: Digest,
        ref: AssetRef,
        progress: Callable[[int], None],
    ) -> int:
        return await stream_to_part(response, part, have, digest, ref.size_bytes, progress)

    def _commit(self, ref: AssetRef, part: Path) -> None:
        """Verified: rename into place, persist the entries, then index (sync-protocol.md §7)."""
        os.replace(part, self._cache.path(ref))
        fsync_dir(self._cache.media_dir)
        fsync_dir(self._cache.tmp_dir)
        self._cache.add(ref)


async def stream_to_part(
    response: httpx.Response,
    part: Path,
    have: int,
    digest: Digest,
    size: int,
    progress: Callable[[int], None],
) -> int:
    """Appends the response body to `part` (which holds `have` bytes, hashed in `digest`; a
    fresh part when `have` is 0), fsyncing every 16 MiB and at the end. Raises `_Mismatch` when
    more than `size` bytes arrive. Returns the bytes now in the part."""
    flags = os.O_WRONLY | os.O_CREAT | os.O_NOFOLLOW | os.O_CLOEXEC
    flags |= os.O_APPEND if have else os.O_TRUNC
    file = os.fdopen(os.open(part, flags, 0o640), "ab" if have else "wb")
    unsynced = 0
    try:
        # Raw bytes: hashed as stored, whatever Content-Encoding says.
        async for chunk in response.aiter_raw(CHUNK_SIZE):
            have += len(chunk)
            if have > size:
                raise _Mismatch  # more than expected
            file.write(chunk)
            digest.update(chunk)
            progress(have)
            unsynced += len(chunk)
            if unsynced >= SYNC_EVERY:
                file.flush()
                await blocking("fsync part", os.fsync, file.fileno())
                unsynced = 0
        file.flush()
        await blocking("fsync part", os.fsync, file.fileno())
    finally:
        file.close()
    return have


# One read per `blocking` call: no single call grows with the file, so the watchdog (120 s) never
# sees a multi-gigabyte re-hash as a wedge.
HASH_CHUNK = 4 << 20


def _open_part(part: Path, size: int) -> BinaryIO | None:
    """The part for reading, or None when there is none. A part longer than the file is not
    ours: it is deleted."""
    try:
        fd = os.open(part, os.O_RDONLY | os.O_NOFOLLOW | os.O_CLOEXEC)
    except FileNotFoundError:
        return None
    file = os.fdopen(fd, "rb")
    if os.fstat(fd).st_size > size:
        file.close()
        part.unlink(missing_ok=True)
        return None
    return file


async def _rehash(part: Path, size: int) -> tuple[int, Digest]:
    """The length and running hash of an existing part."""
    digest = hashlib.sha256()
    file = await blocking("open part", _open_part, part, size)
    if file is None:
        return 0, digest
    total = 0
    try:
        while chunk := await blocking("hash part", file.read, HASH_CHUNK):
            digest.update(chunk)
            total += len(chunk)
    finally:
        file.close()
    return total, digest


def _unlink(path: Path) -> None:
    path.unlink(missing_ok=True)


def _range_start(header: str | None) -> int | None:
    match = _CONTENT_RANGE.match(header or "")
    return int(match.group(1)) if match else None
