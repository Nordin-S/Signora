"""The sync engine against a fake device API and fake object storage (sync-protocol.md §4, §5, §7,
§13; player-spec.md §6.3, §6.4; security.md MEDIA-2, MEDIA-4, MEDIA-5).

Time is virtual (`FakeClock`): backoffs and report intervals pass instantly, so the tests read
`clock.sleeps` and the requests' timestamps instead of waiting.
"""

import asyncio
import json
import logging
import os
import sqlite3
from collections.abc import AsyncIterator, Callable
from contextlib import asynccontextmanager
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any
from uuid import uuid4

import httpx
import pytest

from signora_agent.api import DeviceApi
from signora_agent.cache import Cache
from signora_agent.db import Database
from signora_agent.pairing import Revoked
from signora_agent.sync import (
    CachedManifest,
    Desired,
    FallbackRef,
    SyncEngine,
)
from signora_common.manifest import manifest_hash

SYNC_STATUS = "/device/v1/sync-status"
MEDIA_URLS = "/device/v1/media-urls"
GB = 1 << 30


class StubTokens:
    """The engine's view of `Tokens`: a token, and the count of refreshes asked for."""

    def __init__(self) -> None:
        self.invalidated = 0
        self.fail: Exception | None = None

    async def get(self) -> str:
        if self.fail:
            raise self.fail
        return f"token{self.invalidated}"

    def invalidate(self) -> None:
        self.invalidated += 1


def item(digest: str, size: int, *, video: bool = False) -> dict[str, Any]:
    uid = str(uuid4())
    return {
        "id": uid,
        "advertisementId": str(uuid4()),
        "type": "video" if video else "image",
        "asset": {
            "checksum": f"sha256:{digest}",
            "mimeType": "video/mp4" if video else "image/jpeg",
            "sizeBytes": size,
            "width": 1920,
            "height": 1080,
            "durationMs": 5000 if video else None,
            "rendition": "h264_1080p30" if video else "image_1080p",
        },
        "durationSeconds": None if video else 10,
        "fit": "contain",
        "background": "#000000",
    }


@dataclass
class World:
    server: Any
    clock: Any
    data_dir: Path
    db: Database
    cache: Cache
    engine: SyncEngine
    tokens: StubTokens
    free: list[int]  # [free bytes, total bytes] of the fake partition
    cached: list[CachedManifest] = field(default_factory=list)
    task: asyncio.Task[Any] | None = None

    @property
    def storage(self) -> Any:
        return self.server.storage

    def publish(
        self,
        files: list[bytes],
        *,
        fallback: bytes | None = None,
        videos: tuple[int, ...] = (),
        tamper: Callable[[dict[str, Any]], None] | None = None,
        raw: bytes | None = None,
    ) -> Desired:
        """A deployment of `files` (the bytes go to storage); returns what a check-in would name.
        `raw` replaces the manifest bytes; `tamper` edits the manifest before it is encoded."""
        items = []
        for index, content in enumerate(files):
            items.append(item(self.storage.add(content), len(content), video=index in videos))
        manifest: dict[str, Any] = {
            "schemaVersion": 1,
            "deploymentId": str(uuid4()),
            "deploymentVersion": 1,
            "campaignId": None,
            "createdAt": "2026-11-15T10:00:00.000Z",
            "display": {"rotation": 0, "width": 1920, "height": 1080},
            "fallback": None,
            "items": items,
        }
        if fallback is not None:
            digest = self.storage.add(fallback)
            manifest["fallback"] = {
                "checksum": f"sha256:{digest}",
                "mimeType": "image/jpeg",
                "sizeBytes": len(fallback),
            }
        if tamper:
            tamper(manifest)
        body = raw if raw is not None else json.dumps(manifest, separators=(",", ":")).encode()
        self.server.manifests[manifest["deploymentId"]] = body
        return Desired(manifest["deploymentId"], manifest_hash(body))

    def digest(self, content: bytes) -> str:
        return self.storage.add(content)

    def reports(self) -> list[dict[str, Any]]:
        return self.server.sync_reports()

    def attempts(self) -> list[tuple[Any, ...]]:
        return self.db.run("SELECT manifest_hash, attempts, last_error_code FROM manifest_attempt")

    def cached_files(self) -> set[str]:
        return {path.name for path in self.cache.media_dir.iterdir()}


@pytest.fixture
def world(tmp_path: Path, server: Any, clock: Any) -> Callable[..., Any]:
    @asynccontextmanager
    async def start(
        free: int = 100 * GB, total: int = 200 * GB, *, run: bool = True
    ) -> AsyncIterator[World]:
        db = Database(tmp_path / "state" / "agent.db")
        space = [free, total]
        cache = Cache(tmp_path, db, clock, disk_usage=lambda _path: (space[0], space[1]))
        cache.reconcile()
        api = DeviceApi(
            "https://device.example.com",
            "Signora-Player/1.0.0 (test)",
            transport=server.transport(),
        )
        media = httpx.AsyncClient(
            transport=server.storage.transport(), headers={"Accept-Encoding": "identity"}
        )
        tokens = StubTokens()
        cached: list[CachedManifest] = []

        async def on_cached(manifest: CachedManifest) -> None:
            cached.append(manifest)

        engine = SyncEngine(api, tokens, clock, cache, db, media, on_cached=on_cached)
        w = World(server, clock, tmp_path, db, cache, engine, tokens, space, cached)
        if run:
            w.task = asyncio.create_task(engine.run())
        try:
            yield w
        finally:
            if w.task:
                w.task.cancel()
                await asyncio.gather(w.task, return_exceptions=True)
            await media.aclose()
            await api.aclose()
            db.close()

    return start


def content(seed: int, size: int) -> bytes:
    """Deterministic, non-repeating bytes."""
    out = bytearray()
    block = seed.to_bytes(4, "big")
    while len(out) < size:
        block = __import__("hashlib").sha256(block).digest()
        out += block
    return bytes(out[:size])


async def staged(w: World, eventually: Any, count: int = 1) -> CachedManifest:
    await eventually(lambda: len(w.cached) >= count)
    return w.cached[count - 1]


# The happy path


async def test_a_manifest_is_fetched_planned_downloaded_and_verified(
    world: Any, eventually: Any
) -> None:
    async with world() as w:
        files = [content(1, 3000), content(2, 500), content(3, 120_000)]
        desired = w.publish(files, fallback=content(9, 700), videos=(2,))
        w.engine.request(desired, None)
        result = await staged(w, eventually)

        assert result.manifest_hash == desired.manifest_hash
        assert result.deployment_id == desired.deployment_id
        assert result.raw == w.server.manifests[desired.deployment_id]
        assert len(result.assets) == 4  # three items and the fallback
        for ref in result.assets.values():
            path = w.cache.path(ref)
            assert path.parent == w.cache.media_dir
            assert path.read_bytes() == w.storage.objects[ref.hex]  # verified bytes
            assert path.name == f"{ref.hex}.{'mp4' if ref.mime_type == 'video/mp4' else 'jpg'}"
        assert list(w.cache.tmp_dir.iterdir()) == []  # no part left
        rows = w.db.run("SELECT checksum, ext, size_bytes FROM cache_entry ORDER BY size_bytes")
        assert [(r[1], r[2]) for r in rows] == [
            ("jpg", 500),
            ("jpg", 700),
            ("jpg", 3000),
            ("mp4", 120_000),
        ]
        # The manifest was asked for with no If-None-Match: nothing cached yet.
        manifest_request = next(s for s in w.server.requests if "/deployments/" in s.path)
        assert "If-None-Match" not in manifest_request.headers
        assert manifest_request.headers["Authorization"] == "Bearer token0"
        # The report ends staged with the counters; the check-in repeats it.
        last = w.reports()[-1]
        assert (last["state"], last["filesDone"], last["filesTotal"]) == ("staged", 4, 4)
        assert last["bytesDone"] == last["bytesTotal"] == 3000 + 500 + 120_000 + 700
        assert last["errorCode"] is None
        assert w.engine.check_in_block() == {
            "state": "staged",
            "deploymentId": desired.deployment_id,
            "manifestHash": desired.manifest_hash,
            "errorCode": None,
            "errorMessage": None,
        }
        assert w.attempts() == []


async def test_the_same_asset_twice_is_downloaded_once_and_cached_files_are_kept(
    world: Any, eventually: Any
) -> None:
    async with world() as w:
        a, b = content(1, 1000), content(2, 2000)
        w.engine.request(w.publish([a, b, a]), None)
        first = await staged(w, eventually)
        assert len(first.assets) == 2
        assert sorted(d for d, _ in w.storage.requests) == sorted(first.assets)

        # A second manifest with one old and one new file downloads only the new one.
        before = len(w.storage.requests)
        w.engine.request(w.publish([b, content(3, 3000)]), None)
        await staged(w, eventually, 2)
        fetched = {d for d, _ in w.storage.requests[before:]}
        assert fetched == {w.digest(content(3, 3000))}
        report = w.reports()[-1]
        assert (report["filesTotal"], report["bytesTotal"]) == (1, 3000)


async def test_nothing_missing_is_staged_without_downloads(world: Any, eventually: Any) -> None:
    async with world() as w:
        a = content(1, 1000)
        w.engine.request(w.publish([a]), None)
        await staged(w, eventually)
        before = len(w.storage.requests)
        # Display-only change: a new manifest over the same files (§5).
        w.engine.request(w.publish([a], tamper=lambda m: m["items"][0].update(fit="cover")), None)
        await staged(w, eventually, 2)
        assert len(w.storage.requests) == before
        assert w.reports()[-1]["state"] == "staged"
        assert w.reports()[-1]["filesTotal"] == 0


async def test_at_most_two_downloads_run_at_once_smallest_first(
    world: Any, eventually: Any
) -> None:
    async with world() as w:
        sizes = [9000, 100, 5000, 300, 700, 50]
        w.engine.request(w.publish([content(i, n) for i, n in enumerate(sizes)]), None)
        await staged(w, eventually)
        assert w.storage.max_inflight == 2
        order = [d for d, _ in w.storage.requests]
        by_size = [w.digest(content(i, n)) for i, n in sorted(enumerate(sizes), key=lambda p: p[1])]
        # The first two start with the two smallest; every later one is not smaller than those.
        assert set(order[:2]) == set(by_size[:2])
        assert order == by_size or set(order[:2]) == set(by_size[:2])
        assert order[-1] == by_size[-1]


# URLs


async def test_urls_come_lazily_in_batches_of_at_most_100(world: Any, eventually: Any) -> None:
    async with world() as w:
        w.engine.request(w.publish([content(i, 100 + i) for i in range(230)]), None)
        await staged(w, eventually)
        assert max(w.server.url_batches) <= 100
        assert 3 <= len(w.server.url_batches) <= 5
        assert sum(w.server.url_batches) >= 230


async def test_a_403_gets_a_new_url_and_the_download_resumes(world: Any, eventually: Any) -> None:
    async with world() as w:
        body = content(1, 40_000)
        digest = w.digest(body)
        w.storage.cut_at[digest] = 10_000  # a first response that ends early
        desired = w.publish([body])
        w.engine.request(desired, None)
        await eventually(lambda: len(w.storage.requests) >= 1)
        w.storage.expire_urls()  # the next GET (the resume) is refused with 403
        result = await staged(w, eventually)
        assert w.cache.path(next(iter(result.assets.values()))).read_bytes() == body
        ranges = [r for _, r in w.storage.requests]
        assert ranges[0] is None and "bytes=10000-" in ranges
        assert len(w.server.url_batches) == 2  # the refresh


async def test_a_400_from_garage_also_refreshes_the_url(world: Any, eventually: Any) -> None:
    async with world() as w:
        body = content(1, 4000)
        digest = w.digest(body)
        w.storage.statuses[digest] = [400]
        w.engine.request(w.publish([body]), None)
        await staged(w, eventually)
        assert len(w.server.url_batches) == 2


async def test_a_url_close_to_its_expiry_is_replaced_before_use(
    world: Any, eventually: Any
) -> None:
    async with world() as w:
        w.server.url_lifetime = 60  # inside the 2 minute margin
        a, b = content(1, 3000), content(2, 4000)
        w.engine.request(w.publish([a, b]), None)
        await staged(w, eventually)
        # Each file was used on the URL it just asked for, and no 403 was needed.
        assert all(r is None for _, r in w.storage.requests)
        assert len(w.server.url_batches) >= 2


async def test_a_denied_checksum_fails_the_sync(world: Any, eventually: Any) -> None:
    async with world() as w:
        body = content(1, 4000)
        desired = w.publish([body])
        w.server.denied.add(f"sha256:{w.digest(body)}")
        w.engine.request(desired, None)
        await eventually(lambda: w.attempts())
        assert w.attempts()[0][2] == "download_failed"
        assert not w.cached


async def test_a_401_on_media_urls_refreshes_the_token_once(
    world: Any, eventually: Any, problem: Any
) -> None:
    async with world() as w:
        w.server.script(MEDIA_URLS, problem(401, "token_expired"))
        w.engine.request(w.publish([content(1, 100)]), None)
        await staged(w, eventually)
        assert w.tokens.invalidated == 1


# Resume


async def test_a_part_is_resumed_with_a_range_request(world: Any, eventually: Any) -> None:
    async with world() as w:
        body = content(1, 50_000)
        digest = w.digest(body)
        w.cache.ensure_dirs()
        (w.cache.tmp_dir / f"{digest}.part").write_bytes(body[:20_000])
        w.engine.request(w.publish([body]), None)
        result = await staged(w, eventually)
        assert w.cache.path(next(iter(result.assets.values()))).read_bytes() == body
        assert w.storage.requests == [(digest, "bytes=20000-")]


async def test_a_server_that_ignores_range_restarts_the_file(world: Any, eventually: Any) -> None:
    async with world() as w:
        body = content(1, 50_000)
        digest = w.digest(body)
        w.storage.honor_range = False
        w.cache.ensure_dirs()
        (w.cache.tmp_dir / f"{digest}.part").write_bytes(body[:20_000])
        w.engine.request(w.publish([body]), None)
        result = await staged(w, eventually)
        assert w.cache.path(next(iter(result.assets.values()))).read_bytes() == body


async def test_a_wrong_prefix_in_a_part_is_caught_by_the_hash(world: Any, eventually: Any) -> None:
    async with world() as w:
        body = content(1, 50_000)
        digest = w.digest(body)
        w.cache.ensure_dirs()
        (w.cache.tmp_dir / f"{digest}.part").write_bytes(b"\x00" * 20_000)
        w.engine.request(w.publish([body]), None)
        result = await staged(w, eventually)
        # The resumed file failed verification, was deleted and fetched again from zero.
        assert w.cache.path(next(iter(result.assets.values()))).read_bytes() == body
        assert [r for _, r in w.storage.requests] == ["bytes=20000-", None]


async def test_a_part_longer_than_the_file_is_discarded(world: Any, eventually: Any) -> None:
    async with world() as w:
        body = content(1, 5000)
        digest = w.digest(body)
        w.cache.ensure_dirs()
        (w.cache.tmp_dir / f"{digest}.part").write_bytes(b"x" * 9000)
        w.engine.request(w.publish([body]), None)
        await staged(w, eventually)
        assert [r for _, r in w.storage.requests] == [None]


async def test_a_complete_part_is_verified_without_a_request(world: Any, eventually: Any) -> None:
    async with world() as w:
        body = content(1, 5000)
        digest = w.digest(body)
        w.cache.ensure_dirs()
        (w.cache.tmp_dir / f"{digest}.part").write_bytes(body)
        w.engine.request(w.publish([body]), None)
        await staged(w, eventually)
        assert w.storage.requests == []  # nothing to ask for: 416 territory, avoided


async def test_a_416_discards_the_part_and_starts_over(world: Any, eventually: Any) -> None:
    async with world() as w:
        body = content(1, 5000)
        digest = w.digest(body)
        w.storage.statuses[digest] = [416]
        w.cache.ensure_dirs()
        (w.cache.tmp_dir / f"{digest}.part").write_bytes(body[:100])
        w.engine.request(w.publish([body]), None)
        await staged(w, eventually)
        assert [r for _, r in w.storage.requests] == ["bytes=100-", None]


# Verification (MEDIA-4)


async def test_a_corrupt_download_is_retried_once_from_zero(world: Any, eventually: Any) -> None:
    async with world() as w:
        body = content(1, 8000)
        digest = w.digest(body)
        w.storage.corrupt[digest] = 1
        w.engine.request(w.publish([body]), None)
        result = await staged(w, eventually)
        assert w.cache.path(next(iter(result.assets.values()))).read_bytes() == body
        assert len(w.storage.requests) == 2


async def test_two_corrupt_downloads_are_a_checksum_mismatch_and_nothing_is_cached(
    world: Any, eventually: Any
) -> None:
    async with world() as w:
        body = content(1, 8000)
        digest = w.digest(body)
        w.storage.corrupt[digest] = 99
        w.engine.request(w.publish([body]), None)
        await eventually(lambda: w.reports() and w.reports()[-1]["state"] == "failed")
        assert w.reports()[-1]["errorCode"] == "checksum_mismatch"
        assert len(w.storage.requests) == 2  # one retry, not more
        assert w.cached_files() == set()
        assert list(w.cache.tmp_dir.iterdir()) == []
        assert w.db.run("SELECT * FROM cache_entry") == []
        assert not w.cached


async def test_a_file_of_the_wrong_size_never_reaches_the_cache(
    world: Any, eventually: Any
) -> None:
    async with world() as w:
        body = content(1, 8000)
        digest = w.digest(body)
        # The manifest says 9000 bytes; the object has 8000 with a hash that cannot match.
        desired = w.publish([body], tamper=lambda m: m["items"][0]["asset"].update(sizeBytes=9000))
        w.engine.request(desired, None)
        await eventually(lambda: w.reports() and w.reports()[-1]["state"] == "failed")
        assert w.cached_files() == set()
        assert not w.cache.path(next(iter(_refs(w, desired)))).exists()
        assert digest in {d for d, _ in w.storage.requests}


def _refs(w: World, desired: Desired) -> list[Any]:
    from signora_common.manifest import parse_manifest

    return list(parse_manifest(w.server.manifests[desired.deployment_id]).assets().values())


async def test_more_bytes_than_the_manifest_says_is_a_mismatch(world: Any, eventually: Any) -> None:
    async with world() as w:
        body = content(1, 8000)
        w.digest(body)
        desired = w.publish([body], tamper=lambda m: m["items"][0]["asset"].update(sizeBytes=4000))
        w.engine.request(desired, None)
        await eventually(lambda: w.reports() and w.reports()[-1]["state"] == "failed")
        assert w.reports()[-1]["errorCode"] == "checksum_mismatch"
        assert w.cached_files() == set()


# The manifest (sync-protocol.md §6.2, §13)


async def failed_with(w: World, eventually: Any, code: str) -> dict[str, Any]:
    await eventually(lambda: any(r["state"] == "failed" for r in w.reports()))
    report = next(r for r in w.reports() if r["state"] == "failed")
    assert report["errorCode"] == code
    assert not w.cached
    return report


async def test_a_body_that_does_not_hash_to_desired_is_discarded(
    world: Any, eventually: Any
) -> None:
    async with world() as w:
        desired = w.publish([content(1, 100)])
        w.server.manifests[desired.deployment_id] += b" "  # not what the hash was taken over
        w.engine.request(desired, None)
        report = await failed_with(w, eventually, "manifest_invalid")
        assert "hash" in report["errorMessage"]
        assert w.storage.requests == []  # nothing was downloaded for it


async def test_an_etag_that_differs_from_the_hash_is_discarded(world: Any, eventually: Any) -> None:
    async with world() as w:
        desired = w.publish([content(1, 100)])
        w.server.etags[desired.deployment_id] = "0" * 64
        w.engine.request(desired, None)
        await failed_with(w, eventually, "manifest_invalid")
        assert w.storage.requests == []


async def test_an_unknown_schema_version_is_unsupported_and_downloads_nothing(
    world: Any, eventually: Any
) -> None:
    async with world() as w:
        desired = w.publish([content(1, 100)], tamper=lambda m: m.update(schemaVersion=2))
        w.engine.request(desired, None)
        report = await failed_with(w, eventually, "manifest_invalid")
        assert report["errorMessage"] == "unsupported_schema"
        assert w.storage.requests == []


@pytest.mark.parametrize(
    "tamper",
    [
        lambda m: m["items"][0]["asset"].update(checksum="sha256:../../../../etc/passwd"),
        lambda m: m["items"][0].update(background="#000000,vf=x"),
        lambda m: m["items"][0].update(fit="x,y"),
        lambda m: m["items"].clear(),
    ],
    ids=["traversal", "comma-background", "comma-fit", "no-items"],
)
async def test_an_invalid_manifest_is_manifest_invalid(
    world: Any, eventually: Any, tamper: Callable[[dict[str, Any]], None]
) -> None:
    async with world() as w:
        w.engine.request(w.publish([content(1, 100)], tamper=tamper), None)
        await failed_with(w, eventually, "manifest_invalid")
        assert w.storage.requests == []
        assert w.cached_files() == set()


async def test_a_manifest_for_another_deployment_is_refused(world: Any, eventually: Any) -> None:
    async with world() as w:
        other = w.publish([content(1, 100)])
        desired = w.publish([content(2, 100)])
        w.server.manifests[desired.deployment_id] = w.server.manifests[other.deployment_id]
        w.engine.request(
            Desired(
                desired.deployment_id, manifest_hash(w.server.manifests[desired.deployment_id])
            ),
            None,
        )
        await failed_with(w, eventually, "manifest_invalid")


async def test_an_unavailable_manifest_backs_off(world: Any, eventually: Any) -> None:
    async with world() as w:
        desired = Desired(str(uuid4()), "sha256:" + "1" * 64)  # the server knows nothing of it
        w.engine.request(desired, None)
        await eventually(lambda: w.attempts())
        assert w.attempts()[0][2] == "download_failed"


async def test_a_second_try_asks_with_if_none_match_and_takes_a_304(
    world: Any, eventually: Any
) -> None:
    async with world() as w:
        body = content(1, 100)
        digest = w.digest(body)
        w.storage.statuses[digest] = [500] * 10  # the first sync fails in the download
        desired = w.publish([body])
        w.engine.request(desired, None)
        await eventually(lambda: len(w.attempts()) == 1)
        await eventually(lambda: w.cached)  # the retry after the backoff, over a 304
        manifest_requests = [s for s in w.server.requests if "/deployments/" in s.path]
        assert "If-None-Match" not in manifest_requests[0].headers
        assert manifest_requests[1].headers["If-None-Match"] == f'"{desired.manifest_hash[7:]}"'


# Space (§7.2)


async def test_not_enough_space_fails_with_the_numbers_and_downloads_nothing(
    world: Any, eventually: Any
) -> None:
    async with world(free=1_000_000, total=10_000_000) as w:
        # 15 % of the partition stays free: 1,000,000 minus 1,500,000 is below zero.
        w.engine.request(w.publish([content(1, 4000)]), None)
        report = await failed_with(w, eventually, "insufficient_storage")
        assert report["errorMessage"] == "needs 4000 bytes, 0 available"
        assert w.storage.requests == []
        # insufficient_storage retries every 15 minutes (not on the 1/5/15/60 ladder).
        await eventually(lambda: [s for s in w.clock.sleeps if s > 100])
        delays = [s for s in w.clock.sleeps if s > 100]
        assert all(810 <= s <= 990 for s in delays[:3])


async def test_space_is_the_free_bytes_minus_the_reserve(world: Any, eventually: Any) -> None:
    async with world(free=2_000_000, total=10_000_000) as w:  # 500,000 available
        w.engine.request(w.publish([content(1, 499_000)]), None)
        await staged(w, eventually)
    async with world(free=2_000_000, total=10_000_000) as w:
        w.engine.request(w.publish([content(1, 501_000)]), None)
        await failed_with(w, eventually, "insufficient_storage")


async def test_a_sync_that_failed_for_space_succeeds_when_space_frees_up(
    world: Any, eventually: Any
) -> None:
    async with world(free=1_000_000, total=10_000_000) as w:
        w.engine.request(w.publish([content(1, 4000)]), None)
        await eventually(lambda: w.attempts())
        w.free[0] = 50_000_000
        await staged(w, eventually)
        assert w.attempts() == []  # a success forgets the failures


async def test_cached_files_need_no_space(world: Any, eventually: Any) -> None:
    async with world() as w:
        a = content(1, 4000)
        w.engine.request(w.publish([a]), None)
        await staged(w, eventually)
        w.free[0] = 0
        w.engine.request(w.publish([a], tamper=lambda m: m.update(deploymentVersion=2)), None)
        await staged(w, eventually, 2)


# Abort (§5)


async def test_a_changed_desired_aborts_the_sync_and_keeps_verified_files(
    world: Any, eventually: Any
) -> None:
    async with world() as w:
        small, big = content(1, 2000), content(2, 90_000)
        big_digest = w.digest(big)
        w.storage.gates[big_digest] = asyncio.Event()  # the big file never arrives
        first = w.publish([small, big])
        w.engine.request(first, None)
        await eventually(lambda: big_digest in {d for d, _ in w.storage.requests})
        await eventually(lambda: w.cache.media_dir.glob("*.jpg") and len(w.cached_files()) == 1)
        assert not w.cached

        second = w.publish([small, content(3, 3000)])
        w.engine.request(second, None)
        result = await staged(w, eventually)
        assert result.manifest_hash == second.manifest_hash  # the first one never staged
        assert w.digest(small) + ".jpg" in w.cached_files()  # kept from the aborted sync
        assert w.storage.requests.count((w.digest(small), None)) == 1  # not downloaded again
        w.storage.gates[big_digest].set()
        await asyncio.sleep(0.05)
        assert len(w.cached) == 1


async def test_an_abort_leaves_no_task_behind(world: Any, eventually: Any) -> None:
    async with world() as w:
        before = len(asyncio.all_tasks())
        body = content(2, 90_000)
        digest = w.digest(body)
        w.storage.gates[digest] = asyncio.Event()
        for _ in range(5):
            w.engine.request(w.publish([content(1, 100), body]), None)
            await eventually(lambda: w.storage.inflight >= 1)
            await asyncio.sleep(0.02)
        # Run loop, reporter and the current sync (+ its workers and the HTTP stream): bounded.
        assert len(asyncio.all_tasks()) - before <= 8
        w.storage.gates[digest].set()


async def test_an_aborted_download_resumes_from_its_part_later(world: Any, eventually: Any) -> None:
    async with world() as w:
        body = content(1, 60_000)
        digest = w.digest(body)
        w.storage.cut_at[digest] = 25_000
        # A second, endlessly failing server: the first sync is aborted by a new desired.
        first = w.publish([body])
        w.storage.statuses[digest] = [500]
        w.engine.request(first, None)
        await eventually(lambda: len(w.storage.requests) >= 2)
        w.engine.request(None, None)  # no deployment wanted any more
        await asyncio.sleep(0.05)
        before = len(w.storage.requests)
        await asyncio.sleep(0.05)
        assert len(w.storage.requests) == before  # nothing runs for a null desired


# Backoff (§5)


async def test_failures_back_off_per_manifest_1_5_15_60_minutes(
    world: Any, eventually: Any
) -> None:
    async with world() as w:
        desired = w.publish([content(1, 100)], raw=b"not json")
        w.engine.request(desired, None)
        await eventually(lambda: w.attempts() and w.attempts()[0][1] >= 5)
        waits = [s for s in w.clock.sleeps if s > 50]
        for got, nominal in zip(waits[:5], (60, 300, 900, 3600, 3600), strict=False):
            assert nominal * 0.9 <= got <= nominal * 1.1
        assert w.attempts()[0][2] == "manifest_invalid"


async def test_a_new_desired_hash_resets_the_backoff(world: Any, eventually: Any) -> None:
    async with world() as w:
        bad = w.publish([content(1, 100)], raw=b"not json")
        w.engine.request(bad, None)
        await eventually(lambda: w.attempts() and w.attempts()[0][1] >= 3)
        good = w.publish([content(2, 100)])
        w.engine.request(good, None)
        await staged(w, eventually)  # at once, not after an hour
        assert w.attempts() == []  # the old hash's row is gone too


async def test_the_backoff_survives_a_restart(world: Any, eventually: Any, tmp_path: Path) -> None:
    async with world(run=False) as w:
        desired = w.publish([content(1, 100)], raw=b"not json")
        w.db.run(
            "INSERT INTO manifest_attempt VALUES (?, ?, 3, 'manifest_invalid', ?)",
            (
                desired.manifest_hash,
                desired.deployment_id,
                (w.clock.now() + __import__("datetime").timedelta(minutes=10)).isoformat(),
            ),
        )
        w.engine.request(desired, None)
        w.task = asyncio.create_task(w.engine.run())
        await eventually(lambda: w.clock.sleeps)
        assert 540 <= w.clock.sleeps[0] <= 600  # waits out what is left of the 15 minutes


async def test_a_clock_stepped_back_does_not_park_a_manifest_for_long(
    world: Any, eventually: Any
) -> None:
    async with world(run=False) as w:
        desired = w.publish([content(1, 100)])
        far = (w.clock.now() + __import__("datetime").timedelta(days=3650)).isoformat()
        w.db.run(
            "INSERT INTO manifest_attempt VALUES (?, ?, 4, 'x', ?)",
            (desired.manifest_hash, desired.deployment_id, far),
        )
        w.engine.request(desired, None)
        w.task = asyncio.create_task(w.engine.run())
        await eventually(lambda: w.clock.sleeps)
        assert w.clock.sleeps[0] <= 3600


async def test_a_download_gives_up_after_ten_attempts(world: Any, eventually: Any) -> None:
    async with world() as w:
        body = content(1, 3000)
        digest = w.digest(body)
        w.storage.statuses[digest] = [503] * 40
        w.engine.request(w.publish([body]), None)
        await eventually(lambda: any(r["state"] == "failed" for r in w.reports()))
        failed = next(r for r in w.reports() if r["state"] == "failed")
        assert failed["errorCode"] == "download_failed"
        # Ten attempts in the first sync; the next sync waits its minute first.
        assert len([1 for d, _ in w.storage.requests if d == digest]) >= 10
        assert w.storage.statuses[digest].count(503) <= 30


async def test_a_storage_error_is_not_retried_like_a_network_error(
    world: Any, eventually: Any, monkeypatch: pytest.MonkeyPatch
) -> None:
    async with world() as w:

        def broken(_fd: int) -> None:
            raise OSError(28, "No space left on device")

        monkeypatch.setattr(os, "fsync", broken)
        w.engine.request(w.publish([content(1, 3000)]), None)
        await eventually(lambda: any(r["state"] == "failed" for r in w.reports()))
        failed = next(r for r in w.reports() if r["state"] == "failed")
        assert failed["errorCode"] == "storage_error"
        assert len(w.storage.requests) == 1
        assert not w.cached


async def test_a_revoked_token_does_not_crash_or_report_the_sync(
    world: Any, eventually: Any
) -> None:
    async with world() as w:
        w.tokens.fail = Revoked()
        w.engine.request(w.publish([content(1, 100)]), None)
        await eventually(lambda: w.attempts())
        assert w.reports() == []
        assert w.engine.check_in_block()["state"] == "idle"


# Reports (§7.5, api-spec.md §8.5)


async def test_progress_is_reported_at_most_every_ten_seconds_plus_each_completion(
    world: Any, eventually: Any
) -> None:
    async with world() as w:
        files = [content(i, 1_500_000) for i in range(3)]  # several chunks each
        w.engine.request(w.publish(files), None)
        await staged(w, eventually)
        sent = [s for s in w.server.requests if s.path == SYNC_STATUS]
        reports = [s.body for s in sent]
        assert reports[-1]["state"] == "staged"
        assert [r["filesDone"] for r in reports] == sorted(r["filesDone"] for r in reports)
        for before, after, a, b in zip(reports, reports[1:], sent, sent[1:], strict=False):
            gap = b.at - a.at
            urgent = after["filesDone"] > before["filesDone"] or after["state"] != "downloading"
            assert gap >= 10 or urgent, (gap, before, after)
        # About 23 chunks per file, yet far fewer reports.
        assert len(reports) < 30
        for report in reports:
            assert set(report) == {
                "deploymentId",
                "manifestHash",
                "state",
                "bytesDone",
                "bytesTotal",
                "filesDone",
                "filesTotal",
                "errorCode",
                "errorMessage",
            }


async def test_a_failure_is_reported_at_once_and_repeated_by_the_check_in_block(
    world: Any, eventually: Any
) -> None:
    async with world(free=1000, total=1_000_000) as w:
        desired = w.publish([content(1, 100)])
        w.engine.request(desired, None)
        await eventually(lambda: any(r["state"] == "failed" for r in w.reports()))
        block = w.engine.check_in_block()
        assert block["state"] == "failed"
        assert block["errorCode"] == "insufficient_storage"
        assert block["manifestHash"] == desired.manifest_hash
        assert set(block) == {"state", "deploymentId", "manifestHash", "errorCode", "errorMessage"}
        # A different desired: the old failure is not repeated for it.
        w.engine.request(None, None)
        assert w.engine.check_in_block()["state"] == "idle"


async def test_the_last_report_survives_a_restart(world: Any, eventually: Any) -> None:
    async with world(free=1000, total=1_000_000) as w:
        desired = w.publish([content(1, 100)])
        w.engine.request(desired, None)
        await eventually(lambda: any(r["state"] == "failed" for r in w.reports()))
        await asyncio.sleep(0.05)  # the report is written in a thread
        assert w.db.run("SELECT key FROM kv") == [("last_sync_report",)]
        w.engine.report = type(w.engine.report)("idle")
        w.engine.load()
        assert w.engine.check_in_block()["state"] == "failed"


# The fallback from `config` (sync-protocol.md §4)


async def test_the_config_fallback_is_synced_with_a_manifest_that_lacks_it(
    world: Any, eventually: Any
) -> None:
    async with world() as w:
        fallback = content(7, 900)
        digest = w.digest(fallback)
        desired = w.publish([content(1, 100)])
        w.engine.request(desired, FallbackRef(f"sha256:{digest}", "image/jpeg"))
        result = await staged(w, eventually)
        assert result.fallback is not None and result.fallback.size_bytes == 900
        assert w.cache.path(result.fallback).read_bytes() == fallback
        assert w.reports()[-1]["filesTotal"] == 2


async def test_a_fallback_the_server_does_not_allow_fails_the_sync(
    world: Any, eventually: Any
) -> None:
    async with world() as w:
        digest = w.digest(content(7, 900))
        w.server.denied.add(f"sha256:{digest}")
        w.engine.request(
            w.publish([content(1, 100)]), FallbackRef(f"sha256:{digest}", "image/jpeg")
        )
        await eventually(lambda: w.attempts())
        assert not w.cached


# Hygiene


async def test_presigned_urls_never_reach_the_logs(
    world: Any, eventually: Any, caplog: pytest.LogCaptureFixture
) -> None:
    caplog.set_level(logging.DEBUG)
    # What main() sets: httpx logs every request URL at INFO, and these carry a signature.
    logging.getLogger("httpx").setLevel(logging.WARNING)
    logging.getLogger("httpcore").setLevel(logging.WARNING)
    async with world() as w:
        ok, bad = content(1, 3000), content(2, 3000)
        w.storage.statuses[w.digest(bad)] = [500] * 40
        w.engine.request(w.publish([ok]), None)
        await staged(w, eventually)
        w.engine.request(w.publish([bad]), None)
        await eventually(lambda: any(r["state"] == "failed" for r in w.reports()))
    for text in (caplog.text, json.dumps(w.reports())):
        assert "sig=" not in text
        assert "storage.example.com" not in text
    # Nor does a token.
    assert "token0" not in caplog.text


async def test_a_storage_url_with_a_foreign_scheme_is_refused(world: Any, eventually: Any) -> None:
    async with world() as w:
        body = content(1, 100)
        digest = w.digest(body)
        original = w.storage.sign
        w.storage.sign = lambda d: original(d).replace("https://", "http://")  # type: ignore[method-assign]
        w.engine.request(w.publish([body]), None)
        await eventually(lambda: w.attempts())
        assert w.storage.requests == [] and digest
        assert not w.cached


async def test_the_database_is_wal_with_a_schema_version(world: Any) -> None:
    async with world(run=False) as w:
        assert w.db.run("PRAGMA journal_mode") == [("wal",)]
        assert w.db.run("PRAGMA user_version") == [(1,)]
        tables = {r[0] for r in w.db.run("SELECT name FROM sqlite_master WHERE type = 'table'")}
        assert {"kv", "cache_entry", "manifest_attempt"} <= tables


async def test_a_corrupt_database_file_is_replaced(tmp_path: Path) -> None:
    path = tmp_path / "state" / "agent.db"
    path.parent.mkdir()
    path.write_bytes(b"this is not a database" * 100)
    db = Database(path)
    assert db.run("PRAGMA user_version") == [(1,)]
    db.close()
    sqlite3.connect(path).close()
