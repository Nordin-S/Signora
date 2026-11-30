import asyncio
import io
import os
from collections.abc import Awaitable, Callable
from datetime import UTC, datetime, timedelta
from pathlib import Path
from typing import Any

import pytest
from PIL import Image

from signora_common.ipc import (
    Activate,
    ActivationFailed,
    Hello,
    Network,
    ShowBlack,
    ShowIdle,
    ShowPairing,
    ShowPairingUnavailable,
    Status,
    encode,
)
from signora_renderer import health, screens
from signora_renderer.agent_link import AgentLink
from signora_renderer.main import SCREEN_OPTIONS, Controller, Fatal, main
from signora_renderer.mpv import Mpv

T0 = datetime(2026, 11, 20, 10, 0, 0, tzinfo=UTC)
ETHERNET = Network(kind="ethernet", address="10.0.0.12", ssid=None)
PAIRING = ShowPairing(
    display_code="7KQ3-M9XD",
    claim_url="https://app.example.com/devices/claim#code=7KQ3M9XD",
    expires_at=T0 + timedelta(minutes=15),
    network=Network(kind="ethernet", address="10.0.0.12", ssid=None),
    dashboard_hint="app.example.com",
)
IDLE = ShowIdle(device_name="Lobby TV", rotation=90, network=ETHERNET)


class Run:
    """A controller on the fake mpv, connected to a fake agent, with a settable clock."""

    def __init__(self, run_dir: Path, controller: Controller, agent: Any, notes: list[str]):
        self.run_dir = run_dir
        self.screens = run_dir / "screens"
        self.mpv_socket = run_dir / "mpv.sock"
        self.controller = controller
        self.agent = agent
        self.notes = notes
        self.now = T0

    def statuses(self) -> list[Status]:
        return [m for m in self.agent.received if isinstance(m, Status)]

    def mpv(self) -> Mpv:
        mpv = self.controller._mpv
        assert mpv is not None
        return mpv


def run_controller(
    run_dir: Path,
    fake_mpv_args: Callable[[Path], list[str]],
    fake_agent: Any,
    body: Callable[[Run], Awaitable[None]],
    start_mpv: Callable[[Callable[[], Awaitable[Mpv]]], Callable[[], Awaitable[Mpv]]] | None = None,
) -> None:
    """`start_mpv`, when given, wraps the function that starts the fake mpv."""

    async def scenario() -> None:
        socket = run_dir / "mpv.sock"
        notes: list[str] = []
        clock: list[Run] = []

        def start() -> Awaitable[Mpv]:
            return Mpv.start(fake_mpv_args(socket), socket)

        controller = Controller(
            data_dir=run_dir,
            start_mpv=start_mpv(start) if start_mpv else start,
            link=AgentLink(run_dir / "agent.sock"),
            notify=notes.append,
            hostname="signora-3fa9c1",
            version="1.0.0",
            now=lambda: clock[0].now,
        )
        async with fake_agent(run_dir / "agent.sock") as agent:
            run = Run(run_dir, controller, agent, notes)
            clock.append(run)
            task = asyncio.create_task(controller.run())
            try:
                await body(run)
            finally:
                mpv = controller._mpv
                task.cancel()
                await asyncio.gather(task, return_exceptions=True)
                assert mpv is not None and mpv.process.returncode is not None  # mpv stopped

    asyncio.run(scenario())


def loads(mpv_commands: Callable[[Path], list[list[object]]], run: Run, name: str) -> int:
    path = str(run.screens / f"{name}.png")
    return sum(
        1
        for c in mpv_commands(run.mpv_socket)
        if c == ["loadfile", path, "replace", -1, SCREEN_OPTIONS]
    )


def test_starts_on_black_and_reports_to_systemd_and_the_agent(
    run_dir: Path, fake_mpv_args: Any, fake_agent: Any, eventually: Any, mpv_commands: Any
) -> None:
    async def body(run: Run) -> None:
        await eventually(lambda: "WATCHDOG=1" in run.notes)
        assert run.notes[0] == "READY=1"
        assert loads(mpv_commands, run, "standby") == 1
        await eventually(lambda: any(s.display.connected for s in run.statuses()))
        hello = run.agent.received[0]
        assert hello == Hello(renderer_version="1.0.0", mpv_version="0.40.0", pid=os.getpid())
        assert {s.state for s in run.statuses()} == {"black"}
        assert run.statuses()[-1].display.width == 1920

    run_controller(run_dir, fake_mpv_args, fake_agent, body)


def seeks(mpv_commands: Any, run: Run) -> int:
    return sum(1 for c in mpv_commands(run.mpv_socket) if c == ["seek", 0, "absolute"])


def test_each_screen_load_is_redrawn_once_after_its_playback_restart(
    run_dir: Path, fake_mpv_args: Any, fake_agent: Any, eventually: Any, mpv_commands: Any
) -> None:
    """#177: on KMS/DRM mpv shows a still image one image late until it draws again."""

    async def body(run: Run) -> None:
        await eventually(lambda: seeks(mpv_commands, run) == 1)  # standby
        await asyncio.sleep(0.3)  # the seek's own playback-restart must not send another
        assert seeks(mpv_commands, run) == 1
        run.agent.send(encode(PAIRING))
        await eventually(lambda: loads(mpv_commands, run, "pairing") == 1)
        await eventually(lambda: seeks(mpv_commands, run) == 2)
        await asyncio.sleep(0.3)
        assert seeks(mpv_commands, run) == 2
        commands = mpv_commands(run.mpv_socket)
        assert commands.index(["seek", 0, "absolute"]) < commands.index(
            ["loadfile", str(run.screens / "pairing.png"), "replace", -1, SCREEN_OPTIONS]
        )  # the first seek belongs to standby

    run_controller(run_dir, fake_mpv_args, fake_agent, body)


def test_pairing_screen_is_rendered_once_and_updated_each_minute(
    run_dir: Path, fake_mpv_args: Any, fake_agent: Any, eventually: Any, mpv_commands: Any
) -> None:
    async def body(run: Run) -> None:
        await eventually(lambda: run.agent.connections == 1 and run.agent.received)
        run.agent.send(encode(PAIRING))
        await eventually(lambda: loads(mpv_commands, run, "pairing") == 1)
        await eventually(lambda: run.statuses()[-1].state == "pairing")
        first = (run.screens / "pairing.png").read_bytes()

        # The same request, and ticks within the same minute, change nothing on screen.
        run.agent.send(encode(PAIRING))
        run.now = T0 + timedelta(seconds=30)
        await asyncio.sleep(1.3)
        assert loads(mpv_commands, run, "pairing") == 1

        # The countdown moves to the next minute: rendered again and reloaded.
        run.now = T0 + timedelta(minutes=1, seconds=1)
        await eventually(lambda: loads(mpv_commands, run, "pairing") == 2)
        assert (run.screens / "pairing.png").read_bytes() != first

        # A new code replaces the screen at once.
        renewed = PAIRING.model_copy(update={"display_code": "8ABC-DEFG"})
        run.agent.send(encode(renewed))
        await eventually(lambda: loads(mpv_commands, run, "pairing") == 3)

    run_controller(run_dir, fake_mpv_args, fake_agent, body)


def test_pairing_unavailable_screen_replaces_the_code(
    run_dir: Path, fake_mpv_args: Any, fake_agent: Any, eventually: Any, mpv_commands: Any
) -> None:
    async def body(run: Run) -> None:
        await eventually(lambda: run.agent.received)
        run.agent.send(encode(PAIRING))
        await eventually(lambda: loads(mpv_commands, run, "pairing") == 1)
        code = (run.screens / "pairing.png").read_bytes()

        unavailable = ShowPairingUnavailable(retry_at=T0 + timedelta(minutes=5), network=ETHERNET)
        run.agent.send(encode(unavailable))
        await eventually(lambda: loads(mpv_commands, run, "pairing") == 2)
        assert (run.screens / "pairing.png").read_bytes() != code
        await eventually(lambda: run.statuses()[-1].state == "pairing")

        # The retry countdown moves on with the minute.
        run.now = T0 + timedelta(minutes=1, seconds=1)
        await eventually(lambda: loads(mpv_commands, run, "pairing") == 3)

    run_controller(run_dir, fake_mpv_args, fake_agent, body)


def test_idle_screen_is_drawn_rotated(
    run_dir: Path, fake_mpv_args: Any, fake_agent: Any, eventually: Any, mpv_commands: Any
) -> None:
    async def body(run: Run) -> None:
        await eventually(lambda: run.agent.received)
        run.agent.send(encode(IDLE))
        await eventually(lambda: loads(mpv_commands, run, "idle") == 1)
        assert Image.open(run.screens / "idle.png").size == (1920, 1080)
        await eventually(lambda: run.statuses()[-1].state == "idle")

        # Back to black (wipe), then idle again: the PNG is reused, only reloaded.
        run.agent.send(encode(ShowBlack()))
        await eventually(lambda: loads(mpv_commands, run, "standby") == 2)
        written = (run.screens / "idle.png").stat().st_mtime_ns
        run.agent.send(encode(IDLE))
        await eventually(lambda: loads(mpv_commands, run, "idle") == 2)
        assert (run.screens / "idle.png").stat().st_mtime_ns == written

    run_controller(run_dir, fake_mpv_args, fake_agent, body)


def test_standby_screen_follows_the_rotation_of_the_last_idle(
    run_dir: Path, fake_mpv_args: Any, fake_agent: Any, eventually: Any, mpv_commands: Any
) -> None:
    async def body(run: Run) -> None:
        await eventually(lambda: run.agent.received)
        await eventually(lambda: loads(mpv_commands, run, "standby") == 1)
        landscape = (run.screens / "standby.png").read_bytes()
        assert Image.open(run.screens / "standby.png").size == (1920, 1080)

        run.agent.send(encode(IDLE.model_copy(update={"rotation": 270})))
        await eventually(lambda: loads(mpv_commands, run, "idle") == 1)
        run.agent.send(encode(ShowBlack()))
        await eventually(lambda: loads(mpv_commands, run, "standby") == 2)
        rotated = (run.screens / "standby.png").read_bytes()
        assert rotated != landscape
        assert (
            Image.open(io.BytesIO(rotated)).tobytes() == screens.render_standby(270).image.tobytes()
        )
        await eventually(lambda: run.statuses()[-1].state == "black")

        # A new pairing starts over: standby is landscape again.
        run.agent.send(encode(PAIRING))
        await eventually(lambda: loads(mpv_commands, run, "pairing") == 1)
        run.agent.send(encode(ShowBlack()))
        await eventually(lambda: loads(mpv_commands, run, "standby") == 3)
        assert (run.screens / "standby.png").read_bytes() == landscape

    run_controller(run_dir, fake_mpv_args, fake_agent, body)


def test_respawns_mpv_at_once_and_restores_the_screen(
    run_dir: Path, fake_mpv_args: Any, fake_agent: Any, eventually: Any, mpv_commands: Any
) -> None:
    async def body(run: Run) -> None:
        await eventually(lambda: run.agent.received)
        run.agent.send(encode(IDLE))
        await eventually(lambda: loads(mpv_commands, run, "idle") == 1)
        first = run.mpv()

        first.process.kill()
        loop = asyncio.get_running_loop()
        killed = loop.time()
        await eventually(lambda: loads(mpv_commands, run, "idle") == 2, timeout=1.0)
        assert loop.time() - killed < 1.0
        assert run.mpv() is not first
        watchdogs = run.notes.count("WATCHDOG=1")
        await eventually(lambda: run.notes.count("WATCHDOG=1") > watchdogs)

    run_controller(run_dir, fake_mpv_args, fake_agent, body)


def test_no_watchdog_while_the_screen_is_not_up(
    run_dir: Path, fake_mpv_args: Any, fake_agent: Any, eventually: Any
) -> None:
    async def body(run: Run) -> None:
        await eventually(lambda: "WATCHDOG=1" in run.notes)
        # Something else replaced the screen in mpv: health no longer holds.
        await run.mpv().command("loadfile", "/elsewhere.png", "replace")
        run.notes.clear()
        await asyncio.sleep(1.3)
        assert "WATCHDOG=1" not in run.notes

    run_controller(run_dir, fake_mpv_args, fake_agent, body)


def test_activate_without_a_deployment_fails_and_leaves_the_screen(
    run_dir: Path, fake_mpv_args: Any, fake_agent: Any, eventually: Any, mpv_commands: Any
) -> None:
    async def body(run: Run) -> None:
        await eventually(lambda: run.agent.received)
        manifest_hash = "sha256:" + "ab" * 32
        run.agent.send(encode(Activate(manifest_hash=manifest_hash)))
        run.agent.send(encode(IDLE))
        await eventually(lambda: loads(mpv_commands, run, "idle") == 1)
        failed = [m for m in run.agent.received if isinstance(m, ActivationFailed)]
        assert [(m.manifest_hash, m.reason) for m in failed] == [
            (manifest_hash, "active_unreadable")
        ]

    run_controller(run_dir, fake_mpv_args, fake_agent, body)


def test_a_screen_that_cannot_be_shown_is_not_reported_and_stops_the_watchdog(
    run_dir: Path,
    fake_mpv_args: Any,
    fake_agent: Any,
    eventually: Any,
    mpv_commands: Any,
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setattr(health, "STALE_GRACE", 1.0)

    async def body(run: Run) -> None:
        await eventually(lambda: "WATCHDOG=1" in run.notes)
        (run.screens / "idle.png").mkdir()  # the PNG cannot be written (like ENOSPC)
        run.agent.send(encode(IDLE))
        await asyncio.sleep(2.5)  # past the 1 s grace
        # Black is still on screen and says so; past the grace, systemd gets no ping.
        assert loads(mpv_commands, run, "idle") == 0
        assert {s.state for s in run.statuses()} == {"black"}
        notes = len(run.notes)
        await asyncio.sleep(1.2)
        assert "WATCHDOG=1" not in run.notes[notes:]

        # Once it can be shown, it is, and the watchdog resumes.
        (run.screens / "idle.png").rmdir()
        await eventually(lambda: loads(mpv_commands, run, "idle") == 1)
        await eventually(lambda: run.statuses()[-1].state == "idle")
        await eventually(lambda: "WATCHDOG=1" in run.notes[notes:])

    run_controller(run_dir, fake_mpv_args, fake_agent, body)


def test_respawn_retries_while_mpv_fails_to_start(
    run_dir: Path, fake_mpv_args: Any, fake_agent: Any, eventually: Any, mpv_commands: Any
) -> None:
    calls: list[int] = []

    def flaky(start: Callable[[], Awaitable[Mpv]]) -> Callable[[], Awaitable[Mpv]]:
        async def attempt() -> Mpv:
            calls.append(1)
            if len(calls) in (2, 3):  # the first respawns fail
                raise FileNotFoundError(2, "No such file or directory", "mpv")
            return await start()

        return attempt

    async def body(run: Run) -> None:
        await eventually(lambda: loads(mpv_commands, run, "standby") == 1)
        run.mpv().process.kill()
        await eventually(lambda: loads(mpv_commands, run, "standby") == 2)
        assert len(calls) == 4

    run_controller(run_dir, fake_mpv_args, fake_agent, body, start_mpv=flaky)


def test_a_link_that_stops_stops_the_renderer(run_dir: Path, fake_mpv_args: Any) -> None:
    class BrokenLink(AgentLink):
        async def run(self, on_message: Any, greeting: Any) -> Any:  # type: ignore[override]
            raise RuntimeError("bug")

    async def scenario() -> None:
        socket = run_dir / "mpv.sock"
        controller = Controller(
            data_dir=run_dir,
            start_mpv=lambda: Mpv.start(fake_mpv_args(socket), socket),
            link=BrokenLink(run_dir / "agent.sock"),
            notify=lambda _: None,
            hostname="signora-3fa9c1",
            version="1.0.0",
        )
        with pytest.raises(Fatal, match="agent link"):
            await asyncio.wait_for(controller.run(), 3)
        assert controller._mpv is not None and controller._mpv.process.returncode is not None

    asyncio.run(scenario())


def test_missing_mpv_is_one_clear_error(
    run_dir: Path, monkeypatch: pytest.MonkeyPatch, caplog: pytest.LogCaptureFixture
) -> None:
    monkeypatch.setenv("PATH", str(run_dir))  # no mpv there

    with pytest.raises(SystemExit) as exit:
        main(["--windowed", "--data-dir", str(run_dir), "--run-dir", str(run_dir / "run")])

    assert exit.value.code == 1
    assert "mpv" in caplog.text and "Traceback" not in caplog.text
