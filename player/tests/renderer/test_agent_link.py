import asyncio
import logging
from collections.abc import Callable
from datetime import UTC, datetime
from pathlib import Path
from typing import Any

import pytest

from signora_common.ipc import (
    MAX_LINE_BYTES,
    AgentMessage,
    Display,
    Hello,
    LineSplitter,
    Network,
    ShowIdle,
    ShowPairing,
    Status,
    encode,
)
from signora_renderer.agent_link import MAX_WRITE_BUFFER, AgentLink

HELLO = Hello(renderer_version="1.0.0", mpv_version="0.40.0", pid=812)
STATUS = Status(
    state="black",
    manifest_hash=None,
    item_id=None,
    display=Display(connected=False, width=None, height=None, refresh_hz=None),
)
ETHERNET = Network(kind="ethernet", address="10.0.0.12", ssid=None)
PAIRING = ShowPairing(
    display_code="7KQ3-M9XD",
    claim_url="https://app.example.com/devices/claim#code=7KQ3M9XD",
    expires_at=datetime(2026, 11, 20, 10, 15, tzinfo=UTC),
    network=Network(kind="none", address=None, ssid=None),
    dashboard_hint="app.example.com",
)


def test_splitter_joins_partial_lines() -> None:
    lines = LineSplitter()

    assert lines.feed(b'{"a":') == []
    assert lines.feed(b'1}\n{"b":2}\n{"c"') == [b'{"a":1}\n', b'{"b":2}\n']
    assert lines.feed(b":3}\n") == [b'{"c":3}\n']


def test_splitter_keeps_a_line_of_exactly_the_limit() -> None:
    line = b"x" * (MAX_LINE_BYTES - 1) + b"\n"

    assert LineSplitter().feed(line) == [line]


def test_splitter_drops_a_longer_line_and_keeps_the_next() -> None:
    lines = LineSplitter()

    assert lines.feed(b"x" * MAX_LINE_BYTES) == []  # over the limit before its newline
    assert lines.feed(b"x" * 10) == []
    assert lines.feed(b'x\n{"ok":1}\n') == [b'{"ok":1}\n']
    assert lines.dropped == 1


def test_splitter_drops_a_long_line_arriving_in_one_chunk() -> None:
    lines = LineSplitter()

    assert lines.feed(b"x" * MAX_LINE_BYTES + b'\n{"ok":1}\n') == [b'{"ok":1}\n']
    assert lines.dropped == 1


def test_send_without_an_agent_is_dropped(run_dir: Path) -> None:
    link = AgentLink(run_dir / "agent.sock")

    link.send(STATUS)  # no error

    assert not link.connected


def run_link(
    run_dir: Path, fake_agent: Any, eventually: Callable[..., Any], body: Callable[..., Any]
) -> None:
    async def scenario() -> None:
        received: list[AgentMessage] = []
        link = AgentLink(run_dir / "agent.sock")
        async with fake_agent(run_dir / "agent.sock") as agent:
            task = asyncio.create_task(link.run(received.append, lambda: [HELLO, STATUS]))
            try:
                await body(agent, link, received)
            finally:
                task.cancel()

    asyncio.run(scenario())


def test_greets_then_exchanges_messages(
    run_dir: Path, fake_agent: Any, eventually: Callable[..., Any]
) -> None:
    async def body(agent: Any, link: AgentLink, received: list[AgentMessage]) -> None:
        await eventually(lambda: len(agent.received) == 2)
        assert agent.received == [HELLO, STATUS]

        agent.send(
            encode(PAIRING) + encode(ShowIdle(device_name="Lobby", rotation=90, network=ETHERNET))
        )
        await eventually(lambda: len(received) == 2)
        assert received == [PAIRING, ShowIdle(device_name="Lobby", rotation=90, network=ETHERNET)]

        link.send(STATUS)
        await eventually(lambda: len(agent.received) == 3)

    run_link(run_dir, fake_agent, eventually, body)


def test_drops_invalid_lines_without_logging_their_content(
    run_dir: Path,
    fake_agent: Any,
    eventually: Callable[..., Any],
    caplog: pytest.LogCaptureFixture,
) -> None:
    caplog.set_level(logging.WARNING)

    async def body(agent: Any, link: AgentLink, received: list[AgentMessage]) -> None:
        await eventually(lambda: link.connected)
        bad_code = encode(PAIRING).replace(b"7KQ3-M9XD", b"7KQ3-M9XI")  # I is not in the alphabet
        agent.send(bad_code)
        agent.send(b"not json\n")
        agent.send(b"x" * MAX_LINE_BYTES + b"\n")
        agent.send(encode(PAIRING))
        await eventually(lambda: received == [PAIRING])

    run_link(run_dir, fake_agent, eventually, body)
    assert "displayCode" in caplog.text
    assert "M9XI" not in caplog.text
    assert "over 65536 bytes" in caplog.text


def test_reconnects_and_greets_again(
    run_dir: Path, fake_agent: Any, eventually: Callable[..., Any]
) -> None:
    async def body(agent: Any, link: AgentLink, received: list[AgentMessage]) -> None:
        await eventually(lambda: len(agent.received) == 2)
        agent.disconnect()
        await eventually(lambda: agent.connections == 2 and len(agent.received) == 4)
        assert agent.received[2:] == [HELLO, STATUS]

    run_link(run_dir, fake_agent, eventually, body)


def test_waits_for_an_agent_that_starts_later(
    run_dir: Path, fake_agent: Any, eventually: Callable[..., Any]
) -> None:
    async def scenario() -> None:
        link = AgentLink(run_dir / "agent.sock")
        task = asyncio.create_task(link.run(lambda _: None, lambda: [HELLO]))
        await asyncio.sleep(0.3)
        assert not link.connected
        async with fake_agent(run_dir / "agent.sock") as agent:
            await eventually(lambda: agent.received == [HELLO])
        task.cancel()

    asyncio.run(scenario())


def test_survives_deeply_nested_json_and_a_failing_handler(
    run_dir: Path,
    fake_agent: Any,
    eventually: Callable[..., Any],
    caplog: pytest.LogCaptureFixture,
) -> None:
    caplog.set_level(logging.WARNING)

    async def scenario() -> None:
        received: list[AgentMessage] = []

        def handle(message: AgentMessage) -> None:
            if isinstance(message, ShowIdle):
                raise RuntimeError("handler bug")
            received.append(message)

        link = AgentLink(run_dir / "agent.sock")
        async with fake_agent(run_dir / "agent.sock") as agent:
            task = asyncio.create_task(link.run(handle, lambda: [HELLO]))
            await eventually(lambda: link.connected)
            agent.send(b"[" * 60000 + b"\n")  # RecursionError in the JSON parser
            agent.send(encode(ShowIdle(device_name="Lobby", rotation=0, network=ETHERNET)))
            agent.send(encode(PAIRING))
            await eventually(lambda: received == [PAIRING])
            assert agent.connections == 1 and not task.done()
            task.cancel()

    asyncio.run(scenario())
    assert "RecursionError" in caplog.text
    assert "RuntimeError" in caplog.text


def test_an_agent_that_stops_reading_is_dropped_and_reconnected(
    run_dir: Path, eventually: Callable[..., Any]
) -> None:
    async def scenario() -> None:
        connections: list[asyncio.StreamWriter] = []

        async def never_read(_: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
            connections.append(writer)

        server = await asyncio.start_unix_server(never_read, run_dir / "agent.sock")
        link = AgentLink(run_dir / "agent.sock")
        task = asyncio.create_task(link.run(lambda _: None, lambda: []))
        try:
            await eventually(lambda: link.connected)
            sent = 0
            while link.connected:
                link.send(STATUS)
                sent += len(encode(STATUS))
                assert sent < 4 * MAX_WRITE_BUFFER, "the buffer was never capped"
            await eventually(lambda: len(connections) == 2 and link.connected)
        finally:
            task.cancel()
            for writer in connections:
                writer.close()
            server.close()

    asyncio.run(scenario())
