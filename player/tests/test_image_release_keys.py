"""Release keys in the image (issue #197, D28): the build script's checks, run without Docker (they
fail before the build starts), and the stage file that installs the keys (a full image build takes
40 minutes, so the installed result is checked statically)."""

import shutil
import subprocess
from pathlib import Path

import pytest

IMAGE = Path(__file__).resolve().parents[1] / "image"
needs_openssl = pytest.mark.skipif(shutil.which("openssl") is None, reason="needs openssl")


def make_pub(path: Path, algorithm: str = "ed25519") -> Path:
    private = path.with_suffix(".key")
    subprocess.run(["openssl", "genpkey", "-algorithm", algorithm, "-out", private], check=True)
    subprocess.run(["openssl", "pkey", "-in", private, "-pubout", "-out", path], check=True)
    private.unlink()
    return path


def build(tmp_path: Path, keys: list[str], *args: str, flavor: str = "production"):
    """Runs a copy of build-image.sh with `keys` in its release-keys directory."""
    image = tmp_path / "player" / "image"
    (image / "release-keys").mkdir(parents=True)
    shutil.copy(IMAGE / "build-image.sh", image / "build-image.sh")
    for name in keys:
        make_pub(image / "release-keys" / name)
    bundle = tmp_path / "bundle.tar.zst"
    bundle.write_bytes(b"x")
    env = {"PATH": "/usr/bin:/bin", "IMAGE_FLAVOR": flavor}
    return subprocess.run(
        [str(image / "build-image.sh"), "1.0.0", str(bundle), *args],
        env=env,
        capture_output=True,
        text=True,
    )


@needs_openssl
@pytest.mark.parametrize("keys", [[], ["release-2026.pub"]])
def test_production_needs_two_keys(tmp_path: Path, keys: list[str]) -> None:
    result = build(tmp_path, keys)
    assert result.returncode != 0
    assert "at least two release keys" in result.stderr


@needs_openssl
def test_production_with_two_keys_passes_the_key_check(tmp_path: Path) -> None:
    result = build(tmp_path, ["release-2026.pub", "recovery-2026.pub"])
    # It goes on to the next check (git, Docker), which fails in this bare directory.
    assert "release key" not in result.stderr


@needs_openssl
def test_a_key_that_is_not_ed25519_is_refused(tmp_path: Path) -> None:
    image = tmp_path / "player" / "image"
    (image / "release-keys").mkdir(parents=True)
    make_pub(image / "release-keys" / "rsa.pub", "rsa")
    shutil.copy(IMAGE / "build-image.sh", image / "build-image.sh")
    bundle = tmp_path / "bundle.tar.zst"
    bundle.write_bytes(b"x")
    result = subprocess.run(
        [str(image / "build-image.sh"), "1.0.0", str(bundle)],
        env={"PATH": "/usr/bin:/bin"},
        capture_output=True,
        text=True,
    )
    assert "not an Ed25519 public key" in result.stderr


@needs_openssl
def test_extra_release_keys_are_for_dev_only(tmp_path: Path) -> None:
    extra = make_pub(tmp_path / "dev-test.pub")
    result = build(tmp_path / "prod", [], "--release-key", str(extra))
    assert "--release-key is for IMAGE_FLAVOR=dev only" in result.stderr

    ssh = tmp_path / "id.pub"
    ssh.write_text("ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIKey test\n")
    bad = tmp_path / "bad.pub"
    bad.write_text("not a key\n")
    result = build(
        tmp_path / "dev", [], "--ssh-key", str(ssh), "--release-key", str(bad), flavor="dev"
    )
    assert "not an Ed25519 public key" in result.stderr


def test_stage_installs_every_key_world_readable() -> None:
    run = (IMAGE / "stage-signora" / "01-system" / "00-run.sh").read_text()
    assert "files/release-keys/*.pub" in run
    assert "install -m 0644" in run and "/etc/signora/release-keys/" in run
    build_script = (IMAGE / "build-image.sh").read_text()
    assert '"$stage/01-system/files/release-keys/"' in build_script


@needs_openssl
def test_the_same_key_twice_is_refused(tmp_path: Path) -> None:
    image = tmp_path / "player" / "image"
    keys = image / "release-keys"
    keys.mkdir(parents=True)
    make_pub(keys / "release-2026.pub")
    shutil.copy(keys / "release-2026.pub", keys / "recovery-2026.pub")
    shutil.copy(IMAGE / "build-image.sh", image / "build-image.sh")
    bundle = tmp_path / "bundle.tar.zst"
    bundle.write_bytes(b"x")
    result = subprocess.run(
        [str(image / "build-image.sh"), "1.0.0", str(bundle)],
        env={"PATH": "/usr/bin:/bin"},
        capture_output=True,
        text=True,
    )
    assert "are the same key" in result.stderr
