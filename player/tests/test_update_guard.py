"""The update guard (issue #198, sync-protocol.md §12 steps 7-8, player-spec.md §5): the real
`update-guard.sh` against a temporary releases directory, with a stub `systemctl` and `sleep` on
PATH. A power cut is simulated by making the Nth command of the script fail (`set -e` ends it
there), then running the script again, as the boot after a cut does."""

import json
import os
import shutil
import subprocess
from pathlib import Path

import pytest

GUARD = Path(__file__).resolve().parents[1] / "image/stage-signora/01-system/files/update-guard.sh"
REAL_PATH = os.environ["PATH"]

# Every command that changes or reads state on disk; one shared counter, so "cut at N" is "the
# Nth of these never ran". `sleep` is separate: it is a stub that makes time pass instantly.
CUT_COMMANDS = ("jq", "sync", "mv", "ln", "rm", "date", "systemctl")

WRAPPER = """#!/bin/sh
# Counts the call; fails instead of running when it is the one the test cuts at.
n=$(cat "$STUB_DIR/count" 2>/dev/null || echo 0)
n=$((n + 1))
echo "$n" > "$STUB_DIR/count"
echo "$(basename "$0") $*" >> "$STUB_DIR/calls"
if [ "$n" = "${CUT_AT:-0}" ]; then
	echo "cut before call $n ($(basename "$0"))" >&2
	exit 99
fi
if [ "$(basename "$0")" = systemctl ]; then
	exit 0
fi
exec "$REAL_BIN/$(basename "$0")" "$@"
"""

SLEEP = """#!/bin/sh
# One second of the guard's wait. CONFIRM_AFTER=<n>: the n-th sleep is when the agent confirms.
n=$(cat "$STUB_DIR/sleeps" 2>/dev/null || echo 0)
n=$((n + 1))
echo "$n" > "$STUB_DIR/sleeps"
if [ "$n" = "${CONFIRM_AFTER:-0}" ]; then
	: > "$SIGNORA_RELEASES/confirmed-$CONFIRM_VERSION"
fi
"""


class Player:
    """A releases directory and the stubs."""

    def __init__(self, root: Path) -> None:
        self.releases = root / "releases"
        self.stub = root / "stub"
        root.mkdir(parents=True, exist_ok=True)
        self.releases.mkdir()
        self.synced = root / "synchronized"
        self.synced.touch()  # the clock is set; a test removes the file
        self.stub.mkdir()
        real = self.stub / "real"
        real.mkdir()
        for name in CUT_COMMANDS:
            found = shutil.which(name, path=REAL_PATH)
            if name != "systemctl":
                assert found, f"the guard's tests need {name}"
                (real / name).symlink_to(found)
            script = self.stub / name
            script.write_text(WRAPPER)
            script.chmod(0o755)
        sleep = self.stub / "sleep"
        sleep.write_text(SLEEP)
        sleep.chmod(0o755)

    def release(self, version: str) -> None:
        directory = self.releases / version
        (directory / "bin").mkdir(parents=True)
        (directory / "VERSION").write_text(version)
        agent = directory / "bin" / "signora-agent"
        agent.write_text("#!/bin/sh\n")
        agent.chmod(0o755)

    def link(self, name: str, version: str) -> None:
        (self.releases / name).symlink_to(version)

    def write_state(self, **fields: object) -> None:
        state = {
            "current": None,
            "previous": None,
            "pending": None,
            "pendingSince": None,
            "failed": {},
        } | fields
        (self.releases / "state.json").write_text(json.dumps(state))

    def trial(self, *, switched: bool = True, **fields: object) -> None:
        """1.0.0 runs; 1.1.0 is on trial (the links as after step 5 (c), or before it)."""
        self.release("1.0.0")
        self.release("1.1.0")
        self.link("previous", "1.0.0")
        self.link("current", "1.1.0" if switched else "1.0.0")
        self.write_state(
            current="1.1.0",
            previous="1.0.0",
            pending="1.1.0",
            pendingSince="2026-12-01T10:00:00Z",
            **fields,
        )

    def run(
        self, *, cut_at: int = 0, confirm_after: int = 0, timeout: int = 180
    ) -> subprocess.CompletedProcess[str]:
        env = {
            "PATH": f"{self.stub}:{REAL_PATH}",
            "STUB_DIR": str(self.stub),
            "REAL_BIN": str(self.stub / "real"),
            "SIGNORA_RELEASES": str(self.releases),
            "SIGNORA_GUARD_TIMEOUT": str(timeout),
            "SIGNORA_GUARD_SYNCED_FILE": str(self.synced),
            "CUT_AT": str(cut_at),
            "CONFIRM_AFTER": str(confirm_after),
            "CONFIRM_VERSION": "1.1.0",
        }
        for counter in ("count", "sleeps", "calls"):
            (self.stub / counter).unlink(missing_ok=True)
        return subprocess.run(
            ["/bin/sh", str(GUARD)], env=env, capture_output=True, text=True, timeout=60
        )

    @property
    def count(self) -> int:
        return int((self.stub / "count").read_text())

    @property
    def sleeps(self) -> int:
        path = self.stub / "sleeps"
        return int(path.read_text()) if path.exists() else 0

    @property
    def calls(self) -> list[str]:
        path = self.stub / "calls"
        return path.read_text().splitlines() if path.exists() else []

    def state(self) -> dict:
        return json.loads((self.releases / "state.json").read_text())

    def target(self, name: str) -> str:
        return os.readlink(self.releases / name)

    def restarted(self) -> bool:
        return any(call.startswith("systemctl restart") for call in self.calls)


@pytest.fixture
def player(tmp_path: Path) -> Player:
    return Player(tmp_path)


def test_no_state_file_is_a_no_op(player: Player) -> None:
    result = player.run()
    assert result.returncode == 0, result.stderr
    assert player.sleeps == 0 and not player.restarted()


@pytest.mark.parametrize("content", ["", "{", "[]", '"x"', "null"])
def test_corrupt_state_is_a_no_op(player: Player, content: str) -> None:
    (player.releases / "state.json").write_text(content)
    result = player.run()
    assert result.returncode == 0, result.stderr
    assert (player.releases / "state.json").read_text() == content
    assert player.sleeps == 0 and not player.restarted()


def test_no_pending_is_a_no_op(player: Player) -> None:
    player.write_state(current="1.0.0", previous=None)
    before = (player.releases / "state.json").read_bytes()
    result = player.run()
    assert result.returncode == 0, result.stderr
    assert (player.releases / "state.json").read_bytes() == before
    assert player.sleeps == 0 and not player.restarted()


def test_unsafe_pending_is_cleared(player: Player) -> None:
    player.write_state(pending="../x", pendingSince="2026-12-01T10:00:00Z")
    result = player.run()
    assert result.returncode == 0, result.stderr
    assert player.state()["pending"] is None


def test_confirmation_clears_pending(player: Player) -> None:
    player.trial()
    result = player.run(confirm_after=3)
    assert result.returncode == 0, result.stderr
    state = player.state()
    assert state["pending"] is None and state["pendingSince"] is None
    assert state["current"] == "1.1.0" and state["previous"] == "1.0.0"
    assert state["failed"] == {}
    assert player.target("current") == "1.1.0"
    assert player.sleeps == 3
    assert not player.restarted()


def test_already_confirmed_does_not_wait(player: Player) -> None:
    player.trial()
    (player.releases / "confirmed-1.1.0").touch()
    assert player.run().returncode == 0
    assert player.sleeps == 0 and player.state()["pending"] is None


def test_timeout_rolls_back(player: Player) -> None:
    player.trial(failed={"1.2.0": {"at": "2026-11-30T10:00:00Z", "reason": "bad_archive"}})
    result = player.run()
    assert result.returncode == 0, result.stderr
    assert player.sleeps == 180
    assert player.target("current") == "1.0.0"
    assert player.target("previous") == "1.0.0"
    state = player.state()
    assert state["current"] == "1.0.0" and state["previous"] == "1.0.0"
    assert state["pending"] is None and state["pendingSince"] is None
    assert state["failed"]["1.2.0"]["reason"] == "bad_archive"
    failure = state["failed"]["1.1.0"]
    assert failure["reason"] == "health_timeout"
    assert failure["at"].endswith("Z") and "T" in failure["at"]
    assert any(
        "systemctl restart --no-block signora-renderer.service signora-agent.service" in c
        for c in player.calls
    )
    assert not list(player.releases.glob(".*.tmp"))


def test_failed_entries_are_capped_at_sixteen(player: Player) -> None:
    old = {
        f"0.1.{i}": {"at": f"2026-11-01T00:00:{i:02d}Z", "reason": "bad_archive"} for i in range(16)
    }
    player.trial(failed=old)
    assert player.run().returncode == 0
    failed = player.state()["failed"]
    assert len(failed) == 16 and "1.1.0" in failed and "0.1.0" not in failed


def test_unknown_state_keys_survive(player: Player) -> None:
    player.trial()
    state = json.loads((player.releases / "state.json").read_text())
    state["future"] = 1
    (player.releases / "state.json").write_text(json.dumps(state))
    assert player.run().returncode == 0
    assert player.state()["future"] == 1


def test_boot_with_pending_after_the_switch_waits_and_rolls_back(player: Player) -> None:
    """A power cut during the trial: the new release is `current` and nothing confirmed."""
    player.trial()
    assert player.run(timeout=5).returncode == 0
    assert player.sleeps == 5
    assert player.target("current") == "1.0.0" and player.state()["pending"] is None


def test_boot_with_pending_after_the_switch_confirms_when_healthy(player: Player) -> None:
    player.trial()
    assert player.run(confirm_after=2).returncode == 0
    assert player.target("current") == "1.1.0" and player.state()["pending"] is None


def test_rollback_requested_before_the_link_switch(player: Player) -> None:
    """The agent was killed after step 5 (a)/(b): `current` still names the old release."""
    player.trial(switched=False)
    result = player.run()
    assert result.returncode == 0, result.stderr
    assert player.sleeps == 0  # nothing is on trial
    assert not player.restarted()  # the running release stays; no blank screen
    assert player.target("current") == "1.0.0"
    assert not any(call.startswith("ln ") for call in player.calls)  # the link was left alone
    state = player.state()
    assert state["pending"] is None
    assert state["failed"]["1.1.0"]["reason"] == "health_timeout"
    assert state["current"] == "1.0.0"
    assert (player.releases / "1.0.0").is_dir()


def test_missing_previous_never_dangles_current(player: Player) -> None:
    player.trial()
    shutil.rmtree(player.releases / "1.0.0")
    result = player.run()
    assert result.returncode == 1
    assert "no release to go back to" in result.stdout
    assert player.target("current") == "1.1.0"  # left as it was, not pointed at nothing
    assert not player.restarted()
    state = player.state()
    assert state["pending"] is None and state["current"] == "1.1.0"
    assert state["failed"]["1.1.0"]["reason"] == "health_timeout"


def test_null_previous_is_handled(player: Player) -> None:
    player.trial()
    state = player.state()
    state["previous"] = None
    (player.releases / "state.json").write_text(json.dumps(state))
    assert player.run().returncode == 1
    assert player.target("current") == "1.1.0" and player.state()["pending"] is None


def test_unsafe_previous_is_refused(player: Player) -> None:
    player.trial()
    state = player.state()
    state["previous"] = "../1.0.0"
    (player.releases / "state.json").write_text(json.dumps(state))
    assert player.run().returncode == 1
    assert player.target("current") == "1.1.0"


@pytest.mark.parametrize("scenario", ["timeout", "unswitched", "confirm"])
def test_repeated_runs_are_idempotent(player: Player, scenario: str) -> None:
    player.trial(switched=scenario != "unswitched")
    assert player.run(confirm_after=1 if scenario == "confirm" else 0).returncode == 0
    settled = (player.releases / "state.json").read_bytes(), player.target("current")
    for _ in range(3):
        result = player.run()
        assert result.returncode == 0, result.stderr
        assert player.sleeps == 0 and not player.restarted()
        assert ((player.releases / "state.json").read_bytes(), player.target("current")) == settled


def assert_working(player: Player, *, allow: set[str]) -> None:
    """After any cut: `current` names a release directory that exists, and state.json parses."""
    target = player.target("current")
    assert target in allow
    assert (player.releases / target).is_dir()
    assert player.state()["failed"] is not None


@pytest.mark.parametrize("scenario", ["timeout", "unswitched", "confirm"])
def test_a_cut_before_every_command_still_converges(tmp_path: Path, scenario: str) -> None:
    """Cuts the script before its Nth command, for every N, then runs it again (the boot after a
    power cut): it must end with `pending` cleared and `current` on a release that exists: the
    old one after a timeout, the new one after a confirmation."""

    def prepare(root: Path) -> Player:
        player = Player(root)
        player.trial(switched=scenario != "unswitched")
        if scenario == "confirm":
            (player.releases / "confirmed-1.1.0").touch()
        return player

    probe = prepare(tmp_path / "probe")
    assert probe.run().returncode == 0
    total = probe.count
    assert total > 5
    expected = "1.1.0" if scenario == "confirm" else "1.0.0"

    for cut in range(1, total + 1):
        player = prepare(tmp_path / f"cut{cut}")
        player.run(cut_at=cut)
        assert player.count >= cut, f"cut {cut} never happened"
        # What a cut leaves on disk is always usable.
        assert_working(player, allow={"1.0.0", "1.1.0"})
        second = player.run()
        assert second.returncode == 0, f"cut {cut}: {second.stdout}{second.stderr}"
        state = player.state()
        assert state["pending"] is None and state["pendingSince"] is None, f"cut {cut}"
        assert player.target("current") == expected, f"cut {cut}"
        assert state["current"] == expected, f"cut {cut}"
        if scenario != "confirm":
            assert state["failed"]["1.1.0"]["reason"] == "health_timeout", f"cut {cut}"
        else:
            assert state["failed"] == {}, f"cut {cut}"
        assert (player.releases / expected).is_dir()


@pytest.mark.parametrize("previous", ["current", "tmp", "1.0", "01.0.0", ".", "1.0.0/"])
def test_previous_must_be_a_version(player: Player, previous: str) -> None:
    player.trial()
    for name in ("current", "tmp", "1.0", "01.0.0"):  # directories that look like releases
        (player.releases / name / "bin").mkdir(parents=True, exist_ok=True)
        agent = player.releases / name / "bin" / "signora-agent"
        agent.write_text("x")
        agent.chmod(0o755)
    state = player.state()
    state["previous"] = previous
    (player.releases / "state.json").write_text(json.dumps(state))
    assert player.run().returncode == 1
    assert player.target("current") == "1.1.0"
    assert player.state()["pending"] is None


def test_previous_without_an_executable_agent_is_refused(player: Player) -> None:
    player.trial()
    (player.releases / "1.0.0" / "bin" / "signora-agent").chmod(0o644)
    assert player.run().returncode == 1
    assert player.target("current") == "1.1.0"
    assert not player.restarted()


def test_an_unsynced_clock_is_recorded_on_the_failure(player: Player) -> None:
    player.trial()
    player.synced.unlink()
    assert player.run().returncode == 0
    entry = player.state()["failed"]["1.1.0"]
    assert entry["clockSynced"] is False and entry["reason"] == "health_timeout"


def test_a_synced_clock_leaves_no_flag(player: Player) -> None:
    player.trial()
    assert player.run().returncode == 0
    assert "clockSynced" not in player.state()["failed"]["1.1.0"]
