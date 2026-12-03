"""Commands from the dashboard: `upload_logs` and `reboot` (sync-protocol.md §10, api-spec.md §8.2,
§8.7; security.md DEV-4).

Each command runs once: its id goes into `executed_command` in the transaction that starts it, so a
redelivery, a restart and a second check-in all do nothing. A result is kept in `command_result`
until a check-in that carried it returned `200`, and repeated in every check-in until then.

`reboot` is persisted as `pending_reboot_command` (the command id, the boot it was asked in and
when) in the same transaction as its `succeeded` result. The reboot itself comes only after a
check-in carrying that result returned `200`, so the dashboard never misses the answer, and the
boot id makes it happen once: a reboot that took effect changes the boot, and the next check-in
drops the record instead of rebooting again. A running or queued log upload holds a due reboot
back for at most `UPLOAD_HOLD`; after that the uploads are stopped and reported
`interrupted_by_reboot`.

`upload_logs` runs in its own task (a slow upload never delays a check-in). The command is not
persisted beyond `executed_command`: a restart in the middle of an upload loses that command, which
expires on the server after 24 hours and can be issued again (the same rule as for a power cut
before a command ran, sync-protocol.md §10).
"""

import asyncio
import collections
import gzip
import heapq
import json
import logging
import sqlite3
import subprocess
import tempfile
import threading
from collections.abc import Iterator
from dataclasses import dataclass
from typing import Any, NoReturn
from uuid import UUID

from signora_agent import system
from signora_agent.api import LOGS, ApiError, DeviceApi, Unreachable
from signora_agent.db import Database
from signora_agent.pairing import NeedsPairing, Revoked, Tokens
from signora_agent.timing import CHECK_IN_BACKOFF, Backoff, Clock
from signora_agent.watchdog import blocking

log = logging.getLogger(__name__)

PENDING_REBOOT = "pending_reboot_command"
MAX_COMMANDS = 20  # of one check-in answer; the server sends at most 5
MAX_RESULTS = 20  # of one check-in (api-spec.md §8.2)
DEFAULT_SINCE_HOURS = 24
MAX_BUNDLE_BYTES = 10 * 1024 * 1024  # api-spec.md §8.7, security.md DEV-4
MAX_LINE_BYTES = 256 * 1024  # a journal entry over this is dropped, never held
BLOCK_BYTES = 512 * 1024  # raw bytes per gzip member: the granularity of the size cap
JOURNAL_TIMEOUT = 90.0  # the watchdog withholds its ping after 120 s of one blocking call
REBOOT_TIMEOUT = 30.0
# A command expires on the server 24 hours after it was issued (api-spec.md §8.2): a reboot
# request or an upload older than that is nobody's any more.
COMMAND_LIFETIME = 24 * 3600.0
GIVE_UP_AFTER = COMMAND_LIFETIME
# An upload (its connection stays open while the bytes flow) is not watched by the agent's
# watchdog; it has its own overall limit, and httpx's per-write and per-read timeouts catch a
# stalled connection (api.py).
UPLOAD_TIMEOUT = 900.0
# A due reboot waits for uploads at most this long (measured from when it first had to wait); the
# uploads are stopped UPLOAD_GRACE before that, so their results can go up in one more check-in.
UPLOAD_HOLD = 300.0
UPLOAD_GRACE = 45.0
# What journalctl says on stderr when the account may not read the whole journal.
FORBIDDEN_HINTS = (b"insufficient permissions", b"not seeing messages from other users")

JOURNALCTL = "journalctl"
REBOOT_COMMAND = ("systemctl", "reboot")


class JournalError(Exception):
    """The journal could not be collected; `args[0]` is the error code reported to the server."""


# --- the journal ---------------------------------------------------------------------------------


def _journal_commands(hours: int) -> list[list[str]]:
    # `-u … -k` in one call matches nothing (matches of different fields are ANDed, and `-k` also
    # means "this boot only"), so the units and the kernel are two calls, merged by timestamp.
    # Newest first: when the time or the size runs out, what is kept is the most recent.
    base = [JOURNALCTL, "-o", "json", "--no-pager", "--reverse", f"--since=-{hours}h"]
    return [
        [*base, "-u", "signora-*", "-u", "systemd-timesyncd"],
        [*base, "_TRANSPORT=kernel"],
    ]


def _lines(process: "subprocess.Popen[bytes]") -> Iterator[tuple[int, bytes]]:
    """(timestamp, line) of each journal entry; an entry over MAX_LINE_BYTES or without a
    timestamp is skipped, so memory stays bounded whatever the journal holds."""
    assert process.stdout is not None
    while line := process.stdout.readline(MAX_LINE_BYTES + 1):
        if len(line) > MAX_LINE_BYTES and not line.endswith(b"\n"):
            while (rest := process.stdout.readline(MAX_LINE_BYTES)) and not rest.endswith(b"\n"):
                pass
            continue
        try:
            entry = json.loads(line)
            stamp = int(entry["__REALTIME_TIMESTAMP"])
        except (ValueError, KeyError, TypeError):
            continue
        yield stamp, line if line.endswith(b"\n") else line + b"\n"


def collect_journal(hours: int, max_bytes: int = MAX_BUNDLE_BYTES) -> list[bytes]:
    """The journal of the last `hours` hours as gzip members, oldest first (their concatenation is
    one valid gzip file). It is read newest first and stops at `max_bytes` or at the deadline, so
    what a long journal gives is its most recent part, never nothing. Raises JournalError."""
    processes: list[subprocess.Popen[bytes]] = []
    errors: list[Any] = []
    timed_out = threading.Event()

    def expire() -> None:
        timed_out.set()
        for process in processes:
            process.kill()

    timer = threading.Timer(JOURNAL_TIMEOUT, expire)
    newest_first: collections.deque[bytes] = collections.deque()
    total = 0
    block: list[bytes] = []
    block_size = 0
    cut = False

    def seal() -> bool:
        """Compresses the block into a member; False when it no longer fits."""
        nonlocal total, block, block_size
        if not block:
            return True
        member = gzip.compress(b"".join(reversed(block)), 6, mtime=0)  # chronological inside
        block, block_size = [], 0
        if total + len(member) > max_bytes:
            return False
        newest_first.append(member)
        total += len(member)
        return True

    hints = b""
    try:
        try:
            for command in _journal_commands(hours):
                errors.append(tempfile.TemporaryFile())  # noqa: SIM115 closed in finally
                processes.append(
                    subprocess.Popen(
                        command,
                        stdin=subprocess.DEVNULL,
                        stdout=subprocess.PIPE,
                        stderr=errors[-1],
                    )
                )
        except OSError:
            raise JournalError("journal_unavailable") from None
        timer.start()
        merged = heapq.merge(
            *(_lines(p) for p in processes), key=lambda item: item[0], reverse=True
        )
        for _, line in merged:
            block.append(line)
            block_size += len(line)
            if block_size >= BLOCK_BYTES and not seal():
                cut = True
                break
        else:
            cut = not seal()
    finally:
        timer.cancel()
        for process in processes:
            if process.poll() is None:
                process.kill()
            if process.stdout is not None:
                process.stdout.close()
            process.wait()
        for handle in errors:
            handle.seek(0)
            hints += handle.read(4096)
            handle.close()
    if any(hint in hints for hint in FORBIDDEN_HINTS):
        # An account outside `systemd-journal` (a device from an earlier image) sees little or
        # nothing; a bundle of that is not an answer.
        raise JournalError("journal_forbidden")
    stopped = cut or timed_out.is_set()
    if not stopped and any(process.returncode != 0 for process in processes):
        raise JournalError("journal_failed")
    if not newest_first:
        raise JournalError("journal_timeout" if timed_out.is_set() else "journal_empty")
    if stopped:
        log.warning(
            "the journal was cut short (%s): the newest entries are kept",
            "deadline" if timed_out.is_set() else "size cap",
        )
    return list(reversed(newest_first))


# --- the commands --------------------------------------------------------------------------------


@dataclass(frozen=True)
class _Upload:
    command_id: str
    hours: int
    arrived: float = 0.0  # the Clock's monotonic time when the command came in


class Commands:
    def __init__(
        self, api: DeviceApi | None, tokens: Tokens | None, clock: Clock, db: Database
    ) -> None:
        self._api, self._tokens, self._clock, self._db = api, tokens, clock, db
        self._uploads: asyncio.Queue[_Upload] = asyncio.Queue()
        self._current: asyncio.Task[None] | None = None  # the upload being run
        self._current_id: str | None = None
        self._held_since: float | None = None  # a due reboot first had to wait for uploads
        self._interrupted: list[str] = []  # the uploads stopped for a reboot

    # Results, for the check-in

    def results(self) -> list[dict[str, Any]]:
        """`commandResults` for the next check-in: every result not yet taken, oldest first."""
        rows = self._db.run(
            "SELECT command_id, status, result FROM command_result ORDER BY rowid LIMIT ?",
            (MAX_RESULTS,),
        )
        return [
            {"commandId": row[0], "status": row[1], "result": json.loads(row[2])} for row in rows
        ]

    def sent(self, command_ids: list[str]) -> None:
        """A check-in carrying these results returned `200`: they are the server's now."""
        if command_ids:
            marks = ",".join("?" * len(command_ids))
            self._db.run(f"DELETE FROM command_result WHERE command_id IN ({marks})", command_ids)

    def _unsent(self, command_ids: list[str]) -> bool:
        marks = ",".join("?" * len(command_ids))
        rows = self._db.run(
            f"SELECT 1 FROM command_result WHERE command_id IN ({marks}) LIMIT 1", command_ids
        )
        return bool(rows)

    # Receiving

    async def accept(self, commands: Any) -> None:
        """What a check-in answer delivered: persisted once each, `upload_logs` queued."""
        arrived = self._clock.monotonic()
        for upload in await blocking("commands", self.receive, commands):
            self._uploads.put_nowait(_Upload(upload.command_id, upload.hours, arrived))

    def receive(self, commands: Any) -> list["_Upload"]:
        """Persists each command once (a redelivered one is skipped) and returns the
        `upload_logs` to run. Nothing is started from here."""
        uploads: list[_Upload] = []
        if not isinstance(commands, list):
            return uploads
        for item in commands[:MAX_COMMANDS]:
            if not isinstance(item, dict):
                continue
            command_id, kind, payload = item.get("id"), item.get("type"), item.get("payload")
            try:
                command_id = str(UUID(command_id)) if isinstance(command_id, str) else None
            except ValueError:
                command_id = None
            if command_id is None or not isinstance(kind, str):
                log.warning("ignoring a command without a valid id or type")
                continue
            if self._record(command_id, kind):
                if kind == "upload_logs":
                    uploads.append(_Upload(command_id, _since_hours(payload)))
                log.info("command %s (%s) received", command_id, kind[:40])
        return uploads

    def _record(self, command_id: str, kind: str) -> bool:
        """In one transaction: marks the command executed and persists what its type needs.
        False when it ran before."""
        now = self._clock.now().isoformat()
        boot_id = system.boot_id() if kind == "reboot" else None
        pending = json.dumps(
            {"id": command_id, "bootId": boot_id, "at": now, "mono": self._clock.monotonic()}
        )

        def work(connection: Any) -> bool:
            seen = connection.execute("SELECT 1 FROM executed_command WHERE id = ?", (command_id,))
            if seen.fetchone():
                return False
            connection.execute(
                "INSERT INTO executed_command (id, executed_at) VALUES (?, ?)", (command_id, now)
            )
            if kind == "upload_logs":
                return True
            if kind == "reboot" and boot_id is not None:
                # The newest request is the one whose result must go up first; a record left by an
                # earlier boot is stale and replaced too.
                connection.execute(
                    "INSERT OR REPLACE INTO kv (key, value, updated_at) VALUES (?, ?, ?)",
                    (PENDING_REBOOT, pending, now),
                )
                result = ("succeeded", {})
            elif kind == "reboot":
                result = ("failed", {"error": "boot_id_unavailable"})
            else:
                result = ("failed", {"error": "unsupported_command"})
            connection.execute(
                "INSERT INTO command_result (command_id, status, result, created_at)"
                " VALUES (?, ?, ?, ?)",
                (command_id, result[0], json.dumps(result[1]), now),
            )
            return True

        return self._db.transaction(work)

    def _store_result(
        self, command_id: str, status: str, result: dict[str, str], *, replace: bool = True
    ) -> None:
        self._db.run(
            f"INSERT OR {'REPLACE' if replace else 'IGNORE'} INTO command_result"
            " (command_id, status, result, created_at) VALUES (?, ?, ?, ?)",
            (command_id, status, json.dumps(result), self._clock.now().isoformat()),
        )

    # reboot

    def reboot_due(self) -> str | None:
        """The id of the reboot command when one was asked for, its result has been taken by the
        server, and the device has not rebooted since. A record from an earlier boot, or older
        than a command lives, is dropped here (this is what stops a second reboot)."""
        rows = self._db.run("SELECT value FROM kv WHERE key = ?", (PENDING_REBOOT,))
        if not rows:
            return None
        try:
            pending = json.loads(rows[0][0])
            command_id, boot_id, mono = pending["id"], pending["bootId"], float(pending["mono"])
        except (ValueError, KeyError, TypeError):
            self._db.run("DELETE FROM kv WHERE key = ?", (PENDING_REBOOT,))
            return None
        current = system.boot_id()
        if current is None:
            return None  # unknown: keep the record, decide when it can be told
        if boot_id != current:
            self._db.run("DELETE FROM kv WHERE key = ?", (PENDING_REBOOT,))
            return None
        # Same boot, so the monotonic clock is comparable (the wall clock may have stepped).
        if self._clock.monotonic() - mono > COMMAND_LIFETIME:
            log.warning("dropping a reboot request that expired on the server")
            self._db.run("DELETE FROM kv WHERE key = ?", (PENDING_REBOOT,))
            return None
        if self._db.run("SELECT 1 FROM command_result WHERE command_id = ?", (command_id,)):
            return None
        return command_id

    async def reboot_if_due(self) -> None:
        """After a check-in: the reboot, once its result is delivered. Never held back by a log
        upload for more than UPLOAD_HOLD."""
        try:
            if await blocking("commands", self.reboot_due) is None:
                self._held_since = None
                return
            busy = self._current is not None or not self._uploads.empty()
            waiting = bool(self._interrupted) and await blocking(
                "commands", self._unsent, self._interrupted
            )
            if busy or waiting:
                now = self._clock.monotonic()
                if self._held_since is None:
                    self._held_since = now
                waited = now - self._held_since
                if busy and waited >= UPLOAD_HOLD - UPLOAD_GRACE:
                    await self._interrupt_uploads()
                    return  # the next check-in carries the results, then the reboot follows
                if waited < UPLOAD_HOLD:
                    return
        except sqlite3.Error as error:
            log.warning("could not check for a pending reboot: %s", type(error).__name__)
            return
        log.warning("rebooting at the dashboard's request")
        try:
            await blocking("reboot", _reboot)
        except (OSError, subprocess.SubprocessError) as error:
            # The record stays: the next check-in tries again.
            log.error("the reboot failed: %s", type(error).__name__)

    async def _interrupt_uploads(self) -> None:
        """Stops the running and the queued uploads; each is answered `failed`
        (`interrupted_by_reboot`) so the dashboard is not left waiting for a bundle."""
        ids: list[str] = []
        while not self._uploads.empty():
            ids.append(self._uploads.get_nowait().command_id)
        task = self._current
        if task is not None:
            if self._current_id is not None:
                ids.append(self._current_id)
            task.cancel()
            await asyncio.wait([task])  # not raising: a cancelled task is an outcome here
            self._current = self._current_id = None
        log.warning("stopping %d log upload(s) for the reboot", len(ids))
        for command_id in ids:
            # Not over a result the upload managed to store first.
            await blocking(
                "commands",
                lambda command_id=command_id: self._store_result(
                    command_id, "failed", {"error": "interrupted_by_reboot"}, replace=False
                ),
            )
        self._interrupted = ids

    # upload_logs

    async def run(self) -> NoReturn:
        while True:
            upload = await self._uploads.get()
            self._current_id = upload.command_id
            self._current = task = asyncio.create_task(self._upload_logs(upload))
            try:
                await asyncio.wait([task])
            finally:
                if not task.done():  # this loop is being cancelled
                    task.cancel()
                self._current = self._current_id = None
            if task.cancelled():
                continue  # stopped for a reboot
            error = task.exception()
            if isinstance(error, Revoked | NeedsPairing):
                log.info("log upload dropped: the device is not authorized")  # a wipe follows
            elif error is not None:  # never end the loop; the command expires on the server
                log.error("log upload failed: %s", type(error).__name__)

    async def _upload_logs(self, upload: _Upload) -> None:
        try:
            members = await blocking("journal", collect_journal, upload.hours)
        except JournalError as error:
            await self._fail(upload.command_id, str(error))
            return
        backoff = Backoff(self._clock, *CHECK_IN_BACKOFF)
        give_up = upload.arrived + GIVE_UP_AFTER  # the command expires on the server by then
        cut = False
        while True:
            try:
                async with asyncio.timeout(UPLOAD_TIMEOUT):
                    reply = await self._post(upload.command_id, b"".join(members))
            except TimeoutError:
                delay = backoff.next()
                log.warning("log upload timed out; retrying in %.0f s", delay)
            except ApiError as error:
                if error.status == 404:
                    # Expired, or no longer this device's: nobody is waiting for an answer.
                    log.info("log upload %s: the server no longer wants it", upload.command_id)
                    return
                if error.status == 413:
                    if cut or len(members) < 2:
                        await self._fail(upload.command_id, "too_large")
                        return
                    members, cut = members[len(members) // 2 :], True  # the older half goes
                    continue
                if not (error.retryable or error.code == "upload_in_progress"):
                    log.error("log upload refused: %s", error)
                    await self._fail(upload.command_id, "upload_refused")
                    return
                delay = backoff.next(error.retry_after)
                log.warning("log upload failed (%s); retrying in %.0f s", error, delay)
            except Unreachable as error:
                delay = backoff.next()
                log.warning("log upload failed (%s); retrying in %.0f s", error, delay)
            else:
                log_id = reply.body.get("logId")
                try:
                    log_id = str(UUID(log_id)) if isinstance(log_id, str) else None
                except ValueError:
                    log_id = None
                if log_id is None:
                    await self._fail(upload.command_id, "invalid_response")
                else:
                    await blocking(
                        "commands",
                        self._store_result,
                        upload.command_id,
                        "succeeded",
                        {"logId": log_id},
                    )
                    log.info("logs uploaded for command %s", upload.command_id)
                return
            if self._clock.monotonic() + delay > give_up:
                await self._fail(upload.command_id, "upload_timeout")
                return
            await self._clock.sleep(delay)

    async def _fail(self, command_id: str, error: str) -> None:
        await blocking("commands", self._store_result, command_id, "failed", {"error": error})

    async def _post(self, command_id: str, bundle: bytes) -> Any:
        """The upload, with one token refresh and retry on `401` (sync-protocol.md §3.3)."""
        assert self._api is not None and self._tokens is not None
        params = {"commandId": command_id}
        token = await self._tokens.get()
        try:
            return await self._api.post_gzip(LOGS, bundle, params=params, token=token)
        except ApiError as error:
            if error.status != 401:
                raise
        self._tokens.invalidate(token)
        return await self._api.post_gzip(
            LOGS, bundle, params=params, token=await self._tokens.get()
        )


def _since_hours(payload: Any) -> int:
    hours = payload.get("sinceHours") if isinstance(payload, dict) else None
    if type(hours) is int and 1 <= hours <= 168:
        return hours
    return DEFAULT_SINCE_HOURS


def _reboot() -> None:
    subprocess.run(
        REBOOT_COMMAND,
        stdin=subprocess.DEVNULL,
        capture_output=True,
        timeout=REBOOT_TIMEOUT,
        check=True,
    )
