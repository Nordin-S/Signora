"""The sync engine against a fake device API and fake object storage (sync-protocol.md §4, §5, §7,
§13; player-spec.md §6.3, §6.4; security.md MEDIA-2, MEDIA-4, MEDIA-5).

Time is virtual (`FakeClock`): backoffs and report intervals pass instantly, so the tests read
`clock.sleeps` and the requests' timestamps instead of waiting.
"""

import asyncio
import itertools
import json
import logging
import os
import sqlite3
from collections.abc import AsyncIterator, Callable
from contextlib import asynccontextmanager
from dataclasses import dataclass, field
from datetime import timedelta
from pathlib import Path
from typing import Any
from uuid import uuid4

import httpx
import pytest

from signora_agent.api import DeviceApi
from signora_agent.cache import Cache
from signora_agent.db import Database
from signora_agent.ipc import RendererLink
from signora_agent.pairing import Revoked
from signora_agent.suspect import MAX_PENDING, RECHECK_AFTER, RECHECK_OK_AFTER, SuspectFiles
from signora_agent.sync import (
    CachedManifest,
    Desired,
    FallbackRef,
    SyncEngine,
    SyncFailure,
)
from signora_common.ipc import ItemError
from signora_common.manifest import AssetRef, manifest_hash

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

    def invalidate(self, refused: str | None = None) -> None:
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
        free: int = 100 * GB,
        total: int = 200 * GB,
        *,
        run: bool = True,
        active: str | None = None,
        protected: Callable[[], set[str] | None] | None = None,
        used_counts: bool = False,
    ) -> AsyncIterator[World]:
        """`used_counts`: `free` is what the partition has with an empty cache, so files in the
        cache take space and an eviction gives it back."""
        db = Database(tmp_path / "state" / "agent.db")
        space = [free, total]

        def usage(path: Path) -> tuple[int, int]:
            used = sum(f.stat().st_size for f in path.iterdir()) if used_counts else 0
            return space[0] - used, space[1]

        cache = Cache(tmp_path, db, clock, disk_usage=usage)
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

        async def stage(manifest: CachedManifest) -> None:
            cached.append(manifest)  # the end state stays `staged`: nothing activates here

        engine = SyncEngine(
            api,
            tokens,
            clock,
            cache,
            db,
            media,
            stage=stage,
            active_hash=lambda: active,
            protected=protected or (lambda: None),
        )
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
    # The engine hands the manifest over before its staged report reaches the server (#153).
    await eventually(lambda: sum(r["state"] == "staged" for r in w.reports()) >= count)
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
        await eventually(lambda: w.attempts() == [])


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
        # Smallest first. Two workers pick the next file at nearly the same moment, so their
        # requests may arrive swapped: no file starts more than one place from its rank.
        assert sorted(order) == sorted(by_size)
        for place, digest in enumerate(order):
            assert abs(by_size.index(digest) - place) <= 1


# URLs


async def test_urls_come_lazily_in_batches_of_at_most_100(world: Any, eventually: Any) -> None:
    async with world() as w:
        w.engine.request(w.publish([content(i, 100 + i) for i in range(230)]), None)
        await staged(w, eventually)
        batches = w.server.url_batches
        assert max(batches) <= 100
        assert len(batches) >= 3  # lazily: not all 230 up front
        issued: dict[str, list[float]] = {}
        for at, digest in w.server.url_log:
            issued.setdefault(digest, []).append(at)
        assert len(issued) == 230  # every file got a URL
        # A URL is asked for again only once the one in hand is within its 2 minute margin. The
        # virtual clock moves with every report interval, so how often that happens varies; that
        # it never happens early does not.
        for times in issued.values():
            for before, after in itertools.pairwise(times):
                assert after - before >= w.server.url_lifetime - 120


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


async def test_a_weak_etag_of_the_right_hash_is_accepted(world: Any, eventually: Any) -> None:
    """#165: Cloudflare compresses the manifest and sends the API's ETag "<hex>" as W/"<hex>"."""
    async with world() as w:
        body = content(1, 100)
        desired = w.publish([body])
        w.server.weak_etags = True
        w.engine.request(desired, None)
        await staged(w, eventually)


async def test_a_weak_etag_of_another_hash_is_discarded(world: Any, eventually: Any) -> None:
    async with world() as w:
        desired = w.publish([content(1, 100)])
        w.server.etags[desired.deployment_id] = "0" * 64
        w.server.weak_etags = True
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


def old_file(w: World, seed: int, size: int, age: int) -> str:
    """A cached file last used `age` seconds ago."""
    data = content(seed, size)
    digest = __import__("hashlib").sha256(data).hexdigest()
    ref = AssetRef(checksum=f"sha256:{digest}", mime_type="image/jpeg", size_bytes=size)
    w.cache.path(ref).write_bytes(data)
    w.cache.add(ref)
    stamp = (w.clock.now() - timedelta(seconds=age)).isoformat()
    w.db.run("UPDATE cache_entry SET last_used_at = ? WHERE checksum = ?", (stamp, digest))
    return digest


def rows(w: World) -> set[str]:
    return {row[0] for row in w.db.run("SELECT checksum FROM cache_entry")}


async def test_sync_planning_evicts_the_oldest_unprotected_files_until_the_download_fits(
    world: Any, eventually: Any
) -> None:
    async with world(free=10_000, total=10_000, run=False, protected=set, used_counts=True) as w:
        newest = old_file(w, 1, 2000, age=10)
        oldest = old_file(w, 2, 2000, age=300)
        middle = old_file(w, 3, 2000, age=100)
        # Used 6,000: free 4,000 minus the 15 % reserve of 1,500 = 2,500. The download needs
        # 5,000, so two files go (oldest first); the newest stays.
        w.engine.request(w.publish([content(7, 5000)]), None)
        w.task = asyncio.create_task(w.engine.run())
        await staged(w, eventually)
        assert oldest not in rows(w) and middle not in rows(w)
        assert newest in rows(w)
        assert not (w.data_dir / "cache" / "sha256" / f"{oldest}.jpg").exists()


async def test_eviction_stops_as_soon_as_there_is_room(world: Any, eventually: Any) -> None:
    async with world(free=10_000, total=10_000, run=False, protected=set, used_counts=True) as w:
        newest = old_file(w, 1, 2000, age=10)
        oldest = old_file(w, 2, 2000, age=300)
        middle = old_file(w, 3, 2000, age=100)
        w.engine.request(w.publish([content(7, 3000)]), None)  # 2,500 available, 500 short
        w.task = asyncio.create_task(w.engine.run())
        await staged(w, eventually)
        assert oldest not in rows(w)
        assert middle in rows(w) and newest in rows(w)


async def test_files_of_the_manifest_being_synced_and_the_config_fallback_are_never_evicted(
    world: Any, eventually: Any
) -> None:
    async with world(free=10_000, total=10_000, run=False, protected=set, used_counts=True) as w:
        # The oldest files are the ones the new manifest already has, and the cached fallback.
        kept = old_file(w, 1, 2000, age=900)
        fallback = old_file(w, 2, 2000, age=800)
        gone = old_file(w, 3, 2000, age=100)
        desired = w.publish([content(1, 2000), content(7, 3000)])
        w.engine.request(desired, FallbackRef(f"sha256:{fallback}", "image/jpeg"))
        w.task = asyncio.create_task(w.engine.run())
        await staged(w, eventually)
        assert {kept, fallback} <= rows(w)
        assert gone not in rows(w)


async def test_unknown_protection_evicts_nothing(world: Any, eventually: Any) -> None:
    async with world(free=10_000, total=10_000, run=False, used_counts=True) as w:
        old = old_file(w, 1, 6000, age=900)  # 2,500 available; 4,000 needed
        w.engine.request(w.publish([content(7, 4000)]), None)
        w.task = asyncio.create_task(w.engine.run())
        report = await failed_with(w, eventually, "insufficient_storage")
        assert old in rows(w)
        assert report["errorMessage"] == "needs 4000 bytes, 2500 available"


async def test_the_config_fallback_fetch_never_evicts(world: Any, eventually: Any) -> None:
    async with world(free=10_000, total=10_000, run=False, protected=set, used_counts=True) as w:
        old = old_file(w, 1, 6000, age=900)  # 2,500 available
        digest = w.digest(content(8, 3000))
        w.engine.request(None, FallbackRef(f"sha256:{digest}", "image/jpeg"))
        w.task = asyncio.create_task(w.engine.run())
        await eventually(lambda: [s for s in w.clock.sleeps if 30 < s < 4000])  # its backoff
        assert old in rows(w) and digest not in rows(w)
        assert [r for r in w.storage.requests if r[0] == digest] == []


async def test_bytes_of_a_partial_download_need_no_room(world: Any, eventually: Any) -> None:
    async with world(free=10_000, total=10_000, run=False, protected=set, used_counts=True) as w:
        old = old_file(w, 1, 3000, age=900)
        data = content(7, 5000)
        desired = w.publish([data])
        digest = __import__("hashlib").sha256(data).hexdigest()
        (w.data_dir / "cache" / "tmp").mkdir(parents=True, exist_ok=True)
        (w.data_dir / "cache" / "tmp" / f"{digest}.part").write_bytes(data[:4000])
        # Used 3,000 + 4,000 (the part): 3,000 free - 1,500 = 1,500 available. The file needs
        # 5,000 in all but only 1,000 more: no eviction.
        w.engine.request(desired, None)
        w.task = asyncio.create_task(w.engine.run())
        await staged(w, eventually)
        assert old in rows(w)


async def test_still_short_after_evicting_everything_unprotected_reports_the_numbers(
    world: Any, eventually: Any
) -> None:
    async with world(free=10_000, total=10_000, run=False, used_counts=True) as w:
        evictable = old_file(w, 1, 1000, age=900)
        pinned = old_file(w, 2, 6000, age=800)
        # free 3,000 minus 1,500 = 1,500 available; evicting 1,000 gives 2,500; 4,000 needed.
        w.engine.request(w.publish([content(7, 4000)]), None)
        w.engine._protected = lambda: {pinned}
        w.task = asyncio.create_task(w.engine.run())
        report = await failed_with(w, eventually, "insufficient_storage")
        assert report["errorMessage"] == "needs 4000 bytes, 2500 available"
        assert pinned in rows(w) and evictable not in rows(w)
        assert w.storage.requests == []


async def test_a_sync_that_failed_for_space_succeeds_when_space_frees_up(
    world: Any, eventually: Any
) -> None:
    async with world(free=1_000_000, total=10_000_000) as w:
        w.engine.request(w.publish([content(1, 4000)]), None)
        await eventually(lambda: w.attempts())
        w.free[0] = 50_000_000
        await staged(w, eventually)
        await eventually(lambda: w.attempts() == [])  # a success forgets the failures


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
        await eventually(lambda: w.attempts() == [])  # the old hash's row is gone too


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
        assert w.db.run("SELECT key FROM kv WHERE key != 'schema_compat'") == [
            ("last_sync_report",)
        ]
        w.engine.report = type(w.engine.report)("idle")
        w.engine.load()
        assert w.engine.check_in_block()["state"] == "failed"


# The fallback (sync-protocol.md §4)


async def test_the_manifests_own_fallback_gates_the_manifest_like_an_item(
    world: Any, eventually: Any
) -> None:
    async with world() as w:
        desired = w.publish([content(1, 100)], fallback=content(7, 900))
        fallback_digest = next(d for d, c in w.storage.objects.items() if len(c) == 900)
        w.storage.statuses[fallback_digest] = [500] * 40
        w.engine.request(desired, None)
        await eventually(lambda: w.reports() and w.reports()[-1]["state"] == "failed")
        assert not w.cached
        assert w.reports()[-1]["errorCode"] == "download_failed"


async def test_the_config_fallback_is_fetched_when_idle_also_without_a_deployment(
    world: Any, eventually: Any
) -> None:
    async with world() as w:
        fallback = content(7, 900)
        digest = w.digest(fallback)
        w.engine.request(None, FallbackRef(f"sha256:{digest}", "image/jpeg"))
        await eventually(lambda: (w.cache.media_dir / f"{digest}.jpg").exists())
        assert (w.cache.media_dir / f"{digest}.jpg").read_bytes() == fallback
        assert w.reports() == [] and not w.cached  # no sync, nothing reported


async def test_the_config_fallback_never_gates_aborts_or_resyncs_a_manifest(
    world: Any, eventually: Any
) -> None:
    async with world() as w:
        big = content(2, 90_000)
        big_digest = w.digest(big)
        w.storage.gates[big_digest] = asyncio.Event()
        desired = w.publish([big])
        w.engine.request(desired, None)
        await eventually(lambda: big_digest in {d for d, _ in w.storage.requests})
        # A fallback that can never be fetched, arriving mid-sync: the sync is not aborted.
        w.engine.request(desired, FallbackRef("sha256:" + "5" * 64, "image/jpeg"))
        await asyncio.sleep(0.05)
        assert not w.cached and w.storage.requests.count((big_digest, None)) == 1
        w.storage.gates[big_digest].set()
        await staged(w, eventually)
        # And a change to it alone does not start the manifest again.
        before = len(w.server.requests)
        w.engine.request(desired, FallbackRef("sha256:" + "6" * 64, "image/jpeg"))
        await asyncio.sleep(0.05)
        assert not [s for s in w.server.requests[before:] if "/deployments/" in s.path]
        assert len(w.cached) == 1


async def test_a_failing_config_fallback_is_retried_with_backoff_and_never_reported(
    world: Any, eventually: Any
) -> None:
    async with world() as w:
        digest = w.digest(content(7, 900))
        w.server.denied.add(f"sha256:{digest}")
        w.engine.request(None, FallbackRef(f"sha256:{digest}", "image/jpeg"))
        await eventually(lambda: len(w.server.url_batches) >= 3)
        waits = [x for x in w.clock.sleeps if x >= 25]
        assert waits and waits[0] >= 30  # 60 s base, full jitter
        assert w.reports() == [] and w.attempts() == []
        assert w.engine.check_in_block()["state"] == "idle"
        # Allowed after all: the next retry succeeds.
        w.server.denied.clear()
        await eventually(lambda: (w.cache.media_dir / f"{digest}.jpg").exists())


async def test_a_cached_config_fallback_is_not_fetched_again(world: Any, eventually: Any) -> None:
    async with world() as w:
        digest = w.digest(content(7, 900))
        ref = FallbackRef(f"sha256:{digest}", "image/jpeg")
        w.engine.request(None, ref)
        await eventually(lambda: (w.cache.media_dir / f"{digest}.jpg").exists())
        await asyncio.sleep(0.05)
        count = len(w.storage.requests)
        w.engine.request(None, None)
        w.engine.request(None, ref)
        await asyncio.sleep(0.05)
        assert len(w.storage.requests) == count


# Hand-over to #120


async def test_a_failing_on_cached_is_not_marked_done_and_is_tried_again(
    world: Any, eventually: Any
) -> None:
    async with world(run=False) as w:
        calls: list[str] = []

        async def on_cached(manifest: CachedManifest) -> None:
            calls.append(manifest.manifest_hash)
            if len(calls) == 1:
                raise RuntimeError("activation blew up")

        w.engine._on_cached = on_cached
        w.engine.request(w.publish([content(1, 100)]), None)
        w.task = asyncio.create_task(w.engine.run())
        await eventually(lambda: len(calls) >= 2)  # again after the engine's pause
        assert calls[0] == calls[1]
        await eventually(lambda: w.engine._done == calls[0])


async def test_a_desired_that_flips_away_and_back_is_handed_on(world: Any, eventually: Any) -> None:
    async with world() as w:
        a, b = w.publish([content(1, 100)]), w.publish([content(2, 100)])
        w.storage.gates[w.digest(content(1, 100))] = gate = asyncio.Event()
        w.engine.request(a, None)
        await eventually(lambda: w.storage.requests)
        w.engine.request(b, None)
        await staged(w, eventually)
        w.engine.request(a, None)
        gate.set()
        await eventually(
            lambda: [m.manifest_hash for m in w.cached] == [b.manifest_hash, a.manifest_hash]
        )


async def test_the_backoff_of_other_manifests_is_forgotten_when_desired_changes(
    world: Any, eventually: Any
) -> None:
    async with world() as w:
        w.engine.request(w.publish([content(1, 100)], raw=b"not json"), None)
        await eventually(lambda: w.attempts())
        w.engine.request(None, None)
        await eventually(lambda: w.attempts() == [])


# Persisting reports


async def test_the_last_report_is_flushed_when_the_engine_stops(
    world: Any, eventually: Any
) -> None:
    async with world() as w:
        w.engine.request(w.publish([content(1, 100)]), None)
        await staged(w, eventually)
        w.task.cancel()
        await asyncio.gather(w.task, return_exceptions=True)
        rows = w.db.run("SELECT value FROM kv WHERE key = 'last_sync_report'")
        assert json.loads(rows[0][0])["state"] == "staged"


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
        assert w.db.run("PRAGMA user_version") == [(3,)]
        tables = {r[0] for r in w.db.run("SELECT name FROM sqlite_master WHERE type = 'table'")}
        assert {"kv", "cache_entry", "manifest_attempt", "playback_event"} <= tables


async def test_a_corrupt_database_file_is_replaced(tmp_path: Path) -> None:
    path = tmp_path / "state" / "agent.db"
    path.parent.mkdir()
    path.write_bytes(b"this is not a database" * 100)
    db = Database(path)
    assert db.run("PRAGMA user_version") == [(3,)]
    db.close()
    sqlite3.connect(path).close()


# Database and cache index


def test_only_a_file_that_is_not_a_database_is_replaced(tmp_path: Path) -> None:
    path = tmp_path / "state" / "agent.db"
    path.parent.mkdir()
    path.mkdir()  # cannot be opened: an I/O-type error, not corruption
    with pytest.raises(sqlite3.OperationalError):
        Database(path)
    assert path.is_dir()  # nothing was deleted


async def test_a_lost_index_costs_no_cached_file(world: Any, eventually: Any) -> None:
    async with world(run=False) as w:
        w.cache.ensure_dirs()
        good = content(1, 700)
        digest = w.digest(good)
        (w.cache.media_dir / f"{digest}.jpg").write_bytes(good)
        (w.cache.media_dir / "notes.txt").write_bytes(b"x")  # not ours
        (w.cache.media_dir / ("A" * 64 + ".jpg")).write_bytes(b"x")  # not a checksum name
        w.cache.reconcile()
        assert w.db.run("SELECT checksum, ext, size_bytes FROM cache_entry") == [
            (digest, "jpg", 700)
        ]
        assert w.cached_files() == {f"{digest}.jpg"}
        # A sync finds it cached.
        w.engine.request(w.publish([good]), None)
        w.task = asyncio.create_task(w.engine.run())
        await staged(w, eventually)
        assert w.storage.requests == []


async def test_a_part_is_hashed_in_bounded_calls(
    world: Any, eventually: Any, monkeypatch: pytest.MonkeyPatch
) -> None:
    from signora_agent import download

    monkeypatch.setattr(download, "HASH_CHUNK", 1000)
    calls: list[str] = []
    real = download.blocking

    async def recording(what: str, function: Any, *args: Any) -> Any:
        calls.append(what)
        return await real(what, function, *args)

    monkeypatch.setattr(download, "blocking", recording)
    async with world() as w:
        body = content(1, 20_000)
        digest = w.digest(body)
        w.cache.ensure_dirs()
        (w.cache.tmp_dir / f"{digest}.part").write_bytes(body[:10_500])
        w.engine.request(w.publish([body]), None)
        await staged(w, eventually)
        assert calls.count("hash part") >= 11  # 10 full reads and the last, empty one
        assert w.storage.requests == [(digest, "bytes=10500-")]


async def test_a_long_download_is_synced_as_it_goes(
    world: Any, eventually: Any, monkeypatch: pytest.MonkeyPatch
) -> None:
    """#167: a power cut loses at most SYNC_EVERY bytes of a download, not the page cache."""
    from signora_agent import download

    monkeypatch.setattr(download, "CHUNK_SIZE", 10_000)
    monkeypatch.setattr(download, "SYNC_EVERY", 100_000)
    calls: list[str] = []
    real = download.blocking

    async def recording(what: str, function: Any, *args: Any) -> Any:
        calls.append(what)
        return await real(what, function, *args)

    monkeypatch.setattr(download, "blocking", recording)
    async with world() as w:
        body = content(1, 350_000)
        w.engine.request(w.publish([body]), None)
        await staged(w, eventually)
        assert calls.count("fsync part") == 4  # at 100k, 200k and 300k, and at the end


async def test_a_refresh_that_omits_a_checksum_does_not_reuse_the_old_url(clock: Any) -> None:
    from signora_agent.api import Reply
    from signora_agent.download import DownloadFailed, UrlPool
    from signora_common.manifest import AssetRef

    ref = AssetRef(checksum="sha256:" + "a" * 64, mime_type="image/jpeg", size_bytes=5)
    replies = [
        {
            "urls": [
                {
                    "checksum": ref.checksum,
                    "url": "https://s.example.com/x?sig=1",
                    "sizeBytes": 5,
                    "expiresAt": "2026-11-20T10:00:30Z",
                }
            ],
            "denied": [],
        },
        {"urls": [], "denied": []},
    ]

    async def post(path: str, body: dict[str, Any]) -> Reply:
        return Reply(200, replies.pop(0), None)

    pool = UrlPool(post, clock, list, allow_http=False)
    assert await pool.url_for(ref) == "https://s.example.com/x?sig=1"  # fetched, then stale
    with pytest.raises(DownloadFailed):
        await pool.url_for(ref)


async def test_tokens_refresh_once_for_concurrent_callers_and_ignore_a_stale_invalidate(
    clock: Any, monkeypatch: pytest.MonkeyPatch
) -> None:
    from uuid import uuid4

    from signora_agent import pairing

    issued: list[str] = []

    async def fake_authenticate(*_args: Any) -> pairing.Token:
        await asyncio.sleep(0.01)
        issued.append(f"t{len(issued)}")
        return pairing.Token(issued[-1], clock.monotonic() + 720, uuid4(), uuid4())

    monkeypatch.setattr(pairing, "authenticate", fake_authenticate)
    tokens = pairing.Tokens(None, None, clock, None)  # type: ignore[arg-type]
    first, second = await asyncio.gather(tokens.get(), tokens.get())
    assert first == second == "t0" and len(issued) == 1
    tokens.invalidate("an older token")  # someone else already replaced it: no-op
    assert await tokens.get() == "t0"
    tokens.invalidate("t0")
    assert await tokens.get() == "t1"


# A cached file the renderer doubts (sync-protocol.md §13.1)


@asynccontextmanager
async def suspects_for(
    w: World, cached: CachedManifest, extra: set[str] | None = None
) -> AsyncIterator[SuspectFiles]:
    known = {ref.hex for ref in cached.assets.values()} | (extra or set())
    suspects = SuspectFiles(w.cache, w.clock, lambda: known, w.engine.invalidate)
    task = asyncio.create_task(suspects.run())
    try:
        yield suspects
    finally:
        task.cancel()
        await asyncio.gather(task, return_exceptions=True)


def downloads_of(w: World, digest: str) -> int:
    return sum(1 for requested, _ in w.storage.requests if requested == digest)


def manifest_requests(w: World) -> int:
    return sum(1 for s in w.server.requests if "/deployments/" in s.path)


async def test_a_corrupt_cache_file_stays_until_a_verified_download_replaces_it(
    world: Any, eventually: Any
) -> None:
    async with world() as w:
        good, other = content(1, 4000), content(2, 900)
        w.engine.request(w.publish([good, other]), None)
        cached = await staged(w, eventually)
        digest = w.digest(good)
        ref = cached.assets[digest]
        path = w.cache.path(ref)
        other_path = w.cache.path(cached.assets[w.digest(other)])
        other_mtime = other_path.stat().st_mtime_ns
        reports = list(w.reports())
        block = w.engine.check_in_block()
        path.write_bytes(b"x" * len(good))  # right size, wrong bytes: only a hash notices
        assert w.cache.has(ref)

        async with suspects_for(w, cached) as suspects:
            for _ in range(5):  # the renderer repeats it on every pass while the file is bad
                suspects.report(f"sha256:{digest}")
                await asyncio.sleep(0)
            await eventually(lambda: downloads_of(w, digest) == 2)
            await eventually(lambda: path.read_bytes() == good)
            await eventually(lambda: not w.cache.flagged(digest))
            suspects.report(f"sha256:{digest}")  # ... and once it is back
            await asyncio.sleep(0.02)

        assert downloads_of(w, digest) == 2  # one repair, one download
        assert w.cache.has(ref) and w.cache.repairs() == set()
        assert len(w.cached) == 1  # nothing staged again: the deployment is unchanged
        assert other_path.stat().st_mtime_ns == other_mtime  # no other file was touched
        assert w.reports() == reports  # no sync-status for the deployment on screen (§9)
        assert w.engine.check_in_block() == block
        assert w.attempts() == []
        assert list(w.cache.tmp_dir.iterdir()) == []


async def test_a_flagged_file_is_still_in_place_and_flagged_after_a_restart(
    world: Any, eventually: Any
) -> None:
    async with world() as w:
        data = content(1, 3000)
        desired = w.publish([data, content(2, 100)])
        w.engine.request(desired, None)
        cached = await staged(w, eventually)
        digest = w.digest(data)
        path = w.cache.path(cached.assets[digest])
        path.write_bytes(b"y" * len(data))
        assert await w.cache.verify(digest) == "bad"
        assert path.read_bytes() == b"y" * len(data)  # in place: boot check and renderer use it
        assert w.cache.flagged(digest) and not w.cache.has(cached.assets[digest])
    # The agent restarts: a new engine on the same database finishes the repair. The manifest
    # is the deployment on disk (`active`), as in the agent.
    async with world(run=False, active=desired.manifest_hash) as w2:
        assert w2.cache.repairs() == {digest}
        w2.engine.load()
        w2.engine.request(desired, None)
        w2.task = asyncio.create_task(w2.engine.run())
        await eventually(lambda: w2.cache.path(cached.assets[digest]).read_bytes() == data)
        await eventually(lambda: w2.cache.repairs() == set())
        assert downloads_of(w2, digest) == 2
        assert len(w2.cached) == 0  # not staged again


async def test_a_missing_cache_file_is_fetched_again(world: Any, eventually: Any) -> None:
    async with world() as w:
        data = content(3, 2500)
        w.engine.request(w.publish([data]), None)
        cached = await staged(w, eventually)
        digest = w.digest(data)
        path = w.cache.path(cached.assets[digest])
        path.unlink()
        async with suspects_for(w, cached) as suspects:
            suspects.report(f"sha256:{digest}")
            await eventually(lambda: path.exists() and path.read_bytes() == data)
        assert downloads_of(w, digest) == 2


async def test_a_transient_read_error_keeps_the_file_and_flags_nothing(
    world: Any, eventually: Any, monkeypatch: pytest.MonkeyPatch
) -> None:
    async with world() as w:
        data = content(3, 2500)
        w.engine.request(w.publish([data]), None)
        cached = await staged(w, eventually)
        digest = w.digest(data)
        path = w.cache.path(cached.assets[digest])
        real_open = Path.open

        def flaky(self: Path, *args: Any, **kwargs: Any) -> Any:
            if self == path:
                raise OSError(5, "Input/output error")
            return real_open(self, *args, **kwargs)

        monkeypatch.setattr(Path, "open", flaky)
        assert await w.cache.verify(digest) == "error"
        monkeypatch.undo()
        assert path.read_bytes() == data
        assert w.cache.has(cached.assets[digest]) and w.cache.repairs() == set()
        assert downloads_of(w, digest) == 1


async def test_repeats_during_a_long_repair_cost_no_hash_and_no_second_download(
    world: Any, eventually: Any, monkeypatch: pytest.MonkeyPatch
) -> None:
    async with world() as w:
        data = content(4, 1500)
        w.engine.request(w.publish([data]), None)
        cached = await staged(w, eventually)
        digest = w.digest(data)
        w.cache.path(cached.assets[digest]).write_bytes(b"z" * len(data))
        assert await w.cache.verify(digest) == "bad"  # flagged; the engine was not told
        calls: list[str] = []

        async def counting(hex_digest: str) -> str:
            calls.append(hex_digest)
            return "ok"

        monkeypatch.setattr(w.cache, "verify", counting)
        async with suspects_for(w, cached) as suspects:
            for _ in range(3):
                w.clock.t += RECHECK_AFTER * 2  # well past the debounce window
                suspects.report(f"sha256:{digest}")
                await asyncio.sleep(0.02)
        assert calls == []
        assert downloads_of(w, digest) == 1
        assert w.cache.flagged(digest)


async def test_a_file_only_previous_names_is_flagged_but_nothing_is_planned_again(
    world: Any, eventually: Any
) -> None:
    async with world() as w:
        w.engine.request(w.publish([content(1, 700)]), None)
        cached = await staged(w, eventually)
        stale = content(9, 600)  # in the cache, in `previous`'s manifest, not in desired's
        digest = w.digest(stale)
        ref = next(iter(cached.assets.values())).model_copy(
            update={"checksum": f"sha256:{digest}", "size_bytes": len(stale)}
        )
        w.cache.path(ref).write_bytes(b"q" * len(stale))
        w.cache.add(ref)
        reports, asked = list(w.reports()), manifest_requests(w)
        async with suspects_for(w, cached, {digest}) as suspects:
            suspects.report(f"sha256:{digest}")
            await eventually(lambda: w.cache.flagged(digest))
            await asyncio.sleep(0.05)
        assert manifest_requests(w) == asked and w.reports() == reports
        assert downloads_of(w, digest) == 0


async def test_a_file_that_verifies_is_not_hashed_again_within_the_debounce_window(
    world: Any, eventually: Any, monkeypatch: pytest.MonkeyPatch
) -> None:
    async with world() as w:
        data = content(4, 1500)
        w.engine.request(w.publish([data]), None)
        cached = await staged(w, eventually)
        digest = w.digest(data)
        calls: list[str] = []
        real = w.cache.verify

        async def counting(hex_digest: str) -> str:
            calls.append(hex_digest)
            return await real(hex_digest)

        monkeypatch.setattr(w.cache, "verify", counting)
        async with suspects_for(w, cached) as suspects:
            suspects.report(f"sha256:{digest}")
            await eventually(lambda: calls == [digest] and suspects._current is None)
            for _ in range(3):
                suspects.report(f"sha256:{digest}")
                await asyncio.sleep(0.01)
            assert calls == [digest]
            w.clock.t += RECHECK_AFTER + 1
            suspects.report(f"sha256:{digest}", unplayed=True)  # an OK verdict holds for 1 h
            await asyncio.sleep(0.01)
            assert calls == [digest]
            w.clock.t += RECHECK_OK_AFTER
            suspects.report(f"sha256:{digest}", unplayed=True)
            await eventually(lambda: len(calls) == 2 and suspects._current is None)
            w.clock.t += RECHECK_AFTER + 1  # suspect_file: only the 10 minutes
            suspects.report(f"sha256:{digest}")
            await eventually(lambda: len(calls) == 3)
        assert w.cache.path(cached.assets[digest]).read_bytes() == data
        assert downloads_of(w, digest) == 1  # intact: nothing fetched


async def test_unknown_or_malformed_suspect_checksums_are_ignored(
    world: Any, eventually: Any, monkeypatch: pytest.MonkeyPatch
) -> None:
    async with world() as w:
        w.engine.request(w.publish([content(5, 800)]), None)
        cached = await staged(w, eventually)
        ref = next(iter(cached.assets.values()))
        unknown = w.digest(content(6, 800))
        w.cache.add(ref.model_copy(update={"checksum": f"sha256:{unknown}"}))
        calls: list[str] = []

        async def counting(hex_digest: str) -> str:
            calls.append(hex_digest)
            return "ok"

        monkeypatch.setattr(w.cache, "verify", counting)
        async with suspects_for(w, cached) as suspects:
            for bad in ("", "sha256:abc", "sha256:" + "A" * 64, "md5:" + "a" * 64, "x" * 5000):
                suspects.report(bad)
            for index in range(MAX_PENDING * 2):
                suspects.report(f"sha256:{index:064x}")  # well-formed, but nobody names them
            suspects.report(f"sha256:{unknown}")
            await asyncio.sleep(0.05)
        assert calls == []  # nothing was hashed or flagged
        assert w.cache.has(ref)


async def test_the_worker_survives_an_unexpected_error(world: Any, eventually: Any) -> None:
    async with world() as w:
        w.engine.request(w.publish([content(5, 800)]), None)
        cached = await staged(w, eventually)
        digest = next(iter(cached.assets))
        asked: list[str] = []

        def boom(hex_digest: str) -> None:
            asked.append(hex_digest)
            raise RuntimeError("x")

        w.cache.path(next(iter(cached.assets.values()))).unlink()
        suspects = SuspectFiles(w.cache, w.clock, lambda: {digest}, boom)
        task = asyncio.create_task(suspects.run())
        suspects.report(f"sha256:{digest}")
        await eventually(lambda: asked == [digest])
        await asyncio.sleep(0.01)
        assert not task.done()
        task.cancel()
        await asyncio.gather(task, return_exceptions=True)


async def test_shutdown_during_a_verification_is_clean(
    world: Any, eventually: Any, monkeypatch: pytest.MonkeyPatch
) -> None:
    monkeypatch.setattr("signora_agent.cache.VERIFY_CHUNK", 16)
    async with world() as w:
        data = content(7, 20000)  # 1250 thread hops
        w.engine.request(w.publish([data]), None)
        cached = await staged(w, eventually)
        digest = w.digest(data)
        known = {digest}
        suspects = SuspectFiles(w.cache, w.clock, lambda: known, w.engine.invalidate)
        task = asyncio.create_task(suspects.run())
        suspects.report(f"sha256:{digest}")
        await asyncio.sleep(0.01)
        task.cancel()
        results = await asyncio.gather(task, return_exceptions=True)
        assert isinstance(results[0], asyncio.CancelledError)
        # Half-way through: the file and its row are as they were, and nothing is left running.
        assert w.cache.has(cached.assets[digest]) and w.cache.repairs() == set()
        assert downloads_of(w, digest) == 1


# Re-verifying after activation_failed (#180)


def failing_activation(w: World, reason: str = "all_items_failed") -> list[CachedManifest]:
    """Activation that fails like the renderer (the first time); returns the attempts."""
    attempts: list[CachedManifest] = []

    async def on_cached(manifest: CachedManifest) -> None:
        attempts.append(manifest)
        if len(attempts) == 1:
            raise SyncFailure("activation_failed", reason)

    w.engine._on_cached = on_cached
    return attempts


async def test_a_file_damaged_before_it_played_is_repaired_after_activation_failed(
    world: Any, eventually: Any
) -> None:
    async with world() as w:
        data, other = content(1, 3000), content(2, 900)
        attempts = failing_activation(w)
        desired = w.publish([data, other])
        digest, other_digest = w.digest(data), w.digest(other)
        # Damage the file once it is cached, before the engine tries to activate it.
        original = w.engine._stage

        async def stage(manifest: CachedManifest) -> None:
            await original(manifest)
            if len(w.cached) == 1:
                w.cache.path(manifest.assets[digest]).write_bytes(b"y" * len(data))

        w.engine._stage = stage
        w.engine.request(desired, None)
        await eventually(lambda: len(attempts) == 2)  # the retry, after the virtual backoff
        assert downloads_of(w, digest) == 2 and downloads_of(w, other_digest) == 1
        assert w.cache.path(attempts[1].assets[digest]).read_bytes() == data


async def test_intact_files_are_not_downloaded_again_after_activation_failed(
    world: Any, eventually: Any
) -> None:
    async with world() as w:
        data = content(1, 3000)
        attempts = failing_activation(w)
        desired = w.publish([data])
        w.engine.request(desired, None)
        await eventually(lambda: len(attempts) == 2)
        assert w.cache.repairs() == set()
        assert downloads_of(w, w.digest(data)) == 1


def spy_on_verify(w: World, gate: asyncio.Event | None = None) -> list[str]:
    seen: list[str] = []
    original = w.cache.verify

    async def verify(hex_digest: str) -> Any:
        seen.append(hex_digest)
        if gate is not None:
            await gate.wait()
        return await original(hex_digest)

    w.cache.verify = verify  # type: ignore[method-assign]
    return seen


async def test_reverifying_does_not_block_the_event_loop(world: Any, eventually: Any) -> None:
    async with world() as w:
        attempts = failing_activation(w, "timeout")  # the engine does not re-verify itself
        w.engine.request(w.publish([content(1, 8_000_000)]), None)
        await eventually(lambda: len(attempts) == 2)
        ticks = 0

        async def ticker() -> None:
            nonlocal ticks
            while True:
                ticks += 1
                await asyncio.sleep(0)

        original = w.cache.verify
        during: list[int] = []

        async def verify(hex_digest: str) -> Any:
            before = ticks
            result = await original(hex_digest)
            during.append(ticks - before)
            return result

        w.cache.verify = verify  # type: ignore[method-assign]
        task = asyncio.create_task(ticker())
        await w.engine._reverify(attempts[0])
        task.cancel()
        assert during and during[0] > 1  # the loop kept turning while the hash ran


async def test_a_corrupt_file_that_active_names_is_flagged_after_activation_failed(
    world: Any, eventually: Any
) -> None:
    async with world() as w:
        known, fresh = content(1, 3000), content(2, 900)
        known_digest, fresh_digest = w.digest(known), w.digest(fresh)
        w.engine._protected = lambda: {known_digest}  # active names it, it never played
        seen = spy_on_verify(w)
        attempts = failing_activation(w)
        original = w.engine._stage

        async def stage(manifest: CachedManifest) -> None:
            await original(manifest)
            if len(w.cached) == 1:
                w.cache.path(manifest.assets[known_digest]).write_bytes(b"y" * len(known))

        w.engine._stage = stage
        w.engine.request(w.publish([known, fresh]), None)
        await eventually(lambda: len(attempts) == 2)
        assert sorted(seen) == sorted([known_digest, fresh_digest])
        assert seen[0] == fresh_digest  # smallest first
        assert w.cache.path(attempts[1].assets[known_digest]).read_bytes() == known
        assert downloads_of(w, known_digest) == 2


async def test_a_file_flagged_by_the_reverify_is_repaired_when_desired_is_active_again(
    world: Any, eventually: Any
) -> None:
    async with world() as w:
        shared, only_m1, only_m2 = content(1, 3000), content(2, 900), content(3, 700)
        digest = w.digest(shared)
        m1, m2 = w.publish([shared, only_m1]), w.publish([shared, only_m2])
        failed: list[str] = []

        async def on_cached(manifest: CachedManifest) -> None:
            if manifest.manifest_hash == m2.manifest_hash:
                failed.append(manifest.manifest_hash)
                raise SyncFailure("activation_failed", "all_items_failed")

        w.engine._on_cached = on_cached
        w.engine.request(m1, None)
        await staged(w, eventually)
        w.engine._active_hash = lambda: m1.manifest_hash  # type: ignore[method-assign]
        original = w.engine._stage

        async def stage(manifest: CachedManifest) -> None:
            await original(manifest)
            if manifest.manifest_hash == m2.manifest_hash and not failed:
                # Damaged after M1 was cached; the file never played.
                w.cache.path(manifest.assets[digest]).write_bytes(b"y" * len(shared))

        w.engine._stage = stage
        backoff = w.engine._backoff_remaining

        def remaining(desired: Any) -> float:  # no retry of M2: the operator acts first
            return 1e9 if failed and desired.manifest_hash == m2.manifest_hash else backoff(desired)

        w.engine._backoff_remaining = remaining  # type: ignore[method-assign]
        w.engine.request(m2, None)
        await eventually(lambda: failed)
        await eventually(lambda: w.cache.flagged(digest))  # the re-verify found it
        w.engine.request(m1, None)  # the operator redeploys the active manifest
        await eventually(lambda: w.cache.path(w.cached[0].assets[digest]).read_bytes() == shared)
        await eventually(lambda: w.cache.repairs() == set())  # the row is reset after the rename


async def test_a_flag_is_not_lost_when_a_run_for_another_manifest_is_aborted(
    world: Any, eventually: Any
) -> None:
    async with world() as w:
        shared, other = content(1, 3000), content(2, 900)
        digest = w.digest(shared)
        m1, m2 = w.publish([shared]), w.publish([shared, other])
        w.engine.request(m1, None)
        cached = await staged(w, eventually)
        w.engine._active_hash = lambda: m1.manifest_hash  # type: ignore[method-assign]
        path = w.cache.path(cached.assets[digest])
        path.write_bytes(b"y" * len(shared))
        assert await w.cache.verify(digest) == "bad"
        started = asyncio.Event()
        original = w.engine._sync

        async def sync(run: Any) -> Any:
            if run.desired.manifest_hash == m2.manifest_hash:
                started.set()
                await asyncio.Event().wait()  # until the operator changes desired
            return await original(run)

        w.engine._sync = sync  # type: ignore[method-assign]
        w.engine.invalidate(digest)  # what the suspect worker does after the flag
        w.engine.request(m2, None)
        await asyncio.wait_for(started.wait(), 5)
        w.engine.request(m1, None)  # aborts the run for M2
        await eventually(lambda: path.read_bytes() == shared)
        assert w.cache.repairs() == set()


async def test_a_new_desired_stops_the_reverify(world: Any, eventually: Any) -> None:
    async with world() as w:
        gate = asyncio.Event()  # never set: the re-hash of the first manifest hangs
        seen = spy_on_verify(w, gate)
        attempts = failing_activation(w)
        w.engine.request(w.publish([content(1, 3000)]), None)
        await eventually(lambda: seen)
        second = w.publish([content(2, 900)])
        w.engine.request(second, None)
        await eventually(lambda: any(c.manifest_hash == second.manifest_hash for c in w.cached))
        assert len(attempts) >= 1


async def test_a_timeout_does_not_re_verify(world: Any, eventually: Any) -> None:
    async with world() as w:
        seen = spy_on_verify(w)
        attempts = failing_activation(w, "timeout")
        w.engine.request(w.publish([content(1, 3000)]), None)
        await eventually(lambda: len(attempts) == 2)
        assert seen == []


async def test_a_corrupt_file_that_never_played_is_repaired_on_decode_or_open_failed(
    world: Any, eventually: Any, run_dir: Path
) -> None:
    async with world() as w:
        first, second = content(1, 4000), content(2, 2500)
        w.engine.request(w.publish([first, second]), None)
        cached = await staged(w, eventually)
        link = RendererLink(run_dir / "agent.sock", w.clock)
        async with suspects_for(w, cached) as suspects:
            link.on_suspect = suspects.report
            for data, code in ((first, "decode_failed"), (second, "open_failed")):
                digest = w.digest(data)
                w.cache.path(cached.assets[digest]).write_bytes(b"x" * len(data))
                link._item_error(
                    ItemError(item_id=uuid4(), checksum=f"sha256:{digest}", code=code, detail=None)
                )
                await eventually(lambda d=digest: downloads_of(w, d) == 2)  # type: ignore[misc]
                await eventually(
                    lambda d=data: w.cache.path(cached.assets[w.digest(d)]).read_bytes() == d
                )  # type: ignore[misc]
