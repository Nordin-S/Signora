import asyncio
import hashlib
import json
import os
import shutil
import sys
import tempfile
from collections.abc import Callable, Iterator
from dataclasses import dataclass
from pathlib import Path
from typing import Any

import pytest

from signora_common.ipc import RendererMessage, decode_renderer_message
from signora_renderer import playback
from signora_renderer.mpv import arguments
from signora_renderer.playback import uuid7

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


@dataclass
class Media:
    """One item of a test deployment. `content` is what the fake mpv reads (see fake_mpv.py)."""

    kind: str  # "image" | "video"
    content: bytes
    seconds: int = 1  # durationSeconds of an image
    fit: str = "contain"
    background: str = "#000000"


@dataclass
class Built:
    hash: str
    hex: str
    paths: list[Path]  # each item's file in the cache
    item_ids: list[str]
    fallback: Path | None


_versions = iter(range(1, 10_000))


def build_deployment(
    data_dir: Path,
    items: list[Media],
    *,
    fallback: bytes | None = b"fallback image",
    link: str | None = "active",
) -> Built:
    """Writes a staged deployment (manifest, `ready`, media in the cache) and, with `link`, points
    `active` or `previous` at it, as the agent does."""
    cache = data_dir / "cache" / "sha256"
    cache.mkdir(parents=True, exist_ok=True)

    def cached(content: bytes, extension: str) -> tuple[dict[str, Any], Path]:
        digest = hashlib.sha256(content).hexdigest()
        path = cache / f"{digest}.{extension}"
        path.write_bytes(content)
        return {"checksum": f"sha256:{digest}", "sizeBytes": len(content)}, path

    paths: list[Path] = []
    item_ids: list[str] = []
    manifest_items = []
    for media in items:
        video = media.kind == "video"
        file, path = cached(media.content, "mp4" if video else "jpg")
        paths.append(path)
        item_ids.append(str(uuid7()))
        manifest_items.append(
            {
                "id": item_ids[-1],
                "advertisementId": str(uuid7()),
                "type": media.kind,
                "asset": {
                    **file,
                    "mimeType": "video/mp4" if video else "image/jpeg",
                    "width": 1920,
                    "height": 1080,
                    "durationMs": 1000 if video else None,
                    "rendition": "h264_1080p30" if video else "image_1080p",
                },
                "durationSeconds": None if video else media.seconds,
                "fit": media.fit,
                "background": media.background,
            }
        )
    fallback_path = None
    fallback_ref = None
    if fallback is not None:
        file, fallback_path = cached(fallback, "jpg")
        fallback_ref = {**file, "mimeType": "image/jpeg"}
    manifest = {
        "schemaVersion": 1,
        "deploymentId": str(uuid7()),
        "deploymentVersion": next(_versions),
        "campaignId": None,
        "createdAt": "2026-11-23T10:00:00Z",
        "display": {"rotation": 0, "width": 1920, "height": 1080},
        "fallback": fallback_ref,
        "items": manifest_items,
    }
    data = json.dumps(manifest, separators=(",", ":")).encode()
    digest = hashlib.sha256(data).hexdigest()
    directory = data_dir / "deployments" / digest
    directory.mkdir(parents=True)
    (directory / "manifest.json").write_bytes(data)
    (directory / "ready").write_bytes(b"")
    if link is not None:
        point(data_dir, link, digest)
    return Built(f"sha256:{digest}", digest, paths, item_ids, fallback_path)


def point(data_dir: Path, link: str, digest: str) -> None:
    """`active` or `previous` points at `deployments/<digest>`, switched atomically."""
    temporary = data_dir / f"{link}.tmp"
    temporary.unlink(missing_ok=True)
    os.symlink(f"deployments/{digest}", temporary)
    os.replace(temporary, data_dir / link)


@pytest.fixture(name="build_deployment")
def build_deployment_fixture() -> Callable[..., Built]:
    return build_deployment


@pytest.fixture(name="point")
def point_fixture() -> Callable[[Path, str, str], None]:
    return point


@pytest.fixture
def media() -> type[Media]:
    return Media


@pytest.fixture(autouse=True)
def fast_fake_mpv(monkeypatch: pytest.MonkeyPatch) -> None:
    """The fake mpv plays a second of a test deployment in 50 ms."""
    monkeypatch.setenv("FAKE_MPV_SPEED", "20")
    monkeypatch.setattr(playback, "IMAGE_SETTLE", 0.03)  # real mpv: 0.5 s
