"""The command loop of the agent for the crash test (test_commands_crash.py), as its own process.

It runs the check-in steps that matter for a `reboot` command with the real `Commands` and the real
agent database, in the agent's order, with a random pause between any two steps so that a SIGKILL
lands everywhere: take the results, deliver them to the "server" (a file), mark them sent, receive
the commands of the answer (the same `reboot` every time: the server redelivering as hard as it
can) and reboot when due. A "reboot" here is a new boot id and the end of the process (exit 75,
which the test answers by starting it again, as systemd starts the agent after a boot).

    crash_commands.py <root> <seed> <command id>
"""

import asyncio
import json
import os
import random
import sys
import time
from pathlib import Path

from signora_agent import commands, system
from signora_agent.commands import Commands
from signora_agent.db import Database
from signora_agent.timing import Clock

root, seed, command_id = Path(sys.argv[1]), int(sys.argv[2]), sys.argv[3]
BOOT = root / "boot"
RECEIVED = root / "received.jsonl"
rng = random.Random(seed)


def boot_id() -> str:
    return BOOT.read_text()


def reboot() -> None:
    new = root / "boot.new"
    new.write_text(str(int(BOOT.read_text()) + 1))
    os.rename(new, BOOT)  # the machine went down
    os._exit(75)


def pause() -> None:
    time.sleep(rng.uniform(0, 0.004))


async def main() -> None:
    database = Database(root / "state" / "agent.db")
    c = Commands(None, None, Clock(), database)  # type: ignore[arg-type]
    print("ready", flush=True)
    for _ in range(30):
        results = c.results()
        pause()
        for result in results:
            with RECEIVED.open("a") as received:
                received.write(json.dumps({**result, "boot": boot_id()}) + "\n")
                received.flush()
                os.fsync(received.fileno())
        pause()
        c.sent([r["commandId"] for r in results])
        pause()
        c.receive([{"id": command_id, "type": "reboot", "payload": {}}])
        pause()
        await c.reboot_if_due()
        pause()
    print("done", flush=True)


system.boot_id = boot_id
commands._reboot = reboot
asyncio.run(main())
