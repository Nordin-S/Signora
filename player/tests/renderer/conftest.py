import asyncio
import json
import shutil
import sys
import tempfile
from collections.abc import Callable, Iterator
from pathlib import Path

import pytest

from signora_common.ipc import RendererMessage, decode_renderer_message
from signora_renderer.mpv import arguments

FAKE_MPV = Path(__file__).with_name("fake_mpv.py")


@pytest.fixture
def run_dir() -> Iterator[Path]:
    """A short directory for Unix sockets: pytest's tmp_path can exceed the 108-byte limit."""
    path = Path(tempfile.mkdtemp(prefix="sr-", dir="/tmp"))
    yield path
    shutil.rmtree(path, ignore_errors=True)


@pytest.fixture
def fake_mpv_args() -> Callable[[Path], list[str]]:
    """The renderer's mpv command line with mpv swapped for the fake."""

    def build(socket: Path) -> list[str]:
        return [sys.executable, str(FAKE_MPV), *arguments(socket, None)[1:]]

    return build


def mpv_commands(socket: Path) -> list[list[object]]:
    """Every command the fake mpv on `socket` received, oldest first."""
    log = socket.with_name(socket.name + ".log")
    return [json.loads(line) for line in log.read_text().splitlines()] if log.exists() else []


class FakeAgent:
    """The agent's side of agent.sock: records what the renderer sends, sends what a test asks."""

    def __init__(self, socket: Path) -> None:
        self.socket = socket
        self.received: list[RendererMessage] = []
        self.connections = 0
        self._writer: asyncio.StreamWriter | None = None
        self._server: asyncio.Server | None = None

    async def __aenter__(self) -> "FakeAgent":
        self._server = await asyncio.start_unix_server(self._serve, self.socket)
        return self

    async def __aexit__(self, *_: object) -> None:
        assert self._server is not None
        self.disconnect()
        self._server.close()
        await self._server.wait_closed()

    def send(self, line: bytes) -> None:
        assert self._writer is not None, "renderer not connected"
        self._writer.write(line)

    def disconnect(self) -> None:
        if self._writer is not None:
            self._writer.close()
            self._writer = None

    async def _serve(self, reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
        self.connections += 1
        self._writer = writer
        while line := await reader.readline():
            self.received.append(decode_renderer_message(line))


async def eventually(check: Callable[[], object], timeout: float = 3.0) -> None:
    """Waits until `check()` is truthy."""
    deadline = asyncio.get_running_loop().time() + timeout
    while not check():
        if asyncio.get_running_loop().time() > deadline:
            raise AssertionError("condition not met in time")
        await asyncio.sleep(0.02)


# Test modules reach these helpers through fixtures: under --import-mode=importlib they cannot
# import conftest.


@pytest.fixture
def fake_agent() -> type[FakeAgent]:
    return FakeAgent


@pytest.fixture(name="eventually")
def eventually_fixture() -> Callable[..., object]:
    return eventually


@pytest.fixture(name="mpv_commands")
def mpv_commands_fixture() -> Callable[[Path], list[list[object]]]:
    return mpv_commands
