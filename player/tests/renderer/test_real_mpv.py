"""Corrupt files and screens against the real mpv (player-spec.md §7.3, §7.4; issues #176, #177).

The fake mpv cannot tell what a real one does with a corrupt file: mpv sends `file-loaded` for a
corrupt image and its `end-file` error right behind it, and goes idle once every entry failed.
These tests run the controller on the installed `mpv` (headless: `--vo=null --ao=null`) and a
file whose first 64 KiB are random bytes.

The screen tests (#177) check what mpv really shows: `screenshot-to-file <png> video` writes the
frame on the video output, and the test compares it pixel for pixel with the PNG the controller
wrote, polling until it matches (or giving up after a few seconds). A screen rewritten under the
same name must reach the frame. The desktop window draws by itself, so these tests cannot see the
KMS/DRM bug of #177 (a still image not presented) that the controller's redraw works around.

They skip when `mpv` (or, for videos, `ffmpeg`) is not on the PATH."""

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
    ShowBlack,
    ShowIdle,
    ShowPairing,
    Status,
    encode,
)
from signora_renderer import playback
from signora_renderer.agent_link import AgentLink
from signora_renderer.main import Controller
from signora_renderer.mpv import SCRIPT_OPTIONS, Mpv, MpvError, arguments, supported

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


def test_mpv_answers_the_redraw_seek_for_a_png_screen_and_a_jpeg_item(tmp_path: Path) -> None:
    """#177: the redraw is `seek 0 absolute` on a still image; a future mpv that rejects it
    would leave the TV on the previous frame."""
    png = tmp_path / "screen.png"
    Image.new("RGB", (160, 90), "red").save(png)
    jpg = tmp_path / "item.jpg"
    jpg.write_bytes(jpeg())

    async def scenario() -> None:
        socket = tmp_path / "m.sock"
        args = [*arguments(socket, None, supported(SCRIPT_OPTIONS)), "--vo=null", "--ao=null"]
        mpv = await Mpv.start(args, socket)
        try:
            for image, options in [
                (png, "prefetch-playlist=no"),
                (jpg, "image-display-duration=60"),
            ]:
                await mpv.command("loadfile", str(image), "replace", -1, options)
                for _ in range(100):
                    if await mpv.get_property("path") == str(image):
                        break
                    await asyncio.sleep(0.05)
                await asyncio.sleep(0.3)  # loaded
                assert await mpv.command("seek", 0, "absolute") is None  # `success`, else MpvError
        finally:
            await mpv.stop()

    asyncio.run(scenario())


async def shown_matches(run: Run, png: Path, shot: Path) -> bool:
    """Whether the frame mpv shows (a screenshot of the video) is the PNG's picture."""
    mpv = run.controller._mpv
    assert mpv is not None
    shot.unlink(missing_ok=True)
    try:
        await mpv.command("screenshot-to-file", str(shot), "video", timeout=5.0)
    except MpvError:
        return False  # no frame at this moment (a screen is being loaded)
    with Image.open(png) as expected, Image.open(shot) as actual:
        return expected.convert("RGB").tobytes() == actual.convert("RGB").tobytes()


async def settles_on(run: Run, png: Path, shot: Path, timeout: float = 15.0) -> bool:
    """Whether mpv's frame becomes the PNG's picture within `timeout` seconds."""
    deadline = asyncio.get_running_loop().time() + timeout
    while True:
        if await shown_matches(run, png, shot):
            return True
        if asyncio.get_running_loop().time() > deadline:
            return False
        await asyncio.sleep(0.05)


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


async def show(run: Run, message: Any, name: str, eventually: Any) -> None:
    """Sends a screen message and waits until the controller told mpv to load the new render."""
    await eventually(lambda: run.agent.received)  # the renderer connected
    before = run.controller._shown
    run.agent.send(encode(message))
    await eventually(
        lambda: (
            run.controller._shown != before
            and run.controller._shown is not None
            and run.controller._shown[0] == name
        )
    )


def test_a_screen_rewritten_under_the_same_name_reaches_the_screen(
    data_dir: Path, fake_agent: Any, eventually: Any, tmp_path: Path
) -> None:
    """A reload under the same name shows the new file, not the one mpv opened before."""

    async def body(run: Run) -> None:
        shot = tmp_path / "shot.png"
        png = run.controller._screens / "idle.png"
        await show(run, idle(0), "idle", eventually)
        assert await settles_on(run, png, shot)
        for rotation, name in [(270, "Lobby TV"), (270, "Lobby TV 2"), (0, "Lobby TV 2")]:
            await show(run, idle(rotation, name), "idle", eventually)
            assert await settles_on(run, png, shot), (rotation, name)

    run_controller(data_dir, fake_agent, body)


def test_a_new_pairing_code_reaches_the_screen(
    data_dir: Path, fake_agent: Any, eventually: Any, tmp_path: Path
) -> None:
    async def body(run: Run) -> None:
        shot = tmp_path / "shot.png"
        png = run.controller._screens / "pairing.png"
        await show(run, pairing("7KQ3-M9XD"), "pairing", eventually)
        assert await settles_on(run, png, shot)
        for code in ("4HW8-RT2N", "9CDE-5FGH"):
            await show(run, pairing(code), "pairing", eventually)
            assert await settles_on(run, png, shot), code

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
        await show(run, pairing("7KQ3-M9XD"), "pairing", eventually)
        assert await settles_on(run, png, shot)
        built = build_deployment(data_dir, [media("image", jpeg(), seconds=30)], fallback=None)
        run.agent.send(encode(Activate(manifest_hash=built.hash)))
        await eventually(lambda: run.of(Activated), timeout=5.0)
        deadline = asyncio.get_running_loop().time() + 3.0
        while True:  # the frame becomes the JPEG item (160x90), no longer the pairing screen
            await shown_matches(run, png, shot)
            with Image.open(shot) as frame:
                if frame.size == (160, 90):
                    break
            assert asyncio.get_running_loop().time() < deadline, "the item never came on screen"
            await asyncio.sleep(0.05)
        # The device is wiped: a new pairing code on the same screen name.
        await show(run, pairing("4HW8-RT2N"), "pairing", eventually)
        assert await settles_on(run, png, shot)

    run_controller(data_dir, fake_agent, body)


def test_standby_and_idle_switch_back_to_back_shows_the_last(
    data_dir: Path, fake_agent: Any, eventually: Any, tmp_path: Path
) -> None:
    async def body(run: Run) -> None:
        shot = tmp_path / "shot.png"
        screens = run.controller._screens
        await show(run, idle(0), "idle", eventually)
        assert await settles_on(run, screens / "idle.png", shot)
        # Standby and idle in one go, then standby (rotated) and idle again.
        run.agent.send(encode(ShowBlack()))
        await show(run, idle(270), "idle", eventually)
        assert await settles_on(run, screens / "idle.png", shot)
        run.agent.send(encode(ShowBlack()))
        await eventually(lambda: (run.controller._shown or ("",))[0] == "standby")
        assert await settles_on(run, screens / "standby.png", shot)
        await show(run, idle(90, "Lobby TV 3"), "idle", eventually)
        assert await settles_on(run, screens / "idle.png", shot)

    run_controller(data_dir, fake_agent, body)
