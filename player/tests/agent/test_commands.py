"""`reboot` and `upload_logs` (sync-protocol.md §10, issue #220; security.md DEV-4): each command
runs once, a result is repeated until a check-in returned 200, and a reboot comes only after its
result was delivered, once per boot."""

import asyncio
import gzip
import json
import sqlite3
import stat
import sys
import textwrap
from collections.abc import Iterator
from pathlib import Path
from typing import Any
from uuid import uuid4

import httpx
import pytest

from signora_agent import commands, system, watchdog
from signora_agent.api import DeviceApi
from signora_agent.commands import Commands, JournalError, collect_journal
from signora_agent.db import Database

CID = "0193aaaa-0000-7000-8000-000000000001"
LOGS = "/device/v1/logs"


class StubTokens:
    def __init__(self) -> None:
        self.invalidated = 0

    async def get(self) -> str:
        return f"token{self.invalidated}"

    def invalidate(self, refused: str | None = None) -> None:
        self.invalidated += 1


@pytest.fixture
def db(tmp_path: Path) -> Iterator[Database]:
    database = Database(tmp_path / "state" / "agent.db")
    yield database
    database.close()


@pytest.fixture
def boot(monkeypatch: pytest.MonkeyPatch) -> dict[str, str]:
    state = {"id": "boot-1"}
    monkeypatch.setattr(system, "boot_id", lambda: state["id"])
    return state


@pytest.fixture
def reboots(monkeypatch: pytest.MonkeyPatch) -> list[int]:
    calls: list[int] = []
    monkeypatch.setattr(commands, "_reboot", lambda: calls.append(1))
    return calls


@pytest.fixture
def fake_journalctl(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> Path:
    """A `journalctl` that records its arguments and prints FAKE_JOURNAL_LINES entries per call:
    the unit call gets the even timestamps and the kernel call the odd ones."""
    script = tmp_path / "journalctl"
    script.write_text(
        textwrap.dedent(f"""\
        #!{sys.executable}
        import json, os, sys
        with open(os.environ["FAKE_JOURNAL_ARGS"], "a") as f:
            f.write(json.dumps(sys.argv[1:]) + "\\n")
        kernel = "_TRANSPORT=kernel" in sys.argv
        order = range(int(os.environ.get("FAKE_JOURNAL_LINES", "3")))
        if "--reverse" in sys.argv:
            order = reversed(order)
        for i in order:
            stamp = 2 * i + (1 if kernel else 0)
            entry = {{"__REALTIME_TIMESTAMP": str(1000 + stamp),
                     "MESSAGE": ("kernel " if kernel else "unit ") + str(i) + "x" * 200}}
            print(json.dumps(entry), flush=True)
            if os.environ.get("FAKE_JOURNAL_HANG"):
                import time
                time.sleep(30)
        if os.environ.get("FAKE_JOURNAL_STDERR"):
            print(os.environ["FAKE_JOURNAL_STDERR"], file=sys.stderr)
        sys.exit(int(os.environ.get("FAKE_JOURNAL_EXIT", "0")))
        """)
    )
    script.chmod(script.stat().st_mode | stat.S_IXUSR)
    monkeypatch.setattr(commands, "JOURNALCTL", str(script))
    monkeypatch.setenv("FAKE_JOURNAL_ARGS", str(tmp_path / "args.jsonl"))
    return tmp_path / "args.jsonl"


def make(db: Database, clock: Any, server: Any | None = None) -> Commands:
    api = DeviceApi(
        "https://device.example.com",
        "Signora-Player/1.0.0 (test)",
        transport=server.transport() if server is not None else None,
    )
    return Commands(api, StubTokens(), clock, db)  # type: ignore[arg-type]


def delivered(kind: str, command_id: str = CID, payload: Any = None) -> list[dict[str, Any]]:
    return [{"id": command_id, "type": kind, "payload": payload or {}}]


# Execute once


def test_an_unknown_type_is_failed_once(db: Database, clock: Any) -> None:
    c = make(db, clock)
    for _ in range(3):  # a redelivery changes nothing
        c.receive(delivered("format_disk"))
    assert c.results() == [
        {"commandId": CID, "status": "failed", "result": {"error": "unsupported_command"}}
    ]


def test_malformed_commands_are_ignored(db: Database, clock: Any) -> None:
    c = make(db, clock)
    c.receive("nope")
    c.receive(
        [None, 5, {"id": "not-a-uuid", "type": "reboot"}, {"id": CID}, {"id": CID, "type": 3}]
    )
    assert c.results() == []
    assert db.run("SELECT COUNT(*) FROM executed_command") == [(0,)]


def test_a_result_is_repeated_until_a_check_in_took_it(db: Database, clock: Any) -> None:
    c = make(db, clock)
    c.receive(delivered("nope"))
    assert c.results() == c.results() != []
    c.sent([CID])
    assert c.results() == []
    c.receive(delivered("nope"))  # redelivered after the result was taken: still nothing
    assert c.results() == []


def test_executed_ids_survive_a_restart(tmp_path: Path, clock: Any) -> None:
    first = Database(tmp_path / "a.db")
    make(first, clock).receive(delivered("nope"))
    first.close()
    second = Database(tmp_path / "a.db")
    c = make(second, clock)
    c.sent([CID])
    c.receive(delivered("nope"))
    assert c.results() == []
    second.close()


# reboot


async def test_a_reboot_waits_for_its_result_to_be_delivered(
    db: Database, clock: Any, boot: Any, reboots: list[int]
) -> None:
    c = make(db, clock)
    await c.accept(delivered("reboot"))
    assert c.results() == [{"commandId": CID, "status": "succeeded", "result": {}}]
    await c.reboot_if_due()
    assert reboots == []  # the result has not been taken yet
    c.sent([CID])
    await c.reboot_if_due()
    assert reboots == [1]


async def test_a_redelivered_reboot_does_not_reboot_again(
    db: Database, clock: Any, boot: Any, reboots: list[int]
) -> None:
    c = make(db, clock)
    await c.accept(delivered("reboot"))
    c.sent([CID])
    boot["id"] = "boot-2"  # it rebooted
    await c.reboot_if_due()
    await c.accept(delivered("reboot"))
    c.sent([CID])
    await c.reboot_if_due()
    assert reboots == []
    assert db.run("SELECT COUNT(*) FROM kv WHERE key = 'pending_reboot_command'") == [(0,)]


async def test_a_stale_record_from_an_earlier_boot_does_not_swallow_a_new_reboot(
    db: Database, clock: Any, boot: Any, reboots: list[int]
) -> None:
    c = make(db, clock)
    await c.accept(delivered("reboot", CID))  # asked, then the power went before any check-in
    boot["id"] = "boot-2"
    second = str(uuid4())
    await c.accept(delivered("reboot", second))
    c.sent([CID, second])
    await c.reboot_if_due()
    assert reboots == [1]


async def test_a_reboot_that_did_not_start_is_tried_again(
    db: Database, clock: Any, boot: Any, monkeypatch: pytest.MonkeyPatch
) -> None:
    attempts: list[int] = []

    def failing() -> None:
        attempts.append(1)
        raise OSError("no systemctl")

    monkeypatch.setattr(commands, "_reboot", failing)
    c = make(db, clock)
    await c.accept(delivered("reboot"))
    c.sent([CID])
    await c.reboot_if_due()
    await c.reboot_if_due()
    assert attempts == [1, 1]


async def test_without_a_boot_id_a_reboot_fails(
    db: Database, clock: Any, monkeypatch: pytest.MonkeyPatch, reboots: list[int]
) -> None:
    monkeypatch.setattr(system, "boot_id", lambda: None)
    c = make(db, clock)
    await c.accept(delivered("reboot"))
    assert c.results()[0]["result"] == {"error": "boot_id_unavailable"}
    await c.reboot_if_due()
    assert reboots == []


async def test_a_reboot_waits_for_a_queued_upload(
    db: Database, clock: Any, boot: Any, reboots: list[int]
) -> None:
    c = make(db, clock)
    await c.accept(delivered("reboot", CID))
    await c.accept(delivered("upload_logs", str(uuid4())))
    c.sent([CID])
    await c.reboot_if_due()
    assert reboots == []  # the upload would be cut off
    c._uploads.get_nowait()
    await c.reboot_if_due()
    assert reboots == [1]


# The journal


def test_the_journal_is_the_units_and_the_kernel_merged_by_time(fake_journalctl: Path) -> None:
    members = collect_journal(24)
    entries = [json.loads(line) for line in gzip.decompress(b"".join(members)).splitlines()]
    stamps = [int(e["__REALTIME_TIMESTAMP"]) for e in entries]
    assert stamps == sorted(stamps) == [1000 + n for n in range(6)]
    assert {e["MESSAGE"].split()[0] for e in entries} == {"unit", "kernel"}
    calls = [" ".join(json.loads(line)) for line in fake_journalctl.read_text().splitlines()]
    assert sorted(calls) == [
        "-o json --no-pager --reverse --since=-24h -u signora-* -u systemd-timesyncd",
        "-o json --no-pager --reverse --since=-24h _TRANSPORT=kernel",
    ]


def test_the_oldest_entries_are_cut_to_fit(
    fake_journalctl: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    monkeypatch.setenv("FAKE_JOURNAL_LINES", "30000")
    monkeypatch.setattr(commands, "BLOCK_BYTES", 16 * 1024)
    cap = 40 * 1024
    members = collect_journal(24, cap)
    assert len(members) > 1 and sum(map(len, members)) <= cap
    stamps = [
        int(json.loads(line)["__REALTIME_TIMESTAMP"])
        for line in gzip.decompress(b"".join(members)).splitlines()
    ]
    assert stamps == sorted(stamps) and stamps[-1] == 1000 + 59999  # the newest is kept
    assert stamps[0] > 1000  # the oldest is not


def test_a_huge_entry_is_dropped_not_held(
    fake_journalctl: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    monkeypatch.setattr(commands, "MAX_LINE_BYTES", 100)  # the fake's entries are ~250 bytes
    with pytest.raises(JournalError, match="journal_empty"):  # never an empty bundle
        collect_journal(1)


def test_a_failing_journalctl_is_an_error(
    fake_journalctl: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    monkeypatch.setenv("FAKE_JOURNAL_EXIT", "1")
    with pytest.raises(JournalError, match="journal_failed"):
        collect_journal(1)


def test_a_missing_journalctl_is_an_error(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(commands, "JOURNALCTL", "/nonexistent/journalctl")
    with pytest.raises(JournalError, match="journal_unavailable"):
        collect_journal(1)


@pytest.mark.parametrize(
    "hint",
    [
        "No journal files were opened due to insufficient permissions.",
        "Hint: You are currently not seeing messages from other users and the system.",
    ],
)
def test_a_journal_the_account_may_not_read_is_forbidden(
    fake_journalctl: Path, monkeypatch: pytest.MonkeyPatch, hint: str
) -> None:
    monkeypatch.setenv("FAKE_JOURNAL_STDERR", hint)
    with pytest.raises(JournalError, match="journal_forbidden"):
        collect_journal(1)


def test_a_journal_cut_by_the_deadline_keeps_what_it_has(
    fake_journalctl: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    monkeypatch.setenv("FAKE_JOURNAL_HANG", "1")  # one entry, then nothing more for a long time
    monkeypatch.setattr(commands, "JOURNAL_TIMEOUT", 0.5)
    members = collect_journal(1)
    stamps = [
        int(json.loads(line)["__REALTIME_TIMESTAMP"])
        for line in gzip.decompress(b"".join(members)).splitlines()
    ]
    assert stamps and set(stamps) <= {1000, 1001, 1002, 1003, 1004, 1005}


def test_a_journal_that_runs_too_long_is_killed(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    script = tmp_path / "slow"
    script.write_text("#!/bin/sh\nexec sleep 30\n")
    script.chmod(0o755)
    monkeypatch.setattr(commands, "JOURNALCTL", str(script))
    monkeypatch.setattr(commands, "JOURNAL_TIMEOUT", 0.3)
    with pytest.raises(JournalError, match="journal_timeout"):
        collect_journal(1)


# upload_logs


async def run_upload(c: Commands, hours: int = 24) -> None:
    await c._upload_logs(commands._Upload(CID, hours))


async def test_the_bundle_is_uploaded_and_its_log_id_reported(
    db: Database, clock: Any, server: Any, fake_journalctl: Path
) -> None:
    c = make(db, clock, server)
    await c.accept(delivered("upload_logs", payload={"sinceHours": 6}))
    upload = c._uploads.get_nowait()
    assert upload.hours == 6
    await c._upload_logs(upload)
    log_id, body = server.log_uploads[CID]
    assert gzip.decompress(body).count(b"\n") == 6
    assert c.results() == [{"commandId": CID, "status": "succeeded", "result": {"logId": log_id}}]
    assert server.requests[-1].path == LOGS


@pytest.mark.parametrize(
    "payload", [None, {}, {"sinceHours": 0}, {"sinceHours": 169}, {"sinceHours": "5"}]
)
async def test_a_bad_window_is_the_default(db: Database, clock: Any, payload: Any) -> None:
    c = make(db, clock)
    await c.accept(delivered("upload_logs", payload=payload))
    assert c._uploads.get_nowait().hours == 24


async def test_a_redelivered_upload_is_not_queued_again(db: Database, clock: Any) -> None:
    c = make(db, clock)
    await c.accept(delivered("upload_logs"))
    await c.accept(delivered("upload_logs"))
    assert c._uploads.qsize() == 1


async def test_a_network_error_and_a_busy_server_are_retried(
    db: Database, clock: Any, server: Any, fake_journalctl: Path, problem: Any
) -> None:
    server.script(
        LOGS,
        httpx.ConnectError("down"),
        problem(409, "upload_in_progress"),
        problem(503, "unavailable", "7"),
    )
    c = make(db, clock, server)
    await run_upload(c)
    assert len([s for s in server.requests if s.path == LOGS]) == 4
    assert c.results()[0]["status"] == "succeeded"
    assert len(clock.sleeps) == 3


async def test_a_refreshed_token_is_tried_once_on_401(
    db: Database, clock: Any, server: Any, fake_journalctl: Path, problem: Any
) -> None:
    server.script(LOGS, problem(401, "token_expired"))
    c = make(db, clock, server)
    await run_upload(c)
    assert c._tokens.invalidated == 1  # type: ignore[union-attr]
    assert c.results()[0]["status"] == "succeeded"


async def test_a_command_the_server_no_longer_knows_is_dropped_silently(
    db: Database, clock: Any, server: Any, fake_journalctl: Path, problem: Any
) -> None:
    server.script(LOGS, problem(404, "not_found"))
    c = make(db, clock, server)
    await run_upload(c)
    assert c.results() == []


async def test_a_413_cuts_the_older_half_once_then_fails(
    db: Database,
    clock: Any,
    server: Any,
    fake_journalctl: Path,
    problem: Any,
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setenv("FAKE_JOURNAL_LINES", "100")
    monkeypatch.setattr(commands, "BLOCK_BYTES", 4 * 1024)
    server.script(LOGS, problem(413, "payload_too_large"))
    c = make(db, clock, server)
    await run_upload(c)
    _, body = server.log_uploads[CID]
    stamps = [
        int(json.loads(x)["__REALTIME_TIMESTAMP"]) for x in gzip.decompress(body).splitlines()
    ]
    assert stamps[-1] == 1000 + 199 and len(stamps) < 200  # older entries were cut
    assert c.results()[0]["status"] == "succeeded"

    other = str(uuid4())
    server.script(LOGS, problem(413, "payload_too_large"), problem(413, "payload_too_large"))
    await c._upload_logs(commands._Upload(other, 1))
    assert c.results()[-1] == {
        "commandId": other,
        "status": "failed",
        "result": {"error": "too_large"},
    }


async def test_a_refused_upload_is_failed(
    db: Database, clock: Any, server: Any, fake_journalctl: Path, problem: Any
) -> None:
    server.script(LOGS, problem(400, "validation_failed"))
    c = make(db, clock, server)
    await run_upload(c)
    assert c.results()[0]["result"] == {"error": "upload_refused"}


async def test_an_upload_gives_up_when_the_command_has_expired(
    db: Database, clock: Any, server: Any, fake_journalctl: Path, problem: Any
) -> None:
    server.script(LOGS, *[problem(503, "unavailable", "3600")] * 40)
    c = make(db, clock, server)
    await run_upload(c)
    assert c.results()[0]["result"] == {"error": "upload_timeout"}


async def test_an_unreadable_journal_is_failed(
    db: Database, clock: Any, server: Any, monkeypatch: pytest.MonkeyPatch
) -> None:
    monkeypatch.setattr(commands, "JOURNALCTL", "/nonexistent/journalctl")
    c = make(db, clock, server)
    await run_upload(c)
    assert c.results()[0]["result"] == {"error": "journal_unavailable"}
    assert LOGS not in server.paths()


# A reboot and an upload


async def test_a_reboot_is_held_back_by_uploads_for_five_minutes_at_most(
    db: Database, clock: Any, boot: Any, reboots: list[int]
) -> None:
    c = make(db, clock)
    await c.accept(delivered("reboot", CID))
    c.sent([CID])
    running, queued = str(uuid4()), str(uuid4())
    task = asyncio.create_task(asyncio.sleep(3600))  # an upload that never ends
    c._current, c._current_id = task, running
    c._uploads.put_nowait(commands._Upload(queued, 24))

    await c.reboot_if_due()
    clock.t += 200
    await c.reboot_if_due()
    assert reboots == [] and not task.done()  # still waiting for the uploads

    clock.t += 70  # the end of the hold is near: the uploads are stopped and answered
    await c.reboot_if_due()
    assert task.cancelled() and c._uploads.empty()
    results = {r["commandId"]: r for r in c.results()}
    assert {k: (v["status"], v["result"]) for k, v in results.items()} == {
        running: ("failed", {"error": "interrupted_by_reboot"}),
        queued: ("failed", {"error": "interrupted_by_reboot"}),
    }
    await c.reboot_if_due()
    assert reboots == []  # their results get one check-in to go up first

    c.sent(list(results))
    await c.reboot_if_due()
    assert reboots == [1]


async def test_the_reboot_does_not_wait_for_the_interrupted_results_forever(
    db: Database, clock: Any, boot: Any, reboots: list[int]
) -> None:
    c = make(db, clock)
    await c.accept(delivered("reboot", CID))
    c.sent([CID])
    c._uploads.put_nowait(commands._Upload(str(uuid4()), 24))
    await c.reboot_if_due()
    clock.t += 270
    await c.reboot_if_due()  # stopped
    clock.t += 31  # past the five minutes, and no check-in took the results
    await c.reboot_if_due()
    assert reboots == [1]


async def test_a_finished_upload_result_is_not_overwritten_by_the_interruption(
    db: Database, clock: Any
) -> None:
    c = make(db, clock)
    c._store_result(CID, "succeeded", {"logId": str(uuid4())})
    c._store_result(CID, "failed", {"error": "interrupted_by_reboot"}, replace=False)
    assert c.results()[0]["status"] == "succeeded"


async def test_an_unknown_boot_id_keeps_the_record(
    db: Database, clock: Any, boot: Any, reboots: list[int], monkeypatch: pytest.MonkeyPatch
) -> None:
    c = make(db, clock)
    await c.accept(delivered("reboot"))
    c.sent([CID])
    monkeypatch.setattr(system, "boot_id", lambda: None)
    await c.reboot_if_due()
    assert reboots == []
    assert db.run("SELECT COUNT(*) FROM kv WHERE key = 'pending_reboot_command'") == [(1,)]
    monkeypatch.setattr(system, "boot_id", lambda: boot["id"])
    await c.reboot_if_due()
    assert reboots == [1]


async def test_a_reboot_request_older_than_a_command_lives_is_dropped(
    db: Database, clock: Any, boot: Any, reboots: list[int]
) -> None:
    c = make(db, clock)
    await c.accept(delivered("reboot"))
    clock.t += commands.COMMAND_LIFETIME + 1  # the result never went up (offline for a day)
    c.sent([CID])
    await c.reboot_if_due()
    assert reboots == []
    assert db.run("SELECT COUNT(*) FROM kv WHERE key = 'pending_reboot_command'") == [(0,)]


async def test_a_database_error_never_breaks_the_reboot_check(
    tmp_path: Path, clock: Any, boot: Any, reboots: list[int]
) -> None:
    database = Database(tmp_path / "x.db")
    c = make(database, clock)
    database.close()
    with pytest.raises(sqlite3.Error):
        c.results()
    await c.reboot_if_due()  # logged, not raised
    assert reboots == []


async def test_an_upload_gives_up_when_its_command_expires_not_when_the_task_started(
    db: Database, clock: Any, server: Any, fake_journalctl: Path, problem: Any
) -> None:
    server.script(LOGS, problem(503, "unavailable", "3600"))
    c = make(db, clock, server)
    arrived = clock.monotonic() - commands.GIVE_UP_AFTER + 10  # it waited in the queue a long time
    await c._upload_logs(commands._Upload(CID, 24, arrived))
    assert c.results()[0]["result"] == {"error": "upload_timeout"}
    assert len([s for s in server.requests if s.path == LOGS]) == 1


# The watchdog and a slow upload


def slow_api(server: Any, delays: list[float], seen: list[Any]) -> DeviceApi:
    async def handler(request: httpx.Request) -> httpx.Response:
        await request.aread()
        delay = delays.pop(0) if delays else 0.0
        await asyncio.sleep(delay)
        seen.append(watchdog.wedged())  # while this request was open
        return server._handle(request)

    return DeviceApi(
        "https://device.example.com",
        "Signora-Player/1.0.0 (test)",
        transport=httpx.MockTransport(handler),
    )


async def test_a_slow_upload_does_not_trip_the_watchdog(
    db: Database, clock: Any, server: Any, fake_journalctl: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    monkeypatch.setattr(watchdog, "WEDGED_AFTER", 0.2)
    seen: list[Any] = []
    c = Commands(slow_api(server, [0.6], seen), StubTokens(), clock, db)  # type: ignore[arg-type]
    await run_upload(c)
    assert seen == [None]  # a request over the (shortened) limit was not counted as wedged
    assert c.results()[0]["status"] == "succeeded"


async def test_a_stalled_upload_times_out_and_is_tried_again(
    db: Database, clock: Any, server: Any, fake_journalctl: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    monkeypatch.setattr(commands, "UPLOAD_TIMEOUT", 0.3)
    seen: list[Any] = []
    c = Commands(slow_api(server, [30.0], seen), StubTokens(), clock, db)  # type: ignore[arg-type]
    await run_upload(c)
    assert len([s for s in server.requests if s.path == LOGS]) == 1  # the stalled one never got in
    assert c.results()[0]["status"] == "succeeded"
    assert len(clock.sleeps) == 1  # one backoff between the two tries


async def test_a_database_error_in_the_results_sends_none_and_never_breaks_the_check_in(
    tmp_path: Path, clock: Any, db: Database
) -> None:
    from signora_agent.checkin import CheckIn
    from signora_agent.config import ServerState
    from signora_agent.ipc import RendererLink

    c = make(db, clock)

    def broken(*args: Any) -> Any:
        raise sqlite3.OperationalError("disk I/O error")

    c.results = broken  # type: ignore[method-assign]
    check_in = CheckIn(
        None,  # type: ignore[arg-type]
        None,  # type: ignore[arg-type]
        clock,
        RendererLink(tmp_path / "agent.sock", clock),
        tmp_path,
        ServerState(tmp_path / "c.json"),
        player_version="1.0.0",
        commands=c,
    )
    assert (await check_in._payload(False))["commandResults"] == []
