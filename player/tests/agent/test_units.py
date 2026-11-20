import asyncio
import errno
import hashlib
import json
from pathlib import Path
from uuid import UUID

import httpx
import pytest
from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PublicKey

from signora_agent import identity, main, system, watchdog
from signora_agent.api import ApiError, DeviceApi, Unreachable
from signora_agent.config import ConfigError, ServerState, intervals, load_settings
from signora_agent.ipc import RendererLink
from signora_agent.timing import Backoff, Clock
from signora_common.ipc import (
    Display,
    Hello,
    Network,
    ShowBlack,
    ShowIdle,
    Status,
    decode_agent_message,
    encode,
)

# identity (sync-protocol.md §3.1, §3.3)


def test_key_is_generated_once_as_pkcs8_with_mode_0600(tmp_path: Path) -> None:
    first, created = identity.load_or_create(tmp_path / "identity")
    again, created_again = identity.load_or_create(tmp_path / "identity")

    assert created and not created_again
    assert first.fingerprint == again.fingerprint
    path = tmp_path / "identity" / "device_key.pem"
    assert path.stat().st_mode & 0o777 == 0o600
    assert (tmp_path / "identity").stat().st_mode & 0o777 == 0o700
    key = serialization.load_pem_private_key(path.read_bytes(), None)
    assert path.read_bytes().startswith(b"-----BEGIN PRIVATE KEY-----")
    raw = key.public_key().public_bytes(serialization.Encoding.Raw, serialization.PublicFormat.Raw)
    assert first.fingerprint == hashlib.sha256(raw).hexdigest()
    assert len(first.fingerprint) == 64 and first.fingerprint == first.fingerprint.lower()
    assert "PRIVATE" not in repr(first)


def test_damaged_key_is_replaced(tmp_path: Path) -> None:
    (tmp_path / "identity").mkdir()
    (tmp_path / "identity" / "device_key.pem").write_bytes(b"garbage")

    _, created = identity.load_or_create(tmp_path / "identity")

    assert created


def test_token_signature_matches_the_server_message_byte_for_byte(tmp_path: Path) -> None:
    device, _ = identity.load_or_create(tmp_path)
    challenge = UUID("0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b")
    nonce = "q83vEjRWeJA_-q83vEjRWeJA_q83vEjRWeJA_q83vEg"  # base64url as received, unpadded

    signature = device.token_signature(challenge, nonce)

    assert "=" not in signature
    message = (
        b"signora-device-token-v1\n0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b\n"
        + nonce.encode()
        + b"\n"
        + device.fingerprint.encode()
    )
    raw = signature + "=" * (-len(signature) % 4)
    import base64

    Ed25519PublicKey.from_public_bytes(device.public_key).verify(
        base64.urlsafe_b64decode(raw), message
    )


def test_device_json(tmp_path: Path) -> None:
    device, _ = identity.load_or_create(tmp_path)
    clock = Clock()
    device_id = UUID("0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b")
    organization = UUID("0193a1b2-c3d4-7e5f-8a9b-000000000001")

    identity.record_device(tmp_path, device_id, organization, device, clock.now())
    written = (tmp_path / "device.json").read_bytes()
    identity.record_device(tmp_path, device_id, organization, device, clock.now())

    assert (tmp_path / "device.json").read_bytes() == written  # unchanged: not rewritten
    record = json.loads(written)
    assert record["deviceId"] == str(device_id)
    assert record["keyFingerprint"] == device.fingerprint
    assert record["pairedAt"].endswith("Z")


def test_wipe_removes_identity_content_and_state_but_not_releases(tmp_path: Path) -> None:
    for name in ("identity", "state", "deployments/x", "cache/sha256", "releases/1.0.0", "screens"):
        (tmp_path / name).mkdir(parents=True)
        (tmp_path / name / "f").write_bytes(b"x")
    (tmp_path / "active").symlink_to("deployments/x")
    (tmp_path / "previous").symlink_to("deployments/gone")  # dangling

    identity.wipe(tmp_path)
    identity.wipe(tmp_path)  # idempotent: a wipe cut short by power loss is finished later

    assert sorted(p.name for p in tmp_path.iterdir()) == ["releases", "screens"]


def test_a_transient_read_error_keeps_the_key(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    """EIO or EACCES must not cost the device its identity: the agent fails and systemd
    restarts it."""
    first, _ = identity.load_or_create(tmp_path)
    original = Path.read_bytes

    def failing(path: Path) -> bytes:
        if path.name == identity.KEY_FILE:
            raise OSError(errno.EIO, "I/O error")
        return original(path)

    monkeypatch.setattr(Path, "read_bytes", failing)
    with pytest.raises(OSError):
        identity.load_or_create(tmp_path)
    monkeypatch.undo()
    assert identity.load_or_create(tmp_path)[0].fingerprint == first.fingerprint


def test_wipe_deletes_the_key_last() -> None:
    assert identity.WIPED[-1] == "identity"


# api


def _api(handler: object) -> DeviceApi:
    return DeviceApi(
        "https://device.example.com",
        "Signora-Player/1.0.0 (test)",
        transport=httpx.MockTransport(handler),
    )  # type: ignore[arg-type]


def test_problem_codes_and_retry_after() -> None:
    def handler(request: httpx.Request) -> httpx.Response:
        return httpx.Response(
            429,
            json={"status": 429, "code": "rate_limited"},
            headers={"Retry-After": "42", "Date": "Fri, 20 Nov 2026 10:00:00 GMT"},
        )

    async def scenario() -> ApiError:
        with pytest.raises(ApiError) as raised:
            await _api(handler).post("/device/v1/pairing", {})
        return raised.value

    error = asyncio.run(scenario())
    assert (error.status, error.code, error.retry_after, error.retryable) == (
        429,
        "rate_limited",
        42.0,
        True,
    )


def test_retry_after_as_a_date_uses_the_server_clock() -> None:
    def handler(request: httpx.Request) -> httpx.Response:
        return httpx.Response(
            503,
            headers={
                "Retry-After": "Fri, 20 Nov 2026 10:02:00 GMT",
                "Date": "Fri, 20 Nov 2026 10:00:00 GMT",
            },
        )

    async def scenario() -> ApiError:
        with pytest.raises(ApiError) as raised:
            await _api(handler).post("/device/v1/check-in", {})
        return raised.value

    error = asyncio.run(scenario())
    assert error.retry_after == 120.0
    assert error.code == "unknown"
    assert not error.revoked


@pytest.mark.parametrize("value", ["²", "1.5", "-3", "soon"])
def test_odd_retry_after_is_ignored(value: str) -> None:
    def handler(request: httpx.Request) -> httpx.Response:
        return httpx.Response(429, headers=[(b"Retry-After", value.encode())])

    async def scenario() -> ApiError:
        with pytest.raises(ApiError) as raised:
            await _api(handler).post("/device/v1/pairing", {})
        return raised.value

    assert asyncio.run(scenario()).retry_after is None


def test_only_403_device_revoked_is_revoked() -> None:
    assert ApiError(403, "device_revoked").revoked
    assert not ApiError(403, "forbidden").revoked
    assert not ApiError(401, "device_revoked").revoked


def test_network_errors_name_no_secret() -> None:
    def handler(request: httpx.Request) -> httpx.Response:
        raise httpx.ConnectError("refused")

    async def scenario() -> None:
        await _api(handler).post("/device/v1/check-in", {}, token="SECRET-TOKEN")

    with pytest.raises(Unreachable) as raised:
        asyncio.run(scenario())
    assert "SECRET" not in str(raised.value)


def test_bearer_token_and_uncompressed_json() -> None:
    seen: list[httpx.Request] = []

    def handler(request: httpx.Request) -> httpx.Response:
        seen.append(request)
        return httpx.Response(
            200, json={"ok": True}, headers={"Date": "Fri, 20 Nov 2026 10:00:00 GMT"}
        )

    reply = asyncio.run(_api(handler).post("/device/v1/check-in", {"x": "y" * 20000}, token="t0k"))

    assert reply.body == {"ok": True}
    assert reply.date is not None and reply.date.year == 2026
    assert seen[0].headers["Authorization"] == "Bearer t0k"
    assert "Content-Encoding" not in seen[0].headers
    assert json.loads(seen[0].content) == {"x": "y" * 20000}


# config


def _toml(tmp_path: Path, text: str) -> Path:
    path = tmp_path / "signora.toml"
    path.write_text(text)
    return path


def test_settings(tmp_path: Path) -> None:
    settings = load_settings(
        _toml(
            tmp_path,
            'api_base_url = "https://device.example.com/"\ndashboard_hint = "app.example.com"\n',
        )
    )
    assert settings.api_base_url == "https://device.example.com"
    assert not settings.allow_insecure_http


@pytest.mark.parametrize(
    "text",
    [
        'api_base_url = "http://device.example.com"\ndashboard_hint = "app.example.com"\n',
        'api_base_url = "ftp://device.example.com"\ndashboard_hint = "app.example.com"\n',
        'api_base_url = "https://device.example.com"\ndashboard_hint = "app example"\n',
        'api_base_url = "https://device.example.com"\n',
        "not toml =",
    ],
)
def test_bad_settings_are_refused(tmp_path: Path, text: str) -> None:
    with pytest.raises(ConfigError):
        load_settings(_toml(tmp_path, text))


def test_http_needs_the_dev_flag(tmp_path: Path) -> None:
    settings = load_settings(
        _toml(
            tmp_path,
            'api_base_url = "http://localhost:5080"\ndashboard_hint = "localhost"\n'
            "allow_insecure_http = true\n",
        )
    )
    assert settings.allow_insecure_http


def test_missing_settings_file(tmp_path: Path) -> None:
    with pytest.raises(ConfigError):
        load_settings(tmp_path / "missing.toml")


def test_intervals_are_bounded() -> None:
    assert intervals({}).check_in == 30
    assert intervals({"checkInIntervalSeconds": 1}).check_in == 5
    assert intervals({"checkInIntervalSeconds": True}).check_in == 30
    assert intervals({"inventoryIntervalSeconds": 10**9}).inventory == 86400


def test_server_state_persists(tmp_path: Path) -> None:
    path = tmp_path / "state" / "agent-config.json"
    state = ServerState(path)
    state.update({"checkInIntervalSeconds": 60}, {"name": "Lobby", "rotation": 0})

    loaded = ServerState(path)
    loaded.load()

    assert loaded.config == {"checkInIntervalSeconds": 60}
    assert loaded.device == {"name": "Lobby", "rotation": 0}
    path.write_text("{broken")
    broken = ServerState(path)
    broken.load()
    assert broken.device is None


# timing


def test_backoff_has_full_jitter_and_a_cap() -> None:
    backoff = Backoff(Clock(), 30, 300)
    delays = [backoff.next() for _ in range(10)]
    assert 15 <= delays[0] <= 30
    assert all(delay <= 300 for delay in delays)
    assert delays[-1] >= 150
    assert 6.3 <= backoff.next(7.0) <= 7.7  # Retry-After, jittered ±10 %
    backoff.reset()
    assert backoff.next() <= 30


# system


@pytest.mark.parametrize(
    ("raw", "mac"),
    [
        ("DC:A6:32:01:02:03", "dc:a6:32:01:02:03"),
        ("dc-a6-32-01-02-03", "dc:a6:32:01:02:03"),
        ("00:00:00:00:00:00", None),
        ("dc:a6:32:01:02", None),
        ("", None),
    ],
)
def test_macs_are_lowercase_colon_form(raw: str, mac: str | None) -> None:
    assert system.normalize_mac(raw) == mac


def test_nmcli_ssid() -> None:
    assert system.parse_nmcli_ssid("no:Other\nyes:Caf\\:e\\\\x\n") == "Caf:e\\x"
    assert system.parse_nmcli_ssid("no:Other\n") is None


def test_plain_text_strips_controls_and_format_characters() -> None:
    assert system.plain_text("Pi‮ 4\n\x1b[2J", 100) == "Pi 4[2J"
    assert system.plain_text("x" * 300, 200) == "x" * 200
    assert system.plain_text("\x00", 10) is None
    assert system.plain_text(None, 10) is None


def _edid() -> bytes:
    edid = bytearray(128)
    edid[:8] = b"\x00\xff\xff\xff\xff\xff\xff\x00"
    # "SAM": S=19, A=1, M=13
    edid[8:10] = ((19 << 10) | (1 << 5) | 13).to_bytes(2, "big")
    edid[10:12] = (0x7071).to_bytes(2, "little")
    # 1920x1080@60: pixel clock 148.5 MHz, blanking 280 x 45
    timing = bytearray(18)
    timing[0:2] = (14850).to_bytes(2, "little")
    timing[2], timing[3], timing[4] = 1920 & 0xFF, 280 & 0xFF, (1920 >> 8) << 4 | (280 >> 8)
    timing[5], timing[6], timing[7] = 1080 & 0xFF, 45, (1080 >> 8) << 4
    edid[54:72] = timing
    edid[72:90] = b"\x00\x00\x00\xfc\x00" + b"LS43TEST\n     "
    edid[90:108] = b"\x00\x00\x00\xff\x00" + b"H4ZN000123\n  "
    return bytes(edid)


def test_edid() -> None:
    assert system.parse_edid(_edid()) == {
        "manufacturer": "SAM",
        "model": "LS43TEST",
        "serial": "H4ZN000123",
        "preferredMode": "1920x1080@60",
    }
    assert system.parse_edid(b"\x00" * 128) is None


@pytest.mark.real_system
def test_real_probes_do_not_fail(tmp_path: Path) -> None:
    """On any machine: a value or None, never an exception."""
    info = system.device_info("1.0.0")
    assert all(system.normalize_mac(mac) == mac for mac in info.get("macs", []))
    assert len(info.get("macs", [])) <= 8
    assert isinstance(system.network(), Network)
    display = {"connected": False, "width": None, "height": None, "refreshHz": None}
    assert system.health(tmp_path, display)["diskTotalBytes"] > 0
    inventory = system.inventory("1.0.0", None)
    assert len(json.dumps(inventory)) < 16 * 1024


# IPC server (player-spec.md §8)

IDLE = ShowIdle(
    device_name="Lobby", rotation=0, network=Network(kind="none", address=None, ssid=None)
)
STATUS = Status(
    state="idle",
    manifest_hash=None,
    item_id=None,
    display=Display(connected=False, width=None, height=None, refresh_hz=None),
)
HELLO = Hello(renderer_version="1.0.0", mpv_version="0.40.0", pid=812)


def test_ipc_server(run_dir: Path) -> None:
    async def scenario() -> None:
        socket = run_dir / "agent.sock"
        link = RendererLink(socket)
        link.show(IDLE)  # asked for before any renderer is connected
        await link.start()
        assert socket.stat().st_mode & 0o777 == 0o660
        try:
            reader, writer = await asyncio.open_unix_connection(socket)
            # The current screen arrives on connect.
            assert decode_agent_message(await reader.readline()) == IDLE
            writer.write(b'{"type": "nonsense"}\n' + encode(HELLO) + encode(STATUS))
            await writer.drain()
            for _ in range(200):
                if link.status is not None:
                    break
                await asyncio.sleep(0.01)
            assert link.hello == HELLO and link.status == STATUS
            link.show(IDLE)  # unchanged: not sent again
            link.show(ShowBlack())
            assert decode_agent_message(await reader.readline()) == ShowBlack()

            # A second renderer replaces the first and gets the current screen.
            reader2, writer2 = await asyncio.open_unix_connection(socket)
            assert decode_agent_message(await reader2.readline()) == ShowBlack()
            assert await reader.read() == b""  # the old connection is closed
            writer2.close()
            for _ in range(200):
                if not link.connected:
                    break
                await asyncio.sleep(0.01)
            assert not link.connected and link.status is None
            writer.close()
        finally:
            await link.close()

    asyncio.run(scenario())


# watchdog (player-spec.md §6.3)


def test_a_wedged_operation_withholds_the_watchdog(monkeypatch: pytest.MonkeyPatch) -> None:
    async def scenario() -> list[str]:
        notes: list[str] = []
        monkeypatch.setattr(main, "WATCHDOG_INTERVAL", 0.01)
        pinger = asyncio.create_task(main.watchdog_loop(notes.append))
        await asyncio.sleep(0.05)
        healthy = len(notes)
        with watchdog.busy("statvfs"):
            monkeypatch.setattr(watchdog.time, "monotonic", lambda: real() + 121)
            await asyncio.sleep(0.05)
            wedged = len(notes)
        monkeypatch.setattr(watchdog.time, "monotonic", real)
        await asyncio.sleep(0.05)
        pinger.cancel()
        assert healthy > 0
        assert wedged - healthy <= 1  # at most the tick already under way
        return notes

    import time as time_module

    real = time_module.monotonic
    notes = asyncio.run(scenario())
    assert notes[-1] == "WATCHDOG=1"  # pinging again once nothing is wedged


def test_wedged_names_the_operation() -> None:
    import time as time_module

    with watchdog.busy("wipe"):
        assert watchdog.wedged() is None
        assert watchdog.wedged(time_module.monotonic() + 121) == "wipe"
    assert watchdog.wedged(time_module.monotonic() + 1000) is None
