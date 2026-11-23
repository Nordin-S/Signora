"""Pairing and access tokens (sync-protocol.md §3.2, §3.3; player-spec.md §6.2).

The access token lives in this process's memory only: never on disk, never in a log line or an
exception message (security.md TOK-5). Neither does the pairing code: the screen shows it, the
log does not.
"""

import asyncio
import logging
from collections.abc import Callable
from dataclasses import dataclass, field
from datetime import datetime, timedelta
from pathlib import Path
from typing import Any
from uuid import UUID

from pydantic import TypeAdapter, ValidationError

from signora_agent import system
from signora_agent.api import CHALLENGE, PAIRING, TOKEN, ApiError, DeviceApi, Unreachable
from signora_agent.api import invalid_response as _invalid
from signora_agent.identity import Identity, b64url, record_device
from signora_agent.ipc import RendererLink
from signora_agent.timing import TOKEN_BACKOFF, Backoff, Clock
from signora_agent.watchdog import blocking
from signora_common.ipc import Network, ShowPairing, ShowPairingUnavailable

log = logging.getLogger(__name__)

# A token is refreshed once 80 % of its lifetime has passed (sync-protocol.md §3.3).
REFRESH_SHARE = 0.8
CODE_LIFETIME = timedelta(minutes=15)
DEFAULT_POLL_INTERVAL = 5.0
# While waiting, the agent wakes at least this often to keep the screen's network line current.
SCREEN_REFRESH = 5.0

_datetime: TypeAdapter[datetime] = TypeAdapter(datetime)


class Revoked(Exception):
    """403 device_revoked: wipe and pair again with a new key (sync-protocol.md §3.4)."""


class NeedsPairing(Exception):
    """The server knows no usable pairing or credential for this key."""


@dataclass(frozen=True)
class Token:
    value: str = field(repr=False)
    refresh_at: float  # monotonic
    device_id: UUID
    organization_id: UUID


async def exchange(api: DeviceApi, identity: Identity, clock: Clock) -> Token:
    """One challenge → signature → token round. Raises ApiError or Unreachable."""
    challenge = (await api.post(CHALLENGE)).body
    try:
        challenge_id = UUID(str(challenge["challengeId"]))
        nonce = challenge["nonce"]
        if not isinstance(nonce, str) or not nonce:
            raise ValueError
    except (KeyError, ValueError):
        raise _invalid("challenge") from None
    reply = await api.post(
        TOKEN,
        {
            "challengeId": str(challenge_id),
            "keyFingerprint": identity.fingerprint,
            "signature": identity.token_signature(challenge_id, nonce),
        },
    )
    body = reply.body
    try:
        value, lifetime = body["accessToken"], body["expiresInSeconds"]
        if not isinstance(value, str) or not value or not isinstance(lifetime, int):
            raise ValueError
        if lifetime <= 0:
            raise ValueError
        device_id, organization_id = UUID(body["deviceId"]), UUID(body["organizationId"])
    except (KeyError, ValueError, TypeError, AttributeError):
        raise _invalid("token") from None
    return Token(value, clock.monotonic() + REFRESH_SHARE * lifetime, device_id, organization_id)


async def authenticate(api: DeviceApi, identity: Identity, clock: Clock) -> Token | None:
    """`Authenticating` (player-spec.md §6.2): a token, or None when the key has to pair
    (`409 pairing_pending`, `410 pairing_expired`, `401 unknown_key`). Raises Revoked. Every other
    failure is retried with the token backoff, for as long as it takes: offline, the device keeps
    playing what it has."""
    backoff = Backoff(clock, *TOKEN_BACKOFF)
    while True:
        try:
            return await exchange(api, identity, clock)
        except ApiError as error:
            if error.revoked:
                raise Revoked from None
            if error.code in ("pairing_pending", "pairing_expired", "unknown_key"):
                return None
            delay = backoff.next(error.retry_after)
            log.warning("token request failed (%s); retrying in %.0f s", error, delay)
        except Unreachable as error:
            delay = backoff.next()
            log.warning("token request failed (%s); retrying in %.0f s", error, delay)
        await clock.sleep(delay)


class Tokens:
    """The current access token for `Running`: refreshed at 80 % of its lifetime, or at once after
    a `401`."""

    def __init__(self, api: DeviceApi, identity: Identity, clock: Clock, token: Token) -> None:
        self._api, self._identity, self._clock = api, identity, clock
        self._token: Token | None = token
        # The check-in loop and the sync engine share this: one refresh at a time.
        self._lock = asyncio.Lock()

    async def get(self) -> str:
        """Raises Revoked, or NeedsPairing when the server no longer knows the key."""
        async with self._lock:
            if self._token is None or self._clock.monotonic() >= self._token.refresh_at:
                token = await authenticate(self._api, self._identity, self._clock)
                if token is None:
                    raise NeedsPairing
                self._token = token
            return self._token.value

    def invalidate(self, refused: str | None = None) -> None:
        """Forgets the token. Given the token a request was refused with, only when it is still
        the current one: another task may have replaced it already."""
        if refused is None or (self._token is not None and self._token.value == refused):
            self._token = None


@dataclass(frozen=True)
class _Code:
    display_code: str
    claim_url: str
    expires: float  # monotonic: the wall clock may step when NTP syncs (no RTC on a Pi 4)
    poll_interval: float


# A screen's wall-clock time is rebuilt from the monotonic deadline on every refresh, but only
# sent again when it moved by more than this (a clock step), so the screen is not re-rendered for
# drift.
CLOCK_STEP = 2.0


class Pairing:
    """`Pairing` (sync-protocol.md §3.2): show a code, poll `/token` until the code is claimed.

    `410 pairing_expired` and `401 unknown_key` fetch a new code with the same key, the old one
    staying on screen until then. A refused or failed `/pairing` keeps the last code on screen
    until it expires, then shows "Pairing temporarily unavailable" with the retry time.
    """

    def __init__(
        self,
        api: DeviceApi,
        identity: Identity,
        identity_dir: Path,
        clock: Clock,
        link: RendererLink,
        dashboard_hint: str,
        device_info: Callable[[], dict[str, Any]],
        network: Callable[[], Network] | None = None,
    ) -> None:
        self._api, self._identity, self._identity_dir = api, identity, identity_dir
        self._clock, self._link, self._hint = clock, link, dashboard_hint
        self._device_info = device_info
        self._network = network or system.network
        self._code: _Code | None = None
        self._retry: float | None = None  # monotonic: when the next /pairing is due, if one failed

    async def run(self) -> Token:
        """Returns the first token. Raises Revoked."""
        code_backoff = Backoff(self._clock, *TOKEN_BACKOFF)
        poll_backoff = Backoff(self._clock, *TOKEN_BACKOFF)
        need_code = True
        while True:
            if need_code:
                try:
                    token = await self._new_code()
                except ApiError as error:
                    delay = code_backoff.next(error.retry_after)
                    log.warning("no pairing code (%s); retrying in %.0f s", error, delay)
                except Unreachable as error:
                    delay = code_backoff.next()
                    log.warning("no pairing code (%s); retrying in %.0f s", error, delay)
                else:
                    if token is not None:
                        return token
                    code_backoff.reset()
                    poll_backoff.reset()
                    need_code = False
                    assert self._code is not None
                    delay = self._clock.jittered(self._code.poll_interval)
                if need_code:
                    self._retry = self._clock.monotonic() + delay
                await self._wait(delay)
                continue

            try:
                token = await exchange(self._api, self._identity, self._clock)
            except ApiError as error:
                if error.revoked:
                    raise Revoked from None
                if error.code == "pairing_pending":
                    poll_backoff.reset()
                    poll = self._code.poll_interval if self._code else DEFAULT_POLL_INTERVAL
                    delay = self._clock.jittered(poll)
                elif error.code in ("pairing_expired", "unknown_key"):
                    log.info("the pairing code expired; getting a new one")
                    need_code = True
                    continue
                else:
                    delay = poll_backoff.next(error.retry_after)
                    log.warning("pairing poll failed (%s); retrying in %.0f s", error, delay)
            except Unreachable as error:
                delay = poll_backoff.next()
                log.warning("pairing poll failed (%s); retrying in %.0f s", error, delay)
            else:
                await self._claimed(token)
                return token
            await self._wait(delay)

    async def _new_code(self) -> Token | None:
        """`POST /pairing`. A key that is already bound (`409 device_has_credential`, e.g. after
        losing device.json) goes straight to `/token`: returns its token."""
        info = await blocking("device info", self._device_info)
        try:
            reply = await self._api.post(
                PAIRING, {"publicKey": b64url(self._identity.public_key), "deviceInfo": info}
            )
        except ApiError as error:
            if error.code != "device_has_credential":
                raise
            log.info("this key is already bound to a device; requesting a token")
            token = await authenticate(self._api, self._identity, self._clock)
            if token is None:
                raise
            await self._claimed(token)
            return token
        body = reply.body
        previous = self._code
        try:
            server_expiry = _datetime.validate_python(body["expiresAt"])
            poll = body.get("pollIntervalSeconds", DEFAULT_POLL_INTERVAL)
            if isinstance(poll, bool) or not isinstance(poll, int | float):
                raise ValueError
            # The device clock may be wrong before NTP syncs: carry over the remaining lifetime
            # measured on the server's clock (its Date header), clamped to a code's lifetime.
            remaining = server_expiry - reply.date if reply.date else CODE_LIFETIME
            remaining = min(max(remaining, timedelta(0)), CODE_LIFETIME)
            code = _Code(
                display_code=body["displayCode"],
                claim_url=body["claimUrl"],
                expires=self._clock.monotonic() + remaining.total_seconds(),
                poll_interval=min(max(float(poll), 1.0), 60.0),
            )
            self._code = code
            await self._refresh_screen()  # validates the code and the claim URL
        except (KeyError, ValueError, TypeError, ValidationError):
            self._code = previous
            raise _invalid("pairing") from None
        self._retry = None
        log.info("showing a new pairing code; it expires in %d s", remaining.total_seconds())
        return None

    async def _claimed(self, token: Token) -> None:
        await blocking(
            "device.json",
            record_device,
            self._identity_dir,
            token.device_id,
            token.organization_id,
            self._identity,
            self._clock.now(),
        )

    async def _wait(self, seconds: float) -> None:
        """Sleeps, waking every few seconds to keep the screen current: the network line, the
        times after a clock step, and the switch to "unavailable" when the last code expires
        before the retry."""
        end = self._clock.monotonic() + seconds
        while True:
            await self._refresh_screen()
            left = end - self._clock.monotonic()
            if left <= 0:
                return
            await self._clock.sleep(min(left, SCREEN_REFRESH))

    def _wall(self, deadline: float, shown: datetime | None) -> datetime:
        """The monotonic `deadline` on the device's wall clock as it reads now; `shown` when that
        is within CLOCK_STEP of it, so drift does not change the message."""
        wall = self._clock.now() + timedelta(seconds=max(0.0, deadline - self._clock.monotonic()))
        if shown is not None and abs((wall - shown).total_seconds()) <= CLOCK_STEP:
            return shown
        return wall

    async def _refresh_screen(self) -> None:
        network = await blocking("network", self._network)
        screen = self._link.screen
        code = self._code
        if code is not None and (self._retry is None or self._clock.monotonic() < code.expires):
            shown = None
            if isinstance(screen, ShowPairing) and screen.display_code == code.display_code:
                shown = screen.expires_at
            self._link.show(
                ShowPairing(
                    display_code=code.display_code,
                    claim_url=code.claim_url,
                    expires_at=self._wall(code.expires, shown),
                    network=network,
                    dashboard_hint=self._hint,
                )
            )
        elif self._retry is not None:
            shown = screen.retry_at if isinstance(screen, ShowPairingUnavailable) else None
            self._link.show(
                ShowPairingUnavailable(retry_at=self._wall(self._retry, shown), network=network)
            )
