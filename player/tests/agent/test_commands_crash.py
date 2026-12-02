"""Crash safety of the `reboot` command (sync-protocol.md §10, issue #220): the command loop is
killed with SIGKILL at random points, and the device must still reboot exactly once, with the
`succeeded` result delivered before that reboot, however often the server redelivers the command.

`crash_commands.py` runs the real `Commands` and agent database; a "reboot" there is a new boot id
and the end of the process (exit 75), which this test answers by starting it again, as systemd
starts the agent after a boot.

SIGNORA_CRASH_RUNS sets the number of runs (default 8, as in test_crash.py)."""

import json
import os
import random
import sqlite3
import subprocess
import sys
import time
from pathlib import Path
from uuid import uuid4

import pytest

HERE = Path(__file__).parent
RUNS = int(os.environ.get("SIGNORA_CRASH_RUNS", "8"))
REBOOT_EXIT = 75


def start(root: Path, seed: int, command_id: str, upload_id: str) -> subprocess.Popen[str]:
    return subprocess.Popen(
        [
            sys.executable,
            str(HERE / "crash_commands.py"),
            str(root),
            str(seed),
            command_id,
            upload_id,
        ],
        stdout=subprocess.PIPE,
        text=True,
    )


@pytest.mark.parametrize("run", range(RUNS))
def test_a_killed_reboot_sequence_reboots_once_and_reports_first(run: int, tmp_path: Path) -> None:
    rng = random.Random(run)
    (tmp_path / "boot").write_text("0")
    command_id, upload_id = str(uuid4()), str(uuid4())

    for attempt in range(rng.randint(1, 4)):
        child = start(tmp_path, run * 100 + attempt, command_id, upload_id)
        assert child.stdout is not None and child.stdout.readline().strip() == "ready"
        time.sleep(rng.uniform(0.0, 0.25))
        child.kill()
        child.wait()

    # Now it is left alone: it runs to the end, starting again after a reboot.
    for attempt in range(4):
        child = start(tmp_path, run * 100 + 50 + attempt, command_id, upload_id)
        assert child.stdout is not None
        output = child.stdout.read()
        code = child.wait(timeout=60)
        if code == 0:
            assert "done" in output
            break
        assert code == REBOOT_EXIT
    else:
        pytest.fail("the loop never ran to the end")

    assert (tmp_path / "boot").read_text() == "1"  # one reboot, not none and not two
    received = [json.loads(line) for line in (tmp_path / "received.jsonl").read_text().splitlines()]
    reboot_results = [r for r in received if r["commandId"] == command_id]
    upload_results = [r for r in received if r["commandId"] == upload_id]
    assert {r["commandId"] for r in received} <= {command_id, upload_id}
    assert all(r["status"] == "succeeded" for r in reboot_results)
    assert any(r["boot"] == "0" for r in reboot_results)  # the result went up before the reboot
    # The upload never ran: whatever the server heard of it is that the reboot stopped it.
    assert all(
        (r["status"], r["result"]) == ("failed", {"error": "interrupted_by_reboot"})
        for r in upload_results
    )
    with sqlite3.connect(tmp_path / "state" / "agent.db") as connection:
        assert connection.execute("SELECT COUNT(*) FROM command_result").fetchone() == (0,)
        executed = {row[0] for row in connection.execute("SELECT id FROM executed_command")}
        assert executed == {command_id, upload_id}
        assert connection.execute(
            "SELECT COUNT(*) FROM kv WHERE key LIKE 'pending%'"
        ).fetchone() == (0,)
