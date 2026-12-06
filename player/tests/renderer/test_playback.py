"""The renderer plays the active deployment (player-spec.md §7.3, sync-protocol.md §8.2, §11).

A controller on the fake mpv (fake_mpv.py, 20 times faster than real time), connected to a fake
agent. The deployments are real files in a data directory, as the agent leaves them."""

import asyncio
from collections.abc import Awaitable, Callable
from datetime import UTC, datetime, timedelta
from pathlib import Path
from typing import Any, TypeVar
from uuid import UUID

import pytest

from signora_common.ipc import (
    Ack,
    Activate,
    Activated,
    ActivationFailed,
    Display,
    ItemError,
    Network,
    PlayEnded,
    PlayStarted,
    ShowBlack,
    ShowIdle,
    ShowPairing,
    Status,
    encode,
)
from signora_renderer import agent_link, playback
from signora_renderer.agent_link import AgentLink
from signora_renderer.main import SCREEN_OPTIONS, Controller
from signora_renderer.mpv import Mpv, MpvError

M = TypeVar("M")
_NO_DISPLAY = Display(connected=False, width=None, height=None, refresh_hz=None)
IDLE = ShowIdle(
    device_name="Lobby TV", rotation=0, network=Network(kind="ethernet", address=None, ssid=None)
)
T0 = datetime(2026, 11, 23, 10, 0, 0, tzinfo=UTC)
LONG_VIDEO = b"600"  # the fake plays it for 600 s / 20: longer than any test waits


class Run:
    def __init__(self, data_dir: Path, controller: Controller, agent: Any, notes: list[str]):
        self.data_dir = data_dir
        self.controller = controller
        self.agent = agent
        self.notes = notes
        self.mpv_socket = data_dir / "mpv.sock"
        self.task: asyncio.Task[Any] | None = None

    def of(self, kind: type[M]) -> list[M]:
        return [m for m in list(self.agent.received) if isinstance(m, kind)]

    def status(self) -> Status:
        """The latest `status`, or an empty one before the renderer sent any."""
        statuses = self.of(Status)
        return (
            statuses[-1]
            if statuses
            else Status(state="black", manifest_hash=None, item_id=None, display=_NO_DISPLAY)
        )

    def mpv(self) -> Mpv:
        mpv = self.controller._mpv
        assert mpv is not None
        return mpv

    def commands(self, mpv_commands: Callable[[Path], list[list[object]]]) -> list[list[object]]:
        return mpv_commands(self.mpv_socket)

    def plays(self, item_id: str, status: str | None = None) -> list[PlayEnded]:
        return [
            e
            for e in self.of(PlayEnded)
            if e.item_id == UUID(item_id) and (status is None or e.status == status)
        ]

    def activate(self, built: Any) -> None:
        self.agent.send(encode(Activate(manifest_hash=built.hash)))


def run_controller(
    data_dir: Path,
    fake_mpv_args: Callable[[Path], list[str]],
    fake_agent: Any,
    body: Callable[[Run], Awaitable[None]],
    *,
    clock_synced: bool = False,
    before: Callable[[], None] | None = None,
) -> None:
    async def scenario() -> None:
        socket = data_dir / "mpv.sock"
        notes: list[str] = []

        async def probe() -> bool:
            return clock_synced

        if before:
            before()
        controller = Controller(
            data_dir=data_dir,
            start_mpv=lambda: Mpv.start(fake_mpv_args(socket), socket),
            link=AgentLink(data_dir / "agent.sock"),
            notify=notes.append,
            hostname="signora-3fa9c1",
            version="1.0.0",
            now=lambda: T0,
            probe_clock=probe,
        )
        async with fake_agent(data_dir / "agent.sock") as agent:
            run = Run(data_dir, controller, agent, notes)
            run.task = asyncio.create_task(controller.run())
            try:
                await body(run)
            finally:
                mpv = controller._mpv
                run.task.cancel()
                await asyncio.gather(run.task, return_exceptions=True)
                assert mpv is not None and mpv.process.returncode is not None  # mpv stopped

    asyncio.run(scenario())


@pytest.fixture
def data_dir(run_dir: Path) -> Path:
    return run_dir


def test_plays_the_active_deployment_with_each_items_options_and_loops(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    mpv_commands: Any,
    build_deployment: Any,
    media: Any,
) -> None:
    built = build_deployment(
        data_dir,
        [
            media("image", b"jpeg one", seconds=1, fit="contain", background="#112233"),
            media("video", b"1", fit="cover", background="#aBc012"),
            media("image", b"jpeg two", seconds=2, fit="stretch"),
        ],
    )

    async def body(run: Run) -> None:
        # Two full loops: every item ends, in order, and starts again.
        await eventually(lambda: len(run.of(PlayEnded)) >= 6)
        commands = [c for c in run.commands(mpv_commands) if c[0] == "loadfile"]
        assert commands == [
            [
                "loadfile",
                str(built.paths[0]),
                "replace",
                -1,
                "keepaspect=yes,panscan=0,background-color=#112233,image-display-duration=1",
            ],
            [
                "loadfile",
                str(built.paths[1]),
                "append-play",
                -1,
                "keepaspect=yes,panscan=1.0,background-color=#aBc012",
            ],
            [
                "loadfile",
                str(built.paths[2]),
                "append-play",
                -1,
                "keepaspect=no,background-color=#000000,image-display-duration=2",
            ],
        ]
        ended = run.of(PlayEnded)[:6]
        assert [str(e.item_id) for e in ended] == built.item_ids * 2
        assert {e.status for e in ended} == {"completed"}
        assert {e.manifest_hash for e in ended} == {built.hash}
        assert all(
            e.ended_at - e.started_at == timedelta(milliseconds=e.duration_ms) for e in ended
        )
        # An image shows for its duration, a video until its end (50 ms and 100 ms at 20x).
        assert 40 <= ended[0].duration_ms < 400
        assert 80 <= ended[2].duration_ms < 600

        # The item on screen is the one `status` names.
        started = {str(e.item_id) for e in run.of(PlayStarted)}
        assert started == set(built.item_ids)
        await eventually(lambda: run.status().state == "playing")
        assert run.status().manifest_hash == built.hash
        assert str(run.status().item_id) in built.item_ids

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_events_carry_uuidv7_ids_the_clock_flag_and_one_id_per_play(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    build_deployment: Any,
    media: Any,
) -> None:
    build_deployment(data_dir, [media("image", b"jpeg")])

    async def body(run: Run) -> None:
        await eventually(lambda: len(run.of(PlayEnded)) >= 3)
        ended = run.of(PlayEnded)
        assert len({e.id for e in ended}) == len(ended)
        assert all(e.id.version == 7 for e in ended)
        assert all(e.clock_synced for e in ended)
        assert all(e.started_at == T0 for e in ended)
        manifest = run.controller._playback._current.manifest  # type: ignore[union-attr]
        assert {e.deployment_id for e in ended} == {manifest.deployment_id}
        assert {e.advertisement_id for e in ended} == {manifest.items[0].advertisement_id}
        assert {e.asset_checksum for e in ended} == {manifest.items[0].asset.checksum}
        # The id of play_started is the id of its play_ended.
        started = {s.event_id for s in run.of(PlayStarted)}
        assert {e.id for e in ended} <= started

    run_controller(data_dir, fake_mpv_args, fake_agent, body, clock_synced=True)


def test_an_unsynced_clock_is_flagged_on_every_event(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    build_deployment: Any,
    media: Any,
) -> None:
    build_deployment(data_dir, [media("image", b"jpeg")])

    async def body(run: Run) -> None:
        await eventually(lambda: len(run.of(PlayEnded)) >= 2)
        assert not any(e.clock_synced for e in run.of(PlayEnded))

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_boot_plays_previous_when_active_is_not_valid(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    build_deployment: Any,
    media: Any,
) -> None:
    good = build_deployment(data_dir, [media("image", b"good")], link="previous")
    bad = build_deployment(data_dir, [media("image", b"bad")])
    (data_dir / "deployments" / bad.hex / "ready").unlink()

    async def body(run: Run) -> None:
        await eventually(lambda: run.of(PlayEnded))
        assert {e.manifest_hash for e in run.of(PlayEnded)} == {good.hash}

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_without_a_valid_deployment_the_screens_stay(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    mpv_commands: Any,
) -> None:
    async def body(run: Run) -> None:
        await eventually(lambda: run.of(Status))
        run.agent.send(encode(IDLE))
        await eventually(lambda: run.status().state == "idle")
        assert not run.of(PlayStarted)

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def index_of(run: Run, message: object) -> int:
    return run.agent.received.index(message)


def test_activate_switches_at_the_item_boundary_and_never_plays_the_old_list_again(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    mpv_commands: Any,
    build_deployment: Any,
    media: Any,
) -> None:
    old = build_deployment(data_dir, [media("video", b"4")])  # 4 s, 200 ms in the fake

    async def body(run: Run) -> None:
        await eventually(lambda: run.status().state == "playing")
        new = build_deployment(data_dir, [media("image", b"new one"), media("image", b"new two")])
        run.activate(new)
        await eventually(lambda: run.of(Activated))

        # The item on screen ended by itself, then the new list started, then `activated`.
        commands = run.commands(mpv_commands)
        assert ["playlist-clear"] in commands
        assert [c[2] for c in commands if c[0] == "loadfile" and c[1] == str(new.paths[0])] == [
            "append-play"
        ]
        assert {e.status for e in run.of(PlayEnded) if e.manifest_hash == old.hash} == {"completed"}
        first_new = next(s for s in run.of(PlayStarted) if str(s.item_id) == new.item_ids[0])
        activated = run.of(Activated)[0]
        assert activated == Activated(manifest_hash=new.hash)
        assert index_of(run, first_new) < index_of(run, activated)
        old_started = [s for s in run.of(PlayStarted) if str(s.item_id) == old.item_ids[0]]
        assert index_of(run, old_started[-1]) < index_of(run, first_new)

        # From then on only the new list plays, looping; the old entry left mpv's playlist.
        await eventually(
            lambda: len([e for e in run.of(PlayEnded) if e.manifest_hash == new.hash]) >= 4
        )
        assert len([s for s in run.of(PlayStarted) if str(s.item_id) == old.item_ids[0]]) == len(
            old_started
        )
        assert any(c[0] == "playlist-remove" for c in run.commands(mpv_commands))
        await eventually(lambda: run.status().manifest_hash == new.hash)

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_an_activate_that_is_replaced_before_it_starts_is_never_reported(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    mpv_commands: Any,
    build_deployment: Any,
    media: Any,
) -> None:
    build_deployment(data_dir, [media("video", b"20")])  # a second of fake time

    async def body(run: Run) -> None:
        await eventually(lambda: run.status().state == "playing")
        second = build_deployment(data_dir, [media("image", b"second")])
        run.activate(second)
        await eventually(lambda: ["playlist-clear"] in run.commands(mpv_commands))
        third = build_deployment(data_dir, [media("image", b"third")])
        run.activate(third)
        await eventually(lambda: run.of(Activated))
        await asyncio.sleep(0.3)
        assert run.of(Activated) == [Activated(manifest_hash=third.hash)]
        assert not [s for s in run.of(PlayStarted) if str(s.item_id) == second.item_ids[0]]
        assert not run.of(ActivationFailed)

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_activate_from_a_screen_replaces_it_at_once(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    mpv_commands: Any,
    build_deployment: Any,
    media: Any,
) -> None:
    async def body(run: Run) -> None:
        await eventually(lambda: run.of(Status))
        run.agent.send(encode(IDLE))
        await eventually(lambda: run.status().state == "idle")
        built = build_deployment(data_dir, [media("image", b"one")])
        run.activate(built)
        await eventually(lambda: run.of(Activated))
        commands = [c for c in run.commands(mpv_commands) if c[0] == "loadfile"]
        assert commands[-1][1:3] == [str(built.paths[0]), "replace"]
        assert ["playlist-clear"] not in run.commands(mpv_commands)
        await eventually(lambda: run.status().state == "playing")
        assert run.status().manifest_hash == built.hash

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_activate_of_what_already_plays_answers_at_once(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    mpv_commands: Any,
    build_deployment: Any,
    media: Any,
) -> None:
    built = build_deployment(data_dir, [media("image", b"one", seconds=600)])

    async def body(run: Run) -> None:
        await eventually(lambda: run.status().state == "playing")
        before = len(run.commands(mpv_commands))
        run.activate(built)
        await eventually(lambda: run.of(Activated))
        assert run.of(Activated) == [Activated(manifest_hash=built.hash)]
        assert len([c for c in run.commands(mpv_commands)[before:] if c[0] == "loadfile"]) == 0

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_activate_of_a_hash_that_active_does_not_name_fails_and_playing_goes_on(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    build_deployment: Any,
    media: Any,
) -> None:
    build_deployment(data_dir, [media("image", b"one")])
    stranger = "sha256:" + "cd" * 32

    async def body(run: Run) -> None:
        await eventually(lambda: run.status().state == "playing")
        run.agent.send(encode(Activate(manifest_hash=stranger)))
        await eventually(lambda: run.of(ActivationFailed))
        assert run.of(ActivationFailed) == [
            ActivationFailed(manifest_hash=stranger, reason="active_mismatch")
        ]
        count = len(run.of(PlayEnded))
        await eventually(lambda: len(run.of(PlayEnded)) > count)
        assert run.status().state == "playing"

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_a_deployment_with_a_missing_file_is_not_activated(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    build_deployment: Any,
    media: Any,
) -> None:
    old = build_deployment(data_dir, [media("image", b"old")])

    async def body(run: Run) -> None:
        await eventually(lambda: run.status().state == "playing")
        new = build_deployment(data_dir, [media("image", b"new")])
        new.paths[0].unlink()
        run.activate(new)
        await eventually(lambda: run.of(ActivationFailed))
        assert run.of(ActivationFailed)[0].reason == "file_missing"
        count = len(run.of(PlayEnded))
        await eventually(lambda: len(run.of(PlayEnded)) > count)
        assert {e.manifest_hash for e in run.of(PlayEnded)} == {old.hash}

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_failing_items_are_reported_and_skipped_and_the_loop_goes_on(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    build_deployment: Any,
    media: Any,
) -> None:
    built = build_deployment(
        data_dir,
        [media("image", b"GONE: not there"), media("image", b"fine"), media("image", b"BAD data")],
    )

    async def body(run: Run) -> None:
        await eventually(lambda: len(run.plays(built.item_ids[1], "completed")) >= 2)
        errors = run.of(ItemError)
        by_item = {str(e.item_id): e for e in errors}
        gone, bad = by_item[built.item_ids[0]], by_item[built.item_ids[2]]
        assert gone.code == "open_failed" and gone.detail == "loading failed"
        assert bad.code == "decode_failed" and bad.detail == "unrecognized file format"
        manifest = run.controller._playback._current.manifest  # type: ignore[union-attr]
        assert gone.checksum == manifest.items[0].asset.checksum
        failed = run.plays(built.item_ids[0], "failed")
        assert failed and failed[0].error_code == "open_failed"
        assert run.plays(built.item_ids[2], "failed")[0].error_code == "decode_failed"
        assert run.status().state == "playing"
        assert run.status().item_id is not None

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_a_file_that_played_before_and_now_fails_is_suspect(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    build_deployment: Any,
    media: Any,
) -> None:
    built = build_deployment(data_dir, [media("image", b"first ok"), media("image", b"other ok")])

    async def body(run: Run) -> None:
        await eventually(lambda: run.plays(built.item_ids[0], "completed"))
        built.paths[0].write_bytes(b"BAD  ok!")  # the file went bad on disk
        await eventually(lambda: run.of(ItemError))
        error = run.of(ItemError)[0]
        assert (str(error.item_id), error.code) == (built.item_ids[0], "suspect_file")
        assert run.plays(built.item_ids[0], "failed")[0].error_code == "suspect_file"

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_when_every_item_fails_the_fallback_image_shows_and_the_playlist_is_retried(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    mpv_commands: Any,
    build_deployment: Any,
    media: Any,
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setattr(playback, "FALLBACK_RETRY", 0.6)
    built = build_deployment(data_dir, [media("image", b"GONE one"), media("image", b"GONE two")])
    assert built.fallback is not None

    async def body(run: Run) -> None:
        await eventually(lambda: run.status().state == "fallback")
        assert run.status().manifest_hash == built.hash and run.status().item_id is None
        assert len(run.of(ItemError)) == 2
        loads = [c for c in run.commands(mpv_commands) if c[0] == "loadfile"]
        assert loads[-1][1:3] == [str(built.fallback), "replace"]
        assert "loop-file=inf" in str(loads[-1][4])
        assert not run.of(ActivationFailed)  # nothing was activated: this was the boot check
        # The files come back (re-downloaded and verified by the agent): the retry plays them.
        for path in built.paths:
            path.write_bytes(b"good again")
        await eventually(lambda: run.status().state == "playing", timeout=3.0)
        assert run.status().manifest_hash == built.hash

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_the_fallback_screen_is_black_without_a_fallback_image(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    mpv_commands: Any,
    build_deployment: Any,
    media: Any,
) -> None:
    build_deployment(data_dir, [media("image", b"GONE")], fallback=None)

    async def body(run: Run) -> None:
        await eventually(lambda: run.status().state == "fallback")
        assert run.status().manifest_hash is None
        black = str(data_dir / "screens" / "standby.png")
        await eventually(
            lambda: ["loadfile", black, "replace", -1, SCREEN_OPTIONS] in run.commands(mpv_commands)
        )
        await eventually(lambda: "WATCHDOG=1" in run.notes[-3:], timeout=3.0)

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_a_new_deployment_whose_items_all_fail_is_reported_and_the_old_one_plays_again(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    build_deployment: Any,
    media: Any,
) -> None:
    old = build_deployment(data_dir, [media("video", b"4")])

    async def body(run: Run) -> None:
        await eventually(lambda: run.status().state == "playing")
        broken = build_deployment(data_dir, [media("image", b"GONE")])
        run.activate(broken)
        await eventually(lambda: run.of(ActivationFailed))
        assert run.of(ActivationFailed) == [
            ActivationFailed(manifest_hash=broken.hash, reason="all_items_failed")
        ]
        assert not run.of(Activated)
        # The old deployment is back on screen without waiting for the agent's rollback.
        started = len(run.of(PlayStarted))
        await eventually(lambda: len(run.of(PlayStarted)) > started + 1)
        assert str(run.of(PlayStarted)[-1].item_id) == old.item_ids[0]
        await eventually(lambda: run.status().manifest_hash == old.hash)

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_show_idle_does_not_interrupt_playing_but_pairing_does(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    mpv_commands: Any,
    build_deployment: Any,
    media: Any,
) -> None:
    built = build_deployment(data_dir, [media("image", b"one", seconds=600)])
    pairing = ShowPairing(
        display_code="7KQ3-M9XD",
        claim_url="https://app.example.com/devices/claim#code=7KQ3M9XD",
        expires_at=T0 + timedelta(minutes=15),
        network=Network(kind="ethernet", address=None, ssid=None),
        dashboard_hint="app.example.com",
    )

    async def body(run: Run) -> None:
        await eventually(lambda: run.status().state == "playing")
        run.agent.send(encode(IDLE))
        await asyncio.sleep(0.4)
        assert run.status().state == "playing"
        idle = str(data_dir / "screens" / "idle.png")
        assert not any(c[:2] == ["loadfile", idle] for c in run.commands(mpv_commands))

        run.agent.send(encode(pairing))
        await eventually(lambda: run.status().state == "pairing")
        ended = run.plays(built.item_ids[0])
        assert [e.status for e in ended] == ["interrupted"]
        started = len(run.of(PlayStarted))
        await asyncio.sleep(0.3)
        assert len(run.of(PlayStarted)) == started  # nothing plays any more

        # Content returns with the next activate.
        run.activate(built)
        await eventually(lambda: run.of(Activated))
        await eventually(lambda: run.status().state == "playing")

        run.agent.send(encode(ShowBlack()))
        await eventually(lambda: run.status().state == "black")

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_shutdown_reports_the_item_on_screen_as_interrupted(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    build_deployment: Any,
    media: Any,
) -> None:
    built = build_deployment(data_dir, [media("image", b"one", seconds=600)])

    async def body(run: Run) -> None:
        await eventually(lambda: run.status().state == "playing")
        assert run.task is not None
        run.task.cancel()
        await eventually(lambda: run.plays(built.item_ids[0], "interrupted"))

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_a_restarted_mpv_plays_the_deployment_again_from_item_zero(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    build_deployment: Any,
    media: Any,
) -> None:
    built = build_deployment(
        data_dir, [media("image", b"one", seconds=600), media("image", b"two", seconds=600)]
    )

    async def body(run: Run) -> None:
        await eventually(lambda: run.status().state == "playing")
        first = run.mpv()
        first.process.kill()
        await eventually(lambda: run.mpv() is not first)
        await eventually(lambda: len(run.of(PlayStarted)) == 2)
        assert [str(s.item_id) for s in run.of(PlayStarted)] == [built.item_ids[0]] * 2
        assert [e.status for e in run.of(PlayEnded)] == ["interrupted"]
        assert not run.of(Activated)
        await eventually(lambda: "WATCHDOG=1" in run.notes[-3:], timeout=3.0)

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_an_acknowledged_event_is_dropped_and_the_others_are_sent_again_on_reconnect(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    build_deployment: Any,
    media: Any,
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setattr(agent_link, "RECONNECT_DELAY", 0.1)
    build_deployment(data_dir, [media("image", b"one", seconds=1), media("image", b"two")])

    async def body(run: Run) -> None:
        await eventually(lambda: len(run.of(PlayEnded)) >= 4)
        ids = [e.id for e in run.of(PlayEnded)][:4]
        run.agent.send(encode(Ack(event_ids=ids[:2])))
        await eventually(lambda: ids[0] not in {e.id for e in run.controller._playback.unacked()})
        run.agent.disconnect()
        await eventually(lambda: run.agent.connections == 2)

        def times(event_id: UUID) -> int:
            return len([e for e in run.of(PlayEnded) if e.id == event_id])

        await eventually(lambda: times(ids[2]) >= 2 and times(ids[3]) >= 2)
        assert times(ids[0]) == 1 and times(ids[1]) == 1  # acknowledged: gone for good

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def ended(n: int) -> PlayEnded:
    return PlayEnded(
        id=playback.uuid7(),
        deployment_id=playback.uuid7(),
        manifest_hash="sha256:" + "ab" * 32,
        item_id=playback.uuid7(),
        advertisement_id=playback.uuid7(),
        asset_checksum="sha256:" + "cd" * 32,
        started_at=T0,
        ended_at=T0,
        duration_ms=n,
        status="completed",
        error_code=None,
        clock_synced=True,
    )


def test_a_large_backlog_is_sent_again_in_batches_the_link_can_hold(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    build_deployment: Any,
    media: Any,
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setattr(agent_link, "RECONNECT_DELAY", 0.1)
    build_deployment(data_dir, [media("image", b"one", seconds=600)])

    async def body(run: Run) -> None:
        await eventually(lambda: run.status().state == "playing")
        # 2500 events the agent never saw (about 1.7 MB: more than the link holds at once).
        backlog = [ended(n) for n in range(2500)]
        run.controller._playback._unacked.update({e.id: e for e in backlog})
        run.agent.disconnect()
        await eventually(lambda: run.agent.connections == 2)
        wanted = {e.id for e in backlog}
        await eventually(lambda: wanted <= {e.id for e in run.of(PlayEnded)}, timeout=10.0)
        assert run.agent.connections == 2  # the link was not dropped for holding too much

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_the_unacknowledged_queue_is_capped_at_10000_dropping_the_oldest(tmp_path: Path) -> None:
    sent: list[object] = []
    queue = playback.Playback(
        data_dir=tmp_path,
        send=sent.append,
        now=lambda: T0,
        monotonic=lambda: 0.0,
        clock_synced=lambda: True,
    )
    events = [ended(n) for n in range(playback.MAX_UNACKED + 5)]
    for event in events:
        queue._emit_ended(event)
    kept = queue.unacked()
    assert len(kept) == playback.MAX_UNACKED
    assert kept[0] == events[5] and kept[-1] == events[-1]
    queue.ack([events[5].id, events[6].id, events[0].id])
    assert len(queue.unacked()) == playback.MAX_UNACKED - 2


def test_an_event_nobody_acknowledged_is_due_again_after_a_minute_and_then_every_minute(
    tmp_path: Path,
) -> None:
    now = [0.0]
    queue = playback.Playback(
        data_dir=tmp_path,
        send=lambda message: None,
        now=lambda: T0,
        monotonic=lambda: now[0],
        clock_synced=lambda: True,
    )
    events = [ended(n) for n in range(5)]
    queue._emit_ended(events[0])
    now[0] = 30.0
    for event in events[1:]:
        queue._emit_ended(event)
    assert queue.stale_unacked(100) == []
    now[0] = 61.0
    assert queue.stale_unacked(100) == [events[0]]  # only the one sent over a minute ago
    assert queue.stale_unacked(100) == []  # and not again at once
    now[0] = 95.0
    assert queue.stale_unacked(2) == events[1:3]  # a batch at most
    assert queue.stale_unacked(100) == events[3:]
    queue.ack([events[1].id])
    now[0] = 130.0
    assert queue.stale_unacked(100) == [events[0]]  # the others were sent at 95


def test_unacknowledged_events_are_sent_again_while_the_agent_stays_connected(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    build_deployment: Any,
    media: Any,
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setattr(playback, "RESEND_AFTER", 0.3)
    build_deployment(data_dir, [media("image", b"one", seconds=1), media("image", b"two")])

    async def body(run: Run) -> None:
        await eventually(lambda: len(run.of(PlayEnded)) >= 1)
        first = run.of(PlayEnded)[0].id
        # The agent never acks (a full disk): the same event arrives again, on the same connection.
        await eventually(lambda: len([e for e in run.of(PlayEnded) if e.id == first]) >= 3)
        assert run.agent.connections == 1

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_a_reconnecting_agent_is_told_which_item_is_on_screen(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    build_deployment: Any,
    media: Any,
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setattr(agent_link, "RECONNECT_DELAY", 0.1)
    built = build_deployment(data_dir, [media("image", b"one", seconds=600)])

    async def body(run: Run) -> None:
        await eventually(lambda: run.status().state == "playing")
        await eventually(lambda: len(run.of(PlayStarted)) == 1)
        run.agent.disconnect()
        await eventually(lambda: run.agent.connections == 2)
        await eventually(lambda: len(run.of(PlayStarted)) == 2)
        first, again = run.of(PlayStarted)
        assert again == first  # the same play, not a new one
        assert str(again.item_id) == built.item_ids[0]

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_a_video_that_stops_advancing_stops_the_watchdog(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    build_deployment: Any,
    media: Any,
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setattr(playback, "VIDEO_STALL", 0.5)
    build_deployment(data_dir, [media("video", b"STALL")])

    async def body(run: Run) -> None:
        await eventually(lambda: "WATCHDOG=1" in run.notes)  # on screen: healthy at first
        await asyncio.sleep(1.8)
        run.notes.clear()
        await asyncio.sleep(1.3)
        assert "WATCHDOG=1" not in run.notes

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_a_playing_video_keeps_the_watchdog_going(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    build_deployment: Any,
    media: Any,
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setattr(playback, "VIDEO_STALL", 0.5)
    build_deployment(data_dir, [media("video", LONG_VIDEO)])

    async def body(run: Run) -> None:
        await eventually(lambda: "WATCHDOG=1" in run.notes)
        await asyncio.sleep(1.8)
        run.notes.clear()
        await eventually(lambda: "WATCHDOG=1" in run.notes, timeout=2.0)

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_after_pairing_nothing_from_disk_plays_until_an_activate_succeeds(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    build_deployment: Any,
    media: Any,
) -> None:
    built = build_deployment(data_dir, [media("image", b"one", seconds=600)])
    pairing = ShowPairing(
        display_code="7KQ3-M9XD",
        claim_url="https://app.example.com/devices/claim#code=7KQ3M9XD",
        expires_at=T0 + timedelta(minutes=15),
        network=Network(kind="ethernet", address=None, ssid=None),
        dashboard_hint="app.example.com",
    )

    async def body(run: Run) -> None:
        await eventually(lambda: run.status().state == "playing")
        run.agent.send(encode(pairing))
        await eventually(lambda: run.status().state == "pairing")
        started = len(run.of(PlayStarted))

        # A restarted mpv shows the screen, not the previous organization's content.
        first = run.mpv()
        first.process.kill()
        await eventually(lambda: run.mpv() is not first)
        await asyncio.sleep(0.5)
        assert run.status().state == "pairing"

        # A refused activate does not fall back to `previous` either.
        run.agent.send(encode(Activate(manifest_hash="sha256:" + "cd" * 32)))
        await eventually(lambda: run.of(ActivationFailed))
        await asyncio.sleep(0.3)
        assert run.status().state == "pairing"
        assert len(run.of(PlayStarted)) == started

        run.activate(built)  # a good one plays again
        await eventually(lambda: run.of(Activated))

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_a_fallback_image_that_does_not_open_gives_the_black_screen(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    mpv_commands: Any,
    build_deployment: Any,
    media: Any,
) -> None:
    build_deployment(data_dir, [media("image", b"GONE")], fallback=b"GONE fallback")

    async def body(run: Run) -> None:
        black = str(data_dir / "screens" / "standby.png")
        await eventually(
            lambda: ["loadfile", black, "replace", -1, SCREEN_OPTIONS] in run.commands(mpv_commands)
        )
        # "fallback" with a hash is the fallback image before it fails: wait for the black one.
        await eventually(
            lambda: run.status().state == "fallback" and run.status().manifest_hash is None
        )
        await eventually(lambda: "WATCHDOG=1" in run.notes[-3:], timeout=3.0)

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


class StubMpv:
    """Just enough of mpv to drive `Playback` by hand, recording what it is asked."""

    def __init__(self, survivor: int) -> None:
        self.survivor = survivor
        self.commands: list[list[object]] = []
        self.properties: list[str] = []
        self._ids = iter(range(100, 1000))

    async def command(self, *args: object, timeout: float = 1.0) -> object:
        self.commands.append(list(args))
        return {"playlist_entry_id": next(self._ids)} if args[0] == "loadfile" else None

    async def get_property(self, name: str) -> object:
        self.properties.append(name)
        return {"playlist-count": 1, "playlist/0/id": self.survivor, "playlist-pos": 1}.get(name)


def manual_playback(data_dir: Path, sent: list[Any], stub: StubMpv) -> playback.Playback:
    pb = playback.Playback(
        data_dir=data_dir,
        send=sent.append,
        now=lambda: T0,
        monotonic=lambda: 0.0,
        clock_synced=lambda: True,
    )
    pb._mpv = stub  # type: ignore[assignment]
    return pb


def test_a_switch_tracks_the_entry_that_survives_the_clear(
    data_dir: Path, build_deployment: Any, media: Any
) -> None:
    """The item ended just before `playlist-clear`: mpv had started the next old entry (id 6),
    which is the one the clear keeps. It is the one to remove, and the whole `playlist`
    property (too big for a large deployment) is never read."""
    from signora_renderer.playlist import read_deployment

    build_deployment(data_dir, [media("image", b"a"), media("image", b"b")])
    old = read_deployment(data_dir, "active")
    new = build_deployment(data_dir, [media("image", b"c")])
    sent: list[Any] = []
    stub = StubMpv(survivor=6)
    pb = manual_playback(data_dir, sent, stub)
    pb.mode = "items"
    pb._current = old
    pb._entries = {
        5: playback._Entry(old, old.manifest.items[0], "a"),
        6: playback._Entry(old, old.manifest.items[1], "b"),
    }

    async def scenario() -> None:
        await pb.activate(new.hash)
        assert pb._stale == 6 and set(pb._entries) == {6, 100}
        await pb.on_event(
            playback.Event("end-file", {"playlist_entry_id": 6, "reason": "eof"}, T0, 0)
        )
        assert ["playlist-remove", 0] in stub.commands

    asyncio.run(scenario())
    assert "playlist" not in stub.properties


def test_activate_of_the_deployment_on_screen_is_answered_between_items(
    data_dir: Path, build_deployment: Any, media: Any
) -> None:
    from signora_renderer.playlist import read_deployment

    built = build_deployment(data_dir, [media("image", b"a")])
    sent: list[Any] = []
    stub = StubMpv(survivor=1)
    pb = manual_playback(data_dir, sent, stub)
    pb.mode = "items"
    pb._current = read_deployment(data_dir, "active")  # between two items: nothing is playing

    asyncio.run(pb.activate(built.hash))
    assert sent == [Activated(manifest_hash=built.hash)]
    assert stub.commands == []


def test_items_that_load_and_then_fail_are_not_good_and_never_activate(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    build_deployment: Any,
    media: Any,
) -> None:
    """mpv sends `file-loaded` for a corrupt file and its error right behind it (issue #176)."""
    old = build_deployment(data_dir, [media("video", b"2")])
    bad = [media("image", b"SLOWBAD 0"), media("image", b"SLOWBAD 0 again")]

    async def body(run: Run) -> None:
        await eventually(lambda: run.status().state == "playing")
        broken = build_deployment(data_dir, bad)
        run.activate(broken)
        await eventually(lambda: run.of(ActivationFailed))
        assert run.of(ActivationFailed) == [
            ActivationFailed(manifest_hash=broken.hash, reason="all_items_failed")
        ]
        assert not run.of(Activated)
        assert {e.code for e in run.of(ItemError)} == {"decode_failed"}  # never suspect_file
        await eventually(lambda: run.status().manifest_hash == old.hash)

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_a_current_deployment_whose_items_load_and_then_fail_shows_the_fallback(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    build_deployment: Any,
    media: Any,
) -> None:
    build_deployment(data_dir, [media("image", b"SLOWBAD 0"), media("video", b"SLOWBAD 0 v")])

    async def body(run: Run) -> None:
        await eventually(lambda: run.status().state == "fallback")
        assert {e.code for e in run.of(ItemError)} == {"decode_failed"}
        assert not run.of(Activated)
        assert "playing" not in {s.state for s in run.of(Status)}

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_the_watchdog_is_fed_while_a_corrupt_video_takes_seconds_to_fail(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    build_deployment: Any,
    media: Any,
) -> None:
    build_deployment(data_dir, [media("video", b"SLOWBAD 80")], fallback=None)  # 4 s of fake time

    async def body(run: Run) -> None:
        await eventually(lambda: run.of(PlayStarted))
        run.notes.clear()
        await asyncio.sleep(2.5)
        assert run.notes.count("WATCHDOG=1") >= 2  # mpv answers: it is loading, not hung
        assert not run.of(ItemError)
        await eventually(lambda: run.status().state == "fallback", timeout=4.0)

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_an_item_that_never_comes_on_screen_fails_after_the_load_timeout(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    build_deployment: Any,
    media: Any,
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setattr(playback, "ITEM_LOAD_TIMEOUT", 2.5)
    build_deployment(data_dir, [media("video", b"HANG")], fallback=None)

    async def body(run: Run) -> None:
        await eventually(lambda: run.of(PlayStarted))
        run.notes.clear()
        await eventually(lambda: "WATCHDOG=1" in run.notes, timeout=1.5)  # within the timeout
        await eventually(lambda: run.of(ItemError), timeout=3.0)
        assert run.of(ItemError)[0].detail == "load timeout"
        assert run.of(ItemError)[0].code == "decode_failed"
        await eventually(lambda: run.status().state == "fallback")
        assert not run.of(Activated)
        # The standby screen is up and healthy again (no kill loop).
        run.notes.clear()
        await eventually(lambda: "WATCHDOG=1" in run.notes, timeout=3.0)

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_an_item_that_hangs_among_others_is_skipped(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    mpv_commands: Any,
    build_deployment: Any,
    media: Any,
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setattr(playback, "ITEM_LOAD_TIMEOUT", 1.0)
    build_deployment(data_dir, [media("video", b"HANG"), media("image", b"fine")])

    async def body(run: Run) -> None:
        await eventually(lambda: ["playlist-next"] in run.commands(mpv_commands), timeout=3.0)
        await eventually(lambda: run.status().state == "playing")
        assert run.status().state != "fallback"

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_a_failed_time_pos_poll_does_not_restart_the_deployment(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    mpv_commands: Any,
    build_deployment: Any,
    media: Any,
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    built = build_deployment(data_dir, [media("video", LONG_VIDEO)])
    failures = [TimeoutError(), MpvError("property unavailable")]
    original = Mpv.get_property

    async def flaky(self: Mpv, name: str) -> Any:
        if name == "time-pos" and failures:
            raise failures.pop(0)
        return await original(self, name)

    monkeypatch.setattr(Mpv, "get_property", flaky)

    async def body(run: Run) -> None:
        await eventually(lambda: run.status().state == "playing")
        assert not failures
        loads = [c for c in run.commands(mpv_commands) if c[0] == "loadfile"]
        assert len(loads) == 1  # not started again from item 0
        assert run.status().manifest_hash == built.hash

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_the_loop_does_not_spin_when_the_time_pos_poll_keeps_failing(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    build_deployment: Any,
    media: Any,
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setattr(playback, "ITEM_LOAD_TIMEOUT", 1.5)
    build_deployment(data_dir, [media("video", LONG_VIDEO)], fallback=None)
    original = Mpv.get_property
    polls: list[float] = []

    async def gone(self: Mpv, name: str) -> Any:
        if name == "time-pos" and self.process.returncode is None and self.on_event is not None:
            polls.append(asyncio.get_running_loop().time())
            raise MpvError("mpv is gone")
        return await original(self, name)

    monkeypatch.setattr(Mpv, "get_property", gone)

    async def body(run: Run) -> None:
        await eventually(lambda: run.of(ItemError), timeout=4.0)  # the loop went on to the timeout
        assert run.of(ItemError)[0].detail == "load timeout"
        assert len(polls) < 20  # polled every VIDEO_POLL, not in a busy loop

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def test_a_hung_entry_of_the_outgoing_deployment_does_not_block_the_queued_one(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    build_deployment: Any,
    media: Any,
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setattr(playback, "ITEM_LOAD_TIMEOUT", 1.0)
    build_deployment(data_dir, [media("image", b"fine", seconds=1), media("video", b"HANG")])

    async def body(run: Run) -> None:
        await eventually(lambda: len(run.of(PlayStarted)) >= 2)  # the hanging entry is next
        new = build_deployment(data_dir, [media("image", b"new one")])
        run.activate(new)
        await eventually(lambda: run.of(Activated), timeout=4.0)
        assert run.of(Activated)[0].manifest_hash == new.hash

    run_controller(data_dir, fake_mpv_args, fake_agent, body)


def _seeks(run: Run, mpv_commands: Any) -> int:
    return sum(1 for c in run.commands(mpv_commands) if c == ["seek", 0, "absolute"])


def test_an_image_item_is_redrawn_once_and_a_video_is_not(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    mpv_commands: Any,
    build_deployment: Any,
    media: Any,
) -> None:
    """#177: a still image is not presented on KMS/DRM until mpv draws again."""
    build_deployment(data_dir, [media("image", b"one", seconds=600)])

    async def body(run: Run) -> None:
        await eventually(lambda: _seeks(run, mpv_commands) == 1)
        await asyncio.sleep(0.3)  # the seek's own playback-restart sends no second one
        assert _seeks(run, mpv_commands) == 1
        assert run.status().state == "playing"

    run_controller(data_dir, fake_mpv_args, fake_agent, body)

    video_dir = data_dir.parent / (data_dir.name + "-video")
    video_dir.mkdir()
    build_deployment(video_dir, [media("video", LONG_VIDEO)])

    async def video_body(run: Run) -> None:
        await eventually(lambda: run.status().state == "playing")
        await asyncio.sleep(0.3)
        assert _seeks(run, mpv_commands) == 0

    run_controller(video_dir, fake_mpv_args, fake_agent, video_body)


def test_the_fallback_image_is_redrawn_once(
    data_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    mpv_commands: Any,
    build_deployment: Any,
    media: Any,
) -> None:
    build_deployment(data_dir, [media("image", b"GONE")])

    async def body(run: Run) -> None:
        await eventually(lambda: run.status().state == "fallback")
        await eventually(lambda: _seeks(run, mpv_commands) == 1)
        await asyncio.sleep(0.3)
        assert _seeks(run, mpv_commands) == 1

    run_controller(data_dir, fake_mpv_args, fake_agent, body)
