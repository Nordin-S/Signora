"""Staging and atomic activation (sync-protocol.md §5, §8; decisions D12, D13; player-spec.md §4,
§8; security.md MEDIA-4), against a fake renderer on a real agent.sock.

The activation wait is a controlled timer, not the clock: a test fires it to simulate the 60 s
passing, so answers from the fake renderer never race a virtual sleep.
"""

import asyncio
import contextlib
import hashlib
import json
import os
import shutil
from collections.abc import AsyncIterator, Callable, Iterator
from contextlib import asynccontextmanager
from dataclasses import asdict
from pathlib import Path
from typing import Any
from uuid import uuid4

import httpx
import pytest

from signora_agent import deployments as deployments_module
from signora_agent.activation import Activator
from signora_agent.api import DeviceApi
from signora_agent.cache import Cache
from signora_agent.checkin import CheckIn
from signora_agent.config import ServerState, Settings
from signora_agent.db import Database
from signora_agent.deployments import Deployed, Deployments
from signora_agent.ipc import RendererLink
from signora_agent.main import Agent
from signora_agent.sync import CachedManifest, Desired, Report, SyncEngine, SyncFailure
from signora_common.ipc import (
    Activate,
    Activated,
    ActivationFailed,
    Display,
    LineSplitter,
    Network,
    ShowBlack,
    ShowIdle,
    ShowPairing,
    Status,
    decode_agent_message,
    encode,
)
from signora_common.manifest import manifest_hash, parse_manifest

# Helpers


ETHERNET = Network(kind="ethernet", address="10.0.0.12", ssid=None)


def digest_of(content: bytes) -> str:
    return hashlib.sha256(content).hexdigest()


def build(
    data_dir: Path, seed: int, *, videos: tuple[int, ...] = (), count: int = 2, cache: bool = True
) -> CachedManifest:
    """A manifest of `count` items whose files are in the cache (unless `cache` is false)."""
    items = []
    for index in range(count):
        content = f"{seed}-{index}".encode() * 10
        digest = digest_of(content)
        video = index in videos
        if cache:
            path = data_dir / "cache" / "sha256" / f"{digest}.{'mp4' if video else 'jpg'}"
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(content)
        items.append(
            {
                "id": str(uuid4()),
                "advertisementId": str(uuid4()),
                "type": "video" if video else "image",
                "asset": {
                    "checksum": f"sha256:{digest}",
                    "mimeType": "video/mp4" if video else "image/jpeg",
                    "sizeBytes": len(content),
                    "width": 1920,
                    "height": 1080,
                    "durationMs": 90_000 if video else None,
                    "rendition": "h264_1080p30" if video else "image_1080p",
                },
                "durationSeconds": None if video else 10,
                "fit": "contain",
                "background": "#000000",
            }
        )
    raw = json.dumps(
        {
            "schemaVersion": 1,
            "deploymentId": str(uuid4()),
            "deploymentVersion": 1,
            "campaignId": None,
            "createdAt": "2026-11-15T10:00:00.000Z",
            "display": {"rotation": 0, "width": 1920, "height": 1080},
            "fallback": None,
            "items": items,
        },
        separators=(",", ":"),
    ).encode()
    manifest = parse_manifest(raw)
    return CachedManifest(
        str(manifest.deployment_id), manifest_hash(raw), raw, manifest, manifest.assets()
    )


def link_name(data_dir: Path, link: str) -> str | None:
    """The manifest hash `active` or `previous` names, or None without the link."""
    try:
        return "sha256:" + os.readlink(data_dir / link).rsplit("/", 1)[-1]
    except OSError:
        return None


def playing(manifest: CachedManifest) -> Status:
    return Status(
        state="playing",
        manifest_hash=manifest.manifest_hash,
        item_id=manifest.manifest.items[0].id,
        display=Display(connected=True, width=1920, height=1080, refresh_hz=60.0),
    )


class FakeRenderer:
    """Speaks the renderer's side of agent.sock. `behavior` decides what an `activate` gets."""

    def __init__(self, socket: Path) -> None:
        self.socket = socket
        self.received: list[Any] = []
        self.behavior = "activated"  # activated | failed | silent
        self.reason = "all_items_failed"
        self._writer: asyncio.StreamWriter | None = None
        self._task: asyncio.Task[None] | None = None

    async def connect(self) -> None:
        reader, self._writer = await asyncio.open_unix_connection(self.socket)
        self._task = asyncio.create_task(self._read(reader))

    async def disconnect(self) -> None:
        if self._writer:
            self._writer.close()
            self._writer = None
        if self._task:
            await asyncio.gather(self._task, return_exceptions=True)

    def send(self, message: Any) -> None:
        assert self._writer
        self._writer.write(encode(message))

    def activates(self) -> list[str]:
        return [m.manifest_hash for m in self.received if isinstance(m, Activate)]

    async def _read(self, reader: asyncio.StreamReader) -> None:
        lines = LineSplitter()
        while data := await reader.read(65536):
            for line in lines.feed(data):
                message = decode_agent_message(line)
                self.received.append(message)
                if isinstance(message, Activate):
                    self._answer(message.manifest_hash)

    def _answer(self, manifest_hash: str) -> None:
        if self.behavior == "activated":
            self.send(Activated(manifest_hash=manifest_hash))
        elif self.behavior == "failed":
            self.send(ActivationFailed(manifest_hash=manifest_hash, reason=self.reason))


class Timer:
    """The activation wait: sleeps until the test fires it."""

    def __init__(self) -> None:
        self.waits: list[float] = []
        self.fire = asyncio.Event()

    async def __call__(self, seconds: float) -> None:
        self.waits.append(seconds)
        await self.fire.wait()
        self.fire.clear()  # one wait runs out per `set`


class Rig:
    def __init__(
        self,
        data_dir: Path,
        db: Database,
        cache: Cache,
        link: RendererLink,
        renderer: FakeRenderer,
        deployments: Deployments,
        activator: Activator,
        timer: Timer,
    ) -> None:
        self.data_dir, self.db, self.cache, self.link = data_dir, db, cache, link
        self.renderer, self.deployments, self.activator, self.timer = (
            renderer,
            deployments,
            activator,
            timer,
        )

    def build(self, seed: int, **options: Any) -> CachedManifest:
        return build(self.data_dir, seed, **options)

    async def deploy(self, cached: CachedManifest) -> None:
        """Stage and activate `cached` (the renderer answers)."""
        await self.activator.stage(cached)
        await self.activator.activate(cached)

    def links(self) -> tuple[str | None, str | None]:
        return link_name(self.data_dir, "active"), link_name(self.data_dir, "previous")

    def directories(self) -> set[str]:
        return {path.name for path in (self.data_dir / "deployments").iterdir()}


@pytest.fixture
def rig(tmp_path: Path, run_dir: Path, clock: Any) -> Callable[..., Any]:
    @asynccontextmanager
    async def start(*, connect: bool = True) -> AsyncIterator[Rig]:
        data_dir = tmp_path / "data"
        db = Database(data_dir / "state" / "agent.db")
        cache = Cache(data_dir, db, clock)
        cache.reconcile()
        link = RendererLink(run_dir / "agent.sock")
        await link.start()
        renderer = FakeRenderer(run_dir / "agent.sock")
        if connect:
            await renderer.connect()
        deployments = Deployments(data_dir)
        deployments.boot_check()
        timer = Timer()
        activator = Activator(deployments, link, cache, db, clock, timer=timer)
        try:
            yield Rig(data_dir, db, cache, link, renderer, deployments, activator, timer)
        finally:
            await renderer.disconnect()
            await link.close()
            db.close()

    return start


async def eventually(check: Callable[[], object]) -> None:
    for _ in range(3000):
        if check():
            return
        await asyncio.sleep(0.001)
    raise AssertionError("condition not met in time")


def asked(r: Rig, manifest: CachedManifest) -> Callable[[], bool]:
    return lambda: r.renderer.activates()[-1:] == [manifest.manifest_hash]


# Staging


async def test_staging_writes_the_exact_manifest_and_ready_last(
    rig: Any, monkeypatch: pytest.MonkeyPatch
) -> None:
    async with rig() as r:
        cached = r.build(1)
        written: list[str] = []
        real = deployments_module.atomic_write

        def spy(path: Any, data: bytes, mode: int = 0o644) -> None:
            written.append(Path(path).name)
            real(path, data, mode)

        monkeypatch.setattr(deployments_module, "atomic_write", spy)
        await r.activator.stage(cached)
        directory = r.data_dir / "deployments" / cached.manifest_hash[7:]
        assert written == ["manifest.json", "ready"]
        assert (directory / "manifest.json").read_bytes() == cached.raw
        assert (directory / "ready").read_bytes() == b""
        assert r.links() == (None, None)  # staging moves no link


async def test_a_missing_or_short_file_is_not_staged_and_is_fetched_again(rig: Any) -> None:
    async with rig() as r:
        cached = r.build(1)
        ref = next(iter(cached.assets.values()))
        r.cache.add(ref)
        r.cache.path(ref).write_bytes(b"short")  # MEDIA-4: wrong size
        with pytest.raises(SyncFailure) as caught:
            await r.activator.stage(cached)
        assert caught.value.code == "checksum_mismatch"
        directory = r.data_dir / "deployments" / cached.manifest_hash[7:]
        assert not (directory / "ready").exists()  # never marked ready
        assert r.db.run("SELECT 1 FROM cache_entry WHERE checksum = ?", (ref.hex,)) == []
        assert not r.cache.path(ref).exists()  # the retry plans it again


async def test_staging_an_existing_complete_deployment_again_is_harmless(rig: Any) -> None:
    async with rig() as r:
        cached = r.build(1)
        await r.activator.stage(cached)
        await r.activator.stage(cached)
        assert r.deployments._inspect(cached.manifest_hash[7:]) is not None


# Activation


async def test_activation_switches_the_links_and_gcs_what_is_left(rig: Any) -> None:
    async with rig() as r:
        a, b, c = r.build(1), r.build(2), r.build(3)
        await r.deploy(a)
        assert r.links() == (a.manifest_hash, None)
        assert r.deployments.active.manifest_hash == a.manifest_hash  # type: ignore[union-attr]
        assert r.deployments.previous is None
        await r.deploy(b)
        assert r.links() == (b.manifest_hash, a.manifest_hash)
        await r.deploy(c)
        assert r.links() == (c.manifest_hash, b.manifest_hash)
        assert r.deployments.active.block() == {  # type: ignore[union-attr]
            "deploymentId": c.deployment_id,
            "manifestHash": c.manifest_hash,
        }
        assert r.deployments.previous.manifest_hash == b.manifest_hash  # type: ignore[union-attr]
        # gc after the switch: only active and previous are left (a was dropped).
        assert r.directories() == {c.manifest_hash[7:], b.manifest_hash[7:]}
        assert r.renderer.activates() == [a.manifest_hash, b.manifest_hash, c.manifest_hash]
        assert r.db.run("SELECT value FROM kv WHERE key = 'last_sync_at'")


async def test_the_reported_active_does_not_move_before_the_renderer_confirms(rig: Any) -> None:
    async with rig() as r:
        a, b = r.build(1), r.build(2)
        await r.deploy(a)
        r.renderer.behavior = "silent"
        await r.activator.stage(b)
        task = asyncio.create_task(r.activator.activate(b))
        await eventually(asked(r, b))
        assert r.links() == (b.manifest_hash, a.manifest_hash)  # the links moved ...
        assert r.deployments.active.manifest_hash == a.manifest_hash  # type: ignore[union-attr]
        r.renderer.send(Activated(manifest_hash=b.manifest_hash))  # ... the report follows
        await task
        assert r.deployments.active.manifest_hash == b.manifest_hash  # type: ignore[union-attr]
        assert r.deployments.previous.manifest_hash == a.manifest_hash  # type: ignore[union-attr]


async def test_a_timeout_puts_the_old_deployment_back_and_asks_for_it_again(rig: Any) -> None:
    async with rig() as r:
        a, b, older = r.build(1), r.build(2), r.build(3)
        await r.deploy(older)
        await r.deploy(a)
        r.renderer.behavior = "silent"
        await r.activator.stage(b)
        task = asyncio.create_task(r.activator.activate(b))
        await eventually(asked(r, b))
        r.timer.fire.set()
        with pytest.raises(SyncFailure) as caught:
            await task
        assert (caught.value.code, caught.value.message) == ("activation_failed", "timeout")
        # D13: active is a again and previous what it was before, and the renderer is asked.
        assert r.links() == (a.manifest_hash, older.manifest_hash)
        assert r.deployments.active.manifest_hash == a.manifest_hash  # type: ignore[union-attr]
        assert r.deployments.previous.manifest_hash == older.manifest_hash  # type: ignore[union-attr]
        assert r.link.wanted == a.manifest_hash
        await eventually(lambda: r.renderer.activates()[-1:] == [a.manifest_hash])


async def test_an_activation_failed_answer_reverts_at_once_with_its_reason(rig: Any) -> None:
    async with rig() as r:
        a, b = r.build(1), r.build(2)
        await r.deploy(a)
        r.renderer.behavior = "failed"
        await r.activator.stage(b)
        with pytest.raises(SyncFailure) as caught:
            await r.activator.activate(b)
        assert caught.value.message == "all_items_failed"
        assert not r.timer.fire.is_set()  # no waiting for the timer
        assert r.links()[0] == a.manifest_hash
        await eventually(lambda: r.renderer.activates()[-1:] == [a.manifest_hash])


async def test_a_first_deployment_that_fails_leaves_no_active_link(rig: Any) -> None:
    async with rig() as r:
        a = r.build(1)
        r.renderer.behavior = "failed"
        await r.activator.stage(a)
        with pytest.raises(SyncFailure):
            await r.activator.activate(a)
        assert r.links() == (None, None)
        assert r.deployments.active is None
        assert r.link.wanted is None
        assert r.renderer.activates() == [a.manifest_hash]  # nothing to go back to


async def test_answers_for_hashes_nobody_waits_for_are_ignored(rig: Any) -> None:
    async with rig() as r:
        a, b = r.build(1), r.build(2)
        await r.deploy(a)
        r.renderer.behavior = "silent"
        await r.activator.stage(b)
        task = asyncio.create_task(r.activator.activate(b))
        await eventually(asked(r, b))
        # A superseded activate of an earlier round, and a confirmation of another manifest.
        r.renderer.send(ActivationFailed(manifest_hash=a.manifest_hash, reason="active_mismatch"))
        r.renderer.send(Activated(manifest_hash=a.manifest_hash))
        await asyncio.sleep(0.05)
        assert not task.done()
        r.renderer.send(Activated(manifest_hash=b.manifest_hash))
        await task
        assert r.links()[0] == b.manifest_hash


async def test_a_renderer_that_reconnects_mid_activation_is_asked_again(rig: Any) -> None:
    async with rig() as r:
        a, b = r.build(1), r.build(2)
        await r.deploy(a)
        r.renderer.behavior = "silent"
        await r.activator.stage(b)
        task = asyncio.create_task(r.activator.activate(b))
        await eventually(asked(r, b))
        await r.renderer.disconnect()  # the renderer restarted
        r.renderer.received.clear()
        r.renderer.behavior = "activated"
        await r.renderer.connect()
        await asyncio.wait_for(task, 5)
        assert r.renderer.activates() == [b.manifest_hash]  # `activate` again on connect
        assert r.links()[0] == b.manifest_hash


async def test_a_reconnecting_renderer_gets_the_wanted_manifest_until_content_is_gone(
    rig: Any,
) -> None:
    async with rig() as r:
        a = r.build(1)
        await r.deploy(a)
        await r.renderer.disconnect()
        r.renderer.received.clear()
        await r.renderer.connect()
        await eventually(lambda: r.renderer.activates() == [a.manifest_hash])
        r.link.show(ShowBlack())  # a wipe or a new pairing: the content is gone
        assert r.link.wanted is None
        r.link.activate(a.manifest_hash)
        r.link.show(ShowIdle(device_name="TV", rotation=0, network=ETHERNET))
        assert r.link.wanted == a.manifest_hash  # the idle screen is only for when nothing plays


async def test_the_wait_is_60_seconds_plus_the_longest_item_on_screen(rig: Any) -> None:
    async with rig() as r:
        assert r.activator.wait_seconds() == 60  # no active manifest
        a = r.build(1, videos=(1,))  # a 90 s video and a 10 s image
        await r.deploy(a)
        assert r.activator.wait_seconds() == 60  # the renderer's status is not `playing` yet
        r.link.status = playing(a)
        assert r.activator.wait_seconds() == 150
        r.link.status = Status(
            state="fallback",
            manifest_hash=None,
            item_id=None,
            display=Display(connected=True, width=1920, height=1080, refresh_hz=60.0),
        )
        assert r.activator.wait_seconds() == 60  # a screen or the fallback is cut at once
        b = r.build(2)
        r.link.status = playing(a)
        await r.deploy(b)
        assert r.timer.waits == [60, 150]  # the first deployment, then the second


async def test_a_shutdown_mid_activation_puts_the_old_links_back(rig: Any) -> None:
    async with rig() as r:
        a, b = r.build(1), r.build(2)
        await r.deploy(a)
        r.renderer.behavior = "silent"
        await r.activator.stage(b)
        task = asyncio.create_task(r.activator.activate(b))
        await eventually(asked(r, b))
        task.cancel()
        with pytest.raises(asyncio.CancelledError):
            await task
        assert r.links()[0] == a.manifest_hash
        assert r.link.wanted == a.manifest_hash
        assert b.manifest_hash[7:] in r.directories()  # kept: gc runs on the next success only


# gc


async def test_gc_keeps_active_previous_and_the_staging_deployment_only(rig: Any) -> None:
    async with rig() as r:
        a, b, staging = r.build(1), r.build(2), r.build(3)
        await r.deploy(a)
        await r.deploy(b)
        (r.data_dir / "deployments" / ("f" * 64)).mkdir()
        (r.data_dir / "deployments" / "stray-file").write_text("x")
        await r.activator.stage(staging)
        r.deployments.hold(staging.manifest_hash)
        r.deployments.gc()
        assert r.directories() == {
            a.manifest_hash[7:],
            b.manifest_hash[7:],
            staging.manifest_hash[7:],
        }
        r.deployments.end_staging()
        r.deployments.gc()
        assert r.directories() == {a.manifest_hash[7:], b.manifest_hash[7:]}


# Boot check


def fresh(r: Rig) -> Deployments:
    deployments = Deployments(r.data_dir)
    deployments.boot_check()
    return deployments


async def test_boot_with_a_complete_active_keeps_it(rig: Any) -> None:
    async with rig() as r:
        a, b = r.build(1), r.build(2)
        await r.deploy(a)
        await r.deploy(b)
        d = fresh(r)
        assert d.active is not None and d.previous is not None
        assert (d.active.manifest_hash, d.previous.manifest_hash) == (
            b.manifest_hash,
            a.manifest_hash,
        )
        assert r.links() == (b.manifest_hash, a.manifest_hash)


@pytest.mark.parametrize("damage", ["no_ready", "wrong_hash", "no_manifest", "missing_file"])
async def test_boot_falls_back_to_previous_when_active_is_not_complete(
    rig: Any, damage: str
) -> None:
    async with rig() as r:
        a, b = r.build(1), r.build(2)
        await r.deploy(a)
        await r.deploy(b)
        directory = r.data_dir / "deployments" / b.manifest_hash[7:]
        if damage == "no_ready":
            (directory / "ready").unlink()
        elif damage == "wrong_hash":
            (directory / "manifest.json").write_bytes(b.raw + b" ")
        elif damage == "no_manifest":
            (directory / "manifest.json").unlink()
        else:
            r.cache.path(next(iter(b.assets.values()))).unlink()
        d = fresh(r)
        assert d.active is not None
        assert d.active.manifest_hash == a.manifest_hash
        assert r.links()[0] == a.manifest_hash
        assert b.manifest_hash[7:] not in r.directories()  # gc: it is neither link any more


async def test_boot_with_neither_valid_leaves_no_links(rig: Any) -> None:
    async with rig() as r:
        a, b = r.build(1), r.build(2)
        await r.deploy(a)
        await r.deploy(b)
        for cached in (a, b):
            (r.data_dir / "deployments" / cached.manifest_hash[7:] / "ready").unlink()
        d = fresh(r)
        assert (d.active, d.previous) == (None, None)
        assert r.links() == (None, None)
        assert r.directories() == set()


async def test_boot_with_an_invalid_previous_drops_only_it(rig: Any) -> None:
    async with rig() as r:
        a, b = r.build(1), r.build(2)
        await r.deploy(a)
        await r.deploy(b)
        (r.data_dir / "deployments" / a.manifest_hash[7:] / "ready").unlink()
        d = fresh(r)
        assert d.previous is None
        assert r.links() == (b.manifest_hash, None)


# Power cuts


class PowerCut(BaseException):
    """Stands for the power going away: nothing after it runs."""


@contextlib.contextmanager
def power_cut_at(step: int | None, counter: list[int]) -> Iterator[None]:
    """Raises PowerCut before the `step`-th durable filesystem operation (counting from 0); with
    `None` it only counts."""
    names = ("replace", "symlink", "mkdir", "fsync", "unlink")
    originals = {name: getattr(os, name) for name in names}

    def wrap(name: str) -> Callable[..., Any]:
        def call(*args: Any, **kwargs: Any) -> Any:
            index = counter[0]
            counter[0] += 1
            if index == step:
                raise PowerCut(name)
            return originals[name](*args, **kwargs)

        return call

    for name in names:
        setattr(os, name, wrap(name))
    try:
        yield
    finally:
        for name, original in originals.items():
            setattr(os, name, original)


def stage_and_switch(data_dir: Path, cached: CachedManifest) -> None:
    deployments = Deployments(data_dir)
    deployments.boot_check()
    deployments.stage(cached)
    deployments.hold(cached.manifest_hash)
    deployments.switch(cached.manifest_hash)
    deployments.end_staging()
    deployments.gc()


def reset(data_dir: Path, old: CachedManifest | None) -> None:
    """The state before an activation: `old` active and nothing else."""
    for name in ("active", "previous", ".active.tmp", ".previous.tmp"):
        (data_dir / name).unlink(missing_ok=True)
    shutil.rmtree(data_dir / "deployments", ignore_errors=True)
    if old is not None:
        stage_and_switch(data_dir, old)


@pytest.mark.parametrize("with_old", [True, False])
async def test_a_power_cut_at_any_step_leaves_active_on_a_complete_deployment(
    rig: Any, with_old: bool
) -> None:
    async with rig() as r:
        old, new = r.build(1), r.build(2)
        old_or_none = old if with_old else None
        reset(r.data_dir, old_or_none)
        counter = [0]
        with power_cut_at(None, counter):
            stage_and_switch(r.data_dir, new)  # counts the steps of one whole activation
        steps = counter[0]
        assert steps > 10
        allowed = {new.manifest_hash} | ({old.manifest_hash} if with_old else set())
        for step in range(steps):
            reset(r.data_dir, old_or_none)
            with power_cut_at(step, [0]), pytest.raises(PowerCut):
                stage_and_switch(r.data_dir, new)
            d = fresh(r)  # the boot check after the power comes back
            on_disk = link_name(r.data_dir, "active")
            if with_old:
                assert on_disk in allowed, f"step {step}: active is {on_disk}"
            else:
                assert on_disk in allowed | {None}, f"step {step}: active is {on_disk}"
            if on_disk is None:
                assert d.active is None
            else:
                assert d.active is not None and d.active.manifest_hash == on_disk
                assert d._inspect(on_disk[7:]) is not None  # complete: the whole boot check
            assert (
                not [  # previous, when there is one, is complete as well
                    n for n in (link_name(r.data_dir, "previous"),) if n and not d._inspect(n[7:])
                ]
            )


async def test_a_power_cut_while_reverting_leaves_a_complete_active(rig: Any) -> None:
    async with rig() as r:
        a, b = r.build(1), r.build(2)
        reset(r.data_dir, a)
        steps = [0]
        for step in [None, *range(30)]:
            reset(r.data_dir, a)
            deployments = Deployments(r.data_dir)
            deployments.boot_check()
            deployments.stage(b)
            switch = deployments.switch(b.manifest_hash)
            counter = [0]
            if step is None:
                with power_cut_at(None, counter):
                    deployments.revert(switch)
                steps[0] = counter[0]
                continue
            if step >= steps[0]:
                break
            with power_cut_at(step, counter), pytest.raises(PowerCut):
                deployments.revert(switch)
            d = fresh(r)
            on_disk = link_name(r.data_dir, "active")
            assert on_disk in (a.manifest_hash, b.manifest_hash), f"step {step}"
            assert d.active is not None and on_disk is not None
            assert d._inspect(on_disk[7:]) is not None


async def test_leftover_temporary_links_from_a_power_cut_do_not_block_the_next_switch(
    rig: Any,
) -> None:
    async with rig() as r:
        a, b = r.build(1), r.build(2)
        await r.deploy(a)
        os.symlink("deployments/nowhere", r.data_dir / ".active.tmp")
        os.symlink("deployments/nowhere", r.data_dir / ".previous.tmp")
        await r.deploy(b)
        assert r.links() == (b.manifest_hash, a.manifest_hash)


# The engine with staging and activation


class StubTokens:
    async def get(self) -> str:
        return "token"

    def invalidate(self, refused: str | None = None) -> None:
        pass


@pytest.fixture
def engine_rig(rig: Any, server: Any, clock: Any) -> Callable[..., Any]:
    @asynccontextmanager
    async def start(resume: Any = None) -> AsyncIterator[tuple[Rig, SyncEngine]]:
        async with rig() as r:
            api = DeviceApi(
                "https://device.example.com",
                "Signora-Player/1.0.0 (test)",
                transport=server.transport(),
            )
            media = httpx.AsyncClient(
                transport=server.storage.transport(), headers={"Accept-Encoding": "identity"}
            )
            deployments = r.deployments
            engine = SyncEngine(
                api,
                StubTokens(),  # type: ignore[arg-type]
                clock,
                r.cache,
                r.db,
                media,
                stage=r.activator.stage,
                on_cached=r.activator.activate,
                resume=resume,
                active_hash=lambda: (
                    deployments.active.manifest_hash if deployments.active else None
                ),
            )
            task = asyncio.create_task(engine.run())
            try:
                yield r, engine
            finally:
                task.cancel()
                await asyncio.gather(task, return_exceptions=True)
                await media.aclose()
                await api.aclose()

    return start


def publish(server: Any, seed: int) -> Desired:
    items = []
    for index in range(2):
        content = f"{seed}-{index}".encode() * 10
        digest = server.storage.add(content)
        items.append(
            {
                "id": str(uuid4()),
                "advertisementId": str(uuid4()),
                "type": "image",
                "asset": {
                    "checksum": f"sha256:{digest}",
                    "mimeType": "image/jpeg",
                    "sizeBytes": len(content),
                    "width": 1920,
                    "height": 1080,
                    "durationMs": None,
                    "rendition": "image_1080p",
                },
                "durationSeconds": 10,
                "fit": "contain",
                "background": "#000000",
            }
        )
    deployment_id = str(uuid4())
    raw = json.dumps(
        {
            "schemaVersion": 1,
            "deploymentId": deployment_id,
            "deploymentVersion": 1,
            "campaignId": None,
            "createdAt": "2026-11-15T10:00:00.000Z",
            "display": {"rotation": 0, "width": 1920, "height": 1080},
            "fallback": None,
            "items": items,
        },
        separators=(",", ":"),
    ).encode()
    server.manifests[deployment_id] = raw
    return Desired(deployment_id, manifest_hash(raw))


async def test_a_synced_manifest_is_staged_activated_and_reported_active(
    engine_rig: Any, server: Any
) -> None:
    async with engine_rig() as (r, engine):
        desired = publish(server, 1)
        engine.request(desired, None)
        await eventually(
            lambda: server.sync_reports() and server.sync_reports()[-1]["state"] == "active"
        )
        assert r.links() == (desired.manifest_hash, None)
        assert engine.check_in_block()["state"] == "idle"
        assert engine.check_in_block()["manifestHash"] == desired.manifest_hash
        assert r.db.run("SELECT attempts FROM manifest_attempt") == []
        # Nothing more is done for a manifest that is active.
        before = len(server.requests)
        engine.request(desired, None)
        await asyncio.sleep(0.05)
        assert not [s for s in server.requests[before:] if "/deployments/" in s.path]


async def test_a_failed_activation_is_reported_and_backs_the_manifest_off(
    engine_rig: Any, server: Any
) -> None:
    async with engine_rig() as (r, engine):
        good = publish(server, 1)
        engine.request(good, None)
        await eventually(lambda: r.deployments.active is not None)
        r.renderer.behavior = "failed"
        bad = publish(server, 2)
        engine.request(bad, None)
        await eventually(lambda: server.sync_reports()[-1]["state"] == "failed")
        report = server.sync_reports()[-1]
        assert (report["errorCode"], report["errorMessage"]) == (
            "activation_failed",
            "all_items_failed",
        )
        assert report["manifestHash"] == bad.manifest_hash
        assert r.links()[0] == good.manifest_hash  # still the old one
        assert r.deployments.active is not None
        assert r.deployments.active.manifest_hash == good.manifest_hash
        # The attempts add up across retries (60 s, then 300 s ...): staging kept them.
        await eventually(lambda: r.db.run("SELECT attempts FROM manifest_attempt") == [(2,)])


async def test_a_manifest_that_fails_once_and_then_plays_ends_active_without_a_backoff(
    engine_rig: Any, server: Any
) -> None:
    async with engine_rig() as (r, engine):
        r.renderer.behavior = "silent"
        desired = publish(server, 1)
        engine.request(desired, None)
        await eventually(lambda: r.renderer.activates())
        r.renderer.behavior = "activated"
        r.timer.fire.set()  # the first wait runs out; the retry is answered
        await eventually(lambda: engine._done == desired.manifest_hash)
        assert r.links()[0] == desired.manifest_hash
        assert r.db.run("SELECT * FROM manifest_attempt") == []


async def test_a_newer_desired_waits_for_the_activation_in_flight_then_supersedes_it(
    engine_rig: Any, server: Any
) -> None:
    async with engine_rig() as (r, engine):
        r.renderer.behavior = "silent"
        first, second = publish(server, 1), publish(server, 2)
        engine.request(first, None)
        await eventually(lambda: r.renderer.activates())
        engine.request(second, None)  # one activation at a time: this waits
        await asyncio.sleep(0.05)
        assert r.renderer.activates() == [first.manifest_hash]
        r.renderer.behavior = "activated"
        r.renderer.send(Activated(manifest_hash=first.manifest_hash))
        await eventually(
            lambda: (
                r.deployments.active and r.deployments.active.manifest_hash == second.manifest_hash
            )
        )
        assert r.links() == (second.manifest_hash, first.manifest_hash)


# Check-in


async def test_the_check_in_reports_active_and_previous(rig: Any, clock: Any) -> None:
    async with rig() as r:
        a, b = r.build(1), r.build(2)
        check_in = CheckIn(
            None,  # type: ignore[arg-type]
            None,  # type: ignore[arg-type]
            clock,
            r.link,
            r.data_dir,
            ServerState(r.data_dir / "state" / "agent-config.json"),
            player_version="1.0.0",
            deployments=r.deployments,
        )
        payload = await check_in._payload(False)
        assert (payload["active"], payload["previous"]) == (None, None)
        await r.deploy(a)
        await r.deploy(b)
        payload = await check_in._payload(False)
        assert payload["active"] == {
            "deploymentId": b.deployment_id,
            "manifestHash": b.manifest_hash,
        }
        assert payload["previous"] == {
            "deploymentId": a.deployment_id,
            "manifestHash": a.manifest_hash,
        }


# Review round: re-pairing, partial switches, storage errors, resume


async def test_a_device_that_pairs_again_keeps_no_content(
    tmp_path: Path, server: Any, clock: Any
) -> None:
    data_dir = tmp_path / "data"
    stage_and_switch(data_dir, build(data_dir, 1))
    link = RendererLink(Path("/nonexistent/agent.sock"))
    api = DeviceApi(
        "https://device.example.com", "Signora-Player/1.0.0 (test)", transport=server.transport()
    )
    agent = Agent(
        Settings("https://device.example.com", "app.example.com"),
        data_dir,
        api,
        link,
        clock,
        player_version="1.0.0",
        media_transport=server.storage.transport(),
    )
    task = asyncio.create_task(agent.run())
    try:
        await eventually(lambda: isinstance(link.screen, ShowPairing))
        server.claim()
        await eventually(lambda: isinstance(link.screen, ShowIdle))
        assert (link_name(data_dir, "active"), link_name(data_dir, "previous")) == (None, None)
        assert list((data_dir / "deployments").iterdir()) == []
        assert link.wanted is None
        await eventually(lambda: server.bodies("/device/v1/check-in"))
        assert server.bodies("/device/v1/check-in")[-1]["active"] is None
    finally:
        task.cancel()
        await asyncio.gather(task, return_exceptions=True)
        await api.aclose()


async def test_a_switch_that_fails_half_way_is_restored_from_memory_later(
    rig: Any, monkeypatch: pytest.MonkeyPatch
) -> None:
    async with rig() as r:
        a, b = r.build(1), r.build(2)
        await r.deploy(a)
        await r.activator.stage(b)
        real = Deployments._point
        calls = [0]

        def broken(self: Deployments, link: str, target: str) -> None:
            calls[0] += 1
            if calls[0] == 2:  # active's replace lands, then its fsync fails
                real(self, link, target)
                raise OSError(5, "Input/output error")
            if calls[0] > 2:  # and the revert cannot write at all
                raise OSError(5, "Input/output error")
            real(self, link, target)

        monkeypatch.setattr(Deployments, "_point", broken)
        with pytest.raises(SyncFailure) as caught:
            await r.activator.activate(b)
        assert caught.value.code == "storage_error"
        assert r.links()[0] == b.manifest_hash  # the revert failed as well: disk names the new one
        assert r.deployments.active.manifest_hash == a.manifest_hash  # type: ignore[union-attr]
        monkeypatch.setattr(Deployments, "_point", real)
        # The retry starts from memory: the renderer refuses b, and everything goes back to a.
        r.renderer.behavior = "failed"
        with pytest.raises(SyncFailure) as caught:
            await r.activator.activate(b)
        assert caught.value.code == "activation_failed"
        assert r.links()[0] == a.manifest_hash


async def test_a_rollback_that_cannot_write_is_a_storage_error_not_a_crash(
    rig: Any, monkeypatch: pytest.MonkeyPatch
) -> None:
    async with rig() as r:
        a, b = r.build(1), r.build(2)
        await r.deploy(a)
        await r.activator.stage(b)
        r.renderer.behavior = "failed"

        def broken(switch: Any) -> None:
            raise OSError(30, "Read-only file system")

        monkeypatch.setattr(r.deployments, "revert", broken)
        with pytest.raises(SyncFailure) as caught:
            await r.activator.activate(b)
        assert caught.value.code == "storage_error"
        assert r.link.wanted == a.manifest_hash


async def test_a_failed_staging_releases_the_directory_and_survives_a_cache_error(
    rig: Any, monkeypatch: pytest.MonkeyPatch
) -> None:
    async with rig() as r:
        cached = r.build(1)
        ref = next(iter(cached.assets.values()))
        r.cache.path(ref).unlink()

        def broken(hex_digest: str) -> None:
            raise OSError(5, "Input/output error")

        monkeypatch.setattr(r.cache, "drop", broken)
        with pytest.raises(SyncFailure) as caught:
            await r.activator.stage(cached)
        assert caught.value.code == "checksum_mismatch"
        assert r.deployments._staging is None
        r.deployments.gc()
        assert r.directories() == set()  # the half-staged directory is garbage again


async def test_the_extra_wait_is_capped_at_one_hour(rig: Any) -> None:
    async with rig() as r:
        a = r.build(1)
        await r.deploy(a)
        r.deployments.active = Deployed(a.deployment_id, a.manifest_hash, 86_400.0)
        r.link.status = playing(a)
        assert r.activator.wait_seconds() == 60 + 3600


async def test_a_deployment_is_reported_only_after_the_renderer_confirmed_it(rig: Any) -> None:
    async with rig() as r:
        a = r.build(1)
        stage_and_switch(r.data_dir, a)
        d = fresh(r)
        assert d.active is not None and d.reported() == (None, None)  # on disk, not confirmed
        r.activator._deployments = d
        assert await r.activator.resume() == []
        active = d.reported()[0]
        assert active is not None and active.manifest_hash == a.manifest_hash


async def test_a_boot_deployment_the_renderer_refuses_falls_back_to_previous(rig: Any) -> None:
    async with rig() as r:
        a, b = r.build(1), r.build(2)
        await r.deploy(a)
        await r.deploy(b)
        d = fresh(r)
        r.activator._deployments = d
        answers = iter(["failed", "activated"])

        def answer(manifest_hash: str) -> None:
            if next(answers) == "failed":
                reason = "file_missing"
                r.renderer.send(ActivationFailed(manifest_hash=manifest_hash, reason=reason))
            else:
                r.renderer.send(Activated(manifest_hash=manifest_hash))

        r.renderer._answer = answer  # type: ignore[method-assign]
        failed = await r.activator.resume()
        assert failed == [(b.deployment_id, b.manifest_hash, "file_missing")]
        assert r.links() == (a.manifest_hash, None)
        active, previous = d.reported()
        assert active is not None and active.manifest_hash == a.manifest_hash
        assert previous is None


async def test_a_boot_deployment_nobody_can_play_leaves_idle(rig: Any) -> None:
    async with rig() as r:
        a = r.build(1)
        await r.deploy(a)
        d = fresh(r)
        r.activator._deployments = d
        r.renderer.behavior = "failed"
        r.renderer.received.clear()
        failed = await r.activator.resume()
        assert [f[1] for f in failed] == [a.manifest_hash]
        assert r.links() == (None, None) and d.reported() == (None, None)
        await eventually(lambda: any(isinstance(m, ShowBlack) for m in r.renderer.received))


async def test_a_boot_renderer_that_is_not_ready_is_asked_again(rig: Any) -> None:
    """`timeout` and `mpv_unavailable` say nothing about the deployment: the links stay."""
    async with rig() as r:
        a, b = r.build(1), r.build(2)
        await r.deploy(a)
        await r.deploy(b)
        d = fresh(r)
        r.activator._deployments = d
        answers = iter(["mpv_unavailable", "silent", "activated"])

        def answer(manifest_hash: str) -> None:
            kind = next(answers)
            if kind == "mpv_unavailable":
                r.renderer.send(ActivationFailed(manifest_hash=manifest_hash, reason=kind))
            elif kind == "activated":
                r.renderer.send(Activated(manifest_hash=manifest_hash))

        r.renderer._answer = answer  # type: ignore[method-assign]
        before = len(r.timer.waits)  # the deploys above waited too
        task = asyncio.create_task(r.activator.resume())
        await eventually(lambda: len(r.timer.waits) == before + 2)  # the 2nd ask: no answer
        r.timer.fire.set()
        assert await task == []
        assert len(r.timer.waits) == before + 3
        assert r.links() == (b.manifest_hash, a.manifest_hash)
        active = d.reported()[0]
        assert active is not None and active.manifest_hash == b.manifest_hash


async def test_a_new_activation_replaces_a_boot_resume_that_waits(
    engine_rig: Any, server: Any
) -> None:
    """A renderer that never confirms the deployment on disk does not hold back a new one: its
    activation asks the renderer itself and replaces the resume."""
    calls: list[str] = []
    never = asyncio.Event()

    async def resume() -> list[tuple[str, str, str]]:
        calls.append("resume")
        await never.wait()
        return []

    async with engine_rig(resume) as (_r, engine):
        await eventually(lambda: calls)
        engine.request(publish(server, 1), None)
        await eventually(
            lambda: server.sync_reports() and server.sync_reports()[-1]["state"] == "active"
        )
        assert calls == ["resume"]  # cut short, and not started again after a success


async def test_a_failed_activation_starts_the_cut_resume_again(
    engine_rig: Any, server: Any
) -> None:
    """The new deployment rolled back to the one on disk, which still needs confirming."""
    calls: list[str] = []
    never = asyncio.Event()

    async def resume() -> list[tuple[str, str, str]]:
        calls.append("resume")
        await never.wait()
        return []

    async with engine_rig(resume) as (r, engine):
        await eventually(lambda: calls)
        r.renderer.behavior = "failed"
        engine.request(publish(server, 1), None)
        await eventually(
            lambda: server.sync_reports() and server.sync_reports()[-1]["state"] == "failed"
        )
        await eventually(lambda: calls == ["resume", "resume"])


async def test_a_boot_failure_before_the_first_check_in_keeps_its_backoff(
    engine_rig: Any, server: Any, eventually: Any, clock: Any, monkeypatch: Any
) -> None:
    """Reported before any check-in answered, and still backed off once one asks for it."""
    desired = publish(server, 1)
    waiting: list[float] = []

    async def hold(seconds: float) -> None:  # the backoff wait: virtual time must not jump past it
        waiting.append(seconds)
        await asyncio.Event().wait()

    async def resume() -> list[tuple[str, str, str]]:
        return [(desired.deployment_id, desired.manifest_hash, "file_missing")]

    monkeypatch.setattr(clock, "sleep", hold)
    async with engine_rig(resume) as (r, engine):
        await eventually(
            lambda: server.sync_reports() and server.sync_reports()[-1]["state"] == "failed"
        )
        engine.request(desired, None)
        await eventually(lambda: waiting)  # the engine read the backoff and waits it out
        assert 50 < waiting[0] < 70  # the first failure's 60 s, jittered
        rows = r.db.run("SELECT manifest_hash FROM manifest_attempt")
        assert [row[0] for row in rows] == [desired.manifest_hash]
        assert server.sync_reports()[-1]["state"] == "failed"  # not synced again at once


async def test_a_boot_failure_is_dropped_when_the_first_check_in_wants_nothing(
    engine_rig: Any, server: Any
) -> None:
    async def resume() -> list[tuple[str, str, str]]:
        return [(str(uuid4()), "sha256:" + "ef" * 32, "file_missing")]

    async with engine_rig(resume) as (_r, engine):
        await eventually(lambda: engine.report.state == "failed")
        engine.request(None, None)
        assert engine.report.state == "idle"
        assert engine.check_in_block()["state"] == "idle"


async def test_a_boot_deployment_the_renderer_never_answers_falls_back_in_the_end(
    rig: Any,
) -> None:
    """No answer at all, three times over: the renderer is stuck on it, so it is refused."""
    async with rig() as r:
        a, b = r.build(1), r.build(2)
        await r.deploy(a)
        await r.deploy(b)
        d = fresh(r)
        r.activator._deployments = d
        r.renderer.behavior = "silent"
        before = len(r.timer.waits)
        task = asyncio.create_task(r.activator.resume())
        for n in range(1, 6):  # four asks about b time out, then the first about a
            await eventually(lambda n=n: len(r.timer.waits) == before + n)
            r.timer.fire.set()
        r.renderer.behavior = "activated"  # a gets its own count: asked again, and played
        failed = await task
        assert failed == [(b.deployment_id, b.manifest_hash, "timeout")]
        assert r.links() == (a.manifest_hash, None)


async def test_a_boot_resume_that_raises_is_logged_and_the_engine_goes_on(
    engine_rig: Any, server: Any, caplog: Any
) -> None:
    async def resume() -> list[tuple[str, str, str]]:
        raise RuntimeError("boom")

    async with engine_rig(resume) as (_r, engine):
        engine.request(publish(server, 1), None)
        await eventually(
            lambda: server.sync_reports() and server.sync_reports()[-1]["state"] == "active"
        )
    assert "the boot resume hit an unexpected error" in caplog.text


async def test_a_boot_failure_of_a_manifest_nobody_wants_is_not_reported(
    engine_rig: Any, server: Any
) -> None:
    """Desired moved on before the resume failed: no `failed` report about the old manifest
    stays in every check-in."""
    gate = asyncio.Event()
    old = "sha256:" + "cd" * 32

    async def resume() -> list[tuple[str, str, str]]:
        await gate.wait()
        return [(str(uuid4()), old, "file_missing")]

    async with engine_rig(resume) as (_r, engine):
        desired = publish(server, 1)
        engine.request(desired, None)
        gate.set()
        await eventually(
            lambda: server.sync_reports() and server.sync_reports()[-1]["state"] == "active"
        )
        assert all(report["manifestHash"] != old for report in server.sync_reports())


async def test_the_engine_reports_and_backs_off_a_boot_deployment_that_failed(
    rig: Any, server: Any, clock: Any
) -> None:
    async with rig() as r:
        api = DeviceApi(
            "https://device.example.com",
            "Signora-Player/1.0.0 (test)",
            transport=server.transport(),
        )
        media = httpx.AsyncClient(transport=server.storage.transport())

        async def resume() -> list[tuple[str, str, str]]:
            return [(str(uuid4()), "sha256:" + "ab" * 32, "file_missing")]

        engine = SyncEngine(
            api,
            StubTokens(),  # type: ignore[arg-type]
            clock,
            r.cache,
            r.db,
            media,
            resume=resume,
        )
        task = asyncio.create_task(engine.run())
        try:
            await eventually(lambda: server.sync_reports())
            report = server.sync_reports()[-1]
            assert (report["state"], report["errorCode"]) == ("failed", "activation_failed")
        finally:
            task.cancel()
            await asyncio.gather(task, return_exceptions=True)
            await media.aclose()
            await api.aclose()


async def test_staged_is_reported_only_after_the_directory_is_staged(
    engine_rig: Any, server: Any
) -> None:
    async with engine_rig() as (_r, engine):

        async def failing(cached: CachedManifest) -> None:
            raise SyncFailure("storage_error", "disk full")

        engine._stage = failing
        engine.request(publish(server, 1), None)
        await eventually(
            lambda: server.sync_reports() and server.sync_reports()[-1]["state"] == "failed"
        )
        assert "staged" not in [report["state"] for report in server.sync_reports()]


# A restored staged/failed report after a power cut (#175)


async def _boot_with_restored_report(
    r: Any,
    server: Any,
    clock: Any,
    state: str,
    *,
    switched: bool,
    refuse: bool = False,
    resumed: asyncio.Event | None = None,
) -> tuple[SyncEngine, Any, Any, Desired]:
    a, b = r.build(1), r.build(2)
    await r.deploy(a)
    if switched:
        await r.deploy(b)  # `active` switched to b, then the power went
    target = b if switched else a
    # Not switched: the report is about a manifest that is still pending.
    reported = target.manifest_hash if switched else "sha256:" + "cd" * 32
    saved = Report(state, str(uuid4()), reported, 5, 10, 1, 2)
    r.db.run(
        "INSERT OR REPLACE INTO kv (key, value, updated_at) VALUES (?, ?, ?)",
        ("last_sync_report", json.dumps(asdict(saved)), "2026-11-27T10:00:00+00:00"),
    )
    api = DeviceApi(
        "https://device.example.com",
        "Signora-Player/1.0.0 (test)",
        transport=server.transport(),
    )
    media = httpx.AsyncClient(transport=server.storage.transport())

    async def resume() -> list[tuple[str, str, str]]:
        if resumed is not None:
            resumed.set()
        return [(str(uuid4()), target.manifest_hash, "some_reason")] if refuse else []

    engine = SyncEngine(
        api,
        StubTokens(),  # type: ignore[arg-type]
        clock,
        r.cache,
        r.db,
        media,
        resume=resume,
        active_hash=lambda: r.deployments.active.manifest_hash if r.deployments.active else None,
    )
    engine.load()
    assert engine.check_in_block()["state"] == state
    return engine, api, media, target


@pytest.mark.parametrize("state", ["staged", "failed"])
async def test_a_restored_report_for_the_confirmed_active_deployment_becomes_idle(
    rig: Any, server: Any, clock: Any, state: str
) -> None:
    async with rig() as r:
        engine, api, media, target = await _boot_with_restored_report(
            r, server, clock, state, switched=True
        )
        task = asyncio.create_task(engine.run())
        try:
            await eventually(lambda: engine.check_in_block()["state"] == "idle")
            block = engine.check_in_block()
            assert block["manifestHash"] == target.manifest_hash
            assert block["errorCode"] is None
            await eventually(lambda: server.sync_reports())
            assert server.sync_reports()[-1]["state"] == "active"
            assert (block["state"], engine.report.files_done, engine.report.bytes_total) == (
                "idle",
                1,
                10,
            )

            def persisted() -> bool:  # written in a thread: the next boot restores nothing
                rows = r.db.run("SELECT value FROM kv WHERE key = 'last_sync_report'")
                return json.loads(rows[0][0])["state"] == "active"

            await eventually(persisted)
        finally:
            task.cancel()
            await asyncio.gather(task, return_exceptions=True)
            await media.aclose()
            await api.aclose()


async def test_a_restored_staged_report_for_a_pending_manifest_stays_staged(
    rig: Any, server: Any, clock: Any
) -> None:
    async with rig() as r:
        resumed = asyncio.Event()
        engine, api, media, _target = await _boot_with_restored_report(
            r, server, clock, "staged", switched=False, resumed=resumed
        )
        task = asyncio.create_task(engine.run())
        try:
            await asyncio.wait_for(resumed.wait(), 5)
            await asyncio.sleep(0)  # let the resume finish its follow-up
            assert engine.check_in_block()["state"] == "staged"
        finally:
            task.cancel()
            await asyncio.gather(task, return_exceptions=True)
            await media.aclose()
            await api.aclose()


async def test_a_restored_report_stays_when_the_resume_refused_that_deployment(
    rig: Any, server: Any, clock: Any
) -> None:
    async with rig() as r:
        resumed = asyncio.Event()
        engine, api, media, _target = await _boot_with_restored_report(
            r, server, clock, "staged", switched=True, refuse=True, resumed=resumed
        )
        task = asyncio.create_task(engine.run())
        try:
            await asyncio.wait_for(resumed.wait(), 5)
            await asyncio.sleep(0)
            assert engine.check_in_block()["state"] != "idle"
            assert all(report["state"] != "active" for report in server.sync_reports())
        finally:
            task.cancel()
            await asyncio.gather(task, return_exceptions=True)
            await media.aclose()
            await api.aclose()


async def test_the_promotion_survives_a_cache_repair_that_is_running(
    rig: Any, server: Any, clock: Any
) -> None:
    async with rig() as r:
        engine, api, media, _target = await _boot_with_restored_report(
            r, server, clock, "staged", switched=True
        )
        try:
            engine._quiet = True  # a quiet refetch is running when the resume confirms
            await engine._confirm_restored([])
            engine._quiet = False
            assert engine._promoted is not None and engine._promoted.state == "active"
            assert engine._to_persist is not None and engine._to_persist[1].state == "active"
        finally:
            await media.aclose()
            await api.aclose()
