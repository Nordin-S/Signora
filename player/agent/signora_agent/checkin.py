"""The check-in loop of `Running` (sync-protocol.md §4, M1 subset): health, status and inventory
up; device name, rotation and config down. The active and previous deployment are reported from
`Deployments`; the `release` block goes to the `Updater` (sync-protocol.md §12); `commands` go to
`Commands` (§10), and the results it holds ride in `commandResults` until a check-in returns 200.
"""

import json
import logging
import sqlite3
from collections.abc import Callable
from datetime import datetime
from importlib import metadata
from pathlib import Path
from typing import Any, NoReturn

from pydantic import ValidationError

from signora_agent import system
from signora_agent.api import CHECK_IN, ApiError, DeviceApi, Reply, Unreachable
from signora_agent.commands import Commands
from signora_agent.config import ServerState, intervals
from signora_agent.deployments import Deployments
from signora_agent.ipc import RendererLink
from signora_agent.pairing import Revoked, Tokens
from signora_agent.playback import ProofOfPlay
from signora_agent.sync import SyncEngine, parse_desired, parse_fallback
from signora_agent.timing import CHECK_IN_BACKOFF, Backoff, Clock
from signora_agent.updater import Updater
from signora_agent.watchdog import blocking
from signora_common.ipc import Network, ShowIdle

log = logging.getLogger(__name__)

# The first check-in after boot waits random(0, 10) s (sync-protocol.md §2).
FIRST_CHECK_IN_SPREAD = 10.0

_IDLE_SYNC = {
    "state": "idle",
    "deploymentId": None,
    "manifestHash": None,
    "errorCode": None,
    "errorMessage": None,
}
_NO_UPDATE = {"pendingVersion": None, "failedVersion": None, "failedAt": None}
_NO_DISPLAY = {"connected": False, "width": None, "height": None, "refreshHz": None}


class CheckIn:
    def __init__(
        self,
        api: DeviceApi,
        tokens: Tokens,
        clock: Clock,
        link: RendererLink,
        data_dir: Path,
        server_state: ServerState,
        *,
        player_version: str | None = None,
        sync: SyncEngine | None = None,
        deployments: Deployments | None = None,
        playback: ProofOfPlay | None = None,
        updater: Updater | None = None,
        commands: Commands | None = None,
        network: Callable[[], Network] | None = None,
        health: Callable[[Path, dict[str, Any]], dict[str, Any]] | None = None,
        inventory: Callable[[str | None, str | None], dict[str, Any]] | None = None,
        facts: Callable[[], dict[str, Any]] | None = None,
    ) -> None:
        self._api, self._tokens, self._clock, self._link = api, tokens, clock, link
        self._data_dir, self._state = data_dir, server_state
        self._sync, self._deployments, self._playback = sync, deployments, playback
        self._updater, self._commands = updater, commands
        self._version = player_version or metadata.version("signora-agent")
        # Resolved here, not as defaults, so tests can replace the probes in `system`.
        self._network = network or system.network
        self._health = health or system.health
        self._inventory = inventory or system.inventory
        self._facts = facts or _facts
        self._next_inventory = float("-inf")  # after boot
        self._dropped: int | None = None  # the last count read from the buffer

    async def run(self) -> NoReturn:
        """Checks in forever. Raises Revoked, or NeedsPairing from the token refresh."""
        await self._show_idle()  # the last known name, also while offline
        backoff = Backoff(self._clock, *CHECK_IN_BACKOFF)
        await self._clock.sleep(self._clock.rng.uniform(0, FIRST_CHECK_IN_SPREAD))
        while True:
            try:
                reply = await self.check_in()
            except ApiError as error:
                if error.revoked:
                    raise Revoked from None
                if error.retryable:
                    delay = backoff.next(error.retry_after)
                    log.warning("check-in failed (%s); retrying in %.0f s", error, delay)
                elif error.status == 401:
                    # A fresh token was refused too: back off rather than loop (§13).
                    delay = backoff.next()
                    log.warning("check-in refused (%s); retrying in %.0f s", error, delay)
                else:
                    delay = self._interval()
                    log.warning("check-in rejected (%s)", error)
            except Unreachable as error:
                delay = backoff.next()
                log.warning("check-in failed (%s); retrying in %.0f s", error, delay)
            else:
                backoff.reset()
                await self._apply(reply)
                if self._commands is not None:
                    await self._commands.reboot_if_due()
                delay = self._interval()
            await self._clock.sleep(delay)

    def _interval(self) -> float:
        return self._clock.jittered(intervals(self._state.config).check_in)

    async def check_in(self) -> Reply:
        """One check-in. A `401` refreshes the token once and retries (sync-protocol.md §3.3)."""
        inventory_due = self._clock.monotonic() >= self._next_inventory
        # The token first: a refresh can take a while, and the report should be fresh.
        token = await self._tokens.get()
        payload = await self._payload(inventory_due)
        try:
            reply = await self._api.post(CHECK_IN, payload, token=token)
        except ApiError as error:
            if error.status != 401:
                raise
            log.info("access token refused (%s); requesting a new one", error.code)
            self._tokens.invalidate(token)
            token = await self._tokens.get()
            payload["deviceTime"] = _utc(self._clock.now())
            reply = await self._api.post(CHECK_IN, payload, token=token)
        if self._commands is not None:
            # The server has them now (it applies a result once and ignores a repeat).
            try:
                await blocking(
                    "commands",
                    self._commands.sent,
                    [result["commandId"] for result in payload["commandResults"]],
                )
            except sqlite3.Error as error:  # sent again next time; the server ignores repeats
                log.warning(
                    "could not clear the delivered command results: %s", type(error).__name__
                )
        if inventory_due:
            self._next_inventory = self._clock.monotonic() + intervals(self._state.config).inventory
        return reply

    async def _payload(self, with_inventory: bool) -> dict[str, Any]:
        status = self._link.status
        hello = self._link.hello
        display = status.display.model_dump(mode="json") if status else _NO_DISPLAY
        facts = await blocking("facts", self._facts)
        health = await blocking("health", self._health, self._data_dir, display)
        current_item = last_error = None
        if self._playback is not None:
            try:
                self._dropped = await blocking("playback", self._playback.dropped)
            except sqlite3.Error as error:  # the last known count stands, as for a failed statvfs
                log.warning("could not read the dropped playback count: %s", type(error).__name__)
            health = {**health, "droppedPlaybackEvents": self._dropped}
            current_item = await self._playback.current_item(status)
            last_error = self._playback.last_error_block()
        results: list[dict[str, Any]] = []
        if self._commands is not None:
            try:
                results = await blocking("commands", self._commands.results)
            except sqlite3.Error as error:  # none this time; they stay for the next check-in
                log.warning("could not read the command results: %s", type(error).__name__)
        inventory = None
        if with_inventory:
            inventory = await blocking(
                "inventory",
                self._inventory,
                hello.renderer_version if hello else None,
                hello.mpv_version if hello else None,
            )
        return clamp(
            {
                "playerVersion": self._version,
                "bootId": facts["bootId"],
                "uptimeSeconds": facts["uptimeSeconds"],
                "clockSynced": facts["clockSynced"],
                "deviceTime": _utc(self._clock.now()),
                "status": _player_status(self._link),
                "active": self._deployed("active"),
                "previous": self._deployed("previous"),
                "currentItem": current_item,
                "sync": self._sync.check_in_block() if self._sync else _IDLE_SYNC,
                "lastPlaybackError": last_error,
                "health": health,
                "update": await self._update_block(),
                "inventory": inventory,
                "commandResults": results,
            }
        )

    async def _update_block(self) -> dict[str, Any]:
        if self._updater is None:
            return dict(_NO_UPDATE)
        return await self._updater.report()

    def _deployed(self, which: str) -> dict[str, str] | None:
        """`active` or `previous` as the renderer last confirmed it (api-spec.md §8.2)."""
        if self._deployments is None:
            return None
        active, previous = self._deployments.reported()
        deployed = active if which == "active" else previous
        return deployed.block() if deployed else None

    async def _apply(self, reply: Reply) -> None:
        body = reply.body
        config = body.get("config")
        device = body.get("device")
        if not isinstance(config, dict):
            config = self._state.config
        if not isinstance(device, dict):
            log.warning("the check-in response names no device; keeping the screen")
            device = self._state.device
        try:
            self._state.update(config, device)
        except OSError as error:
            log.warning("could not persist the server config: %s", error)
        if self._sync is not None and "desired" in body:
            # A missing or malformed `desired` keeps what the engine has; an explicit null
            # means no deployment is assigned.
            desired = parse_desired(body["desired"])
            if desired is not None or body["desired"] is None:
                self._sync.request(desired, parse_fallback(config.get("fallback")))
        if self._updater is not None:
            self._updater.on_check_in(body.get("release"))
        if self._commands is not None:
            try:
                await self._commands.accept(body.get("commands"))
            except sqlite3.Error as error:  # a lost delivery: the command expires on the server
                log.error("could not store the delivered commands: %s", type(error).__name__)
        await self._show_idle()

    async def _show_idle(self) -> None:
        await show_idle(self._link, self._state, self._network)


async def show_idle(
    link: RendererLink, state: ServerState, network: Callable[[], Network] | None = None
) -> None:
    """The idle screen with the claimed name (security.md PAIR-3), while nothing is active."""
    device = state.device
    if device is None:
        return
    current = await blocking("network", network or system.network)
    try:
        screen = ShowIdle(
            device_name=device.get("name"),  # type: ignore[arg-type]
            rotation=device.get("rotation"),  # type: ignore[arg-type]
            network=current,
        )
    except ValidationError:
        log.warning("the server sent a device name or rotation the screen cannot show")
        return
    link.show(screen)


# The check-in's limits (api-spec.md §8.2, security.md DEV-3): a check-in over any of them is
# rejected whole and the device looks offline, so the agent clamps everything it sends.
MAX_TEXT = 200
MAX_INVENTORY_BYTES = 16 * 1024
_LIST_LIMITS = {"network": 8, "ipv4": 8, "modes": 64}


def clamp(value: Any, key: str | None = None) -> Any:
    """Every string cut to MAX_TEXT characters without control or format characters, the
    inventory's lists cut to their limits, and an inventory over 16 KB trimmed (modes first,
    then network, then EDID) until it fits."""
    if isinstance(value, str):
        return system.plain_text(value, MAX_TEXT)
    if isinstance(value, list):
        limit = _LIST_LIMITS.get(key or "")
        return [clamp(item) for item in (value[:limit] if limit else value)]
    if isinstance(value, dict):
        result = {name: clamp(item, name) for name, item in value.items()}
        if key == "inventory":
            for name in ("modes", "network", "edid"):
                if len(json.dumps(result, separators=(",", ":"))) <= MAX_INVENTORY_BYTES:
                    break
                result[name] = [] if name != "edid" else None
        return result
    return value


def _utc(moment: datetime) -> str:
    return moment.isoformat().replace("+00:00", "Z")


def _player_status(link: RendererLink) -> str:
    """`status` for the check-in: what the renderer reports. `black` is a moment between screens
    (before the first idle screen, or a wipe), so it counts as idle; no renderer is an error."""
    status = link.status
    if status is None:
        return "error"
    return "idle" if status.state == "black" else status.state


def _facts() -> dict[str, Any]:
    return {
        "bootId": system.boot_id(),
        "uptimeSeconds": system.uptime_seconds(),
        "clockSynced": system.clock_synced(),
    }
