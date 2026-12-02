"""The agent's supervisor (player-spec.md §6.1, §6.2).

Boot → (new key) Pairing, or (key present) Authenticating → Running; `403 device_revoked` from
any of them wipes the device and starts over with a new key. Network failures never change the
state. The IPC server runs beside the state machine for the agent's whole life.
"""

import argparse
import asyncio
import contextlib
import logging
import signal
import sys
from collections.abc import Awaitable, Callable
from importlib import metadata
from pathlib import Path
from typing import NoReturn

import httpx

from signora_agent import system, watchdog
from signora_agent.activation import Activator
from signora_agent.api import DeviceApi
from signora_agent.cache import Cache
from signora_agent.checkin import CheckIn, show_idle
from signora_agent.commands import Commands
from signora_agent.config import (
    DEFAULT_CONFIG_FILE,
    ConfigError,
    ServerState,
    Settings,
    load_settings,
)
from signora_agent.db import Database
from signora_agent.deployments import Deployments
from signora_agent.download import STORAGE_TIMEOUT
from signora_agent.identity import Identity, load_or_create, record_device, wipe
from signora_agent.ipc import RendererLink
from signora_agent.pairing import NeedsPairing, Pairing, Revoked, Tokens, authenticate
from signora_agent.playback import PlaybackUploader, ProofOfPlay
from signora_agent.releases import DEFAULT_KEYS_DIR
from signora_agent.suspect import SuspectFiles
from signora_agent.sync import SyncEngine
from signora_agent.timing import Clock
from signora_agent.updater import Updater
from signora_agent.watchdog import blocking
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
        media_transport: httpx.AsyncBaseTransport | None = None,
        release_keys_dir: Path = DEFAULT_KEYS_DIR,
        restart: Callable[[], Awaitable[None]] | None = None,
        start_guard: Callable[[], Awaitable[None]] | None = None,
    ) -> None:
        self._settings, self._data_dir = settings, data_dir
        self._api, self._link, self._clock = api, link, clock
        self._version = player_version
        self._media_transport = media_transport
        self._release_keys_dir, self._restart = release_keys_dir, restart
        self._start_guard = start_guard
        self._started = clock.monotonic()  # the 180 s of a new release's trial count from here
        self.identity_dir = data_dir / "identity"
        self._db: Database | None = None  # this session's

    async def run(self) -> NoReturn:
        while True:
            try:
                await self._session()
            except Revoked:
                log.warning("this device was revoked; wiping it and pairing again")
                self._link.show(ShowBlack())
                await blocking("wipe", wipe, self._data_dir)
            except NeedsPairing:
                log.warning("the server no longer knows this key; pairing again")

    async def _session(self) -> NoReturn:
        identity, created = await blocking("device key", load_or_create, self.identity_dir)
        state = ServerState(self._data_dir / "state" / "agent-config.json")
        await blocking("agent-config.json", state.load)
        # A paired device shows its name at once, also when it starts offline.
        await show_idle(self._link, state)
        # Proof of play is stored as soon as there is a database: storing needs no token, so an
        # offline boot, a session restart and a renderer that reconnects first lose nothing. A
        # device that is pairing has no database yet; the renderer keeps its events.
        try:
            if not created:
                await self._open_db()
            await self._authenticated(identity, created, state)
        finally:
            self._link.playback = None  # before the database closes
            if self._db is not None:
                await blocking("agent.db", self._db.close)
                self._db = None

    async def _open_db(self) -> None:
        self._db = await blocking("agent.db", Database, self._data_dir / "state" / "agent.db")
        self._link.playback = ProofOfPlay(self._db, self._clock, self._data_dir, self._link.state)

    async def _authenticated(
        self, identity: Identity, created: bool, state: ServerState
    ) -> NoReturn:
        token = None if created else await authenticate(self._api, identity, self._clock)
        paired = token is None
        if token is None:
            # A new pairing, maybe as another device: forget the old name (PAIR-3).
            await blocking("agent-config.json", state.clear)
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
            # Claimed: the code is spent, so it leaves the screen. Black until the first
            # check-in names the device.
            self._link.show(ShowBlack())
        else:
            # device.json may be missing (lost, or written by nobody yet).
            await blocking(
                "device.json",
                record_device,
                self.identity_dir,
                token.device_id,
                token.organization_id,
                identity,
                self._clock.now(),
            )
        log.info("authenticated as device %s", token.device_id)
        tokens = Tokens(self._api, identity, self._clock, token)
        if self._db is None:
            await self._open_db()
        db, proof = self._db, self._link.playback
        assert db is not None and proof is not None
        media = httpx.AsyncClient(
            # Storage is authorized by the presigned URL alone: no auth, no redirects, raw bytes.
            headers={
                "User-Agent": f"Signora-Player/{self._version}",
                "Accept-Encoding": "identity",
            },
            timeout=STORAGE_TIMEOUT,
            follow_redirects=False,
            transport=self._media_transport,
        )
        sync_task = upload_task = suspect_task = update_task = commands_task = None
        try:
            cache = Cache(self._data_dir, db, self._clock)
            await blocking("cache", cache.reconcile)
            # The boot check (sync-protocol.md §8.2): a broken `active` falls back to `previous`.
            deployments = Deployments(self._data_dir)
            if paired:
                # A device that paired again has no content (player-spec.md §7.3).
                await blocking("deployments", deployments.forget_all)
            else:
                await blocking("boot check", deployments.boot_check)
            activator = Activator(deployments, self._link, cache, db, self._clock)
            engine = SyncEngine(
                self._api,
                tokens,
                self._clock,
                cache,
                db,
                media,
                allow_http=self._settings.allow_insecure_http,
                stage=activator.stage,
                on_cached=activator.activate,
                resume=activator.resume,
                protected=deployments.protected_checksums,
                active_hash=lambda: (
                    deployments.active.manifest_hash if deployments.active else None
                ),
            )
            await blocking("sync state", engine.load)
            suspects = SuspectFiles(
                cache, self._clock, deployments.referenced_checksums, engine.invalidate
            )
            self._link.on_suspect = suspects.report
            suspect_task = asyncio.create_task(suspects.run())
            # Its own task: a long download never delays a check-in (sync-protocol.md §4).
            sync_task = asyncio.create_task(engine.run())
            # Proof of play: the link persists and acks what the renderer reports, one loop
            # uploads it.
            upload_task = asyncio.create_task(
                PlaybackUploader(self._api, tokens, self._clock, proof, state).run()
            )
            updater = Updater(
                self._api,
                tokens,
                self._clock,
                self._link,
                self._data_dir,
                media,
                version=self._version,
                started=self._started,
                keys_dir=self._release_keys_dir,
                allow_http=self._settings.allow_insecure_http,
                restart=self._restart,
                start_guard=self._start_guard,
            )
            update_task = asyncio.create_task(updater.run())
            commands = Commands(self._api, tokens, self._clock, db)
            commands_task = asyncio.create_task(commands.run())
            check_in = CheckIn(
                self._api,
                tokens,
                self._clock,
                self._link,
                self._data_dir,
                state,
                player_version=self._version,
                sync=engine,
                deployments=deployments,
                playback=proof,
                updater=updater,
                commands=commands,
            )
            await check_in.run()
        finally:
            self._link.on_suspect = None
            if suspect_task is not None:
                suspect_task.cancel()
                # Its own failure must not mask what check_in.run() raised (NeedsPairing, Revoked).
                with contextlib.suppress(asyncio.CancelledError, Exception):
                    await suspect_task
            for task in (commands_task, update_task, upload_task, sync_task):
                if task is not None:
                    task.cancel()
                    with contextlib.suppress(asyncio.CancelledError):
                        await task
            await media.aclose()


async def watchdog_loop(notify: Callable[[str], None] = sd_notify) -> NoReturn:
    """WATCHDOG=1 every 20 s while the event loop runs and no operation is wedged (player-spec.md
    §6.3); otherwise systemd restarts the agent after WatchdogSec."""
    reported = None
    while True:
        wedged = watchdog.wedged()
        if wedged is None:
            notify("WATCHDOG=1")
        elif wedged != reported:
            log.error(
                "%s has not finished for %.0f s; withholding the watchdog",
                wedged,
                watchdog.WEDGED_AFTER,
            )
        reported = wedged
        await asyncio.sleep(WATCHDOG_INTERVAL)


async def _run(settings: Settings, data_dir: Path, run_dir: Path) -> None:
    version = metadata.version("signora-agent")
    data_dir.mkdir(mode=0o750, parents=True, exist_ok=True)
    clock = Clock()
    link = RendererLink(run_dir / "agent.sock", clock)
    api = DeviceApi(
        settings.api_base_url,
        f"Signora-Player/{version} ({await blocking('model', system.model)})",
    )
    agent = Agent(settings, data_dir, api, link, clock, player_version=version)
    task = asyncio.current_task()
    assert task is not None
    for signum in (signal.SIGTERM, signal.SIGINT):
        asyncio.get_running_loop().add_signal_handler(signum, task.cancel)
    await link.start()
    sd_notify("READY=1")
    pinger = asyncio.create_task(watchdog_loop())
    try:
        await agent.run()
    finally:
        pinger.cancel()
        await link.close()
        await api.aclose()


def main(argv: list[str] | None = None) -> None:
    parser = argparse.ArgumentParser(prog="signora-agent", description=__doc__)
    parser.add_argument("--config", type=Path, default=DEFAULT_CONFIG_FILE)
    parser.add_argument("--data-dir", type=Path, default=Path("/var/lib/signora"))
    parser.add_argument("--run-dir", type=Path, default=Path("/run/signora"))
    args = parser.parse_args(argv)
    logging.basicConfig(level=logging.INFO, format="%(levelname)s %(name)s: %(message)s")
    # httpx logs every request URL at INFO, and storage URLs carry a signature (MEDIA-2).
    logging.getLogger("httpx").setLevel(logging.WARNING)
    logging.getLogger("httpcore").setLevel(logging.WARNING)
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
