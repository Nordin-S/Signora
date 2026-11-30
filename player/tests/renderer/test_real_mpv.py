"""Corrupt files against the real mpv (player-spec.md §7.3; issue #176).

The fake mpv cannot tell what a real one does with a corrupt file: mpv sends `file-loaded` for a
corrupt image and its `end-file` error right behind it, and goes idle once every entry failed.
These tests run the controller on the installed `mpv` (headless: `--vo=null --ao=null`) and a
file whose first 64 KiB are random bytes. They skip when `mpv` (or, for videos, `ffmpeg`) is not
on the PATH."""

import asyncio
import io
import os
import shutil
import subprocess
from collections.abc import Awaitable, Callable
from datetime import UTC, datetime, timedelta
from pathlib import Path
from typing import Any

import pytest
from PIL import Image

from signora_common.ipc import (
    Activate,
    Activated,
    ActivationFailed,
    Display,
    ItemError,
    Network,
    PlayStarted,
    ShowIdle,
    ShowPairing,
    Status,
    encode,
)
from signora_renderer import playback
from signora_renderer.agent_link import AgentLink
from signora_renderer.main import Controller
from signora_renderer.mpv import SCRIPT_OPTIONS, Mpv, arguments, supported

pytestmark = pytest.mark.skipif(shutil.which("mpv") is None, reason="mpv is not installed")

_NO_DISPLAY = Display(connected=False, width=None, height=None, refresh_hz=None)


@pytest.fixture(autouse=True)
def settle(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(playback, "IMAGE_SETTLE", 0.3)


def jpeg() -> bytes:
    out = io.BytesIO()
    Image.effect_noise((160, 90), 80).convert("RGB").save(out, "JPEG")
    return out.getvalue()


@pytest.fixture(scope="session")
def mp4(tmp_path_factory: pytest.TempPathFactory) -> bytes:
    if shutil.which("ffmpeg") is None:
        pytest.skip("ffmpeg is not installed")
    path = tmp_path_factory.mktemp("video") / "good.mp4"
    subprocess.run(
        [
            *("ffmpeg", "-v", "error", "-f", "lavfi", "-i", "testsrc2=s=320x180:r=30:d=3"),
            *("-pix_fmt", "yuv420p", "-c:v", "libx264", str(path)),
        ],
        check=True,
    )
    return path.read_bytes()


def corrupt(content: bytes) -> bytes:
    """What overwriting the first 64 KiB of the file with random bytes leaves."""
    return os.urandom(min(65536, len(content))) + content[65536:]


class Run:
    def __init__(self, controller: Controller, agent: Any):
        self.controller = controller
        self.agent = agent

    def of(self, kind: type[Any]) -> list[Any]:
        return [m for m in list(self.agent.received) if isinstance(m, kind)]

    def status(self) -> Status:
        statuses = self.of(Status)
        if statuses:
            return statuses[-1]
        return Status(state="black", manifest_hash=None, item_id=None, display=_NO_DISPLAY)

    def states(self) -> set[str]:
        return {s.state for s in self.of(Status)}


def run_controller(
    data_dir: Path, fake_agent: Any, body: Callable[[Run], Awaitable[None]]
) -> list[str]:
    """Runs `body` with a controller on the real mpv; returns what it told systemd."""
    notes: list[str] = []

    async def scenario() -> None:
        socket = data_dir / "mpv.sock"
        args = [*arguments(socket, None, supported(SCRIPT_OPTIONS)), "--vo=null", "--ao=null"]
        controller = Controller(
            data_dir=data_dir,
            start_mpv=lambda: Mpv.start(args, socket),
            link=AgentLink(data_dir / "agent.sock"),
            notify=notes.append,
            hostname="signora-3fa9c1",
            version="1.0.0",
        )
        async with fake_agent(data_dir / "agent.sock") as agent:
            task = asyncio.create_task(controller.run())
            try:
                await body(Run(controller, agent))
            finally:
                task.cancel()
                await asyncio.gather(task, return_exceptions=True)

    asyncio.run(scenario())
    return notes


@pytest.fixture
def data_dir(run_dir: Path) -> Path:
    return run_dir


@pytest.mark.parametrize("kind", ["image", "video"])
@pytest.mark.parametrize("count", [1, 2])
def test_a_current_deployment_of_corrupt_files_ends_on_the_standby_screen(
    kind: str,
    count: int,
    data_dir: Path,
    fake_agent: Any,
    eventually: Any,
    build_deployment: Any,
    media: Any,
    mp4: bytes,
) -> None:
    good = jpeg() if kind == "image" else mp4
    bad = [media(kind, corrupt(good + bytes([i]))) for i in range(count)]
    build_deployment(data_dir, bad, fallback=None)

    async def body(run: Run) -> None:
        await eventually(lambda: run.status().state == "fallback", timeout=8.0)
        assert run.status().manifest_hash is None
        await eventually(lambda: len(run.of(ItemError)) >= count)
        assert {e.code for e in run.of(ItemError)} <= {"open_failed", "decode_failed"}
        assert not run.of(Activated)
        assert "playing" not in run.states()
        await asyncio.sleep(1.5)  # it stays there: no loop of restarts or retries
        assert run.status().state == "fallback"

    notes = run_controller(data_dir, fake_agent, body)
    assert "WATCHDOG=1" in notes[-3:]  # mpv shows the standby screen and is healthy


def test_a_current_deployment_of_corrupt_files_shows_the_fallback_image(
    data_dir: Path, fake_agent: Any, eventually: Any, build_deployment: Any, media: Any
) -> None:
    built = build_deployment(
        data_dir,
        [media("image", corrupt(jpeg())), media("image", corrupt(jpeg() + b"1"))],
        fallback=jpeg(),
    )

    async def body(run: Run) -> None:
        await eventually(lambda: run.status().state == "fallback", timeout=8.0)
        assert run.status().manifest_hash == built.hash
        mpv = run.controller._mpv
        assert mpv is not None
        await eventually(lambda: run.controller._playback.mode == "fallback_image")
        assert await mpv.get_property("path") == str(built.fallback)
        assert not run.of(Activated)

    run_controller(data_dir, fake_agent, body)


@pytest.mark.parametrize("kind", ["image", "video"])
@pytest.mark.parametrize("count", [1, 2])
def test_a_pending_deployment_of_corrupt_files_fails_and_the_old_one_plays_on(
    kind: str,
    count: int,
    data_dir: Path,
    fake_agent: Any,
    eventually: Any,
    build_deployment: Any,
    media: Any,
    mp4: bytes,
) -> None:
    old = build_deployment(data_dir, [media("image", jpeg(), seconds=1)])
    good = jpeg() if kind == "image" else mp4

    async def body(run: Run) -> None:
        await eventually(lambda: run.status().state == "playing", timeout=5.0)
        broken = build_deployment(
            data_dir, [media(kind, corrupt(good + bytes([i]))) for i in range(count)]
        )
        run.agent.send(encode(Activate(manifest_hash=broken.hash)))
        await eventually(lambda: run.of(ActivationFailed), timeout=8.0)
        assert run.of(ActivationFailed) == [
            ActivationFailed(manifest_hash=broken.hash, reason="all_items_failed")
        ]
        assert not run.of(Activated)
        assert "suspect_file" not in {e.code for e in run.of(ItemError)}
        started = len(run.of(PlayStarted))
        await eventually(lambda: len(run.of(PlayStarted)) > started, timeout=5.0)
        await eventually(lambda: run.status().manifest_hash == old.hash, timeout=5.0)
        assert run.status().state == "playing"

    run_controller(data_dir, fake_agent, body)


def test_a_corrupt_item_among_good_ones_is_skipped_on_every_pass(
    data_dir: Path, fake_agent: Any, eventually: Any, build_deployment: Any, media: Any
) -> None:
    build_deployment(
        data_dir,
        [media("image", jpeg(), seconds=1), media("image", corrupt(jpeg()), seconds=1)],
    )

    async def body(run: Run) -> None:
        await eventually(lambda: len(run.of(ItemError)) >= 2, timeout=8.0)
        assert run.status().state == "playing"
        assert "fallback" not in run.states()
        assert {e.code for e in run.of(ItemError)} <= {"open_failed", "decode_failed"}

    run_controller(data_dir, fake_agent, body)


def test_mpv_starts_with_the_builtin_scripts_switched_off(
    data_dir: Path, fake_agent: Any, eventually: Any
) -> None:
    kept = supported(SCRIPT_OPTIONS)
    assert "--osc=no" in kept

    async def body(run: Run) -> None:
        await eventually(lambda: run.controller._mpv is not None)
        mpv = run.controller._mpv
        assert mpv is not None
        assert await mpv.get_property("mpv-version")

    run_controller(data_dir, fake_agent, body)


async def shown_matches(run: Run, png: Path, shot: Path) -> bool:
    """Whether the frame mpv shows (a screenshot of the video) is the PNG's picture."""
    mpv = run.controller._mpv
    assert mpv is not None
    shot.unlink(missing_ok=True)
    await mpv.command("screenshot-to-file", str(shot), "video", timeout=5.0)
    with Image.open(png) as expected, Image.open(shot) as actual:
        return expected.convert("RGB").tobytes() == actual.convert("RGB").tobytes()


def idle(rotation: int, name: str = "Lobby TV") -> Any:
    network = Network(kind="ethernet", address=None, ssid=None)
    return ShowIdle(device_name=name, rotation=rotation, network=network)


def pairing(code: str) -> Any:
    return ShowPairing(
        display_code=code,
        claim_url="https://app.example.com/devices/claim#code=" + code.replace("-", ""),
        expires_at=datetime.now(UTC) + timedelta(minutes=15),
        network=Network(kind="ethernet", address="10.0.0.12", ssid=None),
        dashboard_hint="app.example.com",
    )


async def show(run: Run, message: Any, name: str, previous: bytes | None, eventually: Any) -> None:
    """Sends a screen message and waits until its PNG was written anew and loaded."""
    await eventually(lambda: run.agent.received)  # the renderer connected
    png = run.controller._screens / f"{name}.png"
    run.agent.send(encode(message))
    await eventually(
        lambda: (
            png.exists()
            and png.read_bytes() != previous
            and run.controller._loaded == png
            and run.controller._shown is not None
        )
    )
    await asyncio.sleep(0.4)  # mpv shows the frame


def test_a_screen_rewritten_under_the_same_name_reaches_the_screen(
    data_dir: Path, fake_agent: Any, eventually: Any, tmp_path: Path
) -> None:
    """#177: mpv had opened the old file again for the next pass; the reload showed it."""

    async def body(run: Run) -> None:
        shot = tmp_path / "shot.png"
        png = run.controller._screens / "idle.png"
        await show(run, idle(0), "idle", None, eventually)
        assert await shown_matches(run, png, shot)
        for rotation, name in [(270, "Lobby TV"), (270, "Lobby TV 2"), (0, "Lobby TV 2")]:
            before = png.read_bytes()
            await show(run, idle(rotation, name), "idle", before, eventually)
            assert await shown_matches(run, png, shot), (rotation, name)

    run_controller(data_dir, fake_agent, body)


def test_a_new_pairing_code_reaches_the_screen(
    data_dir: Path, fake_agent: Any, eventually: Any, tmp_path: Path
) -> None:
    async def body(run: Run) -> None:
        shot = tmp_path / "shot.png"
        png = run.controller._screens / "pairing.png"
        await show(run, pairing("7KQ3-M9XD"), "pairing", None, eventually)
        assert await shown_matches(run, png, shot)
        for code in ("4HW8-RT2N", "9CDE-5FGH"):
            before = png.read_bytes()
            await show(run, pairing(code), "pairing", before, eventually)
            assert await shown_matches(run, png, shot), code

    run_controller(data_dir, fake_agent, body)


def test_screen_content_screen_shows_each_in_turn(
    data_dir: Path,
    fake_agent: Any,
    eventually: Any,
    build_deployment: Any,
    media: Any,
    tmp_path: Path,
) -> None:
    async def body(run: Run) -> None:
        shot = tmp_path / "shot.png"
        png = run.controller._screens / "pairing.png"
        await show(run, pairing("7KQ3-M9XD"), "pairing", None, eventually)
        assert await shown_matches(run, png, shot)
        built = build_deployment(data_dir, [media("image", jpeg(), seconds=30)], fallback=None)
        run.agent.send(encode(Activate(manifest_hash=built.hash)))
        await eventually(lambda: run.status().state == "playing", timeout=5.0)
        assert not await shown_matches(run, png, shot)  # not the pairing screen any more
        with Image.open(shot) as frame:
            assert frame.size == (160, 90)  # the JPEG item
        # The device is wiped: a new pairing code on the same screen name.
        before = png.read_bytes()
        await show(run, pairing("4HW8-RT2N"), "pairing", before, eventually)
        assert await shown_matches(run, png, shot)

    run_controller(data_dir, fake_agent, body)


def test_a_quick_standby_to_idle_switch_shows_idle(
    data_dir: Path, fake_agent: Any, eventually: Any, tmp_path: Path
) -> None:
    async def body(run: Run) -> None:
        shot = tmp_path / "shot.png"
        await show(run, idle(0), "idle", None, eventually)
        assert await shown_matches(run, run.controller._screens / "idle.png", shot)

    run_controller(data_dir, fake_agent, body)
