"""The install half of a player update, as its own process for test_updater_crash.py: unpack a
verified bundle, publish it and switch the links, exactly as `Updater` does after the download and
the signature check. Usage: crash_install.py <data dir> <bundle.tar.zst> <version>"""

import sys
from pathlib import Path

from signora_agent import releases
from signora_agent.timing import Clock
from signora_agent.updater import Updater

data_dir, bundle, version = Path(sys.argv[1]), Path(sys.argv[2]), sys.argv[3]
updater = Updater(
    None,  # type: ignore[arg-type]
    None,  # type: ignore[arg-type]
    Clock(),
    None,  # type: ignore[arg-type]
    data_dir,
    None,  # type: ignore[arg-type]
    version="1.0.0",
    started=0.0,
)
releases_dir = data_dir / "releases"
print("ready", flush=True)
updater._clean_before(version, releases.read_state(releases_dir / "state.json"))
extraction = releases.Extraction(bundle, releases_dir / f"{version}.tmp")
try:
    while not extraction.done:
        extraction.step()
finally:
    extraction.close()
releases.check_release_tree(releases_dir / f"{version}.tmp", version)
updater._publish(releases_dir / f"{version}.tmp", releases_dir / version)
updater._switch(version, version)
print("done", flush=True)
