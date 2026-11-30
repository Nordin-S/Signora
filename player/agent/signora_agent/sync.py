"""The sync engine: from `desired` to a manifest whose every file is cached and verified
(sync-protocol.md §4, §5, §7, §13; player-spec.md §6.3).

One sync at a time, in its own task, independent of the check-in timer. The check-in loop calls
`request()` with every reply; the engine fetches the manifest, verifies it, plans what is missing,
checks the space, downloads and then hands a `CachedManifest` to `stage` and `on_cached`. Those
callbacks are the seam for staging and activation (`deployments.py`, `activation.py`): the
engine writes no staging directory, `ready` marker or `active` link itself, and a sync that is
already in `stage` or
`on_cached` is never aborted. The backoff of a manifest is forgotten only once it is active.

    Idle → FetchingManifest → Planning → Downloading → (cached) → stage → Staged → on_cached
              any state → Idle when `desired` changes (verified files stay in the cache)
              any state → Failed, retried after the backoff of that manifest hash

Per-run scratch (`_Run`) holds the counters and the queue of one sync, so an aborted run leaves
nothing behind but its `.part` files, which the next run resumes.
"""

import asyncio
import contextlib
import json
import logging
import re
import threading
from collections import deque
from collections.abc import Awaitable, Callable
from dataclasses import asdict, dataclass, replace
from datetime import datetime, timedelta
from typing import Any

import httpx

from signora_agent import system
from signora_agent.api import (
    SYNC_STATUS,
    ApiError,
    DeviceApi,
    Reply,
    Unreachable,
)
from signora_agent.cache import Cache
from signora_agent.db import Database
from signora_agent.download import Downloader, DownloadFailed, UrlPool
from signora_agent.pairing import NeedsPairing, Revoked, Tokens
from signora_agent.timing import Backoff, Clock
from signora_agent.watchdog import blocking
from signora_common.manifest import (
    AssetRef,
    Manifest,
    ManifestError,
    hex_of,
    manifest_hash,
    parse_manifest,
)

log = logging.getLogger(__name__)

MANIFEST_MAX_BYTES = 8 * 1024 * 1024  # 10,000 items are about 6 MB
PARALLEL_DOWNLOADS = 2
REPORT_INTERVAL = 10.0  # progress reports at most this often (sync-protocol.md §7)
# Backoff per manifest hash after a failed sync: 1, 5, 15, then every 60 min (§5).
FAILURE_BACKOFF = (60.0, 300.0, 900.0, 3600.0)
STORAGE_RETRY = 900.0  # insufficient_storage: space may free up
MAX_BACKOFF_SECONDS = 3600.0  # a wall clock stepped backwards must not park a manifest for long
UNEXPECTED_ERROR_PAUSE = 60.0
FALLBACK_BACKOFF = (60.0, 3600.0)  # the config fallback's own retries (best effort)

_UUID = re.compile(r"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$")
_CHECKSUM = re.compile(r"^sha256:[0-9a-f]{64}$")


@dataclass(frozen=True)
class Desired:
    deployment_id: str
    manifest_hash: str  # sha256:<hex>


@dataclass(frozen=True)
class FallbackRef:
    """`config.fallback`: the organization's fallback image for this device's rotation. Its size
    comes from the media-urls response."""

    checksum: str
    mime_type: str


def parse_desired(value: object) -> Desired | None:
    """`desired` from a check-in reply, or None when it is absent or malformed."""
    if not isinstance(value, dict):
        return None
    deployment_id, checksum = value.get("deploymentId"), value.get("manifestHash")
    if (
        isinstance(deployment_id, str)
        and isinstance(checksum, str)
        and _UUID.match(deployment_id)
        and _CHECKSUM.match(checksum)
    ):
        return Desired(deployment_id, checksum)
    return None


def parse_fallback(value: object) -> FallbackRef | None:
    if not isinstance(value, dict):
        return None
    checksum, mime_type = value.get("checksum"), value.get("mimeType")
    if (
        isinstance(checksum, str)
        and isinstance(mime_type, str)
        and _CHECKSUM.match(checksum)
        and mime_type in ("image/jpeg", "image/png")
    ):
        return FallbackRef(checksum, mime_type)
    return None


@dataclass(frozen=True)
class CachedManifest:
    """Manifest M, fully cached and verified: every file in `assets` is in `cache/sha256/` with
    the right size and hash (`Cache.path(ref)`). `raw` is the exact bytes that hash to
    `manifest_hash`, for `deployments/<hex>/manifest.json`. The manifest's own `fallback` is one of
    `assets`; `config.fallback` is not part of it (it is synced on its own, best effort)."""

    deployment_id: str
    manifest_hash: str
    raw: bytes
    manifest: Manifest
    assets: dict[str, AssetRef]


# Both may raise SyncFailure: the sync ends there and is retried after the manifest's backoff.
Stage = Callable[[CachedManifest], Awaitable[None]]  # write deployments/<hex>, mark it `ready`
OnCached = Callable[[CachedManifest], Awaitable[None]]  # activate it; returns once it is on screen
# Boot: asks the renderer to play what `active` names; returns the deployments it could not play
# (deployment ID, manifest hash, reason), which the engine reports and backs off.
Resume = Callable[[], Awaitable[list[tuple[str, str, str]]]]


@dataclass(frozen=True)
class Report:
    """A sync-status report (api-spec.md §8.5). The check-in's `sync` block repeats the last."""

    state: str  # idle | downloading | staged | active | failed
    deployment_id: str | None = None
    manifest_hash: str | None = None
    bytes_done: int = 0
    bytes_total: int = 0
    files_done: int = 0
    files_total: int = 0
    error_code: str | None = None
    error_message: str | None = None

    def body(self) -> dict[str, Any]:
        return {
            "deploymentId": self.deployment_id,
            "manifestHash": self.manifest_hash,
            "state": self.state,
            "bytesDone": self.bytes_done,
            "bytesTotal": self.bytes_total,
            "filesDone": self.files_done,
            "filesTotal": self.files_total,
            "errorCode": self.error_code,
            "errorMessage": self.error_message,
        }

    def check_in_block(self) -> dict[str, Any]:
        """The check-in's `sync` (api-spec.md §8.2): no counters, and `active` is just idle."""
        return {
            "state": "idle" if self.state == "active" else self.state,
            "deploymentId": self.deployment_id,
            "manifestHash": self.manifest_hash,
            "errorCode": self.error_code,
            "errorMessage": self.error_message,
        }


class SyncFailure(Exception):
    """The sync ends here and is retried after the manifest's backoff."""

    def __init__(self, code: str, message: str, *, reportable: bool = True) -> None:
        super().__init__(f"{code}: {message}")
        self.code, self.message, self.reportable = code, message, reportable


class _Run:
    """The scratch of one sync run."""

    def __init__(self, desired: Desired) -> None:
        self.desired = desired
        self.queue: deque[AssetRef] = deque()
        self.active: list[AssetRef] = []  # taken off the queue, in flight: still wants a URL
        self.received: dict[str, int] = {}  # bytes on disk per file in flight or done
        self.bytes_total = self.files_total = self.files_done = 0

    def report(self, state: str) -> Report:
        return Report(
            state,
            self.desired.deployment_id,
            self.desired.manifest_hash,
            sum(self.received.values()),
            self.bytes_total,
            self.files_done,
            self.files_total,
        )


class SyncEngine:
    def __init__(
        self,
        api: DeviceApi,
        tokens: Tokens,
        clock: Clock,
        cache: Cache,
        db: Database,
        media: httpx.AsyncClient,
        *,
        allow_http: bool = False,
        stage: Stage | None = None,
        on_cached: OnCached | None = None,
        resume: Resume | None = None,
        active_hash: Callable[[], str | None] = lambda: None,
        protected: Callable[[], set[str] | None] = lambda: None,
    ) -> None:
        self._api, self._tokens, self._clock = api, tokens, clock
        self._cache, self._db, self._media = cache, db, media
        self._allow_http = allow_http
        self._stage, self._on_cached, self._active_hash = stage, on_cached, active_hash
        self._resume = resume
        self._protected = protected  # blocking: files on disk deployments name; None = unknown
        self._resumed: asyncio.Task[None] | None = None
        self._desired: Desired | None = None
        self._requested = False  # a check-in answered: `_desired` is what the server wants
        self._fallback: FallbackRef | None = None
        self._changed = asyncio.Event()  # `desired` changed: aborts a running manifest sync
        self._wake = asyncio.Event()  # desired or the config fallback changed
        self._done: str | None = None  # the manifest hash that is cached and handed on
        self._stale = False  # a cached file awaits repair: plan the idle manifest again
        self._promoted: Report | None = None  # see _confirm_restored
        self._quiet = False  # a cache repair runs: no reports (sync-protocol.md §13.1)
        self._fb_key: str | None = None  # the config fallback being tried, and its backoff
        self._fb_backoff: Backoff | None = None
        self._fb_next = 0.0  # monotonic
        self._manifest_copy: tuple[str, bytes] | None = None  # for If-None-Match
        self.report = Report("idle")  # what the check-in repeats
        self._dirty = asyncio.Event()  # a report is waiting to be sent
        self._urgent = asyncio.Event()  # ... and must not wait for the interval
        self._sent_at: float | None = None
        self._seq = self._persisted = 0  # report persistence: only the newest write counts
        self._to_persist: tuple[int, Report] | None = None
        self._persist_event = asyncio.Event()
        self._persist_lock = threading.Lock()

    # The check-in side

    def request(self, desired: Desired | None, fallback: FallbackRef | None) -> None:
        """What the server wants now. Wakes the engine only when that differs from before, so a
        check-in every 30 s does not abort a running sync. A changed `desired` aborts a running
        manifest sync; a changed `config.fallback` never does (it is best effort)."""
        first, self._requested = not self._requested, True
        if first and self.report.manifest_hash != (desired.manifest_hash if desired else None):
            self.report = Report("idle")  # a boot failure about a manifest the server dropped
        if fallback != self._fallback:
            self._fallback = fallback
            self._wake.set()
        if desired != self._desired:
            self._desired = desired
            if self.report.manifest_hash != (desired.manifest_hash if desired else None):
                self.report = Report("idle")  # nothing to repeat about a manifest nobody wants
            self._changed.set()
            self._wake.set()

    def invalidate(self, hex_digest: str) -> None:
        """A cached file failed re-verification and is flagged for repair (sync-protocol.md
        §13.1). When the desired manifest names it, the engine plans that manifest once more and
        downloads what is flagged or missing, although its hash is already active. Nothing is
        staged, activated or reported (§9: the deployment row stays `active`); the check-in's
        `sync` block shows `downloading` meanwhile. A file only `previous` names stays flagged
        until a desired manifest names it."""
        desired, copy = self._desired, self._manifest_copy
        if desired is None:
            return
        if copy is not None and copy[0] == desired.manifest_hash:
            try:
                names = {ref.hex for ref in parse_manifest(copy[1]).assets().values()}
            except ManifestError:
                names = set()
            if hex_digest not in names:
                return
        self._stale = True
        self._wake.set()

    def check_in_block(self) -> dict[str, Any]:
        return self.report.check_in_block()

    def load(self) -> None:
        """Restores the last persisted report (blocking). A sync that was running when the agent
        stopped is not running now."""
        self._stale = bool(self._cache.repairs())  # a repair pending at shutdown goes on
        rows = self._db.run("SELECT value FROM kv WHERE key = 'last_sync_report'")
        if not rows:
            return
        try:
            saved = Report(**json.loads(rows[0][0]))
        except (TypeError, ValueError):
            return
        if saved.state in ("staged", "failed"):
            self.report = saved

    # The main loop

    async def run(self) -> None:
        reporter = asyncio.create_task(self._reporter())
        persister = asyncio.create_task(self._persister())
        # The boot resume runs beside the loop: a renderer that is slow to answer delays staging
        # and activation (which wait for it), never the downloads of a new deployment.
        self._resumed = asyncio.create_task(self._resume_boot())
        try:
            while True:
                try:
                    await self._step()
                except (asyncio.CancelledError, GeneratorExit):
                    raise
                except Exception:
                    log.exception("the sync engine hit an unexpected error")
                    await self._clock.sleep(UNEXPECTED_ERROR_PAUSE)
        finally:
            reporter.cancel()
            persister.cancel()
            self._resumed.cancel()
            await asyncio.gather(reporter, persister, self._resumed, return_exceptions=True)
            if self._to_persist:  # flushed before the caller closes the database
                await blocking("sync state", self._persist, *self._to_persist)

    async def _resume_boot(self) -> None:
        """Confirms the deployment on disk with the renderer (sync-protocol.md §8.2) and reports
        and backs off each one that failed. A failure is handled only while it concerns the
        desired manifest (or none is known yet): a report about a manifest the server no longer
        wants would stay in every check-in. An error is logged; it never stops the engine."""
        if self._resume is None:
            return
        try:
            failed = await self._resume()
            await self._confirm_restored(failed)
            for deployment_id, checksum, reason in failed:
                desired = self._desired
                unknown = not self._requested  # no check-in answer yet
                if unknown or (desired is not None and desired.manifest_hash == checksum):
                    await self._failed(
                        _Run(Desired(deployment_id, checksum)),
                        SyncFailure("activation_failed", reason),
                    )
                else:
                    log.warning("boot deployment %s… failed: %s", checksum[7:19], reason)
            if failed:
                self._wake.set()  # `active` changed: look at `desired` again
        except asyncio.CancelledError:
            raise
        except Exception:
            log.exception("the boot resume hit an unexpected error")

    async def _confirm_restored(self, failed: list[tuple[str, str, str]]) -> None:
        """A restored `staged` or `failed` report for the deployment that is `active` on disk and
        that the renderer just confirmed is stale: a power cut hit the activation wait (or the
        report after it). It becomes the `active` report (sent once, persisted, attempts
        forgotten), so the check-in shows `idle` (sync-protocol.md §8.2). The counters stay."""
        report, active = self.report, self._active_hash()
        if not (
            report.state in ("staged", "failed")
            and report.manifest_hash is not None
            and report.manifest_hash == active
            and all(checksum != active for _, checksum, _ in failed)
        ):
            return
        promoted = replace(report, state="active", error_code=None, error_message=None)
        await blocking(
            "sync backoff", self._forget_attempts, Desired(report.deployment_id or "", active)
        )
        if self.report is not report or self._active_hash() != active:
            return  # a sync published or switched meanwhile: its report is newer
        quiet, self._quiet = self._quiet, False  # a cache repair must not swallow this
        try:
            self.publish(promoted, urgent=True, persist=True)
        finally:
            self._quiet = quiet
        if quiet:
            self._promoted = promoted  # the repair restores its `before`: this one instead

    async def _reverify(self, cached: CachedManifest) -> None:
        """After `activation_failed` (sync-protocol.md §8.2): re-hashes the files of the manifest
        that never played (not named by `active` or `previous`, which are known to play) and
        flags a bad one for repair, so the retry downloads it again. A file damaged in the cache
        before it ever played is not caught by `suspect_file`. Runs once, in threads, a file at a
        time, only for `all_items_failed` (a renderer problem is not about the files); the caller
        cancels it when `desired` changes or the engine stops, between chunks."""
        try:
            known = await blocking("plan", self._protected) or set()
            known |= await blocking("cache", self._cache.repairs)  # already flagged
            for ref in sorted(cached.assets.values(), key=lambda ref: ref.size_bytes):
                if ref.hex in known:
                    continue
                known.add(ref.hex)  # one file may be several items
                await self._cache.verify(ref.hex)  # `bad` flags it; the retry downloads it
        except asyncio.CancelledError:
            raise
        except Exception:
            log.exception("re-verifying the files of a failed activation hit an error")

    async def _replace_resume(self) -> bool:
        """An activation replaces a boot resume that is still waiting for the renderer: it asks
        the renderer itself, and rolls back to the deployment on disk if that fails. Returns
        whether a resume was cut short (to be started again after a rollback)."""
        resumed = self._resumed
        if resumed is None or resumed.done():
            return False
        resumed.cancel()
        await asyncio.gather(resumed, return_exceptions=True)
        return True

    async def _step(self) -> None:
        # Cleared before the target is read, with no await between: a change after this point is
        # seen by the next wait.
        self._changed.clear()
        self._wake.clear()
        desired, fallback = self._desired, self._fallback
        # A different desired hash starts from a clean slate, run or not (§5).
        if self._requested:  # before the first check-in answer nothing is known: keep it all
            await blocking("sync backoff", self._forget_other_manifests, desired)
        waits: list[float] = []
        if desired is not None and not self._idle_for(desired):
            delay = await blocking("sync backoff", self._backoff_remaining, desired)
            if delay <= 0:
                await self._sync_manifest(desired)
                return
            waits.append(delay)
        if fallback is not None:
            wait = await self._fallback_step(fallback)
            if wait == 0:
                return  # a change interrupted it, or it just arrived: look again
            if wait is not None:
                waits.append(wait)
        if waits:
            await self._race(self._clock.sleep(min(waits)), self._wake)
        else:
            await self._wake.wait()

    def _at(self, desired: Desired) -> bool:
        return desired.manifest_hash in (self._active_hash(), self._done)

    def _idle_for(self, desired: Desired) -> bool:
        return self._at(desired) and not self._stale

    async def _sync_manifest(self, desired: Desired) -> None:
        run = _Run(desired)
        refetch = self._stale and self._at(desired)
        self._stale = False  # a flag set during this run sets it again
        before = self.report
        self._promoted = None
        self._quiet = refetch
        try:
            cached = await self._run_one(run)
        finally:
            self._quiet = False
        if cached is None or self._desired != desired:  # failed, aborted or changed meanwhile
            self._stale = self._stale or refetch  # not known to be repaired: look again
            return
        if refetch:
            # The repaired files are where the deployment on disk and on screen expects them.
            await blocking("sync backoff", self._forget_attempts, desired)
            self.report = self._promoted or before
            return
        cut = await self._replace_resume()
        handed_on = False
        try:
            if self._stage is not None:
                await self._stage(cached)
            if self._desired != desired:  # superseded while staging: sync the newer one
                return
            self.publish(run.report("staged"), urgent=True, persist=True)
            if self._on_cached is not None:
                # Not abortable: activation is not undone by a newer `desired` mid-way (§5).
                await self._on_cached(cached)
            handed_on = True
        except SyncFailure as failure:
            await self._failed(run, failure)  # an activation that failed was reverted
            if failure.code == "activation_failed" and failure.message == "all_items_failed":
                if cut:  # the boot resume goes first: it must not wait for the hashing
                    cut = False
                    self._resumed = asyncio.create_task(self._resume_boot())
                await self._abortable(self._reverify(cached), self._changed)
            return
        except BaseException:
            self._done = None  # not handed on: the next step tries again
            raise
        finally:
            if cut and not handed_on:
                # The deployment on disk is still (or again) `active`: it needs confirming.
                self._resumed = asyncio.create_task(self._resume_boot())
        await blocking("sync backoff", self._forget_attempts, desired)
        self._done = desired.manifest_hash
        if self._on_cached is not None:
            self.publish(run.report("active"), urgent=True, persist=True)

    async def _fallback_step(self, fallback: FallbackRef) -> float | None:
        """`config.fallback` (sync-protocol.md §4): fetched when nothing else is to do, with its
        own backoff, and never reported as a sync failure. Returns None when it is cached, the
        seconds until its next try when it failed, 0 when it was interrupted or just fetched."""
        if fallback.checksum != self._fb_key:
            self._fb_key, self._fb_next = fallback.checksum, 0.0
            self._fb_backoff = Backoff(self._clock, *FALLBACK_BACKOFF)
        known = await blocking("plan", self._cache.known, fallback.checksum, fallback.mime_type)
        if known:
            return None
        remaining = self._fb_next - self._clock.monotonic()
        if remaining > 0:
            return remaining
        outcome = await self._abortable(self._fetch_fallback(fallback), self._wake)
        if outcome is True:
            return 0.0
        if outcome is False:
            assert self._fb_backoff is not None
            delay = self._fb_backoff.next()
            self._fb_next = self._clock.monotonic() + delay
            return delay
        return 0.0  # interrupted

    async def _fetch_fallback(self, fallback: FallbackRef) -> bool:
        """True when the file is cached now. Every failure is logged and False."""
        urls = UrlPool(self._authed_post, self._clock, list, allow_http=self._allow_http)
        try:
            sizeless = AssetRef(
                checksum=fallback.checksum, mime_type=fallback.mime_type, size_bytes=1
            )
            ref = sizeless.model_copy(update={"size_bytes": await urls.size_of(sizeless)})
            # Best effort: never evicts, which could cost the desired manifest's files.
            if ref.size_bytes > await blocking("space", self._cache.free_for_download):
                log.warning("not enough space for the fallback image")
                return False
            await Downloader(self._cache, urls, self._media, self._clock).fetch(
                ref, lambda _received: None
            )
        except (DownloadFailed, ApiError, Unreachable, Revoked, NeedsPairing, OSError) as error:
            log.warning("could not fetch the fallback image: %s", type(error).__name__)
            return False
        return True

    def _part_bytes(self, files: list[AssetRef]) -> int:
        total = 0
        for ref in files:
            with contextlib.suppress(OSError):
                total += min(self._cache.part(ref).stat().st_size, ref.size_bytes)
        return total

    async def _make_room(self, needed: int, extra: set[str]) -> int:
        """Space for `needed` bytes, evicting LRU files outside the protected set (player-spec.md
        §6.5): what deployments on disk name, the manifest being synced (`extra`) and the cached
        `config.fallback`. Returns the bytes available afterwards."""
        fallback = self._fallback

        def evict() -> int:
            protected = self._protected()
            if protected is not None:
                protected |= extra
                if fallback is not None:
                    protected.add(fallback.checksum.removeprefix("sha256:"))
            return self._cache.make_room(needed, protected)

        return await blocking("space", evict)

    async def _run_one(self, run: _Run) -> CachedManifest | None:
        result = await self._abortable(self._sync(run), self._changed)
        if isinstance(result, asyncio.CancelledError):
            log.info("sync of %s… aborted: desired changed", run.desired.manifest_hash[7:19])
            self.publish(Report("idle"))
            return None
        if isinstance(result, SyncFailure):
            await self._failed(run, result)
            return None
        if isinstance(result, BaseException):
            raise result
        return result

    @staticmethod
    async def _abortable(work: Awaitable[Any], event: asyncio.Event) -> Any:
        """The result (or exception, or CancelledError when aborted) of `work`, cancelled as
        soon as `event` is set. Verified files and `.part` files stay."""
        task = asyncio.ensure_future(work)
        waiter = asyncio.create_task(event.wait())
        try:
            await asyncio.wait({task, waiter}, return_when=asyncio.FIRST_COMPLETED)
        finally:
            waiter.cancel()
            if not task.done():
                task.cancel()
            results = await asyncio.gather(task, return_exceptions=True)
        return results[0]

    async def _failed(self, run: _Run, failure: SyncFailure) -> None:
        log.warning("sync of %s… failed: %s", run.desired.manifest_hash[7:19], failure)
        delay = await blocking(
            "sync backoff", self._record_failure, run.desired, failure.code, failure.message
        )
        log.info("next attempt in %.0f s unless desired changes", delay)
        if failure.reportable:
            self.publish(
                replace(
                    run.report("failed"),
                    error_code=failure.code,
                    error_message=system.plain_text(failure.message, 200),
                ),
                urgent=True,
                persist=True,
            )
        else:
            self.report = Report("idle")

    async def _sync(self, run: _Run) -> CachedManifest:
        """Fetch → plan → download, to a fully cached manifest or a SyncFailure."""
        desired = run.desired
        try:
            raw = await self._fetch_manifest(desired)
            try:
                manifest = parse_manifest(raw)
            except ManifestError as error:
                raise SyncFailure(error.code, error.reason) from None
            if str(manifest.deployment_id) != desired.deployment_id:
                raise SyncFailure("manifest_invalid", "deployment differs from desired")
            urls = UrlPool(
                self._authed_post,
                self._clock,
                lambda: [*run.active, *run.queue],
                allow_http=self._allow_http,
            )
            assets = manifest.assets()  # items and the manifest's own fallback
            missing = await blocking("plan", self._missing, list(assets.values()))
            missing.sort(key=lambda ref: ref.size_bytes)  # small first: activate sooner
            needed = sum(ref.size_bytes for ref in missing)
            # Bytes of a partial download already on disk need no room.
            to_free = needed - await blocking("space", self._part_bytes, missing)
            available = (
                await self._make_room(to_free, {ref.hex for ref in assets.values()})
                if missing
                else 0
            )
            if to_free > available:
                raise SyncFailure(
                    "insufficient_storage", f"needs {to_free} bytes, {max(available, 0)} available"
                )
            run.queue.extend(missing)
            run.bytes_total, run.files_total = needed, len(missing)
            if missing:
                self.publish(run.report("downloading"))
                downloader = Downloader(self._cache, urls, self._media, self._clock)
                await self._download(run, downloader)
        except DownloadFailed as error:
            raise SyncFailure(error.code, error.message) from None
        except OSError as error:
            raise SyncFailure("storage_error", error.strerror or "I/O error") from None
        except (Revoked, NeedsPairing):
            # The check-in loop finds out for itself; the sync just waits its backoff.
            raise SyncFailure("unauthorized", "no access token", reportable=False) from None
        cached = CachedManifest(desired.deployment_id, desired.manifest_hash, raw, manifest, assets)
        return cached

    async def _download(self, run: _Run, downloader: Downloader) -> None:
        async def worker() -> None:
            while run.queue:
                ref = run.queue.popleft()
                run.active.append(ref)

                def progress(received: int, ref: AssetRef = ref) -> None:
                    run.received[ref.hex] = received
                    self.publish(run.report("downloading"))

                try:
                    await downloader.fetch(ref, progress)
                finally:
                    run.active.remove(ref)
                run.received[ref.hex] = ref.size_bytes
                run.files_done += 1
                self.publish(run.report("downloading"), urgent=True)

        try:
            async with asyncio.TaskGroup() as group:
                for _ in range(min(PARALLEL_DOWNLOADS, len(run.queue))):
                    group.create_task(worker())
        except* Exception as errors:
            raise errors.exceptions[0] from None

    # Manifest

    async def _fetch_manifest(self, desired: Desired) -> bytes:
        known = self._manifest_copy if self._manifest_copy else None
        if known and known[0] != desired.manifest_hash:
            known = None
        path = f"/device/v1/deployments/{desired.deployment_id}"
        wanted = hex_of(desired.manifest_hash)
        try:
            blob = await self._authed(
                lambda token: self._api.get(
                    path,
                    token=token,
                    max_bytes=MANIFEST_MAX_BYTES,
                    if_none_match=wanted if known else None,
                )
            )
        except (ApiError, Unreachable) as error:
            raise SyncFailure("download_failed", f"manifest unavailable ({error})") from None
        if blob.status == 304 and known:
            return known[1]
        if blob.status != 200:
            raise SyncFailure("download_failed", f"manifest unavailable (HTTP {blob.status})")
        # A weak ETag is fine: a proxy that compressed the body weakens it (#165), and the binding
        # check is the body's own hash against the check-in's `desired`.
        etag = (blob.etag or "").strip().removeprefix("W/").strip('"').removeprefix("sha256:")
        if etag != wanted or manifest_hash(blob.body) != desired.manifest_hash:
            raise SyncFailure("manifest_invalid", "hash mismatch")
        self._manifest_copy = (desired.manifest_hash, blob.body)
        return blob.body

    # Planning

    def _missing(self, files: list[AssetRef]) -> list[AssetRef]:
        return [ref for ref in files if not self._cache.has(ref)]

    # Backoff (manifest_attempt)

    def _backoff_remaining(self, desired: Desired) -> float:
        rows = self._db.run(
            "SELECT next_attempt_at FROM manifest_attempt WHERE manifest_hash = ?",
            (desired.manifest_hash,),
        )
        if not rows:
            return 0.0
        remaining = (datetime.fromisoformat(rows[0][0]) - self._clock.now()).total_seconds()
        return min(max(remaining, 0.0), MAX_BACKOFF_SECONDS)

    def _record_failure(self, desired: Desired, code: str, message: str) -> float:
        rows = self._db.run(
            "SELECT attempts FROM manifest_attempt WHERE manifest_hash = ?",
            (desired.manifest_hash,),
        )
        attempts = (rows[0][0] if rows else 0) + 1
        base = (
            STORAGE_RETRY
            if code == "insufficient_storage"
            else FAILURE_BACKOFF[min(attempts - 1, len(FAILURE_BACKOFF) - 1)]
        )
        delay = self._clock.jittered(base)
        self._db.run(
            "INSERT OR REPLACE INTO manifest_attempt"
            " (manifest_hash, deployment_id, attempts, last_error_code, next_attempt_at)"
            " VALUES (?, ?, ?, ?, ?)",
            (
                desired.manifest_hash,
                desired.deployment_id,
                attempts,
                code,
                (self._clock.now() + timedelta(seconds=delay)).isoformat(),
            ),
        )
        return delay

    def _forget_other_manifests(self, desired: Desired | None) -> None:
        """A different desired hash starts from a clean slate (§5)."""
        self._db.run(
            "DELETE FROM manifest_attempt WHERE manifest_hash != ?",
            (desired.manifest_hash if desired else "",),
        )

    def _forget_attempts(self, desired: Desired) -> None:
        self._db.run(
            "DELETE FROM manifest_attempt WHERE manifest_hash = ?", (desired.manifest_hash,)
        )

    # Server calls

    async def _authed(self, call: Callable[[str], Awaitable[Any]]) -> Any:
        """`call(token)`, with one token refresh and retry on `401` (sync-protocol.md §3.3)."""
        token = await self._tokens.get()
        try:
            return await call(token)
        except ApiError as error:
            if error.status != 401:
                raise
        self._tokens.invalidate(token)
        return await call(await self._tokens.get())

    async def _authed_post(self, path: str, body: dict[str, Any]) -> Reply:
        return await self._authed(lambda token: self._api.post(path, body, token=token))

    # Reports

    def publish(self, report: Report, *, urgent: bool = False, persist: bool = False) -> None:
        """Makes `report` the latest: sent to the server at most every 10 s, or at once when
        `urgent` (a file finished, or the sync ended); `active` is published the same way."""
        self.report = report
        if self._quiet:
            return
        if persist:
            self._seq += 1
            self._to_persist = (self._seq, report)
            self._persist_event.set()
        self._dirty.set()
        if urgent:
            self._urgent.set()

    def _persist(self, seq: int, report: Report) -> None:
        with self._persist_lock:  # writes of one report at a time, and never an older one last
            if seq <= self._persisted:
                return
            try:
                self._db.run(
                    "INSERT OR REPLACE INTO kv (key, value, updated_at) VALUES (?, ?, ?)",
                    (
                        "last_sync_report",
                        json.dumps(asdict(report), separators=(",", ":")),
                        self._clock.now().isoformat(),
                    ),
                )
                self._persisted = seq
            except Exception as error:  # a closed database at shutdown, say
                log.warning("could not persist the sync report: %s", type(error).__name__)

    async def _persister(self) -> None:
        while True:
            await self._persist_event.wait()
            self._persist_event.clear()
            pending = self._to_persist
            if pending:
                await blocking("sync state", self._persist, *pending)
                if self._to_persist is pending:
                    self._to_persist = None

    async def _reporter(self) -> None:
        while True:
            await self._dirty.wait()
            if not self._urgent.is_set() and self._sent_at is not None:
                wait = self._sent_at + REPORT_INTERVAL - self._clock.monotonic()
                if wait > 0:
                    await self._race(self._clock.sleep(wait), self._urgent)
            self._dirty.clear()
            self._urgent.clear()
            report = self.report
            if report.state == "idle" or report.deployment_id is None:
                continue
            self._sent_at = self._clock.monotonic()
            try:
                await self._authed_post(SYNC_STATUS, _clamped(report.body()))
            except (ApiError, Unreachable, Revoked, NeedsPairing) as error:
                # Best effort: the next report, and the check-in's `sync` block, say it again.
                log.info("sync-status not delivered: %s", type(error).__name__)

    @staticmethod
    async def _race(sleep: Awaitable[None], event: asyncio.Event) -> None:
        """Returns when `sleep` is over or `event` is set."""
        tasks = {asyncio.ensure_future(sleep), asyncio.ensure_future(event.wait())}
        try:
            await asyncio.wait(tasks, return_when=asyncio.FIRST_COMPLETED)
        finally:
            for task in tasks:
                task.cancel()
            # Not suppressed: a cancel that lands while these finish must reach the caller.
            await asyncio.gather(*tasks, return_exceptions=True)


def _clamped(body: dict[str, Any]) -> dict[str, Any]:
    for key in ("errorCode", "errorMessage"):
        if body[key] is not None:
            body[key] = system.plain_text(body[key], 64 if key == "errorCode" else 200)
    return body
