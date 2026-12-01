"""Player releases on disk: `releases/state.json`, the `current` and `previous` links, signature
check and safe extraction (sync-protocol.md §12, player-spec.md §4, §9; security.md REL-1, REL-2).

`state.json` is the contract with the update guard (`signora-update-guard`, a root shell script):
see sync-protocol.md §12 for its format and the order in which the agent changes things.
"""

import base64
import binascii
import contextlib
import json
import logging
import os
import posixpath
import re
import shutil
import subprocess
import tarfile
from collections.abc import Iterator
from dataclasses import dataclass, field
from datetime import UTC, datetime, timedelta
from pathlib import Path, PurePosixPath
from typing import IO

from cryptography.exceptions import InvalidSignature, UnsupportedAlgorithm
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PublicKey
from cryptography.hazmat.primitives.serialization import load_pem_public_key

from signora_common.fs import atomic_write, fsync_dir

log = logging.getLogger(__name__)

DEFAULT_KEYS_DIR = Path("/etc/signora/release-keys")

# Plain MAJOR.MINOR.PATCH (player-spec.md §9). Checked before a version is used in any path.
# `\Z`, not `$`: `$` also matches before a trailing newline.
VERSION = re.compile(r"\A(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\Z")
KEY_ID = re.compile(r"\A[A-Za-z0-9][A-Za-z0-9_-]{0,63}\Z")  # as the API's KeyIdPattern
SHA256 = re.compile(r"\A[0-9a-f]{64}\Z")

FAILED_RETRY_AFTER = timedelta(hours=24)
MAX_FAILED_ENTRIES = 16  # state.json keeps this many failures, the newest

# What a bundle may unpack to: about 4x today's, so a decompression bomb stops early.
MAX_UNPACKED_BYTES = 1 << 30
MAX_MEMBERS = 100_000
MAX_KEY_BYTES = 4096
DRAIN_BLOCKS = 256  # 16 MiB of trailing padding at most
BATCH_MEMBERS = 200  # one `blocking` call (and watchdog window) per this many entries


class ReleaseFailed(Exception):
    """A release that must not be installed. `reason` goes to `state.json` `failed`."""

    def __init__(self, reason: str, message: str) -> None:
        super().__init__(f"{reason}: {message}")
        self.reason, self.message = reason, message


def utc(moment: datetime) -> str:
    return moment.astimezone(UTC).isoformat().replace("+00:00", "Z")


def _parse_time(value: object) -> datetime | None:
    if not isinstance(value, str):
        return None
    try:
        parsed = datetime.fromisoformat(value)
    except ValueError:
        return None
    return parsed if parsed.tzinfo else None


# state.json


@dataclass
class ReleaseState:
    current: str | None = None
    previous: str | None = None
    pending: str | None = None
    pending_since: str | None = None
    failed: dict[str, tuple[str, str]] = field(default_factory=dict)  # version → (at, reason)
    # Versions whose `at` the guard stamped before the clock was set (`clockSynced: false`).
    unsynced: set[str] = field(default_factory=set)

    def to_json(self) -> bytes:
        document = {
            "current": self.current,
            "previous": self.previous,
            "pending": self.pending,
            "pendingSince": self.pending_since,
            "failed": {
                version: {"at": at, "reason": reason}
                | ({"clockSynced": False} if version in self.unsynced else {})
                for version, (at, reason) in self.failed.items()
            },
        }
        return json.dumps(document, separators=(",", ":")).encode()

    def failed_recently(self, version: str, now: datetime) -> bool:
        """True when `version` failed within the last 24 h (either side of `now`: a device clock
        that was behind when the failure was written must not block an update for good)."""
        if version in self.unsynced and version in self.failed:
            return True  # stamped with a wrong clock: recent until the agent restamps it
        entry = self.failed.get(version)
        at = _parse_time(entry[0]) if entry else None
        return at is not None and abs(now - at) < FAILED_RETRY_AFTER

    def latest_failure(self) -> tuple[str, str] | None:
        """(version, at) of the newest failure, for the check-in's `update` block."""
        newest: tuple[datetime, str, str] | None = None
        for version, (at, _) in self.failed.items():
            parsed = _parse_time(at)
            if parsed is not None and (newest is None or parsed > newest[0]):
                newest = (parsed, version, at)
        return (newest[1], newest[2]) if newest else None

    def restamp_unsynced(self, now: datetime) -> None:
        """Gives the guard's unsynced entries the time `now`, which the caller knows is right."""
        for version in self.unsynced & self.failed.keys():
            self.failed[version] = (utc(now), self.failed[version][1])
        self.unsynced.clear()

    def record_failure(self, version: str, reason: str, now: datetime) -> None:
        self.failed[version] = (utc(now), reason)
        self.unsynced.discard(version)
        while len(self.failed) > MAX_FAILED_ENTRIES:
            oldest = min(self.failed, key=lambda v: _parse_time(self.failed[v][0]) or now)
            del self.failed[oldest]


def read_state(path: Path) -> ReleaseState:
    """`state.json`, or an empty state when it is missing or unreadable. The guard writes it too,
    so every field is checked."""
    try:
        data = json.loads(path.read_bytes())
    except FileNotFoundError:
        return ReleaseState()
    except (OSError, ValueError) as error:
        log.warning("ignoring unreadable %s: %s", path.name, type(error).__name__)
        return ReleaseState()
    if not isinstance(data, dict):
        return ReleaseState()

    def name(key: str) -> str | None:
        value = data.get(key)
        return value if isinstance(value, str) and _safe_name(value) else None

    since = data.get("pendingSince")
    failed: dict[str, tuple[str, str]] = {}
    unsynced: set[str] = set()
    raw = data.get("failed")
    for version, entry in raw.items() if isinstance(raw, dict) else ():
        if (
            VERSION.match(version)
            and isinstance(entry, dict)
            and isinstance(entry.get("at"), str)
            and isinstance(entry.get("reason"), str)
        ):
            failed[version] = (entry["at"], entry["reason"][:64])
            if entry.get("clockSynced") is False:
                unsynced.add(version)
    return ReleaseState(
        name("current"),
        name("previous"),
        name("pending"),
        since if isinstance(since, str) else None,
        failed,
        unsynced,
    )


def _safe_name(value: str) -> bool:
    """A release directory name: one path component."""
    return bool(value) and len(value) <= 100 and "/" not in value and value not in (".", "..")


def write_state(path: Path, state: ReleaseState) -> None:
    atomic_write(path, state.to_json(), mode=0o644)


def link_target(link: Path) -> str | None:
    """The release a `current` or `previous` link names (its last path component)."""
    try:
        target = os.readlink(link)
    except OSError:
        return None
    name = PurePosixPath(target).name
    return name if _safe_name(name) else None


def switch_link(link: Path, version: str) -> None:
    """Points `link` at the release directory `version` (a relative link) atomically:
    symlink(tmp) → rename → fsync."""
    tmp = link.with_name(f".{link.name}.tmp")
    with contextlib.suppress(FileNotFoundError):
        tmp.unlink()
    os.symlink(version, tmp)
    os.replace(tmp, link)
    fsync_dir(link.parent)


def prune(releases: Path, keep: set[str]) -> None:
    """Removes release directories (`MAJOR.MINOR.PATCH` names only) and unpacking leftovers other
    than `keep`, and confirmation markers of other versions. Never touches other names."""
    try:
        entries = list(releases.iterdir())
    except FileNotFoundError:
        return
    for entry in entries:
        name = entry.name
        if (name.endswith(".tmp") and VERSION.match(name.removesuffix(".tmp"))) or (
            VERSION.match(name) and name not in keep and not entry.is_symlink()
        ):
            shutil.rmtree(entry, ignore_errors=True)
        elif name.startswith("confirmed-") and name.removeprefix("confirmed-") not in keep:
            entry.unlink(missing_ok=True)
    fsync_dir(releases)


# Signature (REL-1)


def verify_signature(
    keys_dir: Path, key_id: str, version: str, sha256: str, signature: str
) -> None:
    """Checks the Ed25519 `signature` over `"signora-release-v1\\n{version}\\n{sha256}"` with
    `<keys_dir>/<key_id>.pub` (a PEM public key). Any key in the image's directory is trusted
    (decision D28). Raises ReleaseFailed("signature_invalid") for an unknown key, a bad key file
    or a wrong signature."""
    if not KEY_ID.match(key_id):
        raise ReleaseFailed("signature_invalid", "the key ID is not a valid file name")
    try:
        with open(keys_dir / f"{key_id}.pub", "rb") as file:
            pem = file.read(MAX_KEY_BYTES + 1)
    except OSError:
        raise ReleaseFailed("signature_invalid", f"unknown signing key {key_id}") from None
    try:
        key = load_pem_public_key(pem) if len(pem) <= MAX_KEY_BYTES else None
        raw = base64.b64decode(signature, validate=True)
    except (ValueError, TypeError, binascii.Error, UnsupportedAlgorithm):
        raise ReleaseFailed("signature_invalid", "unreadable key or signature") from None
    if not isinstance(key, Ed25519PublicKey):
        raise ReleaseFailed("signature_invalid", f"{key_id} is not an Ed25519 public key")
    try:
        key.verify(raw, f"signora-release-v1\n{version}\n{sha256}".encode())
    except InvalidSignature:
        raise ReleaseFailed("signature_invalid", "the signature does not match") from None


# Extraction (REL-2)


def check_member(member: tarfile.TarInfo, symlinks: set[str]) -> str:
    """The member's normalized name, or ReleaseFailed("bad_archive"). Regular files, directories
    and symlinks that stay inside the release are allowed (the bundled Python has about a
    thousand); hard links, devices and FIFOs, absolute names, `..` and anything below a symlink
    are not. `tarfile`'s `data` filter checks again when extracting."""

    def refuse(why: str) -> ReleaseFailed:
        return ReleaseFailed("bad_archive", f"{why}: {member.name[:80]!r}")

    name = member.name
    path = PurePosixPath(name)
    if not name or "\0" in name or path.is_absolute() or ".." in path.parts:
        raise refuse("unsafe path")
    normal = posixpath.normpath(name)
    if any(parent in symlinks for parent in _parents(normal)):
        raise refuse("entry below a symlink")
    if member.isdir() or member.isreg():
        return normal
    if member.issym():
        target = member.linkname
        if not target or "\0" in target or PurePosixPath(target).is_absolute():
            raise refuse("absolute or empty link")
        resolved = posixpath.normpath(posixpath.join(posixpath.dirname(normal), target))
        if resolved == ".." or resolved.startswith("../"):
            raise refuse("link leaves the release")
        symlinks.add(normal)
        return normal
    raise refuse("not a file, directory or symlink")


def _parents(normal: str) -> Iterator[str]:
    parts = normal.split("/")
    for end in range(1, len(parts)):
        yield "/".join(parts[:end])


class Extraction:
    """Unpacks a verified `.tar.zst` into `dest`, one batch per `step()` call so that no single
    blocking call grows with the bundle (the watchdog sees progress). `zstd` decompresses (the
    image has it: player-spec.md §2.1) into `tarfile`'s stream reader; its arguments are fixed
    and the path is one this module built from a validated version."""

    def __init__(self, archive: Path, dest: Path) -> None:
        self._dest = dest
        self._process = subprocess.Popen(
            ["zstd", "-d", "-c", "-q", "--", str(archive)],
            stdin=subprocess.DEVNULL,
            stdout=subprocess.PIPE,
            stderr=subprocess.DEVNULL,
            close_fds=True,
        )
        assert self._process.stdout is not None
        self._steps = self._run(self._process.stdout)
        self.done = False

    def step(self) -> None:
        if next(self._steps, None) is None:
            self.done = True

    def close(self) -> None:
        """Stops `zstd` (a cancelled install must not leave it blocked on a full pipe)."""
        if self._process.poll() is None:
            self._process.kill()
        if self._process.stdout is not None:
            self._process.stdout.close()
        self._process.wait()

    def _run(self, stream: IO[bytes]) -> Iterator[bool]:
        self._dest.mkdir(mode=0o755)
        symlinks: set[str] = set()
        count = total = 0
        try:
            with tarfile.open(fileobj=stream, mode="r|") as tar:
                for member in tar:
                    check_member(member, symlinks)
                    count += 1
                    total += max(member.size, 0)
                    if count > MAX_MEMBERS or total > MAX_UNPACKED_BYTES:
                        raise ReleaseFailed("bad_archive", "the archive is larger than any release")
                    tar.extract(member, self._dest, filter="data")
                    if count % BATCH_MEMBERS == 0:
                        yield True
        except (tarfile.TarError, EOFError) as error:  # incl. the data filter's refusals
            raise ReleaseFailed("bad_archive", type(error).__name__) from None
        # The tar ends before zstd's last bytes (padding): drain them, or zstd blocks on a full
        # pipe and `wait()` never returns. More than a few blocks of padding is not a tar.
        for _ in range(DRAIN_BLOCKS):
            if not stream.read(1 << 16):
                break
        else:
            raise ReleaseFailed("bad_archive", "data after the end of the archive")
        if self._process.wait() != 0:
            raise ReleaseFailed("bad_archive", "the archive does not decompress")
        yield from self._sync_tree()

    def _sync_tree(self) -> Iterator[bool]:
        """fsync every file and directory, so the rename that follows cannot outrun the data."""
        count = 0
        for directory, _, names in os.walk(self._dest):
            for name in names:
                path = Path(directory, name)
                if path.is_symlink():
                    continue
                fd = os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_CLOEXEC)
                try:
                    os.fsync(fd)
                finally:
                    os.close(fd)
                count += 1
                if count % BATCH_MEMBERS == 0:
                    yield True
            fsync_dir(directory)
        yield from ()


def check_release_tree(tree: Path, version: str) -> None:
    """The unpacked release says it is `version` and has what the services start."""
    try:
        text = (tree / "VERSION").read_text(encoding="utf-8")
    except (OSError, ValueError):
        raise ReleaseFailed("bad_archive", "the release has no readable VERSION") from None
    if text.strip() != version:
        raise ReleaseFailed("bad_archive", "VERSION differs from the advertised version")
    for launcher in ("bin/signora-agent", "bin/signora-renderer"):
        path = tree / launcher
        if not path.is_file() or not os.access(path, os.X_OK):
            raise ReleaseFailed("bad_archive", f"the release has no {launcher}")
