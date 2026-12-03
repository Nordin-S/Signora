"""Player self-update (sync-protocol.md §12 steps 1-6, player-spec.md §9; security.md REL-1, REL-2,
REL-6).

The check-in names the server's current release. When it is not the running one, the `Updater`
downloads it (resumable, size and SHA-256 checked), verifies its offline signature, unpacks it
beside the others and switches `releases/current`; the guard (`signora-update-guard`, steps 7-8)
then watches the trial. A new agent that finds its own version `pending` confirms it once it
has checked in and the renderer shows a screen.

Two kinds of failure are told apart. A release that is wrong (signature, size or hash, archive)
is written to `state.json` `failed` and not tried again for 24 h. Anything that may pass
(network, server, disk) only delays the next attempt in memory. Every step before the links
change leaves `current` untouched, and the links change in an order that is safe to be killed in
(sync-protocol.md §12).
"""

import asyncio
import contextlib
import errno
import hashlib
import logging
import os
import shutil
from collections.abc import Awaitable, Callable
from dataclasses import dataclass
from pathlib import Path
from typing import Any
from urllib.parse import urlsplit

import httpx
from pydantic import BaseModel, ConfigDict, Field, ValidationError, field_validator
from pydantic.alias_generators import to_camel

from signora_agent import releases, system
from signora_agent.api import ApiError, DeviceApi, Unreachable
from signora_agent.download import (
    DOWNLOAD_BACKOFF,
    MAX_ATTEMPTS,
    _Mismatch,
    _range_start,
    _rehash,
    _Retry,
    _UrlRefused,
    stream_to_part,
)
from signora_agent.ipc import RendererLink
from signora_agent.pairing import NeedsPairing, Revoked, Tokens
from signora_agent.releases import ReleaseFailed, ReleaseState
from signora_agent.timing import Backoff, Clock
from signora_agent.watchdog import blocking
from signora_common.fs import atomic_write, fsync_dir

log = logging.getLogger(__name__)

RELEASE = "/device/v1/release"
CONFIRM_WITHIN = 180.0  # seconds from the agent's start (sync-protocol.md §12 step 6)
HEALTHY_SCREENS = frozenset({"playing", "idle", "pairing"})
MAX_BUNDLE_BYTES = 512 << 20  # four times today's bundle
RETRY_BACKOFF = (30.0, 300.0)  # between attempts that failed for reasons that may pass
LOCAL_ERROR_RETRY = 3600.0  # a full or broken disk is not fixed in minutes
SYSTEMCTL_TIMEOUT = 30.0
GUARD = "signora-update-guard.service"
SERVICES = ("signora-renderer.service", "signora-agent.service")  # the agent restarts itself last


class _Transient(Exception):
    """An attempt that failed for a reason that may pass; the next one comes later."""


class _Changed(Exception):
    """The server's current release changed during the download: the next check-in starts over
    with the new one."""


class ReleaseInfo(BaseModel):
    """`GET /device/v1/release` (api-spec.md §8.7). The `signature` and `signingKeyId` are not
    trusted until `verify_signature` has checked them over the downloaded bytes' hash."""

    model_config = ConfigDict(alias_generator=to_camel, validate_by_name=True, extra="ignore")

    version: str
    sha256: str
    size_bytes: int = Field(gt=0, le=MAX_BUNDLE_BYTES)
    signature: str = Field(max_length=512)
    signing_key_id: str = Field(max_length=200)
    url: str = Field(max_length=4096)

    @field_validator("version")
    @classmethod
    def _version(cls, value: str) -> str:
        if not releases.VERSION.match(value):
            raise ValueError("version")
        return value

    @field_validator("sha256")
    @classmethod
    def _sha256(cls, value: str) -> str:
        if not releases.SHA256.match(value):
            raise ValueError("sha256")
        return value


@dataclass
class UpdateReport:
    pending_version: str | None = None
    failed_version: str | None = None
    failed_at: str | None = None

    def block(self) -> dict[str, str | None]:
        return {
            "pendingVersion": self.pending_version,
            "failedVersion": self.failed_version,
            "failedAt": self.failed_at,
        }


async def systemctl(*args: str) -> bool:
    """`systemctl <args>` (fixed arguments, allowed to the agent by polkit, player-spec.md §3)."""
    try:
        process = await asyncio.create_subprocess_exec(
            "systemctl",
            *args,
            stdin=asyncio.subprocess.DEVNULL,
            stdout=asyncio.subprocess.DEVNULL,
            stderr=asyncio.subprocess.DEVNULL,
        )
    except OSError as error:
        log.error("cannot run systemctl: %s", error)
        return False
    try:
        return await asyncio.wait_for(process.wait(), SYSTEMCTL_TIMEOUT) == 0
    except TimeoutError:
        process.kill()
        await process.wait()
        return False


async def start_guard_unit() -> None:
    if not await systemctl("start", "--no-block", GUARD):
        log.error("could not start %s; the guard still runs at the next boot", GUARD)


async def start_trial() -> None:
    """Starts the guard, then restarts renderer and agent, none of them waited for (the agent's
    own restart ends this process)."""
    await start_guard_unit()
    for unit in SERVICES:
        if not await systemctl("restart", "--no-block", unit):
            log.error("could not restart %s", unit)


class Updater:
    def __init__(
        self,
        api: DeviceApi,
        tokens: Tokens,
        clock: Clock,
        link: RendererLink,
        data_dir: Path,
        client: httpx.AsyncClient,
        *,
        version: str,
        started: float,
        keys_dir: Path = releases.DEFAULT_KEYS_DIR,
        allow_http: bool = False,
        restart: Callable[[], Awaitable[None]] | None = None,
        start_guard: Callable[[], Awaitable[None]] | None = None,
        clock_synced: Callable[[], bool] | None = None,
    ) -> None:
        self._api, self._tokens, self._clock, self._link = api, tokens, clock, link
        self._client = client
        self._version, self._started = version, started
        self._keys_dir, self._allow_http = keys_dir, allow_http
        self._restart = restart or start_trial
        self._start_guard = start_guard or start_guard_unit
        self._clock_synced = clock_synced or system.clock_synced
        self._releases = data_dir / "releases"
        self._state_file = self._releases / "state.json"
        self._wanted: str | None = None
        self._wake = asyncio.Event()
        self._backoff = Backoff(clock, *RETRY_BACKOFF)
        self._retry_at = float("-inf")  # monotonic
        self._checked_in = False

    # Called by the check-in loop

    def on_check_in(self, release: object) -> None:
        """A check-in succeeded; `release` is the response's `release` block."""
        self._checked_in = True
        version = release.get("version") if isinstance(release, dict) else None
        if isinstance(version, str) and releases.VERSION.match(version):
            self._wanted = version
            self._wake.set()
        elif version is not None:
            log.warning("ignoring a release version the agent cannot use")

    async def report(self) -> dict[str, str | None]:
        """The check-in's `update` block, from `state.json` (the guard writes it too)."""
        state = await blocking("state.json", releases.read_state, self._state_file)
        state.failed.pop(self._version, None)  # it runs, so an old failure is history
        failure = state.latest_failure()
        return UpdateReport(
            state.pending, failure[0] if failure else None, failure[1] if failure else None
        ).block()

    # The loop

    async def run(self) -> None:
        if not (self._releases / "current").is_symlink():
            log.info("no releases/current link: this agent does not update itself")
            return
        await self._start_orphaned_guard()
        confirm = asyncio.create_task(self._confirm())
        try:
            while True:
                await self._wake.wait()
                self._wake.clear()
                await self.process()
        finally:
            confirm.cancel()
            with contextlib.suppress(asyncio.CancelledError, Exception):
                await confirm

    async def _start_orphaned_guard(self) -> None:
        """A trial is `pending` at start: of another release (this old agent runs: the install
        was cut short) or of this one (killed between the link switch and the guard's start).
        Start the guard, which settles it (sync-protocol.md §12 steps 5-6). Starting a guard that
        already runs does nothing."""
        state = await blocking("state.json", releases.read_state, self._state_file)
        if state.pending is not None:
            log.info("release %s is pending; starting the guard", state.pending)
            await self._start_guard()

    async def process(self) -> None:
        """One look at what the server wants: installs it when it should. Failures that may pass
        postpone the next attempt; none escapes except cancellation."""
        try:
            await self._update()
        except (_Transient, _Changed) as error:
            delay = self._backoff.next()
            self._retry_at = self._clock.monotonic() + delay
            log.warning("update postponed: %s (next try in %.0f s)", error, delay)
        except (Revoked, NeedsPairing):
            log.info("update paused: the device is not authorized")
        except OSError as error:
            self._retry_at = self._clock.monotonic() + LOCAL_ERROR_RETRY
            log.error("update failed on this disk: %s", os.strerror(error.errno or 0))
        except Exception:  # a bug must not end the loop (or take the agent down)
            self._retry_at = self._clock.monotonic() + LOCAL_ERROR_RETRY
            log.exception("update failed unexpectedly")

    async def _update(self) -> None:
        wanted = self._wanted
        if wanted is None or wanted == self._version:
            return
        if self._clock.monotonic() < self._retry_at:
            return
        state = await blocking("state.json", releases.read_state, self._state_file)
        if state.pending is not None:
            return  # a trial is running (or its guard has not cleaned up): one at a time
        if state.unsynced and await blocking("clock", self._clock_synced):
            # The guard stamped these before the clock was set: this is their real time.
            state.restamp_unsynced(self._clock.now())
            await blocking("state.json", releases.write_state, self._state_file, state)
        if state.failed_recently(wanted, self._clock.now()):
            return
        info = await self._release_info()
        if info is None or info.version == self._version:
            return
        if info.version != wanted and state.failed_recently(info.version, self._clock.now()):
            return
        try:
            tree = await self._prepare(info, state)
        except ReleaseFailed as failure:
            log.error("release %s refused: %s", info.version, failure)
            await blocking("failed", self._record_failure, info.version, failure.reason)
            return
        await blocking("switch", self._switch, info.version, tree)
        self._backoff.reset()
        log.info("release %s installed; restarting into it", info.version)
        await self._restart()
        # The guard and the new processes take it from here. Should this one live on (a failed
        # restart), the next attempt sees `pending` and waits.

    # Steps

    async def _release_info(self) -> ReleaseInfo | None:
        async def get(token: str) -> Any:
            return await self._api.get(RELEASE, token=token, max_bytes=16 * 1024)

        try:
            token = await self._tokens.get()
            try:
                blob = await get(token)
            except ApiError as error:
                if error.status != 401:
                    raise
                self._tokens.invalidate(token)
                blob = await get(await self._tokens.get())
        except (ApiError, Unreachable) as error:
            raise _Transient(f"release lookup failed ({error})") from None
        if blob.status == 204:
            return None
        try:
            return ReleaseInfo.model_validate_json(blob.body)
        except ValidationError:
            raise _Transient("the server's release description is invalid") from None

    async def _prepare(self, info: ReleaseInfo, state: ReleaseState) -> str:
        """Makes `releases/<version>/` exist and be complete; returns its name. Raises
        ReleaseFailed for a release that is wrong."""
        version = info.version
        previous = {state.previous, releases.link_target(self._releases / "previous")}
        if version in previous and (self._releases / version).is_dir():
            return version  # a rollback to the release before this one: already installed
        await blocking("clean up", self._clean_before, version, state)
        part = self._releases / "tmp" / f"{version}.tar.zst.part"
        try:
            await self._download(info, part)
            await blocking("signature", self._verify, info)
            await self._unpack(info, part)
        finally:
            tmp = self._releases / f"{version}.tmp"
            if tmp.exists():  # left by a failed or cancelled unpacking
                await blocking("clean up", shutil.rmtree, tmp, True)
        await blocking("clean up", part.unlink, True)
        return version

    def _clean_before(self, version: str, state: ReleaseState) -> None:
        (self._releases / "tmp").mkdir(mode=0o750, exist_ok=True)
        tmp = self._releases / f"{version}.tmp"
        shutil.rmtree(tmp, ignore_errors=True)
        # A part of another version will never be resumed. (`prune` also removes confirmations
        # and old releases, but only after one succeeded.)
        for part in (self._releases / "tmp").iterdir():
            if part.name != f"{version}.tar.zst.part":
                part.unlink(missing_ok=True)
        # A release directory that no link names is a leftover (a version rolled back by the
        # guard, or published before a kill): unpacked again, never renamed over. Only the links
        # decide, not `state.json`, which may still name a release the guard rolled back.
        leftover = self._releases / version
        if leftover.exists():
            if version in {
                releases.link_target(self._releases / link) for link in ("current", "previous")
            }:
                raise _Transient(f"release directory {version} is in use")
            shutil.rmtree(leftover, ignore_errors=True)

    async def _download(self, info: ReleaseInfo, part: Path) -> None:
        backoff = Backoff(self._clock, *DOWNLOAD_BACKOFF)
        failures = mismatches = 0
        current = info
        while True:
            refresh = False
            try:
                await self._attempt(current, part)
                return
            except _Mismatch:
                mismatches += 1
                await blocking("part", part.unlink, True)
                if mismatches >= 2:
                    raise ReleaseFailed(
                        "checksum_mismatch", "the download failed verification twice"
                    ) from None
                log.warning("release %s failed verification; downloading it again", info.version)
                continue
            except _UrlRefused:
                refresh = True
            except (_Retry, Unreachable, ApiError) as error:
                log.warning("download of release %s failed: %s", info.version, error)
            except (httpx.HTTPError, httpx.InvalidURL) as error:  # never str(): it can carry a URL
                log.warning("download of release %s failed: %s", info.version, type(error).__name__)
            failures += 1
            if failures >= MAX_ATTEMPTS:
                raise _Transient(f"release {info.version} failed {MAX_ATTEMPTS} downloads")
            if refresh:
                # A new URL, and a look at whether the server still means this release.
                fresh = await self._release_info()
                if fresh is None or (fresh.version, fresh.sha256, fresh.size_bytes) != (
                    info.version,
                    info.sha256,
                    info.size_bytes,
                ):
                    raise _Changed
                current = fresh
            else:
                await self._clock.sleep(backoff.next())

    async def _attempt(self, info: ReleaseInfo, part: Path) -> None:
        self._check_url(info.url)
        have, digest = await _rehash(part, info.size_bytes)
        if have < info.size_bytes:
            headers = {"Range": f"bytes={have}-"} if have else {}
            async with self._client.stream("GET", info.url, headers=headers) as response:
                status = response.status_code
                if status in (400, 403):
                    raise _UrlRefused
                if status == 206:
                    start = _range_start(response.headers.get("Content-Range"))
                    if not have or start != have:
                        await blocking("part", part.unlink, True)
                        raise _Retry("storage answered with a range we did not ask for")
                elif status == 200:
                    have, digest = 0, hashlib.sha256()  # the range was ignored: from the top
                elif status == 416:
                    if have:
                        # Our part is shorter than the advertised size, so the object is shorter
                        # than advertised: a bad release, not a download to repeat forever.
                        raise _Mismatch
                    raise _Retry("range not satisfiable")
                else:
                    raise _Retry(f"HTTP {status}")
                have = await stream_to_part(
                    response, part, have, digest, info.size_bytes, lambda _: None
                )
        if have != info.size_bytes:
            raise _Retry("the stream ended early")
        if digest.hexdigest() != info.sha256:
            raise _Mismatch

    def _check_url(self, url: str) -> None:
        parts = urlsplit(url)
        secure = parts.scheme == "https" or (parts.scheme == "http" and self._allow_http)
        if not secure or not parts.hostname or parts.username or parts.password:
            raise _Transient("the server sent an unusable storage URL")

    def _verify(self, info: ReleaseInfo) -> None:
        # Only after the bytes matched `sha256` (`_download`), so the signature binds them.
        releases.verify_signature(
            self._keys_dir, info.signing_key_id, info.version, info.sha256, info.signature
        )

    async def _unpack(self, info: ReleaseInfo, part: Path) -> None:
        version = info.version
        tmp = self._releases / f"{version}.tmp"
        extraction = await blocking("unpack", releases.Extraction, part, tmp)
        try:
            while not extraction.done:
                await blocking("unpack", extraction.step)
        finally:
            extraction.close()
        await blocking("unpack", releases.check_release_tree, tmp, version)
        await blocking("unpack", self._publish, tmp, self._releases / version)

    @staticmethod
    def _publish(tmp: Path, final: Path) -> None:
        os.rename(tmp, final)
        fsync_dir(final.parent)

    def _switch(self, version: str, tree: str) -> None:
        """Steps 5 of sync-protocol.md §12, in the order that survives a kill between any two:
        `state.json` first (the guard rolls back to *its* `previous`), then `previous`, then
        `current`."""
        current_link = self._releases / "current"
        running = releases.link_target(current_link)
        if running is None:
            raise OSError(errno.ENOENT, "releases/current is not a link")
        state = releases.read_state(self._state_file)
        state.current, state.previous = tree, running
        state.pending, state.pending_since = tree, releases.utc(self._clock.now())
        (self._releases / f"confirmed-{tree}").unlink(missing_ok=True)  # never from an old trial
        releases.write_state(self._state_file, state)
        releases.switch_link(self._releases / "previous", running)
        releases.switch_link(current_link, tree)

    def _record_failure(self, version: str, reason: str) -> None:
        state = releases.read_state(self._state_file)
        if state.current is None:
            state.current = releases.link_target(self._releases / "current")
            state.previous = releases.link_target(self._releases / "previous")
        state.record_failure(version, reason, self._clock.now())
        releases.write_state(self._state_file, state)
        shutil.rmtree(self._releases / f"{version}.tmp", ignore_errors=True)
        (self._releases / "tmp" / f"{version}.tar.zst.part").unlink(missing_ok=True)

    # Confirmation (step 6)

    async def _confirm(self) -> None:
        """A new agent proves itself: it has checked in and the renderer shows pairing, idle or
        playback, all within 180 s of the start. Then `confirmed-<version>` tells the guard."""
        state = await blocking("state.json", releases.read_state, self._state_file)
        if state.pending != self._version:
            return
        while self._clock.monotonic() - self._started < CONFIRM_WITHIN:
            status = self._link.status
            if self._checked_in and status is not None and status.state in HEALTHY_SCREENS:
                await blocking("confirm", self._write_confirmation)
                return
            await self._clock.sleep(1.0)
        log.error(
            "release %s is not healthy after %.0f s; the guard will roll back",
            self._version,
            CONFIRM_WITHIN,
        )

    def _write_confirmation(self) -> None:
        state = releases.read_state(self._state_file)
        if state.pending != self._version:  # the guard gave up on it already
            return
        atomic_write(self._releases / f"confirmed-{self._version}", b"", mode=0o644)
        log.info("release %s confirmed", self._version)
        # Only the two releases the links name stay (sync-protocol.md §12 step 6).
        keep = {state.current, state.previous, self._version}
        keep |= {releases.link_target(self._releases / link) for link in ("current", "previous")}
        releases.prune(self._releases, {name for name in keep if name})
