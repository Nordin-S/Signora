"""A fake device API (api-spec.md §8.1, §8.2) and a virtual clock for the agent's tests.

The fake keeps the server's side of pairing honestly: it verifies every signature over the exact
signed message, issues codes and tokens, and expires them on its own clock. Tests claim, revoke
or script responses, then assert on the requests it saw.
"""

import asyncio
import base64
import hashlib
import inspect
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
        # path → responses to send instead of the normal one, oldest first
        self.scripted: dict[str, list[httpx.Response | Exception]] = {}
        self.device_name = "Lobby TV"
        self.rotation = 0
        self.issued: list[str] = []  # every token and code handed out, for the log checks
        self.token_delay = 0.0  # virtual seconds each /token takes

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
        body = json.loads(request.content) if request.content else None
        self.requests.append(Seen(path, body, request.headers, self.clock.t))
        assert request.headers["User-Agent"].startswith("Signora-Player/")
        assert "Content-Encoding" not in request.headers  # uncompressed (sync-protocol.md §2)
        if self.scripted.get(path):
            scripted = self.scripted[path].pop(0)
            if isinstance(scripted, Exception):
                raise scripted
            return self._dated(scripted)
        handler = {
            "/device/v1/pairing": self._pairing,
            "/device/v1/token/challenge": self._challenge,
            "/device/v1/token": self._token,
            "/device/v1/check-in": self._check_in,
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

    def _check_in(self, request: httpx.Request, body: dict[str, Any]) -> httpx.Response:
        auth = request.headers.get("Authorization", "")
        token = auth.removeprefix("Bearer ")
        if token not in self.tokens:
            return problem(401, "token_invalid")
        if self.clock.t - self.tokens[token][1] >= self.TOKEN_LIFETIME:
            return problem(401, "token_expired")
        return httpx.Response(
            200,
            json={
                "serverTime": self.server_now().isoformat().replace("+00:00", "Z"),
                "desired": None,
                "release": None,
                "commands": [],
                "config": {
                    "checkInIntervalSeconds": 30,
                    "inventoryIntervalSeconds": 900,
                    "playbackUploadIntervalSeconds": 300,
                    "fallback": None,
                },
                "device": {"name": self.device_name, "rotation": self.rotation},
            },
        )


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
