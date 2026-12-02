"""A fake device API (api-spec.md §8.1, §8.2) and a virtual clock for the agent's tests.

The fake keeps the server's side of pairing honestly: it verifies every signature over the exact
signed message, issues codes and tokens, and expires them on its own clock. Tests claim, revoke
or script responses, then assert on the requests it saw.
"""

import asyncio
import base64
import hashlib
import inspect
import itertools
import json
import random
import secrets
import shutil
import tempfile
from collections.abc import Callable, Iterator
from dataclasses import dataclass, field
from datetime import UTC, datetime, timedelta
from email.utils import format_datetime
from pathlib import Path
from typing import Any
from uuid import UUID, uuid4

import httpx
import pytest
from cryptography.exceptions import InvalidSignature
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PublicKey

from signora_agent import system
from signora_agent.timing import Clock
from signora_common.ipc import Network

DEVICE_T0 = datetime(2026, 11, 20, 10, 0, tzinfo=UTC)
# The server's clock runs three days ahead of the device's: pairing expiry must not care.
SERVER_SKEW = timedelta(days=3)
ETHERNET = Network(kind="ethernet", address="10.0.0.12", ssid=None)
ORGANIZATION = UUID("01937f4c-0000-7000-8000-000000000001")


class FakeClock(Clock):
    """Virtual time: sleeping advances it at once (and yields to the loop)."""

    def __init__(self) -> None:
        super().__init__(random.Random(7))
        self.t = 0.0
        self.step = timedelta(0)  # the wall clock's correction, e.g. when NTP syncs
        self.sleeps: list[float] = []

    def monotonic(self) -> float:
        return self.t

    def now(self) -> datetime:
        return DEVICE_T0 + self.step + timedelta(seconds=self.t)

    async def sleep(self, seconds: float) -> None:
        self.sleeps.append(seconds)
        self.t += max(0.0, seconds)
        await asyncio.sleep(0)


def b64url_decode(value: str) -> bytes:
    return base64.urlsafe_b64decode(value + "=" * (-len(value) % 4))


@dataclass
class Key:
    public_key: bytes
    state: str = "pending"  # pending | claimed | revoked
    code: str = ""
    expires_at: float = 0.0  # server seconds
    device_id: UUID = field(default_factory=uuid4)


@dataclass
class Seen:
    path: str
    body: Any
    headers: httpx.Headers
    at: float


class FakeServer:
    TOKEN_LIFETIME = 900

    def __init__(self, clock: FakeClock) -> None:
        self.clock = clock
        self.keys: dict[str, Key] = {}  # by fingerprint
        self.challenges: dict[str, str] = {}  # id → nonce
        self.tokens: dict[str, tuple[str, float]] = {}  # token → (fingerprint, issued at)
        self.requests: list[Seen] = []
        self.scripted_hits: list[int] = []  # indexes in `requests` that got a scripted answer
        # path → responses to send instead of the normal one, oldest first
        self.scripted: dict[str, list[httpx.Response | Exception]] = {}
        self.device_name = "Lobby TV"
        self.rotation = 0
        self.issued: list[str] = []  # every token and code handed out, for the log checks
        self.token_delay = 0.0  # virtual seconds each /token takes
        # sync (api-spec.md §8.2-§8.5)
        self.desired: dict[str, str] | None = None  # sent in every check-in reply
        self.config_fallback: dict[str, str] | None = None
        self.manifests: dict[str, bytes] = {}  # deployment id → the exact bytes served
        self.etags: dict[str, str] = {}  # deployment id → an ETag to send instead of the hash
        self.weak_etags = False  # send W/"…", as Cloudflare does after compressing (#165)
        self.storage = FakeStorage(clock)
        self.denied: set[str] = set()  # checksums /media-urls refuses
        self.url_lifetime = 900  # seconds, on the server's clock
        self.url_batches: list[int] = []
        # player updates (api-spec.md §8.7): the `GET /release` body, or None for 204; the check-in
        # names its version unless `release_in_check_in` is overridden
        self.release: dict[str, Any] | None = None
        self.release_in_check_in: dict[str, Any] | bool | None = True  # True: derived
        self.url_log: list[tuple[float, str]] = []  # (virtual time, checksum) per URL issued
        # commands (api-spec.md §8.2, §8.7)
        self.commands: list[dict[str, Any]] = []  # delivered in the next check-in, then forgotten
        self.command_results: list[dict[str, Any]] = []  # every commandResults entry received
        self.log_uploads: dict[str, tuple[str, bytes]] = {}  # command id → (log id, body)
        # proof of play (api-spec.md §8.6)
        self.played: dict[str, dict[str, Any]] = {}  # event id → the event, once stored
        self.playback_batches: list[list[str]] = []  # the event ids of each request
        self.rejected_ids: set[str] = set()  # events the server judges not to be this device's

    def transport(self) -> httpx.MockTransport:
        return httpx.MockTransport(self._handle)

    def server_now(self) -> datetime:
        return self.clock.now() + SERVER_SKEW

    # test controls

    def script(self, path: str, *responses: httpx.Response | Exception) -> None:
        self.scripted.setdefault(path, []).extend(responses)

    def claim(self) -> Key:
        key = self._pending()
        key.state = "claimed"
        return key

    def revoke(self) -> None:
        for key in self.keys.values():
            if key.state == "claimed":
                key.state = "revoked"
        self.tokens.clear()

    def paths(self) -> list[str]:
        return [seen.path for seen in self.requests]

    def bodies(self, path: str) -> list[Any]:
        return [seen.body for seen in self.requests if seen.path == path]

    def _pending(self) -> Key:
        return next(key for key in self.keys.values() if key.state == "pending")

    # the API

    def _handle(self, request: httpx.Request) -> httpx.Response:
        path = request.url.path
        gzipped = request.headers.get("Content-Type") == "application/gzip"
        body = json.loads(request.content) if request.content and not gzipped else None
        self.requests.append(Seen(path, body, request.headers, self.clock.t))
        assert request.headers["User-Agent"].startswith("Signora-Player/")
        assert "Content-Encoding" not in request.headers  # uncompressed (sync-protocol.md §2)
        if self.scripted.get(path):
            scripted = self.scripted[path].pop(0)
            self.scripted_hits.append(len(self.requests) - 1)
            if isinstance(scripted, Exception):
                raise scripted
            return self._dated(scripted)
        if path.startswith("/device/v1/deployments/"):
            return self._dated(self._deployment(request))
        handler = {
            "/device/v1/release": self._release,
            "/device/v1/media-urls": self._media_urls,
            "/device/v1/sync-status": self._sync_status,
            "/device/v1/playback-events": self._playback_events,
            "/device/v1/pairing": self._pairing,
            "/device/v1/token/challenge": self._challenge,
            "/device/v1/token": self._token,
            "/device/v1/check-in": self._check_in,
            "/device/v1/logs": self._logs,
        }[path]
        return self._dated(handler(request, body))

    def _dated(self, response: httpx.Response) -> httpx.Response:
        response.headers["Date"] = format_datetime(self.server_now(), usegmt=True)
        return response

    def _pairing(self, request: httpx.Request, body: dict[str, Any]) -> httpx.Response:
        public_key = b64url_decode(body["publicKey"])
        Ed25519PublicKey.from_public_bytes(public_key)
        fingerprint = hashlib.sha256(public_key).hexdigest()
        key = self.keys.get(fingerprint)
        if key and key.state == "claimed":
            return problem(409, "device_has_credential")
        key = key or Key(public_key)
        self.keys[fingerprint] = key
        key.code = "".join(secrets.choice("0123456789ABCDEFGHJKMNPQRSTVWXYZ") for _ in range(8))
        key.expires_at = self.clock.t + 900
        self.issued.append(key.code)
        expires = self.server_now() + timedelta(seconds=900)
        return httpx.Response(
            201,
            json={
                "pairingId": str(uuid4()),
                "code": key.code,
                "displayCode": f"{key.code[:4]}-{key.code[4:]}",
                "expiresAt": expires.isoformat().replace("+00:00", "Z"),
                "pollIntervalSeconds": 5,
                "claimUrl": f"https://app.example.com/devices/claim#code={key.code}",
            },
        )

    def _challenge(self, request: httpx.Request, body: object) -> httpx.Response:
        assert body is None
        challenge_id = str(uuid4())
        nonce = base64.urlsafe_b64encode(secrets.token_bytes(32)).rstrip(b"=").decode()
        self.challenges[challenge_id] = nonce
        return httpx.Response(201, json={"challengeId": challenge_id, "nonce": nonce})

    def _token(self, request: httpx.Request, body: dict[str, Any]) -> httpx.Response:
        assert "Authorization" not in request.headers
        self.clock.t += self.token_delay
        nonce = self.challenges.pop(body["challengeId"], None)
        if nonce is None:
            return problem(401, "challenge_invalid")
        fingerprint = body["keyFingerprint"]
        key = self.keys.get(fingerprint)
        if key is None:
            return problem(401, "unknown_key")
        # The signed message, byte for byte as DeviceKeys.TokenMessage builds it.
        message = f"signora-device-token-v1\n{body['challengeId']}\n{nonce}\n{fingerprint}"
        try:
            Ed25519PublicKey.from_public_bytes(key.public_key).verify(
                b64url_decode(body["signature"]), message.encode()
            )
        except InvalidSignature:
            return problem(401, "challenge_invalid")
        if key.state == "revoked":
            return problem(403, "device_revoked")
        if key.state == "pending":
            if self.clock.t >= key.expires_at:
                return problem(410, "pairing_expired")
            return problem(409, "pairing_pending")
        token = base64.urlsafe_b64encode(secrets.token_bytes(32)).rstrip(b"=").decode()
        self.tokens[token] = (fingerprint, self.clock.t)
        self.issued.append(token)
        return httpx.Response(
            200,
            json={
                "accessToken": token,
                "expiresInSeconds": self.TOKEN_LIFETIME,
                "deviceId": str(key.device_id),
                "organizationId": str(ORGANIZATION),
            },
        )

    def _bearer(self, request: httpx.Request) -> httpx.Response | None:
        """The token check of the sync endpoints. Engine tests use a stub token the server never
        issued, so only the scheme is checked there."""
        if not request.headers.get("Authorization", "").startswith("Bearer "):
            return problem(401, "token_invalid")
        return None

    def _deployment(self, request: httpx.Request) -> httpx.Response:
        refused = self._bearer(request)
        if refused:
            return refused
        deployment_id = request.url.path.rsplit("/", 1)[1]
        body = self.manifests.get(deployment_id)
        if body is None:
            return problem(404, "deployment_not_assigned")
        etag = '"' + self.etags.get(deployment_id, hashlib.sha256(body).hexdigest()) + '"'
        if self.weak_etags:
            etag = "W/" + etag
        if request.headers.get("If-None-Match") == etag:
            return httpx.Response(304, headers={"ETag": etag})
        return httpx.Response(
            200, content=body, headers={"ETag": etag, "Content-Type": "application/json"}
        )

    def _release(self, request: httpx.Request, body: object) -> httpx.Response:
        refused = self._bearer(request)
        if refused:
            return refused
        if self.release is None:
            return httpx.Response(204)
        return httpx.Response(200, json=self.release)

    def _media_urls(self, request: httpx.Request, body: dict[str, Any]) -> httpx.Response:
        refused = self._bearer(request)
        if refused:
            return refused
        assert len(body["checksums"]) <= 100
        self.url_batches.append(len(body["checksums"]))
        expires = self.server_now() + timedelta(seconds=self.url_lifetime)
        urls, denied = [], []
        for checksum in body["checksums"]:
            digest = checksum.removeprefix("sha256:")
            if checksum in self.denied or digest not in self.storage.objects:
                denied.append(checksum)
                continue
            self.url_log.append((self.clock.t, digest))
            urls.append(
                {
                    "checksum": checksum,
                    "url": self.storage.sign(digest),
                    "sizeBytes": len(self.storage.objects[digest]),
                    "expiresAt": expires.isoformat().replace("+00:00", "Z"),
                }
            )
        return httpx.Response(200, json={"urls": urls, "denied": denied})

    def _sync_status(self, request: httpx.Request, body: dict[str, Any]) -> httpx.Response:
        return self._bearer(request) or httpx.Response(204)

    def _playback_events(self, request: httpx.Request, body: dict[str, Any]) -> httpx.Response:
        refused = self._bearer(request)
        if refused:
            return refused
        events = body["events"]
        if not 1 <= len(events) <= 1000:
            return problem(400, "validation_failed")
        self.playback_batches.append([event["id"] for event in events])
        accepted = duplicates = rejected = 0
        for event in events:
            if event["id"] in self.rejected_ids:
                rejected += 1
            elif event["id"] in self.played:
                duplicates += 1
            else:
                self.played[event["id"]] = event
                accepted += 1
        return httpx.Response(
            200, json={"accepted": accepted, "duplicates": duplicates, "rejected": rejected}
        )

    def sync_reports(self) -> list[dict[str, Any]]:
        return self.bodies("/device/v1/sync-status")

    def _check_in_release(self) -> dict[str, Any] | None:
        if self.release_in_check_in is True:
            return {"version": self.release["version"]} if self.release else None
        return self.release_in_check_in or None

    def _logs(self, request: httpx.Request, body: object) -> httpx.Response:
        refused = self._bearer(request)
        if refused:
            return refused
        command_id = request.url.params.get("commandId", "")
        if request.content[:2] != b"\x1f\x8b":
            return problem(400, "validation_failed")
        if command_id in self.log_uploads:
            return httpx.Response(200, json={"logId": self.log_uploads[command_id][0]})
        log_id = str(uuid4())
        self.log_uploads[command_id] = (log_id, request.content)
        return httpx.Response(201, json={"logId": log_id})

    def _check_in(self, request: httpx.Request, body: dict[str, Any]) -> httpx.Response:
        auth = request.headers.get("Authorization", "")
        token = auth.removeprefix("Bearer ")
        if token not in self.tokens:
            return problem(401, "token_invalid")
        if self.clock.t - self.tokens[token][1] >= self.TOKEN_LIFETIME:
            return problem(401, "token_expired")
        self.command_results += body.get("commandResults", [])
        commands, self.commands = self.commands, []
        return httpx.Response(
            200,
            json={
                "serverTime": self.server_now().isoformat().replace("+00:00", "Z"),
                "desired": self.desired,
                "release": self._check_in_release(),
                "commands": commands,
                "config": {
                    "checkInIntervalSeconds": 30,
                    "inventoryIntervalSeconds": 900,
                    "playbackUploadIntervalSeconds": 300,
                    "fallback": self.config_fallback,
                },
                "device": {"name": self.device_name, "rotation": self.rotation},
            },
        )


class _Chunks(httpx.AsyncByteStream):
    def __init__(self, content: bytes) -> None:
        self._content = content

    async def __aiter__(self) -> Any:
        for start in range(0, len(self._content), 65536):
            yield self._content[start : start + 65536]


class _StorageTransport(httpx.AsyncBaseTransport):
    def __init__(self, storage: "FakeStorage") -> None:
        self._storage = storage

    async def handle_async_request(self, request: httpx.Request) -> httpx.Response:
        answer = await self._storage._handle(request)
        return httpx.Response(
            answer.status_code, headers=answer.headers, stream=_Chunks(answer.content)
        )


class FakeStorage:
    """Object storage behind presigned URLs (sync-protocol.md §7): `GET /<hex>?sig=<n>`. It checks
    that the agent sends no credentials, honours `Range`, and refuses URLs that were never issued
    or have been expired by the test (403, as R2 does)."""

    def __init__(self, clock: FakeClock) -> None:
        self.clock = clock
        self.objects: dict[str, bytes] = {}  # hex → content
        self.valid: set[str] = set()
        self.requests: list[tuple[str, str | None]] = []  # (hex, Range header)
        self.statuses: dict[str, list[int]] = {}  # hex → statuses to answer instead, oldest first
        self.corrupt: dict[str, int] = {}  # hex → how many downloads return flipped bytes
        self.cut_at: dict[str, int] = {}  # hex → end the next response after this many bytes
        self.honor_range = True
        self.gates: dict[str, asyncio.Event] = {}  # hex → a response waits until it is set
        self.inflight = self.max_inflight = 0
        self._sigs = itertools.count(1)

    def transport(self) -> httpx.AsyncBaseTransport:
        # Not MockTransport: it reads the whole body before the client sees it.
        return _StorageTransport(self)

    def add(self, content: bytes) -> str:
        digest = hashlib.sha256(content).hexdigest()
        self.objects[digest] = content
        return digest

    def sign(self, digest: str) -> str:
        sig = str(next(self._sigs))
        self.valid.add(sig)
        return f"https://storage.example.com/{digest}?sig={sig}"

    def expire_urls(self) -> None:
        self.valid.clear()

    async def _handle(self, request: httpx.Request) -> httpx.Response:
        assert "Authorization" not in request.headers  # the URL is the authorization
        assert request.headers["Accept-Encoding"] == "identity"
        digest = request.url.path.lstrip("/")
        self.requests.append((digest, request.headers.get("Range")))
        self.inflight += 1
        self.max_inflight = max(self.max_inflight, self.inflight)
        try:
            gate = self.gates.get(digest)
            if gate:
                await gate.wait()
            await asyncio.sleep(0.005)  # lets parallel downloads overlap
            return self._answer(request, digest)
        finally:
            self.inflight -= 1

    def _answer(self, request: httpx.Request, digest: str) -> httpx.Response:
        if self.statuses.get(digest):
            return httpx.Response(self.statuses[digest].pop(0))
        if request.url.params.get("sig") not in self.valid:
            return httpx.Response(403)
        content = self.objects.get(digest)
        if content is None:
            return httpx.Response(404)
        if self.corrupt.get(digest):
            self.corrupt[digest] -= 1
            content = bytes(b ^ 0xFF for b in content)
        start = 0
        header = request.headers.get("Range")
        if header and self.honor_range:
            start = int(header.removeprefix("bytes=").removesuffix("-"))
            if start >= len(content):
                return httpx.Response(416)
        body = content[start:]
        if digest in self.cut_at:
            body = body[: self.cut_at.pop(digest)]
        if start:
            end = len(content) - 1
            return httpx.Response(
                206, content=body, headers={"Content-Range": f"bytes {start}-{end}/{len(content)}"}
            )
        return httpx.Response(200, content=body)


def problem(status: int, code: str, retry_after: str | None = None) -> httpx.Response:
    headers = {"Retry-After": retry_after} if retry_after else {}
    return httpx.Response(
        status,
        json={"type": f"https://signora.dev/errors/{code}", "status": status, "code": code},
        headers=headers,
    )


@pytest.hookimpl(tryfirst=True)
def pytest_pyfunc_call(pyfuncitem: pytest.Function) -> bool | None:
    """Runs `async def` tests in a fresh event loop, without a plugin."""
    if not inspect.iscoroutinefunction(pyfuncitem.obj):
        return None
    names = pyfuncitem._fixtureinfo.argnames
    kwargs = {name: pyfuncitem.funcargs[name] for name in names}
    asyncio.run(asyncio.wait_for(pyfuncitem.obj(**kwargs), TEST_TIMEOUT))
    return True


TEST_TIMEOUT = 30.0


@pytest.fixture(autouse=True)
def idle_uploader(request: pytest.FixtureRequest, monkeypatch: pytest.MonkeyPatch) -> None:
    """The agent's upload loop sleeps on the shared virtual clock, which would shift the timing
    other tests measure; only tests marked `playback_upload` (or `real_system`) run it."""
    if request.node.get_closest_marker("playback_upload") or request.node.get_closest_marker(
        "real_system"
    ):
        return

    async def idle(self: Any) -> None:
        await asyncio.Event().wait()

    monkeypatch.setattr("signora_agent.playback.PlaybackUploader.run", idle)


@pytest.fixture
def clock() -> FakeClock:
    return FakeClock()


@pytest.fixture
def server(clock: FakeClock) -> FakeServer:
    return FakeServer(clock)


@pytest.fixture
def run_dir() -> Iterator[Path]:
    """A short directory for Unix sockets: pytest's tmp_path can exceed the 108-byte limit."""
    path = Path(tempfile.mkdtemp(prefix="sa-", dir="/tmp"))
    yield path
    shutil.rmtree(path, ignore_errors=True)


@pytest.fixture(autouse=True)
def fake_system(request: pytest.FixtureRequest, monkeypatch: pytest.MonkeyPatch) -> dict[str, Any]:
    """Stable, fast stand-ins for the device probes; tests change `network` to move cables."""
    probes: dict[str, Any] = {"network": ETHERNET}
    if request.node.get_closest_marker("real_system"):
        return probes
    monkeypatch.setattr(system, "network", lambda: probes["network"])
    monkeypatch.setattr(
        system,
        "device_info",
        lambda version: {"model": "Raspberry Pi 4 Model B Rev 1.5", "macs": ["dc:a6:32:01:02:03"]},
    )
    monkeypatch.setattr(
        system,
        "health",
        lambda data_dir, display: {"cpuPercent": 1.0, "display": display},
    )
    monkeypatch.setattr(
        system,
        "inventory",
        lambda renderer, mpv: {"model": "Raspberry Pi 4", "rendererVersion": renderer},
    )
    monkeypatch.setattr(system, "boot_id", lambda: "5c1e0000-0000-0000-0000-000000000000")
    monkeypatch.setattr(system, "uptime_seconds", lambda: 100)
    monkeypatch.setattr(system, "clock_synced", lambda: False)
    return probes


async def eventually(check: Callable[[], object], timeout: float = 5.0) -> None:
    deadline = asyncio.get_running_loop().time() + timeout
    while not check():
        if asyncio.get_running_loop().time() > deadline:
            raise AssertionError("condition not met in time")
        await asyncio.sleep(0.001)


@pytest.fixture(name="eventually")
def eventually_fixture() -> Callable[..., object]:
    return eventually


@pytest.fixture(name="problem")
def problem_fixture() -> Callable[..., httpx.Response]:
    return problem
