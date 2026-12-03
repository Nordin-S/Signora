import asyncio
import subprocess
import sys
from collections.abc import Callable
from pathlib import Path

import pytest

from signora_renderer import mpv as mpv_module
from signora_renderer.mpv import Mpv, MpvError, arguments, board, profile_options, supported

Args = Callable[[Path], list[str]]


@pytest.mark.parametrize(
    ("model", "name"),
    [("Raspberry Pi 4 Model B Rev 1.5", "pi4"), ("Raspberry Pi 5 Model B Rev 1.0", "pi5")],
)
def test_board_from_device_tree_model(model: str, name: str) -> None:
    assert board(model) == name


def test_unknown_board_has_no_profile() -> None:
    with pytest.raises(MpvError):
        board("Raspberry Pi 3 Model B Plus Rev 1.3")


def test_pi4_profile_is_the_spike_result() -> None:
    assert profile_options("pi4") == [
        "--vo=gpu",
        "--gpu-context=drm",
        "--hwdec=v4l2m2m",
        "--gpu-hwdec-interop=drmprime-overlay",
        "--drm-draw-plane=overlay",
        "--drm-drmprime-video-plane=primary",
    ]


def test_profile_skips_blank_and_indented_comment_lines(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    (tmp_path / "profiles").mkdir()
    (tmp_path / "profiles" / "test.conf").write_text(
        "# heading\n\n  --vo=gpu  \n   # indented comment\n--hwdec=v4l2m2m\n"
    )
    monkeypatch.setattr(mpv_module.resources, "files", lambda _: tmp_path)

    assert profile_options("test") == ["--vo=gpu", "--hwdec=v4l2m2m"]


def test_missing_profile_is_an_error() -> None:
    with pytest.raises(MpvError):
        profile_options("pi5")  # follows from #29


def test_arguments_on_the_tv() -> None:
    args = arguments(Path("/run/signora/mpv.sock"), ["--vo=gpu"])

    assert args[0] == "mpv"
    assert "--input-ipc-server=/run/signora/mpv.sock" in args
    for option in [
        "--vo=gpu",
        "--drm-connector=HDMI-A-1",
        "--fullscreen",
        "--idle=yes",
        "--no-terminal",
        "--no-input-default-bindings",
        "--image-display-duration=inf",
        "--background=color",
        "--config=no",
        "--load-scripts=no",
        "--ytdl=no",
    ]:
        assert option in args
    assert args.index("--vo=gpu") < args.index("--drm-connector=HDMI-A-1")


def test_arguments_windowed_leave_out_drm() -> None:
    args = arguments(Path("/tmp/mpv.sock"), None)

    assert not [a for a in args if a.startswith(("--vo=", "--drm", "--fullscreen", "--hwdec"))]
    assert "--idle=yes" in args


def test_commands_and_properties(run_dir: Path, fake_mpv_args: Args) -> None:
    async def scenario() -> None:
        socket = run_dir / "mpv.sock"
        mpv = await Mpv.start(fake_mpv_args(socket), socket)
        try:
            # Each reply is preceded by an event line, which is skipped.
            assert await mpv.get_property("mpv-version") == "mpv v0.40.0"
            assert await mpv.get_property("path") is None  # property unavailable
            image = run_dir / "x.png"
            image.write_bytes(b"png")
            reply = await mpv.command("loadfile", str(image), "replace")
            assert reply == {"playlist_entry_id": 1}
            assert await mpv.get_property("path") == str(image)
            with pytest.raises(MpvError, match="invalid parameter"):
                await mpv.command("frobnicate")
            # Concurrent commands are matched by request_id.
            values = await asyncio.gather(
                mpv.get_property("display-width"), mpv.get_property("display-height")
            )
            assert values == [1920, 1080]
        finally:
            await mpv.stop()
        assert mpv.process.returncode is not None

    asyncio.run(scenario())


def test_closed_is_set_when_mpv_dies(run_dir: Path, fake_mpv_args: Args) -> None:
    async def scenario() -> None:
        socket = run_dir / "mpv.sock"
        mpv = await Mpv.start(fake_mpv_args(socket), socket)
        mpv.process.kill()
        await asyncio.wait_for(mpv.closed.wait(), 1)
        with pytest.raises(MpvError):
            await mpv.command("get_property", "path")
        await mpv.stop()

    asyncio.run(scenario())


def test_start_fails_when_mpv_exits_without_ipc(run_dir: Path) -> None:
    async def scenario() -> None:
        loop = asyncio.get_running_loop()
        started = loop.time()
        with pytest.raises(MpvError, match="did not come up"):
            await Mpv.start([sys.executable, "-c", "pass"], run_dir / "mpv.sock")
        assert loop.time() - started < 2  # noticed the exit, did not wait the full 3 s

    asyncio.run(scenario())


def test_start_removes_a_stale_socket(run_dir: Path, fake_mpv_args: Args) -> None:
    async def scenario() -> None:
        socket = run_dir / "mpv.sock"
        socket.write_text("left over")
        mpv = await Mpv.start(fake_mpv_args(socket), socket)
        assert await mpv.get_property("mpv-version") == "mpv v0.40.0"
        await mpv.stop()

    asyncio.run(scenario())


def test_arguments_switch_the_builtin_scripts_off() -> None:
    args = arguments(Path("/tmp/mpv.sock"), None)

    for option in [
        "--osc=no",
        "--load-console=no",
        "--load-stats-overlay=no",
        "--load-select=no",
        "--load-auto-profiles=no",
        "--load-positioning=no",
        "--load-commands=no",
    ]:
        assert option in args
    assert "--load-console=no" not in arguments(Path("/tmp/mpv.sock"), None, ["--osc=no"])


def test_supported_keeps_only_the_options_this_mpv_knows(monkeypatch: pytest.MonkeyPatch) -> None:
    listing = "Options:\n\n --osc    Flag (default: yes)\n --load-console   Flag\n"

    def run(*_: object, **__: object) -> subprocess.CompletedProcess[str]:
        return subprocess.CompletedProcess([], 0, stdout=listing)

    monkeypatch.setattr(mpv_module.subprocess, "run", run)

    assert supported(["--osc=no", "--load-console=no", "--load-future=no"]) == [
        "--osc=no",
        "--load-console=no",
    ]


def test_supported_keeps_everything_when_mpv_cannot_say(monkeypatch: pytest.MonkeyPatch) -> None:
    def run(*_: object, **__: object) -> None:
        raise FileNotFoundError("mpv")

    monkeypatch.setattr(mpv_module.subprocess, "run", run)

    assert supported(["--osc=no"]) == ["--osc=no"]


class _Stub:
    """Stands in for an Mpv: `path` is what it plays, `failure` what a seek raises."""

    def __init__(self, path: str, failure: Exception | None = None) -> None:
        self.path, self.failure, self.sent = path, failure, []

    async def get_property(self, name: str) -> object:
        assert name == "path"
        return self.path

    async def command(self, *args: object) -> None:
        self.sent.append(list(args))
        if self.failure is not None:
            raise self.failure


def _redraw(stub: _Stub, path: str) -> None:
    asyncio.run(Mpv.redraw(stub, path))  # type: ignore[arg-type]


def test_redraw_seeks_the_entry_mpv_is_on() -> None:
    stub = _Stub("/cache/a.png")
    _redraw(stub, "/cache/a.png")
    assert stub.sent == [["seek", 0, "absolute"]]


def test_a_late_redraw_sends_no_seek_when_mpv_has_moved_on() -> None:
    """The image's `playback-restart` was handled after mpv went on to the next entry."""
    stub = _Stub("/cache/next.mp4")
    _redraw(stub, "/cache/a.png")
    assert stub.sent == []


@pytest.mark.parametrize("error", [MpvError("error running command"), TimeoutError()])
def test_a_failed_redraw_is_ignored_and_warned_once(
    error: Exception, caplog: pytest.LogCaptureFixture, monkeypatch: pytest.MonkeyPatch
) -> None:
    monkeypatch.setattr(mpv_module, "_redraw_warned", False)
    with caplog.at_level("DEBUG", logger="signora_renderer.mpv"):
        _redraw(_Stub("/a.png", error), "/a.png")
        _redraw(_Stub("/a.png", error), "/a.png")
    assert [r.levelname for r in caplog.records if "redraw failed" in r.message] == [
        "WARNING",
        "DEBUG",
    ]
