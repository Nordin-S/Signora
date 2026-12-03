"""The agent's SQLite database, `state/agent.db` (player-spec.md §6.4).

WAL, `synchronous=NORMAL`, schema version in `PRAGMA user_version`. One connection shared by the
event loop and the worker threads behind `watchdog.blocking`, serialized by a lock; every
statement commits on its own. Only the tables a milestone needs are created, each by its own
migration step (`MIGRATIONS`), so a later milestone adds its tables without touching these.
"""

import sqlite3
import threading
from collections.abc import Callable, Sequence
from datetime import UTC, datetime
from pathlib import Path
from typing import Any

# Step n takes the database from user_version n-1 to n.
MIGRATIONS: Sequence[str] = (
    """
    CREATE TABLE kv (key TEXT PRIMARY KEY, value TEXT NOT NULL, updated_at TEXT NOT NULL);
    CREATE TABLE cache_entry (
      checksum     TEXT PRIMARY KEY,
      ext          TEXT NOT NULL,
      size_bytes   INTEGER NOT NULL,
      added_at     TEXT NOT NULL,
      last_used_at TEXT NOT NULL
    );
    CREATE TABLE manifest_attempt (
      manifest_hash   TEXT PRIMARY KEY,
      deployment_id   TEXT NOT NULL,
      attempts        INTEGER NOT NULL,
      last_error_code TEXT,
      next_attempt_at TEXT NOT NULL
    );
    """,
    """
    CREATE TABLE playback_event (
      id         TEXT PRIMARY KEY,
      payload    TEXT NOT NULL,
      created_at TEXT NOT NULL
    );
    """,
    # A cached file that failed re-verification stays in place (the renderer and the boot check
    # still use it) until a verified download replaces it (sync-protocol.md §13.1).
    "ALTER TABLE cache_entry ADD COLUMN repair INTEGER NOT NULL DEFAULT 0;",
)

# The oldest schema version that can still open a database this code has migrated. A migration is
# additive by default (new tables and columns an older agent never touches), so an agent that is
# rolled back, or an older release after an automatic rollback, keeps working. A migration that
# breaks older readers raises this to its own step number and gives up rollback across it.
COMPAT_FLOOR = 3
COMPAT_KEY = "schema_compat"

# Tables created on every open instead of by a versioned step: they leave `user_version` where
# shipped agents expect it (an agent that sees a newer version refuses to start). Commands
# (sync-protocol.md §10): the ids executed once, and the results not yet taken by a check-in that
# returned 200.
ADDITIVE = """
CREATE TABLE IF NOT EXISTS executed_command (id TEXT PRIMARY KEY, executed_at TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS command_result (
  command_id TEXT PRIMARY KEY,
  status     TEXT NOT NULL,
  result     TEXT NOT NULL,
  created_at TEXT NOT NULL
);
"""


class Database:
    def __init__(self, path: Path) -> None:
        path.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
        self._lock = threading.Lock()
        try:
            self._open(path)
        except sqlite3.DatabaseError as error:
            # Only a file that is not a database is replaced (a power cut on a bad card). A busy,
            # full or unreadable disk is not: that fails startup and systemd tries again.
            if error.sqlite_errorcode not in (sqlite3.SQLITE_NOTADB, sqlite3.SQLITE_CORRUPT):
                raise
            # Nearly everything in it can be rebuilt (the cache files are re-indexed, backoffs
            # reset); only the proof-of-play events not uploaded yet are lost.
            for suffix in ("", "-wal", "-shm"):
                Path(f"{path}{suffix}").unlink(missing_ok=True)
            self._open(path)

    def _open(self, path: Path) -> None:
        # isolation_level=None: autocommit, so a statement is durable when it returns.
        self._connection = sqlite3.connect(path, check_same_thread=False, isolation_level=None)
        try:
            self._connection.execute("PRAGMA journal_mode = WAL")
            self._connection.execute("PRAGMA synchronous = NORMAL")
            self._migrate()
        except BaseException:
            self._connection.close()
            raise

    def _migrate(self) -> None:
        with self._lock:
            version = self._connection.execute("PRAGMA user_version").fetchone()[0]
            # Written by a newer agent: opened as it is, unless that agent says an older reader
            # cannot use it.
            if version > len(MIGRATIONS) and self._compat() > len(MIGRATIONS):
                raise RuntimeError(f"agent.db is from a newer player (schema {version})")
            for step in range(version, len(MIGRATIONS)):
                # executescript commits first, so the step and its version go in one script.
                self._connection.executescript(
                    f"BEGIN; {MIGRATIONS[step]} PRAGMA user_version = {step + 1}; COMMIT;"
                )
            self._connection.executescript(ADDITIVE)
            if version <= len(MIGRATIONS):
                now = _utc_now()
                self._connection.execute(
                    "INSERT INTO kv (key, value, updated_at) VALUES (?, ?, ?)"
                    " ON CONFLICT(key) DO UPDATE SET value = excluded.value,"
                    " updated_at = excluded.updated_at WHERE CAST(value AS INTEGER) < ?",
                    (COMPAT_KEY, str(COMPAT_FLOOR), now, COMPAT_FLOOR),
                )

    def _compat(self) -> int:
        """The floor a newer agent stored; 0 (anyone can read it) when there is none."""
        try:
            row = self._connection.execute(
                "SELECT value FROM kv WHERE key = ?", (COMPAT_KEY,)
            ).fetchone()
            return int(row[0]) if row else 0
        except (sqlite3.Error, ValueError):
            return 0

    def run(self, sql: str, params: Sequence[Any] = ()) -> list[tuple[Any, ...]]:
        with self._lock:
            return self._connection.execute(sql, params).fetchall()

    def transaction[T](self, work: Callable[[sqlite3.Connection], T]) -> T:
        """`work(connection)` as one transaction: all of its statements commit together, or none
        do (a raised error, a power cut). Nothing else uses the connection meanwhile."""
        with self._lock:
            self._connection.execute("BEGIN IMMEDIATE")
            try:
                result = work(self._connection)
                self._connection.execute("COMMIT")
            except BaseException:
                if self._connection.in_transaction:
                    self._connection.execute("ROLLBACK")
                raise
            return result

    def close(self) -> None:
        with self._lock:
            self._connection.close()


def _utc_now() -> str:
    return datetime.now(UTC).isoformat()
