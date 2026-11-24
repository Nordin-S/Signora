"""Crash safety (player-spec.md §13, sync-protocol.md §8; issue #145): the real agent, killed with
SIGKILL at random points of a sync, always leaves a device that boots into a complete deployment.

The agent runs as its own process (`crash_agent.py`) against a real HTTP server in this process
that serves the fake device API and fake storage of conftest.py, and a fake renderer on agent.sock.
The agent's partition is small, so deployments fill it and eviction runs. Each run publishes a new
deployment and kills the agent once or twice at a random moment: an event the server or the
renderer sees (the check-in, the manifest fetch and then planning and eviction, the media URLs, a
share of the bytes, a finished file and then verification, staging and the link switch, the
`activate`) plus a random delay. After every kill the disk must hold:

- `active` (and `previous`) naming a deployment that is `ready`, whose manifest hashes to its name
  and whose files are all cached with their size; once a deployment was active, `active` exists;
- in `cache/sha256` only whole files (the content hashes to the name), in `cache/tmp` only parts;
- a sound `agent.db` that `Cache.reconcile` brings into line with the files without losing any.

Then an agent runs to the end: the sync must complete and activate.

SIGNORA_CRASH_RUNS sets the number of runs (default 8, as CI runs it; the full test is 100).
A failure names the seed: SIGNORA_CRASH_SEED=<seed> repeats the same choices (not the timing).

    SIGNORA_CRASH_RUNS=100 uv run pytest tests/agent/test_crash.py
"""

import hashlib
import http.server
import importlib.util
import json
import os
import random
import re
import shutil
import signal
import socket
import sqlite3
import subprocess
import sys
import threading
import time
from collections import defaultdict
from collections.abc import Callable
from dataclasses import dataclass, field
from datetime import UTC, datetime
from pathlib import Path
from typing import Any
from urllib.parse import parse_qs, urlsplit
from uuid import uuid4

import httpx
import pytest

from signora_agent.cache import Cache
from signora_agent.db import Database
from signora_agent.identity import load_or_create
from signora_common.ipc import Activate, Activated, LineSplitter, decode_agent_message, encode
from signora_common.manifest import EXTENSIONS, manifest_hash, parse_manifest

HERE = Path(__file__).parent
# Not importable by name under `--import-mode=importlib`: load the fakes from their file.
_spec = importlib.util.spec_from_file_location("agent_fakes", HERE / "conftest.py")
assert _spec is not None and _spec.loader is not None
fakes = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(fakes)

RUNS = int(os.environ.get("SIGNORA_CRASH_RUNS", "8"))
QUOTA = 700_000  # the fake partition: 595 kB are usable after the 15 % reserve
SHARED_SIZE = 40_000  # one file every deployment has
UNIQUE_SIZES = (40_000, 60_000)  # the other three: a deployment is at most 220 kB, and the
# partition must hold `active`, `previous` and the new one (580 kB, shared file counted once)
CHUNK = 4096
CHUNK_DELAY = 0.003  # a 60 kB file takes ~50 ms: slow enough to be hit in the middle
PART = re.compile(r"^[0-9a-f]{64}\.part$")
MEDIA = re.compile(rf"^([0-9a-f]{{64}})\.({'|'.join(EXTENSIONS.values())})$")

pytestmark = pytest.mark.real_system


class RealClock(fakes.FakeClock):
    """The fake server's clock follows the real one: the agent runs in real time."""

    def now(self) -> datetime:
        return datetime.now(UTC)


class LocalStorage(fakes.FakeStorage):
    """Presigned URLs that point at this test's HTTP server."""

    def __init__(self, clock: Any, port: int) -> None:
        super().__init__(clock)
        self._base = f"http://127.0.0.1:{port}"

    def sign(self, digest: str) -> str:
        return super().sign(digest).replace("https://storage.example.com", self._base)


@dataclass
class Counters:
    check_ins: int = 0
    manifests: int = 0
    url_requests: int = 0
    bytes_served: int = 0
    files_served: int = 0
    activates: int = 0
    reports: list[tuple[str, str]] = field(default_factory=list)  # (state, manifest hash)


class Events:
    """What the agent did, as the server and the renderer saw it; a kill waits for one."""

    def __init__(self) -> None:
        self._cond = threading.Condition()
        self._counters = Counters()

    def add(self, **increments: int) -> None:
        with self._cond:
            for name, amount in increments.items():
                setattr(self._counters, name, getattr(self._counters, name) + amount)
            self._cond.notify_all()

    def report(self, state: str, checksum: str) -> None:
        with self._cond:
            self._counters.reports.append((state, checksum))
            self._cond.notify_all()

    def snapshot(self) -> Counters:
        with self._cond:
            return Counters(**{**vars(self._counters), "reports": list(self._counters.reports)})

    def wait(self, check: Callable[[Counters], bool], timeout: float) -> bool:
        with self._cond:
            return self._cond.wait_for(lambda: check(self._counters), timeout)


class Rig:
    """The HTTP server (device API and storage) and the renderer."""

    def __init__(self, data_dir: Path, run_dir: Path) -> None:
        self.events = Events()
        self.lock = threading.Lock()
        self.stop = threading.Event()
        self.errors: list[Exception] = []  # what went wrong in the server or renderer threads
        self.assets: dict[str, list[tuple[str, int]]] = {}  # manifest hash → (hex, size) of files
        self.api = fakes.FakeServer(RealClock())
        self.httpd = http.server.ThreadingHTTPServer(("127.0.0.1", 0), self._handler())
        self.httpd.daemon_threads = True
        self.port = self.httpd.server_address[1]
        self.api.storage = self.storage = LocalStorage(self.api.clock, self.port)
        self.socket = run_dir / "agent.sock"
        # The device is paired already: its key is known to the server, as after a claim.
        identity, _ = load_or_create(data_dir / "identity")
        self.api.keys[identity.fingerprint] = fakes.Key(identity.public_key, state="claimed")
        self.threads = [
            threading.Thread(target=self.httpd.serve_forever, daemon=True),
            threading.Thread(target=self._renderer, daemon=True),
        ]
        for thread in self.threads:
            thread.start()

    def check(self) -> None:
        if self.errors:
            raise AssertionError(f"the fake server or renderer failed: {self.errors[0]!r}")

    def close(self) -> None:
        self.stop.set()
        self.httpd.shutdown()
        self.httpd.server_close()

    # The server

    def _handler(self) -> type[http.server.BaseHTTPRequestHandler]:
        rig = self

        class Handler(http.server.BaseHTTPRequestHandler):
            def log_message(self, *args: Any) -> None:
                pass

            def do_GET(self) -> None:
                self._serve()

            def do_POST(self) -> None:
                self._serve()

            def _serve(self) -> None:
                try:
                    if self.path.startswith("/device/v1/"):
                        rig._api(self)
                    else:
                        rig._media(self)
                except (BrokenPipeError, ConnectionError):
                    pass  # the agent was killed
                except Exception as error:  # a bug in the fakes: the test fails with it
                    rig.errors.append(error)
                    raise

        return Handler

    def _api(self, handler: http.server.BaseHTTPRequestHandler) -> None:
        length = int(handler.headers.get("Content-Length") or 0)
        body = handler.rfile.read(length)
        if len(body) < length:
            raise ConnectionError("the agent was killed while sending")
        request = httpx.Request(
            handler.command,
            f"http://127.0.0.1:{self.port}{handler.path}",
            headers=dict(handler.headers),
            content=body,
        )
        with self.lock:
            response = self.api._handle(request)
        path = request.url.path
        if path == "/device/v1/check-in":
            self.events.add(check_ins=1)
        elif path.startswith("/device/v1/deployments/"):
            self.events.add(manifests=1)
        elif path == "/device/v1/media-urls":
            self.events.add(url_requests=1)
        elif path == "/device/v1/sync-status":
            body = json.loads(request.content)
            self.events.report(body["state"], body["manifestHash"])
        handler.send_response(response.status_code)
        for name, value in response.headers.items():
            if name.lower() not in ("content-length", "transfer-encoding"):
                handler.send_header(name, value)
        handler.send_header("Content-Length", str(len(response.content)))
        handler.end_headers()
        handler.wfile.write(response.content)

    def _media(self, handler: http.server.BaseHTTPRequestHandler) -> None:
        """Storage with `Range`, slow enough that a kill lands in the middle of a file."""
        url = urlsplit(handler.path)
        content = self.storage.objects.get(url.path.lstrip("/"))
        sig = parse_qs(url.query).get("sig", [""])[0]
        if content is None or sig not in self.storage.valid:
            handler.send_error(404 if content is None else 403)
            return
        start = 0
        if header := handler.headers.get("Range"):
            start = int(header.removeprefix("bytes=").removesuffix("-"))
            if start >= len(content):
                handler.send_error(416)
                return
        body = content[start:]
        handler.send_response(206 if start else 200)
        if start:
            handler.send_header("Content-Range", f"bytes {start}-{len(content) - 1}/{len(content)}")
        handler.send_header("Content-Length", str(len(body)))
        handler.end_headers()
        for offset in range(0, len(body), CHUNK):
            time.sleep(CHUNK_DELAY)
            chunk = body[offset : offset + CHUNK]
            handler.wfile.write(chunk)
            self.events.add(bytes_served=len(chunk))
        self.events.add(files_served=1)

    # The renderer: connects whenever the agent listens, and confirms every `activate`

    def _renderer(self) -> None:
        rng = random.Random(1)
        while not self.stop.is_set():
            connection = socket.socket(socket.AF_UNIX)
            try:
                connection.connect(str(self.socket))
            except OSError:
                connection.close()
                time.sleep(0.02)
                continue
            lines = LineSplitter()
            try:
                while not self.stop.is_set() and (data := connection.recv(65536)):
                    for line in lines.feed(data):
                        message = decode_agent_message(line)
                        if isinstance(message, Activate):
                            self.events.add(activates=1)
                            time.sleep(rng.uniform(0, 0.03))
                            answer = Activated(manifest_hash=message.manifest_hash)
                            connection.sendall(encode(answer))
                            self.events.report("activated", message.manifest_hash)
            except OSError:
                pass
            except Exception as error:  # e.g. an undecodable line: the test fails with it
                self.errors.append(error)
                return
            finally:
                connection.close()

    # Deployments

    def publish(self, index: int, rng: random.Random) -> str:
        """A new deployment of the shared file and three of its own (the last a video), desired
        from now on. Returns its manifest hash."""
        files = [(b"shared" * SHARED_SIZE)[:SHARED_SIZE]]
        files += [rng.randbytes(rng.randint(*UNIQUE_SIZES)) for _ in range(3)]
        items = []
        for number, content in enumerate(files):
            video = number == 3
            items.append(
                {
                    "id": str(uuid4()),
                    "advertisementId": str(uuid4()),
                    "type": "video" if video else "image",
                    "asset": {
                        "checksum": f"sha256:{self.storage.add(content)}",
                        "mimeType": "video/mp4" if video else "image/jpeg",
                        "sizeBytes": len(content),
                        "width": 1920,
                        "height": 1080,
                        "durationMs": 9000 if video else None,
                        "rendition": "h264_1080p30" if video else "image_1080p",
                    },
                    "durationSeconds": None if video else 10,
                    "fit": "contain",
                    "background": "#000000",
                }
            )
        deployment_id = str(uuid4())
        raw = json.dumps(
            {
                "schemaVersion": 1,
                "deploymentId": deployment_id,
                "deploymentVersion": index + 1,
                "campaignId": None,
                "createdAt": "2026-11-15T10:00:00.000Z",
                "display": {"rotation": 0, "width": 1920, "height": 1080},
                "fallback": None,
                "items": items,
            },
            separators=(",", ":"),
        ).encode()
        parse_manifest(raw)
        checksum = manifest_hash(raw)
        self.assets[checksum] = [
            (hashlib.sha256(content).hexdigest(), len(content)) for content in files
        ]
        with self.lock:
            self.api.manifests[deployment_id] = raw
            self.api.desired = {"deploymentId": deployment_id, "manifestHash": checksum}
        return checksum


def kill_point(
    rng: random.Random, left_bytes: int, left_files: int
) -> tuple[str, str, Callable[[Counters, Counters], bool], float]:
    """(kind, description, the event to wait for, the delay after it) of one kill. `left_bytes`
    and `left_files` are what this start still has to download, so that the byte and file kill
    points fall inside the downloads."""
    kinds = ["check-in", "manifest", "urls", "activate"]
    if left_files:
        kinds += ["bytes", "bytes", "files", "files"]
    kind = rng.choice(kinds)
    delay = rng.choice([0.0, rng.uniform(0, 0.03), rng.uniform(0, 0.15)])
    if kind == "check-in":
        return kind, kind, lambda now, base: now.check_ins > base.check_ins, delay
    if kind == "manifest":
        return kind, kind, lambda now, base: now.manifests > base.manifests, delay
    if kind == "urls":
        return kind, kind, lambda now, base: now.url_requests > base.url_requests, delay
    if kind == "bytes":
        wanted = rng.randint(1, max(1, left_bytes))
        return (
            kind,
            f"{wanted} bytes",
            lambda now, base: now.bytes_served - base.bytes_served >= wanted,
            delay,
        )
    if kind == "files":
        count = rng.randint(1, left_files)
        return (
            kind,
            f"{count} files served",
            lambda now, base: now.files_served - base.files_served >= count,
            delay,
        )
    return kind, kind, lambda now, base: now.activates > base.activates, rng.uniform(0, 0.03)


class Agent:
    """One agent process; call `kill` to end it."""

    def __init__(self, data_dir: Path, run_dir: Path, config: Path, log: Path) -> None:
        self._log = log.open("ab")
        self.process = subprocess.Popen(
            [
                sys.executable,
                str(HERE / "crash_agent.py"),
                "--config", str(config),
                "--data-dir", str(data_dir),
                "--run-dir", str(run_dir),
            ],
            env={**os.environ, "SIGNORA_CRASH_QUOTA": str(QUOTA)},
            stdout=self._log,
            stderr=subprocess.STDOUT,
            start_new_session=True,
        )  # fmt: skip

    def alive(self) -> bool:
        return self.process.poll() is None

    def kill(self) -> None:
        try:
            if self.alive():
                os.killpg(self.process.pid, signal.SIGKILL)
            self.process.wait(10)
        finally:
            self._log.close()


def left_to_download(data_dir: Path, assets: list[tuple[str, int]]) -> list[tuple[str, int]]:
    """The files of a deployment that are not in the cache yet, with what is left of each."""
    cache = data_dir / "cache"
    left = []
    for digest, size in assets:
        if any(cache.glob(f"sha256/{digest}.*")):
            continue
        part = cache / "tmp" / f"{digest}.part"
        left.append((digest, size - (part.stat().st_size if part.exists() else 0)))
    return left


def check_disk(data_dir: Path, sizes: dict[str, int], was_active: bool, work: Path) -> None:
    """The invariants after a kill. `sizes` holds every object ever published (hex → size)."""
    media = data_dir / "cache" / "sha256"
    tmp = data_dir / "cache" / "tmp"
    files: dict[str, int] = {}
    for path in media.iterdir() if media.exists() else []:
        found = MEDIA.match(path.name)
        assert found, f"unexpected file in cache/sha256: {path.name}"
        data = path.read_bytes()
        assert hashlib.sha256(data).hexdigest() == found[1], f"partial file {path.name}"
        files[path.name] = len(data)
    for path in tmp.iterdir() if tmp.exists() else []:
        assert PART.match(path.name), f"unexpected file in cache/tmp: {path.name}"
        assert path.stat().st_size <= sizes[path.stem], f"{path.name} is longer than its file"

    for link in ("active", "previous"):
        path = data_dir / link
        if not os.path.lexists(path):
            assert link != "active" or not was_active, "active disappeared"
            continue
        target = os.readlink(path)
        found = re.fullmatch(r"deployments/([0-9a-f]{64})", target)
        assert found, f"{link} names {target}"
        directory = data_dir / "deployments" / found[1]
        assert (directory / "ready").is_file(), f"{link} is not ready"
        raw = (directory / "manifest.json").read_bytes()
        assert manifest_hash(raw) == f"sha256:{found[1]}", f"{link}'s manifest is not its name"
        for ref in parse_manifest(raw).assets().values():
            assert files.get(ref.cache_name) == ref.size_bytes, f"{link} lacks {ref.cache_name}"

    # The index and the files agree after `reconcile`, and it loses no file. It runs on a copy, so
    # that the restart still finds exactly what the kill left.
    copy = work / "reconcile"
    shutil.rmtree(copy, ignore_errors=True)
    shutil.copytree(data_dir, copy, symlinks=True)
    state = copy / "state" / "agent.db"
    if not state.exists():
        return  # killed before the database was created
    check = sqlite3.connect(state)
    try:
        assert check.execute("PRAGMA integrity_check").fetchall() == [("ok",)]
    finally:
        check.close()
    db = Database(state)
    try:
        Cache(copy, db, RealClock()).reconcile()
        rows = {
            f"{checksum}.{ext}": size
            for checksum, ext, size in db.run("SELECT checksum, ext, size_bytes FROM cache_entry")
        }
    finally:
        db.close()
    after = {path.name: path.stat().st_size for path in (copy / "cache" / "sha256").iterdir()}
    assert rows == after, "the index and the files disagree after reconcile"
    assert after == files, "reconcile lost or invented files"


def test_kill_during_sync_never_corrupts(tmp_path: Path, run_dir: Path) -> None:
    seed = int(os.environ.get("SIGNORA_CRASH_SEED", random.SystemRandom().randrange(10**9)))
    rng = random.Random(seed)
    data_dir = tmp_path / "data"
    config = tmp_path / "signora.toml"
    log = tmp_path / "agent.log"
    rig = Rig(data_dir, run_dir)
    config.write_text(
        f'api_base_url = "http://127.0.0.1:{rig.port}"\ndashboard_hint = "app.example.com"\n'
        "allow_insecure_http = true\n"
    )
    agents: list[Agent] = []
    was_active = False
    # kill point → [fell back to the activation, fired on its own event]
    tally: dict[str, list[int]] = defaultdict(lambda: [0, 0])
    started = time.monotonic()

    def start() -> Agent:
        agents.append(Agent(data_dir, run_dir, config, log))
        return agents[-1]

    def verify(context: str) -> None:
        nonlocal was_active
        rig.check()
        # Once the renderer has confirmed a deployment, `active` must always exist.
        was_active = was_active or any(
            state == "activated" for state, _ in rig.events.snapshot().reports
        )
        sizes = {digest: len(content) for digest, content in rig.storage.objects.items()}
        try:
            check_disk(data_dir, sizes, was_active, tmp_path)
        except AssertionError as error:
            raise AssertionError(failure(context, str(error))) from None

    def failure(context: str, problem: str) -> str:
        tail = log.read_text(errors="replace")[-3000:] if log.exists() else ""
        return f"seed {seed}, {context}: {problem}\n--- agent log (tail) ---\n{tail}"

    try:
        for run in range(RUNS):
            wanted = rig.publish(run, rng)
            for kill in range(rng.choice([1, 1, 2])):
                left = left_to_download(data_dir, rig.assets[wanted])
                kind, description, event, delay = kill_point(
                    rng, sum(size for _, size in left), len(left)
                )
                context = f"run {run}, kill {kill} at {description} + {delay * 1000:.0f} ms"
                base = rig.events.snapshot()
                agent = start()
                # An agent with little left to fetch may finish before the event: kill it then.
                reached = rig.events.wait(
                    lambda now, e=event, b=base, w=wanted: (
                        e(now, b) or ("activated", w) in now.reports[len(b.reports) :]
                    ),
                    timeout=30,
                )
                own = event(rig.events.snapshot(), base)
                tally[kind][own] += 1
                if reached:
                    time.sleep(delay)
                survived = agent.alive()
                agent.kill()
                rig.check()
                assert reached and survived, failure(context, "the agent did not get that far")
                verify(context)
            # The last start runs to the end: the sync completes and activates.
            context = f"run {run}, final start"
            base = rig.events.snapshot()
            agent = start()
            done = rig.events.wait(
                lambda now, b=base, w=wanted: ("activated", w) in now.reports[len(b.reports) :],
                timeout=30,
            )
            agent.kill()
            rig.check()
            assert done, failure(context, "the deployment was not activated")
            was_active = True
            active = os.readlink(data_dir / "active")
            assert active == f"deployments/{wanted.removeprefix('sha256:')}", failure(
                context, f"active is {active}"
            )
            verify(context)
    finally:
        for agent in agents:
            agent.kill()
        rig.close()
    fired = ", ".join(f"{kind} {own}/{own + other}" for kind, (other, own) in sorted(tally.items()))
    print(
        f"\n{RUNS} runs, seed {seed}, {time.monotonic() - started:.0f} s; "
        f"kills on their own event: {fired}"
    )
