"""Player self-update (sync-protocol.md §12 steps 1-6; security.md REL-1, REL-2, REL-6): the
`Updater` against the fake device API and fake storage, with real bundles (tar + zstd) signed with
a throwaway Ed25519 key."""

import asyncio
import base64
import io
import json
import os
import subprocess
import tarfile
from collections.abc import Callable
from pathlib import Path
from typing import Any

import httpx
import pytest
from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey

from signora_agent import releases
from signora_agent.api import DeviceApi
from signora_agent.config import Settings
from signora_agent.ipc import RendererLink
from signora_agent.main import Agent
from signora_agent.releases import ReleaseState, read_state, write_state
from signora_agent.timing import Clock
from signora_agent.updater import Updater
from signora_common.ipc import Display, Status

OLD = "1.0.0"
NEW = "1.1.0"
KEY_ID = "release-test"
DISPLAY = Display(connected=True, width=1920, height=1080, refresh_hz=60.0)


def tar_bytes(members: Callable[[tarfile.TarFile], None]) -> bytes:
    buffer = io.BytesIO()
    with tarfile.open(fileobj=buffer, mode="w", format=tarfile.PAX_FORMAT) as tar:
        members(tar)
    return buffer.getvalue()


def add_file(tar: tarfile.TarFile, name: str, data: bytes = b"", mode: int = 0o644) -> None:
    info = tarfile.TarInfo(name)
    info.size, info.mode = len(data), mode
    tar.addfile(info, io.BytesIO(data))


def add_other(tar: tarfile.TarFile, name: str, kind: bytes, target: str = "") -> None:
    info = tarfile.TarInfo(name)
    info.type, info.linkname, info.mode = kind, target, 0o644
    tar.addfile(info)


def zstd(data: bytes) -> bytes:
    return subprocess.run(["zstd", "-c", "-q"], input=data, capture_output=True, check=True).stdout


def good_members(version: str = NEW) -> Callable[[tarfile.TarFile], None]:
    def build(tar: tarfile.TarFile) -> None:
        add_file(tar, "./VERSION", f"{version}\n".encode())
        add_file(tar, "./bin/signora-agent", b"#!/bin/sh\n", 0o755)
        add_file(tar, "./bin/signora-renderer", b"#!/bin/sh\n", 0o755)
        add_file(tar, "./python/bin/python3.13", b"\x7fELF" + os.urandom(20000), 0o755)
        add_other(tar, "./python/bin/python3", tarfile.SYMTYPE, "python3.13")
        add_file(tar, "./site-packages/signora_agent/__init__.py", b"")

    return build


def bundle(version: str = NEW, extra: Callable[[tarfile.TarFile], None] | None = None) -> bytes:
    def build(tar: tarfile.TarFile) -> None:
        good_members(version)(tar)
        if extra:
            extra(tar)

    return zstd(tar_bytes(build))


class StubTokens:
    def __init__(self) -> None:
        self.invalidated = 0

    async def get(self) -> str:
        return "stub-token"

    def invalidate(self, refused: str | None = None) -> None:
        self.invalidated += 1


class Rig:
    def __init__(self, tmp_path: Path, server: Any, clock: Any) -> None:
        self.server, self.clock = server, clock
        self.data_dir = tmp_path / "data"
        self.releases = self.data_dir / "releases"
        self.keys = tmp_path / "keys"
        self.keys.mkdir()
        self.key = Ed25519PrivateKey.generate()
        self.add_key(KEY_ID, self.key)
        make_release(self.releases, OLD)
        os.symlink(OLD, self.releases / "current")
        self.link = RendererLink(Path("/nonexistent/agent.sock"))
        self.restarts = 0
        self.api = DeviceApi(
            "https://device.example.com", "Signora-Player/1.0.0 (test)", server.transport()
        )
        self.media = httpx.AsyncClient(
            transport=server.storage.transport(), headers={"Accept-Encoding": "identity"}
        )
        self.updater = Updater(
            self.api,
            StubTokens(),  # type: ignore[arg-type]
            clock,
            self.link,
            self.data_dir,
            self.media,
            version=OLD,
            started=clock.monotonic(),
            keys_dir=self.keys,
            restart=self.restart,
        )

    async def restart(self) -> None:
        self.restarts += 1

    def add_key(self, key_id: str, key: Ed25519PrivateKey) -> None:
        pem = key.public_key().public_bytes(
            serialization.Encoding.PEM, serialization.PublicFormat.SubjectPublicKeyInfo
        )
        (self.keys / f"{key_id}.pub").write_bytes(pem)

    def publish(
        self,
        content: bytes,
        *,
        version: str = NEW,
        key: Ed25519PrivateKey | None = None,
        key_id: str = KEY_ID,
        sha256: str | None = None,
        size: int | None = None,
    ) -> str:
        digest = self.server.storage.add(content)
        sha = sha256 or digest
        message = f"signora-release-v1\n{version}\n{sha}".encode()
        signature = base64.b64encode((key or self.key).sign(message)).decode()
        self.server.release = {
            "version": version,
            "sha256": sha,
            "sizeBytes": len(content) if size is None else size,
            "signature": signature,
            "signingKeyId": key_id,
            "url": self.server.storage.sign(digest),
            "urlExpiresAt": "2030-01-01T00:00:00Z",
        }
        return digest

    async def attempt(self, version: str = NEW) -> None:
        self.updater.on_check_in({"version": version})
        await self.updater.process()

    def state(self) -> ReleaseState:
        return read_state(self.releases / "state.json")

    def current(self) -> str | None:
        return releases.link_target(self.releases / "current")

    def fetches(self) -> int:
        return len(self.server.storage.requests)

    async def close(self) -> None:
        await self.media.aclose()
        await self.api.aclose()


def make_release(releases_dir: Path, version: str) -> None:
    tree = releases_dir / version
    (tree / "bin").mkdir(parents=True)
    (tree / "VERSION").write_text(version + "\n")
    for name in ("signora-agent", "signora-renderer"):
        (tree / "bin" / name).write_text("#!/bin/sh\n")
        (tree / "bin" / name).chmod(0o755)


@pytest.fixture(name="make_rig")
def make_rig_fixture(tmp_path: Path, server: Any, clock: Any) -> Callable[[], Rig]:
    return lambda: Rig(tmp_path, server, clock)


# Happy path


async def test_a_signed_release_is_installed_and_the_trial_started(make_rig: Any) -> None:
    rig = make_rig()
    rig.publish(bundle())

    await rig.attempt()

    assert rig.current() == NEW
    assert releases.link_target(rig.releases / "previous") == OLD
    assert (rig.releases / NEW / "VERSION").read_text() == f"{NEW}\n"
    assert (rig.releases / NEW / "python" / "bin" / "python3").is_symlink()
    assert os.access(rig.releases / NEW / "bin" / "signora-agent", os.X_OK)
    state = rig.state()
    assert (state.current, state.previous, state.pending) == (NEW, OLD, NEW)
    assert state.pending_since and state.pending_since.endswith("Z")
    document = json.loads((rig.releases / "state.json").read_text())
    assert set(document) == {"current", "previous", "pending", "pendingSince", "failed"}
    assert rig.restarts == 1
    assert not (rig.releases / f"{NEW}.tmp").exists()
    assert list((rig.releases / "tmp").iterdir()) == []  # the part is gone
    assert (rig.releases / "current").readlink() == Path(NEW)  # relative links


async def test_the_check_in_reports_the_pending_version(make_rig: Any) -> None:
    rig = make_rig()
    rig.publish(bundle())
    assert await rig.updater.report() == {
        "pendingVersion": None,
        "failedVersion": None,
        "failedAt": None,
    }

    await rig.attempt()

    assert (await rig.updater.report())["pendingVersion"] == NEW


async def test_no_update_without_a_different_release(make_rig: Any) -> None:
    rig = make_rig()
    rig.server.release = None  # 204

    await rig.attempt(NEW)
    await rig.attempt(OLD)  # the running version: not even asked for

    assert rig.current() == OLD and rig.restarts == 0
    assert not (rig.releases / "state.json").exists()


async def test_an_update_waits_for_a_trial_in_progress(make_rig: Any) -> None:
    rig = make_rig()
    rig.publish(bundle())
    write_state(
        rig.releases / "state.json", ReleaseState(OLD, None, "1.0.1", "2026-11-20T10:00:00Z")
    )

    await rig.attempt()

    assert rig.current() == OLD and rig.fetches() == 0


async def test_a_resumed_download_continues_with_a_range(make_rig: Any) -> None:
    rig = make_rig()
    content = bundle()
    digest = rig.publish(content)
    rig.server.storage.cut_at[digest] = 3000  # the connection drops after 3000 bytes

    await rig.attempt()

    assert rig.current() == NEW
    ranges = [header for _, header in rig.server.storage.requests]
    assert ranges == [None, "bytes=3000-"]


async def test_an_expired_url_is_replaced(make_rig: Any) -> None:
    rig = make_rig()
    digest = rig.publish(bundle())
    rig.server.storage.statuses[digest] = [403]

    await rig.attempt()

    assert rig.current() == NEW
    assert rig.server.paths().count("/device/v1/release") == 2


# Signature (REL-1)


async def test_a_bad_signature_is_never_installed(make_rig: Any) -> None:
    rig = make_rig()
    rig.publish(bundle(), key=Ed25519PrivateKey.generate())

    await rig.attempt()

    assert rig.current() == OLD and rig.restarts == 0
    assert not (rig.releases / NEW).exists() and not (rig.releases / f"{NEW}.tmp").exists()
    assert rig.state().failed[NEW][1] == "signature_invalid"
    report = await rig.updater.report()
    assert report["failedVersion"] == NEW and report["failedAt"]
    assert list((rig.releases / "tmp").iterdir()) == []


async def test_the_signature_covers_the_version(make_rig: Any) -> None:
    """A signature made for another version (a replayed old release) does not carry over."""
    rig = make_rig()
    rig.publish(bundle())
    rig.server.release["signature"] = base64.b64encode(
        rig.key.sign(f"signora-release-v1\n1.0.5\n{rig.server.release['sha256']}".encode())
    ).decode()

    await rig.attempt()

    assert rig.state().failed[NEW][1] == "signature_invalid"


@pytest.mark.parametrize(
    "key_id",
    [
        "unknown-key",
        "../release-test",
        "a/b",
        "release-test/../release-test",
        "",
        ".x",
        "a.b",
        "k" * 65,
    ],
)
async def test_an_unknown_or_unsafe_key_id_is_never_trusted(make_rig: Any, key_id: str) -> None:
    rig = make_rig()
    rig.publish(bundle(), key_id=key_id)
    # A key where a traversing ID would point
    (rig.keys.parent / "release-test.pub").write_bytes((rig.keys / "release-test.pub").read_bytes())

    await rig.attempt()

    assert rig.current() == OLD and not (rig.releases / NEW).exists()
    assert rig.state().failed[NEW][1] == "signature_invalid"


async def test_any_key_in_the_directory_is_accepted(make_rig: Any) -> None:
    rig = make_rig()
    recovery = Ed25519PrivateKey.generate()
    rig.add_key("recovery-2026", recovery)
    rig.publish(bundle(), key=recovery, key_id="recovery-2026")

    await rig.attempt()

    assert rig.current() == NEW


async def test_a_key_file_that_is_not_ed25519_is_refused(make_rig: Any) -> None:
    from cryptography.hazmat.primitives.asymmetric import ec

    rig = make_rig()
    pem = (
        ec.generate_private_key(ec.SECP256R1())
        .public_key()
        .public_bytes(serialization.Encoding.PEM, serialization.PublicFormat.SubjectPublicKeyInfo)
    )
    (rig.keys / "ec.pub").write_bytes(pem)
    rig.publish(bundle(), key_id="ec")

    await rig.attempt()

    assert rig.state().failed[NEW][1] == "signature_invalid"


# Size and checksum


async def test_a_corrupt_download_fails_verification_twice_and_is_never_installed(
    make_rig: Any,
) -> None:
    rig = make_rig()
    digest = rig.publish(bundle())
    rig.server.storage.corrupt[digest] = 2

    await rig.attempt()

    assert rig.current() == OLD and not (rig.releases / NEW).exists()
    assert rig.state().failed[NEW][1] == "checksum_mismatch"
    assert rig.fetches() == 2


async def test_one_corrupt_download_is_downloaded_again(make_rig: Any) -> None:
    rig = make_rig()
    digest = rig.publish(bundle())
    rig.server.storage.corrupt[digest] = 1

    await rig.attempt()

    assert rig.current() == NEW


async def test_an_advertised_checksum_that_is_not_the_bytes_is_refused(make_rig: Any) -> None:
    rig = make_rig()
    rig.publish(bundle(), sha256="ab" * 32)

    await rig.attempt()

    assert rig.current() == OLD and rig.state().failed[NEW][1] == "checksum_mismatch"


async def test_more_bytes_than_the_advertised_size_are_refused(make_rig: Any) -> None:
    rig = make_rig()
    content = bundle()
    rig.publish(content, size=len(content) - 10)

    await rig.attempt()

    assert rig.current() == OLD and rig.state().failed[NEW][1] == "checksum_mismatch"


async def test_an_object_shorter_than_advertised_is_a_bad_release(
    make_rig: Any,
) -> None:
    rig = make_rig()
    content = bundle()
    rig.publish(content, size=len(content) + 10)

    await rig.attempt()

    assert rig.current() == OLD and rig.state().failed[NEW][1] == "checksum_mismatch"
    assert not (rig.releases / NEW).exists()


# The failed version is left alone for 24 h


async def test_a_failed_version_is_not_retried_for_24_hours(make_rig: Any, clock: Any) -> None:
    rig = make_rig()
    rig.publish(bundle(), key=Ed25519PrivateKey.generate())
    await rig.attempt()
    first = rig.fetches()
    assert first == 1

    clock.t += 23 * 3600
    await rig.attempt()
    assert rig.fetches() == first  # not even downloaded

    clock.t += 2 * 3600
    rig.publish(bundle())  # the owner fixed the signature
    await rig.attempt()
    assert rig.current() == NEW


# Extraction (REL-2)


def _evil(name: str) -> Callable[[tarfile.TarFile], None]:
    return {
        "absolute": lambda tar: add_file(tar, "/tmp/signora-evil", b"x"),
        "traversal": lambda tar: add_file(tar, "../escaped", b"x"),
        "nested traversal": lambda tar: add_file(tar, "a/../../escaped", b"x"),
        "hardlink": lambda tar: add_other(tar, "hard", tarfile.LNKTYPE, "VERSION"),
        "absolute symlink": lambda tar: add_other(tar, "abs", tarfile.SYMTYPE, "/etc/passwd"),
        "escaping symlink": lambda tar: add_other(tar, "esc", tarfile.SYMTYPE, "../../etc"),
        "nested escaping symlink": lambda tar: add_other(tar, "d/esc", tarfile.SYMTYPE, "../.."),
        "device": lambda tar: add_other(tar, "dev", tarfile.CHRTYPE),
        "fifo": lambda tar: add_other(tar, "fifo", tarfile.FIFOTYPE),
        "below a symlink": lambda tar: (
            add_other(tar, "up", tarfile.SYMTYPE, "."),
            add_file(tar, "up/inside", b"x"),
        ),
    }[name]


EVIL = [
    "absolute",
    "traversal",
    "nested traversal",
    "hardlink",
    "absolute symlink",
    "escaping symlink",
    "nested escaping symlink",
    "device",
    "fifo",
    "below a symlink",
]


@pytest.mark.parametrize("name", EVIL)
async def test_a_bundle_that_reaches_outside_its_directory_is_refused(
    make_rig: Any, tmp_path: Path, name: str
) -> None:
    rig = make_rig()
    rig.publish(bundle(extra=_evil(name)))

    await rig.attempt()

    assert rig.current() == OLD and rig.restarts == 0
    assert rig.state().failed[NEW][1] == "bad_archive"
    assert not (rig.releases / NEW).exists() and not (rig.releases / f"{NEW}.tmp").exists()
    assert not (tmp_path / "escaped").exists() and not (rig.releases / "escaped").exists()
    assert not Path("/tmp/signora-evil").exists()
    assert list((rig.releases / "tmp").iterdir()) == []


async def test_a_release_whose_version_file_differs_is_refused(make_rig: Any) -> None:
    rig = make_rig()
    rig.publish(zstd(tar_bytes(good_members("1.9.9"))))  # signed as 1.1.0, says 1.9.9

    await rig.attempt()

    assert rig.current() == OLD and rig.state().failed[NEW][1] == "bad_archive"


async def test_a_release_without_launchers_is_refused(make_rig: Any) -> None:
    rig = make_rig()
    rig.publish(zstd(tar_bytes(lambda tar: add_file(tar, "./VERSION", f"{NEW}\n".encode()))))

    await rig.attempt()

    assert rig.current() == OLD and rig.state().failed[NEW][1] == "bad_archive"


async def test_something_that_is_not_zstd_is_refused(make_rig: Any) -> None:
    rig = make_rig()
    rig.publish(b"not a bundle at all" * 100)

    await rig.attempt()

    assert rig.current() == OLD and rig.state().failed[NEW][1] == "bad_archive"


async def test_an_oversized_archive_is_refused(
    make_rig: Any, monkeypatch: pytest.MonkeyPatch
) -> None:
    monkeypatch.setattr(releases, "MAX_UNPACKED_BYTES", 10_000)
    rig = make_rig()
    rig.publish(bundle())  # holds a 20 kB file

    await rig.attempt()

    assert rig.state().failed[NEW][1] == "bad_archive"


# Versions in paths


@pytest.mark.parametrize(
    "version", ["../1.1.0", "1.1", "1.1.0/..", "1.1.0-rc1", "", "01.1.0", "1.1.0\n"]
)
async def test_an_unusable_version_is_ignored(make_rig: Any, version: str) -> None:
    rig = make_rig()
    rig.publish(bundle())

    rig.updater.on_check_in({"version": version})
    await rig.updater.process()

    assert rig.fetches() == 0 and rig.server.paths().count("/device/v1/release") == 0


async def test_a_release_description_with_an_unusable_version_is_refused(make_rig: Any) -> None:
    rig = make_rig()
    rig.publish(bundle())
    rig.server.release["version"] = "../../evil"

    await rig.attempt()

    assert rig.fetches() == 0 and rig.current() == OLD
    assert not (rig.releases.parent / "evil").exists()


# Confirmation (step 6)


def trial(rig: Rig) -> None:
    make_release(rig.releases, NEW)
    write_state(rig.releases / "state.json", ReleaseState(NEW, OLD, NEW, "2026-11-20T10:00:00Z"))


class PacedClock(Clock):
    """Virtual time that takes real time to pass, so a loop that waits on it lets threads and the
    test's own steps run in between."""

    def __init__(self) -> None:
        super().__init__()
        self.t = 0.0

    def monotonic(self) -> float:
        return self.t

    async def sleep(self, seconds: float) -> None:
        self.t += seconds
        await asyncio.sleep(0.002)


def running_new(rig: Rig, clock: Any) -> Updater:
    return Updater(
        rig.api,
        StubTokens(),  # type: ignore[arg-type]
        clock,
        rig.link,
        rig.data_dir,
        rig.media,
        version=NEW,
        started=clock.monotonic(),
        keys_dir=rig.keys,
        restart=rig.restart,
    )


def seen(state: str) -> Status:
    return Status(state=state, manifest_hash=None, item_id=None, display=DISPLAY)  # type: ignore[arg-type]


async def settle() -> None:
    await asyncio.sleep(0.05)  # about 20 virtual seconds on a PacedClock


@pytest.mark.parametrize("state", ["idle", "pairing"])
async def test_confirmation_needs_a_check_in_and_a_healthy_renderer(
    make_rig: Any, state: str
) -> None:
    rig = make_rig()
    trial(rig)
    updater = running_new(rig, PacedClock())
    marker = rig.releases / f"confirmed-{NEW}"
    task = asyncio.create_task(updater._confirm())

    await settle()
    assert not marker.exists()  # nothing yet
    rig.link.status = seen(state)  # type: ignore[assignment]
    await settle()
    assert not marker.exists()  # a screen, but no check-in
    updater.on_check_in(None)
    await task

    assert marker.exists()
    assert rig.state().pending == NEW  # the guard clears it, not the agent


async def test_a_check_in_without_a_screen_does_not_confirm(make_rig: Any) -> None:
    rig = make_rig()
    trial(rig)
    paced = PacedClock()
    updater = running_new(rig, paced)
    updater.on_check_in(None)
    rig.link.status = seen("fallback")  # type: ignore[assignment]

    await updater._confirm()  # runs out the 180 s on the virtual clock

    assert not (rig.releases / f"confirmed-{NEW}").exists()
    assert 179 <= paced.monotonic() <= 190


async def test_a_trial_that_is_not_ours_is_not_confirmed(make_rig: Any) -> None:
    rig = make_rig()  # no pending release at all
    updater = running_new(rig, PacedClock())
    updater.on_check_in(None)
    rig.link.status = seen("idle")  # type: ignore[assignment]

    await updater._confirm()

    assert not list(rig.releases.glob("confirmed-*"))


async def test_a_rolled_back_release_is_not_confirmed_late(make_rig: Any) -> None:
    rig = make_rig()
    trial(rig)
    updater = running_new(rig, PacedClock())
    updater.on_check_in(None)
    # The guard gave up on it first: pending is cleared.
    write_state(rig.releases / "state.json", ReleaseState(OLD, OLD, None, None))
    updater._write_confirmation()

    assert not (rig.releases / f"confirmed-{NEW}").exists()


async def test_confirmation_keeps_only_current_and_previous(make_rig: Any) -> None:
    rig = make_rig()
    make_release(rig.releases, "0.9.0")
    make_release(rig.releases, "0.9.1")
    (rig.releases / "0.9.2.tmp").mkdir()
    (rig.releases / "dev-20260101").mkdir()  # not a release name: left alone
    (rig.releases / "confirmed-0.9.0").write_text("")
    trial(rig)
    os.symlink(OLD, rig.releases / "previous")
    releases.switch_link(rig.releases / "current", NEW)
    updater = running_new(rig, PacedClock())

    updater._write_confirmation()

    names = {entry.name for entry in rig.releases.iterdir()}
    assert {OLD, NEW, "current", "previous", f"confirmed-{NEW}", "dev-20260101"} <= names
    assert not names & {"0.9.0", "0.9.1", "0.9.2.tmp", "confirmed-0.9.0"}


async def test_the_guards_failure_is_reported_in_the_check_in(make_rig: Any) -> None:
    """`state.json` `failed` is written by the guard (sync-protocol.md §12 step 7)."""
    rig = make_rig()
    (rig.releases / "state.json").write_text(
        json.dumps(
            {
                "current": OLD,
                "previous": None,
                "pending": None,
                "pendingSince": None,
                "failed": {NEW: {"at": "2026-11-20T10:00:00Z", "reason": "health_timeout"}},
            }
        )
    )

    assert await rig.updater.report() == {
        "pendingVersion": None,
        "failedVersion": NEW,
        "failedAt": "2026-11-20T10:00:00Z",
    }


async def test_a_damaged_state_file_is_treated_as_empty(make_rig: Any) -> None:
    rig = make_rig()
    (rig.releases / "state.json").write_text("{not json")
    rig.publish(bundle())

    await rig.attempt()

    assert rig.current() == NEW and rig.state().pending == NEW


async def test_a_downgrade_to_the_previous_release_reuses_it(make_rig: Any) -> None:
    rig = make_rig()
    rig.publish(bundle())
    await rig.attempt()
    assert rig.current() == NEW
    # The new agent runs and is confirmed (the guard cleared `pending`); the server now wants OLD.
    state = rig.state()
    state.pending = state.pending_since = None
    write_state(rig.releases / "state.json", state)
    updater = running_new(rig, PacedClock())
    fetches = rig.fetches()
    rig.server.release = {
        "version": OLD,
        "sha256": "0" * 64,
        "sizeBytes": 1,
        "signature": "x",
        "signingKeyId": KEY_ID,
        "url": "https://storage.example.com/x",
    }

    updater.on_check_in({"version": OLD})
    await updater.process()

    assert rig.current() == OLD and releases.link_target(rig.releases / "previous") == NEW
    assert rig.fetches() == fetches  # nothing downloaded
    assert (rig.releases / NEW / "VERSION").exists()


@pytest.mark.parametrize("fails_at", ["write_state", "previous", "current"])
async def test_a_failure_between_the_switch_steps_leaves_a_bootable_current(
    make_rig: Any, monkeypatch: pytest.MonkeyPatch, fails_at: str
) -> None:
    """The order is state.json, `previous`, `current` (sync-protocol.md §12): stopped after any
    of them, the old release still runs and, once `current` moves, `state.json` can roll back."""
    rig = make_rig()
    rig.publish(bundle())
    real_write, real_switch = releases.write_state, releases.switch_link

    def write(path: Path, state: ReleaseState) -> None:
        if fails_at == "write_state":
            raise OSError(5, "injected")
        real_write(path, state)

    def switch(link: Path, version: str) -> None:
        if link.name == fails_at:
            raise OSError(5, "injected")
        real_switch(link, version)

    monkeypatch.setattr(releases, "write_state", write)
    monkeypatch.setattr(releases, "switch_link", switch)

    await rig.attempt()

    assert rig.current() == OLD  # never the new release without its guard
    assert rig.restarts == 0
    state = rig.state()
    if fails_at != "write_state":
        assert (state.current, state.previous, state.pending) == (NEW, OLD, NEW)
        assert (rig.releases / NEW / "bin" / "signora-agent").exists()


async def test_the_agent_installs_the_release_its_check_in_names(
    make_rig: Any, server: Any, clock: Any, eventually: Any
) -> None:
    """Pairing, check-in, `GET /release`, install, restart request, and the next check-in
    reports the pending version (api-spec.md §8.2 `update`)."""
    rig = make_rig()
    rig.publish(bundle())
    agent = Agent(
        Settings("https://device.example.com", "app.example.com"),
        rig.data_dir,
        rig.api,
        rig.link,
        clock,
        player_version=OLD,
        media_transport=server.storage.transport(),
        release_keys_dir=rig.keys,
        restart=rig.restart,
    )
    task = asyncio.create_task(agent.run())
    try:
        await eventually(lambda: server.keys)
        server.claim()
        await eventually(lambda: rig.restarts == 1)
        check_ins = server.bodies("/device/v1/check-in")
        assert check_ins[0]["update"] == {
            "pendingVersion": None,
            "failedVersion": None,
            "failedAt": None,
        }

        def pending() -> object:
            return server.bodies("/device/v1/check-in")[-1]["update"]["pendingVersion"]

        await eventually(pending)
        assert pending() == NEW
        assert rig.current() == NEW
    finally:
        task.cancel()
        with pytest.raises(asyncio.CancelledError):
            await task


async def test_a_release_the_guard_rolled_back_is_installed_again_after_the_block(
    make_rig: Any, clock: Any
) -> None:
    rig = make_rig()
    make_release(rig.releases, NEW)  # still on disk, as the guard leaves it
    (rig.releases / NEW / "stale").write_text("from the first unpacking")
    write_state(
        rig.releases / "state.json",
        ReleaseState(NEW, OLD, None, None, {NEW: ("2026-11-19T20:00:00Z", "health_timeout")}),
    )
    rig.publish(bundle())

    await rig.attempt()  # clock is at 2026-11-20 10:00: not yet 24 h
    assert rig.current() == OLD and rig.fetches() == 0

    clock.t += 25 * 3600
    await rig.attempt()

    assert rig.current() == NEW and rig.restarts == 1
    assert not (rig.releases / NEW / "stale").exists()  # unpacked afresh
    assert rig.state().pending == NEW


async def test_a_pending_release_that_is_not_running_gets_the_guard_started(
    make_rig: Any,
) -> None:
    rig = make_rig()
    write_state(rig.releases / "state.json", ReleaseState(NEW, OLD, NEW, "2026-11-20T10:00:00Z"))
    started = 0

    async def start_guard() -> None:
        nonlocal started
        started += 1

    updater = Updater(
        rig.api,
        StubTokens(),  # type: ignore[arg-type]
        rig.clock,
        rig.link,
        rig.data_dir,
        rig.media,
        version=OLD,
        started=0.0,
        keys_dir=rig.keys,
        restart=rig.restart,
        start_guard=start_guard,
    )
    task = asyncio.create_task(updater.run())
    await asyncio.sleep(0.05)
    task.cancel()
    with pytest.raises(asyncio.CancelledError):
        await task

    assert started == 1


async def test_a_pending_release_that_is_running_gets_the_guard_started(make_rig: Any) -> None:
    """Killed between the link switch and the guard's start: the new agent starts it."""
    rig = make_rig()
    write_state(rig.releases / "state.json", ReleaseState(OLD, None, OLD, "2026-11-20T10:00:00Z"))
    started = 0

    async def start_guard() -> None:
        nonlocal started
        started += 1

    rig.updater._start_guard = start_guard
    task = asyncio.create_task(rig.updater.run())
    await asyncio.sleep(0.05)
    task.cancel()
    with pytest.raises(asyncio.CancelledError):
        await task
    assert started == 1


def write_unsynced(rig: Rig) -> None:
    state = ReleaseState(OLD, None, None, None, {NEW: ("1970-01-01T00:01:00Z", "health_timeout")})
    state.unsynced.add(NEW)
    write_state(rig.releases / "state.json", state)


async def test_an_unsynced_failure_blocks_the_retry_until_the_clock_is_set(
    make_rig: Any,
) -> None:
    rig = make_rig()
    write_unsynced(rig)
    rig.publish(bundle())
    rig.updater._clock_synced = lambda: False

    await rig.attempt()  # its stamp is from 1970, but it just failed: still recent
    assert rig.current() == OLD and rig.fetches() == 0
    assert rig.state().unsynced == {NEW}


async def test_an_unsynced_failure_is_restamped_when_the_clock_is_set(make_rig: Any) -> None:
    rig = make_rig()
    write_unsynced(rig)
    rig.publish(bundle())
    rig.updater._clock_synced = lambda: True

    await rig.attempt()  # restamped to now (2026-11-20 10:00): recent, not retried
    state = rig.state()
    assert rig.current() == OLD and rig.fetches() == 0
    assert state.unsynced == set()
    assert state.failed[NEW][0].startswith("2026-11-20T10:00")

    rig.clock.t += 25 * 3600  # a day later the normal window applies
    await rig.attempt()
    assert rig.current() == NEW
