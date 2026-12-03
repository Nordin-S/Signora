"""The release bundle builder (issue #146, player-spec.md §9).

The fast tests build a bundle around a stub interpreter (SIGNORA_BUNDLE_STUB: no download, no
dependency install) and check the layout, the launchers, the argument validation and that two
builds are byte-identical. They need bash, tar and zstd and skip without them. The full build
downloads python-build-standalone (cached under ~/.cache/signora) and the aarch64 wheels, takes
about two minutes and runs only when SIGNORA_PLAYER_BUNDLE=1:

    SIGNORA_PLAYER_BUNDLE=1 uv run pytest tests/test_release_bundle.py
"""

import os
import shutil
import subprocess
import tarfile
import tomllib
from pathlib import Path

import pytest

SCRIPT = Path(__file__).resolve().parents[1] / "release" / "build-bundle.sh"
# What the three pyproject.toml files declare; the builder insists on it.
AGENT_PYPROJECT = SCRIPT.parents[1] / "agent" / "pyproject.toml"
VERSION = tomllib.loads(AGENT_PYPROJECT.read_text())["project"]["version"]
NAME = f"signora-player-{VERSION}-linux-aarch64"
EPOCH = 1700000000


def has_gnu_tar() -> bool:
    tar = shutil.which("tar")
    if tar is None:
        return False
    return "GNU tar" in subprocess.run([tar, "--version"], capture_output=True, text=True).stdout


needs_tools = pytest.mark.skipif(
    not (
        all(shutil.which(tool) for tool in ("bash", "zstd", "sha256sum", "git")) and has_gnu_tar()
    ),
    reason="needs bash, GNU tar, zstd, sha256sum and git",
)


def build(
    out: Path, version: str = VERSION, stub: Path | None = None, check: bool = True
) -> subprocess.CompletedProcess[str]:
    env = {**os.environ, "SOURCE_DATE_EPOCH": str(EPOCH)}
    if stub is not None:
        env["SIGNORA_BUNDLE_STUB"] = str(stub)
    return subprocess.run(
        [str(SCRIPT), version, str(out)], env=env, capture_output=True, text=True, check=check
    )


def unpack(archive: Path, dest: Path) -> None:
    dest.mkdir()
    subprocess.run(["tar", "--zstd", "-xf", str(archive), "-C", str(dest)], check=True)


@pytest.fixture
def stub_python(tmp_path: Path) -> Path:
    """A stand-in for the python-build-standalone `python/` directory."""
    stub = tmp_path / "stub-python"
    (stub / "bin").mkdir(parents=True)
    (stub / "lib" / "python3.13" / "site-packages").mkdir(parents=True)
    (stub / "bin" / "python3").write_text('#!/bin/sh\necho "$@"\n')
    (stub / "bin" / "python3").chmod(0o755)
    return stub


@needs_tools
def test_stub_bundle_layout_and_launchers(tmp_path: Path, stub_python: Path) -> None:
    out = tmp_path / "out"
    build(out, stub=stub_python)
    archive = out / f"{NAME}.tar.zst"
    digest = (out / f"{NAME}.tar.zst.sha256").read_text().split()
    assert digest[1] == archive.name and len(digest[0]) == 64

    root = tmp_path / "unpacked"
    unpack(archive, root)
    assert (root / "VERSION").read_text() == f"{VERSION}\n"
    commit = subprocess.run(
        ["git", "-C", str(SCRIPT.parent), "rev-parse", "HEAD"], capture_output=True, text=True
    ).stdout.strip()
    assert (root / "COMMIT").read_text() == f"{commit}\n"
    assert (root / "python" / "bin" / "python3").is_file()
    assert (root / "site-packages").is_dir()
    # The launchers (§9), and the .pth that lets `python -I` find site-packages.
    for module in ("agent", "renderer"):
        launcher = root / "bin" / f"signora-{module}"
        assert launcher.read_text() == (
            '#!/bin/sh\nexec "$(dirname "$0")/../python/bin/python3"'
            f' -B -I -m signora_{module} "$@"\n'
        )
        assert os.access(launcher, os.X_OK)
    pth = root / "python" / "lib" / "python3.13" / "site-packages" / "signora.pth"
    assert (pth.parent / pth.read_text().strip()).resolve() == (root / "site-packages").resolve()

    # Run through a symlinked directory, as the device does (releases/current/bin/...).
    link = tmp_path / "current"
    link.symlink_to(root)
    result = subprocess.run(
        [str(link / "bin" / "signora-agent"), "--flag"], capture_output=True, text=True, check=True
    )
    assert result.stdout.strip() == "-B -I -m signora_agent --flag"

    # Normalized entries: numeric owner 0/0, the fixed mtime, no bytecode caches.
    tar_bytes = subprocess.run(["zstd", "-dc", str(archive)], capture_output=True, check=True)
    tar_path = tmp_path / "bundle.tar"
    tar_path.write_bytes(tar_bytes.stdout)
    with tarfile.open(tar_path) as tar:
        members = tar.getmembers()
    names = [m.name for m in members]
    assert names == sorted(names)
    assert {(m.uid, m.gid, m.mtime) for m in members} == {(0, 0, EPOCH)}
    assert not any("__pycache__" in n for n in names)


@needs_tools
def test_stub_bundle_is_reproducible(tmp_path: Path, stub_python: Path) -> None:
    build(tmp_path / "a", stub=stub_python)
    build(tmp_path / "b", stub=stub_python)
    first = (tmp_path / "a" / f"{NAME}.tar.zst").read_bytes()
    assert first == (tmp_path / "b" / f"{NAME}.tar.zst").read_bytes()


@needs_tools
@pytest.mark.parametrize(
    "version",
    ["", "1.2", "v1.2.3", "1.2.3/../x", "1.2.3 4", "../1.2.3", "1.2.3-rc.1", "01.2.3", "1.2.3\n"],
)
def test_invalid_version_is_rejected(tmp_path: Path, stub_python: Path, version: str) -> None:
    result = build(tmp_path / "out", version=version, stub=stub_python, check=False)
    assert result.returncode != 0
    assert "invalid version" in result.stderr
    assert not list((tmp_path / "out").glob("*"))


@needs_tools
def test_version_must_match_the_packages(tmp_path: Path, stub_python: Path) -> None:
    result = build(tmp_path / "out", version="9.9.9", stub=stub_python, check=False)
    assert result.returncode != 0
    assert "pyproject.toml has version" in result.stderr


@needs_tools
@pytest.mark.skipif(
    os.environ.get("SIGNORA_PLAYER_BUNDLE") != "1",
    reason="the full bundle build downloads about 100 MB; set SIGNORA_PLAYER_BUNDLE=1",
)
def test_full_bundle(tmp_path: Path) -> None:
    build(tmp_path / "out")
    archive = tmp_path / "out" / f"{NAME}.tar.zst"
    assert archive.stat().st_size < 60 * 1024 * 1024
    root = tmp_path / "unpacked"
    unpack(archive, root)
    site = root / "site-packages"
    for package in ("signora_agent", "signora_renderer", "signora_common", "pydantic", "PIL"):
        assert (site / package).is_dir(), package
    assert (site / "signora_renderer" / "profiles").is_dir()
    assert any((site / "signora_renderer" / "assets").iterdir())
    # Bytecode is shipped, validated by hash only, never by mtime (flags 0b01 = hash-based).
    pyc = next((site / "signora_agent" / "__pycache__").glob("main.*.pyc"))
    assert int.from_bytes(pyc.read_bytes()[4:8], "little") == 0b01
    assert list((root / "python" / "lib" / "python3.13" / "__pycache__").glob("os.*.pyc"))
    # Third-party native code is built for aarch64, never for this machine.
    libs = list((site / "cryptography").rglob("*.so"))
    assert libs
    for lib in libs:
        header = lib.read_bytes()[:20]
        assert header[:4] == b"\x7fELF" and header[18:20] == b"\xb7\x00", lib  # EM_AARCH64
    assert not list(site.rglob("direct_url.json"))
