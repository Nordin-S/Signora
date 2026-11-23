"""Cache eviction below sync planning (player-spec.md §6.5; sync-protocol.md §7 step 2, §13.1):
`Cache.make_room`, the protected set `Deployments.protected_checksums` reads from disk, and a
restart after a crash in the middle of an eviction."""

import hashlib
import json
import os
from datetime import timedelta
from pathlib import Path
from typing import Any
from uuid import uuid4

import pytest

from signora_agent.cache import Cache
from signora_agent.db import Database
from signora_agent.deployments import Deployments
from signora_common.manifest import AssetRef, manifest_hash

TOTAL = 10_000  # the reserve is 1,500: with nothing cached 8,500 are available


class Env:
    def __init__(self, tmp_path: Path, clock: Any) -> None:
        self.dir, self.clock = tmp_path, clock
        self.db = Database(tmp_path / "state" / "agent.db")
        self.cache = Cache(tmp_path, self.db, clock, disk_usage=self.usage)
        self.cache.reconcile()
        self.deployments = Deployments(tmp_path)
        (tmp_path / "deployments").mkdir()

    def usage(self, path: Path) -> tuple[int, int]:
        return TOTAL - sum(f.stat().st_size for f in path.iterdir()), TOTAL

    def file(self, seed: int, size: int, age: int) -> AssetRef:
        """A cached file last used `age` seconds ago."""
        data = (hashlib.sha256(str(seed).encode()).digest() * (size // 32 + 1))[:size]
        ref = AssetRef(
            checksum=f"sha256:{hashlib.sha256(data).hexdigest()}",
            mime_type="image/jpeg",
            size_bytes=size,
        )
        self.cache.path(ref).write_bytes(data)
        self.cache.add(ref)
        stamp = (self.clock.now() - timedelta(seconds=age)).isoformat()
        self.db.run("UPDATE cache_entry SET last_used_at = ? WHERE checksum = ?", (stamp, ref.hex))
        return ref

    def deployment(self, *refs: AssetRef, fallback: AssetRef | None = None) -> str:
        """`deployments/<hex>/manifest.json` naming `refs`; returns the directory name."""
        items = [
            {
                "id": str(uuid4()),
                "advertisementId": str(uuid4()),
                "type": "image",
                "asset": {
                    "checksum": ref.checksum,
                    "mimeType": "image/jpeg",
                    "sizeBytes": ref.size_bytes,
                    "width": 1920,
                    "height": 1080,
                    "durationMs": None,
                    "rendition": "image_1080p",
                },
                "durationSeconds": 10,
                "fit": "contain",
                "background": "#000000",
            }
            for ref in refs
        ]
        manifest = {
            "schemaVersion": 1,
            "deploymentId": str(uuid4()),
            "deploymentVersion": 1,
            "campaignId": None,
            "createdAt": "2026-11-15T10:00:00.000Z",
            "display": {"rotation": 0, "width": 1920, "height": 1080},
            "fallback": (
                {
                    "checksum": fallback.checksum,
                    "mimeType": "image/jpeg",
                    "sizeBytes": fallback.size_bytes,
                }
                if fallback
                else None
            ),
            "items": items,
        }
        raw = json.dumps(manifest, separators=(",", ":")).encode()
        name = manifest_hash(raw).removeprefix("sha256:")
        directory = self.dir / "deployments" / name
        directory.mkdir()
        (directory / "manifest.json").write_bytes(raw)
        return name

    def link(self, link: str, name: str) -> None:
        os.symlink(f"deployments/{name}", self.dir / link)

    def rows(self) -> set[str]:
        return {row[0] for row in self.db.run("SELECT checksum FROM cache_entry")}

    def on_disk(self) -> set[str]:
        return {path.name.split(".")[0] for path in self.cache.media_dir.iterdir()}


@pytest.fixture
def env(tmp_path: Path, clock: Any) -> Env:
    return Env(tmp_path, clock)


def test_the_least_recently_used_file_goes_first_and_eviction_stops_when_there_is_room(
    env: Env,
) -> None:
    newest, oldest, middle = env.file(1, 2000, 10), env.file(2, 2000, 300), env.file(3, 2000, 100)
    # Used 6,000: 2,500 available. 3,000 needed: one file is enough.
    assert env.cache.make_room(3000, set()) == 4500
    assert env.rows() == {newest.hex, middle.hex} == env.on_disk()
    # 5,000 needed from 4,500: the next oldest goes too.
    assert env.cache.make_room(5000, set()) == 6500
    assert env.rows() == {newest.hex} == env.on_disk()
    assert oldest.hex not in env.rows()


def test_nothing_is_evicted_when_there_is_room_already(env: Env) -> None:
    env.file(1, 2000, 10)
    assert env.cache.make_room(100, set()) == 6500
    assert len(env.rows()) == 1


def test_each_eviction_is_logged_with_checksum_prefix_and_size(
    env: Env, caplog: pytest.LogCaptureFixture
) -> None:
    caplog.set_level("INFO")
    old = env.file(1, 7000, 10)
    env.cache.make_room(5000, set())
    assert f"evicted cache file {old.hex[:12]}… (7000 bytes)" in caplog.text


def test_every_member_of_the_protected_set_survives_even_when_it_is_the_oldest(env: Env) -> None:
    refs = {name: env.file(i, 1000, 9000 - i) for i, name in enumerate("apsf")}
    env.file(9, 1000, 1)  # the only unprotected file
    active = env.deployment(refs["a"])
    previous = env.deployment(refs["p"])
    staging = env.deployment(refs["s"], fallback=refs["f"])
    env.link("active", active)
    env.link("previous", previous)
    env.deployments.hold(f"sha256:{staging}")
    protected = env.deployments.protected_checksums()
    assert protected == {refs[k].hex for k in "apsf"}  # items and the manifest's own fallback
    assert env.cache.make_room(TOTAL, protected) < TOTAL  # impossible: everything possible goes
    assert env.rows() == protected == env.on_disk()


def test_the_protected_set_is_read_from_the_links_on_disk_not_from_memory(env: Env) -> None:
    ref = env.file(1, 1000, 10)
    env.link("active", env.deployment(ref))
    fresh = Deployments(env.dir)  # nothing in memory: no boot check, no confirmed deployment
    assert fresh.active is None and fresh.previous is None
    assert fresh.protected_checksums() == {ref.hex}


def test_an_unreadable_linked_manifest_means_unknown_protection_and_nothing_is_evicted(
    env: Env,
) -> None:
    env.file(1, 7000, 10)
    name = env.deployment(env.file(2, 100, 1))
    (env.dir / "deployments" / name / "manifest.json").write_bytes(b"{")
    env.link("active", name)
    protected = env.deployments.protected_checksums()
    assert protected is None
    env.cache.make_room(8000, protected)
    assert len(env.rows()) == 2


def test_a_staging_directory_without_a_manifest_yet_is_skipped(env: Env) -> None:
    env.deployments.hold("sha256:" + "ab" * 32)
    assert env.deployments.protected_checksums() == set()


def test_a_repair_flagged_file_a_protected_manifest_names_stays_and_others_may_go(
    env: Env,
) -> None:
    named, other = env.file(1, 4000, 900), env.file(2, 4000, 800)
    env.link("active", env.deployment(named))
    for ref in (named, other):
        env.db.run("UPDATE cache_entry SET repair = 1 WHERE checksum = ?", (ref.hex,))
    env.cache.make_room(TOTAL, env.deployments.protected_checksums())
    assert env.rows() == {named.hex}
    assert env.cache.path(named).exists()
    assert env.cache.repairs() == {named.hex}


def test_a_restart_after_a_crash_inside_an_eviction_makes_rows_and_files_agree(
    env: Env, monkeypatch: pytest.MonkeyPatch
) -> None:
    kept, victim = env.file(1, 2000, 10), env.file(2, 6000, 900)
    real_run = env.db.run

    def crashing(sql: str, params: tuple[Any, ...] = ()) -> Any:
        if sql.startswith("DELETE FROM cache_entry"):
            raise KeyboardInterrupt  # the process died after the unlink, before the row went
        return real_run(sql, params)

    monkeypatch.setattr(env.db, "run", crashing)
    with pytest.raises(KeyboardInterrupt):
        env.cache.make_room(8000, {kept.hex})
    monkeypatch.undo()
    # The file went first; the row it leaves is what reconcile drops.
    assert victim.hex in env.rows() and victim.hex not in env.on_disk()
    Cache(env.dir, env.db, env.clock, disk_usage=env.usage).reconcile()
    assert env.rows() == {kept.hex} == env.on_disk()
    assert not env.cache.has(victim)


def test_the_protected_snapshot_waits_for_a_link_change_in_progress(env: Env) -> None:
    """`fall_back` and the other link changes hold the lock for their whole length, so a snapshot
    never reads `active` before and `previous` after one."""
    import threading

    env.link("active", env.deployment(env.file(1, 100, 1)))
    done = threading.Event()
    thread = threading.Thread(
        target=lambda: (env.deployments.protected_checksums(), done.set()), daemon=True
    )
    with env.deployments._links:
        thread.start()
        assert not done.wait(0.2)
    assert done.wait(5)
