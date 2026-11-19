import os
import stat
from pathlib import Path

import pytest

from signora_common.fs import atomic_write


def test_creates_file_with_content(tmp_path: Path) -> None:
    target = tmp_path / "device.json"

    atomic_write(target, b'{"deviceId": "x"}')

    assert target.read_bytes() == b'{"deviceId": "x"}'


def test_replaces_existing_file_and_leaves_no_temporary(tmp_path: Path) -> None:
    target = tmp_path / "state.json"
    target.write_bytes(b"old content that is longer than the new one")

    atomic_write(target, b"new")

    assert target.read_bytes() == b"new"
    assert sorted(p.name for p in tmp_path.iterdir()) == ["state.json"]


@pytest.mark.parametrize("mode", [0o600, 0o644])
def test_applies_mode_regardless_of_umask(tmp_path: Path, mode: int) -> None:
    target = tmp_path / "device_key.pem"
    previous = os.umask(0o077)
    try:
        atomic_write(target, b"key", mode=mode)
    finally:
        os.umask(previous)

    assert stat.S_IMODE(target.stat().st_mode) == mode


def test_overwrites_a_leftover_temporary_from_a_power_cut(tmp_path: Path) -> None:
    target = tmp_path / "manifest.json"
    (tmp_path / ".manifest.json.tmp").write_bytes(b"partial write from before the power cut")

    atomic_write(target, b"{}")

    assert target.read_bytes() == b"{}"
    assert sorted(p.name for p in tmp_path.iterdir()) == ["manifest.json"]


def test_does_not_follow_a_symlink_at_the_temporary_path(tmp_path: Path) -> None:
    elsewhere = tmp_path / "elsewhere"
    elsewhere.write_bytes(b"untouched")
    (tmp_path / ".target.tmp").symlink_to(elsewhere)

    with pytest.raises(OSError):
        atomic_write(tmp_path / "target", b"data")

    assert elsewhere.read_bytes() == b"untouched"


def test_fsyncs_file_then_renames_then_fsyncs_directory(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    calls: list[str] = []
    real_fsync, real_replace = os.fsync, os.replace

    def fsync(fd: int) -> None:
        calls.append("fsync dir" if stat.S_ISDIR(os.fstat(fd).st_mode) else "fsync file")
        real_fsync(fd)

    def replace(src: str | os.PathLike[str], dst: str | os.PathLike[str]) -> None:
        calls.append("rename")
        real_replace(src, dst)

    monkeypatch.setattr(os, "fsync", fsync)
    monkeypatch.setattr(os, "replace", replace)

    atomic_write(tmp_path / "ready", b"")

    assert calls == ["fsync file", "rename", "fsync dir"]


def test_failure_before_rename_keeps_old_content_and_removes_temporary(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    target = tmp_path / "agent-config.json"
    target.write_bytes(b"old")

    def failing_fsync(fd: int) -> None:
        raise OSError(28, "No space left on device")

    monkeypatch.setattr(os, "fsync", failing_fsync)

    with pytest.raises(OSError, match="No space left"):
        atomic_write(target, b"new")

    assert target.read_bytes() == b"old"
    assert sorted(p.name for p in tmp_path.iterdir()) == ["agent-config.json"]
