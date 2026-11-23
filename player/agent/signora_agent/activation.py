"""Staging and atomic activation of a cached manifest (sync-protocol.md §5, §8.2; decisions D12,
D13; player-spec.md §8).

`stage` and `activate` are the engine's `stage` and `on_cached` callbacks, called one after the
other and one manifest at a time (the engine runs one sync at a time). Activation moves the links
first and then asks the renderer, which switches at the next item boundary (D12) and answers
`activated` when the first item of the new manifest is on screen. A failure or a timeout puts the
old links back and re-activates the old deployment (D13); the engine backs that manifest off.

The wait is 60 s plus the longest item of the outgoing manifest, because the renderer does not cut
the item on screen (a video of five minutes delays `activated` by up to five minutes). Without an
active manifest, or while the renderer shows a screen or the fallback, it is 60 s.

Cancellation (shutdown) during an activation puts the old links back too, so a stopped agent never
leaves a deployment active that nobody waited to see on screen. Every disk step runs in a thread
that a cancel waits for, so the links are never left half-way.
"""

import asyncio
import logging
from collections.abc import Awaitable, Callable
from typing import Any

from signora_agent.cache import Cache
from signora_agent.db import Database
from signora_agent.deployments import (
    Deployed,
    Deployments,
    StagingError,
    Switch,
    longest_item_seconds,
)
from signora_agent.ipc import RendererLink
from signora_agent.sync import CachedManifest, SyncFailure
from signora_agent.timing import Clock
from signora_agent.watchdog import blocking
from signora_common.ipc import Activated, ActivationFailed

log = logging.getLogger(__name__)

BASE_WAIT = 60.0  # seconds, plus the longest item of the outgoing manifest ...
MAX_ITEM_WAIT = 3600.0  # ... up to this much of it
MAX_REASON = 200
# Boot resume: answers about the renderer, not the deployment, are asked again after a pause.
# A renderer that answers nothing at all, three times over, is stuck on the deployment: from
# then on a timeout falls back like a refusal. `mpv_unavailable` is never about the deployment.
TRANSIENT = frozenset({"timeout", "mpv_unavailable"})
MAX_BOOT_TIMEOUTS = 3
RETRY_PAUSE = 5.0  # seconds
RETRY_WARN_EVERY = 12  # the first retry and every 12th after it are warnings


class Activator:
    def __init__(
        self,
        deployments: Deployments,
        link: RendererLink,
        cache: Cache,
        db: Database,
        clock: Clock,
        *,
        timer: Callable[[float], Awaitable[None]] | None = None,
    ) -> None:
        self._deployments, self._link, self._cache = deployments, link, cache
        self._db, self._clock = db, clock
        self._timer = timer or clock.sleep  # tests stand in for the wait

    def wait_seconds(self) -> float:
        """60 s plus the longest item of the manifest on screen (at most 1 h of it), when one is."""
        status, active = self._link.status, self._deployments.active
        if active is not None and status is not None and status.state == "playing":
            return BASE_WAIT + min(active.longest_item_seconds, MAX_ITEM_WAIT)
        return BASE_WAIT

    async def stage(self, cached: CachedManifest) -> None:
        try:
            await self._shielded("staging", self._deployments.stage, cached)
        except StagingError as error:
            # Evicted or damaged since the plan: forget it, so the retry fetches it again.
            try:
                await blocking("cache", self._cache.drop, str(error))
            except OSError as drop_error:
                log.warning("could not drop a damaged cache file: %s", drop_error.strerror)
            raise SyncFailure("checksum_mismatch", "a cached file is missing or damaged") from None
        except OSError as error:
            raise SyncFailure("storage_error", error.strerror or "I/O error") from None

    async def activate(self, cached: CachedManifest) -> None:
        """Returns when the renderer has the manifest on screen. Raises SyncFailure after putting
        the old links back and the old deployment on screen again."""
        deployments, link = self._deployments, self._link
        wait = self.wait_seconds()
        old = deployments.active
        deployments.hold(cached.manifest_hash)
        switching = asyncio.ensure_future(
            blocking("activation", deployments.switch, cached.manifest_hash)
        )
        try:
            switch = await asyncio.shield(switching)
        except asyncio.CancelledError:
            await asyncio.wait({switching})  # the links move or not, never half-way
            if not switching.cancelled() and switching.exception() is None:
                self._revert_now(switching.result(), old)
            deployments.end_staging()
            raise
        except OSError as error:
            deployments.end_staging()
            raise SyncFailure("storage_error", error.strerror or "I/O error") from None
        try:
            reason = await self._ask(cached.manifest_hash, wait)
        except BaseException:
            # Cancelled: nobody waits for the renderer any more. Quick syscalls, done without
            # another await.
            self._revert_now(switch, old)
            raise
        finally:
            link.stop_waiting()
            deployments.end_staging()
        if reason is not None:
            await self._rollback(switch, old)
            raise SyncFailure("activation_failed", reason)
        deployments.confirm(
            Deployed(
                cached.deployment_id,
                cached.manifest_hash,
                longest_item_seconds(cached.manifest),
            ),
            switch,
        )
        await self._after(cached)

    async def _ask(self, manifest_hash: str, wait: float) -> str | None:
        """None when the renderer answered `activated`, else why it did not."""
        answer = self._link.activate_and_wait(manifest_hash)
        timeout = asyncio.ensure_future(self._timer(wait))
        try:
            await asyncio.wait({answer, timeout}, return_when=asyncio.FIRST_COMPLETED)
        finally:
            timeout.cancel()
            await asyncio.gather(timeout, return_exceptions=True)
        if not answer.done():
            log.warning("the renderer did not answer in %.0f s", wait)
            return "timeout"
        result = answer.result()
        if isinstance(result, Activated):
            return None
        assert isinstance(result, ActivationFailed)
        log.warning("the renderer could not play %s…: %s", manifest_hash[7:19], result.reason)
        return result.reason[:MAX_REASON]

    async def _rollback(self, switch: Switch, old: Deployed | None) -> None:
        """Old links back, and the renderer told to play the old deployment again. Its answer is
        not awaited: it comes at once or at the next item boundary, and nobody needs it."""
        try:
            await self._shielded("activation", self._deployments.revert, switch)
        except OSError as error:
            # The next activation restores from memory (`Deployments.switch`), so this is retried.
            raise SyncFailure("storage_error", error.strerror or "I/O error") from None
        finally:
            self._want(old)

    def _revert_now(self, switch: Switch, old: Deployed | None) -> None:
        try:
            self._deployments.revert(switch)
        except OSError as error:
            log.error("could not put the old deployment back: %s", error.strerror)
        # The renderer may already have switched. It keeps playing until the next `activate`,
        # which the agent sends after the restart (`link.activate` for `active`).
        self._want(old)

    def _want(self, old: Deployed | None) -> None:
        if old is not None:
            self._link.activate(old.manifest_hash)
        else:
            # Nothing to go back to: a renderer that already started the new deployment (or
            # will, at the next item boundary) is told to stop.
            self._link.stop_playback()

    async def resume(self) -> list[tuple[str, str, str]]:
        """Boot: the renderer is asked to play `active` and must confirm it, like any activation
        (nothing is reported as active before). A deployment it cannot play falls back to
        `previous`, or to nothing; a renderer that is not ready (no answer, mpv restarting) is
        asked again and the links stay. Returns the deployments that failed, with their reasons, for
        the engine to report and back off."""
        deployments = self._deployments
        failed: list[tuple[str, str, str]] = []
        retries = timeouts = 0
        while (active := deployments.active) is not None:
            while not self._link.connected:  # no renderer, nothing to confirm yet
                await self._clock.sleep(1.0)
            reason = await self._ask_and_stop(active.manifest_hash)
            if reason is None:
                deployments.confirmed = True
                return failed
            if reason == "timeout":
                timeouts += 1
            if reason in TRANSIENT and timeouts <= MAX_BOOT_TIMEOUTS:
                # The renderer is not ready, which says nothing about the deployment: it plays
                # `active` by itself once it is, so the links stay and it is asked again.
                retries += 1
                level = logging.WARNING if retries % RETRY_WARN_EVERY == 1 else logging.INFO
                log.log(
                    level, "the renderer is not ready (%s, %d times); asking again", reason, retries
                )
                await self._clock.sleep(RETRY_PAUSE)
                continue
            failed.append((active.deployment_id, active.manifest_hash, reason))
            retries = timeouts = 0  # `previous` gets its own count
            try:
                await self._shielded("activation", deployments.fall_back)
            except OSError as error:
                log.error("could not fall back to previous: %s", error.strerror)
                return failed
            if deployments.active is None:
                self._link.stop_playback()
        return failed

    async def _ask_and_stop(self, manifest_hash: str) -> str | None:
        try:
            return await self._ask(manifest_hash, self.wait_seconds())
        finally:
            self._link.stop_waiting()

    async def _after(self, cached: CachedManifest) -> None:
        """Bookkeeping once the manifest is on screen. A failure here is not an activation
        failure: the deployment is active."""
        try:
            await blocking("sync state", self._record, cached)
            await blocking("gc", self._deployments.gc)
        except Exception as error:
            log.warning("bookkeeping after activation failed: %s", type(error).__name__)

    def _record(self, cached: CachedManifest) -> None:
        now = self._clock.now().isoformat()
        self._cache.touch(cached.assets.values())
        self._db.run(
            "INSERT OR REPLACE INTO kv (key, value, updated_at) VALUES ('last_sync_at', ?, ?)",
            (now, now),
        )

    @staticmethod
    async def _shielded(what: str, function: Callable[..., Any], *args: Any) -> Any:
        """`function(*args)` in a thread that a cancel cannot cut short: the caller waits for the
        disk operation to finish, so the state on disk is never half-way."""
        task = asyncio.ensure_future(blocking(what, function, *args))
        try:
            return await asyncio.shield(task)
        except asyncio.CancelledError:
            await asyncio.wait({task})
            raise
