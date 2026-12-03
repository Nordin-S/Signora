"""The agent against the real API (issue #46): pair, get claimed, check in, get revoked, wipe
and pair again with a new key (security.md TOK-5, TOK-6, PHYS-5, PAIR-3).

Everything it needs runs isolated, on free ports, and is removed afterwards: a PostgreSQL and a
mock IdP container of its own (never the shared dev stack), the migrations applied as
signora_owner, and the API started with `dotnet run`. It needs Docker and the .NET SDK, so it
runs only when SIGNORA_PLAYER_IT=1:

    SIGNORA_PLAYER_IT=1 uv run pytest tests/agent/test_integration.py
"""

import asyncio
import contextlib
import json
import logging
import os
import secrets
import signal
import socket
import sqlite3
import subprocess
import time
from collections.abc import Iterator
from datetime import UTC, datetime, timedelta
from http.cookies import SimpleCookie
from pathlib import Path
from typing import Any
from uuid import uuid4

import httpx
import pytest

from signora_agent import system
from signora_agent.api import DeviceApi
from signora_agent.config import Settings
from signora_agent.db import Database
from signora_agent.identity import load_or_create
from signora_agent.ipc import RendererLink
from signora_agent.main import Agent
from signora_agent.playback import ProofOfPlay
from signora_agent.timing import Clock
from signora_common.ipc import PlayEnded, ShowBlack, ShowIdle, ShowPairing

REPO = Path(__file__).resolve().parents[3]
# The images of docker-compose.dev.yml, pinned the same way.
POSTGRES_IMAGE = (
    "postgres:18.7@sha256:2ea8630df176ad090ec92136dee850397c5af8781e4bcf2e4162593691c61bbc"
)
GARAGE_IMAGE = (
    "dxflrs/garage:v2.5.0@sha256:677e5b758e4425a325b811c425c026bf35a4bf42f7ddbaa773de3f4fd779a5a5"
)
GARAGE_KEY_ID = "GK0a51b86f1a7e3af942524e45"  # docker-compose.dev.yml, with its secret file
GARAGE_RPC_SECRET = "4f353832081150d06eab5451e67db0170ddb347328a4597d0e962b01289625d1"
IDP_IMAGE = (
    "ghcr.io/navikt/mock-oauth2-server:6.1.5"
    "@sha256:d88e445d55c4ff6eed59b02d86adfece47d985233b1616fb712669b98328c8a2"
)
OWNER = {"email": "owner@example.com", "email_verified": True, "name": "IT Owner"}

pytestmark = [
    pytest.mark.real_system,
    pytest.mark.skipif(
        os.environ.get("SIGNORA_PLAYER_IT") != "1",
        reason="needs Docker and the .NET SDK; set SIGNORA_PLAYER_IT=1",
    ),
]


def free_port() -> int:
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


def wait_for(check: Any, what: str, timeout: float = 180.0) -> Any:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        with contextlib.suppress(Exception):
            if result := check():
                return result
        time.sleep(0.5)
    raise AssertionError(f"timed out waiting for {what}")


def run(*command: str) -> str:
    """Runs `command` in the repository; a failure shows its output."""
    result = subprocess.run(command, cwd=REPO, capture_output=True, text=True)
    if result.returncode != 0:
        output = result.stdout[-3000:] + result.stderr[-3000:]
        raise AssertionError(f"{command[:3]} failed:\n{output}")
    return result.stdout.strip()


def docker(*args: str) -> str:
    return run("docker", *args)


def secret(name: str) -> str:
    return (REPO / "infrastructure/dev/secrets" / name).read_text().strip()


@pytest.fixture
def stack() -> Iterator[dict[str, Any]]:
    tag = secrets.token_hex(4)
    pg, idp, api, health, s3 = (free_port() for _ in range(5))
    containers: list[str] = []
    process: subprocess.Popen[bytes] | None = None
    try:
        containers.append(
            docker(
                "run", "-d", "--rm", "--name", f"signora-it-pg-{tag}",
                "-e", "POSTGRES_USER=postgres", "-e", "POSTGRES_PASSWORD=postgres",
                "-p", f"127.0.0.1:{pg}:5432",
                "-v", f"{REPO}/infrastructure/database/init:/docker-entrypoint-initdb.d:ro",
                "-v", f"{REPO}/infrastructure/dev/secrets/postgres_owner_password:"
                "/run/secrets/postgres_owner_password:ro",
                "-v", f"{REPO}/infrastructure/dev/secrets/postgres_app_password:"
                "/run/secrets/postgres_app_password:ro",
                POSTGRES_IMAGE,
            )
        )  # fmt: skip
        containers.append(
            docker(
                "run", "-d", "--rm", "--name", f"signora-it-idp-{tag}",
                "-p", f"127.0.0.1:{idp}:8080", IDP_IMAGE,
            )
        )  # fmt: skip
        # Garage for the log bundles (POST /logs stores them in the bucket).
        containers.append(
            docker(
                "run", "-d", "--rm", "--name", f"signora-it-s3-{tag}",
                "-e", f"GARAGE_RPC_SECRET={GARAGE_RPC_SECRET}",
                "-e", f"GARAGE_DEFAULT_ACCESS_KEY={GARAGE_KEY_ID}",
                "-e", f"GARAGE_DEFAULT_SECRET_KEY={secret('storage_secret_key')}",
                "-e", "GARAGE_DEFAULT_BUCKET=signora-media",
                "-p", f"127.0.0.1:{s3}:3900",
                "-v", f"{REPO}/infrastructure/dev/garage.toml:/etc/garage.toml:ro",
                GARAGE_IMAGE, "/garage", "server", "--single-node", "--default-bucket",
            )
        )  # fmt: skip
        wait_for(
            lambda: (
                subprocess.run(
                    [
                        "docker",
                        "exec",
                        containers[0],
                        "pg_isready",
                        "-h",
                        "127.0.0.1",
                        "-d",
                        "signora",
                    ],
                    capture_output=True,
                ).returncode
                == 0
            ),
            "PostgreSQL",
        )
        wait_for(
            lambda: "signora-media" in docker("exec", containers[2], "/garage", "bucket", "list"),
            "Garage",
        )
        database = f"Host=localhost;Port={pg};Database=signora"
        owner = f"{database};Username=signora_owner;Password={secret('postgres_owner_password')}"
        app = f"{database};Username=signora_app;Password={secret('postgres_app_password')}"
        run("dotnet", "tool", "restore")
        run("dotnet", "restore", "--locked-mode")  # the committed lock files, as CI restores
        run("dotnet", "ef", "database", "update", "--project", "packages/shared/Signora.Core",
            "--connection", owner)  # fmt: skip
        base = f"http://localhost:{api}"
        process = subprocess.Popen(
            ["dotnet", "run", "--project", "apps/api/Signora.Api", "--no-launch-profile"],
            cwd=REPO,
            env={
                **os.environ,
                "ASPNETCORE_ENVIRONMENT": "Development",
                "Urls": f"{base};http://localhost:{health}",
                "ConnectionStrings__Signora": app,
                "Storage__ServiceUrl": f"http://localhost:{s3}",
                "Signora__PublicAppUrl": base,
                "Oidc__Authority": f"http://localhost:{idp}/default",
                "Bootstrap__OrganizationName": "IT AB",
                "Bootstrap__OwnerEmail": OWNER["email"],
            },
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            start_new_session=True,  # its own process group: stopped whole below
        )
        wait_for(lambda: httpx.get(f"{base}/healthz").status_code == 200, "the API", 300)
        wait_for(lambda: httpx.get(f"http://localhost:{idp}/isalive").status_code == 200, "IdP")
        yield {"base": base}
    finally:
        if process is not None:
            with contextlib.suppress(ProcessLookupError):
                os.killpg(process.pid, signal.SIGTERM)
            try:
                process.wait(30)
            except subprocess.TimeoutExpired:
                os.killpg(process.pid, signal.SIGKILL)
        for container in containers:
            subprocess.run(["docker", "rm", "-f", container], capture_output=True)


class Dashboard:
    """The owner's browser, reduced to what claim and revoke need: the session and the
    antiforgery token (api-spec.md §3)."""

    def __init__(self, base: str) -> None:
        self.base = base
        self.cookies: dict[str, str] = {}
        self.client = httpx.Client(follow_redirects=False, timeout=30)

    def _send(self, method: str, url: str, **kwargs: Any) -> httpx.Response:
        headers = kwargs.pop("headers", {})
        if self.cookies:
            headers["Cookie"] = "; ".join(f"{k}={v}" for k, v in self.cookies.items())
        response = self.client.request(method, url, headers=headers, **kwargs)
        for header in response.headers.get_list("set-cookie"):
            for name, morsel in SimpleCookie(header).items():
                self.cookies[name] = morsel.value
        return response

    def sign_in(self) -> None:
        login = self._send("GET", f"{self.base}/auth/login")
        assert login.status_code == 302, login.status_code
        form = {"username": "it-owner", "claims": json.dumps(OWNER)}
        signed_in = self._send("POST", login.headers["Location"], data=form)
        assert signed_in.status_code == 302, signed_in.status_code
        callback = self._send("GET", signed_in.headers["Location"])
        assert callback.status_code == 302, callback.status_code
        assert self._send("GET", f"{self.base}/api/v1/me").status_code == 200

    def get(self, path: str) -> httpx.Response:
        return self._send("GET", f"{self.base}/api/v1{path}")

    def post(self, path: str, body: dict[str, Any]) -> httpx.Response:
        return self._send(
            "POST",
            f"{self.base}/api/v1{path}",
            json=body,
            headers={"X-XSRF-TOKEN": self.cookies["XSRF-TOKEN"], "Origin": self.base},
        )


class RecordingLink(RendererLink):
    def __init__(self, run_dir: Path) -> None:
        super().__init__(run_dir / "agent.sock")
        self.shown: list[Any] = []

    def show(self, screen: Any) -> None:
        if screen != self.screen:
            self.shown.append(screen)
        super().show(screen)

    def last(self, kind: type) -> Any:
        return next((s for s in reversed(self.shown) if isinstance(s, kind)), None)


def test_buffered_proof_of_play_is_uploaded_in_batches_and_checked_by_the_server(
    stack: dict[str, Any], tmp_path: Path, run_dir: Path, caplog: pytest.LogCaptureFixture
) -> None:
    """Events in the buffer (left by an earlier run) are uploaded once the device is claimed, in
    batches of at most 1000, and the real endpoint answers `200` to all of them. They name a
    deployment this device was never given, so the server rejects every one (security.md DEV-5)
    and the agent still removes them: a `200` is the answer for the whole batch (sync-protocol.md
    §11)."""
    base = stack["base"]
    dashboard = Dashboard(base)
    dashboard.sign_in()
    data_dir = tmp_path / "data"
    settings = Settings(base, "localhost", allow_insecure_http=True)
    now = datetime.now(UTC)
    events = [
        PlayEnded(
            id=uuid4(),
            deployment_id=uuid4(),
            manifest_hash="sha256:" + "a" * 64,
            item_id=uuid4(),
            advertisement_id=uuid4(),
            asset_checksum="sha256:" + "b" * 64,
            started_at=now - timedelta(seconds=15 * (1200 - i)),
            ended_at=now - timedelta(seconds=15 * (1200 - i) - 15),
            duration_ms=15000,
            status="completed",
            error_code=None,
            clock_synced=True,
        )
        for i in range(1200)
    ]
    database = Database(data_dir / "state" / "agent.db")
    ProofOfPlay(database, Clock(), data_dir).add(events)
    database.close()
    caplog.set_level(logging.INFO, logger="signora_agent.playback")

    def buffered() -> int:
        with contextlib.closing(sqlite3.connect(data_dir / "state" / "agent.db")) as connection:
            return connection.execute("SELECT COUNT(*) FROM playback_event").fetchone()[0]

    async def scenario() -> None:
        link = RecordingLink(run_dir)
        api = DeviceApi(base, "Signora-Player/0.1.0 (integration test)")
        agent = asyncio.create_task(
            Agent(settings, data_dir, api, link, Clock(), player_version="0.1.0").run()
        )
        try:
            deadline = asyncio.get_running_loop().time() + 90
            while not link.last(ShowPairing):
                assert asyncio.get_running_loop().time() < deadline, "no pairing code"
                await asyncio.sleep(0.2)
            claim = await asyncio.to_thread(
                dashboard.post,
                "/devices/claim",
                {"code": link.last(ShowPairing).display_code, "name": "Playback TV", "rotation": 0},
            )
            assert claim.status_code == 201, claim.text
            deadline = asyncio.get_running_loop().time() + 90
            while await asyncio.to_thread(buffered) > 0:
                assert asyncio.get_running_loop().time() < deadline, "the buffer never emptied"
                await asyncio.sleep(0.5)
        finally:
            agent.cancel()
            with contextlib.suppress(asyncio.CancelledError):
                await agent
            await api.aclose()

    asyncio.run(scenario())
    uploaded = [r.getMessage() for r in caplog.records if r.getMessage().startswith("uploaded")]
    assert uploaded == [
        "uploaded 1000 playback events (accepted 0, duplicates 0, rejected 1000)",
        "uploaded 200 playback events (accepted 0, duplicates 0, rejected 200)",
    ]


def test_pair_claim_check_in_revoke_and_pair_again(
    stack: dict[str, Any], tmp_path: Path, run_dir: Path
) -> None:
    base = stack["base"]
    dashboard = Dashboard(base)
    dashboard.sign_in()
    data_dir = tmp_path / "data"
    settings = Settings(base, "localhost", allow_insecure_http=True)

    async def until(check: Any, what: str, timeout: float = 90.0) -> Any:
        deadline = asyncio.get_running_loop().time() + timeout
        while asyncio.get_running_loop().time() < deadline:
            if result := check():
                return result
            await asyncio.sleep(0.2)
        raise AssertionError(f"timed out waiting for {what}")

    async def scenario() -> None:
        link = RecordingLink(run_dir)
        api = DeviceApi(base, "Signora-Player/0.1.0 (integration test)")
        agent = asyncio.create_task(
            Agent(settings, data_dir, api, link, Clock(), player_version="0.1.0").run()
        )
        try:
            pairing = await until(lambda: link.last(ShowPairing), "a pairing code")
            first_key = load_or_create(data_dir / "identity")[0].fingerprint
            claim = await asyncio.to_thread(
                dashboard.post,
                "/devices/claim",
                {"code": pairing.display_code, "name": "Integration TV", "rotation": 90},
            )
            assert claim.status_code == 201, claim.text
            device_id = claim.json()["id"]

            # Claimed: the token exchange succeeds, the first check-in names the device.
            idle = await until(lambda: link.last(ShowIdle), "the idle screen")
            assert (idle.device_name, idle.rotation) == ("Integration TV", 90)
            assert json.loads((data_dir / "identity/device.json").read_text())["deviceId"] == (
                device_id
            )
            (data_dir / "cache").mkdir(exist_ok=True)

            revoke = await asyncio.to_thread(dashboard.post, f"/devices/{device_id}/revoke", {})
            assert revoke.status_code in (200, 204), revoke.text

            # Next check-in 401, next token 403 device_revoked: wipe, new key, new code.
            await until(lambda: link.last(ShowBlack), "the wipe", timeout=120)
            again = await until(
                lambda: (
                    (p := link.last(ShowPairing)) and p.display_code != pairing.display_code and p
                ),
                "a new code",
            )
            assert again.display_code != pairing.display_code
            assert not (data_dir / "cache").exists()
            assert load_or_create(data_dir / "identity")[0].fingerprint != first_key
        finally:
            agent.cancel()
            with contextlib.suppress(asyncio.CancelledError):
                await agent
            await api.aclose()

    asyncio.run(scenario())


class FastClock(Clock):
    """Real time, but check-ins every second, so the commands are seen quickly."""

    def jittered(self, seconds: float) -> float:
        return 1.0


def test_reboot_and_upload_logs_commands_run_once_against_the_real_api(
    stack: dict[str, Any],
    tmp_path: Path,
    run_dir: Path,
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    """Both commands from the dashboard (api-spec.md §4.2): the log bundle is stored by the real
    `/logs` (security.md DEV-4: one per command) and listed with its size, the reboot is
    reported `succeeded` to the server before the device reboots, and neither runs twice."""
    from signora_agent import commands

    base = stack["base"]
    dashboard = Dashboard(base)
    dashboard.sign_in()
    data_dir = tmp_path / "data"
    settings = Settings(base, "localhost", allow_insecure_http=True)
    # Not this machine's journal, and never a real reboot.
    journalctl = tmp_path / "journalctl"
    journalctl.write_text(
        "#!/bin/sh\n"
        'echo \'{"__REALTIME_TIMESTAMP":"1000","MESSAGE":"hello from the test journal"}\'\n'
    )
    journalctl.chmod(0o755)
    monkeypatch.setattr(commands, "JOURNALCTL", str(journalctl))
    reboots: list[str] = []  # the command's status on the server when the device rebooted
    device: dict[str, str] = {}

    boot = {"n": 0}
    monkeypatch.setattr(system, "boot_id", lambda: f"boot-{boot['n']}")

    def reboot() -> None:
        boot["n"] += 1  # the machine went down and came back
        listed = dashboard.get(f"/devices/{device['id']}/commands").json()["items"]
        reboots.append(next(c["status"] for c in listed if c["type"] == "reboot"))

    monkeypatch.setattr(commands, "_reboot", reboot)

    async def until(check: Any, what: str, timeout: float = 90.0) -> Any:
        deadline = asyncio.get_running_loop().time() + timeout
        while asyncio.get_running_loop().time() < deadline:
            if result := await asyncio.to_thread(check):
                return result
            await asyncio.sleep(0.2)
        raise AssertionError(f"timed out waiting for {what}")

    async def scenario() -> None:
        link = RecordingLink(run_dir)
        api = DeviceApi(base, "Signora-Player/0.1.0 (integration test)")
        agent = asyncio.create_task(
            Agent(settings, data_dir, api, link, FastClock(), player_version="0.1.0").run()
        )
        try:
            pairing = await until(lambda: link.last(ShowPairing), "a pairing code")
            claim = await asyncio.to_thread(
                dashboard.post,
                "/devices/claim",
                {"code": pairing.display_code, "name": "Command TV", "rotation": 0},
            )
            assert claim.status_code == 201, claim.text
            device["id"] = claim.json()["id"]
            await until(lambda: link.last(ShowIdle), "the first check-in")

            issued = []
            for body in ({"type": "upload_logs", "payload": {"sinceHours": 2}}, {"type": "reboot"}):
                answer = await asyncio.to_thread(
                    dashboard.post, f"/devices/{device['id']}/commands", body
                )
                assert answer.status_code == 201, answer.text
                issued.append(answer.json()["id"])

            def done() -> list[dict[str, Any]] | None:
                items = dashboard.get(f"/devices/{device['id']}/commands").json()["items"]
                return items if all(c["status"] == "succeeded" for c in items) else None

            items = await until(done, "both commands to succeed")
            assert {c["id"] for c in items} == set(issued)
            logged = next(c for c in items if c["type"] == "upload_logs")
            uploads = dashboard.get(f"/devices/{device['id']}/log-uploads").json()["items"]
            assert [(u["id"], u["commandId"]) for u in uploads] == [
                (logged["result"]["logId"], logged["id"])
            ]
            assert uploads[0]["sizeBytes"] > 20  # a gzip file, not empty
            await asyncio.sleep(5)  # a few more check-ins: nothing runs twice
            assert reboots == ["succeeded"]
            assert len(dashboard.get(f"/devices/{device['id']}/log-uploads").json()["items"]) == 1
        finally:
            agent.cancel()
            with contextlib.suppress(asyncio.CancelledError):
                await agent
            await api.aclose()

    asyncio.run(scenario())
