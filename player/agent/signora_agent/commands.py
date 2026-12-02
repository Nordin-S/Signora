"""Commands from the dashboard: `upload_logs` and `reboot` (sync-protocol.md §10, api-spec.md §8.2,
§8.7; security.md DEV-4).

Each command runs once: its id goes into `executed_command` in the transaction that starts it, so a
redelivery, a restart and a second check-in all do nothing. A result is kept in `command_result`
until a check-in that carried it returned `200`, and repeated in every check-in until then.

`reboot` is persisted as `pending_reboot_command` (the command id and the boot it was asked in) in
the same transaction as its `succeeded` result. The reboot itself comes only after a check-in
carrying that result returned `200`, so the dashboard never misses the answer, and the boot id
makes it happen once: a reboot that took effect changes the boot, and the next check-in drops the
record instead of rebooting again.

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
import subprocess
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
BLOCK_BYTES = 512 * 1024  # raw bytes per gzip member: the granularity of cutting the oldest
JOURNAL_TIMEOUT = 90.0  # the watchdog withholds its ping after 120 s of one blocking call
REBOOT_TIMEOUT = 30.0
# A command expires on the server 24 hours after it was issued (api-spec.md §8.2).
GIVE_UP_AFTER = 24 * 3600.0

JOURNALCTL = "journalctl"
REBOOT_COMMAND = ("systemctl", "reboot")


class JournalError(Exception):
    """The journal could not be collected; `args[0]` is the error code reported to the server."""


# --- the journal ---------------------------------------------------------------------------------


def _journal_commands(hours: int) -> list[list[str]]:
    # `-u … -k` in one call matches nothing (matches of different fields are ANDed, and `-k` also
    # means "this boot only"), so the units and the kernel are two calls, merged by timestamp.
    base = [JOURNALCTL, "-o", "json", "--no-pager", f"--since=-{hours}h"]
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
    """The journal of the last `hours` hours as gzip members (their concatenation is one valid gzip
    file), newest entries kept: the oldest members are dropped until the whole is within
    `max_bytes`. Raises JournalError."""
    processes: list[subprocess.Popen[bytes]] = []
    timed_out = threading.Event()

    def stop() -> None:
        timed_out.set()
        for process in processes:
            process.kill()

    timer = threading.Timer(JOURNAL_TIMEOUT, stop)
    members: collections.deque[bytes] = collections.deque()
    total = 0
    block: list[bytes] = []
    block_size = 0

    def seal() -> None:
        nonlocal total, block, block_size
        if not block:
            return
        member = gzip.compress(b"".join(block), 6, mtime=0)
        block, block_size = [], 0
        members.append(member)
        total += len(member)
        while total > max_bytes and len(members) > 1:
            total -= len(members.popleft())

    try:
        try:
            for command in _journal_commands(hours):
                processes.append(
                    subprocess.Popen(
                        command,
                        stdin=subprocess.DEVNULL,
                        stdout=subprocess.PIPE,
                        stderr=subprocess.DEVNULL,
                    )
                )
        except OSError:
            raise JournalError("journal_unavailable") from None
        timer.start()
        for _, line in heapq.merge(*(_lines(p) for p in processes), key=lambda item: item[0]):
            block.append(line)
            block_size += len(line)
            if block_size >= BLOCK_BYTES:
                seal()
        seal()
    finally:
        timer.cancel()
        for process in processes:
            if process.poll() is None:
                process.kill()
            if process.stdout is not None:
                process.stdout.close()
            process.wait()
    if timed_out.is_set():
        raise JournalError("journal_timeout")
    if any(process.returncode != 0 for process in processes):
        raise JournalError("journal_failed")
    if not members:
        members.append(gzip.compress(b"", 6, mtime=0))  # an empty journal is still a valid bundle
    if sum(map(len, members)) > max_bytes:  # one member alone cannot exceed it, but be sure
        raise JournalError("too_large")
    return list(members)


# --- the commands --------------------------------------------------------------------------------


@dataclass(frozen=True)
class _Upload:
    command_id: str
    hours: int


class Commands:
    def __init__(
        self, api: DeviceApi | None, tokens: Tokens | None, clock: Clock, db: Database
    ) -> None:
        self._api, self._tokens, self._clock, self._db = api, tokens, clock, db
        self._uploads: asyncio.Queue[_Upload] = asyncio.Queue()
        self._uploading = False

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

    # Receiving

    async def accept(self, commands: Any) -> None:
        """What a check-in answer delivered: persisted once each, `upload_logs` queued."""
        for upload in await blocking("commands", self.receive, commands):
            self._uploads.put_nowait(upload)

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
                    (PENDING_REBOOT, json.dumps({"id": command_id, "bootId": boot_id}), now),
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

    def _store_result(self, command_id: str, status: str, result: dict[str, str]) -> None:
        self._db.run(
            "INSERT OR REPLACE INTO command_result (command_id, status, result, created_at)"
            " VALUES (?, ?, ?, ?)",
            (command_id, status, json.dumps(result), self._clock.now().isoformat()),
        )

    # reboot

    def reboot_due(self) -> bool:
        """True when a reboot was asked for, its result has been taken by the server, and the
        device has not rebooted since. A record from an earlier boot is dropped here."""
        rows = self._db.run("SELECT value FROM kv WHERE key = ?", (PENDING_REBOOT,))
        if not rows:
            return False
        try:
            pending = json.loads(rows[0][0])
            command_id, boot_id = pending["id"], pending["bootId"]
        except (ValueError, KeyError, TypeError):
            self._db.run("DELETE FROM kv WHERE key = ?", (PENDING_REBOOT,))
            return False
        if boot_id != system.boot_id():
            # It rebooted (or lost power): done. This is what stops a second reboot.
            self._db.run("DELETE FROM kv WHERE key = ?", (PENDING_REBOOT,))
            return False
        unsent = self._db.run("SELECT 1 FROM command_result WHERE command_id = ?", (command_id,))
        return not unsent

    async def reboot_if_due(self) -> None:
        """After a check-in: the reboot, once its result is delivered."""
        if self._uploading or not self._uploads.empty():
            return  # the upload would be cut off
        if not await blocking("commands", self.reboot_due):
            return
        log.warning("rebooting at the dashboard's request")
        try:
            await blocking("reboot", _reboot)
        except (OSError, subprocess.SubprocessError) as error:
            # The record stays: the next check-in tries again.
            log.error("the reboot failed: %s", type(error).__name__)

    # upload_logs

    async def run(self) -> NoReturn:
        while True:
            upload = await self._uploads.get()
            self._uploading = True
            try:
                await self._upload_logs(upload)
            except (Revoked, NeedsPairing):
                log.info("log upload dropped: the device is not authorized")  # a wipe follows
            except Exception as error:  # never end the loop; the command expires on the server
                log.error("log upload failed: %s", type(error).__name__)
            finally:
                self._uploading = False

    async def _upload_logs(self, upload: _Upload) -> None:
        try:
            members = await blocking("journal", collect_journal, upload.hours)
        except JournalError as error:
            await self._fail(upload.command_id, str(error))
            return
        backoff = Backoff(self._clock, *CHECK_IN_BACKOFF)
        give_up = self._clock.monotonic() + GIVE_UP_AFTER
        cut = False
        while True:
            try:
                reply = await self._post(upload.command_id, b"".join(members))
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
