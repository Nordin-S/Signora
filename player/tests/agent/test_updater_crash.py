"""Crash safety of a player update (sync-protocol.md §12, issue #195): the install (unpack,
rename, state.json, link switch) is killed with SIGKILL at random moments, and the device must
always boot a complete release: `current` names a whole release, a release directory without
`.tmp` is whole, `state.json` is valid, and whenever `current` already names the new release the
guard can roll back (`pending` set and `previous` the old release). An install that runs again
afterwards must finish.

SIGNORA_CRASH_RUNS sets the number of runs (default 8, as in test_crash.py)."""

import io
import json
import os
import random
import subprocess
import sys
import tarfile
import time
from pathlib import Path

import pytest

from signora_agent import releases

HERE = Path(__file__).parent
RUNS = int(os.environ.get("SIGNORA_CRASH_RUNS", "8"))
OLD, NEW = "1.0.0", "1.1.0"
FILES = {f"site-packages/pkg{i // 50}/mod{i}.py": os.urandom(300 + i % 700) for i in range(3000)}
FILES |= {"python/bin/python3.13": os.urandom(4 << 20)}
LAUNCHERS = ("bin/signora-agent", "bin/signora-renderer")


@pytest.fixture(scope="module")
def bundle(tmp_path_factory: pytest.TempPathFactory) -> Path:
    buffer = io.BytesIO()
    with tarfile.open(fileobj=buffer, mode="w") as tar:

        def add(name: str, data: bytes, mode: int = 0o644) -> None:
            info = tarfile.TarInfo(name)
            info.size, info.mode = len(data), mode
            tar.addfile(info, io.BytesIO(data))

        add("./VERSION", f"{NEW}\n".encode())
        for launcher in LAUNCHERS:
            add(f"./{launcher}", b"#!/bin/sh\n", 0o755)
        for name, data in FILES.items():
            add(f"./{name}", data)
    packed = subprocess.run(
        ["zstd", "-c", "-q"], input=buffer.getvalue(), check=True, capture_output=True
    )
    path = tmp_path_factory.mktemp("bundle") / "release.tar.zst"
    path.write_bytes(packed.stdout)
    return path


def fresh_device(root: Path) -> Path:
    data = root / "data"
    tree = data / "releases" / OLD
    (tree / "bin").mkdir(parents=True)
    (tree / "VERSION").write_text(OLD + "\n")
    for launcher in LAUNCHERS:
        (tree / launcher).write_text("#!/bin/sh\n")
        (tree / launcher).chmod(0o755)
    os.symlink(OLD, data / "releases" / "current")
    return data


def install(data: Path, bundle: Path) -> subprocess.Popen[str]:
    return subprocess.Popen(
        [sys.executable, str(HERE / "crash_install.py"), str(data), str(bundle), NEW],
        stdout=subprocess.PIPE,
        text=True,
    )


def assert_bootable(data: Path) -> None:
    releases_dir = data / "releases"
    current = releases.link_target(releases_dir / "current")
    assert current in (OLD, NEW), current
    assert (releases_dir / current / "VERSION").read_text().strip() == current
    for launcher in LAUNCHERS:
        assert os.access(releases_dir / current / launcher, os.X_OK)
    if (releases_dir / NEW).exists():  # published: whole, whatever else happened
        for name, content in FILES.items():
            assert (releases_dir / NEW / name).stat().st_size == len(content), name
    state_file = releases_dir / "state.json"
    if state_file.exists():
        json.loads(state_file.read_text())  # never half-written
        state = releases.read_state(state_file)
        if current == NEW:
            # The guard can always go back: it rolls back to state.json's `previous`.
            assert (state.current, state.previous, state.pending) == (NEW, OLD, NEW)
    elif current == NEW:
        pytest.fail("current names the new release but nothing guards it")
    assert releases.link_target(releases_dir / "previous") in (None, OLD)


@pytest.mark.parametrize("run", range(RUNS))
def test_a_killed_install_leaves_a_bootable_release(run: int, tmp_path: Path, bundle: Path) -> None:
    rng = random.Random(run)
    data = fresh_device(tmp_path)
    child = install(data, bundle)
    assert child.stdout is not None and child.stdout.readline().strip() == "ready"
    time.sleep(rng.uniform(0.0, 1.2))
    child.kill()
    child.wait()

    assert_bootable(data)

    if releases.link_target(data / "releases" / "current") == OLD:
        # The agent comes back and tries again (a switched device runs the new release instead,
        # and the agent does not update while that release is pending).
        again = install(data, bundle)
        assert again.wait(timeout=60) == 0
    assert_bootable(data)
    assert releases.link_target(data / "releases" / "current") == NEW
    assert not (data / "releases" / f"{NEW}.tmp").exists()
