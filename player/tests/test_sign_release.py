"""The release signing script (issue #197, player-spec.md §9) and its cross-check with the device
verifier (signora_agent.releases.verify_signature, sync-protocol.md §12).

Every test runs a copy of the script inside a throwaway git repository, with a throwaway Ed25519
key made by openssl. No real key is involved.
"""

import json
import os
import pty
import shutil
import subprocess
from pathlib import Path

import pytest

from signora_agent.releases import ReleaseFailed, verify_signature

SCRIPT = Path(__file__).resolve().parents[1] / "release" / "sign-release.sh"
VERSION = "1.2.3"
KEY_ID = "release-test"
NAME = f"signora-player-{VERSION}-linux-aarch64.tar.zst"

needs_tools = pytest.mark.skipif(
    not all(shutil.which(tool) for tool in ("bash", "openssl", "git", "zstd", "tar", "sha256sum")),
    reason="needs bash, openssl, git, zstd, tar and sha256sum",
)


def run(*args: str | Path, cwd: Path, env: dict[str, str] | None = None, check: bool = True):
    return subprocess.run(
        [str(a) for a in args], cwd=cwd, capture_output=True, text=True, check=check, env=env
    )


def git(repo: Path, *args: str) -> None:
    run("git", "-c", "user.name=t", "-c", "user.email=t@example.com", *args, cwd=repo)


def make_key(directory: Path, name: str, passphrase: str | None = None) -> tuple[Path, Path]:
    private, public = directory / f"{name}.pem", directory / f"{name}.pub"
    cmd = ["openssl", "genpkey", "-algorithm", "ed25519", "-out", private]
    if passphrase:
        cmd += ["-aes-256-cbc", "-pass", f"pass:{passphrase}"]
    run(*cmd, cwd=directory)
    # The documented way to write a public key (player-spec.md §9).
    pubout = ["openssl", "pkey", "-in", private, "-pubout", "-out", public]
    if passphrase:
        pubout += ["-passin", f"pass:{passphrase}"]
    run(*pubout, cwd=directory)
    return private, public


class Setup:
    def __init__(self, root: Path) -> None:
        self.keys = root / "keys"  # outside the repository
        self.keys.mkdir()
        self.repo = root / "repo"
        (self.repo / "player" / "release").mkdir(parents=True)
        (self.repo / "player" / "image" / "release-keys").mkdir(parents=True)
        shutil.copy(SCRIPT, self.repo / "player" / "release" / "sign-release.sh")
        self.private, public = make_key(self.keys, KEY_ID)
        shutil.copy(public, self.repo / "player" / "image" / "release-keys" / f"{KEY_ID}.pub")
        self.public = public
        run("git", "init", "-q", cwd=self.repo)
        git(self.repo, "add", "-A")
        git(self.repo, "commit", "-q", "-m", "release")
        git(self.repo, "tag", f"player-v{VERSION}")
        self.out = root / "out"
        self.out.mkdir()
        self.bundle = self.make_bundle(VERSION)

    def make_bundle(self, inner_version: str, commit: str | None = None) -> Path:
        content = self.out / "content"
        content.mkdir(exist_ok=True)
        (content / "VERSION").write_text(inner_version + "\n")
        head = run("git", "rev-parse", "HEAD", cwd=self.repo).stdout.strip()
        if commit == "":  # no COMMIT file at all
            (content / "COMMIT").unlink(missing_ok=True)
        else:
            (content / "COMMIT").write_text((commit or head) + "\n")
        bundle = self.out / NAME
        run("tar", "--zstd", "-cf", bundle, "-C", content, ".", cwd=self.out)
        digest = run("sha256sum", bundle.name, cwd=self.out).stdout
        (self.out / f"{NAME}.sha256").write_text(digest)
        return bundle

    def sign(self, *extra: str, key: Path | None = None, key_id: str = KEY_ID, env=None):
        script = self.repo / "player" / "release" / "sign-release.sh"
        return run(
            script, self.bundle, "--key", key or self.private, "--key-id", key_id, *extra,
            cwd=self.repo, check=False, env=env,
        )  # fmt: skip


def sign_on_a_terminal(setup: Setup, key: Path, key_id: str, passphrase: str, *extra: str) -> int:
    """Runs the script under a pseudo-terminal and types the passphrase at openssl's prompt (it
    reads /dev/tty), as the owner would. Returns the exit status."""
    script = setup.repo / "player" / "release" / "sign-release.sh"
    pid, fd = pty.fork()
    if pid == 0:
        os.chdir(setup.repo)
        os.execv(
            str(script),
            [str(script), str(setup.bundle), "--key", str(key), "--key-id", key_id, *extra],
        )
    seen = b""
    while True:
        try:
            chunk = os.read(fd, 1024)
        except OSError:
            break
        if not chunk:
            break
        seen += chunk
        if b"pass phrase" in seen and passphrase:
            os.write(fd, passphrase.encode() + b"\n")
            passphrase = ""
    _, status = os.waitpid(pid, 0)
    return os.waitstatus_to_exitcode(status)


@pytest.fixture
def setup(tmp_path: Path) -> Setup:
    return Setup(tmp_path)


@needs_tools
def test_signature_verifies_with_the_device_verifier(setup: Setup) -> None:
    result = setup.sign("--notes", 'Line one, with "quotes" \\ & more\n\tindented')
    assert result.returncode == 0, result.stderr
    release = json.loads((setup.out / "release.json").read_text())
    assert list(release) == ["version", "sha256", "sizeBytes", "signature", "signingKeyId", "notes"]
    assert release["version"] == VERSION
    assert release["signingKeyId"] == KEY_ID
    assert release["sizeBytes"] == setup.bundle.stat().st_size
    assert release["notes"] == 'Line one, with "quotes" \\ & more\n\tindented'
    # The agent's verifier, with the key file the image would carry.
    verify_signature(
        setup.repo / "player" / "image" / "release-keys",
        release["signingKeyId"],
        release["version"],
        release["sha256"],
        release["signature"],
    )
    with pytest.raises(ReleaseFailed):
        verify_signature(
            setup.repo / "player" / "image" / "release-keys",
            KEY_ID,
            "1.2.4",
            release["sha256"],
            release["signature"],
        )


@needs_tools
def test_encrypted_key_and_output_dir(setup: Setup, tmp_path: Path) -> None:
    private, public = make_key(setup.keys, "enc", passphrase="test-only")
    shutil.copy(public, setup.repo / "player" / "image" / "release-keys" / "enc.pub")
    git(setup.repo, "add", "-A")
    git(setup.repo, "commit", "-q", "-m", "key")
    git(setup.repo, "tag", "-f", f"player-v{VERSION}")
    setup.make_bundle(VERSION)  # built from the new HEAD
    elsewhere = tmp_path / "elsewhere"
    status = sign_on_a_terminal(setup, private, "enc", "test-only", "--output-dir", str(elsewhere))
    assert status == 0
    release = json.loads((elsewhere / "release.json").read_text())
    assert not (setup.out / "release.json").exists()
    verify_signature(
        setup.repo / "player" / "image" / "release-keys",
        "enc",
        VERSION,
        release["sha256"],
        release["signature"],
    )
    assert [p.name for p in elsewhere.iterdir()] == ["release.json"]


@needs_tools
def test_an_untracked_file_outside_player_is_fine(setup: Setup) -> None:
    (setup.repo / ".claude").mkdir()
    (setup.repo / ".claude" / "x").write_text("x")
    assert setup.sign().returncode == 0


@needs_tools
def test_refuses_a_dirty_tree(setup: Setup) -> None:
    (setup.repo / "player" / "stray.txt").write_text("x")
    result = setup.sign()
    assert result.returncode != 0 and "uncommitted changes" in result.stderr
    assert not (setup.out / "release.json").exists()


@needs_tools
def test_refuses_a_missing_tag(setup: Setup) -> None:
    git(setup.repo, "tag", "-d", f"player-v{VERSION}")
    result = setup.sign()
    assert result.returncode != 0 and f"no tag player-v{VERSION}" in result.stderr


@needs_tools
def test_refuses_a_tag_that_is_not_at_head(setup: Setup) -> None:
    (setup.repo / "player" / "later.txt").write_text("x")
    git(setup.repo, "add", "-A")
    git(setup.repo, "commit", "-q", "-m", "later")
    result = setup.sign()
    assert result.returncode != 0 and "does not point at HEAD" in result.stderr


@needs_tools
def test_refuses_a_bundle_built_from_another_commit(setup: Setup) -> None:
    setup.make_bundle(VERSION, commit="0" * 40)
    result = setup.sign()
    assert result.returncode != 0 and "was built from" in result.stderr


@needs_tools
def test_refuses_a_bundle_without_a_commit_file(setup: Setup) -> None:
    setup.make_bundle(VERSION, commit="")
    result = setup.sign()
    assert result.returncode != 0 and "no COMMIT file" in result.stderr


@needs_tools
def test_refuses_a_bundle_that_does_not_match(setup: Setup) -> None:
    # The .sha256 file no longer matches the bundle.
    setup.bundle.write_bytes(setup.bundle.read_bytes() + b"x")
    result = setup.sign()
    assert result.returncode != 0 and "does not match its .sha256" in result.stderr


@needs_tools
def test_refuses_a_missing_sha256_file(setup: Setup) -> None:
    (setup.out / f"{NAME}.sha256").unlink()
    result = setup.sign()
    assert result.returncode != 0 and ".sha256" in result.stderr


@needs_tools
def test_refuses_a_version_that_differs_from_the_name(setup: Setup) -> None:
    setup.make_bundle("1.2.4")
    result = setup.sign()
    assert result.returncode != 0 and "VERSION is '1.2.4'" in result.stderr


@needs_tools
def test_refuses_a_bad_bundle_name(setup: Setup) -> None:
    renamed = setup.out / "signora-player-01.2.3-linux-aarch64.tar.zst"
    setup.bundle.rename(renamed)
    setup.bundle = renamed
    result = setup.sign()
    assert result.returncode != 0 and "is not signora-player-" in result.stderr


@needs_tools
@pytest.mark.parametrize("key_id", ["../x", "a/b", "-x", ".x", "a b", "x" * 65, "a..b", "a.b"])
def test_refuses_an_unsafe_key_id(setup: Setup, key_id: str) -> None:
    result = setup.sign(key_id=key_id)
    assert result.returncode != 0 and "invalid key ID" in result.stderr


@needs_tools
def test_refuses_the_wrong_private_key(setup: Setup) -> None:
    other, _ = make_key(setup.keys, "other")
    result = setup.sign(key=other)
    assert result.returncode != 0 and "does not verify" in result.stderr
    assert not (setup.out / "release.json").exists()


@needs_tools
def test_refuses_a_key_without_a_committed_public_key(setup: Setup) -> None:
    result = setup.sign(key_id="recovery-test")
    assert result.returncode != 0 and "no public key" in result.stderr


@needs_tools
def test_refuses_a_private_key_inside_the_repository(setup: Setup) -> None:
    inside = setup.repo / "player" / "k.pem"
    shutil.copy(setup.private, inside)
    git(setup.repo, "add", "-A")
    git(setup.repo, "commit", "-q", "-m", "oops")
    git(setup.repo, "tag", "-f", f"player-v{VERSION}")
    result = setup.sign(key=inside)
    assert result.returncode != 0 and "inside the repository" in result.stderr


@needs_tools
@pytest.mark.parametrize("notes", ["bell\a", "esc\x1b[0m", "cr\r", "x" * 2001])
def test_refuses_bad_notes(setup: Setup, notes: str) -> None:
    result = setup.sign("--notes", notes)
    assert result.returncode != 0 and "--notes" in result.stderr
