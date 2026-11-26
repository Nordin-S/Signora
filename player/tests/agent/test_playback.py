"""Proof of play in the agent (sync-protocol.md §11; player-spec.md §6.3, §6.4, §8; security.md
DEV-5, DEV-7): the SQLite buffer, the ack that follows its commit, the upload loop and what the
check-in reports from the renderer's messages."""

import asyncio
import json
import sqlite3
from collections.abc import Callable, Iterator
from datetime import UTC, datetime, timedelta
from pathlib import Path
from typing import Any
from uuid import UUID, uuid4

import httpx
import pytest

from signora_agent.api import ApiError, DeviceApi, Unreachable
from signora_agent.config import ServerState, intervals
from signora_agent.db import Database
from signora_agent.ipc import PlaybackState, RendererLink
from signora_agent.playback import (
    MAX_BATCH,
    MAX_BUFFERED,
    PlaybackUploader,
    ProofOfPlay,
)
from signora_common.ipc import (
    Ack,
    Display,
    ItemError,
    LineSplitter,
    PlayEnded,
    PlayStarted,
    Status,
    decode_agent_message,
    encode,
)

PLAYBACK = "/device/v1/playback-events"
T0 = datetime(2026, 11, 20, 10, 0, tzinfo=UTC)
HASH = "sha256:" + "a" * 64
CHECKSUM = "sha256:" + "b" * 64
DISPLAY = Display(connected=True, width=1920, height=1080, refresh_hz=60.0)


def ended(index: int = 0, **changes: Any) -> PlayEnded:
    fields: dict[str, Any] = {
        "id": uuid4(),
        "deployment_id": uuid4(),
        "manifest_hash": HASH,
        "item_id": uuid4(),
        "advertisement_id": uuid4(),
        "asset_checksum": CHECKSUM,
        "started_at": T0 + timedelta(seconds=15 * index),
        "ended_at": T0 + timedelta(seconds=15 * index + 15),
        "duration_ms": 15000,
        "status": "completed",
        "error_code": None,
        "clock_synced": True,
    }
    return PlayEnded(**{**fields, **changes})


class StubTokens:
    def __init__(self) -> None:
        self.invalidated = 0
        self._n = 0

    async def get(self) -> str:
        self._n += 1
        return f"token-{self._n}"

    def invalidate(self, refused: str | None = None) -> None:
        self.invalidated += 1


@pytest.fixture
def db(tmp_path: Path) -> Iterator[Database]:
    database = Database(tmp_path / "state" / "agent.db")
    yield database
    database.close()


@pytest.fixture
def link_state() -> PlaybackState:
    return PlaybackState()


@pytest.fixture
def proof(db: Database, clock: Any, tmp_path: Path, link_state: PlaybackState) -> ProofOfPlay:
    return ProofOfPlay(db, clock, tmp_path, link_state)


class Uploading:
    def __init__(self, server: Any, clock: Any, proof: ProofOfPlay, state: ServerState) -> None:
        self.api = DeviceApi(
            "https://device.example.com", "Signora-Player/1.0.0 (test)", server.transport()
        )
        self.tokens = StubTokens()
        self.uploader = PlaybackUploader(self.api, self.tokens, clock, proof, state)  # type: ignore[arg-type]


@pytest.fixture
def uploading(server: Any, clock: Any, proof: ProofOfPlay, tmp_path: Path) -> Uploading:
    return Uploading(server, clock, proof, ServerState(tmp_path / "agent-config.json"))


# The buffer


async def test_events_are_stored_as_the_server_takes_them(proof: ProofOfPlay) -> None:
    event = ended(error_code="decode_failed", status="failed")
    assert await proof.store([event]) == [event.id]
    ((event_id, payload),) = proof.oldest()
    assert event_id == str(event.id)
    # Field for field api-spec.md §8.6: camelCase, UTC with `Z`, no IPC `type`.
    assert json.loads(payload) == {
        "id": str(event.id),
        "deploymentId": str(event.deployment_id),
        "manifestHash": HASH,
        "itemId": str(event.item_id),
        "advertisementId": str(event.advertisement_id),
        "assetChecksum": CHECKSUM,
        "startedAt": "2026-11-20T10:00:00Z",
        "endedAt": "2026-11-20T10:00:15Z",
        "durationMs": 15000,
        "status": "failed",
        "errorCode": "decode_failed",
        "clockSynced": True,
    }


async def test_a_duplicate_id_is_ignored_and_still_acked(proof: ProofOfPlay) -> None:
    event = ended()
    assert await proof.store([event]) == [event.id]
    assert await proof.store([event, event]) == [event.id, event.id]
    assert proof.buffered() == 1


async def test_a_crash_before_the_commit_stores_nothing_and_acks_nothing(
    proof: ProofOfPlay, db: Database, monkeypatch: pytest.MonkeyPatch
) -> None:
    events = [ended(i) for i in range(3)]
    real = db.transaction

    def crash(work: Callable[[sqlite3.Connection], Any]) -> None:
        def half(connection: sqlite3.Connection) -> None:
            work(connection)  # every row inserted ...
            raise OSError("power cut")  # ... but never committed

        real(half)

    monkeypatch.setattr(db, "transaction", crash)
    assert await proof.store(events) == []  # no ack: the renderer keeps all three
    assert proof.buffered() == 0
    monkeypatch.undo()
    assert await proof.store(events) == [e.id for e in events]  # it sends them again
    assert proof.buffered() == 3


async def test_a_crash_between_commit_and_ack_loses_and_doubles_nothing(
    tmp_path: Path, clock: Any, server: Any
) -> None:
    path = tmp_path / "state" / "agent.db"
    events = [ended(i) for i in range(5)]
    first = Database(path)
    await ProofOfPlay(first, clock, tmp_path).store(events)  # committed; the ack never went out
    first.close()  # the agent is gone

    # Restarted: the renderer still has all five and sends them again at the next connection.
    second = Database(path)
    proof = ProofOfPlay(second, clock, tmp_path)
    assert proof.buffered() == 5  # nothing lost
    assert await proof.store(events) == [e.id for e in events]
    assert proof.buffered() == 5  # nothing doubled
    uploading = Uploading(server, clock, proof, ServerState(tmp_path / "c.json"))
    assert await uploading.uploader.drain() == 5
    assert sorted(server.playback_batches[0]) == sorted(str(e.id) for e in events)
    assert len(server.playback_batches) == 1
    second.close()


async def test_the_buffer_keeps_the_newest_events_and_counts_the_dropped(
    db: Database, clock: Any, tmp_path: Path
) -> None:
    proof = ProofOfPlay(db, clock, tmp_path, max_buffered=5)
    events = [ended(i) for i in range(8)]
    await proof.store(events[:4])
    assert proof.dropped() == 0
    await proof.store(events[4:])
    assert proof.buffered() == 5
    assert [row[0] for row in proof.oldest()] == [str(e.id) for e in events[3:]]
    assert proof.dropped() == 3
    await proof.store([ended(9), ended(10)])
    assert proof.buffered() == 5 and proof.dropped() == 5
    # The count survives a restart.
    db.close()
    reopened = Database(tmp_path / "state" / "agent.db")
    assert ProofOfPlay(reopened, clock, tmp_path).dropped() == 5
    reopened.close()


def test_the_cap_is_200_000_events() -> None:
    assert MAX_BUFFERED == 200_000 and MAX_BATCH == 1000


# The upload


async def test_the_upload_sends_batches_of_at_most_1000_oldest_first(
    proof: ProofOfPlay, uploading: Uploading, server: Any
) -> None:
    events = [ended(i) for i in range(2500)]
    await proof.store(events)
    assert await uploading.uploader.drain() == 2500
    assert [len(batch) for batch in server.playback_batches] == [1000, 1000, 500]
    assert [i for batch in server.playback_batches for i in batch] == [str(e.id) for e in events]
    assert proof.buffered() == 0


async def test_accepted_duplicate_and_rejected_events_all_leave_the_buffer(
    proof: ProofOfPlay, uploading: Uploading, server: Any
) -> None:
    ok, repeated, foreign = ended(0), ended(1), ended(2)
    server.played[str(repeated.id)] = {}
    server.rejected_ids.add(str(foreign.id))  # DEV-5: not this device's content
    await proof.store([ok, repeated, foreign])
    await uploading.uploader.drain()
    assert proof.buffered() == 0
    assert set(server.played) == {str(ok.id), str(repeated.id)}


async def test_events_stay_buffered_while_the_server_fails(
    proof: ProofOfPlay, uploading: Uploading, server: Any, problem: Any
) -> None:
    await proof.store([ended(0), ended(1)])
    server.script(PLAYBACK, problem(503, "unavailable", "7"))
    with pytest.raises(ApiError) as failed:
        await uploading.uploader.drain()
    assert failed.value.retryable and failed.value.retry_after is not None
    server.script(PLAYBACK, httpx.ConnectError("down"))
    with pytest.raises(Unreachable):
        await uploading.uploader.drain()
    assert proof.buffered() == 2


async def test_an_expired_token_is_refreshed_once(
    proof: ProofOfPlay, uploading: Uploading, server: Any, problem: Any
) -> None:
    await proof.store([ended()])
    server.script(PLAYBACK, problem(401, "token_expired"))
    assert await uploading.uploader.drain() == 1
    assert uploading.tokens.invalidated == 1
    assert proof.buffered() == 0


async def test_a_batch_the_server_refuses_whole_is_dropped_and_counted(
    proof: ProofOfPlay, uploading: Uploading, server: Any, problem: Any
) -> None:
    """A `400` means nothing in the batch was stored and a retry would be refused alike: it must
    not block the events behind it."""
    await proof.store([ended(0), ended(1)])
    server.script(PLAYBACK, problem(400, "validation_failed"))
    assert await uploading.uploader.drain() == 0
    assert proof.buffered() == 0 and proof.dropped() == 2


@pytest.mark.playback_upload
async def test_the_loop_uploads_every_interval_and_backs_off_after_a_failure(
    proof: ProofOfPlay, uploading: Uploading, server: Any, clock: Any, problem: Any
) -> None:
    server.script(PLAYBACK, problem(503, "unavailable"), problem(503, "unavailable"))
    await proof.store([ended(0)])
    task = asyncio.create_task(uploading.uploader.run())
    try:
        await _until(lambda: len(clock.sleeps) >= 4)
        # Two failures back off (30 s base, doubling, full jitter); then it is quiet for the
        # configured interval, jittered ±10 %.
        assert len(server.bodies(PLAYBACK)) == 3 and len(server.played) == 1
        spread, first, second, quiet = clock.sleeps[:4]
        assert 0 <= spread <= 10
        assert 15 <= first <= 30 and 30 <= second <= 60
        assert 270 <= quiet <= 330
        await proof.store([ended(1)])
        await _until(lambda: len(server.played) == 2)
    finally:
        task.cancel()
        await asyncio.gather(task, return_exceptions=True)


async def _until(check: Callable[[], object], timeout: float = 5.0) -> None:
    """A wall-clock deadline, not a count of loop turns: the agent opens its database in a
    thread first, which a slow CI runner can take seconds over (#138)."""
    deadline = asyncio.get_running_loop().time() + timeout
    while not check():
        if asyncio.get_running_loop().time() > deadline:
            raise AssertionError("condition not met")
        await asyncio.sleep(0.001)


def test_the_upload_interval_comes_from_the_server_within_bounds() -> None:
    assert intervals({}).playback_upload == 300.0
    assert intervals({"playbackUploadIntervalSeconds": 60}).playback_upload == 60.0
    assert intervals({"playbackUploadIntervalSeconds": 1}).playback_upload == 30.0
    assert intervals({"playbackUploadIntervalSeconds": 10**9}).playback_upload == 3600.0
    assert intervals({"playbackUploadIntervalSeconds": "5"}).playback_upload == 300.0


# The check-in's view


def started(item_id: UUID, at: datetime = T0) -> PlayStarted:
    return PlayStarted(event_id=uuid4(), item_id=item_id, started_at=at)


def playing(item_id: UUID) -> Status:
    return Status(state="playing", manifest_hash=HASH, item_id=item_id, display=DISPLAY)


def write_manifest(data_dir: Path, item_id: UUID, advertisement_id: UUID) -> None:
    """A manifest of one item under the directory name `HASH` (the lookup does not re-hash)."""
    directory = data_dir / "deployments" / ("a" * 64)
    directory.mkdir(parents=True)
    (directory / "manifest.json").write_text(
        json.dumps(
            {
                "schemaVersion": 1,
                "deploymentId": str(uuid4()),
                "deploymentVersion": 1,
                "createdAt": "2026-11-15T10:00:00.000Z",
                "display": {"rotation": 0, "width": 1920, "height": 1080},
                "fallback": None,
                "items": [
                    {
                        "id": str(item_id),
                        "advertisementId": str(advertisement_id),
                        "type": "image",
                        "asset": {
                            "checksum": CHECKSUM,
                            "mimeType": "image/jpeg",
                            "sizeBytes": 10,
                            "width": 1920,
                            "height": 1080,
                            "durationMs": None,
                            "rendition": "image_1080p",
                        },
                        "durationSeconds": 10,
                        "fit": "contain",
                        "background": "#000000",
                    }
                ],
            }
        )
    )


async def test_the_current_item_is_the_one_status_names_with_its_play_started(
    proof: ProofOfPlay, link_state: PlaybackState, tmp_path: Path
) -> None:
    item, advertisement = uuid4(), uuid4()
    write_manifest(tmp_path, item, advertisement)
    assert await proof.current_item(playing(item)) is None  # no play_started yet
    link_state.started = (item, T0 + timedelta(milliseconds=120))
    assert await proof.current_item(playing(item)) == {
        "itemId": str(item),
        "advertisementId": str(advertisement),
        "startedAt": "2026-11-20T10:00:00.120000Z",
    }
    assert await proof.current_item(playing(uuid4())) is None  # another item is on screen
    assert await proof.current_item(None) is None  # no renderer
    idle = Status(state="idle", manifest_hash=None, item_id=None, display=DISPLAY)
    assert await proof.current_item(idle) is None


async def test_an_item_the_manifest_does_not_know_is_not_reported(
    proof: ProofOfPlay, link_state: PlaybackState, tmp_path: Path
) -> None:
    item = uuid4()
    write_manifest(tmp_path, uuid4(), uuid4())
    link_state.started = (item, T0)
    assert await proof.current_item(playing(item)) is None


async def test_the_last_playback_error_comes_from_item_error(
    proof: ProofOfPlay, clock: Any, run_dir: Path
) -> None:
    link = RendererLink(run_dir / "agent.sock", clock)
    proof = ProofOfPlay(proof._db, clock, Path("/nonexistent"), link.state)
    assert proof.last_error_block() is None
    item = uuid4()
    link._item_error(ItemError(item_id=item, checksum=CHECKSUM, code="decode_failed", detail=None))
    assert proof.last_error_block() == {
        "code": "decode_failed",
        "at": "2026-11-20T10:00:00Z",
        "itemId": str(item),
    }
    clock.t += 60
    link._item_error(ItemError(item_id=item, checksum=CHECKSUM, code="suspect_file", detail="x"))
    block = proof.last_error_block()
    assert block is not None and block["code"] == "suspect_file"
    assert block["at"] == "2026-11-20T10:01:00Z"


# The link: persist, then ack


class Renderer:
    """The renderer's end of agent.sock: sends lines and collects what the agent answers."""

    def __init__(self) -> None:
        self.acks: list[Ack] = []
        self._writer: asyncio.StreamWriter | None = None
        self._task: asyncio.Task[None] | None = None

    async def connect(self, socket: Path) -> None:
        reader, self._writer = await asyncio.open_unix_connection(socket)
        self._task = asyncio.create_task(self._read(reader))

    async def close(self) -> None:
        assert self._writer and self._task
        self._writer.close()
        await asyncio.gather(self._task, return_exceptions=True)

    def send(self, *messages: Any) -> None:
        assert self._writer
        self._writer.write(b"".join(encode(m) for m in messages))

    def acked(self) -> list[UUID]:
        return [i for ack in self.acks for i in ack.event_ids]

    async def _read(self, reader: asyncio.StreamReader) -> None:
        lines = LineSplitter()
        while data := await reader.read(65536):
            for line in lines.feed(data):
                message = decode_agent_message(line)
                if isinstance(message, Ack):
                    self.acks.append(message)


async def test_the_link_acks_events_only_once_they_are_persisted(
    proof: ProofOfPlay, run_dir: Path
) -> None:
    link = RendererLink(run_dir / "agent.sock")
    await link.start()
    renderer = Renderer()
    try:
        await renderer.connect(run_dir / "agent.sock")
        events = [ended(i) for i in range(3)]
        renderer.send(*events)  # no database yet
        await asyncio.sleep(0.05)
        assert renderer.acks == [] and proof.buffered() == 0

        link.playback = proof
        renderer.send(*events, events[0])  # sent again, one of them twice
        await _until(lambda: renderer.acked())
        assert renderer.acked() == [e.id for e in events] + [events[0].id]
        assert proof.buffered() == 3
    finally:
        await renderer.close()
        await link.close()


async def test_the_link_does_not_ack_what_could_not_be_persisted(
    proof: ProofOfPlay, run_dir: Path, db: Database
) -> None:
    link = RendererLink(run_dir / "agent.sock")
    link.playback = proof
    await link.start()
    renderer = Renderer()
    try:
        await renderer.connect(run_dir / "agent.sock")
        db.close()  # the database is gone (shutdown)
        renderer.send(ended(0))
        await asyncio.sleep(0.1)
        assert renderer.acks == []
    finally:
        await renderer.close()
        await link.close()


async def test_a_backlog_is_acked_in_batches_of_at_most_1000(
    proof: ProofOfPlay, run_dir: Path
) -> None:
    link = RendererLink(run_dir / "agent.sock")
    link.playback = proof
    sent: list[Any] = []
    link._send = sent.append  # type: ignore[method-assign]
    await link._ack([ended(i) for i in range(2500)])
    assert [len(ack.event_ids) for ack in sent] == [1000, 1000, 500]
    assert proof.buffered() == 2500


async def test_started_and_item_error_are_kept_without_a_session_database(
    run_dir: Path,
) -> None:
    """The link outlives sessions: what the renderer said while there was no database (or between
    two sessions) is still there for the next check-in."""
    link = RendererLink(run_dir / "agent.sock")
    await link.start()
    renderer = Renderer()
    try:
        await renderer.connect(run_dir / "agent.sock")
        item = uuid4()
        renderer.send(
            started(item, T0),
            ItemError(item_id=item, checksum=CHECKSUM, code="open_failed", detail=None),
        )
        await _until(lambda: link.state.error)
        assert link.state.started == (item, T0)
        assert link.state.error is not None and link.state.error.code == "open_failed"
    finally:
        await renderer.close()
        await link.close()


async def test_a_failing_dropped_count_reports_the_last_known_value(
    tmp_path: Path, clock: Any, server: Any, proof: ProofOfPlay, monkeypatch: pytest.MonkeyPatch
) -> None:
    from signora_agent.checkin import CheckIn

    link = RendererLink(tmp_path / "agent.sock", clock)
    check_in = CheckIn(
        None,  # type: ignore[arg-type]
        None,  # type: ignore[arg-type]
        clock,
        link,
        tmp_path,
        ServerState(tmp_path / "c.json"),
        player_version="1.0.0",
        playback=proof,
    )
    await proof.store([ended(0)])
    assert (await check_in._payload(False))["health"]["droppedPlaybackEvents"] == 0

    def broken() -> int:
        raise sqlite3.OperationalError("database is locked")

    monkeypatch.setattr(proof, "dropped", broken)
    assert (await check_in._payload(False))["health"]["droppedPlaybackEvents"] == 0  # not a crash


async def test_events_are_stored_while_the_agent_boots_offline(
    tmp_path: Path, clock: Any, run_dir: Path
) -> None:
    """A device that has a key but cannot reach the server (an offline boot) already has its
    database, so what the renderer reports is stored and acked, not held for weeks."""
    from signora_agent.config import Settings
    from signora_agent.identity import load_or_create
    from signora_agent.main import Agent

    data_dir = tmp_path / "data"
    load_or_create(data_dir / "identity")  # paired earlier: the key exists

    def down(request: httpx.Request) -> httpx.Response:
        raise httpx.ConnectError("no network")

    api = DeviceApi(
        "https://device.example.com", "Signora-Player/1.0.0 (test)", httpx.MockTransport(down)
    )
    link = RendererLink(run_dir / "agent.sock", clock)
    await link.start()
    agent = asyncio.create_task(
        Agent(
            Settings("https://device.example.com", "app.example.com"),
            data_dir,
            api,
            link,
            clock,
            player_version="1.0.0",
        ).run()
    )
    renderer = Renderer()
    try:
        await _until(lambda: link.playback is not None)
        await renderer.connect(run_dir / "agent.sock")
        event = ended()
        renderer.send(event)
        await _until(lambda: renderer.acked())
        assert renderer.acked() == [event.id]
        assert link.playback is not None and link.playback.buffered() == 1
    finally:
        agent.cancel()
        await asyncio.gather(agent, return_exceptions=True)
        await renderer.close()
        await link.close()
        await api.aclose()
    assert link.playback is None
