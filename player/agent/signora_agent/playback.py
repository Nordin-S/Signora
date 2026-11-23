"""Proof of play (sync-protocol.md §11; player-spec.md §6.3, §6.4, §8): the renderer's `play_ended`
events go into the `playback_event` buffer in SQLite, and one upload loop sends them to the server.

Persisting is the only thing that earns an `ack`. The events of one read from the socket go in
with one transaction (`INSERT OR IGNORE` by id), and only after it committed does the link ack
their ids, so a crash between the two loses nothing (the renderer still holds the events and
sends them again at the next connection, where the ids are duplicates) and sends nothing twice (a
duplicate is not inserted). The upload deletes a batch only after the server answered `200`; a
crash in between uploads it again, and the server counts the repeat as a duplicate.

The buffer holds at most `MAX_BUFFERED` events; past that the oldest are dropped and counted in
`kv.dropped_playback_events`, which the check-in reports as `health.droppedPlaybackEvents`.

The renderer is untrusted input (the IPC models bound every field); the server's `200` carries
only counts, so anything it answers `200` to leaves the buffer, accepted or not (DEV-5).

The blocking methods run through `watchdog.blocking`; the async ones are for the event loop.
"""

import json
import logging
from collections.abc import Sequence
from dataclasses import dataclass
from datetime import datetime
from pathlib import Path
from typing import Any, NoReturn
from uuid import UUID

from signora_agent.api import ApiError, DeviceApi, Unreachable
from signora_agent.config import ServerState, intervals
from signora_agent.db import Database
from signora_agent.pairing import NeedsPairing, Revoked, Tokens
from signora_agent.timing import PLAYBACK_BACKOFF, Backoff, Clock
from signora_agent.watchdog import blocking
from signora_common.ipc import ItemError, PlayEnded, PlayStarted, Status
from signora_common.manifest import MAX_ITEMS, ManifestError, hex_of, parse_manifest

log = logging.getLogger(__name__)

PLAYBACK_EVENTS = "/device/v1/playback-events"
MAX_BATCH = 1000  # api-spec.md §8.6
MAX_BUFFERED = 200_000  # about 35 days at one event per 15 s (sync-protocol.md §11)
DROPPED_KEY = "dropped_playback_events"
FIRST_UPLOAD_SPREAD = 10.0  # like the first check-in after boot (sync-protocol.md §2)
MAX_MANIFEST_BYTES = 16 * 1024 * 1024  # as the renderer and `Deployments` read it

_COUNT_DROPPED = (
    "INSERT INTO kv (key, value, updated_at) VALUES (?, ?, ?)"
    " ON CONFLICT (key) DO UPDATE SET value = CAST(kv.value AS INTEGER) + ?,"
    " updated_at = excluded.updated_at"
)


def _utc(moment: datetime) -> str:
    return moment.isoformat().replace("+00:00", "Z")


@dataclass(frozen=True)
class ItemErrorReport:
    code: str
    at: datetime
    item_id: UUID


class ProofOfPlay:
    """The buffer, plus what the check-in reports from the renderer's messages: the item on
    screen and the last playback error."""

    def __init__(
        self,
        db: Database,
        clock: Clock,
        data_dir: Path,
        *,
        max_buffered: int = MAX_BUFFERED,
    ) -> None:
        self._db, self._clock = db, clock
        self._manifests = data_dir / "deployments"
        self._max_buffered = max_buffered
        self._started: tuple[UUID, datetime] | None = None  # the latest play_started
        self._error: ItemErrorReport | None = None
        # item id → advertisement id, of the manifest last used; read from disk once per hash.
        self._advertisements: tuple[str, dict[UUID, UUID]] | None = None

    # From the renderer (event loop)

    def started(self, message: PlayStarted) -> None:
        self._started = (message.item_id, message.started_at)

    def item_error(self, message: ItemError) -> None:
        self._error = ItemErrorReport(message.code, self._clock.now(), message.item_id)
        log.warning("item %s failed to play: %s", message.item_id, message.code)
        if message.code == "suspect_file":
            # sync-protocol.md §13 has the agent re-hash the file; that is not built yet (the
            # cache only checks sizes; #132), so for now the failure is reported and nothing more.
            log.warning("a file that played before failed; it is not re-verified yet")

    async def store(self, events: Sequence[PlayEnded]) -> list[UUID]:
        """Persists `events`; the ids to ack (all of them, duplicates included), or none when
        the database could not take them (they stay with the renderer)."""
        try:
            await blocking("playback events", self.add, events)
        except Exception as error:  # a full disk, a database closing at shutdown
            log.warning(
                "could not persist %d playback events: %s", len(events), type(error).__name__
            )
            return []
        return [event.id for event in events]

    # The check-in

    def last_error_block(self) -> dict[str, str] | None:
        error = self._error
        if error is None:
            return None
        return {"code": error.code, "at": _utc(error.at), "itemId": str(error.item_id)}

    async def current_item(self, status: Status | None) -> dict[str, str] | None:
        """The item on screen: the renderer's `status` says which, its `play_started` when."""
        started = self._started
        if (
            status is None
            or status.state != "playing"
            or status.item_id is None
            or status.manifest_hash is None
            or started is None
            or started[0] != status.item_id
        ):
            return None
        advertisement = await blocking(
            "advertisement", self._advertisement, status.manifest_hash, status.item_id
        )
        if advertisement is None:
            return None
        return {
            "itemId": str(status.item_id),
            "advertisementId": str(advertisement),
            "startedAt": _utc(started[1]),
        }

    def _advertisement(self, manifest_hash: str, item_id: UUID) -> UUID | None:
        cached = self._advertisements
        if cached is None or cached[0] != manifest_hash:
            try:
                with (self._manifests / hex_of(manifest_hash) / "manifest.json").open("rb") as file:
                    data = file.read(MAX_MANIFEST_BYTES + 1)
                if len(data) > MAX_MANIFEST_BYTES:
                    return None
                manifest = parse_manifest(data)
            except (OSError, ManifestError):
                return None
            by_item = {item.id: item.advertisement_id for item in manifest.items[:MAX_ITEMS]}
            cached = self._advertisements = (manifest_hash, by_item)
        return cached[1].get(item_id)

    # The buffer (blocking)

    def add(self, events: Sequence[PlayEnded]) -> None:
        """Appends `events` (one transaction): an id that is buffered already is ignored. Beyond
        the cap the oldest events are dropped and counted, in the same transaction."""
        now = self._clock.now().isoformat()
        rows = [
            (
                str(event.id),
                json.dumps(
                    event.model_dump(mode="json", by_alias=True, exclude={"type"}),
                    separators=(",", ":"),
                ),
                now,
            )
            for event in events
        ]

        def work(connection: Any) -> None:
            connection.executemany(
                "INSERT OR IGNORE INTO playback_event (id, payload, created_at) VALUES (?, ?, ?)",
                rows,
            )
            (count,) = connection.execute("SELECT COUNT(*) FROM playback_event").fetchone()
            excess = count - self._max_buffered
            if excess > 0:
                connection.execute(
                    "DELETE FROM playback_event WHERE rowid IN"
                    " (SELECT rowid FROM playback_event ORDER BY rowid LIMIT ?)",
                    (excess,),
                )
                connection.execute(_COUNT_DROPPED, (DROPPED_KEY, str(excess), now, excess))
                log.warning("the playback buffer is full: dropped the %d oldest events", excess)

        self._db.transaction(work)

    def oldest(self, limit: int = MAX_BATCH) -> list[tuple[str, str]]:
        """(id, payload JSON) of the oldest buffered events."""
        rows = self._db.run(
            "SELECT id, payload FROM playback_event ORDER BY rowid LIMIT ?", (limit,)
        )
        return [(row[0], row[1]) for row in rows]

    def delete(self, ids: Sequence[str]) -> None:
        for start in range(0, len(ids), MAX_BATCH):
            chunk = ids[start : start + MAX_BATCH]
            marks = ",".join("?" * len(chunk))
            self._db.run(f"DELETE FROM playback_event WHERE id IN ({marks})", chunk)

    def discard(self, ids: Sequence[str]) -> None:
        """Deletes events the server will never take and counts them as dropped, in one
        transaction."""
        now = self._clock.now().isoformat()

        def work(connection: Any) -> None:
            marks = ",".join("?" * len(ids))
            cursor = connection.execute(f"DELETE FROM playback_event WHERE id IN ({marks})", ids)
            if cursor.rowcount > 0:
                connection.execute(
                    _COUNT_DROPPED, (DROPPED_KEY, str(cursor.rowcount), now, cursor.rowcount)
                )

        self._db.transaction(work)

    def dropped(self) -> int:
        rows = self._db.run("SELECT value FROM kv WHERE key = ?", (DROPPED_KEY,))
        try:
            return max(0, int(rows[0][0])) if rows else 0
        except ValueError:
            return 0

    def buffered(self) -> int:
        return int(self._db.run("SELECT COUNT(*) FROM playback_event")[0][0])


class PlaybackUploader:
    """Every `playbackUploadIntervalSeconds` (and again with backoff after a failure) sends the
    oldest events, at most 1000 at a time, until the buffer is empty. One loop, one request at a
    time."""

    def __init__(
        self,
        api: DeviceApi,
        tokens: Tokens,
        clock: Clock,
        proof: ProofOfPlay,
        state: ServerState,
    ) -> None:
        self._api, self._tokens, self._clock = api, tokens, clock
        self._proof, self._state = proof, state

    async def run(self) -> NoReturn:
        backoff = Backoff(self._clock, *PLAYBACK_BACKOFF)
        await self._clock.sleep(self._clock.rng.uniform(0, FIRST_UPLOAD_SPREAD))
        while True:
            try:
                await self.drain()
            except ApiError as error:
                delay = backoff.next(error.retry_after if error.retryable else None)
                log.warning("playback upload failed (%s); retrying in %.0f s", error, delay)
            except Unreachable as error:
                delay = backoff.next()
                log.warning("playback upload failed (%s); retrying in %.0f s", error, delay)
            except (Revoked, NeedsPairing):
                # The check-in loop handles both (a wipe, or pairing again).
                delay = backoff.next()
                log.info("playback upload paused: the device is not authorized")
            except Exception as error:  # the buffer's database; never end the loop
                delay = backoff.next()
                log.warning("playback upload failed: %s", type(error).__name__)
            else:
                backoff.reset()
                delay = self._clock.jittered(intervals(self._state.config).playback_upload)
            await self._clock.sleep(delay)

    async def drain(self) -> int:
        """Uploads until the buffer is empty; the number of events the server took off our hands.
        Raises what the failed request raised, leaving the batch in the buffer."""
        sent = 0
        while batch := await blocking("playback events", self._proof.oldest, MAX_BATCH):
            ids = [row[0] for row in batch]
            body = {"events": [json.loads(row[1]) for row in batch]}
            try:
                reply = await self._post(body)
            except ApiError as error:
                if error.status != 400:
                    raise
                # The server refused a batch we built ourselves as a whole (it checks every
                # event's shape and the batch size). Retrying would block the queue forever.
                log.error(
                    "the server refused %d playback events (%s); dropping them", len(ids), error
                )
                await blocking("playback events", self._proof.discard, ids)
                continue
            await blocking("playback events", self._proof.delete, ids)
            sent += len(ids)
            counts = {key: reply.body.get(key) for key in ("accepted", "duplicates", "rejected")}
            log.info(
                "uploaded %d playback events (%s)",
                len(ids),
                ", ".join(f"{k} {v}" for k, v in counts.items() if type(v) is int),
            )
        return sent

    async def _post(self, body: dict[str, Any]) -> Any:
        """The POST, with one token refresh and retry on `401` (sync-protocol.md §3.3)."""
        token = await self._tokens.get()
        try:
            return await self._api.post(PLAYBACK_EVENTS, body, token=token)
        except ApiError as error:
            if error.status != 401:
                raise
        self._tokens.invalidate(token)
        return await self._api.post(PLAYBACK_EVENTS, body, token=await self._tokens.get())
