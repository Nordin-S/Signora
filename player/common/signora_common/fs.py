"""Power-loss-safe file writes (player-spec.md §4)."""

import os
from pathlib import Path


def atomic_write(path: str | os.PathLike[str], data: bytes, mode: int = 0o644) -> None:
    """Replace `path` with `data` so that after a power cut it holds either the old or the new
    bytes, never a mix: write a temporary file → fsync → rename over `path` → fsync the directory.

    `mode` is applied exactly, independent of the umask. The temporary file is `.<name>.tmp` next
    to `path`, so a leftover from a power cut is overwritten by the next write instead of piling
    up. Callers must not write the same path concurrently.
    """
    target = Path(path)
    tmp = target.with_name(f".{target.name}.tmp")
    fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_TRUNC | os.O_NOFOLLOW | os.O_CLOEXEC, mode)
    try:
        try:
            os.fchmod(fd, mode)
            view = memoryview(data)
            while view:
                view = view[os.write(fd, view) :]
            os.fsync(fd)
        finally:
            os.close(fd)
        os.replace(tmp, target)
    except BaseException:
        tmp.unlink(missing_ok=True)
        raise
    fsync_dir(target.parent)


def fsync_dir(directory: str | os.PathLike[str]) -> None:
    """Persist a directory's entries (a rename or a new file in it) across a power cut."""
    fd = os.open(directory, os.O_RDONLY | os.O_DIRECTORY | os.O_CLOEXEC)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)
