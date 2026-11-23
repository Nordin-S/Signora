"""`signora.toml` from the boot partition (player-spec.md §2.4) and the server's `config`, which
is persisted so it holds across restarts while offline (sync-protocol.md §4)."""

import json
import logging
import tomllib
from dataclasses import dataclass
from pathlib import Path
from typing import Any
from urllib.parse import urlsplit

from pydantic import TypeAdapter, ValidationError

from signora_common.fs import atomic_write
from signora_common.ipc import Hostname

log = logging.getLogger(__name__)

DEFAULT_CONFIG_FILE = Path("/boot/firmware/signora/signora.toml")

_hostname: TypeAdapter[str] = TypeAdapter(Hostname)


class ConfigError(Exception):
    pass


@dataclass(frozen=True)
class Settings:
    api_base_url: str
    dashboard_hint: str
    allow_insecure_http: bool = False


def load_settings(path: Path) -> Settings:
    """Reads and checks signora.toml. Plain http is refused unless `allow_insecure_http` is set
    (development images only, sync-protocol.md §2)."""
    try:
        with path.open("rb") as file:
            data = tomllib.load(file)
    except (OSError, tomllib.TOMLDecodeError) as error:
        raise ConfigError(f"cannot read {path}: {error}") from None
    url = data.get("api_base_url")
    hint = data.get("dashboard_hint")
    insecure = data.get("allow_insecure_http", False)
    if not isinstance(url, str) or not isinstance(hint, str) or not isinstance(insecure, bool):
        raise ConfigError(
            f"{path}: api_base_url and dashboard_hint must be strings, allow_insecure_http a bool"
        )
    parts = urlsplit(url)
    if parts.scheme not in ("https", "http") or not parts.hostname or parts.username:
        raise ConfigError(f"{path}: api_base_url must be an https URL with a host")
    if parts.scheme == "http" and not insecure:
        raise ConfigError(f"{path}: api_base_url is http; set allow_insecure_http only in dev")
    try:
        _hostname.validate_python(hint)
    except ValidationError:
        raise ConfigError(f"{path}: dashboard_hint must be a hostname") from None
    return Settings(url.rstrip("/"), hint, insecure)


@dataclass(frozen=True)
class Intervals:
    check_in: float = 30.0
    inventory: float = 900.0
    playback_upload: float = 300.0


def intervals(config: dict[str, Any]) -> Intervals:
    """The server's intervals, bounded so a bad value can neither hammer the server nor silence
    the device for long."""
    return Intervals(
        check_in=_bounded(config.get("checkInIntervalSeconds"), 30.0, 5.0, 600.0),
        inventory=_bounded(config.get("inventoryIntervalSeconds"), 900.0, 60.0, 86400.0),
        playback_upload=_bounded(config.get("playbackUploadIntervalSeconds"), 300.0, 30.0, 3600.0),
    )


def _bounded(value: object, default: float, low: float, high: float) -> float:
    if isinstance(value, bool) or not isinstance(value, int | float):
        return default
    return min(max(float(value), low), high)


class ServerState:
    """`state/agent-config.json`: the last `config` and `device` blocks of a check-in, so after a
    restart without network the device keeps its intervals and still shows its name."""

    def __init__(self, path: Path) -> None:
        self._path = path
        self.config: dict[str, Any] = {}
        self.device: dict[str, Any] | None = None

    def load(self) -> None:
        try:
            data = json.loads(self._path.read_bytes())
        except FileNotFoundError:
            return
        except (OSError, ValueError) as error:
            log.warning("ignoring unreadable %s: %s", self._path.name, type(error).__name__)
            return
        if isinstance(data, dict):
            config, device = data.get("config"), data.get("device")
            self.config = config if isinstance(config, dict) else {}
            self.device = device if isinstance(device, dict) else None

    def clear(self) -> None:
        """Forgets both: a new pairing must not show the previous device's name (PAIR-3)."""
        self.config, self.device = {}, None
        self._path.unlink(missing_ok=True)

    def update(self, config: dict[str, Any], device: dict[str, Any] | None) -> None:
        """Persists both when either changed."""
        if config == self.config and device == self.device:
            return
        self.config, self.device = config, device
        self._path.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
        data = json.dumps({"config": config, "device": device}, separators=(",", ":"))
        atomic_write(self._path, data.encode(), mode=0o600)
