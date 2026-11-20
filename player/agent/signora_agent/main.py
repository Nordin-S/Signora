"""The agent's supervisor (player-spec.md §6.1, §6.2).

Boot → (new key) Pairing, or (key present) Authenticating → Running; `403 device_revoked` from
any of them wipes the device and starts over with a new key. Network failures never change the
state. The IPC server runs beside the state machine for the agent's whole life.
"""

import argparse
import asyncio
import logging
import signal
import sys
from importlib import metadata
from pathlib import Path
from typing import NoReturn

from signora_agent import system
from signora_agent.api import DeviceApi
from signora_agent.checkin import CheckIn, show_idle
from signora_agent.config import (
    DEFAULT_CONFIG_FILE,
    ConfigError,
    ServerState,
    Settings,
    load_settings,
)
from signora_agent.identity import load_or_create, record_device, wipe
from signora_agent.ipc import RendererLink
from signora_agent.pairing import NeedsPairing, Pairing, Revoked, Tokens, authenticate
from signora_agent.timing import Clock
from signora_common.ipc import ShowBlack
from signora_common.systemd import sd_notify

log = logging.getLogger("signora_agent")

WATCHDOG_INTERVAL = 20.0  # WatchdogSec=60 (player-spec.md §5)


class Agent:
    def __init__(
        self,
        settings: Settings,
        data_dir: Path,
        api: DeviceApi,
        link: RendererLink,
        clock: Clock,
        *,
        player_version: str,
    ) -> None:
        self._settings, self._data_dir = settings, data_dir
        self._api, self._link, self._clock = api, link, clock
        self._version = player_version
        self.identity_dir = data_dir / "identity"

    async def run(self) -> NoReturn:
        while True:
            try:
                await self._session()
            except Revoked:
                log.warning("this device was revoked; wiping it and pairing again")
                self._link.show(ShowBlack())
                await asyncio.to_thread(wipe, self._data_dir)
            except NeedsPairing:
                log.warning("the server no longer knows this key; pairing again")

    async def _session(self) -> NoReturn:
        identity, created = await asyncio.to_thread(load_or_create, self.identity_dir)
        state = ServerState(self._data_dir / "state" / "agent-config.json")
        await asyncio.to_thread(state.load)
        # A paired device shows its name at once, also when it starts offline.
        await show_idle(self._link, state)
        token = None if created else await authenticate(self._api, identity, self._clock)
        if token is None:
            pairing = Pairing(
                self._api,
                identity,
                self.identity_dir,
                self._clock,
                self._link,
                self._settings.dashboard_hint,
                lambda: system.device_info(self._version),
            )
            token = await pairing.run()
        else:
            # device.json may be missing (lost, or written by nobody yet).
            await asyncio.to_thread(
                record_device,
                self.identity_dir,
                token.device_id,
                token.organization_id,
                identity,
                self._clock.now(),
            )
        log.info("authenticated as device %s", token.device_id)
        check_in = CheckIn(
            self._api,
            Tokens(self._api, identity, self._clock, token),
            self._clock,
            self._link,
            self._data_dir,
            state,
            player_version=self._version,
        )
        await check_in.run()


async def _watchdog() -> NoReturn:
    """WATCHDOG=1 while the event loop runs; every wait in the agent is bounded by a timeout,
    so a responsive loop means a working agent."""
    while True:
        sd_notify("WATCHDOG=1")
        await asyncio.sleep(WATCHDOG_INTERVAL)


async def _run(settings: Settings, data_dir: Path, run_dir: Path) -> None:
    version = metadata.version("signora-agent")
    data_dir.mkdir(mode=0o750, parents=True, exist_ok=True)
    link = RendererLink(run_dir / "agent.sock")
    api = DeviceApi(
        settings.api_base_url,
        f"Signora-Player/{version} ({await asyncio.to_thread(system.model)})",
    )
    agent = Agent(settings, data_dir, api, link, Clock(), player_version=version)
    task = asyncio.current_task()
    assert task is not None
    for signum in (signal.SIGTERM, signal.SIGINT):
        asyncio.get_running_loop().add_signal_handler(signum, task.cancel)
    await link.start()
    sd_notify("READY=1")
    watchdog = asyncio.create_task(_watchdog())
    try:
        await agent.run()
    finally:
        watchdog.cancel()
        await link.close()
        await api.aclose()


def main(argv: list[str] | None = None) -> None:
    parser = argparse.ArgumentParser(prog="signora-agent", description=__doc__)
    parser.add_argument("--config", type=Path, default=DEFAULT_CONFIG_FILE)
    parser.add_argument("--data-dir", type=Path, default=Path("/var/lib/signora"))
    parser.add_argument("--run-dir", type=Path, default=Path("/run/signora"))
    args = parser.parse_args(argv)
    logging.basicConfig(level=logging.INFO, format="%(levelname)s %(name)s: %(message)s")
    # httpx logs every request URL at INFO; nothing secret is in them, but it is noise.
    logging.getLogger("httpx").setLevel(logging.WARNING)
    try:
        settings = load_settings(args.config)
    except ConfigError as error:
        log.error("%s", error)
        sys.exit(1)
    if settings.allow_insecure_http:
        log.warning("allow_insecure_http is set: development only")
    try:
        asyncio.run(_run(settings, args.data_dir, args.run_dir))
    except OSError as error:  # an unwritable data or run directory
        log.error("%s", error)
        sys.exit(1)
    except (KeyboardInterrupt, asyncio.CancelledError):
        pass
