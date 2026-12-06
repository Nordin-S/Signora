"""The agent against the fake device API: every branch of pairing, tokens, check-in and
revocation (sync-protocol.md §3, §4; player-spec.md §6.2; security.md TOK-5, PHYS-5)."""

import asyncio
import itertools
import json
import logging
from collections.abc import AsyncIterator, Callable
from contextlib import asynccontextmanager
from datetime import UTC, datetime, timedelta
from pathlib import Path
from typing import Any
from uuid import uuid4

import httpx
import pytest

from signora_agent import system
from signora_agent.api import DeviceApi
from signora_agent.checkin import clamp
from signora_agent.config import Settings
from signora_agent.identity import load_or_create
from signora_agent.ipc import RendererLink
from signora_agent.main import Agent
from signora_common.ipc import (
    Activated,
    ActivationFailed,
    Display,
    ItemError,
    Network,
    PlayEnded,
    ShowBlack,
    ShowIdle,
    ShowPairing,
    ShowPairingUnavailable,
    Status,
)

CHECK_IN = "/device/v1/check-in"
PAIRING = "/device/v1/pairing"
TOKEN = "/device/v1/token"
DEVICE_T0 = datetime(2026, 11, 20, 10, 0, tzinfo=UTC)
SETTINGS = Settings("https://device.example.com", "app.example.com")


class RecordingLink(RendererLink):
    """The IPC server without a socket: records every screen the agent asks for."""

    def __init__(self) -> None:
        super().__init__(Path("/nonexistent/agent.sock"))
        self.shown: list[Any] = []

    def show(self, screen: Any) -> None:
        if screen != self.screen:
            self.shown.append(screen)
        super().show(screen)

    def screens(self, kind: type) -> list[Any]:
        return [screen for screen in self.shown if isinstance(screen, kind)]


class ConfirmingLink(RecordingLink):
    """A connected renderer that confirms every `activate` (once `hold` is set, if given), and
    records the hashes."""

    def __init__(self, hold: asyncio.Event | None = None) -> None:
        super().__init__()
        self.activations: list[str] = []
        self._hold = hold
        self._confirming: set[asyncio.Future[None]] = set()  # asyncio keeps tasks weakly

    @property
    def connected(self) -> bool:
        return True

    def activate_and_wait(self, manifest_hash: str) -> asyncio.Future[Activated | ActivationFailed]:
        self.activations.append(manifest_hash)
        answer = super().activate_and_wait(manifest_hash)
        hold = self._hold

        async def confirm() -> None:
            if hold is not None:
                await hold.wait()
            if not answer.done():
                answer.set_result(Activated(manifest_hash=manifest_hash))

        task = asyncio.ensure_future(confirm())
        self._confirming.add(task)
        task.add_done_callback(self._confirming.discard)
        return answer


class Harness:
    def __init__(
        self, data_dir: Path, server: Any, clock: Any, link: RecordingLink | None = None
    ) -> None:
        self.data_dir = data_dir
        self.server = server
        self.clock = clock
        self.link = link or RecordingLink()
        self.api = DeviceApi(
            SETTINGS.api_base_url, "Signora-Player/1.0.0 (test)", transport=server.transport()
        )
        self.agent = Agent(
            SETTINGS,
            data_dir,
            self.api,
            self.link,
            clock,
            player_version="1.0.0",
            media_transport=server.storage.transport(),
        )
        self.task: asyncio.Task[Any] | None = None

    def fingerprint(self) -> str:
        return load_or_create(self.data_dir / "identity")[0].fingerprint

    def check_ins(self) -> list[dict[str, Any]]:
        return self.server.bodies(CHECK_IN)


@pytest.fixture
def harness(tmp_path: Path, server: Any, clock: Any) -> Callable[..., Any]:
    @asynccontextmanager
    async def start(link: RecordingLink | None = None) -> AsyncIterator[Harness]:
        h = Harness(tmp_path / "data", server, clock, link)
        h.task = asyncio.create_task(h.agent.run())
        try:
            yield h
        finally:
            h.task.cancel()
            with pytest.raises(asyncio.CancelledError):
                await h.task
            await h.api.aclose()

    return start


async def paired(h: Harness, eventually: Callable[..., Any]) -> None:
    """Claims the device once its code is on screen and waits for the idle screen."""
    await eventually(lambda: h.link.screens(ShowPairing))
    h.server.claim()
    await eventually(lambda: h.link.screens(ShowIdle))


async def test_first_boot_pairs_and_checks_in(harness: Any, eventually: Any) -> None:
    async with harness() as h:
        await eventually(lambda: h.link.screens(ShowPairing))
        pairing = h.link.screens(ShowPairing)[0]
        key_file = h.data_dir / "identity" / "device_key.pem"
        assert key_file.stat().st_mode & 0o777 == 0o600
        assert key_file.read_bytes().startswith(b"-----BEGIN PRIVATE KEY-----")  # PKCS#8
        request = h.server.bodies(PAIRING)[0]
        assert request["deviceInfo"]["macs"] == ["dc:a6:32:01:02:03"]
        assert pairing.dashboard_hint == "app.example.com"
        assert pairing.network.address == "10.0.0.12"

        await eventually(lambda: TOKEN in h.server.paths())  # polling: 409 pairing_pending
        h.server.claim()
        await eventually(lambda: h.link.screens(ShowIdle))

        idle = h.link.screens(ShowIdle)[0]
        assert idle == ShowIdle(
            device_name="Lobby TV",
            rotation=0,
            network=Network(kind="ethernet", address="10.0.0.12", ssid=None),
        )
        device = json.loads((h.data_dir / "identity" / "device.json").read_bytes())
        assert device["keyFingerprint"] == h.fingerprint()
        assert device["organizationId"] == "01937f4c-0000-7000-8000-000000000001"
        assert (h.data_dir / "state" / "agent-config.json").exists()


async def test_pairing_expiry_is_on_the_device_clock(harness: Any, eventually: Any) -> None:
    """The server's clock is three days ahead; the code still expires 15 minutes from now on
    the device's clock (player-spec.md §8)."""
    async with harness() as h:
        await eventually(lambda: h.link.screens(ShowPairing))
        pairing = h.link.screens(ShowPairing)[0]
        shown_at = h.server.requests[0].at
        expected = h.clock.now() - timedelta(seconds=h.clock.t - shown_at) + timedelta(minutes=15)
        # The Date header has whole seconds.
        assert abs((pairing.expires_at - expected).total_seconds()) <= 1


async def test_expired_code_is_replaced_with_the_same_key(harness: Any, eventually: Any) -> None:
    async with harness() as h:
        # Nobody claims: virtual time runs past the 15 minutes, /token answers 410.
        await eventually(lambda: len(h.server.bodies(PAIRING)) >= 2)
        first, second = h.server.bodies(PAIRING)[:2]
        assert first["publicKey"] == second["publicKey"]
        await eventually(lambda: len(h.link.screens(ShowPairing)) >= 2)
        codes = h.link.screens(ShowPairing)
        assert codes[0].display_code != codes[1].display_code
        # Straight from one code to the next: no black screen in between.
        assert not h.link.screens(ShowBlack)
        assert not h.link.screens(ShowPairingUnavailable)


async def test_pairing_rate_limited_without_a_code(
    harness: Any, eventually: Any, problem: Any, server: Any
) -> None:
    server.script(PAIRING, problem(429, "rate_limited", "120"))
    async with harness() as h:
        await eventually(lambda: h.link.screens(ShowPairingUnavailable))
        unavailable = h.link.screens(ShowPairingUnavailable)[0]
        # Retry-After, jittered ±10 % (sync-protocol.md §2), on the device's clock.
        after = (unavailable.retry_at - DEVICE_T0).total_seconds()
        assert 108 <= after <= 132
        await eventually(lambda: h.link.screens(ShowPairing))
        retried_at = h.server.requests[1].at
        assert retried_at == pytest.approx(after, abs=1)


async def test_pairing_rate_limited_keeps_the_last_code_until_it_expires(
    harness: Any, eventually: Any, problem: Any, server: Any
) -> None:
    async with harness() as h:
        await eventually(lambda: h.link.screens(ShowPairing))
        # The next /pairing (after 410) is refused for 20 minutes.
        server.script(PAIRING, problem(429, "rate_limited", "1200"))
        await eventually(lambda: h.link.screens(ShowPairingUnavailable), timeout=10)
        code = h.link.screens(ShowPairing)[0]
        unavailable = h.link.screens(ShowPairingUnavailable)[0]
        index = h.link.shown.index(unavailable)
        # The code stayed up until its expiry; only then the unavailable screen.
        assert h.link.shown[index - 1].display_code == code.display_code
        assert unavailable.retry_at > code.expires_at


async def test_pairing_survives_network_failures(
    harness: Any, eventually: Any, server: Any
) -> None:
    server.script(PAIRING, httpx.ConnectError("down"), httpx.ConnectError("down"))
    server.script(TOKEN, httpx.ReadTimeout("slow"))
    async with harness() as h:
        await paired(h, eventually)
        assert h.server.paths().count(PAIRING) == 3


async def test_network_change_updates_the_pairing_screen(
    harness: Any, eventually: Any, fake_system: dict[str, Any]
) -> None:
    async with harness() as h:
        await eventually(lambda: h.link.screens(ShowPairing))
        fake_system["network"] = Network(kind="none", address=None, ssid=None)
        await eventually(lambda: h.link.screen.network.kind == "none")
        assert h.link.screen.display_code == h.link.screens(ShowPairing)[0].display_code


async def test_restart_with_a_bound_key_skips_pairing(
    harness: Any, eventually: Any, server: Any
) -> None:
    async with harness() as h:
        await paired(h, eventually)
    server.requests.clear()
    # Offline at first: the last known name is on screen anyway.
    server.script(TOKEN, *[httpx.ConnectError("offline") for _ in range(3)])
    async with harness() as h:
        await eventually(lambda: h.link.screens(ShowIdle))
        assert h.link.screens(ShowIdle)[0].device_name == "Lobby TV"
        await eventually(lambda: h.check_ins())
        assert PAIRING not in h.server.paths()
        # A new token after the restart: tokens are never stored (TOK-5).
        assert h.server.paths()[:2] == ["/device/v1/token/challenge", TOKEN]
        assert not h.link.screens(ShowPairing)


async def test_lost_device_json_with_a_bound_key(
    harness: Any, eventually: Any, server: Any
) -> None:
    """409 device_has_credential on /pairing goes straight to /token."""
    async with harness() as h:
        await paired(h, eventually)
    (h.data_dir / "identity" / "device.json").unlink()
    server.requests.clear()
    async with harness() as h:
        await eventually(lambda: h.check_ins())
        assert (h.data_dir / "identity" / "device.json").exists()


@pytest.mark.parametrize("answer", ["pairing_pending", "unknown_key"])
async def test_boot_with_a_key_the_server_does_not_bind_pairs(
    harness: Any, eventually: Any, server: Any, problem: Any, answer: str
) -> None:
    async with harness() as h:
        await eventually(lambda: h.link.screens(ShowPairing))
    server.requests.clear()
    status = 409 if answer == "pairing_pending" else 401
    server.script(TOKEN, problem(status, answer))
    async with harness() as h:
        await eventually(lambda: PAIRING in h.server.paths())
        assert h.server.paths()[:3] == ["/device/v1/token/challenge", TOKEN, PAIRING]


async def test_token_is_refreshed_at_80_percent(harness: Any, eventually: Any, clock: Any) -> None:
    async with harness() as h:
        await paired(h, eventually)
        await eventually(lambda: clock.t > 3 * 900)
        tokens = [s for s in h.server.requests if s.path == TOKEN]
        check_ins = [s for s in h.server.requests if s.path == CHECK_IN]
        # No check-in was ever refused: every token was replaced before it expired.
        auths = [s.headers["Authorization"] for s in check_ins]
        issued = {
            auth: next(s.at for s in check_ins if s.headers["Authorization"] == auth)
            for auth in auths
        }
        for check_in in check_ins:
            age = check_in.at - issued[check_in.headers["Authorization"]]
            assert age < 0.8 * 900 + 60  # within one (jittered) interval past 80 %
        assert len(set(auths)) >= 3
        assert len(tokens) < len(check_ins)


async def test_401_refreshes_the_token_once(
    harness: Any, eventually: Any, server: Any, problem: Any
) -> None:
    async with harness() as h:
        await paired(h, eventually)
        server.script(CHECK_IN, problem(401, "token_expired"))
        await eventually(lambda: server.scripted_hits)
        # The virtual clock lets the loop spin: it can check in many more times after the retry
        # (#61), and a token can be refreshed for its age too. So the sequence is read from the
        # refused request on, not from the end of the log.
        refused = server.scripted_hits[0]
        await eventually(lambda: len(h.server.paths()) >= refused + 4)
        paths = h.server.paths()
        # Refused, refreshed, retried once.
        assert paths[refused : refused + 4] == [
            CHECK_IN,
            "/device/v1/token/challenge",
            TOKEN,
            CHECK_IN,
        ]
        refused_auth = h.server.requests[refused].headers["Authorization"]
        assert h.server.requests[refused + 3].headers["Authorization"] != refused_auth


async def test_a_second_401_backs_off_instead_of_looping(
    harness: Any, eventually: Any, server: Any, problem: Any, clock: Any
) -> None:
    async with harness() as h:
        await paired(h, eventually)
        before = h.server.paths().count(TOKEN)
        server.script(CHECK_IN, problem(401, "token_invalid"), problem(401, "token_invalid"))
        start = len(clock.sleeps)
        await eventually(lambda: h.server.paths().count(CHECK_IN) >= 4 + before)
        # One refresh for the failed check-in, no more.
        tokens_during = h.server.paths().count(TOKEN) - before
        assert tokens_during == 1
        assert clock.sleeps[start] >= 15  # check-in backoff: base 30 s x random(0.5, 1)


async def test_revoked_device_wipes_and_pairs_again_with_a_new_key(
    harness: Any, eventually: Any, server: Any
) -> None:
    async with harness() as h:
        await paired(h, eventually)
        old = h.fingerprint()
        for name in ("cache/sha256", "deployments/abc"):
            (h.data_dir / name).mkdir(parents=True, exist_ok=True)
            (h.data_dir / name / "f").write_bytes(b"x")
        (h.data_dir / "active").symlink_to("deployments/abc")
        (h.data_dir / "releases").mkdir()
        server.revoke()
        await eventually(lambda: len(h.link.screens(ShowPairing)) >= 2)

        # Idle, then black for the wipe, then the new code.
        shown = h.link.shown
        idle = max(i for i, screen in enumerate(shown) if isinstance(screen, ShowIdle))
        second = shown.index(h.link.screens(ShowPairing)[1])
        assert any(isinstance(screen, ShowBlack) for screen in shown[idle:second])
        for name in ("cache", "deployments", "active", "state"):
            assert not (h.data_dir / name).exists() and not (h.data_dir / name).is_symlink()
        assert (h.data_dir / "releases").exists()  # the player release stays
        assert h.fingerprint() != old
        assert not (h.data_dir / "identity" / "device.json").exists()
        keys = {body["publicKey"] for body in h.server.bodies(PAIRING)}
        assert len(keys) == 2


async def test_revoked_while_pairing_wipes(
    harness: Any, eventually: Any, server: Any, problem: Any
) -> None:
    async with harness() as h:
        await eventually(lambda: TOKEN in h.server.paths())
        old = h.fingerprint()
        server.script(TOKEN, problem(403, "device_revoked"))
        await eventually(lambda: h.link.screens(ShowBlack))
        await eventually(lambda: len({b["publicKey"] for b in h.server.bodies(PAIRING)}) == 2)
        assert h.fingerprint() != old


NOT_A_WIPE = [
    (400, "validation_failed"),
    (401, "token_invalid"),
    (403, "forbidden"),
    (403, "asset_not_allowed"),
    (404, "not_found"),
    (409, "pairing_pending"),
    (410, "pairing_expired"),
    (429, "rate_limited"),
    (500, "internal_error"),
    (503, "unavailable"),
]


@pytest.mark.parametrize(("status", "code"), NOT_A_WIPE, ids=[c for _, c in NOT_A_WIPE])
async def test_no_other_check_in_response_wipes(
    harness: Any, eventually: Any, server: Any, problem: Any, status: int, code: str
) -> None:
    async with harness() as h:
        await paired(h, eventually)
        (h.data_dir / "cache").mkdir(exist_ok=True)
        fingerprint = h.fingerprint()
        before = len(h.link.shown)
        server.script(CHECK_IN, *[problem(status, code) for _ in range(3)])
        count = len(h.check_ins())
        await eventually(lambda: len(h.check_ins()) >= count + 5)
        assert h.fingerprint() == fingerprint
        assert (h.data_dir / "cache").exists()
        assert not any(isinstance(screen, ShowBlack) for screen in h.link.shown[before:])


@pytest.mark.parametrize(("status", "code"), [(403, "forbidden"), (500, "internal_error")])
async def test_no_other_token_response_wipes(
    harness: Any, eventually: Any, server: Any, problem: Any, status: int, code: str
) -> None:
    async with harness() as h:
        await paired(h, eventually)
    fingerprint = h.fingerprint()
    server.script(TOKEN, problem(status, code), problem(status, code))
    async with harness() as h:
        await eventually(lambda: len(h.check_ins()) >= 1)
        assert h.fingerprint() == fingerprint


async def test_check_in_payload(harness: Any, eventually: Any, clock: Any) -> None:
    async with harness() as h:
        h.link.status = Status(
            state="idle",
            manifest_hash=None,
            item_id=None,
            display=Display(connected=True, width=1920, height=1080, refresh_hz=60.0),
        )
        await paired(h, eventually)
        await eventually(lambda: len(h.check_ins()) >= 2)
        first, second = h.check_ins()[:2]
        assert first["playerVersion"] == "1.0.0"
        assert first["status"] == "idle"
        assert first["clockSynced"] is False
        assert first["bootId"].startswith("5c1e")
        assert first["deviceTime"].endswith("Z")
        assert first["active"] is None and first["previous"] is None
        assert first["sync"]["state"] == "idle"
        assert first["commandResults"] == []
        assert first["health"]["display"] == {
            "connected": True,
            "width": 1920,
            "height": 1080,
            "refreshHz": 60.0,
        }
        # Inventory after boot, then only every 15 minutes.
        assert first["inventory"] is not None
        assert second["inventory"] is None


async def test_first_check_in_waits_a_random_spread_and_then_jitters(
    harness: Any, eventually: Any, clock: Any
) -> None:
    async with harness() as h:
        await paired(h, eventually)
        await eventually(lambda: len(h.check_ins()) >= 4)
        times = [s.at for s in h.server.requests if s.path == CHECK_IN][:4]
        gaps = [b - a for a, b in itertools.pairwise(times)]
        assert all(27 <= gap <= 33 for gap in gaps)
        assert len(set(gaps)) > 1


async def test_check_in_backs_off_while_offline(
    harness: Any, eventually: Any, server: Any, clock: Any
) -> None:
    async with harness() as h:
        await paired(h, eventually)
        server.script(CHECK_IN, *[httpx.ConnectError("offline") for _ in range(8)])
        count = len(h.check_ins())
        await eventually(lambda: len(h.check_ins()) >= count + 9)
        times = [s.at for s in h.server.requests if s.path == CHECK_IN][count:]
        gaps = [b - a for a, b in itertools.pairwise(times)]
        assert max(gaps) <= 300  # capped at 5 minutes
        assert gaps[5] > gaps[0]


async def test_rename_updates_the_idle_screen(harness: Any, eventually: Any, server: Any) -> None:
    async with harness() as h:
        await paired(h, eventually)
        server.device_name, server.rotation = "Front desk", 90
        await eventually(lambda: h.link.screen.device_name == "Front desk")
        assert h.link.screen.rotation == 90


async def test_nothing_secret_in_the_logs(
    harness: Any, eventually: Any, server: Any, caplog: pytest.LogCaptureFixture, problem: Any
) -> None:
    caplog.set_level(logging.DEBUG)
    async with harness() as h:
        await paired(h, eventually)
        server.script(CHECK_IN, problem(401, "token_expired"))
        await eventually(lambda: len(h.check_ins()) >= 3)
        pem = (h.data_dir / "identity" / "device_key.pem").read_text()
    secrets = [*server.issued, *(f"{c[:4]}-{c[4:]}" for c in server.issued if len(c) == 8)]
    assert len(server.issued) >= 2
    for secret in secrets:
        assert secret not in caplog.text
    for line in pem.splitlines()[1:-1]:
        assert line not in caplog.text


async def test_oversized_reports_are_clamped_before_sending(
    harness: Any, eventually: Any, monkeypatch: pytest.MonkeyPatch
) -> None:
    """A check-in over any limit is rejected whole (api-spec.md §8.2), so the agent clamps."""
    interface = {
        "name": "eth0\u202e" + "x" * 300,
        "mac": "dc:a6:32:01:02:03",
        "ipv4": [f"10.0.0.{i}" for i in range(20)],
        "wifiSsid": None,
        "signalDbm": None,
    }
    huge = {
        "model": "Pi\n" + "m" * 500,
        "serial": None,
        "rendererVersion": None,
        "network": [interface] * 20,
        "edid": None,
        "modes": [f"{w}x1080@60" + "p" * 190 for w in range(200)],
    }
    monkeypatch.setattr(system, "inventory", lambda renderer, mpv: huge)
    async with harness() as h:
        await paired(h, eventually)
        await eventually(lambda: h.check_ins())
        inventory = h.check_ins()[0]["inventory"]

    assert inventory["model"] == "Pi" + "m" * 198
    assert len(inventory["network"]) <= 8
    assert all(len(i["ipv4"]) <= 8 for i in inventory["network"])
    assert all(len(i["name"]) <= 200 and "\u202e" not in i["name"] for i in inventory["network"])
    assert len(inventory["modes"]) <= 64
    assert len(json.dumps(inventory, separators=(",", ":"))) <= 16 * 1024
    assert inventory["serial"] is None  # nulls stay explicit


def test_clamp_keeps_nulls_and_numbers() -> None:
    payload = {"a": None, "b": 1.5, "c": [None], "d": {"e": "x" * 201}}
    assert clamp(payload) == {"a": None, "b": 1.5, "c": [None], "d": {"e": "x" * 200}}


async def test_clock_step_keeps_the_countdown_right(
    harness: Any, eventually: Any, clock: Any
) -> None:
    """NTP corrects the wall clock by an hour while a code is shown (no RTC on a Pi 4): the
    screen's expiry moves with it, so the countdown still shows the time left."""
    async with harness() as h:
        await eventually(lambda: h.link.screens(ShowPairing))
        first = h.link.screens(ShowPairing)[0]
        left = (first.expires_at - clock.now()).total_seconds()
        clock.step = timedelta(hours=1)
        await eventually(
            lambda: h.link.screen.expires_at > first.expires_at + timedelta(minutes=59)
        )
        shown = h.link.screen
        assert shown.display_code == first.display_code
        assert (shown.expires_at - clock.now()).total_seconds() <= left
        assert (shown.expires_at - clock.now()).total_seconds() > 0


async def test_drift_does_not_resend_the_pairing_screen(
    harness: Any, eventually: Any, clock: Any
) -> None:
    async with harness() as h:
        await eventually(lambda: TOKEN in h.server.paths())
        clock.step = timedelta(seconds=1)  # within CLOCK_STEP
        polls = len(h.server.bodies(TOKEN))
        await eventually(lambda: len(h.server.bodies(TOKEN)) >= polls + 3)
        assert len(h.link.screens(ShowPairing)) == 1


async def test_pairing_poll_is_jittered(harness: Any, eventually: Any) -> None:
    async with harness() as h:
        await eventually(lambda: len(h.server.bodies(TOKEN)) >= 6)
        times = [s.at for s in h.server.requests if s.path == TOKEN][:6]
    gaps = [b - a for a, b in itertools.pairwise(times)]
    assert all(4.5 <= gap <= 5.5 for gap in gaps)
    assert len(set(gaps)) > 1


async def test_claimed_code_leaves_the_screen_before_the_first_check_in(
    harness: Any, eventually: Any, server: Any
) -> None:
    server.script(CHECK_IN, *[httpx.ConnectError("offline") for _ in range(5)])
    async with harness() as h:
        await eventually(lambda: h.link.screens(ShowPairing))
        server.claim()
        await eventually(lambda: isinstance(h.link.screen, ShowBlack))
        await eventually(lambda: len(h.check_ins()) >= 3)
        assert isinstance(h.link.screen, ShowBlack)  # never back to the spent code
        await eventually(lambda: h.link.screens(ShowIdle))


async def test_a_new_pairing_forgets_the_old_name(
    harness: Any, eventually: Any, server: Any, problem: Any
) -> None:
    """PAIR-3: after pairing again the screen must name the new claim, never the old one."""
    async with harness() as h:
        await paired(h, eventually)
    state = h.data_dir / "state" / "agent-config.json"
    assert state.exists()
    server.requests.clear()
    server.keys.clear()  # the server no longer knows this key: 401 unknown_key
    server.device_name = "Back office"
    async with harness() as h:
        await eventually(lambda: PAIRING in h.server.paths())
        assert not state.exists()
        h.server.claim()
        await eventually(lambda: getattr(h.link.screen, "device_name", None) == "Back office")
        after_pairing = h.link.shown[h.link.shown.index(h.link.screens(ShowPairing)[0]) :]
        assert all(s.device_name == "Back office" for s in after_pairing if isinstance(s, ShowIdle))


async def test_a_401_retry_reports_a_fresh_device_time(
    harness: Any, eventually: Any, server: Any, problem: Any
) -> None:
    async with harness() as h:
        await paired(h, eventually)
        server.token_delay = 20.0
        server.script(CHECK_IN, problem(401, "token_expired"))
        count = len(h.check_ins())
        await eventually(lambda: len(h.check_ins()) >= count + 2)
        refused, retried = h.check_ins()[count : count + 2]
        assert retried["deviceTime"] > refused["deviceTime"]


def publish_manifest(server: Any, files: list[bytes]) -> dict[str, str]:
    """A one-image-per-file deployment on the fake server; returns `desired` as sent."""
    import hashlib
    from uuid import uuid4

    items = []
    for content in files:
        digest = server.storage.add(content)
        items.append(
            {
                "id": str(uuid4()),
                "advertisementId": str(uuid4()),
                "type": "image",
                "asset": {
                    "checksum": f"sha256:{digest}",
                    "mimeType": "image/jpeg",
                    "sizeBytes": len(content),
                    "width": 1920,
                    "height": 1080,
                    "durationMs": None,
                    "rendition": "image_1080p",
                },
                "durationSeconds": 10,
                "fit": "contain",
                "background": "#000000",
            }
        )
    deployment_id = str(uuid4())
    body = json.dumps(
        {
            "schemaVersion": 1,
            "deploymentId": deployment_id,
            "deploymentVersion": 1,
            "campaignId": None,
            "createdAt": "2026-11-15T10:00:00.000Z",
            "display": {"rotation": 0, "width": 1920, "height": 1080},
            "fallback": None,
            "items": items,
        },
        separators=(",", ":"),
    ).encode()
    server.manifests[deployment_id] = body
    return {
        "deploymentId": deployment_id,
        "manifestHash": "sha256:" + hashlib.sha256(body).hexdigest(),
    }


async def test_a_desired_manifest_is_synced_and_the_check_in_repeats_the_report(
    harness: Any, eventually: Any, server: Any
) -> None:
    server.desired = publish_manifest(server, [b"a" * 5000, b"b" * 9000])
    async with harness() as h:
        await paired(h, eventually)
        digests = list(server.storage.objects)
        await eventually(
            lambda: all((h.data_dir / "cache" / "sha256" / f"{d}.jpg").exists() for d in digests)
        )
        await eventually(lambda: h.check_ins()[-1]["sync"]["state"] == "staged")
        sync = h.check_ins()[-1]["sync"]
        assert sync["manifestHash"] == server.desired["manifestHash"]
        assert sync["errorCode"] is None
        await eventually(lambda: server.sync_reports()[-1]["state"] == "staged")
        # Real tokens, as issued by /token, were used for every sync call.
        for seen in server.requests:
            if seen.path in ("/device/v1/media-urls", "/device/v1/sync-status"):
                assert seen.headers["Authorization"].removeprefix("Bearer ") in server.tokens


async def test_a_restart_reports_active_once_the_renderer_confirms_it(
    harness: Any, eventually: Any, server: Any
) -> None:
    """The boot resume (sync-protocol.md §8.2): after a restart, `active` is reported again, but
    only once the renderer has confirmed it is playing it."""
    server.desired = publish_manifest(server, [b"e" * 5000])
    wanted = server.desired["manifestHash"]
    async with harness(ConfirmingLink()) as h:
        await paired(h, eventually)
        await eventually(lambda: (h.check_ins()[-1]["active"] or {}).get("manifestHash") == wanted)
    server.requests.clear()
    hold = asyncio.Event()
    link = ConfirmingLink(hold)
    async with harness(link) as h:
        await eventually(lambda: len(h.check_ins()) >= 2 and link.activations)
        assert set(link.activations) == {wanted}  # asked again while unanswered
        assert all(check_in["active"] is None for check_in in h.check_ins())  # not confirmed
        hold.set()
        await eventually(lambda: (h.check_ins()[-1]["active"] or {}).get("manifestHash") == wanted)


async def test_check_ins_go_on_while_a_download_is_stuck(
    harness: Any, eventually: Any, server: Any
) -> None:
    server.desired = publish_manifest(server, [b"c" * 5000])
    gate = asyncio.Event()
    server.storage.gates[next(iter(server.storage.objects))] = gate
    async with harness() as h:
        await paired(h, eventually)
        await eventually(lambda: server.storage.requests)
        count = len(h.check_ins())
        await eventually(lambda: len(h.check_ins()) >= count + 3)  # not delayed by the download
        assert h.check_ins()[-1]["sync"]["state"] == "downloading"
        gate.set()
        await eventually(lambda: h.check_ins()[-1]["sync"]["state"] == "staged")


async def test_a_revoked_device_stops_syncing_and_loses_its_cache(
    harness: Any, eventually: Any, server: Any
) -> None:
    server.desired = publish_manifest(server, [b"d" * 5000])
    async with harness() as h:
        await paired(h, eventually)
        await eventually(lambda: h.check_ins()[-1]["sync"]["state"] == "staged")
        server.revoke()
        await eventually(lambda: len(h.link.screens(ShowPairing)) >= 2)
        assert not (h.data_dir / "cache").exists() and not (h.data_dir / "state").exists()


@pytest.mark.playback_upload
async def test_proof_of_play_is_persisted_uploaded_and_reported(
    harness: Any, eventually: Any
) -> None:
    """A real session: what the link persists reaches the server, and the check-in carries the
    last playback error and the dropped count."""
    event = PlayEnded(
        id=uuid4(),
        deployment_id=uuid4(),
        manifest_hash="sha256:" + "a" * 64,
        item_id=uuid4(),
        advertisement_id=uuid4(),
        asset_checksum="sha256:" + "b" * 64,
        started_at=DEVICE_T0,
        ended_at=DEVICE_T0 + timedelta(seconds=15),
        duration_ms=15000,
        status="completed",
        error_code=None,
        clock_synced=True,
    )
    async with harness() as h:
        await paired(h, eventually)
        await eventually(lambda: h.link.playback is not None)
        playback = h.link.playback
        assert playback is not None
        assert await playback.store([event]) == [event.id]
        await eventually(lambda: str(event.id) in h.server.played)
        assert h.server.played[str(event.id)]["durationMs"] == 15000
        await eventually(lambda: playback.buffered() == 0)

        h.link._item_error(
            ItemError(
                item_id=event.item_id,
                checksum=event.asset_checksum,
                code="decode_failed",
                detail=None,
            )
        )
        # A check-in already in flight was built before the error: wait for one that carries it.
        await eventually(lambda: any(c.get("lastPlaybackError") for c in h.check_ins()))
        last = next(c for c in h.check_ins() if c.get("lastPlaybackError"))
        assert last["lastPlaybackError"]["code"] == "decode_failed"
        assert last["lastPlaybackError"]["itemId"] == str(event.item_id)
        assert last["currentItem"] is None
        assert last["health"]["droppedPlaybackEvents"] == 0


async def test_commands_are_run_once_and_their_results_ride_the_next_check_ins(
    harness: Any, eventually: Any, monkeypatch: pytest.MonkeyPatch
) -> None:
    """A reboot: the result goes up first, the reboot follows the check-in that returned 200, a
    redelivery of the same command is ignored (sync-protocol.md §10)."""
    from signora_agent import commands

    reboots: list[int] = []
    monkeypatch.setattr(commands, "_reboot", lambda: reboots.append(len(h.check_ins())))
    reboot_id, unknown_id = str(uuid4()), str(uuid4())
    async with harness() as h:
        await paired(h, eventually)
        h.server.commands = [
            {"id": reboot_id, "type": "reboot", "payload": {}},
            {"id": unknown_id, "type": "wipe", "payload": {}},
        ]
        await eventually(lambda: reboots)
        assert h.server.command_results == [
            {"commandId": reboot_id, "status": "succeeded", "result": {}},
            {
                "commandId": unknown_id,
                "status": "failed",
                "result": {"error": "unsupported_command"},
            },
        ]
        # Reported in the check-in after the one that delivered the commands, then rebooted.
        sent_in = next(i for i, b in enumerate(h.check_ins()) if b["commandResults"])
        assert reboots == [sent_in + 1]
        # Taken once: not repeated in later check-ins.
        count = len(h.check_ins())
        h.server.commands = [{"id": reboot_id, "type": "reboot", "payload": {}}]  # redelivered
        await eventually(lambda: len(h.check_ins()) > count + 2)
        assert all(not b["commandResults"] for b in h.check_ins()[sent_in + 1 :])
        assert len(h.server.command_results) == 2
