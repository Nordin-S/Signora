"""The agent database opens across releases (player-spec.md §6.4, issue #220): additive migrations
keep a rolled-back agent working, and a newer database is refused only when its writer says an
older reader cannot use it."""

import sqlite3
from pathlib import Path

import pytest

from signora_agent.db import COMPAT_FLOOR, COMPAT_KEY, MIGRATIONS, Database


def make_v3(path: Path) -> None:
    """A database as the agent before commands left it: schema version 3, none of the new tables."""
    path.parent.mkdir(parents=True, exist_ok=True)
    connection = sqlite3.connect(path, isolation_level=None)
    for step, sql in enumerate(MIGRATIONS[:3]):
        connection.executescript(f"BEGIN; {sql} PRAGMA user_version = {step + 1}; COMMIT;")
    connection.close()


def tables(path: Path) -> set[str]:
    with sqlite3.connect(path) as connection:
        rows = connection.execute("SELECT name FROM sqlite_master WHERE type = 'table'")
        return {row[0] for row in rows}


def test_the_schema_version_is_unchanged_by_the_command_tables(tmp_path: Path) -> None:
    assert len(MIGRATIONS) == 3  # a shipped agent refuses a database above its own version
    path = tmp_path / "state" / "agent.db"
    make_v3(path)
    database = Database(path)
    assert database.run("PRAGMA user_version") == [(3,)]
    assert {"executed_command", "command_result"} <= tables(path)
    database.close()
    # Rolled back: the old code only checks user_version and uses the tables it knows.
    with sqlite3.connect(path) as connection:
        assert connection.execute("PRAGMA user_version").fetchone() == (3,)
        connection.execute("SELECT * FROM cache_entry").fetchall()
        connection.execute("SELECT * FROM playback_event").fetchall()
    Database(path).close()  # and the new code opens it again


def test_a_new_database_records_the_compat_floor(tmp_path: Path) -> None:
    database = Database(tmp_path / "a.db")
    assert database.run("SELECT value FROM kv WHERE key = ?", (COMPAT_KEY,)) == [
        (str(COMPAT_FLOOR),)
    ]
    database.close()


def newer(path: Path, version: int, compat: int | None) -> None:
    Database(path).close()
    with sqlite3.connect(path, isolation_level=None) as connection:
        connection.execute(f"PRAGMA user_version = {version}")
        if compat is not None:
            connection.execute("UPDATE kv SET value = ? WHERE key = ?", (str(compat), COMPAT_KEY))


def test_a_newer_database_whose_writer_allows_older_readers_opens(tmp_path: Path) -> None:
    path = tmp_path / "a.db"
    newer(path, len(MIGRATIONS) + 2, compat=len(MIGRATIONS))
    database = Database(path)
    assert database.run("PRAGMA user_version") == [(len(MIGRATIONS) + 2,)]  # untouched
    database.close()


def test_a_newer_database_that_breaks_older_readers_is_refused(tmp_path: Path) -> None:
    path = tmp_path / "a.db"
    newer(path, len(MIGRATIONS) + 1, compat=len(MIGRATIONS) + 1)
    with pytest.raises(RuntimeError, match="newer player"):
        Database(path)


def test_a_newer_database_without_a_floor_is_opened(tmp_path: Path) -> None:
    path = tmp_path / "a.db"
    newer(path, len(MIGRATIONS) + 1, compat=None)
    with sqlite3.connect(path, isolation_level=None) as connection:
        connection.execute("DELETE FROM kv WHERE key = ?", (COMPAT_KEY,))
    Database(path).close()


def test_the_floor_only_rises(tmp_path: Path) -> None:
    path = tmp_path / "a.db"
    newer(path, 3, compat=7)
    Database(path).close()
    with sqlite3.connect(path) as connection:
        value = connection.execute("SELECT value FROM kv WHERE key = ?", (COMPAT_KEY,)).fetchone()
    assert value == ("7",)
